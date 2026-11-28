using System.Collections.Concurrent;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using PharmaDocShare.Core.Crypto;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Core.Protocol;
using Serilog;

namespace PharmaDocShare.Client.Services;

/// <summary>
/// Client network service managing secure TLS TCP connection to the PharmaDocShare server.
/// Supports both local LAN IPs and remote Radmin VPN IPs.
/// </summary>
public sealed class ConnectionService : IAsyncDisposable
{
    private TcpClient? _tcpClient;
    private SslStream? _sslStream;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _heartbeatTask;
    private E2ESession? _e2eSession;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    private string? _savedUsername;
    private string? _savedPassword;

    public bool IsConnected => _tcpClient != null && _tcpClient.Connected && _sslStream != null;
    public string ServerAddress { get; private set; } = string.Empty;
    public int ServerPort { get; private set; }
    public string? SessionToken { get; set; }
    // Exposed for IP-change reconnect in FileExplorerViewModel
    public string? SavedPassword => _savedPassword;
    public int? CurrentUserId { get; set; }
    public string? CurrentUsername { get; set; }
    public string? CurrentUserFullName { get; set; }
    public UserRole? CurrentUserRole { get; set; }
    public DateTime? LastLoginAt { get; private set; }
    public DateTime? ServerStartTimeUtc { get; private set; }
    public string ServerVersion { get; private set; } = string.Empty;
    public bool HasUpdateAvailable => IsNewerVersionAvailable(ServerVersion, GetClientVersion());

