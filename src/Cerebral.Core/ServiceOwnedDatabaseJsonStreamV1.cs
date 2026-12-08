using System.Text.Json;

namespace Cerebral.Core;

/// <summary>Optional cooperative JSON transfer; neither a SQL sandbox nor a larger public frame.</summary>
public static class ServiceOwnedDatabaseJsonStreamContractV1
{
    public const int Version = 1;
    public const string ImplementationVersion = "1.0.0";
    public const string RequiredHostFacet = "cerebral.service.database-json-stream/1";
    public const string DeclarationFileName = "database-json-stream.v1.json";
    public const int MaximumChunkUtf8Bytes = ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes;
    public const int MaximumChunkNodes = 32768;
    public const int MaximumDepth = 32;
    public const int MaximumPendingEmissions = 1;
    public const int OuterResultBudgetPolicyVersion = 1;
}

public interface IServiceOwnedDatabaseJsonStreamHostV1
{
    /// <summary>Requires this actual package's admitted declaration; a cast alone grants nothing.</summary>
    OwnedDatabaseJsonStreamCapabilityV1 DatabaseJsonStreamCapability { get; }
    IServiceOwnedDatabaseJsonStreamLibraryV1 AcquireDatabaseJsonStreamLibrary(string declaredLibraryId);
}

public interface IServiceOwnedDatabaseJsonStreamLibraryV1 : IServiceOwnedDatabaseLibraryV1
{
    /// <summary>One original use/session; includes the actual producer, all issued deliveries and session cleanup.</summary>
    Task<OwnedDatabaseJsonStreamReceiptV1> UseJsonStreamAsync(
        Func<IServiceOwnedDatabaseSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
        Func<JsonElement, CancellationToken, Task> consume,
        CancellationToken cancellationToken = default);
}

public interface IServiceOwnedDatabaseJsonEmitterV1
{
    /// <summary>Backpressure: one pending emission. Completion includes the original consumer task.</summary>
    Task EmitAsync(JsonElement chunk, CancellationToken cancellationToken = default);
}

public sealed record OwnedDatabaseJsonStreamCapabilityV1(int ContractVersion, string ImplementationVersion,
    string ProviderProfileId, string ProviderProfileVersion, string ProviderProfileSha256,
    int MaximumChunkUtf8Bytes, int MaximumChunkNodes, int MaximumDepth,
    int MaximumPendingEmissions, int OuterResultBudgetPolicyVersion);

public sealed record OwnedDatabaseJsonStreamReceiptV1(long ChunksAccepted, long ChunksDelivered, long Utf8BytesDelivered);
