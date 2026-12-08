using System.Text;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    // This receipt describes only the direct return from this fresh, single-flight claim.
    // It is not a rejected-key tombstone or an acknowledgment for any earlier unknown call.
    internal bool IsFreshClaimRejection(JsonElement request, ToolExecutionContext context,
        ToolResult result, bool newAdmission)
    {
        try
        {
            if (!newAdmission || result.Truncated || request.GetProperty("action").GetString() != "claim" ||
                !request.TryGetProperty("maxUtf8Bytes", out var limit) || !limit.TryGetInt32(out var maximum) ||
                maximum is < 1 or > 160 * 1024 || Encoding.UTF8.GetByteCount(result.Content) > maximum)
                return false;
            var attempt = request.GetProperty("attemptId").GetString();
            if (attempt is null || state.Get<Assignment>(Bindings, attempt) is not { State: "claiming", Aggregate: false } assignment ||
                host.Store.TryGet(attempt) is not null ||
                state.Get<NextSelection>("owned-task-selection", attempt) is not null)
                return false;
            var binding = assignment.Binding;
            var member = host.OwnedContexts.Owner(binding.WorkerConversationId);
            if (binding.WorkerRunId != attempt || binding.AttemptId != attempt ||
                binding.CoordinatorRunId != context.JobId || binding.ProviderFingerprint != context.Cortex?.ProviderFingerprint ||
                binding.FullTask.Namespace != context.Cortex?.WriteNamespace ||
                request.GetProperty("namespace").GetString() != binding.FullTask.Namespace ||
                request.GetProperty("taskId").GetString() != binding.FullTask.RecordId ||
                request.GetProperty("expectedRevision").GetInt64() != binding.FullTask.Revision ||
                binding.FullTask.Revision < 1 ||
                request.GetProperty("idempotencyKey").GetString() != "cerebral-claim-" + attempt ||
                request.GetProperty("participantTaskId").GetString() != binding.WorkerConversationId ||
                request.GetProperty("claimedBy").GetString() != binding.WorkerConversationId ||
                member is null || member.Retired || member.Role != "worker" ||
                member.ContextId != binding.WorkerContextId || member.MainConversationId != binding.MainConversationId ||
                member.PendingAdmissionRunId != attempt)
                return false;

            // ConfirmMutation can prefix its diagnostic to the complete retained MCP envelope.
            var offset = result.Content.IndexOf('{');
            if (offset < 0) return false;
            using var document = JsonDocument.Parse(result.Content[offset..]);
            var envelope = document.RootElement;
            if (!ClosedObject(envelope, ["content", "structuredContent", "isError"]) ||
                envelope.GetProperty("isError").ValueKind != JsonValueKind.False ||
                envelope.GetProperty("content").ValueKind != JsonValueKind.Array)
                return false;
            var body = envelope.GetProperty("structuredContent");
            if (!ClosedObject(body, ["effectiveNamespaces", "disposition", "task", "items", "history",
                    "nextCursor", "progressBaseline", "progress", "rejection"]) ||
                body.GetProperty("disposition").GetString() != "rejected" ||
                body.GetProperty("items") is not { ValueKind: JsonValueKind.Array } items || items.GetArrayLength() != 0 ||
                new[] { "task", "history", "nextCursor", "progressBaseline", "progress" }
                    .Any(name => body.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null))
                return false;
            var namespaces = body.GetProperty("effectiveNamespaces");
            if (namespaces.ValueKind != JsonValueKind.Array || namespaces.GetArrayLength() != 1 ||
                namespaces[0].GetString() != binding.FullTask.Namespace)
                return false;
            var marker = body.GetProperty("rejection");
            if (!ClosedObject(marker, ["schema", "code", "outcome", "phase", "keyReservedByThisCall", "request"]) ||
                marker.GetProperty("schema").GetString() != "cortex.task-not-applied/1" ||
                marker.GetProperty("outcome").GetString() != "notAppliedByThisCall" ||
                marker.GetProperty("phase").GetString() != "managedClaimEligibility" ||
                marker.GetProperty("keyReservedByThisCall").ValueKind != JsonValueKind.False ||
                marker.GetProperty("code").GetString() is not ("workflow_dependency_unaccepted" or "workflow_participant_unsettled"))
                return false;
            var echoed = marker.GetProperty("request");
            if (!JsonElement.DeepEquals(request, echoed)) return false;
            // Reuse the actual opaque admission: exact original canonical bytes, recursive
            // duplicate/depth/node/size checks, and current owner/scope/grant revalidation.
            (context.TaskWorkflowAuthority ?? throw new UnauthorizedAccessException("Host scope required."))
                .Require("cortex_task", echoed, context);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            UnauthorizedAccessException or JsonException or KeyNotFoundException or IOException)
        {
            return false;
        }
    }

    private static bool ClosedObject(JsonElement value, IReadOnlyList<string> allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !names.Add(property.Name)) return false;
        return true;
    }
}
