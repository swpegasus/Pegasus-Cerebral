using Cerebral.Contracts.Workflows;

namespace Cerebral.Engine.Workflows;

/// <summary>Product policy stays outside the Engine. Implementations resolve authority and
/// provider lifetime outside SQLite; only MatchesAdmissionStamp may run inside its transaction.</summary>
public interface IWorkflowHostCommandAdmission
{
    /// <summary>Authenticate the caller's current data scope before an intent lookup,
    /// including when the original resolved run/RID is unknown to the caller.</summary>
    void RequireLookupScope(string originScope);

    /// <summary>Current caller/data access only. Reading an original stored receipt must not
    /// depend on a replacement provider or a still-loaded original provider.</summary>
    void RequireReadScope(WorkflowRun run, string origin);

    /// <summary>Verify the caller's original proposal digest and perform operation-specific
    /// review, then capture a bounded current binding. This runs outside the transaction.</summary>
    string CaptureAdmissionStamp(WorkflowRun run, WorkflowHostCommandRequest request,
        WorkflowCommandDescriptor descriptor);

    /// <summary>Pure, bounded comparison against already captured trusted values. No provider,
    /// plugin, filesystem, IPC, lifecycle lock or asynchronous operation is permitted here.</summary>
    bool MatchesAdmissionStamp(WorkflowRun current, WorkflowHostCommandRequest request, string stamp);

    /// <summary>Recheck the original admitted binding before effect dispatch. Implementations
    /// retain their own provider-generation protection through the actual provider boundary.</summary>
    ValueTask RequireCurrentDispatchAsync(WorkflowRun run, WorkflowPendingHostCommand pending,
        WorkflowCommandDescriptor descriptor, CancellationToken cancellationToken);

    /// <summary>Inspect only the original provider/effect for uncertain reconciliation; never
    /// retarget an unknown effect to a replacement instance.</summary>
    ValueTask RequireOriginalReconciliationAsync(WorkflowRun run, WorkflowPendingHostCommand pending,
        WorkflowCommandDescriptor descriptor, CancellationToken cancellationToken);
}
