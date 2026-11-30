using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace MguPlus.Core
{
    /// <summary>
    /// Harman "HAR" archive of the unsigned debug region (mgu7/har.py, ported 1:1). Little-endian layout:
    /// header 'HAR#$%&amp;@' + ea560000 feff0000 01000000 00030500 + 16 zero bytes (hash, zero = unsigned) + 24 zero
    /// bytes; per entry a 92-byte record (u32[23]) + path + 28 zero bytes; then every file's zlib stream in order.
    /// </summary>
    public static class Har
    {
        public static readonly byte[] Magic = Encoding.ASCII.GetBytes("HAR#$%&@");
        public static readonly byte[] Header = BuildHeader();
        public const int DirMode = 0x41ED;   // 0o40755
        public const int FileMode = 0x81A4;  // 0o100644
        private const uint Marker = 0x12500000;
        private const uint Const = 0x53;
        private const uint Block = 0x1000;

        public sealed class HarFile
        {
            public string Path { get; set; } = "";
            public bool IsDir { get; set; }
            public byte[] Data { get; set; } = Array.Empty<byte>();
            public int Mode { get; set; }
            public uint Mtime { get; set; }
        }

        private static byte[] BuildHeader()
        {
            var h = new List<byte>(Magic);
            h.AddRange(Hex.Parse("ea560000feff00000100000000030500"));
            h.AddRange(new byte[16]);
            h.AddRange(new byte[24]);
            return h.ToArray();
        }

        private static byte[] Record(int pathLen, int comp, int uncomp, bool isDir, int mode, uint mtime)
        {
            var w = new uint[23];
            w[0] = Marker;
            w[1] = (uint)pathLen;
            w[3] = (uint)comp;
            w[4] = (uint)uncomp;
            w[5] = isDir ? 0x8501u : 0x7401u;
            w[6] = Const;
            w[9] = w[11] = w[13] = mtime;
            w[15] = (uint)mode;
            w[17] = isDir ? 2u : 1u;
            w[20] = isDir ? 0u : (uint)uncomp;
            w[21] = Block;
            var b = new byte[92];
            for (int i = 0; i < 23; i++)
            {
                BitConverter.TryWriteBytes(b.AsSpan(i * 4, 4), w[i]);
            }
            return b;
        }

        /// <summary>zlib stream at the highest compression level (Python zlib.compress(data, 9)).</summary>
        public static byte[] Zlib(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, true))
            {
                z.Write(data, 0, data.Length);
            }
            return ms.ToArray();
        }

        public static byte[] BuildRegion(List<HarFile> files, Dictionary<string, byte[]>? zblobs = null)
        {
            zblobs ??= new Dictionary<string, byte[]>();
            var records = new List<byte>();
            var contents = new List<byte>();
            foreach (HarFile f in files)
            {
                byte[] p = Encoding.UTF8.GetBytes(f.Path);
                int comp;
                int uncomp;
                byte[] cdata;
                if (f.IsDir)
                {
                    comp = uncomp = 0;
                    cdata = Array.Empty<byte>();
                }
                else
                {
                    cdata = zblobs.TryGetValue(f.Path, out byte[]? z) && z.Length > 0 ? z : Zlib(f.Data);
                    comp = cdata.Length;
                    uncomp = f.Data.Length;
                }
                records.AddRange(Record(p.Length, comp, uncomp, f.IsDir, f.Mode, f.Mtime));
                records.AddRange(p);
                records.AddRange(new byte[28]);
                contents.AddRange(cdata);
            }
            return Header.Concat(records).Concat(contents).ToArray();
        }

        public static List<HarFile> DirsFor(string path, uint mtime = 0)
        {
            var outp = new List<HarFile>();
            string[] parts = path.Split('/').Where(p => p.Length > 0).ToArray();
            for (int i = 1; i < parts.Length; i++)
            {
                outp.Add(new HarFile { Path = "/" + string.Join("/", parts.Take(i)), IsDir = true, Mode = DirMode, Mtime = mtime });
            }
            return outp;
        }

        private static IEnumerable<(string path, uint comp, uint typ, uint mtime)> WalkRecords(byte[] blob)
        {
            int off = Header.Length;
            while (off + 92 <= blob.Length && BitConverter.ToUInt32(blob, off) == Marker)
            {
                uint plen = BitConverter.ToUInt32(blob, off + 4);
                uint comp = BitConverter.ToUInt32(blob, off + 12);
                uint typ = BitConverter.ToUInt32(blob, off + 20);
                uint mtime = BitConverter.ToUInt32(blob, off + 52);
                string path = Encoding.UTF8.GetString(blob, off + 92, (int)plen);
                yield return (path, comp, typ, mtime);
                off += 92 + (int)plen + 28;
            }
        }

        /// <summary>
        /// A new unsigned region that installs only path/data (plus its parent directories), zero-padded to the
        /// original region's length so the transfer keeps its exact shape; new entries take the original's newest
        /// mtime.
        /// </summary>
        public static byte[] ReplaceRegionWithFile(byte[] region, string path, byte[] data, int mode = FileMode, uint? mtime = null, int? padTo = null)
        {
            if (region.Length < 8 || !region.AsSpan(0, 8).SequenceEqual(Magic))
            {
                throw new FlashError("not a HAR region");
            }
            int pad = padTo ?? region.Length;
            if (mtime == null)
            {
                var mts = WalkRecords(region).Select(r => r.mtime).ToList();
                mtime = mts.Count > 0 ? mts.Max() : 0;
            }
            var files = DirsFor(path, mtime.Value);
            files.Add(new HarFile { Path = path, Data = data, Mode = mode, Mtime = mtime.Value });
            byte[] blob = BuildRegion(files);
            if (blob.Length > pad)
            {
                throw new FlashError("replacement region (" + blob.Length + " B) exceeds the original (" + pad + " B); cannot preserve the transfer shape");
            }
            var outp = new byte[pad];
            Array.Copy(blob, outp, blob.Length);
            return outp;
        }

        /// <summary>(path, isDir, mode, data) of every entry (har.parse_region), for the checks.</summary>
        public static List<(string path, bool isDir, int mode, byte[] data)> ParseRegion(byte[] blob)
        {
            if (blob.Length < 8 || !blob.AsSpan(0, 8).SequenceEqual(Magic))
            {
                throw new FlashError("not a HAR region");
            }
            int off = Header.Length;
            var entries = new List<(string path, bool isDir, int mode, byte[] data)>();
            var specs = new List<(int idx, int comp)>();
            while (off + 92 <= blob.Length && BitConverter.ToUInt32(blob, off) == Marker)
            {
                int plen = (int)BitConverter.ToUInt32(blob, off + 4);
                int comp = (int)BitConverter.ToUInt32(blob, off + 12);
                uint typ = BitConverter.ToUInt32(blob, off + 20);
                int mode = (int)BitConverter.ToUInt32(blob, off + 60);
                string path = Encoding.UTF8.GetString(blob, off + 92, plen);
                bool isDir = typ == 0x8501;
                entries.Add((path, isDir, mode, Array.Empty<byte>()));
                if (!isDir)
                {
                    specs.Add((entries.Count - 1, comp));
                }
                off += 92 + plen + 28;
            }
            int cpos = off;
            foreach ((int idx, int comp) in specs)
            {
                using var src = new MemoryStream(blob, cpos, comp);
                using var z = new ZLibStream(src, CompressionMode.Decompress);
                using var dst = new MemoryStream();
                z.CopyTo(dst);
                var e = entries[idx];
                entries[idx] = (e.path, e.isDir, e.mode, dst.ToArray());
                cpos += comp;
            }
            return entries;
        }
    }
}
