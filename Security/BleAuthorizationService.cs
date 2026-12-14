using System.Security.Cryptography;
using System.Text;
using NexaLink.SharedProtocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace NexaLink.Security;

public interface IBleAuthorizationService : IDisposable
{
    bool IsLeaseValid { get; }
    long RemainingLeaseMs { get; }
    string StatusMessage { get; }
    event Action<string>? OnAuthorizationLost;
    event Action<bool, long>? OnLeaseUpdated;

    Task<bool> StartSessionAuthorizationAsync(
        string sessionId,
        byte[] sessionBindingHash,
        TrustedDeviceRecord trustedDevice,
        CancellationToken ct);

    void Stop();
}

/// <summary>
/// Pure-logic BLE challenge-response & lease tracker, testable independently of physical Bluetooth radios.
/// Binds every BLE challenge to the exact active Wi-Fi streaming session ID and DTLS binding hash.
/// </summary>
public sealed class BleLeaseTracker
{
    private readonly IDeviceIdentityService _verifier;
    private readonly TimeProvider _timeProvider;
    private readonly object _lock = new();

    private string _sessionId = string.Empty;
    private byte[] _sessionBindingHash = Array.Empty<byte>();
    private byte[] _trustedPublicKeySpki = Array.Empty<byte>();
    private string _trustedDeviceId = string.Empty;
    private long _sequence;
    private byte[]? _pendingChallenge;
    private DateTimeOffset _leaseExpiresAtUtc = DateTimeOffset.MinValue;

    public BleLeaseTracker(IDeviceIdentityService verifier, TimeProvider? timeProvider = null)
    {
        _verifier = verifier;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Initialize(string sessionId, byte[] sessionBindingHash, TrustedDeviceRecord trustedDevice)
    {
        lock (_lock)
        {
            _sessionId = sessionId;
            _sessionBindingHash = sessionBindingHash.ToArray();
            _trustedDeviceId = trustedDevice.DeviceId;
            _trustedPublicKeySpki = Convert.FromBase64String(trustedDevice.PublicKeySpkiBase64);
            _sequence = 0;
            _pendingChallenge = null;
            _leaseExpiresAtUtc = DateTimeOffset.MinValue;
        }
    }

    public BleChallengePacket CreateNextChallenge()
    {
        lock (_lock)
        {
            _sequence++;
            _pendingChallenge = RandomNumberGenerator.GetBytes(ProtocolConstants.BleChallengeBytes);
            return new BleChallengePacket
            {
                Version = ProtocolConstants.ProtocolVersion,
                SessionId = _sessionId,
                SequenceNumber = _sequence,
                ChallengeBase64 = Convert.ToBase64String(_pendingChallenge),
                ActiveSessionBindingHashBase64 = Convert.ToBase64String(_sessionBindingHash)
            };
        }
    }

    public bool ValidateResponse(BleResponsePacket response, out string reason)
    {
        reason = string.Empty;
        lock (_lock)
        {
            if (_pendingChallenge is null)
            {
                reason = "No pending BLE challenge.";
                return false;
            }

            if (response.Version != ProtocolConstants.ProtocolVersion)
            {
                reason = "Unsupported BLE protocol version.";
                return false;
            }

            if (!string.Equals(response.SessionId, _sessionId, StringComparison.Ordinal))
            {
                reason = "BLE response session ID mismatch (cross-session replay rejected).";
                return false;
            }

            if (response.SequenceNumber != _sequence)
            {
                reason = "BLE response sequence mismatch (replay/stale rejected).";
                return false;
            }

            if (!string.Equals(response.DeviceId, _trustedDeviceId, StringComparison.Ordinal))
            {
                reason = "BLE response from untrusted device ID.";
                return false;
            }

            byte[] signature;
            try
            {
                signature = Convert.FromBase64String(response.SignatureBase64);
            }
            catch
            {
                reason = "Malformed BLE signature.";
                return false;
            }

            // Canonical signed message: sessionId || seq (8B LE) || challenge (32B) || sessionBindingHash
            var signedPayload = BuildSignedPayload(_sessionId, _sequence, _pendingChallenge, _sessionBindingHash);
            if (!_verifier.VerifySignature(_trustedPublicKeySpki, signedPayload, signature))
            {
                reason = "BLE ECDSA signature verification failed.";
                return false;
            }

            _pendingChallenge = null;
            _leaseExpiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(ProtocolConstants.BleAuthorizationLeaseSeconds);
            return true;
        }
    }

    public bool IsLeaseValid(out long remainingMs)
    {
        lock (_lock)
        {
            var rem = (_leaseExpiresAtUtc - _timeProvider.GetUtcNow()).TotalMilliseconds;
            if (rem > 0)
            {
                remainingMs = (long)rem;
                return true;
            }
            remainingMs = 0;
            return false;
        }
    }

    public void Revoke()
    {
        lock (_lock)
        {
            _leaseExpiresAtUtc = DateTimeOffset.MinValue;
            _pendingChallenge = null;
        }
    }

    public static byte[] BuildSignedPayload(string sessionId, long seq, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> sessionHash)
    {
        var sidBytes = Encoding.UTF8.GetBytes(sessionId);
        var buf = new byte[sidBytes.Length + 8 + challenge.Length + sessionHash.Length];
        sidBytes.CopyTo(buf, 0);
        BitConverter.TryWriteBytes(buf.AsSpan(sidBytes.Length, 8), seq);
        challenge.CopyTo(buf.AsSpan(sidBytes.Length + 8));
        sessionHash.CopyTo(buf.AsSpan(sidBytes.Length + 8 + challenge.Length));
        return buf;
    }
}

/// <summary>
/// Windows BLE GATT Client implementation using Windows.Devices.Bluetooth APIs.
/// Discovers the paired Android phone advertising NexaLink's GATT Service UUID,
/// performs continuous rotating ECDSA challenge-response, and enforces the 10-second lease.
/// </summary>
public sealed class WindowsBleAuthorizationService : IBleAuthorizationService
{
    private readonly BleLeaseTracker _tracker;
    private readonly RedactedLogger _logger;
    private CancellationTokenSource? _cts;
    private BluetoothLEDevice? _bleDevice;
    private GattSession? _gattSession;
    private GattDeviceService? _gattService;
    private GattCharacteristic? _challengeChar;
    private GattCharacteristic? _responseChar;
    private Task? _heartbeatTask;

