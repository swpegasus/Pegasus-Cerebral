using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using Cerebral.Client;
using Cerebral.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Tools;

/// <summary>Authenticates the resident host before its caller sends a handshake, credential or command.
/// It neither implements the wire protocol nor changes enrollment, grants, services or Windows trust.</summary>
internal static class CortexResidentServerIdentity
{
    internal const string PipePrefix = "pegasus-cortex-application-user-v2";

    [SupportedOSPlatform("windows")]
    internal static async Task<CortexResidentServerLease> ConnectAsync(InstalledUserWorkerBinding enrollment,
        int session, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Resident Cortex identity requires Windows.");
        ArgumentNullException.ThrowIfNull(enrollment);
        enrollment.Validate();
        if (session <= 0) throw CortexResidentServerPolicy.Refuse();
        cancellationToken.ThrowIfCancellationRequested();
        if (InstalledWorkerBindingStore.ReadRegisteredUser() != enrollment) throw CortexResidentServerPolicy.Refuse();

        RegistryAnchor? registration = null;
        CodeLease? workerImage = null, hostImage = null;
        ProcessProof? caller = null, peer = null;
        NamedPipeClientStream? pipe = null;
        try
        {
            registration = RegistryAnchor.Open();
            var hostExecutable = registration.ReadCurrent();
            // File and ancestor handles deny replacement while their identity is being used.
            workerImage = CodeLease.Open(enrollment.WorkerExecutable, Path.GetDirectoryName(enrollment.WorkerExecutable)!);
            hostImage = CodeLease.Open(hostExecutable, registration.InstallDirectory);
            var workerPublisher = workerImage.ReadPublisher();
            var hostPublisher = hostImage.ReadPublisher();
            CortexResidentServerPolicy.RequirePublisher(workerPublisher, hostPublisher);
            caller = ProcessProof.Open(checked((uint)Environment.ProcessId), null);
            var callerFacts = caller.ReadCurrent();
            CortexResidentServerPolicy.RequireProcess(enrollment, session, enrollment.WorkerExecutable, callerFacts);

            // This connector requests client-only rights and identification SQOS. It sends no bytes.
            pipe = await InstalledWorkerWindows.ConnectClientAsync(PipePrefix + "-" + session.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
            var first = InstalledWorkerWindows.ObserveServerProcess(pipe);
            peer = ProcessProof.Open(checked((uint)first.ProcessId), pipe);
            var peerFacts = peer.ReadCurrent();
            CortexResidentServerPolicy.RequireObservedGeneration(first, peerFacts);
            CortexResidentServerPolicy.RequireProcess(enrollment, session, hostExecutable, peerFacts);

            var retainedRegistration = registration; var retainedWorker = workerImage; var retainedHost = hostImage;
            var retainedCaller = caller; var retainedPeer = peer;
            void RequireCurrent()
            {
                if (InstalledWorkerBindingStore.ReadRegisteredUser() != enrollment ||
                    !InstalledWorkerBinding.PathEquals(retainedRegistration.ReadCurrent(), hostExecutable, false))
                    throw CortexResidentServerPolicy.Refuse();
                var currentCaller = retainedCaller.ReadCurrent(); var currentPeer = retainedPeer.ReadCurrent();
                CortexResidentServerPolicy.RequireUnchanged(callerFacts, currentCaller);
                CortexResidentServerPolicy.RequireUnchanged(peerFacts, currentPeer);
                CortexResidentServerPolicy.RequireProcess(enrollment, session, enrollment.WorkerExecutable, currentCaller);
                CortexResidentServerPolicy.RequireProcess(enrollment, session, hostExecutable, currentPeer);
                CortexResidentServerPolicy.RequirePublisher(workerPublisher, retainedWorker.ReadPublisher());
                CortexResidentServerPolicy.RequirePublisher(hostPublisher, retainedHost.ReadPublisher());
            }
            cancellationToken.ThrowIfCancellationRequested();
            RequireCurrent();
            cancellationToken.ThrowIfCancellationRequested();
            var lease = new CortexResidentServerLease(pipe, hostExecutable, RequireCurrent,
                [registration, workerImage, hostImage, caller, peer]);
            registration = null; workerImage = null; hostImage = null; caller = null; peer = null; pipe = null;
            return lease;
        }
        finally
        {
            // Only resources not transferred to a successful lease remain here.
            try { pipe?.Dispose(); }
            finally
            {
                try { peer?.Dispose(); }
                finally
                {
                    try { caller?.Dispose(); }
                    finally
                    {
                        try { hostImage?.Dispose(); }
                        finally { try { workerImage?.Dispose(); } finally { registration?.Dispose(); } }
                    }
                }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class RegistryAnchor : IDisposable
    {
        private const string RegistryPath = @"SOFTWARE\Pegasus\Cortex";
        private readonly RegistryKey machine, key;
        private readonly InstalledCortexLocation registered;
        internal string InstallDirectory => registered.InstallDirectory;
        private RegistryAnchor(RegistryKey machine, RegistryKey key)
        {
            this.machine = machine; this.key = key;
            registered = ReadRegistration();
        }
        internal static RegistryAnchor Open()
        {
            var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            RegistryKey? key = null;
            try
            {
                key = machine.OpenSubKey(RegistryPath, RegistryKeyPermissionCheck.ReadSubTree,
                    RegistryRights.QueryValues | RegistryRights.ReadPermissions) ?? throw CortexResidentServerPolicy.Refuse();
                return new(machine, key);
            }
            catch { key?.Dispose(); machine.Dispose(); throw; }
        }
        internal string ReadCurrent()
        {
            var current = ReadRegistration();
            if (current != registered) throw CortexResidentServerPolicy.Refuse();
            return CortexResidentServerPolicy.HostExecutable(current.InstallDirectory, current.NativeHostPath);
        }

        // Resolve the active catalog only from the same protected, retained registry key.
        private InstalledCortexLocation ReadRegistration()
        {
            var install = ReadProtectedValue("InstallLocation") ?? throw CortexResidentServerPolicy.Refuse();
            CortexResidentServerPolicy.RequireInstallDirectory(install);
            var location = InstalledCortexDiscovery.FromRegistration(install, ReadProtectedValue("DataLocation"))
                ?? throw CortexResidentServerPolicy.Refuse();
            return location with { ReleaseVersion = ReadProtectedValue("ReleaseVersion") };
        }

        private string? ReadProtectedValue(string name)
        {
            RequireRegistryProtection(key.Handle);
            uint size = 0;
            var status = Native.RegQueryValueEx(key.Handle, name, 0, out var type, null, ref size);
            if (status == 2) // ERROR_FILE_NOT_FOUND: only optional registration values may be absent.
            {
                RequireRegistryProtection(key.Handle);
                return null;
            }
            if (status != 0 || type != 1 || size is < 4 or > 482 || (size & 1) != 0) throw CortexResidentServerPolicy.Refuse();
            var bytes = new byte[checked((int)size)];
            status = Native.RegQueryValueEx(key.Handle, name, 0, out type, bytes, ref size);
            if (status != 0 || type != 1 || size != bytes.Length || bytes[^1] != 0 || bytes[^2] != 0)
                throw CortexResidentServerPolicy.Refuse();
            string value;
            try { value = new UnicodeEncoding(false, false, true).GetString(bytes, 0, bytes.Length - 2); }
            catch (DecoderFallbackException) { throw CortexResidentServerPolicy.Refuse(); }
            if (value.Contains('\0')) throw CortexResidentServerPolicy.Refuse();
            RequireRegistryProtection(key.Handle); // SAME key as both bounded value reads.
            return value;
        }
        public void Dispose() { try { key.Dispose(); } finally { machine.Dispose(); } }
    }

    [SupportedOSPlatform("windows")]
    private static void RequireRegistryProtection(SafeRegistryHandle key)
    {
        var descriptor = ReadSecurity(key, 4 /* SE_REGISTRY_KEY */);
        var entries = ReadAces(descriptor).Select(ace => new InstalledWorkerRegistryAce(ace.Sid, ace.Mask, ace.Allow)).ToArray();
        InstalledWorkerAdmission.RequireProtectedRegistry(new(descriptor.Owner?.Value ?? "",
            descriptor.DiscretionaryAcl is not null && descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent),
            descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected), entries));
    }

    [SupportedOSPlatform("windows")]
    private sealed class ProcessProof : IDisposable
    {
        private readonly SafeProcessHandle handle;
        private readonly uint pid;
        private readonly NamedPipeClientStream? pipe;
        private ProcessProof(SafeProcessHandle handle, uint pid, NamedPipeClientStream? pipe)
        { this.handle = handle; this.pid = pid; this.pipe = pipe; }
        internal static ProcessProof Open(uint pid, NamedPipeClientStream? pipe)
        {
            var handle = Native.OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION only */, false, pid);
            if (handle.IsInvalid) { handle.Dispose(); throw Failure(); }
            return new(handle, pid, pipe);
        }
        internal CortexResidentProcessFacts ReadCurrent()
        {
            if (handle.IsClosed || Native.GetProcessId(handle) != pid ||
                !Native.GetProcessTimes(handle, out var created, out var exited, out _, out _) || created <= 0 || exited != 0 ||
                !Native.OpenProcessToken(handle, 0x0008 /* TOKEN_QUERY */, out var token)) throw Failure();
            using (token)
            {
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                var session = TokenInt(token, 12); var elevated = TokenInt(token, 20) != 0;
                var statistics = ReadStatistics(token);
                var stamp = $"{statistics.TokenId.High:x8}{statistics.TokenId.Low:x8}:" +
                    $"{statistics.AuthenticationId.High:x8}{statistics.AuthenticationId.Low:x8}:" +
                    $"{statistics.ModifiedId.High:x8}{statistics.ModifiedId.Low:x8}";
                var image = new StringBuilder(4096); var length = image.Capacity;
                if (!Native.QueryFullProcessImageName(handle, 0, image, ref length) || length is < 1 or > 2048) throw Failure();
                if (pipe is not null && (!Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid) || serverPid != pid ||
                    !Native.GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var serverSession) || serverSession != session)) throw Failure();
                if (!Native.GetProcessTimes(handle, out var confirmed, out exited, out _, out _) || confirmed != created || exited != 0) throw Failure();
                return new(checked((int)pid), created, identity.User?.Value ?? "", session, elevated, image.ToString(), stamp,
                    identity.IsAuthenticated, identity.IsAnonymous, identity.Groups?.Any(group => group.Value == "S-1-5-2") ?? true);
            }
        }
        private static int TokenInt(SafeAccessTokenHandle token, int information)
        {
            if (!Native.GetTokenInt(token, information, out var value, sizeof(int), out var returned) || returned != sizeof(int)) throw Failure();
            return value;
        }
        private static Native.TokenStatistics ReadStatistics(SafeAccessTokenHandle token)
        {
            var size = Marshal.SizeOf<Native.TokenStatistics>(); var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!Native.GetTokenBytes(token, 10 /* TokenStatistics */, buffer, size, out var returned) || returned != size) throw Failure();
                return Marshal.PtrToStructure<Native.TokenStatistics>(buffer);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        public void Dispose() => handle.Dispose();
    }

    /// <summary>One executable plus held ancestors. Code bytes cannot be written/replaced through normal sharing.
    /// Ancestors permit adding unrelated siblings, but never replacement of this protected path.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class CodeLease : IDisposable
    {
        private sealed record Part(string Path, bool Directory, bool Strict, SafeFileHandle Handle, Native.FileInformation Identity);
        private readonly List<Part> parts = [];
        private readonly string path;
        private CodeLease(string path) => this.path = path;
        internal static CodeLease Open(string path, string protectedRoot)
        {
            if (!InstalledWorkerBinding.PathEquals(path, path, false) ||
                !InstalledWorkerBinding.PathEquals(protectedRoot, protectedRoot, true) ||
                !path.StartsWith(protectedRoot + "\\", StringComparison.OrdinalIgnoreCase)) throw CortexResidentServerPolicy.Refuse();
            var lease = new CodeLease(path);
            try
            {
                // Open from the volume root down. No opened ancestor grants delete sharing.
                var ancestors = new Stack<string>();
                for (var directory = Path.GetDirectoryName(path); directory is not null; directory = Path.GetDirectoryName(directory))
                    ancestors.Push(directory);
                while (ancestors.TryPop(out var directory))
                {
                    var strict = directory.Equals(protectedRoot, StringComparison.OrdinalIgnoreCase) ||
                        directory.StartsWith(protectedRoot + "\\", StringComparison.OrdinalIgnoreCase);
                    lease.Add(directory, directory: true, strict);
                }
                lease.Add(path, directory: false, strict: true);
                lease.RequireCurrent();
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }
        private void Add(string itemPath, bool directory, bool strict)
        {
            // Directory-list access joins normal I/O sharing; metadata-only access
            // permits a rename despite withholding delete sharing.
            var access = directory ? 0x00020081u /* READ_CONTROL | FILE_READ_ATTRIBUTES | FILE_LIST_DIRECTORY */ : 0x80020000u /* GENERIC_READ | READ_CONTROL */;
            var handle = Native.CreateFile(itemPath, access, directory ? 3u : 1u /* no delete; code also no write sharing */,
                0, 3, 0x00200000u | (directory ? 0x02000000u : 0u) /* OPEN_REPARSE_POINT | BACKUP_SEMANTICS */, 0);
            if (handle.IsInvalid) { handle.Dispose(); throw Failure(); }
            try
            {
                var identity = ReadIdentity(handle, directory);
                RequireFinalPath(handle, itemPath, directory);
                RequireCodeProtection(ReadSecurity(handle, 1), directory, strict);
                parts.Add(new(itemPath, directory, strict, handle, identity));
            }
            catch { handle.Dispose(); throw; }
        }
        private static Native.FileInformation ReadIdentity(SafeFileHandle handle, bool directory)
        {
            if (Native.GetFileType(handle) != 1 || !Native.GetFileInformationByHandle(handle, out var value) ||
                (value.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                ((value.Attributes & (uint)FileAttributes.Directory) != 0) != directory || !directory && value.Links != 1)
                throw CortexResidentServerPolicy.Refuse();
            return value;
        }
        private static void RequireFinalPath(SafeFileHandle handle, string expected, bool directory)
        {
            var name = new StringBuilder(4096);
            var length = Native.GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            if (length == 0 || length >= name.Capacity) throw Failure();
            var actual = name.ToString();
            if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
            // The shared product-path validator deliberately rejects a drive root as a product.
            // It is nevertheless a necessary held ancestor, never an accepted install root.
            if (directory && expected.Length == 3 && expected[1] == ':' && expected[2] == '\\')
            {
                if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)) throw CortexResidentServerPolicy.Refuse();
                return;
            }
            if (!InstalledWorkerBinding.PathEquals(expected, actual, directory)) throw CortexResidentServerPolicy.Refuse();
        }
        internal void RequireCurrent()
        {
            foreach (var part in parts)
            {
                var current = ReadIdentity(part.Handle, part.Directory);
                if (current.Volume != part.Identity.Volume || current.IndexHigh != part.Identity.IndexHigh ||
                    current.IndexLow != part.Identity.IndexLow || current.Attributes != part.Identity.Attributes ||
                    !part.Directory && (current.Links != part.Identity.Links || current.SizeHigh != part.Identity.SizeHigh ||
                        current.SizeLow != part.Identity.SizeLow || current.Write.Low != part.Identity.Write.Low ||
                        current.Write.High != part.Identity.Write.High)) throw CortexResidentServerPolicy.Refuse();
                RequireFinalPath(part.Handle, part.Path, part.Directory);
                RequireCodeProtection(ReadSecurity(part.Handle, 1), part.Directory, part.Strict);
            }
        }
        internal string ReadPublisher()
        {
            RequireCurrent();
            var publisher = ReadTrustedPublisher(parts[^1].Handle, path);
            RequireCurrent();
            return publisher;
        }
        public void Dispose()
        { for (var i = parts.Count - 1; i >= 0; i--) parts[i].Handle.Dispose(); parts.Clear(); }
    }

    [SupportedOSPlatform("windows")]
    private static void RequireCodeProtection(RawSecurityDescriptor descriptor, bool directory, bool strict)
    {
        const string trustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        bool Trusted(string sid) => sid is InstalledWorkerAdmission.SystemSid or InstalledWorkerAdmission.AdministratorsSid || !strict && sid == trustedInstaller;
        if (descriptor.Owner is null || !Trusted(descriptor.Owner.Value) || descriptor.DiscretionaryAcl is null ||
            !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent)) throw CortexResidentServerPolicy.Refuse();
        // The mask includes generic rights; ignoring those would admit equivalent write access.
        uint forbidden = 0x000d0100u | 0x10000000u | 0x40000000u; // DELETE | WRITE_DAC | WRITE_OWNER | WRITE_ATTRIBUTES
        forbidden |= 0x10u; // WRITE_EA
        if (directory) forbidden |= 0x40u; // DELETE_CHILD
        if (strict) forbidden |= 0x06u; // WRITE_DATA/ADD_FILE | APPEND_DATA/ADD_SUBDIRECTORY
        foreach (var ace in ReadAces(descriptor))
            if (!ace.InheritOnly && ace.Allow && (ace.Mask & forbidden) != 0 && !Trusted(ace.Sid)) throw CortexResidentServerPolicy.Refuse();
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<(string Sid, uint Mask, bool Allow, bool InheritOnly)> ReadAces(RawSecurityDescriptor descriptor)
    {
        if (descriptor.DiscretionaryAcl is not { Count: <= 128 } acl) throw CortexResidentServerPolicy.Refuse();
        foreach (var ace in acl)
        {
            if (ace is not CommonAce common || common.IsCallback || common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw CortexResidentServerPolicy.Refuse();
            yield return (common.SecurityIdentifier.Value, unchecked((uint)common.AccessMask), common.AceQualifier == AceQualifier.AccessAllowed,
                common.AceFlags.HasFlag(AceFlags.InheritOnly));
        }
    }

    [SupportedOSPlatform("windows")]
    private static RawSecurityDescriptor ReadSecurity(SafeHandle handle, int objectType)
    {
        var result = Native.GetSecurityInfo(handle, objectType, 5 /* OWNER | DACL */, out _, out _, out _, out _, out var descriptor);
        if (result != 0) throw new UnauthorizedAccessException("Resident Cortex identity protection is unavailable.", new Win32Exception(checked((int)result)));
        try
        {
            var length = Native.GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 65536) throw CortexResidentServerPolicy.Refuse();
            var bytes = new byte[checked((int)length)]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return new(bytes, 0);
        }
        finally { if (descriptor != 0) _ = Native.LocalFree(descriptor); }
    }

    [SupportedOSPlatform("windows")]
    private static string ReadTrustedPublisher(SafeFileHandle handle, string path)
    {
        // WINTRUST_FILE_INFO identifies the SAME retained file, not merely its path spelling.
        var name = Marshal.StringToHGlobalUni(path);
        var info = Marshal.AllocHGlobal(Marshal.SizeOf<Native.TrustFileInfo>());
        var data = new Native.TrustData { Size = checked((uint)Marshal.SizeOf<Native.TrustData>()), Ui = 2, Choice = 1,
            Info = info, StateAction = 1, Flags = 0x1000 /* CACHE_ONLY_URL_RETRIEVAL: no network or trust changes */ };
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        try
        {
            Marshal.StructureToPtr(new Native.TrustFileInfo { Size = checked((uint)Marshal.SizeOf<Native.TrustFileInfo>()),
                Name = name, File = handle.DangerousGetHandle() }, info, false);
            var status = Native.WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            // Do NOT accept untrusted-root/chaining/expired/indeterminate statuses.
            CortexResidentServerPolicy.RequireTrustStatus(status);
            var provider = Native.WTHelperProvDataFromStateData(data.State);
            var signer = provider == 0 ? 0 : Native.WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (signer == 0) throw CortexResidentServerPolicy.Refuse();
            var signerInfo = Marshal.PtrToStructure<Native.ProviderSignerPrefix>(signer);
            if (signerInfo.Size < Marshal.SizeOf<Native.ProviderSignerPrefix>() || signerInfo.Certificates is < 1 or > 128 || signerInfo.Chain == 0)
                throw CortexResidentServerPolicy.Refuse();
            var providerCertificate = Marshal.PtrToStructure<Native.ProviderCertificatePrefix>(signerInfo.Chain);
            if (providerCertificate.Size < Marshal.SizeOf<Native.ProviderCertificatePrefix>()) throw CortexResidentServerPolicy.Refuse();
            var context = providerCertificate.Certificate;
            if (context == 0) throw CortexResidentServerPolicy.Refuse();
            var certificate = Marshal.PtrToStructure<Native.CertificateContextPrefix>(context);
            if (certificate.Bytes is < 1 or > 65536 || certificate.Encoded == 0) throw CortexResidentServerPolicy.Refuse();
            var encoded = new byte[checked((int)certificate.Bytes)]; Marshal.Copy(certificate.Encoded, encoded, 0, encoded.Length);
            using var leaf = X509CertificateLoader.LoadCertificate(encoded);
            var purpose = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
            if (purpose is null || !purpose.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.3"))
                throw CortexResidentServerPolicy.Refuse();
            return leaf.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
        }
        finally
        {
            try { data.StateAction = 2; _ = Native.WinVerifyTrust(new IntPtr(-1), ref action, ref data); }
            finally { Marshal.FreeHGlobal(info); Marshal.FreeHGlobal(name); }
        }
    }

    private static IOException Failure() => new("Resident Cortex OS identity could not be verified.", new Win32Exception(Marshal.GetLastWin32Error()));

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Luid { internal uint Low; internal int High; }
        [StructLayout(LayoutKind.Sequential)] internal struct TokenStatistics
        {
            internal Luid TokenId, AuthenticationId; internal long Expiration;
            internal int TokenType, ImpersonationLevel; internal uint DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount;
            internal Luid ModifiedId;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct FileTime { internal uint Low, High; }
        [StructLayout(LayoutKind.Sequential)] internal struct FileInformation
        {
            internal uint Attributes; internal FileTime Creation, Access, Write;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct TrustFileInfo { internal uint Size; internal IntPtr Name, File, Subject; }
        [StructLayout(LayoutKind.Sequential)] internal struct TrustData
        {
            internal uint Size; internal IntPtr Policy, Client; internal uint Ui, Revocation, Choice;
            internal IntPtr Info; internal uint StateAction; internal IntPtr State, Url; internal uint Flags, Context; internal IntPtr Settings;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct ProviderSignerPrefix
        { internal uint Size; internal FileTime VerifyTime; internal uint Certificates; internal IntPtr Chain; }
        [StructLayout(LayoutKind.Sequential)] internal struct ProviderCertificatePrefix { internal uint Size; internal IntPtr Certificate; }
        [StructLayout(LayoutKind.Sequential)] internal struct CertificateContextPrefix { internal uint Encoding; internal IntPtr Encoded; internal uint Bytes; }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int RegQueryValueEx(SafeRegistryHandle key, string name, IntPtr reserved, out uint type, [Out] byte[]? data, ref uint size);
        [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetSecurityInfo(SafeHandle handle, int type, uint information, out IntPtr owner, out IntPtr group,
            out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
        [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
        [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr LocalFree(IntPtr pointer);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
        [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetProcessId(SafeProcessHandle process);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetProcessTimes(SafeProcessHandle process,
            out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int length);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetTokenInt(SafeAccessTokenHandle token, int information, out int value, int size, out int returned);
        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetTokenBytes(SafeAccessTokenHandle token, int information, IntPtr value, int size, out int returned);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetFileType(SafeFileHandle file);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder name, int size, uint flags);
        [DllImport("wintrust.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
        [DllImport("wintrust.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
        [DllImport("wintrust.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterIndex);
    }
}

/// <summary>In-memory observations only. Passing fixture facts is not Windows authentication.</summary>
internal sealed record CortexResidentProcessFacts(int ProcessId, long CreationTime, string AccountSid, int SessionId,
    bool Elevated, string Executable, string TokenIdentity, bool Authenticated = true, bool Anonymous = false, bool Network = false);

internal static class CortexResidentServerPolicy
{
    internal static void RequireInstallDirectory(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || installDirectory.Length > 240 || installDirectory.EndsWith('\\') ||
            !InstalledWorkerBinding.PathEquals(installDirectory, installDirectory, true)) throw Refuse();
    }
    internal static string HostExecutable(string installDirectory, string catalogHost)
    {
        RequireInstallDirectory(installDirectory);
        if (catalogHost.Length > 240 ||
            (!InstalledWorkerBinding.PathEquals(catalogHost, installDirectory + @"\PegasusCortex.Host.exe", false) &&
             !InstalledWorkerBinding.PathEquals(catalogHost, installDirectory + @"\bin\host\PegasusCortex.Host.exe", false)))
            throw Refuse();
        return catalogHost;
    }
    internal static void RequireProcess(InstalledUserWorkerBinding enrollment, int session, string executable, CortexResidentProcessFacts facts)
    {
        enrollment.Validate();
        if (session <= 0 || facts.ProcessId <= 0 || facts.CreationTime <= 0 || facts.SessionId != session ||
            facts.AccountSid != enrollment.OwnerSid || facts.Elevated || !facts.Authenticated || facts.Anonymous || facts.Network ||
            string.IsNullOrEmpty(facts.TokenIdentity) || !InstalledWorkerBinding.PathEquals(facts.Executable, executable, false)) throw Refuse();
    }
    internal static void RequireObservedGeneration(InstalledWorkerProcessObservation observed, CortexResidentProcessFacts retained)
    {
        if (observed.ProcessId != retained.ProcessId || observed.CreationTimeFileTime != retained.CreationTime ||
            observed.AccountSid != retained.AccountSid || observed.SessionId != retained.SessionId ||
            !InstalledWorkerBinding.PathEquals(observed.Executable, retained.Executable, false)) throw Refuse();
    }
    internal static void RequireUnchanged(CortexResidentProcessFacts expected, CortexResidentProcessFacts current)
    { if (expected != current) throw Refuse(); }
    internal static void RequirePublisher(string expected, string actual)
    {
        if (expected.Length != 64 || actual.Length != 64 || expected.Any(c => !char.IsAsciiHexDigit(c)) ||
            actual.Any(c => !char.IsAsciiHexDigit(c)) ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual))) throw Refuse();
    }
    internal static void RequireTrustStatus(int status)
    {
        if (status != 0) throw new UnauthorizedAccessException("Resident Cortex publisher trust is not successful. No credential may be sent.",
            new Win32Exception(status));
    }
    internal static UnauthorizedAccessException Refuse() => new("Resident Cortex identity is unavailable or changed. No credential may be sent.");
}

internal interface ICortexResidentServerLease : IAsyncDisposable
{
    Stream Stream { get; }
    string ApprovedHostExecutable { get; }
    void RequireCurrent();
}

/// <summary>Keep alive for the entire resident session. Call RequireCurrent immediately before a credential
/// frame and after the handshake. Dispose closes the stream before releasing native identity handles.</summary>
internal sealed class CortexResidentServerLease : ICortexResidentServerLease
{
    private readonly object gate = new();
    private readonly Stream stream;
    private readonly Action requireCurrent;
    private readonly IReadOnlyList<IDisposable> owners;
    private bool disposed;
    private Task? disposal;
    internal CortexResidentServerLease(Stream stream, string approvedHostExecutable, Action requireCurrent, IReadOnlyList<IDisposable> owners)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        this.requireCurrent = requireCurrent ?? throw new ArgumentNullException(nameof(requireCurrent));
        this.owners = owners ?? throw new ArgumentNullException(nameof(owners));
        ApprovedHostExecutable = approvedHostExecutable;
    }
    public string ApprovedHostExecutable { get; }
    public Stream Stream { get { lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); return stream; } } }
    public void RequireCurrent()
    { lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); requireCurrent(); } }
    public ValueTask DisposeAsync()
    { lock (gate) { disposed = true; return new(disposal ??= DisposeCoreAsync()); } }
    private async Task DisposeCoreAsync()
    {
        List<Exception>? failures = null;
        try { await stream.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { (failures ??= []).Add(error); }
        for (var i = owners.Count - 1; i >= 0; i--)
            try { owners[i].Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException) { (failures ??= []).Add(error); }
        if (failures is not null) throw new AggregateException("Resident Cortex identity cleanup failed.", failures);
    }
}
