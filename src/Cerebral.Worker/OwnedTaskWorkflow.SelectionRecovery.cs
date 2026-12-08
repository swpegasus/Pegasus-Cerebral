using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    internal async Task<object> SelectionRecoveryAsync(string sourceRunId, string workerAttemptId,
        string action, string? reason, CancellationToken token)
    {
        var coordinator = Coordinator(sourceRunId);
        if (coordinator.Id != sourceRunId || action is not ("inspect" or "reconcile"))
            throw new UnauthorizedAccessException("An actual owner Coordinator and exact recovery action are required.");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var retained = state.Get<NextSelection>("owned-task-selection", workerAttemptId) ??
                throw new ArgumentException("The exact retained atomic selection is unavailable.");
            var original = Coordinator(retained.CoordinatorRunId);
            if (original.Submission.ConversationId != coordinator.Submission.ConversationId ||
                original.Submission.ProjectId != coordinator.Submission.ProjectId)
                throw new UnauthorizedAccessException("The atomic selection belongs to another actual owner.");
            var owner = host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!;
            var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, owner.MainConversationId)!;
            var member = host.OwnedContexts.Require(main.Id, main.ProfileId, main.ProjectId, retained.WorkerContextId);
            if (member.PendingAdmissionRunId != workerAttemptId)
                throw new UnauthorizedAccessException("The actual instance no longer matches this pending admission.");
            var runtime = host.Store.TryGet(workerAttemptId);
            if (action == "reconcile" && runtime is null && retained.State != "rejected")
            {
                // This is an explicit owner decision, not a read-only outcome lookup. If the
                // original key never arrived, identical-key claimNext may commit its original
                // selection now. Missing native work is still never admitted or replayed.
                RequiredNote(reason);
                var result = await CallAsync(coordinator, "cortex_task", new
                {
                    action = "claimNext", @namespace = retained.Plan.Namespace,
                    selection = new { projectId = original.Submission.ProjectId, plan = retained.Plan },
                    participantTaskId = member.ConversationId, claimedBy = member.ConversationId,
                    attemptId = workerAttemptId, idempotencyKey = "cerebral-next-" + workerAttemptId,
                    maxUtf8Bytes = 8192
                }, token, newAdmission: true).ConfigureAwait(false);
                var selected = View(result.GetProperty("task"), full: false);
                var full = await FullAsync(coordinator, selected.Task, token).ConfigureAwait(false);
                RequireProject(coordinator, full);
                if (full.Kind != "task" || full.PlanTaskId != retained.Plan.RecordId ||
                    full.AttemptId != workerAttemptId || full.ParticipantTaskId != member.ConversationId)
                    throw new UnauthorizedAccessException("The observed atomic selection differs from its retained attempt.");
                var provider = WorkerExecutionSnapshot.Read(original.Submission.SettingsSnapshot)
                    .CortexScope?.ProviderFingerprint ??
                    throw new UnauthorizedAccessException("The original task provider is unavailable.");
                var binding = new CerebralAgentTaskBinding(1, member.MainConversationId, original.Id,
                    member.ContextId, member.ConversationId, workerAttemptId, full.Task, workerAttemptId, provider);
                state.Put(Bindings, workerAttemptId, new Assignment(binding, "recovery", ClaimedTask: full.Task,
                    RecoveryReason: "Explicit identical-key metadata reconciliation observed the selection. No native worker was admitted; inspect/recover/reopen before a fresh attempt."));
                retained = retained with { State = "recovery", SelectedTask = full.Task };
                state.Put("owned-task-selection", workerAttemptId, retained);
                Publish(coordinator.Id);
            }
            return new { workerAttemptId, retained.Plan, retained.SelectedTask, retained.State,
                nativeRunExists = runtime is not null, dispatchReplayed = false,
                originalAcknowledgmentEstablished = false,
                semantics = "Inspect is passive. Explicit reconcile may resolve or commit the original metadata selection with its identical key; it never dispatches missing native work." };
        }
        finally { gate.Release(); }
    }
}
