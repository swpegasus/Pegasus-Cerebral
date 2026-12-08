using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Core;
using Cerebral.Desktop;
using Microsoft.Win32;

namespace Cerebral.Integrator;

public sealed partial class IntegratorWindow
{
    private (string Source, string? Diagnostic) DefaultComponentInbox()
    {
        string? diagnostic = null;
        try
        {
            var hint = ComponentPackageInbox.ReadInstallerSource(InstallationPaths.InstallDirectory);
            if (hint is not null) return (hint, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or InvalidOperationException)
        {
            // This optional locator is not package authority. A broken setup hint
            // must not prevent the owner from choosing another delivery folder.
            diagnostic = "The installer package-folder hint is unavailable. Choose a folder manually.";
        }
        if (!string.IsNullOrWhiteSpace(settings.SharedDirectory))
        {
            try { return (ComponentPackageInbox.ValidateDirectory(Path.Combine(settings.SharedDirectory, "Plugins")), diagnostic); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { diagnostic = "The configured package folder is unavailable. Choose a folder manually."; }
        }
        return (Path.Combine(DesktopInstancePaths.Current.UserDataDirectory, "Packages", "Plugins"), diagnostic);
    }

    internal async Task ReviewComponentInboxAsync(string? source = null)
    {
        IntegratorPackageOpenRequest? selected = null;
        await packageReview.WaitAsync(Lifetime.Token);
        try
        {
            await IntegratorPackageActivationReadiness.RequireAsync(InitialConnectionSettled, () => ServiceConnected);
            var window = new Window
            {
                Owner = this, Icon = Icon, Title = "Install or update components", Width = 900, Height = 570,
                MinWidth = 520, MinHeight = 350, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Ui.Paper, Foreground = Ui.Ink
            };
            WindowSizing.Attach(window);
            AutomationProperties.SetAutomationId(window, "ComponentPackageInbox");
            var initial = source is null ? DefaultComponentInbox() : (Source: source, Diagnostic: (string?)null);
            var diagnostic = initial.Diagnostic;
            var folder = Ui.Input(initial.Source);
            AutomationProperties.SetAutomationId(folder, "ComponentPackageFolder");
            var rows = Ui.Grid(("Package", "FileName", 3), ("Type", "ExtensionKind", 1),
                ("Bytes", "Length", 1), ("Needs attention", "InspectionError", 3));
            AutomationProperties.SetAutomationId(rows, "ComponentPackageCandidates");
            var status = Ui.Text("", 13, Ui.Muted);
            var approve = Ui.Button("Review selected package", () =>
            {
                if (rows.SelectedItem is not ComponentPackageCandidate { InspectionError: null } candidate) return;
                selected = new(candidate.ExtensionKind == "CerebralPlugin" ? "plugin" : "feature",
                    candidate.CanonicalPath, DateTimeOffset.UtcNow);
                window.DialogResult = true;
            }, true);
            approve.IsEnabled = false;
            AutomationProperties.SetAutomationId(approve, "ComponentPackageReviewSelected");
            rows.SelectionChanged += (_, _) => approve.IsEnabled =
                rows.SelectedItem is ComponentPackageCandidate { InspectionError: null };

            void Refresh()
            {
                try
                {
                    rows.ItemsSource = ComponentPackageInbox.Scan(folder.Text, Lifetime.Token);
                    var summary = rows.Items.Count == 0 ? "No component packages were found. Installed components are unchanged." :
                        $"{rows.Items.Count} package file(s). Select one to review its identity, contents and destination before applying it.";
                    if (!folder.Text.Equals(initial.Source, StringComparison.Ordinal)) diagnostic = null;
                    status.Text = diagnostic is null ? summary : diagnostic + "\n" + summary;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
                {
                    rows.ItemsSource = Array.Empty<ComponentPackageCandidate>();
                    status.Text = error.Message;
                }
            }
            var browse = Ui.Button("Choose folder…", () =>
            {
                var picker = new OpenFolderDialog { Title = "Choose the prepackaged component folder", Multiselect = false };
                if (picker.ShowDialog(window) != true) return;
                folder.Text = picker.FolderName;
                diagnostic = null;
                Refresh();
            });
            var refresh = Ui.Button("Refresh", Refresh);
            var cancel = Ui.Button("Close", () => window.DialogResult = false);
            cancel.IsDefault = true;
            cancel.IsCancel = true;
            var root = new DockPanel { Margin = new Thickness(22) };
            var top = new StackPanel();
            top.Children.Add(Ui.Text("Prepackaged components", 22));
            top.Children.Add(Ui.Text("Add or replace package files in this folder to offer individual component updates. The core installer does not need to be rebuilt.", 13, Ui.Muted));
            top.Children.Add(Ui.Bar(folder, browse, refresh));
            top.Children.Add(status);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);
            var bottom = new StackPanel();
            bottom.Children.Add(Ui.Text("Listing a file does not approve it. Every package gets a separate review. Closing this window or removing an archive does not remove an installed component.", 13, Ui.Muted));
            bottom.Children.Add(Ui.Bar(approve, cancel));
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);
            root.Children.Add(rows);
            window.Content = root;
            window.Loaded += (_, _) => cancel.Focus();
            Refresh();
            window.ShowDialog();
        }
        finally { packageReview.Release(); }
        // Reuse the same owner-bound queue dispatch and package review; the inbox
        // never extracts archives or supplies a second install implementation.
        if (selected is not null) await OpenPackageRequestAsync(selected);
    }
}
