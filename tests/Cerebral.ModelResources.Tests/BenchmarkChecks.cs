using Cerebral.Contracts.Models;
using Cerebral.Worker.ModelOperations;

static class BenchmarkChecks
{
    internal static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; }
        var session = new Session();
        var budget = new ModelSyntheticBenchmarkBudget(2, 1024, 32, TimeSpan.FromSeconds(2));
        var result = await ModelSyntheticBenchmark.RunAsync(session, budget, CancellationToken.None);
        Check(session.Peak == 2, "benchmark dispatches simultaneous prepared requests");
        Check(session.Prepared == 2 && session.Disposed == 2, "benchmark disposes all preparations");
        Check(result.Evidence == ModelMeasurementEvidence.DeterministicFixture && !result.UnknownOutcome, "benchmark preserves fixture level");
        Check(session.Inputs.All(x => x.StartsWith("Synthetic capacity sample:")), "benchmark fixed public corpus");
        Check(result.Requests.All(x => x.InputTokens == 128 && x.GeneratedTokens == 32), "actual prepared and generated counts");
        session = new Session { ConfirmRelease = false };
        result = await ModelSyntheticBenchmark.RunAsync(session, budget, CancellationToken.None);
        Check(result.UnknownOutcome && result.Requests.All(x => !x.LeaseReleaseConfirmed), "dispose is not release proof");
        session = new Session { WrongInstance = true };
        try { await ModelSyntheticBenchmark.RunAsync(session, budget, CancellationToken.None); throw new Exception("wrong pins accepted"); }
        catch (InvalidOperationException) { checks++; }
        Check(session.Prepared == session.Disposed, "pin failure retains cleanup");
        try { await ModelSyntheticBenchmark.RunAsync(new Session(), budget with { MaximumDuration = TimeSpan.FromHours(1) }, CancellationToken.None); throw new Exception("unbounded budget accepted"); }
        catch (ArgumentException) { checks++; }
        return checks;
    }

    private sealed class Session : IModelSyntheticBenchmarkSession, IModelRuntimeAdapter
    {
        private readonly TaskCompletionSource allGenerating = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool ConfirmRelease = true, WrongInstance;
        internal int Prepared, Disposed, Active, Peak;
        internal readonly List<string> Inputs = [];
        public ModelResourceProfile Profile { get; } = new("fixture",
            new("installation", "backend", "adapter", "1", "model", "configuration/1", new string('a', 64), "instance"),
            "f16", ModelContextAllocation.SharedEqual, [1024, 1024]);
        public ModelAdapterDescriptor Descriptor { get; } = new("adapter", "1", ["text"]);
        public IModelRuntimeAdapter Adapter => this;
        public ModelMeasurementEvidence Evidence => ModelMeasurementEvidence.DeterministicFixture;
        public ModelPlacementObservation Placement => new(ModelComputePlacement.Unknown, "fixture");
        public Task<ModelResourceMemory> ReadMemoryAsync(CancellationToken token) =>
            Task.FromResult(new ModelResourceMemory(1000, 500, null, null, false, "fixture", DateTimeOffset.UtcNow) { DevicePresent = false });
        public Task<bool> ConfirmLeaseReleasedAsync(PreparedModelMetadata metadata, CancellationToken token) => Task.FromResult(ConfirmRelease);
        public Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (Inputs) Inputs.Add(((Cerebral.Contracts.TextContentPart)request.Messages[0].Content[0]).Text);
            Interlocked.Increment(ref Prepared);
            return Task.FromResult<IPreparedModelGeneration>(new Preparation(this));
        }
        private sealed class Preparation(Session owner) : IPreparedModelGeneration
        {
            public PreparedModelMetadata Metadata => new(owner.WrongInstance ? "wrong" : "instance", "adapter", "1", "model", 128, 1024, 32, "fixture-exact");
            public async Task<ModelGenerationResult> GenerateAsync(Action<string>? onText, CancellationToken token)
            {
                var active = Interlocked.Increment(ref owner.Active);
                if (active == 2) { owner.Peak = active; owner.allGenerating.TrySetResult(); }
                try { await owner.allGenerating.Task.WaitAsync(token); await Task.Yield(); return new(ModelGenerationFinish.Length, "synthetic", 32); }
                finally { Interlocked.Decrement(ref owner.Active); }
            }
            public ValueTask DisposeAsync() { Interlocked.Increment(ref owner.Disposed); return ValueTask.CompletedTask; }
        }
    }
}
