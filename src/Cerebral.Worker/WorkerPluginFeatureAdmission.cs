using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

// These values come from the host's observed native session or an actual loaded service
// callback. They are never a wire DTO, profile selection, or authority supplied by JSON.
internal sealed record WorkerPluginFeatureCallerIdentity(string Runtime, string PluginId,
    string Version, string Generation, string OriginScope, string ConversationId,
    string ChatGeneration, string OwnerEpoch);

internal interface IWorkerPluginFeatureCaller
{
    WorkerPluginFeatureCallerIdentity Identity { get; }
    CancellationToken Lifetime { get; }
    void RequireCurrent();
    void RequireProposal(string intentKey, string proposalSha256);
    // This is a host-owned volatile lifetime observation, never I/O or a plugin callback.
    bool IsCurrent { get; }
    // A retry recovered saved data only; this is deliberately not a dispatch acknowledgment.
    void AcknowledgeStoredIntent();
    // Local provider/transport admission, not remote acceptance, execution or cleanup proof.
    void AcknowledgeProviderDispatch(string requestId, string runId, string effectId);
}

// Captured by the actual host action, not supplied as feature arguments or grants. Ordinary
// receipt reads use the base caller scope and never require today's profile/project selection.
internal sealed record WorkerPluginFeatureOwnerChatSelection(string ProfileId, int ProfileRevision,
    string? ProjectId, int SelectionVersion);

internal interface IWorkerPlanningFeatureCaller : IWorkerPluginFeatureCaller
{
    WorkerPluginFeatureOwnerChatSelection RequireOwnerChatSelection(string intentKey, string proposalSha256);
    // Receiver-observed cooperative lifetime only; this is not an atomic remote UI check.
    bool IsOwnerChatSelectionCurrent { get; }
}

