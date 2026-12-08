namespace Cerebral.Worker.ModelOperations;

internal sealed record NativeResidencyRecoveryObservation(string ModelId, string InstanceId,
    string AccountingGenerationId, string? AccountingOwnershipId, string State);

/// <summary>Runtime-owned strong custody of a failed drain. Only a callback carrying the original
/// instance can prove release; dropping a local lease or retrying a different instance cannot.</summary>
internal sealed class ModelResidencyRecoveryRegistry
{
    private sealed record Entry(NativeResidencyRecoveryObservation Observation, ModelResidencyTurn.Lease Turn,
        Func<CancellationToken, Task<bool>> ConfirmOriginalRelease, SemaphoreSlim Reconcile);
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    internal void Retain(string modelId, string instanceId, string generationId, string? ownershipId,
        ModelResidencyTurn.Lease turn, Func<CancellationToken, Task<bool>> confirmOriginalRelease)
    {
        lock (gate)
        {
            if (entries.ContainsKey(instanceId)) throw new InvalidOperationException("An exact native drain is already retained.");
            // Publish reachable custody before the caller unwinds. The gate stays held.
            entries.Add(instanceId, new(new(modelId, instanceId, generationId, ownershipId, "unknown"),
                turn, confirmOriginalRelease, new(1, 1)));
            turn.RetainUnknown("native-drain-recovery-required");
        }
    }

    internal IReadOnlyList<NativeResidencyRecoveryObservation> Observe()
    { lock (gate) return entries.Values.Select(x => x.Observation).ToArray(); }

    internal async Task<bool> ReconcileAsync(string instanceId, CancellationToken token)
    {
        Entry entry;
        lock (gate) entry = entries.GetValueOrDefault(instanceId)
            ?? throw new InvalidOperationException("No retained exact native drain has this instance identity.");
        await entry.Reconcile.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (gate) if (!entries.ContainsKey(instanceId)) return true;
            if (!await entry.ConfirmOriginalRelease(token).ConfigureAwait(false)) return false;
            lock (gate)
            {
                if (!entries.Remove(instanceId)) throw new InvalidOperationException("Native drain recovery changed.");
                entry.Turn.ReleaseConfirmed();
            }
            return true;
        }
        finally { entry.Reconcile.Release(); }
    }
}

/// <summary>Filled only by the real stop path. It retains the owned process/job until physical
/// confirmation and distinguishes native cleanup from logical callback settlement.</summary>
internal sealed class NativeStopRecoveryState
{
    internal bool PhysicalConfirmed { get; set; }
    internal bool ImagesDisposed { get; set; }
    internal bool HttpDisposed { get; set; }
    internal bool ChildDisposed { get; set; }
}
