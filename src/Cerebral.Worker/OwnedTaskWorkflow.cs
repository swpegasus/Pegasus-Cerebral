using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

/// <summary>Owner-bound bridge to the existing Cortex task operation. The local records contain
/// immutable dispatch/recovery coordinates and operation receipts, never a second task ledger.</summary>
internal sealed partial class OwnedTaskWorkflow(StateStore state, Configuration configuration,
    IToolDispatcher tools, EventHub events, WorkerWorkflows host)
{
    private readonly StateStore state = state;
    private readonly Configuration configuration = configuration;
    private readonly WorkerWorkflows host = host;
    private const string Bindings = "owned-task-assignment", Operations = "owned-task-operation";
    private readonly SemaphoreSlim gate = new(1, 1);
    internal sealed record Assignment(CerebralAgentTaskBinding Binding, string State,
        long? SubmittedRunRevision = null, string? SubmittedRunHash = null,
        CerebralTaskCoordinate? SubmittedTask = null, string? RecoveryReason = null,
        CerebralTaskCoordinate? ClaimedTask = null, bool Aggregate = false,
        JsonElement? SubmittedProof = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? SubmittedCopyRequestIds = null);
    private sealed record Operation(string SourceRunId, string PayloadHash, string State,
        CerebralTaskWorkflowReceipt? Receipt = null, CaptureIntent? Capture = null,
        CerebralTaskCheckpointCapture? ProgressReceipt = null, RetainedIntent? Retained = null,
        CerebralRetainedEvidenceReceipt? EvidenceReceipt = null);
    internal CerebralAgentTaskBinding? Binding(string runId) => state.Get<Assignment>(Bindings, runId)?.Binding;
    internal bool MayHaveClaimedTask(string runId) =>
        state.Get<Assignment>(Bindings, runId) is { State: not "rejected" } ||
        state.Get<NextSelection>("owned-task-selection", runId) is { State: not "rejected" };

    internal bool SupportsControl(WorkflowSubmission submission)
    {
        try
        {
            if (!ConversationRolePolicy.IsCoordinator(submission)) return false;
            _ = Coordinator(submission.RequestId);
            var snapshot = WorkerExecutionSnapshot.Read(submission.SettingsSnapshot);
            if (!ProviderSchemaSupported(snapshot)) return false;
            var profile = host.NarrowOwnedExecutionPolicy(submission,
                WorkerExecutionSnapshot.EffectiveProfile(state, snapshot, submission.ProfileId));
            var scope = WorkflowReferenceRouting.EffectiveCortexScope(state, configuration, snapshot, submission.ProjectId);
            return scope is { WriteNamespace: not null, ProviderFingerprint: not null } &&
                scope.ProviderFingerprint != "unavailable" &&
                scope.ReadNamespaces.Contains(scope.WriteNamespace, StringComparer.Ordinal) &&
                profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal) &&
                profile.Capabilities.Contains("mcp." + scope.ServerId, StringComparer.Ordinal) &&
                new[] { "cortex_task", "cortex_read" }.All(name =>
                    WorkerExecutionSnapshot.AllowsTool(profile, "mcp." + scope.ServerId + "." + name) &&
                    snapshot.Tools.Any(tool => tool.Name == "mcp." + scope.ServerId + "." + name));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or UnauthorizedAccessException or IOException)
        { return false; }
    }

    internal WorkflowRun Coordinator(string runId)
    {
        var run = host.Store.Get(runId);
        if (run.Submission.ParentRunId is not null &&
            host.OwnedContexts.Owner(run.Submission.ConversationId) is { Role: "worker" } child)
        {
            var parent = host.Store.Get(run.Submission.ParentRunId);
            var parentOwner = host.OwnedContexts.Owner(parent.Submission.ConversationId);
            if (run.Submission.Caller is not { Kind: EventActorKind.Service, Id: "cerebral.coordination" } ||
                parentOwner is not { Role: "coordinator" } ||
                child.MainConversationId != parentOwner.MainConversationId ||
                child.ProfileId != run.Submission.ProfileId || child.ProjectId != run.Submission.ProjectId ||
                run.Submission.ProjectId != parent.Submission.ProjectId)
                throw new UnauthorizedAccessException("The worker has no exact actual owned Coordinator lineage.");
            run = parent;
        }
        if (!ConversationRolePolicy.IsCoordinator(run.Submission) ||
            host.OwnedContexts.Owner(run.Submission.ConversationId) is not { Role: "coordinator" } member)
            throw new UnauthorizedAccessException("An actual Main-owned Coordinator run is required.");
        var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, member.MainConversationId)
            ?? throw new UnauthorizedAccessException("The owning Main is unavailable.");
        host.OwnedContexts.Require(main.Id, main.ProfileId, main.ProjectId, member.ContextId);
        _ = host.NarrowOwnedExecutionPolicy(run.Submission,
            WorkerExecutionSnapshot.EffectiveProfile(state,
                WorkerExecutionSnapshot.Read(run.Submission.SettingsSnapshot), run.Submission.ProfileId));
        return run;
    }

    private ToolExecutionContext Context(WorkflowRun source, string tool, JsonElement payload, bool newAdmission = false,
        CaptureReconciliation? captureReconciliation = null, RetainedDispatch? retainedDispatch = null)
    {
        var snapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
        RequireProviderSchema(snapshot);
        if (snapshot.RoutingFingerprint != WorkerExecutionSnapshot.RoutingFingerprint(configuration.Get()))
            throw new UnauthorizedAccessException("The accepted task workflow provider configuration changed.");
        var profile = newAdmission
            ? WorkerExecutionSnapshot.NewInstanceProfile(state, snapshot, source.Submission.ProfileId)
            : WorkerExecutionSnapshot.EffectiveProfile(state, snapshot, source.Submission.ProfileId);
        profile = host.NarrowOwnedExecutionPolicy(source.Submission, profile, forNewInstance: newAdmission);
        var scope = WorkflowReferenceRouting.EffectiveCortexScope(state, configuration, snapshot, source.Submission.ProjectId);
        if (scope is not { WriteNamespace: not null } || scope.ProjectId != source.Submission.ProjectId ||
            scope.ProviderFingerprint is null or "unavailable" ||
            !profile.Capabilities.Contains("mcp." + scope.ServerId, StringComparer.Ordinal) ||
            !WorkerExecutionSnapshot.AllowsTool(profile, "mcp." + scope.ServerId + "." + tool) ||
            CortexOperationPolicy.IsMutation(tool, payload) &&
                !profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal))
            throw new UnauthorizedAccessException("The inherited task workflow grant or enrolled provider is unavailable.");
        if (payload.TryGetProperty("namespace", out var ns) && ns.GetString() != scope.WriteNamespace)
            throw new UnauthorizedAccessException("The task operation belongs to another project namespace.");
        var context = new ToolExecutionContext(profile, source.Submission.ConversationId, source.Id,
            Cortex: scope with { KnowledgeWriteApproved = false }, FullAccess: false, EffectId: source.Effect?.Id)
            { EnforceProfileScope = true };
        return context with { TaskWorkflowAuthority = new CortexTaskWorkflowAuthority(context, tool, payload,
            snapshot.Tools.SingleOrDefault(descriptor => descriptor.Name == "mcp." + scope.ServerId + "." + tool) ??
                throw new UnauthorizedAccessException("The task tool was not captured at admission."),
            new DispatchAdmission(this, source, newAdmission, tool, payload, captureReconciliation, retainedDispatch),
            retainedDispatch?.Purpose ?? CortexTaskWorkflowPurpose.Task) };
    }

    private async Task<JsonElement> CallAsync(WorkflowRun source, string tool, object arguments,
        CancellationToken token, bool newAdmission = false, CaptureReconciliation? captureReconciliation = null, RetainedDispatch? retainedDispatch = null)
    {
        var payload = CerebralJson.Element(arguments).Clone();
        var context = Context(source, tool, payload, newAdmission, captureReconciliation, retainedDispatch);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var result = await tools.ExecuteAsync(new("mcp." + context.Cortex!.ServerId + "." + tool, payload),
            context, timeout.Token).ConfigureAwait(false);
        if (!result.Success || result.Truncated || Encoding.UTF8.GetByteCount(result.Content) > 160 * 1024)
        {
            if (!result.Truncated && CortexOperationPolicy.HasNoCommitReceipt(result))
            {
                // HasNoCommitReceipt already parsed this complete immutable envelope;
                // ConfirmMutation may have prepended a diagnostic to the retained JSON.
                var refused = CortexContext.Payload(result.Content[result.Content.IndexOf('{')..]);
                if (refused.TryGetProperty("effectiveNamespaces", out var selected) &&
                    selected.ValueKind == JsonValueKind.Array && selected.GetArrayLength() == 1 &&
                    selected[0].GetString() == context.Cortex.WriteNamespace &&
                    (Optional(refused, "disposition") != "rejected" ||
                        tool == "cortex_task" && IsFreshClaimRejection(payload, context, result, newAdmission)))
                    throw new TaskWorkflowRejectedException("task_workflow_" + Optional(refused, "disposition"), Optional(refused, "disposition"));
            }
            throw new IOException("task_workflow_unconfirmed: inspect the exact retained operation before a new decision.");
        }
        var body = CortexContext.Payload(result.Content);
        if (body.TryGetProperty("effectiveNamespaces", out var spaces) &&
            (spaces.ValueKind != JsonValueKind.Array || spaces.GetArrayLength() != 1 ||
             spaces[0].GetString() != context.Cortex.WriteNamespace))
            throw new InvalidDataException("The task reply belongs to another namespace.");
        return body.Clone();
    }

    internal CerebralAgentInstancePage Instances(string mainId)
    {
        var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, mainId)
            ?? throw new ArgumentException("The owning Main is unavailable.");
        var root = host.OwnedContexts.Read(main.Id, main.ProfileId, main.ProjectId);
        var items = root.Members.Select(Instance).ToArray();
        var coordinator = items.SingleOrDefault(item => item.Role == "coordinator");
        string? ns = null;
        if (coordinator?.CurrentRunId is { } id)
        {
            var run = Coordinator(id);
            ns = WorkerExecutionSnapshot.Read(run.Submission.SettingsSnapshot).CortexScope?.WriteNamespace;
        }
        return new(main.Id, root.Revision, coordinator?.CurrentRunId, ns, items);
    }

    private CerebralAgentInstanceView Instance(OwnedConversationContext member)
    {
        var conversation = host.Store.GetConversation(member.DefinitionId, member.ConversationId);
        var run = conversation is null ? null : host.Store.TryGet(conversation.LatestRunId);
        var pendingId = member.PendingAdmissionRunId;
        var pending = pendingId is null ? null : host.Store.TryGet(pendingId);
        if (pendingId is not null && pending is null && ResolvedNoDispatch(pendingId)) pendingId = null;
        var diverged = pending is not null && run is not null && pending.Id != run.Id;
        if (pendingId is not null && !diverged) run = pending;
        var assignmentId = run?.Id ?? member.PendingAdmissionRunId;
        var assignment = assignmentId is null ? null : state.Get<Assignment>(Bindings, assignmentId);
        var selection = assignmentId is null ? null : state.Get<NextSelection>("owned-task-selection", assignmentId);
        return new(member.MainConversationId, member.ContextId, member.ConversationId,
            member.ProfileId, member.DisplayName, member.Role, member.Lifetime, member.Retired,
            run?.Id ?? pendingId, run?.Revision, diverged ? "recovery" : assignment?.State ?? selection?.State ??
                (pendingId is not null && run is null ? "recovery" : run?.Status.ToString() ?? "reserved"), assignment?.Binding);
    }

    internal object InstanceHistory(string mainId, long? beforePage)
    {
        var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, mainId) ??
            throw new UnauthorizedAccessException("The owning Main is unavailable.");
        var page = host.OwnedContexts.History(main.Id, main.ProfileId, main.ProjectId, beforePage);
        return new { mainConversationId = main.Id, items = page.Items.Select(Instance).ToArray(),
            nextBeforePage = page.NextBeforePage, limit = MainContextBindings.RetiredHistoryPageSize,
            semantics = "Settled one-off history references existing owned conversations/runs; an individual page is not total history." };
    }

    // Choose from the exact accepted descriptor BEFORE payload construction and authority
    // issuance. The caller's limit is an upper bound, never permission to expand host policy.
    private static int AcceptedTaskPageLimit(WorkflowRun source, int requested)
    {
        var snapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
        var scope = snapshot.CortexScope ?? throw new UnauthorizedAccessException("The accepted Cortex scope is unavailable.");
        var descriptor = snapshot.Tools.Single(item => item.Name == "mcp." + scope.ServerId + ".cortex_task");
        return Cerebral.Tools.ToolDispatcher.CortexPageLimit(descriptor.InputSchema, requested);
    }

    internal async Task<CerebralTaskPage> ListAsync(string coordinatorRunId, string ns, int limit,
        string? afterTaskId, CancellationToken token)
    {
        if (limit is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(limit));
        var coordinator = Coordinator(coordinatorRunId);
        limit = AcceptedTaskPageLimit(coordinator, limit);
        var args = new Dictionary<string, object?> { ["action"] = "list", ["namespace"] = ns,
            ["limit"] = limit, ["maxUtf8Bytes"] = 64 * 1024 };
        if (afterTaskId is not null) args["afterTaskId"] = afterTaskId;
        var body = await CallAsync(coordinator, "cortex_task", args, token).ConfigureAwait(false);
        var items = body.GetProperty("items").EnumerateArray()
            .Where(item => item.TryGetProperty("workflow", out var workflow) && workflow.ValueKind == JsonValueKind.Object)
            .Select(item => View(item, full: false))
            .Where(item => item.ProjectId == coordinator.Submission.ProjectId &&
                item.CoordinatorTaskId == coordinator.Submission.ConversationId)
            .OrderBy(item => item.ParentTaskId, StringComparer.Ordinal).ThenBy(item => item.Order)
            .ThenBy(item => item.Task.RecordId, StringComparer.Ordinal).ToArray();
        var cursor = Optional(body, "nextCursor");
        return new(coordinator.Id, ns, items, cursor, true, false, limit);
    }

    internal async Task<CerebralTaskRead> ReadAsync(string coordinatorRunId, CerebralTaskCoordinate task,
        CancellationToken token)
    {
        var coordinator = Coordinator(coordinatorRunId);
        var view = await FullAsync(coordinator, task, token).ConfigureAwait(false);
        RequireProject(coordinator, view);
        return new(coordinator.Id, view, true);
    }

    private async Task<CerebralTaskView> FullAsync(WorkflowRun source, CerebralTaskCoordinate task, CancellationToken token, bool requireManaged = false)
    {
        ValidateCoordinate(task);
        var body = await CallAsync(source, "cortex_read", new
        { @namespace = task.Namespace, recordType = "task", recordId = task.RecordId, revision = task.Revision,
            maxUtf8Bytes = 128 * 1024 }, token).ConfigureAwait(false);
        var record = body.GetProperty("record");
        if (requireManaged && (!record.TryGetProperty("workflow", out var managed) || managed.ValueKind != JsonValueKind.Object))
            throw new NotSupportedException("task_progress_plan_unclassified: legacy records have no managed progress classification.");
        var view = View(record, full: true);
        if (view.Task != task) throw new InvalidDataException("The exact task read returned another revision.");
        return view;
    }

    private static void RequireProject(WorkflowRun coordinator, CerebralTaskView view)
    {
        if (view.ProjectId != coordinator.Submission.ProjectId ||
            view.CoordinatorTaskId != coordinator.Submission.ConversationId)
            throw new UnauthorizedAccessException("The task is outside this actual Coordinator's owned project workflow.");
    }

    private static CerebralTaskView View(JsonElement task, bool full)
    {
        var workflow = task.GetProperty("workflow");
        var definition = full ? workflow.GetProperty("definition") : workflow;
        var coordinate = new CerebralTaskCoordinate(task.GetProperty("namespace").GetString()!, "task",
            task.GetProperty("taskId").GetString()!, task.GetProperty("revision").GetInt64());
        var submission = full && workflow.TryGetProperty("submission", out var submitted) &&
            submitted.ValueKind == JsonValueKind.Object ? submitted : default;
        CerebralTaskCoordinate? submittedTask = submission.ValueKind == JsonValueKind.Object
            ? ReadCoordinate(submission.GetProperty("submittedTask"))
            : workflow.TryGetProperty("submittedTask", out var reference) && reference.ValueKind == JsonValueKind.Object
                ? ReadCoordinate(reference) : null;
        var evidence = submission.ValueKind == JsonValueKind.Object
            ? ReadEvidence(submission.GetProperty("evidence"), coordinate.Namespace) : [];
        var review = full && workflow.TryGetProperty("review", out var reviewed) &&
            reviewed.ValueKind == JsonValueKind.Object ? reviewed : default;
        return new(coordinate, Optional(task, "title") ?? "", full ? Optional(task, "content") : null,
            definition.GetProperty("projectId").GetString()!, definition.GetProperty("planTaskId").GetString()!,
            definition.GetProperty("coordinatorTaskId").GetString()!, Optional(definition, "parentTaskId"),
            definition.GetProperty("kind").GetString()!, definition.GetProperty("order").GetInt64(),
            workflow.GetProperty("state").GetString()!, Optional(workflow, "attemptId"),
            Optional(workflow, "participantTaskId"), submittedTask,
            full ? Optional(definition, "acceptanceCriteria") : null, evidence, full,
            review.ValueKind == JsonValueKind.Object ? review.GetProperty("accepted").GetBoolean() : null,
            review.ValueKind == JsonValueKind.Object ? Optional(review, "note") : null,
            definition.GetProperty("required").GetBoolean(),
            full && workflow.TryGetProperty("acceptedDependencySubmissions", out var dependencies) &&
                dependencies.ValueKind == JsonValueKind.Array
                ? CerebralJson.Read<CerebralTaskCoordinate[]>(dependencies) : null);
    }

    private static CerebralTaskCoordinate ReadCoordinate(JsonElement value) =>
        CerebralJson.Read<CerebralTaskCoordinate>(value);
    private static void ValidateCoordinate(CerebralTaskCoordinate task, bool creating = false)
    {
        if (task.RecordType != "task" || string.IsNullOrWhiteSpace(task.Namespace) || task.Namespace.Length > 256 ||
            string.IsNullOrWhiteSpace(task.RecordId) || task.RecordId.Length > 128 ||
            task.RecordId.Any(char.IsControl) || task.Revision < (creating ? 0 : 1))
            throw new ArgumentException("An exact full task coordinate is required.");
    }
    private static string? Optional(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
            item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    private static string Hash(JsonElement value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value.GetRawText())));
    private void Publish(string runId) => events.Publish("collaboration.workflow.updated", runId,
        new { runId, changed = true });
}

internal sealed class TaskWorkflowRecoveryException(string message) : IOException(message);
internal sealed class TaskWorkflowRejectedException(string message, string? disposition = null) : IOException(message)
{
    internal string? Disposition { get; } = disposition;
}
