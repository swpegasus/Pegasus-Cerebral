using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cerebral.Contracts.Collaboration;

public static class CerebralTaskWorkflowSchema
{
    public const string CommandId = "cerebral.host:task-workflow";
    public const int Version = 1;
    public static bool IsProgressAction(string? action) =>
        action is "captureCheckpoint" or "progressSince" or "checkpointReceipts" or "reconcileCheckpoint";
    public static bool IsRetainedEvidenceAction(string? action) =>
        action is "retainJobEvidence" or "reconcileRetainedEvidence" or "releaseJobEvidence";
    public static JsonElement ForProgress(bool supported) => ForCapabilities(supported, false);
    public static JsonElement ForCapabilities(bool progress, bool retainedEvidence)
    {
        var root = JsonNode.Parse(Request.GetRawText())!.AsObject();
        if (!progress) root["properties"]!.AsObject().Remove("progress");
        if (!retainedEvidence) root["properties"]!.AsObject().Remove("retainedEvidence");
        var actions = root["properties"]!["action"]!["enum"]!.AsArray();
        for (var index = actions.Count - 1; index >= 0; index--)
        {
            var action = actions[index]!.GetValue<string>();
            if (!progress && IsProgressAction(action) || !retainedEvidence && IsRetainedEvidenceAction(action))
                actions.RemoveAt(index);
        }
        return JsonSerializer.SerializeToElement(root);
    }
    private static JsonElement WithRetainedEvidence(JsonElement schema)
    {
        var root = JsonNode.Parse(schema.GetRawText())!.AsObject();
        var actions = root["properties"]!["action"]!["enum"]!.AsArray();
        foreach (var action in new[] { "retainJobEvidence", "reconcileRetainedEvidence", "releaseJobEvidence" }) actions.Add(action);
        root["properties"]!["retainedEvidence"] = JsonNode.Parse("""
            {"type":"object","properties":{"effectId":{"type":"string","minLength":1,"maxLength":128},"operationRequestId":{"type":"string","minLength":1,"maxLength":128},"copyRequestIds":{"type":"array","minItems":0,"maxItems":15,"items":{"type":"string","minLength":1,"maxLength":128}}},"additionalProperties":false}
            """);
        return JsonSerializer.SerializeToElement(root);
    }
    public static JsonElement Coordinate { get; } = JsonDocument.Parse("""
        {"type":"object","properties":{"namespace":{"type":"string","minLength":1,"maxLength":256},"recordType":{"enum":["task"]},"recordId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","minimum":0}},"required":["namespace","recordType","recordId","revision"],"additionalProperties":false}
        """).RootElement.Clone();
    public static JsonElement Request { get; } = WithRetainedEvidence(JsonDocument.Parse("""
        {"type":"object","properties":{"requestId":{"type":"string","minLength":1,"maxLength":128},"action":{"enum":["list","read","create","configureWorkflow","claim","submit","submitChildren","reviewAccept","reviewChanges","recover","reconcile","reopen","authorizeIndependent","move","dependencyAdd","dependencyRemove","captureCheckpoint","progressSince","checkpointReceipts","reconcileCheckpoint"]},"task":{"type":"object","properties":{"namespace":{"type":"string","minLength":1,"maxLength":256},"recordType":{"enum":["task"]},"recordId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","minimum":0}},"required":["namespace","recordType","recordId","revision"],"additionalProperties":false},"definition":{"type":"object","properties":{"projectId":{"type":"string"},"planTaskId":{"type":"string"},"coordinatorTaskId":{"type":"string"},"kind":{"enum":["plan","section","task"]},"acceptanceCriteria":{"type":"string","minLength":1,"maxLength":4096},"parentTaskId":{"oneOf":[{"type":"string"},{"type":"null"}]},"order":{"type":"integer"},"required":{"type":"boolean"}},"required":["projectId","planTaskId","coordinatorTaskId","kind","acceptanceCriteria"],"additionalProperties":false},"title":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":256},"content":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":24576},"targetRunId":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":128},"expectedTargetRunRevision":{"oneOf":[{"type":"integer"},{"type":"null"}],"minimum":1},"workerContextId":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":128},"note":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":4096},"verifiedEvidenceIds":{"oneOf":[{"type":"array"},{"type":"null"}],"maxItems":16,"items":{"type":"string"}},"beforeTaskId":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":128},"afterSiblingTaskId":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":128},"dependencyId":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":128},"limit":{"type":"integer","minimum":1,"maximum":32},"afterTaskId":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":128},"targetRunIds":{"oneOf":[{"type":"array"},{"type":"null"}],"maxItems":8,"items":{"type":"string","minLength":1,"maxLength":128}},"progress":{"type":"object","properties":{"checkpoint":{"type":"object","properties":{"kind":{"enum":["checkpoint","publication"]},"label":{"type":"string","minLength":1,"maxLength":256},"note":{"oneOf":[{"type":"string"},{"type":"null"}],"maxLength":2048}},"required":["kind","label"],"additionalProperties":false},"baseline":{"type":"object","properties":{"namespace":{"type":"string","minLength":1,"maxLength":256},"recordType":{"enum":["knowledge"]},"recordId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","enum":[1]}},"required":["namespace","recordType","recordId","revision"],"additionalProperties":false},"snapshotCursor":{"type":"string","minLength":1,"maxLength":256},"beforeRowId":{"type":"integer","minimum":1},"throughRowId":{"type":"integer","minimum":0},"originalCaptureRequestId":{"type":"string","minLength":1,"maxLength":128},"checkpointRequestId":{"type":"string","minLength":1,"maxLength":128}},"additionalProperties":false}},"required":["requestId","action"],"additionalProperties":false}
        """).RootElement.Clone());
}
