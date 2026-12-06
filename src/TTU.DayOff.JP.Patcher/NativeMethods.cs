using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TTU.DayOff.JP.Patcher;

/// <summary>The few Windows functions that .NET has no API for.</summary>
internal static class NativeMethods
{
    private const uint FileShareAll = 0x1 | 0x2 | 0x4; // read, write, delete
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000; // needed to open a folder
    private const uint FileFlagOpenReparsePoint = 0x00200000; // the link itself, not its target
    private const uint DeleteAccess = 0x00010000;
    private const int FileDispositionInfoEx = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosixSemantics = 0x2;
    private const uint DispositionIgnoreReadOnlyAttribute = 0x10;
    private const int ProcessRedirectionTrustPolicy = 16;
    private const uint EnforceRedirectionTrust = 0x1;

    /// <summary>The number of names (hard links) of a file; 1 when it cannot be determined.</summary>
    public static int HardLinkCount(string path)
    {
        using var handle = CreateFileW(LongPath(path), 0, FileShareAll, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) return 1;
        return GetFileInformationByHandle(handle, out var info) && info.NumberOfLinks > 1 ? (int)info.NumberOfLinks : 1;
    }

    /// <summary>
    /// Deletes a read-only file without clearing its read-only attribute first. For a hard link, whose attributes belong
    /// to the file it shares with another name (possibly outside the game folder). Needs Windows 10 1809 or later.
    /// </summary>
    public static void DeleteIgnoringReadOnly(string path)
    {
        using var handle = CreateFileW(LongPath(path), DeleteAccess, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) throw Error(path);
        uint flags = DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadOnlyAttribute;
        if (!SetFileInformationByHandle(handle, FileDispositionInfoEx, ref flags, sizeof(uint))) throw Error(path);
    }

    /// <summary>
    /// The path Windows itself has for a folder: drive letters made by SUBST or a network mapping, and links on the way,
    /// are resolved. Null when it cannot be determined.
    /// </summary>
    public static string? FinalPath(string path)
    {
        using var handle = CreateFileW(LongPath(path), 0, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer = new char[32768];
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length) return null;
        string result = new(buffer, 0, (int)length);
        if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return string.Concat(@"\\", result.AsSpan(8));
        return result.StartsWith(@"\\?\", StringComparison.Ordinal) ? result.Substring(4) : result;
    }

    /// <summary>
    /// Turns on Windows' RedirectionGuard for this process: junctions created by non-administrators are no longer
    /// followed. False where Windows does not support it.
    /// </summary>
    public static bool EnableRedirectionGuard()
    {
        uint flags = EnforceRedirectionTrust;
        return SetProcessMitigationPolicy(ProcessRedirectionTrustPolicy, ref flags, sizeof(uint));
    }

    private static string LongPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? string.Concat(@"\\?\UNC\", path.AsSpan(2))
        : @"\\?\" + path;

    private static IOException Error(string path) =>
        new($"{new Win32Exception(Marshal.GetLastPInvokeError()).Message} : '{path}'");

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh, LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle hFile, int fileInformationClass, ref uint lpFileInformation, uint dwBufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessMitigationPolicy(int mitigationPolicy, ref uint lpBuffer, nuint dwLength);
}
