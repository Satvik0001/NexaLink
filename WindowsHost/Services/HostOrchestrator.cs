using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32;
using NexaLink.NativeMedia;
using NexaLink.Security;
using NexaLink.SharedProtocol;

namespace NexaLink.WindowsHost.Services;

/// <summary>
/// Central Windows Host coordinator:
/// - Manages mTLS 1.3 signaling bound strictly to the verified hotspot interface.
/// - Handles QR pairing with 60s single-use tokens and physical SAS confirmation.
/// - Enforces BLE challenge-response lease + workstation lock detection.
/// - Coordinates WebRTC media & remote input session.
/// </summary>
public sealed class HostOrchestrator : IDisposable
{
    public DeviceIdentityService Identity { get; }
    public TrustedDeviceStore TrustedStore { get; }
    public PairingManager Pairing { get; }
    public ReplayAndRateLimiter RateLimiter { get; }
    public HotspotNetworkGuard NetworkGuard { get; }
    public WindowsBleAuthorizationService BleAuth { get; }
    public SessionStateMachine StateMachine { get; }
    public SendInputController InputController { get; }
    public WindowsMediaControlService MediaControl { get; }
    public RedactedLogger Logger { get; }
    public TlsSignalingServer SignalingServer { get; }

    private WebRtcHostSession? _activeWebRtc;
    private TaskCompletionSource<bool>? _pendingUserApprovalTcs;
    private TaskCompletionSource<bool>? _pendingPairingConfirmTcs;
    private bool _convenienceModeEnabled;
    private DateTimeOffset _convenienceExpiresUtc = DateTimeOffset.MinValue;
    private bool _isWindowsLocked;

    public bool IsHosting { get; private set; }
    public string ActivePeerName { get; private set; } = "None";
    public DateTimeOffset? SessionStartedUtc { get; private set; }

    public event Action<string, string>? OnPairingConfirmationRequired; // (deviceName, sasCode)
    public event Action<string>? OnSessionApprovalRequired; // (deviceName)
    public event Action<PerformanceStatsPacket>? OnStatsUpdated;
    public event Action? OnHostStatusChanged;

    public HostOrchestrator()
    {
        Logger = new RedactedLogger();
        Identity = new DeviceIdentityService();
        TrustedStore = new TrustedDeviceStore();
        Pairing = new PairingManager();
        RateLimiter = new ReplayAndRateLimiter();
        NetworkGuard = new HotspotNetworkGuard();
        BleAuth = new WindowsBleAuthorizationService(Identity, Logger);
        StateMachine = new SessionStateMachine();
        InputController = new SendInputController();
        MediaControl = new WindowsMediaControlService(InputController);
        SignalingServer = new TlsSignalingServer(Identity, NetworkGuard, Logger);

        SignalingServer.OnClientConnectedAsync += HandleSignalingClientAsync;
        NetworkGuard.OnNetworkInvalidated += reason =>
        {
            Logger.LogSecurity($"Network invalidated: {reason}");
            TerminateActiveSession(reason);
        };
        BleAuth.OnAuthorizationLost += reason =>
        {
            Logger.LogSecurity($"BLE authorization lost: {reason}");
            TerminateActiveSession(reason);
        };
        StateMachine.OnStateChanged += (_, _) => OnHostStatusChanged?.Invoke();

        SystemEvents.SessionSwitch += OnWindowsSessionSwitch;
    }

    public bool StartHosting(out string diagnostic)
    {
        if (!NetworkGuard.TryBindToHotspotInterface(null, out var bound, out diagnostic) || bound is null)
        {
            StateMachine.TryTransition(ConnectionState.SecurityError, diagnostic);
            return false;
        }

        try
        {
            SignalingServer.Start(bound.LocalIpAddress, ProtocolConstants.DefaultSignalingPort);
            IsHosting = true;
            StateMachine.UpdatePrerequisites(networkValid: true, bleLeaseValid: false, windowsLocked: _isWindowsLocked);
            Logger.LogInfo($"Hosting started on {bound.LocalIpAddress}:{ProtocolConstants.DefaultSignalingPort}");
            OnHostStatusChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = $"Failed to start mTLS signaling server: {ex.Message}";
            Logger.LogSecurity(diagnostic);
            return false;
        }
    }

    public void StopHosting()
    {
        TerminateActiveSession("Host stopped.");
        SignalingServer.Stop();
        NetworkGuard.Unbind();
        IsHosting = false;
        OnHostStatusChanged?.Invoke();
    }

