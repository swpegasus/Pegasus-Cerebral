using System.IO;
using System.Reflection;
using Cerebral.Client;
using Cerebral.Contracts;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Orchestrator;

public sealed partial class OrchestratorWindow
{
    internal static int RunIsolatedHeaderUiFixture(string? previewPath)
    {
        if (Application.Current is not null)
            throw new InvalidOperationException("The header fixture requires a fresh diagnostic process.");
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var leaf = "cerebral-header-ui-" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(temp, leaf);
        Application? application = null;
        OrchestratorWindow? window = null;
        var failures = new List<Exception>();
        var result = 1;
        var rootCreated = false;
        try
        {
            if (Directory.Exists(root) || File.Exists(root))
                throw new IOException("The fresh header fixture directory already exists.");
            Directory.CreateDirectory(root); rootCreated = true;
            var ui = Directory.CreateDirectory(Path.Combine(root, "ui")).FullName;
            var plugins = Directory.CreateDirectory(Path.Combine(root, "plugins")).FullName;
            var pluginData = Directory.CreateDirectory(Path.Combine(root, "plugin-data")).FullName;
            var drafts = Directory.CreateDirectory(Path.Combine(root, "drafts")).FullName;
            DesktopPreferenceDiagnostics.UseProcessLocalDirectory(ui);
            DesktopInstancePaths.UseAttachedExisting(ui, root);
            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            var pureChecks = MainCompletionStatusChecks.Run();
            application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Ui.ApplyTheme(application);
            window = new OrchestratorWindow(new Cerebral.Desktop.Plugins.DesktopPluginCatalog(plugins),
                pluginData, composerDraftDirectory: drafts);
            result = window.CheckHeaderUi(previewPath); // This fixture closes its own unshown window.
            window = null;
            Console.WriteLine($"Main completion presentation: {pureChecks} pure state checks passed.");
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            void Clean(Action action) { try { action(); } catch (Exception error) { failures.Add(error); } }
            if (window is not null) Clean(window.Close);
            if (application is not null && !application.Dispatcher.HasShutdownStarted)
                Clean(application.Shutdown);
            if (rootCreated) Clean(() => DeleteOwnedHeaderFixture(root, temp, leaf));
        }
        if (failures.Count != 0) throw new AggregateException("The isolated header fixture failed or could not clean up.", failures);
        return result;
    }

