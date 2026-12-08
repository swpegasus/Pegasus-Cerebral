using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Client;
using Cerebral.Core;
using Cerebral.Desktop;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Integrator;

internal sealed record FeaturePackageTarget(string Id, string ArchiveSha256, string? ServiceVersion,
    string? ServiceFingerprint, string? DesktopVersion, string? DesktopFingerprint);
internal sealed record FeaturePackageOperation(int Version, string OperationId, long Revision,
    string OwnerKey, FeaturePackageTarget Target, string State, long? ServiceRevision = null,
    string? ServiceGeneration = null, string? UncertainFrom = null, string? PreviousOperationId = null);

/// <summary>Private operation evidence, not authority or an automatic recovery command.
/// One exact owner/component record is retained; uncertain effects cannot be overwritten.</summary>
internal sealed class FeaturePackageOperationStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(CerebralJson.Options)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 12
    };
    private readonly string directory;
    private readonly string path;
    private FileStream? lease;
    private FeaturePackageOperation? current;
    internal FeaturePackageOperation? Current => current;

    internal FeaturePackageOperationStore(string userDataDirectory, string ownerKey, string id)
    {
        directory = Path.Combine(Path.GetFullPath(userDataDirectory), "ComponentUpdates");
        path = Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ownerKey + "\0" + id))) + ".json");
        current = Read();
    }

    private FeaturePackageOperation? Read()
    {
        ScopedFilePolicy.RejectLinks(path);
        FileStream opened;
        try { opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using var input = opened;
        if (input.Length is < 2 or > 32_768) throw new InvalidDataException("Component operation evidence is invalid or oversized.");
        using var document = JsonDocument.Parse(input, new() { MaxDepth = 12 });
        void Unique(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != element.EnumerateObject().Count())
                    throw new InvalidDataException("Component operation evidence contains duplicate members.");
                foreach (var member in element.EnumerateObject()) Unique(member.Value);
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var member in element.EnumerateArray()) Unique(member);
        }
        Unique(document.RootElement);
        var value = document.RootElement.Deserialize<FeaturePackageOperation>(Json)
            ?? throw new InvalidDataException("Component operation evidence is empty.");
        if (value.Version != 1 || !Guid.TryParseExact(value.OperationId, "N", out _) || value.Revision < 1 ||
            value.OwnerKey.Length != 64 || value.Target.ArchiveSha256.Length != 64 ||
            value.State is not ("prepared" or "stageDispatched" or "serviceStaged" or "activateDispatched" or
                "waitingForRestart" or "desktopDispatched" or "completed" or "uncertain"))
            throw new InvalidDataException("Component operation evidence has an unsupported identity or state.");
        return value;
    }

    internal void Acquire(long expectedRevision)
    {
        if (lease is not null) throw new InvalidOperationException("The component operation already has a writer.");
        ScopedFilePolicy.RejectLinks(directory);
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, "component-updates.lock");
        ScopedFilePolicy.RejectLinks(lockPath);
        lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            current = Read();
            if ((current?.Revision ?? 0) != expectedRevision)
                throw new InvalidOperationException("The component operation changed during review. Review it again.");
        }
        catch { lease.Dispose(); lease = null; throw; }
    }

    internal void Save(FeaturePackageOperation next)
    {
        if (lease is null) throw new InvalidOperationException("Component operation evidence requires its live writer.");
        var actual = Read();
        if (actual != current || next.Revision != (current?.Revision ?? 0) + 1)
            throw new InvalidOperationException("The component operation revision changed; no effect was repeated.");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, next, Json);
            File.Move(temporary, path, true);
            current = next;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Dispose() { lease?.Dispose(); lease = null; }
}

/// <summary>Reserves bounded custody of the actual prepared source before any effect.
/// An unsettled owner remains strongly rooted with its read-only handles until process exit.
/// Process exit closes those handles; it never invokes source deletion or automatic replay.</summary>
internal sealed class FeaturePreparedSourceLifetime : IDisposable
{
    private const int MaximumOwners = 4;
    private static readonly object Gate = new();
    private static readonly HashSet<FeaturePreparedSourceLifetime> Owners = [];
    private readonly PreparedCerebralFeaturePackage source;
    private bool retained;
    private bool disposed;

    private FeaturePreparedSourceLifetime(PreparedCerebralFeaturePackage source) => this.source = source;

    internal static FeaturePreparedSourceLifetime Reserve(PreparedCerebralFeaturePackage source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (Gate)
        {
            if (Owners.Count >= MaximumOwners)
                throw new InvalidOperationException("Unsettled component source capacity is full. Inspect the retained operations and close Configuration normally before another component operation.");
            var owner = new FeaturePreparedSourceLifetime(source);
            Owners.Add(owner);
            return owner;
        }
    }

    internal void RetainUncertain()
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            retained = true;
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            if (retained) return;
            Owners.Remove(this);
        }
        source.Dispose();
    }
}

