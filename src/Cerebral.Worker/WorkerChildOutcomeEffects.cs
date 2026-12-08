using System.Text.Json;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Persistence;

namespace Cerebral.Worker;

public sealed partial class WorkerWorkflowEffects
{
    // Transport projection only; never the legacy hash writer or global converters.
    private static readonly JsonSerializerOptions ChildOutcomeJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    private sealed class ChildOutcomeHandler(WorkerWorkflowEffects owner) : IWorkflowCommandHandler
    {
        public WorkflowCommandDescriptor Descriptor { get; } = new(ChildOutcomeContract.CommandId, ChildOutcomeContract.Version,
            "Read only an exact admitted terminal child fragment. Stale is metadata only; explicitly restart offset zero. Never replays or proves execution success.",
            Schema("""{"type":"object","properties":{"runId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","minimum":1},"outcomeSha256":{"type":"string","minLength":64,"maxLength":64},"offset":{"type":"integer","minimum":0,"maximum":182272},"limit":{"type":"integer","minimum":4,"maximum":16384}},"required":["runId","revision","outcomeSha256","offset","limit"],"additionalProperties":false}"""),
            Schema("""{"type":"object","properties":{"schemaVersion":{"type":"integer","enum":[1]},"disposition":{"enum":["page","stale"]},"parentRunId":{"type":"string"},"requested":{"type":"object"},"current":{"type":"object"},"status":{"enum":["Completed","Failed","Cancelled"]},"page":{"oneOf":[{"type":"object"},{"type":"null"}]}},"required":["schemaVersion","disposition","parentRunId","requested","current","status","page"],"additionalProperties":false}"""),
            [], WorkflowReplayPolicy.Idempotent, TimeoutSeconds: 15);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token) =>
            Task.FromResult(owner.ReadChildOutcome(context, token));
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token) =>
            Task.FromResult(owner.ReadChildOutcome(context, token));
    }

    private WorkflowCommandResult ReadChildOutcome(WorkflowCommandContext context, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(context.RunId)) throw new UnauthorizedAccessException("No owner.");
            var request = ChildOutcomeContract.ParseRequest(context.Arguments);
            var journal = new EventJournal(store.EngineDatabasePath);
            var runs = new WorkflowStore(journal);
            var result = runs.ReadChildOutcome(context, request);
            // Availability and observation are never execution/review credit.
            var projection = JsonSerializer.SerializeToElement(result, ChildOutcomeJson);
            _ = ChildOutcomeContract.ParseRead(projection);
            token.ThrowIfCancellationRequested();
            return new(WorkflowEffectState.Succeeded, projection);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return new(WorkflowEffectState.Cancelled, Error: "Child outcome read cancelled; no work replayed."); }
        catch (Exception error) when (IsOrdinary(error))
        {
            var reason = error switch
            {
                UnauthorizedAccessException => "Child outcome owner/grant unavailable.",
                KeyNotFoundException => "Child outcome absent.",
                _ => "Child outcome invalid, incomplete or unavailable; no substitution or replay."
            };
            return new(WorkflowEffectState.Failed, Error: reason);
        }
    }
}
