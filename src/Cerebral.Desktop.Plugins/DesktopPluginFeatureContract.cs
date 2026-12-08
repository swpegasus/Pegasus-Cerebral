using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cerebral.Desktop.Plugins;

/// <summary>
/// Optional future host facet. A proposal is not owner commitment, admission or dispatch.
/// A host must opt in through pre-code capability admission before exposing this facet.
/// No implementation/support is supplied by the SDK. Static action commitment and future
/// CAS replacement of dynamic action snapshots are separate host work, not this interface.
/// </summary>
public interface IDesktopPluginFeatureHostV1
{
    Task<DesktopPluginFeatureReceiptV1> ProposeAsync(DesktopPluginFeatureProposalV1 proposal,
        CancellationToken cancellationToken = default);
    /// <summary>Read-only original-intent lookup. Never dispatches or replays, even if not observed.</summary>
    Task<DesktopPluginFeatureReceiptV1> InspectIntentAsync(DesktopPluginFeatureIntentLookupV1 lookup,
        CancellationToken cancellationToken = default);
    /// <summary>Requests cancellation of this invocation, not the parent/children. Acknowledgment
    /// is not proof of stopping, rollback or cleanup. Retain the original intent after transport loss.</summary>
    Task<DesktopPluginFeatureReceiptV1> RequestCancellationAsync(DesktopPluginFeatureIntentLookupV1 lookup,
        CancellationToken cancellationToken = default);
}

public sealed record DesktopPluginFeatureOperationV1(string Id, string ContractId, int Version,
    string InputSchemaSha256, string OutputSchemaSha256);
public sealed record DesktopPluginFeatureRequirementV1(string Key, string ProviderRuntime, string ProviderId,
    string? ExactVersion, string? MinimumVersion, string? MaximumVersionExclusive, bool Optional,
    DesktopPluginFeatureOperationV1 Operation);
/// <summary>Caller expectations only; the host derives the actual conversation and authority.</summary>
public sealed record DesktopPluginFeatureChatBindingV1(string Generation, string ConversationId);
/// <summary>Retain this exact proposal after transport loss; IntentKey is correlation, not
/// proof of owner action. The host admission digest and backend coordinates are separate.</summary>
public sealed record DesktopPluginFeatureProposalV1(int SchemaVersion, string IntentKey, string ProposalSha256,
    DesktopPluginFeatureChatBindingV1 ExpectedChat, DesktopPluginFeatureRequirementV1 Requirement, JsonElement Arguments);
/// <summary>No backend coordinates are required: the first response containing them may be lost.</summary>
public sealed record DesktopPluginFeatureIntentLookupV1(int SchemaVersion, string IntentKey, string ProposalSha256,
    DesktopPluginFeatureChatBindingV1 ExpectedChat,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? KnownRequestId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? KnownEffectId = null);
public sealed record DesktopPluginFeatureAdmissionV1(string RequestId, string RunId, string? EffectId,
    string AdmissionSha256, string ProviderRuntime, string ProviderId, string ProviderVersion,
    string ProviderGeneration, DesktopPluginFeatureOperationV1 Operation);
/// <summary>The wrapper distinguishes a successful JSON null from absence of a typed result.</summary>
public sealed record DesktopPluginFeatureOutputV1(JsonElement Data, string SchemaSha256,
    bool Complete, bool Validated, bool Truncated);
/// <summary>Only a complete validated untruncated succeeded receipt carries Output. Not-observed
/// and unconfirmed never prove no dispatch; cancellation-requested is not stopped or cleaned up.
/// Future queued-for-safe-point vocabulary does not implement Running/reentrant/idle support.</summary>
public sealed record DesktopPluginFeatureReceiptV1(int SchemaVersion, string IntentKey, string ProposalSha256,
    string Status, string Code, string Summary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DesktopPluginFeatureAdmissionV1? Admission = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DesktopPluginFeatureOutputV1? Output = null)
{
    /// <summary>Original stored operation outcome, not inferred from requested cancellation or
    /// current provider. result-unusable requires original Admission and succeeded here, with no
    /// Output. rejected-before-dispatch confirms no dispatch; no value authorizes replay.</summary>
    /// <remarks>receipt-unavailable and cancellation-requested may carry an already-known
    /// original outcome from the same retained receipt, never inferred from a control request.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalOutcome { get; init; }
}

