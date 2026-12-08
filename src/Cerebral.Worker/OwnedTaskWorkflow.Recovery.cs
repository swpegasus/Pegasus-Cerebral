using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    internal async Task<object> ReconcileAsync(string sourceRunId, string workerRunId,
        CerebralTaskCoordinate task, CancellationToken token)
    {
        var coordinator = Coordinator(sourceRunId);
        if (coordinator.Id != sourceRunId)
            throw new UnauthorizedAccessException("Only the actual Coordinator or owner may reconcile an assignment.");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var assignment = AssignmentFor(workerRunId, task) ??
                throw new UnauthorizedAccessException("The exact retained assignment is unavailable.");
            var binding = assignment.Binding;
            var original = Coordinator(binding.CoordinatorRunId);
            if (original.Submission.ConversationId != coordinator.Submission.ConversationId ||
                binding.FullTask.Namespace != task.Namespace || binding.FullTask.RecordId != task.RecordId)
                throw new UnauthorizedAccessException("The task recovery belongs to another actual owner.");
            var full = await FullAsync(coordinator, task, token).ConfigureAwait(false);
            RequireProject(coordinator, full);
            var run = host.Store.TryGet(workerRunId);
            if (full.AttemptId == binding.AttemptId && full.ParticipantTaskId == binding.WorkerConversationId)
            {
                if (assignment.Aggregate && full.State == "active")
                {
                    SaveAssignment(workerRunId, task, assignment with { State = "claimed",
                        ClaimedTask = full.Task, Binding = binding with { FullTask = full.Task },
                        RecoveryReason = "Exact aggregate claim observed; original write acknowledgment remains unknown." });
                }
                else if (run is null && full.State == "active")
                {
                    // This observes the committed claim only. The missing native dispatch is
                    // never replayed by reconciliation; owner Recover/Reopen permits a fresh decision.
                    state.Put(Bindings, workerRunId, assignment with { State = "recovery",
                        RecoveryReason = "Claim observed; native worker was not admitted. Explicit recover/reopen required." });
                }
                else if (run is not null && full.State == "pendingReview" && full.SubmittedTask is not null &&
                    full.Evidence.Count == 1)
                {
                    var proof = assignment.Aggregate
                        ? await AggregateEvidenceAsync(coordinator, assignment, full, token).ConfigureAwait(false)
                        : RuntimeEvidence(run, run.Submission.AgentTaskBinding!.FullTask, binding.AttemptId);
                    if (!assignment.Aggregate && (assignment.SubmittedRunRevision != run.Revision ||
                        assignment.SubmittedProof is not { } savedProof ||
                        !System.Text.Json.JsonElement.DeepEquals(savedProof, ObservedRuntimeProof(run,
                            run.Submission.AgentTaskBinding!.FullTask, binding.AttemptId))))
                        throw new UnauthorizedAccessException("The original observed terminal revision/proof changed; reconciliation cannot retag it.");
                    var observed = full.Evidence[0];
                    if (observed.EvidenceId != proof.EvidenceId || observed.Task != proof.Task ||
                        observed.AttemptId != proof.AttemptId || observed.Source != proof.Source ||
                        observed.Sha256 != proof.Sha256 || observed.Location != proof.Location)
                        throw new UnauthorizedAccessException("The observed submission does not match the exact local attempt evidence.");
                    SaveAssignment(workerRunId, task, assignment with { State = "pendingReview",
                        Binding = binding with { FullTask = full.Task }, SubmittedTask = full.SubmittedTask,
                        SubmittedRunRevision = run.Revision,
                        SubmittedRunHash = proof.Sha256,
                        RecoveryReason = "Exact provider record adopted after explicit inspection; original write acknowledgment remains unknown." });
                }
            }
            else if ((run is null || assignment.Aggregate) && full.AttemptId is null && full.State == "pending" &&
                full.Task.Revision > binding.FullTask.Revision)
            {
                // A deliberate backend Recover/Reopen replaced the old head. Its immutable
                // history and this local plan remain retained, but the old child cannot dispatch.
                SaveAssignment(workerRunId, task, assignment with { State = "reconciledNoDispatch",
                    RecoveryReason = "Owner reopened the task after inspection; old native dispatch was never admitted." });
                if (state.Get<NextSelection>("owned-task-selection", workerRunId) is { } selection)
                    state.Put("owned-task-selection", workerRunId, selection with { State = "reconciledNoDispatch" });
                var member = host.OwnedContexts.Owner(binding.WorkerConversationId);
                if (member is { Lifetime: "oneOff", Retired: false })
                {
                    var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, member.MainConversationId)!;
                    host.OwnedContexts.Retire(main.Id, main.ProfileId, main.ProjectId, member.ContextId);
                }
            }
            Publish(coordinator.Id);
            return new { task = full.Task, attemptId = binding.AttemptId,
                state = AssignmentFor(workerRunId, task)!.State,
                originalWriteConfirmed = false, dispatchReplayed = false, runtimeRunExists = run is not null };
        }
        finally { gate.Release(); }
    }
}
