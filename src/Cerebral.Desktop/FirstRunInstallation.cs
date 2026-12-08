using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Cerebral.Client;
using Cerebral.Core;
using Microsoft.Win32;

namespace Cerebral.Desktop;

internal enum FirstRunInstallationAction { Continue, OfferSetup, Repair }
internal sealed record FirstRunInstallationDecision(FirstRunInstallationAction Action, string? Issue = null);

/// <summary>
/// Ordinary desktop bootstrap only. This UI selects a complete native installer;
/// it never writes registration, creates a Worker/database or changes enrollment.
/// </summary>
public static class FirstRunInstallation
{
    public static int? BeforeStartup(string[] args, bool explicitPortable, string application)
        => BeforeStartup(args, explicitPortable, application, null);

    public static int? BeforeStartup(string[] args, bool explicitPortable, string application,
        DesktopDatabaseMaintenance? startupAdmission)
    {
        if (!OperatingSystem.IsWindows() || ExplicitMode(args, explicitPortable || InstallationPaths.IsPortable,
                Environment.GetEnvironmentVariable(DesktopInstancePaths.SourceDataEnvironmentVariable) is not null ||
                Environment.GetEnvironmentVariable(DesktopInstancePaths.SourceProgramEnvironmentVariable) is not null)) return null;
        try
        {
            var registration = InstallationPaths.InspectRegistration();
            // Read the protected transport independently. An orphaned service or
            // resident binding is existing state, never clean first-run absence.
            var resident = InstalledWorkerBindingStore.ReadRegisteredUser();
            var transportPresent = resident is not null || InstalledWorkerBindingStore.ReadRegistered() is not null;
            var decision = Decide(registration, InstallationPaths.InstallDirectory, transportPresent);
            if (decision.Action == FirstRunInstallationAction.Repair)
                throw new InvalidDataException(decision.Issue);
            InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User?.Value ?? throw new UnauthorizedAccessException("The signed-in owner could not be identified.");
            if (decision.Action == FirstRunInstallationAction.Continue)
            {
                RequireCompleted(registration, resident, owner);
                return null;
            }
            var dialog = CreateSetupDialog(application, registration, owner, startupAdmission);
            dialog.ShowDialog();
            return dialog.ExitCode;
        }
        catch (Exception error) when (Operational(error))
        {
            MessageBox.Show("Cerebral cannot select stored state yet. " + error.Message +
                "\n\nOpen the complete Cerebral Setup kit to inspect or repair this installation. Existing files and registration were not changed by this startup check.",
                "Pegasus Cerebral setup required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 2;
        }
    }

    internal static bool ExplicitMode(string[] args, bool portable, bool inheritedSource) => portable || inheritedSource ||
        args.Contains("--source-local", StringComparer.Ordinal) || args.Contains("--diagnostics", StringComparer.Ordinal) ||
        args.Any(value => value.StartsWith("--check-", StringComparison.Ordinal) || value.StartsWith("--inspect-", StringComparison.Ordinal));

    internal static FirstRunInstallationDecision Decide(InstallationPaths.RegistrationSnapshot registration,
        string runningRoot, bool transportPresent)
    {
        if (registration.Version != 1) return new(FirstRunInstallationAction.Repair, "The registration format is unsupported.");
        return registration.State switch
        {
            InstallationPaths.RegistrationState.Absent when !transportPresent => new(FirstRunInstallationAction.OfferSetup),
            InstallationPaths.RegistrationState.Absent => new(FirstRunInstallationAction.Repair,
                "Worker enrollment exists without complete installation paths. Review the existing installation rather than creating another binding."),
            InstallationPaths.RegistrationState.Complete when Same(registration.InstallDirectory, runningRoot) => new(FirstRunInstallationAction.Continue),
            InstallationPaths.RegistrationState.Complete => new(FirstRunInstallationAction.Repair,
                "This application is outside the registered installation. Open the installed application or use Setup to review the selected program folder."),
            InstallationPaths.RegistrationState.Partial => new(FirstRunInstallationAction.Repair,
                "The registered paths are incomplete or malformed; they will not be replaced by defaults."),
            _ => new(FirstRunInstallationAction.Repair,
                "The installation registration could not be read; unavailable registration is not a fresh installation.")
        };
    }

    internal static void RequireCompleted(InstallationPaths.RegistrationSnapshot registration,
        InstalledUserWorkerBinding? resident, string ownerSid)
    {
        if (registration.Version != 1 || registration.State != InstallationPaths.RegistrationState.Complete ||
            registration.InstallDirectory is null || registration.BaseDirectory is null || registration.DataDirectory is null ||
            registration.UserDataDirectory is null || resident is null)
            throw new InvalidDataException("The installation paths and resident Worker enrollment are not both complete.");
        resident.Validate();
        var worker = Path.Combine(registration.InstallDirectory, "Applications", "Worker", "Cerebral.Worker.exe");
        if (resident.OwnerSid != ownerSid || !Same(resident.WorkerExecutable, worker) || !Same(resident.DataDirectory, registration.DataDirectory))
            throw new InvalidDataException("The resident Worker does not match the reviewed Windows owner and registered program/data folders.");
    }

    private static bool Same(string? first, string? second) => first is not null && second is not null &&
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);
    private static bool Operational(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or Win32Exception or CryptographicException or System.Security.SecurityException or NotSupportedException or JsonException or BadImageFormatException;

    private static SetupDialog CreateSetupDialog(string application, InstallationPaths.RegistrationSnapshot baseline, string ownerSid,
        DesktopDatabaseMaintenance? startupAdmission)
    {
        // Only OfferSetup reaches this factory, and its caller always exits after
        // review. Release admission before Setup can launch installed Configuration.
        startupAdmission?.Dispose();
        // Configuration reaches first-run review before its normal Application
        // and theme startup. Initialize only the view; registration stays untouched.
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Ui.EnsureTheme(app);
        return new SetupDialog(application, baseline, ownerSid);
    }

    private sealed class SetupDialog : Window
    {
        private readonly string application;
        private readonly InstallationPaths.RegistrationSnapshot baseline;
        private readonly string ownerSid;
        private readonly TextBlock status = Ui.Text("Choose the complete current setup kit. Custom locations are selected in its installer wizard.");
        private readonly Button choose;
        private readonly Button close;
        private bool busy;
        private bool dispatched;
        private bool closeRequested;
        internal int ExitCode { get; private set; } = 2;

        internal SetupDialog(string application, InstallationPaths.RegistrationSnapshot baseline, string ownerSid)
        {
            this.application = application; this.baseline = baseline; this.ownerSid = ownerSid;
            Title = "Set up Pegasus Cerebral"; Width = 700; Height = 600; MinWidth = 570; MinHeight = 440;
            WindowStartupLocation = WindowStartupLocation.CenterScreen; Background = Ui.Paper; Foreground = Ui.Ink;
            var body = new StackPanel { Margin = new Thickness(20) };
            body.Children.Add(Ui.Text("Cerebral has not been registered on this computer", 20));
            body.Children.Add(Ui.Text("Review the standard locations below. Setup installs the program and establishes its protected resident Worker registration before normal desktop startup. This window does not create a database or install a Windows Worker service."));
            var defaults = InstallationPaths.SetupDefaults;
            var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 14), Text =
                $"Program: {defaults.InstallDirectory}\nDatabase, settings and logs: {defaults.DataDirectory}\n" +
                $"User state: {defaults.UserDataDirectory}\nProjects: {defaults.ProjectsDirectory}\n" +
                $"Models: {defaults.ModelsDirectory}\nPortable tools: {defaults.ToolsDirectory}\nShared files: {defaults.SharedDirectory}" };
            body.Children.Add(preview);
            body.Children.Add(Ui.Text("Choose Cerebral-Setup.exe with its adjacent Core, Support, kit.ini, installation-manifest.ps1 and installation-manifest.p7s files. The kit must match the fixed public Pegasus signing identity. Windows trust installation is a separate explicit choice, with elevation for Setup only. Main and Configuration remain ordinary user applications."));
            status.Margin = new Thickness(0, 14, 0, 14); body.Children.Add(status);
            choose = Ui.Button("Choose setup kit…", () => _ = StartSelectedAsync(), true);
            close = Ui.Button("Cancel", () =>
            {
                if (busy) WindowState = WindowState.Minimized;
                else Close();
            });
            body.Children.Add(Ui.Bar(choose, close));
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            DevelopmentModeBranding.Apply(this);
            Closing += (_, e) =>
            {
                if (!busy) return;
                e.Cancel = true; closeRequested = true;
                // Hide ends WPF's modal dispatcher frame and would release the
                // startup caller before the original installer is observed.
                WindowState = WindowState.Minimized;
            };
        }

