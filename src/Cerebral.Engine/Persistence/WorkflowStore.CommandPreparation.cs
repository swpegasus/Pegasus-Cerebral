using Cerebral.Engine.Workflows;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

internal sealed record WorkflowPreparedCommandCommit(WorkflowHostCommandRequest Request,
    string AdmissionStamp, Func<WorkflowRun, WorkflowHostCommandRequest, string, string, bool> MatchesAdmissionStamp);

internal sealed class WorkflowPreparedCommandIdentityConflictException(string message) : InvalidOperationException(message);
internal sealed class WorkflowPreparedCommandAdmissionException(string message) : InvalidOperationException(message);

public sealed partial class WorkflowStore
{
    private static void RequirePreparedCommandFormat(SqliteConnection connection, SqliteTransaction transaction)
    {
        RequireHostIntentFormat(connection, transaction);
        using var query = EventJournal.Command(connection, transaction, "PRAGMA user_version;");
        if (Convert.ToInt32(query.ExecuteScalar()) is 12 or 13) return;
        using var mark = EventJournal.Command(connection, transaction, "PRAGMA user_version = 12;");
        mark.ExecuteNonQuery();
    }

    private static void CheckOriginalPreparedIntent(SqliteConnection connection, SqliteTransaction transaction,
        string runId, long sourceBaseRevision, WorkflowPreparedCommandCommit prepared)
    {
        var request = prepared.Request;
        var prior = FindHostIntent(connection, transaction, request.OriginScope, request.IntentKey);
        if (prior is null) return;
        var entry = prior.Value.Entry;
        if (entry.ClientIntentSha256 != request.ClientIntentSha256 || prior.Value.Run.Id != runId ||
            entry.SourceBaseRevision != sourceBaseRevision ||
            entry.SourceDecisionSha256 != request.SourceDecisionSha256)
            throw new WorkflowPreparedCommandIdentityConflictException(
                "The original feature intent belongs to another source decision. Inspect its retained receipt; do not submit a replacement.");
        // The winning transaction already owns this exact source transition. Reload its real
        // effect rather than creating a second step, target, or receipt from a stale decision.
        throw Conflict("The original prepared command was already accepted; reload its saved effect.");
    }

