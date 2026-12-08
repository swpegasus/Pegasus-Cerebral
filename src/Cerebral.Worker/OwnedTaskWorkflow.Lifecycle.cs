using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    internal object Lifecycle(CerebralAgentLifecycleRequest request, JobScheduler scheduler)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 4096)
            throw new ArgumentException("An explicit bounded stop/leave reason is required.");
        // Owner state is serialized with pending-intent admission and retirement. Engine reads
        // retain the existing StateStore -> engine lock order; there is no cross-store transaction.
        return state.Locked<object>(() =>
        {
            var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, request.MainConversationId)
                ?? throw new UnauthorizedAccessException("The owning Main is unavailable.");
            var member = host.OwnedContexts.Require(main.Id, main.ProfileId, main.ProjectId, request.ContextId);
            var nativeLatest = host.Store.GetConversation(member.DefinitionId, member.ConversationId)?.LatestRunId;
            if (member.PendingAdmissionRunId is { } pendingId && host.Store.TryGet(pendingId) is not null &&
                nativeLatest is not null && nativeLatest != pendingId)
                throw new TaskWorkflowRecoveryException("The saved instance marker and latest native run diverged; reconcile ownership before lifecycle changes.");
            var latest = member.PendingAdmissionRunId is { } pending &&
                host.Store.TryGet(pending) is null && ResolvedNoDispatch(pending)
                    ? nativeLatest : member.PendingAdmissionRunId ?? nativeLatest;
            if (member.Role != "worker" || latest != request.RunId)
                throw new UnauthorizedAccessException("Lifecycle controls require the instance's current exact attempt, not an older run.");
            var run = host.Store.Get(request.RunId);
            if (run.Submission.ConversationId != member.ConversationId || run.Revision != request.ExpectedRunRevision)
                throw new UnauthorizedAccessException("The current owned instance revision changed before lifecycle commit.");
            var assignment = state.Get<Assignment>(Bindings, run.Id);
            if (request.Action == "stop")
            {
                var stopped = scheduler.CancelWorkflow(run.Id);
                Publish(run.Id);
                return new { member.ContextId, runId = stopped.Id, runRevision = stopped.Revision,
                    state = "stopRequested", task = assignment?.Binding.FullTask, recoveryRequired = true,
                    nativeExitAttempted = false };
            }
            if (request.Action != "leave") throw new ArgumentException("The lifecycle action is unsupported.");
            if (!run.IsTerminal || run.Effect?.State == WorkflowEffectState.Unknown ||
                assignment?.State is "claiming" or "claimed" or "pendingReview" or "recovery")
                throw new TaskWorkflowRecoveryException("The current instance retains running, pending-review or uncertain work. Inspect and reconcile it before retirement.");
            RequireReusableInstance(member);
            host.OwnedContexts.Retire(main.Id, main.ProfileId, main.ProjectId, member.ContextId);
            Publish(run.Id);
            return new { member.ContextId, runId = run.Id, runRevision = run.Revision, state = "retired",
                task = assignment?.Binding.FullTask, recoveryRequired = false, nativeExitAttempted = false };
        });
    }
}