    public bool IsLeaseValid => _tracker.IsLeaseValid(out _);
    public long RemainingLeaseMs => _tracker.IsLeaseValid(out var ms) ? ms : 0;
    public string StatusMessage { get; private set; } = "Bluetooth Idle";

    public event Action<string>? OnAuthorizationLost;
    public event Action<bool, long>? OnLeaseUpdated;

    public WindowsBleAuthorizationService(IDeviceIdentityService identityService, RedactedLogger logger)
    {
        _tracker = new BleLeaseTracker(identityService);
        _logger = logger;
    }

    public async Task<bool> StartSessionAuthorizationAsync(
        string sessionId,
        byte[] sessionBindingHash,
        TrustedDeviceRecord trustedDevice,
        CancellationToken ct)
    {
        Stop();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _tracker.Initialize(sessionId, sessionBindingHash, trustedDevice);
        StatusMessage = "Scanning for authorized phone via BLE...";

        try
        {
            ulong? bleAddress = await DiscoverNexaLinkBleDeviceAsync(TimeSpan.FromSeconds(10), _cts.Token);
            if (bleAddress is null)
            {
                StatusMessage = "Authorized phone BLE service not found. Ensure Bluetooth is enabled and NexaLink Mobile is open.";
                return false;
            }

            _bleDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(bleAddress.Value);
            if (_bleDevice is null)
            {
                StatusMessage = "Failed to open BLE device handle.";
                _logger.LogSecurity(StatusMessage);
                return false;
            }

            // Open GattSession so Windows negotiates larger ATT MTU (up to 517 bytes) with Android
            _gattSession = await GattSession.FromDeviceIdAsync(_bleDevice.BluetoothDeviceId);
            if (_gattSession is not null)
            {
                _gattSession.MaintainConnection = true;
            }
            _logger.LogInfo($"BLE GATT connected (MaxPduSize: {_gattSession?.MaxPduSize ?? 23}).");

            GattDeviceServicesResult? servicesResult = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                servicesResult = await _bleDevice.GetGattServicesForUuidAsync(ProtocolConstants.BleServiceUuid, BluetoothCacheMode.Uncached);
                if (servicesResult.Status == GattCommunicationStatus.Success && servicesResult.Services.Count > 0)
                    break;
                await Task.Delay(350, _cts.Token);
            }

            if (servicesResult is null || servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                StatusMessage = $"NexaLink BLE GATT service unavailable on peer ({servicesResult?.Status}).";
                _logger.LogSecurity(StatusMessage);
                return false;
            }

            _gattService = servicesResult.Services[0];
            var charsResult = await _gattService.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
            if (charsResult.Status != GattCommunicationStatus.Success)
            {
                StatusMessage = "Failed to enumerate BLE GATT characteristics.";
                return false;
            }

            _challengeChar = charsResult.Characteristics.FirstOrDefault(c => c.Uuid == ProtocolConstants.BleChallengeCharUuid);
            _responseChar = charsResult.Characteristics.FirstOrDefault(c => c.Uuid == ProtocolConstants.BleResponseCharUuid);

            if (_challengeChar is null || _responseChar is null)
            {
                StatusMessage = "Required NexaLink BLE characteristics missing.";
                return false;
            }

            // Perform initial challenge-response before declaring Connected
            bool initialOk = await PerformSingleChallengeCycleAsync(_cts.Token);
            if (!initialOk)
            {
                StatusMessage = "Initial BLE cryptographic challenge-response failed.";
                return false;
            }

            StatusMessage = "BLE Authenticated";
            _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token), _cts.Token);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogSecurity($"BLE authorization error: {ex.GetType().Name}");
            StatusMessage = "Bluetooth authorization failed.";
            return false;
        }
    }

    private async Task<ulong?> DiscoverNexaLinkBleDeviceAsync(TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ulong?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };
        watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(ProtocolConstants.BleServiceUuid);

        watcher.Received += (_, args) =>
        {
            tcs.TrySetResult(args.BluetoothAddress);
        };

        using var reg = ct.Register(() => tcs.TrySetResult(null));
        using var timer = new Timer(_ => tcs.TrySetResult(null), null, timeout, Timeout.InfiniteTimeSpan);

        watcher.Start();
        try
        {
            return await tcs.Task;
        }
        finally
        {
            watcher.Stop();
        }
    }

    private async Task<bool> PerformSingleChallengeCycleAsync(CancellationToken ct)
    {
        if (_challengeChar is null || _responseChar is null) return false;

        var challenge = _tracker.CreateNextChallenge();
        var challengeJson = ProtocolSerializer.Serialize(challenge);
        var writer = new DataWriter();
        writer.WriteBytes(Encoding.UTF8.GetBytes(challengeJson));

        var writeStatus = await _challengeChar.WriteValueAsync(writer.DetachBuffer(), GattWriteOption.WriteWithResponse);
        if (writeStatus != GattCommunicationStatus.Success)
        {
            _logger.LogSecurity($"BLE challenge write failed: {writeStatus}");
            return false;
        }

        // Small wait for phone ECDSA signing in Android Keystore
        await Task.Delay(150, ct);

        var readResult = await _responseChar.ReadValueAsync(BluetoothCacheMode.Uncached);
        if (readResult.Status != GattCommunicationStatus.Success)
        {
            _logger.LogSecurity($"BLE response read failed: {readResult.Status}");
            return false;
        }

        var reader = DataReader.FromBuffer(readResult.Value);
        var bytes = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(bytes);
        var responseJson = Encoding.UTF8.GetString(bytes);

        if (!ProtocolSerializer.TryDeserialize<BleResponsePacket>(responseJson, 2048, out var response) || response is null)
        {
            _logger.LogSecurity($"BLE response JSON invalid (length {bytes.Length}B).");
            return false;
        }

        if (!_tracker.ValidateResponse(response, out var reason))
        {
            _logger.LogSecurity($"BLE challenge rejected: {reason}");
            return false;
        }

        _tracker.IsLeaseValid(out var remMs);
        OnLeaseUpdated?.Invoke(true, remMs);
        return true;
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(ProtocolConstants.BleHeartbeatIntervalSeconds), ct);
                bool ok = false;
                try
                {
                    ok = await PerformSingleChallengeCycleAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    ok = false;
                }

                if (!ok && !_tracker.IsLeaseValid(out _))
                {
                    StatusMessage = "Bluetooth authorization lease expired.";
                    OnLeaseUpdated?.Invoke(false, 0);
                    OnAuthorizationLost?.Invoke("Bluetooth presence verification lost or failed.");
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _tracker.Revoke();
        _gattService?.Dispose();
        _gattService = null;
        _gattSession?.Dispose();
        _gattSession = null;
        _bleDevice?.Dispose();
        _bleDevice = null;
        _challengeChar = null;
        _responseChar = null;
        StatusMessage = "Bluetooth Idle";
    }

    public void Dispose() => Stop();
}
