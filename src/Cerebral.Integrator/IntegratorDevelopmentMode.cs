using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Integrator;

public sealed partial class IntegratorWindow
{
    private FrameworkElement DevelopmentModeSettingsContent()
    {
        var preference = isolatedSettingsPresetFixture
            ? new DevelopmentModePreference(false, DevelopmentCertificateFailureBehavior.Prompt, "missing")
            : DevelopmentMode.ReadPreference();
        var enable = new CheckBox
        {
            Content = "Enable Development mode after restart", IsChecked = preference.Enabled,
            Foreground = Brushes.OrangeRed, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 6, 0)
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(enable, "ConfigurationDevelopmentMode");
        var help = new Button { Content = "?", Padding = new Thickness(7, 0, 7, 0), ToolTip = DevelopmentMode.HelpText };
        help.Click += (_, _) => MessageBox.Show(this, DevelopmentMode.HelpText, "Development mode",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        var choices = new ComboBox { MinWidth = 245, HorizontalAlignment = HorizontalAlignment.Left };
        choices.Items.Add(new ComboBoxItem { Content = "Ask before entering Development mode", Tag = DevelopmentCertificateFailureBehavior.Prompt });
        choices.Items.Add(new ComboBoxItem { Content = "Refuse or disable the affected component", Tag = DevelopmentCertificateFailureBehavior.DisableComponent });
        choices.SelectedIndex = preference.FailureBehavior == DevelopmentCertificateFailureBehavior.Prompt ? 0 : 1;
        System.Windows.Automation.AutomationProperties.SetAutomationId(choices, "ConfigurationCertificateFailureBehavior");
        var state = Ui.Text(DevelopmentMode.Current.Enabled
            ? "This process is in Development mode (" + DevelopmentMode.Current.Source + ")."
            : "This process uses normal certificate verification.", 12, Ui.Muted);
        state.TextWrapping = TextWrapping.Wrap;
        if (preference.Issue is not null) state.Text += " Saved development preferences need review; verification defaults to enabled.";
        var save = Ui.Button("Save development preference", () => Run(() =>
        {
            RequireWorkerManagementAllowed("change development verification");
            if (enable.IsChecked == true && !Confirm(DevelopmentMode.HelpText +
                "\n\nSave this preference for the next start?")) return Task.CompletedTask;
            var behavior = (DevelopmentCertificateFailureBehavior)((ComboBoxItem)choices.SelectedItem).Tag;
            preference = DevelopmentMode.SavePreference(enable.IsChecked == true, behavior, preference.Sha256);
            state.Text = "Saved for the next start. Current process: " +
                (DevelopmentMode.Current.Enabled ? "Development mode; verification bypassed." : "normal verification.");
            SetStatus("Development preference saved. Restart Cerebral normally to apply it; existing components keep their startup policy.");
            return Task.CompletedTask;
        }));
        enable.IsEnabled = choices.IsEnabled = save.IsEnabled = !isolatedSettingsPresetFixture;
        var content = new StackPanel();
        content.Children.Add(Ui.Bar(enable, help));
        content.Children.Add(Ui.Text("Certificate or signing failure", 12, Ui.Muted));
        content.Children.Add(choices);
        content.Children.Add(state);
        content.Children.Add(save);
        return new Border
        {
            BorderBrush = Brushes.OrangeRed, BorderThickness = new Thickness(1), Padding = new Thickness(10),
            Margin = new Thickness(0, 8, 0, 0), Child = content
        };
    }
}
