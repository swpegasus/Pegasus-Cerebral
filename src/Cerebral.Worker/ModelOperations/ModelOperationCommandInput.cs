using System.Text.Json;

namespace Cerebral.Worker.ModelOperations;

/// <summary>Closed transport shape only. IDs and values grant no model, path or caller authority.</summary>
internal static class ModelOperationCommandInput
{
    internal static void Fields(JsonElement value, IReadOnlyList<string> allowed, IReadOnlyList<string> required)
    {
        if (value.ValueKind != JsonValueKind.Object || value.GetRawText().Length > 4 * 1024 * 1024)
            throw new ArgumentException("A bounded model operation object is required.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new ArgumentException("Unexpected or duplicate model operation field.");
        if (required.Any(field => !seen.Contains(field))) throw new ArgumentException("Required model operation field is missing.");
    }

    internal static string Text(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String ||
            property.GetString() is not { } text || string.IsNullOrWhiteSpace(text) || text.Length > maximum || text.Any(char.IsControl))
            throw new ArgumentException("Invalid bounded model operation text field.");
        return text;
    }

    internal static string Id(JsonElement value, string name)
    {
        var text = Text(value, name, 128);
        if (!text.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))
            throw new ArgumentException("Invalid model operation identifier.");
        return text;
    }

    internal static int Integer(JsonElement value, string name, int minimum, int maximum) =>
        checked((int)Long(value, name, minimum, maximum));

    internal static long Long(JsonElement value, string name, long minimum, long maximum)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number ||
            !property.TryGetInt64(out var number) || number < minimum || number > maximum)
            throw new ArgumentException("Invalid bounded model operation integer field.");
        return number;
    }
}