    private static void DeleteOwnedHeaderFixture(string root, string temp, string leaf)
    {
        var full = Path.GetFullPath(root);
        if (!string.Equals(Path.GetDirectoryName(full), temp, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(full), leaf, StringComparison.Ordinal) ||
            !leaf.StartsWith("cerebral-header-ui-", StringComparison.Ordinal) || leaf.Length != 51)
            throw new IOException("The header fixture cleanup target is not its fresh owned root.");
        var pending = new Stack<(DirectoryInfo Directory, int Depth)>();
        pending.Push((new DirectoryInfo(full), 0));
        var directories = 0; var entries = 0;
        while (pending.Count > 0)
        {
            var (directory, depth) = pending.Pop();
            if (++directories > 64 || depth > 8 || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The header fixture directory tree is outside its cleanup bound.");
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (++entries > 1024 || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The header fixture content is outside its cleanup bound.");
                if (entry is DirectoryInfo child) pending.Push((child, depth + 1));
            }
        }
        Directory.Delete(full, recursive: true);
    }

    // Deterministic layout acceptance; it does not show a window, connect to a service or launch Configuration.
    public int CheckHeaderUi(string? previewPath = null)
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        static FrameworkElement Find(DependencyObject parent, string id)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is FrameworkElement element && AutomationProperties.GetAutomationId(element) == id) return element;
                try { return Find(child, id); } catch (InvalidOperationException) { }
            }
            throw new InvalidOperationException("Missing header control: " + id);
        }
        static Rect Bounds(FrameworkElement element, FrameworkElement ancestor)
        {
            var origin = element.TransformToAncestor(ancestor).Transform(new Point());
            return new Rect(origin, new Size(element.ActualWidth, element.ActualHeight));
        }
        static double Rounded(double value) => Math.Round(value, 2);

        try
        {
            var container = (FrameworkElement)Content;
            // Popup controls live in a separate visual tree. Realize that tree explicitly
            // while the diagnostic window remains unshown.
            void Arrange(double width, double height)
            {
                var size = new Size(width, height);
                container.Measure(size); container.Arrange(new Rect(size)); container.UpdateLayout();
                var banner = connectionBanner ?? throw new InvalidOperationException("The attention popup is unavailable.");
                banner.Width = Math.Clamp(width - 16, 240, 760);
                banner.Measure(new Size(banner.Width, 230));
                banner.Arrange(new Rect(0, 0, banner.DesiredSize.Width, banner.DesiredSize.Height));
                banner.ApplyTemplate(); banner.UpdateLayout();
            }
            Arrange(1280, 840);
            var header = Find(container, "ApplicationHeader");
            var ownership = Find(container, "ConnectionOwnership");
            var navigation = Find(container, "ToggleWorkspaceSidebar");
            var panels = Find(container, "ToggleActivitySidebar");
            var reconnect = (Button)Find(connectionBanner!, "ReconnectService");
            var pluginSettings = (Button)Find(connectionBanner, "ReviewDesktopPlugins");
            var configuration = (Button)Find(container, "OpenConfiguration");
            var tabs = (TabControl)Find(container, "ApplicationTabs");
            var systemStatus = Find(container, "SystemStatusBar");
            var systemStatusMetrics = Find(container, "SystemStatusMetrics");
            var systemReadouts = Find(container, "SystemStatusReadouts");
            var statusDetails = Find(container, "SystemStatusDetails");
            var connectionStatus = Find(connectionBanner, "ConnectionStatus");
            Check(ReferenceEquals(connectionStatus, Status) &&
                Find(connectionBanner, "ConnectionAttentionText") is ScrollViewer statusScroll &&
                ReferenceEquals(statusScroll.Content, Status) && statusScroll.ActualWidth > 0 && statusScroll.ActualHeight > 0 &&
                Status.TextWrapping == TextWrapping.Wrap && Status.TextTrimming == TextTrimming.None,
                "The popup retains complete scrollable status text and the original automation identity.");
            Check(Title == "Pegasus Cerebral — " + sessionHeading.Text,
                "The OS title includes the current chat name through the existing heading binding.");
            var originalHeading = sessionHeading.Text;
            sessionHeading.Text = "Controlled header title"; GetBindingExpression(TitleProperty)!.UpdateTarget();
            Check(Title == "Pegasus Cerebral — Controlled header title" && !sessionHeading.IsDescendantOf(container),
                "Chat selection/title setters update the OS title without repeating the chat title beside Main.");
            sessionHeading.Text = "Controlled renamed title"; GetBindingExpression(TitleProperty)!.UpdateTarget();
            Check(Title == "Pegasus Cerebral — Controlled renamed title", "A chat rename updates the same OS title binding.");
            sessionHeading.Text = originalHeading; GetBindingExpression(TitleProperty)!.UpdateTarget();
            Check(mainWorkPanel is not null && conversationHeaderStrip!.IsDescendantOf(mainWorkPanel) &&
                !sessionHeading.IsDescendantOf(mainWorkPanel),
                "The existing Main collapse header retains status and actions without a second chat title.");
            var notice = CaptureBannerNotice();
            Check(SameBannerNotice(notice, CaptureBannerNotice()) &&
                !SameBannerNotice(notice, notice with { Connected = !notice.Connected }) &&
                !SameBannerNotice(notice, notice with { ConversationId = "different-owned-fixture-chat" }) &&
                !SameBannerNotice(notice, notice with { Selection = notice.Selection + 1 }) &&
                !SameBannerNotice(notice, notice with { Version = notice.Version + 1 }) &&
                !SameBannerNotice(notice, notice with { RunId = "different-owned-fixture-run" }) &&
                !SameBannerNotice(notice, notice with { EffectId = "different-owned-fixture-effect" }) &&
                !SameBannerNotice(notice, notice with { Message = "another real error" }) &&
                !SameBannerNotice(notice, notice with { Connection = new object() }),
                "UI dismissal is fenced to the exact diagnostic, owner, connection, chat, selection, run and effect.");
            checks += CheckScopedAttentionBannerUi();
            var gpuProjection = ProjectGpuStatus(new DesktopStatusMetrics(
                new ResourceInfo(512, 24_000, [new GpuInfo("Fixture GPU", 16_384, 12_288, false, UtilizationPercent: 37) { UsedMb = 4_096 }]),
                1, 2, 0, new(100, 20), DateTimeOffset.UtcNow)
            {
                Cerebral = new(640, 4.2, null, 3, null, null, "fixture")
                {
                    GpuMemoryUnavailableReason = "Fixture process VRAM unavailable."
                }
            });
            Check(gpuProjection.Utilization == "37%" && gpuProjection.Memory == "4.0/16.0 GiB" &&
                  gpuProjection.Details.Contains("Fixture GPU", StringComparison.Ordinal),
                "The bottom status projection must show device utilization and used/total VRAM independently of optional process attribution.");
            var unavailableGpu = ProjectGpuStatus(new DesktopStatusMetrics(new ResourceInfo(128, 1_024,
                [new GpuInfo("GPU probe unavailable", null, null, false, "fixture unavailable")]), 0, 0, 0, new(0, 0), DateTimeOffset.UtcNow));
            Check(unavailableGpu.Utilization == "—" && unavailableGpu.Memory == "—",
                "Unavailable GPU telemetry must degrade explicitly without inventing zero utilization or VRAM.");
            var completeTokens = ProjectTokenUsage(new(0, 0)
                { ConfirmedInputComplete = true, ConfirmedOutputComplete = true });
            Check(completeTokens.Input == "0" && completeTokens.Output == "0" &&
                  !completeTokens.Details.Contains("lower bound", StringComparison.Ordinal),
                "An explicitly complete zero-token total remains a real zero without a lower-bound warning.");
            var partialTokens = ProjectTokenUsage(new(64_138, 1_514)
                { ConfirmedInputComplete = false, ConfirmedOutputComplete = true });
            Check(partialTokens.Input == "64.1K+" && partialTokens.Output == "1.5K" &&
                  partialTokens.Details.Contains("lower bound", StringComparison.Ordinal) &&
                  partialTokens.Details.Contains("paired", StringComparison.Ordinal),
                "A partially unavailable paired-runtime total retains its confirmed lower bound and explains the incomplete side.");
            var unavailableTokens = ProjectTokenUsage(new(0, 0)
                { ConfirmedInputComplete = false, ConfirmedOutputComplete = false });
            Check(unavailableTokens.Input == "—" && unavailableTokens.Output == "—",
                "Unavailable token usage must not be rendered as a confirmed zero.");
            var legacyTokens = ProjectTokenUsage(new(1_000, 2_000));
            Check(legacyTokens.Input == "1K" && legacyTokens.Output == "2K" &&
                  legacyTokens.Details.Contains("did not report", StringComparison.Ordinal),
                "An older Worker without completeness flags retains its numeric status compatibility with an explicit tooltip qualification.");

            Arrange(1280, 840);
            var wideHeader = Bounds(header, container);
            var wideReconnect = Bounds(reconnect, connectionBanner);
            var wideConfiguration = Bounds(configuration, container);
            var wideTabs = Bounds(tabs, container);
            Check(wideHeader.Height is >= 24 and <= 26 && ((Grid)container).RowDefinitions[0].Height.IsAuto,
                $"The app row uses natural 24-DIP compact chrome instead of retaining a fixed 44-DIP row; actual {wideHeader.Height}.");
            Check(wideTabs.Top <= 90, $"The workspace must start within 90 DIPs even with a disconnected banner; actual {wideTabs.Top}.");
            Check(navigation.ActualWidth >= 30 && panels.ActualWidth >= 30,
                "Navigation and plugin panels must remain directly reachable without duplicating the product banner.");
            Check(wideReconnect.Left >= 0 && wideReconnect.Right <= connectionBanner.ActualWidth + 1 &&
                wideReconnect.Width > 0 && wideReconnect.Height is >= 24 and <= 26 &&
                wideReconnect.Bottom <= connectionBanner.ActualHeight + 1 && reconnect.IsEnabled &&
                wideConfiguration.Width > 0 && wideConfiguration.Height is >= 24 and <= 26 &&
                configuration.VerticalAlignment == VerticalAlignment.Center && reconnect.VerticalAlignment == VerticalAlignment.Center,
                "Popup Reconnect and header Configuration remain usable in their separate visual trees.");
            Check(wideConfiguration.Right <= container.ActualWidth - 10,
                "Configuration access must remain inside the compact header's right edge.");
            Check(ownership.Visibility == Visibility.Visible && ownership.ActualWidth > 0 && connectionStatus.ActualHeight > 0 &&
                connectionBanner.Visibility == Visibility.Visible && attentionStatusSlot is { ActualHeight: 32 } &&
                Grid.GetRow(attentionStatusSlot) == 2,
                "Disconnected status remains in the fixed lower slot with its actionable popup.");
            Check(AutomationProperties.GetName(configuration) == "Open Pegasus Cerebral Configuration",
                "The compact Configuration button must retain its complete accessible name.");

            Arrange(720, 516);
            var smallHeader = Bounds(header, container);
            var smallReconnect = Bounds(reconnect, connectionBanner);
            var smallConfiguration = Bounds(configuration, container);
            var smallTabs = Bounds(tabs, container);
            var smallSystemStatus = Bounds(systemStatus, container);
            var smallSystemStatusMetrics = Bounds(systemStatusMetrics, container);
            var smallReadouts = Bounds(systemReadouts, container);
            var smallStatusDetails = Bounds(statusDetails, container);
            Check(smallHeader.Height is >= 24 and <= 26,
                $"The app row stays compact at a constrained high-DPI-sized work area; actual {smallHeader.Height}.");
            Check(smallTabs.Top <= 90 && smallTabs.Height >= 400,
                $"A short work area must reserve useful tab space; tabs are top={smallTabs.Top}, height={smallTabs.Height}.");
            Check(smallSystemStatus.Height >= 29 && smallSystemStatus.Top >= smallTabs.Bottom - 1,
                "The compact system metrics bar must remain visible below the usable tab surface.");
            Check(systemReadouts.ClipToBounds && smallReadouts.Width > 0 &&
                   smallReadouts.Right <= smallStatusDetails.Left + 1 && smallStatusDetails.Right <= smallSystemStatus.Right &&
                   VisualTreeHelper.GetParent(systemStatusMetrics) is Grid { ClipToBounds: true } metricClip &&
                   Bounds(metricClip, container).Left >= smallReadouts.Left &&
                   Bounds(metricClip, container).Right <= smallReadouts.Right + 1,
                "Visible resource/slot/activity readouts retain a clipped region beside reachable Status details at narrow width.");
            var chat = Bounds(pageButtons["chat"], container);
            Check(chat.Left >= 0 && Bounds(pageButtons["files"], container).Right <= Bounds(ownership, container).Left &&
                  !pageButtons.ContainsKey("work"),
                "Primary Chat and Files navigation must not overlap the right-side actions, while workflow details stay out of the main tab row.");
            Check(smallReconnect.Left >= 0 && smallReconnect.Right <= connectionBanner.ActualWidth + 1 &&
                  smallReconnect.Bottom <= connectionBanner.ActualHeight + 1 &&
                  smallConfiguration.Right <= container.ActualWidth - 10 && smallConfiguration.Bottom <= smallTabs.Top,
                "Popup connection actions and header Configuration remain inside their separate short layouts.");
            RefreshConnectionBannerActions(true, true);
            Arrange(720, 516);
            Check(reconnect.Visibility == Visibility.Collapsed && pluginSettings.Visibility == Visibility.Visible &&
                  Equals(pluginSettings.Content, "Open Configuration") && pluginSettings.IsEnabled &&
                  Bounds(pluginSettings, connectionBanner).Right <= connectionBanner.ActualWidth + 1 &&
                  Bounds(pluginSettings, connectionBanner).Bottom <= connectionBanner.ActualHeight + 1,
                "A connected plugin load failure offers usable popup settings, not a worker reconnect.");
            RefreshConnectionBannerActions(true, false);
            Check(reconnect.Visibility == Visibility.Collapsed && pluginSettings.Visibility == Visibility.Collapsed,
                "Other connected errors must not suggest a reconnect or unrelated plugin settings.");
            RefreshConnectionBannerActions(false, true);
            Arrange(720, 516);
            Check(reconnect.Visibility == Visibility.Visible && pluginSettings.Visibility == Visibility.Collapsed,
                "An unavailable worker connection retains the reconnect action even with an earlier plugin warning.");
            RefreshConnectionBannerActions(false, false);
            Check(reconnect.Visibility == Visibility.Visible && pluginSettings.Visibility == Visibility.Collapsed,
                "An ordinary offline banner retains its reconnect action.");
            RefreshShellConnection();
            var originalDraft = prompt.Text; prompt.Text = "Keep this draft across named surfaces.";
            SelectPage("files"); Check(ReferenceEquals(tabs.SelectedItem, pages["files"]), "Files selects its named surface.");
            SelectPage("work"); Check(ReferenceEquals(tabs.SelectedItem, pages["work"]) && pages["work"].Content is WorkflowWorkspace,
                "The internal workflow-details surface remains callable without a primary Work tab.");
            SelectPage("chat"); Check(ReferenceEquals(tabs.SelectedItem, pages["chat"]) && prompt.Text == "Keep this draft across named surfaces.",
                "Returning to Chat preserves the composer and existing conversation control identity.");
            prompt.Text = originalDraft; Arrange(720, 516);

            var scaledRender = new RenderTargetBitmap(1080, 774, 144, 144, PixelFormats.Pbgra32);
            var scaledBackdrop = new DrawingVisual();
            using (var drawing = scaledBackdrop.RenderOpen()) drawing.DrawRectangle(Background, null, new Rect(0, 0, 720, 516));
            scaledRender.Render(scaledBackdrop); scaledRender.Render(container);
            Check(scaledRender.PixelWidth == 1080 && scaledRender.PixelHeight == 774,
                "The 720x516-DIP layout must render to the expected 1080x774 pixels at 150% DPI.");
            var doubleScale = new RenderTargetBitmap(1440, 1032, 192, 192, PixelFormats.Pbgra32); doubleScale.Render(container);
            Check(doubleScale.PixelWidth == 1440 && doubleScale.PixelHeight == 1032,
                "The same bounded native shell renders at 200% DPI without a second pixel-specific layout.");

            string? scaledSmallPreviewPath = null;
            if (previewPath is not null)
            {
                if (!Path.IsPathFullyQualified(previewPath) || !previewPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Preview needs an absolute PNG path.");
                Directory.CreateDirectory(Path.GetDirectoryName(previewPath)!);
                scaledSmallPreviewPath = Path.Combine(Path.GetDirectoryName(previewPath)!, Path.GetFileNameWithoutExtension(previewPath) + ".small-150.png");
                var scaledEncoder = new PngBitmapEncoder(); scaledEncoder.Frames.Add(BitmapFrame.Create(scaledRender));
                using (var scaledOutput = new FileStream(scaledSmallPreviewPath, FileMode.Create, FileAccess.Write)) scaledEncoder.Save(scaledOutput);
                Arrange(1280, 840);
                var preview = new RenderTargetBitmap(1280, 840, 96, 96, PixelFormats.Pbgra32);
                var backdrop = new DrawingVisual();
                using (var drawing = backdrop.RenderOpen()) drawing.DrawRectangle(Background, null, new Rect(0, 0, 1280, 840));
                preview.Render(backdrop); preview.Render(container);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(preview));
                using var output = new FileStream(previewPath, FileMode.Create, FileAccess.Write); encoder.Save(output);
            }

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                success = true,
                headerChecks = checks,
                wide = new { width = Rounded(wideHeader.Width), headerHeight = Rounded(wideHeader.Height), tabsTop = Rounded(wideTabs.Top), tabsHeight = Rounded(wideTabs.Height) },
                scaledSmall = new { width = Rounded(smallHeader.Width), headerHeight = Rounded(smallHeader.Height), tabsTop = Rounded(smallTabs.Top), tabsHeight = Rounded(smallTabs.Height), dpi = 144, pixels = "1080x774" },
                configurationLaunched = false,
                serviceCommandsExecuted = false,
                windowShown = false,
                previewPath,
                scaledSmallPreviewPath
            }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { success = false, headerChecks = checks, error = ex.ToString() }));
            return 1;
        }
        finally { Close(); }
    }
    private int CheckScopedAttentionBannerUi()
    {
        if (IsConnected) throw new InvalidOperationException("Attention checks require the owned offline diagnostic window.");
        var checks = 0; var commands = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; }
        static T Find<T>(DependencyObject root, string id) where T : FrameworkElement
        {
            if (root is T item && AutomationProperties.GetAutomationId(item) == id) return item;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                try { return Find<T>(VisualTreeHelper.GetChild(root, i), id); } catch (KeyNotFoundException) { }
            }
            throw new KeyNotFoundException(id);
        }
        static Rect Bounds(FrameworkElement item, FrameworkElement root) =>
            new(item.TransformToAncestor(root).Transform(new Point()), new Size(item.ActualWidth, item.ActualHeight));
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connectedField = typeof(ConnectedWindow).GetField("<IsConnected>k__BackingField", flags)!;
        var clientField = typeof(ConnectedWindow).GetField("client", flags)!;
        var oldClient = clientField.GetValue(this); var oldChat = durableConversationId;
        var oldNative = nativeChat; var oldView = nativeAttentionView; var oldHostContent = nativeAttentionHost!.Content;
        var oldOwner = mainCompletionOwner; var oldAttentionOwner = nativeAttentionOwner;
        var oldAttentionSnapshot = nativeAttentionSnapshot; var oldAttentionVersion = nativeAttentionConnectionVersion;
        var oldDismissed = dismissedAttention; var oldDisplayed = displayedAttention;
        var oldStatus = Status.Text; var oldBrush = Status.Foreground;
        var oldSessionText = sessionState.Text; var oldSessionBrush = sessionState.Foreground;
        var oldSessionTip = sessionState.ToolTip; var oldSessionName = AutomationProperties.GetName(sessionState);
        var oldSessionTipBinding = System.Windows.Data.BindingOperations.GetBindingBase(sessionState, ToolTipProperty);
        var oldMirror = mainCompletionMirror; var oldMirrorBrush = mainCompletionMirrorBrush;
        var oldAcceptedScope = mainCompletionAcceptedScope;
        var oldAcceptedText = mainCompletionAcceptedText; var oldAcceptedBrush = mainCompletionAcceptedBrush;
        using var handler = new AgentSidebarMetricsHandler((_, _) =>
        { commands++; throw new InvalidOperationException("No command is admitted by the banner layout fixture."); });
        using var fixtureClient = new CerebralClient();
        var http = typeof(CerebralClient).GetField("http", flags)!;
        ((System.Net.Http.HttpClient)http.GetValue(fixtureClient)!).Dispose();
        http.SetValue(fixtureClient, new System.Net.Http.HttpClient(handler, disposeHandler: false)
            { BaseAddress = new Uri("http://attention-fixture.invalid/"), Timeout = Timeout.InfiniteTimeSpan });
        using var fixture = new WorkflowWorkspace((_, _) =>
        { commands++; throw new InvalidOperationException("Banner layout does not submit or refresh work."); },
            () => Array.Empty<AgentProfile>(), (_, _) => { }, embedded: true);
        try
        {
            clientField.SetValue(this, fixtureClient); connectedField.SetValue(this, true);
            durableConversationId = "owned-attention-chat"; nativeChat = fixture;
            fixture.BeginConversation(durableConversationId);
            nativeAttentionView = fixture.CreateHostAttentionView(NativeAttentionCurrent);
            nativeAttentionHost.Content = nativeAttentionView;
            mainCompletionOwner = new(fixtureClient, ServiceConnection, knowledgeConnectionVersion, ServiceConnectionIdentity);
            CaptureNativeAttentionOwner();
            var diagnostic = string.Join("\n", Enumerable.Range(1, 64).Select(i => $"Controlled diagnostic line {i}: full details remain readable."));
            var nativeScroll = Find<ScrollViewer>(nativeAttentionView, "WorkflowAttentionText");
            var nativeState = (TextBlock)nativeScroll.Content;
            nativeState.Text = diagnostic; nativeState.Foreground = Ui.ErrorText;
            nativeAttentionView.Visibility = Visibility.Visible;
            SetStatus(diagnostic, true); RefreshShellConnection();
            var originalSnapshot = fixture.Snapshot;
            var root = (FrameworkElement)Content;
            root.Measure(new Size(720, 516)); root.Arrange(new Rect(0, 0, 720, 516)); root.UpdateLayout();
            SizeAttentionPopup();
            connectionBanner!.Measure(new Size(704, 230));
            connectionBanner.Arrange(new Rect(0, 0, connectionBanner.DesiredSize.Width, connectionBanner.DesiredSize.Height));
            connectionBanner.UpdateLayout();
            var genericScroll = Find<ScrollViewer>(connectionBanner, "ConnectionAttentionText");
            var refresh = Find<Button>(nativeAttentionView, "WorkflowRefresh");
            var tabBounds = Bounds(Tabs, root);
            var sendBounds = Bounds(composerSendButton!, root);
            Check(nativeScroll.ScrollableHeight > 0 && genericScroll.ScrollableHeight > 0 &&
                nativeScroll.ActualHeight <= 72.5 && genericScroll.ActualHeight <= 72.5 &&
                nativeState.Text == diagnostic && Status.Text == diagnostic,
                "Both complete multiline diagnostics remain in bounded readable scroll regions without text truncation.");
            Check(connectionBanner.ActualHeight <= 230 && tabBounds.Height >= 200 &&
                attentionStatusSlot is { ActualHeight: 32 } && Grid.GetRow(attentionStatusSlot) == 2 &&
                attentionStatusSummary?.Text.Contains("Controlled diagnostic line 1", StringComparison.Ordinal) == true &&
                refresh.ActualHeight is >= 24 and <= 26 && dismissAttentionButton!.ActualHeight is >= 24 and <= 26 &&
                !refresh.IsDescendantOf(nativeScroll) && !dismissAttentionButton.IsDescendantOf(genericScroll) &&
                Bounds(refresh, connectionBanner).Bottom <= connectionBanner.ActualHeight + 1 &&
                Bounds(dismissAttentionButton, connectionBanner).Bottom <= connectionBanner.ActualHeight + 1,
                "The fixed lower status slot retains useful Main space and complete actions outside both detail scrollers.");
            dismissAttentionButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(connectionBanner!.Visibility == Visibility.Collapsed && Status.Text == diagnostic &&
                Math.Abs(Bounds(Tabs, root).Height - tabBounds.Height) < 1 &&
                Bounds(composerSendButton!, root) == sendBounds &&
                ReferenceEquals(fixture.Snapshot, originalSnapshot) && mainCompletionMirror == oldMirror &&
                ReferenceEquals(mainCompletionMirrorBrush, oldMirrorBrush),
                "Dismiss preserves the real outcome and the exact tab and composer geometry.");
            SetStatus(diagnostic, true); RefreshShellConnection();
            Check(connectionBanner.Visibility == Visibility.Collapsed && dismissedAttention is not null &&
                Bounds(composerSendButton!, root) == sendBounds,
                "Polling the identical failure cannot reopen a dismissed notice or move composer actions.");
            connectedField.SetValue(this, false); RefreshShellConnection();
            Check(connectionBanner.Visibility == Visibility.Visible && reconnectServiceButton!.Visibility == Visibility.Visible &&
                Status.Text == diagnostic && ReferenceEquals(fixture.Snapshot, originalSnapshot),
                "Offline connection controls remain visible even when the exact same notice was dismissed while connected.");
            connectedField.SetValue(this, true); SetStatus(diagnostic, true); RefreshShellConnection();
            Check(connectionBanner.Visibility == Visibility.Visible, "A changed connection state restores the notice and its actions.");
            dismissAttentionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(connectionBanner.Visibility == Visibility.Collapsed, "The new connected publication can be dismissed through its own guarded button.");
            SetStatus("Another real error", true); RefreshShellConnection();
            Check(connectionBanner.Visibility == Visibility.Visible &&
                Math.Abs(Bounds(Tabs, root).Height - tabBounds.Height) < 1,
                "A genuinely different failure reopens without resizing the workspace.");
            dismissAttentionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            durableConversationId = "another-owned-attention-chat"; RefreshShellConnection();
            Check(connectionBanner.Visibility == Visibility.Visible && Status.Text == "Another real error" &&
                ReferenceEquals(fixture.Snapshot, originalSnapshot) && commands == 0,
                "Changing chat scope restores the notice without replay, network, status reset or durable mutation.");
            mainCompletionMirror = Status.Text; mainCompletionMirrorBrush = Status.Foreground;
            ApplyMainCompletionPresentation(new("Waiting for child agent", "earlier failure"));
            Check(sessionState.Text == "Waiting for child agent" &&
                ReferenceEquals(sessionState.Foreground, Ui.Muted) && Status.Text == "earlier failure" &&
                ReferenceEquals(Status.Foreground, Ui.ErrorText) &&
                attentionStatusSummary?.Text == "earlier failure",
                "Delegated waiting stays neutral while the retained failure remains in actionable attention.");
            mainCompletionMirror = null; mainCompletionMirrorBrush = null;
            mainCompletionAcceptedScope = new(mainCompletionOwner!, durableConversationId!);
            SetStatus("Accepted · waiting for completion");
            mainCompletionAcceptedText = Status.Text; mainCompletionAcceptedBrush = Status.Foreground;
            ApplyMainCompletionPresentation(new("Failed", "Saved workflow failed"));
            Check(Status.Text == "Saved workflow failed" && ReferenceEquals(Status.Foreground, Ui.ErrorText) &&
                attentionStatusSummary?.Text == "Saved workflow failed" &&
                sessionState.Text == "Failed" && ReferenceEquals(sessionState.Foreground, Ui.Muted),
                "An accepted run's later saved failure reaches actionable attention without a prior mirror.");
            dismissAttentionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ApplyMainCompletionPresentation(new("Failed", "Saved workflow failed"));
            Check(connectionBanner.Visibility == Visibility.Collapsed &&
                attentionStatusSummary?.Text == "Saved workflow failed" &&
                Bounds(composerSendButton!, root) == sendBounds,
                "Repeated identical failed polling preserves dismissal and composer geometry.");
            SetStatus("Unrelated owner failure", true);
            ApplyMainCompletionPresentation(new("Failed", "Saved workflow failed"));
            Check(Status.Text == "Unrelated owner failure" &&
                ReferenceEquals(Status.Foreground, Ui.ErrorText),
                "A completion observation cannot overwrite an unrelated current notice.");
        }
        finally
        {
            nativeChat = oldNative; nativeAttentionView = oldView; nativeAttentionHost.Content = oldHostContent;
            clientField.SetValue(this, oldClient); connectedField.SetValue(this, false); durableConversationId = oldChat;
            mainCompletionOwner = oldOwner; nativeAttentionOwner = oldAttentionOwner; nativeAttentionSnapshot = oldAttentionSnapshot;
            nativeAttentionConnectionVersion = oldAttentionVersion;
            dismissedAttention = oldDismissed; displayedAttention = oldDisplayed;
            mainCompletionMirror = oldMirror; mainCompletionMirrorBrush = oldMirrorBrush;
            mainCompletionAcceptedScope = oldAcceptedScope; mainCompletionAcceptedText = oldAcceptedText;
            mainCompletionAcceptedBrush = oldAcceptedBrush;
            sessionState.Text = oldSessionText; sessionState.Foreground = oldSessionBrush;
            if (oldSessionTipBinding is not null) sessionState.SetBinding(ToolTipProperty, oldSessionTipBinding);
            else sessionState.ToolTip = oldSessionTip;
            AutomationProperties.SetName(sessionState, oldSessionName);
            Status.Text = oldStatus; Status.Foreground = oldBrush; RefreshShellConnection();
        }
        return checks;
    }

}
