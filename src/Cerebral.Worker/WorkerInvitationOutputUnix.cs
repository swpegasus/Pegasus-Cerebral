using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Cerebral.Core;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Worker;

/// <summary>Compatibility admission for the existing explicit Linux Worker
/// invitation path. It does not provide a default or a preview authority.</summary>
internal static class WorkerInvitationOutputUnix
{
    private const int AtFdcwd = -100;
    private const int AtEmptyPath = 0x1000;
    private const int OPath = 0x200000;
    private const int OCloexec = 0x80000;
    private const int OCreate = 0x40;
    private const int OExcl = 0x80;
    private const int ORdwr = 2;
    private const uint RequiredStatx = 0x30f;
    private const ushort DirectoryType = 0x4000;
    private const ushort RegularType = 0x8000;
    private const ushort TypeMask = 0xf000;
    private const ushort Sticky = 0x200;
    private const ushort PrivateDirectory = 0x1c0; // 0700
    private const ushort PrivateFile = 0x180; // 0600
    private const ushort GroupOtherWrite = 0x12; // 0022
    private static readonly StringComparison Paths = StringComparison.Ordinal;

    internal static WorkerInvitationOutput.Reservation Reserve(string dataDirectory, string name,
        string? explicitOutput, string? expectedOutput)
    {
        if (!OperatingSystem.IsLinux() || IntPtr.Size != 8 || !BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("Private explicit Worker invitation output requires supported Linux LP64.");
        if (explicitOutput is null)
            throw new ArgumentException("Linux standalone finalization requires an explicit private invitation output.");
        _ = Canonical(dataDirectory, directory: true);
        _ = name;
        var path = Canonical(explicitOutput, directory: false);
        if (expectedOutput is not null && !path.Equals(Canonical(expectedOutput, directory: false), Paths))
            throw new InvalidOperationException("The invitation destination changed after review.");
        RejectProgramSource(path);
        var uid = GetEffectiveUid();
        var chain = new List<(string Name, SafeFileHandle Handle, Stamp Stamp)>();
        FileStream? file = null;
        SafeFileHandle? pendingLeaf = null;
        var created = false;
        try
        {
            var parentPath = Path.GetDirectoryName(path)!;
            var names = parentPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var directoryFlag = DirectoryFlag();
            var noFollowFlag = NoFollowFlag();
            var rootHandle = OpenAt(AtFdcwd, "/", OPath | directoryFlag | noFollowFlag | OCloexec, 0);
            Stamp rootStamp;
            try { rootStamp = RequireStamp(rootHandle, DirectoryType); }
            catch { rootHandle.Dispose(); throw; }
            chain.Add(("/", rootHandle, rootStamp));
            var current = "/";
            foreach (var namePart in names)
            {
                var next = OpenAt(Fd(chain[^1].Handle), namePart,
                    OPath | directoryFlag | noFollowFlag | OCloexec, 0);
                Stamp nextStamp;
                try { nextStamp = RequireStamp(next, DirectoryType); }
                catch { next.Dispose(); throw; }
                try { ValidateAncestor(chain[^1].Stamp, nextStamp, uid); }
                catch { next.Dispose(); throw; }
                current = Path.Join(current, namePart);
                chain.Add((current, next, nextStamp));
            }
            var parent = chain[^1].Stamp;
            if (parent.Uid != uid || (parent.Mode & 0x0fff) != PrivateDirectory)
                throw new UnauthorizedAccessException("The explicit invitation folder must be owned by the operator with mode 0700.");
            var leaf = Path.GetFileName(path);
            SafeFileHandle leafHandle;
            bool existing;
            try
            {
                leafHandle = OpenAt(Fd(chain[^1].Handle), leaf, OPath | noFollowFlag | OCloexec, 0);
                pendingLeaf = leafHandle;
                existing = true;
            }
            catch (FileNotFoundException)
            {
                leafHandle = OpenAt(Fd(chain[^1].Handle), leaf,
                    ORdwr | OCreate | OExcl | noFollowFlag | OCloexec, 0x180);
                pendingLeaf = leafHandle;
                created = true;
                existing = false;
            }
            var stamp = RequireStamp(leafHandle, RegularType);
            ValidateLeaf(stamp, uid, existing);
            if (existing)
            {
                try
                {
                    file = OpenExistingThroughHeldProc(leafHandle, stamp);
                }
                finally { leafHandle.Dispose(); pendingLeaf = null; }
            }
            else { file = new FileStream(leafHandle, FileAccess.ReadWrite); pendingLeaf = null; }
            var custody = chain.Select(item => item.Handle).ToList();
            void Recheck()
            {
                var previous = chain[0];
                ValidateSame(previous.Stamp, RequireStamp(previous.Handle, DirectoryType));
                for (var index = 1; index < chain.Count; index++)
                {
                    using var sibling = OpenAt(Fd(previous.Handle), Path.GetFileName(chain[index].Name),
                        OPath | directoryFlag | noFollowFlag | OCloexec, 0);
                    ValidateSame(chain[index].Stamp, RequireStamp(sibling, DirectoryType));
                    previous = chain[index];
                }
                using var coordinate = OpenAt(Fd(chain[^1].Handle), leaf, OPath | noFollowFlag | OCloexec, 0);
                ValidateSame(stamp, RequireStamp(coordinate, RegularType));
                ValidateSame(stamp, RequireStamp(file!.SafeFileHandle, RegularType));
            }
            Recheck();
            return new WorkerInvitationOutput.Reservation(path, file, custody, existing, Recheck);
        }
        catch (Exception error)
        {
            var cleanup = WorkerInvitationOutput.CloseAll(() => pendingLeaf?.Dispose(),
                new Action[] { () => file?.Dispose() }.Concat(chain.AsEnumerable().Reverse().Select<
                    (string Name, SafeFileHandle Handle, Stamp Stamp), Action>(item => item.Handle.Dispose)));
            var cause = cleanup is null ? error : new AggregateException(error, cleanup);
            if (created)
                throw new IOException("Private Linux invitation output may be empty or uncertain at " + path +
                    "; inspect the exact file before retrying.", cause);
            if (cleanup is not null)
                throw new IOException("Linux invitation reservation cleanup is uncertain at " + path, cause);
            throw;
        }
    }

    private static void ValidateAncestor(Stamp ancestor, Stamp child, uint uid)
    {
        if (ancestor.Uid != uid && ancestor.Uid != 0)
            throw new UnauthorizedAccessException("An invitation ancestor has a foreign owner.");
        if ((ancestor.Mode & GroupOtherWrite) != 0 &&
            ((ancestor.Mode & Sticky) == 0 || child.Uid != uid || (child.Mode & 0x0fff) != PrivateDirectory))
            throw new UnauthorizedAccessException("An invitation ancestor permits foreign replacement.");
    }

    private static void ValidateLeaf(Stamp stamp, uint uid, bool existing)
    {
        if (stamp.Uid != uid || (stamp.Mode & 0x0fff) != PrivateFile || stamp.Links != 1 ||
            (existing && stamp.Size is 0 or > WorkerProvisioningPackage.MaximumBytes) ||
            (!existing && stamp.Size != 0))
            throw new UnauthorizedAccessException("The invitation file is not a private ordinary operator-owned file.");
    }

    private static string Canonical(string value, bool directory)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 240 || value[0] != '/' ||
            value.Contains('\0') || value.Any(char.IsControl) || value.Contains("//", StringComparison.Ordinal) ||
            value.Split('/').Any(part => part is "." or ".."))
            throw new InvalidDataException("Linux invitation path must be a bounded canonical absolute path.");
        var normalized = Path.GetFullPath(value);
        if (!normalized.Equals(value, Paths) || (!directory && !value.EndsWith(WorkerProvisioningPackage.Extension, Paths)))
            throw new InvalidDataException("Linux invitation path is noncanonical or has the wrong extension.");
        return normalized;
    }

    private static void RejectProgramSource(string path)
    {
        var process = Environment.ProcessPath ?? throw new IOException("Worker image path is unavailable.");
        var code = Path.GetDirectoryName(process)!;
        var managed = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var assembly = typeof(WorkerInvitationOutputUnix).Assembly.Location;
        static string? KitRoot(string? codeRoot)
        {
            var workers = codeRoot is null ? null : Path.GetDirectoryName(codeRoot);
            return workers is not null && Path.GetFileName(workers) == "Workers" ? Path.GetDirectoryName(workers) : null;
        }
        var assemblyCode = Path.GetDirectoryName(assembly);
        foreach (var root in new[] { code, managed, assemblyCode, KitRoot(code), KitRoot(managed),
                     KitRoot(assemblyCode), InstallationPaths.InstallDirectory })
            if (!string.IsNullOrEmpty(root) && (path == root || path.StartsWith(root.TrimEnd('/') + '/', Paths)))
                throw new UnauthorizedAccessException("Invitation output cannot use program files.");
    }

    internal readonly record struct Stamp(uint Uid, ushort Mode, uint Links, ulong Inode, uint Major, uint Minor, ulong Size);

    internal static Stamp DecodeStatx(ReadOnlySpan<byte> span)
    {
        if (span.Length != 256 || (BinaryPrimitives.ReadUInt32LittleEndian(span) & RequiredStatx) != RequiredStatx)
            throw new PlatformNotSupportedException("Linux invitation filesystem lacks required owner fields.");
        return new(BinaryPrimitives.ReadUInt32LittleEndian(span[20..]),
            BinaryPrimitives.ReadUInt16LittleEndian(span[28..]),
            BinaryPrimitives.ReadUInt32LittleEndian(span[16..]), BinaryPrimitives.ReadUInt64LittleEndian(span[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(span[136..]), BinaryPrimitives.ReadUInt32LittleEndian(span[140..]),
            BinaryPrimitives.ReadUInt64LittleEndian(span[40..]));
    }

    private static Stamp RequireStamp(SafeFileHandle handle, ushort type)
    {
        var fd = Fd(handle);
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            Marshal.Copy(new byte[256], 0, buffer, 256);
            if (Statx(fd, "", AtEmptyPath, RequiredStatx, buffer) != 0)
                throw new PlatformNotSupportedException("Linux invitation statx owner admission is unavailable.");
            var bytes = new byte[256];
            Marshal.Copy(buffer, bytes, 0, bytes.Length);
            var stamp = DecodeStatx(bytes);
            if ((stamp.Mode & TypeMask) != type)
                throw new InvalidDataException("Linux invitation component is not an ordinary file or directory.");
            RequireLocalFileSystem(fd);
            return stamp;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void ValidateSame(Stamp expected, Stamp actual)
    {
        if (expected.Uid != actual.Uid || expected.Mode != actual.Mode ||
            ((expected.Mode & TypeMask) == RegularType && expected.Links != actual.Links) ||
            expected.Inode != actual.Inode || expected.Major != actual.Major || expected.Minor != actual.Minor)
            throw new IOException("Linux invitation path changed its held file identity or permissions.");
    }

    private static void RequireLocalFileSystem(int fd)
    {
        var buffer = Marshal.AllocHGlobal(120);
        try
        {
            Marshal.Copy(new byte[120], 0, buffer, 120);
            if (Fstatfs(fd, buffer) != 0)
                throw new PlatformNotSupportedException("Linux invitation filesystem type is unavailable.");
            var magic = unchecked((ulong)Marshal.ReadInt64(buffer));
            if (!SupportedFileSystem(magic))
                throw new PlatformNotSupportedException("Linux invitation output requires ext4, XFS, Btrfs or tmpfs.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static FileStream OpenExistingThroughHeldProc(SafeFileHandle leafHandle, Stamp stamp)
    {
        using var proc = OpenAt(AtFdcwd, "/proc", OPath | DirectoryFlag() | NoFollowFlag() | OCloexec, 0);
        RequireProcFs(proc);
        var link = new byte[32];
        var length = readlinkat(Fd(proc), "self", link, (nuint)link.Length);
        if (length is < 1 or >= 32 ||
            Encoding.ASCII.GetString(link, 0, checked((int)length)) != GetProcessId().ToString(CultureInfo.InvariantCulture))
            throw new PlatformNotSupportedException("The held procfs self link does not identify this process.");
        using var self = OpenAt(Fd(proc), "self", OPath | DirectoryFlag() | OCloexec, 0);
        RequireProcFs(self);
        using var descriptors = OpenAt(Fd(self), "fd", OPath | DirectoryFlag() | NoFollowFlag() | OCloexec, 0);
        RequireProcFs(descriptors);
        // Only this last procfs magic link is followed, after the held target
        // was proved ordinary; recheck its native inode/device/owner immediately.
        var reopened = OpenAt(Fd(descriptors), Fd(leafHandle).ToString(CultureInfo.InvariantCulture), OCloexec, 0);
        try
        {
            var stream = new FileStream(reopened, FileAccess.Read);
            try { ValidateSame(stamp, RequireStamp(stream.SafeFileHandle, RegularType)); return stream; }
            catch { stream.Dispose(); throw; }
        }
        catch { reopened.Dispose(); throw; }
    }

    private static void RequireProcFs(SafeFileHandle proc)
    {
        var buffer = Marshal.AllocHGlobal(120);
        try
        {
            Marshal.Copy(new byte[120], 0, buffer, 120);
            if (Fstatfs(Fd(proc), buffer) != 0 || unchecked((ulong)Marshal.ReadInt64(buffer)) != 0x9fa0)
                throw new PlatformNotSupportedException("A qualified procfs descriptor route is required for existing invitations.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static SafeFileHandle OpenAt(int parent, string name, int flags, uint mode)
    {
        var fd = openat(parent, name, flags, mode);
        if (fd >= 0) return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        var error = Marshal.GetLastPInvokeError();
        if (error == 2) throw new FileNotFoundException("An invitation component is missing.");
        if (error == 17) throw new IOException("The invitation output already exists; no overwrite was attempted.");
        throw new IOException("Linux invitation descriptor admission failed (errno " + error + ").");
    }

    private static int Fd(SafeFileHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed) throw new IOException("A retained invitation descriptor closed unexpectedly.");
        return checked((int)handle.DangerousGetHandle());
    }

    internal static bool SupportedFileSystem(ulong magic) =>
        magic is 0xEF53 or 0x58465342 or 0x9123683E or 0x01021994;

    internal static (int Directory, int NoFollow) FlagsForArchitecture(Architecture architecture) => architecture switch
    {
        Architecture.X64 => (0x10000, 0x20000),
        Architecture.Arm64 => (0x4000, 0x8000),
        _ => throw new PlatformNotSupportedException("Linux invitation descriptor ABI is unsupported.")
    };
    private static int DirectoryFlag() => FlagsForArchitecture(RuntimeInformation.ProcessArchitecture).Directory;
    private static int NoFollowFlag() => FlagsForArchitecture(RuntimeInformation.ProcessArchitecture).NoFollow;

    [DllImport("libc", EntryPoint = "openat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int openat(int dirfd, string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Statx(int dirfd, string path, int flags, uint mask, IntPtr statxBuffer);
    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int Fstatfs(int fd, IntPtr statfsBuffer);
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();
    [DllImport("libc", EntryPoint = "getpid")]
    private static extern int GetProcessId();
    [DllImport("libc", EntryPoint = "readlinkat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern nint readlinkat(int dirfd, string path, [Out] byte[] buffer, nuint capacity);
}
