using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Cerebral.Client;
using Cerebral.Core;

namespace Cerebral.Worker;

/// <summary>Only a dedicated project workspace can use shared Windows permissions.</summary>
[SupportedOSPlatform("windows")]
internal static class InstallerProjectAccess
{
    private const string AuthenticatedUsers = "S-1-5-11";
    private const string LocalUsers = "S-1-5-32-545";
    private const InheritanceFlags Children = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
    private const FileSystemRights Workspace = FileSystemRights.ReadAndExecute |
        FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories;

    // The caller has already admitted this exact project path against the
    // installed Worker, Cortex, Windows and profile directory boundaries.
    internal static bool EnsureWorkspace(string projects, string ownerSid, IReadOnlyList<string> privateRoots)
    {
        ScopedFilePolicy.RejectLinks(projects);
        var folder = new DirectoryInfo(projects);
        var createShared = !folder.Exists && projects.Equals(InstallationPaths.SetupDefaults.ProjectsDirectory,
            StringComparison.OrdinalIgnoreCase);
        if (createShared)
        {
            RequireSeparate(projects, privateRoots);
            Directory.CreateDirectory(folder.Parent!.FullName);
            ScopedFilePolicy.RejectLinks(projects);
            folder.Create(NewWorkspaceSecurity());
        }
        else if (!folder.Exists) folder.Create();

        // Never rewrite an existing shared ACL or recursively grant access.
        ScopedFilePolicy.RejectLinks(projects);
        var acl = folder.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (!IsShared(acl, ownerSid))
        {
            if (createShared) throw new UnauthorizedAccessException("The new workspace did not receive its shared permissions.");
            return false; // Keep the existing private directory admission and owner grant.
        }
        RequireSeparate(InstalledCortexDiscovery.ValidateLocalDirectory(projects), privateRoots);
        return true;
    }

    internal static DirectorySecurity NewWorkspaceSecurity()
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { InstalledWorkerAdmission.SystemSid, InstalledWorkerAdmission.AdministratorsSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.FullControl,
                Children, PropagationFlags.None, AccessControlType.Allow));
        foreach (var sid in new[] { AuthenticatedUsers, InstalledWorkerBinding.LocalServiceSid })
        {
            // Users can create projects and edit their contents without deleting
            // the workspace root or changing its permissions.
            var principal = new SecurityIdentifier(sid);
            acl.AddAccessRule(new FileSystemAccessRule(principal, Workspace, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.Modify,
                Children, PropagationFlags.InheritOnly, AccessControlType.Allow));
        }
        return acl;
    }

    internal static bool IsShared(DirectorySecurity acl, string ownerSid)
    {
        var descriptor = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.DiscretionaryAcl is null || descriptor.Owner is null ||
            (descriptor.Owner.Value != ownerSid && descriptor.Owner.Value is not
                (InstalledWorkerAdmission.SystemSid or InstalledWorkerAdmission.AdministratorsSid)))
            throw new UnauthorizedAccessException("The project workspace needs a trusted owner and access list.");
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (rules.Count > 128) throw new UnauthorizedAccessException("The project access list is oversized.");
        var rootWriters = new HashSet<string>(StringComparer.Ordinal);
        var childWriters = new HashSet<string>(StringComparer.Ordinal);
        bool denied = false;
        foreach (FileSystemAccessRule rule in rules)
        {
            var sid = rule.IdentityReference.Value;
            if (rule.AccessControlType == AccessControlType.Deny)
            {
                denied |= (rule.FileSystemRights & FileSystemRights.Modify) != 0;
                continue;
            }
            if (sid is InstalledWorkerAdmission.SystemSid or InstalledWorkerAdmission.AdministratorsSid || sid == ownerSid)
                continue;
            var inheritOnly = (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0;
            if (sid == "S-1-3-0" && inheritOnly) continue;
            // Windows can represent inherited Modify with generic read, write
            // and execute bits. Never admit generic all, ACL changes or takeover.
            const uint genericWrite = 0x40000000, genericAll = 0x10000000;
            const uint writes = (uint)(FileSystemRights.Write | FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership) | genericWrite | genericAll;
            var rights = unchecked((uint)rule.FileSystemRights);
            if ((rights & writes) == 0) continue;
            const uint permitted = (uint)(FileSystemRights.Modify | FileSystemRights.Synchronize) | 0xe0000000u;
            if (sid is not (AuthenticatedUsers or LocalUsers or InstalledWorkerBinding.LocalServiceSid) ||
                (rights & ~permitted) != 0)
                throw new UnauthorizedAccessException("Unexpected write or administrative rights on the project workspace.");
            if (!inheritOnly && (rule.FileSystemRights & Workspace) == Workspace)
                rootWriters.Add(sid);
            const uint genericModify = 0xe0000000u | (uint)FileSystemRights.Delete;
            if (rule.InheritanceFlags == Children && !rule.PropagationFlags.HasFlag(PropagationFlags.NoPropagateInherit) &&
                ((rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify ||
                 (rights & genericModify) == genericModify))
                childWriters.Add(sid);
        }
        bool Covers(string sid) => rootWriters.Contains(sid) && childWriters.Contains(sid);
        // A Users-only grant does not cover a service running as LocalService.
        var shared = Covers(AuthenticatedUsers) || Covers(LocalUsers) && Covers(InstalledWorkerBinding.LocalServiceSid);
        if (shared && denied) throw new UnauthorizedAccessException("Review conflicting permissions on the shared project workspace.");
        return shared;
    }

    internal static void RequireSeparate(string projects, IEnumerable<string> privateRoots)
    {
        foreach (var root in privateRoots)
        {
            var path = InstalledCortexDiscovery.ValidateLocalDirectory(root);
            if (ManagementCommands.DirectoryInside(projects, path) || ManagementCommands.DirectoryInside(path, projects))
                throw new ArgumentException("Shared projects must be separate from private Cerebral folders.");
        }
    }
}
