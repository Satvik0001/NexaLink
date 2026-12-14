using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NexaLink.Security;

public sealed class TrustedDeviceRecord
{
    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("publicKeySpkiBase64")]
    public string PublicKeySpkiBase64 { get; set; } = string.Empty;

    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;

    [JsonPropertyName("pairedAtUtc")]
    public DateTimeOffset PairedAtUtc { get; set; }

    [JsonPropertyName("lastConnectedUtc")]
    public DateTimeOffset? LastConnectedUtc { get; set; }

    [JsonPropertyName("isRevoked")]
    public bool IsRevoked { get; set; }
}

public interface ITrustedDeviceStore
{
    IReadOnlyList<TrustedDeviceRecord> GetDevices();
    TrustedDeviceRecord? FindActiveDevice(string deviceId);
    void AddOrUpdateDevice(TrustedDeviceRecord record);
    void UpdateLastConnected(string deviceId);
    bool RevokeDevice(string deviceId);
    void ClearAll();
}

/// <summary>
/// Persists trusted peer public identities encrypted at rest using Windows DPAPI (CurrentUser scope).
/// Never stores private keys or plaintext secrets.
/// </summary>
public sealed class TrustedDeviceStore : ITrustedDeviceStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("NexaLink.TrustedDeviceStore.v1");
    private readonly string _storePath;
    private readonly object _lock = new();
    private List<TrustedDeviceRecord> _devices = new();

    public TrustedDeviceStore(string? customDirectory = null)
    {
        var dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NexaLink",
            "Security");
        Directory.CreateDirectory(dir);
        _storePath = Path.Combine(dir, "trusted_devices.dpapi");
        Load();
    }

    public IReadOnlyList<TrustedDeviceRecord> GetDevices()
    {
        lock (_lock)
        {
            return _devices.ToList();
        }
    }

    public TrustedDeviceRecord? FindActiveDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (_lock)
        {
            return _devices.FirstOrDefault(d =>
                !d.IsRevoked &&
                string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        }
    }

    public void AddOrUpdateDevice(TrustedDeviceRecord record)
    {
        lock (_lock)
        {
            _devices.RemoveAll(d => string.Equals(d.DeviceId, record.DeviceId, StringComparison.Ordinal));
            _devices.Add(record);
            Save();
        }
    }

    public void UpdateLastConnected(string deviceId)
    {
        lock (_lock)
        {
            var dev = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (dev is not null)
            {
                dev.LastConnectedUtc = DateTimeOffset.UtcNow;
                Save();
            }
        }
    }

    public bool RevokeDevice(string deviceId)
    {
        lock (_lock)
        {
            var dev = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (dev is null) return false;
            dev.IsRevoked = true;
            Save();
            return true;
        }
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _devices.Clear();
            Save();
        }
    }

    private void Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_storePath))
            {
                _devices = new List<TrustedDeviceRecord>();
                return;
            }

            try
            {
                var protectedBytes = File.ReadAllBytes(_storePath);
                var plainBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
                _devices = JsonSerializer.Deserialize<List<TrustedDeviceRecord>>(plainBytes) ?? new List<TrustedDeviceRecord>();
            }
            catch
            {
                // Fail closed if store is corrupted or tampered with
                _devices = new List<TrustedDeviceRecord>();
            }
        }
    }

    private void Save()
    {
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(_devices);
        var protectedBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_storePath, protectedBytes);
    }
}
