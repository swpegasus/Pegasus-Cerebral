using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Cerebral.Client;
using Cerebral.Core;

namespace Cerebral.Worker;

public sealed record DatabaseLocationStatus(int Version, string OwnerId, string DataDirectory,
    string DatabaseDirectoryPath, string DatabasePath, string EngineDatabasePath, string SelectionSha256,
    long Revision, bool ExplicitSelection, string Admission, string StorageState, bool Offline, bool ReadOnlyAdmitted,
    bool InitializationCompleted);

/// <summary>Offline owner management only. No command is contributed to the model/tool catalog.</summary>
public static class DatabaseLocationManagement
{
    public static DatabaseLocationStatus StatusOffline(string dataDirectory) =>
        StatusOfflineForOwner(dataDirectory, RequireManagementOwner(dataDirectory));

    public static DatabaseLocationStatus SelectOffline(string dataDirectory, string databaseDirectory,
        string expectedSelectionSha256, string admission) =>
        SelectOfflineForOwner(dataDirectory, RequireManagementOwner(dataDirectory), databaseDirectory,
            expectedSelectionSha256, admission);

    internal static DatabaseLocationStatus StatusOfflineForOwner(string dataDirectory, string ownerId)
    {
        var data = DatabaseLocations.CanonicalDirectory(dataDirectory);
        using var dataLease = AcquireDataLease(data);
        var current = DatabaseLocations.Resolve(data, ownerId);
        using var rootLease = DatabaseLocations.AcquireRootLease(current);
        var state = DatabaseLocationAdmission.VerifyForStartup(current);
        return Status(current, state);
    }

    // This identity-taking seam is for trusted composition/private scratch fixtures,
    // never an ownerId parsed from a command, pipe request or model argument.
    internal static DatabaseLocationStatus SelectOfflineForOwner(string dataDirectory, string ownerId,
        string databaseDirectory, string expectedSelectionSha256, string admission)
    {
        var data = DatabaseLocations.CanonicalDirectory(dataDirectory);
        if (expectedSelectionSha256 != DatabaseLocations.MissingSelection &&
            (expectedSelectionSha256 is null || expectedSelectionSha256.Length != 64 ||
             !expectedSelectionSha256.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Reload the database-location status and supply its exact selection token.");
        using var dataLease = AcquireDataLease(data);
        var current = DatabaseLocations.Resolve(data, ownerId);
        RequireCurrent(current, expectedSelectionSha256);
        var bytes = DatabaseLocations.EncodeNext(current, databaseDirectory, admission);
        var candidate = new DatabaseLocationSnapshot(1, ownerId, data,
            DatabaseLocations.ValidateDatabaseDirectory(data, databaseDirectory), checked(current.Revision + 1),
            admission, true, "pending", admission == "existing");
        using var rootLease = DatabaseLocations.AcquireRootLease(candidate, createDirectory: admission == "fresh");
        var state = DatabaseLocationAdmission.VerifySelection(candidate, admission);
        // service.lock serializes every product selection writer and the Worker.
        // Recheck after potentially slow SQLite admission, before the atomic publish.
        RequireCurrent(DatabaseLocations.Resolve(data, ownerId), expectedSelectionSha256);
        return Status(PublishSelection(current, bytes), state);
    }

    internal static DatabaseLocationSnapshot CompleteInitialization(DatabaseRootLease rootLease, FileStream dataLease)
    {
        var selected = rootLease.Location;
        if (!dataLease.CanRead || !dataLease.CanWrite ||
            !DatabaseLocations.SamePath(dataLease.Name, Path.Combine(selected.DataDirectory, "service.lock")))
            throw new InvalidOperationException("Initialization confirmation requires the retained data-owner lease.");
        var current = DatabaseLocations.Resolve(selected.DataDirectory, selected.OwnerId);
        RequireCurrent(current, selected.SelectionSha256);
        if (current.InitializationCompleted) return current;
        if (DatabaseLocationAdmission.VerifyForStartup(current) != "existing")
            throw new InvalidDataException("Both initialized operational databases must be admitted before completing the selection.");
        return PublishSelection(current, DatabaseLocations.EncodeInitialized(current));
    }

    private static DatabaseLocationSnapshot PublishSelection(DatabaseLocationSnapshot current, byte[] bytes)
    {
        var path = Path.Combine(current.DataDirectory, DatabaseLocations.SelectionFileName);
        var temporary = Path.Combine(current.DataDirectory, ".database-location-" + Guid.NewGuid().ToString("N") + ".tmp");
        var staged = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                staged = true;
                stream.Write(bytes); stream.Flush(true);
            }
            ScopedFilePolicy.RejectLinks(path);
            RequireCurrent(DatabaseLocations.Resolve(current.DataDirectory, current.OwnerId), current.SelectionSha256);
            File.Move(temporary, path, overwrite: true);
            staged = false;
            return DatabaseLocations.Resolve(current.DataDirectory, current.OwnerId);
        }
        finally { if (staged) File.Delete(temporary); }
    }

