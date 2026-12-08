using System.Diagnostics;
using Cerebral.Worker;

namespace Cerebral.Worker.Tests;

public static class GpuMetricsTests
{
    public static void Run()
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }

        var devices = HardwareProbe.ParseGpuInventory(
            "NVIDIA GeForce RTX 5080, 16303, 1954, 14024, 37\n");
        Check(devices.Count == 1 && devices[0].Name == "NVIDIA GeForce RTX 5080" &&
              devices[0].TotalMb == 16_303 && devices[0].UsedMb == 1_954 && devices[0].FreeMb == 14_024 &&
              devices[0].UtilizationPercent == 37,
            "GPU inventory parsing must retain driver-reported utilization and used/total/free VRAM.");

        var unified = HardwareProbe.ParseGpuInventory("NVIDIA GB10, 128000, 42000, 86000, 12\n", 128_000, 90_000);
        Check(unified.Single() is { Unified: true, TotalMb: 128_000, FreeMb: 90_000, UsedMb: 38_000, UtilizationPercent: 12 },
            "Unified-memory GPU parsing must report the shared physical pool once.");

        var numeric = HardwareProbe.ParseGpuProcessMemory("101, 2048\n202, 512\n303, 4096\n", new HashSet<int> { 101, 202 });
        Check(numeric.UsedMb == 2_560 && numeric.Error is null,
            "Numeric process VRAM rows must sum only the Worker/model process identities.");

        var noMatch = HardwareProbe.ParseGpuProcessMemory("303, 4096\n", new HashSet<int> { 101, 202 });
        Check(noMatch.UsedMb == 0 && noMatch.Error is null,
            "A successful process probe with no matching GPU processes must report zero rather than unavailable.");

        var wddm = HardwareProbe.ParseGpuProcessMemory("101, [N/A]\n", new HashSet<int> { 101 });
        Check(wddm.UsedMb is null && wddm.Error?.Contains("WDDM", StringComparison.Ordinal) == true,
            "A WDDM N/A row must degrade to unavailable with an actionable reason instead of false zero VRAM.");

        var partial = HardwareProbe.ParseGpuProcessMemory("101, 2048\n202, [N/A]\n", new HashSet<int> { 101, 202 });
        Check(partial.UsedMb is null && partial.Error is not null,
            "A partially measurable process set must stay unavailable instead of under-reporting Cerebral VRAM.");

        Console.WriteLine($"GPU metrics: {checks} deterministic NVIDIA output parsing checks passed; no GPU process or driver was invoked.");
    }

    public static async Task<int> RunOwnedProcessAsync(string parent)
    {
        var root = NewTestRoot(parent);
        var children = new List<string>();
        Exception? primary = null;
        var cleanup = new List<Exception>();
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++;
        }
        string ChildRoot()
        {
            var path = Path.Combine(root, "child-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Fixture child path already exists.");
            Directory.CreateDirectory(path);
            children.Add(path);
            return path;
        }
        try
        {
            // The existing default/parser selector remains entirely process-free.
            Run();
            using (var exact = new CountingReader(new string('a', HardwareProbe.MaximumProbeCharacters)))
            {
                var capture = await HardwareProbe.DrainOwnedProbeAsync(exact);
                Check(capture.EndOfStream && !capture.Overflow && capture.Failure is null &&
                    capture.Text.Length == HardwareProbe.MaximumProbeCharacters && exact.EofReads == 1,
                    "An exact-bound stream must retain all text and observe actual EOF.");
            }
            using (var overflow = new CountingReader(new string('b', HardwareProbe.MaximumProbeCharacters + 8193)))
            {
                var capture = await HardwareProbe.DrainOwnedProbeAsync(overflow);
                Check(capture.EndOfStream && capture.Overflow && capture.Failure is null &&
                    capture.Text.Length == HardwareProbe.MaximumProbeCharacters &&
                    overflow.CharactersRead == HardwareProbe.MaximumProbeCharacters + 8193 && overflow.EofReads == 1,
                    "Overflow must discard to actual EOF without retaining unbounded text.");
            }
            using (var fault = new FaultingReader())
            {
                var capture = await HardwareProbe.DrainOwnedProbeAsync(fault);
                Check(!capture.EndOfStream && capture.Failure is IOException && !capture.Overflow,
                    "A terminal failed reader is explicitly not EOF or usable measurement.");
            }
            var first = new IOException("fixture-primary");
            var release = new IOException("fixture-dispose");
            Exception? composed = null;
            try { HardwareProbe.ThrowProbeFailure(first, Array.Empty<Exception>(), CancellationToken.None); }
            catch (Exception error) { composed = error; }
            Check(ReferenceEquals(composed, first), "A sole primary failure must preserve its identity.");
            composed = null;
            try { HardwareProbe.ThrowProbeFailure(first, new[] { release }, CancellationToken.None); }
            catch (Exception error) { composed = error; }
            Check(composed is IOException { InnerException: AggregateException aggregate } &&
                aggregate.InnerExceptions.Count == 2 && ReferenceEquals(aggregate.InnerExceptions[0], first) &&
                ReferenceEquals(aggregate.InnerExceptions[1], release),
                "A disposal failure must preserve the primary first and cleanup second.");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel(); composed = null;
                try { HardwareProbe.ThrowProbeFailure(first, new[] { release }, cancelled.Token); }
                catch (Exception error) { composed = error; }
                Check(composed is OperationCanceledException cancellation && cancellation.CancellationToken == cancelled.Token &&
                    cancellation.InnerException is AggregateException combined &&
                    combined.InnerExceptions.Count == 2 && ReferenceEquals(combined.InnerExceptions[0], first) &&
                    ReferenceEquals(combined.InnerExceptions[1], release),
                    "Caller cancellation must stay outermost after settlement without losing primary/disposal failures.");
            }

            foreach (var mode in new[] { "normal", "nonzero", "dual", "flood" })
            {
                var childRoot = ChildRoot();
                using var process = NewChild(mode, childRoot);
                var result = await HardwareProbe.ExecuteOwnedQueryAsync(process, TimeSpan.FromSeconds(20), CancellationToken.None);
                Check(process.HasExited && result.ExitCode == (mode == "nonzero" ? 23 : 0),
                    "The same original must actually exit before a result is returned.");
                Check(result.Output.EndOfStream && result.Error.EndOfStream &&
                    result.Output.Failure is null && result.Error.Failure is null,
                    "Successful captures require both actual EOF observations.");
                Check(await AtEofAsync(process.StandardOutput) && await AtEofAsync(process.StandardError),
                    "Both same-original readers must independently return zero after completion.");
                if (mode is "normal" or "nonzero")
                    Check(result.Output.Text == "probe-output\n" && result.Error.Text == "probe-error\n" &&
                        !result.Output.Overflow && !result.Error.Overflow,
                        "Normal and nonzero results retain both streams without parsing a failed command.");
                else if (mode == "dual")
                    Check(result.Output.Text.Length == 60_000 && result.Error.Text.Length == 60_000 &&
                        result.Output.Text.All(c => c == 'o') && result.Error.Text.All(c => c == 'e') &&
                        !result.Output.Overflow && !result.Error.Overflow,
                        "Independent concurrent drains must handle output larger than ordinary pipe capacity.");
                else
                    Check(result.Output.Overflow && result.Error.Overflow &&
                        result.Output.Text.Length == HardwareProbe.MaximumProbeCharacters &&
                        result.Error.Text.Length == HardwareProbe.MaximumProbeCharacters && File.Exists(Path.Combine(childRoot, "ready")),
                        "Both overflowed streams must be fully consumed; the child reaches its final marker and exit.");
                if (mode == "normal")
                {
                    var pid = process.Id; Exception? reused = null;
                    try { await HardwareProbe.ExecuteOwnedQueryAsync(process, TimeSpan.FromSeconds(1), CancellationToken.None); }
                    catch (Exception error) { reused = error; }
                    Check(reused is ArgumentException && process.Id == pid && process.HasExited,
                        "The internal seam must refuse an already-associated Process without relaunching it.");
                }
            }

            {
                var childRoot = ChildRoot();
                using var process = NewChild("normal", childRoot);
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel(); Exception? failure = null;
                try { await HardwareProbe.ExecuteOwnedQueryAsync(process, TimeSpan.FromSeconds(5), cancellation.Token); }
                catch (Exception error) { failure = error; }
                var unstarted = false;
                try { _ = process.Id; } catch (InvalidOperationException) { unstarted = true; }
                Check(failure is OperationCanceledException && unstarted && !File.Exists(Path.Combine(childRoot, "ready")),
                    "A pre-cancelled caller must not start any child.");
            }

            {
                var childRoot = ChildRoot();
                using var process = NewChild("linger", childRoot);
                Exception? failure = null;
                try { await HardwareProbe.ExecuteOwnedQueryAsync(process, TimeSpan.FromSeconds(5), CancellationToken.None); }
                catch (Exception error) { failure = error; }
                Check(failure is TimeoutException && File.Exists(Path.Combine(childRoot, "ready")) && process.HasExited,
                    "The default five-second deadline must settle its actual ready child before returning unavailable.");
                Check(await AtEofAsync(process.StandardOutput) && await AtEofAsync(process.StandardError),
                    "Timeout settlement must reap the original and drain both healthy streams to EOF.");
            }

            foreach (var mode in new[] { "linger", "race" })
            {
                var childRoot = ChildRoot();
                using var process = NewChild(mode, childRoot);
                using var cancellation = new CancellationTokenSource();
                var operation = HardwareProbe.ExecuteOwnedQueryAsync(process, TimeSpan.FromSeconds(20), cancellation.Token);
                Exception? failure = null;
                try
                {
                    await WaitReadyAsync(childRoot, operation);
                    cancellation.Cancel();
                    await operation;
                }
                catch (Exception error) { failure = error; }
                finally
                {
                    // Even a readiness/assertion failure cannot dispose a still-owned child operation.
                    cancellation.Cancel();
                    try { await operation; }
                    catch (Exception error) { failure ??= error; }
                }
                Check(process.HasExited && (failure is OperationCanceledException cancelled &&
                    cancelled.CancellationToken == cancellation.Token || mode == "race" && failure is null),
                    "Post-start cancellation/natural-exit races must settle this original before terminal outcome.");
                Check(await AtEofAsync(process.StandardOutput) && await AtEofAsync(process.StandardError),
                    "Cancellation must not cancel or release either reader before its actual EOF.");
            }
            checks += await RunShutdownChecksAsync(ChildRoot, cleanup);
        }
        catch (Exception error) { primary = error; }
        finally
        {
            // Delete only fixed files and now-empty directories created by this invocation, never recursively.
            foreach (var child in children)
            {
                try
                {
                    RequirePlainDirectory(child);
                    var ready = Path.Combine(child, "ready");
                    if (File.Exists(ready))
                    {
                        if ((File.GetAttributes(ready) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked fixture marker.");
                        File.Delete(ready);
                    }
                    Directory.Delete(child, recursive: false);
                }
                catch (Exception error) { cleanup.Add(error); }
            }
            try { RequirePlainDirectory(root); Directory.Delete(root, recursive: false); }
            catch (Exception error) { cleanup.Add(error); }
        }
        if (cleanup.Count != 0)
        {
            var failures = new List<Exception>();
            if (primary is not null) failures.Add(primary);
            failures.AddRange(cleanup);
            throw new AggregateException("Owned GPU-probe fixture or scratch cleanup failed.", failures);
        }
        if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        Console.WriteLine($"Hardware probe lifecycle: {checks} checks passed; owned harmless test children and managed streams only, no GPU/model/provider or foreign process.");
        return checks;
    }

    public static async Task<int> RunOwnedChildAsync(string mode, string root)
    {
        if (mode is not ("normal" or "nonzero" or "dual" or "flood" or "linger" or "race"))
            throw new ArgumentException("Unknown owned probe child mode.");
        RequirePlainDirectory(root);
        var parent = Path.GetDirectoryName(root)!;
        if (!GuidLeaf(Path.GetFileName(root), "child-") || !GuidLeaf(Path.GetFileName(parent), "gpu-probe-"))
            throw new ArgumentException("The child requires its exact private fixture directory.");
        var ready = Path.Combine(root, "ready");
        if (mode is "dual" or "flood")
        {
            var count = mode == "dual" ? 60_000 : 262_144;
            await Task.WhenAll(Console.Out.WriteAsync(new string('o', count)), Console.Error.WriteAsync(new string('e', count)));
        }
        else
        {
            await Console.Out.WriteAsync("probe-output\n");
            await Console.Error.WriteAsync("probe-error\n");
        }
        await Console.Out.FlushAsync(); await Console.Error.FlushAsync();
        using (var marker = new FileStream(ready, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            marker.Write(new byte[] { 1 }); marker.Flush(true);
        }
        if (mode == "linger") await Task.Delay(TimeSpan.FromSeconds(30));
        if (mode == "race") await Task.Delay(100);
        return mode == "nonzero" ? 23 : 0;
    }

    private static Process NewChild(string mode, string root, Process? original = null)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No current test executable.");
        if (!Path.IsPathFullyQualified(executable)) throw new InvalidOperationException("Test executable must be absolute.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(GpuMetricsTests).Assembly.Location);
        start.ArgumentList.Add("--hardware-probe-owned-child"); start.ArgumentList.Add(mode); start.ArgumentList.Add(root);
        var process = original ?? new Process();
        process.StartInfo = start;
        return process;
    }

    private static async Task<int> RunShutdownChecksAsync(Func<string> childRoot, List<Exception> cleanup)
    {
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++;
        }
        static HardwareProbe.OwnedQueryResult ManagedResult() =>
            new(0, new("", true, false, null), new("", true, false, null));
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var scope = new LifetimeCase(cleanup))
        {
            var close = scope.Owner.CloseAndDrainAsync();
            Check(ReferenceEquals(close, scope.Owner.CloseAndDrainAsync()), "Repeated close must return the same retained completion.");
            Check(await scope.FailureAsync(close) is null, "An empty lifetime must close without creating a child.");
            var invoked = false; Exception? refusal = null;
            try { scope.Owner.RunAsync(_ => { invoked = true; return Task.FromResult(ManagedResult()); }, CancellationToken.None); }
            catch (Exception error) { refusal = error; }
            Check(refusal is IOException && !invoked, "Closed admission must refuse before invoking the query factory.");
            refusal = null;
            try { scope.Owner.RequireOpen(); } catch (Exception error) { refusal = error; }
            Check(refusal is IOException, "A closed no-process-memory shortcut must remain unavailable, not measured zero.");
        }

        using (var caller = new CancellationTokenSource())
        await using (var scope = new LifetimeCase(cleanup))
        {
            caller.Cancel(); var invoked = false; Exception? failure = null;
            try { scope.Owner.RunAsync(_ => { invoked = true; return Task.FromResult(ManagedResult()); }, caller.Token); }
            catch (Exception error) { failure = error; }
            Check(failure is OperationCanceledException cancelled && cancelled.CancellationToken == caller.Token && !invoked,
                "A pre-cancelled caller must preserve its token without dispatching or registering a child.");
            var first = new IOException("fixture-before-task");
            var failed = scope.Track(scope.Owner.RunAsync(_ => throw first, CancellationToken.None));
            Check(ReferenceEquals(await scope.FailureAsync(failed), first), "A factory failure before task publication must preserve its original failure.");
            Check(await scope.FailureAsync(scope.Owner.CloseAndDrainAsync()) is null, "A no-child factory failure must not strand shutdown.");
        }

        // Deliberately pause the synchronous factory BEFORE it can publish an operation task.
        // This is a managed ordering control, not a simulated native exit or GPU observation.
        using (var publish = new ManualResetEventSlim())
        await using (var scope = new LifetimeCase(cleanup))
        {
            var entered = Signal(); var starts = 0;
            var query = scope.Track(Task.Run(() => scope.Owner.RunAsync(token =>
            {
                entered.TrySetResult(); publish.Wait(); token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref starts); return Task.FromResult(ManagedResult());
            }, CancellationToken.None)));
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var close = scope.Owner.CloseAndDrainAsync();
                Check(!close.IsCompleted, "A registered but unpublished task must stay in the final drain.");
                publish.Set();
                Check(await scope.FailureAsync(query) is OperationCanceledException && starts == 0,
                    "Shutdown between admission and task publication must not permit a late child start.");
                Check(await scope.FailureAsync(close) is null, "The unpublished reservation must retire after its actual outcome.");
            }
            finally { publish.Set(); }
        }

        await using (var scope = new LifetimeCase(cleanup))
        {
            var one = new TaskCompletionSource<HardwareProbe.OwnedQueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var two = new TaskCompletionSource<HardwareProbe.OwnedQueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = scope.Track(scope.Owner.RunAsync(_ => one.Task, CancellationToken.None));
            var second = scope.Track(scope.Owner.RunAsync(_ => two.Task, CancellationToken.None));
            try
            {
                var close = scope.Owner.CloseAndDrainAsync();
                using var hostBudget = new CancellationTokenSource(); hostBudget.Cancel();
                var waiter = close.WaitAsync(hostBudget.Token);
                Check(await scope.FailureAsync(waiter) is OperationCanceledException && !close.IsCompleted,
                    "A cancelled host-budget waiter cannot detach or complete the retained owner drain.");
                one.SetResult(ManagedResult()); await scope.AwaitAsync(first);
                Check(!close.IsCompleted, "Settling one of two admitted queries cannot finish shutdown.");
                two.SetResult(ManagedResult()); await scope.AwaitAsync(second);
                Check(await scope.FailureAsync(close) is null && ReferenceEquals(close, scope.Owner.CloseAndDrainAsync()),
                    "Both actual tasks must settle before the shared close completes.");
            }
            finally { one.TrySetResult(ManagedResult()); two.TrySetResult(ManagedResult()); }
        }

        await using (var scope = new LifetimeCase(cleanup))
        {
            var go = Signal(); var finish = new TaskCompletionSource<HardwareProbe.OwnedQueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var invocations = 0;
            var admissions = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
            {
                await go.Task;
                try
                {
                    var task = scope.Owner.RunAsync(_ => { Interlocked.Increment(ref invocations); return finish.Task; }, CancellationToken.None);
                    return (Task: (Task<HardwareProbe.OwnedQueryResult>?)task, Refused: false);
                }
                catch (IOException) { return (Task: (Task<HardwareProbe.OwnedQueryResult>?)null, Refused: true); }
            })).ToArray();
            var stop = Task.Run(async () => { await go.Task; await scope.Owner.CloseAndDrainAsync(); });
            try
            {
                go.SetResult(); var admitted = await Task.WhenAll(admissions);
                foreach (var row in admitted) if (row.Task is not null) scope.Track(row.Task);
                Check(admitted.Count(row => row.Task is not null) + admitted.Count(row => row.Refused) == 8 &&
                    invocations == admitted.Count(row => row.Task is not null), "Concurrent admission/close must neither lose nor dispatch a refused reservation.");
                finish.SetResult(ManagedResult());
                foreach (var row in admitted) if (row.Task is not null) await scope.AwaitAsync(row.Task);
                Check(await scope.FailureAsync(stop) is null, "Concurrent admitted tasks must all retire before final shutdown.");
            }
            finally
            {
                go.TrySetResult(); finish.TrySetResult(ManagedResult());
                foreach (var row in await Task.WhenAll(admissions)) if (row.Task is not null) scope.Track(row.Task);
                var failure = await scope.FailureAsync(stop); if (failure is not null) cleanup.Add(failure);
            }
        }

        foreach (var fault in new[] { false, true })
        {
            using var reader = new GatedTerminalReader(fault);
            await using var scope = new LifetimeCase(cleanup);
            var query = scope.Track(scope.Owner.RunAsync(async _ =>
                new HardwareProbe.OwnedQueryResult(0, await HardwareProbe.DrainOwnedProbeAsync(reader), new("", true, false, null)), CancellationToken.None));
            try
            {
                await reader.Entered.Task;
                var close = scope.Owner.CloseAndDrainAsync();
                Check(!close.IsCompleted, "A still-running uncancelled reader task must retain the owner.");
                reader.Finish.TrySetResult(); var result = await scope.AwaitAsync(query);
                Check(fault ? !result.Output.EndOfStream && result.Output.Failure is IOException :
                    result.Output.EndOfStream && result.Output.Failure is null, "Terminal reader faults must remain distinct from actual zero-read EOF.");
                Check(await scope.FailureAsync(close) is null, "Terminal failed optional-query tasks can retire without inventing EOF.");
            }
            finally { reader.Finish.TrySetResult(); }
        }

        // The real typed wrapper is reused: it must finish same-original exit/drains and
        // attempt Process.Dispose before its task can leave the lifetime registry.
        foreach (var delayedMode in new[] { "linger", "missing" })
        {
            using var releaseDispose = new ManualResetEventSlim();
            await using var scope = new LifetimeCase(cleanup);
            var root = childRoot(); var enteredDispose = Signal();
            var process = new ObservedDisposalProcess { BeforeDispose = () => { enteredDispose.TrySetResult(); releaseDispose.Wait(); } };
            NewChild(delayedMode == "missing" ? "normal" : "linger", root, process);
            if (delayedMode == "missing") process.StartInfo.FileName = Path.Combine(root, "absent-delayed-owned-query.exe");
            try
            {
                // Even an error before the first incomplete await can synchronously enter Dispose.
                // Dispatch outside this caller, with the gate-releasing finally already in scope.
                var query = scope.Track(Task.Run(() => scope.Owner.RunAsync(token => HardwareProbe.ExecuteAndDisposeOwnedQueryAsync(
                    process, TimeSpan.FromSeconds(20), token, CancellationToken.None), CancellationToken.None)));
                if (delayedMode == "linger") await WaitReadyAsync(root, query);
                else await enteredDispose.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var close = scope.Owner.CloseAndDrainAsync();
                await enteredDispose.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (delayedMode == "linger")
                    Check(process.ExitedAtDispose == true && process.BothEofAtDispose == true && !query.IsCompleted && !close.IsCompleted,
                        "Even actual exit and both EOF cannot retire a query while its own disposal task remains pending.");
                else
                    Check(process.UnassociatedAtDispose && !File.Exists(Path.Combine(root, "ready")) && !query.IsCompleted && !close.IsCompleted,
                        "A no-child start failure must reach this caller's try/finally while its disposal and drain remain held.");
                releaseDispose.Set();
                if (delayedMode == "linger")
                    Check(await scope.FailureAsync(query) is OperationCanceledException && process.DisposeReturned,
                        "Host-stop cancellation must settle and dispose only its original harmless child.");
                else
                    Check(await scope.FailureAsync(query) is System.ComponentModel.Win32Exception && process.DisposeReturned,
                        "Releasing the no-child disposal gate must retain the original start failure and terminate its task.");
                Check(await scope.FailureAsync(close) is null, "Final owner completion must follow the original wrapper task terminal.");
            }
            finally { releaseDispose.Set(); }
        }

        foreach (var mode in new[] { "normal", "nonzero", "flood", "missing", "race" })
        {
            await using var scope = new LifetimeCase(cleanup);
            var root = childRoot(); var process = new ObservedDisposalProcess();
            NewChild(mode == "missing" ? "normal" : mode, root, process);
            if (mode == "missing") process.StartInfo.FileName = Path.Combine(root, "absent-owned-query.exe");
            var query = scope.Track(scope.Owner.RunAsync(token => HardwareProbe.ExecuteAndDisposeOwnedQueryAsync(
                process, TimeSpan.FromSeconds(20), token, CancellationToken.None), CancellationToken.None));
            if (mode == "race") { await WaitReadyAsync(root, query); _ = scope.Owner.CloseAndDrainAsync(); }
            var failure = await scope.FailureAsync(query);
            Check(process.DisposeReturned && (mode == "missing" ? process.UnassociatedAtDispose :
                process.ExitedAtDispose == true && process.BothEofAtDispose == true), "Normal, failed-start, nonzero and overflow wrappers must complete their original disposal attempt.");
            if (mode is "normal" or "nonzero")
                Check(failure is null && (await scope.AwaitAsync(query)).ExitCode == (mode == "normal" ? 0 : 23),
                    "A settled nonzero result is distinct from successful measurement, without stranding its lifetime.");
            else if (mode == "race") Check(failure is null or OperationCanceledException,
                "Host stop racing a natural child exit must remain settled, regardless of which terminal outcome wins.");
            else Check(failure is not null && !File.Exists(Path.Combine(root, "ready")) == (mode == "missing"),
                "Failed start or bounded-output refusal must not become a usable capture.");
            Check(await scope.FailureAsync(scope.Owner.CloseAndDrainAsync()) is null, "Terminal optional-query failures must not strand the host barrier.");
        }

        using (var caller = new CancellationTokenSource())
        await using (var scope = new LifetimeCase(cleanup))
        {
            var root = childRoot(); var disposeFailure = new IOException("fixture-owned-disposal");
            var process = new ObservedDisposalProcess { FailureAfterDispose = disposeFailure };
            NewChild("linger", root, process);
            var query = scope.Track(scope.Owner.RunAsync(token => HardwareProbe.ExecuteAndDisposeOwnedQueryAsync(
                process, TimeSpan.FromSeconds(20), token, caller.Token), caller.Token));
            await WaitReadyAsync(root, query); caller.Cancel();
            var failure = await scope.FailureAsync(query);
            Check(failure is OperationCanceledException cancelled && cancelled.CancellationToken == caller.Token &&
                ContainsFailure(failure, disposeFailure) && process.ExitedAtDispose == true && process.BothEofAtDispose == true,
                "The original caller token must remain outermost with the owned-disposal failure retained after settlement.");
            Check(await scope.FailureAsync(scope.Owner.CloseAndDrainAsync()) is null, "An observed query cleanup error remains unavailable without a live helper.");
        }

        await using (var scope = new LifetimeCase(cleanup))
        {
            var finish = Signal(); var callbackEntered = Signal(); var callbackFailure = new IOException("fixture-shutdown-callback");
            var query = scope.Track(scope.Owner.RunAsync(async token =>
            {
                using var registration = token.Register(() => { callbackEntered.TrySetResult(); throw callbackFailure; });
                await finish.Task; return ManagedResult();
            }, CancellationToken.None));
            try
            {
                var close = scope.Owner.CloseAndDrainAsync();
                await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(!close.IsCompleted, "A cancellation callback failure cannot bypass actual query settlement.");
                finish.SetResult(); await scope.AwaitAsync(query);
                var failure = await scope.FailureAsync(close);
                Check(failure is AggregateException && ContainsFailure(failure, callbackFailure),
                    "Shutdown callback failures must be retained for the final noncancelled owner await.");
            }
            finally { finish.TrySetResult(); }
        }
        return checks;
    }

    private static bool ContainsFailure(Exception? error, Exception expected) => ReferenceEquals(error, expected) ||
        error is AggregateException aggregate && aggregate.InnerExceptions.Any(value => ContainsFailure(value, expected)) ||
        error?.InnerException is { } inner && ContainsFailure(inner, expected);

    private sealed class LifetimeCase(List<Exception> cleanup) : IAsyncDisposable
    {
        internal readonly HardwareProbe.OwnedQueryLifetime Owner = new();
        private readonly HashSet<Task> tasks = [];
        private readonly HashSet<Task> observed = [];
        internal Task<T> Track<T>(Task<T> task) { tasks.Add(task); return task; }
        internal async Task<T> AwaitAsync<T>(Task<T> task)
        { try { return await task; } finally { observed.Add(task); } }
        internal async Task<Exception?> FailureAsync(Task task)
        {
            try { await task; return null; } catch (Exception error) { return error; }
            finally { observed.Add(task); }
        }
        public async ValueTask DisposeAsync()
        {
            var close = Owner.CloseAndDrainAsync(); tasks.Add(close);
            foreach (var task in tasks)
            {
                try { await task; }
                catch (Exception error) { if (!observed.Contains(task)) cleanup.Add(error); }
            }
        }
    }

    private sealed class GatedTerminalReader(bool fault) : TextReader
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(); await Finish.Task;
            if (fault) throw new IOException("fixture-terminal-reader");
            return 0;
        }
    }

    private sealed class ObservedDisposalProcess : Process
    {
        internal Action? BeforeDispose;
        internal Exception? FailureAfterDispose;
        internal bool? ExitedAtDispose, BothEofAtDispose;
        internal bool UnassociatedAtDispose, DisposeReturned;
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    _ = Id; ExitedAtDispose = HasExited;
                    if (ExitedAtDispose == true) BothEofAtDispose = StandardOutput.Read() == -1 && StandardError.Read() == -1;
                }
                catch (InvalidOperationException) { UnassociatedAtDispose = true; }
                BeforeDispose?.Invoke();
            }
            base.Dispose(disposing); DisposeReturned = true;
            if (disposing && FailureAfterDispose is { } failure) throw failure;
        }
    }

    private static async Task WaitReadyAsync(string root, Task operation)
    {
        var until = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(root, "ready")))
        {
            if (operation.IsCompleted) { await operation; throw new InvalidOperationException("Child completed before readiness."); }
            if (until.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Owned child did not publish readiness.");
            await Task.Delay(10);
        }
    }

    private static async Task<bool> AtEofAsync(StreamReader reader) =>
        await reader.ReadAsync(new char[1].AsMemory(), CancellationToken.None) == 0;

    private static string NewTestRoot(string parent)
    {
        RequirePlainDirectory(parent);
        var root = Path.Combine(parent, "gpu-probe-" + Guid.NewGuid().ToString("N"));
        if (root.Length > 190 || Directory.Exists(root) || File.Exists(root))
            throw new ArgumentException("An absent bounded fixture root is required.");
        Directory.CreateDirectory(root);
        return root;
    }

    private static bool GuidLeaf(string leaf, string prefix) =>
        leaf.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(leaf[prefix.Length..], "N", out _);

    private static void RequirePlainDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFullPath(path), path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("An absolute canonical fixture directory is required.");
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Fixture directories must be ordinary, non-linked directories.");
        }
    }

    private sealed class CountingReader(string value) : StringReader(value)
    {
        internal int CharactersRead { get; private set; }
        internal int EofReads { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            var count = Read(buffer.Span); CharactersRead += count;
            if (count == 0) EofReads++;
            return ValueTask.FromResult(count);
        }
    }

    private sealed class FaultingReader : TextReader
    {
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("fixture-reader-fault"));
    }
}
