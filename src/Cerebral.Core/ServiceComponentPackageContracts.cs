namespace Cerebral.Core;

/// <summary>Read-only review facts from the actual Worker owner route. These values are data,
/// not a grant or a substitute for the backend's current mode, revisions and byte checks.</summary>
public sealed record ServiceComponentPackageReview(
    string Contract, string RepositoryMode, string Id, string Name,
    string CandidateVersion, string CandidateFingerprint, bool CanSelect,
    ServiceComponentSelection Selection)
{
    public const string CurrentContract = "cerebral.service-component-review/1";
}

/// <summary>Current path fingerprints describe retained files. Only ObservedPreloadFingerprint
/// can describe an existing fingerprint captured by the runtime before loading; null is unknown.</summary>
public sealed record ServiceComponentSelection(
    long Revision, bool DesiredActive,
    string? DesiredVersion, string? DesiredGeneration, string? DesiredCurrentFingerprint,
    string? StagedVersion, string? StagedGeneration, string? StagedCurrentFingerprint,
    bool ObservedLoaded, string? ObservedVersion, string? ObservedGeneration,
    string? ObservedPreloadFingerprint, int ActiveRuns, bool RestartRequired, string State, string? Error);
