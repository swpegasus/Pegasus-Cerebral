using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

public sealed partial class WorkerWorkflowEffects
{
    public const string TaskWorkflowCommand = CerebralTaskWorkflowSchema.CommandId;
    // One dependency-free descriptor factory serves pre-code compatibility and the real handler.
    // It establishes implemented shape only; caller role, transport and grants are checked at execution.
    internal static WorkflowCommandDescriptor CreateTaskWorkflowDescriptor() => new(TaskWorkflowCommand, 1,
        "Use the exact owned task workflow bridge; unknown writes require owner recovery and are never replayed.",
        CerebralTaskWorkflowSchema.Request.Clone(), Schema("""{"type":"object"}"""),
        [], WorkflowReplayPolicy.Never, TimeoutSeconds: 120);

    internal bool HasImplementedTaskWorkflowCommand => Commands.Count(handler => handler is TaskWorkflowHandler) == 1;

    private sealed class TaskWorkflowHandler(WorkerWorkflowEffects owner) : IWorkflowCommandHandler
    {
        public WorkflowCommandDescriptor Descriptor { get; } = CreateTaskWorkflowDescriptor();

        public async Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token)
        {
            try
            {
                WorkflowSchema.Validate(context.Arguments, Descriptor.InputSchema);
                var host = owner.workflowHost?.Invoke() ?? throw new AdmissionException("The owned workflow host is unavailable.");
                var service = host.TaskWorkflow ?? throw new AdmissionException("The task workflow bridge is unavailable.");
                var runId = context.RunId ?? throw new UnauthorizedAccessException("The actual native run identity is required.");
                var saved = host.Store.Get(runId);
                if (saved.Effect is not { CommandId: TaskWorkflowCommand, State: WorkflowEffectState.Dispatched } effect ||
                    effect.Id != context.EffectId || !JsonElement.DeepEquals(effect.Arguments, context.Arguments) ||
                    runId != context.Submission.RequestId ||
                    !JsonElement.DeepEquals(Element(saved.Submission), Element(context.Submission)))
                    throw new UnauthorizedAccessException("The exact saved owned task command is required.");
                var request = Read<CerebralTaskWorkflowRequest>(context.Arguments);
                var result = await service.InvokeAsync(runId, request, token, context).ConfigureAwait(false);
                return new(WorkflowEffectState.Succeeded, Element(result), ProviderReceiptId: context.EffectId);
            }
            catch (TaskWorkflowRecoveryException error)
            { return new(WorkflowEffectState.Unknown, Error: error.Message, ProviderReceiptId: context.EffectId); }
            catch (Exception error) when (IsOrdinary(error))
            { return new(token.IsCancellationRequested ? WorkflowEffectState.Cancelled : WorkflowEffectState.Failed, Error: error.Message); }
        }
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token) =>
            Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Unknown,
                Error: "Inspect the exact retained task operation through its owner. No task mutation was replayed."));
    }
}
