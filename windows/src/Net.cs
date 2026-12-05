using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Jarvis
{
    /// <summary>
    /// Which network the laptop is on (Wi-Fi name, access point, LAN address), for the brain's "are the phone and the
    /// laptop together" check. Read at most once a minute.
    /// </summary>
    static class Net
    {
        public sealed class Info
        {
            public string ssid { get; set; } = "";
            public string bssid { get; set; } = "";
            public string ip { get; set; } = "";
            /// <summary>Windows' name for the active network (Ethernet too), e.g. "TP-Link_FA3C_5G".</summary>
            public string lan { get; set; } = "";
        }

        static Info cached;
        static long cachedAt;
        static readonly object gate = new object();

        public static Info Current()
        {
            lock (gate)
            {
                if (cached != null && Environment.TickCount64 - cachedAt < 60_000) return cached;
                var i = new Info { ip = LanIp() };
                try { Netsh(i); } catch (Exception e) { Log.Write("net: netsh " + e.Message); }
                try
                {
                    var p = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
                    if (p != null)
                    {
                        // WinRT only knows the adapter ("Ethernet") on a wired connection: the network list (NLM) has the
                        // network's real name, as Get-NetConnectionProfile shows it ("TP-Link_FA3C_5G")
                        i.lan = NlmName() ?? p.ProfileName ?? "";
                        // newer Windows hides the SSID from apps without location access; the Wi-Fi profile name is the SSID
                        if (string.IsNullOrEmpty(i.ssid) && p.IsWlanConnectionProfile)
                        {
                            var s = p.WlanConnectionProfileDetails?.GetConnectedSsid();
                            i.ssid = string.IsNullOrEmpty(s) ? p.ProfileName ?? "" : s;
                        }
                    }
                }
                catch (Exception e) { Log.Write("net: profile " + e.Message); }
                cached = i; cachedAt = Environment.TickCount64;
                return i;
            }
        }

        /// <summary>Name of the connected network with internet access, from the Network List Manager (COM); null if none.</summary>
        static string NlmName()
        {
            try
            {
                var t = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
                if (t == null) return null;
                dynamic nlm = Activator.CreateInstance(t);
                string any = null;
                foreach (dynamic n in nlm.GetNetworks(1))            // NLM_ENUM_NETWORK_CONNECTED
                {
                    string name = n.GetName();
                    int conn = n.GetConnectivity();
                    if (string.IsNullOrWhiteSpace(name) || name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)) continue;
                    if ((conn & 0x40) != 0) return name;              // NLM_CONNECTIVITY_IPV4_INTERNET
                    any ??= name;
                }
                return any;
            }
            catch (Exception e) { Log.Write("net: network list " + e.Message); return null; }
        }

        static void Netsh(Info i)
        {
            var psi = new ProcessStartInfo("netsh", "wlan show interfaces") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            if (!Regex.IsMatch(text, @"(?im)^\s*State\s*:\s*connected")) return;
            var ssid = Regex.Match(text, @"(?im)^\s*SSID\s*:\s*(.+?)\s*$");
            var bssid = Regex.Match(text, @"(?im)^\s*(?:AP )?BSSID\s*:\s*([0-9a-f:]{17})");
            if (ssid.Success) i.ssid = ssid.Groups[1].Value;
            if (bssid.Success) i.bssid = bssid.Groups[1].Value.ToLowerInvariant();
        }

        /// <summary>The Wi-Fi / Ethernet IPv4 with a gateway (not Tailscale's 100.64/10, not link-local).</summary>
        static string LanIp()
        {
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces()
                             .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                                         (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 || n.NetworkInterfaceType == NetworkInterfaceType.Ethernet) &&
                                         !(n.Description + n.Name).Contains("Tailscale", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : 1))
                {
                    var props = n.GetIPProperties();
                    if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)) continue;
                    foreach (var a in props.UnicastAddresses)
                    {
                        if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var b = a.Address.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254) continue;
                        if (b[0] == 100 && b[1] >= 64 && b[1] < 128) continue;
                        return a.Address.ToString();
                    }
                }
            }
            catch { }
            return "";
        }
    }
}