/// <summary>Standalone value projection of the canonical plugin-feature/1 wire.
/// The receiving host must apply canonical strict validation and actual policy; these
/// encoding helpers neither authorize nor advertise availability. The pure encoder is
/// deliberately mirrored to avoid a Core/Contracts assembly dependency in native plugins;
/// golden wire-conformance fixtures bind its exact bytes to the canonical contract.</summary>
public static class DesktopPluginFeatureContractV1
{
    public const int Version = 1;
    public const string Id = "pegasus.cerebral.plugin-feature";
    public const string RequiredHostFacet = "plugin-feature-invocation/1";
    public const string ProposalDigestDomain = "pegasus.cerebral.plugin-feature.proposal/1\n";
    public const int MaximumWireBytes = 65536, MaximumArgumentsBytes = 32768,
        MaximumOutputBytes = 32768, MaximumSchemaBytes = 16384, MaximumDepth = 16, MaximumNodes = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, MaxDepth = 32 };
    public static JsonElement Serialize<T>(T value) where T : class => JsonSerializer.SerializeToElement(value, Json);
    /// <summary>Exact version-one hash, excluding the digest itself and all host-derived fields.
    /// Object names sort ordinally; numbers normalize without floating-point rounding.</summary>
    public static string ComputeProposalSha256(DesktopPluginFeatureProposalV1 value)
    {
        if (value is null || value.ExpectedChat is null || value.Requirement?.Operation is null ||
            value.Arguments.ValueKind != JsonValueKind.Object) throw Invalid();
        // Bound scalar allocations before building the intermediate projection; the receiving
        // canonical validator still enforces the exact grammar and all cross-field semantics.
        var requirement = value.Requirement; var operation = requirement.Operation;
        string?[] fields = [value.IntentKey, value.ExpectedChat.Generation, value.ExpectedChat.ConversationId,
            requirement.Key, requirement.ProviderRuntime, requirement.ProviderId, operation.Id,
            operation.ContractId, operation.InputSchemaSha256, operation.OutputSchemaSha256];
        if (fields.Any(x => string.IsNullOrEmpty(x) || x.Length > 160) ||
            new[] { requirement.ExactVersion, requirement.MinimumVersion, requirement.MaximumVersionExclusive }
                .Any(x => x is not null && x.Length > 100)) throw Invalid();
        BoundedCanonical(value.Arguments, MaximumArgumentsBytes);
        return Hash(JsonSerializer.SerializeToElement(new
        { value.SchemaVersion, value.IntentKey, value.ExpectedChat, value.Requirement, value.Arguments }, Json), ProposalDigestDomain);
    }
    public static string ComputeSchemaSha256(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) throw Invalid();
        BoundedCanonical(schema, MaximumSchemaBytes);
        return Hash(schema, "pegasus.cerebral.plugin-feature.schema/1\n");
    }
    private static string Hash(JsonElement value, string domain)
    {
        var data = CanonicalBytes(value); var prefix = Utf8.GetBytes(domain);
        var bytes = new byte[checked(prefix.Length + data.Length)];
        prefix.CopyTo(bytes, 0); data.CopyTo(bytes, prefix.Length);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
    public static byte[] CanonicalBytes(JsonElement value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            var nodes = 0;
            WriteCanonical(writer, value, 0, ref nodes);
        }
        if (buffer.Length > MaximumWireBytes) throw Invalid();
        return buffer.ToArray();
    }
    private static void WireBound(JsonElement value)
    {
        var raw = value.GetRawText();
        if (raw.Length > MaximumWireBytes || Utf8.GetByteCount(raw) > MaximumWireBytes) throw Invalid();
        BoundedCanonical(value, MaximumWireBytes);
    }
    private static void BoundedCanonical(JsonElement value, int maximum)
    { if (CanonicalBytes(value).Length > maximum) throw Invalid(); }
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value, int depth, ref int nodes)
    {
        if (depth > MaximumDepth || ++nodes > MaximumNodes) throw Invalid();
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var fields = new List<JsonProperty>();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var field in value.EnumerateObject())
                {
                    if (fields.Count >= MaximumNodes || !names.Add(field.Name) ||
                        Utf8.GetByteCount(field.Name) > MaximumWireBytes) throw Invalid();
                    fields.Add(field);
                }
                writer.WriteStartObject();
                foreach (var field in fields.OrderBy(x => x.Name, StringComparer.Ordinal))
                { writer.WritePropertyName(field.Name); WriteCanonical(writer, field.Value, depth + 1, ref nodes); }
                writer.WriteEndObject(); break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item, depth + 1, ref nodes);
                writer.WriteEndArray(); break;
            case JsonValueKind.String:
                var text = value.GetString()!;
                if (Utf8.GetByteCount(text) > MaximumWireBytes) throw Invalid();
                writer.WriteStringValue(text); break;
            case JsonValueKind.Number: writer.WriteRawValue(CanonicalNumber(value.GetRawText())); break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
            default: throw Invalid();
        }
        // Check the retained buffer while writing, not only after an arbitrarily large tree.
        if (writer.BytesCommitted + writer.BytesPending > MaximumWireBytes) throw Invalid();
    }
    private static string CanonicalNumber(string raw)
    {
        if (raw.Length > 128) throw Invalid();
        var negative = raw[0] == '-'; var body = negative ? raw[1..] : raw;
        var e = body.IndexOfAny(['e', 'E']); var exponent = 0;
        if (e >= 0)
        {
            if (!int.TryParse(body[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) ||
                exponent is < -10000 or > 10000) throw Invalid();
            body = body[..e];
        }
        var dot = body.IndexOf('.');
        if (dot >= 0) { exponent -= body.Length - dot - 1; body = body.Remove(dot, 1); }
        body = body.TrimStart('0');
        if (body.Length == 0) return "0";
        var trimmed = body.TrimEnd('0'); exponent += body.Length - trimmed.Length;
        return (negative ? "-" : "") + trimmed + (exponent == 0 ? "" : "e" + exponent.ToString(CultureInfo.InvariantCulture));
    }
    private static InvalidDataException Invalid() => new("Invalid or out-of-bound feature contract data.");

    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
    {
        "unsupported", "unavailable", "unadmitted", "busy", "not-observed", "unconfirmed",
        "queued-for-dispatch", "queued-for-safe-point", "prepared", "dispatched", "succeeded",
        "failed", "rejected", "cancelled", "unknown", "cancellation-requested", "receipt-unavailable", "result-unusable"
    };

    // Schemas describe structure; digest/range/state relationships are enforced by Read/Validate.
    public static JsonElement ProposalSchema => Schema("proposal");
    public static JsonElement IntentLookupSchema => Schema("lookup");
    public static JsonElement ReceiptSchema => Schema("receipt");
    private static JsonElement Schema(string kind)
    {
        JsonNode Text(int maximum) => new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = maximum };
        JsonNode Nullable(JsonNode node) => new JsonObject { ["oneOf"] = new JsonArray(node, new JsonObject { ["type"] = "null" }) };
        JsonObject Obj(params (string Name, JsonNode Type, bool Optional)[] fields) => new()
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = new JsonObject(fields.Select(x => KeyValuePair.Create<string, JsonNode?>(x.Name, x.Type))),
            ["required"] = new JsonArray(fields.Where(x => !x.Optional).Select(x => (JsonNode?)JsonValue.Create(x.Name)).ToArray())
        };
        JsonNode DigestSchema() => new JsonObject { ["type"] = "string", ["minLength"] = 64, ["maxLength"] = 64 };
        JsonNode RuntimeSchema() => new JsonObject { ["enum"] = new JsonArray("desktop", "service", "host") };
        JsonNode Operation() => Obj(("id", Text(128), false), ("contractId", Text(128), false),
            ("version", new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 65535 }, false),
            ("inputSchemaSha256", DigestSchema(), false), ("outputSchemaSha256", DigestSchema(), false));
        JsonNode Binding() => Obj(("generation", Text(160), false), ("conversationId", Text(128), false));
        var header = new List<(string, JsonNode, bool)>
        {
            ("schemaVersion", new JsonObject { ["type"] = "integer", ["enum"] = new JsonArray(JsonValue.Create(Version)) }, false),
            ("intentKey", Text(128), false), ("proposalSha256", DigestSchema(), false)
        };
        if (kind == "receipt")
        {
            header.Add(("status", new JsonObject { ["enum"] = new JsonArray(States.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) }, false));
            header.Add(("code", Text(100), false)); header.Add(("summary", new JsonObject { ["type"] = "string", ["maxLength"] = 512 }, false));
            header.Add(("originalOutcome", new JsonObject { ["type"] = "string",
                ["enum"] = new JsonArray("succeeded", "failed", "cancelled", "unknown", "rejected-before-dispatch") }, true));
            header.Add(("admission", Obj(("requestId", Text(160), false), ("runId", Text(160), false),
                ("effectId", Nullable(Text(160)), false), ("admissionSha256", DigestSchema(), false),
                ("providerRuntime", RuntimeSchema(), false), ("providerId", Text(100), false),
                ("providerVersion", Text(100), false), ("providerGeneration", Text(160), false), ("operation", Operation(), false)), true));
            header.Add(("output", Obj(("data", new JsonObject(), false), ("schemaSha256", DigestSchema(), false),
                ("complete", new JsonObject { ["type"] = "boolean", ["enum"] = new JsonArray(JsonValue.Create(true)) }, false),
                ("validated", new JsonObject { ["type"] = "boolean", ["enum"] = new JsonArray(JsonValue.Create(true)) }, false),
                ("truncated", new JsonObject { ["type"] = "boolean", ["enum"] = new JsonArray(JsonValue.Create(false)) }, false)), true));
        }
        else
        {
            header.Add(("expectedChat", Binding(), false));
            if (kind == "lookup")
            { header.Add(("knownRequestId", Text(160), true)); header.Add(("knownEffectId", Text(160), true)); }
            else
            {
                header.Add(("requirement", Obj(("key", Text(100), false), ("providerRuntime", RuntimeSchema(), false),
                    ("providerId", Text(100), false), ("exactVersion", Nullable(Text(100)), false),
                    ("minimumVersion", Nullable(Text(100)), false), ("maximumVersionExclusive", Nullable(Text(100)), false),
                    ("optional", new JsonObject { ["type"] = "boolean" }, false), ("operation", Operation(), false)), false));
                header.Add(("arguments", new JsonObject { ["type"] = "object" }, false));
            }
        }
        return JsonSerializer.SerializeToElement(Obj(header.ToArray()));
    }
}
