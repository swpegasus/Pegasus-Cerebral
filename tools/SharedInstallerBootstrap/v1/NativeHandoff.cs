using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.SetupBootstrap.Shared;

internal enum BootstrapProcessArchitecture { X86, X64 }

/// <summary>
/// Verifies the two inherited v1 handles before any product-specific package or
/// installer interpretation. The native parent retains its own stage ancestry and
/// resource handles; this child retains these two handles until the inner exit.
/// </summary>
internal sealed class NativeHandoff : IDisposable
{
    private const uint TokenQuery = 0x0008;
    private const uint SnapProcess = 0x00000002;
    private const uint WaitTimeout = 258;
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorInsufficientBuffer = 122;
    private readonly SafeFileHandle parent;
    private readonly SafeFileHandle stage;

    private NativeHandoff(SafeFileHandle parent, SafeFileHandle stage, string originalCommandLine,
        uint parentProcessId, long parentStartFileTime, string parentImagePath, string stagePath)
    {
        this.parent = parent;
        this.stage = stage;
        OriginalCommandLine = originalCommandLine;
        ParentProcessId = parentProcessId;
        ParentStartFileTime = parentStartFileTime;
        ParentImagePath = parentImagePath;
        StagePath = stagePath;
    }

    internal string OriginalCommandLine { get; }
    internal uint ParentProcessId { get; }
    internal long ParentStartFileTime { get; }
    internal string ParentImagePath { get; }
    internal string StagePath { get; }
    internal SafeFileHandle StageDirectoryHandle => stage;

    internal static NativeHandoff Open(string[] args) => Open(args, BootstrapProcessArchitecture.X64);

