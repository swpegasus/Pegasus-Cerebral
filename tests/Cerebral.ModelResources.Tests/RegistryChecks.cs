using Cerebral.Contracts.ModelOperations;
using Cerebral.Contracts.Models;
using Cerebral.Worker.ModelOperations;

static class RegistryChecks
{
    internal static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; }
        void Refuse(Action action, string code)
        {
            try { action(); } catch (ModelOperationAdmissionException error) when (error.Code == code) { checks++; return; }
            throw new Exception("Expected registry refusal " + code);
        }
        var hash = new string('a', 64);
        var otherHash = new string('b', 64);
        var descriptor = new ModelOperationRuntimeDescriptor("compiled", "1",
            [new(ModelOperationContract.ImageTo3D, 1, ["image/png"], ["cerebral.gltf.pbr/1"])],
            [new("profile", "container", "linux", "gpu", hash, [ModelOperationContract.ImageTo3D])]);
        var package = new OperationModelPackagePin("model", "installation", "package", "1", hash, hash,
            [new("compiled", "1", hash, descriptor.Profiles[0])]);
        var input = new ModelOperationInput("image", new("installation", "input-job", "input-effect", "image", 1,
            "image/png", "cerebral.image.preview/1", "image", 70, hash));
        var request = new ModelOperationSubmissionRequest(1, "request", "model", ModelOperationContract.ImageTo3D,
            [new("item", [input], new())]);
        var binding = new ModelOperationRuntimeBinding("installation", "compiled", "1", hash, "model", "package", "1", hash, "profile", hash, "template");
        // These are deterministic evidence-shaped inputs to the host-verifier seam, NOT actual
        // measured qualifications and never written into a production registry or database.
        var qualification = new ValidatedRuntimeQualification("qualified", "generation", binding, hash, hash, hash,
            ModelMeasurementEvidence.RealRuntime, DateTimeOffset.UtcNow.AddMinutes(-1),
            [ModelOperationRuntimeRegistry.OptionDigest(new())], 100, 200, 50, false);
        var authorized = true;
        var current = true;
        var verified = true;
        var factoryCalls = 0;
        var liveCalls = 0;
        var ownerLifetime = new object();
        var definition = new TrustedRuntimeDefinition("cerebral.worker", "generation", ownerLifetime, hash, descriptor,
            "linux", () => current, (b, q) =>
            {
                if (q != qualification && q.Id != qualification.Id) throw new Exception("Captured qualification differs.");
                factoryCalls++; return new FixtureRuntime(b, descriptor);
            })
        { RequireLiveDispatchAsync = (_, _) => { liveCalls++; return Task.CompletedTask; } };
        ModelOperationRuntimeRegistry NewRegistry(string platform = "linux") => new("installation", _ => package,
            (_, _) => { if (!authorized) throw new UnauthorizedAccessException("fixture denial"); },
            q => verified && q.TopologySha256 == hash && q.EvidenceSha256 == hash, platform);
        var registry = NewRegistry();
        Refuse(() => registry.ResolveAuthorized(request, null), "runtime_unregistered");
        var registration = registry.RegisterTrustedDefinition(definition);
        var catalog = new ModelOperationCatalogEntry("model", "Fixture model", "installation", "installed", "unqualified",
            null, [new(descriptor.Profiles[0], false)]);
        Check(registry.ObserveCatalog(catalog).Profiles.Single().Qualified == false && factoryCalls == 0,
            "registered definition plus catalog metadata never activates or qualifies runtime");
        Refuse(() => registry.ResolveAuthorized(request, null), "qualification_missing");
        Refuse(() => registry.AdmitQualification(registration, qualification with { Evidence = ModelMeasurementEvidence.DeterministicFixture }),
            "qualification_fixture");
        Refuse(() => registry.AdmitQualification(registration, qualification with { OwnerGenerationId = "other-generation" }),
            "qualification_owner_mismatch");
        Refuse(() => registry.AdmitQualification(registration, qualification with { ModelManifestSha256 = otherHash }),
            "qualification_package_mismatch");
        verified = false;
        Refuse(() => registry.AdmitQualification(registration, qualification), "qualification_unverified");
        verified = true;
        registry.AdmitQualification(registration, qualification);
        var first = registry.ResolveAuthorized(request, null);
        var second = registry.ResolveAuthorized(request, "automation");
        Check(ReferenceEquals(first, second) && ReferenceEquals(first.CreateRuntime, second.CreateRuntime) && factoryCalls == 0,
            "exact registration/qualification returns stable immutable handler without effects");
        var observed = registry.ObserveCatalog(catalog);
        Check(observed.Profiles.Single().Qualified && observed.Profiles.Single().QualificationId == qualification.Id &&
            observed.Runtime?.RuntimeId == "compiled", "catalog readiness is derived from host-verified exact qualification");
        Refuse(() => registry.ResolveAuthorized(request with { Items = [request.Items[0] with { Options = new() { TextureResolution = 4096 } }] }, null),
            "options_unqualified");
        verified = false;
        Refuse(() => registry.ResolveAuthorized(request, null), "qualification_stale");
        verified = true;
        package = package with { PackageSha256 = otherHash };
        Refuse(() => registry.ResolveAuthorized(request, null), "qualification_package_mismatch");
        package = package with { PackageSha256 = hash };
        package = package with { Runtimes = [package.Runtimes[0] with
            { Profile = descriptor.Profiles[0] with { Operations = [ModelOperationContract.MeshRetexture] } }] };
        Refuse(() => registry.ResolveAuthorized(request, null), "operation_unqualified");
        package = package with { Runtimes = [new("compiled", "1", hash, descriptor.Profiles[0])] };
        authorized = false;
        try { registry.ResolveAuthorized(request, null); throw new Exception("current authority ignored"); }
        catch (UnauthorizedAccessException) { checks++; }
        authorized = true;
        var acceptedBinding = binding with { InstanceId = "accepted-instance" };
        var acceptedRuntime = first.CreateRuntime(acceptedBinding);
        Check(factoryCalls == 1, "factory executes only at an explicit admitted activation boundary");
        registry.Retire(registration);
        Refuse(() => registry.ResolveAuthorized(request, null), "runtime_retired");
        await first.RequireLiveDispatchAsync!(acceptedBinding, default);
        var loaded = await acceptedRuntime.LoadAsync(acceptedBinding, default);
        await acceptedRuntime.DisposeAsync();
        Check(loaded.State == "loaded" && liveCalls == 1,
            "retirement closes new selection while captured compiled generation continues admitted instance");

        current = true;
        var windows = NewRegistry("windows");
        windows.RegisterTrustedDefinition(definition);
        Refuse(() => windows.ResolveAuthorized(request, null), "runtime_unsupported_platform");
        Check(windows.ObserveCatalog(catalog).Profiles.Single().UnavailableReason == "runtime_unsupported_platform" && factoryCalls == 1,
            "Windows observes Linux definition unavailable without factory/OCI effects");

        var otherRegistry = NewRegistry();
        try { otherRegistry.AdmitQualification(registration, qualification); throw new Exception("foreign registration admitted"); }
        catch (ArgumentException) { checks++; }
        var ambiguous = NewRegistry();
        ambiguous.AdmitQualification(ambiguous.RegisterTrustedDefinition(definition), qualification);
        ambiguous.AdmitQualification(ambiguous.RegisterTrustedDefinition(definition with { OwnerId = "other-compiled-owner" }),
            qualification with { Id = "other-qualification" });
        Refuse(() => ambiguous.ResolveAuthorized(request, null), "runtime_ambiguous");
        return checks;
    }

    private sealed class FixtureRuntime(ModelOperationRuntimeBinding binding, ModelOperationRuntimeDescriptor descriptor) : IModelOperationRuntime
    {
        public ModelOperationRuntimeDescriptor Descriptor => descriptor;
        public Task<ModelOperationRuntimeState> LoadAsync(ModelOperationRuntimeBinding requested, CancellationToken token) =>
            Task.FromResult(new ModelOperationRuntimeState(binding, "loaded", false));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<ModelOperationRuntimeState> UnloadAsync(ModelOperationRuntimeBinding requested, CancellationToken token) => throw new NotSupportedException();
        public Task<ModelOperationResult> RunAsync(ModelOperationRequest request, IProgress<ModelOperationProgress>? progress, CancellationToken token) => throw new Exception("No inference in registry fixtures.");
        public Task<ModelOperationResult> ExportAsync(ModelOperationExportRequest request, IProgress<ModelOperationProgress>? progress, CancellationToken token) => throw new NotSupportedException();
        public Task<ModelOperationCancellation> CancelAsync(ModelOperationCancelRequest request, CancellationToken token) => throw new NotSupportedException();
    }
}
