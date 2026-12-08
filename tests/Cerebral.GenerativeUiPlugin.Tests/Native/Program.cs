using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Cerebral.Core;
using Cerebral.Desktop.Plugins;
using Cerebral.GenerativeUiPlugin;

internal static class Program
{
    private static int checks;
    private static void Check(bool value, string name) { if (!value) throw new InvalidOperationException(name); checks++; }
    private const string Document = """{"schema":"pegasus.cerebral.generative-ui/1","viewId":"plan","revision":1,"title":"Synthetic plan fixture","components":[{"id":"pace","kind":"choice","text":"Pace","options":["Slow","Fast"]},{"id":"apply","kind":"stage-response","text":"Continue"}]}""";
    private static string Message(string json) => "```cerebral-ui\n" + json + "\n```";
    [STAThread]
    public static int Main()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var exit = 0;
        application.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
        {
            try { await RunAsync(); Console.WriteLine($"PASS {checks} synthetic WPF/fake-host and direct service unit checks; no Worker/model/end-to-end evidence."); }
            catch (Exception error) { Console.Error.WriteLine(error); exit = 1; }
            finally { application.Shutdown(); }
        }));
        application.Run();
        return exit;
    }

    private static async Task RunAsync()
    {
        var service = new GenerativeUiServicePlugin();
        service.Initialize(new FakeServiceHost());
        var context = new ToolExecutionContext(new AgentProfile { Id = "synthetic-profile" }, "synthetic-chat", "synthetic-job");
        var call = new ToolCall("generative_ui.compose", JsonSerializer.SerializeToElement(new { document = Document }));
        var composed = await service.ExecuteAsync(call, context, default);
        Check(composed.Success && composed.Evidence?.State == "validated-only", "composition validation outcome");
        var result = JsonDocument.Parse(composed.Content).RootElement;
        Check(!result.GetProperty("rendered").GetBoolean(), "composition does not claim rendering");
        Check(result.GetProperty("assistantMessage").GetString() == Message(Document), "composition accepted-message route");
        Check(composed.Content.Length <= 32_768 && !composed.Truncated, "normal complete result fits host ceiling");
        // Literal '<' is safe data but default result JSON serialization expands each character sixfold.
        string EscapedDocument(int components) => "{\"schema\":\"pegasus.cerebral.generative-ui/1\",\"viewId\":\"escaped\",\"revision\":1,\"title\":\"Escaping boundary\",\"components\":[" +
            string.Join(",", Enumerable.Range(0, components).Select(i => "{\"id\":\"text" + i + "\",\"kind\":\"text\",\"text\":\"" + new string('<', 2048) + "\"}")) + "]}";
        async Task<ToolResult> Compose(string document) => await service.ExecuteAsync(call with
            { Arguments = JsonSerializer.SerializeToElement(new { document }) }, context, default);
        var expanded = await Compose(EscapedDocument(8));
        Check(!expanded.Success && expanded.Evidence?.Outcome == ToolExecutionOutcome.Rejected && expanded.Evidence.State == "result-too-large",
            "valid 17KiB escaped document rejected before successful oversized output");
        Check(expanded.Content.Length < 256 && !expanded.Truncated, "oversize diagnostic remains bounded and complete");
        var boundaryDocument = EscapedDocument(1);
        var baseline = await Compose(boundaryDocument);
        Check(baseline.Success, "escaped content below ceiling succeeds");
        var exactDocument = boundaryDocument + new string(' ', 32_768 - baseline.Content.Length);
        var exact = await Compose(exactDocument);
        Check(exact.Success && exact.Content.Length == 32_768 && !exact.Truncated, "exact host output ceiling accepted intact");
        using var exactJson = JsonDocument.Parse(exact.Content);
        Check(exactJson.RootElement.GetProperty("assistantMessage").GetString() == Message(exactDocument), "boundary JSON and complete fence roundtrip without truncation");
        var above = await Compose(exactDocument + " ");
        Check(!above.Success && above.Evidence?.State == "result-too-large" && !above.Truncated, "one character over output ceiling refused");
        Check(!(await service.ExecuteAsync(call with { Name = "execute" }, context, default)).Success, "service rejects arbitrary dispatch");
        using var duplicated = JsonDocument.Parse("{\"document\":\"bad\",\"document\":\"bad\"}");
        Check(!(await service.ExecuteAsync(call with { Arguments = duplicated.RootElement.Clone() }, context, default)).Success, "provider rejects duplicate fields");
        Check(!(await service.ExecuteAsync(call with { Arguments = JsonSerializer.SerializeToElement(new { document = Document, url = "https://example.com" }) }, context, default)).Success, "provider rejects extra fields");
        var cancelled = new CancellationToken(true);
        try { await service.ExecuteAsync(call, context, cancelled); throw new Exception("service ignored cancellation"); }
        catch (OperationCanceledException) { checks++; }
        service.Dispose();
        try { await service.ExecuteAsync(call, context, default); throw new Exception("service ignored disposal"); }
        catch (ObjectDisposedException) { checks++; }

        var host = new FakeDesktopHost();
        using var plugin = new GenerativeUiPlugin();
        plugin.Initialize(host);
        var renderer = (DesktopMountMessageDecoration)plugin.MountContributions.Single();
        var message = new DesktopMessageSnapshot("m1", host.Binding, "assistant", Message(Document), DateTimeOffset.UtcNow);
        Check(renderer.Render(message with { Role = "user" }) is null, "user message cannot activate");
        Check(renderer.Render(message with { Truncated = true }) is null, "truncated message cannot activate");
        Check(renderer.Render(message with { Binding = new("other", "other") }) is null, "other chat cannot activate");
        Check(renderer.Render(message with { Text = "ordinary assistant response" }) is null, "missing UI payload degrades");
        Check(renderer.Render(message with { Text = "```cerebral-ui\n{}\n```" }) is TextBlock, "invalid UI displays bounded diagnostic");
        var panel = (StackPanel)renderer.Render(message)!;
        var choice = panel.Children.OfType<ComboBox>().Single();
        var button = panel.Children.OfType<Button>().Single();
        var status = panel.Children.OfType<TextBlock>().Last();
        Check((string)button.Content == "Use selections in draft", "fixed action wording");
        Check(choice.SelectedIndex == -1 && choice.Items.Count == 2, "native choice no model preselection");
        choice.SelectedIndex = 1;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(host.DraftCalls == 0, "unloaded view action refused");
        var window = new Window { Title = "Synthetic Generative UI Unit Fixture", Width = 680, Height = 340, Content = panel,
            ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(panel.IsLoaded, "actual WPF loaded lifetime");
            choice.SelectedIndex = -1;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(host.DraftCalls == 0 && status.Text.Contains("Choose an option"), "incomplete choices refused");
            choice.SelectedIndex = 1;
            host.Draft = "preserve user draft";
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(host.DraftCalls == 0 && host.Draft == "preserve user draft", "nonempty draft preserved");
            host.Draft = "";
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(host.DraftCalls == 1 && host.LastUpdate?.Binding == host.Binding && host.LastUpdate.ExpectedRevision == 7, "exact draft binding revision");
            Check(host.Draft.Contains("Fast") && !host.Draft.Contains("Continue"), "only selected values staged");
            Check(host.OtherCalls == 0, "no submission steering or stop");
            host.Draft = "";
            host.Result = DesktopOperationState.Rejected;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(host.DraftCalls == 2 && host.Draft == "" && status.Text.Contains("not confirmed"), "host refusal retained");
            host.Result = DesktopOperationState.Uncertain;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(host.DraftCalls == 3 && status.Text.Contains("not confirmed"), "uncertain result no automatic retry");
            var next = message with { Id = "m2", Text = Message(Document.Replace("\"revision\":1", "\"revision\":2")) };
            host.Commit(next);
            host.Change(host.Binding);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(host.DraftCalls == 3, "committed higher revision survives same-binding metadata notification");
            Check(renderer.Render(message) is TextBlock, "old message cannot reactivate");
            var nextPanel = (StackPanel)renderer.Render(next)!;
            window.Content = nextPanel;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(nextPanel.IsLoaded, "updated native view mounted");
            host.Change(new("generation-2", "chat-2"));
            Check(!nextPanel.IsEnabled, "chat switch disables mounted native view");
            Check(renderer.Render(next) is null, "old conversation no longer decorates");
            plugin.Dispose();
            Check(renderer.Render(next) is null && host.SubscriberCount == 0, "disposal releases event lifetime");
        }
        finally { window.Close(); }
    }

    private sealed class FakeServiceHost : IServicePluginHost
    {
        public string PluginId => "pegasus.generative-ui";
        public string PackageDirectory => "unused-synthetic";
        public string DataDirectory => "unused-synthetic";
        public void Publish(string eventType, string? jobId, object? data) => throw new Exception("unexpected publication");
    }
    private sealed class FakeDesktopHost : IDesktopPluginHost
    {
        public DesktopConversationBinding Binding = new("generation-1", "chat-1");
        public string Draft = "";
        public int DraftCalls;
        public int OtherCalls;
        public DesktopDraftUpdate? LastUpdate;
        public DesktopOperationState Result = DesktopOperationState.Completed;
        public event EventHandler<DesktopConversationChangedEventArgs>? ConversationChanged;
        public event EventHandler<DesktopLeadMessageEventArgs>? LeadMessageCommitted;
        public int SubscriberCount => (ConversationChanged?.GetInvocationList().Length ?? 0) + (LeadMessageCommitted?.GetInvocationList().Length ?? 0);
        public DesktopConversationSnapshot GetConversation() => new(Binding, "Synthetic", null, null, false);
        public DesktopDraftSnapshot GetDraft() => new(Binding, 7, Draft);
        public Task<DesktopOperationResult> ReplaceDraftAsync(DesktopDraftUpdate update, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); DraftCalls++; LastUpdate = update; if (Result == DesktopOperationState.Completed) Draft = update.Text; return Task.FromResult(new DesktopOperationResult(Result)); }
        public void Commit(DesktopMessageSnapshot message) => LeadMessageCommitted?.Invoke(this, new(message));
        public void Change(DesktopConversationBinding binding) { Binding = binding; ConversationChanged?.Invoke(this, new(GetConversation())); }
        public Task<DesktopOperationResult> SubmitAsync(DesktopSubmission submission, CancellationToken cancellationToken = default) { OtherCalls++; throw new Exception("unexpected submission"); }
        public Task<DesktopOperationResult> SteerAsync(DesktopSubmission submission, CancellationToken cancellationToken = default) { OtherCalls++; throw new Exception("unexpected steering"); }
        public Task<DesktopOperationResult> StopAsync(DesktopConversationBinding binding, CancellationToken cancellationToken = default) { OtherCalls++; throw new Exception("unexpected stop"); }
        public void DismissInputGuidance() => throw new Exception("unexpected guidance change");
        public void ReportStatus(string text) { }
        public void RefreshPresentation() { }
    }
}
