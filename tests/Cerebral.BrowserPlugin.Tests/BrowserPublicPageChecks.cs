using System.Text.Json;

// This standalone host cannot issue the authenticated Main/workflow Internet capability.
// Keep the historical selector names fail-closed instead of fabricating a native owner or broker.
internal static class BrowserPublicPageChecks
{
    internal static int RefuseStandalone(string selector)
    {
        if (selector is not ("--public-page-only" or "--public-rendered-only" or "--public-dispose-only" or "--existing-browser"))
            throw new ArgumentException("Unsupported browser acceptance selector.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            suite = "browser-public-acceptance",
            status = "unavailable",
            code = "genuine-main-workflow-authority-required",
            selector,
            success = false,
            networkAttempted = false,
            browserLaunched = false,
            authorityCaptured = false,
            evidence = "Standalone fixture has no genuine accepted Main/workflow authority. Use the normal owner-admitted workflow route for real acceptance."
        }));
        return 2;
    }
}
