using System.Data.Common;
using System.Text;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Worker;

// This manager tracks callbacks and facade sessions. Physical identity, coowner
// admission and last-owner authority belong ONLY to HostPhysicalResourceOwnership.
internal sealed class HostOwnedDatabaseResources
{
    // Metadata-readable declaration only. These literals do not initialize a
    // provider or establish package admission, provenance, or runtime usability.
    internal static class DeclaredSupportV1
    {
        internal const int SchemaVersion = 1;
        internal const string ResourcesFacet = ServiceOwnedDatabaseContractV1.RequiredHostFacet;
        internal const string ResourcesImplementationVersion = "1.0.0";
        internal const string JsonStreamFacet = ServiceOwnedDatabaseJsonStreamContractV1.RequiredHostFacet;
        internal const string JsonStreamImplementationVersion = ServiceOwnedDatabaseJsonStreamContractV1.ImplementationVersion;
        internal const string InventoryFacet = ServiceOwnedDatabaseInventoryContractV1.RequiredHostFacet;
        internal const string InventoryImplementationVersion = ServiceOwnedDatabaseInventoryContractV1.ImplementationVersion;
    }
    private static readonly object processGate = new();
    private static HostOwnedDatabaseResources? processOwner;
    private readonly HostOwnedSqliteProvider provider;
    private readonly HostPhysicalResourceOwnership physical = HostPhysicalResourceOwnership.Shared;
    private readonly HostPhysicalResourceOwnership.CoownerGroup group;
    private readonly List<PackageOwner> packages = [];
    private HostPhysicalResourceOwnership.Owner? hostDatabases;
    private readonly List<IDisposable> uncertainHostCustody = [];
    private readonly object gate = new();
    private HostOwnedDatabaseResources(HostOwnedSqliteProvider provider)
    { this.provider = provider; group = physical.IssueCoownerGroup(); }
    internal static HostOwnedDatabaseResources? Bootstrap(string hostDirectory)
    {
        // The optional physical authority is not implemented on other platforms.
        // Preserve their legacy provider startup without attempting a partial opt-in.
        if (!OperatingSystem.IsWindows()) return null;
        var admitted = HostOwnedSqliteProvider.Bootstrap(hostDirectory);
        if (admitted is null) return null;
        lock (processGate)
        {
            if (processOwner is null) processOwner = new(admitted);
            if (!ReferenceEquals(processOwner.provider, admitted)) throw Failure(OwnedDatabaseFailureV1.ProviderConflict);
            return processOwner;
        }
    }
    // Neutral fixture/status observations, never a release token or registry escape.
    internal int RetainedPackageCount { get { lock (gate) return packages.Count; } }
    internal int FailedRetirementCount { get { lock (gate) return packages.Count(package => package.HasRetainedFailure); } }
    internal OwnedDatabaseCapabilityV1 Capability => provider.Capability;
    internal HostOwnedSqliteProvider Provider => provider;
    // A distinct, non-coowning host-lifetime registration prevents a plugin
    // alias from enrolling StateStore/the engine journal as its own resource.
    // These pools and identities are not finalized by package retirement.
    internal void ReserveHostDatabases(string stateDatabase, string engineDatabase)
    {
        lock (gate)
        {
            if (hostDatabases is not null) throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven);
            hostDatabases = physical.RegisterHostOwner("cerebral.host-storage", "host-process");
            foreach (var path in new[] { stateDatabase, engineDatabase })
            {
                HostPhysicalResourceCustody custody;
                try { _ = File.GetAttributes(path); custody = HostPhysicalResourceCustody.OpenExistingFile(path); }
                catch (FileNotFoundException) { custody = HostPhysicalResourceCustody.ObserveMissingLeaf(Path.GetDirectoryName(path)!, Path.GetFileName(path)); }
                try { physical.Bind(hostDatabases, custody); }
                catch { try { custody.Dispose(); } catch { uncertainHostCustody.Add(custody); } throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven); }
            }
        }
    }
    internal PackageOwner RegisterPackage(ServicePluginManifest manifest, string generation, string dataRoot,
        HostDatabaseDeclaration declaration, bool jsonStreamEnabled = false, bool inventoryEnabled = false)
    {
        provider.RequireCurrent();
        lock (gate)
        {
            if (packages.Count >= 128) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            var owner = new PackageOwner(this, manifest.Id, generation, dataRoot, declaration, jsonStreamEnabled, inventoryEnabled);
            packages.Add(owner); // Before any module constructor/callback.
            return owner;
        }
    }
    internal async Task CloseAndDrainAsync()
    {
        PackageOwner[] snapshot; lock (gate) snapshot = packages.ToArray();
        foreach (var package in snapshot) package.RejectReentrantClose();
        foreach (var package in snapshot) package.CloseEntry();
        var failed = false;
        foreach (var package in snapshot)
        {
            try { await package.CloseAsync().ConfigureAwait(false); await package.Retirement.ConfigureAwait(false); }
            catch { failed = true; }
        }
        if (failed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
    }
    private static OwnedDatabaseResourceExceptionV1 Failure(OwnedDatabaseFailureV1 code) => new(code);

    internal sealed class PackageOwner
    {
        private readonly HostOwnedDatabaseResources manager;
        internal bool JsonStreamEnabled { get; }
        internal bool InventoryEnabled { get; }
        private readonly Dictionary<string, Library> libraries = new(StringComparer.Ordinal);
        private readonly object gate = new();
        private readonly AsyncLocal<Invocation?> current = new();
        private readonly List<Invocation> calls = [];
        private Task? close;
        private bool closing;
        private object? retainedFailure;
        private readonly TaskCompletionSource retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Retirement => retirement.Task;
        internal bool HasRetainedFailure { get { lock (gate) return retainedFailure is not null; } }
        internal void CompleteRetirement()
        {
            lock (manager.gate) manager.packages.Remove(this);
            retirement.TrySetResult();
        }
        private sealed class Invocation
        {
            internal Task? Original;
            internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Live = true;
        }
        internal PackageOwner(HostOwnedDatabaseResources manager, string id, string generation,
            string dataRoot, HostDatabaseDeclaration declaration, bool jsonStreamEnabled, bool inventoryEnabled)
        {
            this.manager = manager; JsonStreamEnabled = jsonStreamEnabled; InventoryEnabled = inventoryEnabled;
            foreach (var item in declaration.Libraries)
                libraries.Add(item.Id, new Library(manager, this, id, generation, dataRoot, item));
        }
        internal OwnedDatabaseCapabilityV1 Capability => manager.Capability;
        internal OwnedDatabaseJsonStreamCapabilityV1 StreamCapability
        {
            get
            {
                if (!JsonStreamEnabled) throw Failure(OwnedDatabaseFailureV1.Unavailable);
                var capability = Capability;
                return new(1, DeclaredSupportV1.JsonStreamImplementationVersion, capability.ProviderProfileId, capability.ProviderProfileVersion,
                    capability.ProviderProfileSha256, ServiceOwnedDatabaseJsonStreamContractV1.MaximumChunkUtf8Bytes,
                    32768, 32, 1, 1);
            }
        }
        internal IServiceOwnedDatabaseJsonStreamLibraryV1 AcquireStream(string id)
        {
            if (!JsonStreamEnabled) throw Failure(OwnedDatabaseFailureV1.Unavailable);
            return (IServiceOwnedDatabaseJsonStreamLibraryV1)Acquire(id);
        }
        internal OwnedDatabaseInventoryCapabilityV1 InventoryCapability
        {
            get
            {
                if (!InventoryEnabled) throw Failure(OwnedDatabaseFailureV1.Unavailable);
                var value = Capability;
                return new(1, DeclaredSupportV1.InventoryImplementationVersion, value.ProviderProfileId, value.ProviderProfileVersion,
                    value.ProviderProfileSha256, 4096, 1, 1);
            }
        }
        internal IServiceOwnedDatabaseInventoryLibraryV1 AcquireInventory(string id)
        {
            if (!InventoryEnabled) throw Failure(OwnedDatabaseFailureV1.Unavailable);
            return (IServiceOwnedDatabaseInventoryLibraryV1)Acquire(id);
        }
        internal bool Closing { get { lock (gate) return closing; } }
        internal bool HasCurrentInvocation { get { lock (gate) return current.Value is { Live: true } call && calls.Contains(call); } }
        internal void CloseEntry() { lock (gate) closing = true; }
        internal IServiceOwnedDatabaseLibraryV1 Acquire(string id)
        {
            lock (gate)
            {
                if (closing || id is null || !libraries.TryGetValue(id, out var library)) throw Failure(OwnedDatabaseFailureV1.Unavailable);
                return library;
            }
        }
        internal void RejectReentrantClose()
        {
            lock (gate)
                if (current.Value is { Live: true } active && calls.Contains(active)) throw Failure(OwnedDatabaseFailureV1.ReentrantClose);
            Library[] snapshot; lock (gate) snapshot = libraries.Values.ToArray();
            foreach (var library in snapshot) library.RejectReentrantClose();
        }
        internal void RetainFailedRetirement(object originalClosure)
        {
            lock (gate) retainedFailure = originalClosure;
            lock (manager.gate) if (!manager.packages.Contains(this)) manager.packages.Add(this);
            retirement.TrySetException(Failure(OwnedDatabaseFailureV1.CleanupUnverified));
        }
        // Only neutral detached JSON may cross an opted-in owner-command result.
        internal Task<object?> CommandAsync(Func<Task<object?>> callback)
        {
            return InvokeAsync(callback, value => value is JsonElement element ?
                (object?)(JsonStreamEnabled ? DetachOuterCommand(element) : Detach(element)) :
                value is null ? null : throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface));
        }
        internal Task<ToolResult> ToolAsync(Func<Task<ToolResult>> callback) => InvokeAsync(callback, value =>
        {
            if (value is null || value.Content is null) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            if (JsonStreamEnabled) value = Cerebral.Tools.ToolDispatcher.ApplyExtensionOutputPolicyV1(value);
            if (Encoding.UTF8.GetByteCount(value.Content) > (JsonStreamEnabled
                ? LocalWorkerProtocol.MaximumFrameBytes : ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes))
                throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            // Freeze collection implementations before they reach a host serializer.
            var required = value.RequiredSuccessfulTools?.Take(129).ToArray();
            if (required is { Length: > 128 } || required?.Any(x => x is null || x.Length > 240) == true)
                throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            var generation = value.Generation is { } request ? request with
                { SinkArguments = JsonStreamEnabled ? CopyJson(request.SinkArguments, LocalWorkerProtocol.MaximumFrameBytes, 2097152) : Detach(request.SinkArguments) } : null;
            return value with { RequiredSuccessfulTools = required, Generation = generation };
        });
        private Task<T> InvokeAsync<T>(Func<Task<T>> callback, Func<T, T> detach)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var invocation = new Invocation();
            lock (gate)
            {
                if (closing || calls.Count >= 4096)
                {
                    var refusal = Failure(OwnedDatabaseFailureV1.Unavailable);
                    throw refusal;
                }
                calls.Add(invocation);
            }
            _ = Run();
            return completion.Task;
            async Task Run()
            {
                var prior = current.Value; current.Value = invocation;
                T result = default!; OwnedDatabaseFailureV1? failure = null; var canceled = false;
                try
                {
                    var original = callback() ?? throw Failure(OwnedDatabaseFailureV1.CallbackFailed);
                    invocation.Original = original;
                    result = detach(await original.ConfigureAwait(false));
                }
                catch (OperationCanceledException) { canceled = true; }
                catch (OwnedDatabaseResourceExceptionV1 error) { failure = error.Code; }
                catch (Exception) { failure = OwnedDatabaseFailureV1.CallbackFailed; }
                finally
                {
                    current.Value = prior;
                    lock (gate)
                    {
                        // Canonical RCS task is terminal before close can observe
                        // an empty active set or a completed drain marker.
                        if (failure is { } code) completion.TrySetException(Failure(code));
                        else if (canceled) completion.TrySetCanceled();
                        else completion.TrySetResult(result);
                        invocation.Live = false; invocation.Original = null; calls.Remove(invocation);
                        invocation.Completion.TrySetResult();
                    }
                }
            }
        }
        internal Task CloseAsync()
        {
            RejectReentrantClose();
            TaskCompletionSource done;
            lock (gate)
            {
                if (close is not null) return close;
                closing = true;
                done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = done.Task;
            }
            _ = RunClose(); return done.Task;
            async Task RunClose()
            {
                var failed = false;
                Invocation[] pending; lock (gate) pending = calls.ToArray();
                foreach (var call in pending) await call.Completion.Task.ConfigureAwait(false);
                Library[] snapshot; lock (gate) snapshot = libraries.Values.ToArray();
                foreach (var library in snapshot)
                    try { await library.CloseAsync().ConfigureAwait(false); } catch { failed = true; }
                if (failed) { done.TrySetException(Failure(OwnedDatabaseFailureV1.CleanupUnverified)); return; }
                lock (gate) { libraries.Clear(); retainedFailure = null; }
                done.TrySetResult();
            }
        }
    }

    private sealed class Library : IServiceOwnedDatabaseJsonStreamLibraryV1, IServiceOwnedDatabaseInventoryLibraryV1
    {
        private readonly HostOwnedDatabaseResources manager;
        private readonly PackageOwner package;
        private readonly HostDatabaseLibraryDeclaration declaration;
        private readonly string root;
        private readonly string packageId, generation, dataRoot;
        private readonly Selection? selection;
        private readonly HostPhysicalResourceOwnership.Owner physicalOwner;
        private readonly object gate = new();
        private readonly Dictionary<string, HostPhysicalResourceCustody> resources = new(StringComparer.Ordinal);
        private readonly List<Use> uses = [];
        private readonly List<IDisposable> uncertain = [];
        // Neutral session calls cannot carry original native exceptions across the SDK.
        // Keep both failures with the exact unresolved selected custody for sticky close.
        private sealed record UncertainSelectedFailure(HostPhysicalResourceCustody Custody,
            Exception Primary, Exception Cleanup);
        private readonly List<UncertainSelectedFailure> uncertainSelectedFailures = [];
        private void RetainSelectedFailure(HostPhysicalResourceCustody custody, Exception primary, Exception cleanup)
        {
            uncertain.Add(custody);
            uncertainSelectedFailures.Add(new(custody, primary, cleanup));
        }
        private readonly AsyncLocal<Use?> current = new();
        // Close-only delivery token. It deliberately does NOT set current or
        // grant session/SQL authority when a producer emits with flow suppressed.
        private readonly AsyncLocal<DeliveryCloseToken?> deliveryClose = new();
        private sealed class DeliveryCloseToken(Use use)
        {
            internal readonly Use Use = use;
            internal bool Live = true;
        }
        private sealed class DeliveryCloseScope(Library owner, DeliveryCloseToken token, DeliveryCloseToken? prior) : IDisposable
        {
            private bool disposed;
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (disposed) return;
                    token.Live = false; owner.deliveryClose.Value = prior; disposed = true;
                }
            }
        }
        private IDisposable EnterDeliveryCloseScope(Use use)
        {
            lock (gate)
            {
                if (!use.Live || !uses.Contains(use)) throw Failure(OwnedDatabaseFailureV1.StaleSession);
                var prior = deliveryClose.Value; var token = new DeliveryCloseToken(use);
                deliveryClose.Value = token;
                return new DeliveryCloseScope(this, token, prior);
            }
        }
        private OwnedDatabaseCloseStateV1 state;
        private Task<OwnedDatabaseCloseResultV1>? close;
        private int attempted, terminal, connectionAttempts, connectionClosed;
        private Exception? retainedCloseFailure;
        private sealed class Use
        {
            internal Task? Original;
            internal Exception? OriginalFailure;
            internal OwnedDatabaseSession? Session;
            internal bool Live = true;
            internal bool CleanupFailed;
            internal JsonStreamOperation? Stream;
            internal InventoryOperation? Inventory;
            internal SelectedOperation? Selected;
            internal int Depth;
            internal readonly List<ConnectionUse> Connections = [];
            internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private sealed class ConnectionUse
        {
            internal DbConnection? Original;
            internal Task? OriginalDispose;
            internal bool Adopted;
            internal readonly TaskCompletionSource SessionClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task? PhysicalTask;
        }
        internal Library(HostOwnedDatabaseResources manager, PackageOwner package, string id, string generation,
            string dataRoot, HostDatabaseLibraryDeclaration declaration)
            : this(manager, package, id, generation, dataRoot, declaration, null) { }
        private Library(HostOwnedDatabaseResources manager, PackageOwner package, string id, string generation,
            string dataRoot, HostDatabaseLibraryDeclaration declaration, Selection? selection)
        {
            this.manager = manager; this.package = package; this.declaration = declaration;
            packageId = id; this.generation = generation; this.dataRoot = dataRoot; this.selection = selection;
            root = Path.Combine(Path.GetFullPath(dataRoot), declaration.Directory.Replace('/', Path.DirectorySeparatorChar));
            physicalOwner = manager.physical.RegisterHostOwner(id, generation, manager.group);
        }
        internal void RejectReentrantClose()
        {
            lock (gate)
                if (current.Value is { Live: true } active && uses.Contains(active) ||
                    deliveryClose.Value is { Live: true } delivery && delivery.Use.Live && uses.Contains(delivery.Use))
                    throw Failure(OwnedDatabaseFailureV1.ReentrantClose);
        }
        public Task<JsonElement> UseAsync(Func<IServiceOwnedDatabaseSessionV1, CancellationToken, Task<JsonElement>> operation,
            CancellationToken cancellationToken = default) => UseCore<JsonElement>(operation, Detach, cancellationToken);
        public Task<OwnedDatabaseJsonStreamReceiptV1> UseJsonStreamAsync(
            Func<IServiceOwnedDatabaseSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
            Func<JsonElement, CancellationToken, Task> consume, CancellationToken cancellationToken = default)
        {
            if (!package.JsonStreamEnabled) throw Failure(OwnedDatabaseFailureV1.Unavailable);
            if (producer is null || consume is null) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
            var stream = new JsonStreamOperation(producer, consume);
            return UseCore<OwnedDatabaseJsonStreamReceiptV1>(stream.RunAsync, static value => value with { }, cancellationToken, stream);
        }
        private Task<T> UseCore<T>(Func<IServiceOwnedDatabaseSessionV1, CancellationToken, Task<T>> operation,
            Func<T, T> detach, CancellationToken cancellationToken, JsonStreamOperation? stream = null,
            InventoryOperation? inventory = null, SelectedOperation? selected = null, Use? admittedParent = null)
        {
            if (operation is null) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var use = new Use { Stream = stream, Inventory = inventory, Selected = selected };
            lock (gate)
            {
                var parent = admittedParent ?? current.Value;
                if (admittedParent is not null && (!admittedParent.Live || !uses.Contains(admittedParent)))
                    throw Failure(OwnedDatabaseFailureV1.StaleSession);
                var nested = parent is { Live: true } && uses.Contains(parent);
                if (state != OwnedDatabaseCloseStateV1.Open && !(state == OwnedDatabaseCloseStateV1.Closing && admittedParent is not null && nested) ||
                    package.Closing && !nested && !package.HasCurrentInvocation && selection is not { Live: true } || uses.Count >= 256)
                {
                    var refusal = Failure(OwnedDatabaseFailureV1.Unavailable);
                    throw refusal;
                }
                use.Depth = nested ? parent!.Depth + 1 : 0;
                if (use.Depth > 8) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
                attempted++; uses.Add(use);
                stream?.BindDeliveryCloseScope(() => EnterDeliveryCloseScope(use));
                inventory?.Bind(use, () => EnterDeliveryCloseScope(use));
                selected?.Bind(use, () => EnterDeliveryCloseScope(use));
            }
            _ = Run();
            return result.Task;
            async Task Run()
            {
                var prior = current.Value; current.Value = use;
                CancellationTokenSource? linked = null;
                T detached = default!; OwnedDatabaseFailureV1? primary = null; var canceled = false;
                try
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    use.Session = new OwnedDatabaseSession((id, mode) => Open(use, id, mode), Discover,
                        original => use.Connections.Single(entry => ReferenceEquals(entry.Original, original)).Adopted = true);
                    var original = operation(use.Session, linked.Token) ?? throw Failure(OwnedDatabaseFailureV1.CallbackFailed);
                    use.Original = original;
                    detached = detach(await original.ConfigureAwait(false));
                }
                catch (OperationCanceledException error) { use.OriginalFailure = error; canceled = true; }
                catch (OwnedDatabaseResourceExceptionV1 error) { use.OriginalFailure = error; primary = error.Code; }
                catch (Exception error) { use.OriginalFailure = error; primary = OwnedDatabaseFailureV1.CallbackFailed; }
                finally
                {
                    if (stream?.CleanupFailed == true || inventory?.CleanupFailed == true || selected?.CleanupFailed == true)
                        use.CleanupFailed = true;
                    if (use.Session is { } session)
                    {
                        try { await session.CloseSessionAsync().ConfigureAwait(false); }
                        catch { use.CleanupFailed = true; }
                        lock (gate) { connectionAttempts += session.ConnectionsAttempted; connectionClosed += session.ConnectionsClosed; }
                    }
                    foreach (var entry in use.Connections)
                    {
                        if (!entry.Adopted && entry.Original is { } raw)
                            try { entry.OriginalDispose = HostOwnedSqliteProvider.CallProvider(() => raw.DisposeAsync().AsTask()); await entry.OriginalDispose.ConfigureAwait(false); entry.Original = null; entry.OriginalDispose = null; }
                            catch { use.CleanupFailed = true; }
                        if (!use.CleanupFailed) entry.SessionClosed.TrySetResult();
                        else entry.SessionClosed.TrySetException(Failure(OwnedDatabaseFailureV1.CleanupUnverified));
                    }
                    foreach (var entry in use.Connections)
                        if (entry.PhysicalTask is { } task) try { await task.ConfigureAwait(false); } catch { use.CleanupFailed = true; }
                    try { linked?.Dispose(); } catch { use.CleanupFailed = true; }
                    current.Value = prior;
                    lock (gate)
                    {
                        // Cleanup/JSON/original callback are settled first; publish
                        // the canonical RCS outcome before unregistering this use.
                        if (use.CleanupFailed) result.TrySetException(Failure(OwnedDatabaseFailureV1.CleanupUnverified));
                        else if (primary is { } code) result.TrySetException(Failure(code));
                        else if (canceled) result.TrySetCanceled();
                        else result.TrySetResult(detached);
                        use.Live = false; terminal++;
                        if (!use.CleanupFailed) { use.Original = null; use.OriginalFailure = null; use.Session = null; use.Stream = null; if (ReferenceEquals(inventoryActive, inventory)) inventoryActive = null; use.Inventory = null; use.Selected = null; use.Connections.Clear(); uses.Remove(use); }
                        use.Completion.TrySetResult();
                    }
                }
            }
        }

        // Complete bounded discovery, never a healthy partial list. Unsupported DB
        // candidates refuse before any create/deduplication decision can proceed.
        private IReadOnlyList<string> Discover()
        {
            lock (gate)
            {
                RequireActiveUse();
                try
                {
                    if ((File.GetAttributes(root) & FileAttributes.Directory) == 0) throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven);
                }
                catch (FileNotFoundException)
                { if (resources.Count != 0) throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven); return Array.Empty<string>(); }
                catch (DirectoryNotFoundException)
                { if (resources.Count != 0) throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven); return Array.Empty<string>(); }
                var found = new SortedSet<string>(StringComparer.Ordinal);
                var stack = new Stack<(string Path, int Depth)>(); stack.Push((root, 0));
                var nodes = 0;
                while (stack.TryPop(out var next))
                {
                    ScopedFilePolicy.RejectLinks(next.Path);
                    using var items = Directory.EnumerateFileSystemEntries(next.Path).GetEnumerator();
                    while (items.MoveNext())
                    {
                        if (++nodes > 4096) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
                        var path = items.Current; ScopedFilePolicy.RejectLinks(path);
                        var attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (next.Depth >= 8) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
                            stack.Push((path, next.Depth + 1)); continue;
                        }
                        var leaf = Path.GetFileName(path);
                        var dbCandidate = leaf.Equals(declaration.DatabaseFileName, StringComparison.OrdinalIgnoreCase) ||
                            leaf.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase);
                        if (!dbCandidate) continue; // Bounded ordinary non-DB metadata is permitted, never opened.
                        var parent = Path.GetDirectoryName(path)!; var id = Path.GetFileName(parent);
                        if (leaf != declaration.DatabaseFileName || Path.GetDirectoryName(parent) != root || !ResourceId(id) || !found.Add(id))
                            throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven);
                        if (!resources.ContainsKey(id))
                        {
                            var custody = HostPhysicalResourceCustody.OpenExistingFile(path);
                            try { manager.physical.Bind(physicalOwner, custody); resources.Add(id, custody); }
                            catch { try { custody.Dispose(); } catch { uncertain.Add(custody); } throw; }
                        }
                        resources[id].RequireHeld();
                    }
                }
                // A bound resource disappearing is never silently omitted.
                if (resources.Any(entry => entry.Value.FileId is not null && !found.Contains(entry.Key)))
                    throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven);
                return found.ToArray();
            }
        }
        private static bool ResourceId(string id) => id is not null && id.Length == 32 && Guid.TryParseExact(id, "N", out var parsed) && parsed.ToString("N") == id;
        private void RequireActiveUse()
        {
            if (current.Value is not { Live: true } use || !uses.Contains(use)) throw Failure(OwnedDatabaseFailureV1.StaleSession);
        }
        private DbConnection Open(Use use, string id, OwnedDatabaseOpenModeV1 mode)
        {
            lock (gate)
            {
                RequireActiveUse();
                if (!ReferenceEquals(current.Value, use) || !ResourceId(id)) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
                if (selection is not null) return OpenSelected(use, id, mode);
                var available = Discover();
                var parent = Path.Combine(root, id); var path = Path.Combine(parent, declaration.DatabaseFileName);
                HostPhysicalResourceCustody custody;
                if (mode == OwnedDatabaseOpenModeV1.Existing)
                {
                    if (!available.Contains(id, StringComparer.Ordinal)) throw Failure(OwnedDatabaseFailureV1.Unavailable);
                    custody = resources[id];
                }
                else
                {
                    if (available.Contains(id, StringComparer.Ordinal) || resources.ContainsKey(id)) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
                    ScopedFilePolicy.RejectLinks(Path.GetDirectoryName(root)!);
                    Directory.CreateDirectory(parent); ScopedFilePolicy.RejectLinks(parent);
                    custody = HostPhysicalResourceCustody.ObserveMissingLeaf(parent, declaration.DatabaseFileName);
                    try { manager.physical.Bind(physicalOwner, custody); resources.Add(id, custody); }
                    catch { try { custody.Dispose(); } catch { uncertain.Add(custody); } throw; }
                }
                return StartConnection(use, custody, path, mode);
            }
        }
        private DbConnection StartConnection(Use use, HostPhysicalResourceCustody custody, string path, OwnedDatabaseOpenModeV1 mode)
        {
                var entry = new ConnectionUse(); use.Connections.Add(entry);
                var opened = new TaskCompletionSource<DbConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
                var key = manager.provider.PoolKey(path);
                entry.PhysicalTask = manager.physical.RunAsync(physicalOwner, custody, manager.Capability.ProviderProfileSha256,
                    key, Array.Empty<string>(), async active =>
                    {
                        try
                        {
                            if (mode == OwnedDatabaseOpenModeV1.CreateNew)
                            {
                                // FileMode.CreateNew is the actual collision authority. The same
                                // creator handle is held through native identity promotion.
                                var creator = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
                                try { manager.physical.PromoteCreatedFile(active, custody, creator.SafeFileHandle); }
                                finally { try { creator.Dispose(); } catch { uncertain.Add(creator); throw; } }
                            }
                            var raw = manager.provider.NewConnection(); entry.Original = raw;
                            manager.provider.ObserveOpened(key, raw); // Reserve before a setter or Open can fail.
                            HostOwnedSqliteProvider.CallProvider(() =>
                            {
                                raw.ConnectionString = key;
                                raw.Open();
                            });
                            opened.TrySetResult(raw);
                        }
                        catch
                        {
                            opened.TrySetException(Failure(OwnedDatabaseFailureV1.Unavailable));
                        }
                        await entry.SessionClosed.Task.ConfigureAwait(false);
                    });
                return opened.Task.GetAwaiter().GetResult();
        }
        private InventoryOperation? inventoryActive;
        public Task<OwnedDatabaseInventoryReceiptV1> EnumerateAsync(
            Func<string, CancellationToken, Task> visitResource,
            Func<IServiceOwnedDatabaseCompletePassV1, CancellationToken, Task> afterComplete,
            CancellationToken cancellationToken = default)
        {
            if (!package.InventoryEnabled)
            {
                var refusal = Failure(OwnedDatabaseFailureV1.Unavailable);
                throw refusal;
            }
            if (visitResource is null || afterComplete is null) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
            var operation = new InventoryOperation(this, visitResource, afterComplete);
            lock (gate)
            {
                if (inventoryActive is not null)
                {
                    var refusal = Failure(OwnedDatabaseFailureV1.Unavailable);
                    throw refusal;
                }
                inventoryActive = operation;
            }
            try { return UseCore<OwnedDatabaseInventoryReceiptV1>(operation.RunAsync, static value => value with { }, cancellationToken, inventory: operation); }
            catch { lock (gate) if (ReferenceEquals(inventoryActive, operation)) inventoryActive = null; throw; }
        }
        public Task<OwnedDatabaseJsonStreamReceiptV1> UseExistingJsonStreamAsync(string resourceId,
            Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
            Func<JsonElement, CancellationToken, Task> consume, CancellationToken cancellationToken = default)
            => StartSelected(resourceId, false, producer, consume, cancellationToken, null, null);
        private Task<OwnedDatabaseJsonStreamReceiptV1> StartSelected(string id, bool create,
            Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
            Func<JsonElement, CancellationToken, Task> consume, CancellationToken token, Use? parent, DirectoryRootLease? rootLease)
        {
            if (!package.InventoryEnabled)
            {
                var refusal = Failure(OwnedDatabaseFailureV1.Unavailable);
                throw refusal;
            }
            if (!ResourceId(id) || producer is null || consume is null)
            {
                var refusal = Failure(OwnedDatabaseFailureV1.InvalidInput);
                throw refusal;
            }
            var operation = new SelectedOperation(this, id, create, producer, consume, rootLease);
            return UseCore<OwnedDatabaseJsonStreamReceiptV1>(operation.RunAsync, static value => value with { }, token,
                selected: operation, admittedParent: parent);
        }
        // Native directory leases remain the only namespace mechanism. A missing
        // chain is rooted in its actual nearest existing ancestor, never a fake file slot.
        private sealed class DirectoryRootLease : IDisposable
        {
            private readonly List<IDisposable> inputs = [];
            private readonly Queue<string> missingSteps = new();
            private HostPhysicalResourceCustody.HeldDirectory.MissingDirectory? missing;
            internal HostPhysicalResourceCustody.HeldDirectory? Root;
            private bool disposed, failed;
            internal static DirectoryRootLease Existing(string path)
            {
                var value = new DirectoryRootLease();
                value.Root = HostPhysicalResourceCustody.OpenExistingDirectory(path); value.inputs.Add(value.Root);
                return value;
            }
            internal static DirectoryRootLease Observe(string path)
            {
                var steps = new Stack<string>(); var cursor = path;
                while (true)
                {
                    try
                    {
                        if ((File.GetAttributes(cursor) & FileAttributes.Directory) == 0) throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven);
                        break;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    steps.Push(Path.GetFileName(cursor));
                    cursor = Path.GetDirectoryName(cursor) ?? throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven);
                }
                var value = Existing(cursor);
                try
                {
                    if (steps.Count != 0)
                    {
                        value.missing = value.Root!.ObserveMissingChild(steps.Pop()); value.inputs.Add(value.missing);
                        while (steps.TryPop(out var step)) value.missingSteps.Enqueue(step);
                        value.Root = null;
                    }
                    value.RequireObserved(); return value;
                }
                catch { value.Dispose(); throw; }
            }
            internal void RequireObserved()
            {
                if (disposed || failed) throw Failure(OwnedDatabaseFailureV1.StaleSession);
                if (Root is not null) Root.RequireHeld(); else missing!.RequireStillMissing();
            }
            internal void CreateOnce()
            {
                RequireObserved();
                while (missing is not null)
                {
                    var created = missing.CreateOnce(); inputs.Add(created); missing = null; Root = created;
                    if (missingSteps.TryDequeue(out var step))
                    { missing = created.ObserveMissingChild(step); inputs.Add(missing); Root = null; }
                }
                Root!.RequireHeld();
            }
            public void Dispose()
            {
                if (disposed) { if (failed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified); return; }
                disposed = true;
                foreach (var input in inputs.AsEnumerable().Reverse())
                    try { input.Dispose(); }
                    catch { failed = true; HostSqliteProviderProfile.RetainUncertainAdmissionInput(input); }
                if (failed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                inputs.Clear(); Root = null; missing = null;
            }
        }
        private sealed class Selection(string id, bool create, DirectoryRootLease rootLease)
        {
            internal readonly string Id = id;
            internal readonly bool Create = create;
            internal readonly DirectoryRootLease RootLease = rootLease;
            internal bool Live = true;
            internal HostPhysicalResourceCustody.HeldDirectory? Directory;
            internal void Prepare()
            {
                rootLease.RequireObserved();
                var root = rootLease.Root ?? throw Failure(OwnedDatabaseFailureV1.Unavailable);
                if (create)
                {
                    using var observation = root.ObserveMissingChild(id);
                    Directory = observation.CreateOnce();
                }
                else Directory = HostPhysicalResourceCustody.OpenExistingDirectory(Path.Combine(root.ExactPath, id));
            }
        }
        private sealed class SelectedSession(IServiceOwnedDatabaseSessionV1 session, string id, bool create) : IServiceOwnedDatabaseSelectedSessionV1
        {
            private int creation;
            public DbConnection OpenConnection()
            {
                if (!create) return session.OpenConnection(id, OwnedDatabaseOpenModeV1.Existing);
                var prior = Interlocked.CompareExchange(ref creation, 1, 0);
                if (prior == 0)
                {
                    try { var result = session.OpenConnection(id, OwnedDatabaseOpenModeV1.CreateNew); Volatile.Write(ref creation, 2); return result; }
                    catch { Volatile.Write(ref creation, 3); throw; }
                }
                if (prior != 2) throw Failure(OwnedDatabaseFailureV1.Unavailable);
                return session.OpenConnection(id, OwnedDatabaseOpenModeV1.Existing);
            }
        }
        private DbConnection OpenSelected(Use use, string id, OwnedDatabaseOpenModeV1 mode)
        {
            if (selection is null || selection.Id != id || !ResourceId(id) || mode == OwnedDatabaseOpenModeV1.CreateNew && !selection.Create)
                throw Failure(OwnedDatabaseFailureV1.InvalidInput);
            selection.RootLease.RequireObserved();
            selection.Directory!.RequireHeld();
            var path = Path.Combine(selection.Directory.ExactPath, declaration.DatabaseFileName);
            HostPhysicalResourceCustody custody;
            if (!resources.TryGetValue(id, out custody!))
            {
                custody = mode == OwnedDatabaseOpenModeV1.CreateNew
                    ? HostPhysicalResourceCustody.ObserveMissingLeaf(selection.Directory.ExactPath, declaration.DatabaseFileName)
                    : HostPhysicalResourceCustody.OpenExistingFile(path);
                try
                {
                    if (mode == OwnedDatabaseOpenModeV1.Existing)
                        manager.physical.BindSelectedExisting(physicalOwner, custody);
                    else manager.physical.Bind(physicalOwner, custody);
                    resources.Add(id, custody);
                }
                catch (HostPhysicalResourceOwnership.ExistingFileUnavailableException unavailable)
                {
                    // The native probe ran before binding. A clean caller-owned release
                    // permits an ordinary unavailable result and a normal child close.
                    try { custody.Dispose(); }
                    catch (Exception cleanup)
                    { RetainSelectedFailure(custody, unavailable, cleanup); throw new AggregateException(unavailable, cleanup); }
                    throw Failure(OwnedDatabaseFailureV1.Unavailable);
                }
                catch (Exception primary) when (mode == OwnedDatabaseOpenModeV1.Existing)
                {
                    try { custody.Dispose(); }
                    catch (Exception cleanup)
                    { RetainSelectedFailure(custody, primary, cleanup); throw new AggregateException(primary, cleanup); }
                    throw;
                }
                catch { try { custody.Dispose(); } catch { uncertain.Add(custody); } throw; }
            }
            else if (mode != OwnedDatabaseOpenModeV1.Existing) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
            custody.RequireHeld();
            return StartConnection(use, custody, path, mode);
        }
        private sealed class SelectedOperation
        {
            private readonly Library owner;
            private readonly string id;
            private readonly bool create;
            private Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task>? producer;
            private Func<JsonElement, CancellationToken, Task>? consume;
            private DirectoryRootLease? sharedRoot;
            internal SelectedOperation(Library owner, string id, bool create,
                Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
                Func<JsonElement, CancellationToken, Task> consume, DirectoryRootLease? sharedRoot)
            { this.owner = owner; this.id = id; this.create = create; this.producer = producer; this.consume = consume; this.sharedRoot = sharedRoot; }
            private Use? parent;
            private Func<IDisposable>? closeScope;
            private Library? child;
            private Selection? selection;
            private DirectoryRootLease? rootLease;
            private Task<OwnedDatabaseJsonStreamReceiptV1>? original;
            private Task<OwnedDatabaseCloseResultV1>? originalClose;
            internal bool CleanupFailed;
            internal void Bind(Use use, Func<IDisposable> enter) { parent = use; closeScope = enter; }
            internal async Task<OwnedDatabaseJsonStreamReceiptV1> RunAsync(IServiceOwnedDatabaseSessionV1 unused, CancellationToken token)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    rootLease = sharedRoot ?? DirectoryRootLease.Existing(owner.root);
                    if (create) rootLease.CreateOnce();
                    selection = new Selection(id, create, rootLease); selection.Prepare();
                    child = new Library(owner.manager, owner.package, owner.packageId, owner.generation, owner.dataRoot, owner.declaration, selection);
                    original = child.UseJsonStreamAsync((session, emitter, cancellation) =>
                        producer!(new SelectedSession(session, id, create), emitter, cancellation), async (chunk, cancellation) =>
                        {
                            IDisposable? scope = null;
                            try { scope = closeScope!(); await (consume!(chunk, cancellation) ?? throw Failure(OwnedDatabaseFailureV1.CallbackFailed)).ConfigureAwait(false); }
                            finally
                            {
                                try { scope?.Dispose(); }
                                catch { CleanupFailed = true; if (scope is not null) HostSqliteProviderProfile.RetainUncertainAdmissionInput(scope); }
                            }
                        }, token);
                    return await original.ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { throw Failure(OwnedDatabaseFailureV1.Unavailable); }
                finally
                {
                    if (selection is not null) selection.Live = false;
                    if (child is not null)
                        try { originalClose = child.CloseAsync(); await originalClose.ConfigureAwait(false); } catch { CleanupFailed = true; }
                    if (!CleanupFailed)
                    {
                        if (selection?.Directory is { } directory)
                            try { directory.Dispose(); } catch { CleanupFailed = true; HostSqliteProviderProfile.RetainUncertainAdmissionInput(directory); }
                        if (sharedRoot is null && rootLease is not null)
                            try { rootLease.Dispose(); } catch { CleanupFailed = true; }
                    }
                    if (CleanupFailed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                    child = null; selection = null; rootLease = null; original = null; originalClose = null; closeScope = null; parent = null; producer = null; consume = null; sharedRoot = null;
                }
            }
        }
        private sealed class InventoryOperation
        {
            private readonly Library owner;
            private Func<string, CancellationToken, Task>? visitor;
            private Func<IServiceOwnedDatabaseCompletePassV1, CancellationToken, Task>? complete;
            internal InventoryOperation(Library owner, Func<string, CancellationToken, Task> visitor,
                Func<IServiceOwnedDatabaseCompletePassV1, CancellationToken, Task> complete)
            { this.owner = owner; this.visitor = visitor; this.complete = complete; }
            private Use? parent;
            private Func<IDisposable>? closeScope;
            private DirectoryRootLease? rootLease;
            private IEnumerator<string>? enumerator;
            private HostPhysicalResourceCustody? candidateCustody;
            private HostPhysicalResourceCustody.HeldDirectory? directory;
            private Task? originalVisitor, originalComplete;
            private Task<OwnedDatabaseJsonStreamReceiptV1>? originalCreate, actualCreate;
            private Task? createDriver;
            private CancellationTokenSource? createCancellation;
            private readonly TaskCompletionSource createPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            [ThreadStatic] private static InventoryOperation? directCompletion;
            // Actual returned Task retained before waiting for guarded publication.
            // This is also the pending-task authority during that handoff.
            private Task? returnedComplete;
            private bool passLive, createAttempted;
            private CancellationToken lifetime;
            private long examined, visited, sweeps;
            internal bool CleanupFailed;
            internal void Bind(Use use, Func<IDisposable> enter) { parent = use; closeScope = enter; }
            private sealed class CompletePass(InventoryOperation actual) : IServiceOwnedDatabaseCompletePassV1
            {
                public Task<OwnedDatabaseJsonStreamReceiptV1> UseCreateNewJsonStreamAsync(string id,
                    Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
                    Func<JsonElement, CancellationToken, Task> consume, CancellationToken token = default) => actual.Create(id, producer, consume, token);
            }
            private Task<OwnedDatabaseJsonStreamReceiptV1> Create(string id,
                Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
                Func<JsonElement, CancellationToken, Task> consume, CancellationToken token)
            {
                TaskCompletionSource<OwnedDatabaseJsonStreamReceiptV1> canonical;
                lock (owner.gate)
                {
                    // Only the actual direct invocation thread gets the synchronous
                    // exception. Escaped callers require the SAME actual Task pending,
                    // including while its guarded publication/await continuation waits.
                    var callback = originalComplete ?? Volatile.Read(ref returnedComplete);
                    if (!passLive || (!ReferenceEquals(directCompletion, this) && callback is not { IsCompleted: false }) ||
                        parent is not { Live: true } || !owner.uses.Contains(parent)) throw Failure(OwnedDatabaseFailureV1.StaleSession);
                    if (createAttempted) throw Failure(OwnedDatabaseFailureV1.Unavailable);
                    createAttempted = true;
                    lifetime.ThrowIfCancellationRequested();
                    canonical = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    originalCreate = canonical.Task; // Reserved before any namespace/provider/callback effect.
                }
                createDriver = RunCreate(); createPublished.TrySetResult();
                return canonical.Task;
                async Task RunCreate()
                {
                    OwnedDatabaseJsonStreamReceiptV1? receipt = null; OwnedDatabaseFailureV1? failure = null; var canceled = false;
                    try
                    {
                        createCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
                        actualCreate = owner.StartSelected(id, true, producer, consume, createCancellation.Token, parent, rootLease);
                        receipt = await actualCreate.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { canceled = true; }
                    catch (OwnedDatabaseResourceExceptionV1 error) { failure = error.Code; if (error.Code == OwnedDatabaseFailureV1.CleanupUnverified) CleanupFailed = true; }
                    catch (Exception) { failure = OwnedDatabaseFailureV1.CallbackFailed; }
                    finally
                    {
                        try { createCancellation?.Dispose(); createCancellation = null; }
                        catch { CleanupFailed = true; if (createCancellation is not null) HostSqliteProviderProfile.RetainUncertainAdmissionInput(createCancellation); }
                    }
                    if (CleanupFailed) canonical.TrySetException(Failure(OwnedDatabaseFailureV1.CleanupUnverified));
                    else if (failure is { } code) canonical.TrySetException(Failure(code));
                    else if (canceled) canonical.TrySetCanceled();
                    else canonical.TrySetResult(receipt!);
                }
            }
            internal async Task<OwnedDatabaseInventoryReceiptV1> RunAsync(IServiceOwnedDatabaseSessionV1 unused, CancellationToken token)
            {
                lifetime = token;
                var bodyFailed = false;
                try
                {
                    rootLease = DirectoryRootLease.Observe(owner.root);
                    if (rootLease.Root is not null) await WalkAsync(token).ConfigureAwait(false);
                    rootLease.RequireObserved(); token.ThrowIfCancellationRequested();
                    lock (owner.gate) passLive = true;
                    try
                    {
                        using var scope = closeScope!();
                        // Thread-local and non-flowing: only direct synchronous callback
                        // creation is admitted before its actual Task has been returned.
                        var prior = directCompletion; directCompletion = this;
                        Task returned;
                        try { returned = complete!(new CompletePass(this), token) ?? throw Failure(OwnedDatabaseFailureV1.CallbackFailed); }
                        finally { directCompletion = prior; } // Revoke BEFORE waiting for owner.gate.
                        Volatile.Write(ref returnedComplete, returned);
                        lock (owner.gate) originalComplete = returned;
                        await returned.ConfigureAwait(false);
                    }
                    finally { lock (owner.gate) passLive = false; }
                    token.ThrowIfCancellationRequested();
                    if (CleanupFailed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                    return new(examined, visited, sweeps);
                }
                catch { bodyFailed = true; throw; }
                finally
                {
                    lock (owner.gate) passLive = false;
                    if (originalCreate is not null)
                    {
                        try { await originalCreate.ConfigureAwait(false); } catch { /* Neutral outcome is checked below. */ }
                        await createPublished.Task.ConfigureAwait(false);
                        if (createDriver is not null) await createDriver.ConfigureAwait(false);
                    }
                    CloseSweep();
                    if (rootLease is not null) try { rootLease.Dispose(); } catch { CleanupFailed = true; }
                    if (CleanupFailed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                    // An unawaited failed create cannot be converted into healthy completion.
                    var createFailed = originalCreate is { IsCompletedSuccessfully: false };
                    rootLease = null; originalVisitor = null; originalComplete = null; Volatile.Write(ref returnedComplete, null); originalCreate = null; actualCreate = null;
                    createDriver = null; parent = null; closeScope = null; visitor = null; complete = null; lifetime = default;
                    if (createFailed && !bodyFailed) throw Failure(OwnedDatabaseFailureV1.Unavailable);
                }
            }
            private void CloseCandidate()
            {
                var original = candidateCustody; candidateCustody = null;
                if (original is not null) try { original.Dispose(); }
                    catch { CleanupFailed = true; HostSqliteProviderProfile.RetainUncertainAdmissionInput(original); }
            }
            private void CloseSweep()
            {
                CloseCandidate();
                var original = enumerator; enumerator = null;
                if (original is not null) try { original.Dispose(); }
                    catch { CleanupFailed = true; HostSqliteProviderProfile.RetainUncertainAdmissionInput(original); }
                var held = directory; directory = null;
                if (held is not null) try { held.Dispose(); }
                    catch { CleanupFailed = true; HostSqliteProviderProfile.RetainUncertainAdmissionInput(held); }
            }
            private async Task WalkAsync(CancellationToken token)
            {
                var root = rootLease!.Root!.ExactPath;
                var path = root; string? after = null; var files = true; var quantum = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested(); rootLease.RequireObserved();
                    directory = HostPhysicalResourceCustody.OpenExistingDirectory(path);
                    sweeps = checked(sweeps + 1);
                    enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
                    string? candidate = null;
                    while (enumerator.MoveNext())
                    {
                        token.ThrowIfCancellationRequested(); directory.RequireHeld();
                        examined = checked(examined + 1);
                        var entry = enumerator.Current; ScopedFilePolicy.RejectLinks(entry);
                        var attributes = File.GetAttributes(entry); var leaf = Path.GetFileName(entry);
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if ((after is null || StringComparer.Ordinal.Compare(leaf, after) > 0) &&
                                (candidate is null || StringComparer.Ordinal.Compare(leaf, candidate) < 0)) candidate = leaf;
                        }
                        else if (files && (leaf.Equals(owner.declaration.DatabaseFileName, StringComparison.OrdinalIgnoreCase) ||
                            leaf.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase)))
                        {
                            var id = Path.GetFileName(path);
                            if (leaf != owner.declaration.DatabaseFileName || Path.GetDirectoryName(path) != root || !ResourceId(id))
                                throw Failure(OwnedDatabaseFailureV1.OwnershipUnproven);
                            candidateCustody = HostPhysicalResourceCustody.OpenExistingFile(entry);
                            candidateCustody.RequireHeld();
                            using var scope = closeScope!();
                            originalVisitor = visitor!(id, token) ?? throw Failure(OwnedDatabaseFailureV1.CallbackFailed);
                            await originalVisitor.ConfigureAwait(false); originalVisitor = null;
                            candidateCustody.RequireHeld(); visited = checked(visited + 1);
                            CloseCandidate();
                            if (CleanupFailed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                        }
                        if (++quantum == ServiceOwnedDatabaseInventoryContractV1.WorkQuantum)
                        { quantum = 0; await Task.Yield(); } // Sweep, candidate and cursor survive this scheduling window.
                    }
                    CloseSweep(); // Real EOF AND original enumerator/held-dir disposal before advancing/completion.
                    if (CleanupFailed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                    if (candidate is not null) { path = Path.Combine(path, candidate); after = null; files = true; continue; }
                    if (path == root) break;
                    after = Path.GetFileName(path); path = Path.GetDirectoryName(path)!; files = false;
                }
            }
        }
        public Task<OwnedDatabaseCloseResultV1> CloseAsync()
        {
            RejectReentrantClose();
            TaskCompletionSource<OwnedDatabaseCloseResultV1> completion;
            lock (gate)
            {
                if (close is not null) return close;
                state = OwnedDatabaseCloseStateV1.Closing;
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
            }
            _ = RunClose(); return completion.Task;
            async Task RunClose()
            {
                HostPhysicalResourceOwnership.CloseTicket? ticket = null; var cleared = 0;
                try
                {
                    Use[] pending; lock (gate) pending = uses.ToArray();
                    foreach (var use in pending) await use.Completion.Task.ConfigureAwait(false);
                    lock (gate) if (uses.Any(use => use.CleanupFailed) || uncertain.Count != 0) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                    ticket = manager.physical.BeginClose(physicalOwner);
                    await ticket.DrainAsync().ConfigureAwait(false);
                    var last = ticket.RetireOwner();
                    var failed = false;
                    foreach (var resource in last)
                    {
                        try { cleared += manager.provider.ReleasePools(resource.ExactPoolKeys); resource.FinalizeNative(); }
                        catch { resource.ReportFailure(); failed = true; }
                    }
                    if (failed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                    lock (gate) { state = OwnedDatabaseCloseStateV1.Closed; resources.Clear(); uses.Clear(); }
                    completion.TrySetResult(new(OwnedDatabaseCloseStateV1.Closed, attempted, terminal, connectionAttempts, connectionClosed, cleared, true, "none"));
                }
                catch (Exception originalFailure)
                {
                    lock (gate) { retainedCloseFailure = originalFailure; state = OwnedDatabaseCloseStateV1.CloseFailed; }
                    try { (ticket ?? manager.physical.BeginClose(physicalOwner)).ReportFailure(); } catch { }
                    completion.TrySetException(Failure(OwnedDatabaseFailureV1.CleanupUnverified));
                }
            }
        }
        public ValueTask DisposeAsync() => new(CloseAsync());
    }
    // One use owns this object before either callback is invoked. It never
    // aggregates domain data, queues a second chunk or exports callback errors.
    internal sealed class JsonStreamOperation : IServiceOwnedDatabaseJsonEmitterV1
    {
        private readonly object gate = new();
        private Func<IServiceOwnedDatabaseSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task>? producer;
        private Func<JsonElement, CancellationToken, Task>? consume;
        private Task? originalProducer;
        private Func<IDisposable>? enterDeliveryCloseScope;
        internal void BindDeliveryCloseScope(Func<IDisposable> enter) => enterDeliveryCloseScope = enter;
        private CancellationTokenSource? linked;
        private readonly AsyncLocal<Emission?> delivery = new();
        private Emission? pending;
        private bool started, revoked, canceled;
        private OwnedDatabaseFailureV1? failure;
        private Exception? retainedCleanupFailure;
        private long accepted, delivered, bytesDelivered;
        internal bool CleanupFailed { get; private set; }
        private sealed class Emission
        {
            internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task? Original;
            internal Task? Driver;
            internal bool Live = true;
            internal OwnedDatabaseFailureV1? Failure;
            internal bool Canceled;
            internal int Bytes;
        }
        internal JsonStreamOperation(
            Func<IServiceOwnedDatabaseSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
            Func<JsonElement, CancellationToken, Task> consume)
        { this.producer = producer; this.consume = consume; }
        internal async Task<OwnedDatabaseJsonStreamReceiptV1> RunAsync(IServiceOwnedDatabaseSessionV1 session, CancellationToken token)
        {
            lock (gate)
            {
                if (started) throw Failure(OwnedDatabaseFailureV1.StaleSession);
                started = true;
            }
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(token);
                originalProducer = producer!(session, this, linked.Token) ?? throw Failure(OwnedDatabaseFailureV1.CallbackFailed);
                await originalProducer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { lock (gate) canceled = true; }
            catch (OwnedDatabaseResourceExceptionV1 error) { lock (gate) failure ??= error.Code; }
            catch { lock (gate) failure ??= OwnedDatabaseFailureV1.CallbackFailed; }
            finally
            {
                Emission? issued;
                lock (gate) { revoked = true; issued = pending; }
                if (issued is not null)
                    try { await issued.Completion.Task.ConfigureAwait(false); }
                    catch { /* Its neutral outcome was recorded before canonical settlement. */ }
                try { linked?.Dispose(); }
                catch (Exception error) { lock (gate) { CleanupFailed = true; retainedCleanupFailure = error; } }
                lock (gate)
                {
                    if (!CleanupFailed)
                    {
                        producer = null; consume = null; originalProducer = null; enterDeliveryCloseScope = null;
                        linked = null; pending = null; retainedCleanupFailure = null;
                    }
                }
            }
            lock (gate)
            {
                if (CleanupFailed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                if (failure is { } code) throw Failure(code);
                if (canceled) throw new OperationCanceledException("Owned database operation canceled.", CancellationToken.None);
                return new(accepted, delivered, bytesDelivered);
            }
        }
        public Task EmitAsync(JsonElement chunk, CancellationToken cancellationToken = default)
        {
            Emission emission;
            lock (gate)
            {
                if (!started || revoked || linked is null) throw Failure(OwnedDatabaseFailureV1.StaleSession);
                if (delivery.Value is { Live: true }) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
                if (failure is { } code) throw Failure(code);
                if (canceled) throw new OperationCanceledException("Owned database operation canceled.", CancellationToken.None);
                if (pending is not null) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
                emission = new(); pending = emission; // Before detachment, cancellation or callback effects.
            }
            emission.Driver = DeliverAsync(emission, chunk, cancellationToken);
            _ = CompleteAsync(emission);
            return emission.Completion.Task;
        }
        private async Task DeliverAsync(Emission emission, JsonElement chunk, CancellationToken callerToken)
        {
            CancellationTokenSource? cancellation = null;
            try
            {
                var detached = CopyJson(chunk, ServiceOwnedDatabaseJsonStreamContractV1.MaximumChunkUtf8Bytes, 32768);
                emission.Bytes = Encoding.UTF8.GetByteCount(detached.GetRawText()); // Already bounded compact JSON.
                lock (gate) { accepted = checked(accepted + 1); }
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(linked!.Token, callerToken);
                cancellation.Token.ThrowIfCancellationRequested();
                var prior = delivery.Value; delivery.Value = emission;
                IDisposable? closeScope = null;
                try
                {
                    closeScope = enterDeliveryCloseScope?.Invoke();
                    emission.Original = consume!(detached, cancellation.Token) ?? throw Failure(OwnedDatabaseFailureV1.CallbackFailed);
                    await emission.Original.ConfigureAwait(false);
                }
                finally
                {
                    try { closeScope?.Dispose(); }
                    catch (Exception error) { lock (gate) { CleanupFailed = true; retainedCleanupFailure = error; } }
                    delivery.Value = prior;
                }
            }
            catch (OperationCanceledException) { emission.Canceled = true; }
            catch (OwnedDatabaseResourceExceptionV1 error) { emission.Failure = error.Code; }
            catch (OverflowException) { emission.Failure = OwnedDatabaseFailureV1.LimitExceeded; }
            catch { emission.Failure = OwnedDatabaseFailureV1.CallbackFailed; }
            finally
            {
                if (emission.Failure is not null || emission.Canceled)
                {
                    lock (gate) { failure ??= emission.Failure; canceled |= emission.Canceled; }
                    try { linked!.Cancel(); }
                    catch (Exception error) { lock (gate) { CleanupFailed = true; retainedCleanupFailure = error; } }
                }
                try { cancellation?.Dispose(); }
                catch (Exception error) { lock (gate) { CleanupFailed = true; retainedCleanupFailure = error; } }
            }
        }
        private async Task CompleteAsync(Emission emission)
        {
            // Actual delivery orchestration (including consumer/cancellation cleanup)
            // is terminal before its canonical task can release the single slot.
            try { await emission.Driver!.ConfigureAwait(false); }
            catch (Exception error)
            {
                // An unexpected orchestration fault is uncertain cleanup, not
                // permission to drop originals or leave a pending canonical task.
                lock (gate) { CleanupFailed = true; retainedCleanupFailure = error; }
            }
            lock (gate)
            {
                if (!CleanupFailed && emission.Failure is null && !emission.Canceled)
                {
                    try { delivered = checked(delivered + 1); bytesDelivered = checked(bytesDelivered + emission.Bytes); }
                    catch (OverflowException) { emission.Failure = OwnedDatabaseFailureV1.LimitExceeded; failure ??= emission.Failure; }
                }
                if (CleanupFailed) emission.Completion.TrySetException(Failure(OwnedDatabaseFailureV1.CleanupUnverified));
                else if (emission.Failure is { } code) emission.Completion.TrySetException(Failure(code));
                else if (emission.Canceled) emission.Completion.TrySetCanceled();
                else emission.Completion.TrySetResult();
                emission.Live = false;
                if (!CleanupFailed) { emission.Original = null; emission.Driver = null; pending = null; }
            }
        }
    }

    // This policy applies only to explicitly admitted stream owners. The full
    // public envelope, not a guessed data/whitespace quota, remains authoritative.
    internal static JsonElement DetachOuterCommand(JsonElement value)
    {
        var detached = CopyJson(value, LocalWorkerProtocol.MaximumFrameBytes, 2097152);
        var original = LocalWorkerProtocol.WriteAsync(Stream.Null, CommandResult.Ok(detached), CancellationToken.None);
        original.GetAwaiter().GetResult();
        return detached;
    }
    private sealed class BoundedJsonBuffer(int maximum) : MemoryStream
    {
        private void Require(int count)
        { if (count < 0 || Position > maximum - count) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); }
        public override void Write(byte[] buffer, int offset, int count) { Require(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Require(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Require(1); base.WriteByte(value); }
    }
    private static JsonElement CopyJson(JsonElement value, int maximumBytes, int maximumNodes)
    {
        if (value.ValueKind == JsonValueKind.Undefined) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
        using var buffer = new BoundedJsonBuffer(maximumBytes);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = 32 })) value.WriteTo(writer);
        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        var nodes = 0; Validate(document.RootElement);
        return document.RootElement.Clone();
        void Validate(JsonElement item)
        {
            if (++nodes > maximumNodes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            if (item.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject())
                { if (!names.Add(property.Name)) throw Failure(OwnedDatabaseFailureV1.InvalidInput); Validate(property.Value); }
            }
            else if (item.ValueKind == JsonValueKind.Array)
                foreach (var child in item.EnumerateArray()) Validate(child);
            else if (item.ValueKind == JsonValueKind.String) _ = item.GetString();
        }
    }

    private static JsonElement Detach(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
        var text = value.GetRawText();
        if (Encoding.UTF8.GetByteCount(text) > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        var nodes = 0; Validate(doc.RootElement);
        return doc.RootElement.Clone();
        void Validate(JsonElement item)
        {
            if (++nodes > 32768) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            if (item.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
                    Validate(property.Value);
                }
            }
            else if (item.ValueKind == JsonValueKind.Array)
                foreach (var child in item.EnumerateArray()) Validate(child);
            else if (item.ValueKind == JsonValueKind.String) _ = item.GetString();
        }
    }
}