    private static WorkflowRun PrepareRegisteredCommand(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowRun run, InvokeWorkflowCommand invoke, WorkflowCommandDescriptor command,
        WorkflowPreparedCommandCommit prepared)
    {
        var request = prepared.Request;
        if (request.RunId != run.Id || request.ExpectedRunRevision != run.Revision ||
            request.SourceBaseRevision != run.Revision || request.SourceDecisionSha256 is null ||
            request.CommandId != invoke.CommandId || request.CommandVersion != invoke.CommandVersion ||
            !JsonElement.DeepEquals(request.Arguments, invoke.Arguments) ||
            run.PendingHostCommand is not null || run.PendingPreparedCommand is not null ||
            run.OwnerMessages.Any(message => message.Outcome is null) ||
            // ApplyStep already charged this preparation step. One step must remain for
            // the ordinary EffectResult continuation, including a two-step workflow.
            run.Steps >= run.Submission.EffectiveStepLimit ||
            HostEntries(run).Count >= run.Submission.EffectiveStepLimit)
            throw new WorkflowPreparedCommandAdmissionException(
                "The exact serial command source, target, or continuation is unavailable.");
        Identifier(prepared.AdmissionStamp, nameof(prepared.AdmissionStamp), 256);
        bool matches;
        try { matches = prepared.MatchesAdmissionStamp(run, request,
            request.SourceDecisionSha256, prepared.AdmissionStamp); }
        catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException))
        { throw new WorkflowPreparedCommandAdmissionException("The captured serial command admission could not be verified."); }
        if (!matches)
            throw new WorkflowPreparedCommandAdmissionException(
                "The captured serial command admission changed before commit.");
        var maximumExecution = InitialExecutionWindow(run.Submission, run.ActiveMilliseconds,
            command.TimeoutSeconds);
        if (maximumExecution < 1)
            throw new WorkflowPreparedCommandAdmissionException(
                "The original serial command lacks its execution and continuation time window.");
        var requestId = Guid.NewGuid().ToString("N");
        var effectId = Guid.NewGuid().ToString("N");
        var entry = new WorkflowHostCommandEntry(requestId, request.OriginScope, request.Origin,
            request.IntentKey, request.ClientIntentSha256, HostIntentSha256Frozen(request),
            effectId, checked(run.Revision + 1), DateTimeOffset.UtcNow)
        {
            HostProvenance = request.HostProvenance?.Clone(),
            SourceBaseRevision = request.SourceBaseRevision,
            SourceDecisionSha256 = request.SourceDecisionSha256
        };
        var pending = new WorkflowPendingPreparedCommand(requestId, effectId,
            prepared.AdmissionStamp, maximumExecution);
        var candidate = run with
        {
            HostCommands = [.. HostEntries(run), entry],
            PendingPreparedCommand = pending,
            Effect = new(effectId, command.Id, command.Version, invoke.Arguments.Clone(),
                command.ReplayPolicy, WorkflowEffectState.Prepared)
        };
        try
        {
            ValidateHostEntries(candidate, reserveSettlement: true);
            ValidatePendingPreparedCommand(candidate);
        }
        catch (InvalidDataException)
        { throw new WorkflowPreparedCommandAdmissionException(
            "The serial command cannot retain its original identity and settlement within this run's bounds."); }
        if (Encoding.UTF8.GetByteCount(Serialize(candidate)) > MaximumRunBytes - MaximumOutcomeExpansionBytes)
            throw new WorkflowPreparedCommandAdmissionException(
                "The serial command leaves insufficient space for its original outcome.");
        Append(connection, transaction, candidate, CerebralEventTypes.ToolCall,
            FrozenSubmissionAgent(candidate.Submission), [],
            new(ModelInclusion.Required, HumanVisibility.Activity),
            new(EventSourceKind.Service, "cerebral.engine"),
            Element(new { callId = effectId, hostRequestId = requestId, intentKey = entry.IntentKey,
                sourceDecisionSha256 = entry.SourceDecisionSha256, intentSha256 = entry.IntentSha256,
                toolName = command.Id, commandVersion = command.Version, arguments = invoke.Arguments }));
        return candidate;
    }

    private static void InsertPreparedIntentIndex(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowRun run)
    {
        var entry = HostEntries(run).Last();
        using var index = EventJournal.Command(connection, transaction, """
            INSERT INTO workflow_host_intents(origin_scope,intent_key,client_sha256,run_id,request_id,effect_id)
            VALUES($scope,$intent,$digest,$run,$request,$effect);
            """);
        index.Parameters.AddWithValue("$scope", entry.OriginScope);
        index.Parameters.AddWithValue("$intent", entry.IntentKey);
        index.Parameters.AddWithValue("$digest", entry.ClientIntentSha256);
        index.Parameters.AddWithValue("$run", run.Id);
        index.Parameters.AddWithValue("$request", entry.RequestId);
        index.Parameters.AddWithValue("$effect", entry.EffectId);
        index.ExecuteNonQuery();
    }

    private static WorkflowHostCommandEntry ValidatePendingPreparedCommand(WorkflowRun run)
    {
        var pending = run.PendingPreparedCommand ??
            throw new InvalidDataException("The original serial command marker is missing.");
        var entry = HostEntries(run).SingleOrDefault(value => value.RequestId == pending.RequestId);
        if (entry is null || entry.EffectId != pending.EffectId ||
            entry.SourceBaseRevision is null || entry.SourceDecisionSha256 is null ||
            entry.Outcome is not (null or WorkflowEffectState.Unknown) ||
            CurrentOrFramedEffect(run, pending.EffectId) is null ||
            pending.MaximumExecutionMilliseconds is < 1 or > 3_600_000)
            throw new InvalidDataException("The original serial command lost its exact effect or receipt.");
        Identifier(pending.AdmissionStamp, nameof(pending.AdmissionStamp), 256);
        return entry;
    }

    /// <summary>Only exact still-Prepared work can prove no provider dispatch. Its saved result
    /// resumes the ordinary definition; the serial command never restores a child barrier.</summary>
    public WorkflowRun RefusePreparedCommand(string runId, string effectId, string reason) =>
        AdmissionTransact((connection, transaction) => RefusePreparedCommandInTransaction(
            connection, transaction, runId, effectId, reason, cancellationRequested: false,
            globalCancellation: false));

    private static WorkflowRun RefusePreparedCommandInTransaction(SqliteConnection connection,
        SqliteTransaction transaction, string runId, string effectId, string reason,
        bool cancellationRequested, bool globalCancellation)
    {
        Text(reason, nameof(reason), 2048, required: true);
        var run = Required(connection, transaction, runId);
        GuardMutation(connection, transaction, run);
        if (run.PendingPreparedCommand is not { } pending || pending.EffectId != effectId ||
            run.Effect is not { State: WorkflowEffectState.Prepared } effect || effect.Id != effectId ||
            run.Status is not (WorkflowStatus.Running or WorkflowStatus.Queued) ||
            run.CancelRequested && !globalCancellation)
            throw Conflict("Only the exact original un-dispatched serial command can be refused.");
        var original = ValidatePendingPreparedCommand(run);
        if (original.Outcome is not null) throw Conflict("The original serial command already has an outcome.");
        var outcome = globalCancellation ? WorkflowEffectState.Cancelled : WorkflowEffectState.RejectedBeforeDispatch;
        var result = new WorkflowCommandResult(outcome, Error: reason);
        var entries = HostEntries(run).ToArray();
        var position = Array.FindIndex(entries, value => value.RequestId == pending.RequestId);
        entries[position] = original with { Outcome = outcome, Refusal = reason,
            CancellationRequested = cancellationRequested || original.CancellationRequested };
        var settled = run with
        {
            Effect = effect with { State = outcome, Error = reason },
            Signal = new(WorkflowSignalKind.EffectResult, Element(result)),
            HostCommands = entries, PendingPreparedCommand = null,
            CancelRequested = globalCancellation || run.CancelRequested,
            Status = globalCancellation ? WorkflowStatus.Cancelled : WorkflowStatus.Queued,
            WaitingReason = null, Error = reason
        };
        ValidateHostEntries(settled);
        using (var retain = EventJournal.Command(connection, transaction, """
            INSERT INTO workflow_effect_results(effect_id,run_id,result) VALUES($effect,$run,$result);
            """))
        {
            retain.Parameters.AddWithValue("$effect", effectId);
            retain.Parameters.AddWithValue("$run", runId);
            retain.Parameters.AddWithValue("$result", Serialize(result));
            retain.ExecuteNonQuery();
        }
        Append(connection, transaction, settled, CerebralEventTypes.ToolResult,
            new(EventActorKind.Tool, effect.CommandId),
            [new StructuredContentPart("workflow.command.result", Element(result))],
            new(ModelInclusion.Evidence, HumanVisibility.Activity),
            new(EventSourceKind.Tool, effect.CommandId),
            Element(new ToolResultData(effectId, effect.CommandId, false, Error: reason)));
        return Save(connection, transaction, settled,
            globalCancellation ? "prepared-command.cancelled" : "prepared-command.refused");
    }

    public WorkflowRun RequestPreparedCommandCancellation(string runId, string requestId) =>
        RequestPreparedCommandCancellationWithTransition(runId, requestId).Run;

    internal (WorkflowRun Run, bool CancellationCommitted)
        RequestPreparedCommandCancellationWithTransition(string runId, string requestId) =>
        AdmissionTransact((connection, transaction) =>
        {
            var run = Required(connection, transaction, runId);
            GuardMutation(connection, transaction, run);
            var entry = HostEntries(run).SingleOrDefault(value => value.RequestId == requestId &&
                value.SourceDecisionSha256 is not null) ??
                throw new KeyNotFoundException("The original serial command was not found.");
            if (entry.CancellationRequested || entry.Outcome is WorkflowEffectState.Succeeded or
                WorkflowEffectState.Failed or WorkflowEffectState.Cancelled or
                WorkflowEffectState.RejectedBeforeDispatch) return (run, false);
            var pending = run.PendingPreparedCommand;
            if (pending is null || pending.RequestId != requestId || pending.EffectId != entry.EffectId)
                throw Conflict("The original serial command changed before cancellation.");
            if (run.Effect is { State: WorkflowEffectState.Prepared } prepared && prepared.Id == pending.EffectId)
                return (RefusePreparedCommandInTransaction(connection, transaction, runId, pending.EffectId,
                    "Invocation cancellation before dispatch.", cancellationRequested: true,
                    globalCancellation: false), true);
            if (run.ContinuationFrames is { Count: > 0 })
                return (RequestFramedPreparedCommandCancellationInTransaction(connection,
                    transaction, run, entry, pending), true);
            if (run.Effect?.Id != pending.EffectId || run.Effect.State is not
                (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                throw Conflict("The original serial effect changed before cancellation.");
            var entries = HostEntries(run).ToArray();
            var position = Array.FindIndex(entries, value => value.RequestId == requestId);
            entries[position] = entry with { CancellationRequested = true };
            return (Save(connection, transaction, run with
            {
                HostCommands = entries,
                PendingPreparedCommand = pending with { CancellationRequested = true }
            }, "prepared-command.cancel-requested"), true);
        });

    private static WorkflowRun CancelPreparedCommandInTransaction(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowRun run)
    {
        var effectId = run.PendingPreparedCommand?.EffectId ?? throw Conflict("No serial command is pending.");
        return RefusePreparedCommandInTransaction(connection, transaction, run.Id, effectId,
            "Global cancellation before dispatch.", cancellationRequested: true,
            globalCancellation: true);
    }
}
