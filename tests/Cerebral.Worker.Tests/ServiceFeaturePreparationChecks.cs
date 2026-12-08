using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Activation;
using Cerebral.Engine.Contracts;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>Real loaded packages, native owned delegation, Engine, scheduler and private SQLite.
/// Providers and engine decisions are controlled managed fixtures; no model/provider/network/installed calls.</summary>
public static class ServiceFeaturePreparationChecks
{
    public static async Task<int> RunAsync(string absoluteScratchParent)
    {
        if (!Path.IsPathFullyQualified(absoluteScratchParent) || !Directory.Exists(absoluteScratchParent) ||
            (File.GetAttributes(absoluteScratchParent) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Use an existing absolute plain task-owned scratch parent.");
        var root = Path.Combine(Path.GetFullPath(absoluteScratchParent), "service-feature-preparation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException(message); checks++; }
        var state = new StateStore(Path.Combine(root, "state"));
        var config = new Configuration(state);
        var settings = config.Get();
        settings.DefaultModelId = "serial-model"; settings.DefaultModelWorkerId = "local";
        settings.MaxConcurrentJobs = 1; settings.QueueCapacity = 100; settings.McpServers = [];
        config.Save(settings);
        state.Put("model", "serial-model", new ModelRecord
        {
            Id = "serial-model", Path = Path.Combine(root, "never-loaded.gguf"),
            AutomaticContextSizing = false, ContextTokens = 8192, MaximumContextTokens = 8192,
            RecommendedContextTokens = 8192
        });
        AgentProfile Profile(string id, string role) => new()
        {
            Id = id, Name = id, Role = role, Revision = 1, WorkerId = "local",
            ModelId = "serial-model", ModelWorkerId = "local", FollowsDefaultModel = false,
            FollowsModelBudgets = false, ContextTokens = 8192, ResponseTokens = 512,
            AutomaticCompaction = false, MaxSteps = 128, MaxSeconds = 600, AllowedRoots = [root],
            AllowedTools = [], Capabilities = ["agents.delegate", "agents.collaborate", "feature.invoke"]
        };
        state.Put("agent", "serial-lead", Profile("serial-lead", "lead"));
        var packages = Path.Combine(root, "packages");
        var data = Path.Combine(root, "plugin-data");
        void Package(string id, Type entry, bool serialFacet, bool consumer)
        {
            var directory = Path.Combine(packages, id); Directory.CreateDirectory(directory);
            var assembly = Path.GetFileName(entry.Assembly.Location);
            File.Copy(entry.Assembly.Location, Path.Combine(directory, assembly));
            File.WriteAllText(Path.Combine(directory, ServicePluginRuntime.ManifestFileName),
                JsonSerializer.Serialize(new ServicePluginManifest
                {
                    SchemaVersion = 2, Id = id, Name = "Controlled serial feature", Version = "1.0.0",
                    Assembly = assembly, EntryType = entry.FullName!,
                    RequiredHostFacets = serialFacet
                        ? [PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet]
                        : [PluginFeatureContractV1.RequiredHostFacet],
                    Dependencies = consumer ? [new() { Id = SerialFeatureFixtureMetadata.ProviderId, ExactVersion = "1.0.0" }] : [],
                    FeatureRequirements = consumer ? [.. SerialFeatureFixtureMetadata.Requirements] : null
                }, CerebralJson.Options));
        }
        Package(SerialFeatureFixtureMetadata.ProviderId, typeof(SerialFeatureFixtureProvider), true, false);
        Package(SerialFeatureFixtureMetadata.ConsumerId, typeof(SerialFeatureFixtureConsumer), true, true);
        Package("serial.unmarked", typeof(SerialFeatureFixtureProvider), false, false);
        var unmarkedPath = Path.Combine(packages, "serial.unmarked");
        var unmarkedLoaded = false;
        AssemblyLoadEventHandler observe = (_, args) =>
        {
            if (!args.LoadedAssembly.IsDynamic && args.LoadedAssembly.Location.StartsWith(
                    unmarkedPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                unmarkedLoaded = true;
        };
        AppDomain.CurrentDomain.AssemblyLoad += observe;
        ServicePluginRuntime plugins;
        try { plugins = new(packages, data, new EventHub()); }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= observe; }
        using var pluginLifetime = plugins;
        var engineRoot = Path.Combine(root, "Engines");
        EngineHostTests.Pack(engineRoot, "A", true);
        await using var engine = new EngineController(engineRoot, Path.Combine(root, "EngineState"));
        await engine.InitializeAsync();
        var events = new EventHub(); var tools = new NoTools(); var models = new NoModels();
        WorkerWorkflows? host = null; CollaborationService? collaboration = null;
        var effects = new WorkerWorkflowEffects(state, config, models, tools, workflowHost: () => host!)
            { OwnedCoordinationService = () => collaboration ?? throw new InvalidOperationException("Owned service absent.") };
        host = new WorkerWorkflows(state, config, events,
            [new ConversationWorkflowModule(), effects, .. plugins.WorkflowModules],
            [ConversationWorkflowModule.PackageBinding,
                new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []), .. plugins.PackageBindings],
            tools, engine: engine, contextRuntime: plugins);
        await using var unusedModels = new ModelRuntime(state, config.Get, events);
        using var scheduler = new JobScheduler(state, config, new NoExecutor(), unusedModels, events,
            NullLogger<JobScheduler>.Instance, host);
        var tasks = new CollaborationStore(host.Journal);
        var communication = new ConversationCommunicationStore(host.Journal);
        collaboration = new(tasks, new WorkerCollaborationWorkflowGateway(host, scheduler, tasks),
            new StoreCollaborationCommunicationGate(communication), events, communication);
        try
        {
            Check(plugins.Status.Single(item => item.Id == SerialFeatureFixtureMetadata.ProviderId).Loaded &&
                plugins.Status.Single(item => item.Id == SerialFeatureFixtureMetadata.ConsumerId).Loaded,
                "Two actual independently loaded package instances contribute the provider command and consumer definition.");
            Check(!plugins.Status.Single(item => item.Id == "serial.unmarked").Loaded && !unmarkedLoaded &&
                !File.Exists(Path.Combine(packages, "constructed-serial.unmarked.marker")),
                "Missing serial facet refuses the evolved assembly before actual load or constructor.");
            Check(host.Registry.GetDefinition(SerialFeatureFixtureMetadata.DefinitionId, "1") is not IWorkflowPreparedRejectionSupport &&
                host.Registry.GetDefinition(SerialFeatureFixtureMetadata.PreparedDefinitionId, "1") is IWorkflowPreparedRejectionSupport,
                "The source wrapper preserves only the prepared-rejection interface supplied by the actual definition.");
            Check(engine.SupportsWork("cerebral.agents.plan", 1), "The actual Engine supplies ordinary owned delegation planning.");

            async Task<WorkflowRun> ExecuteSaved(WorkflowRun run, string commandId, JsonElement arguments,
                Action<WorkflowRun>? beforeExecution = null)
            {
                var handler = host.Registry.GetCommand(commandId, 1);
                run = host.Store.TryClaim(run.Id) ?? throw new InvalidOperationException("Expected an actual queued source.");
                run = host.Store.ApplyStep(run.Id, run.Revision,
                    new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(commandId, 1, arguments)), handler.Descriptor);
                run = host.Store.DispatchEffect(run.Id, run.Revision);
                beforeExecution?.Invoke(run);
                var started = Stopwatch.GetTimestamp();
                var result = await handler.ExecuteAsync(new(run.Effect!.Id, run.Submission, arguments) { RunId = run.Id }, default);
                Check(result.State == WorkflowEffectState.Succeeded, "The real owned host action succeeded.");
                WorkflowSchema.Validate(result.Data!.Value, handler.Descriptor.OutputSchema);
                return host.Store.CompleteEffect(run.Id, run.Effect.Id, result,
                    Math.Max(1, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
            }
            WorkflowRun Wait(WorkflowRun run, IReadOnlyList<string> children)
            {
                run = host.Store.TryClaim(run.Id) ?? throw new InvalidOperationException("Expected queued owned source settlement.");
                return host.Store.ApplyStep(run.Id, run.Revision,
                    new(WorkflowContract.EmptyObject, new WaitForWorkflowRuns(children)));
            }
            var ordinal = 0;
            async Task<WorkflowRun> OwnedSource(string mode, string requirement = "echo", bool fabricated = false)
            {
                var label = "serial-" + ++ordinal;
                var main = await host.SubmitAsync(new(label + "-main", label + "-main-chat", "serial-lead",
                    ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                    "Run the bounded controlled service feature.", null, WorkflowContract.EmptyObject), null, default);
                var coordinate = await ExecuteSaved(main, WorkerWorkflowEffects.OwnedCoordinateCommand,
                    CerebralJson.Element(new { requestId = label + "-coordinate", instruction = "Delegate one controlled feature and retain its actual barrier." }));
                var coordinateResult = host.Store.GetEffectResult(coordinate.Id, coordinate.Effect!.Id)
                    .Data!.Value.Deserialize<WorkerWorkflowEffects.ToolData>(CerebralJson.Options)!;
                using var body = JsonDocument.Parse(coordinateResult.Content);
                var coordinator = host.Store.Get(body.RootElement.GetProperty("targetRunId").GetString()!);
                main = Wait(coordinate, [coordinator.Id]);
                var worker = Profile(label + "-worker", "helper");
                worker.PluginSettings[CoordinationWorkflowBinding.SettingsKey] = CerebralJson.Element(new
                    { schemaVersion = 1, definitionId = SerialFeatureFixtureMetadata.DefinitionId, definitionVersion = "1",
                        input = new { mode, requirement, mainConversationId = main.Submission.ConversationId } });
                state.Put("agent", worker.Id, worker);
                var sibling = Profile(label + "-sibling", "helper");
                sibling.PluginSettings[CoordinationWorkflowBinding.SettingsKey] = CerebralJson.Element(new
                    { schemaVersion = 1, definitionId = SerialFeatureFixtureMetadata.HoldDefinitionId, definitionVersion = "1", input = new { } });
                state.Put("agent", sibling.Id, sibling);
                var assignments = CerebralJson.Element(new { assignments = new[]
                {
                    new { profileId = worker.Id, profileRevision = 1, instruction = "Run only the accepted generic service operation." },
                    new { profileId = sibling.Id, profileRevision = 1, instruction = "Hold the real sibling question without a model." }
                } });
                var delegated = await ExecuteSaved(coordinator, WorkerWorkflowEffects.DelegateCommand, assignments, prepared =>
                {
                    if (!fabricated) return;
                    var expectedChild = "child-" + prepared.Effect!.Id + "-0";
                    var proposal = PluginFeatureContractV1.CreateProposal(expectedChild + ".intent",
                        new(expectedChild, main.Submission.ConversationId), SerialFeatureFixtureMetadata.Requirement,
                        SerialFeatureFixtureMetadata.Arguments(mode));
                    worker.PluginSettings[CoordinationWorkflowBinding.SettingsKey] = CerebralJson.Element(new
                        { schemaVersion = 1, definitionId = SerialFeatureFixtureMetadata.DefinitionId, definitionVersion = "1",
                            input = new { mode, requirement, mainConversationId = main.Submission.ConversationId, fakeProposal = proposal } });
                    state.Put("agent", worker.Id, worker);
                });
                var ids = host.Store.GetEffectResult(delegated.Id, delegated.Effect!.Id).Data!.Value
                    .GetProperty("runIds").EnumerateArray().Select(value => value.GetString()!).ToArray();
                coordinator = Wait(delegated, ids);
                var child = ids.Select(host.Store.Get).Single(run => run.Submission.ProfileId == worker.Id);
                var member = host.OwnedContexts.Owner(child.Submission.ConversationId);
                Check(main.Status == WorkflowStatus.Waiting && coordinator.Status == WorkflowStatus.Waiting &&
                    child.Submission.ParentRunId == coordinator.Id &&
                    child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.coordination" } &&
                    member is { Role: "worker", Retired: false } &&
                    member.MainConversationId == main.Submission.ConversationId &&
                    child.Submission.DefinitionId == SerialFeatureFixtureMetadata.DefinitionId &&
                    coordinator.Submission.DefinitionId == ConversationWorkflowModule.DefinitionId,
                    "The real consumer is a plugin worker under actual native Main/Coordinator/delegate lineage, never a fabricated Coordinator.");
                return child;
            }
            int Calls() => File.Exists(Path.Combine(data, SerialFeatureFixtureMetadata.ProviderId, "calls.log"))
                ? File.ReadAllLines(Path.Combine(data, SerialFeatureFixtureMetadata.ProviderId, "calls.log")).Length : 0;
            PluginFeatureReceiptV1 Receipt(WorkflowRun run)
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(data,
                    SerialFeatureFixtureMetadata.ConsumerId, "receipt-" + run.Id + ".json")));
                return PluginFeatureContractV1.ReadReceipt(document.RootElement);
            }
            async Task<WorkflowRun> Run(WorkflowRun run) => host.Publish(await host.Runtime.RunAsync(run.Id));
            var first = await OwnedSource("succeeded");
            var transactionalScopeRefused = false;
            try
            {
                state.Locked(() =>
                {
                    using var forbidden = ((IWorkflowCommandPreparationHost)host.PluginFeatures).BeginDefinitionEvaluation(
                        first, host.Registry.GetDefinition(first.Submission.DefinitionId, first.Submission.DefinitionVersion));
                    return true;
                });
            }
            catch (InvalidOperationException) { transactionalScopeRefused = true; }
            Check(transactionalScopeRefused && Calls() == 0 &&
                !File.Exists(Path.Combine(data, SerialFeatureFixtureMetadata.ConsumerId, "advance-" + first.Id + ".marker")),
                "A definition scope refuses an ambient owner transaction before callbacks or live source/provider checks.");
            var heldEvaluations = new List<IDisposable>();
            var firstRevision = host.Store.Get(first.Id).Revision;
            try
            {
                var definition = host.Registry.GetDefinition(first.Submission.DefinitionId, first.Submission.DefinitionVersion);
                for (var index = 0; index < 128; index++)
                    heldEvaluations.Add(((IWorkflowCommandPreparationHost)host.PluginFeatures)
                        .BeginDefinitionEvaluation(first, definition));
                var capacityHeld = false;
                try
                {
                    using var excess = ((IWorkflowCommandPreparationHost)host.PluginFeatures)
                        .BeginDefinitionEvaluation(first, definition);
                }
                catch (WorkflowCommandPreparationUnavailableException) { capacityHeld = true; }
                Check(capacityHeld && host.Store.Get(first.Id).Revision == firstRevision && Calls() == 0 &&
                    !File.Exists(Path.Combine(data, SerialFeatureFixtureMetadata.ConsumerId, "advance-" + first.Id + ".marker")),
                    "Occupied definition capacity refuses explicitly without a retry conflict, source mutation or callback.");
            }
            finally
            {
                for (var index = heldEvaluations.Count - 1; index >= 0; index--) heldEvaluations[index].Dispose();
            }
            Check(config.Get().MaxConcurrentJobs == 1, "The actual scheduler is configured for one foreground execution.");
            await scheduler.StartAsync(default);
            try
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
                while (!host.Store.Get(first.Id).IsTerminal)
                {
                    if (DateTimeOffset.UtcNow > deadline) throw new InvalidOperationException("The serial feature did not settle at capacity one.");
                    await Task.Delay(20);
                }
            }
            finally { await scheduler.StopAsync(default); }
            first = host.Store.Get(first.Id);
            var receipt = Receipt(first);
            var firstEntry = first.HostCommands!.Single();
            Check(first.Status == WorkflowStatus.Completed && Calls() == 1 &&
                receipt.Status == "succeeded" && receipt.OriginalOutcome == "succeeded" &&
                receipt.Output?.Data.GetProperty("value").GetString() == "original" &&
                receipt.Admission?.RunId == first.Id && receipt.Admission.EffectId == firstEntry.EffectId,
                "The same registered executor returns the original standardized typed result to the actual definition at capacity one.");
            Check(firstEntry.SourceBaseRevision is > 0 && firstEntry.SourceDecisionSha256 is { Length: 64 } &&
                firstEntry.IntentSha256 == receipt.Admission.AdmissionSha256 &&
                host.Store.GetEffectResult(first.Id, firstEntry.EffectId).Data!.Value.GetProperty("value").GetString() == "original",
                "Source decision, admission and actual original target result remain separately retained.");
            Check(host.Journal.ReadPage(first.Submission.ConversationId).Events.Count(item => item.Type == CerebralEventTypes.ToolCall) == 1 &&
                first.Steps == 2 && first.ActiveMilliseconds is > 0 and < 120_000,
                "Preparation consumes one step and a continuation, with no facade ToolCall or duplicated execution charge.");
            using (var lookup = ((IWorkflowCommandPreparationHost)host.PluginFeatures).BeginDefinitionEvaluation(
                first, host.Registry.GetDefinition(first.Submission.DefinitionId, first.Submission.DefinitionVersion)))
            {
                var original = host.Runtime.FindPreparedWorkflowCommandByIntent(firstEntry.OriginScope,
                    firstEntry.IntentKey, firstEntry.ClientIntentSha256);
                Check(original?.Receipt.RequestId == receipt.Admission.RequestId && Calls() == 1,
                    "Authorized original intent lookup recovers the same RID without dispatch or provider work.");
            }

            foreach (var mode in new[] { "failed", "unusable" })
            {
                var run = await Run(await OwnedSource(mode));
                var original = Receipt(run);
                Check(mode == "failed"
                    ? original.Status == "failed" && original.OriginalOutcome == "failed" && original.Output is null
                    : original.Status == "result-unusable" && original.OriginalOutcome == "succeeded" && original.Output is null,
                    "Original failure or successful unusable data is never upgraded, replayed or exposed as typed success.");
                if (mode == "unusable")
                    Check(host.Store.GetEffectResult(run.Id, run.HostCommands!.Single().EffectId).Data!.Value
                        .GetProperty("value").GetString()!.Length == 33_000,
                        "Unusable typed output leaves the original successful native result unchanged.");
            }
            foreach (var key in new[] { "range", "schema" })
            {
                var before = Calls();
                var run = await Run(await OwnedSource("succeeded", key));
                Check(run.Status == WorkflowStatus.Waiting && run.HostCommands is null && run.Effect is null && Calls() == before,
                    "Incompatible declared provider range/schema holds before any new command or intent index.");
            }
            var revoked = await OwnedSource("succeeded");
            var profile = state.Get<AgentProfile>("agent", revoked.Submission.ProfileId)!;
            profile.Capabilities.Remove("feature.invoke"); state.Put("agent", profile.Id, profile);
            var beforeRevoked = Calls();
            revoked = await Run(revoked);
            Check(revoked.Status == WorkflowStatus.Waiting && revoked.HostCommands is null && Calls() == beforeRevoked,
                "Current capability revocation refuses the operation without widening the saved ceiling.");

            // A plain plugin-root workflow has no actual Main binding and cannot borrow one.
            var rootProfile = Profile("serial-root-negative", "helper"); state.Put("agent", rootProfile.Id, rootProfile);
            var unowned = await host.SubmitAsync(new("serial-unowned", "serial-unowned-chat", rootProfile.Id,
                SerialFeatureFixtureMetadata.DefinitionId, "1", "A source without Main ownership.", null,
                SerialFeatureFixtureMetadata.Input("succeeded")), null, default);
            var beforeUnowned = Calls(); unowned = await Run(unowned);
            Check(unowned.Status == WorkflowStatus.Waiting && unowned.HostCommands is null && Calls() == beforeUnowned,
                "A plugin root cannot manufacture Main, Coordinator, parent or feature authority.");


            // Controlled host decorators exercise real admission boundaries without a production test hook.
            var graph = new WorkflowPackageBindings([ConversationWorkflowModule.PackageBinding,
                new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []), .. plugins.PackageBindings]);
            WorkflowRuntime DecoratedRuntime(PreparationBoundary decorator) => new(host.Store, host.Registry,
                host.HasCapabilities, graph.Check, host.OutputPipeline, engine: engine,
                auditPolicy: submission => submission.AuditPolicy ?? new()) { CommandPreparationHost = decorator };
            var cancelling = await OwnedSource("succeeded");
            var beforeCancel = Calls();
            var cancellingBoundary = new PreparationBoundary((IWorkflowCommandPreparationHost)host.PluginFeatures)
            {
                BeforeDispatch = (run, pending) =>
                {
                    using var readScope = ((IWorkflowCommandPreparationHost)host.PluginFeatures).BeginDefinitionEvaluation(
                        run, host.Registry.GetDefinition(run.Submission.DefinitionId, run.Submission.DefinitionVersion));
                    _ = host.Runtime.RequestPreparedWorkflowCommandCancellation(run.Id, pending.RequestId);
                }
            };
            cancelling = host.Publish(await DecoratedRuntime(cancellingBoundary).RunAsync(cancelling.Id));
            Check(Receipt(cancelling) is { Status: "rejected", OriginalOutcome: "rejected-before-dispatch", Output: null } &&
                cancelling.HostCommands!.Single().CancellationRequested && !cancelling.CancelRequested && Calls() == beforeCancel,
                "Exact Prepared scoped cancellation proves no provider dispatch and does not cancel the worker or its family.");

            var replaced = await OwnedSource("succeeded");
            var providerManifest = Path.Combine(packages, SerialFeatureFixtureMetadata.ProviderId, ServicePluginRuntime.ManifestFileName);
            var originalManifest = File.ReadAllBytes(providerManifest);
            var beforeReplacement = Calls();
            var replacingBoundary = new PreparationBoundary((IWorkflowCommandPreparationHost)host.PluginFeatures)
            {
                AfterPrepare = () => File.AppendAllText(providerManifest, " ")
            };
            try
            {
                replaced = host.Publish(await DecoratedRuntime(replacingBoundary).RunAsync(replaced.Id));
                var retained = Receipt(replaced);
                Check(retained.Status == "rejected" && retained.OriginalOutcome == "rejected-before-dispatch" &&
                    retained.Admission?.ProviderVersion == "1.0.0" && Calls() == beforeReplacement,
                    "Changed immutable provider content refuses the exact accepted intent before entry without retargeting.");
                using var readScope = ((IWorkflowCommandPreparationHost)host.PluginFeatures).BeginDefinitionEvaluation(
                    replaced, host.Registry.GetDefinition(replaced.Submission.DefinitionId, replaced.Submission.DefinitionVersion));
                var entry = replaced.HostCommands!.Single();
                Check(host.Runtime.InspectPreparedWorkflowCommand(replaced.Id, entry.RequestId)?.Receipt.IntentSha256 ==
                    retained.Admission!.AdmissionSha256, "Stored original inspection does not require a current replacement provider.");
            }
            finally { File.WriteAllBytes(providerManifest, originalManifest); }


            var retiredSource = await OwnedSource("succeeded");
            var consumerManifest = Path.Combine(packages, SerialFeatureFixtureMetadata.ConsumerId, ServicePluginRuntime.ManifestFileName);
            var consumerBytes = File.ReadAllBytes(consumerManifest);
            var beforeRetiredSource = Calls();
            try
            {
                File.AppendAllText(consumerManifest, " ");
                retiredSource = await Run(retiredSource);
                Check(retiredSource.Status == WorkflowStatus.Waiting && retiredSource.HostCommands is null &&
                    Calls() == beforeRetiredSource && !File.Exists(Path.Combine(data, SerialFeatureFixtureMetadata.ConsumerId,
                        "advance-" + retiredSource.Id + ".marker")),
                    "Known opted-in source unavailability holds before calling the definition or accepting another effect.");
            }
            finally { File.WriteAllBytes(consumerManifest, consumerBytes); }

            var uncertain = await Run(await OwnedSource("unknown"));
            var unknownEntry = uncertain.HostCommands!.Single();
            var beforeUnknown = Calls();
            Check(uncertain.Status == WorkflowStatus.Waiting && uncertain.Effect?.State == WorkflowEffectState.Unknown &&
                uncertain.PendingPreparedCommand?.EffectId == unknownEntry.EffectId &&
                !File.Exists(Path.Combine(data, SerialFeatureFixtureMetadata.ConsumerId, "receipt-" + uncertain.Id + ".json")),
                "Unknown keeps the exact serial marker and never calls the definition result continuation.");
            await Run(uncertain);
            using (var lookup = ((IWorkflowCommandPreparationHost)host.PluginFeatures).BeginDefinitionEvaluation(
                uncertain, host.Registry.GetDefinition(uncertain.Submission.DefinitionId, uncertain.Submission.DefinitionVersion)))
            {
                var cancellation = host.Runtime.RequestPreparedWorkflowCommandCancellation(uncertain.Id, unknownEntry.RequestId);
                Check(cancellation is { Outcome: WorkflowEffectState.Unknown, CancellationRequested: true } &&
                    !host.Store.Get(uncertain.Id).CancelRequested && Calls() == beforeUnknown,
                    "Scoped cancellation of Unknown records intent without replay, tree cancellation or a stopped-provider claim.");
            }

            var forged = await OwnedSource("succeeded", fabricated: true);
            PackFabricatingEngine(engineRoot);
            var paused = engine.Pause(engine.Status().Epoch);
            var activated = await engine.ActivateAsync("B", paused.Epoch);
            engine.Resume(activated.Epoch);
            var beforeForgery = Calls();
            forged = await Run(forged);
            Check(forged.Status == WorkflowStatus.Waiting && forged.HostCommands is null &&
                Calls() == beforeForgery && !File.Exists(Path.Combine(data, SerialFeatureFixtureMetadata.ConsumerId,
                    "advance-" + forged.Id + ".marker")),
                "A canonical Engine-selected feature action without the actual loaded definition emission has no producer witness.");

            Check(File.ReadAllLines(Path.Combine(data, SerialFeatureFixtureMetadata.ProviderId, "nested-busy.log")).Length == Calls(),
                "The existing imperative service facet remains Busy for every genuine Running callback; serial support advertises no nested execution.");
            Check(models.Calls == 0 && tools.Executions == 0,
                "Only deterministic managed feature commands ran; no model, ToolCatalog tool, network or Cortex provider was invoked.");
            Console.WriteLine("Service feature preparation private fixture retained: " + root);
            return checks;
        }
        catch
        {
            Console.Error.WriteLine("Service feature preparation failed; retained owned scratch: " + root);
            throw;
        }
        finally
        {
            await host.DisposeAsync();
            SqliteConnection.ClearAllPools();
            // Root owns retained evidence, including exact Unknown work. Do not delete/reset it.
        }
    }

    private static void PackFabricatingEngine(string engineRoot)
    {
        var slot = Path.Combine(engineRoot, "B"); Directory.CreateDirectory(slot);
        var source = typeof(SerialFeatureFabricatingEngine).Assembly.Location;
        var name = Path.GetFileName(source); File.Copy(source, Path.Combine(slot, name));
        var configuration = Encoding.UTF8.GetBytes("[settings]\nmode=controlled-fabrication\n");
        File.WriteAllBytes(Path.Combine(slot, "engine-settings.ini"), configuration);
        string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
        File.WriteAllText(Path.Combine(slot, "engine.ini"),
            $"[engine]\nid=fixture.serial-fabricator\nversion=1.0.0\nprotocol=pegasus.cerebral.engine/1\nassembly={name}\nassembly-sha256={Sha(File.ReadAllBytes(source))}\nentry-type={typeof(SerialFeatureFabricatingEngine).FullName}\nconfiguration-sha256={Sha(configuration)}\n",
            new UTF8Encoding(false));
    }


    private sealed class PreparationBoundary(IWorkflowCommandPreparationHost inner) : IWorkflowCommandPreparationHost
    {
        public Action? AfterPrepare;
        public Action<WorkflowRun, WorkflowPendingPreparedCommand>? BeforeDispatch;
        public IDisposable BeginDefinitionEvaluation(WorkflowRun run, IWorkflowDefinition definition) =>
            inner.BeginDefinitionEvaluation(run, definition);
        public WorkflowCommandPreparationIdentity ValidateOriginal(WorkflowRun run, WorkflowDefinitionDescriptor definition, WorkflowStep step) =>
            inner.ValidateOriginal(run, definition, step);
        public async ValueTask<WorkflowCommandPreparationAdmission> PrepareAsync(WorkflowRun run,
            WorkflowDefinitionDescriptor definition, WorkflowStep step, WorkflowCommandPreparationIdentity original, CancellationToken token)
        {
            var result = await inner.PrepareAsync(run, definition, step, original, token);
            var callback = AfterPrepare; AfterPrepare = null; callback?.Invoke();
            return result;
        }
        public bool MatchesAdmissionStamp(WorkflowRun run, WorkflowHostCommandRequest request, string source, string stamp) =>
            inner.MatchesAdmissionStamp(run, request, source, stamp);
        public void RequireLookupScope(string origin) => inner.RequireLookupScope(origin);
        public void RequireReadScope(WorkflowRun run, string origin) => inner.RequireReadScope(run, origin);
        public ValueTask RequireCurrentDispatchAsync(WorkflowRun run, WorkflowPendingPreparedCommand pending,
            WorkflowCommandDescriptor descriptor, CancellationToken token)
        {
            var callback = BeforeDispatch; BeforeDispatch = null; callback?.Invoke(run, pending);
            return inner.RequireCurrentDispatchAsync(run, pending, descriptor, token);
        }
        public ValueTask RequireOriginalReconciliationAsync(WorkflowRun run, WorkflowPendingPreparedCommand pending,
            WorkflowCommandDescriptor descriptor, CancellationToken token) =>
            inner.RequireOriginalReconciliationAsync(run, pending, descriptor, token);
    }

    private sealed class NoTools : IToolDispatcher
    {
        public int Executions;
        public bool FullAccessActive => false;
        public Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ToolDescriptor>>([]);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        { Executions++; throw new InvalidOperationException("No ToolCatalog execution is admitted by this fixture."); }
    }
    private sealed class NoModels : IModelRuntimeAdapter
    {
        public int Calls;
        public ModelAdapterDescriptor Descriptor { get; } = new("serial.no-model", "1.0.0", ["text"]);
        public Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token)
        { Calls++; throw new InvalidOperationException("This fixture must not prepare a model."); }
    }
    private sealed class NoExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("No legacy executor is admitted.");
    }
}

