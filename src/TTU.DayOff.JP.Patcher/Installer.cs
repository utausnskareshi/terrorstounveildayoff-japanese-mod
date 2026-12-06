using System.Diagnostics;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace TTU.DayOff.JP.Patcher;

internal enum PatchState
{
    /// <summary>Vanilla game: BepInEx and the plugin will be installed.</summary>
    NotInstalled,
    /// <summary>Installed by this tool.</summary>
    Installed,
    /// <summary>
    /// An installation or a restore was interrupted; "restore" cleans it up. Without a record (Manifest null) only the
    /// tool's own folder is left: an installation stopped before its first record, or a clean-up stopped while deleting
    /// the folder.
    /// </summary>
    Incomplete,
    /// <summary>
    /// The installation record (install.json) cannot be used: it is unparsable, or it was changed so that it no longer
    /// describes the patch's own files. "Restore" then puts the backups back and removes only files that are
    /// verifiably the patch's own (same SHA-256 as in this tool).
    /// </summary>
    Damaged,
    /// <summary>
    /// The record exists but cannot be read right now (another program has it open, or no permission). Nothing is
    /// changed until it can be read; "restore" tries again.
    /// </summary>
    Unreadable,
    /// <summary>Installed by a newer version of this tool, whose record this version does not understand.</summary>
    NewerVersion,
    /// <summary>The plugin is in the game folder but this tool did not install it (no record).</summary>
    InstalledUnmanaged,
    /// <summary>Someone else's BepInEx 5 is installed: only the plugin will be added.</summary>
    BepInEx5Present,
    /// <summary>Another mod loader is in the way (or something that is not this tool's own uses its folder name).</summary>
    Conflict,
}

/// <param name="Warning">Something the player should know before installing; shown, but it does not block.</param>
internal sealed record InspectResult(PatchState State, InstallManifest? Manifest, string? Detail, string? Warning = null);

/// <param name="KeptFiles">
/// Files and folders left in place: added by someone else, not readable, or (with a damaged record) not verifiably
/// the patch's own.
/// </param>
/// <param name="LoaderRemoved">BepInEx itself was removed, so mods kept in its folder no longer load.</param>
/// <param name="NotRestored">Files whose original could not be put back because its backup is missing or unusable.</param>
/// <param name="BehindLinks">
/// The patch's files, or originals to put back, left alone because a folder on their way became a link (junction,
/// symbolic link) after the installation: links are never followed.
/// </param>
internal sealed record RestoreResult(IReadOnlyList<string> KeptFiles, bool LoaderRemoved, IReadOnlyList<string> NotRestored, IReadOnlyList<string> BehindLinks);

/// <summary>What was installed, written to &lt;game&gt;\TTU_DayOff_JP\install.json before any file is touched.</summary>
internal sealed class InstallManifest
{
    /// <summary>Records with a higher version were written by a newer tool and are not touched.</summary>
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string State { get; set; } = "installing";
    public string PatchVersion { get; set; } = "";
    public string? GameBuildId { get; set; }
    public DateTime InstalledAtUtc { get; set; }
    /// <summary>True when BepInEx itself came with this patch (it is then removed again on restore).</summary>
    public bool InstalledLoader { get; set; }
    public List<ManifestFile> Files { get; set; } = new();
    public List<string> CreatedDirectories { get; set; } = new();

    // The lists below describe the folder before the installation. Null when not recorded.

    /// <summary>Folders inside the patch's area (BepInEx, or the plugin folder) that already existed: never removed.</summary>
    public List<string>? ExistingDirectories { get; set; }
    /// <summary>Files and links inside the patch's area that already existed: never reported as added later.</summary>
    public List<string>? ExistingFiles { get; set; }
    /// <summary>
    /// Files at paths that BepInEx or the plugin write while the game runs which already existed (an older BepInEx
    /// configuration, logs, ...): backed up during the installation and put back on restore.
    /// </summary>
    public List<string>? PreservedFiles { get; set; }
    /// <summary>The game's saved-language values that were already Japanese (7) before the installation.</summary>
    public List<string>? JapaneseLocaleValues { get; set; }
}

internal sealed class ManifestFile
{
    public string Path { get; set; } = "";
    public string? Sha256 { get; set; }
    /// <summary>A file was already there; it was backed up and is put back on restore.</summary>
    public bool Replaced { get; set; }
}

/// <summary>
/// Installs and removes the patch. Every change is recorded first so it can always be undone. Links (junctions,
/// symbolic links) inside the game folder and in the tool's own folder are never followed, and a file that shares its
/// data with another name (hard link) never has its attributes changed: each path is checked right before it is used.
/// An administrator process additionally turns on Windows' RedirectionGuard (see Program), so that a junction swapped
/// in between the check and the use by a non-administrator is not followed either.
/// </summary>
internal sealed class Installer
{
    public const string StateDirName = "TTU_DayOff_JP";
    public const string PluginDllName = "TTU.DayOff.JP.dll";
    private const string ManifestName = "install.json";
    private const string BackupDirName = "backup";
    /// <summary>Written when BepInEx comes with the patch, so that a damaged or lost record can still be cleaned up correctly.</summary>
    private const string LoaderMarkerName = "bepinex-installed.txt";
    /// <summary>The same for a plugin-only installation (someone else's BepInEx 5).</summary>
    private const string PluginMarkerName = "plugin-installed.txt";
    private const string TempSuffix = ".ttu-new";
    private const string InstalledState = "installed";
    /// <summary>Restore finished; only the record itself is left to delete.</summary>
    internal const string RestoredState = "restored";
    /// <summary>Restore started (and, if still there, was interrupted).</summary>
    internal const string RestoringState = "restoring";

    // The game's PlayerPrefs (language index 7 = Japanese, 3 = English).
    private const string GamePrefsKey = @"Software\DefaultCompany\Terrors to Unveil - Day Off";
    private const string LocaleValuePrefix = "LocaleKey_h";
    private const int JapaneseLocaleIndex = 7;
    private const int EnglishLocaleIndex = 3;

    /// <summary>The loader's files that go directly into the game folder; every other file of the patch goes into BepInEx\.</summary>
    private static readonly string[] RootLoaderFiles = { "winhttp.dll", "doorstop_config.ini", ".doorstop_version" };

