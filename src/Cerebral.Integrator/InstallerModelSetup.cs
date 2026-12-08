using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Core;

namespace Cerebral.Integrator;

internal sealed record InstallerModelIntent(string SourceDirectory, string[] SelectedPackages,
    string SelectionSha256, string MarkerSha256);
internal sealed record InstallerModelTarget(string OwnerSid, string EnrollmentId, string WorkerInstallationId,
    string DataDirectory, string DatabaseDirectory, string DatabaseSelectionSha256, string InstallerSelectionSha256);
internal sealed record InstallerModelAttempt(string Key, InstallerModelTarget Target, string Basename,
    string PackageSha256, string State, string? ModelId = null, string? PackageId = null, string? PackageVersion = null);
internal sealed record InstallerModelLedger(int Version, string OwnerSid, long Revision, InstallerModelAttempt[] Attempts);

/// <summary>Installer hints and ordinary-user import outcomes. Neither is execution authority.</summary>
internal static class InstallerModelSetup
{
    internal const int MaximumBytes = 65536;
    internal const int MaximumAttempts = 32;
    private static readonly JsonSerializerOptions Json = new(CerebralJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true, MaxDepth = 12
    };

    internal static InstallerModelIntent? ReadIntent(string installDirectory)
    {
        var path = Path.Combine(installDirectory, "installation.ini");
        ScopedFilePolicy.RejectLinks(path);
        try { return ParseIntent(ReadBounded(path)); }
        catch (FileNotFoundException) { return null; }
    }

