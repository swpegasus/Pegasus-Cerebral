using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Conversation;

/// <summary>Immutable host context for the registered initial-operation mode. Parsing this data
/// never establishes authority: Engine admission and the actual source/task/attempt remain required.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InitialTaskOperationContext(int SchemaVersion, string Mode, string MainConversationId,
    string RootRunId, string CoordinateRequestId, string DomainRequestId,
    string NewTaskId, PluginFeatureProposalV1 Proposal,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CerebralTaskWorkflowRequest? NativeRequest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InitialTaskOperationLink? Link = null)
{
    [JsonIgnore] public string IntentKey => Proposal.IntentKey;
    [JsonIgnore] public string ProposalSha256 => Proposal.ProposalSha256;
    [JsonIgnore] public JsonElement Arguments => Proposal.Arguments;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InitialTaskOperationLink(string RootHostRequestId, string RootEffectId,
    string TaskId, string AttemptId, string TargetRunId);

public static class ConversationInitialHostOperation
{
    public const int MaximumContextBytes = 65536;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, WriteIndented = false, MaxDepth = 24
    };

    public static InitialTaskOperationContext ReadContext(WorkflowSubmission submission)
    {
        if (submission.InitialHostOperation is not { SchemaVersion: 1, HostContext: { } value })
            throw new InvalidDataException("The registered initial task-operation context is unavailable.");
        return ReadContext(value);
    }

    public static InitialTaskOperationContext ReadContext(JsonElement value)
    {
        // CanonicalBytes rejects duplicate keys, malformed Unicode and unbounded JSON trees.
        // The host context retains no output schema; its original copy belongs to provenance.
        if (value.ValueKind != JsonValueKind.Object ||
            JsonSerializer.SerializeToUtf8Bytes(value, Json).Length > MaximumContextBytes)
            throw new InvalidDataException("The initial task-operation context exceeds its bound.");
        ValidateUnique(value, 0, new Counter());
        var context = value.Deserialize<InitialTaskOperationContext>(Json) ?? throw Invalid();
        PluginFeatureContractV1.Validate(context.Proposal);
        if (context.SchemaVersion != 1 || context.Mode is not ("main" or "coordinator") ||
            !CerebralTaskWorkflowOperationContract.IsTaskWorkflowOperation(context.Proposal.Requirement) ||
            context.Proposal.ExpectedChat.ConversationId != context.MainConversationId ||
            context.ProposalSha256 is not { Length: 64 } || context.ProposalSha256.Any(character =>
                !(character is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
            context.RootRunId != "planning-main-" + context.ProposalSha256 ||
            context.CoordinateRequestId != "task-coordinate-" + context.ProposalSha256 ||
            context.DomainRequestId != "task-operation-" + context.ProposalSha256 ||
            context.NewTaskId != "task-record-" + context.ProposalSha256)
            throw Invalid();
        foreach (var id in new[] { context.MainConversationId, context.RootRunId, context.IntentKey,
                     context.CoordinateRequestId, context.DomainRequestId, context.NewTaskId }) Identifier(id);
        _ = CerebralTaskWorkflowOperationContract.ReadInput(context.Arguments);
        if (context.Mode == "main")
        {
            if (context.Link is not null || context.NativeRequest is not null) throw Invalid();
        }
        else
        {
            if (context.Link is not { } link || context.NativeRequest is not { } native ||
                link.AttemptId != link.TargetRunId || native.RequestId != context.DomainRequestId)
                throw Invalid();
            foreach (var id in new[] { link.RootHostRequestId, link.RootEffectId, link.TaskId, link.AttemptId, link.TargetRunId }) Identifier(id);
        }
        return context with { Proposal = context.Proposal with { Arguments = context.Arguments.Clone() } };
    }

    public static JsonElement Freeze(InitialTaskOperationContext context)
    {
        var value = JsonSerializer.SerializeToElement(context, Json);
        _ = ReadContext(value);
        return value;
    }

    // The service shape shares the established size/Unicode/duplicate guard without
    // changing the task-v1 parser or its serialized representation.
    internal static void ValidateServiceContextData(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            JsonSerializer.SerializeToUtf8Bytes(value, Json).Length > MaximumContextBytes)
            throw Invalid();
        ValidateUnique(value, 0, new Counter());
    }

    private sealed class Counter { internal int Nodes; }
    private static void ValidateUnique(JsonElement value, int depth, Counter counter)
    {
        if (depth > 24 || ++counter.Nodes > 8192) throw Invalid();
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw Invalid();
                _ = new UTF8Encoding(false, true).GetByteCount(field.Name);
                ValidateUnique(field.Value, depth + 1, counter);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) ValidateUnique(item, depth + 1, counter);
        else if (value.ValueKind == JsonValueKind.String)
            _ = new UTF8Encoding(false, true).GetByteCount(value.GetString()!);
    }

    private static void Identifier(string value)
    {
        if (value is not { Length: > 0 and <= 128 } || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) throw Invalid();
    }
    private static InvalidDataException Invalid() => new("The immutable initial task-operation context is invalid.");
}