internal sealed record FeatureServiceMutationReceipt(string Id, long Revision, string Version, string Generation)
{
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "id", "revision", "desiredActive", "desiredVersion", "desiredGeneration", "stagedVersion", "stagedGeneration",
        "observedLoaded", "observedVersion", "observedGeneration", "activeRuns", "restartRequired", "state", "error", "workflowSettings"
    };

    internal static FeatureServiceMutationReceipt Read(JsonElement value, string id, string version, long expectedRevision,
        bool selecting, string? expectedGeneration = null)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The service mutation acknowledgment is not an object.");
        var properties = value.EnumerateObject().ToArray();
        if (properties.Select(property => property.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != properties.Length ||
            properties.Any(property => !Fields.Contains(property.Name)))
            throw new InvalidDataException("The service mutation acknowledgment contains ambiguous fields.");
        string Text(string name, int maximum)
        {
            if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { Length: > 0 } result || result.Length > maximum || result.Any(char.IsControl))
                throw new InvalidDataException("The service mutation acknowledgment has invalid identity fields.");
            return result;
        }
        bool Boolean(string name)
        {
            if (!value.TryGetProperty(name, out var item) || item.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("The service mutation acknowledgment has invalid state fields.");
            return item.GetBoolean();
        }
        var actualId = Text("id", 100);
        if (!value.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt64(out var actualRevision) ||
            expectedRevision == long.MaxValue || actualRevision != expectedRevision + 1 || actualId != id)
            throw new InvalidDataException("The original service mutation acknowledgment does not match its request.");
        _ = Boolean("observedLoaded"); _ = Boolean("restartRequired");
        if (!value.TryGetProperty("activeRuns", out var active) || active.ValueKind != JsonValueKind.Number || !active.TryGetInt32(out var activeRuns) || activeRuns < 0)
            throw new InvalidDataException("The service mutation acknowledgment has invalid pin counts.");
        var desiredActive = Boolean("desiredActive");
        var state = Text("state", 64);
        var actualVersion = Text(selecting ? "desiredVersion" : "stagedVersion", 128);
        var generation = Text(selecting ? "desiredGeneration" : "stagedGeneration", 160);
        if (actualVersion != version || generation.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')) ||
            (selecting && (!desiredActive || expectedGeneration is null || generation != expectedGeneration ||
                state is not ("active" or "restart_required"))) || !selecting && state != "staged")
            throw new InvalidDataException("The original service mutation acknowledgment has a different version or generation.");
        return new(actualId, actualRevision, actualVersion, generation);
    }
}

internal interface IFeaturePackageUpdateActions
{
    Task RequireCurrentAsync();
    Task<ServiceComponentPackageReview> ReviewServiceAsync();
    Task<ServiceComponentPackageReview> StageServiceAsync(long expectedRevision, string expectedFingerprint);
    Task<ServiceComponentPackageReview> SelectServiceAsync(long expectedRevision, string expectedFingerprint, string expectedGeneration);
    Task ApplyDesktopAsync();
    void RetainUncertainSource();
}

/// <summary>Fixed two-step component ordering used by the UI and controlled callback checks.
/// Action implementations retain actual source/owner objects; data records cannot authorize them.</summary>
internal static class FeaturePackageStepCoordinator
{
    /// <summary>Shared read-only reopen path, deliberately before any new-version/effect gate.
    /// It reports the retained original outcome; it cannot authorize or recover an effect.</summary>
    internal static string? DescribeRetainedOutcome(FeaturePackageOperation? operation, FeaturePackageTarget target, string ownerKey)
    {
        if (operation is not null && operation.State != "completed" &&
            (operation.OwnerKey != ownerKey || operation.Target != target))
            throw new InvalidOperationException("A pending component operation belongs to different source bytes or owner. Inspect it; no effect is replayed.");
        if (operation is { State: "stageDispatched" or "activateDispatched" or "desktopDispatched" or "uncertain" })
            return "The original component effect is uncertain. Saved state: " + operation.State +
                (operation.UncertainFrom is null ? "." : " (from " + operation.UncertainFrom + ").") +
                " Inspect its retained evidence; no effect will be replayed.";
        if (operation is { State: "completed" } && operation.OwnerKey == ownerKey && operation.Target == target)
            return "This exact component operation is already recorded complete; no action was repeated.";
        return null;
    }

