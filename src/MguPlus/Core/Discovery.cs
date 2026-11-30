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
