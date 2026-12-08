using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

/// <summary>Host-private loaded-definition facts. No token or package path is persisted.</summary>
internal sealed class WorkerPluginFeatureDefinition(string packageId, string version, string generation,
    string fingerprint, string directory, object instanceToken, WorkerPluginFeatureLifetime lifetime,
    IReadOnlyList<PluginFeatureRequirementV1> requirements)
{
    internal string PackageId { get; } = packageId;
    internal string Version { get; } = version;
    internal string Generation { get; } = generation;
    internal string Fingerprint { get; } = fingerprint;
    internal string Directory { get; } = directory;
    internal object InstanceToken { get; } = instanceToken;
    internal WorkerPluginFeatureLifetime Lifetime { get; } = lifetime;
    internal IReadOnlyList<PluginFeatureRequirementV1> Requirements { get; } = requirements;
    internal WorkflowDefinitionDescriptor Descriptor { get; private set; } = null!;
    internal void Bind(WorkflowDefinitionDescriptor descriptor)
    {
        if (Descriptor is not null) throw new InvalidOperationException("The definition binding was already frozen.");
        Descriptor = descriptor;
    }
}

internal sealed partial class WorkerPluginFeatureAdmission : IWorkflowCommandPreparationHost
{
    private readonly AsyncLocal<DefinitionEvaluation?> definitionEvaluation = new();
    private readonly SemaphoreSlim definitionEvaluationCapacity = new(128, 128);
    private readonly ConcurrentDictionary<string, PreparedFeatureTicket> preparedFeatures = new(StringComparer.Ordinal);

    private static string FeatureOriginScope(string installation, string packageId, string main) =>
        "service-feature." + Hash(CerebralJson.Element(new { installation, packageId, main }));

