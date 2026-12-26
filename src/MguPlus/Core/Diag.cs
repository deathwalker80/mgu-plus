using System;
using System.Collections.Generic;
using System.Linq;

namespace MguPlus.Core
{
    public sealed class DiagError : HsfzError
    {
        public DiagError(string message) : base(message)
        {
        }
    }

    /// <summary>One SVK record: process class, id, version a.b.c (mgu7/diag.py SvkRecord).</summary>
    public sealed class SvkRecord
    {
        public static readonly Dictionary<byte, string> Types = new Dictionary<byte, string>
        {
            [1] = "HWEL",
            [5] = "CAFD",
            [6] = "BTLD",
            [8] = "SWFL",
            [13] = "SWFK",
        };

        public byte Type { get; }
        public string Name { get; }
        public uint Version { get; }
        public byte A { get; }
        public byte B { get; }
        public byte C { get; }

        public SvkRecord(byte type, uint version, byte a, byte b, byte c)
        {
            Type = type;
            Name = Types.TryGetValue(type, out string? n) ? n : "?" + type;
            Version = version;
            A = a;
            B = b;
            C = c;
        }

        public string VersionHex
        {
            get { return Version.ToString("X8"); }
        }

        public string TripText
        {
            get { return A.ToString("000") + "." + B.ToString("000") + "." + C.ToString("000"); }
        }

        public override string ToString()
        {
            return Name + " " + VersionHex + "_" + TripText;
        }
    }

    /// <summary>SVK of the head unit (mgu7/diag.py Svk).</summary>
    public sealed class Svk
    {
        public List<SvkRecord> Records { get; }

        public Svk(List<SvkRecord> records)
        {
            Records = records;
        }

        public List<SvkRecord> AllNamed(string name)
        {
            return Records.Where(r => r.Name == name).ToList();
        }

        /// <summary>The record with this name when there is exactly one (and with this id, when given), else null.</summary>
        public SvkRecord? Find(string name, string? versionHex = null)
        {
            List<SvkRecord> recs = AllNamed(name);
            if (recs.Count != 1)
            {
                return null;
            }
            if (versionHex != null && recs[0].VersionHex != versionHex)
            {
                return null;
            }
            return recs[0];
        }

        public bool IsSupportedMgu
        {
            get { return Find("BTLD", Diag.BtldMgu) != null; }
        }

        public bool IsNbt
        {
            get { return Diag.BtcNbt.Any(v => Find("BTLD", v) != null); }
        }

        public string Summary()
        {
            return string.Join(", ", Records.Select(r => r.ToString()));
        }

        public List<string> Strings()
        {
            return Records.Select(r => r.ToString()).ToList();
        }
    }

    /// <summary>Result of detect_variant.</summary>
    public sealed class Variant
    {
        public string? Code { get; set; }
        public string? Family { get; set; }
        public string Confidence { get; set; } = "unknown";
        public string? Software { get; set; }
        public string It { get; set; } = "";
        public string En { get; set; } = "";
    }

    /// <summary>Read-only diagnostics of the MGU (mgu7/diag.py), ported 1:1.</summary>
    public static class Diag
    {
        public static readonly byte[] RequestSvk = { 0x22, 0xF1, 0x01 };
        public static readonly byte[] RequestIp = { 0x22, 0x17, 0x2A };
        public static readonly byte[] RequestDtc = { 0x19, 0x02, 0x0C };
        public static readonly byte[] RoutineDebugStop = { 0x31, 0x02, 0xA0, 0xFD };
        public static readonly byte[] RoutineDebugResults = { 0x31, 0x03, 0xA0, 0xFD };
        public const string BtldMgu = "00003F36";
        public static readonly string[] BtcNbt = { "00001275", "00001FFD" };
        public const string DtcDebugSshActive = "B7F8E5";
        public const string Id7Btld = "00003F36";
        public const string Mgu18HwelPrefix = "00005F3";
        /// <summary>Other iDrive 7 MGU hardware seen on real cars with BTLD 00003F36 and the 030 software train: 0000786A (G30 LCI,
        /// idrive7-8-ssh-root #70 and #71), 0000786C (G05 X5 45e, #86), 0000786E (G08 X3 2023, #105), 0000786B (G01 X3) and 00009537 (F98 2024, both #14). Recognised as ID7 only together with software 030.</summary>
        public static readonly string[] Id7Hwel030 = { "0000786A", "0000786B", "0000786C", "0000786E", "00009537" };

