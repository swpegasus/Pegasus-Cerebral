using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    // The operation cache records immutable references and observed receipt metadata only.
    // It neither owns the source job nor substitutes a second task/effect ledger.
    private sealed record RetainedIntent(string MainConversationId, string CoordinatorConversationId,
        string ProjectId, string ProviderFingerprint, string OperationRequestId,
        string SourceRunId, long SourceRunRevision, string EffectId, string CommandHash,
        string ResultHash, CerebralTaskCoordinate Task, string AttemptId, string WorkerConversationId,
        string EvidenceId, CerebralJobEvidenceSelector Selector, JsonElement Payload,
        CerebralTaskCoordinate? AuditSubmission = null, string? AuditProofSha256 = null);

    private sealed class RetainedDispatch(RetainedIntent intent, string operationId,
        CortexTaskWorkflowPurpose purpose, JsonElement payload)
    {
        internal CortexTaskWorkflowPurpose Purpose => purpose;
        internal void Validate(OwnedTaskWorkflow owner, WorkflowRun source, string tool, JsonElement actual)
        {
            var saved = owner.state.Get<Operation>(Operations, operationId);
            if (saved?.Retained is not { } retained ||
                !JsonElement.DeepEquals(CerebralJson.Element(retained), CerebralJson.Element(intent)) ||
                !JsonElement.DeepEquals(payload, actual) ||
                tool != (purpose switch { CortexTaskWorkflowPurpose.RetainedCopyRead => "cortex_read",
                    CortexTaskWorkflowPurpose.RetainedCopyRelease => "cortex_knowledge", _ => "cortex_task" }))
                throw new UnauthorizedAccessException("The immutable retained-copy intent or payload changed.");
            owner.RequireRetainedOwner(source, intent);
            var target = owner.host.Store.Get(intent.SourceRunId);
            var observed = owner.SourceJobs(target).SingleOrDefault(item => item.Candidate.EffectId == intent.EffectId);
            if (observed is null || observed.CommandHash != intent.CommandHash || observed.ResultHash != intent.ResultHash ||
                purpose == CortexTaskWorkflowPurpose.Task && target.Revision != intent.SourceRunRevision)
                throw new UnauthorizedAccessException("The actual saved source effect or original command changed.");
        }
    }

    private sealed record SourceJob(CerebralJobEvidenceCandidate Candidate, string CommandHash, string ResultHash);

    private IReadOnlyList<SourceJob> SourceJobs(WorkflowRun run)
    {
        var result = new List<SourceJob>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long? before = null, snapshot = null;
        var complete = false;
        for (var number = 0; number < 16; number++)
        {
            var page = host.Journal.ReadPreviousPage(run.Submission.ConversationId, before, 100, snapshot);
            snapshot ??= page.SnapshotSequence;
            foreach (var item in page.Events)
            {
                if (item.Sequence <= run.Submission.ConversationSequence || item.Type != CerebralEventTypes.ToolCall ||
                    item.TurnId != run.Id || item.CorrelationId is not { } effectId) continue;
                if (!seen.Add(effectId)) throw new UnauthorizedAccessException("The source journal has ambiguous effect identity.");
                var data = item.Data ?? throw new UnauthorizedAccessException("The source command journal is unavailable.");
                if (data.GetProperty("callId").GetString() != effectId ||
                    data.GetProperty("toolName").GetString() != WorkerWorkflowEffects.ToolCommand ||
                    data.GetProperty("commandVersion").GetInt32() != 1) continue;
                var command = data.GetProperty("arguments");
                var name = command.GetProperty("name").GetString()!;
                var descriptor = WorkerExecutionSnapshot.Read(run.Submission.SettingsSnapshot).Tools
                    .SingleOrDefault(tool => tool.Name == name);
                if (descriptor is null) throw new UnauthorizedAccessException("The source tool was not admitted to this run.");
                var receipt = host.Store.GetEffectResult(run.Id, effectId);
                if (receipt.Data is not { } saved) continue;
                var toolData = CerebralJson.Read<WorkerWorkflowEffects.ToolData>(saved);
                if (toolData.Name != name) throw new UnauthorizedAccessException("The saved source tool differs from its journal.");
                if (toolData.Evidence is not { ProviderId: { } provider, RequestId: { } rid, JobId: { } jid } ||
                    provider != "mcp." + WorkerExecutionSnapshot.Read(run.Submission.SettingsSnapshot).CortexScope?.ServerId) continue;
                if (rid != effectId || jid.Length is < 1 or > 256 || result.Count == 32)
                    throw new UnauthorizedAccessException("The bounded actual source job identity is invalid or incomplete.");
                result.Add(new(new(effectId, name, provider, rid, jid),
                    Hash(JsonSerializer.SerializeToElement(command, HostProofEncoding)), Hash(saved)));
            }
            before = page.NextBeforeSequence;
            if (before is null || page.Events.Any(item => item.Sequence <= run.Submission.ConversationSequence))
            { complete = true; break; }
        }
        if (!complete) throw new TaskWorkflowRecoveryException("The complete source run was not established within the bounded journal window.");
        return result;
    }

    private void RequireRetainedOwner(WorkflowRun source, RetainedIntent intent)
    {
        var coordinator = Coordinator(source.Id);
        var owner = host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!;
        var snapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
        if (source.Id != coordinator.Id || intent.MainConversationId != owner.MainConversationId ||
            intent.CoordinatorConversationId != source.Submission.ConversationId ||
            intent.ProjectId != source.Submission.ProjectId ||
            snapshot.CortexScope?.ProviderFingerprint != intent.ProviderFingerprint ||
            snapshot.CortexScope.WriteNamespace != intent.Task.Namespace)
            throw new UnauthorizedAccessException("The retained source belongs to another actual owner, project or provider.");
        var target = host.Store.Get(intent.SourceRunId);
        var assignment = RequireAssignment(coordinator, target, intent.Task, submitted: true);
        if (assignment.Binding.AttemptId != intent.AttemptId ||
            assignment.Binding.WorkerConversationId != intent.WorkerConversationId)
            throw new UnauthorizedAccessException("The retained source task attempt or participant changed.");
        if ((intent.AuditSubmission is null) != (intent.AuditProofSha256 is null))
            throw new UnauthorizedAccessException("The late-audit proof reference is incomplete.");
        if (intent.AuditSubmission is not null &&
            (assignment.Aggregate || !target.IsTerminal || target.Status != WorkflowStatus.Completed ||
             target.Effect?.State == WorkflowEffectState.Unknown ||
             assignment.SubmittedTask != intent.AuditSubmission || assignment.SubmittedRunHash != intent.AuditProofSha256 ||
             assignment.SubmittedRunRevision != target.Revision || assignment.SubmittedProof is not { } observed ||
             HostProofHash(observed) != intent.AuditProofSha256 ||
             !JsonElement.DeepEquals(observed, ObservedRuntimeProof(target, target.Submission.AgentTaskBinding!.FullTask, intent.AttemptId))))
            throw new UnauthorizedAccessException("The exact original submitted terminal proof changed before late-audit dispatch.");
    }

    private async Task RequireRetainedProviderAsync(WorkflowRun source, string tool, CancellationToken token)
    {
        if (!await SupportsRetainedEvidenceAsync(source.Submission, token, tool == "cortex_knowledge", readOnly: tool == "cortex_read").ConfigureAwait(false))
            throw new NotSupportedException(tool == "cortex_knowledge"
                ? "retained_evidence_release_unavailable: current descriptor, write grant or ordinary knowledge consent is unavailable."
                : "retained_evidence_unavailable: the accepted/current provider or inherited grant lacks safe-copy support.");
    }

    internal async Task<object> InvokeRetainedAsync(WorkflowRun source, CerebralTaskWorkflowRequest request,
        CancellationToken token, WorkflowCommandContext? command)
    {
        Configuration.ValidateId(request.RequestId);
        RequireTaskWorkflowCommand(source, request, command);
        var coordinator = Coordinator(source.Id);
        if (source.Id != coordinator.Id) throw new UnauthorizedAccessException("Only the actual owning Coordinator controls evidence copies.");
        var input = request.RetainedEvidence ?? throw new ArgumentException("Explicit retained-evidence input is required.");
        if (input.CopyRequestIds is not null) throw new ArgumentException("Copy selection is a submission input only.");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var requestHash = Hash(CerebralJson.Element(request));
            if (state.Get<Operation>(Operations, request.RequestId) is { } prior)
            {
                if (prior.SourceRunId != source.Id || prior.PayloadHash != requestHash)
                    throw new UnauthorizedAccessException("This request ID already belongs to another immutable operation.");
                if (prior.State == "confirmed" && prior.EvidenceReceipt is { } cached && prior.Retained is { } cachedIntent)
                { RequireRetainedOwner(source, cachedIntent); return cached; }
                throw new TaskWorkflowRecoveryException("The original operation remains uncertain; no capture or release was replayed.");
            }
            if (request.Action == "retainJobEvidence")
            {
                if (input.OperationRequestId is not null) throw new ArgumentException("Capture cannot reference a previous copy operation.");
                var target = host.Store.Get(request.TargetRunId ?? throw new ArgumentException("An exact source run is required."));
                var task = request.Task ?? throw new ArgumentException("An exact task is required.");
                var originalTask = target.Submission.AgentTaskBinding?.FullTask ??
                    throw new UnauthorizedAccessException("The original immutable worker task binding is required.");
                var lateAudit = task != originalTask;
                var binding = RequireAssignment(coordinator, target, task, submitted: lateAudit);
                if (lateAudit && (binding.Aggregate || task.Revision <= originalTask.Revision ||
                    binding.SubmittedTask is null || task.Revision < binding.SubmittedTask.Revision ||
                    !target.IsTerminal || target.Status != WorkflowStatus.Completed || target.Effect?.State == WorkflowEffectState.Unknown))
                    throw new UnauthorizedAccessException("A later audit capture requires the original submitted terminal attempt; it cannot rebind work.");
                if (request.ExpectedTargetRunRevision != target.Revision)
                    throw new UnauthorizedAccessException("The source run revision changed.");
                var job = SourceJobs(target).SingleOrDefault(item => item.Candidate.EffectId == input.EffectId) ??
                    throw new UnauthorizedAccessException("The requested actual saved source job is unavailable.");
                await RequireRetainedProviderAsync(source, "cortex_task", token).ConfigureAwait(false);
                var full = await FullAsync(source, task, token).ConfigureAwait(false);
                RequireProject(coordinator, full);
                if (full.AttemptId != binding.Binding.AttemptId || full.ParticipantTaskId != target.Submission.ConversationId)
                    throw new UnauthorizedAccessException("The exact current task attempt changed before capture.");
                if (lateAudit)
                {
                    // A current-head CAS is still enforced by the producer. This exact read
                    // additionally proves the same original submission, never a reopened/reused attempt.
                    VerifyReviewEvidence(target, binding, full, [], accepting: false);
                }
                var selector = new CerebralJobEvidenceSelector(job.Candidate.JobId, job.Candidate.RequestId);
                var evidenceId = "copy-" + Hash(CerebralJson.Element(new { source.Id, request.RequestId }));
                var payload = CerebralJson.Element(new { @namespace = task.Namespace, action = "retainJobEvidence",
                    taskId = task.RecordId, expectedRevision = task.Revision,
                    participantTaskId = coordinator.Submission.ConversationId, attemptId = binding.Binding.AttemptId,
                    idempotencyKey = "cerebral-copy-" + request.RequestId, evidenceId, jobEvidenceSelector = selector,
                    reason = RequiredNote(request.Note), maxUtf8Bytes = 16 * 1024 }).Clone();
                var member = host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!;
                var intent = new RetainedIntent(member.MainConversationId, coordinator.Submission.ConversationId,
                    coordinator.Submission.ProjectId!, binding.Binding.ProviderFingerprint, request.RequestId,
                    target.Id, target.Revision, job.Candidate.EffectId, job.CommandHash, job.ResultHash, task,
                    binding.Binding.AttemptId, target.Submission.ConversationId, evidenceId, selector, payload,
                    AuditSubmission: lateAudit ? binding.SubmittedTask : null,
                    AuditProofSha256: lateAudit ? binding.SubmittedRunHash : null);
                state.Put(Operations, request.RequestId, new Operation(source.Id, requestHash, "attempting", Retained: intent));
                return await PerformRetainedAsync(source, request, intent, payload, "cortex_task",
                    CortexTaskWorkflowPurpose.Task, token).ConfigureAwait(false);
            }
            var originalId = input.OperationRequestId ?? throw new ArgumentException("The original copy operation ID is required.");
            Configuration.ValidateId(originalId);
            var original = state.Get<Operation>(Operations, originalId);
            var retained = original?.Retained ?? throw new UnauthorizedAccessException("The original immutable copy intent is unavailable.");
            RequireRetainedOwner(source, retained);
            if (request.Task != retained.Task || input.EffectId is not null ||
                request.TargetRunId != retained.SourceRunId || request.ExpectedTargetRunRevision != retained.SourceRunRevision)
                throw new UnauthorizedAccessException("The explicit copy operation does not match its original source/task/revision.");
            RequiredNote(request.Note);
            var releasing = request.Action == "releaseJobEvidence";
            if (!releasing && request.Action != "reconcileRetainedEvidence") throw new ArgumentException("Unsupported copy operation.");
            JsonElement args;
            if (releasing)
            {
                if (original.State != "confirmed" || original.EvidenceReceipt?.RetainedEvidence is not { Record: { Revision: 1 } copy })
                    throw new TaskWorkflowRecoveryException("Release requires a confirmed exact capture; pure-read uncertainty first.");
                await RequireRetainedProviderAsync(source, "cortex_knowledge", token).ConfigureAwait(false);
                args = CerebralJson.Element(new { @namespace = copy.Namespace, action = "releaseJobEvidence",
                    recordId = copy.RecordId, expectedRevision = 1, idempotencyKey = "cerebral-release-" + request.RequestId,
                    provenance = new { source = "agent", sourceId = source.Id, evidence = RequiredNote(request.Note) }, maxUtf8Bytes = 16 * 1024 });
            }
            else
            {
                await RequireRetainedProviderAsync(source, "cortex_read", token).ConfigureAwait(false);
                args = CerebralJson.Element(new { @namespace = retained.Task.Namespace, recordType = "knowledge",
                    recordId = retained.EvidenceId, revision = 1, maxUtf8Bytes = 16 * 1024 });
            }
            state.Put(Operations, request.RequestId, new Operation(source.Id, requestHash, "attempting", Retained: retained));
            return await PerformRetainedAsync(source, request, retained, args, releasing ? "cortex_knowledge" : "cortex_read",
                releasing ? CortexTaskWorkflowPurpose.RetainedCopyRelease : CortexTaskWorkflowPurpose.RetainedCopyRead,
                token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task<CerebralRetainedEvidenceReceipt> PerformRetainedAsync(WorkflowRun source,
        CerebralTaskWorkflowRequest request, RetainedIntent intent, JsonElement payload, string tool,
        CortexTaskWorkflowPurpose purpose, CancellationToken token)
    {
        var pending = state.Get<Operation>(Operations, request.RequestId)!;
        try
        {
            var body = await CallAsync(source, tool, payload, token,
                retainedDispatch: new(intent, request.RequestId, purpose, payload)).ConfigureAwait(false);
            CerebralRetainedEvidenceAck? ack = null;
            CerebralRetainedEvidenceRelease? release = null;
            if (purpose == CortexTaskWorkflowPurpose.RetainedCopyRelease)
            {
                release = CortexOperationPolicy.ValidateRetainedRelease(body.GetProperty("retainedEvidenceRelease"), intent.Task.Namespace);
                if (release.Capture.RecordId != intent.EvidenceId)
                    throw new InvalidDataException("The release receipt belongs to another immutable capture.");
            }
            else
            {
                ack = purpose == CortexTaskWorkflowPurpose.RetainedCopyRead
                    ? CortexOperationPolicy.ValidateRetainedRead(body, payload)
                    : CortexOperationPolicy.ValidateRetainedEvidenceAck(body.GetProperty("retainedEvidence"), intent.Task.Namespace);
                VerifyCopyLink(intent, ack);
                if (purpose == CortexTaskWorkflowPurpose.RetainedCopyRead)
                {
                    var record = body.GetProperty("record");
                    if (record.GetProperty("namespace").GetString() != intent.Task.Namespace ||
                        record.GetProperty("recordId").GetString() != intent.EvidenceId ||
                        record.GetProperty("revision").GetInt64() != 1)
                        throw new InvalidDataException("Pure reconciliation did not read the exact immutable capture.");
                }
            }
            var confirmed = release is not null || ack is { Verification: "copy_verified", Record: not null };
            var receipt = new CerebralRetainedEvidenceReceipt(source.Id, request.RequestId, intent.OperationRequestId,
                confirmed ? purpose == CortexTaskWorkflowPurpose.RetainedCopyRelease ? "released" : "copyVerified" : "copyUnverified",
                intent.Task, intent.AttemptId, intent.SourceRunId, intent.SourceRunRevision, intent.EffectId, ack, release,
                OriginalAcknowledgmentEstablished: purpose == CortexTaskWorkflowPurpose.Task && confirmed,
                RuntimeEffectResolved: false);
            state.Put(Operations, request.RequestId, pending with { State = confirmed ? "confirmed" : "recovery", EvidenceReceipt = receipt });
            return receipt;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            state.Put(Operations, request.RequestId, pending with { State = "recovery" });
            throw new TaskWorkflowRecoveryException("Copy outcome remains inspectable; no export, release or native effect was replayed. " + error.GetType().Name);
        }
    }

    private static void VerifyCopyLink(RetainedIntent intent, CerebralRetainedEvidenceAck ack)
    {
        if (ack.EvidenceId != intent.EvidenceId || ack.Record is { } record &&
                (record.RecordId != intent.EvidenceId || record.Revision != 1) ||
            ack.Link.Task != intent.Task || ack.Link.ProjectId != intent.ProjectId ||
            ack.Link.AttemptId != intent.AttemptId || ack.Link.ParticipantTaskId != intent.WorkerConversationId ||
            ack.Link.CoordinatorTaskId != intent.CoordinatorConversationId ||
            !JsonElement.DeepEquals(CerebralJson.Element(ack.Selector), CerebralJson.Element(intent.Selector)))
            throw new UnauthorizedAccessException("The retained copy does not match its immutable actual source/task/attempt.");
        // Unknown sequence/incarnation remain unknown in the original intent. The exporter
        // may newly observe them in Facts; that does not rewrite original source authority.
    }

    internal CerebralRetainedEvidenceReceipt InspectRetained(CerebralRetainedEvidenceReadRequest request)
    {
        var source = Coordinator(request.CoordinatorRunId);
        var op = state.Get<Operation>(Operations, request.OperationRequestId) ??
            throw new ArgumentException("The retained operation is unavailable.");
        var intent = op.Retained ?? throw new ArgumentException("This is not a retained-evidence operation.");
        RequireRetainedOwner(source, intent);
        return op.EvidenceReceipt ?? new(source.Id, request.OperationRequestId, intent.OperationRequestId,
            op.State, intent.Task, intent.AttemptId, intent.SourceRunId, intent.SourceRunRevision, intent.EffectId,
            null, null, false, false);
    }
    private async Task<IReadOnlyList<CerebralTaskEvidence>> ResolveCopiesAsync(WorkflowRun coordinator,
        WorkflowRun target, CerebralTaskCoordinate task, string attemptId, IReadOnlyList<string>? ids, CancellationToken token)
    {
        if (ids is null) return [];
        if (ids.Count > 15 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            throw new ArgumentException("Select at most fifteen distinct confirmed copy-operation IDs.");
        var evidence = new List<CerebralTaskEvidence>();
        foreach (var id in ids)
        {
            Configuration.ValidateId(id);
            var saved = state.Get<Operation>(Operations, id);
            var intent = saved?.Retained ?? throw new UnauthorizedAccessException("The selected copy intent is unavailable.");
            RequireRetainedOwner(coordinator, intent);
            if (saved!.State != "confirmed" || saved.EvidenceReceipt?.RetainedEvidence is not
                    { Verification: "copy_verified", Record: { Revision: 1 }, ProjectionSha256: not null } confirmed ||
                intent.SourceRunId != target.Id || intent.SourceRunRevision != target.Revision ||
                intent.Task != task || intent.AttemptId != attemptId)
                throw new UnauthorizedAccessException("A selected copy is unverified or belongs to another exact terminal task attempt.");
            await RequireRetainedProviderAsync(coordinator, "cortex_read", token).ConfigureAwait(false);
            var payload = CerebralJson.Element(new { @namespace = intent.Task.Namespace, recordType = "knowledge",
                recordId = intent.EvidenceId, revision = 1, maxUtf8Bytes = 16 * 1024 });
            var reply = await CallAsync(coordinator, "cortex_read", payload, token,
                retainedDispatch: new(intent, id, CortexTaskWorkflowPurpose.RetainedCopyRead, payload)).ConfigureAwait(false);
            var actual = CortexOperationPolicy.ValidateRetainedRead(reply, payload);
            VerifyCopyLink(intent, actual);
            if (actual.Verification != "copy_verified" || actual.Record != confirmed.Record ||
                actual.ProjectionSha256 != confirmed.ProjectionSha256)
                throw new UnauthorizedAccessException("The exact selected safe-copy readback is unavailable or changed.");
            evidence.Add(new(id, task, attemptId, "cortex.retained-job-evidence",
                "Exact retained safe-copy fidelity only; original local runtime/command proof remains mandatory.",
                "available", ReceiptId: intent.EffectId, JobId: intent.Selector.Jid,
                Sha256: actual.ProjectionSha256, Pinned: true, RetainedCopy: actual.Record));
        }
        return evidence;
    }

    private void VerifySubmittedCopy(WorkflowRun target, Assignment assignment, CerebralTaskEvidence evidence)
    {
        var op = state.Get<Operation>(Operations, evidence.EvidenceId);
        var intent = op?.Retained;
        if (intent is null || op!.State != "confirmed" || op.EvidenceReceipt?.RetainedEvidence is not
                { Verification: "copy_verified", Record: { Revision: 1 }, Facts: { } facts } ack ||
            assignment.SubmittedCopyRequestIds?.Contains(evidence.EvidenceId, StringComparer.Ordinal) != true ||
            intent.SourceRunId != target.Id || intent.SourceRunRevision != target.Revision ||
            intent.Task != evidence.Task || intent.AttemptId != evidence.AttemptId ||
            evidence.RetainedCopy != ack.Record || evidence.Sha256 != ack.ProjectionSha256 ||
            evidence.ReceiptId != intent.EffectId || evidence.JobId != intent.Selector.Jid ||
            evidence.Location is not null || evidence.Availability != "available" || !evidence.Pinned)
            throw new UnauthorizedAccessException("The submitted safe copy is not the exact selected immutable host observation.");
        VerifyCopyLink(intent, ack);
        var source = SourceJobs(target).Single(item => item.Candidate.EffectId == intent.EffectId);
        var actual = host.Store.GetEffectResult(target.Id, intent.EffectId);
        var tool = CerebralJson.Read<WorkerWorkflowEffects.ToolData>(actual.Data!.Value);
        if (source.CommandHash != intent.CommandHash || source.ResultHash != intent.ResultHash ||
            actual.State != WorkflowEffectState.Succeeded ||
            tool.Evidence is not { Outcome: ToolExecutionOutcome.Succeeded } outcome || outcome.Partial == true ||
            facts.SourceState != "available" || facts.Ok != true || facts.State != "done" ||
            facts.Partial != false || facts.OutcomeUncertainty != "not_declared")
            throw new UnauthorizedAccessException("Safe-copy fidelity cannot give successful-execution credit to missing, pruned, partial or unknown source work.");
    }

    private static IReadOnlyList<CerebralTaskEvidence> ReadEvidence(JsonElement raw, string ns)
    {
        if (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() > 16)
            throw new InvalidDataException("The exact submission evidence exceeds its bound.");
        foreach (var item in raw.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                item.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != item.EnumerateObject().Count())
                throw new InvalidDataException("Submission evidence has ambiguous fields.");
            var copy = item.TryGetProperty("retainedCopy", out var value) && value.ValueKind != JsonValueKind.Null;
            if (Optional(item, "source") == "cortex.retained-job-evidence")
            {
                if (!copy || value.ValueKind != JsonValueKind.Object ||
                    value.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != value.EnumerateObject().Count() ||
                    value.EnumerateObject().Count() != 4 || value.GetProperty("namespace").GetString() != ns ||
                    value.GetProperty("recordType").GetString() != "knowledge" ||
                    value.GetProperty("revision").GetInt64() != 1)
                    throw new InvalidDataException("Retained evidence requires an exact unambiguous same-namespace capture1.");
                Configuration.ValidateId(value.GetProperty("recordId").GetString()!);
            }
            else if (copy) throw new InvalidDataException("Only the separate retained-copy evidence variant may name a copy.");
        }
        // Raw field checks and DTO binding must agree on casing; Web defaults would accept Source/RetainedCopy aliases.
        return raw.Deserialize<CerebralTaskEvidence[]>(new JsonSerializerOptions(CerebralJson.Options)
            { PropertyNameCaseInsensitive = false }) ?? throw new InvalidDataException("Submission evidence is absent.");
    }

}
