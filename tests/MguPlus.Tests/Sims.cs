using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MguPlus.Core;

namespace MguPlus.Tests
{
    /// <summary>The C# side of the runs against the simulated MGU (tests/fake_mgu.py): everything logged goes to stdout as JSON.</summary>
    internal static class Sims
    {
        private static void Emit(JsonObject o)
        {
            Console.Out.Write(o.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Console.Out.Flush();
        }

        private static JsonArray Lines(List<string> lines)
        {
            var a = new JsonArray();
            foreach (string l in lines)
            {
                a.Add(JsonValue.Create(l));
            }
            return a;
        }

        public static int Flash(string arch, string vin, int port, bool addKey, int timeoutMs)
        {
            var log = new List<string>();
            var o = new JsonObject();
            var client = new EnetClient("127.0.0.1", port);
            client.Connect();
            try
            {
                FlashData data = FlashData.Build(arch, vin, Assets.Raw(FlashData.Contracts[arch].Asset));
                if (addKey)
                {
                    byte[] keybytes = Encoding.ASCII.GetBytes(Identity.FromPem(Assets.Raw(5)).AuthorizedKey() + "\n");
                    data.PatchRegionFile(Tool.SshKeyPath, keybytes);
                }
                var engine = new FlashEngine(client, new SecurityOperands(Assets.Raw(7)), () => true)
                {
                    ResponseTimeout = timeoutMs,
                    TesterPresentMs = 5,
                    HardResetMs = 5,
                    ReachableWaitMs = 3000,
                    ReachablePollMs = 50,
                };
                FlashResult r = engine.Run(data, (human, count, percent, part, kind, text) =>
                    log.Add("Frame " + human + "/" + count + "; " + percent + "%; transfer part " + part + "; " + kind + "; " + text));
                o["result"] = r.Summary();
            }
            catch (Exception e) when (e is HsfzError || e is FlashError)
            {
                o["error"] = e.GetType().Name + ": " + e.Message;
            }
            finally
            {
                client.Close();
            }
            o["log"] = Lines(log);
            Emit(o);
            return 0;
        }

        public static int Enrollment(int port, int cycles)
        {
            var log = new List<string>();
            var o = new JsonObject();
            var client = new EnetClient("127.0.0.1", port);
            client.Connect();
            try
            {
                RsaKeyPair enrollmentKey = RsaKeyPair.FromPemBytes(Assets.Raw(1), expectPkcs8: true);
                RsaKeyPair pmoKey = RsaKeyPair.FromPemBytes(Assets.Raw(4), expectPkcs8: false);
                for (int cycle = 1; cycle <= cycles; cycle++)
                {
                    (string challenge, byte[] payload) = Enroll.ReadChallenge(client);
                    EnrolledCertificate cert = Enroll.BuildCertificate(challenge, enrollmentKey, Assets.Raw(3), pmoKey);
                    int status = Enroll.InstallCertificate(client, cert, Assets.Raw(3));
                    bool readback = Enroll.ReadbackCertificateAddress(client);
                    log.Add(cycle + ":" + challenge + ":" + status + ":" + readback);
                }
            }
            catch (Exception e) when (e is HsfzError || e is EnrollError)
            {
                o["error"] = e.GetType().Name + ": " + e.Message;
            }
            finally
            {
                client.Close();
            }
            o["log"] = Lines(log);
            Emit(o);
            return 0;
        }

        public static int CodingRestore(int port, string folder, string vin)
        {
            var log = new List<string>();
            var o = new JsonObject();
            var client = new EnetClient("127.0.0.1", port);
            client.Connect();
            try
            {
                Svk svk = Diag.ReadSvk(client);
                CodingBackup backup = Coding.LoadBackup(folder);
                byte[]? serial = Preflight.ReadDid(client, Hsfz.Mgu, 0xF18C);
                double now = 0;
                var restorer = new Restorer(client, Assets.Raw(7), log.Add)
                {
                    Sleep = ms => now += ms / 1000.0,
                    Clock = () => now,
                };
                RestoreResult r = Coding.Restore(client, svk, vin, backup, Assets.Raw(7), log.Add, c => Diag.ReadSvk(c), false, serial, restorer);
                o["result"] = r.Written + "|" + r.Blocks + "|" + r.CafdAfter + "|" + r.DryRun + "|" + r.CafdSet + "|" + r.Verified + "|" + r.DtcCleared;
            }
            catch (Exception e) when (e is HsfzError || e is CodingError)
            {
                o["error"] = e.GetType().Name + ": " + e.Message;
            }
            finally
            {
                client.Close();
            }
            o["log"] = Lines(log);
            Emit(o);
            return 0;
        }

        /// <summary>One Tool action as the window runs it; every log line, the exit code and the state of "check".</summary>
        public static int ToolRun(List<string> argv)
        {
            var log = new List<string>();
            Log.Line += log.Add;
            var tool = new Tool(ToolArgs.Parse(argv));
            int rc = tool.Run();
            Log.Line -= log.Add;
            var o = new JsonObject { ["rc"] = rc, ["log"] = Lines(log) };
            if (tool.State != null)
            {
                CheckResult st = tool.State;
                o["state"] = new JsonObject
                {
                    ["car"] = st.Car == null ? null : new JsonObject
                    {
                        ["error"] = st.Car.Error,
                        ["via"] = st.Car.Via,
                        ["vin"] = st.Car.Vin,
                        ["gateway"] = st.Car.Gateway,
                        ["mgu_ip"] = st.Car.MguIp,
                        ["svk"] = st.Car.Svk,
                        ["hardware"] = st.Car.Hardware,
                        ["serial"] = st.Car.Serial,
                        ["battery"] = st.Car.Battery,
                        ["variant"] = st.Car.Variant?.Code,
                    },
                    ["root"] = st.Root == null ? null : new JsonObject { ["active"] = st.Root.Active, ["reason"] = st.Root.Reason },
                    ["catalog_rows"] = st.Catalog?.Rows.Count,
                };
            }
            Emit(o);
            return 0;
        }

        public static int DiagnoseRun(string gateway)
        {
            Diagnose.Outcome r = Diagnose.Run(gateway);
            var o = new JsonObject { ["code"] = r.Code, ["path"] = r.Path };
            Emit(o);
            return 0;
        }

        public static int Backup(int port, string outRoot, string vin)
        {
            var log = new List<string>();
            var o = new JsonObject();
            var client = new EnetClient("127.0.0.1", port);
            client.Connect();
            try
            {
                Svk svk = Diag.ReadSvk(client);
                Preflight.BackupResult r = Preflight.Backup(client, svk, outRoot, vin.Length > 0 ? vin : null, log.Add);
                o["result"] = r.Folder + "|" + r.Verified;
            }
            catch (Exception e) when (e is HsfzError)
            {
                o["error"] = e.GetType().Name + ": " + e.Message;
            }
            finally
            {
                client.Close();
            }
            o["log"] = Lines(log);
            Emit(o);
            return 0;
        }
    }
}
