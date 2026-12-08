using Cerebral.Worker.ModelOperations;

static class RecoveryChecks
{
    internal static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; }
        var registry = new ModelResidencyRecoveryRegistry();
        var turn = new ModelResidencyTurn();
        var failedDrain = await turn.EnterAsync(CancellationToken.None, operationMemory: true);
        var exactReleased = false;
        registry.Retain("model", "instance", "accounting-generation", "ownership", failedDrain,
            _ => Task.FromResult(exactReleased));
        failedDrain.Dispose(); // original stack unwinds
        var status = registry.Observe().Single();
        Check(status.ModelId == "model" && status.InstanceId == "instance" && status.AccountingOwnershipId == "ownership",
            "failed drain retained by runtime-owned exact coordinate registry");
        var waiting = turn.EnterAsync(CancellationToken.None);
        Check(!waiting.IsCompleted && !await registry.ReconcileAsync("instance", CancellationToken.None),
            "unconfirmed original stop remains held and reachable");
        exactReleased = true;
        Check(await registry.ReconcileAsync("instance", CancellationToken.None), "explicit original release confirmation");
        using (await waiting) { Check(registry.Observe().Count == 0, "confirmed original release reopens native admission"); }

        registry = new(); turn = new();
        failedDrain = await turn.EnterAsync(CancellationToken.None, operationMemory: true);
        var settling = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.Retain("model", "callback-instance", "generation", "registered-ownership", failedDrain,
            async token => await settling.Task.WaitAsync(token));
        failedDrain.Dispose();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(10));
        try { await registry.ReconcileAsync("callback-instance", deadline.Token); throw new Exception("settling callback was guessed complete"); }
        catch (OperationCanceledException) { checks++; }
        Check(registry.Observe().Count == 1 && turn.OperationHeld, "pending callback settlement retains reachable turn");
        settling.TrySetResult(false);
        Check(!await registry.ReconcileAsync("callback-instance", CancellationToken.None) && registry.Observe().Count == 1,
            "callback settlement failure never releases native gate");

        registry = new(); turn = new();
        failedDrain = await turn.EnterAsync(CancellationToken.None, operationMemory: true);
        settling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.Retain("model", "settled-instance", "generation", "registered-ownership", failedDrain,
            async token => await settling.Task.WaitAsync(token));
        var recovery = registry.ReconcileAsync("settled-instance", CancellationToken.None);
        Check(!recovery.IsCompleted, "logical callback is awaited outside registry lock");
        settling.TrySetResult(true);
        Check(await recovery && !turn.OperationHeld, "successful original callback settlement allows explicit confirmed release");
        return checks;
    }
}
