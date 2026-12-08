using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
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

/// <summary>One actual application channel across three sequential Main lifetimes.
/// Main consumer/view/declaration metadata and the backend are scripted; no Desktop
/// Runtime consumer, physical UI, live provider, model or Worker restart is claimed.</summary>
internal static class CanonicalFeatureRecoveryChannelChecks
{
    internal const string PipePrefix = "cerebral-canonical-feature-recovery-";
    private const string SessionSchema = "cerebral.canonical-feature-recovery-channel-fixture/1";
    private const string ReportSchema = "cerebral.canonical-feature-recovery-channel-owner-report/1";
    private static readonly JsonSerializerOptions Json = new(CerebralJson.Options)
    {
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 16
    };
    private sealed record ServerData(string PipeName, string InstanceId, int ProcessId,
        long ProcessStartUtcTicks, string Executable, string AccountSid, int SessionId,
        string DataDirectory, string[] NativeArgv);
    private sealed record ScenarioData(string ConversationId, string ProfileId, int ProfileRevision,
        string? ProjectId, int SelectionVersion, PluginFeatureOperationV1 BrowseOperation);
    private sealed record SessionData(string Schema, string SessionId, string SessionRoot, string Phase,
        ServerData Server, ScenarioData Scenario, string ReportPath);
    private sealed record OwnerReport(string Schema, string SessionId, string Phase, int Checks,
        string ConversationId, LocalWorkerFeatureCaptureEntryRefV1 UnavailableEntry,
        LocalWorkerFeatureCaptureEntryRefV1 SupportedEntry, LocalWorkerFeatureRowV1 Row,
        string? RootRunId, string? RootRequestId, string? RootEffectId,
        LocalWorkerFeatureDispatchAcknowledgment? RootAcknowledgment,
        string? OriginalOutcome, string? OriginalOutputSha256, bool Settled);

    private sealed record PhaseProcessData(string Phase, int ProcessId, long ProcessStartUtcTicks,
        int ExitCode, bool StdoutTruncated, bool StderrTruncated);

    internal static async Task<int> RunHostAsync(string[] args)
    {
        InitialServiceFeatureChannelChecks.HostArguments captured;
        try { captured = InitialServiceFeatureChannelChecks.Parse(args, recovery: true); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Use the exact task-owned recovery channel local-run argument shape; no startup was performed.");
            return 2;
        }
        try
        {
            var checks = await InitialServiceFeatureChecks.RunChannelHostAsync(captured);
            Console.WriteLine($"Canonical recovery application channel: PASS {checks} (assertions; actual Main image/OS owner/pipe/client+ingress/Planning/Runtime/private SQLite; scripted consumer/view/declaration metadata and controlled backend, no physical UI/live provider/model/installed/Worker-restart proof).");
            return 0;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            Console.Error.WriteLine("Recovery channel did not confirm settlement. Failure kind: " + error.GetType().Name);
            return 1;
        }
    }

