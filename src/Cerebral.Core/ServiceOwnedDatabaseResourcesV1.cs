using System.Data.Common;
using System.Text.Json;

namespace Cerebral.Core;

/// <summary>Optional cooperative resource ownership, not a sandbox or a grant to open arbitrary paths.</summary>
public static class ServiceOwnedDatabaseContractV1
{
    public const int Version = 1;
    public const string RequiredHostFacet = "cerebral.service.database-resources/1";
    public const string DeclarationFileName = "database-resources.v1.json";
    public const int MaximumResultUtf8Bytes = 1024 * 1024;
}

/// <summary>Additive facet. Existing IServicePluginHost implementations remain unchanged.</summary>
public interface IServiceOwnedDatabaseHostV1
{
    OwnedDatabaseCapabilityV1 DatabaseCapability { get; }
    IServiceOwnedDatabaseLibraryV1 AcquireDatabaseLibrary(string declaredLibraryId);
}

public interface IServiceOwnedDatabaseLibraryV1 : IAsyncDisposable
{
    /// <summary>The returned original task includes callback JSON detachment and all session cleanup.</summary>
    Task<JsonElement> UseAsync(Func<IServiceOwnedDatabaseSessionV1, CancellationToken, Task<JsonElement>> operation,
        CancellationToken cancellationToken = default);

    /// <summary>Noncancelled, cached original close task. Reentrant own-callback calls refuse before joining it.</summary>
    Task<OwnedDatabaseCloseResultV1> CloseAsync();
}

public interface IServiceOwnedDatabaseSessionV1
{
    IReadOnlyList<string> ListResourceIds();
    /// <summary>A revoked-after-session BCL facade; never a provider connection or caller-selected connection string.</summary>
    DbConnection OpenConnection(string resourceId, OwnedDatabaseOpenModeV1 mode);
}

public enum OwnedDatabaseOpenModeV1 { Existing, CreateNew }
public enum OwnedDatabaseCloseStateV1 { Open, Closing, Closed, CloseFailed }
public enum OwnedDatabaseFailureV1
{
    InvalidInput, Unavailable, ProviderConflict, OwnershipUnproven, StaleSession,
    UnsupportedSurface, CallbackFailed, CleanupUnverified, ReentrantClose, LimitExceeded
}

public sealed record OwnedDatabaseCapabilityV1(int ContractVersion, string ImplementationVersion,
    string ProviderProfileId, string ProviderProfileVersion, string ProviderProfileSha256);

/// <summary>Closed refers to this owner. It does not imply last-owner exclusivity or host/provider shutdown.</summary>
public sealed record OwnedDatabaseCloseResultV1(OwnedDatabaseCloseStateV1 State,
    int OperationsAttempted, int OperationsTerminal, int ConnectionsAttempted, int ConnectionsClosed,
    int PoolGroupsReleased, bool OwnershipReleased, string FailureCode);

/// <summary>Neutral SDK failure. Host implementations never attach provider/plugin exceptions, Data or paths.</summary>
public sealed class OwnedDatabaseResourceExceptionV1 : Exception
{
    public OwnedDatabaseFailureV1 Code { get; }
    public OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1 code)
        : base("Owned database operation refused: " + code)
    {
        if (!Enum.IsDefined(code)) throw new ArgumentOutOfRangeException(nameof(code));
        Code = code;
    }
}
