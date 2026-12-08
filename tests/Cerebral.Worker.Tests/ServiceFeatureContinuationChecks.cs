using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Activation;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.FeatureContinuationFixture;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>Actual loaded Goal/Planning packages, owned source lineage, registered executor
/// and private SQLite. The Cortex backend is controlled; this is not native/model evidence.
/// New phase SDK TypeRefs stay in the separate payload project.</summary>
public static class ServiceFeatureContinuationChecks
{
    private const string Space = "project.fixture-continuation", Project = "fixture-continuation";
    public static async Task<int> RunAsync(string absoluteScratchParent)
    {
        if (!Path.IsPathFullyQualified(absoluteScratchParent) || !Directory.Exists(absoluteScratchParent) ||
            (File.GetAttributes(absoluteScratchParent) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Use an existing absolute plain task-owned scratch parent.");
        var root = Path.Combine(Path.GetFullPath(absoluteScratchParent), "service-feature-continuation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException(message); checks++; }
        var state = new StateStore(Path.Combine(root, "state"));
        var config = new Configuration(state); var events = new EventHub();
        var settings = config.Get();
        settings.DefaultModelId = "continuation-model"; settings.DefaultModelWorkerId = "local";
        settings.MaxConcurrentJobs = 1; settings.QueueCapacity = 100;
        settings.CortexNamespaces = [Space]; settings.CortexWriteNamespaces = [Space];
        settings.McpServers = [new() { Id = "cortex", Enabled = true, ViaUserConnector = false,
            CortexNative = new(Path.Combine(root, "never-started.exe"), Path.Combine(root, "never-read.credential"), 0) }];
        config.Save(settings);
        state.Put("navigation", "sidebar", new NavigationState
            { Nodes = [new() { Id = Project, Kind = "project", Title = "Controlled continuation", Path = root }] });
        new ProjectKnowledge(state, config, events).Save(new()
            { ProjectId = Project, CortexServerId = "cortex", ReadNamespaces = [Space], WriteNamespace = Space,
                AutomaticRetrieval = false, AutomaticContinuity = false, RequireKnowledgeApproval = false });
        state.Put("model", "continuation-model", new ModelRecord
        {
            Id = "continuation-model", Path = Path.Combine(root, "never-loaded.gguf"),
            AutomaticContextSizing = false, ContextTokens = 32768, MaximumContextTokens = 32768,
            RecommendedContextTokens = 32768
        });
        AgentProfile Profile(string id, string role) => new()
        {
            Id = id, Name = id, Role = role, Revision = 1, WorkerId = "local",
            ModelId = "continuation-model", ModelWorkerId = "local", FollowsDefaultModel = false,
            FollowsModelBudgets = false, ContextTokens = 32768, ResponseTokens = 1024,
            AutomaticCompaction = false, MaxSteps = 128, MaxSeconds = 600, AllowedRoots = [root],
            AllowedTools = ["mcp.cortex.cortex_task", "mcp.cortex.cortex_read"],
            Capabilities = ["agents.delegate", "agents.collaborate", "feature.invoke", "mcp.cortex", "cortex.write"]
        };
        state.Put("agent", "continuation-lead", Profile("continuation-lead", "lead"));
        _ = config.Get();
        var catalog = WorkerHostFeatureCatalog.CreateImplemented();
        var packages = Path.Combine(root, "packages"); var data = Path.Combine(root, "plugin-data");
        static void WritePackage(string directory, ServicePluginManifest manifest)
        {
            Directory.CreateDirectory(directory);
            File.Copy(ContinuationFixtureMetadata.AssemblyPath, Path.Combine(directory, manifest.Assembly));
            File.WriteAllText(Path.Combine(directory, ServicePluginRuntime.ManifestFileName),
                JsonSerializer.Serialize(manifest, CerebralJson.Options));
        }
        WritePackage(Path.Combine(packages, ContinuationFixtureMetadata.PlanningId), ContinuationFixtureMetadata.Manifest(false));
        WritePackage(Path.Combine(packages, ContinuationFixtureMetadata.GoalId), ContinuationFixtureMetadata.Manifest(true));
        // Required-host compatibility and raw SDK gates run before plugin code.
        foreach (var negative in new[] { "missing-catalog", "missing-facet", "schema-mismatch" })
        {
            var negativeRoot = Path.Combine(root, negative);
            var manifest = ContinuationFixtureMetadata.Manifest(false, negative != "missing-facet", negative == "schema-mismatch");
            var package = Path.Combine(negativeRoot, "packages", manifest.Id);
            WritePackage(package, manifest);
            var loaded = false;
            AssemblyLoadEventHandler observe = (_, args) =>
            {
                if (!args.LoadedAssembly.IsDynamic && args.LoadedAssembly.Location.StartsWith(
                    package + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) loaded = true;
            };
            AppDomain.CurrentDomain.AssemblyLoad += observe;
            try
            {
                using var rejected = negative == "missing-catalog"
                    ? new ServicePluginRuntime(Path.Combine(negativeRoot, "packages"), Path.Combine(negativeRoot, "data"), events)
                    : new ServicePluginRuntime(Path.Combine(negativeRoot, "packages"), Path.Combine(negativeRoot, "data"),
                        events, null, null, catalog);
                Check(!rejected.Status.Single().Loaded && !loaded &&
                    !File.Exists(Path.Combine(negativeRoot, "data", manifest.Id, "initialized.marker")),
                    "Required host/schema/facet incompatibility refuses before copied payload load or Initialize.");
            }
            finally { AppDomain.CurrentDomain.AssemblyLoad -= observe; }
        }
        using var plugins = new ServicePluginRuntime(packages, data, events, null, null, catalog);
        var engineRoot = Path.Combine(root, "Engines"); EngineHostTests.Pack(engineRoot, "A", true);
        await using var engine = new EngineController(engineRoot, Path.Combine(root, "EngineState"));
        await engine.InitializeAsync();
        var backendOrder = new List<string>();
        Func<CancellationToken, Task>? blockNextBackend = null;
        WorkerWorkflows? host = null; CollaborationService? collaboration = null;
        var transport = new TaskWorkflowInterfaceChecks.ControlledMcp(async (name, args, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (name != "cortex_task" || args.GetProperty("action").GetString() != "list")
                throw new InvalidOperationException("Only a controlled empty task list is admitted.");
            var blocked = Interlocked.Exchange(ref blockNextBackend, null);
            if (blocked is not null) await blocked(token);
            return CerebralJson.Element(new
            {
                isError = false, content = new[] { new { type = "text", text = "Controlled empty task list." } },
                structuredContent = new { effectiveNamespaces = new[] { Space }, items = Array.Empty<object>(), nextCursor = (string?)null }
            });
        }, Descriptors());
        transport.RetainedArgumentsPreflight = captured =>
        {
            var current = Snapshot(host!.Store.Get(captured.Context.JobId));
            var source = current.GetProperty("pendingContinuationTarget").GetProperty("source").GetProperty("runId").GetString()!;
            backendOrder.Add(source);
        };
        var models = new NoModels();
        var effects = new WorkerWorkflowEffects(state, config, models, transport, workflowHost: () => host!)
            { OwnedCoordinationService = () => collaboration ?? throw new InvalidOperationException("Owned service absent.") };
        host = new WorkerWorkflows(state, config, events,
            [new ConversationWorkflowModule(), effects, .. plugins.WorkflowModules],
            [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []),
                .. plugins.PackageBindings], transport, engine: engine, contextRuntime: plugins);
        await using var unusedModels = new ModelRuntime(state, config.Get, events);
        using var scheduler = new JobScheduler(state, config, new NoExecutor(), unusedModels, events,
            NullLogger<JobScheduler>.Instance, host);
        var tasks = new CollaborationStore(host.Journal);
        var communication = new ConversationCommunicationStore(host.Journal);
        collaboration = new(tasks, new WorkerCollaborationWorkflowGateway(host, scheduler, tasks),
            new StoreCollaborationCommunicationGate(communication), events, communication);
        try
        {
            Check(plugins.Status.All(item => item.Loaded) && plugins.Status.Count == 2 &&
                engine.SupportsWork("cerebral.agents.plan", 1), "Actual separate packages and owned delegation Engine are available.");
            Check(!ServicePluginRuntime.ReferencesContinuationSdkSurface(typeof(ServiceFeatureContinuationChecks).Assembly.Location) &&
                ServicePluginRuntime.ReferencesContinuationSdkSurface(ContinuationFixtureMetadata.AssemblyPath),
                "New phase TypeRefs belong only to the dedicated test payload, with no Worker.Tests metadata churn.");
            Check(config.Get().MaxConcurrentJobs == 1, "The genuine scheduler composition has capacity one.");
            async Task<WorkflowRun> ExecuteOwned(WorkflowRun run, string command, JsonElement args)
            {
                var handler = host.Registry.GetCommand(command, 1);
                run = host.Store.TryClaim(run.Id) ?? throw new InvalidOperationException("The real owned source was not queued.");
                run = host.Store.ApplyStep(run.Id, run.Revision,
                    new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(command, 1, args)), handler.Descriptor);
                run = host.Store.DispatchEffect(run.Id, run.Revision);
                var started = Stopwatch.GetTimestamp();
                var result = await handler.ExecuteAsync(new(run.Effect!.Id, run.Submission, args) { RunId = run.Id }, default);
                Check(result.State == WorkflowEffectState.Succeeded, "The actual owned delegation command succeeded.");
                WorkflowSchema.Validate(result.Data!.Value, handler.Descriptor.OutputSchema);
                return host.Store.CompleteEffect(run.Id, run.Effect.Id, result,
                    Math.Max(1, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
            }
            WorkflowRun Wait(WorkflowRun run, IReadOnlyList<string> children)
            {
                run = host.Store.TryClaim(run.Id) ?? throw new InvalidOperationException("The real owned result was not queued.");
                return host.Store.ApplyStep(run.Id, run.Revision, new(WorkflowContract.EmptyObject, new WaitForWorkflowRuns(children)));
            }
            var ordinal = 0;
            async Task<(WorkflowRun Main, WorkflowRun Parent, WorkflowRun[] Workers, WorkflowRun Question, WorkflowRun? Control)> Owned(
                string mode = "succeeded", int repeat = 1, int workerCount = 1, bool featureRoot = false,
                int? cancellationTarget = null)
            {
                var label = "continuation-" + ++ordinal;
                var main = await host.SubmitAsync(new(label + "-main", label + "-chat", "continuation-lead",
                    ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                    "Run the controlled feature chain.", null, CerebralJson.Element(new { projectId = Project })), null, default);
                var coordinated = await ExecuteOwned(main, WorkerWorkflowEffects.OwnedCoordinateCommand,
                    CerebralJson.Element(new { requestId = label + "-coordinate", instruction = "Delegate the controlled loaded services." }));
                var body = host.Store.GetEffectResult(coordinated.Id, coordinated.Effect!.Id).Data!.Value
                    .Deserialize<WorkerWorkflowEffects.ToolData>(CerebralJson.Options)!;
                using var result = JsonDocument.Parse(body.Content);
                var parent = host.Store.Get(result.RootElement.GetProperty("targetRunId").GetString()!);
                main = Wait(coordinated, [parent.Id]);
                var workerIds = new List<string>();
                for (var index = 0; index < workerCount + 1 + (cancellationTarget is null ? 0 : 1); index++)
                {
                    var profile = Profile(label + "-worker-" + index, "helper");
                    profile.PluginSettings[CoordinationWorkflowBinding.SettingsKey] = CerebralJson.Element(new
                    {
                        schemaVersion = 1,
                        definitionId = index == workerCount ? ContinuationFixtureMetadata.QuestionDefinition :
                            index > workerCount ? ContinuationFixtureMetadata.CancellationDefinition :
                            featureRoot ? ContinuationFixtureMetadata.FeatureDefinition : ContinuationFixtureMetadata.OrdinaryDefinition,
                        definitionVersion = "1", input = index == workerCount ? WorkflowContract.EmptyObject :
                            index > workerCount ? CerebralJson.Element(new
                                { sourceProfileId = label + "-worker-" + cancellationTarget!.Value }) :
                            ContinuationFixtureMetadata.Input(mode, repeat, main.Submission.ConversationId)
                    });
                    state.Put("agent", profile.Id, profile); workerIds.Add(profile.Id);
                }
                var assigned = await ExecuteOwned(parent, WorkerWorkflowEffects.DelegateCommand,
                    CerebralJson.Element(new { assignments = workerIds.Select(id => new
                        { profileId = id, profileRevision = 1, instruction = "Run only the accepted loaded workflow." }).ToArray() }));
                var ids = host.Store.GetEffectResult(assigned.Id, assigned.Effect!.Id).Data!.Value
                    .GetProperty("runIds").EnumerateArray().Select(value => value.GetString()!).ToArray();
                parent = Wait(assigned, ids);
                var children = ids.Select(host.Store.Get).ToArray();
                var workers = children.Where(child => workerIds.Take(workerCount)
                    .Contains(child.Submission.ProfileId)).ToArray();
                var question = children.Single(child => child.Submission.ProfileId == workerIds[workerCount]);
                var control = cancellationTarget is null ? null :
                    children.Single(child => child.Submission.ProfileId == workerIds[workerCount + 1]);
                Check(main.Status == WorkflowStatus.Waiting && parent.Status == WorkflowStatus.Waiting &&
                    workers.All(child => child.Submission.ParentRunId == parent.Id &&
                        child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.coordination" } &&
                        host.OwnedContexts.Owner(child.Submission.ConversationId) is { Role: "worker", Retired: false }),
                    "Source Goal has genuine Main/Coordinator/worker lineage; no plugin root is promoted to Coordinator.");
                return (main, parent, workers, question, control);
            }
            async Task<WorkflowRun> Run(WorkflowRun run) => host.Publish(await host.Runtime.RunAsync(run.Id));
            async Task<WorkflowRun> YieldToParent(WorkflowRun run)
            {
                for (var attempt = 0; attempt < 12; attempt++)
                {
                    run = await Run(run);
                    var frames = Frames(run);
                    if (frames.Any(frame => frame.GetProperty("route").GetString() == "parentHost")) return run;
                    if (run.IsTerminal || run.Effect?.State == WorkflowEffectState.Unknown)
                        throw new InvalidOperationException("The actual chain did not reach its parent role boundary.");
                }
                throw new InvalidOperationException("The bounded actual chain failed to yield.");
            }
            async Task Drive(WorkflowRun parent, IReadOnlyList<WorkflowRun> workers)
            {
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    var progress = false;
                    parent = host.Store.Get(parent.Id);
                    var parentJson = Snapshot(parent);
                    if (parent.Effect?.State == WorkflowEffectState.Prepared ||
                        parentJson.TryGetProperty("continuationReviewRequested", out var review) && review.GetBoolean())
                    { await Run(parent); progress = true; }
                    foreach (var child in workers)
                    {
                        var current = host.Store.Get(child.Id);
                        if (current.IsTerminal || current.Effect?.State == WorkflowEffectState.Unknown) continue;
                        if (current.Status is WorkflowStatus.Queued or WorkflowStatus.Running)
                        { await Run(current); progress = true; }
                    }
                    if (workers.All(child => host.Store.Get(child.Id).IsTerminal ||
                            host.Store.Get(child.Id).Effect?.State == WorkflowEffectState.Unknown)) return;
                    if (!progress) throw new InvalidOperationException("Continuation has no truthful queued wake.");
                }
                throw new InvalidOperationException("Continuation exceeded its bounded test drive.");
            }
            int Count(string package, string phase) =>
                File.Exists(Path.Combine(data, package, phase + ".log"))
                    ? File.ReadAllLines(Path.Combine(data, package, phase + ".log")).Length : 0;
            PluginFeatureReceiptV1 Receipt(string package, string effect)
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, package, "receipt-" + effect + ".json")));
                return PluginFeatureContractV1.ReadReceipt(document.RootElement);
            }
            var first = await Owned(repeat: 2);
            var suspended = await YieldToParent(first.Workers.Single());
            var initialFrames = Frames(suspended);
            Check(initialFrames.Length == 2 && initialFrames[0].GetProperty("invocation").GetProperty("receipt").ValueKind == JsonValueKind.Null &&
                initialFrames.All(frame => frame.GetProperty("invocation").GetProperty("originalBinding").GetProperty("data").ValueKind == JsonValueKind.Object),
                "An ordinary actual Goal with no HostEntry retains two original effect/code bindings before the host boundary.");
            var outer = initialFrames[0].GetProperty("invocation").GetProperty("effect").GetProperty("id").GetString()!;
            Check(ContinuationFixtureMetadata.ProbeForgedEmission(host.PluginFeatures, suspended,
                host.Registry.GetCommand(ContinuationFixtureMetadata.PlanningCommand, 1).Descriptor),
                "A caller-created canonical Yield cannot fabricate a loaded command emission.");
            await Drive(first.Parent, first.Workers);
            var completed = host.Store.Get(suspended.Id);
            Check(completed.Status == WorkflowStatus.Completed && transport.Calls == 2 &&
                Count(ContinuationFixtureMetadata.GoalId, "start") == 1 &&
                Count(ContinuationFixtureMetadata.PlanningId, "start") == 1 &&
                Count(ContinuationFixtureMetadata.PlanningId, "resume") == 2 &&
                Count(ContinuationFixtureMetadata.GoalId, "resume") == 1 &&
                Count(ContinuationFixtureMetadata.GoalId, "legacy-execute") == 0 &&
                Count(ContinuationFixtureMetadata.PlanningId, "legacy-execute") == 0,
                "Actual Goal Start -> Planning Start -> real parent task -> repeated pure Resume completes without legacy Execute or primary replay.");
            var planReceipt = Receipt(ContinuationFixtureMetadata.GoalId, outer);
            Check(planReceipt.Status == "succeeded" && planReceipt.Admission?.RunId == completed.Id &&
                planReceipt.Output?.Data.GetProperty("calls").GetInt32() == 2 &&
                planReceipt.Admission.EffectId != outer &&
                host.Store.GetEffectResult(completed.Id, outer).State == WorkflowEffectState.Succeeded,
                "Only the exact nested original Planning receipt feeds Goal; final native outer outcome remains separate.");
            var queue = await Owned(workerCount: 5);
            var callsBefore = transport.Calls; var queueOrder = backendOrder.Count;
            foreach (var worker in queue.Workers) await YieldToParent(worker);
            Check(queue.Workers.Count(worker => Frames(host.Store.Get(worker.Id)).Any(frame =>
                    frame.GetProperty("phase").GetString() == "heldForParent")) == 4,
                "Busy genuine Coordinator persists four canonical held waiters rather than occupying worker slots.");
            await Drive(queue.Parent, queue.Workers);
            Check(queue.Workers.All(worker => host.Store.Get(worker.Id).Status == WorkflowStatus.Completed) &&
                transport.Calls == callsBefore + 5 && backendOrder.Skip(queueOrder).SequenceEqual(queue.Workers.Select(worker => worker.Id)),
                "Five exact FIFO source waiters complete even after an earlier sibling becomes terminal.");
            var cancellation = await Owned(workerCount: 2);
            foreach (var worker in cancellation.Workers) await YieldToParent(worker);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var preparedParent = host.Store.Get(cancellation.Parent.Id);
            var originalLeafRequest = Snapshot(preparedParent).GetProperty("pendingContinuationTarget")
                .GetProperty("requestId").GetString()!;
            var originalLeafEffect = preparedParent.Effect!.Id;
            blockNextBackend = async token =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancellationAcknowledged.TrySetResult();
                    throw;
                }
            };
            var active = Run(preparedParent);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            scheduler.CancelWorkflow(cancellation.Workers[0].Id);
            await active.WaitAsync(TimeSpan.FromSeconds(5));
            var cancelledLeaf = host.Store.InspectHostCommand(cancellation.Parent.Id, originalLeafRequest);
            Check(cancellationAcknowledged.Task.IsCompletedSuccessfully &&
                cancelledLeaf?.Receipt.EffectId == originalLeafEffect &&
                cancelledLeaf.Outcome == WorkflowEffectState.Cancelled &&
                host.Store.GetEffectResult(cancellation.Parent.Id, originalLeafEffect).State == WorkflowEffectState.Cancelled,
                "The controlled managed handler acknowledges its exact leaf token and retains Cancelled; no native-provider rollback or no-work proof is claimed.");
            await Drive(cancellation.Parent, [cancellation.Workers[1]]);
            Check(!host.Store.Get(cancellation.Parent.Id).CancelRequested &&
                host.Store.Get(cancellation.Workers[1].Id).Status == WorkflowStatus.Completed &&
                host.Store.Get(cancellation.Workers[0].Id).CancelRequested,
                "Owner source cancellation signals only its exact active parent effect; Coordinator and sibling work survive.");
            var heldCancellation = await Owned(workerCount: 2);
            foreach (var worker in heldCancellation.Workers) await YieldToParent(worker);
            var heldSource = heldCancellation.Workers[1];
            scheduler.CancelWorkflow(heldSource.Id);
            Check(host.Store.Get(heldSource.Id).Status == WorkflowStatus.Cancelled &&
                host.Store.Get(heldSource.Id).Effect?.State == WorkflowEffectState.Cancelled &&
                Frames(host.Store.Get(heldSource.Id)).All(frame => frame.GetProperty("cancellationRequested").GetBoolean()) &&
                (!Snapshot(host.Store.Get(heldCancellation.Parent.Id)).TryGetProperty("continuationWaiters", out var remainingWaiters) ||
                    remainingWaiters.ValueKind == JsonValueKind.Null ||
                    remainingWaiters.EnumerateArray().All(waiter => waiter.GetProperty("sourceRunId").GetString() != heldSource.Id)),
                "Owner cancellation of a clean unadmitted source removes only its exact waiter without fabricating Unknown.");
            await Drive(heldCancellation.Parent, [heldCancellation.Workers[0]]);
            var feature = await Owned(featureRoot: true);
            var featureWaiting = await YieldToParent(feature.Workers.Single());
            var featureFrames = Frames(featureWaiting);
            var featureOuter = featureFrames[0].GetProperty("invocation");
            Check(featureOuter.TryGetProperty("receipt", out var rootReceipt) && rootReceipt.ValueKind == JsonValueKind.Object,
                "Feature-admitted roots retain their exact own-effect attachment as well as ordinary roots.");
            var rootRid = rootReceipt.GetProperty("requestId").GetString()!;
            var pending = host.Store.InspectHostCommand(featureWaiting.Id, rootRid)!;
            Check(pending.Outcome == WorkflowEffectState.Dispatched,
                "Nested effect state cannot report the suspended original feature effect succeeded.");
            await Drive(feature.Parent, feature.Workers);
            Check(host.Store.InspectHostCommand(featureWaiting.Id, rootRid)?.Outcome == WorkflowEffectState.Succeeded,
                "Only final outer settlement updates the original feature receipt.");
            // Scoped SDK control runs sequentially as a genuine sibling, never beside an
            // active physical leaf at capacity one. The payload alone owns the original proposal.
            foreach (var held in new[] { false, true })
            {
                var scoped = await Owned(workerCount: 2, featureRoot: true,
                    cancellationTarget: held ? 1 : 0);
                var scopedCalls = transport.Calls;
                var firstSource = await YieldToParent(scoped.Workers[0]);
                var source = held ? await YieldToParent(scoped.Workers[1]) : firstSource;
                var sourceFrames = Frames(source);
                var original = sourceFrames[0].GetProperty("invocation");
                var originalReceipt = original.GetProperty("receipt");
                var originalRequest = originalReceipt.GetProperty("requestId").GetString()!;
                var originalEffect = original.GetProperty("effect").GetProperty("id").GetString()!;
                var planningEffect = sourceFrames[1].GetProperty("invocation")
                    .GetProperty("effect").GetProperty("id").GetString()!;
                var coordinatorBefore = host.Store.Get(scoped.Parent.Id);
                var barrier = coordinatorBefore.WaitingForRunIds.ToArray();
                var leafBefore = coordinatorBefore.Effect!.Id;
                var parentEntryCount = coordinatorBefore.HostCommands!.Count;
                var startsGoal = File.ReadAllLines(Path.Combine(data, ContinuationFixtureMetadata.GoalId, "start.log"))
                    .Count(line => line == originalEffect);
                var startsPlanning = File.ReadAllLines(Path.Combine(data, ContinuationFixtureMetadata.PlanningId, "start.log"))
                    .Count(line => line == planningEffect);
                var control = await Run(scoped.Control!);
                var sdk = Receipt(ContinuationFixtureMetadata.GoalId, "cancel-" + control.Id);
                var sourceAfter = host.Store.Get(source.Id);
                var coordinatorAfter = host.Store.Get(scoped.Parent.Id);
                var originalEntry = sourceAfter.HostCommands!.Single(entry => entry.RequestId == originalRequest);
                Check(control.Status == WorkflowStatus.Completed &&
                    sdk.Admission?.RunId == source.Id && sdk.Admission.RequestId == originalRequest &&
                    sdk.Admission.EffectId == originalEffect &&
                    sdk.IntentKey == originalEntry.IntentKey && sdk.ProposalSha256 == originalEntry.ClientIntentSha256 &&
                    sdk.Status is "cancellation-requested" or "cancelled" &&
                    originalEntry.CancellationRequested &&
                    !sourceAfter.CancelRequested && !coordinatorAfter.CancelRequested &&
                    coordinatorAfter.WaitingForRunIds.SequenceEqual(barrier) &&
                    transport.Calls == scopedCalls,
                    "The real same-Main Goal control requests its own original SDK receipt without global cancellation or leaf execution.");
                var remaining = Frames(sourceAfter).Single(frame =>
                    frame.GetProperty("id").GetString() == sourceFrames[1].GetProperty("id").GetString());
                Check(JsonElement.DeepEquals(remaining.GetProperty("invocation"),
                        sourceFrames[1].GetProperty("invocation")) &&
                    JsonElement.DeepEquals(remaining.GetProperty("yield"), sourceFrames[1].GetProperty("yield")) &&
                    (held
                        ? remaining.GetProperty("child").ValueKind == JsonValueKind.Null &&
                            remaining.GetProperty("unadmittedCode").ValueKind == JsonValueKind.String &&
                            coordinatorAfter.Effect?.Id == leafBefore &&
                            coordinatorAfter.HostCommands!.Count == parentEntryCount &&
                            (!Snapshot(coordinatorAfter).TryGetProperty("continuationWaiters", out var waiters) ||
                                waiters.ValueKind == JsonValueKind.Null ||
                                waiters.EnumerateArray().All(waiter =>
                                    waiter.GetProperty("sourceRunId").GetString() != source.Id))
                        : host.Store.GetEffectResult(coordinatorAfter.Id, leafBefore).State ==
                            WorkflowEffectState.RejectedBeforeDispatch),
                    "Scoped cancellation preserves canonical phase inputs, refuses only the Prepared leaf or removes only the unadmitted waiter.");
                await Drive(scoped.Parent, scoped.Workers);
                var settled = host.Store.Get(source.Id);
                var sibling = host.Store.Get(scoped.Workers[held ? 0 : 1].Id);
                Check(settled.IsTerminal && settled.Status is WorkflowStatus.Failed or WorkflowStatus.Cancelled &&
                    !settled.CancelRequested && !host.Store.Get(scoped.Parent.Id).CancelRequested &&
                    sibling.Status == WorkflowStatus.Completed && transport.Calls == scopedCalls + 1 &&
                    host.Store.GetEffectResult(settled.Id, originalEffect).State is
                        WorkflowEffectState.Failed or WorkflowEffectState.Cancelled &&
                    File.ReadAllLines(Path.Combine(data, ContinuationFixtureMetadata.GoalId, "start.log"))
                        .Count(line => line == originalEffect) == startsGoal &&
                    File.ReadAllLines(Path.Combine(data, ContinuationFixtureMetadata.PlanningId, "start.log"))
                        .Count(line => line == planningEffect) == startsPlanning,
                    "Only the scoped original chain settles unsuccessfully; its sibling completes and neither Start is replayed.");
            }
            foreach (var mode in new[] { "failed", "unusable", "unadmitted" })
            {
                var before = transport.Calls;
                var test = await Owned(mode);
                await Drive(test.Parent, test.Workers);
                var worker = host.Store.Get(test.Workers.Single().Id);
                Check(worker.Status == WorkflowStatus.Failed && transport.Calls == before,
                    "Original failure, SDK unusable output and unadmitted intent never become success or invoke a host target.");
            }
            var loser = await Owned();
            var slotsBefore = ContinuationFixtureMetadata.Counts(host.PluginFeatures);
            var startsBefore = Count(ContinuationFixtureMetadata.GoalId, "start");
            using (ContinuationFixtureMetadata.InterceptCapture(host.Runtime, host.PluginFeatures,
                () => host.Store.Cancel(loser.Workers.Single().Id)))
                await Run(loser.Workers.Single());
            var slotsAfter = ContinuationFixtureMetadata.Counts(host.PluginFeatures);
            Check(Count(ContinuationFixtureMetadata.GoalId, "start") == startsBefore &&
                slotsAfter.GetProperty("bindings").GetInt32() == slotsBefore.GetProperty("bindings").GetInt32() &&
                slotsAfter.GetProperty("admissions").GetInt32() == slotsBefore.GetProperty("admissions").GetInt32() &&
                slotsAfter.GetProperty("bindingSlots").GetInt32() == slotsBefore.GetProperty("bindingSlots").GetInt32() &&
                slotsAfter.GetProperty("turnSlots").GetInt32() == slotsBefore.GetProperty("turnSlots").GetInt32(),
                "A real original-binding dispatch CAS loser never enters Start and releases its counted scopes.");
            foreach (var mode in new[] { "unknown", "resume-unknown" })
            {
                var test = await Owned(mode);
                await Drive(test.Parent, test.Workers);
                var worker = host.Store.Get(test.Workers.Single().Id);
                Check(worker.Effect?.State == WorkflowEffectState.Unknown && !worker.IsTerminal,
                    "The actual original uncertain Start/Resume holds the chain without inferred success.");
                var effectId = worker.Effect!.Id;
                var starts = Count(ContinuationFixtureMetadata.PlanningId, "start");
                var resumes = Count(ContinuationFixtureMetadata.PlanningId, "resume");
                File.WriteAllText(Path.Combine(data, ContinuationFixtureMetadata.PlanningId, "confirm-" + effectId + ".marker"), "controlled original receipt");
                var beforeAccounting = Snapshot(worker).GetProperty("continuationAccounting");
                var beforeFrames = Frames(worker);
                var beforePhase = beforeFrames[^1];
                var beforeEntry = Snapshot(worker).GetProperty("hostCommands").EnumerateArray()
                    .Single(entry => entry.GetProperty("effectId").GetString() == effectId);
                var sourceResume = mode == "resume-unknown";
                var primaryFloor = sourceResume
                    ? beforePhase.GetProperty("yield").GetProperty("resumeMaximumMilliseconds").GetInt64()
                    : worker.Effect.ReservedExecutionMilliseconds;
                var spentBefore = beforeAccounting.GetProperty("spentMilliseconds").GetInt64();
                var allowanceBefore = beforeAccounting.GetProperty("allowanceMilliseconds").GetInt64();
                var outstandingBefore = beforeAccounting.GetProperty("outstandingMilliseconds").GetInt64();
                var rootReservation = beforeAccounting.GetProperty("rootReservedMilliseconds").GetInt64();
                var recoveryAvailable = beforePhase.GetProperty("yield")
                    .GetProperty("recoveryMaximumMilliseconds").GetInt64() -
                    beforePhase.GetProperty("recoveryUsedMilliseconds").GetInt64();
                Check(primaryFloor > 0 && spentBefore >= primaryFloor &&
                    beforeEntry.GetProperty("continuationChargeStage").GetString() == "unknown",
                    "The original uncertain phase has already posted its conservative primary floor.");
                var reconciled = await host.Runtime.ReconcileAsync(worker.Id);
                var afterAccounting = Snapshot(reconciled).GetProperty("continuationAccounting");
                var recoveryCharge = afterAccounting.GetProperty("spentMilliseconds").GetInt64() - spentBefore;
                var afterEntry = Snapshot(reconciled).GetProperty("hostCommands").EnumerateArray()
                    .Single(entry => entry.GetProperty("requestId").GetString() ==
                        beforeEntry.GetProperty("requestId").GetString());
                var afterAllowance = afterAccounting.GetProperty("allowanceMilliseconds").GetInt64();
                var afterOutstanding = afterAccounting.GetProperty("outstandingMilliseconds").GetInt64();
                var afterFrames = Frames(reconciled);
                var sequenceDelta = afterAccounting.GetProperty("chargeSequence").GetInt64() -
                    beforeAccounting.GetProperty("chargeSequence").GetInt64();
                Check(recoveryCharge > 0 && recoveryCharge <= recoveryAvailable &&
                    afterAccounting.GetProperty("rootReservedMilliseconds").GetInt64() == rootReservation &&
                    reconciled.ActiveMilliseconds == worker.ActiveMilliseconds &&
                    afterOutstanding == outstandingBefore &&
                    afterEntry.GetProperty("primaryElapsedMilliseconds").GetInt64() ==
                        beforeEntry.GetProperty("primaryElapsedMilliseconds").GetInt64() &&
                    afterEntry.GetProperty("continuationChargeStage").GetString() == "unknown" &&
                    afterEntry.GetProperty("continuationChargeSequence").GetInt64() ==
                        afterAccounting.GetProperty("chargeSequence").GetInt64(),
                    "Known reconciliation retains the original primary charge and posts only bounded positive recovery once.");
                Check(sourceResume
                    ? sequenceDelta == 2 && afterFrames.Length == beforeFrames.Length - 1 &&
                        allowanceBefore - afterAllowance == recoveryAvailable &&
                        afterFrames[0].GetProperty("recoveryUsedMilliseconds").GetInt64() ==
                            beforeFrames[0].GetProperty("recoveryUsedMilliseconds").GetInt64()
                    : sequenceDelta == 1 && afterFrames.Length == beforeFrames.Length &&
                        allowanceBefore - afterAllowance == recoveryCharge &&
                        afterFrames[^1].GetProperty("recoveryUsedMilliseconds").GetInt64() -
                            beforePhase.GetProperty("recoveryUsedMilliseconds").GetInt64() == recoveryCharge,
                    "Recovery uses its exact saved phase allowance and sequence; a settled nested Resume releases only its unused allowance.");
                var totalBefore = spentBefore + outstandingBefore + allowanceBefore;
                var totalAfter = afterAccounting.GetProperty("spentMilliseconds").GetInt64() +
                    afterOutstanding + afterAllowance;
                Check(totalAfter <= rootReservation &&
                    totalAfter == totalBefore - (sourceResume ? recoveryAvailable - recoveryCharge : 0),
                    "The original inclusive window retains its Unknown floor without recharging or refunding it.");
                await Drive(test.Parent, test.Workers);
                Check(host.Store.Get(worker.Id).Status == WorkflowStatus.Completed &&
                    Count(ContinuationFixtureMetadata.PlanningId, "start") == starts &&
                    Count(ContinuationFixtureMetadata.PlanningId, "resume") == resumes,
                    "Optional held-instance phase reconciliation confirms only its original phase without Start/Resume reentry.");
            }
            Check(models.Calls == 0 && transport.MutationDispatchCalls == 0,
                "The focused controlled runtime never prepares a model or mutates the Cortex backend.");
            return checks;
        }
        catch
        {
            Console.Error.WriteLine("Continuation fixture retained its task-owned scratch after failure.");
            throw;
        }
    }
    private static JsonElement Snapshot(WorkflowRun run) => JsonSerializer.SerializeToElement(run, CerebralJson.Options);
    private static JsonElement[] Frames(WorkflowRun run) => Snapshot(run).TryGetProperty("continuationFrames", out var frames)
        ? frames.EnumerateArray().Select(value => value.Clone()).ToArray() : [];
    private static ToolDescriptor[] Descriptors()
    {
        JsonElement Fields(params string[] names) => CerebralJson.Element(new
            { type = "object", properties = names.ToDictionary(name => name, _ => new { type = "string" }) });
        var properties = new Dictionary<string, object>
        {
            ["action"] = new { type = "string", @enum = new[] { "create", "configureWorkflow", "claim", "claimNext", "submit",
                "reviewAccept", "reviewChanges", "recover", "reopen", "authorizeIndependent", "move", "dependencyAdd", "dependencyRemove", "list" } },
            ["workflow"] = Fields("projectId", "planTaskId", "coordinatorTaskId", "kind", "acceptanceCriteria"),
            ["submission"] = Fields("fullTask", "attemptId", "evidence"), ["review"] = Fields("submission", "attemptId", "verifiedEvidenceIds"),
            ["selection"] = CerebralJson.Element(new { type = "object", properties = new { projectId = new { type = "string" },
                plan = Fields("namespace", "recordType", "recordId", "revision") } }),
            ["limit"] = new { type = "integer", minimum = 1, maximum = 8 },
            ["maxUtf8Bytes"] = new { type = "integer", minimum = 256, maximum = 131072 }
        };
        foreach (var name in new[] { "namespace", "taskId", "expectedRevision", "idempotencyKey", "participantTaskId", "attemptId",
            "beforeTaskId", "afterSiblingTaskId", "dependencyId" }) properties[name] = new { type = "string" };
        var raw = new[]
        {
            new ToolDescriptor("mcp.cortex.cortex_task", "Controlled task descriptor",
                CerebralJson.Element(new { type = "object", properties }), "mcp.cortex"),
            new ToolDescriptor("mcp.cortex.cortex_read", "Controlled exact-read descriptor",
                Fields("namespace", "recordType", "recordId", "revision"), "mcp.cortex")
        };
        var normalize = typeof(Cerebral.Tools.ToolDispatcher).GetMethod("CortexDescriptor", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(ToolDescriptor)], null) ?? throw new MissingMethodException("Actual Cortex descriptor transform changed.");
        return raw.Select(value => (ToolDescriptor)normalize.Invoke(null, [value])!).ToArray();
    }
    private sealed class NoModels : IModelRuntimeAdapter
    {
        public int Calls;
        public ModelAdapterDescriptor Descriptor { get; } = new("continuation.no-model", "1.0.0", ["text"]);
        public Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token)
        { Calls++; throw new InvalidOperationException("The fixture must not prepare a model."); }
    }
    private sealed class NoExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("No legacy executor is admitted.");
    }
}