    internal static async Task<int> RunSessionAsync(InitialServiceFeatureChannelChecks.HostArguments args,
        StateStore state, Configuration config, EventHub events, WorkerWorkflows host,
        JobScheduler scheduler, ModelRuntime unusedModels, CollaborationService collaboration,
        TaskWorkflowInterfaceChecks.ControlledMcp transport, ServicePluginRuntime plugins,
        Func<int> modelsCalls, IReadOnlyList<string> backendCalls)
    {
        var checks = 0; var ownerChecks = 0;
        var phaseProcesses = new List<PhaseProcessData>(3);
        void Check(bool value, string name)
        { if (!value) throw new InvalidOperationException(name); checks++; }
        if (!args.Recovery) throw new ArgumentException("The fixed recovery fixture kind is required.");
        Check(plugins.Status.Count == 1 && plugins.Status.Single().Loaded &&
            !ServicePluginRuntime.ReferencesContinuationSdkSurface(typeof(CanonicalFeatureRecoveryChannelChecks).Assembly.Location),
            "Actual Planning is loaded without changing the test executable's phase SDK metadata class.");
        var accounting = ModelExecutionAccounting.For(state);
        Check(!accounting.Snapshot().AdmissionOpen && accounting.Snapshot().Entries.Length == 0 &&
            config.Get().MaxConcurrentJobs == 1, "The actual one-slot scheduler starts with complete closed model accounting.");
        var mainImage = Path.Combine(AppContext.BaseDirectory, "Cerebral.Orchestrator.exe");
        foreach (var name in new[] { "Cerebral.Orchestrator.exe", "Cerebral.Orchestrator.dll",
                     "Cerebral.Orchestrator.deps.json", "Cerebral.Orchestrator.runtimeconfig.json" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, name); ScopedFilePolicy.RejectLinks(path);
            if (!File.Exists(path)) throw new FileNotFoundException("Stage the exact coherent Main payload.", path);
        }
        if (AssemblyName.GetAssemblyName(Path.Combine(AppContext.BaseDirectory, "Cerebral.Orchestrator.dll")).Name !=
            "Cerebral.Orchestrator") throw new InvalidDataException("The exact Main assembly is required.");
        var descriptor = host.Registry.GetCommand("pegasus.planning:browse-plans", 1).Descriptor;
        var operation = new PluginFeatureOperationV1("browse-plans", "pegasus.planning.browse-plans", 1,
            PluginFeatureContractV1.ComputeSchemaSha256(descriptor.InputSchema),
            PluginFeatureContractV1.ComputeSchemaSha256(descriptor.OutputSchema));
        var profile = state.Get<AgentProfile>("agent", "initial-service-lead") ?? throw new InvalidDataException();
        var scenario = new ScenarioData("canonical-recovery-" + args.Endpoint.InstanceId, profile.Id,
            profile.Revision, "initial-service-project", 1, operation);
        using var identity = WindowsIdentity.GetCurrent(); using var current = Process.GetCurrentProcess();
        var serverFacts = new ServerData(args.Endpoint.PipeName, args.Endpoint.InstanceId, current.Id,
            current.StartTime.ToUniversalTime().Ticks, Environment.ProcessPath!,
            identity.User?.Value ?? throw new UnauthorizedAccessException(), current.SessionId, args.DataDirectory,
            LocalWorkerNativeArguments.ReadNativeArgv(current.Id));
        _ = new LocalWorkerExpectedOwner(args.Endpoint, serverFacts.ProcessId, serverFacts.ProcessStartUtcTicks,
            serverFacts.Executable, serverFacts.AccountSid, serverFacts.SessionId, serverFacts.DataDirectory, serverFacts.NativeArgv);
        await using var ownerTools = new ToolDispatcher(config.Get, stateDirectory: Path.Combine(args.SessionRoot, "owner-read-adapter"));
        var dispatcher = new CommandDispatcher(state, config, unusedModels, scheduler, ownerTools, events,
            recordedTools: transport, workflows: host, collaboration: collaboration);
        var binding = LocalUserOwnerBinding.TryCapture(serverFacts.NativeArgv.Skip(1).ToArray(), args.DataDirectory, args.Endpoint) ??
            throw new UnauthorizedAccessException("The actual normal local owner binding is required.");
        var server = new LocalWorkerPipeServer(args.Endpoint, dispatcher, events, binding);
        var schedulerStarted = false; var serverStarted = false;
        Exception? primary = null;
        try
        {
            await scheduler.StartAsync(default); schedulerStarted = true;
            await server.StartAsync(default); serverStarted = true;
            var captured = await RunPhaseAsync("capture");
            var initialRow = ReadStored();
            var unavailable = ConversationPathGrants.RequireCaptured(initialRow, captured.UnavailableEntry);
            var supported = ConversationPathGrants.RequireCaptured(initialRow, captured.SupportedEntry);
            Check(initialRow.Recovery?.Entries.Count == 2 &&
                captured.Row == ConversationPathGrants.RecoveryRow(initialRow) &&
                supported.Proposal.ExpectedChat == new PluginFeatureChatBindingV1("recovery-capture-" + args.Endpoint.InstanceId, scenario.ConversationId) &&
                supported.Proposal.Requirement.ProviderId == "pegasus.planning" &&
                supported.Proposal.Requirement.Operation == operation &&
                unavailable.Proposal.Requirement.ProviderId == "fixture.unregistered" &&
                supported.Value.Consumer.Id == "controlled.recovery-consumer" &&
                unavailable.Value.Consumer.Id == supported.Value.Consumer.Id &&
                captured.RootRunId is null && captured.RootAcknowledgment is null,
                "Both exact attributed originals survive the first Main exit with their original view and operation.");
            Check(ConversationPathGrants.IsCapturedOnly(initialRow) && initialRow.InitialPreparation is null &&
                initialRow.Grants.Count == 0 && host.Store.ListRecentPage().Runs.Count == 0 &&
                new CollaborationStore(host.Journal).List().Tasks.Count == 0 &&
                backendCalls.Count == 0 && modelsCalls() == 0,
                "Negative eligibility and supported DATA capture create no path authority, workflow, task or backend/model work.");

            var committed = await RunPhaseAsync("recommit");
            var main = host.Store.Get(committed.RootRunId ?? throw new InvalidDataException());
            var marker = main.Submission.InitialHostOperation ?? throw new InvalidDataException();
            var context = ConversationInitialServiceOperation.ReadContext(main.Submission);
            var rootEntry = main.HostCommands!.Single(value => value.RequestId == marker.HostRequestId && value.EffectId == marker.EffectId);
            var ack = committed.RootAcknowledgment ?? throw new InvalidDataException("One actual ROOT dispatch frame is required.");
            Check(main.IsTerminal && main.Status == WorkflowStatus.Completed && !main.CancelRequested &&
                committed.OriginalOutcome == "succeeded" && IsSha(committed.OriginalOutputSha256) &&
                context.Mode == "main" && context.RootRunId == main.Id &&
                PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(context.Proposal)).AsSpan().SequenceEqual(
                    PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(supported.Proposal))) &&
                context.ProposalSha256 == captured.SupportedEntry.ProposalSha256 &&
                committed.RootRequestId == rootEntry.RequestId && committed.RootEffectId == rootEntry.EffectId &&
                ack.RunId == main.Id && ack.RequestId == rootEntry.RequestId && ack.EffectId == rootEntry.EffectId &&
                rootEntry.Outcome == WorkflowEffectState.Succeeded,
                "The one actual native ROOT ACK joins the terminal original whose canonical proposal was not retagged.");
            var tasks = new CollaborationStore(host.Journal);
            var task = tasks.FindByRequestId(context.CoordinateRequestId) ?? throw new InvalidDataException();
            var child = host.Store.Get(task.TargetRunId ?? throw new InvalidDataException());
            var childContext = ConversationInitialServiceOperation.ReadContext(child.Submission);
            var childMarker = child.Submission.InitialHostOperation ?? throw new InvalidDataException();
            var own = child.HostCommands!.Single(value => value.RequestId == childMarker.HostRequestId && value.EffectId == childMarker.EffectId);
            var inner = child.HostCommands!.Single(value => value.DependentSource is not null);
            Check(task.Status == CollaborationTaskStatus.Completed && !task.CancelRequested &&
                task.SourceRunId == main.Id && task.AttemptId == child.Id &&
                childContext.Link is { } link && link.TaskId == task.Id && link.TargetRunId == child.Id &&
                link.RootHostRequestId == rootEntry.RequestId && link.RootEffectId == rootEntry.EffectId &&
                child.IsTerminal && child.Status == WorkflowStatus.Completed && !child.CancelRequested &&
                own.Outcome == WorkflowEffectState.Succeeded && inner.Outcome == WorkflowEffectState.Succeeded &&
                HasNoContinuationFrames(child) &&
                own.EffectId != inner.EffectId && own.EffectId != rootEntry.EffectId &&
                child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.collaboration" },
                "Actual C E0 and SameRun HOST E1 complete under the durable task relation; C has no invented pipe ACK.");
            var prepared = ReadStored();
            Check(ConversationPathGrants.RecoveryRow(prepared) == committed.Row &&
                prepared.InitialPreparation is { } preparation &&
                preparation.CaptureEntry == captured.SupportedEntry && preparation.Initial.FirstRequestId == main.Id &&
                prepared.Revision > captured.Row.RowRevision &&
                ConversationPathGrants.RequireCaptured(prepared, captured.SupportedEntry).Value.CanonicalBase64Url == supported.Value.CanonicalBase64Url &&
                ConversationPathGrants.RequireCaptured(prepared, captured.UnavailableEntry).Value.CanonicalBase64Url == unavailable.Value.CanonicalBase64Url &&
                host.Store.CountActive() == 0 && scheduler.Queue().Count == 0,
                "Normal exact captured preparation retains both bodies and separates old row CAS from immutable FirstRID/path authority.");