public static class SerialFeatureFixtureMetadata
{
    public const string ProviderId = "serial.provider", ConsumerId = "serial.consumer";
    public const string CommandId = ProviderId + ":echo", DefinitionId = ConsumerId + ":flow";
    public const string PreparedDefinitionId = ConsumerId + ":prepared", HoldDefinitionId = ConsumerId + ":hold";
    private static JsonElement Parse(string text) { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
    public static JsonElement InputSchema => Parse("""{"type":"object","properties":{"mode":{"type":"string","enum":["succeeded","failed","unknown","unusable"]}},"required":["mode"],"additionalProperties":false}""");
    public static JsonElement OutputSchema => Parse("""{"type":"object","properties":{"value":{"type":"string","minLength":1,"maxLength":40000}},"required":["value"],"additionalProperties":false}""");
    public static PluginFeatureOperationV1 Operation => new("echo", "controlled.serial.echo", 1,
        PluginFeatureContractV1.ComputeSchemaSha256(InputSchema), PluginFeatureContractV1.ComputeSchemaSha256(OutputSchema));
    public static PluginFeatureRequirementV1 Requirement => new("echo", "service", ProviderId, "1.0.0", null, null, false, Operation);
    public static IReadOnlyList<PluginFeatureRequirementV1> Requirements =>
    [
        Requirement,
        Requirement with { Key = "range", ExactVersion = null, MinimumVersion = "2.0.0", MaximumVersionExclusive = "3.0.0", Optional = true },
        Requirement with { Key = "schema", Operation = Operation with { OutputSchemaSha256 = new string('0', 64) }, Optional = true }
    ];
    public static JsonElement Arguments(string mode) => JsonSerializer.SerializeToElement(new JsonObject { ["mode"] = mode });
    public static JsonElement Input(string mode) => JsonSerializer.SerializeToElement(new JsonObject { ["mode"] = mode, ["requirement"] = "echo", ["mainConversationId"] = "serial-unowned-chat" });
    public static JsonElement ConsumerSchema => Parse("""{"type":"object","properties":{"mode":{"type":"string","enum":["succeeded","failed","unknown","unusable"]},"requirement":{"type":"string","enum":["echo","range","schema"]},"mainConversationId":{"type":"string","minLength":1,"maxLength":128},"fakeProposal":{"type":"object"}},"required":["mode","requirement","mainConversationId"],"additionalProperties":false}""");
    public static void MarkConstructor(Type entry)
    {
        var package = Path.GetDirectoryName(entry.Assembly.Location)!;
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(package)!, "constructed-" + Path.GetFileName(package) + ".marker"), "entered");
    }
}

