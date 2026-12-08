namespace Cerebral.Worker.ModelOperations;

/// <summary>Serializes new model admission with a temporary memory owner. Existing admitted
/// inference is drained separately by its runtime. This gate never cancels or discards queued work.</summary>
internal sealed class ModelResidencyTurn
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private int waiting;
    private string? retainedReason;
    private int operationHeld;
    internal bool OperationHeld => Volatile.Read(ref operationHeld) != 0;
    internal (int Waiting, string? RetainedReason) Observe() => (Volatile.Read(ref waiting), Volatile.Read(ref retainedReason));

    internal async Task<Lease> EnterAsync(CancellationToken token, bool operationMemory = false)
    {
        Interlocked.Increment(ref waiting);
        try { await gate.WaitAsync(token).ConfigureAwait(false); Volatile.Write(ref operationHeld, operationMemory ? 1 : 0); return new(this); }
        finally { Interlocked.Decrement(ref waiting); }
    }

    internal Lease HoldExistingUnknown(string reason)
    {
        if (!gate.Wait(0)) throw new InvalidOperationException("Recovery must bind before model admission starts.");
        Volatile.Write(ref operationHeld, 1);
        var lease = new Lease(this);
        lease.RetainUnknown(reason);
        return lease;
    }

    internal sealed class Lease(ModelResidencyTurn owner) : IDisposable
    {
        private int released, retained;
        internal void RetainUnknown(string reason)
        {
            if (Volatile.Read(ref released) != 0) throw new InvalidOperationException("Residency turn was already released.");
            Volatile.Write(ref owner.retainedReason, reason);
            Volatile.Write(ref retained, 1);
        }
        internal void ReleaseConfirmed()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            Volatile.Write(ref owner.retainedReason, null);
            Volatile.Write(ref owner.operationHeld, 0);
            owner.gate.Release();
        }
        public void Dispose()
        {
            if (Volatile.Read(ref retained) == 0) ReleaseConfirmed();
        }
    }
}
