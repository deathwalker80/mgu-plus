using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MguPlus.Core
{
    /// <summary>Interface language: every visible text is written as T("italiano", "english").</summary>
    public static class L
    {
        public static bool English { get; set; }

        public static string T(string it, string en)
        {
            return English ? en : it;
        }

        /// <summary>First start: Italian on an Italian Windows, English everywhere else.</summary>
        public static string DefaultLanguage()
        {
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it" ? "it" : "en";
        }
    }

    public static class AppInfo
    {
        public const string Name = "MGU Plus";

        public static string Version
        {
            get
            {
                var a = Assembly.GetExecutingAssembly();
                var info = a.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                if (info != null && !string.IsNullOrEmpty(info.InformationalVersion))
                {
                    return info.InformationalVersion;
                }
                return a.GetName().Version?.ToString(3) ?? "?";
            }
        }

        public static string UserAgent
        {
            get { return "MGU-Plus/" + Version; }
        }
    }

    /// <summary>
    /// Folders on the PC: %LOCALAPPDATA%\MGU-Plus\data\..., with the same sub-folders the Python MGU Plus kept next
    /// to its exe (logs, preflight = coding backups, enrollments = SSH keys per car, mgu-store, diagnostica).
    /// </summary>
    public static class AppPaths
    {
        public static string Root
        {
            get
            {
                string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "MGU-Plus");
                Directory.CreateDirectory(p);
                return p;
            }
        }

        public static string Data
        {
            get
            {
                string p = Path.Combine(Root, "data");
                Directory.CreateDirectory(p);
                return p;
            }
        }

        public static string Sub(string name)
        {
            string p = Path.Combine(Data, name);
            Directory.CreateDirectory(p);
            return p;
        }

        public static string Logs { get { return Sub("logs"); } }
        public static string Preflight { get { return Sub("preflight"); } }
        public static string Enrollments { get { return Sub("enrollments"); } }
        public static string Store { get { return Sub("mgu-store"); } }
        public static string Diagnostics { get { return Sub("diagnostica"); } }
        public static string Downloads { get { return Sub("downloads"); } }
        public static string SettingsFile { get { return Path.Combine(Data, "settings.json"); } }
    }

    /// <summary>
    /// Complete log: one file per start in data\logs (the English text, every HSFZ frame included) and the window
    /// (the same lines in the chosen language, frames excluded).
    /// </summary>
    public static class Log
    {
        private static readonly object Gate = new object();
        private static string? _file;

        /// <summary>Raised for every line meant for the window: the English original (the window translates it).</summary>
        public static event Action<string>? Line;

        public static string FilePath
        {
            get
            {
                lock (Gate)
                {
                    if (_file == null)
                    {
                        _file = Path.Combine(AppPaths.Logs, "mgu-plus-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                    }
                    return _file;
                }
            }
        }

        /// <summary>A line for the window and the file.</summary>
        public static void Write(string text)
        {
            string clean = text.Replace("\r\n", "\n").Replace('\r', '\n');
            ToFile(clean);
            Line?.Invoke(clean);
        }

        /// <summary>A line only for the file (HSFZ frames): a run can always be diagnosed from the log on disk.</summary>
        public static void FileOnly(string text)
        {
            ToFile(text.Replace("\r\n", "\n").Replace('\r', '\n'));
        }

        private static void ToFile(string clean)
        {
            string stamp = "[" + DateTime.Now.ToString("HH:mm:ss") + "] ";
            var sb = new StringBuilder();
            foreach (string part in clean.Split('\n'))
            {
                sb.Append(stamp).Append(part).Append(Environment.NewLine);
            }
            lock (Gate)
            {
                try
                {
                    File.AppendAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
                }
                catch (IOException)
                {
                    // the window still gets the line
                }
            }
        }
    }

    public static class Hash
    {
        public static string Sha256(byte[] data)
        {
            return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        }

        public static string Sha256File(string path)
        {
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }
    }

    public static class Hex
    {
        /// <summary>"AA BB CC" upper case (Python bytes.hex(' ').upper()).</summary>
        public static string Spaced(byte[] data)
        {
            return BitConverter.ToString(data).Replace("-", " ");
        }

        /// <summary>"aabbcc" lower case (Python bytes.hex()).</summary>
        public static string Lower(byte[] data)
        {
            return Convert.ToHexString(data).ToLowerInvariant();
        }

        /// <summary>Python bytes.fromhex: spaces allowed between byte pairs.</summary>
        public static byte[] Parse(string text)
        {
            string s = text.Replace(" ", "");
            return Convert.FromHexString(s);
        }
    }

    public sealed class Settings
    {
        public string Language { get; set; } = "";
        public string Gateway { get; set; } = "auto";

        public static Settings Load()
        {
            try
            {
                if (File.Exists(AppPaths.SettingsFile))
                {
                    var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.SettingsFile));
                    if (s != null)
                    {
                        return s;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                Log.Write("settings.json not readable, using the initial values: " + ex.Message);
            }
            return new Settings();
        }

        public void Save()
        {
            var opt = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, opt), new UTF8Encoding(false));
        }
    }

    /// <summary>Error with a message meant for the user (already in the current language).</summary>
    public sealed class StepException : Exception
    {
        public StepException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// Files of the Python MGU Plus (1.x), kept in a "data" folder next to its exe: coding backups (preflight) and
    /// per-car SSH keys (enrollments). When MGU Plus 2 is started from that folder they are copied (never moved,
    /// never overwritten) into the data folder of this version.
    /// </summary>
    public static class LegacyImport
    {
        public static void Run()
        {
            try
            {
                string? exe = Environment.ProcessPath;
                if (exe == null)
                {
                    return;
                }
                string legacy = Path.Combine(Path.GetDirectoryName(exe) ?? "", "data");
                if (!Directory.Exists(legacy) || string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(AppPaths.Data), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                int copied = 0;
                foreach (string sub in new[] { "preflight", "enrollments" })
                {
                    string from = Path.Combine(legacy, sub);
                    if (Directory.Exists(from))
                    {
                        copied += CopyTree(from, AppPaths.Sub(sub));
                    }
                }
                if (copied > 0)
                {
                    Log.Write("Copied " + copied + " file(s) of MGU Plus 1.x (coding backups and SSH keys) from " + legacy + " to " + AppPaths.Data + ".");
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Write("Files of MGU Plus 1.x not copied: " + ex.Message);
            }
        }

        private static int CopyTree(string from, string to)
        {
            int n = 0;
            foreach (string dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
            }
            foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            {
                string dest = Path.Combine(to, Path.GetRelativePath(from, file));
                if (!File.Exists(dest))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, false);
                    n++;
                }
            }
            return n;
        }
    }

    /// <summary>The files of data/assets (keys, certificates, M7F1 operands, flash material), embedded in the exe.</summary>
    public static class Assets
    {
        private static readonly Dictionary<int, string> Files = new Dictionary<int, string>
        {
            [1] = "01_PRIVATE_KEY.pem",
            [3] = "03_CERTIFICATE.pem",
            [4] = "04_RSA_PRIVATE_KEY.pem",
            [5] = "05_SSH_ROOT_KEY.pem",
            [7] = "07_M7F1.bin",
            [13] = "13_HEXDUMP.txt",
            [14] = "14_HEXDUMP.txt",
            [15] = "15_HEXDUMP.txt",
        };

        private static readonly Dictionary<int, byte[]> Cache = new Dictionary<int, byte[]>();

        /// <summary>Folder used instead of the embedded copies (tests); null = embedded.</summary>
        public static string? Directory { get; set; }

        public static byte[] Raw(int id)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(id, out byte[]? b))
                {
                    return b;
                }
                string name = Files[id];
                byte[] data;
                if (Directory != null)
                {
                    data = File.ReadAllBytes(Path.Combine(Directory, name));
                }
                else
                {
                    using Stream s = typeof(Assets).Assembly.GetManifestResourceStream("assets/" + name)
                        ?? throw new FileNotFoundException("embedded asset " + name);
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    data = ms.ToArray();
                }
                Cache[id] = data;
                return data;
            }
        }

        /// <summary>Another embedded file (sshd-always-on.sh, locales/it.json, logo).</summary>
        public static byte[]? Resource(string name)
        {
            using Stream? s = typeof(Assets).Assembly.GetManifestResourceStream(name);
            if (s == null)
            {
                return null;
            }
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
    }
}
