using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Cerebral.Core;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Tools;

// Secret custody is independent of legacy service credentials and semantic/MCP client keys.
// A lost enrollment/helper response retains this exact scope and secret; no implicit rotation.
internal sealed record CortexResidentCredential(InstalledUserWorkerBinding Binding, string ScopeId, string Credential,
    [property: System.Text.Json.Serialization.JsonRequired] bool EnrollmentAttempted = false,
    [property: System.Text.Json.Serialization.JsonRequired] long ControlRevision = -1,
    [property: System.Text.Json.Serialization.JsonRequired] string? ControlAction = null,
    [property: System.Text.Json.Serialization.JsonRequired] bool ControlPending = false)
{
    [System.Text.Json.Serialization.JsonRequired] public int Version { get; init; } = 2;
    [System.Text.Json.Serialization.JsonRequired] public long EnrollmentRevision { get; init; }
    [System.Text.Json.Serialization.JsonRequired] public CortexResidentApplicationProtocol.ApprovalReference? Approval { get; init; }
    public override string ToString() => "ResidentCredential { redacted }";
}

internal interface ICortexResidentCredentialStore
{
    CortexResidentCredential? Read();
    void Write(CortexResidentCredential value, CortexResidentCredential? expected);
}

internal sealed class CortexResidentCredentialStore(InstalledUserWorkerBinding binding) : ICortexResidentCredentialStore
{
    private static readonly byte[] Entropy = "Pegasus Cerebral resident application authorization v2"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 8
    };
    private const int MaximumBytes = 16384;
    private string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Pegasus", "Cerebral", "ResidentApplicationV2", binding.BindingId);
    private string FilePath => Path.Combine(Root, "credential.v2.dat");

    public CortexResidentCredential? Read()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Resident credential custody requires Windows.");
        using var custody = OpenCustody(create: false);
        if (custody is null) return null;
        var path = FilePath;
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        RequirePrivate(file.SafeFileHandle, directory: false);
        RequirePath(file.SafeFileHandle, path);
        if (file.Length is < 1 or > MaximumBytes) throw Refuse();
        var protectedBytes = new byte[(int)file.Length]; file.ReadExactly(protectedBytes);
        byte[]? clear = null;
        try
        {
            clear = WindowsDataProtection.Unprotect(protectedBytes, Entropy);
            if (clear.Length is < 1 or > MaximumBytes) throw Refuse();
            return Decode(clear, binding);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
            if (clear is not null) CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal static CortexResidentCredential Decode(byte[] clear, InstalledUserWorkerBinding expected)
    {
        try
        {
            using var document = JsonDocument.Parse(clear, new() { MaxDepth = 8 });
            DuplicateCheck(document.RootElement);
            var value = document.RootElement.Deserialize<CortexResidentCredential>(Json) ?? throw Refuse();
            Validate(value, expected);
            return value;
        }
        catch (JsonException) { throw Refuse(); }
    }

    internal static void Validate(CortexResidentCredential value, InstalledUserWorkerBinding expected)
    {
        expected.Validate();
        if (value is null || value.Version != 2 || value.Binding is null || value.ControlRevision < -1 ||
            value.ControlAction is not (null or "approve" or "revoke-full" or "revoke-all") ||
            (value.ControlRevision == -1) != (value.ControlAction is null) ||
            value.ControlAction is not null && !value.EnrollmentAttempted || value.ControlPending && value.ControlAction is null) throw Refuse();
        value.Binding.Validate();
        if (value.EnrollmentRevision is < 0 or long.MaxValue || !value.EnrollmentAttempted && (value.EnrollmentRevision != 0 || value.Approval is not null) ||
            value.Approval is { } approval && (approval.ScopeId != value.ScopeId ||
                !CortexResidentApplicationProtocol.IsHash(approval.RequestSha256) || approval.ExpectedRevision != value.EnrollmentRevision))
            throw Refuse();
        if (value.Binding != expected || !CortexResidentApplicationProtocol.IsId(value.ScopeId) ||
            !CortexResidentApplicationProtocol.TryDecodeCredential(value.Credential, out var secret)) throw Refuse();
        CryptographicOperations.ZeroMemory(secret);
    }

    public void Write(CortexResidentCredential value, CortexResidentCredential? expected)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Resident credential custody requires Windows.");
        Validate(value, binding);
        using var custody = OpenCustody(create: true) ?? throw Refuse();
        // Serialization across independently constructed clients uses an exclusive, private lock.
        var lockPath = Path.Combine(Root, "custody.lock");
        if (!File.Exists(lockPath))
        {
            try { using var created = CreatePrivate(lockPath); }
            catch (IOException) when (File.Exists(lockPath)) { }
        }
        using var writer = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        RequirePrivate(writer.SafeFileHandle, false); RequirePath(writer.SafeFileHandle, lockPath);
        var existing = Read();
        if (existing != expected) throw Refuse();
        if (existing is not null && (existing.Binding != value.Binding || existing.ScopeId != value.ScopeId ||
            existing.Credential != value.Credential || existing.EnrollmentAttempted && !value.EnrollmentAttempted ||
            existing.EnrollmentRevision > value.EnrollmentRevision || existing.EnrollmentRevision == value.EnrollmentRevision &&
                existing.Approval is not null && existing.Approval != value.Approval ||
            existing.ControlRevision > value.ControlRevision ||
            existing.ControlRevision == value.ControlRevision && existing.ControlAction is not null && existing.ControlAction != value.ControlAction))
            throw Refuse();
        var clear = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        byte[]? protectedBytes = null;
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            protectedBytes = WindowsDataProtection.Protect(clear, Entropy);
            if (protectedBytes.Length > MaximumBytes) throw Refuse();
            using (var file = CreatePrivate(temporary))
            {
                file.Write(protectedBytes); file.Flush(true);
                RequirePrivate(file.SafeFileHandle, false); RequirePath(file.SafeFileHandle, temporary);
            }
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
            else File.Move(temporary, FilePath);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    [SupportedOSPlatform("windows")]
    private Custody? OpenCustody(bool create)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Resident credential custody requires Windows.");
        binding.Validate();
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User?.Value != binding.OwnerSid) throw Refuse();
        var path = Path.GetFullPath(Root);
        var local = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (local.Length < 4 || !path.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw Refuse();
        var leases = new List<SafeFileHandle>();
        try
        {
            // Hold every existing ancestor against rename/delete and refuse links by handle.
            // User/profile ancestors need traversal; only the v2 vault must be owner-private.
            var segments = new Stack<string>();
            for (var part = path; part is not null; part = Path.GetDirectoryName(part)) segments.Push(part);
            var privateRoot = Path.Combine(local, "Pegasus", "Cerebral", "ResidentApplicationV2");
            while (segments.Count != 0)
            {
                var part = segments.Pop();
                var own = part.Equals(privateRoot, StringComparison.OrdinalIgnoreCase) ||
                    part.StartsWith(privateRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (!Directory.Exists(part))
                {
                    if (!create) { foreach (var held in leases) held.Dispose(); return null; }
                    var security = DirectoryAcl();
                    new DirectoryInfo(part).Create(security);
                }
                // FILE_LIST_DIRECTORY is required for deny-delete sharing to block moves;
                // metadata-only handles do not establish physical directory custody.
                var handle = CreateFile(part, 0x00020081 /* READ_CONTROL | FILE_READ_ATTRIBUTES | FILE_LIST_DIRECTORY */, 3, IntPtr.Zero, 3,
                    0x02200000 /* BACKUP_SEMANTICS | OPEN_REPARSE_POINT */, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); throw Refuse(); }
                leases.Add(handle); RequirePath(handle, part);
                if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x410) != 0x10) throw Refuse();
                if (own) RequirePrivate(handle, true);
                else RequireAncestor(handle);
            }
            return new(leases);
        }
        catch { foreach (var held in leases) held.Dispose(); throw; }
    }

    [SupportedOSPlatform("windows")]
    private FileStream CreatePrivate(string path)
    {
        var security = new FileSecurity(); security.SetOwner(new SecurityIdentifier(binding.OwnerSid));
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { binding.OwnerSid, "S-1-5-18", "S-1-5-32-544" })
            security.AddAccessRule(new(new SecurityIdentifier(sid), FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write |
            FileSystemRights.ReadPermissions | FileSystemRights.Synchronize, FileShare.None, 4096, FileOptions.None, security);
    }
    [SupportedOSPlatform("windows")]
    private DirectorySecurity DirectoryAcl()
    {
        var security = new DirectorySecurity(); security.SetOwner(new SecurityIdentifier(binding.OwnerSid));
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { binding.OwnerSid, "S-1-5-18", "S-1-5-32-544" })
            security.AddAccessRule(new(new SecurityIdentifier(sid), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }
    [SupportedOSPlatform("windows")]
    private void RequirePrivate(SafeFileHandle handle, bool directory)
    {
        var acl = ReadSecurity(handle);
        if (acl.Owner?.Value != binding.OwnerSid || !acl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) ||
            !acl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) || acl.DiscretionaryAcl is not { Count: > 0 and <= 32 } dacl) throw Refuse();
        foreach (GenericAce entry in dacl)
        {
            if (entry is not CommonAce ace || ace.IsCallback || ace.AceQualifier != AceQualifier.AccessAllowed ||
                ace.SecurityIdentifier.Value != binding.OwnerSid && ace.SecurityIdentifier.Value is not ("S-1-5-18" or "S-1-5-32-544")) throw Refuse();
        }
        if (!GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory) throw Refuse();
    }
    [SupportedOSPlatform("windows")]
    private void RequireAncestor(SafeFileHandle handle)
    {
        var acl = ReadSecurity(handle);
        bool Trusted(string sid) => sid == binding.OwnerSid || sid is "S-1-5-18" or "S-1-5-32-544" or
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        if (acl.Owner is null || !Trusted(acl.Owner.Value) || !acl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) ||
            acl.DiscretionaryAcl is not { Count: > 0 and <= 128 } dacl) throw Refuse();
        // Ancestor traversal/add-child permissions are not permission to replace the held
        // descendant. Disruptive foreign delete/ACL/attribute rights remain inadmissible.
        const uint disruptive = 0x000d0150u | 0x10000000u | 0x40000000u;
        foreach (GenericAce entry in dacl)
        {
            if (entry is not CommonAce ace || ace.IsCallback || ace.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied)) throw Refuse();
            if (ace.AceQualifier == AceQualifier.AccessAllowed && !ace.AceFlags.HasFlag(AceFlags.InheritOnly) &&
                (unchecked((uint)ace.AccessMask) & disruptive) != 0 && !Trusted(ace.SecurityIdentifier.Value)) throw Refuse();
        }
    }
    [SupportedOSPlatform("windows")]
    private static RawSecurityDescriptor ReadSecurity(SafeFileHandle handle)
    {
        var status = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var pointer);
        if (status != 0) throw Refuse();
        try
        {
            var length = GetSecurityDescriptorLength(pointer);
            if (length is < 20 or > 65536) throw Refuse();
            var bytes = new byte[(int)length]; Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return new(bytes, 0);
        }
        finally { LocalFree(pointer); }
    }
    [SupportedOSPlatform("windows")]
    private static void RequirePath(SafeFileHandle handle, string expected)
    {
        var text = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, 0);
        if (length is < 1 or >= 1024 || !text.ToString().Equals(@"\\?\" + expected, StringComparison.OrdinalIgnoreCase)) throw Refuse();
    }
    private static void DuplicateCheck(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            { if (!names.Add(property.Name)) throw Refuse(); DuplicateCheck(property.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) DuplicateCheck(item);
    }
    private static UnauthorizedAccessException Refuse() => new("Resident Cortex credential custody is unavailable or changed; existing state was preserved.");
    private sealed class Custody(List<SafeFileHandle> handles) : IDisposable
    { public void Dispose() { for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose(); } }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInfoNative
    { internal uint Attributes; internal FileTime Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityInfo(SafeFileHandle handle, int kind, uint security, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
