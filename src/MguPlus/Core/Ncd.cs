using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MguPlus.Core
{
    /// <summary>
    /// The MGU's coding as a BMW NCD file (Motorola S-record text), next to backup.json (mgu7/ncd.py, ported 1:1).
    /// Format as published by Bimmhacks (installer/srec.py, v1.27.0), checked there against the checksums of a
    /// BimmerUtility backup and a live ENET coding capture of an HU_MGU: one S0 (address 0000, CAFD id + version),
    /// S2 records with address (DID &lt;&lt; 8) | offset and at most 32 data bytes, one S5 with the S2 count, uppercase
    /// hex, CRLF, checksum 0xFF - low byte of the sum. File name CAFD_&lt;8 hex&gt;_&lt;v1&gt;_&lt;v2&gt;_&lt;v3&gt;.ncd.
    /// </summary>
    public static class Ncd
    {
        public const int MaxData = 32;
        public const int DataFirst = 0x3000;
        public const int DataLast = 0x303F;

        private static readonly Regex CafdPattern = new Regex(@"CAFD[ _]([0-9A-Fa-f]{8})_(\d{1,3})[._](\d{1,3})[._](\d{1,3})", RegexOptions.CultureInvariant);

        /// <summary>True for the CAFD text of a unit without coding ("none", or FFFFFFFF after a flash).</summary>
        public static bool NoCoding(string? text)
        {
            return text != null && (text == "none" || text.Contains("FFFFFFFF", StringComparison.OrdinalIgnoreCase));
        }

        private static string Record(int type, byte[] addr, byte[] data)
        {
            byte[] body = new[] { (byte)(addr.Length + data.Length + 1) }.Concat(addr).Concat(data).ToArray();
            int sum = body.Sum(b => b) & 0xFF;
            return "S" + type.ToString(CultureInfo.InvariantCulture) + Convert.ToHexString(body) + (0xFF - sum).ToString("X2");
        }

        /// <summary>"CAFD 00003E52_008.010.101" -> ("00003E52", [8, 10, 101]), or null when absent or empty.</summary>
        public static (string id, int[] version)? ParseCafd(string? text)
        {
            Match m = CafdPattern.Match(text ?? "");
            if (!m.Success || string.Equals(m.Groups[1].Value, "FFFFFFFF", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return (m.Groups[1].Value.ToUpperInvariant(), new[]
            {
                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
            });
        }

        public static string FileName(string cafdId, int[] version)
        {
            return "CAFD_" + cafdId + "_" + version[0].ToString("D3") + "_" + version[1].ToString("D3") + "_" + version[2].ToString("D3") + ".ncd";
        }

        /// <summary>coding: {"3000": hex, ...} -> the NCD text. Only the coding blocks 0x3000-0x303F, in order.</summary>
        public static string Write(string cafdId, int[] version, IEnumerable<KeyValuePair<string, string>> coding)
        {
            var lines = new List<string>
            {
                Record(0, new byte[] { 0, 0 }, Convert.FromHexString(cafdId).Concat(version.Select(v => (byte)v)).ToArray()),
            };
            int count = 0;
            foreach (KeyValuePair<string, string> kv in coding.OrderBy(k => int.Parse(k.Key, NumberStyles.HexNumber, CultureInfo.InvariantCulture)))
            {
                int did = int.Parse(kv.Key, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (did < DataFirst || did > DataLast)
                {
                    continue;
                }
                byte[] data = Convert.FromHexString(kv.Value);
                for (int off = 0; off < data.Length; off += MaxData)
                {
                    lines.Add(Record(2, new[] { (byte)(did >> 8), (byte)(did & 0xFF), (byte)off }, data.Skip(off).Take(MaxData).ToArray()));
                    count++;
                }
            }
            lines.Add(Record(5, new[] { (byte)(count >> 8), (byte)(count & 0xFF) }, Array.Empty<byte>()));
            return string.Join("\r\n", lines) + "\r\n";
        }
    }
}
