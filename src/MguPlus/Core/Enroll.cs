using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MguPlus.Core
{
    public sealed class EnrollError : Exception
    {
        public EnrollError(string message) : base(message)
        {
        }
    }

    /// <summary>An RSA private key read from a PEM asset (mgu7/enroll.py RsaKeyPair).</summary>
    public sealed class RsaKeyPair
    {
        public RSA Key { get; }
        public BigInteger N { get; }
        public BigInteger E { get; }

        private RsaKeyPair(RSA key)
        {
            Key = key;
            RSAParameters p = key.ExportParameters(false);
            N = new BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true);
            E = new BigInteger(p.Exponent, isUnsigned: true, isBigEndian: true);
        }

        public static RsaKeyPair FromPemBytes(byte[] blob, bool expectPkcs8 = false, string? strictLabel = null)
        {
            string text;
            try
            {
                text = new ASCIIEncoding().GetString(blob);
                if (blob.Any(b => b > 127))
                {
                    throw new EnrollError("The RSA key PEM is not ASCII.");
                }
            }
            catch (DecoderFallbackException)
            {
                throw new EnrollError("The RSA key PEM is not ASCII.");
            }
            string? label = strictLabel ?? (expectPkcs8 ? "PRIVATE KEY" : null);
            if (label != null)
            {
                string begin = "-----BEGIN " + label + "-----";
                string end = "-----END " + label + "-----";
                if (!text.Contains(begin) || !text.Contains(end))
                {
                    throw new EnrollError("The RSA key is not a supported " + label + " PEM value.");
                }
            }
            var rsa = RSA.Create();
            try
            {
                rsa.ImportFromPem(text);
            }
            catch (Exception e) when (e is ArgumentException || e is CryptographicException)
            {
                rsa.Dispose();
                throw new EnrollError("The RSA private key PEM could not be parsed: " + e.Message);
            }
            return new RsaKeyPair(rsa);
        }

        public byte[] SpkiDer()
        {
            byte[] pub = Der.Seq(Der.Oid(Enroll.OidRsa), Der.Tlv(5, Array.Empty<byte>()));
            byte[] pubkey = Der.Seq(Der.IntFromInt(N), Der.IntFromInt(E));
            return Der.Seq(pub, Der.BitString(pubkey));
        }

        public byte[] SignPkcs1Sha256(byte[] message)
        {
            return Key.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
    }

    /// <summary>The DER helpers of mgu7/enroll.py (_der_len, _tlv, _seq, _set, _int, _oid, ...).</summary>
    public static class Der
    {
        public static byte[] Len(int n)
        {
            if (n < 128)
            {
                return new[] { (byte)n };
            }
            var outp = new List<byte>();
            while (n > 0)
            {
                outp.Insert(0, (byte)(n & 255));
                n >>= 8;
            }
            outp.Insert(0, (byte)(128 | outp.Count));
            return outp.ToArray();
        }

        public static byte[] Tlv(int tag, byte[] content)
        {
            return new[] { (byte)tag }.Concat(Len(content.Length)).Concat(content).ToArray();
        }

        public static byte[] Seq(params byte[][] parts)
        {
            return Tlv(48, parts.SelectMany(p => p).ToArray());
        }

        public static byte[] Set(params byte[][] parts)
        {
            return Tlv(49, parts.SelectMany(p => p).ToArray());
        }

        public static byte[] Int(byte[] valueBytes)
        {
            byte[] v = valueBytes.SkipWhile(b => b == 0).ToArray();
            if (v.Length == 0)
            {
                v = new byte[] { 0 };
            }
            if ((v[0] & 128) != 0)
            {
                v = new byte[] { 0 }.Concat(v).ToArray();
            }
            return Tlv(2, v);
        }

        public static byte[] Oid(byte[] raw)
        {
            return Tlv(6, raw);
        }

        public static byte[] OctetString(byte[] content)
        {
            return Tlv(4, content);
        }

        public static byte[] BitString(byte[] content)
        {
            return Tlv(3, new byte[] { 0 }.Concat(content).ToArray());
        }

        public static byte[] Utc(string text)
        {
            return Tlv(23, Encoding.ASCII.GetBytes(text));
        }

        public static byte[] Attr(string oidHex, int valueTag, string valueText)
        {
            return Set(Seq(Oid(Hex.Parse(oidHex)), Tlv(valueTag, Encoding.UTF8.GetBytes(valueText))));
        }

        /// <summary>_int_from_int: minimal big-endian two's complement of a non-negative integer.</summary>
        public static byte[] IntFromInt(BigInteger value)
        {
            if (value.Sign < 0)
            {
                throw new EnrollError("Negative DER integers are not supported.");
            }
            return Tlv(2, value.ToByteArray(isUnsigned: false, isBigEndian: true));
        }
    }

    public sealed class EnrolledCertificate
    {
        public byte[] Der { get; }
        public byte[] Pem { get; }

        public EnrolledCertificate(byte[] der, byte[] pem)
        {
            Der = der;
            Pem = pem;
        }
    }

    /// <summary>SSH-identity enrollment of the MGU (mgu7/enroll.py), ported 1:1.</summary>
    public static class Enroll
    {
        public static readonly byte[] RoutineChallenge = { 0x31, 0x01, 0xA6, 0x71 };
        public static readonly byte[] RoutineInstall = { 0x31, 0x01, 0xA0, 0xFD };
        public static readonly byte[] DidReadback = { 0x22, 0x17, 0x2A };
        public const int SshPort = 22;
        public const int RoutineStatusOk = 0x00;
        public static readonly byte[] OidSha256Rsa = Hex.Parse("2A 86 48 86 F7 0D 01 01 0B");
        public static readonly byte[] OidRsa = Hex.Parse("2A 86 48 86 F7 0D 01 01 01");
        public const string IssuerCn = "PMOIntermediateCA UID=3939fa9a-c199-450a-9d6b-5e2341ad3641";

        private static bool IsChallenge(string s)
        {
            return s.Length == 64 && s.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'));
        }

        private static byte[] ExtractPemBody(byte[] blob, string label)
        {
            if (blob == null || blob.Length == 0)
            {
                throw new EnrollError("A PEM value is required.");
            }
            string text = Latin(blob);
            string begin = "-----BEGIN " + label + "-----";
            string end = "-----END " + label + "-----";
            int i = text.IndexOf(begin, StringComparison.Ordinal);
            int j = text.IndexOf(end, StringComparison.Ordinal);
            if (i < 0 || j <= i)
            {
                throw new EnrollError("The value is not a supported " + label + " PEM.");
            }
            string body = new string(text.Substring(i + begin.Length, j - i - begin.Length).Where(c => !char.IsWhiteSpace(c)).ToArray());
            try
            {
                return Convert.FromBase64String(body);
            }
            catch (FormatException e)
            {
                throw new EnrollError("The " + label + " PEM body is not valid base64: " + e.Message);
            }
        }

        /// <summary>ascii decode with 'replace' (non-ASCII bytes become U+FFFD).</summary>
        public static string Latin(byte[] blob)
        {
            var sb = new StringBuilder(blob.Length);
            foreach (byte b in blob)
            {
                sb.Append(b < 128 ? (char)b : '�');
            }
            return sb.ToString();
        }

        public static EnrolledCertificate BuildCertificate(string challenge, RsaKeyPair enrollmentKey, byte[] pmoCertificatePem, RsaKeyPair pmoPrivateKey)
        {
            if (!IsChallenge(challenge ?? ""))
            {
                throw new EnrollError("A 64-character uppercase hexadecimal challenge identity is required.");
            }
            ExtractPemBody(pmoCertificatePem, "CERTIFICATE");
            byte[] algId = Der.Seq(Der.Oid(OidSha256Rsa), Der.Tlv(5, Array.Empty<byte>()));
            byte[] pubClient = Der.Seq(Der.IntFromInt(enrollmentKey.N), Der.IntFromInt(enrollmentKey.E));
            byte[] pubPmo = Der.Seq(Der.IntFromInt(pmoPrivateKey.N), Der.IntFromInt(pmoPrivateKey.E));
            byte[] ski = SHA1.HashData(pubClient);
            byte[] aki = SHA1.HashData(pubPmo);
            byte[] issuer = Der.Seq(Der.Attr("55 04 06", 19, "DE"), Der.Attr("55 04 08", 19, "Bavaria"), Der.Attr("55 04 07", 19, "Vehicle"),
                Der.Attr("55 04 0A", 19, "BMW AG"), Der.Attr("55 04 0B", 19, "Head Unit"), Der.Attr("55 04 03", 19, IssuerCn));
            byte[] subject = Der.Seq(Der.Attr("55 04 06", 19, "DE"), Der.Attr("55 04 08", 12, "Bavaria"), Der.Attr("55 04 07", 12, "Vehicle"),
                Der.Attr("55 04 0A", 12, "BMW AG"), Der.Attr("55 04 0B", 12, "Head Unit"), Der.Attr("55 04 03", 12, challenge!));
            byte[] validity = Der.Seq(Der.Utc("700101000100Z"), Der.Utc("380930235900Z"));
            byte[] spki = Der.Seq(Der.Seq(Der.Oid(OidRsa), Der.Tlv(5, Array.Empty<byte>())),
                Der.BitString(Der.Seq(Der.IntFromInt(enrollmentKey.N), Der.IntFromInt(enrollmentKey.E))));
            byte[] extensions = Der.Tlv(163, Der.Seq(
                Der.Seq(Der.Oid(Hex.Parse("55 1D 13")), Der.Tlv(4, Der.Seq())),
                Der.Seq(Der.Oid(Hex.Parse("55 1D 0F")), Der.Tlv(1, new byte[] { 0xFF }), Der.OctetString(Hex.Parse("03 02 05 E0"))),
                Der.Seq(Der.Oid(Hex.Parse("55 1D 25")), Der.OctetString(Hex.Parse("30 0A 06 08 2B 06 01 05 05 07 03 02"))),
                Der.Seq(Der.Oid(Hex.Parse("60 86 48 01 86 F8 42 01 01")), Der.OctetString(Hex.Parse("03 02 07 80"))),
                Der.Seq(Der.Oid(Hex.Parse("55 1D 0E")), Der.OctetString(Der.OctetString(ski))),
                Der.Seq(Der.Oid(Hex.Parse("55 1D 23")), Der.OctetString(Der.Seq(Der.Tlv(128, aki))))));
            byte[] tbs = Der.Seq(Der.Tlv(160, Der.Int(Hex.Parse("02"))), Der.Int(Hex.Parse("01 A9")), algId, issuer, validity, subject, spki, extensions);
            byte[] signature = pmoPrivateKey.SignPkcs1Sha256(tbs);
            if (signature.Length != 256)
            {
                throw new EnrollError("The PMO signer did not return a 2048-bit signature.");
            }
            byte[] certDer = Der.Seq(tbs, algId, Der.BitString(signature));
            string pem = PemEncode(certDer, "CERTIFICATE");
            return new EnrolledCertificate(certDer, Encoding.ASCII.GetBytes(pem));
        }

        public static string PemEncode(byte[] der, string label)
        {
            string text = Convert.ToBase64String(der);
            var lines = new List<string>();
            for (int i = 0; i < text.Length; i += 64)
            {
                lines.Add(text.Substring(i, Math.Min(64, text.Length - i)));
            }
            return "-----BEGIN " + label + "-----\r\n" + string.Join("\r\n", lines) + "\r\n-----END " + label + "-----\r\n";
        }

        public static string ExtractChallengeText(byte[] payload)
        {
            string text = new string(Latin(payload).ToUpperInvariant().Where(c => "0123456789ABCDEF".IndexOf(c) >= 0).ToArray());
            if (text.Length < 64)
            {
                throw new EnrollError("The enrollment challenge was not decoded from the A6 71 response.");
            }
            return text.Substring(text.Length - 64);
        }

        /// <summary>31 01 A6 71: the challenge identity (64 hex characters) and the raw answer.</summary>
        public static (string challenge, byte[] payload) ReadChallenge(EnetClient client, byte dst = Hsfz.Mgu)
        {
            List<HFrameRaw> raw = client.Request(dst, RoutineChallenge, Hsfz.PAdvanced, true);
            ValidateRoutineResponse(raw, RoutineChallenge, dst);
            byte[] payload = Hsfz.MatchResponse(raw, dst)!.Data;
            return (ExtractChallengeText(payload), payload);
        }

        public static Uds ValidateRoutineResponse(List<HFrameRaw> raw, byte[] request, byte src = Hsfz.Mgu, string where = "")
        {
            Uds? x = Hsfz.MatchResponse(raw, src);
            if (x == null)
            {
                throw new UdsReject("The ECU returned no complete diagnostic response for service 0x" + request[0].ToString("X2") + (where.Length > 0 ? " (" + where + ")" : "") + ".", request[0], 0);
            }
            try
            {
                x.Require(request[0]);
            }
            catch (HsfzError e)
            {
                throw new EnrollError(e.Message);
            }
            return x;
        }

        public static byte[] PemCrlf(byte[] blob)
        {
            string s = Encoding.Latin1.GetString(blob).Replace("\r\n", "\n").Replace("\n", "\r\n");
            return Encoding.Latin1.GetBytes(s);
        }

        public static byte[] BuildInstallRequest(EnrolledCertificate certificate, byte[] pmoCertificatePem)
        {
            return RoutineInstall.Concat(PemCrlf(certificate.Pem)).Concat(PemCrlf(pmoCertificatePem)).ToArray();
        }

        /// <summary>31 01 A0 FD with the certificates: the routine's status byte (0x00 = debug mode activated).</summary>
        public static int InstallCertificate(EnetClient client, EnrolledCertificate certificate, byte[] pmoCertificatePem, byte dst = Hsfz.Mgu)
        {
            byte[] request = BuildInstallRequest(certificate, pmoCertificatePem);
            List<HFrameRaw> raw = client.Request(dst, request, Hsfz.PAdvanced, true);
            Uds x = ValidateRoutineResponse(raw, request, dst, "install");
            byte[] data = x.Data;
            if (data.Length < 5 || data[1] != RoutineInstall[1] || data[2] != RoutineInstall[2] || data[3] != RoutineInstall[3])
            {
                throw new EnrollError("The A0 FD install reply was not a routine status (expected \"71 01 A0 FD <status>\", got " + Hex.Lower(data) + ").");
            }
            return data[4];
        }

        /// <summary>22 17 2A after the install; resends on 7F 22 21 (busy) with a short pause. True on a positive answer.</summary>
        public static bool ReadbackCertificateAddress(EnetClient client, byte dst = Hsfz.Mgu, int retries = 5, int backoffMs = 300)
        {
            for (int attempt = 0; attempt < retries; attempt++)
            {
                List<HFrameRaw> raw = client.Request(dst, DidReadback, Hsfz.PAdvanced, true);
                Uds? x = Hsfz.MatchResponse(raw, dst);
                if (x != null && !x.Negative)
                {
                    try
                    {
                        x.Require(DidReadback[0]);
                        return true;
                    }
                    catch (HsfzError)
                    {
                        return false;
                    }
                }
                if (x != null && x.Negative && x.Nrc == 0x21 && attempt + 1 < retries)
                {
                    Thread.Sleep(backoffMs);
                    continue;
                }
                return false;
            }
            return false;
        }

        /// <summary>TCP connect to host:port: (open, milliseconds).</summary>
        public static (bool ok, double ms) ProbePort(string host, int port = SshPort, double timeoutSeconds = 3.0)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var c = new TcpClient();
                bool ok = c.ConnectAsync(host, port).Wait(TimeSpan.FromSeconds(timeoutSeconds)) && c.Connected;
                return (ok, sw.Elapsed.TotalMilliseconds);
            }
            catch (Exception e) when (e is SocketException || e is AggregateException || e is ArgumentException)
            {
                return (false, sw.Elapsed.TotalMilliseconds);
            }
        }
    }
}
