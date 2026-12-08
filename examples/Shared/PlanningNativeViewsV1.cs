using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Contracts.Plugins;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Planning;

/// <summary>Common native DATA preparation and original-result display. No invocation or
/// peer object; framework-owned action buttons remain the only commitment path.</summary>
public static class PlanningNativeViewsV1
{
    public const string Slot = DesktopMountSlots.WorkspaceActions;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, MaxDepth = 16
    };
    public static DesktopPluginFeatureRequirementV1 Requirement(string operation, bool optional)
    {
        var op = PlanningFeatureContractV1.Operation(operation);
        return new(operation, "service", PlanningFeatureContractV1.ProviderId, PlanningFeatureContractV1.PackageVersion,
            null, null, optional, new(op.Id, op.ContractId, op.Version, op.InputSchemaSha256, op.OutputSchemaSha256));
    }
    public static DesktopMountFeatureInputAction Action(string operation, bool optional) => new(
        new(operation, Slot) { Applicability = new() { Surfaces = DesktopMountSurfaces.Orchestrator } },
        operation switch { PlanningFeatureContractV1.Browse => "Browse plans", PlanningFeatureContractV1.Read => "Read plan", _ => "Create plan" },
        Requirement(operation, optional));
    public static DesktopFeatureInputStateV1 Stage(IDesktopPluginHost host, string operation,
        DesktopConversationBinding binding, JsonElement arguments, string summary)
    {
        if (host.GetConversation().Binding != binding || binding.SessionId is null)
            throw new InvalidOperationException("The chat changed. Prepare the inputs again in the current chat.");
        var input = PlanningFeatureContractV1.ReadInput(operation, arguments);
        if (input.GoalSelection is { } selection && selection.GetProperty("conversationId").GetString() != binding.SessionId)
            throw new InvalidDataException("The selected journal entry belongs to a different chat.");
        var scoped = host as IDesktopFeatureInputHostV1 ?? throw new NotSupportedException("This host cannot prepare Planning actions.");
        var state = scoped.ReadFeatureInput(Slot, operation, binding);
        return scoped.ReplaceFeatureInput(new(Slot, operation, binding, state.Revision, summary, arguments.Clone()));
    }
    public static JsonElement? ReadResult(IDesktopPluginHost host, string operation, bool optional,
        DesktopConversationBinding binding, out string message)
    {
        if (host.GetConversation().Binding != binding || binding.SessionId is null)
        { message = "Open a saved chat to prepare Planning actions."; return null; }
        if (host is not IDesktopFeatureInputHostV1 inputs)
        { message = "Planning is unavailable on this host. The conversation goal and corrections remain available."; return null; }
        var state = inputs.ReadFeatureInput(Slot, operation, binding);
        if (state.Original is not { } original || original.Receipt is not { } rawReceipt)
        { message = state.Reason ?? "Prepare inputs, then review and commit the host action."; return null; }
        var requirement = Requirement(operation, optional);
        var proposal = PluginFeatureContractV1.ReadProposal(DesktopPluginFeatureContractV1.Serialize(original.Proposal));
        var receipt = PluginFeatureContractV1.ReadReceipt(DesktopPluginFeatureContractV1.Serialize(rawReceipt));
        if (original.Proposal.Requirement != requirement || proposal.ExpectedChat.ConversationId != binding.SessionId ||
            receipt.IntentKey != proposal.IntentKey || receipt.ProposalSha256 != proposal.ProposalSha256 ||
            receipt.Admission is { } admitted && (admitted.ProviderRuntime != "service" || admitted.ProviderId != requirement.ProviderId ||
                admitted.ProviderVersion != requirement.ExactVersion || admitted.Operation != PlanningFeatureContractV1.Operation(operation)))
            throw new InvalidDataException("The original Planning result does not match this action.");
        if (receipt.Status != "succeeded")
        {
            message = receipt.Status switch {
                "result-unusable" => "The operation succeeded, but its result is unusable here. Inspect the original action; do not repeat it.",
                "unknown" or "unconfirmed" or "not-observed" or "receipt-unavailable" => "The original action is unresolved. Inspect that same action; do not send a new one.",
                _ => receipt.Summary };
            return null;
        }
        // ReadReceipt verifies complete/validated/nontruncated output and the exact schema hash.
        // Worker schema validation supplies the declared envelope; add domain checks before UI.
        var envelope = receipt.Output!.Data;
        var names = envelope.EnumerateObject().Select(p => p.Name).ToArray();
        var allowed = operation == PlanningFeatureContractV1.Create ? new[] { "result", "childObservation", "goalSelection" } :
            new[] { "result", "childObservation" };
        if (!names.Contains("result", StringComparer.Ordinal) || !names.Contains("childObservation", StringComparer.Ordinal) ||
            names.Except(allowed, StringComparer.Ordinal).Any() ||
            envelope.GetProperty("childObservation").GetProperty("status").GetString() != "succeeded")
            throw new InvalidDataException("The Planning result envelope is unusable.");
        var input = PlanningFeatureContractV1.ReadInput(operation, proposal.Arguments);
        var hasSelection = envelope.TryGetProperty("goalSelection", out var selected);
        if (hasSelection != input.GoalSelection.HasValue || hasSelection &&
            (input.GoalSelection is not { } expected || !JsonElement.DeepEquals(selected, expected)))
            throw new InvalidDataException("Selected-entry provenance changed.");
        var result = PlanningFeatureContractV1.ProjectResult(input, envelope.GetProperty("result"));
        message = "Confirmed original Planning result.";
        return result;
    }
    public static TextBlock Text(string value)
    {
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
        text.SetResourceReference(TextBlock.ForegroundProperty, DesktopThemeResourceKeys.TextBrush); return text;
    }
    public static bool Recoverable(Exception error) => error is ArgumentException or InvalidOperationException or InvalidDataException or JsonException or NotSupportedException or KeyNotFoundException;
}

