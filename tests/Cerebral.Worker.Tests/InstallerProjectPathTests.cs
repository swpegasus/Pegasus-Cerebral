using System.Security.AccessControl;
using System.Security.Principal;
using Cerebral.Client;
using Cerebral.Worker;

namespace Cerebral.Worker.Tests;

public static class InstallerProjectPathTests
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("SKIP: Windows installer project paths"); return; }
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++;
        }
        var root = Path.Combine(Path.GetTempPath(), "cerebral-installer-path-validation");
        var data = Path.Combine(root, "Data");
        var install = Path.Combine(root, "Application");
        var cortex = new InstalledCortexLocation(Path.Combine(root, "Cortex"), Path.Combine(root, "CortexData"));
        string Validate(string path) => ManagementCommands.ValidateInstallerProjectDirectory(path, data, install, cortex);
        void Reject(string path)
        {
            try { Validate(path); throw new InvalidOperationException("Unsafe project path accepted: " + path); }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or UnauthorizedAccessException) { checks++; }
        }
        Check(Validate(Path.Combine(data, "Projects")) == InstalledCortexDiscovery.ValidateLocalDirectory(Path.Combine(data, "Projects")),
            "The default data/Projects path must be accepted without creating it.");
        Check(Validate(Path.Combine(root, "Separate projects")) == InstalledCortexDiscovery.ValidateLocalDirectory(Path.Combine(root, "Separate projects")),
            "A dedicated project directory outside service data must be accepted.");
        Reject(data);
        Reject(root);
        Reject(install);
        Reject(Path.Combine(install, "Worker", "Projects"));
        Reject(Path.Combine(install, "Integrator", "Projects"));
        Reject(Path.Combine(install, "Orchestrator", "Projects"));
        Reject(cortex.InstallDirectory);
        Reject(Path.Combine(cortex.DataDirectory, "Projects"));
        Reject(Path.GetPathRoot(root)!);
        Reject(@"relative\Projects");
        Reject(@"\\server\share\Projects");
        Reject(Path.Combine(root, "..", "Projects"));
        Reject(Path.Combine(root, "CON"));
        Reject(Path.Combine(root, "Projects."));
        Reject(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Reject(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AnyProduct", "Projects"));
        Reject(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        Reject(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        CheckWorkspaceAccess(root, data, Validate(Path.Combine(root, "Projects")), Check);

        // Invalid argument shapes fail before Cortex lookup, store creation, service/ACL operations or process execution.
        foreach (var args in new[]
        {
            new[] { "manage", "project-path", "--data" },
            new[] { "manage", "project-path", "--data", data, "--data", data, "--directory", install },
            new[] { "manage", "set-project-path", "--data", data, "--directory", install, "--unknown", "value" },
            new[] { "manage", "set-project-path", "--data", data, "--directory", "" },
            new[] { "manage", "project-path", "--projects", Path.Combine(data, "Projects") }
        })
            Check(await ManagementCommands.TryRunAsync(args) == 1, "Invalid installer path command arguments must return a failure.");
        Console.WriteLine($"PASS: {checks} installer project-path checks (path validation and in-memory ACLs, no installation).");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CheckWorkspaceAccess(string root, string data, string workspace, Action<bool, string> check)
    {
        var owner = new SecurityIdentifier("S-1-5-32-544");
        var users = new SecurityIdentifier("S-1-5-11");
        var service = new SecurityIdentifier("S-1-5-19");
        var acl = InstallerProjectAccess.NewWorkspaceSecurity();
        acl.SetOwner(owner);
        var snapshot = acl.GetSecurityDescriptorBinaryForm();
        check(acl.AreAccessRulesProtected && InstallerProjectAccess.IsShared(acl, owner.Value),
            "The default workspace must support shared Windows access.");
        foreach (var sid in new[] { users, service })
        {
            var grants = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Where(rule => rule.IdentityReference.Equals(sid) && rule.AccessControlType == AccessControlType.Allow).ToArray();
            var rootGrant = grants.Single(rule => rule.PropagationFlags == PropagationFlags.None);
            var childGrant = grants.Single(rule => rule.PropagationFlags == PropagationFlags.InheritOnly);
            const FileSystemRights create = FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories;
            check((rootGrant.FileSystemRights & create) == create &&
                (rootGrant.FileSystemRights & (FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                 FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership)) == 0, "Workspace root grant.");
            check(childGrant.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) &&
                childGrant.FileSystemRights == (FileSystemRights.Modify | FileSystemRights.Synchronize), "Project edit grant.");
        }
        check(snapshot.SequenceEqual(acl.GetSecurityDescriptorBinaryForm()), "Workspace inspection changed permissions.");
        var existing = new DirectorySecurity();
        existing.SetOwner(owner);
        existing.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
        check(!InstallerProjectAccess.IsShared(existing, owner.Value), "Existing private workspaces stay private.");
        existing.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        check(InstallerProjectAccess.IsShared(existing, owner.Value), "Existing shared workspace was rejected.");

        // An existing drive-root workspace can split the effective and
        // inheritable Modify grants. Windows stores the latter as generic rights.
        var legacy = new DirectorySecurity();
        legacy.SetSecurityDescriptorSddlForm("O:BAD:(A;;FA;;;BA)(A;;0x1301bf;;;AU)(A;OICIIO;0xe0010000;;;AU)(A;OICI;0x1301bf;;;LS)");
        var original = legacy.GetSecurityDescriptorBinaryForm();
        check(InstallerProjectAccess.IsShared(legacy, owner.Value), "Split inherited Modify was rejected.");
        check(original.SequenceEqual(legacy.GetSecurityDescriptorBinaryForm()), "Existing shared permissions changed.");
        legacy.SetSecurityDescriptorSddlForm("O:BAD:(A;;FA;;;BA)(A;;0x1301bf;;;AU)");
        check(!InstallerProjectAccess.IsShared(legacy, owner.Value), "Root write alone does not cover project files.");
        legacy.SetSecurityDescriptorSddlForm("O:BAD:(A;;FA;;;BA)(A;OICI;0x1301bf;;;BU)");
        check(!InstallerProjectAccess.IsShared(legacy, owner.Value), "Local users alone do not cover the service.");
        legacy.SetSecurityDescriptorSddlForm("O:BAD:(A;;FA;;;BA)(A;OICI;0x1301bf;;;BU)(A;OICI;0x1301bf;;;LS)");
        check(InstallerProjectAccess.IsShared(legacy, owner.Value), "Separate local user and Worker grants were rejected.");

        void RefuseAcl(Action<DirectorySecurity> change)
        {
            var policy = new DirectorySecurity();
            policy.SetSecurityDescriptorBinaryForm(snapshot);
            change(policy);
            var refused = false;
            try { InstallerProjectAccess.IsShared(policy, owner.Value); }
            catch (UnauthorizedAccessException) { refused = true; }
            check(refused, "Unsafe workspace ACL accepted.");
        }
        RefuseAcl(policy => policy.SetOwner(users));
        RefuseAcl(policy => policy.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ChangePermissions, AccessControlType.Allow)));
        RefuseAcl(policy => policy.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.TakeOwnership, AccessControlType.Allow)));
        RefuseAcl(policy => policy.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow)));
        RefuseAcl(policy => policy.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Write, AccessControlType.Deny)));
        RefuseAcl(policy => policy.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-1-0"), FileSystemRights.Write, AccessControlType.Allow)));
        InstallerProjectAccess.RequireSeparate(workspace, [data, Path.Combine(root, "ProjectsArchive")]);
        foreach (var collision in new[] { workspace, root, Path.Combine(workspace, "tools") })
        {
            var refused = false;
            try { InstallerProjectAccess.RequireSeparate(workspace, [collision]); }
            catch (ArgumentException) { refused = true; }
            check(refused, "Shared a private directory.");
        }
    }
}
