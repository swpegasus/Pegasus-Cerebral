using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    internal async Task<object> SubmitChildrenAsync(string sourceRunId, IReadOnlyList<string> runIds,
        CancellationToken token)
    {
        var coordinator = Coordinator(sourceRunId);
        if (coordinator.Id != sourceRunId || runIds.Count is < 1 or > 8 ||
            runIds.Distinct(StringComparer.Ordinal).Count() != runIds.Count)
            throw new UnauthorizedAccessException("A bounded exact Coordinator child-result set is required.");
        var results = new List<object>();
        foreach (var id in runIds)
        {
            var target = host.Store.Get(id);
            if (target.Submission.ParentRunId != coordinator.Id)
                throw new UnauthorizedAccessException("The joined worker belongs to another native Coordinator attempt.");
            if (target.Submission.AgentTaskBinding is not { } binding)
            { results.Add(new { runId = id, state = "unboundLocalResult", submitted = false }); continue; }
            var assignment = AssignmentFor(id, binding.FullTask) ??
                throw new UnauthorizedAccessException("The joined task assignment is unavailable.");
            if (assignment.State == "pendingReview" && assignment.SubmittedTask is not null)
            {
                results.Add(new { runId = id, state = "pendingReview", task = assignment.Binding.FullTask,
                    submission = assignment.SubmittedTask, submitted = true, accepted = false });
                continue;
            }
            if (!target.IsTerminal || target.Effect?.State == WorkflowEffectState.Unknown)
                throw new TaskWorkflowRecoveryException("A joined task still has uncertain owned work; no submission was fabricated.");
            if (target.Status == WorkflowStatus.Completed && binding.SelectJobEvidenceBeforeSubmit)
            {
                var candidates = SourceJobs(target);
                if (candidates.Count > 0)
                {
                    await RequireRetainedProviderAsync(coordinator, "cortex_task", token).ConfigureAwait(false);
                    results.Add(new CerebralJobEvidenceSelection("copySelectionRequired", target.Id, target.Revision,
                        assignment.Binding.FullTask, binding.AttemptId, candidates.Select(item => item.Candidate).ToArray(), true));
                    continue; // No export, submission or deterministic terminal request ID was consumed.
                }
            }
            var requestId = "terminal-" + Hash(CerebralJson.Element(new { target.Id, target.Revision,
                binding.FullTask, binding.AttemptId }));
            var receipt = await ExecuteAsync(coordinator.Id, new(requestId,
                target.Status == WorkflowStatus.Completed ? "submit" : "recover",
                assignment.Binding.FullTask, TargetRunId: id, ExpectedTargetRunRevision: target.Revision,
                Note: target.Status == WorkflowStatus.Completed
                    ? "Coordinator submitted the exact terminal local worker result and original journal evidence; acceptance remains separate."
                    : "Coordinator observed terminal " + target.Status + "; reconcile actual task/attempt evidence before a fresh decision."),
                token).ConfigureAwait(false);
            results.Add(new { runId = id, receipt, submitted = receipt.State == "pendingReview", accepted = false });
        }
        return new { state = "joinedResultsProcessed", results,
            semantics = "Coordinator control under its own admitted grant. Local completion is not backend acceptance." };
    }
}
