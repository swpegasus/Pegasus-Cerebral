using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Activation;
using Cerebral.Engine.Contracts;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;


if (args.Any(value => string.Equals(value, "--retained-package", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RetainedEnginePackageChecks.RunAsync(args);
    return;
}

var checks = 0;
void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); checks++; }
async Task Reject(Func<Task> action, string message)
{
    try { await action(); } catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException) { checks++; return; }
    throw new InvalidOperationException(message);
}
string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
var workspace = args.Single();
Directory.CreateDirectory(workspace);
var root = Path.Combine(workspace, "checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
string Pack(string folder, string slot, string mode = "echo", bool defaultEngine = false, string? entry = null)
{
    var directory = Path.Combine(folder, slot); Directory.CreateDirectory(directory);
    var dll = defaultEngine ? "Cerebral.Engine.Default.dll" : "Cerebral.EngineFixture.dll";
    File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", dll), Path.Combine(directory, dll), true);
    var config = Encoding.UTF8.GetBytes("[settings]\nmode=" + mode + "\n");
    File.WriteAllBytes(Path.Combine(directory, "engine-settings.ini"), config);
    File.WriteAllText(Path.Combine(directory, "engine.ini"), $"[engine]\nid={(defaultEngine ? "pegasus.default-engine" : "fixture.engine")}\nversion=1.0.0\nprotocol=pegasus.cerebral.engine/1\nassembly={dll}\nassembly-sha256={Sha(File.ReadAllBytes(Path.Combine(directory, dll)))}\nentry-type={entry ?? (defaultEngine ? "Cerebral.Engine.Default.DefaultEnginePlugin" : "Cerebral.EngineFixture.FixtureEngine")}\nconfiguration-sha256={Sha(config)}\n", new UTF8Encoding(false));
    return directory;
}
WorkflowSubmission Submission(string id) => new(id, "chat", "profile", "fixture:work", "1", "test", null,
    WorkflowContract.EmptyObject, WorkflowContract.EmptyObject);
try
{
    // Actual separately compiled default and fixture DLLs; actual collectible load contexts and local SQLite.
    var packages = Path.Combine(root, "packages"); var data = Path.Combine(root, "data");
    Pack(packages, "A", defaultEngine: true); Pack(packages, "B");
    await using var controller = new EngineController(packages, data);
    await controller.InitializeAsync();
    Check(!controller.IsPaused && controller.Status().Active?.Slot == "A", "Default engine must bootstrap ready.");
    Check(controller.Status().Epoch == 1 && !controller.Status().CandidatePending, "Bootstrap is one known-good generation.");
    var journal = new EventJournal(Path.Combine(root, "journal.db"));
    var store = new WorkflowStore(journal);
    var handler = new Handler(); var definition = new Definition();
    var registry = new WorkflowRegistry([new Module(definition, handler)]);
    var runtime = new WorkflowRuntime(store, registry, engine: controller);
    store.Submit(Submission("paused-work"));
    controller.Pause(1);
    Check((await runtime.RunAsync("paused-work")).Status == WorkflowStatus.Queued && handler.Calls == 0, "Paused work must remain durably queued without execution.");
    await Reject(() => Task.FromResult(controller.Resume(0)), "Stale owner epoch must reject.");
    controller.Resume(1);
    var completed = await runtime.RunAsync("paused-work");
    Check(completed.Status == WorkflowStatus.Completed && handler.Calls == 1, "Default engine must retain existing workflow behavior.");
    Check(controller.Status().CommittedDecisions == 2, "A command and completion must each commit through the engine fence.");
    controller.Pause(1);
    await controller.ActivateAsync("B", 1);
    Check(controller.Status().Epoch == 2 && controller.Status().CandidatePending, "Candidate activation must advance epoch and preserve fallback.");
    Check(controller.Status().Slots.All(x => !x.BuildAllowed), "Both active candidate and fallback must be protected.");
    await Reject(() => Task.FromResult(controller.Promote(2)), "Startup must not count as successful canary work.");
    await Reject(() => controller.ActivateAsync("A", 2), "Unconfirmed candidate must not overwrite fallback.");
    controller.Resume(2); store.Submit(Submission("candidate-work"));
    Check((await runtime.RunAsync("candidate-work")).Status == WorkflowStatus.Completed, "Alternate compiled engine must use the same feature module.");
    controller.Promote(2);
    Check(!controller.Status().CandidatePending && controller.Status().KnownGoodSlot == "B", "Explicit promotion must make candidate known good.");
    Check(controller.Status().Slots.Single(x => x.Slot == "A").BuildAllowed, "Prior slot is reusable only after promotion.");
    controller.Pause(2); await controller.ActivateAsync("A", 2); controller.Resume(3);
    store.Submit(Submission("latest-before-rollback")); await runtime.RunAsync("latest-before-rollback");
    var latestRevision = store.Get("latest-before-rollback").Revision;
    controller.Pause(3); await controller.RollbackAsync(3);
    Check(controller.Status().Active?.Slot == "B" && controller.Status().Epoch == 4, "Rollback must reload the pinned fallback.");
    Check(store.Get("latest-before-rollback").Revision == latestRevision, "Rollback must preserve the latest host journal.");
    foreach (var mode in new[] { "fail-initialize", "fail-health" })
    {
        Pack(packages, "A", mode);
        await Reject(() => controller.ActivateAsync("A", 4), "Bad candidate must fail preflight.");
        Check(controller.Status().Active?.Slot == "B" && controller.Status().Epoch == 4, "Preflight failure must preserve active generation.");
    }
    Pack(packages, "A", entry: "Cerebral.EngineFixture.IncompatibleEngine");
    await Reject(() => controller.ActivateAsync("A", 4), "Incompatible SPI/checkpoint must reject before initialization.");
    var badPack = Pack(packages, "A");
    File.AppendAllText(Path.Combine(badPack, "engine-settings.ini"), "changed=yes\n");
    await Reject(() => controller.ActivateAsync("A", 4), "Unpinned configuration changes must reject.");
    var manifest = Path.Combine(Pack(packages, "A"), "engine.ini");
    File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("assembly=Cerebral.EngineFixture.dll", "assembly=../Cerebral.EngineFixture.dll"));
    await Reject(() => controller.ActivateAsync("A", 4), "Traversal manifest must reject.");

    // A paused in-flight evaluation cannot be discarded or overlapped by a replacement.
    Pack(packages, "A"); controller.Resume(4);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var evaluation = controller.EvaluateAsync("lease", 9, "cerebral.workflow.transition", 1, WorkflowContract.EmptyObject, async token =>
    { entered.SetResult(); await release.Task; return WorkflowContract.EmptyObject; }, CancellationToken.None);
    await entered.Task; controller.Pause(4);
    Check(controller.Status().ActiveEvaluations == 1, "The actual evaluation lease must remain visible.");
    await Reject(() => controller.ActivateAsync("A", 4), "An active evaluation must prevent switching.");
    release.SetResult();
    using (var lease = await evaluation)
    {
        lease.Commit(_ => true);
        await Reject(() => Task.FromResult(lease.Commit(_ => true)), "A decision may commit only once.");
        await Reject(() => controller.ActivateAsync("A", 4), "An un-released commit lease must still prevent switching.");
    }
    Check(controller.Status().ActiveEvaluations == 0, "Disposed lease must release its issue binding.");

    // Sibling decisions must not publish after one candidate evaluation faults. Repeated faults do not
    // impersonate an owner pause; automatic recovery resumes only when the owner did not pause it.
    await controller.ActivateAsync("A", 4); controller.Resume(5);
    using (var sibling = await controller.EvaluateAsync("sibling", 1, "cerebral.workflow.transition", 1, WorkflowContract.EmptyObject, _ => Task.FromResult(WorkflowContract.EmptyObject), CancellationToken.None))
    using (var failed = await controller.EvaluateAsync("failure", 1, "cerebral.workflow.transition", 1, WorkflowContract.EmptyObject, _ => Task.FromResult(WorkflowContract.EmptyObject), CancellationToken.None))
    {
        failed.Reject("First candidate failure."); failed.Reject("Concurrent candidate failure.");
        await Reject(() => Task.FromResult(sibling.Commit(_ => true)), "A sibling cannot commit after its generation faults.");
        Check(!await controller.RecoverAsync(), "Recovery must wait for every outstanding evaluation lease.");
    }
    Check(await controller.RecoverAsync() && !controller.IsPaused && controller.Status().Epoch == 6, "Concurrent faults must preserve automatic resume intent.");
    controller.Pause(6);

    // Malfunctioning candidates hold work, rather than falsifying success or losing the user's request.
    foreach (var mode in new[] { "fail-evaluate", "stale-epoch", "alter-request", "bad-payload" })
    {
        Pack(packages, "A", mode);
        var epoch = controller.Status().Epoch;
        await controller.ActivateAsync("A", epoch); controller.Resume(epoch + 1);
        var id = "bad-" + mode; store.Submit(Submission(id)); var before = handler.Calls;
        var held = await runtime.RunAsync(id);
        Check(held.Status == WorkflowStatus.Queued && held.Effect is null && handler.Calls == before, "Engine failure must preserve accepted work without dispatch.");
        Check(await controller.RecoverAsync(), "Host lifetime recovery must restore a failed candidate.");
        Check(!controller.IsPaused && controller.Status().Recovery is not null && controller.Status().ActiveEvaluations == 0 && controller.Status().Active?.Slot == "B" && controller.Status().Epoch == epoch + 2, "Faulted candidate must restore its pinned fallback after leases settle and retain recovery diagnostics.");
        Check((await runtime.RunAsync(id)).Status == WorkflowStatus.Completed && handler.Calls == before + 1, "Pinned fallback must resume the same request exactly once.");
        controller.Pause(epoch + 2);
    }

    // Pause after decision, before dispatch: retain prepared effect, do not ask a new engine to recreate it.
    Pack(packages, "A"); var currentEpoch = controller.Status().Epoch; controller.Resume(currentEpoch);
    definition.BeforeReturn = () => { definition.BeforeReturn = null; controller.Pause(currentEpoch); };
    store.Submit(Submission("prepared-boundary")); var prepared = await runtime.RunAsync("prepared-boundary");
    var preparedId = prepared.Effect?.Id; var beforePrepared = handler.Calls;
    Check(prepared.Status == WorkflowStatus.Queued && prepared.Effect?.State == WorkflowEffectState.Prepared, "Safe pause must preserve a prepared intent.");
    await controller.ActivateAsync("A", currentEpoch); controller.Resume(currentEpoch + 1);
    var afterPrepared = await runtime.RunAsync("prepared-boundary");
    Check(afterPrepared.Status == WorkflowStatus.Completed && handler.Calls == beforePrepared + 1 && handler.LastEffect == preparedId, "Replacement must dispatch the exact old prepared effect once.");
    controller.Pause(currentEpoch + 1); await controller.RollbackAsync(currentEpoch + 1); controller.Resume(currentEpoch + 2);

    // Real host handler task outlives the engine. Its late receipt is still authoritative.
    handler.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    store.Submit(Submission("late-receipt")); var lateRun = runtime.RunAsync("late-receipt");
    await handler.Entered.Task; var dispatchedId = store.Get("late-receipt").Effect!.Id;
    currentEpoch = controller.Status().Epoch; controller.Pause(currentEpoch);
    Check(controller.Status().ActiveEvaluations == 0 && store.Get("late-receipt").Effect!.State == WorkflowEffectState.Dispatched, "Host effect and engine evaluation leases must remain distinct.");
    await controller.ActivateAsync("A", currentEpoch); controller.Resume(currentEpoch + 1);
    handler.Release.SetResult(); var lateCompleted = await lateRun;
    Check(lateCompleted.Status == WorkflowStatus.Completed && handler.LastEffect == dispatchedId, "Late receipt must settle the same effect under the new engine.");
    Check(lateCompleted.ActiveMilliseconds > 0, "Switch must retain actual effect accounting.");
    handler.Release = null; handler.Entered = null;
    controller.Pause(currentEpoch + 1); await controller.RollbackAsync(currentEpoch + 1);

    // In-memory code does not hold a file lock; ALC release is observed after its references disappear.
    var replacementFile = Path.Combine(packages, "A", "Cerebral.EngineFixture.dll");
    using (var unlocked = new FileStream(replacementFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Check(unlocked.Length > 0, "Retired code must be available for rebuilding without closing the host.");
    // Let synchronous async continuations unwind before probing collection. Unload is cooperative;
    // probing from inside the completing activation call's stack would keep its old generation alive.
    await Task.Delay(20);
    for (var i = 0; i < 12 && controller.Status().UnreleasedContexts > 0; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
    Check(controller.Status().UnreleasedContexts == 0, "Retired engine load contexts must actually become collectible.");

    // Reopen unpromoted candidate must prefer exact last known-good code, while retaining host data.
    var restartPackages = Path.Combine(root, "restart-packages"); var restartData = Path.Combine(root, "restart-data");
    Pack(restartPackages, "A", defaultEngine: true); Pack(restartPackages, "B");
    await using (var first = new EngineController(restartPackages, restartData))
    { await first.InitializeAsync(); first.Pause(1); await first.ActivateAsync("B", 1); }
    await using (var reopened = new EngineController(restartPackages, restartData))
    {
        await reopened.InitializeAsync();
        Check(reopened.Status().Active?.Slot == "A" && !reopened.Status().CandidatePending, "Restart must not promote an unconfirmed candidate.");
        Check(reopened.Status().Epoch == 3 && reopened.IsPaused, "Restart fallback must advance epoch and preserve owner pause.");
    }
    // Feature failures are ordinary work evidence, and an explicit owner pause wins over fault recovery.
    var boundaryPackages = Path.Combine(root, "boundary-packages");
    Pack(boundaryPackages, "A"); Pack(boundaryPackages, "B");
    await using (var boundary = new EngineController(boundaryPackages, Path.Combine(root, "boundary-data")))
    {
        await boundary.InitializeAsync(); boundary.Pause(1); await boundary.ActivateAsync("B", 1); boundary.Resume(2);
        await Reject(async () => { using var lease = await boundary.EvaluateAsync("feature-failure", 1,
            "cerebral.workflow.transition", 1, WorkflowContract.EmptyObject,
            _ => Task.FromException<JsonElement>(new InvalidOperationException("Ordinary feature failure.")), CancellationToken.None); },
            "Feature failure must remain a failure rather than yielding a successful decision.");
        Check(!boundary.IsPaused && boundary.Status().Error is null && boundary.Status().CandidatePending && boundary.Status().Epoch == 2,
            "An ordinary feature failure must not fault or replace the selected engine.");
        Check(!await boundary.RecoverAsync(), "An ordinary feature failure must not trigger automatic engine recovery.");
        using (var lease = await boundary.EvaluateAsync("owner-pause", 1, "cerebral.workflow.transition", 1,
                   WorkflowContract.EmptyObject, _ => Task.FromResult(WorkflowContract.EmptyObject), CancellationToken.None))
            lease.Reject("Candidate failure before owner pause.");
        boundary.Pause(2);
        Check(await boundary.RecoverAsync() && boundary.Status().Active?.Slot == "A" && boundary.IsPaused,
            "An explicit owner pause must survive automatic fallback instead of being silently resumed.");
    }

    // Cancellation during loading the fallback must not consume the single automatic recovery attempt.
    var cancellationPackages = Path.Combine(root, "cancellation-packages");
    Pack(cancellationPackages, "A", "slow-health"); Pack(cancellationPackages, "B", "fail-evaluate");
    await using (var cancellation = new EngineController(cancellationPackages, Path.Combine(root, "cancellation-data")))
    {
        await cancellation.InitializeAsync(); cancellation.Pause(1); await cancellation.ActivateAsync("B", 1); cancellation.Resume(2);
        await Reject(async () => { using var lease = await cancellation.EvaluateAsync("cancelled-recovery", 1,
            "cerebral.workflow.transition", 1, WorkflowContract.EmptyObject,
            _ => Task.FromResult(WorkflowContract.EmptyObject), CancellationToken.None); }, "The candidate must fault before testing recovery cancellation.");
        var wasCancelled = false;
        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
            try { await cancellation.RecoverAsync(stop.Token); } catch (OperationCanceledException) { wasCancelled = true; }
        Check(wasCancelled && cancellation.Status().Epoch == 2 && cancellation.Status().CandidatePending && cancellation.IsPaused,
            "Cancelled fallback loading must preserve the failed candidate and the pinned fallback for retry.");
        Check(await cancellation.RecoverAsync() && cancellation.Status().Active?.Slot == "A" &&
              cancellation.Status().Epoch == 3 && !cancellation.IsPaused,
            "A new host-lifetime recovery attempt must succeed after prepublication cancellation.");
    }
    var missingPackages = Path.Combine(root, "missing-packages");
    await using (var missing = new EngineController(missingPackages, Path.Combine(root, "missing-data")))
    { await missing.InitializeAsync(); Check(missing.IsPaused && missing.Status().Active is null && missing.Status().Error is not null, "Missing engine must remain diagnosable without failing host construction."); }
    Console.WriteLine($"Engine activation checks passed: {checks} (actual compiled engine loading/unloading and local SQLite; deterministic feature/handler fixtures, no model inference or installed UI evidence).");
}
finally { Directory.Delete(root, true); }

sealed class Definition : IWorkflowDefinition
{
    public Action? BeforeReturn;
    public WorkflowDefinitionDescriptor Descriptor => new("fixture:work", "1", "Engine acceptance fixture", WorkflowContract.EmptyObject, []);
    public WorkflowStep Advance(WorkflowRun run)
    {
        var step = run.Signal.Kind == WorkflowSignalKind.Start
            ? new WorkflowStep(WorkflowContract.EmptyObject, new InvokeWorkflowCommand("fixture:effect", 1, WorkflowContract.EmptyObject))
            : new WorkflowStep(WorkflowContract.EmptyObject, new CompleteWorkflow(JsonSerializer.SerializeToElement(new { completed = true })));
        BeforeReturn?.Invoke(); return step;
    }
}
sealed class Handler : IWorkflowCommandHandler
{
    public int Calls; public string? LastEffect;
    public TaskCompletionSource? Entered; public TaskCompletionSource? Release;
    public WorkflowCommandDescriptor Descriptor => new("fixture:effect", 1, "Acceptance effect", WorkflowContract.EmptyObject, WorkflowContract.EmptyObject, [], TimeoutSeconds: 30);
    public async Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
    { Calls++; LastEffect = context.EffectId; Entered?.SetResult(); if (Release is not null) await Release.Task; return new(WorkflowEffectState.Succeeded, WorkflowContract.EmptyObject); }
}
sealed class Module(Definition definition, Handler handler) : IWorkflowModule
{ public string Id => "fixture"; public IReadOnlyList<IWorkflowDefinition> Workflows => [definition]; public IReadOnlyList<IWorkflowCommandHandler> Commands => [handler]; }


// This opt-in SPI fixture uses a prelaunch signed test-host bundle. It never replaces an
// already bound assembly, regenerates package metadata, or exercises model/provider effects.
static class RetainedEnginePackageChecks
{
    private sealed record Pin(string Name, long Bytes, string Sha256);
    private sealed record Held(string Path, Pin Pin, FileStream Stream);
    private static readonly string[] PackageNames = ["Cerebral.Engine.Default.dll", "engine.ini", "engine-settings.ini"];
    private static readonly string[] HostNames = ["Cerebral.Engine.dll", "Cerebral.Engine.Contracts.dll", "Cerebral.Contracts.dll"];
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    public static async Task<int> RunAsync(string[] arguments)
    {
        var step = "arguments";
        var checks = 0;
        var posts = 0;
        var cleanup = 0;
        var callbackCalls = 0;
        var failures = new List<string>();
        var holds = new List<Held>();
        EngineController? controller = null;
        FileStream? reservation = null;
        string? scratch = null;
        bool bodySucceeded = false;
        string? admittedManifestSha = null;
        Pin[] reportedPackage = [];
        Pin[] reportedHost = [];
        void Check(bool value) { if (!value) throw new InvalidDataException("Retained engine guard refused."); checks++; }
        try
        {
            Check(arguments.Length == 3 && arguments[0] == "--retained-package" && IsSha(arguments[2]));
            Check(OperatingSystem.IsWindows());
            var manifestPath = Absolute(arguments[1]);
            step = "manifest";
            var manifestPin = new Pin(Path.GetFileName(manifestPath), 0, arguments[2]);
            var manifest = Open(manifestPath, manifestPin, 32 * 1024, false);
            holds.Add(manifest);
            var manifestBytes = ReadAll(manifest.Stream, 32 * 1024);
            var jsonText = new UTF8Encoding(false, true).GetString(manifestBytes);
            Check(!jsonText.StartsWith('\uFEFF'));
            using var document = JsonDocument.Parse(jsonText, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            Closed(root, "schema", "scratchParent", "scratchName", "packageDirectory", "packageFiles", "hostDirectory", "hostFiles");
            Check(Text(root, "schema") == "cerebral.retained-engine-qualification/1");
            var parent = Absolute(Text(root, "scratchParent"));
            OrdinaryDirectory(parent);
            Check(Paths.Equals(Path.GetDirectoryName(manifestPath), parent));
            var name = Text(root, "scratchName");
            Check(name.StartsWith("retained-engine-", StringComparison.Ordinal) && name.Length is >= 17 and <= 80 &&
                name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
            var package = Absolute(Text(root, "packageDirectory"));
            var host = Absolute(Text(root, "hostDirectory"));
            // Fixed task layout prevents a manifest from selecting installed roots or another host.
            Check(Paths.Equals(package, Path.Combine(parent, "EngineInput", "A")) &&
                Paths.Equals(host, Path.Combine(parent, "EngineRun")) &&
                Paths.Equals(host, Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory))));
            OrdinaryDirectory(package);
            OrdinaryDirectory(host);
            var packagePins = Pins(root.GetProperty("packageFiles"), PackageNames);
            var hostPins = Pins(root.GetProperty("hostFiles"), HostNames);
            step = "input-custody";
            var originals = new List<Held>();
            foreach (var pin in packagePins)
            {
                var held = Open(Path.Combine(package, pin.Name), pin, pin.Name.EndsWith(".dll", StringComparison.Ordinal) ? 32 * 1024 * 1024 : 32 * 1024);
                holds.Add(held); originals.Add(held);
            }
            foreach (var pin in hostPins) holds.Add(Open(Path.Combine(host, pin.Name), pin, 32 * 1024 * 1024));
            // These types are statically referenced. Root must install the signed cohort in the
            // test bundle BEFORE launch; a second LoadFrom or resolver would not prove this join.
            var locations = new[]
            {
                typeof(EngineController).Assembly.Location,
                typeof(IEnginePlugin).Assembly.Location,
                typeof(WorkflowRun).Assembly.Location
            };
            for (var i = 0; i < HostNames.Length; i++)
                Check(Paths.Equals(Absolute(locations[i]), Path.Combine(host, HostNames[i])));
            Check(EngineProtocol.Id == "pegasus.cerebral.engine" && EngineProtocol.Version == 1);
            admittedManifestSha = arguments[2];
            reportedPackage = packagePins;
            reportedHost = hostPins;
            step = "scratch";
            scratch = Path.Combine(parent, name);
            Check(scratch.Length <= 200);
            RequireAbsent(scratch);
            // The exclusive reservation serializes cooperative fixture invocations. This is
            // ordinary filesystem custody, not hostile same-owner or private-ACL attestation.
            reservation = new FileStream(scratch + ".reserve", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            RequireAbsent(scratch);
            Directory.CreateDirectory(scratch);
            OrdinaryDirectory(scratch);
            Check(!Directory.EnumerateFileSystemEntries(scratch).Any());
            var engines = Path.Combine(scratch, "Engines");
            var slot = Path.Combine(engines, "A");
            Directory.CreateDirectory(slot);
            OrdinaryDirectory(slot);
            foreach (var original in originals)
            {
                original.Stream.Position = 0;
                var target = Path.Combine(slot, original.Pin.Name);
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[64 * 1024];
                    long copied = 0;
                    int read;
                    while ((read = original.Stream.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        copied = checked(copied + read);
                        Check(copied <= original.Pin.Bytes);
                        output.Write(buffer, 0, read);
                    }
                    Check(copied == original.Pin.Bytes);
                    output.Flush(true);
                }
                holds.Add(Open(target, original.Pin, original.Pin.Name.EndsWith(".dll", StringComparison.Ordinal) ? 32 * 1024 * 1024 : 32 * 1024));
            }
            Check(Directory.EnumerateFiles(slot).Select(Path.GetFileName).Order(StringComparer.Ordinal)
                .SequenceEqual(PackageNames.Order(StringComparer.Ordinal)));
            Check(!Directory.EnumerateDirectories(slot).Any());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            // Cancellation is cooperative: every issued task is awaited to actual terminality.
            // There is no timeout-detach or hard shutdown guarantee for arbitrary plugin code.
            var token = deadline.Token;
            step = "initialize";
            controller = new EngineController(engines, Path.Combine(scratch, "state"));
            await controller.InitializeAsync(token);
            Ready(controller, packagePins, Check);
            var epoch = controller.Status().Epoch;
            Check(epoch == 1);
            step = "transition";
            var canary = JsonSerializer.SerializeToElement(new { canary = true });
            using (var lease = await controller.EvaluateAsync("retained-transition", 7, "cerebral.workflow.transition", 1,
                WorkflowContract.EmptyObject, ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    callbackCalls++;
                    return Task.FromResult(canary);
                }, token))
            {
                Envelope(lease.Decision, "retained-transition", 7, epoch, packagePins[2].Sha256, "cerebral.workflow.step", Check);
                Check(callbackCalls == 1 && lease.Decision.Payload.ValueKind == JsonValueKind.Object &&
                    lease.Decision.Payload.EnumerateObject().Count() == 1 && lease.Decision.Payload.GetProperty("canary").ValueKind == JsonValueKind.True);
                Check(lease.Commit(value => value.Payload.GetProperty("canary").GetBoolean()));
                var twiceRefused = false;
                try { lease.Commit(_ => true); } catch (InvalidOperationException) { twiceRefused = true; }
                Check(twiceRefused && controller.Status().ActiveEvaluations == 1);
            }
            Check(controller.Status().ActiveEvaluations == 0 && controller.Status().CommittedDecisions == 1);
            step = "agents-plan";
            var assignments = JsonSerializer.SerializeToElement(new { assignments = new[] { new { slot = 1 } } });
            using (var lease = await controller.EvaluateAsync("retained-plan", 8, "cerebral.agents.plan", 1,
                assignments, _ => throw new InvalidOperationException("Unexpected feature callback."), token))
            {
                Envelope(lease.Decision, "retained-plan", 8, epoch, packagePins[2].Sha256, "cerebral.agents.assignment-plan", Check);
                Closed(lease.Decision.Payload, "assignments");
                Check(lease.Decision.Payload.GetProperty("assignments").GetRawText() == assignments.GetProperty("assignments").GetRawText());
                Check(lease.Commit(_ => true));
            }
            step = "idle-policy";
            foreach (var value in new[] { (Minutes: 0, Elapsed: 60_000L, Expected: false),
                (Minutes: 1, Elapsed: 59_999L, Expected: false), (Minutes: 1, Elapsed: 60_000L, Expected: true) })
            {
                using var lease = await controller.EvaluateAsync("retained-idle", 9, "cerebral.model.idle", 1,
                    JsonSerializer.SerializeToElement(new { idleMinutes = value.Minutes, idleMilliseconds = value.Elapsed }),
                    _ => throw new InvalidOperationException("Unexpected feature callback."), token);
                Envelope(lease.Decision, "retained-idle", 9, epoch, packagePins[2].Sha256, "cerebral.model.idle-decision", Check);
                Closed(lease.Decision.Payload, "unload");
                var unload = lease.Decision.Payload.GetProperty("unload");
                Check((unload.ValueKind is JsonValueKind.True or JsonValueKind.False) && unload.GetBoolean() == value.Expected);
                Check(lease.Commit(_ => true));
                // This observes a pure decision only; no model or unload handler is present.
            }
            Check(callbackCalls == 1 && controller.Status().ActiveEvaluations == 0 && controller.Status().CommittedDecisions == 5);
            step = "epoch-fences";
            Check(controller.Pause(epoch).Paused);
            var pausedRefused = false;
            try
            {
                using var unexpected = await controller.EvaluateAsync("retained-paused", 10, "cerebral.workflow.transition", 1,
                    WorkflowContract.EmptyObject, _ => { callbackCalls++; return Task.FromResult(canary); }, token);
            }
            catch (EnginePausedException) { pausedRefused = true; }
            Check(pausedRefused && callbackCalls == 1);
            var staleRefused = false;
            try { controller.Resume(epoch - 1); } catch (InvalidOperationException) { staleRefused = true; }
            Check(staleRefused && controller.IsPaused && controller.Status().Epoch == epoch);
            Check(!controller.Resume(epoch).Paused && controller.Status().Epoch == epoch);
            step = "dispose-reopen";
            await controller.DisposeAsync();
            Check(controller.Status().Active is null && controller.Status().ActiveEvaluations == 0 && controller.Status().Error is null);
            controller = null;
            controller = new EngineController(engines, Path.Combine(scratch, "state"));
            await controller.InitializeAsync(token);
            Ready(controller, packagePins, Check);
            Check(controller.Status().Epoch == epoch && controller.Status().CommittedDecisions == 0);
            await controller.DisposeAsync();
            Check(controller.Status().Active is null && controller.Status().Error is null && controller.Status().ActiveEvaluations == 0);
            controller = null;
            bodySucceeded = true;
        }
        catch (Exception) { failures.Add(step); }
        finally
        {
            // Each cleanup/posthash runs independently. A failure vetoes success, but never
            // deletes the diagnostic scratch or replaces an earlier failure with a raw message.
            if (controller is not null)
                try { await controller.DisposeAsync(); } catch (Exception) { cleanup++; failures.Add("controller-cleanup"); }
            foreach (var held in holds)
                try { Verify(held); posts++; } catch (Exception) { failures.Add("input-posthash"); }
            for (var i = holds.Count - 1; i >= 0; i--)
                try { holds[i].Stream.Dispose(); } catch (Exception) { cleanup++; failures.Add("stream-cleanup"); }
            if (reservation is not null)
                try { reservation.Dispose(); } catch (Exception) { cleanup++; failures.Add("reservation-cleanup"); }
        }
        var success = bodySucceeded && failures.Count == 0 && cleanup == 0;
        // Fixed fields contain no input paths, package bodies, exception text or user data.
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schema = "cerebral.retained-engine-qualification-result/1", success, checks, posthashes = posts,
            manifestSha256 = admittedManifestSha,
            packagePins = reportedPackage.Select(p => new { name = p.Name, bytes = p.Bytes, sha256 = p.Sha256 }).ToArray(),
            hostPins = reportedHost.Select(p => new { name = p.Name, bytes = p.Bytes, sha256 = p.Sha256 }).ToArray(),
            cleanupFailures = cleanup, failureSteps = failures.Distinct(StringComparer.Ordinal).ToArray(),
            callbackCalls, retainedScratch = scratch is not null, packageMetadataRewritten = false,
            prelaunchHostBundleRequired = true, mappedBytesIndependentlyMeasured = false,
            spiLifecycleOnly = true, modelOrProviderExecuted = false, installedStateObserved = false,
            physicalUnloadProven = false, generalAbiCompatibilityProven = false
        }));
        return success ? 0 : 1;
    }

    private static void Ready(EngineController controller, Pin[] pins, Action<bool> check)
    {
        var status = controller.Status();
        check(!controller.IsPaused && !status.Paused && status.Error is null && status.Recovery is null &&
            !status.CandidatePending && status.ActiveEvaluations == 0 && status.KnownGoodSlot == "A" &&
            status.Active is { Slot: "A", Id: "pegasus.default-engine", Version: "1.0.0",
                EntryType: "Cerebral.Engine.Default.DefaultEnginePlugin", AssemblyName: "Cerebral.Engine.Default.dll" });
        check(status.Active!.AssemblySha256 == pins[0].Sha256 && status.Active.ConfigurationSha256 == pins[2].Sha256);
        foreach (var contract in new[] { "cerebral.workflow.transition", "cerebral.agents.plan", "cerebral.model.idle" })
            check(controller.SupportsWork(contract, 1) && !controller.SupportsWork(contract, 2));
    }

    private static void Envelope(EngineDecision decision, string work, long revision, long epoch,
        string fingerprint, string output, Action<bool> check) =>
        check(decision.OperationId.Length == 32 && decision.OperationId.All(Uri.IsHexDigit) &&
            decision.WorkId == work && decision.ExpectedRevision == revision && decision.ActivationEpoch == epoch &&
            decision.ConfigurationFingerprint == fingerprint && decision.Contract == output && decision.Version == 1);

    private static bool IsSha(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string Text(JsonElement value, string key)
    {
        var item = value.GetProperty(key);
        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 512 } text ||
            text.Any(char.IsControl)) throw new InvalidDataException("Invalid bounded text.");
        return text;
    }
    private static void Closed(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected closed object.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in value.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw new InvalidDataException("Unexpected or duplicate field.");
        if (seen.Count != fields.Length) throw new InvalidDataException("Missing field.");
    }
    private static Pin[] Pins(JsonElement rows, string[] names)
    {
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != names.Length)
            throw new InvalidDataException("Invalid fixed input set.");
        var result = new List<Pin>();
        foreach (var row in rows.EnumerateArray())
        {
            Closed(row, "name", "bytes", "sha256");
            var name = Text(row, "name"); var sha = Text(row, "sha256");
            if (!names.Contains(name, StringComparer.Ordinal) || result.Any(x => Paths.Equals(x.Name, name)) ||
                !IsSha(sha) || row.GetProperty("bytes").ValueKind != JsonValueKind.Number ||
                !row.GetProperty("bytes").TryGetInt64(out var bytes) || bytes < 1 || bytes > 32 * 1024 * 1024)
                throw new InvalidDataException("Invalid input pin.");
            result.Add(new(name, bytes, sha));
        }
        return names.Select(name => result.Single(x => x.Name == name)).ToArray();
    }
    private static string Absolute(string value)
    {
        if (value.Length is < 3 or > 240 || value.Any(char.IsControl) || !Path.IsPathFullyQualified(value) ||
            value.StartsWith(@"\\", StringComparison.Ordinal) || value.Contains('/') ||
            value.IndexOf(':', 2) >= 0 || !char.IsAsciiLetter(value[0]) || value[1] != ':')
            throw new InvalidDataException("Invalid absolute local path.");
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (!Paths.Equals(canonical, Path.TrimEndingDirectorySeparator(value)))
            throw new InvalidDataException("Noncanonical path.");
        foreach (var part in canonical[3..].Split('\\'))
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 ||
                IsDevice(part)) throw new InvalidDataException("Invalid path component.");
        return canonical;
    }
    private static bool IsDevice(string value)
    {
        var stem = value.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] is >= '0' and <= '9';
    }
    private static void OrdinaryDirectory(string directory)
    {
        var current = Absolute(directory);
        while (true)
        {
            var info = new DirectoryInfo(current);
            if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                info.LinkTarget is not null) throw new InvalidDataException("Directory custody refused.");
            var parent = Path.GetDirectoryName(current);
            if (parent is null) break;
            current = parent;
        }
    }
    private static void RequireAbsent(string target)
    {
        OrdinaryDirectory(Path.GetDirectoryName(target)!);
        try { _ = File.GetAttributes(target); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new InvalidDataException("Fresh scratch required.");
    }
    private static Held Open(string file, Pin pin, long maximum, bool lengthPinned = true)
    {
        file = Absolute(file);
        OrdinaryDirectory(Path.GetDirectoryName(file)!);
        var attributes = File.GetAttributes(file);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            new FileInfo(file).LinkTarget is not null) throw new InvalidDataException("File custody refused.");
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length < 1 || stream.Length > maximum || lengthPinned && stream.Length != pin.Bytes)
                throw new InvalidDataException("Input length refused.");
            var actual = pin with { Bytes = stream.Length };
            var held = new Held(file, actual, stream);
            Verify(held);
            return held;
        }
        catch (Exception primary)
        {
            try { stream.Dispose(); }
            catch (Exception release) { throw new AggregateException(primary, release); }
            throw;
        }
    }
    private static void Verify(Held held)
    {
        held.Stream.Position = 0;
        if (held.Stream.Length != held.Pin.Bytes ||
            Convert.ToHexString(SHA256.HashData(held.Stream)).ToLowerInvariant() != held.Pin.Sha256)
            throw new InvalidDataException("Input hash refused.");
        held.Stream.Position = 0;
    }
    private static byte[] ReadAll(FileStream stream, int maximum)
    {
        if (stream.Length > maximum) throw new InvalidDataException("Input bound refused.");
        var data = new byte[checked((int)stream.Length)];
        stream.Position = 0;
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Input changed.");
        stream.Position = 0;
        return data;
    }
}
