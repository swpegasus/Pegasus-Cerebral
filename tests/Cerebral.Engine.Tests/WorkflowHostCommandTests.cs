using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Tests;

public static class WorkflowHostCommandTests
{
    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);
    private static readonly string ClientDigest = new('a', 64);

    public static async Task<int> RunAsync(string root)
    {
        var checks = 0;
        void Check(bool value, string reason)
        { if (!value) throw new InvalidOperationException("Host command: " + reason); checks++; }
        static IReadOnlyList<WorkflowHostCommandEntry> Entries(WorkflowRun run) => run.HostCommands ?? [];
        WorkflowSchema.ValidateSchema(PluginFeatureContractV1.ProposalSchema);
        WorkflowSchema.ValidateSchema(PluginFeatureContractV1.IntentLookupSchema);
        WorkflowSchema.ValidateSchema(PluginFeatureContractV1.ReceiptSchema);
        Check(true, "canonical plugin feature proposal, intent lookup and receipt schemas fit the Engine subset");
        static bool Conflict(Action action)
        { try { action(); return false; } catch (WorkflowConflictException) { return true; } }
        static bool InvalidInput(Action action)
        { try { action(); return false; } catch (ArgumentException) { return true; } }
        var path = Path.Combine(root, "host-commands.db");
        var journal = new EventJournal(path);
        var store = new WorkflowStore(journal);
        var handler = new HostHandler();
        var admission = new Admission();
        var registry = new WorkflowRegistry([new Module(handler)]);
        var runtime = new WorkflowRuntime(store, registry) { HostCommandAdmission = admission };

        async Task<(WorkflowRun Parent, WorkflowRun Child)> Wait(string label, int stepLimit = 8,
            int activeSeconds = 900)
        {
            var childId = label + ".child";
            var parent = store.Submit(new WorkflowSubmission(label + ".parent", label + ".chat", "lead",
                "fixture:parent", "1", "Continue the original child assignment.", null,
                J(new { childId }), J(new { }), StepLimit: stepLimit)
            { ActiveTimeLimitSeconds = activeSeconds });
            var child = store.Submit(new WorkflowSubmission(childId, label + ".child-chat", "worker",
                "fixture:child", "1", "Complete the assigned work.", null, J(new { }), J(new { }),
                Caller: new(EventActorKind.Service, "cerebral.coordination")) { ParentRunId = parent.Id });
            parent = await runtime.RunAsync(parent.Id);
            Check(parent is { Status: WorkflowStatus.Waiting, Effect: null } &&
                parent.WaitingForRunIds.SequenceEqual([child.Id]) && parent.Signal.Kind == WorkflowSignalKind.Start,
                "registered definition reaches a real WaitForWorkflowRuns child barrier with no retained effect");
            return (parent, child);
        }
        WorkflowHostCommandRequest Intent(WorkflowRun run, string key, string? scope = null) =>
            new(scope ?? "main-chat.consumer", key, ClientDigest, run.Id, run.Revision,
                "host.consumer.generation1", handler.Descriptor.Id, handler.Descriptor.Version,
                J(new { value = key }));
        static int FormatVersion(string database)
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

        var (waiting, child) = await Wait("original");
        var beforeVersion = FormatVersion(path);
        string ordinaryPayload;
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite }.ToString()))
        {
            db.Open();
            using var read = db.CreateCommand();
            read.CommandText = "SELECT payload FROM workflow_runs WHERE id=$run;";
            read.Parameters.AddWithValue("$run", waiting.Id);
            ordinaryPayload = (string)read.ExecuteScalar()!;
        }
        using (var json = JsonDocument.Parse(ordinaryPayload))
            Check(!json.RootElement.TryGetProperty("hostCommands", out _) &&
                !json.RootElement.TryGetProperty("pendingHostCommand", out _) &&
                new WorkflowStore(new EventJournal(path)).Get(waiting.Id).HostCommands is null &&
                FormatVersion(path) == beforeVersion && !IndexExists(path),
                "ordinary child-wait runs omit new host fields and reopen without marking the feature format");
        var stale = Intent(waiting, "stale") with { ExpectedRunRevision = waiting.Revision + 1 };
        Check(Conflict(() => runtime.SubmitHostCommand(stale)) &&
            FormatVersion(path) == beforeVersion && !IndexExists(path) &&
            store.Get(waiting.Id).Revision == waiting.Revision,
            "failed CAS rolls back lazy index creation, source run and ToolCall together");
        var original = Intent(waiting, "intent-one");
        var receipt = runtime.SubmitHostCommand(original);
        var accepted = store.Get(waiting.Id);
        Check(FormatVersion(path) == 10 && IndexExists(path) &&
            receipt.RunId == waiting.Id && accepted.PendingHostCommand?.RequestId == receipt.RequestId &&
            accepted.Effect is { State: WorkflowEffectState.Prepared } &&
            accepted.Steps == waiting.Steps + 1 &&
            accepted.WaitingForRunIds.SequenceEqual(waiting.WaitingForRunIds),
            "one transaction commits a server RID, Prepared effect, original barrier and derived intent index");
        using (var alreadyCancelled = new CancellationTokenSource())
        {
            alreadyCancelled.Cancel();
            var invoke = typeof(WorkflowRuntime).GetMethod("InvokeAsync",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var dispatched = accepted with { Status = WorkflowStatus.Running,
                Effect = accepted.Effect! with { State = WorkflowEffectState.Dispatched,
                    ReservedExecutionMilliseconds = 1000 } };
            var callsBefore = handler.ExecuteCalls;
            var task = (Task)invoke.Invoke(null,
                [handler, dispatched, false, alreadyCancelled.Token, false])!;
            await task;
            var measured = task.GetType().GetProperty("Result")!.GetValue(task)!;
            var result = (WorkflowCommandResult)measured.GetType().GetProperty("Result")!.GetValue(measured)!;
            Check(handler.ExecuteCalls == callsBefore && result.State == WorkflowEffectState.Unknown,
                "known cancellation before a dispatched handler call retains Unknown without entering a noncooperative provider");
        }
        var firstRevision = journal.GetRevision(waiting.Submission.ConversationId);
        Check(runtime.SubmitHostCommand(original) == receipt &&
            journal.GetRevision(waiting.Submission.ConversationId) == firstRevision &&
            runtime.FindHostCommandByIntent(original.OriginScope, original.IntentKey,
                original.ClientIntentSha256)?.Receipt == receipt,
            "lost first response recovers the original RID before provider and current run CAS");
        Check(Conflict(() => runtime.FindHostCommandByIntent(original.OriginScope, original.IntentKey,
                new string('b', 64))) &&
            Conflict(() => runtime.SubmitHostCommand(original with { ClientIntentSha256 = new string('b', 64) })) &&
            Conflict(() => runtime.SubmitHostCommand(original with { Origin = "host.consumer.generation2" })),
            "same stable intent with changed original client digest or origin refuses rather than looking absent");
        var reopened = new WorkflowRuntime(new WorkflowStore(new EventJournal(path)), registry)
        { HostCommandAdmission = admission };
        Check(reopened.FindHostCommandByIntent(original.OriginScope, original.IntentKey,
            original.ClientIntentSha256)?.Receipt == receipt,
            "reopening the journal retains the same indexed intent and exact source run");
        var committed = await runtime.RunAsync(waiting.Id);
        Check(committed.Status == WorkflowStatus.Waiting && committed.PendingHostCommand is null &&
            Entries(committed).Single().Outcome == WorkflowEffectState.Succeeded &&
            committed.Signal.Kind == waiting.Signal.Kind &&
            JsonElement.DeepEquals(committed.Signal.Data, waiting.Signal.Data) &&
            committed.WaitingReason == waiting.WaitingReason &&
            committed.WaitingForRunIds.SequenceEqual([child.Id]) &&
            runtime.InspectHostCommand(waiting.Id, receipt.RequestId)?.Result?.State == WorkflowEffectState.Succeeded,
            "confirmed original command result and receipt restore the current child wait atomically");
        var secondIntent = Intent(committed, "intent-two");
        var secondReceipt = runtime.SubmitHostCommand(secondIntent);
        committed = await runtime.RunAsync(waiting.Id);
        Check(committed.Status == WorkflowStatus.Waiting && Entries(committed).Count == 2 &&
            Entries(committed).All(x => x.Outcome == WorkflowEffectState.Succeeded) &&
            committed.WaitingForRunIds.SequenceEqual([child.Id]) &&
            runtime.FindHostCommandByIntent(original.OriginScope, original.IntentKey,
                original.ClientIntentSha256)?.Receipt == receipt &&
            runtime.FindHostCommandByIntent(secondIntent.OriginScope, secondIntent.IntentKey,
                secondIntent.ClientIntentSha256)?.Receipt == secondReceipt,
            "a settled prior effect permits another bounded host command on the same retained child barrier");
        child = store.TryClaim(child.Id)!;
        _ = store.ApplyStep(child.Id, child.Revision,
            new(J(new { done = true }), new CompleteWorkflow(J(new { summary = "Done" }))));
        Check(store.ResumeCompletedDependencies().Any(x => x.Id == waiting.Id &&
                x.Signal.Kind == WorkflowSignalKind.DependencyResults) &&
            (await runtime.RunAsync(waiting.Id)).Status == WorkflowStatus.Completed,
            "terminal child resumes the original definition once, never from the host effect result");

        var (bound, _) = await Wait("provenance");
        var boundRevision = bound.Revision;
        using var duplicate = JsonDocument.Parse("{\"schemaVersion\":1,\"schemaVersion\":2}");
        var depthLayers = WorkflowHostCommandContract.MaximumProvenanceDepth + 1;
        using var tooDeep = JsonDocument.Parse(string.Concat(Enumerable.Repeat("{\"child\":", depthLayers)) +
            "null" + new string('}', depthLayers));
        var tooManyNodes = J(new { items = Enumerable.Repeat(0,
            WorkflowHostCommandContract.MaximumProvenanceNodes).ToArray() });
        Check(JsonSerializer.SerializeToUtf8Bytes(tooManyNodes).Length < WorkflowHostCommandContract.MaximumProvenanceBytes,
            "node refusal fixture remains below the independent provenance byte bound");
        Check(InvalidInput(() => runtime.SubmitHostCommand(Intent(bound, "oversized") with
                { HostProvenance = J(new { value = new string('x', WorkflowHostCommandContract.MaximumProvenanceBytes + 1) }) })) &&
            InvalidInput(() => runtime.SubmitHostCommand(Intent(bound, "too-deep") with
                { HostProvenance = tooDeep.RootElement.Clone() })) &&
            InvalidInput(() => runtime.SubmitHostCommand(Intent(bound, "too-many-nodes") with
                { HostProvenance = tooManyNodes })) &&
            InvalidInput(() => runtime.SubmitHostCommand(Intent(bound, "duplicate") with
                { HostProvenance = duplicate.RootElement.Clone() })) &&
            InvalidInput(() => runtime.SubmitHostCommand(Intent(bound, "not-object") with
                { HostProvenance = J(new[] { 1 }) })) &&
            store.Get(bound.Id).Revision == boundRevision &&
            runtime.FindHostCommandByIntent("main-chat.consumer", "oversized", ClientDigest) is null,
            "oversized, over-depth, over-node, duplicate-key and non-object provenance refuse before journal mutation");
        var originalSchema = J(new { type = "object", description = new string('s', 8192),
            properties = new { }, additionalProperties = false });
        WorkflowSchema.ValidateSchema(originalSchema);
        var originalSchemaBytes = JsonSerializer.SerializeToUtf8Bytes(originalSchema).Length;
        var originalSchemaSha = PluginFeatureContractV1.ComputeSchemaSha256(originalSchema);
        var originalBinding = J(new { schemaVersion = 1, providerRuntime = "fixture",
            providerId = "provider.one", providerGeneration = "generation.one",
            operation = new { id = "observe", contractVersion = 1,
                inputSchemaSha256 = originalSchemaSha, inputSchema = originalSchema } });
        var changedBinding = J(new { schemaVersion = 1, providerRuntime = "fixture",
            providerId = "provider.two", providerGeneration = "generation.two",
            operation = new { id = "observe", contractVersion = 1,
                inputSchemaSha256 = originalSchemaSha, inputSchema = originalSchema } });
        Check(originalSchemaBytes > 4096 && originalSchemaBytes <= PluginFeatureContractV1.MaximumSchemaBytes &&
            JsonSerializer.SerializeToUtf8Bytes(originalBinding).Length <= WorkflowHostCommandContract.MaximumProvenanceBytes,
            "original validated operation schema exceeds product metadata size but fits its schema and host bounds");
        var boundIntent = Intent(bound, "bound-intent") with { HostProvenance = originalBinding };
        var digestMethod = typeof(WorkflowStore).GetMethod("HostIntentSha256",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var boundDigest = (string)digestMethod.Invoke(null, [boundIntent])!;
        var changedDigest = (string)digestMethod.Invoke(null,
            [boundIntent with { HostProvenance = changedBinding }])!;
        var boundReceipt = runtime.SubmitHostCommand(boundIntent);
        Check(boundDigest != changedDigest && boundReceipt.IntentSha256 == boundDigest &&
            boundReceipt.HostProvenance is { } admitted && JsonElement.DeepEquals(admitted, originalBinding) &&
            InvalidInput(() => runtime.SubmitHostCommand(boundIntent with
                { HostProvenance = J(new { value = new string('x', WorkflowHostCommandContract.MaximumProvenanceBytes + 1) }) })) &&
            Conflict(() => runtime.SubmitHostCommand(boundIntent with { HostProvenance = changedBinding })),
            "original immutable feature binding participates in the full admission digest and cannot be replaced");
        bound = await runtime.RunAsync(bound.Id);
        admission.AllowDispatch = false;
        var retiredRead = new WorkflowRuntime(new WorkflowStore(new EventJournal(path)), registry)
        { HostCommandAdmission = admission }.FindHostCommandByIntent(boundIntent.OriginScope,
            boundIntent.IntentKey, boundIntent.ClientIntentSha256);
        Check(bound.Status == WorkflowStatus.Waiting &&
            retiredRead is { Outcome: WorkflowEffectState.Succeeded } &&
            retiredRead.Receipt.IntentSha256 == boundDigest &&
            retiredRead.HostProvenance is { } retained && JsonElement.DeepEquals(retained, originalBinding) &&
            JsonElement.DeepEquals(retained.GetProperty("operation").GetProperty("inputSchema"), originalSchema) &&
            retiredRead.Receipt.HostProvenance is { } receiptValue &&
            JsonElement.DeepEquals(receiptValue, originalBinding),
            "settled and reopened original large schema remains readable when current dispatch is unavailable");
        admission.AllowDispatch = true;

        var (uncertain, uncertainChild) = await Wait("uncertain");
        handler.ReturnUnknown = true;
        var uncertainReceipt = runtime.SubmitHostCommand(Intent(uncertain, "uncertain-intent"));
        uncertain = await runtime.RunAsync(uncertain.Id);
        uncertainChild = store.TryClaim(uncertainChild.Id)!;
        _ = store.ApplyStep(uncertainChild.Id, uncertainChild.Revision,
            new(J(new { done = true }), new CompleteWorkflow(J(new { summary = "Done" }))));
        var heldRevision = uncertain.Revision;
        Check(uncertain is { Status: WorkflowStatus.Waiting, Effect.State: WorkflowEffectState.Unknown,
                PendingHostCommand: not null } &&
            store.ResumeCompletedDependencies().All(x => x.Id != uncertain.Id) &&
            store.Get(uncertain.Id).Revision == heldRevision,
            "Unknown retains the original effect, barrier and index while terminal child wake is excluded");
        var unknownCancel = runtime.RequestHostCommandCancellation(uncertain.Id, uncertainReceipt.RequestId);
        Check(unknownCancel is { Outcome: WorkflowEffectState.Unknown, CancellationRequested: true } &&
            store.Get(uncertain.Id).PendingHostCommand?.CancellationRequested == true &&
            !store.Get(uncertainChild.Id).CancelRequested,
            "cancel during Unknown retains a visible scoped request without settling or cancelling child work");
        uncertain = store.Get(uncertain.Id);
        uncertain = store.CompleteReconciledEffect(uncertain.Id, uncertain.Revision,
            uncertain.Effect!.Id, new(WorkflowEffectState.Succeeded, J(new { inspected = true })));
        Check(uncertain.PendingHostCommand is null && uncertain.Status == WorkflowStatus.Waiting &&
            Entries(uncertain).Single().Outcome == WorkflowEffectState.Succeeded &&
            store.ResumeCompletedDependencies().Any(x => x.Id == uncertain.Id),
            "confirmed original reconciliation restores the wait, then current child outcome joins");
        handler.ReturnUnknown = false;

        var (cancelled, cancelledChild) = await Wait("feature-cancel");
        var cancelReceipt = runtime.SubmitHostCommand(Intent(cancelled, "cancel-intent"));
        var cancelledObservation = runtime.RequestHostCommandCancellation(cancelled.Id, cancelReceipt.RequestId);
        Check(cancelledObservation?.Outcome == WorkflowEffectState.RejectedBeforeDispatch &&
            store.Get(cancelled.Id) is { Status: WorkflowStatus.Waiting, PendingHostCommand: null,
                CancelRequested: false } restored && restored.WaitingForRunIds.SequenceEqual([cancelledChild.Id]) &&
            !store.Get(cancelledChild.Id).CancelRequested,
            "feature cancellation before dispatch restores only its own intent, never the child tree");

        var (refused, refusedChild) = await Wait("late-refusal");
        var refusedReceipt = runtime.SubmitHostCommand(Intent(refused, "late-intent"));
        admission.AllowDispatch = false;
        refused = await runtime.RunAsync(refused.Id);
        Check(refused.Status == WorkflowStatus.Waiting && refused.PendingHostCommand is null &&
            Entries(refused).Single().Outcome == WorkflowEffectState.RejectedBeforeDispatch &&
            refused.WaitingForRunIds.SequenceEqual([refusedChild.Id]) &&
            runtime.InspectHostCommand(refused.Id, refusedReceipt.RequestId)?.Result is null &&
            !store.Get(refusedChild.Id).CancelRequested,
            "late provider refusal before dispatch preserves the original child wait without a fabricated result");
        admission.AllowDispatch = true;

        var (global, globalChild) = await Wait("global-cancel");
        _ = runtime.SubmitHostCommand(Intent(global, "global-intent"));
        global = store.Cancel(global.Id);
        Check(global.Status == WorkflowStatus.Cancelled && global.CancelRequested &&
            global.PendingHostCommand is null && Entries(global).Single().Outcome == WorkflowEffectState.Cancelled &&
            store.Get(globalChild.Id).CancelRequested,
            "global cancellation wins and cancels its tree, unlike scoped feature cancellation");

        var (budget, budgetChild) = await Wait("short-budget", stepLimit: 3, activeSeconds: 65);
        var budgetRevision = budget.Revision;
        Check(Conflict(() => runtime.SubmitHostCommand(Intent(budget, "budget-intent"))) &&
            store.Get(budget.Id).Revision == budgetRevision && store.Get(budgetChild.Id).Status == WorkflowStatus.Queued,
            "insufficient continuation steps or descriptor time refuses before journal mutation");

        // Pure boundary: an accepted pending entry must leave room for its eventual bounded
        // refusal, even when its retained identity list still fits the ordinary state cap.
        var largeEntries = new List<WorkflowHostCommandEntry>();
        while (JsonSerializer.SerializeToUtf8Bytes(largeEntries).Length <
               WorkflowContract.MaximumStateBytes - 8_192)
        {
            var n = largeEntries.Count;
            largeEntries.Add(new("r" + n, new string('s', 250), new string('o', 250),
                "intent." + n + new string('k', 110), ClientDigest, ClientDigest,
                "effect." + n, 1, DateTimeOffset.UtcNow));
        }
        var projected = largeEntries.ToArray();
        projected[^1] = projected[^1] with { Outcome = WorkflowEffectState.RejectedBeforeDispatch,
            Refusal = new string('\u0001', 2048) };
        var boundaryRun = waiting with { Submission = waiting.Submission with
            { StepLimit = 512, PolicyStepLimit = 512 }, HostCommands = largeEntries };
        var validate = typeof(WorkflowStore).GetMethod("ValidateHostEntries",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        bool headroomRefused;
        try { validate.Invoke(null, [boundaryRun, true]); headroomRefused = false; }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException is InvalidDataException)
        { headroomRefused = true; }
        Check(largeEntries.Count <= boundaryRun.Submission.EffectiveStepLimit &&
            JsonSerializer.SerializeToUtf8Bytes(largeEntries).Length < WorkflowContract.MaximumStateBytes &&
            JsonSerializer.SerializeToUtf8Bytes(projected).Length > WorkflowContract.MaximumStateBytes &&
            headroomRefused,
            "pending receipt admission reserves worst-case refusal expansion before any effect escapes");

        var (firstRace, _) = await Wait("race-first");
        var (secondRace, _) = await Wait("race-second");
        var one = Intent(firstRace, "race-intent", "main-chat.race");
        var two = Intent(secondRace, "race-intent", "main-chat.race");
        var race = await Task.WhenAll(Task.Run(() => runtime.SubmitHostCommand(one)),
            Task.Run(() => runtime.SubmitHostCommand(two)));
        Check(race[0] == race[1] &&
            Entries(store.Get(firstRace.Id)).Count + Entries(store.Get(secondRace.Id)).Count == 1 &&
            runtime.FindHostCommandByIntent("main-chat.race", "race-intent", ClientDigest)?.Receipt == race[0],
            "concurrent cross-run same-key admission retains one original index and one command");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite }.ToString()))
        {
            db.Open();
            using var corrupt = db.CreateCommand();
            corrupt.CommandText = "UPDATE workflow_host_intents SET effect_id='missing-effect' WHERE origin_scope='main-chat.race' AND intent_key='race-intent';";
            Check(corrupt.ExecuteNonQuery() == 1, "synthetic index corruption changed exactly one reference");
        }
        var beforeCorrupt = Entries(store.Get(firstRace.Id)).Count + Entries(store.Get(secondRace.Id)).Count;
        bool corruptRefused;
        try { _ = runtime.FindHostCommandByIntent("main-chat.race", "race-intent", ClientDigest); corruptRefused = false; }
        catch (InvalidDataException) { corruptRefused = true; }
        Check(corruptRefused &&
            Entries(store.Get(firstRace.Id)).Count + Entries(store.Get(secondRace.Id)).Count == beforeCorrupt,
            "corrupt indexed source reference refuses without repairing or minting another command");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite }.ToString()))
        {
            db.Open();
            using var removeIndex = db.CreateCommand();
            removeIndex.CommandText = "DROP TABLE workflow_host_intents;";
            removeIndex.ExecuteNonQuery();
        }
        var missingIndexRefused = false;
        try { _ = runtime.FindHostCommandByIntent(original.OriginScope, original.IntentKey,
            original.ClientIntentSha256); }
        catch (SqliteException) { missingIndexRefused = true; }
        Check(FormatVersion(path) == 10 && missingIndexRefused && !IndexExists(path) &&
            Entries(store.Get(waiting.Id)).Count == 2,
            "a v10 journal with a missing receipt table refuses instead of regenerating identity");
        return checks;
    }

    private sealed class Admission : IWorkflowHostCommandAdmission
    {
        public bool AllowDispatch { get; set; } = true;
        public void RequireLookupScope(string originScope)
        { if (!originScope.StartsWith("main-chat.", StringComparison.Ordinal)) throw new UnauthorizedAccessException(); }
        public void RequireReadScope(WorkflowRun run, string origin)
        { if (origin != "host.consumer.generation1" || run.Submission.ProfileId != "lead") throw new UnauthorizedAccessException(); }
        public string CaptureAdmissionStamp(WorkflowRun run, WorkflowHostCommandRequest request,
            WorkflowCommandDescriptor descriptor) => request.ClientIntentSha256 == ClientDigest
                ? "binding1" : throw new UnauthorizedAccessException("Synthetic original intent digest changed.");
        public bool MatchesAdmissionStamp(WorkflowRun current, WorkflowHostCommandRequest request, string stamp) =>
            stamp == "binding1" && current.Id == request.RunId && current.Submission.ProfileId == "lead";
        public ValueTask RequireCurrentDispatchAsync(WorkflowRun run, WorkflowPendingHostCommand pending,
            WorkflowCommandDescriptor descriptor, CancellationToken cancellationToken) => AllowDispatch
                ? ValueTask.CompletedTask : throw new UnauthorizedAccessException("Synthetic retired binding.");
        public ValueTask RequireOriginalReconciliationAsync(WorkflowRun run, WorkflowPendingHostCommand pending,
            WorkflowCommandDescriptor descriptor, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class HostHandler : IWorkflowCommandHandler
    {
        public bool ReturnUnknown { get; set; }
        public int ExecuteCalls { get; private set; }
        public WorkflowCommandDescriptor Descriptor { get; } = new("fixture:host", 1,
            "Bounded synthetic host command", J(new { type = "object" }), J(new { type = "object" }), [],
            TimeoutSeconds: 10);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
        {
            ExecuteCalls++;
            return Task.FromResult(ReturnUnknown ? new WorkflowCommandResult(WorkflowEffectState.Unknown,
                Error: "Synthetic unknown; inspect the original effect.") :
                new WorkflowCommandResult(WorkflowEffectState.Succeeded, J(new { observed = context.EffectId })));
        }
    }

    private sealed class WaitDefinition(string id) : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new(id, "1", "Synthetic child wait",
            J(new { type = "object" }), []);
        public WorkflowStep Advance(WorkflowRun snapshot) => snapshot.Signal.Kind switch
        {
            WorkflowSignalKind.Start when snapshot.Submission.Input.TryGetProperty("childId", out var child) =>
                new(J(new { phase = "children" }), new WaitForWorkflowRuns([child.GetString()!])),
            WorkflowSignalKind.DependencyResults =>
                new(J(new { phase = "complete" }), new CompleteWorkflow(J(new { completed = true }))),
            _ => throw new InvalidOperationException("The fixture did not receive its original child result.")
        };
    }

    private sealed class Module(HostHandler handler) : IWorkflowModule
    {
        public string Id => "fixture";
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; } =
            [new WaitDefinition("fixture:parent"), new WaitDefinition("fixture:child")];
        public IReadOnlyList<IWorkflowCommandHandler> Commands { get; } = [handler];
    }
}
