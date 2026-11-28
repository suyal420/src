using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Serilog;

namespace PharmaDocShare.Core.Services;

/// <summary>
/// Holds auto-detected network connectivity endpoints for LAN and Radmin VPN.
/// </summary>
public sealed class ServerNetworkInfo
{
    /// <summary>
    /// Local area network IP (e.g. 192.168.1.15, 10.x.x.x) for same-office/LAN access.
    /// </summary>
    public string LocalLanIp { get; set; } = string.Empty;

    /// <summary>
    /// Radmin VPN virtual IP (26.x.x.x) for remote access over the internet.
    /// Left BLANK if Radmin VPN is not installed or not active.
    /// </summary>
    public string RadminVpnIp { get; set; } = string.Empty;

    /// <summary>
    /// Whether Radmin VPN is installed and currently assigned an IP.
    /// </summary>
    public bool HasRadminVpn => !string.IsNullOrWhiteSpace(RadminVpnIp);

    /// <summary>
    /// Tailscale VPN virtual IP (100.x.x.x) for remote laptops and PCs.
    /// Left BLANK if Tailscale is not installed or not active.
    /// </summary>
    public string TailscaleIp { get; set; } = string.Empty;

    /// <summary>
    /// Whether Tailscale VPN is installed and currently assigned an IP.
    /// </summary>
    public bool HasTailscale => !string.IsNullOrWhiteSpace(TailscaleIp);

    /// <summary>
    /// Bound TCP port (default 9845).
    /// </summary>
    public int Port { get; set; } = 9845;

    /// <summary>
    /// Local connection string (e.g. "192.168.1.15:9845").
    /// </summary>
    public string LocalConnectionUrl => !string.IsNullOrEmpty(LocalLanIp) ? $"{LocalLanIp}:{Port}" : $"127.0.0.1:{Port}";

    /// <summary>
    /// Remote Radmin VPN connection string (e.g. "26.120.45.10:9845"), or blank if absent.
    /// </summary>
    public string RadminConnectionUrl => HasRadminVpn ? $"{RadminVpnIp}:{Port}" : string.Empty;

    /// <summary>
    /// Remote Tailscale connection string (e.g. "100.85.20.15:9845"), or blank if absent.
    /// </summary>
    public string TailscaleConnectionUrl => HasTailscale ? $"{TailscaleIp}:{Port}" : string.Empty;

    /// <summary>
    /// All discovered active IPv4 addresses on this machine.
    /// </summary>
    public List<string> AllIpv4Addresses { get; set; } = [];
}

/// <summary>
/// Automatically discovers network adapters, distinguishing between Local LAN and Radmin VPN.
/// Allows clients and admins to connect both locally and over the internet.
/// </summary>
public static class NetworkInfoService
{
    /// <summary>
    /// Scans active network interfaces to auto-detect Local LAN IP and Radmin VPN IP.
    /// If Radmin VPN is not installed, RadminVpnIp is left empty/blank.
    /// </summary>
    public static ServerNetworkInfo GetServerNetworkInfo(int port = 9845)
    {
        var result = new ServerNetworkInfo { Port = port };

        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();

            foreach (var ni in interfaces)
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                bool isRadminAdapter = ni.Name.Contains("Radmin", StringComparison.OrdinalIgnoreCase) ||
                                       ni.Description.Contains("Radmin", StringComparison.OrdinalIgnoreCase);

                bool isTailscaleAdapter = ni.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                                          ni.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);

                var ipProps = ni.GetIPProperties();
                foreach (var unicast in ipProps.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    string ip = unicast.Address.ToString();

                    // Skip loopback or link-local (169.254.x.x)
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254."))
                        continue;

                    result.AllIpv4Addresses.Add(ip);

                    // Check if this is Tailscale (adapter name or 100.64.0.0/10 CGNAT IP range)
                    if (isTailscaleAdapter || IsTailscaleIp(ip))
                    {
                        if (string.IsNullOrEmpty(result.TailscaleIp))
                        {
                            result.TailscaleIp = ip;
                        }
                    }
                    // Check if this is Radmin VPN (adapter name or 26.x.x.x subnet)
                    else if (isRadminAdapter || ip.StartsWith("26."))
                    {
                        if (string.IsNullOrEmpty(result.RadminVpnIp))
                        {
                            result.RadminVpnIp = ip;
                        }
                    }
                    else
                    {
                        // Prefer standard private LAN IPs (192.168.x, 10.x, 172.16-31.x)
                        if (string.IsNullOrEmpty(result.LocalLanIp))
                        {
                            result.LocalLanIp = ip;
                        }
                        else if (ip.StartsWith("192.168.") && !result.LocalLanIp.StartsWith("192.168."))
                        {
                            result.LocalLanIp = ip;
                        }
                    }
                }
            }

            // Fallback for Local LAN via DNS if none found above
            if (string.IsNullOrEmpty(result.LocalLanIp))
            {
                try
                {
                    var hostAddresses = Dns.GetHostAddresses(Dns.GetHostName());
                    var lan = hostAddresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork &&
                                                                !IPAddress.IsLoopback(a) &&
                                                                !a.ToString().StartsWith("169.254.") &&
                                                                !a.ToString().StartsWith("26.") &&
                                                                !IsTailscaleIp(a.ToString()));
                    if (lan != null)
                    {
                        result.LocalLanIp = lan.ToString();
                        if (!result.AllIpv4Addresses.Contains(result.LocalLanIp))
                        {
                            result.AllIpv4Addresses.Add(result.LocalLanIp);
                        }
                    }
                }
                catch { }
            }

            // If still empty, use loopback
            if (string.IsNullOrEmpty(result.LocalLanIp))
            {
                result.LocalLanIp = "127.0.0.1";
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to auto-detect network adapters");
            result.LocalLanIp = "127.0.0.1";
        }

        return result;
    }

    /// <summary>
    /// Checks whether an IPv4 address is in the Tailscale CGNAT range (100.64.0.0/10).
    /// </summary>
    public static bool IsTailscaleIp(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        var parts = ip.Split('.');
        if (parts.Length == 4 && parts[0] == "100" && int.TryParse(parts[1], out int second))
        {
            return second is >= 64 and <= 127;
        }
        return false;
    }
}
