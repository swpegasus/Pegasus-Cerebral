using System.Text.Json;
using Cerebral.Core;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

/// <summary>Bounded read-only access to reusable story guidance. Book canon remains in BookBible.db.</summary>
public sealed class StoryReferenceToolExtension(StoryReferenceLibrary library) : IToolExtension
{
    private const int MaximumContextBytes = 64 * 1024;

    public IReadOnlyList<ToolDescriptor> Tools { get; } =
    [
        Tool("book.reference.list", "List installed reusable story-architecture libraries. These libraries contain guidance, not book canon.", "book.reference.read", [], new { }),
        Tool("book.reference.search", "Search reusable story-architecture modules by purpose, keywords, or body text before reading exact modules. Natural multiword questions are tokenized and ranked; use only IDs returned by search or templates.", "book.reference.read", ["query"],
            new { libraryId = Text("Optional exact library ID."), query = Text("Short natural-language architecture question or search terms."), level = Text("Optional exact architecture level."), family = Text("Optional exact module family."), limit = new { type = "integer", minimum = 1, maximum = 50 } }),
        Tool("book.reference.templates", "List bounded story-architecture templates and their ordered module IDs.", "book.reference.read", [],
            new { libraryId = Text("Optional exact library ID.") }),
        Tool("book.reference.read", "Read 1-8 exact reusable story-architecture modules into a sanitized bounded context. The result is guidance and never author-approved canon.", "book.reference.read", ["libraryId", "moduleIds"],
            new { libraryId = Text("Exact library ID returned by book.reference.list."), moduleIds = new { type = "array", minItems = 1, maxItems = 8, items = Text("Exact module ID returned by search or templates.") }, maxUtf8Bytes = new { type = "integer", minimum = 512, maximum = MaximumContextBytes } }, ["book.reference.search", "book.reference.templates"], ["book.reference.search", "book.reference.templates"])
    ];

    public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var args = call.Arguments;
            object value = call.Name switch
            {
                "book.reference.list" => library.List(),
                "book.reference.search" => library.Search(Optional(args, "libraryId"), Required(args, "query"),
                    Optional(args, "level"), Optional(args, "family"), Integer(args, "limit", 12)),
                "book.reference.templates" => library.Templates(Optional(args, "libraryId")),
                "book.reference.read" => library.Read(Required(args, "libraryId"), Strings(args, "moduleIds"),
                    Integer(args, "maxUtf8Bytes", 16 * 1024)),
                _ => throw new ArgumentException("Unknown Pegasus Books reference tool.")
            };
            return Task.FromResult(new ToolResult(true, JsonSerializer.Serialize(value, CerebralJson.Options)));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
        {
            return Task.FromResult(new ToolResult(false, ex.Message));
        }
    }

    private static ToolDescriptor Tool(string name, string description, string capability, string[] required, object properties,
        string[]? prerequisiteTools = null, string[]? activationTools = null) =>
        new(name, description, CerebralJson.Element(new { type = "object", properties, required, additionalProperties = false }), capability)
        { PrerequisiteTools = prerequisiteTools ?? [], ActivationTools = activationTools ?? [] };
    private static object Text(string description) => new { type = "string", minLength = 1, maxLength = 2_000, description };
    private static string Required(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw new ArgumentException(name + " is required.");
    private static string? Optional(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;
    private static int Integer(JsonElement args, string name, int fallback) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : fallback;
    private static IReadOnlyList<string> Strings(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "").ToList()
            : throw new ArgumentException(name + " is required.");
}
