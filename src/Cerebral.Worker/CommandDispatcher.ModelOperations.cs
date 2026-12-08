using System.Text.Json;
using Cerebral.Core;
using Cerebral.Worker.ModelOperations;

namespace Cerebral.Worker;

public sealed partial class CommandDispatcher
{
    private Task<object> ModelOperationCommandAsync(string operation, JsonElement args, AgentProfile? actor,
        CancellationToken token) =>
        (modelOperations ?? throw new InvalidOperationException("Typed model operations are unavailable on this Worker."))
            .ExecuteAsync(operation, args, actor?.Id, token);

    private static readonly IReadOnlyList<WorkerWorkflows.OperationDescriptor> ModelOperationCommands =
        BuildModelOperationCommands();

    private static IReadOnlyList<WorkerWorkflows.OperationDescriptor> BuildModelOperationCommands()
    {
        object Id() => new { type = "string", minLength = 1, maxLength = 128, pattern = "^[A-Za-z0-9._-]+$" };
        object Integer(long minimum, long maximum) => new { type = "integer", minimum, maximum };
        JsonElement Shape(Dictionary<string, object> properties, params string[] required) =>
            CerebralJson.Element(new { type = "object", additionalProperties = false, properties, required });
        WorkerWorkflows.OperationDescriptor Command(string id, string description, JsonElement schema) =>
            new(id, 1, description, schema, OwnerOnly: ModelOperationCommandService.OwnerOnly(id))
            { RequiredCapabilities = ModelOperationCommandService.OwnerOnly(id) ? [] : ["administration"] };

        var artifact = Shape(new()
        {
            ["workerInstallationId"] = Id(), ["jobId"] = Id(), ["effectId"] = Id(), ["artifactId"] = Id(),
            ["revision"] = Integer(1, int.MaxValue), ["mediaType"] = new { type = "string", @enum = new[] { "image/png", "image/jpeg", "model/gltf-binary" } },
            ["mediaProfile"] = new { type = "string", minLength = 1, maxLength = 128 }, ["role"] = Id(),
            ["bytes"] = Integer(1, Cerebral.Contracts.ModelOperations.ModelOperationContract.MaximumArtifactBytes),
            ["sha256"] = new { type = "string", pattern = "^[0-9a-f]{64}$" }
        }, "workerInstallationId", "jobId", "effectId", "artifactId", "revision", "mediaType", "mediaProfile", "role", "bytes", "sha256");
        var input = Shape(new() { ["role"] = new { type = "string", @enum = new[] { "image", "mesh", "appearance" } }, ["artifact"] = artifact }, "role", "artifact");
        var item = Shape(new()
        {
            ["itemId"] = Id(), ["inputs"] = new { type = "array", minItems = 1, maxItems = 2, items = input },
            ["options"] = ModelOperationCatalogStore.SettingsSchema()
        }, "itemId", "inputs", "options");
        var submit = CerebralJson.Element(new Dictionary<string, object>
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = new Dictionary<string, object>
            {
                ["version"] = new { type = "integer", @const = 1 }, ["requestId"] = Id(), ["modelId"] = Id(),
                ["operation"] = new { type = "string", @enum = new[] { "image_to_3d", "mesh_retexture" } },
                ["items"] = new { type = "array", minItems = 1, maxItems = 64, items = item }
            },
            ["required"] = new[] { "version", "requestId", "modelId", "operation", "items" },
            // Embedded options retain the standalone codec's document-root references.
            ["$defs"] = ModelOperationCatalogStore.SettingsSchema().GetProperty("$defs").Clone()
        });
        var get = CerebralJson.Element(new
        {
            type = "object", additionalProperties = false,
            properties = new Dictionary<string, object> { ["id"] = Id(), ["requestId"] = Id() },
            oneOf = new object[] { new { required = new[] { "id" }, not = new { required = new[] { "requestId" } } },
                new { required = new[] { "requestId" }, not = new { required = new[] { "id" } } } }
        });
        return
        [
            Command("models.operations.list", "Read installed operation models. Catalog declarations do not qualify runtime handlers or memory fit.", Shape(new())),
            Command("models.operations.describe", "Read the selected model declaration and typed settings schema without activating it.", Shape(new() { ["modelId"] = Id() }, "modelId")),
            Command("models.operations.status", "Read exact retained model-operation residency identities. Engine component slots are not inference slots.", Shape(new())),
            Command("models.operations.import", "Admit an exact immutable model package as data. No runtime activation or inferred qualification.", Shape(new()
            { ["path"] = new { type = "string", minLength = 1, maxLength = 32768 }, ["expectedSha256"] = new { type = "string", pattern = "^[0-9a-f]{64}$" } }, "path", "expectedSha256")),
            Command("models.operations.history", "Read model batches scoped to the authenticated caller profile, or all for the installation owner.", Shape(new() { ["limit"] = Integer(1, 256) })),
            Command("models.operations.get", "Read the original accepted batch by exactly one batch ID or request ID. A missing reply never authorizes resubmission.", get),
            Command("models.operations.request", "Read the immutable original batch request under its original caller scope.", Shape(new() { ["id"] = Id() }, "id")),
            Command("models.operations.submit", "Submit one immutable bounded batch through shared qualified resource admission. Manual and automated callers use the same queue.", submit),
            Command("models.operations.cancel", "Request cancellation of the original batch. A request does not prove execution or memory release.", Shape(new() { ["id"] = Id() }, "id")),
            Command("models.operations.reconcile", "Reconcile physical release of an original unknown activation. Active leases cannot be evicted; unknown jobs are never replayed.", Shape(new() { ["instanceId"] = Id() }, "instanceId")),
            Command("resources.model-artifacts.describe", "Read immutable artifact metadata under exact revision and caller scope.", Shape(new()
            { ["id"] = Id(), ["revision"] = Integer(1, int.MaxValue) }, "id", "revision")),
            Command("resources.model-artifacts.read", "Read a bounded committed artifact range under exact revision and caller scope.", Shape(new()
            { ["id"] = Id(), ["revision"] = Integer(1, int.MaxValue), ["offset"] = Integer(0, Cerebral.Contracts.ModelOperations.ModelOperationContract.MaximumArtifactBytes),
              ["count"] = Integer(1, ModelOperationArtifactStore.MaximumRangeBytes) }, "id", "revision", "offset", "count"))
        ];
    }
}
