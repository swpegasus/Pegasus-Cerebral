using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Contracts.Collaboration;
using Cerebral.Desktop.Plugins;
using Cerebral.Planning;

namespace Cerebral.PlanningPlugin.Native;

/// <summary>Planning UI prepares DATA only. Host-owned action controls commit exact snapshots.</summary>
public sealed class PlanningDesktopPlugin : IDesktopPlugin, IDesktopMountPlugin
{
    private IDesktopPluginHost? host;
    private readonly List<View> views = [];
    private bool disposed;
    public IReadOnlyList<DesktopPanel> Panels => [];
    public IReadOnlyList<DesktopAction> ComposerActions => [];
    public IReadOnlyList<IDesktopMountContribution> MountContributions => [
        new DesktopMountView(new("planning", DesktopMountSlots.SidebarTabs)
            { Applicability = new() { Surfaces = DesktopMountSurfaces.Orchestrator } }, "Planning", CreateView),
        PlanningNativeViewsV1.Action(PlanningFeatureContractV1.Browse, false),
        PlanningNativeViewsV1.Action(PlanningFeatureContractV1.Read, false),
        PlanningNativeViewsV1.Action(PlanningFeatureContractV1.Create, false) ];
    public void Initialize(IDesktopPluginHost value)
    {
        if (host is not null || disposed) throw new InvalidOperationException("Planning UI is already initialized or disposed.");
        host = value;
    }
    public DesktopMessagePresentation? CreateMessagePresentation(DesktopMessageSnapshot message) => null;
    private FrameworkElement CreateView()
    {
        if (host is null || disposed) throw new InvalidOperationException("Planning UI is unavailable.");
        var view = new View(host); views.Add(view); return view;
    }
    public void Dispose() { if (disposed) return; disposed = true; foreach (var view in views) view.Dispose(); views.Clear(); host = null; }

