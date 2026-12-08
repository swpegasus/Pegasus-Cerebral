using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Cerebral.Core;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Worker;

/// <summary>Host-held ordinary Windows identity. The path is never the identity.</summary>
internal sealed class HostPhysicalResourceCustody : IDisposable
{
    internal readonly record struct PhysicalId(ulong Volume, ulong Low, ulong High);
    internal readonly record struct LeafSlot(PhysicalId Parent, string UpperAsciiLeaf);
    private sealed record Held(SafeFileHandle Handle, string Path, bool Directory, PhysicalId? Identity);

    private const uint ReadData = 0x0001, ReadAttributes = 0x0080, ReadControl = 0x00020000;
    private const uint ShareReadWrite = 3, OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const uint ReparsePoint = 0x00000400, DirectoryAttribute = 0x00000010;
    private static readonly object unresolvedGate = new();
    private static readonly List<SafeFileHandle> unresolvedAcquisitions = [];
    private static readonly List<HeldDirectory> unresolvedDirectories = [];
    private static readonly object directoryGate = new();
    private readonly object gate = new();
    private readonly List<Held> held;
    private bool hostOwned;
    private bool released;
    internal PhysicalId? FileId { get; }
    internal LeafSlot Slot { get; }
    internal string ExactPath { get; }

    private HostPhysicalResourceCustody(List<Held> held, PhysicalId? fileId, LeafSlot slot, string path)
    { this.held = held; FileId = fileId; Slot = slot; ExactPath = path; }

    /// <summary>A real, held directory and its existing native ancestry. This
    /// lease is distinct from a file resource and carries no provider grant.</summary>
    internal sealed class HeldDirectory : IDisposable
    {
        private readonly List<Held> handles;
        private readonly HeldDirectory? parent;
        private readonly bool ownsParent;
        private int dependents;
        private bool disposeRequested;
        private bool releaseAttempted;
        private bool released;
        internal PhysicalId Identity { get; }
        internal string ExactPath { get; }

        private HeldDirectory(List<Held> handles, PhysicalId identity, string exactPath,
            HeldDirectory? parent = null, bool ownsParent = false)
        { this.handles = handles; Identity = identity; ExactPath = exactPath;
          this.parent = parent; this.ownsParent = ownsParent; }

        internal static HeldDirectory OpenExisting(string path)
        {
            var exact = Canonical(path, true);
            var handles = new List<Held>();
            try { return new(handles, RetainParents(exact, handles), exact); }
            catch (Exception primary) { ReleaseAfterFailure(handles, primary); throw; }
        }

        private static HeldDirectory FromCreated(List<Held> handles, PhysicalId identity,
            string exactPath, HeldDirectory parent, bool ownsParent)
        {
            if (handles.Count != 1 || !handles[0].Directory ||
                !handles[0].Path.Equals(exactPath, StringComparison.Ordinal) ||
                handles[0].Identity != identity ||
                parent.dependents <= 0 ||
                !ChildPath(parent.ExactPath, Path.GetFileName(exactPath)).Equals(exactPath,
                    StringComparison.Ordinal) ||
                RequireIdentity(handles[0].Handle, exactPath, true) != identity)
                throw new IOException("The created directory lease did not retain its original handle.");
            parent.RequireHeldCore(allowClosing: false);
            return new(handles, identity, exactPath, parent, ownsParent);
        }

        internal void RequireHeld()
        {
            lock (directoryGate) RequireHeldCore(allowClosing: false);
        }

        private void RequireHeldCore(bool allowClosing)
        {
            if (released || releaseAttempted || disposeRequested && !allowClosing || handles.Count == 0)
                throw new InvalidOperationException("Directory custody is unavailable.");
            parent?.RequireHeldCore(allowClosing);
            foreach (var item in handles)
                if (item.Handle.IsClosed || item.Handle.IsInvalid || item.Identity is not { } expected ||
                    RequireIdentity(item.Handle, item.Path, true) != expected)
                    throw new IOException("A held directory identity changed.");
            if (handles[^1].Identity != Identity)
                throw new IOException("The selected directory identity changed.");
        }

        internal MissingDirectory ObserveMissingChild(string childName)
            => MissingDirectory.ObserveChild(this, childName);

        private SafeFileHandle ParentHandle
        {
            get
            {
                RequireHeldCore(allowClosing: false);
                return handles[^1].Handle;
            }
        }

        private void ReleaseDependent()
        {
            if (dependents <= 0) throw new InvalidOperationException("The directory dependency was already released.");
            dependents--;
            if (dependents == 0 && disposeRequested) ReleaseOwnedHandles();
        }

