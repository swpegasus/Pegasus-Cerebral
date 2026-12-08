using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Cerebral.Contracts.Plugins;

public sealed record PluginFeatureOperationV1(string Id, string ContractId, int Version,
    string InputSchemaSha256, string OutputSchemaSha256);
public sealed record PluginFeatureRequirementV1(string Key, string ProviderRuntime, string ProviderId,
    string? ExactVersion, string? MinimumVersion, string? MaximumVersionExclusive, bool Optional,
    PluginFeatureOperationV1 Operation);
/// <summary>Caller expectations only; the host derives the actual conversation and authority.</summary>
public sealed record PluginFeatureChatBindingV1(string Generation, string ConversationId);
/// <summary>Keep this exact proposal after transport loss. IntentKey is correlation, not owner
/// intent proof; ProposalSha256 excludes backend coordinates and the separate AdmissionSha256.</summary>
public sealed record PluginFeatureProposalV1(int SchemaVersion, string IntentKey, string ProposalSha256,
    PluginFeatureChatBindingV1 ExpectedChat, PluginFeatureRequirementV1 Requirement, JsonElement Arguments);
/// <summary>No backend coordinates are required: the first response containing them may be lost.</summary>
public sealed record PluginFeatureIntentLookupV1(int SchemaVersion, string IntentKey, string ProposalSha256,
    PluginFeatureChatBindingV1 ExpectedChat,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? KnownRequestId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? KnownEffectId = null);
public sealed record PluginFeatureAdmissionV1(string RequestId, string RunId, string? EffectId,
    string AdmissionSha256, string ProviderRuntime, string ProviderId, string ProviderVersion,
    string ProviderGeneration, PluginFeatureOperationV1 Operation);
/// <summary>The wrapper distinguishes a successful JSON null from absence of a typed result.</summary>
public sealed record PluginFeatureOutputV1(JsonElement Data, string SchemaSha256,
    bool Complete, bool Validated, bool Truncated);
/// <summary>Host-authored safe code/summary, never raw exception bodies, paths or argument echoes.
/// Not-observed/unconfirmed do not prove no dispatch. Queued-for-safe-point is reserved vocabulary,
/// not a promise that this SDK or the first Waiting-only foundation implements such a queue.</summary>
public sealed record PluginFeatureReceiptV1(int SchemaVersion, string IntentKey, string ProposalSha256,
    string Status, string Code, string Summary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PluginFeatureAdmissionV1? Admission = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PluginFeatureOutputV1? Output = null)
{
    /// <summary>Original stored operation outcome, independent of typed-data usability. Required
    /// for result-unusable, which exclusively means confirmed success with unusable data. Never
    /// infer from a cancel request, code, summary or replacement provider; no value permits replay.
    /// receipt-unavailable and cancellation-requested may preserve an already-known original
    /// outcome from that same receipt, independently of data availability or control acknowledgment.
    /// rejected-before-dispatch means positively confirmed no dispatch, not an executed failure.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalOutcome { get; init; }
}

