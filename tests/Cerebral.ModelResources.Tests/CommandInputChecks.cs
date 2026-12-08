using System.Text.Json;
using Cerebral.Worker.ModelOperations;

static class CommandInputChecks
{
    internal static int Run()
    {
        var checks = 0;
        void Refuse(string json, Action<JsonElement> action)
        {
            using var document = JsonDocument.Parse(json);
            try { action(document.RootElement); } catch (ArgumentException) { checks++; return; }
            throw new Exception("Invalid command shape accepted: " + json);
        }
        Refuse("{\"id\":\"one\",\"id\":\"two\"}", x => ModelOperationCommandInput.Fields(x, ["id"], ["id"]));
        Refuse("{\"id\":\"one\",\"ownerProfileId\":\"other\"}", x => ModelOperationCommandInput.Fields(x, ["id"], ["id"]));
        Refuse("{}", x => ModelOperationCommandInput.Fields(x, ["id"], ["id"]));
        Refuse("{\"id\":\"../foreign\"}", x => ModelOperationCommandInput.Id(x, "id"));
        Refuse("{\"revision\":1.5}", x => ModelOperationCommandInput.Integer(x, "revision", 1, int.MaxValue));
        Refuse("{\"count\":262145}", x => ModelOperationCommandInput.Integer(x, "count", 1, 262144));
        Refuse("{\"offset\":-1}", x => ModelOperationCommandInput.Long(x, "offset", 0, long.MaxValue));
        using var valid = JsonDocument.Parse("{\"id\":\"one-1\",\"revision\":1,\"offset\":0,\"count\":12}");
        ModelOperationCommandInput.Fields(valid.RootElement, ["id", "revision", "offset", "count"], ["id", "revision", "offset", "count"]);
        if (ModelOperationCommandInput.Id(valid.RootElement, "id") != "one-1") throw new Exception("Valid exact identifier changed.");
        return checks + 1;
    }
}
