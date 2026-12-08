namespace Cerebral.Desktop.Plugins;

/// <summary>Optional version-one observation of this consumer's declared dependencies.
/// New consumers must declare dependency-availability/1 in schema-four requiredHostFacets.
/// Older SDK binaries are not made compatible by an interface test.</summary>
public interface IDesktopPluginDependencyHostV1
{
    DesktopPluginDependencySnapshot GetDependencySnapshot();
}
public static class DesktopPluginDependencyContract
{
    public const string HostFacet = "dependency-availability/1";
    public const int Version = 1;
}
public sealed record DesktopPluginDependencyAvailability(string Id, string? ExactVersion, string? MinimumVersion,
    string? MaximumVersionExclusive, bool Optional, string? ResolvedVersion, string? ProviderGeneration,
    bool Available, string Code, string Message);
public sealed record DesktopPluginDependencySnapshot(int ContractVersion, string ConsumerId, string ConsumerVersion,
    string ConsumerGeneration, IReadOnlyList<DesktopPluginDependencyAvailability> Dependencies);
