using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Activation;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.Programming;
using Cerebral.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>One opt-in task-bound programming trace: scripted decisions, actual native
/// file/compiler/process effects and controlled Cortex Core/MCP/private SQLite.
/// Run only under Root's fresh artifact/execution lease.
/// No installed configuration, inference provider or successful effect fixture is used.</summary>
public static class ProgrammingTaskProcessInterfaceChecks
{
    private const string Space = TaskWorkflowInterfaceChecks.Space;
    private const string Project = "cerebral-workflow-interface";
    private const string RetentionMessage = "LabelTrim deliberate failed-callback retention control";
    private const string FailedOutput = "TRIM_FAILED\n";
    private const string PassedOutput = "TRIM_OK\n";
    private const string InitialSource = """
        static string Label(string value) => value.TrimStart();
        var cases = new[] { ("  alpha  ", "alpha"), ("beta", "beta"), ("   ", "") };
        foreach (var (input, expected) in cases)
            if (Label(input) != expected) { Console.Write("TRIM_FAILED\n"); return 1; }
        Console.Write("TRIM_OK\n");
        return 0;
        """ + "\n";

    public static async Task<int> RunWithFixtureAsync(string absoluteScratchParent,
        string fixedBridgeAssemblyPath, string expectedBridgeSha256, string absoluteDotnetExe)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The fixed source acceptance is Windows-only.");
        var parent = RequireAbsolute(absoluteScratchParent);
        if (!Path.GetFileName(parent).Equals("ProgrammingLabelTrim-590b", StringComparison.Ordinal))
            throw new ArgumentException("Use the explicitly allocated ProgrammingLabelTrim-590b parent.");
        RequireDotnet(absoluteDotnetExe);
        ScopedFilePolicy.RejectLinks(parent);
        Directory.CreateDirectory(parent);
        var root = Path.Combine(parent, "run-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("The task-owned run already exists.");
        Directory.CreateDirectory(root);
        ScopedFilePolicy.RejectLinks(root);
        Console.WriteLine("LabelTrim task-owned run: " + root);
        // The failed-callback control has its OWN parent. Never turn Unknown into a
        // successful callback return: that return releases the bridge's private DB.
        var retentionParent = Path.Combine(root, "retention");
        var sawOriginalFailure = false;
        try
        {
            await TaskWorkflowInterfaceChecks.RunProgrammingProcessWithFixtureAsync(retentionParent,
                fixedBridgeAssemblyPath, expectedBridgeSha256, absoluteDotnetExe, retentionControl: true);
        }
        catch (RetentionProbeException error) when (error.Message == RetentionMessage)
        { sawOriginalFailure = true; }
        if (!sawOriginalFailure) throw new InvalidOperationException("The bridge lost the original failed-callback sentinel.");
        ScopedFilePolicy.RejectLinks(retentionParent);
        var retained = Directory.EnumerateDirectories(retentionParent).Take(2).ToArray();
        if (retained.Length != 1 || !Path.GetFileName(retained[0]).StartsWith("cwf-", StringComparison.Ordinal) ||
            Path.GetDirectoryName(retained[0]) != retentionParent)
            throw new InvalidOperationException("The exact failed bridge child was not retained.");
        ScopedFilePolicy.RejectLinks(retained[0]);
        var database = Path.Combine(retained[0], "cortex-v2.db");
        ScopedFilePolicy.RejectLinks(database);
        if (!File.Exists(database) || new FileInfo(database).Length == 0)
            throw new InvalidOperationException("Failed callback retention did not preserve its nonempty database.");
        Console.WriteLine("LabelTrim failed-callback retention: original sentinel and owned database preserved; DB not opened.");

        var checks = await TaskWorkflowInterfaceChecks.RunProgrammingProcessWithFixtureAsync(
            Path.Combine(root, "cortex"), fixedBridgeAssemblyPath, expectedBridgeSha256, absoluteDotnetExe);
        // Keep original W source/journal and the deliberate retained C control for
        // postflight. Cleanup belongs to Root after its exact terminal observation.
        Console.WriteLine("LabelTrim retained task-owned evidence: " + root);
        return checked(checks + 1);
    }