/// <summary>
/// Value-only wire contract. Declaration, hashes and transport ownership confer no permissions.
/// This contract implements no host, approval, queue, execution, renderer or provider discovery.
/// </summary>
public static class PluginFeatureContractV1
{
    public const int Version = 1;
    public const string Id = "pegasus.cerebral.plugin-feature";
    public const string RequiredHostFacet = "plugin-feature-invocation/1";
    public const string ProposalDigestDomain = "pegasus.cerebral.plugin-feature.proposal/1\n";
    public const int MaximumWireBytes = 65536, MaximumArgumentsBytes = 32768,
        MaximumOutputBytes = 32768, MaximumSchemaBytes = 16384, MaximumDepth = 16, MaximumNodes = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 32
    };
    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
    {
        "unsupported", "unavailable", "unadmitted", "busy", "not-observed", "unconfirmed",
        "queued-for-dispatch", "queued-for-safe-point", "prepared", "dispatched", "succeeded",
        "failed", "rejected", "cancelled", "unknown", "cancellation-requested", "receipt-unavailable", "result-unusable"
    };

    public static JsonElement Serialize<T>(T value) where T : class => JsonSerializer.SerializeToElement(value, Json);
    public static PluginFeatureProposalV1 ReadProposal(JsonElement wire)
    {
        var value = Read<PluginFeatureProposalV1>(wire);
        Validate(value);
        return value with { Arguments = value.Arguments.Clone() };
    }
    public static PluginFeatureIntentLookupV1 ReadIntentLookup(JsonElement wire)
    {
        var value = Read<PluginFeatureIntentLookupV1>(wire);
        OmittedWhenNull(wire, "knownRequestId", "knownEffectId");
        Validate(value);
        return value;
    }
    public static PluginFeatureReceiptV1 ReadReceipt(JsonElement wire)
    {
        var value = Read<PluginFeatureReceiptV1>(wire);
        OmittedWhenNull(wire, "admission", "output", "originalOutcome");
        Validate(value);
        return value with { Output = value.Output is { } output ? output with { Data = output.Data.Clone() } : null };
    }
    private static T Read<T>(JsonElement wire) where T : class
    {
        try
        {
            // Reject duplicate names and oversized input before deserialization can discard fields.
            WireBound(wire);
            if (wire.ValueKind != JsonValueKind.Object) throw Invalid();
            return wire.Deserialize<T>(Json) ?? throw Invalid();
        }
        catch (Exception error) when (error is JsonException or ArgumentException or EncoderFallbackException)
        { throw new InvalidDataException("Invalid feature wire data.", error); }
    }
    private static void OmittedWhenNull(JsonElement wire, params string[] names)
    {
        foreach (var name in names)
            if (wire.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Null) throw Invalid();
    }
    public static PluginFeatureProposalV1 CreateProposal(string intentKey, PluginFeatureChatBindingV1 chat,
        PluginFeatureRequirementV1 requirement, JsonElement arguments)
    {
        Header(Version, intentKey, new string('0', 64), chat);
        Validate(requirement);
        if (arguments.ValueKind != JsonValueKind.Object) throw Invalid();
        BoundedCanonical(arguments, MaximumArgumentsBytes);
        var proposal = new PluginFeatureProposalV1(Version, intentKey, new string('0', 64), chat,
            requirement, arguments.Clone());
        proposal = proposal with { ProposalSha256 = ComputeProposalSha256(proposal) };
        Validate(proposal);
        return proposal;
    }
    public static void Validate(PluginFeatureProposalV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Header(value.SchemaVersion, value.IntentKey, value.ProposalSha256, value.ExpectedChat);
        Validate(value.Requirement);
        if (value.Arguments.ValueKind != JsonValueKind.Object) throw Invalid();
        BoundedCanonical(value.Arguments, MaximumArgumentsBytes);
        if (value.ProposalSha256 != ComputeProposalSha256(value)) throw Invalid();
        WireBound(Serialize(value));
    }
    public static void Validate(PluginFeatureIntentLookupV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Header(value.SchemaVersion, value.IntentKey, value.ProposalSha256, value.ExpectedChat);
        if (value.KnownRequestId is not null) Token(value.KnownRequestId, 160);
        if (value.KnownEffectId is not null) Token(value.KnownEffectId, 160);
        WireBound(Serialize(value));
    }
    public static void Validate(PluginFeatureRequirementV1 value)
    {
        if (value is null) throw Invalid();
        Token(value.Key, 100); Runtime(value.ProviderRuntime); ProviderId(value.ProviderRuntime, value.ProviderId);
        var exact = value.ExactVersion is not null;
        if (exact == (value.MinimumVersion is not null || value.MaximumVersionExclusive is not null)) throw Invalid();
        if (value.ExactVersion is not null) SemVer(value.ExactVersion);
        if (value.MinimumVersion is not null) SemVer(value.MinimumVersion);
        if (value.MaximumVersionExclusive is not null) SemVer(value.MaximumVersionExclusive);
        if (value.MinimumVersion is not null && value.MaximumVersionExclusive is not null &&
            CompareVersions(value.MinimumVersion, value.MaximumVersionExclusive) >= 0) throw Invalid();
        Validate(value.Operation);
    }
    public static void Validate(PluginFeatureOperationV1 value)
    {
        if (value is null) throw Invalid();
        Token(value.Id, 128); Token(value.ContractId, 128);
        if (value.Version is < 1 or > 65535) throw Invalid();
        Digest(value.InputSchemaSha256); Digest(value.OutputSchemaSha256);
    }
    public static void Validate(PluginFeatureReceiptV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.SchemaVersion != Version || !States.Contains(value.Status)) throw Invalid();
        Token(value.IntentKey, 128); Digest(value.ProposalSha256);
        if (string.IsNullOrEmpty(value.Code) || value.Code.Length > 100 || value.Code[0] is < 'a' or > 'z' ||
            value.Code.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))) throw Invalid();
        if (value.Summary is null || value.Summary.Length > 512 || value.Summary.Any(char.IsControl) ||
            Utf8.GetByteCount(value.Summary) > 2048) throw Invalid();
        var expectedOutcome = value.Status switch
        {
            "succeeded" or "result-unusable" => "succeeded",
            "failed" => "failed", "cancelled" => "cancelled", "unknown" => "unknown",
            "rejected" => "rejected-before-dispatch", _ => null
        };
        if (value.OriginalOutcome is not null &&
            (value.Admission is null ||
             value.OriginalOutcome is not ("succeeded" or "failed" or "cancelled" or "unknown" or "rejected-before-dispatch") ||
             value.Status is not ("receipt-unavailable" or "cancellation-requested") &&
                value.OriginalOutcome != expectedOutcome)) throw Invalid();
        if (value.Status == "result-unusable" &&
            (value.Admission is null || value.OriginalOutcome != "succeeded")) throw Invalid();
        if (value.Admission is { } admission)
        {
            Token(admission.RequestId, 160); Token(admission.RunId, 160);
            if (admission.EffectId is not null) Token(admission.EffectId, 160);
            Digest(admission.AdmissionSha256); Runtime(admission.ProviderRuntime);
            ProviderId(admission.ProviderRuntime, admission.ProviderId); SemVer(admission.ProviderVersion);
            Token(admission.ProviderGeneration, 160); Validate(admission.Operation);
            if (value.Status is "unsupported" or "unavailable" or "unadmitted" or "busy" or "not-observed") throw Invalid();
        }
        else if (value.Status is "queued-for-dispatch" or "queued-for-safe-point" or "prepared" or
            "dispatched" or "succeeded" or "cancellation-requested") throw Invalid();
        if (value.Output is { } output)
        {
            if (value.Status != "succeeded" || value.Admission is null || !output.Complete ||
                !output.Validated || output.Truncated || output.Data.ValueKind == JsonValueKind.Undefined ||
                output.SchemaSha256 != value.Admission.Operation.OutputSchemaSha256) throw Invalid();
            Digest(output.SchemaSha256);
            BoundedCanonical(output.Data, MaximumOutputBytes);
        }
        else if (value.Status == "succeeded") throw Invalid();
        // Unknown, failed and unavailable receipts carry no typed output, including partial JSON.
        WireBound(Serialize(value));
    }
    private static void Header(int version, string intent, string digest, PluginFeatureChatBindingV1 chat)
    {
        if (version != Version || chat is null) throw Invalid();
        Token(intent, 128); Digest(digest); Token(chat.Generation, 160); Token(chat.ConversationId, 128);
    }
    private static void Token(string? value, int maximum)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maximum ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ':' or '/'))) throw Invalid();
    }
    private static void PackageId(string? value)
    {
        static bool LetterOrDigit(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';
        if (string.IsNullOrEmpty(value) || value.Length > 64 || !LetterOrDigit(value[0]) ||
            !LetterOrDigit(value[^1]) && value[^1] is not ('_' or '-') ||
            value.Any(c => !LetterOrDigit(c) && c is not ('.' or '_' or '-'))) throw Invalid();
        var stem = value.Split('.')[0];
        if (stem is "con" or "prn" or "aux" or "nul" || stem.Length == 4 &&
            (stem.StartsWith("com", StringComparison.Ordinal) || stem.StartsWith("lpt", StringComparison.Ordinal)) &&
            stem[3] is >= '1' and <= '9') throw Invalid();
    }
    private static void ProviderId(string runtime, string? value)
    {
        if (runtime == "desktop") { PackageId(value); return; }
        if (runtime == "host")
        {
            if (value != "cerebral.host") throw Invalid();
            return;
        }
        // ServicePluginRuntime.ValidatePackageId is independently wider than native admission.
        // Its reserved host name comparison is ordinal and case-sensitive, as is the registry.
        if (string.IsNullOrEmpty(value) || value.Length > 100 || value is "." or ".." or "cerebral.host" ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) throw Invalid();
    }
    private static void Runtime(string? value)
    { if (value is not ("desktop" or "service" or "host")) throw Invalid(); }
    private static void Digest(string? value)
    { if (value is null || value.Length != 64 || value.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))) throw Invalid(); }

    // Wire precedence matches existing package SemVer policy without depending on the Core assembly.
    private static (uint[] Core, string[] Pre) SemVer(string? text)
    {
        if (text is null || text.Length is < 5 or > 100 || !Regex.IsMatch(text,
            @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) throw Invalid();
        var stem = text.Split('+')[0]; var dash = stem.IndexOf('-');
        var numbers = (dash < 0 ? stem : stem[..dash]).Split('.');
        var core = new uint[3];
        for (var i = 0; i < 3; i++)
            if (!uint.TryParse(numbers[i], NumberStyles.None, CultureInfo.InvariantCulture, out core[i])) throw Invalid();
        string[] pre = dash < 0 ? [] : stem[(dash + 1)..].Split('.');
        if (pre.Any(x => x.Length > 1 && x[0] == '0' && x.All(char.IsAsciiDigit))) throw Invalid();
        return (core, pre);
    }
    private static int CompareVersions(string left, string right)
    {
        var a = SemVer(left); var b = SemVer(right);
        for (var i = 0; i < 3; i++) { var c = a.Core[i].CompareTo(b.Core[i]); if (c != 0) return c; }
        if (a.Pre.Length == 0 || b.Pre.Length == 0)
            return a.Pre.Length == b.Pre.Length ? 0 : a.Pre.Length == 0 ? 1 : -1;
        for (var i = 0; i < Math.Min(a.Pre.Length, b.Pre.Length); i++)
        {
            var an = a.Pre[i].All(char.IsAsciiDigit); var bn = b.Pre[i].All(char.IsAsciiDigit);
            var c = an != bn ? an ? -1 : 1 : an && a.Pre[i].Length != b.Pre[i].Length
                ? a.Pre[i].Length.CompareTo(b.Pre[i].Length) : string.CompareOrdinal(a.Pre[i], b.Pre[i]);
            if (c != 0) return c;
        }
        return a.Pre.Length.CompareTo(b.Pre.Length);
    }

    /// <summary>
    /// Domain UTF8 followed by canonical JSON of schemaVersion,intentKey,expectedChat,requirement,arguments.
    /// proposalSha256 and all host-derived fields are excluded. All object names sort ordinally;
    /// optional known IDs are omitted when null. JSON numbers normalize exactly to integer coefficient
    /// and base-ten exponent, without floating-point rounding. This is wire-v1, not a general JCS API.
    /// </summary>
    public static string ComputeProposalSha256(PluginFeatureProposalV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Header(value.SchemaVersion, value.IntentKey, value.ProposalSha256, value.ExpectedChat);
        Validate(value.Requirement);
        if (value.Arguments.ValueKind != JsonValueKind.Object) throw Invalid();
        BoundedCanonical(value.Arguments, MaximumArgumentsBytes);
        return Hash(JsonSerializer.SerializeToElement(new
        {
            value.SchemaVersion, value.IntentKey, value.ExpectedChat, value.Requirement, value.Arguments
        }, Json), ProposalDigestDomain);
    }
    public static string ComputeSchemaSha256(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) throw Invalid();
        BoundedCanonical(schema, MaximumSchemaBytes);
        return Hash(schema, "pegasus.cerebral.plugin-feature.schema/1\n");
    }
    private static string Hash(JsonElement value, string domain)
    {
        var data = CanonicalBytes(value);
        var prefix = Utf8.GetBytes(domain);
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
