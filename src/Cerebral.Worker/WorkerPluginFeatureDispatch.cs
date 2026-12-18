using System.Text.Json;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

internal sealed record WorkerPluginFeatureProvider(string PackageId, string PackageVersion,
    string Generation, string Fingerprint, string PackageDirectory, object InstanceToken,
    PluginFeatureDeclarationV1 Declaration, string MappingSha256, ToolDescriptor? Tool,
    WorkerPluginFeatureLifetime Lifetime);

// A counted host lease, not a plugin getter or lock held across an await. Retirement rejects
// new admissions immediately and waits for already admitted callbacks before package disposal.
internal sealed class WorkerPluginFeatureLifetime
{
    private readonly object gate = new();
    private int retired;
    private int leases;
    private Action? cleanup;
    internal bool IsCurrent => Volatile.Read(ref retired) == 0;
    internal void Close() => Volatile.Write(ref retired, 1);
    internal bool TryCloseWhenIdle()
    {
        lock (gate)
        {
            if (retired != 0 || leases != 0) return false;
            Volatile.Write(ref retired, 1);
            return true;
        }
    }
    internal IDisposable Acquire()
    {
        lock (gate)
        {
            if (retired != 0) throw new InvalidOperationException("The original feature instance is retired.");
            leases++;
        }
        return new Lease(this);
    }
    internal void Retire(Action release)
    {
        Action? ready;
        lock (gate) { Volatile.Write(ref retired, 1); cleanup ??= release; ready = TakeCleanup(); }
        ready?.Invoke();
    }
    private Action? TakeCleanup()
    {
        if (retired == 0 || leases != 0) return null;
        var result = cleanup; cleanup = null; return result;
    }
    private void Release()
    {
        Action? ready;
        lock (gate) { leases--; ready = TakeCleanup(); }
        ready?.Invoke();
    }
    private sealed class Lease(WorkerPluginFeatureLifetime owner) : IDisposable
    {
        private WorkerPluginFeatureLifetime? value = owner;
        public void Dispose() => Interlocked.Exchange(ref value, null)?.Release();
    }
}

internal sealed partial class WorkerPluginFeatureAdmission
{
    private sealed class AdmissionTicket(IWorkerPluginFeatureCaller caller, WorkflowRun run,
        WorkerPluginFeatureProvider provider, FeatureProvenance provenance, IDisposable lease,
        string intentKey, string clientDigest, Action releaseCapacity) : IDisposable
    {
        internal string Stamp { get; } = Guid.NewGuid().ToString("N");
        internal IWorkerPluginFeatureCaller Caller { get; } = caller;
        internal WorkflowRun Original { get; } = run;
        internal WorkerPluginFeatureProvider Provider { get; } = provider;
        internal FeatureProvenance Provenance { get; } = provenance;
        internal string SubmissionHash { get; } = Hash(CerebralJson.Element(run.Submission));
        internal string IntentKey { get; } = intentKey;
        internal string ClientDigest { get; } = clientDigest;
        internal string? ArgumentsHash { get; set; }
        private WorkflowHostCommandReceipt? receipt;
        internal WorkflowHostCommandReceipt? Receipt => Volatile.Read(ref receipt);
        private int providerDispatched;
        internal bool ProviderDispatched => Volatile.Read(ref providerDispatched) != 0;
        internal bool MarkDispatched() => Interlocked.CompareExchange(ref providerDispatched, 1, 0) == 0;
        private IDisposable? heldLease = lease;
        private Action? heldCapacity = releaseCapacity;
        private int cleanupUncertain;
        internal void Bind(WorkflowHostCommandReceipt value)
        {
            var previous = Interlocked.CompareExchange(ref receipt, value, null);
            if (previous is not null && (previous.RequestId != value.RequestId || previous.EffectId != value.EffectId || previous.RunId != value.RunId))
                throw new WorkflowConflictException("The original feature admission identity changed.");
        }
        internal bool TryRelease()
        {
            if (Volatile.Read(ref cleanupUncertain) != 0) return false;
            try
            {
                Interlocked.Exchange(ref heldLease, null)?.Dispose();
                Interlocked.Exchange(ref heldCapacity, null)?.Invoke();
                return true;
            }
            catch (Exception error) when (Ordinary(error))
            {
                // Retain the exact instance and capacity after an uncertain teardown. Publication
                // cannot blindly retry disposal or credit an unconfirmed physical release.
                Volatile.Write(ref cleanupUncertain, 1);
                return false;
            }
        }
        public void Dispose() => _ = TryRelease();
    }

