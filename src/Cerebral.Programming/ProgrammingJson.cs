using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Cerebral.Programming;

// Every serializer that can encounter package-owned types owns fresh metadata state.
// Matching wire settings is separate from the collectible-lifetime qualification.
internal static class ProgrammingJson
{
    internal static readonly JsonSerializerOptions Outward = Create();

    internal static JsonSerializerOptions Create(Action<JsonSerializerOptions>? configure = null)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        var converter = new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true, TypeInfoResolver = resolver, Converters = { converter }
        };
        configure?.Invoke(options);
        if (!ReferenceEquals(options.TypeInfoResolver, resolver) || options.Converters.Count != 1 ||
            !ReferenceEquals(options.Converters[0], converter))
            throw new InvalidOperationException("Programming serializers must retain their own resolver and converter.");
        options.MakeReadOnly();
        return options;
    }

    // Keep the former indented Web serialization even for an existing JsonElement:
    // returning it directly could change whitespace, escaping or numeric wire bytes.
    internal static string Serialize(object? value) => JsonSerializer.Serialize(value, Outward);
    internal static byte[] Utf8(object? value) => JsonSerializer.SerializeToUtf8Bytes(value, Outward);
    internal static JsonElement Element(object? value) => JsonSerializer.SerializeToElement(value, Outward).Clone();
}