    internal static InstallerModelIntent? ParseIntent(byte[] bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw new InvalidDataException("The installer model selection exceeds its bound.");
        Encoding encoding = new UTF8Encoding(false, true);
        var skip = 0;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) { encoding = new UnicodeEncoding(false, false, true); skip = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) { encoding = new UnicodeEncoding(true, false, true); skip = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) skip = 3;
        using var reader = new StringReader(encoding.GetString(bytes, skip, bytes.Length - skip));
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var choices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var section = "";
        var lines = 0;
        while (reader.ReadLine() is { } raw)
        {
            if (++lines > 512) throw new InvalidDataException("The installer model selection has too many lines.");
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            var split = line.IndexOf('=');
            if (split <= 0) continue;
            var key = line[..split].Trim(); var value = line[(split + 1)..].Trim();
            if (section.Equals("Components", StringComparison.OrdinalIgnoreCase) && key.StartsWith("Model.", StringComparison.OrdinalIgnoreCase))
            {
                var basename = key[6..]; RequireBasename(basename);
                if (value is not ("0" or "1") || !choices.TryAdd(basename, value) || choices.Count > 8)
                    throw new InvalidDataException("Installer model choices are duplicate, invalid or exceed eight packages. Review the installer selection.");
            }
            else if (section.Equals("Setup", StringComparison.OrdinalIgnoreCase) &&
                     (key.Equals("ModelsPendingOwnerConfiguration", StringComparison.OrdinalIgnoreCase) || key.Equals("ModelPackageSource", StringComparison.OrdinalIgnoreCase)) ||
                     section.Equals("Cerebral", StringComparison.OrdinalIgnoreCase) &&
                     (key.Equals("Product", StringComparison.OrdinalIgnoreCase) || key.Equals("Portable", StringComparison.OrdinalIgnoreCase)))
            {
                if (!values.TryAdd(section + "." + key, value)) throw new InvalidDataException("The installer marker has duplicate model setup fields.");
            }
        }
        if (values.GetValueOrDefault("Cerebral.Product") != "PegasusCerebral" || values.GetValueOrDefault("Cerebral.Portable") != "0")
            throw new InvalidDataException("The model setup marker is not an ordinary installed Cerebral marker.");
        var pending = values.GetValueOrDefault("Setup.ModelsPendingOwnerConfiguration");
        if (pending is null or "0") return null;
        if (pending != "1") throw new InvalidDataException("The installer model setup state needs review.");
        var source = LocalDirectory(values.GetValueOrDefault("Setup.ModelPackageSource") ?? "", checkLinks: false);
        var selected = choices.Where(pair => pair.Value == "1").Select(pair => pair.Key)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var canonical = source.ToUpperInvariant() + "\n" + string.Join("\n", choices.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key.ToUpperInvariant() + "=" + pair.Value));
        return new(source, selected, Digest(Encoding.UTF8.GetBytes(canonical)), Digest(bytes));
    }

    internal static string LocalDirectory(string path, bool checkLinks = true)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl) ||
            path.StartsWith("\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0 ||
            path.Split(['/', '\\']).Any(part => part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.')))
            throw new InvalidDataException("Choose an absolute local source folder without links, device paths or traversal.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full == Path.GetPathRoot(full)) throw new InvalidDataException("Choose a dedicated source folder.");
        if (checkLinks) ScopedFilePolicy.RejectLinks(full);
        return full;
    }

    internal static void RequireBasename(string basename)
    {
        if (string.IsNullOrWhiteSpace(basename) || basename.Length > 240 || basename.Any(char.IsControl) ||
            basename.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*', '=', '[', ']']) >= 0 ||
            basename != Path.GetFileName(basename) || basename.EndsWith(' ') || basename.EndsWith('.') ||
            !basename.EndsWith(ModelPackageContract.PrimaryExtension, StringComparison.OrdinalIgnoreCase) ||
            System.Text.RegularExpressions.Regex.IsMatch(basename, "^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\\.|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new InvalidDataException("The installer model package name is not a safe package basename.");
    }

    internal static string AttemptKey(InstallerModelTarget target, string basename)
    {
        RequireBasename(basename); ValidateTarget(target);
        // Enrollment and process generations remain evidence, but cannot bypass a retained
        // import for this owner's same data/database root and package name.
        return Digest(Encoding.UTF8.GetBytes(string.Join("\n", target.OwnerSid,
            LocalDirectory(target.DataDirectory).ToUpperInvariant(), LocalDirectory(target.DatabaseDirectory).ToUpperInvariant(), basename.ToUpperInvariant())));
    }

    internal static InstallerModelAttempt? Find(InstallerModelLedger ledger, InstallerModelTarget target, string basename) =>
        ledger.Attempts.SingleOrDefault(entry => AttemptKey(entry.Target, entry.Basename) == AttemptKey(target, basename));

    // Admit existing v1 coordinates without rewriting them. Semantic duplicate barriers
    // below refuse conflicting old/new or re-enrolled rows rather than merge/reset them.
    private static string LegacyAttemptKey(InstallerModelTarget target, string basename) =>
        Digest(Encoding.UTF8.GetBytes(string.Join("\n", target.OwnerSid, target.EnrollmentId,
            target.DataDirectory.ToUpperInvariant(), target.DatabaseDirectory.ToUpperInvariant(), basename.ToUpperInvariant())));

    internal static InstallerModelLedger Begin(InstallerModelLedger ledger, InstallerModelTarget target, string basename, string sha256)
    {
        RequireDigest(sha256); ValidateLedger(ledger, target.OwnerSid);
        var key = AttemptKey(target, basename);
        var previous = Find(ledger, target, basename);
        if (previous is { State: not "declined" })
            throw new InvalidOperationException("An import for this package already has an outcome to inspect. It will not be dispatched again.");
        if (previous is null && ledger.Attempts.Length >= MaximumAttempts)
            throw new InvalidOperationException("Model setup outcome tracking is full. Existing unresolved outcomes were retained; no import was sent.");
        return ledger with { Revision = checked(ledger.Revision + 1), Attempts = ledger.Attempts.Where(entry => entry.Key != previous?.Key)
            .Append(new(key, target, basename, sha256, "attempted")).ToArray() };
    }

    internal static InstallerModelLedger Decline(InstallerModelLedger ledger, InstallerModelTarget target, string basename)
    {
        ValidateLedger(ledger, target.OwnerSid);
        var key = AttemptKey(target, basename);
        var existing = Find(ledger, target, basename);
        if (existing is { State: not "declined" }) throw new InvalidOperationException("A dispatched import cannot be replaced by a decline.");
        if (existing is null && ledger.Attempts.Length >= MaximumAttempts) throw new InvalidOperationException("Model setup outcome tracking is full; existing outcomes were preserved.");
        return ledger with { Revision = checked(ledger.Revision + 1), Attempts = ledger.Attempts.Where(entry => entry.Key != existing?.Key)
            .Append(new(key, target, basename, "", "declined")).ToArray() };
    }

    internal static InstallerModelLedger RecordResponse(InstallerModelLedger ledger, InstallerModelTarget target, string basename,
        string sha256, ModelRecord model, bool matchesReview)
    {
        ValidateLedger(ledger, target.OwnerSid);
        var entry = Find(ledger, target, basename);
        if (entry is not { State: "attempted" } || entry.Target != target || entry.PackageSha256 != sha256)
            throw new InvalidOperationException("The received model reply does not match the original retained attempt. Existing outcomes were preserved.");
        RequireModelIdentity(model.Id, model.PackageId, model.PackageVersion);
        var received = entry with { State = matchesReview && model.State == "unloaded" ? "acknowledged" : "attempted",
            ModelId = model.Id, PackageId = model.PackageId, PackageVersion = model.PackageVersion };
        return ledger with { Revision = checked(ledger.Revision + 1), Attempts = ledger.Attempts.Select(value => value.Key == entry.Key ? received : value).ToArray() };
    }

    internal static InstallerModelLedger RecheckAcknowledged(InstallerModelLedger ledger, InstallerModelTarget target, IReadOnlyList<ModelRecord> observed)
    {
        ValidateLedger(ledger, target.OwnerSid);
        var changed = false;
        var entries = ledger.Attempts.Select(entry =>
        {
            if (entry.State != "acknowledged" || entry.Target != target || !observed.Any(model =>
                model.Id == entry.ModelId && model.PackageId == entry.PackageId && model.PackageVersion == entry.PackageVersion)) return entry;
            changed = true; return entry with { State = "confirmed" };
        }).ToArray();
        return changed ? ledger with { Revision = checked(ledger.Revision + 1), Attempts = entries } : ledger;
    }

    internal static InstallerModelLedger Confirm(InstallerModelLedger ledger, InstallerModelTarget target, string basename,
        string sha256, ModelRecord model, IReadOnlyList<ModelRecord> observed)
    {
        ValidateLedger(ledger, target.OwnerSid);
        var entry = Find(ledger, target, basename);
        if (entry is not { State: "acknowledged" } || entry.Target != target || entry.PackageSha256 != sha256 ||
            entry.ModelId != model.Id || entry.PackageId != model.PackageId || entry.PackageVersion != model.PackageVersion ||
            model.State != "unloaded" || string.IsNullOrWhiteSpace(model.Id) || string.IsNullOrWhiteSpace(model.PackageId) ||
            string.IsNullOrWhiteSpace(model.PackageVersion) || !observed.Any(value => value.Id == model.Id &&
                value.PackageId == model.PackageId && value.PackageVersion == model.PackageVersion && value.State == "unloaded"))
            throw new InvalidOperationException("The original local Worker has not confirmed this exact unloaded model registration. Inspect the original outcome; do not retry import.");
        var confirmed = entry with { State = "confirmed", ModelId = model.Id, PackageId = model.PackageId, PackageVersion = model.PackageVersion };
        return ledger with { Revision = checked(ledger.Revision + 1), Attempts = ledger.Attempts.Select(value => value.Key == entry.Key ? confirmed : value).ToArray() };
    }

    internal static bool IsConfirmed(InstallerModelAttempt entry, InstallerModelTarget target, IReadOnlyList<ModelRecord> observed) =>
        entry.State == "confirmed" && entry.Target == target && observed.Any(model => model.Id == entry.ModelId &&
            model.PackageId == entry.PackageId && model.PackageVersion == entry.PackageVersion);

    internal static InstallerModelLedger ReadLedger(string directory, string owner)
    {
        var path = Path.Combine(directory, "installer-model-setup.v1.json"); ScopedFilePolicy.RejectLinks(path);
        try
        {
            using var document = JsonDocument.Parse(ReadBounded(path), new JsonDocumentOptions { MaxDepth = 12 });
            RejectDuplicates(document.RootElement);
            var value = document.RootElement.Deserialize<InstallerModelLedger>(Json)
                ?? throw new InvalidDataException("Model setup outcomes are empty.");
            ValidateLedger(value, owner); return value;
        }
        catch (FileNotFoundException) { return new(1, owner, 0, []); }
        catch (DirectoryNotFoundException) { return new(1, owner, 0, []); }
    }

    internal static InstallerModelLedger WriteLedger(string directory, string owner, long expectedRevision,
        Func<InstallerModelLedger, InstallerModelLedger> change)
    {
        ScopedFilePolicy.RejectLinks(directory);
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, "installer-model-setup.lock"); ScopedFilePolicy.RejectLinks(lockPath);
        using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = ReadLedger(directory, owner);
        if (current.Revision != expectedRevision) throw new InvalidOperationException("Model setup outcomes changed. Refresh before reviewing another package.");
        var next = change(current); ValidateLedger(next, owner);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        if (bytes.Length > MaximumBytes) throw new InvalidOperationException("Model setup outcome tracking is full. Nothing was dispatched or pruned.");
        var path = Path.Combine(directory, "installer-model-setup.v1.json");
        var staging = Path.Combine(directory, ".installer-model-setup-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(true); }
            ScopedFilePolicy.RejectLinks(path); File.Move(staging, path, overwrite: true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
        return next;
    }

    private static byte[] ReadBounded(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > MaximumBytes) throw new InvalidDataException("Model setup metadata exceeds its bound.");
        var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes); return bytes;
    }
    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw new InvalidDataException("Duplicate model setup outcome fields are not admitted.");
                RejectDuplicates(field.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
    }
    private static void RequireDigest(string value)
    { if (value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character) || char.IsUpper(character))) throw new InvalidDataException("Model setup digest is invalid."); }
    private static void ValidateTarget(InstallerModelTarget target)
    {
        foreach (var value in new[] { target.OwnerSid, target.EnrollmentId, target.WorkerInstallationId })
            if (string.IsNullOrWhiteSpace(value) || value.Length > 184 || value.Any(char.IsControl)) throw new InvalidDataException("Model setup owner identity is invalid.");
        _ = LocalDirectory(target.DataDirectory); _ = LocalDirectory(target.DatabaseDirectory);
        RequireDigest(target.InstallerSelectionSha256);
        if (target.DatabaseSelectionSha256 != DatabaseLocations.MissingSelection) RequireDigest(target.DatabaseSelectionSha256);
    }
    private static void ValidateLedger(InstallerModelLedger ledger, string owner)
    {
        if (ledger.Version != 1 || ledger.OwnerSid != owner || ledger.Revision < 0 || ledger.Attempts.Length > MaximumAttempts ||
            ledger.Attempts.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).Count() != ledger.Attempts.Length ||
            ledger.Attempts.Select(entry => AttemptKey(entry.Target, entry.Basename)).Distinct(StringComparer.Ordinal).Count() != ledger.Attempts.Length)
            throw new InvalidDataException("Model setup outcomes have an unsupported or conflicting owner/version/shape. Existing outcomes were preserved.");
        foreach (var entry in ledger.Attempts)
        {
            if (entry.Target.OwnerSid != owner || (entry.Key != AttemptKey(entry.Target, entry.Basename) && entry.Key != LegacyAttemptKey(entry.Target, entry.Basename)) ||
                entry.State is not ("attempted" or "declined" or "acknowledged" or "confirmed"))
                throw new InvalidDataException("A model setup outcome is invalid; no import can be dispatched.");
            if (entry.State != "declined") RequireDigest(entry.PackageSha256);
            if (entry.State is "confirmed" or "acknowledged" || entry.ModelId is not null || entry.PackageId is not null || entry.PackageVersion is not null)
                RequireModelIdentity(entry.ModelId, entry.PackageId, entry.PackageVersion);
        }
    }

    private static void RequireModelIdentity(string? id, string? packageId, string? packageVersion)
    {
        if (new[] { id, packageId, packageVersion }.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(char.IsControl)))
            throw new InvalidDataException("A model setup reply has no valid bounded model identity. The unresolved attempt remains retained.");
    }
}
