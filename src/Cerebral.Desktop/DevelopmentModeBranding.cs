using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cerebral.Core;

namespace Cerebral.Desktop;

/// <summary>Persistent, shared Main/Configuration branding for explicit development launches.</summary>
public static class DevelopmentModeBranding
{
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "DevelopmentModeBrandingState", typeof(BrandingState), typeof(DevelopmentModeBranding));

    public static void Apply(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.Dispatcher.VerifyAccess();
        if (window.GetValue(StateProperty) is BrandingState previous) { previous.Refresh(); return; }
        var state = new BrandingState(window);
        window.SetValue(StateProperty, state);
        state.Refresh();
    }

    private sealed class BrandingState
    {
        private readonly Window window;
        private readonly DependencyPropertyDescriptor titleProperty;
        private bool updatingTitle;
        private bool wrapped;
        private bool closed;

        internal BrandingState(Window window)
        {
            this.window = window;
            titleProperty = DependencyPropertyDescriptor.FromProperty(Window.TitleProperty, typeof(Window))
                ?? throw new InvalidOperationException("The window title property is unavailable.");
            titleProperty.AddValueChanged(window, TitleChanged);
            window.Loaded += Loaded;
            window.Closed += Closed;
            DevelopmentMode.StateChanged += PolicyChanged;
        }

        internal void Refresh()
        {
            if (closed || !DevelopmentMode.Current.Enabled) return;
            window.Dispatcher.VerifyAccess();
            if (!updatingTitle)
            {
                updatingTitle = true;
                try { window.Title = DevelopmentMode.DecorateTitle(window.Title); }
                finally { updatingTitle = false; }
            }
            if (wrapped || window.Content is not UIElement original) return;
            var label = new TextBlock
            {
                Text = DevelopmentMode.WarningText, Foreground = Brushes.White,
                FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 3, 8, 3), ToolTip = DevelopmentMode.HelpText
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(label, "DevelopmentModeWarning");
            var banner = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(122, 35, 23)), BorderBrush = Brushes.Orange,
                BorderThickness = new Thickness(0, 0, 0, 1), Child = label,
                ToolTip = DevelopmentMode.HelpText
            };
            var root = new Grid();
            root.RowDefinitions.Add(new() { Height = GridLength.Auto });
            root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            window.Content = null;
            root.Children.Add(banner);
            Grid.SetRow(original, 1); root.Children.Add(original);
            window.Content = root;
            wrapped = true;
        }

        private void TitleChanged(object? sender, EventArgs args) { if (!updatingTitle) Refresh(); }
        private void Loaded(object sender, RoutedEventArgs args) => Refresh();
        private void PolicyChanged()
        {
            if (!closed && !window.Dispatcher.HasShutdownStarted)
                _ = window.Dispatcher.BeginInvoke((Action)Refresh);
        }
        private void Closed(object? sender, EventArgs args)
        {
            closed = true;
            titleProperty.RemoveValueChanged(window, TitleChanged);
            window.Loaded -= Loaded; window.Closed -= Closed;
            DevelopmentMode.StateChanged -= PolicyChanged;
        }
    }
}
