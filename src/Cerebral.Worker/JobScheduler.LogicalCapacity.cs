using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

public sealed partial class JobScheduler
{
    private readonly WorkerReadyFairness workflowReadyFairness = new();
    // Ready discovery is bounded per pass. Retaining independent class cursors prevents
    // an ineligible old prefix from hiding later rows forever; reaching the end wraps.
    private long foregroundReadyAfterRow, sourceBoundReadyAfterRow;

    /// <summary>Read-only, non-atomic capacity projection. Never enters provider I/O,
    /// configuration normalization, model loading or an admission reservation.</summary>
    internal WorkerLogicalCapacitySnapshot ObserveLogicalWorkerCapacity()
    {
        var captured = WithResourceAdmission(paused => store.Locked(() =>
        {
            var settings = store.Get<HostSettings>("settings", "host");
            var maximum = settings is { MaxConcurrentJobs: >= 1 and <= 16 }
                ? settings.MaxConcurrentJobs : (int?)null;
            var queueLimit = settings is { QueueCapacity: >= 1 and <= 1000 }
                ? settings.QueueCapacity : (int?)null;
            var active = ForegroundRunningCount;
            var admitted = store.ActiveJobs().Count(job => job.PeerGrantId is null) +
                (workflows?.Store.CountActive() ?? 0);
            var open = maximum is not null && queueLimit is not null &&
                sourceRecoveryFence?.IsOpen != false &&
                !IntentionalHoldBlocksAdmission() && workflows?.Engine?.IsPaused != true;
            return (Maximum: maximum, QueueLimit: queueLimit, Active: active, Admitted: admitted,
                Open: open, LocalOpen: !paused);
        }));
        // The runtime lifecycle must never be acquired while holding StateStore/resource admission.
        // Its counters are a separate sample, not a joint dispatch fence or GPU placement proof.
        var slots = runtime.ObserveManagedSlots();
        return new("cerebral.logical-worker-capacity/1", DateTimeOffset.UtcNow,
            captured.Maximum is null || captured.QueueLimit is null ? "unavailable" : "observed",
            captured.Maximum, captured.Active,
            captured.Maximum is { } maximum ? WorkerLogicalCapacity.ExecutionHeadroom(maximum, captured.Active) : null,
            captured.QueueLimit, captured.Admitted,
            captured.QueueLimit is { } queue ? Math.Max(0, queue - captured.Admitted) : null,
            captured.Open, captured.LocalOpen, slots,
            "Saved worker chats and ready task iterations are distinct from executor ownership and inference slots. " +
            "Configured executor limits remain unchanged; native/remote adapter leases decide actual inference. " +
            "Saturated or single-executor work waits without preempting accepted or uncertain effects. " +
            "Ready priority and FIFO apply within the eligible considered cohort; bounded rotating discovery does not promise a global total order.");
    }

    private WorkflowRun SelectReadyWorkflow(IReadOnlyList<WorkflowRun> candidates)
    {
        var main = candidates.Any(run => WorkerInferencePriority.ForSubmission(run.Submission) == InferencePriority.Interactive);
        var coordinator = candidates.Any(run => WorkerInferencePriority.ForSubmission(run.Submission) == InferencePriority.Coordinator);
        var worker = candidates.Any(run => WorkerInferencePriority.ForSubmission(run.Submission) == InferencePriority.Normal);
        var priority = workflowReadyFairness.Select(main, coordinator, worker);
        return candidates.Where(run => WorkerInferencePriority.ForSubmission(run.Submission) == priority)
            .OrderBy(run => run.CreatedAt).ThenBy(run => run.Id, StringComparer.Ordinal).First();
    }

    private void ObserveReadyWorkflowGrant(WorkflowRun accepted, IReadOnlyList<WorkflowRun> candidates) =>
        workflowReadyFairness.RecordGrant(WorkerInferencePriority.ForSubmission(accepted.Submission),
            candidates.Any(run => run.Id != accepted.Id &&
                WorkerInferencePriority.ForSubmission(run.Submission) == InferencePriority.Coordinator),
            candidates.Any(run => run.Id != accepted.Id &&
                WorkerInferencePriority.ForSubmission(run.Submission) == InferencePriority.Normal));
}
