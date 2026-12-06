using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TTU.DayOff.JP
{
    /// <summary>Optional log of English text seen while Japanese is active (helps keep up with game updates).</summary>
    internal static class Untranslated
    {
        private static readonly HashSet<string> Seen = new HashSet<string>(StringComparer.Ordinal);
        private static string _path;

        /// <summary>English text shown while Japanese is active (scene texts, entries of tables built from English).</summary>
        public static void Report(string where, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string norm = TextKey.Normalize(text);
            if (norm.Length < 2 || !Seen.Add(norm)) return;
            Write(TextKey.Hash(text).ToString("x16"), where, norm.Replace("\n", "\\n"));
        }

        /// <summary>
        /// An entry of a preloaded Japanese table without translation. Its English text is not at hand there, so it is
        /// listed by table and id (each entry once).
        /// </summary>
        public static void ReportTableEntry(string table, long id, string key)
        {
            string where = $"table {table}/{id} ({key})";
            if (!Seen.Add("\u0001" + where)) return;
            Write("-", where, "(preloaded table entry without translation)");
        }

        private static void Write(string key, string where, string text)
        {
            try
            {
                if (_path == null) _path = Path.Combine(BepInEx.Paths.BepInExRootPath, "TTU_DayOff_JP_untranslated.txt");
                File.AppendAllText(_path, $"{key}\t{where}\t{text}\n", new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // logging must never break the game
            }
        }
    }
}