        public const byte Dme = 0x12;
        public static readonly byte[] RequestBatteryObd = { 0x01, 0x42 };
        public const double BatteryChargerV = 13.2;
        public const double BatteryFlashMinV = 13.0;
        public const double BatteryLowV = 12.4;
        public const double BatteryVeryLowV = 12.0;

        /// <summary>Bootloaders seen refusing the debug mode (A0 FD = 01) after a complete flash, so with the coding already erased:
        /// idrive7-8-ssh-root #97, #105, #79 and #62. Not a rule: on some units with 030.016.006 port 22 opened.</summary>
        public static readonly string[] A0FdRefusedBtld = { "014.009.005", "030.016.006", "036.010.043" };

        /// <summary>The same bootloader accepted on this hardware (A0 FD = 00 after a plain flash): #14 (two cars) and #6.</summary>
        public static readonly (string Hwel, string Btld)[] A0FdAccepted = { ("0000786B", "030.016.006"), ("00005F31", "030.016.006") };

        /// <summary>
        /// True for a bootloader version of the MGU ("030.016.006") already seen refusing the debug mode, unless this hardware
        /// (text with its HWEL) was seen accepting it.
        /// </summary>
        public static bool RefusedBootloader(string? software, string? hardware = null)
        {
            if (software == null || !A0FdRefusedBtld.Contains(software))
            {
                return false;
            }
            return !A0FdAccepted.Any(a => (hardware ?? "").Contains(a.Hwel) && a.Btld == software);
        }

        public static Variant DetectVariant(Svk svk)
        {
            SvkRecord? btld = null;
            SvkRecord? hwel = null;
            foreach (SvkRecord r in svk.Records)
            {
                if (r.Name == "BTLD" && btld == null)
                {
                    btld = r;
                }
                if (r.Name == "HWEL" && hwel == null)
                {
                    hwel = r;
                }
            }
            int? major = btld != null ? btld.A : (int?)null;
            if (major == null)
            {
                List<SvkRecord> swfl = svk.Records.Where(r => r.Name == "SWFL").ToList();
                if (swfl.Count > 0)
                {
                    major = swfl.Max(r => (int)r.A);
                }
            }
            string? sw = btld?.TripText;
            string hwelHex = hwel != null ? hwel.VersionHex : "";
            bool isKnownMgu = svk.Records.Any(r => r.Name == "BTLD" && r.VersionHex == Id7Btld);
            if (isKnownMgu && hwelHex.StartsWith(Mgu18HwelPrefix, StringComparison.Ordinal))
            {
                return new Variant
                {
                    Code = "id7",
                    Family = "id7",
                    Confidence = "sure",
                    Software = sw,
                    It = "MGU iDrive 7 (MGU18, hardware " + hwelHex + ", software " + (sw ?? "?") + "): variante impostata in automatico.",
                    En = "MGU iDrive 7 (MGU18, hardware " + hwelHex + ", software " + (sw ?? "?") + "): variant set automatically.",
                };
            }
            if (isKnownMgu && Id7Hwel030.Contains(hwelHex) && major == 30)
            {
                return new Variant
                {
                    Code = "id7",
                    Family = "id7",
                    Confidence = "sure",
                    Software = sw,
                    It = "MGU iDrive 7 (hardware " + hwelHex + ", software " + (sw ?? "?") + "): variante impostata in automatico.",
                    En = "MGU iDrive 7 (hardware " + hwelHex + ", software " + (sw ?? "?") + "): variant set automatically.",
                };
            }
            if (major == 36)
            {
                return new Variant
                {
                    Family = "id8",
                    Confidence = "partial",
                    Software = sw,
                    It = "MGU iDrive 8 (software " + (sw ?? "?") + "): conferma tu se è BDC3 o BCP prima del flash.",
                    En = "MGU iDrive 8 (software " + (sw ?? "?") + "): confirm whether it is BDC3 or BCP before flashing.",
                };
            }
            if (isKnownMgu)
            {
                string hw = hwelHex.Length > 0 ? hwelHex : "?";
                return new Variant
                {
                    Family = "mgu",
                    Confidence = "partial",
                    Software = sw,
                    It = "MGU riconosciuta (hardware " + hw + ", software " + (sw ?? "?") + "): conferma tu il tipo prima del flash.",
                    En = "MGU recognised (hardware " + hw + ", software " + (sw ?? "?") + "): confirm the type before flashing.",
                };
            }
            return new Variant
            {
                Confidence = "unknown",
                Software = sw,
                It = "Variante non riconosciuta dai dati: scegli tu il tipo di MGU.",
                En = "Variant not recognised from the data: choose the MGU type yourself.",
            };
        }

