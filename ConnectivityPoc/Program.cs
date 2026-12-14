using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using NexaLink.Security;
using NexaLink.SharedProtocol;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Radios;

namespace NexaLink.ConnectivityPoc;

/// <summary>
/// Phase 1 Connectivity Proof-of-Concept:
/// Verifies hotspot-local bidirectional TCP/UDP communication and BLE availability,
/// and diagnoses OEM hotspot AP-isolation or firewall restrictions without ever falling back to the internet.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.WriteLine("=== NexaLink Phase 1 Connectivity Proof-of-Concept ===");
        Console.WriteLine("Checking local hotspot Wi-Fi and Bluetooth LE prerequisites...\n");

        using var guard = new HotspotNetworkGuard();
        var candidates = guard.DiscoverCandidateWifiInterfaces();

        if (candidates.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[FAIL] No active private Wi-Fi interface detected.");
            Console.ResetColor();
            Console.WriteLine("Action: Enable your Android personal hotspot and connect this Windows laptop to it.");
            return 1;
        }

        foreach (var c in candidates)
        {
            Console.WriteLine($"[WIFI] {c.InterfaceName} ({c.Description})");
            Console.WriteLine($"       Local IP : {c.LocalIpAddress} / Mask: {c.SubnetMask}");
            Console.WriteLine($"       Gateway  : {c.GatewayIpAddress?.ToString() ?? "None"}");
            Console.WriteLine($"       Status   : {c.DiagnosticNote}\n");
        }

        if (!guard.TryBindToHotspotInterface(null, out var bound, out var diag) || bound is null)
        {
            Console.WriteLine($"[FAIL] Could not bind to hotspot interface: {diag}");
            return 1;
        }

        // 1. Check Gateway reachability (verifies L2/L3 link to phone hotspot)
        if (bound.GatewayIpAddress is not null)
        {
            using var ping = new Ping();
            try
            {
                var reply = await ping.SendPingAsync(bound.GatewayIpAddress, 2000);
                Console.WriteLine(reply.Status == IPStatus.Success
                    ? $"[OK] Hotspot gateway {bound.GatewayIpAddress} reachable (RTT: {reply.RoundtripTime} ms)."
                    : $"[WARN] Hotspot gateway {bound.GatewayIpAddress} did not reply to ICMP ({reply.Status}). Some phones block ICMP; testing TCP/UDP next.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WARN] ICMP ping failed: {ex.Message}");
            }
        }

        // 2. Check Bluetooth Radio state
        try
        {
            var radios = await Radio.GetRadiosAsync();
            var bt = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            if (bt is null)
            {
                Console.WriteLine("[FAIL] No Bluetooth adapter found on this Windows machine.");
            }
            else
            {
                Console.WriteLine(bt.State == RadioState.On
                    ? $"[OK] Bluetooth radio '{bt.Name}' is ON."
                    : $"[WARN] Bluetooth radio '{bt.Name}' is {bt.State}. Enable Bluetooth for NexaLink.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WARN] Could not query Bluetooth radio state: {ex.Message}");
        }

        // 3. Start local TCP/UDP Echo Listener bound strictly to bound.LocalIpAddress
        Console.WriteLine($"\n[POC] Binding local TCP/UDP listener to {bound.LocalIpAddress}:{ProtocolConstants.ConnectivityPocPort}...");
        Console.WriteLine("      (Never binding to 0.0.0.0 / internet interfaces)");
        Console.WriteLine("      Run the NexaLink Mobile Connectivity Check or press Ctrl+C to exit.\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var tcpTask = RunTcpEchoAsync(bound.LocalIpAddress, ProtocolConstants.ConnectivityPocPort, guard, cts.Token);
        var udpTask = RunUdpEchoAsync(bound.LocalIpAddress, ProtocolConstants.ConnectivityPocPort, guard, cts.Token);
        var bleTask = ScanBleOnceAsync(cts.Token);

        await Task.WhenAll(tcpTask, udpTask, bleTask);
        return 0;
    }

    private static async Task RunTcpEchoAsync(IPAddress localIp, int port, HotspotNetworkGuard guard, CancellationToken ct)
    {
        var listener = new TcpListener(localIp, port);
        try
        {
            listener.Start();
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (remote is null || !guard.IsPeerInSameSubnet(remote))
                {
                    Console.WriteLine($"[TCP BLOCKED] Rejected peer outside hotspot subnet: {remote}");
                    client.Dispose();
                    continue;
                }

                Console.WriteLine($"[TCP OK] Bidirectional connection from hotspot peer {remote}");
                using (client)
                {
                    var stream = client.GetStream();
                    var buf = new byte[512];
                    int read = await stream.ReadAsync(buf, ct);
                    if (read > 0)
                    {
                        var msg = Encoding.UTF8.GetString(buf, 0, read);
                        Console.WriteLine($"[TCP RX] {msg}");
                        var reply = Encoding.UTF8.GetBytes($"NEXALINK_POC_ACK:{msg}");
                        await stream.WriteAsync(reply, ct);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException ex)
        {
            Console.WriteLine($"[TCP DIAG] Socket error ({ex.SocketErrorCode}): Check Windows Defender Firewall inbound rule for local subnet.");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task RunUdpEchoAsync(IPAddress localIp, int port, HotspotNetworkGuard guard, CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(localIp, port));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await udp.ReceiveAsync(ct);
                if (!guard.IsPeerInSameSubnet(result.RemoteEndPoint.Address))
                    continue;

                var msg = Encoding.UTF8.GetString(result.Buffer);
                Console.WriteLine($"[UDP OK] Received {result.Buffer.Length}B from {result.RemoteEndPoint.Address}: {msg}");
                var reply = Encoding.UTF8.GetBytes($"NEXALINK_UDP_ACK:{msg}");
                await udp.SendAsync(reply, reply.Length, result.RemoteEndPoint);
            }
        }
        catch (OperationCanceledException) { }
    }

    private static async Task ScanBleOnceAsync(CancellationToken ct)
    {
        try
        {
            var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
            watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(ProtocolConstants.BleServiceUuid);
            watcher.Received += (_, args) =>
            {
                Console.WriteLine($"[BLE OK] Detected NexaLink Mobile BLE service (RSSI: {args.RawSignalStrengthInDBm} dBm).");
            };
            watcher.Start();
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[BLE DIAG] BLE watcher unavailable: {ex.Message}");
        }
    }
}
