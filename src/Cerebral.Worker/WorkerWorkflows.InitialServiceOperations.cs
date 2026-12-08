using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

internal sealed record InitialServiceCandidate(WorkflowInitialHostOperationRequest Request,
    InitialServiceCommandContext Context);

public sealed partial class WorkerWorkflows
{
    internal const string InitialServiceInstruction = "Execute the exact host-admitted service operation and retain its original receipt.";

    private sealed class InitialServiceOperationAdmission(WorkerWorkflows host,
        InitialServiceCommandContext context, string scope, string intent, string digest,
        string origin, JsonElement provenance, Action<WorkflowInitialHostOperationRequest> register) : IInitialOperationAdmission
    {
        public WorkflowInitialHostOperationRequest? Request { get; private set; }
        internal WorkflowHostCommandReceipt? Receipt { get; private set; }
        public IReadOnlyList<string> AdditionalPackageContributions => [context.Target.CommandId];

        public void Capture(WorkflowSubmission candidate)
        {
            var main = context.Mode == "main";
            Request = new(candidate, scope, intent, digest, origin,
                main ? WorkerWorkflowEffects.OwnedCoordinateCommand : context.Target.CommandId,
                main ? 1 : context.Target.CommandVersion,
                main ? CerebralJson.Element(new { requestId = context.CoordinateRequestId, instruction = InitialServiceInstruction })
                    : context.Arguments.Clone(),
                main ? "Run the committed service operation." : "Execute the linked service operation.")
            { HostContext = ConversationInitialServiceOperation.Freeze(context), HostProvenance = provenance.Clone() };
            _ = host.RequireInitialServiceCandidate(Request);
            register(Request); // Actual provider/caller proof is captured by D outside both databases.
        }

        public WorkflowRun Submit(WorkflowSubmission candidate)
        {
            var request = Request ?? throw new InvalidOperationException("The initial service candidate was not captured.");
            if (!JsonElement.DeepEquals(CerebralJson.Element(candidate), CerebralJson.Element(request.Submission)))
                throw new WorkflowConflictException("The captured service submission changed before admission.");
            Receipt = host.Runtime.SubmitInitialHostOperation(request);
            return host.Store.Get(Receipt.RunId);
        }
    }

    private static (string Mode, string RootRunId, InitialTaskOperationLink? Link) InitialOperationPresentationIdentity(
        WorkflowSubmission submission)
    {
        if (ConversationInitialServiceOperation.IsServiceContext(submission))
        {
            var service = ConversationInitialServiceOperation.ReadContext(submission);
            return (service.Mode, service.RootRunId, service.Link);
        }
        var task = ConversationInitialHostOperation.ReadContext(submission);
        return (task.Mode, task.RootRunId, task.Link);
    }

    // Preclassification observes only actual saved state. It creates no path preparation,
    // provider lease, run or right to dispatch. Final admission still repeats all fences.
    internal bool IsInitialServiceMainBusy(string mainConversationId)
    {
        var main = Store.GetConversation(ConversationWorkflowModule.DefinitionId, mainConversationId);
        if (main is null)
            return new MainContextBindings(legacy).HasSavedMembers(mainConversationId);
        if (Store.TryGet(main.LatestRunId) is not { IsTerminal: true } previous) return true;
        if (previous.Submission.InitialHostOperation is not null)
        {
            var coordinateId = ConversationInitialServiceOperation.IsServiceContext(previous.Submission)
                ? ConversationInitialServiceOperation.ReadContext(previous.Submission).CoordinateRequestId
                : ConversationInitialHostOperation.ReadContext(previous.Submission).CoordinateRequestId;
            var task = new CollaborationStore(Journal).FindByRequestId(coordinateId);
            if (task is not null && (task.SourceRunId != previous.Id ||
                task.TargetRunId is null && !task.IsTerminal ||
                task.TargetRunId is { } target && Store.TryGet(target) is not { IsTerminal: true })) return true;
        }
        var root = OwnedContexts.Read(main.Id, main.ProfileId, main.ProjectId);
        if (root.AdmissionClosed) return true;
        var member = root.Members.SingleOrDefault(value => value.Role == "coordinator");
        if (member is null) return false;
        if (member.Retired) return true;
        if (member.PendingAdmissionRunId is { } pending && Store.TryGet(pending) is not { IsTerminal: true }) return true;
        var conversation = Store.GetConversation(member.DefinitionId, member.ConversationId);
        return conversation is not null && Store.TryGet(conversation.LatestRunId) is not { IsTerminal: true };
    }

