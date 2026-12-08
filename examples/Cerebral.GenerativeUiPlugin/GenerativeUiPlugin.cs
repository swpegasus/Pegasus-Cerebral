using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Desktop.Plugins;

namespace Cerebral.GenerativeUiPlugin;

/// <summary>Trusted native renderer for untrusted response data. No dynamic markup, browser, service command or model invocation.</summary>
public sealed class GenerativeUiPlugin : DesktopPluginBase, IDesktopMountPlugin
{
    private readonly ViewLifetime lifetime = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly HashSet<FrameworkElement> mounted = [];
    private DesktopConversationBinding? binding;
    private bool disposed;
    public IReadOnlyList<IDesktopMountContribution> MountContributions =>
    [
        new DesktopMountMessageDecoration(new("interactive-response", DesktopMountSlots.MessageDecorations)
        {
            Applicability = new() { Surfaces = DesktopMountSurfaces.Orchestrator, MessageRoles = ["assistant"] }
        }, Render)
    ];

    public override void Initialize(IDesktopPluginHost pluginHost)
    {
        base.Initialize(pluginHost);
        SynchronizeBinding(Host.GetConversation().Binding);
        Host.ConversationChanged += Changed;
        Host.LeadMessageCommitted += Committed;
    }

    private void Changed(object? sender, DesktopConversationChangedEventArgs args)
    {
        if (!SynchronizeBinding(args.Conversation.Binding)) return;
        Host.RefreshPresentation();
    }

    private bool SynchronizeBinding(DesktopConversationBinding current)
    {
        if (binding == current) return false;
        binding = current;
        lifetime.Reset(current.Generation, current.SessionId);
        foreach (var view in mounted) view.IsEnabled = false;
        mounted.Clear();
        return true;
    }

    private void Committed(object? sender, DesktopLeadMessageEventArgs args)
    {
        var message = args.Message;
        if (disposed || message.Role != "assistant" || message.Truncated || message.Binding != Host.GetConversation().Binding) return;
        SynchronizeBinding(message.Binding);
        if (ViewDocument.TryReadMessage(message.Text, out var document))
            lifetime.Admit(message.Binding.Generation, message.Binding.SessionId, message.Id, message.Text, document!);
    }

    private FrameworkElement? Render(DesktopMessageSnapshot message)
    {
        if (disposed || message.Role != "assistant" || message.Truncated ||
            message.Binding != Host.GetConversation().Binding || !message.Text.StartsWith(ViewDocument.Fence, StringComparison.Ordinal)) return null;
        SynchronizeBinding(message.Binding);
        if (!ViewDocument.TryReadMessage(message.Text, out var parsed))
            return Text("Interactive response unavailable: unsupported format or size. The original message is retained.");
        var document = parsed!;
        if (!lifetime.Admit(message.Binding.Generation, message.Binding.SessionId, message.Id, message.Text, document))
            return Text("Interactive response expired or its revision conflicts. Use the latest response in this chat.");
        var panel = new StackPanel { Margin = new Thickness(8), MaxWidth = 720 };
        AutomationProperties.SetAutomationId(panel, "GenerativeUiResponse-" + document.ViewId);
        panel.Children.Add(Text("AI-composed interactive response · " + document.Title));
        var choices = new Dictionary<string, ComboBox>(StringComparer.Ordinal);
        var status = Text("Selections stay here until you choose “Use selections in draft”. Review and send the draft yourself.");
        foreach (var component in document.Components)
        {
            if (component.Kind == "text") panel.Children.Add(Text(component.Text));
            else if (component.Kind == "choice")
            {
                panel.Children.Add(Text(component.Text));
                var choice = new ComboBox { ItemsSource = component.Options, SelectedIndex = -1, Margin = new Thickness(0, 4, 0, 8), MaxDropDownHeight = 240 };
                AutomationProperties.SetName(choice, component.Text);
                AutomationProperties.SetAutomationId(choice, component.Id);
                choices.Add(component.Id, choice);
                panel.Children.Add(choice);
            }
            else
            {
                // Fixed host wording prevents model-supplied button labels from disguising the actual effect.
                var button = new Button { Content = "Use selections in draft", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 4) };
                AutomationProperties.SetAutomationId(button, component.Id);
                button.Click += async (_, _) =>
                {
                    if (!button.IsEnabled) return;
                    button.IsEnabled = false;
                    try
                    {
                        if (disposed || !panel.IsLoaded || !Current(message, document))
                        { status.Text = "This response has expired. Use the latest response in the current chat."; return; }
                        if (choices.Values.Any(c => c.SelectedItem is not string))
                        { status.Text = "Choose an option for each question first."; return; }
                        var draft = Host.GetDraft();
                        if (draft.Binding != message.Binding || draft.Text.Length != 0)
                        { status.Text = "Your draft already contains text or the chat changed. Preserve it and finish that draft first."; return; }
                        // Only user-selected strings from the admitted catalog are returned. No tool names/arguments are accepted.
                        var selections = choices.ToDictionary(pair => pair.Key, pair => (string)pair.Value.SelectedItem, StringComparer.Ordinal);
                        var response = "Interactive response selections (review before sending):\n" + JsonSerializer.Serialize(new
                        { viewId = document.ViewId, revision = document.Revision, selections });
                        var result = await Host.ReplaceDraftAsync(new(message.Binding, draft.Revision, response), cancellation.Token);
                        if (!disposed && Current(message, document))
                            status.Text = result.State == DesktopOperationState.Completed
                                ? "Selections added to your draft. Review and send when ready."
                                : "Draft update was not confirmed. Check the draft before trying again.";
                    }
                    catch (OperationCanceledException) { if (!disposed) status.Text = "Draft update cancelled; check the draft before trying again."; }
                    catch (Exception) { if (!disposed) status.Text = "Draft update was not confirmed. Check the draft; no automatic retry was made."; }
                    finally { if (!disposed && Current(message, document)) button.IsEnabled = true; }
                };
                panel.Children.Add(button);
            }
        }
        panel.Children.Add(status);
        panel.Loaded += (_, _) =>
        {
            if (!disposed && Current(message, document)) mounted.Add(panel);
            else panel.IsEnabled = false;
        };
        panel.Unloaded += (_, _) => mounted.Remove(panel);
        return panel;
    }

    private bool Current(DesktopMessageSnapshot message, ViewDocument document) => !disposed &&
        Host.GetConversation().Binding == message.Binding &&
        lifetime.IsCurrent(message.Binding.Generation, message.Binding.SessionId, message.Id, document);

    private static TextBlock Text(string value)
    {
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
        text.SetResourceReference(TextBlock.ForegroundProperty, DesktopThemeResourceKeys.TextBrush);
        return text;
    }

    public override void Dispose()
    {
        if (disposed) return;
        if (binding is not null)
        {
            Host.ConversationChanged -= Changed;
            Host.LeadMessageCommitted -= Committed;
        }
        disposed = true;
        cancellation.Cancel();
        cancellation.Dispose();
        foreach (var view in mounted) view.IsEnabled = false;
        mounted.Clear();
        lifetime.Reset("disposed", null);
        base.Dispose();
    }
}
