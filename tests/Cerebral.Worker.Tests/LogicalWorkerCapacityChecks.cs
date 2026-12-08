using System.Reflection;
using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

internal static class LogicalWorkerCapacityChecks
{
    internal static async Task<int> RunAsync(string privateParent)
    {
        if (!Path.IsPathFullyQualified(privateParent)) throw new ArgumentException("Use an absolute private scratch parent outside program output.");
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateParent));
        var root = Path.Combine(parent, "logical-worker-capacity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; }
        try
        {
            var slots = new ManagedSlotObservationPage("fixture", DateTimeOffset.UtcNow, "fixture-generation", 1,
                "observed", false, true, [new("model", "instance", "present", 2, 2, 0)]);
            WorkerLogicalCapacitySnapshot Snapshot(int limit, int active = 0) =>
                new("fixture", DateTimeOffset.UtcNow, "observed", limit, active,
                    WorkerLogicalCapacity.ExecutionHeadroom(limit, active), 32, 0, 32, true, true, slots, "fixture");
            var plan = WorkerLogicalCapacity.Plan(Snapshot(12), 10, 10);
            Check(plan.BaselineWorkers == 5 && plan.AdditionalExecutorCandidates == 10,
                "Five is advisory baseline, not a logical worker or configured executor ceiling.");
            Check(plan.AdditionalExecutorCandidates > slots.Models[0].AllocatedSlots,
                "Executor candidates may overlap tool I/O while original two-slot inference leases remain separate.");
            Check(WorkerLogicalCapacity.Plan(Snapshot(1, 1), 5, 5).AdditionalExecutorCandidates == 0,
                "A saturated single executor waits rather than adding a hidden runner.");
            Check(WorkerLogicalCapacity.Plan(Snapshot(1), 5, 5).AdditionalExecutorCandidates == 1,
                "A free single executor offers only one executor candidate.");
            Check(WorkerLogicalCapacity.Plan(Snapshot(8) with { AdmissionOpen = false }, 8, 8).AdditionalExecutorCandidates == 0,
                "Held scheduler does not propose executor candidates.");
            var paused = WorkerLogicalCapacity.Plan(Snapshot(8) with { LocalResourceAdmissionOpen = false }, 8, 8);
            Check(paused.AdditionalExecutorCandidates == 8 && paused.Constraints.Contains("local_resource_admission_held"),
                "Local pause remains explicit without denying executor opportunities to remote or non-inference work.");
            var incomplete = WorkerLogicalCapacity.Plan(Snapshot(8) with
                { ModelSlots = slots with { State = "unavailable", Models = [] } }, 8, 8);
            Check(incomplete.Constraints.Contains("model_slot_observation_incomplete"),
                "Unavailable backend observations never fabricate native slot capacity.");
            var unknown = WorkerLogicalCapacity.Plan(Snapshot(8) with
                { ModelSlots = slots with { Models = [new("model", "instance", "present", 2, 0, 1)] } }, 8, 8);
            Check(unknown.Constraints.Contains("unknown_native_ownership_retained"),
                "Unknown native ownership remains explicit beside logical worker headroom.");
            Check(WorkerLogicalCapacity.Plan(Snapshot(8) with { OwnerQueueHeadroom = 0 }, 8, 8).AdditionalQueueAdmissions == 0,
                "New queue admissions respect existing configured queue headroom.");

            var main = Submission("main", new(EventActorKind.User, "owner"));
            var coordinator = Submission("coordinator", new(EventActorKind.Service, "cerebral.collaboration"));
            var worker = Submission("worker", new(EventActorKind.Service, "cerebral.coordination")) with { ParentRunId = "parent" };
            Check(WorkerInferencePriority.ForSubmission(main) == InferencePriority.Interactive &&
                WorkerInferencePriority.ForSubmission(coordinator) == InferencePriority.Coordinator &&
                WorkerInferencePriority.ForSubmission(worker) == InferencePriority.Normal,
                "Only existing host root provenance establishes Main and Coordinator priority.");
            Check(WorkerInferencePriority.ForSubmission(coordinator with { ParentRunId = "parent" }) == InferencePriority.Normal &&
                WorkerInferencePriority.ForSubmission(main with { Caller = new(EventActorKind.Agent, "owner") }) == InferencePriority.Normal &&
                WorkerInferencePriority.ForSubmission(main with { DefinitionId = "fixture:other" }) == InferencePriority.Normal,
                "Child lineage, agent labels and unrelated definitions cannot borrow a control role.");

            var store = new StateStore(Path.Combine(root, "state"));
            var config = new Configuration(store);
            var settings = config.Get(); settings.MaxConcurrentJobs = 8; config.Save(settings);
            var settingsBefore = CerebralJson.Element(config.Get()).GetRawText();
            var events = new EventHub();
            await using var runtime = new ModelRuntime(store, config.Get, events);
            using var scheduler = new JobScheduler(store, config, new NoExecutor(), runtime, events,
                NullLogger<JobScheduler>.Instance);
            var observed = scheduler.ObserveLogicalWorkerCapacity();
            Check(observed.ConfiguredExecutionLimit == 8 && observed.ExecutorHeadroom == 8 &&
                observed.ActiveExecutions == 0 && observed.ModelSlots.Models.Count == 0,
                "Actual scheduler projection reads configured headroom without loading a model.");
            Check(CerebralJson.Element(config.Get()).GetRawText() == settingsBefore,
                "Capacity observation and planning leave configured resource settings unchanged.");
            var select = typeof(JobScheduler).GetMethod("SelectReadyWorkflow", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var record = typeof(JobScheduler).GetMethod("ObserveReadyWorkflowGrant", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var rows = Enumerable.Range(0, 8).Select(i => Run(main with { RequestId = "main-" + i }, i + 10))
                .Concat([Run(worker, 0), Run(coordinator, 1)]).ToList();
            var order = new List<InferencePriority>();
            while (rows.Count > 0)
            {
                var next = (WorkflowRun)select.Invoke(scheduler, [rows])!;
                order.Add(WorkerInferencePriority.ForSubmission(next.Submission));
                record.Invoke(scheduler, [next, rows]); rows.Remove(next);
            }
            Check(order[0] == InferencePriority.Interactive &&
                order.IndexOf(InferencePriority.Normal) <= WorkerReadyFairness.MaximumPriorityBurst &&
                order.IndexOf(InferencePriority.Coordinator) <= WorkerReadyFairness.MaximumPriorityBurst + 1,
                "Actual scheduler selector starts Main first and bounds worker/Coordinator grant aging.");

            var arbiter = new InferenceSlotArbiter(1);
            var held = await arbiter.AcquireAsync(InferencePriority.Normal, default);
            var waiting = new List<(InferencePriority Priority, int Index, Task<int> Task)>();
            for (var i = 0; i < 2; i++) waiting.Add((InferencePriority.Normal, i, arbiter.AcquireAsync(InferencePriority.Normal, default)));
            for (var i = 0; i < 2; i++) waiting.Add((InferencePriority.Coordinator, i, arbiter.AcquireAsync(InferencePriority.Coordinator, default)));
            for (var i = 0; i < 8; i++) waiting.Add((InferencePriority.Interactive, i, arbiter.AcquireAsync(InferencePriority.Interactive, default)));
            Check(waiting.All(item => !item.Task.IsCompleted), "Priority never preempts the accepted native lease.");
            var grants = new List<(InferencePriority Priority, int Index)>();
            while (waiting.Count > 0)
            {
                arbiter.Return(held);
                var granted = waiting.Where(item => item.Task.IsCompletedSuccessfully).ToArray();
                Check(granted.Length == 1 && arbiter.AvailableCount == 0, "Each physical return grants exactly one queued invocation.");
                var next = granted[0]; held = await next.Task; grants.Add((next.Priority, next.Index)); waiting.Remove(next);
            }
            arbiter.Return(held); arbiter.Complete();
            Check(grants[0].Priority == InferencePriority.Interactive &&
                grants.FindIndex(item => item.Priority == InferencePriority.Normal) <= WorkerReadyFairness.MaximumPriorityBurst &&
                grants.FindIndex(item => item.Priority == InferencePriority.Coordinator) <= WorkerReadyFairness.MaximumPriorityBurst + 1,
                "Native allocator shares the same bounded Main/Coordinator/worker grant policy.");
            Check(grants.GroupBy(item => item.Priority).All(group =>
                group.Select(item => item.Index).SequenceEqual(group.Select(item => item.Index).Order())),
                "Every priority class preserves FIFO.");

            var pool = new LlamaSlotPool(2);
            var released = 0;
            var uncertain = await pool.AcquireAsync(() => released++, default);
            var safe = await pool.AcquireAsync(() => released++, default);
            var pending = Acquire(pool, InferencePriority.Coordinator);
            uncertain.Quarantine("deterministic fixture unknown stop"); uncertain.Dispose();
            Check(pool.AvailableCount == 0 && pool.Quarantined.Count == 1 && !pending.IsCompleted && released == 0,
                "Unknown disposal neither frees a slot nor retires its accepted ownership.");
            safe.Dispose();
            using (var continued = await pending.WaitAsync(TimeSpan.FromSeconds(5)))
                Check(continued.Id != uncertain.Id, "Coordinator can borrow only the separately confirmed returned slot.");
            pool.Complete();

            var cancelPool = new InferenceSlotArbiter(1);
            held = await cancelPool.AcquireAsync(InferencePriority.Normal, default);
            using var cancellation = new CancellationTokenSource();
            var cancelled = cancelPool.AcquireAsync(InferencePriority.Coordinator, cancellation.Token);
            var follower = cancelPool.AcquireAsync(InferencePriority.Normal, default);
            cancellation.Cancel();
            try { await cancelled; throw new InvalidOperationException("Queued cancellation was ignored."); }
            catch (OperationCanceledException) { }
            Check(!follower.IsCompleted && cancelPool.AvailableCount == 0, "Queued control cancellation creates no release proof.");
            cancelPool.Return(held); held = await follower.WaitAsync(TimeSpan.FromSeconds(5));
            cancelPool.Return(held); cancelPool.Complete();
            await BoundedDiscoveryAsync(root, Check);
            return checks;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var resolved = Path.GetFullPath(root);
            if (!resolved.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Fixture cleanup escaped its private parent.");
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }


    internal static async Task<int> RunBaselinePoolAsync(string privateParent)
    {
        if (!Path.IsPathFullyQualified(privateParent) || !Directory.Exists(privateParent))
            throw new ArgumentException("Use an existing absolute private scratch parent outside program output.");
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateParent));
        var root = Path.Combine(parent, "logical-worker-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var fixture = new BaselinePoolFixture();
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        JobScheduler? scheduler = null;
        ModelRuntime? runtimeOwner = null;
        WorkerWorkflows? workflowOwner = null;
        var originalTasks = new HashSet<Task>(ReferenceEqualityComparer.Instance);
        Action captureExecutions = () => { };
        Exception? primary = null;
        var cleanupFailures = new List<Exception>();
        var checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; }
        void Cleanup(Action action)
        {
            try { action(); } catch (Exception error) { cleanupFailures.Add(error); }
        }
        try
        {
            var state = new StateStore(Path.Combine(root, "state"));
            var config = new Configuration(state);
            var settings = config.Get(); settings.MaxConcurrentJobs = 7; settings.QueueCapacity = 32;
            settings.DefaultModelId = "baseline-model"; settings.DefaultModelWorkerId = "local"; config.Save(settings);
            state.Put("model", "baseline-model", new ModelRecord { Id = "baseline-model", Name = "Managed fixture only",
                Path = Path.Combine(root, "never-loaded.gguf"), AutomaticContextSizing = false,
                ContextTokens = 8192, MaximumContextTokens = 8192, ParallelRequests = 7 });
            foreach (var id in new[] { "baseline-main" }.Concat(Enumerable.Range(1, 5).Select(i => "baseline-worker-" + i)))
                state.Put("agent", id, new AgentProfile { Id = id, Name = id, Role = id == "baseline-main" ? "lead" : "helper",
                    Revision = 1, ModelId = "baseline-model", WorkerId = "local", ModelWorkerId = "local",
                    FollowsDefaultModel = false, FollowsModelBudgets = false, AutomaticCompaction = false,
                    ContextTokens = 8192, ResponseTokens = 256, MaxSteps = 32, MaxSeconds = 30,
                    AllowedRoots = [root], AllowedTools = [],
                    Capabilities = id == "baseline-main" ? ["agents.delegate", "agents.collaborate"] : [] });
            var events = new EventHub();
            var tools = new BaselineNoTools();
            var neverModel = new BaselineNeverModel();
            WorkerWorkflows? host = null;
            CollaborationService? collaboration = null;
            var effects = new WorkerWorkflowEffects(state, config, neverModel, tools, workflowHost: () => host!)
                { OwnedCoordinationService = () => collaboration ?? throw new InvalidOperationException("Fixture coordination is not composed.") };
            var runtime = new ModelRuntime(state, config.Get, events);
            runtimeOwner = runtime;
            var workflows = new WorkerWorkflows(state, config, events,
                [new BaselinePoolModule(fixture), effects],
                [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])],
                tools);
            workflowOwner = workflows;
            host = workflows;
            scheduler = new JobScheduler(state, config, new NoExecutor(), runtime, events,
                NullLogger<JobScheduler>.Instance, host);
            var collaborationStore = new Cerebral.Engine.Persistence.CollaborationStore(host.Journal);
            var communication = new Cerebral.Engine.Persistence.ConversationCommunicationStore(host.Journal);
            collaboration = new CollaborationService(collaborationStore,
                new WorkerCollaborationWorkflowGateway(host, scheduler, collaborationStore),
                new StoreCollaborationCommunicationGate(communication), events, communication);
            var main = await host.SubmitAsync(new("baseline-main-run", "baseline-main-context", "baseline-main",
                ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                "Coordinate exactly five independent managed-fixture workers.", null, WorkflowContract.EmptyObject), null, stopping.Token);
            fixture.MainRunId = main.Id;
            var coordinate = effects.Commands.Single(command => command.Descriptor.Id == WorkerWorkflowEffects.OwnedCoordinateCommand);
            var arguments = CerebralJson.Element(new { requestId = "baseline-coordinate",
                instruction = "Coordinate the five independently admitted fixture children." });
            main = host.Store.TryClaim(main.Id)!;
            main = host.Store.ApplyStep(main.Id, main.Revision, new(WorkflowContract.EmptyObject,
                new InvokeWorkflowCommand(coordinate.Descriptor.Id, 1, arguments)), coordinate.Descriptor);
            main = host.Store.DispatchEffect(main.Id, main.Revision);
            var coordinationClock = System.Diagnostics.Stopwatch.StartNew();
            var admitted = await coordinate.ExecuteAsync(new(main.Effect!.Id, main.Submission, arguments) { RunId = main.Id }, stopping.Token);
            coordinationClock.Stop();
            Check(admitted.State == WorkflowEffectState.Succeeded && admitted.Data is not null,
                "The actual saved Main action returns a confirmed owned Coordinator admission.");
            var receipt = CerebralJson.Read<WorkerWorkflowEffects.ToolData>(admitted.Data!.Value);
            using var body = System.Text.Json.JsonDocument.Parse(receipt.Content);
            fixture.CoordinatorRunId = body.RootElement.GetProperty("targetRunId").GetString()!;
            var coordinator = host.Store.Get(fixture.CoordinatorRunId);
            var member = host.OwnedContexts.Owner(coordinator.Submission.ConversationId);
            var task = collaborationStore.Get(body.RootElement.GetProperty("taskId").GetString()!);
            Check(member is { Role: "coordinator" } && member.MainConversationId == main.Submission.ConversationId &&
                task.AttemptId == coordinator.Id && task.SourceRunId == main.Id &&
                WorkerInferencePriority.ForSubmission(coordinator.Submission) == InferencePriority.Coordinator,
                "Coordinator identity comes from the real owned context and collaboration attempt, not a service label.");
            // Confirmed manual execution reports measured time just as WorkflowRuntime does;
            // leaving the reservation charged would exhaust Main before its queued generation.
            main = host.Store.CompleteEffect(main.Id, main.Effect.Id, admitted,
                elapsedMilliseconds: Math.Max(1, coordinationClock.ElapsedMilliseconds));
            Check(main.Status == WorkflowStatus.Queued && main.ActiveMilliseconds >= 1 &&
                main.ActiveMilliseconds < main.Submission.ActiveTimeLimitSeconds * 1000L,
                "Confirmed coordination charges measured work and preserves Main's accepted generation budget.");
            var children = new List<WorkflowRun>();
            for (var i = 1; i <= 5; i++)
                children.Add(await host.SubmitChildAsync(new("baseline-child-" + i, "baseline-child-context-" + i,
                    "baseline-worker-" + i, ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                    "Hold one deterministic fixture generation.", null, WorkflowContract.EmptyObject),
                    coordinator.Id, 1, stopping.Token));
            fixture.ChildRunIds = children.Select(child => child.Id).ToArray();
            Check(children.Count == 5 && children.Select(child => child.Submission.ConversationId).Distinct().Count() == 5 &&
                children.All(child => child.Submission.ParentRunId == coordinator.Id &&
                    child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.coordination" }),
                "Five independent children retain their exact actual parent and admitted caller provenance.");
            var frozen = children.Append(coordinator).Append(main).ToDictionary(run => run.Id,
                run => run.Submission.SettingsSnapshot.GetRawText(), StringComparer.Ordinal);
            var settingsBefore = CerebralJson.Element(config.Get()).GetRawText();
            using var unknown = await fixture.Pool.AcquireAsync(() => fixture.UnknownReleases++, stopping.Token);
            unknown.Quarantine("Deterministic retained unknown fixture lease."); unknown.Dispose();
            // These are the existing fixture's fixed scheduler entry and exact owned-task table.
            // Capture before and immediately after every start: resuming the same key overwrites
            // executions, and removal from running happens before the original Task is terminal.
            var start = typeof(JobScheduler).GetMethod("StartWorkflows", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("The fixed scheduler entry is unavailable.");
            var executionsField = typeof(JobScheduler).GetField("executions", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("The fixed original-task table is unavailable.");
            var runningField = typeof(JobScheduler).GetField("running", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("The fixed executor table is unavailable.");
            var startParameters = start.GetParameters();
            if (start.ReturnType != typeof(void) || startParameters.Length != 1 ||
                startParameters[0].ParameterType != typeof(CancellationToken) || executionsField.IsStatic || runningField.IsStatic ||
                executionsField.FieldType != typeof(System.Collections.Concurrent.ConcurrentDictionary<string, Task>) ||
                runningField.FieldType != typeof(System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>))
                throw new InvalidOperationException("The fixed scheduler fixture signatures changed.");
            var executions = (System.Collections.Concurrent.ConcurrentDictionary<string, Task>)executionsField.GetValue(scheduler)!;
            var owners = (System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>)runningField.GetValue(scheduler)!;
            captureExecutions = () =>
            {
                foreach (var execution in executions.ToArray()) originalTasks.Add(execution.Value);
            };
            void StartAndCapture()
            {
                captureExecutions();
                Exception? startFailure = null;
                try { start.Invoke(scheduler, [stopping.Token]); }
                catch (Exception error) { startFailure = error; }
                try { captureExecutions(); }
                catch (Exception error)
                {
                    if (startFailure is not null) throw new AggregateException(startFailure, error);
                    throw;
                }
                if (startFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(startFailure).Throw();
            }
            StartAndCapture();
            var firstTasks = executions.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            var coordinatorTask = firstTasks["workflow:" + coordinator.Id];
            var firstCoordinatorOwner = owners["workflow:" + coordinator.Id];
            var mainTask = firstTasks["workflow:" + main.Id];

            await fixture.AllSixHeld.Task.WaitAsync(TimeSpan.FromSeconds(5), stopping.Token);
            await fixture.MainQueued.Task.WaitAsync(TimeSpan.FromSeconds(5), stopping.Token);
            Check(fixture.Active.Count == 6 && children.All(child => fixture.Active.ContainsKey(child.Id)) &&
                fixture.Active.Values.Distinct().Count() == 6 && !fixture.MainGranted.Task.IsCompleted,
                "All five actual scheduler workers and Coordinator concurrently hold distinct managed leases while Main waits.");
            Check(scheduler.QueueMetrics().OwnerRunning == 7 && fixture.Pool.AvailableCount == 0 &&
                fixture.Pool.Quarantined.Count == 1 && fixture.UnknownReleases == 0,
                "Seven configured executors are distinct from six usable managed leases and one retained unknown lease.");
            fixture.ReleaseCoordinator.TrySetResult();
            await fixture.CoordinatorDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5), stopping.Token);
            await fixture.MainGranted.Task.WaitAsync(TimeSpan.FromSeconds(5), stopping.Token);
            await coordinatorTask.WaitAsync(stopping.Token);
            Check(host.Store.Get(coordinator.Id).Status == WorkflowStatus.Waiting &&
                scheduler.QueueMetrics().OwnerRunning == 6,
                "The original Coordinator Task is terminal before its executor is reused.");
            var waiting = host.Store.Get(coordinator.Id);

            Check(waiting.WaitingForRunIds.SequenceEqual(fixture.ChildRunIds) &&
                !owners.ContainsKey("workflow:" + coordinator.Id) &&
                !fixture.Active.ContainsKey(coordinator.Id) && fixture.Disposed.ContainsKey(coordinator.Id),
                "Coordinator's real child wait owns no executor or prepared lease after confirmed disposal and actual retirement.");
            Check(fixture.Active.TryGetValue(main.Id, out var mainSlot) && mainSlot == fixture.CoordinatorSlot &&
                children.All(child => fixture.Active.ContainsKey(child.Id)) &&
                fixture.Pool.Quarantined.Count == 1 && fixture.UnknownReleases == 0,
                "Pending Main receives exactly Coordinator's confirmed returned slot without preempting any worker or releasing Unknown.");
            Check(frozen.All(entry => host.Store.Get(entry.Key).Submission.SettingsSnapshot.GetRawText() == entry.Value) &&
                CerebralJson.Element(config.Get()).GetRawText() == settingsBefore && !runtime.IsLoaded("baseline-model") &&
                neverModel.Preparations == 0 && tools.Executions == 0,
                "Accepted settings and configured limits stay unchanged; no real model adapter, tool or process is invoked.");
            fixture.ReleaseMain.TrySetResult(); fixture.ReleaseWorkers.TrySetResult();
            await Task.WhenAll(firstTasks.Values).WaitAsync(stopping.Token);
            Check(scheduler.QueueMetrics().OwnerRunning == 0 && firstTasks.Count == 7 &&
                firstTasks.Values.All(executionTask => executionTask.IsCompletedSuccessfully),
                "All seven original scheduler Tasks settle before dependency collection or same-key redispatch.");
            Check(fixture.Active.IsEmpty && fixture.Pool.AvailableCount == 6 &&
                fixture.Pool.Quarantined.Count == 1 && fixture.UnknownReleases == 0,
                "Confirmed cleanup returns six known managed slots while the exact unknown lease remains unavailable.");
            var terminalChildren = fixture.ChildRunIds.Select(host.Store.Get).ToArray();
            var childBodies = terminalChildren.ToDictionary(child => child.Id,
                child => CerebralJson.Element(child).GetRawText(), StringComparer.Ordinal);
            var waitingMain = host.Store.Get(main.Id);
            var waitingMainBody = CerebralJson.Element(waitingMain).GetRawText();
            Check(terminalChildren.All(child => child.Status == WorkflowStatus.Completed) &&
                waitingMain.Status == WorkflowStatus.Waiting &&
                waitingMain.WaitingForRunIds.SequenceEqual(new[] { coordinator.Id }),
                "Five original children finish while the same Main remains waiting on its original Coordinator.");
            var resumed = host.Store.ResumeCompletedDependencies();
            Check(resumed.Count == 1 && resumed[0].Id == coordinator.Id &&
                resumed[0].Status == WorkflowStatus.Queued &&
                resumed[0].Signal.Kind == WorkflowSignalKind.DependencyResults &&
                resumed[0].WaitingForRunIds.Count == 0 &&
                CerebralJson.Element(host.Store.Get(main.Id)).GetRawText() == waitingMainBody,
                "Real dependency collection requeues only the same Coordinator without prematurely completing Main.");
            var dependencyData = resumed[0].Signal.Data;
            var deliveredChildren = dependencyData.GetProperty("children").EnumerateArray().ToArray();
            Check(deliveredChildren.Length == 5 && deliveredChildren.Select(row => row.GetProperty("runId").GetString())
                    .SequenceEqual(fixture.ChildRunIds) &&
                deliveredChildren.Zip(terminalChildren).All(pair =>
                    pair.First.GetProperty("revision").GetInt64() == pair.Second.Revision &&
                    pair.First.GetProperty("profileId").GetString() == pair.Second.Submission.ProfileId &&
                    pair.First.GetProperty("status").GetString() == pair.Second.Status.ToString() &&
                    pair.First.GetProperty("summary").GetString() == pair.Second.Result!.Value.GetRawText() &&
                    !pair.First.GetProperty("truncated").GetBoolean() &&
                    pair.First.GetProperty("outcomeSha256").GetString() is { Length: 64 }),
                "The actual Engine signal retains all five exact terminal child identities, revisions, results and outcome hashes.");
            StartAndCapture();
            var resumedCoordinatorTask = executions["workflow:" + coordinator.Id];
            await fixture.ResumedCoordinatorHeld.Task.WaitAsync(TimeSpan.FromSeconds(5), stopping.Token);
            var resumedCoordinator = host.Store.Get(coordinator.Id);
            Check(!ReferenceEquals(coordinatorTask, resumedCoordinatorTask) &&
                coordinatorTask.IsCompletedSuccessfully && !resumedCoordinatorTask.IsCompleted &&
                owners.TryGetValue("workflow:" + coordinator.Id, out var resumedCoordinatorOwner) &&
                !ReferenceEquals(firstCoordinatorOwner, resumedCoordinatorOwner) &&
                scheduler.QueueMetrics().OwnerRunning == 1 &&
                resumedCoordinator.Status == WorkflowStatus.Running &&
                resumedCoordinator.Submission.ConversationId == coordinator.Submission.ConversationId &&
                CerebralJson.Element(resumedCoordinator.Submission).GetRawText() ==
                    CerebralJson.Element(coordinator.Submission).GetRawText() &&
                fixture.ResumedCoordinatorEffectId != fixture.InitialCoordinatorEffectId &&
                fixture.ResumedCoordinatorArguments.GetRawText() == dependencyData.GetRawText(),
                "The same Coordinator is claimed by a new executor Task and consumes the exact saved dependency continuation.");
            Check(fixture.InitialCoordinatorLeaseId is not null &&
                fixture.ResumedCoordinatorLeaseId is not null &&
                fixture.InitialCoordinatorLeaseId != fixture.ResumedCoordinatorLeaseId &&
                fixture.DisposedLeaseIds.ContainsKey(fixture.InitialCoordinatorLeaseId) &&
                fixture.ActiveLeaseIds.TryGetValue(coordinator.Id, out var resumedLease) &&
                resumedLease == fixture.ResumedCoordinatorLeaseId &&
                fixture.Active.Count == 1 && fixture.Pool.AvailableCount == 5 &&
                fixture.Pool.Quarantined.Count == 1 && fixture.UnknownReleases == 0,
                "Resumed preparation owns a new managed lease; the original lease is disposed and Unknown remains quarantined.");
            Check(fixture.GenerationCounts[main.Id] == 1 && fixture.GenerationCounts[coordinator.Id] == 2 &&
                fixture.ChildRunIds.All(id => fixture.GenerationCounts[id] == 1 &&
                    CerebralJson.Element(host.Store.Get(id)).GetRawText() == childBodies[id]) &&
                executions.Keys.OrderBy(key => key, StringComparer.Ordinal).SequenceEqual(
                    frozen.Keys.Select(id => "workflow:" + id).OrderBy(key => key, StringComparer.Ordinal)),
                "Resuming Coordinator neither replays a child nor delegates any new scheduler run; Main's original opportunity remains confirmed.");
            fixture.ReleaseResumedCoordinator.TrySetResult();
            await resumedCoordinatorTask.WaitAsync(stopping.Token);
            Check(host.Store.Get(coordinator.Id).Status == WorkflowStatus.Completed &&
                fixture.ResumedCoordinatorDisposed.Task.IsCompletedSuccessfully &&
                !owners.ContainsKey("workflow:" + coordinator.Id),
                "The held resumed operation settles and disposes its exact preparation before Coordinator completes.");
            var mainDependencies = host.Store.ResumeCompletedDependencies();
            Check(mainDependencies.Count == 1 && mainDependencies[0].Id == main.Id &&
                mainDependencies[0].Status == WorkflowStatus.Queued &&
                mainDependencies[0].Signal.Kind == WorkflowSignalKind.DependencyResults &&
                mainDependencies[0].Signal.Data.GetProperty("children").GetArrayLength() == 1 &&
                mainDependencies[0].Signal.Data.GetProperty("children")[0].GetProperty("runId").GetString() == coordinator.Id &&
                mainDependencies[0].Signal.Data.GetProperty("children")[0].GetProperty("revision").GetInt64() ==
                    host.Store.Get(coordinator.Id).Revision,
                "The original completed Coordinator is collected through the same real dependency path into Main.");
            StartAndCapture();
            var resumedMainTask = executions["workflow:" + main.Id];
            await resumedMainTask.WaitAsync(stopping.Token);
            Check(!ReferenceEquals(mainTask, resumedMainTask) && host.Store.Get(main.Id).Status == WorkflowStatus.Completed &&
                scheduler.QueueMetrics().OwnerRunning == 0 && originalTasks.Count == 9 &&
                originalTasks.All(executionTask => executionTask.IsCompletedSuccessfully),
                "Main completes on its new actual executor after all nine original scheduling Tasks have settled.");
            Check(fixture.Active.IsEmpty && fixture.ActiveLeaseIds.IsEmpty &&
                fixture.Prepared.Count == 8 && fixture.Prepared.All(prepared => prepared.IsDisposed) &&
                fixture.DisposedLeaseIds.Count == 8 && fixture.Pool.AvailableCount == 6 &&
                fixture.Pool.Quarantined.Count == 1 && fixture.UnknownReleases == 0 &&
                fixture.GenerationCounts[main.Id] == 1 && fixture.GenerationCounts[coordinator.Id] == 2 &&
                fixture.ChildRunIds.All(id => fixture.GenerationCounts[id] == 1 &&
                    CerebralJson.Element(host.Store.Get(id)).GetRawText() == childBodies[id]) &&
                frozen.All(entry => host.Store.Get(entry.Key).Submission.SettingsSnapshot.GetRawText() == entry.Value) &&
                CerebralJson.Element(config.Get()).GetRawText() == settingsBefore &&
                !runtime.IsLoaded("baseline-model") && neverModel.Preparations == 0 && tools.Executions == 0,
                "The complete controlled loop preserves every accepted input and child, releases all eight preparations, and never reclaims Unknown or invokes a model/tool.");
        }
        catch (Exception error) { primary = error; }
        finally
        {
            fixture.ReleaseCoordinator.TrySetResult(); fixture.ReleaseMain.TrySetResult();
            fixture.ReleaseWorkers.TrySetResult(); fixture.ReleaseResumedCoordinator.TrySetResult();
            Cleanup(stopping.Cancel);
            // Partially throwing starts still publish Tasks. Join those same originals without
            // cancellation, outside all scheduler/store/pool gates, before disposing their owners.
            Cleanup(captureExecutions);
            foreach (var original in originalTasks)
            {
                try { await original.ConfigureAwait(false); }
                catch (Exception error) { cleanupFailures.Add(error); }
            }
            if (scheduler is not null) Cleanup(scheduler.Dispose);
            if (workflowOwner is not null)
                try { await workflowOwner.DisposeAsync(); } catch (Exception error) { cleanupFailures.Add(error); }
            if (runtimeOwner is not null)
                try { await runtimeOwner.DisposeAsync(); } catch (Exception error) { cleanupFailures.Add(error); }
            Cleanup(fixture.Pool.Complete);
            Cleanup(SqliteConnection.ClearAllPools);
            Cleanup(() =>
            {
                var resolved = Path.GetFullPath(root);
                if (!resolved.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Fixture cleanup escaped its private parent.");
                // Keep a failed owned fixture for diagnosis; successful fixtures leave no state.
                if (primary is null && cleanupFailures.Count == 0 && Directory.Exists(resolved))
                    Directory.Delete(resolved, recursive: true);
            });
        }
        if (primary is not null)
        {
            if (cleanupFailures.Count != 0)
                throw new AggregateException(new[] { primary }.Concat(cleanupFailures));
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        }
        if (cleanupFailures.Count != 0) throw new AggregateException(cleanupFailures);
        return checks;
    }

    private sealed class BaselinePoolFixture
    {
        internal const string CommandId = "pegasus.conversation:baseline-prepared";
        internal readonly LlamaSlotPool Pool = new(7);
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Active = new();
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Disposed = new();
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> GenerationCounts = new();
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ActiveLeaseIds = new();
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> DisposedLeaseIds = new();
        internal readonly System.Collections.Concurrent.ConcurrentBag<BaselinePrepared> Prepared = new();
        internal readonly TaskCompletionSource AllSixHeld = Gate(), MainQueued = Gate(), MainGranted = Gate(),
            CoordinatorDisposed = Gate(), ReleaseCoordinator = Gate(), ReleaseMain = Gate(), ReleaseWorkers = Gate(),
            ResumedCoordinatorHeld = Gate(), ReleaseResumedCoordinator = Gate(), ResumedCoordinatorDisposed = Gate();
        internal string MainRunId = "", CoordinatorRunId = "";
        internal string? InitialCoordinatorLeaseId, ResumedCoordinatorLeaseId,
            InitialCoordinatorEffectId, ResumedCoordinatorEffectId;
        internal System.Text.Json.JsonElement ResumedCoordinatorArguments = WorkflowContract.EmptyObject;
        internal string[] ChildRunIds = [];
        internal int UnknownReleases, CoordinatorSlot = -1;
        private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal async Task<WorkflowCommandResult> GenerateAsync(WorkflowCommandContext context, CancellationToken token)
        {
            var runId = context.RunId ?? throw new InvalidOperationException("Fixture generation requires its actual run ID.");
            var isMain = runId == MainRunId;
            var isCoordinator = runId == CoordinatorRunId;
            var invocation = GenerationCounts.AddOrUpdate(runId, 1, (_, previous) => previous + 1);
            var resumedCoordinator = isCoordinator && invocation == 2;
            if (invocation != 1 && !resumedCoordinator)
                throw new InvalidOperationException("The fixture must not replay any generation.");
            if (isMain) await AllSixHeld.Task.WaitAsync(token);
            Task<LlamaSlotPool.Lease> acquisition;
            using (WorkerInferencePriority.Enter(WorkerInferencePriority.ForSubmission(context.Submission)))
                acquisition = Pool.AcquireAsync(() => { }, token);
            if (isMain) MainQueued.TrySetResult();
            var lease = await acquisition;
            var prepared = new BaselinePrepared(this, runId, lease, resumedCoordinator,
                isMain ? ReleaseMain.Task : resumedCoordinator ? ReleaseResumedCoordinator.Task :
                isCoordinator ? ReleaseCoordinator.Task : ReleaseWorkers.Task);
            var cleanup = new WorkflowGenerationCleanup();
            return await cleanup.RunPreparedAsync(prepared, async () =>
            {
                // Bookkeeping is inside the actual preparation's cleanup owner, including
                // assertion failures before the first incomplete generation await.
                Prepared.Add(prepared);
                if (!Active.TryAdd(runId, lease.Id) || !ActiveLeaseIds.TryAdd(runId, lease.LeaseId))
                    throw new InvalidOperationException("Duplicate fixture generation.");
                if (isCoordinator && !resumedCoordinator)
                {
                    CoordinatorSlot = lease.Id;
                    InitialCoordinatorLeaseId = lease.LeaseId;
                    InitialCoordinatorEffectId = context.EffectId;
                }
                if (resumedCoordinator)
                {
                    ResumedCoordinatorLeaseId = lease.LeaseId;
                    ResumedCoordinatorEffectId = context.EffectId;
                    ResumedCoordinatorArguments = context.Arguments.Clone();
                    ResumedCoordinatorHeld.TrySetResult();
                }
                // Task starts do not order acquisitions: Main waits for all six exact held
                // leases before it can request the next usable managed slot.
                if (!isMain && !resumedCoordinator && Active.ContainsKey(CoordinatorRunId) &&
                    ChildRunIds.Length == 5 && ChildRunIds.All(Active.ContainsKey))
                    AllSixHeld.TrySetResult();
                if (isMain) MainGranted.TrySetResult();
                cleanup.GenerationStarting();
                var result = await prepared.GenerateAsync(null, token);
                return new WorkflowCommandResult(WorkflowEffectState.Succeeded, CerebralJson.Element(result));
            });
        }
    }

    private sealed class BaselinePrepared(BaselinePoolFixture fixture, string runId, LlamaSlotPool.Lease lease,
        bool resumedCoordinator, Task release) : Cerebral.Contracts.Models.IPreparedModelGeneration
    {
        private int disposed;
        internal bool IsDisposed => Volatile.Read(ref disposed) != 0;
        public Cerebral.Contracts.Models.PreparedModelMetadata Metadata { get; } =
            new("managed-fixture-instance", "managed-baseline-fixture", "1", "baseline-model", 1, 8192, 256,
                "Deterministic fixture budgets only, no physical KV allocation or inference.");
        public async Task<Cerebral.Contracts.Models.ModelGenerationResult> GenerateAsync(Action<string>? onText, CancellationToken token)
        {
            await release.WaitAsync(token);
            return new(Cerebral.Contracts.Models.ModelGenerationFinish.Stop, "Deterministic fixture result.", 1, 1);
        }
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return ValueTask.CompletedTask;
            lease.Dispose();
            fixture.Active.TryRemove(runId, out _); fixture.ActiveLeaseIds.TryRemove(runId, out _);
            fixture.Disposed.TryAdd(runId, 0); fixture.DisposedLeaseIds.TryAdd(lease.LeaseId, 0);
            if (runId == fixture.CoordinatorRunId)
                (resumedCoordinator ? fixture.ResumedCoordinatorDisposed : fixture.CoordinatorDisposed).TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BaselinePoolModule(BaselinePoolFixture fixture) : IWorkflowModule
    {
        public string Id => "pegasus.conversation";
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; } = [new BaselinePoolDefinition(fixture)];
        public IReadOnlyList<IWorkflowCommandHandler> Commands { get; } = [new BaselinePoolCommand(fixture)];
    }
    private sealed class BaselinePoolDefinition(BaselinePoolFixture fixture) : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } =
            new(ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                "Deterministic resource fixture only, no Conversation response quality or human-reply proof.",
                WorkflowContract.EmptyObject, []);
        public WorkflowStep Advance(WorkflowRun run)
        {
            if (run.Signal.Kind == WorkflowSignalKind.DependencyResults)
            {
                if (run.Id == fixture.CoordinatorRunId)
                    return new(CerebralJson.Element(new { resumed = true }),
                        new InvokeWorkflowCommand(BaselinePoolFixture.CommandId, 1, run.Signal.Data));
                return new(WorkflowContract.EmptyObject, new CompleteWorkflow(WorkflowContract.EmptyObject));
            }
            if (run.Id == fixture.CoordinatorRunId && run.State.TryGetProperty("resumed", out var resumed) &&
                resumed.GetBoolean() && run.Effect is { State: WorkflowEffectState.Succeeded })
                return new(run.State, new CompleteWorkflow(WorkflowContract.EmptyObject));
            if (run.Effect?.CommandId != BaselinePoolFixture.CommandId)
                return new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(BaselinePoolFixture.CommandId, 1, WorkflowContract.EmptyObject));
            if (run.Effect.State != WorkflowEffectState.Succeeded)
                throw new InvalidOperationException("Fixture generation was not confirmed.");
            if (run.Id == fixture.MainRunId)
                return new(WorkflowContract.EmptyObject, new WaitForWorkflowRuns([fixture.CoordinatorRunId]));
            if (run.Id == fixture.CoordinatorRunId)
                return new(WorkflowContract.EmptyObject, new WaitForWorkflowRuns(fixture.ChildRunIds));
            return new(WorkflowContract.EmptyObject, new CompleteWorkflow(WorkflowContract.EmptyObject));
        }
    }
    private sealed class BaselinePoolCommand(BaselinePoolFixture fixture) : IWorkflowCommandHandler
    {
        public WorkflowCommandDescriptor Descriptor { get; } = new(BaselinePoolFixture.CommandId, 1,
            "Deterministic managed prepared generation.", WorkflowContract.EmptyObject, WorkflowContract.EmptyObject,
            [], WorkflowReplayPolicy.Never, TimeoutSeconds: 15);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token) =>
            fixture.GenerateAsync(context, token);
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token) =>
            Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Unknown, Error: "Fixture never replays an unknown generation."));
    }
    private sealed class BaselineNeverModel : Cerebral.Contracts.Models.IModelRuntimeAdapter
    {
        internal int Preparations;
        public Cerebral.Contracts.Models.ModelAdapterDescriptor Descriptor { get; } =
            new("baseline-never-model", "1", ["text"]);
        public Task<Cerebral.Contracts.Models.IPreparedModelGeneration> PrepareAsync(
            Cerebral.Contracts.Models.ModelGenerationRequest request, CancellationToken token)
        {
            Preparations++;
            throw new InvalidOperationException("No real model adapter invocation permitted.");
        }
    }
    private sealed class BaselineNoTools : Cerebral.Core.IToolDispatcher
    {
        internal int Executions;
        public bool FullAccessActive => false;
        public Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ToolDescriptor>>([]);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        {
            Executions++;
            throw new InvalidOperationException("No semantic tools permitted in the baseline fixture.");
        }
    }


    private static async Task BoundedDiscoveryAsync(string parent, Action<bool, string> check)
    {
        var state = new StateStore(Path.Combine(parent, "paged-state"));
        var config = new Configuration(state);
        var settings = config.Get(); settings.MaxConcurrentJobs = 1; settings.QueueCapacity = 1000; config.Save(settings);
        var events = new EventHub();
        var package = new ServicePluginPackageBinding("pegasus.conversation", "1.0.0", true, []);
        await using var workflows = new WorkerWorkflows(state, config, events, [new CompleteOnlyModule()], [package]);
        await using var runtime = new ModelRuntime(state, config.Get, events);
        using var scheduler = new JobScheduler(state, config, new NoExecutor(), runtime, events,
            NullLogger<JobScheduler>.Instance, workflows);
        var profile = new AgentProfile { Id = "fixture-profile", Name = "Paging fixture", WorkerId = "local",
            ModelWorkerId = "local", ModelId = "fixture-model", ContextTokens = 4096, ResponseTokens = 256,
            AutomaticCompaction = false, FollowsModelBudgets = false, Capabilities = [] };
        System.Text.Json.JsonElement Frozen(AgentProfile accepted) =>
            WorkerExecutionSnapshot.Bounded(new WorkerExecutionSnapshot.Snapshot(WorkerExecutionSnapshot.Version, accepted, "", "",
                new WorkerExecutionSnapshot.ModelBinding(accepted.ModelId, Path.Combine(parent, "never-loaded.gguf"),
                    null, [], 4096, 1, 0, ModelWorkerId: accepted.ModelWorkerId,
                    ModelWorkerInstallationId: accepted.ModelWorkerId == "local" ? null : "fixture-remote-installation"),
                [], [], [], [], false, "fixture-routing", [package], []));
        state.Put("agent", profile.Id, profile);
        state.Put("model", profile.ModelId, new ModelRecord { Id = profile.ModelId,
            Path = Path.Combine(parent, "never-loaded.gguf"), ContextTokens = 4096, AutomaticContextSizing = false });
        var local = Frozen(profile);
        // Independent ordinary service roots are Normal priority; this paging regression
        // does not fabricate child lineage or bypass the real parent/child admission bound.
        for (var i = 0; i < 401; i++)
            workflows.Store.Submit(Submission("paged-worker-" + i, new(EventActorKind.Service, "cerebral.coordination")) with
                { SettingsSnapshot = local });
        var remote = CerebralJson.Read<AgentProfile>(CerebralJson.Element(profile));
        remote.Id = "fixture-remote-profile"; remote.ModelWorkerId = "fixture-remote";
        state.Put("agent", remote.Id, remote);
        // A normal user Main in an unowned conversation needs no fabricated collaboration attempt.
        workflows.Store.Submit(Submission("paged-main", new(EventActorKind.User, "fixture-owner")) with
            { ProfileId = remote.Id, SettingsSnapshot = Frozen(remote) });
        typeof(JobScheduler).GetProperty("resourcePauseState", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(scheduler, LocalResourceState.Paused);
        var start = typeof(JobScheduler).GetMethod("StartWorkflows", BindingFlags.NonPublic | BindingFlags.Instance)!;
        start.Invoke(scheduler, [CancellationToken.None]);
        var firstPassWaited = workflows.Store.Get("paged-main").Status == WorkflowStatus.Queued &&
            scheduler.QueueMetrics().OwnerRunning == 0;
        start.Invoke(scheduler, [CancellationToken.None]);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while ((workflows.Store.Get("paged-main").Status != WorkflowStatus.Completed ||
                scheduler.QueueMetrics().OwnerRunning != 0) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20);
        check(firstPassWaited && workflows.Store.Get("paged-main").Status == WorkflowStatus.Completed &&
            scheduler.QueueMetrics().OwnerRunning == 0 &&
            workflows.Store.Get("paged-worker-0").Status == WorkflowStatus.Queued &&
            workflows.Store.Get("paged-worker-400").Status == WorkflowStatus.Queued,
            "Actual bounded store/page dispatch rotates past401 ineligible local rows and completes later remote Main without extra executors or inference.");
    }

    private sealed class CompleteOnlyModule : IWorkflowModule
    {
        public string Id => "pegasus.conversation";
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; } = [new CompleteOnlyDefinition()];
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [];
    }
    private sealed class CompleteOnlyDefinition : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } =
            new(ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                "Deterministic completion only; no model or provider effect", WorkflowContract.EmptyObject, []);
        public WorkflowStep Advance(WorkflowRun run) =>
            new(WorkflowContract.EmptyObject, new CompleteWorkflow(WorkflowContract.EmptyObject));
    }

    private static WorkflowSubmission Submission(string id, EventActor caller) =>
        new(id, id, "fixture-profile", ConversationWorkflowModule.DefinitionId,
            ConversationWorkflowModule.DefinitionVersion, "synthetic", null, WorkflowContract.EmptyObject,
            WorkflowContract.EmptyObject, Caller: caller);
    private static WorkflowRun Run(WorkflowSubmission submission, int age) =>
        new() { Id = submission.RequestId, Submission = submission, CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(age) };
    private static Task<LlamaSlotPool.Lease> Acquire(LlamaSlotPool pool, InferencePriority priority)
    {
        using var scope = WorkerInferencePriority.Enter(priority);
        return pool.AcquireAsync(() => { }, default);
    }
    private sealed class NoExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("No runtime execution permitted in capacity fixtures.");
    }
}
