using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Cerebral.Core;
using Microsoft.Win32;

[assembly: InternalsVisibleTo("Cerebral.Worker.Tests")]

namespace Cerebral.Client;

public sealed record InstalledUserWorkerEnrollmentPlan(InstalledUserWorkerBinding Binding,
    InstalledUserWorkerBinding? ExpectedUser, InstalledWorkerBinding? ExpectedService)
{
    public bool PreservesBindingId => ExpectedUser is not null || ExpectedService is not null;
}

/// <summary>Fixed elevated setup for the ordinary resident Worker. Preparation is not authority;
/// publication re-reads actual caller, registered paths, protection and stopped-root ownership.</summary>
[SupportedOSPlatform("windows")]
public static class InstalledUserWorkerEnrollment
{
    private const string ProductKey = @"Software\Pegasus\Cerebral";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const FileSystemRights Writes = FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    // Pure tuple preparation is shared with fixtures. WriteRegistered never trusts this
    // tuple as proof of a caller, registry path, filesystem object or live process.
    public static InstalledUserWorkerEnrollmentPlan Prepare(string ownerSid, string workerExecutable, string dataDirectory,
        InstalledUserWorkerBinding? existing = null, InstalledWorkerBinding? legacy = null)
    {
        existing?.Validate(); legacy?.Validate();
        var binding = new InstalledUserWorkerBinding(1, existing?.BindingId ?? legacy?.BindingId ?? Guid.NewGuid().ToString("N"),
            ownerSid, workerExecutable, dataDirectory);
        binding.Validate();
        var previousLayout = Path.Combine(Path.GetDirectoryName(binding.WorkerExecutable)!,
            "Applications", "Worker", "Cerebral.Worker.exe");
        if (existing is not null && existing != binding)
        {
            if (existing.OwnerSid != binding.OwnerSid ||
                !InstalledWorkerBinding.PathEquals(existing.DataDirectory, binding.DataDirectory, true) ||
                !InstalledWorkerBinding.PathEquals(existing.WorkerExecutable, previousLayout, false))
                throw new InvalidOperationException("The resident enrollment has a different owner or path. It was preserved.");
        }
        if (legacy is not null)
        {
            // Setup moves only the enrolled desktop Worker. A stopped service can
            // still name its original executable, including on subsequent repairs.
            // Require a matching desktop enrollment and the exact predecessor
            // under this installation. Never authorize a live peer at that path.
            var retainPriorService = existing is not null &&
                InstalledWorkerBinding.PathEquals(legacy.WorkerExecutable, previousLayout, false);
            InstalledUserWorkerAdmission.RequireLegacyTransition(legacy,
                retainPriorService ? binding with { WorkerExecutable = previousLayout } : binding);
        }
        return new(binding, existing, legacy);
    }

    public static InstalledUserWorkerEnrollmentPlan Inspect(string ownerSid, string workerExecutable, string dataDirectory)
    {
        RequireCaller(ownerSid, elevated: false);
        return Admit(ownerSid, workerExecutable, dataDirectory);
    }

