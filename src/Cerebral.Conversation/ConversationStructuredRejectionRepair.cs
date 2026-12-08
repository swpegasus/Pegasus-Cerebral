using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Conversation;

public sealed partial class ConversationAgentHarness
{
    public const string StructuredRejectionRepairVersion = "1.0.9-structured-rejection-repair.1";
    private readonly bool useStructuredRejectionRepair;
    private enum StructuredRejectionRepairEdition { Enabled }
    private sealed record StructuredRejectionRepairState(int SchemaVersion, string RunId);

    private ConversationAgentHarness(StructuredRejectionRepairEdition edition) : this(true)
    {
        useStructuredRejectionRepair = edition == StructuredRejectionRepairEdition.Enabled;
        Descriptor = Descriptor with { Version = StructuredRejectionRepairVersion };
    }

    /// <summary>Explicit policy for a verified host rejection; accepted earlier editions are unchanged.</summary>
    public static ConversationAgentHarness CreateStructuredRejectionRepairEdition() =>
        new(StructuredRejectionRepairEdition.Enabled);

    private static int TaskBudgetCommandVersion(HarnessState state) =>
        state.StructuredRejectionRepair is not null && state.PendingOwnerReplyRequestId is null ? 5 : 4;

    private static string? StructuredRejectionOrigin(WorkflowSubmission submission) =>
        submission.ParentRunId is not null &&
            submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.coordination" } ? "worker" :
        submission.ParentRunId is null &&
            submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.collaboration" } ? "coordinator" :
        submission.ParentRunId is null &&
            submission.Caller is { Kind: EventActorKind.User, Id: "owner" } ? "owner" : null;

