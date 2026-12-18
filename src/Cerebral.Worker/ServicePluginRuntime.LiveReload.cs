using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Cerebral.Core;

namespace Cerebral.Worker;

public sealed record ServicePackageLiveState(string State, string InstanceId, bool? RetiredContextAlive);

public sealed partial class ServicePluginRuntime
{
    private const string LiveBrowserPackage = "pegasus.browser";
    private readonly Dictionary<string, LivePackage> livePackages = new(StringComparer.Ordinal);

    // This first live-reload route is for the installed standalone Browser package. Workflow,
    // observer and dependency registries are composed at Worker startup and cannot be swapped here.
    private static bool IsLiveCompatible(ServicePluginManifest manifest, IServicePlugin plugin,
        IReadOnlyList<IToolExtension> tools) =>
        manifest.Id == LiveBrowserPackage && manifest.PortableSettings is not null &&
        manifest.Dependencies.Count == 0 && (manifest.RequiredHostFacets?.Count ?? 0) == 0 &&
        (manifest.FeatureRequirements?.Count ?? 0) == 0 && tools.Count == 1 &&
        tools[0] is IManagedInternetToolProvider { ManagedInternetVersion: InternetAuthorityContract.Version } &&
        plugin is not (IServiceCommittedRootUserInputObserver or IServiceOwnSettingsRefresh or IPluginSettingsPolicy);

    private sealed class LivePackage(LoadedPlugin original, ServicePluginStatus status)
    {
        internal ServicePluginPackageBinding Binding { get; } = original.PackageBinding;
        internal string Directory { get; } = original.Host.PackageDirectory;
        internal string Fingerprint { get; } = original.ContentFingerprint!;
        internal IReadOnlyList<string> Commands { get; } = status.Commands;
        internal string Name { get; } = status.Name;
        internal string InstanceId { get; set; } = Guid.NewGuid().ToString("N");
        internal string State { get; set; } = "loaded";
        internal WeakReference? RetiredContext { get; set; }
        // Keep an unverified teardown owned until process shutdown. Never try to dispose it twice.
        internal LoadedPlugin? FailedRetirement { get; set; }
        internal ServicePackageLiveState Observe() => new(State, InstanceId, RetiredContext?.IsAlive);
    }

    private void RegisterLivePackages()
    {
        foreach (var item in loaded.Where(item => item.LiveCompatible &&
            item.PackageBinding.Generation != "legacy" && item.ContentFingerprint is not null))
        {
            var id = item.PackageBinding.Id;
            if (loaded.Any(other => other.PackageBinding.Dependencies.Any(dependency => dependency.Id == id))) continue;
            livePackages.Add(id, new(item, status.Single(entry => entry.Id == id)));
        }
    }

    // The dispatcher retains only stable host routers for reloadable packages. It never roots the
    // old plugin instance, and an unloaded package contributes no tool descriptors or owner commands.
    internal IReadOnlyList<IToolExtension> DispatchToolExtensions
    {
        get
        {
            lock (contextContributionGate)
                return loaded.Where(item => !livePackages.ContainsKey(item.PackageBinding.Id))
                    .SelectMany(item => item.Tools)
                    .Concat(livePackages.Keys.Select(id => new LiveToolRouter(this, id))).ToArray();
        }
    }

    internal ServicePackageLiveState? ReadLiveState(string id)
    {
        lock (contextContributionGate) return disposed ? null : livePackages.GetValueOrDefault(id)?.Observe();
    }

    internal ServicePackageLiveState SwitchLive(ServicePackageLifecycle.RepositorySelection selected,
        string expectedInstance, bool reload)
    {
        if (selected.Error is not null || selected.ObservationCode is not null)
            throw new InvalidOperationException("The selected service package cannot be verified for live reload.");
        LivePackage registration;
        LoadedPlugin retiring;
        lock (contextContributionGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!livePackages.TryGetValue(selected.Id, out var target) ||
                target.Binding.Generation != selected.Generation ||
                !Path.GetFullPath(selected.Directory).Equals(target.Directory, ScopedFilePolicy.PathComparison))
                throw new InvalidOperationException("Only this Worker's retained live-reload generation can be switched.");
            registration = target;
            if (registration.InstanceId != expectedInstance || registration.State != (reload ? "unloaded" : "loaded"))
                throw new InvalidOperationException("The live service instance changed. Inspect it before trying again.");
            if (ServicePackageLifecycle.FingerprintPackage(selected.Directory) != registration.Fingerprint)
                throw new IOException("The loaded service package bytes changed. Review the retained generation.");

            if (reload) return ReloadSelectedLivePackage(registration);

            retiring = loaded.Single(item => item.PackageBinding.Id == selected.Id);
            if (!retiring.FeatureLifetime.TryCloseWhenIdle())
                throw new InvalidOperationException("A live service call still owns this package. Let it finish before unloading.");
            registration.State = "unloading";
            registration.RetiredContext = new WeakReference(retiring.Context, trackResurrection: true);
            loaded.Remove(retiring);
            foreach (var operation in registration.Commands) commands.Remove(operation);
            featureProviders.Remove(selected.Id);
            bindings[selected.Id] = registration.Binding with { Loaded = false };
            status.RemoveAll(entry => entry.Id == selected.Id);
            status.Add(new(selected.Id, registration.Name, registration.Binding.Version, false, [], []));
        }

