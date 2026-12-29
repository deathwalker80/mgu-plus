using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MguPlus.Core
{
    /// <summary>
    /// Read-only coding backup, taken before a flash (mgu7/preflight.py): DIDs 0x3000-0x3FFF read twice and
    /// compared, the identification 0xF100-0xF1FF and the SVK, written as backup.json, coding_MGU.txt, the NCD
    /// file CAFD_*.ncd, RESTORE.txt and SHA256SUMS. Only UDS 0x22 in the default session: no session, no SecurityAccess, no write.
    /// </summary>
    public static class Preflight
    {
        public static readonly Profile PCoding = new Profile("coding-scan", 2001, 80, 50, 0);
        public const int CodingFirst = 0x3000;
        public const int CodingLast = 0x3FFF;
        public const int IdentFirst = 0xF100;
        public const int IdentLast = 0xF1FF;
        public const int MaxSilent = 16;

        private const string RestoreNote = "MGU coding backup, taken read-only before a flash\n"
            + "VIN:   {vin}\n"
            + "Taken: {taken} UTC\n"
            + "CAFD:  {cafd}\n"
            + "SVK:   {svk}\n"
            + "\n"
            + "Files\n"
            + "- coding_MGU.txt : the MGU's coding, byte for byte ({blocks} blocks, DID 0x3000-0x3FFF),\n"
            + "                   read twice and compared\n"
            + "- {ncd_line}\n"
            + "- backup.json    : the same, plus the identification DIDs and the full SVK, as JSON\n"
            + "- SHA256SUMS     : checksums of the files above\n"
            + "\n"
            + "Restoring after a flash\n"
            + "The flash invalidates the CAFD coding. Put it back with:\n"
            + "  1. MGU Plus, Coding > Restore: writes these blocks back over ENET (coding session, M7F1 key,\n"
            + "     finalize, VIN pairing, restart) and reads them back after the restart.\n"
            + "  2. E-Sys, if HU_MGU still reports the CAFD of this backup (the CAFD line above): put the .ncd\n"
            + "     file above in the project's NCD folder and code HU_MGU with it (Code FDL).\n"
            + "  3. E-Sys, if HU_MGU reports CAFD FFFFFFFF (normal after a flash): Read FA and Activate FA, read\n"
            + "     the SVT, right-click the CAFD entry under HU_MGU > Detect CAF for SWE (it only reads).\n"
            + "     - If the list has the CAFD of this backup: pick it, Code, then Code FDL with the .ncd file.\n"
            + "     - If it does not: pick the last one (the newest your PSdZData has) and Code (VO coding):\n"
            + "       HU_MGU is coded by vehicle order, from the car's FA. The .ncd file belongs to the older\n"
            + "       CAFD and does not fit the newer one: set your own changes again by hand, with the .ncd\n"
            + "       file as the record of your coding.\n"
            + "     The .ncd alone does not apply while the CAFD is missing. Prefer E-Sys to BimmerCode: on some\n"
            + "     cars BimmerCode's restore does not write the full coding back and reports no error.\n"
            + "Navigation maps are not coding (they live on a separate disk partition), so the flash does not\n"
            + "touch them. BMW Digital Key pairings and some personal settings are lost on a flash regardless.\n";

        /// <summary>Payload after 62 DID, or null for a negative or absent identifier. Read only.</summary>
        public static byte[]? ReadDid(EnetClient client, byte dst, int ident, Profile? profile = null)
        {
            return AskDid(client, dst, ident, profile).body;
        }

        /// <summary>
        /// The payload (or null) and whether the unit answered: false when it sent nothing for this identifier, not even a
        /// refusal. The answer is awaited up to the overall time: a slow block is not an absent one.
        /// </summary>
        private static (byte[]? body, bool answered) AskDid(EnetClient client, byte dst, int ident, Profile? profile = null)
        {
            byte[] req = { 0x22, (byte)(ident >> 8), (byte)(ident & 0xFF) };
            List<HFrameRaw> raw = client.Request(dst, req, profile ?? PCoding, true);
            Uds? x = Hsfz.MatchResponse(raw, dst);
            if (x == null || x.IsPending)
            {
                return (null, false);
            }
            if (x.Negative)
            {
                return (null, true);
            }
            if (x.Data.Length >= 3 && x.Data[0] == 0x62 && x.Data[1] == req[1] && x.Data[2] == req[2])
            {
                return (x.Data.AsSpan(3).ToArray(), true);
            }
            return (null, true);
        }

        /// <summary>The blocks found; holes gets the identifiers without any answer that have a block after them.</summary>
        private static SortedDictionary<string, string> Scan(EnetClient client, byte dst, int first, int last, string label, Action<string> log, List<string>? holes = null)
        {
            log("  " + label + " (0x" + first.ToString("X4") + "-0x" + last.ToString("X4") + ")...");
            var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var unanswered = new List<string>();
            int silent = 0;
            for (int d = first; d <= last; d++)
            {
                (byte[]? body, bool answered) = AskDid(client, dst, d);
                if (body == null)
                {
                    silent++;
                    if (!answered)
                    {
                        unanswered.Add(d.ToString("X4"));
                    }
                    if (silent >= MaxSilent)
                    {
                        log("    stopped at 0x" + d.ToString("X4") + ": the unit is no longer answering this range");
                        break;
                    }
                    continue;
                }
                silent = 0;
                holes?.AddRange(unanswered);
                unanswered.Clear();
                found[d.ToString("X4")] = Hex.Lower(body);
            }
            log("    " + found.Count + " block(s)");
            return found;
        }

        public static string? ReadVin(EnetClient client, byte dst = Hsfz.Mgu)
        {
            byte[]? body = ReadDid(client, dst, 0xF190);
            return body != null && body.Length > 0 ? Tool.AsciiReplace(body).Trim('\0', ' ') : null;
        }

        public sealed class BackupResult
        {
            public string Folder { get; set; } = "";
            public bool Verified { get; set; }
            public string? Ncd { get; set; }
        }

        /// <summary>Reads the coding (twice, compared), the identification and the SVK, and writes the backup.</summary>
        public static BackupResult Backup(EnetClient client, Svk svk, string outRoot, string? vin, Action<string> log)
        {
            string? read = string.IsNullOrEmpty(vin) ? ReadVin(client) : vin;
            string v = (string.IsNullOrEmpty(read) ? "UNKNOWN" : read).Trim();
            string taken = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
            SvkRecord? cafd = svk.Find("CAFD");
            string cafdText = cafd != null ? cafd.ToString() : "none";
            log("Reading the MGU coding and identification (read-only):");
            var holes = new List<string>();
            SortedDictionary<string, string> coding = Scan(client, Hsfz.Mgu, CodingFirst, CodingLast, "coding", log, holes);
            SortedDictionary<string, string> ident = Scan(client, Hsfz.Mgu, IdentFirst, IdentLast, "identification", log);
            log("  verifying the coding (second read)...");
            var diff = new List<string>();
            foreach (KeyValuePair<string, string> d in coding)
            {
                byte[]? again = ReadDid(client, Hsfz.Mgu, Convert.ToInt32(d.Key, 16));
                if (Hex.Lower(again ?? Array.Empty<byte>()) != d.Value)
                {
                    diff.Add(d.Key);
                }
            }
            bool verified = diff.Count == 0 && holes.Count == 0 && coding.Count > 0 && !Ncd.NoCoding(cafdText);
            log("    " + (coding.Count > 0 && diff.Count == 0 && holes.Count == 0 ? "identical: " + coding.Count + " blocks" : diff.Count > 0 ? "differences in " + string.Join(", ", diff)
                : holes.Count > 0 ? "no answer for " + string.Join(", ", holes) : "no coding read"));
            if (Ncd.NoCoding(cafdText))
            {
                log("WARNING: the head unit has no coding now (CAFD FFFFFFFF, normal after a flash): this backup cannot be used for a restore. Use the one taken before the flash.");
            }

            string safeVin = new string(v.Where(char.IsLetterOrDigit).ToArray());
            string folder = Path.Combine(outRoot, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + (safeVin.Length > 0 ? safeVin : "UNKNOWN"));
            Directory.CreateDirectory(folder);
            var json = new JsonObject
            {
                ["taken"] = taken,
                ["vin"] = v,
                ["svk"] = new JsonArray(svk.Strings().Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                ["cafd"] = cafdText,
                ["coding"] = ToJson(coding),
                ["identification"] = ToJson(ident),
                ["verified"] = verified,
            };
            var enc = new UTF8Encoding(false);
            File.WriteAllText(Path.Combine(folder, "backup.json"), json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), enc);
            var sb = new StringBuilder();
            sb.Append("# MGU (0x63) ").Append(cafdText).Append("  VIN ").Append(v).Append("  ").Append(taken).Append(" UTC\n");
            foreach (KeyValuePair<string, string> d in coding)
            {
                sb.Append(d.Key).Append(": ").Append(d.Value).Append('\n');
            }
            File.WriteAllText(Path.Combine(folder, "coding_MGU.txt"), sb.ToString(), enc);
            var names = new List<string> { "backup.json", "coding_MGU.txt", "RESTORE.txt" };
            (string id, int[] version)? cafdId = Ncd.ParseCafd(cafdText);
            string? ncdName = cafdId != null && coding.Count > 0 ? Ncd.FileName(cafdId.Value.id, cafdId.Value.version) : null;
            string ncdLine;
            if (ncdName != null)
            {
                File.WriteAllBytes(Path.Combine(folder, ncdName), Encoding.ASCII.GetBytes(Ncd.Write(cafdId!.Value.id, cafdId.Value.version, coding)));
                names.Add(ncdName);
                ncdLine = ncdName + " : the coding blocks 0x3000-0x303F as a BMW NCD file (E-Sys, BimmerUtility, Autel)";
            }
            else
            {
                ncdLine = "no .ncd file: the MGU reported no CAFD when the backup was taken";
            }
            string note = RestoreNote.Replace("{vin}", v).Replace("{taken}", taken).Replace("{cafd}", cafdText).Replace("{svk}", svk.Summary())
                .Replace("{blocks}", coding.Count.ToString()).Replace("{ncd_line}", ncdLine);
            File.WriteAllText(Path.Combine(folder, "RESTORE.txt"), note, enc);
            var sums = new StringBuilder();
            foreach (string name in names)
            {
                sums.Append(Hash.Sha256File(Path.Combine(folder, name))).Append("  ").Append(name).Append('\n');
            }
            File.WriteAllText(Path.Combine(folder, "SHA256SUMS"), sums.ToString(), enc);
            return new BackupResult { Folder = folder, Verified = verified, Ncd = ncdName };
        }

        private static JsonObject ToJson(SortedDictionary<string, string> d)
        {
            var o = new JsonObject();
            foreach (KeyValuePair<string, string> kv in d)
            {
                o[kv.Key] = kv.Value;
            }
            return o;
        }
    }
}