        public static Svk ParseSvk(byte[] payload)
        {
            if (payload == null || payload.Length == 0)
            {
                throw new DiagError("The SVK response is missing.");
            }
            int idx = IndexOf(payload, new byte[] { 0x62, 0xF1, 0x01 });
            if (idx < 0)
            {
                throw new DiagError("The SVK response does not contain 62 F1 01.");
            }
            byte[] body = payload.AsSpan(idx + 3).ToArray();
            bool strictOk = idx == 0 && body.Length % 8 == 0;
            int start = -1;
            if (strictOk)
            {
                start = 0;
            }
            else
            {
                for (int i = 0; i < body.Length - 16 + 1; i++)
                {
                    if (RecordAt(body, i) && RecordAt(body, i + 8))
                    {
                        start = i;
                        break;
                    }
                }
            }
            if (start < 0)
            {
                throw new DiagError("The SVK response contains no known record pairs.");
            }
            var records = new List<SvkRecord>();
            int p = start;
            while (p + 7 < body.Length)
            {
                if (SvkRecord.Types.ContainsKey(body[p]))
                {
                    uint version = ((uint)body[p + 1] << 24) | ((uint)body[p + 2] << 16) | ((uint)body[p + 3] << 8) | body[p + 4];
                    records.Add(new SvkRecord(body[p], version, body[p + 5], body[p + 6], body[p + 7]));
                }
                p += 8;
            }
            if (records.Count == 0)
            {
                throw new DiagError("The SVK response contains no known records.");
            }
            return new Svk(records);
        }

        private static bool RecordAt(byte[] body, int i)
        {
            return i + 7 < body.Length && SvkRecord.Types.ContainsKey(body[i]) && body[i + 1] == 0 && body[i + 2] == 0;
        }

        public static int IndexOf(byte[] data, byte[] pattern)
        {
            for (int i = 0; i + pattern.Length <= data.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    if (data[i + j] != pattern[j])
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok)
                {
                    return i;
                }
            }
            return -1;
        }

        public static Svk ReadSvk(EnetClient client, byte dst = Hsfz.Mgu)
        {
            List<HFrameRaw> raw = client.Request(dst, RequestSvk, Hsfz.PSvk, true);
            Uds? x = Hsfz.MatchResponse(raw, dst);
            if (x == null)
            {
                throw new DiagError("The MGU returned no complete identification response.");
            }
            x.Require(RequestSvk[0]);
            return ParseSvk(x.Data);
        }

        public static string[] ParseMguIp(byte[] payload)
        {
            if (payload == null || payload.Length == 0)
            {
                throw new DiagError("The MGU IP response is missing.");
            }
            int idx = IndexOf(payload, new byte[] { 0x62, 0x17, 0x2A, 0x00 });
            if (idx < 0)
            {
                throw new DiagError("The MGU IP response does not contain 62 17 2A 00.");
            }
            byte[] body = payload.AsSpan(idx + 4).ToArray();
            if (body.Length < 12)
            {
                throw new DiagError("The MGU IP response did not contain four IPv4 addresses.");
            }
            var texts = new string[3];
            for (int i = 0; i < 3; i++)
            {
                int o = i * 4;
                texts[i] = body[o] + "." + body[o + 1] + "." + body[o + 2] + "." + body[o + 3];
            }
            return texts;
        }

