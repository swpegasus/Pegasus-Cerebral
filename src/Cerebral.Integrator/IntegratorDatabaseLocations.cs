using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    private readonly TextBlock databaseLocationSummary = Ui.Text("Refresh to inspect this desktop's operational database selection.", 13, Ui.Muted);
    private DatabaseLocationPreview? databaseLocationPreview;

    private sealed record DatabaseLocationPreview(DatabaseLocationSnapshot Location, string ConnectionRevision,
        CerebralClient? Client, string Transport, LocalWorkerEndpoint? Endpoint);

    private UIElement CoreDatabaseLocationsContent()
    {
        databaseLocationSummary.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(databaseLocationSummary, "ConfigurationDatabaseLocationSummary");
        var content = new StackPanel();
        content.Children.Add(databaseLocationSummary);
        content.Children.Add(Ui.Text("One folder holds cerebral.db and engine.db. A fresh folder starts core operational records with defaults, including conversations, agent profiles and engine history. Switching back uses the selected originals. No databases are copied, merged or deleted.", 13, Ui.Muted));
        content.Children.Add(Ui.Text("Cortex keeps its independent database location. Desktop preferences, installed owner binding, locks and discovery, engine A/B selection and packages, model files and other file-backed state keep their current locations.", 13, Ui.Muted));
        var refresh = Ui.Button("Refresh database paths", () => Run(RefreshDatabaseLocationsAsync));
        var fresh = Ui.Button("Use a fresh database folder…", () => Run(() => ChooseDatabaseLocationAsync("fresh", false)));
        var existing = Ui.Button("Use existing databases…", () => Run(() => ChooseDatabaseLocationAsync("existing", false)));
        var original = Ui.Button("Use original database folder…", () => Run(() => ChooseDatabaseLocationAsync("existing", true)));
        AutomationProperties.SetAutomationId(refresh, "ConfigurationDatabaseLocationRefresh");
        AutomationProperties.SetAutomationId(fresh, "ConfigurationDatabaseLocationFresh");
        AutomationProperties.SetAutomationId(existing, "ConfigurationDatabaseLocationExisting");
        AutomationProperties.SetAutomationId(original, "ConfigurationDatabaseLocationOriginal");
        content.Children.Add(Ui.Bar(refresh, fresh, existing, original));
        refresh.IsEnabled = fresh.IsEnabled = existing.IsEnabled = original.IsEnabled = !isolatedSettingsPresetFixture;
        ServiceStatusChanged += (_, _) =>
        {
            // Do not let a display from an old client survive a same-endpoint reconnect.
            if (databaseLocationPreview is { Client: { } prior } && (!IsConnected || !ReferenceEquals(Client, prior)))
            {
                databaseLocationPreview = null;
                databaseLocationSummary.Text = "The connection changed. Refresh database paths before choosing a folder.";
            }
        };
        return SettingsSection("Core operational databases", "Changing this selection requires Main to be closed, then saves and closes Configuration, stops its exact local Worker, and reopens Configuration after the offline selection succeeds.", content);
    }

    private Task RefreshDatabaseLocationsAsync()
    {
        RequireWorkerManagementAllowed("change core database locations");
        var saved = ConnectionStore.Read();
        var preferences = saved.Preferences ?? throw new InvalidOperationException(saved.Error ?? "Repair the local connection first.");
        if (ExistingWorkerAttachment is not null || preferences.Transport is not ("pipe" or "installed-user-pipe"))
            throw new InvalidOperationException("Database switching is available only for this desktop's ordinary local user Worker. Remote, headless, service and privately attached Workers must be managed from their owning desktop while offline.");
        var paths = DesktopInstancePaths.Current;
        var data = preferences.Transport == "installed-user-pipe"
            ? (InstalledWorkerBindingStore.ReadRegisteredUser() ?? throw new InvalidOperationException("The installed desktop Worker enrollment is unavailable.")).DataDirectory
            : preferences.LocalDataDirectory ?? throw new InvalidOperationException("The local Worker data directory is missing.");
        if (!DatabaseLocations.SamePath(data, paths.DataDirectory))
            throw new InvalidOperationException("The selected Worker and this desktop use different data roots. Open Configuration for the exact owning desktop before changing its database location.");
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User?.Value ?? throw new UnauthorizedAccessException("The Windows data owner identity is unavailable.");
        var location = DatabaseLocations.Resolve(data, owner); // Metadata only: no SQLite admission or open.
        databaseLocationPreview = new(location, saved.Revision, IsConnected ? Client : null, preferences.Transport, preferences.LocalEndpoint);
        databaseLocationSummary.Text = $"Selected database folder: {location.DatabaseDirectoryPath}\nCore database: {location.DatabasePath}\nEngine database: {location.EngineDatabasePath}\nRetained installation data: {location.DataDirectory}\nSelection revision: {location.Revision} · metadata only; database admission runs after shutdown.";
        return Task.CompletedTask;
    }

    private void RequireCurrentDatabasePreview(DatabaseLocationPreview preview)
    {
        if (ConnectionStore.Read().Revision != preview.ConnectionRevision ||
            preview.Client is not null && (!IsConnected || !ReferenceEquals(Client, preview.Client)) ||
            preview.Client is null && IsConnected ||
            DatabaseLocations.Resolve(preview.Location.DataDirectory, preview.Location.OwnerId).SelectionSha256 != preview.Location.SelectionSha256)
            throw new InvalidOperationException("The connection or database selection changed during review. Refresh database paths and review the new selection.");
    }

    private async Task ChooseDatabaseLocationAsync(string admission, bool original)
    {
        await RefreshDatabaseLocationsAsync();
        var preview = databaseLocationPreview!;
        string target;
        if (original) target = preview.Location.DataDirectory;
        else
        {
            var picker = new OpenFolderDialog
            {
                Title = admission == "fresh" ? "Choose an empty dedicated folder for fresh Cerebral databases" : "Choose the folder containing existing Cerebral databases",
                Multiselect = false,
                InitialDirectory = preview.Location.DataDirectory
            };
            if (picker.ShowDialog(this) != true) return;
            target = picker.FolderName;
        }
        target = DatabaseLocations.ValidateDatabaseDirectory(preview.Location.DataDirectory, target);
        RequireCurrentDatabasePreview(preview);
        if (DatabaseLocations.SamePath(target, preview.Location.DatabaseDirectoryPath))
            throw new InvalidOperationException("That database folder is already selected. Nothing was switched.");
        if (DesktopApplicationInstance.ObserveExisting("Pegasus.Cerebral.Orchestrator") != DesktopApplicationPresence.Absent)
            throw new InvalidOperationException("Close Main normally using its tray Exit action, then review this selection again. Main is still open or its absence cannot be verified.");
        var boundary = admission == "fresh"
            ? "The selected folder must be empty. Core operational records will start with defaults; your current databases stay in place."
            : "The existing databases must belong to this Windows data owner and pass read-only admission. Their existing operational state will be used.";
        if (!Confirm($"Current database folder:\n{preview.Location.DatabaseDirectoryPath}\n\nProposed database folder:\n{target}\n\n{boundary}\n\nCortex, model files, engine packages, owner binding and file-backed preferences stay at their current locations. No copy, merge or deletion occurs.\n\nSave Configuration, stop the selected local Worker once, close this window and reopen it after switching?")) return;
        RequireCurrentDatabasePreview(preview);
        await CompleteDatabaseLocationHandoffAsync(preview, target, admission);
    }

    private async Task CompleteDatabaseLocationHandoffAsync(DatabaseLocationPreview preview, string target, string admission)
    {
        // Freeze editing before saving. Keep ordinary close refusal and all existing draft APIs.
        IsEnabled = false;
        try
        {
            await FlushInstructionDraftsAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (instructionDrafts.Values.Any(value => value.Draft.NeedsAttention))
                throw new InvalidOperationException("Prompt drafts are not confirmed saved. Resolve or retain them before switching database folders.");
            if (settingsLayoutSession is { Dirty: true })
            {
                if (settingsPresetClient is not { IsCurrent: true } layoutOwner)
                    throw new InvalidOperationException("The settings layout has an unsaved draft. Reconnect and save it before switching databases.");
                await FlushSettingsLayoutAsync(layoutOwner);
                if (settingsLayoutSession.Dirty || settingsLayoutSession.Blocked)
                    throw new InvalidOperationException("The settings layout save is not confirmed. Nothing was switched.");
            }
            RequireCurrentDatabasePreview(preview);
            using var handoff = await DatabaseLocationHandoff.PrepareAsync(preview.Location, target, admission);
            RequireCurrentDatabasePreview(preview);
            // No automatic restart here. The held exact endpoint's existing stop path verifies
            // peer/process/data ownership and confirms exit. A refusal never proceeds to Close.
            if (preview.Transport == "installed-user-pipe")
                await LocalDevelopment.StopInstalledUserPipeAsync(Lifetime.Token);
            else if (preview.Endpoint is { } endpoint)
                await LocalDevelopment.StopPipeAsync(endpoint, Lifetime.Token, preview.Location.DataDirectory);
            else throw new InvalidOperationException("The exact local Worker endpoint is unavailable. No selection was dispatched.");
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnClosed(object? sender, EventArgs args)
            {
                try { handoff.CommitAfterClose(); closed.TrySetResult(); }
                catch (Exception error) { closed.TrySetException(error); }
            }
            Closed += OnClosed;
            try
            {
                SetStatus("Local Worker stopped. Closing Configuration for the reviewed database selection…");
                Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally { Closed -= OnClosed; }
        }
        finally { if (!Lifetime.IsCancellationRequested) IsEnabled = true; }
    }
}

