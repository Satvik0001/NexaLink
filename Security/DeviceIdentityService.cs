using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NexaLink.Security;

public interface IDeviceIdentityService : IDisposable
{
    string KeyStorageProvider { get; }
    bool IsHardwareBacked { get; }
    byte[] PublicKeySpki { get; }
    string Fingerprint { get; }
    byte[] SignData(ReadOnlySpan<byte> data);
    bool VerifySignature(ReadOnlySpan<byte> publicKeySpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature);
    X509Certificate2 GetOrCreateTransportCertificate();
    void RegenerateIdentity();
}

/// <summary>
/// Manages the Windows host's unique ECDSA P-256 cryptographic identity using Windows CNG.
/// Prefers TPM-backed Platform Crypto Provider when available, falling back to CNG Software KSP in user scope.
/// </summary>
public sealed class DeviceIdentityService : IDeviceIdentityService
{
    private const string KeyName = "NexaLink_Host_Identity_P256";
    private ECDsaCng? _ecdsa;
    private X509Certificate2? _transportCert;

    public string KeyStorageProvider { get; private set; } = "Unknown";
    public bool IsHardwareBacked { get; private set; }
    public byte[] PublicKeySpki { get; private set; } = Array.Empty<byte>();
    public string Fingerprint { get; private set; } = string.Empty;

    public DeviceIdentityService()
    {
        LoadOrCreateKey();
    }

    private void LoadOrCreateKey()
    {
        _ecdsa?.Dispose();
        _transportCert?.Dispose();
        _transportCert = null;

        // Try TPM-backed KSP first, then standard user-scope Software KSP
        if (TryOpenOrCreate(CngProvider.MicrosoftPlatformCryptoProvider, out var tpmKey))
        {
            _ecdsa = new ECDsaCng(tpmKey);
            KeyStorageProvider = "Microsoft Platform Crypto Provider (TPM)";
            IsHardwareBacked = true;
        }
        else if (TryOpenOrCreate(CngProvider.MicrosoftSoftwareKeyStorageProvider, out var swKey))
        {
            _ecdsa = new ECDsaCng(swKey);
            KeyStorageProvider = "Microsoft Software Key Storage Provider (CNG)";
            IsHardwareBacked = false;
        }
        else
        {
            // Ephemeral fallback only if CNG persisted key creation is blocked by policy
            _ecdsa = new ECDsaCng(ECCurve.NamedCurves.nistP256);
            KeyStorageProvider = "Ephemeral CNG (NIST P-256)";
            IsHardwareBacked = false;
        }

        PublicKeySpki = _ecdsa.ExportSubjectPublicKeyInfo();
        Fingerprint = ComputeFingerprint(PublicKeySpki);
    }

    private static bool TryOpenOrCreate(CngProvider provider, out CngKey key)
    {
        key = null!;
        try
        {
            if (CngKey.Exists(KeyName, provider, CngKeyOpenOptions.None))
            {
                key = CngKey.Open(KeyName, provider, CngKeyOpenOptions.None);
                return true;
            }

            var creationParams = new CngKeyCreationParameters
            {
                Provider = provider,
                KeyUsage = CngKeyUsages.Signing,
                ExportPolicy = CngExportPolicies.None
            };
            key = CngKey.Create(CngAlgorithm.ECDsaP256, KeyName, creationParams);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public byte[] SignData(ReadOnlySpan<byte> data)
    {
        if (_ecdsa is null) throw new ObjectDisposedException(nameof(DeviceIdentityService));
        return _ecdsa.SignData(data, HashAlgorithmName.SHA256);
    }

    public bool VerifySignature(ReadOnlySpan<byte> publicKeySpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var peerKey = ECDsa.Create();
            peerKey.ImportSubjectPublicKeyInfo(publicKeySpki, out _);
            // .NET SignData emits IEEE P1363 (64B), whereas Android SHA256withECDSA emits RFC 3279 ASN.1 DER
            return peerKey.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                || peerKey.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    public X509Certificate2 GetOrCreateTransportCertificate()
    {
        if (_transportCert is not null) return _transportCert;
        if (_ecdsa is null) throw new ObjectDisposedException(nameof(DeviceIdentityService));

        var req = new CertificateRequest(
            $"CN=NexaLink-Host-{Fingerprint[..12]}",
            _ecdsa,
            HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));

        var now = DateTimeOffset.UtcNow;
        // Keep direct handle to the CNG/TPM private key (TPM keys are non-exportable to PFX)
        _transportCert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
        return _transportCert;
    }

    public void RegenerateIdentity()
    {
        TryDeleteKey(CngProvider.MicrosoftPlatformCryptoProvider);
        TryDeleteKey(CngProvider.MicrosoftSoftwareKeyStorageProvider);
        LoadOrCreateKey();
    }

    private static void TryDeleteKey(CngProvider provider)
    {
        try
        {
            if (CngKey.Exists(KeyName, provider, CngKeyOpenOptions.None))
            {
                using var k = CngKey.Open(KeyName, provider, CngKeyOpenOptions.None);
                k.Delete();
            }
        }
        catch
        {
            // Ignore if provider unavailable
        }
    }

    public static string ComputeFingerprint(ReadOnlySpan<byte> spki)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(spki, hash);
        return Convert.ToHexString(hash);
    }

    public void Dispose()
    {
        _transportCert?.Dispose();
        _ecdsa?.Dispose();
    }
}
