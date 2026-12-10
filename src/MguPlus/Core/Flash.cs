using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace MguPlus.Core
{
    public sealed class FlashError : Exception
    {
        public FlashError(string message) : base(message)
        {
        }
    }

    /// <summary>A frame of the flash contract (mgu7/flash.py HFrame: diagnostic, tester to MGU or gateway).</summary>
    public sealed class HFrame
    {
        public int Type { get; }
        public byte Src { get; }
        public byte Dst { get; }
        public byte[] Payload { get; }

        public HFrame(int type, byte src, byte dst, byte[] payload)
        {
            if (type != 1)
            {
                throw new FlashError("A diagnostic frame with a UDS payload is required.");
            }
            if (src != Hsfz.Tester)
            {
                throw new FlashError("The frame came from an unexpected tester address 0x" + src.ToString("X2") + ".");
            }
            if (dst != Hsfz.Mgu && dst != Hsfz.Gateway)
            {
                throw new FlashError("The frame was aimed at an unexpected ECU address 0x" + dst.ToString("X2") + ".");
            }
            Type = type;
            Src = src;
            Dst = dst;
            Payload = payload;
        }
    }

    /// <summary>mgu7/flash.py PFrame.</summary>
    public sealed class PFrame
    {
        public HFrame H { get; }

        public PFrame(HFrame h)
        {
            H = h;
        }

        public byte[] Payload
        {
            get { return H.Payload; }
        }

        public int Sid
        {
            get { return Payload[0]; }
        }

        public int Sub
        {
            get { return Payload[1]; }
        }

        public bool IsTransfer
        {
            get { return Sid == 54; }
        }

        public bool IsFinish
        {
            get { return Sid == 55; }
        }

        public bool IsSuppressedTesterPresent
        {
            get { return Sid == 62 && Sub == 128; }
        }

        public bool IsEcuReset
        {
            get { return Sid == 17 && Sub == 1; }
        }

        /// <summary>
        /// DiagnosticSessionControl -> programmingSession (10 02): the frame that gates SecurityAccess and everything
        /// after it. If the HU never enters it, the rest of the flash cannot succeed (upstream e1d0bdd).
        /// </summary>
        public bool IsProgrammingSession
        {
            get { return Sid == 16 && Sub == 2; }
        }

        private static readonly Dictionary<int, string> Labels = new Dictionary<int, string>
        {
            [16] = "Diagnostic session",
            [17] = "ECU reset",
            [34] = "Read identifier",
            [39] = "Security access",
            [40] = "Communication control",
            [46] = "Write identifier",
            [49] = "Routine control",
            [52] = "Request download",
            [55] = "Finish transfer",
            [62] = "Tester present",
            [133] = "DTC setting",
        };

        public string Kind
        {
            get
            {
                if (IsTransfer)
                {
                    return "Transfer data block " + Sub.ToString("X2");
                }
                return Labels.TryGetValue(Sid, out string? l) ? l : "Unknown service";
            }
        }
    }

    public sealed class Part
    {
        public int Start { get; }
        public int End { get; }
        public int Index { get; }
        public int Count { get; }

        public Part(int start, int end, int index, int count)
        {
            Start = start;
            End = end;
            Index = index;
            Count = count;
        }
    }

    public sealed class Contract
    {
        public string Variant { get; }
        public int Frames { get; }
        public int Padding { get; }
        public int Asset { get; }
        public string Label { get; }

        public Contract(string variant, int frames, int padding, int asset, string label)
        {
            Variant = variant;
            Frames = frames;
            Padding = padding;
            Asset = asset;
            Label = label;
        }
    }

    /// <summary>The decoded flash contract (mgu7/flash.py FlashData).</summary>
    public sealed class FlashData
    {
        public const string Id7 = "id7";
        public const string Id8Bdc3 = "id8-bdc3";
        public const string Id8Bcp = "id8-bcp";

        public static readonly Dictionary<string, Contract> Contracts = new Dictionary<string, Contract>
        {
            [Id7] = new Contract("A", 174, 0, 13, "MGU ID7 • BDC2 / BDC3"),
            [Id8Bdc3] = new Contract("a", 173, 7, 14, "MGU ID8 • BDC3"),
            [Id8Bcp] = new Contract("B", 173, 9, 15, "MGU ID8 • BCP"),
        };

        private static readonly Regex VinRe = new Regex("^[A-HJ-NPR-Z0-9]{17}$", RegexOptions.CultureInvariant);
        private static readonly Regex HexRe = new Regex("^[0-9A-F]+$", RegexOptions.CultureInvariant);

        public string Name { get; }
        public string Vin { get; }
        public List<PFrame> Frames { get; }
        public List<Part> Parts { get; }
        public int Padding { get; }

        private FlashData(string name, string vin, List<PFrame> frames, List<Part> parts, int padding)
        {
            Name = name;
            Vin = vin;
            Frames = frames;
            Parts = parts;
            Padding = padding;
        }

        public string Variant
        {
            get { return Contracts[Name].Variant; }
        }

        public string Label
        {
            get { return Contracts[Name].Label; }
        }

        public bool Validated
        {
            get { return Frames.Count == Contracts[Name].Frames; }
        }

        public int TransferBytes
        {
            get { return Parts.Sum(p => p.Count); }
        }

        public int PartAt(int index)
        {
            foreach (Part p in Parts)
            {
                if (p.Start <= index && index <= p.End)
                {
                    return p.Index;
                }
            }
            return 0;
        }

        public static FlashData Build(string name, string? vin, byte[] material)
        {
            if (!Contracts.TryGetValue(name, out Contract? c))
            {
                throw new FlashError("Unsupported MGU flash contract.");
            }
            string v = NormalizeVin(vin);
            if (material == null || material.Length == 0)
            {
                throw new FlashError("The flash material image is required.");
            }
            (List<PFrame> frames, int padding) = ParseMaterial(material, v);
            ValidateBoundaries(frames, v);
            List<Part> parts = ScanParts(frames);
            if (frames.Count != c.Frames || padding != c.Padding)
            {
                throw new FlashError("The " + c.Label + " flash contract decoded " + frames.Count + " frames and " + padding
                    + " padding byte(s); expected " + c.Frames + " frames and " + c.Padding + " padding byte(s).");
            }
            return new FlashData(name, v, frames, parts, padding);
        }

        public static string NormalizeVin(string? vin)
        {
            string v = (vin ?? "").Trim().ToUpperInvariant();
            if (!VinRe.IsMatch(v))
            {
                throw new FlashError("A valid 17-character VIN (excluding I, O and Q) is required.");
            }
            return v;
        }

        private static byte[] DecodeHexCheck(byte[] line)
        {
            if (line.Length == 0)
            {
                return Array.Empty<byte>();
            }
            string text;
            try
            {
                text = new ASCIIEncoding().GetString(line);
                foreach (byte b in line)
                {
                    if (b > 127)
                    {
                        throw new FlashError("The flash material contains invalid hexadecimal data.");
                    }
                }
            }
            catch (DecoderFallbackException)
            {
                throw new FlashError("The flash material contains invalid hexadecimal data.");
            }
            if (text.Length % 2 != 0 || !HexRe.IsMatch(text))
            {
                throw new FlashError("The flash material contains invalid hexadecimal data.");
            }
            return Convert.FromHexString(text);
        }

        /// <summary>bytes.strip(b'\r \t\x0b\x0c') on [start, end).</summary>
        private static byte[] Strip(byte[] m, int start, int end)
        {
            static bool ws(byte b)
            {
                return b == 13 || b == 32 || b == 9 || b == 11 || b == 12;
            }
            while (start < end && ws(m[start]))
            {
                start++;
            }
            while (end > start && ws(m[end - 1]))
            {
                end--;
            }
            return m.AsSpan(start, end - start).ToArray();
        }

        private static (List<PFrame>, int) ParseMaterial(byte[] material, string vin)
        {
            var blob = new List<byte>();
            int entries = 0;
            int start = -1;
            int n = material.Length;
            byte[] vinBytes = Encoding.ASCII.GetBytes(vin);
            for (int i = 0; i < n; i++)
            {
                byte b = material[i];
                if (b == 10)
                {
                    if (start >= 0)
                    {
                        blob.AddRange(DecodeHexCheck(Strip(material, start, i)));
                        if (entries == 170)
                        {
                            blob.AddRange(vinBytes);
                        }
                        entries++;
                        start = -1;
                    }
                }
                else if (start < 0)
                {
                    start = i;
                }
            }
            if (start >= 0)
            {
                blob.AddRange(DecodeHexCheck(Strip(material, start, n)));
                if (entries == 170)
                {
                    blob.AddRange(vinBytes);
                }
                entries++;
            }
            if (entries == 0)
            {
                throw new FlashError("The flash material contains no data.");
            }
            var frames = new List<PFrame>();
            int padding = 0;
            int off = 0;
            byte[] data = blob.ToArray();
            while (off + 6 <= data.Length)
            {
                uint ln = ((uint)data[off] << 24) | ((uint)data[off + 1] << 16) | ((uint)data[off + 2] << 8) | data[off + 3];
                if (data[off + 4] == 0 && data[off + 5] == 1 && ln >= 2 && off + 6 + (long)ln <= data.Length)
                {
                    var payload = data.AsSpan(off + 8, (int)ln - 2).ToArray();
                    frames.Add(new PFrame(new HFrame(1, data[off + 6], data[off + 7], payload)));
                    off += 6 + (int)ln;
                }
                else
                {
                    off += 1;
                    padding += 1;
                }
            }
            padding += data.Length - off;
            return (frames, padding);
        }

        private static void ValidateBoundaries(List<PFrame> frames, string vin)
        {
            if (frames.Count < 5)
            {
                throw new FlashError("Flash contract is unexpectedly short.");
            }
            if (!frames[0].Payload.SequenceEqual(Hex.Parse("31 03 A0 FD")) || !frames[1].Payload.SequenceEqual(Hex.Parse("22 80 00"))
                || !frames[frames.Count - 1].Payload.SequenceEqual(Hex.Parse("11 01")))
            {
                throw new FlashError("Flash contract boundary commands do not match the proven sequence.");
            }
            byte[] vinFrame = Hex.Parse("2E F1 90").Concat(Encoding.ASCII.GetBytes(vin)).ToArray();
            if (frames.Count(f => f.Payload.SequenceEqual(vinFrame)) != 1)
            {
                throw new FlashError("Flash contract must contain exactly one vehicle-identification write frame.");
            }
            if (frames.Count(f => f.Sid == 39 && f.Sub == 17) != 2)
            {
                throw new FlashError("Flash contract must contain two SecurityAccess seed requests.");
            }
        }

        private static List<Part> ScanParts(List<PFrame> frames)
        {
            var parts = new List<Part>();
            int start = -1;
            int lastBn = -1;
            int count = 0;
            void close(int end)
            {
                if (start >= 0)
                {
                    parts.Add(new Part(start, end, parts.Count + 1, count));
                    start = -1;
                    lastBn = -1;
                    count = 0;
                }
            }
            for (int i = 0; i < frames.Count; i++)
            {
                PFrame f = frames[i];
                if (f.IsTransfer)
                {
                    int bn = f.Sub;
                    if (start < 0 || (lastBn >= bn && !(lastBn == 255 && bn == 0)))
                    {
                        close(i - 1);
                        start = i;
                    }
                    lastBn = bn;
                    count += f.Payload.Length;
                }
                else if (f.IsFinish)
                {
                    close(i);
                }
                else
                {
                    close(i - 1);
                }
            }
            close(frames.Count - 1);
            return parts;
        }

        /// <summary>
        /// flash.patch_region_file: the one unsigned HAR region (RequestDownload to ..F0 A0..) installs path/data
        /// instead of the stock debugCA; same frames, same block numbers, same lengths, only the content changes.
        /// </summary>
        public (int rdIndex, List<int> transferIndices, int regionBytes) PatchRegionFile(string path, byte[] filedata)
        {
            int rd = -1;
            for (int i = 0; i < Frames.Count; i++)
            {
                byte[] p = Frames[i].Payload;
                if (p.Length >= 7 && p[0] == 52 && p[4] == 240 && p[5] == 160)
                {
                    rd = i;
                    break;
                }
            }
            if (rd < 0)
            {
                throw new FlashError("This flash contract has no unsigned HAR region (F0A0 RequestDownload); the key-flash repair is not available for it.");
            }
            var xf = new List<int>();
            int j = rd + 1;
            while (j < Frames.Count && Frames[j].Payload.Length > 0 && Frames[j].Payload[0] == 54)
            {
                xf.Add(j);
                j++;
            }
            if (xf.Count == 0)
            {
                throw new FlashError("The unsigned HAR region carries no TransferData frames.");
            }
            byte[] orig = xf.SelectMany(k => Frames[k].Payload.Skip(2)).ToArray();
            byte[] region = Har.ReplaceRegionWithFile(orig, path, filedata);
            if (region.Length != orig.Length)
            {
                throw new FlashError("The patched region length changed (" + region.Length + " != " + orig.Length + ").");
            }
            int pos = 0;
            foreach (int k in xf)
            {
                PFrame old = Frames[k];
                int blen = old.Payload.Length - 2;
                var np = new byte[2 + blen];
                np[0] = 54;
                np[1] = old.Payload[1];
                Array.Copy(region, pos, np, 2, blen);
                pos += blen;
                Frames[k] = new PFrame(new HFrame(old.H.Type, old.H.Src, old.H.Dst, np));
            }
            return (rd, xf, orig.Length);
        }
    }

    /// <summary>M7F1 security operands (mgu7/flash.py SecurityOperands): RSA-1024 key from the 268-byte blob.</summary>
    public sealed class SecurityOperands
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("M7F1");
        private static readonly byte[] Prefix = { 255, 255, 255, 255, 0, 0, 63, 54 };
        private readonly BigInteger _exponent;
        private readonly BigInteger _modulus;

        public SecurityOperands(byte[] blob)
        {
            if (blob == null || blob.Length != 268)
            {
                throw new FlashError("The M7F1 security operands must contain exactly 268 bytes.");
            }
            if (!blob.AsSpan(0, 4).SequenceEqual(Magic))
            {
                throw new FlashError("The M7F1 security operands are unavailable.");
            }
            if (BitConverter.ToUInt16(blob, 4) != 1 || BitConverter.ToUInt16(blob, 6) != 12 || BitConverter.ToUInt16(blob, 8) != 128 || BitConverter.ToUInt16(blob, 10) != 128)
            {
                throw new FlashError("The M7F1 security operands are unavailable.");
            }
            _exponent = new BigInteger(blob.AsSpan(12, 128), isUnsigned: true, isBigEndian: true);
            _modulus = new BigInteger(blob.AsSpan(140, 128), isUnsigned: true, isBigEndian: true);
            if (_exponent <= 0 || _modulus <= 0)
            {
                throw new FlashError("The M7F1 security operands are unavailable.");
            }
        }

        public byte[] ComputeKeyPayload(byte[] seed, int level)
        {
            if (seed.Length != 8)
            {
                throw new FlashError("The M7F1 seed must contain 8 bytes.");
            }
            byte[] digest = SHA256.HashData(Prefix.Concat(seed).ToArray());
            var value = new BigInteger(digest, isUnsigned: true, isBigEndian: false);
            BigInteger key = BigInteger.ModPow(value, _exponent, _modulus);
            byte[] kb = key.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (kb.Length > 128)
            {
                throw new FlashError("The M7F1 key exceeded its 128-byte field.");
            }
            var field = new byte[128];
            Array.Copy(kb, 0, field, 128 - kb.Length, kb.Length);
            var payload = new List<byte> { 39, (byte)level, 0, 0, 0, 32 };
            for (int i = 124; i > -4; i -= 4)
            {
                payload.AddRange(field.AsSpan(i, 4).ToArray());
            }
            if (payload.Count != 134)
            {
                throw new FlashError("The M7F1 key did not produce a full 1024-bit field.");
            }
            return payload.ToArray();
        }
    }

    public sealed class FlashResult
    {
        public string Variant { get; set; } = "";
        public string Vin { get; set; } = "";
        public int Frames { get; set; }
        public int Keys { get; set; }
        public int Pendings { get; set; }
        public int ResetSilences { get; set; }
        public int Rule3422 { get; set; }
        public int ExpectedCompat { get; set; }
        public int Warnings { get; set; }
        public int LegacyAdvances { get; set; }

        public string Summary()
        {
            return "Flash sequence finished: " + Frames + " frames, " + Keys + " security responses, " + Pendings + " pending responses, "
                + Warnings + " response warning(s), including " + LegacyAdvances + " legacy-response advance(s). Expected compatibility response: "
                + ExpectedCompat + ".";
        }
    }

    public delegate void FlashProgress(int human, int count, int percent, int part, string kind, string text);

    /// <summary>
    /// The proven flash sequence (mgu7/flash.py FlashEngine.run), ported rule by rule: suppressed tester present
    /// with its pause, the gateway-functional tail routines, the final reset, the unreachable / session-not-ready
    /// resends after a reset, SecurityAccess with the locally computed M7F1 key, the compatibility rules and the
    /// stop after 10 consecutive 7F 36 24.
    /// </summary>
    public sealed class FlashEngine
    {
        public const int SleepTesterPresentMs = 1050;
        public const int SleepHardResetMs = 3500;
        public const int ResponseTimeoutMs = 15000;
        public const int StopLimit3624 = 10;
        public const int ResetReachableWaitMs = 60000;
        public const int ResetReachablePollMs = 2000;

        private static readonly int[] SessionRetryNrcs = { 0x22, 0x7E, 0x7F };

        private readonly EnetClient _client;
        private readonly SecurityOperands? _operands;
        private readonly Func<bool>? _gate;
        public int ResponseTimeout { get; set; } = ResponseTimeoutMs;
        public int TesterPresentMs { get; set; } = SleepTesterPresentMs;
        public int HardResetMs { get; set; } = SleepHardResetMs;
        public int ReachableWaitMs { get; set; } = ResetReachableWaitMs;
        public int ReachablePollMs { get; set; } = ResetReachablePollMs;

        public FlashEngine(EnetClient client, SecurityOperands? operands, Func<bool>? gate = null)
        {
            _client = client;
            _operands = operands;
            _gate = gate;
        }

        private static bool IsUnreachable(Response r)
        {
            return !r.Timeout && r.Frame != null && r.Type != Hsfz.TypeDiag;
        }

        private static bool IsSessionNotReady(PFrame frame, Response r)
        {
            if (frame.Sid != 0x10)
            {
                return false;
            }
            if (r.Timeout)
            {
                return true;
            }
            Uds? x = r.Payload;
            return x != null && x.Negative && x.Sid == 0x10 && SessionRetryNrcs.Contains(x.Nrc);
        }

        private static bool IsSeedLevel(int b)
        {
            return b == 1 || b == 17;
        }

        private static bool X7f(byte[]? payload, int sid, int nrc)
        {
            return payload != null && payload.Length == 3 && payload[0] == 127 && payload[1] == sid && payload[2] == nrc;
        }

        private static bool XNegative(byte[]? payload)
        {
            return payload != null && payload.Length >= 3 && payload[0] == 127;
        }

        private static bool XPositive(byte[]? payload, int requestSid)
        {
            if (payload == null || payload.Length == 0)
            {
                return false;
            }
            if (payload[0] != 103)
            {
                return payload[0] == ((requestSid + 64) & 255);
            }
            return true;
        }

        private static bool MatchesRdF08000(byte[] p)
        {
            return p.Length == 11 && p[0] == 52 && p[1] == 0 && p[2] == 68 && p[3] == 0 && p[4] == 240 && p[5] == 128 && p[6] == 0 && p[7] == 1 && p[8] == 51 && p[9] == 112 && p[10] == 0;
        }

        private static bool MatchesRdF0A00xx(byte[] p, int b2)
        {
            return p.Length == 11 && p[0] == 52 && p[1] == 0 && p[2] == 68 && p[3] == 0 && p[4] == 240 && p[5] == 160 && p[6] == 0 && p[7] == 0 && p[8] == 0 && p[9] == 6 && p[10] == b2;
        }

        private static bool Is22F186(byte[]? p)
        {
            return p != null && p.Length == 3 && p[0] == 34 && p[1] == 241 && p[2] == 134;
        }

        private static bool SameEndpoints(HFrame a, HFrame b)
        {
            return a.Src == b.Src && a.Dst == b.Dst;
        }

        public static void ValidateRoute(Response response, HFrame t, string where = "ECU response")
        {
            HFrameRaw? frame = response.Frame;
            if (frame == null)
            {
                throw new HsfzError("Flash frame: the " + where + " was missing.");
            }
            if (frame.Type != 1)
            {
                throw new HsfzError("Flash frame: the " + where + " used HSFZ type 0x" + frame.Type.ToString("X4") + ".");
            }
            bool ok;
            string unexpected = "Flash frame: the " + where + " came from unexpected HSFZ endpoint 0x" + frame.Src.ToString("X2") + "→0x" + frame.Dst.ToString("X2")
                + "; expected a response to 0x" + t.Src.ToString("X2") + "→0x" + t.Dst.ToString("X2") + ".";
            if (t.Dst != Hsfz.Gateway)
            {
                ok = frame.Src == t.Dst;
            }
            else
            {
                if (frame.Src == 0 || frame.Src == t.Src)
                {
                    throw new HsfzError(unexpected);
                }
                ok = frame.Src != t.Dst;
            }
            if (!(ok && frame.Dst == t.Src))
            {
                throw new HsfzError(unexpected);
            }
        }

        private static readonly Dictionary<int, int> USidEcho = new Dictionary<int, int> { [34] = 2, [46] = 2, [49] = 3 };

        public static void ValidatePayload(byte[]? data, byte[] request, string where = "ECU response")
        {
            int reqSid = request[0];
            if (data == null || data.Length == 0)
            {
                throw new UdsReject("The ECU returned an empty UDS response.", reqSid, 0);
            }
            if (data[0] == 127)
            {
                if (data.Length >= 3)
                {
                    throw new UdsReject("The ECU rejected service 0x" + data[1].ToString("X2") + " with NRC 0x" + data[2].ToString("X2") + ".", data[1], data[2]);
                }
                throw new UdsReject("The negative UDS response was truncated.", reqSid, 0);
            }
            int expected = (reqSid + 64) & 255;
            if (data[0] != expected)
            {
                throw new UdsReject("Unexpected UDS response service 0x" + data[0].ToString("X2") + "; expected 0x" + expected.ToString("X2") + ".", reqSid, 0);
            }
            int n = USidEcho.TryGetValue(reqSid, out int v) ? v : 0;
            if (n == 0)
            {
                return;
            }
            if (request.Length < 1 + n || data.Length < 1 + n)
            {
                throw new UdsReject("The positive UDS response is too short to verify its echoed identifier.", reqSid, 0);
            }
            for (int i = 0; i < n; i++)
            {
                if (data[1 + i] != request[1 + i])
                {
                    throw new UdsReject("The positive UDS response echoes a different subfunction or identifier.", reqSid, 0);
                }
            }
        }

        public static byte[]? ExtractSeed(byte[]? data, int seedLevel)
        {
            if (data != null && data.Length >= 10 && data[0] == 103 && data[1] == seedLevel)
            {
                return data.AsSpan(2, 8).ToArray();
            }
            return null;
        }

        public static string DescribeResponse(Response response, HFrame t)
        {
            HFrameRaw? frame = response.Frame;
            if (frame == null)
            {
                return "the final HSFZ response was missing";
            }
            if (frame.Type != 1)
            {
                return "the final HSFZ frame used type 0x" + frame.Type.ToString("X4") + " from 0x" + frame.Src.ToString("X2") + " to 0x" + frame.Dst.ToString("X2");
            }
            bool routeOk = t.Dst != Hsfz.Gateway ? frame.Src == t.Dst : frame.Src != 0 && frame.Src != t.Src && frame.Src != t.Dst;
            if (!(routeOk && frame.Dst == t.Src))
            {
                return "the final diagnostic response used endpoint 0x" + frame.Src.ToString("X2") + " to 0x" + frame.Dst.ToString("X2") + " instead of the requested route";
            }
            byte[] data = response.Payload != null ? response.Payload.Data : Array.Empty<byte>();
            if (data.Length == 0)
            {
                return "the final diagnostic response had an empty UDS payload";
            }
            if (data[0] == 127)
            {
                if (data.Length >= 3)
                {
                    return "the final UDS response was 7F " + data[1].ToString("X2") + " " + data[2].ToString("X2") + " (service 0x" + data[1].ToString("X2") + ", NRC 0x" + data[2].ToString("X2") + ")";
                }
                return "the final negative UDS response was truncated to " + data.Length + " byte(s)";
            }
            return "the final UDS response was unexpected or short (SID 0x" + data[0].ToString("X2") + ", " + data.Length + " byte(s))";
        }

        private static bool IsDfTailRoutine(FlashData data, int i)
        {
            int n = data.Frames.Count;
            if (!data.Validated || (i != n - 3 && i != n - 2))
            {
                return false;
            }
            PFrame f = data.Frames[i];
            if (f.Sid != 49 || f.Sub != 1 || f.H.Dst != Hsfz.Gateway)
            {
                return false;
            }
            byte[] expected = i == n - 3 ? new byte[] { 49, 1, 15, 12, 0 } : new byte[] { 49, 1, 16, 15 };
            if (!f.Payload.SequenceEqual(expected))
            {
                return false;
            }
            return IsFinalReset(data, n - 1);
        }

        private static bool IsFinalReset(FlashData data, int i)
        {
            int n = data.Frames.Count;
            if (!data.Validated || i != n - 1)
            {
                return false;
            }
            PFrame prev = data.Frames[n - 2];
            PFrame last = data.Frames[i];
            return prev.H.Src == Hsfz.Tester && prev.H.Dst == Hsfz.Gateway && prev.Payload.SequenceEqual(new byte[] { 49, 1, 16, 15 })
                && last.H.Src == Hsfz.Tester && last.H.Dst == Hsfz.Mgu && last.Payload.SequenceEqual(new byte[] { 17, 1 });
        }

        private static bool ReadinessProbeSilent(FlashData data, int i)
        {
            List<PFrame> frames = data.Frames;
            if (frames.Count == 0 || i < 0 || i + 1 >= frames.Count)
            {
                return false;
            }
            HFrame t2 = frames[i].H;
            HFrame t3 = frames[i + 1].H;
            if (!Is22F186(t2.Payload) || !SameEndpoints(t2, t3) || t2.Payload.Length != t3.Payload.Length)
            {
                return false;
            }
            if (!t2.Payload.SequenceEqual(t3.Payload))
            {
                return false;
            }
            int j = i;
            while (j > 0 && SameEndpoints(frames[j - 1].H, t2) && Is22F186(frames[j - 1].Payload))
            {
                j--;
            }
            if (j == 0)
            {
                return false;
            }
            PFrame prev = frames[j - 1];
            if (prev.IsEcuReset && prev.H.Src == t2.Src)
            {
                return prev.H.Dst == t2.Dst;
            }
            return false;
        }

        private static bool PrepRoutineSilent(FlashData data, int i)
        {
            List<PFrame> frames = data.Frames;
            if (!data.Validated)
            {
                return false;
            }
            int n = frames.Count;
            int num = data.Variant == "A" ? 0 : -1;
            bool flag = data.Variant == "B" && i == 46;
            if (i != 40 + num && !flag)
            {
                return false;
            }
            int num2 = flag ? 46 : 40 + num;
            if (num2 + 2 >= n)
            {
                return false;
            }
            HFrame t2 = frames[num2].H;
            HFrame t3 = frames[num2 + 1].H;
            HFrame t4 = frames[num2 + 2].H;
            bool trio = t2.Src == Hsfz.Tester && t2.Dst == Hsfz.Mgu && t2.Payload.SequenceEqual(new byte[] { 49, 3, 160, 253 })
                && t3.Src == Hsfz.Tester && t3.Dst == Hsfz.Mgu && t3.Payload.SequenceEqual(new byte[] { 34, 128, 0 })
                && t4.Src == Hsfz.Tester && t4.Dst == Hsfz.Mgu && t4.Payload.SequenceEqual(new byte[] { 49, 1, 166, 113 });
            if (!trio || flag)
            {
                return trio;
            }
            if (38 + num + 1 >= n)
            {
                return false;
            }
            HFrame t5 = frames[38 + num].H;
            HFrame t6 = frames[39 + num].H;
            if (t5.Src == Hsfz.Tester && t5.Dst == Hsfz.Mgu && t5.Payload.SequenceEqual(new byte[] { 17, 1 }) && t6.Src == Hsfz.Tester && t6.Dst == Hsfz.Gateway)
            {
                return t6.Payload.SequenceEqual(new byte[] { 62, 128 });
            }
            return false;
        }

        private static bool Rule7f3422(FlashData data, int i, bool prevPositive, byte[]? payload)
        {
            List<PFrame> frames = data.Frames;
            if (!prevPositive || !data.Validated || i != 30 || !X7f(payload, 52, 34))
            {
                return false;
            }
            int n = frames.Count;
            if (i - 1 < 0 || i + 1 >= n)
            {
                return false;
            }
            int b2 = data.Variant == "A" ? 55 : 52;
            HFrame t2 = frames[i - 1].H;
            HFrame t3 = frames[i].H;
            HFrame t4 = frames[i + 1].H;
            if (!(t3.Src == Hsfz.Tester && t3.Dst == Hsfz.Mgu && SameEndpoints(t2, t3) && SameEndpoints(t3, t4) && MatchesRdF08000(t2.Payload) && MatchesRdF0A00xx(t3.Payload, b2)))
            {
                return false;
            }
            if (t4.Payload.Length == 1402 && t4.Payload[0] == 54)
            {
                return t4.Payload[1] == 1;
            }
            return false;
        }

        private static string? ExpectedCompat(FlashData data, int i, byte[]? payload, bool flag5)
        {
            if (flag5)
            {
                return "Expected compatibility response: the exact protected nested RequestDownload returned 7F 34 22. The protected sequence advances without resending this frame.";
            }
            List<PFrame> frames = data.Frames;
            if (!data.Validated || i < 0 || i >= frames.Count)
            {
                return null;
            }
            PFrame f = frames[i];
            bool flag = data.Variant == "A";
            int num = flag ? 0 : -1;
            bool flag3 = false;
            if (flag && i == 33)
            {
                flag3 = f.Payload.SequenceEqual(new byte[] { 55 }) && X7f(payload, 55, 114);
            }
            else if (i == 34 + num)
            {
                flag3 = f.Payload.SequenceEqual(new byte[] { 49, 1, 2, 2, 18, 64, 0, 4, 16, 0, 0, 0 }) && X7f(payload, 49, 34);
            }
            else if (i == 35 + num)
            {
                flag3 = f.Payload.SequenceEqual(new byte[] { 49, 1, 255, 1 }) && X7f(payload, 49, 34);
            }
            else if (i == 0 || i == 40 + num || (data.Variant == "B" && i == 46))
            {
                flag3 = f.Payload.SequenceEqual(new byte[] { 49, 3, 160, 253 }) && X7f(payload, 49, 49);
            }
            else if (i == 1 || i == 41 + num || (data.Variant == "B" && i == 47))
            {
                flag3 = f.Payload.SequenceEqual(new byte[] { 34, 128, 0 }) && X7f(payload, 34, 49);
            }
            else if (i == 2 || i == 42 + num || (data.Variant == "B" && i == 48))
            {
                flag3 = f.Payload.SequenceEqual(new byte[] { 49, 1, 166, 113 }) && X7f(payload, 49, 49);
            }
            if (!flag3)
            {
                return null;
            }
            string desc;
            if (payload != null && payload.Length >= 3 && payload[0] == 127 && payload.Length == 3)
            {
                desc = "the final UDS response was 7F " + payload[1].ToString("X2") + " " + payload[2].ToString("X2") + " (service 0x" + payload[1].ToString("X2") + ", NRC 0x" + payload[2].ToString("X2") + ")";
            }
            else
            {
                desc = "the protected response matched this compatibility rule";
            }
            return "Expected compatibility response: " + desc + ". The protected sequence advances without resending this frame.";
        }

        private static double Now()
        {
            return System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        }

        private static string Secs(int ms)
        {
            return Math.Round(ms / 1000.0, MidpointRounding.ToEven).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Executes the pinned flash sequence. stopAfter (0-based frame index) runs only frames[0..stopAfter] and then
        /// stops: used to replay just the proven programming-session preamble (enter-prog) without SecurityAccess,
        /// RequestDownload, TransferData or the VIN write, which all come later. The operands are only required when a
        /// SecurityAccess seed frame falls within the executed range (upstream b1fca08).
        /// </summary>
        public FlashResult Run(FlashData data, FlashProgress? progress = null, int? stopAfter = null)
        {
            progress ??= (a, b, c, d, e, f) => { };
            List<PFrame> frames = data.Frames;
            int count = frames.Count;
            if (stopAfter != null)
            {
                count = Math.Max(0, Math.Min(count, stopAfter.Value + 1));
            }
            bool needsOperands = frames.Take(count).Any(f => f.Sid == 39 && IsSeedLevel(f.Sub));
            if (needsOperands && _operands == null)
            {
                throw new FlashError("Flash is locked because no supported M7F1 security operands were provided.");
            }
            SecurityOperands? operands = _operands;
            if (_gate != null && !_gate())
            {
                throw new FlashError("Flash is locked because the current connection has no freshly decoded supported BTLD 00003F36 SVK.");
            }
            int num = 0;
            int keys = 0;
            int pendings = 0;
            int resetSilences = 0;
            int rule3422 = 0;
            int expectedCompat = 0;
            int warnings = 0;
            int legacyAdvances = 0;
            int consecutive3624 = 0;
            bool lastPositive = false;
            int expectedKeys = frames.Take(count).Count(f => f.Sid == 39 && IsSeedLevel(f.Sub));
            for (int i = 0; i < count; i++)
            {
                PFrame p = frames[i];
                HFrame t = p.H;
                bool prevPositive = lastPositive;
                lastPositive = false;
                int human = i + 1;
                int part = data.PartAt(i);
                int percent = count > 0 ? (int)(100.0 * i / count) : 0;
                progress(human, count, percent, part, p.Kind, "TX 0x" + t.Src.ToString("X2") + " → 0x" + t.Dst.ToString("X2") + " • " + t.Payload.Length + " bytes");
                if (p.IsSuppressedTesterPresent)
                {
                    _client.SendSuppressed(t.Dst, t.Payload);
                    num++;
                    Thread.Sleep(TesterPresentMs);
                    progress(human, count, percent, part, p.Kind, "Sent with suppressed positive response; the required pause completed.");
                    continue;
                }
                Response SendOnce()
                {
                    if (IsDfTailRoutine(data, i))
                    {
                        return _client.AwaitRoutine(t.Payload);
                    }
                    if (!IsFinalReset(data, i))
                    {
                        return _client.AwaitOne(t.Dst, t.Payload, ResponseTimeout);
                    }
                    return _client.AwaitReset(t.Dst, t.Payload, ResponseTimeout);
                }
                Response v2 = SendOnce();
                if (IsUnreachable(v2))
                {
                    double deadline = Now() + ReachableWaitMs / 1000.0;
                    int tries = 0;
                    while (IsUnreachable(v2) && Now() < deadline)
                    {
                        tries++;
                        progress(human, count, percent, part, p.Kind, "The MGU is not back on the bus yet (gateway HSFZ type 0x" + v2.Type.ToString("X2")
                            + "); waiting " + Secs(ReachablePollMs) + " s and resending (attempt " + tries + ")...");
                        Thread.Sleep(ReachablePollMs);
                        v2 = SendOnce();
                    }
                    if (IsUnreachable(v2))
                    {
                        progress(human, count, percent, part, p.Kind, "The MGU did not come back on the bus within " + Secs(ReachableWaitMs)
                            + " s after the reset; the unit may need a longer wait or a power cycle.");
                    }
                    else
                    {
                        progress(human, count, percent, part, p.Kind, "The MGU is back on the bus after " + tries + " resend(s); continuing.");
                    }
                }
                else if (IsSessionNotReady(p, v2))
                {
                    double deadline = Now() + ReachableWaitMs / 1000.0;
                    int tries = 0;
                    while (IsSessionNotReady(p, v2) && Now() < deadline)
                    {
                        tries++;
                        string detail = v2.Timeout ? "no response" : "7F " + p.Sid.ToString("X2") + " " + v2.Payload!.Nrc.ToString("X2");
                        progress(human, count, percent, part, p.Kind, "The HU has not re-entered the diagnostic session yet (" + detail + "); waiting "
                            + Secs(ReachablePollMs) + " s and resending (attempt " + tries + ")...");
                        Thread.Sleep(ReachablePollMs);
                        v2 = SendOnce();
                    }
                    if (IsSessionNotReady(p, v2))
                    {
                        if (p.IsProgrammingSession)
                        {
                            string detail = v2.Timeout ? "no response" : "7F " + p.Sid.ToString("X2") + " " + v2.Payload!.Nrc.ToString("X2");
                            throw new FlashError("Flash frame " + human + "/" + count + ": the head unit refused to enter programming mode ("
                                + detail + ") and did not recover within " + Secs(ReachableWaitMs) + " s. This is a vehicle-side programming precondition, "
                                + "not a tool fault - most often low battery voltage (connect a charger or run the engine) or a precondition that also "
                                + "blocks E-Sys/ISTA at the same step. The flash was stopped here, before SecurityAccess, instead of continuing to a "
                                + "guaranteed 7F 27 7F failure. To see which precondition is missing, run CheckProgrammingPreConditions (31 01 02 03) on HU_MGU in E-Sys. If the car reports transport mode afterwards (fault 026300), clear it with ISTA.");
                        }
                        progress(human, count, percent, part, p.Kind, "The HU did not re-enter the diagnostic session within " + Secs(ReachableWaitMs)
                            + " s; it may need a longer wait or a power cycle.");
                    }
                    else
                    {
                        progress(human, count, percent, part, p.Kind, "The HU re-entered the diagnostic session after " + tries + " resend(s); continuing.");
                    }
                }
                num++;
                pendings += v2.Pending;
                bool isSeed = p.Sid == 39 && IsSeedLevel(p.Sub);
                if (v2.Timeout)
                {
                    if (isSeed)
                    {
                        throw new FlashError("Flash frame " + human + "/" + count + ": SecurityAccess seed response timed out; the sequence was stopped before the next vehicle frame.");
                    }
                    if (p.IsEcuReset)
                    {
                        resetSilences++;
                        warnings++;
                        legacyAdvances++;
                        progress(human, count, percent, part, p.Kind, "The hard-reset response was not observed. The required reset pause will be applied.");
                        Thread.Sleep(HardResetMs);
                    }
                    else if (ReadinessProbeSilent(data, i))
                    {
                        expectedCompat++;
                        progress(human, count, percent, part, p.Kind, "Expected compatibility response: the read-only post-reset readiness probe was silent. The next protected frame is the same probe, so readiness will be checked once more.");
                    }
                    else if (PrepRoutineSilent(data, i))
                    {
                        expectedCompat++;
                        progress(human, count, percent, part, p.Kind, "Expected compatibility response: the exact repeated post-reset preparation routine was silent. The protected sequence advances without resending this frame.");
                    }
                    else
                    {
                        warnings++;
                        legacyAdvances++;
                        progress(human, count, percent, part, p.Kind, "Legacy parity warning: the ECU response timed out after " + v2.Pending + " pending response(s). The pinned worker advances to "
                            + (i + 1 < count ? "the next protected frame" : "the end of the protected sequence") + " without resending this frame.");
                        if (p.IsEcuReset)
                        {
                            Thread.Sleep(HardResetMs);
                        }
                    }
                    continue;
                }
                if (isSeed)
                {
                    consecutive3624 = 0;
                    ValidateRoute(v2, t, "SecurityAccess seed response");
                    ValidatePayload(v2.Payload!.Data, t.Payload, "SecurityAccess seed response");
                    byte[]? seed = ExtractSeed(v2.Payload.Data, p.Sub);
                    if (seed == null)
                    {
                        throw new FlashError("Flash frame " + human + "/" + count + ": the ECU returned a short or unexpected SecurityAccess seed; the sequence was stopped before the next vehicle frame.");
                    }
                    int keyLevel = (p.Sub & 254) + 2;
                    byte[] keyPayload = operands!.ComputeKeyPayload(seed, keyLevel);
                    progress(human, count, percent, part, p.Kind, "Seed accepted; sending the locally calculated key.");
                    Response v3 = _client.AwaitOne(t.Dst, keyPayload, ResponseTimeout);
                    pendings += v3.Pending;
                    if (v3.Timeout)
                    {
                        throw new FlashError("Flash frame " + human + "/" + count + ": SecurityAccess key response timed out; the sequence was stopped before the next vehicle frame.");
                    }
                    ValidateRoute(v3, t, "SecurityAccess key response");
                    ValidatePayload(v3.Payload!.Data, keyPayload, "SecurityAccess key response");
                    keys++;
                    progress(human, count, percent, part, p.Kind, v2.Pending == 0 ? "Positive response received." : "Positive response received after " + v2.Pending + " pending response(s).");
                    lastPositive = true;
                    continue;
                }
                Exception? ex = null;
                try
                {
                    ValidateRoute(v2, t);
                    ValidatePayload(v2.Payload?.Data, t.Payload);
                }
                catch (HsfzError e)
                {
                    ex = e;
                }
                byte[]? pdata = v2.Payload?.Data;
                if (ex != null)
                {
                    bool flag4 = X7f(pdata, 54, 36);
                    if (flag4)
                    {
                        consecutive3624++;
                    }
                    else if (XNegative(pdata))
                    {
                        consecutive3624 = 0;
                    }
                    else if (XPositive(pdata, p.Sid))
                    {
                        consecutive3624 = 0;
                    }
                    bool flag5 = rule3422 == 0 && Rule7f3422(data, i, prevPositive, pdata);
                    if (flag5)
                    {
                        rule3422++;
                    }
                    string? compat = ExpectedCompat(data, i, pdata, flag5);
                    if (compat != null)
                    {
                        expectedCompat++;
                        progress(human, count, percent, part, p.Kind, compat);
                        if (p.IsEcuReset)
                        {
                            Thread.Sleep(HardResetMs);
                        }
                        continue;
                    }
                    warnings++;
                    legacyAdvances++;
                    string text2 = DescribeResponse(v2, t);
                    string text3 = "Legacy parity warning: " + text2 + ". The pinned worker advances to " + (i + 1 < count ? "the next protected frame" : "the end of the protected sequence") + " without resending this frame.";
                    if (flag4)
                    {
                        text3 += " Consecutive service 0x36 / NRC 0x24 count: " + consecutive3624 + "/10.";
                    }
                    progress(human, count, percent, part, p.Kind, text3);
                    if (consecutive3624 >= StopLimit3624)
                    {
                        throw new UdsReject("Flash frame " + human + "/" + count + ": the pinned worker stop limit was reached after 10 consecutive service 0x36 / NRC 0x24 responses. The next protected frame was not sent.", 54, 36);
                    }
                    if (p.IsEcuReset)
                    {
                        Thread.Sleep(HardResetMs);
                    }
                }
                else
                {
                    consecutive3624 = 0;
                    progress(human, count, percent, part, p.Kind, v2.Pending == 0 ? "Positive response received." : "Positive response received after " + v2.Pending + " pending response(s).");
                    lastPositive = true;
                    if (p.IsEcuReset)
                    {
                        Thread.Sleep(HardResetMs);
                    }
                }
            }
            if (num != count || keys != expectedKeys)
            {
                throw new FlashError("The flash sequence did not complete every required frame and SecurityAccess exchange (" + num + "/" + count + " frames, " + keys + "/" + expectedKeys + " keys).");
            }
            return new FlashResult
            {
                Variant = data.Variant,
                Vin = data.Vin,
                Frames = num,
                Keys = keys,
                Pendings = pendings,
                ResetSilences = resetSilences,
                Rule3422 = rule3422,
                ExpectedCompat = expectedCompat,
                Warnings = warnings,
                LegacyAdvances = legacyAdvances,
            };
        }
    }
}