/// <summary>One live parent/child handoff. No persistent/replayable plan and no hot rebinding.</summary>
internal sealed class DatabaseLocationHandoff : IDisposable
{
    internal const string Selector = "--complete-database-location-handoff";
    private const int MaximumMessageCharacters = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(CerebralJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 8
    };
    internal sealed record Plan(int Version, int ParentPid, long ParentStartedUtcTicks, string DesktopExecutable,
        string DataDirectory, string DatabaseDirectory, string SelectionSha256, long Revision, string Admission,
        bool SourceLocal, bool Portable, string InstallDirectory);
    private readonly Process child;
    private bool committed;
    private DatabaseLocationHandoff(Process child) => this.child = child;

    internal static async Task<DatabaseLocationHandoff> PrepareAsync(DatabaseLocationSnapshot location, string target, string admission)
    {
        using var parent = Process.GetCurrentProcess();
        var executable = Environment.ProcessPath ?? throw new IOException("The Configuration executable is unavailable.");
        if (!Path.GetFileName(executable).Equals("Cerebral.Integrator.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Reopen Configuration using its application executable before switching databases.");
        var paths = DesktopInstancePaths.Current;
        RequireExplicitSourceProgram(paths);
        var plan = new Plan(1, parent.Id, parent.StartTime.ToUniversalTime().Ticks, executable,
            location.DataDirectory, target, location.SelectionSha256, location.Revision, admission,
            paths.SourceLocal, paths.Portable, paths.InstallDirectory);
        ValidatePlan(plan, executable, paths);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        DevelopmentMode.PropagateToChild(start);
        ApplyRootBindingToChild(start, plan);
        start.ArgumentList.Add(Selector);
        var process = Process.Start(start) ?? throw new IOException("The private database handoff could not start.");
        var result = new DatabaseLocationHandoff(process);
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(plan, Json));
            await process.StandardInput.FlushAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (await ReadLineBoundedAsync(process.StandardOutput, deadline.Token) != "READY")
                throw new InvalidOperationException("The private database handoff did not become ready. Nothing was switched.");
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal void CommitAfterClose()
    {
        if (committed) throw new InvalidOperationException("This database handoff was already consumed.");
        committed = true; // Lost acknowledgment is never automatically replayed.
        child.StandardInput.WriteLine("CLOSED"); child.StandardInput.Flush();
    }

    public void Dispose()
    {
        child.StandardInput.Dispose(); child.StandardOutput.Dispose(); child.Dispose();
    }

    internal static int Run(string[] args)
    {
        var selectionDispatched = false;
        var parentAdmitted = false;
        try
        {
            if (args.Length != 1 || args[0] != Selector || !Console.IsInputRedirected || !Console.IsOutputRedirected)
                throw new ArgumentException("The private database handoff requires its live Configuration parent.");
            using var inputDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var input = new StreamReader(Console.OpenStandardInput());
            var body = ReadLineBoundedAsync(input, inputDeadline.Token).GetAwaiter().GetResult();
            if (body is null) return 2;
            var plan = JsonSerializer.Deserialize<Plan>(body, Json)
                ?? throw new InvalidDataException("The database handoff plan is missing.");
            var executable = Environment.ProcessPath ?? throw new IOException("The handoff executable is unavailable.");
            // Source startup publishes these exact immutable roots. Require that bound
            // inheritance before using its fixed root arguments; never fall back to defaults.
            var inherited = DesktopInstancePaths.ReadInheritedSource();
            if (plan.SourceLocal != (inherited is not null) || inherited is not null &&
                (!DatabaseLocations.SamePath(inherited.DataDirectory, plan.DataDirectory) ||
                 !DatabaseLocations.SamePath(inherited.InstallDirectory, plan.InstallDirectory)))
                throw new InvalidDataException("The handoff lost or changed its original source desktop binding.");
            var paths = DesktopInstancePaths.InitializeConfiguration(RootArguments(plan), ManagementProcess.UsesRegisteredInstallation,
                inherited?.InstallDirectory ?? ManagementProcess.SourceProgramDirectory);
            ValidatePlan(plan, executable, paths);
            RequireExplicitSourceProgram(paths);
            if (paths.Portable) PortablePackageAdmission.VerifyAt(paths.InstallDirectory);
            using var parent = Process.GetProcessById(plan.ParentPid);
            using var self = Process.GetCurrentProcess();
            if (parent.Id == self.Id || parent.HasExited || parent.SessionId != self.SessionId ||
                parent.StartTime.ToUniversalTime().Ticks != plan.ParentStartedUtcTicks ||
                parent.MainModule?.FileName is not { } parentImage || !DatabaseLocations.SamePath(parentImage, executable))
                throw new UnauthorizedAccessException("The original Configuration process identity could not be verified.");
            parentAdmitted = true;
            // Hold image files against replacement until selection reaches a known outcome.
            using var ownImage = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var ownAssembly = new FileStream(typeof(Program).Assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read);
            using (DesktopDatabaseMaintenance.Acquire())
            {
                RequireMainAbsent();
                Console.Out.WriteLine("READY"); Console.Out.Flush();
                if (ReadLineBoundedAsync(input, inputDeadline.Token).GetAwaiter().GetResult() != "CLOSED") return 2;
                using var exitDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                parent.WaitForExitAsync(exitDeadline.Token).GetAwaiter().GetResult();
                RequireMainAbsent();
                if (DesktopApplicationInstance.ObserveExisting(ConfigurationPluginSettingsChannel.ApplicationId) != DesktopApplicationPresence.Absent)
                    throw new InvalidOperationException("Configuration still has a desktop owner. Nothing was switched.");
                var worker = ManagementProcess.WorkerPath;
                using var workerImage = new FileStream(worker, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var workerAssembly = new FileStream(Path.Combine(Path.GetDirectoryName(worker)!, "Cerebral.Worker.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
                // Exactly one fixed offline CAS call. The module admits the actual OS/enrolled
                // owner and holds service.lock + root lease. No owner parameter or generic command.
                var response = SelectOnce(worker, plan, () => selectionDispatched = true);
                RequireSelectedResponse(response, plan);
            }
            // Release the admission gate only after the acknowledged offline selection. Keep
            // the inherited immutable desktop binding; ordinary startup resolves the new DB root.
            var reopen = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executable)! };
            DevelopmentMode.PropagateToChild(reopen);
            ApplyRootBindingToChild(reopen, plan);
            foreach (var argument in RootArguments(plan)) reopen.ArgumentList.Add(argument);
            using var reopened = Process.Start(reopen) ?? throw new IOException("The databases were selected, but Configuration could not reopen. Open it normally to inspect the selection.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Database handoff stopped: " + error.Message);
            if (!parentAdmitted) return 2;
            MessageBox.Show("The database handoff stopped. It will not retry automatically.\n\n" + error.Message +
                (selectionDispatched
                    ? "\n\nSelection may have been dispatched and its outcome needs inspection. Open Configuration normally and refresh the database paths before another change."
                    : "\n\nNo database selection was dispatched. Open Configuration normally to continue."),
                "Pegasus Cerebral database location", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 3;
        }
    }

    internal static void ValidatePlan(Plan plan, string executable, DesktopInstancePaths paths)
    {
        if (plan.Version != 1 || plan.ParentPid <= 0 || plan.ParentStartedUtcTicks <= 0 || plan.Revision < 0 ||
            plan.Admission is not ("fresh" or "existing") || plan.SourceLocal && plan.Portable ||
            plan.SourceLocal != paths.SourceLocal || plan.Portable != paths.Portable ||
            !DatabaseLocations.SamePath(plan.DesktopExecutable, executable) ||
            !DatabaseLocations.SamePath(plan.InstallDirectory, paths.InstallDirectory) ||
            !DatabaseLocations.SamePath(plan.DataDirectory, paths.DataDirectory) ||
            plan.SelectionSha256 != DatabaseLocations.MissingSelection &&
                (plan.SelectionSha256.Length != 64 || !plan.SelectionSha256.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("The database handoff does not match this exact desktop binding and selection.");
        _ = DatabaseLocations.ValidateDatabaseDirectory(plan.DataDirectory, plan.DatabaseDirectory);
    }

    // Only these fixed mode/root selectors survive the handoff. Other original command
    // arguments (diagnostics, attachment, actions) are deliberately not replayable.
    internal static string[] RootArguments(Plan plan) => plan.SourceLocal
        ? ["--source-local", DatabaseLocations.CanonicalDirectory(plan.DataDirectory)]
        : plan.Portable ? ["--portable-package"] : [];

    internal static void ApplyRootBindingToChild(ProcessStartInfo start, Plan plan)
    {
        if (plan.SourceLocal)
        {
            start.Environment[DesktopInstancePaths.SourceDataEnvironmentVariable] = plan.DataDirectory;
            start.Environment[DesktopInstancePaths.SourceProgramEnvironmentVariable] = plan.InstallDirectory;
            start.Environment[ConnectionStore.ProcessLocalDataEnvironmentVariable] = Path.Combine(plan.DataDirectory, "Desktop");
        }
        else
        {
            start.Environment.Remove(DesktopInstancePaths.SourceDataEnvironmentVariable);
            start.Environment.Remove(DesktopInstancePaths.SourceProgramEnvironmentVariable);
            start.Environment.Remove(ConnectionStore.ProcessLocalDataEnvironmentVariable);
        }
    }

    private static void RequireExplicitSourceProgram(DesktopInstancePaths paths)
    {
        // Normal --source-local startup takes its program root from the running payload.
        // Preserve that contract: refuse a different inherited program binding instead
        // of reopening under changed plugin/tool roots after committing the selection.
        if (paths.SourceLocal && !DatabaseLocations.SamePath(paths.InstallDirectory, ManagementProcess.SourceProgramDirectory))
            throw new InvalidOperationException("This source desktop inherited a different program root. Reopen Configuration with its original program payload and explicit --source-local data root before changing database locations.");
    }

    internal static void RequireSelectedResponse(string response, Plan plan)
    {
        using var document = JsonDocument.Parse(response);
        var value = document.RootElement;
        using var identity = WindowsIdentity.GetCurrent();
        if (value.GetProperty("version").GetInt32() != 1 ||
            value.GetProperty("ownerId").GetString() != identity.User?.Value ||
            !DatabaseLocations.SamePath(value.GetProperty("dataDirectory").GetString()!, plan.DataDirectory) ||
            !DatabaseLocations.SamePath(value.GetProperty("databaseDirectoryPath").GetString()!, plan.DatabaseDirectory) ||
            value.GetProperty("revision").GetInt64() != checked(plan.Revision + 1) ||
            value.GetProperty("admission").GetString() != plan.Admission ||
            !value.GetProperty("offline").GetBoolean() ||
            (plan.Admission == "existing" && (!value.GetProperty("readOnlyAdmitted").GetBoolean() || value.GetProperty("storageState").GetString() != "existing")) ||
            (plan.Admission == "fresh" && (value.GetProperty("readOnlyAdmitted").GetBoolean() || value.GetProperty("storageState").GetString() != "fresh-empty")))
            throw new InvalidDataException("Database selection returned an unconfirmed result. Inspect the current selection; do not replay this handoff.");
    }

    private static void RequireMainAbsent()
    {
        if (DesktopApplicationInstance.ObserveExisting("Pegasus.Cerebral.Orchestrator") != DesktopApplicationPresence.Absent)
            throw new InvalidOperationException("Main must be normally closed before the database handoff can continue.");
    }

    private static string SelectOnce(string worker, Plan plan, Action dispatched)
    {
        var start = new ProcessStartInfo(worker)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(worker)!
        };
        DevelopmentMode.PropagateToChild(start);
        foreach (var argument in new[] { "manage", "database-location-select", "--data", plan.DataDirectory,
            "--database-directory", plan.DatabaseDirectory, "--expected-selection-sha256", plan.SelectionSha256,
            "--admission", plan.Admission }) start.ArgumentList.Add(argument);
        // Once launch is attempted, a throw or missing Process handle cannot prove that
        // no selector exists. Keep the conservative unknown fence and never replay it.
        dispatched();
        using var process = Process.Start(start) ?? throw new IOException("The offline database selector launch is unconfirmed.");
        var output = DrainBoundedAsync(process.StandardOutput);
        var errors = DrainBoundedAsync(process.StandardError);
        if (!process.WaitForExit(60_000))
        {
            // Do not release the desktop gate while an accepted selector can still commit.
            // Retain the original process, both drains and locks through natural exit.
            MessageBox.Show("The original offline database selector is still running. Cerebral desktop startup remains held until that process exits. It will not be killed or retried. Review this original operation if it does not finish.",
                "Pegasus Cerebral database selection pending", MessageBoxButton.OK, MessageBoxImage.Information);
            process.WaitForExit();
        }
        var result = output.GetAwaiter().GetResult();
        var error = errors.GetAwaiter().GetResult();
        if (process.ExitCode != 0 || result.Truncated || error.Truncated)
            throw new IOException($"The original offline selector exited with code {process.ExitCode}; its result was not admitted. {error.Text}");
        return result.Text;
    }

    private static async Task<(string Text, bool Truncated)> DrainBoundedAsync(StreamReader reader)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[1024];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory())) != 0)
        {
            var keep = Math.Min(count, MaximumMessageCharacters - text.Length);
            text.Append(buffer, 0, keep);
            truncated |= keep != count;
        }
        return (text.ToString(), truncated);
    }

    internal static async Task<string?> ReadLineBoundedAsync(TextReader reader, CancellationToken token)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), token) != 0)
        {
            if (buffer[0] == '\n') return text.ToString().TrimEnd('\r');
            if (text.Length >= MaximumMessageCharacters) throw new InvalidDataException("The private database handoff message exceeded its bound.");
            text.Append(buffer[0]);
        }
        return text.Length == 0 ? null : throw new IOException("The private database handoff message was incomplete.");
    }
}
