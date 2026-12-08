using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    private sealed record CaptureScope(string MainConversationId, string CoordinatorConversationId,
        string ProjectId, string ProviderFingerprint, string Namespace);
    private sealed record CaptureIntent(string MainConversationId, string CoordinatorConversationId,
        string ProjectId, string ProviderFingerprint, CerebralTaskCoordinate Plan,
        CerebralTaskCheckpointInput Checkpoint, DateTimeOffset RequestedAtUtc,
        string CaptureRequestId, JsonElement Arguments, CerebralTaskWorkflowRequest Request,
        CerebralTaskWorkflowRequest OriginalCaptureRequest, string? OriginalCaptureRequestId = null,
        string? NativeSourceRunId = null, string? NativeEffectId = null, JsonElement? NativeArguments = null,
        string? ReconciliationReason = null);

    private CaptureScope CaptureScopeFor(WorkflowRun source)
    {
        if (Coordinator(source.Id).Id != source.Id) throw new UnauthorizedAccessException("An actual owned Coordinator is required.");
        var member = host.OwnedContexts.Owner(source.Submission.ConversationId)!;
        var snapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
        var scope = snapshot.CortexScope ?? throw new UnauthorizedAccessException("The accepted project provider is unavailable.");
        if (scope.WriteNamespace is null || scope.ProviderFingerprint is null or "unavailable" ||
            source.Submission.ProjectId is null)
            throw new UnauthorizedAccessException("The accepted project provider binding is unavailable.");
        return new(member.MainConversationId, source.Submission.ConversationId,
            source.Submission.ProjectId, scope.ProviderFingerprint, scope.WriteNamespace);
    }

    private void RequireCaptureScope(WorkflowRun source, CerebralTaskCoordinate plan, CaptureIntent capture)
    {
        var scope = CaptureScopeFor(source);
        ValidateProgressCommand(capture.Request); ValidateProgressCommand(capture.OriginalCaptureRequest);
        ValidateCoordinate(plan); ValidateCoordinate(capture.Plan);
        var expectedArguments = CerebralJson.Element(new
        {
            @namespace = capture.Plan.Namespace, action = "captureCheckpoint",
            selection = new { projectId = capture.ProjectId, plan = capture.Plan },
            participantTaskId = capture.CoordinatorConversationId, checkpoint = capture.Checkpoint,
            idempotencyKey = "cerebral-checkpoint-" + capture.CaptureRequestId, maxUtf8Bytes = 8192
        });
        if (capture.Request.Action is not ("captureCheckpoint" or "reconcileCheckpoint") ||
            capture.Request.Task?.Namespace != capture.Plan.Namespace || capture.Request.Task.RecordId != capture.Plan.RecordId ||
            capture.Request.Action == "captureCheckpoint" && capture.Request != capture.OriginalCaptureRequest ||
            capture.OriginalCaptureRequest.Action != "captureCheckpoint" ||
            capture.OriginalCaptureRequest.RequestId != capture.CaptureRequestId || capture.OriginalCaptureRequest.Task != capture.Plan ||
            capture.OriginalCaptureRequest.Progress?.Checkpoint != capture.Checkpoint ||
            !JsonElement.DeepEquals(expectedArguments, capture.Arguments) ||
            (capture.NativeEffectId is null) != (capture.NativeArguments is null) ||
            (capture.NativeEffectId is null) != (capture.NativeSourceRunId is null) ||
            capture.Request.Action == "captureCheckpoint" && capture.OriginalCaptureRequestId is not null ||
            capture.Request.Action == "reconcileCheckpoint" && (capture.OriginalCaptureRequestId != capture.Request.Progress?.OriginalCaptureRequestId ||
                capture.ReconciliationReason != capture.Request.Note))
            throw new InvalidDataException("The immutable original capture request/key or explicit reconciliation intent changed.");
        if (scope.MainConversationId != capture.MainConversationId ||
            scope.CoordinatorConversationId != capture.CoordinatorConversationId ||
            scope.ProjectId != capture.ProjectId || scope.ProviderFingerprint != capture.ProviderFingerprint ||
            scope.Namespace != plan.Namespace || plan.Namespace != capture.Plan.Namespace ||
            plan.RecordId != capture.Plan.RecordId || capture.RequestedAtUtc == default ||
            capture.RequestedAtUtc.Offset != TimeSpan.Zero)
            throw new UnauthorizedAccessException("The saved capture reference belongs to another actual owner, provider, project or plan.");
    }

    private void ValidateSavedCapture(WorkflowRun source, CerebralTaskCoordinate plan, string id, Operation operation)
    {
        var capture = operation.Capture ?? throw new InvalidDataException("The saved capture intent is unavailable.");
        RequireCaptureScope(source, plan, capture);
        var result = operation.ProgressReceipt ?? throw new InvalidDataException("The confirmed capture receipt is unavailable.");
        if (operation.PayloadHash != Hash(CerebralJson.Element(capture.Request)) || capture.Request.RequestId != id ||
            operation.State != "confirmed" || result.Receipt is null || result.RequestId != id ||
            result.CoordinatorRunId != operation.SourceRunId || result.Plan != capture.Plan ||
            result.OriginalCaptureRequestId != capture.OriginalCaptureRequestId ||
            result.OriginalAcknowledgmentEstablished != (capture.OriginalCaptureRequestId is null) ||
            result.Disposition is not ("appended" or "idempotent"))
            throw new InvalidDataException("The saved capture acknowledgment is inconsistent.");
        CortexOperationPolicy.ValidateProgressBaseline(CerebralJson.Element(result.Receipt),
            CerebralJson.Element(new { projectId = capture.ProjectId, plan = capture.Plan }), capture.Plan.Namespace,
            exactAnchor: true, capture.CoordinatorConversationId, CerebralJson.Element(capture.Checkpoint));
    }

    private CerebralTaskProgressBaseline RequireCaptureReference(WorkflowRun source, CerebralTaskCoordinate plan,
        string id, CerebralTaskCoordinate baseline)
    {
        Configuration.ValidateId(id);
        var operation = state.Get<Operation>(Operations, id) ??
            throw new UnauthorizedAccessException("The selected checkpoint reference is unavailable.");
        ValidateSavedCapture(source, plan, id, operation);
        if (operation.ProgressReceipt!.Receipt!.Record != baseline)
            throw new UnauthorizedAccessException("The selected label does not identify the requested exact marker.");
        return operation.ProgressReceipt.Receipt;
    }

    internal Task<CerebralTaskCheckpointPage> CheckpointReceiptsAsync(CerebralTaskCheckpointListRequest request,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = Coordinator(request.CoordinatorRunId);
        if (source.Id != request.CoordinatorRunId) throw new UnauthorizedAccessException("Checkpoint history belongs to the actual Coordinator.");
        ValidateCoordinate(request.Plan);
        var scope = CaptureScopeFor(source);
        if (request.Plan.Namespace != scope.Namespace)
            throw new UnauthorizedAccessException("The cached plan reference belongs to another configured namespace.");
        var rows = state.TaskCaptureOperationPage(scope.MainConversationId, scope.CoordinatorConversationId,
            scope.ProjectId, scope.ProviderFingerprint, scope.Namespace, request.Plan.RecordId,
            request.Limit, request.BeforeRowId, request.ThroughRowId);
        var selected = rows.Take(request.Limit).ToArray();
        var choices = selected.Select(row =>
        {
            var operation = state.Get<Operation>(Operations, row.Id) ?? throw new InvalidDataException("A checkpoint reference disappeared.");
            var capture = operation.Capture ?? throw new InvalidDataException("A saved checkpoint intent is invalid.");
            RequireCaptureScope(source, request.Plan, capture);
            if (capture.Request.RequestId != row.Id || operation.PayloadHash != Hash(CerebralJson.Element(capture.Request)))
                throw new InvalidDataException("The saved capture request identity changed.");
            if (operation.State is not ("attempting" or "confirmed" or "rejected" or "recovery"))
                throw new InvalidDataException("A saved checkpoint state is unrecognized.");
            var selectable = operation.State == "confirmed";
            if (selectable) ValidateSavedCapture(source, request.Plan, row.Id, operation);
            return new CerebralTaskCheckpointChoice(row.Id, operation.State, capture.Checkpoint.Kind,
                capture.Checkpoint.Label, capture.RequestedAtUtc, selectable ? operation.ProgressReceipt!.Receipt : null,
                capture.OriginalCaptureRequestId, selectable && operation.ProgressReceipt!.OriginalAcknowledgmentEstablished, selectable);
        }).ToArray();
        // Reference labels require no provider/body/descriptor I/O. This flag is local
        // accepted/configured readiness only; compare always checks the actual current provider.
        var supported = ProgressConfigured(source);
        return Task.FromResult(new CerebralTaskCheckpointPage(source.Id, request.Plan, choices, request.ThroughRowId ?? (rows.Count == 0 ? 0 : rows[0].RowId),
            rows.Count > request.Limit ? selected[^1].RowId : null, true, true, false, supported,
            supported ? null : "Local accepted/configured progress capability or grant is unavailable. Saved labels remain references; the current provider is checked on comparison."));
    }

    private bool ProgressConfigured(WorkflowRun source)
    {
        try
        {
            var snapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
            if (!ProviderProgressSchemaSupported(snapshot)) return false;
            var settings = configuration.Get();
            var scope = WorkflowReferenceRouting.EffectiveCortexScope(state, configuration, snapshot, source.Submission.ProjectId);
            var profile = host.NarrowOwnedExecutionPolicy(source.Submission,
                WorkerExecutionSnapshot.EffectiveProfile(state, snapshot, source.Submission.ProfileId));
            return scope is { WriteNamespace: not null } &&
                snapshot.RoutingFingerprint == WorkerExecutionSnapshot.RoutingFingerprint(settings) &&
                scope.ReadNamespaces.Contains(scope.WriteNamespace, StringComparer.Ordinal) &&
                settings.CortexNamespaces.Contains(scope.WriteNamespace, StringComparer.Ordinal) &&
                profile.Capabilities.Contains("mcp." + scope.ServerId, StringComparer.Ordinal) &&
                WorkerExecutionSnapshot.AllowsTool(profile, "mcp." + scope.ServerId + ".cortex_task");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or UnauthorizedAccessException or IOException)
        { return false; }
    }

    private static void ValidateProgressCommand(CerebralTaskWorkflowRequest request)
    {
        Configuration.ValidateId(request.RequestId);
        if (request.Task is null || request.Definition is not null || request.Title is not null || request.Content is not null ||
            request.TargetRunId is not null || request.ExpectedTargetRunRevision is not null || request.WorkerContextId is not null ||
            request.VerifiedEvidenceIds is not null || request.BeforeTaskId is not null || request.AfterSiblingTaskId is not null ||
            request.DependencyId is not null || request.TargetRunIds is not null || request.Limit is < 1 or > 32)
            throw new ArgumentException("Progress uses only its exact plan and typed progress input.");
        ValidateCoordinate(request.Task);
        var input = request.Progress ?? new();
        var capture = request.Action == "captureCheckpoint";
        var compare = request.Action == "progressSince";
        var history = request.Action == "checkpointReceipts";
        var reconcile = request.Action == "reconcileCheckpoint";
        if (!capture && !compare && !history && !reconcile ||
            !capture && input.Checkpoint is not null || !compare && input.Baseline is not null ||
            !compare && (input.SnapshotCursor is not null || input.CheckpointRequestId is not null || request.AfterTaskId is not null) ||
            !history && (input.BeforeRowId is not null || input.ThroughRowId is not null) ||
            !reconcile && input.OriginalCaptureRequestId is not null || !reconcile && request.Note is not null)
            throw new ArgumentException("Progress input contains fields for another action.");
        if (capture && input.Checkpoint is null || compare && input.Baseline is null ||
            reconcile && string.IsNullOrWhiteSpace(input.OriginalCaptureRequestId))
            throw new ArgumentException("The action lacks its exact checkpoint, baseline or original request.");
        if (capture)
        {
            var checkpoint = input.Checkpoint!;
            if (checkpoint.Kind is not ("checkpoint" or "publication") || string.IsNullOrWhiteSpace(checkpoint.Label) ||
                checkpoint.Label.Length > 256 || checkpoint.Label.Contains('\0') ||
                checkpoint.Note is { Length: > 2048 } || checkpoint.Note?.Contains('\0') == true)
                throw new ArgumentException("The checkpoint kind, label or note is invalid.");
        }
        if (reconcile) { Configuration.ValidateId(input.OriginalCaptureRequestId!); RequiredNote(request.Note); }
    }

    private async Task<object> InvokeProgressAsync(WorkflowRun source, CerebralTaskWorkflowRequest request,
        CancellationToken token, WorkflowCommandContext? command)
    {
        if (Coordinator(source.Id).Id != source.Id) throw new UnauthorizedAccessException("Workers cannot borrow progress authority.");
        RequireTaskWorkflowCommand(source, request, command);
        ValidateProgressCommand(request);
        var input = request.Progress ?? new();
        return request.Action switch
        {
            "checkpointReceipts" => await CheckpointReceiptsAsync(new(source.Id, request.Task!, request.Limit,
                input.BeforeRowId, input.ThroughRowId), token).ConfigureAwait(false),
            "progressSince" => await ReadProgressAsync(new(source.Id, request.Task!, input.Baseline!, request.Limit,
                request.AfterTaskId, input.SnapshotCursor, input.CheckpointRequestId), token).ConfigureAwait(false),
            "captureCheckpoint" or "reconcileCheckpoint" => await CaptureCheckpointAsync(source, request, token, command).ConfigureAwait(false),
            _ => throw new ArgumentException("Unknown owned progress action.")
        };
    }

    private async Task<CerebralTaskCheckpointCapture> CaptureCheckpointAsync(WorkflowRun source,
        CerebralTaskWorkflowRequest request, CancellationToken token, WorkflowCommandContext? command)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var hash = Hash(CerebralJson.Element(request));
            if (state.Get<Operation>(Operations, request.RequestId) is { } prior)
            {
                if (prior.SourceRunId != source.Id || prior.PayloadHash != hash)
                    throw new UnauthorizedAccessException("The request ID already belongs to another exact owner payload.");
                // A confirmed receipt is replayed before provider discovery, current-plan reads or export.
                if (prior.State == "confirmed" && prior.ProgressReceipt is not null)
                { ValidateSavedCapture(source, request.Task!, request.RequestId, prior); return prior.ProgressReceipt; }
                throw new TaskWorkflowRecoveryException("The original capture outcome is retained; it was not retried automatically.");
            }
            var originalId = request.Progress!.OriginalCaptureRequestId;
            CaptureIntent intent;
            Operation? original = null;
            if (request.Action == "reconcileCheckpoint")
            {
                original = state.Get<Operation>(Operations, originalId!) ??
                    throw new UnauthorizedAccessException("The original saved capture intent is unavailable.");
                if (original.Capture is not { } originalIntent || original.State is not ("attempting" or "recovery") ||
                    original.ProgressReceipt is not null)
                    throw new UnauthorizedAccessException("Only an exact uncertain original capture can be explicitly reconciled.");
                RequireCaptureScope(source, request.Task!, originalIntent);
                if (originalIntent.Request.RequestId != originalId || original.PayloadHash != Hash(CerebralJson.Element(originalIntent.Request)))
                    throw new UnauthorizedAccessException("The original immutable capture request changed.");
                // Do not read/revalidate today's plan first. A committed original marker must win
                // before the backend considers whether the old requested plan revision is now stale.
                intent = originalIntent with { RequestedAtUtc = DateTimeOffset.UtcNow, Request = request,
                    OriginalCaptureRequestId = originalId, ReconciliationReason = RequiredNote(request.Note) };
            }
            else
            {
                await ReadProgressPlanAsync(source, request.Task!, token).ConfigureAwait(false);
                var scope = CaptureScopeFor(source);
                var args = CerebralJson.Element(new
                {
                    @namespace = request.Task!.Namespace, action = "captureCheckpoint",
                    selection = ProgressSelection(source, request.Task), participantTaskId = source.Submission.ConversationId,
                    checkpoint = request.Progress.Checkpoint,
                    idempotencyKey = "cerebral-checkpoint-" + request.RequestId, maxUtf8Bytes = 8192
                });
                intent = new(scope.MainConversationId, scope.CoordinatorConversationId, scope.ProjectId,
                    scope.ProviderFingerprint, request.Task, request.Progress.Checkpoint!, DateTimeOffset.UtcNow,
                    request.RequestId, args.Clone(), request, request,
                    NativeSourceRunId: command is null ? null : source.Id, NativeEffectId: command?.EffectId,
                    NativeArguments: command is null ? null : source.Effect!.Arguments.Clone());
            }
            await RequireProgressProviderAsync(source, token).ConfigureAwait(false);
            var operation = new Operation(source.Id, hash, "attempting", Capture: intent);
            if (Encoding.UTF8.GetByteCount(CerebralJson.Element(operation).GetRawText()) > 128 * 1024)
                throw new InvalidDataException("The capture intent exceeds its owned-state bound.");
            state.Put(Operations, request.RequestId, operation);
            var witness = original is null ? null : new CaptureReconciliation(originalId!, original,
                request.RequestId, operation, source);
            try
            {
                var body = await CallAsync(source, "cortex_task", intent.Arguments, token,
                    captureReconciliation: witness).ConfigureAwait(false);
                ValidateProgressResultRoot(body, intent.Plan.Namespace);
                if (Present(body, "progress") || Present(body, "nextCursor") ||
                    body.GetProperty("disposition").GetString() is not ("appended" or "idempotent"))
                    throw new InvalidDataException("Capture did not confirm exactly one immutable marker.");
                var raw = body.GetProperty("progressBaseline");
                CortexOperationPolicy.ValidateProgressBaseline(raw,
                    CerebralJson.Element(new { projectId = intent.ProjectId, plan = intent.Plan }), intent.Plan.Namespace,
                    exactAnchor: true, intent.CoordinatorConversationId, CerebralJson.Element(intent.Checkpoint));
                var receipt = new CerebralTaskCheckpointCapture(source.Id, intent.Plan,
                    body.GetProperty("disposition").GetString()!, CerebralJson.Read<CerebralTaskProgressBaseline>(raw),
                    request.RequestId, originalId, OriginalAcknowledgmentEstablished: original is null);
                state.Put(Operations, request.RequestId, operation with { State = "confirmed", ProgressReceipt = receipt });
                Publish(source.Id); return receipt;
            }
            catch (TaskWorkflowRejectedException error) when (error.Disposition is "stale-revision" or "conflict")
            {
                state.Put(Operations, request.RequestId, operation with { State = "rejected" });
                return new(source.Id, intent.Plan, error.Disposition!, null, request.RequestId, originalId, false);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                state.Put(Operations, request.RequestId, operation with { State = "recovery" });
                throw new TaskWorkflowRecoveryException("The capture outcome requires explicit owner reconciliation; no mutation was replayed. " + error.GetType().Name);
            }
        }
        finally { gate.Release(); }
    }

    // Only this owner service creates the witness after a fresh reason-bearing saved operation.
    // It never clears the original operation/effect, supplies grants, or authorizes another payload.
    private sealed class CaptureReconciliation(string originalId, Operation original, string reconcileId,
        Operation reconcile, WorkflowRun accepted)
    {
        private readonly JsonElement arguments = original.Capture!.Arguments.Clone();
        private readonly string? effectId = accepted.Effect?.Id;
        private readonly JsonElement? effectArguments = accepted.Effect?.Arguments.Clone();

        internal bool Validate(OwnedTaskWorkflow owner, WorkflowRun current, string tool, JsonElement payload)
        {
            var savedOriginal = owner.state.Get<Operation>(Operations, originalId);
            var savedControl = owner.state.Get<Operation>(Operations, reconcileId);
            if (tool != "cortex_task" || current.Id != accepted.Id || current.Effect?.Id != effectId ||
                (effectArguments is { } expected && (current.Effect is null || !JsonElement.DeepEquals(expected, current.Effect.Arguments))) ||
                savedOriginal is null || savedControl is null ||
                savedOriginal.SourceRunId != original.SourceRunId || savedOriginal.PayloadHash != original.PayloadHash ||
                savedOriginal.State is not ("attempting" or "recovery") || savedOriginal.ProgressReceipt is not null ||
                savedControl.SourceRunId != current.Id || savedControl.PayloadHash != reconcile.PayloadHash ||
                savedControl.State != "attempting" || savedControl.Capture is not { } control ||
                control.OriginalCaptureRequestId != originalId || string.IsNullOrWhiteSpace(control.ReconciliationReason) ||
                savedOriginal.Capture is not { } intent ||
                !JsonElement.DeepEquals(intent.Arguments, arguments) || !JsonElement.DeepEquals(control.Arguments, arguments) ||
                !JsonElement.DeepEquals(payload, arguments) || payload.GetProperty("action").GetString() != "captureCheckpoint")
                throw new UnauthorizedAccessException("The exact explicit capture reconciliation intent or native source changed.");
            owner.RequireCaptureScope(current, control.Plan, intent);
            owner.RequireCaptureScope(current, control.Plan, control);
            if (intent.Request.RequestId != originalId || control.Request.RequestId != reconcileId ||
                savedOriginal.PayloadHash != Hash(CerebralJson.Element(intent.Request)) ||
                savedControl.PayloadHash != Hash(CerebralJson.Element(control.Request)))
                throw new UnauthorizedAccessException("The exact original or current control request identity changed.");
            // Unknown exemption is only the original saved native capture effect. A current
            // unrelated unknown effect, fresh capture, cancelled source or worker remains refused.
            return intent.NativeSourceRunId == current.Id && intent.NativeEffectId is not null &&
                intent.NativeEffectId == current.Effect?.Id && intent.NativeArguments is { } native &&
                current.Effect is { CommandId: WorkerWorkflowEffects.TaskWorkflowCommand, State: WorkflowEffectState.Unknown } &&
                JsonElement.DeepEquals(native, current.Effect.Arguments);
        }
    }
}
