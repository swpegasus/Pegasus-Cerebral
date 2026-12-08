using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Tests;

public static class WorkflowInitialHostOperationTests
{
    private static readonly JsonSerializerOptions SignalJson = new(JsonSerializerDefaults.Web);
    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);
    private static string ClientDigest(WorkflowInitialHostOperationRequest request) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            "fixture.initial/1\0" + JsonSerializer.Serialize(new
            { request.Submission.ConversationId, request.Arguments, request.HostContext }))));

    public static async Task<int> RunAsync(string root)
    {
        var checks = 0;
        void Check(bool value, string reason)
        { if (!value) throw new InvalidOperationException("Initial host operation: " + reason); checks++; }
        static bool Conflict(Action action)
        { try { action(); return false; } catch (WorkflowConflictException) { return true; } }
        static bool Invalid(Action action)
        { try { action(); return false; } catch (ArgumentException) { return true; } }
        var path = Path.Combine(root, "initial-host-operation.db");
        var journal = new EventJournal(path);
        var store = new WorkflowStore(journal);
        var handler = new InitialHandler();
        var admission = new Admission();
        var runtime = new WorkflowRuntime(store, new WorkflowRegistry([new Module(handler),
            new OwnedModule()]))
            { InitialHostCommandAdmission = admission };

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
        WorkflowInitialHostOperationRequest Intent(string label, int steps = 4, int seconds = 120)
        {
            var proposal = new WorkflowInitialHostOperationRequest(
                new WorkflowSubmission(label + ".run", label + ".chat", "lead", "fixture:initial", "1",
                    "", null, J(new { }), J(new { }), StepLimit: steps, Caller: new(EventActorKind.User))
                { ActiveTimeLimitSeconds = seconds },
                "owner-scope." + label, "intent." + label, new string('0', 64),
                "host.consumer.generation1", handler.Descriptor.Id, handler.Descriptor.Version,
                J(new { value = label }), "Approved bounded fixture action")
                { HostContext = J(new { schemaVersion = 1, mode = "fixture", label }) };
            return proposal with { ClientIntentSha256 = ClientDigest(proposal) };
        }

        async Task<WorkflowRun> Drain(string id)
        {
            WorkflowRun run = store.Get(id);
            for (var i = 0; i < 4 && run.Status == WorkflowStatus.Queued; i++)
                run = await runtime.RunAsync(id);
            return run;
        }

        var ordinary = store.Submit(new WorkflowSubmission("baseline.run", "baseline.chat", "lead",
            "fixture:initial", "1", "An ordinary user turn.", null, J(new { }), J(new { })));
        var oldVersion = FormatVersion(path);
        bool ordinaryBytesOmitMarker;
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite }.ToString()))
        {
            db.Open();
            using var read = db.CreateCommand();
            read.CommandText = "SELECT submission,payload FROM workflow_runs WHERE id=$run;";
            read.Parameters.AddWithValue("$run", ordinary.Id);
            using var row = read.ExecuteReader();
            Check(row.Read(), "ordinary run is present for the compatibility check");
            using var submissionJson = JsonDocument.Parse(row.GetString(0));
            using var runJson = JsonDocument.Parse(row.GetString(1));
            ordinaryBytesOmitMarker = ordinary.Submission.InitialHostOperation is null &&
                !submissionJson.RootElement.TryGetProperty("initialHostOperation", out _) &&
                !runJson.RootElement.GetProperty("submission").TryGetProperty("initialHostOperation", out _);
        }
        Check(ordinaryBytesOmitMarker && !IndexExists(path) &&
            new WorkflowStore(new EventJournal(path)).Get(ordinary.Id).Id == ordinary.Id &&
            FormatVersion(path) == oldVersion,
            "ordinary persisted bytes omit the marker and reopen without upgrading the format");
        var injection = Intent("injected").Submission with
        {
            UserText = "A normal turn.",
            InitialHostOperation = new(1, "fake.request", "fake.effect", "fake.stamp", "fake summary")
        };
        Check(Invalid(() => store.Submit(injection)) && FormatVersion(path) == oldVersion,
            "ordinary submission rejects an asserted host marker without format mutation");
        var collision = Intent("collision") with
            { Submission = Intent("collision").Submission with { RequestId = ordinary.Id } };
        Check(Conflict(() => runtime.SubmitInitialHostOperation(collision)) &&
            FormatVersion(path) == oldVersion && !IndexExists(path),
            "a colliding run identity rolls back the format, source and receipt index together");

        var proposed = Intent("original");
        var receipt = runtime.SubmitInitialHostOperation(proposed);
        var accepted = store.Get(receipt.RunId);
        Check(FormatVersion(path) == 11 && IndexExists(path) &&
            accepted is { Status: WorkflowStatus.Queued, Steps: 1 } &&
            accepted.Effect is { State: WorkflowEffectState.Prepared } &&
            accepted.Submission.InitialHostOperation is { } marker &&
            marker.HostRequestId == receipt.RequestId && marker.EffectId == receipt.EffectId &&
            accepted.Submission.UserText == "" && accepted.Submission.AcceptedContent.Count == 0,
            "one transaction admits a real run and first Prepared effect with original receipt");
        var initialEvents = journal.ReadPage("original.chat").Events;
        Check(initialEvents.Any(e => e.Type == CerebralEventTypes.WorkflowHostOperation &&
                e.Actor.Kind == EventActorKind.User &&
                e.Projection.Human == HumanVisibility.Activity &&
                e.Data is { } activity &&
                activity.TryGetProperty("clientIntentSha256", out var clientDigest) &&
                clientDigest.GetString() == proposed.ClientIntentSha256 &&
                e.Content.SingleOrDefault() is TextContentPart { Text: "Approved bounded fixture action" }) &&
            initialEvents.Any(e => e.Type == CerebralEventTypes.ToolCall) &&
            initialEvents.All(e => e.Type != CerebralEventTypes.Message),
            "owner action is a typed activity and does not fabricate a first user message");
        Check(runtime.SubmitInitialHostOperation(proposed) == receipt &&
            runtime.FindInitialHostOperationByIntent(proposed.OriginScope, proposed.IntentKey,
                proposed.ClientIntentSha256)?.Receipt == receipt &&
            Conflict(() => runtime.FindInitialHostOperationByIntent(proposed.OriginScope,
                proposed.IntentKey, new string('b', 64))),
            "lost first response recovers one original RID and a divergent client digest refuses");
        var changedBody = proposed with { Arguments = J(new { value = "changed" }) };
        var changedRejected = false;
        try { runtime.SubmitInitialHostOperation(changedBody); }
        catch (UnauthorizedAccessException) { changedRejected = true; }
        Check(changedRejected && store.Get(receipt.RunId).Revision == accepted.Revision,
            "a copied digest with changed original arguments refuses before indexed replay");
        var completed = await Drain(receipt.RunId);
        Check(completed.Status == WorkflowStatus.Completed && handler.ExecuteCalls == 1 &&
            store.GetEffectResult(receipt.RunId, receipt.EffectId).State == WorkflowEffectState.Succeeded &&
            runtime.InspectInitialHostOperation(receipt.RunId, receipt.RequestId)?.Outcome ==
                WorkflowEffectState.Succeeded,
            "registered first command executes before the definition consumes its real result");
        var reopened = new WorkflowStore(new EventJournal(path));
        Check(reopened.FindHostCommandByIntent(proposed.OriginScope, proposed.IntentKey,
                proposed.ClientIntentSha256)?.Receipt == receipt &&
            reopened.Get(receipt.RunId).Submission.InitialHostOperation?.HostContext is not null,
            "reopen retains the original indexed intent and private inert context");
        var handoffCancellation = runtime.RequestInitialHostOperationCancellation(receipt.RunId,
            receipt.RequestId);
        Check(handoffCancellation is { Outcome: WorkflowEffectState.Succeeded,
                CancellationRequested: true } &&
            store.Get(receipt.RunId).Status == WorkflowStatus.Completed &&
            store.GetEffectResult(receipt.RunId, receipt.EffectId).State == WorkflowEffectState.Succeeded &&
            handler.ExecuteCalls == 1,
            "post-handoff cancellation records intent on the original receipt without rewriting its successful first effect");
        var cancelledRevision = store.Get(receipt.RunId).Revision;
        Check(runtime.RequestInitialHostOperationCancellation(receipt.RunId, receipt.RequestId)?
                .CancellationRequested == true &&
            store.Get(receipt.RunId).Revision == cancelledRevision,
            "repeating exact cancellation does not mutate the original receipt twice");

        var later = store.SubmitWithCommittedRootUserInput(new WorkflowSubmission("original.next",
            "original.chat", "lead", "fixture:initial", "1", "A real first human message.", null,
            J(new { }), J(new { }), Caller: new(EventActorKind.User)));
        Check(later.FirstRootUserInput is not null &&
            journal.ReadPage("original.chat").Events.Count(e => e.Type == CerebralEventTypes.Message) == 1,
            "the subsequent ordinary user message owns the first-root-input receipt");

        var serviceProposal = Intent("service-action");
        serviceProposal = serviceProposal with { Submission = serviceProposal.Submission with
            { Caller = new(EventActorKind.Service, "fixture.service") } };
        var serviceReceipt = runtime.SubmitInitialHostOperation(serviceProposal);
        Check(journal.ReadPage("service-action.chat").Events.Any(e =>
                e.Type == CerebralEventTypes.WorkflowHostOperation &&
                e.Actor is { Kind: EventActorKind.Service, Id: "fixture.service" } &&
                e.Projection.Human == HumanVisibility.Activity) &&
            journal.ReadPage("service-action.chat").Events.All(e => e.Type != CerebralEventTypes.Message) &&
            store.Get(serviceReceipt.RunId).Submission.Caller?.Kind == EventActorKind.Service,
            "a service-origin first action remains Service activity without a fabricated User commitment");

        var beforeBudget = FormatVersion(path);
        var shortBudget = Intent("short-budget", steps: 1);
        Check(Conflict(() => runtime.SubmitInitialHostOperation(shortBudget)) &&
            FormatVersion(path) == beforeBudget,
            "one-step proposal refuses before any first effect or format mutation");
        var shortTime = Intent("short-time", seconds: 60);
        Check(Conflict(() => runtime.SubmitInitialHostOperation(shortTime)) &&
            handler.ExecuteCalls == 1, "descriptor time plus original continuation remains reserved");
        var longHandler = new InitialHandler(timeoutSeconds: 600);
        var longRuntime = new WorkflowRuntime(store, new WorkflowRegistry([new Module(longHandler),
            new OwnedModule()]))
            { InitialHostCommandAdmission = admission };
        WorkflowEffect? longDispatched = null;
        longHandler.OnExecute = context => longDispatched = store.Get(context.RunId!).Effect;
        var defaultWindow = Intent("default-window", seconds: 600);
        var longReceipt = longRuntime.SubmitInitialHostOperation(defaultWindow);
        _ = await longRuntime.RunAsync(longReceipt.RunId);
        Check(longDispatched is { State: WorkflowEffectState.Dispatched,
                ReservedExecutionMilliseconds: 540_000 } && longDispatched.Id == longReceipt.EffectId &&
            longHandler.ExecuteCalls == 1 &&
            store.Get(longReceipt.RunId).ActiveMilliseconds < 540_000,
            "the registered 600-second maximum uses a real 540-second first-effect cap and retains 60 seconds for continuation");
        var mediumHandler = new InitialHandler(timeoutSeconds: 120);
        var mediumRuntime = new WorkflowRuntime(store, new WorkflowRegistry([new Module(mediumHandler),
            new OwnedModule()]))
            { InitialHostCommandAdmission = admission };
        WorkflowEffect? mediumDispatched = null;
        mediumHandler.OnExecute = context => mediumDispatched = store.Get(context.RunId!).Effect;
        var mediumReceipt = mediumRuntime.SubmitInitialHostOperation(Intent("medium-window", seconds: 900));
        _ = await mediumRuntime.RunAsync(mediumReceipt.RunId);
        Check(mediumDispatched is { State: WorkflowEffectState.Dispatched,
                ReservedExecutionMilliseconds: 120_000 } && mediumDispatched.Id == mediumReceipt.EffectId &&
            mediumHandler.ExecuteCalls == 1,
            "a shorter registered descriptor retains its own 120-second execution maximum");
        var oversizedCandidate = Intent("large-context") with
            { HostContext = J(new { value = new string('x', WorkflowInitialHostOperationContract.MaximumContextBytes) }) };
        var oversized = oversizedCandidate with { ClientIntentSha256 = ClientDigest(oversizedCandidate) };
        Check(Invalid(() => runtime.SubmitInitialHostOperation(oversized)) && handler.ExecuteCalls == 1,
            "oversized private context refuses without provider work");

        var attachedSource = Intent("attached-source") with { Submission = Intent("attached-source").Submission with
        {
            DefinitionId = ConversationWorkflowContract.DefinitionId,
            DefinitionVersion = ConversationWorkflowContract.DefinitionVersion,
            ProjectId = "fixture.project"
        } };
        var attachedSourceReceipt = runtime.SubmitInitialHostOperation(attachedSource);
        var attachedSourceRun = store.Get(attachedSourceReceipt.RunId);
        var attachedCollaboration = new CollaborationStore(journal);
        const string attachedChat = "attached-target.chat";
        attachedCollaboration.RegisterOwnedCoordinator(attachedSourceRun.Id, attachedChat,
            attachedSourceRun.Submission.ProfileId);
        ConversationSummary AttachedSourceSummary() => new(attachedSourceRun.Submission.ConversationId,
            "Source", attachedSourceRun.Submission.ProfileId, attachedSourceRun.Submission.ProjectId,
            attachedSourceRun.Id, attachedSourceRun.Status, DateTimeOffset.UtcNow);
        ConversationSummary AttachedTargetSummary() => new(attachedChat, "Coordinator",
            attachedSourceRun.Submission.ProfileId, attachedSourceRun.Submission.ProjectId, "",
            WorkflowStatus.Queued, DateTimeOffset.UtcNow);
        var attachedTask = attachedCollaboration.Submit(new CollaborationTaskRequest("attached-task.request",
            attachedSourceRun.Submission.ConversationId, attachedChat,
            "Execute the original attached attempt.", [], []),
            AttachedSourceSummary(), AttachedTargetSummary(), null, attachedSourceRun.Id);
        WorkflowInitialHostOperationRequest AttachedChild(string label, CollaborationTask task)
        {
            var candidate = Intent(label) with { Submission = Intent(label).Submission with
            {
                RequestId = task.AttemptId, ConversationId = attachedChat,
                DefinitionId = ConversationWorkflowContract.DefinitionId,
                DefinitionVersion = ConversationWorkflowContract.DefinitionVersion,
                ProjectId = attachedSourceRun.Submission.ProjectId,
                Caller = new(EventActorKind.Service, "cerebral.collaboration")
            } };
            return candidate with { ClientIntentSha256 = ClientDigest(candidate) };
        }
        var attachedChild = AttachedChild("attached-child", attachedTask);
        var attachedReceipt = runtime.SubmitInitialHostOperation(attachedChild);
        var attached = attachedCollaboration.Get(attachedTask.Id);
        Check(attached.TargetRunId == attachedTask.AttemptId && attached.TargetRunRevision == 1 &&
            attached.Revision == attachedTask.Revision + 1 &&
            attachedCollaboration.ReadEvents(attachedTask.Id).Events.Count(item => item.Type == "attempt.attached") == 1 &&
            store.Get(attachedReceipt.RunId).Effect is { State: WorkflowEffectState.Prepared },
            "the real attempt attaches in the same acceptance commit before its child becomes ready");
        var observedAttachedAtExecute = false;
        handler.OnExecute = context =>
        {
            if (context.RunId == attachedReceipt.RunId)
                observedAttachedAtExecute = attachedCollaboration.Get(attachedTask.Id).TargetRunId == context.RunId;
        };
        var attachedCompleted = await runtime.RunAsync(attachedReceipt.RunId);
        handler.OnExecute = null;
        Check(attachedCompleted.Status == WorkflowStatus.Completed && observedAttachedAtExecute &&
            attachedCollaboration.Get(attachedTask.Id).TargetRunId == attachedReceipt.RunId,
            "the actual first handler observes its own attached task without a later AttachAttempt call");
        var cancelledTask = attachedCollaboration.Submit(new CollaborationTaskRequest("attached-cancelled.request",
            attachedSourceRun.Submission.ConversationId, attachedChat,
            "Refuse a changed original attempt.", [], []),
            AttachedSourceSummary(), AttachedTargetSummary(), null, attachedSourceRun.Id);
        cancelledTask = attachedCollaboration.RequestCancel(cancelledTask.Id, cancelledTask.Revision);
        var cancelledChild = AttachedChild("attached-cancelled", cancelledTask);
        var cancelledTargetRevision = journal.GetRevision(attachedChat);
        var cancelledTaskEventCount = attachedCollaboration.ReadEvents(cancelledTask.Id).Events.Count;
        Check(Conflict(() => runtime.SubmitInitialHostOperation(cancelledChild)) &&
            store.TryGet(cancelledTask.AttemptId) is null &&
            store.FindHostCommandByIntent(cancelledChild.OriginScope, cancelledChild.IntentKey,
                cancelledChild.ClientIntentSha256) is null &&
            journal.GetRevision(attachedChat) == cancelledTargetRevision &&
            attachedCollaboration.Get(cancelledTask.Id).Revision == cancelledTask.Revision &&
            attachedCollaboration.Get(cancelledTask.Id).TargetRunId is null &&
            attachedCollaboration.ReadEvents(cancelledTask.Id).Events.Count == cancelledTaskEventCount,
            "a cancelled original attempt rolls back its initial run, intent index and attachment together");

        var refused = Intent("refused");
        var refusedReceipt = runtime.SubmitInitialHostOperation(refused);
        admission.AllowDispatch = false;
        var calls = handler.ExecuteCalls;
        var rejected = await Drain(refusedReceipt.RunId);
        Check(rejected.Status == WorkflowStatus.Failed && handler.ExecuteCalls == calls &&
            rejected.Effect is null &&
            store.GetEffectResult(refusedReceipt.RunId, refusedReceipt.EffectId).State ==
                WorkflowEffectState.RejectedBeforeDispatch &&
            runtime.InspectInitialHostOperation(refusedReceipt.RunId, refusedReceipt.RequestId)?.Outcome ==
                WorkflowEffectState.RejectedBeforeDispatch,
            "confirmed pre-dispatch refusal retains the original result and completes unsuccessfully without provider entry");
        var refusedRevision = store.Get(refusedReceipt.RunId).Revision;
        var refusedReadback = runtime.RequestInitialHostOperationCancellation(refusedReceipt.RunId,
            refusedReceipt.RequestId);
        Check(refusedReadback is { Outcome: WorkflowEffectState.RejectedBeforeDispatch,
                CancellationRequested: false } &&
            store.Get(refusedReceipt.RunId).Revision == refusedRevision &&
            store.GetEffectResult(refusedReceipt.RunId, refusedReceipt.EffectId).State ==
                WorkflowEffectState.RejectedBeforeDispatch && handler.ExecuteCalls == calls,
            "cancelling an already rejected original reads its settled receipt without a new mutation or provider entry");
        admission.AllowDispatch = true;
        var following = store.Submit(new WorkflowSubmission("refused.next", "refused.chat", "lead",
            "fixture:initial", "1", "A later human turn.", null, J(new { }), J(new { })));
        Check(following.Status == WorkflowStatus.Queued,
            "a known refusal leaves the real conversation available for a later human turn");

        var cancelled = Intent("scoped-cancel");
        var cancelledReceipt = runtime.SubmitInitialHostOperation(cancelled);
        runtime.RequestInitialHostOperationCancellation(cancelledReceipt.RunId, cancelledReceipt.RequestId);
        var afterCancel = await Drain(cancelledReceipt.RunId);
        Check(afterCancel.Status == WorkflowStatus.Failed && handler.ExecuteCalls == calls &&
            runtime.InspectInitialHostOperation(cancelledReceipt.RunId,
                cancelledReceipt.RequestId)?.CancellationRequested == true,
            "invocation cancellation before dispatch is a durable no-provider rejection");

        handler.ReturnUnknown = true;
        var uncertain = Intent("uncertain");
        var unknownReceipt = runtime.SubmitInitialHostOperation(uncertain);
        var waiting = await Drain(unknownReceipt.RunId);
        Check(waiting.Status == WorkflowStatus.Waiting &&
            waiting.Effect?.State == WorkflowEffectState.Unknown &&
            runtime.InspectInitialHostOperation(unknownReceipt.RunId, unknownReceipt.RequestId)?.Outcome ==
                WorkflowEffectState.Unknown,
            "uncertain original effect remains held with its exact identity");
        var cancellation = runtime.RequestInitialHostOperationCancellation(unknownReceipt.RunId,
            unknownReceipt.RequestId);
        Check(cancellation?.CancellationRequested == true &&
            store.Get(unknownReceipt.RunId).Status == WorkflowStatus.Waiting,
            "scoped cancellation records intent without claiming an unknown provider stopped");

        var ownedSource = Intent("owned-source") with { Submission = Intent("owned-source").Submission with
            { DefinitionId = ConversationWorkflowContract.DefinitionId,
                DefinitionVersion = ConversationWorkflowContract.DefinitionVersion,
                ProjectId = "fixture.project" } };
        var ownedSourceReceipt = runtime.SubmitInitialHostOperation(ownedSource);
        var sourceRun = store.Get(ownedSourceReceipt.RunId);
        var collaboration = new CollaborationStore(journal);
        const string ownedTargetChat = "owned-target.chat";
        collaboration.RegisterOwnedCoordinator(sourceRun.Id, ownedTargetChat,
            sourceRun.Submission.ProfileId);
        var task = collaboration.Submit(new CollaborationTaskRequest("owned-task.request",
                sourceRun.Submission.ConversationId, ownedTargetChat,
                "Perform the exact bounded synthetic check.", [], []),
            new(sourceRun.Submission.ConversationId, "Source", sourceRun.Submission.ProfileId,
                sourceRun.Submission.ProjectId, sourceRun.Id, sourceRun.Status, DateTimeOffset.UtcNow),
            new(ownedTargetChat, "Coordinator", sourceRun.Submission.ProfileId,
                sourceRun.Submission.ProjectId, "", WorkflowStatus.Queued, DateTimeOffset.UtcNow),
            null, sourceRun.Id);
        Check(collaboration.FindByRequestId(task.Request.RequestId)?.Id == task.Id &&
            task.SourceRunId == sourceRun.Id && task.TargetRunId is null,
            "the linked admission uses the real owned collaboration task and original source");
        var cancelledSource = runtime.RequestInitialHostOperationCancellation(
            ownedSourceReceipt.RunId, ownedSourceReceipt.RequestId);
        var sourceOutcome = store.GetEffectResult(ownedSourceReceipt.RunId,
            ownedSourceReceipt.EffectId).State;
        var targetBefore = journal.GetRevision(ownedTargetChat);
        var linkedCandidate = Intent("owned-target");
        linkedCandidate = linkedCandidate with { Submission = linkedCandidate.Submission with
            { RequestId = task.AttemptId, ConversationId = ownedTargetChat,
                DefinitionId = ConversationWorkflowContract.DefinitionId,
                DefinitionVersion = ConversationWorkflowContract.DefinitionVersion,
                ProjectId = sourceRun.Submission.ProjectId,
                Caller = new(EventActorKind.Service, "cerebral.collaboration") } };
        var linked = linkedCandidate with { ClientIntentSha256 = ClientDigest(linkedCandidate) };
        Check(cancelledSource?.CancellationRequested == true &&
            Conflict(() => runtime.SubmitInitialHostOperation(linked)) &&
            store.TryGet(task.AttemptId) is null &&
            store.FindHostCommandByIntent(linked.OriginScope, linked.IntentKey,
                linked.ClientIntentSha256) is null &&
            journal.GetRevision(ownedTargetChat) == targetBefore &&
            store.GetEffectResult(ownedSourceReceipt.RunId, ownedSourceReceipt.EffectId).State ==
                sourceOutcome,
            "cancellation of the original source serializes before linked initial acceptance without changing its result");
        var unknownRevision = store.Get(unknownReceipt.RunId).Revision;
        var reconciled = await runtime.ReconcileConfirmedAsync(unknownReceipt.RunId,
            unknownRevision, unknownReceipt.EffectId);
        Check(reconciled.Effect?.State == WorkflowEffectState.Succeeded &&
            admission.Reconciliations == 1 && handler.ReconcileCalls == 1 &&
            handler.ExecuteCalls == calls + 1 &&
            runtime.InspectInitialHostOperation(unknownReceipt.RunId,
                unknownReceipt.RequestId)?.CancellationRequested == true,
            "explicit original-effect reconciliation retains cancellation intent and never re-executes the command");
        return checks;
    }

    private sealed class Admission : IWorkflowInitialHostCommandAdmission
    {
        public bool AllowDispatch { get; set; } = true;
        public int Reconciliations { get; private set; }
        public void RequireLookupScope(string scope)
        { if (!scope.StartsWith("owner-scope.", StringComparison.Ordinal)) throw new UnauthorizedAccessException(); }
        public void RequireReadScope(WorkflowRun run, string origin)
        { if (run.Submission.ProfileId != "lead" || origin != "host.consumer.generation1") throw new UnauthorizedAccessException(); }
        public void RequireOriginalProposalDigest(WorkflowInitialHostOperationRequest request)
        { if (request.ClientIntentSha256 != ClientDigest(request)) throw new UnauthorizedAccessException(); }
        public string CaptureAdmissionStamp(WorkflowInitialHostOperationRequest request,
            WorkflowDefinitionDescriptor definition, WorkflowCommandDescriptor command) =>
            request.ClientIntentSha256 == ClientDigest(request) &&
                request.Submission.Caller is ({ Kind: EventActorKind.User } or
                    { Kind: EventActorKind.Service, Id: "fixture.service" } or
                    { Kind: EventActorKind.Service, Id: "cerebral.collaboration" })
                ? "binding1" : throw new UnauthorizedAccessException();
        public bool MatchesAdmissionStamp(WorkflowRun candidate,
            WorkflowInitialHostOperationMarker marker, string stamp) =>
            stamp == "binding1" && marker.AdmissionStamp == stamp &&
            candidate.Submission.ProfileId == "lead" &&
            candidate.Effect?.Id == marker.EffectId;
        public ValueTask RequireCurrentDispatchAsync(WorkflowRun run,
            WorkflowInitialHostOperationMarker marker, WorkflowCommandDescriptor command,
            CancellationToken cancellationToken) => AllowDispatch
                ? ValueTask.CompletedTask : throw new UnauthorizedAccessException("Synthetic retired binding.");
        public ValueTask RequireOriginalReconciliationAsync(WorkflowRun run,
            WorkflowInitialHostOperationMarker marker, WorkflowCommandDescriptor command,
            CancellationToken cancellationToken)
        { Reconciliations++; return ValueTask.CompletedTask; }
    }

    private sealed class InitialHandler(int timeoutSeconds = 10) : IWorkflowCommandHandler
    {
        public bool ReturnUnknown { get; set; }
        public Action<WorkflowCommandContext>? OnExecute { get; set; }
        public int ExecuteCalls { get; private set; }
        public int ReconcileCalls { get; private set; }
        public WorkflowCommandDescriptor Descriptor { get; } = new("fixture:initial-command", 1,
            "Synthetic first host effect", J(new { type = "object" }), J(new { type = "object" }), [],
            TimeoutSeconds: timeoutSeconds);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
            CancellationToken cancellationToken)
        {
            ExecuteCalls++;
            OnExecute?.Invoke(context);
            return Task.FromResult(ReturnUnknown
                ? new WorkflowCommandResult(WorkflowEffectState.Unknown,
                    Error: "Synthetic uncertain original effect.")
                : new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    J(new { observed = context.EffectId })));
        }
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context,
            CancellationToken cancellationToken)
        {
            ReconcileCalls++;
            if (context.PreviousEffect is not { State: WorkflowEffectState.Unknown } previous ||
                previous.Id != context.EffectId)
                throw new InvalidOperationException("Reconciliation lost the exact original effect.");
            return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                J(new { observed = context.EffectId })));
        }
    }

    private sealed class InitialDefinition : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new("fixture:initial", "1",
            "Synthetic initial effect and ordinary turn", J(new { type = "object" }), []);
        public WorkflowStep Advance(WorkflowRun snapshot)
        {
            if (snapshot.Signal.Kind == WorkflowSignalKind.Start)
                return new(J(new { phase = "ordinary" }), new CompleteWorkflow(J(new { ordinary = true })));
            if (snapshot.Signal.Kind != WorkflowSignalKind.EffectResult)
                throw new InvalidOperationException("The first effect did not produce its original result.");
            var state = JsonSerializer.Deserialize<WorkflowCommandResult>(
                snapshot.Signal.Data.GetRawText(), SignalJson)?.State;
            var success = state == WorkflowEffectState.Succeeded;
            return new(J(new { phase = "initial-finished" }),
                new CompleteWorkflow(J(new { initial = true, state = state?.ToString() }),
                    Success: success, Error: success ? null : "The original initial operation did not succeed."));
        }
    }

    private sealed class Module(InitialHandler handler) : IWorkflowModule
    {
        public string Id => "fixture";
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; } = [new InitialDefinition()];
        public IReadOnlyList<IWorkflowCommandHandler> Commands { get; } = [handler];
    }

    private sealed class OwnedModule : IWorkflowModule
    {
        public string Id => ConversationWorkflowContract.ModuleId;
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; } = [new OwnedInitialDefinition()];
        public IReadOnlyList<IWorkflowCommandHandler> Commands { get; } = [];
    }

    private sealed class OwnedInitialDefinition : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new(
            ConversationWorkflowContract.DefinitionId,
            ConversationWorkflowContract.DefinitionVersion,
            "Synthetic registered built-in identity for owned admission",
            J(new { type = "object" }), []);
        public WorkflowStep Advance(WorkflowRun snapshot) =>
            new(J(new { phase = "owned-fixture" }),
                new CompleteWorkflow(J(new { owned = true })));
    }
}
