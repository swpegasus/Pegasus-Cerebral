namespace Cerebral.Worker;

internal sealed record WorkerLogicalCapacitySnapshot(string Schema, DateTimeOffset SampledAt,
    string State, int? ConfiguredExecutionLimit, int ActiveExecutions, int? ExecutorHeadroom,
    int? OwnerQueueLimit, int? AdmittedOwnerWork, int? OwnerQueueHeadroom,
    bool AdmissionOpen, bool LocalResourceAdmissionOpen, ManagedSlotObservationPage ModelSlots,
    string Semantics);

/// <summary>Executor opportunities only, not established runnable inference. Local resource holds,
/// adapter admission, model readiness and exact invocation leases still apply; remote or tool-only
/// work may use an executor while local inference is paused.</summary>
internal sealed record WorkerLogicalCapacityPlan(int BaselineWorkers, int ReadyWorkerIterations,
    int RequestedAdditionalWorkers, int AdditionalExecutorCandidates, int? AdditionalQueueAdmissions,
    bool BaselineFitsConfiguredExecutionLimit, IReadOnlyList<string> Constraints);

/// <summary>Advisory selection, never a reservation. Saved chats do not own inference slots.
/// Every accepted iteration retains its original profile/budget snapshot and uses ordinary
/// scheduler admission plus its adapter's invocation lease. No model settings are changed.</summary>
internal static class WorkerLogicalCapacity
{
    internal static int ExecutionHeadroom(int configuredLimit, int activeExecutions)
    {
        if (configuredLimit is < 1 or > 16 || activeExecutions < 0) return 0;
        return Math.Max(0, configuredLimit - activeExecutions);
    }

    internal static WorkerLogicalCapacityPlan Plan(WorkerLogicalCapacitySnapshot snapshot,
        int readyWorkerIterations, int requestedAdditionalWorkers, int baselineWorkers = 5)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (readyWorkerIterations < 0 || requestedAdditionalWorkers < 0 || baselineWorkers < 1)
            throw new ArgumentOutOfRangeException(nameof(readyWorkerIterations));
        var constraints = new List<string>();
        var headroom = snapshot.ConfiguredExecutionLimit is { } maximum
            ? ExecutionHeadroom(maximum, snapshot.ActiveExecutions) : 0;
        if (!snapshot.AdmissionOpen) constraints.Add("scheduler_admission_held");
        if (snapshot.ConfiguredExecutionLimit is null) constraints.Add("execution_limit_unavailable");
        if (headroom == 0) constraints.Add("configured_executors_occupied");
        if (!snapshot.LocalResourceAdmissionOpen) constraints.Add("local_resource_admission_held");
        if (snapshot.ModelSlots.State != "observed") constraints.Add("model_slot_observation_incomplete");
        if (snapshot.ModelSlots.Models.Any(model => model.ManagedQuarantinedSlots > 0))
            constraints.Add("unknown_native_ownership_retained");
        var executorCandidates = snapshot.AdmissionOpen
            ? Math.Min(Math.Min(readyWorkerIterations, requestedAdditionalWorkers), headroom) : 0;
        // Queue headroom describes new submissions; already queued iterations need no new row.
        int? queueable = snapshot.OwnerQueueHeadroom is { } queue
            ? Math.Min(requestedAdditionalWorkers, Math.Max(0, queue)) : null;
        if (!snapshot.AdmissionOpen) queueable = 0;
        return new(baselineWorkers, readyWorkerIterations, requestedAdditionalWorkers, executorCandidates,
            queueable, snapshot.ConfiguredExecutionLimit >= baselineWorkers, constraints.AsReadOnly());
    }
}

/// <summary>Bounded aging by accepted grant opportunities, not wall-clock promises.
/// FIFO is maintained by the caller within each class. Call only under its existing
/// admission/allocator serialization, and record only a grant actually accepted.</summary>
internal sealed class WorkerReadyFairness
{
    internal const int MaximumPriorityBurst = 4;
    private int mainGrants, controlGrants;

    internal InferencePriority Select(bool mainReady, bool coordinatorReady, bool workerReady)
    {
        if (!mainReady && !coordinatorReady && !workerReady)
            throw new InvalidOperationException("No ready work was supplied.");
        if (workerReady && controlGrants >= MaximumPriorityBurst) return InferencePriority.Normal;
        if (coordinatorReady && mainGrants >= MaximumPriorityBurst) return InferencePriority.Coordinator;
        if (mainReady) return InferencePriority.Interactive;
        return coordinatorReady ? InferencePriority.Coordinator : InferencePriority.Normal;
    }

    internal void RecordGrant(InferencePriority granted, bool coordinatorWaiting, bool workerWaiting)
    {
        mainGrants = !coordinatorWaiting || granted == InferencePriority.Coordinator ? 0 :
            granted == InferencePriority.Interactive ? Math.Min(MaximumPriorityBurst, mainGrants + 1) : mainGrants;
        controlGrants = !workerWaiting || granted == InferencePriority.Normal ? 0 :
            Math.Min(MaximumPriorityBurst, controlGrants + 1);
    }
}
