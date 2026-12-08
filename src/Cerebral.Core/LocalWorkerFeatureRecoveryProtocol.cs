using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts.Plugins;

namespace Cerebral.Core;

/// <summary>Private native feature data. These values are locators and fidelity evidence; the
/// authenticated Main caller, current host declaration and Worker admission remain authoritative.</summary>
public sealed record LocalWorkerFeatureDeclarationV1(string InputKind, string Slot, string ActionId,
    [property: JsonRequired] long? InputRevision, string Label, string Summary, int SemanticDeclarationVersion,
    string SemanticDeclarationSha256);

public sealed record LocalWorkerFeatureCaptureEntryRefV1(int SchemaVersion, string ConsumerId,
    string IntentKey, string ProposalSha256, string EntrySha256);

/// <summary>The append row, path authority and immutable preparation receipt have separate clocks.</summary>
public sealed record LocalWorkerFeatureRowV1(long RowRevision, string? RowFingerprint,
    string AuthorityState, long PathAuthorityRevision, string? PathAuthorityFingerprint,
    long? PreparationRevision, LocalWorkerFeatureCaptureEntryRefV1? PreparationCaptureEntry);

public sealed record LocalWorkerFeatureCaptureRequestV1(int SchemaVersion, string IntentKey,
    string ProposalSha256, [property: JsonRequired] long? ExpectedRowRevision,
    string CanonicalBase64Url, LocalWorkerFeatureDeclarationV1 Declaration);

public sealed record LocalWorkerFeatureRecommitRequestV1(int SchemaVersion, string ConsumerId,
    string ConversationId, string IntentKey, string ProposalSha256, string EntrySha256,
    long RowRevision, LocalWorkerFeatureDeclarationV1 Declaration);

public sealed record LocalWorkerFeatureCaptureCursorV1(string ConsumerId, string IntentKey);

public sealed record LocalWorkerFeatureCaptureListRequestV1(int SchemaVersion, string ConversationId,
    string ChatGeneration, [property: JsonRequired] long? ExpectedRowRevision,
    [property: JsonRequired] LocalWorkerFeatureCaptureCursorV1? After, int Limit);

public sealed record LocalWorkerFeatureCaptureReadRequestV1(int SchemaVersion, string View,
    string ConversationId, string ChatGeneration, string ConsumerId, string IntentKey,
    string ProposalSha256, string EntrySha256, long RowRevision);

/// <summary>Retained original provenance is display data. It deliberately omits the live load token.</summary>
public sealed record LocalWorkerFeatureOriginalProvenanceV1(string PluginId, string Version,
    string Generation, string Fingerprint, string ChatGeneration, long OwnerEpoch);

public sealed record LocalWorkerFeatureCapturedEntryV1(string ConsumerId, string ConversationId,
    string IntentKey, string ProposalSha256, string EntrySha256,
    LocalWorkerFeatureDeclarationV1 Declaration,
    LocalWorkerFeatureOriginalProvenanceV1 OriginalProvenance);

public sealed record LocalWorkerFeatureCaptureResultV1(int SchemaVersion, string Code,
    bool Eligible, LocalWorkerFeatureRowV1 Row,
    [property: JsonRequired] LocalWorkerFeatureCapturedEntryV1? Entry);

public sealed record LocalWorkerFeatureCaptureListResultV1(int SchemaVersion,
    LocalWorkerFeatureRowV1 Row, IReadOnlyList<LocalWorkerFeatureCapturedEntryV1> Entries,
    [property: JsonRequired] LocalWorkerFeatureCaptureCursorV1? Next);

/// <summary>Intent returns the original canonical proposal; original returns only an actual
/// saved SDK receipt. A missing receipt is never converted to an admission or a no-work claim.</summary>
public sealed record LocalWorkerFeatureCaptureReadResultV1(int SchemaVersion, string View,
    string Code, LocalWorkerFeatureRowV1 Row, LocalWorkerFeatureCapturedEntryV1 Entry,
    [property: JsonRequired] string? CanonicalBase64Url,
    [property: JsonRequired] PluginFeatureReceiptV1? OriginalReceipt);