        public void Dispose()
        {
            lock (directoryGate)
            {
                if (disposeRequested)
                {
                    if (releaseAttempted && !released)
                        throw new InvalidOperationException("Directory release remains uncertain.");
                    return;
                }
                disposeRequested = true;
                if (dependents == 0) ReleaseOwnedHandles();
            }
        }

        private void ReleaseOwnedHandles()
        {
            if (releaseAttempted || released)
                throw new InvalidOperationException("Directory release was already attempted.");
            releaseAttempted = true;
            try
            {
                ReleaseHeld(handles);
                if (parent is not null) ReleaseParent(parent, ownsParent);
                released = true;
            }
            catch
            {
                lock (unresolvedGate) unresolvedDirectories.Add(this);
                throw;
            }
        }

        private static void ReleaseParent(HeldDirectory parent, bool ownsParent)
        {
            List<Exception>? errors = null;
            try { parent.ReleaseDependent(); }
            catch (Exception error) { (errors ??= []).Add(error); }
            if (ownsParent)
                try { parent.Dispose(); }
                catch (Exception error) { (errors ??= []).Add(error); }
            if (errors is { Count: > 1 }) throw new AggregateException("Directory parent release was uncertain.", errors);
            if (errors is { Count: 1 }) ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }

        /// <summary>One passive observation of a missing child under a held real
        /// parent. The only effectful method consumes the observation first.</summary>
        internal sealed class MissingDirectory : IDisposable
        {
            private readonly HeldDirectory parent;
            private readonly string childName;
            private readonly bool ownsParent;
            private bool attempted;
            private bool disposed;
            private bool transferred;
            private bool releaseFailed;
            internal string ExactPath { get; }
            internal PhysicalId ParentIdentity => parent.Identity;

            private MissingDirectory(HeldDirectory parent, string childName, string exactPath, bool ownsParent)
            { this.parent = parent; this.childName = childName; ExactPath = exactPath;
              this.ownsParent = ownsParent; }

            internal static MissingDirectory ObserveChild(HeldDirectory parent, string childName)
                => Issue(parent, childName, ownsParent: false);

            internal static MissingDirectory ObserveOwnedParent(string parentPath, string childName)
            {
                var parent = OpenExisting(parentPath);
                try { return Issue(parent, childName, ownsParent: true); }
                catch (Exception primary)
                {
                    try { parent.Dispose(); }
                    catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    throw;
                }
            }

            private static MissingDirectory Issue(HeldDirectory parent, string childName, bool ownsParent)
            {
                lock (directoryGate)
                {
                    parent.RequireHeldCore(allowClosing: false);
                    var exact = ChildPath(parent.ExactPath, childName);
                    RequireAbsent(exact);
                    var observation = new MissingDirectory(parent, childName, exact, ownsParent);
                    parent.dependents++;
                    return observation;
                }
            }

            internal void RequireStillMissing()
            {
                lock (directoryGate)
                {
                    if (disposed || attempted) throw new InvalidOperationException("The directory observation was consumed.");
                    parent.RequireHeldCore(allowClosing: false);
                    RequireAbsent(ExactPath);
                }
            }

            internal HeldDirectory CreateOnce()
            {
                lock (directoryGate)
                {
                    if (disposed || attempted) throw new InvalidOperationException("The directory creation was already attempted.");
                    attempted = true; // No collision, failure or uncertain completion may be retried.
                    var parentHandle = parent.ParentHandle;
                    RequireAbsent(ExactPath);
                    var created = new List<Held>();
                    SafeFileHandle? acquired = null;
                    try
                    {
                        acquired = CreateDirectoryRelative(parentHandle, childName);
                        created.Add(new(acquired, ExactPath, true, null));
                        var handle = acquired ?? throw new IOException("The created directory handle was unavailable.");
                        acquired = null; // The tracked list now owns the original returned handle.
                        var identity = RequireIdentity(handle, ExactPath, true);
                        parent.RequireHeldCore(allowClosing: false);
                        created[^1] = new(handle, ExactPath, true, identity);
                        var lease = HeldDirectory.FromCreated(created, identity, ExactPath, parent, ownsParent);
                        transferred = true; // The returned lease retains this exact parent dependency.
                        disposed = true;
                        return lease;
                    }
                    catch (Exception primary)
                    {
                        if (acquired is not null)
                            try { acquired.Dispose(); }
                            catch (Exception cleanup)
                            {
                                lock (unresolvedGate) unresolvedAcquisitions.Add(acquired);
                                throw new AggregateException(primary, cleanup);
                            }
                        ReleaseAfterFailure(created, primary); // Never remove a possibly created directory.
                        throw;
                    }
                }
            }

