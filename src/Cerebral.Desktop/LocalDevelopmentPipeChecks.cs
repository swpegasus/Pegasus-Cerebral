using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using Cerebral.Client;
using Cerebral.Core;

namespace Cerebral.Desktop;

/// <summary>Opt-in real local Worker lifecycle acceptance, isolated from installed state and models.</summary>
public static class LocalDevelopmentPipeChecks
{
    private const string NativeExitPipePrefix = "Pegasus.Cerebral.Test.WorkerExit.";
    private const string NativeExitRootPrefix = "cerebral-native-worker-exit-";

    /// <summary>Fixed harmless self-host entry. Installed-user-style argv tests the real
    /// native identity matcher; it does not enroll, host a Worker or open a product pipe.</summary>
    public static async Task<int> RunNativeExitOwnedChildAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 7 || args[0] != "--installed-user-pipe" ||
            args[1] != "--data" || args[3] != "--pipe-name" || args[5] != "--pipe-instance") return 2;
        var endpoint = new LocalWorkerEndpoint(args[4], args[6]); endpoint.Validate();
        if (endpoint.PipeName != NativeExitPipePrefix + endpoint.InstanceId) return 2;
        RequireNativeFixtureDirectory(args[2]);
        var data = new DirectoryInfo(args[2]);
        if (data.Parent is null || !data.Parent.Name.StartsWith(NativeExitRootPrefix, StringComparison.Ordinal) ||
            data.Name is not ("neighbor" or "normal" or "failed" or "forced" or "replacement")) return 2;
        Console.WriteLine("READY"); Console.Out.Flush();
        return (await Console.In.ReadLineAsync().ConfigureAwait(false)) switch
        {
            "exit" => 0,
            "fail" => 7,
            _ => 2
        };
    }

    /// <summary>Actual native handle/exit effects on original harmless test-apphost children;
    /// grace RPC is deliberately synthetic. No public installed capture bypass or enrollment.</summary>
    public static async Task<int> VerifyOwnedNativeExitAsync(string parent)
    {
        InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
        RequireNativeFixtureDirectory(parent);
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The fixed test apphost is unavailable.");
        if (!Path.GetFileName(executable).Equals("Cerebral.Desktop.Tests.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Native exit controls require the fixed Desktop.Tests apphost, not a dotnet or arbitrary host.");
        var canonicalParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var root = Path.Combine(canonicalParent, NativeExitRootPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        var failures = new List<Exception>();
        void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException("Owned native Worker-exit control failed: " + label);
            checks++;
        }
        var neighbor = ExitFixtureChild.Start(executable, Path.Combine(root, "neighbor"));
        try
        {
            await neighbor.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            await WithExitFixtureAsync(ExitFixtureChild.Start(executable, Path.Combine(root, "normal")), async child =>
            {
                await child.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                var record = child.WriteDiscovery();
                using var observation = NativeWorkerTermination.CaptureForGracefulStop(record);
                observation.RequireOriginal();
                Check(observation.ObserveExit() is null, "query-only original tuple retained live without an argv admission claim");
                var forceDenied = false;
                try { _ = observation.ForceAndObserve(); }
                catch (UnauthorizedAccessException) { forceDenied = true; }
                Check(forceDenied && !child.Process.HasExited, "query-only capability refuses force before effect");
                using var session = new LocalWorkerExitSession(new(1, child.Owner, null), record, async _ =>
                { await child.SendAsync("exit").ConfigureAwait(false); return true; });
                Check(session.InstallationId is null, "unobserved H is unknown");
                Check(await session.RequestGracefulAsync(CancellationToken.None).ConfigureAwait(false), "synthetic ACK plus actual original zero exit is clean");
                await child.SettleAsync().ConfigureAwait(false);
                Check(observation.ObserveExit() == 0, "same query-only original handle observes actual zero exit");
                Check(session.GracefulAcknowledged && session.ExitObserved && session.ObservedExitCode == 0 && !session.ForceAttempted,
                    "same retained original exit facts");
                Check(LocalWorkerDiscovery.Read(child.Owner.DataDirectory) is null, "only confirmed clean fixture discovery removed");
                Check(child.OutputEof && child.ErrorEof && !child.Overflow, "clean original both actual reader EOFs");
            }).ConfigureAwait(false);
            await WithExitFixtureAsync(ExitFixtureChild.Start(executable, Path.Combine(root, "failed")), async child =>
            {
                await child.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                var record = child.WriteDiscovery();
                using var observation = NativeWorkerTermination.CaptureForGracefulStop(record);
                Check(observation.ObserveExit() is null, "query-only failed-control original starts live");
                using var session = new LocalWorkerExitSession(new(1, child.Owner, null), record, async _ =>
                { await child.SendAsync("fail").ConfigureAwait(false); return true; });
                Check(!await session.RequestGracefulAsync(CancellationToken.None).ConfigureAwait(false), "nonzero original is not clean despite synthetic ACK");
                await child.SettleAsync().ConfigureAwait(false);
                Check(observation.ObserveExit() == 7, "same query-only original handle observes nonzero without clean inference");
                Check(session.ExitObserved && session.ObservedExitCode == 7, "actual original failure exit retained");
                Check(LocalWorkerDiscovery.Read(child.Owner.DataDirectory) == record, "failure discovery preserved");
                Check(child.OutputEof && child.ErrorEof && !child.Overflow, "failed original both actual reader EOFs");
            }).ConfigureAwait(false);
            await WithExitFixtureAsync(ExitFixtureChild.Start(executable, Path.Combine(root, "forced")), async child =>
            {
                await child.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                var owner = child.Owner;
                using (var native = NativeWorkerTermination.Capture(owner))
                {
                    native.RequireOriginal();
                    Check(native.ObserveExit() is null, "actual original native identity and complete argv admitted live");
                }
                var otherI = owner.Endpoint.InstanceId == new string('a', 32) ? new string('b', 32) : new string('a', 32);
                foreach (var mismatch in new[]
                {
                    RewriteFixtureOwner(owner, birth: owner.ProcessStartUtcTicks + 1),
                    RewriteFixtureOwner(owner, pid: neighbor.Owner.ProcessId, birth: neighbor.Owner.ProcessStartUtcTicks),
                    RewriteFixtureOwner(owner, image: Path.Combine(Path.GetDirectoryName(executable)!, "OtherWorker.exe")),
                    RewriteFixtureOwner(owner, sid: "S-1-5-18"),
                    RewriteFixtureOwner(owner, endpoint: owner.Endpoint with { InstanceId = otherI }),
                    RewriteFixtureOwner(owner, data: Path.Combine(root, "not-the-original-data"))
                })
                {
                    var refused = false;
                    try { using var invalid = NativeWorkerTermination.Capture(mismatch); }
                    catch (UnauthorizedAccessException) { refused = true; }
                    Check(refused, "native tuple/argv mismatch refused before effect");
                    Check(!child.Process.HasExited && !neighbor.Process.HasExited, "mismatch leaves both original children alive");
                }
                var record = child.WriteDiscovery();
                var graceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseGrace = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var session = new LocalWorkerExitSession(new(1, owner, null), record, _ =>
                { graceEntered.TrySetResult(); return releaseGrace.Task; });
                Task<bool>? grace = null;
                var bodyFailures = new List<Exception>();
                try
                {
                    grace = session.RequestGracefulAsync(CancellationToken.None);
                    await graceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    Check(!grace.IsCompleted, "same session grace really awaits injected RPC completion");
                    using var cancelledUiWait = new CancellationTokenSource(); cancelledUiWait.Cancel();
                    var waiterCancelled = false;
                    try { _ = await grace.WaitAsync(cancelledUiWait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancelledUiWait.IsCancellationRequested) { waiterCancelled = true; }
                    // UI cancellation is deliberately NOT the native force operation token.
                    var force = session.ForceAsync(CancellationToken.None);
                    Check(await force.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false), "same retained original native force exit observed");
                    Check(waiterCancelled && !grace.IsCompleted,
                        "force completes independently of cancelled UI wait and pending same-session grace");
                    await child.SettleAsync().ConfigureAwait(false);
                    Check(session.ForceAttempted && session.ExitObserved && session.ObservedExitCode == 1 && child.Process.ExitCode == 1,
                        "actual original forced exit is dirty and nonzero");
                    Check(!session.GracefulAcknowledged && LocalWorkerDiscovery.Read(owner.DataDirectory) == record,
                        "force never fabricates ACK/clean discovery");
                    Check(!neighbor.Process.HasExited, "unrelated original neighbor survives native force");
                    var repeatRefused = false;
                    try { _ = await session.ForceAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (InvalidOperationException) { repeatRefused = true; }
                    Check(repeatRefused, "one force attempt only");
                    var repeatedGraceRefused = false;
                    try { _ = await session.RequestGracefulAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (InvalidOperationException) { repeatedGraceRefused = true; }
                    Check(repeatedGraceRefused, "one graceful attempt only");
                    Check(child.OutputEof && child.ErrorEof && !child.Overflow, "forced original both actual reader EOFs");
                    await WithExitFixtureAsync(ExitFixtureChild.Start(executable, Path.Combine(root, "replacement")), async replacement =>
                    {
                        await replacement.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                        var replacementRefused = false;
                        try
                        {
                            using var invalid = NativeWorkerTermination.Capture(RewriteFixtureOwner(owner,
                                pid: replacement.Owner.ProcessId, birth: replacement.Owner.ProcessStartUtcTicks));
                        }
                        catch (UnauthorizedAccessException) { replacementRefused = true; }
                        Check(replacementRefused, "new replacement PID/birth cannot adopt the original data/instance/argv");
                        Check(!replacement.Process.HasExited && !neighbor.Process.HasExited,
                            "replacement refusal preserves both unrelated live originals");
                        var originalOnly = false;
                        try { _ = await session.ForceAsync(CancellationToken.None).ConfigureAwait(false); }
                        catch (InvalidOperationException) { originalOnly = true; }
                        Check(originalOnly && !replacement.Process.HasExited, "old one-attempt session never retargets replacement");
                    }).ConfigureAwait(false);
                }
                catch (Exception error) { bodyFailures.Add(error); }
                finally
                {
                    releaseGrace.TrySetResult(false); // Settle ONLY this synthetic RPC task, never real work.
                    if (grace is not null)
                    {
                        try { Check(!await grace.ConfigureAwait(false), "synthetic refused grace remains nonclean after force"); }
                        catch (Exception error) { bodyFailures.Add(error); }
                    }
                }
                if (bodyFailures.Count != 0) throw new AggregateException("Owned native force controls failed.", bodyFailures);
            }).ConfigureAwait(false);
            Check(!neighbor.Process.HasExited, "neighbor remains alive after all target generations settle");
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            try { await neighbor.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
            try
            {
                RequireNativeFixtureDirectory(root);
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(root)), canonicalParent, StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(root).StartsWith(NativeExitRootPrefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("Refusing cleanup outside this exact owned native-exit fixture root.");
                // Every exact child scope has observed exit and terminal drains before this deletion.
                Directory.Delete(root, recursive: true);
            }
            catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count != 0) throw new AggregateException("Owned native exit qualification failed.", failures);
        return checks;
    }

    private static LocalWorkerExpectedOwner RewriteFixtureOwner(LocalWorkerExpectedOwner owner,
        int? pid = null, long? birth = null, string? image = null, string? sid = null,
        LocalWorkerEndpoint? endpoint = null, string? data = null)
    {
        var actualEndpoint = endpoint ?? owner.Endpoint;
        var actualData = data ?? owner.DataDirectory;
        var actualImage = image ?? owner.Executable;
        return new(actualEndpoint, pid ?? owner.ProcessId, birth ?? owner.ProcessStartUtcTicks,
            actualImage, sid ?? owner.AccountSid, owner.SessionId, actualData,
            [actualImage, "--installed-user-pipe", "--data", actualData,
                "--pipe-name", actualEndpoint.PipeName, "--pipe-instance", actualEndpoint.InstanceId]);
    }

    private static async Task WithExitFixtureAsync(ExitFixtureChild child, Func<ExitFixtureChild, Task> body)
    {
        Exception? failure = null;
        try { await body(child).ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        try { await child.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private static void RequireNativeFixtureDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new ArgumentException("An existing absolute owned fixture directory is required.");
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Owned native exit fixture directories cannot be linked.");
    }

    private sealed class ExitFixtureChild : IAsyncDisposable
    {
        internal Process Process { get; }
        internal LocalWorkerExpectedOwner Owner { get; }
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task output, error;
        private int disposed;
        internal bool OutputEof { get; private set; }
        internal bool ErrorEof { get; private set; }
        internal bool Overflow { get; private set; }
        private ExitFixtureChild(Process process, LocalWorkerExpectedOwner owner)
        {
            Process = process; Owner = owner;
            output = DrainAsync(process.StandardOutput, true);
            error = DrainAsync(process.StandardError, false);
        }
        internal static ExitFixtureChild Start(string executable, string data)
        {
            Directory.CreateDirectory(data); RequireNativeFixtureDirectory(data);
            var endpoint = new LocalWorkerEndpoint("", Guid.NewGuid().ToString("N"));
            endpoint = endpoint with { PipeName = NativeExitPipePrefix + endpoint.InstanceId };
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = data,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "--installed-user-pipe", "--data", data,
                "--pipe-name", endpoint.PipeName, "--pipe-instance", endpoint.InstanceId }) start.ArgumentList.Add(arg);
            var process = new Process { StartInfo = start };
            try
            {
                if (!process.Start()) throw new IOException("Owned fixture apphost did not start.");
                // This is the ORIGINAL process returned by Start, not a PID discovery lookup.
                _ = process.SafeHandle;
                using var identity = WindowsIdentity.GetCurrent();
                var owner = new LocalWorkerExpectedOwner(endpoint, process.Id, process.StartTime.ToUniversalTime().Ticks,
                    executable, identity.User?.Value ?? throw new UnauthorizedAccessException("No fixture user SID."),
                    process.SessionId, data, [executable, .. start.ArgumentList]);
                return new(process, owner);
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); process.WaitForExit(); }
                catch (InvalidOperationException) { } // No associated child when Start was refused.
                process.Dispose(); throw;
            }
        }
        internal LocalWorkerDiscoveryRecord WriteDiscovery()
        {
            var record = new LocalWorkerDiscoveryRecord(1, LocalWorkerProtocol.Product, Owner.Endpoint,
                Owner.DataDirectory, Owner.Executable, Owner.ProcessId, Owner.ProcessStartUtcTicks);
            LocalWorkerDiscovery.Write(record); return record;
        }
        private async Task DrainAsync(StreamReader reader, bool stdout)
        {
            var buffer = new char[512]; var line = new System.Text.StringBuilder(); var total = 0L;
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (count == 0) { if (stdout) OutputEof = true; else ErrorEof = true; return; }
                total += count; if (total > 65536) Overflow = true;
                if (!stdout) continue;
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] == '\n')
                    {
                        if (line.ToString().TrimEnd('\r') == "READY") Ready.TrySetResult();
                        line.Clear();
                    }
                    else if (line.Length < 128) line.Append(buffer[i]);
                }
            }
        }
        internal async Task SendAsync(string command)
        { await Process.StandardInput.WriteLineAsync(command).ConfigureAwait(false); await Process.StandardInput.FlushAsync().ConfigureAwait(false); }
        internal async Task SettleAsync()
        {
            await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            var failures = new List<Exception>();
            try
            {
                if (!Process.HasExited)
                {
                    try { await SendAsync("exit").ConfigureAwait(false); }
                    catch (IOException error) { failures.Add(error); }
                    try { await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                    catch (TimeoutException) { if (!Process.HasExited) Process.Kill(entireProcessTree: false); }
                }
                await Process.WaitForExitAsync().ConfigureAwait(false);
                try { await Task.WhenAll(output, error).ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
            }
            finally { Process.Dispose(); }
            if (failures.Count != 0) throw new AggregateException("Owned native fixture cleanup failed.", failures);
        }
    }

    /// <summary>Pure owner/selection/clean-exit controls. No enrollment, filesystem or process reads.</summary>
    public static int VerifyExitTargetGuards()
    {
        var checks = 0;
        void Check(bool value)
        {
            if (!value) throw new InvalidOperationException("Selected Worker exit guard control failed.");
            checks++;
        }
        void Reject(Action action)
        {
            var refused = false;
            try { action(); }
            catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException) { refused = true; }
            Check(refused);
        }
        var data = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cerebral-exit-owner-control"));
        var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Cerebral.Worker.exe"));
        var endpoint = new LocalWorkerEndpoint("Pegasus.Cerebral.User.ExitControl", "11111111111111111111111111111111");
        LocalWorkerExpectedOwner Owner(int pid = 1234, long birth = 638000000000000000,
            LocalWorkerEndpoint? selectedEndpoint = null, string? selectedData = null,
            string? selectedImage = null, string sid = "S-1-5-21-1-2-3-1001", int session = 1)
        {
            var selected = selectedEndpoint ?? endpoint;
            var directory = selectedData ?? data;
            var image = selectedImage ?? executable;
            return new(selected, pid, birth, image, sid, session, directory,
                [image, "--installed-user-pipe", "--data", directory,
                    "--pipe-name", selected.PipeName, "--pipe-instance", selected.InstanceId]);
        }
        var original = Owner();
        LocalDevelopment.RequireSameSelectedOwner(original, Owner()); Check(true);
        foreach (var changed in new[]
        {
            Owner(pid: 1235), Owner(birth: original.ProcessStartUtcTicks + 1),
            Owner(selectedEndpoint: endpoint with { InstanceId = "22222222222222222222222222222222" }),
            Owner(selectedEndpoint: endpoint with { PipeName = endpoint.PipeName + ".Other" }),
            Owner(selectedData: Path.Combine(data, "other")),
            Owner(selectedImage: Path.Combine(Path.GetDirectoryName(executable)!, "OtherWorker.exe")),
            Owner(sid: "S-1-5-21-1-2-3-1002"), Owner(session: 2)
        }) Reject(() => LocalDevelopment.RequireSameSelectedOwner(original, changed));
        var extraArgv = original.NativeArgv.Concat(new[] { "--no-dev-mode" }).ToArray();
        Reject(() => LocalDevelopment.RequireSameSelectedOwner(original,
            new(original.Endpoint, original.ProcessId, original.ProcessStartUtcTicks, original.Executable,
                original.AccountSid, original.SessionId, original.DataDirectory, extraArgv)));
        var host = new HostInfo(LocalWorkerProtocol.Product, "0.0.0", LocalWorkerProtocol.Version,
            "owned-control", "X64", "Windows", false, data, true, "33333333333333333333333333333333");
        var known = new SelectedLocalWorkerExitTarget(1, original, host) { Responsive = true };
        var same = SelectedLocalWorkerExitTarget.ForClient(Owner(), known);
        Check(same.Owner.ProcessId == original.ProcessId && same.Host == host && !same.Responsive);
        var replacement = SelectedLocalWorkerExitTarget.ForClient(Owner(pid: 1235), known);
        Check(replacement.Host is null && !replacement.Responsive);
        Check(SelectedLocalWorkerExitTarget.ForClient(original, null).Host is null);
        LocalDevelopment.RequireCleanWorkerExit(0); Check(true);
        Reject(() => LocalDevelopment.RequireCleanWorkerExit(1));
        Reject(() => LocalDevelopment.RequireCleanWorkerExit(-1));
        return checks;
    }

    public static async Task<int> VerifyAsync(string? workerExecutable = null, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Local pipe lifecycle checks require Windows.");
        var executable = workerExecutable ?? ManagementProcess.WorkerPath;
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FileNotFoundException("Build the Worker executable before running local pipe lifecycle checks.", executable);
        var scratch = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cerebral-pipe-lifecycle-check-" + Guid.NewGuid().ToString("N")));
        var data = Path.Combine(scratch, "data");
        var plugins = Path.Combine(scratch, "empty-service-plugins");
        Directory.CreateDirectory(plugins);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        LocalWorkerDiscoveryRecord? owned = null;
        var checks = VerifyExitTargetGuards();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("FAIL: " + description);
            checks++; Console.WriteLine("PASS: " + description);
        }
        async Task Rejected(Func<Task> action, string description)
        {
            var rejected = false;
            try { await action().ConfigureAwait(false); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or InvalidDataException or OperationCanceledException or TimeoutException) { rejected = true; }
            Check(rejected, description);
        }
        try
        {
            Check(await LocalDevelopment.DiscoverPipeAsync(deadline.Token, data).ConfigureAwait(false) is null,
                "missing local discovery performs no Worker launch");
            var first = await LocalDevelopment.StartPipeForDiagnosticsAsync(executable, data, plugins, deadline.Token).ConfigureAwait(false);
            owned = LocalWorkerDiscovery.Read(data) ?? throw new InvalidOperationException("Startup returned without durable discovery.");
            first.ToPreferences().ValidateHost(first.Host);
            Check(first.Host.LocalRun && first.DataDirectory == data && owned.Endpoint == first.Endpoint && owned.ProcessId > 0,
                "actual hidden Worker startup records exact pipe, process and data ownership");
            var discovered = await LocalDevelopment.DiscoverPipeAsync(deadline.Token, data).ConfigureAwait(false);
            Check(discovered?.Endpoint == first.Endpoint, "discovery returns the verified live generation");
            var repeated = await LocalDevelopment.StartPipeForDiagnosticsAsync(executable, data, plugins, deadline.Token).ConfigureAwait(false);
            Check(repeated.Endpoint == first.Endpoint && LocalWorkerDiscovery.Read(data) == owned,
                "repeated Start reuses the same Worker process and generation");

            using (var firstClient = new CerebralClient(first.Endpoint))
            using (var secondClient = new CerebralClient(first.Endpoint))
            {
                var health = await Task.WhenAll(firstClient.GetAsync<HostInfo>("health", cancellationToken: deadline.Token),
                    secondClient.GetAsync<HostInfo>("health", cancellationToken: deadline.Token)).ConfigureAwait(false);
                Check(firstClient.IsLocalPipe && secondClient.IsLocalPipe && health.All(x => x.LocalRun && x.DataDirectory == data),
                    "two independent CerebralClient instances execute commands through the same local pipe Worker");
                using var eventsLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                eventsLifetime.CancelAfter(TimeSpan.FromSeconds(15));
                var firstEvents = FirstSettingsEventAsync(firstClient, eventsLifetime.Token);
                var secondEvents = FirstSettingsEventAsync(secondClient, eventsLifetime.Token);
                // Public event enumeration intentionally hides the transport acknowledgement. Generate
                // distinct, accepted settings updates until both subscriptions observe one; no command
                // is retried after an unknown result, and all changed state belongs to this fixture.
                for (var update = 0; update < 8 && (!firstEvents.IsCompleted || !secondEvents.IsCompleted); update++)
                {
                    var settings = await firstClient.GetAsync<HostSettings>("settings.get", cancellationToken: eventsLifetime.Token).ConfigureAwait(false);
                    settings.QueueCapacity = 100 + update;
                    _ = await secondClient.GetAsync<HostSettings>("settings.save", settings, cancellationToken: eventsLifetime.Token).ConfigureAwait(false);
                    await Task.WhenAny(Task.WhenAll(firstEvents, secondEvents), Task.Delay(150, eventsLifetime.Token)).ConfigureAwait(false);
                }
                var notifications = await Task.WhenAll(firstEvents, secondEvents).WaitAsync(eventsLifetime.Token).ConfigureAwait(false);
                Check(notifications.All(x => x.Type == "settings.updated" && x.Sequence > 0),
                    "both CerebralClient event streams receive actual Worker settings notifications");
                var observed = await firstClient.GetAsync<HostSettings>("settings.get", cancellationToken: deadline.Token).ConfigureAwait(false);
                Check(observed.QueueCapacity is >= 100 and < 108 && observed.McpServers.Count == 0 && !observed.BackgroundTasksEnabled,
                    "command and event traffic stays in isolated settings without MCP or background jobs");
                var uploadDenied = false;
                try { _ = await firstClient.UploadModelAsync(Path.Combine(scratch, "absent.gguf"), "fixture", cancellationToken: deadline.Token).ConfigureAwait(false); }
                catch (NotSupportedException) { uploadDenied = true; }
                Check(uploadDenied, "pipe model upload rejects explicitly before file access or HTTP fallback");
            }
            discovered = await LocalDevelopment.DiscoverPipeAsync(deadline.Token, data).ConfigureAwait(false);
            Check(discovered?.Endpoint == first.Endpoint && LocalWorkerDiscovery.Read(data) == owned,
                "disposing all command and event clients leaves the independent Worker running");

            await Rejected(() => LocalDevelopment.StopPipeAsync(first.Endpoint with { InstanceId = Guid.NewGuid().ToString("N") }, deadline.Token, data),
                "Stop rejects a different generation without stopping the current Worker").ConfigureAwait(false);
            var foreign = Path.Combine(scratch, "foreign-data"); Directory.CreateDirectory(foreign);
            File.Copy(Path.Combine(data, LocalWorkerDiscovery.FileName), Path.Combine(foreign, LocalWorkerDiscovery.FileName));
            await Rejected(() => LocalDevelopment.StopPipeAsync(first.Endpoint, deadline.Token, foreign),
                "Stop rejects a copied discovery record belonging to another data directory").ConfigureAwait(false);
            try
            {
                LocalWorkerDiscovery.Write(owned with { ProcessId = 0, ProcessStartUtcTicks = 0 });
                await Rejected(async () => { _ = await LocalDevelopment.StartPipeForDiagnosticsAsync(executable, data, plugins, deadline.Token).ConfigureAwait(false); },
                    "uncertain launch intent does not authorize starting a replacement Worker").ConfigureAwait(false);
            }
            finally { LocalWorkerDiscovery.Write(owned); }
            try
            {
                var unavailable = owned with { Endpoint = new("Pegasus.Cerebral.Unavailable." + Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")) };
                LocalWorkerDiscovery.Write(unavailable);
                using var shortProbe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                shortProbe.CancelAfter(TimeSpan.FromSeconds(1));
                await Rejected(async () => { _ = await LocalDevelopment.StartPipeForDiagnosticsAsync(executable, data, plugins, shortProbe.Token).ConfigureAwait(false); },
                    "an unresponsive recorded process is not restarted when connection waiting ends").ConfigureAwait(false);
                Check(LocalWorkerDiscovery.Read(data) == unavailable, "failed connection retains the exact uncertain generation for inspection");
            }
            finally { LocalWorkerDiscovery.Write(owned); }
            discovered = await LocalDevelopment.DiscoverPipeAsync(deadline.Token, data).ConfigureAwait(false);
            Check(discovered?.Endpoint == first.Endpoint, "the original Worker remains usable after rejected ownership and timeout attempts");

            using (var process = LocalWorkerDiscovery.FindProcess(owned) ?? throw new InvalidOperationException("Test Worker disappeared before normal shutdown."))
            {
                // An attached Process does not retain a launch handle automatically. Acquire it while
                // this exact process is alive so its exit status remains queryable after shutdown.
                _ = process.SafeHandle;
                if (process.HasExited || process.Id != owned.ProcessId ||
                    process.StartTime.ToUniversalTime().Ticks != owned.ProcessStartUtcTicks ||
                    !string.Equals(process.MainModule?.FileName, owned.Executable, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The retained Worker process handle no longer matches the test-owned identity.");
                await LocalDevelopment.StopPipeAsync(first.Endpoint, deadline.Token, data).ConfigureAwait(false);
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                Check(process.HasExited && process.ExitCode == 0 && LocalWorkerDiscovery.Read(data) is null,
                    "graceful Stop exits the owned Worker and removes only its current discovery record");
            }
            owned = null;
            Check(await LocalDevelopment.DiscoverPipeAsync(deadline.Token, data).ConfigureAwait(false) is null,
                "discovery confirms stopped state without launching a new process");
            var restarted = await LocalDevelopment.StartPipeForDiagnosticsAsync(executable, data, plugins, deadline.Token).ConfigureAwait(false);
            owned = LocalWorkerDiscovery.Read(data)!;
            Check(restarted.Endpoint.InstanceId != first.Endpoint.InstanceId && restarted.Endpoint.PipeName != first.Endpoint.PipeName,
                "explicit restart allocates a new pipe generation over the same data directory");
            using (var client = new CerebralClient(restarted.Endpoint))
            {
                var settings = await client.GetAsync<HostSettings>("settings.get", cancellationToken: deadline.Token).ConfigureAwait(false);
                Check(settings.QueueCapacity is >= 100 and < 108, "the restarted process retains the previously accepted settings");
            }
            await Rejected(() => LocalDevelopment.StopPipeAsync(first.Endpoint, deadline.Token, data),
                "an old generation cannot stop the restarted Worker").ConfigureAwait(false);
            await LocalDevelopment.StopPipeAsync(restarted.Endpoint, deadline.Token, data).ConfigureAwait(false);
            owned = null;
            Check(LocalWorkerDiscovery.Read(data) is null, "the restarted Worker also completes normal local shutdown");
        }
        catch (Exception error)
        {
            throw new InvalidOperationException("Local pipe lifecycle acceptance failed: " + error.Message + "\n" + await ReadLogTailAsync(data).ConfigureAwait(false), error);
        }
        finally
        {
            // Emergency cleanup is confined to a process whose exact PID/start/executable came from
            // this unique test data directory. Production lifecycle controls never kill processes.
            owned ??= LocalWorkerDiscovery.Read(data);
            if (owned is { ProcessId: > 0 })
            {
                using var process = LocalWorkerDiscovery.FindProcess(owned);
                if (process is not null && !process.HasExited)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try { await LocalDevelopment.StopPipeAsync(owned.Endpoint, cleanup.Token, data).ConfigureAwait(false); }
                    catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    }
                }
            }
            if (!scratch.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(scratch).StartsWith("cerebral-pipe-lifecycle-check-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing cleanup outside the exact lifecycle-check directory.");
            Directory.Delete(scratch, recursive: true);
        }
        Console.WriteLine($"Local pipe lifecycle: {checks} checks passed, including pure selected-owner/clean-exit controls and isolated Worker/client/discovery controls; no installed service, model inference or external tools used.");
        return checks;
    }

    private static async Task<ServiceEvent> FirstSettingsEventAsync(CerebralClient client, CancellationToken token)
    {
        await foreach (var item in client.EventsAsync(token).ConfigureAwait(false))
            if (item.Type == "settings.updated") return item;
        throw new IOException("The Worker event stream ended before an expected notification.");
    }

    private static async Task<string> ReadLogTailAsync(string data)
    {
        var path = Path.Combine(data, "local-worker.log");
        if (!File.Exists(path)) return "No local Worker log was created.";
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            file.Seek(Math.Max(0, file.Length - 8192), SeekOrigin.Begin);
            using var reader = new StreamReader(file);
            var buffer = new char[8192];
            var length = await reader.ReadAsync(buffer).ConfigureAwait(false);
            return "Bounded Worker log:\n" + new string(buffer, 0, length);
        }
        catch (IOException) { return "The local Worker log was unavailable."; }
    }
}