        public static string[] ReadMguIp(EnetClient client, byte dst = Hsfz.Mgu)
        {
            List<HFrameRaw> raw = client.Request(dst, RequestIp, Hsfz.PReadIp, true);
            Uds? x = Hsfz.MatchResponse(raw, dst);
            if (x == null)
            {
                throw new DiagError("The MGU returned no IP-configuration response.");
            }
            x.Require(RequestIp[0]);
            return ParseMguIp(x.Data);
        }

        /// <summary>12 V battery from the engine ECU, OBD service 01 PID 42 ((256*A+B)/1000 V). Read only. Null: no answer.</summary>
        public static double? ReadBattery(EnetClient client, byte dst = Dme)
        {
            List<HFrameRaw> raw;
            try
            {
                raw = client.Request(dst, RequestBatteryObd, Hsfz.PReadIp, true);
            }
            catch (Exception e) when (e is HsfzError || e is System.Net.Sockets.SocketException || e is System.IO.IOException)
            {
                return null;
            }
            Uds? x = Hsfz.MatchResponse(raw, dst);
            if (x == null)
            {
                return null;
            }
            byte[] d = x.Data;
            if (d.Length < 4 || d[0] != 0x41 || d[1] != 0x42)
            {
                return null;
            }
            return ((d[2] << 8) + d[3]) / 1000.0;
        }

        /// <summary>"charger", "ok", "low", "verylow" or "unknown".</summary>
        public static string BatteryLevel(double? volts)
        {
            if (volts == null)
            {
                return "unknown";
            }
            if (volts >= BatteryChargerV)
            {
                return "charger";
            }
            if (volts >= BatteryLowV)
            {
                return "ok";
            }
            if (volts >= BatteryVeryLowV)
            {
                return "low";
            }
            return "verylow";
        }

        public static List<string> ReadDtcs(EnetClient client, byte dst = Hsfz.Mgu, Profile? profile = null)
        {
            List<HFrameRaw> raw = client.Request(dst, RequestDtc, profile ?? Hsfz.PIstep, true);
            Uds? x = Hsfz.MatchResponse(raw, dst);
            if (x == null)
            {
                throw new DiagError("The MGU returned no DTC response.");
            }
            x.Require(RequestDtc[0]);
            var codes = new List<string>();
            byte[] body = x.Data;
            for (int i = 0; i < body.Length - 2; i++)
            {
                string code = body[i].ToString("X2") + body[i + 1].ToString("X2") + body[i + 2].ToString("X2");
                if (!codes.Contains(code))
                {
                    codes.Add(code);
                }
            }
            return codes;
        }

        private static readonly (string code, string text)[] AudioFaults =
        {
            ("B7F87B", "WARNING: fault B7F87B on the head unit (audio configuration mismatch): the audio part of the coding does not match the car, so the sound can be flat. Restore the coding from the backup taken before the flash, or code HU_MGU with E-Sys."),
            ("B7F500", "WARNING: fault B7F500 on the head unit (microphone not calibrated): the sound stays flat until the calibration is done with ISTA; MGU Plus cannot do it."),
        };

        /// <summary>What the audio faults seen after a flash mean (idrive7-8-ssh-root #73 and #98), one line each.</summary>
        public static List<string> AudioNotes(List<string>? dtcs)
        {
            return AudioFaults.Where(f => dtcs != null && dtcs.Contains(f.code)).Select(f => f.text).ToList();
        }

        public sealed class DebugState
        {
            public bool? DtcDebug { get; set; }
            public List<string>? Dtcs { get; set; }
        }