    // Written while the game runs (not part of the payload). Paths are relative to the game folder; '*' is a wildcard
    // in the file name. Written by BepInEx and Doorstop: removed on restore only when BepInEx came with the patch.
    private static readonly string[] LoaderGeneratedFiles =
    {
        @"BepInEx\config\BepInEx.cfg",
        @"BepInEx\LogOutput.log",
        @"BepInEx\LogOutput.log.*", // when a second game instance holds LogOutput.log
        "preloader_*.log", // the preloader's crash log
        "output_log.txt", // Doorstop with redirect_output_log = true
    };
    private static readonly string[] LoaderGeneratedDirectories = { @"BepInEx\cache", @"BepInEx\DumpedAssemblies" };
    // Written by the plugin. BepInEx\TTU_JP_dev is written only by the developer's builds of the plugin (an in-game test
    // harness that is not part of this source code); a restore removes it like the plugin's other files.
    private static readonly string[] PluginGeneratedFiles =
    {
        @"BepInEx\config\ttu.dayoff.japanese.cfg",
        @"BepInEx\TTU_DayOff_JP_untranslated.txt",
    };
    private static readonly string[] PluginGeneratedDirectories = { @"BepInEx\TTU_JP_dev" };

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly EnumerationOptions ListOptions = new()
    {
        AttributesToSkip = 0,
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
    };

    private readonly string _root;
    /// <summary>The root with exactly one trailing separator ("C:\Games\X\", but "D:\" for a drive root).</summary>
    private readonly string _rootPrefix;
    /// <summary>Why the record could not be read at the last Inspect (state Unreadable).</summary>
    private Exception? _readError;

