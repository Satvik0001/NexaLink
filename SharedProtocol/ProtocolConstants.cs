namespace NexaLink.SharedProtocol;

/// <summary>
/// Versioned constants, UUIDs, and strict security bounds for the NexaLink protocol.
/// </summary>
public static class ProtocolConstants
{
    public const int ProtocolVersion = 1;

    // Default local signaling port (bound strictly to the verified hotspot interface, never 0.0.0.0)
    public const int DefaultSignalingPort = 47890;

    // Connectivity PoC diagnostic port
    public const int ConnectivityPocPort = 47891;

    // Pairing & session security limits
    public const int DefaultPairingTokenTtlSeconds = 60;
    public const int MaxPairingTokenTtlSeconds = 120;
    public const int BleChallengeBytes = 32;
    public const int BleAuthorizationLeaseSeconds = 10;
    public const int BleHeartbeatIntervalSeconds = 3;
    public const int SessionIdleTimeoutSeconds = 900; // 15 minutes
    public const int ConvenienceWindowMaxMinutes = 30;

    // Strict payload limits to prevent DoS / memory exhaustion
    public const int MaxSignalingMessageBytes = 64 * 1024;
    public const int MaxControlMessageBytes = 4 * 1024;
    public const int MaxClipboardTextBytes = 16 * 1024;
    public const int MaxDeviceNameLength = 64;
    public const int MaxInputsPerSecond = 600;
    public const int MaxAuthFailuresBeforeLockout = 5;
    public const int AuthLockoutSeconds = 60;

    // NexaLink BLE GATT Service & Characteristic UUIDs
    public static readonly Guid BleServiceUuid = Guid.Parse("7E3B1000-4A9D-4F1E-9C82-1A2B3C4D5E00");
    public static readonly Guid BleChallengeCharUuid = Guid.Parse("7E3B1001-4A9D-4F1E-9C82-1A2B3C4D5E01");
    public static readonly Guid BleResponseCharUuid = Guid.Parse("7E3B1002-4A9D-4F1E-9C82-1A2B3C4D5E02");
    public static readonly Guid BleLeaseStatusCharUuid = Guid.Parse("7E3B1003-4A9D-4F1E-9C82-1A2B3C4D5E03");

    // WebRTC DataChannel labels
    public const string ControlReliableChannel = "nexalink-ctrl-reliable";
    public const string MouseUnreliableChannel = "nexalink-mouse-unreliable";
    public const string StatsChannel = "nexalink-stats";
}
