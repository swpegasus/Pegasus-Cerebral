using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Routing;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

internal enum PlanningFeatureLinkState { AwaitingCoordinator, AwaitingLeaf, LeafObserved, Unconfirmed, Unknown }
internal sealed record PlanningFeatureObservation(WorkflowHostCommandObservation Root,
    PlanningFeatureLinkState State, WorkflowHostCommandObservation? Leaf, string Code);
internal sealed record PlanningInitialCandidate(WorkflowInitialHostOperationRequest Request,
    InitialTaskOperationContext Context);
internal sealed class PlanningMainBusyException() : InvalidOperationException("The actual Main chat already has active work.");
internal sealed class DeterministicOutputPolicyUnavailableException() : InvalidOperationException(
    "The effective output or audit policy cannot guarantee deterministic passive completion.");

public sealed partial class WorkerWorkflows
{
    internal const string InitialTaskInstruction = "Execute the exact host-admitted task-workflow operation and retain its original receipt.";
    private readonly bool initialOutputPolicyCompatible;

    private void RequireDeterministicInitialOutputPolicy(WorkflowSubmission candidate)
    {
        // No public deterministic-policy facet exists for external hooks or auditors. Retain
        // their configured policy and refuse this passive entry instead of invoking or disabling it.
        if (!initialOutputPolicyCompatible || candidate.AuditPolicy is { AdapterId: not null } or { Required: true })
            throw new DeterministicOutputPolicyUnavailableException();
    }

    private sealed class InitialTaskOperationPresentationHook(WorkerWorkflows host, IEnumerable<string> configuredHookIds)
        : IResponseOutputHook
    {
        public OutputHookDescriptor Descriptor { get; } = new("cerebral.host:initial-task-operation.presentation",
            "1.0.0", OutputHookBoundary.ResponseBeforeCommit, after: configuredHookIds);

        public ValueTask<ResponseOutputHookResult> InvokeAsync(ResponseOutputHookContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var input = context.Input;
            if (input.OriginalContent is not [StructuredContentPart { Schema: "workflow.result" }] ||
                host.Store.TryGet(input.TurnId) is not { } run ||
                run.Submission.InitialHostOperation is null ||
                run.Submission.DefinitionId != ConversationWorkflowModule.DefinitionId ||
                run.Submission.DefinitionVersion != ConversationWorkflowModule.DefinitionVersion)
                return ValueTask.FromResult(ResponseOutputHookResult.Continue());
            var operation = InitialOperationPresentationIdentity(run.Submission);
            _ = InitialEntry(run);
            if (run.Submission.ConversationId != input.ConversationId ||
                operation.Mode == "main" && operation.RootRunId != run.Id ||
                operation.Mode == "coordinator" && operation.Link?.TargetRunId != run.Id)
                return ValueTask.FromResult(ResponseOutputHookResult.Hold("The original task-operation presentation identity changed."));
            return ValueTask.FromResult(ResponseOutputHookResult.Continue(humanVisibility: HumanVisibility.Activity));
        }
    }

    private WorkflowSubmission BuildCapturedSubmission(SubmitWorkflowRequest input, JsonElement snapshot,
        AgentProfile profile, EventActor caller, string? compactionRequestId, string? projectId,
        string? parentRunId, int maximumExecutableAttempts) =>
        new(input.RequestId, input.ConversationId, input.ProfileId, input.DefinitionId, input.DefinitionVersion,
            input.UserText, input.AssignmentText, input.Input, snapshot, input.StepLimit, caller)
        {
            AcceptedContent = input.AcceptedContent, ActiveTimeLimitSeconds = profile.MaxSeconds,
            PolicyStepLimit = PolicyStepLimitFor(input.DefinitionId, profile.MaxSteps),
            FailureLimits = new Dictionary<string, int>(StringComparer.Ordinal)
                { ["cerebral.host:launch"] = maximumExecutableAttempts },
            ConversationCompactionRequestId = compactionRequestId, ProjectId = projectId,
            ParentRunId = parentRunId, AuditPolicy = ConfiguredAuditPolicy(profile), LocalGeneration = input.LocalGeneration,
            AgentTaskBinding = TaskWorkflow?.BindingForAdmission(input.RequestId, input.ConversationId,
                input.ProfileId, parentRunId, snapshot)
        };

