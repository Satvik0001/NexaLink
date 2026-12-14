using NexaLink.SharedProtocol;

namespace NexaLink.Security;

/// <summary>
/// Strict connection state machine enforcing fail-closed security prerequisites.
/// </summary>
public sealed class SessionStateMachine
{
    private readonly object _lock = new();

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public bool IsNetworkValid { get; private set; }
    public bool IsBleLeaseValid { get; private set; }
    public bool IsWindowsLocked { get; private set; }
    public string LastFailureReason { get; private set; } = string.Empty;

    public event Action<ConnectionState, string>? OnStateChanged;

    public bool CanProcessRemoteInput
    {
        get
        {
            lock (_lock)
            {
                return State == ConnectionState.Connected
                    && IsNetworkValid
                    && IsBleLeaseValid
                    && !IsWindowsLocked;
            }
        }
    }

    public bool TryTransition(ConnectionState next, string reason = "")
    {
        lock (_lock)
        {
            if (!IsTransitionAllowed(State, next))
            {
                return false;
            }

            State = next;
            if (next is ConnectionState.SecurityError or ConnectionState.SessionTerminated)
            {
                LastFailureReason = reason;
                IsBleLeaseValid = false;
            }
        }

        OnStateChanged?.Invoke(next, reason);
        return true;
    }

    public void UpdatePrerequisites(bool networkValid, bool bleLeaseValid, bool windowsLocked)
    {
        bool shouldRevoke = false;
        string reason = string.Empty;

        lock (_lock)
        {
            IsNetworkValid = networkValid;
            IsBleLeaseValid = bleLeaseValid;
            IsWindowsLocked = windowsLocked;

            if (State is ConnectionState.Connected or ConnectionState.Paused or ConnectionState.NegotiatingSecureMedia)
            {
                if (windowsLocked)
                {
                    shouldRevoke = true;
                    reason = "Windows workstation locked.";
                }
                else if (!networkValid)
                {
                    shouldRevoke = true;
                    reason = "Hotspot network interface changed or disconnected.";
                }
                else if (!bleLeaseValid && State == ConnectionState.Connected)
                {
                    shouldRevoke = true;
                    reason = "Bluetooth authorization lease expired.";
                }
            }
        }

        if (shouldRevoke)
        {
            ForceSecurityTermination(reason);
        }
    }

    public void ForceSecurityTermination(string reason)
    {
        lock (_lock)
        {
            IsBleLeaseValid = false;
            LastFailureReason = reason;
            State = ConnectionState.SessionTerminated;
        }
        OnStateChanged?.Invoke(ConnectionState.SessionTerminated, reason);
    }

    private static bool IsTransitionAllowed(ConnectionState current, ConnectionState next)
    {
        if (next == ConnectionState.SecurityError || next == ConnectionState.SessionTerminated || next == ConnectionState.Disconnected)
            return true;

        return (current, next) switch
        {
            (ConnectionState.Disconnected, ConnectionState.CheckingHotspot) => true,
            (ConnectionState.SessionTerminated, ConnectionState.CheckingHotspot) => true,
            (ConnectionState.SecurityError, ConnectionState.CheckingHotspot) => true,
            (ConnectionState.CheckingHotspot, ConnectionState.CheckingBluetooth) => true,
            (ConnectionState.CheckingBluetooth, ConnectionState.DiscoveringAuthorizedDevice) => true,
            (ConnectionState.DiscoveringAuthorizedDevice, ConnectionState.AuthenticatingDevice) => true,
            (ConnectionState.AuthenticatingDevice, ConnectionState.AwaitingAuthorization) => true,
            (ConnectionState.AuthenticatingDevice, ConnectionState.NegotiatingSecureMedia) => true, // Convenience mode
            (ConnectionState.AwaitingAuthorization, ConnectionState.NegotiatingSecureMedia) => true,
            (ConnectionState.NegotiatingSecureMedia, ConnectionState.Connected) => true,
            (ConnectionState.Connected, ConnectionState.Paused) => true,
            (ConnectionState.Paused, ConnectionState.Connected) => true,
            (ConnectionState.Paused, ConnectionState.Reconnecting) => true,
            (ConnectionState.Connected, ConnectionState.Reconnecting) => true,
            (ConnectionState.Reconnecting, ConnectionState.AuthenticatingDevice) => true,
            _ => false
        };
    }
}
