#nullable enable
using System;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

#if PEGASUS_ISOLATED_HASH_READER
namespace Pegasus.InstallerBuild.IsolatedHashReader;
#else
namespace Pegasus.InstallerBuild.Shared;
#endif

// Mechanical Windows file custody only. These handles establish neither a
// package signature nor permission to execute or publish any file.
internal static class RetainedWindowsPath
{
    internal const int MaximumWindowsPathCharacters = 240;

    internal static string RequireCanonicalPath(string path, bool allowVolumeRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumWindowsPathCharacters ||
            path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') || path.Contains('/') || path.Any(char.IsControl) || path.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
            throw new InvalidDataException("A canonical bounded local package path is required.");
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!string.Equals(canonical, Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase) ||
            !allowVolumeRoot && canonical.Length <= 3)
            throw new InvalidDataException("A package path is not canonical.");
        foreach (var segment in canonical[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var stem = segment.Split('.')[0].ToUpperInvariant();
            var port = stem.Length == 4 &&
                (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                stem[3] is >= '1' and <= '9' or '¹' or '²' or '³';
            if (segment.EndsWith('.') || segment.EndsWith(' ') || Encoding.UTF8.GetByteCount(segment) > 255 ||
                stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || port)
                throw new InvalidDataException("A package path segment is unsafe.");
        }
        return canonical;
    }

    // Cortex's existing 0x20081 directory rights and sharing are preserved.
    // Other products must explicitly establish and review their own profile.
    internal static SafeFileHandle OpenDirectory(string path)
    {
        RequireCanonicalPath(path, allowVolumeRoot: true);
        var handle = CreateFile(path, 0x00020081, 3, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            throw new IOException("Cannot retain a package directory.", new Win32Exception(error));
        }
        try
        {
            RequireKind(handle, directory: true);
            var resolved = new StringBuilder(MaximumWindowsPathCharacters + 8);
            var length = GetFinalPathNameByHandle(handle, resolved, (uint)resolved.Capacity, 0);
            var final = resolved.ToString();
            if (length == 0 || length >= resolved.Capacity || !final.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(final[4..]), Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("A package directory escaped its exact canonical path.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    // Exact original database-capture access/share and error semantics. The
    // caller owns the returned handle and separately chooses its object policy.
    internal static SafeFileHandle OpenRetainedEntry(string path, uint access)
    {
        var handle = CreateFile(path, access, 1, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            throw new IOException("A database capture source is not quiescent or readable.", new Win32Exception(error));
        }
        try
        {
            if (!GetFileInformationByHandleEx(handle, 9, out var attributes, 8) ||
                (attributes.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                throw new IOException("A captured database file is redirected or unavailable.");
            var resolved = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(handle, resolved, checked((uint)resolved.Capacity), 0);
            var final = resolved.ToString();
            if (length == 0 || length >= resolved.Capacity || !final.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
                !string.Equals(final[4..], path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("A captured database file escaped its exact canonical path.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void RequireKind(SafeFileHandle handle, bool directory)
    {
        if (!GetFileInformationByHandleEx(handle, 9, out var tag, 8) || (tag.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            ((tag.Attributes & (uint)FileAttributes.Directory) != 0) != directory)
            throw new IOException("A retained package entry is not the expected plain file or directory.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct AttributeTag { internal uint Attributes, Tag; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out AttributeTag tag, uint bytes);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
}