    internal static NativeHandoff Open(string[] args, BootstrapProcessArchitecture expectedArchitecture)
    {
        var expectedProcessArchitecture = expectedArchitecture switch
        {
            BootstrapProcessArchitecture.X86 => Architecture.X86,
            BootstrapProcessArchitecture.X64 => Architecture.X64,
            _ => throw new ArgumentOutOfRangeException(nameof(expectedArchitecture))
        };
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != expectedProcessArchitecture)
            throw new PlatformNotSupportedException("The installer handoff has the wrong Windows process architecture.");
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length != 6 || args[0] != "--original-command-line" ||
            args[2] != "--bootstrap-parent-handle" || args[4] != "--bootstrap-stage-handle")
            throw new InvalidDataException("The native bootstrap handle selectors are missing or misplaced.");
        var original = args[1];
        if (original is null || original.Length is < 1 or > 20000 ||
            original.Any(character => character is '\r' or '\n' or '\0'))
            throw new InvalidDataException("The original installer command line is unavailable or oversized.");
        var parentValue = ParseInheritedHandle(args[3]);
        var stageValue = ParseInheritedHandle(args[5]);
        if (parentValue == stageValue)
            throw new InvalidDataException("The native bootstrap handles overlap.");
        // Untrusted numeric selectors do not give this process ownership of an
        // arbitrary handle. Observe them without close rights until both kernel
        // objects and the actual native parent have been admitted.
        using var parent = new SafeFileHandle(parentValue, ownsHandle: false);
        using var stage = new SafeFileHandle(stageValue, ownsHandle: false);

        var parentId = GetProcessId(parent);
        if (parentId == 0 || parentId == GetCurrentProcessId() || ActualParentId() != parentId ||
            WaitForSingleObject(parent, 0) != WaitTimeout ||
            !GetProcessTimes(parent, out var parentCreated, out _, out _, out _) ||
            !GetProcessTimes(GetCurrentProcess(), out var childCreated, out _, out _, out _))
            throw new InvalidDataException("The real native bootstrap parent is unavailable.");
        var parentStart = parentCreated.Ticks;
        if (parentStart <= 0 || parentStart >= childCreated.Ticks ||
            !ProcessIdToSessionId(parentId, out var parentSession) ||
            !ProcessIdToSessionId(GetCurrentProcessId(), out var childSession) ||
            parentSession == 0 || parentSession != childSession)
            throw new InvalidDataException("The native bootstrap generation or session does not match.");

        RequireElevatedSameOwner(parent);
        var parentImage = ParentImagePathFromHandle(parent);
        var stagePath = StagePathFromHandle(stage, parentId);
        if (Environment.ProcessPath is not { } runningImage ||
            !Same(runningImage, Path.Combine(stagePath, "managed-verifier.exe")) ||
            !Same(Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR"), stagePath) ||
            !Same(Environment.GetEnvironmentVariable("TEMP"), stagePath) ||
            !Same(Environment.GetEnvironmentVariable("TMP"), stagePath))
            throw new InvalidDataException("The managed bootstrap is outside its protected native bundle.");

        // Adopt exactly these two inherited original file/process objects once,
        // only after all shape, kernel owner, session, image and stage checks.
        return new NativeHandoff(new SafeFileHandle(parentValue, ownsHandle: true),
            new SafeFileHandle(stageValue, ownsHandle: true), original, parentId,
            parentStart, parentImage, stagePath);
    }

    internal void RequireStillOwned()
    {
        if (parent.IsClosed || stage.IsClosed || GetProcessId(parent) != ParentProcessId ||
            WaitForSingleObject(parent, 0) != WaitTimeout ||
            !GetProcessTimes(parent, out var created, out _, out _, out _) ||
            created.Ticks != ParentStartFileTime ||
            !Same(ParentImagePathFromHandle(parent), ParentImagePath) ||
            !Same(StagePathFromHandle(stage, ParentProcessId), StagePath))
            throw new InvalidDataException("The native bootstrap owner or protected stage changed.");
    }

    public void Dispose() { stage.Dispose(); parent.Dispose(); }

    private static IntPtr ParseInheritedHandle(string text)
    {
        var bits = ParseInheritedHandleBits(text, IntPtr.Size);
        // The decimal wire value is unsigned. Construct a 32-bit pointer from
        // its exact bit pattern, including valid values with the high bit set.
        return IntPtr.Size == 4 ? new IntPtr(unchecked((int)(uint)bits)) :
            new IntPtr(unchecked((long)bits));
    }

    internal static ulong ParseInheritedHandleBits(string text, int pointerBytes)
    {
        RequirePointerBytes(pointerBytes);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length is < 1 or > 20 || text.Length > 1 && text[0] == '0' ||
            text.Any(character => character is < '0' or > '9') ||
            !ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException("An inherited native bootstrap handle is invalid.");
        return RequireNativeHandleBits(value, pointerBytes);
    }

    internal static ulong UnsignedNativeHandleBits(long signedValue, int pointerBytes)
    {
        RequirePointerBytes(pointerBytes);
        if (pointerBytes == 4 && signedValue is < int.MinValue or > int.MaxValue)
            throw new InvalidDataException("A native bootstrap handle has an invalid width.");
        var bits = pointerBytes == 4 ? unchecked((uint)(int)signedValue) : unchecked((ulong)signedValue);
        return RequireNativeHandleBits(bits, pointerBytes);
    }

    private static ulong RequireNativeHandleBits(ulong bits, int pointerBytes)
    {
        // Negative pseudo-handles -1 through -6 are not inherited kernel
        // objects. Numeric admission remains separate from this shape check.
        var maximum = pointerBytes == 4 ? uint.MaxValue : ulong.MaxValue;
        if (bits == 0 || bits > maximum - 6)
            throw new InvalidDataException("An inherited native bootstrap handle is invalid.");
        return bits;
    }

    private static void RequirePointerBytes(int pointerBytes)
    {
        if (pointerBytes is not (4 or 8))
            throw new ArgumentOutOfRangeException(nameof(pointerBytes));
    }

    private static uint ActualParentId()
    {
        using var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
        for (var count = 0; count < 100000; count++)
        {
            if (entry.ProcessId == GetCurrentProcessId()) return entry.ParentProcessId;
            if (!Process32Next(snapshot, ref entry))
            {
                if (Marshal.GetLastWin32Error() == ErrorNoMoreFiles) break;
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        throw new InvalidDataException("The real native bootstrap parent could not be resolved.");
    }

    private static void RequireElevatedSameOwner(SafeFileHandle process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        using (var current = WindowsIdentity.GetCurrent())
        {
            if (current.User is null || !new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("The managed bootstrap is not elevated.");
            var owner = TokenUserSid(token);
            if (owner != current.User.Value || !TokenElevated(token))
                throw new UnauthorizedAccessException("The native bootstrap is not the elevated current owner.");
        }
    }

    private static string TokenUserSid(SafeFileHandle token)
    {
        using var value = TokenInformation(token, 1);
        if (value.Length < IntPtr.Size) throw new InvalidDataException("The native bootstrap owner token is incomplete.");
        var sid = Marshal.ReadIntPtr(value.Address);
        if (sid == IntPtr.Zero) throw new InvalidDataException("The native bootstrap owner SID is unavailable.");
        return new SecurityIdentifier(sid).Value;
    }

    private static bool TokenElevated(SafeFileHandle token)
    {
        // TOKEN_ELEVATION is one DWORD. Windows can reject a null sizing query
        // for this class with ERROR_BAD_LENGTH even when the handle is valid.
        if (!GetTokenElevation(token, 20, out var elevated, sizeof(uint), out var actual))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (actual != sizeof(uint))
            throw new InvalidDataException("The native bootstrap elevation token is incomplete.");
        return elevated != 0;
    }

    private sealed class NativeBuffer(int length) : IDisposable
    {
        internal IntPtr Address { get; } = Marshal.AllocHGlobal(length);
        internal int Length { get; } = length;
        public void Dispose() => Marshal.FreeHGlobal(Address);
    }

    private static NativeBuffer TokenInformation(SafeFileHandle token, int kind)
    {
        if (GetTokenInformation(token, kind, IntPtr.Zero, 0, out var length) ||
            Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || length is < 4 or > 4096)
            throw new InvalidDataException("The native bootstrap token shape is unavailable.");
        var value = new NativeBuffer(length);
        if (GetTokenInformation(token, kind, value.Address, length, out var actual) && actual == length)
            return value;
        value.Dispose();
        throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static string ParentImagePathFromHandle(SafeFileHandle process)
    {
        var path = new StringBuilder(512);
        var length = (uint)path.Capacity;
        if (!QueryFullProcessImageName(process, 0, path, ref length) || length is < 4 or > 240)
            throw new InvalidDataException("The native bootstrap image is unavailable or oversized.");
        var value = path.ToString();
        if (!Path.IsPathFullyQualified(value) || !Same(Path.GetFullPath(value), value))
            throw new InvalidDataException("The native bootstrap image is noncanonical.");
        return value;
    }

    private static string StagePathFromHandle(SafeFileHandle directory, uint parentId)
    {
        if (!GetFileInformationByHandle(directory, out var information) ||
            (information.Attributes & 0x410) != 0x10)
            throw new InvalidDataException("The protected native stage is not a plain directory.");
        var path = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(directory, path, (uint)path.Capacity, 0);
        if (length is < 8 or >= 512 || !path.ToString().StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new InvalidDataException("The protected native stage path is unavailable.");
        var value = path.ToString()[4..];
        var programData = ProgramDataPath();
        if (value.Length > 200 ||
            !Same(Path.GetDirectoryName(value), programData) ||
            !Path.GetFileName(value).StartsWith("PegasusSetup-" + parentId + "-", StringComparison.Ordinal))
            throw new InvalidDataException("The protected stage is outside the native bootstrap location.");
        RequireStageSecurity(directory);
        return value;
    }

    private static string ProgramDataPath()
    {
        var folder = new Guid("62AB5D82-FDC1-4DC3-A9DD-070D1D495D97");
        var status = SHGetKnownFolderPath(ref folder, 0, IntPtr.Zero, out var pointer);
        if (status < 0 || pointer == IntPtr.Zero)
        {
            if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
            throw new InvalidDataException("The native bootstrap ProgramData root is unavailable.");
        }
        try
        {
            var path = Marshal.PtrToStringUni(pointer);
            if (path is null || path.Length is < 3 or > 200 ||
                !Path.IsPathFullyQualified(path) || !Same(Path.GetFullPath(path), path))
                throw new InvalidDataException("The native bootstrap ProgramData root is invalid.");
            return path;
        }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    private static void RequireStageSecurity(SafeFileHandle directory)
    {
        const uint ownerAndDacl = 0x1 | 0x4;
        var status = GetSecurityInfo(directory, 1, ownerAndDacl, out _, out _, out _, out _, out var descriptor);
        if (status != 0 || descriptor == IntPtr.Zero)
        {
            if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor);
            throw new UnauthorizedAccessException("The native bootstrap stage access list is unavailable.");
        }
        try
        {
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 65_536)
                throw new UnauthorizedAccessException("The native bootstrap stage access list is oversized.");
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            RequireStageSecurity(new RawSecurityDescriptor(bytes, 0));
        }
        finally { _ = LocalFree(descriptor); }
    }

    private static void RequireStageSecurity(RawSecurityDescriptor security)
    {
        var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value;
        var owner = security.Owner?.Value;
        if (!security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) ||
            !security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) ||
            owner is null || owner != admin && owner != system)
            throw new UnauthorizedAccessException("The native bootstrap stage lacks its protected owner.");
        var principals = new HashSet<string>(StringComparer.Ordinal);
        var rules = security.DiscretionaryAcl;
        if (rules is null || rules.Count != 2)
            throw new UnauthorizedAccessException("The native bootstrap stage access list is unexpected.");
        foreach (GenericAce rule in rules)
            if (rule is not CommonAce allowed || allowed.IsCallback ||
                (allowed.AceFlags & AceFlags.Inherited) != 0 ||
                allowed.AceQualifier != AceQualifier.AccessAllowed ||
                allowed.AccessMask != 0x001F01FF || !principals.Add(allowed.SecurityIdentifier.Value))
                throw new UnauthorizedAccessException("The native bootstrap stage grants unexpected access.");
        if (!principals.SetEquals([admin, system]))
            throw new UnauthorizedAccessException("The native bootstrap stage grants unexpected access.");
    }

    private static bool Same(string? first, string? second) => first is not null && second is not null &&
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        internal uint Low, High;
        internal long Ticks => ((long)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal FileTime Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size, References, ProcessId;
        internal UIntPtr Heap;
        internal uint ModuleId, Threads, ParentProcessId;
        internal int BasePriority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        internal string ImageName;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetProcessId(SafeFileHandle process);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeFileHandle process, out FileTime created, out FileTime exited,
        out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out FileTime created, out FileTime exited,
        out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode,
        ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeFileHandle process, uint flags, StringBuilder path, ref uint length);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode,
        ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("shell32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeFileHandle process, uint desiredAccess, out SafeFileHandle token);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeFileHandle token, int kind, IntPtr value, int length, out int actual);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenElevation(SafeFileHandle token, int kind, out uint elevated, int length, out int actual);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
