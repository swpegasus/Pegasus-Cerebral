using Cerebral.Contracts.ModelOperations;

namespace Cerebral.Worker.ModelOperations;

/// <summary>A deliberate, effect-free admission result, distinct from an uncertain provider failure.</summary>
public sealed class ModelOperationAdmissionException(string code, string message, bool waiting = false) : InvalidOperationException(message)
{
    public string Code { get; } = code;
    public bool Waiting { get; } = waiting;
}

/// <summary>Issued only after the admission owner proves no factory effect and effect-free
/// reservation cleanup. Ordinary cancellation exceptions carry no such provenance.</summary>
public sealed class ModelOperationNoEffectCancellationException(CancellationToken token)
    : OperationCanceledException("Model operation cancelled before provider activation; no operation was dispatched.", token);

public interface IModelOperationDispatchAdmission
{
    Task RequireDispatchAsync(ModelOperationRequest request, CancellationToken token);
}

public sealed record ModelOperationMemoryDemand(string ModelId, string InstanceId, long MinimumDeviceBytes,
    long PromisedBytes, bool Unified);

/// <summary>One host-issued active operation. Scope disposal alone never confirms cleanup.</summary>
public interface IModelOperationExecutionLease : IAsyncDisposable
{
    ModelOperationRuntimeBinding Binding { get; }
    IModelOperationRuntime Runtime { get; }
    Task CompleteAsync(ModelOperationResult result, CancellationToken token);
}

public interface IModelOperationJobAdmission
{
    void ValidateSubmission(ModelOperationSubmissionRequest request, string? ownerProfileId);
    Task<IModelOperationExecutionLease> PrepareAsync(ModelOperationSubmissionRequest batch,
        ModelOperationSubmissionItem item, ModelOperationItemStatus identity, string? ownerProfileId,
        CancellationToken token);
}

/// <summary>Worker-owned policy resolution returns this only after exact handler, immutable package,
/// profile/options and caller grants are qualified. The value itself never authorizes execution.</summary>
public sealed record QualifiedModelOperationHandler(ModelOperationRuntimeBinding Configuration,
    ModelOperationRuntimeDescriptor Descriptor, long MinimumDeviceBytes, long PromisedBytes, bool Unified,
    Func<ModelOperationRuntimeBinding, IModelOperationRuntime> CreateRuntime)
{
    /// <summary>Part of PromisedBytes not materialized at load; retain this peak-work promise until confirmed unload.</summary>
    public long ActiveOperationAdditionalBytes { get; init; }
    /// <summary>Current provider identity/authorization only; never a retroactive intersection of mutable chat grants.</summary>
    public Func<ModelOperationRuntimeBinding, CancellationToken, Task>? RequireLiveDispatchAsync { get; init; }
    /// <summary>Explicit read/cleanup recovery of this exact failed factory activation, never replacement activation.</summary>
    public Func<ModelOperationRuntimeBinding, CancellationToken, Task<bool>>? ConfirmFailedFactoryReleasedAsync { get; init; }
    /// <summary>Explicit exact-original recovery/status after terminal unload/disposal failure.
    /// True attests physical release AND required cleanup; never creates or substitutes a runtime.</summary>
    public Func<ModelOperationRuntimeBinding, IModelOperationRuntime, CancellationToken, Task<bool>>? ConfirmOriginalRuntimeCleanupAsync { get; init; }
}

public interface IModelOperationResidentMemory
{
    void BeginProviderEffect();
    Task RequireCurrentAsync(CancellationToken token);
    Task MaterializedAsync(CancellationToken token, long remainingPromisedBytes = 0);
    Task ReleaseConfirmedAsync(CancellationToken token);
    void MarkUnknown(string cause);
    ValueTask AbandonBeforeEffectsAsync();
}

/// <summary>The ordinary host owns its resource ledger and durable residency journal. Both manual and
/// automated requests use the same host; this seam supplies no alternate admission policy.</summary>
public interface IWorkerModelOperationHost
{
    string WorkerInstallationId { get; }
    bool HasUnreconciledResidency { get; }
    Task<IModelOperationResidentMemory> ReserveAsync(ModelOperationMemoryDemand demand, CancellationToken token);
    void Remember(ModelOperationRuntimeBinding binding, ModelOperationMemoryDemand demand, string state);
    void ForgetConfirmed(ModelOperationRuntimeBinding binding);
}
