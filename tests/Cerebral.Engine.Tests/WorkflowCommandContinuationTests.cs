using System.Text.Json;
using System.Reflection;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Tests;

/// <summary>Real journal and registered executor with synthetic in-process handlers.
/// No Worker package, model, native provider, or installed service is exercised.</summary>
public static class WorkflowCommandContinuationTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);
    private static readonly string ClientSha = new('c', 64);

    public static async Task<int> RunAsync(string root)
    {
        var checks = 0;
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Continuation fixture: " + description);
            checks++;
        }
        var path = Path.Combine(root, "continuation.db");
        var journal = new EventJournal(path);
        var store = new WorkflowStore(journal);
        var goal = new Resumable("fixture:goal", store);
        var planning = new Resumable("fixture:planning", store);
        var leaf = new Leaf(store);
        var definition = new Definition(goal);
        var parentDefinition = new ParentDefinition();
        var host = new Admission(store, goal, planning, leaf);
        var registry = new WorkflowRegistry([new Module(definition, parentDefinition, goal, planning, leaf)]);
        var runtime = new WorkflowRuntime(store, registry) { CommandContinuationHost = host };

        var submission = new WorkflowSubmission("continuation.root", "continuation.chat", "lead",
            definition.Descriptor.Id, definition.Descriptor.Version,
            "Perform the synthetic registered continuation.", null,
            J(new { }), J(new { }), StepLimit: 12)
        { ActiveTimeLimitSeconds = 600 };
        var original = store.Submit(submission);
        Check(original.ContinuationFrames is null && original.ContinuationAccounting is null &&
            original.PendingContinuationTarget is null,
            "ordinary accepted source omits all optional continuation state");
        WorkflowRun current = original;
        for (var attempt = 0; attempt < 10 && !current.IsTerminal; attempt++)
            current = await runtime.RunAsync(original.Id).ConfigureAwait(false);
        Check(current.Status == WorkflowStatus.Completed && current.Result is not null,
            "two registered nested commands and both exact resumes complete the original definition");
        Check(goal.StartCalls == 1 && goal.ResumeCalls == 1 && goal.ExecuteCalls == 0 &&
            planning.StartCalls == 1 && planning.ResumeCalls == 1 && planning.ExecuteCalls == 0 &&
            leaf.ExecuteCalls == 1,
            "the existing executor entered each registered Start once and never replayed Execute");
        Check((current.HostCommands?.Count ?? 0) == 2 &&
            current.HostCommands!.Select(x => x.RequestId).Distinct(StringComparer.Ordinal).Count() == 2 &&
            current.HostCommands.All(x => x.Outcome == WorkflowEffectState.Succeeded &&
                x.DependentSource is not null),
            "both actual nested effects retained their distinct original intent and result");
        Check(current.ContinuationFrames is null && current.ContinuationAccounting is null &&
            current.ActiveMilliseconds is > 0 and < 600_000,
            "the single original root reservation settled once after both descendants");
        Check(goal.LastStartEffectId != planning.LastStartEffectId &&
            planning.LastStartEffectId != leaf.LastEffectId,
            "each registered target used its own real effect identity");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite }.ToString()))
        using (var version = connection.CreateCommand())
        {
            connection.Open();
            version.CommandText = "PRAGMA user_version;";
            Check(Convert.ToInt32(version.ExecuteScalar()) == 13,
                "the first original binding made the journal format 13");
        }

        var refusedSource = store.Submit(submission with { RequestId = "prepared-refusal.root",
            ConversationId = "prepared-refusal.chat" });
        var planningStartsBeforeRefusal = planning.StartCalls;
        host.RejectPreparedDispatchRunId = refusedSource.Id;
        refusedSource = await runtime.RunAsync(refusedSource.Id).ConfigureAwait(false);
        var refusedEntry = refusedSource.HostCommands?.SingleOrDefault();
        Check(refusedSource.Status == WorkflowStatus.Failed &&
            refusedSource.Result is not null &&
            refusedSource.PendingContinuationTarget is null &&
            refusedEntry is not null &&
            refusedEntry.DependentSource?.EffectId is { } originalEffectId &&
            refusedEntry.Outcome == WorkflowEffectState.RejectedBeforeDispatch &&
            store.GetEffectResult(refusedSource.Id, refusedEntry.EffectId).State ==
                WorkflowEffectState.RejectedBeforeDispatch &&
            store.GetEffectResult(refusedSource.Id, originalEffectId).State ==
                WorkflowEffectState.Failed &&
            planning.StartCalls == planningStartsBeforeRefusal,
            "an unchanged pure admission refusal returns promptly, retains the exact child refusal and unsuccessful original result, and never enters the child handler");
        host.RejectPreparedDispatchRunId = null;

        var childIds = Enumerable.Range(1, 5).Select(number => "parallel.worker" + number).ToArray();
        var parent = store.Submit(new WorkflowSubmission("parallel.parent", "parallel.chat",
            "coordinator", parentDefinition.Descriptor.Id, parentDefinition.Descriptor.Version,
            "Wait for the five real child runs.", null, J(new { childIds }), J(new { }),
            StepLimit: 12) { ActiveTimeLimitSeconds = 600 });
        var workers = childIds.Select(id => store.Submit(new WorkflowSubmission(id,
            id + ".chat", "worker", definition.Descriptor.Id, definition.Descriptor.Version,
            "Complete one assigned synthetic operation.", null, J(new { }), J(new { }),
            StepLimit: 12, Caller: new(Cerebral.Contracts.EventActorKind.Service,
                "cerebral.coordination")) { ParentRunId = parent.Id,
                ActiveTimeLimitSeconds = 600 })).ToArray();
        parent = await runtime.RunAsync(parent.Id).ConfigureAwait(false);
        Check(parent.Status == WorkflowStatus.Waiting &&
            parent.WaitingForRunIds.SequenceEqual(childIds),
            "the real coordinator retained its entire five-worker child barrier");
        var firstWorker = await runtime.RunAsync(workers[0].Id).ConfigureAwait(false);
        Check(firstWorker.Status == WorkflowStatus.Waiting &&
            store.Get(parent.Id).PendingContinuationTarget is not null,
            "the first genuine worker yielded an actual registered parent target");
        parent = await runtime.RunAsync(parent.Id).ConfigureAwait(false);
        for (var attempt = 0; attempt < 5 && !firstWorker.IsTerminal; attempt++)
            firstWorker = await runtime.RunAsync(firstWorker.Id).ConfigureAwait(false);
        Check(firstWorker.Status == WorkflowStatus.Completed &&
            store.Get(parent.Id).WaitingForRunIds.SequenceEqual(childIds),
            "the first worker finished while its real parent still retained all five children");
        var secondWorker = await runtime.RunAsync(workers[1].Id).ConfigureAwait(false);
        Check(secondWorker.Status == WorkflowStatus.Waiting &&
            store.Get(parent.Id).PendingContinuationTarget is not null,
            "a terminal sibling does not block the new route's second worker admission");
        foreach (var worker in workers.Skip(2))
        {
            var held = await runtime.RunAsync(worker.Id).ConfigureAwait(false);
            Check(held.Status == WorkflowStatus.Waiting &&
                held.ContinuationFrames?.LastOrDefault()?.Phase ==
                    WorkflowCommandFramePhase.HeldForParent,
                "a busy real coordinator retains one bounded canonical waiter without a fake target");
        }
        Check(store.Get(parent.Id).ContinuationWaiters?.Count == 3,
            "three later workers are durably queued on the same real parent barrier");
        parent = await runtime.RunAsync(parent.Id).ConfigureAwait(false);
        foreach (var worker in workers.Skip(1))
        {
            var outcome = store.Get(worker.Id);
            for (var attempt = 0; attempt < 6 && !outcome.IsTerminal; attempt++)
                outcome = await runtime.RunAsync(worker.Id).ConfigureAwait(false);
            Check(outcome.Status == WorkflowStatus.Completed,
                "each queued worker received only its own original parent receipt");
        }
        Check(leaf.ExecuteCalls == 6 &&
            store.Get(parent.Id).ContinuationWaiters is null &&
            store.Get(parent.Id).WaitingForRunIds.SequenceEqual(childIds),
            "all five real parent effects ran once and preserved the whole child barrier");
        _ = store.ResumeCompletedDependencies();
        parent = await runtime.RunAsync(parent.Id).ConfigureAwait(false);
        Check(parent.Status == WorkflowStatus.Completed,
            "the original parent definition continued only after every real worker completed");

        goal.ReturnUnknownOnResume = true;
        var uncertain = store.Submit(submission with { RequestId = "phase-unknown.root",
            ConversationId = "phase-unknown.chat" });
        uncertain = await runtime.RunAsync(uncertain.Id).ConfigureAwait(false);
        Check(uncertain.Status == WorkflowStatus.Waiting &&
            uncertain.Effect?.State == WorkflowEffectState.Unknown &&
            uncertain.ContinuationFrames?.LastOrDefault()?.Phase == WorkflowCommandFramePhase.Resuming &&
            uncertain.ContinuationAccounting?.SpentMilliseconds >= 1000,
            "an uncertain Resume retains its original effect and consumes the saved phase floor");
        var startBeforeReconcile = goal.StartCalls;
        var resumeBeforeReconcile = goal.ResumeCalls;
        uncertain = await runtime.ReconcileAsync(uncertain.Id).ConfigureAwait(false);
        Check(uncertain.Status == WorkflowStatus.Queued &&
            goal.PhaseReconcileCalls == 1 && goal.StartCalls == startBeforeReconcile &&
            goal.ResumeCalls == resumeBeforeReconcile &&
            uncertain.ActiveMilliseconds >= 1000,
            "phase-aware original-instance receipt lookup confirms Resume without Start replay or budget refill");
        uncertain = await runtime.RunAsync(uncertain.Id).ConfigureAwait(false);
        Check(uncertain.Status == WorkflowStatus.Completed,
            "the original definition consumes only the confirmed outer effect result");

        // The real Runtime above establishes handler entry. The exact internal transaction
        // below isolates a lost commit reply: it reuses one already dispatched source snapshot.
        var frozenSource = store.Submit(submission with { RequestId = "replay.root",
            ConversationId = "replay.chat" });
        frozenSource = store.TryClaim(frozenSource.Id)!;
        frozenSource = store.ApplyStep(frozenSource.Id, frozenSource.Revision,
            new WorkflowStep(J(new { phase = "running" }),
                new InvokeWorkflowCommand(goal.Descriptor.Id, goal.Descriptor.Version, J(new { }))),
            goal.Descriptor);
        var dispatch = typeof(WorkflowStore).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(method => method.Name == "DispatchResumableEffect");
        var packet = new WorkflowCommandOriginalBinding("fixture.loaded", 1,
            J(new { source = frozenSource.Id }));
        frozenSource = (WorkflowRun)dispatch.Invoke(store, [frozenSource.Id,
            frozenSource.Revision, 500_000, null, packet,
            new Func<WorkflowRun, bool>(_ => true), null])!;
        var replayYield = new WorkflowCommandYield("fixture.child", 1,
            J(new { source = goal.Descriptor.Id }), J(new { source = goal.Descriptor.Id }),
            1000, 100);
        var replayIdentity = host.ValidateOriginal(frozenSource, goal.Descriptor, replayYield, 1);
        var replayAdmission = host.PrepareAsync(frozenSource, goal.Descriptor,
            replayYield, replayIdentity, CancellationToken.None).Result;
        var commit = typeof(WorkflowStore).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(method => method.Name == "CommitContinuationYield");
        object?[] CommitArgs(WorkflowCommandYield value) => [frozenSource.Id,
            frozenSource.Revision, frozenSource.Effect!.Id, 1, value, 1L,
            replayIdentity, replayAdmission, planning.Descriptor,
            new Func<WorkflowRun, WorkflowRun, WorkflowContinuationAdmission, string, bool>(
                (source, target, captured, sha) =>
                    host.MatchesAdmissionStamp(source, target, captured, sha))];
        var once = (WorkflowRun)commit.Invoke(store, CommitArgs(replayYield))!;
        var replayed = (WorkflowRun)commit.Invoke(store, CommitArgs(replayYield))!;
        Check(once.Revision == replayed.Revision && once.Steps == replayed.Steps &&
            (once.HostCommands?.Count ?? 0) == 1 &&
            replayed.HostCommands![0].RequestId == once.HostCommands![0].RequestId,
            "same frozen source decision reloads its original indexed target after lost ACK");
        var divergent = false;
        try { _ = commit.Invoke(store, CommitArgs(replayYield with
            { State = J(new { source = "changed" }) })); }
        catch (TargetInvocationException error) when (error.InnerException is WorkflowConflictException)
        { divergent = true; }
        Check(divergent && store.Get(frozenSource.Id).Revision == once.Revision &&
            store.Get(frozenSource.Id).HostCommands?.Count == 1,
            "a changed whole yielded decision cannot borrow the consumed original intent");
        return checks;
    }

    private sealed class Definition(Resumable goal) : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new("fixture:root", "1",
            "Synthetic nested source", J(new { type = "object" }), []);
        public WorkflowStep Advance(WorkflowRun snapshot)
        {
            if (snapshot.Signal.Kind == WorkflowSignalKind.Start)
                return new(J(new { phase = "running" }),
                    new InvokeWorkflowCommand(goal.Descriptor.Id, goal.Descriptor.Version, J(new { })));
            var result = snapshot.Signal.Data.Deserialize<WorkflowCommandResult>(Web) ??
                throw new InvalidDataException("The actual original result is missing.");
            return new(J(new { phase = "done" }),
                new CompleteWorkflow(J(new { success = result.State == WorkflowEffectState.Succeeded }),
                    result.State == WorkflowEffectState.Succeeded));
        }
    }

    private sealed class ParentDefinition : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new("fixture:parent", "1",
            "Synthetic real child barrier", J(new { type = "object" }), []);
        public WorkflowStep Advance(WorkflowRun snapshot)
        {
            if (snapshot.Signal.Kind == WorkflowSignalKind.Start)
            {
                var ids = snapshot.Submission.Input.GetProperty("childIds").EnumerateArray()
                    .Select(value => value.GetString()!).ToArray();
                return new(J(new { phase = "children" }), new WaitForWorkflowRuns(ids));
            }
            if (snapshot.Signal.Kind == WorkflowSignalKind.DependencyResults)
                return new(J(new { phase = "done" }), new CompleteWorkflow(J(new { done = true })));
            throw new InvalidDataException("The real parent received no child result.");
        }
    }

    private sealed class Resumable(string id, WorkflowStore store)
        : IWorkflowResumablePhaseReconciliationHandler
    {
        public int StartCalls { get; private set; }
        public int ResumeCalls { get; private set; }
        public int ExecuteCalls { get; private set; }
        public int PhaseReconcileCalls { get; private set; }
        public bool ReturnUnknownOnResume { get; set; }
        public string? LastStartEffectId { get; private set; }
        public WorkflowCommandDescriptor Descriptor { get; } = new(id, 1,
            "Synthetic resumable source", J(new { type = "object" }),
            J(new { type = "object" }), [], TimeoutSeconds: 600);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
            CancellationToken cancellationToken)
        {
            ExecuteCalls++;
            throw new InvalidOperationException("A resumable source must use its opted-in Start phase.");
        }
        public ValueTask<WorkflowCommandTurn> StartAsync(WorkflowCommandContext context,
            CancellationToken token)
        {
            StartCalls++;
            LastStartEffectId = context.EffectId;
            var actual = store.Get(context.RunId!);
            if (actual.Effect?.Id != context.EffectId ||
                actual.Effect.State != WorkflowEffectState.Dispatched ||
                actual.Effect.ContinuationBinding is null)
                throw new InvalidDataException("The original binding was not retained before Start.");
            return ValueTask.FromResult<WorkflowCommandTurn>(new WorkflowCommandYield(
                "fixture.child", 1, J(new { source = id }), J(new { source = id }),
                ResumeMaximumMilliseconds: 1000, RecoveryMaximumMilliseconds: 100));
        }
        public ValueTask<WorkflowCommandTurn> ResumeAsync(WorkflowCommandResumeContext context,
            CancellationToken token)
        {
            ResumeCalls++;
            if (context.Child is WorkflowContinuationAccepted
                { Observation.Outcome: WorkflowEffectState.RejectedBeforeDispatch } &&
                context.Turn == 2)
                return ValueTask.FromResult<WorkflowCommandTurn>(new WorkflowCommandCompleted(
                    new WorkflowCommandResult(WorkflowEffectState.Failed,
                        J(new { refused = true }),
                        Error: "The original child was refused before dispatch.")));
            if (context.Child is not WorkflowContinuationAccepted
                { Observation.Outcome: WorkflowEffectState.Succeeded } ||
                context.Turn != 2)
                throw new InvalidDataException("Resume did not receive the actual original child receipt.");
            if (ReturnUnknownOnResume)
            {
                ReturnUnknownOnResume = false;
                return ValueTask.FromResult<WorkflowCommandTurn>(new WorkflowCommandCompleted(
                    new WorkflowCommandResult(WorkflowEffectState.Unknown,
                        Error: "The exact Resume phase requires original-instance receipt lookup.")));
            }
            return ValueTask.FromResult<WorkflowCommandTurn>(new WorkflowCommandCompleted(
                new WorkflowCommandResult(WorkflowEffectState.Succeeded, J(new { resumed = id }))));
        }
        public ValueTask<WorkflowCommandResult> ReconcilePhaseAsync(
            WorkflowCommandPhaseReconciliationContext context, CancellationToken token)
        {
            PhaseReconcileCalls++;
            if (context.Turn != 2 || context.Resume?.Turn != 2 ||
                context.Resume.Child is not WorkflowContinuationAccepted)
                throw new InvalidDataException("The original uncertain Resume phase was not retained.");
            return ValueTask.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                J(new { recovered = id })));
        }
    }

    private sealed class Leaf(WorkflowStore store) : IWorkflowCommandHandler
    {
        public int ExecuteCalls { get; private set; }
        public string? LastEffectId { get; private set; }
        public WorkflowCommandDescriptor Descriptor { get; } = new("fixture:leaf", 1,
            "Synthetic final target", J(new { type = "object" }),
            J(new { type = "object" }), [], TimeoutSeconds: 120);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
            CancellationToken cancellationToken)
        {
            ExecuteCalls++;
            LastEffectId = context.EffectId;
            var actual = store.Get(context.RunId!);
            if (actual.Effect?.Id != context.EffectId ||
                actual.Effect.State != WorkflowEffectState.Dispatched)
                throw new InvalidDataException("The nested target did not enter through the registered executor.");
            return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                J(new { leaf = context.EffectId })));
        }
    }

    private sealed class Admission(WorkflowStore store, Resumable goal, Resumable planning, Leaf leaf)
        : IWorkflowCommandContinuationHost
    {
        private const string Scope = "fixture.continuation";
        private const string Origin = "fixture.consumer";
        public string? RejectPreparedDispatchRunId { get; set; }
        public WorkflowCommandOriginalBindingCapture CaptureOriginalBinding(WorkflowRun source,
            IWorkflowCommandHandler actualHandler, WorkflowCommandDescriptor frozenDescriptor) =>
            new(new("fixture.loaded", 1, J(new { runId = source.Id,
                effectId = source.Effect!.Id, commandId = frozenDescriptor.Id,
                frozenDescriptor.Version })), "fixture.original");
        public bool MatchesOriginalBindingStamp(WorkflowRun current,
            IWorkflowCommandHandler actualHandler, WorkflowCommandOriginalBinding frozen,
            string capturedStamp) => capturedStamp == "fixture.original" &&
            current.Effect?.CommandId == actualHandler.Descriptor.Id;
        public IDisposable BeginCommandTurn(WorkflowRun source,
            IWorkflowCommandHandler actualHandler, int turn, bool resume) => new Noop();
        public IDisposable BeginOriginalSourceReconciliation(WorkflowRun source,
            WorkflowCommandFrame? originalFrame,
            IWorkflowCommandHandler actualFrozenHandler) => new Noop();
        public IDisposable BeginOriginalTargetReconciliation(WorkflowRun source,
            WorkflowRun target, WorkflowCommandFrame frame,
            IWorkflowCommandHandler actualFrozenTargetHandler) => new Noop();
        public WorkflowCommandPreparationIdentity ValidateOriginal(WorkflowRun source,
            WorkflowCommandDescriptor descriptor, WorkflowCommandYield frozenYield, int turn)
        {
            if (frozenYield.PreparationKind != "fixture.child" ||
                frozenYield.PreparationVersion != 1 || source.Effect?.CommandId != descriptor.Id)
                throw new UnauthorizedAccessException("The synthetic source turn changed.");
            return new(Scope, source.Id + "." + source.Effect.Id + "." + turn,
                ClientSha, Origin);
        }
        public ValueTask<WorkflowContinuationAdmission> PrepareAsync(WorkflowRun source,
            WorkflowCommandDescriptor descriptor, WorkflowCommandYield frozenYield,
            WorkflowCommandPreparationIdentity identity, CancellationToken token)
        {
            var target = descriptor.Id == goal.Descriptor.Id
                ? planning.Descriptor : leaf.Descriptor;
            var parentId = descriptor.Id == planning.Descriptor.Id
                ? source.Submission.ParentRunId : null;
            var targetRun = parentId is null ? source : store.Get(parentId);
            return ValueTask.FromResult(new WorkflowContinuationAdmission(
                parentId is null ? WorkflowContinuationRoute.SameRun : WorkflowContinuationRoute.ParentHost,
                new(identity.OriginScope, identity.IntentKey, identity.ClientIntentSha256,
                    targetRun.Id, targetRun.Revision, identity.Origin,
                    target.Id, target.Version, J(new { })), "fixture.admitted"));
        }
        public ValueTask<WorkflowContinuationAdmission> PrepareQueuedParentAsync(WorkflowRun source,
            WorkflowRun parent, WorkflowCommandFrame frame, CancellationToken token)
        {
            var identity = frame.Identity ?? throw new InvalidDataException("A held fixture turn needs its original intent.");
            return ValueTask.FromResult(new WorkflowContinuationAdmission(
                WorkflowContinuationRoute.ParentHost,
                new(identity.OriginScope, identity.IntentKey,
                    identity.ClientIntentSha256, parent.Id, parent.Revision,
                    identity.Origin, leaf.Descriptor.Id, leaf.Descriptor.Version,
                    J(new { })), "fixture.admitted"));
        }
        public void FinishAdmission(string capturedStamp) { }
        public bool MatchesAdmissionStamp(WorkflowRun source, WorkflowRun target,
            WorkflowContinuationAdmission admission, string yieldSha256) =>
            admission.Stamp == "fixture.admitted" &&
            (source.Id == target.Id || source.Submission.ParentRunId == target.Id) &&
            source.Effect is not null && admission.Target.RunId == target.Id &&
            !(source.Id == RejectPreparedDispatchRunId &&
                target.PendingContinuationTarget is not null) &&
            yieldSha256.Length == 64;
        public void RequireLookupScope(string originScope)
        { if (originScope != Scope) throw new UnauthorizedAccessException(); }
        public void RequireReadScope(WorkflowRun run, string origin)
        { if (origin != Origin) throw new UnauthorizedAccessException(); }
        public ValueTask RequireResumeAsync(WorkflowRun source, WorkflowCommandFrame frame,
            WorkflowContinuationChildOutcome originalChild, CancellationToken token) =>
            originalChild is WorkflowContinuationAccepted
                ? ValueTask.CompletedTask : throw new UnauthorizedAccessException();
        public ValueTask RequireCurrentDispatchAsync(WorkflowRun source, WorkflowRun target,
            WorkflowCommandFrame frame, WorkflowCommandDescriptor descriptor,
            CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask RequireOriginalReconciliationAsync(WorkflowRun source, WorkflowRun target,
            WorkflowCommandFrame frame, WorkflowCommandDescriptor descriptor,
            CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask RequireOriginalSourceReconciliationAsync(WorkflowRun source,
            WorkflowCommandFrame? originalFrame, IWorkflowCommandHandler actualHandler,
            CancellationToken token) => ValueTask.CompletedTask;
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class Module(Definition definition, ParentDefinition parent,
        Resumable goal, Resumable planning, Leaf leaf)
        : IWorkflowModule
    {
        public string Id => "fixture";
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; } = [definition, parent];
        public IReadOnlyList<IWorkflowCommandHandler> Commands { get; } = [goal, planning, leaf];
    }
}
