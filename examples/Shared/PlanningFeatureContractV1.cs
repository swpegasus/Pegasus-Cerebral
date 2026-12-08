using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;

namespace Cerebral.Planning;

/// <summary>Plugin-owned domain data, not a host operation, Goal record, or execution grant.</summary>
public static class PlanningFeatureContractV1
{
    public const string ProviderId = "pegasus.planning", PackageVersion = "0.1.0";
    public const int Version = 1;
    public const string Browse = "browse-plans", Read = "read-plan", Create = "create-plan";
    public static IReadOnlyList<string> Operations { get; } = Array.AsReadOnly(new[] { Browse, Read, Create });
    public static PluginFeatureRequirementV1 TaskRequirement { get; } = new("task-workflow", "host",
        CerebralTaskWorkflowOperationContract.ProviderId, null, "1.4.0", "2.0.0", false,
        CerebralTaskWorkflowOperationContract.Operation);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict, MaxDepth = PluginFeatureContractV1.MaximumDepth
    };

    public static PluginFeatureOperationV1 Operation(string operation) => new(operation,
        "pegasus.planning." + Known(operation), Version,
        PluginFeatureContractV1.ComputeSchemaSha256(InputSchema(operation)),
        PluginFeatureContractV1.ComputeSchemaSha256(OutputSchema(operation)));

    /// <summary>Strict selected visible entry only. The host checks the actual conversation;
    /// these coordinates do not prove a full goal read or authorize creation.</summary>
    public static PlanningInputV1 ReadInput(string operation, JsonElement value)
    {
        Known(operation);
        if (PluginFeatureContractV1.CanonicalBytes(value).Length > PluginFeatureContractV1.MaximumArgumentsBytes) throw Invalid();
        switch (operation)
        {
            case Browse:
                Fields(value, [], ["limit", "afterTaskId"]);
                var limit = value.TryGetProperty("limit", out var size) ? checked((int)Integer(size, 1, 32)) : 8;
                var cursor = value.TryGetProperty("afterTaskId", out var after) ? Text(after, 128) : null;
                return new(operation, Wire(new JsonObject { ["action"] = "list", ["limit"] = limit }
                    .WithOptional("afterTaskId", cursor)));
            case Read:
                Fields(value, ["task"], []);
                var task = value.GetProperty("task");
                Fields(task, ["namespace", "recordType", "recordId", "revision"], []);
                if (Text(task.GetProperty("recordType"), 16) != "task") throw Invalid();
                var coordinate = new CerebralTaskCoordinate(Text(task.GetProperty("namespace"), 256), "task",
                    Text(task.GetProperty("recordId"), 128), Integer(task.GetProperty("revision"), 1, long.MaxValue));
                return new(operation, Wire(new JsonObject { ["action"] = "read", ["task"] = Node(task) }), coordinate);
            default:
                Fields(value, ["title", "content", "acceptanceCriteria"], ["goalSelection"]);
                var title = Text(value.GetProperty("title"), 256);
                var content = Text(value.GetProperty("content"), 24576, nonblank: false);
                var criteria = Text(value.GetProperty("acceptanceCriteria"), 4096);
                JsonElement? selection = null;
                if (value.TryGetProperty("goalSelection", out var selected))
                {
                    Fields(selected, ["schemaVersion", "conversationId", "eventId", "runId", "sequence",
                        "journalRevision", "visibleText", "truncated"], []);
                    _ = Integer(selected.GetProperty("schemaVersion"), 1, 1);
                    foreach (var name in new[] { "conversationId", "eventId", "runId" }) _ = Text(selected.GetProperty(name), 128);
                    var sequence = Integer(selected.GetProperty("sequence"), 1, long.MaxValue);
                    _ = Integer(selected.GetProperty("journalRevision"), sequence, long.MaxValue);
                    _ = Text(selected.GetProperty("visibleText"), 4096, nonblank: false);
                    if (selected.GetProperty("truncated").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
                    selection = selected.Clone();
                }
                // Selection never supplies content, criteria, reserved IDs, or native actor fields.
                return new(operation, Wire(new JsonObject { ["action"] = "create", ["title"] = title,
                    ["content"] = content, ["definition"] = new JsonObject { ["kind"] = "plan",
                        ["acceptanceCriteria"] = criteria } }), GoalSelection: selection);
        }
    }

    /// <summary>Additional domain checks on a complete host-schema-validated original output.
    /// Filtering one page does not establish that there are no plans in later pages.</summary>
    public static JsonElement ProjectResult(PlanningInputV1 input, JsonElement data)
    {
        CerebralTaskWorkflowOperationContract.ValidateOutput(data);
        JsonElement result;
        switch (input.Operation)
        {
            case Browse:
                var page = data.Deserialize<CerebralTaskPage>(Json) ?? throw Invalid();
                var requested = input.HostArguments.GetProperty("limit").GetInt32();
                if (page.Items is null || page.Limit < 1 || page.Limit > requested || page.Items.Count > page.Limit ||
                    string.IsNullOrWhiteSpace(page.CoordinatorRunId) || string.IsNullOrWhiteSpace(page.Namespace) ||
                    page.Items.Any(item => item is null || item.Task is null || item.Task.Namespace != page.Namespace ||
                        item.Task.RecordType != "task" || item.Task.Revision < 1 || item.FullRecordLoaded || item.Content is not null)) throw Invalid();
                var filtered = Node(data).AsObject();
                filtered["items"] = new JsonArray(data.GetProperty("items").EnumerateArray()
                    .Where(item => item.GetProperty("kind").GetString() == "plan").Select(Node).ToArray());
                result = Wire(filtered);
                break;
            case Read:
                var read = data.Deserialize<CerebralTaskRead>(Json) ?? throw Invalid();
                if (read.Item is null || !read.ExactRevisionLoaded || !read.Item.FullRecordLoaded ||
                    read.Item.Task != input.Task || read.Item.Kind != "plan" || read.Item.Content is null ||
                    string.IsNullOrWhiteSpace(read.CoordinatorRunId)) throw Invalid();
                result = data.Clone();
                break;
            default:
                var created = data.Deserialize<CerebralTaskWorkflowReceipt>(Json) ?? throw Invalid();
                if (created.Task is null || created.Task.RecordType != "task" || created.Task.Revision < 1 ||
                    created.State != "pending" || created.AttemptId is not null || created.Submission is not null || created.Accepted)
                    throw Invalid();
                result = data.Clone();
                break;
        }
        if (PluginFeatureContractV1.CanonicalBytes(result).Length > PluginFeatureContractV1.MaximumOutputBytes) throw Invalid();
        return result;
    }

    // This is an explicit observation projection, NOT an SDK receipt with its Output removed.
    // Original execution identity/state are copied unchanged; the Engine retains the full child.
    public static JsonElement Observe(PluginFeatureReceiptV1 child)
    {
        PluginFeatureContractV1.Validate(child);
        var observation = Node(PluginFeatureContractV1.Serialize(child)).AsObject();
        observation.Remove("schemaVersion"); observation.Remove("output");
        observation["kind"] = "original-receipt";
        return Wire(observation);
    }
    public static JsonElement Result(PlanningInputV1 input, JsonElement child, JsonElement? result)
    {
        var envelope = new JsonObject { ["childObservation"] = Node(child), ["result"] = result is { } data ? Node(data) : null };
        if (input.GoalSelection is { } selection) envelope["goalSelection"] = Node(selection);
        var value = Wire(envelope);
        if (PluginFeatureContractV1.CanonicalBytes(value).Length > PluginFeatureContractV1.MaximumOutputBytes) throw Invalid();
        return value;
    }

    public static JsonElement InputSchema(string operation) => Wire(Known(operation) switch
    {
        Browse => Object(("limit", Int(1, 32), true), ("afterTaskId", Str(128), true)),
        Read => Object(("task", Coordinate(), false)),
        _ => Object(("title", Str(256), false), ("content", Str(24576, 0), false),
            ("acceptanceCriteria", Str(4096), false), ("goalSelection", SelectionSchema(), true))
    });
    public static JsonElement OutputSchema(string operation)
    {
        var index = Known(operation) switch { Browse => 0, Read => 1, _ => 2 };
        var branch = Node(CerebralTaskWorkflowOperationContract.OutputSchema.GetProperty("oneOf")[index]);
        var resultProperties = branch["properties"]!.AsObject();
        if (operation is Browse or Read)
        {
            var view = operation == Browse ? resultProperties["items"]!["items"]! : resultProperties["item"]!;
            view["properties"]!["kind"] = Const("plan");
            view["properties"]!["fullRecordLoaded"] = new JsonObject { ["type"] = "boolean",
                ["enum"] = new JsonArray(JsonValue.Create(operation == Read)) };
            if (operation == Browse) view["properties"]!["content"] = new JsonObject { ["type"] = "null" };
        }
        else
        {
            resultProperties["state"] = Const("pending");
            resultProperties["attemptId"] = new JsonObject { ["type"] = "null" };
            resultProperties["submission"] = new JsonObject { ["type"] = "null" };
            resultProperties["accepted"] = new JsonObject { ["type"] = "boolean", ["enum"] = new JsonArray(false) };
        }
        var accepted = Node(PluginFeatureContractV1.ReceiptSchema).AsObject();
        var properties = accepted["properties"]!.AsObject();
        properties.Remove("schemaVersion"); properties.Remove("output"); properties["kind"] = Const("original-receipt");
        var required = accepted["required"]!.AsArray();
        required.RemoveAt(required.Select((item, position) => (item, position)).Single(x => x.item!.GetValue<string>() == "schemaVersion").position);
        required.Add("kind");
        var fields = new List<(string, JsonNode, bool)> {
            ("childObservation", accepted, false),
            ("result", new JsonObject { ["oneOf"] = new JsonArray(branch, new JsonObject { ["type"] = "null" }) }, false) };
        if (operation == Create) fields.Add(("goalSelection", SelectionSchema(), true));
        return Wire(Object(fields.ToArray()));
    }
    private static JsonObject SelectionSchema() => Object(("schemaVersion", new JsonObject { ["type"] = "integer", ["enum"] = new JsonArray(1) }, false),
        ("conversationId", Str(128), false), ("eventId", Str(128), false), ("runId", Str(128), false),
        ("sequence", Int(1), false), ("journalRevision", Int(1), false), ("visibleText", Str(4096, 0), false),
        ("truncated", new JsonObject { ["type"] = "boolean" }, false));
    private static JsonObject Coordinate() => Object(("namespace", Str(256), false), ("recordType", Const("task"), false),
        ("recordId", Str(128), false), ("revision", Int(1), false));
    private static JsonObject Object(params (string Name, JsonNode Schema, bool Optional)[] fields)
    {
        var properties = new JsonObject(); var required = new JsonArray();
        foreach (var field in fields) { properties.Add(field.Name, field.Schema); if (!field.Optional) required.Add(field.Name); }
        return new() { ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false };
    }
    private static JsonObject Str(int max, int min = 1) => new() { ["type"] = "string", ["minLength"] = min, ["maxLength"] = max };
    private static JsonObject Int(long min, long max = long.MaxValue) => new() { ["type"] = "integer", ["minimum"] = min, ["maximum"] = max };
    private static JsonObject Const(string value) => new() { ["type"] = "string", ["enum"] = new JsonArray(value) };
    private static JsonObject WithOptional(this JsonObject node, string name, string? value) { if (value is not null) node[name] = value; return node; }
    private static JsonNode Node(JsonElement value) => JsonNode.Parse(value.GetRawText())!;
    private static JsonElement Wire(JsonNode node) => JsonSerializer.SerializeToElement(node);
    private static string Known(string operation) => operation is Browse or Read or Create ? operation : throw Invalid();
    private static void Fields(JsonElement value, string[] required, string[] optional)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = value.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || required.Except(names, StringComparer.Ordinal).Any() ||
            names.Except(required.Concat(optional), StringComparer.Ordinal).Any()) throw Invalid();
    }
    private static long Integer(JsonElement value, long min, long max) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number >= min && number <= max ? number : throw Invalid();
    private static string Text(JsonElement value, int max, bool nonblank = true)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        var text = value.GetString()!;
        if (text.Length > max || text.Contains('\0') || nonblank && string.IsNullOrWhiteSpace(text)) throw Invalid();
        _ = new UTF8Encoding(false, true).GetByteCount(text);
        return text;
    }
    private static ArgumentException Invalid() => new("The Planning domain data is invalid or unusable.");
}

public sealed record PlanningInputV1(string Operation, JsonElement HostArguments,
    CerebralTaskCoordinate? Task = null, JsonElement? GoalSelection = null);
