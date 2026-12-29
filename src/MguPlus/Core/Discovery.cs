using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace MguPlus.Core
{
    public sealed class GatewayInfo
    {
        public string Ip { get; set; } = "";
        public string Vin { get; set; } = "";
    }

    /// <summary>
    /// ENET gateway discovery (mgu7/discovery.py, Windows path): the 6-byte probe (length 0, type 0x0011) is
    /// broadcast to UDP 6811 on the broadcast address of every IPv4 adapter and then, always, to
    /// 255.255.255.255 and 169.254.255.255 (issue #48), each from a socket whose source Windows chooses; every
    /// answer with "BMWVIN" is a gateway.
    /// </summary>
    public static class Discovery
    {
        public const int Port = 6811;
        private static readonly byte[] Probe = { 0x00, 0x00, 0x00, 0x00, 0x00, 0x11 };
        private static readonly string[] Fallbacks = { "255.255.255.255", "169.254.255.255" };

        /// <summary>Broadcast address of every up IPv4 adapter (address | ~mask).</summary>
        public static List<string> AdapterBroadcasts()
        {
            var list = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                        {
                            continue;
                        }
                        int prefix = ua.PrefixLength;
                        if (prefix < 0 || prefix > 32)
                        {
                            continue;
                        }
                        if (IPAddress.IsLoopback(ua.Address))
                        {
                            continue;
                        }
                        byte[] ip = ua.Address.GetAddressBytes();
                        uint addr = ((uint)ip[0] << 24) | ((uint)ip[1] << 16) | ((uint)ip[2] << 8) | ip[3];
                        uint mask = prefix == 0 ? 0u : 0xFFFFFFFFu << (32 - prefix);
                        uint b = addr | ~mask;
                        string text = (b >> 24) + "." + ((b >> 16) & 255) + "." + ((b >> 8) & 255) + "." + (b & 255);
                        if (!list.Contains(text))
                        {
                            list.Add(text);
                        }
                    }
                }
            }
            catch (NetworkInformationException)
            {
                // adapters not readable: the fallbacks still go out
            }
            return list;
        }

        /// <summary>When no gateway answered: what Windows reports about its wired adapters (idrive7-8-ssh-root #99: the
        /// USB adapter of the cable showed "Media disconnected"). Windows only; elsewhere an empty list.</summary>
        public static List<string> AdapterHints(bool english)
        {
            var hints = new List<string>();
            if (!OperatingSystem.IsWindows())
            {
                return hints;
            }
            var wired = new List<NetworkInterface>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType != NetworkInterfaceType.Ethernet && ni.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet)
                    {
                        continue;
                    }
                    string d = ni.Description ?? "";
                    if (d.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) || d.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                        || d.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) || d.Contains("VPN", StringComparison.OrdinalIgnoreCase)
                        || d.Contains("TAP-", StringComparison.OrdinalIgnoreCase) || d.Contains("VMware", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    wired.Add(ni);
                }
            }
            catch (NetworkInformationException)
            {
                return hints;
            }
            if (wired.Count == 0)
            {
                hints.Add(english
                    ? "Windows shows no wired network adapter: the ENET cable (or its USB adapter) is not recognised. Check Device Manager > Network adapters."
                    : "Windows non vede nessuna scheda di rete via cavo: il cavo ENET (o il suo adattatore USB) non è riconosciuto. Controlla in Gestione dispositivi > Schede di rete.");
                return hints;
            }
            foreach (NetworkInterface ni in wired)
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                {
                    hints.Add(english
                        ? "Wired adapter \"" + ni.Description + "\": disconnected (media disconnected). The cable is not in the OBD socket, the car is asleep, or the cable is faulty."
                        : "Scheda via cavo \"" + ni.Description + "\": scollegata (media disconnected). Il cavo non è nella presa OBD, l'auto dorme oppure il cavo è guasto.");
                    continue;
                }
                var v4 = new List<string>();
                foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        v4.Add(ua.Address.ToString());
                    }
                }
                string addr = v4.Count > 0 ? string.Join(", ", v4) : (english ? "no IPv4 address" : "nessun indirizzo IPv4");
                hints.Add(english
                    ? "Wired adapter \"" + ni.Description + "\": connected, " + addr + ". The gateway did not answer: wake the car (open the driver's door, or press Start without the brake), switch the PC's Wi-Fi off and try again, or enter the gateway IP by hand."
                    : "Scheda via cavo \"" + ni.Description + "\": collegata, " + addr + ". Il gateway non ha risposto: sveglia l'auto (apri la portiera del guidatore o premi Start senza freno), spegni il Wi-Fi del PC e riprova, oppure scrivi a mano l'IP del gateway.");
            }
            return hints;
        }

        public static List<GatewayInfo> Discover(int timeoutMs = 500, Action<string>? log = null)
        {
            log ??= _ => { };
            var targets = AdapterBroadcasts();
            foreach (string fb in Fallbacks)
            {
                if (!targets.Contains(fb))
                {
                    targets.Add(fb);
                }
            }
            var order = new List<GatewayInfo>();
            foreach (string bcast in targets)
            {
                log("ENET discovery broadcast -> " + bcast + ":" + Port + " (from auto)");
                try
                {
                    using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                    udp.EnableBroadcast = true;
                    try
                    {
                        udp.Send(Probe, Probe.Length, new IPEndPoint(IPAddress.Parse(bcast), Port));
                    }
                    catch (SocketException)
                    {
                        continue;
                    }
                    DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    while (true)
                    {
                        int remain = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                        if (remain <= 0)
                        {
                            break;
                        }
                        if (!udp.Client.Poll(remain * 1000, SelectMode.SelectRead))
                        {
                            break;
                        }
                        var remote = new IPEndPoint(IPAddress.Any, 0);
                        byte[] data;
                        try
                        {
                            data = udp.Receive(ref remote);
                        }
                        catch (SocketException)
                        {
                            break;
                        }
                        string? vin = ParseReply(data);
                        if (vin == null)
                        {
                            log("Ignored a UDP " + Port + " reply from " + remote.Address + " (no BMWVIN marker).");
                            continue;
                        }
                        string ip = remote.Address.ToString();
                        if (!order.Exists(g => g.Ip == ip))
                        {
                            order.Add(new GatewayInfo { Ip = ip, Vin = vin.Length > 17 ? vin.Substring(0, 17) : vin });
                        }
                    }
                }
                catch (SocketException)
                {
                    // this broadcast is not usable here
                }
            }
            return order;
        }

        /// <summary>discovery.parse_reply: NULs removed, 17 characters after "BMWVIN"; null without the marker.</summary>
        public static string? ParseReply(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return null;
            }
            var sb = new StringBuilder(data.Length);
            foreach (byte b in data)
            {
                if (b == 0)
                {
                    continue;
                }
                sb.Append(b < 0x80 ? (char)b : '�');
            }
            string text = sb.ToString();
            int i = text.IndexOf("BMWVIN", StringComparison.Ordinal);
            if (i < 0)
            {
                return null;
            }
            int start = i + 6;
            int len = Math.Min(17, Math.Max(0, text.Length - start));
            return text.Substring(start, len);
        }
    }
}
