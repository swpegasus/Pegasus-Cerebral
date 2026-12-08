using System.Collections.Concurrent;
using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

internal sealed partial class WorkerPluginFeatureAdmission : IWorkflowInitialHostCancellationLink
{
    private const string InitialServiceExecutionShape = "owned-main-service-command/1";
    private readonly ConcurrentDictionary<string, InitialServiceFeatureTicket> initialServiceFeatures = new(StringComparer.Ordinal);
    private readonly AsyncLocal<InitialServiceCommitScope?> initialServiceCommit = new();
    private readonly ConcurrentDictionary<string, object> uncertainInitialServiceReleases = new(StringComparer.Ordinal);

    private sealed record InitialServiceProviderBinding(WorkerPluginFeatureProvider Provider,
        WorkerPluginFeatureCommand Source, IWorkflowCommandHandler Handler, InitialServiceTarget Target);
    private sealed record InitialServiceCapture(WorkflowInitialHostOperationRequest Request,
        JsonElement FrozenRequest, InitialServiceCommandContext Context,
        Func<WorkflowRun, WorkflowInitialHostOperationMarker, bool> Matches)
    {
        internal SavedFeatureProof? Recovery { get; init; }
    }

    private sealed class InitialServiceFeatureTicket(IWorkerPlanningFeatureCaller caller,
        WorkerPluginFeatureOwnerChatSelection selection, InitialServiceProviderBinding binding,
        FeatureProvenance provenance, PluginFeatureProposalV1 proposal,
        IDisposable providerLease, IDisposable sourceLease, Action releaseCapacity)
    {
        internal string Stamp { get; } = Guid.NewGuid().ToString("N");
        internal IWorkerPlanningFeatureCaller Caller { get; } = caller;
        internal WorkerPluginFeatureOwnerChatSelection Selection { get; } = selection;
        internal InitialServiceProviderBinding Binding { get; } = binding;
        internal FeatureProvenance Provenance { get; } = provenance;
        internal PluginFeatureProposalV1 Proposal { get; } = proposal;
        internal SavedFeatureProof? Recovery { get; init; }
        private InitialServiceCapture? root, child;
        private WorkflowHostCommandReceipt? receipt;
        private IDisposable? providerHeld = providerLease, sourceHeld = sourceLease;
        private Action? release = releaseCapacity;
        private int boundaryState; //0 unentered,1 ACK in progress,2 confirmed,3 uncertain
        private int cleanupState; //0 held,1 releasing,2 released,3 uncertain
        internal InitialServiceCapture? Root => Volatile.Read(ref root);
        internal InitialServiceCapture? Child => Volatile.Read(ref child);
        internal WorkflowHostCommandReceipt? Receipt => Volatile.Read(ref receipt);
        internal bool BoundaryEntered => Volatile.Read(ref boundaryState) != 0;
        internal bool ProviderStarted => Volatile.Read(ref boundaryState) == 2;
        internal bool IsHeld => Volatile.Read(ref cleanupState) == 0 &&
            Volatile.Read(ref providerHeld) is not null && Volatile.Read(ref sourceHeld) is not null &&
            Binding.Provider.Lifetime.IsCurrent && Binding.Source.Lifetime.IsCurrent;
        internal bool BeginBoundary() => Interlocked.CompareExchange(ref boundaryState, 1, 0) == 0;
        internal void ConfirmBoundary()
        {
            if (Interlocked.CompareExchange(ref boundaryState, 2, 1) != 1)
                throw new UnauthorizedAccessException("The one-use service acknowledgement phase changed.");
        }
        internal void UncertainBoundary() => Interlocked.CompareExchange(ref boundaryState, 3, 1);
        internal void Bind(WorkflowHostCommandReceipt value)
        {
            var prior = Interlocked.CompareExchange(ref receipt, value, null);
            if (prior is not null && !JsonElement.DeepEquals(CerebralJson.Element(prior), CerebralJson.Element(value)))
                throw new WorkflowConflictException("The original initial service Root identity changed.");
        }
        internal void Capture(InitialServiceCapture value)
        {
            var prior = value.Context.Mode == "main"
                ? Interlocked.CompareExchange(ref root, value, null)
                : Interlocked.CompareExchange(ref child, value, null);
            if (prior is not null && !JsonElement.DeepEquals(prior.FrozenRequest, value.FrozenRequest))
                throw new WorkflowConflictException("An initial service cannot substitute its captured candidate.");
        }
        internal bool TryRelease()
        {
            // Only this caller owns cleanup. Concurrent observers must not remove the ticket
            // or return capacity while another lease release is still uncertain.
            if (Interlocked.CompareExchange(ref cleanupState, 1, 0) != 0) return false;
            try
            {
                sourceHeld?.Dispose();
                sourceHeld = null;
                providerHeld?.Dispose();
                providerHeld = null;
                release?.Invoke();
                release = null;
                Volatile.Write(ref cleanupState, 2);
                return true;
            }
            catch (Exception error) when (Ordinary(error))
            { return false; }
            finally
            {
                // Keep any unsuccessfully released reference and its capacity in held custody.
                Interlocked.CompareExchange(ref cleanupState, 3, 1);
            }
        }
    }