internal sealed partial class WorkerPluginFeatureAdmission : IWorkflowHostCommandAdmission
{
    private readonly WorkerWorkflows host;
    private readonly StateStore state;
    private readonly Configuration configuration;
    private readonly ServicePluginRuntime? plugins;
    private readonly WorkerWorkflowEffects? effects;
    private readonly AsyncLocal<IWorkerPluginFeatureCaller?> inspectingCaller = new();
    private readonly AsyncLocal<AdmissionTicket?> preparing = new();
    private readonly AsyncLocal<IWorkerPluginFeatureCaller?> serviceCaller = new();
    private readonly ConcurrentDictionary<string, AdmissionTicket> admissions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim admissionCapacity = new(128, 128);
    private static readonly JsonSerializerOptions ProvenanceJson = new(CerebralJson.Options)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        WriteIndented = false,
        MaxDepth = WorkflowHostCommandContract.MaximumProvenanceDepth
    };

    internal WorkerPluginFeatureAdmission(WorkerWorkflows host, StateStore state,
        Configuration configuration, ServicePluginRuntime? plugins, WorkerWorkflowEffects? effects)
    { this.host = host; this.state = state; this.configuration = configuration; this.plugins = plugins; this.effects = effects; }

    internal Task<IReadOnlyList<LocalWorkerFeatureRequirementStatus>> InspectRequirementsAsync(
        IReadOnlyList<PluginFeatureRequirementV1> requirements, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var frozen = PluginFeatureRequirementsPolicy.Freeze(requirements);
        return Task.FromResult<IReadOnlyList<LocalWorkerFeatureRequirementStatus>>(frozen.Select(requirement =>
        {
            if (requirement.ProviderRuntime == "host") return InspectTaskOperationRequirement(requirement);
            return plugins?.InspectFeatureRequirement(requirement) ??
                new LocalWorkerFeatureRequirementStatus(requirement.Key, false, "unsupported");
        }).ToArray());
    }

    internal async Task<PluginFeatureReceiptV1> ProposeAsync(IWorkerPluginFeatureCaller caller,
        PluginFeatureProposalV1 proposal, CancellationToken token)
    {
        PluginFeatureContractV1.Validate(proposal);
        proposal = proposal with { Arguments = proposal.Arguments.Clone() };
        using var scope = EnterCaller(caller, proposal.ExpectedChat);
        var capturedOriginal = ReadCapturedFidelity(caller, proposal);
        // This lookup deliberately precedes current provider/Coordinator resolution, new action
        // commitment, capacity and CAS. A lost first response must recover the original identity.
        var prior = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope,
            proposal.IntentKey, proposal.ProposalSha256);
        if (prior is not null)
        {
            caller.AcknowledgeStoredIntent();
            return ProjectScopedFeatureReceipt(prior, proposal.ProposalSha256);
        }
        caller.RequireProposal(proposal.IntentKey, proposal.ProposalSha256);
        using var capturedCurrent = EnterSavedFeature(ResolveCapturedCurrent(caller, proposal, capturedOriginal));
        token.ThrowIfCancellationRequested();
        // A service callback is already executing a real accepted effect. The first foundation
        // has no reentrant/Running safe point, so it must never await a successor on that run.
        if (caller.Identity.Runtime == "service")
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "running-callback-safe-point-unavailable");
        if (proposal.Requirement.ProviderRuntime == "host")
            return await ProposeTaskOperationAsync(caller, proposal, token).ConfigureAwait(false);
        if (plugins is null || effects is null)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unsupported", "feature-host-unavailable");
        var provider = plugins.FindFeatureProvider(proposal.Requirement, out var unavailable);
        if (provider is null)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", unavailable);
        if (provider.Declaration.TargetKind == "workflow-command" &&
            provider.Declaration.TargetId.StartsWith(provider.PackageId + ":", StringComparison.Ordinal))
            return await ProposeInitialServiceOperationAsync(caller, proposal, provider, token).ConfigureAwait(false);
        var instances = host.TaskWorkflow?.Instances(caller.Identity.ConversationId);
        if (instances?.CoordinatorRunId is not { } runId)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "owned-coordinator-unavailable");
        var run = host.Store.Get(runId);
        RequireOwnedRun(run, caller.Identity.ConversationId, newAdmission: true);
        if (run.Status != WorkflowStatus.Waiting || run.WaitingForRunIds.Count == 0 ||
            run.PendingHostCommand is not null || run.CancelRequested || run.Questions is not null ||
            run.Effect?.State is WorkflowEffectState.Prepared or WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "waiting-child-barrier-required");
        var declaration = provider.Declaration;
        var commandId = declaration.TargetKind == "tool" ? WorkerWorkflowEffects.ToolCommand : declaration.TargetId;
        var commandVersion = declaration.TargetKind == "tool" ? 1 : declaration.TargetVersion;
        if (!host.Registry.TryGetCommand(commandId, commandVersion, out var handler))
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "registered-command-unavailable");
        var inputSchema = declaration.TargetKind == "tool" ? provider.Tool!.InputSchema : handler.Descriptor.InputSchema;
        var outputSchema = declaration.TargetKind == "tool" ? provider.Tool!.Feature!.OutputSchema : handler.Descriptor.OutputSchema;
        if (PluginFeatureContractV1.ComputeSchemaSha256(inputSchema) != declaration.Operation.InputSchemaSha256 ||
            PluginFeatureContractV1.ComputeSchemaSha256(outputSchema) != declaration.Operation.OutputSchemaSha256)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "operation-schema-changed");
        WorkflowSchema.Validate(proposal.Arguments, inputSchema);
        var arguments = declaration.TargetKind == "tool"
            ? CerebralJson.Element(new WorkerWorkflowEffects.ToolArguments(declaration.TargetId, proposal.Arguments))
            : proposal.Arguments.Clone();
        if (declaration.TargetKind == "tool")
            await effects.RequireFeatureToolAdmissionAsync(run.Submission, declaration.TargetId, token).ConfigureAwait(false);
        else
        {
            if (declaration.TargetId != WorkerWorkflowEffects.TaskWorkflowCommand || declaration.TargetVersion != 1 ||
                host.TaskWorkflow?.SupportsControl(run.Submission) != true)
                return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unsupported", "workflow-command-mapping-unavailable");
            RequireDirectNativeTaskTransport(run);
        }
        caller.RequireCurrent();
        var provenance = new FeatureProvenance(1, "service", provider.PackageId, provider.PackageVersion,
            provider.Generation, provider.Fingerprint, declaration.Operation,
            declaration.TargetKind, declaration.TargetId, declaration.TargetVersion,
            provider.MappingSha256, outputSchema.Clone(), caller.Identity.Runtime, caller.Identity.PluginId,
            caller.Identity.ConversationId);
        var frozenProvenance = JsonSerializer.SerializeToElement(provenance, ProvenanceJson);
        var metadata = provenance with { OutputSchema = JsonSerializer.SerializeToElement<object?>(null) };
        if (JsonSerializer.SerializeToUtf8Bytes(metadata, ProvenanceJson).Length > 4096 ||
            JsonSerializer.SerializeToUtf8Bytes(frozenProvenance, ProvenanceJson).Length > WorkflowHostCommandContract.MaximumProvenanceBytes)
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unavailable", "original-schema-provenance-too-large");
        if (!admissionCapacity.Wait(0))
            return Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "busy", "feature-admission-capacity");
        IDisposable providerLease;
        try { providerLease = plugins.AcquireFeatureProvider(provider); }
        catch { admissionCapacity.Release(); throw; }
        var ticket = new AdmissionTicket(caller, run, provider, provenance,
            providerLease, proposal.IntentKey, proposal.ProposalSha256, () => admissionCapacity.Release());
        if (!admissions.TryAdd(ticket.Stamp, ticket)) { ticket.Dispose(); throw new InvalidOperationException("Duplicate host admission stamp."); }
        var request = new WorkflowHostCommandRequest(caller.Identity.OriginScope, proposal.IntentKey,
            proposal.ProposalSha256, run.Id, run.Revision, CallerOrigin(caller.Identity), commandId, commandVersion,
            arguments) { HostProvenance = frozenProvenance };
        var previous = preparing.Value;
        preparing.Value = ticket;
        try
        {
            var receipt = host.Runtime.SubmitHostCommand(request);
            ticket.Bind(receipt);
            if (host.Store.Get(receipt.RunId).PendingHostCommand?.AdmissionStamp != ticket.Stamp)
            {
                if (!ticket.ProviderDispatched) caller.AcknowledgeStoredIntent();
                ReleaseTicket(ticket);
            }
            host.Publish(host.Store.Get(receipt.RunId));
            return ProjectOriginalReceipt(host.Runtime.InspectHostCommand(receipt.RunId, receipt.RequestId)!, proposal.ProposalSha256);
        }
        catch
        {
            // An exceptional commit response is not proof of no admission. Retain the exact
            // binding if its stable intent is present; never replay with a new identity.
            WorkflowHostCommandObservation? saved = null;
            try { saved = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope, proposal.IntentKey, proposal.ProposalSha256); }
            catch (Exception error) when (Ordinary(error)) { }
            if (saved is not null) ticket.Bind(saved.Receipt);
            if (host.Store.TryGet(saved?.Receipt.RunId ?? run.Id)?.PendingHostCommand?.AdmissionStamp != ticket.Stamp)
                ReleaseTicket(ticket);
            throw;
        }
        finally { preparing.Value = previous; }
    }

    internal Task<PluginFeatureReceiptV1> InspectIntentAsync(IWorkerPluginFeatureCaller caller,
        PluginFeatureIntentLookupV1 lookup, CancellationToken token)
    {
        PluginFeatureContractV1.Validate(lookup);
        token.ThrowIfCancellationRequested();
        using var scope = EnterCaller(caller, lookup.ExpectedChat);
        var original = FindOriginal(caller, lookup);
        if (original is null && FindHeldContinuationIntent(caller, lookup, cancel: false) is { } held)
            return Task.FromResult(held);
        return Task.FromResult(original is null
            ? Unadmitted(lookup.IntentKey, lookup.ProposalSha256, "not-observed", "original-intent-not-observed")
            : ProjectScopedFeatureReceipt(original, lookup.ProposalSha256));
    }

    internal Task<PluginFeatureReceiptV1> RequestCancellationAsync(IWorkerPluginFeatureCaller caller,
        PluginFeatureIntentLookupV1 lookup, CancellationToken token)
    {
        PluginFeatureContractV1.Validate(lookup);
        token.ThrowIfCancellationRequested();
        using var scope = EnterCaller(caller, lookup.ExpectedChat);
        var original = FindOriginal(caller, lookup);
        if (original is null && FindHeldContinuationIntent(caller, lookup, cancel: true) is { } held)
            return Task.FromResult(held);
        if (original is null) return Task.FromResult(Unadmitted(lookup.IntentKey, lookup.ProposalSha256,
            "not-observed", "original-intent-not-observed"));
        if (IsContinuationProvenance(original.Receipt.HostProvenance))
        {
            var continuationResult = host.Runtime.RequestContinuationCommandCancellation(original.Receipt.RunId,
                original.Receipt.RequestId) ?? throw new WorkflowConflictException("The exact original continuation is unavailable.");
            var target = host.Store.Get(original.Receipt.RunId);
            host.Publish(target);
            var sourceId = target.HostCommands?.SingleOrDefault(entry =>
                entry.RequestId == original.Receipt.RequestId)?.DependentSource?.RunId;
            if (sourceId is not null && sourceId != target.Id) host.Publish(host.Store.Get(sourceId));
            return Task.FromResult(ProjectContinuationReceipt(continuationResult, lookup.ProposalSha256));
        }
        if (IsInitialServiceReceipt(original))
            return Task.FromResult(CancelInitialServiceOperation(original, lookup.ProposalSha256));
        if (IsTaskOperationReceipt(original))
            return Task.FromResult(CancelTaskOperation(original, lookup.ProposalSha256));
        var retained = host.Store.Get(original.Receipt.RunId).HostCommands!.Single(entry =>
            entry.RequestId == original.Receipt.RequestId && entry.EffectId == original.Receipt.EffectId);
        var result = retained.SourceDecisionSha256 is not null
            ? host.Runtime.RequestPreparedWorkflowCommandCancellation(original.Receipt.RunId, original.Receipt.RequestId)!
            : host.Runtime.RequestHostCommandCancellation(original.Receipt.RunId, original.Receipt.RequestId)!;
        host.Publish(host.Store.Get(original.Receipt.RunId));
        return Task.FromResult(ProjectOriginalReceipt(result, lookup.ProposalSha256));
    }

    private WorkflowHostCommandObservation? FindOriginal(IWorkerPluginFeatureCaller caller, PluginFeatureIntentLookupV1 lookup)
    {
        var result = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope, lookup.IntentKey, lookup.ProposalSha256);
        if (result is not null && (lookup.KnownRequestId is { } request && request != result.Receipt.RequestId ||
            lookup.KnownEffectId is { } effect && effect != result.Receipt.EffectId))
            throw new WorkflowConflictException("The original feature receipt identity differs from the supplied guard.");
        return result;
    }

    private IDisposable EnterCaller(IWorkerPluginFeatureCaller caller, PluginFeatureChatBindingV1 chat)
    {
        ArgumentNullException.ThrowIfNull(caller);
        caller.RequireCurrent();
        if (caller.Identity.ConversationId != chat.ConversationId || caller.Identity.ChatGeneration != chat.Generation && !IsSavedRecommit(caller, chat) ||
            caller.Identity.Runtime is not ("desktop" or "service") || string.IsNullOrWhiteSpace(caller.Identity.OriginScope))
            throw new UnauthorizedAccessException("The actual plugin chat binding changed.");
        var previous = inspectingCaller.Value;
        inspectingCaller.Value = caller;
        return new ActionLease(() => inspectingCaller.Value = previous);
    }

    private static string CallerOrigin(WorkerPluginFeatureCallerIdentity caller) => "plugin-feature." + Hash(
        CerebralJson.Element(new { caller.Runtime, caller.PluginId, caller.Version, caller.Generation,
            caller.ConversationId, caller.ChatGeneration, caller.OwnerEpoch }));
    private static string Hash(JsonElement value) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, CerebralJson.Options)));
    private static bool Ordinary(Exception error) => error is not (OutOfMemoryException or AccessViolationException or StackOverflowException);
    private static PluginFeatureReceiptV1 Unadmitted(string key, string digest, string status, string code) =>
        new(1, key, digest, status, code, "Inspect this feature's availability and original intent before another action.");
    private sealed class ActionLease(Action release) : IDisposable
    {
        private Action? action = release;
        public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
    }

    private sealed record FeatureProvenance(int SchemaVersion, string ProviderRuntime, string ProviderId,
        string ProviderVersion, string ProviderGeneration, string ProviderFingerprint, PluginFeatureOperationV1 Operation,
        string TargetKind, string TargetId, int TargetVersion, string MappingSha256, JsonElement OutputSchema,
        string ConsumerRuntime, string ConsumerId, string MainConversationId)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HostOperationMapping? HostOperation { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OwnerAdmissionEvidence? OwnerAdmission { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FeatureDefinitionProvenance? SourceDefinition { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FeatureCommandProvenance? SourceCommand { get; init; }
    }
}
