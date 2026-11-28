using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using PharmaDocShare.Core.Crypto;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Core.Protocol;
using Serilog;

namespace PharmaDocShare.Server.Services;

/// <summary>
/// High-throughput asynchronous TLS TCP server listening for LAN and Radmin VPN connections.
/// </summary>
public sealed class TcpServer : IAsyncDisposable
{
    private readonly int _port;
    private readonly X509Certificate2 _certificate;
    private readonly Func<ClientConnection, Packet, Task<Packet?>> _messageHandler;
    private readonly ConcurrentDictionary<string, ClientConnection> _clients = new();
    private readonly SemaphoreSlim _connectionLimiter = new(500, 500);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _reaperTask;

    public bool IsRunning => _listener != null;

    /// <summary>Fires whenever a client connects, completes handshake, logs in, or disconnects.</summary>
    public event Action? ClientConnectionChanged;

    public void NotifyClientStateChanged()
    {
        try { ClientConnectionChanged?.Invoke(); } catch { }
    }

    public int ActiveConnectionsCount => _clients.Values.Count(c => c.TcpClient.Connected && c.IsTunnelEstablished);
    public IReadOnlyList<ClientConnection> GetConnectedClients() => _clients.Values.Where(c => c.TcpClient.Connected && c.IsTunnelEstablished).ToList();

    public TcpServer(int port, X509Certificate2 certificate, Func<ClientConnection, Packet, Task<Packet?>> messageHandler)
    {
        _port = port;
        _certificate = certificate;
        _messageHandler = messageHandler;
    }

    /// <summary>
    /// Starts the TCP listener on 0.0.0.0 (supporting local LAN and Radmin VPN).
    /// </summary>
    public void Start()
    {
        if (IsRunning) return;

        // Ensure sufficient thread pool worker threads for 200+ concurrent clients
        ThreadPool.SetMinThreads(100, 100);

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Start(500); // 500 connection backlog to prevent connection refusal during bursts

        Log.Information("PharmaDocShare TCP Server started on port {Port} (TLS enabled, 500 backlog)", _port);
        _acceptTask = AcceptConnectionsAsync(_cts.Token);
        _reaperTask = ReaperLoopAsync(_cts.Token);
    }

    private async Task ReaperLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(10000, ct);
                bool changed = false;
                foreach (var (id, client) in _clients)
                {
                    bool isDead = false;
                    try
                    {
                        if (!client.TcpClient.Connected) isDead = true;
                        else if (DateTime.UtcNow - client.LastActivity > TimeSpan.FromSeconds(75)) isDead = true;
                    }
                    catch { isDead = true; }

                    if (isDead)
                    {
                        if (_clients.TryRemove(id, out var removed))
                        {
                            changed = true;
                            try { removed.TcpClient.Dispose(); } catch { }
                        }
                    }
                }
                if (changed)
                {
                    NotifyClientStateChanged();
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task AcceptConnectionsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var tcpClient = await _listener.AcceptTcpClientAsync(ct);
                // High-performance TCP tuning: NoDelay + optimal buffers for fast LAN & Internet transfers
                tcpClient.NoDelay          = true;          // Disable Nagle — instant packet dispatch
                tcpClient.ReceiveTimeout   = 300_000;       // 5 min for large transfers over internet
                tcpClient.SendTimeout      = 300_000;
                tcpClient.ReceiveBufferSize = 1024 * 1024;  // 1 MB recv buffer (high throughput WAN/LAN)
                tcpClient.SendBufferSize    = 1024 * 1024;  // 1 MB send buffer
                // TCP keep-alive: detect dropped connections faster
                tcpClient.Client.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket,
                    System.Net.Sockets.SocketOptionName.KeepAlive, true);

