using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MguPlus.Core
{
    /// <summary>
    /// The window texts and log lines in Italian (port of i18n.py with locales/it.json): English is the source,
    /// "strings" translates whole texts, "logs" whole log messages with {0}, {1}... fields, "log_values" only the
    /// exact captured values. Unmatched lines (frames, remote output, third-party errors) stay as they are.
    /// </summary>
    public sealed class Translator
    {
        private readonly Dictionary<string, string> _strings = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly List<(Regex pattern, string target)> _patterns = new List<(Regex, string)>();
        private static readonly Regex Field = new Regex(@"(\{\d+\})", RegexOptions.CultureInvariant);
        private static readonly Regex Line = new Regex(@"\A(\[\d{2}:\d{2}:\d{2}\] )?(.*?)(\r?\n)?\z", RegexOptions.CultureInvariant | RegexOptions.Singleline);

        public string Name { get; } = "English";

        public Translator(byte[]? catalog)
        {
            if (catalog == null)
            {
                return;
            }
            using JsonDocument doc = JsonDocument.Parse(catalog);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String)
            {
                Name = name.GetString() ?? Name;
            }
            if (root.TryGetProperty("strings", out JsonElement strings) && strings.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty p in strings.EnumerateObject())
                {
                    _strings[p.Name] = p.Value.GetString() ?? p.Name;
                }
            }
            if (root.TryGetProperty("log_values", out JsonElement values) && values.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty p in values.EnumerateObject())
                {
                    _values[p.Name] = p.Value.GetString() ?? p.Name;
                }
            }
            if (root.TryGetProperty("logs", out JsonElement logs) && logs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in logs.EnumerateArray())
                {
                    string source = item.GetProperty("source").GetString() ?? "";
                    string target = item.GetProperty("translation").GetString() ?? "";
                    // {0}, {1}, ... are data fields, never regex code
                    var expression = new StringBuilder(@"\A");
                    foreach (string part in Field.Split(source))
                    {
                        expression.Append(Regex.IsMatch(part, @"\A\{\d+\}\z") ? "(.*?)" : Regex.Escape(part));
                    }
                    expression.Append(@"\z");
                    _patterns.Add((new Regex(expression.ToString(), RegexOptions.CultureInvariant), target));
                }
            }
        }

        /// <summary>The Italian catalog embedded in the program.</summary>
        public static Translator Italian()
        {
            return new Translator(Assets.Resource("locales/it.json"));
        }

        public static readonly Translator English = new Translator(null);

        public int StringCount => _strings.Count;
        public int PatternCount => _patterns.Count;

        public string T(string source)
        {
            return _strings.TryGetValue(source, out string? t) ? t : source;
        }

        /// <summary>One message (no timestamp, no line break) in this language; unchanged when nothing matches.</summary>
        public string Message(string original)
        {
            string translated = T(original);
            if (translated != original)
            {
                return translated;
            }
            foreach ((Regex pattern, string target) in _patterns)
            {
                Match found = pattern.Match(original);
                if (found.Success)
                {
                    var groups = new List<string>();
                    for (int g = 1; g < found.Groups.Count; g++)
                    {
                        string v = found.Groups[g].Value;
                        groups.Add(_values.TryGetValue(v, out string? tv) ? tv : v);
                    }
                    return Format(target, groups);
                }
            }
            return original;
        }

        /// <summary>Python str.format with positional {n} fields ({{ and }} are literal braces).</summary>
        public static string Format(string template, IList<string> args)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < template.Length; i++)
            {
                char c = template[i];
                if (c == '{' && i + 1 < template.Length && template[i + 1] == '{')
                {
                    sb.Append('{');
                    i++;
                }
                else if (c == '}' && i + 1 < template.Length && template[i + 1] == '}')
                {
                    sb.Append('}');
                    i++;
                }
                else if (c == '{')
                {
                    int close = template.IndexOf('}', i);
                    string index = close > i ? template.Substring(i + 1, close - i - 1) : "";
                    if (int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n < args.Count)
                    {
                        sb.Append(args[n]);
                        i = close;
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// The log text in this language, line by line (i18n.py log with keep_original=False): an optional
        /// "[HH:MM:SS] " stamp and the leading blanks are kept, the message is translated.
        /// </summary>
        public string Log(string text)
        {
            var sb = new StringBuilder();
            foreach (string line in SplitKeepEnds(text))
            {
                Match m = Line.Match(line);
                if (!m.Success)
                {
                    sb.Append(line);
                    continue;
                }
                string stamp = m.Groups[1].Value;
                string message = m.Groups[2].Value;
                string ending = m.Groups[3].Value;
                string original = message.TrimStart();
                string leading = message.Substring(0, message.Length - original.Length);
                string translated = Message(original);
                if (translated != original)
                {
                    sb.Append(stamp).Append(leading).Append(translated).Append(ending);
                }
                else
                {
                    sb.Append(line);
                }
            }
            return sb.ToString();
        }

        private static IEnumerable<string> SplitKeepEnds(string text)
        {
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    yield return text.Substring(start, i - start + 1);
                    start = i + 1;
                }
            }
            if (start < text.Length)
            {
                yield return text.Substring(start);
            }
        }
    }
}
