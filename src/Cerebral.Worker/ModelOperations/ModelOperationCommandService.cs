using System.Text;
using System.Text.Json;
using Cerebral.Contracts.ModelOperations;

namespace Cerebral.Worker.ModelOperations;

/// <summary>Typed internal command routing. The authenticated owner/administration check belongs to
/// CommandDispatcher; caller profile scope is captured there and never accepted from JSON.</summary>
public sealed class ModelOperationCommandService(
    ModelOperationCatalogStore catalog, ModelOperationJobs jobs, ModelOperationArtifactStore artifacts,
    WorkerModelOperationAdmission admission,
    Func<IReadOnlyList<ModelOperationResidencyObservation>>? observeRetained = null, ModelRuntime? nativeRuntime = null,
    Func<ModelOperationCatalogEntry, ModelOperationCatalogEntry>? observeCatalog = null)
{
    public static bool Handles(string operation) => operation.StartsWith("models.operations.", StringComparison.Ordinal) ||
        operation.StartsWith("resources.model-artifacts.", StringComparison.Ordinal);

    public static bool OwnerOnly(string operation) =>
        operation is "models.operations.status" or "models.operations.reconcile" or "models.operations.import";

    public async Task<object> ExecuteAsync(string operation, JsonElement arguments, string? profileId,
        CancellationToken token)
    {
        if (profileId is not null && OwnerOnly(operation))
            throw new UnauthorizedAccessException("This model resource operation requires the authenticated installation owner.");
        token.ThrowIfCancellationRequested();
        switch (operation)
        {
            case "models.operations.list":
                ModelOperationCommandInput.Fields(arguments, [], []);
                return catalog.List(observeCatalog);
            case "models.operations.describe":
                ModelOperationCommandInput.Fields(arguments, ["modelId"], ["modelId"]);
                return catalog.Describe(ModelOperationCommandInput.Id(arguments, "modelId"), observeCatalog);
            case "models.operations.status":
                ModelOperationCommandInput.Fields(arguments, [], []);
                return Status();
            case "models.operations.import":
                ModelOperationCommandInput.Fields(arguments, ["path", "expectedSha256"], ["path", "expectedSha256"]);
                return catalog.Import(ModelOperationCommandInput.Text(arguments, "path", 32768),
                    ModelOperationCommandInput.Text(arguments, "expectedSha256", 64), token);
            case "models.operations.history":
                ModelOperationCommandInput.Fields(arguments, ["limit"], []);
                return jobs.List(profileId, arguments.TryGetProperty("limit", out _) ?
                    ModelOperationCommandInput.Integer(arguments, "limit", 1, 256) : 100);
            case "models.operations.get":
                ModelOperationCommandInput.Fields(arguments, ["id", "requestId"], []);
                var hasId = arguments.TryGetProperty("id", out _);
                if (hasId == arguments.TryGetProperty("requestId", out _))
                    throw new ArgumentException("Select exactly one original batch ID or request ID.");
                return hasId ? jobs.Get(ModelOperationCommandInput.Id(arguments, "id"), profileId) :
                    jobs.GetByRequest(ModelOperationCommandInput.Id(arguments, "requestId"), profileId);
            case "models.operations.request":
                ModelOperationCommandInput.Fields(arguments, ["id"], ["id"]);
                return jobs.GetRequest(ModelOperationCommandInput.Id(arguments, "id"), profileId);
            case "models.operations.submit":
                return jobs.Submit(ModelOperationContract.Read<ModelOperationSubmissionRequest>(
                    Encoding.UTF8.GetBytes(arguments.GetRawText())), profileId);
            case "models.operations.cancel":
                ModelOperationCommandInput.Fields(arguments, ["id"], ["id"]);
                return jobs.Cancel(ModelOperationCommandInput.Id(arguments, "id"), profileId);
            case "models.operations.reconcile":
            {
                ModelOperationCommandInput.Fields(arguments, ["instanceId"], ["instanceId"]);
                var instanceId = ModelOperationCommandInput.Id(arguments, "instanceId");
                using var recoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                recoveryDeadline.CancelAfter(TimeSpan.FromSeconds(45));
                if (nativeRuntime?.ObserveNativeResidencyRecovery().Any(x => x.InstanceId == instanceId) == true)
                {
                    if (!await nativeRuntime.ReconcileNativeResidencyAsync(instanceId, recoveryDeadline.Token).ConfigureAwait(false))
                        throw new InvalidOperationException("Original native cleanup or registered callback settlement remains unconfirmed.");
                    return Status();
                }
                var original = admission.Observe().SingleOrDefault(x => x.Binding.InstanceId == instanceId)
                    ?? throw new InvalidOperationException("The original runtime controller is unavailable; inspect its retained provider recovery journal.");
                await admission.ReconcileAsync(original.Binding, recoveryDeadline.Token).ConfigureAwait(false);
                return Status();
            }
            case "resources.model-artifacts.describe":
                ModelOperationCommandInput.Fields(arguments, ["id", "revision"], ["id", "revision"]);
                return Reference(artifacts.Describe(ModelOperationCommandInput.Id(arguments, "id"),
                    ModelOperationCommandInput.Integer(arguments, "revision", 1, int.MaxValue), profileId));
            case "resources.model-artifacts.read":
                ModelOperationCommandInput.Fields(arguments, ["id", "revision", "offset", "count"],
                    ["id", "revision", "offset", "count"]);
                return await artifacts.ReadAsync(ModelOperationCommandInput.Id(arguments, "id"),
                    ModelOperationCommandInput.Integer(arguments, "revision", 1, int.MaxValue), profileId,
                    ModelOperationCommandInput.Long(arguments, "offset", 0, ModelOperationContract.MaximumArtifactBytes),
                    ModelOperationCommandInput.Integer(arguments, "count", 1, ModelOperationArtifactStore.MaximumRangeBytes), token).ConfigureAwait(false);
            default: throw new ArgumentException("Unknown typed model operation.");
        }
    }

    private ModelOperationResourceStatus Status()
    {
        var values = (observeRetained?.Invoke() ?? []).Concat(admission.Observe())
            .GroupBy(x => x.Binding.InstanceId, StringComparer.Ordinal).Select(group =>
            {
                var records = group.ToArray();
                if (records.Any(x => x.Binding != records[0].Binding))
                    throw new InvalidDataException("Retained residency identities conflict.");
                var selected = records.FirstOrDefault(x => x.State == "unknown") ?? records[^1];
                return new ModelOperationResidentStatus(selected.Binding, selected.State);
            }).ToArray();
        if (values.Length > 256) throw new InvalidOperationException("Residency status exceeds its bounded response.");
        var native = (nativeRuntime?.ObserveNativeResidencyRecovery() ?? [])
            .Select(x => new NativeModelResidencyRecoveryStatus(x.ModelId, x.InstanceId,
                x.AccountingGenerationId, x.AccountingOwnershipId, x.State)).ToArray();
        if (native.Length > 256) throw new InvalidOperationException("Native recovery status exceeds its bounded response.");
        return new(1, values.Length != 0 || native.Length != 0, values) { NativeRecovery = native };
    }

    private static ModelOperationArtifactReference Reference(ModelArtifactInfo value) =>
        new(value.WorkerInstallationId, value.JobId, value.EffectId, value.Id, value.Revision,
            value.MediaType, value.MediaProfile, value.Role, value.Length, value.Sha256);
}