public sealed class SerialFeatureFixtureProvider : IServicePlugin, IWorkflowModule, IServicePluginFeatureModuleV1
{
    private IServicePluginHost? host;
    public SerialFeatureFixtureProvider() => SerialFeatureFixtureMetadata.MarkConstructor(typeof(SerialFeatureFixtureProvider));
    public string Id => SerialFeatureFixtureMetadata.ProviderId;
    public IReadOnlyList<IWorkflowDefinition> Workflows => [];
    public IReadOnlyList<IWorkflowCommandHandler> Commands => [new Handler(this)];
    public IReadOnlyList<PluginFeatureDeclarationV1> Features =>
        [new(SerialFeatureFixtureMetadata.Operation, "workflow-command", SerialFeatureFixtureMetadata.CommandId, 1)];
    public IReadOnlyList<IToolExtension> ToolExtensions => [];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => [];
    public void Initialize(IServicePluginHost value) => host = value;
    public void Dispose() { }
    private sealed class Handler(SerialFeatureFixtureProvider owner) : IWorkflowCommandHandler
    {
        public WorkflowCommandDescriptor Descriptor { get; } = new(SerialFeatureFixtureMetadata.CommandId, 1,
            "Controlled typed generic provider.", SerialFeatureFixtureMetadata.InputSchema,
            SerialFeatureFixtureMetadata.OutputSchema, ["feature.invoke"], TimeoutSeconds: 2);
        public async Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var mode = context.Arguments.GetProperty("mode").GetString();
            var main = context.Submission.Input.GetProperty("mainConversationId").GetString()!;
            var nested = PluginFeatureContractV1.CreateProposal("nested-" + context.EffectId,
                new(context.RunId!, main), SerialFeatureFixtureMetadata.Requirement,
                SerialFeatureFixtureMetadata.Arguments("succeeded"));
            var refusal = await ((IServicePluginFeatureHostV1)owner.host!).ProposeAsync(nested, token);
            if (refusal.Status != "busy" || refusal.Code != "running-callback-safe-point-unavailable" || refusal.Admission is not null)
                throw new InvalidOperationException("An imperative Running callback unexpectedly acquired nested execution.");
            File.AppendAllLines(Path.Combine(owner.host.DataDirectory, "nested-busy.log"), [context.EffectId]);
            File.AppendAllLines(Path.Combine(owner.host!.DataDirectory, "calls.log"), [context.EffectId + " " + mode]);
            var data = JsonSerializer.SerializeToElement(new JsonObject { ["value"] = mode == "unusable" ? new string('x', 33_000) : "original" });
            return new WorkflowCommandResult(mode == "failed" ? WorkflowEffectState.Failed :
                mode == "unknown" ? WorkflowEffectState.Unknown : WorkflowEffectState.Succeeded,
                data, mode == "failed" ? "Controlled original failure." : null, context.EffectId);
        }
    }
}