    private (AgentProfile Profile, WorkerPluginFeatureOwnerChatSelection Selection) CaptureInitialOwnerOperation(
        IWorkerPlanningFeatureCaller caller, PluginFeatureProposalV1 proposal, string runId)
    {
        caller.RequireProposal(proposal.IntentKey, proposal.ProposalSha256);
        var selection = caller.RequireOwnerChatSelection(proposal.IntentKey, proposal.ProposalSha256);
        if (!caller.IsOwnerChatSelectionCurrent || caller.Lifetime.IsCancellationRequested ||
            caller.Identity.ConversationId != proposal.ExpectedChat.ConversationId)
            throw new UnauthorizedAccessException("The original owner action selection is no longer current.");
        var profile = legacy.Get<AgentProfile>("agent", selection.ProfileId) ??
            throw new UnauthorizedAccessException("The selected Main profile is unavailable.");
        if (profile.Revision != selection.ProfileRevision || profile.WorkerId != "local" || profile.Role is not ("lead" or "helper"))
            throw new UnauthorizedAccessException("The actual selected Main profile changed.");
        var mainId = caller.Identity.ConversationId;
        if (OwnedContexts.Owner(mainId) is not null)
            throw new UnauthorizedAccessException("Only the actual Main chat can start this owner operation.");
        var original = Store.ReadOriginalConversationSubmission(ConversationWorkflowModule.DefinitionId, mainId);
        if (original is null)
        {
            var prepared = ConversationPathGrants.ReadStored(legacy, mainId)?.InitialPreparation ??
                throw new WorkflowConflictException("The actual Main host must confirm its first-operation path preparation.");
            if (prepared.Initial.FirstRequestId != runId || prepared.Initial.ProfileId != profile.Id ||
                prepared.Initial.ExpectedProfileRevision != profile.Revision || prepared.Initial.ProjectId != selection.ProjectId)
                throw new WorkflowConflictException("This initial preparation belongs to another immutable first request.");
        }
        else if (original.ProfileId != profile.Id || original.ProjectId != selection.ProjectId)
            throw new UnauthorizedAccessException("The saved Main owner or project differs from the committed selection.");
        return (profile, selection);
    }

