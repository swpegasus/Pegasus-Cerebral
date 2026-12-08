using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

// This adapter exposes a generic task operation. Planning-specific navigation, titles and
// translations belong to packages, not to this host's authority or execution protocol.
internal sealed partial class WorkerPluginFeatureAdmission : IWorkflowInitialHostCommandAdmission
{
    // Identifies this actual immutable registry instance. It is not an installation identity,
    // binary hash or durable permission, and cannot revive a ticket after a Worker restart.
    private readonly string hostTaskFeatureGeneration = "host-registry-" + Guid.NewGuid().ToString("N");

    private sealed record HostTaskFeatureBinding(WorkflowRegistry Registry,
        IWorkflowCommandHandler Handler, string Generation, string MappingSha256, string Fingerprint);

    private const string TaskOperationExecutionShape = "owned-main-task-operation/1";
    private sealed record HostOperationMapping(string ExecutionShape, string NativeInputSchemaSha256,
        string NativeOutputSchemaSha256);

    private readonly ConcurrentDictionary<string, InitialFeatureTicket> initialFeatures = new(StringComparer.Ordinal);
    private readonly AsyncLocal<InitialFeatureCommitScope?> initialFeatureCommit = new();

    private sealed record InitialFeatureCapture(WorkflowInitialHostOperationRequest Request, JsonElement FrozenRequest,
        InitialTaskOperationContext Context, Func<WorkflowRun, WorkflowInitialHostOperationMarker, bool> Matches)
    {
        internal SavedFeatureProof? Recovery { get; init; }
    }

