using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Tests;

/// <summary>Owned SQLite and deterministic tasks only; no installed rows, Worker, package, model or provider.</summary>
internal static class WorkflowAdmissionTests
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly WorkflowAdmissionBinding Binding = new(new string('a', 64), 1, new string('b', 64));
    private static WorkflowSubmission Submission(string id, string? conversation = null) =>
        new(id, conversation ?? id, "fixture-owner", "fixture.admission:flow", "1.0.0", "Fixed fixture input", null, Empty, Empty);
    public static async Task<int> RunAsync(string parent)
    {
        if (!Path.IsPathFullyQualified(parent) || !Directory.Exists(parent) ||
            new DirectoryInfo(parent).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("An existing ordinary absolute owned fixture parent is required.");
        var admittedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var root = Path.Combine(admittedParent, "workflow-admission-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("Fixture collision.");
        Directory.CreateDirectory(root);
        var passed = false; var checks = 0;
        void Check(bool condition, string stage) { if (!condition) throw new InvalidOperationException("Admission fixture: " + stage); checks++; }
        bool Refused(Action action) { try { action(); return false; } catch (WorkflowAdmissionDeniedException) { return true; } }
        static bool Invalid(Action action) { try { action(); return false; } catch (ArgumentException) { return true; } }
        try
        {
            var anchor = new WorkflowRunAdmissionAnchor("immutable", "same-chat", new string('c', 64));
            var mutableList = new List<WorkflowRunAdmissionAnchor> { anchor };
            var snapshot = WorkflowAdmissionSnapshot.Create(Binding, mutableList);
            var originalHash = snapshot.SnapshotSha256; mutableList.Clear();
            Check(snapshot.ExcludedRuns.Count == 1 && snapshot.SnapshotSha256 == originalHash && originalHash.Length == 64,
                "snapshot defensively copies anchors and computes its digest");
            Check(Invalid(() => WorkflowAdmissionSnapshot.Create(Binding with { Epoch = 0 }, [])) &&
                Invalid(() => WorkflowAdmissionSnapshot.Create(Binding with { DataIdentitySha256 = "invalid" }, [])),
                "invalid binding shape refuses before a controller is composed");
            Check(Invalid(() => WorkflowAdmissionSnapshot.Create(Binding, [], Enumerable.Range(0, 4097)
                .Select(i => new WorkflowRetainedResourceAnchor("same-chat", WorkflowRetainedResourceKind.ConversationTitle,
                    "resource-" + i, new string('e', 64))))), "optional resource references overflow refuses without a conversation ban");
            Check(Invalid(() => WorkflowAdmissionSnapshot.Create(Binding, [anchor, anchor])) &&
                Invalid(() => WorkflowAdmissionSnapshot.Create(Binding, Enumerable.Range(0, 4097)
                    .Select(i => anchor with { RunId = "overflow-" + i }))), "duplicates and overflow refuse");
            var required = WorkflowAdmissionController.Required(Binding, snapshot); var calls = 0;
            var denied = required.Execute(new(WorkflowAdmissionOperation.Run, anchor), _ => ++calls);
            Check(!denied.Admitted && denied.Denial?.Code == WorkflowAdmissionDenialCode.Excluded && calls == 0,
                "exclusion denies before factory");
            Check(Refused(() => denied.RequireValue()), "legacy outcome wrapper throws dedicated denial");
            var mismatch = required.Execute(new(WorkflowAdmissionOperation.Run, anchor with { AcceptedSubmissionSha256 = new string('d', 64) }), _ => ++calls);
            Check(mismatch.Denial?.Code == WorkflowAdmissionDenialCode.AnchorMismatch && calls == 0, "anchor mismatch never becomes fresh");
            Check(!WorkflowAdmissionController.Required(Binding, null).Execute(new(WorkflowAdmissionOperation.Mutation), _ => ++calls).Admitted &&
                !WorkflowAdmissionController.Required(Binding with { Epoch = 2 }, snapshot)
                    .Execute(new(WorkflowAdmissionOperation.Mutation), _ => ++calls).Admitted && calls == 0,
                "required missing or mismatched binding closes even an empty target scope");
            Check(new WorkflowAdmissionController().Execute(new(WorkflowAdmissionOperation.Mutation), _ => 7).RequireValue() == 7,
                "unconfigured per-store legacy policy retains ordinary admission");

            var owner = new WorkflowAdmissionController();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var original = owner.ExecuteAsync(new(WorkflowAdmissionOperation.Maintenance), async (_, _) =>
            {
                entered.TrySetResult();
                try { await release.Task; return 9; }
                finally { cleanupEntered.TrySetResult(); await cleanupRelease.Task; }
            });
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var drain = owner.CloseAndDrainAsync();
                Check(ReferenceEquals(drain, owner.CloseAndDrainAsync()) && !drain.IsCompleted, "close is shared and owns live original");
                using var waiter = new CancellationTokenSource(); waiter.Cancel();
                try { await drain.WaitAsync(waiter.Token); } catch (OperationCanceledException) { }
                Check(!drain.IsCompleted && !original.IsCompleted, "cancelled waiter never detaches owner");
                release.TrySetResult(); await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!original.IsCompleted && !drain.IsCompleted, "cleanup is part of actual operation lifetime");
                cleanupRelease.TrySetResult();
                Check((await original).RequireValue() == 9, "original result is preserved");
                await drain.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!owner.Execute(new(WorkflowAdmissionOperation.Mutation), _ => 1).Admitted, "closed controller never reopens");
            }
            finally { release.TrySetResult(); cleanupRelease.TrySetResult(); await original; await owner.CloseAndDrainAsync(); }

            var publishOwner = new WorkflowAdmissionController();
            using var factoryEntered = new ManualResetEventSlim(); using var factoryRelease = new ManualResetEventSlim();
            var unpublished = Task.Run(() => publishOwner.ExecuteAsync<int>(new(WorkflowAdmissionOperation.Maintenance), (_, _) =>
            { factoryEntered.Set(); factoryRelease.Wait(); return Task.FromResult(3); }));
            try
            {
                Check(factoryEntered.Wait(TimeSpan.FromSeconds(5)), "factory entered before original Task publication");
                var drain = publishOwner.CloseAndDrainAsync();
                Check(!drain.IsCompleted, "registered-before-publication remains in drain");
                factoryRelease.Set(); Check((await unpublished).RequireValue() == 3, "same original unpublished operation settles");
                await drain.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { factoryRelease.Set(); await unpublished; await publishOwner.CloseAndDrainAsync(); }
            var failedOwner = new WorkflowAdmissionController();
            try { await failedOwner.ExecuteAsync<int>(new(WorkflowAdmissionOperation.Mutation), (_, _) => throw new IOException("fixed synthetic failure")); }
            catch (IOException) { checks++; }
            Check(failedOwner.CloseAndDrainAsync().IsCompleted, "settled failure does not poison ownership drain");

            foreach (var boxedGeneric in new[] { true, false })
            {
                var syncOwner = new WorkflowAdmissionController();
                var valueSource = new ObservedValueTaskSource();
                var deferred = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var syncFactoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var misroute = Task.Run(() => syncOwner.Execute<object>(new(WorkflowAdmissionOperation.Maintenance), _ =>
                {
                    syncFactoryEntered.TrySetResult();
                    if (boxedGeneric) return (object)new ValueTask<int>(valueSource, valueSource.Version);
                    return deferred.Task;
                }));
                try
                {
                    await syncFactoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (boxedGeneric)
                        // The old T=object hole never calls GetStatus: this proves actual
                        // generic ValueTask conversion rather than depending on a scheduling delay.
                        await valueSource.ConversionObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    var drain = syncOwner.CloseAndDrainAsync();
                    Check(!drain.IsCompleted && !misroute.IsCompleted,
                        boxedGeneric ? "boxed generic ValueTask retains original deferred work" : "boxed Task retains original deferred work");
                    valueSource.Complete(); deferred.TrySetResult(11);
                    var misuseRefused = false;
                    try { await misroute.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (InvalidOperationException) { misuseRefused = true; }
                    Check(misuseRefused, "sync awaitable misuse refuses only after actual settlement");
                    await drain.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(drain.IsCompletedSuccessfully, "sync awaitable drain completes after same original task terminal");
                }
                finally
                {
                    valueSource.Complete(); deferred.TrySetResult(11);
                    try { await misroute; } catch (InvalidOperationException) { }
                    await syncOwner.CloseAndDrainAsync();
                }
            }

            var database = Path.Combine(root, "engine.db"); var journal = new EventJournal(database);
            // This setup is positively current before exclusion; unmarked legacy cases are tested separately.
            var legacy = CurrentStore(journal);
            var descriptor = new WorkflowCommandDescriptor("fixture.admission:command", 1, "Fixed synthetic command", Empty, Empty, []);
            WorkflowRun Prepare(string id, string? conversation = null)
            {
                var run = legacy.TryClaim(legacy.Submit(Submission(id, conversation)).Id)!;
                return legacy.ApplyStep(run.Id, run.Revision, new(Empty,
                    new InvokeWorkflowCommand(descriptor.Id, descriptor.Version, Empty)), descriptor);
            }
            var old = Prepare("retained-old", "originating-main");
            old = legacy.DispatchEffect(old.Id, old.Revision);
            old = legacy.Hold(old.Id, old.Revision, "Fixed retained uncertainty");
            var title = legacy.RenameConversation(new("fixture-title", "fixture.admission:flow", old.Submission.ConversationId, 0, "Retained title"));
            var receiptRun = Prepare("retained-receipt");
            receiptRun = legacy.DispatchEffect(receiptRun.Id, receiptRun.Revision);
            var receiptEffectId = receiptRun.Effect?.Id ?? throw new InvalidOperationException("Fixture receipt effect is missing before completion.");
            receiptRun = legacy.CompleteEffect(receiptRun.Id, receiptEffectId, new(WorkflowEffectState.Succeeded, Empty));
            receiptRun = legacy.TryClaim(receiptRun.Id) ?? throw new InvalidOperationException("Fixture effect continuation was not queued.");
            receiptRun = legacy.ApplyStep(receiptRun.Id, receiptRun.Revision, new(Empty, new CompleteWorkflow(Empty)));
            Check(receiptRun.Status == WorkflowStatus.Completed && receiptRun.Effect is null,
                "terminal fixture clears the live effect; original receipt identity remains separately pinned");
            var anchors = new List<WorkflowRunAdmissionAnchor> { legacy.ReadAdmissionAnchor(old.Id), legacy.ReadAdmissionAnchor(receiptRun.Id) };
            for (var i = 0; i < 4; i++) { var run = legacy.TryClaim(legacy.Submit(Submission("recover-old-" + i)).Id)!; anchors.Add(legacy.ReadAdmissionAnchor(run.Id)); }
            var recoverFresh = legacy.TryClaim(legacy.Submit(Submission("recover-fresh")).Id)!;
            for (var i = 0; i < 9; i++)
            {
                var run = legacy.TryClaim(legacy.Submit(Submission("expiry-" + i)).Id)!;
                run = legacy.Hold(run.Id, run.Revision, "Worker execution was interrupted before the next effect. The accepted work can be resumed.");
                using var sql = Open(database); using var age = sql.CreateCommand();
                age.CommandText = "UPDATE workflow_runs SET payload=json_set(payload,'$.updatedAt',$time) WHERE id=$id;";
                age.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.AddDays(-20).ToString("O")); age.Parameters.AddWithValue("$id", run.Id); age.ExecuteNonQuery();
                if (i < 8) anchors.Add(legacy.ReadAdmissionAnchor(run.Id));
            }
            for (var i = 0; i < 33; i++)
            {
                var parentRun = legacy.TryClaim(legacy.Submit(Submission("dependency-" + i)).Id)!;
                var child = legacy.TryClaim(legacy.Submit(Submission("dependency-child-" + i) with
                    { ParentRunId = parentRun.Id, Caller = new(EventActorKind.Service, "cerebral.coordination") }).Id)!;
                legacy.ApplyStep(child.Id, child.Revision, new(Empty, new CompleteWorkflow(Empty)));
                legacy.ApplyStep(parentRun.Id, parentRun.Revision, new(Empty, new WaitForWorkflowRuns([child.Id])));
                if (i < 32) anchors.Add(legacy.ReadAdmissionAnchor(parentRun.Id));
            }
            var linkedParent = legacy.TryClaim(legacy.Submit(Submission("linked-parent")).Id)!;
            var linkedChild = legacy.Submit(Submission("linked-child") with
                { ParentRunId = linkedParent.Id, Caller = new(EventActorKind.Service, "cerebral.coordination") });
            legacy.ApplyStep(linkedParent.Id, linkedParent.Revision, new(Empty, new WaitForWorkflowRuns([linkedChild.Id])));
            anchors.Add(legacy.ReadAdmissionAnchor(linkedChild.Id));
            var protectedBytes = anchors.ToDictionary(x => x.RunId, x => Capture(database, x.RunId), StringComparer.Ordinal);
            var controller = WorkflowAdmissionController.Required(Binding, WorkflowAdmissionSnapshot.Create(Binding, anchors,
                [new(old.Submission.ConversationId, WorkflowRetainedResourceKind.ConversationTitle, old.Submission.ConversationId, new string('e', 64))]));
            var store = new WorkflowStore(journal) { Admission = controller };
            var module = new FixtureModule(); var runtime = new WorkflowRuntime(store, new WorkflowRegistry([module]));
            Check(!(await runtime.RunAdmittedAsync(old.Id)).Admitted && module.Handler.Calls == 0, "direct runtime denies old before claim/provider");
            Check(!(await runtime.ReconcileAdmittedAsync(old.Id)).Admitted && module.Handler.Calls == 0, "reconciliation denies before provider");
            Check(!(await runtime.ReconcileConfirmedAdmittedAsync(old.Id, old.Revision, old.Effect!.Id)).Admitted && module.Handler.Calls == 0,
                "confirmed reconciliation also denies without provider");
            try { await runtime.RunAsync(old.Id); throw new InvalidOperationException("Missing legacy denial"); }
            catch (WorkflowAdmissionDeniedException) { checks++; }
            foreach (var mutate in new Action[] { () => store.TryClaim(old.Id), () => store.Resume(old.Id, old.Revision),
                () => store.Cancel(old.Id), () => store.Hold(old.Id, old.Revision, "not retention"),
                () => store.Fail(old.Id, old.Revision, "not retention"),
                () => store.DispatchEffect(old.Id, old.Revision),
                () => runtime.NotifyContinuationSourceCancellation(old.Id) })
                Check(Refused(mutate), "old mutation or signal refuses with dedicated denial");
            var beforeParent = Capture(database, linkedParent.Id);
            Check(Refused(() => store.Cancel(linkedParent.Id)) && Capture(database, linkedParent.Id) == beforeParent,
                "linked cancellation preflights all actual targets atomically");
            Check(store.GetEffectResult(receiptRun.Id, receiptEffectId).State == WorkflowEffectState.Succeeded,
                "saved receipt read stays available for an excluded run");
            Check(Refused(() => store.RenameConversation(new("blocked-title", "fixture.admission:flow", old.Submission.ConversationId,
                title.TitleRevision, "Replacement"))), "retained shared title refuses overwrite, not fresh conversation appends");
            Check(store.CountActive() == legacy.CountActive(), "passive total pins retain excluded work");
            Check(store.RecoverInterrupted() == 1 && store.Get(recoverFresh.Id).Status == WorkflowStatus.Queued,
                "recovery passes four first excluded rows and reaches fresh work");
            Check(store.ExpireIdleInterrupted(DateTimeOffset.UtcNow.AddDays(-7)).Single().Id == "expiry-8",
                "expiry passes first eight excluded rows");
            Check(store.ResumeCompletedDependencies().Single().Id == "dependency-32", "dependency wake passes first 32 excluded rows");
            var fresh = store.Submit(Submission("fresh-same-main", old.Submission.ConversationId));
            var finished = (await runtime.RunAdmittedAsync(fresh.Id)).RequireValue();
            Check(finished.Status == WorkflowStatus.Completed && module.Handler.Calls == 1,
                "fresh execution and presentation progress in SAME originating conversation");
            Check(store.GetConversation("fixture.admission:flow", old.Submission.ConversationId)!.Title == "Retained title",
                "fresh ordinary presentation preserves the retained shared title");
            Check(store.Get(old.Id).Revision == old.Revision && store.Get(old.Id).Effect!.Id == old.Effect.Id,
                "old saved identity remains readable");
            foreach (var pair in protectedBytes) Check(Capture(database, pair.Key) == pair.Value, "retained rows/submissions/events/receipts unchanged");
            var reopened = new WorkflowStore(new EventJournal(database)) { Admission = controller };
            Check(Refused(() => reopened.Resume(old.Id, old.Revision)), "reopening the store never releases exclusion");
            var missing = new WorkflowStore(journal) { Admission = WorkflowAdmissionController.Required(Binding, null) };
            Check(Refused(() => missing.Submit(Submission("missing-head"))), "required missing policy refuses fresh mutation");
            var phaseController = WorkflowAdmissionController.Required(Binding, WorkflowAdmissionSnapshot.Create(Binding, []));
            var phaseStore = new WorkflowStore(new EventJournal(Path.Combine(root, "phase.db"))) { Admission = phaseController };
            phaseStore.InitializeAdmissionEpoch();
            var phaseModule = new FixtureModule();
            var providerRelease = new TaskCompletionSource<WorkflowCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            phaseModule.Handler.Pending = providerRelease.Task;
            var phaseRuntime = new WorkflowRuntime(phaseStore, new WorkflowRegistry([phaseModule]));
            var phaseRun = phaseStore.Submit(Submission("phase-owned"));
            var phaseTask = phaseRuntime.RunAdmittedAsync(phaseRun.Id);
            try
            {
                await phaseModule.Handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var phaseDrain = phaseController.CloseAndDrainAsync();
                Check(!phaseDrain.IsCompleted && !phaseTask.IsCompleted, "actual provider Task holds runtime drain");
                providerRelease.TrySetResult(new(WorkflowEffectState.Succeeded, Empty));
                var phaseOutcome = await phaseTask.WaitAsync(TimeSpan.FromSeconds(5));
                await phaseDrain.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!phaseOutcome.Admitted && phaseOutcome.Denial?.Code == WorkflowAdmissionDenialCode.Closed &&
                    phaseStore.Get(phaseRun.Id).Effect?.State == WorkflowEffectState.Succeeded && phaseModule.Handler.Calls == 1,
                    "admitted SAME effect settles while next definition/provider turn is denied without Hold/Fail");
            }
            finally { providerRelease.TrySetResult(new(WorkflowEffectState.Succeeded, Empty)); await phaseTask; await phaseController.CloseAndDrainAsync(); }
            var pairOwner = new WorkflowAdmissionController();
            var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = pairOwner.ExecuteAsync(new(WorkflowAdmissionOperation.Maintenance), async (_, _) => { await firstRelease.Task; return 1; });
            var second = pairOwner.ExecuteAsync(new(WorkflowAdmissionOperation.Maintenance), async (_, _) => { await secondRelease.Task; return 2; });
            try
            {
                var pairDrain = pairOwner.CloseAndDrainAsync(); firstRelease.TrySetResult(); await first;
                Check(!pairDrain.IsCompleted, "drain waits for ALL concurrent originals");
                secondRelease.TrySetResult(); await second; await pairDrain.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { firstRelease.TrySetResult(); secondRelease.TrySetResult(); await first; await second; await pairOwner.CloseAndDrainAsync(); }
            ReadOnlyCases(root, Check);
            await EpochCases(root, Check);
            await ResourceProofCases(root, Check);
            await ResourceProofBudgetCases(root, Check);
            await SlotCases(root, Check);
            passed = true; return checks;
        }
        finally
        {
            if (passed)
            {
                SqliteConnection.ClearAllPools();
                if (Path.GetDirectoryName(root) != admittedParent || new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Owned fixture cleanup identity changed.");
                Directory.Delete(root, recursive: true);
            }
            else Console.Error.WriteLine("Admission fixture failed; owned scratch retained: " + root);
        }
    }
    private static async Task SlotCases(string root, Action<bool, string> check)
    {
        const string cid = "slot-same-main";
        static WorkflowAdmissionController SlotsRequired(WorkflowAdmissionBinding binding, WorkflowAdmissionSnapshot snapshot, int format) =>
            WorkflowAdmissionController.RequiredWithSlots(binding, snapshot, requiredResourceFormat: format, requiredMarkerFormat: 1);
        static bool Denied(Action action)
        { try { action(); return false; } catch (WorkflowAdmissionDeniedException) { return true; } }
        static bool Invalid(Action action)
        { try { action(); return false; } catch (ArgumentException) { return true; } }
        static void Sql(string db, string sql)
        { using var c = Open(db); using var q = c.CreateCommand(); q.CommandText = sql; q.ExecuteNonQuery(); }
        static string Value(string db, string sql)
        { using var c = Open(db); using var q = c.CreateCommand(); q.CommandText = sql; return Convert.ToString(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? ""; }
        static SqliteConnection Ro(string db)
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            try { c.Open(); return c; } catch { c.Dispose(); throw; }
        }
        static WorkflowAddressedResourceAnchor Anchor(WorkflowRetainedResourceAnchor a)
        {
            var address = new WorkflowResourceAddress(WorkflowResourceRepresentation.Legacy, null, a.ConversationId, a.Kind, a.ResourceId);
            return new(address, a.Sha256, WorkflowAdmissionSnapshot.ResourceAddressSha(address, a.Sha256));
        }
        static string RawResources(string db) => Value(db, """
            SELECT hex(CAST(COALESCE((SELECT group_concat(conversation_id||':'||title||':'||revision,'|') FROM workflow_conversation_titles),'') AS BLOB))
                ||':'||hex(CAST(COALESCE((SELECT group_concat(conversation_id||':'||source_revision||':'||run_id||':'||effect_id||':'||checkpoint||':'||adopted_at,'|') FROM conversation_context_checkpoints),'') AS BLOB))
                ||':'||hex(CAST(COALESCE((SELECT group_concat(request_id||':'||conversation_id||':'||definition_id||':'||expected_revision||':'||requested_at||':'||COALESCE(consumed_by_run_id,'NULL')||':'||COALESCE(consumed_at,'NULL'),'|') FROM conversation_compaction_requests),'') AS BLOB))
                ||':'||hex(CAST(COALESCE((SELECT group_concat(request_id||':'||request||':'||response,'|') FROM workflow_conversation_renames WHERE request_id='slot-old-title'),'') AS BLOB))
                ||':'||hex(CAST(COALESCE((SELECT group_concat(kind||':'||conversation_id||':'||resource_id||':'||data_identity_sha256||':'||epoch||':'||required_head_sha256||':'||row_sha256,'|') FROM workflow_admission_resources_v1),'') AS BLOB));
            """);
        var db = Path.Combine(root, "slots.db"); var journal = new EventJournal(db); var legacy = CurrentStore(journal);
        var descriptor = new WorkflowCommandDescriptor("fixture.admission:command", 1, "Fixed slot command", Empty, Empty, []);
        WorkflowRun Prepare(WorkflowStore store, string id, string conversation)
        {
            var run = store.TryClaim(store.Submit(Submission(id, conversation)).Id)!;
            run = store.ApplyStep(run.Id, run.Revision, new(Empty, new InvokeWorkflowCommand(descriptor.Id, descriptor.Version, Empty)), descriptor);
            return store.DispatchEffect(run.Id, run.Revision);
        }
        WorkflowRun CompleteCheckpoint(WorkflowStore store, WorkflowRun run, string summary)
        {
            var effect = run.Effect ?? throw new InvalidOperationException("Owned slot effect is missing.");
            var checkpoint = new ContextCheckpoint(effect.Id, run.Submission.ConversationSequence, 0,
                [new("slot-fixed-proof", 0)], summary, effect.Id, true);
            run = store.CompleteEffect(run.Id, effect.Id, new(WorkflowEffectState.Succeeded, Empty) { ConversationCheckpoint = checkpoint });
            run = store.TryClaim(run.Id) ?? throw new InvalidOperationException("Owned slot continuation is not queued.");
            return store.ApplyStep(run.Id, run.Revision, new(Empty, new CompleteWorkflow(Empty)));
        }
        var baselineRun = CompleteCheckpoint(legacy, Prepare(legacy, "slot-baseline", cid), "Old anchored checkpoint");
        var oldTitle = legacy.RenameConversation(new("slot-old-title", "fixture.admission:flow", cid, 0, "Old custom title"));
        var oldPending = legacy.RequestConversationCompaction(new("slot-old-pending", "fixture.admission:flow", cid, journal.GetRevision(cid)));
        var old = Prepare(legacy, "slot-old-waiting", cid); old = legacy.Hold(old.Id, old.Revision, "Fixed retained uncertainty");
        var oldRunBytes = Capture(db, old.Id); var baselineBytes = Capture(db, baselineRun.Id);
        var raw = RawResources(db); var originalHeader = Value(db, "PRAGMA user_version;");
        var binding = Binding with { Epoch = 2, RequiredHeadSha256 = new string('2', 64) };
        WorkflowAdmissionSnapshot legacyCapture;
        using (var ro = Ro(db)) using (var tx = ro.BeginTransaction(deferred: true))
            legacyCapture = WorkflowStore.ReadAdmissionSnapshotReadOnly(ro, tx, binding, [old.Id, baselineRun.Id],
                [new(cid, WorkflowRetainedResourceKind.ConversationTitle, cid),
                 new(cid, WorkflowRetainedResourceKind.ConversationCheckpoint, cid),
                 new(cid, WorkflowRetainedResourceKind.CompactionRequest, oldPending.RequestId)]);
        var anchors = legacyCapture.RetainedResources.Select(Anchor).ToArray();
        var edges = anchors.Where(x => x.Address.Kind != WorkflowRetainedResourceKind.CompactionRequest).Select(x => new WorkflowResourceBaseline(x)).ToArray();
        var snapshot = WorkflowAdmissionSnapshot.CreateWithSlots(binding, legacyCapture.ExcludedRuns, anchors, edges);
        check(snapshot.ResourceFormat == 1 && snapshot.AddressedResources.Count == 3 && snapshot.Baselines.Count == 2 &&
            snapshot.SnapshotSha256 != legacyCapture.SnapshotSha256, "slot snapshot has a distinct versioned digest and explicit baseline edges");
        check(!WorkflowAdmissionController.Required(binding, snapshot).Execute(new(WorkflowAdmissionOperation.Run), _ => 1).Admitted &&
            !SlotsRequired(binding, legacyCapture, 1).Execute(new(WorkflowAdmissionOperation.Run), _ => 1).Admitted &&
            !SlotsRequired(binding, snapshot, 2).Execute(new(WorkflowAdmissionOperation.Run), _ => 1).Admitted,
            "v1/slot format mismatch never enables from DB presence or implicit policy");
        check(!WorkflowAdmissionController.RequiredWithSlots(binding, snapshot, requiredResourceFormat: 1, requiredMarkerFormat: 2)
            .Execute(new(WorkflowAdmissionOperation.Run), _ => 1).Admitted, "external head must explicitly require exact marker AND all-slot resource formats");
        check(Invalid(() => WorkflowAdmissionSnapshot.CreateWithSlots(binding, [], anchors.Concat(anchors))) &&
            Invalid(() => WorkflowAdmissionSnapshot.CreateWithSlots(binding, [], anchors, [edges[0], edges[0]])),
            "duplicate addressed anchors and duplicate baseline edges refuse");
        check(Invalid(() => WorkflowAdmissionSnapshot.CreateWithSlots(binding, [], Enumerable.Range(0, 4097).Select(i =>
        {
            var address = new WorkflowResourceAddress(WorkflowResourceRepresentation.Legacy, null, "slot-overflow-" + i,
                WorkflowRetainedResourceKind.ConversationTitle, "slot-overflow-" + i);
            return new WorkflowAddressedResourceAnchor(address, new string('a', 64), WorkflowAdmissionSnapshot.ResourceAddressSha(address, new string('a', 64)));
        }))), "4096 bound applies to COMBINED raw and versioned resources without truncation");
        var owner = SlotsRequired(binding, snapshot, 1);
        var store = new WorkflowStore(journal) { Admission = owner };
        check(Denied(() => store.Submit(Submission("slot-before-init", cid))) &&
            Value(db, "SELECT count(*) FROM sqlite_schema WHERE name LIKE 'workflow_%_slots_v1';") == "0",
            "required slot mode refuses missing feature and never initializes on mutation");
        store.InitializeAdmissionSlots(); store.InitializeAdmissionSlots();
        check(Value(db, "PRAGMA user_version;") == originalHeader && RawResources(db) == raw,
            "explicit idempotent slot initialization preserves journal6-13 and every old row/marker/receipt");
        var titleRead = store.ReadConversationTitleSlot(cid);
        var checkpointRead = store.ReadConversationCheckpointSlot(cid, long.MaxValue);
        check(titleRead is { Origin: WorkflowResourceOrigin.ReadOnlyBaseline, Value: "Old custom title" } &&
            titleRead.Selection.EffectiveRevision == oldTitle.TitleRevision && !titleRead.Selection.Present &&
            checkpointRead.Origin == WorkflowResourceOrigin.ReadOnlyBaseline && checkpointRead.Value?.Checkpoint.Summary == "Old anchored checkpoint",
            "explicit old custom title and checkpoint are passive baselines despite excluded owner");
        check(store.GetConversation("fixture.admission:flow", cid) is { Title: "Old custom title", TitleRevision: 1 } &&
            store.ListConversations("fixture.admission:flow").Conversations.Single(x => x.Id == cid).Title == titleRead.Value &&
            store.ListOwnerWorkflowConversations().Conversations.Single(x => x.Summary.Id == cid).Summary.Title == titleRead.Value,
            "exact/chat/owner title projections use the same explicit baseline");
        check(store.GetPendingConversationCompaction(cid) is null && oldPending.ConsumedByRunId is null,
            "old pending request remains historical and never occupies current pending selection");
        check(Denied(() => store.RenameConversation(new("slot-numeric-only", "fixture.admission:flow", cid, 1, "No"))) &&
            Denied(() => store.RequestConversationCompaction(new("slot-numeric-compaction", "fixture.admission:flow", cid, journal.GetRevision(cid)))),
            "unaddressed mutation APIs refuse in slot mode before minting a selection");
        var inheritedSource = store.ReadFirstCommittedRootUserInput(cid) ?? throw new InvalidOperationException("Owned baseline source is missing.");
        var inheritedWork = store.Submit(Submission("slot-inherited-name-work", "slot-inherited-name-chat") with
            { Caller = new(EventActorKind.Service, "fixture.admission") });
        var inheritedGuard = new SourceBoundConversationRenameGuard(
            new("slot-inherited-baseline-title", "fixture.admission:flow", cid, 1, "Never replace inherited custom"),
            inheritedWork.Id, inheritedWork.Submission.ConversationId, cid, inheritedSource.RequestId, inheritedSource.EventId,
            inheritedSource.EventSequence, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inheritedSource.UserText))),
            inheritedSource.DefinitionId, inheritedSource.DefinitionVersion, inheritedSource.ProjectId, "Old custom title", 1);
        check(store.RenameConversationFromSource(inheritedGuard, titleRead.Selection).SkipCode == "title-not-default" &&
            Value(db, "SELECT count(*) FROM workflow_title_slots_v1;") == "0",
            "inherited custom title keeps nondefault revision and source-bound naming cannot promote/overwrite it");
        var inheritedClaim = store.TryClaim(inheritedWork.Id)!;
        store.ApplyStep(inheritedClaim.Id, inheritedClaim.Revision, new(Empty, new CompleteWorkflow(Empty)));
        var noOp = store.RenameConversation(new("slot-noop-baseline", "fixture.admission:flow", cid, 1, "Old custom title"), titleRead.Selection);
        check(noOp.TitleRevision == 1 && Value(db, "SELECT count(*) FROM workflow_title_slots_v1;") == "0" &&
            store.ReadConversationTitleSlot(cid).Selection == titleRead.Selection,
            "same-value baseline rename records its own receipt but never copies/stamps baseline");
        var renamedRequest = new ConversationRenameRequest("slot-rename", "fixture.admission:flow", cid, 1, "Current title");
        var renamed = store.RenameConversation(renamedRequest, titleRead.Selection);
        var currentTitle = store.ReadConversationTitleSlot(cid);
        check(renamed.TitleRevision == 2 && currentTitle.Origin == WorkflowResourceOrigin.Current && currentTitle.Selection.Present &&
            currentTitle.Value == "Current title", "first real title mutation creates only the CURRENT namespace row");
        check(store.RenameConversation(renamedRequest, titleRead.Selection) == renamed,
            "exact addressed retry returns original receipt without substituting a later selection");
        check(Denied(() => store.RenameConversation(new("slot-stale-selection", "fixture.admission:flow", cid, 1, "Stale"), titleRead.Selection)) &&
            Denied(() => store.RenameConversation(new("slot-forged-binding", "fixture.admission:flow", cid, 2, "Stale"),
                currentTitle.Selection with { Binding = Binding })),
            "stale presence/hash and foreign-binding selections deny without a new receipt");
        check(Denied(() => store.RenameConversation(new("slot-malformed-selection", "fixture.admission:flow", cid, 2, "No"),
            currentTitle.Selection with { BodySha256 = "invalid" })) &&
            Value(db, "SELECT count(*) FROM workflow_conversation_renames WHERE request_id='slot-malformed-selection';") == "0",
            "only owner-bound selection proof validation becomes dedicated denial before serialization/action");
        Sql(db, "CREATE TABLE slot_audit(value INTEGER NOT NULL); CREATE TRIGGER slot_noop_audit AFTER UPDATE ON workflow_title_slots_v1 BEGIN INSERT INTO slot_audit VALUES(1); END;");
        try
        {
            var same = store.RenameConversation(new("slot-noop-current", "fixture.admission:flow", cid, 2, "Current title"), currentTitle.Selection);
            check(same.TitleRevision == 2 && Value(db, "SELECT count(*) FROM slot_audit;") == "0",
                "current title no-op leaves row/hash/revision untouched");
        }
        finally { Sql(db, "DROP TRIGGER slot_noop_audit;"); }
        check(store.GetConversation("fixture.admission:flow", cid)!.Title == "Current title" &&
            store.ListOwnerWorkflowConversations().Conversations.Single(x => x.Summary.Id == cid).Summary.TitleRevision == 2,
            "current title selection is shared by all navigation projections");
        var rootSource = store.ReadFirstCommittedRootUserInput(cid) ?? throw new InvalidOperationException("Owned source receipt is missing.");
        var nameWork = store.Submit(Submission("slot-name-work", "slot-name-work-chat") with
            { Caller = new(EventActorKind.Service, "fixture.admission") });
        var sourceGuard = new SourceBoundConversationRenameGuard(
            new("slot-inherited-custom", "fixture.admission:flow", cid, 2, "Never auto replace"),
            nameWork.Id, nameWork.Submission.ConversationId, cid, rootSource.RequestId, rootSource.EventId, rootSource.EventSequence,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rootSource.UserText))),
            rootSource.DefinitionId, rootSource.DefinitionVersion, rootSource.ProjectId, "Current title", 2);
        check(Denied(() => store.RenameConversationFromSource(sourceGuard)) &&
            store.RenameConversationFromSource(sourceGuard, currentTitle.Selection).SkipCode == "title-not-default" &&
            store.ReadSourceBoundConversationRenameReceipt(sourceGuard, currentTitle.Selection)?.SkipCode == "title-not-default",
            "source-bound rename requires addressed carrier, preserves explicit title and exposes exact passive receipt");
        var sourceBefore = Value(db, "SELECT count(*) FROM workflow_conversation_renames;");
        check(Denied(() => nextGuard()) && Value(db, "SELECT count(*) FROM workflow_conversation_renames;") == sourceBefore,
            "source-bound stale selection cannot mint even a skip receipt");
        SourceBoundConditionalRenameResult nextGuard() => store.RenameConversationFromSource(sourceGuard with
            { Rename = sourceGuard.Rename with { RequestId = "slot-source-stale" } }, titleRead.Selection);
        var completedNameWork = store.TryClaim(nameWork.Id)!;
        store.ApplyStep(completedNameWork.Id, completedNameWork.Revision, new(Empty, new CompleteWorkflow(Empty)));
        check(Denied(() => store.Submit(Submission("slot-stale-parent") with
            { ParentRunId = old.Id, Caller = new(EventActorKind.Service, "cerebral.coordination") })),
            "passive old baseline permission never admits a fresh child of a retained live parent");
        var pendingSelection = store.ReadConversationCompactionSlot(cid, "slot-current-pending").Selection;
        var pendingRequest = new ConversationCompactionRequest("slot-current-pending", "fixture.admission:flow", cid, journal.GetRevision(cid));
        var pending = store.RequestConversationCompaction(pendingRequest, pendingSelection);
        check(store.GetPendingConversationCompaction(cid)?.RequestId == pending.RequestId &&
            store.RequestConversationCompaction(pendingRequest, pendingSelection).RequestId == pending.RequestId,
            "old pending slot does not block one current request and exact retry");
        var duplicatePending = new ConversationCompactionRequest("slot-second-pending", "fixture.admission:flow", cid, journal.GetRevision(cid));
        var duplicateRefused = false;
        try { store.RequestConversationCompaction(duplicatePending, store.ReadConversationCompactionSlot(cid, duplicatePending.RequestId).Selection); }
        catch (WorkflowConflictException) { duplicateRefused = true; }
        check(duplicateRefused, "one current pending request per namespace is enforced");
        check(Denied(() => store.RequestConversationCompaction(new(oldPending.RequestId, "fixture.admission:flow", cid, oldPending.RequestedAtRevision),
            store.ReadConversationCompactionSlot(cid, oldPending.RequestId).Selection)) &&
            Denied(() => store.Submit(Submission("slot-old-consumer", cid) with { ConversationCompactionRequestId = oldPending.RequestId })),
            "historical RID collision and explicit old consume deny without stripping the request");
        var consumed = store.Submit(Submission("slot-consumer", cid) with { ConversationCompactionRequestId = pending.RequestId });
        check(store.GetPendingConversationCompaction(cid) is null &&
            store.ReadConversationCompactionSlot(cid, pending.RequestId).Value?.ConsumedByRunId == consumed.Id &&
            store.RequestConversationCompaction(pendingRequest, pendingSelection).ConsumedByRunId == consumed.Id,
            "current consume and run insertion commit atomically; consumed receipt remains its original current RID");
        var module = new FixtureModule(); var runtime = new WorkflowRuntime(store, new WorkflowRegistry([module]));
        check((await runtime.RunAdmittedAsync(consumed.Id)).RequireValue().Status == WorkflowStatus.Completed &&
            module.Handler.Calls == 1 && RawResources(db) == raw && Capture(db, old.Id) == oldRunBytes,
            "fresh SAME CID run progresses while old waiting run/raw resources/receipts remain exact");
        var cpRun = CompleteCheckpoint(store, Prepare(store, "slot-current-checkpoint", cid), "Current checkpoint");
        var currentCheckpoint = store.ReadConversationCheckpointSlot(cid, long.MaxValue);
        check(currentCheckpoint is { Origin: WorkflowResourceOrigin.Current, Value: not null } &&
            currentCheckpoint.Value.Checkpoint.Summary == "Current checkpoint" &&
            currentCheckpoint.Selection.Baseline is null && RawResources(db) == raw && Capture(db, baselineRun.Id) == baselineBytes,
            "fresh checkpoint mutation creates current slot and never rewrites its excluded baseline");
        check(store.ReadConversationCheckpointSlot(cid, currentCheckpoint.Value!.SourceRevision - 1).Value is null,
            "too-new current checkpoint is unavailable with NO fallback to older anchored baseline");
        check(store.GetLegacyCheckpointSource(cid, currentCheckpoint.Value.Checkpoint.Id, long.MaxValue) is null,
            "legacy exact fallback does not manufacture a versioned checkpoint source");
        var replayBytes = Capture(db, cpRun.Id);
        var replayHash = Value(db, "SELECT body_sha256 FROM workflow_checkpoint_slots_v1 WHERE conversation_id='slot-same-main' AND epoch=2;");
        store.CompleteEffect(cpRun.Id, currentCheckpoint.Value.Checkpoint.Id,
            store.GetEffectResult(cpRun.Id, currentCheckpoint.Value.Checkpoint.Id));
        check(Capture(db, cpRun.Id) == replayBytes &&
            Value(db, "SELECT body_sha256 FROM workflow_checkpoint_slots_v1 WHERE conversation_id='slot-same-main' AND epoch=2;") == replayHash,
            "exact confirmed checkpoint receipt retry is a no-op without a new resource hash or event");
        var refine = Prepare(store, "slot-refine", "slot-refine-chat");
        var firstEffect = refine.Effect ?? throw new InvalidOperationException("Owned refinement effect is missing.");
        var firstCheckpoint = new ContextCheckpoint(firstEffect.Id, refine.Submission.ConversationSequence, 0,
            [new("slot-refine-source", 0)], "First current refinement", firstEffect.Id, true);
        refine = store.CompleteEffect(refine.Id, firstEffect.Id,
            new(WorkflowEffectState.Succeeded, Empty) { ConversationCheckpoint = firstCheckpoint });
        refine = store.TryClaim(refine.Id)!;
        refine = store.ApplyStep(refine.Id, refine.Revision, new(Empty, new InvokeWorkflowCommand(descriptor.Id, descriptor.Version, Empty)), descriptor);
        refine = store.DispatchEffect(refine.Id, refine.Revision);
        var nextEffect = refine.Effect ?? throw new InvalidOperationException("Owned second refinement effect is missing.");
        var refinedCheckpoint = new ContextCheckpoint(nextEffect.Id, firstCheckpoint.ContextRevision + 1, 0,
            [new(firstCheckpoint.Id, firstCheckpoint.ContextRevision)], "Second current refinement", nextEffect.Id, true);
        refine = store.CompleteEffect(refine.Id, nextEffect.Id,
            new(WorkflowEffectState.Succeeded, Empty) { ConversationCheckpoint = refinedCheckpoint });
        var refinement = store.ReadConversationCheckpointSlot("slot-refine-chat", long.MaxValue);
        check(refinement.Value?.SourceRevision == refine.Submission.ConversationSequence &&
            refinement.Value.Checkpoint.Id == refinedCheckpoint.Id && refinement.Value.Checkpoint.CoveredSources.Contains(
                new(firstCheckpoint.Id, firstCheckpoint.ContextRevision)),
            "same-run current refinement retains admission cutoff and covers its exact prior current checkpoint");
        refine = store.TryClaim(refine.Id)!;
        store.ApplyStep(refine.Id, refine.Revision, new(Empty, new CompleteWorkflow(Empty)));
        var currentAddresses = new[]
        {
            currentTitle.Selection.Current,
            currentCheckpoint.Selection.Current,
            new WorkflowResourceAddress(WorkflowResourceRepresentation.EpochSlotV1, binding, cid, WorkflowRetainedResourceKind.CompactionRequest, pending.RequestId)
        };
        WorkflowAdmissionSnapshot captured;
        using (var ro = Ro(db)) using (var tx = ro.BeginTransaction(deferred: true))
        {
            captured = WorkflowStore.ReadAdmissionSnapshotWithSlotsReadOnly(ro, tx, binding, [old.Id, baselineRun.Id],
                anchors.Select(x => x.Address).Concat(currentAddresses).ToArray(), edges.Select(x => x.Anchor.Address).ToArray());
            check(captured.AddressedResources.Count == 6 && captured.Baselines.Count == 2 &&
                WorkflowStore.ValidateAdmissionSnapshotReadOnly(ro, tx, captured).SnapshotSha256 == captured.SnapshotSha256,
                "read-only snapshot shares exact legacy+slot codecs and validates explicit addressed selection");
            using var command = ro.CreateCommand(); command.Transaction = tx; command.CommandText = "SELECT 1;";
            check(Convert.ToInt64(command.ExecuteScalar()) == 1 && ro.State == System.Data.ConnectionState.Open,
                "addressed reader leaves borrowed connection and SAME transaction usable");
            check(Invalid(() => WorkflowStore.ReadAdmissionSnapshotWithSlotsReadOnly(ro, tx, binding, [],
                [currentAddresses[0], currentAddresses[0]], [])), "duplicate addressed RO selection refuses before any mutation");
        }
        // Forward and reverse select a NEW external head; they never relabel the old namespace.
        var nextBinding = binding with { Epoch = 3, RequiredHeadSha256 = new string('3', 64) };
        var priorTitleAnchor = captured.AddressedResources.Single(x => x.Address == currentAddresses[0]);
        var nextSnapshot = WorkflowAdmissionSnapshot.CreateWithSlots(nextBinding, captured.ExcludedRuns,
            [priorTitleAnchor], [new(priorTitleAnchor)]);
        var nextStore = new WorkflowStore(journal) { Admission = SlotsRequired(nextBinding, nextSnapshot, 1) };
        var nextRead = nextStore.ReadConversationTitleSlot(cid);
        check(nextRead.Origin == WorkflowResourceOrigin.ReadOnlyBaseline && nextRead.Value == "Current title" &&
            nextRead.Selection.EffectiveRevision == 2 && !nextRead.Selection.Present,
            "forward head selects only its explicit previous title baseline, without copying a row");
        var equalRevisionForeign = currentTitle.Selection with { Binding = nextBinding };
        check(Denied(() => nextStore.RenameConversation(new("slot-equal-revision-stale", "fixture.admission:flow", cid, 2, "No"),
                equalRevisionForeign)) &&
            Denied(() => nextStore.RenameConversation(renamedRequest, titleRead.Selection)),
            "equal numeric revision cannot bridge namespace and historical rename receipt cannot retarget");
        check(nextStore.ReadConversationRenameReceipt(renamedRequest, titleRead.Selection) == renamed &&
            nextStore.ReadConversationRenameReceipt(new("slot-old-title", "fixture.admission:flow", cid, 0, "Old custom title")) == oldTitle,
            "passive addressed AND legacy manual receipts remain exact/readable across the new head without title mutation");
        var noBaseline = new WorkflowStore(journal) { Admission = SlotsRequired(nextBinding,
            WorkflowAdmissionSnapshot.CreateWithSlots(nextBinding, [], []), 1) };
        check(noBaseline.ReadConversationTitleSlot(cid).Origin == WorkflowResourceOrigin.None &&
            noBaseline.GetConversation("fixture.admission:flow", cid)!.TitleRevision == 0 &&
            noBaseline.ReadConversationCheckpointSlot(cid, long.MaxValue).Value is null,
            "no explicit edge means no inherited raw/prior-epoch title/checkpoint fallback");
        var changedBaseline = priorTitleAnchor with { BodySha256 = new string('f', 64),
            AddressSha256 = WorkflowAdmissionSnapshot.ResourceAddressSha(priorTitleAnchor.Address, new string('f', 64)) };
        var badBaseline = new WorkflowStore(journal) { Admission = SlotsRequired(nextBinding,
            WorkflowAdmissionSnapshot.CreateWithSlots(nextBinding, [], [changedBaseline], [new(changedBaseline)]), 1) };
        check(Denied(() => badBaseline.ReadConversationTitleSlot(cid)), "mismatched restored baseline hash fails closed without latest fallback/repair");
        var reverseBinding = nextBinding with { Epoch = 4, RequiredHeadSha256 = new string('4', 64) };
        var reverse = new WorkflowStore(journal) { Admission = SlotsRequired(reverseBinding,
            WorkflowAdmissionSnapshot.CreateWithSlots(reverseBinding, [], anchors, edges), 1) };
        check(reverse.ReadConversationTitleSlot(cid).Value == "Old custom title" &&
            reverse.ReadConversationCheckpointSlot(cid, long.MaxValue).Value?.Checkpoint.Summary == "Old anchored checkpoint" &&
            reverse.GetPendingConversationCompaction(cid) is null,
            "supported reverse uses explicit old baseline edges but does not resume old namespace/pending work");
        // Final proof failure must roll back row, hash, receipt and event; SQLite action errors stay genuine.
        var beforeTitle = store.ReadConversationTitleSlot(cid); var beforeHeader = Value(db, "SELECT body_sha256||':'||title||':'||revision FROM workflow_title_slots_v1 WHERE epoch=2;");
        Sql(db, "CREATE TRIGGER slot_corrupt_title AFTER UPDATE OF title ON workflow_title_slots_v1 WHEN NEW.epoch=2 BEGIN UPDATE workflow_title_slots_v1 SET title=x'0102' WHERE epoch=2 AND conversation_id=NEW.conversation_id; END;");
        try
        {
            check(Denied(() => store.RenameConversation(new("slot-final-proof", "fixture.admission:flow", cid, 2, "Rejected"), beforeTitle.Selection)) &&
                Value(db, "SELECT body_sha256||':'||title||':'||revision FROM workflow_title_slots_v1 WHERE epoch=2;") == beforeHeader &&
                Value(db, "SELECT count(*) FROM workflow_conversation_renames WHERE request_id='slot-final-proof';") == "0",
                "malformed final slot proof yields dedicated denial and atomically rolls back row/hash/receipt");
        }
        finally { Sql(db, "DROP TRIGGER slot_corrupt_title;"); }
        Sql(db, "CREATE TRIGGER slot_corrupt_final_hash AFTER UPDATE OF body_sha256 ON workflow_title_slots_v1 WHEN NEW.epoch=2 BEGIN UPDATE workflow_title_slots_v1 SET title=x'0102' WHERE epoch=2 AND conversation_id=NEW.conversation_id; END;");
        try
        {
            check(Denied(() => store.RenameConversation(new("slot-after-proof", "fixture.admission:flow", cid, 2, "Rejected"), beforeTitle.Selection)) &&
                Value(db, "SELECT body_sha256||':'||title||':'||revision FROM workflow_title_slots_v1 WHERE epoch=2;") == beforeHeader &&
                Value(db, "SELECT count(*) FROM workflow_conversation_renames WHERE request_id='slot-after-proof';") == "0",
                "proof-stamp trigger mutation is caught by final readback without another write/retry and all rows/receipt roll back");
        }
        finally { Sql(db, "DROP TRIGGER slot_corrupt_final_hash;"); }
        Sql(db, "CREATE TRIGGER slot_sqlite_action BEFORE UPDATE OF title ON workflow_title_slots_v1 BEGIN SELECT RAISE(ABORT,'fixed-owned-action'); END;");
        try
        {
            var actionFailed = false;
            try { store.RenameConversation(new("slot-action-error", "fixture.admission:flow", cid, 2, "No"), beforeTitle.Selection); }
            catch (SqliteException) { actionFailed = true; }
            check(actionFailed && Value(db, "SELECT count(*) FROM workflow_conversation_renames WHERE request_id='slot-action-error';") == "0",
                "ordinary SQLite action failure is not converted to policy denial and rolls back receipt");
        }
        finally { Sql(db, "DROP TRIGGER slot_sqlite_action;"); }
        foreach (var corruption in new[] { "type", "identity", "delete" })
        {
            var proofId = "slot-final-" + corruption; var proofCid = proofId + "-chat";
            var proofRun = Prepare(store, proofId, proofCid);
            var proofEffect = proofRun.Effect ?? throw new InvalidOperationException("Owned final effect is missing.");
            var proofBefore = Capture(db, proofRun.Id); var proofHead = journal.GetRevision(proofCid);
            var proofCheckpoint = new ContextCheckpoint(proofEffect.Id, proofRun.Submission.ConversationSequence, 0,
                [new("slot-fixed-proof", 0)], "Must roll back", proofEffect.Id, true);
            var corruptSql = corruption == "type" ? "UPDATE workflow_checkpoint_slots_v1 SET checkpoint=x'0102' WHERE conversation_id=NEW.conversation_id;" :
                corruption == "identity" ? "UPDATE workflow_checkpoint_slots_v1 SET conversation_id='slot-wrong-identity' WHERE conversation_id=NEW.conversation_id;" :
                "DELETE FROM workflow_checkpoint_slots_v1 WHERE conversation_id=NEW.conversation_id;";
            Sql(db, "CREATE TRIGGER slot_final_checkpoint AFTER INSERT ON workflow_checkpoint_slots_v1 WHEN NEW.conversation_id='" + proofCid + "' BEGIN " + corruptSql + " END;");
            try
            {
                check(Denied(() => store.CompleteEffect(proofRun.Id, proofEffect.Id,
                        new(WorkflowEffectState.Succeeded, Empty) { ConversationCheckpoint = proofCheckpoint })) &&
                    Capture(db, proofRun.Id) == proofBefore && journal.GetRevision(proofCid) == proofHead &&
                    Value(db, "SELECT count(*) FROM workflow_checkpoint_slots_v1 WHERE conversation_id IN ('" + proofCid + "','slot-wrong-identity');") == "0" &&
                    Value(db, "SELECT count(*) FROM workflow_effect_results WHERE run_id='" + proofId + "';") == "0",
                    "final checkpoint type/identity/deletion proof denial rolls back effect receipt/event/run/slot/hash at dispatched boundary");
            }
            finally { Sql(db, "DROP TRIGGER slot_final_checkpoint;"); }
        }
        // Malformed current cache proof is an optional miss; pure fresh SAME CID remains eligible.
        var cacheHash = Value(db, "SELECT body_sha256 FROM workflow_checkpoint_slots_v1 WHERE epoch=2;");
        var cacheJson = Value(db, "SELECT checkpoint FROM workflow_checkpoint_slots_v1 WHERE epoch=2;");
        Sql(db, "UPDATE workflow_checkpoint_slots_v1 SET checkpoint=x'0102' WHERE epoch=2;");
        using (var ro = Ro(db)) using (var tx = ro.BeginTransaction(deferred: true))
        {
            var badType = false;
            try { WorkflowStore.ReadAdmissionSnapshotWithSlotsReadOnly(ro, tx, binding, [], [currentAddresses[1]], []); }
            catch (InvalidDataException) { badType = true; }
            using var q = ro.CreateCommand(); q.Transaction = tx; q.CommandText = "SELECT 1;";
            check(badType && Convert.ToInt64(q.ExecuteScalar()) == 1,
                "read-only versioned storage-type refusal preserves borrowed snapshot and never repairs");
        }
        var cacheCandidate = new ConversationIdleCheckpoint(cpRun.Id, cpRun.Revision, journal.GetRevision(cid),
            cpRun.Submission.ConversationSequence, "fixed", new ContextWindow(0, 0, []), currentCheckpoint.Value.Checkpoint,
            currentCheckpoint.Value, Empty) { ResourceSelection = currentCheckpoint.Selection };
        var miss = store.Submit(Submission("slot-optional-miss", cid), cacheCandidate, "fixed");
        check((await runtime.RunAdmittedAsync(miss.Id)).RequireValue().Status == WorkflowStatus.Completed &&
            Value(db, "SELECT body_sha256 FROM workflow_checkpoint_slots_v1 WHERE epoch=2;") == cacheHash &&
            Value(db, "SELECT typeof(checkpoint) FROM workflow_checkpoint_slots_v1 WHERE epoch=2;") == "blob",
            "malformed optional current checkpoint becomes cache miss, no proof stamp, SAME CID pure completion succeeds");
        // Restore only this owned fixture corruption; production has no repair path.
        using (var c = Open(db)) using (var q = c.CreateCommand())
        {
            q.CommandText = "UPDATE workflow_checkpoint_slots_v1 SET checkpoint=$checkpoint WHERE epoch=2;";
            q.Parameters.AddWithValue("$checkpoint", cacheJson);
            q.ExecuteNonQuery();
        }
        var freshDefault = store.Submit(Submission("slot-default-noop", "slot-default-chat"));
        freshDefault = store.TryClaim(freshDefault.Id)!;
        store.ApplyStep(freshDefault.Id, freshDefault.Revision, new(Empty, new CompleteWorkflow(Empty)));
        var defaultSelection = store.ReadConversationTitleSlot("slot-default-chat");
        var defaultTitle = store.GetConversation("fixture.admission:flow", "slot-default-chat")!.Title;
        var defaultNoOp = store.RenameConversation(new("slot-default-title-noop", "fixture.admission:flow", "slot-default-chat", 0, defaultTitle), defaultSelection.Selection);
        check(defaultSelection.Origin == WorkflowResourceOrigin.None && defaultNoOp.TitleRevision == 0 &&
            Value(db, "SELECT count(*) FROM workflow_title_slots_v1 WHERE conversation_id='slot-default-chat';") == "0",
            "default-title no-op does not manufacture an explicit current custom title");
        var idleBaseline = store.ReadConversationCheckpointSlot(cid, long.MaxValue);
        string idleSourceId; long idleSourceSequence;
        using (var c = Open(db)) using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT event_id,sequence FROM conversation_events WHERE conversation_id=$cid AND json_extract(payload,'$.turnId')=$run AND json_extract(payload,'$.type')=$type ORDER BY sequence LIMIT 1;";
            q.Parameters.AddWithValue("$cid", cid); q.Parameters.AddWithValue("$run", consumed.Id); q.Parameters.AddWithValue("$type", CerebralEventTypes.Message);
            using var row = q.ExecuteReader(); if (!row.Read()) throw new InvalidOperationException("Owned idle source is missing.");
            idleSourceId = row.GetString(0); idleSourceSequence = row.GetInt64(1);
        }
        var idleHead = journal.GetRevision(cid);
        var idleWindow = new ContextWindow(idleHead, 0, [new(idleSourceId, "fixture", "history", idleSourceSequence,
            ContextRequirement.Reducible, [new("user", [new TextContentPart("Fixed earlier fixture input")])], BeforeCurrentInput: true)],
            idleBaseline.Value!.Checkpoint);
        var idleCheckpoint = new ContextCheckpoint("slot-positive-idle", idleHead, 0, ContextValidation.GetCoveredManifest(idleWindow),
            "Idle current summary", "slot-positive-idle", true) { SourceLocators = ContextValidation.GetCoveredLocators(idleWindow) };
        var idleCandidate = new ConversationIdleCheckpoint(miss.Id, store.Get(miss.Id).Revision, idleHead,
            miss.Submission.ConversationSequence, "fixed", idleWindow, idleCheckpoint, idleBaseline.Value, Empty)
            { ResourceSelection = idleBaseline.Selection };
        var idleAdopted = store.Submit(Submission("slot-positive-idle-input", cid), idleCandidate, "fixed");
        check(idleAdopted.Submission.ConversationSequence == idleHead + 1 &&
            store.ReadConversationCheckpointSlot(cid, long.MaxValue).Value?.Checkpoint.Id == idleCheckpoint.Id,
            "addressed optional idle adoption commits CURRENT slot and receipt before exact fresh input sequence capture");
        check((await runtime.RunAdmittedAsync(idleAdopted.Id)).RequireValue().Status == WorkflowStatus.Completed,
            "fresh same-CID turn after valid addressed idle adoption completes normally");
        var partialDb = Path.Combine(root, "slots-partial.db"); var partialJournal = new EventJournal(partialDb);
        var partial = new WorkflowStore(partialJournal) { Admission = SlotsRequired(binding,
            WorkflowAdmissionSnapshot.CreateWithSlots(binding, [], []), 1) };
        check(Denied(() => partial.InitializeAdmissionSlots()), "slot initialization cannot initialize a missing epoch feature");
        partial.InitializeAdmissionEpoch(); partial.InitializeAdmissionSlots();
        Sql(partialDb, "DROP INDEX workflow_compaction_slots_v1_pending;");
        check(Denied(() => partial.InitializeAdmissionSlots()) && Denied(() => partial.Submit(Submission("slot-partial-write"))) &&
            Value(partialDb, "SELECT count(*) FROM sqlite_schema WHERE name='workflow_compaction_slots_v1_pending';") == "0",
            "partial slot feature refuses restart/mutation and explicit initializer does not repair");
        check(RawResources(db) == raw && Capture(db, old.Id) == oldRunBytes && Capture(db, baselineRun.Id) == baselineBytes,
            "all old raw resources/markers/receipts/run/effect/event bytes remain exact across current/forward/reverse operations");
        await owner.CloseAndDrainAsync();
        check(store.ReadConversationTitleSlot(cid).Value == "Current title" &&
            store.ReadConversationCheckpointSlot(cid, long.MaxValue).Value?.Checkpoint.Summary == "Idle current summary",
            "closing execution admission preserves passive current/baseline reads");
        await nextStore.Admission.CloseAndDrainAsync(); await noBaseline.Admission.CloseAndDrainAsync();
        await badBaseline.Admission.CloseAndDrainAsync(); await reverse.Admission.CloseAndDrainAsync();
        await partial.Admission.CloseAndDrainAsync();
    }

    // INTERNAL HELPER/BUDGET controls only: exact private members, real reservation/owned SQLite.
    // No public admission-path proof is inferred from this deliberately closed reflection seam.
    private static async Task ResourceProofBudgetCases(string root, Action<bool, string> check)
    {
        var storeType = typeof(WorkflowStore);
        const System.Reflection.BindingFlags nestedFlags = System.Reflection.BindingFlags.NonPublic;
        const System.Reflection.BindingFlags instanceFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        const System.Reflection.BindingFlags staticFlags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var budgetType = storeType.GetNestedType("AdmissionReadBudget", nestedFlags) ?? throw new InvalidOperationException("Fixed budget type missing.");
        var mutationType = storeType.GetNestedType("MutationContext", nestedFlags) ?? throw new InvalidOperationException("Fixed mutation type missing.");
        var ctor = mutationType.GetConstructor(instanceFlags, null, [typeof(WorkflowAdmissionController), typeof(WorkflowAdmissionContext)], null)
            ?? throw new InvalidOperationException("Fixed mutation constructor missing.");
        var budgetProperty = mutationType.GetProperty("ReadBudget", instanceFlags) ?? throw new InvalidOperationException("Fixed budget property missing.");
        var ownerProperty = mutationType.GetProperty("Owner", instanceFlags) ?? throw new InvalidOperationException("Fixed owner property missing.");
        var remainingProperty = budgetType.GetProperty("Remaining", instanceFlags) ?? throw new InvalidOperationException("Fixed remaining property missing.");
        var consume = budgetType.GetMethod("Consume", instanceFlags, null, [typeof(long)], null) ?? throw new InvalidOperationException("Fixed Consume missing.");
        var maximum = storeType.GetField("MaximumAdmissionReadBytes", staticFlags) ?? throw new InvalidOperationException("Fixed bound missing.");
        var contextsField = storeType.GetField("mutationContexts", staticFlags) ?? throw new InvalidOperationException("Fixed context table missing.");
        var tableType = typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>).MakeGenericType(typeof(SqliteTransaction), mutationType);
        var add = tableType.GetMethod("Add", instanceFlags, null, [typeof(SqliteTransaction), mutationType], null) ?? throw new InvalidOperationException("Fixed context Add missing.");
        var remove = tableType.GetMethod("Remove", instanceFlags, null, [typeof(SqliteTransaction)], null) ?? throw new InvalidOperationException("Fixed context Remove missing.");
        var read = storeType.GetMethod("ReadAdmissionResourceSha", staticFlags, null,
            [typeof(SqliteConnection), typeof(SqliteTransaction), typeof(WorkflowAdmissionResourceKey), budgetType], null)
            ?? throw new InvalidOperationException("Fixed resource proof reader missing.");
        var capture = storeType.GetMethod("CaptureAdmissionResource", staticFlags, null,
            [typeof(SqliteConnection), typeof(SqliteTransaction), typeof(WorkflowAdmissionResourceKey)], null)
            ?? throw new InvalidOperationException("Fixed resource proof capture missing.");
        check(budgetProperty.DeclaringType == mutationType && budgetProperty.PropertyType == budgetType && budgetProperty.GetMethod is not null &&
            ownerProperty.DeclaringType == mutationType && ownerProperty.PropertyType == typeof(WorkflowAdmissionController) &&
            remainingProperty.DeclaringType == budgetType && remainingProperty.PropertyType == typeof(long) && remainingProperty.GetMethod is not null &&
            consume.DeclaringType == budgetType && consume.ReturnType == typeof(void) && !consume.IsStatic &&
            maximum.IsLiteral && maximum.FieldType == typeof(long) && (long)maximum.GetRawConstantValue()! == 64L * 1024 * 1024 &&
            contextsField.IsStatic && contextsField.IsInitOnly && contextsField.FieldType == tableType &&
            add.DeclaringType == tableType && add.ReturnType == typeof(void) && remove.DeclaringType == tableType && remove.ReturnType == typeof(bool) &&
            read.DeclaringType == storeType && read.IsPrivate && read.IsStatic && read.ReturnType == typeof(string) &&
            capture.DeclaringType == storeType && capture.IsPrivate && capture.IsStatic && capture.ReturnType == typeof(void),
            "INTERNAL HELPER/BUDGET exact fixed metadata signatures; no member/path fallback");
        var contexts = contextsField.GetValue(null) ?? throw new InvalidOperationException("Fixed context table is absent.");
        var database = Path.Combine(root, "resource-proof-budget.db"); var seed = CurrentStore(new EventJournal(database));
        seed.Submit(Submission("budget-resource"));
        seed.RenameConversation(new("budget-resource-title", "fixture.admission:flow", "budget-resource", 0, "Fixed budget row"));
        try
        {
            foreach (var markerBoundary in new[] { false, true })
            {
                var controller = WorkflowAdmissionController.Required(Binding, WorkflowAdmissionSnapshot.Create(Binding, []));
                WorkflowAdmissionDenial? observed = null; var removed = false; var usable = false;
                try
                {
                    var outcome = controller.Execute(new(WorkflowAdmissionOperation.Maintenance), realContext =>
                    {
                        SqliteConnection? connection = null; SqliteTransaction? transaction = null; var associated = false;
                        var expectedInvocation = false; Exception? primary = null; var cleanup = new List<Exception>();
                        try
                        {
                            connection = Open(database); transaction = connection.BeginTransaction(deferred: false);
                            var mutation = ctor.Invoke([controller, realContext]);
                            if (!ReferenceEquals(ownerProperty.GetValue(mutation), controller) || controller.Snapshot!.Binding != Binding)
                                throw new InvalidOperationException("Fixed proof owner did not bind.");
                            var budget = budgetProperty.GetValue(mutation) ?? throw new InvalidOperationException("Fixed budget is absent.");
                            add.Invoke(contexts, [transaction, mutation]); associated = true;
                            var initial = (long)remainingProperty.GetValue(budget)!;
                            if (initial != 64L * 1024 * 1024) throw new InvalidOperationException("Fixed budget changed.");
                            var key = new WorkflowAdmissionResourceKey("budget-resource", WorkflowRetainedResourceKind.ConversationTitle, "budget-resource");
                            long leave = 128;
                            if (markerBoundary)
                            {
                                // Measure the actual shared reader's cost, not a copied byte formula.
                                if (read.Invoke(null, [connection, transaction, key, budget]) is not string hash || hash.Length != 64)
                                    throw new InvalidOperationException("Fixed calibration proof did not succeed.");
                                var cost = initial - (long)remainingProperty.GetValue(budget)!;
                                if (cost <= 128 || cost > 1024 * 1024 + 128) throw new InvalidOperationException("Fixed row cost is outside its bound.");
                                leave = checked(cost + 255); // Row succeeds; the actual Capture.Consume(256) must refuse.
                            }
                            var available = (long)remainingProperty.GetValue(budget)!;
                            if (leave >= available) throw new InvalidOperationException("Fixed near-boundary setup changed.");
                            consume.Invoke(budget, [available - leave]); // Never overwrite/reset a counter.
                            expectedInvocation = true;
                            if (markerBoundary) capture.Invoke(null, [connection, transaction, key]);
                            else read.Invoke(null, [connection, transaction, key, budget]);
                        }
                        catch (Exception e) { primary = e; }
                        finally
                        {
                            if (associated)
                            {
                                try
                                {
                                    if (remove.Invoke(contexts, [transaction!]) is not true) throw new InvalidOperationException("Owned context removal failed.");
                                    removed = true;
                                }
                                catch (Exception e) { cleanup.Add(e); }
                            }
                            if (transaction is not null && connection is not null)
                            {
                                try
                                {
                                    using var q = connection.CreateCommand(); q.Transaction = transaction; q.CommandText = "SELECT 1;";
                                    usable = Convert.ToInt64(q.ExecuteScalar()) == 1;
                                    if (!usable) throw new InvalidOperationException("Owned borrowed transaction is unusable.");
                                }
                                catch (Exception e) { cleanup.Add(e); }
                                try { transaction.Rollback(); } catch (Exception e) { cleanup.Add(e); }
                            }
                            if (transaction is not null) try { transaction.Dispose(); } catch (Exception e) { cleanup.Add(e); }
                            if (connection is not null) try { connection.Dispose(); } catch (Exception e) { cleanup.Add(e); }
                        }
                        if (cleanup.Count != 0)
                        {
                            if (primary is not null) cleanup.Insert(0, primary);
                            throw new AggregateException("Owned budget-control cleanup failed.", cleanup);
                        }
                        // Only the target proof's EXACT inner policy denial is rethrown to the real
                        // controller. Reflection/setup/calibration/Consume failures cannot count as refusal.
                        if (expectedInvocation && primary is System.Reflection.TargetInvocationException invocation &&
                            invocation.InnerException?.GetType() == typeof(WorkflowAdmissionDeniedException))
                        {
                            var inner = (WorkflowAdmissionDeniedException)invocation.InnerException!;
                            observed = inner.Denial;
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
                        }
                        if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
                        return 0;
                    });
                    check(!outcome.Admitted && observed is { Code: WorkflowAdmissionDenialCode.AnchorMismatch } &&
                        observed.Epoch == Binding.Epoch && outcome.Denial == observed && removed && usable,
                        markerBoundary ? "INTERNAL HELPER/BUDGET exact Capture256 policy denial; same owner; removed context/usable transaction" :
                            "INTERNAL HELPER/BUDGET exact row aggregate policy denial; same owner; removed context/usable transaction");
                }
                finally { await controller.CloseAndDrainAsync(); }
            }
        }
        finally { await seed.Admission.CloseAndDrainAsync(); }
    }
    private static async Task ResourceProofCases(string root, Action<bool, string> check)
    {
        static void Sql(string database, string text)
        { using var c = Open(database); using var q = c.CreateCommand(); q.CommandText = text; q.ExecuteNonQuery(); }
        static string Value(string database, string text)
        { using var c = Open(database); using var q = c.CreateCommand(); q.CommandText = text; return Convert.ToString(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!; }
        static bool ProofDenied(Action action)
        {
            try { action(); return false; }
            catch (WorkflowAdmissionDeniedException e)
            { return e.Denial.Code == WorkflowAdmissionDenialCode.AnchorMismatch && e.Denial.Epoch == Binding.Epoch; }
        }
        var db = Path.Combine(root, "resource-proof.db"); var journal = new EventJournal(db); var store = CurrentStore(journal);
        foreach (var kind in new[] { "storage", "size" })
        {
            var cid = "proof-" + kind; var run = store.Submit(Submission(cid));
            store.RenameConversation(new(cid + "-title", "fixture.admission:flow", cid, 0, "Fixed current title"));
            using (var c = Open(db)) using (var q = c.CreateCommand())
            {
                q.CommandText = "UPDATE workflow_conversation_titles SET title=$value WHERE conversation_id=$id;";
                q.Parameters.AddWithValue("$id", cid);
                q.Parameters.AddWithValue("$value", kind == "storage" ? (object)new byte[] { 1, 2, 3 } : new string('x', 1024 * 1024 + 1));
                q.ExecuteNonQuery();
            }
            var body = Value(db, "SELECT hex(CAST(title AS BLOB))||':'||revision FROM workflow_conversation_titles WHERE conversation_id='" + cid + "';");
            var marker = Value(db, "SELECT row_sha256 FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='" + cid + "';");
            var before = Capture(db, run.Id);
            check(ProofDenied(() => store.RenameConversation(new(cid + "-refuse", "fixture.admission:flow", cid, 1, "Valid action input"))) &&
                Value(db, "SELECT hex(CAST(title AS BLOB))||':'||revision FROM workflow_conversation_titles WHERE conversation_id='" + cid + "';") == body &&
                Value(db, "SELECT row_sha256 FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='" + cid + "';") == marker &&
                Capture(db, run.Id) == before && Value(db, "SELECT count(*) FROM workflow_conversation_renames WHERE request_id='" + cid + "-refuse';") == "0",
                "malformed resource storage/size is exact proof denial before body/marker/receipt/event changes");
        }
        var consumedSource = store.Submit(Submission("proof-cid-source"));
        var claimed = store.TryClaim(consumedSource.Id)!;
        store.ApplyStep(claimed.Id, claimed.Revision, new(Empty, new CompleteWorkflow(Empty)));
        store.RequestConversationCompaction(new("proof-cid-request", "fixture.admission:flow", consumedSource.Submission.ConversationId,
            journal.GetRevision(consumedSource.Submission.ConversationId)));
        Sql(db, "UPDATE conversation_compaction_requests SET conversation_id='wrong-owned-cid' WHERE request_id='proof-cid-request';");
        var oldRequest = Value(db, "SELECT conversation_id||':'||COALESCE(consumed_by_run_id,'null') FROM conversation_compaction_requests WHERE request_id='proof-cid-request';");
        var oldHead = journal.GetRevision(consumedSource.Submission.ConversationId);
        check(ProofDenied(() => store.Submit(Submission("proof-cid-next", consumedSource.Submission.ConversationId) with { ConversationCompactionRequestId = "proof-cid-request" })) &&
            Value(db, "SELECT conversation_id||':'||COALESCE(consumed_by_run_id,'null') FROM conversation_compaction_requests WHERE request_id='proof-cid-request';") == oldRequest &&
            journal.GetRevision(consumedSource.Submission.ConversationId) == oldHead &&
            Value(db, "SELECT count(*) FROM workflow_runs WHERE id='proof-cid-next';") == "0",
            "direct explicit compaction resource identity refusal stays typed and nonmutating");
        // This deterministic trigger invalidates the final proof after a valid original capture.
        var final = store.Submit(Submission("proof-final-title"));
        store.RenameConversation(new("proof-final-title1", "fixture.admission:flow", final.Id, 0, "Before final proof"));
        var finalMarker = Value(db, "SELECT row_sha256 FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='proof-final-title';");
        var finalBefore = Capture(db, final.Id);
        Sql(db, "CREATE TRIGGER proof_corrupt_title AFTER UPDATE ON workflow_conversation_titles WHEN NEW.conversation_id='proof-final-title' AND typeof(NEW.title)='text' BEGIN UPDATE workflow_conversation_titles SET title=x'0102' WHERE conversation_id=NEW.conversation_id; END;");
        try
        {
            check(ProofDenied(() => store.RenameConversation(new("proof-final-title2", "fixture.admission:flow", final.Id, 1, "Valid replacement"))) &&
                store.GetConversation("fixture.admission:flow", final.Id)!.Title == "Before final proof" &&
                Value(db, "SELECT row_sha256 FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='proof-final-title';") == finalMarker &&
                Value(db, "SELECT count(*) FROM workflow_conversation_renames WHERE request_id='proof-final-title2';") == "0" && Capture(db, final.Id) == finalBefore,
                "final resource type proof denial atomically rolls back valid action body/marker/receipt/events");
        }
        finally { Sql(db, "DROP TRIGGER proof_corrupt_title;"); }
        foreach (var finalBoundary in new[] { false, true })
        {
            var cid = finalBoundary ? "proof-runtime-final" : "proof-runtime-before";
            var module = new FixtureModule(); var runtime = new WorkflowRuntime(store, new WorkflowRegistry([module]));
            var run = store.Submit(Submission(cid));
            if (!finalBoundary)
                Sql(db, "INSERT INTO conversation_context_checkpoints VALUES('" + cid + "',0,'" + cid + "','fixed-old-proof',x'0102','2026-01-01T00:00:00+00:00');");
            else
                Sql(db, "CREATE TRIGGER proof_corrupt_checkpoint AFTER INSERT ON conversation_context_checkpoints WHEN NEW.conversation_id='" + cid + "' BEGIN UPDATE conversation_context_checkpoints SET checkpoint=x'0102' WHERE conversation_id=NEW.conversation_id; END;");
            var release = new TaskCompletionSource<WorkflowCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            module.Handler.Pending = release.Task;
            var original = runtime.RunAdmittedAsync(run.Id);
            Exception? runtimePrimary = null;
            try
            {
                await module.Handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var dispatched = store.Get(run.Id); var baseline = Capture(db, run.Id);
                var resourceBodyBefore = Value(db, "SELECT count(*)||':'||COALESCE(group_concat(hex(CAST(checkpoint AS BLOB))),'') FROM conversation_context_checkpoints WHERE conversation_id='" + cid + "';");
                var resourceMarkerBefore = Value(db, "SELECT count(*)||':'||COALESCE(group_concat(row_sha256),'') FROM workflow_admission_resources_v1 WHERE kind=1 AND conversation_id='" + cid + "';");
                check(dispatched.Effect?.State == WorkflowEffectState.Dispatched && module.Handler.Calls == 1,
                    "scripted runtime baseline is AFTER actual owned dispatch and BEFORE result release");
                var effect = dispatched.Effect!;
                var checkpoint = new ContextCheckpoint(effect.Id, dispatched.Submission.ConversationSequence, 0,
                    [new("fixed-proof-source", 0)], "Fixed owned checkpoint", effect.Id, true);
                release.TrySetResult(new(WorkflowEffectState.Succeeded, Empty) { ConversationCheckpoint = checkpoint });
                var outcome = await original.WaitAsync(TimeSpan.FromSeconds(5));
                check(!outcome.Admitted && outcome.Denial is { Code: WorkflowAdmissionDenialCode.AnchorMismatch } denial && denial.Epoch == Binding.Epoch &&
                    Capture(db, run.Id) == baseline && store.Get(run.Id).Effect?.State == WorkflowEffectState.Dispatched && module.Handler.Calls == 1 &&
                    Value(db, "SELECT count(*)||':'||COALESCE(group_concat(hex(CAST(checkpoint AS BLOB))),'') FROM conversation_context_checkpoints WHERE conversation_id='" + cid + "';") == resourceBodyBefore &&
                    Value(db, "SELECT count(*)||':'||COALESCE(group_concat(row_sha256),'') FROM workflow_admission_resources_v1 WHERE kind=1 AND conversation_id='" + cid + "';") == resourceMarkerBefore &&
                    Value(db, "SELECT count(*) FROM workflow_effect_results WHERE run_id='" + cid + "';") == "0",
                    "before/final runtime resource proof denial retains dispatched boundary with no Hold/Fail/replay/completion/Unknown fabrication");
            }
            catch (Exception e) { runtimePrimary = e; throw; }
            finally
            {
                release.TrySetResult(new(WorkflowEffectState.Succeeded, Empty));
                var cleanup = new List<Exception>();
                try { await original; } catch (Exception e) { if (!ReferenceEquals(e, runtimePrimary)) cleanup.Add(e); }
                if (finalBoundary) try { Sql(db, "DROP TRIGGER proof_corrupt_checkpoint;"); } catch (Exception e) { cleanup.Add(e); }
                if (cleanup.Count != 0)
                {
                    if (runtimePrimary is not null) cleanup.Insert(0, runtimePrimary);
                    throw new AggregateException("Owned runtime-proof cleanup failed.", cleanup);
                }
            }
        }
        foreach (var sqliteFailure in new[] { false, true })
        {
            var module = new OrdinaryProofActionModule(db, sqliteFailure);
            var runtime = new WorkflowRuntime(store, new WorkflowRegistry([module]));
            var run = store.Submit(Submission(sqliteFailure ? "ordinary-sqlite" : "ordinary-invalid-data") with
                { DefinitionId = module.Descriptor.Id, DefinitionVersion = module.Descriptor.Version });
            var outcome = await runtime.RunAdmittedAsync(run.Id);
            check(outcome.Admitted && outcome.RequireValue().Status == WorkflowStatus.Failed && module.Calls == 1 &&
                (sqliteFailure ? module.Observed is SqliteException { SqliteErrorCode: 1 } : module.Observed is InvalidDataException),
                "genuine ordinary action InvalidData/real owned SQLite failure retains business failure handling");
        }
    }
    private sealed class OrdinaryProofActionModule(string database, bool sqliteFailure) : IWorkflowModule, IWorkflowDefinition
    {
        public string Id => "fixture.ordinary-proof";
        public WorkflowDefinitionDescriptor Descriptor { get; } = new("fixture.ordinary-proof:flow", "1", "Fixed action failure", Empty, []);
        public IReadOnlyList<IWorkflowDefinition> Workflows => [this];
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [];
        public int Calls { get; private set; }
        public Exception? Observed { get; private set; }
        public WorkflowStep Advance(WorkflowRun run)
        {
            Calls++;
            try
            {
                if (sqliteFailure)
                {
                    using var c = Open(database); using var q = c.CreateCommand();
                    q.CommandText = "SELECT value FROM fixed_owned_missing_table;"; q.ExecuteScalar();
                    throw new InvalidOperationException("The owned SQLite failure control unexpectedly succeeded.");
                }
                throw new InvalidDataException("Fixed ordinary action validation failure.");
            }
            catch (Exception e) { Observed = e; throw; }
        }
    }
    private static WorkflowStore CurrentStore(EventJournal journal, WorkflowAdmissionBinding? binding = null)
    {
        var actual = binding ?? Binding;
        var store = new WorkflowStore(journal) { Admission = WorkflowAdmissionController.Required(actual, WorkflowAdmissionSnapshot.Create(actual, [])) };
        store.InitializeAdmissionEpoch(); return store;
    }
    private static async Task EpochCases(string root, Action<bool, string> check)
    {
        static bool Denied(Action action) { try { action(); return false; } catch (WorkflowAdmissionDeniedException) { return true; } }
        static bool BadFormat(Action action)
        { try { action(); return false; } catch (Exception e) when (e is InvalidDataException or WorkflowAdmissionDeniedException) { return true; } }
        static void Sql(string fixtureDatabase, string text)
        { using var c = Open(fixtureDatabase); using var q = c.CreateCommand(); q.CommandText = text; q.ExecuteNonQuery(); }
        static long Number(string fixtureDatabase, string text)
        { using var c = Open(fixtureDatabase); using var q = c.CreateCommand(); q.CommandText = text; return Convert.ToInt64(q.ExecuteScalar()); }
        static string Text(string fixtureDatabase, string text)
        { using var c = Open(fixtureDatabase); using var q = c.CreateCommand(); q.CommandText = text; return (string)q.ExecuteScalar()!; }
        static SqliteConnection Ro(string fixtureDatabase)
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fixtureDatabase, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            try { c.Open(); return c; } catch { c.Dispose(); throw; }
        }
        static WorkflowInitialHostOperationRequest Initial(string id, string? parent = null) => new(
            Submission(id) with { UserText = "", ParentRunId = parent,
                Caller = new(EventActorKind.Service, parent is null ? "fixture.admission" : "cerebral.coordination") },
            "fixture.epoch", id, new string('c', 64), "fixture-owner", "fixture.admission:command", 1, Empty, "Fixed owned action");
        var db = Path.Combine(root, "epoch.db"); var journal = new EventJournal(db); var legacy = new WorkflowStore(journal);
        var old = legacy.Submit(Submission("unmarked-old", "same-main-epoch"));
        legacy.RenameConversation(new("unmarked-title", "fixture.admission:flow", old.Submission.ConversationId, 0, "Old fixed title"));
        var oldBytes = Capture(db, old.Id); var oldHeader = Number(db, "PRAGMA user_version;");
        var current = new WorkflowStore(journal) { Admission = WorkflowAdmissionController.Required(Binding, WorkflowAdmissionSnapshot.Create(Binding, [])) };
        check(Denied(() => current.TryClaim(old.Id)) && Number(db, "SELECT count(*) FROM sqlite_schema WHERE name LIKE 'workflow_admission_%';") == 0,
            "required missing feature denies without implicit initialization");
        using (var ro = Ro(db)) using (var tx = ro.BeginTransaction(deferred: true))
        {
            check(WorkflowStore.ReadAdmissionSnapshotReadOnly(ro, tx, Binding, [old.Id], []).ExcludedRuns.Single().RunId == old.Id,
                "legacy retained-anchor capture permits marker absence");
            check(Denied(() => WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, tx, Binding, [old.Id])),
                "current-stamp read refuses missing feature without repairing it");
            using var q = ro.CreateCommand(); q.Transaction = tx; q.CommandText = "SELECT 1;";
            check(Convert.ToInt64(q.ExecuteScalar()) == 1, "missing feature leaves caller RO transaction usable");
        }
        current.InitializeAdmissionEpoch(); current.InitializeAdmissionEpoch();
        check(Number(db, "SELECT count(*) FROM workflow_admission_runs_v1;") == 0 && Number(db, "PRAGMA user_version;") == oldHeader,
            "explicit empty feature initialization never backfills or changes journal format");
        var module = new FixtureModule(); var runtime = new WorkflowRuntime(current, new WorkflowRegistry([module]));
        check(!(await runtime.RunAdmittedAsync(old.Id)).Admitted && !(await runtime.ReconcileAdmittedAsync(old.Id)).Admitted && module.Handler.Calls == 0,
            "unlisted unmarked run denies before claim/provider");
        var fresh = current.Submit(Submission("epoch-fresh", old.Submission.ConversationId));
        fresh = (await runtime.RunAdmittedAsync(fresh.Id)).RequireValue();
        check(fresh.Status == WorkflowStatus.Completed && Capture(db, old.Id) == oldBytes &&
            current.GetConversation("fixture.admission:flow", old.Submission.ConversationId)!.Title == "Old fixed title",
            "fresh SAME Main CID progresses while unmarked old rows/events/title remain exact");
        check(current.Submit(Submission(fresh.Id, old.Submission.ConversationId)).Id == fresh.Id &&
            Number(db, "SELECT count(*) FROM workflow_admission_runs_v1 WHERE run_id='epoch-fresh';") == 1,
            "current ordinary RID replay preserves one original marker");
        check(Denied(() => current.Submit(Submission(old.Id, old.Submission.ConversationId))) &&
            Number(db, "SELECT count(*) FROM workflow_admission_runs_v1 WHERE run_id='unmarked-old';") == 0,
            "old RID replay never gains intent or provenance");
        using (var ro = Ro(db)) using (var tx = ro.BeginTransaction(deferred: true))
        {
            var stamps = WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, tx, Binding, [fresh.Id]);
            check(stamps.Single().AcceptedSubmissionSha256 == current.ReadAdmissionAnchor(fresh.Id).AcceptedSubmissionSha256 &&
                stamps.Single().Binding == Binding, "current RO stamp matches exact raw saved COLUMN hash/binding");
            var tooMany = false;
            try { WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, tx, Binding, Enumerable.Range(0, 4097).Select(i => "selection-" + i).ToArray()); }
            catch (ArgumentException) { tooMany = true; }
            check(tooMany && Denied(() => WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, tx, Binding, [old.Id])),
                "bounded current RO reader rejects overflow and unmarked selection");
            using var cts = new CancellationTokenSource(); cts.Cancel(); var cancelled = false;
            try { WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, tx, Binding, [fresh.Id], cts.Token); }
            catch (OperationCanceledException e) { cancelled = e.CancellationToken == cts.Token; }
            check(cancelled, "current RO reader preserves original cancellation token");
        }
        foreach (var mutation in new[] { "DELETE", "epoch=2", "required_head_sha256='" + new string('d', 64) + "'",
            "data_identity_sha256='" + new string('d', 64) + "'", "conversation_id='wrong-cid'", "submission_sha256='" + new string('d', 64) + "'" })
        {
            var id = "bad-stamp-" + Number(db, "SELECT count(*) FROM workflow_runs;"); var run = current.Submit(Submission(id));
            var before = Capture(db, id); var calls = module.Handler.Calls;
            Sql(db, mutation == "DELETE" ? "DELETE FROM workflow_admission_runs_v1 WHERE run_id='" + id + "';" :
                "UPDATE workflow_admission_runs_v1 SET " + mutation + " WHERE run_id='" + id + "';");
            check(!(await runtime.RunAdmittedAsync(id)).Admitted && Denied(() => current.TryClaim(id)) &&
                Capture(db, id) == before && module.Handler.Calls == calls, "missing/other-binding/hash/CID marker causes zero dispatch or mutation");
        }
        var oversized = current.Submit(Submission("current-oversize"));
        using (var c = Open(db)) using (var q = c.CreateCommand())
        { q.CommandText = "UPDATE workflow_runs SET submission=$text WHERE id='current-oversize';"; q.Parameters.AddWithValue("$text", new string('x', 1024 * 1024 + 1)); q.ExecuteNonQuery(); }
        using (var ro = Ro(db)) using (var tx = ro.BeginTransaction(deferred: true))
        {
            check(Denied(() => WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, tx, Binding, [oversized.Id])), "current RO reader refuses oversized raw column before body materialization");
            using var q = ro.CreateCommand(); q.Transaction = tx; q.CommandText = "SELECT 1;";
            check(Convert.ToInt64(q.ExecuteScalar()) == 1, "row-bound refusal keeps borrowed snapshot usable");
        }
        var drift = current.Submit(Submission("raw-column-drift"));
        Sql(db, "UPDATE workflow_runs SET submission=submission||' ' WHERE id='raw-column-drift';");
        var driftBytes = Capture(db, drift.Id);
        check(!(await runtime.RunAdmittedAsync(drift.Id)).Admitted && Capture(db, drift.Id) == driftBytes,
            "raw lexical submission drift is not DTO-normalized into current authority");
        void SeedCollaboration(string? sourceRunId, string sourceCid, string targetId)
        {
            var task = new CollaborationTask { Id = "task-" + targetId, AttemptId = targetId,
                Request = new("task-" + targetId, sourceCid, targetId, "Fixed synthetic instruction", [], []),
                SourceRunId = sourceRunId, SourceProfileId = "fixture-owner", TargetProfileId = "fixture-owner" };
            using var c = Open(db); using var q = c.CreateCommand();
            q.CommandText = "INSERT INTO collaboration_tasks(id,request_id,attempt_id,source_conversation_id,target_conversation_id,status,revision,payload) VALUES($task,$task,$target,$source,$target,'Queued',1,$payload);" +
                "INSERT INTO conversation_communication_permissions(first_id,second_id,allowed,revision,updated_at) VALUES($first,$second,1,1,'2026-01-01T00:00:00+00:00');";
            q.Parameters.AddWithValue("$task", task.Id); q.Parameters.AddWithValue("$target", targetId); q.Parameters.AddWithValue("$source", sourceCid);
            q.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(task, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var ordered = StringComparer.Ordinal.Compare(sourceCid, targetId) < 0;
            q.Parameters.AddWithValue("$first", ordered ? sourceCid : targetId); q.Parameters.AddWithValue("$second", ordered ? targetId : sourceCid); q.ExecuteNonQuery();
        }
        SeedCollaboration(old.Id, old.Submission.ConversationId, "old-source-target");
        check(Denied(() => current.Submit(Submission("old-source-target") with { Caller = new(EventActorKind.Service, "cerebral.collaboration") })) &&
            Number(db, "SELECT count(*) FROM workflow_conversations WHERE conversation_id='old-source-target';") == 0,
            "old live collaboration source cannot confer fresh target admission before binding");
        var admittedSource = current.Submit(Submission("current-collab-source"));
        SeedCollaboration(admittedSource.Id, admittedSource.Submission.ConversationId, "current-source-target");
        check(current.Submit(Submission("current-source-target") with { Caller = new(EventActorKind.Service, "cerebral.collaboration") }).Id == "current-source-target",
            "genuinely current collaboration source can admit its exact synthetic target");
        check(Denied(() => current.Submit(Submission("cannot-rebind-old", old.Submission.ConversationId) with { ProjectId = "new-project" })),
            "fresh intent never rewrites old unversioned owner/project binding");
        var childId = "old-parent-child";
        check(Denied(() => current.Submit(Submission(childId) with { ParentRunId = old.Id, Caller = new(EventActorKind.Service, "cerebral.coordination") })) &&
            Number(db, "SELECT count(*) FROM workflow_conversations WHERE conversation_id='old-parent-child';") == 0,
            "linked old parent denies before binding or fresh row creation");
        var callbackCalls = 0; var descriptor = module.Handler.Descriptor;
        SeedCollaboration(null, old.Submission.ConversationId, "source-less-target");
        var taskBefore = Text(db, "SELECT payload FROM collaboration_tasks WHERE attempt_id='source-less-target';");
        var sourceLessInitial = Initial("source-less-target");
        sourceLessInitial = sourceLessInitial with { Submission = sourceLessInitial.Submission with { Caller = new(EventActorKind.Service, "cerebral.collaboration") } };
        check(Denied(() => current.Submit(Submission("source-less-target") with { Caller = new(EventActorKind.Service, "cerebral.collaboration") })) &&
            Denied(() => current.SubmitInitialHostOperation(sourceLessInitial, descriptor, "fixture-stamp", (_, _, _) => { callbackCalls++; return true; })) &&
            callbackCalls == 0 && Text(db, "SELECT payload FROM collaboration_tasks WHERE attempt_id='source-less-target';") == taskBefore &&
            Number(db, "SELECT count(*) FROM workflow_runs WHERE id='source-less-target';") == 0 &&
            Number(db, "SELECT count(*) FROM workflow_admission_runs_v1 WHERE run_id='source-less-target';") == 0 && journal.GetRevision("source-less-target") == 0,
            "required source-less task denies target/initial admission without changing old task/run/events or invoking callback");
        SeedCollaboration(null, old.Submission.ConversationId, "legacy-source-less");
        check(legacy.Submit(Submission("legacy-source-less") with { Caller = new(EventActorKind.Service, "cerebral.collaboration") }).Id == "legacy-source-less" &&
            Number(db, "SELECT count(*) FROM workflow_admission_runs_v1 WHERE run_id='legacy-source-less';") == 0,
            "legacy source-less route retains legacy behavior and does not stamp a run");
        SeedCollaboration(old.Id, old.Submission.ConversationId, "old-source-initial");
        var oldSourceInitial = Initial("old-source-initial");
        oldSourceInitial = oldSourceInitial with { Submission = oldSourceInitial.Submission with { Caller = new(EventActorKind.Service, "cerebral.collaboration") } };
        check(Denied(() => current.SubmitInitialHostOperation(oldSourceInitial, descriptor, "fixture-stamp",
            (_, _, _) => { callbackCalls++; return true; })) && callbackCalls == 0 && Number(db, "PRAGMA user_version;") == oldHeader,
            "old live collaboration source denies initial admission before callback or format creation");
        check(Denied(() => current.SubmitInitialHostOperation(Initial("old-parent-initial", old.Id), descriptor, "fixture-stamp",
            (_, _, _) => { callbackCalls++; return true; })) && callbackCalls == 0 && Number(db, "PRAGMA user_version;") == oldHeader,
            "linked old initial parent refuses before callback and host-format upgrade");
        var initial = Initial("initial-current");
        var receipt = current.SubmitInitialHostOperation(initial, descriptor, "fixture-stamp", (_, _, _) => { callbackCalls++; return true; });
        check(current.SubmitInitialHostOperation(initial, descriptor, "fixture-stamp", (_, _, _) => { callbackCalls++; return true; }) == receipt && callbackCalls == 1,
            "initial current idempotent intent returns original receipt without callback or marker mint");
        using (var ro = Ro(db)) using (var tx = ro.BeginTransaction(deferred: true))
            check(WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, tx, Binding, [initial.Submission.RequestId]).Single().AcceptedSubmissionSha256 ==
                current.ReadAdmissionAnchor(initial.Submission.RequestId).AcceptedSubmissionSha256, "initial marker hashes FINAL engine-created InitialHostOperation");
        var nextBinding = Binding with { Epoch = 2, RequiredHeadSha256 = new string('d', 64) };
        var next = new WorkflowStore(journal) { Admission = WorkflowAdmissionController.Required(nextBinding, WorkflowAdmissionSnapshot.Create(nextBinding, [])) };
        check(Denied(() => next.SubmitInitialHostOperation(initial with { Submission = initial.Submission with { RequestId = "new-rid-old-intent", ConversationId = "new-rid-old-intent" } },
                descriptor, "fixture-stamp", (_, _, _) => { callbackCalls++; return true; })) && callbackCalls == 1 &&
            Number(db, "SELECT count(*) FROM workflow_admission_runs_v1 WHERE run_id='new-rid-old-intent';") == 0,
            "new RID cannot adopt prior other-epoch intent or call admission callback");
        var callbackFalse = false;
        try { current.SubmitInitialHostOperation(Initial("callback-false"), descriptor, "fixture-stamp", (_, _, _) => false); }
        catch (WorkflowConflictException) { callbackFalse = true; }
        check(callbackFalse && Number(db, "SELECT count(*) FROM workflow_runs WHERE id='callback-false';") == 0 &&
            Number(db, "SELECT count(*) FROM workflow_conversations WHERE conversation_id='callback-false';") == 0,
            "unused finalized initial intent and provisional binding roll back on callback refusal");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel(); var originalCancel = false;
            try { current.SubmitInitialHostOperation(Initial("callback-cancel"), descriptor, "fixture-stamp", (_, _, _) => throw new OperationCanceledException(cancelled.Token)); }
            catch (OperationCanceledException e) { originalCancel = e.CancellationToken == cancelled.Token; }
            check(originalCancel && Number(db, "SELECT count(*) FROM workflow_runs WHERE id='callback-cancel';") == 0,
                "original callback cancellation rolls back provisional/final intent without fabricated work cancellation");
        }
        foreach (var stage in new[] { "append", "run", "marker", "ignored-marker", "index" })
        {
            var id = "rollback-" + stage; var table = stage switch { "append" => "conversation_events", "run" => "workflow_runs", "index" => "workflow_host_intents", _ => "workflow_admission_runs_v1" };
            var predicate = stage switch { "append" => "json_extract(NEW.payload,'$.turnId')='" + id + "'", "run" => "NEW.id='" + id + "'",
                "index" => "NEW.intent_key='" + id + "'", _ => "NEW.run_id='" + id + "'" };
            Sql(db, "CREATE TRIGGER epoch_abort BEFORE INSERT ON " + table + " WHEN " + predicate +
                (stage == "ignored-marker" ? " BEGIN SELECT RAISE(IGNORE); END;" : " BEGIN SELECT RAISE(ABORT,'fixed-owned-failure'); END;"));
            var refused = false;
            try
            {
                if (stage == "index") current.SubmitInitialHostOperation(Initial(id), descriptor, "fixture-stamp", (_, _, _) => true);
                else current.Submit(Submission(id));
            }
            catch (Exception e) when (e is SqliteException or WorkflowAdmissionDeniedException) { refused = true; }
            finally { Sql(db, "DROP TRIGGER epoch_abort;"); }
            check(refused && Number(db, "SELECT count(*) FROM workflow_runs WHERE id='" + id + "';") == 0 &&
                Number(db, "SELECT count(*) FROM workflow_admission_runs_v1 WHERE run_id='" + id + "';") == 0 && journal.GetRevision(id) == 0 &&
                Number(db, "SELECT count(*) FROM workflow_conversations WHERE conversation_id='" + id + "';") == 0,
                "append/run/marker/ignored marker/index failure atomically rolls back all fresh effects");
        }
        var titleRun = current.Submit(Submission("resource-current"));
        var title = current.RenameConversation(new("resource-title1", "fixture.admission:flow", titleRun.Submission.ConversationId, 0, "Current title"));
        var markerBefore = Text(db, "SELECT row_sha256 FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='resource-current';");
        title = current.RenameConversation(new("resource-title2", "fixture.admission:flow", titleRun.Submission.ConversationId, title.TitleRevision, "Current title two"));
        var markerAfter = Text(db, "SELECT row_sha256 FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='resource-current';");
        check(markerBefore != markerAfter && Number(db, "SELECT count(*) FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='resource-current';") == 1,
            "fresh resource creation and current update retain one binding and CAS last actual row hash");
        current.RenameConversation(new("resource-title2", "fixture.admission:flow", titleRun.Submission.ConversationId, 1, "Current title two"));
        check(Text(db, "SELECT row_sha256 FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='resource-current';") == markerAfter,
            "cached receipt read does not rewrite resource marker");
        Sql(db, "CREATE TRIGGER resource_cas AFTER UPDATE ON workflow_conversation_titles WHEN NEW.conversation_id='resource-current' BEGIN DELETE FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id=NEW.conversation_id; END;");
        try
        {
            check(Denied(() => current.RenameConversation(new("resource-cas-fail", "fixture.admission:flow", "resource-current", title.TitleRevision, "Refused CAS"))) &&
                current.GetConversation("fixture.admission:flow", "resource-current")!.Title == "Current title two" &&
                Text(db, "SELECT row_sha256 FROM workflow_admission_resources_v1 WHERE kind=0 AND conversation_id='resource-current';") == markerAfter,
                "resource finalization CAS failure rolls back body/receipt and trigger mutation");
        }
        finally { Sql(db, "DROP TRIGGER resource_cas;"); }
        check(Denied(() => current.RenameConversation(new("unmarked-title-replace", "fixture.admission:flow", old.Submission.ConversationId, 1, "Forbidden"))) &&
            Number(db, "SELECT count(*) FROM workflow_admission_resources_v1 WHERE conversation_id='same-main-epoch';") == 0,
            "unmarked shared row cannot be stamped or replaced by a current run");
        await EpochIdleCases(root, check);
        await EpochBulkCases(root, check);
        // Supported restore simulation: new outside binding is chosen BEFORE restoring old DB bytes.
        var restoreSource = Path.Combine(root, "epoch-restore-source.db"); var restoreJournal = new EventJournal(restoreSource);
        var restoreStore = CurrentStore(restoreJournal); var restoreOld = restoreStore.Submit(Submission("restore-old"));
        var restoreCopy = Path.Combine(root, "epoch-restore-snapshot.db"); File.Copy(restoreSource, restoreCopy);
        var reverseBinding = Binding with { Epoch = 3, RequiredHeadSha256 = new string('f', 64) };
        var reverseController = WorkflowAdmissionController.Required(reverseBinding, WorkflowAdmissionSnapshot.Create(reverseBinding, []));
        var restoredDb = Path.Combine(root, "epoch-restored.db"); File.Copy(restoreCopy, restoredDb);
        var reverse = new WorkflowStore(new EventJournal(restoredDb)) { Admission = reverseController };
        check(Denied(() => reverse.TryClaim(restoreOld.Id)) && Number(restoredDb, "SELECT epoch FROM workflow_admission_runs_v1 WHERE run_id='restore-old';") == 1,
            "reverse/new external head keeps restored prior markers historical without retargeting");
        check(reverse.Submit(Submission("reverse-fresh", restoreOld.Submission.ConversationId)).Id == "reverse-fresh",
            "new epoch can admit fresh work in restored SAME CID without backfill");
        var partialDb = Path.Combine(root, "epoch-partial.db"); var partialJournal = new EventJournal(partialDb);
        Sql(partialDb, "CREATE TABLE workflow_admission_runs_v1(id TEXT);");
        var partial = new WorkflowStore(partialJournal) { Admission = WorkflowAdmissionController.Required(Binding, WorkflowAdmissionSnapshot.Create(Binding, [])) };
        check(BadFormat(partial.InitializeAdmissionEpoch) && Denied(() => partial.Submit(Submission("partial-refuse"))) &&
            Number(partialDb, "SELECT count(*) FROM sqlite_schema WHERE name='workflow_admission_resources_v1';") == 0,
            "partial feature refuses without repair/initialization");
        var malformedDb = Path.Combine(root, "epoch-malformed.db"); var malformedJournal = new EventJournal(malformedDb); var malformed = CurrentStore(malformedJournal);
        Sql(malformedDb, "ALTER TABLE workflow_admission_resources_v1 ADD COLUMN unsupported TEXT;");
        check(BadFormat(malformed.InitializeAdmissionEpoch) && Denied(() => malformed.Submit(Submission("malformed-refuse"))),
            "unsupported feature columns/definition deny without migration");
        // The read snapshot remains current despite another writer's later commit; a new snapshot refuses.
        Sql(db, "PRAGMA journal_mode=WAL;"); var walRun = current.Submit(Submission("epoch-wal"));
        using (var ro = Ro(db)) using (var snapshot = ro.BeginTransaction(deferred: true))
        {
            var saved = WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, snapshot, Binding, [walRun.Id]).Single();
            using (var writer = Open(db)) using (var pending = writer.BeginTransaction())
            using (var update = writer.CreateCommand())
            {
                update.Transaction = pending; update.CommandText = "UPDATE workflow_admission_runs_v1 SET epoch=2 WHERE run_id='epoch-wal';"; update.ExecuteNonQuery();
                check(WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, snapshot, Binding, [walRun.Id]).Single() == saved,
                    "current stamp read ignores uncommitted writer in SAME borrowed snapshot");
                pending.Commit();
            }
            check(WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, snapshot, Binding, [walRun.Id]).Single() == saved,
                "current stamp read retains committed-WAL snapshot after later commit");
            using var q = ro.CreateCommand(); q.Transaction = snapshot; q.CommandText = "SELECT 1;";
            check(Convert.ToInt64(q.ExecuteScalar()) == 1, "current stamp reader leaves caller connection and transaction usable");
        }
        using (var ro = Ro(db)) using (var snapshot = ro.BeginTransaction(deferred: true))
            check(Denied(() => WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, snapshot, Binding, [walRun.Id])), "new RO snapshot sees changed epoch and refuses");
    }
    private static async Task EpochIdleCases(string root, Action<bool, string> check)
    {
        static void Sql(string database, string text)
        { using var c = Open(database); using var q = c.CreateCommand(); q.CommandText = text; q.ExecuteNonQuery(); }
        static long Count(string database, string text)
        { using var c = Open(database); using var q = c.CreateCommand(); q.CommandText = text; return Convert.ToInt64(q.ExecuteScalar()); }
        var db = Path.Combine(root, "epoch-idle.db"); var journal = new EventJournal(db); var store = CurrentStore(journal);
        var module = new FixtureModule(); var runtime = new WorkflowRuntime(store, new WorkflowRegistry([module]));
        async Task<WorkflowRun> Complete(string id, string cid)
        { var run = store.Submit(Submission(id, cid)); return (await runtime.RunAdmittedAsync(run.Id)).RequireValue(); }
        ConversationIdleCheckpoint Candidate(WorkflowRun completedRun, string seed, string effect)
        {
            string sourceId; long sourceSequence;
            using (var c = Open(db)) using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT event_id,sequence FROM conversation_events WHERE conversation_id=$cid AND json_extract(payload,'$.turnId')=$seed AND json_extract(payload,'$.type')=$type ORDER BY sequence LIMIT 1;";
                q.Parameters.AddWithValue("$cid", completedRun.Submission.ConversationId); q.Parameters.AddWithValue("$seed", seed);
                q.Parameters.AddWithValue("$type", CerebralEventTypes.Message); using var row = q.ExecuteReader();
                if (!row.Read()) throw new InvalidOperationException("Owned idle source is missing."); sourceId = row.GetString(0); sourceSequence = row.GetInt64(1);
            }
            var head = journal.GetRevision(completedRun.Submission.ConversationId);
            var window = new ContextWindow(head, 0, [new(sourceId, "fixture", "history", sourceSequence, ContextRequirement.Reducible,
                [new("user", [new TextContentPart("Fixed earlier fixture input")])], BeforeCurrentInput: true)]);
            var checkpoint = new ContextCheckpoint(effect, head, 0, ContextValidation.GetCoveredManifest(window), "Fixed owned summary", effect, true)
                { SourceLocators = ContextValidation.GetCoveredLocators(window) };
            return new(completedRun.Id, completedRun.Revision, head, completedRun.Submission.ConversationSequence, "fixed", window, checkpoint, null, Empty);
        }
        await Complete("idle-seed", "idle-current"); var completed = await Complete("idle-completed", "idle-current");
        var candidate = Candidate(completed, "idle-seed", "owned-idle-adopt");
        var adopted = store.Submit(Submission("idle-adopted", "idle-current"), candidate, "fixed");
        check(adopted.Submission.ConversationSequence == candidate.HeadRevision + 1 &&
            store.GetConversationCheckpoint("idle-current", long.MaxValue)?.Checkpoint.Id == candidate.Checkpoint.Id &&
            Count(db, "SELECT count(*) FROM workflow_admission_resources_v1 WHERE kind=1 AND conversation_id='idle-current';") == 1,
            "early idle direct append/upsert uses provisional intent; final sequence and resource marker commit together");
        using (var ro = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            ro.Open(); using var tx = ro.BeginTransaction(deferred: true);
            check(WorkflowStore.ReadCurrentAdmissionStampsReadOnly(ro, tx, Binding, [adopted.Id]).Single().AcceptedSubmissionSha256 ==
                store.ReadAdmissionAnchor(adopted.Id).AcceptedSubmissionSha256, "post-idle marker matches final accepted submission, not provisional sequence");
        }
        adopted = (await runtime.RunAdmittedAsync(adopted.Id)).RequireValue();
        Sql(db, "CREATE TABLE epoch_resource_audit(value INTEGER); CREATE TRIGGER epoch_resource_audit_update AFTER UPDATE ON workflow_admission_resources_v1 BEGIN INSERT INTO epoch_resource_audit VALUES(1); END;");
        var miss = candidate with { CompletedRunId = adopted.Id, CompletedRunRevision = adopted.Revision,
            HeadRevision = journal.GetRevision("idle-current"), SourceRevision = adopted.Submission.ConversationSequence, SettingsFingerprint = "wrong" };
        store.Submit(Submission("idle-miss", "idle-current"), miss, "fixed");
        check(Count(db, "SELECT count(*) FROM epoch_resource_audit;") == 0,
            "optional cache miss with a resource proof causes no marker UPDATE");
        Sql(db, "DROP TRIGGER epoch_resource_audit_update;");
        // A valid prepared refinement meets a malformed CURRENT cache proof before adoption.
        var proofCompleted = (await runtime.RunAdmittedAsync("idle-miss")).RequireValue();
        var proofBaseline = store.GetConversationCheckpoint("idle-current", long.MaxValue)!;
        var proofHead = journal.GetRevision("idle-current");
        var proofWindow = new ContextWindow(proofHead, proofBaseline.Checkpoint.ExclusionRevision, [], proofBaseline.Checkpoint);
        var proofCheckpoint = new ContextCheckpoint("owned-proof-cache-miss", proofHead, proofWindow.ExclusionRevision,
            ContextValidation.GetCoveredManifest(proofWindow), "Fixed proof-cache refinement", "owned-proof-cache-miss", true)
            { SourceLocators = ContextValidation.GetCoveredLocators(proofWindow) };
        ContextValidation.ValidateCandidate(proofWindow, proofCheckpoint, proofCheckpoint.CompactionEffectId);
        var proofCandidate = new ConversationIdleCheckpoint(proofCompleted.Id, proofCompleted.Revision, proofHead,
            proofCompleted.Submission.ConversationSequence, "fixed", proofWindow, proofCheckpoint, proofBaseline, Empty);
        Sql(db, "CREATE TRIGGER epoch_proof_cache_audit AFTER UPDATE ON workflow_admission_resources_v1 BEGIN INSERT INTO epoch_resource_audit VALUES(1); END;" +
            "UPDATE conversation_context_checkpoints SET checkpoint=x'0102' WHERE conversation_id='idle-current';");
        try
        {
            var proofMiss = store.Submit(Submission("idle-proof-miss", "idle-current"), proofCandidate, "fixed");
            var pure = (await runtime.RunAdmittedAsync(proofMiss.Id)).RequireValue();
            check(pure.Status == WorkflowStatus.Completed && Count(db, "SELECT count(*) FROM epoch_resource_audit;") == 0 &&
                Count(db, "SELECT count(*) FROM conversation_context_checkpoints WHERE conversation_id='idle-current' AND typeof(checkpoint)='blob' AND hex(checkpoint)='0102';") == 1,
                "malformed optional checkpoint proof is cache miss; SAME CID pure fresh work progresses without resource-marker UPDATE or cache replacement");
        }
        finally { Sql(db, "DROP TRIGGER epoch_proof_cache_audit;"); }

        foreach (var stage in new[] { "receipt", "checkpoint", "run" })
        {
            var cid = "idle-fail-" + stage; var seed = cid + "-seed"; var next = cid + "-new";
            await Complete(seed, cid); var prior = await Complete(cid + "-completed", cid);
            var prepared = Candidate(prior, seed, cid + "-effect");
            var table = stage == "receipt" ? "conversation_events" : stage == "checkpoint" ? "conversation_context_checkpoints" : "workflow_runs";
            var predicate = stage == "receipt" ? "NEW.conversation_id='" + cid + "' AND json_extract(NEW.payload,'$.type')='context.idle-compaction'" :
                stage == "checkpoint" ? "NEW.conversation_id='" + cid + "'" : "NEW.id='" + next + "'";
            Sql(db, "CREATE TRIGGER idle_abort BEFORE INSERT ON " + table + " WHEN " + predicate + " BEGIN SELECT RAISE(ABORT,'fixed-idle-failure'); END;");
            var refused = false;
            try { store.Submit(Submission(next, cid), prepared, "fixed"); }
            catch (SqliteException) { refused = true; }
            finally { Sql(db, "DROP TRIGGER idle_abort;"); }
            check(refused && journal.GetRevision(cid) == prepared.HeadRevision &&
                Count(db, "SELECT count(*) FROM conversation_context_checkpoints WHERE conversation_id='" + cid + "';") == 0 &&
                Count(db, "SELECT count(*) FROM workflow_admission_resources_v1 WHERE conversation_id='" + cid + "';") == 0 &&
                Count(db, "SELECT count(*) FROM workflow_admission_runs_v1 WHERE run_id='" + next + "';") == 0,
                "early receipt/checkpoint or finalized run failure rolls back provisional idle writes and all markers");
        }
        var oldDb = Path.Combine(root, "epoch-old-resources.db"); var oldJournal = new EventJournal(oldDb); var legacy = new WorkflowStore(oldJournal);
        var oldRun = legacy.Submit(Submission("old-resources", "old-resource-chat"));
        Sql(oldDb, "INSERT INTO conversation_context_checkpoints VALUES('old-resource-chat',0,'old-resources','old-checkpoint','{}','2026-01-01T00:00:00+00:00');" +
            "INSERT INTO conversation_compaction_requests(request_id,conversation_id,definition_id,expected_revision,requested_at) VALUES('old-pending','old-resource-chat','fixture.admission:flow',0,'2026-01-01T00:00:00+00:00');");
        var required = CurrentStore(oldJournal); var requiredModule = new FixtureModule(); var requiredRuntime = new WorkflowRuntime(required, new WorkflowRegistry([requiredModule]));
        var sameCid = required.Submit(Submission("resource-fresh", oldRun.Submission.ConversationId));
        sameCid = (await requiredRuntime.RunAdmittedAsync(sameCid.Id)).RequireValue();
        var before = oldJournal.GetRevision(oldRun.Submission.ConversationId); var compactionRefused = false;
        try { required.Submit(Submission("cannot-consume-old", oldRun.Submission.ConversationId) with { ConversationCompactionRequestId = "old-pending" }); }
        catch (WorkflowAdmissionDeniedException) { compactionRefused = true; }
        check(sameCid.Status == WorkflowStatus.Completed && compactionRefused && oldJournal.GetRevision(oldRun.Submission.ConversationId) == before &&
            Count(oldDb, "SELECT count(*) FROM workflow_admission_resources_v1;") == 0 &&
            Count(oldDb, "SELECT count(*) FROM conversation_compaction_requests WHERE request_id='old-pending' AND consumed_by_run_id IS NULL;") == 1 &&
            Count(oldDb, "SELECT count(*) FROM conversation_context_checkpoints WHERE effect_id='old-checkpoint' AND checkpoint='{}';") == 1,
            "same-CID pure progress never overwrites old checkpoint or silently consumes old pending compaction");
    }
    private static async Task EpochBulkCases(string root, Action<bool, string> check)
    {
        var db = Path.Combine(root, "epoch-bulk.db"); var journal = new EventJournal(db); var legacy = new WorkflowStore(journal);
        static void Age(string path, string id)
        { using var c = Open(path); using var q = c.CreateCommand(); q.CommandText = "UPDATE workflow_runs SET payload=json_set(payload,'$.updatedAt',$at) WHERE id=$id;";
            q.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.AddDays(-20).ToString("O")); q.Parameters.AddWithValue("$id", id); q.ExecuteNonQuery(); }
        void WaitPair(WorkflowStore owner, string parentId, bool question = false)
        {
            var parent = owner.TryClaim(owner.Submit(Submission(parentId)).Id)!;
            var child = owner.TryClaim(owner.Submit(Submission(parentId + "-child") with { ParentRunId = parentId,
                Caller = new(EventActorKind.Service, "cerebral.coordination") }).Id)!;
            owner.ApplyStep(child.Id, child.Revision, new(Empty, question ? new AskWorkflowQuestions([new("answer", "Fixed child question")]) : new CompleteWorkflow(Empty)));
            owner.ApplyStep(parent.Id, parent.Revision, new(Empty, new WaitForWorkflowRuns([child.Id])));
        }
        for (var i = 0; i < 4; i++) legacy.TryClaim(legacy.Submit(Submission("unmarked-recovery-" + i)).Id);
        for (var i = 0; i < 8; i++)
        { var run = legacy.TryClaim(legacy.Submit(Submission("unmarked-expiry-" + i)).Id)!;
            legacy.Hold(run.Id, run.Revision, "Worker execution was interrupted before the next effect. The accepted work can be resumed."); Age(db, run.Id); }
        for (var i = 0; i < 32; i++) WaitPair(legacy, "unmarked-dependency-" + i);
        var ids = new List<string>(); using (var c = Open(db)) using (var q = c.CreateCommand())
        { q.CommandText = "SELECT id FROM workflow_runs ORDER BY id;"; using var r = q.ExecuteReader(); while (r.Read()) ids.Add(r.GetString(0)); }
        var original = ids.ToDictionary(id => id, id => Capture(db, id)); var store = CurrentStore(journal);
        var recover = store.TryClaim(store.Submit(Submission("current-recovery")).Id)!;
        var expiry = store.TryClaim(store.Submit(Submission("current-expiry")).Id)!;
        store.Hold(expiry.Id, expiry.Revision, "Worker execution was interrupted before the next effect. The accepted work can be resumed."); Age(db, expiry.Id);
        WaitPair(store, "linked-denied", question: true);
        using (var c = Open(db)) using (var q = c.CreateCommand())
        { q.CommandText = "DELETE FROM workflow_admission_runs_v1 WHERE run_id='linked-denied-child';"; q.ExecuteNonQuery(); }
        var linkedBytes = Capture(db, "linked-denied"); WaitPair(store, "current-dependency");
        check(store.RecoverInterrupted() == 1 && store.Get(recover.Id).Status == WorkflowStatus.Queued,
            "marker eligibility before recovery4 passes unlisted unmarked prefix");
        check(store.ExpireIdleInterrupted(DateTimeOffset.UtcNow.AddDays(-7)).Single().Id == expiry.Id,
            "marker eligibility before expiry8 passes unlisted unmarked prefix");
        check(store.ResumeCompletedDependencies().Single().Id == "current-dependency" && Capture(db, "linked-denied") == linkedBytes,
            "dependency32 keyset advances past linked-denied candidate without retry/Hold/write");
        check(store.ListReadyPage(false, 1).Runs.Single().Id == recover.Id && store.HasReady(),
            "ready page limit applies after current marker predicate");
        foreach (var pair in original) check(Capture(db, pair.Key) == pair.Value, "unlisted legacy prefix rows/events/receipts remain byte-exact");
        var module = new FixtureModule(); var runtime = new WorkflowRuntime(store, new WorkflowRegistry([module]));
        check(!(await runtime.RunAdmittedAsync(ids[0])).Admitted && module.Handler.Calls == 0,
            "unlisted old direct runtime cannot bypass marker-aware selection");
    }
    private static void ReadOnlyCases(string root, Action<bool, string> check)
    {
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or KeyNotFoundException) { return true; }
        }
        static void Sql(SqliteConnection connection, string text, SqliteTransaction? transaction = null)
        { using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = text; command.ExecuteNonQuery(); }
        static SqliteConnection ReadOnly(string database)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5 }.ToString());
            connection.Open(); return connection;
        }
        static string FileSha(string path)
        {
            // The owned SQLite writer intentionally remains open throughout this read interval.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        var database = Path.Combine(root, "passive.db");
        var journal = new EventJournal(database); var producer = new WorkflowStore(journal);
        using var writer = Open(database);
        Sql(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        var run = producer.Submit(Submission("passive-run"));
        producer.RenameConversation(new("passive-title", "fixture.admission:flow", run.Submission.ConversationId, 0, "Fixed passive title"));
        Sql(writer, "INSERT INTO conversation_context_checkpoints(conversation_id,source_revision,run_id,effect_id,checkpoint,adopted_at) VALUES('passive-run',0,'passive-run','passive-effect','{\"id\":\"fixed-checkpoint\"}','2026-01-01T00:00:00+00:00');" +
            "INSERT INTO conversation_compaction_requests(request_id,conversation_id,definition_id,expected_revision,requested_at) VALUES('passive-compaction','passive-run','fixture.admission:flow',0,'2026-01-01T00:00:00+00:00');");
        WorkflowAdmissionResourceKey[] keys = [new("passive-run", WorkflowRetainedResourceKind.ConversationTitle, "passive-run"),
            new("passive-run", WorkflowRetainedResourceKind.ConversationCheckpoint, "passive-run"),
            new("passive-run", WorkflowRetainedResourceKind.CompactionRequest, "passive-compaction")];
        WorkflowAdmissionSnapshot saved;
        var mainBefore = FileSha(database); var walBefore = FileSha(database + "-wal");
        using (var reader = ReadOnly(database))
        using (var snapshot = reader.BeginTransaction(deferred: true))
        {
            saved = WorkflowStore.ReadAdmissionSnapshotReadOnly(reader, snapshot, Binding, [run.Id], keys);
            check(saved.ExcludedRuns.Single() == producer.ReadAdmissionAnchor(run.Id) && saved.RetainedResources.Count == 3,
                "passive capture shares exact saved-column hash and all three fixed resource projections");
            check(saved.RetainedResources.All(x => x.Sha256.Length == 64) &&
                WorkflowStore.ValidateAdmissionSnapshotReadOnly(reader, snapshot, saved).SnapshotSha256 == saved.SnapshotSha256,
                "passive validation returns only immutable exact identifiers/hashes");
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(reader, snapshot, Binding, [run.Id, run.Id], [])) &&
                Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(reader, snapshot, Binding, [run.Id], [keys[0], keys[0]])),
                "duplicate selected rows/resources refuse without truncation");
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(reader, snapshot, Binding,
                Enumerable.Range(0, 4097).Select(i => "over-" + i).ToArray(), [])) &&
                Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(reader, snapshot, Binding, [],
                    Enumerable.Range(0, 4097).Select(i => new WorkflowAdmissionResourceKey("over-" + i,
                        WorkflowRetainedResourceKind.ConversationTitle, "over-" + i)).ToArray())), "passive selection bounds refuse before database work");
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(reader, snapshot, Binding, ["missing-row"], [])) &&
                Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(reader, snapshot, Binding, [],
                    [new("missing-row", WorkflowRetainedResourceKind.ConversationTitle, "missing-row")])), "missing selected run/resource refuse");
            var changedExpected = WorkflowAdmissionSnapshot.Create(Binding,
                [saved.ExcludedRuns.Single() with { AcceptedSubmissionSha256 = new string('f', 64) }], saved.RetainedResources);
            var changedResource = WorkflowAdmissionSnapshot.Create(Binding, saved.ExcludedRuns,
                saved.RetainedResources.Select(x => x with { Sha256 = new string('f', 64) }));
            check(Rejected(() => WorkflowStore.ValidateAdmissionSnapshotReadOnly(reader, snapshot, changedExpected)) &&
                Rejected(() => WorkflowStore.ValidateAdmissionSnapshotReadOnly(reader, snapshot, changedResource)), "expected run/resource hash mismatch refuses");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); var cancellationObserved = false;
            try { WorkflowStore.ValidateAdmissionSnapshotReadOnly(reader, snapshot, saved, cancelled.Token); }
            catch (OperationCanceledException error) { cancellationObserved = error.CancellationToken == cancelled.Token; }
            check(cancellationObserved, "passive cancellation preserves caller token");
            using (var stillOwned = reader.CreateCommand())
            { stillOwned.Transaction = snapshot; stillOwned.CommandText = "SELECT 1;"; check(Convert.ToInt64(stillOwned.ExecuteScalar()) == 1, "caller connection/transaction remain usable after refusals"); }
            var writeRefused = false;
            try { Sql(reader, "UPDATE workflow_conversation_titles SET title='forbidden' WHERE conversation_id='passive-run';", snapshot); }
            catch (SqliteException) { writeRefused = true; }
            check(writeRefused, "host read-only database mode still refuses writes");
            check(FileSha(database) == mainBefore && FileSha(database + "-wal") == walBefore,
                "passive helper does not change owned main database or committed WAL bytes; no SHM-I/O claim");
            using (var pending = writer.BeginTransaction())
            {
                Sql(writer, "UPDATE workflow_runs SET submission=submission||' ' WHERE id='passive-run';" +
                    "UPDATE workflow_conversation_titles SET title='Later committed title' WHERE conversation_id='passive-run';", pending);
                check(WorkflowStore.ValidateAdmissionSnapshotReadOnly(reader, snapshot, saved).SnapshotSha256 == saved.SnapshotSha256,
                    "same deferred read snapshot excludes uncommitted writer changes");
                pending.Commit();
            }
            check(WorkflowStore.ValidateAdmissionSnapshotReadOnly(reader, snapshot, saved).SnapshotSha256 == saved.SnapshotSha256,
                "same read transaction remains stable after concurrent writer commits");
            using var wrongConnection = ReadOnly(database);
            check(Rejected(() => WorkflowStore.ValidateAdmissionSnapshotReadOnly(wrongConnection, snapshot, saved)), "mismatched caller transaction refuses");
            using (var stillOwned = reader.CreateCommand())
            { stillOwned.Transaction = snapshot; stillOwned.CommandText = "SELECT 1;"; check(Convert.ToInt64(stillOwned.ExecuteScalar()) == 1, "reader never commits/disposes caller transaction"); }
        }
        using (var current = ReadOnly(database))
        using (var transaction = current.BeginTransaction(deferred: true))
        {
            check(Rejected(() => WorkflowStore.ValidateAdmissionSnapshotReadOnly(current, transaction, saved)), "new snapshot sees committed lexical submission/title drift");
            var changed = WorkflowStore.ReadAdmissionSnapshotReadOnly(current, transaction, Binding, [run.Id], keys);
            check(changed.ExcludedRuns.Single().AcceptedSubmissionSha256 != saved.ExcludedRuns.Single().AcceptedSubmissionSha256,
                "raw saved-column whitespace changes hash; no DTO canonicalization");
        }
        using (var readWrite = Open(database))
        using (var transaction = readWrite.BeginTransaction(deferred: true))
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(readWrite, transaction, Binding, [run.Id], [])), "read-write caller connection refuses before reading");
        var malformed = Path.Combine(root, "passive-schema.db"); _ = new EventJournal(malformed);
        using (var change = Open(malformed)) Sql(change, "PRAGMA application_id=0;");
        using (var connection = ReadOnly(malformed)) using (var transaction = connection.BeginTransaction(deferred: true))
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(connection, transaction, Binding, [], [])), "wrong journal header refuses without adoption");
        using (var change = Open(malformed)) Sql(change, "PRAGMA application_id=1346585942; PRAGMA user_version=999;");
        using (var connection = ReadOnly(malformed)) using (var transaction = connection.BeginTransaction(deferred: true))
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(connection, transaction, Binding, [], [])), "unsupported schema version refuses without migration");
        using (var change = Open(malformed)) Sql(change, "PRAGMA user_version=6; ALTER TABLE workflow_runs ADD COLUMN unsupported TEXT;");
        using (var connection = ReadOnly(malformed)) using (var transaction = connection.BeginTransaction(deferred: true))
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(connection, transaction, Binding, [], [])), "unsupported columns refuse without schema repair");
        var capped = Path.Combine(root, "passive-cap.db"); _ = new EventJournal(capped);
        using var bulk = Open(capped); using (var transaction = bulk.BeginTransaction())
        using (var insert = bulk.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO workflow_runs(id,request_id,conversation_id,profile_id,status,revision,submission,payload) VALUES($id,$id,$id,'fixture-owner','Queued',1,$text,'{}');";
            var id = insert.Parameters.Add("$id", SqliteType.Text); var text = insert.Parameters.Add("$text", SqliteType.Text);
            text.Value = new string('x', 1024 * 1024 - 256);
            for (var i = 0; i < 65; i++) { id.Value = "cap-" + i; insert.ExecuteNonQuery(); }
            id.Value = "oversize"; text.Value = new string('x', 1024 * 1024 + 1); insert.ExecuteNonQuery(); transaction.Commit();
        }
        using (var connection = ReadOnly(capped)) using (var transaction = connection.BeginTransaction(deferred: true))
        {
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(connection, transaction, Binding, ["oversize"], [])), "passive per-row byte cap refuses before materializing oversized body");
            check(Rejected(() => WorkflowStore.ReadAdmissionSnapshotReadOnly(connection, transaction, Binding,
                Enumerable.Range(0, 65).Select(i => "cap-" + i).ToArray(), [])), "passive aggregate read cap is64MiB and never truncates selected anchors");
            using var stillOwned = connection.CreateCommand(); stillOwned.Transaction = transaction; stillOwned.CommandText = "SELECT 1;";
            check(Convert.ToInt64(stillOwned.ExecuteScalar()) == 1, "aggregate refusal preserves host transaction ownership");
        }
    }
    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open(); return connection;
    }
    private static string Capture(string database, string id)
    {
        using var connection = Open(database); using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload,submission FROM workflow_runs WHERE id=$id;"; command.Parameters.AddWithValue("$id", id);
        var text = new StringBuilder();
        using (var reader = command.ExecuteReader()) if (reader.Read()) { text.Append(reader.GetString(0)); text.Append(reader.GetString(1)); }
        command.CommandText = "SELECT payload FROM conversation_events WHERE json_extract(payload,'$.turnId')=$id ORDER BY sequence;";
        using (var reader = command.ExecuteReader()) while (reader.Read()) text.Append(reader.GetString(0));
        command.CommandText = "SELECT result FROM workflow_effect_results WHERE run_id=$id ORDER BY effect_id;";
        using (var reader = command.ExecuteReader()) while (reader.Read()) text.Append(reader.GetString(0));
        return text.ToString();
    }
    private sealed class ObservedValueTaskSource : System.Threading.Tasks.Sources.IValueTaskSource<int>
    {
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<int> source = new() { RunContinuationsAsynchronously = true };
        private int completed;
        public short Version => source.Version;
        public TaskCompletionSource ConversionObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete() { if (Interlocked.Exchange(ref completed, 1) == 0) source.SetResult(11); }
        public int GetResult(short token) => source.GetResult(token);
        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token)
        { ConversionObserved.TrySetResult(); return source.GetStatus(token); }
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags) => source.OnCompleted(continuation, state, token, flags);
    }
    private sealed class FixtureModule : IWorkflowModule
    {
        public string Id => "fixture.admission";
        public Handler Handler { get; } = new();
        public IReadOnlyList<IWorkflowDefinition> Workflows => [new Definition()];
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [Handler];
    }
    private sealed class Definition : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new("fixture.admission:flow", "1.0.0", "Fixed fixture", Empty, []);
        public WorkflowStep Advance(WorkflowRun run) => run.Signal.Kind == WorkflowSignalKind.Start
            ? new(Empty, new InvokeWorkflowCommand("fixture.admission:command", 1, Empty))
            : new(Empty, new CompleteWorkflow(Empty));
    }
    private sealed class Handler : IWorkflowCommandHandler
    {
        public int Calls;
        public Task<WorkflowCommandResult>? Pending;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public WorkflowCommandDescriptor Descriptor { get; } = new("fixture.admission:command", 1, "Fixed fixture", Empty, Empty, []);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
        { Calls++; Started.TrySetResult(); return Pending ?? Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded, Empty)); }
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
        { Calls++; return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Unknown)); }
    }
}