    private void ReleaseTicket(AdmissionTicket ticket)
    {
        if (admissions.TryGetValue(ticket.Stamp, out var current) && ReferenceEquals(current, ticket) && ticket.TryRelease())
            admissions.TryRemove(ticket.Stamp, out _);
    }

    internal IDisposable EnterServiceCallback(string packageId, string version, string generation,
        object instanceToken, WorkerPluginFeatureLifetime lifetime, ToolExecutionContext? toolContext = null)
    {
        var actual = WorkerPluginFeatureDispatch.Current ??
            throw new UnauthorizedAccessException("Feature calls require an actual host-installed workflow callback scope.");
        if (!actual.IsActive || !ReferenceEquals(actual.Host, host) || actual.Context.RunId is not { } runId)
            throw new UnauthorizedAccessException("The callback belongs to another execution host.");
        var run = host.Store.Get(runId);
        if (run.Effect?.Id != actual.Context.EffectId || run.Effect.State is not
            (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown) ||
            toolContext is not null && (toolContext.EffectId != run.Effect.Id || toolContext.JobId != run.Submission.RequestId ||
                toolContext.SessionId != run.Submission.ConversationId))
            throw new UnauthorizedAccessException("The original callback effect is not active.");
        var main = host.OwnedContexts.Owner(run.Submission.ConversationId)?.MainConversationId ?? run.Submission.ConversationId;
        var installation = state.Get<HostSettings>("settings", "host")?.InstallationId;
        if (string.IsNullOrWhiteSpace(installation)) throw new NotSupportedException("The saved Worker installation identity is unavailable.");
        var identity = new WorkerPluginFeatureCallerIdentity("service", packageId, version, generation,
            FeatureOriginScope(installation, packageId, main), main,
            run.Id, installation);
        var previous = serviceCaller.Value;
        var caller = new ServiceCaller(this, identity, lifetime, instanceToken, actual);
        serviceCaller.Value = caller;
        return new ActionLease(() => { caller.Close(); serviceCaller.Value = previous; });
    }

    internal IWorkerPluginFeatureCaller RequireServiceCaller(string packageId, object instanceToken)
    {
        if (serviceCaller.Value is not ServiceCaller caller || caller.Identity.PluginId != packageId ||
            !ReferenceEquals(caller.InstanceToken, instanceToken))
            throw new UnauthorizedAccessException("No actual callback from this loaded plugin is active.");
        caller.RequireCurrent();
        return caller;
    }

    private sealed class ServiceCaller(WorkerPluginFeatureAdmission owner, WorkerPluginFeatureCallerIdentity identity,
        WorkerPluginFeatureLifetime lifetime, object instanceToken, WorkerPluginFeatureDispatch.ActualEffect actual) : IWorkerPluginFeatureCaller
    {
        public WorkerPluginFeatureCallerIdentity Identity { get; } = identity;
        private int active = 1;
        internal void Close() => Volatile.Write(ref active, 0);
        internal object InstanceToken { get; } = instanceToken;
        public CancellationToken Lifetime => CancellationToken.None;
        public bool IsCurrent => Volatile.Read(ref active) != 0 && lifetime.IsCurrent && actual.IsActive;
        public void RequireCurrent()
        {
            if (!IsCurrent || !ReferenceEquals(WorkerPluginFeatureDispatch.Current, actual) ||
                !ReferenceEquals(owner.serviceCaller.Value, this))
                throw new UnauthorizedAccessException("The original loaded callback scope is absent or changed.");
        }
        public void RequireProposal(string intentKey, string proposalSha256) => RequireCurrent();
        public void AcknowledgeStoredIntent() { }
        public void AcknowledgeProviderDispatch(string requestId, string runId, string effectId) { }
    }

