using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Core;

namespace Cerebral.Worker;

public sealed partial class CommandDispatcher
{
    private static readonly IReadOnlyList<WorkerWorkflows.OperationDescriptor> TaskWorkflowOperations =
    [
        TaskOperation("collaboration.workflow.directory", AgentDirectoryContract.Element(new { type = "object",
            properties = new { mainConversationId = new { type = "string", minLength = 1, maxLength = 128 }, request = AgentDirectoryContract.RequestSchema },
            required = new[] { "mainConversationId", "request" }, additionalProperties = false }).GetRawText(), true),
        TaskOperation("collaboration.workflow.directory.publish", AgentDirectoryContract.PublicationSchema.GetRawText(), false),
        TaskOperation("collaboration.workflow.instances", """{"type":"object","properties":{"mainConversationId":{"type":"string"}},"required":["mainConversationId"],"additionalProperties":false}""", true),
        TaskOperation("collaboration.workflow.history", """{"type":"object","properties":{"mainConversationId":{"type":"string"},"beforePage":{"oneOf":[{"type":"integer"},{"type":"null"}],"minimum":1}},"required":["mainConversationId"],"additionalProperties":false}""", true),
        TaskOperation("collaboration.workflow.tasks", """{"type":"object","properties":{"coordinatorRunId":{"type":"string"},"namespace":{"type":"string"},"limit":{"type":"integer","minimum":1,"maximum":32},"afterTaskId":{"oneOf":[{"type":"string"},{"type":"null"}]}},"required":["coordinatorRunId","namespace"],"additionalProperties":false}""", true),
        TaskOperation("collaboration.workflow.read", """{"type":"object","properties":{"coordinatorRunId":{"type":"string"},"task":{"type":"object"}},"required":["coordinatorRunId","task"],"additionalProperties":false}""", true),
        TaskOperation("collaboration.workflow.checkpoints", """{"type":"object","properties":{"coordinatorRunId":{"type":"string","minLength":1,"maxLength":128},"plan":{"type":"object","properties":{"namespace":{"type":"string","minLength":1,"maxLength":256},"recordType":{"enum":["task"]},"recordId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","minimum":1}},"required":["namespace","recordType","recordId","revision"],"additionalProperties":false},"limit":{"type":"integer","minimum":1,"maximum":32},"beforeRowId":{"oneOf":[{"type":"integer","minimum":1},{"type":"null"}]},"throughRowId":{"oneOf":[{"type":"integer","minimum":0},{"type":"null"}]}},"required":["coordinatorRunId","plan"],"additionalProperties":false}""", true),
        TaskOperation("collaboration.workflow.progress", """{"type":"object","properties":{"coordinatorRunId":{"type":"string","minLength":1,"maxLength":128},"plan":{"type":"object","properties":{"namespace":{"type":"string","minLength":1,"maxLength":256},"recordType":{"enum":["task"]},"recordId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","minimum":1}},"required":["namespace","recordType","recordId","revision"],"additionalProperties":false},"baseline":{"type":"object","properties":{"namespace":{"type":"string","minLength":1,"maxLength":256},"recordType":{"enum":["knowledge"]},"recordId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","enum":[1]}},"required":["namespace","recordType","recordId","revision"],"additionalProperties":false},"limit":{"type":"integer","minimum":1,"maximum":32},"afterTaskId":{"oneOf":[{"type":"string","minLength":1,"maxLength":128},{"type":"null"}]},"snapshotCursor":{"oneOf":[{"type":"string","minLength":1,"maxLength":256},{"type":"null"}]},"checkpointRequestId":{"oneOf":[{"type":"string","minLength":1,"maxLength":128},{"type":"null"}]}},"required":["coordinatorRunId","plan","baseline"],"additionalProperties":false}""", true),
        TaskOperation("collaboration.workflow.retainedEvidence", """{"type":"object","properties":{"coordinatorRunId":{"type":"string","minLength":1,"maxLength":128},"operationRequestId":{"type":"string","minLength":1,"maxLength":128}},"required":["coordinatorRunId","operationRequestId"],"additionalProperties":false}""", true),
        TaskOperation("collaboration.workflow.execute", """{"type":"object","properties":{"sourceRunId":{"type":"string"},"request":{"type":"object"}},"required":["sourceRunId","request"],"additionalProperties":false}""", false),
        TaskOperation("collaboration.workflow.selection", """{"type":"object","properties":{"sourceRunId":{"type":"string"},"workerAttemptId":{"type":"string"},"action":{"enum":["inspect","reconcile"]},"reason":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":4096}},"required":["sourceRunId","workerAttemptId","action"],"additionalProperties":false}""", false),
        TaskOperation("collaboration.workflow.capacity", """{"type":"object","properties":{"mainConversationId":{"type":"string"},"readyWorkerIterations":{"type":"integer","minimum":0,"maximum":512},"requestedAdditionalWorkers":{"type":"integer","minimum":0,"maximum":512}},"required":["mainConversationId","readyWorkerIterations","requestedAdditionalWorkers"],"additionalProperties":false}""", true),
        TaskOperation("collaboration.workflow.lifecycle", """{"type":"object","properties":{"mainConversationId":{"type":"string"},"contextId":{"type":"string"},"runId":{"type":"string"},"expectedRunRevision":{"type":"integer","minimum":1},"action":{"enum":["stop","leave"]},"reason":{"type":"string","minLength":1,"maxLength":4096}},"required":["mainConversationId","contextId","runId","expectedRunRevision","action","reason"],"additionalProperties":false}""", false)
    ];