    public static string GetClientVersion()
    {
        var v = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}" : "2.0.0.0";
    }

    public static bool IsNewerVersionAvailable(string? serverVer, string? clientVer)
    {
        if (string.IsNullOrWhiteSpace(serverVer) || string.IsNullOrWhiteSpace(clientVer)) return false;
        if (Version.TryParse(serverVer.Trim(), out var sv) && Version.TryParse(clientVer.Trim(), out var cv))
        {
            return sv > cv;
        }
        return false;
    }

    // Handlers for awaiting matching responses
    private readonly ConcurrentDictionary<ushort, ConcurrentQueue<TaskCompletionSource<Packet>>> _pendingResponses = new();

    public event Action<bool>? ConnectionStatusChanged;
    public event Action<NotificationMessage>? NotificationReceived;
    public event Action<string>? ConnectionErrorOccurred;

    /// <summary>
    /// Establishes TLS TCP connection without sending credentials (used for registration, ping, etc.).
    /// Also completes the HMAC-SHA256 secure tunnel handshake before returning.
    /// </summary>
    public async Task ConnectOnlyAsync(string address, int port, CancellationToken ct = default)
    {
        await DisconnectAsync();

        ServerAddress = address;
        ServerPort = port;
        _cts = new CancellationTokenSource();

        _tcpClient = new TcpClient
        {
            NoDelay          = true,         // Disable Nagle — instant dispatch on LAN/Radmin/Internet
            ReceiveTimeout   = 300_000,      // 5 min for large transfers and slow internet
            SendTimeout      = 300_000,
            ReceiveBufferSize = 1 << 20,     // 1 MB recv buffer
            SendBufferSize    = 1 << 20,     // 1 MB send buffer
        };
        // TCP keep-alive to detect dropped connections on slow/mobile internet
        _tcpClient.Client.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket,
            System.Net.Sockets.SocketOptionName.KeepAlive, true);

        await _tcpClient.ConnectAsync(address, port, ct);

        // Accept self-signed certificates from the trusted pharma server
        _sslStream = new SslStream(
            _tcpClient.GetStream(),
            false,
            (sender, certificate, chain, sslPolicyErrors) => true);

        var clientAuthOptions = new SslClientAuthenticationOptions
        {
            TargetHost = address,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        };

        await _sslStream.AuthenticateAsClientAsync(clientAuthOptions, ct);

        // ─── 3-LAYER SECURE TUNNEL & E2E ENCRYPTION HANDSHAKE ─────────────────────
        // Step 1: Receive TUNNEL_HELLO from server (unencrypted)
        using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tunnelCts.CancelAfter(TimeSpan.FromSeconds(30));

        Packet? helloPacket;
        try { helloPacket = await PacketHandler.ReceivePacketAsync(_sslStream, null, tunnelCts.Token); }
        catch (OperationCanceledException)
        {
            await DisconnectAsync();
            throw new TimeoutException("Server did not send tunnel challenge in time. Server may be offline or incompatible.");
        }

        if (helloPacket == null || helloPacket.Type != MessageType.TUNNEL_HELLO)
        {
            await DisconnectAsync();
            throw new InvalidOperationException(
                $"Unexpected packet during tunnel setup (0x{helloPacket?.Type ?? 0:X2}). Server version mismatch?");
        }

        var hello = helloPacket.GetPayload<TunnelHello>();
        if (!string.IsNullOrWhiteSpace(hello.ServerVersion))
        {
            ServerVersion = hello.ServerVersion;
        }
        byte[] nonce;
        byte[] serverPub;
        byte[] sessionSalt;
        try
        {
            nonce = Convert.FromBase64String(hello.Nonce);
            serverPub = Convert.FromBase64String(hello.ServerPublicKey);
            sessionSalt = Convert.FromBase64String(hello.SessionSalt);
        }
        catch (Exception ex)
        {
            await DisconnectAsync();
            throw new InvalidDataException("Invalid tunnel parameters received from server.", ex);
        }

        // Step 2: Compute HMAC-SHA256 and generate ephemeral Client ECDH P-384 key pair
        byte[] hmac = TunnelHandshake.ComputeResponse(nonce);
        string hmacB64 = Convert.ToBase64String(hmac);

        var (clientPub, clientPriv) = E2ESession.GenerateKeyPair();
        string clientPubB64 = Convert.ToBase64String(clientPub);

        // Derive Client-side E2E Session (ECDH P-384 + HKDF-SHA384 + AES-256-GCM)
        E2ESession clientE2E;
        try
        {
            clientE2E = E2ESession.DeriveSession(clientPriv, serverPub, sessionSalt, isServer: false);
        }
        finally
        {
            clientPriv.Dispose();
        }

        // Send TUNNEL_ACK (unencrypted handshake response)
        await PacketHandler.SendPacketAsync(_sslStream,
            Packet.Create(MessageType.TUNNEL_ACK, new TunnelAck
            {
                HmacResponse = hmacB64,
                ClientPublicKey = clientPubB64,
                ClientVersion = "2.0",
                DeviceName = Environment.MachineName
            }), null, ct);

        // Step 3: Wait for TUNNEL_OK or TUNNEL_REJECT (unencrypted)
        Packet? tunnelResult;
        try { tunnelResult = await PacketHandler.ReceivePacketAsync(_sslStream, null, tunnelCts.Token); }
        catch (OperationCanceledException)
        {
            clientE2E.Dispose();
            await DisconnectAsync();
            throw new TimeoutException("Server did not confirm tunnel in time.");
        }

        if (tunnelResult == null || tunnelResult.Type == MessageType.TUNNEL_REJECT)
        {
            clientE2E.Dispose();
            string reason = "Unknown";
            if (tunnelResult != null)
            {
                try { reason = tunnelResult.GetPayload<TunnelReject>().Reason; } catch { }
            }
            await DisconnectAsync();
            throw new UnauthorizedAccessException($"Server rejected tunnel handshake: {reason}");
        }

        if (tunnelResult.Type != MessageType.TUNNEL_OK)
        {
            clientE2E.Dispose();
            await DisconnectAsync();
            throw new InvalidOperationException("Unexpected response from server during tunnel setup.");
        }

        // Assign E2E Session — ALL subsequent packets are encrypted with AES-256-GCM
        _e2eSession = clientE2E;
        Log.Information("Secure tunnel established with {Address}:{Port} — E2E AES-256-GCM + ECDH P-384 ACTIVE", address, port);
        // ───────────────────────────────────────────────────────────────────────────

        // Start background receiver and heartbeat AFTER tunnel is confirmed
        _receiveTask = ReceiveLoopAsync(_cts.Token);
        _heartbeatTask = HeartbeatLoopAsync(_cts.Token);

        ConnectionStatusChanged?.Invoke(true);
    }

    /// <summary>
    /// Connects to the server over TCP with TLS and performs login authentication.
    /// </summary>
    public async Task<LoginResponse> ConnectAndLoginAsync(string address, int port, string username, string password, CancellationToken ct = default)
    {
        try
        {
            if (!IsConnected || ServerAddress != address || ServerPort != port)
            {
                await ConnectOnlyAsync(address, port, ct);
            }

            // Send Login Request with Client Device / Machine Name
            var loginReq = new LoginRequest
            {
                Username = username,
                Password = password,
                DeviceName = Environment.MachineName
            };
            var responsePacket = await SendAndWaitAsync(Packet.Create(MessageType.AUTH_LOGIN, loginReq), MessageType.AUTH_RESPONSE, ct);

            var loginResponse = responsePacket.GetPayload<LoginResponse>();
            if (!string.IsNullOrWhiteSpace(loginResponse.ServerVersion))
                ServerVersion = loginResponse.ServerVersion;
            if (loginResponse.Success)
            {
                SessionToken = loginResponse.Token;
                CurrentUserId = loginResponse.UserId;
                CurrentUsername = username;
                CurrentUserFullName = loginResponse.FullName;
                CurrentUserRole = loginResponse.Role;
                LastLoginAt = loginResponse.LastLoginAt;
                ServerStartTimeUtc = loginResponse.ServerStartTimeUtc;
                _savedUsername = username;
                _savedPassword = password;
            }

            return loginResponse;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to connect to server {Address}:{Port}", address, port);
            ConnectionErrorOccurred?.Invoke($"Connection failed: {ex.Message}");
            await DisconnectAsync();
            return new LoginResponse { Success = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>
    /// Creates a new employee user account (Admin only).
    /// </summary>
    public async Task<UserListResponse> CreateUserAsync(UserCreateRequest req, CancellationToken ct = default)
    {
        var packet = await SendAndWaitAsync(Packet.Create(MessageType.USER_CREATE, req), MessageType.USER_LIST, ct, timeoutMs: 15000);
        return packet.GetPayload<UserListResponse>();
    }

    /// <summary>
    /// Submits a user account self-registration request.
    /// </summary>
    public async Task<NotificationMessage> SignUpAsync(string address, int port, UserSignUpRequest req, CancellationToken ct = default)
    {
        if (!IsConnected || ServerAddress != address || ServerPort != port)
        {
            await ConnectOnlyAsync(address, port, ct);
        }

        var packet = await SendAndWaitAsync(Packet.Create(MessageType.USER_SIGNUP, req), MessageType.USER_SIGNUP_RESPONSE, ct, timeoutMs: 30000);
        return packet.GetPayload<NotificationMessage>();
    }

    /// <summary>
    /// Shares an existing file with specified target colleagues.
    /// </summary>
    public async Task<FileShareResponse> ShareFileAsync(int fileId, List<int> targetUserIds, string? note = null, CancellationToken ct = default)
    {
        var req = new FileShareRequest
        {
            FileId = fileId,
            TargetUserIds = targetUserIds,
            ShareNote = note
        };
        var packet = await SendAndWaitAsync(Packet.Create(MessageType.FILE_SHARE, req), MessageType.FILE_SHARE, ct, timeoutMs: 20000);
        return packet.GetPayload<FileShareResponse>();
    }

    /// <summary>
    /// Sends user account update (active state, role, department, password) to the server.
    /// </summary>
    public async Task<UserListResponse> UpdateUserAsync(UserUpdateRequest req, CancellationToken ct = default)
    {
        var packet = await SendAndWaitAsync(Packet.Create(MessageType.USER_UPDATE, req), MessageType.USER_LIST, ct, timeoutMs: 15000);
        return packet.GetPayload<UserListResponse>();
    }

    public async Task<UserListResponse> DeleteUserAsync(int userId, CancellationToken ct = default)
    {
        var req = new UserDeleteRequest { UserId = userId };
        var packet = await SendAndWaitAsync(Packet.Create(MessageType.USER_DELETE, req), MessageType.USER_LIST, ct, timeoutMs: 15000);
        return packet.GetPayload<UserListResponse>();
    }

    /// <summary>
    /// Performs deep recursive search across nested folders on the server.
    /// </summary>
    public async Task<FileSearchResponse> SearchFilesAsync(string query, int? baseFolderId = null, string? basePath = null, CancellationToken ct = default)
    {
        var req = new FileSearchRequest
        {
            Query = query,
            BaseFolderId = baseFolderId,
            BasePath = basePath
        };
        var packet = await SendAndWaitAsync(Packet.Create(MessageType.FILE_SEARCH, req), MessageType.FILE_SEARCH_RESPONSE, ct, timeoutMs: 15000);
        return packet.GetPayload<FileSearchResponse>();
    }

    /// <summary>
    /// Sends a packet and waits asynchronously for a matching response type.
    /// Payload is automatically encrypted using E2E AES-256-GCM.
    /// </summary>
    public async Task<Packet> SendAndWaitAsync(Packet request, ushort expectedResponseType, CancellationToken ct = default, int timeoutMs = 60000)
    {
        // For file payloads / downloads, allocate at least 5 minutes timeout to ensure large MB files complete
        if (expectedResponseType == MessageType.FILE_DATA && timeoutMs < 300_000)
        {
            timeoutMs = 300_000;
        }

        if (_sslStream == null || !IsConnected)
        {
            // Auto-reconnect if session credentials are saved (e.g. after transient network drop)
            if (!string.IsNullOrEmpty(ServerAddress) && !string.IsNullOrEmpty(_savedUsername) && !string.IsNullOrEmpty(_savedPassword) && request.Type != MessageType.AUTH_LOGIN)
            {
                await _reconnectLock.WaitAsync(ct);
                try
                {
                    if (_sslStream == null || !IsConnected)
                    {
                        var relogin = await ConnectAndLoginAsync(ServerAddress, ServerPort, _savedUsername, _savedPassword, ct);
                        if (!relogin.Success)
                            throw new InvalidOperationException($"Not connected to server (Auto-reconnect failed: {relogin.ErrorMessage}).");
                    }
                }
                finally
                {
                    _reconnectLock.Release();
                }
            }
            else
            {
                throw new InvalidOperationException("Not connected to server.");
            }
        }

        var queue = _pendingResponses.GetOrAdd(expectedResponseType, _ => new ConcurrentQueue<TaskCompletionSource<Packet>>());
        var tcs = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue(tcs);

        try
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                await PacketHandler.SendPacketAsync(_sslStream, request, _e2eSession, ct);
            }
            finally
            {
                _sendLock.Release();
            }

            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            using var reg = linked.Token.Register(() => tcs.TrySetCanceled());

            return await tcs.Task;
        }
        finally
        {
        }
    }

    /// <summary>
    /// Fire-and-forget packet transmission with E2E AES-256-GCM encryption.
    /// </summary>
    public async Task SendAsync(Packet packet, CancellationToken ct = default)
    {
        if (_sslStream != null && IsConnected)
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                await PacketHandler.SendPacketAsync(_sslStream, packet, _e2eSession, ct);
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _sslStream != null)
        {
            try
            {
                var packet = await PacketHandler.ReceivePacketAsync(_sslStream, _e2eSession, ct);
                if (packet == null) break;

                // Check pending response waiters
                if (_pendingResponses.TryGetValue(packet.Type, out var queue))
                {
                    while (queue.TryDequeue(out var tcs))
                    {
                        if (tcs.TrySetResult(packet))
                            break;
                    }
                }
                else if (packet.Type == MessageType.ERROR)
                {
                    var err = packet.GetPayload<ErrorResponse>();
                    string errMsg = err.Message ?? "Server returned error.";

                    // Only propagate the error to background DIR_CONTENTS (reload) tasks silently.
                    // Critical tasks like FILE_LOCK, FILE_DATA, FILE_UPLOAD_* must be failed explicitly
                    // only when THEY caused the error — we can't match by type, so we fail only tasks
                    // that are waiting for non-background message types.
                    // Safe strategy: fail only the LOWEST-priority waiting task (DIR_CONTENTS first),
                    // so that file operations in-flight are not accidentally cancelled by a background reload.
                    bool handledByDirContents = false;
                    if (_pendingResponses.TryGetValue(MessageType.DIR_CONTENTS, out var dirQueue))
                    {
                        while (dirQueue.TryDequeue(out var dirTcs))
                        {
                            if (dirTcs.TrySetException(new InvalidOperationException(errMsg)))
                            {
                                handledByDirContents = true;
                                break;
                            }
                        }
                    }

                    if (!handledByDirContents)
                    {
                        // No background reload was pending — this error truly belongs to the in-flight operation.
                        foreach (var kvp in _pendingResponses)
                        {
                            while (kvp.Value.TryDequeue(out var waitingTcs))
                            {
                                waitingTcs.TrySetException(new InvalidOperationException(errMsg));
                            }
                        }
                    }
                }
                else if (packet.Type == MessageType.NOTIFY)
                {
                    var notification = packet.GetPayload<NotificationMessage>();
                    NotificationReceived?.Invoke(notification);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Log.Warning(ex, "Connection error in receive loop");
                }
                break;
            }
        }

        ConnectionStatusChanged?.Invoke(false);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(30000, ct);
                if (IsConnected && _sslStream != null)
                {
                    await _sendLock.WaitAsync(ct);
                    try
                    {
                        await PacketHandler.SendPacketAsync(_sslStream, new Packet { Type = MessageType.HEARTBEAT }, _e2eSession, ct);
                    }
                    finally
                    {
                        _sendLock.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { /* Ignore heartbeat errors */ }
        }
    }

    public async Task DisconnectAsync()
    {
        _cts?.Cancel();

        if (IsConnected && _sslStream != null && !string.IsNullOrEmpty(SessionToken))
        {
            try
            {
                await _sendLock.WaitAsync(CancellationToken.None);
                try
                {
                    await PacketHandler.SendPacketAsync(_sslStream, new Packet { Type = MessageType.AUTH_LOGOUT }, _e2eSession, CancellationToken.None);
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            catch { /* Ignore */ }
        }

        foreach (var kvp in _pendingResponses)
        {
            while (kvp.Value.TryDequeue(out var tcs))
            {
                tcs.TrySetCanceled();
            }
        }
        _pendingResponses.Clear();

        if (_sslStream != null)
        {
            await _sslStream.DisposeAsync();
            _sslStream = null;
        }

        _tcpClient?.Dispose();
        _tcpClient = null;

        _e2eSession?.Dispose();
        _e2eSession = null;

        _savedUsername = null;
        _savedPassword = null;

        SessionToken = null;
        CurrentUserId = null;
        CurrentUsername = null;
        CurrentUserFullName = null;

        ConnectionStatusChanged?.Invoke(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _cts?.Dispose();
    }
}