    internal void ObserveSettlement(WorkflowRun run)
    {
        ObserveInitialSettlement(run);
        ObservePreparedSettlement(run);
        ObserveContinuationSettlement(run);
        // Publication observes an already committed original result. Unknown retains its original
        // instance and cannot be force-freed, replaced or made replayable by an inspection call.
        foreach (var ticket in admissions.Values.Where(value => value.Original.Id == run.Id))
            if (ticket.Receipt is { } receipt && run.PendingHostCommand?.AdmissionStamp != ticket.Stamp &&
                run.HostCommands?.SingleOrDefault(entry => entry.RequestId == receipt.RequestId) is
                    { Outcome: not null and not WorkflowEffectState.Unknown })
                ReleaseTicket(ticket);
    }

    void IWorkflowHostCommandAdmission.RequireLookupScope(string originScope)
    {
        if (HasRecoveryLookup(originScope) || HasOriginalReadLookup(originScope)) return;
        var caller = inspectingCaller.Value ?? throw new UnauthorizedAccessException("No authenticated plugin caller is active.");
        caller.RequireCurrent();
        if (caller.Identity.OriginScope != originScope)
            throw new UnauthorizedAccessException("The original intent belongs to another caller scope.");
    }

    void IWorkflowHostCommandAdmission.RequireReadScope(WorkflowRun run, string origin)
    {
        if (HasRecoveryRead(run, origin) || HasOriginalReadScope(run, origin)) return;
        var caller = inspectingCaller.Value ?? throw new UnauthorizedAccessException("No authenticated plugin caller is active.");
        caller.RequireCurrent();
        RequireOwnedRun(run, caller.Identity.ConversationId, newAdmission: false);
        var entries = run.HostCommands?.Where(entry => entry.Origin == origin).ToArray() ?? [];
        if (entries.Length == 0)
        {
            if (origin != CallerOrigin(caller.Identity)) throw new UnauthorizedAccessException("The original caller attribution changed.");
            return;
        }
        foreach (var entry in entries)
        {
            if (entry.OriginScope != caller.Identity.OriginScope)
                throw new UnauthorizedAccessException("The original receipt belongs to another caller scope.");
            if (entry.HostProvenance is null) continue;
            var data = entry.HostProvenance.Value;
            var saved = IsContinuationProvenance(data) ? ReadContinuationProvenance(data) :
                data.TryGetProperty("providerRuntime", out var runtime) &&
                runtime.ValueKind == JsonValueKind.String && runtime.GetString() == "host"
                ? ReadTaskOperationProvenance(data) : ReadProvenance(data);
            if (entry.OriginScope != caller.Identity.OriginScope || saved.MainConversationId != caller.Identity.ConversationId ||
                saved.ConsumerRuntime != caller.Identity.Runtime || saved.ConsumerId != caller.Identity.PluginId)
                throw new UnauthorizedAccessException("The original receipt is outside this plugin's chat data scope.");
        }
    }

    string IWorkflowHostCommandAdmission.CaptureAdmissionStamp(WorkflowRun run,
        WorkflowHostCommandRequest request, WorkflowCommandDescriptor descriptor)
    {
        var ticket = preparing.Value ?? throw new UnauthorizedAccessException("No reviewed feature proposal is active.");
        ticket.Caller.RequireCurrent();
        ticket.Caller.RequireProposal(ticket.IntentKey, ticket.ClientDigest);
        plugins!.RequireFeatureProviderCurrent(ticket.Provider);
        RequireOwnedRun(run, ticket.Caller.Identity.ConversationId, newAdmission: true);
        if (run.Revision != request.ExpectedRunRevision || run.Id != ticket.Original.Id ||
            ticket.IntentKey != request.IntentKey || ticket.ClientDigest != request.ClientIntentSha256 ||
            Hash(CerebralJson.Element(run.Submission)) != ticket.SubmissionHash ||
            !JsonElement.DeepEquals(request.HostProvenance!.Value, JsonSerializer.SerializeToElement(ticket.Provenance, ProvenanceJson)))
            throw new UnauthorizedAccessException("The exact reviewed feature scope changed before admission.");
        if (ticket.Provenance.TargetKind == "workflow-command")
        {
            if (host.TaskWorkflow?.SupportsControl(run.Submission) != true) throw new UnauthorizedAccessException("The current task workflow ceiling is unavailable.");
            RequireDirectNativeTaskTransport(run);
        }
        ticket.ArgumentsHash = Hash(request.Arguments);
        return ticket.Stamp;
    }

