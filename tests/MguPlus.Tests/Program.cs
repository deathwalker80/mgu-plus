using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MguPlus.Core;

namespace MguPlus.Tests
{
    /// <summary>
    /// Runs the C# core on the same inputs as the Python MGU Plus 1.4.1 and writes what came out as JSON; the Python
    /// scripts in tests/ compare it field by field (pure functions) or frame by frame against a simulated MGU.
    ///   pure    assetsDir cases.json out.json
    ///   flash   assetsDir arch vin port addKey(0/1) timeoutMs
    ///   enroll  assetsDir port cycles
    ///   coding  assetsDir port backupFolder vin
    ///   backup  assetsDir port outRoot vin
    ///   tool    assetsDir port dataDir action [args...]
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Assets.Directory = args[1];
            switch (args[0])
            {
                case "pure":
                    Pure.Run(args[2], args[3]);
                    return 0;
                case "flash":
                    return Sims.Flash(args[2], args[3], int.Parse(args[4]), args[5] == "1", int.Parse(args[6]));
                case "enroll":
                    return Sims.Enrollment(int.Parse(args[2]), int.Parse(args[3]));
                case "coding":
                    return Sims.CodingRestore(int.Parse(args[2]), args[3], args[4]);
                case "backup":
                    return Sims.Backup(int.Parse(args[2]), args[3], args[4]);
                case "tool":
                    return Sims.ToolRun(args.Skip(2).ToList());
                case "diagnose":
                    return Sims.DiagnoseRun(args[2]);
                default:
                    Console.Error.WriteLine("unknown mode " + args[0]);
                    return 2;
            }
        }

        public static string Hex(byte[] b)
        {
            return Convert.ToHexString(b).ToLowerInvariant();
        }

        public static string Sha(byte[] b)
        {
            return Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
        }
    }

    internal static class Pure
    {
        private static JsonNode? Str(string? s)
        {
            return s == null ? null : JsonValue.Create(s);
        }

        private static JsonArray Arr(IEnumerable<JsonNode?> items)
        {
            var a = new JsonArray();
            foreach (JsonNode? i in items)
            {
                a.Add(i);
            }
            return a;
        }

        private static JsonNode VariantJson(Variant v)
        {
            return new JsonObject
            {
                ["code"] = Str(v.Code),
                ["family"] = Str(v.Family),
                ["confidence"] = v.Confidence,
                ["software"] = Str(v.Software),
                ["it"] = v.It,
                ["en"] = v.En,
            };
        }

        private static JsonNode RowJson(StoreRow r)
        {
            var titles = new JsonObject();
            foreach (KeyValuePair<string, string> kv in r.Titles)
            {
                titles[kv.Key] = kv.Value;
            }
            return new JsonObject
            {
                ["id"] = r.Id,
                ["kind"] = Str(r.Kind),
                ["latest"] = Str(r.Latest),
                ["optional"] = r.Optional,
                ["hmi"] = r.Hmi == null ? null : Arr(r.Hmi.Select(h => (JsonNode?)JsonValue.Create(h))),
                ["titles"] = titles,
                ["installed"] = Str(r.Installed),
                ["state"] = Str(r.State),
            };
        }

        private static string Err(Func<string> f)
        {
            try
            {
                return f();
            }
            catch (Exception e)
            {
                return "ERROR " + e.Message;
            }
        }

        public static void Run(string casesPath, string outPath)
        {
            JsonNode cases = JsonNode.Parse(File.ReadAllText(casesPath))!;
            var o = new JsonObject();
            string vin = cases["vin"]!.GetValue<string>();

            // flash contracts
            var flash = new JsonObject();
            var patch = new JsonObject();
            byte[] keyFile = Encoding.ASCII.GetBytes(Identity.FromPem(Assets.Raw(5)).AuthorizedKey() + "\n");
            foreach (string arch in new[] { FlashData.Id7, FlashData.Id8Bdc3, FlashData.Id8Bcp })
            {
                FlashData d = FlashData.Build(arch, vin, Assets.Raw(FlashData.Contracts[arch].Asset));
                flash[arch] = new JsonObject
                {
                    ["label"] = d.Label,
                    ["variant"] = d.Variant,
                    ["validated"] = d.Validated,
                    ["transfer_bytes"] = d.TransferBytes,
                    ["frames"] = Arr(d.Frames.Select(f => (JsonNode?)JsonValue.Create(f.H.Type + ":" + f.H.Src + ":" + f.H.Dst + ":" + Program.Sha(f.H.Payload)))),
                    ["kinds"] = Arr(d.Frames.Select(f => (JsonNode?)JsonValue.Create(f.Kind))),
                    ["parts"] = Arr(d.Parts.Select(p => (JsonNode?)new JsonArray(p.Start, p.End, p.Index, p.Count))),
                    ["part_at"] = Arr(Enumerable.Range(0, d.Frames.Count).Select(i => (JsonNode?)JsonValue.Create(d.PartAt(i)))),
                };
                try
                {
                    (int rd, List<int> xf, int regionBytes) = d.PatchRegionFile(Tool.SshKeyPath, keyFile);
                    patch[arch] = new JsonObject
                    {
                        ["rd_index"] = rd,
                        ["transfer_indices"] = Arr(xf.Select(i => (JsonNode?)JsonValue.Create(i))),
                        ["region_bytes"] = regionBytes,
                        ["frames"] = Arr(d.Frames.Select(f => (JsonNode?)JsonValue.Create(f.H.Type + ":" + f.H.Src + ":" + f.H.Dst + ":" + Program.Sha(f.H.Payload)))),
                    };
                }
                catch (Exception e)
                {
                    patch[arch] = "ERROR " + e.Message;
                }
            }
            o["flash"] = flash;
            o["patch"] = patch;
            var vins = new JsonObject();
            foreach (JsonNode? v in cases["vins"]!.AsArray())
            {
                string s = v!.GetValue<string>();
                vins[s] = Err(() => FlashData.NormalizeVin(s));
            }
            o["normalize_vin"] = vins;

            // security operands
            var ops = new SecurityOperands(Assets.Raw(7));
            o["keys"] = Arr(cases["seeds"]!.AsArray().Select(c => (JsonNode?)JsonValue.Create(
                Err(() => Program.Hex(ops.ComputeKeyPayload(Convert.FromHexString(c!["seed"]!.GetValue<string>()), c["level"]!.GetValue<int>()))))));

            // enrollment certificate
            RsaKeyPair enrollmentKey = RsaKeyPair.FromPemBytes(Assets.Raw(1), expectPkcs8: true);
            RsaKeyPair pmoKey = RsaKeyPair.FromPemBytes(Assets.Raw(4), expectPkcs8: false);
            var certs = new JsonObject();
            foreach (JsonNode? c in cases["challenges"]!.AsArray())
            {
                string ch = c!.GetValue<string>();
                certs[ch] = Err(() =>
                {
                    EnrolledCertificate cert = Enroll.BuildCertificate(ch, enrollmentKey, Assets.Raw(3), pmoKey);
                    return Program.Hex(cert.Der) + "|" + Program.Hex(cert.Pem) + "|" + Program.Hex(Enroll.BuildInstallRequest(cert, Assets.Raw(3)));
                });
            }
            o["certs"] = certs;
            o["challenge_text"] = Arr(cases["challenge_payloads"]!.AsArray().Select(p => (JsonNode?)JsonValue.Create(
                Err(() => Enroll.ExtractChallengeText(Convert.FromHexString(p!.GetValue<string>()))))));

            // identity (baked root key)
            Identity id = Identity.FromPem(Assets.Raw(5), "mgu-root@" + vin);
            var formats = new JsonObject();
            foreach (KeyValuePair<string, byte[]> f in id.Formats())
            {
                formats[f.Key] = Program.Hex(f.Value);
            }
            (string sha, string md5) = id.Fingerprints();
            var paths = new Dictionary<string, string>();
            foreach (string name in id.Formats().Keys)
            {
                paths[name] = "C:\\keys\\" + name;
            }
            o["identity"] = new JsonObject
            {
                ["formats"] = formats,
                ["authorized"] = id.AuthorizedKey(),
                ["sha256"] = sha,
                ["md5"] = md5,
                ["describe"] = id.Describe(paths),
                ["slug"] = Arr(cases["slugs"]!.AsArray().Select(s => (JsonNode?)JsonValue.Create(Identity.Slug(s!.GetValue<string>())))),
            };
            // the other keys too (formats of assets 01 and 04 read as identities)
            o["identity_other"] = Arr(new[] { 1, 4 }.Select(n =>
            {
                Identity k = Identity.FromPem(Assets.Raw(n), "c" + n);
                return (JsonNode?)JsonValue.Create(string.Join("|", k.Formats().OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + Program.Sha(x.Value))));
            }));

            o["openssh_other"] = Arr(new[] { 1, 4 }.Select(n => (JsonNode?)JsonValue.Create(Program.Hex(Identity.FromPem(Assets.Raw(n), "c" + n).OpenSshPrivate()))));

            // diag
            o["svk"] = Arr(cases["svk_payloads"]!.AsArray().Select(p =>
            {
                try
                {
                    Svk s = Diag.ParseSvk(Convert.FromHexString(p!.GetValue<string>()));
                    return (JsonNode?)new JsonObject
                    {
                        ["records"] = Arr(s.Records.Select(r => (JsonNode?)JsonValue.Create(r.ToString()))),
                        ["summary"] = s.Summary(),
                        ["supported"] = s.IsSupportedMgu,
                        ["nbt"] = s.IsNbt,
                        ["variant"] = VariantJson(Diag.DetectVariant(s)),
                    };
                }
                catch (Exception e)
                {
                    return JsonValue.Create("ERROR " + e.Message);
                }
            }));
            o["ip"] = Arr(cases["ip_payloads"]!.AsArray().Select(p => (JsonNode?)JsonValue.Create(
                Err(() => string.Join(",", Diag.ParseMguIp(Convert.FromHexString(p!.GetValue<string>())))))));
            o["battery"] = Arr(cases["volts"]!.AsArray().Select(v => (JsonNode?)JsonValue.Create(Diag.BatteryLevel(v == null ? null : v.GetValue<double>()))));
            o["discovery"] = Arr(cases["replies"]!.AsArray().Select(p => Str(Discovery.ParseReply(Convert.FromHexString(p!.GetValue<string>())))));

            // store
            o["sums"] = Arr(cases["sums_texts"]!.AsArray().Select(t =>
            {
                var m = new JsonObject();
                foreach (KeyValuePair<string, string> kv in Store.ParseSums(t!.GetValue<string>()))
                {
                    m[kv.Key] = kv.Value;
                }
                return (JsonNode?)m;
            }));
            o["versions"] = Arr(cases["versions"]!.AsArray().Select(v => (JsonNode?)new JsonArray(Store.ParseVersion(v?.GetValue<string>()).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray())));
            o["asset_names"] = Arr(cases["asset_names"]!.AsArray().Select(a => (JsonNode?)JsonValue.Create(
                Err(() => Store.AssetName(a!["system"]!.GetValue<string>(), a["machine"]!.GetValue<string>())))));
            o["statuses"] = Arr(cases["statuses"]!.AsArray().Select(t =>
            {
                try
                {
                    StoreInstalled? si = Store.ParseInstalled(t!.GetValue<string>());
                    if (si == null)
                    {
                        return null;
                    }
                    var comps = new JsonObject();
                    foreach (KeyValuePair<string, string> kv in si.Components)
                    {
                        comps[kv.Key] = kv.Value;
                    }
                    return (JsonNode?)new JsonObject
                    {
                        ["hmi"] = Str(si.Hmi), ["firmware"] = Str(si.Firmware), ["deploy"] = Str(si.Deploy), ["components"] = comps,
                        ["pending_reboot"] = Arr(si.PendingReboot.Select(x => (JsonNode?)JsonValue.Create(x))),
                        ["notes"] = Arr(si.Notes.Select(x => (JsonNode?)JsonValue.Create(x))),
                    };
                }
                catch (StoreError e)
                {
                    return (JsonNode?)JsonValue.Create("ERROR " + e.Message);
                }
            }));
            o["classify"] = Arr(cases["classify"]!.AsArray().Select(c => (JsonNode?)JsonValue.Create(
                Store.Classify(c!["rc"]!.GetValue<int>(), c["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList()))));
            var catalog = (JsonObject)JsonNode.Parse(File.ReadAllText(cases["catalog_path"]!.GetValue<string>()))!;
            List<StoreRow> rows = Store.CatalogRows(catalog);
            o["catalog_rows"] = Arr(rows.Select(RowJson));
            o["compare"] = Arr(cases["installed"]!.AsArray().Select(inst =>
            {
                StoreInstalled? si = null;
                if (inst != null)
                {
                    si = new StoreInstalled
                    {
                        Hmi = inst["hmi"]?.GetValue<string>(),
                        Firmware = inst["firmware"]?.GetValue<string>(),
                        Deploy = inst["deploy"]?.GetValue<string>(),
                    };
                    foreach (KeyValuePair<string, JsonNode?> kv in inst["components"]!.AsObject())
                    {
                        si.Components[kv.Key] = kv.Value!.GetValue<string>();
                    }
                }
                List<StoreRow> cmp = Store.Compare(rows, si);
                StoreSummary sum = Store.Summarize(cmp, si);
                return (JsonNode?)new JsonObject
                {
                    ["rows"] = Arr(cmp.Select(RowJson)),
                    ["summary"] = new JsonObject { ["installed"] = sum.Installed, ["store"] = Str(sum.Store), ["updates"] = sum.Updates, ["missing"] = sum.Missing },
                };
            }));

            // coding
            o["coding"] = Arr(cases["coding"]!.AsArray().Select(c =>
            {
                JsonNode b = c!["backup"]!;
                var backup = new CodingBackup
                {
                    Folder = "F",
                    Vin = b["vin"]?.GetValue<string>(),
                    Taken = b["taken"]?.GetValue<string>(),
                    Cafd = b["cafd"]?.GetValue<string>(),
                    Svk = b["svk"]!.AsArray().Select(x => x!.GetValue<string>()).ToList(),
                    Verified = b["verified"]!.GetValue<bool>(),
                };
                foreach (KeyValuePair<string, JsonNode?> kv in b["coding"]!.AsObject())
                {
                    backup.Coding.Add(new KeyValuePair<string, string>(kv.Key, kv.Value!.GetValue<string>()));
                }
                foreach (KeyValuePair<string, JsonNode?> kv in b["identification"]!.AsObject())
                {
                    backup.Identification[kv.Key] = kv.Value!.GetValue<string>();
                }
                string plan = Err(() => string.Join(",", Coding.Plan(backup).Select(x => x.did.ToString("X4") + "=" + Program.Hex(x.data))));
                string check = Err(() =>
                {
                    Svk now = Diag.ParseSvk(Convert.FromHexString(c["svk_now"]!.GetValue<string>()));
                    byte[]? serial = c["serial"] == null ? null : Convert.FromHexString(c["serial"]!.GetValue<string>());
                    return string.Join("|", Coding.CheckBackup(backup, c["vin"]?.GetValue<string>(), now, serial));
                });
                return (JsonNode?)new JsonObject { ["plan"] = plan, ["check"] = check };
            }));

            // har
            o["har"] = Arr(cases["har"]!.AsArray().Select(h =>
            {
                string path = h!["path"]!.GetValue<string>();
                byte[] data = Convert.FromHexString(h["data"]!.GetValue<string>());
                var files = Har.DirsFor(path, 1234567);
                files.Add(new Har.HarFile { Path = path, Data = data, Mode = Har.FileMode, Mtime = 1234567 });
                byte[] region = Har.BuildRegion(files);
                var parsed = Har.ParseRegion(region);
                return (JsonNode?)new JsonObject
                {
                    ["region"] = Program.Hex(region),
                    ["zlib"] = Program.Hex(Har.Zlib(data)),
                    ["parsed"] = Arr(parsed.Select(p => (JsonNode?)JsonValue.Create(p.path + "|" + p.isDir + "|" + p.mode + "|" + Program.Hex(p.data)))),
                };
            }));
            o["zlib_key"] = Program.Hex(Har.Zlib(keyFile));

            // translator
            Translator it = Translator.Italian();
            o["i18n_log"] = Arr(cases["log_texts"]!.AsArray().Select(t => (JsonNode?)JsonValue.Create(it.Log(t!.GetValue<string>()))));
            o["i18n_t"] = Arr(cases["strings"]!.AsArray().Select(t => (JsonNode?)JsonValue.Create(it.T(t!.GetValue<string>()))));
            o["splitlines"] = Arr(cases["split_texts"]!.AsArray().Select(t => (JsonNode?)Arr(Tool.SplitLines(t!.GetValue<string>()).Select(x => (JsonNode?)JsonValue.Create(x)))));
            o["ascii_replace"] = Arr(cases["ascii"]!.AsArray().Select(t => (JsonNode?)JsonValue.Create(Tool.AsciiReplace(Convert.FromHexString(t!.GetValue<string>())))));

            // diagnose report
            o["report"] = Arr(cases["reports"]!.AsArray().Select(r => (JsonNode?)JsonValue.Create(Diagnose.ReportText((JsonObject)JsonNode.Parse(r!.ToJsonString())!))));

            // argv parsing used by the window
            o["argv"] = Arr(cases["argvs"]!.AsArray().Select(a =>
            {
                List<string> argv = a!.AsArray().Select(x => x!.GetValue<string>()).ToList();
                return (JsonNode?)JsonValue.Create(Err(() =>
                {
                    ToolArgs t = ToolArgs.Parse(argv);
                    return string.Join(";", t.Action, t.Gateway, t.Vin ?? "None", t.Arch, t.MguIp ?? "None", t.RestartWait, t.Force, t.UniqueKey, t.Persist, t.KeepDebug, t.Key ?? "None", t.Backup ?? "None", t.DryRun);
                }));
            }));

            File.WriteAllText(outPath, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
    }
}
