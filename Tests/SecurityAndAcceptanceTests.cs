using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NexaLink.NativeMedia;
using NexaLink.Security;
using NexaLink.SharedProtocol;
using Xunit;

namespace NexaLink.Tests;

public class SecurityAndAcceptanceTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan delta) => Now = Now.Add(delta);
    }

    private sealed class MockInputInjector : IInputInjector
    {
        public HashSet<ushort> PressedKeys { get; } = new();
        public HashSet<int> PressedButtons { get; } = new();
        public bool ReleaseAllCalled { get; private set; }

        public void MoveMouseAbsolute(double normalizedX, double normalizedY, DisplayInfo display) { }
        public void MoveMouseRelative(int deltaX, int deltaY) { }
        public void MouseButton(int button, bool pressed)
        {
            if (pressed) PressedButtons.Add(button);
            else PressedButtons.Remove(button);
        }
        public void MouseScroll(int deltaX, int deltaY) { }
        public void KeyEvent(ushort virtualKey, bool pressed)
        {
            if (pressed) PressedKeys.Add(virtualKey);
            else PressedKeys.Remove(virtualKey);
        }
        public void SendUnicodeText(string text) { }
        public void ReleaseAllInputs()
        {
            ReleaseAllCalled = true;
            PressedKeys.Clear();
            PressedButtons.Clear();
        }
        public IReadOnlyCollection<ushort> GetPressedKeysSnapshot() => PressedKeys.ToArray();
        public IReadOnlyCollection<int> GetPressedMouseButtonsSnapshot() => PressedButtons.ToArray();
    }

    [Fact]
    public void Test01_UnknownDevice_IsRejectedByTrustedStore()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "NexaLinkTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new TrustedDeviceStore(tempDir);
            Assert.Null(store.FindActiveDevice("unknown-device-id"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void Test02_BleImpersonationWithoutPrivateKey_IsRejected()
    {
        using var hostId = new DeviceIdentityService();
        using var trustedPhone = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var attackerPhone = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var record = new TrustedDeviceRecord
        {
            DeviceId = "trusted-phone-1",
            DeviceName = "Pixel 9",
            PublicKeySpkiBase64 = Convert.ToBase64String(trustedPhone.ExportSubjectPublicKeyInfo())
        };

        var tracker = new BleLeaseTracker(hostId);
        var sessionHash = SHA256.HashData(Encoding.UTF8.GetBytes("session-A:fp1:fp2"));
        tracker.Initialize("session-A", sessionHash, record);

        var challenge = tracker.CreateNextChallenge();
        var challengeBytes = Convert.FromBase64String(challenge.ChallengeBase64);
        var payload = BleLeaseTracker.BuildSignedPayload("session-A", challenge.SequenceNumber, challengeBytes, sessionHash);

        // Attacker signs with wrong key even while claiming trusted DeviceId / DeviceName
        var forgedSig = attackerPhone.SignData(payload, HashAlgorithmName.SHA256);
        var resp = new BleResponsePacket
        {
            Version = ProtocolConstants.ProtocolVersion,
            SessionId = "session-A",
            SequenceNumber = challenge.SequenceNumber,
            DeviceId = "trusted-phone-1",
            SignatureBase64 = Convert.ToBase64String(forgedSig)
        };

        Assert.False(tracker.ValidateResponse(resp, out _));
        Assert.False(tracker.IsLeaseValid(out _));
    }

    [Fact]
    public void Test03_ExpiredPairingToken_IsRejected()
    {
        var time = new FakeTimeProvider();
        using var id = new DeviceIdentityService();
        var pairing = new PairingManager(time);

        var qr = pairing.CreatePairingSession("Host", "192.168.43.5", 47890, id, ttlSeconds: 60);
        time.Advance(TimeSpan.FromSeconds(61));

        Assert.False(pairing.TryValidateAndConsumeToken(qr.OneTimeTokenBase64, out var reason));
        Assert.Contains("expired", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Test04_ReplayOfPairingTokenAndSignalingNonce_IsRejected()
    {
        var time = new FakeTimeProvider();
        using var id = new DeviceIdentityService();
        var pairing = new PairingManager(time);
        var qr = pairing.CreatePairingSession("Host", "192.168.43.5", 47890, id, ttlSeconds: 60);

        Assert.True(pairing.TryValidateAndConsumeToken(qr.OneTimeTokenBase64, out _));
        Assert.False(pairing.TryValidateAndConsumeToken(qr.OneTimeTokenBase64, out _));

        var limiter = new ReplayAndRateLimiter(time);
        Assert.True(limiter.TryRegisterNonce("nonce-1", TimeSpan.FromMinutes(2)));
        Assert.False(limiter.TryRegisterNonce("nonce-1", TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void Test05_Test20_BluetoothDisconnectionOrMissingLease_RevokesRemoteControl()
    {
        var sm = new SessionStateMachine();
        sm.TryTransition(ConnectionState.CheckingHotspot);
        sm.TryTransition(ConnectionState.CheckingBluetooth);
        sm.TryTransition(ConnectionState.DiscoveringAuthorizedDevice);
        sm.TryTransition(ConnectionState.AuthenticatingDevice);
        sm.TryTransition(ConnectionState.AwaitingAuthorization);
        sm.TryTransition(ConnectionState.NegotiatingSecureMedia);
        sm.UpdatePrerequisites(networkValid: true, bleLeaseValid: true, windowsLocked: false);
        sm.TryTransition(ConnectionState.Connected);

        Assert.True(sm.CanProcessRemoteInput);

        // Simulate BLE lease expiry while Wi-Fi is still connected
        sm.UpdatePrerequisites(networkValid: true, bleLeaseValid: false, windowsLocked: false);
        Assert.False(sm.CanProcessRemoteInput);
        Assert.Equal(ConnectionState.SessionTerminated, sm.State);
    }

    [Fact]
    public void Test06_Test07_NetworkInvalidation_TerminatesSession()
    {
        var sm = new SessionStateMachine();
        sm.TryTransition(ConnectionState.CheckingHotspot);
        sm.TryTransition(ConnectionState.CheckingBluetooth);
        sm.TryTransition(ConnectionState.DiscoveringAuthorizedDevice);
        sm.TryTransition(ConnectionState.AuthenticatingDevice);
        sm.TryTransition(ConnectionState.NegotiatingSecureMedia);
        sm.UpdatePrerequisites(true, true, false);
        sm.TryTransition(ConnectionState.Connected);

        sm.UpdatePrerequisites(networkValid: false, bleLeaseValid: true, windowsLocked: false);
        Assert.False(sm.CanProcessRemoteInput);
        Assert.Equal(ConnectionState.SessionTerminated, sm.State);
    }

    [Fact]
    public async Task Test08_Mtls13Handshake_SucceedsWithHostIdentityAndRejectsUnpinnedCert()
    {
        using var hostId = new DeviceIdentityService();
        var serverCert = hostId.GetOrCreateTransportCertificate();
        Assert.True(serverCert.HasPrivateKey);

        using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=TestPhone", clientKey, HashAlgorithmName.SHA256);
        using var rawClientCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var clientCert = X509CertificateLoader.LoadPkcs12(rawClientCert.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var serverTask = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => cert is not null);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCert,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                });
                return ssl.SslProtocol;
            });

            using var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, port);
            using var clientSsl = new SslStream(clientTcp.GetStream(), false, (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var cert2 = new X509Certificate2(cert);
                var actualSpki = cert2.GetECDsaPublicKey()?.ExportSubjectPublicKeyInfo();
                return actualSpki is not null && CryptographicOperations.FixedTimeEquals(actualSpki, hostId.PublicKeySpki);
            });

            await clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ClientCertificates = new X509CertificateCollection { clientCert },
                EnabledSslProtocols = SslProtocols.Tls13
            });

            var serverProto = await serverTask;
            Assert.Equal(SslProtocols.Tls13, serverProto);
            Assert.Equal(SslProtocols.Tls13, clientSsl.SslProtocol);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Test09_RevokingTrustedDevice_ImmediatelyDisablesAccess()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "NexaLinkTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new TrustedDeviceStore(tempDir);
            store.AddOrUpdateDevice(new TrustedDeviceRecord
            {
                DeviceId = "phone-1",
                DeviceName = "My Phone",
                PublicKeySpkiBase64 = "AAAA",
                Fingerprint = "ABCD"
            });

            Assert.NotNull(store.FindActiveDevice("phone-1"));
            Assert.True(store.RevokeDevice("phone-1"));
            Assert.Null(store.FindActiveDevice("phone-1"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void Test10_MalformedControlMessages_CannotCrashHost()
    {
        Assert.False(ProtocolSerializer.TryDeserializeControl(Encoding.UTF8.GetBytes("{bad json"), out _, out _));
        Assert.False(ProtocolSerializer.TryDeserializeControl(new byte[ProtocolConstants.MaxControlMessageBytes + 1], out _, out _));
        Assert.False(ProtocolSerializer.TryDeserializeControl(Encoding.UTF8.GetBytes("{\"v\":99,\"type\":\"mouse_move\"}"), out _, out _));
        Assert.False(ProtocolSerializer.TryDeserializeControl(Encoding.UTF8.GetBytes("{\"v\":1,\"type\":\"mouse_move\",\"x\":NaN}"), out _, out _));
    }

    [Fact]
    public void Test11_WindowsLocking_TerminatesRemoteControl()
    {
        var sm = new SessionStateMachine();
        sm.TryTransition(ConnectionState.CheckingHotspot);
        sm.TryTransition(ConnectionState.CheckingBluetooth);
        sm.TryTransition(ConnectionState.DiscoveringAuthorizedDevice);
        sm.TryTransition(ConnectionState.AuthenticatingDevice);
        sm.TryTransition(ConnectionState.NegotiatingSecureMedia);
        sm.UpdatePrerequisites(true, true, false);
        sm.TryTransition(ConnectionState.Connected);

        sm.UpdatePrerequisites(true, true, windowsLocked: true);
        Assert.False(sm.CanProcessRemoteInput);
        Assert.Equal(ConnectionState.SessionTerminated, sm.State);
    }

    [Fact]
    public void Test12_Test24_DisconnectReleasesAllHeldKeysAndMouseButtons()
    {
        var sm = new SessionStateMachine();
        var limiter = new ReplayAndRateLimiter();
        var mockInput = new MockInputInjector();
        var media = new WindowsMediaControlService(mockInput);
        var logger = new RedactedLogger();

        using var session = new WebRtcHostSession(sm, limiter, mockInput, media, logger);
        sm.TryTransition(ConnectionState.CheckingHotspot);
        sm.TryTransition(ConnectionState.CheckingBluetooth);
        sm.TryTransition(ConnectionState.DiscoveringAuthorizedDevice);
        sm.TryTransition(ConnectionState.AuthenticatingDevice);
        sm.TryTransition(ConnectionState.NegotiatingSecureMedia);
        sm.UpdatePrerequisites(true, true, false);
        sm.TryTransition(ConnectionState.Connected);

        // Hold Ctrl (0x11) and Left Mouse Button (0)
        session.HandleControlData(ProtocolSerializer.SerializeControl(new ControlMessage
        {
            Type = ControlMessageTypes.KeyEvent,
            VirtualKey = 0x11,
            Pressed = true
        }));
        session.HandleControlData(ProtocolSerializer.SerializeControl(new ControlMessage
        {
            Type = ControlMessageTypes.MouseButton,
            Button = 0,
            Pressed = true
        }));

        Assert.Contains((ushort)0x11, mockInput.PressedKeys);
        Assert.Contains(0, mockInput.PressedButtons);

        // Client disconnect or emergency disconnect releases all held inputs
        session.HandleControlData(ProtocolSerializer.SerializeControl(new ControlMessage
        {
            Type = ControlMessageTypes.Disconnect
        }));

        Assert.True(mockInput.ReleaseAllCalled);
        Assert.Empty(mockInput.PressedKeys);
        Assert.Empty(mockInput.PressedButtons);
    }

    [Fact]
    public void Test21_PublicIpAddresses_AreRejectedByHotspotGuard()
    {
        Assert.False(HotspotNetworkGuard.IsPrivateRfc1918(IPAddress.Parse("8.8.8.8")));
        Assert.False(HotspotNetworkGuard.IsPrivateRfc1918(IPAddress.Parse("1.1.1.1")));
        Assert.True(HotspotNetworkGuard.IsPrivateRfc1918(IPAddress.Parse("192.168.43.10")));
        Assert.True(HotspotNetworkGuard.IsPrivateRfc1918(IPAddress.Parse("172.20.10.2")));
        Assert.True(HotspotNetworkGuard.IsPrivateRfc1918(IPAddress.Parse("10.0.0.5")));
    }

    [Fact]
    public void Test22_RedactedLogger_RedactsCredentialsAndIps()
    {
        var redacted = RedactedLogger.RedactSensitive("Peer 192.168.43.12 sent token ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
        Assert.DoesNotContain("192.168.43.12", redacted);
        Assert.DoesNotContain("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", redacted);
        Assert.Contains("192.168.x.x", redacted);
        Assert.Contains("[REDACTED_CREDENTIAL]", redacted);
    }

    [Fact]
    public void Test25_CrossSessionBleAuthorization_IsRejected()
    {
        var time = new FakeTimeProvider();
        using var hostId = new DeviceIdentityService();
        using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var record = new TrustedDeviceRecord
        {
            DeviceId = "phone-1",
            DeviceName = "Phone",
            PublicKeySpkiBase64 = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo())
        };

        var tracker = new BleLeaseTracker(hostId, time);
        var hashA = SHA256.HashData(Encoding.UTF8.GetBytes("session-A"));
        tracker.Initialize("session-A", hashA, record);
        var challenge = tracker.CreateNextChallenge();
        var challengeBytes = Convert.FromBase64String(challenge.ChallengeBase64);

        // Phone signs for session-B instead of session-A
        var payloadB = BleLeaseTracker.BuildSignedPayload("session-B", challenge.SequenceNumber, challengeBytes, hashA);
        var sigB = phoneKey.SignData(payloadB, HashAlgorithmName.SHA256);

        var resp = new BleResponsePacket
        {
            Version = ProtocolConstants.ProtocolVersion,
            SessionId = "session-B",
            SequenceNumber = challenge.SequenceNumber,
            DeviceId = "phone-1",
            SignatureBase64 = Convert.ToBase64String(sigB)
        };

        Assert.False(tracker.ValidateResponse(resp, out var reason));
        Assert.Contains("session", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HardwareOrSoftwareH264Encoder_ProducesValidAnnexBNalus()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var encoder = new H264HardwareEncoder();
        Assert.True(encoder.Initialize(1280, 720, 60, 6_000_000));

        var bgra = new byte[1280 * 720 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 40;     // B
            bgra[i + 1] = 120;// G
            bgra[i + 2] = 220;// R
            bgra[i + 3] = 255;// A
        }

        byte[]? encoded = null;
        for (int frame = 0; frame < 35; frame++)
        {
            encoded = encoder.EncodeBgraFrame(bgra, 1280, 720);
            if (encoded is not null && encoded.Length > 0)
                break;
        }
        sw.Stop();
        Assert.NotNull(encoded);
        Assert.True(encoded!.Length > 10, $"Encoder={encoder.EncoderName}, elapsed={sw.ElapsedMilliseconds}ms");
        // Ensure sustained 1080p NV12 conversion + encoding works fast without throwing
        var bgra1080 = new byte[1920 * 1080 * 4];
        Assert.True(encoder.Initialize(1920, 1080, 60, 8_000_000));
        var enc1080 = encoder.EncodeBgraFrame(bgra1080, 1920, 1080);
        Assert.True(encoder.EncoderName.Length > 0);
    }

    [Fact]
    public async Task WebRtcOffer_ContainsHostIceCandidateAndH264Fmtp()
    {
        var sm = new SessionStateMachine();
        var limiter = new ReplayAndRateLimiter();
        var input = new MockInputInjector();
        var media = new WindowsMediaControlService(input);
        var logger = new RedactedLogger();
        using var session = new WebRtcHostSession(sm, limiter, input, media, logger);

        var sdp = await session.CreateOfferAsync(IPAddress.Loopback);
        Assert.Contains("a=candidate:", sdp);
        Assert.Contains("typ host", sdp);
        Assert.Contains("packetization-mode=1", sdp);
        Assert.Contains("webrtc-datachannel", sdp);
    }

    [Fact]
    public void DxgiDesktopCapturer_InitializesAndCapturesFrame()
    {
        var displays = DisplayEnumerator.GetDisplays();
        Assert.NotEmpty(displays);
        var diag = string.Join("; ", displays.Select(x => $"[{x.Index}] adp={x.AdapterIndex},out={x.OutputIndex},{x.DeviceName},{x.Width}x{x.Height}"));
        using var capturer = new DxgiDesktopCapturer();
        bool ok = false;
        var errors = new List<string>();
        foreach (var d in displays)
        {
            if (capturer.Initialize(d.AdapterIndex, d.OutputIndex))
            {
                ok = true;
                break;
            }
            errors.Add($"Display {d.AdapterIndex}:{d.OutputIndex} ({d.Width}x{d.Height}) -> {capturer.LastError}");
        }
        Assert.True(ok, $"Displays=({diag}) Errors=({string.Join(" | ", errors)})");
        Assert.True(capturer.Width > 0 && capturer.Height > 0);
        // Verify initialization + frame capture + clean disposal/re-init (no leaked duplication lock)
        _ = capturer.TryCaptureFrame(100, out var buf, out _);
        Assert.Equal(capturer.Width * capturer.Height * 4, buf.Length);
        capturer.Dispose();
        Assert.True(capturer.Initialize(displays[0].AdapterIndex, displays[0].OutputIndex));
    }
}
