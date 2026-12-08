using System.Text;

namespace Cerebral.Core;

public sealed record ComponentPackageCandidate(string CanonicalPath, string FileName, long? Length,
    string ExtensionKind, string? InspectionError = null);

/// <summary>
/// An untrusted, nonrecursive delivery inbox. Listing never extracts, loads or installs code.
/// The selected archive must pass its ordinary package admission and owner review afresh.
/// </summary>
public static class ComponentPackageInbox
{
    public const string PluginExtension = ".CerebralPlugin";
    public const string FeatureExtension = ".CerebralFeature";
    public const int MaximumCandidates = 64;
    public const int MaximumDirectoryEntries = 1024;
    private const int MaximumMarkerBytes = 65_536;

    public static string ValidateDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 || !Path.IsPathFullyQualified(path) ||
            path.Any(char.IsControl) || path.StartsWith("\\", StringComparison.Ordinal) ||
            path.IndexOf(':', 2) >= 0 ||
            path.Split(['/', '\\']).Any(part => part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.')))
            throw new ArgumentException("Choose a dedicated absolute local package folder without traversal or device paths.");
        if (OperatingSystem.IsWindows() && (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/')))
            throw new ArgumentException("Choose an ordinary local drive path, not a UNC or device path.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsWindows() && (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != Path.DirectorySeparatorChar))
            throw new ArgumentException("The package folder did not resolve to an ordinary local drive path.");
        if (full == Path.GetPathRoot(full)) throw new ArgumentException("Choose a dedicated package folder, not a drive root.");
        ScopedFilePolicy.RejectLinks(full);
        return full;
    }

    public static IReadOnlyList<ComponentPackageCandidate> Scan(string directory, CancellationToken cancellationToken = default)
    {
        var root = ValidateDirectory(directory);
        cancellationToken.ThrowIfCancellationRequested();
        FileAttributes rootAttributes;
        try { rootAttributes = File.GetAttributes(root); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        if ((rootAttributes & FileAttributes.Directory) == 0)
            throw new IOException("The package inbox path is a file. Choose a folder.");
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("A package inbox cannot be a link.");

        var result = new List<ComponentPackageCandidate>();
        var visited = 0;
        // Bound the enumeration itself, including unrelated names. Sorting an unbounded directory
        // first would make a small candidate limit ineffective.
        foreach (var item in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++visited > MaximumDirectoryEntries)
                throw new IOException($"The package inbox exceeds {MaximumDirectoryEntries} entries. Use a smaller delivery folder.");
            var extension = Path.GetExtension(item);
            var kind = extension.Equals(PluginExtension, StringComparison.OrdinalIgnoreCase) ? "CerebralPlugin" :
                extension.Equals(FeatureExtension, StringComparison.OrdinalIgnoreCase) ? "CerebralFeature" : null;
            if (kind is null) continue;
            if (result.Count == MaximumCandidates)
                throw new IOException($"The package inbox exceeds {MaximumCandidates} packages. Use a smaller delivery folder.");
            var full = Path.GetFullPath(item);
            long? length = null;
            string? error = null;
            try
            {
                ScopedFilePolicy.RejectLinks(full);
                var attributes = File.GetAttributes(full);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("A package candidate must be a plain file.");
                using var held = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                length = held.Length;
                if (length == 0) throw new InvalidDataException("The package file is empty.");
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // No identity or availability is inferred from an unreadable candidate.
                error = failure is UnauthorizedAccessException ? "The package is inaccessible or reached through a link." :
                    "The package is missing, empty or is not a readable plain file.";
            }
            result.Add(new(full, Path.GetFileName(full), length, kind, error));
        }
        return Array.AsReadOnly(result.OrderBy(row => row.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.FileName, StringComparer.Ordinal).ToArray());
    }

    /// <summary>An installed setup hint selects a folder only; it never grants package trust or install consent.</summary>
    public static string? ReadInstallerSource(string installDirectory)
    {
        var path = Path.Combine(ValidateDirectory(installDirectory), "installation.ini");
        ScopedFilePolicy.RejectLinks(path);
        try
        {
            using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (held.Length is < 1 or > MaximumMarkerBytes) throw new InvalidDataException("The installer package hint exceeds its bound.");
            var bytes = new byte[checked((int)held.Length)];
            held.ReadExactly(bytes);
            if (held.ReadByte() != -1) throw new IOException("The installer package hint changed while reading.");
            return ParseInstallerSource(bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static string? ParseInstallerSource(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 1 or > MaximumMarkerBytes) throw new InvalidDataException("The installer package hint exceeds its bound.");
        Encoding encoding = new UTF8Encoding(false, true);
        var offset = 0;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) { encoding = new UnicodeEncoding(false, false, true); offset = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) { encoding = new UnicodeEncoding(true, false, true); offset = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) offset = 3;
        using var reader = new StringReader(encoding.GetString(bytes, offset, bytes.Length - offset));
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var section = "";
        var count = 0;
        while (reader.ReadLine() is { } raw)
        {
            if (++count > 512) throw new InvalidDataException("The installer package hint has too many lines.");
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            var split = line.IndexOf('=');
            if (split <= 0) continue;
            var key = section + "." + line[..split].Trim();
            if (!new[] { "Cerebral.Product", "Cerebral.Portable", "Setup.ComponentsPendingOwnerConfiguration", "Setup.ComponentPackageSource" }
                    .Contains(key, StringComparer.OrdinalIgnoreCase)) continue;
            if (!values.TryAdd(key, line[(split + 1)..].Trim()))
                throw new InvalidDataException("The installer package hint contains duplicate fields.");
        }
        if (!values.TryGetValue("Setup.ComponentsPendingOwnerConfiguration", out var pending) || pending == "0") return null;
        if (pending != "1" || values.GetValueOrDefault("Cerebral.Product") != "PegasusCerebral" ||
            values.GetValueOrDefault("Cerebral.Portable") != "0")
            throw new InvalidDataException("The component package hint is not an ordinary installed Cerebral request.");
        return ValidateDirectory(values.GetValueOrDefault("Setup.ComponentPackageSource") ?? "");
    }
}
