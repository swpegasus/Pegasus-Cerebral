namespace Cerebral.Contracts.ModelOperations;

/// <summary>Owner-visible retained execution identity. Engine A/B components and model inference capacity are separate.</summary>
public sealed record ModelOperationResidentStatus(ModelOperationRuntimeBinding Binding, string State);
public sealed record NativeModelResidencyRecoveryStatus(string ModelId, string InstanceId,
    string AccountingGenerationId, string? AccountingOwnershipId, string State);
public sealed record ModelOperationResourceStatus(int Version, bool ResidencyBlocked,
    IReadOnlyList<ModelOperationResidentStatus> Instances)
{
    public IReadOnlyList<NativeModelResidencyRecoveryStatus> NativeRecovery { get; init; } = [];
}
