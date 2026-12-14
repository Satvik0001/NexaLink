using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NexaLink.Security;

public sealed record HotspotInterfaceInfo(
    string InterfaceId,
    string InterfaceName,
    string Description,
    IPAddress LocalIpAddress,
    IPAddress SubnetMask,
    IPAddress? GatewayIpAddress,
    bool IsLikelyPhoneHotspot,
    string DiagnosticNote);

public interface IHotspotNetworkGuard : IDisposable
{
    HotspotInterfaceInfo? ActiveBoundInterface { get; }
    event Action<string>? OnNetworkInvalidated;
    IReadOnlyList<HotspotInterfaceInfo> DiscoverCandidateWifiInterfaces();
    bool TryBindToHotspotInterface(IPAddress? preferredIp, out HotspotInterfaceInfo? boundInfo, out string diagnostic);
    bool IsPeerInSameSubnet(IPAddress peerIp);
    void Unbind();
}

/// <summary>
/// Enforces hotspot-only local network binding.
/// Rejects Ethernet, VPNs, virtual adapters (Hyper-V/VMware/WSL/Tailscale/WireGuard), and public/internet routes.
/// Monitors network changes and revokes active sessions immediately on interface or IP change.
/// </summary>
public sealed class HotspotNetworkGuard : IHotspotNetworkGuard
{
    private static readonly string[] VirtualOrVpnKeywords =
    {
        "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "vbox",
        "wsl", "tailscale", "wireguard", "openvpn", "nordlynx", "zerotier",
        "hamachi", "loopback", "teredo", "isatap", "bluetooth"
    };

    private readonly object _lock = new();
    private HotspotInterfaceInfo? _bound;
    private bool _monitoring;

    public HotspotInterfaceInfo? ActiveBoundInterface
    {
        get { lock (_lock) return _bound; }
    }

    public event Action<string>? OnNetworkInvalidated;

    public HotspotNetworkGuard()
    {
        NetworkChange.NetworkAddressChanged += HandleNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += HandleNetworkAvailabilityChanged;
        _monitoring = true;
    }

    public IReadOnlyList<HotspotInterfaceInfo> DiscoverCandidateWifiInterfaces()
    {
        var results = new List<HotspotInterfaceInfo>();

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
                continue;

            if (ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211)
                continue;

            var descLower = (ni.Description + " " + ni.Name).ToLowerInvariant();
            if (VirtualOrVpnKeywords.Any(k => descLower.Contains(k, StringComparison.Ordinal)))
                continue;

            var ipProps = ni.GetIPProperties();
            var unicast = ipProps.UnicastAddresses
                .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivateRfc1918(u.Address));

            if (unicast is null)
                continue;

            var gateway = ipProps.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && IsPrivateRfc1918(a));

            bool likelyHotspot = gateway is not null && IsTypicalMobileHotspotSubnet(unicast.Address, gateway);
            string note = likelyHotspot
                ? $"Private Wi-Fi subnet {unicast.Address} via gateway {gateway} (compatible with mobile hotspot)."
                : gateway is not null
                    ? $"Private Wi-Fi {unicast.Address} via gateway {gateway}. Verify this is your phone's hotspot."
                    : $"Wi-Fi {unicast.Address} has no IPv4 gateway.";

            results.Add(new HotspotInterfaceInfo(
                ni.Id,
                ni.Name,
                ni.Description,
                unicast.Address,
                unicast.IPv4Mask,
                gateway,
                likelyHotspot,
                note));
        }

        return results;
    }

    public bool TryBindToHotspotInterface(IPAddress? preferredIp, out HotspotInterfaceInfo? boundInfo, out string diagnostic)
    {
        var candidates = DiscoverCandidateWifiInterfaces();
        if (candidates.Count == 0)
        {
            boundInfo = null;
            diagnostic = "No active private Wi-Fi interface found. Connect Windows to your phone's personal hotspot.";
            return false;
        }

        HotspotInterfaceInfo? selected = preferredIp is not null
            ? candidates.FirstOrDefault(c => c.LocalIpAddress.Equals(preferredIp))
            : candidates.FirstOrDefault(c => c.IsLikelyPhoneHotspot) ?? candidates[0];

        if (selected is null)
        {
            boundInfo = null;
            diagnostic = $"Preferred hotspot IP {preferredIp} is not active on any Wi-Fi adapter.";
            return false;
        }

        lock (_lock)
        {
            _bound = selected;
        }

        boundInfo = selected;
        diagnostic = selected.DiagnosticNote;
        return true;
    }

    public bool IsPeerInSameSubnet(IPAddress peerIp)
    {
        if (peerIp.AddressFamily != AddressFamily.InterNetwork)
            return false;

        if (!IsPrivateRfc1918(peerIp))
            return false;

        HotspotInterfaceInfo? current;
        lock (_lock) current = _bound;
        if (current is null) return false;

        var localBytes = current.LocalIpAddress.GetAddressBytes();
        var maskBytes = current.SubnetMask.GetAddressBytes();
        var peerBytes = peerIp.GetAddressBytes();

        for (int i = 0; i < 4; i++)
        {
            if ((localBytes[i] & maskBytes[i]) != (peerBytes[i] & maskBytes[i]))
                return false;
        }

        return true;
    }

    public void Unbind()
    {
        lock (_lock)
        {
            _bound = null;
        }
    }

    private void HandleNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable)
        {
            Invalidate("Network availability lost.");
            return;
        }
        VerifyBoundInterfaceStillValid();
    }

    private void HandleNetworkChanged(object? sender, EventArgs e)
    {
        VerifyBoundInterfaceStillValid();
    }

    private void VerifyBoundInterfaceStillValid()
    {
        HotspotInterfaceInfo? current;
        lock (_lock) current = _bound;
        if (current is null) return;

        var candidates = DiscoverCandidateWifiInterfaces();
        var match = candidates.FirstOrDefault(c =>
            c.InterfaceId == current.InterfaceId &&
            c.LocalIpAddress.Equals(current.LocalIpAddress));

        if (match is null)
        {
            Invalidate("Hotspot Wi-Fi interface disconnected or IP address changed.");
        }
    }

    private void Invalidate(string reason)
    {
        lock (_lock)
        {
            if (_bound is null) return;
            _bound = null;
        }
        OnNetworkInvalidated?.Invoke(reason);
    }

    public static bool IsPrivateRfc1918(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        return false;
    }

    private static bool IsTypicalMobileHotspotSubnet(IPAddress localIp, IPAddress gateway)
    {
        var g = gateway.GetAddressBytes();
        // Common Android / iOS hotspot subnets: 192.168.43.x, 192.168.x.1, 172.20.10.x, 10.x.x.1
        return (g[0] == 192 && g[1] == 168) ||
               (g[0] == 172 && g[1] == 20 && g[2] == 10) ||
               g[0] == 10;
    }

    public void Dispose()
    {
        if (_monitoring)
        {
            NetworkChange.NetworkAddressChanged -= HandleNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= HandleNetworkAvailabilityChanged;
            _monitoring = false;
        }
    }
}
