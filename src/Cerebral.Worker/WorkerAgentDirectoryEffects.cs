using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Worker;

public sealed partial class WorkerWorkflowEffects
{
    private sealed class AgentDirectoryHandler(WorkerWorkflowEffects owner) : IWorkflowCommandHandler
    {
        public WorkflowCommandDescriptor Descriptor { get; } = new(AgentDirectoryContract.CommandId, 1,
            "Passive bounded current owned-context directory in the same Main/project; no delegation or filesystem authority.",
            AgentDirectoryContract.RequestSchema, AgentDirectoryContract.ResponseSchema, [],
            WorkflowReplayPolicy.Idempotent, TimeoutSeconds: 15);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token) =>
            Task.FromResult(owner.ReadAgentDirectory(context, token));
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token) =>
            Task.FromResult(owner.ReadAgentDirectory(context, token));
    }

    private bool SupportsAgentDirectory(WorkflowSubmission submission)
    {
        try
        {
            _ = Resolve(submission);
            _ = workflowHost?.Invoke().TaskWorkflow?.DirectorySourceMain(submission) ??
                throw new UnauthorizedAccessException("Directory scope unavailable.");
            return Commands.Any(x => x.Descriptor.Id == AgentDirectoryContract.CommandId && x.Descriptor.Version == 1);
        }
        catch (Exception error) when (IsOrdinary(error)) { return false; }
    }

    private WorkflowCommandResult ReadAgentDirectory(WorkflowCommandContext context, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var runId = context.RunId;
            if (string.IsNullOrWhiteSpace(runId))
                throw new UnauthorizedAccessException("The exact directory source run is required.");
            var service = workflowHost?.Invoke().TaskWorkflow ?? throw new UnauthorizedAccessException("No owned host.");
            var source = workflowHost!.Invoke().Store.Get(runId);
            if (source.IsTerminal || source.CancelRequested ||
                source.Effect is not { CommandId: AgentDirectoryContract.CommandId, CommandVersion: 1,
                    State: WorkflowEffectState.Dispatched } effect ||
                effect.Id != context.EffectId || effect.Arguments.GetRawText() != context.Arguments.GetRawText() ||
                context.Submission.RequestId != source.Id ||
                context.Submission.ConversationId != source.Submission.ConversationId ||
                context.Submission.ProfileId != source.Submission.ProfileId ||
                context.Submission.ProjectId != source.Submission.ProjectId)
                throw new UnauthorizedAccessException("The exact saved directory command is required.");
            _ = Resolve(source.Submission);
            var main = service.DirectorySourceMain(source.Submission);
            var result = service.ReadDirectory(main, AgentDirectoryContract.ParseRequest(context.Arguments));
            token.ThrowIfCancellationRequested();
            return new(WorkflowEffectState.Succeeded, AgentDirectoryContract.Element(result));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return new(WorkflowEffectState.Cancelled, Error: "Directory read cancelled; no work dispatched."); }
        catch (Exception error) when (IsOrdinary(error))
        { return new(WorkflowEffectState.Failed, Error: "Current owned directory unavailable or stale in this Main/project; no global fallback or delegation was attempted."); }
    }
}
