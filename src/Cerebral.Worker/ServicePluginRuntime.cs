using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Collections.ObjectModel;
using Cerebral.Contracts.Routing;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Workflows;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;
using Cerebral.Engine.Workflows;
using Cerebral.Engine.Routing;
using Cerebral.Tools;

namespace Cerebral.Worker;

public sealed record ServicePluginStatus(string Id, string Name, string Version, bool Loaded,
    IReadOnlyList<string> Tools, IReadOnlyList<string> Commands, string? Error = null);

/// <summary>Host-frozen facts from one successfully published service package instance.</summary>
internal sealed record LoadedWorkflowPortableSettings(
    string PackageId, string PackageVersion, string LoadedGeneration,
    string PackageFingerprint, string SchemaFingerprint,
    ServicePluginPortableSettingsBinding Schema,
    IServiceWorkflowPortableSettingsValidator? Validator, string PackageDirectory);

/// <summary>Loads cross-platform service contributions without giving the Worker knowledge of their domains.</summary>
public sealed partial class ServicePluginRuntime : IDisposable
{
    public const string ManifestFileName = "service-plugin.json";
    private static readonly JsonSerializerOptions ContextDescriptorJson = new(CerebralJson.Options) { WriteIndented = false };
    private readonly List<LoadedPlugin> loaded = [];
    private readonly List<ServicePluginStatus> status = [];
    private readonly Dictionary<string, ServicePluginPackageBinding> bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> dependencyOutcomes = new(StringComparer.Ordinal);
    private readonly string programRepositoryRoot;
    private readonly string? fallbackRepository;
    private readonly string pluginDataRoot;
    private readonly EventHub pluginEvents;
    private readonly Dictionary<string, ServicePluginPortableSettingsBinding> portableSettingsSchemas = new(StringComparer.Ordinal);
    private Dictionary<string, IServiceCommandExtension> commands = new(StringComparer.Ordinal);
    private WorkerPluginFeatureAdmission? featureHost;
    private readonly HostOwnedDatabaseResources? databaseResources;
    internal WorkerHostFeatureCatalog? HostFeatureCatalog { get; }
    private readonly Dictionary<string, IReadOnlyList<WorkerPluginFeatureProvider>> featureProviders = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Id, string Version), WorkerPluginFeatureDefinition> featureDefinitions = new();

    internal void BindPluginFeatureHost(WorkerPluginFeatureAdmission host)
    {
        lock (contextContributionGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (featureHost is not null && !ReferenceEquals(featureHost, host))
                throw new InvalidOperationException("A different feature host cannot replace this runtime's binding.");
            featureHost = host;
        }
    }

    internal WorkerPluginFeatureProvider? FindFeatureProvider(PluginFeatureRequirementV1 requirement, out string code)
    {
        PluginFeatureContractV1.Validate(requirement);
        code = "unsupported-runtime";
        if (requirement.ProviderRuntime != "service") return null;
        lock (contextContributionGate)
        {
            code = "provider-unavailable";
            if (disposed || !featureProviders.TryGetValue(requirement.ProviderId, out var candidates)) return null;
            var range = new ServicePluginDependency { Id = requirement.ProviderId, ExactVersion = requirement.ExactVersion,
                MinimumVersion = requirement.MinimumVersion, MaximumVersionExclusive = requirement.MaximumVersionExclusive };
            var provider = candidates.SingleOrDefault(item => item.Declaration.Operation == requirement.Operation);
            code = provider is null ? "operation-incompatible" : !DependencyCompatible(range, provider.PackageVersion)
                ? "provider-version-incompatible" : !provider.Lifetime.IsCurrent ? "provider-retired" : "available";
            return code == "available" ? provider : null;
        }
    }


    internal WorkerPluginFeatureDefinition? FindFeatureDefinition(WorkflowDefinitionDescriptor descriptor)
    {
        lock (contextContributionGate)
            return !disposed && featureDefinitions.TryGetValue((descriptor.Id, descriptor.Version), out var source) &&
                source.Lifetime.IsCurrent &&
                JsonElement.DeepEquals(CerebralJson.Element(source.Descriptor), CerebralJson.Element(descriptor))
                ? source : null;
    }

    internal void RequireFeatureDefinitionCurrent(WorkerPluginFeatureDefinition source)
    {
        lock (contextContributionGate)
            if (disposed || !source.Lifetime.IsCurrent ||
                !featureDefinitions.TryGetValue((source.Descriptor.Id, source.Descriptor.Version), out var current) ||
                !ReferenceEquals(current, source) || !loaded.Any(item =>
                    ReferenceEquals(item.InstanceToken, source.InstanceToken) &&
                    item.PackageBinding.Id == source.PackageId && item.PackageBinding.Version == source.Version &&
                    (item.PackageBinding.Generation ?? "legacy") == source.Generation))
                throw new WorkflowCommandPreparationUnavailableException("The actual loaded feature definition is unavailable.");
        try
        {
            var selected = ServicePackageLifecycle.ObserveRepository(programRepositoryRoot, fallbackRepository,
                [source.PackageId]).Single();
            if (selected.Error is not null || selected.ObservationCode is not null ||
                selected.Generation != source.Generation ||
                !Path.GetFullPath(selected.Directory).Equals(source.Directory, ScopedFilePolicy.PathComparison) ||
                ServicePackageLifecycle.FingerprintPackage(source.Directory) != source.Fingerprint)
                throw new WorkflowCommandPreparationUnavailableException("The original definition selection or immutable content changed.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new WorkflowCommandPreparationUnavailableException("The original definition content cannot be verified."); }
    }

    internal IDisposable AcquireFeatureProvider(WorkerPluginFeatureProvider provider)
    {
        RequireFeatureProviderCurrent(provider);
        return provider.Lifetime.Acquire();
    }

    internal LocalWorkerFeatureRequirementStatus InspectFeatureRequirement(PluginFeatureRequirementV1 requirement)
    {
        if (requirement.ProviderRuntime == "host")
        {
            lock (contextContributionGate)
                if (disposed) return new(requirement.Key, false, "blocked");
            return HostFeatureCatalog?.Inspect(requirement) ?? new(requirement.Key, false, "unsupported");
        }
        var provider = FindFeatureProvider(requirement, out var reason);
        lock (contextContributionGate)
            if (disposed) return new(requirement.Key, false, "blocked");
        var code = reason switch
        {
            "available" => "available",
            "unsupported-runtime" => "unsupported",
            "operation-incompatible" or "provider-version-incompatible" => "incompatible",
            "provider-retired" => "blocked",
            _ => "unknown"
        };
        try
        {
            if (provider is not null) RequireFeatureProviderCurrent(provider);
            else if (reason == "provider-unavailable")
            {
                var observed = ServicePackageLifecycle.ObserveRepository(programRepositoryRoot, fallbackRepository,
                    [requirement.ProviderId]).SingleOrDefault();
                lock (contextContributionGate)
                    code = observed is null ? "missing" : observed.ObservationCode ??
                        (observed.Error is not null ? "unknown" : dependencyOutcomes.GetValueOrDefault(requirement.ProviderId, "unknown"));
                // A loaded package without this registered operation is incompatible, not ready.
                if (code == "available") code = "incompatible";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        { code = "unknown"; provider = null; }
        // The local wire admits only these fixed observation codes. No package exception, path or
        // internal admission diagnostic can become an availability message.
        if (code is not ("available" or "missing" or "disabled" or "incompatible" or "failed" or "blocked" or "unknown" or "unsupported"))
            code = "unknown";
        return new(requirement.Key, code == "available", code,
            code == "available" ? provider?.PackageVersion : null, code == "available" ? provider?.Generation : null);
    }

    internal void RequireFeatureProviderCurrent(WorkerPluginFeatureProvider provider)
    {
        lock (contextContributionGate)
            if (disposed || !provider.Lifetime.IsCurrent || !loaded.Any(item =>
                ReferenceEquals(item.InstanceToken, provider.InstanceToken) && item.PackageBinding.Version == provider.PackageVersion &&
                (item.PackageBinding.Generation ?? "legacy") == provider.Generation))
                throw new InvalidOperationException("The exact original feature provider instance is unavailable.");
        // Lifecycle/file observations stay outside Engine SQLite and never select or load a replacement.
        var selected = ServicePackageLifecycle.ObserveRepository(programRepositoryRoot, fallbackRepository, [provider.PackageId]).Single();
        if (selected.Error is not null || selected.ObservationCode is not null || selected.Generation != provider.Generation ||
            !Path.GetFullPath(selected.Directory).Equals(provider.PackageDirectory, ScopedFilePolicy.PathComparison) ||
            ServicePackageLifecycle.FingerprintPackage(provider.PackageDirectory) != provider.Fingerprint)
            throw new InvalidOperationException("The original feature package selection or immutable content changed.");
    }
    private readonly object contextContributionGate = new();
    private readonly List<ServiceWorkflowContextRegistration> contextContributions = [];
    internal IReadOnlyList<ServiceWorkflowContextRegistration> WorkflowContextContributions
    {
        get
        {
            lock (contextContributionGate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return Array.AsReadOnly(contextContributions.ToArray());
            }
        }
    }
    private bool disposed;
    private Task committedRootUserInputSettlement = Task.CompletedTask;
    internal ICommittedRootUserInputDeliveryGate CommittedRootUserInputGate => new CommittedRootUserInputRuntimeGate(this);
    internal bool HasCommittedRootUserInputObservers
    {
        get
        {
            lock (contextContributionGate) return !disposed && loaded.Any(item =>
                item.Plugin is IServiceCommittedRootUserInputObserver &&
                bindings.TryGetValue(item.Host.PluginId, out var current) && IsCurrentLoadedPlugin(item, current));
        }
    }
    internal Task CommittedRootUserInputSettlement
    {
        get { lock (contextContributionGate) return committedRootUserInputSettlement; }
    }
    private readonly Func<string, string, IPluginSettingsPolicy?, IScopedPluginSettings>? settingsFactory;
    private readonly Dictionary<string, SettingsPolicyBinding> settingsPolicies = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, SettingsPolicyBinding> SettingsPolicies
    {
        get { lock (contextContributionGate) return new ReadOnlyDictionary<string, SettingsPolicyBinding>(new Dictionary<string, SettingsPolicyBinding>(settingsPolicies, StringComparer.Ordinal)); }
    }

    public IReadOnlyList<ServicePluginStatus> Status { get { lock (contextContributionGate) return status.ToArray(); } }
    public IReadOnlyList<ServicePluginPackageBinding> PackageBindings
    {
        get { lock (contextContributionGate) return Array.AsReadOnly(bindings.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray()); }
    }
    public IReadOnlyDictionary<string, ServicePluginPortableSettingsBinding> PortableSettingsSchemas =>
        new ReadOnlyDictionary<string, ServicePluginPortableSettingsBinding>(
            portableSettingsSchemas.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal));
    public IReadOnlyList<IToolExtension> ToolExtensions
    {
        get { lock (contextContributionGate) return loaded.SelectMany(x => x.Tools).ToArray(); }
    }
    public IReadOnlyList<IWorkflowModule> WorkflowModules => loaded.Where(x => x.WorkflowModule is not null)
        .Select(x => x.WorkflowModule!).ToArray();
    public IReadOnlyList<IResponseOutputHook> ResponseHooks => loaded.SelectMany(x => x.ResponseHooks).ToArray();
    public IReadOnlyList<ICommittedOutputObserver> OutputObservers => loaded.SelectMany(x => x.OutputObservers).ToArray();
    public IReadOnlyList<IWorkflowAuditAdapter> WorkflowAuditors => loaded.SelectMany(x => x.WorkflowAuditors).ToArray();

    // Resolve only published tool registrations. Pre-load manifest rows are never workflow owners.
    internal string? LoadedWorkflowToolOwner(string toolName)
    {
        lock (contextContributionGate) return loaded.SingleOrDefault(
            item => item.ToolNames.Contains(toolName, StringComparer.Ordinal))?.Host.PluginId;
    }

    internal LoadedWorkflowPortableSettings? WorkflowPortableSettingsForTool(string toolName) =>
        LoadedWorkflowToolOwner(toolName) is { } owner ? LoadedWorkflowPortableSettingsForPackage(owner) : null;

    internal LoadedWorkflowPortableSettings? LoadedWorkflowPortableSettingsForPackage(string id)
    {
        lock (contextContributionGate) return loaded.SingleOrDefault(
            item => item.Host.PluginId == id)?.WorkflowPortableSettings;
    }

    public ServicePluginRuntime(string programPluginDirectory, string dataDirectory, EventHub events)
        : this(programPluginDirectory, dataDirectory, events, null) { }

    internal ServicePluginRuntime(string programPluginDirectory, string dataDirectory, EventHub events,
        Func<string, string, IPluginSettingsPolicy?, IScopedPluginSettings>? settingsFactory)
        : this(programPluginDirectory, dataDirectory, events, settingsFactory, null) { }

    internal ServicePluginRuntime(string programPluginDirectory, string dataDirectory, EventHub events,
        Func<string, string, IPluginSettingsPolicy?, IScopedPluginSettings>? settingsFactory,
        string? fallbackRepositoryRoot)
        : this(programPluginDirectory, dataDirectory, events, settingsFactory, fallbackRepositoryRoot, null) { }

    internal ServicePluginRuntime(string programPluginDirectory, string dataDirectory, EventHub events,
        Func<string, string, IPluginSettingsPolicy?, IScopedPluginSettings>? settingsFactory,
        string? fallbackRepositoryRoot, WorkerHostFeatureCatalog? hostFeatureCatalog)
        : this(programPluginDirectory, dataDirectory, events, settingsFactory, fallbackRepositoryRoot, hostFeatureCatalog, null) { }

    internal ServicePluginRuntime(string programPluginDirectory, string dataDirectory, EventHub events,
        Func<string, string, IPluginSettingsPolicy?, IScopedPluginSettings>? settingsFactory,
        string? fallbackRepositoryRoot, WorkerHostFeatureCatalog? hostFeatureCatalog,
        HostOwnedDatabaseResources? databaseResources)
    {
        this.databaseResources = databaseResources;
        HostFeatureCatalog = hostFeatureCatalog;
        this.settingsFactory = settingsFactory;
        var root = Path.GetFullPath(programPluginDirectory);
        programRepositoryRoot = root;
        fallbackRepository = fallbackRepositoryRoot is null ? null : Path.GetFullPath(fallbackRepositoryRoot);
        var dataRoot = Path.GetFullPath(dataDirectory);
        pluginDataRoot = dataRoot;
        pluginEvents = events;
        if (fallbackRepositoryRoot is not null)
        {
            fallbackRepositoryRoot = Path.GetFullPath(fallbackRepositoryRoot);
            if (root.Equals(fallbackRepositoryRoot, ScopedFilePolicy.PathComparison) ||
                ScopedFilePolicy.IsWithin(root, fallbackRepositoryRoot) || ScopedFilePolicy.IsWithin(fallbackRepositoryRoot, root))
                throw new ArgumentException("Primary and bundled service repositories must not overlap.");
        }
        if (!Directory.Exists(root) && (fallbackRepositoryRoot is null || !Directory.Exists(fallbackRepositoryRoot))) return;
        var candidates = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        // Resolve every manifest before executing any third-party constructor or initialization code.
        foreach (var selection in ServicePackageLifecycle.ResolveRepository(root, fallbackRepositoryRoot))
        {
            if (selection.Error is not null)
            {
                status.Add(new(selection.Id, selection.Id, "", false, [], [], selection.Error));
                bindings.Add(selection.Id, new(selection.Id, "", false,
                    Array.AsReadOnly(Array.Empty<ServicePluginDependencyBinding>()), selection.Error, selection.Generation));
                continue;
            }
            var package = selection.Directory;
            var manifestPath = Path.Combine(package, ManifestFileName);
            try
            {
                var manifest = InspectPackage(package, manifestPath, selection.Id,
                    selection.Generation == "legacy");
                if (manifest.Id != selection.Id)
                    throw new InvalidDataException("The selected service package generation does not match its lifecycle identity.");
                candidates.Add(manifest.Id, new(package, manifest, selection.Generation));
                if (manifest.PortableSettings is { } portable)
                    portableSettingsSchemas.Add(manifest.Id,
                        ServicePluginPortableSettingsPolicy.Freeze(manifest.Id, manifest.Version, portable));
            }
            catch (Exception ex)
            {
                var id = selection.Id;
                status.Add(new(id, id, "", false, [], [], Error(ex)));
                bindings.Add(id, new(id, "", false, Array.AsReadOnly(Array.Empty<ServicePluginDependencyBinding>()), Error(ex), selection.Generation));
            }
        }
        MarkCycles(candidates);
        foreach (var candidate in candidates.Values.OrderBy(x => x.Manifest.Id, StringComparer.Ordinal))
            LoadResolved(candidate, candidates, dataRoot, events);
        RegisterLivePackages();
    }

    public IServiceCommandExtension? CommandFor(string operation)
    {
        lock (contextContributionGate)
        {
            if (!commands.TryGetValue(operation, out var command)) return null;
            return LiveCommandFor(operation) ?? command;
        }
    }

    private void LoadResolved(Candidate candidate, IReadOnlyDictionary<string, Candidate> candidates, string dataRoot, EventHub events)
    {
        var manifest = candidate.Manifest;
        if (bindings.ContainsKey(manifest.Id)) return;
        if (candidate.Error is not null)
        {
            Reject(candidate, ResolveDependencies(manifest, candidates), candidate.Error);
            return;
        }
        foreach (var dependency in manifest.Dependencies.OrderBy(x => x.Id, StringComparer.Ordinal))
            if (candidates.TryGetValue(dependency.Id, out var target) && DependencyCompatible(dependency, target.Manifest.Version))
                LoadResolved(target, candidates, dataRoot, events);
        var resolved = ResolveDependencies(manifest, candidates);
        var unavailable = resolved.FirstOrDefault(x => !x.Optional && !x.Available);
        if (unavailable is not null)
        {
            Reject(candidate, resolved, "Required dependency '" + unavailable.Id + "' is unavailable: " + unavailable.Reason);
            return;
        }
        Load(candidate.Package, candidate.Generation, manifest, resolved, dataRoot, events);
    }

    private IReadOnlyList<ServicePluginDependencyBinding> ResolveDependencies(ServicePluginManifest manifest,
        IReadOnlyDictionary<string, Candidate> candidates) =>
        Array.AsReadOnly(manifest.Dependencies.OrderBy(x => x.Id, StringComparer.Ordinal).Select(dependency =>
        {
            var target = bindings.GetValueOrDefault(dependency.Id);
            candidates.TryGetValue(dependency.Id, out var candidate);
            var version = target?.Version ?? candidate?.Manifest.Version;
            var available = target is { Loaded: true } && DependencyCompatible(dependency, target.Version);
            var reason = available ? null : version is not null && !DependencyCompatible(dependency, version) ? "Installed version does not satisfy the declared constraint."
                : target is null ? candidate?.Error ?? "Package is not installed or could not be resolved."
                : !target.Loaded ? "Package did not load: " + target.Error : "Installed version does not satisfy the declared constraint.";
            return new ServicePluginDependencyBinding(dependency.Id, dependency.ExactVersion, dependency.MinimumVersion,
                dependency.MaximumVersionExclusive, dependency.Optional, version, available, reason);
        }).ToArray());

    private void Reject(Candidate candidate, IReadOnlyList<ServicePluginDependencyBinding> dependencies, string error)
    {
        var manifest = candidate.Manifest;
        status.Add(new(manifest.Id, manifest.Name, manifest.Version, false, [], [], error));
        bindings.Add(manifest.Id, new(manifest.Id, manifest.Version, false, dependencies, error, candidate.Generation));
    }

    private static void MarkCycles(IReadOnlyDictionary<string, Candidate> candidates)
    {
        var manifests = candidates.ToDictionary(pair => pair.Key, pair => pair.Value.Manifest,
            StringComparer.Ordinal);
        foreach (var component in DependencyCycles(manifests))
        {
            var error = "Plugin dependency cycle among: " + string.Join(", ", component);
            foreach (var id in component) candidates[id].Error = error;
        }
    }

    // The loader and stopped-owner recovery use the same code-free compatible-edge cycle rule.
    internal static IReadOnlyList<IReadOnlyList<string>> DependencyCycles(
        IReadOnlyDictionary<string, ServicePluginManifest> manifests)
    {
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lows = new Dictionary<string, int>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        var active = new HashSet<string>(StringComparer.Ordinal);
        var cycles = new List<IReadOnlyList<string>>();
        void Visit(string id)
        {
            var manifest = manifests[id];
            indices[id] = lows[id] = indices.Count;
            pending.Push(id); active.Add(id);
            foreach (var dependency in manifest.Dependencies.OrderBy(x => x.Id, StringComparer.Ordinal))
            {
                if (!manifests.TryGetValue(dependency.Id, out var target) ||
                    !DependencyCompatible(dependency, target.Version)) continue;
                if (!indices.ContainsKey(dependency.Id))
                {
                    Visit(dependency.Id);
                    lows[id] = Math.Min(lows[id], lows[dependency.Id]);
                }
                else if (active.Contains(dependency.Id)) lows[id] = Math.Min(lows[id], indices[dependency.Id]);
            }
            if (lows[id] != indices[id]) return;
            var component = new List<string>();
            string member;
            do { member = pending.Pop(); active.Remove(member); component.Add(member); } while (member != id);
            if (component.Count == 1 && !manifest.Dependencies.Any(x => x.Id == id &&
                    DependencyCompatible(x, manifest.Version))) return;
            cycles.Add(component.Order(StringComparer.Ordinal).ToArray());
        }
        foreach (var id in manifests.Keys.Order(StringComparer.Ordinal))
            if (!indices.ContainsKey(id)) Visit(id);
        return cycles;
    }

    internal static bool DependencyCompatible(ServicePluginDependency dependency, string version)
    {
        if (!PluginVersion.TryParse(version, out var parsed)) return false;
        if (dependency.ExactVersion is not null) return string.Equals(dependency.ExactVersion, version, StringComparison.Ordinal);
        return (dependency.MinimumVersion is null || parsed!.CompareTo(PluginVersion.Parse(dependency.MinimumVersion)) >= 0) &&
               (dependency.MaximumVersionExclusive is null || parsed!.CompareTo(PluginVersion.Parse(dependency.MaximumVersionExclusive)) < 0);
    }

    private void Load(string package, string generation, ServicePluginManifest manifest,
        IReadOnlyList<ServicePluginDependencyBinding> dependencies, string dataRoot, EventHub events,
        string? liveReloadFingerprint = null)
    {
        PluginLoadContext? context = null;
        IServicePlugin? plugin = null;
        Host? pluginHost = null;
        HostOwnedDatabaseResources.PackageOwner? databaseOwner = null;
        var resourceFacetDeclared = manifest.RequiredHostFacets?.Contains(ServiceOwnedDatabaseContractV1.RequiredHostFacet, StringComparer.Ordinal) == true;
        HostDatabaseJsonStreamDeclaration? streamDeclaration = null;
        HostDatabaseJsonStreamDeclaration? inventoryDeclaration = null;
        var streamDeclarationCleanupFailed = false;
        ServiceWorkflowContextRegistration[] candidateContext = [];
        var candidateDefinitions = new List<(WorkerPluginFeatureDefinition Binding, string Id, string Version)>();
        var candidateContinuations = new List<WorkerPluginFeatureCommand>();
        try
        {
            streamDeclaration = HostDatabaseJsonStreamDeclaration.Open(package, manifest);
            var jsonStreamDeclared = streamDeclaration is not null;
            inventoryDeclaration = HostDatabaseJsonStreamDeclaration.OpenInventory(package, manifest);
            var inventoryDeclared = inventoryDeclaration is not null;
            foreach (var requirement in PluginFeatureRequirementsPolicy.Freeze(manifest.FeatureRequirements ?? []))
            {
                // Host metadata is implemented compatibility, not a fake loaded service provider.
                var available = requirement.ProviderRuntime == "host"
                    ? HostFeatureCatalog?.Find(requirement, out _) is not null
                    : FindFeatureProvider(requirement, out _) is not null;
                if (!requirement.Optional && !available)
                    throw new InvalidDataException("A required feature is unavailable before service initialization.");
            }
            if (resourceFacetDeclared && databaseResources is null)
                throw new InvalidDataException("The declared owned-database host profile is unavailable before service construction.");
            var portableSchema = portableSettingsSchemas.GetValueOrDefault(manifest.Id);
            // Ordinary legacy packages retain their prior loader behavior. Whole-package
            // fingerprint admission belongs only to portable settings or feature bindings.
            RequireJsonStreamDeclarationCurrent(package, manifest, streamDeclaration);
            RequireInventoryDeclarationCurrent(package, manifest, inventoryDeclaration);
            var packageFingerprint = portableSchema is not null || resourceFacetDeclared ||
                (manifest.RequiredHostFacets?.Contains(PluginFeatureContractV1.RequiredHostFacet, StringComparer.Ordinal) == true ||
                 manifest.RequiredHostFacets?.Contains(PluginFeatureWorkflowV1.RequiredHostFacet, StringComparer.Ordinal) == true ||
                 manifest.RequiredHostFacets?.Contains(PluginFeatureContinuationV1.RequiredHostFacet, StringComparer.Ordinal) == true)
                ? ServicePackageLifecycle.FingerprintPackage(package) : null;
            if (liveReloadFingerprint is not null && packageFingerprint != liveReloadFingerprint)
                throw new InvalidDataException("The retained live service package changed before loading.");
            RequireJsonStreamDeclarationCurrent(package, manifest, streamDeclaration);
            RequireInventoryDeclarationCurrent(package, manifest, inventoryDeclaration);
            HostDatabaseDeclaration? databaseDeclaration = null;
            if (resourceFacetDeclared)
            {
                var currentManifest = InspectPackage(package, Path.Combine(package, ManifestFileName), manifest.Id, generation == "legacy");
                if (!JsonElement.DeepEquals(CerebralJson.Element(manifest), CerebralJson.Element(currentManifest)))
                    throw new InvalidDataException("The owned-database manifest changed before initialization.");
                databaseDeclaration = HostDatabaseDeclaration.Read(package, manifest, databaseResources!.Provider);
                RequireJsonStreamDeclarationCurrent(package, manifest, streamDeclaration);
            RequireInventoryDeclarationCurrent(package, manifest, inventoryDeclaration);
                if (ServicePackageLifecycle.FingerprintPackage(package) != packageFingerprint)
                    throw new InvalidDataException("The owned-database companion changed before initialization.");
            }
            var assemblyPath = ContainedPath(package, manifest.Assembly);
            var featureFacetDeclared = manifest.RequiredHostFacets?.Contains(PluginFeatureContractV1.RequiredHostFacet, StringComparer.Ordinal) == true;
            var preparationFacetDeclared = manifest.RequiredHostFacets?.Contains(PluginFeatureWorkflowV1.RequiredHostFacet, StringComparer.Ordinal) == true;
            var continuationFacetDeclared = manifest.RequiredHostFacets?.Contains(PluginFeatureContinuationV1.RequiredHostFacet, StringComparer.Ordinal) == true;
            // Keep the inspected entry bytes read-only through the actual load. Metadata is
            // compatibility evidence, never a grant to invoke a feature or a plugin callback.
            using var assemblyAdmission = OpenFeatureSdkAdmission(assemblyPath, featureFacetDeclared, preparationFacetDeclared, continuationFacetDeclared);
            if (databaseDeclaration is not null)
                databaseOwner = databaseResources!.RegisterPackage(manifest, generation, Path.Combine(dataRoot, manifest.Id), databaseDeclaration, jsonStreamDeclared, inventoryDeclared);
            RequireJsonStreamDeclarationCurrent(package, manifest, streamDeclaration);
            RequireInventoryDeclarationCurrent(package, manifest, inventoryDeclaration);
            context = new PluginLoadContext(assemblyPath, package, featureFacetDeclared, preparationFacetDeclared, continuationFacetDeclared,
                resourceFacetDeclared ? databaseResources!.Provider : null);
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            var type = assembly.GetType(manifest.EntryType, true)!;
            if (!type.IsPublic || type.IsAbstract || !typeof(IServicePlugin).IsAssignableFrom(type))
                throw new InvalidDataException("The service entry type must be a public, concrete IServicePlugin implementation.");
            // Declared facets were checked before assembly loading. An undeclared feature-module
            // interface becomes observable here; reject it before construction/initialization.
            if (typeof(IServicePluginFeatureModuleV1).IsAssignableFrom(type) &&
                manifest.RequiredHostFacets?.Contains(PluginFeatureContractV1.RequiredHostFacet, StringComparer.Ordinal) != true)
                throw new InvalidDataException("A feature module must declare its required feature host facet.");
            plugin = (IServicePlugin)(Activator.CreateInstance(type) ?? throw new InvalidDataException("The service plugin could not be constructed."));
            var workflowSettingsValidator = plugin as IServiceWorkflowPortableSettingsValidator;
            if (workflowSettingsValidator is not null)
            {
                int validatorVersion;
                try { validatorVersion = workflowSettingsValidator.WorkflowPortableSettingsValidatorVersion; }
                catch (Exception)
                {
                    // Plugin exceptions may contain settings or other private values. Public status
                    // receives only the host-authored refusal, even before the plugin is published.
                    throw new InvalidDataException("The service package workflow settings validator could not be inspected.");
                }
                if (validatorVersion != ServiceWorkflowPortableSettingsValidatorContract.Version)
                    throw new InvalidDataException("The service package workflow settings validator version is unsupported.");
            }
            var instanceToken = new object();
            var featureLifetime = new WorkerPluginFeatureLifetime();
            var pluginData = Path.Combine(dataRoot, manifest.Id);
            Directory.CreateDirectory(pluginData);
            pluginHost = new Host(manifest.Id, package, pluginData, dependencies, events,
                settingsFactory?.Invoke(manifest.Id, manifest.Version, plugin as IPluginSettingsPolicy),
                QueueOwnSettingsRefresh, this, instanceToken, databaseOwner);
            var dependencyGeneration = Guid.NewGuid().ToString("N");
            var admittedOutcomes = dependencies.ToDictionary(item => item.Id,
                item => dependencyOutcomes.GetValueOrDefault(item.Id, "unknown"), StringComparer.Ordinal);
            var admittedProviders = dependencies.ToDictionary(item => item.Id,
                item => (Generation: bindings.GetValueOrDefault(item.Id)?.Generation,
                    Directory: loaded.SingleOrDefault(provider => provider.Host.PluginId == item.Id)?.Host.PackageDirectory),
                StringComparer.Ordinal);
            var admittedDirectory = Path.GetFullPath(package);
            pluginHost.BindDependencySnapshot(() =>
            {
                Dictionary<string, ServicePackageLifecycle.RepositorySelection> observations;
                try
                {
                    observations = ServicePackageLifecycle.ObserveRepository(programRepositoryRoot, fallbackRepository,
                        new[] { manifest.Id }.Concat(dependencies.Select(item => item.Id)).ToArray())
                        .ToDictionary(item => item.Id, StringComparer.Ordinal);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                { throw new InvalidOperationException("Dependency selection could not be observed. Review package state."); }
                if (!observations.TryGetValue(manifest.Id, out var consumer) || consumer.ObservationCode is not null ||
                    consumer.Generation != generation || consumer.Error is not null ||
                    !Path.GetFullPath(consumer.Directory).Equals(admittedDirectory, ScopedFilePolicy.PathComparison))
                    throw new InvalidOperationException("The consumer package selection changed. Reload its runtime.");
                var entries = dependencies.Select(dependency =>
                {
                    observations.TryGetValue(dependency.Id, out var observed);
                    var provider = admittedProviders[dependency.Id];
                    if (dependency.Available && (observed is null || observed.ObservationCode is not null ||
                        observed.Error is not null || observed.Generation != provider.Generation || provider.Directory is null ||
                        !Path.GetFullPath(observed.Directory).Equals(Path.GetFullPath(provider.Directory), ScopedFilePolicy.PathComparison)))
                        throw new InvalidOperationException("A dependency generation changed. Reload the consumer runtime.");
                    var code = dependency.Available ? "available" :
                        observed is null ? "missing" : observed.ObservationCode ?? (!dependency.Available &&
                        dependency.ResolvedVersion is { } resolvedVersion && PluginVersion.TryParse(resolvedVersion, out _) && !DependencyCompatible(
                            manifest.Dependencies.Single(item => item.Id == dependency.Id), resolvedVersion)
                            ? "incompatible" : observed.Error is not null ? "unknown" : admittedOutcomes[dependency.Id]);
                    return new ServicePluginDependencyAvailability(dependency.Id, dependency.ExactVersion, dependency.MinimumVersion,
                        dependency.MaximumVersionExclusive, dependency.Optional, dependency.ResolvedVersion, provider.Generation,
                        code == "available", code, PluginDependencyAvailabilityContract.Message(code));
                }).ToArray();
                return new(1, manifest.Id, manifest.Version, dependencyGeneration, Array.AsReadOnly(entries));
            });
            RequireJsonStreamDeclarationCurrent(package, manifest, streamDeclaration);
            RequireInventoryDeclarationCurrent(package, manifest, inventoryDeclaration);
            plugin.Initialize(pluginHost);
            var extensions = plugin.ToolExtensions.Select(extension => (IToolExtension)new ToolExtensionSnapshot(this, extension,
                Array.AsReadOnly(extension.Tools.Select(FreezeTool).ToArray()), manifest.Id, manifest.Version,
                generation, instanceToken, featureLifetime, databaseOwner)).ToArray();
            var tools = extensions.SelectMany(x => x.Tools).ToList();
            var commandEntries = plugin.CommandExtensions
                .SelectMany(extension => extension.Operations.Select(operation => (operation, extension))).ToArray();
            var operations = commandEntries.Select(x => x.operation).ToList();
            ValidateContributions(tools, operations);
            var existingNames = loaded.SelectMany(x => x.ToolNames).Concat(commands.Keys).ToHashSet(StringComparer.Ordinal);
            foreach (var name in tools.Select(x => x.Name).Concat(operations))
                if (existingNames.Contains(name)) throw new InvalidDataException("Duplicate service contribution: " + name);

            IWorkflowModule? workflowModule = null;
            if (plugin is IWorkflowModule || plugin is IAgentHarnessModule)
            {
                var contribution = plugin as IWorkflowModule;
                if (contribution is not null && contribution.Id != manifest.Id)
                    throw new InvalidDataException("Workflow module identity must match its service package.");
                var harnesses = (plugin as IAgentHarnessModule)?.Harnesses ?? [];
                if (harnesses.Count > 128) throw new InvalidDataException("A service package can export at most 128 harnesses.");
                var definitions = (contribution?.Workflows ?? []).Concat(harnesses.Select(harness =>
                    (IWorkflowDefinition)new AgentWorkflowDefinition(harness))).Select(definition =>
                {
                    if (definition is not IPluginFeatureWorkflowDefinitionV1 consumer) return definition;
                    if (!preparationFacetDeclared || !featureFacetDeclared)
                        throw new InvalidDataException("A serial feature definition requires both exact feature host facets.");
                    var descriptor = definition.Descriptor;
                    var source = new WorkerPluginFeatureDefinition(manifest.Id, manifest.Version, generation,
                        packageFingerprint!, Path.GetFullPath(package), instanceToken, featureLifetime,
                        PluginFeatureRequirementsPolicy.Freeze(manifest.FeatureRequirements ?? []));
                    candidateDefinitions.Add((source, descriptor.Id, descriptor.Version));
                    return definition is IWorkflowPreparedRejectionSupport support
                        ? (IWorkflowDefinition)new PreparedFeatureDefinition(this, consumer, descriptor, source, support)
                        : new FeatureDefinition(this, consumer, descriptor, source);
                }).ToArray();
                var realCommands = (contribution?.Commands ?? []).Select(handler =>
                {
                    if (handler is not IPluginFeatureResumableCommandV1 resumable)
                    {
                        if (handler is IWorkflowResumableCommandHandler)
                            throw new InvalidDataException("A service cannot bypass the public resumable feature contract.");
                        return handler;
                    }
                    if (!continuationFacetDeclared || !featureFacetDeclared)
                        throw new InvalidDataException("A resumable command requires both exact feature host facets.");
                    if (handler is IContextProviderCommandHandler)
                        throw new InvalidDataException("A resumable context-provider combination is not supported by this host.");
                    var descriptor = handler.Descriptor;
                    var source = new WorkerPluginFeatureCommand(manifest.Id, manifest.Version, generation,
                        packageFingerprint!, CaptureContinuationCodeClosure(manifest.Id, manifest.Version, generation,
                            packageFingerprint!, dependencies), Path.GetFullPath(package), instanceToken, featureLifetime,
                        PluginFeatureRequirementsPolicy.Freeze(manifest.FeatureRequirements ?? []),
                        Array.AsReadOnly(dependencies.ToArray()), handler is IPluginFeatureResumablePhaseReconciliationV1);
                    candidateContinuations.Add(source);
                    return handler is IPluginFeatureResumablePhaseReconciliationV1 phase
                        ? (IWorkflowCommandHandler)new PhaseContinuationCommandHandler(this, phase, descriptor, source)
                        : new ContinuationCommandHandler(this, resumable, descriptor, source);
                }).ToArray();
                var candidateModule = new WorkflowModuleSnapshot(manifest.Id, definitions, realCommands);
                // Freeze the whole candidate before publication. The final Worker registry, built
                // after real host effects are appended, performs exact consumer-command admission.
                workflowModule = WorkflowRegistry.FreezeCandidateShape(WorkflowModules, candidateModule);
                foreach (var source in candidateDefinitions)
                    source.Binding.Bind(workflowModule.Workflows.Single(definition =>
                        definition.Descriptor.Id == source.Id && definition.Descriptor.Version == source.Version).Descriptor);
                foreach (var source in candidateContinuations)
                {
                    // Match by original actual adapter identity before any generic wrapper can erase it.
                    var index = candidateContinuations.IndexOf(source);
                    var descriptor = realCommands.OfType<ContinuationCommandHandler>().ElementAt(index).Descriptor;
                    source.Bind(workflowModule.Commands.Single(handler => handler.Descriptor.Id == descriptor.Id &&
                        handler.Descriptor.Version == descriptor.Version).Descriptor);
                }
                workflowModule = new WorkflowModuleSnapshot(workflowModule.Id, workflowModule.Workflows,
                    workflowModule.Commands.Select(handler => handler is IWorkflowResumableCommandHandler
                        ? handler : handler is IContextProviderCommandHandler provider
                        ? (IWorkflowCommandHandler)new FeatureContextHandler(this, provider, manifest.Id, manifest.Version,
                            generation, instanceToken, featureLifetime)
                        : new FeatureCommandHandler(this, handler, manifest.Id, manifest.Version,
                            generation, instanceToken, featureLifetime)).ToArray());
            }
            IResponseOutputHook[] responseHooks = [];
            ICommittedOutputObserver[] outputObservers = [];
            if (plugin is IOutputHookModule outputModule)
            {
                var responses = outputModule.ResponseHooks ?? throw new InvalidDataException("Output hook module has no response-hook list.");
                var observers = outputModule.OutputObservers ?? throw new InvalidDataException("Output hook module has no observer list.");
                if (responses.Count + observers.Count > 128)
                    throw new InvalidDataException("A service package can export at most 128 response/output hooks.");
                responseHooks = responses.Select(hook => Snapshot(manifest.Id, hook)).ToArray();
                outputObservers = observers.Select(observer => Snapshot(manifest.Id, observer)).ToArray();
                // Validate the complete candidate registry before publishing any hook from this package.
                _ = new ResponseOutputPipeline(ResponseHooks.Concat(responseHooks), OutputObservers.Concat(outputObservers));
            }
            var workflowAuditors = plugin is IWorkflowAuditModule auditModule
                ? (auditModule.WorkflowAuditors ?? throw new InvalidDataException("Audit module has no adapter list.")).ToArray() : [];
            if (workflowAuditors.Length > 8 || workflowAuditors.Any(adapter => adapter.Descriptor.PackageId != manifest.Id))
                throw new InvalidDataException("Audit adapters must use their exact admitted package identity; at most eight per package.");
            _ = new WorkflowAuditPipeline(WorkflowAuditors.Concat(workflowAuditors));
            var packageBinding = new ServicePluginPackageBinding(manifest.Id, manifest.Version, true,
                Array.AsReadOnly(dependencies.Select(value => value with { }).ToArray()), null, generation);
            pluginHost.BindSourceBoundPackage(packageBinding);
            PluginFeatureDeclarationV1[] declaredFeatures;
            try
            {
                var declarations = (plugin as IServicePluginFeatureModuleV1)?.Features ?? [];
                declaredFeatures = declarations.Take(33).ToArray();
                if (declarations.Count != declaredFeatures.Length || declaredFeatures.Length > 32)
                    throw new InvalidDataException();
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { throw new InvalidDataException("The package feature declaration list is unavailable or exceeds its bound."); }
            if (declaredFeatures.Length > 0)
                packageFingerprint ??= ServicePackageLifecycle.FingerprintPackage(package);
            var features = new List<WorkerPluginFeatureProvider>();
            foreach (var declaration in declaredFeatures)
            {
                var frozen = (declaration ?? throw new InvalidDataException("Feature declaration is absent.")).Freeze();
                if (features.Any(item => item.Declaration.Operation.Id == frozen.Operation.Id &&
                    item.Declaration.Operation.ContractId == frozen.Operation.ContractId &&
                    item.Declaration.Operation.Version == frozen.Operation.Version))
                    throw new InvalidDataException("Duplicate feature operation contract.");
                ToolDescriptor? target = null;
                if (frozen.TargetKind == "tool")
                {
                    target = tools.SingleOrDefault(item => item.Name == frozen.TargetId);
                    if (target?.Feature is null || target.Feature.Operation != frozen.Operation)
                        throw new InvalidDataException("A feature tool must match its real owned tool metadata.");
                }
                else if (frozen.TargetId != WorkerWorkflowEffects.TaskWorkflowCommand &&
                    workflowModule?.Commands.Any(command => command.Descriptor.Id == frozen.TargetId &&
                        command.Descriptor.Version == frozen.TargetVersion) != true)
                    throw new InvalidDataException("A feature must map to a real owned or built-in registered command.");
                features.Add(new(manifest.Id, manifest.Version, generation, packageFingerprint!,
                    Path.GetFullPath(package), instanceToken, frozen,
                    PluginFeatureContractV1.ComputeSchemaSha256(CerebralJson.Element(frozen)), target, featureLifetime));
            }
            if ((features.Count > 0 || candidateContinuations.Count > 0) && ServicePackageLifecycle.FingerprintPackage(package) != packageFingerprint)
                throw new InvalidDataException("The feature package changed while loading.");
            if (plugin is IServiceWorkflowContextModule contextModule)
            {
                var declared = contextModule.ContextContributions
                    ?? throw new InvalidDataException("Context module has no contribution list.");
                var contributions = declared.Take(WorkflowContextContributionContract.MaximumContributions + 1).ToArray();
                if (declared.Count != contributions.Length || contributions.Length > WorkflowContextContributionContract.MaximumContributions ||
                    contextContributions.Count + contributions.Length > WorkflowContextContributionContract.MaximumContributions)
                    throw new InvalidDataException("Context module exceeds its contribution bound.");
                var identifiers = new HashSet<string>(contextContributions.Select(value => value.Contribution.Descriptor.Id), StringComparer.Ordinal);
                var providerBindings = contextContributions.GroupBy(value => value.Contribution.Descriptor.Provider.Id, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First().Contribution.Descriptor.Provider, StringComparer.Ordinal);
                var snapshots = new List<ServiceWorkflowContextRegistration>();
                var descriptorBytes = contextContributions.Sum(value => ContextDescriptorBytes(value.Contribution.Descriptor,
                    (value.Contribution as IWorkflowToolContextProjectionContribution)?.ProjectionDescriptor));
                try
                {
                    foreach (var contribution in contributions)
                    {
                        if (contribution is null) throw new InvalidDataException("Context contribution is absent.");
                        var descriptor = FreezeContextDescriptor(packageBinding, contribution.Descriptor);
                        var provider = workflowModule?.Commands.OfType<Cerebral.Contracts.Context.IContextProviderCommandHandler>()
                            .SingleOrDefault(value => value.Provider.Id == descriptor.Provider.Id && value.Provider.Version == descriptor.Provider.Version);
                        if (provider is null || !JsonElement.DeepEquals(CerebralJson.Element(provider.Provider), CerebralJson.Element(descriptor.Provider)))
                            throw new InvalidDataException("Context contribution must match its package's admitted provider.");
                        // The registry already validated and froze the provider's identity, kinds and bounds.
                        descriptor = descriptor with { Provider = provider.Provider };
                        var projectionDescriptor = WorkerToolContextProjectionAdmission.CaptureDescriptor(descriptor, contribution);
                        if (providerBindings.TryGetValue(provider.Provider.Id, out var priorProvider) &&
                            !JsonElement.DeepEquals(CerebralJson.Element(priorProvider), CerebralJson.Element(provider.Provider)))
                            throw new InvalidDataException("A context provider identity must use one frozen descriptor and version.");
                        providerBindings[provider.Provider.Id] = provider.Provider;
                        if (!identifiers.Add(descriptor.Id)) throw new InvalidDataException("Duplicate context contribution.");
                        descriptorBytes = checked(descriptorBytes + ContextDescriptorBytes(descriptor, projectionDescriptor));
                        if (descriptorBytes > WorkflowContextContributionContract.MaximumCollectionUtf8Bytes)
                            throw new InvalidDataException("Context descriptors exceed their collection bound.");
                        snapshots.Add(new(this, instanceToken, packageBinding, contribution, descriptor, projectionDescriptor));
                    }
                    candidateContext = snapshots.ToArray();
                }
                catch
                {
                    foreach (var snapshot in snapshots) snapshot.Retire();
                    throw;
                }
            }
            var candidateCommands = new Dictionary<string, IServiceCommandExtension>(commands, StringComparer.Ordinal);
            foreach (var entry in commandEntries)
                candidateCommands.Add(entry.operation, databaseOwner is null ? entry.extension :
                    new ResourceCommandExtension(databaseOwner, entry.extension, Array.AsReadOnly(entry.extension.Operations.ToArray())));

            var liveCompatible = IsLiveCompatible(manifest, plugin, extensions) && workflowModule is null &&
                responseHooks.Length == 0 && outputObservers.Length == 0 && workflowAuditors.Length == 0 &&
                candidateContext.Length == 0 && features.Count == 0;
            if (liveReloadFingerprint is not null && !liveCompatible)
                throw new InvalidDataException("The service package cannot be reloaded in this Worker.");

            LoadedWorkflowPortableSettings? workflowPortableSettings = null;
            if (portableSchema is not null)
            {
                if (ServicePackageLifecycle.FingerprintPackage(package) != packageFingerprint)
                    throw new InvalidDataException("The service package changed while loading.");
                workflowPortableSettings = new(manifest.Id, manifest.Version, generation, packageFingerprint!,
                    WorkflowPortableSettingsApprovals.SchemaFingerprint(portableSchema), portableSchema,
                    liveCompatible && workflowSettingsValidator is not null
                        ? new LivePortableSettingsValidator(workflowSettingsValidator, featureLifetime)
                        : workflowSettingsValidator, package);
            }

            RequireJsonStreamDeclarationCurrent(package, manifest, streamDeclaration);
            RequireInventoryDeclarationCurrent(package, manifest, inventoryDeclaration);
            if (resourceFacetDeclared && ServicePackageLifecycle.FingerprintPackage(package) != packageFingerprint)
                throw new InvalidDataException("The owned-database service package changed while initializing.");
            RequireJsonStreamDeclarationCurrent(package, manifest, streamDeclaration);
            RequireInventoryDeclarationCurrent(package, manifest, inventoryDeclaration);
            if (!ReleaseDatabaseDeclarations(ref streamDeclaration, ref inventoryDeclaration))
            { streamDeclarationCleanupFailed = true; throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified); }
            loaded.Add(new(context, plugin, pluginHost, extensions, tools.Select(x => x.Name).ToArray(), workflowModule,
                responseHooks, outputObservers, workflowAuditors, instanceToken, workflowPortableSettings, packageBinding,
                featureLifetime, packageFingerprint, liveCompatible));
            featureProviders.Add(manifest.Id, Array.AsReadOnly(features.ToArray()));
            foreach (var source in candidateDefinitions)
                featureDefinitions.Add((source.Id, source.Version), source.Binding);
            foreach (var source in candidateContinuations)
                continuationCommands.Add((source.Descriptor.Id, source.Descriptor.Version), source);
            commands = candidateCommands;
            if (plugin is IPluginSettingsPolicy settingsPolicy)
                settingsPolicies.Add(manifest.Id, new(manifest.Id, manifest.Version, settingsPolicy));
            status.Add(new(manifest.Id, manifest.Name, manifest.Version, true,
                tools.Select(x => x.Name).ToArray(), operations.ToArray()));
            bindings.Add(manifest.Id, packageBinding);
            dependencyOutcomes[manifest.Id] = "available";
            lock (contextContributionGate) contextContributions.AddRange(candidateContext);
        }
        catch (Exception ex)
        {
            if (!ReleaseDatabaseDeclarations(ref streamDeclaration, ref inventoryDeclaration)) streamDeclarationCleanupFailed = true;
            foreach (var contribution in candidateContext) contribution.Retire();
            if (databaseOwner is null)
            {
                pluginHost?.Dispose();
                try { plugin?.Dispose(); } catch { }
                context?.Unload();
            }
            else
            {
                try
                {
                    databaseOwner.CloseEntry(); databaseOwner.CloseAsync().GetAwaiter().GetResult();
                    pluginHost?.Dispose(); plugin?.Dispose();
                    if (streamDeclarationCleanupFailed)
                        throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified);
                    context?.Unload(); databaseOwner.CompleteRetirement();
                }
                catch
                {
                    // The process-owned manager preserves the original failed-init
                    // context/host/module. No later Program drain can credit an unload.
                    databaseOwner.RetainFailedRetirement(new object?[] { context, pluginHost, plugin, ex });
                }
            }
            var publicFailure = resourceFacetDeclared ? "Owned-database service initialization was refused or its retirement is unverified." : Error(ex);
            status.Add(new(manifest.Id, manifest.Name, manifest.Version, false, [], [], publicFailure));
            bindings.Add(manifest.Id, new(manifest.Id, manifest.Version, false, dependencies, publicFailure, generation));
            dependencyOutcomes[manifest.Id] = "failed";
        }
    }

    // Point-in-time policy observation, not atomic namespace exclusion. A null
    // held observation means the declaration was absent/undeclared, never that
    // a subsequently born stray file may join the fingerprint and be adopted.
    internal static void RequireJsonStreamDeclarationCurrent(string package, ServicePluginManifest manifest,
        HostDatabaseJsonStreamDeclaration? observed)
    {
        if (observed is not null) { observed.RequireCurrent(); return; }
        if (HostDatabaseJsonStreamDeclaration.Read(package, manifest))
            throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable);
    }

    private static bool ReleaseDatabaseDeclarations(ref HostDatabaseJsonStreamDeclaration? stream,
        ref HostDatabaseJsonStreamDeclaration? inventory)
    {
        var first = stream; stream = null; var second = inventory; inventory = null; var closed = true;
        try { first?.Dispose(); } catch { closed = false; }
        try { second?.Dispose(); } catch { closed = false; }
        return closed;
    }
    internal static void RequireInventoryDeclarationCurrent(string package, ServicePluginManifest manifest,
        HostDatabaseJsonStreamDeclaration? observed)
    {
        if (observed is not null) { observed.RequireCurrent(); return; }
        if (HostDatabaseJsonStreamDeclaration.ReadInventory(package, manifest))
            throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable);
    }

    internal static ServicePluginManifest InspectPackage(string package, string manifestPath,
        string? expectedId = null, bool requireMatchingDirectory = true)
    {
        var info = new FileInfo(manifestPath);
        if (info.Length is < 1 or > ServicePluginContract.MaxManifestBytes)
            throw new InvalidDataException("Service plugin manifest is empty or exceeds 64 KiB.");
        var manifestBytes = File.ReadAllBytes(manifestPath);
        if (manifestBytes.Length is < 1 or > ServicePluginContract.MaxManifestBytes)
            throw new InvalidDataException("Service plugin manifest changed size while it was being admitted.");
        using var document = JsonDocument.Parse(manifestBytes,
            new JsonDocumentOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Disallow });
        ValidateManifestShape(document.RootElement);
        ServicePluginManifest manifest;
        try
        {
            manifest = document.RootElement.Deserialize<ServicePluginManifest>(new JsonSerializerOptions(CerebralJson.Options)
            {
                PropertyNameCaseInsensitive = false, MaxDepth = 16,
                RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
            }) ?? throw new InvalidDataException("Service plugin manifest is empty.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Service plugin manifest contains unsupported or invalid fields.");
        }
        if (manifest.SchemaVersion is not (1 or 2) || manifest.Contract != ServicePluginContract.Id || manifest.ApiVersion != ServicePluginContract.Version)
            throw new InvalidDataException("Service plugin contract or API version is unsupported.");
        ValidateRequiredHostFacets(manifest);
        PluginFeatureRequirementsPolicy.RequireManifestFacet(manifest.SchemaVersion, 2,
            manifest.FeatureRequirements, manifest.RequiredHostFacets);
        ValidatePackageId(manifest.Id);
        if (manifest.Id == "cerebral.host") throw new InvalidDataException("The package ID is reserved by Cerebral's execution host.");
        if (expectedId is not null && manifest.Id != expectedId)
            throw new InvalidDataException("The selected service package does not match its lifecycle identity.");
        if (requireMatchingDirectory && !Path.GetFileName(package).Equals(manifest.Id, StringComparison.Ordinal))
            throw new InvalidDataException("Service plugin folder must match its manifest ID.");
        if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 100 || manifest.Name.Any(char.IsControl) ||
            !PluginVersion.TryParse(manifest.Version, out _) || string.IsNullOrWhiteSpace(manifest.EntryType) || manifest.EntryType.Length > 256)
            throw new InvalidDataException("Service plugin identity, version, or entry type is invalid.");
        if (manifest.Dependencies is null || manifest.Dependencies.Count > ServicePluginContract.MaxDependencies)
            throw new InvalidDataException("A service plugin may declare at most 32 dependencies.");
        if (manifest.PortableSettings is { } portableSettings)
            _ = ServicePluginPortableSettingsPolicy.Freeze(manifest.Id, manifest.Version, portableSettings);
        var dependencyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dependency in manifest.Dependencies)
        {
            if (dependency is null) throw new InvalidDataException("A service plugin dependency cannot be null.");
            ValidatePackageId(dependency.Id);
            if (!dependencyIds.Add(dependency.Id)) throw new InvalidDataException("Duplicate plugin dependency: " + dependency.Id);
            var exact = dependency.ExactVersion is not null;
            var minimum = dependency.MinimumVersion is not null;
            var maximum = dependency.MaximumVersionExclusive is not null;
            if (exact == (minimum || maximum) || exact && !PluginVersion.TryParse(dependency.ExactVersion, out _) ||
                minimum && !PluginVersion.TryParse(dependency.MinimumVersion, out _) ||
                maximum && !PluginVersion.TryParse(dependency.MaximumVersionExclusive, out _) ||
                minimum && maximum && PluginVersion.Parse(dependency.MinimumVersion!).CompareTo(PluginVersion.Parse(dependency.MaximumVersionExclusive!)) >= 0)
                throw new InvalidDataException("Dependency '" + dependency.Id + "' requires an exact SemVer or a nonempty minimum-inclusive/maximum-exclusive range.");
        }
        var assembly = ContainedPath(package, manifest.Assembly);
        if (!assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(assembly))
            throw new InvalidDataException("The declared service plugin assembly is missing or is not a DLL.");
        return manifest;
    }

    private static void ValidateManifestShape(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Service plugin manifest must be a JSON object.");
        RejectDuplicateManifestFields(root);
        if (root.TryGetProperty("featureRequirements", out var featureRequirements))
            _ = PluginFeatureRequirementsPolicy.Read(featureRequirements);
        RequireManifestMembers(root, "schemaVersion", "contract", "apiVersion", "id", "name", "version",
            "description", "assembly", "entryType");
        if (!root.TryGetProperty("schemaVersion", out var schemaElement) || !schemaElement.TryGetInt32(out var schema))
            throw new InvalidDataException("Service plugin manifest schemaVersion is required and must be an integer.");
        if (schema == 1 && root.TryGetProperty("portableSettings", out _))
            throw new InvalidDataException("Service manifest schema 1 cannot declare portable settings, including null.");
        if (schema == 1 && root.TryGetProperty("requiredHostFacets", out _))
            throw new InvalidDataException("Service manifest schema 1 cannot declare required host facets.");
        if (root.TryGetProperty("requiredHostFacets", out var requiredHostFacets))
        {
            if (requiredHostFacets.ValueKind != JsonValueKind.Array ||
                requiredHostFacets.GetArrayLength() is < 1 or > ServicePluginContract.MaxRequiredHostFacets)
                throw new InvalidDataException("requiredHostFacets must contain between 1 and 8 facet names.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in requiredHostFacets.EnumerateArray())
            {
                var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (name is null || name.Length is < 1 or > 128 ||
                    name.Any(character => character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '/')))
                    throw new InvalidDataException("requiredHostFacets contains an invalid bounded facet name.");
                if (!names.Add(name))
                    throw new InvalidDataException("requiredHostFacets contains a duplicate facet name.");
            }
        }
        if (root.TryGetProperty("dependencies", out var dependencies))
        {
            if (dependencies.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Service plugin dependencies must be an array.");
            foreach (var dependency in dependencies.EnumerateArray())
            {
                if (dependency.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Service plugin dependencies must be objects.");
                RequireManifestMembers(dependency, "id", "optional");
            }
        }
        if (root.TryGetProperty("portableSettings", out var portable))
        {
            if (portable.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Service plugin portableSettings must be an object.");
            RequireManifestMembers(portable, "version", "fields");
            if (!portable.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Service plugin portableSettings fields must be an array.");
            foreach (var field in fields.EnumerateArray())
            {
                if (field.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Portable setting declarations must be objects.");
                RequireManifestMembers(field, "name", "type");
            }
        }
    }

    private static void RequireManifestMembers(JsonElement value, params string[] names)
    {
        foreach (var name in names)
            if (!value.TryGetProperty(name, out _))
                throw new InvalidDataException("Service plugin manifest omits a required contract field.");
    }

    private static void ValidateRequiredHostFacets(ServicePluginManifest manifest)
    {
        if (manifest.RequiredHostFacets is null) return;
        foreach (var facet in manifest.RequiredHostFacets)
            if (!(facet == ServicePluginContract.ScalarGenerationHostFacetV1 &&
                  typeof(IServiceScalarGenerationHostV1).IsAssignableFrom(typeof(Host))) &&
                !(facet == ServicePluginContract.DependencyAvailabilityHostFacetV1 &&
                  typeof(IServicePluginDependencyHostV1).IsAssignableFrom(typeof(Host))) &&
                !(facet == PluginFeatureContractV1.RequiredHostFacet &&
                  typeof(IServicePluginFeatureHostV1).IsAssignableFrom(typeof(Host))) &&
                !(facet == PluginFeatureWorkflowV1.RequiredHostFacet &&
                  typeof(IWorkflowCommandPreparationHost).IsAssignableFrom(typeof(WorkerPluginFeatureAdmission))) &&
                !(facet == PluginFeatureContinuationV1.RequiredHostFacet &&
                  typeof(IWorkflowCommandContinuationHost).IsAssignableFrom(typeof(WorkerPluginFeatureAdmission))) &&
                !(facet == ServiceOwnedDatabaseContractV1.RequiredHostFacet &&
                  typeof(IServiceOwnedDatabaseHostV1).IsAssignableFrom(typeof(Host))) &&
                !(facet == ServiceOwnedDatabaseJsonStreamContractV1.RequiredHostFacet &&
                  typeof(IServiceOwnedDatabaseJsonStreamHostV1).IsAssignableFrom(typeof(Host))) &&
                !(facet == ServiceOwnedDatabaseInventoryContractV1.RequiredHostFacet &&
                  typeof(IServiceOwnedDatabaseInventoryHostV1).IsAssignableFrom(typeof(Host))))
                throw new InvalidDataException("Required service host facet '" + facet + "' is unavailable on this Worker. Select a compatible Core/Worker cohort before staging this package.");
    }

    private static void RejectDuplicateManifestFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Service plugin manifest contains duplicate fields.");
                RejectDuplicateManifestFields(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicateManifestFields(item);
    }

    private static void ValidateContributions(IReadOnlyList<ToolDescriptor> tools, IReadOnlyList<string> operations)
    {
        if (tools.Count > 128 || operations.Count > 128) throw new InvalidDataException("A service plugin may contribute at most 128 tools and 128 owner commands.");
        foreach (var tool in tools)
            if (ToolDispatcher.IsHostToolName(tool.Name))
                throw new InvalidDataException("Service tool name is reserved by the execution host: " + tool.Name);
        foreach (var operation in operations)
            if (CommandDispatcher.IsHostOperationName(operation))
                throw new InvalidDataException("Service command namespace is reserved by the execution host: " + operation);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in tools.Select(x => x.Name).Concat(operations))
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 200 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                throw new InvalidDataException("Service contribution names require bounded letters, digits, dots, hyphens, or underscores.");
            if (value is "sdk" or "jobs.workflow" || value.StartsWith("sdk.", StringComparison.Ordinal) ||
                value.StartsWith("jobs.workflow.", StringComparison.Ordinal))
                throw new InvalidDataException("Service contribution name is reserved by the execution host: " + value);
            if (!names.Add(value)) throw new InvalidDataException("Duplicate service contribution: " + value);
        }
    }

    private static ToolDescriptor FreezeTool(ToolDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.InputSchema.ValueKind != JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(descriptor.InputSchema.GetRawText()) > 64 * 1024)
            throw new InvalidDataException("Service tool schema must be a JSON object of at most 64 KiB.");
        return descriptor with
        {
            InputSchema = descriptor.InputSchema.Clone(),
            PrerequisiteTools = Array.AsReadOnly(descriptor.PrerequisiteTools.ToArray()),
            ActivationTools = Array.AsReadOnly(descriptor.ActivationTools.ToArray()),
            Feature = descriptor.Feature?.Freeze(descriptor.InputSchema)
        };
    }

    private static string ContainedPath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathFullyQualified(relative) || relative.Contains('\0'))
            throw new InvalidDataException("Service plugin assembly must be a relative package path.");
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Service plugin assembly leaves its package folder.");
        for (var current = full; current.Length >= fullRoot.Length; current = Path.GetDirectoryName(current)!)
        {
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Service plugin assembly paths cannot traverse linked package entries.");
            if (current == fullRoot) break;
        }
        return full;
    }

    internal static void ValidatePackageId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Length > 100 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new InvalidDataException("Service plugin IDs require 1-100 letters, digits, dots, hyphens, or underscores.");
    }

    private static string Error(Exception ex) => (ex is TargetInvocationException { InnerException: { } inner } ? inner : ex).Message;

    private static IResponseOutputHook Snapshot(string owner, IResponseOutputHook hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var descriptor = Snapshot(owner, hook.Descriptor, OutputHookBoundary.ResponseBeforeCommit);
        return new ResponseHookSnapshot(hook, descriptor);
    }

    private static ICommittedOutputObserver Snapshot(string owner, ICommittedOutputObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var descriptor = Snapshot(owner, observer.Descriptor, OutputHookBoundary.OutputAfterCommit);
        return new OutputObserverSnapshot(observer, descriptor);
    }

    private static OutputHookDescriptor Snapshot(string owner, OutputHookDescriptor? descriptor, OutputHookBoundary boundary)
    {
        if (descriptor is null || descriptor.Boundary != boundary ||
            !descriptor.Id.StartsWith(owner + ":", StringComparison.Ordinal))
            throw new InvalidDataException("Response/output hook identity and boundary must belong to its service package.");
        return new(descriptor.Id, descriptor.Version, descriptor.Boundary,
            descriptor.Before, descriptor.After, descriptor.Timeout);
    }

    public void Dispose()
    {
        ServiceWorkflowContextRegistration[] retiring;
        LoadedPlugin[] retiringPlugins;
        lock (contextContributionGate)
        {
            if (disposed) return;
            foreach (var item in loaded) item.Host.DatabaseOwner?.RejectReentrantClose();
            foreach (var item in loaded) item.Host.DatabaseOwner?.CloseEntry();
            Volatile.Write(ref disposed, true);
            retiring = contextContributions.ToArray();
            contextContributions.Clear();
            retiringPlugins = loaded.ToArray();
            // Close subscriptions before dropping the current-instance registry. This
            // is metadata only; no cancellation, package callback or teardown runs here.
            foreach (var item in retiringPlugins)
            {
                item.Host.CloseCommittedRootUserInputSubscription();
                item.FeatureLifetime.Close();
            }
            committedRootUserInputSettlement = Task.WhenAll(retiringPlugins
                .Where(RetainsInputLease)
                .Select(item => item.Host.CommittedRootUserInputRetirement));
        }
        // Preserve the existing context lifetime boundary before any observer package
        // can dispose/unload, including when it has no input-observation leases.
        foreach (var contribution in retiring) contribution.Retire();
        // Observer and settings-refresh callbacks can ignore cancellation. Queue
        // package teardown only after their actual host leases finish.
        List<Exception>? retirementFailures = null;
        foreach (var item in retiringPlugins.Reverse())
        {
            try
            {
                item.FeatureLifetime.Retire(() =>
                {
                    if (RetainsInputLease(item)) item.Host.RetireCommittedRootUserInput(() => DisposeObserverLoadedPlugin(item));
                    else DisposeLoadedPlugin(item);
                });
            }
            catch (Exception error)
            {
                item.Host.DatabaseOwner?.RetainFailedRetirement(item);
                (retirementFailures ??= []).Add(error);
            }
        }
        lock (contextContributionGate) { loaded.Clear(); commands.Clear(); settingsPolicies.Clear(); featureProviders.Clear(); featureDefinitions.Clear(); }
        if (retirementFailures is not null) throw new AggregateException("Service retirement is unverified.", retirementFailures);
    }

    private static bool RetainsInputLease(LoadedPlugin item) =>
        item.Plugin is IServiceCommittedRootUserInputObserver or IServiceOwnSettingsRefresh;

    private static void DisposeLoadedPlugin(LoadedPlugin item)
    {
        if (item.Host.DatabaseOwner is not { } owner)
        {
            item.Host.Dispose();
            try { item.Plugin.Dispose(); } catch { }
            item.Context.Unload(); return;
        }
        try
        {
            owner.CloseAsync().GetAwaiter().GetResult();
            item.Host.Dispose(); item.Plugin.Dispose(); item.Context.Unload(); owner.CompleteRetirement();
        }
        catch
        {
            owner.RetainFailedRetirement(item);
            throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified);
        }
    }

    // Observer retirement reports each failed boundary and attempts all three steps.
    // Raw package/diagnostic exceptions may contain private values and are never retained.
    private static void DisposeObserverLoadedPlugin(LoadedPlugin item)
    {
        if (item.Host.DatabaseOwner is not null) { DisposeLoadedPlugin(item); return; }
        var failures = new List<string>(3);
        try { item.Host.Dispose(); }
        catch (Exception) { failures.Add("observer-host-dispose-failed"); }
        try { item.Plugin.Dispose(); }
        catch (Exception) { failures.Add("observer-plugin-dispose-failed"); }
        try { item.Context.Unload(); }
        catch (Exception) { failures.Add("observer-context-unload-failed"); }
        if (failures.Count != 0) throw new CommittedRootUserInputRetirementException(failures);
    }

    private sealed class CommittedRootUserInputRetirementException(IReadOnlyList<string> codes)
        : InvalidOperationException("Input observer package teardown failed: " + string.Join(", ", codes))
    {
        internal IReadOnlyList<string> Codes { get; } = Array.AsReadOnly(codes.ToArray());
    }

    private static bool IsCurrentLoadedPlugin(LoadedPlugin item, ServicePluginPackageBinding current) =>
        current.Loaded && current.Id == item.PackageBinding.Id && current.Version == item.PackageBinding.Version &&
        current.Generation == item.PackageBinding.Generation && current.Dependencies.SequenceEqual(item.PackageBinding.Dependencies);

    // Core attaches this private adapter after constructing the existing runtime.
    // Only host-frozen metadata is read while either runtime or subscription gate is held.
    private sealed class CommittedRootUserInputRuntimeGate(ServicePluginRuntime owner) : ICommittedRootUserInputDeliveryGate
    {
        public IReadOnlyList<CommittedRootUserInputObserverTarget> EligibleObservers(CommittedRootUserInputSource source)
        {
            ArgumentNullException.ThrowIfNull(source);
            lock (owner.contextContributionGate)
            {
                if (owner.disposed) return [];
                var result = new List<CommittedRootUserInputObserverTarget>();
                foreach (var item in owner.loaded.OrderBy(item => item.Host.PluginId, StringComparer.Ordinal))
                {
                    if (item.Plugin is not IServiceCommittedRootUserInputObserver ||
                        !owner.bindings.TryGetValue(item.Host.PluginId, out var binding) || !IsCurrentLoadedPlugin(item, binding) ||
                        string.IsNullOrEmpty(binding.Generation) ||
                        !item.Host.HasCommittedRootUserInputSubscription(source.ProfileId)) continue;
                    result.Add(new(binding.Id, binding.Generation, item.InstanceToken));
                    if (result.Count == CommittedRootUserInputDelivery.MaximumObserverModules) break;
                }
                return Array.AsReadOnly(result.ToArray());
            }
        }

        public ICommittedRootUserInputCallbackLease? TryAcquire(
            CommittedRootUserInputObserverTarget target, CommittedRootUserInputSource source)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(source);
            LoadedPlugin? item;
            IServiceCommittedRootUserInputObserver? observer;
            lock (owner.contextContributionGate)
            {
                if (owner.disposed || !owner.bindings.TryGetValue(target.PackageId, out var binding) ||
                    !binding.Loaded || binding.Generation != target.Generation) return null;
                item = owner.loaded.SingleOrDefault(candidate => candidate.Host.PluginId == target.PackageId &&
                    ReferenceEquals(candidate.InstanceToken, target.InstanceToken));
                observer = item?.Plugin as IServiceCommittedRootUserInputObserver;
                if (item is null || observer is null || !IsCurrentLoadedPlugin(item, binding)) return null;
            }
            ICommittedRootUserInputCallbackLease? Acquire(ScopedPluginSettingsAdmissionView? view)
            {
                lock (owner.contextContributionGate)
                {
                    if (owner.disposed || !owner.bindings.TryGetValue(target.PackageId, out var current) ||
                        !current.Loaded || current.Generation != target.Generation ||
                        !owner.loaded.Any(candidate => ReferenceEquals(candidate, item)) ||
                        !IsCurrentLoadedPlugin(item, current)) return null;
                    return item.Host.TryAcquireCommittedRootUserInput(observer, source, view);
                }
            }
            // The generic observer facet has no central-settings dependency.
            // Host acquisition rechecks the mode under its metadata gate, so a
            // concurrent generic-to-source-bound switch refuses this null view.
            if (!item.Host.HasRevisionBoundInputSubscription) return Acquire(null);
            // For source-bound mode, StateStore precedes runtime and host gates.
            // The sealed view contains metadata only; no package callback or
            // arbitrary settings getter runs under those gates.
            return item.Host.WithSourceBoundSettingsView<ICommittedRootUserInputCallbackLease?>(
                view => Acquire(view));
        }
    }

    private static int ContextDescriptorBytes(WorkflowContextContributionDescriptor descriptor,
        WorkflowToolContextProjectionDescriptor? projection) => checked(
            Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(descriptor, ContextDescriptorJson)) +
            (projection is null ? 0 : Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(projection, ContextDescriptorJson))));

    private static WorkflowContextContributionDescriptor FreezeContextDescriptor(ServicePluginPackageBinding binding,
        WorkflowContextContributionDescriptor descriptor)
    {
        if (descriptor is null || descriptor.SchemaVersion is not (WorkflowContextContributionContract.SchemaVersion or
                WorkflowToolContextProjectionContract.RequiredContributionDescriptorSchemaVersion) ||
            descriptor.Id is null || descriptor.Id.Length > 256 || !descriptor.Id.StartsWith(binding.Id + ":", StringComparison.Ordinal) ||
            !Enum.IsDefined(descriptor.HistoryProjection) || descriptor.Provider is null || descriptor.LegacyFormats is null)
            throw new InvalidDataException("Context contribution descriptor is invalid.");
        var local = descriptor.Id[(binding.Id.Length + 1)..];
        if (local.Length == 0 || local[0] is not (>= 'a' and <= 'z') ||
            local.Any(value => value is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-')) ||
            local.Split(['.', '_', '-']).Any(value => value.Length == 0))
            throw new InvalidDataException("Context contribution identity must belong to its package.");
        var provider = descriptor.Provider;
        if (provider.Id is null || provider.Id.Length > 256 || provider.Description is null || provider.Description.Length > 4096 ||
            provider.SupportedReferenceKinds is null || provider.SupportedReferenceKinds.Count > Cerebral.Contracts.Context.ContextProviderContract.MaximumReferenceKinds)
            throw new InvalidDataException("Context contribution provider metadata is invalid.");
        var kinds = provider.SupportedReferenceKinds.Take(Cerebral.Contracts.Context.ContextProviderContract.MaximumReferenceKinds + 1).ToArray();
        if (kinds.Length != provider.SupportedReferenceKinds.Count || kinds.Length > Cerebral.Contracts.Context.ContextProviderContract.MaximumReferenceKinds)
            throw new InvalidDataException("Context contribution provider kinds exceed their bound.");
        var formats = descriptor.LegacyFormats.Take(WorkflowContextContributionContract.MaximumLegacyFormats + 1).ToArray();
        if (formats.Length != descriptor.LegacyFormats.Count || formats.Length > WorkflowContextContributionContract.MaximumLegacyFormats)
            throw new InvalidDataException("Context legacy formats exceed their bound.");
        var editions = new HashSet<int>();
        var frozen = new List<WorkflowContextLegacyFormat>();
        foreach (var format in formats)
        {
            if (format is null || format.SnapshotVersion < 1 || !editions.Add(format.SnapshotVersion) ||
                format.Fields is null || format.Fields.Count is < 1 or > WorkflowContextContributionContract.MaximumLegacyFields)
                throw new InvalidDataException("Context legacy format metadata is invalid.");
            var fields = format.Fields.Take(WorkflowContextContributionContract.MaximumLegacyFields + 1).ToArray();
            if (fields.Length != format.Fields.Count || fields.Length > WorkflowContextContributionContract.MaximumLegacyFields ||
                fields.Any(field => string.IsNullOrWhiteSpace(field) || field.Length > 128 || field.Any(char.IsControl) ||
                    new UTF8Encoding(false, true).GetByteCount(field) > 512) ||
                fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length)
                throw new InvalidDataException("Context legacy fields are invalid.");
            // Reserved field vocabulary and supported snapshot editions are host-owned policy.
            frozen.Add(new(format.SnapshotVersion, Array.AsReadOnly(fields)));
        }
        return descriptor with
        {
            Provider = provider with { SupportedReferenceKinds = Array.AsReadOnly(kinds) },
            LegacyFormats = Array.AsReadOnly(frozen.ToArray())
        };
    }

    internal bool IsCurrentContribution(object instanceToken, ServicePluginPackageBinding expected)
    {
        lock (contextContributionGate)
            return !disposed && loaded.Any(value => ReferenceEquals(value.InstanceToken, instanceToken)) &&
                bindings.TryGetValue(expected.Id, out var current) && current.Loaded &&
                current.Version == expected.Version && current.Generation == expected.Generation &&
                current.Dependencies.SequenceEqual(expected.Dependencies);
    }

    private sealed record LoadedPlugin(PluginLoadContext Context, IServicePlugin Plugin, Host Host,
        IReadOnlyList<IToolExtension> Tools, IReadOnlyList<string> ToolNames, IWorkflowModule? WorkflowModule,
        IReadOnlyList<IResponseOutputHook> ResponseHooks, IReadOnlyList<ICommittedOutputObserver> OutputObservers,
        IReadOnlyList<IWorkflowAuditAdapter> WorkflowAuditors, object InstanceToken,
        LoadedWorkflowPortableSettings? WorkflowPortableSettings, ServicePluginPackageBinding PackageBinding,
        WorkerPluginFeatureLifetime FeatureLifetime, string? ContentFingerprint, bool LiveCompatible);
    private sealed class Candidate(string package, ServicePluginManifest manifest, string generation)
    {
        public string Package { get; } = package;
        public ServicePluginManifest Manifest { get; } = manifest;
        public string Generation { get; } = generation;
        public string? Error { get; set; }
    }

    private class FeatureDefinition(ServicePluginRuntime owner, IPluginFeatureWorkflowDefinitionV1 inner,
        WorkflowDefinitionDescriptor descriptor, WorkerPluginFeatureDefinition source) : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = descriptor;
        public WorkflowStep Advance(WorkflowRun snapshot) =>
            (owner.featureHost ?? throw new NotSupportedException("The actual serial feature host is unavailable."))
                .InvokeFeatureDefinition(source, inner, snapshot);
    }

    private sealed class PreparedFeatureDefinition(ServicePluginRuntime owner, IPluginFeatureWorkflowDefinitionV1 inner,
        WorkflowDefinitionDescriptor descriptor, WorkerPluginFeatureDefinition source,
        IWorkflowPreparedRejectionSupport support) : FeatureDefinition(owner, inner, descriptor, source),
            IWorkflowPreparedRejectionSupport
    {
        public bool CanRejectPrepared(WorkflowRun snapshot)
        {
            // Preserve only an interface the actual definition supplied. This check adds
            // no filesystem or provider observation to the existing pure rejection policy.
            if (!source.Lifetime.IsCurrent) return false;
            using var held = source.Lifetime.Acquire();
            return support.CanRejectPrepared(snapshot);
        }
    }

    private sealed record WorkflowModuleSnapshot(string Id, IReadOnlyList<IWorkflowDefinition> Workflows,
        IReadOnlyList<IWorkflowCommandHandler> Commands) : IWorkflowModule;
    private sealed record ToolExtensionSnapshot(ServicePluginRuntime Owner, IToolExtension Inner,
        IReadOnlyList<ToolDescriptor> Tools, string PackageId, string Version, string Generation,
        object InstanceToken, WorkerPluginFeatureLifetime Lifetime,
        HostOwnedDatabaseResources.PackageOwner? DatabaseOwner = null) : IToolExtension, IManagedInternetToolProvider
    {
        // Preserve the provider's explicit web-gate capability through the existing descriptor snapshot.
        // An older/unaware provider stays version zero and cannot acquire a raw-network fallback.
        public int ManagedInternetVersion => Inner is IManagedInternetToolProvider provider
            ? provider.ManagedInternetVersion : 0;

        public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken)
        {
            using var lifetime = Lifetime.Acquire();
            using var callback = WorkerPluginFeatureDispatch.Current is not null && Owner.featureHost is { } host
                ? host.EnterServiceCallback(PackageId, Version, Generation, InstanceToken, Lifetime, context) : null;
            if (callback is not null) Owner.featureHost!.OnServiceToolDispatch(PackageId, InstanceToken, context);
            return await (DatabaseOwner is null ? Inner.ExecuteAsync(call, context, cancellationToken) :
                DatabaseOwner.ToolAsync(() => Inner.ExecuteAsync(call, context, cancellationToken))).ConfigureAwait(false);
        }
    }
    private sealed record ResourceCommandExtension(HostOwnedDatabaseResources.PackageOwner Owner,
        IServiceCommandExtension Inner, IReadOnlyList<string> Operations) : IServiceCommandExtension
    {
        public Task<object?> ExecuteAsync(string operation, JsonElement arguments, CancellationToken cancellationToken) =>
            Owner.CommandAsync(() => Inner.ExecuteAsync(operation, arguments, cancellationToken));
    }
    private class FeatureCommandHandler(ServicePluginRuntime owner, IWorkflowCommandHandler inner,
        string packageId, string version, string generation, object instanceToken,
        WorkerPluginFeatureLifetime lifetime) : IWorkflowCommandHandler
    {
        public WorkflowCommandDescriptor Descriptor => inner.Descriptor;
        public string? GetFailureBudgetKey(WorkflowCommandContext context) => inner.GetFailureBudgetKey(context);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token) => Invoke(context, false, token);
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token) => Invoke(context, true, token);
        private async Task<WorkflowCommandResult> Invoke(WorkflowCommandContext context, bool reconcile, CancellationToken token)
        {
            using var held = lifetime.Acquire();
            using var callback = WorkerPluginFeatureDispatch.Current is not null && owner.featureHost is { } host
                ? host.EnterServiceCallback(packageId, version, generation, instanceToken, lifetime) : null;
            if (!reconcile && callback is not null) owner.featureHost?.OnPreparedFeatureProviderDispatch(packageId, instanceToken, context);
            return await (reconcile ? inner.ReconcileAsync(context, token) : inner.ExecuteAsync(context, token)).ConfigureAwait(false);
        }
    }
    private sealed class FeatureContextHandler(ServicePluginRuntime owner, IContextProviderCommandHandler inner,
        string packageId, string version, string generation, object instanceToken,
        WorkerPluginFeatureLifetime lifetime) : FeatureCommandHandler(owner, inner, packageId, version, generation, instanceToken, lifetime), IContextProviderCommandHandler
    { public ContextProviderDescriptor Provider => inner.Provider; }
    private sealed record ResponseHookSnapshot(IResponseOutputHook Inner, OutputHookDescriptor Descriptor) : IResponseOutputHook
    {
        public ValueTask<ResponseOutputHookResult> InvokeAsync(ResponseOutputHookContext context, CancellationToken cancellationToken) =>
            Inner.InvokeAsync(context, cancellationToken);
    }
    private sealed record OutputObserverSnapshot(ICommittedOutputObserver Inner, OutputHookDescriptor Descriptor) : ICommittedOutputObserver
    {
        public ValueTask<OutputObserverResult> ObserveAsync(CommittedOutputContext context, CancellationToken cancellationToken) =>
            Inner.ObserveAsync(context, cancellationToken);
    }
    private sealed partial class Host(string pluginId, string packageDirectory, string dataDirectory,
        IReadOnlyList<ServicePluginDependencyBinding> dependencies, EventHub events,
        IScopedPluginSettings? settings, Action<string>? settingsCommitted = null,
        ServicePluginRuntime? featureOwner = null, object? featureInstanceToken = null,
        HostOwnedDatabaseResources.PackageOwner? databaseOwner = null) : IServicePluginHost,
            IServiceEngineDiagnosticsHost, IServiceScalarGenerationHostV1, IServicePluginSettingsHost,
            IServiceCommittedRootUserInputHost, IServiceSourceBoundBackgroundHost, IServicePluginDependencyHostV1,
            IServicePluginFeatureHostV1, IServiceOwnedDatabaseHostV1, IServiceOwnedDatabaseJsonStreamHostV1, IServiceOwnedDatabaseInventoryHostV1, IDisposable
    {
        internal HostOwnedDatabaseResources.PackageOwner? DatabaseOwner => databaseOwner;
        public OwnedDatabaseCapabilityV1 DatabaseCapability => databaseOwner?.Capability ??
            throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable);
        public IServiceOwnedDatabaseLibraryV1 AcquireDatabaseLibrary(string declaredLibraryId) =>
            (databaseOwner ?? throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable)).Acquire(declaredLibraryId);
        // Like the base facet, interface presence denotes host support only.
        // Actual package admission is required even on an otherwise compatible Host.
        public OwnedDatabaseJsonStreamCapabilityV1 DatabaseJsonStreamCapability =>
            (databaseOwner ?? throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable)).StreamCapability;
        public IServiceOwnedDatabaseJsonStreamLibraryV1 AcquireDatabaseJsonStreamLibrary(string declaredLibraryId) =>
            (databaseOwner ?? throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable)).AcquireStream(declaredLibraryId);
        public OwnedDatabaseInventoryCapabilityV1 DatabaseInventoryCapability =>
            (databaseOwner ?? throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable)).InventoryCapability;
        public IServiceOwnedDatabaseInventoryLibraryV1 AcquireDatabaseInventoryLibrary(string declaredLibraryId) =>
            (databaseOwner ?? throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable)).AcquireInventory(declaredLibraryId);
        private readonly Action<string>? settingsCommittedCallback = settingsCommitted;
        private WorkerPluginFeatureAdmission FeatureHost => featureOwner?.featureHost ??
            throw new NotSupportedException("No actual Worker feature execution host is composed.");
        private IWorkerPluginFeatureCaller FeatureCaller => FeatureHost.RequireServiceCaller(pluginId,
            featureInstanceToken ?? throw new UnauthorizedAccessException("The loaded service instance is unavailable."));
        public Task<PluginFeatureReceiptV1> ProposeAsync(PluginFeatureProposalV1 proposal, CancellationToken cancellationToken = default) =>
            FeatureHost.ProposeAsync(FeatureCaller, proposal, cancellationToken);
        public Task<PluginFeatureReceiptV1> InspectIntentAsync(PluginFeatureIntentLookupV1 lookup, CancellationToken cancellationToken = default) =>
            FeatureHost.InspectIntentAsync(FeatureCaller, lookup, cancellationToken);
        public Task<PluginFeatureReceiptV1> RequestCancellationAsync(PluginFeatureIntentLookupV1 lookup, CancellationToken cancellationToken = default) =>
            FeatureHost.RequestCancellationAsync(FeatureCaller, lookup, cancellationToken);
        private ScopedPluginSettingsAccess? sourceBoundSettingsAccess => settings as ScopedPluginSettingsAccess;
        private EventHub sourceBoundEvents => events;
        private readonly object diagnosticGate = new();
        private readonly List<IEngineDiagnosticSubscription> diagnosticLeases = [];
        private readonly List<IScalarGenerationSubscriptionV1> scalarGenerationLeases = [];
        private bool stopped;
        private Func<ServicePluginDependencySnapshot>? dependencySnapshot;
        internal void BindDependencySnapshot(Func<ServicePluginDependencySnapshot> read) => dependencySnapshot = read;
        public ServicePluginDependencySnapshot GetDependencySnapshot()
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            return (dependencySnapshot ?? throw new NotSupportedException("Dependency observation is not bound."))();
        }
        private readonly object inputObservationGate = new();
        private HashSet<string> inputObservationProfiles = new(StringComparer.Ordinal);
        private bool inputObservationEnabled;
        private long? sourceBoundExpectedSettingsRevision;
        private bool inputObservationRetired;
        private int inputObservationLeases;
        private Action? inputObservationCleanup;
        private bool inputObservationCleanupStarted;
        private readonly TaskCompletionSource inputObservationRetirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task CommittedRootUserInputRetirement => inputObservationRetirement.Task;

        public void SetCommittedRootUserInputSubscription(bool enabled, IReadOnlyList<string> sourceProfileIds)
        {
            ArgumentNullException.ThrowIfNull(sourceProfileIds);
            var profiles = new List<string>();
            var membership = new HashSet<string>(StringComparer.Ordinal);
            // A caller owns this collection and its enumerator. Read at most1025
            // entries and never execute its Count/getters/enumerator under host gates.
            foreach (var id in sourceProfileIds)
            {
                if (profiles.Count == 1024)
                    throw new ArgumentException("Input observation subscription exceeds its metadata ID bound.", nameof(sourceProfileIds));
                if (string.IsNullOrEmpty(id) || id.Length > 128 || id == "*" ||
                    id.Any(value => char.IsWhiteSpace(value) || char.IsControl(value)) || !membership.Add(id))
                    throw new ArgumentException("Input observation requires unique exact bounded profile IDs without wildcards, whitespace or control characters.", nameof(sourceProfileIds));
                profiles.Add(id);
            }
            if (enabled && profiles.Count == 0)
                throw new ArgumentException("An enabled input observation subscription requires an exact source profile.", nameof(sourceProfileIds));
            if (JsonSerializer.SerializeToUtf8Bytes(new { enabled, sourceProfileIds = profiles.ToArray() }, CerebralJson.Options).Length >
                SettingsPreferenceContract.MaximumPluginValuesUtf8Bytes)
                throw new ArgumentException("Input observation subscription exceeds its serialized metadata byte bound.", nameof(sourceProfileIds));
            lock (inputObservationGate)
            {
                ObjectDisposedException.ThrowIf(inputObservationRetired, this);
                inputObservationProfiles = membership;
                inputObservationEnabled = enabled;
                sourceBoundExpectedSettingsRevision = null;
            }
        }

        internal bool HasCommittedRootUserInputSubscription(string sourceProfileId)
        {
            lock (inputObservationGate)
                return !inputObservationRetired && inputObservationEnabled && inputObservationProfiles.Contains(sourceProfileId);
        }

        internal ICommittedRootUserInputCallbackLease? TryAcquireCommittedRootUserInput(
            IServiceCommittedRootUserInputObserver observer, CommittedRootUserInputSource source,
            ScopedPluginSettingsAdmissionView? settingsView)
        {
            lock (inputObservationGate)
            {
                if (inputObservationRetired || !inputObservationEnabled ||
                    !inputObservationProfiles.Contains(source.ProfileId)) return null;
                if (sourceBoundExpectedSettingsRevision is { } expected)
                {
                    if (settingsView is null || settingsView.Revision != expected ||
                        !settingsView.HasActive) return null;
                }
                else if (settingsView is not null)
                    return null; // The mode changed after the settings read.
                var lease = new CommittedRootUserInputCallbackLease(this, observer, source);
                inputObservationLeases++;
                return lease;
            }
        }

        internal void CloseCommittedRootUserInputSubscription()
        {
            lock (inputObservationGate)
            {
                inputObservationRetired = true;
                inputObservationEnabled = false;
                inputObservationProfiles.Clear();
            }
        }

        internal void RetireCommittedRootUserInput(Action cleanup)
        {
            Action? ready;
            lock (inputObservationGate)
            {
                inputObservationRetired = true;
                inputObservationEnabled = false;
                inputObservationProfiles.Clear();
                inputObservationCleanup ??= cleanup;
                ready = TakeCommittedRootUserInputCleanup();
            }
            QueueCommittedRootUserInputCleanup(ready);
        }

        private Action? TakeCommittedRootUserInputCleanup()
        {
            if (!inputObservationRetired || inputObservationLeases != 0 ||
                inputObservationCleanupStarted || inputObservationCleanup is null) return null;
            inputObservationCleanupStarted = true;
            var cleanup = inputObservationCleanup;
            inputObservationCleanup = null;
            return cleanup;
        }

        private void ReleaseCommittedRootUserInputLease()
        {
            Action? ready;
            lock (inputObservationGate)
            {
                inputObservationLeases--;
                ready = TakeCommittedRootUserInputCleanup();
            }
            QueueCommittedRootUserInputCleanup(ready);
        }

        private void QueueCommittedRootUserInputCleanup(Action? cleanup)
        {
            if (cleanup is null) return;
            // No package teardown or cancellation handler runs on a host-gate stack.
            _ = Task.Run(() =>
            {
                try { cleanup(); inputObservationRetirement.TrySetResult(); }
                catch (CommittedRootUserInputRetirementException error)
                {
                    inputObservationRetirement.TrySetException(error);
                }
                catch (Exception)
                {
                    inputObservationRetirement.TrySetException(new CommittedRootUserInputRetirementException(
                        ["observer-retirement-cleanup-failed"]));
                }
            });
        }

        private sealed class CommittedRootUserInputCallbackLease(Host owner,
            IServiceCommittedRootUserInputObserver observer, CommittedRootUserInputSource source)
            : ICommittedRootUserInputCallbackLease
        {
            private readonly object gate = new();
            private Host? currentOwner = owner;
            private IServiceCommittedRootUserInputObserver? currentObserver = observer;
            private bool invoked;
            private bool completed;
            private bool disposeRequested;

            public ValueTask InvokeAsync(CommittedRootUserInputObservation observation, CancellationToken token)
            {
                ArgumentNullException.ThrowIfNull(observation);
                IServiceCommittedRootUserInputObserver callback;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposeRequested, this);
                    if (invoked) throw new InvalidOperationException("An input observer lease can invoke only once.");
                    if (observation.Source != source)
                        throw new InvalidOperationException("The input observation does not match its acquired source.");
                    invoked = true;
                    callback = currentObserver!;
                }
                return InvokeCoreAsync(callback, observation, token);
            }

            private async ValueTask InvokeCoreAsync(IServiceCommittedRootUserInputObserver callback,
                CommittedRootUserInputObservation observation, CancellationToken token)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    await callback.ObserveCommittedRootUserInputAsync(observation, token).ConfigureAwait(false);
                }
                finally
                {
                    Host? release;
                    lock (gate) { completed = true; release = TakeOwnerIfFinished(); }
                    release?.ReleaseCommittedRootUserInputLease();
                }
            }

            private Host? TakeOwnerIfFinished()
            {
                if (!disposeRequested || invoked && !completed) return null;
                var release = currentOwner;
                currentOwner = null;
                currentObserver = null;
                return release;
            }

            public void Dispose()
            {
                Host? release;
                lock (gate)
                {
                    if (disposeRequested) return;
                    disposeRequested = true;
                    release = TakeOwnerIfFinished();
                }
                release?.ReleaseCommittedRootUserInputLease();
            }
        }

        public IScopedPluginSettings Settings => new HostSettingsAccess(this,
            settings ?? throw new InvalidOperationException("Package settings storage is unavailable."));
        private sealed class HostSettingsAccess(Host host, IScopedPluginSettings inner) : IScopedPluginSettings, IScopedPluginSettingsTransfer
        {
            public PluginSettingsState Get(string scope = SettingsPreferenceContract.GlobalScope, string? scopeId = null)
            {
                lock (host.diagnosticGate)
                {
                    ObjectDisposedException.ThrowIf(host.stopped, host);
                    return inner.Get(scope, scopeId);
                }
            }
            public PluginSettingsSaveResult Save(int settingsVersion, JsonElement values, long expectedRevision,
                string scope = SettingsPreferenceContract.GlobalScope, string? scopeId = null)
            {
                PluginSettingsSaveResult result;
                lock (host.diagnosticGate)
                {
                    ObjectDisposedException.ThrowIf(host.stopped, host);
                    result = inner.Save(settingsVersion, values, expectedRevision, scope, scopeId);
                }
                if (result.Changed && scope == SettingsPreferenceContract.GlobalScope)
                    host.settingsCommittedCallback?.Invoke(host.PluginId);
                return result;
            }
            public PluginSettingsTransferState GetTransfer(string scope = SettingsPreferenceContract.GlobalScope, string? scopeId = null)
            {
                lock (host.diagnosticGate)
                {
                    ObjectDisposedException.ThrowIf(host.stopped, host);
                    if (inner is not IScopedPluginSettingsTransfer transfer)
                        throw new NotSupportedException("Package settings transfer requires a version-2 settings host.");
                    return transfer.GetTransfer(scope, scopeId);
                }
            }
            public PluginSettingsTransferSaveResult SaveTransfer(PluginSettingsTransferSaveRequest request)
            {
                PluginSettingsTransferSaveResult result;
                lock (host.diagnosticGate)
                {
                    ObjectDisposedException.ThrowIf(host.stopped, host);
                    if (inner is not IScopedPluginSettingsTransfer transfer)
                        throw new NotSupportedException("Package settings transfer requires a version-2 settings host.");
                    result = transfer.SaveTransfer(request);
                }
                if (result.Changed && request.Save.Document.Scope == SettingsPreferenceContract.GlobalScope)
                    host.settingsCommittedCallback?.Invoke(host.PluginId);
                return result;
            }
        }
        public IEngineDiagnosticSubscription OpenEngineDiagnostics()
        {
            lock (diagnosticGate)
            {
                ObjectDisposedException.ThrowIf(stopped, this);
                diagnosticLeases.RemoveAll(lease => lease is HostDiagnosticLease { Disposed: true });
                if (diagnosticLeases.Count >= 2) throw new InvalidOperationException("The package diagnostic subscription limit was reached.");
                var lease = new HostDiagnosticLease(events.SubscribeDiagnostics());
                diagnosticLeases.Add(lease); return lease;
            }
        }
        public IScalarGenerationSubscriptionV1 OpenScalarGenerationObservations()
        {
            lock (diagnosticGate)
            {
                ObjectDisposedException.ThrowIf(stopped, this);
                scalarGenerationLeases.RemoveAll(lease => lease is HostScalarGenerationLease { Disposed: true });
                if (scalarGenerationLeases.Count >= 2)
                    throw new InvalidOperationException("The package scalar generation subscription limit was reached.");
                var lease = new HostScalarGenerationLease(events.SubscribeScalarGeneration());
                scalarGenerationLeases.Add(lease);
                return lease;
            }
        }
        public void Dispose()
        {
            CloseCommittedRootUserInputSubscription();
            lock (diagnosticGate)
            {
                if (stopped) return; stopped = true;
                foreach (var lease in diagnosticLeases) lease.Dispose();
                diagnosticLeases.Clear();
                foreach (var lease in scalarGenerationLeases) lease.Dispose();
                scalarGenerationLeases.Clear();
            }
        }
        private sealed class HostDiagnosticLease(IEngineDiagnosticSubscription inner) : IEngineDiagnosticSubscription
        {
            private int disposed;
            public bool Disposed => Volatile.Read(ref disposed) != 0;
            public long DroppedRecords => inner.DroppedRecords;
            public IAsyncEnumerable<EngineDiagnosticRecord> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);
            public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) inner.Dispose(); }
        }
        private sealed class HostScalarGenerationLease(IScalarGenerationSubscriptionV1 inner) : IScalarGenerationSubscriptionV1
        {
            private int disposed;
            public bool Disposed => Volatile.Read(ref disposed) != 0;
            public long DroppedRecords => inner.DroppedRecords;
            public IAsyncEnumerable<ScalarGenerationObservationV1> ReadAsync(CancellationToken cancellationToken = default) =>
                inner.ReadAsync(cancellationToken);
            public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) inner.Dispose(); }
        }
        public string PluginId { get; } = pluginId;
        public string PackageDirectory { get; } = packageDirectory;
        public string DataDirectory { get; } = dataDirectory;
        public IReadOnlyList<ServicePluginDependencyBinding> Dependencies { get; } = dependencies;
        public void Publish(string eventType, string? jobId, object? data) => events.Publish(eventType, jobId, data);
    }
    internal static bool ReferencesFeatureSdkSurface(string assemblyPath)
    {
        using var input = File.OpenRead(assemblyPath);
        return ReferencesFeatureSdkSurface(input);
    }

    internal static bool ReferencesContinuationSdkSurface(string assemblyPath)
    {
        using var input = File.OpenRead(assemblyPath);
        return ReferencesFeatureSdkSurface(input, continuationOnly: true);
    }

    private static bool ReferencesFeatureSdkSurface(Stream input, bool preparationOnly = false, bool continuationOnly = false)
    {
        try
        {
            using var executable = new PEReader(input, PEStreamOptions.LeaveOpen);
            // Read only this managed assembly's bounded metadata, not the package tree or
            // executable payload. Ordinary legacy packages keep their previous tree semantics.
            if (!executable.HasMetadata || executable.PEHeaders.CorHeader is not { } header ||
                header.MetadataDirectory.Size is < 1 or > 16 * 1024 * 1024)
                throw new InvalidDataException("Service SDK metadata is missing or exceeds its bound.");
            var metadata = executable.GetMetadataReader(MetadataReaderOptions.None);
            if (metadata.TypeReferences.Count > 32768)
                throw new InvalidDataException("Service SDK metadata has too many type references.");
            var decoded = new Dictionary<StringHandle, string>();
            var characters = 0;
            string Text(StringHandle handle)
            {
                if (decoded.TryGetValue(handle, out var known)) return known;
                var value = metadata.GetString(handle);
                characters = checked(characters + value.Length);
                if (characters > 4 * 1024 * 1024)
                    throw new InvalidDataException("Service SDK metadata names exceed their bound.");
                decoded.Add(handle, value); return value;
            }
            foreach (var referenceHandle in metadata.TypeReferences)
            {
                var handle = referenceHandle;
                var visited = new HashSet<TypeReferenceHandle>();
                while (true)
                {
                    if (visited.Count >= 32 || !visited.Add(handle))
                        throw new InvalidDataException("Service SDK metadata has an invalid nested type reference.");
                    var type = metadata.GetTypeReference(handle);
                    if (type.ResolutionScope.Kind == HandleKind.TypeReference)
                    { handle = (TypeReferenceHandle)type.ResolutionScope; continue; }
                    if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) break;
                    var assembly = metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
                    var assemblyName = Text(assembly.Name); var ns = Text(type.Namespace); var name = Text(type.Name);
                    var continuationReference = assemblyName.Equals("Cerebral.Core", StringComparison.OrdinalIgnoreCase) &&
                        ns == "Cerebral.Core" && name is ("PluginFeatureContinuationV1" or
                            "PluginFeatureCommandContextV1" or "PluginFeatureCommandResumeV1" or
                            "PluginFeatureCommandStepV1" or "PluginFeatureCompletedV1" or
                            "PluginFeatureYieldV1" or "IPluginFeatureResumableCommandV1" or
                            "PluginFeatureCommandPhaseReconciliationV1" or "IPluginFeatureResumablePhaseReconciliationV1") ||
                        assemblyName.Equals("Cerebral.Contracts", StringComparison.OrdinalIgnoreCase) &&
                        ns == "Cerebral.Contracts.Workflows" && name is ("IWorkflowResumableCommandHandler" or
                            "WorkflowCommandTurn" or "WorkflowCommandCompleted" or "WorkflowCommandYield" or
                            "WorkflowCommandResumeContext" or "WorkflowCommandFrame" or "WorkflowCommandOriginalBinding" or
                            "WorkflowCommandPhaseReconciliationContext" or "IWorkflowResumablePhaseReconciliationHandler");
                    if (continuationReference && !preparationOnly) return true;
                    if (continuationOnly) break;
                    var preparationReference = assemblyName.Equals("Cerebral.Core", StringComparison.OrdinalIgnoreCase) &&
                        ns == "Cerebral.Core" && name is ("PluginFeatureWorkflowV1" or "IPluginFeatureWorkflowDefinitionV1") ||
                        assemblyName.Equals("Cerebral.Contracts", StringComparison.OrdinalIgnoreCase) &&
                        ns == "Cerebral.Contracts.Workflows" && name == "PrepareWorkflowCommand";
                    if (preparationReference) return true;
                    if (preparationOnly) break;
                    if (assemblyName.Equals("Cerebral.Core", StringComparison.OrdinalIgnoreCase) && ns == "Cerebral.Core" &&
                        (name is "IServicePluginFeatureHostV1" or "IServicePluginFeatureModuleV1" ||
                         name.StartsWith("PluginFeature", StringComparison.Ordinal)) ||
                        assemblyName.Equals("Cerebral.Contracts", StringComparison.OrdinalIgnoreCase) &&
                        ns == "Cerebral.Contracts.Plugins" && name.StartsWith("PluginFeature", StringComparison.Ordinal))
                        return true;
                    break;
                }
            }
            return false;
        }
        catch (BadImageFormatException)
        { throw new InvalidDataException("Service SDK metadata is malformed."); }
    }

    private static FileStream OpenFeatureSdkAdmission(string path, bool featureFacetDeclared, bool preparationFacetDeclared = false,
        bool continuationFacetDeclared = false)
    {
        var input = File.OpenRead(path);
        try
        {
            if (ReferencesFeatureSdkSurface(input) && !featureFacetDeclared)
                throw new InvalidDataException("The service assembly references the feature SDK without its exact required host facet.");
            input.Position = 0;
            if (!preparationFacetDeclared && ReferencesFeatureSdkSurface(input, preparationOnly: true))
                throw new InvalidDataException("The service assembly references serial feature preparation without its exact required host facet.");
            input.Position = 0;
            if (!continuationFacetDeclared && ReferencesFeatureSdkSurface(input, continuationOnly: true))
                throw new InvalidDataException("The assembly references resumable features without its exact required host facet.");
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private sealed class PluginLoadContext(string assemblyPath, string packageDirectory,
        bool featureFacetDeclared, bool preparationFacetDeclared, bool continuationFacetDeclared,
        HostOwnedSqliteProvider? databaseProvider = null) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(assemblyPath);
        private static readonly HashSet<string> FrameworkNames = FrameworkAssemblyNames();
        protected override Assembly? Load(AssemblyName name)
        {
            // Both public SDK assemblies retain host identity across plugin load contexts.
            foreach (var shared in new[] { typeof(IServicePlugin).Assembly, typeof(IWorkflowModule).Assembly })
            {
                if (name.Name != shared.GetName().Name) continue;
                if (name.Version?.Major != shared.GetName().Version?.Major)
                    throw new InvalidDataException("The plugin references an incompatible Cerebral service SDK.");
                return shared;
            }
            // Reserved names never reach package-private, default or resolver fallback.
            if (databaseProvider is not null && HostOwnedSqliteProvider.ReservedManaged(name.Name))
                return databaseProvider.Resolve(name);
            var path = resolver.ResolveAssemblyToPath(name);
            if (path is not null) return LoadPackageAssembly(ContainedPath(packageDirectory, Path.GetRelativePath(packageDirectory, path)));
            var local = ContainedPath(packageDirectory, name.Name + ".dll");
            if (File.Exists(local)) return LoadPackageAssembly(local);
            if (name.Name is not null && FrameworkNames.Contains(name.Name)) return null;
            // Returning null for a private reference would bind accidentally to a host assembly.
            throw new FileNotFoundException("Package dependency assembly is missing from its own package: " + name.Name);
        }
        private Assembly LoadPackageAssembly(string path)
        {
            using var admission = OpenFeatureSdkAdmission(path, featureFacetDeclared, preparationFacetDeclared, continuationFacetDeclared);
            return LoadFromAssemblyPath(path);
        }
        protected override nint LoadUnmanagedDll(string name)
        {
            if (databaseProvider is not null && HostOwnedSqliteProvider.ReservedNative(Path.GetFileName(name)))
                throw new DllNotFoundException("An opted-in package cannot import the reserved SQLite native provider.");
            var path = resolver.ResolveUnmanagedDllToPath(name);
            return path is null ? 0 : LoadUnmanagedDllFromPath(ContainedPath(packageDirectory, Path.GetRelativePath(packageDirectory, path)));
        }

        private static HashSet<string> FrameworkAssemblyNames()
        {
            var baseDirectory = Path.GetFullPath(AppContext.BaseDirectory);
            var coreDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            return ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator)
                .Where(path => !string.IsNullOrEmpty(path))
                .Where(path => !path.StartsWith(baseDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                    Path.GetDirectoryName(path) == coreDirectory && (Path.GetFileNameWithoutExtension(path).StartsWith("System.", StringComparison.Ordinal) ||
                    Path.GetFileNameWithoutExtension(path) is "System" or "netstandard" or "mscorlib" or "Microsoft.CSharp" or "Microsoft.VisualBasic"))
                .Select(path => Path.GetFileNameWithoutExtension(path)).ToHashSet(StringComparer.Ordinal);
        }
    }
}