    private sealed class View : ScrollViewer, IDisposable
    {
        private readonly IDesktopPluginHost host;
        private DesktopConversationBinding binding;
        private readonly TextBox limit = new() { Text = "8", MaxLength = 2, Width = 70, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly ListBox plans = new() { MaxHeight = 260 };
        private readonly TextBlock pageStatus = PlanningNativeViewsV1.Text("No page requested."), readStatus = PlanningNativeViewsV1.Text("No full plan loaded.");
        private readonly Button next = new() { Content = "Prepare next page", IsEnabled = false }, read = new() { Content = "Prepare exact plan read", IsEnabled = false };
        private readonly PlanningCreateViewV1 create;
        private string? cursor;
        private bool disposed;
        public View(IDesktopPluginHost host)
        {
            this.host = host; binding = host.GetConversation().Binding;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            var body = new StackPanel { Margin = new Thickness(10) }; Content = body;
            body.Children.Add(PlanningNativeViewsV1.Text("Plans · current chat"));
            body.Children.Add(PlanningNativeViewsV1.Text("Browsing reads one page. Opening this view never creates a plan or starts work."));
            var limitLabel = PlanningNativeViewsV1.Text("Page size (1–32)"); body.Children.Add(limitLabel);
            AutomationProperties.SetAutomationId(limit, "PlanningPageLimit");
            AutomationProperties.SetName(limit, "Plans per page (1–32)");
            AutomationProperties.SetLabeledBy(limit, limitLabel); body.Children.Add(limit);
            var browse = new Button { Content = "Prepare browse", HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetAutomationId(browse, "PlanningPrepareBrowse"); browse.Click += (_, _) => Browse(null); body.Children.Add(browse);
            AutomationProperties.SetAutomationId(next, "PlanningPrepareNext"); next.Click += (_, _) => { if (cursor is { } after) Browse(after); }; body.Children.Add(next);
            body.Children.Add(pageStatus); AutomationProperties.SetAutomationId(plans, "PlanningPlanList"); body.Children.Add(plans);
            plans.SelectionChanged += (_, _) => read.IsEnabled = plans.SelectedItem is ListBoxItem { Tag: CerebralTaskCoordinate };
            AutomationProperties.SetAutomationId(read, "PlanningPrepareRead"); read.Click += (_, _) => Read(); body.Children.Add(read); body.Children.Add(readStatus);
            create = new(host, optional: false); body.Children.Add(create);
            var refresh = new Button { Content = "Refresh displayed action status", HorizontalAlignment = HorizontalAlignment.Left };
            refresh.Click += (_, _) => Refresh(); body.Children.Add(refresh);
            body.Children.Add(PlanningNativeViewsV1.Text("Prepared inputs need a separate review and commit in the host’s Planning action controls."));
            Loaded += (_, _) => Refresh();
            host.ConversationChanged += Changed;
            if (host is IDesktopFeatureInputHostV1 inputs) inputs.FeatureInputChanged += InputChanged;
        }
        private void Browse(string? after)
        {
            if (disposed) return;
            try
            {
                if (!int.TryParse(limit.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 32)
                    throw new ArgumentException("Page size is invalid.");
                var args = new JsonObject { ["limit"] = count }; if (after is not null) args["afterTaskId"] = after;
                var state = PlanningNativeViewsV1.Stage(host, PlanningFeatureContractV1.Browse, binding,
                    JsonSerializer.SerializeToElement(args), after is null ? "Browse one page of plans." : "Browse the next page of plans.");
                pageStatus.Text = state.CanCommitDraft ? "Browse prepared. Review and commit the host action." : "Browse prepared only. " + state.Reason;
            }
            catch (Exception error) when (PlanningNativeViewsV1.Recoverable(error))
            { pageStatus.Text = "Browse was not prepared. Check the current chat and page size (1–32)."; }
        }
        private void Read()
        {
            if (disposed || plans.SelectedItem is not ListBoxItem { Tag: CerebralTaskCoordinate task }) return;
            try
            {
                var state = PlanningNativeViewsV1.Stage(host, PlanningFeatureContractV1.Read, binding,
                    JsonSerializer.SerializeToElement(new { task }, PlanningNativeViewsV1.Json), "Read the selected exact plan revision.");
                readStatus.Text = state.CanCommitDraft ? "Exact read prepared. Review and commit the host action." : "Exact read prepared only. " + state.Reason;
            }
            catch (Exception error) when (PlanningNativeViewsV1.Recoverable(error))
            { readStatus.Text = "Exact read was not prepared. Refresh the current chat’s confirmed page."; }
        }
        private void InputChanged(object? sender, DesktopFeatureInputChangedEventArgs args)
        {
            if (args.Slot != PlanningNativeViewsV1.Slot) return;
            if (args.ActionId == PlanningFeatureContractV1.Browse) RefreshPage();
            if (args.ActionId == PlanningFeatureContractV1.Read) RefreshRead();
        }
        private void Changed(object? sender, DesktopConversationChangedEventArgs args)
        {
            if (disposed || args.Conversation.Binding == binding) return;
            binding = args.Conversation.Binding; plans.Items.Clear(); cursor = null; next.IsEnabled = false; read.IsEnabled = false;
            pageStatus.Text = "Chat changed. Prepare a page for this chat."; readStatus.Text = "No full plan loaded for this chat."; Refresh();
        }
        private void Refresh()
        { RefreshPage(); RefreshRead(); }
        private void RefreshPage()
        {
            if (disposed || host.GetConversation().Binding != binding) return;
            try
            {
                var pageData = PlanningNativeViewsV1.ReadResult(host, PlanningFeatureContractV1.Browse, false, binding, out var pageMessage);
                if (pageData is { } data)
                {
                    var page = data.Deserialize<CerebralTaskPage>(PlanningNativeViewsV1.Json)!;
                    plans.Items.Clear(); read.IsEnabled = false;
                    foreach (var item in page.Items.Where(item => item.Kind == "plan"))
                        plans.Items.Add(new ListBoxItem { Content = item.Title + " · revision " + item.Task.Revision + " · preview", Tag = item.Task });
                    cursor = page.NextAfterTaskId; next.IsEnabled = cursor is not null;
                    pageStatus.Text = $"Original page: {plans.Items.Count} plans shown. " +
                        (page.PageComplete ? "This page is complete. " : "This page is partial. ") +
                        (page.ProjectComplete ? "Project record coverage is complete. " : "Project record coverage is incomplete. ") +
                        (cursor is not null ? "More records remain to browse, even if this filtered page is empty." : "No continuation cursor was returned.") +
                        " List entries are previews; full records have not been read.";
                }
                else { plans.Items.Clear(); cursor = null; next.IsEnabled = false; read.IsEnabled = false; pageStatus.Text = pageMessage; }
            }
            catch (Exception error) when (PlanningNativeViewsV1.Recoverable(error))
            { plans.Items.Clear(); cursor = null; next.IsEnabled = false; read.IsEnabled = false; pageStatus.Text = "The original page cannot be displayed. Inspect its host action; no request was repeated."; }
        }
        private void RefreshRead()
        {
            if (disposed || host.GetConversation().Binding != binding) return;
            try
            {
                var readData = PlanningNativeViewsV1.ReadResult(host, PlanningFeatureContractV1.Read, false, binding, out var readMessage);
                if (readData is { } full)
                {
                    var exact = full.Deserialize<CerebralTaskRead>(PlanningNativeViewsV1.Json)!;
                    readStatus.Text = "Original confirmed plan: " + exact.Item.Title + "\nExact revision " + exact.Item.Task.Revision + " · full record loaded\n" +
                        exact.Item.Content + "\nAcceptance criteria: " + exact.Item.AcceptanceCriteria;
                }
                else readStatus.Text = readMessage;
            }
            catch (Exception error) when (PlanningNativeViewsV1.Recoverable(error))
            { readStatus.Text = "No usable full plan result. Inspect the original host action; no request was repeated."; }
        }
        public void Dispose()
        {
            if (disposed) return; disposed = true; create.Dispose(); host.ConversationChanged -= Changed;
            if (host is IDesktopFeatureInputHostV1 inputs) inputs.FeatureInputChanged -= InputChanged;
        }
    }
}