            public void Dispose()
            {
                lock (directoryGate)
                {
                    if (disposed)
                    {
                        if (releaseFailed) throw new InvalidOperationException("Directory observation release remains uncertain.");
                        return;
                    }
                    disposed = true;
                    if (!transferred)
                        try { ReleaseParent(parent, ownsParent); }
                        catch { releaseFailed = true; throw; }
                }
            }
        }
    }

    internal static HeldDirectory OpenExistingDirectory(string path) => HeldDirectory.OpenExisting(path);

    internal static HeldDirectory.MissingDirectory ObserveMissingDirectory(string parentPath, string childName)
        => HeldDirectory.MissingDirectory.ObserveOwnedParent(parentPath, childName);

    internal static HostPhysicalResourceCustody OpenExistingFile(string path)
    {
        var exact = Canonical(path, false);
        var parent = Path.GetDirectoryName(exact) ?? throw new InvalidDataException("A parent is required.");
        var handles = new List<Held>();
        try
        {
            var parentId = RetainParents(parent, handles);
            var leaf = Open(exact, ReadAttributes | ReadControl, ShareReadWrite, OpenReparsePoint);
            handles.Add(new(leaf, exact, false, null));
            var id = RequireIdentity(leaf, exact, false);
            handles[^1] = new(leaf, exact, false, id);
            return new(handles, id, new(parentId, Leaf(Path.GetFileName(exact))), exact);
        }
        catch (Exception primary)
        {
            ReleaseAfterFailure(handles, primary);
            throw;
        }
    }

    internal static HostPhysicalResourceCustody ObserveMissingLeaf(string directory, string leaf)
    {
        var parent = Canonical(directory, true);
        var name = Leaf(leaf);
        var exact = Canonical(Path.Combine(parent, leaf), false);
        var handles = new List<Held>();
        try
        {
            var parentId = RetainParents(parent, handles);
            RequireAbsent(exact);
            return new(handles, null, new(parentId, name), exact);
        }
        catch (Exception primary)
        {
            ReleaseAfterFailure(handles, primary);
            throw;
        }
    }

    internal void RequireHeld()
    {
        lock (gate)
        {
            if (released || held.Count == 0) throw new InvalidOperationException("Native custody was released.");
            foreach (var item in held)
                if (item.Handle.IsInvalid || item.Handle.IsClosed || item.Identity is not { } expected ||
                    RequireIdentity(item.Handle, item.Path, item.Directory) != expected)
                    throw new IOException("A held native identity changed.");
        }
    }

    internal void RequireStillAbsent()
    {
        if (FileId is not null) throw new InvalidOperationException("The resource is already a file.");
        lock (gate) { RequireHeld(); RequireAbsent(ExactPath); }
    }

    // The host manager separately proves CREATE_NEW and keeps that very handle alive
    // through this call. Both identities are read from actual held handles.
    internal PhysicalId RequireCreator(SafeFileHandle creator)
    {
        if (FileId is not null) throw new InvalidOperationException("A missing slot is required.");
        lock (gate)
        {
            RequireHeld();
            var id = RequireIdentity(creator, ExactPath, false);
            if (id == default) throw new IOException("The creator has no native file identity.");
            return id;
        }
    }

    internal void TransferToHost()
    {
        lock (gate)
        {
            if (hostOwned || released) throw new InvalidOperationException("Native custody was already transferred.");
            RequireHeld();
            hostOwned = true;
        }
    }

    // Only the final native resource verifier invokes this after its actual exclusive
    // probe. A failed release keeps unresolved handles and cannot mark closure.
    internal void ReleaseFromHost()
    {
        lock (gate)
        {
            if (!hostOwned || released) throw new InvalidOperationException("No live host custody remains.");
            ReleaseRemaining();
        }
    }

    // Issued only while the host registry holds its ownership gate. The peer's
    // independently held native observation permits this owner's handles to
    // retire without asserting that the physical resource or provider closed.
    internal sealed class NonLastReleasePermit
    {
        private readonly HostPhysicalResourceCustody retiring;
        private readonly HostPhysicalResourceCustody peer;
        private bool attempted;

        private NonLastReleasePermit(HostPhysicalResourceCustody retiring,
            HostPhysicalResourceCustody peer)
        { this.retiring = retiring; this.peer = peer; }