                _ = Task.Run(() => HandleClientAsync(tcpClient, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Log.Error(ex, "Error accepting client connection");
                }
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken ct)
    {
        if (!await _connectionLimiter.WaitAsync(2000, ct))
        {
            Log.Warning("Connection rejected: Server reached max connection capacity (500)");
            tcpClient.Dispose();
            return;
        }

        string connectionId = Guid.NewGuid().ToString("N");
        string remoteEndPoint = tcpClient.Client.RemoteEndPoint?.ToString() ?? "Unknown";
        string ipAddress = "127.0.0.1";

        if (tcpClient.Client.RemoteEndPoint is IPEndPoint ep)
        {
            var addr = ep.Address;
            if (addr.IsIPv4MappedToIPv6)
            {
                addr = addr.MapToIPv4();
            }
            ipAddress = addr.ToString();
        }
        else
        {
            ipAddress = remoteEndPoint.Split(':')[0];
        }

        Log.Information("New connection from {RemoteEndPoint} [{ConnectionId}]", remoteEndPoint, connectionId);

        SslStream? sslStream = null;
        ClientConnection? clientConn = null;

        try
        {
            sslStream = new SslStream(tcpClient.GetStream(), false);
            var authOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            };

            await sslStream.AuthenticateAsServerAsync(authOptions, ct);

            clientConn = new ClientConnection(connectionId, tcpClient, sslStream, ipAddress);
            _clients[connectionId] = clientConn;

            // ─── 3-LAYER SECURE TUNNEL & E2E ENCRYPTION HANDSHAKE ─────────────────────
            // Step 1: Generate HMAC nonce, session salt, and ephemeral ECDH P-384 key pair
            byte[] nonce = TunnelHandshake.GenerateNonce();
            byte[] sessionSalt = TunnelHandshake.GenerateNonce();
            var (serverPub, serverPriv) = E2ESession.GenerateKeyPair();

            clientConn.TunnelNonce = nonce;

            var entryVer = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
            string serverVer = entryVer != null ? $"{entryVer.Major}.{entryVer.Minor}.{entryVer.Build}.{entryVer.Revision}" : "2.0";

            await PacketHandler.SendPacketAsync(sslStream,
                Packet.Create(MessageType.TUNNEL_HELLO, new TunnelHello
                {
                    Nonce = Convert.ToBase64String(nonce),
                    ServerPublicKey = Convert.ToBase64String(serverPub),
                    SessionSalt = Convert.ToBase64String(sessionSalt),
                    ServerVersion = serverVer
                }), ct);

            Log.Debug("Sent TUNNEL_HELLO with ECDH P-384 public key to {RemoteEndPoint} [{ConnectionId}]", remoteEndPoint, connectionId);

            // Step 2: Wait for TUNNEL_ACK with 30-second timeout (sufficient for slow internet/WAN/VPN)
            using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tunnelCts.CancelAfter(TimeSpan.FromSeconds(30));

            Packet? ackPacket = null;
            try { ackPacket = await PacketHandler.ReceivePacketAsync(sslStream, tunnelCts.Token); }
            catch (OperationCanceledException)
            {
                serverPriv.Dispose();
                Log.Warning("Tunnel handshake timeout from {RemoteEndPoint} — dropping connection", remoteEndPoint);
                return;
            }

            if (ackPacket == null || ackPacket.Type != MessageType.TUNNEL_ACK)
            {
                serverPriv.Dispose();
                Log.Warning("Unexpected packet during tunnel handshake from {RemoteEndPoint} (got 0x{Type:X2}) — dropping",
                    remoteEndPoint, ackPacket?.Type ?? 0);
                await PacketHandler.SendPacketAsync(sslStream,
                    Packet.Create(MessageType.TUNNEL_REJECT, new TunnelReject { Reason = "Expected TUNNEL_ACK." }), ct);
                return;
            }

            // Step 3: Verify HMAC (App identity authentication)
            var ack = ackPacket.GetPayload<TunnelAck>();
            if (!string.IsNullOrWhiteSpace(ack.DeviceName))
            {
                clientConn.DeviceName = ack.DeviceName.Trim();
            }

            byte[] clientHmac;
            try { clientHmac = Convert.FromBase64String(ack.HmacResponse ?? ""); }
            catch { clientHmac = []; }

            if (!TunnelHandshake.VerifyResponse(nonce, clientHmac))
            {
                serverPriv.Dispose();
                Log.Warning("Tunnel HMAC verification FAILED from {RemoteEndPoint} — dropping (possible rogue client / attack)",
                    remoteEndPoint);
                await PacketHandler.SendPacketAsync(sslStream,
                    Packet.Create(MessageType.TUNNEL_REJECT, new TunnelReject { Reason = "Invalid challenge response." }), ct);
                return;
            }

            // Step 4: Derive ECDH P-384 + AES-256-GCM End-to-End Encryption session
            try
            {
                byte[] clientPub = Convert.FromBase64String(ack.ClientPublicKey ?? "");
                clientConn.E2ESession = E2ESession.DeriveSession(serverPriv, clientPub, sessionSalt, isServer: true);
            }
            catch (Exception ex)
            {
                serverPriv.Dispose();
                Log.Error(ex, "Failed to derive E2E encryption keys with {RemoteEndPoint}", remoteEndPoint);
                await PacketHandler.SendPacketAsync(sslStream,
                    Packet.Create(MessageType.TUNNEL_REJECT, new TunnelReject { Reason = "Key exchange derivation failed." }), ct);
                return;
            }
            finally
            {
                serverPriv.Dispose();
            }

            // Step 5: Tunnel is established! Send confirmation to client
            clientConn.IsTunnelEstablished = true;
            clientConn.TunnelNonce = null;

            await PacketHandler.SendPacketAsync(sslStream,
                Packet.Create(MessageType.TUNNEL_OK, new TunnelOk()), ct);

            NotifyClientStateChanged();

            Log.Information("Secure tunnel established with {RemoteEndPoint} [{ConnectionId}] (v{ClientVersion}) — E2E AES-256-GCM + ECDH P-384 ACTIVE",
                remoteEndPoint, connectionId, ack.ClientVersion);
            // ───────────────────────────────────────────────────────────────────────────

            // Packet loop — ALL subsequent packets are decrypted and encrypted via E2ESession
            while (!ct.IsCancellationRequested && tcpClient.Connected)
            {
                var packet = await PacketHandler.ReceivePacketAsync(sslStream, clientConn.E2ESession, ct);
                if (packet == null) break; // Client disconnected gracefully

                clientConn.LastActivity = DateTime.UtcNow;

                // Handle heartbeat immediately (always allowed)
                if (packet.Type == MessageType.HEARTBEAT)
                {
                    await clientConn.SendLock.WaitAsync(ct);
                    try
                    {
                        await PacketHandler.SendPacketAsync(sslStream, new Packet { Type = MessageType.HEARTBEAT }, clientConn.E2ESession, ct);
                    }
                    finally
                    {
                        clientConn.SendLock.Release();
                    }
                    continue;
                }

                // ── TUNNEL GUARD: reject all non-tunnel packets if tunnel not established ──
                if (!clientConn.IsTunnelEstablished)
                {
                    Log.Warning("Packet 0x{Type:X2} received before tunnel established from {RemoteEndPoint} — dropping",
                        packet.Type, remoteEndPoint);
                    break;
                }

                // Process message via server handler
                var response = await _messageHandler(clientConn, packet);
                if (response != null)
                {
                    await clientConn.SendLock.WaitAsync(ct);
                    try
                    {
                        await PacketHandler.SendPacketAsync(sslStream, response, clientConn.E2ESession, ct);
                    }
                    finally
                    {
                        clientConn.SendLock.Release();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Client connection terminated: {ConnectionId}", connectionId);
        }
        finally
        {
            _connectionLimiter.Release();
            clientConn?.E2ESession?.Dispose();
            _clients.TryRemove(connectionId, out _);
            if (sslStream != null) await sslStream.DisposeAsync();
            tcpClient.Dispose();
            Log.Information("Connection closed: {ConnectionId} ({RemoteEndPoint})", connectionId, remoteEndPoint);
            NotifyClientStateChanged();
        }
    }

    /// <summary>
    /// Broadcasts a packet to all connected authenticated clients concurrently.
    /// Parallel non-blocking fan-out prevents slow connections from stalling broadcasts.
    /// </summary>
    public async Task BroadcastAsync(Packet packet, Func<ClientConnection, bool>? filter = null, CancellationToken ct = default)
    {
        var targets = _clients.Values.Where(c => filter == null || filter(c)).ToList();
        if (targets.Count == 0) return;

        var tasks = targets.Select(async client =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));

                if (await client.SendLock.WaitAsync(4000, cts.Token))
                {
                    try
                    {
                        await PacketHandler.SendPacketAsync(client.SslStream, packet, client.E2ESession, cts.Token);
                    }
                    finally
                    {
                        client.SendLock.Release();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug("Broadcast skipped/timed out for client {ConnectionId}: {Msg}", client.Id, ex.Message);
            }
        });

        await Task.WhenAll(tasks);
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();

        try
        {
            _listener?.Stop();
        }
        catch { /* Ignore */ }

        _listener = null;

        foreach (var client in _clients.Values)
        {
            try
            {
                client.TcpClient.Dispose();
            }
            catch { /* Ignore */ }
        }
        _clients.Clear();

        if (_acceptTask != null)
        {
            try { await _acceptTask; } catch { /* Ignore */ }
        }

        Log.Information("PharmaDocShare TCP Server stopped.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts?.Dispose();
    }
}

/// <summary>
/// Holds state for an active client connection on the server.
/// </summary>
public sealed class ClientConnection(string id, TcpClient tcpClient, SslStream sslStream, string ipAddress)
{
    public string Id { get; } = id;
    public TcpClient TcpClient { get; } = tcpClient;
    public SslStream SslStream { get; } = sslStream;
    public string IpAddress { get; } = ipAddress;
    public int? UserId { get; set; }
    public string? Username { get; set; }
    public string? SessionToken { get; set; }
    public UserRole? Role { get; set; }
    public string DeviceName { get; set; } = "Windows PC";
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;
    public DateTime LastActivity { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Set to true only after the client successfully completes the
    /// HMAC-SHA256 tunnel handshake. All packets except TUNNEL_ACK are
    /// rejected until this flag is true.
    /// </summary>
    public bool IsTunnelEstablished { get; set; } = false;

    /// <summary>Nonce sent to this client during TUNNEL_HELLO. Used to verify TUNNEL_ACK.</summary>
    public byte[]? TunnelNonce { get; set; }

    /// <summary>E2E Encryption Session (ECDH P-384 + AES-256-GCM authenticated cipher).</summary>
    public E2ESession? E2ESession { get; set; }

    /// <summary>Async write lock ensuring thread-safe SslStream transmission.</summary>
    public SemaphoreSlim SendLock { get; } = new(1, 1);
}