    internal static string CurrentProcessOwnerId()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? throw new UnauthorizedAccessException("The current process owner identity is unavailable.");
        }
        if (OperatingSystem.IsLinux()) return "uid:" + GetEffectiveUserId().ToString(System.Globalization.CultureInfo.InvariantCulture);
        throw new PlatformNotSupportedException("The local database-owner identity is unavailable on this platform.");
    }

    internal static string DataOwnerIdForComposition(string dataDirectory)
    {
        var current = CurrentProcessOwnerId();
        if (!OperatingSystem.IsWindows() || current is not ("S-1-5-18" or "S-1-5-19" or "S-1-5-20")) return current;
        var data = DatabaseLocations.CanonicalDirectory(dataDirectory);
        try { _ = File.GetAttributes(Path.Combine(data, DatabaseLocations.SelectionFileName)); }
        catch (FileNotFoundException) { return current; }
        catch (DirectoryNotFoundException) { return current; }
        // A service token is not the human data-owner identity. For an explicitly
        // selected root use protected enrollment or the existing OS directory owner,
        // never the ownerId asserted by the selection body. Missing legacy selection
        // above keeps its existing service behavior and performs no registry lookup.
        var process = Environment.ProcessPath ?? throw new UnauthorizedAccessException("The Worker process image is unavailable.");
        var resident = InstalledWorkerBindingStore.ReadRegisteredUser();
        if (resident is not null && DatabaseLocations.SamePath(resident.DataDirectory, data) &&
            InstalledWorkerBinding.PathEquals(process, resident.WorkerExecutable, true)) return resident.OwnerSid;
        var service = InstalledWorkerBindingStore.ReadRegistered();
        if (service is not null && DatabaseLocations.SamePath(service.DataDirectory, data) &&
            InstalledWorkerBinding.PathEquals(process, service.WorkerExecutable, true)) return service.OwnerSid;
        if (new DirectoryInfo(data).GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner)
            return owner.Value;
        throw new UnauthorizedAccessException("The selected database root has no admitted local data-owner identity.");
    }

    internal static string RequireManagementOwner(string dataDirectory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Database-location management currently requires the admitted Windows owner. Existing Linux roots remain unchanged.");
        var data = DatabaseLocations.CanonicalDirectory(dataDirectory);
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User?.Value ?? throw new UnauthorizedAccessException("The Windows owner SID is unavailable.");
        if (identity.IsSystem || owner is "S-1-5-19" or "S-1-5-20")
            throw new UnauthorizedAccessException("Database selection requires the interactive data owner, not a service identity.");
        var enrollment = InstalledWorkerBindingStore.ReadRegisteredUser();
        if (enrollment is not null && DatabaseLocations.SamePath(enrollment.DataDirectory, data))
        {
            var process = Environment.ProcessPath ?? throw new UnauthorizedAccessException("The management process image is unavailable.");
            if (enrollment.OwnerSid != owner || !InstalledWorkerBinding.PathEquals(process, enrollment.WorkerExecutable, true))
                throw new UnauthorizedAccessException("The management caller does not match the protected desktop Worker enrollment.");
            return owner;
        }
        // Unregistered source/portable ownership is an OS fact, not an account-name
        // label or a caller-supplied owner field. Do not infer a registered binding.
        if (!Directory.Exists(data) || new DirectoryInfo(data).GetAccessControl()
                .GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier directoryOwner || directoryOwner.Value != owner)
            throw new UnauthorizedAccessException("The local data directory is not owned by the current Windows user.");
        return owner;
    }

    private static FileStream AcquireDataLease(string data)
    {
        if (!Directory.Exists(data)) throw new DirectoryNotFoundException("The admitted data directory does not exist.");
        var path = Path.Combine(data, "service.lock");
        ScopedFilePolicy.RejectLinks(path);
        var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { ScopedFilePolicy.RejectLinks(path); return lease; }
        catch { lease.Dispose(); throw; }
    }

    private static void RequireCurrent(DatabaseLocationSnapshot current, string expected)
    {
        if (!StringComparer.Ordinal.Equals(current.SelectionSha256, expected))
            throw new InvalidOperationException("The selected database root changed; reload its status. Nothing was switched.");
    }

    private static DatabaseLocationStatus Status(DatabaseLocationSnapshot value, string storageState) =>
        new(1, value.OwnerId, value.DataDirectory, value.DatabaseDirectoryPath, value.DatabasePath, value.EngineDatabasePath,
            value.SelectionSha256, value.Revision, value.ExplicitSelection, value.Admission, storageState, true,
            storageState == "existing", value.InitializationCompleted);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
}
