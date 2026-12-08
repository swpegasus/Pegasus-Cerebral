using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Cerebral.Core;

/// <summary>One operational database root; the enrolled data directory remains the installation identity.
/// Initialized records pair-creation completion, not model ownership or runtime health. Admission retains
/// the selected prompt-fallback policy; only StateStore's actual CreateNew transaction supplies fresh provenance.</summary>
public sealed record DatabaseLocationSelectionV1(int Version, string OwnerId, string DataDirectory,
    string DatabaseDirectory, long Revision, string Admission, bool Initialized);

public sealed record DatabaseLocationSnapshot(int Version, string OwnerId, string DataDirectory,
    string DatabaseDirectoryPath, long Revision, string Admission, bool ExplicitSelection, string SelectionSha256,
    bool InitializationCompleted = false)
{
    public string DatabasePath => Path.Combine(DatabaseDirectoryPath, "cerebral.db");
    public string EngineDatabasePath => Path.Combine(DatabaseDirectoryPath, "engine.db");
    public bool IsLegacyRoot => DatabaseLocations.SamePath(DataDirectory, DatabaseDirectoryPath);
}

/// <summary>Metadata/path resolution only. This neither opens SQLite nor proves an owner is stopped.</summary>
public static class DatabaseLocations
{
    public const string SelectionFileName = "database-location.v1.json";
    public const string RootLeaseFileName = ".database-root.lock";
    public const string MissingSelection = "missing";
    public const int MaximumSelectionBytes = 16 * 1024;

