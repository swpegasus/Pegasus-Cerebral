using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("Cerebral.Tools.Tests")]

namespace Cerebral.Tools;

/// <summary>
/// BCL-only resident handshake syntax. Parsed fields are not peer authentication, an
/// approved grant, or permission to use the stream for operations. The caller owns those checks.
/// </summary>
internal static class CortexResidentApplicationProtocol
{
    internal const int Version = 2;
    internal const string ApplicationId = "pegasus-cerebral";
    internal const string Mode = "resident-user";
    internal const int MaximumHandshakeBytes = 16 * 1024;
    internal const ushort FrameMajor = 1, FrameMinor = 0;
    internal const int HeaderBytes = 8;
    internal const string Invalid = "resident_application_invalid";
    internal const string InvalidFrame = "resident_application_handshake_invalid";
    internal const string Cancelled = "resident_application_handshake_cancelled";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly JsonDocumentOptions Document = new()
    {
        AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 4
    };
    private static readonly HashSet<string> ResultFields = new(StringComparer.Ordinal)
    {
        "version", "ok", "state", "err", "applicationId", "mode", "bindingId", "scopeId",
        "credentialGeneration", "grantRevision", "ordinaryAccess", "fullControl", "approval"
    };

    // Only connect carries a secret. The default record printer must never expose it.
    internal sealed record Request(int Version, string ApplicationId, string Mode, string Action,
        string BindingId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScopeId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CredentialSha256 = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Credential = null)
    {
        public override string ToString() => "ResidentApplicationRequest { redacted }";
    }

    internal sealed record ApprovalReference(string ScopeId, string RequestSha256, long ExpectedRevision)
    {
        public override string ToString() => "ResidentApplicationApprovalReference { metadata omitted }";
    }

    // Optional booleans remain nullable: absence/pending is not positive access.
    // Even a context-matching active reply is not an authenticated pipe or session grant.
    internal sealed record Result(int Version, bool Ok, string State,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Err = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApplicationId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BindingId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScopeId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CredentialGeneration = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? GrantRevision = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? OrdinaryAccess = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? FullControl = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovalReference? Approval = null)
    {
        public override string ToString() => "ResidentApplicationResult { metadata omitted; not authority }";
    }

    internal static bool IsId(string? value) => value is { Length: 32 } &&
        value.All(LowerHex) && Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty;

    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(LowerHex);

    internal static bool TryDecodeCredential(string? value, out byte[] decoded)
    {
        decoded = [];
        if (value is not { Length: 43 } || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return false;
        byte[] candidate;
        try { candidate = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "="); }
        catch (FormatException) { return false; }
        if (candidate.Length != 32 || EncodeCredential(candidate) != value)
        {
            CryptographicOperations.ZeroMemory(candidate);
            return false;
        }
        decoded = candidate;
        return true;
    }

    /// <summary>SHA-256 of the decoded 32 bytes, never of the base64url text.</summary>
    internal static string CredentialSha256(string value)
    {
        if (!TryDecodeCredential(value, out var decoded)) throw Failure();
        try { return CredentialSha256(decoded); }
        finally { CryptographicOperations.ZeroMemory(decoded); }
    }

    internal static string EncodeCredential(ReadOnlySpan<byte> decoded32)
    {
        if (decoded32.Length != 32) throw Failure();
        return Convert.ToBase64String(decoded32).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static string CredentialSha256(ReadOnlySpan<byte> decoded32)
    {
        if (decoded32.Length != 32) throw Failure();
        return Convert.ToHexStringLower(SHA256.HashData(decoded32));
    }

    internal static Request ParseRequest(ReadOnlyMemory<byte> utf8)
    {
        CheckPayload(utf8.Length);
        try
        {
            using var document = JsonDocument.Parse(utf8, Document);
            var value = document.RootElement;
            Object(value);
            var action = RequiredString(value, "action");
            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "version", "applicationId", "mode", "action", "bindingId", "scopeId" };
            if (action == "enroll") allowed.Add("credentialSha256");
            else if (action == "connect") allowed.Add("credential");
            else if (action != "status") throw Failure();
            Closed(value, allowed);
            var request = new Request(Integer(value, "version"), RequiredString(value, "applicationId"),
                RequiredString(value, "mode"), action, RequiredString(value, "bindingId"),
                OptionalString(value, "scopeId"), OptionalString(value, "credentialSha256"),
                OptionalString(value, "credential"));
            Validate(request);
            return request;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException)
        { throw Failure(); }
    }

