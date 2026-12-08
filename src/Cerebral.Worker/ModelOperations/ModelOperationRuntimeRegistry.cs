using System.Security.Cryptography;
using System.Text.Json;
using Cerebral.Contracts.ModelOperations;
using Cerebral.Contracts.Models;

namespace Cerebral.Worker.ModelOperations;

/// <summary>Host projection of already admitted installed data; this value cannot register code.</summary>
internal sealed record OperationModelPackagePin(string ModelId, string WorkerInstallationId, string PackageId,
    string PackageVersion, string PackageSha256, string ManifestSha256,
    IReadOnlyList<OperationRuntimePackagePin> Runtimes);
internal sealed record OperationRuntimePackagePin(string RuntimeId, string RuntimeVersion, string RuntimeSha256,
    ModelOperationProfile Profile);

/// <summary>Only compiled Worker factories are supported by this first registry. Their generation
/// and dependencies live for the Worker lifetime; this is not an unloadable service-plugin API.</summary>
internal sealed record TrustedRuntimeDefinition(string OwnerId, string OwnerGenerationId, object OwnerLifetime,
    string RuntimeSha256, ModelOperationRuntimeDescriptor Descriptor, string RequiredPlatform,
    Func<bool> OwnerCurrentForNewInstances, Func<ModelOperationRuntimeBinding, ValidatedRuntimeQualification, IModelOperationRuntime> CreateRuntime)
{
    internal Func<ModelOperationRuntimeBinding, CancellationToken, Task>? RequireLiveDispatchAsync { get; init; }
    internal Func<ModelOperationRuntimeBinding, CancellationToken, Task<bool>>? ConfirmFailedFactoryReleasedAsync { get; init; }
    internal Func<ModelOperationRuntimeBinding, IModelOperationRuntime, CancellationToken, Task<bool>>? ConfirmOriginalRuntimeCleanupAsync { get; init; }
}

/// <summary>Host-issued validation result. RealRuntime is necessary but not sufficient: the registry's
/// mandatory verifier must validate the original measured evidence and current immutable/topology pins.
/// There is no JSON admission or promotion from a deterministic fixture.</summary>
internal sealed record ValidatedRuntimeQualification(string Id, string OwnerGenerationId,
    ModelOperationRuntimeBinding Configuration, string ModelManifestSha256, string TopologySha256,
    string EvidenceSha256, ModelMeasurementEvidence Evidence, DateTimeOffset MeasuredAt,
    IReadOnlyList<string> OptionSha256, long MinimumDeviceBytes, long PromisedBytes,
    long ActiveOperationAdditionalBytes, bool Unified);

/// <summary>In-process trusted definition/qualification selection, never activation from catalog metadata.
/// Registration, qualification, observation and Resolve perform no model/container effects.</summary>
internal sealed class ModelOperationRuntimeRegistry
{
    internal sealed class RegisteredRuntimeDefinition
    {
        internal RegisteredRuntimeDefinition(ModelOperationRuntimeRegistry registry, Entry entry)
        { Registry = registry; Value = entry; }
        internal ModelOperationRuntimeRegistry Registry { get; }
        internal Entry Value { get; }
    }
    internal sealed class Entry(TrustedRuntimeDefinition definition)
    {
        internal readonly TrustedRuntimeDefinition Definition = definition;
        internal readonly Dictionary<string, (ValidatedRuntimeQualification Qualification, QualifiedModelOperationHandler Handler)> Qualifications = new(StringComparer.Ordinal);
        internal bool Retired;
    }

    private readonly object gate = new();
    private readonly List<Entry> registrations = [];
    private readonly string installationId;
    private readonly Func<string, OperationModelPackagePin> installedModel;
    private readonly Action<ModelOperationSubmissionRequest, string?> authorizeCurrentRequest;
    private readonly Func<ValidatedRuntimeQualification, bool> qualificationCurrent;
    private readonly string platform;

    internal ModelOperationRuntimeRegistry(string workerInstallationId, Func<string, OperationModelPackagePin> installedModel,
        Action<ModelOperationSubmissionRequest, string?> authorizeCurrentRequest,
        Func<ValidatedRuntimeQualification, bool> qualificationCurrent, string? platform = null)
    {
        Id(workerInstallationId);
        installationId = workerInstallationId;
        this.installedModel = installedModel ?? throw new ArgumentNullException(nameof(installedModel));
        this.authorizeCurrentRequest = authorizeCurrentRequest ?? throw new ArgumentNullException(nameof(authorizeCurrentRequest));
        this.qualificationCurrent = qualificationCurrent ?? throw new ArgumentNullException(nameof(qualificationCurrent));
        this.platform = platform ?? (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "unsupported");
        if (this.platform is not ("windows" or "linux" or "unsupported")) throw new ArgumentException("Unknown host platform.");
    }

