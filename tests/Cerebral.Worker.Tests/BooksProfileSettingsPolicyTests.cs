using System.Text;
using System.Text.Json;
using Cerebral.Books;
using Cerebral.Core;

namespace Cerebral.Worker.Tests;

/// <summary>Pure policy checks. No profile/database save, Book Bible, UI, filesystem or model call.</summary>
public static class BooksProfileSettingsPolicyTests
{
    public static int Run()
    {
        var count = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("FAIL: " + label);
            count++;
            Console.WriteLine("PASS: " + label);
        }
        static JsonElement Json(string value)
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.Clone();
        }
        static PluginSettingsDocument Document(JsonElement value, int? version = 1,
            string? package = "1.11.6", string scope = "agent", string? scopeId = "book-helper",
            string pluginId = "pegasus.books") => new(pluginId, scope, scopeId, package, version, value);
        static bool Same(JsonElement first, JsonElement second) => JsonElement.DeepEquals(first, second);
        var policy = new BooksProfileSettingsPolicy();
        var defaults = BooksProfileSettingsPolicy.Defaults();
        Check(defaults.GetProperty("personalityContextTargetBytes").GetInt32() == 2048 &&
              defaults.GetProperty("situationalContextTargetBytes").GetInt32() == 16384 &&
              defaults.GetProperty("profileContractVersion").GetInt32() == 1, "legacy defaults and compatibility marker are unchanged");
        var declaration = BooksProfileSettingsPolicy.PortableSchema();
        var schema = ServicePluginPortableSettingsPolicy.Freeze("pegasus.books", "1.11.6", declaration);
        Check(schema.Version == 1 && schema.Fields.Count == 3 &&
              schema.Fields.All(field => field.Type == "integer" && !field.Required), "common declaration accepts three optional integer fields");
        Check(schema.Fields[0].Minimum == 512 && schema.Fields[0].Maximum == 24576 &&
              schema.Fields[1].Minimum == 512 && schema.Fields[1].Maximum == 24576 &&
              schema.Fields[2].Minimum == 1 && schema.Fields[2].Maximum == 1, "context bounds and compatibility version are closed");
        declaration.Fields.Clear();
        Check(BooksProfileSettingsPolicy.PortableSchema().Fields.Count == 3, "schema callers cannot mutate later declarations");

        foreach (var boundary in new[] { 512, 24576 })
        foreach (var portable in new[] { false, true })
        {
            var wanted = Json($"{{\"personalityContextTargetBytes\":{boundary},\"situationalContextTargetBytes\":{boundary},\"profileContractVersion\":1}}");
            var admitted = policy.Admit(Document(wanted), null, portable);
            Check(admitted.Accepted && admitted.SettingsVersion == 1 && Same(admitted.Values, wanted), "inclusive context boundary admitted without effects");
        }
        var legacyValues = Json("{\"personalityContextTargetBytes\":2048,\"situationalContextTargetBytes\":16384}");
        var legacy = policy.Admit(Document(legacyValues, null, null), null, false);
        Check(legacy.Accepted && Same(legacy.Values, legacyValues) && !legacy.Values.TryGetProperty("profileContractVersion", out _),
            "unversioned profile value remains in its existing shape without a marker write");
        var empty = policy.Admit(Document(Json("{}"), null, null), null, false);
        Check(empty.Accepted && Same(empty.Values, Json("{}")), "absent fields keep runtime defaults without injecting stored values");
        var aliases = policy.Admit(Document(Json("{\"PersonalityContextTargetBytes\":4096,\"SituationalContextTargetBytes\":8192,\"ProfileContractVersion\":1}")), null, false);
        Check(aliases.Accepted && aliases.Values.GetProperty("personalityContextTargetBytes").GetInt32() == 4096,
            "legacy case-insensitive preference decoding remains compatible");

        foreach (var value in new[] { "511", "24577", "-1", "2147483648", "512.5", "\"2048\"", "null", "true" })
        foreach (var name in new[] { "personalityContextTargetBytes", "situationalContextTargetBytes" })
            Check(!policy.Admit(Document(Json($"{{\"{name}\":{value}}}")), null, false).Accepted,
                "invalid context integer is rejected");
        foreach (var value in new[] { "0", "2", "-1", "\"1\"", "null", "true" })
            Check(!policy.Admit(Document(Json($"{{\"profileContractVersion\":{value}}}")), null, false).Accepted,
                "unsupported compatibility marker is rejected");
        foreach (var invalid in new[]
        {
            Document(Json("{}"), scope: "global", scopeId: null),
            Document(Json("{}"), scopeId: null), Document(Json("{}"), scopeId: ""),
            Document(Json("{}"), scopeId: " "), Document(Json("{}"), scopeId: "bad\0id"),
            Document(Json("{}"), pluginId: "another.plugin"),
            Document(Json("{}"), version: 2), Document(Json("{}"), version: 0),
            Document(Json("{}"), package: null), Document(Json("{}"), package: "not-a-version"),
            Document(Json("{}"), version: null), Document(Json("{}"), version: 1, package: null),
            Document(Json("[]")), Document(Json("null")),
            Document(Json("{\"profileContractVersion\":1,\"profileContractVersion\":1}")),
            Document(Json("{\"personalityContextTargetBytes\":2048,\"PersonalityContextTargetBytes\":4096}")),
            Document(Json("{\"future\":1,\"future\":2}"))
        })
            Check(!policy.Admit(invalid, null, false).Accepted, "unsupported envelope or ambiguous value leaves settings unadmitted");

        var current = Json("{\"personalityContextTargetBytes\":2048,\"situationalContextTargetBytes\":16384,\"profileContractVersion\":1,\"future\":{\"private\":\"LOCAL-SENTINEL\",\"items\":[1,null,true]}}");
        var currentText = current.GetRawText();
        foreach (var portable in new[] { false, true })
        {
            var admitted = policy.Admit(Document(Json("{\"personalityContextTargetBytes\":4096}")), current, portable);
            Check(admitted.Accepted && admitted.Values.GetProperty("personalityContextTargetBytes").GetInt32() == 4096 &&
                  admitted.Values.GetProperty("situationalContextTargetBytes").GetInt32() == 16384 &&
                  Same(admitted.Values.GetProperty("future"), current.GetProperty("future")),
                "sparse edit preserves other targets and opaque future local values");
            var projection = policy.ExportPortable(Document(admitted.Values));
            Check(projection.OmittedFields == 1 && projection.Values.EnumerateObject().Count() == 3 &&
                  !projection.Values.GetRawText().Contains("LOCAL-SENTINEL", StringComparison.Ordinal),
                "portable output contains only declared values and reports opaque omissions");
        }
        Check(current.GetRawText() == currentText, "admission does not mutate source JSON");
        var retained = policy.Admit(Document(Json("{}")), current, true);
        Check(retained.Accepted && Same(retained.Values, current), "empty portable input preserves destination preferences");
        var opaque = policy.Admit(Document(Json("{\"future\":\"LOCAL-SENTINEL\"}")), null, false);
        Check(opaque.Accepted && policy.ExportPortable(Document(opaque.Values)).OmittedFields == 1,
            "unknown local values survive and do not silently become portable");
        var rejected = policy.Admit(Document(Json("{\"future\":\"INCOMING-SENTINEL\"}")), current, true);
        Check(!rejected.Accepted && !JsonSerializer.Serialize(rejected).Contains("INCOMING-SENTINEL", StringComparison.Ordinal) &&
              current.GetRawText() == currentText, "unknown portable input is refused without disclosure or destination mutation");
        Check(!policy.Admit(Document(defaults), Json("{\"profileContractVersion\":2}"), true).Accepted,
            "older policy cannot overwrite a future destination contract");

        var profile = Json("{\"id\":\"book-helper\",\"name\":\"Author\",\"modelId\":\"retained-model\",\"capabilities\":[\"book.read\"],\"futureProfile\":{\"shape\":[1,null,{\"keep\":true}]},\"pluginSettings\":{\"pegasus.books\":{\"personalityContextTargetBytes\":2048,\"profileContractVersion\":1,\"future\":{\"retain\":true}},\"other.plugin\":{\"value\":7}}}");
        var profileText = profile.GetRawText();
        var projected = BooksProfileSettingsPolicy.ProjectProfileDraft(profile, Json("{\"situationalContextTargetBytes\":8192}"));
        Check(profile.EnumerateObject().Where(p => p.Name != "pluginSettings").All(p => Same(p.Value, projected.GetProperty(p.Name))),
            "draft overlay preserves identity, grants, model and every unrelated future profile field");
        Check(Same(profile.GetProperty("pluginSettings").GetProperty("other.plugin"), projected.GetProperty("pluginSettings").GetProperty("other.plugin")) &&
              Same(profile.GetProperty("pluginSettings").GetProperty("pegasus.books").GetProperty("future"),
                  projected.GetProperty("pluginSettings").GetProperty("pegasus.books").GetProperty("future")),
            "draft overlay preserves unrelated plugins and unknown Books fields");
        Check(projected.GetProperty("pluginSettings").GetProperty("pegasus.books").GetProperty("situationalContextTargetBytes").GetInt32() == 8192 &&
              profile.GetRawText() == profileText, "draft overlay returns a new aggregate profile without saving or mutating its input");
        var fresh = BooksProfileSettingsPolicy.ProjectProfileDraft(Json("{\"id\":\"new-helper\",\"future\":42}"), defaults);
        Check(fresh.GetProperty("future").GetInt32() == 42 && fresh.GetProperty("pluginSettings").GetProperty("pegasus.books").ValueKind == JsonValueKind.Object,
            "missing backing is added only in the returned parent draft");

        var caseBacking = BooksProfileSettingsPolicy.ProjectProfileDraft(
            Json("{\"id\":\"legacy\",\"PluginSettings\":{\"other.plugin\":{\"retain\":true}}}"), defaults);
        Check(caseBacking.TryGetProperty("PluginSettings", out var preservedBacking) &&
              !caseBacking.TryGetProperty("pluginSettings", out _) &&
              preservedBacking.GetProperty("other.plugin").GetProperty("retain").GetBoolean(),
            "legacy parent backing spelling survives without a competing alias");
        foreach (var malformed in new[] { Json("[]"), Json("{\"pluginSettings\":null}"), Json("{\"pluginSettings\":[]}"),
                     Json("{\"pluginSettings\":{\"pegasus.books\":null}}"), Json("{\"id\":1,\"id\":2}"),
                     Json("{\"pluginSettings\":{},\"PluginSettings\":{}}") })
        {
            var failed = false;
            try { _ = BooksProfileSettingsPolicy.ProjectProfileDraft(malformed, defaults); }
            catch (InvalidDataException) { failed = true; }
            Check(failed, "malformed parent backing is not silently replaced");
        }
        var editRejected = false;
        try { _ = BooksProfileSettingsPolicy.ProjectProfileDraft(profile, Json("{\"profileContractVersion\":2}")); }
        catch (InvalidDataException) { editRejected = true; }
        Check(editRejected && profile.GetRawText() == profileText, "unsupported draft edit preserves complete input profile");

        var oversized = JsonSerializer.SerializeToElement(new { future = new string('x', SettingsPreferenceContract.MaximumAgentValuesUtf8Bytes) });
        Check(!policy.Admit(Document(oversized), null, false).Accepted, "over-limit local document is bounded");
        var pad = SettingsPreferenceContract.MaximumAgentValuesUtf8Bytes - Encoding.UTF8.GetByteCount("{\"future\":\"\"}");
        var atLimit = JsonSerializer.SerializeToElement(new { future = new string('x', pad) });
        Check(Encoding.UTF8.GetByteCount(atLimit.GetRawText()) == SettingsPreferenceContract.MaximumAgentValuesUtf8Bytes &&
              policy.Admit(Document(atLimit), null, false).Accepted, "exact agent document byte boundary is accepted");
        Check(!policy.Admit(Document(Json("{\"profileContractVersion\":1}")), atLimit, false).Accepted,
            "preserving local fields cannot produce an oversized merged result");
        return count;
    }
}
