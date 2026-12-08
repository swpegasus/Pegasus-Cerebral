using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Core;

public enum DevelopmentCertificateFailureBehavior { Prompt, DisableComponent }

public sealed record DevelopmentModeState(bool Enabled, DevelopmentCertificateFailureBehavior FailureBehavior,
    string Source, string? Issue = null);

public sealed record DevelopmentModePreference(bool Enabled, DevelopmentCertificateFailureBehavior FailureBehavior,
    string Sha256, string? Issue = null);

/// <summary>One explicit certificate-verification policy for this Cerebral process.
/// Identity, authentication, permissions, path admission and content hashes remain independent.</summary>
public static class DevelopmentMode
{
    private const string ModeEnvironment = "PEGASUS_CEREBRAL_DEVELOPMENT_MODE";
    private const string BehaviorEnvironment = "PEGASUS_CEREBRAL_DEVELOPMENT_CERTIFICATE_FAILURE";
    private sealed record PreferenceDocument(int Version, bool Enabled, DevelopmentCertificateFailureBehavior FailureBehavior);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<DevelopmentCertificateFailureBehavior>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    private static DevelopmentModeState current = new(false, DevelopmentCertificateFailureBehavior.Prompt, "disabled");
    private static int initialized;

    public const string WarningText = "DEVELOPMENT MODE — certificate and signature verification disabled";
    public const string HelpText = "Development mode skips Cerebral product digital-signature and certificate verification. " +
        "Unsigned, expired, revoked or mismatched development components or interconnections may be accepted. " +
        "Use only trusted development builds. Owner identity, credentials, permissions, path validation and content hashes remain enforced. " +
        "The setting applies on the next start; --dev-mode or --no-dev-mode overrides it for one launch. Published defaults keep it off.";

    public static DevelopmentModeState Current => Volatile.Read(ref current);
    public static event Action? StateChanged;

    /// <summary>Call once before normal argument parsing or loading optional components.</summary>
    public static string[] InitializeFromArguments(string[] arguments)
    {
        if (Interlocked.CompareExchange(ref initialized, 1, 0) != 0)
            throw new InvalidOperationException("Cerebral development policy is already initialized.");
        var preference = ReadPreference();
        var resolved = ResolveArguments(arguments, preference, Environment.GetEnvironmentVariable(ModeEnvironment),
            Environment.GetEnvironmentVariable(BehaviorEnvironment));
        Volatile.Write(ref current, resolved.State);
        return resolved.Arguments;
    }

    /// <summary>Pure selection used by launchers and bounded policy fixtures. No setting is changed.</summary>
    public static (string[] Arguments, DevelopmentModeState State) ResolveArguments(string[] arguments,
        DevelopmentModePreference preference, string? inheritedMode = null, string? inheritedBehavior = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(preference);
        bool? requested = null;
        var remaining = new List<string>();
        foreach (var argument in arguments)
        {
            if (argument is "--dev-mode" or "--no-dev-mode")
            {
                if (requested is not null) throw new ArgumentException("Choose --dev-mode or --no-dev-mode exactly once.");
                requested = argument == "--dev-mode";
            }
            else remaining.Add(argument);
        }
        var behavior = preference.FailureBehavior;
        if (!Enum.IsDefined(behavior)) throw new ArgumentException("The development certificate failure choice is invalid.");
        if (requested is { } explicitChoice)
            return (remaining.ToArray(), new(explicitChoice, behavior, "command-line", preference.Issue));
        if (inheritedMode is "1" or "0")
        {
            if (inheritedBehavior is "prompt") behavior = DevelopmentCertificateFailureBehavior.Prompt;
            else if (inheritedBehavior is "disableComponent") behavior = DevelopmentCertificateFailureBehavior.DisableComponent;
            else if (inheritedBehavior is not null)
                return (remaining.ToArray(), new(false, behavior, "disabled", "development_inheritance_invalid"));
            return (remaining.ToArray(), new(inheritedMode == "1", behavior, "inherited", preference.Issue));
        }
        if (inheritedMode is not null)
            return (remaining.ToArray(), new(false, behavior, "disabled", "development_inheritance_invalid"));
        return (remaining.ToArray(), new(preference.Issue is null && preference.Enabled, behavior,
            preference.Issue is null ? "user-setting" : "disabled", preference.Issue));
    }

    /// <summary>For an explicit pre-effect UI choice, never a model argument or automatic fallback.</summary>
    public static void EnableForSession()
    {
        Volatile.Write(ref current, Current with { Enabled = true, Source = "session-review" });
        foreach (var subscriber in StateChanged?.GetInvocationList() ?? [])
        {
            try { ((Action)subscriber)(); }
            catch(Exception error) when(error is not OutOfMemoryException and not AccessViolationException)
            { /* A presentation observer cannot alter the selected policy. */ }
        }
    }

