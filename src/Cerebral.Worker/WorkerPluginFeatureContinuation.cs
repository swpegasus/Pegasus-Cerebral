using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Conversation;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;

namespace Cerebral.Worker;

internal static class WorkerContinuationJson
{
    internal static string Hash(JsonElement value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.GetRawText()))).ToLowerInvariant();
    internal static string Hash<T>(T value) => Hash(CerebralJson.Element(value));
}

internal sealed class WorkerPluginFeatureCommand(string packageId, string version, string generation,
    string fingerprint, string codeClosure, string directory, object instanceToken,
    WorkerPluginFeatureLifetime lifetime, IReadOnlyList<PluginFeatureRequirementV1> requirements,
    IReadOnlyList<ServicePluginDependencyBinding> dependencies, bool phaseReconciliation)
{
    internal bool SupportsPhaseReconciliation { get; } = phaseReconciliation;
    internal string PackageId { get; } = packageId;
    internal string Version { get; } = version;
    internal string Generation { get; } = generation;
    internal string Fingerprint { get; } = fingerprint;
    internal string CodeClosure { get; } = codeClosure;
    internal string Directory { get; } = directory;
    internal object InstanceToken { get; } = instanceToken;
    internal WorkerPluginFeatureLifetime Lifetime { get; } = lifetime;
    internal IReadOnlyList<PluginFeatureRequirementV1> Requirements { get; } = requirements;
    internal IReadOnlyList<ServicePluginDependencyBinding> Dependencies { get; } = dependencies;
    internal WorkflowCommandDescriptor Descriptor { get; private set; } = null!;
    internal void Bind(WorkflowCommandDescriptor descriptor)
    {
        if (Descriptor is not null) throw new InvalidOperationException("The command source was already bound.");
        Descriptor = descriptor;
    }
}

public sealed partial class ServicePluginRuntime
{
    private readonly Dictionary<(string Id, int Version), WorkerPluginFeatureCommand> continuationCommands = new();

    internal WorkerPluginFeatureCommand? FindContinuationCommand(WorkflowCommandDescriptor descriptor)
    {
        lock (contextContributionGate)
            return !disposed && continuationCommands.TryGetValue((descriptor.Id, descriptor.Version), out var source) &&
                source.Lifetime.IsCurrent &&
                JsonElement.DeepEquals(CerebralJson.Element(source.Descriptor), CerebralJson.Element(descriptor))
                ? source : null;
    }

    internal void RequireContinuationCommandCurrent(WorkerPluginFeatureCommand source)
    {
        lock (contextContributionGate)
            if (disposed || !source.Lifetime.IsCurrent ||
                !continuationCommands.TryGetValue((source.Descriptor.Id, source.Descriptor.Version), out var current) ||
                !ReferenceEquals(current, source) || !loaded.Any(item =>
                    ReferenceEquals(item.InstanceToken, source.InstanceToken) &&
                    item.PackageBinding.Id == source.PackageId && item.ContentFingerprint == source.Fingerprint))
                throw new WorkflowCommandPreparationUnavailableException("The original resumable command instance is unavailable.");
        var selected = ServicePackageLifecycle.ObserveRepository(programRepositoryRoot, fallbackRepository,
            [source.PackageId]).Single();
        if (selected.Error is not null || selected.ObservationCode is not null ||
            selected.Generation != source.Generation ||
            !Path.GetFullPath(selected.Directory).Equals(source.Directory, ScopedFilePolicy.PathComparison) ||
            ServicePackageLifecycle.FingerprintPackage(source.Directory) != source.Fingerprint ||
            CaptureContinuationCodeClosure(source.PackageId, source.Version, source.Generation,
                source.Fingerprint, source.Dependencies) != source.CodeClosure)
            throw new WorkflowCommandPreparationUnavailableException("The original resumable command code or dependencies changed.");
    }

    // Only fingerprints captured with the actual load are usable. A later hash of an unmarked
    // legacy dependency cannot retroactively establish which bytes its instance loaded.
    private string CaptureContinuationCodeClosure(string packageId, string version, string generation,
        string ownFingerprint, IReadOnlyList<ServicePluginDependencyBinding> dependencies)
    {
        var graph = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            [packageId] = new { id = packageId, version, generation, content = ownFingerprint }
        };
        void Include(ServicePluginDependencyBinding dependency)
        {
            if (!dependency.Available || graph.ContainsKey(dependency.Id)) return;
            if (graph.Count >= 1024) throw new InvalidDataException("The admitted code dependency graph exceeds its bound.");
            var original = loaded.SingleOrDefault(item => item.PackageBinding.Id == dependency.Id &&
                item.PackageBinding.Loaded && item.PackageBinding.Version == dependency.ResolvedVersion);
            if (original?.ContentFingerprint is not { } fingerprint || !original.FeatureLifetime.IsCurrent ||
                ServicePackageLifecycle.FingerprintPackage(original.Host.PackageDirectory) != fingerprint)
                throw new InvalidDataException("An original dependency has no immutable load-time code proof.");
            graph.Add(dependency.Id, new { id = dependency.Id, version = original.PackageBinding.Version,
                generation = original.PackageBinding.Generation, content = fingerprint });
            foreach (var child in original.PackageBinding.Dependencies) Include(child);
        }
        foreach (var dependency in dependencies) Include(dependency);
        return WorkerContinuationJson.Hash(graph);
    }

    private class ContinuationCommandHandler(ServicePluginRuntime owner,
        IPluginFeatureResumableCommandV1 inner, WorkflowCommandDescriptor descriptor,
        WorkerPluginFeatureCommand source) : IWorkflowResumableCommandHandler
    {
        public WorkflowCommandDescriptor Descriptor { get; } = descriptor;
        public string? GetFailureBudgetKey(WorkflowCommandContext context) => inner.GetFailureBudgetKey(context);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token) =>
            throw new NotSupportedException("This opted-in command requires the durable Start/Resume runtime.");
        public async Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token)
        {
            using var held = source.Lifetime.Acquire();
            using var callback = owner.featureHost?.EnterServiceCallback(source.PackageId, source.Version,
                source.Generation, source.InstanceToken, source.Lifetime);
            return await inner.ReconcileAsync(context, token).ConfigureAwait(false);
        }
        public ValueTask<WorkflowCommandTurn> StartAsync(WorkflowCommandContext context, CancellationToken token) =>
            (owner.featureHost ?? throw new NotSupportedException("The actual continuation host is unavailable."))
                .InvokeContinuationStartAsync(source, inner, context, token);
        public ValueTask<WorkflowCommandTurn> ResumeAsync(WorkflowCommandResumeContext context, CancellationToken token) =>
            (owner.featureHost ?? throw new NotSupportedException("The actual continuation host is unavailable."))
                .InvokeContinuationResumeAsync(source, inner, context, token);
    }
    private sealed class PhaseContinuationCommandHandler(ServicePluginRuntime owner,
        IPluginFeatureResumablePhaseReconciliationV1 inner, WorkflowCommandDescriptor descriptor,
        WorkerPluginFeatureCommand source) : ContinuationCommandHandler(owner, inner, descriptor, source),
            IWorkflowResumablePhaseReconciliationHandler
    {
        public ValueTask<WorkflowCommandResult> ReconcilePhaseAsync(
            WorkflowCommandPhaseReconciliationContext context, CancellationToken token) =>
            (owner.featureHost ?? throw new NotSupportedException("The actual phase reconciliation host is unavailable."))
                .InvokeContinuationPhaseReconciliationAsync(source, inner, context, token);
    }
}

internal sealed partial class WorkerPluginFeatureAdmission : IWorkflowCommandContinuationHost
{
    private const string ContinuationKind = "cerebral.plugin-feature";
    private const int ContinuationVersion = 1;
    private const string OriginalBindingKind = "cerebral.service-command";
    private readonly AsyncLocal<CommandTurnScope?> commandTurn = new();
    private readonly ConcurrentDictionary<string, OriginalCommandTicket> originalCommands = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ContinuationTicket> continuationAdmissions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim continuationCapacity = new(128, 128);
    private readonly SemaphoreSlim commandTurnCapacity = new(128, 128);
    private readonly AsyncLocal<OriginalReconciliationReadScope?> originalReadScope = new();
    private readonly SemaphoreSlim originalReadCapacity = new(128, 128);
    private readonly ConcurrentDictionary<string, OriginalReconciliationReadScope> uncertainOriginalReads = new(StringComparer.Ordinal);

    private sealed record OriginalCommandData(int SchemaVersion, string PackageId, string PackageVersion,
        string Generation, string PackageSha256, string CodeClosureSha256, string GraphSha256,
        string DescriptorSha256, string InputSchemaSha256, string OutputSchemaSha256,
        string ResumeContract, int PhaseReconciliationVersion, string AdapterSha256, string RunId, string EffectId, string ArgumentsSha256, string SubmissionSha256);

    private sealed class OriginalCommandTicket(WorkerPluginFeatureCommand source,
        IWorkflowCommandHandler handler, WorkflowRun original, WorkflowCommandOriginalBinding binding,
        IDisposable held, Action release) : IDisposable
    {
        internal string Stamp { get; } = Guid.NewGuid().ToString("N");
        internal WorkerPluginFeatureCommand Source { get; } = source;
        internal IWorkflowCommandHandler Handler { get; } = handler;
        internal WorkflowRun Original { get; } = original;
        internal WorkflowCommandOriginalBinding Binding { get; } = binding;
        private IDisposable? lease = held;
        private Action? capacity = release;
        internal bool IsActive => Volatile.Read(ref lease) is not null && Source.Lifetime.IsCurrent;
        internal PluginFeatureCommandContextV1? StartInput { get; set; }
        internal PluginFeatureCommandResumeV1? ResumeInput { get; set; }
        internal int Turn { get; set; }
        internal bool ResumePhase { get; set; }
        internal volatile bool Started;
        internal volatile bool KnownReturn;
        private int releaseUncertain;
        internal bool TryRelease()
        {
            if (Volatile.Read(ref releaseUncertain) != 0) return false;
            try
            {
                Interlocked.Exchange(ref lease, null)?.Dispose();
                Interlocked.Exchange(ref capacity, null)?.Invoke();
                return true;
            }
            catch (Exception error) when (Ordinary(error))
            { Volatile.Write(ref releaseUncertain, 1); return false; }
        }
        public void Dispose()
        {
            if (!TryRelease()) throw new InvalidOperationException("The original code lease release is unconfirmed.");
        }
    }

