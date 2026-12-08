using System.Text;
using System.Text.Json;

namespace Cerebral.GenerativeUiPlugin;

public sealed record ViewComponent(string Id, string Kind, string Text, IReadOnlyList<string> Options);
public sealed record ViewDocument(string ViewId, long Revision, string Title, IReadOnlyList<ViewComponent> Components)
{
    public const string Schema = "pegasus.cerebral.generative-ui/1";
    public const string Fence = "```cerebral-ui\n";
    public const int MaximumBytes = 32_768;

    // The entire message must be one fenced document. Ordinary prose/code is never scanned for executable intent.
    public static bool TryReadMessage(string text, out ViewDocument? document)
    {
        document = null;
        if (text.Length > MaximumBytes + Fence.Length + 4 || !text.StartsWith(Fence, StringComparison.Ordinal) ||
            !text.EndsWith("\n```", StringComparison.Ordinal)) return false;
        try { document = Parse(text[Fence.Length..^4]); return true; }
        catch (Exception e) when (e is JsonException or ArgumentException) { return false; }
    }

    public static ViewDocument Parse(string json)
    {
        if (json.Length > MaximumBytes || Encoding.UTF8.GetByteCount(json) > MaximumBytes) throw Invalid();
        using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = parsed.RootElement;
        Fields(root, "schema", "viewId", "revision", "title", "components");
        if (Text(root, "schema", 64) != Schema) throw Invalid();
        var viewId = Identifier(root, "viewId");
        var revisionValue = root.GetProperty("revision");
        if (revisionValue.ValueKind != JsonValueKind.Number || !revisionValue.TryGetInt64(out var revision) || revision is < 1 or > 1_000_000_000) throw Invalid();
        var title = Text(root, "title", 120);
        var nodes = root.GetProperty("components");
        if (nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() is < 1 or > 48) throw Invalid();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var components = new List<ViewComponent>();
        var optionCount = 0;
        var buttons = 0;
        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("kind", out var kindValue) ||
                kindValue.ValueKind != JsonValueKind.String) throw Invalid();
            var kind = kindValue.GetString();
            if (kind is not ("text" or "choice" or "stage-response")) throw Invalid();
            Fields(node, kind == "choice" ? ["id", "kind", "text", "options"] : ["id", "kind", "text"]);
            var id = Identifier(node, "id");
            if (!ids.Add(id)) throw Invalid();
            var text = Text(node, "text", kind == "text" ? 2048 : 120);
            var options = new List<string>();
            if (kind == "choice")
            {
                var array = node.GetProperty("options");
                if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 2 or > 16) throw Invalid();
                foreach (var option in array.EnumerateArray()) options.Add(Literal(option, 120));
                optionCount += options.Count;
                if (optionCount > 64 || options.Distinct(StringComparer.Ordinal).Count() != options.Count) throw Invalid();
            }
            if (kind == "stage-response" && ++buttons > 1) throw Invalid();
            components.Add(new(id, kind, text, options.AsReadOnly()));
        }
        if (buttons != 0 && !components.Any(c => c.Kind == "choice")) throw Invalid();
        return new(viewId, revision, title, components.AsReadOnly());
    }

    private static void Fields(JsonElement node, params string[] allowed)
    {
        if (node.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in node.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) throw Invalid();
        if (seen.Count != allowed.Length) throw Invalid();
    }

    private static string Text(JsonElement node, string key, int maximum) => Literal(node.GetProperty(key), maximum);
    private static string Literal(JsonElement value, int maximum)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        var text = value.GetString()!;
        // Reject invisible control/format tricks in model-provided labels; native plain text is still untrusted content.
        if (string.IsNullOrWhiteSpace(text) || text.Length > maximum || text.Any(c =>
            (char.IsControl(c) && c is not ('\n' or '\t')) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) throw Invalid();
        return text;
    }

    private static string Identifier(JsonElement node, string key)
    {
        var id = Text(node, key, 64);
        if (id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) throw Invalid();
        return id;
    }
    private static ArgumentException Invalid() => new("The interactive response is outside the supported schema or resource bounds.");
}

/// <summary>Dispatcher-confined, bounded revision tracking. Same-revision replay is accepted only for the same message and body.</summary>
public sealed class ViewLifetime
{
    private readonly Dictionary<string, (long Revision, string MessageId, string Body)> views = new(StringComparer.Ordinal);
    private string? generation;
    private string? session;
    public void Reset(string newGeneration, string? newSession)
    {
        views.Clear(); generation = newGeneration; session = newSession;
    }
    public bool Admit(string expectedGeneration, string? expectedSession, string messageId, string body, ViewDocument document)
    {
        if (generation != expectedGeneration || session != expectedSession || string.IsNullOrWhiteSpace(messageId)) return false;
        if (views.TryGetValue(document.ViewId, out var old))
        {
            if (document.Revision < old.Revision) return false;
            if (document.Revision == old.Revision) return old.MessageId == messageId && old.Body == body;
        }
        else if (views.Count >= 8) return false;
        views[document.ViewId] = (document.Revision, messageId, body);
        return true;
    }
    public bool IsCurrent(string expectedGeneration, string? expectedSession, string messageId, ViewDocument document) =>
        generation == expectedGeneration && session == expectedSession && views.TryGetValue(document.ViewId, out var current) &&
        current.Revision == document.Revision && current.MessageId == messageId;
}