    internal RegisteredRuntimeDefinition RegisterTrustedDefinition(TrustedRuntimeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        Id(definition.OwnerId); Id(definition.OwnerGenerationId); Digest(definition.RuntimeSha256);
        if (definition.OwnerLifetime is null || definition.OwnerCurrentForNewInstances is null || definition.CreateRuntime is null ||
            definition.RequiredPlatform is not ("windows" or "linux" or "any"))
            throw new ArgumentException("A compiled owner generation and fixed factory are required.");
        var frozen = definition with { Descriptor = ModelOperationContract.Freeze(definition.Descriptor) };
        lock (gate)
        {
            if (registrations.Count >= 64) throw new InvalidOperationException("Trusted runtime registry bound reached.");
            if (registrations.Any(x => x.Definition.OwnerId == frozen.OwnerId && x.Definition.OwnerGenerationId == frozen.OwnerGenerationId &&
                x.Definition.Descriptor.RuntimeId == frozen.Descriptor.RuntimeId && x.Definition.Descriptor.RuntimeVersion == frozen.Descriptor.RuntimeVersion &&
                x.Definition.RuntimeSha256 == frozen.RuntimeSha256))
                throw new InvalidOperationException("This exact trusted runtime owner is already registered.");
            var entry = new Entry(frozen); registrations.Add(entry);
            return new(this, entry);
        }
    }

    internal void Retire(RegisteredRuntimeDefinition registration)
    {
        var entry = Required(registration);
        lock (gate) entry.Retired = true;
        // Keep compiled owner/delegates and accepted runtime dependencies alive. Retirement
        // only closes NEW resolution; it neither stops nor reauthorizes an admitted instance.
    }

    internal void AdmitQualification(RegisteredRuntimeDefinition registration, ValidatedRuntimeQualification qualification)
    {
        var entry = Required(registration);
        var frozen = Freeze(qualification);
        RequireDefinition(entry, frozen.Configuration);
        if (frozen.OwnerGenerationId != entry.Definition.OwnerGenerationId)
            throw Refuse("qualification_owner_mismatch", "Qualification belongs to a different compiled owner generation.");
        RequireAvailable(entry);
        if (frozen.Evidence != ModelMeasurementEvidence.RealRuntime)
            throw Refuse("qualification_fixture", "Fixture evidence cannot qualify a production runtime.");
        var model = Installed(frozen.Configuration.ModelId);
        RequireModel(model, frozen);
        if (!qualificationCurrent(frozen))
            throw Refuse("qualification_unverified", "The host did not verify current measured qualification evidence.");
        var definition = entry.Definition;
        var handler = new QualifiedModelOperationHandler(frozen.Configuration, definition.Descriptor,
            frozen.MinimumDeviceBytes, frozen.PromisedBytes, frozen.Unified, binding =>
            {
                if ((binding with { InstanceId = frozen.Configuration.InstanceId }) != frozen.Configuration)
                    throw new InvalidOperationException("Factory binding differs from the captured exact qualification.");
                return definition.CreateRuntime(binding, frozen);
            })
        {
            ActiveOperationAdditionalBytes = frozen.ActiveOperationAdditionalBytes,
            RequireLiveDispatchAsync = definition.RequireLiveDispatchAsync,
            ConfirmFailedFactoryReleasedAsync = definition.ConfirmFailedFactoryReleasedAsync,
            ConfirmOriginalRuntimeCleanupAsync = definition.ConfirmOriginalRuntimeCleanupAsync
        };
        lock (gate)
        {
            if (entry.Retired) throw Refuse("runtime_retired", "This compiled definition no longer admits new instances.");
            if (entry.Qualifications.Count >= 64) throw new InvalidOperationException("Runtime qualification bound reached.");
            if (!entry.Qualifications.TryAdd(frozen.Id, (frozen, handler)))
                throw new InvalidOperationException("Qualification identity is immutable and already admitted.");
        }
    }

    internal QualifiedModelOperationHandler ResolveAuthorized(ModelOperationSubmissionRequest request, string? ownerProfileId)
    {
        var frozen = ModelOperationContract.Freeze(request);
        authorizeCurrentRequest(frozen, ownerProfileId); // checks current grants, holds, codecs/options and input scope
        var candidates = Select(Installed(frozen.ModelId), frozen.Operation, frozen.Items.Select(x => OptionDigest(x.Options)).ToArray(),
            out var reason);
        if (candidates.Count == 0) throw Refuse(reason, "No current exact trusted runtime qualification admits this request.");
        if (candidates.Count != 1) throw Refuse("runtime_ambiguous", "More than one exact qualified runtime matches; select an unambiguous host configuration.");
        return candidates[0].Handler; // stable handler and factory identities across the post-reserve recheck
    }