    public PairingQrPayload? GeneratePairingQr(out string error)
    {
        var bound = NetworkGuard.ActiveBoundInterface;
        if (bound is null)
        {
            if (!NetworkGuard.TryBindToHotspotInterface(null, out bound, out error) || bound is null)
                return null;
        }

        if (!IsHosting)
        {
            StartHosting(out error);
            if (!IsHosting) return null;
        }

        error = string.Empty;
        return Pairing.CreatePairingSession(
            Environment.MachineName,
            bound.LocalIpAddress.ToString(),
            ProtocolConstants.DefaultSignalingPort,
            Identity);
    }

    public void ConfirmPendingPairing(bool accepted)
    {
        _pendingPairingConfirmTcs?.TrySetResult(accepted);
    }

    public void ApprovePendingSession(bool approved)
    {
        _pendingUserApprovalTcs?.TrySetResult(approved);
    }

    public void SetConvenienceMode(bool enabled, int durationMinutes = 15)
    {
        if (enabled)
        {
            int clamped = Math.Clamp(durationMinutes, 1, ProtocolConstants.ConvenienceWindowMaxMinutes);
            _convenienceModeEnabled = true;
            _convenienceExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(clamped);
            Logger.LogSecurity($"Convenience reconnect window enabled for {clamped} minutes.");
        }
        else
        {
            _convenienceModeEnabled = false;
            _convenienceExpiresUtc = DateTimeOffset.MinValue;
            Logger.LogSecurity("Convenience reconnect window disabled.");
        }
    }

    public void EmergencyDisconnect(string reason = "Emergency local disconnect triggered.")
    {
        Logger.LogSecurity(reason);
        TerminateActiveSession(reason);
    }

    private int _terminating;

    public void TerminateActiveSession(string reason)
    {
        if (Interlocked.CompareExchange(ref _terminating, 1, 0) != 0)
            return;

        try
        {
            var oldWebRtc = Interlocked.Exchange(ref _activeWebRtc, null);
            bool hadSession = oldWebRtc is not null || SessionStartedUtc is not null ||
                              StateMachine.State is ConnectionState.Connected or ConnectionState.NegotiatingSecureMedia
                                  or ConnectionState.AwaitingAuthorization or ConnectionState.AuthenticatingDevice;

            if (hadSession)
                Logger.LogSecurity($"TerminateActiveSession: {reason}");

            InputController.ReleaseAllInputs();
            BleAuth.Stop();
            try { oldWebRtc?.Dispose(); } catch { }
            SessionStartedUtc = null;
            ActivePeerName = "None";
            _pendingUserApprovalTcs?.TrySetResult(false);
            if (StateMachine.State != ConnectionState.Disconnected && StateMachine.State != ConnectionState.SessionTerminated)
            {
                StateMachine.ForceSecurityTermination(reason);
            }
            OnHostStatusChanged?.Invoke();
        }
        finally
        {
            Interlocked.Exchange(ref _terminating, 0);
        }
    }

    private async Task HandleSignalingClientAsync(SslStream ssl, IPAddress peerIp, X509Certificate2? peerCert, CancellationToken ct)
    {
        if (RateLimiter.IsAuthLockedOut(out var lockoutRem))
        {
            Logger.LogSecurity($"Rejected connection during auth lockout ({lockoutRem.TotalSeconds:F0}s remaining).");
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            var raw = await TlsSignalingServer.ReadFramedMessageAsync(ssl, ct);
            if (raw is null) break;

            if (!ProtocolSerializer.TryDeserializeSignaling(raw, out var env, out var err) || env is null)
            {
                Logger.LogSecurity($"Rejected malformed signaling message: {err}");
                break;
            }

            if (!RateLimiter.TryRegisterNonce(env.NonceBase64, TimeSpan.FromMinutes(2)))
            {
                Logger.LogSecurity("Rejected replayed signaling nonce.");
                break;
            }

            switch (env.Type)
            {
                case SignalingMessageTypes.PairRequest:
                    await HandlePairRequestAsync(ssl, env, ct);
                    return;

                case SignalingMessageTypes.SessionHello:
                    await HandleSessionAuthenticationAsync(ssl, env, peerCert, ct);
                    return;

                default:
                    Logger.LogSecurity($"Unexpected signaling message type '{env.Type}'.");
                    return;
            }
        }
    }