public sealed class SerialFeatureFixtureConsumer : IServicePlugin, IWorkflowModule
{
    private IServicePluginHost? host;
    public SerialFeatureFixtureConsumer() => SerialFeatureFixtureMetadata.MarkConstructor(typeof(SerialFeatureFixtureConsumer));
    public string Id => SerialFeatureFixtureMetadata.ConsumerId;
    public IReadOnlyList<IWorkflowDefinition> Workflows =>
        [new Definition(host!, SerialFeatureFixtureMetadata.DefinitionId),
         new PreparedDefinition(host!), new HoldDefinition()];
    public IReadOnlyList<IWorkflowCommandHandler> Commands => [];
    public IReadOnlyList<IToolExtension> ToolExtensions => [];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => [];
    public void Initialize(IServicePluginHost value) => host = value;
    public void Dispose() { }
    private class Definition(IServicePluginHost owner, string id) : IPluginFeatureWorkflowDefinitionV1
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new(id, "1", "Controlled serial consumer.",
            SerialFeatureFixtureMetadata.ConsumerSchema, []);
        public WorkflowStep Advance(WorkflowRun snapshot)
        {
            File.WriteAllText(Path.Combine(owner.DataDirectory, "advance-" + snapshot.Id + ".marker"), "actual loaded Advance");
            var requirement = SerialFeatureFixtureMetadata.Requirements.Single(item =>
                item.Key == snapshot.Submission.Input.GetProperty("requirement").GetString());
            // A lookup coordinate in the owner-selected helper input is not authority.
            // The Worker independently joins it to the saved actual Main/worker lineage.
            var main = snapshot.Submission.Input.GetProperty("mainConversationId").GetString()!;
            var proposal = PluginFeatureContractV1.CreateProposal(snapshot.Id + ".intent",
                new(snapshot.Id, main), requirement,
                SerialFeatureFixtureMetadata.Arguments(snapshot.Submission.Input.GetProperty("mode").GetString()!));
            using var state = JsonDocument.Parse("""{"phase":"awaiting-original"}""");
            return new(state.RootElement.Clone(), PluginFeatureWorkflowV1.Request(proposal));
        }
        public WorkflowStep AdvanceFeatureResult(WorkflowRun originalSnapshot, PluginFeatureReceiptV1 originalReceipt)
        {
            PluginFeatureContractV1.Validate(originalReceipt);
            File.WriteAllText(Path.Combine(owner.DataDirectory, "receipt-" + originalSnapshot.Id + ".json"),
                PluginFeatureContractV1.Serialize(originalReceipt).GetRawText());
            return new(originalSnapshot.State.Clone(), new CompleteWorkflow(PluginFeatureContractV1.Serialize(originalReceipt),
                originalReceipt.OriginalOutcome == "succeeded"));
        }
    }
    private sealed class PreparedDefinition(IServicePluginHost owner) :
        Definition(owner, SerialFeatureFixtureMetadata.PreparedDefinitionId), IWorkflowPreparedRejectionSupport
    {
        public bool CanRejectPrepared(WorkflowRun snapshot) => snapshot.Effect?.State == WorkflowEffectState.Prepared;
    }
    private sealed class HoldDefinition : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new(SerialFeatureFixtureMetadata.HoldDefinitionId,
            "1", "Controlled genuine sibling wait.", WorkflowContract.EmptyObject, []);
        public WorkflowStep Advance(WorkflowRun snapshot) =>
            new(WorkflowContract.EmptyObject, new AskWorkflowQuestions([new("hold", "Retain the genuine controlled barrier.", true)]));
    }
}