    internal static Result ParseResult(ReadOnlyMemory<byte> utf8, Request originalRequest)
    {
        Validate(originalRequest);
        CheckPayload(utf8.Length);
        try
        {
            using var document = JsonDocument.Parse(utf8, Document);
            var value = document.RootElement;
            Closed(value, ResultFields);
            ApprovalReference? approval = null;
            if (value.TryGetProperty("approval", out var member))
            {
                Closed(member, new HashSet<string>(StringComparer.Ordinal)
                    { "scopeId", "requestSha256", "expectedRevision" });
                approval = new(RequiredString(member, "scopeId"), RequiredString(member, "requestSha256"),
                    Long(member, "expectedRevision"));
            }
            var result = new Result(Integer(value, "version"), Boolean(value, "ok"), RequiredString(value, "state"),
                OptionalString(value, "err"), OptionalString(value, "applicationId"), OptionalString(value, "mode"),
                OptionalString(value, "bindingId"), OptionalString(value, "scopeId"),
                OptionalString(value, "credentialGeneration"), OptionalLong(value, "grantRevision"),
                OptionalBoolean(value, "ordinaryAccess"), OptionalBoolean(value, "fullControl"), approval);
            Validate(result);
            ValidateReply(result, originalRequest);
            return result;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException)
        { throw Failure(); }
    }

    // The caller owns and must clear a returned request buffer after writing its secret.
    internal static byte[] SerializeRequest(Request request)
    {
        Validate(request);
        return Serialize(request);
    }

    internal static byte[] SerializeResult(Result result, Request originalRequest)
    {
        Validate(originalRequest);
        Validate(result);
        ValidateReply(result, originalRequest);
        return Serialize(result);
    }

