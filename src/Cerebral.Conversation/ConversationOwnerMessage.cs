using System.Text.Json;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Conversation;

public sealed partial class ConversationAgentHarness
{
    private static void ValidateOwnerReplyState(HarnessState state, AgentHarnessSnapshot snapshot)
    {
        if (state.PendingOwnerReplyRequestId is not { } requestId) return;
        if (!IsMainConversation(snapshot.Submission) || state.Phase != "model" ||
            state.PendingCollaboration is not { } pending ||
            snapshot.Run.OwnerMessages.LastOrDefault() is not { Outcome: null } entry ||
            entry.RequestId != requestId || pending.TargetRunId != entry.WaitingForRunId ||
            snapshot.Run.WaitingForRunIds.Count != 1 ||
            snapshot.Run.WaitingForRunIds[0] != entry.WaitingForRunId)
            throw new ArgumentException("The saved owner reply has no matching Main and Coordinator wait.");
    }

    private static WorkflowStep ReceiveOwnerMessage(Input input, HarnessState state, AgentHarnessSnapshot snapshot)
    {
        var signal = snapshot.Signal.Data;
        if (!input.UseMainConversation || input.MainSourceRunId != snapshot.Run.Id ||
            state.Phase != "children" || !state.MainCoordinatorWork ||
            state.PendingCollaboration is not { } pending || state.PendingOwnerReplyRequestId is not null ||
            snapshot.Run.WaitingForRunIds.Count != 1 ||
            snapshot.Run.WaitingForRunIds[0] != pending.TargetRunId ||
            signal.ValueKind != JsonValueKind.Object ||
            !signal.TryGetProperty("requestId", out var idValue) || idValue.ValueKind != JsonValueKind.String ||
            idValue.GetString() is not { } requestId ||
            !signal.TryGetProperty("text", out var textValue) || textValue.ValueKind != JsonValueKind.String ||
            textValue.GetString() is not { } text ||
            !signal.TryGetProperty("waitingForRunIds", out var children) || children.ValueKind != JsonValueKind.Array ||
            children.GetArrayLength() != 1 || children[0].GetString() != pending.TargetRunId ||
            snapshot.Run.OwnerMessages.LastOrDefault() is not { Outcome: null } entry || entry.RequestId != requestId)
            throw new ArgumentException("The owner message does not match the waiting Main coordinator attempt.");
        try
        {
            var next = Append(state, "owner." + requestId, "owner-message", "user", text,
                ContextRequirement.Required, null) with
            { Phase = "model", PendingOwnerReplyRequestId = requestId, PendingGeneration = null };
            var prepared = PrepareGenerationEnvelope(input, next);
            if (prepared.State.LocalGenerationV2 is not null)
                prepared = (prepared.State with { PendingArguments = prepared.Arguments.Clone() }, prepared.Arguments);
            else if (prepared.State.ReasoningAdjustment is { } reasoning)
                prepared = (prepared.State with { PendingArguments = null,
                    PendingReasoningGeneration = new(1, reasoning.RunId, 3,
                        ReasoningArgumentsSha256(prepared.Arguments)) }, prepared.Arguments);
            if (prepared.State.TaskBudget is { } budget)
                prepared = (prepared.State with { PendingArguments = null, PendingReasoningGeneration = null,
                    PendingTaskBudgetGeneration = new(1, budget.RunId, 4,
                        ReasoningArgumentsSha256(prepared.Arguments)) }, prepared.Arguments);
            if (!Fits(prepared.State) || !EnvelopeFits(prepared.Arguments))
                return OwnerReplyFailure(next, "The bounded reply context is full; coordinator work remains active.");
            return Invoke(prepared.State, Generate, prepared.Arguments);
        }
        catch (Exception error) when (error is DurableProjectionCapacityException or ArgumentException or InvalidOperationException)
        {
            return OwnerReplyFailure(state with { PendingOwnerReplyRequestId = requestId },
                "The bounded reply context could not be prepared; coordinator work remains active.");
        }
    }

    private static WorkflowStep ReceiveOwnerReplyModel(Input input, HarnessState state,
        WorkflowEffect effect, AgentHarnessSnapshot snapshot)
    {
        if (state.PendingOwnerReplyRequestId is not { } requestId || state.Phase != "model" ||
            !input.UseMainConversation || effect.CommandId != Generate ||
            snapshot.Run.OwnerMessages.LastOrDefault() is not { Outcome: null } entry ||
            entry.RequestId != requestId || snapshot.Run.WaitingForRunIds.Count != 1 ||
            snapshot.Run.WaitingForRunIds[0] != entry.WaitingForRunId ||
            state.PendingCollaboration?.TargetRunId != entry.WaitingForRunId)
            throw new ArgumentException("The owner reply has no matching generation effect.");
        try { state = ConsumePendingNormalGeneration(state, effect); }
        catch (ArgumentException) { return OwnerReplyFailure(state, "The reply result did not match its request; no answer was delivered."); }
        if (effect.State != WorkflowEffectState.Succeeded || effect.Result is not { } result)
            return OwnerReplyFailure(state, "Reply generation failed with a confirmed outcome; coordinator work remains active.");
        try
        {
            var data = result.Deserialize<GenerationData>(Json);
            if (data is null || data.OutputOmitted || data.Generation is not { Text: not null } generation ||
                generation.Finish != ModelGenerationFinish.Stop ||
                data.Context is not { Status: ContextProjectionStatus.Ready } ready ||
                ready.ContextRevision != state.ContextRevision || ready.ExclusionRevision != state.ExclusionRevision)
                return OwnerReplyFailure(state, "Reply generation was incomplete; no answer was delivered.");
            var action = Parse(generation.Text);
            ValidateAction(action);
            if (action.GetProperty("action").GetString() != "reply")
                return OwnerReplyFailure(state, "Generation did not return a reply; no action was taken.");
            var text = action.GetProperty("text").GetString()!;
            state = Append(state, "owner.reply." + requestId, "owner-reply", "assistant", text,
                ContextRequirement.Reducible, effect.Id);
            return new(Element(state with { Phase = "children", PendingOwnerReplyRequestId = null }),
                new ReplyWhileWaiting(requestId, text));
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or DurableProjectionCapacityException)
        {
            return OwnerReplyFailure(state, "Reply output failed bounded validation; no answer was delivered.");
        }
    }

    private static WorkflowStep OwnerReplyFailure(HarnessState state, string reason)
    {
        var requestId = state.PendingOwnerReplyRequestId ??
            throw new ArgumentException("The owner reply request identity is missing.");
        return new(Element(state with { Phase = "children", PendingOwnerReplyRequestId = null,
            PendingArguments = null, PendingReasoningGeneration = null, PendingTaskBudgetGeneration = null }),
            new ReplyWhileWaiting(requestId, null, reason));
    }
}