    private sealed class CommandTurnScope(WorkerPluginFeatureAdmission owner,
        OriginalCommandTicket original, WorkflowRun run, string mainId, int turn, bool resume,
        IDisposable held, CommandTurnScope? previous) : IDisposable
    {
        internal OriginalCommandTicket Original { get; } = original;
        internal WorkerPluginFeatureCommand Source => Original.Source;
        internal WorkflowRun Run { get; private set; } = run;
        internal string MainId { get; } = mainId;
        internal int Turn { get; } = turn;
        internal bool Resume { get; } = resume;
        internal WorkflowCommandYield? Emitted { get; private set; }
        internal ContinuationTicket? Admission { get; set; }
        private int active = 1, emissions, preparing;
        private IDisposable? lease = held;
        internal bool IsActive => Volatile.Read(ref active) != 0;
        internal void Require(WorkerPluginFeatureCommand source, WorkflowCommandContext context)
        {
            if (!IsActive || !ReferenceEquals(owner.commandTurn.Value, this) || !ReferenceEquals(Source, source) ||
                context.RunId != Run.Id || context.EffectId != Run.Effect?.Id ||
                !JsonElement.DeepEquals(CerebralJson.Element(context.Submission), CerebralJson.Element(Run.Submission)) ||
                !JsonElement.DeepEquals(context.Arguments, Run.Effect.Arguments))
                throw new UnauthorizedAccessException("The actual command turn witness is absent or changed.");
        }
        internal void AcceptResumeClaim(WorkflowRun current)
        {
            var original = Run.ContinuationFrames?.LastOrDefault();
            var claimed = current.ContinuationFrames?.LastOrDefault();
            if (!Resume || original is null || claimed is null || Run.Revision == long.MaxValue ||
                current.Revision != Run.Revision + 1 || current.CancelRequested ||
                original.Phase != WorkflowCommandFramePhase.ResumeReady ||
                claimed.Phase != WorkflowCommandFramePhase.Resuming ||
                original.Invocation.Effect.Id != Run.Effect?.Id || original.Turn + 1 != Turn ||
                !JsonElement.DeepEquals(CerebralJson.Element(original),
                    CerebralJson.Element(claimed with { Phase = WorkflowCommandFramePhase.ResumeReady })) ||
                !JsonElement.DeepEquals(CerebralJson.Element(Run), CerebralJson.Element(current with
                {
                    Revision = Run.Revision, UpdatedAt = Run.UpdatedAt,
                    ContinuationFrames = Run.ContinuationFrames
                })))
                throw new UnauthorizedAccessException("The exact Engine Resume claim changed.");
            Run = current;
        }
        internal void Record(WorkflowCommandTurn value)
        {
            if (!IsActive || Interlocked.Increment(ref emissions) != 1)
                throw new UnauthorizedAccessException("A command turn must have one actual emission.");
            if (value is WorkflowCommandYield yielded)
                Emitted = yielded with { Request = yielded.Request.Clone(), State = yielded.State.Clone() };
            Original.KnownReturn = value is WorkflowCommandYield ||
                value is WorkflowCommandCompleted { Result.State: not WorkflowEffectState.Unknown };
        }
        internal void RequireEmission(WorkflowRun current, WorkflowCommandDescriptor descriptor,
            WorkflowCommandYield selected)
        {
            if (!IsActive || !ReferenceEquals(owner.commandTurn.Value, this) ||
                emissions != 1 || Emitted is null || current.Id != Run.Id ||
                current.Effect is not { } currentEffect || Run.Effect is not { } originalEffect ||
                currentEffect.Id != originalEffect.Id || currentEffect.CommandId != descriptor.Id ||
                currentEffect.CommandVersion != descriptor.Version ||
                !JsonElement.DeepEquals(CerebralJson.Element(descriptor), CerebralJson.Element(Source.Descriptor)) ||
                !JsonElement.DeepEquals(CerebralJson.Element(current.Submission), CerebralJson.Element(Run.Submission)) ||
                !JsonElement.DeepEquals(CerebralJson.Element(selected), CerebralJson.Element(Emitted)))
                throw new UnauthorizedAccessException("The selected yield was not emitted by this original loaded command.");
            if (!Source.Lifetime.IsCurrent)
                throw new WorkflowCommandPreparationUnavailableException("The witnessed source retired before feature admission.");
        }
        internal void BeginPreparation()
        {
            if (Interlocked.Exchange(ref preparing, 1) != 0)
                throw new UnauthorizedAccessException("The command emission witness was already consumed.");
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref active, 0) == 0) return;
            if (ReferenceEquals(owner.commandTurn.Value, this)) owner.commandTurn.Value = previous;
            try { owner.FinishCommandTurn(this); }
            finally
            {
                try { Interlocked.Exchange(ref lease, null)?.Dispose(); }
                finally { owner.commandTurnCapacity.Release(); }
            }
        }
    }

    private static readonly Lazy<string> ContinuationAdapterSha256 = new(() =>
    {
        static string Code(System.Reflection.Assembly assembly)
        {
            if (!Path.IsPathFullyQualified(assembly.Location))
                throw new InvalidDataException("The original host adapter has no immutable code identity.");
            using var input = File.Open(assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is < 1 or > 64 * 1024 * 1024) throw new InvalidDataException("The host adapter code exceeds its bound.");
            return Convert.ToHexStringLower(SHA256.HashData(input));
        }
        return Hash(CerebralJson.Element(new
        {
            worker = Code(typeof(WorkerPluginFeatureAdmission).Assembly),
            sdk = Code(typeof(PluginFeatureContinuationV1).Assembly),
            contracts = Code(typeof(WorkflowCommandTurn).Assembly)
        }));
    });

    private OriginalCommandData BuildOriginalCommandData(WorkflowRun run, WorkerPluginFeatureCommand source)
    {
        var effect = run.Effect ?? throw new UnauthorizedAccessException("The original command effect is missing.");
        var snapshot = WorkerExecutionSnapshot.Read(run.Submission.SettingsSnapshot);
        return new(1, source.PackageId, source.Version, source.Generation, source.Fingerprint, source.CodeClosure,
            Hash(CerebralJson.Element(snapshot.PackageBindings)), Hash(CerebralJson.Element(source.Descriptor)),
            Hash(source.Descriptor.InputSchema), Hash(source.Descriptor.OutputSchema),
            PluginFeatureContinuationV1.RequiredHostFacet, source.SupportsPhaseReconciliation ? 1 : 0,
            ContinuationAdapterSha256.Value,
            run.Id, effect.Id, Hash(effect.Arguments),
            Hash(CerebralJson.Element(run.Submission)));
    }

    private string RequireActualCommand(WorkflowRun run, IWorkflowCommandHandler handler,
        WorkflowCommandDescriptor descriptor, out WorkerPluginFeatureCommand source, bool resuming = false)
    {
        if (plugins is null || run.Effect is not { } effect ||
            effect.CommandId != descriptor.Id || effect.CommandVersion != descriptor.Version ||
            !ReferenceEquals(host.Registry.GetCommand(descriptor.Id, descriptor.Version), handler) ||
            handler is not IWorkflowResumableCommandHandler ||
            !JsonElement.DeepEquals(CerebralJson.Element(handler.Descriptor), CerebralJson.Element(descriptor)))
            throw new UnauthorizedAccessException("The actual registered resumable command is required.");
        source = plugins.FindContinuationCommand(descriptor) ??
            throw new WorkflowCommandPreparationUnavailableException("The actual loaded resumable command is unavailable.");
        plugins.RequireContinuationCommandCurrent(source);
        var main = RequireContinuationMain(run, source,
            newAdmission: !(resuming && IsInitialServiceCoordinatorSource(run)));
        host.RequirePreparedFeatureCommandSource(run.Submission, run.Submission.DefinitionId,
            descriptor.Id, descriptor.RequiredCapabilities);
        return main;
    }

    WorkflowCommandOriginalBindingCapture IWorkflowCommandContinuationHost.CaptureOriginalBinding(
        WorkflowRun run, IWorkflowCommandHandler actualHandler, WorkflowCommandDescriptor frozenDescriptor) =>
        state.WithTransactionFreeGate(() =>
        {
            var scope = commandTurn.Value ??
                throw new UnauthorizedAccessException("The actual pre-dispatch command scope is unavailable.");
            var ticket = scope.Original;
            if (!scope.IsActive || scope.Resume || run.Effect?.State != WorkflowEffectState.Prepared ||
                !ReferenceEquals(actualHandler, ticket.Handler) || ticket.Original.Id != run.Id ||
                ticket.Original.Effect?.Id != run.Effect.Id ||
                !JsonElement.DeepEquals(CerebralJson.Element(frozenDescriptor), CerebralJson.Element(ticket.Source.Descriptor)) ||
                !JsonElement.DeepEquals(CerebralJson.Element(run.Submission), CerebralJson.Element(ticket.Original.Submission)))
                throw new UnauthorizedAccessException("The exact original command capture changed.");
            return new WorkflowCommandOriginalBindingCapture(ticket.Binding, ticket.Stamp);
        });

    bool IWorkflowCommandContinuationHost.MatchesOriginalBindingStamp(WorkflowRun current,
        IWorkflowCommandHandler actualHandler, WorkflowCommandOriginalBinding frozen, string capturedStamp) =>
        originalCommands.TryGetValue(capturedStamp, out var ticket) && ticket.IsActive &&
        commandTurn.Value is { IsActive: true, Resume: false } scope && ReferenceEquals(scope.Original, ticket) &&
        !current.CancelRequested && ReferenceEquals(actualHandler, ticket.Handler) &&
        current.Id == ticket.Original.Id &&
        current.Effect is { } currentEffect && ticket.Original.Effect is { } originalEffect &&
        currentEffect.Id == originalEffect.Id &&
        currentEffect.CommandId == ticket.Source.Descriptor.Id &&
        currentEffect.CommandVersion == ticket.Source.Descriptor.Version &&
        JsonElement.DeepEquals(currentEffect.Arguments, originalEffect.Arguments) &&
        JsonElement.DeepEquals(CerebralJson.Element(current.Submission), CerebralJson.Element(ticket.Original.Submission)) &&
        JsonElement.DeepEquals(CerebralJson.Element(frozen), CerebralJson.Element(ticket.Binding));

    IDisposable IWorkflowCommandContinuationHost.BeginCommandTurn(WorkflowRun run,
        IWorkflowCommandHandler actualHandler, int turn, bool resume) => state.WithTransactionFreeGate(() =>
    {
        var main = RequireActualCommand(run, actualHandler, actualHandler.Descriptor,
            out var source, resuming: resume);
        var effect = run.Effect ??
            throw new UnauthorizedAccessException("The actual original command effect is missing.");
        if ((!resume && (turn != 1 || effect.State != WorkflowEffectState.Prepared)) ||
            (resume && effect.State != WorkflowEffectState.Dispatched))
            throw new UnauthorizedAccessException("The exact original Start or Resume phase is unavailable.");
        WorkflowCommandOriginalBinding binding;
        if (resume)
        {
            binding = effect.ContinuationBinding ??
                throw new UnauthorizedAccessException("The original durable code binding is unavailable.");
            RequireOriginalCommandBinding(run, source, binding);
        }
        else
        {
            binding = new(OriginalBindingKind, 1,
                JsonSerializer.SerializeToElement(BuildOriginalCommandData(run, source), ProvenanceJson));
            if (Encoding.UTF8.GetByteCount(binding.Data.GetRawText()) > 4096)
                throw new InvalidDataException("The original command binding exceeds its bound.");
            binding = binding with { Data = binding.Data.Clone() };
        }
        if (!commandTurnCapacity.Wait(0))
            throw new WorkflowCommandPreparationUnavailableException("Command turn capacity is occupied.");
        if (!continuationCapacity.Wait(0))
        {
            commandTurnCapacity.Release();
            throw new WorkflowCommandPreparationUnavailableException("Original binding capacity is occupied.");
        }
        IDisposable? held = null;
        OriginalCommandTicket? original = null;
        try
        {
            // This one counted loaded-instance lease remains held continuously through
            // capture, pure dispatch CAS, actual Start/Resume and phase settlement.
            held = source.Lifetime.Acquire();
            original = new(source, actualHandler, run, binding, held, () => continuationCapacity.Release())
                { Turn = turn, ResumePhase = resume };
            if (!originalCommands.TryAdd(original.Stamp, original))
                throw new InvalidOperationException("Duplicate original command stamp.");
            var scope = new CommandTurnScope(this, original, run, main,
                turn, resume, new ActionLease(() => { }), commandTurn.Value);
            commandTurn.Value = scope;
            return scope;
        }
        catch
        {
            if (original is not null)
            {
                originalCommands.TryRemove(original.Stamp, out _);
                original.Dispose();
            }
            else { held?.Dispose(); continuationCapacity.Release(); }
            commandTurnCapacity.Release();
            throw;
        }
    });

    private void RequireOriginalCommandBinding(WorkflowRun run, WorkerPluginFeatureCommand source,
        WorkflowCommandOriginalBinding binding)
    {
        if (binding.Kind != OriginalBindingKind || binding.Version != 1 ||
            Encoding.UTF8.GetByteCount(binding.Data.GetRawText()) > 4096 ||
            !JsonElement.DeepEquals(binding.Data, JsonSerializer.SerializeToElement(
                BuildOriginalCommandData(run, source), ProvenanceJson)))
            throw new WorkflowCommandPreparationUnavailableException("Original code, dependencies, schema or source identity cannot be proved.");
    }

    internal async ValueTask<WorkflowCommandTurn> InvokeContinuationStartAsync(
        WorkerPluginFeatureCommand source, IPluginFeatureResumableCommandV1 inner,
        WorkflowCommandContext context, CancellationToken token)
    {
        var scope = commandTurn.Value ?? throw new UnauthorizedAccessException("No actual command turn is active.");
        scope.Require(source, context);
        if (scope.Resume) throw new UnauthorizedAccessException("Resume cannot re-enter Start.");
        using var callback = EnterServiceCallback(source.PackageId, source.Version,
            source.Generation, source.InstanceToken, source.Lifetime);
        if (!OnInitialServiceProviderDispatch(source, context))
            OnPreparedFeatureProviderDispatch(source.PackageId, source.InstanceToken, context);
        var input = new PluginFeatureCommandContextV1(context, new(scope.Run.Id, scope.MainId), scope.Turn);
        scope.Original.StartInput = input;
        scope.Original.Started = true;
        var result = await inner.StartFeatureAsync(input, token).ConfigureAwait(false);
        var turn = FreezePluginTurn(result);
        scope.Record(turn);
        return turn;
    }

    internal async ValueTask<WorkflowCommandTurn> InvokeContinuationResumeAsync(
        WorkerPluginFeatureCommand source, IPluginFeatureResumableCommandV1 inner,
        WorkflowCommandResumeContext context, CancellationToken token)
    {
        var scope = commandTurn.Value ?? throw new UnauthorizedAccessException("No actual resume turn is active.");
        // Begin owns the original instance before the Engine claim. Accept only
        // that one persisted ResumeReady -> Resuming transition, never recapture.
        scope.AcceptResumeClaim(host.Store.Get(context.Original.RunId ??
            throw new UnauthorizedAccessException("The actual resumed run is absent.")));
        scope.Require(source, context.Original);
        if (!scope.Resume || scope.Turn != context.Turn)
            throw new UnauthorizedAccessException("The original resume phase changed.");
        var frame = scope.Run.ContinuationFrames?.LastOrDefault(value =>
            value.Invocation.Effect.Id == context.Original.EffectId && value.Phase == WorkflowCommandFramePhase.Resuming) ??
            throw new UnauthorizedAccessException("The exact resumed frame is missing.");
        var proposal = PluginFeatureContractV1.ReadProposal(frame.Yield.Request);
        var receipt = context.Child switch
        {
            WorkflowContinuationAccepted accepted => ProjectContinuationReceipt(accepted.Observation, proposal.ProposalSha256),
            WorkflowContinuationUnadmitted unadmitted => Unadmitted(proposal.IntentKey,
                proposal.ProposalSha256, "unadmitted", unadmitted.Code),
            _ => throw new InvalidDataException("The original child outcome is invalid.")
        };
        PluginFeatureContractV1.Validate(receipt);
        using var callback = EnterServiceCallback(source.PackageId, source.Version,
            source.Generation, source.InstanceToken, source.Lifetime);
        var input = new PluginFeatureCommandResumeV1(new(context.Original,
            new(scope.Run.Id, scope.MainId), scope.Turn), context.State.Clone(),
            PluginFeatureContractV1.ReadReceipt(PluginFeatureContractV1.Serialize(receipt)));
        scope.Original.ResumeInput = input;
        scope.Original.Started = true;
        var result = await inner.ResumeFeatureAsync(input, token).ConfigureAwait(false);
        var turn = FreezePluginTurn(result);
        scope.Record(turn);
        return turn;
    }

    private static WorkflowCommandTurn FreezePluginTurn(PluginFeatureCommandStepV1 step) => step switch
    {
        PluginFeatureCompletedV1 completed => new WorkflowCommandCompleted(completed.Result with
            { Data = completed.Result.Data?.Clone() }),
        PluginFeatureYieldV1 yielded when yielded.ResumeMaximumMilliseconds > 0 &&
            yielded.RecoveryMaximumMilliseconds >= 0 &&
            PluginFeatureContractV1.CanonicalBytes(yielded.State).Length <= 16 * 1024 =>
            new WorkflowCommandYield(ContinuationKind, ContinuationVersion,
                PluginFeatureContractV1.Serialize(PluginFeatureContractV1.ReadProposal(
                    PluginFeatureContractV1.Serialize(yielded.Proposal))), yielded.State.Clone(),
                yielded.ResumeMaximumMilliseconds, yielded.RecoveryMaximumMilliseconds),
        _ => throw new InvalidDataException("The returned command phase is invalid or exceeds its bound.")
    };

    private const string ContinuationTaskShape = "owned-continuation-task-operation/1";
    private sealed record FeatureCommandProvenance(string Id, int Version, string PackageVersion,
        string Generation, string RunId, string EffectId, int Turn, string OriginalBindingSha256);

    private static bool IsContinuationProvenance(JsonElement? data) =>
        data is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty("sourceCommand", out var source) && source.ValueKind == JsonValueKind.Object;

    private static void ValidateCommandProvenance(FeatureProvenance value)
    {
        var source = value.SourceCommand ?? throw new InvalidDataException("Original command source is unavailable.");
        if (!source.Id.StartsWith(value.ConsumerId + ":", StringComparison.Ordinal) ||
            source.Id.Length > 256 || source.Version < 1 || source.Turn < 1 ||
            source.RunId is not { Length: > 0 and <= 160 } ||
            source.EffectId is not { Length: > 0 and <= 160 } ||
            source.Generation is not { Length: > 0 and <= 160 } ||
            source.PackageVersion is not { Length: > 0 and <= 128 } ||
            new[] { source.Id, source.RunId, source.EffectId, source.Generation, source.PackageVersion }.Any(text => text.Any(char.IsControl)) ||
            !IsSha256(source.OriginalBindingSha256))
            throw new InvalidDataException("The retained original command source is invalid.");
    }

    private static FeatureProvenance ReadContinuationProvenance(JsonElement data)
    {
        var value = data.Deserialize<FeatureProvenance>(ProvenanceJson) ??
            throw new InvalidDataException("The original continuation provenance is unavailable.");
        ValidateCommandProvenance(value);
        if (value.SchemaVersion != 1 || value.TargetKind != "workflow-command" ||
            PluginFeatureContractV1.ComputeSchemaSha256(value.OutputSchema) != value.Operation.OutputSchemaSha256 ||
            value.ProviderRuntime is not ("service" or "host"))
            throw new InvalidDataException("The original continuation operation/schema binding is invalid.");
        if (value.ProviderRuntime == "host" &&
            (value.ProviderId != WorkerWorkflowEffects.ModuleId ||
             value.TargetId != WorkerWorkflowEffects.TaskWorkflowCommand || value.TargetVersion != 1 ||
             value.Operation != CerebralTaskWorkflowOperationContract.Operation ||
             value.HostOperation is not { ExecutionShape: ContinuationTaskShape } mapping ||
             !IsSha256(mapping.NativeInputSchemaSha256) || !IsSha256(mapping.NativeOutputSchemaSha256)))
            throw new InvalidDataException("The original continuation host mapping is invalid.");
        return value;
    }

    private static PluginFeatureReceiptV1 ProjectContinuationReceipt(WorkflowHostCommandObservation original,
        string clientDigest)
    {
        var provenance = ReadContinuationProvenance(original.Receipt.HostProvenance ??
            throw new InvalidDataException("The original continuation provenance is unavailable."));
        return ProjectBoundReceipt(original, clientDigest, provenance, provenance.ProviderRuntime == "host");
    }

    private PluginFeatureReceiptV1 ProjectScopedFeatureReceipt(WorkflowHostCommandObservation original,
        string clientDigest) => IsContinuationProvenance(original.Receipt.HostProvenance)
            ? ProjectContinuationReceipt(original, clientDigest) : ProjectFeatureReceipt(original, clientDigest);

    private (WorkflowRun Target, WorkflowRun Source, WorkflowCommandFrame Frame)?
        ParentContinuation(WorkflowSubmission submission)
    {
        // This added ceiling is an execution hook, not a new Store probe in ordinary
        // owner admission/StateStore transactions. Pre-dispatch continuation admission
        // separately validates both saved/current scopes outside both databases.
        var actual = WorkerPluginFeatureDispatch.Current;
        if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
            actual.Context.RunId != submission.RequestId) return null;
        var target = host.Store.TryGet(submission.RequestId);
        if (target?.PendingContinuationTarget is not { Route: WorkflowContinuationRoute.ParentHost } pending) return null;
        if (!JsonElement.DeepEquals(CerebralJson.Element(target.Submission), CerebralJson.Element(submission)))
            throw new UnauthorizedAccessException("The actual continuation target submission changed.");
        var source = host.Store.Get(pending.Source.RunId);
        var frame = source.ContinuationFrames?.SingleOrDefault(value => value.Id == pending.Source.FrameId &&
            value.Invocation.Effect.Id == pending.Source.EffectId && value.Turn == pending.Source.Turn &&
            value.YieldSha256 == pending.Source.YieldSha256) ??
            throw new UnauthorizedAccessException("The original source continuation frame is unavailable.");
        var entry = target.HostCommands?.SingleOrDefault(value => value.RequestId == pending.RequestId &&
            value.EffectId == pending.EffectId && value.DependentSource == pending.Source);
        if (source.Submission.ParentRunId != target.Id || frame.TargetRunId != target.Id ||
            frame.Child is not { } child || child.RunId != target.Id ||
            child.RequestId != pending.RequestId || child.EffectId != pending.EffectId ||
            entry is null || child.IntentSha256 != entry.IntentSha256 ||
            target.Effect?.Id != pending.EffectId || source.CancelRequested || target.CancelRequested ||
            pending.CancellationRequested || entry.CancellationRequested ||
            !ConversationRolePolicy.IsCoordinator(target.Submission) ||
            host.OwnedContexts.Owner(source.Submission.ConversationId) is not { Role: "worker" } ||
            source.PendingContinuationTarget?.Route == WorkflowContinuationRoute.ParentHost)
            throw new UnauthorizedAccessException("The exact Coordinator/worker continuation linkage changed.");
        _ = RequireDefinitionMain(source, newAdmission: true);
        return (target, source, frame);
    }

    internal AgentProfile NarrowContinuationPolicy(WorkflowSubmission submission, AgentProfile effective,
        bool forNewInstance)
    {
        var linked = ParentContinuation(submission);
        if (linked is null) return effective;
        var (target, source, _) = linked.Value;
        var sourceSnapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
        // Source is a genuine worker and can never be a ParentHost target. This calls only
        // the existing Main narrowing plus SameRun branch; no C-to-W-to-C policy recursion.
        var sourceProfile = host.NarrowOwnedExecutionPolicy(source.Submission,
            forNewInstance ? WorkerExecutionSnapshot.NewInstanceProfile(state, sourceSnapshot, source.Submission.ProfileId) :
                WorkerExecutionSnapshot.EffectiveProfile(state, sourceSnapshot, source.Submission.ProfileId), forNewInstance);
        RequireContinuationCortexCeiling(source, target);
        return WorkerWorkflows.IntersectCoordinationPolicy(effective, sourceProfile);
    }

    internal ScopedPathAccessScope? NarrowContinuationPathScope(WorkflowSubmission submission,
        ScopedPathAccessScope? current, AgentProfile targetProfile, bool fullAccess)
    {
        var linked = ParentContinuation(submission);
        if (linked is null) return current;
        var source = linked.Value.Source;
        var snapshot = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
        var profile = host.NarrowOwnedExecutionPolicy(source.Submission,
            WorkerExecutionSnapshot.EffectiveProfile(state, snapshot, source.Submission.ProfileId));
        var scope = ConversationPathAuthority.Resolve(state, host.Store, source.Submission, snapshot, fullAccess) ??
            ConversationPathGrants.ProfileScope(profile);
        return ConversationPathAuthority.Intersect(current ?? ConversationPathGrants.ProfileScope(targetProfile), scope);
    }

    private void RequireContinuationCortexCeiling(WorkflowRun source, WorkflowRun target,
        CerebralTaskWorkflowRequest? capturedRequest = null)
    {
        var worker = WorkerExecutionSnapshot.Read(source.Submission.SettingsSnapshot);
        var coordinator = WorkerExecutionSnapshot.Read(target.Submission.SettingsSnapshot);
        var routing = WorkerExecutionSnapshot.RoutingFingerprint(configuration.Get());
        var sourceScope = WorkflowReferenceRouting.EffectiveCortexScope(state, configuration, worker, source.Submission.ProjectId);
        var targetScope = WorkflowReferenceRouting.EffectiveCortexScope(state, configuration, coordinator, target.Submission.ProjectId);
        if (worker.RoutingFingerprint != routing || coordinator.RoutingFingerprint != routing ||
            sourceScope is null || targetScope is not { WriteNamespace: not null, ProviderFingerprint: not null } ||
            sourceScope.ServerId != targetScope.ServerId || sourceScope.ProviderFingerprint != targetScope.ProviderFingerprint ||
            targetScope.ProviderFingerprint == "unavailable" || sourceScope.ProjectId != targetScope.ProjectId ||
            source.Submission.ProjectId != target.Submission.ProjectId)
            throw new UnauthorizedAccessException("The source and actual Coordinator provider/routing scope differ.");
        var request = capturedRequest ?? target.Effect?.Arguments.Deserialize<CerebralTaskWorkflowRequest>(ProvenanceJson) ??
            throw new UnauthorizedAccessException("The selected actual task operation is unavailable.");
        var selectedNamespace = request.Task?.Namespace ?? targetScope.WriteNamespace;
        if (!sourceScope.ReadNamespaces.Contains(selectedNamespace, StringComparer.Ordinal) ||
            !targetScope.ReadNamespaces.Contains(selectedNamespace, StringComparer.Ordinal) ||
            request.Action == "create" && sourceScope.WriteNamespace != selectedNamespace)
            throw new UnauthorizedAccessException("The selected namespace is outside the source worker's task scope.");
        var current = configuration.Get();
        if (!current.CortexNamespaces.Contains(selectedNamespace, StringComparer.Ordinal) ||
            request.Action == "create" && !current.CortexWriteNamespaces.Contains(selectedNamespace, StringComparer.Ordinal))
            throw new UnauthorizedAccessException("The selected namespace consent is no longer available.");
        var profile = host.NarrowOwnedExecutionPolicy(source.Submission,
            WorkerExecutionSnapshot.EffectiveProfile(state, worker, source.Submission.ProfileId));
        foreach (var tool in new[] { "cortex_task", "cortex_read" })
        {
            var name = "mcp." + targetScope.ServerId + "." + tool;
            var sourceTool = worker.Tools.SingleOrDefault(value => value.Name == name);
            var targetTool = coordinator.Tools.SingleOrDefault(value => value.Name == name);
            if (sourceTool is null || targetTool is null || !WorkerExecutionSnapshot.AllowsTool(profile, name) ||
                !profile.Capabilities.Contains(sourceTool.Capability, StringComparer.Ordinal) ||
                !JsonElement.DeepEquals(sourceTool.InputSchema, targetTool.InputSchema))
                throw new UnauthorizedAccessException("The exact task provider schema/tool ceiling is outside the worker scope.");
        }
        if (request.Action == "create" && !profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal))
            throw new UnauthorizedAccessException("The worker has no admitted task mutation capability.");
        RequireDirectNativeTaskTransport(source);
        RequireDirectNativeTaskTransport(target);
    }

    private sealed class ContinuationTicket(WorkerPluginFeatureCommand sourceCommand,
        WorkerPluginFeatureProvider? provider, WorkflowRun source, WorkflowRun target,
        WorkflowCommandYield yielded, int turn, string yieldSha256,
        WorkflowContinuationAdmission admission, IWorkflowCommandHandler targetHandler,
        CommandTurnScope? sourceScope, string? heldFrameId, IDisposable sourceLease,
        IDisposable? providerLease, Action release)
    {
        internal WorkerPluginFeatureCommand SourceCommand { get; } = sourceCommand;
        internal WorkerPluginFeatureProvider? Provider { get; } = provider;
        internal WorkflowRun Source { get; } = source;
        internal WorkflowRun Target { get; } = target;
        internal WorkflowCommandYield Yield { get; } = yielded;
        internal int Turn { get; } = turn;
        internal string YieldSha256 { get; } = yieldSha256;
        internal WorkflowContinuationAdmission Admission { get; } = admission;
        internal IWorkflowCommandHandler TargetHandler { get; } = targetHandler;
        internal CommandTurnScope? SourceScope { get; } = sourceScope;
        internal string? HeldFrameId { get; } = heldFrameId;
        internal string SourceSubmissionHash { get; } = Hash(CerebralJson.Element(source.Submission));
        internal string TargetSubmissionHash { get; } = Hash(CerebralJson.Element(target.Submission));
        private IDisposable? sourceLifetime = sourceLease, providerLifetime = providerLease;
        private Action? capacity = release;
        private int started, cleanupUncertain;
        internal bool Started => Volatile.Read(ref started) != 0;
        internal void MarkStarted() => Interlocked.Exchange(ref started, 1);
        internal bool IsCurrent => SourceCommand.Lifetime.IsCurrent &&
            (Provider?.Lifetime.IsCurrent ?? true) && Volatile.Read(ref cleanupUncertain) == 0 &&
            Volatile.Read(ref sourceLifetime) is not null;
        internal bool TryRelease()
        {
            try
            {
                Interlocked.Exchange(ref providerLifetime, null)?.Dispose();
                Interlocked.Exchange(ref sourceLifetime, null)?.Dispose();
                Interlocked.Exchange(ref capacity, null)?.Invoke();
                return true;
            }
            catch (Exception error) when (Ordinary(error))
            { Volatile.Write(ref cleanupUncertain, 1); return false; }
        }
    }

    private sealed record OriginalReadGrant(string RunId, string RequestId, string EffectId,
        string IntentSha256, string OriginScope, string Origin, string ConsumerId, string MainId,
        JsonElement? Provenance = null, PluginFeatureAdmissionV1? PublicAdmission = null,
        string ConsumerRuntime = "service");

    // This scope borrows a counted lifetime from an already entered original ticket.
    // It is deliberately separate from commandTurn: a receipt read cannot mint a turn.
    private sealed class OriginalReconciliationReadScope(WorkerPluginFeatureAdmission owner,
        string runId, Func<bool> stillHeld, IReadOnlyList<OriginalReadGrant> grants,
        OriginalReconciliationReadScope? previous) : IDisposable
    {
        internal string Id { get; } = Guid.NewGuid().ToString("N");
        private readonly List<IDisposable> leases = [];
        private int active = 1;
        internal void Borrow(WorkerPluginFeatureLifetime lifetime) => leases.Add(lifetime.Acquire());
        private void RequireActive()
        {
            if (Volatile.Read(ref active) == 0 ||
                !ReferenceEquals(owner.originalReadScope.Value, this) || !stillHeld())
                throw new UnauthorizedAccessException("The exact original receipt read scope is closed or changed.");
        }
        internal void RequireLookup(string scope)
        {
            RequireActive();
            if (!grants.Any(grant => grant.OriginScope == scope))
                throw new UnauthorizedAccessException("The lookup is outside this original held receipt scope.");
        }
        internal void RequireRead(WorkflowRun run, string origin)
        {
            RequireActive();
            var candidates = grants.Where(grant => grant.RunId == run.Id && grant.Origin == origin).ToArray();
            if (candidates.Length == 0)
                throw new UnauthorizedAccessException("This run is outside the original held receipt scope.");
            foreach (var grant in candidates)
            {
                var entry = run.HostCommands?.SingleOrDefault(value =>
                    value.RequestId == grant.RequestId && value.EffectId == grant.EffectId);
                if (entry is null || entry.IntentSha256 != grant.IntentSha256 ||
                    entry.OriginScope != grant.OriginScope || entry.Origin != grant.Origin ||
                    entry.HostProvenance is not { } data)
                    throw new UnauthorizedAccessException("The exact original receipt identity changed.");
                if (grant.Provenance is { } frozen && !JsonElement.DeepEquals(data, frozen))
                    throw new UnauthorizedAccessException("The original held receipt provenance changed.");
                var provenance = IsContinuationProvenance(data)
                    ? ReadContinuationProvenance(data) : ReadProvenance(data);
                if (provenance.ConsumerRuntime != grant.ConsumerRuntime ||
                    provenance.ConsumerId != grant.ConsumerId || provenance.MainConversationId != grant.MainId ||
                    grant.PublicAdmission is { } saved &&
                    (saved.RunId != run.Id || saved.RequestId != entry.RequestId ||
                     saved.EffectId != entry.EffectId || saved.AdmissionSha256 != entry.IntentSha256 ||
                     saved.ProviderRuntime != provenance.ProviderRuntime || saved.ProviderId != provenance.ProviderId ||
                     saved.ProviderVersion != provenance.ProviderVersion ||
                     saved.ProviderGeneration != provenance.ProviderGeneration || saved.Operation != provenance.Operation))
                    throw new UnauthorizedAccessException("The original receipt consumer, Main or provider binding changed.");
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref active, 0) == 0) return;
            if (ReferenceEquals(owner.originalReadScope.Value, this)) owner.originalReadScope.Value = previous;
            var released = true;
            for (var index = leases.Count - 1; index >= 0; index--)
                try { leases[index].Dispose(); }
                catch (Exception error) when (Ordinary(error)) { released = false; }
            if (released)
            {
                leases.Clear();
                owner.originalReadCapacity.Release();
            }
            else
            {
                // Do not credit an uncertain physical release or relabel a committed outcome.
                owner.uncertainOriginalReads.TryAdd(Id, this);
                owner.host.ReportContinuationDiagnostic(runId, "original-read-scope-release-unconfirmed");
            }
        }
    }

    private IDisposable OpenOriginalReadScope(string runId, Func<bool> stillHeld,
        IReadOnlyList<OriginalReadGrant> grants, params WorkerPluginFeatureLifetime[] lifetimes)
    {
        if (!stillHeld())
            throw new WorkflowConflictException("The still-held original receipt instance is unavailable.");
        if (!originalReadCapacity.Wait(0))
            throw new WorkflowConflictException("The bounded original receipt read capacity is occupied.");
        var scope = new OriginalReconciliationReadScope(this, runId, stillHeld, grants, originalReadScope.Value);
        try
        {
            // These are the exact ticket's existing lifetime objects, not a provider lookup.
            foreach (var lifetime in lifetimes.Distinct()) scope.Borrow(lifetime);
            if (!stillHeld())
                throw new WorkflowConflictException("The original receipt ticket changed during read-scope acquisition.");
            originalReadScope.Value = scope;
            return scope;
        }
        catch { scope.Dispose(); throw; }
    }

    private bool HasOriginalReadLookup(string originScope)
    {
        if (originalReadScope.Value is not { } scope) return false;
        scope.RequireLookup(originScope);
        return true;
    }

    private bool HasOriginalReadScope(WorkflowRun run, string origin)
    {
        if (originalReadScope.Value is not { } scope) return false;
        scope.RequireRead(run, origin);
        return true;
    }

    private static void RequireOriginalReadAttachment(WorkflowRun source, WorkflowInvocationBinding invocation)
    {
        var attachment = invocation.Attachment;
        var effectId = invocation.Effect.Id;
        if (invocation.Receipt is { } receipt &&
            (receipt.RunId != source.Id || receipt.EffectId != effectId ||
             source.HostCommands?.Any(entry => entry.RequestId == receipt.RequestId &&
                entry.EffectId == effectId && entry.IntentSha256 == receipt.IntentSha256) != true))
            throw new WorkflowConflictException("The original invocation receipt is not this same effect.");
        bool SameMarker<T>(T original, T current) =>
            JsonElement.DeepEquals(CerebralJson.Element(original), CerebralJson.Element(current));
        var matches = attachment.Kind switch
        {
            WorkflowInvocationKind.Ordinary => attachment.Prepared is null &&
                attachment.Waiting is null && attachment.Target is null,
            WorkflowInvocationKind.PreparedFeature => attachment.Prepared is { } prepared &&
                source.PendingPreparedCommand is { } current && prepared.EffectId == effectId &&
                invocation.Receipt?.RequestId == prepared.RequestId && attachment.Waiting is null &&
                attachment.Target is null && SameMarker(prepared with { CancellationRequested = false },
                    current with { CancellationRequested = false }),
            WorkflowInvocationKind.WaitingHost => attachment.Waiting is { } waiting &&
                source.PendingHostCommand is { } current && waiting.EffectId == effectId &&
                invocation.Receipt?.RequestId == waiting.RequestId && attachment.Prepared is null &&
                attachment.Target is null && SameMarker(waiting with { CancellationRequested = false },
                    current with { CancellationRequested = false }),
            WorkflowInvocationKind.InitialHost => source.Submission.InitialHostOperation is { } initial &&
                initial.EffectId == effectId && invocation.Receipt?.RequestId == initial.HostRequestId &&
                attachment.Prepared is null && attachment.Waiting is null && attachment.Target is null,
            WorkflowInvocationKind.ContinuationTarget => attachment.Target is { } target &&
                source.PendingContinuationTarget is { } current && target.EffectId == effectId &&
                invocation.Receipt?.RequestId == target.RequestId && attachment.Prepared is null &&
                attachment.Waiting is null && SameMarker(target with { CancellationRequested = false },
                    current with { CancellationRequested = false }),
            _ => false
        };
        if (!matches) throw new WorkflowConflictException("The exact original invocation attachment is unavailable.");
    }

    IDisposable IWorkflowCommandContinuationHost.BeginOriginalSourceReconciliation(
        WorkflowRun source, WorkflowCommandFrame? originalFrame,
        IWorkflowCommandHandler actualFrozenHandler) => state.WithTransactionFreeGate(() =>
    {
        var ticket = FindHeldOriginalPhaseTicket(source, originalFrame, actualFrozenHandler);
        var effect = source.Effect ??
            throw new WorkflowConflictException("The original source effect is missing.");
        var grants = new List<OriginalReadGrant>();
        var lifetimes = new List<WorkerPluginFeatureLifetime> { ticket.Source.Lifetime };
        PreparedFeatureTicket? serial = null;
        InitialServiceFeatureTicket? initialService = null;
        var input = ticket.ResumePhase ? ticket.ResumeInput?.Invocation : ticket.StartInput;
        if (input is null || input.ExpectedChat.Generation != source.Id ||
            input.Command.EffectId != effect.Id || input.Turn != ticket.Turn)
            throw new WorkflowConflictException("The original phase invocation data is unavailable.");
        if (originalFrame is not null)
        {
            var retained = source.ContinuationFrames?.SingleOrDefault(frame => frame.Id == originalFrame.Id);
            var saved = ticket.ResumeInput ??
                throw new WorkflowConflictException("The original Resume input is missing.");
            var captured = ticket.Original.ContinuationFrames?.SingleOrDefault(frame => frame.Id == originalFrame.Id);
            if (captured is null ||
                !JsonElement.DeepEquals(CerebralJson.Element(captured.Invocation), CerebralJson.Element(originalFrame.Invocation)) ||
                !JsonElement.DeepEquals(CerebralJson.Element(captured.Yield), CerebralJson.Element(originalFrame.Yield)))
                throw new WorkflowConflictException("The captured original invocation attachment changed.");
            RequireOriginalReadAttachment(source, originalFrame.Invocation);
            if (retained is null ||
                !JsonElement.DeepEquals(CerebralJson.Element(retained), CerebralJson.Element(originalFrame)) ||
                !JsonElement.DeepEquals(saved.State, originalFrame.Yield.State))
                throw new WorkflowConflictException("The exact original Resume frame changed.");
            var proposal = ReadContinuationProposal(originalFrame.Yield);
            if (saved.Child.IntentKey != proposal.IntentKey || saved.Child.ProposalSha256 != proposal.ProposalSha256)
                throw new WorkflowConflictException("The original Resume proposal changed.");
            if (originalFrame.Child is { } child)
            {
                var identity = originalFrame.Identity ??
                    throw new WorkflowConflictException("The accepted original child has no source identity.");
                var admission = saved.Child.Admission ??
                    throw new WorkflowConflictException("The original Resume child admission is missing.");
                if (admission.RunId != child.RunId || admission.RequestId != child.RequestId ||
                    admission.EffectId != child.EffectId || admission.AdmissionSha256 != child.IntentSha256 ||
                    identity.IntentKey != saved.Child.IntentKey || identity.ClientIntentSha256 != saved.Child.ProposalSha256)
                    throw new WorkflowConflictException("The original Resume child reference changed.");
                grants.Add(new(child.RunId, child.RequestId, child.EffectId, child.IntentSha256,
                    identity.OriginScope, identity.Origin, ticket.Source.PackageId,
                    input.ExpectedChat.ConversationId, PublicAdmission: admission));
            }
            else if (originalFrame.UnadmittedCode is null || saved.Child.Status != "unadmitted" ||
                saved.Child.Admission is not null)
                throw new WorkflowConflictException("The original unadmitted Resume outcome changed.");
        }
        // A serial-root provider is not the serial consumer. Its own receipt is readable
        // only with the separate still-held original consumer/provider admission ticket.
        if (!ticket.ResumePhase && source.PendingPreparedCommand is { } pending && pending.EffectId == effect.Id)
        {
            if (!preparedFeatures.TryGetValue(pending.AdmissionStamp, out serial) ||
                !serial.IsCurrent || !serial.ProviderStarted ||
                !ReferenceEquals(serial.Provider.InstanceToken, ticket.Source.InstanceToken) ||
                serial.Request.CommandId != effect.CommandId ||
                serial.Request.CommandVersion != effect.CommandVersion ||
                serial.Source.Id != source.Id ||
                !JsonElement.DeepEquals(serial.Request.Arguments, effect.Arguments))
                throw new WorkflowConflictException("The original serial consumer/provider ticket is unavailable.");
            var entry = source.HostCommands?.SingleOrDefault(value => value.RequestId == pending.RequestId &&
                value.EffectId == pending.EffectId && value.OriginScope == serial.Request.OriginScope &&
                value.Origin == serial.Request.Origin && value.SourceDecisionSha256 == serial.DecisionHash) ??
                throw new WorkflowConflictException("The exact original serial receipt is missing.");
            var provenance = ReadProvenance(serial.Request.HostProvenance);
            grants.Add(new(source.Id, entry.RequestId, entry.EffectId, entry.IntentSha256,
                entry.OriginScope, entry.Origin, serial.Consumer.PackageId, provenance.MainConversationId,
                serial.Request.HostProvenance?.Clone()));
            lifetimes.Add(serial.Consumer.Lifetime);
            lifetimes.Add(serial.Provider.Lifetime);
        }
        if (!ticket.ResumePhase && IsInitialServiceCoordinatorSource(source) &&
            source.Submission.InitialHostOperation?.EffectId == effect.Id)
            initialService = AddInitialServiceOriginalReadGrant(source, effect, ticket, grants, lifetimes);
        bool StillHeld() => ticket.IsActive &&
            originalCommands.TryGetValue(ticket.Stamp, out var held) && ReferenceEquals(held, ticket) &&
            (serial is null || serial.IsCurrent &&
                preparedFeatures.TryGetValue(serial.Stamp, out var original) && ReferenceEquals(original, serial)) &&
            (initialService is null || initialService.IsHeld && initialService.ProviderStarted &&
                initialServiceFeatures.TryGetValue(PluginFeatureInitialOperationIdentity.MainRunId(initialService.Proposal),
                    out var savedInitial) && ReferenceEquals(initialService, savedInitial));
        return OpenOriginalReadScope(source.Id, StillHeld, grants, lifetimes.ToArray());
    });

    IDisposable IWorkflowCommandContinuationHost.BeginOriginalTargetReconciliation(
        WorkflowRun source, WorkflowRun target, WorkflowCommandFrame frame,
        IWorkflowCommandHandler actualFrozenTargetHandler) => state.WithTransactionFreeGate(() =>
    {
        var original = RequireContinuationTarget(source, target, frame);
        var ticket = original.Ticket;
        if (!ticket.IsCurrent || !ticket.Started || target.Effect?.State != WorkflowEffectState.Unknown ||
            !ReferenceEquals(actualFrozenTargetHandler, ticket.TargetHandler))
            throw new WorkflowConflictException("The still-held original target handler is unavailable.");
        var pending = target.PendingContinuationTarget ??
            throw new WorkflowConflictException("The original target marker is missing.");
        var entry = target.HostCommands?.SingleOrDefault(value => value.RequestId == pending.RequestId &&
            value.EffectId == pending.EffectId && value.DependentSource == pending.Source) ??
            throw new WorkflowConflictException("The exact original target entry is missing.");
        var provenance = ReadContinuationProvenance(ticket.Admission.Target.HostProvenance ??
            throw new WorkflowConflictException("The original target provenance is missing."));
        var grant = new OriginalReadGrant(target.Id, entry.RequestId, entry.EffectId, entry.IntentSha256,
            ticket.Admission.Target.OriginScope, ticket.Admission.Target.Origin,
            ticket.SourceCommand.PackageId, provenance.MainConversationId,
            ticket.Admission.Target.HostProvenance?.Clone());
        bool StillHeld() => ticket.IsCurrent && ticket.Started &&
            continuationAdmissions.TryGetValue(ticket.Admission.Stamp, out var held) && ReferenceEquals(held, ticket);
        var lifetimes = ticket.Provider is { } provider
            ? new[] { ticket.SourceCommand.Lifetime, provider.Lifetime }
            : new[] { ticket.SourceCommand.Lifetime };
        return OpenOriginalReadScope(target.Id, StillHeld, [grant], lifetimes);
    });

    private WorkerPluginFeatureCallerIdentity CommandCaller(WorkerPluginFeatureCommand source,
        WorkflowRun run, string main)
    {
        var installation = state.Get<HostSettings>("settings", "host")?.InstallationId;
        if (string.IsNullOrWhiteSpace(installation))
            throw new WorkflowCommandPreparationUnavailableException("The original Worker installation identity is unavailable.");
        return new("service", source.PackageId, source.Version, source.Generation,
            FeatureOriginScope(installation, source.PackageId, main), main, run.Id, installation);
    }

    private static PluginFeatureProposalV1 ReadContinuationProposal(WorkflowCommandYield yielded)
    {
        if (yielded.PreparationKind != ContinuationKind || yielded.PreparationVersion != ContinuationVersion)
            throw new NotSupportedException("The requested command preparation kind is unsupported.");
        return PluginFeatureContractV1.ReadProposal(yielded.Request);
    }

    WorkflowCommandPreparationIdentity IWorkflowCommandContinuationHost.ValidateOriginal(WorkflowRun source,
        WorkflowCommandDescriptor descriptor, WorkflowCommandYield frozenYield, int turn)
    {
        var scope = commandTurn.Value ?? throw new UnauthorizedAccessException("No actual command emission is active.");
        scope.RequireEmission(source, descriptor, frozenYield);
        if (scope.Turn != turn) throw new UnauthorizedAccessException("The original command turn changed.");
        var proposal = ReadContinuationProposal(frozenYield);
        if (proposal.ExpectedChat.Generation != source.Id || proposal.ExpectedChat.ConversationId != scope.MainId ||
            !scope.Source.Requirements.Any(requirement => requirement == proposal.Requirement))
            throw new UnauthorizedAccessException("The canonical proposal differs from the actual source declaration/chat.");
        var caller = CommandCaller(scope.Source, source, scope.MainId);
        return new(caller.OriginScope, proposal.IntentKey, proposal.ProposalSha256, CallerOrigin(caller));
    }

    ValueTask<WorkflowContinuationAdmission> IWorkflowCommandContinuationHost.PrepareAsync(WorkflowRun source,
        WorkflowCommandDescriptor descriptor, WorkflowCommandYield frozenYield,
        WorkflowCommandPreparationIdentity identity, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = commandTurn.Value ?? throw new UnauthorizedAccessException("No actual yielded command is active.");
        scope.RequireEmission(source, descriptor, frozenYield);
        if (((IWorkflowCommandContinuationHost)this).ValidateOriginal(source, descriptor, frozenYield, scope.Turn) != identity)
            throw new UnauthorizedAccessException("The original continuation identity changed.");
        scope.BeginPreparation();
        var sha = WorkflowCommandContinuationContract.ComputeYieldSha256(source, descriptor, frozenYield, scope.Turn);
        var admission = PrepareContinuation(source, scope.Source, frozenYield, identity,
            scope.Turn, sha, scope, null, token);
        scope.Admission = continuationAdmissions[admission.Stamp];
        return ValueTask.FromResult(admission);
    }

    ValueTask<WorkflowContinuationAdmission> IWorkflowCommandContinuationHost.PrepareQueuedParentAsync(
        WorkflowRun source, WorkflowRun parent, WorkflowCommandFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var retained = source.ContinuationFrames?.SingleOrDefault(value => value.Id == frame.Id);
        if (retained is null || !JsonElement.DeepEquals(CerebralJson.Element(retained), CerebralJson.Element(frame)) ||
            frame.Phase != WorkflowCommandFramePhase.HeldForParent || frame.Child is not null ||
            frame.Route != WorkflowContinuationRoute.ParentHost || frame.TargetRunId != parent.Id ||
            source.Submission.ParentRunId != parent.Id || source.Effect?.Id != frame.Invocation.Effect.Id)
            throw new UnauthorizedAccessException("The exact unadmitted parent waiter changed.");
        var handler = host.Registry.GetCommand(frame.Invocation.Effect.CommandId, frame.Invocation.Effect.CommandVersion);
        RequireActualCommand(source, handler, handler.Descriptor, out var consumer);
        RequireOriginalCommandBinding(source, consumer, frame.Invocation.OriginalBinding);
        var proposal = ReadContinuationProposal(frame.Yield);
        var caller = CommandCaller(consumer, source, RequireDefinitionMain(source, true));
        var identity = new WorkflowCommandPreparationIdentity(caller.OriginScope,
            proposal.IntentKey, proposal.ProposalSha256, CallerOrigin(caller));
        if (frame.Identity != identity || proposal.ExpectedChat.Generation != source.Id ||
            proposal.ExpectedChat.ConversationId != caller.ConversationId ||
            !consumer.Requirements.Any(requirement => requirement == proposal.Requirement))
            throw new UnauthorizedAccessException("The retained waiter no longer matches its original source.");
        return ValueTask.FromResult(PrepareContinuation(source, consumer, frame.Yield, identity,
            frame.Turn, frame.YieldSha256, null, frame.Id, token));
    }

    private WorkflowContinuationAdmission PrepareContinuation(WorkflowRun source,
        WorkerPluginFeatureCommand consumer, WorkflowCommandYield yielded,
        WorkflowCommandPreparationIdentity identity, int turn, string yieldSha,
        CommandTurnScope? liveScope, string? heldFrameId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        plugins!.RequireContinuationCommandCurrent(consumer);
        var main = RequireContinuationMain(source, consumer, newAdmission: true);
        var proposal = ReadContinuationProposal(yielded);
        WorkflowRun target;
        WorkflowContinuationRoute route;
        IWorkflowCommandHandler handler;
        WorkerPluginFeatureProvider? provider = null;
        FeatureProvenance provenance;
        JsonElement arguments;
        if (proposal.Requirement.ProviderRuntime == "service")
        {
            provider = plugins.FindFeatureProvider(proposal.Requirement, out _) ??
                throw new WorkflowCommandPreparationUnavailableException("The declared service feature is unavailable.");
            if (provider.Declaration.TargetKind != "workflow-command" ||
                !provider.Declaration.TargetId.StartsWith(provider.PackageId + ":", StringComparison.Ordinal))
                throw new NotSupportedException("Continuation service targets must own their registered command.");
            handler = host.Registry.GetCommand(provider.Declaration.TargetId, provider.Declaration.TargetVersion);
            if (PluginFeatureContractV1.ComputeSchemaSha256(handler.Descriptor.InputSchema) != proposal.Requirement.Operation.InputSchemaSha256 ||
                PluginFeatureContractV1.ComputeSchemaSha256(handler.Descriptor.OutputSchema) != proposal.Requirement.Operation.OutputSchemaSha256)
                throw new WorkflowCommandPreparationUnavailableException("The exact feature contract schema is unavailable.");
            WorkflowSchema.Validate(proposal.Arguments, handler.Descriptor.InputSchema);
            host.RequirePreparedFeatureCommandSource(source.Submission, source.Submission.DefinitionId,
                handler.Descriptor.Id, handler.Descriptor.RequiredCapabilities);
            target = source;
            route = WorkflowContinuationRoute.SameRun;
            arguments = proposal.Arguments.Clone();
            provenance = new(1, "service", provider.PackageId, provider.PackageVersion, provider.Generation,
                provider.Fingerprint, provider.Declaration.Operation, "workflow-command",
                handler.Descriptor.Id, handler.Descriptor.Version, provider.MappingSha256,
                handler.Descriptor.OutputSchema.Clone(), "service", consumer.PackageId, main);
        }
        else
        {
            var implemented = plugins.HostFeatureCatalog?.Find(proposal.Requirement, out _) ??
                throw new WorkflowCommandPreparationUnavailableException("The actual implemented host feature catalog is unavailable.");
            if (!CerebralTaskWorkflowOperationContract.IsTaskWorkflowOperation(proposal.Requirement))
                throw new NotSupportedException("This declared host operation is unsupported.");
            var input = CerebralTaskWorkflowOperationContract.ReadInput(proposal.Arguments);
            if (IsInitialServiceCoordinatorSource(source))
            {
                // The actual initial Coordinator already owns this command. Its native
                // host operation is a SameRun effect, never a fabricated worker/barrier.
                target = source;
                route = WorkflowContinuationRoute.SameRun;
                if (!ConversationRolePolicy.IsCoordinator(target.Submission) ||
                    host.TaskWorkflow?.SupportsControl(target.Submission) != true)
                    throw new UnauthorizedAccessException("The genuine initial service Coordinator is unavailable.");
            }
            else
            {
                target = host.TaskWorkflow?.Coordinator(source.Id) ??
                    throw new UnauthorizedAccessException("The actual parent Coordinator is unavailable.");
                if (target.Id != source.Submission.ParentRunId ||
                    !target.WaitingForRunIds.Contains(source.Id, StringComparer.Ordinal) ||
                    !ConversationRolePolicy.IsCoordinator(target.Submission) ||
                    host.TaskWorkflow.SupportsControl(target.Submission) != true)
                    throw new UnauthorizedAccessException("A genuine parent child barrier is required.");
                route = WorkflowContinuationRoute.ParentHost;
            }
            handler = host.Registry.GetCommand(implemented.Native.Id, implemented.Native.Version);
            if (!JsonElement.DeepEquals(CerebralJson.Element(handler.Descriptor), CerebralJson.Element(implemented.Native)))
                throw new UnauthorizedAccessException("The implemented host catalog/registry mapping changed.");
            var targetSnapshot = WorkerExecutionSnapshot.Read(target.Submission.SettingsSnapshot);
            var taskNamespace = WorkflowReferenceRouting.EffectiveCortexScope(state, configuration,
                targetSnapshot, target.Submission.ProjectId)?.WriteNamespace ??
                throw new UnauthorizedAccessException("The actual task namespace is unavailable.");
            var native = CerebralTaskWorkflowOperationContract.Expand(input,
                CerebralTaskWorkflowOperationContract.DomainRequestId(proposal), taskNamespace,
                target.Submission.ProjectId ?? throw new UnauthorizedAccessException("The actual task project is required."),
                target.Submission.ConversationId, CerebralTaskWorkflowOperationContract.NewTaskId(proposal));
            arguments = CerebralJson.Element(native);
            WorkflowSchema.Validate(arguments, handler.Descriptor.InputSchema);
            host.RequirePreparedFeatureCommandSource(source.Submission, source.Submission.DefinitionId,
                handler.Descriptor.Id, handler.Descriptor.RequiredCapabilities);
            host.RequirePreparedFeatureCommandSource(target.Submission, target.Submission.DefinitionId,
                handler.Descriptor.Id, handler.Descriptor.RequiredCapabilities);
            RequireContinuationCortexCeiling(source, target, native);
            provenance = new(1, "host", implemented.ModuleId, implemented.ModuleVersion,
                implemented.Generation, implemented.CodeSha256, implemented.Operation,
                "workflow-command", handler.Descriptor.Id, handler.Descriptor.Version, implemented.MappingSha256,
                CerebralTaskWorkflowOperationContract.OutputSchema.Clone(), "service", consumer.PackageId, main)
            {
                HostOperation = new(ContinuationTaskShape,
                    PluginFeatureContractV1.ComputeSchemaSha256(handler.Descriptor.InputSchema),
                    PluginFeatureContractV1.ComputeSchemaSha256(handler.Descriptor.OutputSchema))
            };
        }
        var originalBinding = source.Effect?.ContinuationBinding ??
            throw new UnauthorizedAccessException("The original durable source code binding is missing.");
        provenance = provenance with
        {
            SourceCommand = new(consumer.Descriptor.Id, consumer.Descriptor.Version,
                consumer.Version, consumer.Generation, source.Id, source.Effect!.Id, turn, Hash(originalBinding.Data))
        };
        var frozen = JsonSerializer.SerializeToElement(provenance, ProvenanceJson);
        if (JsonSerializer.SerializeToUtf8Bytes(provenance with
                { OutputSchema = JsonSerializer.SerializeToElement<object?>(null) }, ProvenanceJson).Length > 4096 ||
            JsonSerializer.SerializeToUtf8Bytes(frozen, ProvenanceJson).Length > WorkflowHostCommandContract.MaximumProvenanceBytes)
            throw new WorkflowCommandPreparationUnavailableException("The original feature metadata exceeds its bound.");
        var request = new WorkflowHostCommandRequest(identity.OriginScope, identity.IntentKey,
            identity.ClientIntentSha256, target.Id, target.Revision, identity.Origin,
            handler.Descriptor.Id, handler.Descriptor.Version, arguments.Clone()) { HostProvenance = frozen.Clone() };
        var admission = new WorkflowContinuationAdmission(route, request, Guid.NewGuid().ToString("N"));
        if (!admissionCapacity.Wait(0))
            throw new WorkflowCommandPreparationUnavailableException("Continuation admission capacity is occupied.");
        IDisposable? consumerLease = null, providerLease = null;
        try
        {
            consumerLease = consumer.Lifetime.Acquire();
            providerLease = provider is null ? null : plugins.AcquireFeatureProvider(provider);
            var ticket = new ContinuationTicket(consumer, provider, source, target, yielded,
                turn, yieldSha, admission, handler, liveScope, heldFrameId, consumerLease,
                providerLease, () => admissionCapacity.Release());
            if (!continuationAdmissions.TryAdd(admission.Stamp, ticket)) throw new InvalidOperationException("Duplicate continuation stamp.");
            return admission;
        }
        catch { providerLease?.Dispose(); consumerLease?.Dispose(); admissionCapacity.Release(); throw; }
    }

    bool IWorkflowCommandContinuationHost.MatchesAdmissionStamp(WorkflowRun source, WorkflowRun target,
        WorkflowContinuationAdmission admission, string yieldSha256)
    {
        if (!continuationAdmissions.TryGetValue(admission.Stamp, out var ticket)) return false;
        var pending = target.PendingContinuationTarget;
        if (pending?.AdmissionStamp == admission.Stamp &&
            admission.Target.ExpectedRunRevision != target.Revision) return false;
        // Dispatch checks the current revision in Store. The retained admission request
        // still identifies its original preaccept revision; only this accepted path
        // compares against that original value.
        var comparableRequest = pending?.AdmissionStamp == admission.Stamp
            ? admission.Target with { ExpectedRunRevision = ticket.Admission.Target.ExpectedRunRevision }
            : admission.Target;
        if (!ticket.IsCurrent ||
            source.Id != ticket.Source.Id || target.Id != ticket.Target.Id || source.CancelRequested || target.CancelRequested ||
            ticket.YieldSha256 != yieldSha256 || ticket.Admission.Route != admission.Route ||
            ticket.SourceSubmissionHash != Hash(CerebralJson.Element(source.Submission)) ||
            ticket.TargetSubmissionHash != Hash(CerebralJson.Element(target.Submission)) ||
            !JsonElement.DeepEquals(CerebralJson.Element(ticket.Admission.Target), CerebralJson.Element(comparableRequest)))
            return false;
        if (pending is not null && pending.AdmissionStamp == admission.Stamp)
            return pending.Source.RunId == source.Id && pending.Source.EffectId == ticket.Source.Effect?.Id &&
                pending.Source.YieldSha256 == yieldSha256 && !pending.CancellationRequested &&
                source.ContinuationFrames?.Any(frame => frame.Id == pending.Source.FrameId &&
                    frame.Turn == ticket.Turn && frame.YieldSha256 == yieldSha256 &&
                    frame.Child?.RunId == target.Id && frame.Child.EffectId == pending.EffectId) == true;
        if (source.Effect?.Id != ticket.Source.Effect?.Id ||
            target.Revision != admission.Target.ExpectedRunRevision) return false;
        return ticket.HeldFrameId is { } frameId
            ? source.ContinuationFrames?.Any(frame => frame.Id == frameId &&
                frame.Phase == WorkflowCommandFramePhase.HeldForParent && frame.Child is null &&
                frame.Turn == ticket.Turn && frame.YieldSha256 == yieldSha256) == true
            : ticket.SourceScope is { IsActive: true } scope && ReferenceEquals(commandTurn.Value, scope) &&
                source.Revision == ticket.Source.Revision;
    }

    private (WorkflowRun Source, WorkflowCommandFrame Frame, ContinuationTicket Ticket)
        RequireContinuationTarget(WorkflowRun target)
    {
        var pending = target.PendingContinuationTarget ??
            throw new UnauthorizedAccessException("The original continuation target marker is unavailable.");
        var source = pending.Source.RunId == target.Id ? target : host.Store.Get(pending.Source.RunId);
        var frame = source.ContinuationFrames?.SingleOrDefault(value => value.Id == pending.Source.FrameId &&
            value.Invocation.Effect.Id == pending.Source.EffectId && value.Turn == pending.Source.Turn &&
            value.YieldSha256 == pending.Source.YieldSha256) ??
            throw new UnauthorizedAccessException("The original suspended source frame is unavailable.");
        return RequireContinuationTarget(source, target, frame);
    }

    private (WorkflowRun Source, WorkflowCommandFrame Frame, ContinuationTicket Ticket)
        RequireContinuationTarget(WorkflowRun source, WorkflowRun target, WorkflowCommandFrame frame)
    {
        var pending = target.PendingContinuationTarget ??
            throw new UnauthorizedAccessException("The original continuation target marker is unavailable.");
        if (!continuationAdmissions.TryGetValue(pending.AdmissionStamp, out var ticket))
            throw new WorkflowCommandPreparationUnavailableException("The original live continuation target binding is unavailable.");
        var retained = source.ContinuationFrames?.SingleOrDefault(value => value.Id == pending.Source.FrameId);
        if (retained is null || frame.Id != pending.Source.FrameId ||
            frame.Invocation.Effect.Id != pending.Source.EffectId || frame.Turn != pending.Source.Turn ||
            frame.YieldSha256 != pending.Source.YieldSha256 ||
            !JsonElement.DeepEquals(CerebralJson.Element(retained), CerebralJson.Element(frame)))
            throw new UnauthorizedAccessException("The exact original suspended source frame changed.");
        var entry = target.HostCommands?.SingleOrDefault(value => value.RequestId == pending.RequestId &&
            value.EffectId == pending.EffectId && value.DependentSource == pending.Source);
        if (source.Id != ticket.Source.Id || target.Id != ticket.Target.Id ||
            frame.Child is not { } receipt || receipt.RunId != target.Id ||
            receipt.RequestId != pending.RequestId || receipt.EffectId != pending.EffectId ||
            entry is null || receipt.IntentSha256 != entry.IntentSha256 ||
            entry.IntentKey != ticket.Admission.Target.IntentKey ||
            entry.ClientIntentSha256 != ticket.Admission.Target.ClientIntentSha256 ||
            frame.YieldSha256 != ticket.YieldSha256 ||
            Hash(CerebralJson.Element(source.Submission)) != ticket.SourceSubmissionHash ||
            Hash(CerebralJson.Element(target.Submission)) != ticket.TargetSubmissionHash ||
            target.Effect?.Id != pending.EffectId ||
            !JsonElement.DeepEquals(target.Effect.Arguments, ticket.Admission.Target.Arguments) ||
            !JsonElement.DeepEquals(CerebralJson.Element(ticket.Yield), CerebralJson.Element(frame.Yield)))
            throw new UnauthorizedAccessException("The accepted original source/target receipt binding changed.");
        return (source, frame, ticket);
    }

    private void RequireContinuationTargetCurrent(WorkflowRun source, WorkflowRun target,
        WorkflowCommandFrame frame, ContinuationTicket ticket, bool reconciliation)
    {
        if (!ticket.IsCurrent || source.CancelRequested && !reconciliation ||
            target.CancelRequested && !reconciliation ||
            target.PendingContinuationTarget is not { } pending ||
            pending.CancellationRequested && !reconciliation ||
            !ReferenceEquals(host.Registry.GetCommand(ticket.TargetHandler.Descriptor.Id,
                ticket.TargetHandler.Descriptor.Version), ticket.TargetHandler))
            throw new UnauthorizedAccessException("The exact original continuation target is no longer current.");
        plugins!.RequireContinuationCommandCurrent(ticket.SourceCommand);
        var originalSource = source with { Effect = frame.Invocation.Effect };
        RequireOriginalCommandBinding(originalSource, ticket.SourceCommand, frame.Invocation.OriginalBinding);
        _ = RequireContinuationMain(originalSource, ticket.SourceCommand, newAdmission: !reconciliation);
        if (ticket.Provider is { } provider) plugins.RequireFeatureProviderCurrent(provider);
        host.RequirePreparedFeatureCommandSource(source.Submission, source.Submission.DefinitionId,
            ticket.TargetHandler.Descriptor.Id, ticket.TargetHandler.Descriptor.RequiredCapabilities);
        if (ticket.Admission.Route == WorkflowContinuationRoute.ParentHost)
        {
            if (source.Submission.ParentRunId != target.Id ||
                !target.WaitingForRunIds.Contains(source.Id, StringComparer.Ordinal) ||
                host.TaskWorkflow?.SupportsControl(target.Submission) != true)
                throw new UnauthorizedAccessException("The actual parent Coordinator barrier or role is unavailable.");
            host.RequirePreparedFeatureCommandSource(target.Submission, target.Submission.DefinitionId,
                ticket.TargetHandler.Descriptor.Id, ticket.TargetHandler.Descriptor.RequiredCapabilities);
            RequireContinuationCortexCeiling(source, target);
        }
        else if (ticket.Provider is null)
        {
            if (source.Id != target.Id || !IsInitialServiceCoordinatorSource(source) ||
                !ConversationRolePolicy.IsCoordinator(target.Submission) ||
                host.TaskWorkflow?.SupportsControl(target.Submission) != true)
                throw new UnauthorizedAccessException("A SameRun host task requires its genuine initial service Coordinator.");
            RequireContinuationCortexCeiling(source, target);
        }
        WorkflowSchema.Validate(target.Effect!.Arguments, ticket.TargetHandler.Descriptor.InputSchema);
    }

    ValueTask IWorkflowCommandContinuationHost.RequireCurrentDispatchAsync(WorkflowRun source,
        WorkflowRun target, WorkflowCommandFrame frame, WorkflowCommandDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actual = RequireContinuationTarget(target);
        if (actual.Source.Id != source.Id || actual.Frame.Id != frame.Id ||
            descriptor.Id != actual.Ticket.TargetHandler.Descriptor.Id ||
            descriptor.Version != actual.Ticket.TargetHandler.Descriptor.Version)
            throw new UnauthorizedAccessException("A different continuation target cannot dispatch.");
        RequireContinuationTargetCurrent(source, target, frame, actual.Ticket, false);
        return ValueTask.CompletedTask;
    }

    ValueTask IWorkflowCommandContinuationHost.RequireOriginalReconciliationAsync(WorkflowRun source,
        WorkflowRun target, WorkflowCommandFrame frame, WorkflowCommandDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actual = RequireContinuationTarget(target);
        if (!actual.Ticket.Started || actual.Source.Id != source.Id || actual.Frame.Id != frame.Id ||
            target.Effect?.State != WorkflowEffectState.Unknown ||
            descriptor.Id != actual.Ticket.TargetHandler.Descriptor.Id ||
            descriptor.Version != actual.Ticket.TargetHandler.Descriptor.Version)
            throw new WorkflowConflictException("Only the original held uncertain provider may reconcile this target.");
        RequireContinuationTargetCurrent(source, target, frame, actual.Ticket, true);
        return ValueTask.CompletedTask;
    }

    private OriginalCommandTicket FindHeldOriginalPhaseTicket(WorkflowRun source,
        WorkflowCommandFrame? originalFrame, IWorkflowCommandHandler actualHandler)
    {
        if (source.Effect is not { State: WorkflowEffectState.Unknown } effect ||
            effect.ContinuationBinding is null ||
            !ReferenceEquals(host.Registry.GetCommand(effect.CommandId, effect.CommandVersion), actualHandler))
            throw new WorkflowConflictException("The exact uncertain source effect is unavailable.");
        var candidates = originalCommands.Values.Where(value =>
            value.Started && value.IsActive && ReferenceEquals(value.Handler, actualHandler) &&
            value.Original.Id == source.Id && value.Original.Effect?.Id == effect.Id &&
            JsonElement.DeepEquals(CerebralJson.Element(value.Binding), CerebralJson.Element(effect.ContinuationBinding)) &&
            JsonElement.DeepEquals(CerebralJson.Element(value.Original.Submission), CerebralJson.Element(source.Submission)) &&
            JsonElement.DeepEquals(value.Original.Effect.Arguments, effect.Arguments)).ToArray();
        var ticket = candidates.SingleOrDefault(value => originalFrame is null
            ? !value.ResumePhase && value.Turn == 1 && value.StartInput is not null
            : value.ResumePhase && value.Turn == originalFrame.Turn + 1 && value.ResumeInput is not null &&
                value.Original.ContinuationFrames?.Any(frame => frame.Id == originalFrame.Id &&
                    frame.Invocation.Effect.Id == effect.Id && frame.Turn == originalFrame.Turn &&
                    frame.YieldSha256 == originalFrame.YieldSha256) == true);
        if (ticket is null)
            throw new WorkflowConflictException("The still-held original phase instance is unavailable.");
        if (originalFrame is not null &&
            (originalFrame.Phase != WorkflowCommandFramePhase.Resuming ||
             !ticket.Source.SupportsPhaseReconciliation ||
             actualHandler is not IWorkflowResumablePhaseReconciliationHandler))
            throw new WorkflowConflictException("This original Resume did not opt into phase-aware reconciliation.");
        return ticket;
    }

    private OriginalCommandTicket RequireOriginalPhaseTicket(WorkflowRun source,
        WorkflowCommandFrame? originalFrame, IWorkflowCommandHandler actualHandler)
    {
        var ticket = FindHeldOriginalPhaseTicket(source, originalFrame, actualHandler);
        plugins!.RequireContinuationCommandCurrent(ticket.Source);
        RequireOriginalCommandBinding(source, ticket.Source, ticket.Binding);
        return ticket;
    }

    ValueTask IWorkflowCommandContinuationHost.RequireOriginalSourceReconciliationAsync(
        WorkflowRun source, WorkflowCommandFrame? originalFrame, IWorkflowCommandHandler actualHandler,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _ = RequireOriginalPhaseTicket(source, originalFrame, actualHandler);
        return ValueTask.CompletedTask;
    }

    internal async ValueTask<WorkflowCommandResult> InvokeContinuationPhaseReconciliationAsync(
        WorkerPluginFeatureCommand source, IPluginFeatureResumablePhaseReconciliationV1 inner,
        WorkflowCommandPhaseReconciliationContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var run = host.Store.Get(context.Original.RunId ??
            throw new UnauthorizedAccessException("An actual original phase is required."));
        var frame = context.Resume is null ? null : run.ContinuationFrames?.SingleOrDefault(value =>
            value.Invocation.Effect.Id == context.Original.EffectId &&
            value.Phase == WorkflowCommandFramePhase.Resuming && value.Turn + 1 == context.Turn);
        if (context.Resume is not null && frame is null)
            throw new UnauthorizedAccessException("The original Resume frame is unavailable.");
        var handler = host.Registry.GetCommand(source.Descriptor.Id, source.Descriptor.Version);
        var ticket = RequireOriginalPhaseTicket(run, frame, handler);
        if (!ReferenceEquals(ticket.Source, source) || ticket.Turn != context.Turn ||
            ticket.ResumePhase != (context.Resume is not null) ||
            context.Original.EffectId != run.Effect!.Id ||
            !JsonElement.DeepEquals(CerebralJson.Element(context.Original.Submission), CerebralJson.Element(run.Submission)) ||
            !JsonElement.DeepEquals(context.Original.Arguments, run.Effect.Arguments))
            throw new UnauthorizedAccessException("The original Start/Resume reconciliation phase changed.");
        PluginFeatureCommandPhaseReconciliationV1 request;
        if (context.Resume is null)
        {
            if (context.Turn != 1 || ticket.StartInput is null)
                throw new UnauthorizedAccessException("Only original Start turn one may use a null Resume.");
            request = new(ticket.StartInput, null);
        }
        else
        {
            var saved = ticket.ResumeInput!;
            var proposal = ReadContinuationProposal(frame!.Yield);
            var child = context.Resume.Child switch
            {
                WorkflowContinuationAccepted accepted => ProjectContinuationReceipt(accepted.Observation, proposal.ProposalSha256),
                WorkflowContinuationUnadmitted refused => Unadmitted(proposal.IntentKey, proposal.ProposalSha256, "unadmitted", refused.Code),
                _ => throw new InvalidDataException("The original phase child is invalid.")
            };
            if (context.Resume.Turn != context.Turn ||
                !JsonElement.DeepEquals(CerebralJson.Element(context.Resume.Original), CerebralJson.Element(context.Original)) ||
                !JsonElement.DeepEquals(context.Resume.State, saved.State) ||
                !JsonElement.DeepEquals(PluginFeatureContractV1.Serialize(child), PluginFeatureContractV1.Serialize(saved.Child)))
                throw new UnauthorizedAccessException("The exact original Resume state/child/turn changed.");
            request = new(saved.Invocation, saved);
        }
        // This callback is receipt lookup on the still-held original instance, never
        // business Start/Resume replay, never a new Yield or a new original ticket.
        using var callback = EnterServiceCallback(source.PackageId, source.Version,
            source.Generation, source.InstanceToken, source.Lifetime);
        var result = await inner.ReconcileFeaturePhaseAsync(request, token).ConfigureAwait(false);
        return result with { Data = result.Data?.Clone() };
    }

    ValueTask IWorkflowCommandContinuationHost.RequireResumeAsync(WorkflowRun source, WorkflowCommandFrame frame,
        WorkflowContinuationChildOutcome originalChild, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var retained = source.ContinuationFrames?.SingleOrDefault(value => value.Id == frame.Id);
        if (source.CancelRequested || retained is null ||
            !JsonElement.DeepEquals(CerebralJson.Element(retained), CerebralJson.Element(frame)) ||
            frame.Phase is not (WorkflowCommandFramePhase.ResumeReady or WorkflowCommandFramePhase.Resuming))
            throw new UnauthorizedAccessException("The exact original resume frame is unavailable.");
        var invocation = source with { Effect = frame.Invocation.Effect };
        var handler = host.Registry.GetCommand(invocation.Effect.CommandId, invocation.Effect.CommandVersion);
        RequireActualCommand(invocation, handler, handler.Descriptor, out var consumer, resuming: true);
        RequireOriginalCommandBinding(invocation, consumer, frame.Invocation.OriginalBinding);
        if (originalChild is WorkflowContinuationAccepted accepted)
        {
            if (frame.Child is not { } child ||
                accepted.Observation.Receipt.RunId != child.RunId ||
                accepted.Observation.Receipt.RequestId != child.RequestId ||
                accepted.Observation.Receipt.EffectId != child.EffectId ||
                accepted.Observation.Receipt.IntentSha256 != child.IntentSha256 ||
                accepted.Observation.Outcome is null or WorkflowEffectState.Prepared or
                    WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown)
                throw new UnauthorizedAccessException("An unresolved child cannot resume the original command.");
            var original = host.Store.InspectHostCommand(child.RunId, child.RequestId);
            if (original is null || !JsonElement.DeepEquals(CerebralJson.Element(original),
                    CerebralJson.Element(accepted.Observation)))
                throw new UnauthorizedAccessException("The original known child receipt changed.");
        }
        else if (originalChild is WorkflowContinuationUnadmitted unadmitted)
        {
            if (frame.Child is not null || frame.UnadmittedCode != unadmitted.Code ||
                unadmitted.Code is not { Length: > 0 and <= 100 } || unadmitted.Code[0] is < 'a' or > 'z' ||
                unadmitted.Code.Any(value => value is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
                throw new UnauthorizedAccessException("The exact known unadmitted outcome changed.");
        }
        else throw new InvalidDataException("The original resume outcome is invalid.");
        return ValueTask.CompletedTask;
    }

    void IWorkflowCommandContinuationHost.RequireLookupScope(string originScope)
    {
        if (HasOriginalReadLookup(originScope)) return;
        if (commandTurn.Value is { IsActive: true } scope)
        {
            var caller = CommandCaller(scope.Source, scope.Run, scope.MainId);
            if (caller.OriginScope != originScope)
                throw new UnauthorizedAccessException("The original intent is outside this loaded command's Main scope.");
            return;
        }
        ((IWorkflowHostCommandAdmission)this).RequireLookupScope(originScope);
    }

    void IWorkflowCommandContinuationHost.RequireReadScope(WorkflowRun run, string origin)
    {
        if (HasOriginalReadScope(run, origin)) return;
        if (commandTurn.Value is { IsActive: true } scope)
        {
            var caller = CommandCaller(scope.Source, scope.Run, scope.MainId);
            if (RequireHeldContinuationRead(run, origin, caller)) return;
            var entries = run.HostCommands?.Where(entry => entry.Origin == origin).ToArray() ?? [];
            if (entries.Length == 0) throw new UnauthorizedAccessException("The original continuation receipt is unavailable.");
            foreach (var entry in entries)
            {
                var saved = ReadContinuationProvenance(entry.HostProvenance ??
                    throw new InvalidDataException("Original continuation provenance is missing."));
                if (entry.OriginScope != caller.OriginScope || saved.ConsumerRuntime != "service" ||
                    saved.ConsumerId != scope.Source.PackageId || saved.MainConversationId != scope.MainId)
                    throw new UnauthorizedAccessException("The original receipt is outside this actual consumer/Main scope.");
            }
            return;
        }
        if (inspectingCaller.Value is { } reader)
        {
            reader.RequireCurrent();
            if (RequireHeldContinuationRead(run, origin, reader.Identity)) return;
        }
        ((IWorkflowHostCommandAdmission)this).RequireReadScope(run, origin);
    }

    private PluginFeatureReceiptV1? FindHeldContinuationIntent(IWorkerPluginFeatureCaller caller,
        PluginFeatureIntentLookupV1 lookup, bool cancel)
    {
        if (caller.Identity.Runtime != "service") return null;
        caller.RequireCurrent();
        var held = host.Runtime.InspectHeldContinuationCommand(lookup.ExpectedChat.Generation,
            caller.Identity.OriginScope, lookup.IntentKey, lookup.ProposalSha256);
        if (held is null) return null;
        if (lookup.KnownRequestId is not null || lookup.KnownEffectId is not null)
            throw new WorkflowConflictException("An unadmitted original intent has no accepted target guard.");
        if (cancel)
        {
            held = host.Runtime.RequestHeldContinuationCommandCancellation(lookup.ExpectedChat.Generation,
                caller.Identity.OriginScope, lookup.IntentKey, lookup.ProposalSha256) ??
                throw new WorkflowConflictException("The exact held original intent changed.");
            host.Publish(host.Store.Get(held.SourceRunId));
        }
        return Unadmitted(lookup.IntentKey, lookup.ProposalSha256,
            held.UnadmittedCode is null ? "busy" : "unadmitted",
            held.UnadmittedCode ?? "continuation-awaiting-parent-admission");
    }

    private bool RequireHeldContinuationRead(WorkflowRun run, string origin,
        WorkerPluginFeatureCallerIdentity caller)
    {
        var frames = run.ContinuationFrames?.Where(frame => frame.Identity is { } identity && identity.Origin == origin &&
            identity.OriginScope == caller.OriginScope).ToArray() ?? [];
        if (frames.Length == 0) return false;
        if (caller.Runtime != "service" || run.Id != caller.ChatGeneration)
            throw new UnauthorizedAccessException("The held intent is outside this actual source/Main scope.");
        string sourceMain;
        if (IsInitialServiceCoordinatorSource(run))
        {
            // This read borrows only the actual counted source turn already opened for
            // Resume. The native Root consumer ticket is not authority for a service child.
            var scope = commandTurn.Value;
            if (scope is not { IsActive: true } || scope.Run.Id != run.Id ||
                scope.Run.Effect is not { } scopedEffect || run.Effect is not { } currentEffect ||
                scopedEffect.Id != currentEffect.Id || scope.Source.PackageId != caller.PluginId ||
                scope.MainId != caller.ConversationId)
                throw new UnauthorizedAccessException("The exact initial Coordinator source turn is unavailable.");
            sourceMain = RequireContinuationMain(run, scope.Source, newAdmission: false);
        }
        else sourceMain = RequireDefinitionMain(run, true);
        if (sourceMain != caller.ConversationId)
            throw new UnauthorizedAccessException("The held intent is outside this actual source/Main scope.");
        foreach (var frame in frames)
        {
            var proposal = ReadContinuationProposal(frame.Yield);
            var binding = frame.Invocation.OriginalBinding;
            var source = binding.Kind == OriginalBindingKind && binding.Version == 1
                ? binding.Data.Deserialize<OriginalCommandData>(ProvenanceJson) : null;
            if (frame.Identity is not { } identity || source is null || source.PackageId != caller.PluginId || source.RunId != run.Id ||
                source.EffectId != frame.Invocation.Effect.Id ||
                proposal.ExpectedChat.Generation != run.Id ||
                proposal.ExpectedChat.ConversationId != caller.ConversationId ||
                identity.IntentKey != proposal.IntentKey ||
                identity.ClientIntentSha256 != proposal.ProposalSha256)
                throw new UnauthorizedAccessException("The exact held original proposal/consumer proof changed.");
        }
        return true;
    }

    void IWorkflowCommandContinuationHost.FinishAdmission(string capturedStamp)
    {
        if (!continuationAdmissions.TryGetValue(capturedStamp, out var ticket)) return;
        try
        {
            var target = host.Store.TryGet(ticket.Target.Id);
            var pending = target?.PendingContinuationTarget;
            var source = host.Store.TryGet(ticket.Source.Id);
            var frame = pending is null ? null : source?.ContinuationFrames?.SingleOrDefault(value =>
                value.Id == pending.Source.FrameId && value.Turn == ticket.Turn &&
                value.YieldSha256 == ticket.YieldSha256 &&
                value.Invocation.Effect.Id == ticket.Source.Effect?.Id);
            var entry = pending is null ? null : target?.HostCommands?.SingleOrDefault(value =>
                value.RequestId == pending.RequestId && value.EffectId == pending.EffectId &&
                value.DependentSource == pending.Source);
            if (pending?.AdmissionStamp == capturedStamp && frame?.Child is { } child &&
                child.RunId == target!.Id && child.EffectId == pending.EffectId &&
                child.RequestId == pending.RequestId && entry?.IntentSha256 == child.IntentSha256 &&
                entry.IntentKey == ticket.Admission.Target.IntentKey &&
                entry.ClientIntentSha256 == ticket.Admission.Target.ClientIntentSha256 &&
                entry.Outcome is null or WorkflowEffectState.Unknown)
                return; // Only this exact committed outstanding target retains its original lease.
            ReleaseContinuationTicket(capturedStamp, ticket);
        }
        catch (Exception error) when (Ordinary(error))
        {
            // An uncertain release never rewrites a committed result or retries provider work.
            host.ReportContinuationDiagnostic(ticket.Target.Id, "original-binding-release-unconfirmed");
        }
    }

    private void ReleaseContinuationTicket(string stamp, ContinuationTicket ticket)
    {
        if (ticket.TryRelease())
            ((ICollection<KeyValuePair<string, ContinuationTicket>>)continuationAdmissions)
                .Remove(new(stamp, ticket));
        else host.ReportContinuationDiagnostic(ticket.Target.Id, "provider-release-unconfirmed");
    }

    private void FinishCommandTurn(CommandTurnScope scope)
    {
        if (scope.Admission is { } admission)
            ((IWorkflowCommandContinuationHost)this).FinishAdmission(admission.Admission.Stamp);
        var ticket = scope.Original;
        if (!ticket.Started)
        {
            if (ticket.TryRelease()) originalCommands.TryRemove(ticket.Stamp, out _);
            else host.ReportContinuationDiagnostic(ticket.Original.Id, "original-instance-release-unconfirmed");
            return;
        }
        try
        {
            var saved = host.Store.Get(ticket.Original.Id);
            var cleanYield = ticket.KnownReturn && saved.ContinuationFrames?.Any(frame =>
                frame.Invocation.Effect.Id == ticket.Original.Effect?.Id &&
                JsonElement.DeepEquals(CerebralJson.Element(frame.Invocation.OriginalBinding),
                    CerebralJson.Element(ticket.Binding))) == true;
            var known = cleanYield;
            if (!known)
            {
                try { known = host.Store.GetEffectResult(saved.Id, ticket.Original.Effect!.Id).State != WorkflowEffectState.Unknown; }
                catch (KeyNotFoundException) { }
            }
            if (!known) return; // Actual uncertainty retains the original instance, never a replacement.
            if (ticket.TryRelease()) originalCommands.TryRemove(ticket.Stamp, out _);
            else host.ReportContinuationDiagnostic(ticket.Original.Id, "original-instance-release-unconfirmed");
            if (cleanYield)
            {
                // A cleanly yielded ancestor needs immutable-code Resume, not a live primary lease.
                foreach (var pair in continuationAdmissions.Where(pair => pair.Value.Target.Id == saved.Id &&
                    pair.Value.Admission.Target.CommandId == ticket.Source.Descriptor.Id &&
                    saved.HostCommands?.Any(entry => entry.EffectId == ticket.Original.Effect!.Id &&
                        entry.IntentKey == pair.Value.Admission.Target.IntentKey) == true).ToArray())
                    ReleaseContinuationTicket(pair.Key, pair.Value);
            }
        }
        catch (Exception error) when (Ordinary(error))
        { host.ReportContinuationDiagnostic(ticket.Original.Id, "original-command-settlement-unconfirmed"); }
    }

    private void ObserveContinuationSettlement(WorkflowRun run)
    {
        foreach (var pair in continuationAdmissions.Where(pair => pair.Value.Target.Id == run.Id).ToArray())
        {
            var entry = run.HostCommands?.SingleOrDefault(value =>
                value.IntentKey == pair.Value.Admission.Target.IntentKey &&
                value.OriginScope == pair.Value.Admission.Target.OriginScope &&
                value.ClientIntentSha256 == pair.Value.Admission.Target.ClientIntentSha256 &&
                value.DependentSource is not null);
            if (entry?.Outcome is WorkflowEffectState.Succeeded or WorkflowEffectState.Failed or
                WorkflowEffectState.Cancelled or WorkflowEffectState.RejectedBeforeDispatch)
                ReleaseContinuationTicket(pair.Key, pair.Value);
        }
        foreach (var pair in originalCommands.Where(pair => pair.Value.Original.Id == run.Id).ToArray())
        {
            try
            {
                if (host.Store.GetEffectResult(run.Id, pair.Value.Original.Effect!.Id).State == WorkflowEffectState.Unknown) continue;
                if (pair.Value.TryRelease())
                    ((ICollection<KeyValuePair<string, OriginalCommandTicket>>)originalCommands).Remove(pair);
                else host.ReportContinuationDiagnostic(run.Id, "original-instance-release-unconfirmed");
            }
            catch (KeyNotFoundException) { }
            catch (Exception error) when (Ordinary(error))
            { host.ReportContinuationDiagnostic(run.Id, "original-instance-release-unconfirmed"); }
        }
    }

    private bool OnContinuationServiceProviderDispatch(string packageId, object instanceToken, WorkflowCommandContext context)
    {
        if (context.RunId is not { } runId) return false;
        var target = host.Store.Get(runId);
        if (target.PendingContinuationTarget is null) return false;
        var actual = WorkerPluginFeatureDispatch.Current;
        if (actual is null || !actual.IsActive || !ReferenceEquals(actual.Host, host) ||
            actual.Context.RunId != runId || actual.Context.EffectId != context.EffectId)
            throw new UnauthorizedAccessException("The actual continuation provider callback scope is unavailable.");
        var (source, frame, ticket) = RequireContinuationTarget(target);
        if (target.Effect?.State != WorkflowEffectState.Dispatched || ticket.Provider is not { } provider ||
            provider.PackageId != packageId || !ReferenceEquals(provider.InstanceToken, instanceToken))
            throw new UnauthorizedAccessException("A replacement cannot enter this original service continuation target.");
        RequireContinuationTargetCurrent(source, target, frame, ticket, false);
        ticket.MarkStarted();
        return true;
    }

    private bool OnContinuationTaskProviderDispatch(WorkflowRun target, ToolExecutionContext context)
    {
        if (target.PendingContinuationTarget is null) return false;
        var (source, frame, ticket) = RequireContinuationTarget(target);
        if (target.Effect?.Id != context.EffectId || context.JobId != target.Submission.RequestId ||
            context.SessionId != target.Submission.ConversationId || ticket.Provider is not null ||
            ticket.Admission.Route != WorkflowContinuationRoute.ParentHost &&
                !(ticket.Admission.Route == WorkflowContinuationRoute.SameRun &&
                  source.Id == target.Id && IsInitialServiceCoordinatorSource(source)))
            throw new UnauthorizedAccessException("The exact parent-host task boundary is required.");
        RequireContinuationTargetCurrent(source, target, frame, ticket, false);
        ticket.MarkStarted(); // Local actual transport boundary only, not remote completion/cleanup.
        return true;
    }


}
