using System.Net;
using System.Net.Sockets;
using System.Text;
using Serilog;

namespace PharmaDocShare.Core.Services;

/// <summary>
/// Discovered server on local LAN or Radmin VPN.
/// </summary>
public sealed class DiscoveredServer
{
    public string ServerName { get; set; } = "Pharma Server";
    public string LocalLanIp { get; set; } = string.Empty;
    public string RadminIp { get; set; } = string.Empty;
    public string TailscaleIp { get; set; } = string.Empty;
    public int Port { get; set; } = 9845;
    public string BestIp { get; set; } = string.Empty;
    public bool HasRadmin => !string.IsNullOrWhiteSpace(RadminIp);
    public bool HasTailscale => !string.IsNullOrWhiteSpace(TailscaleIp);

    public override string ToString() => $"{BestIp}:{Port} ({ServerName})";
}

/// <summary>
/// Provides zero-configuration UDP discovery and LAN/Radmin probe so client systems
/// can automatically detect and connect to the PharmaDocShare server without typing IPs manually.
/// </summary>
public sealed class NetworkDiscoveryService : IDisposable
{
    public const int DefaultDiscoveryPort = 9846;
    private const string DiscoveryPing = "PHARMA_DISCOVERY_PING";
    private const string DiscoveryPongPrefix = "PHARMA_DISCOVERY_PONG";

    private UdpClient? _udpListener;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Starts the background UDP discovery beacon on the server.
    /// Responds to discovery broadcasts with the server's LAN IP, Radmin IP, port, and machine name.
    /// </summary>
    public void StartServerResponder(int serverPort)
    {
        Stop();

        _cts = new CancellationTokenSource();
        int discoveryPort = serverPort + 1; // e.g. 9846

        Task.Run(async () =>
        {
            try
            {
                _udpListener = new UdpClient(new IPEndPoint(IPAddress.Any, discoveryPort))
                {
                    EnableBroadcast = true
                };

                Log.Information("UDP Server Discovery responder active on port {Port}", discoveryPort);

                while (!_cts.Token.IsCancellationRequested)
                {
                    var receiveResult = await _udpListener.ReceiveAsync(_cts.Token);
                    string message = Encoding.UTF8.GetString(receiveResult.Buffer);

                    if (message.StartsWith(DiscoveryPing))
                    {
                        var netInfo = NetworkInfoService.GetServerNetworkInfo(serverPort);
                        string machineName = Environment.MachineName;

                        // Format: PHARMA_DISCOVERY_PONG|LocalLanIp|RadminIp|Port|ServerName|TailscaleIp
                        string response = $"{DiscoveryPongPrefix}|{netInfo.LocalLanIp}|{netInfo.RadminVpnIp}|{serverPort}|{machineName}|{netInfo.TailscaleIp}";
                        byte[] responseBytes = Encoding.UTF8.GetBytes(response);

                        await _udpListener.SendAsync(responseBytes, responseBytes.Length, receiveResult.RemoteEndPoint);
                        Log.Debug("Answered UDP discovery request from {Client}", receiveResult.RemoteEndPoint);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Warning(ex, "UDP discovery listener terminated");
            }
        });
    }

    /// <summary>
    /// Probes the network from the client to auto-detect the server via UDP broadcast,
    /// localhost, and common subnets.
    /// </summary>
    public static async Task<List<DiscoveredServer>> AutoDetectServersAsync(int targetPort = 9845, int timeoutMs = 1500)
    {
        var discovered = new List<DiscoveredServer>();
        int discoveryPort = targetPort + 1;

        // 1. Try UDP broadcast discovery
        try
        {
            using var udpClient = new UdpClient();
            udpClient.EnableBroadcast = true;
            byte[] pingBytes = Encoding.UTF8.GetBytes(DiscoveryPing);

            var endpoint = new IPEndPoint(IPAddress.Broadcast, discoveryPort);
            await udpClient.SendAsync(pingBytes, pingBytes.Length, endpoint);

            var timeoutTask = Task.Delay(timeoutMs);
            while (!timeoutTask.IsCompleted)
            {
                var receiveTask = udpClient.ReceiveAsync();
                var completed = await Task.WhenAny(receiveTask, timeoutTask);
                if (completed == receiveTask)
                {
                    var res = await receiveTask;
                    string reply = Encoding.UTF8.GetString(res.Buffer);
                    if (reply.StartsWith(DiscoveryPongPrefix))
                    {
                        var parts = reply.Split('|');
                        if (parts.Length >= 5)
                        {
                            string localIp = parts[1];
                            string radminIp = parts[2];
                            int.TryParse(parts[3], out int port);
                            string serverName = parts[4];
                            string tailscaleIp = parts.Length >= 6 ? parts[5] : string.Empty;

                            string best = !string.IsNullOrEmpty(localIp) ? localIp : res.RemoteEndPoint.Address.ToString();

                            discovered.Add(new DiscoveredServer
                            {
                                ServerName = serverName,
                                LocalLanIp = localIp,
                                RadminIp = radminIp,
                                TailscaleIp = tailscaleIp,
                                Port = port > 0 ? port : targetPort,
                                BestIp = best
                            });
                        }
                    }
                }
                else
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "UDP broadcast scan completed");
        }

        // 2. Check localhost fallback if server is running on the same machine
        try
        {
            using var localProbe = new TcpClient();
            var connectTask = localProbe.ConnectAsync("127.0.0.1", targetPort);
            if (await Task.WhenAny(connectTask, Task.Delay(300)) == connectTask && localProbe.Connected)
            {
                if (!discovered.Any(d => d.LocalLanIp == "127.0.0.1" || d.BestIp == "127.0.0.1"))
                {
                    discovered.Insert(0, new DiscoveredServer
                    {
                        ServerName = $"{Environment.MachineName} (This Computer)",
                        LocalLanIp = "127.0.0.1",
                        RadminIp = string.Empty,
                        Port = targetPort,
                        BestIp = "127.0.0.1"
                    });
                }
            }
        }
        catch { }

        // 3. Check client's own LAN IP as a potential server location
        try
        {
            var myNet = NetworkInfoService.GetServerNetworkInfo(targetPort);
            if (!string.IsNullOrEmpty(myNet.LocalLanIp) && myNet.LocalLanIp != "127.0.0.1")
            {
                using var lanProbe = new TcpClient();
                var connectTask = lanProbe.ConnectAsync(myNet.LocalLanIp, targetPort);
                if (await Task.WhenAny(connectTask, Task.Delay(300)) == connectTask && lanProbe.Connected)
                {
                    if (!discovered.Any(d => d.BestIp == myNet.LocalLanIp))
                    {
                        discovered.Add(new DiscoveredServer
                        {
                            ServerName = $"{Environment.MachineName} (Local Network)",
                            LocalLanIp = myNet.LocalLanIp,
                            RadminIp = myNet.RadminVpnIp,
                            Port = targetPort,
                            BestIp = myNet.LocalLanIp
                        });
                    }
                }
            }
        }
        catch { }

        return discovered;
    }

    public void Stop()
    {
        _cts?.Cancel();
        _udpListener?.Dispose();
        _udpListener = null;
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}
