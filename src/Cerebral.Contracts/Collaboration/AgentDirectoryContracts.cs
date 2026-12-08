using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cerebral.Contracts.Collaboration;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentDirectoryLocation(string Kind, string HostLabel, string PathStyle, string Value);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentDirectoryReference(string Kind, string Label)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ProjectId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RootId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ContextId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AgentDirectoryLocation? Location { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentDirectoryPublicMetadata(IReadOnlyList<string> Keywords, IReadOnlyList<string> ProjectTerms,
    IReadOnlyList<AgentDirectoryReference> References);
[JsonConverter(typeof(AgentDirectoryContract.RequestConverter))]
public sealed record AgentDirectoryRequest(string? AgentId = null, string? Query = null, int Limit = 8,
    string? AfterAgentId = null, long? OwnershipRevision = null, string? SnapshotToken = null);
public sealed record AgentDirectoryPublication(string RequestId, string MainConversationId, string ContextId,
    string? ProjectId, long ExpectedOwnershipRevision, AgentDirectoryPublicMetadata Metadata);
public sealed record AgentDirectoryPublicationReceipt(string RequestId, string MainConversationId, string ContextId,
    string? ProjectId, long ExpectedOwnershipRevision, long CommittedOwnershipRevision, DateTimeOffset PublishedAtUtc);
public sealed record AgentDirectoryEntry(string AgentId, string Name, string Role, string Purpose,
    bool PurposeTruncated, string BriefSource, string Status, string Lifetime, bool Retired,
    bool PublicMetadataDeclared, bool LocationDeclared);
public sealed record AgentDirectoryProfileBrief(string ProfileId, int Revision, string Name, string Purpose,
    bool PurposeTruncated);
public sealed record AgentDirectoryDetail(AgentDirectoryEntry Entry, AgentDirectoryProfileBrief? Profile,
    string ConversationId, string? RunId, long? RunRevision, CerebralTaskCoordinate? FullTask, string? AttemptId,
    AgentDirectoryPublicMetadata PublicMetadata);
public sealed record AgentDirectoryRead(int SchemaVersion, string MainConversationId, string? ProjectId,
    long OwnershipRevision, string SnapshotToken, DateTimeOffset ObservedAtUtc, string Disposition,
    int Limit, IReadOnlyList<AgentDirectoryEntry> Items, AgentDirectoryDetail? Detail,
    string? NextAfterAgentId, bool HasMore, bool ScopeComplete, bool HistoryIncluded)
{
    public string Semantics => "Current owned contexts in this Main/project only; scopeComplete covers the selected query, not the delegate helper catalog or historical/global roster. Status is observed, not capacity or permission. Locations are human-owner-published, unverified reference data; no access or filesystem identity is established.";
}

/// <summary>Closed passive directory wire and public metadata encoding. No path is resolved or opened.</summary>
public static class AgentDirectoryContract
{
    public const string CommandId = "cerebral.host:agent-directory";
    public const int Version = 1, MaximumMembers = 64, MaximumMetadataBytes = 4096,
        MaximumAggregateBytes = 256 * 1024, MaximumResponseBytes = 16 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public static JsonSerializerOptions Json { get; } = CreateJson();
    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
    public static AgentDirectoryPublicMetadata Empty => new([], [], []);
    public static JsonElement RequestSchema => Element(JsonDocument.Parse("""
        {"oneOf":[{"type":"object","properties":{"agentId":{"type":"string","minLength":1,"maxLength":128}},"required":["agentId"],"additionalProperties":false},{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":128},"limit":{"type":"integer","minimum":1,"maximum":16},"afterAgentId":{"type":"string","minLength":1,"maxLength":128},"ownershipRevision":{"type":"integer","minimum":0},"snapshotToken":{"type":"string","minLength":64,"maxLength":64}},"additionalProperties":false}]}
        """).RootElement);

    public static JsonElement PublicationSchema => Element(new
    {
        type = "object",
        properties = new
        {
            requestId = new { type = "string", minLength = 85, maxLength = 85 },
            mainConversationId = new { type = "string", minLength = 1, maxLength = 128 },
            contextId = new { type = "string", minLength = 1, maxLength = 128 },
            projectId = JsonDocument.Parse("""{"oneOf":[{"type":"string","minLength":1,"maxLength":128},{"type":"null"}]}""").RootElement.Clone(),
            expectedOwnershipRevision = new { type = "integer", minimum = 0 },
            metadata = MetadataSchema
        },
        required = new[] { "requestId", "mainConversationId", "contextId", "projectId", "expectedOwnershipRevision", "metadata" },
        additionalProperties = false
    });
    private static JsonElement MetadataSchema => JsonDocument.Parse("""
        {"type":"object","properties":{"keywords":{"type":"array","maxItems":16,"items":{"type":"string","minLength":1,"maxLength":64}},"projectTerms":{"type":"array","maxItems":16,"items":{"type":"string","minLength":1,"maxLength":64}},"references":{"type":"array","maxItems":8,"items":{"oneOf":[{"type":"object","properties":{"kind":{"enum":["project"]},"label":{"type":"string","minLength":1,"maxLength":128},"projectId":{"type":"string","minLength":1,"maxLength":128}},"required":["kind","label","projectId"],"additionalProperties":false},{"type":"object","properties":{"kind":{"enum":["context"]},"label":{"type":"string","minLength":1,"maxLength":128},"contextId":{"type":"string","minLength":1,"maxLength":128}},"required":["kind","label","contextId"],"additionalProperties":false},{"type":"object","properties":{"kind":{"enum":["root"]},"label":{"type":"string","minLength":1,"maxLength":128},"projectId":{"type":"string","minLength":1,"maxLength":128},"rootId":{"type":"string","minLength":1,"maxLength":128},"location":{"type":"object","properties":{"kind":{"enum":["folderPath"]},"hostLabel":{"type":"string","minLength":1,"maxLength":64},"pathStyle":{"enum":["windows-drive-absolute","posix-absolute"]},"value":{"type":"string","minLength":1,"maxLength":1024}},"required":["kind","hostLabel","pathStyle","value"],"additionalProperties":false}},"required":["kind","label","projectId","rootId"],"additionalProperties":false}]}}},"required":["keywords","projectTerms","references"],"additionalProperties":false}
        """).RootElement.Clone();

    // Nested bodies are additionally parsed with the closed raw contract after transport.
    private static JsonElement ResponseHeaderSchema => Element(JsonDocument.Parse("""
        {"type":"object","properties":{"schemaVersion":{"type":"integer","enum":[1]},"mainConversationId":{"type":"string"},"projectId":{"oneOf":[{"type":"string"},{"type":"null"}]},"ownershipRevision":{"type":"integer","minimum":0},"snapshotToken":{"type":"string","minLength":64,"maxLength":64},"observedAtUtc":{"type":"string"},"disposition":{"enum":["page","detail","stale"]},"limit":{"type":"integer","minimum":1,"maximum":16},"items":{"type":"array","maxItems":16},"detail":{"oneOf":[{"type":"object"},{"type":"null"}]},"nextAfterAgentId":{"oneOf":[{"type":"string"},{"type":"null"}]},"hasMore":{"type":"boolean"},"scopeComplete":{"type":"boolean"},"historyIncluded":{"type":"boolean","enum":[false]},"semantics":{"type":"string"}},"required":["schemaVersion","mainConversationId","projectId","ownershipRevision","snapshotToken","observedAtUtc","disposition","limit","items","detail","nextAfterAgentId","hasMore","scopeComplete","historyIncluded","semantics"],"additionalProperties":false}
        """).RootElement);
    public static JsonElement ResponseSchema
    {
        get
        {
            var entry = JsonNode.Parse("""
                {"type":"object","properties":{"agentId":{"type":"string","minLength":1,"maxLength":128},"name":{"type":"string","minLength":1,"maxLength":128},"role":{"enum":["worker","coordinator"]},"purpose":{"type":"string","maxLength":256},"purposeTruncated":{"type":"boolean"},"briefSource":{"enum":["accepted","unavailable"]},"status":{"type":"string","minLength":1,"maxLength":64},"lifetime":{"enum":["persistent","oneOff"]},"retired":{"type":"boolean"},"publicMetadataDeclared":{"type":"boolean"},"locationDeclared":{"type":"boolean"}},"required":["agentId","name","role","purpose","purposeTruncated","briefSource","status","lifetime","retired","publicMetadataDeclared","locationDeclared"],"additionalProperties":false}
                """)!;
            var detail = JsonNode.Parse("""
                {"type":"object","properties":{"entry":{},"profile":{"oneOf":[{"type":"object","properties":{"profileId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","minimum":0},"name":{"type":"string","minLength":1,"maxLength":128},"purpose":{"type":"string","maxLength":1024},"purposeTruncated":{"type":"boolean"}},"required":["profileId","revision","name","purpose","purposeTruncated"],"additionalProperties":false},{"type":"null"}]},"conversationId":{"type":"string","minLength":1,"maxLength":128},"runId":{"oneOf":[{"type":"string","minLength":1,"maxLength":128},{"type":"null"}]},"runRevision":{"oneOf":[{"type":"integer","minimum":1},{"type":"null"}]},"fullTask":{"oneOf":[{"type":"object","properties":{"namespace":{"type":"string","minLength":1,"maxLength":256},"recordType":{"enum":["task"]},"recordId":{"type":"string","minLength":1,"maxLength":128},"revision":{"type":"integer","minimum":1}},"required":["namespace","recordType","recordId","revision"],"additionalProperties":false},{"type":"null"}]},"attemptId":{"oneOf":[{"type":"string","minLength":1,"maxLength":128},{"type":"null"}]},"publicMetadata":{}},"required":["entry","profile","conversationId","runId","runRevision","fullTask","attemptId","publicMetadata"],"additionalProperties":false}
                """)!;
            detail["properties"]!["entry"] = entry.DeepClone();
            detail["properties"]!["publicMetadata"] = JsonNode.Parse(MetadataSchema.GetRawText());
            var root = JsonNode.Parse(ResponseHeaderSchema.GetRawText())!;
            root["properties"]!["items"]!["items"] = entry;
            root["properties"]!["detail"]!["oneOf"]![0] = detail;
            return Element(root);
        }
    }
    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    public static void Id(string value)
    {
        Text(value, 128);
        if (value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
            throw new ArgumentException("Directory IDs require bounded ASCII letters, digits, dots, hyphens or underscores.");
    }
    public static void Text(string value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(char.IsControl))
            throw new ArgumentException("A bounded public text value is required.");
        _ = Utf8.GetByteCount(value); // Reject unpaired surrogates, never repair them.
    }
    // The typed request emits the same mutually exclusive closed wire as raw callers.
    public sealed class RequestConverter : JsonConverter<AgentDirectoryRequest>
    {
        public override AgentDirectoryRequest Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return ParseRequest(document.RootElement);
        }
        public override void Write(Utf8JsonWriter writer, AgentDirectoryRequest value, JsonSerializerOptions options)
        {
            if (value.AgentId is not null && (value.Query is not null || value.AfterAgentId is not null ||
                value.OwnershipRevision is not null || value.SnapshotToken is not null || value.Limit != 8))
                throw new ArgumentException("Detail and paged list fields are mutually exclusive.");
            writer.WriteStartObject();
            if (value.AgentId is not null) writer.WriteString("agentId", value.AgentId);
            else
            {
                if (value.Query is not null) writer.WriteString("query", value.Query);
                writer.WriteNumber("limit", value.Limit);
                if (value.AfterAgentId is not null) writer.WriteString("afterAgentId", value.AfterAgentId);
                if (value.OwnershipRevision is { } revision) writer.WriteNumber("ownershipRevision", revision);
                if (value.SnapshotToken is not null) writer.WriteString("snapshotToken", value.SnapshotToken);
            }
            writer.WriteEndObject();
        }
    }
    private static long Integer(JsonElement value, long minimum, long maximum)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) ||
            value.GetRawText().Any(c => c is not (>= '0' and <= '9')) || number < minimum || number > maximum)
            throw new ArgumentException("A bounded literal integer is required.");
        return number;
    }
    public static void Fields(JsonElement value, string[] required, string[] optional)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("A closed object is required.");
        var names = value.EnumerateObject().Select(x => x.Name).ToArray();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
            names.Any(x => !required.Contains(x, StringComparer.Ordinal) && !optional.Contains(x, StringComparer.Ordinal)) ||
            required.Any(x => !names.Contains(x, StringComparer.Ordinal)))
            throw new ArgumentException("Directory fields are closed, case sensitive and unique.");
    }
    private static string String(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw new ArgumentException("A literal string is required.");
    private static string? Optional(JsonElement value, string name) => value.TryGetProperty(name, out var item) ? String(item) : null;
    public static AgentDirectoryRequest ParseRequest(JsonElement value)
    {
        if (Utf8.GetByteCount(value.GetRawText()) > 4096) throw new ArgumentException("Directory request too large.");
        if (value.TryGetProperty("agentId", out var agent))
        { Fields(value, ["agentId"], []); var id = String(agent); Id(id); return new(AgentId: id); }
        Fields(value, [], ["query", "limit", "afterAgentId", "ownershipRevision", "snapshotToken"]);
        var request = new AgentDirectoryRequest(Query: Optional(value, "query"),
            Limit: value.TryGetProperty("limit", out var limit) ? (int)Integer(limit, 1, 16) : 8,
            AfterAgentId: Optional(value, "afterAgentId"),
            OwnershipRevision: value.TryGetProperty("ownershipRevision", out var revision) ? Integer(revision, 0, long.MaxValue) : null,
            SnapshotToken: Optional(value, "snapshotToken"));
        if (request.Query is { } query)
        { Text(query, 128); if (query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 8) throw new ArgumentException("At most eight search terms."); }
        if (request.AfterAgentId is { } after) Id(after);
        if ((request.AfterAgentId is null) != (request.OwnershipRevision is null) ||
            (request.AfterAgentId is null) != (request.SnapshotToken is null))
            throw new ArgumentException("Continuation requires the exact revision and snapshot token.");
        if (request.SnapshotToken is { } hash) Hash(hash);
        return request;
    }
    public static AgentDirectoryPublication ParsePublication(JsonElement value)
    {
        if (Utf8.GetByteCount(value.GetRawText()) > 8192) throw new ArgumentException("Publication request too large.");
        Fields(value, ["requestId", "mainConversationId", "contextId", "projectId", "expectedOwnershipRevision", "metadata"], []);
        var result = new AgentDirectoryPublication(String(value.GetProperty("requestId")),
            String(value.GetProperty("mainConversationId")), String(value.GetProperty("contextId")),
            value.GetProperty("projectId").ValueKind == JsonValueKind.Null ? null : String(value.GetProperty("projectId")),
            Integer(value.GetProperty("expectedOwnershipRevision"), 0, long.MaxValue - 1), ParseMetadata(value.GetProperty("metadata")));
        Id(result.RequestId); Id(result.MainConversationId); Id(result.ContextId);
        if (result.ProjectId is { } project) Id(project);
        if (result.RequestId != PublicationIdentity(result.MainConversationId, result.ContextId, result.ProjectId,
                result.ExpectedOwnershipRevision, result.Metadata).RequestId)
            throw new ArgumentException("The publication ID does not match its complete original input.");
        return result;
    }
    public static AgentDirectoryPublicMetadata ParseMetadata(JsonElement value)
    {
        Fields(value, ["keywords", "projectTerms", "references"], []);
        string[] Terms(string name)
        {
            var array = value.GetProperty(name);
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 16) throw new ArgumentException("At most sixteen public terms.");
            var items = array.EnumerateArray().Select(String).ToArray();
            foreach (var item in items) Text(item, 64);
            if (items.Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length) throw new ArgumentException("Duplicate public term.");
            return items;
        }
        var keywords = Terms("keywords"); var projectTerms = Terms("projectTerms");
        var refs = value.GetProperty("references");
        if (refs.ValueKind != JsonValueKind.Array || refs.GetArrayLength() > 8) throw new ArgumentException("At most eight public references.");
        var references = new List<AgentDirectoryReference>();
        foreach (var reference in refs.EnumerateArray())
        {
            var kind = String(reference.GetProperty("kind"));
            Fields(reference, kind switch
            {
                "project" => ["kind", "label", "projectId"], "root" => ["kind", "label", "projectId", "rootId"],
                "context" => ["kind", "label", "contextId"], _ => throw new ArgumentException("Unknown public reference kind.")
            }, kind == "root" ? ["location"] : []);
            var item = new AgentDirectoryReference(kind, String(reference.GetProperty("label")))
            {
                ProjectId = Optional(reference, "projectId"), RootId = Optional(reference, "rootId"),
                ContextId = Optional(reference, "contextId"),
                Location = reference.TryGetProperty("location", out var loc) ? ParseLocation(loc) : null
            };
            Text(item.Label, 128);
            foreach (var id in new[] { item.ProjectId, item.RootId, item.ContextId }.OfType<string>()) Id(id);
            references.Add(item);
        }
        if (references.Select(x => x.Kind + ":" + (x.ContextId ?? x.ProjectId + ":" + x.RootId))
            .Distinct(StringComparer.Ordinal).Count() != references.Count) throw new ArgumentException("Duplicate public reference.");
        var metadata = new AgentDirectoryPublicMetadata(keywords, projectTerms, references);
        if (Utf8.GetByteCount(CanonicalMetadata(metadata)) > MaximumMetadataBytes) throw new ArgumentException("Public metadata exceeds 4 KiB.");
        return metadata;
    }
    private static AgentDirectoryLocation ParseLocation(JsonElement value)
    {
        Fields(value, ["kind", "hostLabel", "pathStyle", "value"], []);
        var result = new AgentDirectoryLocation(String(value.GetProperty("kind")), String(value.GetProperty("hostLabel")),
            String(value.GetProperty("pathStyle")), String(value.GetProperty("value")));
        Text(result.HostLabel, 64); Text(result.Value, 1024);
        if (result.Kind != "folderPath" || Utf8.GetByteCount(result.Value) > 1024) throw new ArgumentException("A bounded declared folder path is required.");
        var path = result.Value;
        string rest;
        char separator;
        if (result.PathStyle == "windows-drive-absolute")
        {
            if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path[2..].Any(c => c is ':' or '/' or '<' or '>' or '"' or '|' or '?' or '*'))
                throw new ArgumentException("Use a literal drive-absolute path without alternate streams or mixed separators.");
            rest = path[3..]; separator = '\\';
        }
        else if (result.PathStyle == "posix-absolute")
        {
            if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\'))
                throw new ArgumentException("Use a literal single-root POSIX path.");
            rest = path[1..]; separator = '/';
        }
        else throw new ArgumentException("Unknown declared path style.");
        if (rest.Length > 0 && rest.Split(separator).Any(part => part.Length == 0 || part is "." or ".." ||
            result.PathStyle == "windows-drive-absolute" && (part.EndsWith('.') || part.EndsWith(' '))))
            throw new ArgumentException("Empty, relative or ambiguous path segments are not public coordinates.");
        return result;
    }
    public sealed record PublicationEncoding(string RequestId, string CanonicalMetadata);
    public static PublicationEncoding PublicationIdentity(string mainConversationId, string contextId, string? projectId,
        long expectedOwnershipRevision, AgentDirectoryPublicMetadata metadata)
    {
        Id(mainConversationId); Id(contextId); if (projectId is not null) Id(projectId);
        if (expectedOwnershipRevision < 0 || expectedOwnershipRevision == long.MaxValue) throw new ArgumentException("Invalid publication revision.");
        // Validate typed callers too; canonical bytes are always derived, never supplied as authority.
        ArgumentNullException.ThrowIfNull(metadata);
        foreach (var term in metadata.Keywords.Concat(metadata.ProjectTerms)) Text(term, 64);
        foreach (var reference in metadata.References)
        {
            Text(reference.Kind, 16); Text(reference.Label, 128);
            foreach (var id in new[] { reference.ProjectId, reference.RootId, reference.ContextId }.OfType<string>()) Id(id);
            if (reference.Location is { } location)
            { Text(location.Kind, 16); Text(location.HostLabel, 64); Text(location.PathStyle, 32); Text(location.Value, 1024); }
        }
        metadata = ParseMetadata(Element(metadata));
        var canonical = CanonicalMetadata(metadata);
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject(); writer.WriteString("schema", "cerebral.agent-directory.publish/1");
            writer.WriteString("mainConversationId", mainConversationId); writer.WriteString("contextId", contextId);
            writer.WriteString("projectId", projectId); writer.WriteNumber("expectedOwnershipRevision", expectedOwnershipRevision);
            writer.WritePropertyName("metadata"); writer.WriteRawValue(canonical); writer.WriteEndObject();
        }
        return new("directory.publish.v1." + Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant(), canonical);
    }
    public static string CanonicalMetadata(AgentDirectoryPublicMetadata metadata)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("keywords"); writer.WriteStartArray(); foreach (var term in metadata.Keywords) writer.WriteStringValue(term); writer.WriteEndArray();
            writer.WritePropertyName("projectTerms"); writer.WriteStartArray(); foreach (var term in metadata.ProjectTerms) writer.WriteStringValue(term); writer.WriteEndArray();
            writer.WritePropertyName("references"); writer.WriteStartArray();
            foreach (var item in metadata.References)
            {
                writer.WriteStartObject(); writer.WriteString("kind", item.Kind); writer.WriteString("label", item.Label);
                if (item.ProjectId is not null) writer.WriteString("projectId", item.ProjectId);
                if (item.RootId is not null) writer.WriteString("rootId", item.RootId);
                if (item.ContextId is not null) writer.WriteString("contextId", item.ContextId);
                if (item.Location is { } location)
                {
                    writer.WritePropertyName("location"); writer.WriteStartObject(); writer.WriteString("kind", location.Kind);
                    writer.WriteString("hostLabel", location.HostLabel); writer.WriteString("pathStyle", location.PathStyle);
                    writer.WriteString("value", location.Value); writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray(); writer.WriteEndObject();
        }
        return Utf8.GetString(bytes.ToArray());
    }
    public static AgentDirectoryPublicMetadata SavedMetadata(string? value)
    {
        if (value is null) return Empty;
        if (Utf8.GetByteCount(value) > MaximumMetadataBytes) throw new ArgumentException("Saved public metadata exceeds 4 KiB.");
        using var document = JsonDocument.Parse(value);
        return ParseMetadata(document.RootElement);
    }
    public static void Hash(string value)
    {
        if (value.Length != 64 || value.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
            throw new ArgumentException("A lowercase SHA256 token is required.");
    }
    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = value.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length) throw new ArgumentException("Duplicate directory output field.");
            foreach (var field in value.EnumerateObject()) Unique(field.Value);
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Unique(item);
    }
    public static AgentDirectoryRead ParseRead(JsonElement value)
    {
        if (Utf8.GetByteCount(value.GetRawText()) > MaximumResponseBytes) throw new ArgumentException("Directory response exceeds 16 KiB.");
        Fields(value, ["schemaVersion", "mainConversationId", "projectId", "ownershipRevision", "snapshotToken", "observedAtUtc",
            "disposition", "limit", "items", "detail", "nextAfterAgentId", "hasMore", "scopeComplete", "historyIncluded", "semantics"], []);
        Unique(value);
        // Require primitive presence before DTO conversion so omissions never become zero/false.
        foreach (var entry in value.GetProperty("items").EnumerateArray().Concat(
            value.GetProperty("detail").ValueKind == JsonValueKind.Object ? [value.GetProperty("detail").GetProperty("entry")] : []))
            Fields(entry, ["agentId", "name", "role", "purpose", "purposeTruncated", "briefSource", "status", "lifetime", "retired", "publicMetadataDeclared", "locationDeclared"], []);
        var read = value.Deserialize<AgentDirectoryRead>(Json) ?? throw new ArgumentException("No directory response.");
        Id(read.MainConversationId); if (read.ProjectId is not null) Id(read.ProjectId); Hash(read.SnapshotToken);
        if (read.SchemaVersion != 1 || read.OwnershipRevision < 0 || read.ObservedAtUtc.Offset != TimeSpan.Zero ||
            read.Limit is < 1 or > 16 || read.HistoryIncluded || read.Items.Count > read.Limit ||
            read.HasMore != (read.NextAfterAgentId is not null) || read.ScopeComplete != (!read.HasMore && read.Disposition != "stale") ||
            read.Items.Select(x => x.AgentId).Distinct(StringComparer.Ordinal).Count() != read.Items.Count ||
            !read.Items.Select(x => x.AgentId).SequenceEqual(read.Items.Select(x => x.AgentId).Order(StringComparer.Ordinal)) ||
            read.Disposition is not ("page" or "detail" or "stale") ||
            read.Disposition == "page" && read.Detail is not null ||
            read.Disposition == "detail" && (read.Detail is null || read.Items.Count != 0 || read.HasMore) ||
            read.Disposition == "stale" && (read.Items.Count != 0 || read.Detail is not null || read.HasMore))
            throw new ArgumentException("Invalid directory page shape.");
        if (read.NextAfterAgentId is { } next && (read.Items.Count == 0 || read.Items[^1].AgentId != next)) throw new ArgumentException("Invalid directory cursor.");
        foreach (var item in read.Items.Concat(read.Detail is { } detail ? [detail.Entry] : []))
        {
            Id(item.AgentId); Text(item.Name, 128);
            if (item.Role is not ("worker" or "coordinator") || item.Lifetime is not ("oneOff" or "persistent") ||
                item.Status.Length is < 1 or > 64 || item.Purpose.Length > 256 || item.BriefSource is not ("accepted" or "unavailable")) throw new ArgumentException("Invalid directory entry.");
        }
        if (value.GetProperty("semantics").GetString() != read.Semantics)
            throw new ArgumentException("Directory semantics changed.");
        if (read.Detail is { } selected)
        {
            var raw = value.GetProperty("detail");
            Fields(raw, ["entry", "profile", "conversationId", "runId", "runRevision", "fullTask", "attemptId", "publicMetadata"], []);
            Id(selected.ConversationId);
            if (selected.RunId is not null) Id(selected.RunId);
            if (selected.AttemptId is not null) Id(selected.AttemptId);
            if ((selected.RunId is null) != (selected.RunRevision is null) || selected.RunRevision is < 1)
                throw new ArgumentException("Directory run reference is incomplete.");
            if (selected.Profile is { } profile)
            {
                Fields(raw.GetProperty("profile"), ["profileId", "revision", "name", "purpose", "purposeTruncated"], []);
                _ = Integer(raw.GetProperty("profile").GetProperty("revision"), 0, int.MaxValue);
                Id(profile.ProfileId); Text(profile.Name, 128);
                if (profile.Purpose.Length > 1024 || selected.Entry.BriefSource != "accepted")
                    throw new ArgumentException("Invalid accepted profile brief.");
            }
            else if (selected.Entry.BriefSource != "unavailable") throw new ArgumentException("Missing accepted brief.");
            if (selected.FullTask is { } task)
            {
                Fields(raw.GetProperty("fullTask"), ["namespace", "recordType", "recordId", "revision"], []);
                Text(task.Namespace, 256); Id(task.RecordId);
                _ = Integer(raw.GetProperty("fullTask").GetProperty("revision"), 1, long.MaxValue);
                if (task.RecordType != "task" || selected.AttemptId is null) throw new ArgumentException("Invalid exact task reference.");
            }
            _ = ParseMetadata(raw.GetProperty("publicMetadata"));
            if (selected.PublicMetadata.References.Any(x => x.Kind is "root" or "project" && x.ProjectId != read.ProjectId))
                throw new ArgumentException("Public reference project changed.");
        }
        return read;
    }
}