    bool IWorkflowHostCommandAdmission.MatchesAdmissionStamp(WorkflowRun current,
        WorkflowHostCommandRequest request, string stamp) =>
        admissions.TryGetValue(stamp, out var ticket) && ticket.Caller.IsCurrent &&
        !ticket.Caller.Lifetime.IsCancellationRequested && ticket.Provider.Lifetime.IsCurrent &&
        current.Id == ticket.Original.Id && request.OriginScope == ticket.Caller.Identity.OriginScope &&
        request.IntentKey == ticket.IntentKey && request.ClientIntentSha256 == ticket.ClientDigest &&
        Hash(CerebralJson.Element(current.Submission)) == ticket.SubmissionHash &&
        Hash(request.Arguments) == ticket.ArgumentsHash &&
        current.WaitingForRunIds.SequenceEqual(ticket.Original.WaitingForRunIds);

    async ValueTask IWorkflowHostCommandAdmission.RequireCurrentDispatchAsync(WorkflowRun run,
        WorkflowPendingHostCommand pending, WorkflowCommandDescriptor descriptor, CancellationToken token)
    {
        if (!admissions.TryGetValue(pending.AdmissionStamp, out var ticket))
            throw new UnauthorizedAccessException("The original live feature binding is unavailable; it was not retargeted.");
        try
        {
            token.ThrowIfCancellationRequested(); ticket.Caller.RequireCurrent();
            ticket.Caller.Lifetime.ThrowIfCancellationRequested();
            plugins!.RequireFeatureProviderCurrent(ticket.Provider);
            RequireOwnedRun(run, ticket.Caller.Identity.ConversationId, newAdmission: true);
            var entry = run.HostCommands!.Single(value => value.RequestId == pending.RequestId && value.EffectId == pending.EffectId);
            ticket.Bind(new(entry.RequestId, entry.OriginScope, entry.Origin, entry.IntentKey, run.Id,
                entry.EffectId, entry.AcceptedRunRevision, entry.AcceptedAt)
                { IntentSha256 = entry.IntentSha256, HostProvenance = entry.HostProvenance?.Clone() });
            if (ticket.Provenance.TargetKind == "tool")
                await effects!.RequireFeatureToolAdmissionAsync(run.Submission, ticket.Provenance.TargetId, token).ConfigureAwait(false);
            else
            {
                if (host.TaskWorkflow?.SupportsControl(run.Submission) != true) throw new UnauthorizedAccessException("The original task workflow ceiling changed.");
                RequireDirectNativeTaskTransport(run);
            }
        }
        catch { ReleaseTicket(ticket); throw; }
    }