    public Installer(string gameDir)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameDir));
        _rootPrefix = Path.EndsInDirectorySeparator(_root) ? _root : _root + "\\";
    }

    private string StateDir => Path.Combine(_root, StateDirName);
    private string ManifestPath => Path.Combine(StateDir, ManifestName);
    private string BackupDir => Path.Combine(StateDir, BackupDirName);
    private string LoaderMarkerPath => Path.Combine(StateDir, LoaderMarkerName);
    private string PluginMarkerPath => Path.Combine(StateDir, PluginMarkerName);
    private string BackupPath(string relative) => Path.Combine(BackupDir, relative);

    /// <summary>For the tool's own constant paths, and for checks that only look.</summary>
    private string Full(string relative) => Path.Combine(_root, relative);

    private string Relative(string full) => Path.GetRelativePath(_root, full);

    // -------------------------------------------------------------------------------------------------------------
    // State

    public InspectResult Inspect()
    {
        _readError = null;
        // The tool's own folder: a link there is never used (nothing is read or written through it, nor deleted).
        if (IsLink(StateDir))
        {
            return Conflict($"ゲームのフォルダにある「{StateDirName}」がリンク（ジャンクションなど）になっています。" +
                            "このツールはリンクの先を扱わないため、続行できません。リンクを削除してからお試しください。");
        }
        switch (LoadManifest(out var manifest, out string? problem))
        {
            case ManifestStatus.Ok:
                return new InspectResult(manifest!.State == InstalledState ? PatchState.Installed : PatchState.Incomplete, manifest, null);
            case ManifestStatus.Damaged:
                return new InspectResult(PatchState.Damaged, null, problem);
            case ManifestStatus.Unreadable:
                return new InspectResult(PatchState.Unreadable, null, problem);
            case ManifestStatus.Newer:
                return new InspectResult(PatchState.NewerVersion, null, null);
        }
        if (File.Exists(LoaderMarkerPath) || File.Exists(PluginMarkerPath))
            return new InspectResult(PatchState.Damaged, null, "日本語化の記録ファイル（install.json）が見つかりません。");
        if (File.Exists(Full(Path.Combine(Payload.PluginDir, PluginDllName))))
            return new InspectResult(PatchState.InstalledUnmanaged, null, null);
        if (Directory.Exists(StateDir))
        {
            return IsLeftover()
                ? new InspectResult(PatchState.Incomplete, null, null)
                : Conflict($"ゲームのフォルダに、このツールが作ったものではない「{StateDirName}」フォルダがあります。" +
                           "このツールはこの名前のフォルダを使うため、名前を変えるか移動してからお試しください。");
        }

        bool proxy = File.Exists(Full("winhttp.dll")) || File.Exists(Full("doorstop_config.ini"));
        string core = Full(@"BepInEx\core");
        if (File.Exists(Path.Combine(core, "BepInEx.Core.dll")) || File.Exists(Path.Combine(core, "BepInEx.Unity.Mono.dll")))
            return Conflict("BepInEx 6 が導入されています。このパッチは BepInEx 5 用のため、このままでは日本語化できません。");
        string bepinex = Path.Combine(core, "BepInEx.dll");
        if (File.Exists(bepinex))
        {
            FileVersionInfo version;
            try
            {
                version = FileVersionInfo.GetVersionInfo(bepinex);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Conflict("導入済みの BepInEx を確認できませんでした。\n詳細: " + e.Message);
            }
            if (version.FileMajorPart != 5)
                return Conflict($"BepInEx {version.FileVersion} が導入されています。このパッチは BepInEx 5 用のため、このままでは日本語化できません。");
            if (!proxy)
                return Conflict("BepInEx のフォルダはありますが、起動に必要なファイル（winhttp.dll）が見つかりません。BepInEx を正しく導入し直すか、削除してからお試しください。");
            return new InspectResult(PatchState.BepInEx5Present, null, $"BepInEx {version.FileVersion}", InstallWarning(existingLoader: true));
        }
        if (proxy)
            return Conflict("ゲームのフォルダに別の MOD ローダー（winhttp.dll / doorstop_config.ini）が見つかりました。競合を避けるため、日本語化できません。");
        foreach (string other in new[] { "version.dll", "winmm.dll" })
        {
            if (File.Exists(Full(other)))
                return Conflict($"ゲームのフォルダに別の MOD ローダー（{other}）が見つかりました。競合を避けるため、日本語化できません。");
        }
        return new InspectResult(PatchState.NotInstalled, null, null, InstallWarning(existingLoader: false));

        static InspectResult Conflict(string message) => new(PatchState.Conflict, null, message);
    }

    /// <summary>
    /// True when the tool's folder holds only what an interrupted run leaves without a record: copies in backup\ (of
    /// files at the patch's or the game's generated paths), a temporary record, folders. No links, nothing unreadable.
    /// </summary>
    private bool IsLeftover()
    {
        var unreadable = new List<string>();
        var entries = Walk(StateDir, unreadable);
        if (unreadable.Count > 0) return false;
        string tempManifest = ManifestPath + TempSuffix;
        string backupPrefix = BackupDir + "\\";
        foreach (var e in entries)
        {
            if (e.IsLink) return false;
            if (e.IsDirectory || e.Path.Equals(tempManifest, StringComparison.OrdinalIgnoreCase)) continue;
            if (!e.Path.StartsWith(backupPrefix, StringComparison.OrdinalIgnoreCase)) return false;
            string rel = e.Path.Substring(backupPrefix.Length);
            if (!IsPatchFilePath(rel) && !IsGeneratedPath(rel)) return false;
        }
        return true;
    }

    /// <summary>Things that would keep the plugin from working after the installation.</summary>
    private string? InstallWarning(bool existingLoader)
    {
        var warnings = new List<string>();
        if (existingLoader && DoorstopDisabled())
            warnings.Add("doorstop_config.ini で BepInEx が無効（enabled = false）になっています。このままでは、日本語化しても日本語になりません。");
        string? copy = FindOtherPluginCopy();
        if (copy != null)
            warnings.Add($"別の場所にも日本語化プラグインがあります（{copy}）。二重に読み込まれないよう、削除してから日本語化してください。");
        return warnings.Count == 0 ? null : string.Join("\n", warnings);
    }

    private bool DoorstopDisabled()
    {
        try
        {
            foreach (string raw in File.ReadLines(Full("doorstop_config.ini")))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
                if (line.Substring(0, eq).Trim().Equals("enabled", StringComparison.OrdinalIgnoreCase))
                    return line.Substring(eq + 1).Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // not readable: no warning
        }
        return false;
    }

    private string? FindOtherPluginCopy()
    {
        string? plugins = Resolve(@"BepInEx\plugins");
        if (plugins == null || !Directory.Exists(plugins) || IsLink(plugins)) return null;
        string own = Full(Payload.PluginDir) + "\\";
        foreach (var e in Walk(plugins))
        {
            if (!e.IsDirectory && !e.IsLink && Path.GetFileName(e.Path).Equals(PluginDllName, StringComparison.OrdinalIgnoreCase) &&
                !e.Path.StartsWith(own, StringComparison.OrdinalIgnoreCase))
                return Relative(e.Path);
        }
        return null;
    }

    /// <summary>True when files can be created in the game folder without administrator rights.</summary>
    public bool CanWrite()
    {
        try
        {
            string probe = Path.Combine(_root, $".ttu-write-test-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    // -------------------------------------------------------------------------------------------------------------
    // Install

    public void Apply(Payload payload, string? gameBuildId, IProgress<string>? progress)
    {
        var state = Inspect();
        bool withLoader = state.State switch
        {
            PatchState.NotInstalled => true,
            PatchState.BepInEx5Present => false,
            _ => throw new InvalidOperationException(state.Detail ?? "現在の状態では日本語化できません。"),
        };
        // The loader's trigger files go in last (and come out first), so that an interrupted installation never
        // leaves a half-installed BepInEx that the game would start.
        var files = payload.Files.Where(f => withLoader || f.IsPluginFile).OrderBy(f => TriggerRank(f.RelativePath)).ToList();
        foreach (var file in files)
        {
            // A record naming any other place would be refused as damaged (Validate).
            if (!IsPatchFilePath(file.RelativePath))
                throw new InvalidDataException($"このツールの中のファイルの配置が正しくありません（{file.RelativePath}）。配布ページからダウンロードし直してください。");
            string? dest = Resolve(file.RelativePath);
            if (dest == null || IsLink(dest))
                throw new InvalidOperationException($"ゲームのフォルダの中にリンク（ジャンクションなど）があるため、日本語化できません（{file.RelativePath}）。");
            if (File.Exists(dest) && NativeMethods.HardLinkCount(dest) > 1)
                throw new InvalidOperationException($"ゲームのフォルダの中に、ほかの場所と中身を共有しているファイル（ハードリンク）があるため、日本語化できません（{file.RelativePath}）。");
        }

        var unreadable = new List<string>();
        var preserved = ExistingGeneratedFiles(withLoader, unreadable);
        if (unreadable.Count > 0)
            throw new UnauthorizedAccessException($"ゲームのフォルダの中に、中身を確認できないフォルダがあるため、日本語化できません（{DisplayName(unreadable[0])}）。");
        var manifest = new InstallManifest
        {
            PatchVersion = payload.PatchVersion,
            GameBuildId = gameBuildId,
            InstalledAtUtc = DateTime.UtcNow,
            InstalledLoader = withLoader,
            ExistingDirectories = new(),
            ExistingFiles = new(),
            PreservedFiles = preserved,
            JapaneseLocaleValues = JapaneseLocaleValueNames(),
        };
        string area = withLoader ? "BepInEx" : Payload.PluginDir;
        if (Directory.Exists(Full(area)))
        {
            manifest.ExistingDirectories.Add(area);
            foreach (var e in Walk(Full(area)))
                (e.IsDirectory && !e.IsLink ? manifest.ExistingDirectories : manifest.ExistingFiles).Add(Relative(e.Path));
        }

        try
        {
            // Inspect said NotInstalled or BepInEx5Present, so the folder does not exist yet: it is this run's own.
            Directory.CreateDirectory(StateDir);
            // Copies of the files that the game will overwrite while it runs, put back on restore. Made before the
            // record exists: an interruption here leaves only copies behind (shown as an interrupted installation).
            foreach (string rel in manifest.PreservedFiles) CopyToBackup(rel);
            SaveManifest(manifest);
            // Lets a damaged or lost record still be cleaned up correctly. Written after the record, so that it never
            // exists without a complete set of copies.
            if (withLoader) File.WriteAllText(LoaderMarkerPath, "BepInEx was installed together with the Japanese patch.\r\n");
            else File.WriteAllText(PluginMarkerPath, "The Japanese plugin was added to an existing BepInEx 5.\r\n");
            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                progress?.Report($"ファイルをコピーしています…（{i + 1}/{files.Count}）");
                string dest = Full(file.RelativePath);
                CreateDirectories(Path.GetDirectoryName(dest)!, manifest);
                bool existed = File.Exists(dest);
                if (existed) CopyToBackup(file.RelativePath);
                // Recorded before writing, so an interrupted installation can always be undone.
                var entry = new ManifestFile { Path = file.RelativePath, Replaced = existed };
                manifest.Files.Add(entry);
                SaveManifest(manifest);
                entry.Sha256 = WriteFile(file, dest);
            }
            manifest.State = InstalledState;
            SaveManifest(manifest);
        }
        catch
        {
            progress?.Report("エラーが発生したため、変更を元に戻しています…");
            try
            {
                Undo(manifest, removeGenerated: false, progress: null);
            }
            catch
            {
                // The record stays, so "元に戻す" can finish the clean-up later.
            }
            throw;
        }
    }

    private static int TriggerRank(string relative) => relative.ToLowerInvariant() switch
    {
        "winhttp.dll" => 2,
        "doorstop_config.ini" => 1,
        _ => 0,
    };

    private void CreateDirectories(string dir, InstallManifest manifest)
    {
        var missing = new Stack<string>();
        for (var cur = dir; !Directory.Exists(cur); cur = Path.GetDirectoryName(cur)!)
        {
            if (cur.Length <= _root.Length) break;
            missing.Push(cur);
        }
        while (missing.Count > 0)
        {
            string d = missing.Pop();
            manifest.CreatedDirectories.Add(Relative(d));
            SaveManifest(manifest);
            Directory.CreateDirectory(d);
        }
    }

    private void CopyToBackup(string relative)
    {
        string source = Resolve(relative) ?? throw new InvalidOperationException($"ゲームのフォルダの中にリンク（ジャンクションなど）があるため、日本語化できません（{relative}）。");
        // Checked before any folder is created there, so that none is created behind a link.
        string backup = ResolveBackup(relative) ?? throw new InvalidOperationException($"「{StateDirName}」フォルダの中にリンク（ジャンクションなど）があるため、日本語化できません。");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        DeleteFile(backup); // a read-only copy left by an earlier attempt would block the copy
        CopyExactly(source, backup);
    }

    /// <summary>
    /// A copy with the source's attributes and times (File.Copy alone adds the archive attribute), on disk before
    /// this returns: callers replace the original, or delete the backup, right after.
    /// </summary>
    private static void CopyExactly(string source, string dest)
    {
        var from = new FileInfo(source);
        var attributes = from.Attributes;
        File.Copy(source, dest);
        var to = new FileInfo(dest) { Attributes = FileAttributes.Normal };
        using (var stream = new FileStream(dest, FileMode.Open, FileAccess.Write, FileShare.Read))
            stream.Flush(flushToDisk: true);
        to.CreationTimeUtc = from.CreationTimeUtc;
        to.LastWriteTimeUtc = from.LastWriteTimeUtc;
        to.Attributes = attributes;
    }

    private static string WriteFile(PayloadFile file, string dest)
    {
        string tmp = dest + TempSuffix;
        DeleteFile(tmp);
        string hash;
        using (var input = file.Entry.Open())
        using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[81920];
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                sha.AppendData(buffer, 0, n);
                output.Write(buffer, 0, n);
            }
            output.Flush(flushToDisk: true);
            hash = Convert.ToHexStringLower(sha.GetHashAndReset());
        }
        if (hash != file.ExpectedSha256)
        {
            DeleteFile(tmp);
            throw new InvalidDataException($"このツールの中のファイルが壊れています（{file.RelativePath}）。配布ページからダウンロードし直してください。");
        }
        // A read-only file cannot be replaced; its original (with its attributes) is in the backup.
        var existing = new FileInfo(dest);
        if (existing.Exists && !IsLink(existing))
        {
            if (NativeMethods.HardLinkCount(dest) > 1) DeleteFile(dest); // its attributes are shared with another name: never changed
            else existing.Attributes = FileAttributes.Normal;
        }
        File.Move(tmp, dest, overwrite: true);
        return hash;
    }

    // -------------------------------------------------------------------------------------------------------------
    // Restore

    /// <summary>Removes the patch and puts back what it replaced.</summary>
    public RestoreResult Restore(Payload payload, IProgress<string>? progress)
    {
        var state = Inspect();
        return state.State switch
        {
            PatchState.Incomplete when state.Manifest == null => RemoveLeftover(),
            PatchState.Installed or PatchState.Incomplete => Undo(state.Manifest!, removeGenerated: true, progress),
            PatchState.Damaged => CleanUpWithoutRecord(payload, progress),
            PatchState.InstalledUnmanaged => RemoveUnmanagedPlugin(payload, progress),
            PatchState.Unreadable => throw RecordReadError(),
            PatchState.NewerVersion => throw new InvalidOperationException("新しいバージョンのツールで日本語化されています。新しいバージョンのツールで元に戻してください。"),
            PatchState.Conflict => throw new InvalidOperationException(state.Detail ?? "日本語化パッチは導入されていません。"),
            _ => throw new InvalidOperationException("日本語化パッチは導入されていません。"),
        };
    }

    /// <summary>
    /// The read error of the last Inspect again, as the type the caller reacts to (access denied: retry as
    /// administrator). A short sentence and Windows' own message: the caller shows it after "詳細:".
    /// </summary>
    private Exception RecordReadError()
    {
        const string text = "日本語化の記録ファイル（install.json）を読み込めませんでした。";
        return _readError switch
        {
            UnauthorizedAccessException e => new UnauthorizedAccessException(text + "\n" + e.Message, e),
            Exception e => new IOException(text + "\n" + e.Message, e),
            null => new IOException(text),
        };
    }

    /// <summary>Only the tool's own folder is left (nothing was installed, or everything was already put back).</summary>
    private RestoreResult RemoveLeftover()
    {
        DeleteStateDirectory();
        return new RestoreResult(Array.Empty<string>(), false, Array.Empty<string>(), Array.Empty<string>());
    }

    private RestoreResult Undo(InstallManifest manifest, bool removeGenerated, IProgress<string>? progress)
    {
        if (manifest.State == RestoredState)
        {
            // Everything was put back already; only removing the record was interrupted.
            DeleteStateDirectory();
            return new RestoreResult(Array.Empty<string>(), manifest.InstalledLoader, Array.Empty<string>(), Array.Empty<string>());
        }
        if (removeGenerated && manifest.State != RestoringState)
        {
            // Should this be interrupted, the state shows that the patch is no longer complete.
            manifest.State = RestoringState;
            SaveManifest(manifest);
        }
        var errors = new Errors();
        var kept = new List<string>();
        var notRestored = new List<string>();
        var behindLinks = new List<string>();
        var unreadable = new List<string>();

        progress?.Report("パッチのファイルを削除しています…");
        for (int i = manifest.Files.Count - 1; i >= 0; i--)
        {
            var file = manifest.Files[i];
            string? dest = Resolve(file.Path);
            if (dest == null)
            {
                behindLinks.Add(file.Path); // behind a link that appeared after the installation: never followed
                continue;
            }
            errors.Try(file.Path, () =>
            {
                DeleteFile(dest + TempSuffix);
                if (!file.Replaced)
                {
                    DeleteFile(dest);
                    return;
                }
                string? backup = ResolveBackup(file.Path);
                if (backup != null && File.Exists(backup)) RestoreBackup(backup, dest);
                else notRestored.Add(file.Path);
            });
        }

        var keep = new HashSet<string>(manifest.ExistingDirectories ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        if (removeGenerated)
        {
            progress?.Report("ゲームの実行中に作られたファイルを削除しています…");
            var preserved = manifest.PreservedFiles ?? new List<string>();
            // A file whose copy is gone (or unusable) stays as it is: never delete what cannot be put back.
            var noBackup = preserved.Where(p => ResolveBackup(p) is not { } b || !File.Exists(b)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            notRestored.AddRange(noBackup);
            foreach (string rel in ExistingGeneratedFiles(manifest.InstalledLoader, unreadable))
            {
                if (!noBackup.Contains(rel)) errors.Try(rel, () => DeleteFile(Full(rel)));
            }
            foreach (string rel in preserved)
            {
                if (noBackup.Contains(rel)) continue;
                string? dest = Resolve(rel);
                string? backup = ResolveBackup(rel);
                if (dest == null || backup == null)
                {
                    behindLinks.Add(rel);
                    continue;
                }
                errors.Try(rel, () => RestoreBackup(backup, dest));
            }
            foreach (string rel in GeneratedDirectories(manifest.InstalledLoader))
                errors.Try(rel, () => RemoveEmptyDirectories(rel, keep));
        }

        // Folders: those the patch created, and (when BepInEx came with it) those BepInEx created while the game ran.
        if (manifest.InstalledLoader) errors.Try("BepInEx", () => RemoveEmptyDirectories("BepInEx", keep));
        foreach (string rel in manifest.CreatedDirectories.OrderByDescending(d => d.Length))
        {
            string? dir = Resolve(rel);
            if (dir != null && !keep.Contains(rel) && !IsLink(dir)) errors.Try(rel, () => RemoveIfEmpty(dir));
        }

        // Whatever else is in the patch's area was added by someone else after the installation.
        string? areaDir = Resolve(manifest.InstalledLoader ? "BepInEx" : Payload.PluginDir);
        if (areaDir != null && Directory.Exists(areaDir) && !IsLink(areaDir))
        {
            // Replaced files were there before as well (records of v1.0.0 have no ExistingFiles).
            var known = new HashSet<string>(
                (manifest.ExistingFiles ?? new List<string>()).Concat(manifest.PreservedFiles ?? new List<string>()).Concat(notRestored)
                    .Concat(manifest.Files.Where(f => f.Replaced).Select(f => f.Path)),
                StringComparer.OrdinalIgnoreCase);
            kept.AddRange(Walk(areaDir, unreadable).Where(e => !e.IsDirectory || e.IsLink).Select(e => Relative(e.Path)).Where(r => !known.Contains(r)));
        }
        kept.AddRange(unreadable.Select(Relative)); // could not be looked into, so not known to be empty: left as they are

        errors.ThrowIfAny(); // the record stays, so the clean-up can be repeated
        if (removeGenerated) ResetJapaneseLanguagePreference(manifest.JapaneseLocaleValues);
        // From here on the copies are deleted: a repeated clean-up must not take their absence for a lost copy.
        manifest.State = RestoredState;
        SaveManifest(manifest);
        DeleteStateDirectory();
        return new RestoreResult(Distinct(kept), manifest.InstalledLoader, notRestored, behindLinks);
    }

    /// <summary>
    /// Restore without a usable record: every backup is put back, and of the payload's files only those that are
    /// unchanged (same SHA-256) are removed. BepInEx's files only when the marker says that BepInEx came with the patch.
    /// </summary>
    private RestoreResult CleanUpWithoutRecord(Payload payload, IProgress<string>? progress)
    {
        bool withLoader = File.Exists(LoaderMarkerPath);
        var errors = new Errors();
        var kept = new List<string>();
        var behindLinks = new List<string>();
        var unreadable = new List<string>();
        var none = new HashSet<string>();

        progress?.Report("パッチのファイルを確認しながら削除しています…");
        foreach (var file in payload.Files.OrderByDescending(f => TriggerRank(f.RelativePath)))
        {
            bool ours = file.IsPluginFile || withLoader; // otherwise someone else's BepInEx
            string? dest = Resolve(file.RelativePath);
            if (dest == null)
            {
                if (ours && File.Exists(Full(file.RelativePath))) behindLinks.Add(file.RelativePath); // only looked at
                continue;
            }
            errors.Try(file.RelativePath, () =>
            {
                DeleteFile(dest + TempSuffix);
                if (HasBackup(file.RelativePath) || !File.Exists(dest)) return; // put back below / nothing there
                if (!ours) return;
                if (Sha256Of(dest) == file.ComputeSha256()) DeleteFile(dest);
                else kept.Add(file.RelativePath);
            });
        }

        progress?.Report("ゲームの実行中に作られたファイルを削除しています…");
        foreach (string rel in ExistingGeneratedFiles(withLoader, unreadable)) errors.Try(rel, () => DeleteFile(Full(rel)));

        // The backups hold the originals of replaced files and of files the game overwrote while it ran.
        var payloadPaths = new HashSet<string>(payload.Files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
        var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(BackupDir) && !IsLink(BackupDir))
        {
            // Walk lists links without entering them; a copy that is itself a link is never read.
            foreach (var e in Walk(BackupDir).Where(e => !e.IsDirectory && !e.IsLink))
            {
                string rel = Path.GetRelativePath(BackupDir, e.Path);
                if (!payloadPaths.Contains(rel) && !IsGeneratedPath(rel)) continue; // not something this tool backs up
                string? dest = Resolve(rel);
                if (dest == null)
                {
                    behindLinks.Add(rel);
                    continue;
                }
                errors.Try(rel, () =>
                {
                    RestoreBackup(e.Path, dest);
                    restored.Add(rel);
                });
            }
        }

        foreach (string rel in GeneratedDirectories(withLoader)) errors.Try(rel, () => RemoveEmptyDirectories(rel, none));
        errors.Try(Payload.PluginDir, () => RemoveEmptyDirectories(Payload.PluginDir, none));
        if (withLoader) errors.Try("BepInEx", () => RemoveEmptyDirectories("BepInEx", none));
        string? areaDir = Resolve(withLoader ? "BepInEx" : Payload.PluginDir);
        if (areaDir != null && Directory.Exists(areaDir) && !IsLink(areaDir))
        {
            kept.AddRange(Walk(areaDir, unreadable).Where(e => !e.IsDirectory || e.IsLink).Select(e => Relative(e.Path))
                .Where(r => !restored.Contains(r)).Except(kept, StringComparer.OrdinalIgnoreCase).ToList());
        }
        kept.AddRange(unreadable.Select(Relative));

        errors.ThrowIfAny();
        ResetJapaneseLanguagePreference(null);
        // From here on the copies are deleted. Should that be interrupted, the next run must find a finished record
        // and not take the restored originals for files written by the game (with the marker gone it would not even
        // know whether BepInEx came with the patch).
        if (Directory.Exists(StateDir)) SaveManifest(new InstallManifest { State = RestoredState, InstalledLoader = withLoader });
        DeleteStateDirectory();
        return new RestoreResult(Distinct(kept), withLoader, Array.Empty<string>(), behindLinks);
    }

    /// <summary>A plugin folder copied in by hand: the plugin's own files are removed, nothing else (BepInEx stays).</summary>
    private RestoreResult RemoveUnmanagedPlugin(Payload payload, IProgress<string>? progress)
    {
        progress?.Report("日本語化プラグインのファイルを削除しています…");
        var errors = new Errors();
        var kept = new List<string>();
        var behindLinks = new List<string>();
        var unreadable = new List<string>();
        var none = new HashSet<string>();
        string? dir = Resolve(Payload.PluginDir);
        if (dir == null)
        {
            behindLinks.Add(Payload.PluginDir); // a folder on the way is a link: never followed
        }
        else if (IsLink(dir))
        {
            errors.Try(Payload.PluginDir, () => Directory.Delete(dir)); // removes the link, never what it points to
        }
        else
        {
            var names = new HashSet<string>(payload.Files.Where(f => f.IsPluginFile).Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
            foreach (var e in Walk(dir, unreadable))
            {
                if (e.IsDirectory && !e.IsLink) continue;
                string rel = Relative(e.Path);
                bool own = !e.IsLink && (names.Contains(rel) ||
                    rel.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) && names.Contains(rel.Substring(0, rel.Length - TempSuffix.Length)));
                if (own) errors.Try(rel, () => DeleteFile(e.Path));
                else kept.Add(rel);
            }
            errors.Try(Payload.PluginDir, () => RemoveEmptyDirectories(Payload.PluginDir, none));
        }
        foreach (string rel in ExistingGeneratedFiles(loader: false, unreadable)) errors.Try(rel, () => DeleteFile(Full(rel)));
        foreach (string rel in PluginGeneratedDirectories) errors.Try(rel, () => RemoveEmptyDirectories(rel, none));
        // What an interrupted run of this tool left in its own folder goes too; a folder with anything else stays.
        if (Directory.Exists(StateDir) && !IsLink(StateDir) && IsLeftover()) errors.Try(StateDirName, DeleteStateDirectory);
        kept.AddRange(unreadable.Select(Relative));

        errors.ThrowIfAny();
        ResetJapaneseLanguagePreference(null);
        return new RestoreResult(Distinct(kept), false, Array.Empty<string>(), behindLinks);
    }

    private bool HasBackup(string relative) => ResolveBackup(relative) is { } backup && File.Exists(backup);

    /// <summary>
    /// Puts an original back: what is at dest now (a file, or a link: never written through) is removed, and a new file
    /// with the original's content, attributes and times takes its place. An original that shared its data with another
    /// name (hard link) comes back as a file of its own: hard links are not re-created.
    /// </summary>
    private static void RestoreBackup(string backup, string dest)
    {
        DeleteFile(dest);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        CopyExactly(backup, dest); // the original's content, attributes and times
    }

    /// <summary>Deletes the record last, so an interrupted clean-up can always be repeated.</summary>
    private void DeleteStateDirectory()
    {
        // A link is never the tool's own folder (Inspect refuses it): it is neither followed nor deleted.
        if (!Directory.Exists(StateDir) || IsLink(StateDir)) return;
        var entries = Walk(StateDir);
        foreach (var e in entries.Where(e => !e.IsDirectory && !e.Path.Equals(ManifestPath, StringComparison.OrdinalIgnoreCase))) DeleteFile(e.Path);
        foreach (var e in entries.Where(e => e.IsDirectory && e.IsLink)) Directory.Delete(e.Path); // the link only
        foreach (var e in entries.Where(e => e.IsDirectory && !e.IsLink).OrderByDescending(e => e.Path.Length)) DeleteEmptyDirectory(e.Path);
        DeleteFile(ManifestPath);
        DeleteEmptyDirectory(StateDir);
    }

    /// <summary>
    /// The plugin keeps the Japanese choice in its own settings, so the game's saved language never points at
    /// Japanese. Should it anyway, it is set to English: without the patch the game has no Japanese text. Values that
    /// were already Japanese before the installation are left alone.
    /// </summary>
    private static void ResetJapaneseLanguagePreference(List<string>? keep)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GamePrefsKey, writable: true);
            if (key == null) return;
            foreach (string name in key.GetValueNames())
            {
                if (!name.StartsWith(LocaleValuePrefix, StringComparison.Ordinal) || keep?.Contains(name) == true) continue;
                if (key.GetValueKind(name) == RegistryValueKind.DWord && key.GetValue(name) is int value && value == JapaneseLocaleIndex)
                    key.SetValue(name, EnglishLocaleIndex, RegistryValueKind.DWord);
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            // not essential
        }
    }

    private static List<string> JapaneseLocaleValueNames()
    {
        var names = new List<string>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GamePrefsKey);
            if (key == null) return names;
            foreach (string name in key.GetValueNames())
            {
                if (name.StartsWith(LocaleValuePrefix, StringComparison.Ordinal) && key.GetValueKind(name) == RegistryValueKind.DWord &&
                    key.GetValue(name) is int value && value == JapaneseLocaleIndex)
                    names.Add(name);
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            // not essential
        }
        return names;
    }

    // -------------------------------------------------------------------------------------------------------------
    // Files written while the game runs

    private static IEnumerable<string> GeneratedFilePatterns(bool loader) => loader ? LoaderGeneratedFiles.Concat(PluginGeneratedFiles) : PluginGeneratedFiles;

    private static IEnumerable<string> GeneratedDirectories(bool loader) => loader ? LoaderGeneratedDirectories.Concat(PluginGeneratedDirectories) : PluginGeneratedDirectories;

    /// <summary>True for a path that BepInEx, Doorstop or the plugin write while the game runs.</summary>
    internal static bool IsGeneratedPath(string relative)
    {
        string folder = Path.GetDirectoryName(relative) ?? "";
        string name = Path.GetFileName(relative);
        foreach (string pattern in GeneratedFilePatterns(loader: true))
        {
            if (string.Equals(Path.GetDirectoryName(pattern) ?? "", folder, StringComparison.OrdinalIgnoreCase) &&
                FileSystemName.MatchesSimpleExpression(Path.GetFileName(pattern), name, ignoreCase: true))
                return true;
        }
        return GeneratedDirectories(loader: true).Any(d => relative.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True for a path where the patch puts a file: inside BepInEx\, or one of the loader's files in the game folder.</summary>
    internal static bool IsPatchFilePath(string relative) =>
        relative.StartsWith(@"BepInEx\", StringComparison.OrdinalIgnoreCase) || RootLoaderFiles.Contains(relative, StringComparer.OrdinalIgnoreCase);

    /// <summary>True for BepInEx and everything in it: the only folders a record may name.</summary>
    private static bool IsInBepInEx(string relative) =>
        relative.Equals("BepInEx", StringComparison.OrdinalIgnoreCase) || relative.StartsWith(@"BepInEx\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The files at those paths that exist now (links are left alone). Folders that cannot be listed are added to
    /// unreadable (full paths) and skipped.
    /// </summary>
    private List<string> ExistingGeneratedFiles(bool loader, List<string> unreadable)
    {
        var result = new List<string>();
        foreach (string pattern in GeneratedFilePatterns(loader))
        {
            string folder = Path.GetDirectoryName(pattern) ?? "";
            string? dir = folder.Length == 0 ? _root : Resolve(folder);
            if (dir == null || !Directory.Exists(dir) || IsLink(dir)) continue;
            string expression = Path.GetFileName(pattern);
            List<FileInfo> infos;
            try
            {
                infos = new DirectoryInfo(dir).EnumerateFiles("*", ListOptions).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!unreadable.Contains(dir, StringComparer.OrdinalIgnoreCase)) unreadable.Add(dir);
                continue;
            }
            foreach (var info in infos)
            {
                if (!IsLink(info) && FileSystemName.MatchesSimpleExpression(expression, info.Name, ignoreCase: true))
                    result.Add(Relative(info.FullName));
            }
        }
        foreach (string folder in GeneratedDirectories(loader))
        {
            string? dir = Resolve(folder);
            if (dir == null || !Directory.Exists(dir) || IsLink(dir)) continue;
            result.AddRange(Walk(dir, unreadable).Where(e => !e.IsDirectory && !e.IsLink).Select(e => Relative(e.Path)));
        }
        return result;
    }

    // -------------------------------------------------------------------------------------------------------------
    // Record

    private enum ManifestStatus
    {
        Missing,
        Ok,
        Damaged,
        Unreadable,
        Newer,
    }

    private ManifestStatus LoadManifest(out InstallManifest? manifest, out string? problem)
    {
        manifest = null;
        problem = null;
        if (!File.Exists(ManifestPath)) return ManifestStatus.Missing;
        InstallManifest? loaded;
        try
        {
            string json = File.ReadAllText(ManifestPath);
            using (var doc = JsonDocument.Parse(json))
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty(nameof(InstallManifest.FormatVersion), out var version) &&
                    version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int v) && v > InstallManifest.CurrentFormatVersion)
                    return ManifestStatus.Newer;
            }
            loaded = JsonSerializer.Deserialize<InstallManifest>(json, JsonOptions);
        }
        catch (JsonException)
        {
            problem = "日本語化の記録ファイル（install.json）が壊れています。";
            return ManifestStatus.Damaged;
        }
        catch (NotSupportedException e)
        {
            problem = "日本語化の記録ファイル（install.json）を読み込めませんでした。\n詳細: " + e.Message;
            return ManifestStatus.Damaged;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not damage: another program may hold it for a moment, or it needs administrator rights.
            _readError = e;
            problem = "日本語化の記録ファイル（install.json）を読み込めません。ほかのプログラム（バックアップや同期のソフトなど）が" +
                      "使っている可能性があります。しばらくしてから、もう一度お試しください。\n詳細: " + e.Message;
            return ManifestStatus.Unreadable;
        }
        problem = Validate(loaded);
        if (problem != null) return ManifestStatus.Damaged;
        manifest = loaded;
        return ManifestStatus.Ok;
    }

    /// <summary>
    /// Null when the record can be trusted: it names only places where the patch works (files inside BepInEx\ and the
    /// loader's files in the game folder; folders inside BepInEx; generated paths for preserved files).
    /// </summary>
    private static string? Validate(InstallManifest? m)
    {
        const string broken = "日本語化の記録ファイル（install.json）の内容が正しくありません。";
        if (m == null || m.FormatVersion < 1 || m.Files == null || m.CreatedDirectories == null) return broken;
        if (m.Files.Any(f => f == null || !Payload.IsSafeRelativePath(f.Path) || !IsPatchFilePath(f.Path))) return broken;
        foreach (var list in new[] { m.CreatedDirectories, m.ExistingDirectories, m.ExistingFiles })
        {
            if (list != null && list.Any(p => !Payload.IsSafeRelativePath(p) || !IsInBepInEx(p))) return broken;
        }
        if (m.PreservedFiles != null && m.PreservedFiles.Any(p => !Payload.IsSafeRelativePath(p) || !IsGeneratedPath(p))) return broken;
        if (m.JapaneseLocaleValues != null && m.JapaneseLocaleValues.Any(n => n == null)) return broken;
        return null;
    }

    private void SaveManifest(InstallManifest manifest)
    {
        string tmp = ManifestPath + TempSuffix;
        DeleteFile(tmp);
        using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, manifest, JsonOptions);
            stream.Flush(flushToDisk: true); // on disk before the rename, so a power cut never leaves an empty record
        }
        var existing = new FileInfo(ManifestPath);
        if (existing.Exists && (existing.Attributes & FileAttributes.ReadOnly) != 0)
            existing.Attributes &= ~FileAttributes.ReadOnly; // File.Move cannot replace a read-only file
        File.Move(tmp, ManifestPath, overwrite: true); // replaced in one step: there is always a complete record
    }

    // -------------------------------------------------------------------------------------------------------------
    // File system helpers

    /// <summary>
    /// The full path of a path from the record, or null when it would leave the game folder or pass through a link
    /// inside it.
    /// </summary>
    private string? Resolve(string relative)
    {
        if (!Payload.IsSafeRelativePath(relative)) return null;
        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(_root, relative));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (!full.StartsWith(_rootPrefix, StringComparison.OrdinalIgnoreCase) || full.Length == _rootPrefix.Length) return null;
        for (string? dir = Path.GetDirectoryName(full); dir != null && dir.Length > _root.Length; dir = Path.GetDirectoryName(dir))
        {
            if (IsLink(dir)) return null;
        }
        return full;
    }

    /// <summary>
    /// The copy of a file in the backup folder, or null when the path is unsafe, or a folder on the way (the tool's own
    /// folder included) or the copy itself is a link: copies are only read from, and written to, the tool's own folder.
    /// </summary>
    private string? ResolveBackup(string relative)
    {
        if (!Payload.IsSafeRelativePath(relative)) return null;
        string full = BackupPath(relative);
        for (string? dir = Path.GetDirectoryName(full); dir != null && dir.Length >= StateDir.Length; dir = Path.GetDirectoryName(dir))
        {
            if (IsLink(dir)) return null;
        }
        return IsLink(full) ? null : full;
    }

    /// <summary>A folder for a message: relative to the game folder, or the game folder's own name.</summary>
    private string DisplayName(string full) => full.Length > _rootPrefix.Length ? Relative(full) : Path.GetFileName(_root);

    private readonly record struct Entry(string Path, bool IsDirectory, bool IsLink);

    /// <summary>
    /// Everything below dir. Links are listed but never followed; folders that cannot be read are skipped (and added to
    /// unreadable, as full paths, when given).
    /// </summary>
    private static List<Entry> Walk(string dir, List<string>? unreadable = null)
    {
        var result = new List<Entry>();
        var pending = new Stack<string>();
        pending.Push(dir);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            List<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(current).EnumerateFileSystemInfos("*", ListOptions).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (unreadable != null && !unreadable.Contains(current, StringComparer.OrdinalIgnoreCase)) unreadable.Add(current);
                continue;
            }
            foreach (var info in children)
            {
                bool isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
                bool isLink = IsLink(info);
                result.Add(new Entry(info.FullName, isDirectory, isLink));
                if (isDirectory && !isLink) pending.Push(info.FullName);
            }
        }
        return result;
    }

    /// <summary>
    /// Junctions and symbolic links. Other reparse points (compressed or cloud files) are ordinary files here.
    /// </summary>
    private static bool IsLink(FileSystemInfo info)
    {
        if ((info.Attributes & FileAttributes.ReparsePoint) == 0) return false;
        try
        {
            return info.LinkTarget != null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true; // unknown: treat it as a link, which is never followed
        }
    }

    private static bool IsLink(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = new FileInfo(path).Attributes; // the entry itself, also a dangling link; -1 when nothing is there
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true; // unknown: treat it as a link, which is never followed
        }
        if ((int)attributes == -1 || (attributes & FileAttributes.ReparsePoint) == 0) return false;
        return IsLink((attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path));
    }

    private static void DeleteFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return; // also false for a folder
        if (!IsLink(info) && (info.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
        {
            if (NativeMethods.HardLinkCount(path) > 1)
            {
                // Its attributes belong to the data it shares with another name (possibly outside): never changed.
                if ((info.Attributes & FileAttributes.ReadOnly) != 0) NativeMethods.DeleteIgnoringReadOnly(path);
                else info.Delete();
                return;
            }
            info.Attributes = FileAttributes.Normal;
        }
        info.Delete(); // a link is removed as a link
    }

    private static void DeleteEmptyDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists) return;
        if ((info.Attributes & FileAttributes.ReadOnly) != 0) info.Attributes &= ~FileAttributes.ReadOnly;
        info.Delete();
    }

    /// <summary>
    /// Removes the empty folders in a folder of the game (itself included), bottom-up; never enters or passes through
    /// links, keeps the folders in keep.
    /// </summary>
    private void RemoveEmptyDirectories(string relative, HashSet<string> keep)
    {
        string? dir = Resolve(relative);
        if (dir == null || !Directory.Exists(dir) || IsLink(dir)) return;
        foreach (var e in Walk(dir).Where(e => e.IsDirectory && !e.IsLink).OrderByDescending(e => e.Path.Length))
        {
            if (!keep.Contains(Relative(e.Path))) RemoveIfEmpty(e.Path);
        }
        if (!keep.Contains(Relative(dir))) RemoveIfEmpty(dir);
    }

    private static void RemoveIfEmpty(string dir)
    {
        if (!Directory.Exists(dir)) return;
        bool empty;
        try
        {
            empty = !Directory.EnumerateFileSystemEntries(dir, "*", ListOptions).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return; // cannot be looked into, so not known to be empty: it stays
        }
        if (empty) DeleteEmptyDirectory(dir);
    }

    private static List<string> Distinct(List<string> paths) => paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Collects failures, so that one locked or protected file does not stop the rest of a clean-up.</summary>
    private sealed class Errors
    {
        private readonly List<string> _messages = new();
        private bool _accessDenied;

        public void Try(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _messages.Add($"{what}: {e.Message}");
                _accessDenied |= e is UnauthorizedAccessException;
            }
        }

        public void ThrowIfAny()
        {
            if (_messages.Count == 0) return;
            string message = string.Join("\n", _messages.Take(5)) + (_messages.Count > 5 ? $"\n…ほか {_messages.Count - 5} 件" : "");
            throw _accessDenied ? new UnauthorizedAccessException(message) : new IOException(message);
        }
    }
}
