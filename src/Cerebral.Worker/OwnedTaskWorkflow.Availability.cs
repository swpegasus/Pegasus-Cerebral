using System.Text.Json;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    private static bool ProviderSchemaSupported(WorkerExecutionSnapshot.Snapshot snapshot)
    {
        if (snapshot.CortexScope is not { } scope) return false;
        var task = snapshot.Tools.SingleOrDefault(item => item.Name == "mcp." + scope.ServerId + ".cortex_task");
        var read = snapshot.Tools.SingleOrDefault(item => item.Name == "mcp." + scope.ServerId + ".cortex_read");
        if (task is null || read is null) return false;
        bool Fields(JsonElement schema, params string[] names) =>
            schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var fields) &&
            fields.ValueKind == JsonValueKind.Object && names.All(name => fields.TryGetProperty(name, out _));
        if (!Fields(task.InputSchema, "namespace", "action", "taskId", "expectedRevision", "idempotencyKey",
                "workflow", "participantTaskId", "attemptId", "submission", "review", "selection",
                "beforeTaskId", "afterSiblingTaskId", "dependencyId") ||
            !Fields(read.InputSchema, "namespace", "recordType", "recordId", "revision")) return false;
        var properties = task.InputSchema.GetProperty("properties");
        if (!properties.GetProperty("action").TryGetProperty("enum", out var actions) ||
            actions.ValueKind != JsonValueKind.Array) return false;
        var admitted = actions.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).ToHashSet(StringComparer.Ordinal);
        if (!new[] { "create", "configureWorkflow", "claim", "claimNext", "submit", "reviewAccept", "reviewChanges",
                "recover", "reopen", "authorizeIndependent", "move", "dependencyAdd", "dependencyRemove", "list" }
            .All(admitted.Contains)) return false;
        return Fields(properties.GetProperty("workflow"), "projectId", "planTaskId", "coordinatorTaskId",
                "kind", "acceptanceCriteria") &&
            Fields(properties.GetProperty("selection"), "projectId", "plan") &&
            Fields(properties.GetProperty("selection").GetProperty("properties").GetProperty("plan"),
                "namespace", "recordType", "recordId", "revision") &&
            Fields(properties.GetProperty("submission"), "fullTask", "attemptId", "evidence") &&
            Fields(properties.GetProperty("review"), "submission", "attemptId", "verifiedEvidenceIds");
    }

    internal async Task<bool> SupportsControlAsync(WorkflowSubmission submission, CancellationToken token)
    {
        if (!SupportsControl(submission)) return false;
        try
        {
            var snapshot = WorkerExecutionSnapshot.Read(submission.SettingsSnapshot);
            var profile = host.NarrowOwnedExecutionPolicy(submission,
                WorkerExecutionSnapshot.EffectiveProfile(state, snapshot, submission.ProfileId));
            var current = await tools.ListAsync(profile, token).ConfigureAwait(false);
            return new[] { "cortex_task", "cortex_read" }.All(name =>
            {
                var accepted = snapshot.Tools.Single(item => item.Name == "mcp." + snapshot.CortexScope!.ServerId + "." + name);
                return current.Any(item => item.Name == accepted.Name && WorkerExecutionSnapshot.SameTool(accepted, item));
            });
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or UnauthorizedAccessException or IOException)
        { return false; }
    }


    private static bool ProviderProgressSchemaSupported(WorkerExecutionSnapshot.Snapshot snapshot)
    {
        if (!ProviderSchemaSupported(snapshot) || snapshot.CortexScope is not { } scope) return false;
        var descriptor = snapshot.Tools.Single(item => item.Name == "mcp." + scope.ServerId + ".cortex_task");
        var properties = descriptor.InputSchema.GetProperty("properties");
        bool Fields(JsonElement schema, params string[] names) =>
            schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var fields) &&
            fields.ValueKind == JsonValueKind.Object && names.All(name => fields.TryGetProperty(name, out _));
        if (!new[] { "checkpoint", "baseline", "snapshotCursor", "afterTaskId", "limit" }.All(name => properties.TryGetProperty(name, out _)) ||
            !Fields(properties.GetProperty("checkpoint"), "kind", "label", "note") ||
            !Fields(properties.GetProperty("baseline"), "namespace", "recordType", "recordId", "revision"))
            return false;
        var actions = properties.GetProperty("action").GetProperty("enum").EnumerateArray()
            .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).ToHashSet(StringComparer.Ordinal);
        if (!actions.Contains("captureCheckpoint") || !actions.Contains("progressSince")) return false;
        try
        {
            // Reuse the same host/provider limit policy as real dispatch. A raw provider's
            // thirty-two row ceiling cannot expand the accepted host's eight-row ceiling.
            return Cerebral.Tools.ToolDispatcher.CortexPageLimit(descriptor.InputSchema, 32) is >= 1 and <= 8;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException)
        { return false; }
    }

    internal bool SupportsProgressSchema(WorkflowSubmission submission) =>
        ProviderProgressSchemaSupported(WorkerExecutionSnapshot.Read(submission.SettingsSnapshot));

    internal async Task<bool> SupportsProgressAsync(WorkflowSubmission submission, CancellationToken token)
    {
        try
        {
            var source = Coordinator(submission.RequestId);
            if (source.Id != submission.RequestId) return false;
            var snapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
            if (!ProviderProgressSchemaSupported(snapshot)) return false;
            var profile = host.NarrowOwnedExecutionPolicy(source.Submission,
                WorkerExecutionSnapshot.EffectiveProfile(state, snapshot, source.Submission.ProfileId));
            var scope = snapshot.CortexScope!;
            var name = "mcp." + scope.ServerId + ".cortex_task";
            if (!profile.Capabilities.Contains("mcp." + scope.ServerId, StringComparer.Ordinal) ||
                !WorkerExecutionSnapshot.AllowsTool(profile, name)) return false;
            var current = await tools.ListAsync(profile, token).ConfigureAwait(false);
            return snapshot.Tools.Where(item => item.Name == name || item.Name == "mcp." + scope.ServerId + ".cortex_read")
                .All(accepted => current.Any(item => item.Name == accepted.Name && WorkerExecutionSnapshot.SameTool(accepted, item)));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or UnauthorizedAccessException or IOException)
        { return false; }
    }

    private async Task RequireProgressProviderAsync(WorkflowRun source, CancellationToken token)
    {
        if (!await SupportsProgressAsync(source.Submission, token).ConfigureAwait(false))
            throw new NotSupportedException("task_progress_provider_unsupported: the accepted/current provider lacks the owned progress contract or read grant; admit a supported owner run.");
    }

    private static void RequireProviderSchema(WorkerExecutionSnapshot.Snapshot snapshot)
    {
        if (!ProviderSchemaSupported(snapshot))
            throw new NotSupportedException("task_workflow_provider_unsupported: the accepted Cortex task/read schema lacks the required workflow actions/fields, including atomic claimNext. Admit a fresh run against a supported provider.");
    }
    internal bool SupportsRetainedEvidenceSchema(WorkflowSubmission submission)
    {
        try { return RetainedEvidenceSchemaSupported(submission); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException)
        { return false; }
    }

    private static bool RetainedEvidenceSchemaSupported(WorkflowSubmission submission)
    {
        var snapshot = WorkerExecutionSnapshot.Read(submission.SettingsSnapshot);
        if (!ProviderSchemaSupported(snapshot) || snapshot.CortexScope is not { } scope) return false;
        var task = snapshot.Tools.Single(item => item.Name == "mcp." + scope.ServerId + ".cortex_task");
        var props = task.InputSchema.GetProperty("properties");
        return props.GetProperty("action").GetProperty("enum").EnumerateArray()
            .Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == "retainJobEvidence") &&
            new[] { "evidenceId", "jobEvidenceSelector" }.All(name => props.TryGetProperty(name, out _)) &&
            props.GetProperty("jobEvidenceSelector").TryGetProperty("properties", out var selector) &&
            new[] { "jid", "expectedRid", "expectedSequence", "expectedSourceIncarnation" }.All(name => selector.TryGetProperty(name, out _)) &&
            props.GetProperty("submission").GetProperty("properties").GetProperty("evidence").GetProperty("items")
                .GetProperty("properties").TryGetProperty("retainedCopy", out _);
    }

    internal async Task<bool> SupportsRetainedEvidenceAsync(WorkflowSubmission submission, CancellationToken token,
        bool release = false, bool readOnly = false)
    {
        try
        {
            var source = Coordinator(submission.RequestId);
            if (source.Id != submission.RequestId || !SupportsRetainedEvidenceSchema(source.Submission)) return false;
            var snapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
            var profile = host.NarrowOwnedExecutionPolicy(source.Submission,
                WorkerExecutionSnapshot.EffectiveProfile(state, snapshot, source.Submission.ProfileId));
            var scope = WorkflowReferenceRouting.EffectiveCortexScope(state, configuration, snapshot, source.Submission.ProjectId);
            if (scope?.WriteNamespace is null || !profile.Capabilities.Contains("mcp." + scope.ServerId, StringComparer.Ordinal) ||
                !readOnly && !profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal) ||
                release && scope.RequireKnowledgeApproval) return false;
            var required = release ? new[] { "cortex_task", "cortex_read", "cortex_knowledge" }
                : new[] { "cortex_task", "cortex_read" };
            var accepted = required.Select(name => snapshot.Tools.SingleOrDefault(item => item.Name == "mcp." + scope.ServerId + "." + name)).ToArray();
            if (accepted.Any(item => item is null || !WorkerExecutionSnapshot.AllowsTool(profile, item.Name))) return false;
            if (release)
            {
                var knowledge = accepted.Single(item => item!.Name.EndsWith(".cortex_knowledge", StringComparison.Ordinal))!;
                if (!knowledge.InputSchema.GetProperty("properties").GetProperty("action").GetProperty("enum")
                    .EnumerateArray().Any(item => item.GetString() == "releaseJobEvidence")) return false;
            }
            var current = await tools.ListAsync(profile, token).ConfigureAwait(false);
            return accepted.All(item => current.Any(now => now.Name == item!.Name && WorkerExecutionSnapshot.SameTool(item, now)));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or UnauthorizedAccessException or IOException or KeyNotFoundException)
        { return false; }
    }

}
