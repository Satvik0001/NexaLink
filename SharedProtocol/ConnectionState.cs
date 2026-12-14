namespace NexaLink.SharedProtocol;

/// <summary>
/// Strict connection state machine states.
/// Remote commands are ONLY processed when in Connected AND both network and BLE leases are valid.
/// </summary>
public enum ConnectionState
{
    Disconnected = 0,
    CheckingHotspot = 1,
    CheckingBluetooth = 2,
    DiscoveringAuthorizedDevice = 3,
    AuthenticatingDevice = 4,
    AwaitingAuthorization = 5,
    NegotiatingSecureMedia = 6,
    Connected = 7,
    Paused = 8,
    Reconnecting = 9,
    SessionTerminated = 10,
    SecurityError = 11
}

/// <summary>
/// Quality profiles for real-time screen streaming.
/// </summary>
public enum QualityProfile
{
    Auto = 0,
    BatterySaver = 1,   // 480p @ 15fps, 0.5-1.5 Mbps
    Balanced = 2,       // 720p @ 30fps, 2-4 Mbps
    HighQuality = 3,    // 1080p @ 30fps, 4-8 Mbps
    Performance = 4     // Up to 1080p @ 60fps, 8-15 Mbps
}

/// <summary>
/// Mouse interaction mode on the mobile client.
/// </summary>
public enum MouseMode
{
    DirectTouch = 0,
    VirtualTrackpad = 1
}