    // This is private composition through the ordinary snapshot/admission path. Public Submit
    // has no parameter that can request this mode or supply its callback/proof.
    private interface IInitialOperationAdmission
    {
        WorkflowInitialHostOperationRequest? Request { get; }
        IReadOnlyList<string> AdditionalPackageContributions { get; }
        void Capture(WorkflowSubmission candidate);
        WorkflowRun Submit(WorkflowSubmission candidate);
    }

    private sealed class InitialTaskOperationAdmission(WorkerWorkflows host,
        InitialTaskOperationContext context, string scope, string intent, string digest,
        string origin, JsonElement provenance, Action<WorkflowInitialHostOperationRequest> register) : IInitialOperationAdmission
    {
        public WorkflowInitialHostOperationRequest? Request { get; private set; }
        internal WorkflowHostCommandReceipt? Receipt { get; private set; }
        public IReadOnlyList<string> AdditionalPackageContributions => [];

        public void Capture(WorkflowSubmission candidate)
        {
            var captured = context;
            JsonElement arguments;
            string command;
            if (captured.Mode == "main")
            {
                command = WorkerWorkflowEffects.OwnedCoordinateCommand;
                arguments = CerebralJson.Element(new { requestId = captured.CoordinateRequestId, instruction = InitialTaskInstruction });
            }
            else
            {
                command = CerebralTaskWorkflowSchema.CommandId;
                var native = host.ExpandInitialTaskOperation(candidate, captured);
                captured = captured with { NativeRequest = native };
                arguments = CerebralJson.Element(native);
            }
            Request = new(candidate, scope, intent, digest, origin, command, 1, arguments,
                captured.Mode == "main" ? "Run the committed task-workflow operation." : "Execute the linked task-workflow operation.")
            { HostContext = ConversationInitialHostOperation.Freeze(captured), HostProvenance = provenance.Clone() };
            _ = host.RequirePlanningInitialCandidate(Request);
            register(Request); // Outside either database; D retains the actual immutable ticket first.
        }

        public WorkflowRun Submit(WorkflowSubmission candidate)
        {
            var request = Request ?? throw new InvalidOperationException("The genuine initial candidate was not captured.");
            if (!JsonElement.DeepEquals(CerebralJson.Element(candidate), CerebralJson.Element(request.Submission)))
                throw new WorkflowConflictException("The captured initial submission changed before durable admission.");
            Receipt = host.Runtime.SubmitInitialHostOperation(request);
            return host.Store.Get(Receipt.RunId);
        }
    }

