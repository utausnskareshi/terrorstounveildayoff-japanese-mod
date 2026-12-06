namespace TTU.DayOff.JP
{
    /// <summary>TextMeshPro rich-text helpers (no Unity code, so that they can be tested on their own).</summary>
    internal static class RichText
    {
        /// <summary>Longest tag that is still treated as one ("&lt;align=center&gt;" has 14 characters).</summary>
        public const int MaxTagLength = 64;

        /// <summary>
        /// True when the text ends in a rich-text tag that is not closed yet ("…&lt;align=cen"): TMP shows such a tag as
        /// text until its '&gt;' arrives. A '&lt;' that cannot start a tag ("a &lt; b", "&lt;3") does not count.
        /// </summary>
        public static bool EndsInsideTag(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            int open = s.LastIndexOf('<');
            if (open < 0 || s.Length - open > MaxTagLength) return false;
            for (int i = open + 1; i < s.Length; i++)
            {
                char c = s[i];
                bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                bool ok = i == open + 1
                    ? letter || c == '/' || c == '#'
                    : letter || (c >= '0' && c <= '9') || "=#-_.\"'%, :+/".IndexOf(c) >= 0;
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>
        /// The text as one line, without the white space and line breaks after it (a typewriter ends each paragraph with
        /// "\n"); null when it is empty or has more than one line: a line break, "&lt;br&gt;", or the two characters "\n",
        /// which TMP also turns into a line break.
        /// </summary>
        public static string OneLine(string s)
        {
            if (s == null) return null;
            s = s.TrimEnd();
            if (s.Length == 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0 || s.IndexOf('\v') >= 0 ||
                s.IndexOf("\\n", System.StringComparison.Ordinal) >= 0 || s.IndexOf("<br", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return null;
            return s;
        }
    }
}