    internal ModelOperationCatalogEntry ObserveCatalog(ModelOperationCatalogEntry value)
    {
        var model = Installed(value.ModelId);
        if (value.WorkerInstallationId != installationId) throw new InvalidDataException("Catalog Worker identity differs.");
        var selected = Select(model, null, null, out var unavailable);
        var profiles = value.Profiles.Select(row =>
        {
            var candidates = selected.Where(x =>
                x.Qualification.Configuration.ProfileId == row.Profile.Id && x.Qualification.Configuration.ProfileSha256 == row.Profile.Sha256).ToArray();
            return candidates.Length == 1
                ? row with { Qualified = true, QualificationId = candidates[0].Qualification.Id, UnavailableReason = null }
                : row with { Qualified = false, QualificationId = null,
                    UnavailableReason = candidates.Length > 1 ? "runtime_ambiguous" : selected.Count == 0 ? unavailable : "qualification_missing" };
        }).ToArray();
        var descriptors = selected.Select(x => x.Handler.Descriptor).DistinctBy(x => (x.RuntimeId, x.RuntimeVersion)).ToArray();
        return value with { Profiles = profiles, Runtime = descriptors.Length == 1 ? descriptors[0] : null,
            UnavailableReason = profiles.Any(x => x.Qualified) ? null : unavailable };
    }

    private List<(ValidatedRuntimeQualification Qualification, QualifiedModelOperationHandler Handler)> Select(
        OperationModelPackagePin model, string? operation, IReadOnlyList<string>? options, out string reason)
    {
        Entry[] entries;
        lock (gate) entries = registrations.ToArray();
        var results = new List<(ValidatedRuntimeQualification Qualification, QualifiedModelOperationHandler Handler)>();
        reason = "runtime_unregistered";
        foreach (var entry in entries)
        {
            var definition = entry.Definition;
            if (!model.Runtimes.Any(x => x.RuntimeId == definition.Descriptor.RuntimeId &&
                x.RuntimeVersion == definition.Descriptor.RuntimeVersion && x.RuntimeSha256 == definition.RuntimeSha256)) continue;
            reason = "qualification_missing";
            try { RequireAvailable(entry); }
            catch (ModelOperationAdmissionException error) { reason = error.Code; continue; }
            (ValidatedRuntimeQualification Qualification, QualifiedModelOperationHandler Handler)[] qualified;
            lock (gate) qualified = entry.Qualifications.Values.ToArray();
            foreach (var item in qualified)
            {
                if (item.Qualification.Configuration.ModelId != model.ModelId) continue;
                try { RequireModel(model, item.Qualification); }
                catch (ModelOperationAdmissionException error) { reason = error.Code; continue; }
                if (!qualificationCurrent(item.Qualification)) { reason = "qualification_stale"; continue; }
                if (operation is not null && (!definition.Descriptor.Profiles.Any(x =>
                    x.Id == item.Qualification.Configuration.ProfileId && x.Sha256 == item.Qualification.Configuration.ProfileSha256 &&
                    x.Operations.Contains(operation, StringComparer.Ordinal)) || !model.Runtimes.Any(x =>
                    x.RuntimeId == item.Qualification.Configuration.RuntimeId && x.RuntimeVersion == item.Qualification.Configuration.RuntimeVersion &&
                    x.RuntimeSha256 == item.Qualification.Configuration.RuntimeSha256 && x.Profile.Id == item.Qualification.Configuration.ProfileId &&
                    x.Profile.Sha256 == item.Qualification.Configuration.ProfileSha256 && x.Profile.Operations.Contains(operation, StringComparer.Ordinal))))
                { reason = "operation_unqualified"; continue; }
                if (options is not null && options.Any(x => !item.Qualification.OptionSha256.Contains(x, StringComparer.Ordinal)))
                { reason = "options_unqualified"; continue; }
                results.Add(item);
            }
        }
        return results;
    }

    private void RequireAvailable(Entry entry)
    {
        bool retired; lock (gate) retired = entry.Retired;
        if (retired || !entry.Definition.OwnerCurrentForNewInstances())
            throw Refuse("runtime_retired", "The original compiled owner generation no longer admits new instances.");
        if (entry.Definition.RequiredPlatform != "any" && entry.Definition.RequiredPlatform != platform)
            throw Refuse("runtime_unsupported_platform", "This trusted definition is unavailable on the current host platform.");
    }

