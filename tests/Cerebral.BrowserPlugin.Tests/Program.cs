using System.Text.Json;
using Cerebral.BrowserPlugin;
using Cerebral.Core;
using Cerebral.BrowserPlugin.Tests;

// Every retired selector is refused before scratch, including malformed or mixed argument forms.
if (args.Any(value => value is "--public-page-only" or "--public-rendered-only" or "--public-dispose-only" or "--existing-browser"))
{
    if ((args.Length == 1 && args[0] is "--public-page-only" or "--public-rendered-only" or "--public-dispose-only") ||
        (args.Length == 2 && args[0] == "--existing-browser"))
        return BrowserPublicPageChecks.RefuseStandalone(args[0]);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        suite = "browser-public-acceptance", status = "refused", code = "retired-selector-arguments-refused",
        success = false, networkAttempted = false, browserLaunched = false, authorityCaptured = false
    }));
    return 2;
}

// Keep this local fake-transport lane ahead of scratch setup and all browser/network paths.
if (args.Length == 1 && args[0] == "--managed-internet-only")
{
    var managedChecks = await Cerebral.BrowserPlugin.Tests.BrowserManagedInternetChecks.RunAsync();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        suite = "browser-managed-internet",
        evidence = "deterministic fake transport/interface; no network, browser renderer or installed acceptance",
        checks = managedChecks
    }));
    return 0;
}

var checks = 0;
void Check(bool value, string name) { if (!value) throw new InvalidOperationException(name); checks++; }
void Reject(Action action, string name)
{
    try { action(); throw new InvalidOperationException("Expected rejection: " + name); }
    catch (Exception ex) when (ex is ArgumentException or BrowserRejectedException or JsonException) { checks++; }
}
JsonElement E(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
if (args.Length == 1 && args[0] == "--workflow-portable-settings-only")
{
    BrowserWorkflowPortableSettingsChecks.Run();
    return 0;
}
var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".scratch", "browser-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
try
{
    if (args.Length == 1 && args[0] == "--page-requests-only")
    {
        await BrowserPageRequestChecks.RunAsync(root);
        return 0;
    }
    var policy = new BrowserPolicy { AllowedDomains = ["localhost", "127.0.0.1"] };
    policy.Validate(); Check(policy.Allows("http://localhost/example"), "explicit domain admitted");
    Check(!policy.Allows("http://localhost.evil.test/") && !policy.Allows("file:///C:/secret") && !policy.Allows("http://user:pass@localhost/"), "domain boundary and schemes");
    Reject(() => (policy with { MaximumJobs = 5 }).Validate(), "hard job bound");
    Reject(() => (policy with { MinimumActionDelayMilliseconds = 0 }).Validate(), "nonzero pacing");
    Reject(() => (policy with { AllowedDomains = ["*.example.com"] }).Validate(), "wildcard policy rejected");
    Reject(() => (policy with { Downloads = "allow" }).Validate(), "no silent gate bypass");
    Reject(() => (policy with { QueueDepth = 17 }).Validate(), "hard queue bound");
    Reject(() => (policy with { MaximumActionsPerSession = 2 }).Validate(), "serial provider does not pretend action parallelism");
    var profile = new AgentProfile { Id = "browser-test", Capabilities = ["browser.read", "browser.navigate", "browser.interact"] };
    profile.PluginSettings[BrowserServicePlugin.Id] = E(policy);
    Check(BrowserPolicy.For(profile).MaximumTabs == 6, "profile settings round trip");
    BrowserWorkflowPortableSettingsChecks.Run();
    profile.PluginSettings[BrowserServicePlugin.Id] = JsonDocument.Parse("{\"maximumJobs\":1,\"maximumJobs\":2}").RootElement.Clone();
    Reject(() => BrowserPolicy.For(profile), "duplicate settings fail closed");
    profile.PluginSettings[BrowserServicePlugin.Id] = E(policy);
    var resource = new BrowserResources(root);
    Check(resource.Read().Revision == 0 && resource.Read().Active is null, "empty resource default");
    Reject(() => BrowserResources.ConfinedFile(root, "../elsewhere.exe"), "resource confinement");
    var generation = Path.Combine(resource.Root, "fixture"); Directory.CreateDirectory(generation);
    File.WriteAllText(Path.Combine(generation, "browser.exe"), "fixture-not-executable");
    File.WriteAllText(Path.Combine(generation, "LICENSE"), "fixture"); File.WriteAllText(Path.Combine(generation, "NOTICES"), "fixture");
    var binding = new BrowserResource("fixture", "chromium", "fixture-only", "win-x64", "1.63.0", "https://example.org/fixture", "fixture", "browser.exe", "LICENSE", "NOTICES");
    Check(resource.Activate(0, binding).Revision == 1, "local resource selection atomic revision");
    Check(new BrowserResources(root).Read().Active == binding, "resource restart persistence");
    Reject(() => resource.Activate(0, binding), "stale resource revision");
    Reject(() => resource.Validate(binding with { Distribution = "edge-test-only" }), "cannot mispackage proprietary browser");
    using (var missing = new BrowserServicePlugin(null, () => null))
    {
        missing.Initialize(new Host(Path.Combine(root, "empty")));
        var result = await missing.ExecuteAsync(new ToolCall("browser.open", E(new { url = "http://localhost/" })), BrowserManagedInternetChecks.WithFakeInternet(new(profile, "chat", "job", EffectId: "runtime-missing"), "browser.open",
                (_, _) => throw new InvalidOperationException("No send is expected without a runtime.")), CancellationToken.None);
        Check(!result.Success && result.Content.Contains("runtime-missing"), "no automatic browser download");
        profile.Capabilities = [];
        result = await missing.ExecuteAsync(new ToolCall("browser.open", E(new { url = "http://localhost/" })), new(profile, "chat", "job", FullAccess: true), CancellationToken.None);
        Check(!result.Success && result.Content.Contains("capability-denied"), "full access does not bypass browser profile grant");
        profile.Capabilities = ["browser.read", "browser.navigate", "browser.interact"];
    }
    Console.WriteLine(JsonSerializer.Serialize(new { suite = "browser-policy", evidence = "deterministic fixtures; fake resource is never executed", checks }));
    await BrowserPageRequestChecks.RunAsync(root);
    return 0;
}
finally
{
    var scratch = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".scratch"));
    if (root.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root).StartsWith("browser-", StringComparison.Ordinal))
        Directory.Delete(root, true);
}

sealed class Host(string data) : IServicePluginHost
{
    public string PluginId => BrowserServicePlugin.Id;
    public string PackageDirectory => AppContext.BaseDirectory;
    public string DataDirectory => data;
    public void Publish(string eventType, string? jobId, object? value) { }
}