    public static DatabaseLocationSnapshot Resolve(string dataDirectory, string expectedOwnerId)
    {
        var data = CanonicalDirectory(dataDirectory);
        RequireOwnerId(expectedOwnerId);
        var path = Path.Combine(data, SelectionFileName);
        ScopedFilePolicy.RejectLinks(path);
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            ScopedFilePolicy.RejectLinks(path);
            if (stream.Length is < 1 or > MaximumSelectionBytes)
                throw new InvalidDataException("The database-location selection exceeds its bound.");
            bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (stream.Position != stream.Length)
                throw new IOException("The database-location selection changed while being read.");
        }
        catch (FileNotFoundException) { return Legacy(data, expectedOwnerId); }
        catch (DirectoryNotFoundException) { return Legacy(data, expectedOwnerId); }
        using var document = JsonDocument.Parse(bytes);
        var value = document.RootElement;
        string[] names = ["version", "ownerId", "dataDirectory", "databaseDirectory", "revision", "admission", "initialized"];
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != names.Length ||
            value.EnumerateObject().Any(property => !names.Contains(property.Name, StringComparer.Ordinal)) ||
            value.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != names.Length ||
            !value.GetProperty("version").TryGetInt32(out var version) || version != 1 ||
            !value.GetProperty("revision").TryGetInt64(out var revision) || revision < 1)
            throw new InvalidDataException("The database-location selection has an unsupported shape or version.");
        var owner = Text(value, "ownerId");
        var storedData = CanonicalDirectory(Text(value, "dataDirectory"));
        var root = ValidateDatabaseDirectory(data, Text(value, "databaseDirectory"));
        var admission = Text(value, "admission");
        if (value.GetProperty("initialized").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("The database initialization marker must be boolean.");
        var initialized = value.GetProperty("initialized").GetBoolean();
        if (!StringComparer.Ordinal.Equals(owner, expectedOwnerId) || !SamePath(storedData, data))
            throw new UnauthorizedAccessException("The database-location selection belongs to another data owner.");
        RequireAdmission(admission);
        if (admission == "existing" && !initialized)
            throw new InvalidDataException("An existing database selection must be admitted as initialized.");
        return new(1, owner, data, root, revision, admission, true, Convert.ToHexStringLower(SHA256.HashData(bytes)), initialized);
    }

    public static byte[] EncodeNext(DatabaseLocationSnapshot current, string databaseDirectory, string admission) =>
        Encode(current, databaseDirectory, admission, initialized: admission == "existing");

    public static byte[] EncodeInitialized(DatabaseLocationSnapshot current)
    {
        if (!current.ExplicitSelection || current.Admission != "fresh" || current.InitializationCompleted)
            throw new InvalidOperationException("Only a pending explicit fresh selection can complete initialization.");
        return Encode(current, current.DatabaseDirectoryPath, current.Admission, initialized: true);
    }

    private static byte[] Encode(DatabaseLocationSnapshot current, string databaseDirectory, string admission, bool initialized)
    {
        ArgumentNullException.ThrowIfNull(current);
        RequireOwnerId(current.OwnerId);
        RequireAdmission(admission);
        var data = CanonicalDirectory(current.DataDirectory);
        var root = ValidateDatabaseDirectory(data, databaseDirectory);
        return JsonSerializer.SerializeToUtf8Bytes(new DatabaseLocationSelectionV1(1, current.OwnerId,
            data, root, checked(current.Revision + 1), admission, initialized), CerebralJson.Options);
    }

    public static DatabaseRootLease AcquireRootLease(DatabaseLocationSnapshot location, bool createDirectory = false) =>
        AcquireRootLeaseCore(location, createDirectory, FileMode.OpenOrCreate);

    /// <summary>Cooperating inspection of an existing selected root. A missing lock is a refusal,
    /// never an invitation to create owner state before retained-generation admission.</summary>
    internal static DatabaseRootLease AcquireExistingRootLease(DatabaseLocationSnapshot location) =>
        AcquireRootLeaseCore(location, createDirectory: false, mode: FileMode.Open);

    private static DatabaseRootLease AcquireRootLeaseCore(DatabaseLocationSnapshot location, bool createDirectory, FileMode mode)
    {
        ArgumentNullException.ThrowIfNull(location);
        var root = ValidateDatabaseDirectory(location.DataDirectory, location.DatabaseDirectoryPath);
        if (createDirectory) Directory.CreateDirectory(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The selected database directory is unavailable.");
        ScopedFilePolicy.RejectLinks(root);
        var path = Path.Combine(root, RootLeaseFileName);
        ScopedFilePolicy.RejectLinks(path);
        var stream = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None);
        try
        {
            ScopedFilePolicy.RejectLinks(path);
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                throw new InvalidDataException("The database-root lease is not an ordinary file.");
            return new(location, stream);
        }
        catch { stream.Dispose(); throw; }
    }

    public static string ValidateDatabaseDirectory(string dataDirectory, string databaseDirectory)
    {
        var data = CanonicalDirectory(dataDirectory);
        var root = CanonicalDirectory(databaseDirectory);
        if (SamePath(data, root)) return root;
        if (ScopedFilePolicy.IsWithin(data, root))
            throw new ArgumentException("A database root cannot contain the installation data directory.");
        if (ScopedFilePolicy.IsWithin(root, data))
        {
            var first = Path.GetRelativePath(data, root).Split(Path.DirectorySeparatorChar)[0];
            if (new[] { "Engine", "Instructions", "PluginData", "models", "Tools", "Shared", "Projects", "Users", "Artifacts" }
                .Contains(first, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a dedicated database directory outside the retained non-database data folders.");
        }
        var install = CanonicalDirectory(InstallationPaths.InstallDirectory);
        var portableData = InstallationPaths.IsPortable && ScopedFilePolicy.IsWithin(root, data);
        if (!portableData && (ScopedFilePolicy.IsWithin(root, install) || ScopedFilePolicy.IsWithin(install, root)))
            throw new ArgumentException("Operational databases must stay outside the replaceable program installation.");
        foreach (var protectedTree in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (!string.IsNullOrWhiteSpace(protectedTree) && ScopedFilePolicy.IsWithin(root, Path.GetFullPath(protectedTree)))
                throw new ArgumentException("Operational databases cannot use an operating-system or program-files directory.");
        foreach (var broadRoot in new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) })
            if (!string.IsNullOrWhiteSpace(broadRoot) && SamePath(root, Path.GetFullPath(broadRoot)))
                throw new ArgumentException("Choose a dedicated database subdirectory rather than a shared profile root.");
        return root;
    }

    public static string CanonicalDirectory(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 240 || value.Any(char.IsControl) || !Path.IsPathFullyQualified(value) ||
            value.Split(['/', '\\']).Any(part => part is "." or "..") ||
            OperatingSystem.IsWindows() && (value.StartsWith("\\\\", StringComparison.Ordinal) || value.IndexOf(':', 2) >= 0))
            throw new ArgumentException("Use a canonical absolute local database/data directory within 240 characters.");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (path == Path.GetPathRoot(path) || File.Exists(path))
            throw new ArgumentException("Choose a dedicated directory, not a volume root or file.");
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new ArgumentException("Database/data directories cannot use a mapped network drive.");
        if (OperatingSystem.IsWindows() && path.Split(['/', '\\']).Skip(1).Any(part => part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(character => character is '<' or '>' or '"' or '|' or '?' or '*') ||
                System.Text.RegularExpressions.Regex.IsMatch(part, "^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]|CONIN\\$|CONOUT\\$)(?:\\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)))
            throw new ArgumentException("The database/data directory has an unsafe Windows component.");
        ScopedFilePolicy.RejectLinks(path);
        if (OperatingSystem.IsWindows()) RequireCanonicalWindowsSpelling(path);
        return path;
    }

    private static void RequireCanonicalWindowsSpelling(string path)
    {
        var existing = path;
        while (!Directory.Exists(existing) && !File.Exists(existing))
            existing = Path.GetDirectoryName(existing) ?? throw new IOException("The local volume is unavailable.");
        var buffer = new StringBuilder(512);
        var length = GetLongPathName(existing, buffer, checked((uint)buffer.Capacity));
        if (length == 0 || length >= buffer.Capacity)
            throw new IOException("The existing database/data path could not be admitted canonically.");
        if (!SamePath(existing, buffer.ToString()))
            throw new ArgumentException("Use the full canonical Windows directory name, not a short-name alias.");
    }

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetLongPathName(string path, StringBuilder buffer, uint length);

    public static bool SamePath(string left, string right) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(left))
        .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), ScopedFilePolicy.PathComparison);

    private static DatabaseLocationSnapshot Legacy(string data, string owner) =>
        new(1, owner, data, data, 0, "legacy", false, MissingSelection);

    private static string Text(JsonElement value, string name) => value.GetProperty(name).ValueKind == JsonValueKind.String
        ? value.GetProperty(name).GetString()! : throw new InvalidDataException("A database-location field must be text.");

    private static void RequireOwnerId(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner) || owner.Length > 184 || owner.Any(char.IsControl))
            throw new ArgumentException("An admitted data-owner identity is required.");
    }

    private static void RequireAdmission(string admission)
    {
        if (admission is not ("fresh" or "existing"))
            throw new InvalidDataException("Database admission must be fresh or existing.");
    }
}

/// <summary>Cooperating Worker/management exclusion for one selected root, separate from data/service.lock.</summary>
public sealed class DatabaseRootLease : IDisposable
{
    private readonly FileStream stream;
    internal DatabaseRootLease(DatabaseLocationSnapshot location, FileStream stream)
    { Location = location; this.stream = stream; }
    public DatabaseLocationSnapshot Location { get; }
    public void Dispose() => stream.Dispose();
}