/// <summary>Explicit user-authored create inputs, shared by Planning and GoalCard. A selected
/// excerpt is reference-only and never fills content or criteria.</summary>
public sealed class PlanningCreateViewV1 : StackPanel, IDisposable
{
    private readonly IDesktopPluginHost host;
    private readonly bool optional;
    private DesktopConversationBinding binding;
    private JsonElement? selected;
    private readonly TextBox title = new() { MaxLength = 256 }, content = new() { MaxLength = 24576, AcceptsReturn = true, MinHeight = 72 },
        criteria = new() { MaxLength = 4096, AcceptsReturn = true, MinHeight = 48 };
    private readonly TextBlock status = PlanningNativeViewsV1.Text("Preparing a draft does not create a plan."),
        selectedText = PlanningNativeViewsV1.Text("No journal entry selected."), result = PlanningNativeViewsV1.Text("");
    private bool disposed;
    public PlanningCreateViewV1(IDesktopPluginHost host, bool optional)
    {
        this.host = host; this.optional = optional; binding = host.GetConversation().Binding;
        Children.Add(PlanningNativeViewsV1.Text("New plan · explicit inputs"));
        Field("Title", title, "PlanningCreateTitle"); Field("Content", content, "PlanningCreateContent");
        Field("Acceptance criteria (required)", criteria, "PlanningCreateCriteria");
        Children.Add(selectedText);
        var clear = new Button { Content = "Clear selected entry", HorizontalAlignment = HorizontalAlignment.Left };
        clear.Click += (_, _) => SetSelectedEntry(null); Children.Add(clear);
        var prepare = new Button { Content = "Prepare plan for review", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 2),
            IsEnabled = host is IDesktopFeatureInputHostV1 };
        AutomationProperties.SetAutomationId(prepare, "PlanningPrepareCreate");
        prepare.Click += (_, _) => Prepare(); Children.Add(prepare);
        Children.Add(status); Children.Add(result);
        Children.Add(PlanningNativeViewsV1.Text("Review the host’s Create plan inputs and choose Commit draft separately. Missing or incompatible Planning disables commitment; it does not affect the goal card or corrections."));
        Loaded += (_, _) => Refresh();
        host.ConversationChanged += Changed;
        if (host is IDesktopFeatureInputHostV1 input) input.FeatureInputChanged += InputChanged;
    }
    private void Field(string label, TextBox field, string id)
    {
        var caption = PlanningNativeViewsV1.Text(label); Children.Add(caption);
        AutomationProperties.SetAutomationId(field, id);
        AutomationProperties.SetName(field, "Plan " + label.ToLowerInvariant());
        AutomationProperties.SetLabeledBy(field, caption);
        Children.Add(field);
    }
    public void SetSelectedEntry(JsonElement? entry)
    {
        if (disposed || host.GetConversation().Binding != binding) return;
        selected = entry?.Clone();
        selectedText.Text = entry is { } value ? "Selected journal entry " + value.GetProperty("sequence").GetInt64() +
            (value.GetProperty("truncated").GetBoolean() ? " · visible excerpt only" : " · one displayed entry") + "\n" +
            value.GetProperty("visibleText").GetString() : "No journal entry selected.";
    }
    private void Prepare()
    {
        if (disposed) return;
        try
        {
            var args = new JsonObject { ["title"] = title.Text, ["content"] = content.Text, ["acceptanceCriteria"] = criteria.Text };
            if (selected is { } entry) args["goalSelection"] = JsonNode.Parse(entry.GetRawText());
            var state = PlanningNativeViewsV1.Stage(host, PlanningFeatureContractV1.Create, binding,
                JsonSerializer.SerializeToElement(args), "Create the explicit plan: " + title.Text.Trim());
            status.Text = state.CanCommitDraft ? "Plan draft prepared. Review and commit the host action; no plan has been created yet." :
                "Plan draft prepared only. " + state.Reason;
        }
        catch (Exception error) when (PlanningNativeViewsV1.Recoverable(error))
        { status.Text = "Plan draft was not prepared. Enter a title and acceptance criteria, check the selected chat and input limits, then try explicitly."; }
    }
    private void Changed(object? sender, DesktopConversationChangedEventArgs args)
    {
        if (disposed || args.Conversation.Binding == binding) return;
        binding = args.Conversation.Binding; selected = null;
        title.Clear(); content.Clear(); criteria.Clear(); selectedText.Text = "No journal entry selected."; result.Text = "";
        status.Text = "Chat changed. Enter inputs for this chat; the original host action is preserved.";
        Refresh();
    }
    private void InputChanged(object? sender, DesktopFeatureInputChangedEventArgs args)
    { if (args.Slot == PlanningNativeViewsV1.Slot && args.ActionId == PlanningFeatureContractV1.Create) Refresh(); }
    private void Refresh()
    {
        if (disposed || host.GetConversation().Binding != binding) return;
        try
        {
            var data = PlanningNativeViewsV1.ReadResult(host, PlanningFeatureContractV1.Create, optional, binding, out var message);
            result.Text = data is { } created ? "Original plan created at exact revision " + created.GetProperty("task").GetProperty("revision").GetInt64() +
                ". State: pending; task review has not been accepted." : message;
        }
        catch (Exception error) when (PlanningNativeViewsV1.Recoverable(error))
        { result.Text = "The original result cannot be displayed. Inspect the host action; do not repeat creation."; }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        host.ConversationChanged -= Changed;
        if (host is IDesktopFeatureInputHostV1 input) input.FeatureInputChanged -= InputChanged;
    }
}
