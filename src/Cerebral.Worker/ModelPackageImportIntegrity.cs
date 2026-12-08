using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cerebral.Worker;

/// <summary>The optional reviewed archive digest is checked on the same held stream used by ZIP
/// parsing/extraction. Absence preserves explicit legacy path-only import; malformed presence never does.</summary>
internal static class ModelPackageImportIntegrity
{
    internal static string? ReadExpectedSha256(JsonElement arguments)
    {
        string? expected = null;
        var seen = false;
        foreach (var property in arguments.EnumerateObject())
        {
            if (!property.Name.Equals("expectedSha256", StringComparison.OrdinalIgnoreCase)) continue;
            if (seen || property.Name != "expectedSha256" || property.Value.ValueKind != JsonValueKind.String)
                throw new ArgumentException("expectedSha256 must be one canonical lowercase SHA-256 string.");
            seen = true;
            expected = property.Value.GetString();
            ValidateExpected(expected);
        }
        return expected;
    }

    internal sealed record RepositoryPin(int SettingsRevision, string ModelDirectory);

    internal static RepositoryPin? ReadRepositoryPin(JsonElement arguments)
    {
        int? revision = null;
        string? directory = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in arguments.EnumerateObject())
        {
            var isRevision = property.Name.Equals("expectedSettingsRevision", StringComparison.OrdinalIgnoreCase);
            var isDirectory = property.Name.Equals("expectedModelDirectory", StringComparison.OrdinalIgnoreCase);
            if (!isRevision && !isDirectory) continue;
            if (!seen.Add(property.Name) ||
                property.Name != (isRevision ? "expectedSettingsRevision" : "expectedModelDirectory"))
                throw new ArgumentException("expectedSettingsRevision and expectedModelDirectory must be unique, exactly named fields.");
            if (isRevision)
            {
                if (property.Value.ValueKind != JsonValueKind.Number ||
                    !property.Value.TryGetInt32(out var number) || number < 0)
                    throw new ArgumentException("expectedSettingsRevision must be a non-negative Int32.");
                revision = number;
            }
            else
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("expectedModelDirectory must be an absolute directory string.");
                directory = NormalizeRepository(property.Value.GetString());
            }
        }
        if (seen.Count == 0) return null; // Explicit legacy callers did not review a repository pin.
        if (revision is null || directory is null)
            throw new ArgumentException("Supply expectedSettingsRevision and expectedModelDirectory together.");
        return new(revision.Value, directory);
    }

    internal static string NormalizeRepository(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || directory.Length > 32768 ||
            directory.Any(char.IsControl) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("expectedModelDirectory must be an absolute directory string.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    }

    internal static async Task<ZipArchive> OpenAsync(string source, string? expectedSha256, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(source))
            throw new ArgumentException("Use an absolute package path on the service machine.");
        if (expectedSha256 is not null) ValidateExpected(expectedSha256);
        token.ThrowIfCancellationRequested();
        var held = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            if (expectedSha256 is not null)
            {
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(held, token).ConfigureAwait(false));
                if (!actual.Equals(expectedSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("Model package SHA-256 differs from the reviewed archive. No model import was started.");
                held.Position = 0;
            }
            token.ThrowIfCancellationRequested();
            // ZipArchive owns THIS stream through import. Do not reopen source after checking it.
            return new ZipArchive(held, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch { await held.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static void ValidateExpected(string? value)
    {
        if (value is null || value.Length != 64 ||
            value.Any(character => !char.IsAsciiHexDigit(character) || char.IsUpper(character)))
            throw new ArgumentException("expectedSha256 must contain exactly 64 lowercase hexadecimal characters.");
    }
}