    ValueTask IWorkflowHostCommandAdmission.RequireOriginalReconciliationAsync(WorkflowRun run,
        WorkflowPendingHostCommand pending, WorkflowCommandDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!admissions.TryGetValue(pending.AdmissionStamp, out var ticket) || !ticket.ProviderDispatched ||
            !ticket.Provider.Lifetime.IsCurrent)
            throw new WorkflowConflictException("The original provider instance cannot be inspected; the existing effect remains Unknown.");
        // Existing handlers still perform their original binding/grant checks. This never selects
        // a new provider, resubmits the primary operation, or turns stored inspection into I/O.
        plugins!.RequireFeatureProviderCurrent(ticket.Provider);
        return ValueTask.CompletedTask;
    }

    private void RequireOwnedRun(WorkflowRun run, string mainId, bool newAdmission)
    {
        if (run.Submission.ConversationId != mainId &&
            host.OwnedContexts.Owner(run.Submission.ConversationId)?.MainConversationId != mainId)
            throw new UnauthorizedAccessException("The workflow is outside this actual Main chat.");
        if (!newAdmission) return;
        var coordinator = host.TaskWorkflow?.Coordinator(run.Id) ?? throw new UnauthorizedAccessException("An actual owned Coordinator is required.");
        if (coordinator.Id != run.Id || run.CancelRequested || run.IsTerminal)
            throw new UnauthorizedAccessException("The actual Coordinator no longer admits this operation.");
    }

    private void RequireDirectNativeTaskTransport(WorkflowRun run)
    {
        var snapshot = WorkerExecutionSnapshot.Read(run.Submission.SettingsSnapshot);
        var server = configuration.Get().McpServers.SingleOrDefault(value => value.Enabled && value.Id == snapshot.CortexScope?.ServerId);
        if (server?.CortexNative is null || server.CortexNative.Relay is not null || server.ViaUserConnector ||
            snapshot.CortexScope?.ProviderFingerprint != CortexOperationPolicy.ProviderFingerprint(server))
            throw new NotSupportedException("This feature task bridge requires the exact direct native Cortex transport.");
    }

    internal void OnTaskProviderDispatch(ToolExecutionContext context)
    {
        if (context.EffectId is not { } effectId) return;
        var run = host.Store.Get(context.JobId);
        if (OnContinuationTaskProviderDispatch(run, context)) return;
        if (run.Submission.InitialHostOperation is { } initial && initial.EffectId == effectId)
        {
            OnInitialTaskProviderDispatch(run, initial, context);
            return;
        }
        if (run.PendingHostCommand is not { } pending) return;
        if (pending.EffectId != effectId ||
            !admissions.TryGetValue(pending.AdmissionStamp, out var ticket) || ticket.Provenance.TargetKind != "workflow-command" ||
            run.Effect?.State is not (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown) ||
            run.Effect.State == WorkflowEffectState.Unknown && !ticket.ProviderDispatched)
            throw new UnauthorizedAccessException("The exact original feature dispatch is unavailable.");
        RequireDirectNativeTaskTransport(run);
        NotifyBoundary(ticket, run, effectId);
    }

    internal void OnServiceToolDispatch(string packageId, object instanceToken, ToolExecutionContext context)
    {
        if (context.EffectId is not { } effectId) return;
        var actual = WorkerPluginFeatureDispatch.Current;
        if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) || actual.Context.RunId is not { } runId)
            throw new UnauthorizedAccessException("The actual host tool execution scope is unavailable.");
        var run = host.Store.Get(runId);
        if (actual.Context.EffectId != effectId || run.Effect?.Id != effectId ||
            context.JobId != run.Submission.RequestId || context.SessionId != run.Submission.ConversationId)
            throw new UnauthorizedAccessException("The original registered tool execution identity changed.");
        if (run.PendingHostCommand is not { } pending) return;
        if (!admissions.TryGetValue(pending.AdmissionStamp, out var ticket) || pending.EffectId != effectId ||
            ticket.Provenance.TargetKind != "tool" || ticket.Provider.PackageId != packageId ||
            !ReferenceEquals(ticket.Provider.InstanceToken, instanceToken))
            throw new UnauthorizedAccessException("A replacement tool cannot execute the original feature intent.");
        NotifyBoundary(ticket, run, effectId);
    }

    private void NotifyBoundary(AdmissionTicket ticket, WorkflowRun run, string effectId)
    {
        if (ticket.ProviderDispatched) return;
        ticket.Caller.RequireCurrent(); ticket.Caller.Lifetime.ThrowIfCancellationRequested();
        plugins!.RequireFeatureProviderCurrent(ticket.Provider);
        if (run.CancelRequested || run.PendingHostCommand?.CancellationRequested == true ||
            Hash(CerebralJson.Element(run.Submission)) != ticket.SubmissionHash)
            throw new OperationCanceledException("The original feature dispatch was cancelled before provider admission.");
        if (ticket.Receipt is not { } receipt || receipt.RunId != run.Id || receipt.EffectId != effectId)
            throw new UnauthorizedAccessException("The original feature receipt identity is unavailable.");
        if (ticket.MarkDispatched()) ticket.Caller.AcknowledgeProviderDispatch(receipt.RequestId, run.Id, effectId);
    }

    private static FeatureProvenance ReadProvenance(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object }) throw new InvalidDataException("The original feature provenance is unavailable.");
        var value = data.Value.Deserialize<FeatureProvenance>(ProvenanceJson) ?? throw new InvalidDataException("Original feature provenance is invalid.");
        if (!HasValidOwnerAdmission(value) || value.ProviderRuntime != "service" || value.TargetKind is not ("tool" or "workflow-command") ||
            PluginFeatureContractV1.ComputeSchemaSha256(value.OutputSchema) != value.Operation.OutputSchemaSha256)
            throw new InvalidDataException("The original feature schema binding is invalid.");
        if (value.SourceDefinition is { } source &&
            (source.Id is null || !source.Id.StartsWith(value.ConsumerId + ":", StringComparison.Ordinal) ||
             source.Id.Length > 256 || source.Version is not { Length: > 0 and <= 64 } ||
             source.PackageVersion is not { Length: > 0 and <= 128 } ||
             source.Generation is not { Length: > 0 and <= 160 } ||
             source.RunId is not { Length: > 0 and <= 160 } ||
             new[] { source.Id, source.Version, source.PackageVersion, source.Generation, source.RunId }.Any(text => text.Any(char.IsControl))))
            throw new InvalidDataException("The original serial source metadata is invalid.");
        if (value.SourceCommand is not null) ValidateCommandProvenance(value);
        return value;
    }

    internal static PluginFeatureReceiptV1 ProjectOriginalReceipt(WorkflowHostCommandObservation original, string clientDigest)
    {
        if (original.Receipt.HostProvenance is null)
            return Unadmitted(original.Receipt.IntentKey, clientDigest, "receipt-unavailable", "original-provenance-unavailable");
        return ProjectBoundReceipt(original, clientDigest, ReadProvenance(original.Receipt.HostProvenance), false);
    }

    private static PluginFeatureReceiptV1 ProjectBoundReceipt(WorkflowHostCommandObservation original,
        string clientDigest, FeatureProvenance provenance, bool taskOperation)
    {
        var accepted = new PluginFeatureAdmissionV1(original.Receipt.RequestId, original.Receipt.RunId,
            original.Receipt.EffectId, original.Receipt.IntentSha256 ?? throw new InvalidDataException("Original admission digest is unavailable."),
            provenance.ProviderRuntime, provenance.ProviderId, provenance.ProviderVersion, provenance.ProviderGeneration, provenance.Operation);
        var status = original.Outcome switch
        {
            WorkflowEffectState.Prepared => "queued-for-dispatch", WorkflowEffectState.Dispatched => "dispatched",
            WorkflowEffectState.Succeeded => "succeeded", WorkflowEffectState.Failed => "failed",
            WorkflowEffectState.Cancelled => "cancelled", WorkflowEffectState.RejectedBeforeDispatch => "rejected",
            WorkflowEffectState.Unknown => "unknown", _ => "queued-for-dispatch"
        };
        string? outcome = original.Outcome switch
        {
            WorkflowEffectState.Succeeded => "succeeded", WorkflowEffectState.Failed => "failed",
            WorkflowEffectState.Cancelled => "cancelled", WorkflowEffectState.RejectedBeforeDispatch => "rejected-before-dispatch",
            WorkflowEffectState.Unknown => "unknown", _ => null
        };
        PluginFeatureOutputV1? output = null;
        JsonElement? typed = original.Result?.Data;
        var usable = original.Result is { State: WorkflowEffectState.Succeeded } && (!taskOperation ||
            original.Result.ProviderReceiptId == original.Receipt.EffectId);
        if (provenance.TargetKind == "tool" && typed is { } raw)
        {
            try
            {
                var tool = raw.Deserialize<WorkerWorkflowEffects.ToolData>(CerebralJson.Options) ?? throw new InvalidDataException();
                if (tool.Name != provenance.TargetId) throw new InvalidDataException();
                // Nested provider evidence cannot settle or upgrade the original host effect.
                // For example a successful provider plan can be retained by a Failed host effect
                // after follow-up admission fails. Unknown remains Unknown until real settlement.
                var evidenceAgrees = tool.Evidence is null || tool.Evidence.Outcome == ToolExecutionOutcome.Succeeded;
                usable = evidenceAgrees && !tool.Truncated && tool.Evidence?.Partial != true &&
                    !tool.FollowUpRequired && original.Result!.State == WorkflowEffectState.Succeeded;
                using var json = JsonDocument.Parse(tool.Content, new JsonDocumentOptions { MaxDepth = 32 });
                typed = json.RootElement.Clone();
            }
            catch (Exception error) when (Ordinary(error)) { usable = false; typed = null; }
        }
        if (outcome == "succeeded")
        {
            if (usable && typed is { } value)
            {
                try
                {
                    WorkflowSchema.Validate(value, provenance.OutputSchema);
                    if (taskOperation) Cerebral.Contracts.Collaboration.CerebralTaskWorkflowOperationContract.ValidateOutput(value);
                    if (PluginFeatureContractV1.CanonicalBytes(value).Length > PluginFeatureContractV1.MaximumOutputBytes) throw new InvalidDataException();
                    output = new(value.Clone(), provenance.Operation.OutputSchemaSha256, true, true, false);
                }
                catch (Exception error) when (Ordinary(error)) { usable = false; }
            }
            else usable = false;
            status = usable ? "succeeded" : "result-unusable";
        }
        else if (outcome is not null)
            status = outcome == "rejected-before-dispatch" ? "rejected" : outcome;
        if (original.CancellationRequested && (outcome is null or "unknown")) status = "cancellation-requested";
        var receipt = new PluginFeatureReceiptV1(1, original.Receipt.IntentKey, clientDigest, status,
            status == "result-unusable" ? "typed-data-unusable" : "original-feature-" + status,
            "Original feature operation receipt; an uncertain or unusable result never authorizes replay.", accepted, output)
            { OriginalOutcome = outcome };
        PluginFeatureContractV1.Validate(receipt);
        return receipt;
    }
}

