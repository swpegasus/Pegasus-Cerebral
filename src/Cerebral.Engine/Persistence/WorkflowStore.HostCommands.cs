using Cerebral.Engine.Workflows;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Cerebral.Contracts.Routing;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

public sealed partial class WorkflowStore
{
    internal const int HostContinuationMilliseconds = 60_000;
    // One accepted entry can later gain a 2048-character refusal. Default JSON escaping
    // can use six UTF-8 bytes per character; reserve that expansion before dispatch.
    private const int HostSettlementEntryHeadroomBytes = 16 * 1024;

    // Legacy and ordinary runs omit the feature field entirely. Once accepted, the list is
    // nonempty and retained for the life of the run.
    internal static IReadOnlyList<WorkflowHostCommandEntry> HostEntries(WorkflowRun run) =>
        run.HostCommands ?? Array.Empty<WorkflowHostCommandEntry>();

    private static readonly UTF8Encoding StrictHostUtf8 = new(false, true);

    private static JsonElement? FreezeHostProvenance(JsonElement? source) =>
        FreezeBoundedHostObject(source, "Host provenance",
            WorkflowHostCommandContract.MaximumProvenanceBytes,
            WorkflowHostCommandContract.MaximumProvenanceDepth,
            WorkflowHostCommandContract.MaximumProvenanceNodes);

    private static JsonElement? FreezeHostContext(JsonElement? source) =>
        FreezeBoundedHostObject(source, "Host context",
            WorkflowInitialHostOperationContract.MaximumContextBytes,
            WorkflowInitialHostOperationContract.MaximumContextDepth,
            WorkflowInitialHostOperationContract.MaximumContextNodes);

    private static JsonElement? FreezeBoundedHostObject(JsonElement? source, string name,
        int maximumBytes, int maximumDepth, int maximumNodes)
    {
        if (source is null) return null;
        var value = source.Value;
        if (value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException(name + " must be a JSON object when supplied.");
        var nodes = 0;
        void Visit(JsonElement node, int depth)
        {
            if (depth > maximumDepth || ++nodes > maximumNodes)
                throw new ArgumentException(name + " exceeds its depth or node bound.");
            switch (node.ValueKind)
            {
                case JsonValueKind.Object:
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in node.EnumerateObject())
                    {
                        _ = StrictHostUtf8.GetByteCount(property.Name);
                        if (!names.Add(property.Name))
                            throw new ArgumentException(name + " contains a duplicate JSON property.");
                        Visit(property.Value, depth + 1);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in node.EnumerateArray()) Visit(item, depth + 1);
                    break;
                case JsonValueKind.String:
                    _ = StrictHostUtf8.GetByteCount(node.GetString()!);
                    break;
                case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null:
                    break;
                default:
                    throw new ArgumentException(name + " contains an undefined JSON value.");
            }
        }
        try { Visit(value, 0); }
        catch (EncoderFallbackException error)
        { throw new ArgumentException(name + " contains invalid Unicode.", error); }
        var frozen = value.Clone();
        if (JsonSerializer.SerializeToUtf8Bytes(frozen, Json).Length > maximumBytes)
            throw new ArgumentException(name + " exceeds its serialized UTF-8 byte bound.");
        return frozen;
    }

    internal static bool SameHostProvenance(JsonElement? first, JsonElement? second) =>
        first is null ? second is null : second is { } other &&
            Serialize(FreezeHostProvenance(first)) == Serialize(FreezeHostProvenance(other));

    private static string HostIntentSha256(WorkflowHostCommandRequest request) =>
        HostIntentSha256Frozen(request with
            { HostProvenance = FreezeHostProvenance(request.HostProvenance) });

