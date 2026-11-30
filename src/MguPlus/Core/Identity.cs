using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MguPlus.Core
{
    /// <summary>
    /// The root SSH login key of a head unit and all its export formats (mgu7/identity.py): OpenSSH private key,
    /// PKCS#1 PEM, PKCS#8 PEM, PuTTY PPK v2, authorized_keys line, SPKI PEM, fingerprints.
    /// </summary>
    public sealed class Identity
    {
        public RSA Key { get; }
        public string Comment { get; }

        public Identity(RSA key, string comment)
        {
            Key = key;
            Comment = comment;
        }

        public static Identity Generate(string comment, int bits = 2048)
        {
            return new Identity(RSA.Create(bits), comment);
        }

        public static Identity FromPem(byte[] data, string comment = "")
        {
            var rsa = RSA.Create();
            rsa.ImportFromPem(Encoding.ASCII.GetString(data));
            return new Identity(rsa, comment);
        }

        private static byte[] SshString(byte[] blob)
        {
            var len = new byte[4];
            len[0] = (byte)(blob.Length >> 24);
            len[1] = (byte)(blob.Length >> 16);
            len[2] = (byte)(blob.Length >> 8);
            len[3] = (byte)blob.Length;
            return len.Concat(blob).ToArray();
        }

        private static byte[] SshMpint(byte[] unsignedBigEndian)
        {
            byte[] b = unsignedBigEndian.SkipWhile(x => x == 0).ToArray();
            if (b.Length == 0)
            {
                return SshString(Array.Empty<byte>());
            }
            if ((b[0] & 0x80) != 0)
            {
                b = new byte[] { 0 }.Concat(b).ToArray();
            }
            return SshString(b);
        }

        private RSAParameters Private
        {
            get { return Key.ExportParameters(true); }
        }

        private byte[] PublicBlob()
        {
            RSAParameters p = Key.ExportParameters(false);
            return SshString(Encoding.ASCII.GetBytes("ssh-rsa")).Concat(SshMpint(p.Exponent!)).Concat(SshMpint(p.Modulus!)).ToArray();
        }

        private static string Pem(string label, byte[] der, int width)
        {
            string b64 = Convert.ToBase64String(der);
            var sb = new StringBuilder();
            sb.Append("-----BEGIN ").Append(label).Append("-----\n");
            for (int i = 0; i < b64.Length; i += width)
            {
                sb.Append(b64, i, Math.Min(width, b64.Length - i)).Append('\n');
            }
            sb.Append("-----END ").Append(label).Append("-----\n");
            return sb.ToString();
        }

        /// <summary>OpenSSH private key (openssh-key-v1, unencrypted, empty comment, padding 1, 2, 3...).</summary>
        public byte[] OpenSshPrivate()
        {
            RSAParameters p = Private;
            byte[] pub = PublicBlob();
            var check = new byte[4];
            RandomNumberGenerator.Fill(check);
            var priv = new List<byte>();
            priv.AddRange(check);
            priv.AddRange(check);
            priv.AddRange(SshString(Encoding.ASCII.GetBytes("ssh-rsa")));
            priv.AddRange(SshMpint(p.Modulus!));
            priv.AddRange(SshMpint(p.Exponent!));
            priv.AddRange(SshMpint(p.D!));
            priv.AddRange(SshMpint(p.InverseQ!));
            priv.AddRange(SshMpint(p.P!));
            priv.AddRange(SshMpint(p.Q!));
            priv.AddRange(SshString(Array.Empty<byte>()));
            byte pad = 1;
            while (priv.Count % 8 != 0)
            {
                priv.Add(pad++);
            }
            var all = new List<byte>();
            all.AddRange(Encoding.ASCII.GetBytes("openssh-key-v1\0"));
            all.AddRange(SshString(Encoding.ASCII.GetBytes("none")));
            all.AddRange(SshString(Encoding.ASCII.GetBytes("none")));
            all.AddRange(SshString(Array.Empty<byte>()));
            all.AddRange(new byte[] { 0, 0, 0, 1 });
            all.AddRange(SshString(pub));
            all.AddRange(SshString(priv.ToArray()));
            return Encoding.ASCII.GetBytes(Pem("OPENSSH PRIVATE KEY", all.ToArray(), 64));
        }

        public byte[] Pkcs1Pem()
        {
            return Encoding.ASCII.GetBytes(Pem("RSA PRIVATE KEY", Key.ExportRSAPrivateKey(), 64));
        }

        public byte[] Pkcs8Pem()
        {
            return Encoding.ASCII.GetBytes(Pem("PRIVATE KEY", Key.ExportPkcs8PrivateKey(), 64));
        }

        public byte[] SpkiPem()
        {
            return Encoding.ASCII.GetBytes(Pem("PUBLIC KEY", Key.ExportSubjectPublicKeyInfo(), 64));
        }

        /// <summary>Unencrypted PuTTY private key, PPK v2 (identity.to_ppk_v2).</summary>
        public byte[] Ppk()
        {
            RSAParameters p = Private;
            byte[] publicBlob = PublicBlob();
            byte[] privateBlob = SshMpint(p.D!).Concat(SshMpint(p.P!)).Concat(SshMpint(p.Q!)).Concat(SshMpint(p.InverseQ!)).ToArray();
            byte[] commentB = Encoding.UTF8.GetBytes(Comment);
            byte[] macKey = SHA1.HashData(Encoding.ASCII.GetBytes("putty-private-key-file-mac-key"));
            byte[] macData = SshString(Encoding.ASCII.GetBytes("ssh-rsa")).Concat(SshString(Encoding.ASCII.GetBytes("none"))).Concat(SshString(commentB))
                .Concat(SshString(publicBlob)).Concat(SshString(privateBlob)).ToArray();
            string mac = Convert.ToHexString(HMACSHA1.HashData(macKey, macData)).ToLowerInvariant();
            static List<string> lines(byte[] blob)
            {
                string t = Convert.ToBase64String(blob);
                var l = new List<string>();
                for (int i = 0; i < t.Length; i += 64)
                {
                    l.Add(t.Substring(i, Math.Min(64, t.Length - i)));
                }
                return l;
            }
            List<string> pubLines = lines(publicBlob);
            List<string> privLines = lines(privateBlob);
            var outp = new List<string> { "PuTTY-User-Key-File-2: ssh-rsa", "Encryption: none", "Comment: " + Comment };
            outp.Add("Public-Lines: " + pubLines.Count);
            outp.AddRange(pubLines);
            outp.Add("Private-Lines: " + privLines.Count);
            outp.AddRange(privLines);
            outp.Add("Private-MAC: " + mac);
            return Encoding.UTF8.GetBytes(string.Join("\r\n", outp) + "\r\n");
        }

        /// <summary>"ssh-rsa AAAA... comment".</summary>
        public string AuthorizedKey()
        {
            string line = "ssh-rsa " + Convert.ToBase64String(PublicBlob());
            return line + (Comment.Length > 0 ? " " + Comment : "");
        }

        public (string sha256, string md5) Fingerprints()
        {
            byte[] raw = PublicBlob();
            string sha = "SHA256:" + Convert.ToBase64String(SHA256.HashData(raw)).TrimEnd('=');
            string md5hex = Convert.ToHexString(MD5.HashData(raw)).ToLowerInvariant();
            var parts = new List<string>();
            for (int i = 0; i < md5hex.Length; i += 2)
            {
                parts.Add(md5hex.Substring(i, 2));
            }
            return (sha, "MD5:" + string.Join(":", parts));
        }

        public Dictionary<string, byte[]> Formats()
        {
            (string sha256, string md5) = Fingerprints();
            return new Dictionary<string, byte[]>
            {
                ["id_rsa"] = OpenSshPrivate(),
                ["id_rsa.pkcs1.pem"] = Pkcs1Pem(),
                ["id_rsa.pkcs8.pem"] = Pkcs8Pem(),
                ["id_rsa.ppk"] = Ppk(),
                ["id_rsa.pub"] = Encoding.ASCII.GetBytes(AuthorizedKey() + "\n"),
                ["id_rsa.pub.pem"] = SpkiPem(),
                ["fingerprints.txt"] = Encoding.ASCII.GetBytes(sha256 + "\n" + md5 + "\n"),
            };
        }

        /// <summary>Every format into the folder (private keys locked to this user); metadata.json when given.</summary>
        public Dictionary<string, string> Write(string directory, SortedDictionary<string, object?>? meta = null)
        {
            Directory.CreateDirectory(directory);
            var paths = new Dictionary<string, string>();
            foreach (KeyValuePair<string, byte[]> f in Formats())
            {
                string path = Path.Combine(directory, f.Key);
                File.WriteAllBytes(path, f.Value);
                if (f.Key == "id_rsa" || f.Key == "id_rsa.pkcs1.pem" || f.Key == "id_rsa.pkcs8.pem" || f.Key == "id_rsa.ppk")
                {
                    SshCli.SecureKeyFile(path);
                }
                paths[f.Key] = path;
            }
            if (meta != null)
            {
                string path = Path.Combine(directory, "metadata.json");
                File.WriteAllText(path, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), new UTF8Encoding(false));
                paths["metadata.json"] = path;
            }
            return paths;
        }

        private static readonly Regex SlugRe = new Regex("[^A-Za-z0-9._-]+", RegexOptions.CultureInvariant);

        public static string Slug(string? text)
        {
            string s = SlugRe.Replace((text ?? "").Trim(), "-").Trim('-');
            return s.Length > 0 ? s : "unit";
        }

        /// <summary>data\enrollments\VIN (or unit-timestamp when the VIN is unknown).</summary>
        public static string EnrollmentDir(string? vin)
        {
            string name = !string.IsNullOrEmpty(vin) ? Slug(vin.ToUpperInvariant()) : "unit-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
            return Path.Combine(AppPaths.Enrollments, name);
        }

        public string Describe(Dictionary<string, string> paths)
        {
            (string sha256, string md5) = Fingerprints();
            var lines = new List<string>
            {
                "SSH identity (comment '" + Comment + "')",
                "  fingerprint " + sha256,
                "  fingerprint " + md5,
                "  authorized_keys line:",
                "    " + AuthorizedKey(),
            };
            var labels = new (string name, string label)[]
            {
                ("id_rsa", "OpenSSH private key  (ssh -i <file> root@<ip>)"),
                ("id_rsa.pkcs1.pem", "PKCS#1 PEM           (BEGIN RSA PRIVATE KEY)"),
                ("id_rsa.pkcs8.pem", "PKCS#8 PEM           (BEGIN PRIVATE KEY)"),
                ("id_rsa.ppk", "PuTTY PPK v2         (PuTTY / WinSCP)"),
                ("id_rsa.pub", "OpenSSH public       (authorized_keys)"),
                ("id_rsa.pub.pem", "Public SPKI PEM"),
                ("fingerprints.txt", "Fingerprints"),
            };
            lines.Add("  saved formats:");
            foreach ((string name, string label) in labels)
            {
                if (paths.TryGetValue(name, out string? path))
                {
                    lines.Add("    " + label.PadRight(20) + " " + path);
                }
            }
            return string.Join("\n", lines);
        }
    }
}
