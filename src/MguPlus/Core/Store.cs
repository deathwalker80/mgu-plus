using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace MguPlus.Core
{
    public sealed class StoreError : Exception
    {
        public StoreError(string message) : base(message)
        {
        }
    }

    /// <summary>One component of mgu-store's catalog, with what the head unit has.</summary>
    public sealed class StoreRow
    {
        public string Id { get; set; } = "";
        public string? Kind { get; set; }
        public string? Latest { get; set; }
        public bool Optional { get; set; }
        public List<string>? Hmi { get; set; }
        public Dictionary<string, string> Titles { get; set; } = new Dictionary<string, string>();
        public string? Installed { get; set; }
        public string? State { get; set; }

        public StoreRow Copy()
        {
            return (StoreRow)MemberwiseClone();
        }
    }

    public sealed class StoreInstalled
    {
        public string? Hmi { get; set; }
        public string? Firmware { get; set; }
        public string? Deploy { get; set; }
        public Dictionary<string, string> Components { get; set; } = new Dictionary<string, string>();
        public List<string> PendingReboot { get; set; } = new List<string>();

        /// <summary>What else the head unit's status says, as log lines.</summary>
        public List<string> Notes { get; set; } = new List<string>();
    }

    public sealed class StoreSummary
    {
        public bool Installed { get; set; }
        public string? Store { get; set; }
        public int Updates { get; set; }
        public int Missing { get; set; }
    }

    /// <summary>
    /// mgu-store (github.com/robertnisipeanu/mgu-store) on a rooted MGU (mgu7/store.py, ported 1:1): its own
    /// installer from the "installer" release, checked against that release's SHA256SUMS before it runs, the
    /// "catalog" release for the newest versions, the deploy tool on the unit for the installed ones.
    /// </summary>
    public static class Store
    {
        public const string InstallerBase = "https://github.com/robertnisipeanu/mgu-store/releases/download/installer";
        public const string CatalogUrl = "https://github.com/robertnisipeanu/mgu-store/releases/download/catalog/catalog.json";
        public const string UserAgent = "MGU-Plus";
        public const string HotspotIp = "172.16.222.97";
        public const string Deploy = "/var/opt/mgu-deploy/mgu-deploy.sh";
        /// <summary>Run as root, a plain status also repairs things on the unit; --read-only (deploy tool 0.8.10 and later) changes
        /// nothing. With an older deploy tool a line "plain" comes before the answer.</summary>
        public static readonly string StatusCmd = "if [ ! -e " + Deploy + " ]; then echo absent; else h=$(sh " + Deploy + " help 2>/dev/null); o=; "
            + "case \"$h\" in *--read-only*) o=--read-only;; *) echo plain;; esac; "
            + "case \"$h\" in *--no-journal*) o=\"$o --no-journal\";; esac; "
            + "sh " + Deploy + " status $o --json 2>/dev/null | tail -n 1; fi";

        public const string RowCurrent = "current";
        public const string RowUpdate = "update";
        public const string RowMissing = "missing";
        public const string RowNewer = "newer";
        public const string RowOther = "other";

        public const int ExitDone = 0;
        public const int ExitFailed = 1;

        /// <summary>Free space the Store needs on the system partition (/): the installer keeps the old package while it writes the
        /// new one, plus a 5 MiB reserve; about 10 MiB in all (mgu-store #499). Read only, checked before installing.</summary>
        public const string SystemFreeCmd = "df -Pk / 2>/dev/null | tail -n 1";
        public const long SystemMinKb = 10240;

        /// <summary>What an app install leaves free on the data partition (deploy tool 0.8.50's changelog).</summary>
        public const long DataMinMb = 512;
        public const int ExitRefused = 2;
        public const int ExitRestartNeeded = 10;

        public const string LineRestart = "Restart the head unit to finish setup.";
        public const string LineDone = "Setup is done";
        public const string LineCoding = "The head unit's coding is missing";

        public const string Restart = "set -f; L=/var/opt/mgu-deploy/lock; B=; { read B _ < /proc/sys/kernel/random/boot_id; } 2>/dev/null || :; "
            + "P=; I=; { read P I _ < $L; } 2>/dev/null || :; "
            + "if [ x$B != x ] && [ x$I = x$B ]; then case $P in ''|*[!0-9]*) ;; *) kill -0 $P 2>/dev/null && exit 3;; esac; fi; "
            + "R=/var/opt/mgu-deploy/restart-requested; "
            + "[ -d /var/opt/mgu-deploy ] && [ x$B != x ] && echo $B > $R.tmp.$$ && mv -f $R.tmp.$$ $R; "
            + "/usr/bin/nsm_control --requestRestart 7 --normal 2>&1";

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var h = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            h.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            return h;
        }

        public static string AssetName(string? system = null, string? machine = null)
        {
            string sys = (system ?? (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "darwin" : "linux")).ToLowerInvariant();
            string mach = (machine ?? (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : RuntimeInformation.OSArchitecture == Architecture.X64 ? "amd64" : RuntimeInformation.OSArchitecture.ToString())).ToLowerInvariant();
            var cpus = new Dictionary<string, string> { ["amd64"] = "x64", ["x86_64"] = "x64", ["x64"] = "x64", ["arm64"] = "arm64", ["aarch64"] = "arm64" };
            var oss = new Dictionary<string, string> { ["windows"] = "windows", ["linux"] = "linux", ["darwin"] = "macos" };
            if (!cpus.TryGetValue(mach, out string? cpu) || !oss.TryGetValue(sys, out string? os))
            {
                throw new StoreError("no mgu-store installer for " + sys + " " + mach);
            }
            return "mgu-install-" + os + "-" + cpu + (os == "windows" ? ".exe" : "") + ".gz";
        }

        public static Dictionary<string, string> ParseSums(string text)
        {
            var sums = new Dictionary<string, string>();
            foreach (string line in text.Split('\n'))
            {
                string[] fields = line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 2 && fields[0].Length == 64)
                {
                    sums[fields[1].Trim().TrimStart('*')] = fields[0].ToLowerInvariant();
                }
            }
            return sums;
        }

        private static void Download(string url, string dest, int timeoutSeconds = 60)
        {
            string part = dest + ".part";
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                using HttpResponseMessage resp = Http.GetAsync(url, cts.Token).GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode)
                {
                    throw new StoreError("could not download " + url + ": HTTP Error " + (int)resp.StatusCode + ": " + resp.ReasonPhrase);
                }
                using (FileStream f = File.Create(part))
                {
                    resp.Content.ReadAsStream().CopyTo(f);
                }
                File.Move(part, dest, true);
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException || e is IOException || e is UnauthorizedAccessException)
            {
                try
                {
                    File.Delete(part);
                }
                catch (IOException)
                {
                    // nothing left
                }
                throw new StoreError("could not download " + url + ": " + e.Message);
            }
        }

        /// <summary>Downloads and verifies the installer; returns the executable's path (offline: the copy kept).</summary>
        public static string EnsureInstaller(Action<string> log, string? folder = null, string? name = null)
        {
            folder ??= AppPaths.Store;
            name ??= AssetName();
            Directory.CreateDirectory(folder);
            string sumsPath = Path.Combine(folder, "SHA256SUMS");
            string gzPath = Path.Combine(folder, name);
            string exePath = Path.Combine(folder, name.Substring(0, name.Length - 3));
            bool online = true;
            log("Downloading the mgu-store installer from its release...");
            try
            {
                Download(InstallerBase + "/SHA256SUMS", sumsPath + ".new");
            }
            catch (StoreError e)
            {
                online = false;
                log("Could not reach the installer release: " + e.Message);
                if (!(File.Exists(sumsPath) && File.Exists(gzPath)))
                {
                    throw new StoreError("no internet and no copy of the installer from an earlier run; connect this computer to the internet (Wi-Fi) and try again");
                }
                log("Using the copy of the installer downloaded earlier.");
            }
            if (online)
            {
                File.Move(sumsPath + ".new", sumsPath, true);
            }
            string? want = ParseSums(File.ReadAllText(sumsPath, Encoding.UTF8)).TryGetValue(name, out string? w) ? w : null;
            if (string.IsNullOrEmpty(want))
            {
                throw new StoreError("SHA256SUMS lists no " + name);
            }
            if (!(File.Exists(gzPath) && Hash.Sha256File(gzPath) == want))
            {
                if (!online)
                {
                    throw new StoreError("the installer kept from an earlier run does not match its SHA256SUMS; connect this computer to the internet and try again");
                }
                Download(InstallerBase + "/" + name, gzPath);
            }
            string got = Hash.Sha256File(gzPath);
            if (got != want)
            {
                try
                {
                    File.Delete(gzPath);
                }
                catch (IOException)
                {
                    // left
                }
                throw new StoreError(name + " does not match SHA256SUMS (sha256 " + got + ", expected " + want + "); nothing was run. Try again in a minute");
            }
            log("Installer verified (sha256 " + got + ").");
            try
            {
                using (FileStream src = File.OpenRead(gzPath))
                using (var gz = new GZipStream(src, CompressionMode.Decompress))
                using (FileStream outp = File.Create(exePath + ".part"))
                {
                    gz.CopyTo(outp);
                }
                File.Move(exePath + ".part", exePath, true);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(exePath, (UnixFileMode)0x1ED);
                }
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
            {
                throw new StoreError("could not unpack the installer: " + e.Message);
            }
            return exePath;
        }

        public static int Classify(int rc, List<string> lines)
        {
            string text = string.Join("\n", lines);
            if (rc == 2)
            {
                return ExitRefused;
            }
            if (rc != 0)
            {
                return ExitFailed;
            }
            if (text.Contains(LineRestart))
            {
                return ExitRestartNeeded;
            }
            return ExitDone;
        }

        /// <summary>The SSH banner the host serves, or null: a cheap "is the head unit there".</summary>
        public static string? SshBanner(string host, int port = 22, double timeoutSeconds = 3.0)
        {
            try
            {
                using var c = new TcpClient();
                if (!c.ConnectAsync(host, port).Wait(TimeSpan.FromSeconds(timeoutSeconds)) || !c.Connected)
                {
                    return null;
                }
                NetworkStream s = c.GetStream();
                s.ReadTimeout = (int)(timeoutSeconds * 1000);
                var buf = new byte[255];
                int n = s.Read(buf, 0, buf.Length);
                string line = Encoding.Latin1.GetString(buf, 0, n).Split('\n')[0].Trim();
                return line.StartsWith("SSH-", StringComparison.Ordinal) ? line : null;
            }
            catch (Exception e) when (e is SocketException || e is IOException || e is AggregateException || e is ObjectDisposedException)
            {
                return null;
            }
        }

        /// <summary>Runs the installer's command (first-install, uninstall); its output goes to the log line by line.</summary>
        public static (int rc, List<string> lines) RunInstaller(string exe, string host, string keyPath, Action<string> log, IEnumerable<string>? extra = null, string command = "first-install")
        {
            var lines = new List<string>();
            string key = SshCli.PrepareKey(keyPath, out bool temp);
            string known = SshCli.EmptyKnownHosts();
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                foreach (string a in new[] { command, "--identity", key, "--host", host, "--no-restart-prompt", "--ssh-opt", "UserKnownHostsFile=" + known, "--ssh-opt", "GlobalKnownHostsFile=" + known })
                {
                    psi.ArgumentList.Add(a);
                }
                foreach (string a in extra ?? Array.Empty<string>())
                {
                    psi.ArgumentList.Add(a);
                }
                psi.Environment.Remove("CI");
                // mgu-install keeps a log of every run (mgu-store 031e0c0): next to this tool's logs, not in %LOCALAPPDATA%\mgu-store
                psi.Environment["MGU_INSTALL_LOG_DIR"] = Path.Combine(AppPaths.Logs, "mgu-store");
                Process p;
                try
                {
                    p = Process.Start(psi) ?? throw new StoreError("could not start the installer");
                }
                catch (Win32Exception e)
                {
                    throw new StoreError("could not start the installer: " + e.Message);
                }
                using (p)
                {
                    p.StandardInput.Close();
                    var gate = new object();
                    void pump(StreamReader r)
                    {
                        string? line;
                        while ((line = r.ReadLine()) != null)
                        {
                            string l = line.TrimEnd('\r', '\n');
                            lock (gate)
                            {
                                lines.Add(l);
                            }
                            if (l.Trim().Length > 0)
                            {
                                log(l);
                            }
                        }
                    }
                    Task t1 = Task.Run(() => pump(p.StandardOutput));
                    Task t2 = Task.Run(() => pump(p.StandardError));
                    p.WaitForExit();
                    Task.WaitAll(t1, t2);
                    return (p.ExitCode, lines);
                }
            }
            finally
            {
                if (temp)
                {
                    SshCli.TryDelete(key);
                }
                SshCli.TryDelete(known);
            }
        }

        /// <summary>Free space on the head unit's system partition (/) in KB, read with df. (kb, null) or (null, reason).</summary>
        public static (long? kb, string? why) SystemFreeKb(string host, string keyPath)
        {
            SshResult r = SshCli.Run(host, keyPath, SystemFreeCmd, 30);
            if (r.Rc != 0)
            {
                return (null, r.Err.Trim().Length > 0 ? r.Err.Trim() : "exit " + r.Rc);
            }
            string[] fields = r.Out.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[3].Length == 0 || !fields[3].All(c => c >= '0' && c <= '9') || !long.TryParse(fields[3], out long kb))
            {
                return (null, "unreadable df output");
            }
            return (kb, null);
        }

        /// <summary>Logs the free space on / and warns below SystemMinKb. Never stops the install: the installer decides.</summary>
        public static void CheckSystemSpace(string host, string keyPath, Action<string> log)
        {
            (long? kb, string? why) = SystemFreeKb(host, keyPath);
            if (kb == null)
            {
                log("Free space on the system partition (/) not read: " + why);
            }
            else if (kb.Value < SystemMinKb)
            {
                log("WARNING: the head unit's system partition (/) has only " + (kb.Value / 1024) + " MB free; the Store needs about 10 MB there "
                    + "(mgu-store #499). If the install stops for lack of space, that is the reason.");
            }
            else
            {
                log("System partition (/): " + (kb.Value / 1024) + " MB free.");
            }
        }

        public static int Install(string host, string keyPath, Action<string> log, IEnumerable<string>? extra = null)
        {
            if (!SshCli.Available())
            {
                log("OpenSSH client (ssh) not found on PATH; cannot verify the login. Install the Windows OpenSSH client or add ssh to PATH.");
                return ExitFailed;
            }
            CheckSystemSpace(host, keyPath, log);
            int rc;
            List<string> lines;
            try
            {
                string exe = EnsureInstaller(log);
                log("Installing the Store on the head unit (keep the car awake and on stable power)...");
                (rc, lines) = RunInstaller(exe, host, keyPath, log, extra);
            }
            catch (StoreError e)
            {
                log("Store install failed: " + e.Message);
                return ExitFailed;
            }
            int result = Classify(rc, lines);
            if (result == ExitDone)
            {
                log("DONE: the Store is installed. Its tile is among the car's apps.");
            }
            else if (result == ExitRestartNeeded)
            {
                log("DONE: the Store is installed. Restart the head unit to finish.");
            }
            else if (result == ExitRefused && lines.Any(l => l.Contains(LineCoding)))
            {
                log("STOPPED: the head unit's coding is missing (normal after a flash). Restore it (Coding > Restore, or E-Sys: the backup's CAFD, then the .ncd file), switch the ignition off and on again, then press Install Store again.");
            }
            else if (result == ExitRefused)
            {
                log("STOPPED: the installer refused to install (exit 2); see its message above.");
            }
            else
            {
                log("Store install failed (installer exit " + rc + "); see its messages above.");
            }
            return result;
        }

        /// <summary>The published catalog (kept in data\mgu-store: without internet the last copy). (catalog, online).</summary>
        public static (JsonObject catalog, bool online) FetchCatalog(Action<string> log, string? folder = null)
        {
            folder ??= AppPaths.Store;
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "catalog.json");
            bool online = true;
            try
            {
                Download(CatalogUrl, path + ".new", 30);
                JsonNode.Parse(File.ReadAllText(path + ".new", Encoding.UTF8));
                File.Move(path + ".new", path, true);
            }
            catch (Exception e) when (e is StoreError || e is JsonException)
            {
                online = false;
                try
                {
                    File.Delete(path + ".new");
                }
                catch (IOException)
                {
                    // nothing left
                }
                log("Could not read the latest Store versions: " + e.Message);
                if (!File.Exists(path))
                {
                    throw new StoreError("no internet and no list of versions from an earlier check");
                }
                log("Showing the versions from the last check.");
            }
            JsonObject? catalog;
            try
            {
                catalog = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            }
            catch (Exception e) when (e is IOException || e is JsonException)
            {
                throw new StoreError("the list of versions is not readable: " + e.Message);
            }
            if (catalog == null || catalog["components"] is not JsonArray)
            {
                throw new StoreError("the list of versions has no components");
            }
            return (catalog, online);
        }

        private static string? S(JsonNode? n)
        {
            return n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        }

        public static List<StoreRow> CatalogRows(JsonObject catalog)
        {
            var rows = new List<StoreRow>();
            foreach (JsonNode? n in (catalog["components"] as JsonArray) ?? new JsonArray())
            {
                if (n is not JsonObject c || string.IsNullOrEmpty(S(c["id"])) || string.IsNullOrEmpty(S(c["version"])))
                {
                    continue;
                }
                string id = S(c["id"])!;
                var titles = new Dictionary<string, string> { ["en"] = !string.IsNullOrEmpty(S(c["title"])) ? S(c["title"])! : id };
                if (c["texts"] is JsonObject texts)
                {
                    foreach (KeyValuePair<string, JsonNode?> kv in texts)
                    {
                        if (kv.Value is JsonObject t && !string.IsNullOrEmpty(S(t["title"])))
                        {
                            titles[kv.Key] = S(t["title"])!;
                        }
                    }
                }
                List<string>? hmi = null;
                if (c["mguHmi"] is JsonArray ha && ha.Count > 0)
                {
                    hmi = ha.Select(x => S(x) ?? "").ToList();
                }
                rows.Add(new StoreRow
                {
                    Id = id,
                    Kind = !string.IsNullOrEmpty(S(c["kind"])) ? S(c["kind"]) : "tool",
                    Latest = S(c["version"]),
                    Optional = c["optional"] is JsonValue ov && ov.TryGetValue(out bool ob) && ob,
                    Hmi = hmi,
                    Titles = titles,
                });
            }
            return rows;
        }

        /// <summary>"0.9.33" -> (0, 9, 33); what follows the numbers is ignored.</summary>
        public static int[] ParseVersion(string? text)
        {
            string t = (text ?? "").Split('-', 2)[0].Split('+', 2)[0];
            var parts = new List<int>();
            foreach (string piece in t.Split('.'))
            {
                string digits = new string(piece.Where(char.IsDigit).ToArray());
                parts.Add(digits.Length > 0 && int.TryParse(digits, out int v) ? v : 0);
            }
            while (parts.Count < 3)
            {
                parts.Add(0);
            }
            return parts.ToArray();
        }

        public static int CompareVersions(int[] a, int[] b)
        {
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                if (a[i] != b[i])
                {
                    return a[i].CompareTo(b[i]);
                }
            }
            return a.Length.CompareTo(b.Length);
        }

        /// <summary>What the deploy tool on the unit reports; null when the Store was never installed.</summary>
        public static StoreInstalled? ReadInstalled(string host, string keyPath)
        {
            SshResult r = SshCli.Run(host, keyPath, StatusCmd, 90);
            if (r.Rc != 0)
            {
                throw new StoreError("could not read the installed versions: " + (r.Err.Trim().Length > 0 ? r.Err.Trim() : "exit " + r.Rc));
            }
            return ParseInstalled(r.Out);
        }

        /// <summary>StatusCmd's output: null when the Store was never installed.</summary>
        public static StoreInstalled? ParseInstalled(string output)
        {
            List<string> lines = output.Trim().Split('\n').Select(l => l.Trim()).ToList();
            string last = lines[lines.Count - 1];
            if (last == "absent")
            {
                return null;
            }
            JsonObject? data;
            try
            {
                data = JsonNode.Parse(last) as JsonObject;
            }
            catch (JsonException)
            {
                data = null;
            }
            if (data == null)
            {
                throw new StoreError("the head unit returned no readable status");
            }
            var unit = data["unit"] as JsonObject ?? new JsonObject();
            var res = new StoreInstalled { Hmi = S(unit["hmi"]), Firmware = S(unit["firmware"]), Deploy = S(data["version"]) };
            foreach (JsonNode? n in (data["components"] as JsonArray) ?? new JsonArray())
            {
                if (n is JsonObject c && !string.IsNullOrEmpty(S(c["id"])))
                {
                    res.Components[S(c["id"])!] = !string.IsNullOrEmpty(S(c["version"])) ? S(c["version"])! : "?";
                }
            }
            res.PendingReboot = ((data["pending_reboot"] as JsonArray) ?? new JsonArray())
                .OfType<JsonObject>().Select(p => S(p["id"])).Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).Distinct().OrderBy(i => i, StringComparer.Ordinal).ToList();
            res.Notes = StatusNotes(data, !lines.Take(lines.Count - 1).Contains("plain"));
            return res;
        }

        /// <summary>Whole MB free in a storage entry of "status --json", null when it was not measured.</summary>
        private static long? FreeMb(JsonNode? volume)
        {
            return volume is JsonObject o && o["available"] is JsonValue v && v.TryGetValue(out long free) ? free / 1048576 : (long?)null;
        }

        private static string Text(JsonNode? node)
        {
            return node is JsonValue v && v.TryGetValue(out string? text) ? text ?? "" : "";
        }

        private static string InBrackets(string text)
        {
            return text.Length > 0 ? " (" + text + ")" : "";
        }

        /// <summary>What else the head unit's status says that is worth a line in the log.</summary>
        public static List<string> StatusNotes(JsonObject data, bool readOnly)
        {
            var notes = new List<string>();
            if (!readOnly)
            {
                notes.Add("NOTE: the deploy tool on this head unit is older than 0.8.10 and has no read-only status: "
                    + "this check may have repaired things, as the Store does at its start.");
            }
            long? mb = FreeMb(data["storage_system"]);
            if (mb != null)
            {
                notes.Add(mb < SystemMinKb / 1024
                    ? "WARNING: system partition (/): only " + mb + " MB free; the Store needs about 10 MB there to update."
                    : "System partition (/): " + mb + " MB free.");
            }
            mb = FreeMb(data["storage"]);
            if (mb != null)
            {
                notes.Add(mb < DataMinMb
                    ? "WARNING: data partition (/var/opt): only " + mb + " MB free; an app install must leave 512 MB there."
                    : "Data partition (/var/opt): " + mb + " MB free.");
            }
            if (data["safe_mode"] is JsonObject safe)
            {
                notes.Add("WARNING: safe mode is on" + InBrackets(Text(safe["reason"])) + ": the Store's tools do not start.");
            }
            foreach ((string key, string why) in new[] { ("lost_apps", "short"), ("lost_held", "why") })
            {
                foreach (JsonNode? n in (data[key] as JsonArray) ?? new JsonArray())
                {
                    if (n is JsonObject app && Text(app["id"]).Length > 0)
                    {
                        string version = Text(app["version"]);
                        string reason = Text(app[why]);
                        notes.Add("WARNING: the head unit lost the app " + Text(app["id"]) + " " + (version.Length > 0 ? version : "?")
                            + (key == "lost_held" ? "; it is not installed again automatically" : "")
                            + (reason.Length > 0 ? ": " + reason : "") + ".");
                    }
                }
            }
            if (data["fallback"] is JsonObject fallback && fallback["lost"] is JsonValue lost && lost.TryGetValue(out bool off) && off)
            {
                notes.Add("WARNING: the list that shows the Store's apps on iDrive 7 is off, so their tiles are missing. "
                    + "Restart the head unit: the Store turns it on again at its start (deploy tool 0.8.50 or later).");
            }
            if (data["wipe_guard"] is JsonObject guard && Text(guard["state"]).Length > 0)
            {
                notes.Add("iDrive 8 protection of the Store's apps after crashes: " + Text(guard["state"]) + InBrackets(Text(guard["reason"])) + ".");
            }
            return notes;
        }

        public static List<StoreRow> Compare(List<StoreRow> rows, StoreInstalled? installed)
        {
            Dictionary<string, string> comps = installed?.Components ?? new Dictionary<string, string>();
            string? hmi = installed?.Hmi;
            var outp = new List<StoreRow>();
            foreach (StoreRow r in rows)
            {
                if (!string.IsNullOrEmpty(hmi) && r.Hmi != null && r.Hmi.Count > 0 && !r.Hmi.Contains(hmi))
                {
                    continue;
                }
                string? have = comps.TryGetValue(r.Id, out string? h) ? h : null;
                string state;
                if (have == null)
                {
                    state = RowMissing;
                }
                else if (CompareVersions(ParseVersion(have), ParseVersion(r.Latest)) < 0)
                {
                    state = RowUpdate;
                }
                else if (CompareVersions(ParseVersion(have), ParseVersion(r.Latest)) > 0)
                {
                    state = RowNewer;
                }
                else
                {
                    state = RowCurrent;
                }
                StoreRow row = r.Copy();
                row.Installed = have;
                row.State = state;
                outp.Add(row);
            }
            var known = new HashSet<string>(rows.Select(r => r.Id));
            foreach (string cid in comps.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!known.Contains(cid))
                {
                    outp.Add(new StoreRow
                    {
                        Id = cid,
                        Kind = null,
                        Latest = null,
                        Optional = false,
                        Hmi = null,
                        Titles = new Dictionary<string, string> { ["en"] = cid },
                        Installed = comps[cid],
                        State = RowOther,
                    });
                }
            }
            return outp;
        }

        public static StoreSummary Summarize(List<StoreRow> rows, StoreInstalled? installed)
        {
            StoreRow? store = rows.FirstOrDefault(r => r.Id == "robertn_store");
            return new StoreSummary
            {
                Installed = installed != null,
                Store = store?.Installed,
                Updates = rows.Count(r => r.State == RowUpdate),
                Missing = rows.Count(r => r.State == RowMissing),
            };
        }

        public static int Uninstall(string host, string keyPath, Action<string> log)
        {
            if (!SshCli.Available())
            {
                log("OpenSSH client (ssh) not found on PATH; cannot verify the login. Install the Windows OpenSSH client or add ssh to PATH.");
                return ExitFailed;
            }
            int rc;
            List<string> lines;
            try
            {
                string exe = EnsureInstaller(log);
                log("Removing the Store from the head unit...");
                (rc, lines) = RunInstaller(exe, host, keyPath, log, new[] { "--yes" }, "uninstall");
            }
            catch (StoreError e)
            {
                log("Store removal failed: " + e.Message);
                return ExitFailed;
            }
            string text = string.Join("\n", lines);
            if (rc != 0)
            {
                log("Store removal not finished (installer exit " + rc + "); see its messages above.");
                return ExitFailed;
            }
            if (text.Contains("Restart the head unit to finish"))
            {
                log("DONE: the Store is removed. Restart the head unit to finish.");
                return ExitRestartNeeded;
            }
            log("DONE: the Store is removed from the head unit.");
            return ExitDone;
        }

        /// <summary>Restarts the head unit the way the Store does. 0 on success.</summary>
        public static int RestartUnit(string host, string keyPath, Action<string> log)
        {
            SshResult r = SshCli.Run(host, keyPath, Restart, 45);
            string? refused = null;
            int marker = r.Out.IndexOf("[Error.", StringComparison.Ordinal);
            if (marker >= 0)
            {
                refused = r.Out.Substring(marker + "[Error.".Length).Split(']', 2)[0].Trim();
            }
            if (r.Rc == 3)
            {
                log("An install is running on the head unit: restart it once it is done.");
                return 1;
            }
            if (r.Rc != 0 || refused != null)
            {
                log("The head unit did not take the restart: " + (!string.IsNullOrEmpty(refused) ? refused : r.Err.Trim().Length > 0 ? r.Err.Trim() : "exit " + r.Rc));
                return 1;
            }
            log("Restarting the head unit. The Store tile appears among the car's apps when it is back.");
            return 0;
        }
    }
}
