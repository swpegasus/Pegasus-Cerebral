using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Cerebral.Core;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Worker;

internal sealed record WorkerInvitationPreview(string Contract, string Intent, string Path, string Location, bool Ready);

/// <summary>A one-time bearer invitation is written only through a retained,
/// private CreateNew file. A preview is advisory and performs no mutation;
/// Reserve repeats all admission at the effect boundary.</summary>
internal static class WorkerInvitationOutput
{
    private const string Contract = "pegasus.cerebral.worker-invitation-output/1";
    private const string OperatorFolder = "Pegasus/Cerebral/Worker/Invitations";
    private const uint FileListDirectory = 0x00020081;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private static readonly StringComparison Paths = StringComparison.OrdinalIgnoreCase;

    [SupportedOSPlatform("windows")]
    internal static WorkerInvitationPreview Inspect(string dataDirectory, string name, string? explicitOutput)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Private Worker invitations require Windows.");
        var sid = OperatorSid();
        _ = Canonical(dataDirectory, directory: true);
        var explicitChoice = explicitOutput is not null;
        string output;
        string location;
        if (explicitChoice)
        {
            output = Canonical(explicitOutput!, directory: false);
            location = "explicit";
            InspectParents(Path.GetDirectoryName(output)!, sid, requirePrivateLeaf: true);
        }
        else
        {
            // Standalone service registration grants LocalService mutation in DataDir.
            // Its invitation must remain private across that planned grant.
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local)) throw new UnauthorizedAccessException("The installer operator has no private local data folder.");
            output = Canonical(Path.Combine(local, OperatorFolder.Replace('/', Path.DirectorySeparatorChar),
                "Pegasus-" + SafeStem(name) + WorkerProvisioningPackage.Extension), directory: false);
            InspectParents(Path.GetDirectoryName(output)!, sid, requirePrivateLeaf: false);
            location = "operator-profile";
        }
        RejectProgramSource(output);
        if (ExistingOrdinaryFile(output)) RequireExistingPrivateFile(output, sid);
        return new(Contract, explicitChoice ? "explicit" : "default", output, location, true);
    }

    internal static byte[] EncodeNsisPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || path.Any(char.IsControl))
            throw new InvalidDataException("Invitation path cannot be projected to the installer.");
        return new UnicodeEncoding(false, false, true).GetBytes(path + "\r\n");
    }

    internal static Reservation Reserve(string dataDirectory, string name, string? explicitOutput,
        string? expectedOutput = null)
    {
        if (OperatingSystem.IsLinux())
            return WorkerInvitationOutputUnix.Reserve(dataDirectory, name, explicitOutput, expectedOutput);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Private Worker invitation output requires Windows or admitted Linux.");
        var preview = Inspect(dataDirectory, name, explicitOutput);
        if (expectedOutput is not null && !preview.Path.Equals(Canonical(expectedOutput, directory: false), Paths))
            throw new InvalidOperationException("The invitation destination changed after review; inspect it again before finalizing.");
        var sid = OperatorSid();
        var parents = new List<SafeFileHandle>();
        FileStream? file = null;
        var created = false;
        try
        {
            var directory = Path.GetDirectoryName(preview.Path)!;
            RetainParents(directory, sid, parents, explicitOutput is not null);
            ScopedFilePolicy.RejectLinks(preview.Path);
            if (ExistingOrdinaryFile(preview.Path))
            {
                file = new FileStream(preview.Path, FileMode.Open, FileAccess.Read, FileShare.None);
                RequireHeldFile(file, preview.Path, sid);
                return new(preview.Path, file, parents, existing: true);
            }
            var security = PrivateFileSecurity(sid);
            file = new FileInfo(preview.Path).Create(FileMode.CreateNew,
                FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize,
                FileShare.None, 4096, FileOptions.WriteThrough, security);
            created = true;
            RequireHeldFile(file, preview.Path, sid);
            return new(preview.Path, file, parents, existing: false);
        }
        catch (Exception error)
        {
            var cleanup = CloseAll(() => file?.Dispose(), parents.AsEnumerable().Reverse().Select<SafeFileHandle, Action>(
                parent => parent.Dispose));
            var cause = cleanup is null ? error : new AggregateException(error, cleanup);
            if (created)
                throw new IOException("Private invitation output was created but not admitted at " + preview.Path +
                    "; it may be empty or uncertain. Inspect it before any retry.", cause);
            if (cleanup is not null)
                throw new IOException("Invitation reservation cleanup is uncertain at " + preview.Path +
                    "; inspect the exact output before retrying.", cause);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void InspectParents(string directory, string sid, bool requirePrivateLeaf)
    {
        ScopedFilePolicy.RejectLinks(directory);
        var leafExists = ExistingDirectory(directory);
        if (requirePrivateLeaf && !leafExists) throw new DirectoryNotFoundException("The selected invitation output folder does not exist.");
        var nearest = true;
        for (string? path = directory; path is not null; path = Path.GetDirectoryName(path))
        {
            if (!ExistingDirectory(path)) { nearest = false; continue; }
            using var handle = OpenDirectory(path, FileListDirectory, 3, IntPtr.Zero, 3,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("Invitation directory inspection is unavailable.");
            RequireDirectory(handle, path, sid, privateLeaf: nearest && leafExists);
            nearest = false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ExistingOrdinaryFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("The invitation output is not an ordinary file.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static void RetainParents(string directory, string sid, List<SafeFileHandle> handles, bool explicitChoice)
    {
        var chain = new Stack<string>();
        for (string? path = directory; path is not null; path = Path.GetDirectoryName(path)) chain.Push(path);
        while (chain.TryPop(out var path))
        {
            ScopedFilePolicy.RejectLinks(path);
            if (!ExistingDirectory(path))
            {
                if (explicitChoice) throw new DirectoryNotFoundException("The selected invitation folder does not exist.");
                if (handles.Count == 0) throw new DirectoryNotFoundException("The invitation volume is unavailable.");
                new DirectoryInfo(path).Create(PrivateDirectorySecurity(sid));
            }
            var handle = OpenDirectory(path, FileListDirectory, 3, IntPtr.Zero, 3,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); throw new IOException("Invitation directory custody is unavailable."); }
            handles.Add(handle);
            RequireDirectory(handle, path, sid, privateLeaf: path.Equals(directory, Paths));
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ExistingDirectory(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("An invitation ancestor is not a plain directory.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static void RequireExistingPrivateFile(string path, string sid)
    {
        ScopedFilePolicy.RejectLinks(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        RequireHeldPath(file.SafeFileHandle, path, directory: false);
        if (file.Length is < 1 or > WorkerProvisioningPackage.MaximumBytes)
            throw new InvalidDataException("The existing invitation is not a bounded ordinary file.");
        RequirePrivateSecurity(SecurityFromHandle(file.SafeFileHandle, sid, privateLeaf: true, directory: false), sid);
    }

    [SupportedOSPlatform("windows")]
    private static void RequireHeldFile(FileStream file, string path, string sid)
    {
        RequireHeldPath(file.SafeFileHandle, path, directory: false);
        RequirePrivateSecurity(SecurityFromHandle(file.SafeFileHandle, sid, privateLeaf: true, directory: false), sid);
        if (file.Length > WorkerProvisioningPackage.MaximumBytes)
            throw new InvalidDataException("The invitation exceeds its bounded size.");
    }

    [SupportedOSPlatform("windows")]
    private static void RequireDirectory(SafeFileHandle handle, string path, string sid, bool privateLeaf)
    {
        RequireHeldPath(handle, path, directory: true);
        var systemVolume = !privateLeaf && path.Equals(Path.GetPathRoot(Environment.SystemDirectory), Paths) &&
            new DriveInfo(path).DriveType == DriveType.Fixed && IsVolumeRoot(handle);
        var security = SecurityFromHandle(handle, sid, privateLeaf, directory: true, systemVolume);
        if (privateLeaf) RequirePrivateSecurity(security, sid);
        else RequireSafeAncestor((DirectorySecurity)security, sid, systemVolume);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsVolumeRoot(SafeFileHandle handle)
    {
        // Require the opened directory itself to be the volume, never a mapped subfolder.
        const string prefix = @"\\?\Volume{";
        var final = new StringBuilder(64);
        var count = GetFinalPathNameByHandle(handle, final, final.Capacity, 1); // VOLUME_NAME_GUID
        if (count != prefix.Length + 38 || final.Length != count) return false;
        var path = final.ToString();
        return path.StartsWith(prefix, Paths) && path.EndsWith(@"}\", StringComparison.Ordinal) &&
            Guid.TryParseExact(path.AsSpan(prefix.Length, 36), "D", out _);
    }

    [SupportedOSPlatform("windows")]
    private static FileSystemSecurity SecurityFromHandle(SafeFileHandle handle, string sid, bool privateLeaf, bool directory,
        bool systemVolume = false)
    {
        var status = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var descriptor);
        if (status != 0 || descriptor == IntPtr.Zero)
            throw new IOException("The held invitation object's security could not be inspected.");
        try
        {
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is 0 or > 65536) throw new InvalidDataException("The invitation security descriptor is not bounded.");
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            RequireRawAccessDescriptor(bytes, sid, privateLeaf, systemVolume);
            FileSystemSecurity security = directory ? new DirectorySecurity() : new FileSecurity();
            security.SetSecurityDescriptorBinaryForm(bytes);
            return security;
        }
        finally { _ = LocalFree(descriptor); }
    }

    [SupportedOSPlatform("windows")]
    private static void RequireHeldPath(SafeFileHandle handle, string path, bool directory)
    {
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & 0x410) != (directory ? 0x10 : 0) || (!directory && info.Links != 1))
            throw new IOException("The invitation path has no ordinary single-link identity.");
        var final = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(handle, final, final.Capacity, 0);
        if (length is 0 or >= 512 || !final.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !Path.TrimEndingDirectorySeparator(final.ToString()[4..]).Equals(Path.TrimEndingDirectorySeparator(path), Paths))
            throw new IOException("The invitation path changed identity.");
    }

    [SupportedOSPlatform("windows")]
    private static void RequirePrivateSecurity(FileSystemSecurity security, string sid)
    {
        RequireRawAccessDescriptor(security.GetSecurityDescriptorBinaryForm(), sid, privateLeaf: true);
        if (!security.AreAccessRulesProtected || security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            owner.Value != sid) throw new PrivateDefaultIneligibleException("Invitation output must belong to the installer operator with protected access rules.");
        var allowed = new HashSet<string>(StringComparer.Ordinal) { sid, "S-1-5-18", "S-1-5-32-544" };
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (rules.Count is < 1 or > 128) throw new PrivateDefaultIneligibleException("Invitation output access rules are unavailable or oversized.");
        foreach (FileSystemAccessRule rule in rules)
            if (rule.AccessControlType == AccessControlType.Allow && !allowed.Contains(rule.IdentityReference.Value))
                throw new PrivateDefaultIneligibleException("Invitation output grants access outside the installer operator and system administrators.");
    }

    [SupportedOSPlatform("windows")]
    private static void RequireSafeAncestor(DirectorySecurity security, string sid, bool systemVolume)
    {
        RequireRawAccessDescriptor(security.GetSecurityDescriptorBinaryForm(), sid, privateLeaf: false, systemVolume);
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || owner.Value != sid && owner.Value is not ("S-1-5-18" or "S-1-5-32-544" or
                "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"))
            throw new PrivateDefaultIneligibleException("An invitation ancestor has a foreign owner.");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (rules.Count > 128) throw new PrivateDefaultIneligibleException("Invitation ancestor policy is oversized.");
        const FileSystemRights replacement = FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in rules)
            if (rule.AccessControlType == AccessControlType.Allow &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                rule.IdentityReference.Value != sid && rule.IdentityReference.Value is not ("S-1-5-18" or "S-1-5-32-544") &&
                (rule.FileSystemRights & replacement) != 0 &&
                !IsVolumeModify(systemVolume, rule.IdentityReference.Value, (uint)rule.FileSystemRights))
                throw new PrivateDefaultIneligibleException("An invitation ancestor permits foreign replacement.");
    }

    // Modify on the Windows volume itself grants no right to delete a child,
    // change permissions or take ownership. Each child still has its own checks.
    private static bool IsVolumeModify(bool systemVolume, string principal, uint rights) =>
        systemVolume && principal == "S-1-5-11" &&
        rights == (uint)(FileSystemRights.Modify | FileSystemRights.Synchronize);

    // This pure check precedes .NET's common-rule projection; a null DACL or an
    // unprojected ACE must never appear to be an empty, harmless rule list.
    [SupportedOSPlatform("windows")]
    internal static void RequireRawAccessDescriptor(byte[] bytes, string sid, bool privateLeaf, bool systemVolume = false)
    {
        if (bytes is null || bytes.Length is < 20 or > 65536)
            throw new InvalidDataException("Invitation access policy is unavailable or oversized.");
        var raw = new RawSecurityDescriptor(bytes, 0);
        if ((raw.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 || raw.DiscretionaryAcl is null ||
            raw.DiscretionaryAcl.Count is < 1 or > 128)
            throw new UnauthorizedAccessException("Invitation access policy has no bounded discretionary ACL.");
        const uint knownFileRights = 0x001F01FF;
        const uint genericRights = 0xF0000000;
        // Generic Read/Execute are the exact Windows file/directory read/traverse mapping.
        // Append-only (0x4) cannot replace an existing held child; write-data,
        // write-attributes, delete, child-delete and generic write/all can.
        const uint foreignReadAndAppend = 0x001200AD | 0xA0000000;
        foreach (GenericAce ace in raw.DiscretionaryAcl)
        {
            if (ace is not CommonAce common || common.AceType is not (AceType.AccessAllowed or AceType.AccessDenied) ||
                common.SecurityIdentifier is null)
                throw new UnauthorizedAccessException("Invitation access policy contains an unsupported access rule.");
            if (common.AceType == AceType.AccessDenied) continue;
            var principal = common.SecurityIdentifier.Value;
            var trusted = principal == sid || principal is "S-1-5-18" or "S-1-5-32-544" ||
                !privateLeaf && principal == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
            var rights = unchecked((uint)common.AccessMask);
            if ((rights & ~(knownFileRights | genericRights)) != 0 ||
                (!trusted && (privateLeaf || (ace.AceFlags & AceFlags.InheritOnly) == 0 &&
                    (rights & ~foreignReadAndAppend) != 0 && !IsVolumeModify(systemVolume, principal, rights))))
                throw new UnauthorizedAccessException("Invitation access policy grants unsupported or foreign mutation rights.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity PrivateDirectorySecurity(string sid)
    {
        var security = new DirectorySecurity();
        security.SetOwner(new SecurityIdentifier(sid)); security.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { sid, "S-1-5-18", "S-1-5-32-544" })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(principal), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity PrivateFileSecurity(string sid)
    {
        var security = new FileSecurity();
        security.SetOwner(new SecurityIdentifier(sid)); security.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { sid, "S-1-5-18", "S-1-5-32-544" })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(principal), FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static string OperatorSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is null || identity.IsSystem) throw new UnauthorizedAccessException("The installer operator identity is unavailable.");
        return identity.User.Value;
    }

    private static string SafeStem(string name)
    {
        if (name.Length is < 1 or > 64 || name[0] is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9') ||
            name.EndsWith('.') || name.EndsWith(' ') || name.Any(c => c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.' or ' ')))
            throw new InvalidDataException("Choose an explicit private invitation path for this Worker name.");
        return name;
    }

    [SupportedOSPlatform("windows")]
    private static string Canonical(string path, bool directory)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length is < 3 or > 240 ||
            !((path[0] is >= 'A' and <= 'Z') || (path[0] is >= 'a' and <= 'z')) ||
            path[1] != ':' || path[2] != Path.DirectorySeparatorChar ||
            GetDriveType(path[..3]) != 3 || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.Any(char.IsControl) || path.Contains('"'))
            throw new InvalidDataException("The invitation path is not a bounded local absolute path.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!full.Equals(Path.TrimEndingDirectorySeparator(path), Paths) || full.IndexOf(':', 2) >= 0 ||
            full.Split(Path.DirectorySeparatorChar).Any(part => part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(new[] { '<', '>', '|', '?', '*' }) >= 0 || ReservedDevice(part)))
            throw new InvalidDataException("The invitation path is noncanonical.");
        if (!directory && !full.EndsWith(WorkerProvisioningPackage.Extension, Paths))
            throw new InvalidDataException("Invitation output must end with .CerebralWorker.");
        ScopedFilePolicy.RejectLinks(full);
        return full;
    }

    private static bool ReservedDevice(string part)
    {
        var stem = part.Split('.', 2)[0].TrimEnd(' ');
        return stem.Equals("CON", Paths) || stem.Equals("PRN", Paths) || stem.Equals("AUX", Paths) ||
            stem.Equals("NUL", Paths) ||
            (stem.Length == 4 && (stem[3] is >= '1' and <= '9' or '¹' or '²' or '³') &&
             (stem.StartsWith("COM", Paths) || stem.StartsWith("LPT", Paths)));
    }

    [SupportedOSPlatform("windows")]
    private static void RejectProgramSource(string output)
    {
        var executable = Environment.ProcessPath ?? throw new IOException("The Worker process image is unavailable.");
        var nativeCode = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        var managedCode = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var managedAssembly = typeof(WorkerInvitationOutput).Assembly.Location;
        var assemblyCode = string.IsNullOrEmpty(managedAssembly) ? managedCode : Path.GetDirectoryName(Path.GetFullPath(managedAssembly))!;
        static string? KitRoot(string code)
        {
            var workers = Path.GetDirectoryName(code);
            return workers is not null && Path.GetFileName(workers).Equals("Workers", StringComparison.OrdinalIgnoreCase) ?
                Path.GetDirectoryName(workers) : null;
        }
        foreach (var forbidden in new[] { nativeCode, managedCode, assemblyCode,
                     KitRoot(nativeCode), KitRoot(managedCode), KitRoot(assemblyCode), InstallationPaths.InstallDirectory })
            if (!string.IsNullOrEmpty(forbidden) && (output.Equals(forbidden, Paths) ||
                output.StartsWith(Path.TrimEndingDirectorySeparator(forbidden) + Path.DirectorySeparatorChar, Paths)))
                throw new UnauthorizedAccessException("Invitation output cannot be inside program or signed source files.");
    }

    private sealed class PrivateDefaultIneligibleException(string message) : UnauthorizedAccessException(message);

    internal sealed class Reservation(string path, FileStream stream, List<SafeFileHandle> parents, bool existing,
        Action? requireCoordinates = null) : IDisposable
    {
        internal string Path { get; } = path;
        internal FileStream Stream { get; } = stream;
        internal bool Existing { get; } = existing;
        internal void RequireCurrentCoordinates() => requireCoordinates?.Invoke();
        internal T With<T>(Func<Reservation, T> action)
        {
            Exception? operation = null;
            T result = default!;
            try { result = action(this); }
            catch (Exception error) { operation = error; }
            Exception? cleanup = null;
            try { Dispose(); }
            catch (Exception error) { cleanup = error; }
            if (operation is not null)
            {
                if (cleanup is not null)
                    throw new IOException("Invitation operation and output close are uncertain at " + Path +
                        "; inspect the exact output and Worker state before retrying.",
                        new AggregateException(operation, cleanup));
                ExceptionDispatchInfo.Capture(operation).Throw();
            }
            if (cleanup is not null)
                throw new IOException("Invitation output close is uncertain at " + Path +
                    "; inspect the exact output and Worker state before retrying.", cleanup);
            return result;
        }
        public void Dispose()
        {
            var cleanup = CloseAll(Stream.Dispose, parents.AsEnumerable().Reverse().Select<SafeFileHandle, Action>(
                parent => parent.Dispose));
            if (cleanup is not null) throw cleanup;
        }
    }

    internal static Exception? CloseAll(Action streamClose, IEnumerable<Action> ancestorCloses)
    {
        var errors = new List<Exception>();
        try { streamClose(); } catch (Exception error) { errors.Add(error); }
        foreach (var close in ancestorCloses)
            try { close(); } catch (Exception error) { errors.Add(error); }
        return errors.Count switch { 0 => null, 1 => errors[0], _ => new AggregateException(errors) };
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInfo
    { internal uint Attributes; internal NativeTime Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out NativeInfo information);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int length, uint flags);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint securityInformation,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDriveType(string root);
}
