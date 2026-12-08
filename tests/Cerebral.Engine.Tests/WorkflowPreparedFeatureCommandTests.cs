using System.Text.Json;
using System.Reflection;
using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Tests;

public static class WorkflowPreparedFeatureCommandTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);
    private static readonly string ClientSha = new('a', 64);

    public static async Task<int> RunAsync(string root)
    {
        var checks = 0;
        void Check(bool value, string reason)
        { if (!value) throw new InvalidOperationException("Prepared feature command: " + reason); checks++; }
        var path = Path.Combine(root, "prepared-feature-command.db");
        var journal = new EventJournal(path);
        var store = new WorkflowStore(journal);
        var handler = new Handler(store);
        var definition = new Definition();
        var admission = new Admission(handler);
        var registry = new WorkflowRegistry([new Module(definition, handler)]);
        var runtime = new WorkflowRuntime(store, registry)
        {
            CommandPreparationHost = admission,
            InitialHostCommandAdmission = new InitialAdmission()
        };
        static int Format(string database)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = database, Mode = SqliteOpenMode.ReadWrite }.ToString());
            db.Open();
            using var command = db.CreateCommand(); command.CommandText = "PRAGMA user_version;";
            return Convert.ToInt32(command.ExecuteScalar());
        }
        static bool IndexExists(string database)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = database, Mode = SqliteOpenMode.ReadWrite }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='workflow_host_intents';";
            return Convert.ToInt32(command.ExecuteScalar()) == 1;
        }
        static string SavedPayload(string database, string runId)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = database, Mode = SqliteOpenMode.ReadWrite }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT payload FROM workflow_runs WHERE id=$run;";
            command.Parameters.AddWithValue("$run", runId);
            return (string)command.ExecuteScalar()!;
        }
        WorkflowSubmission Submission(string label, int steps = 4, int seconds = 600) =>
            new(label + ".run", label + ".chat", "lead", definition.Descriptor.Id,
                definition.Descriptor.Version, "Perform the approved fixture operation.", null,
                J(new { }), J(new { }), StepLimit: steps)
            { ActiveTimeLimitSeconds = seconds };
        static IReadOnlyList<WorkflowHostCommandEntry> Entries(WorkflowRun run) => run.HostCommands ?? [];
        // Invoke only the existing internal transaction boundary: the fixture cannot create a
        // second scheduler claim for the same source revision through public RunAsync.
        var commitType = typeof(WorkflowStore).Assembly.GetType(
            "Cerebral.Engine.Persistence.WorkflowPreparedCommandCommit", throwOnError: true)!;
        var commitConstructor = commitType.GetConstructors(BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic).Single(value => value.GetParameters().Length == 3);
        var apply = typeof(WorkflowStore).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(value => value.Name == "ApplyStepWithOutput" && value.GetParameters().Length == 7);
        object CommitCapturedSource(WorkflowRun source, WorkflowStep proposed,
            WorkflowHostCommandRequest request)
        {
            Func<WorkflowRun, WorkflowHostCommandRequest, string, string, bool> matches =
                (current, frozen, digest, stamp) => stamp == "fixture.binding1" &&
                    current.Id == source.Id && current.Revision == source.Revision &&
                    frozen.SourceDecisionSha256 == digest;
            var commit = commitConstructor.Invoke([request, "fixture.binding1", matches]);
            var actual = new WorkflowStep(proposed.State,
                new InvokeWorkflowCommand(request.CommandId, request.CommandVersion, request.Arguments));
            return apply.Invoke(store, [source.Id, source.Revision, actual,
                handler.Descriptor, null, null, commit])!;
        }
        WorkflowHostCommandRequest CapturedRequest(WorkflowRun source, WorkflowStep proposed) =>
            new(admission.Scope, source.Id + ".intent", ClientSha, source.Id, source.Revision,
                "fixture.consumer.v1", handler.Descriptor.Id, handler.Descriptor.Version,
                J(new { value = source.Id }))
            {
                SourceBaseRevision = source.Revision,
                SourceDecisionSha256 = WorkflowCommandPreparationContract.ComputeSourceDecisionSha256(
                    source, definition.Descriptor, proposed)
            };
        static Exception? CommitError(Action action)
        {
            try { action(); return null; }
            catch (TargetInvocationException error) { return error.InnerException; }
        }

        var ordinary = store.Submit(Submission("ordinary"));
        var ordinaryBytes = SavedPayload(path, ordinary.Id);
        Check(!ordinaryBytes.Contains("pendingPreparedCommand", StringComparison.Ordinal) &&
            !ordinaryBytes.Contains("hostCommands", StringComparison.Ordinal) && !IndexExists(path),
            "ordinary persisted run omits the serial marker and retained receipt list");
        var before = Format(path);
        var injected = new WorkflowHostCommandRequest("fixture.serial.consumer", "injected.intent",
            ClientSha, ordinary.Id, ordinary.Revision, "fixture.consumer.v1",
            handler.Descriptor.Id, handler.Descriptor.Version, J(new { value = "injected" }))
        { SourceBaseRevision = ordinary.Revision, SourceDecisionSha256 = new string('b', 64) };
        var sourceInjectionRefused = false;
        try { _ = store.SubmitHostCommand(injected, handler.Descriptor, "fixture.binding1",
            (_, _, _) => true); }
        catch (ArgumentException) { sourceInjectionRefused = true; }
        Check(sourceInjectionRefused && Format(path) == before && !IndexExists(path) &&
            Entries(store.Get(ordinary.Id)).Count == 0,
            "ordinary Waiting admission refuses injected serial source metadata before any journal mutation");
        admission.AllowCommit = false;
        var staleSource = store.Submit(Submission("stale"));
        var stale = await runtime.RunAsync(staleSource.Id);
        Check(stale.Status == WorkflowStatus.Waiting && stale.Effect is null &&
            Entries(stale).Count == 0 && Format(path) == before && !IndexExists(path),
            "failed pure commit proof rolls back format, index, receipt and Prepared effect together");
        admission.AllowCommit = true;
        var original = store.Submit(Submission("success"));
        var originalHash = WorkflowCommandPreparationContract.ComputeSourceDecisionSha256(original,
            definition.Descriptor, definition.Advance(original));
        var changedState = new WorkflowStep(J(new { phase = "changed" }),
            new PrepareWorkflowCommand("fixture.feature", 1, J(new { value = "same" })));
        var changedAction = new WorkflowStep(J(new { phase = "prepared" }),
            new PrepareWorkflowCommand("fixture.feature", 1, J(new { value = "different" })));
        Check(originalHash != WorkflowCommandPreparationContract.ComputeSourceDecisionSha256(original,
            definition.Descriptor, changedState) &&
            originalHash != WorkflowCommandPreparationContract.ComputeSourceDecisionSha256(original,
                definition.Descriptor, changedAction) && Format(path) == before,
            "whole source state and action each change the Engine decision digest without journal mutation");
        var completed = await runtime.RunAsync(original.Id);
        var originalSource = admission.LastSourceSnapshot!;
        var originalStep = admission.LastFrozenStep!;
        var saved = Entries(completed).Single();
        var found = runtime.FindPreparedWorkflowCommandByIntent(admission.Scope, original.Id + ".intent", ClientSha);
        Check(completed.Status == WorkflowStatus.Completed && completed.Effect is null &&
            completed.PendingPreparedCommand is null && saved.SourceBaseRevision == admission.LastSourceBaseRevision &&
            saved.SourceDecisionSha256 == admission.LastSourceDecisionSha256 &&
            saved.SourceDecisionSha256 != originalHash && saved.Outcome == WorkflowEffectState.Succeeded &&
            found?.Receipt.RequestId == saved.RequestId && found.Receipt.EffectId == saved.EffectId &&
            found.Receipt.SourceDecisionSha256 == saved.SourceDecisionSha256 &&
            handler.ExecuteCalls == 1 && handler.DispatchedEffectId == saved.EffectId &&
            handler.ReservedMilliseconds == 540_000 && Format(path) == 12,
            "one real registered effect, retained source receipt and capped dispatch complete through normal continuation");
        var reopened = new WorkflowStore(new EventJournal(path));
        Check(reopened.Get(original.Id).HostCommands?.Single().IntentSha256 == saved.IntentSha256 &&
            reopened.GetEffectResult(original.Id, saved.EffectId).State == WorkflowEffectState.Succeeded,
            "original intent, source digest and result survive journal reopen");
        var divergent = false;
        try { _ = runtime.FindPreparedWorkflowCommandByIntent(admission.Scope,
            original.Id + ".intent", new string('b', 64)); }
        catch (WorkflowConflictException) { divergent = true; }
        Check(divergent && Entries(store.Get(original.Id)).Count == 1,
            "same intent with changed client digest refuses without a second effect");

        admission.AllowDispatch = false;
        Check(runtime.InspectPreparedWorkflowCommand(original.Id, saved.RequestId)?.Outcome ==
            WorkflowEffectState.Succeeded &&
            runtime.FindPreparedWorkflowCommandByIntent(admission.Scope, original.Id + ".intent",
                ClientSha)?.Receipt.RequestId == saved.RequestId,
            "terminal original receipt inspection requires data scope but no current provider admission");

        var consumedBefore = store.Get(original.Id);
        var consumedCalls = journal.ReadPage(original.Submission.ConversationId).Events.Count(
            item => item.Type == CerebralEventTypes.ToolCall);
        var consumedError = CommitError(() => CommitCapturedSource(originalSource, originalStep,
            CapturedRequest(originalSource, originalStep)));
        Check(consumedError is WorkflowConflictException &&
            store.Get(original.Id).Revision == consumedBefore.Revision &&
            Entries(store.Get(original.Id)).Single().RequestId == saved.RequestId &&
            journal.ReadPage(original.Submission.ConversationId).Events.Count(
                item => item.Type == CerebralEventTypes.ToolCall) == consumedCalls,
            "a consumed original source decision cannot replay its old result into new state or mint another effect");

        var replaySource = store.Submit(Submission("replay"));
        var claimed = store.TryClaim(replaySource.Id)!;
        var proposed = WorkflowCommandPreparationContract.FreezeStep(definition.Advance(claimed));
        var request = CapturedRequest(claimed, proposed);
        _ = CommitCapturedSource(claimed, proposed, request);
        var acceptedReplay = store.Get(claimed.Id);
        var replayEntry = Entries(acceptedReplay).Single();
        var toolCalls = journal.ReadPage(claimed.Submission.ConversationId).Events.Count(
            item => item.Type == CerebralEventTypes.ToolCall);
        var retryError = CommitError(() => CommitCapturedSource(claimed, proposed, request));
        var afterRetry = store.Get(claimed.Id);
        Check(retryError is WorkflowConflictException &&
            afterRetry.Revision == acceptedReplay.Revision && afterRetry.Steps == acceptedReplay.Steps &&
            afterRetry.Effect?.Id == replayEntry.EffectId && Entries(afterRetry).Count == 1 &&
            journal.ReadPage(claimed.Submission.ConversationId).Events.Count(
                item => item.Type == CerebralEventTypes.ToolCall) == toolCalls,
            "same frozen decision after a lost commit acknowledgment reloads one original effect and receipt");
        var changedProposed = proposed with { State = J(new { phase = "changed-after-capture" }) };
        var changedError = CommitError(() => CommitCapturedSource(claimed, changedProposed,
            CapturedRequest(claimed, changedProposed)));
        Check(changedError?.GetType().Name == "WorkflowPreparedCommandIdentityConflictException" &&
            store.Get(claimed.Id).Revision == acceptedReplay.Revision &&
            Entries(store.Get(claimed.Id)).Single().RequestId == replayEntry.RequestId &&
            journal.ReadPage(claimed.Submission.ConversationId).Events.Count(
                item => item.Type == CerebralEventTypes.ToolCall) == toolCalls,
            "same indexed intent with changed whole source decision refuses without replacing original work");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite }.ToString()))
        {
            db.Open();
            using var corrupt = db.CreateCommand();
            corrupt.CommandText = "UPDATE workflow_runs SET payload=json_set(payload,'$.hostCommands[0].sourceBaseRevision',999) WHERE id=$run;";
            corrupt.Parameters.AddWithValue("$run", claimed.Id);
            Check(corrupt.ExecuteNonQuery() == 1,
                "synthetic corruption changed exactly the retained serial source revision");
        }
        var corruptSourceRefused = false;
        try { _ = store.FindHostCommandByIntent(admission.Scope, claimed.Id + ".intent", ClientSha); }
        catch (InvalidDataException) { corruptSourceRefused = true; }
        Check(corruptSourceRefused && Format(path) == 12 && IndexExists(path),
            "indexed receipt read refuses a serial entry whose accepted revision lost its source relation");

        var refusedSource = store.Submit(Submission("refused"));
        var refused = await runtime.RunAsync(refusedSource.Id);
        var refusedEntry = Entries(refused).Single();
        Check(refused.Status == WorkflowStatus.Failed && refused.Effect is null &&
            refusedEntry.Outcome == WorkflowEffectState.RejectedBeforeDispatch &&
            reopened.GetEffectResult(refused.Id, refusedEntry.EffectId).State == WorkflowEffectState.RejectedBeforeDispatch &&
            handler.ExecuteCalls == 1 && refused.PendingPreparedCommand is null,
            "known pre-dispatch refusal retains its original result and resumes the definition without provider entry");
        admission.AllowDispatch = true;
        handler.ReturnUnknown = true;
        var uncertainSource = store.Submit(Submission("uncertain"));
        var uncertain = await runtime.RunAsync(uncertainSource.Id);
        var uncertainEntry = Entries(uncertain).Single();
        Check(uncertain.Status == WorkflowStatus.Waiting &&
            uncertain.Effect is { State: WorkflowEffectState.Unknown } &&
            uncertain.PendingPreparedCommand?.EffectId == uncertainEntry.EffectId &&
            uncertainEntry.Outcome == WorkflowEffectState.Unknown,
            "unknown original outcome retains the exact effect and blocks definition advance");
        var cancelled = runtime.RequestPreparedWorkflowCommandCancellation(uncertain.Id, uncertainEntry.RequestId);
        Check(cancelled?.Receipt.RequestId == uncertainEntry.RequestId &&
            cancelled.CancellationRequested && store.Get(uncertain.Id).Effect?.State == WorkflowEffectState.Unknown,
            "invocation cancellation records intent without claiming an uncertain effect stopped");

        handler.ReturnUnknown = false;
        var shortSource = store.Submit(Submission("short", steps: 1));
        var shortRun = await runtime.RunAsync(shortSource.Id);
        Check(shortRun.Status == WorkflowStatus.Waiting && Entries(shortRun).Count == 0 &&
            shortRun.Effect is null && Format(path) == 12,
            "insufficient continuation steps refuse before a new serial effect or receipt");

        var initial = new WorkflowInitialHostOperationRequest(
            new WorkflowSubmission("after-serial.run", "after-serial.chat", "lead",
                definition.Descriptor.Id, definition.Descriptor.Version, "", null,
                J(new { }), J(new { }), StepLimit: 4,
                Caller: new(EventActorKind.User)) { ActiveTimeLimitSeconds = 600 },
            "initial.scope", "initial.intent", ClientSha, "fixture.owner",
            handler.Descriptor.Id, handler.Descriptor.Version, J(new { value = "initial" }),
            "Approved fixture action");
        var first = runtime.SubmitInitialHostOperation(initial);
        Check(first.RunId == initial.Submission.RequestId && Format(path) == 12 &&
            store.Get(first.RunId).Effect is { State: WorkflowEffectState.Prepared },
            "a genuine initial acceptance after serial format admission never downgrades format 12");
        return checks;
    }

    private sealed class Definition : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new("fixture:serial", "1",
            "Serial registered command", J(new { type = "object" }), []);
        public WorkflowStep Advance(WorkflowRun snapshot)
        {
            if (snapshot.Signal.Kind == WorkflowSignalKind.Start)
                return new(J(new { phase = "prepared" }),
                    new PrepareWorkflowCommand("fixture.feature", 1, J(new { value = "same" })));
            var result = snapshot.Signal.Data.Deserialize<WorkflowCommandResult>(Web) ??
                throw new InvalidDataException("The actual command result is absent.");
            var success = result.State == WorkflowEffectState.Succeeded;
            return new(J(new { phase = "completed" }),
                new CompleteWorkflow(J(new { success }), success,
                    success ? null : "The original registered command did not succeed."));
        }
    }

    private sealed class Handler(WorkflowStore store) : IWorkflowCommandHandler
    {
        public int ExecuteCalls { get; private set; }
        public bool ReturnUnknown { get; set; }
        public string? DispatchedEffectId { get; private set; }
        public int? ReservedMilliseconds { get; private set; }
        public WorkflowCommandDescriptor Descriptor { get; } = new("fixture:serial-command", 1,
            "Synthetic registered target", J(new { type = "object" }), J(new { type = "object" }), [],
            TimeoutSeconds: 600);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
            CancellationToken cancellationToken)
        {
            ExecuteCalls++;
            var saved = store.Get(context.RunId!);
            if (saved.Effect?.Id != context.EffectId || saved.Effect.State != WorkflowEffectState.Dispatched)
                throw new InvalidDataException("The real registered effect was not dispatched before handler entry.");
            DispatchedEffectId = saved.Effect.Id;
            ReservedMilliseconds = saved.Effect.ReservedExecutionMilliseconds;
            return Task.FromResult(ReturnUnknown
                ? new WorkflowCommandResult(WorkflowEffectState.Unknown,
                    Error: "The synthetic result is uncertain.")
                : new WorkflowCommandResult(WorkflowEffectState.Succeeded, J(new { effectId = context.EffectId })));
        }
    }

    private sealed class Admission(Handler handler) : IWorkflowCommandPreparationHost
    {
        public string Scope => "fixture.serial.consumer";
        public bool AllowDispatch { get; set; } = true;
        public bool AllowCommit { get; set; } = true;
        public long? LastSourceBaseRevision { get; private set; }
        public string? LastSourceDecisionSha256 { get; private set; }
        public WorkflowRun? LastSourceSnapshot { get; private set; }
        public WorkflowStep? LastFrozenStep { get; private set; }
        public IDisposable BeginDefinitionEvaluation(WorkflowRun run, IWorkflowDefinition actualDefinition) =>
            new Noop();
        public WorkflowCommandPreparationIdentity ValidateOriginal(WorkflowRun run,
            WorkflowDefinitionDescriptor definition, WorkflowStep frozenStep)
        {
            if (definition.Id != run.Submission.DefinitionId ||
                frozenStep.Next is not PrepareWorkflowCommand { PreparationKind: "fixture.feature", PreparationVersion: 1 })
                throw new UnauthorizedAccessException("The synthetic definition source changed.");
            LastSourceBaseRevision = run.Revision;
            LastSourceSnapshot = run;
            LastFrozenStep = frozenStep;
            LastSourceDecisionSha256 = WorkflowCommandPreparationContract.ComputeSourceDecisionSha256(
                run, definition, frozenStep);
            return new(Scope, run.Id + ".intent", ClientSha, "fixture.consumer.v1");
        }
        public ValueTask<WorkflowCommandPreparationAdmission> PrepareAsync(WorkflowRun run,
            WorkflowDefinitionDescriptor definition, WorkflowStep frozenStep,
            WorkflowCommandPreparationIdentity original, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new WorkflowCommandPreparationAdmission(
                new(original.OriginScope, original.IntentKey, original.ClientIntentSha256,
                    run.Id, run.Revision, original.Origin, handler.Descriptor.Id,
                    handler.Descriptor.Version, J(new { value = run.Id })), "fixture.binding1"));
        public bool MatchesAdmissionStamp(WorkflowRun current, WorkflowHostCommandRequest frozenRequest,
            string sourceDecisionSha256, string stamp) => AllowCommit && stamp == "fixture.binding1" &&
            current.Id == frozenRequest.RunId && current.Submission.DefinitionId == "fixture:serial" &&
            frozenRequest.SourceDecisionSha256 == sourceDecisionSha256;
        public void RequireLookupScope(string originScope)
        { if (originScope != Scope) throw new UnauthorizedAccessException(); }
        public void RequireReadScope(WorkflowRun run, string origin)
        { if (origin != "fixture.consumer.v1") throw new UnauthorizedAccessException(); }
        public ValueTask RequireCurrentDispatchAsync(WorkflowRun run,
            WorkflowPendingPreparedCommand pending, WorkflowCommandDescriptor descriptor,
            CancellationToken cancellationToken) => AllowDispatch ? ValueTask.CompletedTask :
            throw new UnauthorizedAccessException("The synthetic provider retired before dispatch.");
        public ValueTask RequireOriginalReconciliationAsync(WorkflowRun run,
            WorkflowPendingPreparedCommand pending, WorkflowCommandDescriptor descriptor,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class InitialAdmission : IWorkflowInitialHostCommandAdmission
    {
        public void RequireLookupScope(string scope) { }
        public void RequireReadScope(WorkflowRun run, string origin) { }
        public void RequireOriginalProposalDigest(WorkflowInitialHostOperationRequest request) { }
        public string CaptureAdmissionStamp(WorkflowInitialHostOperationRequest request,
            WorkflowDefinitionDescriptor definition, WorkflowCommandDescriptor command) => "fixture.initial";
        public bool MatchesAdmissionStamp(WorkflowRun candidate,
            WorkflowInitialHostOperationMarker marker, string stamp) => stamp == "fixture.initial";
        public ValueTask RequireCurrentDispatchAsync(WorkflowRun run,
            WorkflowInitialHostOperationMarker marker, WorkflowCommandDescriptor command,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask RequireOriginalReconciliationAsync(WorkflowRun run,
            WorkflowInitialHostOperationMarker marker, WorkflowCommandDescriptor command,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class Module(Definition definition, Handler handler) : IWorkflowModule
    {
        public string Id => "fixture";
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; } = [definition];
        public IReadOnlyList<IWorkflowCommandHandler> Commands { get; } = [handler];
    }
}
