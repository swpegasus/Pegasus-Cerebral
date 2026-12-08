using Cerebral.Worker.ModelOperations;

namespace Cerebral.Worker;

public sealed partial class ModelRuntime
{
    private readonly ModelResidencyTurn modelResidencyTurn = new();
    private readonly ModelResidencyRecoveryRegistry nativeResidencyRecovery = new();
    internal IReadOnlyList<NativeResidencyRecoveryObservation> ObserveNativeResidencyRecovery() => nativeResidencyRecovery.Observe();
    internal Task<bool> ReconcileNativeResidencyAsync(string instanceId, CancellationToken token) => nativeResidencyRecovery.ReconcileAsync(instanceId, token);
    internal ModelResidencyTurn.Lease HoldOperationRecovery() => modelResidencyTurn.HoldExistingUnknown("operation-recovery-required");

    internal Task<ModelResidencyTurn.Lease> EnterNativeResourceTurnAsync(CancellationToken token) =>
        modelResidencyTurn.EnterAsync(token);

    internal async Task<ModelOperationResidentMemoryLease> ReserveWithResidencyAsync(ModelOperationMemoryDemand demand,
        CancellationToken token)
    {
        // Prefer coexistence when current observed free capacity and existing promises admit it.
        try { return new(await ReserveModelOperationAsync(demand, token).ConfigureAwait(false), null); }
        catch (ModelOperationAdmissionException busy) when (busy.Code == "capacity_busy") { }

        var turn = await modelResidencyTurn.EnterAsync(token, operationMemory: true).ConfigureAwait(false);
        try
        {
            await ModelResidencyDrain.WaitAsync(TryDrainAsync, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            return new(await ReserveModelOperationAsync(demand, token).ConfigureAwait(false), turn);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            turn.Dispose();
            throw new ModelOperationAdmissionException("native_drain_busy", "Existing admitted inference did not finish within the bounded drain; queued work is preserved.", waiting: true);
        }
        catch { turn.Dispose(); throw; }

        async Task<bool> TryDrainAsync(CancellationToken drainToken)
        {
            await lifecycle.WaitAsync(drainToken).ConfigureAwait(false);
            try
            {
                ThrowIfOwnerRuntimeDisposed();
                if (resourcePauseRequested)
                    throw new ModelOperationAdmissionException("resource_pause", "The operator resource pause holds admission.", waiting: true);
                if (instances.Values.Any(x => x.Slots.Quarantined.Count != 0) ||
                    Accounting.Snapshot().Entries.Any(x => x.Phase == ModelOwnershipPhase.Unknown))
                    throw new ModelOperationAdmissionException("cleanup_unknown", "Existing model cleanup requires exact-instance reconciliation.", waiting: true);
                // Registered preparations admitted before this turn retain their exact readiness
                // pins. They may finish; new load/readiness/acquisition waits outside lifecycle.
                if (instances.Values.Any(x => Volatile.Read(ref x.Busy) != 0)) return false;
                foreach (var (id, instance) in instances.ToArray())
                {
                    drainToken.ThrowIfCancellationRequested();
                    // Stop has its own bounded confirmed cleanup. Once begun, finish observing
                    // that original stop rather than abandoning it at the outer drain deadline.
                    var stopRecovery = new NativeStopRecoveryState();
                    try { await StopAsync(id, instance, stopRecovery).ConfigureAwait(false); }
                    catch
                    {
                        nativeResidencyRecovery.Retain(id, instance.Id, Accounting.ProcessGenerationId,
                            instance.RegisteredText?.Ownership.Id ?? instance.Ownership?.Id, turn,
                            recoveryToken => RecoverOriginalAsync(id, instance, stopRecovery, recoveryToken));
                        throw;
                    }
                    var model = store.Get<Cerebral.Core.ModelRecord>("model", id);
                    if (model is not null) { model.State = "unloaded"; model.Error = null; Save(model); }
                }
                return true;
            }
            finally { lifecycle.Release(); }
        }
    }

    private async Task<bool> RecoverOriginalAsync(string id, Instance instance, NativeStopRecoveryState stopRecovery,
        CancellationToken token)
    {
        // A callback may be queued on lifecycle. Let that exact retirement settle before
        // reacquiring lifecycle; a failed retirement retains its original logical ownership.
        var retirement = instance.RegisteredText?.BeginRetirement();
        if (retirement is not null && await retirement.WaitAsync(token).ConfigureAwait(false) is not null) return false;
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfOwnerRuntimeDisposed();
            if (Volatile.Read(ref instance.Busy) != 0) return false;
            try { await StopAsync(id, instance, stopRecovery).ConfigureAwait(false); }
            catch { return false; }
            return !Accounting.Snapshot().Entries.Any(x => x.InstanceId == instance.Id);
        }
        finally { lifecycle.Release(); }
    }

    internal sealed class ModelOperationResidentMemoryLease(ModelOperationCapacityLease capacity,
        ModelResidencyTurn.Lease? turn) : IModelOperationResidentMemory
    {
        public void BeginProviderEffect() => capacity.BeginProviderEffect();
        public Task RequireCurrentAsync(CancellationToken token) => capacity.RequireCurrentAsync(token);
        public Task MaterializedAsync(CancellationToken token, long remainingPromisedBytes = 0) =>
            capacity.MaterializedAsync(token, remainingPromisedBytes);
        public void MarkUnknown(string cause)
        {
            capacity.MarkUnknown(cause);
            turn?.RetainUnknown(cause);
        }
        public async Task ReleaseConfirmedAsync(CancellationToken token)
        {
            await capacity.ReleaseConfirmedAsync(token).ConfigureAwait(false);
            turn?.ReleaseConfirmed();
        }
        public async ValueTask AbandonBeforeEffectsAsync()
        {
            await capacity.DisposeAsync().ConfigureAwait(false);
            turn?.Dispose();
        }
    }
}