        // Dispose the exact original outside the registry lock. Other packages can keep serving.
        try { DisposeObserverLoadedPlugin(retiring); }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            lock (contextContributionGate)
            {
                registration.State = "restart-required";
                registration.FailedRetirement = retiring;
            }
            throw new InvalidOperationException("Live service cleanup could not be confirmed. Restart the Worker before reloading this package.");
        }
        lock (contextContributionGate)
        {
            registration.State = "unloaded";
            return registration.Observe();
        }
    }

    private ServicePackageLiveState ReloadSelectedLivePackage(LivePackage registration)
    {
        var id = registration.Binding.Id;
        var manifest = InspectPackage(registration.Directory, Path.Combine(registration.Directory, ManifestFileName),
            id, requireMatchingDirectory: false);
        if (manifest.Version != registration.Binding.Version)
            throw new InvalidDataException("The live reload manifest no longer matches the retained version.");
        registration.State = "restart-required";
        status.RemoveAll(entry => entry.Id == id);
        bindings.Remove(id);
        Load(registration.Directory, registration.Binding.Generation!, manifest, registration.Binding.Dependencies,
            pluginDataRoot, pluginEvents, liveReloadFingerprint: registration.Fingerprint);
        if (!bindings.TryGetValue(id, out var binding) || !binding.Loaded)
            throw new InvalidOperationException("The retained service package could not be loaded. Inspect it before restarting the Worker.");
        registration.InstanceId = Guid.NewGuid().ToString("N");
        registration.State = "loaded";
        return registration.Observe();
    }

    private LoadedPlugin? PublishedLivePlugin(string id) => disposed || livePackages[id].State != "loaded"
        ? null : loaded.SingleOrDefault(item => item.PackageBinding.Id == id);

    private sealed class LiveToolRouter(ServicePluginRuntime runtime, string id) : IToolExtension, IManagedInternetToolProvider
    {
        public int ManagedInternetVersion => InternetAuthorityContract.Version;
        public IReadOnlyList<ToolDescriptor> Tools
        {
            get { lock (runtime.contextContributionGate) return runtime.PublishedLivePlugin(id)?.Tools[0].Tools ?? []; }
        }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken)
        {
            IToolExtension extension;
            lock (runtime.contextContributionGate)
                extension = runtime.PublishedLivePlugin(id)?.Tools[0] ??
                    throw new InvalidOperationException("The selected live service package is unloaded.");
            // The actual snapshot acquires its instance lifetime, never a lease on a replacement.
            return extension.ExecuteAsync(call, context, cancellationToken);
        }
    }

    private IServiceCommandExtension? LiveCommandFor(string operation) => livePackages.Values
        .Where(item => item.Commands.Contains(operation, StringComparer.Ordinal))
        .Select(item => new LiveCommandRouter(this, item.Binding.Id, operation, item.InstanceId)).SingleOrDefault();

    private sealed class LiveCommandRouter(ServicePluginRuntime runtime, string id, string name, string instance)
        : IServiceCommandExtension
    {
        public IReadOnlyList<string> Operations { get; } = [name];
        public async Task<object?> ExecuteAsync(string operation, JsonElement arguments, CancellationToken cancellationToken)
        {
            IDisposable lease;
            IServiceCommandExtension original;
            lock (runtime.contextContributionGate)
            {
                var loaded = runtime.PublishedLivePlugin(id);
                if (operation != name || loaded is null || runtime.livePackages[id].InstanceId != instance ||
                    !runtime.commands.TryGetValue(name, out var command))
                    throw new InvalidOperationException("The selected live service command is no longer available.");
                lease = loaded.FeatureLifetime.Acquire();
                original = command;
            }
            using (lease)
            {
                var value = await original.ExecuteAsync(operation, arguments, cancellationToken).ConfigureAwait(false);
                // Command values can have plugin-defined types. The host serializer must not
                // keep those types rooted after it has projected the result onto the wire.
                return value is null ? null : JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(CerebralJson.Options)
                { TypeInfoResolver = new DefaultJsonTypeInfoResolver() });
            }
        }
    }

    private sealed class LivePortableSettingsValidator(IServiceWorkflowPortableSettingsValidator original,
        WorkerPluginFeatureLifetime lifetime) : IServiceWorkflowPortableSettingsValidator
    {
        public int WorkflowPortableSettingsValidatorVersion
        {
            get { using var lease = lifetime.Acquire(); return original.WorkflowPortableSettingsValidatorVersion; }
        }
        public void ValidateWorkflowPortableSettings(JsonElement approvedProjectedValues)
        {
            using var lease = lifetime.Acquire();
            original.ValidateWorkflowPortableSettings(approvedProjectedValues);
        }
    }
}