public sealed partial class ConversationAgentHarness
{
    private sealed record InitialOwnerHistory(int SchemaVersion, string RunId, JsonElement Signal);
    private sealed partial record HarnessState
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public InitialOwnerHistory? PendingInitialOwnerHistory { get; init; }
    }

    private WorkflowStep? AdvanceInitialHostOperation(AgentHarnessSnapshot snapshot, Input input, HarnessState state)
    {
        var bootstrapFields = snapshot.State.ValueKind == JsonValueKind.Object
            ? snapshot.State.EnumerateObject().Where(property => property.Name.Equals(
                "pendingInitialOwnerHistory", StringComparison.OrdinalIgnoreCase)).ToArray() : [];
        if (bootstrapFields.Length > 1 || bootstrapFields.Length == 1 &&
            bootstrapFields[0].Name != "pendingInitialOwnerHistory")
            throw new ArgumentException("The saved human bootstrap state is ambiguous.");
        if (snapshot.Submission.InitialHostOperation is not { } marker)
        {
            if (state.PendingInitialOwnerHistory is not null)
                throw new ArgumentException("An initial owner-history bootstrap has no admitted initial operation.");
            return null;
        }
        var context = ReadInitialOperationView(snapshot.Submission);
        if (snapshot.Submission.UserText.Length != 0 || snapshot.Submission.AcceptedContent.Count != 0 ||
            context.Mode == "main" && (!IsMainConversation(snapshot.Submission) ||
                snapshot.Run.Id != context.RootRunId || snapshot.Submission.ConversationId != context.MainConversationId) ||
            context.Mode == "coordinator" && (snapshot.Submission.ParentRunId is not null ||
                snapshot.Submission.Caller is not { Kind: EventActorKind.Service, Id: "cerebral.collaboration" } ||
                snapshot.Run.Id != context.Link!.TargetRunId))
            throw new ArgumentException("The initial operation does not match its actual Main or Coordinator.");

        if (snapshot.Run.CancelRequested || snapshot.Run.Status is WorkflowStatus.Cancelled or WorkflowStatus.Cancelling)
            return Finish(state, false, "The initial task operation was cancelled; no further action was requested.");

        if (state.PendingInitialOwnerHistory is { } history)
            return ReceiveInitialOwnerHistory(snapshot, input, state, history);
        // Explicit human subturns retain their ordinary scoped generation versions and reply
        // receipt. They are separate from the autonomous operation and take precedence over joins.
        if (state.PendingOwnerReplyRequestId is not null)
            return AdvanceCore(snapshot, input, state);
        if (snapshot.Signal.Kind == WorkflowSignalKind.OwnerMessage)
        {
            if (context.Mode != "main") throw new ArgumentException("Only the actual Main accepts an owner subturn.");
            ValidateInitialOwnerSignal(snapshot, state, snapshot.Signal.Data);
            if (state.HistoryLoaded) return ReceiveOwnerMessage(input, state, snapshot);
            var saved = new InitialOwnerHistory(1, snapshot.Run.Id, snapshot.Signal.Data.Clone());
            if (JsonSerializer.SerializeToUtf8Bytes(saved, Json).Length > 64 * 1024)
                throw new ArgumentException("The owner-message bootstrap exceeds its saved-state bound.");
            var arguments = Element(new { });
            var next = state with { Phase = "initial-owner-history", PendingArguments = arguments,
                PendingInitialOwnerHistory = saved };
            return Fits(next) ? Invoke(next, History, arguments) : InitialOwnerHistoryFailure(state, snapshot.Signal.Data);
        }

        if (context.Mode == "main" && state.Phase == "children" &&
            snapshot.Signal.Kind == WorkflowSignalKind.DependencyResults)
        {
            if (state.PendingCollaboration is not { } pending ||
                !JoinedDelegationMatches([pending.TargetRunId], snapshot.Signal.Data))
                throw new ArgumentException("The initial operation joined a different Coordinator attempt.");
            var next = RetainMainCoordinatorResult(input, state, snapshot.Signal.Data);
            var result = next.MainResult ?? throw new ArgumentException("The original Coordinator outcome is unavailable.");
            // This is an exact downstream reference, not the domain data or a replacement for
            // the leaf effect. The host projector resolves the original persisted chain.
            var handle = context.Service is null ? Element(new
            {
                schemaVersion = 1, rootRunId = context.RootRunId, rootRequestId = marker.HostRequestId,
                rootEffectId = marker.EffectId, taskId = pending.TaskId, attemptId = pending.AttemptId,
                coordinatorRunId = pending.TargetRunId, coordinatorRunRevision = result.TargetRunRevision,
                coordinatorOutcomeSha256 = result.OutcomeSha256, domainRequestId = context.DomainRequestId,
                resultLoaded = false
            }) : Element(new
            {
                schemaVersion = 1, executionShape = ConversationInitialServiceOperation.ExecutionShape,
                rootRunId = context.RootRunId, rootRequestId = marker.HostRequestId, rootEffectId = marker.EffectId,
                taskId = pending.TaskId, attemptId = pending.AttemptId, coordinatorRunId = pending.TargetRunId,
                coordinatorRunRevision = result.TargetRunRevision, coordinatorOutcomeSha256 = result.OutcomeSha256,
                resultLoaded = false
            });
            return new(Element(next), new CompleteWorkflow(handle, result.Status == WorkflowStatus.Completed,
                result.Status == WorkflowStatus.Completed ? null : "The original Coordinator did not complete successfully."));
        }

        if (state.Phase != "start" || snapshot.Signal.Kind != WorkflowSignalKind.EffectResult ||
            snapshot.Effect is not { } effect || effect.Id != marker.EffectId)
            throw new ArgumentException("The initial operation has no matching original host effect result.");
        if (context.Mode == "main")
        {
            if (effect.CommandId != MainCoordinateCommand || effect.CommandVersion != 1 ||
                effect.Arguments.GetProperty("requestId").GetString() != context.CoordinateRequestId)
                throw new ArgumentException("The initial Main effect is not its original registered coordination request.");
            return ReceiveOwnedCoordination(input, state with { Phase = "owned-coordinate",
                MainCoordinatorWork = true, PendingName = MainCoordinateTool, PendingArguments = effect.Arguments.Clone() },
                effect, snapshot.Run.Id);
        }
        if (context.Service is { } service)
            return CompleteInitialServiceOperation(state, service, effect);
        if (effect.CommandId != CerebralTaskWorkflowSchema.CommandId || effect.CommandVersion != 1 ||
            !JsonElement.DeepEquals(effect.Arguments, Element(context.Task!.NativeRequest)))
            throw new ArgumentException("The initial Coordinator effect does not match its frozen native task request.");
        return effect.State == WorkflowEffectState.Succeeded && effect.Result is { } data
            ? new(Element(state), new CompleteWorkflow(data.Clone()))
            : Finish(state, false, "The original task operation has a confirmed unsuccessful outcome; it was not replayed.");
    }

    private WorkflowStep ReceiveInitialOwnerHistory(AgentHarnessSnapshot snapshot, Input input,
        HarnessState state, InitialOwnerHistory pending)
    {
        if (pending.SchemaVersion != 1 || pending.RunId != snapshot.Run.Id ||
            state.Phase != "initial-owner-history" || state.PendingOwnerReplyRequestId is not null ||
            snapshot.Signal.Kind != WorkflowSignalKind.EffectResult ||
            snapshot.Effect is not { CommandId: History, CommandVersion: 1 } effect)
            throw new ArgumentException("The owner history result does not match its original bootstrap.");
        ValidateInitialOwnerSignal(snapshot, state with { Phase = "children" }, pending.Signal);
        MatchPending(state, effect);
        if (effect.State != WorkflowEffectState.Succeeded || effect.Result is not { } result)
            return InitialOwnerHistoryFailure(state, pending.Signal);
        try
        {
            var adopted = AdoptHistoryResult(input, state, result, snapshot.Run.Id, snapshot.Submission.ProfileId) with
                { Phase = "children", PendingInitialOwnerHistory = null, PendingArguments = null };
            if (!Fits(adopted)) return InitialOwnerHistoryFailure(state, pending.Signal);
            return ReceiveOwnerMessage(input, adopted, new AgentHarnessSnapshot(snapshot.Run with
                { Signal = new(WorkflowSignalKind.OwnerMessage, pending.Signal.Clone()) }));
        }
        catch (Exception error) when (error is ArgumentException or JsonException or InvalidOperationException)
        { return InitialOwnerHistoryFailure(state, pending.Signal); }
    }

    private static WorkflowStep InitialOwnerHistoryFailure(HarnessState state, JsonElement signal) =>
        OwnerReplyFailure(state with { Phase = "children", PendingInitialOwnerHistory = null,
            PendingOwnerReplyRequestId = signal.GetProperty("requestId").GetString(), PendingArguments = null },
            "The human reply context could not be confirmed; the original Coordinator wait remains active.");

    private static void ValidateInitialOwnerSignal(AgentHarnessSnapshot snapshot, HarnessState state, JsonElement signal)
    {
        ObjectFields(signal, ["requestId", "text", "waitingForRunIds"], []);
        var id = RequiredText(signal, "requestId", 128);
        var text = RequiredText(signal, "text", 8192);
        var bytes = new UTF8Encoding(false, true).GetBytes(text);
        var children = signal.GetProperty("waitingForRunIds");
        if (bytes.Length > 8192 || state.Phase != "children" || !state.MainCoordinatorWork ||
            state.PendingCollaboration is not { } pending || snapshot.Run.WaitingForRunIds.Count != 1 ||
            snapshot.Run.WaitingForRunIds[0] != pending.TargetRunId || children.ValueKind != JsonValueKind.Array ||
            children.GetArrayLength() != 1 || children[0].GetString() != pending.TargetRunId ||
            snapshot.Run.OwnerMessages.LastOrDefault() is not { Outcome: null } entry ||
            entry.RequestId != id || entry.WaitingForRunId != pending.TargetRunId ||
            entry.TextSha256 != Convert.ToHexStringLower(SHA256.HashData(bytes)))
            throw new ArgumentException("The human bootstrap does not match its actual admitted owner message and child wait.");
    }
}
