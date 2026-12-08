using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Conversation;

public sealed partial class ConversationAgentHarness
{
    private static JsonElement AgentDirectoryActionSchema() => Element(new
    {
        type = "object", properties = new
        {
            action = new { @const = "agentDirectory" }, request = AgentDirectoryContract.RequestSchema
        }, required = new[] { "action", "request" }, additionalProperties = false
    });

    private static void ValidateAgentDirectoryState(HarnessState state)
    {
        if (state.AgentDirectoryReads is { } reads &&
            (reads.Count > MaximumLookups || reads.Any(x => x.Length > 4096) ||
             reads.Distinct(StringComparer.Ordinal).Count() != reads.Count))
            throw new ArgumentException("Invalid bounded directory read state.");
        if (state.PendingAgentDirectory is { } pending)
        {
            _ = AgentDirectoryContract.ParseRequest(pending);
            if (!state.AgentDirectoryAvailable || state.Phase != "agent-directory" ||
                state.PendingArguments is not { } arguments || !JsonElement.DeepEquals(pending, arguments))
                throw new ArgumentException("Directory pending request is not bound to this phase.");
        }
        else if (state.Phase == "agent-directory") throw new ArgumentException("Directory request missing.");
    }

    private static WorkflowStep RequestAgentDirectory(Input input, HarnessState state, JsonElement action)
    {
        if (!state.AgentDirectoryAvailable)
            return Repair(input, state, "The current owned directory is unavailable; the helper catalog is a separate authority.");
        var arguments = action.GetProperty("request").Clone();
        _ = AgentDirectoryContract.ParseRequest(arguments);
        var key = arguments.GetRawText();
        var reads = state.AgentDirectoryReads ?? [];
        if (reads.Count >= MaximumLookups || reads.Contains(key, StringComparer.Ordinal))
            return Repair(input, state, "Directory reads are bounded or repeated; use the returned passive references.");
        var next = state with { Phase = "agent-directory", PendingAgentDirectory = arguments,
            PendingArguments = arguments, AgentDirectoryReads = [.. reads, key] };
        return Fits(next) ? Invoke(next, AgentDirectoryContract.CommandId, arguments) : ContextFull(state);
    }

    private static WorkflowStep ReceiveAgentDirectory(Input input, HarnessState state, WorkflowEffect effect)
    {
        MatchPending(state, effect);
        var request = AgentDirectoryContract.ParseRequest(state.PendingAgentDirectory ??
            throw new ArgumentException("Directory request missing."));
        var next = state with { PendingAgentDirectory = null, PendingArguments = null };
        string content;
        if (effect.State == WorkflowEffectState.Succeeded && effect.Result is { } result)
        {
            var read = AgentDirectoryContract.ParseRead(result);
            if (read.Limit != request.Limit || request.AgentId is { } id &&
                    (read.Disposition != "detail" || read.Detail?.Entry.AgentId != id) ||
                request.AgentId is null && read.Disposition == "detail" ||
                read.Disposition == "stale" && request.AfterAgentId is null ||
                request.AfterAgentId is { } after && read.Disposition != "stale" &&
                    (read.OwnershipRevision != request.OwnershipRevision || read.SnapshotToken != request.SnapshotToken ||
                     read.Items.Any(x => StringComparer.Ordinal.Compare(x.AgentId, after) <= 0)))
                throw new ArgumentException("Directory reply changed its exact request/page chain.");
            content = "Passive current owned-agent directory; not delegation, execution, filesystem or capacity authority. " +
                "Locations are human-owner-published and unverified. Stale means discard the page chain and explicitly restart.\n" + result.GetRawText();
        }
        else if (effect.State == WorkflowEffectState.Failed)
            content = "Owned directory unavailable; no global fallback or delegation.\n" + effect.Error;
        else return Finish(state, false, "Directory read unconfirmed; no automatic retry.");
        next = Append(next, "agent-directory." + effect.Id, "agent-reference", "user", content,
            ContextRequirement.Required, effect.Id, alreadyBounded: true);
        return RequestModel(input, next);
    }
}