    // This synchronous one-use proof spans only the admitted owner transaction. All process,
    // selection, package and filesystem observations have already completed outside SQLite.
    private sealed class InitialServiceCommitScope(WorkerPluginFeatureAdmission owner,
        InitialServiceFeatureTicket ticket, InitialServiceCapture capture,
        InitialServiceCommitScope? previous) : IDisposable
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private int active = 1, phase;
        internal InitialServiceFeatureTicket Ticket { get; } = ticket;
        internal InitialServiceCapture Capture { get; } = capture;
        internal void RequireCurrent(string originScope)
        {
            if (Volatile.Read(ref active) == 0 || Environment.CurrentManagedThreadId != thread ||
                !ReferenceEquals(owner.initialServiceCommit.Value, this) ||
                originScope != Capture.Request.OriginScope || !Ticket.IsHeld ||
                !Ticket.Caller.IsCurrent || !Ticket.Caller.IsOwnerChatSelectionCurrent ||
                Ticket.Caller.Lifetime.IsCancellationRequested)
                throw new UnauthorizedAccessException("The exact initial service commit proof is unavailable.");
        }
        internal void RequireRequest(WorkflowInitialHostOperationRequest request)
        {
            RequireCurrent(request.OriginScope);
            if (!JsonElement.DeepEquals(Capture.FrozenRequest, CerebralJson.Element(request)))
                throw new UnauthorizedAccessException("The service candidate differs from its frozen capture.");
        }
        internal void Begin(WorkflowInitialHostOperationRequest request)
        {
            RequireRequest(request);
            if (Interlocked.CompareExchange(ref phase, 1, 0) != 0)
                throw new UnauthorizedAccessException("The initial service commit proof was already consumed.");
        }
        internal void CaptureStamp(WorkflowInitialHostOperationRequest request)
        {
            RequireRequest(request);
            if (Interlocked.CompareExchange(ref phase, 2, 1) != 1)
                throw new UnauthorizedAccessException("The original service proposal proof is absent or reused.");
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref active, 0) == 0) return;
            if (ReferenceEquals(owner.initialServiceCommit.Value, this)) owner.initialServiceCommit.Value = previous;
        }
    }

    private InitialServiceProviderBinding CaptureInitialServiceBinding(PluginFeatureProposalV1 proposal,
        WorkerPluginFeatureProvider provider)
    {
        var declaration = provider.Declaration;
        if (plugins is null || declaration.TargetKind != "workflow-command" ||
            !declaration.TargetId.StartsWith(provider.PackageId + ":", StringComparison.Ordinal) ||
            declaration.Operation != proposal.Requirement.Operation ||
            !host.Registry.TryGetCommand(declaration.TargetId, declaration.TargetVersion, out var handler) ||
            handler is not IWorkflowResumableCommandHandler)
            throw new NotSupportedException("Only an actual provider-owned registered resumable service command is eligible.");
        var source = plugins.FindContinuationCommand(handler.Descriptor) ??
            throw new NotSupportedException("The actual loaded resumable service command is unavailable.");
        if (source.PackageId != provider.PackageId || source.Version != provider.PackageVersion ||
            source.Generation != provider.Generation || source.Fingerprint != provider.Fingerprint ||
            !ReferenceEquals(source.InstanceToken, provider.InstanceToken) ||
            PluginFeatureContractV1.ComputeSchemaSha256(handler.Descriptor.InputSchema) != declaration.Operation.InputSchemaSha256 ||
            PluginFeatureContractV1.ComputeSchemaSha256(handler.Descriptor.OutputSchema) != declaration.Operation.OutputSchemaSha256)
            throw new NotSupportedException("The exact loaded service mapping or schemas differ.");
        WorkflowSchema.Validate(proposal.Arguments, handler.Descriptor.InputSchema);
        var target = new InitialServiceTarget(provider.PackageId, provider.PackageVersion,
            provider.Generation, provider.Fingerprint, provider.MappingSha256,
            handler.Descriptor.Id, handler.Descriptor.Version,
            declaration.Operation.InputSchemaSha256, declaration.Operation.OutputSchemaSha256);
        var binding = new InitialServiceProviderBinding(provider, source, handler, target);
        RequireInitialServiceBindingCurrent(binding);
        return binding;
    }

    private void RequireInitialServiceBindingCurrent(InitialServiceProviderBinding binding)
    {
        plugins!.RequireFeatureProviderCurrent(binding.Provider);
        plugins.RequireContinuationCommandCurrent(binding.Source);
        if (!ReferenceEquals(host.Registry.GetCommand(binding.Target.CommandId, binding.Target.CommandVersion), binding.Handler) ||
            !ReferenceEquals(binding.Provider.InstanceToken, binding.Source.InstanceToken) ||
            binding.Target.ProviderId != binding.Provider.PackageId ||
            binding.Target.ProviderVersion != binding.Provider.PackageVersion ||
            binding.Target.ProviderGeneration != binding.Provider.Generation ||
            binding.Target.ProviderFingerprint != binding.Provider.Fingerprint ||
            binding.Target.MappingSha256 != binding.Provider.MappingSha256 ||
            PluginFeatureContractV1.ComputeSchemaSha256(binding.Handler.Descriptor.InputSchema) != binding.Target.InputSchemaSha256 ||
            PluginFeatureContractV1.ComputeSchemaSha256(binding.Handler.Descriptor.OutputSchema) != binding.Target.OutputSchemaSha256)
            throw new UnauthorizedAccessException("The original initial service binding changed.");
    }

    private static FeatureProvenance CreateInitialServiceProvenance(IWorkerPluginFeatureCaller caller,
        InitialServiceProviderBinding binding) =>
        new(1, "service", binding.Provider.PackageId, binding.Provider.PackageVersion,
            binding.Provider.Generation, binding.Provider.Fingerprint, binding.Provider.Declaration.Operation,
            "workflow-command", binding.Handler.Descriptor.Id, binding.Handler.Descriptor.Version,
            binding.Provider.MappingSha256, binding.Handler.Descriptor.OutputSchema.Clone(),
            caller.Identity.Runtime, caller.Identity.PluginId, caller.Identity.ConversationId)
        {
            HostOperation = new(InitialServiceExecutionShape, binding.Target.InputSchemaSha256,
                binding.Target.OutputSchemaSha256)
        };

    private async Task<PluginFeatureReceiptV1> ProposeInitialServiceOperationAsync(
        IWorkerPluginFeatureCaller caller, PluginFeatureProposalV1 proposal,
        WorkerPluginFeatureProvider provider, CancellationToken token)
    {
        if (caller.Identity.Runtime != "desktop" || caller is not IWorkerPlanningFeatureCaller native)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unsupported", "owner-selection-witness-unavailable");
        InitialServiceProviderBinding binding;
        try { binding = CaptureInitialServiceBinding(proposal, provider); }
        catch (NotSupportedException)
        { return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "initial-service-mapping-unavailable"); }
        caller.RequireCurrent(); caller.RequireProposal(proposal.IntentKey, proposal.ProposalSha256);
        token.ThrowIfCancellationRequested();
        if (host.IsInitialServiceMainBusy(caller.Identity.ConversationId))
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "main-safe-point-unavailable");
        // A positive classification only. No lease, ticket, capacity, path or run is acquired.
        if (!native.IsOwnerChatSelectionCurrent)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256,
                "unadmitted", "initial-owner-preparation-required");
        var selection = native.RequireOwnerChatSelection(proposal.IntentKey, proposal.ProposalSha256);
        var provenance = WithSavedFeature(CreateInitialServiceProvenance(caller, binding), savedFeature.Value);
        if (JsonSerializer.SerializeToUtf8Bytes(provenance with
                { OutputSchema = JsonSerializer.SerializeToElement<object?>(null) }, ProvenanceJson).Length > 4096 ||
            JsonSerializer.SerializeToUtf8Bytes(provenance, ProvenanceJson).Length >
                WorkflowHostCommandContract.MaximumProvenanceBytes)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "initial-service-metadata-bound");
        if (!admissionCapacity.Wait(0))
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "feature-admission-capacity");
        IDisposable? providerLease = null, sourceLease = null;
        InitialServiceFeatureTicket? ticket = null;
        var rootId = PluginFeatureInitialOperationIdentity.MainRunId(proposal);
        try
        {
            providerLease = plugins!.AcquireFeatureProvider(provider);
            sourceLease = binding.Source.Lifetime.Acquire();
            ticket = new(native, selection, binding, provenance, proposal, providerLease, sourceLease,
                () => admissionCapacity.Release()) { Recovery = savedFeature.Value };
            providerLease = sourceLease = null;
            if (!initialServiceFeatures.TryAdd(rootId, ticket))
            {
                if (!ticket.TryRelease()) RetainUncertainInitialServiceRelease(rootId, ticket);
                var prior = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope,
                    proposal.IntentKey, proposal.ProposalSha256);
                if (prior is not null)
                { caller.AcknowledgeStoredIntent(); return ProjectFeatureReceipt(prior, proposal.ProposalSha256); }
                return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "original-admission-in-progress");
            }
            var receipt = await host.AdmitInitialServiceOperationAsync(native, proposal, binding.Target,
                JsonSerializer.SerializeToElement(provenance, ProvenanceJson), CallerOrigin(caller.Identity),
                request => RegisterInitialServiceCapture(ticket, request), token).ConfigureAwait(false);
            ticket.Bind(receipt);
            if (ticket.Root is null)
            {
                caller.AcknowledgeStoredIntent();
                ReleaseInitialServiceTicket(ticket);
            }
            var observed = host.Runtime.InspectInitialHostOperation(receipt.RunId, receipt.RequestId) ??
                throw new WorkflowConflictException("The original initial service receipt is unavailable.");
            return ProjectFeatureReceipt(observed, proposal.ProposalSha256);
        }
        catch (PlanningMainBusyException) when (ticket?.Root is null)
        {
            if (ticket is not null) ReleaseInitialServiceTicket(ticket);
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "main-safe-point-unavailable");
        }
        catch (DeterministicOutputPolicyUnavailableException) when (ticket?.Root is null)
        {
            if (ticket is not null) ReleaseInitialServiceTicket(ticket);
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "deterministic-output-policy-unavailable");
        }
        catch
        {
            if (ticket is not null)
                try
                {
                    var prior = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope,
                        proposal.IntentKey, proposal.ProposalSha256);
                    if (prior is null && ticket.Root is null) ReleaseInitialServiceTicket(ticket);
                    else if (prior is not null) ticket.Bind(prior.Receipt);
                }
                catch (Exception error) when (Ordinary(error)) { }
            throw;
        }
        finally
        {
            if (ticket is null)
            {
                var released = true;
                try { sourceLease?.Dispose(); }
                catch (Exception error) when (Ordinary(error)) { released = false; }
                try { providerLease?.Dispose(); }
                catch (Exception error) when (Ordinary(error)) { released = false; }
                if (released) admissionCapacity.Release();
                else RetainUncertainInitialServiceRelease(rootId, new object?[] { providerLease, sourceLease });
            }
        }
    }

    private void ReleaseInitialServiceTicket(InitialServiceFeatureTicket ticket)
    {
        var rootId = PluginFeatureInitialOperationIdentity.MainRunId(ticket.Proposal);
        if (initialServiceFeatures.TryGetValue(rootId, out var current) && ReferenceEquals(current, ticket))
        {
            if (ticket.TryRelease())
                ((ICollection<KeyValuePair<string, InitialServiceFeatureTicket>>)initialServiceFeatures)
                    .Remove(new(rootId, ticket));
            else
                try { host.ReportContinuationDiagnostic(rootId, "initial-service-provider-release-unconfirmed"); }
                catch (Exception error) when (Ordinary(error)) { }
        }
    }

    private void RetainUncertainInitialServiceRelease(string runId, object held)
    {
        // Every such record keeps its already reserved capacity; there can be at most128.
        uncertainInitialServiceReleases.TryAdd(Guid.NewGuid().ToString("N"), held);
        try { host.ReportContinuationDiagnostic(runId, "initial-service-provider-release-unconfirmed"); }
        catch (Exception error) when (Ordinary(error)) { }
    }

    private void RequireInitialServiceTicketCurrent(InitialServiceFeatureTicket ticket)
    {
        ticket.Caller.RequireCurrent();
        ticket.Caller.Lifetime.ThrowIfCancellationRequested();
        if (!ticket.IsHeld || !ticket.Caller.IsOwnerChatSelectionCurrent ||
            ticket.Caller.RequireOwnerChatSelection(ticket.Proposal.IntentKey, ticket.Proposal.ProposalSha256) != ticket.Selection)
            throw new UnauthorizedAccessException("The original initial service owner selection changed.");
        RequireInitialServiceBindingCurrent(ticket.Binding);
    }

    private InitialServiceCommandContext ValidateInitialServiceProposal(
        WorkflowInitialHostOperationRequest request, IWorkerPluginFeatureCaller caller, SavedFeatureProof? recovery = null)
    {
        WorkerWorkflows.ValidateInitialServiceOriginalProposal(request);
        var context = ConversationInitialServiceOperation.ReadContext(request.HostContext ?? throw new InvalidDataException());
        var intent = context.Mode == "main" ? context.IntentKey :
            PluginFeatureInitialOperationIdentity.ChildIntentKey(context.Proposal);
        if (request.OriginScope != caller.Identity.OriginScope || request.IntentKey != intent ||
            request.ClientIntentSha256 != context.ProposalSha256 ||
            request.Origin != CallerOrigin(caller.Identity) ||
            context.MainConversationId != caller.Identity.ConversationId ||
            context.Proposal.ExpectedChat.Generation != caller.Identity.ChatGeneration &&
            !(recovery is { Recommit: true } && ReferenceEquals(recovery.Caller, caller) &&
              recovery.Saved.Original.Consumer.ChatGeneration == context.Proposal.ExpectedChat.Generation))
            throw new UnauthorizedAccessException("The original service proposal and actual caller differ.");
        return context;
    }

    private void RegisterInitialServiceCapture(InitialServiceFeatureTicket ticket,
        WorkflowInitialHostOperationRequest request)
    {
        RequireInitialServiceTicketCurrent(ticket);
        var context = ValidateInitialServiceProposal(request, ticket.Caller, ticket.Recovery);
        if (context.RootRunId != PluginFeatureInitialOperationIdentity.MainRunId(ticket.Proposal) ||
            !JsonElement.DeepEquals(PluginFeatureContractV1.Serialize(context.Proposal),
                PluginFeatureContractV1.Serialize(ticket.Proposal)) ||
            context.Target != ticket.Binding.Target ||
            request.HostProvenance is not { } provenance ||
            !JsonElement.DeepEquals(provenance, JsonSerializer.SerializeToElement(ticket.Provenance, ProvenanceJson)))
            throw new UnauthorizedAccessException("The captured service target differs from its actual loaded mapping.");
        var product = host.RequireInitialServiceCandidate(request);
        ticket.Capture(new(request, CerebralJson.Element(request).Clone(), context,
            (candidate, marker) => WorkerWorkflows.MatchesInitialServiceCandidate(candidate, marker, product))
        { Recovery = context.Mode == "main" ? ticket.Recovery : FreshChildProof(ticket.Recovery) });
    }

    private void RegisterInitialServiceCoordinatorCapture(WorkflowInitialHostOperationRequest request)
    {
        var context = ConversationInitialServiceOperation.ReadContext(request.HostContext ?? throw new InvalidDataException());
        if (context.Mode != "coordinator" || !initialServiceFeatures.TryGetValue(context.RootRunId, out var ticket))
            throw new UnauthorizedAccessException("The original held service operation is unavailable.");
        _ = RequireInitialExecutionCaller(request.OriginScope);
        var actual = WorkerPluginFeatureDispatch.Current;
        if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
            actual.Context.RunId != context.RootRunId || actual.Context.EffectId != context.Link!.RootEffectId ||
            ticket.Receipt is not { } root || root.RunId != context.RootRunId ||
            root.RequestId != context.Link.RootHostRequestId || root.EffectId != context.Link.RootEffectId)
            throw new UnauthorizedAccessException("The service child lost its genuine original Root handler.");
        RegisterInitialServiceCapture(ticket, request);
    }

    private IDisposable EnterInitialServiceCommitScope(WorkflowInitialHostOperationRequest request) =>
        state.WithTransactionFreeGate(() =>
        {
            var context = ConversationInitialServiceOperation.ReadContext(request.HostContext ?? throw new InvalidDataException());
            if (!initialServiceFeatures.TryGetValue(context.RootRunId, out var ticket))
                throw new UnauthorizedAccessException("The original service capture is unavailable.");
            var capture = (context.Mode == "main" ? ticket.Root : ticket.Child) ??
                throw new UnauthorizedAccessException("No genuine service candidate was captured.");
            if (!JsonElement.DeepEquals(capture.FrozenRequest, CerebralJson.Element(request)))
                throw new UnauthorizedAccessException("The service commit substituted its captured request.");
            RequireInitialServiceTicketCurrent(ticket);
            _ = ValidateInitialServiceProposal(request, ticket.Caller, ticket.Recovery);
            if (context.Mode == "coordinator")
            {
                var actual = WorkerPluginFeatureDispatch.Current;
                if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
                    actual.Context.RunId != context.RootRunId || actual.Context.EffectId != context.Link!.RootEffectId)
                    throw new UnauthorizedAccessException("The service child commit lost its exact Root handler scope.");
            }
            var scope = new InitialServiceCommitScope(this, ticket, capture, initialServiceCommit.Value);
            initialServiceCommit.Value = scope;
            return (IDisposable)scope;
        });

    private InitialServiceCommitScope RequireInitialServiceCommit(WorkflowInitialHostOperationRequest request)
    {
        var scope = initialServiceCommit.Value ??
            throw new UnauthorizedAccessException("The original service commit requires its captured host proof.");
        scope.RequireRequest(request);
        return scope;
    }

    private IWorkerPluginFeatureCaller RequireInitialServiceExecutionCaller(WorkflowRun source, string originScope)
    {
        var actual = WorkerPluginFeatureDispatch.Current;
        var context = ConversationInitialServiceOperation.ReadContext(source.Submission);
        if (context.Mode != "main" || source.Id != context.RootRunId ||
            actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
            actual.Context.RunId != source.Id ||
            source.Effect is not { State: WorkflowEffectState.Dispatched } effect ||
            effect.Id != actual.Context.EffectId || source.Submission.InitialHostOperation?.EffectId != effect.Id ||
            !initialServiceFeatures.TryGetValue(context.RootRunId, out var ticket) ||
            ticket.Caller.Identity.OriginScope != originScope)
            throw new UnauthorizedAccessException("The original service Root execution and held caller differ.");
        ticket.Caller.RequireCurrent();
        return ticket.Caller;
    }

    private InitialServiceFeatureTicket RequireInitialServiceTicket(WorkflowRun run,
        WorkflowInitialHostOperationMarker marker, out InitialServiceCapture capture)
    {
        var context = ConversationInitialServiceOperation.ReadContext(run.Submission);
        if (!initialServiceFeatures.TryGetValue(context.RootRunId, out var ticket) ||
            !ticket.IsHeld || ticket.Stamp != marker.AdmissionStamp)
            throw new UnauthorizedAccessException("The exact held initial service provider is unavailable.");
        capture = (context.Mode == "main" ? ticket.Root : ticket.Child) ??
            throw new UnauthorizedAccessException("The original service candidate capture is unavailable.");
        if (capture.Request.Submission.RequestId != run.Id || !capture.Matches(run, marker) ||
            context.Target != ticket.Binding.Target)
            throw new UnauthorizedAccessException("The original service candidate or mapping changed.");
        return ticket;
    }

    private void RequireInitialServiceReadScope(WorkflowRun run, string origin)
    {
        var entries = run.HostCommands?.Where(value => value.Origin == origin).ToArray() ?? [];
        if (entries.Length != 1)
            throw new UnauthorizedAccessException("The original service receipt identity is unavailable.");
        var caller = RequireInitialDataCaller(entries[0].OriginScope);
        if (initialServiceCommit.Value is { } commit)
        {
            if (run.Submission.ConversationId != commit.Capture.Request.Submission.ConversationId)
                throw new UnauthorizedAccessException("The service receipt belongs to another captured conversation.");
        }
        else RequireOwnedRun(run, caller.Identity.ConversationId, newAdmission: false);
        var saved = ReadInitialServiceProvenance(entries[0].HostProvenance ?? throw new InvalidDataException());
        if (saved.ConsumerRuntime != caller.Identity.Runtime || saved.ConsumerId != caller.Identity.PluginId ||
            saved.MainConversationId != caller.Identity.ConversationId)
            throw new UnauthorizedAccessException("The original service operation is outside this caller's data scope.");
    }

    private bool MatchesInitialServiceStamp(WorkflowRun candidate,
        WorkflowInitialHostOperationMarker marker, string stamp)
    {
        if (marker.HostContext is not { } value) return false;
        var context = ConversationInitialServiceOperation.ReadContext(value);
        if (!initialServiceFeatures.TryGetValue(context.RootRunId, out var ticket) ||
            ticket.Stamp != stamp || !ticket.IsHeld || !ticket.Caller.IsCurrent ||
            !ticket.Caller.IsOwnerChatSelectionCurrent || ticket.Caller.Lifetime.IsCancellationRequested)
            return false;
        var capture = context.Mode == "main" ? ticket.Root : ticket.Child;
        return capture is not null && capture.Request.Submission.RequestId == candidate.Id &&
            (capture.Recovery is null || capture.Recovery.Verified) && capture.Matches(candidate, marker);
    }

    private ValueTask RequireInitialServiceDispatchAsync(WorkflowRun run,
        WorkflowInitialHostOperationMarker marker, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ticket = RequireInitialServiceTicket(run, marker, out var capture);
        RequireInitialServiceTicketCurrent(ticket);
        host.RequireInitialServiceDispatch(run, marker);
        if (capture.Context.Mode == "main")
            ticket.Bind(host.Store.InspectHostCommand(run.Id, marker.HostRequestId)!.Receipt);
        return ValueTask.CompletedTask;
    }

    private ValueTask RequireInitialServiceOriginalReconciliationAsync(WorkflowRun run,
        WorkflowInitialHostOperationMarker marker, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ticket = RequireInitialServiceTicket(run, marker, out _);
        // A closed ingress channel cannot authorize new work, but does not revoke an
        // already-dispatched provider's still-held original-instance receipt lookup.
        RequireInitialServiceBindingCurrent(ticket.Binding);
        return ValueTask.CompletedTask;
    }

    private bool OnInitialServiceProviderDispatch(WorkerPluginFeatureCommand source,
        WorkflowCommandContext context)
    {
        if (context.RunId is not { } runId) return false;
        var run = host.Store.Get(runId);
        if (!ConversationInitialServiceOperation.IsServiceContext(run.Submission) ||
            run.Submission.InitialHostOperation is not { } marker || marker.EffectId != context.EffectId)
            return false;
        var ticket = RequireInitialServiceTicket(run, marker, out var capture);
        var actual = WorkerPluginFeatureDispatch.Current;
        if (capture.Context.Mode != "coordinator" || !ReferenceEquals(source, ticket.Binding.Source) ||
            !ReferenceEquals(source.InstanceToken, ticket.Binding.Provider.InstanceToken) ||
            actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
            actual.Context.RunId != run.Id || actual.Context.EffectId != marker.EffectId ||
            run.Effect is not { State: WorkflowEffectState.Dispatched } effect ||
            effect.Id != marker.EffectId || effect.CommandId != ticket.Binding.Target.CommandId ||
            effect.CommandVersion != ticket.Binding.Target.CommandVersion ||
            !JsonElement.DeepEquals(effect.Arguments, ticket.Proposal.Arguments) ||
            run.CancelRequested || run.HostCommands!.Single(entry => entry.RequestId == marker.HostRequestId).CancellationRequested)
            throw new UnauthorizedAccessException("The actual original service provider boundary changed.");
        if (ticket.BoundaryEntered)
            throw new UnauthorizedAccessException("The original service Start boundary was already entered; inspect its original receipt.");
        RequireInitialServiceTicketCurrent(ticket);
        host.RequireInitialServiceDispatch(run, marker);
        var root = host.VerifyInitialServiceProviderBoundary(capture.Context.RootRunId, run.Id, marker.EffectId);
        ticket.Bind(root);
        if (!ticket.BeginBoundary())
            throw new UnauthorizedAccessException("The original service Start boundary cannot be entered twice.");
        try
        {
            ticket.Caller.AcknowledgeProviderDispatch(root.RequestId, root.RunId, root.EffectId);
            ticket.ConfirmBoundary(); // Local host acknowledgement only, not remote delivery/completion.
        }
        catch { ticket.UncertainBoundary(); throw; }
        return true;
    }

    private void ObserveInitialServiceSettlement(WorkflowRun run)
    {
        var context = ConversationInitialServiceOperation.ReadContext(run.Submission);
        if (!initialServiceFeatures.TryGetValue(context.RootRunId, out var ticket) ||
            ticket.Receipt is not { } root) return;
        var original = host.Store.InspectHostCommand(root.RunId, root.RequestId);
        if (original is null) return;
        var flow = host.ObserveInitialServiceOperation(original);
        if (flow.Leaf?.Outcome is WorkflowEffectState.Succeeded or WorkflowEffectState.Failed or
                WorkflowEffectState.Cancelled or WorkflowEffectState.RejectedBeforeDispatch ||
            flow.Leaf is null && flow.Root.Outcome == WorkflowEffectState.RejectedBeforeDispatch)
        {
            if (!ticket.BoundaryEntered) ticket.Caller.AcknowledgeStoredIntent();
            ReleaseInitialServiceTicket(ticket);
        }
    }

    private static bool IsInitialServiceReceipt(WorkflowHostCommandObservation original) =>
        original.Receipt.HostProvenance is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty("providerRuntime", out var runtime) && runtime.ValueKind == JsonValueKind.String && runtime.GetString() == "service" &&
        value.TryGetProperty("hostOperation", out var mapping) && mapping.ValueKind == JsonValueKind.Object &&
        mapping.TryGetProperty("executionShape", out var shape) && shape.ValueKind == JsonValueKind.String && shape.GetString() == InitialServiceExecutionShape;

    private static FeatureProvenance ReadInitialServiceProvenance(JsonElement value)
    {
        var saved = ReadProvenance(value);
        if (saved.ProviderRuntime != "service" || saved.TargetKind != "workflow-command" ||
            !saved.TargetId.StartsWith(saved.ProviderId + ":", StringComparison.Ordinal) ||
            saved.SourceDefinition is not null || saved.SourceCommand is not null ||
            saved.HostOperation is not { ExecutionShape: InitialServiceExecutionShape } mapping ||
            mapping.NativeInputSchemaSha256 != saved.Operation.InputSchemaSha256 ||
            mapping.NativeOutputSchemaSha256 != saved.Operation.OutputSchemaSha256 ||
            !IsSha256(saved.ProviderFingerprint) || !IsSha256(saved.MappingSha256))
            throw new InvalidDataException("The retained original initial service mapping is invalid.");
        return saved;
    }

    private PluginFeatureReceiptV1 ProjectInitialServiceReceipt(WorkflowHostCommandObservation original, string digest)
    {
        var context = ConversationInitialServiceOperation.ReadContext(host.Store.Get(original.Receipt.RunId).Submission);
        if (context.Mode == "coordinator")
            return ProjectBoundReceipt(original, digest,
                ReadInitialServiceProvenance(original.Receipt.HostProvenance ?? throw new InvalidDataException()), false);
        var flow = host.ObserveInitialServiceOperation(original);
        var saved = ReadInitialServiceProvenance(flow.Root.Receipt.HostProvenance ?? throw new InvalidDataException());
        var observed = flow.Leaf ?? (flow.Root.Outcome == WorkflowEffectState.RejectedBeforeDispatch ? flow.Root : null);
        // External Root admission remains public correlation. Native outcome and typed data
        // come only from its exact ORIGINAL provider E0, never a nested successful E1.
        var view = flow.Root with { Outcome = observed?.Outcome, Result = observed?.Result,
            CancellationRequested = flow.Root.CancellationRequested || observed?.CancellationRequested == true };
        var receipt = ProjectBoundReceipt(view, digest, saved, taskOperation: false);
        if (observed is null)
        {
            var state = flow.State.ToString().ToLowerInvariant();
            var status = view.CancellationRequested ? "cancellation-requested" :
                state == "unknown" || flow.Root.Outcome == WorkflowEffectState.Unknown ? "unknown" :
                state == "unconfirmed" ? "receipt-unavailable" : "queued-for-dispatch";
            receipt = receipt with { Status = status, Code = "original-initial-service-" + status };
        }
        PluginFeatureContractV1.Validate(receipt);
        return receipt;
    }

    private PluginFeatureReceiptV1 CancelInitialServiceOperation(WorkflowHostCommandObservation original, string digest)
    {
        var context = ConversationInitialServiceOperation.ReadContext(host.Store.Get(original.Receipt.RunId).Submission);
        if (context.Mode == "coordinator")
        {
            var own = host.Runtime.RequestInitialHostOperationCancellation(original.Receipt.RunId,
                original.Receipt.RequestId) ?? throw new WorkflowConflictException("The original Coordinator initial receipt is unavailable.");
            host.Publish(host.Store.Get(own.Receipt.RunId));
            return ProjectInitialServiceReceipt(own, digest);
        }
        var flow = host.RequestInitialServiceOperationCancellation(original);
        host.Publish(host.Store.Get(flow.Root.Receipt.RunId));
        if (flow.Leaf is { } leaf) host.Publish(host.Store.Get(leaf.Receipt.RunId));
        return ProjectInitialServiceReceipt(flow.Root, digest);
    }

    private string RequireContinuationMain(WorkflowRun run, WorkerPluginFeatureCommand source, bool newAdmission) =>
        ConversationInitialServiceOperation.IsServiceContext(run.Submission)
            ? host.RequireInitialServiceContinuationSource(run, source, newAdmission)
            : RequireDefinitionMain(run, newAdmission);

    private bool IsInitialServiceCoordinatorSource(WorkflowRun run) =>
        ConversationInitialServiceOperation.IsServiceContext(run.Submission) &&
        ConversationInitialServiceOperation.ReadContext(run.Submission).Mode == "coordinator";

    private InitialServiceFeatureTicket AddInitialServiceOriginalReadGrant(WorkflowRun source,
        WorkflowEffect effect, OriginalCommandTicket command, List<OriginalReadGrant> grants,
        List<WorkerPluginFeatureLifetime> lifetimes)
    {
        var marker = source.Submission.InitialHostOperation ??
            throw new WorkflowConflictException("The original service initial marker is missing.");
        var ticket = RequireInitialServiceTicket(source, marker, out var capture);
        if (capture.Context.Mode != "coordinator" || marker.EffectId != effect.Id ||
            !ticket.ProviderStarted || !ReferenceEquals(ticket.Binding.Source, command.Source) ||
            !ReferenceEquals(ticket.Binding.Provider.InstanceToken, command.Source.InstanceToken) ||
            !ReferenceEquals(ticket.Binding.Handler, command.Handler) ||
            !JsonElement.DeepEquals(effect.Arguments, ticket.Proposal.Arguments))
            throw new WorkflowConflictException("The original service consumer/provider phase ticket is unavailable.");
        var entry = source.HostCommands?.SingleOrDefault(value =>
            value.RequestId == marker.HostRequestId && value.EffectId == marker.EffectId &&
            value.OriginScope == capture.Request.OriginScope && value.Origin == capture.Request.Origin) ??
            throw new WorkflowConflictException("The exact original service initial receipt is missing.");
        var provenance = ReadInitialServiceProvenance(entry.HostProvenance ?? throw new InvalidDataException());
        if (provenance.ConsumerId != ticket.Caller.Identity.PluginId ||
            provenance.ConsumerRuntime != ticket.Caller.Identity.Runtime ||
            provenance.MainConversationId != capture.Context.MainConversationId ||
            !JsonElement.DeepEquals(entry.HostProvenance!.Value,
                JsonSerializer.SerializeToElement(ticket.Provenance, ProvenanceJson)))
            throw new WorkflowConflictException("The original native consumer receipt proof changed.");
        grants.Add(new(source.Id, entry.RequestId, entry.EffectId, entry.IntentSha256,
            entry.OriginScope, entry.Origin, provenance.ConsumerId, provenance.MainConversationId,
            entry.HostProvenance?.Clone(), ConsumerRuntime: provenance.ConsumerRuntime));
        lifetimes.Add(ticket.Binding.Provider.Lifetime);
        lifetimes.Add(ticket.Binding.Source.Lifetime);
        return ticket;
    }

    private readonly byte[] initialServiceCancellationKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    WorkflowInitialCancellationCapture? IWorkflowInitialHostCancellationLink.Capture(
        WorkflowRun originalRoot, WorkflowHostCommandObservation original)
    {
        if (!ConversationInitialServiceOperation.IsServiceContext(originalRoot.Submission))
        {
            if (IsInitialServiceReceipt(original))
                throw new UnauthorizedAccessException("The original service Root context is missing.");
            return null;
        }
        var context = ConversationInitialServiceOperation.ReadContext(originalRoot.Submission);
        if (context.Mode == "coordinator") return null; // Own C receipt, never external Root authority.
        var caller = inspectingCaller.Value ??
            throw new UnauthorizedAccessException("An actual native original-receipt caller is required.");
        caller.RequireCurrent();
        if (original.Receipt.RunId != originalRoot.Id ||
            originalRoot.Submission.InitialHostOperation is not { } marker ||
            original.Receipt.RequestId != marker.HostRequestId || original.Receipt.EffectId != marker.EffectId ||
            originalRoot.HostCommands?.SingleOrDefault(entry =>
                entry.RequestId == marker.HostRequestId && entry.EffectId == marker.EffectId) is not { } entry ||
            original.Receipt.IntentSha256 != entry.IntentSha256 ||
            !MatchesInitialServiceCancellationRootData(originalRoot, entry, caller))
            throw new UnauthorizedAccessException("The captured original service Root receipt changed.");
        return new(context.CoordinateRequestId,
            InitialServiceCancellationStamp(originalRoot, entry, caller.Identity, context.CoordinateRequestId));
    }

    bool IWorkflowInitialHostCancellationLink.MatchesRoot(WorkflowRun root,
        WorkflowHostCommandEntry entry, WorkflowInitialCancellationCapture capture)
    {
        var caller = inspectingCaller.Value;
        if (caller is null || !caller.IsCurrent || caller.Lifetime.IsCancellationRequested ||
            !MatchesInitialServiceCancellationRootData(root, entry, caller)) return false;
        var context = ConversationInitialServiceOperation.ReadContext(root.Submission);
        if (capture.CoordinateRequestId != context.CoordinateRequestId || !IsSha256(capture.Stamp)) return false;
        var expected = InitialServiceCancellationStamp(root, entry, caller.Identity, context.CoordinateRequestId);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(expected), Convert.FromHexString(capture.Stamp));
    }

    bool IWorkflowInitialHostCancellationLink.MatchesAttached(WorkflowRun root,
        WorkflowHostCommandEntry rootEntry, Cerebral.Contracts.Collaboration.CollaborationTask task,
        WorkflowRun coordinator, WorkflowInitialCancellationCapture capture)
    {
        if (!((IWorkflowInitialHostCancellationLink)this).MatchesRoot(root, rootEntry, capture) ||
            !ConversationInitialServiceOperation.IsServiceContext(coordinator.Submission) ||
            !ConversationRolePolicy.IsCoordinator(coordinator.Submission) ||
            coordinator.Submission.InitialHostOperation is not { } marker) return false;
        var rootContext = ConversationInitialServiceOperation.ReadContext(root.Submission);
        var child = ConversationInitialServiceOperation.ReadContext(coordinator.Submission);
        var link = child.Link;
        var own = coordinator.HostCommands?.SingleOrDefault(entry =>
            entry.RequestId == marker.HostRequestId && entry.EffectId == marker.EffectId);
        if (root.Effect is { State: WorkflowEffectState.Succeeded } completed &&
            completed.Id == rootEntry.EffectId &&
            !root.WaitingForRunIds.Contains(coordinator.Id, StringComparer.Ordinal) &&
            !MatchesInitialServiceCoordinateResult(root, rootEntry, task, coordinator))
            return false;
        return child.Mode == "coordinator" && link is not null &&
            child.RootRunId == root.Id && child.MainConversationId == rootContext.MainConversationId &&
            child.CoordinateRequestId == capture.CoordinateRequestId &&
            JsonElement.DeepEquals(PluginFeatureContractV1.Serialize(child.Proposal),
                PluginFeatureContractV1.Serialize(rootContext.Proposal)) &&
            child.Target == rootContext.Target &&
            link.RootHostRequestId == rootEntry.RequestId && link.RootEffectId == rootEntry.EffectId &&
            link.TaskId == task.Id && link.AttemptId == task.AttemptId && link.TargetRunId == coordinator.Id &&
            task.Request.RequestId == capture.CoordinateRequestId && task.SourceRunId == root.Id &&
            task.AttemptNumber == 1 && task.AttemptId == coordinator.Id && task.TargetRunId == coordinator.Id &&
            task.Request.SourceConversationId == root.Submission.ConversationId &&
            task.SourceProfileId == root.Submission.ProfileId && task.SourceProjectId == root.Submission.ProjectId &&
            task.Request.TargetConversationId == coordinator.Submission.ConversationId &&
            task.TargetProfileId == coordinator.Submission.ProfileId && task.TargetProjectId == coordinator.Submission.ProjectId &&
            own is not null && own.OriginScope == rootEntry.OriginScope && own.Origin == rootEntry.Origin &&
            own.IntentKey == PluginFeatureInitialOperationIdentity.ChildIntentKey(child.Proposal) &&
            own.ClientIntentSha256 == child.ProposalSha256 &&
            JsonElement.DeepEquals(own.HostProvenance ?? default, rootEntry.HostProvenance ?? default);
    }

    private static bool MatchesInitialServiceCoordinateResult(WorkflowRun root,
        WorkflowHostCommandEntry rootEntry, Cerebral.Contracts.Collaboration.CollaborationTask task,
        WorkflowRun coordinator)
    {
        if (root.Signal.Kind != WorkflowSignalKind.EffectResult ||
            root.Effect is not { State: WorkflowEffectState.Succeeded, Result: { } original } effect ||
            effect.Id != rootEntry.EffectId || effect.CommandId != WorkerWorkflowEffects.OwnedCoordinateCommand ||
            effect.CommandVersion != 1) return false;
        var result = root.Signal.Data.Deserialize<WorkflowCommandResult>(CerebralJson.Options);
        if (result is not { State: WorkflowEffectState.Succeeded, Data: { } data } ||
            !JsonElement.DeepEquals(data, original)) return false;
        var body = data.Deserialize<WorkerWorkflowEffects.ToolData>(CerebralJson.Options);
        if (body is null || body.Name != CollaborationToolExtension.CoordinateTool ||
            body.Truncated || body.FollowUpRequired ||
            body.Evidence is not { Outcome: ToolExecutionOutcome.Succeeded, ProviderId: "cerebral.collaboration" } proof ||
            proof.RequestId != effect.Id || proof.JobId != coordinator.Id || proof.Partial == true)
            return false;
        using var document = JsonDocument.Parse(body.Content, new JsonDocumentOptions { MaxDepth = 16 });
        var content = document.RootElement;
        return content.ValueKind == JsonValueKind.Object &&
            content.GetProperty("taskId").GetString() == task.Id &&
            content.GetProperty("attemptId").GetString() == task.AttemptId &&
            content.GetProperty("targetRunId").GetString() == coordinator.Id &&
            content.GetProperty("sourceRunId").GetString() == root.Id;
    }

    private bool MatchesInitialServiceCancellationRootData(WorkflowRun root,
        WorkflowHostCommandEntry entry, IWorkerPluginFeatureCaller caller)
    {
        var context = ConversationInitialServiceOperation.ReadContext(root.Submission);
        var saved = ReadInitialServiceProvenance(entry.HostProvenance ?? throw new InvalidDataException());
        return context.Mode == "main" && ConversationRolePolicy.IsMain(root.Submission) &&
            root.Id == context.RootRunId && root.Submission.ConversationId == context.MainConversationId &&
            root.Submission.InitialHostOperation is { } marker &&
            marker.HostRequestId == entry.RequestId && marker.EffectId == entry.EffectId &&
            entry.IntentKey == context.IntentKey && entry.ClientIntentSha256 == context.ProposalSha256 &&
            caller.Identity.Runtime == "desktop" && entry.OriginScope == caller.Identity.OriginScope &&
            saved.ConsumerRuntime == caller.Identity.Runtime && saved.ConsumerId == caller.Identity.PluginId &&
            saved.MainConversationId == caller.Identity.ConversationId &&
            context.MainConversationId == caller.Identity.ConversationId &&
            context.Proposal.Requirement.Operation == saved.Operation &&
            context.Target.ProviderId == saved.ProviderId && context.Target.ProviderVersion == saved.ProviderVersion &&
            context.Target.ProviderGeneration == saved.ProviderGeneration &&
            context.Target.ProviderFingerprint == saved.ProviderFingerprint &&
            context.Target.MappingSha256 == saved.MappingSha256 &&
            context.Target.CommandId == saved.TargetId && context.Target.CommandVersion == saved.TargetVersion &&
            context.Target.InputSchemaSha256 == saved.Operation.InputSchemaSha256 &&
            context.Target.OutputSchemaSha256 == saved.Operation.OutputSchemaSha256;
    }

    private string InitialServiceCancellationStamp(WorkflowRun root, WorkflowHostCommandEntry entry,
        WorkerPluginFeatureCallerIdentity caller, string coordinateRequestId)
    {
        // Only immutable admission fields participate. Coordination may attach C or save
        // the genuine Main wait between Capture and the same-journal cancellation transaction.
        var packet = CerebralJson.Element(new
        {
            domain = "cerebral.initial-service-cancellation/1", runId = root.Id,
            root.Submission, entry.RequestId, entry.EffectId, entry.OriginScope, entry.Origin,
            entry.IntentKey, entry.ClientIntentSha256, entry.IntentSha256, entry.HostProvenance,
            coordinateRequestId, caller
        });
        return Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
            initialServiceCancellationKey, System.Text.Encoding.UTF8.GetBytes(packet.GetRawText())));
    }
}
