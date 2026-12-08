using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

public sealed partial class WorkflowStore
{
    internal static int InitialExecutionWindow(WorkflowSubmission submission,
        long activeMilliseconds, int descriptorTimeoutSeconds)
    {
        var remaining = submission.ActiveTimeLimitSeconds * 1000L - activeMilliseconds -
            HostContinuationMilliseconds;
        return (int)Math.Max(0, Math.Min(descriptorTimeoutSeconds * 1000L, remaining));
    }

    private static string InitialHostIntentSha256(WorkflowInitialHostOperationRequest request,
        WorkflowSubmission accepted, WorkflowInitialHostOperationMarker marker)
    {
        var value = Serialize(new { request.OriginScope, request.IntentKey, request.ClientIntentSha256,
            request.Origin, request.CommandId, request.CommandVersion, request.Arguments,
            request.HostProvenance, request.ActionSummary, accepted, marker });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static void ValidateInitialActionSummary(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > WorkflowInitialHostOperationContract.MaximumActionSummaryCharacters ||
            value.Any(char.IsControl))
            throw new ArgumentException("The host action summary is missing or contains control characters.");
        try
        {
            if (StrictHostUtf8.GetByteCount(value) > WorkflowInitialHostOperationContract.MaximumActionSummaryBytes)
                throw new ArgumentException("The host action summary exceeds its UTF-8 bound.");
        }
        catch (EncoderFallbackException error)
        { throw new ArgumentException("The host action summary contains invalid Unicode.", error); }
    }

    private static void RequireInitialHostFormat(SqliteConnection connection, SqliteTransaction transaction)
    {
        RequireHostIntentFormat(connection, transaction);
        using var query = EventJournal.Command(connection, transaction, "PRAGMA user_version;");
        if (Convert.ToInt32(query.ExecuteScalar()) is 11 or 12 or 13) return;
        using var mark = EventJournal.Command(connection, transaction, "PRAGMA user_version = 11;");
        mark.ExecuteNonQuery();
    }

    private static void RequireAdmissionHostIntentLayout(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var header = EventJournal.Command(connection, transaction, "PRAGMA user_version;");
        var version = Convert.ToInt64(header.ExecuteScalar());
        using var table = EventJournal.Command(connection, transaction,
            "SELECT type FROM main.sqlite_schema WHERE name='workflow_host_intents' COLLATE BINARY;");
        var kind = table.ExecuteScalar();
        if (version is < 6 or > 13 || (version >= 10 ? kind as string != "table" : kind is not null))
            throw EpochDenied(Mutation(transaction).Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.BindingInvalid);
    }
    private static void ValidateInitialHostMarker(WorkflowRun run)
    {
        if (run.Submission.InitialHostOperation is not { } marker) return;
        var entry = HostEntries(run).SingleOrDefault(x => x.RequestId == marker.HostRequestId);
        if (marker.SchemaVersion != WorkflowInitialHostOperationContract.SchemaVersion ||
            entry is null || entry.EffectId != marker.EffectId ||
            run.Submission.UserText.Length != 0 || run.Submission.AcceptedContent.Count != 0)
            throw new InvalidDataException("The retained first host operation lost its exact identity or shape.");
        Identifier(marker.AdmissionStamp, nameof(marker.AdmissionStamp), 256);
        ValidateInitialActionSummary(marker.ActionSummary);
        _ = FreezeHostContext(marker.HostContext);
    }

