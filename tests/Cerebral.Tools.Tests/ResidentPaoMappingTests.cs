using System.Text.Json;
using Cerebral.Core;
using Cerebral.Tools;

internal static class ResidentPaoMappingTests
{
    public static void Run(Action<bool, string> check)
    {
        static JsonElement Map(string json, string? cwd = null)
        {
            using var input = JsonDocument.Parse(json);
            return CerebralJson.Element(UnifiedPaoRequest.From(input.RootElement, cwd));
        }

        var ordinary = Map("{\"op\":\"stat\",\"src\":\"example.txt\"}");
        check(ordinary.GetProperty("system").ValueKind == JsonValueKind.False &&
            !ordinary.GetProperty("arg").TryGetProperty("system", out _),
            "omitted system intent remains an ordinary top-level routing choice");

        foreach (var requested in new[] { false, true })
        {
            var output = Map("{\"op\":\"stat\",\"src\":\"example.txt\",\"system\":" +
                (requested ? "true" : "false") + "}");
            check(output.GetProperty("system").GetBoolean() == requested &&
                !output.GetProperty("arg").TryGetProperty("system", out _) &&
                !output.TryGetProperty("connectionAuthority", out _) &&
                !output.TryGetProperty("applicationAuthority", out _),
                "explicit system intent is routed separately and never manufactures authority");
        }

        foreach (var invalid in new[] { "\"true\"", "1", "null", "{}", "[]" })
        {
            var refused = false;
            try { _ = Map("{\"op\":\"stat\",\"system\":" + invalid + "}"); }
            catch (ArgumentException error) { refused = error.Message == "PAO system intent must be a JSON boolean."; }
            check(refused, "nonboolean system intent is refused before producing an operation frame");
        }

        foreach (var field in new[] { "root", "root_code", "credential", "credentialSha256", "pathRoots",
            "connectionAuthority", "applicationAuthority", "residentApplicationAuthority" })
        {
            var refused = false;
            try { _ = Map("{\"op\":\"stat\",\"" + field + "\":\"fixture-untrusted-authority\"}"); }
            catch (UnauthorizedAccessException) { refused = true; }
            check(refused, "caller-supplied authorization material is refused before producing an operation frame");
        }

        foreach (var duplicate in new[]
        {
            "{\"op\":\"stat\",\"op\":\"rm\"}",
            "{\"op\":\"stat\",\"system\":false,\"system\":true}",
            "{\"op\":\"stat\",\"rid\":\"first\",\"rid\":\"second\"}"
        })
        {
            var refused = false;
            try { _ = Map(duplicate); }
            catch (ArgumentException error) { refused = error.Message == "PAO argument fields must be unique."; }
            check(refused, "duplicate operation, routing or idempotency fields are refused before mapping");
        }

        var preserved = Map("{\"op\":\"dotnet_build\",\"src\":\"Sample.csproj\",\"arg\":[\"--no-restore\"]," +
            "\"rid\":\"fixture-rid\",\"detail\":true,\"system\":false}", "fixture-working-directory");
        check(preserved.GetProperty("op").GetString() == "dotnet" &&
            preserved.GetProperty("arg").GetProperty("op").GetString() == "build" &&
            preserved.GetProperty("arg").GetProperty("src").GetString() == "Sample.csproj" &&
            preserved.GetProperty("arg").GetProperty("arg0").GetString() == "--no-restore" &&
            preserved.GetProperty("rid").GetString() == "fixture-rid" &&
            preserved.GetProperty("cwd").GetString() == "fixture-working-directory" &&
            preserved.GetProperty("detail").GetBoolean(),
            "separating system intent preserves operation arguments, request identity and working-directory behavior");
    }
}
