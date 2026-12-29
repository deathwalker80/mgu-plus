using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace MguPlus.Core
{
    public sealed class CodingError : Exception
    {
        public CodingError(string message) : base(message)
        {
        }
    }

    public sealed class BackupInfo
    {
        public string Folder { get; set; } = "";
        public string? Vin { get; set; }
        public string Taken { get; set; } = "";
        public string? Cafd { get; set; }
        public int Blocks { get; set; }
        public bool Verified { get; set; }
    }

    /// <summary>A coding backup as written by Preflight.Backup.</summary>
    public sealed class CodingBackup
    {
        public string Folder { get; set; } = "";
        public string? Vin { get; set; }
        public string? Taken { get; set; }
        public string? Cafd { get; set; }
        public List<string> Svk { get; set; } = new List<string>();
        public List<KeyValuePair<string, string>> Coding { get; set; } = new List<KeyValuePair<string, string>>();
        public Dictionary<string, string> Identification { get; set; } = new Dictionary<string, string>();
        public bool Verified { get; set; }
    }

    public sealed class RestoreResult
    {
        public int Written { get; set; }
        public int Blocks { get; set; }
        public string CafdAfter { get; set; } = "";
        public bool DryRun { get; set; }
        public bool CafdSet { get; set; }
        public bool Verified { get; set; }
        public bool DtcCleared { get; set; }
    }

    /// <summary>
    /// Coding restore over ENET (mgu7/coding.py, ported 1:1). The sequence is the one the MGU accepts, the same in the
    /// reference app's coding_restore_engine (MGU Store Manager Installator 1.8.2) and in the HU_MGU capture published
    /// by Bimmhacks: 10 03, 10 41, 27 01/02 with the M7F1 key, 2E on every coding block 0x3000-0x303F read back at once,
    /// 31 01 0F 01 (finalize), 2E 37 FE (short VIN), 11 01; after the restart every block is read back and the MGU's
    /// faults are cleared (14 FF FF FF). Only this car's backup, no write without coding session and security access,
    /// stop at the first refusal or silence without repeating the write, always a reset at the end.
    /// </summary>
    public static class Coding
    {
        public const int First = 0x3000;
        public const int Last = 0x3FFF;
        public const int DataLast = 0x303F;
        public const int CpsDid = 0x37FE;
        public const string CafdEmpty = "FFFFFFFF";

        /// <summary>Backups in data\preflight, newest first; with a VIN only that car's.</summary>
        public static List<BackupInfo> FindBackups(string root, string? vin = null)
        {
            var found = new List<BackupInfo>();
            if (!Directory.Exists(root))
            {
                return found;
            }
            foreach (string folder in Directory.GetDirectories(root))
            {
                string path = Path.Combine(folder, "backup.json");
                JsonNode? data;
                try
                {
                    data = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Text.Json.JsonException)
                {
                    continue;
                }
                if (data is not JsonObject o)
                {
                    continue;
                }
                string bvin = Str(o, "vin") ?? "";
                if (!string.IsNullOrEmpty(vin) && !string.Equals(bvin, vin, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                found.Add(new BackupInfo
                {
                    Folder = folder,
                    Vin = Str(o, "vin"),
                    Taken = Str(o, "taken") ?? "",
                    Cafd = Str(o, "cafd"),
                    Blocks = (o["coding"] as JsonObject)?.Count ?? 0,
                    Verified = o["verified"] is JsonValue jv && jv.TryGetValue(out bool b) && b && !Ncd.NoCoding(Str(o, "cafd")),
                });
            }
            return found.OrderByDescending(b => b.Taken, StringComparer.Ordinal).ToList();
        }

        private static string? Str(JsonObject o, string name)
        {
            return o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        }

        /// <summary>Reads a backup and checks backup.json against the SHA256SUMS written with it.</summary>
        public static CodingBackup LoadBackup(string folder)
        {
            string path = Path.Combine(folder, "backup.json");
            byte[] raw = File.ReadAllBytes(path);
            string sums = Path.Combine(folder, "SHA256SUMS");
            if (File.Exists(sums))
            {
                var want = new Dictionary<string, string>();
                foreach (string line in File.ReadAllLines(sums, Encoding.UTF8))
                {
                    string[] parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2)
                    {
                        want[parts[1].Trim()] = parts[0];
                    }
                }
                if (want.TryGetValue("backup.json", out string? w) && w.Length > 0 && w != Hash.Sha256(raw))
                {
                    throw new CodingError("backup.json in " + folder + " non corrisponde al suo SHA256SUMS: backup alterato");
                }
            }
            if (JsonNode.Parse(Encoding.UTF8.GetString(raw)) is not JsonObject o)
            {
                throw new CodingError("backup.json in " + folder + " non leggibile");
            }
            var b = new CodingBackup
            {
                Folder = folder,
                Vin = Str(o, "vin"),
                Taken = Str(o, "taken"),
                Cafd = Str(o, "cafd"),
                Verified = o["verified"] is JsonValue jv && jv.TryGetValue(out bool vv) && vv,
            };
            if (o["svk"] is JsonArray svk)
            {
                b.Svk = svk.Select(n => n?.GetValue<string>() ?? "").ToList();
            }
            if (o["coding"] is JsonObject coding)
            {
                foreach (KeyValuePair<string, JsonNode?> kv in coding)
                {
                    b.Coding.Add(new KeyValuePair<string, string>(kv.Key, kv.Value?.GetValue<string>() ?? ""));
                }
            }
            if (o["identification"] is JsonObject ident)
            {
                foreach (KeyValuePair<string, JsonNode?> kv in ident)
                {
                    b.Identification[kv.Key] = kv.Value?.GetValue<string>() ?? "";
                }
            }
            return b;
        }

        /// <summary>The coding blocks to write, 0x3000-0x303F in order. 0x37FE (VIN pairing) is written apart, after the finalize.</summary>
        public static List<(int did, byte[] data)> Plan(CodingBackup backup)
        {
            var blocks = new List<(int did, byte[] data)>();
            foreach (KeyValuePair<string, string> kv in backup.Coding)
            {
                int did = int.Parse(kv.Key, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (did < First || did > Last)
                {
                    throw new CodingError("il backup contiene il DID 0x" + did.ToString("X4") + " fuori dall'area di codifica");
                }
                if (did == CpsDid || did > DataLast)
                {
                    continue;
                }
                byte[] data = Convert.FromHexString(kv.Value);
                if (data.Length == 0)
                {
                    throw new CodingError("il blocco 0x" + did.ToString("X4") + " del backup è vuoto");
                }
                blocks.Add((did, data));
            }
            blocks = blocks.OrderBy(b => b.did).ToList();
            if (blocks.Count == 0)
            {
                throw new CodingError("il backup non contiene blocchi di codifica (0x3000-0x303F)");
            }
            return blocks;
        }

        /// <summary>The content of 0x37FE: the one read in the backup when valid, else the VIN's last 7 characters in ASCII.</summary>
        public static byte[] ShortVin(CodingBackup backup, string? vin)
        {
            foreach (KeyValuePair<string, string> kv in backup.Coding)
            {
                if (string.Equals(kv.Key, CpsDid.ToString("X4"), StringComparison.OrdinalIgnoreCase) && kv.Value.Length > 0)
                {
                    byte[] data = Convert.FromHexString(kv.Value);
                    if (data.Any(b => b != 0x00 && b != 0xFF))
                    {
                        return data;
                    }
                }
            }
            string v = (vin ?? backup.Vin ?? "").Trim().ToUpperInvariant();
            if (v.Length != 17)
            {
                throw new CodingError("VIN completo necessario per l'abbinamento 0x37FE");
            }
            return Encoding.ASCII.GetBytes(v.Substring(10, 7));
        }

        public static List<string> SvkRecords(IEnumerable<string> svk, string name)
        {
            return svk.Where(s => s.Split(' ', 2)[0] == name).OrderBy(s => s, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Checks before writing (blocking: not verified, other VIN, other HWEL or serial = another unit, other BTLD =
        /// updated since the backup). Returns the non-blocking warnings (changed software modules).
        /// </summary>
        public static List<string> CheckBackup(CodingBackup backup, string? vin, Svk svkNow, byte[]? serialNow = null)
        {
            if (!backup.Verified)
            {
                throw new CodingError("il backup non è verificato (le due letture non coincidevano): non lo riscrivo");
            }
            if (Ncd.NoCoding(backup.Cafd))
            {
                throw new CodingError("il backup è stato fatto con la codifica già cancellata (" + backup.Cafd + "): non lo riscrivo. Serve quello fatto prima del flash");
            }
            if (string.IsNullOrEmpty(vin) || !string.Equals(backup.Vin ?? "", vin, StringComparison.OrdinalIgnoreCase))
            {
                throw new CodingError("il backup è del VIN " + (backup.Vin ?? "None") + ", l'auto collegata è " + (string.IsNullOrEmpty(vin) ? "?" : vin));
            }
            List<string> before = backup.Svk;
            List<string> now = svkNow.Strings();
            if (!SvkRecords(before, "HWEL").SequenceEqual(SvkRecords(now, "HWEL")))
            {
                throw new CodingError("hardware (HWEL) della MGU diverso da quello del backup: non è la stessa unità");
            }
            string serialThen = (backup.Identification.TryGetValue("F18C", out string? s) ? s : "").ToLowerInvariant();
            if (serialThen.Length > 0 && serialNow != null && serialNow.Length > 0 && serialThen != Hex.Lower(serialNow))
            {
                throw new CodingError("numero di serie della MGU diverso da quello del backup: non è la stessa unità");
            }
            if (!SvkRecords(before, "BTLD").SequenceEqual(SvkRecords(now, "BTLD")))
            {
                string nowB = string.Join(", ", SvkRecords(now, "BTLD"));
                string beforeB = string.Join(", ", SvkRecords(before, "BTLD"));
                throw new CodingError("la MGU riporta un bootloader diverso da quello del backup (adesso " + (nowB.Length > 0 ? nowB : "?") + ", nel backup "
                    + (beforeB.Length > 0 ? beforeB : "?") + "): non riscrivo una codifica presa su un'altra versione software. Se la MGU non è stata "
                    + "aggiornata, spegni e riaccendi il quadro e riprova; se è stata aggiornata, ricodificala da FA (VO) con E-Sys");
            }
            string cafdTextNow = now.FirstOrDefault(r => r.StartsWith("CAFD", StringComparison.Ordinal)) ?? "";
            var cafdThen = Ncd.ParseCafd(backup.Cafd);
            var cafdNow = Ncd.ParseCafd(cafdTextNow);
            if (cafdThen.HasValue && cafdNow.HasValue
                && (cafdThen.Value.id != cafdNow.Value.id || !cafdThen.Value.version.SequenceEqual(cafdNow.Value.version)))
            {
                throw new CodingError("la MGU ha già una CAFD diversa da quella del backup (adesso " + cafdTextNow + ", nel backup " + backup.Cafd
                    + "): i blocchi del backup appartengono a un'altra CAFD e non li riscrivo. Ricodifica HU_MGU da FA (VO) con E-Sys, "
                    + "poi rifai a mano le tue modifiche");
            }
            var changed = SvkRecords(now, "SWFL").Except(SvkRecords(before, "SWFL")).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var warnings = new List<string>();
            if (changed.Count == 1)
            {
                warnings.Add("un modulo software cambiato dal flash di debug (atteso): " + changed[0]);
            }
            else if (changed.Count > 0)
            {
                warnings.Add(changed.Count + " moduli software diversi dal backup: " + string.Join(", ", changed));
            }
            return warnings;
        }

        private static string CafdOf(Svk svk, string none)
        {
            return svk.Records.Select(r => r.ToString()).FirstOrDefault(r => r.StartsWith("CAFD", StringComparison.Ordinal)) ?? none;
        }

        /// <summary>The whole restore. CodingError for the checks before anything is sent to the MGU.</summary>
        public static RestoreResult Restore(EnetClient client, Svk svkNow, string? vin, CodingBackup backup, byte[] operandsBlob, Action<string> log,
            Func<EnetClient, Svk> readSvk, bool dryRun = false, byte[]? serialNow = null, Restorer? restorer = null)
        {
            Action<int> sleep = restorer?.Sleep ?? Thread.Sleep;
            List<string> before = backup.Svk;
            if (!dryRun && !SvkRecords(before, "BTLD").SequenceEqual(SvkRecords(svkNow.Strings(), "BTLD")))
            {
                log("Bootloader diverso dal backup (" + string.Join(", ", SvkRecords(svkNow.Strings(), "BTLD")) + "): rileggo le versioni fra 10 secondi");
                sleep(10000);
                Svk? again = null;
                try
                {
                    again = readSvk(client);
                }
                catch (Exception e)
                {
                    log("  rilettura non riuscita: " + e.Message);
                }
                if (again != null)
                {
                    svkNow = again;
                    log("  bootloader riletto: " + string.Join(", ", SvkRecords(svkNow.Strings(), "BTLD")));
                }
            }
            List<string> warnings = CheckBackup(backup, vin, svkNow, serialNow);
            List<(int did, byte[] data)> blocks = Plan(backup);
            byte[] stamp = ShortVin(backup, vin);
            foreach (string w in warnings)
            {
                log("ATTENZIONE: " + w);
            }
            log("Backup: " + backup.Folder + " (preso il " + backup.Taken + " UTC, CAFD " + backup.Cafd + ", " + blocks.Count + " blocchi)");
            string cafdNow = CafdOf(svkNow, "nessuna");
            log("CAFD sulla MGU adesso: " + cafdNow);
            if (dryRun)
            {
                log("Prova a vuoto: nessun comando inviato. Blocchi che verrebbero scritti:");
                foreach ((int did, byte[] data) in blocks)
                {
                    log("  0x" + did.ToString("X4") + "  " + data.Length + " byte");
                }
                log("  poi finalizzazione 31 01 0F 01 e abbinamento 0x" + CpsDid.ToString("X4") + " = " + Hex.Spaced(stamp));
                return new RestoreResult { Written = 0, Blocks = blocks.Count, CafdAfter = cafdNow, DryRun = true };
            }
            Restorer r = restorer ?? new Restorer(client, operandsBlob, log);
            var written = new List<int>();
            try
            {
                r.Enter();
                written = r.Write(blocks);
                r.FinalizeCoding();
                r.Stamp(stamp);
                // before the reset, with the link still up: does the MGU already report a CAFD again?
                try
                {
                    log("CAFD letta prima del riavvio: " + CafdOf(readSvk(client), "nessuna"));
                }
                catch (Exception e)
                {
                    log("CAFD non letta prima del riavvio: " + e.Message);
                }
            }
            finally
            {
                r.Leave();
            }
            r.Sleep(3500);
            string cafdAfter = "non letta";
            double deadline = r.Clock() + r.ReachableWaitMs / 1000.0;
            while (true)
            {
                try
                {
                    Svk svk = readSvk(client);
                    cafdAfter = CafdOf(svk, "nessuna");
                    break;
                }
                catch (Exception e)
                {
                    if (r.Clock() >= deadline)
                    {
                        log("SVK non letto dopo il riavvio: " + e.Message);
                        break;
                    }
                    r.Sleep(r.ReachablePollMs);
                }
            }
            log("CAFD sulla MGU dopo il ripristino: " + cafdAfter);
            log("Verifica dopo il riavvio:");
            var differ = new List<int>();
            foreach ((int did, byte[] data) in blocks)
            {
                byte[]? back = r.Read(did, "rileggi 0x" + did.ToString("X4"));
                if (back == null || !back.SequenceEqual(data))
                {
                    differ.Add(did);
                }
            }
            bool verified = differ.Count == 0;
            if (verified)
            {
                log("  " + blocks.Count + " blocchi riletti identici al backup");
            }
            else
            {
                log("  blocchi diversi dal backup dopo il riavvio: " + string.Join(", ", differ.Select(d => "0x" + d.ToString("X4"))));
            }
            bool dtcCleared = verified && r.ClearDtc();
            return new RestoreResult
            {
                Written = written.Count,
                Blocks = blocks.Count,
                CafdAfter = cafdAfter,
                DryRun = false,
                CafdSet = !cafdAfter.Contains(CafdEmpty) && cafdAfter != "nessuna" && cafdAfter != "non letta",
                Verified = verified,
                DtcCleared = dtcCleared,
            };
        }
    }

    /// <summary>Runs the coding sequence on an already connected EnetClient (mgu7/coding.py Restorer).</summary>
    public sealed class Restorer
    {
        private static readonly byte[] ReqExtended = { 0x10, 0x03 };
        private static readonly byte[] ReqCodingSession = { 0x10, 0x41 };
        private static readonly byte[] ReqFinalize = { 0x31, 0x01, 0x0F, 0x01 };
        private static readonly byte[] ReqReset = { 0x11, 0x01 };
        private static readonly byte[] ReqClearDtc = { 0x14, 0xFF, 0xFF, 0xFF };
        private const int SeedLevel = 0x01;
        public const int WriteTimeoutMs = 30000;
        private static readonly int[] SessionNotReady = { 0x22, 0x7E, 0x7F };

        private static readonly Dictionary<int, string> NrcText = new Dictionary<int, string>
        {
            [0x10] = "generalReject",
            [0x11] = "serviceNotSupported",
            [0x12] = "subFunctionNotSupported",
            [0x13] = "incorrectMessageLengthOrInvalidFormat",
            [0x14] = "responseTooLong",
            [0x21] = "busyRepeatRequest",
            [0x22] = "conditionsNotCorrect",
            [0x24] = "requestSequenceError",
            [0x31] = "requestOutOfRange",
            [0x33] = "securityAccessDenied",
            [0x35] = "invalidKey",
            [0x36] = "exceededNumberOfAttempts",
            [0x37] = "requiredTimeDelayNotExpired",
            [0x72] = "generalProgrammingFailure",
            [0x7E] = "subFunctionNotSupportedInActiveSession",
            [0x7F] = "serviceNotSupportedInActiveSession",
        };

        private readonly EnetClient _client;
        private readonly SecurityOperands _operands;
        private readonly Action<string> _log;

        public int TimeoutMs { get; set; } = FlashEngine.ResponseTimeoutMs;
        public int ReachableWaitMs { get; set; } = FlashEngine.ResetReachableWaitMs;
        public int ReachablePollMs { get; set; } = FlashEngine.ResetReachablePollMs;
        public Action<int> Sleep { get; set; } = Thread.Sleep;
        public Func<double> Clock { get; set; } = () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        public bool WriteStarted { get; private set; }

        public Restorer(EnetClient client, byte[] operandsBlob, Action<string> log)
        {
            _client = client;
            _operands = new SecurityOperands(operandsBlob);
            _log = log;
        }

        private static string Nrc(int nrc)
        {
            return "0x" + nrc.ToString("X2") + " " + (NrcText.TryGetValue(nrc, out string? t) ? t : "");
        }

        /// <summary>The answer, null for no answer, or the gateway frame meaning "MGU not reachable" (Unreachable = true).</summary>
        private sealed class Reply
        {
            public Uds? X { get; set; }
            public bool Unreachable { get; set; }
        }

        private Reply? Send(byte[] payload, string what, int? timeoutMs = null)
        {
            _log("  TX " + Hex.Spaced(payload) + "  (" + what + ")");
            Response resp = _client.AwaitAnswer(Hsfz.Mgu, payload, timeoutMs ?? TimeoutMs);
            if (resp.Timeout)
            {
                _log("  RX nessuna risposta");
                return null;
            }
            if (resp.Type != Hsfz.TypeDiag)
            {
                _log("  RX frame del gateway tipo 0x" + resp.Type.ToString("X4") + " (MGU non raggiungibile)");
                return new Reply { Unreachable = true };
            }
            Uds x = resp.Payload!;
            if (x.Negative)
            {
                _log("  RX " + Hex.Spaced(x.Data) + "  (rifiuto " + Nrc(x.Nrc) + ")");
            }
            else
            {
                _log("  RX " + Hex.Spaced(x.Data.Take(24).ToArray()) + (x.Data.Length > 24 ? " …" : ""));
            }
            return new Reply { X = x };
        }

        private static string Why(Reply? x)
        {
            if (x == null)
            {
                return "nessuna risposta";
            }
            return x.Unreachable ? "MGU non raggiungibile" : "rifiuto " + Nrc(x.X!.Nrc);
        }

        private static bool Positive(Reply? r, byte[] request)
        {
            return r != null && !r.Unreachable && r.X != null && !r.X.Negative && r.X.Data.Length > 0 && r.X.Data[0] == ((request[0] + 0x40) & 0xFF);
        }

        private bool Session(byte[] request, string what)
        {
            double deadline = Clock() + ReachableWaitMs / 1000.0;
            while (true)
            {
                Reply? x = Send(request, what);
                if (Positive(x, request))
                {
                    return true;
                }
                bool retry = x == null || x.Unreachable || (x.X != null && x.X.Negative && SessionNotReady.Contains(x.X.Nrc));
                if (!retry || Clock() >= deadline)
                {
                    return false;
                }
                Sleep(ReachablePollMs);
            }
        }

        private void Reset()
        {
            _log("  TX " + Hex.Spaced(ReqReset) + "  (ECUReset)");
            Response resp = _client.AwaitReset(Hsfz.Mgu, ReqReset, TimeoutMs);
            _log("  RX " + (resp.Timeout ? "nessuna risposta (normale durante il riavvio)" : Hex.Spaced(resp.Payload!.Data)));
        }

        private bool SecurityAccess()
        {
            byte[] req = { 0x27, SeedLevel, 0xFF, 0xFF, 0xFF, 0xFF };
            Reply? x = Send(req, "SecurityAccess richiesta seed 0x" + SeedLevel.ToString("X2"));
            if (!Positive(x, new byte[] { 0x27 }))
            {
                return false;
            }
            byte[]? seed = FlashEngine.ExtractSeed(x!.X!.Data, SeedLevel);
            if (seed == null)
            {
                if (x.X.Data.Length >= 2 && x.X.Data.Skip(2).All(b => b == 0))
                {
                    _log("  seed tutto a zero: accesso già concesso");
                    return true;
                }
                _log("  seed inatteso");
                return false;
            }
            byte[] key = _operands.ComputeKeyPayload(seed, SeedLevel + 1);
            Reply? k = Send(key, "SecurityAccess chiave M7F1");
            return Positive(k, new byte[] { 0x27 });
        }

        /// <summary>Extended session, coding session, security access. Without any of them nothing is written.</summary>
        public void Enter()
        {
            _log("Ingresso in codifica:");
            if (!Session(ReqExtended, "sessione estesa"))
            {
                throw new CodingError("la MGU non entra in sessione estesa: nessuna scrittura");
            }
            if (!Session(ReqCodingSession, "sessione di codifica"))
            {
                throw new CodingError("la MGU non concede la sessione di codifica (10 41): nessuna scrittura");
            }
            if (!SecurityAccess())
            {
                throw new CodingError("la MGU non concede l'accesso di sicurezza per la codifica: nessuna scrittura");
            }
            _log("  accesso di codifica autorizzato dalla MGU");
        }

        public byte[]? Read(int did, string what)
        {
            byte[] req = { 0x22, (byte)(did >> 8), (byte)(did & 0xFF) };
            Reply? x = Send(req, what);
            return Positive(x, new byte[] { 0x22 }) ? x!.X!.Data.Skip(3).ToArray() : null;
        }

        private void WriteOne(int did, byte[] data)
        {
            byte[] req = new byte[] { 0x2E, (byte)(did >> 8), (byte)(did & 0xFF) }.Concat(data).ToArray();
            Reply? x = Send(req, "scrivi 0x" + did.ToString("X4") + ", " + data.Length + " byte", WriteTimeoutMs);
            WriteStarted = true;
            if (!Positive(x, req))
            {
                if (x == null)
                {
                    byte[]? back = Read(did, "rileggi 0x" + did.ToString("X4") + " dopo il silenzio");
                    if (back != null && back.SequenceEqual(data))
                    {
                        _log("  la MGU non ha risposto ma 0x" + did.ToString("X4") + " risulta scritto");
                        return;
                    }
                }
                throw new CodingError("blocco 0x" + did.ToString("X4") + " non scritto (" + Why(x) + ")");
            }
            byte[]? check = Read(did, "rileggi 0x" + did.ToString("X4"));
            if (check == null || !check.SequenceEqual(data))
            {
                throw new CodingError("blocco 0x" + did.ToString("X4") + " scritto ma la rilettura non coincide");
            }
        }

        /// <summary>Writes and reads back every block; stops at the first refusal or silence. Returns the DIDs written.</summary>
        public List<int> Write(List<(int did, byte[] data)> blocks)
        {
            _log("Scrittura di " + blocks.Count + " blocchi:");
            (int first, byte[] firstData) = blocks[0];
            byte[]? now = Read(first, "contenuto attuale di 0x" + first.ToString("X4"));
            _log("  0x" + first.ToString("X4") + " sulla MGU adesso: " + (now == null ? "non leggibile" : now.SequenceEqual(firstData) ? "uguale al backup" : now.Length + " byte, diverso dal backup"));
            var written = new List<int>();
            foreach ((int did, byte[] data) in blocks)
            {
                try
                {
                    WriteOne(did, data);
                }
                catch (CodingError e)
                {
                    throw new CodingError(e.Message + "; " + written.Count + " blocchi scritti prima");
                }
                written.Add(did);
            }
            _log("  " + written.Count + " blocchi scritti e riletti identici");
            return written;
        }

        /// <summary>31 01 0F 01: the MGU checks and closes the coding. Any status bytes must be zero.</summary>
        public void FinalizeCoding()
        {
            _log("Finalizzazione della codifica:");
            Reply? x = Send(ReqFinalize, "finalizzazione codifica", WriteTimeoutMs);
            if (!Positive(x, ReqFinalize))
            {
                throw new CodingError("finalizzazione della codifica non confermata (" + Why(x) + ")");
            }
            byte[] data = x!.X!.Data;
            if (data.Length < 4 || data[1] != ReqFinalize[1] || data[2] != ReqFinalize[2] || data[3] != ReqFinalize[3])
            {
                throw new CodingError("finalizzazione della codifica non confermata (risposta inattesa)");
            }
            byte[] status = data.Skip(4).ToArray();
            if (status.Any(b => b != 0))
            {
                throw new CodingError("la MGU non ha accettato la codifica alla finalizzazione (stato " + Hex.Spaced(status) + ")");
            }
            _log("  finalizzazione confermata");
        }

        /// <summary>2E 37 FE: VIN pairing, after the finalize.</summary>
        public void Stamp(byte[] data)
        {
            _log("Abbinamento VIN (0x" + Coding.CpsDid.ToString("X4") + "):");
            WriteOne(Coding.CpsDid, data);
            _log("  abbinamento scritto e riletto");
        }

        /// <summary>Always, also after an error: reset.</summary>
        public void Leave()
        {
            _log("Riavvio della MGU:");
            try
            {
                Reset();
            }
            catch (Exception e) when (e is HsfzError || e is System.Net.Sockets.SocketException || e is IOException)
            {
                _log("  riavvio non completato: " + e.Message + " (riavviare la head unit tenendo premuta la manopola)");
            }
        }

        /// <summary>14 FF FF FF: clears the MGU's faults left by the flash and the missing coding.</summary>
        public bool ClearDtc()
        {
            _log("Cancellazione errori MGU:");
            Reply? x = Send(ReqClearDtc, "cancella errori", WriteTimeoutMs);
            if (Positive(x, ReqClearDtc))
            {
                _log("  errori cancellati");
                return true;
            }
            _log("  cancellazione non confermata (" + Why(x) + "): non blocca il ripristino");
            return false;
        }
    }
}
