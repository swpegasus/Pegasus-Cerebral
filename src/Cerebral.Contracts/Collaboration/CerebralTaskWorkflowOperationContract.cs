using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cerebral.Contracts.Plugins;

namespace Cerebral.Contracts.Collaboration;

/// <summary>A declared projection of the native task command, not its input schema and not a grant.
/// The host reserves execution identities; selected existing record coordinates remain passive data.</summary>
public static class CerebralTaskWorkflowOperationContract
{
    public const string ProviderRuntime = "host", ProviderId = "cerebral.host";
    public const string OperationId = "task-workflow-operation", ContractId = "cerebral.task-workflow-operation";
    public const int Version = 1, DefaultLimit = 8;
    public static JsonElement InputSchema { get; } = BuildInputSchema();
    public static JsonElement OutputSchema { get; } = BuildOutputSchema();
    public static PluginFeatureOperationV1 Operation { get; } = new(OperationId, ContractId, Version,
        PluginFeatureContractV1.ComputeSchemaSha256(InputSchema),
        PluginFeatureContractV1.ComputeSchemaSha256(OutputSchema));
    private static readonly JsonSerializerOptions TypedJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = PluginFeatureContractV1.MaximumDepth
    };

    /// <summary>Additional typed usability proof after output-schema validation. Schema number
    /// bounds alone cannot prove that an Int64 value is exactly representable.</summary>
    public static void ValidateOutput(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            PluginFeatureContractV1.CanonicalBytes(value).Length > PluginFeatureContractV1.MaximumOutputBytes) throw Invalid();
        if (value.TryGetProperty("items", out _))
            _ = value.Deserialize<CerebralTaskPage>(TypedJson) ?? throw Invalid();
        else if (value.TryGetProperty("item", out _))
            _ = value.Deserialize<CerebralTaskRead>(TypedJson) ?? throw Invalid();
        else
            _ = value.Deserialize<CerebralTaskWorkflowReceipt>(TypedJson) ?? throw Invalid();
    }

    public static bool IsTaskWorkflowOperation(PluginFeatureRequirementV1 requirement) =>
        requirement.ProviderRuntime == ProviderRuntime && requirement.ProviderId == ProviderId &&
        requirement.Operation == Operation;

    // These names identify a proposed operation. Only the authenticated durable intent index
    // proves acceptance; predictable names must never be used as a receipt-lookup fallback.
    public static string MainRunId(PluginFeatureProposalV1 proposal) => Identity(proposal, "planning-main-");
    public static string CoordinateRequestId(PluginFeatureProposalV1 proposal) => Identity(proposal, "task-coordinate-");
    public static string DomainRequestId(PluginFeatureProposalV1 proposal) => Identity(proposal, "task-operation-");
    public static string NewTaskId(PluginFeatureProposalV1 proposal) => Identity(proposal, "task-record-");

    private static string Identity(PluginFeatureProposalV1 proposal, string prefix)
    {
        PluginFeatureContractV1.Validate(proposal);
        if (!IsTaskWorkflowOperation(proposal.Requirement)) throw Invalid();
        return prefix + proposal.ProposalSha256;
    }

    public static CerebralTaskWorkflowOperationInput ReadInput(JsonElement value)
    {
        if (PluginFeatureContractV1.CanonicalBytes(value).Length > PluginFeatureContractV1.MaximumArgumentsBytes)
            throw Invalid();
        var action = Text(value, "action", 32);
        switch (action)
        {
            case "list":
                Fields(value, ["action"], ["limit", "afterTaskId"]);
                return new(action, Limit: value.TryGetProperty("limit", out var limit)
                    ? checked((int)Integer(limit, 1, 32)) : DefaultLimit,
                    AfterTaskId: OptionalText(value, "afterTaskId", 128));
            case "read":
                Fields(value, ["action", "task"], []);
                return new(action, Task: ReadCoordinate(value.GetProperty("task")));
            case "create":
                Fields(value, ["action", "title", "definition"], ["content"]);
                var definition = value.GetProperty("definition");
                var kind = Text(definition, "kind", 16);
                if (kind is not ("plan" or "section" or "task")) throw Invalid();
                Fields(definition, kind == "plan" ? ["kind", "acceptanceCriteria"] :
                    ["kind", "acceptanceCriteria", "planTaskId", "parentTaskId"], ["order", "required"]);
                var order = definition.TryGetProperty("order", out var ordered)
                    ? Integer(ordered, long.MinValue, long.MaxValue) : 0;
                var required = !definition.TryGetProperty("required", out var flag) || Boolean(flag);
                return new(action, Title: Text(value, "title", 256),
                    Content: value.TryGetProperty("content", out var content) ? String(content, 24576, false) : "",
                    Definition: new(kind, Text(definition, "acceptanceCriteria", 4096),
                        kind == "plan" ? null : Text(definition, "planTaskId", 128),
                        kind == "plan" ? null : Text(definition, "parentTaskId", 128), order, required));
            default: throw Invalid();
        }
    }

    /// <summary>Expands only reserved fields after genuine Coordinator snapshot admission.
    /// The native command and Cortex backend still validate the real references and all authority.</summary>
    public static CerebralTaskWorkflowRequest Expand(CerebralTaskWorkflowOperationInput input,
        string requestId, string taskNamespace, string projectId, string coordinatorConversationId, string newTaskId)
    {
        foreach (var id in new[] { requestId, projectId, coordinatorConversationId, newTaskId }) ValidateText(id, 128, true);
        ValidateText(taskNamespace, 256, true);
        return input.Action switch
        {
            "list" => new(requestId, "list", Limit: input.Limit, AfterTaskId: input.AfterTaskId),
            "read" when input.Task is { Revision: > 0 } task && task.Namespace == taskNamespace =>
                new(requestId, "read", Task: task),
            "create" when input.Definition is { } definition => new(requestId, "create",
                Task: new(taskNamespace, "task", newTaskId, 0),
                Definition: new(projectId, definition.Kind == "plan" ? newTaskId : definition.PlanTaskId!,
                    coordinatorConversationId, definition.Kind, definition.AcceptanceCriteria,
                    definition.ParentTaskId, definition.Order, definition.Required), Title: input.Title, Content: input.Content),
            _ => throw Invalid()
        };
    }

    private static CerebralTaskCoordinate ReadCoordinate(JsonElement value)
    {
        Fields(value, ["namespace", "recordType", "recordId", "revision"], []);
        if (Text(value, "recordType", 16) != "task") throw Invalid();
        return new(Text(value, "namespace", 256), "task", Text(value, "recordId", 128),
            Integer(value.GetProperty("revision"), 1, long.MaxValue));
    }

    private static void Fields(JsonElement value, string[] required, string[] optional)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = value.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            required.Except(names, StringComparer.Ordinal).Any() ||
            names.Except(required.Concat(optional), StringComparer.Ordinal).Any()) throw Invalid();
    }

    private static string Text(JsonElement value, string name, int maximum) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item)
            ? String(item, maximum, true) : throw Invalid();
    private static string? OptionalText(JsonElement value, string name, int maximum) =>
        value.TryGetProperty(name, out var item) ? String(item, maximum, true) : null;
    private static string String(JsonElement value, int maximum, bool nonblank) =>
        value.ValueKind == JsonValueKind.String ? ValidateText(value.GetString()!, maximum, nonblank) : throw Invalid();
    private static string ValidateText(string value, int maximum, bool nonblank)
    {
        if (value.Length > maximum || value.Contains('\0') || nonblank && string.IsNullOrWhiteSpace(value)) throw Invalid();
        _ = new System.Text.UTF8Encoding(false, true).GetByteCount(value);
        return value;
    }
    private static long Integer(JsonElement value, long minimum, long maximum) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= minimum && number <= maximum
            ? number : throw Invalid();
    private static bool Boolean(JsonElement value) => value.ValueKind switch
        { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Invalid() };
    private static ArgumentException Invalid() => new("The declared task-workflow operation is invalid or unsupported.");

    private static JsonObject Object(params (string Name, JsonNode Schema, bool Optional)[] fields)
    {
        var properties = new JsonObject(); var required = new JsonArray();
        foreach (var field in fields)
        {
            properties.Add(field.Name, field.Schema);
            if (!field.Optional) required.Add(field.Name);
        }
        return new() { ["type"] = "object", ["properties"] = properties,
            ["required"] = required, ["additionalProperties"] = false };
    }
    private static JsonObject TextSchema(int maximum, int minimum = 1) => new()
        { ["type"] = "string", ["minLength"] = minimum, ["maxLength"] = maximum };
    private static JsonObject IntSchema(long minimum, long maximum = long.MaxValue) => new()
        { ["type"] = "integer", ["minimum"] = minimum, ["maximum"] = maximum };
    private static JsonObject BoolSchema() => new() { ["type"] = "boolean" };
    private static JsonObject NullOr(JsonNode schema) => new()
        { ["oneOf"] = new JsonArray(schema, new JsonObject { ["type"] = "null" }) };
    private static JsonObject Const(string value) => new() { ["type"] = "string", ["enum"] = new JsonArray(value) };
    private static JsonObject ArraySchema(JsonNode item, int maximum) => new()
        { ["type"] = "array", ["items"] = item, ["maxItems"] = maximum };
    private static JsonObject CoordinateSchema(string recordType = "task", long revision = 1) => Object(
        ("namespace", TextSchema(256), false), ("recordType", Const(recordType), false),
        ("recordId", TextSchema(128), false), ("revision", IntSchema(revision), false));
    private static JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node);

    private static JsonElement BuildInputSchema()
    {
        JsonObject Definition(string kind) => kind == "plan" ? Object(
            ("kind", Const(kind), false), ("acceptanceCriteria", TextSchema(4096), false),
            ("order", IntSchema(long.MinValue), true), ("required", BoolSchema(), true)) : Object(
            ("kind", Const(kind), false), ("acceptanceCriteria", TextSchema(4096), false),
            ("planTaskId", TextSchema(128), false), ("parentTaskId", TextSchema(128), false),
            ("order", IntSchema(long.MinValue), true), ("required", BoolSchema(), true));
        return Element(new JsonObject { ["oneOf"] = new JsonArray(
            Object(("action", Const("list"), false), ("limit", IntSchema(1, 32), true), ("afterTaskId", TextSchema(128), true)),
            Object(("action", Const("read"), false), ("task", CoordinateSchema(), false)),
            Object(("action", Const("create"), false), ("title", TextSchema(256), false),
                ("content", TextSchema(24576, 0), true), ("definition", new JsonObject
                    { ["oneOf"] = new JsonArray(Definition("plan"), Definition("section"), Definition("task")) }, false))) });
    }

    private static JsonObject EvidenceSchema() => Object(
        ("evidenceId", TextSchema(128), false), ("task", CoordinateSchema(), false),
        ("attemptId", TextSchema(128), false), ("source", TextSchema(256), false),
        ("summary", TextSchema(4096, 0), false), ("availability", TextSchema(128), false),
        ("receiptId", NullOr(TextSchema(256)), false), ("jobId", NullOr(TextSchema(256)), false),
        ("location", NullOr(TextSchema(2048, 0)), false), ("sha256", NullOr(TextSchema(64)), false),
        ("pinned", BoolSchema(), false), ("retainedCopy", CaptureCoordinateSchema(), true));

    private static JsonObject CaptureCoordinateSchema()
    {
        var coordinate = CoordinateSchema("knowledge");
        coordinate["properties"]!["revision"] = new JsonObject { ["type"] = "integer", ["enum"] = new JsonArray(1) };
        return coordinate;
    }

    private static JsonObject ViewSchema() => Object(
        ("task", CoordinateSchema(), false), ("title", TextSchema(512, 0), false),
        ("content", NullOr(TextSchema(24576, 0)), false), ("projectId", TextSchema(128), false),
        ("planTaskId", TextSchema(128), false), ("coordinatorTaskId", TextSchema(128), false),
        ("parentTaskId", NullOr(TextSchema(128)), false),
        ("kind", new JsonObject { ["enum"] = new JsonArray("plan", "section", "task") }, false),
        ("order", IntSchema(long.MinValue), false), ("state", TextSchema(64), false),
        ("attemptId", NullOr(TextSchema(128)), false), ("participantTaskId", NullOr(TextSchema(128)), false),
        ("submittedTask", NullOr(CoordinateSchema()), false), ("acceptanceCriteria", NullOr(TextSchema(4096, 0)), false),
        ("evidence", ArraySchema(EvidenceSchema(), 16), false), ("fullRecordLoaded", BoolSchema(), false),
        ("reviewAccepted", NullOr(BoolSchema()), true), ("reviewNote", NullOr(TextSchema(4096, 0)), true),
        ("required", BoolSchema(), false), ("acceptedDependencySubmissions", NullOr(ArraySchema(CoordinateSchema(), 512)), true));

    private static JsonElement BuildOutputSchema() => Element(new JsonObject { ["oneOf"] = new JsonArray(
        Object(("coordinatorRunId", TextSchema(128), false), ("namespace", TextSchema(256), false),
            ("items", ArraySchema(ViewSchema(), 32), false), ("nextAfterTaskId", NullOr(TextSchema(128)), false),
            ("pageComplete", BoolSchema(), false), ("projectComplete", BoolSchema(), false), ("limit", IntSchema(1, 32), false)),
        Object(("coordinatorRunId", TextSchema(128), false), ("item", ViewSchema(), false),
            ("exactRevisionLoaded", ConstBoolean(true), false)),
        Object(("task", CoordinateSchema(), false), ("state", TextSchema(64), false),
            ("attemptId", NullOr(TextSchema(128)), false), ("submission", NullOr(CoordinateSchema()), false),
            ("accepted", BoolSchema(), false))) });

    private static JsonObject ConstBoolean(bool value) => new() { ["type"] = "boolean", ["enum"] = new JsonArray(JsonValue.Create(value)) };
}

public sealed record CerebralTaskWorkflowOperationDefinition(string Kind, string AcceptanceCriteria,
    string? PlanTaskId, string? ParentTaskId, long Order, bool Required);
public sealed record CerebralTaskWorkflowOperationInput(string Action, CerebralTaskCoordinate? Task = null,
    string? Title = null, string? Content = null, CerebralTaskWorkflowOperationDefinition? Definition = null,
    int Limit = CerebralTaskWorkflowOperationContract.DefaultLimit, string? AfterTaskId = null);
