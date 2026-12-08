using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Desktop.Tests;

// Controlled unshown WPF windows and synthetic preference files, never native activation proof.
internal static class WindowPlacementChecks
{
    internal static int Run()
    {
        _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var root = Path.Combine(Path.GetTempPath(), "cerebral-window-placement-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var windows = new List<Window>();
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Window placement: " + message);
            checks++;
        }
        Window Create()
        {
            var window = new Window { Left = 143, Top = 87, Width = 1190, Height = 790, ShowInTaskbar = false };
            windows.Add(window);
            return window;
        }
        static Rect Bounds(Window window) => new(window.Left, window.Top, window.Width, window.Height);
        bool Unshown(Window window) => !window.IsVisible && !window.IsLoaded &&
            PresentationSource.FromVisual(window) is null && new WindowInteropHelper(window).Handle == IntPtr.Zero;
        try
        {
            foreach (var state in new[] { WindowState.Normal, WindowState.Maximized })
            {
                var window = Create(); window.WindowState = state;
                var before = Bounds(window); var activations = 0;
                DesktopApplicationInstance.BringForward(window, isVisible: true,
                    () => throw new InvalidOperationException("An open window was shown again."),
                    () => throw new InvalidOperationException("A non-minimized window was restored."), () => activations++);
                Check(Bounds(window) == before && window.WindowState == state, "reactivation preserves rectangle and " + state);
                Check(window.WindowStartupLocation == WindowStartupLocation.Manual && activations == 1,
                    "reactivation only brings the existing window forward");
                Check(Unshown(window), "injected activation never creates a native presentation");
            }
            foreach (var previous in new[] { WindowState.Normal, WindowState.Maximized })
            {
                var window = Create(); window.WindowState = WindowState.Minimized;
                var before = Bounds(window); var restores = 0;
                DesktopApplicationInstance.BringForward(window, isVisible: true,
                    () => throw new InvalidOperationException("A minimized open window was shown again."), () =>
                    {
                        Check(window.WindowState == WindowState.Minimized, "native restore receives the original minimized state");
                        restores++; window.WindowState = previous; // Inject the native prior-placement outcome.
                    }, () => { });
                Check(restores == 1 && window.WindowState == previous && Bounds(window) == before,
                    "restoration preserves the prior " + previous + " placement");
                Check(Unshown(window), "minimized restoration is controlled and unshown");
            }
            var hidden = Create(); var shows = 0; var hiddenBounds = Bounds(hidden);
            DesktopApplicationInstance.BringForward(hidden, isVisible: false, () => shows++,
                () => throw new InvalidOperationException("A new normal window was restored."), () => { });
            Check(shows == 1 && Bounds(hidden) == hiddenBounds && Unshown(hidden), "first show is delegated without re-aligning bounds");

            var first = Create();
            Check(!WindowPreferenceStore.AttachGeometry(first, "Configuration", root, out var save), "missing local placement is not reported restored");
            save();
            var reopened = Create(); reopened.Left = 0; reopened.Top = 0; reopened.Width = 900; reopened.Height = 600;
            Check(WindowPreferenceStore.AttachGeometry(reopened, "Configuration", root, out _), "reopen restores the saved local rectangle");
            Check(Bounds(reopened) == Bounds(first) && reopened.WindowStartupLocation == WindowStartupLocation.Manual,
                "the last position and size override first-use centering");

            var savedBounds = new Rect(201, 109, 1210, 810);
            var path = Path.Combine(root, "Maximized.window.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                savedBounds.Left, savedBounds.Top, savedBounds.Width, savedBounds.Height, Maximized = true, TabIndex = 4
            }));
            var maximized = Create();
            Check(WindowPreferenceStore.AttachGeometry(maximized, "Maximized", root, out var saveMax, () => savedBounds),
                "legacy-format geometry remains readable without a tab owner");
            // Only this bare preference window receives a synthetic event, never a ConnectedWindow.
            maximized.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Check(maximized.WindowState == WindowState.Maximized && Bounds(maximized) == savedBounds,
                "saved maximized intent restores over its normal rectangle");
            maximized.WindowState = WindowState.Minimized;
            saveMax();
            using (var saved = JsonDocument.Parse(File.ReadAllText(path)))
                Check(saved.RootElement.GetProperty("Maximized").GetBoolean() && saved.RootElement.GetProperty("TabIndex").GetInt32() == 4,
                    "minimizing a maximized window retains maximized intent and untouched legacy tab selection");
            var normal = Create();
            WindowPreferenceStore.AttachGeometry(normal, "Normal", root, out var saveNormal, () => savedBounds);
            normal.WindowState = WindowState.Minimized; saveNormal();
            using (var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Normal.window.json"))))
                Check(!saved.RootElement.GetProperty("Maximized").GetBoolean(), "minimizing a normal window retains normal intent");

            var fitted = Create(); var position = new Point(fitted.Left, fitted.Top);
            WindowSizing.FitWithin(fitted, new Size(800, 560), new Size(1024, 700));
            Check(fitted.Width == 800 && fitted.Height == 560 && fitted.MinWidth == 800 && fitted.MinHeight == 560,
                "the existing small-work-area clamp contracts saved bounds and minimums");
            Check(new Point(fitted.Left, fitted.Top) == position, "monitor size fitting does not recenter the saved rectangle");
            WindowSizing.FitWithin(fitted, new Size(1920, 1080), new Size(1024, 700));
            Check(fitted.MinWidth == 1024 && fitted.MinHeight == 700, "a larger monitor restores preferred minimums");
            Check(windows.All(Unshown), "every preference and sizing fixture remains unshown without an HWND");
        }
        finally
        {
            try { foreach (var window in windows) window.Close(); }
            finally
            {
                var full = Path.GetFullPath(root);
                if (!ScopedFilePolicy.IsWithin(full, Path.GetFullPath(Path.GetTempPath())) ||
                    !Path.GetFileName(full).StartsWith("cerebral-window-placement-", StringComparison.Ordinal))
                    throw new InvalidOperationException("Window-placement cleanup escaped its owned root.");
                ScopedFilePolicy.RejectLinks(full);
                Directory.Delete(full, recursive: true);
            }
        }
        return checks;
    }
}
