using BepInEx.Configuration;

namespace TTU.DayOff.JP
{
    /// <summary>Clean-up of values from the settings file (no Unity code, so that it can be tested on its own).</summary>
    internal static class ConfigValues
    {
        /// <summary>A value without surrounding spaces and quotes (Explorer's "Copy as path" adds quotes).</summary>
        public static string Unquote(string value) => (value ?? string.Empty).Trim().Trim('"').Trim();

        /// <summary>
        /// Stores a path setting without its quotes, so that the settings file gets it without them. BepInEx reads a
        /// quoted Windows path with its quotes, writes them back escaped (\"C:\...\") and at the next start, no longer
        /// seeing a Windows path, reads the path's backslashes as escapes ("\f", "\n", "\t" in C:\fonts\new\tanaka\):
        /// the file would be found until the settings are next saved and not after that. An unquoted Windows path is
        /// written and read back as it is. Returns whether the value was changed.
        /// </summary>
        public static bool StoreUnquoted(ConfigEntry<string> entry)
        {
            string value = entry.Value ?? string.Empty;
            string unquoted = Unquote(value);
            if (unquoted.Length == 0 || unquoted == value) return false;
            entry.Value = unquoted;
            return true;
        }
    }
}