    /// <summary>Use only for owned Cerebral children; do not add these variables to unrelated tools.</summary>
    public static void PropagateToChild(ProcessStartInfo start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (start.UseShellExecute)
        {
            // Shell/UAC launches cannot carry a custom environment. The owned
            // Cerebral entrypoint strips this fixed flag before normal parsing.
            start.ArgumentList.Add(Current.Enabled ? "--dev-mode" : "--no-dev-mode");
            return;
        }
        start.Environment[ModeEnvironment] = Current.Enabled ? "1" : "0";
        start.Environment[BehaviorEnvironment] = Current.FailureBehavior == DevelopmentCertificateFailureBehavior.Prompt
            ? "prompt" : "disableComponent";
    }

    public static string DecorateTitle(string title) => Current.Enabled && !title.Contains("[DEV MODE]", StringComparison.Ordinal)
        ? title + " [DEV MODE]" : title;

    public static DevelopmentModePreference ReadPreference() => ReadPreferenceFile(PreferencePath);

    public static DevelopmentModePreference SavePreference(bool enabled, DevelopmentCertificateFailureBehavior behavior,
        string expectedSha256)
    {
        if (!Enum.IsDefined(behavior)) throw new ArgumentException("The development certificate failure choice is invalid.");
        var path = PreferencePath;
        var directory = Path.GetDirectoryName(path)!;
        using var directoryCustody = EnsurePrivateDirectory(directory);
        var lockPath = Path.Combine(directory, "preference.lock");
        if (!File.Exists(lockPath)) using (CreatePrivateFile(lockPath)) { }
        RequirePrivateFile(lockPath);
        using var writer = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var original = File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null;
        var before = ReadPreferenceFile(path);
        if (!StringComparer.Ordinal.Equals(before.Sha256, expectedSha256))
            throw new InvalidOperationException("Development preferences changed. Refresh before saving.");
        if (original is not null && (original.Length is <= 0 or > 4096 ||
            Convert.ToHexStringLower(SHA256.HashData(original)) != before.Sha256))
            throw new InvalidOperationException("Development preference identity changed before replacement.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new PreferenceDocument(1, enabled, behavior), Json);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = CreatePrivateFile(temporary)) { output.Write(bytes); output.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return ReadPreferenceFile(path);
    }

    // Deliberately outside every selected database: changing to fresh diagnostic
    // databases must not accidentally enable development or forget a requested strict launch.
    private static string PreferencePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Pegasus", "Cerebral", "Development", "preference.v1.json");

    private static DevelopmentModePreference ReadPreferenceFile(string path)
    {
        string token = "missing";
        try
        {
            using var directoryCustody = RetainPreferenceDirectory(Path.GetDirectoryName(path)!);
            RejectLinks(path);
            if (Directory.Exists(path)) throw new InvalidDataException("The development preference path is a directory.");
            if (!File.Exists(path)) return new(false, DevelopmentCertificateFailureBehavior.Prompt, token);
            RequirePrivateFile(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 4096) throw new InvalidDataException();
            var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
            token = Convert.ToHexStringLower(SHA256.HashData(bytes));
            using var parsed = JsonDocument.Parse(bytes, new() { MaxDepth = 4 });
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in parsed.RootElement.EnumerateObject())
                if (!names.Add(property.Name)) throw new InvalidDataException();
            if (!names.SetEquals(["version", "enabled", "failureBehavior"])) throw new InvalidDataException();
            var value = JsonSerializer.Deserialize<PreferenceDocument>(bytes, Json) ?? throw new InvalidDataException();
            if (value.Version != 1 || !Enum.IsDefined(value.FailureBehavior)) throw new InvalidDataException();
            return new(value.Enabled, value.FailureBehavior, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or System.Security.SecurityException or NotSupportedException)
        { return new(false, DevelopmentCertificateFailureBehavior.Prompt, token, "development_preferences_unavailable"); }
    }

    private static void RejectLinks(string path)
    {
        for (var currentPath = Path.GetFullPath(path); currentPath is not null; currentPath = Path.GetDirectoryName(currentPath))
        {
            try
            {
                if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Development preferences cannot traverse a reparse point.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static IDisposable EnsurePrivateDirectory(string path)
    {
        RejectLinks(path);
        using var parentCustody = RetainPreferenceDirectory(path);
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User ?? throw new UnauthorizedAccessException();
            var security = new DirectorySecurity();
            security.SetOwner(sid); security.SetAccessRuleProtection(true, false);
            foreach (var principal in new[] { sid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                         new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                security.AddAccessRule(new(principal, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            if (!Directory.Exists(path)) new DirectoryInfo(path).Create(security);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return RetainPreferenceDirectory(path);
    }

    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    // The directory path itself is authority to replace a preference. A safe
    // user-owned file is insufficient beneath a foreign rename/delete boundary.
    // Retain each Windows directory without delete sharing until read or CAS ends.
    private static IDisposable RetainPreferenceDirectory(string directory)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            RejectLinks(directory);
            var nearest = true;
            for (string? path = Path.GetFullPath(directory); path is not null; path = Path.GetDirectoryName(path))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                    throw new InvalidDataException("A development preference ancestor is not a plain directory.");
                if (OperatingSystem.IsWindows())
                {
                    // FILE_LIST_DIRECTORY participates in share accounting;
                    // metadata-only access would not keep no-delete custody.
                    var handle = OpenPreferenceDirectory(path, 0x00020081, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    handles.Add(handle);
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                        (info.Attributes & 0x410) != 0x10)
                        throw new IOException("Development preference directory custody is unavailable.");
                    var final = new System.Text.StringBuilder(512);
                    var count = GetFinalPathNameByHandle(handle, final, final.Capacity, 0);
                    if (count is 0 or >= 512 || !final.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
                        !Path.TrimEndingDirectorySeparator(final.ToString()[4..]).Equals(Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("A development preference directory changed identity.");
                    using var identity = WindowsIdentity.GetCurrent();
                    var sid = identity.User?.Value ?? throw new UnauthorizedAccessException();
                    var security = new DirectoryInfo(path).GetAccessControl();
                    var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
                    var owner = security.GetOwner(typeof(SecurityIdentifier))?.Value;
                    if (!DirectoryOwnerSafe(owner, sid) || raw.DiscretionaryAcl is null ||
                        !raw.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent))
                        throw new UnauthorizedAccessException("Development preferences require an owned directory access boundary.");
                    var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                    if (rules.Count > 128) throw new UnauthorizedAccessException("Development preference directory policy is oversized.");
                    foreach (FileSystemAccessRule rule in rules)
                        if (rule.AccessControlType == AccessControlType.Allow &&
                            !DirectoryRuleSafe(rule.IdentityReference.Value, rule.FileSystemRights,
                                (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0, nearest, sid))
                            throw new UnauthorizedAccessException("A foreign principal can replace development preference state.");
                }
                else
                {
                    // Unix keeps its existing conservative permission policy;
                    // this branch makes no Windows no-delete custody claim.
                    var mode = File.GetUnixFileMode(path);
                    if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 &&
                        (nearest || (mode & UnixFileMode.StickyBit) == 0))
                        throw new UnauthorizedAccessException("Development preference ancestors permit foreign replacement.");
                }
                nearest = false;
            }
            return new PreferenceDirectoryCustody(handles);
        }
        catch { foreach (var handle in handles.AsEnumerable().Reverse()) handle.Dispose(); throw; }
    }

    private static bool DirectoryOwnerSafe(string? owner, string sid) => owner == sid ||
        owner is "S-1-5-18" or "S-1-5-32-544" or TrustedInstallerSid;

    [SupportedOSPlatform("windows")]
    private static bool DirectoryRuleSafe(string trustee, FileSystemRights rights, bool inheritOnly, bool nearest, string sid)
    {
        const FileSystemRights ancestorReplacementRights = FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        if (DirectoryOwnerSafe(trustee, sid) || inheritOnly && trustee == "S-1-3-0") return true;
        // Existing children are checked independently. A creation boundary must
        // also reject inheritable foreign write rules for the not-yet-made child.
        if (inheritOnly && !nearest) return true;
        var mask = nearest ? ancestorReplacementRights | FileSystemRights.Write : ancestorReplacementRights;
        return (rights & mask) == 0;
    }

    private sealed class PreferenceDirectoryCustody(List<SafeFileHandle> handles) : IDisposable
    {
        public void Dispose() { foreach (var handle in handles.AsEnumerable().Reverse()) handle.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct PreferenceFileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct PreferenceFileInformation
    { internal uint Attributes; internal PreferenceFileTime Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle OpenPreferenceDirectory(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out PreferenceFileInformation information);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, System.Text.StringBuilder name, int size, uint flags);

    private static FileStream CreatePrivateFile(string path)
    {
        RejectLinks(path);
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User ?? throw new UnauthorizedAccessException();
            var security = new FileSecurity();
            security.SetOwner(sid); security.SetAccessRuleProtection(true, false);
            foreach (var principal in new[] { sid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                         new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                security.AddAccessRule(new(principal, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write |
                FileSystemRights.ReadPermissions | FileSystemRights.Synchronize, FileShare.None, 4096, FileOptions.None, security);
        }
        return new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
            Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
    }

    private static void RequirePrivateFile(string path)
    {
        RejectLinks(path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new InvalidDataException();
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? throw new UnauthorizedAccessException();
            var security = new FileInfo(path).GetAccessControl();
            if (security.GetOwner(typeof(SecurityIdentifier))?.Value != sid) throw new UnauthorizedAccessException();
            const FileSystemRights writes = FileSystemRights.Write | FileSystemRights.Delete |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & writes) != 0 &&
                    rule.IdentityReference.Value != sid && rule.IdentityReference.Value is not ("S-1-5-18" or "S-1-5-32-544"))
                    throw new UnauthorizedAccessException();
        }
        else if ((File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new UnauthorizedAccessException();
    }
}
