using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;

namespace Cerebral.Worker.Tests;

/// <summary>One fixed actual owned-host/Core/MCP/private SQLite progress scenario. Work outcomes
/// and lost replies are controlled fixtures, with no model, work subprocess or enrolled pipe.</summary>
public static class TaskProgressInterfaceChecks
{
    public static Task<int> RunWithFixtureAsync(string absoluteScratchParent, string exactCortexFixtureAssembly,
        string expectedCortexSha256,
        Func<JsonElement, Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task>? nativeObserver) =>
        TaskWorkflowInterfaceChecks.RunProgressWithFixtureAsync(absoluteScratchParent,
            exactCortexFixtureAssembly, expectedCortexSha256, nativeObserver);

    internal static async Task<int> RunSessionAsync(WorkerWorkflows host, WorkerWorkflowEffects effects, CommandDispatcher dispatcher, ToolDispatcher argumentDispatcher,
        TaskWorkflowInterfaceChecks.ControlledMcp transport, WorkflowRun coordinator, OwnedConversationContext owner,
        string mainConversationId, Func<string, JsonElement, CancellationToken, Task<JsonElement>> backend,
        Func<CerebralTaskCoordinate, Task<WorkflowCommandResult>> dispatchWorker,
        Func<string, WorkflowRun> completeWorker,
        Func<JsonElement, Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task>? nativeObserver)
    {
        var checks = 0;
        void Check(bool value, string message)
        { if (!value) throw new InvalidDataException("Task progress interface: " + message); checks++; }
        async Task<CommandResult> Call(string operation, object args) =>
            await dispatcher.ExecuteAsync(new(operation, CerebralJson.Element(args)));
        async Task<T> Ok<T>(string operation, object args)
        {
            var response = await Call(operation, args);
            if (!response.Success) throw new InvalidDataException(operation + ": " + response.Error);
            return CerebralJson.Read<T>(response.Data);
        }
        Task<CommandResult> Execute(CerebralTaskWorkflowRequest request) =>
            Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id, request });
        async Task<T> Action<T>(CerebralTaskWorkflowRequest request)
        {
            var response = await Execute(request);
            if (!response.Success) throw new InvalidDataException(request.Action + ": " + response.Error);
            return CerebralJson.Read<T>(response.Data);
        }
        Task<CerebralTaskWorkflowReceipt> Act(CerebralTaskWorkflowRequest request) => Action<CerebralTaskWorkflowReceipt>(request);
        const string space = TaskWorkflowInterfaceChecks.Space;
        const string project = "cerebral-workflow-interface";
        var planId = "progress-plan-" + Guid.NewGuid().ToString("N");
        CerebralTaskCoordinate New(string id) => new(space, "task", id, 0);
        CerebralTaskDefinition Definition(string kind, string? parent, long order, bool required = true) =>
            new(project, planId, owner.ConversationId, kind,
                "Controlled progress metadata only; no native execution or release proof.", parent, order, required);
        var planDefinition = Definition("plan", null, 0, required: false);
        var plan = (await Act(new("progress-create-plan", "create", New(planId), planDefinition,
            Title: "Progress fixture plan", Content: "Selected root anchors required work independently of its Required flag."))).Task;
        var first = (await Act(new("progress-create-first", "create", New("progress-work-a"), Definition("task", planId, 0),
            Title: "First required work", Content: "Controlled terminal evidence."))).Task;
        await Act(new("progress-create-second", "create", New("progress-work-b"), Definition("task", planId, 10),
            Title: "Second required work", Content: "Remains pending."));
        var optionalSection = (await Act(new("progress-create-section", "create", New("progress-optional-section"),
            Definition("section", planId, 20, required: false), Title: "Optional section", Content: "Its required child is optional for the selected plan."))).Task;
        await Act(new("progress-create-optional-child", "create", New("progress-optional-child"),
            Definition("task", optionalSection.RecordId, 0), Title: "Required within optional section", Content: "Excluded by the optional ancestor."));
        CerebralTaskCoordinate? filler = null;
        for (var index = 0; index < 9; index++)
        {
            var created = await Act(new("progress-create-filler-" + index, "create", New("progress-filler-" + index.ToString("D2")),
                Definition("task", planId, 100 + index, required: false), Title: "Optional metadata " + index,
                Content: "Real managed metadata to exercise actual admitted eight-row pagination."));
            filler ??= created.Task;
        }
        CerebralTaskWorkflowRequest Capture(string id, string label) => new(id, "captureCheckpoint", plan,
            Progress: new(Checkpoint: new("checkpoint", label)));
        var captureRequest = Capture("progress-before-work", "Before work");
        var before = await Action<CerebralTaskCheckpointCapture>(captureRequest);
        Check(before.Receipt is not null && before.Disposition == "appended" && before.OriginalAcknowledgmentEstablished &&
            before.Receipt.AnchorPlan == plan && before.Receipt.Record.RecordType == "knowledge" && before.Receipt.Record.Revision == 1,
            "real typed capture returns one exact immutable marker without claiming task completion");
        var baseline = before.Receipt!;
        var cacheQuery = new CerebralTaskCheckpointListRequest(coordinator.Id, plan);
        var originalCalls = transport.Calls;
        transport.BeforeListAsync = _ => throw new IOException("Provider must not be consulted during local receipt lookup or confirmed replay.");
        var replay = await Action<CerebralTaskCheckpointCapture>(captureRequest);
        var cached = await Ok<CerebralTaskCheckpointPage>("collaboration.workflow.checkpoints", cacheQuery);
        Check(replay == before && transport.Calls == originalCalls && transport.BeforeListAsync is not null &&
            cached.ReferenceCacheOnly && !cached.ServerHistoryComplete && cached.Items.Single().Selectable,
            "confirmed RID replay and label choices require no provider discovery, body read or RPC");
        transport.BeforeListAsync = null;

        transport.DropNextCommittedCapture = true;
        var lostRequest = Capture("progress-lost-reply", "Lost reply");
        Check(!(await Execute(lostRequest)).Success, "an actual committed capture with a dropped reply remains uncertain");
        originalCalls = transport.Calls;
        Check(!(await Execute(lostRequest)).Success && transport.Calls == originalCalls,
            "the original uncertain RID is never automatically replayed");

        // Deliberate same-identity plan amendment after the lost acknowledgment. Backend replay
        // of the original key must return its original marker before checking today's plan revision.
        plan = (await Act(new("progress-amend-plan", "configureWorkflow", plan, planDefinition))).Task;
        var reconcile = await Action<CerebralTaskCheckpointCapture>(new("progress-resolve-lost", "reconcileCheckpoint", plan,
            Note: "Inspect the original exact metadata outcome without establishing its lost acknowledgment.",
            Progress: new(OriginalCaptureRequestId: lostRequest.RequestId)));
        Check(reconcile.Disposition == "idempotent" && reconcile.Receipt is not null &&
            reconcile.Receipt.AnchorPlan.Revision < plan.Revision && !reconcile.OriginalAcknowledgmentEstablished &&
            reconcile.OriginalCaptureRequestId == lostRequest.RequestId,
            "reason-bearing same-key resolution returns the old committed marker after the current plan advances");
        var choices = await Ok<CerebralTaskCheckpointPage>("collaboration.workflow.checkpoints",
            new CerebralTaskCheckpointListRequest(coordinator.Id, plan));
        Check(choices.Items.Single(item => item.RequestId == lostRequest.RequestId) is
            { State: "recovery", Selectable: false, Receipt: null, OriginalAcknowledgmentEstablished: false } &&
            choices.Items.Single(item => item.RequestId == reconcile.RequestId).Selectable,
            "the original lost acknowledgment remains disabled history beside its confirmed reconciliation reference");

        var delegated = await dispatchWorker(first);
        Check(delegated.State == WorkflowEffectState.Succeeded, "real native ownership dispatch claims the required work before admission: " + delegated.Error);
        var workerId = delegated.Data!.Value.GetProperty("runIds")[0].GetString()!;
        var terminal = completeWorker(workerId);
        var submitted = await Act(new("progress-submit-first", "submit", terminal.Submission.AgentTaskBinding!.FullTask,
            TargetRunId: workerId, ExpectedTargetRunRevision: terminal.Revision));
        var exact = await Ok<CerebralTaskRead>("collaboration.workflow.read", new { coordinatorRunId = coordinator.Id, task = submitted.Task });
        var accepted = await Act(new("progress-accept-first", "reviewAccept", submitted.Task,
            TargetRunId: workerId, ExpectedTargetRunRevision: terminal.Revision, Note: "Inspect exact controlled terminal metadata.",
            VerifiedEvidenceIds: exact.Item.Evidence.Select(item => item.EvidenceId).ToArray()));
        Check(accepted.Accepted, "actual Coordinator exact-attempt review establishes one accepted work task");

        // Exercise the actual private argument path with an ACTUALLY issued opaque read scope.
        // Require is repeatable; dispatch consumption still happens exactly once in the transport.
        var pureArgumentChecks = 0;
        transport.ProgressReadPreflight = captured =>
        {
            var method = typeof(ToolDispatcher).GetMethod("CortexArguments", BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, types: [typeof(JsonElement), typeof(JsonElement), typeof(string), typeof(ToolExecutionContext)], modifiers: null)
                ?? throw new MissingMethodException("The exact pure Cortex argument method changed.");
            var descriptor = transport.Descriptors.Single(item => item.Name == "mcp.cortex.cortex_task");
            for (var repeat = 0; repeat < 2; repeat++)
            {
                JsonElement normalized;
                try
                {
                    normalized = (JsonElement)method.Invoke(argumentDispatcher,
                        [captured.Args, descriptor.InputSchema, captured.Tool, captured.Context])!;
                }
                catch (TargetInvocationException error) when (error.InnerException is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                    throw;
                }
                Check(JsonElement.DeepEquals(normalized, captured.Args) && !normalized.TryGetProperty("taskId", out _),
                    "actual scoped progress argument normalization preserves the full original payload without injecting session taskId");
                pureArgumentChecks++;
            }
        };
        Task<CerebralTaskProgressResult> Compare(CerebralTaskProgressReadRequest request) =>
            Ok<CerebralTaskProgressResult>("collaboration.workflow.progress", request);
        CerebralTaskProgressReadRequest Query(string? after = null, string? cursor = null) =>
            new(coordinator.Id, plan, baseline.Record, 32, after, cursor, before.RequestId);
        var report = await Compare(Query());
        Check(pureArgumentChecks == 2 && report is { SnapshotComplete: true, FinalPage: false, BaselineValidatedForComparison: true, Limit: 8 } &&
            report.NextAfterTaskId is not null && report.Items.Count == 8 && Query().Limit == 32,
            "requested upper bound32 selects the actually admitted eight-row page before immutable dispatch");
        Check(!(await Call("collaboration.workflow.progress", Query() with { Limit = 33 })).Success,
            "an invalid requested upper bound is rejected, never silently clamped");
        var taskPage = await Ok<CerebralTaskPage>("collaboration.workflow.tasks",
            new { coordinatorRunId = coordinator.Id, @namespace = space, limit = 32 });
        Check(taskPage.Limit == 8 && taskPage.Items.Count == 8 && taskPage.NextAfterTaskId is not null,
            "owned task-list reads reuse the same accepted eight-row policy and return the actual limit");
        Check(report.Summary?.CurrentRequired is { WorkTasks: 2, AcceptedWorkTasks: 1, Sections: 0, PlanAccepted: false } &&
            report.Summary.BeforeRequired is { WorkTasks: 2, AcceptedWorkTasks: 0 } &&
            report.Summary.Current.Sum(item => item.Count) > report.Limit,
            "authoritative required work excludes optional ancestors, optional filler and structural records");
        var seen = report.Items.Select(item => item.TaskId).ToHashSet(StringComparer.Ordinal);
        var continuation = report;
        var pages = 1;
        while (continuation.NextAfterTaskId is not null)
        {
            if (++pages > 512) throw new InvalidDataException("The bounded progress chain did not terminate.");
            var previous = continuation.Items.Last().TaskId;
            continuation = await Compare(Query(continuation.NextAfterTaskId, continuation.SnapshotCursor));
            Check(continuation.Limit == 8 && continuation.Items.Count is > 0 and <= 8 &&
                continuation.SnapshotCursor == report.SnapshotCursor &&
                continuation.CurrentSnapshotRevisionCount == report.CurrentSnapshotRevisionCount &&
                JsonElement.DeepEquals(CerebralJson.Element(continuation.Baseline), CerebralJson.Element(report.Baseline)) &&
                JsonElement.DeepEquals(CerebralJson.Element(continuation.Summary), CerebralJson.Element(report.Summary)) &&
                string.CompareOrdinal(previous, continuation.Items[0].TaskId) < 0 &&
                continuation.Items.All(item => seen.Add(item.TaskId)),
                "paired raw task/snapshot cursors deliver ordered disjoint rows with the same baseline and summary");
        }
        Check(continuation.FinalPage && pages > 1 && seen.Count == report.Summary!.Current.Sum(item => item.Count),
            "the complete actual eight-row page chain delivers every selected-plan row exactly once");

        transport.ChangeNextProgressReply = raw =>
        {
            var node = JsonNode.Parse(raw.GetRawText())!.AsObject();
            node["structuredContent"]!["progress"]!["summary"]!["currentRequired"] = new JsonObject();
            return CerebralJson.Element(node);
        };
        Check(!(await Call("collaboration.workflow.progress", Query())).Success,
            "a present empty required-count projection is malformed, never fabricated zero work");
        Check(!(await Call("collaboration.workflow.progress", Query() with
            { Baseline = baseline.Record with { Namespace = "project.foreign" } })).Success,
            "a selected checkpoint cannot be compared outside its actual owner namespace");

        var readOperations = new HashSet<string>(StringComparer.Ordinal) { "sdk.discover", "collaboration.workflow.instances",
            "collaboration.workflow.tasks", "collaboration.workflow.read", "collaboration.workflow.checkpoints", "collaboration.workflow.progress" };
        // This same read-only closure remains live until the private Cortex session is disposed.
        async Task<JsonElement> NativeRead(string operation, JsonElement arguments, CancellationToken token)
        {
            if (!readOperations.Contains(operation)) throw new UnauthorizedAccessException("The native observer has no mutation callback.");
            var response = await dispatcher.ExecuteAsync(new(operation, arguments.Clone()), token);
            return CerebralJson.Element(response);
        }
        Task Observe(string stage, string disposition, bool next) => nativeObserver is null ? Task.CompletedTask :
            nativeObserver(CerebralJson.Element(new { schemaVersion = 1, stage, mainConversationId, coordinatorRunId = coordinator.Id,
                plan, expectedConfirmedRequestId = before.RequestId, expectedConfirmedLabel = "Before work",
                expectedUncertainRequestId = lostRequest.RequestId, expectedUncertainLabel = "Lost reply",
                expectedNextPage = next, expectedDisposition = disposition,
                expectedWorkTasks = 2, expectedAcceptedWorkTasks = 1, expectedPlanAccepted = false }), NativeRead);
        await Observe("ready", "progress", true);
        await Act(new("progress-stale-filler", "configureWorkflow", filler!,
            Definition("task", planId, 100, required: false)));
        var stale = await Compare(Query(report.NextAfterTaskId, report.SnapshotCursor));
        Check(stale.Disposition == "stale-revision" && stale.Summary is null && stale.Items.Count == 0 &&
            stale.NextAfterTaskId is null && !stale.BaselineValidatedForComparison,
            "actual namespace snapshot drift returns no accumulated report or retry");
        await Observe("stale", "stale-revision", false);

        // A separate native saved capture in this SAME session exercises the private witness.
        // Its actual effect remains Unknown even after explicit metadata-only reconciliation.
        var nativeRequest = Capture("progress-native-lost", "Native lost reply");
        var nativeHandler = effects.Commands.Single(item => item.Descriptor.Id == WorkerWorkflowEffects.TaskWorkflowCommand &&
            item.Descriptor.Version == 1);
        var current = host.Store.TryClaim(coordinator.Id)!;
        var nativeArgs = CerebralJson.Element(nativeRequest);
        current = host.Store.ApplyStep(current.Id, current.Revision,
            new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(nativeHandler.Descriptor.Id, 1, nativeArgs)), nativeHandler.Descriptor);
        current = host.Store.DispatchEffect(current.Id, current.Revision);
        transport.DropNextCommittedCapture = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var nativeResult = await nativeHandler.ExecuteAsync(new(current.Effect!.Id, current.Submission, nativeArgs) { RunId = current.Id }, default);
        clock.Stop();
        current = host.Store.CompleteEffect(current.Id, current.Effect.Id, nativeResult, clock.ElapsedMilliseconds);
        Check(nativeResult.State == WorkflowEffectState.Unknown && current.Effect?.State == WorkflowEffectState.Unknown,
            "actual saved native capture retains Unknown after the controlled committed reply loss");
        originalCalls = transport.Calls;
        var originalMutationDispatches = transport.MutationDispatchCalls;
        var refusedFreshCapture = await Execute(Capture("progress-unknown-fresh", "Must refuse"));
        var lastRefusalCall = transport.Last;
        var lastRefusalAction = lastRefusalCall is not null && lastRefusalCall.Args.TryGetProperty("action", out var action)
            ? action.GetString() : null;
        var refusalError = refusedFreshCapture.Error ?? "";
        Check(!refusedFreshCapture.Success && transport.MutationDispatchCalls == originalMutationDispatches &&
            host.Store.Get(coordinator.Id).Effect?.State == WorkflowEffectState.Unknown,
            "an unrelated fresh capture cannot borrow the exact capture-reconciliation exemption; success=" +
            refusedFreshCapture.Success + "; error=" + refusalError[..Math.Min(512, refusalError.Length)] +
            "; effect=" + host.Store.Get(coordinator.Id).Effect?.State +
            "; providerCallDelta=" + (transport.Calls - originalCalls) +
            "; mutationDispatchDelta=" + (transport.MutationDispatchCalls - originalMutationDispatches) +
            "; lastTool=" + lastRefusalCall?.Tool + "; lastAction=" + lastRefusalAction);
        var nativeResolved = await Action<CerebralTaskCheckpointCapture>(new("progress-native-resolve", "reconcileCheckpoint", plan,
            Note: "Resolve only the original captured metadata, preserving native effect uncertainty.",
            Progress: new(OriginalCaptureRequestId: nativeRequest.RequestId)));
        Check(nativeResolved.Disposition == "idempotent" && !nativeResolved.OriginalAcknowledgmentEstablished &&
            host.Store.Get(coordinator.Id).Effect?.State == WorkflowEffectState.Unknown,
            "host-issued exact witness resolves metadata without replaying or clearing the original native effect");

        var fault = await backend("fixture.removeHistoricalTaskMetadata", CerebralJson.Element(new
            { @namespace = space, baseline = baseline.Record, task = first }), default);
        Check(fault.GetProperty("fixtureOnly").GetBoolean() && fault.GetProperty("affected").GetInt32() == 1,
            "fixed bridge removes only one admitted historical work-task metadata revision, never current heads");
        var unavailable = await Compare(Query());
        Check(unavailable is { Disposition: "progress-unavailable", SnapshotComplete: false, Summary: null, FinalPage: false } &&
            unavailable.Items.Count == 0 && unavailable.Missing.Contains(first) && unavailable.NextAfterTaskId is null,
            "actual backend missing history reports unavailable, not zero progress or a current-head fallback");
        await Observe("unavailable", "progress-unavailable", false);
        return checks;
    }
}