    private static byte[] Serialize<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length is > 0 and <= MaximumHandshakeBytes) return bytes;
        CryptographicOperations.ZeroMemory(bytes);
        throw Failure();
    }

    private static void Validate(Request value)
    {
        if (value is null || value.Version != Version || value.ApplicationId != ApplicationId ||
            value.Mode != Mode || !IsId(value.BindingId) || value.ScopeId is not null && !IsId(value.ScopeId))
            throw Failure();
        switch (value.Action)
        {
            case "status" when value.Credential is null && value.CredentialSha256 is null:
                return;
            case "enroll" when value.ScopeId is not null && IsHash(value.CredentialSha256) && value.Credential is null:
                return;
            case "connect" when value.ScopeId is not null && value.CredentialSha256 is null:
                if (!TryDecodeCredential(value.Credential, out var decoded)) throw Failure();
                CryptographicOperations.ZeroMemory(decoded);
                return;
            default: throw Failure();
        }
    }

    private static void Validate(Result value)
    {
        if (value is null || value.Version != Version ||
            value.State is not ("absent" or "pending" or "active" or "revoked" or "unavailable") ||
            !IsError(value.Err) || value.ApplicationId != ApplicationId || value.Mode != Mode ||
            value.BindingId is not null && !IsId(value.BindingId) ||
            value.ScopeId is not null && !IsId(value.ScopeId) ||
            value.CredentialGeneration is not null && !IsId(value.CredentialGeneration) ||
            value.GrantRevision is < 1 || value.OrdinaryAccess is null || value.FullControl is null ||
            value.FullControl == true && value.OrdinaryAccess != true)
            throw Failure();
        if (value.Approval is { } approval && (!IsId(approval.ScopeId) ||
            !IsHash(approval.RequestSha256) || approval.ExpectedRevision is < 0 or long.MaxValue))
            throw Failure();
    }

    // The expected IDs come from the caller's retained request, never from a response's
    // claimed identity. This validates the reply contract only; the caller must separately
    // authenticate the OS pipe peer and establish a connect session before using authority.
    private static void ValidateReply(Result value, Request request)
    {
        if (value.BindingId is not null && value.BindingId != request.BindingId ||
            value.ScopeId is not null && value.ScopeId != request.ScopeId ||
            value.Approval is { } approval && (value.ScopeId != approval.ScopeId ||
                request.ScopeId != approval.ScopeId))
            throw Failure();
        if (value.Ok)
        {
            if (value.BindingId != request.BindingId || value.Err is not null) throw Failure();
            if (request.Action == "status")
            {
                if (request.ScopeId is null)
                {
                    if (value.State != "absent" || value.ScopeId is not null) throw Failure();
                    EmptyAccess(value, approvalRequired: false);
                    return;
                }
                if (value.ScopeId != request.ScopeId) throw Failure();
                switch (value.State)
                {
                    case "absent": EmptyAccess(value, approvalRequired: false); return;
                    case "pending": EmptyAccess(value, approvalRequired: true); return;
                    case "active": StoredAccess(value, ordinary: true, approvalRequired: false); return;
                    case "revoked": StoredAccess(value, ordinary: false, approvalRequired: false); return;
                    default: throw Failure();
                }
            }
            if (value.ScopeId != request.ScopeId) throw Failure();
            if (request.Action == "enroll")
            {
                if (value.State == "pending") { EmptyAccess(value, approvalRequired: true); return; }
                if (value.State == "active") { StoredAccess(value, ordinary: true, approvalRequired: true); return; }
                throw Failure();
            }
            if (request.Action != "connect" || value.State != "active") throw Failure();
            StoredAccess(value, ordinary: true, approvalRequired: false);
            return;
        }

        if (value.Err is null || value.OrdinaryAccess != false || value.FullControl != false)
            throw Failure();
        // These closed negative shapes never yield an active or usable-session projection.
        if (request.Action == "connect" && value.State == "pending" &&
            value.Err == "resident_application_approval_required" && value.ScopeId == request.ScopeId)
        { EmptyAccess(value, approvalRequired: true); return; }
        if (request.Action == "connect" && value.State == "revoked" &&
            value.Err == "resident_application_revoked" && value.ScopeId == request.ScopeId)
        { StoredAccess(value, ordinary: false, approvalRequired: false); return; }
        if (request.Action == "connect" && value.State == "absent" &&
            value.Err == "resident_application_auth")
        { EmptyAccess(value, approvalRequired: false); return; }
        if (value.State != "unavailable") throw Failure();
        // Unavailable errors never carry a stored generation/revision or an approval reference.
        EmptyAccess(value, approvalRequired: false);
    }

    private static void EmptyAccess(Result value, bool approvalRequired)
    {
        if (value.CredentialGeneration is not null || value.GrantRevision is not null ||
            value.OrdinaryAccess != false || value.FullControl != false ||
            (value.Approval is not null) != approvalRequired)
            throw Failure();
    }

    private static void StoredAccess(Result value, bool ordinary, bool approvalRequired)
    {
        if (value.ScopeId is null || value.CredentialGeneration is null || value.GrantRevision is null ||
            value.OrdinaryAccess != ordinary || !ordinary && value.FullControl != false ||
            (value.Approval is not null) != approvalRequired)
            throw Failure();
    }

    private static bool IsError(string? value) => value is null or Invalid or "resident_application_auth" or
        "resident_application_approval_required" or "resident_application_unavailable" or
        "resident_application_revoked" or "resident_application_scope_changed" or "resident_application_busy";

    internal static byte[] CreateHandshakeHeader(int payloadBytes)
    {
        if (payloadBytes is < 1 or > MaximumHandshakeBytes) throw FrameFailure();
        var header = new byte[HeaderBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(header, FrameMajor);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), FrameMinor);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), payloadBytes);
        return header;
    }

    internal static int ReadHandshakeLength(ReadOnlySpan<byte> header)
    {
        if (header.Length != HeaderBytes || BinaryPrimitives.ReadUInt16LittleEndian(header) != FrameMajor ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[2..]) != FrameMinor)
            throw FrameFailure();
        var length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        if (length is < 1 or > MaximumHandshakeBytes) throw FrameFailure();
        return length;
    }

    // These are HANDSHAKE frames only. The existing post-handshake 4 MiB operation
    // framing has a separate bound and is deliberately not changed or reused here.
    internal static async Task WriteHandshakeRequestAsync(Stream stream, Request request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var payload = SerializeRequest(request);
        try
        {
            var header = CreateHandshakeHeader(payload.Length);
            try
            {
                await stream.WriteAsync(header, token).ConfigureAwait(false);
                await stream.WriteAsync(payload, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { throw new OperationCanceledException(Cancelled, token); }
            catch (Exception error) when (StreamFailure(error))
            { throw FrameFailure(); }
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    internal static async Task<Result> ReadHandshakeResultAsync(Stream stream, Request originalRequest, CancellationToken token)
    {
        Validate(originalRequest);
        token.ThrowIfCancellationRequested();
        byte[]? payload = null;
        try
        {
            var header = new byte[HeaderBytes];
            try
            {
                await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
                payload = new byte[ReadHandshakeLength(header)];
                await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { throw new OperationCanceledException(Cancelled, token); }
            catch (Exception error) when (StreamFailure(error))
            { throw FrameFailure(); }
            return ParseResult(payload, originalRequest);
        }
        finally { if (payload is not null) CryptographicOperations.ZeroMemory(payload); }
    }

    private static bool StreamFailure(Exception error) => error is IOException or ArgumentException or
        InvalidOperationException or NotSupportedException or OperationCanceledException;
    private static bool LowerHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';
    private static InvalidDataException Failure() => new(Invalid);
    private static InvalidDataException FrameFailure() => new(InvalidFrame);
    private static void CheckPayload(int length) { if (length is < 1 or > MaximumHandshakeBytes) throw Failure(); }
    private static void Object(JsonElement value) { if (value.ValueKind != JsonValueKind.Object) throw Failure(); }
    private static void Closed(JsonElement value, HashSet<string> allowed)
    {
        Object(value);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in value.EnumerateObject())
            if (!seen.Add(member.Name) || !allowed.Contains(member.Name)) throw Failure();
    }
    private static string RequiredString(JsonElement value, string name) => OptionalString(value, name) ?? throw Failure();
    private static string? OptionalString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var member)) return null;
        if (member.ValueKind != JsonValueKind.String) throw Failure();
        return member.GetString();
    }
    private static int Integer(JsonElement value, string name) =>
        value.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.Number &&
        member.TryGetInt32(out var number) ? number : throw Failure();
    private static long Long(JsonElement value, string name) =>
        value.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.Number &&
        member.TryGetInt64(out var number) ? number : throw Failure();
    private static long? OptionalLong(JsonElement value, string name) => value.TryGetProperty(name, out _) ? Long(value, name) : null;
    private static bool Boolean(JsonElement value, string name) =>
        value.TryGetProperty(name, out var member) && member.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? member.GetBoolean() : throw Failure();
    private static bool? OptionalBoolean(JsonElement value, string name) => value.TryGetProperty(name, out _) ? Boolean(value, name) : null;
}
