using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace MguPlus.Core
{
    /// <summary>The options of one action (ssh_enable.py command line).</summary>
    public sealed class ToolArgs
    {
        public string Action { get; set; } = "check";
        public string Gateway { get; set; } = "auto";
        public string? Vin { get; set; }
        public string Arch { get; set; } = FlashData.Id7;
        public string? MguIp { get; set; }
        public int RestartWait { get; set; } = 20;
        public bool Force { get; set; }
        public bool UniqueKey { get; set; }
        public bool Persist { get; set; }
        public bool KeepDebug { get; set; }
        public string? Key { get; set; }
        public string? Backup { get; set; }
        public bool DryRun { get; set; }

        /// <summary>
        /// The options from the same words the window passes (ssh_enable.py command line, e.g. "flash --persist
        /// --no-unique-key --yes --vin ... --gateway auto --arch id7"). Unknown words are refused.
        /// </summary>
        public static ToolArgs Parse(IList<string> argv)
        {
            var a = new ToolArgs();
            if (argv.Count == 0)
            {
                throw new ArgumentException("missing action");
            }
            a.Action = argv[0];
            for (int i = 1; i < argv.Count; i++)
            {
                string w = argv[i];
                string Next()
                {
                    if (i + 1 >= argv.Count)
                    {
                        throw new ArgumentException(w + " needs a value");
                    }
                    return argv[++i];
                }
                switch (w)
                {
                    case "--yes":
                        break;
                    case "--vin":
                        a.Vin = Next();
                        break;
                    case "--gateway":
                        a.Gateway = Next();
                        break;
                    case "--mgu-ip":
                        a.MguIp = Next();
                        break;
                    case "--arch":
                        a.Arch = Next();
                        if (!FlashData.Contracts.ContainsKey(a.Arch))
                        {
                            throw new ArgumentException("unknown --arch " + a.Arch);
                        }
                        break;
                    case "--restart-wait":
                        a.RestartWait = int.Parse(Next(), CultureInfo.InvariantCulture);
                        break;
                    case "--force":
                        a.Force = true;
                        break;
                    case "--unique-key":
                        a.UniqueKey = true;
                        break;
                    case "--no-unique-key":
                        a.UniqueKey = false;
                        break;
                    case "--persist":
                        a.Persist = true;
                        break;
                    case "--keep-debug":
                        a.KeepDebug = true;
                        break;
                    case "--key":
                        a.Key = Next();
                        break;
                    case "--backup":
                        a.Backup = Next();
                        break;
                    case "--dry-run":
                        a.DryRun = true;
                        break;
                    default:
                        throw new ArgumentException("unknown option " + w);
                }
            }
            return a;
        }
    }

    /// <summary>Raised to stop an action with a message (Python SystemExit with a text): exit code 1.</summary>
    public sealed class ToolExit : Exception
    {
        public ToolExit(string message) : base(message)
        {
        }
    }

    /// <summary>What "Connect car" read (Python data/mgu-store/state.json).</summary>
    public sealed class CheckResult
    {
        public sealed class CarInfo
        {
            public string? Error { get; set; }
            public string Via { get; set; } = "enet";
            public string? Vin { get; set; }
            public string? Gateway { get; set; }
            public string? MguIp { get; set; }
            public string? Svk { get; set; }
            public string? Hardware { get; set; }
            public string? Serial { get; set; }
            public double? Battery { get; set; }
            public Variant? Variant { get; set; }
        }

        public sealed class RootInfo
        {
            public bool Active { get; set; }
            public string? Reason { get; set; }
        }

        public sealed class StoreInfo
        {
            public string? Error { get; set; }
            public StoreInstalled? Installed { get; set; }
            public List<StoreRow>? Rows { get; set; }
            public StoreSummary? Summary { get; set; }
        }

        public sealed class CatalogInfo
        {
            public bool Online { get; set; }
            public string? Commit { get; set; }
            public List<StoreRow> Rows { get; set; } = new List<StoreRow>();
        }

        public CarInfo? Car { get; set; }
        public RootInfo? Root { get; set; }
        public StoreInfo? Store { get; set; }
        public CatalogInfo? Catalog { get; set; }
        public string Checked { get; set; } = "";
    }

    /// <summary>
    /// The actions of MGU Plus (ssh_enable.py class Tool, ported 1:1, same log texts): connect, status, close,
    /// preflight (coding backup), enable, flash, fix-key, persist, disable, store, store-restart, store-remove,
    /// check and coding-restore.
    /// </summary>
    public sealed class Tool
    {
        public const int ExitOk = 0;
        public const int ExitError = 1;
        public const int ExitCodingPartial = 12;
        private static readonly string[] HotspotActions = { "check", "store", "store-restart", "store-remove" };
        public const string SshKeyPath = "/usr/share/sshd/authorized_keys.root";

        private readonly ToolArgs _args;
        private EnetClient? _client;
        private Svk? _svk;
        private string? _mguIp;
        private string? _vin;
        private string? _lastChallenge;
        private bool _debugActivated = true;
        private bool _identityIsBaked = true;
        private bool _sshKeyUnreadable;

        public CheckResult? State { get; private set; }

        public Tool(ToolArgs args)
        {
            _args = args;
            string v = (args.Vin ?? "").Trim().ToUpperInvariant();
            _vin = v.Length > 0 ? v : null;
        }

        private static void L(string text)
        {
            Log.Write(text);
        }

        private void Journal(string direction, HFrameRaw frame)
        {
            string tag = direction == "tx" ? "TX" : "RX";
            byte[] p = frame.Payload;
            string hex = string.Join(" ", p.Take(64).Select(b => b.ToString("x2")));
            Log.FileOnly(tag + " " + frame.Src.ToString("X2") + ">" + frame.Dst.ToString("X2") + " type " + frame.Type.ToString("X4") + ": " + hex + (p.Length > 64 ? " (" + p.Length + " bytes)" : ""));
        }

        private static string Ms(double ms)
        {
            return Math.Round(ms, MidpointRounding.ToEven).ToString("0", CultureInfo.InvariantCulture);
        }

        private static string V1(double v)
        {
            return v.ToString("0.0", CultureInfo.InvariantCulture);
        }

        /// <summary>Runs the action and returns the exit code; the log carries every step.</summary>
        public int Run()
        {
            L("=== MGU-SSH session " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC | action=" + _args.Action + " ===");
            L("Full session log: " + Log.FilePath);
            try
            {
                switch (_args.Action)
                {
                    case "status":
                        Status();
                        return ExitOk;
                    case "close":
                        Close();
                        return ExitOk;
                    case "flash":
                        return Flash();
                    case "fix-key":
                        return FixKey();
                    case "persist":
                        return PersistAction();
                    case "disable":
                        return Disable();
                    case "preflight":
                        return PreflightAction();
                    case "store":
                        return StoreAction();
                    case "store-restart":
                        return StoreRestart();
                    case "check":
                        return Check();
                    case "store-remove":
                        return StoreRemove();
                    case "coding-restore":
                        return CodingRestore();
                    case "enter-prog":
                        return EnterProg();
                    case "exit-prog":
                        return ExitProg();
                    default:
                        return Enable();
                }
            }
            catch (ToolExit e)
            {
                L(e.Message);
                return ExitError;
            }
            catch (Exception e) when (e is HsfzError || e is FlashError || e is EnrollError)
            {
                L("FAILED: " + e.Message);
                return ExitError;
            }
            catch (Exception e)
            {
                L("ERROR: " + e.Message);
                return ExitError;
            }
            finally
            {
                _client?.Close();
            }
        }

        public void Connect()
        {
            ToolArgs args = _args;
            if (args.Gateway == "hotspot")
            {
                if (!HotspotActions.Contains(args.Action))
                {
                    throw new ToolExit("This step needs the ENET cable: the car's Wi-Fi hotspot reaches only an SSH that is already active.");
                }
                _mguIp = !string.IsNullOrEmpty(args.MguIp) ? args.MguIp : Store.HotspotIp;
                L("Using the car's Wi-Fi hotspot: head unit at " + _mguIp + ".");
                return;
            }
            if (string.IsNullOrEmpty(args.Gateway) || args.Gateway == "auto")
            {
                L("Scanning active adapters for an ENET gateway (UDP 6811 broadcast)...");
                List<GatewayInfo> gateways = Discovery.Discover();
                if (gateways.Count == 0)
                {
                    foreach (string h in Discovery.AdapterHints(true))
                    {
                        L(h);
                    }
                    throw new ToolExit("No ENET gateway responded. A direct IP can be entered with --gateway.");
                }
                if (gateways.Count > 1)
                {
                    L("Found " + gateways.Count + " ENET gateways:");
                    foreach (GatewayInfo g in gateways)
                    {
                        L("    " + g.Ip + " | VIN: " + (g.Vin.Length > 0 ? g.Vin : "not reported"));
                    }
                    throw new ToolExit("More than one ENET gateway responded; pick one with --gateway <ip>.");
                }
                L("Found 1 ENET gateway. | VIN: " + (gateways[0].Vin.Length > 0 ? gateways[0].Vin : "not reported"));
                args.Gateway = gateways[0].Ip;
                if (gateways[0].Vin.Length > 0 && !string.IsNullOrEmpty(args.Vin) && gateways[0].Vin != args.Vin.Trim().ToUpperInvariant())
                {
                    L("WARNING: discovered VIN " + gateways[0].Vin + " differs from --vin " + args.Vin + " - double-check the VIN before flashing.");
                }
                if (gateways[0].Vin.Length > 0 && _vin == null)
                {
                    _vin = gateways[0].Vin;
                }
            }
            var client = new EnetClient(args.Gateway, journal: Journal);
            L("Connecting to ENET gateway " + args.Gateway);
            client.Connect();
            _client = client;
            try
            {
                _svk = Diag.ReadSvk(client);
                L("SVK: " + _svk.Summary());
            }
            catch (HsfzError e)
            {
                L("SVK was not decoded: " + e.Message);
                throw;
            }
            if (!_svk.IsSupportedMgu)
            {
                if (_svk.IsNbt)
                {
                    throw new ToolExit("This unit is an NBT/EVO head unit (BTLD " + string.Join(" ", _svk.AllNamed("BTLD").Select(r => r.VersionHex)) + "); this tool only speaks MGU.");
                }
                throw new ToolExit(!_args.Force
                    ? "Refusing to flash: this unit's BTLD is not 00003F36, so it is outside the supported MGU ID7/ID8 debug catalog. (Use --force to override.)"
                    : "BTLD gate overridden by --force.");
            }
            try
            {
                string[] ips = Diag.ReadMguIp(client);
                _mguIp = ips[0];
                L("MGU IP: " + ips[0] + " | netmask: " + ips[1]);
            }
            catch (HsfzError e)
            {
                L("MGU IP was not decoded: " + e.Message);
            }
            if (!string.IsNullOrEmpty(_args.MguIp))
            {
                _mguIp = _args.MguIp;
                L("MGU IP override: " + _mguIp);
            }
        }

        private bool Probe(string host, int port = 22, double timeout = 3.0)
        {
            (bool ok, double ms) = Enroll.ProbePort(host, port, timeout);
            L("MGU SSH port " + port + " is " + (ok ? "open" : "not open") + " (" + Ms(ms) + " ms).");
            return ok;
        }

        private bool ProbeOpen(string host, int attempts = 3)
        {
            for (int i = 0; i < attempts; i++)
            {
                if (Probe(host, 22, 1.0 + i))
                {
                    return true;
                }
                if (i + 1 < attempts)
                {
                    L("probe retry " + (i + 1) + "/" + (attempts - 1) + "...");
                }
            }
            return false;
        }

        public Diag.DebugState Status()
        {
            Connect();
            L("Checking debug/SSH state...");
            Diag.DebugState state = Diag.ReadDebugState(_client!);
            if (state.Dtcs != null)
            {
                L("DTC B7F8E5 (Debugging active / SSH is active!!!): " + (state.DtcDebug == true ? "PRESENT" : "absent"));
            }
            foreach (string note in Diag.AudioNotes(state.Dtcs))
            {
                L(note);
            }
            if (!string.IsNullOrEmpty(_mguIp))
            {
                Probe(_mguIp);
            }
            else
            {
                L("No MGU IP known; pass --mgu-ip to probe port 22.");
            }
            L("Status: debug/SSH-open state is " + (state.DtcDebug == true ? "ON" : state.Dtcs == null ? "OFF (or not reported)" : "OFF"));
            return state;
        }

        /// <summary>Before a flash: some bootloaders have refused the debug mode after it.</summary>
        private void LogBootloader()
        {
            SvkRecord? btld = _svk?.Find("BTLD", Diag.BtldMgu);
            if (btld != null && Diag.RefusedBootloader(btld.TripText, string.Join(", ", _svk!.AllNamed("HWEL").Select(r => r.ToString()))))
            {
                L("WARNING: bootloader " + btld.TripText + ": other units with this version completed the flash but refused the debug mode, so SSH did not open and the coding had to be restored (idrive7-8-ssh-root #97 and #105). It is not certain: on some units it worked.");
            }
        }

        private void LogBattery()
        {
            if (_client == null)
            {
                return;
            }
            double? volts;
            try
            {
                volts = Diag.ReadBattery(_client);
            }
            catch (Exception e) when (e is HsfzError || e is IOException || e is System.Net.Sockets.SocketException)
            {
                return;
            }
            if (volts == null)
            {
                L("Battery voltage: not readable now.");
            }
            else if (volts < Diag.BatteryFlashMinV)
            {
                L("WARNING: battery voltage " + V1(volts.Value) + " V (below " + V1(Diag.BatteryFlashMinV) + " V): connect a charger.");
            }
            else
            {
                L("Battery voltage: " + V1(volts.Value) + " V.");
            }
        }

        private int PreflightAction()
        {
            Connect();
            Preflight.BackupResult result = Preflight.Backup(_client!, _svk!, AppPaths.Preflight, _vin, L);
            L("Coding backup written to " + result.Folder);
            if (!result.Verified)
            {
                L("WARNING: the coding read is incomplete or did not verify - do not rely on it as your only backup.");
                return ExitError;
            }
            L("Done. Copy this folder off the machine before flashing.");
            L("After flashing, restore the coding with Coding > Restore, or with E-Sys (inject the backup's CAFD, then write the .ncd file in the folder); see RESTORE.txt.");
            return ExitOk;
        }

        private string Close()
        {
            Connect();
            L("Stopping the MGU SSH service (31 02 A0 FD)...");
            string result = Diag.CloseSsh(_client!);
            L("Close routine result: " + result);
            if (!string.IsNullOrEmpty(_mguIp))
            {
                Thread.Sleep(2000);
                L("Note: after closing, the SSH state clears on the next service cycle; the port probe is best re-run with 'status'.");
            }
            return result;
        }

        private bool WakeDaemon(string host)
        {
            L("Initial SSH connection unavailable at " + host + ":22 - restarting MGU (11 01) and waiting 15 seconds.");
            try
            {
                _client!.Request(Hsfz.Mgu, new byte[] { 17, 1 }, Hsfz.PAdvanced);
            }
            catch (HsfzError e)
            {
                L("MGU restart request did not complete cleanly: " + e.Message);
            }
            _client!.Close();
            Thread.Sleep(15000);
            for (int attempt = 2; attempt < 6; attempt++)
            {
                _client.Close();
                try
                {
                    _client.Connect();
                    Diag.DebugState state = Diag.ReadDebugState(_client);
                    L("DTC B7F8E5 (debug/SSH active): " + (state.DtcDebug == true ? "PRESENT" : state.Dtcs == null ? "not read" : "absent"));
                }
                catch (Exception e) when (e is HsfzError || e is System.Net.Sockets.SocketException || e is IOException)
                {
                    L("diag not back yet after restart (" + e.Message + ")");
                }
                (bool ok, double ms) = Enroll.ProbePort(host, 22, 15.0);
                L("MGU SSH port 22 is " + (ok ? "open" : "not open") + " (" + Ms(ms) + " ms).");
                if (ok)
                {
                    L("Proven SSH service channel established.");
                    return true;
                }
                Thread.Sleep((int)((attempt - 1) * 200));
            }
            return false;
        }

        private bool VerifySsh(string? identity)
        {
            if (string.IsNullOrEmpty(identity))
            {
                return false;
            }
            if (!ProbeOpen(_mguIp!))
            {
                L("Verifying with the MGU-restart wake sequence...");
                if (!WakeDaemon(_mguIp!))
                {
                    L("Port 22 did not come up after the restart; re-run 'status' after the MGU finishes its service cycle.");
                    return false;
                }
            }
            if (!SshCli.Available())
            {
                L("OpenSSH client (ssh) not found on PATH; cannot verify the login. Install the Windows OpenSSH client or add ssh to PATH.");
                return false;
            }
            L("Port 22 is open - waiting 10 s for the SSH daemon to finish starting...");
            Thread.Sleep(10000);
            LoginProbe? r = null;
            _sshKeyUnreadable = false;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                L("Verifying SSH login as root with the recovered identity" + (attempt > 1 ? " (retry " + (attempt - 1) + ")" : "") + "...");
                r = SshCli.ProbeLogin(_mguIp!, identity, command: "id");
                if (r.Connected)
                {
                    L("SSH OK as root: " + (r.Output.Length > 0 ? r.Output : "(no output)"));
                    return true;
                }
                if (r.KeyUnreadable)
                {
                    _sshKeyUnreadable = true;
                }
                if (attempt < 3)
                {
                    L("SSH not answering yet (" + (r.Error.Length > 0 ? r.Error : "no response") + ") - retrying in 8 s...");
                    Thread.Sleep(8000);
                }
            }
            if (_sshKeyUnreadable)
            {
                L("SSH verification failed: the OpenSSH client on THIS PC could not READ the private key file ("
                    + (r != null && r.Error.Length > 0 ? r.Error : "Load key: Permission denied") + "), so it never offered a key - this is a "
                    + "Windows key-file permission problem, NOT a refusal by the unit. See the guidance below.");
            }
            else
            {
                L("SSH verification failed: " + (r != null && r.Error.Length > 0 ? r.Error : "no data"));
            }
            return false;
        }

        private string? ResolveEnrollmentDir()
        {
            if (_vin != null)
            {
                string d = Identity.EnrollmentDir(_vin);
                if (Directory.Exists(d))
                {
                    return d;
                }
                // this car has no saved key: never fall back to another car's folder
                return null;
            }
            string root = AppPaths.Enrollments;
            if (Directory.Exists(root))
            {
                var subs = Directory.GetDirectories(root).Where(n => File.Exists(Path.Combine(n, "id_rsa.pkcs1.pem"))).ToList();
                if (subs.Count == 1)
                {
                    return subs[0];
                }
            }
            return null;
        }

        private string? LoadIdentity()
        {
            if (!string.IsNullOrEmpty(_args.Key))
            {
                if (File.Exists(_args.Key))
                {
                    return _args.Key;
                }
                throw new ToolExit("SSH key file not found: " + _args.Key);
            }
            string? directory = ResolveEnrollmentDir();
            if (directory == null)
            {
                return null;
            }
            string pem = Path.Combine(directory, "id_rsa.pkcs1.pem");
            if (File.Exists(pem))
            {
                return pem;
            }
            L("No saved key found in " + directory);
            return null;
        }

        private bool InstallAlwaysOn(string identity, string mode = "install")
        {
            byte[]? script = Assets.Resource("sshd-always-on.sh");
            if (script == null)
            {
                L("sshd-always-on.sh not found next to ssh_enable.py; cannot change SSH persistence.");
                return false;
            }
            SshResult r = SshCli.Run(_mguIp!, identity, "id -u", 30);
            if (r.Rc != 0)
            {
                L("SSH connection failed: " + (r.Err.Trim().Length > 0 ? r.Err.Trim() : "exit " + r.Rc));
                return false;
            }
            if (r.Out.Trim() != "0")
            {
                L("The SSH session is not root (id -u='" + r.Out.Trim() + "'); aborting.");
                return false;
            }
            L("Admin confirmed: root on the head unit.");
            string remote = "/tmp/sshd-always-on.sh";
            L("Uploading sshd-always-on.sh and running: sh " + remote + " " + mode);
            SshResult run = SshCli.PushAndRun(_mguIp!, identity, script, remote, mode, 60, true);
            foreach (string line in SplitLines(run.Out + run.Err))
            {
                L("  | " + line);
            }
            if (run.Rc != 0)
            {
                L("The " + mode + " step returned exit code " + run.Rc + ".");
                return false;
            }
            L("sshd persistence " + (mode == "install" ? "install" : "removal") + " succeeded.");
            return true;
        }

        private bool RunPersist()
        {
            if (string.IsNullOrEmpty(_mguIp))
            {
                L("No MGU IP known; pass --mgu-ip. Debug mode left unchanged.");
                return false;
            }
            string? identity = LoadIdentity();
            if (identity == null)
            {
                L("No per-car key found for this unit; run \"enable\" (or \"flash\") first. Debug mode left unchanged.");
                return false;
            }
            if (!ProbeOpen(_mguIp))
            {
                L("Port 22 is not open; bringing SSH up first...");
                if (!WakeDaemon(_mguIp))
                {
                    L("SSH did not come up; run \"enable\" first. Debug mode left unchanged.");
                    return false;
                }
            }
            if (!InstallAlwaysOn(identity))
            {
                L("SSH persistence failed; leaving debug mode ON so you do not lose access.");
                return false;
            }
            if (_args.KeepDebug)
            {
                L("SSH is now persistent. Leaving debug mode ON (--keep-debug); the B7F8E5 DTC stays until you disable debug.");
                return true;
            }
            L("Disabling debug mode (31 02 A0 FD) so the B7F8E5 DTC clears...");
            try
            {
                L("Close routine result: " + Diag.CloseSsh(_client!));
            }
            catch (HsfzError e)
            {
                L("The debug-stop routine was rejected (" + e.Message + "); SSH is persistent but debug mode is still on.");
                return false;
            }
            Thread.Sleep(3000);
            bool still = false;
            for (int i = 0; i < 12; i++)
            {
                if (Probe(_mguIp))
                {
                    still = true;
                    break;
                }
                Thread.Sleep(2000);
            }
            Diag.DebugState state = Diag.ReadDebugState(_client!);
            bool? dtc = state.DtcDebug;
            L("After disabling debug mode: port 22 " + (still ? "is STILL OPEN" : "is CLOSED - persistence may not have taken") + "; debug DTC B7F8E5 "
                + (dtc == false ? "cleared" : dtc == true ? "STILL PRESENT" : "unknown (not reported)") + ".");
            if (still && dtc != true)
            {
                L("DONE: SSH runs with debug mode OFF - no more B7F8E5 error.");
                return true;
            }
            L("Persist finished but verification was inconclusive; re-check with \"status\".");
            return still;
        }

        private int PersistAction()
        {
            Connect();
            return RunPersist() ? ExitOk : ExitError;
        }

        private string? StoreTarget()
        {
            Connect();
            if (string.IsNullOrEmpty(_mguIp))
            {
                L("No MGU IP known; pass --mgu-ip to probe port 22.");
                return null;
            }
            if (!ProbeOpen(_mguIp))
            {
                L("Root SSH is not active on this head unit: run \"Flash + Enable\" (first time) or \"Enable\" (already flashed) first.");
                return null;
            }
            string? identity = LoadIdentity();
            if (identity == null)
            {
                L("No saved key for this unit; using the root key of the debug image.");
                identity = WriteBakedIdentity();
            }
            LoginProbe r = SshCli.ProbeLogin(_mguIp, identity, command: "id -u");
            if (!r.Connected || r.Output != "0")
            {
                L("SSH connection failed: " + (r.Error.Length > 0 ? r.Error : "not root (id -u=" + r.Output + ")"));
                if (r.KeyUnreadable)
                {
                    KeyUnreadableFinish(identity);
                }
                return null;
            }
            L("Root SSH OK on " + _mguIp + ".");
            return identity;
        }

        private int StoreAction()
        {
            string? identity = StoreTarget();
            if (identity == null)
            {
                return ExitError;
            }
            return Store.Install(_mguIp!, identity, L);
        }

        private int StoreRestart()
        {
            string? identity = StoreTarget();
            if (identity == null)
            {
                return ExitError;
            }
            return Store.RestartUnit(_mguIp!, identity, L) == 0 ? ExitOk : ExitError;
        }

        private int StoreRemove()
        {
            string? identity = StoreTarget();
            if (identity == null)
            {
                return ExitError;
            }
            return Store.Uninstall(_mguIp!, identity, L);
        }

        private int CodingRestore()
        {
            Connect();
            LogBattery();
            string? vin = _vin ?? Preflight.ReadVin(_client!);
            string? folder = _args.Backup;
            if (string.IsNullOrEmpty(folder))
            {
                List<BackupInfo> backups = Coding.FindBackups(AppPaths.Preflight, vin).Where(b => b.Verified).ToList();
                if (backups.Count == 0)
                {
                    L("FAILED: no verified coding backup for VIN " + (vin ?? "None") + " in data/preflight; run \"Backup codifica\" first.");
                    return ExitError;
                }
                folder = backups[0].Folder;
            }
            RestoreResult result;
            try
            {
                CodingBackup backup = Coding.LoadBackup(folder);
                byte[]? serial;
                try
                {
                    serial = Preflight.ReadDid(_client!, Hsfz.Mgu, 0xF18C);
                }
                catch (Exception e) when (e is HsfzError || e is IOException || e is System.Net.Sockets.SocketException)
                {
                    serial = null;
                }
                result = Coding.Restore(_client!, _svk!, vin, backup, Assets.Raw(7), L, c => Diag.ReadSvk(c), _args.DryRun, serial);
            }
            catch (CodingError e)
            {
                L("FAILED: coding restore stopped: " + e.Message);
                return ExitError;
            }
            catch (Exception e) when (e is IOException || e is FormatException || e is System.Text.Json.JsonException || e is UnauthorizedAccessException)
            {
                L("FAILED: coding backup not readable: " + e.Message);
                return ExitError;
            }
            if (result.DryRun)
            {
                L("DONE: dry run, nothing sent to the head unit.");
                return ExitOk;
            }
            if (result.CafdSet && result.Verified)
            {
                L("DONE: coding restored (" + result.Written + " blocks, read back identical after the restart) and the head unit reports CAFD "
                    + result.CafdAfter + (result.DtcCleared ? "" : "; its fault memory was not cleared") + ".");
                return ExitOk;
            }
            L("WARNING: " + result.Written + " blocks written, but " + (!result.CafdSet ? "the head unit still reports CAFD " + result.CafdAfter
                : "the blocks read after the restart differ from the backup") + ": finish with E-Sys (inject the backup's CAFD, then write the saved NCD) and keep the session log.");
            return ExitCodingPartial;
        }

        /// <summary>Reads everything the window shows, changing nothing on the car (ENET, or the car's Wi-Fi hotspot).</summary>
        private int Check()
        {
            var state = new CheckResult();
            var rows = new List<StoreRow>();
            try
            {
                (System.Text.Json.Nodes.JsonObject catalog, bool online) = Store.FetchCatalog(L);
                rows = Store.CatalogRows(catalog);
                state.Catalog = new CheckResult.CatalogInfo { Online = online, Commit = catalog["commit"]?.ToString(), Rows = rows };
                string? latest = rows.FirstOrDefault(r => r.Id == "robertn_store")?.Latest;
                if (!string.IsNullOrEmpty(latest))
                {
                    L("Latest Store version: " + latest);
                }
            }
            catch (StoreError e)
            {
                L("Could not read the latest Store versions: " + e.Message);
            }
            string via = _args.Gateway == "hotspot" ? "hotspot" : "enet";
            try
            {
                Connect();
            }
            catch (ToolExit e)
            {
                if (via == "enet" && (string.IsNullOrEmpty(_args.Gateway) || _args.Gateway == "auto") && Store.SshBanner(Store.HotspotIp) != null)
                {
                    L(e.Message);
                    L("No ENET gateway, but the head unit answers on the car's Wi-Fi hotspot (" + Store.HotspotIp + ").");
                    via = "hotspot";
                    _mguIp = Store.HotspotIp;
                }
                else
                {
                    state.Car = new CheckResult.CarInfo { Error = e.Message };
                    L(e.Message);
                    State = state;
                    return ExitError;
                }
            }
            catch (HsfzError e)
            {
                state.Car = new CheckResult.CarInfo { Error = e.Message };
                L("FAILED: " + e.Message);
                State = state;
                return ExitError;
            }
            var car = new CheckResult.CarInfo
            {
                Via = via,
                Vin = _vin,
                Gateway = via == "enet" ? _args.Gateway : null,
                MguIp = _mguIp,
            };
            if (_svk != null)
            {
                car.Svk = _svk.Summary();
                string hw = string.Join(", ", _svk.AllNamed("HWEL").Select(r => r.ToString()));
                car.Hardware = hw.Length > 0 ? hw : null;
                try
                {
                    car.Variant = Diag.DetectVariant(_svk);
                }
                catch (Exception)
                {
                    car.Variant = null;
                }
            }
            if (_client != null)
            {
                try
                {
                    byte[]? body = Preflight.ReadDid(_client, Hsfz.Mgu, 0xF18C);
                    if (body != null && body.Length > 0)
                    {
                        string t = AsciiReplace(body).Trim('\0', ' ');
                        car.Serial = t.Length > 0 ? t : Convert.ToHexString(body);
                    }
                }
                catch (Exception e) when (e is HsfzError || e is IOException || e is System.Net.Sockets.SocketException)
                {
                    L("MGU serial number not read: " + e.Message);
                }
            }
            if (car.Hardware != null || car.Serial != null)
            {
                L("MGU hardware: " + (car.Hardware ?? "?") + " | serial: " + (car.Serial ?? "?"));
            }
            if (_client != null && via == "enet")
            {
                try
                {
                    double? volts = Diag.ReadBattery(_client);
                    car.Battery = volts;
                    if (volts != null)
                    {
                        L("Battery voltage: " + V1(volts.Value) + " V (" + Diag.BatteryLevel(volts) + ")");
                    }
                    else
                    {
                        L("Battery voltage: not readable (engine ECU did not answer OBD 01 42).");
                    }
                }
                catch (Exception e) when (e is HsfzError || e is IOException || e is System.Net.Sockets.SocketException)
                {
                    L("Battery voltage not read: " + e.Message);
                }
                foreach (string note in Diag.AudioNotes(Diag.ReadDebugState(_client).Dtcs))
                {
                    L(note);
                }
            }
            state.Car = car;
            var root = new CheckResult.RootInfo();
            string? identity = null;
            if (string.IsNullOrEmpty(_mguIp))
            {
                root.Reason = "no-ip";
                L("No MGU IP known; pass --mgu-ip to probe port 22.");
            }
            else if (!ProbeOpen(_mguIp))
            {
                root.Reason = "port-closed";
                L("Root SSH: not active (port 22 closed).");
            }
            else
            {
                identity = LoadIdentity();
                if (identity == null)
                {
                    L("No saved key for this unit; using the root key of the debug image.");
                    identity = WriteBakedIdentity();
                }
                LoginProbe r = SshCli.ProbeLogin(_mguIp, identity, command: "id -u");
                if (r.Connected && r.Output == "0")
                {
                    root.Active = true;
                    L("Root SSH OK on " + _mguIp + ".");
                }
                else
                {
                    root.Reason = r.KeyUnreadable ? "key-unreadable" : "login-refused";
                    L("SSH connection failed: " + (r.Error.Length > 0 ? r.Error : "not root (id -u=" + r.Output + ")"));
                }
            }
            state.Root = root;
            if (root.Active)
            {
                try
                {
                    StoreInstalled? installed = Store.ReadInstalled(_mguIp!, identity!);
                    List<StoreRow> compared = Store.Compare(rows, installed);
                    StoreSummary summary = Store.Summarize(compared, installed);
                    state.Store = new CheckResult.StoreInfo { Installed = installed, Rows = compared, Summary = summary };
                    int pending = summary.Updates + summary.Missing;
                    if (installed == null)
                    {
                        L("Store: not installed.");
                    }
                    else if (pending == 1)
                    {
                        L("Store " + (summary.Store ?? "?") + " installed: 1 update available.");
                    }
                    else if (pending > 0)
                    {
                        L("Store " + (summary.Store ?? "?") + " installed: " + pending + " updates available.");
                    }
                    else
                    {
                        L("Store " + (summary.Store ?? "?") + " installed: everything is up to date.");
                    }
                    foreach (string note in installed?.Notes ?? new List<string>())
                    {
                        L(note);
                    }
                }
                catch (StoreError e)
                {
                    state.Store = new CheckResult.StoreInfo { Error = e.Message };
                    L("Store check failed: " + e.Message);
                }
            }
            state.Checked = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            State = state;
            return ExitOk;
        }

        private int Disable()
        {
            Connect();
            string? identity = LoadIdentity();
            if (identity != null && !string.IsNullOrEmpty(_mguIp) && ProbeOpen(_mguIp))
            {
                L("Reverting SSH persistence (back to stock debug-only)...");
                InstallAlwaysOn(identity, "remove");
            }
            else if (identity != null)
            {
                L("SSH not reachable to revert persistence; stopping debug mode anyway.");
            }
            L("Stopping the MGU debug/SSH service (31 02 A0 FD)...");
            try
            {
                L("Close routine result: " + Diag.CloseSsh(_client!));
            }
            catch (HsfzError e)
            {
                L("The debug-stop routine was rejected: " + e.Message);
                return ExitError;
            }
            L("DONE: debug/SSH stopped. Persistence (if any) is reverted; SSH is debug-only again from the next boot.");
            return ExitOk;
        }

        private const string AkfResolver =
            "u=$(id -un 2>/dev/null || echo root); "
            + "h=$(getent passwd \"$u\" 2>/dev/null | cut -d: -f6); "
            + "[ -n \"$h\" ] || h=\"${HOME:-/home/$u}\"; "
            + "akf=$(grep -iE \"^[[:space:]]*AuthorizedKeysFile\" /etc/ssh/sshd_config 2>/dev/null "
            + "| head -1 | awk '{$1=\"\";sub(/^ /,\"\");print}'); "
            + "[ -n \"$akf\" ] || akf=\"$h/.ssh/authorized_keys\"; "
            + "TARGETS=\"\"; for tok in $akf; do "
            + "p=$(printf \"%s\" \"$tok\" | sed \"s|%u|$u|g; s|%h|$h|g\"); "
            + "case \"$p\" in /*) : ;; *) p=\"$h/$p\" ;; esac; "
            + "TARGETS=\"$TARGETS $p\"; done; ";

        private bool InstallUniqueKey(string bootstrapKey, string newPubkeyLine)
        {
            string nw = string.Join(" ", newPubkeyLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("'", "");
            if (!nw.StartsWith("ssh-", StringComparison.Ordinal))
            {
                L("Refusing to install a malformed public key.");
                return false;
            }
            string body = "NEW='" + nw + "'; T=$(echo $TARGETS | awk '{print $1}'); "
                + "[ -n \"$T\" ] || T=\"$h/.ssh/authorized_keys\"; "
                + "RW=0; d=$(dirname \"$T\"); "
                + "( : > \"$d/.mgu_wt\" ) 2>/dev/null && rm -f \"$d/.mgu_wt\" || "
                + "{ mount -o remount,rw / 2>/dev/null && RW=1; }; "
                + "[ -d \"$d\" ] || { mkdir -p \"$d\" 2>/dev/null; chmod 700 \"$d\" 2>/dev/null; }; "
                + "touch \"$T\" 2>/dev/null; "
                + "grep -qF \"$NEW\" \"$T\" 2>/dev/null || printf '%s\\n' \"$NEW\" >> \"$T\"; "
                + "chmod 600 \"$T\" 2>/dev/null; sync; "
                + "[ \"$RW\" = 1 ] && mount -o remount,ro / 2>/dev/null; "
                + "grep -qF \"$NEW\" \"$T\" 2>/dev/null && echo \"INSTALLED_OK $T\" || echo \"INSTALL_FAIL $T\"";
            SshResult r = SshCli.Run(_mguIp!, bootstrapKey, AkfResolver + body, 45);
            if (r.Rc != 0 && !r.Out.Contains("INSTALLED_OK"))
            {
                L("SSH connection failed: " + (r.Err.Trim().Length > 0 ? r.Err.Trim() : "exit " + r.Rc));
                return false;
            }
            if (r.Out.Contains("INSTALLED_OK"))
            {
                string rest = r.Out.Split("INSTALLED_OK", 2)[1].Trim();
                string where = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                L("Per-car key added to " + (where.Length > 0 ? where : "authorized_keys") + " on the unit.");
                return true;
            }
            string detail = r.Out.Trim().Length > 0 ? r.Out.Trim() : r.Err.Trim();
            L("Could not confirm the key was written" + (detail.Length > 0 ? ": " + detail : " (the AuthorizedKeysFile may be read-only).") + ".");
            return false;
        }

        private bool RemoveDevKey(string key, string devPubkeyBody)
        {
            string dev = devPubkeyBody.Replace("'", "");
            string body = "DEV='" + dev + "'; found=0; "
                + "for T in $TARGETS; do [ -f \"$T\" ] && grep -qF \"$DEV\" \"$T\" 2>/dev/null && found=1; done; "
                + "[ \"$found\" = 1 ] || { echo REMOVED_OK; exit 0; }; "
                + "RW=0; mount -o remount,rw / 2>/dev/null && RW=1; "
                + "for T in $TARGETS; do [ -f \"$T\" ] || continue; "
                + "t=\"$T.mgu_tmp\"; grep -vF \"$DEV\" \"$T\" > \"$t\" 2>/dev/null && cat \"$t\" > \"$T\" && rm -f \"$t\"; done; "
                + "sync; [ \"$RW\" = 1 ] && mount -o remount,ro / 2>/dev/null; "
                + "left=0; for T in $TARGETS; do [ -f \"$T\" ] && grep -qF \"$DEV\" \"$T\" 2>/dev/null && left=1; done; "
                + "[ \"$left\" = 0 ] && echo REMOVED_OK || echo REMOVE_FAIL";
            SshResult r = SshCli.Run(_mguIp!, key, AkfResolver + body, 45);
            if (r.Rc != 0 && !r.Out.Contains("REMOVED_OK"))
            {
                L("SSH connection failed while removing the dev key: " + (r.Err.Trim().Length > 0 ? r.Err.Trim() : "exit " + r.Rc));
                return false;
            }
            return r.Out.Contains("REMOVED_OK");
        }

        private string ProvisionUniqueKey(string bootstrapPem)
        {
            if (!File.Exists(bootstrapPem))
            {
                L("Could not find the bootstrap key (" + bootstrapPem + "); skipping unique-key step.");
                return bootstrapPem;
            }
            string devBody = Identity.FromPem(Assets.Raw(5)).AuthorizedKey().Split(' ')[1];
            Identity nw = Identity.Generate("mgu-" + (_vin ?? "unit"));
            L("Generating a unique SSH key for this car and installing it over SSH...");
            if (!InstallUniqueKey(bootstrapPem, nw.AuthorizedKey()))
            {
                L("Unique-key install failed; keeping the shared dev key for login.");
                return bootstrapPem;
            }
            string directory = Identity.EnrollmentDir(_vin);
            (string sha, string md5) = nw.Fingerprints();
            var meta = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["vin"] = _vin,
                ["arch"] = _args.Arch,
                ["mgu_ip"] = _mguIp,
                ["created_utc"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                ["fingerprints"] = new SortedDictionary<string, string> { ["md5"] = md5, ["sha256"] = sha },
                ["note"] = "Unique per-car key, added to the head unit authorized_keys over SSH. The shared dev key still works as a fallback.",
            };
            Dictionary<string, string> paths = nw.Write(directory, meta);
            WriteConnectInfo(directory, nw, paths);
            string percar = paths["id_rsa.pkcs1.pem"];
            L("This car now has its own unique SSH key:");
            foreach (string line in nw.Describe(paths).Split('\n'))
            {
                L("  " + line);
            }
            if (!VerifySsh(percar))
            {
                L("Installed the unique key but could not verify login with it; leaving the shared dev key in place so you keep access.");
                return percar;
            }
            L("Verified: the unit accepts this car's unique key.");
            if (RemoveDevKey(percar, devBody))
            {
                L("Shared dev key removed - this car now accepts ONLY its own unique key.");
            }
            else
            {
                L("Could not remove the shared dev key (it may be in a read-only image); this car's unique key works, and the dev key still works as a fallback.");
            }
            L("NOTE: if the new key does not connect yet, force-restart the head unit - press and HOLD the volume/power knob ~20-30 s until it reboots - so it comes back up loaded with the new key.");
            return percar;
        }

        /// <summary>enable, flash and fix-key share this tail: enroll, verify, fall back to the baked key, options.</summary>
        private int AfterEnroll(string okText, string failText, bool allowUniqueKey)
        {
            L("Enrolling this unit (A6 71 challenge -> certificate -> A0 FD install)...");
            string? identity = DoEnroll();
            bool verified = identity != null && !string.IsNullOrEmpty(_mguIp) && VerifySsh(identity);
            if (!verified && !_identityIsBaked)
            {
                L("The saved per-car key did not log in; falling back to the baked key.");
                identity = WriteBakedIdentity();
                verified = identity != null && !string.IsNullOrEmpty(_mguIp) && VerifySsh(identity);
            }
            if (allowUniqueKey && verified && _args.UniqueKey && _identityIsBaked)
            {
                identity = ProvisionUniqueKey(identity!) ?? identity;
            }
            if (_args.Persist && verified)
            {
                L("--persist: making SSH survive debug mode being off...");
                RunPersist();
            }
            if (verified)
            {
                L(okText + identity + ".");
                return ExitOk;
            }
            if (!_debugActivated)
            {
                return ActivationRejected(identity);
            }
            if (_sshKeyUnreadable)
            {
                return KeyUnreadableFinish(identity);
            }
            L(string.Format(CultureInfo.InvariantCulture, failText, identity));
            return ExitError;
        }

        private int Enable()
        {
            Connect();
            L("Enable mode: enroll-only (no flashing).");
            if (!string.IsNullOrEmpty(_mguIp) && Probe(_mguIp))
            {
                L("Port 22 is already open; enrolling anyway to refresh the identity.");
            }
            return AfterEnroll("DONE: MGU SSH enabled - connect with root + ",
                "FAILED: enrollment completed and port 22 is open, but SSH login as root was REJECTED (publickey denied), so SSH is NOT usable. The key written to {0} is the one the unit refused. See issue #2: on some software levels the unit does not trust this key.",
                true);
        }

        private int ActivationRejected(string? identity)
        {
            L("FAILED: the unit REJECTED debug-mode activation (A0 FD status != 0x00), so port 22 never opens and SSH is NOT usable. The certificate was accepted - this is not a key or certificate problem; the unit declined to enable debug mode. The key written to "
                + identity + " will work only once A0 FD returns 0x00.");
            if (_args.Action == "fix-key")
            {
                L("Fix key was used: it takes the place of the certificate the unit needs to accept the debug mode, so the refusal is expected when SSH was never open on this unit. Run \"Flash + Open SSH\" instead: on two cars with the same refusal it worked at the first attempt (idrive7-8-ssh-root #14). It clears the coding again; restore it afterwards.");
                return ExitError;
            }
            L("The cause is not known. Reports on idrive7-8-ssh-root #97 and #105 point at the bootloader: 030.016.006, 036.010.043 and 014.009.005 refused, 030.010.012 returned 0x00 on the same hardware; but 030.016.006 also returned 0x00 on hardware 0000786B and 00005F31 (#14, #6), so the bootloader alone does not decide. Updating the I-Step does not fix this. Flashing HU_MGU to another software level with E-Sys is untested and has its own risk.");
            return ExitError;
        }

        private int KeyUnreadableFinish(string? identity)
        {
            string folder = !string.IsNullOrEmpty(identity) ? Path.GetDirectoryName(identity) ?? "" : "(data\\enrollments\\<VIN>)";
            L("NOT a unit problem (issue #33): debug mode is ON and port 22 is OPEN, but the OpenSSH client on THIS PC could not READ the private key file, so it offered no key. The \"Permission denied (publickey)\" you see is a side effect of that - the MGU did not reject anything, and your unit is almost certainly already rooted.");
            L("  To connect, do ONE of these:");
            L("    1. Easiest - use PuTTY or WinSCP with the .ppk key in " + folder + " (PuTTY does not apply the strict file-permission check).");
            L("    2. Or fix the key file ACL and connect by hand:");
            L("         icacls \"" + identity + "\" /inheritance:r /grant:r \"%USERNAME%:F\"");
            L("         ssh -i \"" + identity + "\" root@" + (string.IsNullOrEmpty(_mguIp) ? "<MGU-IP>" : _mguIp));
            return ExitError;
        }

        /// <summary>Python str.splitlines(): no empty last item after a final line break, empty lines inside kept.</summary>
        public static List<string> SplitLines(string text)
        {
            var lines = new List<string>();
            var sb = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\r' || ch == '\n' || ch == '\v' || ch == '\f' || ch == '\x1c' || ch == '\x1d' || ch == '\x1e' || ch == '\x85' || ch == '\u2028' || ch == '\u2029')
                {
                    lines.Add(sb.ToString());
                    sb.Clear();
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
            if (sb.Length > 0)
            {
                lines.Add(sb.ToString());
            }
            return lines;
        }

        /// <summary>Python bytes.decode('ascii', 'replace').</summary>
        public static string AsciiReplace(byte[] data)
        {
            var sb = new StringBuilder(data.Length);
            foreach (byte b in data)
            {
                sb.Append(b < 0x80 ? (char)b : '\uFFFD');
            }
            return sb.ToString();
        }

        private static string ArchLabel(string arch)
        {
            return arch == FlashData.Id7 ? "MGU ID7 (BDC2/BDC3)" : arch;
        }

        private int Flash()
        {
            if (string.IsNullOrEmpty(_args.Vin))
            {
                throw new ToolExit("--vin is required for flash (it is written to the MGU with 2E F1 90, so it must match the car).");
            }
            _vin = _args.Vin;
            Connect();
            LogBattery();
            LogBootloader();
            if (!string.IsNullOrEmpty(_mguIp))
            {
                Probe(_mguIp);
            }
            L("Flash mode: writing the " + ArchLabel(_args.Arch) + " debug image.");
            DoFlash(false);
            return AfterEnroll("DONE: MGU flashed + SSH enabled - connect with root + ",
                "FAILED: the flash and enrollment completed and port 22 is open, but SSH login as root was REJECTED (publickey denied), so SSH is NOT usable. The key written to {0} is the one the unit refused. See issue #2: on some software levels the unit does not trust this key, and note the flash still clears the CAFD coding - restore it from backup.",
                true);
        }

        private int FixKey()
        {
            if (string.IsNullOrEmpty(_args.Vin))
            {
                throw new ToolExit("--vin is required for fix-key (it is written to the MGU with 2E F1 90, so it must match the car).");
            }
            _vin = _args.Vin;
            string label = ArchLabel(_args.Arch);
            Connect();
            if (!string.IsNullOrEmpty(_mguIp))
            {
                Probe(_mguIp);
            }
            L("Fix-key mode: re-flash the " + label + " debug image with our root key in the unsigned region (replaces the stock authorized_keys.root).");
            L("NOTE: experimental. It rides on the proven flash sequence and only changes the bytes of the one unsigned region, so the realistic worst case is that the key does not persist - not a brick. Like any flash it clears CAFD coding; restore it from your backup afterwards.");
            DoFlash(true);
            return AfterEnroll("DONE: MGU flashed with our key + SSH enabled - connect with root + ",
                "FAILED: the key-flash and enrollment completed and port 22 is open, but SSH login as root was still REJECTED. On software levels where the unsigned region does not persist, the key was not written - capture a fresh flash journal so we can confirm what the unit did. The key written locally for you is {0}.",
                false);
        }

        /// <summary>authorized_keys.root content for fix-key: the public line of the baked root key (asset 05) + newline.</summary>
        private static byte[] LoginKeyFileBytes()
        {
            return Encoding.ASCII.GetBytes(Identity.FromPem(Assets.Raw(5)).AuthorizedKey() + "\n");
        }

        /// <summary>
        /// Puts the MGU in the programming session by replaying the proven flash preamble up to 10 02 and stopping there:
        /// no SecurityAccess, no flash write, no VIN (upstream b1fca08).
        /// </summary>
        private int EnterProg()
        {
            Connect();
            Contract c = FlashData.Contracts[_args.Arch];
            byte[] material = Assets.Raw(c.Asset);
            string vin = _args.Vin ?? _vin ?? "WBA00000000000000";
            FlashData data = FlashData.Build(_args.Arch, vin, material);
            int progIndex = data.Frames.FindIndex(f => f.Payload.Length == 2 && f.Payload[0] == 0x10 && f.Payload[1] == 0x02);
            if (progIndex < 0)
            {
                throw new FlashError("No programming-session (10 02) frame found in the " + _args.Arch + " contract.");
            }
            L("Entering programming mode via the proven " + data.Label + " preamble (frames 1-" + (progIndex + 1) + ": extended session, DTC off, "
                + "communication control, programming-precondition routines, ECU reset, readiness wait, then 10 02). No flash write, no SecurityAccess "
                + "and no VIN are sent - it stops the moment the programming session is entered.");
            var engine = new FlashEngine(_client!, null, () => (_svk != null && _svk.IsSupportedMgu) || _args.Force);
            string? lastLine = null;
            void progress(int human, int count, int percent, int part, string kind, string text)
            {
                string line = "Frame " + human + "/" + count + "; " + kind + "; " + text;
                if (lastLine != line)
                {
                    L(line);
                    lastLine = line;
                }
            }
            FlashResult result = engine.Run(data, progress, progIndex);
            L(result.Summary());
            L("The MGU is now in the programming session (blue programming screen). With no further traffic it falls back to normal after a few "
                + "seconds; to leave it and reboot to normal operation now, run \"exit-prog\".");
            return ExitOk;
        }

        /// <summary>Leaves programming mode the way the flash tail does and reboots the unit (upstream b1fca08).</summary>
        private int ExitProg()
        {
            Connect();
            L("Leaving programming mode the way the flash tail does: deactivate programming (31 01 0F 0C 00), finish-programming routine "
                + "(31 01 10 0F), then ECU reset (11 01)...");
            Dictionary<string, string> status = Diag.ExitProgramming(_client!);
            L("Programming mode off: " + status["prog_mode_off"] + " | finish: " + status["finish"] + " | ECU reset: " + status["reset"]);
            L("The MGU reboots into normal operation; give it about 30 s to come back, then run \"check\" to confirm it is off the blue screen. "
                + "If it is still on the blue screen, the flash stopped after the software was erased: exit-prog cannot fix that, the software has to be "
                + "written again with E-Sys.");
            return ExitOk;
        }

        private void DoFlash(bool addKey)
        {
            Contract c = FlashData.Contracts[_args.Arch];
            byte[] material = Assets.Raw(c.Asset);
            var operands = new SecurityOperands(Assets.Raw(7));
            FlashData data = FlashData.Build(_args.Arch, _args.Vin, material);
            if (addKey)
            {
                byte[] keybytes = LoginKeyFileBytes();
                (int rd, List<int> xf, int regionBytes) = data.PatchRegionFile(SshKeyPath, keybytes);
                L("Fix-key: the unsigned debug region (" + regionBytes + " B, frames " + string.Join("/", xf.Select(i => (i + 1).ToString())) + ") now carries "
                    + SshKeyPath + " (" + keybytes.Length + " B) instead of debugCA - the rest of the contract is byte-identical.");
            }
            L("Flash contract: " + data.Label + " - frames: " + data.Frames.Count + " | transfer parts: " + data.Parts.Count + " | TransferData bytes: " + data.TransferBytes);
            var engine = new FlashEngine(_client!, operands, () => (_svk != null && _svk.IsSupportedMgu) || _args.Force);
            string? lastLine = null;
            void progress(int human, int count, int percent, int part, string kind, string text)
            {
                string line = "Frame " + human + "/" + count + "; " + percent + "%; transfer part " + part + "; " + kind + "; " + text;
                if (lastLine != line)
                {
                    L(line);
                    lastLine = line;
                }
            }
            FlashResult result = engine.Run(data, progress);
            L(result.Summary());
            L("Waiting for the MGU to finish restarting before enrolling (" + _args.RestartWait + " s)...");
            Thread.Sleep(_args.RestartWait * 1000);
            _client!.Close();
            Connect();
            _svk = Diag.ReadSvk(_client!);
            if (!_svk.IsSupportedMgu)
            {
                L("Warning: SVK gate no longer passes after flash.");
            }
        }

        private string DoEnroll()
        {
            RsaKeyPair enrollmentKey = RsaKeyPair.FromPemBytes(Assets.Raw(1), expectPkcs8: true);
            RsaKeyPair pmoKey = RsaKeyPair.FromPemBytes(Assets.Raw(4), expectPkcs8: false);
            int? lastStatus = null;
            string challenge = "";
            for (int cycle = 1; cycle < 6; cycle++)
            {
                (challenge, _) = Enroll.ReadChallenge(_client!);
                EnrolledCertificate certificate = Enroll.BuildCertificate(challenge, enrollmentKey, Assets.Raw(3), pmoKey);
                if (cycle == 1)
                {
                    L("Challenge identity: " + challenge);
                    L("Generated certificate: " + certificate.Der.Length + " bytes DER / " + certificate.Pem.Length + " bytes PEM");
                }
                lastStatus = Enroll.InstallCertificate(_client!, certificate, Assets.Raw(3));
                bool readbackOk = Enroll.ReadbackCertificateAddress(_client!);
                if (lastStatus == Enroll.RoutineStatusOk)
                {
                    if (readbackOk)
                    {
                        L("Enroll cycle " + cycle + "/5: A0 FD status 0x00 (debug mode activated), 172A readback accepted.");
                    }
                    else
                    {
                        L("Enroll cycle " + cycle + "/5: A0 FD status 0x00 (debug mode activated); the 172A readback stayed busy (NRC 0x21) after resends. That is a transient readback hiccup, not an activation failure - debug/SSH is already up, so continuing and writing the keys.");
                    }
                }
                else
                {
                    L("Enroll cycle " + cycle + "/5: WARNING - A0 FD returned status 0x" + lastStatus.Value.ToString("X2") + ", NOT 0x00. The unit accepted the certificate but REJECTED activating debug mode, so SSH will not come up.");
                }
                if (cycle < 5)
                {
                    Thread.Sleep(200);
                }
            }
            _debugActivated = lastStatus == Enroll.RoutineStatusOk;
            if (!_debugActivated)
            {
                L("Enrollment did NOT activate debug mode: the A0 FD routine returned status 0x" + (lastStatus ?? 0xFF).ToString("X2")
                    + " on every cycle (expected 0x00). The certificate itself was accepted, so this is not a key or certificate problem - the unit declined to turn debug mode on. SSH (port 22) stays closed until A0 FD returns 0x00.");
            }
            _lastChallenge = challenge;
            string directory = Identity.EnrollmentDir(_vin);
            Identity baked = Identity.FromPem(Assets.Raw(5), "mgu-root@" + (_vin ?? "unit"));
            string existing = Path.Combine(directory, "id_rsa.pkcs1.pem");
            if (File.Exists(existing))
            {
                try
                {
                    Identity cur = Identity.FromPem(File.ReadAllBytes(existing));
                    if (cur.Fingerprints().sha256 != baked.Fingerprints().sha256)
                    {
                        _identityIsBaked = false;
                        L("Using the saved per-car key for this unit (" + cur.Fingerprints().sha256 + ").");
                        return existing;
                    }
                }
                catch (Exception)
                {
                    // not a usable key: the baked one is written
                }
            }
            return WriteBakedIdentity(baked);
        }

        private string WriteBakedIdentity(Identity? baked = null)
        {
            baked ??= Identity.FromPem(Assets.Raw(5), "mgu-root@" + (_vin ?? "unit"));
            _identityIsBaked = true;
            string directory = Identity.EnrollmentDir(_vin);
            string existing = Path.Combine(directory, "id_rsa.pkcs1.pem");
            if (File.Exists(existing))
            {
                try
                {
                    Identity cur = Identity.FromPem(File.ReadAllBytes(existing));
                    if (cur.Fingerprints().sha256 != baked.Fingerprints().sha256)
                    {
                        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                        string backup = Path.Combine(directory, "previous-key-" + stamp);
                        Directory.CreateDirectory(backup);
                        foreach (string f in Directory.GetFiles(directory))
                        {
                            File.Copy(f, Path.Combine(backup, Path.GetFileName(f)), true);
                        }
                        L("Saved the previous key (" + cur.Fingerprints().sha256 + ") to " + backup + " before refreshing.");
                    }
                }
                catch (Exception)
                {
                    // nothing saved: the refresh goes on
                }
            }
            (string sha, string md5) = baked.Fingerprints();
            var meta = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["vin"] = _vin,
                ["arch"] = _args.Arch,
                ["mgu_ip"] = _mguIp,
                ["created_utc"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                ["challenge"] = _lastChallenge,
                ["fingerprints"] = new SortedDictionary<string, string> { ["md5"] = md5, ["sha256"] = sha },
                ["note"] = "This is the root SSH key baked into the flashed debug image - the key the unit authorises for root login (shared across units flashed with this image).",
            };
            Dictionary<string, string> paths = baked.Write(directory, meta);
            WriteConnectInfo(directory, baked, paths);
            L("Root SSH key (in all formats) and connect.txt written:");
            foreach (string line in baked.Describe(paths).Split('\n'))
            {
                L("  " + line);
            }
            return paths["id_rsa.pkcs1.pem"];
        }

        private void WriteConnectInfo(string directory, Identity ident, Dictionary<string, string> paths)
        {
            string host = !string.IsNullOrEmpty(_mguIp) ? _mguIp : "<MGU IP - run \"Connect car\" to find it>";
            string key = paths.TryGetValue("id_rsa", out string? k) ? k : Path.Combine(directory, "id_rsa");
            string ppk = paths.TryGetValue("id_rsa.ppk", out string? pp) ? pp : Path.Combine(directory, "id_rsa.ppk");
            string text = ("MGU iDrive SSH - connection info\n"
                + "================================\n"
                + "VIN:        " + (string.IsNullOrEmpty(_vin) ? "unknown" : _vin.ToUpperInvariant()) + "\n"
                + "Host (IP):  " + host + "\n"
                + "Port:       22\n"
                + "User:       root\n"
                + "Key:        " + key + "\n"
                + "PuTTY key:  " + ppk + "\n"
                + "Fingerprint:" + ident.Fingerprints().sha256 + "\n\n"
                + "Connect (OpenSSH / WSL / macOS / Linux):\n"
                + "    ssh -i \"" + key + "\" root@" + host + "\n\n"
                + "PuTTY / WinSCP: use " + ppk + " as the private key, host " + host + ", user root.\n").Replace("\n", "\r\n");
            string path = Path.Combine(directory, "connect.txt");
            try
            {
                File.WriteAllText(path, text, new UTF8Encoding(false));
                L("Connection info (MGU IP + ssh command) saved to " + path);
                if (!string.IsNullOrEmpty(_mguIp))
                {
                    L("  Connect with: ssh -i \"" + key + "\" root@" + _mguIp);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                L("Could not write connect.txt: " + e.Message);
            }
        }
    }
}