    private void RequireDefinition(Entry entry, ModelOperationRuntimeBinding binding)
    {
        var definition = entry.Definition;
        if (binding.WorkerInstallationId != installationId || binding.RuntimeId != definition.Descriptor.RuntimeId ||
            binding.RuntimeVersion != definition.Descriptor.RuntimeVersion || binding.RuntimeSha256 != definition.RuntimeSha256 ||
            !definition.Descriptor.Profiles.Any(x => x.Id == binding.ProfileId && x.Sha256 == binding.ProfileSha256))
            throw Refuse("qualification_definition_mismatch", "Qualification differs from its exact trusted definition.");
    }

    private void RequireModel(OperationModelPackagePin model, ValidatedRuntimeQualification value)
    {
        var binding = value.Configuration;
        if (value.OwnerGenerationId.Length == 0 || binding.WorkerInstallationId != installationId || model.ModelId != binding.ModelId ||
            model.PackageId != binding.PackageId || model.PackageVersion != binding.PackageVersion || model.PackageSha256 != binding.PackageSha256 ||
            model.ManifestSha256 != value.ModelManifestSha256 || !model.Runtimes.Any(x => x.RuntimeId == binding.RuntimeId &&
                x.RuntimeVersion == binding.RuntimeVersion && x.RuntimeSha256 == binding.RuntimeSha256 &&
                x.Profile.Id == binding.ProfileId && x.Profile.Sha256 == binding.ProfileSha256))
            throw Refuse("qualification_package_mismatch", "Installed package/manifest/runtime/profile pins changed.");
    }

    private OperationModelPackagePin Installed(string id)
    {
        var value = installedModel(id) ?? throw Refuse("model_unavailable", "Installed operation model is unavailable.");
        if (value.ModelId != id || value.WorkerInstallationId != installationId || value.Runtimes is null || value.Runtimes.Count is < 1 or > 64)
            throw new InvalidDataException("Installed model projection is invalid.");
        Id(value.PackageId); Id(value.PackageVersion); Digest(value.PackageSha256); Digest(value.ManifestSha256);
        var runtimes = value.Runtimes.Select(x =>
        {
            Id(x.RuntimeId); Id(x.RuntimeVersion); Digest(x.RuntimeSha256);
            ModelOperationContract.Validate(x.Profile);
            return x with { Profile = x.Profile with { Operations = Array.AsReadOnly(x.Profile.Operations.ToArray()) } };
        }).ToArray();
        return value with { Runtimes = Array.AsReadOnly(runtimes) };
    }

    private Entry Required(RegisteredRuntimeDefinition registration)
    {
        if (registration is null || !ReferenceEquals(registration.Registry, this))
            throw new ArgumentException("Registration belongs to another registry.");
        return registration.Value;
    }

    private ValidatedRuntimeQualification Freeze(ValidatedRuntimeQualification value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Id(value.Id); Id(value.OwnerGenerationId);
        Digest(value.ModelManifestSha256); Digest(value.TopologySha256); Digest(value.EvidenceSha256);
        if (!Enum.IsDefined(value.Evidence) || value.MeasuredAt == default || value.MeasuredAt > DateTimeOffset.UtcNow ||
            value.OptionSha256 is null || value.OptionSha256.Count is < 1 or > 64 ||
            value.MinimumDeviceBytes <= 0 || value.PromisedBytes <= 0 || value.PromisedBytes > 1L << 40 ||
            value.ActiveOperationAdditionalBytes < 0 || value.ActiveOperationAdditionalBytes >= value.PromisedBytes)
            throw new ArgumentException("Invalid bounded measured qualification.");
        foreach (var option in value.OptionSha256) Digest(option);
        return value with { Configuration = ModelOperationContract.Freeze(value.Configuration),
            OptionSha256 = Array.AsReadOnly(value.OptionSha256.Distinct(StringComparer.Ordinal).ToArray()) };
    }

    internal static string OptionDigest(ModelOperationOptions options)
    {
        ModelOperationContract.Validate(options);
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(options, ModelOperationContract.Json)));
    }
    private static void Digest(string value)
    { if (value is null || value.Length != 64 || value.Any(x => !char.IsAsciiHexDigit(x) || char.IsUpper(x))) throw new ArgumentException("Exact lowercase SHA-256 required."); }
    private static void Id(string value)
    { if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl)) throw new ArgumentException("Bounded host identity required."); }
    private static ModelOperationAdmissionException Refuse(string code, string message) => new(code, message);
}
