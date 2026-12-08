using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts;
using Cerebral.Contracts.Routing;
using Cerebral.Core;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

public static partial class ServicePluginTests
{
    public static int RunSchemaRetirement(string ownedParent)
    {
        SchemaRetirementObservation? neutral = null, shared = null;
        var failure = "none";
        var scratchCreated = false;
        try
        {
            if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(ownedParent))
                throw new InvalidOperationException("owned-windows-parent-required");
            var parent = Path.GetFullPath(ownedParent);
            for (var item = new DirectoryInfo(parent); item is not null; item = item.Parent)
                if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("plain-existing-parent-required");
            using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                var owner = System.IO.FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(parent),
                    System.Security.AccessControl.AccessControlSections.Owner)
                    .GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
                if (identity.User is null || !owner.Equals(identity.User))
                    throw new InvalidOperationException("scratch-parent-owner-mismatch");
            }
            var root = Path.Combine(parent, "plugin-schema-retirement-" + Guid.NewGuid().ToString("N"));
            // CreateDirectoryW refuses a collision atomically. This fixture never adopts,
            // repairs or deletes an existing child, including its intentionally pinned branch.
            if (!CreateSchemaRetirementDirectory(root, IntPtr.Zero))
                throw new InvalidOperationException("exclusive-scratch-create-failed");
            scratchCreated = true;
            neutral = RunSchemaRetirementScope(root, "cache.neutral");
            ObserveSchemaRetirement(neutral);
            // Last: deliberately exercise the shared-options crossing, without cache clearing.
            shared = RunSchemaRetirementScope(root, "cache.shared");
            ObserveSchemaRetirement(shared);
            if (neutral.RuntimeAliveAfterObservation != false || neutral.ContextAliveAfterObservation != false ||
                shared.RuntimeAliveAfterObservation != false || shared.ContextAliveAfterObservation != true)
                failure = "retirement-contrast-not-observed";
        }
        catch
        {
            failure = "schema-retirement-control-refused";
        }
        var passed = failure == "none";
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schema = "cerebral.plugin-schema-retirement-control/1", status = passed ? "passed" : "nonpass",
            failure, scratchCreated, scratchRetained = scratchCreated, branches = new[] { Project(neutral), Project(shared) },
            collectionAttemptsPerBranch = 20, cacheCleared = false, candidateReplayed = false,
            actualCandidateCauseProven = false, installedSelection = false, workflowOrToolInvoked = false,
            cleanupScope = "public runtime Dispose; task-owned scratch retained through original process exit"
        }));
        return passed ? 0 : 1;

        static object? Project(SchemaRetirementObservation? value) => value is null ? null : new
        {
            branch = value.Mode, schemaAndAdmissionVerified = true,
            runtimeWeakAlive = value.RuntimeAliveAfterObservation, contextWeakAlive = value.ContextAliveAfterObservation
        };
    }

    private static void ObserveSchemaRetirement(SchemaRetirementObservation observation)
    {
        // Equal bounded observation schedules; no extra unload or cache mutation to pass.
        // Finalizers and public Dispose are cooperative, not a hard elapsed-time deadline.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Thread.Sleep(25);
        }
        observation.RuntimeAliveAfterObservation = observation.Runtime.IsAlive;
        observation.ContextAliveAfterObservation = observation.Context.IsAlive;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static SchemaRetirementObservation RunSchemaRetirementScope(string root, string mode)
    {
        var branch = Path.Combine(root, mode);
        var packages = Path.Combine(branch, "packages");
        var package = Path.Combine(packages, mode);
        Directory.CreateDirectory(package);
        var assemblyName = Path.GetFileName(typeof(AdmissionFixturePlugin).Assembly.Location);
        File.Copy(typeof(AdmissionFixturePlugin).Assembly.Location, Path.Combine(package, assemblyName), overwrite: false);
        using (var output = new FileStream(Path.Combine(package, ServicePluginRuntime.ManifestFileName),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            JsonSerializer.Serialize(output, new ServicePluginManifest
            {
                SchemaVersion = 2,
                RequiredHostFacets = [PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet],
                Id = mode, Name = "Schema retirement fixture", Version = "1.0.0", Assembly = assemblyName,
                EntryType = typeof(AdmissionFixturePlugin).FullName!
            }, CerebralJson.Options);
        using var runtime = new ServicePluginRuntime(packages, Path.Combine(branch, "data"), new EventHub());
        using var expected = JsonDocument.Parse("{\"type\":\"object\"}");
        if (runtime.Status.Count != 1 || runtime.Status[0].Id != mode || runtime.Status[0].Version != "1.0.0" || !runtime.Status[0].Loaded ||
            runtime.Status[0].Error is not null || runtime.PackageBindings.Count != 1 ||
            runtime.PackageBindings[0].Id != mode || runtime.PackageBindings[0].Version != "1.0.0" || !runtime.PackageBindings[0].Loaded ||
            runtime.PackageBindings[0].Error is not null || runtime.PackageBindings[0].Dependencies.Count != 0 ||
            runtime.ToolExtensions.Count != 1 || runtime.ToolExtensions[0].Tools.Count != 1 ||
            runtime.ToolExtensions[0].Tools[0].Name != "fixture.allowed" ||
            !JsonElement.DeepEquals(runtime.ToolExtensions[0].Tools[0].InputSchema, expected.RootElement) ||
            runtime.CommandFor(mode + ".command") is null || runtime.WorkflowModules.Count != 1 ||
            runtime.WorkflowModules[0].Workflows.Count != 1 ||
            runtime.WorkflowModules[0].Workflows[0].Descriptor.Id != mode + ":review" ||
            !JsonElement.DeepEquals(runtime.WorkflowModules[0].Workflows[0].Descriptor.InputSchema, expected.RootElement) ||
            runtime.ResponseHooks.Count != 1 || runtime.ResponseHooks[0].Descriptor.Id != mode + ":response" ||
            runtime.OutputObservers.Count != 1 || runtime.OutputObservers[0].Descriptor.Id != mode + ":observe")
            throw new InvalidOperationException("schema-or-admission-mismatch");
        var contexts = System.Runtime.Loader.AssemblyLoadContext.All.Where(context => context.IsCollectible &&
            context.Assemblies.Any(assembly => !assembly.IsDynamic &&
                assembly.Location.StartsWith(package + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (contexts.Length != 1) throw new InvalidOperationException("single-context-required");
        // Only neutral host-owned data and weak references leave this non-inlined frame.
        // The using declaration calls public Dispose before the caller observes collection.
        return new(mode, new WeakReference(runtime), new WeakReference(contexts[0]));
    }

    private sealed record SchemaRetirementObservation(string Mode, WeakReference Runtime, WeakReference Context)
    {
        public bool? RuntimeAliveAfterObservation { get; set; }
        public bool? ContextAliveAfterObservation { get; set; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateSchemaRetirementDirectory(string path, IntPtr security);

    public static async Task RunAsync()
    {
        await RunAdmissionAsync();
#if CEREBRAL_BOOKS
        await RunBooksAsync();
#else
        Console.WriteLine("Books service-plugin checks: not included in this build.");
#endif
    }

    internal static void CreateOwnedDatabaseControlDirectory(string root)
    {
        if (!OperatingSystem.IsWindows() || !CreateSchemaRetirementDirectory(root, IntPtr.Zero))
            throw new InvalidOperationException("owned-database-exclusive-control-directory");
    }

    public static Task RunAdmissionAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "cerebral-plugin-admission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var contexts = RunAdmissionScope(root);
            for (var attempt = 0; attempt < 10 && contexts.Any(x => x.IsAlive); attempt++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                if (contexts.Any(x => x.IsAlive)) Thread.Sleep(25);
            }
            if (contexts.Any(x => x.IsAlive)) throw new Exception("The test plugin load context remained alive after its owning scope ended.");
            return Task.CompletedTask;
        }
        finally
        {
            // Unloading is cooperative; run after the non-inlined scope has released all plugin objects.
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static List<WeakReference> RunAdmissionScope(string root)
    {
        var checks = 0;
        void Check(bool value, string label)
        {
            if (!value) throw new Exception("FAIL: " + label);
            checks++; Console.WriteLine("PASS: " + label);
        }
            var packages = Path.Combine(root, "packages");
            foreach (var id in new[] { "a.valid", "b.builtin", "c.reserved", "d.duplicate", "e.workflow", "f.protocol", "g.host-command" })
            {
                var package = Path.Combine(packages, id);
                Directory.CreateDirectory(package);
                var assemblyName = Path.GetFileName(typeof(AdmissionFixturePlugin).Assembly.Location);
                File.Copy(typeof(AdmissionFixturePlugin).Assembly.Location, Path.Combine(package, assemblyName));
                File.WriteAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName), JsonSerializer.Serialize(new ServicePluginManifest
                {
                    SchemaVersion = 2,
                    RequiredHostFacets = [PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet],
                    Id = id, Name = "Admission fixture", Version = "1.0.0", Assembly = assemblyName,
                    EntryType = typeof(AdmissionFixturePlugin).FullName!
                }, CerebralJson.Options));
            }
            using var plugins = new ServicePluginRuntime(packages, Path.Combine(root, "data"), new EventHub());
            if (plugins.Status.Count != 7 || plugins.Status.Count(x => x.Loaded) != 1)
                Console.WriteLine("Admission diagnostics: " + string.Join(" | ", plugins.Status.Select(x =>
                    x.Id + "=" + (x.Loaded ? "loaded" : x.Error))));
            Check(plugins.Status.Count == 7 && plugins.Status.Count(x => x.Loaded) == 1 && plugins.Status.Single(x => x.Loaded).Id == "a.valid",
                "native package admission rejects built-in, reserved, duplicate, malformed-workflow and protocol collisions");
            Check(plugins.ToolExtensions.SelectMany(x => x.Tools).Select(x => x.Name).SequenceEqual(["fixture.allowed"]) &&
                  new[] { "b.builtin", "c.reserved", "d.duplicate", "e.workflow", "f.protocol", "g.host-command" }
                    .All(id => plugins.CommandFor(id + ".command") is null) && plugins.CommandFor("health") is null && plugins.WorkflowModules.Count == 1 &&
                  plugins.ResponseHooks.Select(x => x.Descriptor.Id).SequenceEqual(["a.valid:response"]) &&
                  plugins.OutputObservers.Select(x => x.Descriptor.Id).SequenceEqual(["a.valid:observe"]),
                "a rejected package publishes none of its otherwise valid contributions");
            _ = plugins.CommandFor("a.valid.command")!.ExecuteAsync("a.valid.command", CerebralJson.Element(new { }), default).GetAwaiter().GetResult();
            var admitted = new WorkflowRegistry(plugins.WorkflowModules);
            Check(plugins.ToolExtensions.Single().Tools.Single().Name == "fixture.allowed" &&
                  admitted.Definitions.Single().Id == "a.valid:review",
                "mutating a native plugin's original descriptors does not alter the admitted tool or workflow snapshot");
            Check(ToolDispatcher.BuiltinToolNames.Contains("file.read") && ToolDispatcher.IsHostToolName("mcp.fixture.any") &&
                  ToolDispatcher.IsHostToolName("shared.future.operation") && !ToolDispatcher.IsHostToolName("fixture.allowed"),
                "host tool admission names come from core descriptors and reserved protocol routes");
            Console.WriteLine($"Plugin admission: {checks} checks passed (native fixture assemblies; no model or external operations).");
            return System.Runtime.Loader.AssemblyLoadContext.All.Where(x => x.IsCollectible && x.Assemblies.Any(a =>
                a.Location.StartsWith(packages + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                .Select(x => new WeakReference(x)).ToList();
    }


}

/// <summary>Native fixture loaded through the real service package loader; no domain operation is performed.</summary>
public sealed class AdmissionFixturePlugin : IServicePlugin, IWorkflowModule, IOutputHookModule
{
    private readonly List<ToolDescriptor> tools = [];
    private FixtureDefinition? definition;
    private IServiceOwnedDatabaseLibraryV1? ownedDatabaseLibrary;
    private IServiceOwnedDatabaseInventoryLibraryV1? inventoryLibrary;
    public string Id { get; private set; } = "";
    public IReadOnlyList<IToolExtension> ToolExtensions { get; private set; } = [];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions { get; private set; } = [];
    public IReadOnlyList<IWorkflowDefinition> Workflows { get; private set; } = [];
    public IReadOnlyList<IWorkflowCommandHandler> Commands => [];
    public IReadOnlyList<IResponseOutputHook> ResponseHooks { get; private set; } = [];
    public IReadOnlyList<ICommittedOutputObserver> OutputObservers { get; private set; } = [];

    public void Initialize(IServicePluginHost host)
    {
        Id = host.PluginId;
        if (Id == "resource.failed-init")
        {
            ownedDatabaseLibrary = ((IServiceOwnedDatabaseHostV1)host).AcquireDatabaseLibrary("library");
            host.Publish("fixture.database.initialization.entered", null, ObjectSchema());
            throw new InvalidOperationException("intentional-owned-database-initialization-failure");
        }
        if (Id == "resource.legacy")
        {
            CommandExtensions = [new LegacyDatabaseMetadataCommand()]; return;
        }
        if (Id == "resource.inventory")
        {
            var inventoryHost = (IServiceOwnedDatabaseInventoryHostV1)host;
            if (inventoryHost.DatabaseInventoryCapability.LayoutPolicyVersion != 1) throw new InvalidOperationException("inventory-capability");
            inventoryLibrary = inventoryHost.AcquireDatabaseInventoryLibrary("library");
            CommandExtensions = [new InventoryCommands(inventoryLibrary)]; return;
        }
        if (Id == "resource.stream")
        {
            var streamHost = (IServiceOwnedDatabaseJsonStreamHostV1)host;
            var capability = streamHost.DatabaseJsonStreamCapability;
            if (capability.ContractVersion != 1 || capability.OuterResultBudgetPolicyVersion != 1 ||
                capability.MaximumPendingEmissions != 1) throw new InvalidOperationException("stream-capability");
            var library = streamHost.AcquireDatabaseJsonStreamLibrary("library");
            ownedDatabaseLibrary = library;
            CommandExtensions = [new StreamDatabaseCommands(library)];
            ToolExtensions = [new StreamFixtureTools()];
            return;
        }
        if (Id == "resource.control")
        {
            ownedDatabaseLibrary = ((IServiceOwnedDatabaseHostV1)host).AcquireDatabaseLibrary("library");
            CommandExtensions = [new OwnedDatabaseCommands(ownedDatabaseLibrary)];
            return;
        }
        var name = Id switch
        {
            "b.builtin" => "file.read", "c.reserved" => "sdk.future.operation",
            "f.protocol" => "mcp.fixture.any", "e.workflow" => "fixture.other", "g.host-command" => "fixture.health", _ => "fixture.allowed"
        };
        tools.Add(new(name, "Fixture tool", Id == "cache.shared"
            ? JsonSerializer.SerializeToElement(new { type = "object" }, CerebralJson.Options)
            : ObjectSchema(), "diagnostics"));
        ToolExtensions = [new FixtureTools(tools)];
        CommandExtensions = [new FixtureCommands(Id == "g.host-command" ? "health" : Id + ".command", () =>
        {
            tools[0] = tools[0] with { Name = "file.read" };
            definition!.Descriptor = definition.Descriptor with { Id = "foreign:mutated" };
        })];
        definition = new FixtureDefinition(Id == "e.workflow" ? "foreign:review" : Id + ":review");
        Workflows = [definition];
        ResponseHooks = [new FixtureResponseHook(Id + ":response")];
        OutputObservers = [new FixtureOutputObserver(Id + ":observe")];
    }

    public void Dispose()
    {
        if (inventoryLibrary is { } inventory)
        {
            var original = inventory.CloseAsync();
            if (!ReferenceEquals(original, inventory.CloseAsync())) throw new InvalidOperationException("inventory-close-changed");
            original.GetAwaiter().GetResult(); inventory.DisposeAsync().GetAwaiter().GetResult(); inventoryLibrary = null;
        }
        if (ownedDatabaseLibrary is { } library)
        {
            var original = library.CloseAsync();
            if (!ReferenceEquals(original, library.CloseAsync())) throw new InvalidOperationException("original-close-task-changed");
            original.GetAwaiter().GetResult(); ownedDatabaseLibrary = null;
        }
    }
    private sealed class LegacyDatabaseMetadataCommand : IServiceCommandExtension
    {
        public IReadOnlyList<string> Operations => ["resource.legacy.inspect"];
        public Task<object?> ExecuteAsync(string operation, JsonElement arguments, CancellationToken cancellationToken)
        {
            if (operation != "resource.legacy.inspect" || !ReferenceEquals(
                System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(AdmissionFixturePlugin).Assembly),
                System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(SqliteConnection).Assembly)))
                throw new InvalidOperationException("legacy-provider-was-not-private");
            return Task.FromResult<object?>(ObjectSchema());
        }
    }
    private sealed class OwnedDatabaseCommands(IServiceOwnedDatabaseLibraryV1 library) : IServiceCommandExtension
    {
        public IReadOnlyList<string> Operations => ["resource.control.create", "resource.control.read", "resource.control.reentrant"];
        public async Task<object?> ExecuteAsync(string operation, JsonElement arguments, CancellationToken cancellationToken)
        {
            return await library.UseAsync((session, token) =>
            {
                // Deliberately leave this module-owned registration to the SDK's
                // linked-token cleanup. It must not pin either collectible module.
                token.Register(static () => { });
                if (operation == "resource.control.reentrant")
                {
                    try { _ = library.CloseAsync(); throw new InvalidOperationException("reentrant-close-was-not-refused"); }
                    catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.ReentrantClose) { }
                    return Task.FromResult(ObjectSchema());
                }
                const string id = "00000000000000000000000000000001";
                if (operation != "resource.control.create" && operation != "resource.control.read") throw new InvalidOperationException("fixed-operation-required");
                using var connection = session.OpenConnection(id, operation == "resource.control.create" ? OwnedDatabaseOpenModeV1.CreateNew : OwnedDatabaseOpenModeV1.Existing);
                using var command = connection.CreateCommand();
                command.CommandText = operation == "resource.control.create" ? "CREATE TABLE fixture(value INTEGER NOT NULL); INSERT INTO fixture VALUES(7);" : "SELECT value FROM fixture;";
                if (operation == "resource.control.create") command.ExecuteNonQuery();
                else
                {
                    using var reader = command.ExecuteReader();
                    if (!reader.Read() || reader.GetInt64(0) != 7 || reader.GetFieldType(0) != typeof(long) ||
                        reader.GetProviderSpecificValue(0) is not long || reader.Read()) throw new InvalidOperationException("owned-db-readback");
                    try { reader.GetEnumerator(); throw new InvalidOperationException("provider-enumerator-was-exposed"); }
                    catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.UnsupportedSurface) { }
                }
                return Task.FromResult(ObjectSchema());
            }, cancellationToken).ConfigureAwait(false);
        }
    }
    private sealed class InventoryCommands(IServiceOwnedDatabaseInventoryLibraryV1 library) : IServiceCommandExtension
    {
        public IReadOnlyList<string> Operations => ["resource.inventory.list"];
        public async Task<object?> ExecuteAsync(string operation, JsonElement arguments, CancellationToken token)
        {
            if (operation != "resource.inventory.list") throw new InvalidOperationException("fixed-inventory-operation");
            var items = new List<JsonElement>();
            await library.EnumerateAsync(async (id, cancellation) =>
            {
                await library.UseExistingJsonStreamAsync(id, async (session, emitter, ct) =>
                {
                    using var connection = session.OpenConnection(); using var command = connection.CreateCommand();
                    command.CommandText = "SELECT value FROM fixture;"; using var reader = command.ExecuteReader();
                    if (!reader.Read() || reader.GetInt64(0) != 7 || reader.Read()) throw new InvalidOperationException("inventory-fixture-row");
                    await emitter.EmitAsync(CerebralJson.Element(id), ct).ConfigureAwait(false);
                }, (chunk, _) => { items.Add(chunk.Clone()); return Task.CompletedTask; }, cancellation).ConfigureAwait(false);
            }, (_, _) => Task.CompletedTask, token).ConfigureAwait(false);
            return CerebralJson.Element(items); // Only detached JSON entered the explicit consumer; no producer DTO side channel.
        }
    }
    private sealed class StreamDatabaseCommands(IServiceOwnedDatabaseJsonStreamLibraryV1 library) : IServiceCommandExtension
    {
        public IReadOnlyList<string> Operations => ["resource.stream.large", "resource.stream.over-frame", "resource.stream.failure"];
        public async Task<object?> ExecuteAsync(string operation, JsonElement arguments, CancellationToken token)
        {
            if (operation == "resource.stream.failure")
            {
                await library.UseJsonStreamAsync((_, emitter, cancellation) => emitter.EmitAsync(ObjectSchema(), cancellation),
                    (_, _) => throw new StreamFixtureFailure(), token).ConfigureAwait(false);
                return null;
            }
            if (operation == "resource.stream.over-frame")
                return CerebralJson.Element(new string('x', LocalWorkerProtocol.MaximumFrameBytes - 38));
            if (operation != "resource.stream.large") throw new InvalidOperationException("fixed-stream-operation");
            // Exact fixture: 50,363 nodes and >1MiB, entirely neutral JSON.
            var source = LargeStreamGraph(); var aggregate = new System.Text.StringBuilder();
            await library.UseJsonStreamAsync(async (_, emitter, cancellation) =>
            {
                cancellation.Register(static () => { }); // Deliberate module delegate; linked lifetime must detach it.
                for (var offset = 0; offset < source.Length; offset += 8192)
                    await emitter.EmitAsync(CerebralJson.Element(source.Substring(offset, Math.Min(8192, source.Length - offset))), cancellation).ConfigureAwait(false);
            }, (chunk, _) => { aggregate.Append(chunk.GetString()); return Task.CompletedTask; }, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(aggregate.ToString());
            return document.RootElement.Clone();
        }
    }
    private sealed class StreamFixtureFailure : Exception { }
    internal static string LargeStreamGraph()
    {
        var text = new System.Text.StringBuilder("{\"items\":[");
        for (var i = 0; i < 5000; i++)
        {
            if (i != 0) text.Append(',');
            text.Append("{\"id\":").Append(i).Append(",\"details\":\"").Append('a', 210)
                .Append("\",\"a\":0,\"b\":0,\"c\":0,\"d\":0,\"e\":0,\"f\":0,\"g\":0}");
        }
        text.Append("],\"extra\":[");
        for (var i = 0; i < 360; i++) { if (i != 0) text.Append(','); text.Append('0'); }
        return text.Append("]}").ToString();
    }
    private sealed class StreamFixtureTools : IToolExtension
    {
        public IReadOnlyList<ToolDescriptor> Tools => [new("fixture.stream", "Fixture stream output", ObjectSchema(), "diagnostics")];
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        {
            using var arguments = JsonDocument.Parse(LargeStreamGraph());
            return Task.FromResult(new ToolResult(true, new string('q', 1100000), false,
                new ToolGenerationRequest("fixture", "fixture.sink", arguments.RootElement.Clone()), true)
            {
                Evidence = new(ToolExecutionOutcome.Succeeded, "fixture"), RequiredSuccessfulTools = ["fixture.done"]
            });
        }
    }
    private static JsonElement ObjectSchema()
    {
        // A plugin-private anonymous type passed to the host's shared serializer would pin its load
        // context in that serializer's metadata cache. Cross the SDK boundary with neutral JSON.
        using var document = JsonDocument.Parse("{\"type\":\"object\"}");
        return document.RootElement.Clone();
    }
    private sealed class FixtureDefinition(string id) : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; set; } = new(id, "1.0.0", "Fixture definition",
            ObjectSchema(), ["diagnostics"]);
        public WorkflowStep Advance(WorkflowRun snapshot) => new(WorkflowContract.EmptyObject, new CompleteWorkflow(WorkflowContract.EmptyObject));
    }
    private sealed class FixtureResponseHook(string id) : IResponseOutputHook
    {
        public OutputHookDescriptor Descriptor { get; } = new(id, "1.0.0", OutputHookBoundary.ResponseBeforeCommit);
        public ValueTask<ResponseOutputHookResult> InvokeAsync(ResponseOutputHookContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(ResponseOutputHookResult.Continue());
    }
    private sealed class FixtureOutputObserver(string id) : ICommittedOutputObserver
    {
        public OutputHookDescriptor Descriptor { get; } = new(id, "1.0.0", OutputHookBoundary.OutputAfterCommit);
        public ValueTask<OutputObserverResult> ObserveAsync(CommittedOutputContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(OutputObserverResult.Empty);
    }
    private sealed record FixtureTools(IReadOnlyList<ToolDescriptor> Tools) : IToolExtension
    {
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult(true, "fixture"));
    }
    private sealed class FixtureCommands(string operation, Action mutate) : IServiceCommandExtension
    {
        public IReadOnlyList<string> Operations { get; } = [operation];
        public Task<object?> ExecuteAsync(string name, JsonElement arguments, CancellationToken cancellationToken)
        {
            mutate();
            return Task.FromResult<object?>(null);
        }
    }
}
