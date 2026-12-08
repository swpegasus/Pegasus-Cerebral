using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Desktop.FeatureInputs.Fixture;

public sealed class FeatureInputFixture : IDesktopPlugin, IDesktopMountPlugin
{
    private readonly StackPanel view = new();
    public FeatureInputFixture()
    {
        // Test-owned sentinel only. Never writes into the immutable plugin package.
        if (Environment.GetEnvironmentVariable("CEREBRAL_FEATURE_INPUT_FIXTURE_ENTRY") is { } marker)
            File.WriteAllText(marker, "entered");
    }
    public static DesktopPluginFeatureRequirementV1 Requirement()
    {
        using var schema = JsonDocument.Parse("{\"type\":\"object\"}");
        var sha = DesktopPluginFeatureContractV1.ComputeSchemaSha256(schema.RootElement);
        return new("fixture", "service", "fixture.provider", "1.0.0", null, null, false,
            new("echo", "fixture.feature-input", 1, sha, sha));
    }
    public void Initialize(IDesktopPluginHost host)
    {
        var inputs = (IDesktopFeatureInputHostV1)host;
        var refused = false;
        try { _ = inputs.ReadFeatureInput(DesktopMountSlots.WorkspaceActions, "input", host.GetConversation().Binding); }
        catch (InvalidOperationException) { refused = true; }
        view.Tag = inputs; view.Resources["PrepublicationRefused"] = refused;
    }
    public IReadOnlyList<DesktopPanel> Panels => [];
    public IReadOnlyList<DesktopAction> ComposerActions => [];
    public IReadOnlyList<IDesktopMountContribution> MountContributions => [
        new DesktopMountView(new("view", DesktopMountSlots.ComposerAccessories), "Input fixture", () => view),
        new DesktopMountFeatureInputAction(new("input", DesktopMountSlots.WorkspaceActions), "Fixture dynamic action", Requirement()),
        new DesktopMountFeatureInputAction(new("input", DesktopMountSlots.ComposerActions), "Same local ID in another slot", Requirement()),
        new DesktopMountFeatureAction(new("static", DesktopMountSlots.WorkspaceActions), "Static fixture", "Static input remains immutable.",
            "static-fixture", Requirement(), JsonSerializer.SerializeToElement(new { value = "static" })) ];
    public DesktopMessagePresentation? CreateMessagePresentation(DesktopMessageSnapshot message) => null;
    public void Dispose() { }
}