/// <summary>Trusted host-only registration. Frozen metadata survives retirement; package callbacks do not.</summary>
internal sealed class ServiceWorkflowContextRegistration
{
    private readonly GuardedContribution guarded;
    private readonly IWorkflowContextContribution contribution;
    internal ServicePluginPackageBinding PackageBinding { get; }
    internal IWorkflowContextContribution Contribution => contribution;
    internal bool IsAvailable => guarded.IsAvailable;
    internal string? RetirementFailure => guarded.RetirementFailure;
    internal void EnsureAvailable() => guarded.EnsureAvailable();
    internal void Retire() => guarded.Retire();

    internal ServiceWorkflowContextRegistration(ServicePluginRuntime owner, object instanceToken,
        ServicePluginPackageBinding binding, IWorkflowContextContribution inner,
        WorkflowContextContributionDescriptor descriptor, WorkflowToolContextProjectionDescriptor? projectionDescriptor = null)
    {
        if (WorkerToolContextProjectionAdmission.IsReceipt(descriptor) !=
            (inner is IWorkflowToolContextProjectionContribution) ||
            WorkerToolContextProjectionAdmission.IsReceipt(descriptor) != (projectionDescriptor is not null))
            throw new InvalidDataException("Receipt facet registration does not match the admitted contribution.");
        PackageBinding = binding;
        guarded = new(owner, instanceToken, binding, inner, descriptor);
        contribution = projectionDescriptor is null ? guarded : new GuardedProjectionContribution(guarded, projectionDescriptor);
    }

