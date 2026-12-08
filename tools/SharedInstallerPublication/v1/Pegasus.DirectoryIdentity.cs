#nullable enable
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.SharedInstallerPublication.V1;

// A directory handle stays open across the rename. The volume and full 128-bit
// file ID bind a later pathname check to that same native directory object.
public sealed class DirectoryIdentityLease : IDisposable
{
    private const uint ReadAttributes = 0x80;
    private const uint ListDirectory = 0x1;
    private const uint ShareReadWriteDelete = 0x7;
    private const uint ShareReadWrite = 0x3;
    private const uint OpenExisting = 3;
    private const uint OpenDirectoryItself = 0x02200000; // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
    private readonly SafeFileHandle handle;
    private readonly ulong volume;
    private readonly string fileId;
    private readonly bool stableNamespace;
    private bool disposed;

    private DirectoryIdentityLease(SafeFileHandle handle, ulong volume, string fileId, bool stableNamespace)
    {
        this.handle = handle;
        this.volume = volume;
        this.fileId = fileId;
        this.stableNamespace = stableNamespace;
    }

    public static DirectoryIdentityLease Open(string path, bool stableNamespace = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native directory identity requires Windows.");
        var canonical = Canonical(path);
        var access = ReadAttributes | (stableNamespace ? ListDirectory : 0);
        var share = stableNamespace ? ShareReadWrite : ShareReadWriteDelete;
        var handle = CreateFile(canonical, access, share, IntPtr.Zero,
            OpenExisting, OpenDirectoryItself, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("The publication directory cannot be held for native identity.",
                new Win32Exception(error));
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out var basic) ||
                (basic.Attributes & 0x410) != 0x10)
                throw new IOException("The publication directory is linked, not ordinary, or unreadable.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            var identity = new byte[24]; // FILE_ID_INFO: volume[8] + FILE_ID_128[16]
            if (!GetFileInformationByHandleEx(handle, 18, identity, identity.Length) ||
                identity.AsSpan(8, 16).ToArray().All(value => value == 0))
                throw new IOException("This filesystem does not provide a usable native directory identity.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            if (!FinalPath(handle).Equals(canonical, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The publication path resolves through another directory namespace.");
            return new DirectoryIdentityLease(handle, BitConverter.ToUInt64(identity, 0),
                Convert.ToHexString(identity.AsSpan(8, 16)), stableNamespace);
        }
        catch { handle.Dispose(); throw; }
    }

    public void AssertAt(string path)
    {
        if (disposed) throw new ObjectDisposedException(nameof(DirectoryIdentityLease));
        var canonical = Canonical(path);
        if (!FinalPath(handle).Equals(canonical, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The held publication directory moved to an unexpected coordinate.");
        using var current = Open(canonical, stableNamespace);
        if (volume != current.volume || !fileId.Equals(current.fileId, StringComparison.Ordinal))
            throw new InvalidDataException("A publication pathname no longer names its held native directory.");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        handle.Dispose();
    }

    private static string Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("A publication directory path is not absolute.");
        var value = Path.GetFullPath(path);
        if (value.Length > 500 || value.Length < 3 || !char.IsAsciiLetter(value[0]) ||
            value[1] != ':' || value[2] != '\\')
            throw new InvalidDataException("Native publication identity supports canonical local drive paths only.");
        return Path.TrimEndingDirectorySeparator(value);
    }

    private static string FinalPath(SafeFileHandle file)
    {
        var buffer = new StringBuilder(512);
        var count = GetFinalPathNameByHandle(file, buffer, (uint)buffer.Capacity, 0);
        if (count < 7 || count >= buffer.Capacity || !buffer.ToString().StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new IOException("The held publication directory has no canonical native path.");
        return Path.TrimEndingDirectorySeparator(buffer.ToString()[4..]);
    }

    [StructLayout(LayoutKind.Sequential)] private struct FileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicFileInformation
    {
        internal uint Attributes;
        internal FileTime Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out BasicFileInformation information);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind,
        [Out] byte[] information, int bytes);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path,
        uint length, uint flags);
}

