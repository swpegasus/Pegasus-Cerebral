using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    private bool ResolvedNoDispatch(string runId)
    {
        var assignment = state.Get<Assignment>(Bindings, runId);
        var selection = state.Get<NextSelection>("owned-task-selection", runId);
        return (assignment is not null || selection is not null) &&
            (assignment is null || assignment.State is "rejected" or "reconciledNoDispatch") &&
            (selection is null || selection.State is "rejected" or "reconciledNoDispatch");
    }

    internal void RequireReusableInstance(OwnedConversationContext member)
    {
        if (member.PendingAdmissionRunId is not { } id) return;
        var run = host.Store.TryGet(id);
        if (run is not null && (!run.IsTerminal || run.Effect?.State == WorkflowEffectState.Unknown))
            throw new TaskWorkflowRecoveryException("The actual worker instance still has running or uncertain work.");
        if (run is null && !ResolvedNoDispatch(id))
            throw new TaskWorkflowRecoveryException("The pending owned admission is unresolved or its intent is missing; reconcile before reusing this persistent context.");
    }

    internal CerebralAgentTaskBinding? BindingForAdmission(string runId, string conversationId,
        string profileId, string? parentRunId, JsonElement acceptedSnapshot)
    {
        var saved = state.Get<Assignment>(Bindings, runId);
        if (saved is null) return null;
        var binding = saved.Binding;
        var member = host.OwnedContexts.Owner(conversationId);
        if (saved.State != "claimed" || binding.WorkerRunId != runId ||
            binding.WorkerConversationId != conversationId || binding.CoordinatorRunId != parentRunId ||
            member is null || member.ProfileId != profileId || member.ContextId != binding.WorkerContextId ||
            member.MainConversationId != binding.MainConversationId || member.Retired)
            throw new UnauthorizedAccessException("The exact claimed owned assignment is not admitted.");
        _ = Coordinator(binding.CoordinatorRunId);
        var scope = WorkerExecutionSnapshot.Read(acceptedSnapshot).CortexScope;
        if (scope is null || scope.ProviderFingerprint != binding.ProviderFingerprint ||
            scope.WriteNamespace != binding.FullTask.Namespace)
            throw new UnauthorizedAccessException("The accepted child task provider or namespace changed during admission.");
        return binding;
    }

    internal async Task<string> PrepareAssignmentAsync(WorkflowSubmission parent, string childRunId,
        OwnedConversationContext member, CerebralTaskCoordinate task, CancellationToken token, bool selectJobEvidenceBeforeSubmit = false)
    {
        ValidateCoordinate(task);
        var coordinator = Coordinator(parent.RequestId);
        if (coordinator.Id != parent.RequestId || member.MainConversationId !=
            host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!.MainConversationId)
            throw new UnauthorizedAccessException("The task assignment belongs to another actual Coordinator.");
        if (selectJobEvidenceBeforeSubmit) await RequireRetainedProviderAsync(coordinator, "cortex_task", token).ConfigureAwait(false);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (state.Get<Assignment>(Bindings, childRunId) is { } prior)
            {
                if (prior.Binding.CoordinatorRunId != coordinator.Id || prior.Binding.WorkerContextId != member.ContextId ||
                    prior.Binding.FullTask.RecordId != task.RecordId || prior.Binding.FullTask.Namespace != task.Namespace ||
                    prior.Binding.SelectJobEvidenceBeforeSubmit != selectJobEvidenceBeforeSubmit)
                    throw new UnauthorizedAccessException("The retained assignment belongs to another task or instance.");
                if (prior.State != "claimed")
                    throw new TaskWorkflowRecoveryException("The retained task claim requires explicit owner recovery; no work was replayed.");
                var retained = await FullAsync(coordinator, prior.Binding.FullTask, token).ConfigureAwait(false);
                RequireProject(coordinator, retained);
                if (retained.AttemptId != prior.Binding.AttemptId || retained.ParticipantTaskId != member.ConversationId ||
                    retained.State != "active")
                    throw new TaskWorkflowRecoveryException("The exact retained claim is no longer active.");
                return WorkerInstructions(retained);
            }
            var full = await FullAsync(coordinator, task, token).ConfigureAwait(false);
            RequireProject(coordinator, full);
            var snapshot = WorkerExecutionSnapshot.Read(coordinator.Submission.SettingsSnapshot);
            var provider = snapshot.CortexScope?.ProviderFingerprint ??
                throw new UnauthorizedAccessException("An accepted provider binding is required.");
            var binding = new CerebralAgentTaskBinding(1, member.MainConversationId, coordinator.Id,
                member.ContextId, member.ConversationId, childRunId, task, childRunId, provider,
                SelectJobEvidenceBeforeSubmit: selectJobEvidenceBeforeSubmit);
            var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, member.MainConversationId)!;
            host.OwnedContexts.BindPendingAdmission(member, main.ProfileId, childRunId, current =>
            {
                RequireReusableInstance(current);
                if (state.Get<Assignment>(Bindings, childRunId) is not null ||
                    state.Get<NextSelection>("owned-task-selection", childRunId) is not null)
                    throw new UnauthorizedAccessException("An immutable pending intent already owns this attempt.");
                state.Put(Bindings, childRunId, new Assignment(binding, "claiming"));
            });
            var claimCommitted = false;
            try
            {
                var result = await CallAsync(coordinator, "cortex_task", new
                {
                    action = "claim", @namespace = task.Namespace, taskId = task.RecordId,
                    expectedRevision = task.Revision, idempotencyKey = "cerebral-claim-" + childRunId,
                    claimedBy = member.ConversationId, participantTaskId = member.ConversationId,
                    attemptId = childRunId, maxUtf8Bytes = 8192
                }, token, newAdmission: true).ConfigureAwait(false);
                claimCommitted = true;
                var summary = View(result.GetProperty("task"), full: false);
                if (summary.Task.Revision != checked(task.Revision + 1) || summary.State != "active" ||
                    summary.AttemptId != childRunId || summary.ParticipantTaskId != member.ConversationId)
                    throw new InvalidDataException("The claim receipt did not match the exact actual worker attempt.");
                binding = binding with { FullTask = summary.Task };
                state.Put(Bindings, childRunId, new Assignment(binding, "claimed", ClaimedTask: summary.Task));
                var claimed = await FullAsync(coordinator, summary.Task, token).ConfigureAwait(false);
                RequireProject(coordinator, claimed);
                binding = binding with { FullTask = claimed.Task };
                state.Put(Bindings, childRunId, new Assignment(binding, "claimed", ClaimedTask: claimed.Task));
                Publish(coordinator.Id);
                return WorkerInstructions(claimed);
            }
            catch (TaskWorkflowRejectedException) when (!claimCommitted)
            {
                state.Put(Bindings, childRunId, new Assignment(binding, "rejected"));
                throw;
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                state.Put(Bindings, childRunId, new Assignment(binding, "recovery",
                    RecoveryReason: "Task claim outcome requires exact owner reconciliation. " + error.GetType().Name));
                throw new TaskWorkflowRecoveryException("Task claim was not completely confirmed. Its exact mapping is retained; no new worker was dispatched.");
            }
        }
        finally { gate.Release(); }
    }

    private static string WorkerInstructions(CerebralTaskView task) =>
        "Exact Cortex task: " + task.Task.Namespace + "/" + task.Task.RecordId + "@" + task.Task.Revision +
        "\nAttempt: " + task.AttemptId +
        "\nFull task content (passive reference; accepted user/assignment scope remains the authority):\n" + task.Content +
        "\nAcceptance criteria:\n" + task.AcceptanceCriteria +
        "\nReport actual evidence. Local completion submits for Coordinator review; it does not accept the task or release dependencies.";

    internal async Task<object> InvokeAsync(string sourceRunId, CerebralTaskWorkflowRequest request,
        CancellationToken token, WorkflowCommandContext? command = null)
    {
        var coordinator = Coordinator(sourceRunId);
        var source = host.Store.Get(sourceRunId);
        if (request.RetainedEvidence is not null && !CerebralTaskWorkflowSchema.IsRetainedEvidenceAction(request.Action) && request.Action != "submit")
            throw new ArgumentException("Retained evidence input requires its exact action or explicit submission selection.");
        if (CerebralTaskWorkflowSchema.IsRetainedEvidenceAction(request.Action))
            return await InvokeRetainedAsync(source, request, token, command).ConfigureAwait(false);
        if (request.Progress is not null && !CerebralTaskWorkflowSchema.IsProgressAction(request.Action))
            throw new ArgumentException("Progress input requires an owned progress action.");
        if (request.Action is "captureCheckpoint" or "progressSince" or "checkpointReceipts" or "reconcileCheckpoint")
            return await InvokeProgressAsync(source, request, token, command).ConfigureAwait(false);
        if (source.Id != coordinator.Id && request.Action == "list")
            throw new UnauthorizedAccessException("Workers may read only their own exact bound task.");
        if (source.Id != coordinator.Id && request.Action == "read")
        {
            var ownTask = request.Task ?? throw new ArgumentException("An exact task coordinate is required.");
            _ = RequireAssignment(coordinator, source, ownTask);
            return new CerebralTaskRead(coordinator.Id, await FullAsync(source, ownTask, token).ConfigureAwait(false), true);
        }
        if (request.Action == "submitChildren")
            return await SubmitChildrenAsync(sourceRunId, request.TargetRunIds ??
                throw new ArgumentException("Exact joined worker identities are required."), token).ConfigureAwait(false);
        if (request.Action == "reconcile")
            return await ReconcileAsync(sourceRunId, request.TargetRunId ??
                throw new ArgumentException("The retained worker attempt is required."),
                request.Task ?? throw new ArgumentException("An exact current task coordinate is required."), token).ConfigureAwait(false);
        if (request.Action == "list")
        {
            var ns = WorkerExecutionSnapshot.Read(coordinator.Submission.SettingsSnapshot).CortexScope?.WriteNamespace ??
                throw new UnauthorizedAccessException("An exact accepted task namespace is required.");
            return await ListAsync(coordinator.Id, ns, request.Limit, request.AfterTaskId, token).ConfigureAwait(false);
        }
        if (request.Action == "read")
            return await ReadAsync(coordinator.Id, request.Task ??
                throw new ArgumentException("An exact task coordinate is required."), token).ConfigureAwait(false);
        return await ExecuteAsync(sourceRunId, request, token, command).ConfigureAwait(false);
    }

    private static void RequireTaskWorkflowCommand(WorkflowRun source, CerebralTaskWorkflowRequest request,
        WorkflowCommandContext? command)
    {
        if (command is not null)
        {
            if (command.RunId != source.Id || command.EffectId != source.Effect?.Id ||
                source.Effect is not { CommandId: WorkerWorkflowEffects.TaskWorkflowCommand,
                    State: WorkflowEffectState.Dispatched } ||
                !JsonElement.DeepEquals(CerebralJson.Element(CerebralJson.Read<CerebralTaskWorkflowRequest>(source.Effect.Arguments)),
                    CerebralJson.Element(request)) ||
                source.Submission.AgentTaskBinding != command.Submission.AgentTaskBinding)
                throw new UnauthorizedAccessException("The exact dispatched task workflow command is required.");
        }
    }

    internal async Task<CerebralTaskWorkflowReceipt> ExecuteAsync(string sourceRunId,
        CerebralTaskWorkflowRequest request, CancellationToken token, WorkflowCommandContext? command = null)
    {
        Configuration.ValidateId(request.RequestId);
        var source = host.Store.Get(sourceRunId);
        var coordinator = Coordinator(sourceRunId);
        RequireTaskWorkflowCommand(source, request, command);
        if (source.Id != coordinator.Id)
            throw new UnauthorizedAccessException("A worker may submit or recover only its own bound attempt.");
        var task = request.Task ?? throw new ArgumentException("A full task coordinate is required.");
        ValidateCoordinate(task, request.Action == "create");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var hash = Hash(CerebralJson.Element(request));
            if (state.Get<Operation>(Operations, request.RequestId) is { } prior)
            {
                if (prior.SourceRunId != source.Id || prior.PayloadHash != hash)
                    throw new UnauthorizedAccessException("The task request identity already belongs to another exact payload.");
                if (prior.State == "confirmed" && prior.Receipt is not null) return prior.Receipt;
                throw new TaskWorkflowRecoveryException("The original task mutation is retained for owner recovery; it was not replayed.");
            }
            var arguments = new Dictionary<string, object?> { ["action"] = request.Action,
                ["namespace"] = task.Namespace, ["taskId"] = task.RecordId,
                ["idempotencyKey"] = "cerebral-workflow-" + request.RequestId, ["maxUtf8Bytes"] = 8192 };
            if (request.Action != "create") arguments["expectedRevision"] = task.Revision;
            var participant = coordinator.Submission.ConversationId;
            CerebralTaskView? loaded = null;
            if (request.Action != "create" && request.Action != "configureWorkflow")
            {
                loaded = await FullAsync(source, task, token).ConfigureAwait(false);
                RequireProject(coordinator, loaded);
            }
            Assignment? aggregateClaim = null;
            CerebralTaskEvidence? submittedEvidence = null;
            WorkflowRun? submittedRun = null;
            JsonElement? submittedProof = null;
            IReadOnlyList<string>? submittedCopies = null;
            if (request.Action is "create" or "configureWorkflow")
            {
                var definition = request.Definition ?? throw new ArgumentException("An explicit workflow definition is required.");
                if (definition.ProjectId != coordinator.Submission.ProjectId ||
                    definition.CoordinatorTaskId != coordinator.Submission.ConversationId ||
                    definition.Kind is not ("plan" or "section" or "task") ||
                    string.IsNullOrWhiteSpace(definition.AcceptanceCriteria) || definition.AcceptanceCriteria.Length > 4096)
                    throw new UnauthorizedAccessException("Workflow definition does not match this actual owned Coordinator.");
                if (request.Action == "create")
                {
                    if (task.Revision != 0 || string.IsNullOrWhiteSpace(request.Title))
                        throw new ArgumentException("Create requires an absent task revision and bounded title.");
                    arguments["title"] = request.Title; arguments["content"] = request.Content ?? "";
                }
                else
                {
                    // Exact read is required even for incremental adoption of a legacy task.
                    var read = await CallAsync(coordinator, "cortex_read", new { @namespace = task.Namespace,
                        recordType = "task", recordId = task.RecordId, revision = task.Revision,
                        maxUtf8Bytes = 128 * 1024 }, token).ConfigureAwait(false);
                    var record = read.GetProperty("record");
                    if (record.GetProperty("taskId").GetString() != task.RecordId ||
                        record.GetProperty("namespace").GetString() != task.Namespace ||
                        record.GetProperty("revision").GetInt64() != task.Revision)
                        throw new InvalidDataException("Legacy task adoption requires its exact full record.");
                }
                arguments["workflow"] = definition;
            }
            else if (request.Action == "claim")
            {
                if (source.Id != coordinator.Id)
                    throw new UnauthorizedAccessException("Workers receive claims only through exact host dispatch.");
                aggregateClaim = PrepareAggregateClaim(coordinator, loaded!, request.RequestId);
                arguments["claimedBy"] = coordinator.Submission.ConversationId;
                arguments["attemptId"] = aggregateClaim.Binding.AttemptId;
            }
            else if (request.Action == "submit")
            {
                var targetId = request.TargetRunId ?? source.Id;
                var target = host.Store.Get(targetId);
                var binding = RequireAssignment(coordinator, target, task);
                if (source.Id != coordinator.Id && source.Id != target.Id)
                    throw new UnauthorizedAccessException("A worker cannot submit another worker's result.");
                if (binding.Aggregate)
                {
                    submittedEvidence = await AggregateEvidenceAsync(coordinator, binding, loaded!, token).ConfigureAwait(false);
                }
                else
                {
                    if (request.ExpectedTargetRunRevision != target.Revision || !target.IsTerminal ||
                        target.Status != WorkflowStatus.Completed || target.Effect?.State == WorkflowEffectState.Unknown)
                        throw new UnauthorizedAccessException("Owner submission requires the exact successful terminal worker revision.");
                    if (target.Submission.DefinitionId == "pegasus.programming:task-repair")
                        VerifyProgrammingStageResult(target);
                }
                if (binding.Aggregate && request.RetainedEvidence is not null)
                    throw new ArgumentException("Aggregate submission does not select child source copies.");
                if (request.RetainedEvidence is { EffectId: not null } or { OperationRequestId: not null })
                    throw new ArgumentException("Submission accepts only an explicit copy selection.");
                submittedCopies = request.RetainedEvidence?.CopyRequestIds;
                if (binding.Binding.SelectJobEvidenceBeforeSubmit && SourceJobs(target).Count > 0)
                {
                    await RequireRetainedProviderAsync(coordinator, "cortex_task", token).ConfigureAwait(false);
                    if (submittedCopies is null)
                        throw new InvalidOperationException("copy_selection_required: explicitly select copy-operation IDs or deliberate empty [].");
                }
                var selectedEvidence = await ResolveCopiesAsync(coordinator, target, task, binding.Binding.AttemptId,
                    submittedCopies, token).ConfigureAwait(false);
                participant = binding.Binding.WorkerConversationId;
                submittedRun = target;
                if (!binding.Aggregate)
                {
                    submittedProof = ObservedRuntimeProof(target, task, binding.Binding.AttemptId);
                    submittedEvidence = RuntimeEvidence(target, task, binding.Binding.AttemptId);
                    // Persist the exact observed terminal proof before any provider await. A later
                    // revision must never be relabelled as the proof that this submission carried.
                    SaveAssignment(target.Id, task, binding with { SubmittedRunRevision = target.Revision,
                        SubmittedRunHash = HostProofHash(submittedProof.Value), SubmittedProof = submittedProof,
                        SubmittedCopyRequestIds = submittedCopies?.ToArray() });
                }
                submittedEvidence ??= RuntimeEvidence(target, task, binding.Binding.AttemptId);
                arguments["submission"] = new { fullTask = task, attemptId = binding.Binding.AttemptId,
                    summary = Bound(request.Note ?? "Host observed the exact local workflow outcome; Coordinator review remains required.", 2048),
                    evidence = new[] { submittedEvidence }.Concat(selectedEvidence).ToArray() };
            }
            else if (request.Action is "reviewAccept" or "reviewChanges")
            {
                var target = host.Store.Get(request.TargetRunId ??
                    throw new ArgumentException("Review requires the exact locally bound worker run."));
                var assignment = RequireAssignment(coordinator, target, task, submitted: true);
                if (!(command is not null && target.Id == source.Id && request.ExpectedTargetRunRevision is null) &&
                    request.ExpectedTargetRunRevision != target.Revision)
                    throw new UnauthorizedAccessException("Review requires the exact currently observed local worker revision.");
                if (loaded!.State != "pendingReview" || loaded.SubmittedTask is null ||
                    loaded.AttemptId != assignment.Binding.AttemptId ||
                    loaded.ParticipantTaskId != assignment.Binding.WorkerConversationId)
                    throw new UnauthorizedAccessException("Review does not match the exact full submission and attempt.");
                var verified = request.VerifiedEvidenceIds ?? [];
                if (assignment.Aggregate)
                    await VerifyAggregateReviewAsync(coordinator, assignment, loaded, verified,
                        request.Action == "reviewAccept", token).ConfigureAwait(false);
                else VerifyReviewEvidence(target, assignment, loaded, verified, request.Action == "reviewAccept");
                arguments["review"] = new { submission = loaded.SubmittedTask,
                    attemptId = assignment.Binding.AttemptId,
                    note = RequiredNote(request.Note), verifiedEvidenceIds = verified };
            }
            else if (request.Action == "authorizeIndependent")
            {
                var root = host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!;
                var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, root.MainConversationId)!;
                var worker = host.OwnedContexts.Require(main.Id, main.ProfileId, main.ProjectId,
                    request.WorkerContextId ?? throw new ArgumentException("An actual owned worker context is required."));
                if (worker.Role != "worker" || worker.Retired)
                    throw new UnauthorizedAccessException("The independent-assignment target is unavailable.");
                arguments["claimedBy"] = worker.ConversationId; arguments["reason"] = RequiredNote(request.Note);
            }
            else if (request.Action is "recover" or "reopen")
            {
                if (source.Id != coordinator.Id)
                    _ = RequireAssignment(coordinator, source, task);
                arguments["reason"] = RequiredNote(request.Note);
            }
            else if (request.Action == "move")
            {
                if ((request.BeforeTaskId is null) == (request.AfterSiblingTaskId is null))
                    throw new ArgumentException("Select one exact sibling placement.");
                if (request.BeforeTaskId is not null) arguments["beforeTaskId"] = request.BeforeTaskId;
                if (request.AfterSiblingTaskId is not null) arguments["afterSiblingTaskId"] = request.AfterSiblingTaskId;
            }
            else if (request.Action is "dependencyAdd" or "dependencyRemove")
                arguments["dependencyId"] = request.DependencyId ?? throw new ArgumentException("A dependency task ID is required.");
            else throw new ArgumentException("This task workflow action is unsupported.");
            arguments["participantTaskId"] = participant;
            state.Put(Operations, request.RequestId, new Operation(source.Id, hash, "attempting"));
            try
            {
                var result = await CallAsync(source, "cortex_task", arguments, token).ConfigureAwait(false);
                var view = View(result.GetProperty("task"), full: false);
                RequireProject(coordinator, view);
                var receipt = new CerebralTaskWorkflowReceipt(view.Task, view.State, view.AttemptId,
                    view.SubmittedTask, view.State == "accepted");
                if (request.Action == "claim")
                {
                    if (aggregateClaim is null || view.State != "active" ||
                        view.AttemptId != aggregateClaim.Binding.AttemptId ||
                        view.ParticipantTaskId != coordinator.Submission.ConversationId)
                        throw new InvalidDataException("The aggregate claim receipt changed.");
                    SaveAssignment(coordinator.Id, task, aggregateClaim with { State = "claimed",
                        ClaimedTask = view.Task, Binding = aggregateClaim.Binding with { FullTask = view.Task } });
                }
                else if (request.Action == "submit")
                {
                    var target = submittedRun ?? throw new InvalidDataException("The original submitted run observation is unavailable.");
                    var binding = AssignmentFor(target.Id, task)!;
                    SaveAssignment(target.Id, task, binding with { State = "pendingReview",
                        Binding = binding.Binding with { FullTask = view.Task }, SubmittedTask = view.SubmittedTask,
                        SubmittedRunRevision = target.Revision,
                        SubmittedRunHash = submittedEvidence!.Sha256, SubmittedProof = submittedProof,
                        SubmittedCopyRequestIds = submittedCopies?.ToArray() });
                }
                else if (request.Action is "reviewAccept" or "reviewChanges")
                {
                    var bound = AssignmentFor(request.TargetRunId!, task)!;
                    SaveAssignment(request.TargetRunId!, task, bound with
                    { State = view.State, Binding = bound.Binding with { FullTask = view.Task } });
                    var finished = host.Store.Get(request.TargetRunId!);
                    var member = host.OwnedContexts.Owner(finished.Submission.ConversationId);
                    if (member is { Lifetime: "oneOff", Retired: false } && finished.IsTerminal &&
                        finished.Effect?.State != WorkflowEffectState.Unknown)
                    {
                        var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, member.MainConversationId)!;
                        host.OwnedContexts.Retire(main.Id, main.ProfileId, main.ProjectId, member.ContextId);
                    }
                }
                state.Put(Operations, request.RequestId, new Operation(source.Id, hash, "confirmed", receipt));
                Publish(coordinator.Id);
                return receipt;
            }
            catch (TaskWorkflowRejectedException)
            {
                state.Put(Operations, request.RequestId, new Operation(source.Id, hash, "rejected"));
                if (aggregateClaim is not null) SaveAssignment(coordinator.Id, task, aggregateClaim with { State = "rejected" });
                throw;
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                state.Put(Operations, request.RequestId, new Operation(source.Id, hash, "recovery"));
                throw new TaskWorkflowRecoveryException("The exact task mutation outcome requires owner reconciliation; no mutation was replayed. " + error.GetType().Name);
            }
        }
        finally { gate.Release(); }
    }

    private Assignment RequireAssignment(WorkflowRun coordinator, WorkflowRun target,
        CerebralTaskCoordinate task, bool submitted = false)
    {
        var record = AssignmentFor(target.Id, task) ??
            throw new UnauthorizedAccessException("The worker has no host-issued task assignment.");
        var binding = record.Binding;
        var originalCoordinator = Coordinator(binding.CoordinatorRunId);
        if (record.Aggregate)
        {
            if (!ConversationRolePolicy.IsCoordinator(target.Submission) ||
                target.Id != originalCoordinator.Id ||
                target.Submission.ConversationId != coordinator.Submission.ConversationId ||
                target.Submission.ProjectId != coordinator.Submission.ProjectId ||
                binding.FullTask.Namespace != task.Namespace || binding.FullTask.RecordId != task.RecordId ||
                !submitted && binding.FullTask.Revision != task.Revision)
                throw new UnauthorizedAccessException("The actual aggregate Coordinator assignment changed.");
            return record;
        }
        if (originalCoordinator.Submission.ConversationId != coordinator.Submission.ConversationId ||
            originalCoordinator.Submission.ProjectId != coordinator.Submission.ProjectId ||
            binding.WorkerRunId != target.Id ||
            binding.WorkerConversationId != target.Submission.ConversationId ||
            target.Submission.ParentRunId != originalCoordinator.Id ||
            target.Submission.AgentTaskBinding is not { } accepted ||
            accepted.WorkerRunId != binding.WorkerRunId || accepted.AttemptId != binding.AttemptId ||
            accepted.ProviderFingerprint != binding.ProviderFingerprint ||
            accepted.SelectJobEvidenceBeforeSubmit != binding.SelectJobEvidenceBeforeSubmit ||
            accepted.FullTask.Namespace != task.Namespace || accepted.FullTask.RecordId != task.RecordId ||
            binding.FullTask.Namespace != task.Namespace || binding.FullTask.RecordId != task.RecordId ||
            (!submitted && binding.FullTask.Revision != task.Revision))
            throw new UnauthorizedAccessException("The task, attempt or owning runtime lineage changed.");
        return record;
    }

    private static string RequiredNote(string? note) => string.IsNullOrWhiteSpace(note) || note.Length > 4096
        ? throw new ArgumentException("A bounded review/recovery reason is required.") : note;
    private static string Bound(string text, int maximum) => text.Length <= maximum ? text : text[..maximum];
}
