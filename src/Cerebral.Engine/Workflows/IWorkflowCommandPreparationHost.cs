using Cerebral.Contracts.Workflows;

namespace Cerebral.Engine.Workflows;

/// <summary>A host verified that an opted-in definition or its original source binding became
/// unavailable before a serial command was accepted. The original run is held for review.</summary>
public sealed class WorkflowCommandPreparationUnavailableException(string message) : InvalidOperationException(message);

/// <summary>Product admission for a definition-proposed registered command. The Engine knows
/// no plugin identity, provider policy, or approval rule. External checks run outside SQLite.</summary>
public interface IWorkflowCommandPreparationHost
{
    /// <summary>Observe the actual registered definition evaluation, including a serialized
    /// engine decision. A product witness must match the final selected step before preparation.</summary>
    IDisposable BeginDefinitionEvaluation(WorkflowRun run, IWorkflowDefinition actualDefinition);

    /// <summary>Validate the original source and proposal without resolving a current provider.
    /// This identity permits an original intent lookup before new admission work.</summary>
    WorkflowCommandPreparationIdentity ValidateOriginal(WorkflowRun run,
        WorkflowDefinitionDescriptor definition, WorkflowStep frozenStep);

    /// <summary>Resolve and review the actual registered target outside the journal transaction.</summary>
    ValueTask<WorkflowCommandPreparationAdmission> PrepareAsync(WorkflowRun run,
        WorkflowDefinitionDescriptor definition, WorkflowStep frozenStep,
        WorkflowCommandPreparationIdentity original, CancellationToken cancellationToken);

    /// <summary>Compare captured immutable values only. No plugin code, IPC, provider query,
    /// filesystem work, lifecycle lock, or await is allowed inside the journal transaction.</summary>
    bool MatchesAdmissionStamp(WorkflowRun current, WorkflowHostCommandRequest frozenRequest,
        string sourceDecisionSha256, string stamp);

    void RequireLookupScope(string originScope);
    void RequireReadScope(WorkflowRun run, string origin);

    ValueTask RequireCurrentDispatchAsync(WorkflowRun run, WorkflowPendingPreparedCommand pending,
        WorkflowCommandDescriptor descriptor, CancellationToken cancellationToken);
    ValueTask RequireOriginalReconciliationAsync(WorkflowRun run, WorkflowPendingPreparedCommand pending,
        WorkflowCommandDescriptor descriptor, CancellationToken cancellationToken);
}
