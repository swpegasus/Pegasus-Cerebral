using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Client;
using Cerebral.Core;
using Cerebral.Desktop;
using Microsoft.Win32;

namespace Cerebral.Integrator;

public sealed partial class IntegratorWindow
{
    private sealed record InstallerPackageImport(CerebralClient Client, string Destination, int SettingsRevision, Func<Task> RequireCurrent,
        Func<ModelPackage, string, Task> BeforeDispatch, Action<ModelRecord, string, bool> RecordResponse, Func<ModelRecord, string, Task> AfterDispatch);
    private sealed record InstallerSetupSession(CerebralClient Client, long Epoch, string ConnectionRevision,
        InstalledUserWorkerBinding Enrollment, LocalWorkerEndpoint Endpoint, InstallerModelIntent Intent, InstallerModelTarget Target);
    private readonly TextBlock installerModelStatus = Ui.Text("Installer model choices are available after connecting to this installation's ordinary local Worker.", 12, Ui.Muted);
    private readonly StackPanel installerModelRows = new();
    private InstallerSetupSession? installerModelSession;
    private string? installerModelSourceOverride;
    private string? installerModelOverrideIntent;

    private UIElement CreateInstallerModelSetupPanel()
    {
        installerModelStatus.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(installerModelStatus, "ConfigurationInstallerModelStatus");
        var content = new StackPanel(); content.Children.Add(installerModelStatus);
        var refresh = Ui.Button("Refresh installer model choices", () => Run(RefreshInstallerModelSetupAsync));
        refresh.IsEnabled = !isolatedSettingsPresetFixture;
        AutomationProperties.SetAutomationId(refresh, "ConfigurationInstallerModelRefresh");
        content.Children.Add(refresh); content.Children.Add(installerModelRows);
        ServiceStatusChanged += (_, _) =>
        {
            if (installerModelSession is { } session && !InstallerSetupCurrent(session))
            {
                installerModelSession = null; installerModelRows.Children.Clear();
                installerModelStatus.Text = "The local connection or selected model machine changed. Refresh the installer choices for this installation; no import is retried.";
            }
        };
        return new Expander { Header = "Finish model setup", Content = content, IsExpanded = true, Margin = new Thickness(0, 4, 0, 8) };
    }

    private bool InstallerSetupCurrent(InstallerSetupSession session) =>
        IsConnected && ReferenceEquals(Client, session.Client) && queueConnectionEpoch == session.Epoch &&
        ServiceConnection.Transport == "installed-user-pipe" && SelectedModelWorkerId == "local" && loadedModelWorkerId == "local" &&
        ConnectionStore.Read().Revision == session.ConnectionRevision;

    private void RequireInstallerSetupAdmission()
    {
        var paths = DesktopInstancePaths.Current;
        if (isolatedSettingsPresetFixture || !ManagementProcess.UsesRegisteredInstallation || paths.SourceLocal || paths.Portable ||
            ExistingWorkerAttachment is not null || !IsConnected || ServiceConnection.Transport != "installed-user-pipe" ||
            !Client.IsLocalPipe || SelectedModelWorkerId != "local" || loadedModelWorkerId != "local")
            throw new InvalidOperationException("Finish model setup is available only in the registered installation connected to its ordinary enrolled local user Worker, with the local model library selected. Source, portable, remote, service and private Worker setups use their existing manual model controls.");
    }

    private async Task<InstallerSetupSession?> CaptureInstallerSetupAsync()
    {
        RequireInstallerSetupAdmission();
        var client = Client; var epoch = queueConnectionEpoch; var revision = ConnectionStore.Read().Revision;
        void Current()
        {
            RequireInstallerSetupAdmission();
            if (!ReferenceEquals(Client, client) || epoch != queueConnectionEpoch || ConnectionStore.Read().Revision != revision)
                throw new InvalidOperationException("The local Worker changed during model setup. Refresh and review the original outcome; no import is retried.");
        }
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User?.Value ?? throw new UnauthorizedAccessException("The current Windows owner identity is unavailable.");
        var enrollment = InstalledWorkerBindingStore.ReadRegisteredUser()
            ?? throw new InvalidOperationException("The protected ordinary Worker enrollment is unavailable.");
        if (enrollment.OwnerSid != owner || !DatabaseLocations.SamePath(enrollment.DataDirectory, DesktopInstancePaths.Current.DataDirectory) ||
            !DatabaseLocations.SamePath(enrollment.WorkerExecutable, ManagementProcess.WorkerPath))
            throw new UnauthorizedAccessException("The local desktop, Windows owner and protected Worker enrollment do not match.");
        var discovered = await LocalDevelopment.DiscoverInstalledUserPipeAsync(Lifetime.Token)
            ?? throw new InvalidOperationException("The enrolled local Worker is unavailable. Reconnect it normally before reviewing installer models.");
        Current();
        var host = await client.GetAsync<HostInfo>("health", cancellationToken: Lifetime.Token); Current();
        if (host.Product != LocalWorkerProtocol.Product || host.Protocol != LocalWorkerProtocol.Version || !host.LocalRun ||
            string.IsNullOrWhiteSpace(host.InstallationId) || host.InstallationId != discovered.Host.InstallationId ||
            !DatabaseLocations.SamePath(host.DataDirectory, enrollment.DataDirectory) ||
            InstalledWorkerBindingStore.ReadRegisteredUser() != enrollment)
            throw new UnauthorizedAccessException("The exact enrolled Worker endpoint or data owner changed. Review the local connection first.");
        // No protected marker read occurs before all ordinary registered local checks above.
        var intent = InstallerModelSetup.ReadIntent(DesktopInstancePaths.Current.InstallDirectory); Current();
        if (intent is null) return null;
        var database = DatabaseLocations.Resolve(enrollment.DataDirectory, owner);
        var target = new InstallerModelTarget(owner, enrollment.BindingId, host.InstallationId, enrollment.DataDirectory,
            database.DatabaseDirectoryPath, database.SelectionSha256, intent.SelectionSha256);
        return new(client, epoch, revision, enrollment, discovered.Endpoint, intent, target);
    }