    internal static async Task<string> AdvanceAsync(FeaturePackageOperationStore store, FeaturePackageTarget target,
        string ownerKey, IFeaturePackageUpdateActions actions)
    {
        var operation = store.Current;
        if (DescribeRetainedOutcome(operation, target, ownerKey) is { } retainedOutcome)
        {
            if (operation!.State != "completed") throw new InvalidOperationException(retainedOutcome);
            return retainedOutcome;
        }
        if (operation is null || operation.State == "completed")
        {
            var previous = operation;
            operation = new(1, Guid.NewGuid().ToString("N"), (previous?.Revision ?? 0) + 1,
                ownerKey, target, "prepared", PreviousOperationId: previous?.OperationId);
            store.Save(operation);
        }

        void Save(string state, long? revision = null, string? generation = null)
        {
            var priorOperation = operation ?? throw new InvalidOperationException("Component operation evidence is unavailable.");
            operation = priorOperation with { Revision = priorOperation.Revision + 1, State = state,
                ServiceRevision = revision ?? priorOperation.ServiceRevision,
                ServiceGeneration = generation ?? priorOperation.ServiceGeneration, UncertainFrom = null };
            store.Save(operation);
        }
        async Task<ServiceComponentPackageReview> Review()
        {
            await actions.RequireCurrentAsync();
            var value = await actions.ReviewServiceAsync();
            if (value.Contract != ServiceComponentPackageReview.CurrentContract || value.Id != target.Id ||
                value.CandidateVersion != target.ServiceVersion || value.CandidateFingerprint != target.ServiceFingerprint ||
                !value.CanSelect || value.RepositoryMode != "installed-user-overlay")
                throw new InvalidOperationException("The service component source or admitted owner mode changed.");
            return value;
        }
        bool Observed(ServiceComponentSelection value) =>
            value.DesiredActive && value.ObservedLoaded && !value.RestartRequired &&
            value.DesiredVersion == target.ServiceVersion && value.ObservedVersion == target.ServiceVersion &&
            value.DesiredGeneration == operation!.ServiceGeneration && value.ObservedGeneration == operation.ServiceGeneration &&
            value.Revision == operation.ServiceRevision && value.DesiredCurrentFingerprint == target.ServiceFingerprint &&
            (value.ObservedPreloadFingerprint is null || value.ObservedPreloadFingerprint == target.ServiceFingerprint);
        try
        {
            if (target.ServiceVersion is not null)
            {
                var review = await Review();
                if (operation!.State == "prepared")
                {
                    Save("stageDispatched");
                    review = await actions.StageServiceAsync(review.Selection.Revision, target.ServiceFingerprint!);
                    if (review.Id != target.Id || review.Selection.StagedVersion != target.ServiceVersion ||
                        review.Selection.StagedCurrentFingerprint != target.ServiceFingerprint || review.Selection.StagedGeneration is null)
                        throw new InvalidDataException("The staged service result is unconfirmed.");
                    Save("serviceStaged", review.Selection.Revision, review.Selection.StagedGeneration);
                }
                if (operation!.State == "serviceStaged")
                {
                    review = await Review();
                    if (review.Selection.Revision != operation.ServiceRevision ||
                        review.Selection.StagedGeneration != operation.ServiceGeneration ||
                        review.Selection.StagedVersion != target.ServiceVersion ||
                        review.Selection.StagedCurrentFingerprint != target.ServiceFingerprint)
                        throw new InvalidOperationException("The acknowledged service candidate changed before selection.");
                    if (review.Selection.ActiveRuns != 0)
                        return "The service candidate is staged. Existing work still pins it; review this same package after that work finishes. Desktop is unchanged.";
                    Save("activateDispatched");
                    review = await actions.SelectServiceAsync(review.Selection.Revision, target.ServiceFingerprint!, operation.ServiceGeneration!);
                    if (!review.Selection.DesiredActive || review.Selection.DesiredVersion != target.ServiceVersion ||
                        review.Selection.DesiredGeneration != operation.ServiceGeneration ||
                        review.Selection.DesiredCurrentFingerprint != target.ServiceFingerprint)
                        throw new InvalidDataException("The selected service result is unconfirmed.");
                    Save("waitingForRestart", review.Selection.Revision, review.Selection.DesiredGeneration);
                    return "The service generation is selected; Desktop is unchanged. Restart the Worker normally, then open this exact package again for the next review. No restart was requested.";
                }
                review = await Review();
                if (!Observed(review.Selection))
                    return "The exact selected service generation is not yet observed. Desktop is unchanged; restart normally or inspect the original component state.";
            }
            if (target.DesktopVersion is not null)
            {
                await actions.RequireCurrentAsync();
                Save("desktopDispatched");
                await actions.ApplyDesktopAsync();
                await actions.RequireCurrentAsync();
                if (target.ServiceVersion is not null && !Observed((await Review()).Selection))
                    throw new InvalidOperationException("The service selection changed during Desktop publication; inspect the retained partial outcome.");
            }
            Save("completed");
            return "The reviewed component operation is complete. New Desktop installs remain disabled; existing enablement is preserved.";
        }
        catch (Exception primary)
        {
            if (operation is { State: "stageDispatched" or "activateDispatched" or "desktopDispatched" })
            {
                var failures = new List<Exception> { primary };
                try { actions.RetainUncertainSource(); } catch (Exception retention) { failures.Add(retention); }
                var uncertain = operation with { Revision = operation.Revision + 1, State = "uncertain", UncertainFrom = operation.State };
                try { store.Save(uncertain); } catch (Exception persistence) { failures.Add(persistence); }
                if (failures.Count > 1)
                    throw new AggregateException("Component effect and uncertainty/source retention recording failed.", failures);
            }
            throw;
        }
    }
}

public sealed partial class IntegratorWindow
{
    private sealed record FeatureOwner(CerebralClient Client, long Epoch, InstalledUserWorkerBinding Enrollment,
        string InstallationId, string DatabaseDirectory, string DatabaseSelection, string Key);

