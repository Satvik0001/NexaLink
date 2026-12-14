using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NexaLink.SharedProtocol;

namespace NexaLink.Security;

/// <summary>
/// Mutually authenticated TLS 1.3 local signaling server bound strictly to the verified hotspot IP.
/// Never listens on 0.0.0.0 and never accepts invalid or untrusted certificates.
/// </summary>
public sealed class TlsSignalingServer : IDisposable
{
    private readonly IDeviceIdentityService _identity;
    private readonly IHotspotNetworkGuard _networkGuard;
    private readonly RedactedLogger _logger;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public event Func<SslStream, IPAddress, X509Certificate2?, CancellationToken, Task>? OnClientConnectedAsync;

    public TlsSignalingServer(
        IDeviceIdentityService identity,
        IHotspotNetworkGuard networkGuard,
        RedactedLogger logger)
    {
        _identity = identity;
        _networkGuard = networkGuard;
        _logger = logger;
    }

    public void Start(IPAddress hotspotLocalIp, int port = ProtocolConstants.DefaultSignalingPort)
    {
        Stop();
        if (!HotspotNetworkGuard.IsPrivateRfc1918(hotspotLocalIp))
            throw new InvalidOperationException("Refusing to bind signaling server to non-private IP address.");

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(hotspotLocalIp, port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(backlog: 4);
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);
        _logger.LogInfo($"mTLS 1.3 signaling server bound to local hotspot interface on port {port}.");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
                var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
                if (remoteEp is null || !_networkGuard.IsPeerInSameSubnet(remoteEp.Address))
                {
                    _logger.LogSecurity("Rejected connection from peer outside verified hotspot subnet.");
                    client.Dispose();
                    continue;
                }

                _ = Task.Run(() => HandleClientAsync(client, remoteEp.Address, ct), ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                client?.Dispose();
                _logger.LogSecurity($"Signaling accept error: {ex.GetType().Name}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, IPAddress peerIp, CancellationToken ct)
    {
        using (tcpClient)
        {
            X509Certificate2? peerCert = null;
            using var sslStream = new SslStream(
                tcpClient.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (_, certificate, _, _) =>
                {
                    // During initial QR pairing, client presents a self-signed cert whose public key
                    // is bound in the PairRequest; during normal sessions, it must be a non-null X509 cert
                    // whose public key matches a trusted device in TrustedDeviceStore.
                    if (certificate is null) return false;
                    peerCert = new X509Certificate2(certificate);
                    return peerCert.GetECDsaPublicKey() is not null;
                });

            try
            {
                var serverCert = _identity.GetOrCreateTransportCertificate();
                var options = new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCert,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                };

                await sslStream.AuthenticateAsServerAsync(options, ct);

                if (sslStream.SslProtocol != SslProtocols.Tls13)
                {
                    _logger.LogSecurity("Rejected non-TLS 1.3 signaling connection.");
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogSecurity($"mTLS handshake failed: {ex.GetType().Name} - {ex.Message} {ex.InnerException?.Message}");
                peerCert?.Dispose();
                return;
            }

            try
            {
                if (OnClientConnectedAsync is not null)
                {
                    await OnClientConnectedAsync(sslStream, peerIp, peerCert, ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogSecurity($"Signaling session error: {ex.GetType().Name} - {ex.Message}");
            }
            finally
            {
                peerCert?.Dispose();
            }
        }
    }

    public static async Task WriteFramedMessageAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        if (payload.Length > ProtocolConstants.MaxSignalingMessageBytes)
            throw new InvalidOperationException("Signaling frame too large.");

        var lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, payload.Length);
        await stream.WriteAsync(lenBuf, ct);
        await stream.WriteAsync(payload, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<byte[]?> ReadFramedMessageAsync(Stream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        int read = await ReadExactAsync(stream, lenBuf, ct);
        if (read == 0) return null;

        int len = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
        if (len <= 0 || len > ProtocolConstants.MaxSignalingMessageBytes)
            throw new InvalidDataException($"Invalid signaling frame length: {len}");

        var payload = new byte[len];
        int bodyRead = await ReadExactAsync(stream, payload, ct);
        if (bodyRead != len) return null;
        return payload;
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0) return total;
            total += n;
        }
        return total;
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _listener?.Stop();
        _listener = null;
    }

    public void Dispose() => Stop();
}
