using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Orchestrator;

internal sealed record MainRecoveryOwner(int ProcessId, string ProcessStartUtcTicks,
    int SessionId, string UserSid, string Generation, string Mode, string UserDataDirectory,
    string LaunchArgvSha256);

internal sealed record MainRecoveryNotice(string Generation, int ProcessId,
    string ProcessStartUtcTicks, DateTimeOffset StartedAtUtc, string Mode,
    string LaunchArgvSha256);

internal sealed record MainRecoveryHistory(MainRecoveryNotice[] Recent, int OlderCount,
    DateTimeOffset? OlderLastAtUtc);

// One selected-user record covers the current Main and a bounded set of prior
// unclean generations. It is not a command or an effect-replay journal.
internal sealed class MainProcessRecoveryMarker
{
    private const string Schema = "cerebral.main-process-recovery/1";
    private const int MaximumBytes = 8192;
    private const int MaximumPrior = 16;
    private static readonly JsonSerializerOptions Json = new(CerebralJson.Options)
    {
        MaxDepth = 6,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string path;
    private readonly Record current;

    private MainProcessRecoveryMarker(string path, Record current)
    {
        this.path = path;
        this.current = current;
    }

    internal int PriorUncleanCount => checked(current.OlderUncleanCount + current.Prior.Length);

    internal static MainProcessRecoveryMarker Begin(string userDataDirectory, string mode)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var userRoot = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(userDataDirectory);
        if (string.IsNullOrWhiteSpace(mode) || mode.Length > 64 || mode.Any(char.IsControl))
            throw new InvalidDataException("The Main launch mode is invalid.");
        var directory = RecoveryDirectory(userRoot);
        var recoveryRoot = Path.GetDirectoryName(directory)!;
        var cerebralRoot = Path.GetDirectoryName(recoveryRoot)!;
        EnsurePrivateDirectory(Path.GetDirectoryName(cerebralRoot)!);
        EnsurePrivateDirectory(cerebralRoot);
        EnsurePrivateDirectory(recoveryRoot);
        EnsurePrivateDirectory(directory);
        var path = Path.Combine(directory, "process.json");
        var prior = Array.Empty<MainRecoveryNotice>();
        var olderCount = 0;
        DateTimeOffset? olderLastAtUtc = null;
        var previous = Read(path);
        if (previous is not null)
        {
            if (!previous.UserDataDirectory.Equals(userRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Main recovery belongs to a different selected data root.");
            prior = previous.Prior;
            olderCount = previous.OlderUncleanCount;
            olderLastAtUtc = previous.OlderUncleanLastAtUtc;
            if (previous.State == "dirty")
            {
                if (OwnerMayStillRun(previous))
                    throw new InvalidOperationException("The prior Main owner is live or its exact process generation cannot be ruled out.");
                var compacted = CompactKnownDead(new(prior, olderCount, olderLastAtUtc),
                    new(previous.Generation, previous.ProcessId, previous.ProcessStartUtcTicks,
                        previous.StartedAtUtc, previous.Mode, previous.LaunchArgvSha256));
                prior = compacted.Recent;
                olderCount = compacted.OlderCount;
                olderLastAtUtc = compacted.OlderLastAtUtc;
            }
        }
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException("Main has no account identity.");
        var launchHash = MainLaunchArguments.CaptureCurrent(mode, userRoot);
        var record = new Record(Schema, "dirty", Guid.NewGuid().ToString("N"), userRoot, mode,
            process.Id, process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
            process.SessionId, sid, launchHash, DateTimeOffset.UtcNow, prior,
            olderCount, olderLastAtUtc);
        Write(path, record, previous);
        return new(path, record);
    }

    internal void CompleteClean()
    {
        var observed = Read(path) ?? throw new InvalidDataException("Main's recovery record disappeared before clean exit.");
        if (observed != current && !SameRecord(observed, current))
            throw new InvalidDataException("Main's recovery generation changed before clean exit.");
        Write(path, current with { State = "clean" }, observed);
    }

    internal static void RequireDirtyGeneration(string descriptorPath, SemanticControlEndpoint endpoint)
    {
        var owner = ReadDirtyOwner(descriptorPath);
        if (owner.ProcessId != endpoint.ProcessId ||
            owner.ProcessStartUtcTicks != endpoint.ProcessStartUtcTicks || owner.SessionId != endpoint.SessionId)
            throw new UnauthorizedAccessException("The endpoint and durable Main owner generations do not match.");
    }

    internal static MainRecoveryOwner ReadDirtyOwner(string descriptorPath)
    {
        var desktop = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(Path.GetDirectoryName(descriptorPath)!);
        if (!Path.GetFileName(descriptorPath).Equals("control.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Force Exit requires Main's fixed owner descriptor.");
        if (!Path.GetFileName(desktop).Equals("Desktop", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Force Exit requires Main's selected Desktop directory.");
        var selectedRoot = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(Path.GetDirectoryName(desktop)!);
        var recovery = RecoveryDirectory(selectedRoot);
        RequirePrivateDirectory(recovery);
        var record = Read(Path.Combine(recovery, "process.json"))
            ?? throw new InvalidDataException("Main's durable owner record is unavailable.");
        using var identity = WindowsIdentity.GetCurrent();
        if (record.State != "dirty" || record.UserSid != identity.User?.Value ||
            !record.UserDataDirectory.Equals(selectedRoot, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The exact Main owner and dirty recovery generation do not match.");
        return new(record.ProcessId, record.ProcessStartUtcTicks, record.SessionId,
            record.UserSid, record.Generation, record.Mode, record.UserDataDirectory,
            record.LaunchArgvSha256);
    }

    private static string RecoveryDirectory(string selectedUserRoot)
    {
        var selected = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(selectedUserRoot);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(selected.ToUpperInvariant())))
            .ToLowerInvariant();
        var local = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        return Path.Combine(local, "Pegasus", "Cerebral", "MainRecovery", key);
    }

    private static bool SameRecord(Record first, Record second) =>
        first.Schema == second.Schema && first.State == second.State && first.Generation == second.Generation &&
        first.UserDataDirectory == second.UserDataDirectory && first.Mode == second.Mode &&
        first.ProcessId == second.ProcessId && first.ProcessStartUtcTicks == second.ProcessStartUtcTicks &&
        first.SessionId == second.SessionId && first.UserSid == second.UserSid &&
        first.LaunchArgvSha256 == second.LaunchArgvSha256 &&
        first.StartedAtUtc == second.StartedAtUtc && first.Prior.SequenceEqual(second.Prior) &&
        first.OlderUncleanCount == second.OlderUncleanCount &&
        first.OlderUncleanLastAtUtc == second.OlderUncleanLastAtUtc;

    internal static MainRecoveryHistory CompactKnownDead(MainRecoveryHistory history, MainRecoveryNotice knownDead)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(knownDead);
        if (history.Recent.Length > MaximumPrior || history.OlderCount < 0)
            throw new InvalidDataException("Main's recovery history is invalid.");
        if (history.Recent.Length < MaximumPrior)
            return history with { Recent = [.. history.Recent, knownDead] };
        return new([.. history.Recent[1..], knownDead], checked(history.OlderCount + 1),
            history.Recent[0].StartedAtUtc);
    }

    private static bool OwnerMayStillRun(Record old)
    {
        try
        {
            using var process = Process.GetProcessById(old.ProcessId);
            _ = process.SafeHandle;
            return process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture) ==
                old.ProcessStartUtcTicks && !process.HasExited;
        }
        catch (ArgumentException) { return false; } // Exact PID is absent.
        catch (InvalidOperationException) { return false; } // The held process already exited.
        // Access denial or an unknown process state is deliberately not treated as absence.
    }

    private static Record? Read(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        RequirePrivateFile(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > MaximumBytes)
            throw new InvalidDataException("Main's recovery record exceeds its bound.");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Main's recovery record changed during read.");
        var record = JsonSerializer.Deserialize<Record>(bytes, Json)
            ?? throw new InvalidDataException("Main's recovery record is empty.");
        if (record.Schema != Schema || record.State is not ("dirty" or "clean") ||
            !Guid.TryParseExact(record.Generation, "N", out _) || record.ProcessId <= 0 ||
            record.SessionId <= 0 || !long.TryParse(record.ProcessStartUtcTicks,
                NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks <= 0 ||
            string.IsNullOrWhiteSpace(record.UserSid) || !MainLaunchArguments.IsHash(record.LaunchArgvSha256) ||
            record.UserDataDirectory is null ||
            record.Mode is null || record.Mode.Length > 64 || record.Prior is null ||
            record.OlderUncleanCount < 0 ||
            (record.OlderUncleanCount == 0) != (record.OlderUncleanLastAtUtc is null) ||
            record.Prior.Length > MaximumPrior || record.Prior.Any(value =>
                value is null || !Guid.TryParseExact(value.Generation, "N", out _) || value.ProcessId <= 0 ||
                value.ProcessStartUtcTicks is null || value.ProcessStartUtcTicks.Length > 24 ||
                value.Mode is null || value.Mode.Length > 64 ||
                !MainLaunchArguments.IsHash(value.LaunchArgvSha256)) ||
            !ExistingWorkerDesktopOptions.NormalizeLocalDirectory(record.UserDataDirectory)
                .Equals(record.UserDataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Main's recovery record is malformed.");
        return record;
    }

    private static void Write(string path, Record record, Record? expected)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        if (bytes.Length is < 1 or > MaximumBytes)
            throw new InvalidDataException("Main's recovery record exceeds its bound.");
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = CreatePrivateFile(stage))
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            var latest = Read(path);
            if (expected is null ? latest is not null : latest is null || !SameRecord(latest, expected))
                throw new InvalidDataException("Main's recovery record changed before publication.");
            File.Move(stage, path, overwrite: expected is not null);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    private static void EnsurePrivateDirectory(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        if (!Directory.Exists(path))
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User ?? throw new UnauthorizedAccessException();
            var policy = new DirectorySecurity();
            policy.SetOwner(sid);
            policy.SetAccessRuleProtection(true, false);
            foreach (var owner in TrustedPrincipals(sid))
                policy.AddAccessRule(new(owner, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).Create(policy);
        }
        ScopedFilePolicy.RejectLinks(path);
        RequirePrivateDirectory(path);
    }

    private static void RequirePrivateDirectory(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("Main recovery requires a plain directory.");
        using var current = WindowsIdentity.GetCurrent();
        RequirePrivateSecurity(new DirectoryInfo(path).GetAccessControl(), current.User?.Value);
    }

    private static FileStream CreatePrivateFile(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new UnauthorizedAccessException();
        var policy = new FileSecurity();
        policy.SetOwner(sid);
        policy.SetAccessRuleProtection(true, false);
        foreach (var owner in TrustedPrincipals(sid))
            policy.AddAccessRule(new(owner, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write |
            FileSystemRights.ReadPermissions | FileSystemRights.Synchronize, FileShare.None,
            4096, FileOptions.WriteThrough, policy);
    }

    private static void RequirePrivateFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Main's recovery record is not a regular file.");
        using var identity = WindowsIdentity.GetCurrent();
        RequirePrivateSecurity(new FileInfo(path).GetAccessControl(), identity.User?.Value);
    }

    private static void RequirePrivateSecurity(FileSystemSecurity security, string? sid)
    {
        if (sid is null || security.GetOwner(typeof(SecurityIdentifier))?.Value != sid)
            throw new UnauthorizedAccessException("Main recovery requires the current account as owner.");
        var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!raw.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) || raw.DiscretionaryAcl is null ||
            raw.DiscretionaryAcl.Count > 64)
            throw new UnauthorizedAccessException("Main recovery has no bounded private access policy.");
        foreach (GenericAce item in raw.DiscretionaryAcl)
        {
            if (item is not CommonAce ace || ace.AceType is not (AceType.AccessAllowed or AceType.AccessDenied))
                throw new UnauthorizedAccessException("Main recovery has an unsupported access rule.");
            if (ace.SecurityIdentifier.Value == "S-1-3-0" &&
                (ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (ace.AceType == AceType.AccessAllowed && !Trusted(ace.SecurityIdentifier.Value, sid) &&
                (ace.AccessMask & unchecked((int)0x500D0156)) != 0)
                throw new UnauthorizedAccessException("A foreign account can alter Main recovery state.");
        }
    }

    private static SecurityIdentifier[] TrustedPrincipals(SecurityIdentifier sid) =>
        [sid, new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null)];

    private static bool Trusted(string trustee, string sid) => trustee == sid ||
        trustee is "S-1-5-18" or "S-1-5-32-544";

    private sealed record Record(string Schema, string State, string Generation, string UserDataDirectory,
        string Mode, int ProcessId, string ProcessStartUtcTicks, int SessionId, string UserSid,
        string LaunchArgvSha256, DateTimeOffset StartedAtUtc, MainRecoveryNotice[] Prior,
        int OlderUncleanCount, DateTimeOffset? OlderUncleanLastAtUtc);
}

// This is a closed description of the arguments which actually reached an
// ordinary Main launch. Only its digest is persisted; paths and possible
// operator input never become recovery-record content.
internal static class MainLaunchArguments
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool IsHash(string? value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static string CaptureCurrent(string mode, string selectedRoot)
    {
        var image = Environment.ProcessPath ?? throw new InvalidDataException("Main's actual image is unavailable.");
        var entry = typeof(Program).Assembly.Location;
        if (string.IsNullOrEmpty(entry) || !Path.IsPathFullyQualified(entry))
            throw new InvalidDataException("Main's managed entry is unavailable.");
        var appHost = Path.ChangeExtension(entry, ".exe");
        var argv = WindowsProcessArguments.ReadNativeArgv(Environment.ProcessId);
        if (argv.Length == 0 || !SamePath(argv[0], image))
            throw new UnauthorizedAccessException("Main's actual process command line does not name its image.");
        var index = SamePath(image, appHost) ? 1 :
            SamePath(image, SemanticControlIdentity.ResolveManagedHost()) &&
            argv.Length > 1 && SamePath(argv[1], entry) ? 2 :
            throw new UnauthorizedAccessException("Main's actual managed entry is not this payload.");
        return HashAndValidate(argv, index, mode, selectedRoot);
    }

    internal static string HashAndValidate(string[] argv, int payloadIndex, string mode, string selectedRoot)
    {
        if (argv is null || argv.Length is < 1 or > 32 || payloadIndex is < 1 or > 2 ||
            payloadIndex > argv.Length || argv.Any(value => value is null || value.Length > 4096 || value.Contains('\0')))
            throw new InvalidDataException("Main's actual launch arguments exceed their bound.");
        var selected = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(selectedRoot);
        var arguments = argv.Skip(payloadIndex).ToList();
        var development = arguments.Where(value => value is "--dev-mode" or "--no-dev-mode").ToArray();
        if (development.Length > 1)
            throw new InvalidDataException("Main's development-mode launch choice is duplicated.");
        arguments.RemoveAll(value => value is "--dev-mode" or "--no-dev-mode");
        if (mode == "source-local") RequireSource(arguments, selected);
        else if (mode is "installed-user" or "local-worker" or "network-worker")
        {
            if (arguments.Count != 0 &&
                !(arguments.Count == 1 && arguments[0] is "--tray" or "--portable-package"))
                throw new InvalidDataException("The target process is not an ordinary Main launch.");
        }
        else throw new InvalidDataException("The target process has an unknown Main launch mode.");

        using var framed = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        var bytesTotal = 0;
        foreach (var value in argv)
        {
            var bytes = StrictUtf8.GetBytes(value);
            bytesTotal = checked(bytesTotal + bytes.Length);
            if (bytesTotal > 32768)
                throw new InvalidDataException("Main's actual launch arguments exceed their byte bound.");
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            framed.Write(length);
            framed.Write(bytes);
        }
        return Convert.ToHexString(SHA256.HashData(framed.GetBuffer().AsSpan(0, checked((int)framed.Length))))
            .ToLowerInvariant();
    }

    private static void RequireSource(List<string> arguments, string selectedRoot)
    {
        if (arguments.Count == 0 || arguments.Count == 1 && arguments[0] is "--tray" or "--portable-package")
            return; // A complete inherited Source binding chose the root before primary ownership.
        var foundSource = false;
        var foundModel = false;
        var foundRuntime = false;
        var foundTray = false;
        string? sourceRoot = null;
        for (var index = 0; index < arguments.Count; index++)
        {
            var value = arguments[index];
            switch (value)
            {
                case "--source-local" when !foundSource:
                    foundSource = true;
                    if (index + 1 < arguments.Count && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
                        sourceRoot = arguments[++index];
                    break;
                case "--model" when !foundModel:
                    foundModel = true;
                    RequireAbsoluteValue(arguments, ref index);
                    break;
                case "--llama-server" when !foundRuntime:
                    foundRuntime = true;
                    RequireAbsoluteValue(arguments, ref index);
                    break;
                case "--tray" when !foundTray:
                    foundTray = true;
                    break;
                default:
                    throw new InvalidDataException("The target process is not an ordinary Source Main launch.");
            }
        }
        if (!foundSource)
            throw new InvalidDataException("Source Main lacks its explicit or inherited launch binding.");
        var actualRoot = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(
            sourceRoot ?? DesktopInstancePaths.DefaultSourceDataDirectory);
        if (!actualRoot.Equals(selectedRoot, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Source Main's launch root differs from its selected owner root.");
    }

    private static void RequireAbsoluteValue(List<string> arguments, ref int index)
    {
        if (++index >= arguments.Count || arguments[index].StartsWith("--", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(arguments[index]))
            throw new InvalidDataException("Source Main's optional launch path is invalid.");
    }

    private static bool SamePath(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second) ||
            !Path.IsPathFullyQualified(first) || !Path.IsPathFullyQualified(second)) return false;
        return Path.GetFullPath(first).Equals(Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
    }
}
