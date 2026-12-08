using Cerebral.Contracts.ModelOperations;

namespace Cerebral.Worker.ModelOperations;

/// <summary>Host-owned projection only. Paths/executable/image pins never come from model-job JSON.
/// It must match the selected qualification and preserve the existing OCI/path/owner admission.</summary>
internal sealed record TrellisOperationActivation(OciModelContainerSpec Container, string JournalPath,
    Func<ModelOperationInput, string, CancellationToken, Task> SnapshotInput,
    Func<string, string?> OwnerProfileForJob, ModelOperationArtifactStore Artifacts);

/// <summary>Registers a fixed compiled TRELLIS adapter without constructing OCI, accessing files,
/// probing a daemon or allocating a model. Windows keeps a truthful unsupported definition.</summary>
internal static class TrellisOperationHandlerRegistration
{
    internal static TrustedRuntimeDefinition CreateDefinition(string ownerGenerationId, object ownerLifetime,
        Func<bool> ownerCurrentForNewInstances, string runtimeSha256, ModelOperationRuntimeDescriptor descriptor,
        Func<ModelOperationRuntimeBinding, ValidatedRuntimeQualification, TrellisOperationActivation> trustedActivation,
        Func<ModelOperationRuntimeBinding, CancellationToken, Task>? requireLiveDispatch = null,
        Func<ModelOperationRuntimeBinding, CancellationToken, Task<bool>>? confirmFailedFactoryReleased = null)
    {
        ArgumentNullException.ThrowIfNull(trustedActivation);
        var frozen = ModelOperationContract.Freeze(descriptor);
        if (frozen.Profiles.Any(x => x.Mode != "container" || x.Platform != "linux" ||
            x.Operations.Any(op => op is not (ModelOperationContract.ImageTo3D or ModelOperationContract.MeshRetexture))))
            throw new ArgumentException("The compiled TRELLIS definition accepts only its Linux container profiles.");
        return new("cerebral.worker", ownerGenerationId, ownerLifetime, runtimeSha256, frozen, "linux",
            ownerCurrentForNewInstances, Activate)
        {
            RequireLiveDispatchAsync = requireLiveDispatch,
            ConfirmFailedFactoryReleasedAsync = confirmFailedFactoryReleased,
            ConfirmOriginalRuntimeCleanupAsync = RecoverOriginalAsync
        };

        IModelOperationRuntime Activate(ModelOperationRuntimeBinding binding, ValidatedRuntimeQualification qualification)
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("TRELLIS OCI activation requires a qualified Linux Worker.");
            var activation = trustedActivation(binding, qualification);
            var spec = activation.Container;
            if (spec.WorkerInstallationId != binding.WorkerInstallationId || spec.InstanceId != binding.InstanceId ||
                spec.ModelManifestSha256 != qualification.ModelManifestSha256)
                throw new InvalidOperationException("Host activation differs from the exact accepted Worker/model/instance qualification.");
            var container = new OciModelContainer(spec, activation.JournalPath);
            return new TrellisOciModelRuntime(frozen, binding, container, spec.InputDirectory, spec.OutputDirectory,
                activation.SnapshotInput, activation.OwnerProfileForJob, activation.Artifacts);
        }
    }

    private static async Task<bool> RecoverOriginalAsync(ModelOperationRuntimeBinding binding,
        IModelOperationRuntime original, CancellationToken token)
    {
        if (original is not TrellisOciModelRuntime) throw new InvalidOperationException("Recovery requires the original compiled TRELLIS runtime.");
        // This qualified exact-original recovery is invoked only explicitly after an original
        // cleanup task is terminal. TRELLIS itself validates its held binding/CID/owner journal.
        var stopped = await original.UnloadAsync(binding, token).ConfigureAwait(false);
        if (stopped.Binding != binding || stopped.State != "unloaded" || !stopped.PhysicalReleaseConfirmed || stopped.Error is not null)
            return false;
        await original.DisposeAsync().ConfigureAwait(false);
        return true;
    }
}