        public static DebugState ReadDebugState(EnetClient client, byte dst = Hsfz.Mgu)
        {
            var state = new DebugState();
            try
            {
                state.Dtcs = ReadDtcs(client, dst);
                state.DtcDebug = state.Dtcs.Contains(DtcDebugSshActive);
            }
            catch (HsfzError)
            {
                // not reported
            }
            return state;
        }

        /// <summary>31 02 A0 FD: "missing" when nothing answered, "confirmed" on the routine's positive answer.</summary>
        public static string CloseSsh(EnetClient client, byte dst = Hsfz.Mgu)
        {
            List<HFrameRaw> raw = client.Request(dst, RoutineDebugStop, Hsfz.PAdvanced, true);
            Uds? x = Hsfz.MatchResponse(raw, dst);
            if (x == null || x.Data.Length == 0)
            {
                return "missing";
            }
            if (x.Negative)
            {
                throw new UdsReject("The ECU rejected service 0x" + x.Sid.ToString("X2") + " with NRC 0x" + x.Nrc.ToString("X2") + ".", x.Sid, x.Nrc);
            }
            if (x.Data[0] != 113)
            {
                throw new UdsReject("Unexpected UDS response service 0x" + x.Data[0].ToString("X2") + "; expected 0x71.", 49, 0);
            }
            if (x.Data.Length >= 4)
            {
                if (x.Data[1] != RoutineDebugStop[1] || x.Data[2] != RoutineDebugStop[2] || x.Data[3] != RoutineDebugStop[3])
                {
                    throw new UdsReject("The routine stop echoed a different identifier.", 49, 0);
                }
            }
            return "confirmed";
        }

        /// <summary>The exact tail the proven flash runs to leave programming mode (upstream b1fca08): no security unlock needed.</summary>
        public static readonly byte[] ProgModeOff = { 0x31, 0x01, 0x0F, 0x0C, 0x00 };
        public static readonly byte[] ProgFinish = { 0x31, 0x01, 0x10, 0x0F };
        public static readonly byte[] EcuReset = { 0x11, 0x01 };

        /// <summary>Sends one request best-effort and describes the reply. Never throws.</summary>
        private static string RoutineStatus(EnetClient client, byte dst, byte[] req)
        {
            try
            {
                Uds? x = Hsfz.MatchResponse(client.Request(dst, req, Hsfz.PAdvanced), dst);
                if (x == null)
                {
                    return "no response";
                }
                return x.Negative ? "7F " + x.Sid.ToString("X2") + " " + x.Nrc.ToString("X2") : "ok";
            }
            catch (Exception e) when (e is HsfzError || e is UdsReject)
            {
                return "link dropped";
            }
        }

        /// <summary>
        /// Leaves programming mode the way a completed flash does, so the unit reboots into the application instead of
        /// back to the blue programming screen: 31 01 0F 0C 00, 31 01 10 0F, then 11 01 (a plain reset alone leaves the
        /// programming-active state set). Every step is best-effort. Returns prog_mode_off, finish and reset.
        /// </summary>
        public static Dictionary<string, string> ExitProgramming(EnetClient client, byte dst = Hsfz.Mgu)
        {
            var status = new Dictionary<string, string>
            {
                ["prog_mode_off"] = RoutineStatus(client, dst, ProgModeOff),
                ["finish"] = RoutineStatus(client, dst, ProgFinish),
            };
            try
            {
                Uds? x = Hsfz.MatchResponse(client.Request(dst, EcuReset, Hsfz.PAdvanced), dst);
                if (x == null)
                {
                    status["reset"] = "sent (no reply - the unit is rebooting)";
                }
                else if (x.Negative)
                {
                    status["reset"] = "7F " + x.Sid.ToString("X2") + " " + x.Nrc.ToString("X2");
                }
                else
                {
                    status["reset"] = "ok (51 01)";
                }
            }
            catch (Exception e) when (e is HsfzError || e is UdsReject)
            {
                status["reset"] = "sent (link dropped on reset, expected)";
            }
            return status;
        }
    }
}
