using System.Text;

namespace TTU.DayOff.JP.Patcher;

/// <summary>Minimal reader for Valve's KeyValues text format (libraryfolders.vdf, appmanifest_*.acf).</summary>
internal static class Vdf
{
    /// <summary>
    /// Nesting deeper than any file Steam writes (a few levels) is not read: the rest of the text is ignored, so that a
    /// damaged or hostile file cannot exhaust the stack.
    /// </summary>
    internal const int MaxDepth = 64;

    /// <summary>Parses the text into nested dictionaries (keys are case-insensitive, values are string or dictionary).</summary>
    public static Dictionary<string, object> Parse(string text)
    {
        int pos = 0;
        return ReadObject(text, ref pos, depth: 0);
    }

    /// <summary>Finds the first value with the given key anywhere in the tree (depth-first).</summary>
    public static string? Find(Dictionary<string, object> node, string key)
    {
        if (node.TryGetValue(key, out var v) && v is string s) return s;
        foreach (var child in node.Values)
        {
            if (child is Dictionary<string, object> d)
            {
                var found = Find(d, key);
                if (found != null) return found;
            }
        }
        return null;
    }

    private static Dictionary<string, object> ReadObject(string text, ref int pos, int depth)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            SkipWhitespaceAndComments(text, ref pos);
            if (pos >= text.Length) return result;
            char c = text[pos];
            if (c == '}')
            {
                pos++;
                if (depth > 0) return result;
                continue;
            }
            string? key = ReadToken(text, ref pos);
            if (key == null) return result;
            SkipWhitespaceAndComments(text, ref pos);
            if (pos >= text.Length) return result;
            if (text[pos] == '{')
            {
                pos++;
                if (depth >= MaxDepth)
                {
                    pos = text.Length; // every level returns what it has read so far
                    return result;
                }
                result[key] = ReadObject(text, ref pos, depth + 1);
            }
            else
            {
                string? value = ReadToken(text, ref pos);
                if (value == null) return result;
                result.TryAdd(key, value);
            }
        }
    }

    private static string? ReadToken(string text, ref int pos)
    {
        if (pos >= text.Length) return null;
        if (text[pos] == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < text.Length && text[pos] != '"')
            {
                char c = text[pos++];
                if (c == '\\' && pos < text.Length)
                {
                    char e = text[pos++];
                    sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => e });
                }
                else
                {
                    sb.Append(c);
                }
            }
            pos++; // closing quote
            return sb.ToString();
        }
        int start = pos;
        while (pos < text.Length && !char.IsWhiteSpace(text[pos]) && text[pos] != '{' && text[pos] != '}' && text[pos] != '"') pos++;
        return pos > start ? text.Substring(start, pos - start) : null;
    }

    private static void SkipWhitespaceAndComments(string text, ref int pos)
    {
        while (pos < text.Length)
        {
            if (char.IsWhiteSpace(text[pos])) { pos++; continue; }
            if (text[pos] == '/' && pos + 1 < text.Length && text[pos + 1] == '/')
            {
                while (pos < text.Length && text[pos] != '\n') pos++;
                continue;
            }
            break;
        }
    }
}
