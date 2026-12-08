using Cerebral.Contracts.Workflows;

namespace Cerebral.Engine.Workflows;

/// <summary>Host-owned authority for a first prepared operation. External review and
/// provider checks run outside SQLite; only MatchesAdmissionStamp runs in its transaction.</summary>
public interface IWorkflowInitialHostCommandAdmission
{
    void RequireLookupScope(string originScope);
    void RequireReadScope(WorkflowRun run, string origin);
    /// <summary>Verify the original client proposal and its supplied digest without
    /// current provider, profile or Coordinator resolution. Call before intent lookup.</summary>
    void RequireOriginalProposalDigest(WorkflowInitialHostOperationRequest request);
    string CaptureAdmissionStamp(WorkflowInitialHostOperationRequest request,
        WorkflowDefinitionDescriptor definition, WorkflowCommandDescriptor command);
    bool MatchesAdmissionStamp(WorkflowRun candidate, WorkflowInitialHostOperationMarker marker,
        string stamp);
    ValueTask RequireCurrentDispatchAsync(WorkflowRun run, WorkflowInitialHostOperationMarker marker,
        WorkflowCommandDescriptor command, CancellationToken cancellationToken);
    ValueTask RequireOriginalReconciliationAsync(WorkflowRun run, WorkflowInitialHostOperationMarker marker,
        WorkflowCommandDescriptor command, CancellationToken cancellationToken);
}