        internal static NonLastReleasePermit Issue(HostPhysicalResourceCustody retiring,
            HostPhysicalResourceCustody peer)
        {
            if (ReferenceEquals(retiring, peer) || retiring.Slot != peer.Slot ||
                retiring.FileId is { } file && peer.FileId != file)
                throw new IOException("The live peer does not own the same physical resource.");
            retiring.RequireHeld();
            peer.RequireHeld();
            if (retiring.FileId is null && peer.FileId is null)
            {
                retiring.RequireStillAbsent();
                peer.RequireStillAbsent();
            }
            return new(retiring, peer);
        }

        internal void Release()
        {
            lock (retiring.gate)
            {
                if (attempted || !retiring.hostOwned || retiring.released)
                    throw new InvalidOperationException("The exact non-last release was already attempted.");
                attempted = true; // A partial release is uncertain and cannot be retried.
                retiring.RequireHeld();
                peer.RequireHeld();
                retiring.ReleaseRemaining();
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (hostOwned && !released) throw new InvalidOperationException("The host owns this native custody.");
            if (!released) ReleaseRemaining();
        }
    }

    private void ReleaseRemaining()
    {
        ReleaseHeld(held);
        released = true;
    }

    private static void ReleaseHeld(List<Held> handles)
    {
        List<Exception>? errors = null;
        for (var index = handles.Count - 1; index >= 0; index--)
        {
            try { handles[index].Handle.Dispose(); handles.RemoveAt(index); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is { Count: > 0 }) throw new AggregateException("Native custody release failed.", errors);
    }

    private static string ChildPath(string parentPath, string childName)
    {
        if (string.IsNullOrWhiteSpace(childName) || childName is "." or ".." ||
            childName.Contains('\\') || childName.Contains('/') || childName.Contains(':') ||
            childName.Any(char.IsControl))
            throw new InvalidDataException("A single ordinary directory component is required.");
        var exact = Canonical(Path.Combine(parentPath, childName), true);
        if (!Path.GetDirectoryName(exact)!.Equals(parentPath, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(exact).Equals(childName, StringComparison.Ordinal))
            throw new InvalidDataException("The selected child is not beneath the held parent.");
        return exact;
    }

    // A single relative FILE_CREATE uses the retained parent directory handle.
    // FILE_DIRECTORY_FILE is combined only with the documented synchronous option;
    // OBJ_DONT_REPARSE applies to name parsing without OPEN_REPARSE_POINT.
    private static SafeFileHandle CreateDirectoryRelative(SafeFileHandle parent, string childName)
    {
        const uint synchronize = 0x00100000, fileCreate = 2, directoryFile = 1;
        const uint synchronousNonAlert = 0x20, caseInsensitive = 0x40, dontReparse = 0x1000;
        IntPtr nameBuffer = IntPtr.Zero, namePointer = IntPtr.Zero, raw = IntPtr.Zero;
        SafeFileHandle? opened = null;
        try
        {
            nameBuffer = Marshal.StringToHGlobalUni(childName);
            namePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(new UnicodeString
            {
                Length = checked((ushort)(childName.Length * 2)),
                MaximumLength = checked((ushort)(childName.Length * 2 + 2)),
                Buffer = nameBuffer
            }, namePointer, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = namePointer,
                Attributes = caseInsensitive | dontReparse
            };
            var status = NtCreateFile(ref raw, ReadAttributes | ReadControl | synchronize,
                ref attributes, out var io, IntPtr.Zero, DirectoryAttribute, ShareReadWrite,
                fileCreate, directoryFile | synchronousNonAlert, IntPtr.Zero, 0);
            if (raw != IntPtr.Zero && raw != new IntPtr(-1)) opened = new SafeFileHandle(raw, true);
            if (status != 0 || io.Status != 0 || io.Information.ToUInt64() != 2 ||
                opened is null || opened.IsInvalid)
                throw new IOException($"Exclusive directory creation was not confirmed (NTSTATUS 0x{status:X8}).");
            var result = opened;
            opened = null;
            return result;
        }
        catch (Exception primary)
        {
            if (opened is not null)
                try { opened.Dispose(); }
                catch (Exception cleanup)
                {
                    lock (unresolvedGate) unresolvedAcquisitions.Add(opened);
                    throw new AggregateException(primary, cleanup);
                }
            throw;
        }
        finally
        {
            if (namePointer != IntPtr.Zero) Marshal.FreeHGlobal(namePointer);
            if (nameBuffer != IntPtr.Zero) Marshal.FreeHGlobal(nameBuffer);
        }
    }

    internal static void ProbeExclusiveExisting(HostPhysicalResourceCustody file)
    {
        file.RequireHeld();
        if (file.FileId is not { } expected) throw new InvalidOperationException("An existing file is required.");
        using var probe = Open(file.ExactPath, ReadData | ReadAttributes | ReadControl, 0, OpenReparsePoint);
        if (RequireIdentity(probe, file.ExactPath, false) != expected)
            throw new IOException("The exclusive probe selected another physical file.");
    }

    internal static void RequireAbsent(string exact)
    {
        try { _ = File.GetAttributes(exact); throw new IOException("The reserved leaf is present."); }
        catch (FileNotFoundException) { }
    }

    private static PhysicalId RetainParents(string path, List<Held> handles)
    {
        var parts = new Stack<string>();
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            parts.Push(current);
        PhysicalId result = default;
        while (parts.TryPop(out var part))
        {
            var handle = Open(part, ReadAttributes | ReadControl, ShareReadWrite,
                BackupSemantics | OpenReparsePoint);
            handles.Add(new(handle, part, true, null));
            result = RequireIdentity(handle, part, true);
            handles[^1] = new(handle, part, true, result);
        }
        return result;
    }

    private static void ReleaseAfterFailure(List<Held> handles, Exception primary)
    {
        List<Exception>? cleanup = null;
        foreach (var item in handles.AsEnumerable().Reverse())
            try { item.Handle.Dispose(); }
            catch (Exception error)
            {
                lock (unresolvedGate) unresolvedAcquisitions.Add(item.Handle);
                (cleanup ??= []).Add(error);
            }
        if (cleanup is { Count: > 0 })
            throw new AggregateException("Native acquisition and cleanup both failed.", [primary, .. cleanup]);
    }

    private static string Canonical(string path, bool directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var admitted = CanonicalLocalPathValidation.CanonicalLocalPath(path, directory);
        if (!admitted.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A canonical local path is required.");
        return admitted;
    }

    private static string Leaf(string leaf)
    {
        if (string.IsNullOrEmpty(leaf) || leaf.Length > 128 || leaf is "." or ".." ||
            leaf[0] == '.' || leaf[^1] == '.' ||
            leaf.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
            throw new InvalidDataException("A bounded ordinary ASCII leaf is required.");
        return leaf.ToUpperInvariant();
    }

    private static SafeFileHandle Open(string path, uint access, uint share, uint flags)
    {
        // Callers supply an admitted ordinary drive path or one of its ancestors.
        // Only the native argument uses extended spelling; held paths stay ordinary.
        var handle = CreateFile(@"\\?\" + path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        var failure = new IOException("Native resource opening failed.", new Win32Exception(error));
        throw failure;
    }

    private static PhysicalId RequireIdentity(SafeFileHandle handle, string path, bool directory)
    {
        if (handle.IsClosed || handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & ReparsePoint) != 0 ||
            ((info.Attributes & DirectoryAttribute) != 0) != directory ||
            (!directory && info.Links != 1))
            throw new IOException("A held resource is not an ordinary single-link file or directory.");
        var final = new StringBuilder(4096);
        var length = GetFinalPathNameByHandle(handle, final, final.Capacity, 0);
        if (length is 0 or >= 4096 || !final.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !Path.TrimEndingDirectorySeparator(final.ToString()[4..]).Equals(
                Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
            throw new IOException("A native final path did not match the selected path.");
        if (!GetFileInformationByHandleEx(handle, 18, out var id, Marshal.SizeOf<FileIdInfo>()))
            throw new IOException("Native file identity was unavailable.");
        return new(id.Volume, id.Low, id.High);
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInfo
    { internal uint Attributes; internal NativeTime Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [StructLayout(LayoutKind.Sequential)] private struct FileIdInfo { internal ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString
    { internal ushort Length, MaximumLength; internal IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes
    {
        internal int Length;
        internal IntPtr RootDirectory, ObjectName;
        internal uint Attributes;
        internal IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatusBlock
    { internal int Status; internal UIntPtr Information; }
    [DllImport("ntdll.dll", EntryPoint = "NtCreateFile", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtCreateFile(ref IntPtr handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock ioStatus, IntPtr allocationSize, uint fileAttributes, uint shareAccess,
        uint disposition, uint options, IntPtr eaBuffer, uint eaLength);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out NativeInfo information);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out FileIdInfo information, int size);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path,
        int size, uint flags);
}
