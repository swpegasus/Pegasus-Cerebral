using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Core;

/// <summary>Read-only security admission on the caller's SAME open machine key.
/// Product path keys may inherit a safe administrator policy; enrollment keys
/// retain their separate protected-DACL requirement. No policy is rewritten.</summary>
public static class MachineRegistryProtection
{
    [SupportedOSPlatform("windows")]
    public static void RequireMachinePathKey(SafeRegistryHandle handle) =>
        RequireMachinePathProtection(ReadProtection(handle, pathKey: true));

    [SupportedOSPlatform("windows")]
    public static void RequireProtectedEnrollmentKey(SafeRegistryHandle handle) =>
        InstalledWorkerAdmission.RequireProtectedRegistry(ReadProtection(handle, pathKey: false));

    /// <summary>Pure policy for already-observed facts, not proof of an OS key.</summary>
    public static void RequireMachinePathProtection(InstalledWorkerRegistryProtection protection)
    {
        ArgumentNullException.ThrowIfNull(protection);
        const uint readMask = 0x00020019 | 0x80000000 | 0x20000000;
        if (!protection.DaclPresent || protection.OwnerSid is not (InstalledWorkerAdmission.SystemSid or InstalledWorkerAdmission.AdministratorsSid) ||
            protection.Entries is null || protection.Entries.Count > 128 ||
            protection.Entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Sid) ||
                entry.Allow && (entry.AccessMask & ~readMask) != 0 &&
                entry.Sid is not (InstalledWorkerAdmission.SystemSid or InstalledWorkerAdmission.AdministratorsSid)))
            throw new UnauthorizedAccessException("Cerebral path registration is writable outside the machine administrator boundary.");
    }

    [SupportedOSPlatform("windows")]
    private static InstalledWorkerRegistryProtection ReadProtection(SafeRegistryHandle handle, bool pathKey)
    {
        var result = GetSecurityInfo(handle, 4 /* SE_REGISTRY_KEY */, 5 /* OWNER | DACL */,
            out _, out _, out _, out _, out var descriptor);
        if (result != 0) throw new UnauthorizedAccessException("Cerebral machine key protection could not be verified.", new Win32Exception(checked((int)result)));
        try
        {
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 65536) throw new InvalidDataException("Cerebral machine key security descriptor is invalid or oversized.");
            var bytes = new byte[checked((int)length)]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var security = new RawSecurityDescriptor(bytes, 0);
            var entries = new List<InstalledWorkerRegistryAce>();
            if (security.DiscretionaryAcl is { } acl)
            {
                if (acl.Count > 128) throw new UnauthorizedAccessException("Cerebral machine key has an unsupported access policy.");
                foreach (var ace in acl)
                {
                    if (ace is not CommonAce common || common.IsCallback || common.AceQualifier is not
                        (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                        throw new UnauthorizedAccessException("Cerebral machine key has an unsupported access policy.");
                    // Only this path-key template grants no access to the key
                    // itself. Strict LocalTransport admission ignores no ACEs.
                    if (pathKey && common.SecurityIdentifier.Value == "S-1-3-0" && common.AceFlags.HasFlag(AceFlags.InheritOnly)) continue;
                    entries.Add(new(common.SecurityIdentifier.Value, unchecked((uint)common.AccessMask), common.AceQualifier == AceQualifier.AccessAllowed));
                }
            }
            return new(security.Owner?.Value ?? "",
                security.DiscretionaryAcl is not null && security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent),
                security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected), entries);
        }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityInfo(SafeRegistryHandle handle, int objectType, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr pointer);
}
