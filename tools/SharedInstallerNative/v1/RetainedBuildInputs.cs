#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Pegasus.InstallerBuild.Shared;

internal sealed record RetainedBuildInput(string Path, long Bytes, string Sha256);

// Bounded mechanical custody for an explicitly named cohort. This does not
// authenticate inputs, admit a package, prevent newly added directory entries,
// authorize tools, or prove a child process has exited. Callers must use only
// the admitted named inputs and retain the actual handles, or duplicates of
// those same OS objects, until their owned process cohort is terminal. Signing requires a separate writable phase and
// a fresh capture after the signer has finished.
internal sealed class RetainedBuildInputs : IDisposable
{
    private const int MaximumFiles = 20000;
    private const long MaximumBytes = 8L * 1024 * 1024 * 1024;
    private readonly object gate = new();
    private readonly List<IDisposable> handles;
    private readonly IReadOnlyList<RetainedBuildInput> rows;
    private bool disposed, inUse;

    private RetainedBuildInputs(List<IDisposable> handles, IReadOnlyList<RetainedBuildInput> rows)
    { this.handles = handles; this.rows = rows; }

    internal static RetainedBuildInputs Open(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var handles = new List<IDisposable>();
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<RetainedBuildInput>();
        long totalBytes = 0;
        try
        {
            foreach (var supplied in paths)
            {
                var path = RetainedWindowsPath.RequireCanonicalPath(supplied, allowVolumeRoot: false);
                if (!files.Add(path) || files.Count > MaximumFiles)
                    throw new InvalidDataException("The build input cohort contains a duplicate or exceeds its bound.");
                var ancestors = new Stack<string>();
                for (string? directory = Path.GetDirectoryName(path); directory is not null; directory = Path.GetDirectoryName(directory))
                    ancestors.Push(directory);
                while (ancestors.TryPop(out var directory))
                    if (directories.Add(directory)) handles.Add(RetainedWindowsPath.OpenDirectory(directory));
                SafeFileHandle handle = RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000);
                FileStream stream;
                try { RetainedWindowsPath.RequireKind(handle, directory: false); stream = new FileStream(handle, FileAccess.Read); }
                catch { handle.Dispose(); throw; }
                handles.Add(stream);
                var bytes = stream.Length;
                totalBytes = checked(totalBytes + bytes);
                if (totalBytes > MaximumBytes) throw new InvalidDataException("The build input cohort exceeds its byte bound.");
                var sha = Convert.ToHexStringLower(SHA256.HashData(stream));
                if (stream.Length != bytes) throw new IOException("A retained build input changed during capture.");
                stream.Position = 0;
                rows.Add(new(path, bytes, sha));
            }
            if (rows.Count == 0) throw new InvalidDataException("The build input cohort is empty.");
            return new(handles, Array.AsReadOnly(rows.ToArray()));
        }
        catch (Exception original)
        {
            Exception? cleanup = null;
            for (int i = handles.Count - 1; i >= 0; i--)
                try { handles[i].Dispose(); } catch (Exception error) { cleanup ??= error; }
            if (cleanup is not null) throw new AggregateException("Build custody capture and release failed.", original, cleanup);
            throw;
        }
    }

    internal void Use(Action<IReadOnlyList<RetainedBuildInput>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (inUse) throw new InvalidOperationException("Build custody callbacks cannot be nested.");
            inUse = true;
            try { action(rows); }
            finally { inUse = false; }
        }
    }

    // Only a real retained cohort can lend these handles. The recipient must
    // duplicate the exact OS objects during this callback and never close or
    // retain these borrowed wrappers. The lifecycle lock spans duplication.
    internal void WithBorrowedHandles(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<SafeHandle>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        WithBorrowedObjects((rows, handles, _) => action(rows, handles));
    }

    // File handles are ordered exactly with rows. The full collection also
    // carries every held directory; all wrappers remain borrowed under gate.
    internal void WithBorrowedObjects(Action<IReadOnlyList<RetainedBuildInput>, IReadOnlyList<SafeHandle>, IReadOnlyList<SafeFileHandle>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (inUse) throw new InvalidOperationException("Build custody callbacks cannot be nested.");
            inUse = true;
            try
            {
                var borrowed = handles.Select(handle => handle switch {
                    FileStream file => (SafeHandle)file.SafeFileHandle,
                    SafeFileHandle directory => directory,
                    _ => throw new InvalidOperationException("Unexpected retained build handle type.")
                }).ToArray();
                var fileHandles = handles.OfType<FileStream>().Select(file => file.SafeFileHandle).ToArray();
                if (fileHandles.Length != rows.Count || borrowed.Any(handle => handle.IsClosed || handle.IsInvalid))
                    throw new IOException("Retained build objects are unavailable or inconsistent.");
                action(rows, Array.AsReadOnly(borrowed), Array.AsReadOnly(fileHandles));
            }
            finally { inUse = false; }
        }
    }

    // Apply a fixed product policy to actual held file objects below the
    // selected private subtree; never apply leaf rules to unrelated ancestors.
    internal void RequireHeldFilesUnder(string root, Action<SafeHandle> policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        string prefix = RetainedWindowsPath.RequireCanonicalPath(root, false) + Path.DirectorySeparatorChar;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (inUse) throw new InvalidOperationException("Build custody callbacks cannot be nested.");
            inUse = true;
            try {
                int index = 0;
                foreach (var item in handles) if (item is FileStream file) {
                    if (rows[index++].Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) policy(file.SafeFileHandle);
                }
                if (index != rows.Count) throw new IOException("Held build file coordinates are inconsistent.");
            } finally { inUse = false; }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (inUse) throw new InvalidOperationException("Build custody cannot be released from its callback.");
            if (disposed) return;
            disposed = true;
            Exception? failure = null;
            for (int i = handles.Count - 1; i >= 0; i--)
                try { handles[i].Dispose(); } catch (Exception error) { failure ??= error; }
            handles.Clear();
            if (failure is not null) throw new IOException("Build custody release failed.", failure);
        }
    }
}