    // Shared active state invalidates inherited ExecutionContext copies on disposal. Thread
    // affinity and a one-use phase additionally prevent another task from borrowing this scope.
    private sealed class InitialFeatureCommitScope(WorkerPluginFeatureAdmission owner,
        InitialFeatureTicket ticket, InitialFeatureCapture capture, InitialFeatureCommitScope? previous) : IDisposable
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private int active = 1, phase;
        internal InitialFeatureTicket Ticket { get; } = ticket;
        internal InitialFeatureCapture Capture { get; } = capture;
        internal void RequireCurrent(string originScope)
        {
            if (Volatile.Read(ref active) == 0 || Environment.CurrentManagedThreadId != thread ||
                !ReferenceEquals(owner.initialFeatureCommit.Value, this) ||
                originScope != Capture.Request.OriginScope || !Ticket.Caller.IsCurrent ||
                !Ticket.Caller.IsOwnerChatSelectionCurrent || Ticket.Caller.Lifetime.IsCancellationRequested)
                throw new UnauthorizedAccessException("The exact initial commit scope is absent, expired or changed.");
        }
        internal void RequireRequest(WorkflowInitialHostOperationRequest request)
        {
            RequireCurrent(request.OriginScope);
            if (!JsonElement.DeepEquals(Capture.FrozenRequest, CerebralJson.Element(request)))
                throw new UnauthorizedAccessException("The initial commit request differs from its frozen capture.");
        }
        internal void Begin(WorkflowInitialHostOperationRequest request)
        {
            RequireRequest(request);
            if (Interlocked.CompareExchange(ref phase, 1, 0) != 0)
                throw new UnauthorizedAccessException("The initial commit scope was already consumed.");
        }
        internal void CaptureStamp(WorkflowInitialHostOperationRequest request)
        {
            RequireRequest(request);
            if (Interlocked.CompareExchange(ref phase, 2, 1) != 1)
                throw new UnauthorizedAccessException("The original proposal proof is missing or the commit scope was reused.");
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref active, 0) == 0) return;
            if (ReferenceEquals(owner.initialFeatureCommit.Value, this)) owner.initialFeatureCommit.Value = previous;
        }
    }

    internal IDisposable EnterInitialFeatureCommitScope(WorkflowInitialHostOperationRequest request) =>
        ConversationInitialServiceOperation.IsServiceContext(request.HostContext)
            ? EnterInitialServiceCommitScope(request)
            : state.WithTransactionFreeGate(() =>
        {
            var context = ConversationInitialHostOperation.ReadContext(request.HostContext ?? throw new InvalidDataException());
            if (!initialFeatures.TryGetValue(context.RootRunId, out var ticket))
                throw new UnauthorizedAccessException("The original held initial capture is unavailable.");
            var capture = (context.Mode == "main" ? ticket.Root : ticket.Child)
                ?? throw new UnauthorizedAccessException("No genuine initial candidate was captured.");
            if (!JsonElement.DeepEquals(capture.FrozenRequest, CerebralJson.Element(request)))
                throw new UnauthorizedAccessException("The initial commit cannot substitute its captured request.");
            // All live caller/process/selection/binding checks happen before either database
            // transaction. The Runtime callbacks below consume only this exact captured proof.
            RequireInitialTicketCurrent(ticket);
            _ = ValidateOriginalInitialProposal(request, ticket.Caller);
            if (context.Mode == "coordinator")
            {
                var actual = WorkerPluginFeatureDispatch.Current;
                if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
                    actual.Context.RunId != context.RootRunId || actual.Context.EffectId != context.Link!.RootEffectId)
                    throw new UnauthorizedAccessException("The child commit lost its genuine root handler scope.");
            }
            var scope = new InitialFeatureCommitScope(this, ticket, capture, initialFeatureCommit.Value);
            initialFeatureCommit.Value = scope;
            return (IDisposable)scope;
        });

    private InitialFeatureCommitScope RequireInitialCommitScope(WorkflowInitialHostOperationRequest request)
    {
        var scope = initialFeatureCommit.Value ??
            throw new UnauthorizedAccessException("A new initial commit requires its private outside-transaction capture.");
        scope.RequireRequest(request);
        return scope;
    }

    private IWorkerPluginFeatureCaller RequireInitialDataCaller(string originScope)
    {
        if (initialServiceCommit.Value is { } service)
        {
            service.RequireCurrent(originScope);
            return service.Ticket.Caller;
        }
        if (initialFeatureCommit.Value is { } scope)
        {
            scope.RequireCurrent(originScope);
            return scope.Ticket.Caller;
        }
        // Missing commit scope must refuse BEFORE any external caller probe if a caller
        // accidentally invokes a data/lookup callback while holding the owner transaction.
        return state.WithTransactionFreeGate(() => RequireInitialExecutionCaller(originScope));
    }

    private sealed class InitialFeatureTicket(IWorkerPlanningFeatureCaller caller,
        WorkerPluginFeatureOwnerChatSelection selection, HostTaskFeatureBinding binding,
        FeatureProvenance provenance, PluginFeatureProposalV1 proposal, Action releaseCapacity)
    {
        internal string Stamp { get; } = Guid.NewGuid().ToString("N");
        internal IWorkerPlanningFeatureCaller Caller { get; } = caller;
        internal WorkerPluginFeatureOwnerChatSelection Selection { get; } = selection;
        internal HostTaskFeatureBinding Binding { get; } = binding;
        internal FeatureProvenance Provenance { get; } = provenance;
        internal PluginFeatureProposalV1 Proposal { get; } = proposal;
        internal SavedFeatureProof? Recovery { get; init; }
        private InitialFeatureCapture? root, child;
        internal InitialFeatureCapture? Root => Volatile.Read(ref root);
        internal InitialFeatureCapture? Child => Volatile.Read(ref child);
        private WorkflowHostCommandReceipt? receipt;
        internal WorkflowHostCommandReceipt? Receipt => Volatile.Read(ref receipt);
        private Action? release = releaseCapacity;
        private int providerDispatched;
        internal bool ProviderDispatched => Volatile.Read(ref providerDispatched) != 0;
        internal bool MarkDispatched() => Interlocked.CompareExchange(ref providerDispatched, 1, 0) == 0;
        internal void Bind(WorkflowHostCommandReceipt value)
        {
            var prior = Interlocked.CompareExchange(ref receipt, value, null);
            if (prior is not null && (prior.RequestId != value.RequestId || prior.RunId != value.RunId || prior.EffectId != value.EffectId))
                throw new WorkflowConflictException("The original task operation receipt changed.");
        }
        internal void Capture(InitialFeatureCapture value)
        {
            var prior = value.Context.Mode == "main"
                ? Interlocked.CompareExchange(ref root, value, null)
                : Interlocked.CompareExchange(ref child, value, null);
            if (prior is not null && !JsonElement.DeepEquals(prior.FrozenRequest, value.FrozenRequest))
                throw new WorkflowConflictException("An initial task operation cannot substitute its captured candidate.");
        }
        internal void Release() => Interlocked.Exchange(ref release, null)?.Invoke();
    }

    private void ReleaseInitialTicket(InitialFeatureTicket ticket)
    {
        var id = CerebralTaskWorkflowOperationContract.MainRunId(ticket.Proposal);
        if (initialFeatures.TryGetValue(id, out var current) && ReferenceEquals(current, ticket) &&
            initialFeatures.TryRemove(id, out _)) ticket.Release();
    }

    private async Task<PluginFeatureReceiptV1> ProposeTaskOperationAsync(IWorkerPluginFeatureCaller caller,
        PluginFeatureProposalV1 proposal, CancellationToken token)
    {
        if (!CerebralTaskWorkflowOperationContract.IsTaskWorkflowOperation(proposal.Requirement) ||
            !HostTaskVersionCompatible(proposal.Requirement))
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "host-operation-incompatible");
        if (caller is not IWorkerPlanningFeatureCaller native)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unsupported", "owner-selection-witness-unavailable");
        WorkflowSchema.Validate(proposal.Arguments, CerebralTaskWorkflowOperationContract.InputSchema);
        _ = CerebralTaskWorkflowOperationContract.ReadInput(proposal.Arguments);
        var selection = native.RequireOwnerChatSelection(proposal.IntentKey, proposal.ProposalSha256);
        if (!native.IsOwnerChatSelectionCurrent || !native.IsCurrent || native.Lifetime.IsCancellationRequested)
            throw new UnauthorizedAccessException("The original owner selection is no longer current.");
        var binding = CaptureTaskOperationBinding();
        var provenance = WithSavedFeature(CreateTaskOperationProvenance(caller, binding), savedFeature.Value);
        if (!admissionCapacity.Wait(0))
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "feature-admission-capacity");
        var ticket = new InitialFeatureTicket(native, selection, binding, provenance, proposal,
            () => admissionCapacity.Release()) { Recovery = savedFeature.Value };
        var rootId = CerebralTaskWorkflowOperationContract.MainRunId(proposal);
        if (!initialFeatures.TryAdd(rootId, ticket))
        {
            ticket.Release();
            // A simultaneous acceptance may have committed since the first lookup. Absence
            // remains unconfirmed; neither this race nor Busy licenses another identity.
            var prior = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope, proposal.IntentKey, proposal.ProposalSha256);
            if (prior is not null) { caller.AcknowledgeStoredIntent(); return ProjectFeatureReceipt(prior, proposal.ProposalSha256); }
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "original-admission-in-progress");
        }
        try
        {
            var receipt = await host.AdmitPlanningOperationAsync(native, proposal,
                JsonSerializer.SerializeToElement(provenance, ProvenanceJson), CallerOrigin(caller.Identity),
                request => RegisterInitialCapture(ticket, request), token).ConfigureAwait(false);
            ticket.Bind(receipt);
            if (ticket.Root is null)
            {
                // Product-side lookup won an acceptance race. This invocation only recovered
                // saved data and must not wait for or manufacture a new provider boundary.
                caller.AcknowledgeStoredIntent();
                ReleaseInitialTicket(ticket);
            }
            var observed = host.Runtime.InspectInitialHostOperation(receipt.RunId, receipt.RequestId)
                ?? throw new WorkflowConflictException("The original initial operation receipt is unavailable.");
            return ProjectFeatureReceipt(observed, proposal.ProposalSha256);
        }
        catch (PlanningMainBusyException) when (ticket.Root is null)
        {
            ReleaseInitialTicket(ticket);
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "main-safe-point-unavailable");
        }
        catch (DeterministicOutputPolicyUnavailableException) when (ticket.Root is null)
        {
            ReleaseInitialTicket(ticket);
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "deterministic-output-policy-unavailable");
        }
        catch
        {
            // An exceptional reply is not proof of no commit. Keep the original live ticket
            // when lookup itself is uncertain or when its original admission exists.
            try
            {
                var prior = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope, proposal.IntentKey, proposal.ProposalSha256);
                if (prior is null && ticket.Root is null) ReleaseInitialTicket(ticket);
                else if (prior is not null) ticket.Bind(prior.Receipt);
            }
            catch (Exception error) when (Ordinary(error)) { }
            throw;
        }
    }

    private void RegisterInitialCapture(InitialFeatureTicket ticket, WorkflowInitialHostOperationRequest request)
    {
        RequireInitialTicketCurrent(ticket);
        var context = ValidateOriginalInitialProposal(request, ticket.Caller);
        if (context.RootRunId != CerebralTaskWorkflowOperationContract.MainRunId(ticket.Proposal) ||
            context.Proposal != ticket.Proposal && !JsonElement.DeepEquals(
                CerebralJson.Element(context.Proposal), CerebralJson.Element(ticket.Proposal)) ||
            !JsonElement.DeepEquals(request.HostProvenance!.Value, JsonSerializer.SerializeToElement(ticket.Provenance, ProvenanceJson)))
            throw new UnauthorizedAccessException("The initial capture differs from the reviewed original proposal.");
        // Normal snapshot, path, source and task/attempt policy belongs to this actual product
        // admission. It runs outside SQLite, before the candidate is exposed to the Engine.
        var product = host.RequirePlanningInitialCandidate(request);
        var frozen = CerebralJson.Element(request).Clone();
        ticket.Capture(new(request, frozen, context,
            (candidate, marker) => WorkerWorkflows.MatchesPlanningInitialCandidate(candidate, marker, product))
        { Recovery = context.Mode == "main" ? ticket.Recovery : FreshChildProof(ticket.Recovery) });
    }

    internal void RegisterPlanningCoordinatorCapture(WorkflowInitialHostOperationRequest request)
    {
        if (ConversationInitialServiceOperation.IsServiceContext(request.HostContext))
        {
            RegisterInitialServiceCoordinatorCapture(request);
            return;
        }
        var context = ConversationInitialHostOperation.ReadContext(request.HostContext ?? throw new InvalidDataException());
        if (context.Mode != "coordinator" || !initialFeatures.TryGetValue(context.RootRunId, out var ticket))
            throw new UnauthorizedAccessException("The original held task operation is unavailable.");
        _ = RequireInitialExecutionCaller(request.OriginScope);
        var actual = WorkerPluginFeatureDispatch.Current;
        if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
            actual.Context.RunId != context.RootRunId || actual.Context.EffectId != context.Link!.RootEffectId ||
            ticket.Receipt is not { } root || root.RunId != context.RootRunId ||
            root.RequestId != context.Link.RootHostRequestId || root.EffectId != context.Link.RootEffectId)
            throw new UnauthorizedAccessException("The linked candidate is outside the exact held root effect.");
        RegisterInitialCapture(ticket, request);
    }

    private InitialTaskOperationContext ValidateOriginalInitialProposal(WorkflowInitialHostOperationRequest request,
        IWorkerPluginFeatureCaller caller)
    {
        WorkerWorkflows.ValidatePlanningOriginalProposal(request);
        var context = ConversationInitialHostOperation.ReadContext(request.HostContext ?? throw new InvalidDataException());
        PluginFeatureContractV1.Validate(context.Proposal);
        var intent = context.Mode == "main" ? context.IntentKey : "task-child-" + context.ProposalSha256;
        if (request.OriginScope != caller.Identity.OriginScope || request.IntentKey != intent ||
            request.ClientIntentSha256 != context.ProposalSha256 || request.Origin != CallerOrigin(caller.Identity) ||
            context.MainConversationId != caller.Identity.ConversationId ||
            context.Proposal.ExpectedChat.Generation != caller.Identity.ChatGeneration)
            throw new UnauthorizedAccessException("The original canonical proposal and authenticated caller do not match.");
        return context;
    }

    private IWorkerPluginFeatureCaller RequireInitialExecutionCaller(string originScope)
    {
        if (inspectingCaller.Value is { } caller)
        {
            caller.RequireCurrent();
            if (caller.Identity.OriginScope != originScope) throw new UnauthorizedAccessException("The original data scope changed.");
            return caller;
        }
        var actual = WorkerPluginFeatureDispatch.Current;
        if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) || actual.Context.RunId is not { } runId)
            throw new UnauthorizedAccessException("The actual host execution scope is absent.");
        var source = host.Store.Get(runId);
        if (ConversationInitialServiceOperation.IsServiceContext(source.Submission))
            return RequireInitialServiceExecutionCaller(source, originScope);
        var context = ConversationInitialHostOperation.ReadContext(source.Submission);
        if (context.Mode != "main" || source.Id != context.RootRunId ||
            source.Effect is not { State: WorkflowEffectState.Dispatched } effect || effect.Id != actual.Context.EffectId ||
            source.Submission.InitialHostOperation?.EffectId != effect.Id ||
            !initialFeatures.TryGetValue(context.RootRunId, out var ticket) ||
            ticket.Caller.Identity.OriginScope != originScope)
            throw new UnauthorizedAccessException("The original root execution and held caller do not match.");
        ticket.Caller.RequireCurrent();
        return ticket.Caller;
    }

    private void RequireInitialTicketCurrent(InitialFeatureTicket ticket)
    {
        ticket.Caller.RequireCurrent(); ticket.Caller.Lifetime.ThrowIfCancellationRequested();
        if (!ticket.Caller.IsOwnerChatSelectionCurrent ||
            ticket.Caller.RequireOwnerChatSelection(ticket.Proposal.IntentKey, ticket.Proposal.ProposalSha256) != ticket.Selection)
            throw new UnauthorizedAccessException("The originally captured owner selection changed.");
        RequireTaskOperationBindingCurrent(ticket.Binding);
    }

    private InitialFeatureTicket RequireInitialTicket(WorkflowRun run, WorkflowInitialHostOperationMarker marker,
        out InitialFeatureCapture capture)
    {
        var context = ConversationInitialHostOperation.ReadContext(run.Submission);
        if (!initialFeatures.TryGetValue(context.RootRunId, out var ticket) || ticket.Stamp != marker.AdmissionStamp)
            throw new UnauthorizedAccessException("The original held initial operation binding is unavailable.");
        capture = (context.Mode == "main" ? ticket.Root : ticket.Child)
            ?? throw new UnauthorizedAccessException("The original captured initial candidate is unavailable.");
        if (capture.Request.Submission.RequestId != run.Id || !capture.Matches(run, marker))
            throw new UnauthorizedAccessException("The original accepted candidate changed.");
        return ticket;
    }

    void IWorkflowInitialHostCommandAdmission.RequireLookupScope(string originScope)
    {
        if (HasRecoveryLookup(originScope) || HasOriginalReadLookup(originScope)) return;
        _ = RequireInitialDataCaller(originScope);
    }
    void IWorkflowInitialHostCommandAdmission.RequireReadScope(WorkflowRun run, string origin)
    {
        if (HasRecoveryRead(run, origin) || HasOriginalReadScope(run, origin)) return;
        if (ConversationInitialServiceOperation.IsServiceContext(run.Submission))
        {
            RequireInitialServiceReadScope(run, origin);
            return;
        }
        var entries = run.HostCommands?.Where(value => value.Origin == origin).ToArray() ?? [];
        if (entries.Length != 1) throw new UnauthorizedAccessException("The original initial receipt identity is unavailable.");
        var caller = RequireInitialDataCaller(entries[0].OriginScope);
        if (initialFeatureCommit.Value is { } commit)
        {
            // The outside-transaction capture already proved the actual owner/source. This
            // replay read compares provided immutable data and performs no additional DB read.
            if (run.Submission.ConversationId != commit.Capture.Request.Submission.ConversationId)
                throw new UnauthorizedAccessException("The original receipt belongs to another captured conversation.");
        }
        else RequireOwnedRun(run, caller.Identity.ConversationId, newAdmission: false);
        var saved = ReadTaskOperationProvenance(entries[0].HostProvenance ?? throw new InvalidDataException());
        if (saved.ConsumerId != caller.Identity.PluginId || saved.ConsumerRuntime != caller.Identity.Runtime ||
            saved.MainConversationId != caller.Identity.ConversationId)
            throw new UnauthorizedAccessException("The original operation is outside the current data scope.");
    }
    void IWorkflowInitialHostCommandAdmission.RequireOriginalProposalDigest(WorkflowInitialHostOperationRequest request)
    {
        if (ConversationInitialServiceOperation.IsServiceContext(request.HostContext))
        {
            var service = RequireInitialServiceCommit(request);
            service.Begin(request);
            _ = ValidateInitialServiceProposal(request, service.Ticket.Caller, service.Ticket.Recovery);
            return;
        }
        var scope = RequireInitialCommitScope(request);
        scope.Begin(request);
        _ = ValidateOriginalInitialProposal(request, scope.Ticket.Caller);
    }
    string IWorkflowInitialHostCommandAdmission.CaptureAdmissionStamp(WorkflowInitialHostOperationRequest request,
        WorkflowDefinitionDescriptor definition, WorkflowCommandDescriptor command)
    {
        if (ConversationInitialServiceOperation.IsServiceContext(request.HostContext))
        {
            var service = RequireInitialServiceCommit(request);
            service.CaptureStamp(request);
            if (command.Id != request.CommandId || command.Version != request.CommandVersion ||
                definition.Id != request.Submission.DefinitionId || definition.Version != request.Submission.DefinitionVersion)
                throw new UnauthorizedAccessException("The registered service candidate differs from its capture.");
            return service.Ticket.Stamp;
        }
        var scope = RequireInitialCommitScope(request);
        scope.CaptureStamp(request);
        if (command.Id != request.CommandId || command.Version != request.CommandVersion ||
            definition.Id != request.Submission.DefinitionId || definition.Version != request.Submission.DefinitionVersion)
            throw new UnauthorizedAccessException("The registered initial candidate differs from the reviewed capture.");
        return scope.Ticket.Stamp;
    }
    bool IWorkflowInitialHostCommandAdmission.MatchesAdmissionStamp(WorkflowRun candidate,
        WorkflowInitialHostOperationMarker marker, string stamp)
    {
        // Only already captured host flags and product's frozen pure comparison run in CAS.
        if (ConversationInitialServiceOperation.IsServiceContext(marker.HostContext))
            return MatchesInitialServiceStamp(candidate, marker, stamp);
        if (marker.HostContext is not { } contextValue) return false;
        var context = ConversationInitialHostOperation.ReadContext(contextValue);
        if (!initialFeatures.TryGetValue(context.RootRunId, out var ticket) || ticket.Stamp != stamp ||
            !ticket.Caller.IsCurrent || !ticket.Caller.IsOwnerChatSelectionCurrent || ticket.Caller.Lifetime.IsCancellationRequested)
            return false;
        var capture = context.Mode == "main" ? ticket.Root : ticket.Child;
        return capture is not null && capture.Request.Submission.RequestId == candidate.Id && (capture.Recovery is null || capture.Recovery.Verified) && capture.Matches(candidate, marker);
    }
    ValueTask IWorkflowInitialHostCommandAdmission.RequireCurrentDispatchAsync(WorkflowRun run,
        WorkflowInitialHostOperationMarker marker, WorkflowCommandDescriptor command, CancellationToken token)
    {
        if (ConversationInitialServiceOperation.IsServiceContext(run.Submission))
            return RequireInitialServiceDispatchAsync(run, marker, token);
        token.ThrowIfCancellationRequested();
        var ticket = RequireInitialTicket(run, marker, out _);
        RequireInitialTicketCurrent(ticket);
        host.RequirePlanningInitialDispatch(run, marker);
        if (run.Id == CerebralTaskWorkflowOperationContract.MainRunId(ticket.Proposal))
            ticket.Bind(host.Store.InspectHostCommand(run.Id, marker.HostRequestId)!.Receipt);
        else RequireDirectNativeTaskTransport(run);
        return ValueTask.CompletedTask;
    }
    ValueTask IWorkflowInitialHostCommandAdmission.RequireOriginalReconciliationAsync(WorkflowRun run,
        WorkflowInitialHostOperationMarker marker, WorkflowCommandDescriptor command, CancellationToken token)
    {
        if (ConversationInitialServiceOperation.IsServiceContext(run.Submission))
            return RequireInitialServiceOriginalReconciliationAsync(run, marker, token);
        token.ThrowIfCancellationRequested();
        var ticket = RequireInitialTicket(run, marker, out _);
        // Keep the original registry/handler. A normally completed origin channel is not a
        // cancellation of already dispatched work; no replacement or primary replay occurs.
        RequireTaskOperationBindingCurrent(ticket.Binding);
        return ValueTask.CompletedTask;
    }

    private PluginFeatureReceiptV1 ProjectFeatureReceipt(WorkflowHostCommandObservation original, string digest)
    {
        if (IsInitialServiceReceipt(original)) return ProjectInitialServiceReceipt(original, digest);
        if (!IsTaskOperationReceipt(original)) return ProjectOriginalReceipt(original, digest);
        var flow = host.ObservePlanningOperation(original);
        return ProjectTaskOperationReceipt(flow.Root, flow.Leaf, flow.State.ToString().ToLowerInvariant(), digest);
    }

    private PluginFeatureReceiptV1 CancelTaskOperation(WorkflowHostCommandObservation original, string digest)
    {
        // The root flag survives successful coordination and fences future linked admission.
        // It is an intent, not a claim that a remote operation stopped or never happened.
        var flow = host.RequestPlanningOperationCancellation(original);
        if (flow.Leaf is { } leaf)
            host.Publish(host.Store.Get(leaf.Receipt.RunId));
        host.Publish(host.Store.Get(flow.Root.Receipt.RunId));
        return ProjectTaskOperationReceipt(flow.Root, flow.Leaf, flow.State.ToString().ToLowerInvariant(), digest);
    }

    private void OnInitialTaskProviderDispatch(WorkflowRun run, WorkflowInitialHostOperationMarker marker,
        ToolExecutionContext context)
    {
        var ticket = RequireInitialTicket(run, marker, out var capture);
        if (capture.Context.Mode != "coordinator" || context.EffectId != marker.EffectId ||
            run.Effect is not { State: WorkflowEffectState.Dispatched } || run.CancelRequested ||
            run.HostCommands!.Single(entry => entry.RequestId == marker.HostRequestId).CancellationRequested)
            throw new UnauthorizedAccessException("The exact linked task provider boundary is unavailable.");
        if (ticket.ProviderDispatched) return;
        RequireInitialTicketCurrent(ticket);
        RequireDirectNativeTaskTransport(run);
        host.RequirePlanningInitialDispatch(run, marker);
        var root = host.VerifyPlanningProviderBoundary(capture.Context.RootRunId, run.Id, marker.EffectId);
        ticket.Bind(root);
        if (ticket.MarkDispatched()) ticket.Caller.AcknowledgeProviderDispatch(root.RequestId, root.RunId, root.EffectId);
    }

    private void ObserveInitialSettlement(WorkflowRun run)
    {
        if (run.Submission.InitialHostOperation is null) return;
        if (ConversationInitialServiceOperation.IsServiceContext(run.Submission))
        {
            ObserveInitialServiceSettlement(run);
            return;
        }
        var context = ConversationInitialHostOperation.ReadContext(run.Submission);
        if (!initialFeatures.TryGetValue(context.RootRunId, out var ticket) || ticket.Receipt is not { } root) return;
        var original = host.Store.InspectHostCommand(root.RunId, root.RequestId);
        if (original is null) return;
        var flow = host.ObservePlanningOperation(original);
        var leafOutcome = flow.Leaf?.Outcome;
        if (leafOutcome is WorkflowEffectState.Succeeded or WorkflowEffectState.Failed or
                WorkflowEffectState.Cancelled or WorkflowEffectState.RejectedBeforeDispatch ||
            (flow.Leaf is null && flow.Root.Outcome == WorkflowEffectState.RejectedBeforeDispatch))
        {
            // Complete the held ingress decision with stored data only. An actual provider
            // boundary has its own ACK; Unknown never enters this terminal settlement branch.
            if (!ticket.ProviderDispatched) ticket.Caller.AcknowledgeStoredIntent();
            ReleaseInitialTicket(ticket);
        }
    }

    private LocalWorkerFeatureRequirementStatus InspectTaskOperationRequirement(PluginFeatureRequirementV1 requirement)
    {
        if (requirement.ProviderId != CerebralTaskWorkflowOperationContract.ProviderId ||
            !CerebralTaskWorkflowOperationContract.IsTaskWorkflowOperation(requirement))
            return new(requirement.Key, false, "incompatible");
        if (!HostTaskVersionCompatible(requirement)) return new(requirement.Key, false, "incompatible");
        try
        {
            var binding = CaptureTaskOperationBinding();
            return new(requirement.Key, true, "available", WorkerWorkflowEffects.ModuleVersion, binding.Generation);
        }
        catch (Exception error) when (Ordinary(error))
        { return new(requirement.Key, false, "unsupported"); }
    }

    private static bool HostTaskVersionCompatible(PluginFeatureRequirementV1 requirement) =>
        ServicePluginRuntime.DependencyCompatible(new ServicePluginDependency
        {
            Id = CerebralTaskWorkflowOperationContract.ProviderId, ExactVersion = requirement.ExactVersion,
            MinimumVersion = requirement.MinimumVersion, MaximumVersionExclusive = requirement.MaximumVersionExclusive
        }, WorkerWorkflowEffects.ModuleVersion);

    private HostTaskFeatureBinding CaptureTaskOperationBinding()
    {
        // DTO presence alone is not implemented feature support. The real initial admission
        // policy, owned task service and both registered effects must be composed in this host.
        if (!ReferenceEquals(host.Runtime.InitialHostCommandAdmission, this) || effects is null ||
            host.TaskWorkflow is null ||
            !host.Registry.TryGetCommand(WorkerWorkflowEffects.OwnedCoordinateCommand, 1, out _) ||
            !host.Registry.TryGetCommand(WorkerWorkflowEffects.TaskWorkflowCommand, 1, out var handler))
            throw new NotSupportedException("The registered initial task operation is not composed in this host.");
        WorkflowSchema.ValidateSchema(CerebralTaskWorkflowOperationContract.InputSchema);
        WorkflowSchema.ValidateSchema(CerebralTaskWorkflowOperationContract.OutputSchema);
        var native = handler.Descriptor;
        var mapping = Hash(CerebralJson.Element(new
        {
            schemaVersion = 1, module = WorkerWorkflowEffects.ModuleId,
            moduleVersion = WorkerWorkflowEffects.ModuleVersion,
            operation = CerebralTaskWorkflowOperationContract.Operation,
            nativeCommand = native.Id, nativeVersion = native.Version,
            nativeInputSchemaSha256 = PluginFeatureContractV1.ComputeSchemaSha256(native.InputSchema),
            nativeOutputSchemaSha256 = PluginFeatureContractV1.ComputeSchemaSha256(native.OutputSchema)
        }));
        var fingerprint = Hash(CerebralJson.Element(new
            { generation = hostTaskFeatureGeneration, mappingSha256 = mapping }));
        return new(host.Registry, handler, hostTaskFeatureGeneration, mapping, fingerprint);
    }

    private void RequireTaskOperationBindingCurrent(HostTaskFeatureBinding original)
    {
        var current = CaptureTaskOperationBinding();
        if (!ReferenceEquals(original.Registry, current.Registry) ||
            !ReferenceEquals(original.Handler, current.Handler) || original.Generation != current.Generation ||
            original.MappingSha256 != current.MappingSha256 || original.Fingerprint != current.Fingerprint)
            throw new UnauthorizedAccessException("The original registered host task binding changed.");
    }

    private static FeatureProvenance CreateTaskOperationProvenance(IWorkerPluginFeatureCaller caller,
        HostTaskFeatureBinding binding)
    {
        var native = binding.Handler.Descriptor;
        var provenance = new FeatureProvenance(1, "host", WorkerWorkflowEffects.ModuleId,
            WorkerWorkflowEffects.ModuleVersion, binding.Generation, binding.Fingerprint,
            CerebralTaskWorkflowOperationContract.Operation, "workflow-command", native.Id, native.Version,
            binding.MappingSha256, CerebralTaskWorkflowOperationContract.OutputSchema.Clone(),
            caller.Identity.Runtime, caller.Identity.PluginId, caller.Identity.ConversationId)
        {
            HostOperation = new(TaskOperationExecutionShape,
                PluginFeatureContractV1.ComputeSchemaSha256(native.InputSchema),
                PluginFeatureContractV1.ComputeSchemaSha256(native.OutputSchema))
        };
        var metadata = provenance with { OutputSchema = JsonSerializer.SerializeToElement<object?>(null) };
        if (JsonSerializer.SerializeToUtf8Bytes(metadata, ProvenanceJson).Length > 4096 ||
            JsonSerializer.SerializeToUtf8Bytes(provenance, ProvenanceJson).Length > WorkflowHostCommandContract.MaximumProvenanceBytes)
            throw new InvalidDataException("The original task operation metadata or schema exceeds its bound.");
        return provenance;
    }

    private static bool IsTaskOperationReceipt(WorkflowHostCommandObservation original) =>
        original.Receipt.HostProvenance is { ValueKind: JsonValueKind.Object } data &&
        data.TryGetProperty("providerRuntime", out var runtime) && runtime.ValueKind == JsonValueKind.String &&
        runtime.GetString() == "host";

    private static FeatureProvenance ReadTaskOperationProvenance(WorkflowHostCommandObservation original)
    {
        if (original.Receipt.HostProvenance is not { ValueKind: JsonValueKind.Object } data)
            throw new InvalidDataException("The original host operation provenance is unavailable.");
        return ReadTaskOperationProvenance(data);
    }

    private static FeatureProvenance ReadTaskOperationProvenance(JsonElement data)
    {
        var saved = data.Deserialize<FeatureProvenance>(ProvenanceJson) ?? throw new InvalidDataException();
        // Inspect the retained original schema, never today's registry or a replacement provider.
        if (!HasValidOwnerAdmission(saved) || saved.ProviderRuntime != "host" || saved.ProviderId != "cerebral.host" ||
            saved.TargetKind != "workflow-command" || saved.TargetId != WorkerWorkflowEffects.TaskWorkflowCommand ||
            saved.TargetVersion != 1 || saved.HostOperation is not { ExecutionShape: TaskOperationExecutionShape } mapping ||
            saved.Operation.Id != CerebralTaskWorkflowOperationContract.OperationId ||
            saved.Operation.ContractId != CerebralTaskWorkflowOperationContract.ContractId || saved.Operation.Version != 1 ||
            PluginFeatureContractV1.ComputeSchemaSha256(saved.OutputSchema) != saved.Operation.OutputSchemaSha256 ||
            !IsSha256(mapping.NativeInputSchemaSha256) || !IsSha256(mapping.NativeOutputSchemaSha256))
            throw new InvalidDataException("The original host operation binding is invalid.");
        return saved;
    }

    private static bool IsSha256(string value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    // The root receipt remains public correlation. A verified original leaf supplies domain
    // outcome/data; successful coordination alone never becomes successful task execution.
    private static PluginFeatureReceiptV1 ProjectTaskOperationReceipt(WorkflowHostCommandObservation root,
        WorkflowHostCommandObservation? leaf, string linkState, string clientDigest)
    {
        var provenance = ReadTaskOperationProvenance(root);
        var admission = new PluginFeatureAdmissionV1(root.Receipt.RequestId, root.Receipt.RunId,
            root.Receipt.EffectId, root.Receipt.IntentSha256 ?? throw new InvalidDataException("Original admission digest is unavailable."),
            provenance.ProviderRuntime, provenance.ProviderId, provenance.ProviderVersion, provenance.ProviderGeneration, provenance.Operation);
        // Only a positive pre-dispatch root refusal is definitive without a leaf. A failed,
        // cancelled or unknown handoff cannot establish the original domain operation's state.
        var observed = leaf ?? (root.Outcome == WorkflowEffectState.RejectedBeforeDispatch ? root : null);
        var outcome = observed?.Outcome switch
        {
            WorkflowEffectState.Succeeded => "succeeded", WorkflowEffectState.Failed => "failed",
            WorkflowEffectState.Cancelled => "cancelled", WorkflowEffectState.RejectedBeforeDispatch => "rejected-before-dispatch",
            WorkflowEffectState.Unknown => "unknown", _ => null
        };
        var status = outcome == "rejected-before-dispatch" ? "rejected" : outcome ??
            (leaf?.Outcome == WorkflowEffectState.Dispatched ? "dispatched" :
                linkState is "unknown" || leaf is null && root.Outcome == WorkflowEffectState.Unknown ? "unknown" :
                linkState is "unconfirmed" ? "receipt-unavailable" : "queued-for-dispatch");
        PluginFeatureOutputV1? output = null;
        if (outcome == "succeeded")
        {
            // Only the saved first task effect, not a transport/handoff result, is eligible.
            var usable = leaf?.Result is { State: WorkflowEffectState.Succeeded, Data: { } } result &&
                result.ProviderReceiptId == leaf.Receipt.EffectId;
            if (usable)
            {
                try
                {
                    var value = leaf!.Result!.Data!.Value;
                    WorkflowSchema.Validate(value, provenance.OutputSchema);
                    CerebralTaskWorkflowOperationContract.ValidateOutput(value);
                    if (PluginFeatureContractV1.CanonicalBytes(value).Length > PluginFeatureContractV1.MaximumOutputBytes)
                        throw new InvalidDataException();
                    output = new(value.Clone(), provenance.Operation.OutputSchemaSha256, true, true, false);
                }
                catch (Exception error) when (Ordinary(error)) { usable = false; }
            }
            if (!usable) status = "result-unusable";
        }
        if ((root.CancellationRequested || leaf?.CancellationRequested == true) && (outcome is null or "unknown"))
            status = "cancellation-requested";
        var receipt = new PluginFeatureReceiptV1(1, root.Receipt.IntentKey, clientDigest, status,
            status == "result-unusable" ? "typed-data-unusable" : "original-task-operation-" + status,
            "Original task operation receipt; uncertain linkage or unusable data never authorizes replay.", admission, output)
            { OriginalOutcome = outcome };
        PluginFeatureContractV1.Validate(receipt);
        return receipt;
    }
}