    private async Task<FeatureOwner> CaptureFeatureOwnerAsync()
    {
        if (!ManagementProcess.UsesRegisteredInstallation || DesktopInstancePaths.Current.SourceLocal ||
            DesktopInstancePaths.Current.Portable || ExistingWorkerAttachment is not null || !IsConnected ||
            !Client.IsLocalPipe || ServiceConnection.Transport != "installed-user-pipe")
            throw new InvalidOperationException("The Feature service part is supported only by the ordinary enrolled desktop Worker. Protected service, source and portable updates retain their separate manual workflow; no machine code is copied.");
        InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
        using var identity = WindowsIdentity.GetCurrent();
        var enrollment = InstalledWorkerBindingStore.ReadRegisteredUser()
            ?? throw new UnauthorizedAccessException("The protected desktop Worker enrollment is unavailable.");
        if (enrollment.OwnerSid != identity.User?.Value ||
            !DatabaseLocations.SamePath(enrollment.DataDirectory, DesktopInstancePaths.Current.DataDirectory) ||
            !DatabaseLocations.SamePath(enrollment.WorkerExecutable, ManagementProcess.WorkerPath))
            throw new UnauthorizedAccessException("The Feature owner differs from the enrolled local Worker.");
        var client = Client; var epoch = queueConnectionEpoch;
        var health = await client.GetAsync<HostInfo>("health", cancellationToken: Lifetime.Token);
        if (!ReferenceEquals(Client, client) || epoch != queueConnectionEpoch || !IsConnected ||
            InstalledWorkerBindingStore.ReadRegisteredUser() != enrollment || !health.LocalRun ||
            health.Product != LocalWorkerProtocol.Product || health.Protocol != LocalWorkerProtocol.Version ||
            string.IsNullOrWhiteSpace(health.InstallationId) ||
            !DatabaseLocations.SamePath(health.DataDirectory, enrollment.DataDirectory))
            throw new UnauthorizedAccessException("The Feature Worker owner changed during review.");
        var database = DatabaseLocations.Resolve(enrollment.DataDirectory, enrollment.OwnerSid);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\0",
            "feature-owner-v1", enrollment.OwnerSid, enrollment.BindingId, health.InstallationId,
            Path.GetFullPath(enrollment.DataDirectory).ToUpperInvariant(), database.DatabaseDirectoryPath.ToUpperInvariant(),
            database.SelectionSha256, desktopCatalog.RootDirectory.ToUpperInvariant()))));
        return new(client, epoch, enrollment, health.InstallationId, database.DatabaseDirectoryPath, database.SelectionSha256, key);
    }

    private void RequireFeatureOwner(FeatureOwner owner)
    {
        if (!IsConnected || !ReferenceEquals(Client, owner.Client) || queueConnectionEpoch != owner.Epoch ||
            ServiceConnection.Transport != "installed-user-pipe" || InstalledWorkerBindingStore.ReadRegisteredUser() != owner.Enrollment)
            throw new InvalidOperationException("The reviewed Feature owner changed; no lifecycle effect was replayed.");
        var database = DatabaseLocations.Resolve(owner.Enrollment.DataDirectory, owner.Enrollment.OwnerSid);
        if (database.DatabaseDirectoryPath != owner.DatabaseDirectory || database.SelectionSha256 != owner.DatabaseSelection)
            throw new InvalidOperationException("The reviewed database selection changed; reopen the component for review.");
    }

    internal async Task ImportCerebralFeaturePackage(string path)
    {
        var prepared = await Task.Run(() => PreparedCerebralFeaturePackage.Prepare(path, Lifetime.Token), Lifetime.Token);
        FeaturePreparedSourceLifetime? sourceLifetime = null;
        Exception? primary = null;
        try
        {
            sourceLifetime = FeaturePreparedSourceLifetime.Reserve(prepared);
            await ReviewAndUpdateFeatureAsync(prepared, sourceLifetime);
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try { if (sourceLifetime is null) prepared.Dispose(); else sourceLifetime.Dispose(); }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Component operation and settled-source cleanup both failed.", primary, cleanup); }
        }
    }

    private async Task ReviewAndUpdateFeatureAsync(PreparedCerebralFeaturePackage prepared, FeaturePreparedSourceLifetime sourceLifetime)
    {
        FeatureOwner? owner = prepared.ServiceManifestPath is null ? null : await CaptureFeatureOwnerAsync();
        ServiceComponentPackageReview? service = null;
        if (owner is not null)
        {
            RequireFeatureOwner(owner);
            service = await owner.Client.GetAsync<ServiceComponentPackageReview>("service-packages.review",
                new { manifestPath = prepared.ServiceManifestPath, expectedId = prepared.Manifest.Id }, cancellationToken: Lifetime.Token);
            RequireFeatureOwner(owner);
            if (service.Contract != ServiceComponentPackageReview.CurrentContract ||
                service.CandidateFingerprint != prepared.ServiceFingerprint || service.Id != prepared.Manifest.Id)
                throw new InvalidOperationException(service.Selection.Error ?? "This service component cannot be selected in the current owner mode.");
        }
        var currentDesktop = desktopCatalog.List().SingleOrDefault(item => item.Id == prepared.Manifest.Id);
        var desktop = prepared.DesktopManifestPath is null ? null : NativeDesktopPluginPackage.InspectWithHostFacetRequirements(prepared.DesktopManifestPath);
        var reviewOwner = ConfigurationPluginOwner();
        var ownerKey = owner?.Key ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            "feature-desktop-owner-v1\0" + desktopCatalog.RootDirectory + "\0" + DesktopInstancePaths.Current.UserDataDirectory)));
        var target = new FeaturePackageTarget(prepared.Manifest.Id, prepared.ArchiveSha256,
            service?.CandidateVersion, prepared.ServiceFingerprint, desktop?.Version, prepared.DesktopFingerprint);
        using var operations = new FeaturePackageOperationStore(DesktopInstancePaths.Current.UserDataDirectory, ownerKey, target.Id);
        if (FeaturePackageStepCoordinator.DescribeRetainedOutcome(operations.Current, target, ownerKey) is { } retainedOutcome)
        {
            SetStatus(retainedOutcome);
            Ui.ShowText(this, "Component package — retained outcome", retainedOutcome);
            return;
        }
        if (service is { CanSelect: false })
            throw new InvalidOperationException(service.Selection.Error ?? "This service component cannot be selected in the current owner mode.");
        if (currentDesktop is not null && desktop is not null &&
            (!Version.TryParse(currentDesktop.Version, out var prior) || !Version.TryParse(desktop.Version, out var candidate) || candidate <= prior))
            throw new InvalidOperationException("The Feature Desktop part must be newer than the currently installed version.");
        var revision = operations.Current?.Revision ?? 0;
        var serviceText = service is null ? "Service part: none." :
            $"Service: {service.CandidateVersion}\nCurrent desired/observed: {service.Selection.DesiredVersion ?? "none"} / {service.Selection.ObservedVersion ?? "none"}\nActive durable pins: {service.Selection.ActiveRuns}\nFirst approval stages and selects service only. Desktop waits for a later explicit review after normal Worker restart.";
        var desktopText = desktop is null ? "Desktop part: none." :
            $"Desktop: {currentDesktop?.Version ?? "not installed"} → {desktop.Version}. " +
            (currentDesktop is null ? "New installation is disabled." : $"Enablement remains {(currentDesktop.Enabled ? "enabled" : "disabled")}.");
        if (!Confirm($"Review component {prepared.Manifest.Name}\nID: {target.Id}\nArchive SHA-256: {target.ArchiveSha256}\n\n{serviceText}\n\n{desktopText}\n\nSaved operation: {operations.Current?.State ?? "none"}\nNo automatic restart, replay, resource/preset import or machine-code update.\n\n{DesktopPluginCatalog.NativeTrustNotice}")) return;
        if (reviewOwner != ConfigurationPluginOwner()) throw new InvalidOperationException("The Configuration owner changed during component review.");
        prepared.RequireCurrent();
        if (owner is not null) RequireFeatureOwner(owner);
        operations.Acquire(revision);
        var actions = new FeatureUpdateActions(this, prepared, sourceLifetime, owner, reviewOwner, currentDesktop, service?.CandidateVersion);
        var outcome = await FeaturePackageStepCoordinator.AdvanceAsync(operations, target, ownerKey, actions);
        RefreshDesktopPluginCatalog();
        SetStatus(outcome);
        Ui.ShowText(this, "Component package", outcome);
    }

    private sealed class FeatureUpdateActions(IntegratorWindow window, PreparedCerebralFeaturePackage prepared, FeaturePreparedSourceLifetime sourceLifetime,
        FeatureOwner? owner, ConfigurationPluginOwnerState reviewOwner, DesktopPluginInfo? desktopBefore, string? serviceVersion) : IFeaturePackageUpdateActions
    {
        public void RetainUncertainSource() => sourceLifetime.RetainUncertain();

        public Task RequireCurrentAsync()
        {
            window.Lifetime.Token.ThrowIfCancellationRequested();
            prepared.RequireCurrent();
            if (window.ConfigurationPluginOwner() != reviewOwner) throw new InvalidOperationException("The Configuration owner changed.");
            if (owner is not null) window.RequireFeatureOwner(owner);
            return Task.CompletedTask;
        }

        public async Task<ServiceComponentPackageReview> ReviewServiceAsync()
        {
            await RequireCurrentAsync();
            var captured = owner ?? throw new InvalidOperationException("The service owner is unavailable.");
            var result = await captured.Client.GetAsync<ServiceComponentPackageReview>("service-packages.review",
                new { manifestPath = prepared.ServiceManifestPath, expectedId = prepared.Manifest.Id }, cancellationToken: window.Lifetime.Token);
            await RequireCurrentAsync();
            if (result.CandidateFingerprint != prepared.ServiceFingerprint)
                throw new IOException("Worker review differs from the actual retained Feature bytes.");
            return result;
        }

        public async Task<ServiceComponentPackageReview> StageServiceAsync(long expectedRevision, string expectedFingerprint)
        {
            await RequireCurrentAsync();
            var captured = owner ?? throw new InvalidOperationException("The service owner is unavailable.");
            var response = await captured.Client.GetAsync<JsonElement>("service-packages.stage", new
            {
                manifestPath = prepared.ServiceManifestPath, expectedRevision, expectedId = prepared.Manifest.Id, expectedFingerprint
            }, cancellationToken: window.Lifetime.Token);
            var sourceReview = serviceVersion ?? throw new InvalidOperationException("The reviewed service version is unavailable.");
            var acknowledged = FeatureServiceMutationReceipt.Read(response, prepared.Manifest.Id, sourceReview, expectedRevision, selecting: false);
            var current = await ReviewServiceAsync();
            if (current.Selection.Revision != acknowledged.Revision || current.Selection.StagedVersion != acknowledged.Version ||
                current.Selection.StagedGeneration != acknowledged.Generation || current.Selection.StagedCurrentFingerprint != expectedFingerprint)
                throw new InvalidDataException("The original staged acknowledgment no longer matches the current selection.");
            return current;
        }

        public async Task<ServiceComponentPackageReview> SelectServiceAsync(long expectedRevision, string expectedFingerprint, string expectedGeneration)
        {
            await RequireCurrentAsync();
            var captured = owner ?? throw new InvalidOperationException("The service owner is unavailable.");
            var response = await captured.Client.GetAsync<JsonElement>("service-packages.activate",
                new { id = prepared.Manifest.Id, expectedRevision, expectedFingerprint }, cancellationToken: window.Lifetime.Token);
            var acknowledged = FeatureServiceMutationReceipt.Read(response, prepared.Manifest.Id, serviceVersion ?? throw new InvalidOperationException("The reviewed service version is unavailable."), expectedRevision,
                selecting: true, expectedGeneration);
            var current = await ReviewServiceAsync();
            if (current.Selection.Revision != acknowledged.Revision || current.Selection.DesiredVersion != acknowledged.Version ||
                current.Selection.DesiredGeneration != acknowledged.Generation || current.Selection.DesiredCurrentFingerprint != expectedFingerprint)
                throw new InvalidDataException("The original selected acknowledgment no longer matches the current selection.");
            return current;
        }

        public async Task ApplyDesktopAsync()
        {
            await RequireCurrentAsync();
            var manifest = prepared.DesktopManifestPath ?? throw new InvalidOperationException("The Feature has no Desktop part.");
            if (window.desktopCatalog.List().SingleOrDefault(item => item.Id == prepared.Manifest.Id) != desktopBefore)
                throw new InvalidOperationException("The Desktop selection changed during review.");
            if (desktopBefore is null)
            {
                window.desktopCatalog.Install(manifest, prepared.DesktopFingerprint);
                if (!window.ReloadConfigurationDesktopPlugins())
                    throw new InvalidOperationException("Desktop is saved disabled, but Configuration refresh needs attention.");
            }
            else
            {
                window.EnsureConfigurationDesktopPluginOwner();
                var runtime = window.configurationPlugins ?? throw new InvalidOperationException("The Configuration plugin runtime is unavailable.");
                var runtimeOwner = window.configurationPluginOwner;
                await runtime.UpdateReviewedAsync(manifest, prepared.DesktopFingerprint, false,
                    () => ReferenceEquals(window.configurationPlugins, runtime) && ReferenceEquals(window.configurationPluginOwner, runtimeOwner) &&
                        runtimeOwner?.MatchesOwner() == true && window.ConfigurationPluginOwner() == reviewOwner,
                    window.MountConfigurationDesktopPlugins, window.Lifetime.Token);
            }
        }
    }
}


