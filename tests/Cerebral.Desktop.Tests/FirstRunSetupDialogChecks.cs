using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Desktop.Tests;

/// <summary>Exercises the actual unshown first-run view without entering startup or any setup callback.</summary>
internal static class FirstRunSetupDialogChecks
{
    internal static int Run(bool includePreview, out byte[]? preview)
    {
        // Keep this opt-in view diagnostic on the CPU, including its bitmap preview.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        if (Application.Current is not null)
            throw new InvalidOperationException("This fixture must exercise review before normal Application startup.");
        preview = null;
        var checks = 0;
        void Check(bool condition, string issue)
        {
            if (!condition) throw new InvalidOperationException(issue);
            checks++;
        }
        var type = typeof(FirstRunInstallation).GetNestedType("SetupDialog", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The production first-run dialog is missing.");
        var absent = new InstallationPaths.RegistrationSnapshot(1, InstallationPaths.RegistrationState.Absent, null, null, null, null);
        var factory = typeof(FirstRunInstallation).GetMethod("CreateSetupDialog", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The production first-run view factory is missing.");
        var admissionConstructor = typeof(DesktopDatabaseMaintenance).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(Mutex)], null) ?? throw new InvalidOperationException("The maintenance admission constructor is missing.");
        var mutexName = @"Local\Pegasus.Cerebral.FirstRunSetupDialogChecks." + Guid.NewGuid().ToString("N");
        using var mutex = new Mutex(false, mutexName);
        if (!mutex.WaitOne(0)) throw new InvalidOperationException("The task-owned fixture mutex could not be acquired.");
        using var startupAdmission = (DesktopDatabaseMaintenance)admissionConstructor.Invoke([mutex]);
        Check(!CanEnterFromAnotherThread(mutexName), "The startup admission was not held before setup review.");
        var window = (Window?)factory.Invoke(null, ["Main", absent, "S-1-5-21-1-2-3-1001", startupAdmission])
            ?? throw new InvalidOperationException("The production first-run dialog could not be constructed.");
        var app = Application.Current ?? throw new InvalidOperationException("First-run view did not initialize its WPF application.");
        try
        {
            Check(CanEnterFromAnotherThread(mutexName), "Setup review retained startup admission and would block installed Configuration.");
            Check(!window.IsVisible && !window.IsLoaded, "The fixture displayed or loaded a startup window.");
            Check(window.Title == "Set up Pegasus Cerebral", "The first-run view lost its setup title.");
            app.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Check(window.Background is SolidColorBrush { Color.A: 255 } &&
                window.Foreground is SolidColorBrush { Color.A: 255 },
                "First-run review started with uninitialized transparent theme brushes.");
            var scroll = window.Content as ScrollViewer
                ?? throw new InvalidOperationException("The first-run worksheet must remain scrollable.");
            var body = scroll.Content as StackPanel
                ?? throw new InvalidOperationException("The first-run worksheet body is missing.");
            var labels = body.Children.OfType<TextBlock>().ToArray();
            var text = string.Join("\n", labels.Select(label => label.Text));
            var defaults = InstallationPaths.SetupDefaults;
            foreach (var path in new[] { defaults.InstallDirectory, defaults.DataDirectory, defaults.UserDataDirectory,
                         defaults.ProjectsDirectory, defaults.ModelsDirectory, defaults.ToolsDirectory, defaults.SharedDirectory })
                Check(text.Contains(path, StringComparison.Ordinal), "An established setup location is absent from the worksheet.");
            Check(text.Contains("Custom locations are selected in its installer wizard.", StringComparison.Ordinal),
                "The worksheet no longer explains how to choose custom roots.");
            Check(text.Contains("Windows trust installation is a separate explicit choice", StringComparison.Ordinal),
                "The worksheet lost the separate Windows trust decision.");
            var buttons = Descendants(body).OfType<Button>().ToArray();
            Check(buttons.Length == 2 && buttons[0].Content as string == "Choose setup kit…" && buttons[1].Content as string == "Cancel",
                "The first-run worksheet lost its setup and cancel actions.");
            Check(buttons.All(button => button.IsEnabled), "An initial first-run action is disabled.");

            foreach (var size in new[] { new Size(window.Width - 32, window.Height - 64),
                         new Size(window.MinWidth - 32, window.MinHeight - 64) })
            {
                scroll.ApplyTemplate();
                scroll.Measure(size);
                scroll.Arrange(new Rect(size));
                scroll.UpdateLayout();
                Check(scroll.ViewportWidth > 0 && scroll.ViewportHeight > 0,
                    "The first-run worksheet has no usable viewport.");
                Check(labels.All(label => label.ActualWidth > 0 && double.IsFinite(label.ActualHeight)),
                    "A first-run paragraph did not receive a finite layout.");
                scroll.ScrollToBottom();
                scroll.UpdateLayout();
                app.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                scroll.UpdateLayout();
                foreach (var button in buttons)
                {
                    var bounds = button.TransformToAncestor(scroll).TransformBounds(new Rect(button.RenderSize));
                    Check(bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= -1 &&
                        bounds.Right <= size.Width + 1 && bounds.Top >= -1 && bounds.Bottom <= size.Height + 1,
                        "A first-run action is clipped or unreachable after scrolling at an admitted size.");
                }
                Check(!window.IsVisible && !window.IsLoaded, "Offscreen layout entered the actual startup flow.");
                if (includePreview && preview is null)
                {
                    scroll.ScrollToTop();
                    scroll.UpdateLayout();
                    app.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    scroll.UpdateLayout();
                    var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                    var visual = new DrawingVisual();
                    using (var drawing = visual.RenderOpen())
                    {
                        drawing.DrawRectangle(window.Background, null, new Rect(size));
                    }
                    bitmap.Render(visual);
                    bitmap.Render(scroll);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var output = new MemoryStream();
                    encoder.Save(output);
                    preview = output.ToArray();
                    Check(preview.Length > 1000, "The first-run worksheet did not render a usable preview.");
                }
            }
            Check((int?)type.GetProperty("ExitCode", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window) == 2,
                "Unshown review was reported as completed setup.");
            var busy = type.GetField("busy", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("The first-run in-flight state is missing.");
            var closed = false;
            window.Closed += (_, _) => closed = true;
            // UI state only. No admission, child or package authority is mocked.
            busy.SetValue(window, true);
            try
            {
                buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!closed && window.WindowState == WindowState.Minimized,
                    "The busy action closed the first-run owner instead of minimizing it.");
                window.WindowState = WindowState.Normal;
                window.Close();
                Check(!closed && window.WindowState == WindowState.Minimized,
                    "A busy close released the first-run owner before setup was observed.");
                var finish = type.GetMethod("FinishReview", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("The first-run completion transition is missing.");
                finish.Invoke(window, null);
                Check(closed, "A requested pre-dispatch close was lost after review failed or completed.");
            }
            finally { busy.SetValue(window, false); }
            return checks;
        }
        finally
        {
            window.Close();
        }
    }

    private static bool CanEnterFromAnotherThread(string mutexName)
    {
        var entered = false;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var observer = new Mutex(false, mutexName);
                entered = observer.WaitOne(0);
                if (entered) observer.ReleaseMutex();
            }
            catch (Exception error) { failure = error; }
        });
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("The task-owned mutex observation failed.", failure);
        return entered;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