public sealed class DirectoryPublicationCustody : IDisposable
{
    private readonly List<DirectoryIdentityLease> ancestors;
    private readonly List<string> ancestorPaths;
    public DirectoryIdentityLease Stage { get; }
    public DirectoryIdentityLease? Previous { get; }

    private DirectoryPublicationCustody(List<DirectoryIdentityLease> ancestors, List<string> ancestorPaths,
        DirectoryIdentityLease stage, DirectoryIdentityLease? previous)
    {
        this.ancestors = ancestors;
        this.ancestorPaths = ancestorPaths;
        Stage = stage;
        Previous = previous;
    }

    public static DirectoryPublicationCustody Open(string parentPath, string stagePath) =>
        OpenCore(parentPath, stagePath, null);

    public static DirectoryPublicationCustody Open(string parentPath, string stagePath,
        string previousPath)
    {
        if (string.IsNullOrWhiteSpace(previousPath))
            throw new InvalidDataException("An existing publication root requires an absolute path.");
        return OpenCore(parentPath, stagePath, previousPath);
    }

    private static DirectoryPublicationCustody OpenCore(string parentPath, string stagePath,
        string? previousPath)
    {
        var paths = new Stack<string>();
        var cursor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentPath));
        var rootPath = Path.GetPathRoot(cursor);
        if (string.IsNullOrEmpty(rootPath))
            throw new InvalidDataException("The publication parent has no local volume root.");
        var root = Path.TrimEndingDirectorySeparator(rootPath);
        while (true)
        {
            paths.Push(cursor);
            if (cursor.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
            var enclosingPath = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(enclosingPath))
                throw new InvalidDataException("The publication parent has no complete ancestor chain.");
            cursor = Path.TrimEndingDirectorySeparator(enclosingPath);
        }
        var ancestors = new List<DirectoryIdentityLease>();
        var ancestorPaths = new List<string>();
        try
        {
            while (paths.Count != 0)
            {
                var path = paths.Pop();
                ancestors.Add(DirectoryIdentityLease.Open(path, stableNamespace: true));
                ancestorPaths.Add(path);
            }
            var stage = DirectoryIdentityLease.Open(stagePath);
            try
            {
                var previous = previousPath is null ? null : DirectoryIdentityLease.Open(previousPath);
                return new DirectoryPublicationCustody(ancestors, ancestorPaths, stage, previous);
            }
            catch { stage.Dispose(); throw; }
        }
        catch
        {
            for (var index = ancestors.Count - 1; index >= 0; index--) ancestors[index].Dispose();
            throw;
        }
    }

    public void AssertNamespace()
    {
        for (var index = 0; index < ancestors.Count; index++)
            ancestors[index].AssertAt(ancestorPaths[index]);
    }

    public void AssertOriginal(string parentPath, string stagePath) =>
        AssertOriginalCore(parentPath, stagePath, null);

    public void AssertOriginal(string parentPath, string stagePath, string previousPath)
    {
        if (string.IsNullOrWhiteSpace(previousPath))
            throw new InvalidDataException("An existing publication root requires an absolute path.");
        AssertOriginalCore(parentPath, stagePath, previousPath);
    }

    private void AssertOriginalCore(string parentPath, string stagePath, string? previousPath)
    {
        AssertNamespace();
        if (!ancestorPaths[^1].Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentPath)),
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The publication parent path changed.");
        Stage.AssertAt(stagePath);
        if (Previous is null)
        {
            if (previousPath is not null)
                throw new InvalidDataException("The publication previous-root expectation changed.");
        }
        else
        {
            if (previousPath is null)
                throw new InvalidDataException("The publication previous-root expectation changed.");
            Previous.AssertAt(previousPath);
        }
    }

    public void Dispose()
    {
        Previous?.Dispose();
        Stage.Dispose();
        for (var index = ancestors.Count - 1; index >= 0; index--) ancestors[index].Dispose();
    }
}