    // The installer supplies only its validated configured mutable roots. This
    // grants the actual enrolled owner, never a SID supplied as a grant target.
    public static void GrantInstallerMutableRoots(string workerExecutable, string dataDirectory, IReadOnlyList<string> directories)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User?.Value ?? throw new UnauthorizedAccessException("The resident owner is unavailable.");
        RequireCaller(owner, elevated: true);
        var admitted = Admit(owner, workerExecutable, dataDirectory);
        if (admitted.ExpectedUser is null) throw new UnauthorizedAccessException("Enroll the resident owner before configuring its mutable roots.");
        var cortex = InstalledCortexDiscovery.ReadRegistered() ?? throw new InvalidOperationException("Cortex registration is unavailable.");
        foreach (var directory in directories)
        {
            _ = Prepare(owner, workerExecutable, directory);
            _ = InstalledCortexDiscovery.ValidateSeparateDirectory(cortex, directory);
            ScopedFilePolicy.RejectLinks(directory);
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The selected mutable root must already exist.");
            RequireDataProtection(directory, owner, requireOwnerWrite: false);
        }
        foreach (var directory in directories)
        {
            GrantOwnerDataAccess(directory, owner);
            RequireDataProtection(directory, owner, requireOwnerWrite: true);
        }
        RequireSamePlan(admitted, Admit(owner, workerExecutable, dataDirectory));
    }

    public static InstalledUserWorkerBinding WriteRegistered(InstalledUserWorkerEnrollmentPlan plan, string confirmedOwnerSid)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (confirmedOwnerSid != plan.Binding.OwnerSid)
            throw new UnauthorizedAccessException("The confirmed resident owner does not match the previewed owner.");
        RequireCaller(confirmedOwnerSid, elevated: true);
        using var enrollment = new Mutex(false, @"Local\Pegasus.Cerebral.ResidentEnrollment." + confirmedOwnerSid);
        var acquired = false;
        try
        {
            try { acquired = enrollment.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("Another resident enrollment operation is active. No enrollment was written.");
            RequireSamePlan(plan, Admit(confirmedOwnerSid, plan.Binding.WorkerExecutable, plan.Binding.DataDirectory));
            using var code = new FileStream(plan.Binding.WorkerExecutable, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var roots = AcquireDataLeases(plan.Binding.DataDirectory);
            RequireLegacyServiceStopped();
            RequireSamePlan(plan, Admit(confirmedOwnerSid, plan.Binding.WorkerExecutable, plan.Binding.DataDirectory));
            if (plan.ExpectedUser is not null)
            {
                RequireDataProtection(plan.Binding.DataDirectory, confirmedOwnerSid, requireOwnerWrite: true);
                return PublishPrepared(plan, InstalledWorkerBindingStore.ReadRegisteredUser,
                    InstalledWorkerBindingStore.ReadOptionalRegisteredService, InstalledWorkerEnrollment.WriteRegisteredUserValue);
            }
            // Only the admitted owner gains access; retain existing safe machine/service
            // entries and all data. Foreign-writable roots were refused before this point.
            GrantOwnerDataAccess(plan.Binding.DataDirectory, confirmedOwnerSid);
            RequireDataProtection(plan.Binding.DataDirectory, confirmedOwnerSid, requireOwnerWrite: true);
            RequireSamePlan(plan, Admit(confirmedOwnerSid, plan.Binding.WorkerExecutable, plan.Binding.DataDirectory));
            var published = PublishPrepared(plan, InstalledWorkerBindingStore.ReadRegisteredUser,
                InstalledWorkerBindingStore.ReadOptionalRegisteredService, InstalledWorkerEnrollment.WriteRegisteredUserValue);
            _ = Admit(confirmedOwnerSid, plan.Binding.WorkerExecutable, plan.Binding.DataDirectory);
            return published;
        }
        finally { if (acquired) enrollment.ReleaseMutex(); }
    }

    internal static InstalledUserWorkerBinding PublishPrepared(InstalledUserWorkerEnrollmentPlan plan,
        Func<InstalledUserWorkerBinding?> readUser, Func<InstalledWorkerBinding?> readService,
        Action<InstalledUserWorkerBinding> write)
    {
        if (readUser() != plan.ExpectedUser || readService() != plan.ExpectedService)
            throw new InvalidOperationException("Cerebral enrollment changed after preview. No replacement was admitted.");
        if (plan.ExpectedUser != plan.Binding) write(plan.Binding);
        var result = readUser() ?? throw new IOException("Resident enrollment publication was not confirmed. Inspect it before another attempt.");
        if (result != plan.Binding) throw new IOException("Resident enrollment changed during readback. Do not replay registration automatically.");
        return result;
    }

    private static void RequireSamePlan(InstalledUserWorkerEnrollmentPlan expected, InstalledUserWorkerEnrollmentPlan actual)
    {
        if (expected.ExpectedUser != actual.ExpectedUser || expected.ExpectedService != actual.ExpectedService ||
            expected.Binding.OwnerSid != actual.Binding.OwnerSid ||
            !InstalledWorkerBinding.PathEquals(expected.Binding.WorkerExecutable, actual.Binding.WorkerExecutable, false) ||
            !InstalledWorkerBinding.PathEquals(expected.Binding.DataDirectory, actual.Binding.DataDirectory, true))
            throw new InvalidOperationException("The reviewed resident enrollment or registered paths changed.");
    }

    private static InstalledUserWorkerEnrollmentPlan Admit(string ownerSid, string executable, string data)
    {
        var user = InstalledWorkerBindingStore.ReadRegisteredUser();
        var legacy = InstalledWorkerBindingStore.ReadOptionalRegisteredService();
        var plan = Prepare(ownerSid, executable, data, user, legacy);
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(ProductKey, false) ?? throw new InvalidOperationException("Cerebral path registration is absent. Use the full installer first.");
        InstalledWorkerBindingStore.RequireMachinePathProtection(key.Handle);
        string ReadPath(string name)
        {
            if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string value || key.GetValueKind(name) != RegistryValueKind.String)
                throw new InvalidDataException("Cerebral path registration is incomplete or malformed.");
            // Reuse the strict binding's canonical, local, separated path admission.
            return value;
        }
        var install = ReadPath("InstallDir");
        var registeredData = ReadPath("DataDir");
        var registeredExecutable = Path.Combine(install, "Cerebral.Worker.exe");
        _ = Prepare(ownerSid, registeredExecutable, registeredData);
        if (!InstalledWorkerBinding.PathEquals(executable, registeredExecutable, false) ||
            !InstalledWorkerBinding.PathEquals(data, registeredData, true))
            throw new UnauthorizedAccessException("Resident setup must match the exact registered Worker image and data directory.");
        ScopedFilePolicy.RejectLinks(executable); ScopedFilePolicy.RejectLinks(data);
        if (!File.Exists(executable) || !Directory.Exists(data))
            throw new IOException("The registered resident Worker image and data directory must already exist.");
        RequireCodeProtection(executable);
        RequireDataProtection(data, ownerSid, requireOwnerWrite: false);
        InstalledWorkerBindingStore.RequireMachinePathProtection(key.Handle);
        return plan;
    }

    private static void RequireCaller(string ownerSid, bool elevated)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Resident enrollment requires Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        if (identity.IsSystem || identity.User?.Value != ownerSid || process.SessionId <= 0 ||
            elevated && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Resident enrollment requires the same signed-in owner; publication requires that owner's elevated setup.");
        _ = InstalledWorkerEnrollment.ResolveOwner(ownerSid);
    }

    internal static IDisposable AcquireDataLeases(string data)
    {
        var leases = new List<IDisposable>();
        try
        {
            ScopedFilePolicy.RejectLinks(data);
            foreach (var name in new[] { "local-pipe-control.lock", "service.lock" })
            {
                var path = Path.Combine(data, name); ScopedFilePolicy.RejectLinks(path);
                leases.Add(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            var discovery = Path.Combine(data, "local-pipe.json"); ScopedFilePolicy.RejectLinks(discovery);
            if (File.Exists(discovery))
                throw new InvalidOperationException("A prior resident Worker discovery/launch remains. Close it normally and resolve its original outcome before enrollment.");
            return new LeaseGroup(leases);
        }
        catch { foreach (var lease in leases.AsEnumerable().Reverse()) lease.Dispose(); throw; }
    }

    private sealed class LeaseGroup(List<IDisposable> leases) : IDisposable
    {
        public void Dispose() { foreach (var lease in leases.AsEnumerable().Reverse()) lease.Dispose(); }
    }

    private static void RequireLegacyServiceStopped()
    {
        if (InstalledWorkerWindows.ReadServiceIfInstalled() is { State: not InstalledWorkerServiceState.Stopped })
            throw new InvalidOperationException("The legacy Cerebral service is running. Stop it explicitly before resident setup; setup does not control SCM.");
    }

    private static void RequireCodeProtection(string executable)
    {
        for (string? path = executable; path is not null && path.Length > Path.GetPathRoot(path)!.Length; path = Path.GetDirectoryName(path))
        {
            ScopedFilePolicy.RejectLinks(path);
            FileSystemSecurity security = File.Exists(path)
                ? new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                : new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var owner = security.GetOwner(typeof(SecurityIdentifier))?.Value;
            if (owner is not (InstalledWorkerAdmission.SystemSid or InstalledWorkerAdmission.AdministratorsSid or TrustedInstaller))
                throw new UnauthorizedAccessException("The registered Worker code is not machine-owned.");
            RequireSafeWriters(security, [InstalledWorkerAdmission.SystemSid, InstalledWorkerAdmission.AdministratorsSid, TrustedInstaller]);
        }
    }

    private static void RequireDataProtection(string data, string ownerSid, bool requireOwnerWrite)
    {
        var security = new DirectoryInfo(data).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (security.GetOwner(typeof(SecurityIdentifier))?.Value is not { } owner ||
            owner != ownerSid && owner is not (InstalledWorkerAdmission.SystemSid or InstalledWorkerAdmission.AdministratorsSid))
            throw new UnauthorizedAccessException("The resident data directory has a foreign owner.");
        RequireSafeWriters(security, [ownerSid, InstalledWorkerAdmission.SystemSid, InstalledWorkerAdmission.AdministratorsSid, InstalledWorkerBinding.LocalServiceSid]);
        if (requireOwnerWrite && !security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Value == ownerSid &&
                    (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify &&
                    (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0))
            throw new UnauthorizedAccessException("The enrolled resident owner lacks data access. Review permissions explicitly; enrollment was not changed.");
    }

    private static void RequireSafeWriters(FileSystemSecurity security, string[] allowed)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.DiscretionaryAcl is null || !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent))
            throw new UnauthorizedAccessException("The resident path has no explicit access boundary.");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (rules.Count > 128) throw new UnauthorizedAccessException("The resident path access policy is oversized.");
        foreach (FileSystemAccessRule rule in rules)
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & Writes) != 0 &&
                !allowed.Contains(rule.IdentityReference.Value, StringComparer.Ordinal) &&
                !(rule.IdentityReference.Value == "S-1-3-0" && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0))
                throw new UnauthorizedAccessException("The resident path is writable by a foreign principal. Setup will not remove permissions.");
    }

    private static void GrantOwnerDataAccess(string data, string sid)
    {
        var directory = new DirectoryInfo(data);
        var security = directory.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }
}
