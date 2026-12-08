using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Client;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Tools;

namespace Cerebral.Worker.Tests;

/// <summary>One real signed-in-owner application channel between the exact Main apphost and
/// this test apphost's production dispatcher/ingress/scheduler. Planning and SQLite are real;
/// backend and Main action selection are controlled. This is not Worker.Program startup,
/// native-plugin/WPF UI, Cortex-provider, installed-system or end-to-end qualification.</summary>
internal static class InitialServiceFeatureChannelChecks
{
    private const string PipePrefix = "cerebral-initial-service-channel-";
    private const string SessionSchema = "cerebral.initial-service-channel-fixture/1";
    private const string ReportSchema = "cerebral.initial-service-channel-owner-report/1";
    private static readonly JsonSerializerOptions Json = new(CerebralJson.Options)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 16
    };

    internal sealed record HostArguments(string SessionRoot, string DataDirectory,
        LocalWorkerEndpoint Endpoint, string EngineDirectory, string PackageDirectory, bool Recovery = false);

    // These are expected public process facts, never a credential or an SDK caller.
    private sealed record ServerData(string PipeName, string InstanceId, int ProcessId,
        long ProcessStartUtcTicks, string Executable, string AccountSid, int SessionId,
        string DataDirectory, string[] NativeArgv);
    private sealed record ScenarioData(string ConversationId, string ProfileId, int ProfileRevision,
        string? ProjectId, int SelectionVersion, PluginFeatureOperationV1 BrowseOperation,
        PluginFeatureOperationV1 ReadOperation);
    private sealed record SessionData(string Schema, string SessionId, string SessionRoot,
        ServerData Server, ScenarioData Scenario, string ReportPath);
    private sealed record OwnerReport(string Schema, string SessionId, int Checks,
        string ConversationId, string FirstRootRunId, string SecondRootRunId, string FirstRequestId,
        string BrowseIntentKey, string BrowseProposalSha256, string ReadIntentKey, string ReadProposalSha256,
        LocalWorkerFeatureDispatchAcknowledgment[] RootAcknowledgments, string CurrentnessNegative, bool Settled);
    internal sealed record CapturedOutput(string Text, bool Truncated);

    internal static async Task<int> RunHostAsync(string[] args)
    {
        HostArguments captured;
        try { captured = Parse(args); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Use the exact task-owned initial SERVICE channel --local-run argument shape; no startup was performed.");
            return 2;
        }
        try
        {
            var checks = await InitialServiceFeatureChecks.RunChannelHostAsync(captured);
            Console.WriteLine($"Initial SERVICE application channel: PASS {checks} (actual Main image/authenticated owner pipe/client+ingress/Planning/runtime/private SQLite; controlled backend and scripted Main actions, no physical UI/provider/model/installed proof).");
            return 0;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // Do not print raw peer payloads, origin tokens or full command arguments.
            Console.Error.WriteLine("Initial SERVICE channel failed; task-owned state and bounded peer output retained. Failure kind: " + error.GetType().Name);
            return 1;
        }
    }

    internal static HostArguments Parse(string[] args, bool recovery = false)
    {
        if (!OperatingSystem.IsWindows()) throw new ArgumentException("The authenticated owner channel requires Windows.");
        string[] flags = ["--local-run", "--data", "--pipe-name", "--pipe-instance", "--engines", "--service-plugins", "--model-admission-closed"];
        if (args.Length != 12 || args[0] != flags[0] || args[1] != flags[1] ||
            args[3] != flags[2] || args[5] != flags[3] || args[7] != flags[4] ||
            args[9] != flags[5] || args[11] != flags[6])
            throw new ArgumentException("The selected host mode has an invalid argument shape.");
        string Exact(string value)
        {
            if (!Path.IsPathFullyQualified(value) || Path.GetFullPath(value) != value ||
                value.StartsWith(@"\\", StringComparison.Ordinal) || value.Length > 2048)
                throw new ArgumentException("An exact local absolute path is required.");
            return value;
        }
        var data = Exact(args[2]); var root = Path.GetDirectoryName(data) ?? throw new ArgumentException();
        if (data != Path.Combine(root, "data") || Exact(args[8]) != Path.Combine(root, "Engines") ||
            Exact(args[10]) != Path.Combine(root, "packages") || !Directory.Exists(root))
            throw new ArgumentException("The fixed data/Engine/package paths must share the explicit session root.");
        ScopedFilePolicy.RejectLinks(root);
        if (Directory.EnumerateFileSystemEntries(root).Any())
            throw new ArgumentException("Use a fresh empty task-owned plain session directory; retained work is never reused.");
        var endpoint = new LocalWorkerEndpoint(args[4], args[6]); endpoint.Validate();
        var prefix = recovery ? CanonicalFeatureRecoveryChannelChecks.PipePrefix : PipePrefix;
        if (!args[4].StartsWith(prefix, StringComparison.Ordinal) ||
            args[4] != prefix + args[6] || !Guid.TryParseExact(args[6], "N", out _))
            throw new ArgumentException("The isolated pipe must have the fixed prefix and exact unique instance suffix.");
        var apphost = Path.Combine(AppContext.BaseDirectory, "Cerebral.Worker.Tests.exe");
        ScopedFilePolicy.RejectLinks(apphost);
        ScopedFilePolicy.RejectLinks(Path.Combine(AppContext.BaseDirectory, "Cerebral.Worker.Tests.dll"));
        if (Environment.ProcessPath is not { } executable ||
            !Path.GetFullPath(executable).Equals(Path.GetFullPath(apphost), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(typeof(InitialServiceFeatureChannelChecks).Assembly.Location).Equals(
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Cerebral.Worker.Tests.dll")), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use the exact staged Worker.Tests apphost, not dotnet or a renamed executable.");
        var native = LocalWorkerNativeArguments.ReadNativeArgv(Environment.ProcessId);
        if (native.Length != 13 || !native.Skip(1).SequenceEqual(args, StringComparer.Ordinal) ||
            !native[0].Equals(executable, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The observed native command line differs from this exact host entry.");
        using var identity = WindowsIdentity.GetCurrent(); using var process = Process.GetCurrentProcess();
        if (identity.IsSystem || identity.User is null || process.SessionId <= 0)
            throw new ArgumentException("The fixture requires the actual signed-in user session.");
        return new(root, data, endpoint, args[8], args[10], recovery);
    }

    internal static async Task<int> RunSessionAsync(HostArguments args, StateStore state, Configuration config,
        EventHub events, WorkerWorkflows host, JobScheduler scheduler, ModelRuntime unusedModels,
        CollaborationService collaboration, TaskWorkflowInterfaceChecks.ControlledMcp transport,
        ServicePluginRuntime plugins, Func<int> modelsCalls, IReadOnlyList<string> backendCalls)
    {
        var checks = 0;
        void Check(bool value, string message)
        { if (!value) throw new InvalidOperationException(message); checks++; }
        Check(plugins.Status.Count == 1 && plugins.Status.Single().Loaded &&
            !ServicePluginRuntime.ReferencesContinuationSdkSurface(typeof(InitialServiceFeatureChannelChecks).Assembly.Location),
            "The actual Planning package is loaded and this test executable retains its old phase-SDK metadata class.");
        var accounting = ModelExecutionAccounting.For(state);
        Check(!accounting.Snapshot().AdmissionOpen && accounting.Snapshot().Entries.Length == 0 &&
            config.Get().MaxConcurrentJobs == 1,
            "Actual model admission starts closed; the normal scheduler has one configured logical foreground slot.");
        var mainImage = Path.Combine(AppContext.BaseDirectory, "Cerebral.Orchestrator.exe");
        foreach (var name in new[] { "Cerebral.Orchestrator.exe", "Cerebral.Orchestrator.dll",
                     "Cerebral.Orchestrator.deps.json", "Cerebral.Orchestrator.runtimeconfig.json" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, name);
            ScopedFilePolicy.RejectLinks(path);
            if (!File.Exists(path)) throw new FileNotFoundException("The exact coherent Main payload must be staged before launch.", path);
        }
        Check(AssemblyName.GetAssemblyName(Path.Combine(AppContext.BaseDirectory, "Cerebral.Orchestrator.dll")).Name ==
            "Cerebral.Orchestrator", "The fixed sibling is the actual compiled Main assembly, not a test executable renamed as Main.");

        var profile = state.Get<AgentProfile>("agent", "initial-service-lead") ?? throw new InvalidDataException();
        PluginFeatureOperationV1 Operation(string operation)
        {
            var descriptor = host.Registry.GetCommand("pegasus.planning:" + operation, 1).Descriptor;
            return new(operation, "pegasus.planning." + operation, 1,
                PluginFeatureContractV1.ComputeSchemaSha256(descriptor.InputSchema),
                PluginFeatureContractV1.ComputeSchemaSha256(descriptor.OutputSchema));
        }
        var scenario = new ScenarioData("initial-service-channel-" + args.Endpoint.InstanceId, profile.Id,
            profile.Revision, "initial-service-project", 1, Operation("browse-plans"), Operation("read-plan"));
        using var identity = WindowsIdentity.GetCurrent(); using var current = Process.GetCurrentProcess();
        var serverFacts = new ServerData(args.Endpoint.PipeName, args.Endpoint.InstanceId, current.Id,
            current.StartTime.ToUniversalTime().Ticks, Environment.ProcessPath!,
            identity.User?.Value ?? throw new UnauthorizedAccessException(), current.SessionId, args.DataDirectory,
            LocalWorkerNativeArguments.ReadNativeArgv(current.Id));
        // This exercises the existing closed native argv validation before creating a listener.
        _ = new LocalWorkerExpectedOwner(args.Endpoint, serverFacts.ProcessId, serverFacts.ProcessStartUtcTicks,
            serverFacts.Executable, serverFacts.AccountSid, serverFacts.SessionId, serverFacts.DataDirectory, serverFacts.NativeArgv);
        var session = new SessionData(SessionSchema, args.Endpoint.InstanceId, args.SessionRoot, serverFacts,
            scenario, Path.Combine(args.SessionRoot, "owner-report.json"));
        var sessionPath = Path.Combine(args.SessionRoot, "owner-session.json");
        var sessionBytes = JsonSerializer.SerializeToUtf8Bytes(session, Json);
        if (sessionBytes.Length > 32 * 1024) throw new InvalidDataException("The closed session data exceeds its bound.");
        // Keep the immutable task-local locator read-only to other handles through the peer's lifetime.
        // It contains no origin LoadToken, credential or execution authority.
        using (var writer = new FileStream(sessionPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await writer.WriteAsync(sessionBytes); await writer.FlushAsync();
        }
        ScopedFilePolicy.RejectLinks(sessionPath);
        using var sessionFile = new FileStream(sessionPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (sessionFile.Length != sessionBytes.Length ||
            !SHA256.HashData(sessionFile).AsSpan().SequenceEqual(SHA256.HashData(sessionBytes)))
            throw new InvalidDataException("The immutable session locator changed before its read lifetime.");

        await using var ownerTools = new ToolDispatcher(config.Get, stateDirectory: Path.Combine(args.SessionRoot, "owner-read-adapter"));
        var dispatcher = new CommandDispatcher(state, config, unusedModels, scheduler, ownerTools, events,
            recordedTools: transport, workflows: host, collaboration: collaboration);
        var actualArgs = serverFacts.NativeArgv.Skip(1).ToArray();
        var binding = LocalUserOwnerBinding.TryCapture(actualArgs, args.DataDirectory, args.Endpoint) ??
            throw new UnauthorizedAccessException("The actual test host lacks its exact normal local-owner binding.");
        var server = new LocalWorkerPipeServer(args.Endpoint, dispatcher, events, binding);
        var schedulerStarted = false; var serverStarted = false;
        Process? peer = null;
        Task<CapturedOutput>? stdout = null, stderr = null;
        Exception? scenarioFailure = null;
        try
        {
            await scheduler.StartAsync(default); schedulerStarted = true;
            await server.StartAsync(default); serverStarted = true;
            var start = new ProcessStartInfo(mainImage)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("--check-initial-service-channel-owner"); start.ArgumentList.Add(sessionPath);
            peer = Process.Start(start) ?? throw new InvalidOperationException("The exact Main apphost could not start.");
            stdout = CaptureAsync(peer.StandardOutput); stderr = CaptureAsync(peer.StandardError);
            // This is a retained lifetime observation, not an automatic kill/ExitProcess deadline.
            // The Main helper has its own cooperative bounded scenario; Root owns outer observation.
            await peer.WaitForExitAsync();
            var output = await stdout; var error = await stderr;
            await WriteOutputAsync(Path.Combine(args.SessionRoot, "owner-stdout.txt"), output);
            await WriteOutputAsync(Path.Combine(args.SessionRoot, "owner-stderr.txt"), error);
            Check(peer.ExitCode == 0 && !output.Truncated && !error.Truncated,
                "The actual Main helper exits normally with complete bounded output; a failed peer is not a channel pass.");
            var report = ReadReport(session.ReportPath);
            Check(report.Schema == ReportSchema && report.SessionId == session.SessionId && report.Settled &&
                report.Checks is > 0 and <= 256 && report.ConversationId == scenario.ConversationId &&
                report.CurrentnessNegative == "local-refusal",
                "The exact fixed peer report is settled and honestly labels the pre-wire currentness negative.");
            Check(report.FirstRootRunId != report.SecondRootRunId && report.RootAcknowledgments.Length == 2 &&
                report.FirstRequestId == report.FirstRootRunId,
                "Two distinct originals and two observed provider dispatch frames retain the first request identity.");
            var mainRuns = new[] { host.Store.Get(report.FirstRootRunId), host.Store.Get(report.SecondRootRunId) };
            var children = new List<WorkflowRun>();
            var intents = new[] { (report.BrowseIntentKey, report.BrowseProposalSha256, "browse-plans"),
                (report.ReadIntentKey, report.ReadProposalSha256, "read-plan") };
            for (var index = 0; index < mainRuns.Length; index++)
            {
                var main = mainRuns[index];
                var marker = main.Submission.InitialHostOperation ?? throw new InvalidDataException();
                var context = ConversationInitialServiceOperation.ReadContext(main.Submission);
                var entry = main.HostCommands!.Single(value => value.RequestId == marker.HostRequestId && value.EffectId == marker.EffectId);
                var ack = report.RootAcknowledgments[index]; var expected = intents[index];
                Check(main.IsTerminal && main.Status == WorkflowStatus.Completed && !main.CancelRequested &&
                    main.Submission.ConversationId == scenario.ConversationId && context.Mode == "main" &&
                    context.RootRunId == main.Id && context.IntentKey == expected.Item1 &&
                    context.ProposalSha256 == expected.Item2 && context.Proposal.Requirement.Operation.Id == expected.Item3 &&
                    ack.RunId == main.Id && ack.RequestId == entry.RequestId && ack.EffectId == entry.EffectId &&
                    entry.Outcome == WorkflowEffectState.Succeeded && !entry.CancellationRequested,
                    "The actual native dispatch frame and original proposal join the exact normal terminal Main ROOT.");
                var task = new CollaborationStore(host.Journal).FindByRequestId(context.CoordinateRequestId) ??
                    throw new InvalidDataException("The genuine admitted task is missing.");
                var child = host.Store.Get(task.TargetRunId ?? throw new InvalidDataException());
                var childContext = ConversationInitialServiceOperation.ReadContext(child.Submission);
                var childMarker = child.Submission.InitialHostOperation ?? throw new InvalidDataException();
                var own = child.HostCommands!.Single(value => value.RequestId == childMarker.HostRequestId && value.EffectId == childMarker.EffectId);
                var inner = child.HostCommands!.Single(value => value.DependentSource is not null);
                Check(task.SourceRunId == main.Id && task.AttemptId == child.Id &&
                    childContext.Link is { } link && link.TaskId == task.Id && link.TargetRunId == child.Id &&
                    link.RootHostRequestId == entry.RequestId && link.RootEffectId == entry.EffectId &&
                    child.IsTerminal && child.Status == WorkflowStatus.Completed && !child.CancelRequested &&
                    own.Outcome == WorkflowEffectState.Succeeded && inner.Outcome == WorkflowEffectState.Succeeded &&
                    own.EffectId != inner.EffectId && own.EffectId != entry.EffectId &&
                    child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.collaboration" },
                    "Actual C provider E0 and same-run HOST E1 settle separately under the real atomic task/attempt relation.");
                children.Add(child);
            }
            Check(children[0].Id != children[1].Id &&
                children[0].Submission.ConversationId == children[1].Submission.ConversationId &&
                mainRuns[1].Submission.ConversationSequence > mainRuns[0].Submission.ConversationSequence,
                "Accepted-idle uses new actual attempts in the same persistent Coordinator and ordered Main conversation.");
            Check(ConversationPathAuthority.Read(mainRuns[1].Submission.SettingsSnapshot.GetProperty("conversationPaths"))
                    .Initial?.FirstRequestId == report.FirstRequestId &&
                backendCalls.SequenceEqual(new[] { "list", "read" }, StringComparer.Ordinal) &&
                transport.Calls == 2 && transport.MutationDispatchCalls == 0 && modelsCalls() == 0,
                "The original FirstRID survives and stored repeats/local refusal cause no backend replay, mutation or model call.");
            Check(host.Store.CountActive() == 0 && scheduler.Queue().Count == 0,
                "No scenario workflow or legacy job remains active or uncertain before normal shutdown.");

            await server.StopAsync(default); serverStarted = false;
            await scheduler.StopAsync(default); schedulerStarted = false;
            Check(server.ExecuteTask is { IsCompletedSuccessfully: true } &&
                scheduler.ExecuteTask is { IsCompletedSuccessfully: true },
                "Normal pipe stop awaits its actual clients and normal scheduler stop awaits its actual executions.");
            var finalAccounting = accounting.Snapshot();
            Check(!finalAccounting.AdmissionOpen && finalAccounting.Entries.Length == 0 &&
                finalAccounting.LocalContexts == 0 && finalAccounting.LogicalPreparations == 0 &&
                finalAccounting.ActiveRequests == 0 && finalAccounting.UnknownOwnership == 0,
                "Actual model admission stays closed and no local preparation, context, active or uncertain model ownership exists.");
            var lifetime = CerebralJson.Element(new
            {
                schema = "cerebral.initial-service-channel-server-report/1", sessionId = session.SessionId,
                checks, ownerChecks = report.Checks, ownerProcessId = peer.Id, ownerExitCode = peer.ExitCode,
                activeWorkflows = host.Store.CountActive(), pipeSettled = server.ExecuteTask!.IsCompletedSuccessfully,
                schedulerSettled = scheduler.ExecuteTask!.IsCompletedSuccessfully,
                modelAdmissionOpen = finalAccounting.AdmissionOpen, modelOwnershipEntries = finalAccounting.Entries.Length,
                backendCalls = backendCalls.ToArray(), currentnessNegative = report.CurrentnessNegative,
                tier = "actual Main image/OS owner/application pipe/client+ingress/Planning/runtime; controlled backend and scripted Main action"
            });
            await WriteBoundedCreateNewAsync(Path.Combine(args.SessionRoot, "server-report.json"), lifetime.GetRawText());
            return checks + report.Checks;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            scenarioFailure = error;
            throw;
        }
        finally
        {
            // One failed stop must not skip the other owners. Diagnostics retain only a
            // bounded stage/type; the primary scenario exception is never replaced.
            var cleanupFailures = new List<Exception>();
            var reported = new HashSet<string>(StringComparer.Ordinal);
            void Uncertain(string stage, Exception error)
            {
                if (!reported.Add(stage)) return;
                cleanupFailures.Add(error);
                try { Console.Error.WriteLine("Channel cleanup unconfirmed: " + stage + " (" + error.GetType().Name + ")."); }
                catch (Exception diagnosticError) when (diagnosticError is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                { /* The retained cleanup failure remains authoritative when stderr is unavailable. */ }
            }
            async Task Attempt(string stage, Func<Task> action)
            {
                try { await action(); }
                catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                { Uncertain(stage, error); }
            }
            if (serverStarted) await Attempt("pipe-stop", () => server.StopAsync(default));
            if (schedulerStarted) await Attempt("scheduler-stop", () => scheduler.StopAsync(default));
            await Attempt("pipe-dispose", async () => await server.DisposeAsync());
            await Attempt("host-dispose", async () => await host.DisposeAsync());

            await SettlePeerAsync(peer, stdout, stderr, Path.Combine(args.SessionRoot, "owner-stdout.txt"),
                Path.Combine(args.SessionRoot, "owner-stderr.txt"), Uncertain);
            if (cleanupFailures.Count != 0 && scenarioFailure is null)
                throw new InvalidOperationException("Channel cleanup was not fully confirmed.", cleanupFailures[0]);
        }
    }

    // Used by both fixed channel fixtures. This owns observation/drains only; it never
    // stops or replaces a process, and cannot credit exit after an observation failure.
    internal static async Task SettlePeerAsync(Process? peer, Task<CapturedOutput>? stdout,
        Task<CapturedOutput>? stderr, string stdoutPath, string stderrPath,
        Action<string, Exception> uncertain)
    {
        async Task Attempt(string stage, Func<Task> action)
        {
            try { await action(); }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { uncertain(stage, error); }
        }
        if (peer is { } retainedPeer)
        {
            // Keep the exact process and both drain tasks owned until actual exit and
            // stream settlement. A failed observation is not an exit or a kill licence.
            while (true)
            {
                try { await retainedPeer.WaitForExitAsync(); break; }
                catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                {
                    uncertain("peer-exit-observation", error);
                    await Task.Delay(250); // Observation only; no process/work is restarted.
                }
            }
            if (stdout is { } outputTask)
                await Attempt("peer-stdout-drain", async () =>
                    await WriteOutputIfMissingAsync(stdoutPath, await outputTask));
            if (stderr is { } errorTask)
                await Attempt("peer-stderr-drain", async () =>
                    await WriteOutputIfMissingAsync(stderrPath, await errorTask));
            await Attempt("peer-handle-dispose", () => { retainedPeer.Dispose(); return Task.CompletedTask; });
        }
    }

    private static OwnerReport ReadReport(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 2 or > 32 * 1024) throw new InvalidDataException("The exact owner report exceeds its bound.");
        var result = JsonSerializer.Deserialize<OwnerReport>(input, Json) ?? throw new InvalidDataException("The exact owner report is missing.");
        if (result.RootAcknowledgments is null || result.RootAcknowledgments.Length != 2 ||
            result.RootAcknowledgments.Any(value => value is null))
            throw new InvalidDataException("The exact owner dispatch-frame array is invalid.");
        return result;
    }

    internal static async Task<CapturedOutput> CaptureAsync(StreamReader reader)
    {
        var text = new StringBuilder(); var buffer = new char[1024]; var truncated = false;
        while (await reader.ReadAsync(buffer) is var count && count != 0)
        {
            var keep = Math.Min(count, Math.Max(0, 8192 - text.Length));
            if (keep > 0) text.Append(buffer, 0, keep);
            if (keep != count) truncated = true;
        }
        return new(text.ToString(), truncated);
    }
    internal static async Task WriteBoundedCreateNewAsync(string path, string text)
    {
        var bytes = new UTF8Encoding(false, true).GetBytes(text);
        if (bytes.Length > 64 * 1024) throw new InvalidDataException("The task-owned retained output exceeds its bound.");
        ScopedFilePolicy.RejectLinks(Path.GetDirectoryName(path) ?? throw new InvalidDataException());
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes); await stream.FlushAsync();
    }
    internal static Task WriteOutputAsync(string path, CapturedOutput capture) =>
        WriteBoundedCreateNewAsync(path, capture.Text + (capture.Truncated ? "\n[bounded capture truncated]\n" : ""));
    private static Task WriteOutputIfMissingAsync(string path, CapturedOutput capture) =>
        File.Exists(path) ? Task.CompletedTask : WriteOutputAsync(path, capture);
}
