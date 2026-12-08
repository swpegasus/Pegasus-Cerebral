using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    // Selection is an owned dispatch/recovery intent, never an authoritative task ledger.
    private sealed record NextSelection(string CoordinatorRunId, string WorkerContextId,
        CerebralTaskCoordinate Plan, string State, CerebralTaskCoordinate? SelectedTask = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool SelectJobEvidenceBeforeSubmit = false);

    internal async Task<string> PrepareNextAssignmentAsync(WorkflowSubmission parent, string childRunId,
        OwnedConversationContext member, CerebralTaskCoordinate plan, CancellationToken token, bool selectJobEvidenceBeforeSubmit = false)
    {
        ValidateCoordinate(plan);
        var coordinator = Coordinator(parent.RequestId);
        if (coordinator.Id != parent.RequestId || member.MainConversationId !=
            host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!.MainConversationId)
            throw new UnauthorizedAccessException("Atomic selection belongs to another actual Coordinator.");
        if (selectJobEvidenceBeforeSubmit) await RequireRetainedProviderAsync(coordinator, "cortex_task", token).ConfigureAwait(false);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (state.Get<NextSelection>("owned-task-selection", childRunId) is { } retained)
                throw new TaskWorkflowRecoveryException("The retained atomic selection must be reconciled; selection and missing work were not replayed.");
            var fullPlan = await FullAsync(coordinator, plan, token).ConfigureAwait(false);
            RequireProject(coordinator, fullPlan);
            if (fullPlan.Kind != "plan" || fullPlan.PlanTaskId != plan.RecordId)
                throw new ArgumentException("An exact full plan coordinate is required for next-task selection.");
            var intent = new NextSelection(coordinator.Id, member.ContextId, plan, "selecting",
                SelectJobEvidenceBeforeSubmit: selectJobEvidenceBeforeSubmit);
            var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, member.MainConversationId)!;
            host.OwnedContexts.BindPendingAdmission(member, main.ProfileId, childRunId, current =>
            {
                RequireReusableInstance(current);
                if (state.Get<Assignment>(Bindings, childRunId) is not null ||
                    state.Get<NextSelection>("owned-task-selection", childRunId) is not null)
                    throw new UnauthorizedAccessException("An immutable pending intent already owns this attempt.");
                state.Put("owned-task-selection", childRunId, intent);
            });
            var claimCommitted = false;
            try
            {
                var body = await CallAsync(coordinator, "cortex_task", new
                {
                    action = "claimNext", @namespace = plan.Namespace,
                    selection = new { projectId = coordinator.Submission.ProjectId, plan },
                    participantTaskId = member.ConversationId, claimedBy = member.ConversationId,
                    attemptId = childRunId, idempotencyKey = "cerebral-next-" + childRunId,
                    maxUtf8Bytes = 8192
                }, token, newAdmission: true).ConfigureAwait(false);
                claimCommitted = true;
                // A historical idempotent reply alone cannot admit another native child.
                if (Optional(body, "disposition") != "appended")
                    throw new TaskWorkflowRecoveryException("The atomic claim receipt requires saved-owner reconciliation before dispatch.");
                var summary = View(body.GetProperty("task"), full: false);
                if (summary.State != "active" || summary.ProjectId != coordinator.Submission.ProjectId ||
                    summary.PlanTaskId != plan.RecordId || summary.AttemptId != childRunId ||
                    summary.ParticipantTaskId != member.ConversationId || summary.Kind != "task")
                    throw new InvalidDataException("The atomic claim did not match this actual worker attempt.");
                state.Put("owned-task-selection", childRunId, intent with
                    { State = "selected", SelectedTask = summary.Task });
                var claimed = await FullAsync(coordinator, summary.Task, token).ConfigureAwait(false);
                RequireProject(coordinator, claimed);
                if (claimed.State != "active" || claimed.AttemptId != childRunId ||
                    claimed.ParticipantTaskId != member.ConversationId || claimed.PlanTaskId != plan.RecordId)
                    throw new InvalidDataException("The exact selected full task no longer matches its claimed attempt.");
                var provider = WorkerExecutionSnapshot.Read(coordinator.Submission.SettingsSnapshot)
                    .CortexScope?.ProviderFingerprint ??
                    throw new UnauthorizedAccessException("An accepted task provider is required.");
                var binding = new CerebralAgentTaskBinding(1, member.MainConversationId, coordinator.Id,
                    member.ContextId, member.ConversationId, childRunId, claimed.Task, childRunId, provider,
                    SelectJobEvidenceBeforeSubmit: intent.SelectJobEvidenceBeforeSubmit);
                state.Put(Bindings, childRunId, new Assignment(binding, "claimed", ClaimedTask: claimed.Task));
                state.Put("owned-task-selection", childRunId, intent with
                    { State = "claimed", SelectedTask = claimed.Task });
                Publish(coordinator.Id);
                return WorkerInstructions(claimed);
            }
            catch (TaskWorkflowRejectedException) when (!claimCommitted)
            {
                state.Put("owned-task-selection", childRunId, intent with { State = "rejected" });
                throw;
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                var latest = state.Get<NextSelection>("owned-task-selection", childRunId) ?? intent;
                state.Put("owned-task-selection", childRunId, latest with { State = "recovery" });
                throw new TaskWorkflowRecoveryException("Atomic selection was not completely confirmed. Its exact intent is retained without reselection or native dispatch.");
            }
        }
        finally { gate.Release(); }
    }
}