    private static string HostIntentSha256Frozen(WorkflowHostCommandRequest request)
    {
        Identifier(request.OriginScope, nameof(request.OriginScope), 256);
        Identifier(request.IntentKey, nameof(request.IntentKey));
        ValidateClientIntentSha256(request.ClientIntentSha256);
        Identifier(request.RunId, nameof(request.RunId));
        Identifier(request.Origin, nameof(request.Origin), 256);
        Identifier(request.CommandId, nameof(request.CommandId), 256);
        if (request.ExpectedRunRevision is < 1 or long.MaxValue || request.CommandVersion < 1)
            throw new ArgumentException("Host command has invalid revision or command version.");
        BoundedJson(request.Arguments, nameof(request.Arguments));
        var provenance = request.HostProvenance;
        var hasSource = request.SourceBaseRevision is not null || request.SourceDecisionSha256 is not null;
        if (hasSource && (request.SourceBaseRevision is not >= 1 ||
            request.SourceDecisionSha256 is null))
            throw new ArgumentException("A serial command requires its complete source decision identity.");
        if (hasSource) ValidateClientIntentSha256(request.SourceDecisionSha256!);
        var original = hasSource
            ? Serialize(new { request.OriginScope, request.IntentKey, request.ClientIntentSha256,
                request.RunId, request.ExpectedRunRevision,
                request.Origin, request.CommandId, request.CommandVersion, request.Arguments,
                HostProvenance = provenance, request.SourceBaseRevision, request.SourceDecisionSha256 })
            : provenance is null
            ? Serialize(new { request.OriginScope, request.IntentKey, request.ClientIntentSha256,
                request.RunId, request.ExpectedRunRevision,
                request.Origin, request.CommandId, request.CommandVersion, request.Arguments })
            : Serialize(new { request.OriginScope, request.IntentKey, request.ClientIntentSha256,
                request.RunId, request.ExpectedRunRevision,
                request.Origin, request.CommandId, request.CommandVersion, request.Arguments,
                HostProvenance = provenance.Value });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(original)));
    }

    private static void ValidateClientIntentSha256(string value)
    {
        if (value is null || value.Length != 64 || value.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("A lowercase SHA256 client intent digest is required.");
    }

    private static WorkflowHostCommandReceipt Receipt(WorkflowRun run, WorkflowHostCommandEntry entry) =>
        new(entry.RequestId, entry.OriginScope, entry.Origin, entry.IntentKey,
            run.Id, entry.EffectId, entry.AcceptedRunRevision, entry.AcceptedAt)
        { IntentSha256 = entry.IntentSha256, HostProvenance = entry.HostProvenance?.Clone(),
            SourceBaseRevision = entry.SourceBaseRevision,
            SourceDecisionSha256 = entry.SourceDecisionSha256 };

    private static void ValidateHostEntries(WorkflowRun run, bool reserveSettlement = false)
    {
        ValidateContinuationRun(run);
        var entries = HostEntries(run);
        foreach (var entry in entries)
        {
            _ = FreezeHostProvenance(entry.HostProvenance);
            if ((entry.SourceBaseRevision is null) != (entry.SourceDecisionSha256 is null) ||
                entry.SourceBaseRevision is { } sourceRevision && sourceRevision < 1)
                throw new InvalidDataException("A retained serial command lost its source revision or digest.");
            if (entry.SourceBaseRevision is { } acceptedSource &&
                (acceptedSource == long.MaxValue || entry.AcceptedRunRevision != acceptedSource + 1))
                throw new InvalidDataException("A retained serial command disagrees with its original acceptance revision.");
            if (entry.SourceDecisionSha256 is { } sourceDigest)
                try { ValidateClientIntentSha256(sourceDigest); }
                catch (ArgumentException error)
                { throw new InvalidDataException("A retained serial command has an invalid source digest.", error); }
            if (entry.DependentSource is { } dependent)
                try
                {
                    Identifier(dependent.RunId, nameof(dependent.RunId));
                    Identifier(dependent.EffectId, nameof(dependent.EffectId));
                    Identifier(dependent.FrameId, nameof(dependent.FrameId));
                    if (dependent.Turn < 1) throw new ArgumentException("Invalid continuation turn.");
                    ValidateClientIntentSha256(dependent.YieldSha256);
                    if (entry.ContinuationChargeSequence is < 0 || entry.PrimaryElapsedMilliseconds is < 0)
                        throw new ArgumentException("Invalid continuation charge.");
                }
                catch (ArgumentException error)
                { throw new InvalidDataException("A retained continuation target is invalid.", error); }
        }
        var maximumEntryBytes = WorkflowContract.MaximumStateBytes -
            (reserveSettlement ? HostSettlementEntryHeadroomBytes : 0);
        if (entries.Count > run.Submission.EffectiveStepLimit ||
            entries.Select(x => x.RequestId).Distinct(StringComparer.Ordinal).Count() != entries.Count ||
            entries.Select(x => x.OriginScope + "\0" + x.IntentKey).Distinct(StringComparer.Ordinal).Count() != entries.Count ||
            Encoding.UTF8.GetByteCount(Serialize(entries)) > maximumEntryBytes)
            throw new InvalidDataException("The run's retained host command identities exceed their bound.");
        if (run.PendingHostCommand is { } pending &&
            (entries.SingleOrDefault(x => x.RequestId == pending.RequestId) is not { } last ||
             last.Outcome is not (null or WorkflowEffectState.Unknown) ||
             last.RequestId != pending.RequestId || last.EffectId != pending.EffectId ||
             CurrentOrFramedEffect(run, pending.EffectId) is null ||
             !run.WaitingForRunIds.SequenceEqual(pending.WaitingForRunIds)))
            throw new InvalidDataException("A host command lost its exact original effect or child barrier.");
        if (run.PendingPreparedCommand is not null) _ = ValidatePendingPreparedCommand(run);
    }

    /// <summary>Read only the original saved identity and outcome. The caller must first
    /// establish current data-access scope; no provider-generation check is needed here.</summary>
    public WorkflowHostCommandObservation? InspectHostCommand(string runId, string requestId,
        WorkflowHostCommandRequest? original = null)
    {
        Identifier(runId, nameof(runId)); Identifier(requestId, nameof(requestId));
        var digest = original is null ? null : HostIntentSha256(original);
        var run = Get(runId);
        ValidateHostEntries(run);
        ValidateInitialHostMarker(run);
        var entry = HostEntries(run).SingleOrDefault(x => x.RequestId == requestId);
        if (entry is null) return null;
        if (digest is not null && (original!.RunId != runId || entry.OriginScope != original.OriginScope ||
            entry.ClientIntentSha256 != original.ClientIntentSha256 || entry.Origin != original.Origin ||
            entry.IntentKey != original.IntentKey || entry.IntentSha256 != digest))
            throw Conflict("Host command request ID belongs to different original input.");
        WorkflowCommandResult? result = entry.Outcome is WorkflowEffectState.Succeeded or
            WorkflowEffectState.Failed or WorkflowEffectState.Cancelled or WorkflowEffectState.Unknown ||
            entry.Outcome == WorkflowEffectState.RejectedBeforeDispatch &&
            (run.Submission.InitialHostOperation?.EffectId == entry.EffectId ||
                entry.SourceDecisionSha256 is not null || entry.DependentSource is not null)
                ? GetEffectResult(runId, entry.EffectId) : null;
        var observed = entry.Outcome ?? (run.PendingHostCommand?.EffectId == entry.EffectId ||
            run.PendingPreparedCommand?.EffectId == entry.EffectId ||
            run.Submission.InitialHostOperation?.EffectId == entry.EffectId ||
            entry.DependentSource is not null
                ? CurrentOrFramedEffect(run, entry.EffectId)?.State : null);
        return new WorkflowHostCommandObservation(Receipt(run, entry), observed, entry.Refusal, result,
            entry.CancellationRequested) { HostProvenance = entry.HostProvenance?.Clone() };
    }

    private static (WorkflowRun Run, WorkflowHostCommandEntry Entry)? FindHostIntent(
        SqliteConnection connection, SqliteTransaction? transaction, string originScope, string intentKey)
    {
        using (var format = EventJournal.Command(connection, transaction, "PRAGMA user_version;"))
            if (Convert.ToInt32(format.ExecuteScalar()) < 10) return null;
        using var query = EventJournal.Command(connection, transaction, """
            SELECT client_sha256,run_id,request_id,effect_id
            FROM workflow_host_intents WHERE origin_scope=$scope AND intent_key=$intent;
            """);
        query.Parameters.AddWithValue("$scope", originScope);
        query.Parameters.AddWithValue("$intent", intentKey);
        string clientHash, runId, requestId, effectId;
        using (var reader = query.ExecuteReader())
        {
            if (!reader.Read()) return null;
            clientHash = reader.GetString(0); runId = reader.GetString(1);
            requestId = reader.GetString(2); effectId = reader.GetString(3);
        }
        using var source = EventJournal.Command(connection, transaction,
            "SELECT payload FROM workflow_runs WHERE id=$run;");
        source.Parameters.AddWithValue("$run", runId);
        if (source.ExecuteScalar() is not string payload)
            throw new InvalidDataException("The original host intent source run is missing.");
        var run = Deserialize<WorkflowRun>(payload);
        ValidateHostEntries(run);
        ValidateInitialHostMarker(run);
        var entry = HostEntries(run).SingleOrDefault(x => x.RequestId == requestId);
        if (run.Id != runId || entry is null || entry.OriginScope != originScope || entry.IntentKey != intentKey ||
            entry.ClientIntentSha256 != clientHash || entry.EffectId != effectId)
            throw new InvalidDataException("The derived host intent reference changed from its original run.");
        return (run, entry);
    }

    /// <summary>A narrow derived receipt index. It is created on the first accepted host
    /// command in that command's transaction; no historical run scan or second work ledger.</summary>
    private static void RequireHostIntentFormat(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var query = EventJournal.Command(connection, transaction, "PRAGMA user_version;");
        var version = Convert.ToInt32(query.ExecuteScalar());
        if (version is 10 or 11 or 12 or 13) return;
        if (version is not (6 or 7 or 8 or 9))
            throw new InvalidOperationException("The event journal cannot retain host command identity at this format.");
        EventJournal.RequireConversationCommunicationFormat(connection, transaction);
        using var create = EventJournal.Command(connection, transaction, """
            CREATE TABLE workflow_host_intents (
                origin_scope TEXT NOT NULL, intent_key TEXT NOT NULL,
                client_sha256 TEXT NOT NULL, run_id TEXT NOT NULL,
                request_id TEXT NOT NULL UNIQUE, effect_id TEXT NOT NULL UNIQUE,
                PRIMARY KEY(origin_scope,intent_key),
                FOREIGN KEY(run_id) REFERENCES workflow_runs(id) ON DELETE RESTRICT);
            PRAGMA user_version = 10;
            """);
        create.ExecuteNonQuery();
    }

    /// <summary>Recover an original server RID without knowing the resolved run, revision or
    /// provider binding. The caller must separately establish current data access to this scope.
    /// Absence is unconfirmed and never proof that an in-flight first admission did not commit.</summary>
    public WorkflowHostCommandObservation? FindHostCommandByIntent(string originScope, string intentKey,
        string clientIntentSha256)
    {
        Identifier(originScope, nameof(originScope), 256); Identifier(intentKey, nameof(intentKey));
        ValidateClientIntentSha256(clientIntentSha256);
        using var connection = journal.Open();
        var match = FindHostIntent(connection, null, originScope, intentKey);
        if (match is null) return null;
        if (match.Value.Entry.ClientIntentSha256 != clientIntentSha256)
            throw Conflict("Host intent key belongs to different original client input.");
        return InspectHostCommand(match.Value.Run.Id, match.Value.Entry.RequestId);
    }

    /// <summary>Commit one registered command onto an exact Waiting child barrier. The callback
    /// may compare captured immutable stamps only; all external admission precedes this call.</summary>
    public WorkflowHostCommandReceipt SubmitHostCommand(WorkflowHostCommandRequest request,
        WorkflowCommandDescriptor command, string admissionStamp,
        Func<WorkflowRun, WorkflowHostCommandRequest, string, bool> matchesAdmissionStamp)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(matchesAdmissionStamp);
        if (request.SourceBaseRevision is not null || request.SourceDecisionSha256 is not null)
            throw new ArgumentException("A serial source decision is admitted only by the Engine's definition transition.", nameof(request));
        BoundedJson(request.Arguments, nameof(request.Arguments));
        request = request with { Arguments = request.Arguments.Clone(),
            HostProvenance = FreezeHostProvenance(request.HostProvenance) };
        var digest = HostIntentSha256Frozen(request);
        Identifier(admissionStamp, nameof(admissionStamp), 256);
        if (command.Id != request.CommandId || command.Version != request.CommandVersion ||
            command.TimeoutSeconds is < 1 or > 3600)
            throw new ArgumentException("The exact registered host command descriptor is required.");
        return AdmissionTransact((connection, transaction) =>
        {
            RequireHostIntentFormat(connection, transaction);
            GuardMutation(connection, transaction, request.RunId);
            var prior = FindHostIntent(connection, transaction, request.OriginScope, request.IntentKey);
            if (prior is not null)
            {
                GuardMutation(connection, transaction, prior.Value.Run);
                // The client digest binds the immutable proposal before backend run resolution.
                // A second resolution must recover the first run rather than claim a new effect.
                if (prior.Value.Entry.ClientIntentSha256 != request.ClientIntentSha256 ||
                    prior.Value.Entry.Origin != request.Origin ||
                    !SameHostProvenance(prior.Value.Entry.HostProvenance, request.HostProvenance))
                    throw Conflict("Host intent key belongs to different original client input.");
                return Receipt(prior.Value.Run, prior.Value.Entry);
            }
            var run = Required(connection, transaction, request.RunId);
            GuardMutation(connection, transaction, run);
            ValidateHostEntries(run);
            if (run.Revision != request.ExpectedRunRevision || run.Status != WorkflowStatus.Waiting ||
                run.CancelRequested || run.Questions is not null || run.LocalChildQuestionRelay is not null ||
                run.Effect?.State is WorkflowEffectState.Prepared or WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown ||
                run.PendingHostCommand is not null ||
                run.OwnerMessages.Any(x => x.Outcome is null) ||
                run.PreparedInterventions?.Any(x => !x.Consumed) == true ||
                run.WaitingForRunIds.Count == 0)
                throw Conflict("The exact child barrier is not available for a host command.");
            if (HostEntries(run).Count >= run.Submission.EffectiveStepLimit ||
                run.Steps > run.Submission.EffectiveStepLimit - 3 ||
                run.Submission.ActiveTimeLimitSeconds * 1000L - run.ActiveMilliseconds <
                    command.TimeoutSeconds * 1000L + HostContinuationMilliseconds)
                throw Conflict("The original child-work continuation has insufficient step or time budget.");
            ValidateChildren(connection, transaction, run, run.WaitingForRunIds);
            foreach (var childId in run.WaitingForRunIds)
            {
                var child = Required(connection, transaction, childId);
                if (child.IsTerminal || child.CancelRequested || child.Questions is not null)
                    throw Conflict("A child outcome or question is ready; refresh the barrier before another command.");
            }
            if (!matchesAdmissionStamp(run, request, admissionStamp))
                throw Conflict("The captured host admission changed before commit.");
            var effectId = Guid.NewGuid().ToString("N");
            var requestId = Guid.NewGuid().ToString("N");
            var acceptedAt = DateTimeOffset.UtcNow;
            var entry = new WorkflowHostCommandEntry(requestId, request.OriginScope, request.Origin,
                request.IntentKey, request.ClientIntentSha256, digest,
                effectId, checked(run.Revision + 1), acceptedAt)
                { HostProvenance = request.HostProvenance?.Clone() };
            var pending = new WorkflowPendingHostCommand(requestId, effectId, request.Origin,
                admissionStamp, run.Signal, run.WaitingReason, run.Error, Freeze(run.WaitingForRunIds));
            var candidate = run with { Status = WorkflowStatus.Queued, WaitingReason = null,
                Steps = checked(run.Steps + 1), HostCommands = [.. HostEntries(run), entry],
                PendingHostCommand = pending,
                Effect = new(effectId, command.Id, command.Version, request.Arguments.Clone(),
                    command.ReplayPolicy, WorkflowEffectState.Prepared) };
            ValidateHostEntries(candidate, reserveSettlement: true);
            if (Encoding.UTF8.GetByteCount(Serialize(candidate)) > MaximumRunBytes - MaximumOutcomeExpansionBytes)
                throw new ArgumentException("The original run cannot retain the host command and its outcome headroom.");
            Append(connection, transaction, candidate, CerebralEventTypes.ToolCall,
                new(EventActorKind.Service, "cerebral.engine"), [],
                new(ModelInclusion.Required, HumanVisibility.Activity),
                new(EventSourceKind.Service, "cerebral.engine"),
                Element(new { callId = effectId, hostRequestId = requestId, intentKey = request.IntentKey, origin = request.Origin,
                    intentSha256 = digest, toolName = command.Id, commandVersion = command.Version,
                    arguments = request.Arguments }));
            var saved = Save(connection, transaction, candidate, "host-command.accepted");
            using (var index = EventJournal.Command(connection, transaction, """
                INSERT INTO workflow_host_intents(origin_scope,intent_key,client_sha256,run_id,request_id,effect_id)
                VALUES($scope,$intent,$digest,$run,$request,$effect);
                """))
            {
                index.Parameters.AddWithValue("$scope", request.OriginScope);
                index.Parameters.AddWithValue("$intent", request.IntentKey);
                index.Parameters.AddWithValue("$digest", request.ClientIntentSha256);
                index.Parameters.AddWithValue("$run", saved.Id);
                index.Parameters.AddWithValue("$request", requestId);
                index.Parameters.AddWithValue("$effect", effectId);
                index.ExecuteNonQuery();
            }
            return Receipt(saved, entry);
        });
    }

    private static WorkflowRun RestoreHostWait(WorkflowRun run, WorkflowPendingHostCommand pending,
        WorkflowEffectState outcome, string? refusal)
    {
        if (HostEntries(run).SingleOrDefault(x => x.RequestId == pending.RequestId) is not { } last ||
            (last.Outcome is not (null or WorkflowEffectState.Unknown) &&
             !(last.DependentSource is not null && last.Outcome == outcome)) ||
            last.RequestId != pending.RequestId || last.EffectId != pending.EffectId ||
            !run.WaitingForRunIds.SequenceEqual(pending.WaitingForRunIds))
            throw Conflict("The original host command child barrier changed.");
        var entries = HostEntries(run).ToArray();
        var position = Array.FindIndex(entries, x => x.RequestId == pending.RequestId);
        entries[position] = last with { Outcome = outcome, Refusal = refusal };
        var restored = run with { HostCommands = entries, PendingHostCommand = null,
            Status = run.CancelRequested ? WorkflowStatus.Cancelled : WorkflowStatus.Waiting,
            Signal = pending.SavedSignal, WaitingReason = run.CancelRequested ? null : pending.SavedWaitingReason,
            Error = pending.SavedError };
        return restored.ContinuationWaiters is { Count: > 0 } &&
            ParentContinuationSafe(restored)
            ? restored with { Status = WorkflowStatus.Queued,
                ContinuationReviewRequested = true } : restored;
    }

    /// <summary>Confirmed no-dispatch refusal restores only the current run's original wait.
    /// A dispatched or unknown effect can never use this path.</summary>
    public WorkflowRun RefusePreparedHostCommand(string runId, string effectId, string reason) =>
        AdmissionTransact((connection, transaction) =>
        {
            Text(reason, nameof(reason), 2048, required: true);
            var run = Required(connection, transaction, runId);
            GuardMutation(connection, transaction, run);
            var pending = run.PendingHostCommand ?? throw Conflict("No pending host command exists.");
            if (pending.EffectId != effectId || run.Effect is not { State: WorkflowEffectState.Prepared } effect ||
                effect.Id != effectId || run.Status is not (WorkflowStatus.Running or WorkflowStatus.Queued))
                throw Conflict("Only the original un-dispatched host intent can be refused.");
            var restored = RestoreHostWait(run with { Effect = effect with
                { State = WorkflowEffectState.RejectedBeforeDispatch, Error = reason } }, pending,
                WorkflowEffectState.RejectedBeforeDispatch, reason);
            Append(connection, transaction, restored, "workflow.host-command.refused",
                new(EventActorKind.Service, "cerebral.engine"), [],
                new(ModelInclusion.OnDemand, HumanVisibility.Activity),
                new(EventSourceKind.Service, "cerebral.engine"),
                Element(new { pending.RequestId, effectId, reason }));
            return Save(connection, transaction, restored, "host-command.refused");
        });

    /// <summary>Invocation-scoped cancellation never cancels the parent tree or its children.
    /// After dispatch it is a request, not a confirmed provider outcome.</summary>
    public WorkflowRun RequestHostCommandCancellation(string runId, string requestId) =>
        AdmissionTransact((connection, transaction) =>
        {
            var run = Required(connection, transaction, runId);
            GuardMutation(connection, transaction, run);
            var entry = HostEntries(run).SingleOrDefault(x => x.RequestId == requestId) ??
                throw new KeyNotFoundException("The original host command was not found.");
            var pending = run.PendingHostCommand;
            if (entry.Outcome is not (null or WorkflowEffectState.Unknown) ||
                pending is null || pending.RequestId != requestId ||
                pending.CancellationRequested) return run;
            if (run.Effect is { State: WorkflowEffectState.Prepared } effect && effect.Id == pending.EffectId)
            {
                var entries = HostEntries(run).ToArray();
                entries[^1] = entry with { CancellationRequested = true };
                var restored = RestoreHostWait(run with { HostCommands = entries, Effect = effect with
                    { State = WorkflowEffectState.RejectedBeforeDispatch,
                        Error = "Invocation cancellation before dispatch." } }, pending,
                    WorkflowEffectState.RejectedBeforeDispatch, "Invocation cancellation before dispatch.");
                return Save(connection, transaction, restored, "host-command.cancelled-before-dispatch");
            }
            if (run.Effect?.Id != pending.EffectId || run.Effect.State is not
                (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                throw Conflict("The original host command changed before cancellation.");
            var retained = HostEntries(run).ToArray();
            retained[^1] = entry with { CancellationRequested = true };
            return Save(connection, transaction, run with
                { HostCommands = retained, PendingHostCommand = pending with { CancellationRequested = true } },
                "host-command.cancel-requested");
        });
}
