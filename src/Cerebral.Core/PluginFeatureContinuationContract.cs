using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Core;

/// <summary>An optional, versioned service command protocol. The proposal is only data;
/// the host must admit an actual registered command under the saved caller's authority.</summary>
public static class PluginFeatureContinuationV1
{
    public const string RequiredHostFacet = "plugin-feature-continuation/1";

    public static PluginFeatureYieldV1 Request(PluginFeatureCommandContextV1 context,
        string intentKey, PluginFeatureRequirementV1 requirement, JsonElement arguments,
        JsonElement state, int resumeMaximumMilliseconds,
        int recoveryMaximumMilliseconds = 0)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (state.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
            resumeMaximumMilliseconds < 1 || recoveryMaximumMilliseconds < 0)
            throw new ArgumentException("The continuation state or requested time window is invalid.");
        var proposal = PluginFeatureContractV1.CreateProposal(intentKey,
            context.ExpectedChat, requirement, arguments);
        return new(proposal, state.Clone(), resumeMaximumMilliseconds,
            recoveryMaximumMilliseconds);
    }
}

public sealed record PluginFeatureCommandContextV1(WorkflowCommandContext Command,
    PluginFeatureChatBindingV1 ExpectedChat, int Turn);
public sealed record PluginFeatureCommandResumeV1(PluginFeatureCommandContextV1 Invocation,
    JsonElement State, PluginFeatureReceiptV1 Child);
public abstract record PluginFeatureCommandStepV1;
public sealed record PluginFeatureCompletedV1(WorkflowCommandResult Result)
    : PluginFeatureCommandStepV1;
public sealed record PluginFeatureYieldV1(PluginFeatureProposalV1 Proposal,
    JsonElement State, int ResumeMaximumMilliseconds,
    int RecoveryMaximumMilliseconds = 0) : PluginFeatureCommandStepV1;

/// <summary>Start and every later Resume must return before the execution slot is released.
/// Resume accepts frozen host evidence and must be replay safe; it never re-enters Execute.</summary>
public interface IPluginFeatureResumableCommandV1 : IWorkflowCommandHandler
{
    ValueTask<PluginFeatureCommandStepV1> StartFeatureAsync(
        PluginFeatureCommandContextV1 context, CancellationToken token);
    ValueTask<PluginFeatureCommandStepV1> ResumeFeatureAsync(
        PluginFeatureCommandResumeV1 context, CancellationToken token);
}

/// <summary>Optional exact original-instance reconciliation of one saved Start or Resume
/// phase. No new command turn or provider execution is admitted by this callback.</summary>
public sealed record PluginFeatureCommandPhaseReconciliationV1(
    PluginFeatureCommandContextV1 Original, PluginFeatureCommandResumeV1? Resume);
public interface IPluginFeatureResumablePhaseReconciliationV1 : IPluginFeatureResumableCommandV1
{
    ValueTask<WorkflowCommandResult> ReconcileFeaturePhaseAsync(
        PluginFeatureCommandPhaseReconciliationV1 context, CancellationToken token);
}