/// <summary>Controlled callbacks exercise the actual coordinator and retained operation file.
/// These are not authenticated Worker, plugin, restart or deployment evidence.</summary>
internal static class FeaturePackageOperationChecks
{
    internal static int Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "Cerebral-Feature-Operations-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        var owner = new string('a', 64);
        var target = new FeaturePackageTarget("fixture.component", new string('b', 64),
            "2.0.0", new string('c', 64), "2.0.0", new string('d', 64));
        Exception? primary = null;
        try
        {
            var actions = new ControlledActions(target);
            using (var first = new FeaturePackageOperationStore(root, owner, target.Id))
            {
                first.Acquire(0);
                await FeaturePackageStepCoordinator.AdvanceAsync(first, target, owner, actions);
                Check(actions.Stages == 1 && actions.Selects == 1 && actions.Desktop == 0 &&
                    first.Current?.State == "waitingForRestart", "Service selection must leave Desktop untouched and retain restart evidence.");
            }
            actions.Observe(wrongGeneration: true);
            using (var wrongGeneration = new FeaturePackageOperationStore(root, owner, target.Id))
            {
                wrongGeneration.Acquire(wrongGeneration.Current!.Revision);
                await FeaturePackageStepCoordinator.AdvanceAsync(wrongGeneration, target, owner, actions);
                Check(actions.Desktop == 0 && wrongGeneration.Current?.State == "waitingForRestart",
                    "Same-version foreign observed generation cannot satisfy the retained operation.");
            }
            using (var changed = new FeaturePackageOperationStore(root, owner, target.Id))
            {
                changed.Acquire(changed.Current!.Revision);
                var originalCalls = actions.Reviews;
                var ownerRefused = false;
                try { await FeaturePackageStepCoordinator.AdvanceAsync(changed, target, new string('e', 64), actions); }
                catch (InvalidOperationException error) when (error.Message.Contains("different source bytes or owner"))
                { ownerRefused = true; }
                Check(ownerRefused && actions.Reviews == originalCalls, "A changed owner must refuse before another service call.");
                var archiveRefused = false;
                try { await FeaturePackageStepCoordinator.AdvanceAsync(changed, target with { ArchiveSha256 = new string('f', 64) }, owner, actions); }
                catch (InvalidOperationException error) when (error.Message.Contains("different source bytes or owner"))
                { archiveRefused = true; }
                Check(archiveRefused && actions.Reviews == originalCalls, "A changed archive must refuse before another service call.");
            }
            actions.Observe(wrongGeneration: false);
            using (var second = new FeaturePackageOperationStore(root, owner, target.Id))
            {
                second.Acquire(second.Current!.Revision);
                await FeaturePackageStepCoordinator.AdvanceAsync(second, target, owner, actions);
                Check(actions.Desktop == 1 && actions.Stages == 1 && actions.Selects == 1 && second.Current?.State == "completed",
                    "A reopened exact operation may publish Desktop only after the exact service generation is observed.");
                var completedCalls = (actions.Stages, actions.Selects, actions.Desktop, actions.Reviews);
                var completedDescription = FeaturePackageStepCoordinator.DescribeRetainedOutcome(second.Current, target, owner);
                Check(completedDescription?.Contains("already recorded complete", StringComparison.Ordinal) == true &&
                    completedCalls == (actions.Stages, actions.Selects, actions.Desktop, actions.Reviews),
                    "The UI's called reopen helper describes completion before any new Desktop-version or action gate.");
                await FeaturePackageStepCoordinator.AdvanceAsync(second, target, owner, actions);
                Check(actions.Desktop == 1 && actions.Stages == 1 && actions.Selects == 1, "A completed operation cannot replay.");
            }
            foreach (var uncertainPhase in new[] { "stage", "select" })
            {
                PreparedCerebralFeaturePackage? actualSource = null;
                FeaturePreparedSourceLifetime? sourceLifetime = null;
                try
                {
                    var uncertainTarget = target with { Id = "fixture." + uncertainPhase };
                    if (uncertainPhase == "stage")
                    {
                        var archivePath = Path.Combine(root, "actual-source" + ComponentPackageInbox.FeatureExtension);
                        using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
                        {
                            void Entry(string name, string text)
                            {
                                using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
                                writer.Write(text);
                            }
                            Entry("feature.json", JsonSerializer.Serialize(new
                            {
                                contract = "pegasus.cerebral.installer-feature", schemaVersion = 1, id = uncertainTarget.Id,
                                name = "Controlled source custody", version = "2.0.0", surfaces = new[] { "Plugins/Service" }
                            }));
                            Entry("Plugins/Service/" + uncertainTarget.Id + "/service-plugin.json", "{}");
                        }
                        actualSource = PreparedCerebralFeaturePackage.Prepare(archivePath);
                        sourceLifetime = FeaturePreparedSourceLifetime.Reserve(actualSource);
                        uncertainTarget = uncertainTarget with
                        {
                            ArchiveSha256 = actualSource.ArchiveSha256,
                            ServiceFingerprint = actualSource.ServiceFingerprint
                        };
                    }
                    var uncertain = new ControlledActions(uncertainTarget) { ThrowAt = uncertainPhase, SourceLifetime = sourceLifetime };
                    using (var first = new FeaturePackageOperationStore(root, owner, uncertainTarget.Id))
                    {
                        first.Acquire(0);
                        var refused = false;
                        try { await FeaturePackageStepCoordinator.AdvanceAsync(first, uncertainTarget, owner, uncertain); }
                        catch (IOException error) when (error.Message == "controlled unknown") { refused = true; }
                        Check(refused && first.Current?.State == "uncertain" && uncertain.Desktop == 0 && uncertain.SourceRetained,
                            "Lost stage/select outcomes must retain uncertainty and source custody without Desktop publication.");
                    }
                    if (actualSource is not null)
                    {
                        sourceLifetime!.Dispose(); // Actual retained owner must survive the normal UI cleanup path.
                        actualSource.RequireCurrent();
                        var writeRefused = false;
                        try { using var attemptedWrite = File.OpenWrite(actualSource.ServiceManifestPath!); }
                        catch (IOException) { writeRefused = true; }
                        Check(writeRefused && File.Exists(actualSource.ServiceManifestPath),
                            "Unknown-stage callback keeps the actual prepared source and its read-only file custody alive.");
                    }
                    using var restored = new FeaturePackageOperationStore(root, owner, uncertainTarget.Id);
                    restored.Acquire(restored.Current!.Revision);
                    var priorCalls = (uncertain.Stages, uncertain.Selects, uncertain.Reviews);
                    var uncertainDescription = FeaturePackageStepCoordinator.DescribeRetainedOutcome(restored.Current, uncertainTarget, owner);
                    Check(uncertainDescription?.Contains("uncertain", StringComparison.Ordinal) == true &&
                        priorCalls == (uncertain.Stages, uncertain.Selects, uncertain.Reviews),
                        "The UI's called reopen helper exposes the original unknown outcome without any action.");
                    var replayRefused = false;
                    try { await FeaturePackageStepCoordinator.AdvanceAsync(restored, uncertainTarget, owner, uncertain); }
                    catch (InvalidOperationException error) when (error.Message.Contains("uncertain")) { replayRefused = true; }
                    Check(replayRefused && priorCalls == (uncertain.Stages, uncertain.Selects, uncertain.Reviews),
                        "Restored unknown operations must refuse without any automatic service replay.");
                }
                finally
                {
                    sourceLifetime?.Dispose();
                    // This controlled callback never dispatched a backend effect. Only this
                    // fixture can settle its own source and remove its task-owned scratch.
                    actualSource?.Dispose();
                }
            }
            var invalidStateId = "fixture.invalid-state";
            var invalidStatePath = Path.Combine(root, "ComponentUpdates",
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(owner + "\0" + invalidStateId))) + ".json");
            File.WriteAllText(invalidStatePath, "{ ");
            var invalidStateRefused = false;
            try { using var invalidState = new FeaturePackageOperationStore(root, owner, invalidStateId); }
            catch (JsonException) { invalidStateRefused = true; }
            Check(invalidStateRefused && File.ReadAllText(invalidStatePath) == "{ ",
                "Malformed existing operation evidence is refused and remains unchanged, never treated as absent.");
            JsonElement Receipt(string id, long revision, string version, string generation) => CerebralJson.Element(new
            {
                id, revision, desiredActive = false, stagedVersion = version, stagedGeneration = generation,
                observedLoaded = false, activeRuns = 0, restartRequired = false, state = "staged"
            });
            var generation = Guid.NewGuid().ToString("N");
            var acknowledgment = FeatureServiceMutationReceipt.Read(Receipt(target.Id, 1, target.ServiceVersion!, generation),
                target.Id, target.ServiceVersion!, 0, false);
            Check(acknowledgment.Generation == generation, "The actual acknowledgment parser must retain its original generation.");
            foreach (var invalid in new[] { Receipt("fixture.other", 1, target.ServiceVersion!, generation),
                Receipt(target.Id, 2, target.ServiceVersion!, generation), Receipt(target.Id, 1, "3.0.0", generation) })
            {
                var refused = false;
                try { FeatureServiceMutationReceipt.Read(invalid, target.Id, target.ServiceVersion!, 0, false); }
                catch (InvalidDataException) { refused = true; }
                Check(refused, "A different original mutation acknowledgment cannot be relabeled as the reviewed request.");
            }
            return checks;
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try
            {
                if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                    throw new IOException("Component fixture cleanup escaped its exact temporary parent.");
                ScopedFilePolicy.RejectLinks(root);
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch (Exception cleanup)
            {
                if (primary is not null) throw new AggregateException("Component checks and cleanup both failed.", primary, cleanup);
                throw;
            }
        }
    }

    private sealed class ControlledActions(FeaturePackageTarget target) : IFeaturePackageUpdateActions
    {
        internal int Stages, Selects, Desktop, Reviews;
        internal string? ThrowAt;
        internal FeaturePreparedSourceLifetime? SourceLifetime;
        internal bool SourceRetained;
        public void RetainUncertainSource()
        {
            SourceLifetime?.RetainUncertain();
            SourceRetained = true;
        }
        private ServiceComponentSelection selection = new(0, false, null, null, null, null, null, null,
            false, null, null, null, 0, false, "inactive", null);
        public Task RequireCurrentAsync() => Task.CompletedTask;
        public Task<ServiceComponentPackageReview> ReviewServiceAsync()
        {
            Reviews++;
            return Task.FromResult(new ServiceComponentPackageReview(ServiceComponentPackageReview.CurrentContract,
                "installed-user-overlay", target.Id, "Controlled callback", target.ServiceVersion!, target.ServiceFingerprint!, true, selection));
        }
        public Task<ServiceComponentPackageReview> StageServiceAsync(long revision, string fingerprint)
        {
            Stages++;
            if (ThrowAt == "stage") throw new IOException("controlled unknown");
            selection = selection with { Revision = revision + 1, StagedVersion = target.ServiceVersion,
                StagedGeneration = Guid.NewGuid().ToString("N"), StagedCurrentFingerprint = fingerprint, State = "staged" };
            return ReviewServiceAsync();
        }
        public Task<ServiceComponentPackageReview> SelectServiceAsync(long revision, string fingerprint, string expectedGeneration)
        {
            Selects++;
            if (ThrowAt == "select") throw new IOException("controlled unknown");
            selection = selection with { Revision = revision + 1, DesiredActive = true, DesiredVersion = target.ServiceVersion,
                DesiredGeneration = expectedGeneration, DesiredCurrentFingerprint = fingerprint,
                StagedVersion = null, StagedGeneration = null, StagedCurrentFingerprint = null,
                RestartRequired = true, State = "restart_required" };
            return ReviewServiceAsync();
        }
        internal void Observe(bool wrongGeneration)
        {
            selection = selection with { ObservedLoaded = true, ObservedVersion = selection.DesiredVersion,
                ObservedGeneration = wrongGeneration ? Guid.NewGuid().ToString("N") : selection.DesiredGeneration,
                RestartRequired = false, State = "active" };
        }
        public Task ApplyDesktopAsync() { Desktop++; return Task.CompletedTask; }
    }
}