        private async Task StartSelectedAsync()
        {
            if (busy || dispatched) return;
            var picker = new OpenFileDialog { Title = "Choose the complete Cerebral Setup kit", Filter = "Cerebral Setup (Cerebral-Setup.exe)|Cerebral-Setup.exe", CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            busy = true; choose.IsEnabled = false; close.Content = "Minimize";
            try
            {
                if (DevelopmentMode.Current.Enabled)
                    throw new InvalidOperationException("Automatic installation and Windows trust setup require verification enabled. Close this copy and relaunch with --no-dev-mode. Explicit source and portable Development mode launches remain available.");
                status.Text = "Verifying the pinned detached signature, complete retained kit inventory and running desktop cohort…";
                var reviewed = await Task.Run(() =>
                {
                    var admission = BootstrapKitAdmission.Open(picker.FileName);
                    try { admission.RequireRunningDesktop(); return admission; }
                    catch { admission.Dispose(); throw; }
                });
                using var kit = reviewed;
                if (closeRequested) return;
                var installTrust = false;
                try { RequireSystemTrusted(kit); }
                catch (SignatureAdmissionException)
                {
                    if (MessageBox.Show(this, "The complete kit matches the fixed public Pegasus signing identity, but Windows does not yet accept every required signature.\n\n" +
                        "Install the public Pegasus root in LocalMachine Root and its publisher in LocalMachine TrustedPublisher? This trusts code signed by that identity on this computer. Setup will request normal Windows elevation.\n\n" +
                        "Root SHA256: " + BootstrapKitAdmission.RootCertificateSha256 + "\nPublisher SHA256: " + BootstrapKitAdmission.PublisherCertificateSha256 +
                        "\n\nContinue with Windows trust installation selected?", "Install Pegasus Windows trust", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                        MessageBoxResult.No) != MessageBoxResult.Yes)
                    { status.Text = "Windows trust installation was not approved. Setup was not started."; return; }
                    installTrust = true;
                }
                if (Same(InstallationPaths.InstallDirectory, InstallationPaths.SetupDefaults.InstallDirectory))
                    throw new InvalidOperationException("This copy is already running from the standard install target. Close it, then run the external setup kit directly so Setup can copy or register that target without an active desktop process.");
                if (InstallationPaths.InspectRegistration() != baseline ||
                    InstalledWorkerBindingStore.ReadRegisteredUser() is not null || InstalledWorkerBindingStore.ReadRegistered() is not null)
                    throw new InvalidDataException("Installation state changed while the kit was being reviewed. Review Setup before another attempt.");
                var start = new ProcessStartInfo(kit.InstallerPath) { UseShellExecute = true, Verb = "runas", WorkingDirectory = kit.DirectoryPath };
                start.ArgumentList.Add("/OWNER_SID=" + ownerSid);
                start.ArgumentList.Add(installTrust ? "/TRUST=1" : "/TRUST=0");
                status.Text = "Waiting for the original Cerebral installer. Completed or uncertain work will not be replayed.";
                dispatched = true;
                Process? started;
                try { started = Process.Start(start); }
                catch (Win32Exception error) when (error.NativeErrorCode == 1223) { dispatched = false; throw; }
                using var child = started ?? throw new IOException("The selected installer did not return a process handle; its launch outcome is unknown.");
                // No timeout, cancellation, replacement process or second launch.
                var observationFailed = false;
                try { await child.WaitForExitAsync(CancellationToken.None); }
                catch (Exception error) when (Operational(error))
                {
                    observationFailed = true;
                    status.Text = "The original installer outcome is uncertain. Keeping its original process and admitted kit retained until exit; no retry will be made.";
                    await Task.Run(() =>
                    {
                        while (true)
                        {
                            try { if (child.WaitForExit(1000)) return; }
                            catch (Exception failure) when (Operational(failure)) { Thread.Sleep(1000); }
                        }
                    });
                }
                if (observationFailed)
                {
                    ExitCode = 3;
                    status.Text = "The original installer has exited, but its earlier observation failed. Keep that outcome uncertain and review its setup details before any further action.";
                    return;
                }
                if (child.ExitCode != 0)
                {
                    ExitCode = 3;
                    status.Text = "Setup exited with code " + child.ExitCode + ". Its partial work is retained. Review the original setup details; this window will not retry it.";
                    return;
                }
                RequireSystemTrusted(kit);
                var after = InstallationPaths.InspectRegistration();
                var enrollment = InstalledWorkerBindingStore.ReadRegisteredUser();
                RequireCompleted(after, enrollment, ownerSid);
                kit.RequireInstalledPayload(after.InstallDirectory!);
                if (InstallationPaths.InspectRegistration() != after || InstalledWorkerBindingStore.ReadRegisteredUser() != enrollment)
                    throw new InvalidDataException("Registration changed during setup verification.");
                ExitCode = 0;
                var entry = Path.Combine(after.InstallDirectory!, "Applications", "Desktop", "Cerebral." + application + ".exe");
                status.Text = "Setup completed and its resident enrollment matches. Close this original copy, then open the installed " +
                    (application == "Integrator" ? "Configuration" : "Cerebral") + " from the Start menu.\n\nInstalled application: " + entry +
                    "\n\nThis copy will not continue against the newly registered data.";
            }
            catch (Win32Exception error) when (!dispatched && error.NativeErrorCode == 1223)
            { status.Text = "Windows elevation was declined. No installer was dispatched by this window."; }
            catch (Exception error) when (Operational(error))
            {
                ExitCode = dispatched ? 3 : 2;
                status.Text = (dispatched ? "Setup outcome needs review; no retry was made. " : "Setup was not started. ") + error.Message;
            }
            finally { FinishReview(); }
        }

        private void FinishReview()
        {
            busy = false; close.Content = "Close";
            choose.IsEnabled = !dispatched && !closeRequested;
            if (closeRequested && !dispatched)
            {
                closeRequested = false;
                Close();
            }
            else if (dispatched && WindowState == WindowState.Minimized)
            {
                closeRequested = false;
                WindowState = WindowState.Normal;
                Activate();
            }
        }
    }

    private static void RequireSystemTrusted(BootstrapKitAdmission kit)
    {
        var trustMissing = false;
        kit.InspectRetainedCode((handle, path) =>
        {
            var result = CodeSignatureVerification.VerifyHeldFile(handle, path);
            if (result.State == CodeSignatureVerificationState.Trusted &&
                result.PublisherSha256 == BootstrapKitAdmission.PublisherCertificateSha256) return;
            if (result.State == CodeSignatureVerificationState.Refused && result.Issue is
                "authenticode_status_800b0109" or "authenticode_status_800b010a")
            { trustMissing = true; return; }
            throw new InvalidDataException("A required bootstrap file has an invalid signature or unexpected publisher. Windows trust installation cannot repair this kit.");
        });
        if (trustMissing) throw new SignatureAdmissionException();
    }
    private sealed class SignatureAdmissionException : IOException
    {
        internal SignatureAdmissionException() : base("The required Pegasus signatures are not accepted by Windows trust. The installer must complete the explicitly selected trust step before normal startup.") { }
    }
}
