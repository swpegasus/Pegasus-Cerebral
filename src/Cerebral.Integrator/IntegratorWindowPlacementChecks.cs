using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Cerebral.Core;
using Cerebral.Desktop;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Integrator;

internal static class IntegratorWindowPlacementChecks
{
    internal static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "cerebral-configuration-placement-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        IntegratorWindow? window = null;
        var exit = 1; var checks = 0;
        try
        {
            DesktopPreferenceDiagnostics.UseProcessLocalDirectory(root);
            _ = DesktopInstancePaths.UseAttachedExisting(root, AppContext.BaseDirectory);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Ui.ApplyTheme(app);
            var fixture = new IntegratorWindow(false, isolatedSettingsFixture: true,
                desktopPluginCatalog: new DesktopPluginCatalog(Path.Combine(root, "plugins")),
                desktopPluginDataDirectory: Path.Combine(root, "plugin-data"), seedBundledDesktopPlugins: false);
            window = fixture;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try { checks = await fixture.CheckWindowPlacementAsync().WaitAsync(timeout.Token); exit = 0; }
                catch (Exception error) { Console.Error.WriteLine(error); }
                finally
                {
                    try { fixture.Close(); }
                    finally { app.Shutdown(exit); }
                }
            }));
            exit = app.Run();
        }
        finally
        {
            try { window?.Close(); }
            finally
            {
                var full = Path.GetFullPath(root);
                if (!ScopedFilePolicy.IsWithin(full, Path.GetFullPath(Path.GetTempPath())) ||
                    !Path.GetFileName(full).StartsWith("cerebral-configuration-placement-", StringComparison.Ordinal))
                    throw new InvalidOperationException("Configuration-placement cleanup escaped its owned root.");
                ScopedFilePolicy.RejectLinks(full);
                Directory.Delete(full, recursive: true);
            }
        }
        if (exit == 0) Console.WriteLine($"Configuration placement: {checks} controlled unshown WPF/injected layout checks passed after cleanup; no Worker, model, network, native activation or visible UI proof.");
        return exit;
    }
}

public sealed partial class IntegratorWindow
{
    internal async Task<int> CheckWindowPlacementAsync()
    {
        Dispatcher.VerifyAccess();
        var checks = 0; var reads = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Configuration placement: " + message);
            checks++;
        }
        Rect Bounds() => new(Left, Top, Width, Height);
        bool Unshown() => !IsLoaded && !IsVisible && PresentationSource.FromVisual(this) is null &&
            new WindowInteropHelper(this).Handle == IntPtr.Zero;
        JsonElement Layout(bool maximized = false) => IntegratorSettingsLayoutCodec.Write(new(
            new(new(301, 163, 1180, 760), maximized), null, new Dictionary<string, string>(), new(210, .6, .4)));
        var reply = Layout();
        TaskCompletionSource<CommandResult>? heldRead = null;
        SettingsPresetClient Owner() => new((operation, arguments, _) =>
        {
            Check(operation == "interface.layout.get" && arguments is InterfaceLayoutGetRequest { ApplicationId: "Integrator" },
                "only the bounded existing layout read is requested");
            reads++;
            return heldRead?.Task ?? Task.FromResult(CommandResult.Ok(new InterfaceLayoutState("Integrator", 1, 2, reply)));
        }, () => true, "controlled-placement-owner");
        persistCentralSettingsLayout = true;
        settingsLayoutSession = new(CaptureSettingsLayout, ApplySettingsLayoutAsync);
        settingsWindowGeometryReady = true; // A rectangle already restored from the local preference store.
        Left = 149; Top = 91; Width = 1250; Height = 800;
        var local = Bounds();
        await HydrateSettingsLayoutAsync(Owner());
        Check(Bounds() == local && WindowState == WindowState.Normal, "automatic hydration preserves the local normal rectangle");
        Check(settingsNavigation.PreferredRailWidth == 210 && computePreferredTopShare == .6 && toolsPreferredTopShare == .4,
            "automatic hydration still restores page layout preferences");
        WindowState = WindowState.Maximized;
        await HydrateSettingsLayoutAsync(Owner());
        Check(Bounds() == local && WindowState == WindowState.Maximized, "reconnect preserves maximized placement");
        reply = CerebralJson.Element(new { });
        await HydrateSettingsLayoutAsync(Owner());
        Check(Bounds() == local && WindowState == WindowState.Maximized, "automatic stored-reset hydration does not re-align an existing window");

        reply = Layout(maximized: true);
        await HydrateSettingsLayoutAsync(Owner(), force: true);
        Check(Bounds() == new Rect(301, 163, 1180, 760) && WindowState == WindowState.Maximized,
            "an explicit preset still restores its saved normal rectangle and maximized intent");
        Check(!restoreSettingsWindowGeometry.Value, "explicit restore intent does not remain set in the caller");
        WindowState = WindowState.Normal; Left = 151; Top = 93; Width = 1260; Height = 810;
        local = Bounds();
        reply = Layout();
        await HydrateSettingsLayoutAsync(Owner());
        Check(Bounds() == local && WindowState == WindowState.Normal, "automatic loading after an explicit preset preserves later placement");

        // The explicit load holds the real session gate. A concurrent automatic load keeps its own intent.
        heldRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = heldRead;
        var explicitLoad = HydrateSettingsLayoutAsync(Owner(), force: true);
        heldRead = null;
        var automaticLoad = HydrateSettingsLayoutAsync(Owner());
        pending.SetResult(CommandResult.Ok(new InterfaceLayoutState("Integrator", 1, 2, Layout(maximized: true))));
        await Task.WhenAll(explicitLoad, automaticLoad);
        Check(WindowState == WindowState.Maximized && Bounds() == new Rect(301, 163, 1180, 760),
            "concurrent automatic loading cannot borrow an explicit restore's geometry permission");

        reply = CerebralJson.Element(new { });
        await HydrateSettingsLayoutAsync(Owner(), force: true);
        Check(WindowState == WindowState.Normal && Width <= 1360 && Height <= 880 && double.IsFinite(Left) && double.IsFinite(Top),
            "an explicit reset still restores default geometry through the existing monitor clamp");
        Check(computePreferredTopShare == IntegratorSettingsLayoutCodec.DefaultMachinesTopShare && toolsPreferredTopShare == .5,
            "an explicit reset retains its page-layout behavior");
        settingsWindowGeometryReady = false;
        reply = Layout(maximized: true);
        await HydrateSettingsLayoutAsync(Owner());
        Check(Bounds() == new Rect(301, 163, 1180, 760) && WindowState == WindowState.Maximized,
            "without local placement, the first central layout can still restore geometry");
        Check(reads == 9 && Unshown(), "all nine injected reads settle without a shown window, native presentation or Worker");
        return checks;
    }
}