    private async Task HandlePairRequestAsync(SslStream ssl, SignalingEnvelope env, CancellationToken ct)
    {
        if (!ProtocolSerializer.TryDeserialize<PairRequestPayload>(env.PayloadJson, 8192, out var req) || req is null)
            return;

        if (!Pairing.TryValidateAndConsumeToken(req.OneTimeTokenBase64, out var failReason))
        {
            RateLimiter.RecordAuthFailure();
            Logger.LogSecurity($"Pairing rejected: {failReason}");
            await SendSignalingAsync(ssl, SignalingMessageTypes.PairResult, "", new PairResultPayload
            {
                Accepted = false,
                Reason = failReason
            }, ct);
            return;
        }

        byte[] clientPubKey = Convert.FromBase64String(req.ClientPublicKeySpkiBase64);
        byte[] clientNonce = Convert.FromBase64String(req.ClientNonceBase64);
        string sasCode = PairingManager.ComputeSasCode(
            Identity.PublicKeySpki,
            clientPubKey,
            clientNonce,
            req.OneTimeTokenBase64);

        _pendingPairingConfirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        OnPairingConfirmationRequired?.Invoke(req.DeviceName, sasCode);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
        using var reg = timeoutCts.Token.Register(() => _pendingPairingConfirmTcs.TrySetResult(false));

        bool confirmed = await _pendingPairingConfirmTcs.Task;
        if (!confirmed)
        {
            Logger.LogSecurity("Pairing rejected or timed out by Windows user.");
            await SendSignalingAsync(ssl, SignalingMessageTypes.PairResult, "", new PairResultPayload
            {
                Accepted = false,
                SasCode = sasCode,
                Reason = "Rejected on Windows host."
            }, ct);
            return;
        }

        var record = new TrustedDeviceRecord
        {
            DeviceId = req.DeviceId,
            DeviceName = req.DeviceName[..Math.Min(req.DeviceName.Length, ProtocolConstants.MaxDeviceNameLength)],
            PublicKeySpkiBase64 = req.ClientPublicKeySpkiBase64,
            Fingerprint = DeviceIdentityService.ComputeFingerprint(clientPubKey),
            PairedAtUtc = DateTimeOffset.UtcNow,
            IsRevoked = false
        };
        TrustedStore.AddOrUpdateDevice(record);
        RateLimiter.RecordAuthSuccess();
        Logger.LogInfo($"Paired trusted device '{record.DeviceName}' ({record.Fingerprint[..12]}).");
        OnHostStatusChanged?.Invoke();

        await SendSignalingAsync(ssl, SignalingMessageTypes.PairResult, "", new PairResultPayload
        {
            Accepted = true,
            SasCode = sasCode,
            Reason = "Paired successfully."
        }, ct);
    }

