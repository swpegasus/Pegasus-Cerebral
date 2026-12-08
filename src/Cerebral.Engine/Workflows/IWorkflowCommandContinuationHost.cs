using Cerebral.Contracts.Workflows;

namespace Cerebral.Engine.Workflows;

/// <summary>Product admission for one actual resumable command turn. All live caller,
/// package, provider and review checks occur outside SQLite. Match methods are pure.</summary>
public interface IWorkflowCommandContinuationHost
{
    WorkflowCommandOriginalBindingCapture CaptureOriginalBinding(WorkflowRun source,
        IWorkflowCommandHandler actualHandler, WorkflowCommandDescriptor frozenDescriptor);

    bool MatchesOriginalBindingStamp(WorkflowRun current,
        IWorkflowCommandHandler actualHandler, WorkflowCommandOriginalBinding frozen,
        string capturedStamp);

    IDisposable BeginCommandTurn(WorkflowRun source,
        IWorkflowCommandHandler actualHandler, int turn, bool resume);

    WorkflowCommandPreparationIdentity ValidateOriginal(WorkflowRun source,
        WorkflowCommandDescriptor descriptor, WorkflowCommandYield frozenYield, int turn);

    ValueTask<WorkflowContinuationAdmission> PrepareAsync(WorkflowRun source,
        WorkflowCommandDescriptor descriptor, WorkflowCommandYield frozenYield,
        WorkflowCommandPreparationIdentity identity, CancellationToken token);

    ValueTask<WorkflowContinuationAdmission> PrepareQueuedParentAsync(WorkflowRun source,
        WorkflowRun parent, WorkflowCommandFrame frame, CancellationToken token);

    /// <summary>Release a prepared candidate after a lost CAS or retain only its exact
    /// committed target. Called outside SQLite even when the admission commit throws.</summary>
    void FinishAdmission(string capturedStamp);

    bool MatchesAdmissionStamp(WorkflowRun source, WorkflowRun target,
        WorkflowContinuationAdmission admission, string yieldSha256);

    void RequireLookupScope(string originScope);
    void RequireReadScope(WorkflowRun originalSourceOrTarget, string origin);

    /// <summary>Borrow only the still-held original phase ticket for retained data reads.
    /// The scope grants no new command turn or dispatch authority.</summary>
    IDisposable BeginOriginalSourceReconciliation(WorkflowRun source,
        WorkflowCommandFrame? originalFrame, IWorkflowCommandHandler actualFrozenHandler);

    /// <summary>Borrow only the still-held original target ticket for retained data reads.</summary>
    IDisposable BeginOriginalTargetReconciliation(WorkflowRun source,
        WorkflowRun target, WorkflowCommandFrame frame,
        IWorkflowCommandHandler actualFrozenTargetHandler);

    ValueTask RequireResumeAsync(WorkflowRun source, WorkflowCommandFrame frame,
        WorkflowContinuationChildOutcome originalChild, CancellationToken token);

    ValueTask RequireCurrentDispatchAsync(WorkflowRun source, WorkflowRun target,
        WorkflowCommandFrame frame, WorkflowCommandDescriptor descriptor, CancellationToken token);

    ValueTask RequireOriginalReconciliationAsync(WorkflowRun source, WorkflowRun target,
        WorkflowCommandFrame frame, WorkflowCommandDescriptor descriptor, CancellationToken token);

    /// <summary>Only the still-held original handler instance may reconcile its source
    /// phase. A Resume phase also requires the versioned phase-aware contract.</summary>
    ValueTask RequireOriginalSourceReconciliationAsync(WorkflowRun source,
        WorkflowCommandFrame? originalFrame, IWorkflowCommandHandler actualHandler,
        CancellationToken token);
}