    // A facade over the same lifetime owner; it never retains a second package callback after retirement.
    private sealed class GuardedProjectionContribution(GuardedContribution guarded,
        WorkflowToolContextProjectionDescriptor projection) : IWorkflowToolContextProjectionContribution
    {
        public WorkflowContextContributionDescriptor Descriptor => guarded.Descriptor;
        public WorkflowToolContextProjectionDescriptor ProjectionDescriptor { get; } = projection;
        public Task<WorkflowContextSelection> CaptureAsync(WorkflowContextFacts facts, CancellationToken token) =>
            guarded.CaptureAsync(facts, token);
        public void Validate(WorkflowContextFacts accepted, WorkflowContextFacts current,
            WorkflowContextSelection selection, CancellationToken token) => guarded.Validate(accepted, current, selection, token);
        public Task<ContextProviderRequest> RestoreAsync(WorkflowContextAcceptedFacts facts,
            WorkflowContextSelection selection, CancellationToken token) => guarded.RestoreAsync(facts, selection, token);
        public WorkflowContextSelection ReadLegacy(WorkflowContextLegacyFacts facts, CancellationToken token) =>
            guarded.ReadLegacy(facts, token);
        public Task<WorkflowToolContextProjectionResolution> ProjectAsync(
            WorkflowToolContextProjectionRequest request, CancellationToken token) => guarded.ProjectAsync(request, token);
    }