    internal static async Task<int> RunRetentionControlAsync(
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> call)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await call("cortex_task", CerebralJson.Element(new
        {
            action = "create", @namespace = Space, taskId = "labeltrim-retention-" + Guid.NewGuid().ToString("N"),
            title = "Failed callback retention control", content = "Synthetic task; no execution or acceptance claim.",
            expectedRevision = 0, idempotencyKey = "labeltrim-retention-control", maxUtf8Bytes = 4096
        }), deadline.Token);
        if (result.TryGetProperty("isError", out var error) && error.GetBoolean() ||
            !result.TryGetProperty("structuredContent", out var body) ||
            !body.TryGetProperty("disposition", out var disposition) || disposition.GetString() != "appended")
            throw new InvalidOperationException("The real retention-control task operation failed.");
        throw new RetentionProbeException();
    }

    private sealed class RetentionProbeException() : Exception(RetentionMessage) { }

    internal static async Task<int> RunSessionAsync(string absoluteBridgeParent,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> backendCall, string absoluteDotnetExe)
    {
        var bridgeParent = RequireAbsolute(absoluteBridgeParent);
        if (Path.GetFileName(bridgeParent) != "cortex" || Path.GetDirectoryName(bridgeParent) is not { } runRoot ||
            !Path.GetFileName(runRoot).StartsWith("run-", StringComparison.Ordinal))
            throw new ArgumentException("The fixed LabelTrim bridge parent changed.");
        var root = Path.Combine(runRoot, "worker");
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("The unique Worker fixture already exists.");
        ScopedFilePolicy.RejectLinks(root);
        Directory.CreateDirectory(root);
        var projectRoot = Path.Combine(root, "project");
        var feed = Path.Combine(projectRoot, "empty-feed");
        Directory.CreateDirectory(projectRoot); Directory.CreateDirectory(feed);
        var projectText = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
            </Project>
            """ + "\n";
        var sourcePath = Path.Combine(projectRoot, "Program.cs");
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "LabelTrim.csproj"), projectText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(sourcePath, InitialSource, new UTF8Encoding(false));
        var restoreConfig = "<configuration><packageSources><clear /><add key=\"owned-empty\" value=\"" +
            System.Security.SecurityElement.Escape(feed) + "\" /></packageSources></configuration>\n";
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "NuGet.Config"), restoreConfig, new UTF8Encoding(false));
        var input = CerebralJson.Element(new
        {
            rootPath = projectRoot, projectFile = "LabelTrim.csproj", configuration = "Release",
            requiredInputs = new[]
            {
                new { path = "LabelTrim.csproj", sha256 = HashText(projectText), mutable = false },
                new { path = "Program.cs", sha256 = HashText(InitialSource), mutable = true }
            },
            build = new { arguments = new[] { "build", "LabelTrim.csproj", "-c", "Release", "--nologo",
                "-v", "minimal", "--disable-build-servers", "-m:1" }, timeoutSeconds = 30 },
            baseline = new { build = new { exitCode = 0 },
                check = new { exitCode = 1, stdout = FailedOutput, stderr = "" } },
            check = new { assemblyPath = "bin/Release/net10.0/LabelTrim.dll", timeoutSeconds = 5,
                stdout = PassedOutput, stderr = "" },
            requireSourceChange = true, verifyAfterEdit = true
        });
        var checks = 0;
        void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException("LabelTrim: " + message); checks++; }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var clock = Stopwatch.StartNew();
        var state = new StateStore(Path.Combine(root, "state"));
        var config = new Configuration(state); var events = new EventHub();
        var settings = config.Get();
        settings.ExternalCommandsEnabled = true; settings.MaxConcurrentJobs = 1;
        settings.BackgroundTasks.Clear(); settings.CortexNamespaces = [Space]; settings.CortexWriteNamespaces = [Space];
        settings.Executables = [new() { Id = "dotnet", Path = RequireDotnet(absoluteDotnetExe) }];
        // Metadata for the CONTROLLED Cortex transport only. It is never passed to
        // a live discovery client. Its fingerprint is not enrolled-peer authority.
        settings.McpServers = [new() { Id = "cortex", Enabled = true, Executable = Environment.ProcessPath! }];
        // Explicit defaults keep legacy first-lead normalization outside this fixture's baseline.
        settings.DefaultModelId = "labeltrim-script";
        settings.DefaultModelWorkerId = "local";
        config.Save(settings);
        var originalSettings = CerebralJson.Element(config.Get());
        var nativeSettings = CerebralJson.Read<HostSettings>(originalSettings);
        nativeSettings.McpServers = [];
        var nativeCeilings = CerebralJson.Element(nativeSettings.Executables);
        state.Put("navigation", "sidebar", new NavigationState
            { Nodes = [new() { Id = Project, Kind = "project", Title = "LabelTrim controlled execution", Path = projectRoot }] });
        new ProjectKnowledge(state, config, events).Save(new()
        {
            ProjectId = Project, CortexServerId = "cortex", ReadNamespaces = [Space], WriteNamespace = Space,
            AutomaticRetrieval = false, AutomaticContinuity = false, RequireKnowledgeApproval = false
        });
        state.Put("model", "labeltrim-script", new ModelRecord
        {
            Id = "labeltrim-script", Name = "Scripted fixture; never loaded",
            Path = Path.Combine(root, "never-loaded.gguf"), ContextTokens = 16384, MaximumContextTokens = 16384,
            RecommendedContextTokens = 16384, AutomaticContextSizing = false
        });
        var lead = Profile("labeltrim-lead", "lead");
        lead.AllowedTools.AddRange(["mcp.cortex.cortex_task", "mcp.cortex.cortex_read"]);
        lead.Capabilities.AddRange(["mcp.cortex", "cortex.write"]);
        var worker = Profile("labeltrim-worker", "helper");
        worker.PluginSettings[CoordinationWorkflowBinding.SettingsKey] = CerebralJson.Element(new
        {
            schemaVersion = 1, definitionId = ProgrammingTaskWorkflowAdapter.Id,
            definitionVersion = ProgrammingTaskWorkflowAdapter.Version, input
        });
        state.Put("agent", lead.Id, lead); state.Put("agent", worker.Id, worker);
        AgentProfile Profile(string id, string role) => new()
        {
            Id = id, Revision = 1, Name = id, Purpose = "One declared CPU-only LabelTrim task", Role = role,
            ModelId = "labeltrim-script", FollowsDefaultModel = false, FollowsModelBudgets = false,
            ContextTokens = 16384, ResponseTokens = 1024, AutomaticCompaction = false,
            MaxSteps = 96, MaxSeconds = 180, AllowedRoots = [projectRoot],
            AllowedTools = ["file.read", "file.edit", "process.run"],
            Capabilities = ["diagnostics", "filesystem.read", "filesystem.write", "process.execute"]
        };
        await using var native = new ToolDispatcher(() => nativeSettings, stateDirectory: Path.Combine(root, "authorization"));
        var described = await backendCall("fixture.describe", CerebralJson.Element(new { @namespace = Space }), deadline.Token);
        if (described.ValueKind != JsonValueKind.Array || described.GetArrayLength() != 2)
            throw new InvalidDataException("The actual fixed task/read descriptor set changed.");
        var normalize = typeof(ToolDispatcher).GetMethod("CortexDescriptor", BindingFlags.Static | BindingFlags.NonPublic,
            binder: null, types: [typeof(ToolDescriptor)], modifiers: null)
            ?? throw new MissingMethodException("The production Cortex descriptor transformation changed.");
        var descriptors = described.EnumerateArray().Select(item => (ToolDescriptor)normalize.Invoke(null,
            [new ToolDescriptor("mcp.cortex." + item.GetProperty("name").GetString(),
                item.GetProperty("description").GetString()!, item.GetProperty("inputSchema").Clone(), "mcp.cortex")])!).ToArray();
        if (!descriptors.Select(item => item.Name).Order(StringComparer.Ordinal).SequenceEqual(
            new[] { "mcp.cortex.cortex_read", "mcp.cortex.cortex_task" }))
            throw new InvalidDataException("The fixed Cortex descriptor names changed.");
        var controlled = new TaskWorkflowInterfaceChecks.ControlledMcp(backendCall, descriptors);
        var transport = new LabelTrimTools(native, controlled);
        var engineRoot = Path.Combine(root, "Engines");
        EngineHostTests.Pack(engineRoot, "A", true);
        await using var engine = new EngineController(engineRoot, Path.Combine(root, "EngineState"));
        await engine.InitializeAsync();
        WorkerWorkflows? host = null; CollaborationService? collaboration = null;
        var scripts = new LabelTrimModels(sourcePath, HashText(InitialSource));
        var effects = new WorkerWorkflowEffects(state, config, scripts, transport, workflowHost: () => host!)
            { OwnedCoordinationService = () => collaboration ?? throw new InvalidOperationException("The owned service is not composed.") };
        host = new WorkerWorkflows(state, config, events,
            [new ConversationWorkflowModule(), effects, new TaskWorkflowInterfaceChecks.ProgrammingHarnessModule()],
            [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []),
                new("pegasus.programming", ProgrammingTaskWorkflowAdapter.Version, true, [])], transport, engine: engine);
        await using var ownedHost = host;
        transport.Host = host;
        await using var unusedRuntime = new ModelRuntime(state, config.Get, events);
        using var scheduler = new JobScheduler(state, config, new NeverExecutor(), unusedRuntime, events,
            NullLogger<JobScheduler>.Instance, host);
        var collaborationStore = new CollaborationStore(host.Journal);
        var communication = new ConversationCommunicationStore(host.Journal);
        collaboration = new CollaborationService(collaborationStore,
            new WorkerCollaborationWorkflowGateway(host, scheduler, collaborationStore),
            new StoreCollaborationCommunicationGate(communication), events, communication);
        var main = await host.SubmitAsync(new("labeltrim-main", "labeltrim-main-chat", lead.Id,
            ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
            "Coordinate the fresh declared LabelTrim task.", null, CerebralJson.Element(new { projectId = Project })), null, deadline.Token);
        var coordinated = await Invoke(main.Id, WorkerWorkflowEffects.OwnedCoordinateCommand,
            CerebralJson.Element(new { requestId = "labeltrim-coordinate", instruction = "Coordinate one declared LabelTrim repair." }));
        var coordinateBody = CerebralJson.Read<WorkerWorkflowEffects.ToolData>(coordinated.Data!.Value);
        using var coordinateJson = JsonDocument.Parse(coordinateBody.Content);
        var coordinator = host.Store.Get(coordinateJson.RootElement.GetProperty("targetRunId").GetString()!);
        var member = host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!;
        Check(member.MainConversationId == main.Submission.ConversationId && member.Role == "coordinator",
            "actual saved Main action creates its owned Coordinator");
        var dispatcher = new CommandDispatcher(state, config, unusedRuntime, scheduler, native, events,
            workflows: host, collaboration: collaboration);
        var planId = "labeltrim-plan-" + Guid.NewGuid().ToString("N");
        var taskId = "labeltrim-task-" + Guid.NewGuid().ToString("N");
        CerebralTaskDefinition Definition(string kind, string? parent, long order) =>
            new(Project, planId, member.ConversationId, kind,
                "Repair the declared source once; actual current build/check and original journal are required; review remains separate.",
                parent, order);
        CerebralTaskCoordinate New(string id) => new(Space, "task", id, 0);
        await Act(new("labeltrim-create-plan", "create", New(planId), Definition("plan", null, 0),
            Title: "Fresh LabelTrim execution", Content: "Synthetic CPU-only programming acceptance."));
        var task = await Act(new("labeltrim-create-task", "create", New(taskId), Definition("task", planId, 0),
            Title: "Trim both ends of labels", Content: "Baseline TRIM_FAILED; one source repair must produce TRIM_OK."));
        var catalog = await Invoke(coordinator.Id, WorkerWorkflowEffects.CatalogCommand,
            CerebralJson.Element(new WorkerWorkflowEffects.CatalogArguments()));
        var selected = catalog.Data!.Value.Deserialize<WorkerWorkflowEffects.CatalogData>(CerebralJson.Options)!
            .Helpers!.Single(item => item.Id == worker.Id);
        var delegation = await Invoke(coordinator.Id, WorkerWorkflowEffects.DelegateCommand,
            CerebralJson.Element(new { assignments = new[]
            {
                new WorkerWorkflowEffects.AgentAssignment(selected.Id, selected.Revision,
                    "Execute only the immutable LabelTrim input plan, read before editing, and return actual evidence.")
                    { Task = task.Task, WorkerName = "LabelTrim CPU worker" }
            } }));
        var childId = delegation.Data!.Value.GetProperty("runIds")[0].GetString()!;
        transport.WorkerRunId = childId;
        var admitted = host.Store.Get(childId);
        var accepted = admitted.Submission.SettingsSnapshot.Clone();
        var binding = admitted.Submission.AgentTaskBinding!;
        Check(admitted.Submission.DefinitionId == ProgrammingTaskWorkflowAdapter.Id &&
            binding.WorkerRunId == childId && binding.AttemptId == childId &&
            binding.FullTask.RecordId == taskId && binding.CoordinatorRunId == coordinator.Id,
            "actual delegate freezes the exact task, attempt, run and Coordinator binding");
        var frozen = WorkerExecutionSnapshot.Read(accepted);
        Check(!frozen.Profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal) &&
            frozen.AllowedRoots.SequenceEqual([projectRoot]) && frozen.Tools.Any(item => item.Name == "process.run"),
            "worker accepts its real native catalog/root ceilings without a Cortex write grant");
        Task<WorkflowRun>? execution = null;
        try
        {
            execution = host.Runtime.RunAsync(childId, deadline.Token);
            // Await the ORIGINAL execution. No outer wait abandons a running tool
            // or returns success to the bridge while that tool is unsettled.
            var terminal = await execution;
            Check(terminal.Status == WorkflowStatus.Completed && terminal.IsTerminal &&
                terminal.Effect?.State != WorkflowEffectState.Unknown && clock.Elapsed < TimeSpan.FromSeconds(180),
                "actual task-repair Runtime completes inside its accepted budget");
            Check(JsonElement.DeepEquals(terminal.Submission.SettingsSnapshot, accepted),
                "accepted settings snapshot stays unchanged");
            Check(terminal.Submission.AgentTaskBinding == binding,
                "immutable task binding stays unchanged");
            Check(JsonElement.DeepEquals(CerebralJson.Element(config.Get()), originalSettings),
                "host settings stay unchanged");
            Check(JsonElement.DeepEquals(CerebralJson.Element(nativeSettings.Executables), nativeCeilings),
                "native executable ceilings stay unchanged");
            var local = terminal.Result!.Value;
            Check(local.GetProperty("state").GetString() == "awaitingCoordinatorSubmission" &&
                !local.GetProperty("accepted").GetBoolean(), "local completion remains unaccepted");
            var proof = local.GetProperty("programmingResult");
            Check(proof.GetProperty("baselineBuild").GetProperty("exitCode").GetInt32() == 0 &&
                proof.GetProperty("baselineCheck").GetProperty("exitCode").GetInt32() == 1 &&
                proof.GetProperty("mutationEffects").GetArrayLength() == 1,
                "actual baseline and exactly one admitted edit precede fresh verification");
            foreach (var key in new[] { "baselineBuild", "baselineCheck", "currentBuild", "currentCheck" })
            {
                var fact = proof.GetProperty(key); var effectId = fact.GetProperty("effectId").GetString()!;
                var original = host.Store.GetEffectResult(childId, effectId);
                var data = original.Data ?? throw new InvalidDataException("Original effect data is unavailable.");
                var tool = CerebralJson.Read<WorkerWorkflowEffects.ToolData>(data);
                Check(original.State == WorkflowEffectState.Succeeded && HashText(data.GetRawText()) ==
                    fact.GetProperty("resultSha256").GetString() && tool.Evidence is { ProviderId: "cerebral.process" } evidence &&
                    evidence.RequestId == effectId && evidence.ExitCode == fact.GetProperty("exitCode").GetInt32() &&
                    !tool.Truncated && !tool.FollowUpRequired,
                    key + " is the original complete native process result");
            }
            Check(transport.Reads > 0 && transport.Edits == 1 && transport.Builds == 2 && transport.Checks == 2 &&
                scripts.Preparations is > 0 and <= 4 && controlled.SubmitCalls == 0 && !native.FullAccessActive,
                "real scoped tools executed exactly one edit/two builds/two checks before any task submission");
            var submission = await Act(new("labeltrim-submit-terminal", "submit", binding.FullTask,
                TargetRunId: terminal.Id, ExpectedTargetRunRevision: terminal.Revision,
                Note: "Actual native LabelTrim build/check and original engine journal; scripted decisions, controlled Cortex transport."));
            Check(submission.State == "pendingReview" && !submission.Accepted && submission.Submission is not null &&
                controlled.SubmitCalls == 1, "Coordinator submits the exact terminal revision for separate review");
            var exact = await Owner<CerebralTaskRead>("collaboration.workflow.read",
                new { coordinatorRunId = coordinator.Id, task = submission.Task });
            Check(exact.Item.AttemptId == binding.AttemptId && exact.Item.Evidence.Count == 1 &&
                exact.Item.SubmittedTask == submission.Submission &&
                exact.Item.Evidence[0].Task == binding.FullTask && exact.Item.Evidence[0].Availability == "available",
                "actual Core/MCP exact read retains the original task-attempt runtime evidence");
            Check(await File.ReadAllTextAsync(sourcePath, deadline.Token) ==
                InitialSource.Replace("value.TrimStart()", "value.Trim()", StringComparison.Ordinal) &&
                await File.ReadAllTextAsync(Path.Combine(projectRoot, "LabelTrim.csproj"), deadline.Token) == projectText &&
                await File.ReadAllTextAsync(Path.Combine(projectRoot, "NuGet.Config"), deadline.Token) == restoreConfig,
                "only the declared source changed and offline restore configuration stayed fixed");
            await File.WriteAllTextAsync(Path.Combine(root, "labeltrim.summary.json"), CerebralJson.Element(new
            {
                evidenceTier = "real native file/compiler/process; scripted model decisions; controlled Cortex Core/MCP",
                runId = terminal.Id, runRevision = terminal.Revision, task = submission.Task,
                binding.AttemptId, submission = submission.Submission, state = submission.State, accepted = false,
                buildEffectId = proof.GetProperty("currentBuild").GetProperty("effectId").GetString(),
                checkEffectId = proof.GetProperty("currentCheck").GetProperty("effectId").GetString(),
                sourceManifestSha256 = proof.GetProperty("sourceManifestSha256").GetString(),
                transitions = terminal.Steps, scriptedGenerations = scripts.Preparations,
                transport.Reads, transport.Edits, transport.Builds, processChecks = transport.Checks, assertions = checks
            }).GetRawText(), new UTF8Encoding(false), deadline.Token);
            return checks;
        }
        finally
        {
            if (execution is { IsCompleted: false })
            {
                await deadline.CancelAsync();
                // A missed drain budget is a failure, never a force-free. Keep
                // waiting for only the original execution before disposing providers.
                var drain = await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(20)));
                if (drain != execution)
                {
                    Console.Error.WriteLine("LabelTrim original execution exceeded its drain budget; awaiting settlement; evidence retained.");
                    try { await execution; } catch { /* Its original outcome is already retained by the engine. */ }
                    throw new InvalidOperationException("The original LabelTrim runtime exceeded its drain budget.");
                }
                await execution;
            }
            Console.WriteLine("LabelTrim original Worker source/journal retained: " + root);
        }

        async Task<WorkflowCommandResult> Invoke(string runId, string commandId, JsonElement args)
        {
            var handler = effects.Commands.Single(item => item.Descriptor.Id == commandId && item.Descriptor.Version == 1);
            WorkflowSchema.Validate(args, handler.Descriptor.InputSchema);
            var current = host.Store.TryClaim(runId) ?? throw new InvalidOperationException("The original owner run could not be claimed.");
            current = host.Store.ApplyStep(runId, current.Revision,
                new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(commandId, 1, args)), handler.Descriptor);
            current = host.Store.DispatchEffect(runId, current.Revision);
            var elapsed = Stopwatch.StartNew();
            var result = await handler.ExecuteAsync(new(current.Effect!.Id, current.Submission, args) { RunId = runId }, deadline.Token);
            host.Store.CompleteEffect(runId, current.Effect.Id, result, elapsed.ElapsedMilliseconds);
            if (result.State != WorkflowEffectState.Succeeded || result.Data is null)
                throw new InvalidOperationException("The original owned command failed or is unresolved: " + commandId);
            return result;
        }
        async Task<T> Owner<T>(string operation, object args)
        {
            var result = await dispatcher.ExecuteAsync(new(operation, CerebralJson.Element(args)), deadline.Token);
            if (!result.Success) throw new InvalidOperationException("The original owner operation failed or is unresolved: " + operation);
            return CerebralJson.Read<T>(result.Data);
        }
        Task<CerebralTaskWorkflowReceipt> Act(CerebralTaskWorkflowRequest request) =>
            Owner<CerebralTaskWorkflowReceipt>("collaboration.workflow.execute", new { sourceRunId = coordinator.Id, request });
    }

    private sealed class LabelTrimTools(ToolDispatcher native, TaskWorkflowInterfaceChecks.ControlledMcp cortex) : IToolDispatcher
    {
        public WorkerWorkflows? Host { get; set; }
        public string? WorkerRunId { get; set; }
        public int Reads, Edits, Builds, Checks;
        public async Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token)
        {
            var builtins = await native.ListAsync(profile, token);
            return [.. builtins, .. cortex.Descriptors.Where(item => profile.AllowedTools.Contains(item.Name, StringComparer.Ordinal) &&
                profile.Capabilities.Contains(item.Capability, StringComparer.Ordinal))];
        }
        public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        {
            if (call.Name is "mcp.cortex.cortex_task" or "mcp.cortex.cortex_read")
                return await cortex.ExecuteAsync(call, context, token);
            if (call.Name is not ("file.read" or "file.edit" or "process.run"))
                throw new UnauthorizedAccessException("The fixed LabelTrim transport does not own that tool.");
            var original = WorkerRunId is { } id ? Host?.Store.Get(id) : null;
            if (original is null) throw new UnauthorizedAccessException("The actual host run is unavailable.");
            if (original.Submission.DefinitionId != ProgrammingTaskWorkflowAdapter.Id ||
                original.Submission.RequestId != context.JobId || original.Submission.ConversationId != context.SessionId ||
                original.Effect?.Id != context.EffectId ||
                original.Submission.AgentTaskBinding?.WorkerRunId != original.Id || !context.EnforceProfileScope)
                throw new UnauthorizedAccessException("The native tool does not belong to this exact dispatched programming attempt.");
            // Pass the ORIGINAL context unchanged. Standard current schema, profile,
            // path, executable and timeout admission remains authoritative.
            var result = await native.ExecuteAsync(call, context, token);
            if (call.Name == "file.read") Reads++;
            else if (call.Name == "file.edit") Edits++;
            else if (call.Arguments.GetProperty("arguments")[0].GetString() == "build") Builds++;
            else Checks++;
            return result;
        }
    }

    private sealed class LabelTrimModels(string sourcePath, string expectedSourceSha) : IModelRuntimeAdapter
    {
        public ModelAdapterDescriptor Descriptor { get; } = new("labeltrim-scripted", "1.0.0", ["text"]);
        public int Preparations;
        public Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (++Preparations > 4) throw new InvalidOperationException("The fixed scripted generation budget is exhausted.");
            var response = Preparations == 1 ? CerebralJson.Element(new
            {
                action = "tool", name = "file.edit", arguments = new
                {
                    path = sourcePath, expectedSha256 = expectedSourceSha,
                    oldText = "value.TrimStart()", newText = "value.Trim()"
                }
            }).GetRawText() : """{"action":"done","summary":"One scoped trim edit; use actual staged verification."}""";
            return Task.FromResult<IPreparedModelGeneration>(new Prepared(request, response));
        }
        private sealed class Prepared(ModelGenerationRequest request, string response) : IPreparedModelGeneration
        {
            public PreparedModelMetadata Metadata { get; } = new("fixture", "labeltrim-scripted", "1.0.0",
                request.ModelId, 42, request.ContextLimit, request.ResponseLimit, "deterministic fixture");
            public Task<ModelGenerationResult> GenerateAsync(Action<string>? onText, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new ModelGenerationResult(ModelGenerationFinish.Stop, response, 24, 42));
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
    private sealed class NeverExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("No legacy agent execution belongs in LabelTrim.");
    }
    private static string HashText(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string RequireAbsolute(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("An explicit absolute owned path is required.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    private static string RequireDotnet(string path)
    {
        var full = RequireAbsolute(path);
        ScopedFilePolicy.RejectLinks(full);
        if (!File.Exists(full) || !Path.GetFileName(full).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The explicitly allocated plain dotnet.exe is required.");
        return full;
    }
}