    // Trusted local presentation reuses these exact owning schemas; no host/store is composed.
    internal static IReadOnlyList<WorkerWorkflows.OperationDescriptor> OwnerTaskDescriptors =>
        Array.AsReadOnly(TaskWorkflowOperations.Select(item => item with
            { InputSchema = item.InputSchema.Clone() }).ToArray());

    private static WorkerWorkflows.OperationDescriptor TaskOperation(string id, string schema, bool readOnly) =>
        new(id, 1, "Owner-bound actual agent instances and exact Cortex task workflow; labels grant no authority.",
            JsonDocument.Parse(schema).RootElement.Clone(), OwnerOnly: true);

    private async Task<object> TaskWorkflowCommandAsync(string operation, JsonElement args,
        AgentProfile? actor, CancellationToken token)
    {
        if (actor is not null) throw new UnauthorizedAccessException("Use the exact native workflow command; owner request JSON cannot authenticate an agent.");
        var descriptor = TaskWorkflowOperations.Single(item => item.Id == operation);
        Cerebral.Engine.Workflows.WorkflowSchema.Validate(args, descriptor.InputSchema);
        var service = workflows?.TaskWorkflow ?? throw new InvalidOperationException("The task workflow bridge is unavailable.");
        switch (operation)
        {
            case "collaboration.workflow.directory":
                token.ThrowIfCancellationRequested();
                AgentDirectoryContract.Fields(args, ["mainConversationId", "request"], []);
                return service.ReadDirectory(Text(args, "mainConversationId"), AgentDirectoryContract.ParseRequest(args.GetProperty("request")));
            case "collaboration.workflow.directory.publish":
                token.ThrowIfCancellationRequested();
                return service.PublishDirectory(AgentDirectoryContract.ParsePublication(args));
            case "collaboration.workflow.instances": return service.Instances(Text(args, "mainConversationId"));
            case "collaboration.workflow.history": return service.InstanceHistory(Text(args, "mainConversationId"),
                args.TryGetProperty("beforePage", out var before) && before.ValueKind == JsonValueKind.Number ? before.GetInt64() : null);
            case "collaboration.workflow.tasks": return await service.ListAsync(Text(args, "coordinatorRunId"),
                Text(args, "namespace"), Number(args, "limit", 32, 1, 32), Optional(args, "afterTaskId"), token).ConfigureAwait(false);
            case "collaboration.workflow.read": return await service.ReadAsync(Text(args, "coordinatorRunId"),
                CerebralJson.Read<CerebralTaskCoordinate>(args.GetProperty("task")), token).ConfigureAwait(false);
            case "collaboration.workflow.checkpoints":
                return await service.CheckpointReceiptsAsync(CerebralJson.Read<CerebralTaskCheckpointListRequest>(args), token).ConfigureAwait(false);
            case "collaboration.workflow.progress":
                return await service.ReadProgressAsync(CerebralJson.Read<CerebralTaskProgressReadRequest>(args), token).ConfigureAwait(false);
            case "collaboration.workflow.retainedEvidence":
                return service.InspectRetained(CerebralJson.Read<CerebralRetainedEvidenceReadRequest>(args));
            case "collaboration.workflow.execute":
                var request = CerebralJson.Read<CerebralTaskWorkflowRequest>(args.GetProperty("request"));
                Cerebral.Engine.Workflows.WorkflowSchema.Validate(args.GetProperty("request"), CerebralTaskWorkflowSchema.Request);
                return await service.InvokeAsync(Text(args, "sourceRunId"), request, token).ConfigureAwait(false);
            case "collaboration.workflow.selection": return await service.SelectionRecoveryAsync(Text(args, "sourceRunId"),
                Text(args, "workerAttemptId"), Text(args, "action"), Optional(args, "reason"), token).ConfigureAwait(false);
            case "collaboration.workflow.capacity":
                var instances = service.Instances(Text(args, "mainConversationId"));
                var snapshot = scheduler.ObserveLogicalWorkerCapacity();
                var advisory = WorkerLogicalCapacity.Plan(snapshot,
                    Number(args, "readyWorkerIterations", 0, 0, 512),
                    Number(args, "requestedAdditionalWorkers", 0, 0, 512));
                return new { instances.MainConversationId, snapshot, advisory,
                    semantics = "Requested counts are planning input, not established task eligibility, a reservation, inference fit or permission. Saved contexts are not model slots." };
            case "collaboration.workflow.lifecycle":
                return service.Lifecycle(CerebralJson.Read<CerebralAgentLifecycleRequest>(args), scheduler);
            default: throw new ArgumentException("Unknown task workflow operation.");
        }
    }
}