    internal async Task<WorkflowHostCommandReceipt> AdmitPlanningOperationAsync(IWorkerPlanningFeatureCaller caller,
        PluginFeatureProposalV1 proposal, JsonElement hostProvenance, string origin,
        Action<WorkflowInitialHostOperationRequest> registerCapturedAdmission, CancellationToken token)
    {
        PluginFeatureContractV1.Validate(proposal);
        if (!CerebralTaskWorkflowOperationContract.IsTaskWorkflowOperation(proposal.Requirement))
            throw new ArgumentException("The task-workflow operation declaration does not match.");
        // This authorized index is the only acceptance lookup. Derived run IDs are never proof.
        if (Runtime.FindInitialHostOperationByIntent(caller.Identity.OriginScope,
                proposal.IntentKey, proposal.ProposalSha256) is { } original)
            return original.Receipt;
        if (IsPlanningMainBusy(caller.Identity.ConversationId)) throw new PlanningMainBusyException();
        var mainId = caller.Identity.ConversationId;
        var runId = CerebralTaskWorkflowOperationContract.MainRunId(proposal);
        var (profile, selection) = CaptureInitialOwnerOperation(caller, proposal, runId);
        var input = selection.ProjectId is null ? WorkflowContract.EmptyObject :
            CerebralJson.Element(new { projectId = selection.ProjectId });
        var context = new InitialTaskOperationContext(1, "main", mainId, runId,
            CerebralTaskWorkflowOperationContract.CoordinateRequestId(proposal),
            CerebralTaskWorkflowOperationContract.DomainRequestId(proposal),
            CerebralTaskWorkflowOperationContract.NewTaskId(proposal),
            proposal with { Arguments = proposal.Arguments.Clone() });
        var admission = new InitialTaskOperationAdmission(this, context, caller.Identity.OriginScope,
            proposal.IntentKey, proposal.ProposalSha256, origin, hostProvenance, registerCapturedAdmission);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, caller.Lifetime);
        await SubmitAsyncCore(new(runId, mainId, profile.Id, ConversationWorkflowModule.DefinitionId,
            ConversationWorkflowModule.DefinitionVersion, "", null, input, profile.MaxSteps), null, null, null,
            linked.Token, initialOperation: admission).ConfigureAwait(false);
        return admission.Receipt ?? throw new InvalidOperationException("The original initial receipt was not retained.");
    }

    internal bool IsPlanningMainBusy(string mainConversationId) =>
        Store.GetConversation(ConversationWorkflowModule.DefinitionId, mainConversationId) is { } conversation &&
        Store.TryGet(conversation.LatestRunId) is { IsTerminal: false };

    internal PlanningInitialCandidate RequirePlanningInitialCandidate(WorkflowInitialHostOperationRequest request)
    {
        ValidatePlanningOriginalProposal(request);
        var context = ConversationInitialHostOperation.ReadContext(request.HostContext ?? throw new InvalidDataException("The initial context is missing."));
        var candidate = request.Submission;
        RequireDeterministicInitialOutputPolicy(candidate);
        if (candidate.InitialHostOperation is not null || candidate.UserText.Length != 0 || candidate.AcceptedContent.Count != 0 ||
            candidate.DefinitionId != ConversationWorkflowModule.DefinitionId ||
            candidate.DefinitionVersion != ConversationWorkflowModule.DefinitionVersion || candidate.ParentRunId is not null ||
            request.ClientIntentSha256 != context.ProposalSha256 || request.CommandVersion != 1 ||
            request.IntentKey != (context.Mode == "main" ? context.IntentKey : "task-child-" + context.ProposalSha256))
            throw new UnauthorizedAccessException("The original initial operation binding is invalid.");
        var snapshot = WorkerExecutionSnapshot.Read(candidate.SettingsSnapshot);
        if (candidate.EffectiveStepLimit < (context.Mode == "main" ? 3 : 2))
            throw new WorkflowConflictException("The actual operation lacks its initial effect, real wait and settlement step budget.");
        if (snapshot.RoutingFingerprint != WorkerExecutionSnapshot.RoutingFingerprint(configuration.Get()))
            throw new UnauthorizedAccessException("The captured execution configuration changed.");
        RequireSelectedToolOwnersCurrent(snapshot);
        RecheckWorkflowPortableSettings(snapshot);
        var effective = NarrowOwnedExecutionPolicy(candidate,
            WorkerExecutionSnapshot.NewInstanceProfile(legacy, snapshot, candidate.ProfileId), forNewInstance: true);
        // Admission uses the normal Capture/Bind and locked Recheck/Bind fences. The
        // execution resolver requires an accepted submission and runs only at dispatch.
        if (context.Mode == "main")
        {
            if (!ConversationRolePolicy.IsMain(candidate) || candidate.RequestId != context.RootRunId ||
                candidate.ConversationId != context.MainConversationId || OwnedContexts.Owner(candidate.ConversationId) is not null ||
                request.CommandId != WorkerWorkflowEffects.OwnedCoordinateCommand ||
                !JsonElement.DeepEquals(request.Arguments, CerebralJson.Element(new
                    { requestId = context.CoordinateRequestId, instruction = InitialTaskInstruction })))
                throw new UnauthorizedAccessException("The initial Main is not its exact owner coordination operation.");
        }
        else
        {
            RequireInitialCoordinatorLink(candidate, context);
            if (request.CommandId != CerebralTaskWorkflowSchema.CommandId ||
                !JsonElement.DeepEquals(CerebralJson.Element(context.NativeRequest),
                    CerebralJson.Element(ExpandInitialTaskOperation(candidate, context))) ||
                !JsonElement.DeepEquals(request.Arguments, CerebralJson.Element(context.NativeRequest)))
                throw new UnauthorizedAccessException("The initial native task request changed after host expansion.");
        }
        var scope = WorkflowReferenceRouting.EffectiveCortexScope(legacy, configuration, snapshot, candidate.ProjectId);
        if (scope is not { WriteNamespace: not null, ProviderFingerprint: not null } || scope.ProviderFingerprint == "unavailable" ||
            scope.ProjectId != candidate.ProjectId || !scope.ReadNamespaces.Contains(scope.WriteNamespace, StringComparer.Ordinal) ||
            !effective.Capabilities.Contains("cortex.write", StringComparer.Ordinal) ||
            !effective.Capabilities.Contains("mcp." + scope.ServerId, StringComparer.Ordinal) ||
            new[] { "cortex_task", "cortex_read" }.Any(name =>
                !WorkerExecutionSnapshot.AllowsTool(effective, "mcp." + scope.ServerId + "." + name)))
            throw new UnauthorizedAccessException("The original task operation lacks its actual scoped provider admission.");
        WorkflowSchema.Validate(request.Arguments, Registry.GetCommand(request.CommandId, request.CommandVersion).Descriptor.InputSchema);
        return new(request with { Arguments = request.Arguments.Clone(), HostContext = request.HostContext?.Clone(),
            HostProvenance = request.HostProvenance?.Clone() }, context);
    }

    // Provider-independent codec proof. This deliberately precedes the original intent lookup;
    // a copied client digest cannot bless changed command arguments. The captured snapshot is
    // retained data here; normal current admission independently proves its genuine authority.
    internal static void ValidatePlanningOriginalProposal(WorkflowInitialHostOperationRequest request)
    {
        var context = ConversationInitialHostOperation.ReadContext(request.HostContext ?? throw new InvalidDataException());
        if (request.ClientIntentSha256 != context.ProposalSha256 || request.CommandVersion != 1 ||
            request.IntentKey != (context.Mode == "main" ? context.IntentKey : "task-child-" + context.ProposalSha256))
            throw new UnauthorizedAccessException("The original proposal identity changed.");
        JsonElement expected;
        if (context.Mode == "main")
        {
            if (request.CommandId != WorkerWorkflowEffects.OwnedCoordinateCommand || request.Submission.RequestId != context.RootRunId)
                throw new UnauthorizedAccessException("The initial Main request changed.");
            expected = CerebralJson.Element(new { requestId = context.CoordinateRequestId, instruction = InitialTaskInstruction });
        }
        else
        {
            var captured = WorkerExecutionSnapshot.Read(request.Submission.SettingsSnapshot);
            var native = CerebralTaskWorkflowOperationContract.Expand(
                CerebralTaskWorkflowOperationContract.ReadInput(context.Arguments), context.DomainRequestId,
                captured.CortexScope?.WriteNamespace ?? throw new InvalidDataException("The captured namespace is absent."),
                request.Submission.ProjectId ?? throw new InvalidDataException("The captured project is absent."),
                request.Submission.ConversationId, context.NewTaskId);
            if (request.CommandId != CerebralTaskWorkflowSchema.CommandId ||
                request.Submission.RequestId != context.Link!.TargetRunId ||
                !JsonElement.DeepEquals(CerebralJson.Element(context.NativeRequest), CerebralJson.Element(native)))
                throw new UnauthorizedAccessException("The original projected task arguments changed.");
            expected = CerebralJson.Element(native);
        }
        if (!JsonElement.DeepEquals(request.Arguments, expected))
            throw new UnauthorizedAccessException("The original host command arguments changed.");
    }

    internal static bool MatchesPlanningInitialCandidate(WorkflowRun candidate,
        WorkflowInitialHostOperationMarker marker, PlanningInitialCandidate captured) =>
        marker.SchemaVersion == 1 && marker.HostContext is { } context &&
        JsonElement.DeepEquals(context, captured.Request.HostContext!.Value) &&
        marker.ActionSummary == captured.Request.ActionSummary &&
        JsonElement.DeepEquals(CerebralJson.Element(candidate.Submission with { InitialHostOperation = null,
            ConversationSequence = captured.Request.Submission.ConversationSequence }), CerebralJson.Element(captured.Request.Submission)) &&
        candidate.Effect is { } effect && effect.Id == marker.EffectId &&
        effect.CommandId == captured.Request.CommandId && effect.CommandVersion == captured.Request.CommandVersion &&
        JsonElement.DeepEquals(effect.Arguments, captured.Request.Arguments);

    internal void RequirePlanningInitialDispatch(WorkflowRun run, WorkflowInitialHostOperationMarker marker)
    {
        var actual = Store.Get(run.Id);
        if (!JsonElement.DeepEquals(CerebralJson.Element(actual.Submission.InitialHostOperation), CerebralJson.Element(marker)) ||
            !JsonElement.DeepEquals(CerebralJson.Element(actual.Submission), CerebralJson.Element(run.Submission)))
            throw new UnauthorizedAccessException("The original initial run changed before dispatch.");
        var entry = InitialEntry(actual);
        if (entry.CancellationRequested) throw new UnauthorizedAccessException("The original invocation has a cancellation request.");
        var request = new WorkflowInitialHostOperationRequest(actual.Submission with { InitialHostOperation = null },
            entry.OriginScope, entry.IntentKey, entry.ClientIntentSha256, entry.Origin,
            actual.Effect!.CommandId, actual.Effect.CommandVersion, actual.Effect.Arguments, marker.ActionSummary)
            { HostProvenance = entry.HostProvenance?.Clone(), HostContext = marker.HostContext?.Clone() };
        _ = RequirePlanningInitialCandidate(request);
        _ = ConversationPathAuthority.Resolve(legacy, Store, actual.Submission,
            WorkerExecutionSnapshot.Read(actual.Submission.SettingsSnapshot), false);
        var context = ConversationInitialHostOperation.ReadContext(actual.Submission);
        if (context.Mode == "coordinator" && context.Link is { } link &&
            new CollaborationStore(Journal).Get(link.TaskId).TargetRunId != actual.Id)
            throw new UnauthorizedAccessException("The original Coordinator attempt is not durably attached.");
        RequireCurrentContextContributions(actual.Submission);
    }

    private CerebralTaskWorkflowRequest ExpandInitialTaskOperation(WorkflowSubmission candidate, InitialTaskOperationContext context)
    {
        var snapshot = WorkerExecutionSnapshot.Read(candidate.SettingsSnapshot);
        var scope = WorkflowReferenceRouting.EffectiveCortexScope(legacy, configuration, snapshot, candidate.ProjectId);
        return CerebralTaskWorkflowOperationContract.Expand(CerebralTaskWorkflowOperationContract.ReadInput(context.Arguments),
            context.DomainRequestId, scope?.WriteNamespace ?? throw new UnauthorizedAccessException("The accepted namespace is unavailable."),
            candidate.ProjectId ?? throw new UnauthorizedAccessException("An actual project is required."),
            candidate.ConversationId, context.NewTaskId);
    }

    private static WorkflowHostCommandEntry InitialEntry(WorkflowRun run)
    {
        var marker = run.Submission.InitialHostOperation ?? throw new InvalidDataException("The original initial marker is absent.");
        var entry = run.HostCommands?.SingleOrDefault(item => item.RequestId == marker.HostRequestId && item.EffectId == marker.EffectId)
            ?? throw new InvalidDataException("The original initial host entry is absent.");
        return entry;
    }

    private void RequireInitialCoordinatorLink(WorkflowSubmission candidate, InitialTaskOperationContext context)
    {
        if (context.Mode != "coordinator" || context.Link is not { } link || candidate.RequestId != link.TargetRunId ||
            !ConversationRolePolicy.IsCoordinator(candidate)) throw new UnauthorizedAccessException("The actual Coordinator identity is missing.");
        var root = Store.Get(context.RootRunId);
        var rootContext = ConversationInitialHostOperation.ReadContext(root.Submission);
        var rootEntry = InitialEntry(root);
        var task = new CollaborationStore(Journal).Get(link.TaskId);
        var owner = OwnedContexts.Owner(candidate.ConversationId);
        if (rootContext.Mode != "main" || !ConversationRolePolicy.IsMain(root.Submission) || root.IsTerminal || root.CancelRequested ||
            rootEntry.CancellationRequested || root.Submission.InitialHostOperation!.HostRequestId != link.RootHostRequestId ||
            root.Submission.InitialHostOperation.EffectId != link.RootEffectId || rootContext.MainConversationId != context.MainConversationId ||
            !JsonElement.DeepEquals(CerebralJson.Element(rootContext.Proposal), CerebralJson.Element(context.Proposal)) ||
            task.SourceRunId != root.Id || task.Request.RequestId != context.CoordinateRequestId ||
            task.AttemptId != link.AttemptId || task.TargetRunId is not null && task.TargetRunId != link.TargetRunId ||
            task.SourceProfileId != root.Submission.ProfileId || task.SourceProjectId != root.Submission.ProjectId ||
            task.Request.SourceConversationId != root.Submission.ConversationId || task.Request.TargetConversationId != candidate.ConversationId ||
            task.TargetProfileId != candidate.ProfileId || task.TargetProjectId != candidate.ProjectId ||
            owner is not { Role: "coordinator", Retired: false } || owner.MainConversationId != context.MainConversationId ||
            owner.ProfileId != candidate.ProfileId || owner.ProjectId != candidate.ProjectId ||
            OwnedSourceBinding(candidate) is not { } source || source.SourceRunId != root.Id || source.InitialOperation != link)
            throw new UnauthorizedAccessException("The original Main/task/attempt/Coordinator lineage changed.");
    }

    private void RequireInitialOwnerReplyHeadroom(WorkflowRun main)
    {
        if (main.Submission.InitialHostOperation is null || main.State.TryGetProperty("historyLoaded", out var loaded) && loaded.ValueKind == JsonValueKind.True)
            return;
        _ = InitialOperationPresentationIdentity(main.Submission);
        var history = Registry.GetCommand(WorkerWorkflowEffects.HistoryCommand, 1).Descriptor;
        var requiredMilliseconds = checked(history.TimeoutSeconds * 1000L + 120_000L);
        if (main.Submission.EffectiveStepLimit - main.Steps < 5 ||
            main.Submission.ActiveTimeLimitSeconds * 1000L - main.ActiveMilliseconds < requiredMilliseconds)
            throw new WorkflowConflictException("The current initial operation has no remaining capacity for the human History/reply subturn.");
    }

    internal InitialTaskOperationLink? InitialCoordinatorOperationLink(CollaborationTask task)
    {
        if (task.SourceRunId is not { } sourceId) return null;
        var source = Store.Get(sourceId);
        if (source.Submission.InitialHostOperation is not { } marker) return null;
        if (ConversationInitialServiceOperation.IsServiceContext(source.Submission))
            return InitialServiceCoordinatorLink(task);
        var context = ConversationInitialHostOperation.ReadContext(source.Submission);
        if (context.Mode != "main" || source.Id != context.RootRunId || source.IsTerminal || source.CancelRequested ||
            source.Effect is not { State: WorkflowEffectState.Dispatched } effect || effect.Id != marker.EffectId ||
            effect.CommandId != WorkerWorkflowEffects.OwnedCoordinateCommand || task.AttemptNumber != 1 ||
            task.Request.RequestId != context.CoordinateRequestId || task.Request.SourceConversationId != context.MainConversationId ||
            task.SourceProfileId != source.Submission.ProfileId || task.SourceProjectId != source.Submission.ProjectId ||
            InitialEntry(source).CancellationRequested)
            throw new UnauthorizedAccessException("The real Coordinator admission has no matching initial Main effect.");
        return new(marker.HostRequestId, marker.EffectId, task.Id, task.AttemptId, task.AttemptId);
    }

    internal Task<WorkflowRun> SubmitInitialTaskCoordinatorAsync(SubmitWorkflowRequest input, CollaborationTask task,
        Func<AgentProfile, AgentProfile>? restrict, CancellationToken token)
    {
        var link = InitialCoordinatorOperationLink(task) ?? throw new UnauthorizedAccessException("No initial task operation was admitted.");
        var root = Store.Get(task.SourceRunId!);
        if (ConversationInitialServiceOperation.IsServiceContext(root.Submission))
            return SubmitInitialServiceCoordinatorAsync(input, task, restrict, token);
        var context = ConversationInitialHostOperation.ReadContext(root.Submission) with
            { Mode = "coordinator", Link = link, NativeRequest = null };
        var entry = InitialEntry(root);
        var admission = new InitialTaskOperationAdmission(this, context, entry.OriginScope,
            "task-child-" + context.ProposalSha256, context.ProposalSha256, entry.Origin,
            entry.HostProvenance ?? throw new InvalidDataException("The original host provenance is unavailable."),
            PluginFeatures.RegisterPlanningCoordinatorCapture);
        return SubmitAsyncCore(input with { UserText = "", AssignmentText = null, AcceptedContent = [] }, null,
            new(EventActorKind.Service, "cerebral.collaboration"), restrict, token, initialOperation: admission);
    }

    internal PlanningFeatureObservation ObservePlanningOperation(WorkflowHostCommandObservation original)
    {
        try
        {
            var root = Store.Get(original.Receipt.RunId);
            var context = ConversationInitialHostOperation.ReadContext(root.Submission);
            var entry = InitialEntry(root);
            if (context.Mode != "main" || !ConversationRolePolicy.IsMain(root.Submission) ||
                root.Id != context.RootRunId || root.Submission.ConversationId != context.MainConversationId ||
                entry.RequestId != original.Receipt.RequestId || entry.EffectId != original.Receipt.EffectId ||
                entry.OriginScope != original.Receipt.OriginScope || entry.IntentKey != context.IntentKey ||
                entry.ClientIntentSha256 != context.ProposalSha256 || entry.IntentSha256 != original.Receipt.IntentSha256)
                return new(original, PlanningFeatureLinkState.Unconfirmed, null, "original-root-link-unavailable");
            // Always refresh the same stored receipt; never today's Coordinator or provider.
            var refreshed = Store.InspectHostCommand(root.Id, entry.RequestId) ?? throw new InvalidDataException();
            var task = new CollaborationStore(Journal).FindByRequestId(context.CoordinateRequestId);
            if (task is null)
                return new(refreshed, refreshed.Outcome == WorkflowEffectState.Unknown ? PlanningFeatureLinkState.Unknown :
                    refreshed.Outcome is null or WorkflowEffectState.Prepared or WorkflowEffectState.Dispatched or WorkflowEffectState.RejectedBeforeDispatch
                        ? PlanningFeatureLinkState.AwaitingCoordinator : PlanningFeatureLinkState.Unconfirmed,
                    null, "original-coordinator-not-observed");
            if (task.AttemptNumber != 1 || task.Request.RequestId != context.CoordinateRequestId || task.SourceRunId != root.Id ||
                task.Request.SourceConversationId != context.MainConversationId || task.SourceProfileId != root.Submission.ProfileId ||
                task.SourceProjectId != root.Submission.ProjectId)
                return new(refreshed, PlanningFeatureLinkState.Unconfirmed, null, "original-coordinator-task-changed");
            if (task.TargetRunId is null)
                return new(refreshed, PlanningFeatureLinkState.Unconfirmed, null, "original-attempt-not-attached");
            if (task.TargetRunId != task.AttemptId || Store.TryGet(task.TargetRunId) is not { } child)
                return new(refreshed, PlanningFeatureLinkState.Unconfirmed, null, "original-coordinator-run-unavailable");
            var childContext = ConversationInitialHostOperation.ReadContext(child.Submission);
            var expectedLink = new InitialTaskOperationLink(entry.RequestId, entry.EffectId, task.Id, task.AttemptId, task.TargetRunId);
            var source = legacy.Get<CoordinatorSourceBinding>("coordination-source", child.Id);
            var leafEntry = InitialEntry(child);
            if (!ConversationRolePolicy.IsCoordinator(child.Submission) || childContext.Mode != "coordinator" ||
                childContext.Link != expectedLink || childContext.RootRunId != root.Id ||
                !JsonElement.DeepEquals(CerebralJson.Element(childContext.Proposal), CerebralJson.Element(context.Proposal)) ||
                child.Submission.ConversationId != task.Request.TargetConversationId || child.Submission.ProfileId != task.TargetProfileId ||
                child.Submission.ProjectId != task.TargetProjectId || source?.SourceRunId != root.Id ||
                source.TargetRunId != child.Id || source.InitialOperation != expectedLink ||
                leafEntry.OriginScope != entry.OriginScope || leafEntry.Origin != entry.Origin ||
                leafEntry.IntentKey != "task-child-" + context.ProposalSha256 || leafEntry.ClientIntentSha256 != context.ProposalSha256 ||
                !JsonElement.DeepEquals(leafEntry.HostProvenance ?? default, entry.HostProvenance ?? default))
                return new(refreshed, PlanningFeatureLinkState.Unconfirmed, null, "original-native-operation-link-changed");
            var leaf = Store.InspectHostCommand(child.Id, leafEntry.RequestId);
            return leaf is null ? new(refreshed, PlanningFeatureLinkState.AwaitingLeaf, null, "original-leaf-not-observed") :
                new(refreshed, PlanningFeatureLinkState.LeafObserved, leaf, "original-leaf-observed");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or JsonException)
        { return new(original, PlanningFeatureLinkState.Unconfirmed, null, "original-operation-link-unavailable"); }
    }

    internal WorkflowHostCommandReceipt VerifyPlanningProviderBoundary(string rootRunId, string leafRunId, string leafEffectId)
    {
        var leafRun = Store.Get(leafRunId);
        var context = ConversationInitialHostOperation.ReadContext(leafRun.Submission);
        if (context.Mode != "coordinator" || context.RootRunId != rootRunId ||
            leafRun.Effect is not { State: WorkflowEffectState.Dispatched } effect || effect.Id != leafEffectId ||
            effect.Id != leafRun.Submission.InitialHostOperation!.EffectId || effect.CommandId != CerebralTaskWorkflowSchema.CommandId)
            throw new UnauthorizedAccessException("The actual task provider boundary is not the original linked invocation.");
        var rootEntry = InitialEntry(Store.Get(context.RootRunId));
        var original = Store.InspectHostCommand(context.RootRunId, rootEntry.RequestId) ?? throw new InvalidDataException();
        var observed = ObservePlanningOperation(original);
        if (observed.State != PlanningFeatureLinkState.LeafObserved || observed.Leaf?.Receipt.RunId != leafRunId ||
            observed.Leaf.Receipt.EffectId != leafEffectId || observed.Root.CancellationRequested || observed.Leaf.CancellationRequested)
            throw new UnauthorizedAccessException("The original linked operation is unavailable or cancellation was requested.");
        RequirePlanningInitialDispatch(leafRun, leafRun.Submission.InitialHostOperation);
        return observed.Root.Receipt; // Correlation only; D owns the held live ticket and ACK.
    }

    internal PlanningFeatureObservation RequestPlanningOperationCancellation(WorkflowHostCommandObservation original)
    {
        var root = Runtime.RequestInitialHostOperationCancellation(original.Receipt.RunId, original.Receipt.RequestId)
            ?? throw new InvalidDataException("The original invocation is unavailable.");
        var observed = ObservePlanningOperation(root);
        if (observed.State == PlanningFeatureLinkState.LeafObserved && observed.Leaf is { } leaf)
        {
            // The pure saved-chain read establishes which invocation can be requested. Runtime
            // performs original data-scope admission again; this never cancels a run or tree.
            _ = Runtime.RequestInitialHostOperationCancellation(leaf.Receipt.RunId, leaf.Receipt.RequestId);
            return ObservePlanningOperation(root);
        }
        return observed;
    }
}
