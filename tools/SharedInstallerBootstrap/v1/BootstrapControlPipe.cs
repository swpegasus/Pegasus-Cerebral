using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.SetupBootstrap.Shared;

/// <summary>
/// One local, administrator-only handoff to the fixed inner installer. The
/// private pipe name locates this server; it does not authorize a kit source.
/// The native inner guard must independently admit the protected parent and
/// validate this closed frame before any installation source is read.
/// </summary>
internal sealed class BootstrapControlPipe : IDisposable
{
    private const string Prefix = "Pegasus.Installer.Bootstrap.v1.";
    private const uint WaitTimeout = 258;
    private readonly NamedPipeServerStream pipe;

    private BootstrapControlPipe(string name, NamedPipeServerStream pipe)
    {
        Name = name;
        this.pipe = pipe;
    }

    internal string Name { get; }

    internal static BootstrapControlPipe Create()
    {
        var name = Prefix + Guid.NewGuid().ToString("N");
        const string sddl = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = descriptor };
            // One overlapped instance, local clients only, and no preexisting
            // instance with this name. The exact child is checked on the handle.
            var handle = CreateNamedPipe(@"\\.\pipe\" + name,
                0x00000003 | 0x40000000 | 0x00080000,
                0x00000008, 1, 1024, 1024, 0, ref attributes);
            if (handle.IsInvalid)
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                handle.Dispose();
                throw error;
            }
            try { return new BootstrapControlPipe(name, new NamedPipeServerStream(PipeDirection.InOut,
                true, false, handle)); }
            catch { handle.Dispose(); throw; }
        }
        finally { _ = LocalFree(descriptor); }
    }

    internal async Task AdmitAndSendAsync(Process child, IQualifiedBootstrapContext setup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(setup);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            RequireExactClient(child, setup);
            var readiness = new byte[20];
            await pipe.ReadExactlyAsync(readiness, deadline.Token).ConfigureAwait(false);
            RequireReadiness(readiness, child, setup.Role);
            RequireExactClient(child, setup);
            var frame = MakeFrame(child, setup);
            var custody = DuplicateCustodyFrame(child, setup, deadline.Token);
            RequireExactClient(child, setup);
            await pipe.WriteAsync(frame, deadline.Token).ConfigureAwait(false);
            await pipe.WriteAsync(custody, deadline.Token).ConfigureAwait(false);
            await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            // EOF is part of the closed-frame contract. The guard cannot
            // finish until this exact one-shot server closes its write end.
            pipe.Dispose();
        }
    }

    public void Dispose() => pipe.Dispose();

    private static void RequireReadiness(ReadOnlySpan<byte> ready, Process child, BootstrapProductRole role)
    {
        RequireRole(role);
        if (ready.Length != 20 || !ready[..4].SequenceEqual("PGSR"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(ready.Slice(4, 2)) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(ready.Slice(6, 2)) != (ushort)role ||
            BinaryPrimitives.ReadUInt32LittleEndian(ready.Slice(8, 4)) != checked((uint)child.Id) ||
            BinaryPrimitives.ReadInt64LittleEndian(ready.Slice(12, 8)) != CreationFileTime(child.SafeHandle))
            throw new InvalidDataException("The inner installer readiness frame is invalid.");
    }

    private static byte[] DuplicateCustodyFrame(Process child, IQualifiedBootstrapContext setup, CancellationToken token)
    {
        var remoteHandles = new List<ulong>();
        var seen = new HashSet<ulong>();
        setup.WithBorrowedCustodyHandles(source =>
        {
            token.ThrowIfCancellationRequested();
            if (source.IsInvalid || source.IsClosed || remoteHandles.Count >= 60_000 ||
                !DuplicateHandle(GetCurrentProcess(), source, child.SafeHandle, out var target,
                    0, false, 0x00000002))
                throw new InvalidDataException("The admitted installer custody could not be transferred.");
            var value = NativeHandoff.UnsignedNativeHandleBits(
                IntPtr.Size == 4 ? target.ToInt32() : target.ToInt64(), IntPtr.Size);
            // NSIS is an x86 process. Its native guard must be able to retain
            // every child-owned handle value without truncation or collision.
            if (value is 0 or > uint.MaxValue || !seen.Add(value))
                throw new InvalidDataException("The inner installer custody handle set is invalid.");
            remoteHandles.Add(value);
        });
        if (remoteHandles.Count is < 1 or > 60_000)
            throw new InvalidDataException("The inner installer custody handle set is incomplete.");
        var total = checked(16 + 8 * remoteHandles.Count);
        if (total > 512 * 1024)
            throw new InvalidDataException("The inner installer custody handle set is oversized.");
        var frame = new byte[total];
        "PGSH"u8.CopyTo(frame.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8, 4), (uint)remoteHandles.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12, 4), (uint)total);
        for (var index = 0; index < remoteHandles.Count; index++)
            BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(16 + index * 8, 8), remoteHandles[index]);
        return frame;
    }

    private void RequireExactClient(Process child, IQualifiedBootstrapContext setup)
    {
        setup.RequireStillOwned();
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientId) ||
            !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var clientSession) ||
            clientId != child.Id || clientId == 0 ||
            !ProcessIdToSessionId((uint)child.Id, out var childSession) ||
            clientSession != childSession || childSession == 0 ||
            WaitForSingleObject(child.SafeHandle, 0) != WaitTimeout ||
            !Same(ChildImagePath(child), setup.InnerInstallerPath))
            throw new InvalidDataException("The inner installer pipe client is not the launched generation.");
    }

    private static byte[] MakeFrame(Process child, IQualifiedBootstrapContext setup)
    {
        var innerCreated = CreationFileTime(child.SafeHandle);
        var managedCreated = CreationFileTime(GetCurrentProcess());
        if (setup.NativeParentStartFileTime <= 0)
            throw new InvalidDataException("The native bootstrap generation is unavailable.");
        return EncodeFrame(setup.Role, checked((uint)child.Id), innerCreated, checked((uint)Environment.ProcessId),
            managedCreated, setup.ManifestSha256, setup.KitSourceRoot);
    }

    // Pure wire encoding; only MakeFrame may call it after actual owner, peer,
    // signed-kit and held-resource admission. It grants no launch authority.
    internal static byte[] EncodeFrame(BootstrapProductRole role, uint innerPid, long innerCreated,
        uint managedPid, long managedCreated, string manifestSha256, string kitRoot)
    {
        ArgumentNullException.ThrowIfNull(manifestSha256);
        ArgumentNullException.ThrowIfNull(kitRoot);
        RequireRole(role);
        if (innerPid == 0 || managedPid == 0 || innerCreated <= 0 || managedCreated <= 0)
            throw new InvalidDataException("A bootstrap frame process generation is invalid.");
        var root = kitRoot;
        if (root.Length is < 1 or > 240 || root.Contains('\0') ||
            !Path.IsPathFullyQualified(root) || !Path.GetFullPath(root).Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The signed kit root cannot be represented in the private frame.");
        byte[] rootBytes;
        try { rootBytes = new UnicodeEncoding(false, false, true).GetBytes(root); }
        catch (EncoderFallbackException error)
        { throw new InvalidDataException("The signed kit root is not valid UTF-16.", error); }
        if (rootBytes.Length != root.Length * sizeof(char))
            throw new InvalidDataException("The signed kit root length is inconsistent.");

        var digest = manifestSha256;
        if (digest.Length != 64 || digest.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("The signed manifest digest is unavailable.");

        var frame = new byte[checked(72 + rootBytes.Length)];
        if (frame.Length > 1024) throw new InvalidDataException("The private bootstrap frame is oversized.");
        "PGSB"u8.CopyTo(frame.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), (ushort)role);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8, 4), (uint)frame.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12, 4), innerPid);
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(16, 8), innerCreated);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(24, 4), managedPid);
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(28, 8), managedCreated);
        Convert.FromHexString(digest).AsSpan().CopyTo(frame.AsSpan(36, 32));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(68, 2), checked((ushort)root.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(70, 2), 0);
        rootBytes.AsSpan().CopyTo(frame.AsSpan(72));
        return frame;
    }

    private static void RequireRole(BootstrapProductRole role)
    {
        if (role is not (BootstrapProductRole.Cortex or BootstrapProductRole.Cerebral))
            throw new InvalidDataException("The private bootstrap role is unknown.");
    }

    private static long CreationFileTime(SafeHandle handle)
    {
        if (!GetProcessTimes(handle, out var created, out _, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return created.Ticks;
    }

    private static long CreationFileTime(IntPtr handle)
    {
        if (!GetProcessTimes(handle, out var created, out _, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return created.Ticks;
    }

    private static string ChildImagePath(Process child)
    {
        var image = new StringBuilder(512);
        var length = (uint)image.Capacity;
        if (!QueryFullProcessImageName(child.SafeHandle, 0, image, ref length) || length is < 4 or > 240)
            throw new InvalidDataException("The launched inner installer image is unavailable.");
        return image.ToString();
    }

    private static bool Same(string left, string right) =>
        Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        [MarshalAs(UnmanagedType.Bool)] internal bool Inherit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        internal uint Low, High;
        internal long Ticks => ((long)High << 32) | Low;
    }

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision,
        out IntPtr descriptor, out uint length);
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode,
        uint instances, uint outBuffer, uint inBuffer, uint timeout, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeHandle source, SafeHandle targetProcess,
        out IntPtr target, uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(SafeHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeHandle process, out FileTime created,
        out FileTime exited, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out FileTime created,
        out FileTime exited, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode,
        ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeHandle process, uint flags,
        StringBuilder path, ref uint length);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);
}
