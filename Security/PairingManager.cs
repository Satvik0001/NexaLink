using System.Security.Cryptography;
using System.Text;
using NexaLink.SharedProtocol;

namespace NexaLink.Security;

/// <summary>
/// Manages short-lived, single-use QR pairing tokens and Short Authentication String (SAS) verification codes.
/// </summary>
public sealed class PairingManager
{
    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider;
    private byte[]? _activeToken;
    private DateTimeOffset _expiresAtUtc;
    private bool _tokenConsumed;

    public PairingManager(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public PairingQrPayload CreatePairingSession(
        string hostName,
        string hostIp,
        int port,
        IDeviceIdentityService hostIdentity,
        int ttlSeconds = ProtocolConstants.DefaultPairingTokenTtlSeconds)
    {
        if (ttlSeconds <= 0 || ttlSeconds > ProtocolConstants.MaxPairingTokenTtlSeconds)
            ttlSeconds = ProtocolConstants.DefaultPairingTokenTtlSeconds;

        lock (_lock)
        {
            _activeToken = RandomNumberGenerator.GetBytes(32);
            _expiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(ttlSeconds);
            _tokenConsumed = false;

            return new PairingQrPayload
            {
                Version = ProtocolConstants.ProtocolVersion,
                HostName = hostName,
                HostIp = hostIp,
                Port = port,
                HostFingerprint = hostIdentity.Fingerprint,
                HostPublicKeySpkiBase64 = Convert.ToBase64String(hostIdentity.PublicKeySpki),
                OneTimeTokenBase64 = Convert.ToBase64String(_activeToken),
                ExpiresAtUnixSeconds = _expiresAtUtc.ToUnixTimeSeconds(),
                BleServiceUuid = ProtocolConstants.BleServiceUuid.ToString()
            };
        }
    }

    public bool TryValidateAndConsumeToken(string tokenBase64, out string failureReason)
    {
        failureReason = string.Empty;
        byte[] provided;
        try
        {
            provided = Convert.FromBase64String(tokenBase64);
        }
        catch
        {
            failureReason = "Malformed pairing token.";
            return false;
        }

        lock (_lock)
        {
            if (_activeToken is null)
            {
                failureReason = "No active pairing session.";
                return false;
            }

            if (_tokenConsumed)
            {
                failureReason = "Pairing token has already been used.";
                return false;
            }

            if (_timeProvider.GetUtcNow() > _expiresAtUtc)
            {
                _activeToken = null;
                failureReason = "Pairing token has expired.";
                return false;
            }

            if (!CryptographicOperations.FixedTimeEquals(provided, _activeToken))
            {
                failureReason = "Invalid pairing token.";
                return false;
            }

            // Single-use: consume immediately
            _tokenConsumed = true;
            _activeToken = null;
            return true;
        }
    }

    /// <summary>
    /// Derives a deterministic 6-digit SAS verification code from both public keys and nonces.
    /// Both Windows and Android compute this independently and require physical confirmation on Windows.
    /// </summary>
    public static string ComputeSasCode(
        ReadOnlySpan<byte> hostPubKeySpki,
        ReadOnlySpan<byte> clientPubKeySpki,
        ReadOnlySpan<byte> clientNonce,
        string tokenBase64)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(hostPubKeySpki);
        sha.AppendData(clientPubKeySpki);
        sha.AppendData(clientNonce);
        sha.AppendData(Encoding.UTF8.GetBytes(tokenBase64));
        var hash = sha.GetHashAndReset();
        uint value = BitConverter.ToUInt32(hash, 0) % 1_000_000;
        return value.ToString("D6");
    }
}
