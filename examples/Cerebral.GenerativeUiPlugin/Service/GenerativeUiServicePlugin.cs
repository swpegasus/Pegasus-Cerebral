using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.GenerativeUiPlugin;

/// <summary>Pure local composition. The Worker owns tool permissions; this plugin creates no grants, files or view state.</summary>
public sealed class GenerativeUiServicePlugin : IServicePlugin, IToolExtension
{
    public const string Id = "pegasus.generative-ui";
    // The existing Worker extension-result ceiling is 32,768 UTF-16 characters (ToolPolicy.MaxOutput).
    // Enforce it on the serialized envelope: JSON escaping can expand an otherwise bounded document.
    private const int MaximumResultCharacters = 32_768;
    private bool initialized;
    private bool disposed;
    public IReadOnlyList<IToolExtension> ToolExtensions => [this];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => [];
    public IReadOnlyList<ToolDescriptor> Tools { get; } =
    [
        new("generative_ui.compose",
            "Validate a local native interactive response. Pass document as a JSON string using schema pegasus.cerebral.generative-ui/1: viewId (ASCII id, 64), revision (1..1000000000), title (120), components (1..48). Each component has id, kind, text. Kinds: text (2048 chars), choice (text 120 plus options: 2..16 unique strings of 120), stage-response (text 120, at most one). At most 64 options total. No other properties. On success, assistantMessage can be returned verbatim as the whole accepted assistant response for the optional desktop plugin to decorate. Increment revision to update a view in the same chat. The fixed button only stages user selections in an empty draft after a click; the user reviews and sends. Tool success means validation only, not visible UI. Without the desktop plugin, normal fenced text remains usable.",
            JsonSerializer.SerializeToElement(new
            {
                type = "object", properties = new { document = new { type = "string", maxLength = ViewDocument.MaximumBytes } },
                required = new[] { "document" }, additionalProperties = false
            }), "generative-ui.compose")
    ];

    public void Initialize(IServicePluginHost host)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (initialized || host.PluginId != Id) throw new InvalidOperationException("Interactive response plugin identity or lifecycle mismatch.");
        initialized = true;
    }

    public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!initialized) throw new InvalidOperationException("Interactive response plugin has not been initialized.");
        if (call.Name != "generative_ui.compose") return Task.FromResult(Rejected());
        try
        {
            // Check again at the provider boundary; a caller cannot rely on the descriptor as validation.
            if (call.Arguments.ValueKind != JsonValueKind.Object) return Task.FromResult(Rejected());
            var fields = call.Arguments.EnumerateObject();
            if (!fields.MoveNext() || fields.Current.Name != "document" || fields.Current.Value.ValueKind != JsonValueKind.String)
                return Task.FromResult(Rejected());
            var value = fields.Current.Value;
            if (fields.MoveNext()) return Task.FromResult(Rejected());
            var json = value.GetString()!;
            var document = ViewDocument.Parse(json);
            var content = JsonSerializer.Serialize(new
            {
                schema = ViewDocument.Schema, document.ViewId, document.Revision,
                validated = true, rendered = false,
                assistantMessage = ViewDocument.Fence + json + "\n```"
            });
            if (content.Length > MaximumResultCharacters)
                return Task.FromResult(new ToolResult(false, "Interactive response rejected: the serialized result exceeds the output limit. Reduce the document and compose again.")
                { Evidence = new(ToolExecutionOutcome.Rejected, Id, State: "result-too-large") });
            var result = new ToolResult(true, content) { Evidence = new(ToolExecutionOutcome.Succeeded, Id, State: "validated-only") };
            return Task.FromResult(result);
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        { return Task.FromResult(Rejected()); }
    }

    private static ToolResult Rejected() => new(false, "Interactive response rejected: use the declared local schema and resource bounds.")
    { Evidence = new(ToolExecutionOutcome.Rejected, Id, State: "invalid-document") };
    public void Dispose() { disposed = true; initialized = false; }
}
