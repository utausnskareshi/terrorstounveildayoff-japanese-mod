using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// Japanese translation data loaded from ja.json.
    /// The file never contains the game's original English text:
    ///  - "tables": Unity Localization entries keyed by table collection name and numeric entry id
    ///  - "texts":  hard-coded scene strings keyed by a 64-bit FNV-1a hash of the normalized English text
    /// </summary>
    internal sealed class Translation
    {
        private readonly Dictionary<string, Dictionary<long, string>> _tables =
            new Dictionary<string, Dictionary<long, string>>(StringComparer.Ordinal);
        private readonly Dictionary<ulong, string> _texts = new Dictionary<ulong, string>();
        private readonly List<string> _warnings = new List<string>();

        public string Version { get; private set; } = "?";
        public string GameBuild { get; private set; } = "?";
        public int TableEntryCount { get; private set; }
        public int TextCount => _texts.Count;

        /// <summary>All distinct characters used by the translation (for pre-rendering font glyphs).</summary>
        public string AllCharacters { get; private set; } = string.Empty;

        /// <summary>What Load skipped (parts of the file that are not in the expected form); empty for a good file.</summary>
        public IList<string> Warnings => _warnings.AsReadOnly();

        public static Translation Empty => new Translation();

        /// <summary>
        /// Reads ja.json. A file that cannot be read, is not JSON, or contains no translation at all throws (the plugin
        /// then stays off); single items in the wrong form are skipped and reported in <see cref="Warnings"/>.
        /// </summary>
        public static Translation Load(string path)
        {
            var tr = new Translation();
            var root = MiniJson.Parse(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
            if (root == null) throw new FormatException("ja.json root must be an object");

            if (root.TryGetValue("meta", out var metaObj) && metaObj is Dictionary<string, object> meta)
            {
                if (meta.TryGetValue("version", out var v) && v is string vs) tr.Version = vs;
                if (meta.TryGetValue("gameBuild", out var b) && b is string bs) tr.GameBuild = bs;
            }

            var chars = new HashSet<char>();
            if (!root.TryGetValue("tables", out var tablesObj) || !(tablesObj is Dictionary<string, object> tables))
            {
                tr._warnings.Add("\"tables\" is missing or not an object: no string-table text is translated.");
            }
            else
            {
                foreach (var t in tables)
                {
                    // Unity Localization refuses an empty table name (a request for it throws).
                    if (string.IsNullOrWhiteSpace(t.Key))
                    {
                        tr._warnings.Add("A table without a name was skipped.");
                        continue;
                    }
                    if (!(t.Value is Dictionary<string, object> entries))
                    {
                        tr._warnings.Add($"Table '{t.Key}' is not an object and was skipped.");
                        continue;
                    }
                    var dict = new Dictionary<long, string>();
                    int skipped = 0;
                    foreach (var e in entries)
                    {
                        if (!(e.Value is string s) || s.Length == 0 ||
                            !long.TryParse(e.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id))
                        {
                            skipped++;
                            continue;
                        }
                        dict[id] = s;
                        foreach (char c in s) chars.Add(c);
                    }
                    if (skipped > 0) tr._warnings.Add($"Table '{t.Key}': {skipped} entr{(skipped == 1 ? "y" : "ies")} without a numeric id or a text skipped.");
                    tr._tables[t.Key] = dict;
                    tr.TableEntryCount += dict.Count;
                }
            }

            if (!root.TryGetValue("texts", out var textsObj) || !(textsObj is Dictionary<string, object> texts))
            {
                tr._warnings.Add("\"texts\" is missing or not an object: no scene text is translated.");
            }
            else
            {
                int skipped = 0;
                foreach (var e in texts)
                {
                    if (!(e.Value is string s) || s.Length == 0 ||
                        !ulong.TryParse(e.Key, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong h))
                    {
                        skipped++;
                        continue;
                    }
                    tr._texts[h] = s;
                    foreach (char c in s) chars.Add(c);
                }
                if (skipped > 0) tr._warnings.Add($"{skipped} text{(skipped == 1 ? "" : "s")} without a hexadecimal key or a text skipped.");
            }

            if (tr.TableEntryCount + tr.TextCount == 0)
                throw new FormatException("ja.json contains no translation. " + string.Join(" ", tr._warnings.ToArray()));

            var sb = new StringBuilder(chars.Count);
            foreach (char c in chars)
            {
                if (c > 0x7F && !char.IsSurrogate(c)) sb.Append(c);
            }
            tr.AllCharacters = sb.ToString();
            return tr;
        }

        public bool HasTable(string tableCollectionName) => _tables.ContainsKey(tableCollectionName);

        /// <summary>Names of the string-table collections in ja.json (never empty or blank).</summary>
        public ICollection<string> TableNames => _tables.Keys;

        public bool TryGetTableEntry(string tableCollectionName, long id, out string value)
        {
            value = null;
            return tableCollectionName != null
                && _tables.TryGetValue(tableCollectionName, out var d)
                && d.TryGetValue(id, out value);
        }

        /// <summary>Looks up a hard-coded English string. Cheap rejection for strings without ASCII letters.</summary>
        public bool TryTranslateText(string english, out string japanese)
        {
            japanese = null;
            if (_texts.Count == 0 || string.IsNullOrEmpty(english) || english.Length > 4000) return false;
            if (!TextKey.HasAsciiLetter(english)) return false;
            return _texts.TryGetValue(TextKey.Hash(english), out japanese);
        }
    }

    /// <summary>Normalization + hashing shared with tools/ttu_text.py (must stay byte-for-byte identical).</summary>
    internal static class TextKey
    {
        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;
        private static readonly char[] EdgeWhitespace = { ' ', '\t', '\n', '\r' };

        public static string Normalize(string s)
        {
            if (s.IndexOf('\r') >= 0) s = s.Replace("\r\n", "\n");
            return s.Trim(EdgeWhitespace);
        }

        public static ulong Hash(string s)
        {
            string n = Normalize(s);
            ulong h = FnvOffset;
            for (int i = 0; i < n.Length; i++)
            {
                h ^= n[i];
                h *= FnvPrime;
            }
            return h;
        }

        public static bool HasAsciiLetter(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) return true;
            }
            return false;
        }
    }
}
