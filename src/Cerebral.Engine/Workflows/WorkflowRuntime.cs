using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Serialization;
using Cerebral.Engine.Activation;
using Cerebral.Contracts;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Routing;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Context;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Routing;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Workflows;

/// <summary>Host-captured, opaque proof for one original Main initial receipt. The request
/// locator is data; saved Root, task and Coordinator records remain the authority.</summary>
public sealed record WorkflowInitialCancellationCapture(string CoordinateRequestId, string Stamp);

public interface IWorkflowInitialHostCancellationLink
{
    WorkflowInitialCancellationCapture? Capture(WorkflowRun originalRoot,
        WorkflowHostCommandObservation original);
    bool MatchesRoot(WorkflowRun savedRoot, WorkflowHostCommandEntry savedRootEntry,
        WorkflowInitialCancellationCapture capture);
    bool MatchesAttached(WorkflowRun savedRoot, WorkflowHostCommandEntry savedRootEntry,
        Cerebral.Contracts.Collaboration.CollaborationTask savedTask,
        WorkflowRun savedCoordinator, WorkflowInitialCancellationCapture capture);
}

/// <summary>
/// Executes one claimed workflow inside the host scheduler's slot. It owns no queue or background
/// service. Every externally observable effect has a committed identity before its handler is called.
/// </summary>
public sealed class WorkflowRuntime(WorkflowStore store, WorkflowRegistry registry,
    Func<WorkflowSubmission, IReadOnlyList<string>, bool>? capabilityCheck = null,
    Func<WorkflowSubmission, string, string?>? bindingCheck = null,
    ResponseOutputPipeline? responseOutput = null,
    Action<AttributedOutputDiagnostic>? outputDiagnostic = null,
    EngineController? engine = null, WorkflowAuditPipeline? auditPipeline = null,
    Func<WorkflowSubmission, WorkflowAuditPolicy>? auditPolicy = null)
{
    public WorkflowStore Store { get; } = store ?? throw new ArgumentNullException(nameof(store));
    public WorkflowRegistry Registry { get; } = registry ?? throw new ArgumentNullException(nameof(registry));
    /// <summary>Set only by the composing host before runtime use. Existing constructor ABI
    /// remains unchanged; absence leaves host-command admission closed.</summary>
    public IWorkflowHostCommandAdmission? HostCommandAdmission { get; init; }
    /// <summary>Host-only first-effect admission; absence closes the fresh operation path.</summary>
    public IWorkflowInitialHostCommandAdmission? InitialHostCommandAdmission { get; init; }
    /// <summary>Optional exact Main Root to attached Coordinator cancellation proof.</summary>
    public IWorkflowInitialHostCancellationLink? InitialHostCancellationLink { get; init; }
    /// <summary>Optional host review of a definition-proposed registered command.</summary>
    public IWorkflowCommandPreparationHost? CommandPreparationHost { get; init; }
    /// <summary>Optional host policy for actual registered resumable command turns.</summary>
    public IWorkflowCommandContinuationHost? CommandContinuationHost { get; init; }
    private readonly ConcurrentDictionary<string, CancellationTokenSource> hostInvocations = new(StringComparer.Ordinal);
    // The exact run captured when a resumable phase registered its token. A later signal for
    // an already-saved ancestor intent cannot cancel a different pure Resume of the same effect.
    private readonly ConcurrentDictionary<string, (CancellationTokenSource Token, WorkflowRun Baseline)>
        continuationPhases = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions EngineJson = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private readonly Func<WorkflowSubmission, IReadOnlyList<string>, bool>? admissionCapabilityCheck = capabilityCheck;
    private readonly Func<WorkflowSubmission, string, string?>? admissionBindingCheck = bindingCheck;
    private readonly ResponseOutputPipeline? admissionResponseOutput = responseOutput;
    private readonly Action<AttributedOutputDiagnostic>? admissionOutputDiagnostic = outputDiagnostic;
    private readonly EngineController? admissionEngine = engine;
    private readonly WorkflowAuditPipeline? admissionAudit = auditPipeline;
    private readonly Func<WorkflowSubmission, WorkflowAuditPolicy>? admissionAuditPolicy = auditPolicy;
    // A per-operation view carries an explicit bound store; dictionaries still identify the
    // original runtime's live invocations. No mutable per-runtime/AsyncLocal admission slot.
    private WorkflowRuntime(WorkflowRuntime source, WorkflowAdmissionContext context)
        : this(source.Store.ForAdmission(context), source.Registry, source.admissionCapabilityCheck,
            source.admissionBindingCheck, source.admissionResponseOutput, source.admissionOutputDiagnostic,
            source.admissionEngine, source.admissionAudit, source.admissionAuditPolicy)
    {
        HostCommandAdmission = source.HostCommandAdmission; InitialHostCommandAdmission = source.InitialHostCommandAdmission;
        InitialHostCancellationLink = source.InitialHostCancellationLink; CommandPreparationHost = source.CommandPreparationHost;
        CommandContinuationHost = source.CommandContinuationHost;
        hostInvocations = source.hostInvocations; continuationPhases = source.continuationPhases;
    }
    public Task<WorkflowAdmissionResult<WorkflowRun>> RunAdmittedAsync(string id, CancellationToken cancellationToken = default) =>
        Store.Admission.ExecuteAsync(Store.AdmissionScope(id, WorkflowAdmissionOperation.Run),
            (context, token) =>
            {
                var view = new WorkflowRuntime(this, context); view.Store.RequireCurrentAdmission(id);
                return view.RunCoreAsync(id, token);
            }, cancellationToken);
    public async Task<WorkflowRun> RunAsync(string id, CancellationToken cancellationToken = default) =>
        (await RunAdmittedAsync(id, cancellationToken).ConfigureAwait(false)).RequireValue();
    public Task<WorkflowAdmissionResult<WorkflowRun>> ReconcileAdmittedAsync(string id, CancellationToken cancellationToken = default) =>
        Store.Admission.ExecuteAsync(Store.AdmissionScope(id, WorkflowAdmissionOperation.Provider),
            (context, token) =>
            {
                var view = new WorkflowRuntime(this, context); view.Store.RequireCurrentAdmission(id);
                return view.ReconcileCoreAsync(id, token);
            }, cancellationToken);
    public async Task<WorkflowRun> ReconcileAsync(string id, CancellationToken cancellationToken = default) =>
        (await ReconcileAdmittedAsync(id, cancellationToken).ConfigureAwait(false)).RequireValue();
    public Task<WorkflowAdmissionResult<WorkflowRun>> ReconcileConfirmedAdmittedAsync(string id, long expectedRevision,
        string expectedEffectId, Action<WorkflowRun>? commitAdmission = null, CancellationToken cancellationToken = default) =>
        Store.Admission.ExecuteAsync(Store.AdmissionScope(id, WorkflowAdmissionOperation.Provider),
            (context, token) =>
            {
                var view = new WorkflowRuntime(this, context); view.Store.RequireCurrentAdmission(id);
                return view.ReconcileConfirmedCoreAsync(id, expectedRevision, expectedEffectId, commitAdmission, token);
            }, cancellationToken);
    public async Task<WorkflowRun> ReconcileConfirmedAsync(string id, long expectedRevision, string expectedEffectId,
        Action<WorkflowRun>? commitAdmission = null, CancellationToken cancellationToken = default) =>
        (await ReconcileConfirmedAdmittedAsync(id, expectedRevision, expectedEffectId, commitAdmission,
            cancellationToken).ConfigureAwait(false)).RequireValue();

    private async Task<WorkflowRun> RunCoreAsync(string id, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (engine?.IsPaused == true) return Store.Get(id);
            // Host shutdown is not an owner cancellation. Unclaimed work remains queued for restart.
            if (cancellationToken.IsCancellationRequested) return Store.Get(id);
            Store.RequireNewTurn();
            var run = Store.TryClaim(id);
            if (run is null) return Store.Get(id);

            while (run.Status == WorkflowStatus.Running)
            {
                Store.RequireNewTurn();
                // Owner steering can advance the revision without taking this scheduler's claim.
                run = Store.Get(id);
                if (run.Status != WorkflowStatus.Running) break;
                if (cancellationToken.IsCancellationRequested) return Interrupted(run);
                if (run.ContinuationReviewRequested)
                {
                    run = await ReviewQueuedContinuationAsync(run, cancellationToken).ConfigureAwait(false);
                    if (run.Status == WorkflowStatus.Running) continue;
                    break;
                }
                if (run.PendingContinuationTarget is not null)
                {
                    if (run.Effect?.State == WorkflowEffectState.Prepared)
                    {
                        run = await ExecutePreparedContinuationTargetAsync(run, cancellationToken).ConfigureAwait(false);
                        if (run.Status == WorkflowStatus.Running) continue;
                        break;
                    }
                    if (run.ContinuationFrames?.LastOrDefault() is not { Phase: WorkflowCommandFramePhase.ResumeReady or
                        WorkflowCommandFramePhase.Resuming, Invocation.Effect.Id: var resumedEffectId } ||
                        run.Effect?.Id != resumedEffectId)
                        return Hold(run, "The original continuation target remains dispatched or uncertain; inspect its saved effect.");
                }
                if (run.ContinuationFrames?.LastOrDefault() is { Phase: WorkflowCommandFramePhase.ResumeReady or
                    WorkflowCommandFramePhase.Resuming } readyFrame &&
                    run.Effect?.Id == readyFrame.Invocation.Effect.Id)
                {
                    run = await ResumeContinuationAsync(run, readyFrame, cancellationToken).ConfigureAwait(false);
                    if (run.Status == WorkflowStatus.Running) continue;
                    break;
                }
                if (run.PendingHostCommand is not null)
                {
                    if (engine?.IsPaused == true && run.Effect?.State == WorkflowEffectState.Prepared)
                        return YieldForEnginePause(run);
                    if (run.Effect?.State == WorkflowEffectState.Prepared)
                    {
                        run = await ExecutePreparedHostCommandAsync(run, cancellationToken).ConfigureAwait(false);
                        if (run.Status == WorkflowStatus.Running) continue;
                        break;
                    }
                    if (run.Effect?.State is WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)
                        return Hold(run, "The original host command outcome is uncertain; inspect its saved effect.");
                    return Hold(run, "The pending host command changed without a confirmed outcome.");
                }
                if (!Registry.TryGetDefinition(run.Submission.DefinitionId, run.Submission.DefinitionVersion, out var definition))
                    return Hold(run, "The exact workflow definition version is unavailable. Restore its module before resuming.");
                if (BindingFailure(run.Submission, definition.Descriptor.Id) is { } definitionFailure)
                    return Hold(run, definitionFailure);
                if (!Permitted(run.Submission, definition.Descriptor.RequiredCapabilities))
                    return Hold(run, "The workflow's saved and current capability grants do not permit this operation.");

                if (engine?.IsPaused == true && run.Effect?.State is not (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                    return YieldForEnginePause(run);

                // A crash before dispatch leaves this committed intent safe to perform once. Advancing
                // the definition again would create a different effect and lose the original identity.
                if (run.Effect?.State == WorkflowEffectState.Prepared)
                {
                    run = run.PendingPreparedCommand is not null
                        ? await ExecutePreparedCommandAsync(run, cancellationToken).ConfigureAwait(false)
                        : run.Submission.InitialHostOperation?.EffectId == run.Effect.Id
                        ? await ExecutePreparedInitialHostOperationAsync(run, cancellationToken).ConfigureAwait(false)
                        : await ExecutePreparedAsync(run, cancellationToken).ConfigureAwait(false);
                    if (run.Status == WorkflowStatus.Running) continue;
                    break;
                }
                if (run.Effect?.State is WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)
                    return Hold(run, "The previous effect has an uncertain outcome and requires reconciliation.");
                if (run.Steps >= run.Submission.EffectiveStepLimit)
                    return Fail(run, new InvalidOperationException("Workflow step budget is exhausted. Start a new authorized run with an appropriate budget."));

                try
                {
                    Store.BeginProvider(run, "decision:" + run.Revision);
                    using var evaluation = CommandPreparationHost?.BeginDefinitionEvaluation(run, definition);
                    WorkflowSchema.Validate(run.Submission.Input, definition.Descriptor.InputSchema);
                    using var decision = engine is null ? null : await EvaluateDecisionAsync(definition, run, cancellationToken).ConfigureAwait(false);
                    var step = (decision is null ? definition.Advance(run) : ReadDecision(decision))
                        ?? throw new InvalidOperationException("The workflow returned no transition.");
                    WorkflowCommandDescriptor? command = null;
                    WorkflowPreparedCommandCommit? preparedCommit = null;
                    if (step.Next is PrepareWorkflowCommand)
                    {
                        if (CommandPreparationHost is not { } preparation)
                            return Hold(run, "The registered command preparation host is unavailable.");
                        WorkflowStep source;
                        string sourceHash;
                        try
                        {
                            source = WorkflowCommandPreparationContract.FreezeStep(step);
                            sourceHash = WorkflowCommandPreparationContract.ComputeSourceDecisionSha256(
                                run, definition.Descriptor, source);
                        }
                        catch (Exception error) when (IsOrdinaryFailure(error))
                        { return Hold(run, "The definition's serial command proposal is invalid before acceptance."); }
                        WorkflowCommandPreparationIdentity original;
                        try
                        {
                            original = preparation.ValidateOriginal(run, definition.Descriptor, source);
                            preparation.RequireLookupScope(original.OriginScope);
                        }
                        catch (Exception error) when (IsOrdinaryFailure(error))
                        { return Hold(run, "The original command proposal or source witness is unavailable."); }
                        var prior = Store.FindHostCommandByIntent(original.OriginScope, original.IntentKey,
                            original.ClientIntentSha256);
                        if (prior is not null)
                        {
                            var originalRun = Store.Get(prior.Receipt.RunId);
                            try { preparation.RequireReadScope(originalRun, prior.Receipt.Origin); }
                            catch (Exception error) when (IsOrdinaryFailure(error))
                            { return Hold(run, "The original feature receipt cannot be read in this caller scope."); }
                            if (prior.Receipt.RunId != run.Id ||
                                prior.Receipt.SourceBaseRevision != run.Revision ||
                                prior.Receipt.SourceDecisionSha256 != sourceHash)
                                return Hold(run, "The feature intent belongs to a different source decision. Inspect its original receipt.");
                            run = Store.Get(run.Id);
                            continue;
                        }
                        WorkflowCommandPreparationAdmission admitted;
                        try
                        {
                            admitted = await preparation.PrepareAsync(run, definition.Descriptor, source,
                                original, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        { return Interrupted(run); }
                        catch (Exception error) when (IsOrdinaryFailure(error))
                        { return Hold(run, "The proposed feature is unavailable before command acceptance."); }
                        var request = admitted.Request;
                        if (request is null)
                            return Hold(run, "The host did not resolve a registered command target.");
                        if (request.OriginScope != original.OriginScope || request.IntentKey != original.IntentKey ||
                            request.ClientIntentSha256 != original.ClientIntentSha256 || request.Origin != original.Origin ||
                            request.RunId != run.Id || request.ExpectedRunRevision != run.Revision)
                            return Hold(run, "The host-resolved feature changed its original source identity.");
                        request = request with { SourceBaseRevision = run.Revision,
                            SourceDecisionSha256 = sourceHash };
                        if (!Registry.TryGetCommand(request.CommandId, request.CommandVersion, out var preparedHandler) ||
                            BindingFailure(run.Submission, request.CommandId) is not null ||
                            !Permitted(run.Submission, preparedHandler.Descriptor.RequiredCapabilities))
                            return Hold(run, "The exact registered feature target or accepted grants are unavailable.");
                        try { WorkflowSchema.Validate(request.Arguments, preparedHandler.Descriptor.InputSchema); }
                        catch (Exception error) when (IsOrdinaryFailure(error))
                        { return Hold(run, "The reviewed target arguments do not match the registered command schema."); }
                        command = preparedHandler.Descriptor;
                        step = new(source.State, new InvokeWorkflowCommand(request.CommandId,
                            request.CommandVersion, request.Arguments.Clone()));
                        preparedCommit = new(request, admitted.AdmissionStamp,
                            (current, frozen, digest, stamp) => preparation.MatchesAdmissionStamp(current, frozen, digest, stamp));
                    }
                    else if (step.Next is InvokeWorkflowCommand invoke)
                    {
                        if (!Registry.TryGetCommand(invoke.CommandId, invoke.CommandVersion, out var handler))
                            return Hold(run, "The requested command version is unavailable. Restore its module before resuming.");
                        command = handler.Descriptor;
                        if (BindingFailure(run.Submission, command.Id) is { } commandFailure)
                            return Hold(run, commandFailure);
                        WorkflowSchema.Validate(invoke.Arguments, command.InputSchema);
                    }
                    ResponseOutputOutcome? routedOutput = null;
                    // Isolated advisory results stay on their typed owner channel. Response hooks
                    // and auditors must not introduce another agent, context or public chat turn.
                    if (step.Next is (CompleteWorkflow or ReplyWhileWaiting { Text: not null, Error: null }) &&
                        responseOutput is not null && run.Submission.IsolatedText is null)
                    {
                        IReadOnlyList<ContentPart> original = step.Next switch
                        {
                            CompleteWorkflow complete => [new StructuredContentPart("workflow.result", complete.Result.Clone())],
                            ReplyWhileWaiting reply => [new TextContentPart(reply.Text!)],
                            _ => throw new InvalidOperationException("The response action changed.")
                        };
                        try
                        {
                            routedOutput = await responseOutput.RouteResponseAsync(new(run.Id,
                                run.Submission.ConversationId, run.Id, original,
                                new(ModelInclusion.Evidence)), cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception error) when (step.Next is ReplyWhileWaiting &&
                            !cancellationToken.IsCancellationRequested && IsOrdinaryFailure(error))
                        {
                            var reply = (ReplyWhileWaiting)step.Next;
                            step = step with { Next = new ReplyWhileWaiting(reply.RequestId, null,
                                "A response hook failed before this owner reply was delivered.") };
                        }
                        if (routedOutput?.Disposition == RouteDisposition.Hold)
                        {
                            if (step.Next is not ReplyWhileWaiting reply)
                                return Hold(run, routedOutput.Reason ?? "A response hook held the result before commit.");
                            step = step with { Next = new ReplyWhileWaiting(reply.RequestId, null,
                                "A response hook held this owner reply before delivery.") };
                            routedOutput = null;
                        }
                        else if (routedOutput?.Disposition == RouteDisposition.Reject)
                        {
                            if (step.Next is not ReplyWhileWaiting reply)
                                return Fail(run, new InvalidOperationException(routedOutput.Reason ?? "A response hook rejected the result before commit."));
                            step = step with { Next = new ReplyWhileWaiting(reply.RequestId, null,
                                "A response hook rejected this owner reply before delivery.") };
                            routedOutput = null;
                        }
                    }
                    WorkflowAuditCommit? audit = null;
                    if (auditPipeline is not null && run.Submission.IsolatedText is null &&
                        step.Next is (CompleteWorkflow or ReplyWhileWaiting { Text: not null, Error: null } or
                            InvokeWorkflowCommand { CommandId: "cerebral.host:delegate" }))
                    {
                        var purpose = step.Next is CompleteWorkflow or ReplyWhileWaiting
                            ? "component_evidence_check" : "coordinator_decision_check";
                        try
                        {
                            audit = await auditPipeline.ReviewAsync(run, step, Store.JournalRevision(run.Submission.ConversationId),
                                decision?.Decision.ActivationEpoch ?? 0, auditPolicy?.Invoke(run.Submission) ?? new(), purpose, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception error) when (step.Next is ReplyWhileWaiting &&
                            !cancellationToken.IsCancellationRequested && IsOrdinaryFailure(error))
                        {
                            var reply = (ReplyWhileWaiting)step.Next;
                            step = step with { Next = new ReplyWhileWaiting(reply.RequestId, null,
                                "The owner reply's required review failed before delivery.") };
                            routedOutput = null;
                        }
                    }
                    var commit = decision is null
                        ? Store.ApplyStepWithOutput(run.Id, run.Revision, step, command, routedOutput, audit, preparedCommit)
                        : decision.Commit(_ => Store.ApplyStepWithOutput(run.Id, run.Revision, step, command, routedOutput, audit, preparedCommit));
                    run = commit.Run;
                    if (commit.Output is { } output && responseOutput is not null && run.Submission.IsolatedText is null)
                    {
                        try
                        {
                            var observation = await responseOutput.ObserveCommittedAsync(output, cancellationToken).ConfigureAwait(false);
                            if (outputDiagnostic is not null)
                                foreach (var diagnostic in observation.Diagnostics)
                                    try { outputDiagnostic(diagnostic); } catch { /* Diagnostics cannot change a committed result. */ }
                        }
                        catch (Exception error) when (step.Next is ReplyWhileWaiting && IsOrdinaryFailure(error))
                        {
                            // The reply is already committed. An observer cannot turn it into a failed Main run.
                            try { outputDiagnostic?.Invoke(new(run.Id, new("cerebral.engine", "1"),
                                "owner.reply.observer", "A committed owner reply observer failed; the saved reply remains authoritative.", true)); }
                            catch { /* Diagnostics cannot change a committed result. */ }
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Interrupted(run); }
                catch (EnginePausedException) { return YieldForEnginePause(run); }
                catch (EngineEvaluationException) { return YieldForEnginePause(run); }
                catch (WorkflowCommandPreparationUnavailableException)
                { return Hold(run, "The opted-in feature definition or its original binding is unavailable before command acceptance."); }
                catch (WorkflowPreparedCommandIdentityConflictException error) { return Hold(run, error.Message); }
                catch (WorkflowPreparedCommandAdmissionException error) { return Hold(run, error.Message); }
                catch (WorkflowAdmissionDeniedException) { throw; }
                catch (WorkflowConflictException) { run = Store.Get(id); continue; }
                catch (Exception error) when (IsOrdinaryFailure(error))
                {
                    if (run.OwnerMessages.LastOrDefault() is { Outcome: null })
                        return Hold(run, "The owner reply stopped before a confirmed answer. Preserve its exact effect and child wait for review.");
                    return Fail(run, error);
                }
            }

            if (run.Status != WorkflowStatus.Queued) return run;
            // CompleteEffect queued the next pure transition. Reclaim through the store so cancellation
            // and another scheduler's claim cannot be overwritten by this continuation.
        }
    }

    private Task<EngineController.DecisionLease> EvaluateDecisionAsync(IWorkflowDefinition definition, WorkflowRun run, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToElement(run, EngineJson);
        return engine!.EvaluateAsync(run.Id, run.Revision, "cerebral.workflow.transition", 1, payload, token =>
        {
            token.ThrowIfCancellationRequested();
            var frozen = payload.Deserialize<WorkflowRun>(EngineJson) ?? throw new InvalidDataException("Workflow snapshot is missing.");
            return Task.FromResult(JsonSerializer.SerializeToElement(definition.Advance(frozen), EngineJson));
        }, ct);
    }

    private static WorkflowStep ReadDecision(EngineController.DecisionLease decision)
    {
        try
        {
            var step = decision.Decision.Payload.Deserialize<WorkflowStep>(EngineJson);
            if (step is null || step.Next is null || step.State.ValueKind == JsonValueKind.Undefined)
                throw new InvalidDataException("Engine returned an incomplete workflow transition.");
            return step;
        }
        catch (Exception ex) when (IsOrdinaryFailure(ex))
        {
            decision.Reject(BoundedError(ex)); throw new EngineEvaluationException(BoundedError(ex));
        }
    }

    private WorkflowRun YieldForEnginePause(WorkflowRun run) =>
        SaveFailureAfterSteering(run, current => Store.YieldForEnginePause(current.Id, current.Revision));

    /// <summary>Inspects an existing effect only; the scheduler owns subsequent queued execution.</summary>
    private async Task<WorkflowRun> ReconcileCoreAsync(string id, CancellationToken cancellationToken = default)
    {
        var run = Store.Get(id);
        if (run.IsTerminal || run.Effect?.State != WorkflowEffectState.Unknown)
            throw new WorkflowConflictException("Only an uncertain, inactive effect can be reconciled.");
        var effect = run.Effect;
        var resumePhase = run.ContinuationFrames?.LastOrDefault() is
            { Phase: WorkflowCommandFramePhase.Resuming } activeResume &&
            activeResume.Invocation.Effect.Id == effect.Id;
        var isContinuationTarget = run.PendingContinuationTarget is not null && !resumePhase;
        using var originalReadScope = BeginContinuationReconciliationReadScope(run, resumePhase);
        if (originalReadScope is not null)
            await originalReadScope.RequireAsync(cancellationToken).ConfigureAwait(false);
        if (!resumePhase && run.PendingContinuationTarget is null &&
            run.PendingHostCommand is { } hostPending)
        {
            var hostAdmission = HostCommandAdmission ??
                throw new WorkflowConflictException("The original host command admission is unavailable for reconciliation.");
            hostAdmission.RequireLookupScope(WorkflowStore.HostEntries(run).Last().OriginScope);
            hostAdmission.RequireReadScope(run, hostPending.Origin);
            if (!Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var originalHandler))
                throw new WorkflowConflictException("The original registered handler is unavailable for reconciliation.");
            await hostAdmission.RequireOriginalReconciliationAsync(run, hostPending,
                originalHandler.Descriptor, cancellationToken).ConfigureAwait(false);
        }
        else if (!resumePhase && !isContinuationTarget &&
            run.Submission.InitialHostOperation is { } initial &&
            initial.EffectId == effect.Id)
        {
            var original = InitialHostCommandAdmission ??
                throw new WorkflowConflictException("The original initial admission is unavailable for reconciliation.");
            var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == initial.HostRequestId);
            original.RequireLookupScope(entry.OriginScope);
            original.RequireReadScope(run, entry.Origin);
            if (!Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var originalHandler))
                throw new WorkflowConflictException("The original initial handler is unavailable for reconciliation.");
            await original.RequireOriginalReconciliationAsync(run, initial,
                originalHandler.Descriptor, cancellationToken).ConfigureAwait(false);
        }
        else if (!resumePhase && !isContinuationTarget &&
            run.PendingPreparedCommand is { } prepared &&
            prepared.EffectId == effect.Id)
        {
            var admission = CommandPreparationHost ??
                throw new WorkflowConflictException("The original serial command admission is unavailable for reconciliation.");
            var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == prepared.RequestId);
            admission.RequireLookupScope(entry.OriginScope);
            admission.RequireReadScope(run, entry.Origin);
            if (!Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var originalHandler))
                throw new WorkflowConflictException("The original serial command handler is unavailable for reconciliation.");
            await admission.RequireOriginalReconciliationAsync(run, prepared,
                originalHandler.Descriptor, cancellationToken).ConfigureAwait(false);
        }
        if (!Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var handler))
            return Hold(run, "The exact command version is unavailable for reconciliation.");
        if (BindingFailure(run.Submission, effect.CommandId) is { } bindingFailure)
            return Hold(run, bindingFailure);
        if (!Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
            return Hold(run, "Current and saved grants do not allow reconciliation of this command.");

        var result = handler is IWorkflowResumablePhaseReconciliationHandler phaseHandler &&
            run.Effect?.ContinuationBinding is not null &&
            (run.PendingContinuationTarget is null || resumePhase)
            ? await InvokeOriginalPhaseReconciliationAsync(phaseHandler, run,
                cancellationToken).ConfigureAwait(false)
            : await InvokeAsync(handler, run, reconcile: true, cancellationToken).ConfigureAwait(false);
        if (resumePhase && result.Result.State == WorkflowEffectState.Unknown)
            return Hold(run, "The original Resume phase remains uncertain; inspect its exact held instance.");
        if ((run.PendingContinuationTarget is not null || resumePhase) &&
            result.Result.State != WorkflowEffectState.Unknown)
            return Store.CompleteContinuationReconciledEffect(run.Id, run.Revision,
                effect.Id, result.Result, result.ElapsedMilliseconds);
        // Receipt lookup measures this inspection, not the original effect's execution.
        return await CommitResultAsync(run, result.Result).ConfigureAwait(false);
    }

    /// <summary>
    /// Reconciles one exact inactive effect without writing a replacement uncertainty or continuing
    /// the workflow. The host owns receipt lookup admission; this layer only fences durable state.
    /// </summary>
    private async Task<WorkflowRun> ReconcileConfirmedCoreAsync(string id, long expectedRevision, string expectedEffectId,
        Action<WorkflowRun>? commitAdmission, CancellationToken cancellationToken)
    {
        if (expectedRevision < 1 || expectedRevision == long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        if (string.IsNullOrWhiteSpace(expectedEffectId) || expectedEffectId.Length > 128 ||
            expectedEffectId.Any(char.IsWhiteSpace) || expectedEffectId.Any(char.IsControl))
            throw new ArgumentException("Supply an exact effect identity.", nameof(expectedEffectId));
        cancellationToken.ThrowIfCancellationRequested();
        var run = Store.Get(id);
        RequireReconciliationTuple(run, expectedRevision, expectedEffectId);
        var handler = RequireReconciliationHandler(run);
        var resumePhase = run.ContinuationFrames?.LastOrDefault() is
            { Phase: WorkflowCommandFramePhase.Resuming } activeResume &&
            activeResume.Invocation.Effect.Id == expectedEffectId;
        var isContinuationTarget = run.PendingContinuationTarget is not null && !resumePhase;
        using var originalReadScope = BeginContinuationReconciliationReadScope(run, resumePhase);
        if (originalReadScope is not null)
            await originalReadScope.RequireAsync(cancellationToken).ConfigureAwait(false);
        if (!resumePhase && run.PendingContinuationTarget is null &&
            run.PendingHostCommand is { } hostPending)
        {
            var hostAdmission = HostCommandAdmission ??
                throw new WorkflowConflictException("The original host command admission is unavailable for reconciliation.");
            hostAdmission.RequireLookupScope(WorkflowStore.HostEntries(run).Last().OriginScope);
            hostAdmission.RequireReadScope(run, hostPending.Origin);
            await hostAdmission.RequireOriginalReconciliationAsync(run, hostPending,
                handler.Descriptor, cancellationToken).ConfigureAwait(false);
        }
        else if (!resumePhase && !isContinuationTarget &&
            run.Submission.InitialHostOperation is { } initial &&
            initial.EffectId == expectedEffectId)
        {
            var original = InitialHostCommandAdmission ??
                throw new WorkflowConflictException("The original initial admission is unavailable for reconciliation.");
            var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == initial.HostRequestId);
            original.RequireLookupScope(entry.OriginScope);
            original.RequireReadScope(run, entry.Origin);
            await original.RequireOriginalReconciliationAsync(run, initial,
                handler.Descriptor, cancellationToken).ConfigureAwait(false);
        }
        else if (!resumePhase && !isContinuationTarget &&
            run.PendingPreparedCommand is { } prepared &&
            prepared.EffectId == expectedEffectId)
        {
            var admission = CommandPreparationHost ??
                throw new WorkflowConflictException("The original serial command admission is unavailable for reconciliation.");
            var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == prepared.RequestId);
            admission.RequireLookupScope(entry.OriginScope);
            admission.RequireReadScope(run, entry.Origin);
            await admission.RequireOriginalReconciliationAsync(run, prepared,
                handler.Descriptor, cancellationToken).ConfigureAwait(false);
        }

        // Invoke exactly once. Only a retained, validated confirmation enters the commit loop.
        var measured = handler is IWorkflowResumablePhaseReconciliationHandler phaseHandler &&
            run.Effect?.ContinuationBinding is not null &&
            (run.PendingContinuationTarget is null || resumePhase)
            ? await InvokeOriginalPhaseReconciliationAsync(phaseHandler, run,
                cancellationToken).ConfigureAwait(false)
            : await InvokeAsync(handler, run, reconcile: true, cancellationToken,
                confirmedReconciliation: true).ConfigureAwait(false);
        var result = measured.Result;
        if (result.State == WorkflowEffectState.Unknown)
            throw new WorkflowConflictException(result.Error ?? "Receipt lookup did not confirm the original outcome.");

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = Store.Get(id);
            // A transaction may have committed before its caller observed a SQLite failure. This
            // branch can only read back an equivalent receipt from the immediate committed revision;
            // CompleteReconciledEffect cannot write when that original expected revision is stale.
            var readbackOnly = attempt > 0 && current.Revision == expectedRevision + 1 &&
                current.Effect?.Id == expectedEffectId &&
                current.Effect.State is WorkflowEffectState.Succeeded or WorkflowEffectState.Failed or WorkflowEffectState.Cancelled;
            if (!readbackOnly)
            {
                RequireReconciliationTuple(current, expectedRevision, expectedEffectId);
                if (!ReferenceEquals(handler, RequireReconciliationHandler(current)))
                    throw new WorkflowConflictException("The registered reconciliation handler changed.");
                // Keep this outside the SQLite retry catch. An admission exception is a refusal,
                // even if its type happens to be SqliteException; it is never a provider retry.
                commitAdmission?.Invoke(current);
                cancellationToken.ThrowIfCancellationRequested();
            }
            try
            {
                // The lookup duration cannot replace the original effect's reserved execution charge.
                return run.PendingContinuationTarget is not null || resumePhase
                    ? Store.CompleteContinuationReconciledEffect(id, expectedRevision,
                        expectedEffectId, result, measured.ElapsedMilliseconds)
                    : Store.CompleteReconciledEffect(id, expectedRevision, expectedEffectId, result);
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6 && attempt < 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void RequireReconciliationTuple(WorkflowRun run, long expectedRevision, string expectedEffectId)
    {
        if (run.Revision != expectedRevision || run.Status != WorkflowStatus.Waiting ||
            run.Effect?.Id != expectedEffectId || run.Effect.State != WorkflowEffectState.Unknown)
            throw new WorkflowConflictException("The expected inactive uncertain run/effect tuple changed.");
    }

    private IWorkflowCommandHandler RequireReconciliationHandler(WorkflowRun run)
    {
        var effect = run.Effect!;
        if (!Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var handler))
            throw new WorkflowConflictException("The exact command version is unavailable for reconciliation.");
        if (BindingFailure(run.Submission, effect.CommandId) is { } failure)
            throw new WorkflowConflictException(failure);
        if (!Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
            throw new WorkflowConflictException("Current and saved grants do not allow reconciliation of this command.");
        return handler;
    }

    private sealed class ContinuationReconciliationReadScope(
        IDisposable lease, Func<CancellationToken, ValueTask> require) : IDisposable
    {
        public ValueTask RequireAsync(CancellationToken cancellationToken) => require(cancellationToken);
        public void Dispose() => lease.Dispose();
    }

    // The host's private read scope must be installed synchronously in the caller's
    // ExecutionContext. An async callee would restore the caller before its later read.
    private ContinuationReconciliationReadScope? BeginContinuationReconciliationReadScope(
        WorkflowRun run, bool resumePhase)
    {
        if ((run.PendingContinuationTarget is null || resumePhase) &&
            run.Effect?.ContinuationBinding is not null)
            return BeginOriginalSourceReconciliationReadScope(run);
        if (run.PendingContinuationTarget is not null && !resumePhase)
            return BeginOriginalTargetReconciliationReadScope(run);
        return null;
    }

    private ContinuationReconciliationReadScope BeginOriginalTargetReconciliationReadScope(
        WorkflowRun target)
    {
        var pending = target.PendingContinuationTarget ??
            throw new WorkflowConflictException("The original continuation target is missing.");
        var source = pending.Source.RunId == target.Id ? target : Store.Get(pending.Source.RunId);
        var frame = source.ContinuationFrames?.SingleOrDefault(x =>
            x.Id == pending.Source.FrameId && x.Turn == pending.Source.Turn &&
            x.YieldSha256 == pending.Source.YieldSha256 &&
            x.Invocation.Effect.Id == pending.Source.EffectId &&
            x.Child?.RunId == target.Id && x.Child.EffectId == pending.EffectId) ??
            throw new WorkflowConflictException("The original suspended source frame is missing.");
        var entry = WorkflowStore.HostEntries(target).SingleOrDefault(x =>
            x.RequestId == pending.RequestId && x.EffectId == pending.EffectId &&
            x.DependentSource == pending.Source) ??
            throw new WorkflowConflictException("The original continuation receipt is missing.");
        var host = CommandContinuationHost ??
            throw new WorkflowConflictException("The original continuation host is unavailable.");
        var handler = RequireReconciliationHandler(target);
        return new(host.BeginOriginalTargetReconciliation(source, target, frame, handler),
            async cancellationToken =>
        {
            host.RequireLookupScope(entry.OriginScope);
            host.RequireReadScope(target, entry.Origin);
            await host.RequireOriginalReconciliationAsync(source, target, frame,
                handler.Descriptor, cancellationToken).ConfigureAwait(false);
        });
    }

    private ContinuationReconciliationReadScope BeginOriginalSourceReconciliationReadScope(
        WorkflowRun source)
    {
        var effect = source.Effect ??
            throw new WorkflowConflictException("The original uncertain source effect is missing.");
        var host = CommandContinuationHost ??
            throw new WorkflowConflictException("The original source continuation host is unavailable.");
        var handler = RequireReconciliationHandler(source);
        var frame = source.ContinuationFrames?.LastOrDefault(x =>
            x.Invocation.Effect.Id == effect.Id && x.Phase == WorkflowCommandFramePhase.Resuming);
        if (frame is not null && handler is not IWorkflowResumablePhaseReconciliationHandler)
            throw new WorkflowConflictException(
                "The original Resume phase has no versioned phase-aware reconciliation handler.");
        return new(host.BeginOriginalSourceReconciliation(source, frame, handler),
            cancellationToken => host.RequireOriginalSourceReconciliationAsync(
                source, frame, handler, cancellationToken));
    }

    /// <summary>Queues an explicitly resumed run without bypassing the host scheduler's capacity.</summary>
    public Task<WorkflowRun> ResumeAsync(string id, long expectedRevision, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Store.Resume(id, expectedRevision));
    }

    /// <summary>Rejects an inactive prepared intent only when its exact definition can plan from that signal.</summary>
    public WorkflowRun RejectPrepared(WorkflowPreparedRejectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Store.RejectPrepared(request, RequirePreparedRejectionSupport);
    }

    /// <summary>Separately permits one exact newly prepared effect under its own exhausted budget key.</summary>
    public WorkflowRun PermitPreparedOnce(WorkflowPreparedPermitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Store.PermitPreparedOnce(request, run =>
        {
            RequirePreparedRejectionSupport(run);
            var effect = run.Effect!;
            if (!Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var handler) ||
                BindingFailure(run.Submission, effect.CommandId) is not null ||
                !Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
                throw new WorkflowConflictException("The exact command version, binding or grants are unavailable.");
            WorkflowSchema.Validate(effect.Arguments, handler.Descriptor.InputSchema);
            return handler.GetFailureBudgetKey(new(effect.Id, run.Submission, effect.Arguments) { RunId = run.Id });
        });
    }

    private void RequirePreparedRejectionSupport(WorkflowRun run)
    {
        if (!Registry.TryGetDefinition(run.Submission.DefinitionId, run.Submission.DefinitionVersion,
                out var definition) ||
            BindingFailure(run.Submission, definition.Descriptor.Id) is not null ||
            !Permitted(run.Submission, definition.Descriptor.RequiredCapabilities) ||
            definition is not IWorkflowPreparedRejectionSupport support ||
            !support.CanRejectPrepared(run))
            throw new WorkflowConflictException("The exact accepted definition does not support prepared rejection.");
    }

    /// <summary>Recover the original server RID from an authenticated caller intent. The
    /// absence of a row is unconfirmed; it never licenses a retry with a new intent key.</summary>
    public WorkflowHostCommandObservation? FindHostCommandByIntent(string originScope, string intentKey,
        string clientIntentSha256)
    {
        var admission = HostCommandAdmission ?? throw new WorkflowConflictException("Host command admission is unavailable.");
        admission.RequireLookupScope(originScope);
        var found = Store.FindHostCommandByIntent(originScope, intentKey, clientIntentSha256);
        if (found is not null)
        {
            var run = Store.Get(found.Receipt.RunId);
            var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == found.Receipt.RequestId);
            admission.RequireReadScope(run, entry.Origin);
        }
        return found;
    }

    /// <summary>Look up the original fresh-operation RID before resolving a current workflow,
    /// profile or provider. Absence remains unconfirmed, never permission to mint a replacement.</summary>
    public WorkflowHostCommandObservation? FindInitialHostOperationByIntent(string originScope,
        string intentKey, string clientIntentSha256)
    {
        var admission = InitialHostCommandAdmission ??
            throw new WorkflowConflictException("Initial host-operation admission is unavailable.");
        admission.RequireLookupScope(originScope);
        var found = Store.FindHostCommandByIntent(originScope, intentKey, clientIntentSha256);
        if (found is null) return null;
        var run = Store.Get(found.Receipt.RunId);
        var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == found.Receipt.RequestId);
        admission.RequireReadScope(run, entry.Origin);
        if (run.Submission.InitialHostOperation is not { } marker ||
            marker.HostRequestId != entry.RequestId || marker.EffectId != entry.EffectId)
            throw new WorkflowConflictException("The original intent does not identify an initial host operation.");
        return found;
    }

    /// <summary>Authorize a fresh first effect through registered definitions and commands.
    /// Original intent lookup precedes all current binding, budget and run admission work.</summary>
    public WorkflowHostCommandReceipt SubmitInitialHostOperation(WorkflowInitialHostOperationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var admission = InitialHostCommandAdmission ??
            throw new WorkflowConflictException("Initial host-operation admission is unavailable.");
        admission.RequireLookupScope(request.OriginScope);
        admission.RequireOriginalProposalDigest(request);
        var original = Store.FindHostCommandByIntent(request.OriginScope, request.IntentKey,
            request.ClientIntentSha256);
        if (original is not null)
        {
            var originalRun = Store.Get(original.Receipt.RunId);
            var entry = WorkflowStore.HostEntries(originalRun).Single(x => x.RequestId == original.Receipt.RequestId);
            admission.RequireReadScope(originalRun, entry.Origin);
            if (originalRun.Submission.InitialHostOperation is not { } marker ||
                marker.HostRequestId != entry.RequestId || marker.EffectId != entry.EffectId ||
                entry.Origin != request.Origin)
                throw new WorkflowConflictException("Initial host intent belongs to a different original caller.");
            return original.Receipt;
        }
        WorkflowStore.ValidateInitialHostSubmission(request.Submission);
        if (!Registry.TryGetDefinition(request.Submission.DefinitionId,
                request.Submission.DefinitionVersion, out var definition) ||
            BindingFailure(request.Submission, definition.Descriptor.Id) is not null ||
            !Permitted(request.Submission, definition.Descriptor.RequiredCapabilities) ||
            !Registry.TryGetCommand(request.CommandId, request.CommandVersion, out var handler) ||
            BindingFailure(request.Submission, request.CommandId) is not null ||
            !Permitted(request.Submission, handler.Descriptor.RequiredCapabilities))
            throw new WorkflowConflictException("The initial definition, command, binding or grants are unavailable.");
        WorkflowSchema.Validate(request.Submission.Input, definition.Descriptor.InputSchema);
        WorkflowSchema.Validate(request.Arguments, handler.Descriptor.InputSchema);
        var stamp = admission.CaptureAdmissionStamp(request, definition.Descriptor, handler.Descriptor);
        return Store.SubmitInitialHostOperation(request, handler.Descriptor, stamp,
            (candidate, marker, captured) => admission.MatchesAdmissionStamp(candidate, marker, captured));
    }

    public WorkflowHostCommandObservation? InspectInitialHostOperation(string runId, string requestId)
    {
        var admission = InitialHostCommandAdmission ??
            throw new WorkflowConflictException("Initial host-operation admission is unavailable.");
        var run = Store.Get(runId);
        var entry = WorkflowStore.HostEntries(run).SingleOrDefault(x => x.RequestId == requestId);
        if (entry is null) return null;
        admission.RequireLookupScope(entry.OriginScope);
        admission.RequireReadScope(run, entry.Origin);
        if (run.Submission.InitialHostOperation is not { } marker ||
            marker.HostRequestId != requestId || marker.EffectId != entry.EffectId)
            throw new WorkflowConflictException("The receipt is not an initial host operation.");
        return Store.InspectHostCommand(runId, requestId);
    }

    public WorkflowHostCommandObservation? RequestInitialHostOperationCancellation(string runId,
        string requestId) =>
        Store.Admission.Execute(Store.AdmissionScope(runId, WorkflowAdmissionOperation.Mutation),
            context => new WorkflowRuntime(this, context).RequestInitialHostOperationCancellationCore(runId, requestId)).RequireValue();

    private WorkflowHostCommandObservation? RequestInitialHostOperationCancellationCore(string runId,
        string requestId)
    {
        var observed = InspectInitialHostOperation(runId, requestId);
        if (observed is null) return null;
        var link = InitialHostCancellationLink;
        var capture = link?.Capture(Store.Get(runId), observed);
        var cancellation = Store.RequestInitialHostOperationCancellationWithTransition(
            runId, requestId, capture, link);
        if (cancellation.CancellationCommitted)
        {
            try
            {
                SignalExactContinuationPhase(cancellation.Run, observed.Receipt.EffectId);
                NotifyFramedInitialHostCancellation(cancellation.Run, requestId);
                if (cancellation.LinkedRunId is { } linkedId &&
                    cancellation.LinkedEffectId is { } linkedEffectId)
                {
                    var linked = Store.Get(linkedId);
                    SignalExactContinuationPhase(linked, linkedEffectId);
                    if (linked.Submission.InitialHostOperation is { } linkedMarker)
                        NotifyFramedInitialHostCancellation(linked, linkedMarker.HostRequestId);
                }
            }
            catch (Exception error) when (IsOrdinaryFailure(error))
            {
                try { outputDiagnostic?.Invoke(new(runId, new("cerebral.engine", "1"),
                    "initial-host-operation.cancel.notification-unconfirmed",
                    "The original cancellation is saved; its exact live phase needs inspection.", true)); }
                catch { /* A diagnostic cannot change the committed cancellation. */ }
            }
        }
        return Store.InspectHostCommand(runId, requestId);
    }

    private void NotifyFramedInitialHostCancellation(WorkflowRun observed, string requestId)
    {
        var source = Store.Get(observed.Id);
        var marker = source.Submission.InitialHostOperation;
        var root = source.ContinuationFrames?.FirstOrDefault();
        var top = source.ContinuationFrames?.LastOrDefault();
        var receipt = root?.Invocation.Receipt;
        if (source.Revision < observed.Revision || marker is null ||
            marker.HostRequestId != requestId || receipt is null ||
            receipt.RunId != source.Id || receipt.RequestId != requestId ||
            receipt.EffectId != marker.EffectId ||
            root!.Invocation.Attachment.Kind != WorkflowInvocationKind.InitialHost ||
            root.Invocation.Effect.Id != marker.EffectId ||
            top is not { CancellationRequested: true } ||
            WorkflowStore.HostEntries(source).SingleOrDefault(x =>
                x.RequestId == requestId && x.EffectId == marker.EffectId &&
                x.IntentSha256 == receipt.IntentSha256) is not
                    { CancellationRequested: true }) return;
        if (top.Phase == WorkflowCommandFramePhase.Resuming &&
            source.Effect is { } resumedEffect &&
            resumedEffect.Id == top.Invocation.Effect.Id &&
            resumedEffect.State is
                (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
        {
            SignalExactContinuationPhase(source, resumedEffect.Id);
            return;
        }
        if (top.Phase != WorkflowCommandFramePhase.AwaitingChild ||
            top.Route != WorkflowContinuationRoute.SameRun ||
            top.Child is not { } child || child.RunId != source.Id) return;
        var pending = source.PendingContinuationTarget;
        var entry = WorkflowStore.HostEntries(source).SingleOrDefault(x =>
            x.RequestId == child.RequestId && x.EffectId == child.EffectId &&
            x.IntentSha256 == child.IntentSha256 && x.DependentSource == pending?.Source);
        if (pending is not { CancellationRequested: true } ||
            entry is not { CancellationRequested: true } ||
            pending.Source.RunId != source.Id ||
            pending.Source.EffectId != top.Invocation.Effect.Id ||
            pending.Source.FrameId != top.Id || pending.Source.Turn != top.Turn ||
            pending.Source.YieldSha256 != top.YieldSha256 ||
            source.Effect is not { } childEffect || childEffect.Id != child.EffectId ||
            childEffect.State is not
                (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)) return;
        SignalExactContinuationPhase(source, child.EffectId);
    }

    /// <summary>Read the original serial command by stable intent, without resolving a replacement provider.</summary>
    public WorkflowHostCommandObservation? FindPreparedWorkflowCommandByIntent(string originScope,
        string intentKey, string clientIntentSha256)
    {
        var admission = CommandPreparationHost ??
            throw new WorkflowConflictException("Serial command admission is unavailable.");
        admission.RequireLookupScope(originScope);
        var found = Store.FindHostCommandByIntent(originScope, intentKey, clientIntentSha256);
        if (found is null) return null;
        var run = Store.Get(found.Receipt.RunId);
        var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == found.Receipt.RequestId);
        admission.RequireReadScope(run, entry.Origin);
        if (entry.SourceBaseRevision is null || entry.SourceDecisionSha256 is null)
            throw new WorkflowConflictException("The original intent is not a serial prepared command.");
        return found;
    }

    public WorkflowHostCommandObservation? InspectPreparedWorkflowCommand(string runId, string requestId)
    {
        var admission = CommandPreparationHost ??
            throw new WorkflowConflictException("Serial command admission is unavailable.");
        var run = Store.Get(runId);
        var entry = WorkflowStore.HostEntries(run).SingleOrDefault(x => x.RequestId == requestId);
        if (entry is null) return null;
        admission.RequireLookupScope(entry.OriginScope);
        admission.RequireReadScope(run, entry.Origin);
        if (entry.SourceBaseRevision is null || entry.SourceDecisionSha256 is null)
            throw new WorkflowConflictException("The receipt is not a serial prepared command.");
        return Store.InspectHostCommand(runId, requestId);
    }

    public WorkflowHostCommandObservation? RequestPreparedWorkflowCommandCancellation(string runId,
        string requestId) =>
        Store.Admission.Execute(Store.AdmissionScope(runId, WorkflowAdmissionOperation.Mutation),
            context => new WorkflowRuntime(this, context).RequestPreparedWorkflowCommandCancellationCore(runId, requestId)).RequireValue();

    private WorkflowHostCommandObservation? RequestPreparedWorkflowCommandCancellationCore(string runId,
        string requestId)
    {
        var observed = InspectPreparedWorkflowCommand(runId, requestId);
        if (observed is null) return null;
        var cancellation = Store.RequestPreparedCommandCancellationWithTransition(runId, requestId);
        var current = cancellation.Run;
        if (cancellation.CancellationCommitted &&
            current.PendingPreparedCommand is { } pending && pending.RequestId == requestId)
            try { SignalExactContinuationPhase(current, pending.EffectId); }
            catch (Exception error) when (IsOrdinaryFailure(error))
            {
                try { outputDiagnostic?.Invoke(new(runId, new("cerebral.engine", "1"),
                    "prepared-command.cancel.notification-unconfirmed",
                    "The original cancellation is saved; its live phase signal needs inspection.", true)); }
                catch { /* A diagnostic cannot change the committed cancellation. */ }
            }
        if (cancellation.CancellationCommitted)
            NotifyFramedPreparedCommandCancellation(current, requestId);
        return Store.InspectHostCommand(runId, requestId);
    }

    /// <summary>The saved original receipt may now own a different current effect. The durable
    /// transaction selected the exact leaf; this notification only signals that leaf's token.</summary>
    private void NotifyFramedPreparedCommandCancellation(WorkflowRun observed, string requestId)
    {
        try
        {
            var source = Store.Get(observed.Id);
            if (source.Revision < observed.Revision ||
                source.PendingPreparedCommand is not { CancellationRequested: true } original ||
                original.RequestId != requestId ||
                source.ContinuationFrames?.FirstOrDefault() is not { } root ||
                root.Invocation.Effect.Id != original.EffectId ||
                root.Invocation.Receipt is not { } receipt ||
                receipt.RunId != source.Id || receipt.RequestId != requestId ||
                source.ContinuationFrames?.LastOrDefault() is not
                    { CancellationRequested: true } top ||
                WorkflowStore.HostEntries(source).SingleOrDefault(x =>
                    x.RequestId == requestId && x.EffectId == original.EffectId &&
                    x.IntentSha256 == receipt.IntentSha256) is not
                        { CancellationRequested: true }) return;
            WorkflowRun target;
            if (top.Phase == WorkflowCommandFramePhase.Resuming &&
                source.Effect?.Id == top.Invocation.Effect.Id &&
                source.Effect.State is WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)
                target = source;
            else if (top.Phase == WorkflowCommandFramePhase.AwaitingChild &&
                top.Child is { } child)
            {
                target = child.RunId == source.Id ? source : Store.Get(child.RunId);
                var pending = target.PendingContinuationTarget;
                var entry = WorkflowStore.HostEntries(target).SingleOrDefault(x =>
                    x.RequestId == child.RequestId && x.EffectId == child.EffectId &&
                    x.IntentSha256 == child.IntentSha256 &&
                    x.DependentSource == pending?.Source);
                if (pending is not { CancellationRequested: true } ||
                    entry is not { CancellationRequested: true } ||
                    pending.Source.RunId != source.Id ||
                    pending.Source.EffectId != top.Invocation.Effect.Id ||
                    pending.Source.FrameId != top.Id || pending.Source.Turn != top.Turn ||
                    pending.Source.YieldSha256 != top.YieldSha256 ||
                    target.Effect?.Id != child.EffectId ||
                    target.Effect.State is not
                        (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)) return;
            }
            else return;
            if (target.Effect is { } effect)
                SignalExactContinuationPhase(target, effect.Id);
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            try { outputDiagnostic?.Invoke(new(observed.Id, new("cerebral.engine", "1"),
                "prepared-command.continuation.cancel.notification-unconfirmed",
                "The original cancellation is saved; its exact live leaf needs inspection.", true)); }
            catch { /* A diagnostic cannot change durable cancellation. */ }
        }
    }

    private void SignalExactContinuationPhase(WorkflowRun current, string effectId)
    {
        if (continuationPhases.TryGetValue(effectId, out var phase))
        {
            // The cancellation transaction's returned run can predate a newly claimed
            // Resume of the same effect. Compare only a fresh saved phase with this exact
            // registered token; an old frame ID is never a new cancellation signal.
            var live = Store.Get(current.Id);
            var baselineTop = phase.Baseline.ContinuationFrames?.LastOrDefault();
            var liveTop = live.ContinuationFrames?.LastOrDefault();
            if (live.Id != phase.Baseline.Id ||
                live.Revision < phase.Baseline.Revision ||
                live.Status != WorkflowStatus.Running ||
                live.Effect is not { State: WorkflowEffectState.Dispatched } liveEffect ||
                liveEffect.Id != effectId ||
                (baselineTop?.Phase == WorkflowCommandFramePhase.Resuming &&
                    (liveTop?.Id != baselineTop.Id || liveTop.Turn != baselineTop.Turn ||
                     liveTop.Phase != WorkflowCommandFramePhase.Resuming)) ||
                !continuationPhases.TryGetValue(effectId, out var still) ||
                !ReferenceEquals(still.Token, phase.Token)) return;
            if (ContinuationCancellationAdvanced(phase.Baseline, live, effectId))
                try { phase.Token.Cancel(); }
                catch (ObjectDisposedException) { /* The saved control remains authoritative. */ }
            return;
        }
        // A resumable phase publishes its baseline before its CTS. Its registration reread
        // handles a signal in that gap; never use an unframed token for a later phase.
        if (current.Effect is { } effect && effect.Id == effectId &&
            Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var handler) &&
            handler is IWorkflowResumableCommandHandler) return;
        if (hostInvocations.TryGetValue(effectId, out var token))
            try { token.Cancel(); }
            catch (ObjectDisposedException) { /* The saved control remains authoritative. */ }
    }

    /// <summary>Read an original continuation intent without recapturing a target provider.</summary>
    public WorkflowHostCommandObservation? FindContinuationCommandByIntent(string originScope,
        string intentKey, string clientIntentSha256)
    {
        var admission = CommandContinuationHost ??
            throw new WorkflowConflictException("Continuation admission is unavailable.");
        admission.RequireLookupScope(originScope);
        var found = Store.FindHostCommandByIntent(originScope, intentKey, clientIntentSha256);
        if (found is null) return null;
        var target = Store.Get(found.Receipt.RunId);
        var entry = WorkflowStore.HostEntries(target).Single(x =>
            x.RequestId == found.Receipt.RequestId);
        admission.RequireReadScope(target, entry.Origin);
        if (entry.DependentSource is null)
            throw new WorkflowConflictException("The indexed intent is not an original continuation target.");
        return found;
    }

    public WorkflowHostCommandObservation? InspectContinuationCommand(string runId,
        string requestId)
    {
        var admission = CommandContinuationHost ??
            throw new WorkflowConflictException("Continuation admission is unavailable.");
        var target = Store.Get(runId);
        var entry = WorkflowStore.HostEntries(target).SingleOrDefault(x =>
            x.RequestId == requestId && x.DependentSource is not null);
        if (entry is null) return null;
        admission.RequireLookupScope(entry.OriginScope);
        admission.RequireReadScope(target, entry.Origin);
        return Store.InspectHostCommand(runId, requestId);
    }

    /// <summary>Inspect the exact source decision while it is waiting for its real parent
    /// safe point. No target request, effect, or provider receipt exists at this stage.</summary>
    public WorkflowContinuationHeldObservation? InspectHeldContinuationCommand(
        string sourceRunId, string originScope, string intentKey,
        string clientIntentSha256)
    {
        var admission = CommandContinuationHost ??
            throw new WorkflowConflictException("Continuation admission is unavailable.");
        admission.RequireLookupScope(originScope);
        var held = Store.FindHeldContinuationByIntent(sourceRunId, originScope,
            intentKey, clientIntentSha256);
        if (held is null) return null;
        var source = Store.Get(sourceRunId);
        var frame = source.ContinuationFrames?.SingleOrDefault(x =>
            x.Id == held.FrameId && x.Invocation.Effect.Id == held.SourceEffectId &&
            x.Turn == held.Turn && x.YieldSha256 == held.YieldSha256 &&
            x.Identity is { } identity && identity.OriginScope == originScope &&
            identity.IntentKey == intentKey &&
            identity.ClientIntentSha256 == clientIntentSha256) ??
            throw new WorkflowConflictException("The original held source decision changed during inspection.");
        admission.RequireReadScope(source, frame.Identity!.Origin);
        return held;
    }

    public WorkflowContinuationHeldObservation? RequestHeldContinuationCommandCancellation(
        string sourceRunId, string originScope, string intentKey,
        string clientIntentSha256) =>
        Store.Admission.Execute(Store.AdmissionScope(sourceRunId, WorkflowAdmissionOperation.Mutation),
            context => new WorkflowRuntime(this, context).RequestHeldContinuationCommandCancellationCore(sourceRunId, originScope, intentKey, clientIntentSha256)).RequireValue();

    private WorkflowContinuationHeldObservation? RequestHeldContinuationCommandCancellationCore(
        string sourceRunId, string originScope, string intentKey,
        string clientIntentSha256)
    {
        var held = InspectHeldContinuationCommand(sourceRunId, originScope,
            intentKey, clientIntentSha256);
        if (held is null) return null;
        Store.RequestHeldContinuationCancellation(sourceRunId, originScope,
            intentKey, clientIntentSha256, held.FrameId, held.SourceEffectId,
            held.Turn, held.YieldSha256);
        return Store.FindHeldContinuationByIntent(sourceRunId, originScope,
            intentKey, clientIntentSha256);
    }

    /// <summary>After the scheduler has committed owner cancellation, signal only the exact
    /// active linked leaf. This notification grants no cancellation authority and never
    /// cancels the real parent run or its sibling children.</summary>
    public void NotifyContinuationSourceCancellation(string cancelledRunId) =>
        Store.Admission.Execute(Store.AdmissionScope(cancelledRunId, WorkflowAdmissionOperation.Mutation), context =>
        { new WorkflowRuntime(this, context).NotifyContinuationSourceCancellationCore(cancelledRunId); return true; }).RequireValue();

    private void NotifyContinuationSourceCancellationCore(string cancelledRunId)
    {
        try
        {
        var cancelled = Store.Get(cancelledRunId);
        WorkflowRun? target = cancelled.PendingContinuationTarget is
            { Route: WorkflowContinuationRoute.ParentHost } ? cancelled : null;
        if (target is null && cancelled.CancelRequested &&
            cancelled.ContinuationFrames?.LastOrDefault() is
                { Route: WorkflowContinuationRoute.ParentHost,
                  Phase: WorkflowCommandFramePhase.AwaitingChild, Child: { } child })
            target = Store.Get(child.RunId);
        if (target is not null) Store.RequireMutable(target.Id);
        if (target?.PendingContinuationTarget is not
            { Route: WorkflowContinuationRoute.ParentHost } pending ||
            target.Effect?.Id != pending.EffectId ||
            target.Effect.State is not (WorkflowEffectState.Dispatched or
                WorkflowEffectState.Unknown)) return;
        var entry = WorkflowStore.HostEntries(target).SingleOrDefault(x =>
            x.RequestId == pending.RequestId && x.EffectId == pending.EffectId &&
            x.DependentSource == pending.Source);
        if (entry is null || !entry.CancellationRequested ||
            !pending.CancellationRequested) return;
        var source = pending.Source.RunId == target.Id ? target :
            Store.Get(pending.Source.RunId);
        var frame = source.ContinuationFrames?.SingleOrDefault(x =>
            x.Id == pending.Source.FrameId && x.Turn == pending.Source.Turn &&
            x.YieldSha256 == pending.Source.YieldSha256 &&
            x.Invocation.Effect.Id == pending.Source.EffectId &&
            x.Child?.RunId == target.Id && x.Child.EffectId == pending.EffectId);
        if (frame is null || !source.CancelRequested && !frame.CancellationRequested)
            return;
        if (hostInvocations.TryGetValue(pending.EffectId, out var token))
            try { token.Cancel(); }
            catch (ObjectDisposedException) { /* Durable cancellation remains authoritative. */ }
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            try { outputDiagnostic?.Invoke(new(cancelledRunId, new("cerebral.engine", "1"),
                "continuation.cancel.notification-unconfirmed",
                "Durable cancellation remains saved; the exact live leaf signal needs inspection.", true)); }
            catch { /* A diagnostic cannot alter durable cancellation. */ }
        }
    }

    /// <summary>Request cancellation of one exact linked target and its saved source chain.
    /// A dispatched or uncertain target retains its original receipt for reconciliation.</summary>
    public WorkflowHostCommandObservation? RequestContinuationCommandCancellation(string runId,
        string requestId) =>
        Store.Admission.Execute(Store.AdmissionScope(runId, WorkflowAdmissionOperation.Mutation),
            context => new WorkflowRuntime(this, context).RequestContinuationCommandCancellationCore(runId, requestId)).RequireValue();

    private WorkflowHostCommandObservation? RequestContinuationCommandCancellationCore(string runId,
        string requestId)
    {
        var observed = InspectContinuationCommand(runId, requestId);
        if (observed is null) return null;
        var current = Store.RequestContinuationCommandCancellation(runId, requestId);
        if (current.Effect?.Id == observed.Receipt.EffectId &&
            hostInvocations.TryGetValue(observed.Receipt.EffectId, out var token))
            try { token.Cancel(); } catch (ObjectDisposedException) { /* Durable intent wins. */ }
        return Store.InspectHostCommand(runId, requestId);
    }

    /// <summary>Admit only a fresh registered command on a Waiting child barrier. A stable
    /// caller intent is looked up before current provider checks, budget and run CAS.</summary>
    public WorkflowHostCommandReceipt SubmitHostCommand(WorkflowHostCommandRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SourceBaseRevision is not null || request.SourceDecisionSha256 is not null)
            throw new ArgumentException("A serial source decision is admitted only by the Engine's definition transition.", nameof(request));
        var admission = HostCommandAdmission ?? throw new WorkflowConflictException("Host command admission is unavailable.");
        admission.RequireLookupScope(request.OriginScope);
        var original = Store.FindHostCommandByIntent(request.OriginScope, request.IntentKey, request.ClientIntentSha256);
        if (original is not null)
        {
            if (original.Receipt.Origin != request.Origin ||
                !WorkflowStore.SameHostProvenance(original.Receipt.HostProvenance, request.HostProvenance))
                throw new WorkflowConflictException("Host intent key belongs to a different original caller.");
            var originalRun = Store.Get(original.Receipt.RunId);
            var entry = WorkflowStore.HostEntries(originalRun).Single(x => x.RequestId == original.Receipt.RequestId);
            admission.RequireReadScope(originalRun, entry.Origin);
            return original.Receipt;
        }
        var run = Store.Get(request.RunId);
        admission.RequireReadScope(run, request.Origin);
        if (!Registry.TryGetDefinition(run.Submission.DefinitionId, run.Submission.DefinitionVersion, out var definition) ||
            BindingFailure(run.Submission, definition.Descriptor.Id) is not null ||
            !Permitted(run.Submission, definition.Descriptor.RequiredCapabilities) ||
            !Registry.TryGetCommand(request.CommandId, request.CommandVersion, out var handler) ||
            BindingFailure(run.Submission, request.CommandId) is not null ||
            !Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
            throw new WorkflowConflictException("The accepted definition, registered command, binding or grants are unavailable.");
        WorkflowSchema.Validate(request.Arguments, handler.Descriptor.InputSchema);
        var stamp = admission.CaptureAdmissionStamp(run, request, handler.Descriptor);
        return Store.SubmitHostCommand(request, handler.Descriptor, stamp,
            (current, originalRequest, captured) => admission.MatchesAdmissionStamp(current, originalRequest, captured));
    }

    public WorkflowHostCommandObservation? InspectHostCommand(string runId, string requestId)
    {
        var admission = HostCommandAdmission ?? throw new WorkflowConflictException("Host command admission is unavailable.");
        var run = Store.Get(runId);
        var entry = WorkflowStore.HostEntries(run).SingleOrDefault(x => x.RequestId == requestId);
        if (entry is null) return null;
        admission.RequireLookupScope(entry.OriginScope);
        admission.RequireReadScope(run, entry.Origin);
        return Store.InspectHostCommand(runId, requestId);
    }

    public WorkflowHostCommandObservation? RequestHostCommandCancellation(string runId, string requestId) =>
        Store.Admission.Execute(Store.AdmissionScope(runId, WorkflowAdmissionOperation.Mutation),
            context => new WorkflowRuntime(this, context).RequestHostCommandCancellationCore(runId, requestId)).RequireValue();

    private WorkflowHostCommandObservation? RequestHostCommandCancellationCore(string runId, string requestId)
    {
        var observation = InspectHostCommand(runId, requestId);
        if (observation is null) return null;
        var current = Store.RequestHostCommandCancellation(runId, requestId);
        if (current.PendingHostCommand is { } pending && pending.RequestId == requestId &&
            hostInvocations.TryGetValue(pending.EffectId, out var token))
            try { token.Cancel(); } catch (ObjectDisposedException) { /* Persisted request remains authoritative. */ }
        return Store.InspectHostCommand(runId, requestId);
    }

    private async Task<WorkflowRun> ExecutePreparedCommandAsync(WorkflowRun run,
        CancellationToken cancellationToken)
    {
        Store.BeginProvider(run, "effect:" + run.Effect!.Id + ":1");
        var pending = run.PendingPreparedCommand!;
        var effect = run.Effect!;
        WorkflowRun Refuse(string reason)
        {
            try { return Store.RefusePreparedCommand(run.Id, effect.Id, reason); }
            catch (WorkflowConflictException) { return Store.Get(run.Id); }
        }
        if (pending.CancellationRequested)
            return Refuse("The original serial invocation was cancelled before dispatch.");
        if (CommandPreparationHost is not { } admission ||
            !Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var handler) ||
            BindingFailure(run.Submission, effect.CommandId) is not null ||
            !Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
            return Refuse("The original serial command binding or registered handler is unavailable before dispatch.");
        try
        {
            WorkflowSchema.Validate(effect.Arguments, handler.Descriptor.InputSchema);
            await admission.RequireCurrentDispatchAsync(run, pending, handler.Descriptor,
                cancellationToken).ConfigureAwait(false);
            var key = handler.GetFailureBudgetKey(new(effect.Id, run.Submission, effect.Arguments)
                { RunId = run.Id });
            if (key is not null && (!run.Submission.FailureLimits.TryGetValue(key, out var limit) ||
                run.FailedEffects.GetValueOrDefault(key) >= limit &&
                !WorkflowStore.HasAvailablePreparedPermit(run, key)))
                return Refuse("The original serial command's accepted failed-attempt budget is unavailable.");
            var currentWindow = WorkflowStore.InitialExecutionWindow(run.Submission,
                run.ActiveMilliseconds, handler.Descriptor.TimeoutSeconds);
            var executionWindow = Math.Min(currentWindow, pending.MaximumExecutionMilliseconds);
            if (executionWindow < 1)
                return Refuse("The serial command's continuation no longer has its admitted time window.");
            var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == pending.RequestId);
            var request = new WorkflowHostCommandRequest(entry.OriginScope, entry.IntentKey,
                entry.ClientIntentSha256, run.Id, entry.SourceBaseRevision!.Value, entry.Origin,
                effect.CommandId, effect.CommandVersion, effect.Arguments)
            {
                HostProvenance = entry.HostProvenance?.Clone(),
                SourceBaseRevision = entry.SourceBaseRevision,
                SourceDecisionSha256 = entry.SourceDecisionSha256
            };
            cancellationToken.ThrowIfCancellationRequested();
            if (handler is IWorkflowResumableCommandHandler resumable)
                return await DispatchPreparedOriginalResumableAsync(run, handler, resumable,
                    (int)executionWindow, key,
                    current => admission.MatchesAdmissionStamp(current, request,
                        entry.SourceDecisionSha256!, pending.AdmissionStamp),
                    current => current.PendingPreparedCommand?.EffectId == effect.Id,
                    "The original serial command failed admission before provider dispatch.",
                    Refuse, cancellationToken).ConfigureAwait(false);
            run = engine is null
                ? Store.DispatchEffect(run.Id, run.Revision, (int)executionWindow, key,
                    current => admission.MatchesAdmissionStamp(current, request,
                        entry.SourceDecisionSha256!, pending.AdmissionStamp))
                : engine.Dispatch(() => Store.DispatchEffect(run.Id, run.Revision,
                    (int)executionWindow, key,
                    current => admission.MatchesAdmissionStamp(current, request,
                        entry.SourceDecisionSha256!, pending.AdmissionStamp)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Interrupted(run); }
        catch (EnginePausedException) { return YieldForEnginePause(run); }
        catch (WorkflowConflictException)
        {
            var current = Store.Get(run.Id);
            return current.Status == WorkflowStatus.Running &&
                current.PendingPreparedCommand?.EffectId == effect.Id &&
                current.Effect is { State: WorkflowEffectState.Prepared }
                    ? Refuse("The original serial admission changed before provider dispatch.") : current;
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return Refuse("The original serial command failed admission before provider dispatch."); }

        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!hostInvocations.TryAdd(effect.Id, invocation))
            return Hold(run, "The original serial invocation is already active; inspect its saved effect.");
        try
        {
            var current = Store.Get(run.Id);
            if (current.CancelRequested || current.PendingPreparedCommand?.CancellationRequested == true)
                invocation.Cancel();
            var result = await InvokeAsync(handler, run, reconcile: false,
                invocation.Token).ConfigureAwait(false);
            return await CommitResultAsync(run, result.Result, result.ElapsedMilliseconds).ConfigureAwait(false);
        }
        finally { hostInvocations.TryRemove(effect.Id, out _); }
    }

    private async Task<WorkflowRun> ExecutePreparedHostCommandAsync(WorkflowRun run, CancellationToken cancellationToken)
    {
        Store.BeginProvider(run, "effect:" + run.Effect!.Id + ":1");
        var pending = run.PendingHostCommand!;
        var effect = run.Effect!;
        WorkflowRun Refuse(string reason)
        {
            try { return Store.RefusePreparedHostCommand(run.Id, effect.Id, reason); }
            catch (WorkflowConflictException) { return Store.Get(run.Id); }
        }
        if (pending.CancellationRequested) return Refuse("Host invocation was cancelled before dispatch.");
        if (HostCommandAdmission is not { } admission ||
            !Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var handler) ||
            BindingFailure(run.Submission, effect.CommandId) is not null ||
            !Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
            return Refuse("The original host command binding or registered handler is unavailable before dispatch.");
        try
        {
            WorkflowSchema.Validate(effect.Arguments, handler.Descriptor.InputSchema);
            await admission.RequireCurrentDispatchAsync(run, pending, handler.Descriptor, cancellationToken).ConfigureAwait(false);
            var key = handler.GetFailureBudgetKey(new(effect.Id, run.Submission, effect.Arguments) { RunId = run.Id });
            if (key is not null && (!run.Submission.FailureLimits.TryGetValue(key, out var limit) ||
                run.FailedEffects.GetValueOrDefault(key) >= limit && !WorkflowStore.HasAvailablePreparedPermit(run, key)))
                return Refuse("The original command's accepted failed-attempt budget is unavailable.");
            var remaining = run.Submission.ActiveTimeLimitSeconds * 1000L - run.ActiveMilliseconds;
            if (remaining - Math.Min(remaining, handler.Descriptor.TimeoutSeconds * 1000L) <
                WorkflowStore.HostContinuationMilliseconds)
                return Refuse("The original continuation no longer has its admitted time window.");
            var original = WorkflowStore.HostEntries(run).Last();
            var request = new WorkflowHostCommandRequest(original.OriginScope, original.IntentKey,
                original.ClientIntentSha256, run.Id, original.AcceptedRunRevision - 1,
                original.Origin, effect.CommandId, effect.CommandVersion, effect.Arguments)
                { HostProvenance = original.HostProvenance?.Clone() };
            cancellationToken.ThrowIfCancellationRequested();
            if (handler is IWorkflowResumableCommandHandler resumable)
                return await DispatchPreparedOriginalResumableAsync(run, handler, resumable,
                    (int)Math.Min(remaining, handler.Descriptor.TimeoutSeconds * 1000L), key,
                    current => admission.MatchesAdmissionStamp(current, request,
                        pending.AdmissionStamp),
                    current => current.PendingHostCommand?.EffectId == effect.Id,
                    "The original host command failed admission before provider dispatch.",
                    Refuse, cancellationToken).ConfigureAwait(false);
            run = engine is null ? Store.DispatchEffect(run.Id, run.Revision,
                (int)Math.Min(remaining, handler.Descriptor.TimeoutSeconds * 1000L), key,
                current => admission.MatchesAdmissionStamp(current, request, pending.AdmissionStamp))
                : engine.Dispatch(() => Store.DispatchEffect(run.Id, run.Revision,
                    (int)Math.Min(remaining, handler.Descriptor.TimeoutSeconds * 1000L), key,
                    current => admission.MatchesAdmissionStamp(current, request, pending.AdmissionStamp)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Interrupted(run); }
        catch (EnginePausedException) { return YieldForEnginePause(run); }
        catch (WorkflowConflictException)
        {
            var current = Store.Get(run.Id);
            return current.Status == WorkflowStatus.Running &&
                current.PendingHostCommand?.EffectId == effect.Id &&
                current.Effect is { State: WorkflowEffectState.Prepared }
                    ? Refuse("The original host admission changed before provider dispatch.") : current;
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return Refuse("The original host command failed admission before provider dispatch."); }

        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!hostInvocations.TryAdd(effect.Id, invocation))
            return Hold(run, "The original host invocation is already active; its outcome is uncertain.");
        try
        {
            var current = Store.Get(run.Id);
            if (current.CancelRequested || current.PendingHostCommand?.CancellationRequested == true)
                invocation.Cancel();
            var result = await InvokeAsync(handler, run, reconcile: false, invocation.Token).ConfigureAwait(false);
            return await CommitResultAsync(run, result.Result, result.ElapsedMilliseconds).ConfigureAwait(false);
        }
        finally { hostInvocations.TryRemove(effect.Id, out _); }
    }

    private async Task<WorkflowRun> ExecutePreparedInitialHostOperationAsync(WorkflowRun run,
        CancellationToken cancellationToken)
    {
        Store.BeginProvider(run, "effect:" + run.Effect!.Id + ":1");
        var marker = run.Submission.InitialHostOperation!;
        var effect = run.Effect!;
        WorkflowRun Refuse(string reason)
        {
            try { return Store.RefusePreparedInitialHostOperation(run.Id, effect.Id, reason); }
            catch (WorkflowConflictException) { return Store.Get(run.Id); }
        }
        var entry = WorkflowStore.HostEntries(run).SingleOrDefault(x => x.RequestId == marker.HostRequestId);
        if (entry is null || entry.EffectId != effect.Id)
            return Hold(run, "The original initial host intent is unavailable.");
        if (entry.CancellationRequested) return Refuse("Initial host invocation was cancelled before dispatch.");
        if (InitialHostCommandAdmission is not { } admission ||
            !Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var handler) ||
            BindingFailure(run.Submission, effect.CommandId) is not null ||
            !Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
            return Refuse("The original initial command binding or registered handler is unavailable before dispatch.");
        try
        {
            WorkflowSchema.Validate(effect.Arguments, handler.Descriptor.InputSchema);
            await admission.RequireCurrentDispatchAsync(run, marker, handler.Descriptor,
                cancellationToken).ConfigureAwait(false);
            var key = handler.GetFailureBudgetKey(new(effect.Id, run.Submission, effect.Arguments)
                { RunId = run.Id });
            if (key is not null && (!run.Submission.FailureLimits.TryGetValue(key, out var limit) ||
                run.FailedEffects.GetValueOrDefault(key) >= limit &&
                !WorkflowStore.HasAvailablePreparedPermit(run, key)))
                return Refuse("The initial command's accepted failed-attempt budget is unavailable.");
            var executionWindow = WorkflowStore.InitialExecutionWindow(run.Submission,
                run.ActiveMilliseconds, handler.Descriptor.TimeoutSeconds);
            if (executionWindow < 1)
                return Refuse("The original continuation no longer has its admitted time window.");
            cancellationToken.ThrowIfCancellationRequested();
            if (handler is IWorkflowResumableCommandHandler resumable)
                return await DispatchPreparedOriginalResumableAsync(run, handler, resumable,
                    (int)executionWindow, key,
                    current => current.Submission.InitialHostOperation is { } retained &&
                        retained.EffectId == effect.Id &&
                        admission.MatchesAdmissionStamp(current, retained,
                            marker.AdmissionStamp),
                    current => current.Submission.InitialHostOperation?.EffectId == effect.Id,
                    "The original initial host command failed admission before provider dispatch.",
                    Refuse, cancellationToken).ConfigureAwait(false);
            run = engine is null ? Store.DispatchEffect(run.Id, run.Revision,
                (int)executionWindow, key,
                current => current.Submission.InitialHostOperation is { } retained &&
                    retained.EffectId == effect.Id &&
                    admission.MatchesAdmissionStamp(current, retained, marker.AdmissionStamp))
                : engine.Dispatch(() => Store.DispatchEffect(run.Id, run.Revision,
                    (int)executionWindow, key,
                    current => current.Submission.InitialHostOperation is { } retained &&
                        retained.EffectId == effect.Id &&
                        admission.MatchesAdmissionStamp(current, retained, marker.AdmissionStamp)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Interrupted(run); }
        catch (EnginePausedException) { return YieldForEnginePause(run); }
        catch (WorkflowConflictException)
        {
            var current = Store.Get(run.Id);
            return current.Status == WorkflowStatus.Running &&
                current.Submission.InitialHostOperation?.EffectId == effect.Id &&
                current.Effect is { State: WorkflowEffectState.Prepared }
                    ? Refuse("The original initial host admission changed before provider dispatch.") : current;
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return Refuse("The original initial host command failed admission before provider dispatch."); }

        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!hostInvocations.TryAdd(effect.Id, invocation))
            return Hold(run, "The original initial invocation is already active; its outcome is uncertain.");
        try
        {
            var current = Store.Get(run.Id);
            var retained = WorkflowStore.HostEntries(current).Single(x => x.RequestId == marker.HostRequestId);
            if (current.CancelRequested || retained.CancellationRequested) invocation.Cancel();
            var result = await InvokeAsync(handler, run, reconcile: false,
                invocation.Token).ConfigureAwait(false);
            return await CommitResultAsync(run, result.Result, result.ElapsedMilliseconds).ConfigureAwait(false);
        }
        finally { hostInvocations.TryRemove(effect.Id, out _); }
    }

    private async Task<WorkflowRun> ExecutePreparedAsync(WorkflowRun run, CancellationToken cancellationToken)
    {
        Store.BeginProvider(run, "effect:" + run.Effect!.Id + ":1");
        var effect = run.Effect!;
        if (!Registry.TryGetCommand(effect.CommandId, effect.CommandVersion, out var handler))
            return Hold(run, "The exact command version is unavailable. Restore its module before resuming.");
        if (BindingFailure(run.Submission, effect.CommandId) is { } bindingFailure)
            return Hold(run, bindingFailure);
        if (!Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
            return Hold(run, "Current and saved capability grants do not allow this command.");
        if (handler is IWorkflowResumableCommandHandler resumable)
            return await ExecutePreparedResumableAsync(run, handler, resumable,
                cancellationToken).ConfigureAwait(false);
        var remaining = run.Submission.ActiveTimeLimitSeconds * 1000L - run.ActiveMilliseconds;
        if (remaining < 1) return Hold(run, "The active execution time budget is exhausted. Start a new authorized request to continue.");
        try
        {
            WorkflowSchema.Validate(effect.Arguments, handler.Descriptor.InputSchema);
            if (handler is IContextProviderCommandHandler contextProvider)
                _ = ContextProviderNormalizer.ReadRequest(contextProvider.Provider, effect.Arguments);
            var key = handler.GetFailureBudgetKey(new(effect.Id, run.Submission, effect.Arguments) { RunId = run.Id });
            if (key is not null && (!run.Submission.FailureLimits.TryGetValue(key, out var limit) ||
                run.FailedEffects.GetValueOrDefault(key) >= limit &&
                !WorkflowStore.HasAvailablePreparedPermit(run, key)))
                return Hold(run, "The command's failed-attempt limit has been reached or was not admitted. User intervention is required.");
            cancellationToken.ThrowIfCancellationRequested();
            run = engine is null ? Store.DispatchEffect(run.Id, run.Revision,
                (int)Math.Min(remaining, handler.Descriptor.TimeoutSeconds * 1000L), key)
                : engine.Dispatch(() => Store.DispatchEffect(run.Id, run.Revision,
                    (int)Math.Min(remaining, handler.Descriptor.TimeoutSeconds * 1000L), key));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Interrupted(run); }
        catch (EnginePausedException) { return YieldForEnginePause(run); }
        catch (WorkflowConflictException) { return Store.Get(run.Id); }
        catch (Exception error) when (IsOrdinaryFailure(error)) { return Fail(run, error); }

        var result = await InvokeAsync(handler, run, reconcile: false, cancellationToken).ConfigureAwait(false);
        return await CommitResultAsync(run, result.Result, result.ElapsedMilliseconds).ConfigureAwait(false);
    }

    // The original serial, Waiting and initial admissions each retain their own host matcher.
    // An opted-in handler also needs its actual code binding committed with dispatch, before Start.
    private async Task<WorkflowRun> DispatchPreparedOriginalResumableAsync(WorkflowRun run,
        IWorkflowCommandHandler registered, IWorkflowResumableCommandHandler resumable,
        int executionMilliseconds, string? failureBudgetKey,
        Func<WorkflowRun, bool> originalHostAdmission,
        Func<WorkflowRun, bool> stillOriginalPrepared, string refusalReason,
        Func<string, WorkflowRun> refuse, CancellationToken cancellationToken)
    {
        var host = CommandContinuationHost;
        if (host is null) return refuse(refusalReason);
        var effect = run.Effect!;
        var dispatched = false;
        try
        {
            using var turnScope = host.BeginCommandTurn(run, registered, turn: 1, resume: false);
            var captured = host.CaptureOriginalBinding(run, registered, registered.Descriptor);
            cancellationToken.ThrowIfCancellationRequested();
            run = engine is null
                ? Store.DispatchResumableEffect(run.Id, run.Revision, executionMilliseconds,
                    failureBudgetKey, captured.Binding,
                    current => host.MatchesOriginalBindingStamp(current, registered,
                        captured.Binding, captured.Stamp), originalHostAdmission)
                : engine.Dispatch(() => Store.DispatchResumableEffect(run.Id, run.Revision,
                    executionMilliseconds, failureBudgetKey, captured.Binding,
                    current => host.MatchesOriginalBindingStamp(current, registered,
                        captured.Binding, captured.Stamp), originalHostAdmission));
            dispatched = true;
            return await RunContinuationTurnAsync(run, registered, resumable, turn: 1,
                resumed: null, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return Interrupted(run); }
        catch (EnginePausedException)
        { return dispatched ? Hold(Store.Get(run.Id), WorkflowStore.InterruptedWaitReason) :
            YieldForEnginePause(run); }
        catch (WorkflowConflictException)
        {
            var current = Store.Get(run.Id);
            return !dispatched && current.Status == WorkflowStatus.Running &&
                current.Effect is { State: WorkflowEffectState.Prepared } &&
                current.Effect.Id == effect.Id && stillOriginalPrepared(current)
                    ? refuse(refusalReason) : current;
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            var current = Store.Get(run.Id);
            return !dispatched && current.Status == WorkflowStatus.Running &&
                current.Effect is { State: WorkflowEffectState.Prepared } &&
                current.Effect.Id == effect.Id && stillOriginalPrepared(current)
                    ? refuse(refusalReason)
                    : Hold(current, "The original resumable command requires exact outcome inspection.");
        }
    }

    private async Task<WorkflowRun> ExecutePreparedResumableAsync(WorkflowRun run,
        IWorkflowCommandHandler registered, IWorkflowResumableCommandHandler resumable,
        CancellationToken cancellationToken)
    {
        Store.BeginProvider(run, "effect:" + run.Effect!.Id + ":1");
        var host = CommandContinuationHost;
        if (host is null) return Hold(run, "The registered continuation host is unavailable before dispatch.");
        var effect = run.Effect!;
        try
        {
            WorkflowSchema.Validate(effect.Arguments, registered.Descriptor.InputSchema);
            using var turnScope = host.BeginCommandTurn(run, registered, turn: 1, resume: false);
            var captured = host.CaptureOriginalBinding(run, registered, registered.Descriptor);
            var key = registered.GetFailureBudgetKey(new(effect.Id, run.Submission, effect.Arguments)
                { RunId = run.Id });
            var remaining = run.Submission.ActiveTimeLimitSeconds * 1000L - run.ActiveMilliseconds;
            var cap = Math.Min(remaining - WorkflowStore.HostContinuationMilliseconds,
                registered.Descriptor.TimeoutSeconds * 1000L);
            if (cap < 1) return Hold(run, "The original command has no bounded continuation window.");
            cancellationToken.ThrowIfCancellationRequested();
            run = engine is null
                ? Store.DispatchResumableEffect(run.Id, run.Revision, (int)cap, key,
                    captured.Binding, current => host.MatchesOriginalBindingStamp(
                        current, registered, captured.Binding, captured.Stamp))
                : engine.Dispatch(() => Store.DispatchResumableEffect(run.Id, run.Revision,
                    (int)cap, key, captured.Binding,
                    current => host.MatchesOriginalBindingStamp(current, registered,
                        captured.Binding, captured.Stamp)));
            return await RunContinuationTurnAsync(run, registered, resumable, turn: 1,
                resumed: null, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Interrupted(run); }
        catch (EnginePausedException) { return YieldForEnginePause(run); }
        catch (WorkflowConflictException) { return Store.Get(run.Id); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return Hold(run, "The original resumable handler or its binding is unavailable before dispatch."); }
    }

    private async Task<WorkflowRun> ExecutePreparedContinuationTargetAsync(WorkflowRun run,
        CancellationToken cancellationToken)
    {
        Store.BeginProvider(run, "effect:" + run.Effect!.Id + ":1");
        var host = CommandContinuationHost;
        var pending = run.PendingContinuationTarget!;
        var effect = run.Effect!;
        if (pending.CancellationRequested)
            return Store.RefusePreparedContinuationTarget(run.Id, pending.RequestId,
                "Invocation cancellation before dispatch.", cancellationRequested: true);
        if (host is null || !Registry.TryGetCommand(effect.CommandId,
                effect.CommandVersion, out var handler))
            return Store.RefusePreparedContinuationTarget(run.Id, pending.RequestId,
                "The exact registered target is unavailable before dispatch.");
        var source = pending.Source.RunId == run.Id ? run : Store.Get(pending.Source.RunId);
        var frame = source.ContinuationFrames?.SingleOrDefault(x =>
            x.Id == pending.Source.FrameId && x.Invocation.Effect.Id == pending.Source.EffectId &&
            x.Turn == pending.Source.Turn && x.YieldSha256 == pending.Source.YieldSha256);
        if (frame is null || frame.Child?.EffectId != effect.Id ||
            BindingFailure(source.Submission, effect.CommandId) is not null ||
            BindingFailure(run.Submission, effect.CommandId) is not null ||
            !Permitted(source.Submission, handler.Descriptor.RequiredCapabilities) ||
            !Permitted(run.Submission, handler.Descriptor.RequiredCapabilities))
            return Store.RefusePreparedContinuationTarget(run.Id, pending.RequestId,
                "The original source or target binding is unavailable before dispatch.");
        try
        {
            try { WorkflowSchema.Validate(effect.Arguments, handler.Descriptor.InputSchema); }
            catch (Exception error) when (IsOrdinaryFailure(error))
            { return Store.RefusePreparedContinuationTarget(run.Id, pending.RequestId,
                "The exact target arguments do not meet the retained registered schema."); }
            await host.RequireCurrentDispatchAsync(source, run, frame,
                handler.Descriptor, cancellationToken).ConfigureAwait(false);
            var entry = WorkflowStore.HostEntries(run).Single(x => x.RequestId == pending.RequestId);
            var request = new WorkflowHostCommandRequest(entry.OriginScope, entry.IntentKey,
                entry.ClientIntentSha256, run.Id, run.Revision, entry.Origin,
                effect.CommandId, effect.CommandVersion, effect.Arguments)
            { HostProvenance = entry.HostProvenance?.Clone() };
            var admission = new WorkflowContinuationAdmission(pending.Route, request,
                pending.AdmissionStamp);
            var resumable = handler as IWorkflowResumableCommandHandler;
            using var turnScope = resumable is null ? null :
                host.BeginCommandTurn(run, handler, turn: 1, resume: false);
            var captured = resumable is null ? null :
                host.CaptureOriginalBinding(run, handler, handler.Descriptor);
            var key = handler.GetFailureBudgetKey(new(effect.Id, run.Submission, effect.Arguments)
                { RunId = run.Id });
            cancellationToken.ThrowIfCancellationRequested();
            run = engine is null
                ? Store.DispatchContinuationTarget(run.Id, run.Revision, effect.Id, key,
                    captured?.Binding, (actualSource, actualTarget, actualFrame) =>
                        host.MatchesAdmissionStamp(actualSource, actualTarget, admission,
                            actualFrame.YieldSha256) &&
                        (captured is null || host.MatchesOriginalBindingStamp(actualTarget,
                            handler, captured.Binding, captured.Stamp)))
                : engine.Dispatch(() => Store.DispatchContinuationTarget(run.Id, run.Revision,
                    effect.Id, key, captured?.Binding,
                    (actualSource, actualTarget, actualFrame) =>
                        host.MatchesAdmissionStamp(actualSource, actualTarget, admission,
                            actualFrame.YieldSha256) &&
                        (captured is null || host.MatchesOriginalBindingStamp(actualTarget,
                            handler, captured.Binding, captured.Stamp))));
            if (resumable is not null)
                return await RunContinuationTurnAsync(run, handler, resumable, turn: 1,
                    resumed: null, cancellationToken).ConfigureAwait(false);
            return await RunOrdinaryContinuationTargetAsync(run, handler,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return Interrupted(run); }
        catch (EnginePausedException) { return YieldForEnginePause(run); }
        catch (WorkflowConflictException)
        {
            var current = Store.Get(run.Id);
            if (current.Revision != run.Revision ||
                current.PendingContinuationTarget != pending ||
                current.Effect is null || current.Effect.Id != effect.Id ||
                current.Effect.State != WorkflowEffectState.Prepared)
                return current;
            // A pure admission refusal can leave the same Prepared target at the same
            // revision. Settle that proven no-dispatch decision instead of retrying it.
            try
            {
                return Store.RefusePreparedContinuationTarget(current.Id,
                    pending.RequestId,
                    "The captured continuation admission changed before dispatch.");
            }
            catch (WorkflowConflictException)
            {
                current = Store.Get(run.Id);
                if (current.Revision != run.Revision ||
                    current.PendingContinuationTarget != pending ||
                    current.Effect is null || current.Effect.Id != effect.Id ||
                    current.Effect.State != WorkflowEffectState.Prepared)
                    return current;
                return Hold(current,
                    "The original Prepared target needs source-linkage inspection.");
            }
        }
        catch (WorkflowCommandPreparationUnavailableException)
        { return Store.RefusePreparedContinuationTarget(run.Id, pending.RequestId,
            "The exact target was refused before dispatch."); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return Hold(Store.Get(run.Id), "The original continuation target failed admission before dispatch."); }
    }

    private WorkflowContinuationChildOutcome ReadContinuationChild(WorkflowCommandFrame frame,
        IWorkflowCommandContinuationHost host)
    {
        if (frame.UnadmittedCode is { } code && frame.Child is null)
            return new WorkflowContinuationUnadmitted(code);
        if (frame.Child is not { } childRef || frame.UnadmittedCode is not null)
            throw new WorkflowConflictException("The saved continuation has no coherent child outcome.");
        var target = Store.Get(childRef.RunId);
        host.RequireReadScope(target, frame.Identity?.Origin ??
            throw new WorkflowConflictException("The accepted child lost its original intent identity."));
        var observed = Store.InspectHostCommand(childRef.RunId, childRef.RequestId);
        if (observed?.Receipt.EffectId != childRef.EffectId ||
            observed.Receipt.IntentSha256 != childRef.IntentSha256 ||
            observed.Outcome is not (WorkflowEffectState.Succeeded or WorkflowEffectState.Failed or
                WorkflowEffectState.Cancelled or WorkflowEffectState.RejectedBeforeDispatch))
            throw new WorkflowConflictException("The exact original child outcome is not confirmed.");
        return new WorkflowContinuationAccepted(observed);
    }

    private async Task<MeasuredResult> InvokeOriginalPhaseReconciliationAsync(
        IWorkflowResumablePhaseReconciliationHandler handler, WorkflowRun source,
        CancellationToken cancellationToken)
    {
        var effect = source.Effect ??
            throw new WorkflowConflictException("The exact uncertain original effect is missing.");
        var frame = source.ContinuationFrames?.LastOrDefault(x =>
            x.Invocation.Effect.Id == effect.Id && x.Phase == WorkflowCommandFramePhase.Resuming);
        var phaseTurn = frame is null ? 1 : frame.Turn + 1;
        var cap = frame is null
            ? Math.Min(60_000, handler.Descriptor.TimeoutSeconds * 1000L)
            : Math.Min(60_000, Math.Min(frame.Yield.RecoveryMaximumMilliseconds -
                frame.RecoveryUsedMilliseconds,
                source.ContinuationAccounting?.AllowanceMilliseconds ?? 0));
        if (cap < 1)
            throw new WorkflowConflictException("The exact original phase has no saved receipt recovery allowance.");
        var context = new WorkflowCommandContext(effect.Id, source.Submission,
            effect.Arguments) { RunId = source.Id, PreviousEffect = effect };
        WorkflowCommandResumeContext? resume = null;
        if (frame is not null)
        {
            var host = CommandContinuationHost ??
                throw new WorkflowConflictException("The original phase host is unavailable.");
            resume = new WorkflowCommandResumeContext(context, frame.Yield.State.Clone(),
                ReadContinuationChild(frame, host), phaseTurn);
        }
        var started = Stopwatch.GetTimestamp();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(cap));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            var result = await handler.ReconcilePhaseAsync(
                new(context, phaseTurn, resume), linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (result is null || result.State is not (WorkflowEffectState.Succeeded or
                WorkflowEffectState.Failed or WorkflowEffectState.Cancelled or WorkflowEffectState.Unknown) ||
                result.State == WorkflowEffectState.Succeeded && result.Data is null ||
                result.Error?.Length > 4096 || result.ProviderReceiptId?.Length > 512)
                result = new(WorkflowEffectState.Unknown,
                    Error: "The original phase receipt was invalid or unconfirmed.");
            if (result.Data is { } data)
                try { WorkflowSchema.Validate(data, handler.Descriptor.OutputSchema); }
                catch (Exception error) when (IsOrdinaryFailure(error))
                { result = new(WorkflowEffectState.Unknown,
                    Error: "The original phase receipt did not match its retained schema."); }
            return new(result, Math.Max(1,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw; }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            return new(new(WorkflowEffectState.Unknown,
                Error: "The original phase receipt remains uncertain."),
                Math.Max(1, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        }
    }

    private async Task<WorkflowRun> ResumeContinuationAsync(WorkflowRun run,
        WorkflowCommandFrame frame, CancellationToken cancellationToken)
    {
        Store.BeginProvider(run, "resume:" + run.Effect!.Id + ":" + (run.ContinuationFrames?.LastOrDefault()?.Turn ?? 0));
        var host = CommandContinuationHost;
        var effect = run.Effect!;
        if (host is null || !Registry.TryGetCommand(effect.CommandId,
                effect.CommandVersion, out var registered) ||
            registered is not IWorkflowResumableCommandHandler resumable ||
            BindingFailure(run.Submission, effect.CommandId) is not null ||
            !Permitted(run.Submission, registered.Descriptor.RequiredCapabilities))
            return Hold(run, "The exact original resumable command or its current binding is unavailable.");
        try
        {
            // The actual loaded original command owns the read scope. Acquire its counted
            // lifetime before inspecting the saved child, and keep it through Resume commit.
            using var turnScope = host.BeginCommandTurn(run, registered,
                frame.Turn + 1, resume: true);
            WorkflowContinuationChildOutcome child;
            try { child = ReadContinuationChild(frame, host); }
            catch (Exception error) when (IsOrdinaryFailure(error))
            { return Hold(run, "The original child receipt is not confirmed in this source scope."); }
            await host.RequireResumeAsync(run, frame, child, cancellationToken).ConfigureAwait(false);
            if (frame.Phase == WorkflowCommandFramePhase.ResumeReady)
                run = Store.ClaimContinuationResume(run.Id, run.Revision, frame.Id,
                    effect.Id, frame.Turn);
            var originalContext = new WorkflowCommandContext(effect.Id,
                run.Submission, effect.Arguments) { RunId = run.Id };
            var context = new WorkflowCommandResumeContext(originalContext,
                frame.Yield.State.Clone(), child, frame.Turn + 1);
            return await RunContinuationTurnAsync(run, registered, resumable,
                frame.Turn + 1, context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return Interrupted(run); }
        catch (EnginePausedException) { return YieldForEnginePause(run); }
        catch (WorkflowConflictException) { return Store.Get(run.Id); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return Hold(Store.Get(run.Id), "The exact original code or saved Resume window is unavailable."); }
    }

    private async Task<WorkflowRun> RunContinuationTurnAsync(WorkflowRun run,
        IWorkflowCommandHandler registered, IWorkflowResumableCommandHandler resumable,
        int turn, WorkflowCommandResumeContext? resumed, CancellationToken cancellationToken)
    {
        var effect = run.Effect!;
        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!continuationPhases.TryAdd(effect.Id, (invocation, run)))
            return Hold(run, "The exact continuation phase is already active; inspect its original result.");
        if (!hostInvocations.TryAdd(effect.Id, invocation))
        {
            continuationPhases.TryRemove(effect.Id, out _);
            return Hold(run, "The exact continuation effect is already active; inspect its original result.");
        }
        try
        {
            var current = Store.Get(run.Id);
            if (current.Effect?.Id != effect.Id ||
                current.Effect.State != WorkflowEffectState.Dispatched)
                return current;
            if (resumed is null
                ? ContinuationInvocationCancellationRequested(current, effect.Id)
                : current.CancelRequested ||
                    ContinuationCancellationAdvanced(run, current, effect.Id))
                invocation.Cancel();
            return await RunContinuationTurnCoreAsync(run, registered, resumable, turn,
                resumed, invocation.Token, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            hostInvocations.TryRemove(effect.Id, out _);
            continuationPhases.TryRemove(effect.Id, out _);
        }
    }

    private async Task<WorkflowRun> RunOrdinaryContinuationTargetAsync(WorkflowRun run,
        IWorkflowCommandHandler handler, CancellationToken cancellationToken)
    {
        var effect = run.Effect!;
        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!hostInvocations.TryAdd(effect.Id, invocation))
            return Hold(run, "The exact continuation target is already active; inspect its original result.");
        try
        {
            var current = Store.Get(run.Id);
            if (current.Effect?.Id != effect.Id ||
                current.Effect.State != WorkflowEffectState.Dispatched)
                return current;
            if (ContinuationInvocationCancellationRequested(current, effect.Id))
                invocation.Cancel();
            var result = await InvokeAsync(handler, run, reconcile: false,
                invocation.Token).ConfigureAwait(false);
            return await CommitResultAsync(run, result.Result,
                result.ElapsedMilliseconds).ConfigureAwait(false);
        }
        finally { hostInvocations.TryRemove(effect.Id, out _); }
    }

    // Cancellation authority was persisted before notification. Read the exact current effect
    // after registration so a request that won before TryAdd still reaches this one handler.
    private static bool ContinuationInvocationCancellationRequested(WorkflowRun run, string effectId) =>
        run.CancelRequested ||
        run.PendingPreparedCommand is { CancellationRequested: true } prepared &&
            prepared.EffectId == effectId ||
        run.PendingHostCommand is { CancellationRequested: true } waiting &&
            waiting.EffectId == effectId ||
        run.PendingContinuationTarget is { CancellationRequested: true } target &&
            target.EffectId == effectId ||
        run.ContinuationFrames?.Any(frame => frame.Invocation.Effect.Id == effectId &&
            frame.CancellationRequested) == true ||
        WorkflowStore.HostEntries(run).Any(entry => entry.EffectId == effectId &&
            entry.CancellationRequested);

    // A cleanly yielded ancestor may already carry a scoped cancellation when its known
    // child becomes ready. That saved intent is Resume input; only a later control change
    // cancels this newly claimed pure phase before its callback starts.
    private static bool ContinuationCancellationAdvanced(WorkflowRun before,
        WorkflowRun current, string effectId)
    {
        if (!before.CancelRequested && current.CancelRequested) return true;
        if (current.PendingPreparedCommand is { CancellationRequested: true } prepared &&
            prepared.EffectId == effectId &&
            before.PendingPreparedCommand?.CancellationRequested != true) return true;
        if (current.PendingHostCommand is { CancellationRequested: true } waiting &&
            waiting.EffectId == effectId &&
            before.PendingHostCommand?.CancellationRequested != true) return true;
        if (current.PendingContinuationTarget is { CancellationRequested: true } target &&
            target.EffectId == effectId &&
            before.PendingContinuationTarget?.CancellationRequested != true) return true;
        if (current.ContinuationFrames?.Any(frame =>
            frame.Invocation.Effect.Id == effectId && frame.CancellationRequested &&
            before.ContinuationFrames?.Any(saved => saved.Id == frame.Id &&
                saved.CancellationRequested) != true) == true) return true;
        return WorkflowStore.HostEntries(current).Any(entry =>
            entry.EffectId == effectId && entry.CancellationRequested &&
            !WorkflowStore.HostEntries(before).Any(saved =>
                saved.RequestId == entry.RequestId && saved.EffectId == effectId &&
                saved.CancellationRequested));
    }

    private async Task<WorkflowRun> RunContinuationTurnCoreAsync(WorkflowRun run,
        IWorkflowCommandHandler registered, IWorkflowResumableCommandHandler resumable,
        int turn, WorkflowCommandResumeContext? resumed, CancellationToken executionToken,
        CancellationToken commitToken)
    {
        var effect = run.Effect!;
        var started = Stopwatch.GetTimestamp();
        var cap = resumed is null ? effect.ReservedExecutionMilliseconds :
            Math.Min(effect.ReservedExecutionMilliseconds,
                resumed.State.ValueKind == JsonValueKind.Undefined ? 0 :
                run.ContinuationFrames?.LastOrDefault() is { } savedTurn
                    ? savedTurn.InterruptedResumeCharged
                        ? Math.Min(savedTurn.Yield.RecoveryMaximumMilliseconds -
                            savedTurn.RecoveryUsedMilliseconds,
                            run.ContinuationAccounting?.AllowanceMilliseconds ?? 0)
                        : savedTurn.Yield.ResumeMaximumMilliseconds
                    : 0);
        if (cap < 1) return Hold(run, "The saved command turn has no remaining time window.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(cap));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(executionToken, timeout.Token);
        WorkflowCommandTurn turnResult;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            var context = new WorkflowCommandContext(effect.Id, run.Submission, effect.Arguments)
                { RunId = run.Id };
            turnResult = resumed is null
                ? await resumable.StartAsync(context, linked.Token).ConfigureAwait(false)
                : await resumable.ResumeAsync(resumed, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (executionToken.IsCancellationRequested)
        { return Interrupted(run); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            // The original effect has escaped. Never treat a late or interrupted turn as
            // a fresh admission; retain its uncertain identity for original reconciliation.
            return await CommitResultAsync(run, new(WorkflowEffectState.Unknown,
                Error: "The original resumable turn did not return a confirmed result."),
                Math.Max(1, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds)).ConfigureAwait(false);
        }
        var elapsed = Math.Max(1, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        if (turnResult is WorkflowCommandCompleted completed)
        {
            var result = completed.Result;
            if (result is null || result.State is not (WorkflowEffectState.Succeeded or
                WorkflowEffectState.Failed or WorkflowEffectState.Cancelled or WorkflowEffectState.Unknown))
                result = new(WorkflowEffectState.Unknown,
                    Error: "The original resumable command returned an invalid completion state.");
            if (result.State == WorkflowEffectState.Succeeded)
            {
                if (result.Data is null) result = new(WorkflowEffectState.Unknown,
                    Error: "The original resumable command returned no successful result.");
                else try { WorkflowSchema.Validate(result.Data.Value, registered.Descriptor.OutputSchema); }
                    catch (Exception error) when (IsOrdinaryFailure(error))
                    { result = new(WorkflowEffectState.Unknown,
                        Error: "The original resumable command result failed its registered schema."); }
            }
            return await CommitResultAsync(run, result, elapsed).ConfigureAwait(false);
        }
        if (turnResult is WorkflowCommandYield yielded)
            return await CommitContinuationYieldAsync(run, registered.Descriptor, yielded,
                turn, elapsed, commitToken).ConfigureAwait(false);
        return await CommitResultAsync(run, new(WorkflowEffectState.Unknown,
            Error: "The original resumable command returned no supported turn."),
            elapsed).ConfigureAwait(false);
    }

    private WorkflowRun CommitUnadmittedYield(WorkflowRun run, WorkflowCommandYield yielded,
        WorkflowCommandPreparationIdentity? identity, int turn, long elapsedMilliseconds,
        string code)
    {
        try
        {
            return engine is null
                ? Store.CommitUnadmittedContinuationYield(run.Id, run.Revision, run.Effect!.Id,
                    turn, yielded, elapsedMilliseconds, identity, code)
                : engine.Dispatch(() => Store.CommitUnadmittedContinuationYield(run.Id,
                    run.Revision, run.Effect!.Id, turn, yielded, elapsedMilliseconds,
                    identity, code));
        }
        catch (WorkflowConflictException)
        {
            // A one-revision scoped or owner cancellation can win after the handler
            // returned. Retain the exact returned turn under its original control scope.
            try
            {
                return engine is null
                    ? Store.CommitScopedCancelledReturnedContinuationYield(run, turn, yielded,
                        elapsedMilliseconds, identity)
                    : engine.Dispatch(() => Store.CommitScopedCancelledReturnedContinuationYield(run,
                        turn, yielded, elapsedMilliseconds, identity));
            }
            catch (WorkflowConflictException)
            {
                return engine is null
                    ? Store.CommitCancelledReturnedContinuationYield(run, turn, yielded,
                        elapsedMilliseconds, identity)
                    : engine.Dispatch(() => Store.CommitCancelledReturnedContinuationYield(run,
                        turn, yielded, elapsedMilliseconds, identity));
            }
        }
    }

    private async Task<WorkflowRun> ReviewQueuedContinuationAsync(WorkflowRun parent,
        CancellationToken cancellationToken)
    {
        if (!parent.ContinuationReviewRequested || parent.ContinuationWaiters?.FirstOrDefault() is not { } waiter)
            return Store.DeferContinuationReview(parent.Id, parent.Revision,
                "The original parent has no eligible continuation waiter.");
        if (parent.CancelRequested || parent.Questions is not null ||
            parent.LocalChildQuestionRelay is not null ||
            parent.OwnerMessages.Any(x => x.Outcome is null) ||
            parent.PendingHostCommand is not null || parent.PendingContinuationTarget is not null ||
            parent.Effect?.State is WorkflowEffectState.Prepared or WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)
            return Store.DeferContinuationReview(parent.Id, parent.Revision,
                "The real parent child barrier or owner question has priority.");
        var source = Store.Get(waiter.SourceRunId);
        var frame = source.ContinuationFrames?.SingleOrDefault(x =>
            x.Id == waiter.FrameId && x.Turn == waiter.Turn &&
            x.Invocation.Effect.Id == waiter.SourceEffectId &&
            x.YieldSha256 == waiter.YieldSha256 &&
            x.Phase == WorkflowCommandFramePhase.HeldForParent && x.Child is null);
        if (frame is null || source.CancelRequested)
            return Store.DeferContinuationReview(parent.Id, parent.Revision,
                "The original queued source requires exact cancellation or linkage inspection.");
        var host = CommandContinuationHost;
        if (host is null)
            return Store.DeferContinuationReview(parent.Id, parent.Revision,
                "The original continuation host is unavailable for parent review.");
        WorkflowContinuationAdmission admission;
        try
        {
            Store.RequireMutable(source.Id);
            Store.BeginProvider(parent, "review:" + parent.Revision);
            admission = await host.PrepareQueuedParentAsync(source, parent, frame,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return Interrupted(parent); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            return Store.DeferContinuationReview(parent.Id, parent.Revision,
                "The original queued parent target is unavailable for review.");
        }
        try
        {
            var request = admission.Target;
            if (admission.Route != WorkflowContinuationRoute.ParentHost ||
                request.RunId != parent.Id ||
                !Registry.TryGetCommand(request.CommandId, request.CommandVersion, out var handler) ||
                BindingFailure(parent.Submission, request.CommandId) is not null ||
                BindingFailure(source.Submission, request.CommandId) is not null ||
                !Permitted(parent.Submission, handler.Descriptor.RequiredCapabilities) ||
                !Permitted(source.Submission, handler.Descriptor.RequiredCapabilities))
                return Store.DeferContinuationReview(parent.Id, parent.Revision,
                    "The source or real parent target binding is unavailable.");
            WorkflowSchema.Validate(request.Arguments, handler.Descriptor.InputSchema);
            cancellationToken.ThrowIfCancellationRequested();
            return engine is null
                ? Store.PromoteQueuedParentContinuation(parent.Id, parent.Revision,
                    admission, handler.Descriptor,
                    (savedSource, savedParent, captured, sha) =>
                        host.MatchesAdmissionStamp(savedSource, savedParent, captured, sha))
                : engine.Dispatch(() => Store.PromoteQueuedParentContinuation(parent.Id,
                    parent.Revision, admission, handler.Descriptor,
                    (savedSource, savedParent, captured, sha) =>
                        host.MatchesAdmissionStamp(savedSource, savedParent, captured, sha)));
        }
        catch (WorkflowConflictException) { return Store.Get(parent.Id); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return Interrupted(Store.Get(parent.Id)); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            return Store.DeferContinuationReview(parent.Id, parent.Revision,
                "The original queued parent target needs source or schema inspection.");
        }
        finally
        {
            try { host.FinishAdmission(admission.Stamp); }
            catch (Exception error) when (IsOrdinaryFailure(error))
            {
                try { outputDiagnostic?.Invoke(new(parent.Id, new("cerebral.engine", "1"),
                    "continuation.admission.cleanup",
                    "The original queued target remains authoritative; admission custody needs inspection.", true)); }
                catch { /* Diagnostics cannot alter the committed target. */ }
            }
        }
    }

    private async Task<WorkflowRun> CommitContinuationYieldAsync(WorkflowRun run,
        WorkflowCommandDescriptor descriptor, WorkflowCommandYield returned, int turn,
        long elapsedMilliseconds, CancellationToken cancellationToken)
    {
        var host = CommandContinuationHost;
        if (host is null) return Hold(run, "The continuation host is unavailable after the original yielded turn.");
        WorkflowCommandYield frozen;
        try
        {
            frozen = returned with { Request = returned.Request.Clone(), State = returned.State.Clone() };
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            return await CommitResultAsync(run, new(WorkflowEffectState.Unknown,
                Error: "The original command returned a malformed continuation turn."),
                elapsedMilliseconds).ConfigureAwait(false);
        }
        WorkflowCommandPreparationIdentity identity;
        try { identity = host.ValidateOriginal(run, descriptor, frozen, turn); }
        catch (WorkflowCommandPreparationUnavailableException)
        { return CommitUnadmittedYield(run, frozen, null, turn,
            elapsedMilliseconds, "original-source-unavailable"); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            return await CommitResultAsync(run, new(WorkflowEffectState.Unknown,
                Error: "The returned continuation lacks its actual source witness."),
                elapsedMilliseconds).ConfigureAwait(false);
        }
        // A previously saved scoped cancellation is business input to this pure Resume.
        // Retain any further legal canonical Yield as unadmitted; do not review a new target.
        var scopedInitialCancellation = run.Submission.InitialHostOperation is { } initial &&
            run.ContinuationFrames is { Count: > 0 } frames &&
            frames[0].Invocation.Attachment.Kind == WorkflowInvocationKind.InitialHost &&
            frames[0].Invocation.Effect.Id == initial.EffectId &&
            frames[0].Invocation.Receipt is { } initialReceipt &&
            initialReceipt.RunId == run.Id &&
            initialReceipt.RequestId == initial.HostRequestId &&
            initialReceipt.EffectId == initial.EffectId &&
            WorkflowStore.HostEntries(run).Any(x => x.RequestId == initialReceipt.RequestId &&
                x.EffectId == initialReceipt.EffectId &&
                x.IntentSha256 == initialReceipt.IntentSha256 && x.CancellationRequested);
        if ((run.PendingPreparedCommand is { CancellationRequested: true } ||
                scopedInitialCancellation) && run.ContinuationFrames is { Count: > 0 })
            return CommitUnadmittedYield(run, frozen, identity, turn,
                elapsedMilliseconds, "cancelled-before-admission");
        try { host.RequireLookupScope(identity.OriginScope); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return CommitUnadmittedYield(run, frozen, identity, turn,
            elapsedMilliseconds, "original-scope-unavailable"); }
        WorkflowHostCommandObservation? prior;
        try { prior = Store.FindHostCommandByIntent(identity.OriginScope, identity.IntentKey,
            identity.ClientIntentSha256); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return CommitUnadmittedYield(run, frozen, identity, turn,
            elapsedMilliseconds, "original-index-unavailable"); }
        if (prior is not null)
        {
            try
            {
                var originalRun = Store.Get(prior.Receipt.RunId);
                host.RequireReadScope(originalRun, prior.Receipt.Origin);
            }
            catch (Exception error) when (IsOrdinaryFailure(error))
            { return CommitUnadmittedYield(run, frozen, identity, turn,
                elapsedMilliseconds, "original-receipt-unavailable"); }
            var current = Store.Get(run.Id);
            if (prior.Receipt.Origin != identity.Origin ||
                current.ContinuationFrames?.Any(x => x.Invocation.Effect.Id == run.Effect!.Id &&
                    x.Child?.RequestId == prior.Receipt.RequestId &&
                    x.Turn == turn && x.YieldSha256 ==
                    WorkflowCommandContinuationContract.ComputeYieldSha256(run, descriptor, frozen, turn)) != true)
                return CommitUnadmittedYield(run, frozen, identity, turn,
                    elapsedMilliseconds, "original-intent-conflict");
            return current;
        }
        WorkflowContinuationAdmission admission;
        try
        {
            admission = await host.PrepareAsync(run, descriptor, frozen, identity,
                cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowCommandPreparationUnavailableException)
        {
            return CommitUnadmittedYield(run, frozen, identity, turn,
                elapsedMilliseconds, "target-unavailable");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return CommitUnadmittedYield(run, frozen, identity, turn,
            elapsedMilliseconds, "target-interrupted"); }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return CommitUnadmittedYield(run, frozen, identity, turn,
            elapsedMilliseconds, "target-review-unavailable"); }
        WorkflowRun? committed = null;
        bool cleanupFailed = false;
        try
        {
            var request = admission.Target;
            if (request is null || !Registry.TryGetCommand(request.CommandId,
                    request.CommandVersion, out var targetHandler))
                return CommitUnadmittedYield(run, frozen, identity, turn,
                    elapsedMilliseconds, "target-unregistered");
            var target = request.RunId == run.Id ? run : Store.Get(request.RunId);
            if (BindingFailure(target.Submission, request.CommandId) is not null ||
                BindingFailure(run.Submission, request.CommandId) is not null ||
                !Permitted(target.Submission, targetHandler.Descriptor.RequiredCapabilities) ||
                !Permitted(run.Submission, targetHandler.Descriptor.RequiredCapabilities))
                return CommitUnadmittedYield(run, frozen, identity, turn,
                    elapsedMilliseconds, "target-binding-unavailable");
            WorkflowSchema.Validate(request.Arguments, targetHandler.Descriptor.InputSchema);
            cancellationToken.ThrowIfCancellationRequested();
            committed = engine is null
                ? Store.CommitContinuationYield(run.Id, run.Revision, run.Effect!.Id, turn,
                    frozen, elapsedMilliseconds, identity, admission, targetHandler.Descriptor,
                    (source, parent, reviewed, hash) =>
                        host.MatchesAdmissionStamp(source, parent, reviewed, hash))
                : engine.Dispatch(() => Store.CommitContinuationYield(run.Id, run.Revision,
                    run.Effect!.Id, turn, frozen, elapsedMilliseconds, identity, admission,
                    targetHandler.Descriptor,
                    (source, parent, reviewed, hash) =>
                        host.MatchesAdmissionStamp(source, parent, reviewed, hash)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return CommitUnadmittedYield(run, frozen, identity, turn,
            elapsedMilliseconds, "target-interrupted"); }
        catch (WorkflowConflictException)
        {
            try { return CommitUnadmittedYield(run, frozen, identity, turn,
                elapsedMilliseconds, "target-changed"); }
            catch (WorkflowConflictException) { return Store.Get(run.Id); }
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        { return CommitUnadmittedYield(run, frozen, identity, turn,
            elapsedMilliseconds, "target-review-unavailable"); }
        finally
        {
            try { host.FinishAdmission(admission.Stamp); }
            catch (Exception error) when (IsOrdinaryFailure(error))
            {
                cleanupFailed = true;
                try { outputDiagnostic?.Invoke(new(run.Id, new("cerebral.engine", "1"),
                    "continuation.admission.cleanup",
                    "The original target remains authoritative; admission custody needs inspection.", true)); }
                catch { /* A diagnostic cannot change the original commit. */ }
            }
        }
        return cleanupFailed && committed is null
            ? Hold(Store.Get(run.Id), "Continuation admission custody is uncertain; inspect the original intent.")
            : committed ?? Store.Get(run.Id);
    }

    private sealed record MeasuredResult(WorkflowCommandResult Result, long ElapsedMilliseconds);

    private static async Task<MeasuredResult> InvokeAsync(IWorkflowCommandHandler handler, WorkflowRun run,
        bool reconcile, CancellationToken cancellationToken, bool confirmedReconciliation = false)
    {
        // Rejected provider output is not confirmation of the original operation. Preserve the
        // legacy execution/id-only failure result, but let confirmed-only reconciliation refuse it.
        WorkflowCommandResult RejectProviderOutput(WorkflowCommandResult value, string error) =>
            confirmedReconciliation ? Unknown("Context provider result was rejected: " + error)
                : RejectedProvider(value, error);
        var started = Stopwatch.GetTimestamp();
        MeasuredResult Measured(WorkflowCommandResult value) => new(value, Math.Max(1, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(reconcile
            ? Math.Min(60_000, handler.Descriptor.TimeoutSeconds * 1000) : run.Effect!.ReservedExecutionMilliseconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var context = new WorkflowCommandContext(run.Effect!.Id, run.Submission, run.Effect.Arguments)
            { RunId = run.Id, PreviousEffect = reconcile ? run.Effect : null };
        try
        {
            // A cancelled token must stop before calling even a noncooperative provider.
            // The catch below retains the already-dispatched effect as Unknown.
            linked.Token.ThrowIfCancellationRequested();
            ContextProviderRequest? contextRequest = handler is IContextProviderCommandHandler contextProvider
                ? ContextProviderNormalizer.ReadRequest(contextProvider.Provider, context.Arguments) : null;
            // Do not use WaitAsync: releasing the scheduler slot while a noncooperative command still
            // runs can exceed resource limits and allow a second effect to overlap the first.
            var result = await (reconcile ? handler.ReconcileAsync(context, linked.Token)
                : handler.ExecuteAsync(context, linked.Token)).ConfigureAwait(false);
            if (confirmedReconciliation) linked.Token.ThrowIfCancellationRequested();
            if (result is null) return Measured(Unknown("The command returned no outcome; inspect the existing effect before retrying."));
            if (result.State is not (WorkflowEffectState.Succeeded or WorkflowEffectState.Failed or
                WorkflowEffectState.Cancelled or WorkflowEffectState.Unknown))
                return Measured(Unknown("The command returned an invalid completion state; inspect the existing effect before retrying."));
            if (result.State == WorkflowEffectState.Succeeded && result.Data is null)
                return Measured(handler is IContextProviderCommandHandler
                    ? RejectProviderOutput(result, "A successful context provider returned no resolution.")
                    : Unknown("The command reported success without its required result; inspect the existing effect before retrying."));
            if (result.Data is { } data)
            {
                try { WorkflowSchema.Validate(data, handler.Descriptor.OutputSchema); }
                catch (ArgumentException error) when (handler is IContextProviderCommandHandler &&
                                                       result.State == WorkflowEffectState.Succeeded)
                { return Measured(RejectProviderOutput(result, BoundedError(error))); }
            }
            if (result.Error?.Length > 4096 || result.ProviderReceiptId?.Length > 512)
                return Measured(handler is IContextProviderCommandHandler && result.State == WorkflowEffectState.Succeeded
                    ? RejectProviderOutput(result, "A successful context provider returned oversized outcome metadata.")
                    : Unknown("The command returned oversized outcome metadata; inspect the existing effect before retrying."));
            if (handler is IContextProviderCommandHandler provider)
            {
                if (result.ConversationCheckpoint is not null)
                    return Measured(RejectProviderOutput(result,
                        "A read-only context provider cannot adopt a conversation checkpoint."));
                if (result.State == WorkflowEffectState.Succeeded)
                {
                    if (string.IsNullOrWhiteSpace(result.ProviderReceiptId))
                        return Measured(RejectProviderOutput(result,
                            "A successful context provider must return a bounded provider receipt."));
                    try
                    {
                        var resolution = ContextProviderNormalizer.ReadResolution(result.Data!.Value);
                        var normalized = ContextProviderNormalizer.Normalize(provider.Provider, contextRequest!, resolution,
                            context.EffectId, result.ProviderReceiptId);
                        result = result with { Data = ContextProviderNormalizer.ToElement(normalized) };
                    }
                    catch (ArgumentException error)
                    {
                        return Measured(RejectProviderOutput(result, BoundedError(error)));
                    }
                }
            }
            // Use the persistence encoding bound as well as the raw schema bound: JSON escaping can
            // increase a plugin result's serialized size. Reject invalid output before CommitResult.
            WorkflowStore.ValidateResult(result);
            // A confirmed result remains truthful even if cancellation was requested just before it
            // arrived. The store applies CancelRequested without erasing the actual effect outcome.
            if (confirmedReconciliation) linked.Token.ThrowIfCancellationRequested();
            return Measured(result with { Data = result.Data?.Clone() });
        }
        catch (OperationCanceledException)
        {
            return Measured(Unknown(timeout.IsCancellationRequested
                ? "The command timed out after dispatch; its effects require reconciliation."
                : "The command was interrupted after dispatch; its effects require reconciliation."));
        }
        catch (Exception error) when (IsOrdinaryFailure(error))
        {
            return Measured(Unknown("The command did not return a verified outcome: " + BoundedError(error)));
        }
    }

    private async Task<WorkflowRun> CommitResultAsync(WorkflowRun run, WorkflowCommandResult result, long? elapsedMilliseconds = null)
    {
        // Retry only this idempotent receipt transaction, never the already executed provider.
        // Retaining its confirmed result is independent of owner/shutdown cancellation.
        for (var attempt = 0; ; attempt++)
        {
            try { return CommitResult(run, result, elapsedMilliseconds); }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6 && attempt < 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1))).ConfigureAwait(false);
            }
        }
    }

    private WorkflowRun CommitResult(WorkflowRun run, WorkflowCommandResult result, long? elapsedMilliseconds = null)
    {
        var effectId = run.Effect!.Id;
        try { return Store.CompleteEffect(run.Id, effectId, result, elapsedMilliseconds); }
        catch (WorkflowConflictException error)
        {
            var current = Store.Get(run.Id);
            if (result.ConversationCheckpoint is null || current.Effect is not { } currentEffect || currentEffect.Id != effectId ||
                currentEffect.State is not (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                return current;
            // A confirmed command result can fail checkpoint admission. Retain its data and the
            // explicit rejection; losing that outcome would falsely turn a store conflict into an
            // uncertain provider operation. The retained baseline is never replaced on this path.
            var rejected = result with { State = WorkflowEffectState.Failed, ConversationCheckpoint = null,
                Error = "The confirmed command result could not adopt its conversation checkpoint: " + BoundedError(error) };
            try { return Store.CompleteEffect(run.Id, effectId, rejected, elapsedMilliseconds); }
            catch (WorkflowConflictException) { return Store.Get(run.Id); }
        }
    }

    private bool Permitted(WorkflowSubmission submission, IReadOnlyList<string> capabilities) =>
        capabilityCheck is not null ? capabilityCheck(submission, capabilities) : capabilities.Count == 0;

    private string? BindingFailure(WorkflowSubmission submission, string contributionId) =>
        bindingCheck?.Invoke(submission, contributionId);

    private WorkflowRun Interrupted(WorkflowRun run) => Hold(run, WorkflowStore.InterruptedWaitReason);

    private WorkflowRun Hold(WorkflowRun run, string reason) =>
        SaveFailureAfterSteering(run, current => Store.Hold(current.Id, current.Revision, reason));

    private WorkflowRun Fail(WorkflowRun run, Exception error) =>
        SaveFailureAfterSteering(run, current => Store.Fail(current.Id, current.Revision, BoundedError(error)));

    private WorkflowRun SaveFailureAfterSteering(WorkflowRun run, Func<WorkflowRun, WorkflowRun> save)
    {
        while (true)
        {
            try { return save(run); }
            catch (WorkflowConflictException)
            {
                var current = Store.Get(run.Id);
                // Each steering append increments both counters once. Retry only that bounded
                // conflict; cancellation, answers or another execution transition retain ownership.
                var accepted = current.Steering.Count - run.Steering.Count;
                if (accepted <= 0 || current.Revision - run.Revision != accepted) return current;
                run = current;
            }
        }
    }

    private static WorkflowCommandResult Unknown(string error) => new(WorkflowEffectState.Unknown, Error: error);
    private static WorkflowCommandResult RejectedProvider(WorkflowCommandResult result, string error) =>
        new(WorkflowEffectState.Failed, Error: "Context provider result was rejected: " + error,
            ProviderReceiptId: result.ProviderReceiptId);
    private static string BoundedError(Exception error) => error.Message.Length <= 3072 ? error.Message : error.Message[..3072];
    private static bool IsOrdinaryFailure(Exception error) => error is not (WorkflowAdmissionDeniedException or OutOfMemoryException or AccessViolationException);
}
