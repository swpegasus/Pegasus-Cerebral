using Cerebral.Contracts.ModelOperations;
using Cerebral.Worker.ModelOperations;

static class AdmissionChecks
{
    internal static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
        async Task Refuse(Func<Task> action, string code)
        {
            try { await action(); } catch (ModelOperationAdmissionException e) when (e.Code == code) { checks++; return; }
            throw new Exception("Expected " + code);
        }
        var hash = new string('a', 64);
        var binding = new ModelOperationRuntimeBinding("installation", "runtime", "1", hash,
            "model", "package", "1", hash, "profile", hash, "template-instance");
        var descriptor = new ModelOperationRuntimeDescriptor("runtime", "1",
            [new(ModelOperationContract.ImageTo3D, 1, ["image/png"], ["mesh"])],
            [new("profile", "native", "fixture", "fixture", hash, [ModelOperationContract.ImageTo3D])]);
        var input = new ModelOperationInput("image", new("installation", "input-job", "input-effect", "image", 1,
            "image/png", "image", "input", 1, hash));
        var request = new ModelOperationSubmissionRequest(1, "request", "model", ModelOperationContract.ImageTo3D,
            [new("item", [input], new())]);
        var identity = new ModelOperationItemStatus("item", "job", "effect", ModelOperationState.Loading);
        var host = new Host();
        var created = new List<Runtime>();
        bool authorized = true;
        QualifiedModelOperationHandler? Resolve(ModelOperationSubmissionRequest _, string? owner)
        {
            if (!authorized) throw new UnauthorizedAccessException();
            return new(binding, descriptor, 100, 200, false, b =>
            {
                var runtime = new Runtime(b, descriptor); created.Add(runtime); return runtime;
            }) { ActiveOperationAdditionalBytes = 50,
                ConfirmOriginalRuntimeCleanupAsync = async (b, original, token) =>
                {
                    var observed = await original.UnloadAsync(b, token);
                    if (!observed.PhysicalReleaseConfirmed) return false;
                    await original.DisposeAsync(); return true;
                } };
        }
        var admission = new WorkerModelOperationAdmission(host, Resolve);
        admission.ValidateSubmission(request, null);
        Check(created.Count == 0 && host.Reserves == 0, "submission has no load/resource effects");
        var lease = await admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None);
        Check(host.Events.SequenceEqual(new[] { "reserve", "loading", "effect", "materialized", "ready" }), "journal commits before provider effect");
        Check(created.Single().Loads == 1 && host.Memory!.Materialized, "real orchestrator invokes exact runtime lifecycle");
        Check(host.Memory!.RemainingPromised == 50, "active peak promise survives resident materialization");
        Check(lease.Binding.InstanceId != binding.InstanceId, "activation has fresh instance identity");
        try { await admission.ReconcileAsync(lease.Binding, CancellationToken.None); throw new Exception("active lease evicted"); }
        catch (InvalidOperationException) { checks++; }
        await Refuse(async () => { await admission.PrepareAsync(request, request.Items[0], identity, "automation", CancellationToken.None); }, "residency_unreconciled");
        var failed = new ModelOperationResult(1, "request", "job", "effect", lease.Binding, ModelOperationState.Failed, false, [], new("fixture", "synthetic failure"));
        await lease.CompleteAsync(failed, CancellationToken.None);
        await lease.DisposeAsync();
        Check(created[0].Unloads == 1 && created[0].Disposed && host.Memory.Released && !host.HasUnreconciledResidency, "known terminal unloads before release");
        var firstInstance = lease.Binding.InstanceId;
        lease = await admission.PrepareAsync(request, request.Items[0], identity, "automation", CancellationToken.None);
        Check(lease.Binding.InstanceId != firstInstance && created.Count == 2, "next queued demand reloads fresh generation");
        var unknown = failed with { Binding = lease.Binding, State = ModelOperationState.Unknown, Partial = true };
        try { await lease.CompleteAsync(unknown, CancellationToken.None); throw new Exception("unknown completed"); }
        catch (InvalidOperationException) { checks++; }
        await lease.DisposeAsync();
        Check(host.Memory!.Unknown && !host.Memory.Released && created[1].Unloads == 0 && admission.Observe().Single().State == "unknown", "unknown retains exact resident and no guessed unload");
        await admission.ReconcileAsync(lease.Binding, CancellationToken.None);
        Check(host.Memory.Released && created[1].Unloads == 1 && admission.Observe().Count == 0, "exact original reconciliation releases capacity without replay");
        admission.ValidateSubmission(request, null); authorized = false;
        try { await admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None); throw new Exception("stale authorization used"); }
        catch (ModelOperationAdmissionException e) when (e.Code == "operation_denied") { checks++; }
        Check(created.Count == 2, "current policy checked again before effects");
        authorized = true;
        lease = await admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None);
        created[2].ConfirmStop = false;
        try { await lease.CompleteAsync(failed with { Binding = lease.Binding }, CancellationToken.None); throw new Exception("unconfirmed stop released"); }
        catch (InvalidOperationException) { checks++; }
        Check(host.Memory!.Unknown && !host.Memory.Released && host.HasUnreconciledResidency, "unconfirmed physical stop retains reservation");
        created[2].ConfirmStop = true;
        await admission.ReconcileAsync(lease.Binding, CancellationToken.None);
        Check(host.Memory.Released && created[2].Loads == 1 && created[2].Unloads == 2, "reconciliation only stops original; no reload or inference");
        host.FailRemember = true;
        try { await admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None); throw new Exception("journal failure ignored"); }
        catch (IOException) { checks++; }
        Check(host.Memory!.Abandoned && created.Count == 3, "journal failure before effects abandons promise without activation");

        // Authority can change while resource admission waits. No factory may cross that boundary.
        host = new Host { ReserveEntered = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var reserveRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ReserveBarrier = reserveRelease.Task; authorized = true;
        admission = new WorkerModelOperationAdmission(host, Resolve);
        var countBeforeDeny = created.Count;
        var delayed = admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None);
        await host.ReserveEntered.Task; authorized = false; reserveRelease.TrySetResult();
        await Refuse(async () => { await delayed; }, "operation_denied");
        Check(created.Count == countBeforeDeny && host.Memory!.Abandoned && !host.HasUnreconciledResidency,
            "delayed reserve denial is effect-free and releases its promise");
        host = new Host(); authorized = true; admission = new WorkerModelOperationAdmission(host, Resolve);
        lease = await admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None);
        authorized = false;
        await ((IModelOperationDispatchAdmission)lease).RequireDispatchAsync(new(1, "request", "job", "effect",
            request.Operation, lease.Binding, request.Items[0].Inputs, request.Items[0].Options), CancellationToken.None);
        await lease.CompleteAsync(failed with { Binding = lease.Binding }, CancellationToken.None);
        Check(host.Memory!.Released, "admitted instance continues captured authorization after mutable chat grant changes");

        host = new Host { ReserveEntered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ReserveBarrier = new TaskCompletionSource().Task };
        authorized = true; admission = new WorkerModelOperationAdmission(host, Resolve);
        using var beforeFactoryCancel = new CancellationTokenSource();
        var canceledPreparation = admission.PrepareAsync(request, request.Items[0], identity, null, beforeFactoryCancel.Token);
        await host.ReserveEntered.Task; beforeFactoryCancel.Cancel();
        try { await canceledPreparation; throw new Exception("pre-effect cancellation untyped"); }
        catch (ModelOperationNoEffectCancellationException) { checks++; }
        Check(!host.HasUnreconciledResidency, "pre-effect canceled wait has no invented unknown activation");

        host = new Host();
        var activationCalls = 0; var factoryReleased = false;
        var factoryHandler = new QualifiedModelOperationHandler(binding, descriptor, 100, 200, false,
            _ => { activationCalls++; throw new IOException("fixture factory effect uncertain"); })
            { ConfirmFailedFactoryReleasedAsync = (_, _) => Task.FromResult(factoryReleased) };
        admission = new WorkerModelOperationAdmission(host, (_, _) => factoryHandler);
        try { await admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None); throw new Exception("factory failure ignored"); }
        catch (IOException) { checks++; }
        var originalFactory = admission.Observe().Single();
        Check(originalFactory.State == "unknown" && host.Memory!.Unknown, "factory throw retains reachable exact reservation before runtime exists");
        try { await admission.ReconcileAsync(originalFactory.Binding, CancellationToken.None); throw new Exception("unknown factory released"); }
        catch (InvalidOperationException) { checks++; }
        factoryReleased = true;
        await admission.ReconcileAsync(originalFactory.Binding, CancellationToken.None);
        Check(activationCalls == 1 && host.Memory!.Released, "factory recovery never reactivates or substitutes runtime");

        host = new Host(); Runtime? lateRuntime = null;
        var lateHandler = new QualifiedModelOperationHandler(binding, descriptor, 100, 200, false,
            b => lateRuntime = new Runtime(b, descriptor) { LateUnload = new(TaskCreationOptions.RunContinuationsAsynchronously) });
        admission = new WorkerModelOperationAdmission(host, (_, _) => lateHandler, TimeSpan.FromMilliseconds(10));
        lease = await admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None);
        try { await lease.CompleteAsync(failed with { Binding = lease.Binding }, CancellationToken.None); throw new Exception("late unload unbounded"); }
        catch (TimeoutException) { checks++; }
        try { await admission.ReconcileAsync(lease.Binding, CancellationToken.None); throw new Exception("late unload replayed"); }
        catch (TimeoutException) { checks++; }
        Check(lateRuntime!.Unloads == 1 && !host.Memory!.Released, "late original unload remains owned without duplicate stop");
        lateRuntime.LateUnload!.TrySetResult(new(lease.Binding, "unloaded", true));
        await admission.ReconcileAsync(lease.Binding, CancellationToken.None);
        Check(lateRuntime.Unloads == 1 && host.Memory!.Released, "reconciliation observes original late completion");

        host = new Host();
        var loadCancelHandler = new QualifiedModelOperationHandler(binding, descriptor, 100, 200, false,
            b => new Runtime(b, descriptor) { CancelDuringLoad = true });
        admission = new WorkerModelOperationAdmission(host, (_, _) => loadCancelHandler);
        try { await admission.PrepareAsync(request, request.Items[0], identity, null, CancellationToken.None); throw new Exception("load cancellation ignored"); }
        catch (OperationCanceledException e) { Check(e is not ModelOperationNoEffectCancellationException, "post-factory cancellation never acquires no-effect provenance"); }
        Check(host.Memory!.Unknown && admission.Observe().Single().State == "unknown", "post-factory load cancellation preserves unknown ownership");

        // Terminal recovery callback failures are retained, but explicit later exact recovery can observe new proof.
        foreach (var canceledRecovery in new[] { false, true })
        {
            host = new Host();
            var callbackAttempt = 0;
            var terminalFactoryHandler = new QualifiedModelOperationHandler(binding, descriptor, 100, 200, false,
                _ => throw new IOException("factory fixture"))
            {
                ConfirmFailedFactoryReleasedAsync = (_, _) =>
                {
                    callbackAttempt++;
                    return callbackAttempt == 1
                        ? canceledRecovery ? Task.FromCanceled<bool>(new CancellationToken(true)) : Task.FromException<bool>(new IOException("recovery fixture"))
                        : Task.FromResult(true);
                }
            };
            admission = new WorkerModelOperationAdmission(host, (_, _) => terminalFactoryHandler);
            try { await admission.PrepareAsync(request, request.Items[0], identity, null, default); throw new Exception("factory throw ignored"); }
            catch (IOException) { }
            var retainedFactory = admission.Observe().Single();
            try { await admission.ReconcileAsync(retainedFactory.Binding, default); throw new Exception("terminal recovery failure treated as proof"); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { checks++; }
            Check(!host.Memory!.Released && admission.Observe().Single().State == "unknown", "terminal factory callback failure retains ownership");
            await admission.ReconcileAsync(retainedFactory.Binding, default);
            Check(callbackAttempt == 2 && host.Memory.Released, "explicit later same qualified factory callback obtains confirmed release");
        }

        foreach (var cleanupPhase in new[] { "unload-fault", "unload-cancel", "dispose-fault", "dispose-cancel" })
        {
            host = new Host(); Runtime? originalRuntime = null; var recoveryAttempts = 0;
            var terminalRuntimeHandler = new QualifiedModelOperationHandler(binding, descriptor, 100, 200, false,
                b => originalRuntime = new Runtime(b, descriptor)
                {
                    FaultUnload = cleanupPhase == "unload-fault", CancelUnload = cleanupPhase == "unload-cancel",
                    FaultDispose = cleanupPhase == "dispose-fault", CancelDispose = cleanupPhase == "dispose-cancel"
                })
            {
                ConfirmOriginalRuntimeCleanupAsync = (b, exactOriginal, token) =>
                {
                    if (!ReferenceEquals(exactOriginal, originalRuntime) || b != originalRuntime!.BindingForFixture)
                        throw new Exception("recovery substituted original runtime");
                    recoveryAttempts++;
                    return recoveryAttempts == 1
                        ? cleanupPhase.EndsWith("cancel") ? Task.FromCanceled<bool>(new CancellationToken(true)) : Task.FromException<bool>(new IOException("qualified recovery fault"))
                        : Task.FromResult(true); // fixture-qualified original provider cleanup/status confirmation
                }
            };
            admission = new WorkerModelOperationAdmission(host, (_, _) => terminalRuntimeHandler);
            lease = await admission.PrepareAsync(request, request.Items[0], identity, null, default);
            try { await lease.CompleteAsync(failed with { Binding = lease.Binding }, default); throw new Exception("cleanup fault ignored"); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { checks++; }
            try { await admission.ReconcileAsync(lease.Binding, default); throw new Exception("callback failure released"); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { checks++; }
            var retainedOutcomes = admission.Observe().Single().CleanupOutcomes;
            Check(retainedOutcomes.Any(x => x.EndsWith("faulted") || x.EndsWith("cancelled")) && !host.Memory!.Released,
                "failed original cleanup and callback provenance remain visible with held memory");
            await admission.ReconcileAsync(lease.Binding, default);
            Check(recoveryAttempts == 2 && originalRuntime!.Unloads == 1 && host.Memory!.Released,
                "explicit qualified exact-original runtime recovery succeeds without replaying generic unload");
        }

        var turn = new ModelResidencyTurn();
        var operation = await turn.EnterAsync(CancellationToken.None, operationMemory: true);
        var waitingText = turn.EnterAsync(CancellationToken.None);
        Check(!waitingText.IsCompleted && turn.OperationHeld && turn.Observe().Waiting == 1, "new text acquisition queues during operation ownership");
        operation.RetainUnknown("fixture-stop-unknown"); operation.Dispose();
        Check(!waitingText.IsCompleted && turn.Observe().RetainedReason == "fixture-stop-unknown", "scope disposal cannot release unknown ownership");
        operation.ReleaseConfirmed();
        using (await waitingText.WaitAsync(TimeSpan.FromSeconds(1))) { Check(!turn.OperationHeld, "text admission resumes only after confirmed release"); }
        using (await turn.EnterAsync(CancellationToken.None)) { checks++; }
        var recovery = turn.HoldExistingUnknown("recovery");
        using var canceled = new CancellationTokenSource();
        var pending = turn.EnterAsync(canceled.Token);
        canceled.Cancel();
        try { await pending; throw new Exception("queued cancellation ignored"); } catch (OperationCanceledException) { checks++; }
        Check(turn.Observe().Waiting == 0 && turn.OperationHeld, "queued cancellation does not release another owner");
        recovery.ReleaseConfirmed();
        var admittedActive = 1;
        var unloaded = false;
        var observedBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> DrainStep(CancellationToken token)
        {
            if (Volatile.Read(ref admittedActive) != 0) { observedBusy.TrySetResult(); return false; }
            await Task.Yield(); unloaded = true; return true;
        }
        var draining = ModelResidencyDrain.WaitAsync(DrainStep, TimeSpan.FromSeconds(1), CancellationToken.None);
        await observedBusy.Task;
        Check(!draining.IsCompleted && !unloaded, "actual drain loop waits for existing admitted work");
        Volatile.Write(ref admittedActive, 0);
        await draining;
        Check(unloaded, "actual drain loop invokes idle stop only after admitted work completes");
        using var stopWaiting = new CancellationTokenSource();
        var neverIdle = ModelResidencyDrain.WaitAsync(_ => Task.FromResult(false), TimeSpan.FromSeconds(1), stopWaiting.Token);
        stopWaiting.Cancel();
        try { await neverIdle; throw new Exception("drain cancellation ignored"); } catch (OperationCanceledException) { checks++; }
        return checks;
    }

    private sealed class Host : IWorkerModelOperationHost
    {
        internal readonly List<string> Events = [];
        internal Memory? Memory;
        internal bool FailRemember;
        internal int Reserves;
        internal TaskCompletionSource? ReserveEntered;
        internal Task? ReserveBarrier;
        private ModelOperationRuntimeBinding? remembered;
        public string WorkerInstallationId => "installation";
        public bool HasUnreconciledResidency => remembered is not null;
        public async Task<IModelOperationResidentMemory> ReserveAsync(ModelOperationMemoryDemand demand, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Reserves++; Events.Add("reserve");
            ReserveEntered?.TrySetResult();
            if (ReserveBarrier is not null) await ReserveBarrier.WaitAsync(token);
            token.ThrowIfCancellationRequested(); Memory = new Memory(Events);
            return Memory;
        }
        public void Remember(ModelOperationRuntimeBinding binding, ModelOperationMemoryDemand demand, string state)
        { if (FailRemember) throw new IOException("fixture journal failure"); remembered = binding; Events.Add(state); }
        public void ForgetConfirmed(ModelOperationRuntimeBinding binding)
        { if (remembered != binding) throw new Exception("journal pins differ"); remembered = null; Events.Add("forget"); }
    }

    private sealed class Memory(List<string> events) : IModelOperationResidentMemory
    {
        internal bool Materialized, Released, Unknown, Abandoned;
        internal long RemainingPromised;
        public void BeginProviderEffect() => events.Add("effect");
        public Task RequireCurrentAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.CompletedTask; }
        public Task MaterializedAsync(CancellationToken token, long remainingPromisedBytes = 0) { Materialized = true; RemainingPromised = remainingPromisedBytes; events.Add("materialized"); return Task.CompletedTask; }
        public Task ReleaseConfirmedAsync(CancellationToken token) { Released = true; events.Add("release"); return Task.CompletedTask; }
        public void MarkUnknown(string cause) { Unknown = true; events.Add("unknown"); }
        public ValueTask AbandonBeforeEffectsAsync() { Abandoned = true; return ValueTask.CompletedTask; }
    }

    private sealed class Runtime(ModelOperationRuntimeBinding binding, ModelOperationRuntimeDescriptor descriptor) : IModelOperationRuntime
    {
        internal int Loads, Unloads;
        internal bool Disposed, ConfirmStop = true;
        internal TaskCompletionSource<ModelOperationRuntimeState>? LateUnload;
        internal bool CancelDuringLoad, FaultUnload, CancelUnload, FaultDispose, CancelDispose;
        internal ModelOperationRuntimeBinding BindingForFixture => binding;
        public ModelOperationRuntimeDescriptor Descriptor => descriptor;
        public Task<ModelOperationRuntimeState> LoadAsync(ModelOperationRuntimeBinding b, CancellationToken token)
        { if (b != binding) throw new Exception("load pins"); Loads++; if (CancelDuringLoad) throw new OperationCanceledException(); return Task.FromResult(new ModelOperationRuntimeState(binding, "loaded", false)); }
        public Task<ModelOperationRuntimeState> UnloadAsync(ModelOperationRuntimeBinding b, CancellationToken token)
        { if (b != binding) throw new Exception("unload pins"); Unloads++;
            if (FaultUnload) return Task.FromException<ModelOperationRuntimeState>(new IOException("fixture unload fault"));
            if (CancelUnload) return Task.FromCanceled<ModelOperationRuntimeState>(new CancellationToken(true));
            return LateUnload?.Task ?? Task.FromResult(new ModelOperationRuntimeState(binding, ConfirmStop ? "unloaded" : "unknown", ConfirmStop)); }
        public ValueTask DisposeAsync()
        {
            if (FaultDispose) return ValueTask.FromException(new IOException("fixture dispose fault"));
            if (CancelDispose) return ValueTask.FromCanceled(new CancellationToken(true));
            Disposed = true; return ValueTask.CompletedTask;
        }
        public Task<ModelOperationResult> RunAsync(ModelOperationRequest request, IProgress<ModelOperationProgress>? progress, CancellationToken token) => throw new Exception("No inference allowed in fixture");
        public Task<ModelOperationResult> ExportAsync(ModelOperationExportRequest request, IProgress<ModelOperationProgress>? progress, CancellationToken token) => throw new NotSupportedException();
        public Task<ModelOperationCancellation> CancelAsync(ModelOperationCancelRequest request, CancellationToken token) => throw new NotSupportedException();
    }
}
