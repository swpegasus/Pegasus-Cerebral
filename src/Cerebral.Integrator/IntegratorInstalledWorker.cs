using System.IO;
using System.Security.Principal;
using System.Windows;
using Cerebral.Client;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Integrator;

public sealed partial class IntegratorWindow
{
    private sealed class OwnerPipePreview
    {
        public bool Ready { get; set; }
        public string Owner { get; set; } = "";
        public string OwnerSid { get; set; } = "";
        public string Transport { get; set; } = "";
        public bool ServiceChanged { get; set; }
        public string Worker { get; set; } = "";
        public string Data { get; set; } = "";
        public bool PreservesBindingId { get; set; }
        public bool ChangesMachine { get; set; }
    }

    private async Task SetupInstalledWorker()
    {
        RequireWorkerManagementAllowed("enroll an installed Worker");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installed Worker setup requires Windows.");
        if (!ManagementProcess.UsesRegisteredInstallation)
                throw new InvalidOperationException("Desktop Worker setup requires the registered installation. Use the full installer for an unregistered copied application.");

        using var identity = WindowsIdentity.GetCurrent();
        var ownerSid = identity.User?.Value
            ?? throw new UnauthorizedAccessException("The signed-in Windows user could not be identified.");
        var existing = InstalledWorkerBindingStore.ReadRegisteredUser();
        var data = existing?.DataDirectory ?? DesktopInstancePaths.Current.DataDirectory;
        var previewText = await ManagementProcess.RunAsync(
            ["inspect-user-worker", "--owner-sid", ownerSid, "--data", data], Lifetime.Token);
        var preview = Ui.Parse<OwnerPipePreview>(previewText);
        if (!preview.Ready || preview.ChangesMachine || preview.ServiceChanged || preview.Transport != "installed-user-pipe" || preview.OwnerSid != ownerSid ||
            !string.Equals(preview.Data, data, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The installed Worker preview did not match the requested owner and data folder.");

        var action = preview.PreservesBindingId ? "update" : "register";
        if (!Confirm($"Review the desktop Worker {action}:\n\n" +
                     $"Windows owner: {preview.Owner}\nOwner SID: {preview.OwnerSid}\n" +
                      $"Worker: {preview.Worker}\nData: {preview.Data}\n\n" +
                      "Close Main and any existing Worker normally first. Any legacy service must already be stopped; this action does not control Windows services. Continue to the same-owner Windows elevation prompt?")) return;

        SetStatus("Waiting for Windows to apply the reviewed installed Worker configuration…");
        await ManagementProcess.RunElevatedAsync(
            ["register-user-worker", "--owner-sid", ownerSid, "--confirmed-owner-sid", ownerSid, "--data", data], Lifetime.Token);
        var enrolled = InstalledWorkerBindingStore.ReadRegisteredUser()
            ?? throw new IOException("Windows management returned without an installed Worker binding.");
        if (enrolled.OwnerSid != ownerSid || !InstalledWorkerBinding.PathEquals(enrolled.DataDirectory, data, true) ||
            !InstalledWorkerBinding.PathEquals(enrolled.WorkerExecutable, preview.Worker, false))
            throw new InvalidDataException("The protected installed Worker binding does not match the reviewed owner and paths.");

        var saved = ConnectionStore.Read();
        saved = ConnectionStore.SaveFromIntegrator(
            ConnectionPreferences.ForInstalledUserPipe(saved.Preferences?.AutoStartLocalServices ?? true), saved.Revision);
        SetStatus("Desktop Worker registered. Checking its ordinary user pipe…");
        await LocalServiceStartup.EnsureInstalledUserPipeAsync(saved, Lifetime.Token);
        await ConnectAsync();
        SetStatus("Desktop Worker is connected through its protected ordinary user pipe.");
    }
}
