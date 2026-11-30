using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MguPlus.Core
{
    /// <summary>
    /// Full READ-ONLY diagnostics of the MGU head unit (port of diagnose.py, same texts): ENET gateway, VIN, MGU IP,
    /// every software version (SVK), CAFD, serial number, identifiers 0xF100-0xF1FF, errors (DTC) and the recognised
    /// variant. Writes a readable report + a JSON in data\diagnostica. Only UDS 0x22 in the default session and 0x19:
    /// no programming session, no SecurityAccess, nothing written. It cannot change the car.
    /// </summary>
    public static class Diagnose
    {
        public sealed class Outcome
        {
            public int Code { get; set; }
            public string Path { get; set; } = "";
        }

        private static byte[]? ReadDid(EnetClient client, int ident)
        {
            try
            {
                return Preflight.ReadDid(client, Hsfz.Mgu, ident);
            }
            catch (Exception e) when (e is HsfzError || e is IOException || e is System.Net.Sockets.SocketException)
            {
                return null;
            }
        }

        private static string? Text(byte[]? body)
        {
            if (body == null || body.Length == 0)
            {
                return null;
            }
            string t = Tool.AsciiReplace(body).Trim('\0', ' ');
            return t.Length > 0 ? t : Convert.ToHexString(body);
        }

        private static string V1(double v)
        {
            return v.ToString("0.0", CultureInfo.InvariantCulture);
        }

        /// <summary>Reads everything from the car (read only). Throws only when the gateway/MGU cannot be reached.</summary>
        public static JsonObject Collect(string gateway, Action<string> log)
        {
            var output = new JsonObject
            {
                ["strumento"] = "MGU Plus - diagnostica",
                ["quando"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC",
                ["gateway"] = null,
                ["vin"] = null,
                ["mgu_ip"] = null,
                ["svk"] = new JsonArray(),
                ["svk_riassunto"] = null,
                ["cafd"] = new JsonArray(),
                ["hardware"] = null,
                ["seriale"] = null,
                ["ident"] = new JsonObject(),
                ["dtc"] = new JsonArray(),
                ["variante"] = null,
                ["batteria"] = null,
            };
            string gw = gateway;
            string? foundVin = null;
            if (string.IsNullOrEmpty(gateway) || gateway == "auto")
            {
                log("Cerco il gateway ENET (broadcast UDP 6811)...");
                List<GatewayInfo> gws = Discovery.Discover();
                if (gws.Count == 0)
                {
                    throw new InvalidOperationException("Nessun gateway ENET ha risposto. Controlla il cavo ENET, che sia nella presa OBD e che il quadro sia acceso in diagnosi.");
                }
                gw = gws[0].Ip;
                foundVin = gws[0].Vin.Length > 0 ? gws[0].Vin : null;
                log("Gateway trovato: " + gw + (foundVin != null ? " | VIN " + foundVin : ""));
            }
            output["gateway"] = gw;
            var client = new EnetClient(gw);
            client.Connect();
            try
            {
                log("Leggo le versioni software (SVK)...");
                Svk svk = Diag.ReadSvk(client);
                output["svk"] = new JsonArray(svk.Records.Select(r => (JsonNode?)JsonValue.Create(r.ToString())).ToArray());
                output["svk_riassunto"] = svk.Summary();
                output["cafd"] = new JsonArray(svk.AllNamed("CAFD").Select(r => (JsonNode?)JsonValue.Create(r.ToString())).ToArray());
                string hw = string.Join(", ", svk.AllNamed("HWEL").Select(r => r.ToString()));
                output["hardware"] = hw.Length > 0 ? hw : null;
                log("  " + svk.Records.Count + " record software, " + svk.AllNamed("CAFD").Count + " CAFD.");
                try
                {
                    Variant v = Diag.DetectVariant(svk);
                    output["variante"] = new JsonObject
                    {
                        ["code"] = v.Code,
                        ["family"] = v.Family,
                        ["confidence"] = v.Confidence,
                        ["software"] = v.Software,
                        ["it"] = v.It,
                        ["en"] = v.En,
                    };
                    log("  Variante: " + v.It);
                }
                catch (Exception e)
                {
                    log("  (riconoscimento variante saltato: " + e.Message + ")");
                }
                try
                {
                    double? volts = Diag.ReadBattery(client);
                    output["batteria"] = volts;
                    log("  Batteria: " + (volts != null ? V1(volts.Value) + " V" : "non leggibile"));
                }
                catch (Exception e) when (e is HsfzError || e is IOException || e is System.Net.Sockets.SocketException)
                {
                    log("  (batteria non letta: " + e.Message + ")");
                }
                string? vin = Text(ReadDid(client, 0xF190));
                output["vin"] = vin ?? foundVin;
                output["seriale"] = Text(ReadDid(client, 0xF18C));
                log("  VIN " + ((string?)output["vin"] ?? "?") + " | seriale " + ((string?)output["seriale"] ?? "?"));
                try
                {
                    string[] ips = Diag.ReadMguIp(client);
                    output["mgu_ip"] = new JsonArray(ips.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
                    log("  IP MGU: " + string.Join(", ", ips));
                }
                catch (HsfzError e)
                {
                    log("  (IP MGU non letto: " + e.Message + ")");
                }
                log("Leggo gli identificativi 0xF100-0xF1FF (part number ecc.)...");
                var ident = new JsonObject();
                for (int d = 0xF100; d < 0xF200; d++)
                {
                    byte[]? body = ReadDid(client, d);
                    if (body != null && body.Length > 0)
                    {
                        ident[d.ToString("X4")] = new JsonObject { ["hex"] = Convert.ToHexString(body).ToLowerInvariant(), ["testo"] = Text(body) };
                    }
                }
                output["ident"] = ident;
                log("  " + ident.Count + " identificativi presenti.");
                try
                {
                    log("Leggo la memoria errori (DTC)...");
                    List<string> dtcs = Diag.ReadDtcs(client);
                    output["dtc"] = new JsonArray(dtcs.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
                    log("  " + dtcs.Count + " codici di errore.");
                }
                catch (HsfzError e)
                {
                    log("  (DTC non letti: " + e.Message + ")");
                }
            }
            finally
            {
                client.Close();
            }
            return output;
        }

        private static List<string> Strings(JsonNode? node)
        {
            return node is JsonArray a ? a.Select(x => x?.ToString() ?? "").ToList() : new List<string>();
        }

        public static string ReportText(JsonObject d)
        {
            JsonObject v = d["variante"] as JsonObject ?? new JsonObject();
            List<string> ips = Strings(d["mgu_ip"]);
            double? battery = d["batteria"] == null ? null : (double?)d["batteria"]!.GetValue<double>();
            string? S(string key)
            {
                string? t = d[key]?.ToString();
                return string.IsNullOrEmpty(t) ? null : t;
            }
            string? VS(string key)
            {
                string? t = v[key]?.ToString();
                return string.IsNullOrEmpty(t) ? null : t;
            }
            var lines = new List<string>
            {
                "MGU Plus - diagnostica completa della vettura (sola lettura)",
                "============================================================",
                "Quando:   " + S("quando"),
                "Gateway:  " + (S("gateway") ?? "?"),
                "VIN:      " + (S("vin") ?? "?"),
                "IP MGU:   " + (ips.Count > 0 ? string.Join(", ", ips) : "?"),
                "Seriale:  " + (S("seriale") ?? "?"),
                "Hardware: " + (S("hardware") ?? "?"),
                "Batteria: " + (battery != null ? V1(battery.Value) + " V" : "non leggibile"),
                "",
                "VARIANTE RICONOSCIUTA",
                "  " + (VS("it") ?? "non disponibile"),
                "  (certezza: " + (VS("confidence") ?? "?") + ")",
                "",
                "CAFD (codifica):",
            };
            List<string> cafd = Strings(d["cafd"]);
            lines.AddRange((cafd.Count > 0 ? cafd : new List<string> { "(nessuno)" }).Select(c => "  " + c));
            lines.Add("");
            lines.Add("TUTTO IL SOFTWARE (SVK):");
            List<string> svk = Strings(d["svk"]);
            lines.AddRange((svk.Count > 0 ? svk : new List<string> { "(non letto)" }).Select(r => "  " + r));
            lines.Add("");
            lines.Add("IDENTIFICATIVI 0xF100-0xF1FF:");
            if (d["ident"] is JsonObject ident && ident.Count > 0)
            {
                foreach (KeyValuePair<string, JsonNode?> kv in ident.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    string t = kv.Value?["testo"]?.ToString() ?? "";
                    string h = kv.Value?["hex"]?.ToString() ?? "";
                    bool printable = t.Length <= 40 && t.Any(char.IsLetterOrDigit) && t.All(c => c >= 32 && c < 127);
                    lines.Add("  " + kv.Key + ": " + (printable ? t : h));
                }
            }
            else
            {
                lines.Add("  (nessuno)");
            }
            List<string> dtc = Strings(d["dtc"]);
            lines.Add("");
            lines.Add("ERRORI (DTC) al momento della lettura (" + dtc.Count + "):");
            lines.Add("  " + (dtc.Count > 0 ? string.Join(", ", dtc) : "nessuno"));
            lines.Add("");
            lines.Add("Nota: tutte letture 0x22/0x19. Nessuna scrittura, nessuna sessione di");
            lines.Add("programmazione, nessun SecurityAccess. La vettura non è stata modificata.");
            return string.Join("\n", lines) + "\n";
        }

        private static void WriteText(string path, string text)
        {
            File.WriteAllText(path, text.Replace("\n", "\r\n"), new UTF8Encoding(false));
        }

        /// <summary>Reads and writes the report; Code 0 report written, 1 not even connected (report of the failure written).</summary>
        public static Outcome Run(string gateway, Action<string>? echo = null)
        {
            string folder = AppPaths.Diagnostics;
            Directory.CreateDirectory(folder);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var logLines = new List<string>();
            void log(string m)
            {
                logLines.Add(m);
                echo?.Invoke(m);
            }
            JsonObject data;
            try
            {
                data = Collect(gateway, log);
            }
            catch (Exception e)
            {
                log("ERRORE: " + e.Message);
                string failed = Path.Combine(folder, "diagnostica-NON-RIUSCITA-" + stamp + ".txt");
                WriteText(failed, "MGU Plus - diagnostica NON riuscita\n===================================\n\n"
                    + string.Join("\n", logLines) + "\n\n"
                    + "Controlla: cavo ENET nella presa OBD, quadro in diagnosi (3 pressioni\n"
                    + "rapide di Start/Stop), e riprova.\n");
                return new Outcome { Code = 1, Path = failed };
            }
            string vinText = data["vin"]?.ToString() ?? "";
            if (vinText.Length == 0)
            {
                vinText = "SENZA-VIN";
            }
            string vin = new string(vinText.Where(char.IsLetterOrDigit).ToArray());
            if (vin.Length == 0)
            {
                vin = "SENZA-VIN";
            }
            string baseName = Path.Combine(folder, "diagnostica-" + vin + "-" + stamp);
            WriteText(baseName + ".txt", ReportText(data) + "\n--- registro della lettura ---\n" + string.Join("\n", logLines) + "\n");
            var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            File.WriteAllText(baseName + ".json", data.ToJsonString(options), new UTF8Encoding(false));
            return new Outcome { Code = 0, Path = baseName + ".txt" };
        }
    }
}
