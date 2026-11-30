using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MguPlus.Core
{
    public sealed class SshResult
    {
        public int Rc { get; set; }
        public string Out { get; set; } = "";
        public string Err { get; set; } = "";
    }

    public sealed class LoginProbe
    {
        public bool Connected { get; set; }
        public string Output { get; set; } = "";
        public int Rc { get; set; }
        public string Error { get; set; } = "";
        public bool KeyUnreadable { get; set; }
    }

    /// <summary>
    /// The head unit through the system OpenSSH client (mgu7/sshcli.py): key copied to a temporary file locked to
    /// this user, host keys in a fresh empty temporary file per call (the unit changes its host key at every flash),
    /// batch mode, publickey only.
    /// </summary>
    public static class SshCli
    {
        public const string User = "root";
        public const int Port = 22;

        private static readonly string[] CommonOpts =
        {
            "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=no",
            "-o", "CheckHostIP=no",
            "-o", "IdentitiesOnly=yes",
            "-o", "PreferredAuthentications=publickey",
            "-o", "ConnectTimeout=15",
            "-o", "ServerAliveInterval=10",
            "-o", "ServerAliveCountMax=3",
            "-o", "LogLevel=ERROR",
        };

        private static string? _sid;

        /// <summary>ssh.exe on PATH, else the Windows OpenSSH client in System32\OpenSSH; null when there is none.</summary>
        public static string? SshBinary()
        {
            var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(d => d.Length > 0).ToList();
            string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (sys.Length > 0)
            {
                dirs.Add(Path.Combine(sys, "OpenSSH"));
            }
            foreach (string d in dirs)
            {
                foreach (string name in OperatingSystem.IsWindows() ? new[] { "ssh.exe" } : new[] { "ssh" })
                {
                    try
                    {
                        string p = Path.Combine(d.Trim('"'), name);
                        if (File.Exists(p))
                        {
                            return p;
                        }
                    }
                    catch (ArgumentException)
                    {
                        // bad PATH entry
                    }
                }
            }
            return null;
        }

        public static bool Available()
        {
            return SshBinary() != null;
        }

        private static string NewTemp(string prefix)
        {
            return Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        }

        private static (int rc, string outp) RunTool(string exe, IEnumerable<string> args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                foreach (string a in args)
                {
                    psi.ArgumentList.Add(a);
                }
                using Process? p = Process.Start(psi);
                if (p == null)
                {
                    return (-1, "");
                }
                Task<string> o = p.StandardOutput.ReadToEndAsync();
                Task<string> e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs))
                {
                    try
                    {
                        p.Kill(true);
                    }
                    catch (InvalidOperationException)
                    {
                        // already gone
                    }
                    return (-1, "");
                }
                p.WaitForExit();
                return (p.ExitCode, o.Result);
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is IOException)
            {
                return (-1, "");
            }
        }

        /// <summary>The current user's SID (whoami /user), cached; null when not readable.</summary>
        private static string? CurrentUserSid()
        {
            if (_sid != null)
            {
                return _sid.Length > 0 ? _sid : null;
            }
            string sid = "";
            (int rc, string outp) = RunTool("whoami", new[] { "/user", "/fo", "csv", "/nh" }, 10000);
            if (rc == 0)
            {
                foreach (string field in outp.Trim().Split(','))
                {
                    string f = field.Trim().Trim('"').Trim();
                    if (f.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                    {
                        sid = f;
                        break;
                    }
                }
            }
            _sid = sid;
            return sid.Length > 0 ? sid : null;
        }

        private static bool Icacls(params string[] args)
        {
            return RunTool("icacls", args, 15000).rc == 0;
        }

        private static bool Readable(string path)
        {
            try
            {
                using FileStream f = File.OpenRead(path);
                f.ReadByte();
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        /// Locks a private key file to the current user (OpenSSH refuses keys other accounts can read), granting by
        /// SID in one icacls call and never leaving the file unreadable (issue #33). Best effort, never throws.
        /// </summary>
        public static void SecureKeyFile(string path)
        {
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException)
                {
                    // best effort
                }
                return;
            }
            var principals = new List<string>();
            string? sid = CurrentUserSid();
            if (sid != null)
            {
                principals.Add("*" + sid);
            }
            string user = Environment.GetEnvironmentVariable("USERNAME") ?? Environment.GetEnvironmentVariable("USER") ?? "";
            if (user.Length > 0)
            {
                principals.Add(user);
            }
            foreach (string who in principals)
            {
                if (Icacls(path, "/inheritance:r", "/grant:r", who + ":F") && Readable(path))
                {
                    return;
                }
                if (!Readable(path))
                {
                    Icacls(path, "/reset");
                }
            }
            if (!Readable(path))
            {
                Icacls(path, "/reset");
            }
        }

        /// <summary>The OpenSSH client could not use the key FILE on this PC (not a refusal by the unit, issue #33).</summary>
        public static bool IsLocalKeyPermissionError(string err)
        {
            if (string.IsNullOrEmpty(err))
            {
                return false;
            }
            string e = err.ToLowerInvariant();
            if (e.Contains("load key") && e.Contains("permission denied"))
            {
                return true;
            }
            return e.Contains("bad permissions") || e.Contains("unprotected private key file");
        }

        /// <summary>A temporary copy of the key locked to this user (deleted by the caller), or the key itself.</summary>
        public static string PrepareKey(string keyPath, out bool temporary)
        {
            temporary = false;
            byte[] data;
            try
            {
                data = File.ReadAllBytes(keyPath);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return keyPath;
            }
            string tmp = NewTemp("mgu_id_");
            try
            {
                File.WriteAllBytes(tmp, data);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                TryDelete(tmp);
                return keyPath;
            }
            SecureKeyFile(tmp);
            temporary = true;
            return tmp;
        }

        public static string EmptyKnownHosts()
        {
            string tmp = NewTemp("mgu_kh_");
            try
            {
                File.WriteAllBytes(tmp, Array.Empty<byte>());
                return tmp;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            }
        }

        public static void TryDelete(string path)
        {
            try
            {
                if (path != "NUL" && path != "/dev/null" && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // left in the temp folder
            }
        }

        /// <summary>Runs a remote command: (exit code, stdout, stderr). 255 when ssh is missing or times out.</summary>
        public static SshResult Run(string host, string keyPath, string command, int timeoutSeconds = 45, byte[]? stdin = null, string user = User, int port = Port)
        {
            string? ssh = SshBinary();
            if (ssh == null)
            {
                return new SshResult { Rc = 255, Err = "OpenSSH client not found. Install the Windows OpenSSH client (Settings > Apps > Optional features) or add ssh to PATH." };
            }
            string key = PrepareKey(keyPath, out bool temp);
            string kh = EmptyKnownHosts();
            try
            {
                var psi = new ProcessStartInfo(ssh)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(key);
                psi.ArgumentList.Add("-p");
                psi.ArgumentList.Add(port.ToString());
                foreach (string o in CommonOpts)
                {
                    psi.ArgumentList.Add(o);
                }
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("UserKnownHostsFile=" + kh);
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("GlobalKnownHostsFile=" + kh);
                psi.ArgumentList.Add(user + "@" + host);
                psi.ArgumentList.Add(command);
                using Process p = Process.Start(psi)!;
                Task<string> outTask = p.StandardOutput.BaseStream.ReadAllTextAsync();
                Task<string> errTask = p.StandardError.BaseStream.ReadAllTextAsync();
                try
                {
                    if (stdin != null)
                    {
                        p.StandardInput.BaseStream.Write(stdin, 0, stdin.Length);
                    }
                    p.StandardInput.Close();
                }
                catch (IOException)
                {
                    // ssh exited before reading its input
                }
                if (!p.WaitForExit(timeoutSeconds * 1000))
                {
                    try
                    {
                        p.Kill(true);
                    }
                    catch (InvalidOperationException)
                    {
                        // already gone
                    }
                    p.WaitForExit(5000);
                    string partial = outTask.IsCompleted ? outTask.Result : "";
                    return new SshResult { Rc = 255, Out = partial, Err = "ssh timed out after " + timeoutSeconds + "s" };
                }
                p.WaitForExit();
                return new SshResult { Rc = p.ExitCode, Out = outTask.Result, Err = errTask.Result };
            }
            catch (Win32Exception)
            {
                return new SshResult { Rc = 255, Err = "OpenSSH client not found. Install the Windows OpenSSH client (Settings > Apps > Optional features) or add ssh to PATH." };
            }
            finally
            {
                if (temp)
                {
                    TryDelete(key);
                }
                TryDelete(kh);
            }
        }

        private static async Task<string> ReadAllTextAsync(this Stream s)
        {
            using var ms = new MemoryStream();
            await s.CopyToAsync(ms).ConfigureAwait(false);
            return DecodeReplace(ms.ToArray());
        }

        /// <summary>UTF-8 with invalid sequences replaced (Python decode('utf-8', 'replace')).</summary>
        public static string DecodeReplace(byte[] b)
        {
            return new UTF8Encoding(false, false).GetString(b);
        }

        public static LoginProbe ProbeLogin(string host, string keyPath, int timeoutSeconds = 30, string command = "id")
        {
            SshResult r = Run(host, keyPath, command, timeoutSeconds);
            var res = new LoginProbe { Connected = r.Rc == 0, Output = r.Out.Trim(), Rc = r.Rc };
            if (r.Rc != 0)
            {
                res.Error = r.Err.Trim().Length > 0 ? r.Err.Trim() : "exit code " + r.Rc;
                res.KeyUnreadable = IsLocalKeyPermissionError(r.Err);
            }
            return res;
        }

        /// <summary>Uploads a script (cat over ssh, line endings optionally made LF), runs it with sh and deletes it.</summary>
        public static SshResult PushAndRun(string host, string keyPath, byte[] script, string remote, string args = "", int timeoutSeconds = 60, bool normalizeEol = false)
        {
            byte[] data = script;
            if (normalizeEol)
            {
                string s = Encoding.Latin1.GetString(data).Replace("\r\n", "\n").Replace("\r", "\n");
                data = Encoding.Latin1.GetBytes(s);
            }
            SshResult up = Run(host, keyPath, "cat > '" + remote + "' && chmod +x '" + remote + "'", 30, data);
            if (up.Rc != 0)
            {
                return up;
            }
            return Run(host, keyPath, "sh '" + remote + "' " + args + "; r=$?; rm -f '" + remote + "'; exit $r", timeoutSeconds);
        }
    }
}