    private async Task RequireInstallerSetupCurrentAsync(InstallerSetupSession session)
    {
        if (!InstallerSetupCurrent(session)) throw new InvalidOperationException("The reviewed local Worker connection changed. No import will be replayed.");
        var current = await CaptureInstallerSetupAsync();
        if (current is null || !ReferenceEquals(session.Client, current.Client) || session.Epoch != current.Epoch ||
            session.Enrollment != current.Enrollment || session.Endpoint != current.Endpoint || session.Target != current.Target ||
            session.Intent.MarkerSha256 != current.Intent.MarkerSha256)
            throw new InvalidOperationException("The installer choices, local endpoint or database selection changed. Review the original outcome before another import.");
    }

    private async Task RefreshInstallerModelSetupAsync()
    {
        installerModelSession = null; installerModelRows.Children.Clear();
        try
        {
            var session = await CaptureInstallerSetupAsync();
            if (session is null) { installerModelStatus.Text = "This installation has no pending installer model choices. Use Add models for manual imports."; return; }
            var observed = await session.Client.GetAsync<List<ModelRecord>>("models.list", cancellationToken: Lifetime.Token);
            await RequireInstallerSetupCurrentAsync(session);
            var ledger = InstallerModelSetup.ReadLedger(DesktopInstancePaths.Current.UserDataDirectory, session.Target.OwnerSid);
            if (!ReferenceEquals(InstallerModelSetup.RecheckAcknowledged(ledger, session.Target, observed), ledger))
                ledger = InstallerModelSetup.WriteLedger(DesktopInstancePaths.Current.UserDataDirectory, session.Target.OwnerSid, ledger.Revision,
                    value => InstallerModelSetup.RecheckAcknowledged(value, session.Target, observed));
            installerModelSession = session;
            if (installerModelOverrideIntent != session.Intent.SelectionSha256)
            { installerModelSourceOverride = null; installerModelOverrideIntent = session.Intent.SelectionSha256; }
            var source = installerModelSourceOverride ?? session.Intent.SourceDirectory;
            installerModelStatus.Text = $"Installer source: {source}\nImports register models unloaded. Set up Cerebral separately loads a model and creates agents. Completion below is checked against this local Worker's actual model IDs.";
            if (session.Intent.SelectedPackages.Length == 0) installerModelStatus.Text += "\nNo model packages were selected in the installer.";
            installerModelRows.Children.Add(Ui.Button("Locate source folder…", () => Run(() => LocateInstallerModelSourceAsync(session))));
            foreach (var basename in session.Intent.SelectedPackages)
            {
                var entry = InstallerModelSetup.Find(ledger, session.Target, basename);
                var path = Path.Combine(source, basename);
                if (Directory.Exists(source)) ScopedFilePolicy.RejectLinks(path);
                var state = entry is null ? "Selected — needs review" : entry.State == "declined" ? "Declined — review again to import" :
                    InstallerModelSetup.IsConfirmed(entry, session.Target, observed) ? "Import confirmed · model " + entry.ModelId :
                    "Outcome needs review — import will not be repeated";
                if (entry?.ModelId is not null && !InstallerModelSetup.IsConfirmed(entry, session.Target, observed))
                    state += " · original response model " + entry.ModelId;
                if (!File.Exists(path)) state += " · Source missing; reconnect the source or locate its folder";
                var row = new StackPanel { Margin = new Thickness(0, 3, 0, 4) };
                row.Children.Add(Ui.Text(basename + "\n" + state, 12, Ui.Muted));
                var review = Ui.Button("Review and import…", () => Run(() => ImportInstallerModelAsync(session, basename)));
                review.IsEnabled = File.Exists(path) && (entry is null || entry.State == "declined");
                var decline = Ui.Button("Skip this package", () => Run(() => DeclineInstallerModelAsync(session, basename)));
                decline.IsEnabled = entry is null || entry.State == "declined";
                row.Children.Add(Ui.Bar(review, decline)); installerModelRows.Children.Add(row);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
        {
            installerModelSession = null; installerModelRows.Children.Clear();
            installerModelStatus.Text = "Installer model setup needs review. " + error.Message;
        }
    }

    private async Task LocateInstallerModelSourceAsync(InstallerSetupSession session)
    {
        await RequireInstallerSetupCurrentAsync(session);
        var picker = new OpenFolderDialog { Title = "Locate the folder containing the selected installer model packages", Multiselect = false };
        if (picker.ShowDialog(this) != true) return;
        await RequireInstallerSetupCurrentAsync(session);
        installerModelSourceOverride = InstallerModelSetup.LocalDirectory(picker.FolderName);
        installerModelOverrideIntent = session.Intent.SelectionSha256;
        await RefreshInstallerModelSetupAsync();
    }

    private async Task DeclineInstallerModelAsync(InstallerSetupSession session, string basename)
    {
        await RequireInstallerSetupCurrentAsync(session);
        if (!Confirm("Skip " + basename + " for this installer selection? Existing models and files remain available. You can review this package again later.")) return;
        await RequireInstallerSetupCurrentAsync(session);
        var directory = DesktopInstancePaths.Current.UserDataDirectory;
        var ledger = InstallerModelSetup.ReadLedger(directory, session.Target.OwnerSid);
        InstallerModelSetup.WriteLedger(directory, session.Target.OwnerSid, ledger.Revision,
            value => InstallerModelSetup.Decline(value, session.Target, basename));
        await RefreshInstallerModelSetupAsync();
    }

    private async Task ImportInstallerModelAsync(InstallerSetupSession session, string basename)
    {
        await RequireInstallerSetupCurrentAsync(session);
        if (!session.Intent.SelectedPackages.Contains(basename, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("This package was not selected by the captured installer intent.");
        var source = installerModelSourceOverride ?? session.Intent.SourceDirectory;
        var path = Path.Combine(InstallerModelSetup.LocalDirectory(source), basename);
        var directory = DesktopInstancePaths.Current.UserDataDirectory;
        var owner = session.Target.OwnerSid;
        var attempted = false;
        // Repository is read through the captured owner; no settings refresh can retarget it.
        var hostSettings = await session.Client.GetAsync<HostSettings>("settings.get", cancellationToken: Lifetime.Token);
        await RequireInstallerSetupCurrentAsync(session);
        async Task RequireReviewedDestinationAsync()
        {
            await RequireInstallerSetupCurrentAsync(session);
            var current = await session.Client.GetAsync<HostSettings>("settings.get", cancellationToken: Lifetime.Token);
            await RequireInstallerSetupCurrentAsync(session);
            if (current.Revision != hostSettings.Revision || !DatabaseLocations.SamePath(current.ModelDirectory, hostSettings.ModelDirectory))
                throw new InvalidOperationException("The reviewed model repository or settings revision changed. Inspect the original outcome and review the destination again.");
        }
        var scope = new InstallerPackageImport(session.Client, hostSettings.ModelDirectory, hostSettings.Revision,
            RequireReviewedDestinationAsync,
            async (package, sha256) =>
            {
                var actual = await session.Client.GetAsync<List<ModelRecord>>("models.list", cancellationToken: Lifetime.Token);
                await RequireInstallerSetupCurrentAsync(session);
                if (actual.Any(model => model.PackageId == package.Package.Id && model.PackageVersion == package.Package.Version))
                    throw new InvalidOperationException("This local Worker already lists a possible import of that package. Inspect the existing model before another import; its name/version alone does not prove a matching archive.");
                var ledger = InstallerModelSetup.ReadLedger(directory, owner);
                InstallerModelSetup.WriteLedger(directory, owner, ledger.Revision,
                    value => InstallerModelSetup.Begin(value, session.Target, basename, sha256));
                attempted = true; // Durable conservative fence precedes the client call.
            },
            (model, sha256, matchesReview) =>
            {
                // Synchronous persistence to ORIGINAL captured coordinates, before any
                // current-connection guard or follow-up await can lose the received ID.
                var ledger = InstallerModelSetup.ReadLedger(directory, owner);
                InstallerModelSetup.WriteLedger(directory, owner, ledger.Revision,
                    value => InstallerModelSetup.RecordResponse(value, session.Target, basename, sha256, model, matchesReview));
            },
            async (model, sha256) =>
            {
                var actual = await session.Client.GetAsync<List<ModelRecord>>("models.list", cancellationToken: Lifetime.Token);
                await RequireInstallerSetupCurrentAsync(session);
                var ledger = InstallerModelSetup.ReadLedger(directory, owner);
                InstallerModelSetup.WriteLedger(directory, owner, ledger.Revision,
                    value => InstallerModelSetup.Confirm(value, session.Target, basename, sha256, model, actual));
            });
        try { await ImportModelPackageCore(path, scope); }
        catch (Exception error) when (attempted && error is not OutOfMemoryException and not AccessViolationException)
        {
            installerModelStatus.Text = "The original model import outcome needs review. It will not be retried. " + error.Message;
            installerModelRows.Children.Clear();
            throw new InvalidOperationException("Inspect the original local model import before another action. Its attempt was retained and will not be replayed.", error);
        }
        await RefreshInstallerModelSetupAsync();
    }
}