/// <summary>A real Engine strategy returns a canonical selected action without calling the definition.
/// It uses only the Engine SPI and BCL, so its isolated load context needs no Worker/Core binding.</summary>
public sealed class SerialFeatureFabricatingEngine : IEnginePlugin
{
    public EngineDescriptor Descriptor => new("fixture.serial-fabricator", "1.0.0", 1, EngineProtocol.StatelessFormat,
        [new("cerebral.workflow.transition", 1, "cerebral.workflow.step", 1)]);
    public Task InitializeAsync(IEngineFeatureHost host, EngineConfiguration configuration, CancellationToken token) => Task.CompletedTask;
    public Task CheckHealthAsync(CancellationToken token) => Task.CompletedTask;
    public Task<EngineDecision> EvaluateAsync(EngineRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var proposal = JsonNode.Parse(request.Payload.GetProperty("submission").GetProperty("input").GetProperty("fakeProposal").GetRawText());
        var step = new JsonObject
        {
            ["state"] = new JsonObject { ["phase"] = "awaiting-original" },
            ["next"] = new JsonObject { ["kind"] = "prepared-command", ["preparationKind"] = "cerebral.plugin-feature",
                ["preparationVersion"] = 1, ["request"] = proposal }
        };
        return Task.FromResult(new EngineDecision(request.OperationId, request.WorkId, request.ExpectedRevision,
            request.ActivationEpoch, request.ConfigurationFingerprint, "cerebral.workflow.step", 1,
            JsonSerializer.SerializeToElement(step)));
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
