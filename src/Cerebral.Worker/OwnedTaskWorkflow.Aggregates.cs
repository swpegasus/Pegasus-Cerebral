using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    private static string AggregateKey(string runId, CerebralTaskCoordinate task) =>
        "aggregate-" + Hash(CerebralJson.Element(new { runId, task.Namespace, task.RecordId }));
    private Assignment? AssignmentFor(string runId, CerebralTaskCoordinate task)
    {
        var worker = state.Get<Assignment>(Bindings, runId);
        return worker?.Binding.FullTask.RecordId == task.RecordId && worker.Binding.FullTask.Namespace == task.Namespace
            ? worker : state.Get<Assignment>(Bindings, AggregateKey(runId, task));
    }
    private void SaveAssignment(string runId, CerebralTaskCoordinate task, Assignment assignment) =>
        state.Put(Bindings, assignment.Aggregate ? AggregateKey(runId, task) : runId, assignment);

    private Assignment PrepareAggregateClaim(WorkflowRun coordinator, CerebralTaskView task, string attemptId)
    {
        if (task.Kind is not ("plan" or "section"))
            throw new UnauthorizedAccessException("Coordinator self-claims are limited to actual aggregate plan/section tasks.");
        var existing = AssignmentFor(coordinator.Id, task.Task);
        if (existing is { State: "claiming" or "claimed" or "pendingReview" or "recovery" })
            throw new TaskWorkflowRecoveryException("This exact aggregate attempt is already retained; inspect before a fresh claim.");
        var member = host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!;
        var snapshot = WorkerExecutionSnapshot.Read(coordinator.Submission.SettingsSnapshot);
        var binding = new CerebralAgentTaskBinding(1, member.MainConversationId, coordinator.Id,
            member.ContextId, member.ConversationId, coordinator.Id, task.Task, attemptId,
            snapshot.CortexScope?.ProviderFingerprint ?? throw new UnauthorizedAccessException("Accepted provider required."));
        var assignment = new Assignment(binding, "claiming", ClaimedTask: task.Task, Aggregate: true);
        SaveAssignment(coordinator.Id, task.Task, assignment);
        return assignment;
    }

    private async Task<CerebralTaskEvidence> AggregateEvidenceAsync(WorkflowRun coordinator,
        Assignment assignment, CerebralTaskView aggregate, CancellationToken token)
    {
        var all = new List<CerebralTaskView>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null; var complete = false;
        for (var page = 0; page < 16; page++)
        {
            var result = await ListAsync(coordinator.Id, aggregate.Task.Namespace, 32, cursor, token).ConfigureAwait(false);
            all.AddRange(result.Items);
            cursor = result.NextAfterTaskId;
            if (cursor is null) { complete = true; break; }
            if (!seen.Add(cursor)) throw new InvalidDataException("The task page cursor repeated.");
        }
        if (!complete || all.Select(item => item.Task.RecordId).Distinct(StringComparer.Ordinal).Count() != all.Count)
            throw new InvalidDataException("The aggregate project task view is incomplete or changed; no completion inferred.");
        var byId = all.ToDictionary(item => item.Task.RecordId, StringComparer.Ordinal);
        bool Below(CerebralTaskView item)
        {
            var parent = item.ParentTaskId; var visited = new HashSet<string>(StringComparer.Ordinal);
            while (parent is not null)
            {
                if (!visited.Add(parent)) throw new InvalidDataException("Task ancestry changed or contains a cycle.");
                if (parent == aggregate.Task.RecordId) return true;
                if (!byId.TryGetValue(parent, out var previous))
                    throw new InvalidDataException("The aggregate task ancestry is incomplete.");
                parent = previous.ParentTaskId;
            }
            return false;
        }
        var coordinates = new List<CerebralTaskCoordinate>();
        foreach (var candidate in all.Where(item => item.Required && Below(item)).OrderBy(item => item.Task.RecordId, StringComparer.Ordinal))
        {
            var full = await FullAsync(coordinator, candidate.Task, token).ConfigureAwait(false);
            RequireProject(coordinator, full);
            if (full.State != "accepted" || full.ReviewAccepted != true || full.SubmittedTask is null)
                throw new UnauthorizedAccessException("Every required descendant must have its exact accepted submission before aggregate review.");
            coordinates.Add(full.SubmittedTask);
        }
        var digest = Hash(CerebralJson.Element(coordinates));
        return new("cerebral-aggregate-" + assignment.Binding.AttemptId + "-" + digest[..12],
            assignment.ClaimedTask ?? assignment.Binding.FullTask, assignment.Binding.AttemptId,
            "cerebral.workflow.aggregate", "Exact accepted submission references for " + coordinates.Count +
            " enumerated required descendant tasks. Searchable heads are not historical/all-archived project completeness. " +
            "Authoritative required-descendant closure is enforced transactionally by Cortex review; no extra execution proof is inferred.",
            "available", Location: aggregate.Task.RecordId, Sha256: digest, Pinned: true);
    }

    private async Task VerifyAggregateReviewAsync(WorkflowRun coordinator, Assignment assignment,
        CerebralTaskView loaded, IReadOnlyList<string> verified, bool accepting, CancellationToken token)
    {
        if (loaded.SubmittedTask != assignment.SubmittedTask || loaded.Evidence.Count != 1)
            throw new UnauthorizedAccessException("The aggregate submission identity changed.");
        if (!accepting) return;
        var expected = await AggregateEvidenceAsync(coordinator, assignment, loaded, token).ConfigureAwait(false);
        var actual = loaded.Evidence[0];
        if (verified.Count != 1 || verified[0] != expected.EvidenceId ||
            actual != expected || assignment.SubmittedRunHash != expected.Sha256)
            throw new UnauthorizedAccessException("The exact aggregate acceptance references changed or were not verified.");
    }
}