            // DB terminal alone can precede Publish/finally. Normal scheduler stop drains the
            // actual execution before this test-owned provider is retired; no executor is restarted.
            await scheduler.StopAsync(default); schedulerStarted = false;
            Check(scheduler.ExecuteTask is { IsCompletedSuccessfully: true },
                "Normal scheduler shutdown settles the actual execution/publication before provider retirement.");
            plugins.Dispose();
            Check(!plugins.InspectFeatureRequirement(supported.Proposal.Requirement).Available &&
                plugins.FindFeatureProvider(supported.Proposal.Requirement, out _) is null,
                "The owned Planning runtime is actually retired, rather than only desired-inactive.");

            var observed = await RunPhaseAsync("observe");
            Check(observed.RootAcknowledgment is null && observed.RootRunId == committed.RootRunId &&
                observed.RootRequestId == committed.RootRequestId && observed.RootEffectId == committed.RootEffectId &&
                observed.OriginalOutcome == committed.OriginalOutcome &&
                observed.OriginalOutputSha256 == committed.OriginalOutputSha256 &&
                observed.Row == committed.Row && observed.UnavailableEntry == captured.UnavailableEntry &&
                observed.SupportedEntry == captured.SupportedEntry,
                "Accepted-original DATA survives the new Main/consumer metadata, semantic mismatch and stale locator without a second ACK.");
            var finalRow = ReadStored();
            Check(ConversationPathGrants.RecoveryRow(finalRow) == committed.Row &&
                ConversationPathGrants.RequireCaptured(finalRow, captured.SupportedEntry).Value.CanonicalBase64Url == supported.Value.CanonicalBase64Url &&
                ConversationPathGrants.RequireCaptured(finalRow, captured.UnavailableEntry).Value.CanonicalBase64Url == unavailable.Value.CanonicalBase64Url &&
                host.Store.ListRecentPage().Runs.Count == 2 && tasks.List().Tasks.Count == 1 &&
                host.Store.Get(main.Id).Revision == main.Revision && host.Store.Get(child.Id).Revision == child.Revision &&
                main.HostCommands!.Count == 1 && child.HostCommands!.Count == 2 &&
                backendCalls.SequenceEqual(new[] { "list" }, StringComparer.Ordinal) && transport.Calls == 1 &&
                transport.MutationDispatchCalls == 0 && modelsCalls() == 0 && host.Store.CountActive() == 0 && scheduler.Queue().Count == 0,
                "Missing-consumer DATA reads preserve both originals and authority with exactly one backend list and no new admission.");
            await server.StopAsync(default); serverStarted = false;
            var finalAccounting = accounting.Snapshot();
            Check(server.ExecuteTask is { IsCompletedSuccessfully: true } && !finalAccounting.AdmissionOpen &&
                finalAccounting.Entries.Length == 0 && finalAccounting.LocalContexts == 0 &&
                finalAccounting.LogicalPreparations == 0 && finalAccounting.ActiveRequests == 0 && finalAccounting.UnknownOwnership == 0,
                "The normal application pipe settles with no active or uncertain model ownership.");
            await InitialServiceFeatureChannelChecks.WriteBoundedCreateNewAsync(Path.Combine(args.SessionRoot, "recovery-server-report.json"),
                JsonSerializer.Serialize(new
                {
                    schema = "cerebral.canonical-feature-recovery-channel-server-report/1",
                    sessionId = args.Endpoint.InstanceId, checks, ownerChecks, phaseProcesses = phaseProcesses.ToArray(),
                    rootRunId = main.Id, coordinatorRunId = child.Id, taskId = task.Id,
                    backendCalls = backendCalls.ToArray(), activeWorkflows = host.Store.CountActive(),
                    pipeSettled = server.ExecuteTask!.IsCompletedSuccessfully,
                    schedulerSettled = scheduler.ExecuteTask!.IsCompletedSuccessfully, modelAdmissionOpen = finalAccounting.AdmissionOpen,
                    modelOwnershipEntries = finalAccounting.Entries.Length,
                    tier = "actual application channel/Planning/Runtime/private SQLite; controlled backend and SCRIPTED Main consumer/view/declaration metadata"
                }, Json));
            return checks + ownerChecks;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        { primary = error; throw; }
        finally
        {
            var failures = new List<Exception>(); var reported = new HashSet<string>(StringComparer.Ordinal);
            async Task Attempt(string stage, Func<Task> action)
            {
                try { await action(); }
                catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                { RecordFailure(failures, reported, stage, error); }
            }
            if (serverStarted) await Attempt("pipe-stop", () => server.StopAsync(default));
            if (schedulerStarted) await Attempt("scheduler-stop", () => scheduler.StopAsync(default));
            await Attempt("pipe-dispose", async () => await server.DisposeAsync());
            await Attempt("host-dispose", async () => await host.DisposeAsync());
            if (failures.Count != 0 && primary is null)
                throw new InvalidOperationException("Recovery channel cleanup was not confirmed.", failures[0]);
        }

