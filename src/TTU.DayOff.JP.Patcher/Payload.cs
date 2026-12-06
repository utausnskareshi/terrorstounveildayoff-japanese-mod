using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace TTU.DayOff.JP.Patcher;

/// <summary>One file that the patch puts into the game folder.</summary>
internal sealed class PayloadFile
{
    private string? _sha256;

    public PayloadFile(string relativePath, ZipArchiveEntry entry, string expectedSha256)
    {
        RelativePath = relativePath;
        Entry = entry;
        ExpectedSha256 = expectedSha256;
    }

    /// <summary>Path relative to the game folder, with '\' separators.</summary>
    public string RelativePath { get; }
    public ZipArchiveEntry Entry { get; }
    /// <summary>SHA-256 of the file as build.ps1 staged it (lower-case hex).</summary>
    public string ExpectedSha256 { get; }

    /// <summary>Files of the Japanese plugin itself (everything else is the BepInEx mod loader).</summary>
    public bool IsPluginFile => RelativePath.StartsWith(Payload.PluginDir + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>SHA-256 of the content in this exe (lower-case hex); computed once.</summary>
    public string ComputeSha256()
    {
        if (_sha256 == null)
        {
            using var stream = Entry.Open();
            _sha256 = Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        return _sha256;
    }
}

/// <summary>
/// The files to install, packed into payload.zip and embedded in this exe by build.ps1:
///   payload.json          version information and the SHA-256 of every file
///   game/...              files laid out exactly as they go into the game folder
/// </summary>
internal sealed class Payload : IDisposable
{
    public const string PluginDir = @"BepInEx\plugins\TTU_DayOff_JP";
    private const string GamePrefix = "game/";

    private readonly ZipArchive _zip;

    public string PatchVersion { get; }
    public string GameBuild { get; }
    public string BepInExVersion { get; }
    public IReadOnlyList<PayloadFile> Files { get; }

    private Payload(ZipArchive zip)
    {
        _zip = zip;
        var info = zip.GetEntry("payload.json") ?? throw new InvalidDataException("payload.json がありません。");
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var s = info.Open())
        using (var doc = JsonDocument.Parse(s))
        {
            var root = doc.RootElement;
            PatchVersion = root.GetProperty("patchVersion").GetString() ?? "?";
            GameBuild = root.GetProperty("gameBuild").GetString() ?? "?";
            BepInExVersion = root.GetProperty("bepinexVersion").GetString() ?? "?";
            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("payload.json にファイルの一覧がありません。");
            foreach (var p in files.EnumerateObject())
                hashes[p.Name.Replace('/', '\\')] = (p.Value.GetString() ?? "").ToLowerInvariant();
        }

        var list = new List<PayloadFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries)
        {
            if (!e.FullName.StartsWith(GamePrefix, StringComparison.Ordinal) || e.FullName.EndsWith('/')) continue;
            string rel = e.FullName.Substring(GamePrefix.Length).Replace('/', '\\');
            if (!IsSafeRelativePath(rel)) throw new InvalidDataException("不正なパスが含まれています: " + rel);
            if (!seen.Add(rel)) throw new InvalidDataException("同じファイルが重複しています: " + rel);
            if (!hashes.TryGetValue(rel, out string? sha)) throw new InvalidDataException("一覧にないファイルがあります: " + rel);
            list.Add(new PayloadFile(rel, e, sha));
        }
        if (list.Count == 0) throw new InvalidDataException("インストールするファイルがありません。");
        var missing = hashes.Keys.Where(k => !seen.Contains(k)).ToList();
        if (missing.Count > 0) throw new InvalidDataException("ファイルが欠けています: " + string.Join(", ", missing));
        Files = list;
    }

    /// <summary>Opens the payload embedded in this exe (null when the exe was built without one).</summary>
    public static Payload? OpenEmbedded()
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip");
        if (stream == null) return null;
        try
        {
            return new Payload(new ZipArchive(stream, ZipArchiveMode.Read));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Reads every file and compares it with the SHA-256 that build.ps1 recorded.</summary>
    public void VerifyEntries()
    {
        foreach (var file in Files)
        {
            if (file.ComputeSha256() != file.ExpectedSha256)
                throw new InvalidDataException("ファイルの内容が一致しません: " + file.RelativePath);
        }
    }

    /// <summary>
    /// True for a relative path that stays inside its base folder: no root or drive, no empty, "." or ".." part, no
    /// character that Windows does not allow in names (':' included, so no alternate data streams), and no part ending
    /// in a dot or space (Windows silently drops those, so "a." would be "a").
    /// </summary>
    internal static bool IsSafeRelativePath(string? rel)
    {
        if (string.IsNullOrEmpty(rel) || Path.IsPathRooted(rel)) return false;
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (string part in rel.Split('\\', '/'))
        {
            if (part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(invalid) >= 0) return false;
            if (part.EndsWith(' ') || part.EndsWith('.')) return false;
        }
        return true;
    }

    public void Dispose() => _zip.Dispose();
}
