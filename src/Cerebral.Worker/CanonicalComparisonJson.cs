using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Worker;

/// <summary>Bounded host-issued comparison tokens. Object names are ordinally sorted;
/// array order and the saved JSON number representation are retained.</summary>
internal static class CanonicalComparisonJson
{
    /// <summary>Guarded edits refuse JSON that a typed read would silently drop or normalize.
    /// Both reads must occur under the caller's store lock; this method does not repair a row.</summary>
    internal static void RequireLosslessRow<T>(StateStore store, string kind, string id, T typed,
        int maximumBytes, int maximumDepth, int maximumNodes) where T : class
    {
        var raw = store.Get<JsonElement>(kind, id);
        if (raw.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The saved comparison row is missing or has an unsupported shape.");
        var error = "The saved comparison row cannot round-trip without losing fields; use normal recovery before editing.";
        var rawBytes = Encode(raw, maximumBytes, maximumDepth, maximumNodes, error, error, error);
        var typedBytes = Encode(CerebralJson.Element(typed), maximumBytes, maximumDepth, maximumNodes,
            error, error, error);
        if (!rawBytes.AsSpan().SequenceEqual(typedBytes)) throw new InvalidDataException(error);
    }

    internal static byte[] Encode(JsonElement value, int maximumBytes, int maximumDepth, int maximumNodes,
        string structureError, string sizeError, string duplicateError)
    {
        if (maximumBytes < 1 || maximumDepth < 0 || maximumNodes < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            var nodes = 0;
            Write(value, 0);
            writer.Flush();
            void Write(JsonElement item, int depth)
            {
                if (depth > maximumDepth || ++nodes > maximumNodes)
                    throw new InvalidDataException(structureError);
                if (item.ValueKind == JsonValueKind.Object)
                {
                    var fields = item.EnumerateObject().OrderBy(field => field.Name, StringComparer.Ordinal).ToArray();
                    if (fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length)
                        throw new InvalidDataException(duplicateError);
                    writer.WriteStartObject();
                    foreach (var field in fields) { writer.WritePropertyName(field.Name); Write(field.Value, depth + 1); }
                    writer.WriteEndObject();
                }
                else if (item.ValueKind == JsonValueKind.Array)
                {
                    writer.WriteStartArray();
                    foreach (var child in item.EnumerateArray()) Write(child, depth + 1);
                    writer.WriteEndArray();
                }
                else item.WriteTo(writer);
                if (output.Length > maximumBytes) throw new InvalidDataException(sizeError);
            }
        }
        if (output.Length > maximumBytes) throw new InvalidDataException(sizeError);
        return output.ToArray();
    }

    internal static string DomainHash(string domain, JsonElement value, int maximumBytes, int maximumDepth,
        int maximumNodes, string structureError, string sizeError, string duplicateError)
    {
        if (string.IsNullOrEmpty(domain) || domain.Any(c => c > 0x7f || char.IsControl(c)))
            throw new ArgumentException("A fixed ASCII comparison domain is required.", nameof(domain));
        var canonical = Encode(value, maximumBytes, maximumDepth, maximumNodes, structureError, sizeError, duplicateError);
        var prefix = Encoding.ASCII.GetBytes(domain + "\n");
        var input = new byte[checked(prefix.Length + canonical.Length)];
        prefix.CopyTo(input, 0); canonical.CopyTo(input, prefix.Length);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }
}
