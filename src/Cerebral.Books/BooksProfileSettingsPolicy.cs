using System.Text;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Books;

/// <summary>
/// Pure adapter for the existing agent-profile Books value. The parent owns identity, CAS and
/// persistence; this policy never saves settings or changes a Book Bible.
/// </summary>
public sealed class BooksProfileSettingsPolicy : IPluginSettingsPolicy
{
    public const string PluginId = "pegasus.books";
    public const int SettingsVersion = 1;
    public const int ProfileContractVersion = 1;
    public const int MinimumContextTargetBytes = 512;
    public const int MaximumContextTargetBytes = 24 * 1024;
    public const int DefaultPersonalityContextTargetBytes = 2 * 1024;
    public const int DefaultSituationalContextTargetBytes = 16 * 1024;
    public const string PersonalityField = "personalityContextTargetBytes";
    public const string SituationalField = "situationalContextTargetBytes";
    public const string CompatibilityField = "profileContractVersion";

    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Optional fields retain the legacy defaults; declaring a schema does not write them.</summary>
    public static ServicePluginPortableSettings PortableSchema() => new()
    {
        Version = SettingsVersion,
        Fields =
        [
            new() { Name = PersonalityField, Type = "integer", Minimum = MinimumContextTargetBytes, Maximum = MaximumContextTargetBytes },
            new() { Name = SituationalField, Type = "integer", Minimum = MinimumContextTargetBytes, Maximum = MaximumContextTargetBytes },
            new() { Name = CompatibilityField, Type = "integer", Minimum = ProfileContractVersion, Maximum = ProfileContractVersion }
        ]
    };

    public static JsonElement Defaults() => JsonSerializer.SerializeToElement(new
    {
        personalityContextTargetBytes = DefaultPersonalityContextTargetBytes,
        situationalContextTargetBytes = DefaultSituationalContextTargetBytes,
        profileContractVersion = ProfileContractVersion
    });

    public PluginSettingsAdmission Admit(PluginSettingsDocument incoming, JsonElement? currentValues, bool portable)
    {
        try
        {
            RequireDocument(incoming);
            return new(true, SettingsVersion, Merge(incoming.Values, currentValues, portable));
        }
        catch (Exception error) when (UnsupportedInput(error))
        {
            // Report a stable classification, never the unrecognized/private input value.
            return new(false, SettingsVersion, JsonSerializer.SerializeToElement(new { }), "books-profile-settings-unsupported");
        }
    }

    public PluginSettingsProjection ExportPortable(PluginSettingsDocument current)
    {
        RequireDocument(current);
        var values = ReadValues(current.Values);
        var known = values.Where(item => KnownName(item.Key) is not null)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        return new(SettingsVersion, Encode(known), values.Count - known.Count);
    }

    /// <summary>
    /// Overlay only this plugin's draft value. Unrelated plugins and future profile fields survive.
    /// The returned profile must still pass the parent's normal validation and single Save.
    /// </summary>
    public static JsonElement ProjectProfileDraft(JsonElement currentProfile, JsonElement editedValues)
    {
        var profile = ReadObject(currentProfile);
        var backingNames = profile.Keys.Where(name =>
            string.Equals(name, "pluginSettings", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (backingNames.Length > 1) throw Unsupported();
        var backingName = backingNames.FirstOrDefault() ?? "pluginSettings";
        var settings = profile.TryGetValue(backingName, out var existingSettings)
            ? ReadObject(existingSettings) : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        JsonElement? currentBooks = settings.TryGetValue(PluginId, out var value) ? value : null;
        settings[PluginId] = Merge(editedValues, currentBooks, portable: false);
        profile[backingName] = JsonSerializer.SerializeToElement(settings);
        return JsonSerializer.SerializeToElement(profile);
    }

    private static void RequireDocument(PluginSettingsDocument document)
    {
        if (document.PluginId != PluginId || document.Scope != SettingsPreferenceContract.AgentScope ||
            string.IsNullOrWhiteSpace(document.ScopeId) || document.ScopeId.Contains('\0') ||
            document.SettingsVersion is not (null or SettingsVersion))
            throw Unsupported();

        // Null/null is the common contract's retained, unversioned agent-settings envelope.
        if (document.SettingsVersion is null
            ? document.SourcePackageVersion is not null
            : !PluginVersion.TryParse(document.SourcePackageVersion, out _))
            throw Unsupported();
    }

    private static JsonElement Merge(JsonElement incoming, JsonElement? current, bool portable)
    {
        var values = current is { } saved ? ReadValues(saved)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var edits = ReadValues(incoming);
        foreach (var (name, value) in edits)
        {
            // Unknown fields may be retained locally, but this version cannot attest portability.
            if (portable && KnownName(name) is null) throw Unsupported();
            values[name] = value;
        }
        return Encode(values);
    }

    private static Dictionary<string, JsonElement> ReadValues(JsonElement raw)
    {
        Bound(raw);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in raw.EnumerateObject())
        {
            var known = KnownName(property.Name);
            var name = known ?? property.Name;
            // Legacy runtime decoding was case-insensitive. Canonicalize recognized names, but
            // reject duplicate aliases instead of allowing the order to choose a preference.
            if (!values.TryAdd(name, property.Value.Clone())) throw Unsupported();
            if (known is null) continue;
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var integer))
                throw Unsupported();
            if (known == CompatibilityField)
            {
                if (integer != ProfileContractVersion) throw Unsupported();
            }
            else if (integer is < MinimumContextTargetBytes or > MaximumContextTargetBytes)
                throw Unsupported();
        }
        return values;
    }

    private static Dictionary<string, JsonElement> ReadObject(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) throw Unsupported();
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in raw.EnumerateObject())
            if (!values.TryAdd(property.Name, property.Value.Clone())) throw Unsupported();
        return values;
    }

    private static JsonElement Encode(Dictionary<string, JsonElement> values)
    {
        var result = JsonSerializer.SerializeToElement(values);
        Bound(result);
        return result;
    }

    private static void Bound(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object ||
            Utf8.GetByteCount(raw.GetRawText()) > SettingsPreferenceContract.MaximumAgentValuesUtf8Bytes)
            throw Unsupported();
    }

    private static string? KnownName(string name)
    {
        foreach (var field in new[] { PersonalityField, SituationalField, CompatibilityField })
            if (string.Equals(name, field, StringComparison.OrdinalIgnoreCase)) return field;
        return null;
    }

    private static bool UnsupportedInput(Exception error) =>
        error is InvalidDataException or InvalidOperationException or ArgumentException or JsonException;

    private static InvalidDataException Unsupported() =>
        new("These Books profile preferences are unsupported. Existing settings are preserved.");
}