    private static void ValidateStructuredRejectionRepairState(HarnessState state,
        AgentHarnessSnapshot snapshot, bool enabled)
    {
        if (snapshot.State.ValueKind == JsonValueKind.Object)
        {
            var fields = snapshot.State.EnumerateObject().Where(property =>
                property.Name.Equals("structuredRejectionRepair", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (fields.Length > 1 || fields.Length == 1 && fields[0].Name != "structuredRejectionRepair")
                throw new ArgumentException("The structured-rejection policy marker is ambiguous.");
            if (fields.Length == 1)
                ObjectFields(fields[0].Value, ["schemaVersion", "runId"], []);
        }
        if (enabled != (state.StructuredRejectionRepair is not null))
            throw new ArgumentException("The structured-rejection policy belongs to another accepted edition.");
        if (!enabled) return;
        if (snapshot.Submission.DefinitionId != Id ||
            snapshot.Submission.DefinitionVersion != StructuredRejectionRepairVersion ||
            snapshot.Run.Id != snapshot.Submission.RequestId ||
            state.StructuredRejectionRepair is not { SchemaVersion: 1 } marker || marker.RunId != snapshot.Run.Id ||
            StructuredRejectionOrigin(snapshot.Submission) is not { } origin ||
            state.TaskBudget is { } budget && (budget.Origin != origin || budget.RunId != snapshot.Run.Id ||
                budget.ProfileId != snapshot.Submission.ProfileId))
            throw new ArgumentException("The structured-rejection policy does not match its accepted owner and run.");
    }

    private static WorkflowStep? ReceiveStructuredRejection(Input input, HarnessState state,
        WorkflowEffect effect, AgentHarnessSnapshot snapshot)
    {
        if (state.StructuredRejectionRepair is null || effect.CommandVersion != 5 ||
            effect.State != WorkflowEffectState.Failed || effect.Result is not { } result)
            return null;

        // This is a committed host decision, not a reconstruction of native execution proof.
        // Only generate@5 may issue this Failed/Unknown shape after all owned cleanup settles.
        // Error text, adapter names and policy markers never establish that host disposition.
        if (!result.TryGetProperty("generation", out var value) ||
            value.Deserialize<ModelGenerationResult>(Json) is not { Finish: ModelGenerationFinish.Unknown })
            return null;
        ValidateStructuredRejectionRepairState(state, snapshot, enabled: true);
        if (state.Phase != "model" || state.PendingOwnerReplyRequestId is not null ||
            state.TaskBudget is null || state.PendingTaskBudgetGeneration is not { CommandVersion: 5 } ||
            snapshot.Signal.Kind != WorkflowSignalKind.EffectResult || effect.CommandId != Generate ||
            string.IsNullOrWhiteSpace(effect.Id))
            throw new ArgumentException("The structured rejection has no matching pending normal generation.");
        MatchPendingReasoningGeneration(state, effect);
        ObjectFields(result, ["generation", "prepared", "elapsedMilliseconds", "firstTokenMilliseconds", "outputOmitted", "context"], []);
        ObjectFields(value, ["finish", "text", "generatedTokens", "evaluatedTokens", "cancellationConfirmed", "error"], []);
        ObjectFields(result.GetProperty("prepared"), ["instanceId", "adapterId", "adapterVersion", "modelId",
            "inputTokens", "effectiveContext", "responseBudget", "countBasis", "desiredResponseBudget", "safetyReserveTokens",
            "reasoningReserveTokens", "combinedGenerationBudget", "isBudgetClamped", "unallocatedTokens"], []);
        ObjectFields(result.GetProperty("context"), ["status", "contextRevision", "exclusionRevision",
            "includedSources", "omissions", "metadata", "reason"], []);
        var data = result.Deserialize<GenerationData>(Json);
        if (data is not { OutputOmitted: false, Generation: { Text.Length: 0, CancellationConfirmed: false } generation,
                Prepared: { } prepared, Context: { Status: ContextProjectionStatus.Ready } ready } ||
            result.GetProperty("outputOmitted").ValueKind != JsonValueKind.False ||
            !result.GetProperty("elapsedMilliseconds").TryGetInt64(out var elapsed) || elapsed < 0 ||
            result.GetProperty("firstTokenMilliseconds").ValueKind != JsonValueKind.Null ||
            ready.ContextRevision != state.ContextRevision || ready.ExclusionRevision != state.ExclusionRevision ||
            ready.Metadata != prepared || !JsonElement.DeepEquals(Element(prepared), result.GetProperty("prepared")) ||
            !JsonElement.DeepEquals(result.GetProperty("context").GetProperty("metadata"), result.GetProperty("prepared")) ||
            !RequiredReadDisplayProjectionIncluded(state, ready) ||
            !StructuredRejectionSourcesMatch(state, ready) ||
            !ValidStructuredRejectionMetadata(state, prepared, generation))
            throw new ArgumentException("The structured rejection did not confirm its exact context, counts and withheld output.");

        // One identity spans parse/non-object failures and changing diagnostics/counts. The
        // existing two-correction bound cannot be replenished by a different malformed response.
        return Repair(input, ConsumePendingNormalGeneration(state, effect),
            "The completed response was withheld by the host because it did not satisfy the structured response boundary. " +
            "Return exactly one complete JSON action matching the supplied response schema. " +
            "Do not quote, wrap, or reconstruct the rejected response. No action from it was executed; do not repeat completed work.",
            "host-structured-output-rejection/1");
    }

    private static bool StructuredRejectionSourcesMatch(HarnessState state, ContextProjection projection)
    {
        var window = Window(state);
        ContextValidation.ValidateWindow(window);
        if (projection.IncludedSources is null || projection.Omissions is null) return false;
        var optional = window.Contributions.Where(source => source.Requirement == ContextRequirement.Optional)
            .Select(source => source.Id).ToHashSet(StringComparer.Ordinal);
        if (projection.Omissions.Any(omission => omission is null || !optional.Contains(omission.Id))) return false;
        var excluded = projection.Omissions.Select(omission => omission.Id).ToHashSet(StringComparer.Ordinal);
        if (excluded.Count != projection.Omissions.Count) return false;
        // Ready reports checkpoint coverage first, followed by the retained live sources.
        // Compaction removes covered contributions; their exact revisions remain in the checkpoint.
        var expected = (window.Checkpoint?.CoveredSources ?? []).Concat(window.Contributions
            .Where(source => !excluded.Contains(source.Id))
            .Select(source => new ContextSourceReference(source.Id, source.SourceRevision)));
        return expected.SequenceEqual(projection.IncludedSources);
    }

    private static bool ValidStructuredRejectionMetadata(HarnessState state, PreparedModelMetadata prepared,
        ModelGenerationResult generation)
    {
        static bool Label(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);
        return Label(prepared.InstanceId) && Label(prepared.AdapterId) && Label(prepared.AdapterVersion) &&
            Label(prepared.ModelId) && Label(prepared.CountBasis) && prepared.InputTokens > 0 &&
            prepared.EffectiveContext is >= 512 and <= 1048576 &&
            prepared.EffectiveContext == state.SelectedContextTokens &&
            prepared.ResponseBudget is >= 128 and <= 131072 && prepared.ResponseBudget == state.SelectedResponseTokens &&
            prepared.DesiredResponseBudget == prepared.ResponseBudget && prepared.SafetyReserveTokens >= 0 &&
            prepared.ReasoningReserveTokens is >= 0 and <= 32768 &&
            (long)prepared.InputTokens + prepared.ResponseBudget + prepared.ReasoningReserveTokens + prepared.SafetyReserveTokens <= prepared.EffectiveContext &&
            generation.EvaluatedTokens == prepared.InputTokens && generation.GeneratedTokens is >= 0 &&
            generation.GeneratedTokens <= (long)prepared.ResponseBudget + prepared.ReasoningReserveTokens &&
            generation.PromptCache is null;
    }
}