    /// <summary>The registered first command, owner activity, run, receipt and unique intent
    /// reference commit together. The comparison callback may inspect captured values only.</summary>
    public WorkflowHostCommandReceipt SubmitInitialHostOperation(WorkflowInitialHostOperationRequest request,
        WorkflowCommandDescriptor command, string admissionStamp,
        Func<WorkflowRun, WorkflowInitialHostOperationMarker, string, bool> matchesAdmissionStamp)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(matchesAdmissionStamp);
        ValidateInitialHostSubmission(request.Submission);
        Identifier(request.OriginScope, nameof(request.OriginScope), 256);
        Identifier(request.IntentKey, nameof(request.IntentKey));
        ValidateClientIntentSha256(request.ClientIntentSha256);
        Identifier(request.Origin, nameof(request.Origin), 256);
        Identifier(request.CommandId, nameof(request.CommandId), 256);
        Identifier(admissionStamp, nameof(admissionStamp), 256);
        ValidateInitialActionSummary(request.ActionSummary);
        BoundedJson(request.Arguments, nameof(request.Arguments));
        if (command.Id != request.CommandId || command.Version != request.CommandVersion ||
            command.TimeoutSeconds is < 1 or > 3600 || !Enum.IsDefined(command.ReplayPolicy))
            throw new ArgumentException("The exact registered initial command descriptor is required.");
        request = request with { Submission = Freeze(request.Submission), Arguments = request.Arguments.Clone(),
            HostProvenance = FreezeHostProvenance(request.HostProvenance),
            HostContext = FreezeHostContext(request.HostContext) };
        var frozen = request;
        return AdmissionTransact((connection, transaction) =>
        {
            GuardMutation(connection, transaction, frozen.Submission.RequestId);
            if (Admission.IsLegacy) RequireInitialHostFormat(connection, transaction);
            if (!Admission.IsLegacy) RequireAdmissionHostIntentLayout(connection, transaction);
            var prior = FindHostIntent(connection, transaction, frozen.OriginScope, frozen.IntentKey);
            if (prior is not null)
            {
                GuardMutation(connection, transaction, prior.Value.Run);
                if (prior.Value.Entry.ClientIntentSha256 != frozen.ClientIntentSha256 ||
                    prior.Value.Entry.Origin != frozen.Origin ||
                    prior.Value.Run.Submission.InitialHostOperation is not { } priorMarker ||
                    priorMarker.HostRequestId != prior.Value.Entry.RequestId ||
                    priorMarker.EffectId != prior.Value.Entry.EffectId)
                    throw Conflict("Initial host intent belongs to different original input.");
                return Receipt(prior.Value.Run, prior.Value.Entry);
            }
            if (Read(connection, transaction, frozen.Submission.RequestId) is not null)
                throw Conflict("The initial operation run ID already belongs to another admission.");
            using (var active = EventJournal.Command(connection, transaction, $"""
                SELECT EXISTS(SELECT 1 FROM workflow_runs WHERE conversation_id=$conversation
                    AND ({EpochEligibility(Admission, "workflow_runs")})
                    AND status NOT IN ('Completed','Failed','Cancelled'));
                """))
            {
                active.Parameters.AddWithValue("$conversation", frozen.Submission.ConversationId);
                if ((long)active.ExecuteScalar()! != 0)
                    throw Conflict("Conversation already has active work.");
            }
            var accepted = frozen.Submission;
            if (!Admission.IsLegacy)
            {
                var preview = PreviewFreshBinding(connection, transaction, accepted);
                ValidateCollaborationAdmission(connection, transaction, preview);
                RefuseCancelledInitialSource(connection, transaction, preview);
                ValidateParent(connection, transaction, preview);
                BeginFreshAdmission(connection, transaction, accepted);
                GuardFreshBinding(transaction, accepted);
                RequireInitialHostFormat(connection, transaction);
            }
            var project = BindConversation(connection, transaction, accepted.ConversationId,
                accepted.ProfileId, accepted.ProjectId);
            accepted = accepted with { ProjectId = project };
            ValidateCollaborationAdmission(connection, transaction, accepted);
            RefuseCancelledInitialSource(connection, transaction, accepted);
            ValidateParent(connection, transaction, accepted);
            // Descriptor timeout is a maximum. The first execution may use a shorter
            // accepted window while preserving one full continuation window.
            if (accepted.EffectiveStepLimit < 2 ||
                InitialExecutionWindow(accepted, 0, command.TimeoutSeconds) < 1)
                throw Conflict("The initial command and original continuation lack admitted step or time budget.");
            var hostRequestId = Guid.NewGuid().ToString("N");
            var effectId = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var marker = new WorkflowInitialHostOperationMarker(
                WorkflowInitialHostOperationContract.SchemaVersion, hostRequestId, effectId,
                admissionStamp, frozen.ActionSummary) { HostContext = frozen.HostContext?.Clone() };
            accepted = accepted with { ConversationSequence = EventJournal.ReadRevision(connection,
                transaction, accepted.ConversationId), InitialHostOperation = marker };
            var digest = InitialHostIntentSha256(frozen, accepted, marker);
            var entry = new WorkflowHostCommandEntry(hostRequestId, frozen.OriginScope, frozen.Origin,
                frozen.IntentKey, frozen.ClientIntentSha256, digest, effectId, 1, now)
                { HostProvenance = frozen.HostProvenance?.Clone() };
            var run = new WorkflowRun { Id = accepted.RequestId, Submission = accepted,
                Revision = 1, CreatedAt = now, UpdatedAt = now, Steps = 1,
                HostCommands = [entry], Effect = new(effectId, command.Id, command.Version,
                    frozen.Arguments.Clone(), command.ReplayPolicy, WorkflowEffectState.Prepared) };
            ValidateHostEntries(run, reserveSettlement: true);
            ValidateInitialHostMarker(run);
            if (Encoding.UTF8.GetByteCount(Serialize(run)) > MaximumRunBytes - MaximumOutcomeExpansionBytes)
                throw new ArgumentException("The initial operation cannot retain its result and continuation headroom.");
            FinalizeFreshAdmission(transaction, accepted);
            if (!matchesAdmissionStamp(run, marker, admissionStamp))
                throw Conflict("The initial host admission changed before commit.");
            var actor = accepted.Caller!;
            var source = actor.Kind switch
            {
                EventActorKind.User => new EventProvenance(EventSourceKind.User),
                EventActorKind.Agent => new EventProvenance(EventSourceKind.Agent, AgentId: actor.Id),
                _ => new EventProvenance(EventSourceKind.Service, actor.Id)
            };
            Append(connection, transaction, run, CerebralEventTypes.WorkflowHostOperation, actor,
                [new TextContentPart(frozen.ActionSummary)],
                new(ModelInclusion.OnDemand, HumanVisibility.Activity), source,
                Element(new { hostRequestId, effectId, kind = actor.Kind.ToString(),
                    actionSummary = frozen.ActionSummary,
                    clientIntentSha256 = frozen.ClientIntentSha256, intentSha256 = digest }));
            if (!string.IsNullOrEmpty(accepted.AssignmentText))
                Append(connection, transaction, run, "workflow.assignment",
                    new(EventActorKind.Service, "cerebral.engine"),
                    [new TextContentPart(accepted.AssignmentText)],
                    new(ModelInclusion.Required, HumanVisibility.Hidden),
                    new(EventSourceKind.Service, "cerebral.engine"));
            Append(connection, transaction, run, CerebralEventTypes.ToolCall,
                new(EventActorKind.Service, "cerebral.engine"), [],
                new(ModelInclusion.Required, HumanVisibility.Activity),
                new(EventSourceKind.Service, "cerebral.engine"),
                Element(new { callId = effectId, hostRequestId, intentKey = frozen.IntentKey,
                    origin = frozen.Origin, intentSha256 = digest,
                    toolName = command.Id, commandVersion = command.Version,
                    arguments = frozen.Arguments }));
            Write(connection, transaction, run, insert: true);
            Transition(connection, transaction, run, "initial-host-operation.accepted");
            using var index = EventJournal.Command(connection, transaction, """
                INSERT INTO workflow_host_intents(origin_scope,intent_key,client_sha256,run_id,request_id,effect_id)
                VALUES($scope,$intent,$digest,$run,$request,$effect);
                """);
            index.Parameters.AddWithValue("$scope", frozen.OriginScope);
            index.Parameters.AddWithValue("$intent", frozen.IntentKey);
            index.Parameters.AddWithValue("$digest", frozen.ClientIntentSha256);
            index.Parameters.AddWithValue("$run", run.Id);
            index.Parameters.AddWithValue("$request", hostRequestId);
            index.Parameters.AddWithValue("$effect", effectId);
            index.ExecuteNonQuery();
            if (accepted.Caller is { Kind: EventActorKind.Service, Id: "cerebral.collaboration" })
                _ = CollaborationStore.AttachInitialAttemptInTransaction(connection, transaction, run);
            return Receipt(Freeze(run), entry);
        });
    }

    /// <summary>The source's first host receipt is the only effect identity consulted here.
    /// This transaction serializes a new linked admission with cancellation of that source.</summary>
    private static void RefuseCancelledInitialSource(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowSubmission accepted)
    {
        if (accepted.Caller is not { Kind: EventActorKind.Service, Id: "cerebral.collaboration" })
            return;
        using var query = EventJournal.Command(connection, transaction,
            "SELECT payload FROM collaboration_tasks WHERE attempt_id=$attempt;");
        query.Parameters.AddWithValue("$attempt", accepted.RequestId);
        var task = query.ExecuteScalar() is string json ?
            Deserialize<Cerebral.Contracts.Collaboration.CollaborationTask>(json) :
            throw Conflict("The linked collaboration source is unavailable.");
        if (task.SourceRunId is not { } sourceId) return;
        var source = Required(connection, transaction, sourceId);
        if (source.Submission.InitialHostOperation is not { } marker) return;
        ValidateHostEntries(source);
        ValidateInitialHostMarker(source);
        var original = HostEntries(source).Single(x => x.RequestId == marker.HostRequestId);
        if (original.EffectId != marker.EffectId)
            throw new InvalidDataException("The linked original host effect changed.");
        if (original.CancellationRequested)
            throw Conflict("The original host operation was cancelled before linked admission.");
    }

    /// <summary>Only exact still-Prepared work can prove no provider dispatch. A known
    /// refusal is an original effect result for the trusted definition to consume.</summary>
    public WorkflowRun RefusePreparedInitialHostOperation(string runId, string effectId, string reason) =>
        AdmissionTransact((connection, transaction) => RefusePreparedInitialInTransaction(
            connection, transaction, runId, effectId, reason, cancellationRequested: false));

    private static WorkflowRun RefusePreparedInitialInTransaction(SqliteConnection connection,
        SqliteTransaction transaction, string runId, string effectId, string reason,
        bool cancellationRequested)
    {
            Text(reason, nameof(reason), 2048, required: true);
            var run = Required(connection, transaction, runId);
            GuardMutation(connection, transaction, run);
            var marker = run.Submission.InitialHostOperation;
            if (marker is null || marker.EffectId != effectId || run.CancelRequested ||
                run.Effect is not { State: WorkflowEffectState.Prepared } effect || effect.Id != effectId ||
                run.Status is not (WorkflowStatus.Running or WorkflowStatus.Queued))
                throw Conflict("Only the original un-dispatched initial effect can be refused.");
            var entries = HostEntries(run).ToArray();
            if (entries.Length != 1 || entries[0].RequestId != marker.HostRequestId ||
                entries[0].EffectId != effectId || entries[0].Outcome is not null)
                throw Conflict("The original initial host intent changed.");
            var result = new WorkflowCommandResult(WorkflowEffectState.RejectedBeforeDispatch, Error: reason);
            entries[0] = entries[0] with { Outcome = result.State, Refusal = reason,
                CancellationRequested = cancellationRequested || entries[0].CancellationRequested };
            run = run with { Effect = effect with { State = result.State, Error = reason },
                Signal = new(WorkflowSignalKind.EffectResult, Element(result)),
                HostCommands = entries, Status = WorkflowStatus.Queued, WaitingReason = null, Error = reason };
            ValidateHostEntries(run);
            using (var retain = EventJournal.Command(connection, transaction, """
                INSERT INTO workflow_effect_results(effect_id,run_id,result) VALUES($effect,$run,$result);
                """))
            {
                retain.Parameters.AddWithValue("$effect", effectId);
                retain.Parameters.AddWithValue("$run", runId);
                retain.Parameters.AddWithValue("$result", Serialize(result));
                retain.ExecuteNonQuery();
            }
            Append(connection, transaction, run, CerebralEventTypes.ToolResult,
                new(EventActorKind.Tool, effect.CommandId),
                [new StructuredContentPart("workflow.command.result", Element(result))],
                new(ModelInclusion.Evidence, HumanVisibility.Activity),
                new(EventSourceKind.Tool, effect.CommandId),
                Element(new ToolResultData(effectId, effect.CommandId, false, Error: reason)));
            return Save(connection, transaction, run, "initial-host-operation.refused");
    }

    /// <summary>Cancellation is limited to this original invocation. An uncertain provider
    /// remains owned until its exact outcome is reconciled.</summary>
    public WorkflowRun RequestInitialHostOperationCancellation(string runId, string requestId) =>
        RequestInitialHostOperationCancellationWithTransition(runId, requestId).Run;

    internal (WorkflowRun Run, bool CancellationCommitted, string? LinkedRunId,
        string? LinkedEffectId) RequestInitialHostOperationCancellationWithTransition(
        string runId, string requestId, WorkflowInitialCancellationCapture? capture = null,
        IWorkflowInitialHostCancellationLink? link = null) =>
        AdmissionTransact<(WorkflowRun Run, bool CancellationCommitted, string? LinkedRunId,
            string? LinkedEffectId)>((connection, transaction) =>
        {
            var run = Required(connection, transaction, runId);
            GuardMutation(connection, transaction, run);
            var marker = run.Submission.InitialHostOperation ??
                throw Conflict("The run has no initial host operation.");
            var entry = HostEntries(run).SingleOrDefault(x => x.RequestId == requestId) ??
                throw new KeyNotFoundException("The initial host intent was not found.");
            if (marker.HostRequestId != requestId || entry.EffectId != marker.EffectId)
                throw Conflict("The initial host identity changed.");
            CollaborationTask? task = null;
            if (capture is not null &&
                link is null)
                throw Conflict("The original linked initial source proof is unavailable.");
            if (capture is not null)
            {
                ValidateInitialHostMarker(run);
                ValidateHostEntries(run);
                // Resolve the actual possible linked mutation before invoking the host matcher.
                // This is a transaction-local read, not discovery, provider reconciliation or a grant.
                Text(capture.CoordinateRequestId, nameof(capture.CoordinateRequestId), 128, required: true);
                using (var preflight = EventJournal.Command(connection, transaction,
                    "SELECT payload FROM collaboration_tasks WHERE request_id=$request;"))
                {
                    preflight.Parameters.AddWithValue("$request", capture.CoordinateRequestId);
                    task = preflight.ExecuteScalar() is string linkedJson ? Deserialize<CollaborationTask>(linkedJson) : null;
                    if (task?.TargetRunId is { } linkedId) GuardMutation(connection, transaction, linkedId);
                }
                if (!link!.MatchesRoot(run, entry, capture))
                    throw Conflict("The original linked initial source proof changed.");
            }
            if (entry.CancellationRequested) return (run, false, null, null);
            // A terminal result already settles this exact invocation. A later cancel request
            // cannot rewrite its evidence or imply that no provider work occurred.
            if (entry.Outcome is WorkflowEffectState.Failed or WorkflowEffectState.Cancelled or
                WorkflowEffectState.RejectedBeforeDispatch)
                return (run, false, null, null);
            WorkflowRun? linked = null;
            WorkflowInitialHostOperationMarker? linkedMarker = null;
            WorkflowHostCommandEntry? linkedEntry = null;
            if (capture is not null)
            {
                Text(capture.CoordinateRequestId, nameof(capture.CoordinateRequestId), 128,
                    required: true);
                Text(capture.Stamp, nameof(capture.Stamp), 512, required: true);
                // Reuse the same transaction-local task read from the mutation preflight.
                if (task is not null)
                {
                    if (task.Request.RequestId != capture.CoordinateRequestId ||
                        task.SourceRunId != run.Id ||
                        task.Request.SourceConversationId != run.Submission.ConversationId ||
                        task.SourceProfileId != run.Submission.ProfileId ||
                        task.SourceProjectId != run.Submission.ProjectId ||
                        task.AttemptNumber != 1)
                        throw Conflict("The linked collaboration source changed before cancellation.");
                    if (task.TargetRunId is { } targetId)
                    {
                        if (targetId != task.AttemptId)
                            throw Conflict("The linked initial attempt changed before cancellation.");
                        linked = Required(connection, transaction, targetId);
                        GuardMutation(connection, transaction, linked);
                        ValidateInitialHostMarker(linked);
                        ValidateHostEntries(linked);
                        linkedMarker = linked.Submission.InitialHostOperation ??
                            throw Conflict("The linked Coordinator has no original initial operation.");
                        linkedEntry = HostEntries(linked).SingleOrDefault(x =>
                            x.RequestId == linkedMarker.HostRequestId &&
                            x.EffectId == linkedMarker.EffectId) ??
                            throw Conflict("The linked Coordinator initial receipt changed.");
                        if (linked.Id != task.TargetRunId || linked.Id != task.AttemptId ||
                            linked.Submission.Caller is not
                                { Kind: EventActorKind.Service, Id: "cerebral.collaboration" } ||
                            linked.Submission.ConversationId != task.Request.TargetConversationId ||
                            linked.Submission.ProfileId != task.TargetProfileId ||
                            linked.Submission.ProjectId != task.TargetProjectId ||
                            linked.Submission.ParentRunId is not null ||
                            !link!.MatchesAttached(run, entry, task, linked, capture))
                            throw Conflict("The exact attached Coordinator proof changed.");
                        var rootInFlight = run.Effect is { } rootEffect &&
                            rootEffect.Id == marker.EffectId &&
                            rootEffect.State is
                                (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown) &&
                            entry.Outcome is (null or WorkflowEffectState.Unknown);
                        var rootWaiting = entry.Outcome == WorkflowEffectState.Succeeded &&
                            run.Status == WorkflowStatus.Waiting &&
                            run.WaitingForRunIds.Contains(linked.Id, StringComparer.Ordinal);
                        // CompleteEffect first saves the genuine coordinate result as this
                        // exact effect signal. Definition Advance later replaces it with Wait.
                        // The product's pure attached proof must match that result's task tuple.
                        var rootResultHandoff = entry.Outcome == WorkflowEffectState.Succeeded &&
                            run.Effect is { } completedRoot &&
                            completedRoot.Id == marker.EffectId &&
                            completedRoot.State == WorkflowEffectState.Succeeded &&
                            run.Signal is { Kind: WorkflowSignalKind.EffectResult } &&
                            run.Status is WorkflowStatus.Queued or WorkflowStatus.Running;
                        if (!rootInFlight && !rootResultHandoff && !rootWaiting)
                            throw Conflict("The original Root handoff no longer owns this Coordinator.");
                    }
                }
            }
            if (run.Effect is { State: WorkflowEffectState.Prepared } prepared &&
                prepared.Id == marker.EffectId && entry.Outcome is null)
            {
                if (linked is not null)
                    throw Conflict("An attached Coordinator cannot precede the original Root dispatch.");
                return (RefusePreparedInitialInTransaction(connection, transaction, runId,
                    marker.EffectId, "Invocation cancellation before dispatch.",
                    cancellationRequested: true), true, null, null);
            }
            if (run.ContinuationFrames is { Count: > 0 } &&
                (entry.Outcome is null or WorkflowEffectState.Unknown))
                return (RequestFramedInitialHostCancellationInTransaction(connection,
                    transaction, run, entry, marker), true, null, null);
            var originalInFlight = run.Effect?.Id == marker.EffectId &&
                (run.Effect.State is WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown) &&
                (entry.Outcome is null or WorkflowEffectState.Unknown);
            // A confirmed first-effect success may be only a handoff. The same original
            // receipt retains logical cancellation intent for product-owned exact leaf admission.
            if (!originalInFlight && entry.Outcome != WorkflowEffectState.Succeeded)
                throw Conflict("The original initial invocation changed before cancellation.");
            var entries = HostEntries(run).ToArray();
            var position = Array.FindIndex(entries, x => x.RequestId == requestId);
            entries[position] = entry with { CancellationRequested = true };
            var savedRoot = Save(connection, transaction, run with { HostCommands = entries },
                "initial-host-operation.cancel-requested");
            if (linked is null || linkedMarker is null || linkedEntry is null ||
                linkedEntry.Outcome is WorkflowEffectState.Succeeded or WorkflowEffectState.Failed or
                    WorkflowEffectState.Cancelled or WorkflowEffectState.RejectedBeforeDispatch)
                return (savedRoot, true, null, null);
            WorkflowRun savedLinked;
            if (linked.Effect is { State: WorkflowEffectState.Prepared } linkedPrepared &&
                linkedPrepared.Id == linkedMarker.EffectId && linkedEntry.Outcome is null)
                savedLinked = RefusePreparedInitialInTransaction(connection, transaction, linked.Id,
                    linkedMarker.EffectId, "Original Root cancellation before Coordinator dispatch.",
                    cancellationRequested: true);
            else if (linked.ContinuationFrames is { Count: > 0 } &&
                linkedEntry.Outcome is (null or WorkflowEffectState.Unknown))
                savedLinked = RequestFramedInitialHostCancellationInTransaction(connection,
                    transaction, linked, linkedEntry, linkedMarker);
            else
            {
                if (linked.Effect is not { } linkedEffect ||
                    linkedEffect.Id != linkedMarker.EffectId ||
                    linkedEffect.State is not
                        (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown) ||
                    linkedEntry.Outcome is not (null or WorkflowEffectState.Unknown))
                    throw Conflict("The linked Coordinator initial invocation changed.");
                var linkedEntries = HostEntries(linked).ToArray();
                var linkedPosition = Array.FindIndex(linkedEntries, x =>
                    x.RequestId == linkedMarker.HostRequestId &&
                    x.EffectId == linkedMarker.EffectId &&
                    x.IntentSha256 == linkedEntry.IntentSha256);
                if (linkedPosition < 0)
                    throw Conflict("The linked Coordinator original receipt changed.");
                linkedEntries[linkedPosition] = linkedEntry with { CancellationRequested = true };
                savedLinked = Save(connection, transaction,
                    linked with { HostCommands = linkedEntries },
                    "initial-host-operation.linked-root-cancel-requested");
            }
            return (savedRoot, true, savedLinked.Id, savedLinked.Effect?.Id);
        });

    private static WorkflowRun CancelPreparedInitialInTransaction(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowRun run)
    {
        var marker = run.Submission.InitialHostOperation!;
        var effect = run.Effect!;
        var entries = HostEntries(run).ToArray();
        var position = Array.FindIndex(entries, x => x.RequestId == marker.HostRequestId &&
            x.EffectId == marker.EffectId);
        if (position < 0 || entries[position].Outcome is not null || effect.Id != marker.EffectId)
            throw Conflict("The initial host intent changed before global cancellation.");
        const string reason = "Global cancellation before initial dispatch.";
        var result = new WorkflowCommandResult(WorkflowEffectState.Cancelled, Error: reason);
        entries[position] = entries[position] with { Outcome = result.State,
            Refusal = reason, CancellationRequested = true };
        var cancelled = run with { CancelRequested = true, Status = WorkflowStatus.Cancelled,
            Effect = effect with { State = result.State, Error = reason },
            Signal = new(WorkflowSignalKind.EffectResult, Element(result)),
            HostCommands = entries, WaitingReason = null, Error = reason };
        ValidateHostEntries(cancelled);
        using (var retain = EventJournal.Command(connection, transaction, """
            INSERT INTO workflow_effect_results(effect_id,run_id,result) VALUES($effect,$run,$result);
            """))
        {
            retain.Parameters.AddWithValue("$effect", effect.Id);
            retain.Parameters.AddWithValue("$run", run.Id);
            retain.Parameters.AddWithValue("$result", Serialize(result));
            retain.ExecuteNonQuery();
        }
        Append(connection, transaction, cancelled, CerebralEventTypes.ToolResult,
            new(EventActorKind.Tool, effect.CommandId),
            [new StructuredContentPart("workflow.command.result", Element(result))],
            new(ModelInclusion.Evidence, HumanVisibility.Activity),
            new(EventSourceKind.Tool, effect.CommandId),
            Element(new ToolResultData(effect.Id, effect.CommandId, false, Error: reason)));
        return Save(connection, transaction, cancelled, "initial-host-operation.cancelled-before-dispatch");
    }
}
