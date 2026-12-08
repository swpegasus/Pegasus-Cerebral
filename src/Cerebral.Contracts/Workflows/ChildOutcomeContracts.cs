using System.Text;
using System.Text.Json;

namespace Cerebral.Contracts.Workflows;

/// <summary>Value-only current terminal reference. Neither handles nor pages grant authority.</summary>
public sealed record ChildOutcomeHandle(string RunId, long Revision, string OutcomeSha256);
public sealed record ChildOutcomeRequest(string RunId, long Revision, string OutcomeSha256, int Offset, int Limit = 4096);
public sealed record ChildOutcomePage(int Offset, int Limit, int TotalBytes, string Json, int? NextOffset, bool Truncated);
public sealed record ChildOutcomeRead(int SchemaVersion, string Disposition, string ParentRunId,
    ChildOutcomeHandle Requested, ChildOutcomeHandle? Current, WorkflowStatus? Status, ChildOutcomePage? Page);

public static class ChildOutcomeContract
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public const string CommandId = "cerebral.host:child-result";
    public const int Version = 1;
    public const int MinimumPageBytes = 4, MaximumPageBytes = 16384;
    public const int MaximumOutcomeBytes = WorkflowContract.MaximumStateBytes + 6 * 8192 + 2048;

    // Pure slicing used by the real reader; it confers no identity/authority.
    public static ChildOutcomePage CreatePage(byte[] bytes, int offset, int limit)
    {
        if (bytes.Length is < 1 or > MaximumOutcomeBytes || offset < 0 || offset > bytes.Length ||
            limit is < MinimumPageBytes or > MaximumPageBytes ||
            offset < bytes.Length && (bytes[offset] & 0xc0) == 0x80)
            throw new ArgumentException("Child page bounds/UTF8 boundary invalid.");
        var end = checked((int)Math.Min(bytes.Length, (long)offset + limit));
        while (end < bytes.Length && (bytes[end] & 0xc0) == 0x80) end--;
        if (end == offset && end < bytes.Length) throw new InvalidDataException("No child page progress.");
        var fragment = new UTF8Encoding(false, true).GetString(bytes, offset, end - offset);
        var more = end < bytes.Length;
        return new(offset, limit, bytes.Length, fragment, more ? end : null, more);
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Child outcome data must be an object.");
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
            if (!seen.Add(property.Name) || !names.Contains(property.Name, StringComparer.Ordinal) || !result.TryAdd(property.Name, property.Value))
                throw new InvalidDataException("Child outcome fields are ambiguous or unmapped.");
        if (result.Count != names.Length) throw new InvalidDataException("Child outcome fields are missing.");
        return result;
    }
    private static string Text(JsonElement value, int maximum)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text ||
            text.Length > maximum || text.Any(char.IsControl) || text.Any(char.IsWhiteSpace))
            throw new InvalidDataException("Child outcome identity is invalid.");
        return text;
    }
    private static long Number(JsonElement value, long minimum, long maximum)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var result) || result < minimum || result > maximum)
            throw new InvalidDataException("Child outcome number is invalid.");
        return result;
    }
    private static string Digest(JsonElement value)
    {
        var text = Text(value, 64);
        if (text.Length != 64 || text.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("Child outcome digest is invalid.");
        return text;
    }
    private static ChildOutcomeHandle Handle(JsonElement value)
    {
        var fields = Fields(value, "runId", "revision", "outcomeSha256");
        return new(Text(fields["runId"], 128), Number(fields["revision"], 1, long.MaxValue), Digest(fields["outcomeSha256"]));
    }
    public static ChildOutcomeRequest ParseRequest(JsonElement value)
    {
        var fields = Fields(value, "runId", "revision", "outcomeSha256", "offset", "limit");
        return new(Text(fields["runId"], 128), Number(fields["revision"], 1, long.MaxValue), Digest(fields["outcomeSha256"]),
            (int)Number(fields["offset"], 0, MaximumOutcomeBytes), (int)Number(fields["limit"], MinimumPageBytes, MaximumPageBytes));
    }
    public static ChildOutcomeRead ParseRead(JsonElement value)
    {
        var fields = Fields(value, "schemaVersion", "disposition", "parentRunId", "requested", "current", "status", "page");
        _ = Number(fields["schemaVersion"], Version, Version);
        var disposition = Text(fields["disposition"], 16);
        if (disposition is not ("page" or "stale")) throw new InvalidDataException("Child outcome disposition is invalid.");
        var parent = Text(fields["parentRunId"], 128);
        var requested = Handle(fields["requested"]);
        var current = fields["current"].ValueKind == JsonValueKind.Null ? null : Handle(fields["current"]);
        WorkflowStatus? status = null;
        if (fields["status"].ValueKind != JsonValueKind.Null)
        {
            var name = Text(fields["status"], 16);
            if (!Enum.TryParse<WorkflowStatus>(name, false, out var parsed) ||
                parsed is not (WorkflowStatus.Completed or WorkflowStatus.Failed or WorkflowStatus.Cancelled) ||
                Enum.GetName(parsed) != name) throw new InvalidDataException("Child outcome status is invalid.");
            status = parsed;
        }
        if (current is null || current.RunId != requested.RunId || status is null)
            throw new InvalidDataException("Child outcome current identity is unavailable.");
        if (disposition == "stale")
        {
            if (fields["page"].ValueKind != JsonValueKind.Null || current == requested)
                throw new InvalidDataException("Stale child outcome contains bytes or unchanged identity.");
            return new(Version, disposition, parent, requested, current, status, null);
        }
        if (current != requested) throw new InvalidDataException("Child outcome page substituted an identity.");
        var page = Fields(fields["page"], "offset", "limit", "totalBytes", "json", "nextOffset", "truncated");
        var offset = (int)Number(page["offset"], 0, MaximumOutcomeBytes);
        var limit = (int)Number(page["limit"], MinimumPageBytes, MaximumPageBytes);
        var total = (int)Number(page["totalBytes"], 1, MaximumOutcomeBytes);
        if (page["json"].ValueKind != JsonValueKind.String || page["json"].GetString() is not { } json || json.Contains('\0'))
            throw new InvalidDataException("Child outcome fragment is invalid.");
        var bytes = StrictUtf8.GetByteCount(json);
        var next = page["nextOffset"].ValueKind == JsonValueKind.Null ? (int?)null :
            (int)Number(page["nextOffset"], 1, MaximumOutcomeBytes);
        if (page["truncated"].ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Child outcome truncation must be explicit.");
        var truncated = page["truncated"].GetBoolean();
        if (offset > total || bytes > limit || bytes > total - offset ||
            (offset < total && bytes < 1) || truncated != (offset + bytes < total) ||
            next != (truncated ? offset + bytes : null))
            throw new InvalidDataException("Child outcome fragment bounds are inconsistent.");
        return new(Version, disposition, parent, requested, current, status, new(offset, limit, total, json, next, truncated));
    }
}
