using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace TTU.DayOff.JP.Patcher;

internal sealed record GameInstall(string Directory, string? BuildId);

/// <summary>Finds the Steam installation of "Terrors to Unveil - Day Off" (Steam AppID 3587490).</summary>
internal static class GameLocator
{
    public const int AppId = 3587490;
    public const string Title = "Terrors to Unveil - Day Off";
    public const string ExeName = "Terrors to Unveil - Day Off.exe";
    public const string ProcessName = "Terrors to Unveil - Day Off";
    public const string DataDirName = "Terrors to Unveil - Day Off_Data";

    public static GameInstall? Find(string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            string dir = Normalize(overrideDir.Trim().Trim('"'));
            return dir.Length > 0 && IsGameDir(dir) ? new GameInstall(ActualCase(dir), ReadBuildId(dir)) : null;
        }

        var found = FindIn(RankedLibraries(SteamRoots()));
        if (found != null) return found;

        // Fallback: the "Apps & features" entry that Steam writes for installed games.
        foreach (string dir in UninstallLocations())
        {
            if (IsGameDir(dir)) return new GameInstall(ActualCase(dir), ReadBuildId(dir));
        }
        return null;
    }

    /// <summary>The game in the first of the libraries (in the given order) whose app manifest points at a complete copy.</summary>
    internal static GameInstall? FindIn(IEnumerable<string> libraries)
    {
        foreach (string library in libraries)
        {
            string manifest = Path.Combine(library, "steamapps", $"appmanifest_{AppId}.acf");
            if (!File.Exists(manifest)) continue;
            try
            {
                var acf = Vdf.Parse(File.ReadAllText(manifest));
                string? installDir = Vdf.Find(acf, "installdir");
                if (!IsFolderName(installDir)) continue; // Steam writes a folder name, never a path
                string dir = Normalize(Path.Combine(library, "steamapps", "common", installDir!));
                if (dir.Length > 0 && IsGameDir(dir)) return new GameInstall(ActualCase(dir), Vdf.Find(acf, "buildid"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // unreadable manifest: try the next library
            }
        }
        return null;
    }

    private static bool IsFolderName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." && name.AsSpan().IndexOfAny('\\', '/', ':') < 0;

    /// <summary>
    /// The full path with every folder name spelled as it is on disk (Steam keeps its own path in lower case,
    /// which would otherwise be shown to the player).
    /// </summary>
    internal static string ActualCase(string path)
    {
        string full = Path.GetFullPath(path);
        try
        {
            var dir = new DirectoryInfo(full);
            var names = new Stack<string>();
            while (dir.Parent != null)
            {
                string name = dir.Name;
                string? onDisk = dir.Parent.EnumerateDirectories(name)
                    .Select(d => d.Name)
                    .FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
                names.Push(onDisk ?? name);
                dir = dir.Parent;
            }
            string root = dir.FullName;
            if (root.Length >= 2 && root[1] == ':') root = char.ToUpperInvariant(root[0]) + root.Substring(1);
            return Path.Combine(new[] { root }.Concat(names).ToArray());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return full;
        }
    }

    /// <summary>
    /// The game folder's path as Windows itself resolves it: without drive letters made by SUBST or a network mapping
    /// (they belong to the player's logon, and an administrator instance may not see them) and without links on the
    /// way. The given path when that cannot be determined or does not lead to the game.
    /// </summary>
    public static string FinalPath(string dir)
    {
        string? final = NativeMethods.FinalPath(dir);
        return final != null && IsGameDir(final) ? Path.TrimEndingDirectorySeparator(final) : dir;
    }

    public static bool IsGameDir(string dir) =>
        File.Exists(Path.Combine(dir, ExeName)) && Directory.Exists(Path.Combine(dir, DataDirName));

    public static bool IsGameRunning()
    {
        var running = Process.GetProcessesByName(ProcessName);
        foreach (var p in running) p.Dispose();
        return running.Length > 0;
    }

    /// <summary>Build id from steamapps\appmanifest_3587490.acf next to the game's library folder.</summary>
    private static string? ReadBuildId(string gameDir)
    {
        try
        {
            var common = Directory.GetParent(gameDir);
            var steamapps = common?.Parent;
            if (steamapps == null) return null;
            string manifest = Path.Combine(steamapps.FullName, $"appmanifest_{AppId}.acf");
            return File.Exists(manifest) ? Vdf.Find(Vdf.Parse(File.ReadAllText(manifest)), "buildid") : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Every Steam library. Those that Steam lists as holding the game (its "apps" in libraryfolders.vdf) come first,
    /// so that an old copy left in another library is not taken for the one Steam starts; the others follow in their
    /// usual order (the Steam folder itself, then the libraries as listed).
    /// </summary>
    internal static List<string> RankedLibraries(IEnumerable<string> steamRoots)
    {
        var holding = new List<string>();
        var all = new List<string>();
        foreach (string root in steamRoots)
        {
            string normalizedRoot = Normalize(root);
            if (normalizedRoot.Length == 0 || !Directory.Exists(normalizedRoot)) continue;
            AddOnce(all, normalizedRoot);

            foreach (string vdfPath in new[]
                     {
                         Path.Combine(normalizedRoot, "steamapps", "libraryfolders.vdf"),
                         Path.Combine(normalizedRoot, "config", "libraryfolders.vdf"),
                     })
            {
                List<(string Path, bool HoldsGame)> entries;
                try
                {
                    if (!File.Exists(vdfPath)) continue;
                    entries = LibraryEntries(Vdf.Parse(File.ReadAllText(vdfPath)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (var (path, holdsGame) in entries)
                {
                    string lib = Normalize(path);
                    if (lib.Length == 0) continue;
                    if (holdsGame) AddOnce(holding, lib);
                    AddOnce(all, lib);
                }
            }
        }
        return holding.Concat(all.Where(l => !holding.Contains(l, StringComparer.OrdinalIgnoreCase))).ToList();

        static void AddOnce(List<string> list, string path)
        {
            if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path);
        }
    }

    /// <summary>
    /// Both the current format ("0" { "path" "..." "apps" { "3587490" "..." } }) and the pre-2021 one
    /// ("1" "D:\\Library", which does not say which games a library holds).
    /// </summary>
    private static List<(string Path, bool HoldsGame)> LibraryEntries(Dictionary<string, object> vdf)
    {
        string appId = AppId.ToString(CultureInfo.InvariantCulture);
        var result = new List<(string, bool)>();
        foreach (var top in vdf.Values)
        {
            if (top is not Dictionary<string, object> folders) continue;
            foreach (var kv in folders)
            {
                if (kv.Value is Dictionary<string, object> entry && entry.TryGetValue("path", out var p) && p is string path)
                    result.Add((path, entry.TryGetValue("apps", out var a) && a is Dictionary<string, object> apps && apps.ContainsKey(appId)));
                else if (kv.Value is string s && int.TryParse(kv.Key, out _))
                    result.Add((s, false));
            }
        }
        return result;
    }

    private static IEnumerable<string> SteamRoots()
    {
        yield return ReadRegistry(RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", "SteamPath");
        yield return ReadRegistry(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath");
        yield return ReadRegistry(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", "InstallPath");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam");
    }

    private static IEnumerable<string> UninstallLocations()
    {
        string key = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App {AppId}";
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            string dir = Normalize(ReadRegistry(RegistryHive.LocalMachine, view, key, "InstallLocation"));
            if (dir.Length > 0) yield return dir;
        }
    }

    private static string ReadRegistry(RegistryHive hive, RegistryView view, string subKey, string name)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKey);
            return key?.GetValue(name) as string ?? string.Empty;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// The full path without a trailing separator, so that its parent is the parent folder ("" for an invalid path).
    /// A drive root keeps its separator ("C:\", not the drive-relative "C:").
    /// </summary>
    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Replace('/', '\\')));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }
}