    private sealed class DefinitionEvaluation(WorkerPluginFeatureAdmission owner,
        WorkerPluginFeatureDefinition source, WorkflowRun original, IDisposable held,
        Action releaseCapacity, DefinitionEvaluation? previous) : IDisposable
    {
        internal WorkerPluginFeatureDefinition Source { get; } = source;
        internal WorkflowRun Original { get; } = original;
        internal string SnapshotHash { get; } = Hash(CerebralJson.Element(original));
        internal string SubmissionHash { get; } = Hash(CerebralJson.Element(original.Submission));
        internal WorkflowStep? Emitted { get; private set; }
        internal string? DecisionHash { get; private set; }
        internal PreparedFeatureTicket? Ticket { get; private set; }
        internal void BindTicket(PreparedFeatureTicket ticket)
        {
            if (Ticket is not null) throw new InvalidOperationException("One evaluation cannot prepare multiple feature commands.");
            Ticket = ticket;
        }
        private int emissions;
        private int preparationStarted;
        internal void BeginPreparation()
        {
            if (Interlocked.CompareExchange(ref preparationStarted, 1, 0) != 0)
                throw new UnauthorizedAccessException("The definition preparation witness was already consumed.");
        }
        private int active = 1;
        private IDisposable? heldLifetime = held;
        private Action? heldCapacity = releaseCapacity;
        internal bool IsActive => Volatile.Read(ref active) != 0 && Source.Lifetime.IsCurrent;

        internal void Require(WorkflowRun run, WorkflowDefinitionDescriptor descriptor)
        {
            if (!Source.Lifetime.IsCurrent)
                throw new WorkflowCommandPreparationUnavailableException("The opted-in definition instance retired.");
            if (!IsActive || !ReferenceEquals(owner.definitionEvaluation.Value, this) ||
                run.Id != Original.Id || run.Revision != Original.Revision ||
                Hash(CerebralJson.Element(run)) != SnapshotHash ||
                !JsonElement.DeepEquals(CerebralJson.Element(descriptor), CerebralJson.Element(Source.Descriptor)))
                throw new UnauthorizedAccessException("The actual definition evaluation is absent or changed.");
        }
        internal void Record(WorkflowRun run, WorkflowStep step)
        {
            Require(run, Source.Descriptor);
            if (Interlocked.Increment(ref emissions) != 1)
                throw new UnauthorizedAccessException("A feature preparation requires one actual definition emission.");
            if (step.Next is not PrepareWorkflowCommand) return;
            Emitted = WorkflowCommandPreparationContract.FreezeStep(step);
            DecisionHash = WorkflowCommandPreparationContract.ComputeSourceDecisionSha256(Original, Source.Descriptor, Emitted);
        }
        internal void RequireEmission(WorkflowRun run, WorkflowDefinitionDescriptor definition, WorkflowStep selected)
        {
            Require(run, definition);
            if (emissions != 1 || Emitted is null ||
                WorkflowCommandPreparationContract.ComputeSourceDecisionSha256(run, definition, selected) != DecisionHash ||
                !JsonElement.DeepEquals(CerebralJson.Element(selected), CerebralJson.Element(Emitted)))
                throw new UnauthorizedAccessException("The selected feature request was not emitted by the actual loaded definition.");
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref active, 0) == 0) return;
            if (ReferenceEquals(owner.definitionEvaluation.Value, this)) owner.definitionEvaluation.Value = previous;
            try { owner.FinishDefinitionEvaluation(this); }
            finally
            {
                try { Interlocked.Exchange(ref heldLifetime, null)?.Dispose(); }
                finally { Interlocked.Exchange(ref heldCapacity, null)?.Invoke(); }
            }
        }
    }

    private sealed class PreparedFeatureTicket(WorkerPluginFeatureDefinition consumer,
        WorkerPluginFeatureProvider provider, WorkflowRun source, WorkflowStep step,
        WorkflowHostCommandRequest request, string decisionHash, IDisposable consumerLease,
        IDisposable providerLease, Action releaseCapacity)
    {
        internal string Stamp { get; } = Guid.NewGuid().ToString("N");
        internal WorkerPluginFeatureDefinition Consumer { get; } = consumer;
        internal WorkerPluginFeatureProvider Provider { get; } = provider;
        internal WorkflowRun Source { get; } = source;
        internal WorkflowStep Step { get; } = step;
        internal WorkflowHostCommandRequest Request { get; } = request;
        internal string DecisionHash { get; } = decisionHash;
        internal string SubmissionHash { get; } = Hash(CerebralJson.Element(source.Submission));
        private IDisposable? heldConsumer = consumerLease;
        private IDisposable? heldProvider = providerLease;
        private Action? heldCapacity = releaseCapacity;
        private int started;
        private int uncertainRelease;
        internal bool ProviderStarted => Volatile.Read(ref started) != 0;
        internal void MarkStarted() => Interlocked.Exchange(ref started, 1);
        internal bool IsCurrent => Consumer.Lifetime.IsCurrent && Provider.Lifetime.IsCurrent &&
            Volatile.Read(ref uncertainRelease) == 0;
        internal bool TryRelease()
        {
            if (Volatile.Read(ref uncertainRelease) != 0) return false;
            try
            {
                Interlocked.Exchange(ref heldProvider, null)?.Dispose();
                Interlocked.Exchange(ref heldConsumer, null)?.Dispose();
                Interlocked.Exchange(ref heldCapacity, null)?.Invoke();
                return true;
            }
            catch (Exception error) when (Ordinary(error))
            {
                Volatile.Write(ref uncertainRelease, 1);
                return false;
            }
        }
    }

    IDisposable IWorkflowCommandPreparationHost.BeginDefinitionEvaluation(WorkflowRun run, IWorkflowDefinition definition)
    {
        // This is outside both SQLite transactions. A registered ID by itself is not a
        // producer witness: only the loaded wrapper may record an emitted step below.
        if (plugins is null) return new ActionLease(() => { });
        return state.WithTransactionFreeGate(() =>
        {
            var source = plugins.FindFeatureDefinition(definition.Descriptor);
            if (source is null) return (IDisposable)new ActionLease(() => { });
            if (!ReferenceEquals(host.Registry.GetDefinition(definition.Descriptor.Id, definition.Descriptor.Version), definition))
                throw new UnauthorizedAccessException("Only this host's actual frozen definition can be evaluated.");
            plugins.RequireFeatureDefinitionCurrent(source);
            if (!definitionEvaluationCapacity.Wait(0))
                throw new WorkflowCommandPreparationUnavailableException("The bounded definition evaluation capacity is occupied.");
            IDisposable? held = null;
            try
            {
                try { held = source.Lifetime.Acquire(); }
                catch (InvalidOperationException)
                { throw new WorkflowCommandPreparationUnavailableException("The opted-in definition retired before evaluation."); }
                var previous = definitionEvaluation.Value;
                var scope = new DefinitionEvaluation(this, source, run, held,
                    () => definitionEvaluationCapacity.Release(), previous);
                definitionEvaluation.Value = scope;
                return (IDisposable)scope;
            }
            catch { held?.Dispose(); definitionEvaluationCapacity.Release(); throw; }
        });
    }

    internal WorkflowStep InvokeFeatureDefinition(WorkerPluginFeatureDefinition source,
        IPluginFeatureWorkflowDefinitionV1 definition, WorkflowRun original)
    {
        var scope = definitionEvaluation.Value ??
            throw new WorkflowCommandPreparationUnavailableException("The opted-in definition evaluation is unavailable.");
        scope.Require(original, source.Descriptor);
        if (!ReferenceEquals(scope.Source, source))
            throw new UnauthorizedAccessException("A different loaded definition cannot emit this request.");
        IDisposable held;
        try { held = source.Lifetime.Acquire(); }
        catch (InvalidOperationException)
        { throw new WorkflowCommandPreparationUnavailableException("The opted-in definition instance retired before its callback."); }
        using var callbackLifetime = held;
        WorkflowStep step;
        var effect = original.Effect;
        var entry = effect is null ? null : original.HostCommands?.SingleOrDefault(item =>
            item.EffectId == effect.Id && item.SourceDecisionSha256 is not null);
        if (original.Signal.Kind == WorkflowSignalKind.EffectResult && entry is not null)
        {
            var provenance = ReadProvenance(entry.HostProvenance);
            var consumer = provenance.SourceDefinition ??
                throw new InvalidDataException("The original serial consumer identity is missing.");
            if (provenance.ConsumerRuntime != "service" || provenance.ConsumerId != source.PackageId ||
                consumer.Id != source.Descriptor.Id || consumer.Version != source.Descriptor.Version ||
                consumer.PackageVersion != source.Version || consumer.Generation != source.Generation ||
                consumer.RunId != original.Id || entry.Outcome != effect!.State ||
                effect.State is WorkflowEffectState.Prepared or WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)
                throw new InvalidDataException("The original serial result does not belong to this definition continuation.");
            var result = original.Signal.Data.Deserialize<WorkflowCommandResult>(CerebralJson.Options) ??
                throw new InvalidDataException("The original command result is missing.");
            if (result.State != effect.State || result.Error != effect.Error ||
                result.ProviderReceiptId != effect.ProviderReceiptId ||
                !SameOptionalJson(result.Data, effect.Result))
                throw new InvalidDataException("The original effect and continuation signal disagree.");
            var observation = new WorkflowHostCommandObservation(PreparedReceipt(original, entry),
                entry.Outcome, entry.Refusal, result, entry.CancellationRequested)
                { HostProvenance = entry.HostProvenance?.Clone() };
            var receipt = ProjectOriginalReceipt(observation, entry.ClientIntentSha256);
            ObservePreparedSettlement(original);
            step = definition.AdvanceFeatureResult(original, receipt);
        }
        else step = definition.Advance(original);
        scope.Record(original, step ?? throw new InvalidDataException("The definition returned no transition."));
        return step;
    }


    private string RequireDefinitionMain(WorkflowRun run, bool newAdmission)
    {
        // A custom plugin root is not a Main or a Coordinator. This first serial source is
        // an actual owned worker admitted by the existing native Coordinator delegate path.
        var member = host.OwnedContexts.Owner(run.Submission.ConversationId);
        if (member is null || member.Role != "worker" || newAdmission && member.Retired ||
            member.ProfileId != run.Submission.ProfileId || member.ProjectId != run.Submission.ProjectId ||
            member.DefinitionId != run.Submission.DefinitionId ||
            member.DefinitionVersion != run.Submission.DefinitionVersion ||
            run.Submission.Caller is not { Kind: Cerebral.Contracts.EventActorKind.Service, Id: "cerebral.coordination" } ||
            run.Submission.ParentRunId is not { } parentId)
            throw new UnauthorizedAccessException("A real Main-owned worker source is required for serial features.");
        var main = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, member.MainConversationId) ??
            throw new UnauthorizedAccessException("The actual owning Main is unavailable.");
        var originalMain = host.Store.ReadOriginalConversationSubmission(ConversationWorkflowModule.DefinitionId,
            member.MainConversationId) ?? throw new UnauthorizedAccessException("The original owner Main is unavailable.");
        if (!ConversationRolePolicy.IsMain(originalMain) || originalMain.ProfileId != main.ProfileId ||
            originalMain.ProjectId != main.ProjectId || main.ProjectId != run.Submission.ProjectId ||
            host.OwnedContexts.Require(main.Id, main.ProfileId, main.ProjectId, member.ContextId) != member)
            throw new UnauthorizedAccessException("The actual Main/worker owner binding changed.");
        var parent = host.Store.Get(parentId);
        var coordinator = host.OwnedContexts.Owner(parent.Submission.ConversationId);
        if (!ConversationRolePolicy.IsCoordinator(parent.Submission) ||
            coordinator is not { Role: "coordinator", Retired: false } ||
            coordinator.MainConversationId != member.MainConversationId ||
            parent.Submission.ProjectId != run.Submission.ProjectId ||
            !host.Store.ChildRunIds(parent.Id).Contains(run.Id, StringComparer.Ordinal) ||
            newAdmission && (parent.IsTerminal || parent.CancelRequested || run.CancelRequested))
            throw new UnauthorizedAccessException("The original Coordinator/worker delegation lineage changed.");
        return member.MainConversationId;
    }

    private static bool SameOptionalJson(JsonElement? first, JsonElement? second) =>
        first is null ? second is null : second is { } value && JsonElement.DeepEquals(first.Value, value);

    private static WorkflowHostCommandReceipt PreparedReceipt(WorkflowRun run, WorkflowHostCommandEntry entry) =>
        new(entry.RequestId, entry.OriginScope, entry.Origin, entry.IntentKey, run.Id, entry.EffectId,
            entry.AcceptedRunRevision, entry.AcceptedAt)
            { IntentSha256 = entry.IntentSha256, HostProvenance = entry.HostProvenance?.Clone(),
                SourceBaseRevision = entry.SourceBaseRevision, SourceDecisionSha256 = entry.SourceDecisionSha256 };

    private DefinitionEvaluation RequireDefinitionEmission(WorkflowRun run,
        WorkflowDefinitionDescriptor definition, WorkflowStep frozenStep)
    {
        var scope = definitionEvaluation.Value ??
            throw new UnauthorizedAccessException("The private definition witness is unavailable.");
        scope.RequireEmission(run, definition, frozenStep);
        return scope;
    }

    WorkflowCommandPreparationIdentity IWorkflowCommandPreparationHost.ValidateOriginal(WorkflowRun run,
        WorkflowDefinitionDescriptor definition, WorkflowStep frozenStep)
    {
        var scope = RequireDefinitionEmission(run, definition, frozenStep);
        if (frozenStep.Next is not PrepareWorkflowCommand action ||
            action.PreparationKind != PluginFeatureWorkflowV1.PreparationKind ||
            action.PreparationVersion != PluginFeatureWorkflowV1.PreparationVersion)
            throw new NotSupportedException("This actual definition preparation kind is unavailable.");
        var proposal = PluginFeatureContractV1.ReadProposal(action.Request);
        var main = RequireDefinitionMain(run, newAdmission: true);
        if (proposal.ExpectedChat.ConversationId != main || proposal.ExpectedChat.Generation != run.Id ||
            !scope.Source.Requirements.Any(requirement => requirement == proposal.Requirement))
            throw new UnauthorizedAccessException("The request differs from the actual consumer's declared feature or source chat.");
        var installation = state.Get<HostSettings>("settings", "host")?.InstallationId;
        if (string.IsNullOrWhiteSpace(installation))
            throw new NotSupportedException("The saved Worker installation identity is unavailable.");
        var caller = new WorkerPluginFeatureCallerIdentity("service", scope.Source.PackageId,
            scope.Source.Version, scope.Source.Generation,
            FeatureOriginScope(installation, scope.Source.PackageId, main), main, run.Id, installation);
        return new(caller.OriginScope, proposal.IntentKey, proposal.ProposalSha256, CallerOrigin(caller));
    }

    ValueTask<WorkflowCommandPreparationAdmission> IWorkflowCommandPreparationHost.PrepareAsync(WorkflowRun run,
        WorkflowDefinitionDescriptor definition, WorkflowStep frozenStep,
        WorkflowCommandPreparationIdentity original, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = RequireDefinitionEmission(run, definition, frozenStep);
        scope.BeginPreparation();
        var validated = ((IWorkflowCommandPreparationHost)this).ValidateOriginal(run, definition, frozenStep);
        if (validated != original) throw new UnauthorizedAccessException("The original feature identity changed.");
        var proposal = PluginFeatureContractV1.ReadProposal(((PrepareWorkflowCommand)frozenStep.Next).Request);
        if (proposal.Requirement.ProviderRuntime != "service" || plugins is null)
            throw new NotSupportedException("The serial foundation supports declared service commands only.");
        plugins.RequireFeatureDefinitionCurrent(scope.Source);
        _ = RequireDefinitionMain(run, newAdmission: true);
        var provider = plugins.FindFeatureProvider(proposal.Requirement, out _) ??
            throw new WorkflowConflictException("The declared feature provider or operation is unavailable.");
        if (provider.Declaration.TargetKind != "workflow-command" ||
            !provider.Declaration.TargetId.StartsWith(provider.PackageId + ":", StringComparison.Ordinal) ||
            !host.Registry.TryGetCommand(provider.Declaration.TargetId, provider.Declaration.TargetVersion, out var handler))
            throw new NotSupportedException("The serial foundation requires the provider's own registered command.");
        host.RequirePreparedFeatureCommandSource(run.Submission, definition.Id,
            handler.Descriptor.Id, handler.Descriptor.RequiredCapabilities);
        if (PluginFeatureContractV1.ComputeSchemaSha256(handler.Descriptor.InputSchema) != provider.Declaration.Operation.InputSchemaSha256 ||
            PluginFeatureContractV1.ComputeSchemaSha256(handler.Descriptor.OutputSchema) != provider.Declaration.Operation.OutputSchemaSha256)
            throw new WorkflowConflictException("The declared feature schema differs from its actual registered command.");
        WorkflowSchema.Validate(proposal.Arguments, handler.Descriptor.InputSchema);
        var provenance = new FeatureProvenance(1, "service", provider.PackageId, provider.PackageVersion,
            provider.Generation, provider.Fingerprint, provider.Declaration.Operation,
            "workflow-command", handler.Descriptor.Id, handler.Descriptor.Version,
            provider.MappingSha256, handler.Descriptor.OutputSchema.Clone(), "service",
            scope.Source.PackageId, proposal.ExpectedChat.ConversationId)
        {
            SourceDefinition = new(definition.Id, definition.Version, scope.Source.Version,
                scope.Source.Generation, run.Id)
        };
        var frozenProvenance = JsonSerializer.SerializeToElement(provenance, ProvenanceJson);
        if (JsonSerializer.SerializeToUtf8Bytes(provenance with
                { OutputSchema = JsonSerializer.SerializeToElement<object?>(null) }, ProvenanceJson).Length > 4096 ||
            JsonSerializer.SerializeToUtf8Bytes(frozenProvenance, ProvenanceJson).Length >
                WorkflowHostCommandContract.MaximumProvenanceBytes)
            throw new WorkflowConflictException("The original feature provenance exceeds its bound.");
        var request = new WorkflowHostCommandRequest(original.OriginScope, original.IntentKey,
            original.ClientIntentSha256, run.Id, run.Revision, original.Origin,
            handler.Descriptor.Id, handler.Descriptor.Version, proposal.Arguments.Clone())
            { HostProvenance = frozenProvenance };
        if (!admissionCapacity.Wait(0))
            throw new WorkflowConflictException("The bounded feature admission capacity is occupied.");
        IDisposable? consumerLease = null, providerLease = null;
        try
        {
            consumerLease = scope.Source.Lifetime.Acquire();
            providerLease = plugins.AcquireFeatureProvider(provider);
            var ticket = new PreparedFeatureTicket(scope.Source, provider, run,
                WorkflowCommandPreparationContract.FreezeStep(frozenStep), request,
                scope.DecisionHash!, consumerLease, providerLease, () => admissionCapacity.Release());
            if (!preparedFeatures.TryAdd(ticket.Stamp, ticket))
                throw new InvalidOperationException("A duplicate feature admission stamp was generated.");
            scope.BindTicket(ticket);
            return ValueTask.FromResult(new WorkflowCommandPreparationAdmission(request, ticket.Stamp));
        }
        catch
        {
            providerLease?.Dispose(); consumerLease?.Dispose(); admissionCapacity.Release(); throw;
        }
    }

    // A lost commit reply does not establish absence. If inspection itself fails, keep the
    // original instance/capacity; it cannot be credited or replaced speculatively.
    private void FinishDefinitionEvaluation(DefinitionEvaluation scope)
    {
        if (scope.Ticket is not { } ticket) return;
        try
        {
            var saved = host.Store.TryGet(scope.Original.Id);
            if (saved?.PendingPreparedCommand?.AdmissionStamp == ticket.Stamp) return;
            var original = saved?.HostCommands?.SingleOrDefault(entry =>
                entry.SourceDecisionSha256 == ticket.DecisionHash &&
                entry.OriginScope == ticket.Request.OriginScope && entry.IntentKey == ticket.Request.IntentKey);
            if (saved?.PendingPreparedCommand is not null || original is null ||
                original.Outcome is not (null or WorkflowEffectState.Unknown))
                ReleasePreparedTicket(ticket);
            // A race loser's different stamp never borrows the winner's lease. Missing or
            // corrupt nonterminal marker evidence remains unconfirmed and retains capacity.
        }
        catch (Exception error) when (Ordinary(error)) { }
    }

    bool IWorkflowCommandPreparationHost.MatchesAdmissionStamp(WorkflowRun current,
        WorkflowHostCommandRequest frozenRequest, string sourceDecisionSha256, string stamp)
    {
        if (!preparedFeatures.TryGetValue(stamp, out var ticket) || !ticket.IsCurrent ||
            current.CancelRequested || ticket.DecisionHash != sourceDecisionSha256 ||
            current.Id != ticket.Source.Id || Hash(CerebralJson.Element(current.Submission)) != ticket.SubmissionHash ||
            frozenRequest.SourceBaseRevision != ticket.Source.Revision ||
            frozenRequest.SourceDecisionSha256 != ticket.DecisionHash ||
            !JsonElement.DeepEquals(CerebralJson.Element(frozenRequest with
                { SourceBaseRevision = null, SourceDecisionSha256 = null }), CerebralJson.Element(ticket.Request)))
            return false;
        if (current.PendingPreparedCommand is { } pending)
            return pending.AdmissionStamp == stamp &&
                JsonElement.DeepEquals(current.State, ticket.Step.State) &&
                current.HostCommands?.Any(entry => entry.RequestId == pending.RequestId &&
                    entry.EffectId == pending.EffectId && entry.SourceDecisionSha256 == sourceDecisionSha256 &&
                    !entry.CancellationRequested) == true;
        return current.Revision == ticket.Source.Revision && current.Steps == ticket.Source.Steps + 1 &&
            JsonElement.DeepEquals(current.State, ticket.Step.State);
    }

    void IWorkflowCommandPreparationHost.RequireLookupScope(string originScope)
    {
        if (definitionEvaluation.Value is { IsActive: true } scope)
        {
            var installation = state.Get<HostSettings>("settings", "host")?.InstallationId;
            var main = RequireDefinitionMain(scope.Original, newAdmission: false);
            if (installation is null || originScope != FeatureOriginScope(installation, scope.Source.PackageId, main))
                throw new UnauthorizedAccessException("The original feature intent belongs to another source scope.");
            return;
        }
        ((IWorkflowHostCommandAdmission)this).RequireLookupScope(originScope);
    }

    void IWorkflowCommandPreparationHost.RequireReadScope(WorkflowRun run, string origin)
    {
        if (definitionEvaluation.Value is { IsActive: true } scope)
        {
            var entries = run.HostCommands?.Where(entry => entry.Origin == origin &&
                entry.SourceDecisionSha256 is not null).ToArray() ?? [];
            if (entries.Length == 0) throw new UnauthorizedAccessException("The original serial intent is unavailable.");
            foreach (var entry in entries)
            {
                ((IWorkflowCommandPreparationHost)this).RequireLookupScope(entry.OriginScope);
                var saved = ReadProvenance(entry.HostProvenance);
                if (saved.ConsumerId != scope.Source.PackageId ||
                    saved.MainConversationId != RequireDefinitionMain(scope.Original, newAdmission: false))
                    throw new UnauthorizedAccessException("The original receipt belongs to another consumer chat.");
            }
            return;
        }
        ((IWorkflowHostCommandAdmission)this).RequireReadScope(run, origin);
    }

    ValueTask IWorkflowCommandPreparationHost.RequireCurrentDispatchAsync(WorkflowRun run,
        WorkflowPendingPreparedCommand pending, WorkflowCommandDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!preparedFeatures.TryGetValue(pending.AdmissionStamp, out var ticket))
            throw new WorkflowConflictException("The original live feature binding is unavailable; inspect its receipt.");
        try
        {
            RequirePreparedTicketCurrent(ticket, run, pending, descriptor);
            return ValueTask.CompletedTask;
        }
        catch { ReleasePreparedTicket(ticket); throw; }
    }

    private void RequirePreparedTicketCurrent(PreparedFeatureTicket ticket, WorkflowRun run,
        WorkflowPendingPreparedCommand pending, WorkflowCommandDescriptor descriptor)
    {
        if (!ticket.IsCurrent || run.PendingPreparedCommand != pending ||
            run.Effect?.Id != pending.EffectId || descriptor.Id != ticket.Request.CommandId ||
            descriptor.Version != ticket.Request.CommandVersion ||
            Hash(CerebralJson.Element(run.Submission)) != ticket.SubmissionHash)
            throw new UnauthorizedAccessException("The original prepared feature binding changed.");
        plugins!.RequireFeatureDefinitionCurrent(ticket.Consumer);
        _ = RequireDefinitionMain(run, newAdmission: true);
        plugins.RequireFeatureProviderCurrent(ticket.Provider);
        host.RequirePreparedFeatureCommandSource(run.Submission, ticket.Consumer.Descriptor.Id,
            descriptor.Id, descriptor.RequiredCapabilities);
        WorkflowSchema.Validate(run.Effect.Arguments, descriptor.InputSchema);
        var entry = run.HostCommands?.SingleOrDefault(value => value.RequestId == pending.RequestId &&
            value.EffectId == pending.EffectId);
        if (run.CancelRequested || pending.CancellationRequested || entry is null || entry.CancellationRequested ||
            entry.SourceDecisionSha256 != ticket.DecisionHash ||
            !JsonElement.DeepEquals(run.Effect.Arguments, ticket.Request.Arguments))
            throw new OperationCanceledException("The original prepared feature was cancelled or changed.");
    }

    ValueTask IWorkflowCommandPreparationHost.RequireOriginalReconciliationAsync(WorkflowRun run,
        WorkflowPendingPreparedCommand pending, WorkflowCommandDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!preparedFeatures.TryGetValue(pending.AdmissionStamp, out var ticket) ||
            !ticket.ProviderStarted || !ticket.IsCurrent)
            throw new WorkflowConflictException("The original held feature instance is unavailable for reconciliation.");
        // Reconciliation does not require absence of cancellation, but it must never retarget.
        plugins!.RequireFeatureProviderCurrent(ticket.Provider);
        plugins.RequireFeatureDefinitionCurrent(ticket.Consumer);
        if (run.Effect?.Id != pending.EffectId || descriptor.Id != ticket.Request.CommandId ||
            descriptor.Version != ticket.Request.CommandVersion ||
            !JsonElement.DeepEquals(run.Effect.Arguments, ticket.Request.Arguments))
            throw new WorkflowConflictException("The original feature reconciliation identity changed.");
        return ValueTask.CompletedTask;
    }

    internal void OnPreparedFeatureProviderDispatch(string packageId, object instanceToken, WorkflowCommandContext context)
    {
        if (context.RunId is not { } runId) throw new UnauthorizedAccessException("The actual run is required.");
        var actual = WorkerPluginFeatureDispatch.Current;
        if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
            actual.Context.RunId != runId || actual.Context.EffectId != context.EffectId)
            throw new UnauthorizedAccessException("The actual registered provider callback scope is unavailable.");
        var run = host.Store.Get(runId);
        if (OnContinuationServiceProviderDispatch(packageId, instanceToken, context)) return;
        if (run.PendingPreparedCommand is not { } pending) return;
        if (!preparedFeatures.TryGetValue(pending.AdmissionStamp, out var ticket) ||
            ticket.Provider.PackageId != packageId || !ReferenceEquals(ticket.Provider.InstanceToken, instanceToken) ||
            pending.EffectId != context.EffectId || run.Effect?.State != WorkflowEffectState.Dispatched)
            throw new UnauthorizedAccessException("A different provider cannot enter the original prepared command.");
        var handler = host.Registry.GetCommand(ticket.Request.CommandId, ticket.Request.CommandVersion);
        RequirePreparedTicketCurrent(ticket, run, pending, handler.Descriptor);
        ticket.MarkStarted(); // Local handler boundary, never remote execution/cleanup proof.
    }

    private void ReleasePreparedTicket(PreparedFeatureTicket ticket)
    {
        if (preparedFeatures.TryGetValue(ticket.Stamp, out var current) && ReferenceEquals(ticket, current) &&
            ticket.TryRelease()) preparedFeatures.TryRemove(ticket.Stamp, out _);
    }

    private void ObservePreparedSettlement(WorkflowRun run)
    {
        foreach (var ticket in preparedFeatures.Values.Where(value => value.Source.Id == run.Id))
            if (run.HostCommands?.SingleOrDefault(entry => entry.SourceDecisionSha256 == ticket.DecisionHash) is
                { Outcome: not null and not WorkflowEffectState.Unknown })
                ReleasePreparedTicket(ticket);
    }

    private sealed record FeatureDefinitionProvenance(string Id, string Version,
        string PackageVersion, string Generation, string RunId);
}