    internal async Task<WorkflowHostCommandReceipt> AdmitInitialServiceOperationAsync(IWorkerPlanningFeatureCaller caller,
        PluginFeatureProposalV1 proposal, InitialServiceTarget target, JsonElement provenance, string origin,
        Action<WorkflowInitialHostOperationRequest> registerCapturedAdmission, CancellationToken token)
    {
        PluginFeatureContractV1.Validate(proposal);
        var runId = PluginFeatureInitialOperationIdentity.MainRunId(proposal);
        if (Runtime.FindInitialHostOperationByIntent(caller.Identity.OriginScope, proposal.IntentKey, proposal.ProposalSha256) is { } prior)
            return prior.Receipt;
        if (IsInitialServiceMainBusy(caller.Identity.ConversationId)) throw new PlanningMainBusyException();
        var (profile, selection) = CaptureInitialOwnerOperation(caller, proposal, runId);
        var context = new InitialServiceCommandContext(1, ConversationInitialServiceOperation.ExecutionShape, "main",
            caller.Identity.ConversationId, runId, PluginFeatureInitialOperationIdentity.CoordinateRequestId(proposal),
            proposal with { Arguments = proposal.Arguments.Clone() }, target);
        _ = ConversationInitialServiceOperation.Freeze(context);
        var admission = new InitialServiceOperationAdmission(this, context, caller.Identity.OriginScope,
            proposal.IntentKey, proposal.ProposalSha256, origin, provenance, registerCapturedAdmission);
        var input = selection.ProjectId is null ? WorkflowContract.EmptyObject : CerebralJson.Element(new { projectId = selection.ProjectId });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, caller.Lifetime);
        await SubmitAsyncCore(new(runId, caller.Identity.ConversationId, profile.Id, ConversationWorkflowModule.DefinitionId,
            ConversationWorkflowModule.DefinitionVersion, "", null, input, profile.MaxSteps), null, null, null,
            linked.Token, initialOperation: admission).ConfigureAwait(false);
        return admission.Receipt ?? throw new InvalidOperationException("The original service admission was not retained.");
    }

    internal static void ValidateInitialServiceOriginalProposal(WorkflowInitialHostOperationRequest request)
    {
        var context = ConversationInitialServiceOperation.ReadContext(request.HostContext ?? throw new InvalidDataException());
        var main = context.Mode == "main";
        if (request.ClientIntentSha256 != context.ProposalSha256 ||
            request.IntentKey != (main ? context.IntentKey : PluginFeatureInitialOperationIdentity.ChildIntentKey(context.Proposal)) ||
            request.Submission.RequestId != (main ? context.RootRunId : context.Link!.TargetRunId) ||
            request.CommandId != (main ? WorkerWorkflowEffects.OwnedCoordinateCommand : context.Target.CommandId) ||
            request.CommandVersion != (main ? 1 : context.Target.CommandVersion) ||
            !JsonElement.DeepEquals(request.Arguments, main
                ? CerebralJson.Element(new { requestId = context.CoordinateRequestId, instruction = InitialServiceInstruction })
                : context.Arguments))
            throw new UnauthorizedAccessException("The immutable original service proposal or mapped command changed.");
    }

    internal InitialServiceCandidate RequireInitialServiceCandidate(WorkflowInitialHostOperationRequest request)
    {
        ValidateInitialServiceOriginalProposal(request);
        var context = ConversationInitialServiceOperation.ReadContext(request.HostContext!.Value);
        var candidate = request.Submission;
        RequireDeterministicInitialOutputPolicy(candidate);
        if (candidate.InitialHostOperation is not null || candidate.UserText.Length != 0 || candidate.AcceptedContent.Count != 0 ||
            candidate.DefinitionId != ConversationWorkflowModule.DefinitionId ||
            candidate.DefinitionVersion != ConversationWorkflowModule.DefinitionVersion || candidate.ParentRunId is not null ||
            candidate.EffectiveStepLimit < (context.Mode == "main" ? 3 : 2))
            throw new UnauthorizedAccessException("The initial service candidate is not its genuine built-in Main or Coordinator.");
        var snapshot = WorkerExecutionSnapshot.Read(candidate.SettingsSnapshot);
        if (snapshot.RoutingFingerprint != WorkerExecutionSnapshot.RoutingFingerprint(configuration.Get()))
            throw new UnauthorizedAccessException("The captured service configuration changed.");
        RequireSelectedToolOwnersCurrent(snapshot);
        RecheckWorkflowPortableSettings(snapshot);
        var effective = NarrowOwnedExecutionPolicy(candidate,
            WorkerExecutionSnapshot.NewInstanceProfile(legacy, snapshot, candidate.ProfileId), forNewInstance: true);
        var provider = Registry.GetCommand(context.Target.CommandId, context.Target.CommandVersion);
        if (provider is not IWorkflowResumableCommandHandler ||
            PluginFeatureContractV1.ComputeSchemaSha256(provider.Descriptor.InputSchema) != context.Target.InputSchemaSha256 ||
            PluginFeatureContractV1.ComputeSchemaSha256(provider.Descriptor.OutputSchema) != context.Target.OutputSchemaSha256 ||
            packages.Check(candidate, candidate.DefinitionId) is not null || packages.Check(candidate, provider.Descriptor.Id) is not null ||
            !HasCapabilities(candidate, provider.Descriptor.RequiredCapabilities) ||
            provider.Descriptor.RequiredCapabilities.Except(effective.Capabilities, StringComparer.Ordinal).Any())
            throw new UnauthorizedAccessException("The actual provider command is outside the accepted mapping, package graph or grants.");
        WorkflowSchema.Validate(context.Arguments, provider.Descriptor.InputSchema);
        if (context.Mode == "main")
        {
            if (!ConversationRolePolicy.IsMain(candidate) || candidate.ConversationId != context.MainConversationId ||
                OwnedContexts.Owner(candidate.ConversationId) is not null)
                throw new UnauthorizedAccessException("The initial service source is not its actual owner Main.");
        }
        else RequireInitialServiceCoordinatorLink(candidate, context, requireAttached: false, newAdmission: true);
        WorkflowSchema.Validate(request.Arguments, Registry.GetCommand(request.CommandId, request.CommandVersion).Descriptor.InputSchema);
        return new(request with { Arguments = request.Arguments.Clone(), HostContext = request.HostContext?.Clone(),
            HostProvenance = request.HostProvenance?.Clone() }, context);
    }

    internal static bool MatchesInitialServiceCandidate(WorkflowRun candidate, WorkflowInitialHostOperationMarker marker,
        InitialServiceCandidate captured) => marker.SchemaVersion == 1 && marker.HostContext is { } context &&
        JsonElement.DeepEquals(context, captured.Request.HostContext!.Value) && marker.ActionSummary == captured.Request.ActionSummary &&
        JsonElement.DeepEquals(CerebralJson.Element(candidate.Submission with { InitialHostOperation = null,
            ConversationSequence = captured.Request.Submission.ConversationSequence }), CerebralJson.Element(captured.Request.Submission)) &&
        candidate.Effect is { } effect && effect.Id == marker.EffectId && effect.CommandId == captured.Request.CommandId &&
        effect.CommandVersion == captured.Request.CommandVersion && JsonElement.DeepEquals(effect.Arguments, captured.Request.Arguments);

    internal void RequireInitialServiceDispatch(WorkflowRun run, WorkflowInitialHostOperationMarker marker)
    {
        var actual = Store.Get(run.Id);
        if (!JsonElement.DeepEquals(CerebralJson.Element(actual.Submission), CerebralJson.Element(run.Submission)) ||
            !JsonElement.DeepEquals(CerebralJson.Element(actual.Submission.InitialHostOperation), CerebralJson.Element(marker)))
            throw new UnauthorizedAccessException("The original initial service submission changed.");
        var entry = InitialEntry(actual);
        if (entry.CancellationRequested) throw new OperationCanceledException("The original service invocation was cancelled.");
        var effect = ResolveInitialServiceEffect(actual);
        var request = new WorkflowInitialHostOperationRequest(actual.Submission with { InitialHostOperation = null },
            entry.OriginScope, entry.IntentKey, entry.ClientIntentSha256, entry.Origin,
            effect.CommandId, effect.CommandVersion, effect.Arguments, marker.ActionSummary)
            { HostProvenance = entry.HostProvenance?.Clone(), HostContext = marker.HostContext?.Clone() };
        _ = RequireInitialServiceCandidate(request);
        _ = ConversationPathAuthority.Resolve(legacy, Store, actual.Submission,
            WorkerExecutionSnapshot.Read(actual.Submission.SettingsSnapshot), false);
        var context = ConversationInitialServiceOperation.ReadContext(actual.Submission);
        if (context.Mode == "coordinator")
            RequireInitialServiceCoordinatorLink(actual.Submission, context, requireAttached: true, newAdmission: true);
        RequireCurrentContextContributions(actual.Submission);
    }

    private WorkflowEffect ResolveInitialServiceEffect(WorkflowRun run)
    {
        var effectId = run.Submission.InitialHostOperation?.EffectId ?? throw new InvalidDataException("The original initial marker is absent.");
        // Resume restores this same invocation as current while its frame remains for
        // final settlement. Match Core's current-first lookup, never a nested E1 state.
        if (run.Effect is { } current && current.Id == effectId) return current;
        var effects = (run.ContinuationFrames ?? []).Select(frame => frame.Invocation.Effect)
            .Where(effect => effect.Id == effectId).ToArray();
        if (effects.Length != 1) throw new UnauthorizedAccessException("The original initial effect is missing or ambiguous.");
        return effects[0];
    }

    private void RequireInitialServiceCoordinatorLink(WorkflowSubmission candidate, InitialServiceCommandContext context,
        bool requireAttached, bool newAdmission)
    {
        if (context.Mode != "coordinator" || context.Link is not { } link || candidate.RequestId != link.TargetRunId ||
            !ConversationRolePolicy.IsCoordinator(candidate)) throw new UnauthorizedAccessException("The actual service Coordinator identity is missing.");
        var root = Store.Get(context.RootRunId);
        var rootContext = ConversationInitialServiceOperation.ReadContext(root.Submission);
        var rootEntry = InitialEntry(root);
        var task = new CollaborationStore(Journal).Get(link.TaskId);
        var member = OwnedContexts.Owner(candidate.ConversationId);
        if (rootContext.Mode != "main" || !ConversationRolePolicy.IsMain(root.Submission) ||
            newAdmission && (root.IsTerminal || root.CancelRequested || rootEntry.CancellationRequested) ||
            rootContext.RootRunId != root.Id || root.Submission.ConversationId != context.MainConversationId ||
            rootContext.MainConversationId != context.MainConversationId ||
            rootEntry.IntentKey != context.IntentKey || rootEntry.ClientIntentSha256 != context.ProposalSha256 ||
            root.Submission.InitialHostOperation!.HostRequestId != link.RootHostRequestId ||
            root.Submission.InitialHostOperation.EffectId != link.RootEffectId ||
            !JsonElement.DeepEquals(CerebralJson.Element(rootContext.Proposal), CerebralJson.Element(context.Proposal)) ||
            rootContext.Target != context.Target || task.SourceRunId != root.Id || task.Request.RequestId != context.CoordinateRequestId ||
            task.AttemptNumber != 1 || task.AttemptId != link.AttemptId ||
            task.TargetRunId is not null && task.TargetRunId != link.TargetRunId || requireAttached && task.TargetRunId != candidate.RequestId ||
            task.SourceProfileId != root.Submission.ProfileId || task.SourceProjectId != root.Submission.ProjectId ||
            task.Request.SourceConversationId != root.Submission.ConversationId || task.Request.TargetConversationId != candidate.ConversationId ||
            task.TargetProfileId != candidate.ProfileId || task.TargetProjectId != candidate.ProjectId ||
            member is not { Role: "coordinator" } || newAdmission && member.Retired ||
            member.MainConversationId != context.MainConversationId || member.ProfileId != candidate.ProfileId || member.ProjectId != candidate.ProjectId ||
            OwnedSourceBinding(candidate) is not { } source || source.SourceRunId != root.Id || source.InitialOperation != link)
            throw new UnauthorizedAccessException("The exact original Main/task/attempt/service Coordinator lineage changed.");
        if (requireAttached)
        {
            var childEntry = InitialEntry(Store.Get(candidate.RequestId));
            if (childEntry.OriginScope != rootEntry.OriginScope || childEntry.Origin != rootEntry.Origin ||
                childEntry.IntentKey != PluginFeatureInitialOperationIdentity.ChildIntentKey(context.Proposal) ||
                childEntry.ClientIntentSha256 != context.ProposalSha256 ||
                !JsonElement.DeepEquals(childEntry.HostProvenance ?? default, rootEntry.HostProvenance ?? default))
                throw new UnauthorizedAccessException("The actual service Coordinator lost its original receipt attribution.");
        }
    }

    internal string RequireInitialServiceContinuationSource(WorkflowRun run, WorkerPluginFeatureCommand loadedCommand, bool newAdmission)
    {
        var actual = Store.Get(run.Id);
        if (!JsonElement.DeepEquals(CerebralJson.Element(run.Submission), CerebralJson.Element(actual.Submission)))
            throw new UnauthorizedAccessException("The actual continuation submission changed.");
        var context = ConversationInitialServiceOperation.ReadContext(actual.Submission);
        RequireInitialServiceCoordinatorLink(actual.Submission, context, requireAttached: true, newAdmission: newAdmission);
        var original = ResolveInitialServiceEffect(actual);
        if (original.CommandId != context.Target.CommandId || original.CommandVersion != context.Target.CommandVersion ||
            !JsonElement.DeepEquals(original.Arguments, context.Arguments) ||
            original.State is not (WorkflowEffectState.Prepared or WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
            throw new UnauthorizedAccessException("The genuine initial service source lost its original provider invocation.");
        if (newAdmission)
        {
            if (actual.CancelRequested || actual.IsTerminal || InitialEntry(actual).CancellationRequested ||
                original.State == WorkflowEffectState.Unknown)
                throw new OperationCanceledException("The original service source no longer admits work.");
            RequireInitialServiceDispatch(actual, actual.Submission.InitialHostOperation!);
        }
        // D separately proves the actual current loaded command and its own emission/ticket.
        // A nested service command is not relabelled as the initial provider E0.
        var current = run.Effect ?? throw new UnauthorizedAccessException("The actual command effect is absent.");
        if (current.CommandId != loadedCommand.Descriptor.Id || current.CommandVersion != loadedCommand.Descriptor.Version ||
            !current.CommandId.StartsWith(loadedCommand.PackageId + ":", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The actual loaded service command does not match its source effect.");
        if (current.Id == original.Id && (loadedCommand.PackageId != context.Target.ProviderId ||
            loadedCommand.Version != context.Target.ProviderVersion || loadedCommand.Generation != context.Target.ProviderGeneration ||
            loadedCommand.Fingerprint != context.Target.ProviderFingerprint))
            throw new UnauthorizedAccessException("The original initial provider binding changed.");
        if (current.Id != original.Id && !(actual.ContinuationFrames ?? []).Any(frame => frame.Invocation.Effect.Id == original.Id))
            throw new UnauthorizedAccessException("The nested command has no exact held initial invocation.");
        return context.MainConversationId;
    }

    private InitialTaskOperationLink InitialServiceCoordinatorLink(CollaborationTask task)
    {
        var source = Store.Get(task.SourceRunId ?? throw new UnauthorizedAccessException("The original Main is absent."));
        var context = ConversationInitialServiceOperation.ReadContext(source.Submission);
        var marker = source.Submission.InitialHostOperation!;
        if (context.Mode != "main" || source.Id != context.RootRunId || source.IsTerminal || source.CancelRequested ||
            source.Effect is not { State: WorkflowEffectState.Dispatched } effect || effect.Id != marker.EffectId ||
            effect.CommandId != WorkerWorkflowEffects.OwnedCoordinateCommand || task.AttemptNumber != 1 ||
            task.Request.RequestId != context.CoordinateRequestId || task.Request.SourceConversationId != context.MainConversationId ||
            task.SourceProfileId != source.Submission.ProfileId || task.SourceProjectId != source.Submission.ProjectId || InitialEntry(source).CancellationRequested)
            throw new UnauthorizedAccessException("The service Coordinator admission has no exact dispatched Main source.");
        return new(marker.HostRequestId, marker.EffectId, task.Id, task.AttemptId, task.AttemptId);
    }

    private Task<WorkflowRun> SubmitInitialServiceCoordinatorAsync(SubmitWorkflowRequest input, CollaborationTask task,
        Func<AgentProfile, AgentProfile>? restrict, CancellationToken token)
    {
        var root = Store.Get(task.SourceRunId!);
        var context = ConversationInitialServiceOperation.ReadContext(root.Submission) with
            { Mode = "coordinator", Link = InitialServiceCoordinatorLink(task) };
        var entry = InitialEntry(root);
        var admission = new InitialServiceOperationAdmission(this, context, entry.OriginScope,
            PluginFeatureInitialOperationIdentity.ChildIntentKey(context.Proposal), context.ProposalSha256, entry.Origin,
            entry.HostProvenance ?? throw new InvalidDataException("The original service provenance is absent."),
            PluginFeatures.RegisterPlanningCoordinatorCapture);
        return SubmitAsyncCore(input with { UserText = "", AssignmentText = null, AcceptedContent = [] }, null,
            new(EventActorKind.Service, "cerebral.collaboration"), restrict, token, initialOperation: admission);
    }

    internal PlanningFeatureObservation ObserveInitialServiceOperation(WorkflowHostCommandObservation original)
    {
        try
        {
            var root = Store.Get(original.Receipt.RunId);
            var context = ConversationInitialServiceOperation.ReadContext(root.Submission);
            var entry = InitialEntry(root);
            if (context.Mode != "main" || !ConversationRolePolicy.IsMain(root.Submission) || root.Id != context.RootRunId ||
                root.Submission.ConversationId != context.MainConversationId || entry.RequestId != original.Receipt.RequestId ||
                entry.EffectId != original.Receipt.EffectId || entry.OriginScope != original.Receipt.OriginScope ||
                entry.IntentKey != context.IntentKey || entry.ClientIntentSha256 != context.ProposalSha256 || entry.IntentSha256 != original.Receipt.IntentSha256)
                throw new InvalidDataException("The original service root link changed.");
            var refreshed = Store.InspectHostCommand(root.Id, entry.RequestId) ?? throw new InvalidDataException();
            var task = new CollaborationStore(Journal).FindByRequestId(context.CoordinateRequestId);
            if (task is null)
                return new(refreshed, refreshed.Outcome == WorkflowEffectState.Unknown ? PlanningFeatureLinkState.Unknown :
                    refreshed.Outcome is null or WorkflowEffectState.Prepared or WorkflowEffectState.Dispatched or WorkflowEffectState.RejectedBeforeDispatch
                        ? PlanningFeatureLinkState.AwaitingCoordinator : PlanningFeatureLinkState.Unconfirmed, null, "original-service-coordinator-not-observed");
            if (task.AttemptNumber != 1 || task.SourceRunId != root.Id || task.Request.RequestId != context.CoordinateRequestId ||
                task.TargetRunId is null || task.TargetRunId != task.AttemptId || Store.TryGet(task.TargetRunId) is not { } child)
                throw new InvalidDataException("The original service attempt is not attached.");
            var childContext = ConversationInitialServiceOperation.ReadContext(child.Submission);
            RequireInitialServiceCoordinatorLink(child.Submission, childContext, requireAttached: true, newAdmission: false);
            var childEntry = InitialEntry(child);
            if (childContext.RootRunId != root.Id || childContext.Link != new InitialTaskOperationLink(entry.RequestId, entry.EffectId,
                    task.Id, task.AttemptId, child.Id) || childEntry.OriginScope != entry.OriginScope || childEntry.Origin != entry.Origin ||
                childEntry.IntentKey != PluginFeatureInitialOperationIdentity.ChildIntentKey(context.Proposal) ||
                childEntry.ClientIntentSha256 != context.ProposalSha256 ||
                !JsonElement.DeepEquals(childEntry.HostProvenance ?? default, entry.HostProvenance ?? default))
                throw new InvalidDataException("The original service leaf identity changed.");
            var leaf = Store.InspectHostCommand(child.Id, childEntry.RequestId);
            return leaf is null ? new(refreshed, PlanningFeatureLinkState.AwaitingLeaf, null, "original-service-leaf-not-observed") :
                new(refreshed, PlanningFeatureLinkState.LeafObserved, leaf, "original-service-leaf-observed");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { return new(original, PlanningFeatureLinkState.Unconfirmed, null, "original-service-link-unavailable"); }
    }

    internal WorkflowHostCommandReceipt VerifyInitialServiceProviderBoundary(string rootRunId, string leafRunId, string leafEffectId)
    {
        var leaf = Store.Get(leafRunId);
        var context = ConversationInitialServiceOperation.ReadContext(leaf.Submission);
        if (context.Mode != "coordinator" || context.RootRunId != rootRunId ||
            leaf.Effect is not { State: WorkflowEffectState.Dispatched } effect || effect.Id != leafEffectId ||
            leaf.Submission.InitialHostOperation?.EffectId != effect.Id || effect.CommandId != context.Target.CommandId ||
            effect.CommandVersion != context.Target.CommandVersion)
            throw new UnauthorizedAccessException("The service provider boundary is not the original mapped E0.");
        var rootEntry = InitialEntry(Store.Get(rootRunId));
        var original = Store.InspectHostCommand(rootRunId, rootEntry.RequestId) ?? throw new InvalidDataException();
        var flow = ObserveInitialServiceOperation(original);
        if (flow.State != PlanningFeatureLinkState.LeafObserved || flow.Leaf?.Receipt.RunId != leafRunId ||
            flow.Leaf.Receipt.EffectId != leafEffectId || flow.Root.CancellationRequested || flow.Leaf.CancellationRequested)
            throw new UnauthorizedAccessException("The exact service root/leaf chain is unavailable or cancelled.");
        RequireInitialServiceDispatch(leaf, leaf.Submission.InitialHostOperation!);
        return flow.Root.Receipt;
    }

    internal PlanningFeatureObservation RequestInitialServiceOperationCancellation(WorkflowHostCommandObservation original)
    {
        // Core's initial cancellation admission owns the atomic external-root to exact
        // admitted Coordinator/frame/descendant join. Never split this into two commits.
        var root = Runtime.RequestInitialHostOperationCancellation(original.Receipt.RunId, original.Receipt.RequestId)
            ?? throw new InvalidDataException("The original service invocation is unavailable.");
        return ObserveInitialServiceOperation(root);
    }
}
