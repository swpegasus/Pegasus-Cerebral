using Cerebral.Contracts.ModelOperations;

namespace Cerebral.Worker.ModelOperations;

internal sealed record ModelOperationResidentRecord(ModelOperationRuntimeBinding Binding,
    ModelOperationMemoryDemand Demand, string State);

/// <summary>Ordinary production bridge to the existing Worker runtime ledger and StateStore.
/// It owns no database location, credential, runtime discovery or alternate resource policy.</summary>
internal sealed class ModelRuntimeOperationHost : IWorkerModelOperationHost
{
    private const string Kind = "model-operation-residency";
    private readonly ModelRuntime runtime;
    private readonly StateStore store;
    private readonly ModelResidencyTurn.Lease? recovery;
    public string WorkerInstallationId { get; }
    public bool HasUnreconciledResidency => store.List<ModelOperationResidentRecord>(Kind).Count != 0;

    internal ModelRuntimeOperationHost(ModelRuntime runtime, StateStore store, string installationId)
    {
        this.runtime = runtime; this.store = store;
        WorkerInstallationId = ModelOperationArtifactStore.Identifier(installationId);
        var retained = store.List<ModelOperationResidentRecord>(Kind);
        if (retained.Any(x => x.Binding.WorkerInstallationId != installationId))
            throw new InvalidDataException("Residency journal belongs to another Worker installation.");
        // Compose before any scheduling/loading. Restart never treats loss of an in-memory
        // controller as proof that the provider released its original model/container.
        if (retained.Count != 0) recovery = runtime.HoldOperationRecovery();
    }

    public async Task<IModelOperationResidentMemory> ReserveAsync(ModelOperationMemoryDemand demand, CancellationToken token) =>
        await runtime.ReserveWithResidencyAsync(demand, token).ConfigureAwait(false);

    public void Remember(ModelOperationRuntimeBinding binding, ModelOperationMemoryDemand demand, string state)
    {
        if (binding.WorkerInstallationId != WorkerInstallationId || demand.ModelId != binding.ModelId ||
            demand.InstanceId != binding.InstanceId || state is not ("loading" or "ready" or "unknown"))
            throw new InvalidOperationException("Residency journal pins or state differ.");
        store.Put(Kind, binding.InstanceId, new ModelOperationResidentRecord(binding, demand, state));
    }

    public void ForgetConfirmed(ModelOperationRuntimeBinding binding)
    {
        var previous = store.Get<ModelOperationResidentRecord>(Kind, binding.InstanceId);
        if (previous is not null && previous.Binding != binding) throw new InvalidOperationException("Residency journal changed before confirmed release.");
        // Exact-instance unload was already proved by the caller. Absence is an idempotent
        // observed cleanup result after a prior committed delete, never permission to stop anew.
        if (previous is null) { if (!HasUnreconciledResidency) recovery?.ReleaseConfirmed(); return; }
        store.Delete(Kind, binding.InstanceId);
        if (!HasUnreconciledResidency) recovery?.ReleaseConfirmed();
    }

    internal IReadOnlyList<ModelOperationResidencyObservation> ObserveRetained() =>
        store.List<ModelOperationResidentRecord>(Kind).Select(x => new ModelOperationResidencyObservation(x.Binding, x.State)).ToArray();
}
