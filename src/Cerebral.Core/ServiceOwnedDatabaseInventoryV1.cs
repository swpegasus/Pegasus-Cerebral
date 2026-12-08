using System.Data.Common;
using System.Text.Json;

namespace Cerebral.Core;

/// <summary>Optional host-complete enumeration and selected-resource use. No global snapshot or user grant.</summary>
public static class ServiceOwnedDatabaseInventoryContractV1
{
    public const int Version = 1;
    public const string ImplementationVersion = "1.0.0";
    public const string RequiredHostFacet = "cerebral.service.database-inventory/1";
    public const string DeclarationFileName = "database-inventory.v1.json";
    public const int WorkQuantum = 4096;
    public const int LayoutPolicyVersion = 1;
}
public interface IServiceOwnedDatabaseInventoryHostV1
{
    OwnedDatabaseInventoryCapabilityV1 DatabaseInventoryCapability { get; }
    IServiceOwnedDatabaseInventoryLibraryV1 AcquireDatabaseInventoryLibrary(string declaredLibraryId);
}
public interface IServiceOwnedDatabaseInventoryLibraryV1 : IAsyncDisposable
{
    /// <summary>Only the host can reach EOF and issue the live completion pass. No caller cursor/count is authority.</summary>
    Task<OwnedDatabaseInventoryReceiptV1> EnumerateAsync(
        Func<string, CancellationToken, Task> visitResource,
        Func<IServiceOwnedDatabaseCompletePassV1, CancellationToken, Task> afterComplete,
        CancellationToken cancellationToken = default);
    Task<OwnedDatabaseJsonStreamReceiptV1> UseExistingJsonStreamAsync(string resourceId,
        Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
        Func<JsonElement, CancellationToken, Task> consume, CancellationToken cancellationToken = default);
    /// <summary>Same cached noncancelled original close task, also after failure.</summary>
    Task<OwnedDatabaseCloseResultV1> CloseAsync();
}
public interface IServiceOwnedDatabaseSelectedSessionV1
{
    /// <summary>The existing closed BCL facade, bound to the actual selected target; no path or mode escape.</summary>
    DbConnection OpenConnection();
}
public interface IServiceOwnedDatabaseCompletePassV1
{
    /// <summary>One attempt, consumed before effects. Only the actual live host pass can perform it.</summary>
    Task<OwnedDatabaseJsonStreamReceiptV1> UseCreateNewJsonStreamAsync(string newResourceId,
        Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
        Func<JsonElement, CancellationToken, Task> consume, CancellationToken cancellationToken = default);
}
public sealed record OwnedDatabaseInventoryCapabilityV1(int ContractVersion, string ImplementationVersion,
    string ProviderProfileId, string ProviderProfileVersion, string ProviderProfileSha256,
    int WorkQuantum, int MaximumPendingVisitors, int LayoutPolicyVersion);
/// <summary>Observation only; constructing a receipt cannot authorize creation.</summary>
public sealed record OwnedDatabaseInventoryReceiptV1(long EntriesExamined, long ResourcesVisited, long DirectorySweeps);