// A private Engine wrapper establishes real execution scope. Public ToolExecutionContext values
// alone cannot mint a service-plugin caller. AsyncLocal scope is always restored in finally.
internal static class WorkerPluginFeatureDispatch
{
    internal sealed class ActualEffect(WorkerWorkflows host, WorkflowCommandContext context)
    {
        internal WorkerWorkflows Host { get; } = host;
        internal WorkflowCommandContext Context { get; } = context;
        private int active = 1;
        internal bool IsActive => Volatile.Read(ref active) != 0;
        internal void Close() => Volatile.Write(ref active, 0);
    }
    private static readonly AsyncLocal<ActualEffect?> current = new();
    internal static ActualEffect? Current => current.Value;
    internal static IWorkflowModule Wrap(WorkerWorkflows host, IWorkflowModule module) =>
        new Module(module.Id, module.Workflows, module.Commands.Select(handler =>
            handler is IWorkflowResumablePhaseReconciliationHandler phase
                ? handler is IContextProviderCommandHandler phaseProvider
                    ? (IWorkflowCommandHandler)new PhaseContextHandler(host, phase, phaseProvider)
                    : new PhaseHandler(host, phase)
                : handler is IWorkflowResumableCommandHandler resumable
                    ? handler is IContextProviderCommandHandler combined
                        ? new ResumableContextHandler(host, resumable, combined)
                        : new ResumableHandler(host, resumable)
                : handler is IContextProviderCommandHandler provider
                    ? new ContextHandler(host, provider) : new Handler(host, handler)).ToArray());
    private sealed record Module(string Id, IReadOnlyList<IWorkflowDefinition> Workflows, IReadOnlyList<IWorkflowCommandHandler> Commands) : IWorkflowModule;
    private class Handler(WorkerWorkflows host, IWorkflowCommandHandler inner) : IWorkflowCommandHandler
    {
        public WorkflowCommandDescriptor Descriptor => inner.Descriptor;
        public string? GetFailureBudgetKey(WorkflowCommandContext context) => inner.GetFailureBudgetKey(context);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token) => Invoke(context, false, token);
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token) => Invoke(context, true, token);
        private async Task<WorkflowCommandResult> Invoke(WorkflowCommandContext context, bool reconcile, CancellationToken token)
        {
            if (context.RunId is not { } id) throw new UnauthorizedAccessException("The actual workflow effect is required.");
            var run = host.Store.Get(id);
            if (run.Effect?.Id != context.EffectId ||
                (!reconcile && run.Effect.State != WorkflowEffectState.Dispatched || reconcile && run.Effect.State != WorkflowEffectState.Unknown) ||
                run.Effect.CommandId != Descriptor.Id ||
                run.Effect.CommandVersion != Descriptor.Version || !JsonElement.DeepEquals(run.Effect.Arguments, context.Arguments) ||
                !JsonElement.DeepEquals(CerebralJson.Element(run.Submission), CerebralJson.Element(context.Submission)))
                throw new UnauthorizedAccessException("The actual accepted execution scope changed.");
            var previous = current.Value;
            var installed = new ActualEffect(host, context);
            current.Value = installed;
            try { return await (reconcile ? inner.ReconcileAsync(context, token) : inner.ExecuteAsync(context, token)).ConfigureAwait(false); }
            finally { installed.Close(); current.Value = previous; }
        }
    }
    private class ResumableHandler(WorkerWorkflows host, IWorkflowResumableCommandHandler inner)
        : Handler(host, inner), IWorkflowResumableCommandHandler
    {
        public ValueTask<WorkflowCommandTurn> StartAsync(WorkflowCommandContext context, CancellationToken token) =>
            InvokeTurn(context, () => inner.StartAsync(context, token));
        public ValueTask<WorkflowCommandTurn> ResumeAsync(WorkflowCommandResumeContext context, CancellationToken token) =>
            InvokeTurn(context.Original, () => inner.ResumeAsync(context, token));
        protected async ValueTask<TResult> InvokeTurn<TResult>(WorkflowCommandContext context,
            Func<ValueTask<TResult>> invoke, WorkflowEffectState expectedState = WorkflowEffectState.Dispatched)
        {
            if (context.RunId is not { } id) throw new UnauthorizedAccessException("An actual command turn is required.");
            var run = host.Store.Get(id);
            if (run.Effect is not { } effect || effect.State != expectedState ||
                effect.Id != context.EffectId || effect.CommandId != Descriptor.Id ||
                effect.CommandVersion != Descriptor.Version ||
                !JsonElement.DeepEquals(effect.Arguments, context.Arguments) ||
                !JsonElement.DeepEquals(CerebralJson.Element(run.Submission), CerebralJson.Element(context.Submission)))
                throw new UnauthorizedAccessException("The actual original command turn changed.");
            var previous = current.Value;
            var installed = new ActualEffect(host, context);
            current.Value = installed;
            try { return await invoke().ConfigureAwait(false); }
            finally { installed.Close(); current.Value = previous; }
        }
    }
    private class PhaseHandler(WorkerWorkflows host, IWorkflowResumablePhaseReconciliationHandler inner)
        : ResumableHandler(host, inner), IWorkflowResumablePhaseReconciliationHandler
    {
        public ValueTask<WorkflowCommandResult> ReconcilePhaseAsync(
            WorkflowCommandPhaseReconciliationContext context, CancellationToken token) =>
            InvokeTurn(context.Original, () => inner.ReconcilePhaseAsync(context, token), WorkflowEffectState.Unknown);
    }
    private sealed class PhaseContextHandler(WorkerWorkflows host, IWorkflowResumablePhaseReconciliationHandler inner,
        IContextProviderCommandHandler provider) : PhaseHandler(host, inner), IContextProviderCommandHandler
    { public ContextProviderDescriptor Provider => provider.Provider; }
    private sealed class ResumableContextHandler(WorkerWorkflows host, IWorkflowResumableCommandHandler inner,
        IContextProviderCommandHandler provider) : ResumableHandler(host, inner), IContextProviderCommandHandler
    { public ContextProviderDescriptor Provider => provider.Provider; }
    private sealed class ContextHandler(WorkerWorkflows host, IContextProviderCommandHandler inner) : Handler(host, inner), IContextProviderCommandHandler
    { public ContextProviderDescriptor Provider => inner.Provider; }
}
