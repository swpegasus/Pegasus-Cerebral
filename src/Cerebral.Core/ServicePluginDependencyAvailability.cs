namespace Cerebral.Core;

/// <summary>Optional observation only. Neither availability nor a snapshot grants permission or a lease.</summary>
public interface IServicePluginDependencyHostV1
{
    ServicePluginDependencySnapshot GetDependencySnapshot();
}
public sealed record ServicePluginDependencyAvailability(string Id, string? ExactVersion, string? MinimumVersion,
    string? MaximumVersionExclusive, bool Optional, string? ResolvedVersion, string? ProviderGeneration,
    bool Available, string Code, string Message);
public sealed record ServicePluginDependencySnapshot(int ContractVersion, string ConsumerId, string ConsumerVersion,
    string ConsumerGeneration, IReadOnlyList<ServicePluginDependencyAvailability> Dependencies);

public static class PluginDependencyAvailabilityContract
{
    public const string HostFacet = "dependency-availability/1";
    public const int Version = 1;
    public const int MaximumEntries = 32;

    // Only fixed host-authored diagnostics cross this observation boundary.
    public static string Message(string code) => code switch
    {
        "available" => "A compatible dependency is loaded. Readiness and permission must be checked separately.",
        "missing" => "The declared dependency is not installed. Obtain a compatible package and enable it.",
        "disabled" => "The declared dependency is disabled. Enable a compatible package to use this feature.",
        "incompatible" => "The selected dependency version does not meet the declared constraint.",
        "failed" => "The dependency could not load. Review its host diagnostics before trying this feature.",
        "blocked" => "The dependency is blocked by the current package transition. Resolve that transition first.",
        _ => "The dependency selection could not be established. Refresh or review package status."
    };
}
