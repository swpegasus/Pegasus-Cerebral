using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Cerebral.Client;
using Cerebral.Contracts.ModelOperations;
using Cerebral.Core;
using Cerebral.Worker;
using Cerebral.Worker.ModelOperations;

public static class CommandChecks
{
    public static async Task<int> RunAsync(string scratch)
    {
        var passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); passed++; }
        async Task Refuse(Func<Task> action)
        {
            try { await action(); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException) { passed++; return; }
            throw new Exception("Expected typed command refusal.");
        }
        var state = new StateStore(Path.Combine(scratch, "commands"));
        var modelRoot = Path.Combine(scratch, "command-models"); Directory.CreateDirectory(modelRoot);
        var catalog = new ModelOperationCatalogStore(state, "worker-fixture", modelRoot);
        var jobs = new ModelOperationJobs(state, new QueuedAdmission(), new EventHub());
        var artifacts = new ModelOperationArtifactStore(state, "worker-fixture");
        var sharedAdmission = new WorkerModelOperationAdmission(new NoActivationHost(), (_, _) => null);
        var commands = new ModelOperationCommandService(catalog, jobs, artifacts, sharedAdmission);
        var listed = (ModelOperationCatalog)await commands.ExecuteAsync("models.operations.list", CerebralJson.Element(new { }), "profile-one", default);
        Check(listed.Models.Count == 0, "Empty operation catalog invents no qualified runtime.");
        var status = (ModelOperationResourceStatus)await commands.ExecuteAsync("models.operations.status", CerebralJson.Element(new { }), null, default);
        Check(!status.ResidencyBlocked && status.Instances.Count == 0 && status.NativeRecovery.Count == 0, "Empty operation resource status has no invented occupant.");
        await Refuse(() => commands.ExecuteAsync("models.operations.status", CerebralJson.Element(new { }), "profile-one", default));
        await Refuse(() => commands.ExecuteAsync("models.operations.reconcile", CerebralJson.Element(new { instanceId = "unknown" }), "profile-one", default));
        await Refuse(() => commands.ExecuteAsync("models.operations.import", CerebralJson.Element(new { path = "unselected", expectedSha256 = new string('a', 64) }), "profile-one", default));
        var input = new ModelOperationInput("image", new("worker-fixture", "input-job", "input-effect", "input-artifact", 1,
            "image/png", "cerebral.image.preview/1", "image", 70, new string('a', 64)));
        var request = new ModelOperationSubmissionRequest(1, "command-request", "model-fixture", ModelOperationContract.ImageTo3D,
            [new("item", [input], new())]);
        var submitted = (ModelOperationBatchStatus)await commands.ExecuteAsync("models.operations.submit", CerebralJson.Element(request), "profile-one", default);
        Check(submitted.OwnerProfileId == "profile-one" && submitted.State == "queued", "Caller scope comes from authenticated dispatch context.");
        await Refuse(() => commands.ExecuteAsync("models.operations.get", CerebralJson.Element(new { id = submitted.Id }), "profile-two", default));
        await Refuse(() => commands.ExecuteAsync("models.operations.get", CerebralJson.Element(new { id = submitted.Id, requestId = request.RequestId }), "profile-one", default));
        var history = (IReadOnlyList<ModelOperationBatchStatus>)await commands.ExecuteAsync("models.operations.history", CerebralJson.Element(new { }), "profile-two", default);
        Check(history.Count == 0, "A foreign profile history cannot list another profile batch.");
        var canceled = (ModelOperationBatchStatus)await commands.ExecuteAsync("models.operations.cancel", CerebralJson.Element(new { id = submitted.Id }), "profile-one", default);
        Check(canceled.State == "cancelled", "Typed cancellation uses the durable shared queue.");

        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l1sAAAAASUVORK5CYII=");
        var info = await artifacts.CommitAsync("command-image", "input-job", "input-effect", "profile-one", "preview",
            "image/png", "cerebral.image.preview/1", png.Length, Convert.ToHexStringLower(SHA256.HashData(png)), new MemoryStream(png));
        var reference = (ModelOperationArtifactReference)await commands.ExecuteAsync("resources.model-artifacts.describe",
            CerebralJson.Element(new { id = info.Id, revision = info.Revision }), "profile-one", default);
        Check(reference.ArtifactId == info.Id && reference.Bytes == png.Length && reference.Role == info.Role,
            "Artifact command returns the existing client exact reference contract.");
        await Refuse(() => commands.ExecuteAsync("resources.model-artifacts.describe",
            CerebralJson.Element(new { id = info.Id, revision = info.Revision }), "profile-two", default));
        var client = new ModelOperationClient(async (command, token) => CommandResult.Ok(
            await commands.ExecuteAsync(command.Operation, command.Arguments, "profile-one", token)),
            new("fixture-owner", 1), () => true);
        using var downloaded = new MemoryStream();
        await client.DownloadAsync(reference, downloaded);
        Check(downloaded.ToArray().SequenceEqual(png), "Existing client verifies typed artifact metadata/range bytes end-to-end within fixture.");

        var field = typeof(CommandDispatcher).GetField("ModelOperationCommands", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new Exception("Typed model command catalog missing.");
        var descriptors = (IReadOnlyList<WorkerWorkflows.OperationDescriptor>)field.GetValue(null)!;
        Check(descriptors.Count == 12 && descriptors.Select(x => x.Id).Distinct().Count() == 12, "Closed typed command catalog has unique routes.");
        Check(descriptors.Where(x => x.Id is "models.operations.status" or "models.operations.reconcile" or "models.operations.import").All(x => x.OwnerOnly),
            "Owner-only recovery/import/status remain owner-only in discovery.");
        var schema = descriptors.Single(x => x.Id == "models.operations.submit").InputSchema;
        Check(schema.GetProperty("$defs").TryGetProperty("sampler", out _) &&
            schema.GetProperty("additionalProperties").GetBoolean() == false, "Embedded options references resolve at document root with closed outer fields.");
        return passed;
    }

    private sealed class QueuedAdmission : IModelOperationJobAdmission
    {
        public void ValidateSubmission(ModelOperationSubmissionRequest value, string? owner) => ModelOperationContract.Validate(value);
        public Task<IModelOperationExecutionLease> PrepareAsync(ModelOperationSubmissionRequest batch, ModelOperationSubmissionItem item,
            ModelOperationItemStatus identity, string? owner, CancellationToken token) => throw new Exception("Command fixtures must not execute models.");
    }

    private sealed class NoActivationHost : IWorkerModelOperationHost
    {
        public string WorkerInstallationId => "worker-fixture";
        public bool HasUnreconciledResidency => false;
        public Task<IModelOperationResidentMemory> ReserveAsync(ModelOperationMemoryDemand demand, CancellationToken token) => throw new Exception("No handler is qualified.");
        public void Remember(ModelOperationRuntimeBinding binding, ModelOperationMemoryDemand demand, string state) => throw new NotSupportedException();
        public void ForgetConfirmed(ModelOperationRuntimeBinding binding) => throw new NotSupportedException();
    }
}