    private sealed class GuardedContribution(ServicePluginRuntime owner, object instanceToken,
        ServicePluginPackageBinding binding, IWorkflowContextContribution inner,
        WorkflowContextContributionDescriptor descriptor) : IWorkflowContextContribution
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource lifetime = new();
        private IWorkflowContextContribution? callback = inner;
        private bool retired;
        public WorkflowContextContributionDescriptor Descriptor { get; } = descriptor;
        internal string? RetirementFailure { get; private set; }
        internal bool IsAvailable
        {
            get { lock (gate) return !retired && callback is not null && owner.IsCurrentContribution(instanceToken, binding); }
        }
        internal void EnsureAvailable()
        {
            lock (gate) Check();
        }
        private void Check()
        {
            if (retired || callback is null || !owner.IsCurrentContribution(instanceToken, binding))
                throw new InvalidOperationException("The captured package context contribution is unavailable.");
        }
        private (IWorkflowContextContribution Callback, CancellationTokenSource Linked) Enter(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                Check();
                return (callback!, CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token));
            }
        }
        private void Complete(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (gate) Check();
        }
        private async Task<T> InvokeAsync<T>(Func<IWorkflowContextContribution, CancellationToken, Task<T>> invoke,
            CancellationToken token)
        {
            var entered = Enter(token);
            using var linked = entered.Linked;
            // Package code and cancellation callbacks never execute under the lifetime gate.
            var result = await invoke(entered.Callback, linked.Token).ConfigureAwait(false);
            Complete(linked.Token);
            return result;
        }
        private T Invoke<T>(Func<IWorkflowContextContribution, CancellationToken, T> invoke, CancellationToken token)
        {
            var entered = Enter(token);
            using var linked = entered.Linked;
            var result = invoke(entered.Callback, linked.Token);
            Complete(linked.Token);
            return result;
        }
        public Task<WorkflowContextSelection> CaptureAsync(WorkflowContextFacts facts, CancellationToken token) =>
            InvokeAsync((value, cancellation) => value.CaptureAsync(facts, cancellation), token);
        public void Validate(WorkflowContextFacts accepted, WorkflowContextFacts current,
            WorkflowContextSelection selection, CancellationToken token) =>
            _ = Invoke((value, cancellation) => { value.Validate(accepted, current, selection, cancellation); return true; }, token);
        public Task<Cerebral.Contracts.Context.ContextProviderRequest> RestoreAsync(WorkflowContextAcceptedFacts facts,
            WorkflowContextSelection selection, CancellationToken token) =>
            InvokeAsync((value, cancellation) => value.RestoreAsync(facts, selection, cancellation), token);
        public WorkflowContextSelection ReadLegacy(WorkflowContextLegacyFacts facts, CancellationToken token) =>
            Invoke((value, cancellation) => value.ReadLegacy(facts, cancellation), token);
        internal Task<WorkflowToolContextProjectionResolution> ProjectAsync(
            WorkflowToolContextProjectionRequest request, CancellationToken token) =>
            InvokeAsync((value, cancellation) => (value as IWorkflowToolContextProjectionContribution
                ?? throw new InvalidDataException("The admitted contribution no longer exposes its receipt facet."))
                .ProjectAsync(request, cancellation), token);
        internal void Retire()
        {
            lock (gate)
            {
                if (retired) return;
                retired = true;
                callback = null;
            }
            // Already entered callbacks are cooperative. Late results are rejected; teardown does not promise draining.
            try { lifetime.Cancel(); }
            catch (AggregateException) { RetirementFailure = "context-cancellation-handler-failed"; }
            finally { lifetime.Dispose(); }
        }
    }
}
