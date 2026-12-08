using System.Text.Json;
using Cerebral.Contracts.ModelOperations;

namespace Cerebral.Worker.ModelOperations;

public sealed record ModelOperationResidencyObservation(ModelOperationRuntimeBinding Binding, string State)
{
    public IReadOnlyList<string> CleanupOutcomes { get; init; } = [];
}

/// <summary>Shared production admission. A queued batch has not admitted a runtime instance:
/// current authority is resolved again after memory/drain waits, immediately before activation.</summary>
public sealed class WorkerModelOperationAdmission : IModelOperationJobAdmission
{
    private readonly IWorkerModelOperationHost host;
    private readonly Func<ModelOperationSubmissionRequest, string?, QualifiedModelOperationHandler?> resolveAuthorized;
    private readonly SemaphoreSlim execution = new(1, 1);
    private readonly object gate = new();
    private readonly Dictionary<string, Lease> instances = new(StringComparer.Ordinal);
    private readonly TimeSpan cleanupWait;

    public WorkerModelOperationAdmission(IWorkerModelOperationHost host,
        Func<ModelOperationSubmissionRequest, string?, QualifiedModelOperationHandler?> resolveAuthorized,
        TimeSpan? cleanupWait = null)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.resolveAuthorized = resolveAuthorized ?? throw new ArgumentNullException(nameof(resolveAuthorized));
        this.cleanupWait = cleanupWait ?? TimeSpan.FromSeconds(45);
        if (this.cleanupWait <= TimeSpan.Zero || this.cleanupWait > TimeSpan.FromSeconds(45))
            throw new ArgumentOutOfRangeException(nameof(cleanupWait));
    }

    public void ValidateSubmission(ModelOperationSubmissionRequest request, string? ownerProfileId) =>
        _ = Resolve(ModelOperationContract.Freeze(request), ownerProfileId);

    public IReadOnlyList<ModelOperationResidencyObservation> Observe()
    {
        lock (gate) return instances.Values.Select(x => new ModelOperationResidencyObservation(x.Binding, x.State) { CleanupOutcomes = x.CleanupOutcomes() }).ToArray();
    }

    public async Task<IModelOperationExecutionLease> PrepareAsync(ModelOperationSubmissionRequest batch,
        ModelOperationSubmissionItem item, ModelOperationItemStatus identity, string? ownerProfileId,
        CancellationToken token)
    {
        var request = ModelOperationContract.Freeze(batch);
        var selected = request.Items.SingleOrDefault(x => x.ItemId == item.ItemId);
        if (selected is null || JsonSerializer.Serialize(selected, ModelOperationContract.Json) !=
            JsonSerializer.Serialize(item, ModelOperationContract.Json))
            throw new ModelOperationAdmissionException("item_binding", "The operation item differs from its accepted batch.");
        var handler = Resolve(request, ownerProfileId);
        if (host.HasUnreconciledResidency)
            throw new ModelOperationAdmissionException("residency_unreconciled", "Retained model ownership requires exact-instance reconciliation.", waiting: true);
        try
        {
            if (!await execution.WaitAsync(0, token).ConfigureAwait(false))
                throw new ModelOperationAdmissionException("operation_busy", "An existing admitted operation retains resource ownership.", waiting: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { throw new ModelOperationNoEffectCancellationException(token); }

        IModelOperationResidentMemory? memory = null;
        Lease? lease = null;
        var remembered = false;
        var effects = false;
        var binding = handler.Configuration with { InstanceId = Guid.NewGuid().ToString("N") };
        try
        {
            binding = ModelOperationContract.Freeze(binding);
            _ = ModelOperationContract.Freeze(new ModelOperationRequest(ModelOperationContract.Version,
                request.RequestId, identity.JobId, identity.EffectId, request.Operation, binding, selected.Inputs, selected.Options));
            var demand = new ModelOperationMemoryDemand(binding.ModelId, binding.InstanceId,
                handler.MinimumDeviceBytes, handler.PromisedBytes, handler.Unified);
            memory = await host.ReserveAsync(demand, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var current = Resolve(request, ownerProfileId);
            if (!SameHandler(handler, current))
                throw new ModelOperationAdmissionException("handler_changed", "The qualified handler changed during the resource wait. No substitute was activated.");
            // This is the accepted-instance permission boundary. Existing instance work uses this
            // captured handler policy; mutable chat grants are not retroactively intersected.
            handler = current;
            token.ThrowIfCancellationRequested();
            host.Remember(binding, demand, "loading"); remembered = true;
            lease = new(this, binding, memory, demand, handler, request.RequestId, identity.JobId, identity.EffectId);
            lock (gate) instances.Add(binding.InstanceId, lease); // custody exists even if the factory throws
            effects = true;
            memory.BeginProviderEffect();
            var runtime = handler.CreateRuntime(binding) ?? throw new InvalidOperationException("Qualified runtime factory returned null.");
            lease.Attach(runtime);
            if (!SameDescriptor(handler.Descriptor, runtime.Descriptor))
                throw new InvalidOperationException("Activated runtime descriptor differs from its qualified handler.");
            var loaded = ModelOperationContract.Freeze(await runtime.LoadAsync(binding, token).ConfigureAwait(false));
            if (loaded.Binding != binding || loaded.State != "loaded" || loaded.PhysicalReleaseConfirmed || loaded.Error is not null)
                throw new InvalidOperationException("Exact runtime load was not confirmed.");
            await memory.MaterializedAsync(token, handler.ActiveOperationAdditionalBytes).ConfigureAwait(false);
            host.Remember(binding, demand, "ready");
            lease.State = "ready";
            return lease;
        }
        catch (Exception error)
        {
            if (effects)
            {
                memory?.MarkUnknown("model-operation-load-unconfirmed");
                if (lease is not null) lease.State = "unknown";
                try { host.Remember(binding, new(binding.ModelId, binding.InstanceId,
                    handler.MinimumDeviceBytes, handler.PromisedBytes, handler.Unified), "unknown"); } catch { }
            }
            else
            {
                // Typed cancellation provenance is emitted only after effect-free cleanup succeeds.
                try
                {
                    if (memory is not null) await memory.AbandonBeforeEffectsAsync().ConfigureAwait(false);
                    if (remembered) host.ForgetConfirmed(binding);
                    if (lease is not null) lock (gate) instances.Remove(binding.InstanceId);
                }
                finally { execution.Release(); }
                if (error is OperationCanceledException && token.IsCancellationRequested)
                    throw new ModelOperationNoEffectCancellationException(token);
            }
            throw;
        }
    }

    /// <summary>Original unknown cleanup only. Never activates a replacement or replays inference.</summary>
    public async Task ReconcileAsync(ModelOperationRuntimeBinding binding, CancellationToken token)
    {
        Lease original;
        lock (gate) original = instances.GetValueOrDefault(binding.InstanceId)
            ?? throw new InvalidOperationException("The original runtime is unavailable; inspect its exact provider recovery journal.");
        if (original.Binding != binding) throw new InvalidOperationException("Residency reconciliation pins differ.");
        if (original.State != "unknown") throw new InvalidOperationException("An admitted active operation cannot be evicted by reconciliation.");
        await original.ReleaseAsync(token, explicitRecovery: true).ConfigureAwait(false);
    }

    private QualifiedModelOperationHandler Resolve(ModelOperationSubmissionRequest request, string? profile)
    {
        QualifiedModelOperationHandler value;
        try { value = resolveAuthorized(request, profile) ??
            throw new ModelOperationAdmissionException("runtime_unqualified", "No authorized exact runtime handler is qualified for this model."); }
        catch (UnauthorizedAccessException)
        { throw new ModelOperationAdmissionException("operation_denied", "Current policy denies a new model-operation instance."); }
        var binding = ModelOperationContract.Freeze(value.Configuration);
        var descriptor = ModelOperationContract.Freeze(value.Descriptor);
        if (binding.WorkerInstallationId != host.WorkerInstallationId || binding.ModelId != request.ModelId ||
            descriptor.RuntimeId != binding.RuntimeId || descriptor.RuntimeVersion != binding.RuntimeVersion ||
            !descriptor.Profiles.Any(x => x.Id == binding.ProfileId && x.Sha256 == binding.ProfileSha256 &&
                x.Operations.Contains(request.Operation, StringComparer.Ordinal)) ||
            !descriptor.Capabilities.Any(x => x.Id == request.Operation) ||
            value.MinimumDeviceBytes <= 0 || value.PromisedBytes <= 0 || value.PromisedBytes > 1L << 40 ||
            value.ActiveOperationAdditionalBytes < 0 || value.ActiveOperationAdditionalBytes >= value.PromisedBytes ||
            value.CreateRuntime is null)
            throw new ModelOperationAdmissionException("qualified_binding", "The authorized runtime, profile or memory contract differs.");
        return value with { Configuration = binding, Descriptor = descriptor };
    }

    private static bool SameDescriptor(ModelOperationRuntimeDescriptor a, ModelOperationRuntimeDescriptor b) =>
        ModelOperationContract.Write(a).AsSpan().SequenceEqual(ModelOperationContract.Write(b));

    private static bool SameHandler(QualifiedModelOperationHandler a, QualifiedModelOperationHandler b) =>
        a.Configuration == b.Configuration && SameDescriptor(a.Descriptor, b.Descriptor) &&
        a.MinimumDeviceBytes == b.MinimumDeviceBytes && a.PromisedBytes == b.PromisedBytes &&
        a.Unified == b.Unified && a.ActiveOperationAdditionalBytes == b.ActiveOperationAdditionalBytes &&
        a.CreateRuntime.Equals(b.CreateRuntime) && Equals(a.RequireLiveDispatchAsync, b.RequireLiveDispatchAsync) &&
        Equals(a.ConfirmFailedFactoryReleasedAsync, b.ConfirmFailedFactoryReleasedAsync) &&
        Equals(a.ConfirmOriginalRuntimeCleanupAsync, b.ConfirmOriginalRuntimeCleanupAsync);

    private sealed class Lease(WorkerModelOperationAdmission owner, ModelOperationRuntimeBinding binding,
        IModelOperationResidentMemory memory, ModelOperationMemoryDemand demand, QualifiedModelOperationHandler handler,
        string requestId, string jobId, string effectId) : IModelOperationExecutionLease, IModelOperationDispatchAdmission
    {
        private readonly SemaphoreSlim release = new(1, 1);
        private int completed;
        private IModelOperationRuntime? runtime;
        private Task<ModelOperationRuntimeState>? originalUnload;
        private Task? originalDispose;
        private Task<bool>? factoryRecovery, runtimeRecovery;
        private readonly object outcomeGate = new();
        private readonly List<(string Phase, Task Original)> cleanupHistory = [];
        public ModelOperationRuntimeBinding Binding => binding;
        public IModelOperationRuntime Runtime => runtime ?? throw new InvalidOperationException("The original factory did not return a runtime; its exact recovery journal remains held.");
        internal volatile string State = "loading";
        internal void Attach(IModelOperationRuntime value) => runtime = value;

        public async Task RequireDispatchAsync(ModelOperationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (State != "ready" || request.Binding != binding || request.RequestId != requestId ||
                request.JobId != jobId || request.EffectId != effectId || !SameDescriptor(handler.Descriptor, Runtime.Descriptor))
                throw new InvalidOperationException("The accepted instance or provider identity changed before dispatch.");
            await memory.RequireCurrentAsync(token).ConfigureAwait(false);
            if (handler.RequireLiveDispatchAsync is { } live) await live(binding, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        public async Task CompleteAsync(ModelOperationResult result, CancellationToken token)
        {
            var frozen = ModelOperationContract.Freeze(result);
            if (frozen.Binding != binding || frozen.RequestId != requestId || frozen.JobId != jobId || frozen.EffectId != effectId ||
                frozen.State is not (ModelOperationState.Succeeded or ModelOperationState.Failed or ModelOperationState.Cancelled))
            {
                MarkUnknown("model-operation-terminal-unconfirmed");
                throw new InvalidOperationException("The admitted operation has no matching confirmed terminal outcome.");
            }
            await ReleaseAsync(token).ConfigureAwait(false);
        }

        internal async Task ReleaseAsync(CancellationToken token, bool explicitRecovery = false)
        {
            await release.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref completed) != 0) return;
                State = "stopping";
                if (runtime is null)
                {
                    var recover = handler.ConfirmFailedFactoryReleasedAsync ??
                        throw new InvalidOperationException("The original factory failed; a qualified exact-instance recovery handler is required.");
                    var task = RecoveryAttempt("factory-recovery", ref factoryRecovery,
                        () => recover(binding, token), explicitRecovery);
                    if (!await task.WaitAsync(owner.cleanupWait, token).ConfigureAwait(false))
                        throw new InvalidOperationException("Original factory cleanup is unconfirmed.");
                }
                else
                {
                    if (!SameDescriptor(handler.Descriptor, runtime.Descriptor))
                        throw new InvalidOperationException("Original runtime provider identity changed during cleanup.");
                    var failedOriginal = originalUnload is { IsCompleted: true } &&
                        (!originalUnload.IsCompletedSuccessfully || !StopConfirmed(originalUnload.Result)) ||
                        originalDispose is { IsCompleted: true, IsCompletedSuccessfully: false };
                    if (failedOriginal)
                    {
                        if (!explicitRecovery)
                            throw new InvalidOperationException("Original cleanup requires explicit qualified recovery.");
                        var recover = handler.ConfirmOriginalRuntimeCleanupAsync ??
                            throw new InvalidOperationException("A qualified exact-original runtime cleanup/status handler is required.");
                        var task = RecoveryAttempt("runtime-recovery", ref runtimeRecovery,
                            () => recover(binding, runtime, token), explicitRecovery);
                        if (!await task.WaitAsync(owner.cleanupWait, token).ConfigureAwait(false))
                            throw new InvalidOperationException("Exact original runtime cleanup remains unconfirmed.");
                    }
                    else
                    {
                        // A late original unload remains owned. Never issue another stop while it is running.
                        originalUnload ??= Track(StartUnload());
                        var stopped = ModelOperationContract.Freeze(await originalUnload.WaitAsync(owner.cleanupWait, token).ConfigureAwait(false));
                        if (!StopConfirmed(stopped))
                            throw new InvalidOperationException("Exact physical model release is unconfirmed.");
                        originalDispose ??= Track(StartDispose());
                        await originalDispose.WaitAsync(owner.cleanupWait, token).ConfigureAwait(false);
                    }
                }
                owner.host.ForgetConfirmed(binding);
                await memory.ReleaseConfirmedAsync(token).ConfigureAwait(false);
                Volatile.Write(ref completed, 1); State = "unloaded";
                lock (owner.gate) owner.instances.Remove(binding.InstanceId);
                owner.execution.Release();
            }
            catch
            {
                MarkUnknown("model-operation-stop-unconfirmed");
                throw;
            }
            finally { release.Release(); }
        }

        private bool StopConfirmed(ModelOperationRuntimeState value) =>
            value.Binding == binding && value.State == "unloaded" && value.PhysicalReleaseConfirmed && value.Error is null;

        private Task<ModelOperationRuntimeState> StartUnload()
        {
            try { return Runtime.UnloadAsync(binding, CancellationToken.None); }
            catch (Exception error) { return Task.FromException<ModelOperationRuntimeState>(error); }
        }
        private Task StartDispose()
        {
            try { return Runtime.DisposeAsync().AsTask(); }
            catch (Exception error) { return Task.FromException(error); }
        }

        private Task<bool> RecoveryAttempt(string phase, ref Task<bool>? previous, Func<Task<bool>> start, bool explicitRecovery)
        {
            if (previous is { IsCompleted: true } && (!previous.IsCompletedSuccessfully || !previous.Result))
            {
                if (!explicitRecovery) throw new InvalidOperationException("A terminal cleanup failure requires explicit original-instance recovery.");
                lock (outcomeGate)
                {
                    if (cleanupHistory.Count >= 64) throw new InvalidOperationException("Retained cleanup outcome budget reached; preserve original evidence.");
                    cleanupHistory.Add((phase, previous));
                }
                previous = null;
            }
            if (previous is not null) return previous;
            try { previous = Track(start()); }
            catch (Exception error) { previous = Track(Task.FromException<bool>(error)); }
            return previous;
        }

        internal IReadOnlyList<string> CleanupOutcomes()
        {
            lock (outcomeGate)
            {
                var outcomes = cleanupHistory.Select(x => x.Phase + ":" + Outcome(x.Original)).ToList();
                if (originalUnload is not null) outcomes.Add("unload:" + Outcome(originalUnload));
                if (originalDispose is not null) outcomes.Add("dispose:" + Outcome(originalDispose));
                if (factoryRecovery is not null) outcomes.Add("factory-recovery:" + Outcome(factoryRecovery));
                if (runtimeRecovery is not null) outcomes.Add("runtime-recovery:" + Outcome(runtimeRecovery));
                return outcomes.AsReadOnly();
            }
        }
        private static string Outcome(Task task) => task.IsCanceled ? "cancelled" : task.IsFaulted ? "faulted" :
            task.IsCompletedSuccessfully ? "returned" : "inflight";

        private void MarkUnknown(string cause)
        {
            memory.MarkUnknown(cause); State = "unknown";
            try { owner.host.Remember(binding, demand, "unknown"); } catch { }
        }

        private static T Track<T>(T task) where T : Task
        {
            _ = task.ContinueWith(value => { _ = value.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }

        public ValueTask DisposeAsync()
        {
            if (Volatile.Read(ref completed) == 0) MarkUnknown("operation-ended-without-confirmed-release");
            return ValueTask.CompletedTask;
        }
    }
}