        ConversationPathGrants.Stored ReadStored() => state.Locked(() =>
        {
            // This fixed server reads its own fresh scenario row; using its retained owner
            // metadata is a DATA verification, never a minted native caller or execution grant.
            var value = state.Get<ConversationPathGrants.Stored>(ConversationPathGrants.RecordKind, scenario.ConversationId) ??
                throw new InvalidDataException("The actual captured row is missing.");
            return ConversationPathGrants.ReadRecoveryRow(state, scenario.ConversationId,
                value.Recovery?.OwnerScope ?? throw new InvalidDataException()) ?? throw new InvalidDataException();
        });

        async Task<OwnerReport> RunPhaseAsync(string phase)
        {
            if (phase is not ("capture" or "recommit" or "observe")) throw new ArgumentException("Fixed phase required.");
            var session = new SessionData(SessionSchema, args.Endpoint.InstanceId, args.SessionRoot, phase,
                serverFacts, scenario, Path.Combine(args.SessionRoot, phase + "-owner-report.json"));
            var path = Path.Combine(args.SessionRoot, phase + "-session.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(session, Json);
            if (bytes.Length > 32 * 1024) throw new InvalidDataException("The closed locator exceeds its bound.");
            await InitialServiceFeatureChannelChecks.WriteBoundedCreateNewAsync(path, System.Text.Encoding.UTF8.GetString(bytes));
            ScopedFilePolicy.RejectLinks(path);
            using var immutable = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (immutable.Length != bytes.Length || !SHA256.HashData(immutable).AsSpan().SequenceEqual(SHA256.HashData(bytes)))
                throw new InvalidDataException("The phase locator changed.");
            Process? peer = null;
            Task<InitialServiceFeatureChannelChecks.CapturedOutput>? stdout = null, stderr = null;
            Exception? phaseFailure = null; var cleanupFailures = new List<Exception>();
            var reported = new HashSet<string>(StringComparer.Ordinal);
            var outputPath = Path.Combine(args.SessionRoot, phase + "-owner-stdout.txt");
            var errorPath = Path.Combine(args.SessionRoot, phase + "-owner-stderr.txt");
            try
            {
                var start = new ProcessStartInfo(mainImage)
                {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.ArgumentList.Add("--check-initial-service-channel-owner"); start.ArgumentList.Add(path);
                peer = Process.Start(start) ?? throw new InvalidOperationException("The actual Main could not start.");
                var processStartUtcTicks = peer.StartTime.ToUniversalTime().Ticks;
                stdout = InitialServiceFeatureChannelChecks.CaptureAsync(peer.StandardOutput);
                stderr = InitialServiceFeatureChannelChecks.CaptureAsync(peer.StandardError);
                await peer.WaitForExitAsync();
                var output = await stdout; var error = await stderr;
                phaseProcesses.Add(new(phase, peer.Id, processStartUtcTicks, peer.ExitCode, output.Truncated, error.Truncated));
                await InitialServiceFeatureChannelChecks.WriteOutputAsync(outputPath, output);
                await InitialServiceFeatureChannelChecks.WriteOutputAsync(errorPath, error);
                if (peer.ExitCode != 0 || output.Truncated || error.Truncated)
                    throw new InvalidOperationException("The exact Main phase did not settle normally.");
                var report = ReadReport(session.ReportPath);
                if (report.Schema != ReportSchema || report.SessionId != session.SessionId ||
                    report.Phase != phase || report.ConversationId != scenario.ConversationId ||
                    !report.Settled || report.Checks is <= 0 or > 30 ||
                    report.SupportedEntry.ConsumerId != "controlled.recovery-consumer" ||
                    report.UnavailableEntry.ConsumerId != report.SupportedEntry.ConsumerId ||
                    report.SupportedEntry.IntentKey != "recovery-browse-" + session.SessionId ||
                    report.UnavailableEntry.IntentKey != "recovery-unavailable-" + session.SessionId)
                    throw new InvalidDataException("The exact phase report does not join this scenario.");
                ownerChecks += report.Checks;
                return report;
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { phaseFailure = error; throw; }
            finally
            {
                await InitialServiceFeatureChannelChecks.SettlePeerAsync(peer, stdout, stderr, outputPath, errorPath,
                    (stage, error) => RecordFailure(cleanupFailures, reported, stage, error));
                if (cleanupFailures.Count != 0 && phaseFailure is null)
                    throw new InvalidOperationException("The exact Main peer/drains did not settle.", cleanupFailures[0]);
            }
        }
    }

    private static OwnerReport ReadReport(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 2 or > 64 * 1024) throw new InvalidDataException("The closed report exceeds its bound.");
        using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 16 });
        _ = PluginFeatureContractV1.CanonicalBytes(document.RootElement);
        string[] expected = ["schema", "sessionId", "phase", "checks", "conversationId", "unavailableEntry",
            "supportedEntry", "row", "rootRunId", "rootRequestId", "rootEffectId", "rootAcknowledgment",
            "originalOutcome", "originalOutputSha256", "settled"];
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in document.RootElement.EnumerateObject())
            if (!names.Add(member.Name) || !expected.Contains(member.Name, StringComparer.Ordinal))
                throw new InvalidDataException("The closed report contains duplicate or unknown members.");
        if (names.Count != expected.Length) throw new InvalidDataException("The closed report omits required members.");
        var value = document.RootElement.Deserialize<OwnerReport>(Json) ?? throw new InvalidDataException();
        LocalWorkerFeatureRecoveryProtocol.Validate(value.UnavailableEntry);
        LocalWorkerFeatureRecoveryProtocol.Validate(value.SupportedEntry);
        LocalWorkerFeatureRecoveryProtocol.Validate(value.Row);
        return value;
    }
    // Keep this executable in its existing metadata class. Observing the actual
    // public collection through ICollection avoids importing the raw continuation
    // SDK generic element type; no frame is synthesized, enumerated or mutated.
    private static bool HasNoContinuationFrames(WorkflowRun run)
    {
        var property = typeof(WorkflowRun).GetProperty("ContinuationFrames", BindingFlags.Instance | BindingFlags.Public) ??
            throw new InvalidDataException("The public continuation-frame data is unavailable.");
        return property.GetValue(run) switch
        {
            null => true,
            System.Collections.ICollection collection => collection.Count == 0,
            _ => throw new InvalidDataException("The public continuation-frame data is not a bounded collection.")
        };
    }

    private static bool IsSha(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');
    private static void RecordFailure(List<Exception> failures, HashSet<string> reported, string stage, Exception error)
    {
        if (!reported.Add(stage)) return;
        failures.Add(error);
        try { Console.Error.WriteLine("Recovery cleanup unconfirmed: " + stage + " (" + error.GetType().Name + ")."); }
        catch (Exception diagnosticError) when (diagnosticError is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        { /* Retained cleanup failure remains authoritative if stderr is unavailable. */ }
    }
}