/// <summary>Strict codec for four host-only actions on the existing native feature route.</summary>
public static class LocalWorkerFeatureRecoveryProtocol
{
    public const int Version = 1;
    public const int MaximumPrivateFrameBytes = 128 * 1024;
    public const int MaximumNonbodyBytes = 32 * 1024;
    public const int MaximumOriginalBytes = PluginFeatureContractV1.MaximumWireBytes;
    public const int MaximumArgumentsBytes = PluginFeatureContractV1.MaximumArgumentsBytes;
    public const int MaximumBase64UrlCharacters = 87382;

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions StrictJson = new(CerebralJson.Options)
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = LocalWorkerProtocol.MaximumJsonDepth
    };

    public static bool IsPrivateAction(string? action) => action is
        "capture" or "recommit" or "capture-list" or "capture-read";

    public static LocalWorkerFeatureCaptureRequestV1 ReadCapture(JsonElement payload)
    {
        var value = Read<LocalWorkerFeatureCaptureRequestV1>(payload);
        Validate(value);
        return value;
    }

    public static LocalWorkerFeatureRecommitRequestV1 ReadRecommit(JsonElement payload)
    {
        var value = Read<LocalWorkerFeatureRecommitRequestV1>(payload);
        Validate(value);
        return value;
    }

    public static LocalWorkerFeatureCaptureListRequestV1 ReadList(JsonElement payload)
    {
        var value = Read<LocalWorkerFeatureCaptureListRequestV1>(payload);
        Validate(value);
        return value;
    }

    public static LocalWorkerFeatureCaptureReadRequestV1 ReadRead(JsonElement payload)
    {
        var value = Read<LocalWorkerFeatureCaptureReadRequestV1>(payload);
        Validate(value);
        return value;
    }

    public static JsonElement WriteCapture(LocalWorkerFeatureCaptureRequestV1 value)
        { Validate(value); return CerebralJson.Element(value); }
    public static JsonElement WriteRecommit(LocalWorkerFeatureRecommitRequestV1 value)
        { Validate(value); return CerebralJson.Element(value); }
    public static JsonElement WriteList(LocalWorkerFeatureCaptureListRequestV1 value)
        { Validate(value); return CerebralJson.Element(value); }
    public static JsonElement WriteRead(LocalWorkerFeatureCaptureReadRequestV1 value)
        { Validate(value); return CerebralJson.Element(value); }

    public static PluginFeatureProposalV1 ReadCanonicalProposal(string canonicalBase64Url)
    {
        var bytes = DecodeCanonicalBase64Url(canonicalBase64Url);
        try
        {
            _ = Utf8.GetCharCount(bytes);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                MaxDepth = PluginFeatureContractV1.MaximumDepth
            });
            return PluginFeatureContractV1.ReadProposal(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or ArgumentException)
        {
            throw new InvalidDataException("The retained original is not a valid bounded feature proposal.", error);
        }
    }

    public static byte[] DecodeCanonicalBase64Url(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumBase64UrlCharacters ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new InvalidDataException("Invalid canonical feature body encoding.");
        try
        {
            var padded = value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '=');
            var bytes = Convert.FromBase64String(padded);
            if (bytes.Length is 0 or > MaximumOriginalBytes ||
                !string.Equals(EncodeCanonicalBase64Url(bytes), value, StringComparison.Ordinal))
                throw new InvalidDataException("Invalid canonical feature body encoding.");
            return bytes;
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("Invalid canonical feature body encoding.", error);
        }
    }

    public static string EncodeCanonicalBase64Url(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumOriginalBytes)
            throw new InvalidDataException("The original feature proposal exceeds its native bound.");
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static void Validate(LocalWorkerFeatureCaptureRequestV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireVersion(value.SchemaVersion);
        Token(value.IntentKey, 128); Digest(value.ProposalSha256);
        RowExpectation(value.ExpectedRowRevision);
        Validate(value.Declaration);
        var original = ReadCanonicalProposal(value.CanonicalBase64Url);
        if (original.IntentKey != value.IntentKey || original.ProposalSha256 != value.ProposalSha256)
            throw new InvalidDataException("The captured feature intent differs from its canonical original.");
    }

    public static void Validate(LocalWorkerFeatureRecommitRequestV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireVersion(value.SchemaVersion);
        Token(value.ConsumerId, 160); Token(value.ConversationId, 160);
        Token(value.IntentKey, 128); Digest(value.ProposalSha256); Digest(value.EntrySha256);
        Positive(value.RowRevision, "row revision");
        Validate(value.Declaration);
    }

    public static void Validate(LocalWorkerFeatureCaptureListRequestV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireVersion(value.SchemaVersion);
        Token(value.ConversationId, 160); Token(value.ChatGeneration, 160);
        RowExpectation(value.ExpectedRowRevision);
        if (value.After is not null)
        {
            Validate(value.After);
            Positive(value.ExpectedRowRevision, "page row revision");
        }
        if (value.Limit is < 1 or > 16) throw new InvalidDataException("Feature capture page limit must be 1–16.");
    }

    public static void Validate(LocalWorkerFeatureCaptureReadRequestV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireVersion(value.SchemaVersion);
        View(value.View);
        Token(value.ConversationId, 160); Token(value.ChatGeneration, 160);
        Token(value.ConsumerId, 160); Token(value.IntentKey, 128);
        Digest(value.ProposalSha256); Digest(value.EntrySha256);
        Positive(value.RowRevision, "row revision");
    }

    public static void Validate(LocalWorkerFeatureDeclarationV1 value)
        => ValidateDeclaration(value, current: true);

    private static void ValidateDeclaration(LocalWorkerFeatureDeclarationV1 value, bool current)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.InputKind is not ("static" or "snapshot") ||
            value.Slot is not ("composer.actions" or "workspace.actions"))
            throw new InvalidDataException("Unsupported feature input declaration.");
        Token(value.ActionId, 160);
        if (value.InputKind == "static" && value.InputRevision is not null ||
            value.InputKind == "snapshot" && value.InputRevision is null)
            throw new InvalidDataException("Feature input revision does not match its kind.");
        // The current draft may legitimately reach Int64.MaxValue on its final revision.
        if (value.InputRevision is <= 0) throw new InvalidDataException("Invalid input revision.");
        Display(value.Label, 100, 400); Display(value.Summary, 512, 2048);
        if (value.SemanticDeclarationVersion <= 0 || current && value.SemanticDeclarationVersion != 1)
            throw new InvalidDataException("Unsupported feature semantic declaration version.");
        Digest(value.SemanticDeclarationSha256);
    }

    public static void Validate(LocalWorkerFeatureCaptureEntryRefV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireVersion(value.SchemaVersion);
        Token(value.ConsumerId, 160); Token(value.IntentKey, 128);
        Digest(value.ProposalSha256); Digest(value.EntrySha256);
    }

    public static void Validate(LocalWorkerFeatureRowV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.AuthorityState == "absent")
        {
            if (value.RowRevision != 0 || value.RowFingerprint is not null ||
                value.PathAuthorityRevision != 0 || value.PathAuthorityFingerprint is not null ||
                value.PreparationRevision is not null || value.PreparationCaptureEntry is not null)
                throw new InvalidDataException("An absent capture row cannot claim saved authority.");
            return;
        }
        if (value.AuthorityState is not ("captured-only" or "legacy" or "initial"))
            throw new InvalidDataException("Unsupported captured row authority state.");
        Positive(value.RowRevision, "row revision"); Digest(value.RowFingerprint);
        if (value.AuthorityState == "captured-only")
        {
            if (value.PathAuthorityRevision != 0 || value.PathAuthorityFingerprint is not null ||
                value.PreparationRevision is not null || value.PreparationCaptureEntry is not null)
                throw new InvalidDataException("Captured data cannot claim path preparation.");
            return;
        }
        Positive(value.PathAuthorityRevision, "path authority revision");
        Digest(value.PathAuthorityFingerprint);
        if (value.AuthorityState == "initial") Positive(value.PreparationRevision, "preparation revision");
        else if (value.PreparationRevision is not null) Positive(value.PreparationRevision, "preparation revision");
        if (value.PreparationCaptureEntry is not null)
        {
            if (value.AuthorityState != "initial" || value.PreparationRevision is null)
                throw new InvalidDataException("A capture preparation reference requires an initial authority.");
            Validate(value.PreparationCaptureEntry);
        }
    }

    public static void Validate(LocalWorkerFeatureCapturedEntryV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Token(value.ConsumerId, 160); Token(value.ConversationId, 160);
        Token(value.IntentKey, 128); Digest(value.ProposalSha256); Digest(value.EntrySha256);
        // A future saved semantic version remains inspectable DATA, never current execution authority.
        ValidateDeclaration(value.Declaration, current: false);
        ArgumentNullException.ThrowIfNull(value.OriginalProvenance);
        Token(value.OriginalProvenance.PluginId, 160);
        if (value.OriginalProvenance.PluginId != value.ConsumerId)
            throw new InvalidDataException("The saved feature consumer and original provenance differ.");
        if (!PluginVersion.TryParse(value.OriginalProvenance.Version, out _))
            throw new InvalidDataException("Invalid original feature version.");
        Token(value.OriginalProvenance.Generation, 160);
        Digest(value.OriginalProvenance.Fingerprint);
        Token(value.OriginalProvenance.ChatGeneration, 160);
        if (value.OriginalProvenance.OwnerEpoch < 0 || value.OriginalProvenance.OwnerEpoch == long.MaxValue)
            throw new InvalidDataException("Invalid original feature owner epoch.");
    }

    public static void Validate(LocalWorkerFeatureCaptureResultV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireVersion(value.SchemaVersion); Code(value.Code);
        Validate(value.Row);
        if (value.Entry is { } entry)
        {
            Validate(entry);
            if (value.Row.AuthorityState == "absent")
                throw new InvalidDataException("An absent row cannot have a saved capture entry.");
        }
        if (value.Eligible && value.Entry is null)
            throw new InvalidDataException("Eligible capture requires an actual saved original entry.");
    }

    public static void Validate(LocalWorkerFeatureCaptureListResultV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireVersion(value.SchemaVersion); Validate(value.Row);
        if (value.Entries is null || value.Entries.Count > 16)
            throw new InvalidDataException("Invalid bounded feature capture page.");
        LocalWorkerFeatureCapturedEntryV1? previous = null;
        foreach (var item in value.Entries)
        {
            Validate(item);
            if (previous is not null && (string.CompareOrdinal(previous.ConsumerId, item.ConsumerId) > 0 ||
                previous.ConsumerId == item.ConsumerId &&
                string.CompareOrdinal(previous.IntentKey, item.IntentKey) >= 0))
                throw new InvalidDataException("Feature captures must be in strict ordinal cursor order.");
            previous = item;
        }
        if (value.Next is not null)
        {
            Validate(value.Next);
            if (value.Entries.Count == 0 || value.Next.ConsumerId != value.Entries[^1].ConsumerId ||
                value.Next.IntentKey != value.Entries[^1].IntentKey)
                throw new InvalidDataException("The feature capture cursor does not follow its page.");
        }
        if (value.Row.AuthorityState == "absent" && value.Entries.Count != 0)
            throw new InvalidDataException("An absent capture row cannot contain entries.");
    }

    public static void Validate(LocalWorkerFeatureCaptureReadResultV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireVersion(value.SchemaVersion); View(value.View); Code(value.Code);
        Validate(value.Row); Validate(value.Entry);
        if (value.Row.AuthorityState == "absent") throw new InvalidDataException("A capture read requires a saved row.");
        if (value.View == "intent")
        {
            if (value.OriginalReceipt is not null || value.CanonicalBase64Url is null)
                throw new InvalidDataException("Intent read must contain only its original body.");
            var proposal = ReadCanonicalProposal(value.CanonicalBase64Url);
            if (proposal.IntentKey != value.Entry.IntentKey || proposal.ProposalSha256 != value.Entry.ProposalSha256 ||
                proposal.ExpectedChat.ConversationId != value.Entry.ConversationId)
                throw new InvalidDataException("The read original does not match its entry.");
        }
        else
        {
            if (value.CanonicalBase64Url is not null)
                throw new InvalidDataException("Original outcome read cannot include the canonical body.");
            if (value.OriginalReceipt is { } receipt)
            {
                PluginFeatureContractV1.Validate(receipt);
                if (receipt.IntentKey != value.Entry.IntentKey || receipt.ProposalSha256 != value.Entry.ProposalSha256)
                    throw new InvalidDataException("The actual original receipt does not match its entry.");
            }
        }
    }

    public static void ValidateReply(LocalWorkerFeatureReplyV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var members = (value.Capture is null ? 0 : 1) + (value.CaptureList is null ? 0 : 1) +
            (value.CaptureRead is null ? 0 : 1);
        if (members == 0)
        {
            if (value.Kind is "capture" or "capture-list" or "capture-read")
                throw new InvalidDataException("The private feature result is missing its dedicated data member.");
            return; // Existing result/stored/dispatch/requirements/unavailable shapes remain unchanged.
        }
        if (members != 1 || value.Receipt is not null || value.Requirements is not null ||
            value.Dispatch is not null || value.Code is not null)
            throw new InvalidDataException("A private feature data result cannot masquerade as an SDK receipt.");
        switch (value.Kind)
        {
            case "capture" when value.Capture is not null: Validate(value.Capture); break;
            case "capture-list" when value.CaptureList is not null: Validate(value.CaptureList); break;
            case "capture-read" when value.CaptureRead is not null: Validate(value.CaptureRead); break;
            default: throw new InvalidDataException("The private feature result kind and data member differ.");
        }
    }

    internal static void ValidatePrivateFrame(byte[] payload, object value)
    {
        var isPrivate = value switch
        {
            LocalWorkerRequest { Kind: "feature", Feature: { } feature } => IsPrivateAction(feature.Action),
            LocalWorkerFeatureReplyV1 reply => reply.Kind is "capture" or "capture-list" or "capture-read",
            _ => false
        };
        if (!isPrivate) return;
        if (payload.Length > MaximumPrivateFrameBytes)
            throw new InvalidDataException("The private feature frame exceeds its bounded size.");
        // Measure the actual wire value. Reserializing a DTO or counting decoded characters
        // can misclassify escaped receipt/body bytes as metadata (or the reverse).
        var bodyBytes = value switch
        {
            LocalWorkerRequest { Kind: "feature", Feature: { Action: "capture" } } =>
                RawBodyBytes(payload, JsonValueKind.String, "feature", "payload", "canonicalBase64Url"),
            LocalWorkerFeatureReplyV1 { Kind: "capture-read", CaptureRead: { View: "intent" } } =>
                RawBodyBytes(payload, JsonValueKind.String, "captureRead", "canonicalBase64Url"),
            LocalWorkerFeatureReplyV1 { Kind: "capture-read", CaptureRead: { View: "original", OriginalReceipt: not null } } =>
                RawBodyBytes(payload, JsonValueKind.Object, "captureRead", "originalReceipt"),
            _ => 0
        };
        if (payload.Length - bodyBytes > MaximumNonbodyBytes)
            throw new InvalidDataException("The private feature frame exceeds its bounded body or metadata size.");
    }

    private static int RawBodyBytes(byte[] payload, JsonValueKind kind, params string[] path)
    {
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = LocalWorkerProtocol.MaximumJsonDepth });
        var value = document.RootElement;
        foreach (var member in path)
        {
            if (!value.TryGetProperty(member, out var next))
                throw new InvalidDataException("The private feature body is missing from its actual frame.");
            value = next;
        }
        if (value.ValueKind != kind) throw new InvalidDataException("The private feature body has an invalid wire kind.");
        return Utf8.GetByteCount(value.GetRawText());
    }

    private static T Read<T>(JsonElement payload)
    {
        ValidateObject(payload);
        try { return payload.Deserialize<T>(StrictJson) ?? throw new InvalidDataException("Missing private feature payload."); }
        catch (JsonException error) { throw new InvalidDataException("Invalid closed private feature payload.", error); }
    }

    private static void ValidateObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || Utf8.GetByteCount(value.GetRawText()) > MaximumPrivateFrameBytes)
            throw new InvalidDataException("Invalid bounded private feature object.");
        var nodes = 0;
        Walk(value, 0, ref nodes);
    }

    private static void Walk(JsonElement value, int depth, ref int nodes)
    {
        if (depth > LocalWorkerProtocol.MaximumJsonDepth || ++nodes > 8192)
            throw new InvalidDataException("Private feature JSON exceeds its structural bound.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in value.EnumerateObject())
            {
                if (!names.Add(item.Name)) throw new InvalidDataException("Duplicate private feature field.");
                Walk(item.Value, depth + 1, ref nodes);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Walk(item, depth + 1, ref nodes);
    }

    private static void Validate(LocalWorkerFeatureCaptureCursorV1 value)
    {
        Token(value.ConsumerId, 160); Token(value.IntentKey, 128);
    }

    private static void RequireVersion(int value)
    {
        if (value != Version) throw new InvalidDataException("Unsupported private feature schema version.");
    }

    private static void View(string value)
    {
        if (value is not ("intent" or "original")) throw new InvalidDataException("Unsupported feature capture view.");
    }

    private static void Code(string value) => Token(value, 128);

    private static void Token(string? value, int maximum)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maximum || value.Any(character =>
            !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_' or ':' or '/')))
            throw new InvalidDataException("Invalid bounded private feature identifier.");
    }

    private static void Digest(string? value)
    {
        if (value is not { Length: 64 } || value.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("Invalid lowercase private feature digest.");
    }

    private static void Display(string? value, int maximumCharacters, int maximumBytes)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumCharacters ||
            value.Any(char.IsControl) || Utf8.GetByteCount(value) > maximumBytes)
            throw new InvalidDataException("Invalid bounded feature display text.");
    }

    private static void RowExpectation(long? value)
    {
        if (value is < 0 or long.MaxValue) throw new InvalidDataException("Invalid expected capture row revision.");
    }

    private static void Positive(long? value, string name)
    {
        if (value is null or <= 0 or long.MaxValue) throw new InvalidDataException($"Invalid {name}.");
    }
}