    private async Task HandleSessionAuthenticationAsync(SslStream ssl, SignalingEnvelope env, X509Certificate2? peerCert, CancellationToken ct)
    {
        if (_isWindowsLocked)
        {
            Logger.LogSecurity("Rejected session start while Windows is locked.");
            return;
        }

        // Single active remote controller at a time
        if (StateMachine.State == ConnectionState.Connected)
        {
            Logger.LogSecurity("Rejected concurrent session: another controller is already active.");
            return;
        }

        if (!ProtocolSerializer.TryDeserialize<SessionHelloPayload>(env.PayloadJson, 4096, out var hello) || hello is null)
            return;

        var trusted = TrustedStore.FindActiveDevice(hello.DeviceId);
        if (trusted is null)
        {
            RateLimiter.RecordAuthFailure();
            Logger.LogSecurity("Rejected session from unknown or revoked device.");
            return;
        }

        // Verify mTLS peer certificate public key matches pinned trusted device public key
        var certPubKey = peerCert?.GetECDsaPublicKey()?.ExportSubjectPublicKeyInfo();
        var pinnedPubKey = Convert.FromBase64String(trusted.PublicKeySpkiBase64);
        if (certPubKey is null || !CryptographicOperations.FixedTimeEquals(certPubKey, pinnedPubKey))
        {
            RateLimiter.RecordAuthFailure();
            Logger.LogSecurity("Rejected session: mTLS certificate public key does not match pinned device identity.");
            return;
        }

        StateMachine.TryTransition(ConnectionState.CheckingHotspot);
        StateMachine.TryTransition(ConnectionState.CheckingBluetooth);
        StateMachine.TryTransition(ConnectionState.DiscoveringAuthorizedDevice);
        StateMachine.TryTransition(ConnectionState.AuthenticatingDevice);

        string sessionId = Guid.NewGuid().ToString("N");
        byte[] challenge = RandomNumberGenerator.GetBytes(32);
        byte[] bleNonce = RandomNumberGenerator.GetBytes(16);

        var boundIp = NetworkGuard.ActiveBoundInterface?.LocalIpAddress;
        if (boundIp is null)
        {
            StateMachine.ForceSecurityTermination("No bound hotspot interface.");
            return;
        }

        // Guarantee any leftover capture/WebRTC session from an aborted attempt is disposed before starting a new one
        var leftoverWebRtc = Interlocked.Exchange(ref _activeWebRtc, null);
        if (leftoverWebRtc is not null)
        {
            try { leftoverWebRtc.Dispose(); } catch { }
        }

        var localWebRtc = new WebRtcHostSession(StateMachine, RateLimiter, InputController, MediaControl, Logger);
        localWebRtc.OnStatsUpdated += stats => OnStatsUpdated?.Invoke(stats);
        localWebRtc.OnPeerDisconnected += reason =>
        {
            if (ReferenceEquals(Volatile.Read(ref _activeWebRtc), localWebRtc))
                TerminateActiveSession(reason);
        };
        Volatile.Write(ref _activeWebRtc, localWebRtc);

        try
        {
            // CreateOfferAsync gathers host ICE candidates directly into offerSdp
            string offerSdp = await localWebRtc.CreateOfferAsync(boundIp);

            await SendSignalingAsync(ssl, SignalingMessageTypes.SessionAuthChallenge, sessionId, new SessionAuthChallengePayload
            {
                SessionId = sessionId,
                ChallengeBase64 = Convert.ToBase64String(challenge),
                HostDtlsFingerprint = localWebRtc.LocalDtlsFingerprint,
                BleSessionNonceBase64 = Convert.ToBase64String(bleNonce)
            }, ct);

            var respRaw = await TlsSignalingServer.ReadFramedMessageAsync(ssl, ct);
            if (respRaw is null || !ProtocolSerializer.TryDeserializeSignaling(respRaw, out var respEnv, out _) || respEnv is null)
                return;

            if (!ProtocolSerializer.TryDeserialize<SessionAuthResponsePayload>(respEnv.PayloadJson, 4096, out var authResp) || authResp is null)
                return;

            byte[] sig = Convert.FromBase64String(authResp.SignatureBase64);
            if (!Identity.VerifySignature(pinnedPubKey, challenge, sig))
            {
                RateLimiter.RecordAuthFailure();
                Logger.LogSecurity("Client ECDSA challenge verification failed.");
                StateMachine.ForceSecurityTermination("Client ECDSA challenge verification failed.");
                return;
            }

            // Bind BLE challenge-response to exact Wi-Fi sessionId + DTLS fingerprints
            byte[] bindingHash = SHA256.HashData(Encoding.UTF8.GetBytes($"{sessionId}:{localWebRtc.LocalDtlsFingerprint}:{hello.ClientDtlsFingerprint}"));
            Logger.LogInfo("Starting BLE cryptographic verification...");
            bool bleOk = await BleAuth.StartSessionAuthorizationAsync(sessionId, bindingHash, trusted, ct);
            if (!bleOk)
            {
                Logger.LogSecurity($"BLE verification failed: {BleAuth.StatusMessage}");
                StateMachine.ForceSecurityTermination("Bluetooth LE cryptographic verification failed.");
                return;
            }

            // Require local Windows approval by default unless Convenience Mode is explicitly active
            bool convenienceActive = _convenienceModeEnabled && DateTimeOffset.UtcNow <= _convenienceExpiresUtc;
            if (!convenienceActive)
            {
                StateMachine.TryTransition(ConnectionState.AwaitingAuthorization);
                _pendingUserApprovalTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                OnSessionApprovalRequired?.Invoke(trusted.DeviceName);

                bool approved = await _pendingUserApprovalTcs.Task;
                if (!approved)
                {
                    await SendSignalingAsync(ssl, SignalingMessageTypes.SessionRejected, sessionId, new { reason = "Denied on Windows." }, ct);
                    TerminateActiveSession("Session denied by Windows user.");
                    return;
                }
            }

            StateMachine.TryTransition(ConnectionState.NegotiatingSecureMedia);
            await SendSignalingAsync(ssl, SignalingMessageTypes.WebRtcOffer, sessionId, new WebRtcSdpPayload
            {
                Sdp = offerSdp,
                SdpType = "offer",
                DtlsFingerprint = localWebRtc.LocalDtlsFingerprint
            }, ct);

            // Read WebRTC answer & ICE candidates
            while (!ct.IsCancellationRequested)
            {
                var msgRaw = await TlsSignalingServer.ReadFramedMessageAsync(ssl, ct);
                if (msgRaw is null)
                {
                    Logger.LogSecurity("Signaling stream closed (EOF) while waiting for WebRTC answer/events.");
                    break;
                }
                if (!ProtocolSerializer.TryDeserializeSignaling(msgRaw, out var sdpEnv, out var deserErr) || sdpEnv is null)
                {
                    Logger.LogSecurity($"Failed to parse signaling message ({msgRaw.Length}B): {deserErr}");
                    break;
                }

                if (sdpEnv.Type == SignalingMessageTypes.WebRtcAnswer)
                {
                    if (!ProtocolSerializer.TryDeserialize<WebRtcSdpPayload>(sdpEnv.PayloadJson, 65536, out var answer) || answer is null)
                    {
                        Logger.LogSecurity($"Failed to parse WebRtcSdpPayload ({sdpEnv.PayloadJson.Length}B).");
                        break;
                    }
                    int candLines = answer.Sdp.Split('\n').Count(l => l.TrimStart().StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase));
                    Logger.LogInfo($"Received WebRTC answer ({candLines} ICE candidates, sdpLen={answer.Sdp.Length}).");
                    if (!localWebRtc.SetRemoteAnswer(answer.Sdp, hello.ClientDtlsFingerprint))
                    {
                        TerminateActiveSession("WebRTC DTLS fingerprint or SetRemoteDescription failed.");
                        return;
                    }

                    TrustedStore.UpdateLastConnected(trusted.DeviceId);
                    ActivePeerName = trusted.DeviceName;
                    SessionStartedUtc = DateTimeOffset.UtcNow;
                    StateMachine.UpdatePrerequisites(true, BleAuth.IsLeaseValid, _isWindowsLocked);
                    StateMachine.TryTransition(ConnectionState.Connected);
                    localWebRtc.StartStreaming();
                    RateLimiter.RecordAuthSuccess();
                    OnHostStatusChanged?.Invoke();
                }
                else if (sdpEnv.Type == SignalingMessageTypes.WebRtcIceCandidate &&
                         ProtocolSerializer.TryDeserialize<WebRtcIcePayload>(sdpEnv.PayloadJson, 4096, out var ice) && ice is not null)
                {
                    localWebRtc.AddRemoteIceCandidate(ice.Candidate, ice.SdpMid, ice.SdpMLineIndex, boundIp);
                }
                else if (sdpEnv.Type == SignalingMessageTypes.SessionTerminate)
                {
                    TerminateActiveSession("Session terminated by peer.");
                    return;
                }
                else
                {
                    Logger.LogSecurity($"Unexpected post-offer signaling message type: {sdpEnv.Type}");
                }
            }
        }
        finally
        {
            if (ReferenceEquals(Volatile.Read(ref _activeWebRtc), localWebRtc))
            {
                TerminateActiveSession("Signaling session ended.");
            }
        }
    }

    private static async Task SendSignalingAsync<T>(SslStream ssl, string type, string sessionId, T payload, CancellationToken ct)
    {
        var envelope = new SignalingEnvelope
        {
            Version = ProtocolConstants.ProtocolVersion,
            Type = type,
            SessionId = sessionId,
            NonceBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PayloadJson = ProtocolSerializer.Serialize(payload)
        };
        var bytes = ProtocolSerializer.SerializeSignaling(envelope);
        await TlsSignalingServer.WriteFramedMessageAsync(ssl, bytes, ct);
    }

    private void OnWindowsSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _isWindowsLocked = true;
            Logger.LogSecurity("Windows workstation locked — terminating active remote session.");
            StateMachine.UpdatePrerequisites(NetworkGuard.ActiveBoundInterface is not null, BleAuth.IsLeaseValid, true);
            TerminateActiveSession("Windows workstation locked.");
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _isWindowsLocked = false;
        }
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnWindowsSessionSwitch;
        StopHosting();
        BleAuth.Dispose();
        NetworkGuard.Dispose();
        SignalingServer.Dispose();
        Identity.Dispose();
    }
}
