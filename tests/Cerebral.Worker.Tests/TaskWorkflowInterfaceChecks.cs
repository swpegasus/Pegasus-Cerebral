using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Activation;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.Programming;
using Cerebral.Contracts.Models;
using Cerebral.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>One owner-interface/private SQLite flow over the actual temporary Cortex Core/MCP
/// callback. Local terminal work is controlled fixture data; no model, enrolled pipe or deployment proof.</summary>
public static class TaskWorkflowInterfaceChecks
{
    public const string Space = "project.cerebral-workflow-interface";
    private const string Project = "cerebral-workflow-interface";
    private const string FixtureAssemblyName = "PegasusCortex.Persistence.Sqlite.V2.Tests";
    private const string FixtureType = "Pegasus.Cortex.Persistence.Sqlite.V2.Tests.CerebralTaskWorkflowBridge";

    public static Task<int> RunWithFixtureAsync(string parent, string fixtureAssemblyPath, string expectedSha256) =>
        RunFixedFixtureAsync(parent, fixtureAssemblyPath, expectedSha256, progress: false, nativeObserver: null);

    internal static Task<int> RunProgrammingProcessWithFixtureAsync(string parent, string fixtureAssemblyPath,
        string expectedSha256, string absoluteDotnetExe, bool retentionControl = false) =>
        RunFixedFixtureAsync(parent, fixtureAssemblyPath, expectedSha256, progress: false, nativeObserver: null,
            programmingDotnetPath: absoluteDotnetExe, programmingRetentionControl: retentionControl);

    internal static Task<int> RunProgressWithFixtureAsync(string parent, string fixtureAssemblyPath, string expectedSha256,
        Func<JsonElement, Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task>? nativeObserver) =>
        RunFixedFixtureAsync(parent, fixtureAssemblyPath, expectedSha256, progress: true, nativeObserver);

    internal static Task<int> RunRetainedWithFixtureAsync(string parent, string fixtureAssemblyPath, string expectedSha256) =>
        RunFixedFixtureAsync(parent, fixtureAssemblyPath, expectedSha256, progress: false, nativeObserver: null, retained: true);

    // Fixed scenarios share only artifact custody and the actual owned Main/Coordinator entry.
    // Neither selector is a general test-loader or an execution-authority callback.
    private static async Task<int> RunFixedFixtureAsync(string parent, string fixtureAssemblyPath, string expectedSha256,
        bool progress, Func<JsonElement, Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task>? nativeObserver,
        bool retained = false, string? programmingDotnetPath = null, bool programmingRetentionControl = false)
    {
        if (programmingRetentionControl && programmingDotnetPath is null)
            throw new ArgumentException("The retention control belongs only to the fixed Programming mode.");
        if (programmingDotnetPath is not null && (retained || progress || nativeObserver is not null))
            throw new ArgumentException("The fixed Programming scenario cannot combine with another fixture mode.");
        if (!Path.IsPathFullyQualified(parent) || !Path.IsPathFullyQualified(fixtureAssemblyPath) ||
            expectedSha256.Length != 64 || !expectedSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Explicit absolute fixture paths and Root's freshly computed SHA-256 are required.");
        var fixedAssemblyName = retained ? "PegasusCortex.Mcp.Local.Tests" : FixtureAssemblyName;
        var fixedType = retained ? "Pegasus.Cortex.Mcp.Local.Tests.CerebralJobEvidenceBridge" : FixtureType;
        var fixture = Path.GetFullPath(fixtureAssemblyPath);
        ScopedFilePolicy.RejectLinks(fixture);
        if (Path.GetFileName(fixture) != fixedAssemblyName + ".dll")
            throw new InvalidDataException("The exact fixed Cortex test-support assembly is required.");
        using var custody = new FileStream(fixture, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!Convert.ToHexString(SHA256.HashData(custody)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase) ||
            AssemblyName.GetAssemblyName(fixture).Name != fixedAssemblyName)
            throw new InvalidDataException("The selected test-support artifact identity or hash changed.");
        // Fixed test artifact only. Standard BCL LoadFrom resolution; no custom resolver,
        // plugin search, production dependency or authority derived from this file hash.
        var assembly = Assembly.LoadFrom(fixture);
        if (assembly.GetName().Name != fixedAssemblyName ||
            !Path.GetFullPath(assembly.Location).Equals(fixture, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Another test-support assembly was already loaded.");
        var type = assembly.GetType(fixedType, throwOnError: true)!;
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        var signature = typeof(Func<Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task>);
        var method = methods.SingleOrDefault(item => item.Name == "RunWithSessionAsync" &&
            item.ReturnType == typeof(Task) && item.GetParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual(new[] { typeof(string), signature }));
        if (method is null || methods.Length != 1)
            throw new InvalidDataException("The fixed public fixture signature changed.");
        Directory.CreateDirectory(parent); ScopedFilePolicy.RejectLinks(parent);
        var count = 0;
        Func<Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task> scenario =
            async callback =>
            {
                count = programmingDotnetPath is null
                    ? await RunFixedSessionAsync(parent, callback, progress, nativeObserver, retained)
                    : programmingRetentionControl
                        ? await ProgrammingTaskProcessInterfaceChecks.RunRetentionControlAsync(callback)
                        : await ProgrammingTaskProcessInterfaceChecks.RunSessionAsync(parent, callback, programmingDotnetPath);
            };
        var task = method.Invoke(null, [Path.GetFullPath(parent), scenario]) as Task ??
            throw new InvalidDataException("The fixed fixture did not return its session task.");
        await task.ConfigureAwait(false);
        return count;
    }

    public static Task<int> RunAsync(string parent,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> backendMcpCall) =>
        RunFixedSessionAsync(parent, backendMcpCall, progress: false, nativeObserver: null);

    private static async Task<int> RunFixedSessionAsync(string parent,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> backendMcpCall, bool progress,
        Func<JsonElement, Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task>? nativeObserver, bool retained = false)
    {
        var Space = retained ? TaskRetainedEvidenceInterfaceChecks.Space : TaskWorkflowInterfaceChecks.Space;
        var Project = retained ? TaskRetainedEvidenceInterfaceChecks.Project : TaskWorkflowInterfaceChecks.Project;
        if (!Path.IsPathFullyQualified(parent)) throw new ArgumentException("An absolute private fixture parent is required.");
        var canonicalParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        ScopedFilePolicy.RejectLinks(canonicalParent);
        var leaf = "task-workflow-interface-" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(canonicalParent, leaf);
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("The unique fixture root already exists.");
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool condition, string name)
        { if (!condition) throw new InvalidOperationException("Task workflow interface: " + name); checks++; }
        Exception? primaryFailure = null;
        try
        {
            string? sourceTarget = null;
            if (retained)
            {
                var target = await backendMcpCall("fixture.target", CerebralJson.Element(new { @namespace = Space }), default);
                sourceTarget = TaskRetainedEvidenceInterfaceChecks.ReadTarget(target, canonicalParent);
            }
            var state = new StateStore(Path.Combine(root, "state"));
            var config = new Configuration(state); var events = new EventHub();
            var settings = config.Get(); settings.CortexNamespaces = [Space]; settings.CortexWriteNamespaces = [Space];
            settings.McpServers = [new() { Id = "cortex", Executable = Environment.ProcessPath!, Enabled = true }];
            config.Save(settings);
            state.Put("navigation", "sidebar", new NavigationState
                { Nodes = [new() { Id = Project, Kind = "project", Title = "Controlled interface fixture", Path = root }] });
            new ProjectKnowledge(state, config, events).Save(new()
            { ProjectId = Project, CortexServerId = "cortex", ReadNamespaces = [Space], WriteNamespace = Space,
                AutomaticRetrieval = false, AutomaticContinuity = false, RequireKnowledgeApproval = false });
            state.Put("model", "fixture", new ModelRecord { Id = "fixture", Name = "Metadata only",
                Path = Path.Combine(root, "never-loaded.gguf"), ContextTokens = 8192, MaximumContextTokens = 8192 });
            var lead = new AgentProfile { Id = "lead", Role = "lead", Name = "Fixture preset", ModelId = "fixture",
                FollowsModelBudgets = false, ContextTokens = 8192, ResponseTokens = 512, AutomaticCompaction = false,
                MaxSteps = 128, AllowedRoots = [root], AllowedTools = ["mcp.cortex.cortex_task", "mcp.cortex.cortex_read", "file.read", "file.edit", "process.run"],
                Capabilities = ["diagnostics", "mcp.cortex", "cortex.write", "filesystem.read", "filesystem.write", "process.execute"] };
            var helper = new AgentProfile { Id = "helper", Revision = 1, Role = "helper", Name = "Fixture worker preset",
                ModelId = "fixture", FollowsModelBudgets = false, ContextTokens = 8192, ResponseTokens = 512,
                AutomaticCompaction = false, MaxSteps = 128, AllowedRoots = [root], AllowedTools = [], Capabilities = ["diagnostics"] };
            if (retained)
            {
                lead.AllowedRoots = [root, sourceTarget!];
                lead.AllowedTools.Add("mcp.cortex.cortex_knowledge");
                lead.AllowedTools.Add("file.list");
                helper.AllowedRoots = [root, sourceTarget!]; helper.AllowedTools = ["file.list"];
                helper.Capabilities = ["diagnostics", "filesystem.read"];
            }
            var programmingProducer = ProgrammingStagedWorkflowPolicyTests.CreateTaskInterfaceProducer(
                Path.Combine(root, "programming-producer"));
            var programmingProfile = new AgentProfile { Id = "programming-helper", Revision = 1, Role = "helper",
                Name = "Controlled Programming producer", ModelId = "fixture", FollowsModelBudgets = false,
                ContextTokens = 8192, ResponseTokens = 512, AutomaticCompaction = false, MaxSteps = 128,
                AllowedRoots = [root], AllowedTools = ["file.read", "file.edit", "process.run"],
                Capabilities = ["diagnostics", "filesystem.read", "filesystem.write", "process.execute"] };
            programmingProfile.PluginSettings[CoordinationWorkflowBinding.SettingsKey] = CerebralJson.Element(new
                { schemaVersion = 1, definitionId = ProgrammingTaskWorkflowAdapter.Id,
                    definitionVersion = ProgrammingTaskWorkflowAdapter.Version, input = programmingProducer.Input });
            state.Put("agent", lead.Id, lead); state.Put("agent", helper.Id, helper);
            state.Put("agent", programmingProfile.Id, programmingProfile);
            await using var ordinaryTools = new ToolDispatcher(config.Get, stateDirectory: Path.Combine(root, "authorization"));
            // This profile has no MCP capability: discovery obtains only existing built-in
            // schemas and cannot start the configured placeholder provider or execute tools.
            var builtinDescriptors = await ordinaryTools.ListAsync(programmingProfile, default);
            var programmingTools = new[] { "file.read", "file.edit", "process.run" }
                .Select(name => builtinDescriptors.Single(item => item.Name == name)).ToArray();
            var actualDescriptors = await backendMcpCall("fixture.describe", CerebralJson.Element(new { @namespace = Space }), default);
            if (actualDescriptors.ValueKind != JsonValueKind.Array || actualDescriptors.GetArrayLength() != (retained ? 3 : 2))
                throw new InvalidDataException("The fixed helper must return the actual two production task/read descriptors.");
            var descriptors = actualDescriptors.EnumerateArray().Select(item =>
                new ToolDescriptor("mcp.cortex." + item.GetProperty("name").GetString(),
                    item.GetProperty("description").GetString()!, item.GetProperty("inputSchema").Clone(), "mcp.cortex")).ToArray();
            if (!descriptors.Select(item => item.Name).Order(StringComparer.Ordinal)
                .SequenceEqual(retained ? new[] { "mcp.cortex.cortex_knowledge", "mcp.cortex.cortex_read", "mcp.cortex.cortex_task" }
                    : new[] { "mcp.cortex.cortex_read", "mcp.cortex.cortex_task" }))
                throw new InvalidDataException("The actual fixture descriptor names changed.");
            if (progress || retained)
            {
                // Use the ACTUAL production catalog transformation at admission and every
                // controlled current-descriptor check; raw backend32 is not host admission.
                var normalize = typeof(ToolDispatcher).GetMethod("CortexDescriptor", BindingFlags.Static | BindingFlags.NonPublic,
                    binder: null, types: [typeof(ToolDescriptor)], modifiers: null)
                    ?? throw new MissingMethodException("The exact Cortex descriptor transformation changed.");
                descriptors = descriptors.Select(descriptor =>
                {
                    try { return (ToolDescriptor)normalize.Invoke(null, [descriptor])!; }
                    catch (TargetInvocationException error) when (error.InnerException is not null)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                        throw;
                    }
                }).ToArray();
            }
            ToolDescriptor[] sourceTools = retained ? (await ordinaryTools.ListAsync(helper, default)).Where(item => item.Name == "file.list").ToArray() : [];
            if (retained && sourceTools.Length != 1) throw new InvalidDataException("The actual built-in file.list descriptor is required.");
            var transport = new ControlledMcp(backendMcpCall, [.. descriptors, .. programmingTools, .. sourceTools]);
            var engineRoot = Path.Combine(root, "Engines");
            EngineHostTests.Pack(engineRoot, "A", true, assetDirectory: progress
                ? Path.GetDirectoryName(typeof(TaskProgressInterfaceChecks).Assembly.Location) : null);
            await using var engine = new EngineController(engineRoot, Path.Combine(root, "EngineState"));
            await engine.InitializeAsync();
            WorkerWorkflows? host = null; CollaborationService? collaboration = null;
            var effects = new WorkerWorkflowEffects(state, config, new NoModels(), transport, workflowHost: () => host!)
                { OwnedCoordinationService = () => collaboration ?? throw new InvalidOperationException("The fixture collaboration service is not composed.") };
            host = new WorkerWorkflows(state, config, events, [new ConversationWorkflowModule(), effects, new ProgrammingHarnessModule()],
                [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []),
                    new("pegasus.programming", ProgrammingTaskWorkflowAdapter.Version, true, [])],
                transport, engine: engine);
            var main = await host.SubmitAsync(new("interface-main", "interface-main-chat", lead.Id,
                ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                "Exercise controlled exact task metadata through the shared owner interface.", null,
                retained ? CerebralJson.Element(new { projectId = Project, workingDirectory = sourceTarget })
                    : CerebralJson.Element(new { projectId = Project })), null, default);
            await using var unusedRuntime = new ModelRuntime(state, config.Get, events);
            using var scheduler = new JobScheduler(state, config, new NoExecutor(), unusedRuntime, events,
                NullLogger<JobScheduler>.Instance, host);
            var collaborationStore = new CollaborationStore(host.Journal);
            var communication = new ConversationCommunicationStore(host.Journal);
            collaboration = new CollaborationService(collaborationStore,
                new WorkerCollaborationWorkflowGateway(host, scheduler, collaborationStore),
                new StoreCollaborationCommunicationGate(communication), events, communication);
            // Enter through the same saved native Main action as the product. The service
            // establishes current owned-route authorization and the actual collaboration
            // attempt; no approved permission row or service-caller label is fabricated.
            var coordinate = effects.Commands.Single(item => item.Descriptor.Id == WorkerWorkflowEffects.OwnedCoordinateCommand);
            var coordinateArguments = CerebralJson.Element(new { requestId = "interface-owned-coordinate",
                instruction = "Coordinate the same bounded controlled metadata flow." });
            main = host.Store.TryClaim(main.Id)!;
            main = host.Store.ApplyStep(main.Id, main.Revision, new(WorkflowContract.EmptyObject,
                new InvokeWorkflowCommand(coordinate.Descriptor.Id, 1, coordinateArguments)), coordinate.Descriptor);
            main = host.Store.DispatchEffect(main.Id, main.Revision);
            var coordinateClock = System.Diagnostics.Stopwatch.StartNew();
            var coordinateResult = await coordinate.ExecuteAsync(new(main.Effect!.Id, main.Submission, coordinateArguments)
                { RunId = main.Id }, default);
            coordinateClock.Stop();
            if (coordinateResult.State != WorkflowEffectState.Succeeded || coordinateResult.Data is not { } coordinateData)
                throw new InvalidOperationException("Actual owned coordination failed: " + coordinateResult.Error);
            var coordinateReceipt = CerebralJson.Read<WorkerWorkflowEffects.ToolData>(coordinateData);
            using var coordinateBody = JsonDocument.Parse(coordinateReceipt.Content);
            var coordinator = host.Store.Get(coordinateBody.RootElement.GetProperty("targetRunId").GetString()!);
            var member = host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!;
            var actualAttempt = collaborationStore.Get(coordinateBody.RootElement.GetProperty("taskId").GetString()!);
            Check(actualAttempt.AttemptId == coordinator.Id && actualAttempt.TargetRunId == coordinator.Id &&
                actualAttempt.SourceRunId == main.Id && member.Role == "coordinator" &&
                member.MainConversationId == main.Submission.ConversationId,
                "actual saved Main-owned action establishes its current owned Coordinator route and collaboration attempt");
            main = host.Store.CompleteEffect(main.Id, main.Effect.Id, coordinateResult, coordinateClock.ElapsedMilliseconds);
            var dispatcher = new CommandDispatcher(state, config, unusedRuntime, scheduler, ordinaryTools, events,
                workflows: host, collaboration: collaboration);

            async Task<CommandResult> Call(string operation, object args, string? profile = null) =>
                await dispatcher.ExecuteAsync(new(operation, CerebralJson.Element(args), profile));
            async Task<T> Ok<T>(string operation, object args)
            {
                var result = await Call(operation, args);
                if (!result.Success) throw new InvalidOperationException(operation + ": " + result.Error +
                    "; Coordinator effect state=" + host.Store.Get(coordinator.Id).Effect?.State +
                    "; effect error=" + host.Store.Get(coordinator.Id).Effect?.Error);
                return CerebralJson.Read<T>(result.Data);
            }
            async Task<CerebralTaskWorkflowReceipt> Act(CerebralTaskWorkflowRequest request) =>
                await Ok<CerebralTaskWorkflowReceipt>("collaboration.workflow.execute", new { sourceRunId = coordinator.Id, request });

            if (retained)
            {
                var retainedChecks = await TaskRetainedEvidenceInterfaceChecks.RunSessionAsync(host, effects, dispatcher,
                    ordinaryTools, transport, coordinator, member, backendMcpCall, state, config, sourceTarget!,
                    (task, optIn) => Delegate(task, selectCopies: optIn), Complete);
                return checks + retainedChecks;
            }
            if (progress)
            {
                var progressChecks = await TaskProgressInterfaceChecks.RunSessionAsync(host, effects,
                    dispatcher, ordinaryTools, transport, coordinator, member, main.Submission.ConversationId, backendMcpCall,
                    task => Delegate(task), Complete, nativeObserver);
                return checks + progressChecks;
            }

            var discovered = await Call("sdk.discover", new { });
            Check(discovered.Success && discovered.Data.GetRawText().Contains("collaboration.workflow.read", StringComparison.Ordinal),
                "same headless discovery advertises the owner read route");
            Check(!(await Call("collaboration.workflow.instances", new { mainConversationId = main.Submission.ConversationId }, lead.Id)).Success,
                "a profile label cannot impersonate the owner interface");

            Check(await host.TaskWorkflow!.SupportsControlAsync(coordinator.Submission, default),
                "actual production descriptor actions/fields admit the current workflow family");
            transport.HideAtomicSchema = true;
            Check(!await host.TaskWorkflow.SupportsControlAsync(coordinator.Submission, default),
                "changed current provider action schema disables native workflow availability");
            transport.HideAtomicSchema = false;
            var acceptedSnapshot = WorkerExecutionSnapshot.Read(coordinator.Submission.SettingsSnapshot);
            Check(!host.TaskWorkflow.SupportsControl(coordinator.Submission with
                { SettingsSnapshot = CerebralJson.Element(acceptedSnapshot with
                    { Tools = acceptedSnapshot.Tools.Select(ControlledMcp.WithoutAtomic).ToArray() }) }),
                "older accepted action schema cannot advertise atomic next or workflow v1");

            var planId = "plan-" + Guid.NewGuid().ToString("N");
            var firstId = "task-" + Guid.NewGuid().ToString("N");
            var secondId = "task-" + Guid.NewGuid().ToString("N");
            CerebralTaskCoordinate New(string id) => new(Space, "task", id, 0);
            CerebralTaskDefinition Definition(string kind, string? parentId, long order) =>
                new(Project, planId, member.ConversationId, kind,
                    "Load exact controlled local terminal metadata; no executable or model proof is claimed.", parentId, order);
            var plan = await Act(new("create-plan", "create", New(planId), Definition("plan", null, 0),
                Title: "Interface plan", Content: "Actual typed metadata interface fixture."));
            var first = await Act(new("create-first", "create", New(firstId), Definition("task", planId, 0),
                Title: "First controlled task", Content: "Produce a controlled terminal result for protocol verification."));
            var second = await Act(new("create-second", "create", New(secondId), Definition("task", planId, 1),
                Title: "Dependent controlled task", Content: "This must wait for exact first-task acceptance."));
            second = await Act(new("depend-second", "dependencyAdd", second.Task, DependencyId: firstId));
            Check(plan.State == "pending" && first.State == "pending" && second.State == "pending",
                "actual Cortex Core/MCP creates the plan/tasks and dependency through one owner interface");
            var page = await Ok<CerebralTaskPage>("collaboration.workflow.tasks",
                new { coordinatorRunId = coordinator.Id, @namespace = Space, limit = 32 });
            Check(page.Items.Any(item => item.Task.RecordId == firstId && !item.FullRecordLoaded) && !page.ProjectComplete,
                "task list remains a bounded searchable preview, never historical project completeness");

            var concurrentMember = host.OwnedContexts.Reserve(main.Submission.ConversationId, lead.Id, Project,
                helper.Id, ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                "worker", "Controlled pending transaction");
            bool BindControlledIntent(string attempt)
            {
                try
                {
                    host.OwnedContexts.BindPendingAdmission(concurrentMember, lead.Id, attempt, _ =>
                        state.Put("interface-pending-intent", attempt, new { attempt, concurrentMember.ContextId }));
                    return true;
                }
                catch (UnauthorizedAccessException) { return false; }
            }
            var races = await Task.WhenAll(Task.Run(() => BindControlledIntent("fixture-pending-a")),
                Task.Run(() => BindControlledIntent("fixture-pending-b")));
            var currentPending = host.OwnedContexts.Owner(concurrentMember.ConversationId)!;
            Check(races.Count(value => value) == 1 &&
                state.List<System.Text.Json.JsonElement>("interface-pending-intent").Count == 1 &&
                state.Get<System.Text.Json.JsonElement>("interface-pending-intent", currentPending.PendingAdmissionRunId!)
                    .GetProperty("attempt").GetString() == currentPending.PendingAdmissionRunId,
                "concurrent stale owner snapshots cannot overwrite a pending admission; marker and controlled immutable intent commit together");
            try
            {
                host.TaskWorkflow!.RequireReusableInstance(currentPending);
                throw new InvalidOperationException("An orphaned controlled marker was treated as reusable.");
            }
            catch (TaskWorkflowRecoveryException) { checks++; }

            async Task<WorkerWorkflowEffects.HelperEntry> SelectHelper(string profileId)
            {
                var current = host.Store.Get(coordinator.Id);
                if (current.Status == WorkflowStatus.Queued) current = host.Store.TryClaim(current.Id)!;
                var catalogHandler = effects.Commands.Single(item => item.Descriptor.Id == WorkerWorkflowEffects.CatalogCommand && item.Descriptor.Version == 1);
                var catalogArgs = CerebralJson.Element(new WorkerWorkflowEffects.CatalogArguments());
                current = host.Store.ApplyStep(current.Id, current.Revision,
                    new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(catalogHandler.Descriptor.Id, 1, catalogArgs)), catalogHandler.Descriptor);
                current = host.Store.DispatchEffect(current.Id, current.Revision);
                var catalogClock = System.Diagnostics.Stopwatch.StartNew();
                var catalogResult = await catalogHandler.ExecuteAsync(new(current.Effect!.Id, current.Submission, catalogArgs) { RunId = current.Id }, default);
                catalogClock.Stop();
                current = host.Store.CompleteEffect(current.Id, current.Effect.Id, catalogResult, catalogClock.ElapsedMilliseconds);
                Check(catalogResult.State == WorkflowEffectState.Succeeded && catalogResult.Data is not null,
                    "actual dispatched helper catalog is available before assignment; error=" + catalogResult.Error);
                var catalog = catalogResult.Data!.Value.Deserialize<WorkerWorkflowEffects.CatalogData>(CerebralJson.Options)!;
                return catalog.Helpers!.Single(item => item.Id == profileId);
            }
            async Task<WorkflowCommandResult> Delegate(CerebralTaskCoordinate task, string? contextId = null, string? name = null, bool next = false, AgentProfile? selectedProfile = null, bool selectCopies = false)
            {
                var selected = await SelectHelper((selectedProfile ?? helper).Id);
                var current = host.Store.TryClaim(coordinator.Id)!;
                var args = CerebralJson.Element(new { assignments = new[] { new WorkerWorkflowEffects.AgentAssignment(selected.Id, selected.Revision,
                    "Only the fixture's declared controlled task metadata; no tool or model execution.")
                    { Task = next ? null : task, NextTaskPlan = next ? task : null, WorkerContextId = contextId, WorkerName = name, SelectJobEvidenceBeforeSubmit = selectCopies } } });
                var handler = effects.Commands.Single(item => item.Descriptor.Id == WorkerWorkflowEffects.DelegateCommand);
                current = host.Store.ApplyStep(current.Id, current.Revision,
                    new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(handler.Descriptor.Id, 1, args)), handler.Descriptor);
                current = host.Store.DispatchEffect(current.Id, current.Revision);
                var delegateClock = System.Diagnostics.Stopwatch.StartNew();
                var result = await handler.ExecuteAsync(new(current.Effect!.Id, current.Submission, args) { RunId = current.Id }, default);
                delegateClock.Stop();
                host.Store.CompleteEffect(current.Id, current.Effect.Id, result, delegateClock.ElapsedMilliseconds);
                return result;
            }
            string Child(WorkflowCommandResult result) => result.Data!.Value.GetProperty("runIds")[0].GetString()!;
            WorkflowRun Complete(string id)
            {
                var current = host.Store.TryClaim(id)!;
                return host.Store.ApplyStep(id, current.Revision, new(WorkflowContract.EmptyObject,
                    new CompleteWorkflow(CerebralJson.Element(new { state = "controlledTerminalFixture", executionProof = false }))));
            }

            var delegated = await Delegate(first.Task, name: "Persistent inspector");
            var initialAttemptId = "child-" + host.Store.Get(coordinator.Id).Effect!.Id + "-0";
            Check(delegated.State == WorkflowEffectState.Succeeded,
                "actual native delegation claims before worker admission; state=" + delegated.State +
                "; error=" + delegated.Error + "; claimRetained=" + host.TaskWorkflow!.MayHaveClaimedTask(initialAttemptId) +
                "; nativeRunExists=" + (host.Store.TryGet(initialAttemptId) is not null));
            var firstRunId = Child(delegated); var firstRun = host.Store.Get(firstRunId);
            var binding = firstRun.Submission.AgentTaskBinding!;
            Check(binding.FullTask.RecordId == firstId && binding.AttemptId == firstRunId &&
                firstRun.Submission.AssignmentText is not null && !WorkerExecutionSnapshot.Read(firstRun.Submission.SettingsSnapshot).Profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal),
                "immutable exact task/attempt joins the actual worker without granting Cortex write");
            void ChangeControlledTerminalRevision(string id, long expected, long replacement)
            {
                // Negative fixture corruption only, within this disposable private engine DB.
                // It changes no effect/result and restores the exact revision after the assertion.
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = state.EngineDatabasePath, Pooling = false }.ToString());
                connection.Open(); using var update = connection.CreateCommand();
                update.CommandText = "UPDATE workflow_runs SET revision=$next,payload=json_set(payload,'$.revision',$next) WHERE id=$id AND revision=$expected;";
                update.Parameters.AddWithValue("$next", replacement); update.Parameters.AddWithValue("$id", id);
                update.Parameters.AddWithValue("$expected", expected);
                if (update.ExecuteNonQuery() != 1) throw new InvalidDataException("The controlled terminal revision changed unexpectedly.");
            }
            var firstCompleted = Complete(firstRunId);
            transport.BeforeReply = () => ChangeControlledTerminalRevision(firstRunId, firstCompleted.Revision, firstCompleted.Revision + 1);
            var submitted = await Act(new("submit-first", "submit", binding.FullTask,
                TargetRunId: firstRunId, ExpectedTargetRunRevision: firstCompleted.Revision));
            Check(submitted.State == "pendingReview" && !submitted.Accepted && submitted.Submission is not null,
                "Coordinator submits terminal worker evidence under its own grant, not a worker profile substitution");
            var savedObservation = state.Get<OwnedTaskWorkflow.Assignment>("owned-task-assignment", firstRunId)!;
            Check(savedObservation.SubmittedRunRevision == firstCompleted.Revision &&
                savedObservation.SubmittedProof!.Value.GetProperty("runRevision").GetInt64() == firstCompleted.Revision,
                "submission persists the exact pre-await observation rather than a newer post-await run revision");
            var full = await Ok<CerebralTaskRead>("collaboration.workflow.read",
                new { coordinatorRunId = coordinator.Id, task = submitted.Task });
            Check(full.ExactRevisionLoaded && full.Item.FullRecordLoaded && full.Item.Evidence.Count == 1 &&
                full.Item.Evidence[0].Task == binding.FullTask && full.Item.AttemptId == binding.AttemptId,
                "review loads the exact full task/submission and attempt evidence");
            try
            {
                Check(!(await Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id,
                    request = new CerebralTaskWorkflowRequest("later-revision-review", "reviewAccept", submitted.Task,
                        TargetRunId: firstRunId, ExpectedTargetRunRevision: firstCompleted.Revision + 1,
                        Note: "Same bare result on a later revision must not inherit original proof.",
                        VerifiedEvidenceIds: full.Item.Evidence.Select(item => item.EvidenceId).ToArray()) })).Success,
                    "a later terminal revision with unchanged result cannot reuse the submitted evidence envelope");
            }
            finally { ChangeControlledTerminalRevision(firstRunId, firstCompleted.Revision + 1, firstCompleted.Revision); }
            Check(!(await Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id,
                request = new CerebralTaskWorkflowRequest("wrong-evidence", "reviewAccept", submitted.Task,
                    TargetRunId: firstRunId, ExpectedTargetRunRevision: firstCompleted.Revision,
                    Note: "Wrong evidence must not accept.", VerifiedEvidenceIds: ["unrelated-evidence"]) })).Success,
                "wrong evidence cannot accept or release dependencies");
            ToolResult? actualClaimRejection = null;
            ControlledMcp.Captured? rejectedClaimCall = null;
            Exception? rejectionAssertionError = null;
            ToolResult RejectionCopy(Action<System.Text.Json.Nodes.JsonObject> change)
            {
                var original = actualClaimRejection ?? throw new InvalidDataException("The actual rejection has not been observed.");
                var node = System.Text.Json.Nodes.JsonNode.Parse(original.Content[original.Content.IndexOf('{')..])!.AsObject();
                change(node);
                return original with { Content = node.ToJsonString() };
            }
            transport.ObserveClaimRejection = (captured, receipt) =>
            {
                try
                {
                actualClaimRejection = receipt; rejectedClaimCall = captured;
                bool Recognized(ToolResult candidate, bool fresh = true) =>
                    host.TaskWorkflow!.IsFreshClaimRejection(captured.Args, captured.Context, candidate, fresh);
                Check(Recognized(receipt) && !Recognized(receipt, fresh: false),
                    "the actual bound rejection is recognized only on the fresh admission path");
                var invalid = new[]
                {
                    RejectionCopy(node => node["structuredContent"]!["rejection"]!["request"]!["idempotencyKey"] = "foreign-request"),
                    RejectionCopy(node => node["structuredContent"]!["effectiveNamespaces"]![0] = "project.foreign"),
                    RejectionCopy(node => node["structuredContent"]!.AsObject().Remove("rejection")),
                    RejectionCopy(node => node["structuredContent"]!["rejection"]!["outcome"] = "notApplied"),
                    RejectionCopy(node => node["structuredContent"]!["rejection"]!["keyReservedByThisCall"] = true),
                    RejectionCopy(node => node["structuredContent"]!["task"] = new System.Text.Json.Nodes.JsonObject()),
                    receipt with { Truncated = true }
                };
                Check(invalid.All(candidate => !Recognized(candidate)),
                    "foreign, unbound, naked, malformed, reserved-key, conflicting-payload and truncated rejections remain unconfirmed");
                using var actualEnvelope = JsonDocument.Parse(receipt.Content[receipt.Content.IndexOf('{')..]);
                var body = actualEnvelope.RootElement.GetProperty("structuredContent");
                var echo = body.GetProperty("rejection").GetProperty("request").GetRawText();
                var duplicateEcho = echo[..^1] + ",\"attemptId\":\"duplicate\"}";
                var duplicateBody = body.GetRawText().Replace(echo, duplicateEcho, StringComparison.Ordinal);
                Check(!Recognized(receipt with { Content = "{\"isError\":false,\"content\":[],\"structuredContent\":" + duplicateBody + "}" }),
                    "recursive duplicate request properties cannot establish a not-applied receipt");
                }
                catch (Exception error) { rejectionAssertionError = error; }
            };
            var blocked = await Delegate(second.Task);
            if (rejectionAssertionError is not null)
                throw new InvalidOperationException("The in-flight rejection assertions failed; the original response was retained unchanged.", rejectionAssertionError);
            Check(blocked.State != WorkflowEffectState.Succeeded,
                "atomic backend eligibility prevents dependent dispatch before review acceptance");
            var refusedAttempt = "child-" + host.Store.Get(coordinator.Id).Effect!.Id + "-0";
            Check(actualClaimRejection is not null && rejectedClaimCall is not null &&
                blocked.State == WorkflowEffectState.Failed && !host.TaskWorkflow!.MayHaveClaimedTask(refusedAttempt) &&
                host.Store.TryGet(refusedAttempt) is null,
                "a fresh exact producer rejection ends only this refused claim without an unknown parent or native dispatch; observed=" +
                (actualClaimRejection is not null) + "; state=" + blocked.State + "; error=" + blocked.Error +
                "; intent=" + state.Get<OwnedTaskWorkflow.Assignment>("owned-task-assignment", refusedAttempt)?.State);


            var persistent = host.OwnedContexts.Owner(firstRun.Submission.ConversationId)!;
            var independentTask = await Act(new("create-independent", "create", New("independent-" + Guid.NewGuid().ToString("N")),
                Definition("task", planId, 2), Title: "Independent during review", Content: "Controlled metadata only."));
            Check((await Delegate(independentTask.Task, persistent.ContextId)).State != WorkflowEffectState.Succeeded,
                "same participant cannot silently claim unrelated work while its earlier result awaits review");
            independentTask = await Act(new("authorize-independent", "authorizeIndependent", independentTask.Task,
                WorkerContextId: persistent.ContextId, Note: "Explicitly independent controlled task may proceed during review."));
            var independentDispatch = await Delegate(independentTask.Task, persistent.ContextId);
            Check(independentDispatch.State == WorkflowEffectState.Succeeded,
                "Coordinator-authorized independent work proceeds while the original task remains in review");
            var independentCompleted = Complete(Child(independentDispatch));
            var independentSubmit = await Act(new("submit-independent", "submit",
                independentCompleted.Submission.AgentTaskBinding!.FullTask, TargetRunId: independentCompleted.Id,
                ExpectedTargetRunRevision: independentCompleted.Revision));
            var independentFull = await Ok<CerebralTaskRead>("collaboration.workflow.read",
                new { coordinatorRunId = coordinator.Id, task = independentSubmit.Task });
            await Act(new("accept-independent", "reviewAccept", independentSubmit.Task,
                TargetRunId: independentCompleted.Id, ExpectedTargetRunRevision: independentCompleted.Revision,
                Note: "Exact independent controlled result inspected.",
                VerifiedEvidenceIds: independentFull.Item.Evidence.Select(item => item.EvidenceId).ToArray()));

            var changes = await Act(new("changes-first", "reviewChanges", submitted.Task, TargetRunId: firstRunId,
                ExpectedTargetRunRevision: firstCompleted.Revision, Note: "Deliberate fixture revision."));
            var revised = await Delegate(changes.Task, persistent.ContextId);
            Check(revised.State == WorkflowEffectState.Succeeded, "changes requested permits a deliberate fresh attempt");
            var revisedId = Child(revised); var revisedRun = host.Store.Get(revisedId);
            Check(revisedId != firstRunId && revisedRun.Submission.ConversationId == firstRun.Submission.ConversationId &&
                revisedRun.Submission.AgentTaskBinding!.AttemptId != binding.AttemptId,
                "persistent worker retains its context while the assignment receives a fresh exact attempt");
            Check(!(await Call("collaboration.workflow.lifecycle", new CerebralAgentLifecycleRequest(
                    main.Submission.ConversationId, persistent.ContextId, firstCompleted.Id, firstCompleted.Revision,
                    "leave", "An old terminal run must not retire the current worker."))).Success &&
                !(await Call("collaboration.workflow.lifecycle", new CerebralAgentLifecycleRequest(
                    main.Submission.ConversationId, persistent.ContextId, firstCompleted.Id, firstCompleted.Revision,
                    "stop", "An old terminal selector must not stop the current worker."))).Success &&
                !host.Store.Get(revisedId).IsTerminal && !host.OwnedContexts.Owner(revisedRun.Submission.ConversationId)!.Retired,
                "old terminal run A cannot stop or retire the same persistent context's current run B");
            var revisedCompleted = Complete(revisedId);
            var revisedSubmission = await Act(new("submit-revised", "submit", revisedRun.Submission.AgentTaskBinding!.FullTask,
                TargetRunId: revisedId, ExpectedTargetRunRevision: revisedCompleted.Revision));
            var revisedFull = await Ok<CerebralTaskRead>("collaboration.workflow.read",
                new { coordinatorRunId = coordinator.Id, task = revisedSubmission.Task });
            Check(!(await Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id,
                request = new CerebralTaskWorkflowRequest("stale-attempt-review", "reviewAccept", revisedSubmission.Task,
                    TargetRunId: firstRunId, ExpectedTargetRunRevision: firstCompleted.Revision,
                    Note: "Old attempt must not verify new evidence.", VerifiedEvidenceIds: revisedFull.Item.Evidence.Select(item => item.EvidenceId).ToArray()) })).Success,
                "old-attempt local evidence cannot accept the new submission");
            var accepted = await Act(new("accept-revised", "reviewAccept", revisedSubmission.Task, TargetRunId: revisedId,
                ExpectedTargetRunRevision: revisedCompleted.Revision, Note: "Exact controlled terminal metadata re-read.",
                VerifiedEvidenceIds: revisedFull.Item.Evidence.Select(item => item.EvidenceId).ToArray()));
            Check(accepted.Accepted && accepted.State == "accepted", "exact revised attempt acceptance is separate from submission");
            var dependent = await Delegate(second.Task);
            Check(dependent.State == WorkflowEffectState.Succeeded, "dependent worker is admitted only after accepted prerequisite");
            var dependentRun = host.Store.Get(Child(dependent));
            Check(dependentRun.Submission.ConversationId != firstRun.Submission.ConversationId &&
                host.OwnedContexts.Owner(dependentRun.Submission.ConversationId) is { Lifetime: "oneOff" },
                "unnamed one-off receives a fresh actual context rather than a persistent worker's history");

            Check(!(await Call("collaboration.workflow.lifecycle", new CerebralAgentLifecycleRequest(
                main.Submission.ConversationId, host.OwnedContexts.Owner(dependentRun.Submission.ConversationId)!.ContextId,
                dependentRun.Id, dependentRun.Revision, "leave", "Unfinished work must remain owned."))).Success,
                "running or unsettled instances cannot retire and discard pending owned work");
            var dependentCompleted = Complete(dependentRun.Id);
            var dependentBinding = dependentCompleted.Submission.AgentTaskBinding!;
            transport.DropNextCommittedSubmit = true;
            var uncertainRequest = new CerebralTaskWorkflowRequest("drop-dependent-submit", "submit", dependentBinding.FullTask,
                TargetRunId: dependentCompleted.Id, ExpectedTargetRunRevision: dependentCompleted.Revision);
            Check(!(await Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id, request = uncertainRequest })).Success,
                "lost actual committed submission acknowledgment remains uncertain");
            var callsAfterLoss = transport.Calls;
            Check(!(await Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id, request = uncertainRequest })).Success &&
                transport.Calls == callsAfterLoss, "uncertain owner request is retained without replay");
            var afterLoss = await Ok<CerebralTaskPage>("collaboration.workflow.tasks",
                new { coordinatorRunId = coordinator.Id, @namespace = Space, limit = 32 });
            var observedDependent = afterLoss.Items.Single(item => item.Task.RecordId == secondId);
            var reconciled = await Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id,
                request = new CerebralTaskWorkflowRequest("inspect-dependent-submit", "reconcile", observedDependent.Task,
                    TargetRunId: dependentCompleted.Id) });
            Check(reconciled.Success && reconciled.Data.GetProperty("state").GetString() == "pendingReview" &&
                !reconciled.Data.GetProperty("dispatchReplayed").GetBoolean() &&
                !reconciled.Data.GetProperty("originalWriteConfirmed").GetBoolean(),
                "explicit exact-read reconciliation adopts evidence without inventing the lost acknowledgment");
            var dependentFull = await Ok<CerebralTaskRead>("collaboration.workflow.read",
                new { coordinatorRunId = coordinator.Id, task = observedDependent.Task });
            await Act(new("accept-dependent", "reviewAccept", observedDependent.Task, TargetRunId: dependentCompleted.Id,
                ExpectedTargetRunRevision: dependentCompleted.Revision, Note: "Exact recovered local metadata inspected.",
                VerifiedEvidenceIds: dependentFull.Item.Evidence.Select(item => item.EvidenceId).ToArray()));
            Check(host.OwnedContexts.Owner(dependentCompleted.Submission.ConversationId) is { Retired: true } &&
                !host.OwnedContexts.Read(main.Submission.ConversationId, lead.Id, Project).Members
                    .Any(item => item.ConversationId == dependentCompleted.Submission.ConversationId),
                "settled one-off releases active admission while preserving its existing owner record");
            var atomicTask = await Act(new("create-atomic-next", "create", New("next-" + Guid.NewGuid().ToString("N")),
                Definition("task", planId, 3), Title: "Atomic next candidate", Content: "Controlled protocol metadata only."));
            var atomicDispatch = await Delegate(plan.Task, persistent.ContextId, next: true);
            Check(atomicDispatch.State == WorkflowEffectState.Succeeded,
                "actual atomic selection claims an eligible task before admitting the native worker");
            var atomicCompleted = Complete(Child(atomicDispatch));
            Check(atomicCompleted.Submission.AgentTaskBinding!.FullTask.RecordId == atomicTask.Task.RecordId &&
                atomicCompleted.Submission.AgentTaskBinding.FullTask.Revision > atomicTask.Task.Revision,
                "atomic selection binds the actual selected full task revision without inventing a prior selected coordinate");
            var atomicSubmit = await Act(new("submit-atomic-next", "submit", atomicCompleted.Submission.AgentTaskBinding.FullTask,
                TargetRunId: atomicCompleted.Id, ExpectedTargetRunRevision: atomicCompleted.Revision));
            var atomicFull = await Ok<CerebralTaskRead>("collaboration.workflow.read",
                new { coordinatorRunId = coordinator.Id, task = atomicSubmit.Task });
            await Act(new("accept-atomic-next", "reviewAccept", atomicSubmit.Task, TargetRunId: atomicCompleted.Id,
                ExpectedTargetRunRevision: atomicCompleted.Revision, Note: "Exact selected controlled result inspected.",
                VerifiedEvidenceIds: atomicFull.Item.Evidence.Select(item => item.EvidenceId).ToArray()));
            var childrenBeforeEmptySelection = host.Store.ChildRunIds(coordinator.Id).Count;
            Check((await Delegate(plan.Task, persistent.ContextId, next: true)).State == WorkflowEffectState.Failed &&
                host.Store.ChildRunIds(coordinator.Id).Count == childrenBeforeEmptySelection,
                "known no-eligible-work result does not create a native child or silently reselect");

            Check((await Call("collaboration.workflow.lifecycle", new CerebralAgentLifecycleRequest(
                main.Submission.ConversationId, persistent.ContextId, atomicCompleted.Id, atomicCompleted.Revision,
                "leave", "Known no-eligible metadata has no native dispatch; leave the exact latest settled run."))).Success &&
                host.OwnedContexts.Owner(atomicCompleted.Submission.ConversationId) is { Retired: true },
                "resolved no-dispatch selection falls back to the exact latest native run for deliberate leave");

            // Critical fixed-boundary store subcase: reference paging is checked with controlled
            // settled owner records. It does not assert 65 executable or model runs.
            for (var index = 0; index < 65; index++)
            {
                var settled = host.OwnedContexts.Reserve(main.Submission.ConversationId, lead.Id, Project,
                    helper.Id, ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                    "worker", "Controlled retired reference", lifetime: "oneOff");
                host.OwnedContexts.Retire(main.Submission.ConversationId, lead.Id, Project, settled.ContextId);
            }
            var history = await Call("collaboration.workflow.history", new { mainConversationId = main.Submission.ConversationId });
            var previousHistory = await Call("collaboration.workflow.history", new { mainConversationId = main.Submission.ConversationId,
                beforePage = history.Data.GetProperty("nextBeforePage").GetInt64() });
            Check(history.Success && previousHistory.Success &&
                history.Data.GetProperty("items").GetArrayLength() == 3 &&
                previousHistory.Data.GetProperty("items").GetArrayLength() == 64 &&
                host.Store.Get(dependentCompleted.Id).Submission.AgentTaskBinding == dependentBinding,
                "bounded history crosses the page boundary without consuming lifetime slots or losing exact run links");

            var callsBeforePolicyChange = transport.Calls;
            transport.BeforeDispatch = () =>
            {
                var current = state.Get<ProjectKnowledgeSettings>("project-knowledge", Project)!;
                current.RequireKnowledgeApproval = true;
                new ProjectKnowledge(state, config, events).Save(current);
            };
            Check(!(await Call("collaboration.workflow.read", new { coordinatorRunId = coordinator.Id,
                task = accepted.Task })).Success && transport.Calls == callsBeforePolicyChange &&
                state.Get<ProjectKnowledgeSettings>("project-knowledge", Project)!.RequireKnowledgeApproval,
                "actual send rechecks project consent/scope after controlled discovery delay");
            var restoredProject = state.Get<ProjectKnowledgeSettings>("project-knowledge", Project)!;
            restoredProject.RequireKnowledgeApproval = false;
            new ProjectKnowledge(state, config, events).Save(restoredProject);
            transport.BeforeDispatch = () =>
            {
                var restricted = config.Get(); restricted.CortexNamespaces = []; config.Save(restricted);
            };
            Check(!(await Call("collaboration.workflow.read", new { coordinatorRunId = coordinator.Id,
                task = accepted.Task })).Success && transport.Calls == callsBeforePolicyChange,
                "actual send rechecks current host routing/namespace policy before any backend call");
            var restoredHost = config.Get(); restoredHost.CortexNamespaces = [Space]; config.Save(restoredHost);
            await Ok<CerebralTaskRead>("collaboration.workflow.read", new { coordinatorRunId = coordinator.Id, task = accepted.Task });
            var last = transport.Last!;
            void Refuse(Action action, string name)
            {
                try { action(); } catch (Exception error) when (error is UnauthorizedAccessException or ArgumentException)
                { checks++; return; }
                throw new InvalidOperationException(name);
            }
            Refuse(() => last.Context.TaskWorkflowAuthority!.Require(last.Tool, last.Args,
                last.Context with { EffectId = "another-effect" }), "foreign effect scope accepted");
            Refuse(() => last.Context.TaskWorkflowAuthority!.Require(last.Tool, last.Args,
                last.Context with { EnforceProfileScope = false }), "weakened scope accepted");
            Refuse(() => last.Context.TaskWorkflowAuthority!.ConsumeDispatch(last.Tool, last.Args, last.Context),
                "one-use scope replay accepted");
            Refuse(() => CortexOperationPolicy.ValidateExplicitMutation("cortex_task",
                CerebralJson.Element(new { action = "update", @namespace = Space, taskId = firstId,
                    expectedRevision = accepted.Task.Revision, idempotencyKey = "unscoped", content = "must refuse" }),
                member.ConversationId), "ordinary own-session fence relaxed");
            Check(transport.Calls > 0 && !ordinaryTools.FullAccessActive, "controlled transport creates no enrolled connection or application grant");
            var programmingTask = await Act(new("create-programming-proof", "create", New("programming-" + Guid.NewGuid().ToString("N")),
                Definition("task", planId, 5), Title: "Programming producer/host proof boundary",
                Content: "Consume one existing modeled staged producer trace. All effects are controlled fixture data; no actual build or process proof."));
            var programmingDispatch = await Delegate(programmingTask.Task, selectedProfile: programmingProfile);
            Check(programmingDispatch.State == WorkflowEffectState.Succeeded,
                "actual task-repair definition receives a host-issued assignment without a Cortex write grant");
            var programmingRun = host.Store.TryClaim(Child(programmingDispatch))!;
            var programmingBinding = programmingRun.Submission.AgentTaskBinding!;
            var programmingProof = programmingProducer.Produce(programmingBinding, programmingRun.Submission);
            Check(programmingProof.Terminal.Next is CompleteWorkflow { Success: true } &&
                programmingProof.ProofEffects.Count == 2,
                "actual task adapter emits the local handoff from one existing controlled producer trace");
            var commandEventIds = new List<string>();
            var engineJson = new JsonSerializerOptions(CerebralJson.Options) { WriteIndented = false };
            foreach (var proofEffect in programmingProof.ProofEffects)
            {
                var effect = proofEffect.Effect; var command = proofEffect.Command;
                if (effect.Result is not { } originalResult || effect.State != WorkflowEffectState.Succeeded ||
                    command.CommandId != WorkerWorkflowEffects.ToolCommand || effect.CommandId != command.CommandId ||
                    !JsonElement.DeepEquals(effect.Arguments, command.Arguments))
                    throw new InvalidDataException("The controlled producer did not retain its exact original command/effect pair.");
                // Fixture retention only: unchanged original modeled evidence, never an actual
                // subprocess/provider receipt or a production-store import.
                using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = state.EngineDatabasePath, Pooling = false }.ToString()))
                {
                    connection.Open(); using var insert = connection.CreateCommand();
                    insert.CommandText = "INSERT INTO workflow_effect_results(effect_id,run_id,result) VALUES($effect,$run,$result);";
                    insert.Parameters.AddWithValue("$effect", effect.Id); insert.Parameters.AddWithValue("$run", programmingRun.Id);
                    insert.Parameters.AddWithValue("$result", JsonSerializer.Serialize(new WorkflowCommandResult(
                        effect.State, originalResult, effect.Error, effect.ProviderReceiptId), engineJson));
                    if (insert.ExecuteNonQuery() != 1) throw new InvalidDataException("Controlled effect retention failed.");
                }
                var commandEvent = new CerebralEvent(Guid.NewGuid().ToString("N"), programmingRun.Submission.ConversationId,
                    programmingRun.Id, 0, CerebralEventTypes.ToolCall, new(EventActorKind.Agent, programmingProfile.Id), [],
                    new(ModelInclusion.Required, HumanVisibility.Activity),
                    new(EventSourceKind.Service, "controlled.programming-evidence", JobId: programmingRun.Id),
                    DateTimeOffset.UtcNow, CerebralJson.Element(new { callId = effect.Id, toolName = command.CommandId,
                        commandVersion = command.CommandVersion, arguments = command.Arguments }), CorrelationId: effect.Id);
                commandEventIds.Add(host.Journal.Append(commandEvent,
                    host.Journal.GetRevision(programmingRun.Submission.ConversationId)).Event.Id);
            }
            var programmingCompleted = host.Store.ApplyStep(programmingRun.Id, programmingRun.Revision, programmingProof.Terminal);
            var originalCommandPayload = "";
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = state.EngineDatabasePath, Pooling = false }.ToString()))
            {
                connection.Open(); using var readCommand = connection.CreateCommand();
                readCommand.CommandText = "SELECT payload FROM conversation_events WHERE event_id=$event AND conversation_id=$conversation;";
                readCommand.Parameters.AddWithValue("$event", commandEventIds[0]);
                readCommand.Parameters.AddWithValue("$conversation", programmingRun.Submission.ConversationId);
                originalCommandPayload = readCommand.ExecuteScalar() as string ??
                    throw new InvalidDataException("The controlled command journal event is unavailable.");
                var corrupted = System.Text.Json.Nodes.JsonNode.Parse(originalCommandPayload)!;
                var arguments = corrupted["data"]!["arguments"]!["arguments"]!;
                arguments["timeoutSeconds"] = arguments["timeoutSeconds"]!.GetValue<int>() + 1;
                using var change = connection.CreateCommand();
                change.CommandText = "UPDATE conversation_events SET payload=$payload WHERE event_id=$event AND conversation_id=$conversation;";
                change.Parameters.AddWithValue("$payload", CerebralJson.Element(corrupted).GetRawText());
                change.Parameters.AddWithValue("$event", commandEventIds[0]);
                change.Parameters.AddWithValue("$conversation", programmingRun.Submission.ConversationId);
                if (change.ExecuteNonQuery() != 1) throw new InvalidDataException("The controlled command mismatch was not applied.");
            }
            try
            {
                var previousSubmits = transport.SubmitCalls;
                Check(!(await Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id,
                    request = new CerebralTaskWorkflowRequest("reject-programming-command", "submit", programmingBinding.FullTask,
                        TargetRunId: programmingCompleted.Id, ExpectedTargetRunRevision: programmingCompleted.Revision,
                        Note: "Controlled mismatched original command must refuse.") })).Success &&
                    transport.SubmitCalls == previousSubmits,
                    "host rejects a producer-result/original-command hash mismatch before backend submission");
            }
            finally
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = state.EngineDatabasePath, Pooling = false }.ToString());
                connection.Open(); using var restoreCommand = connection.CreateCommand();
                restoreCommand.CommandText = "UPDATE conversation_events SET payload=$payload WHERE event_id=$event AND conversation_id=$conversation;";
                restoreCommand.Parameters.AddWithValue("$payload", originalCommandPayload);
                restoreCommand.Parameters.AddWithValue("$event", commandEventIds[0]);
                restoreCommand.Parameters.AddWithValue("$conversation", programmingRun.Submission.ConversationId);
                if (restoreCommand.ExecuteNonQuery() != 1) throw new InvalidDataException("The exact controlled original command was not restored.");
            }
            var programmingSubmission = await Act(new("submit-programming-proof", "submit", programmingBinding.FullTask,
                TargetRunId: programmingCompleted.Id, ExpectedTargetRunRevision: programmingCompleted.Revision,
                Note: "Host verified actual adapter result against retained controlled original commands/effects. Fixture tier; no real program execution."));
            var programmingFull = await Ok<CerebralTaskRead>("collaboration.workflow.read",
                new { coordinatorRunId = coordinator.Id, task = programmingSubmission.Task });
            Check(programmingSubmission.State == "pendingReview" && !programmingSubmission.Accepted &&
                programmingFull.Item.Evidence.Count == 1 &&
                programmingFull.Item.AttemptId == programmingBinding.AttemptId,
                "actual host proof verifier accepts producer-shaped original journal evidence and actual Cortex acknowledges pending review");

            var racingTask = await Act(new("create-admission-race", "create", New("admission-race-" + Guid.NewGuid().ToString("N")),
                Definition("task", planId, 6), Title: "Prepared native admission race", Content: "Controlled capture versus committed metadata binding."));
            var racingMember = host.OwnedContexts.Reserve(main.Submission.ConversationId, lead.Id, Project,
                helper.Id, ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                "worker", "Prepared admission control");
            var racingProfile = await SelectHelper(helper.Id);
            var captureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transport.BeforeListAsync = async _ =>
            { captureEntered.TrySetResult(); await releaseCapture.Task.ConfigureAwait(false); };
            const string stalePreparedId = "fixture-prepared-c", boundPendingId = "fixture-bound-b";
            var stalePrepared = host.SubmitChildAsync(new(stalePreparedId, racingMember.ConversationId, helper.Id,
                ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                "Controlled unbound C capture only; no execution.", null, CerebralJson.Element(new { projectId = Project }),
                WorkflowContract.MaximumSteps), coordinator.Id, racingProfile.Revision, default);
            Exception? preparationError = null;
            try
            {
                await captureEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await host.TaskWorkflow!.PrepareAssignmentAsync(coordinator.Submission, boundPendingId,
                    racingMember, racingTask.Task, default);
            }
            catch (Exception error) { preparationError = error; }
            finally { releaseCapture.TrySetResult(); }
            var staleRefused = false;
            try { await stalePrepared; }
            catch (TaskWorkflowRecoveryException) { staleRefused = true; }
            if (preparationError is not null) throw new InvalidOperationException("The controlled admission race could not be established.", preparationError);
            Check(staleRefused && host.Store.TryGet(stalePreparedId) is null && host.Store.TryGet(boundPendingId) is null &&
                host.OwnedContexts.Owner(racingMember.ConversationId)!.PendingAdmissionRunId == boundPendingId &&
                host.TaskWorkflow.MayHaveClaimedTask(boundPendingId),
                "previously prepared unbound C cannot enter the context after B's actual metadata claim binds its pending admission");

            var recoveryTask = await Act(new("create-read-rejection", "create", New("read-rejection-" + Guid.NewGuid().ToString("N")),
                Definition("task", planId, 4), Title: "Post-claim read rejection", Content: "Controlled negative protocol case."));
            transport.RejectReadAfterCommittedClaim = true;
            var postClaimReadFailure = await Delegate(recoveryTask.Task);
            var failedAttemptId = "child-" + host.Store.Get(coordinator.Id).Effect!.Id + "-0";
            var retainedClaim = state.Get<OwnedTaskWorkflow.Assignment>("owned-task-assignment", failedAttemptId)!;
            var retainedMember = host.OwnedContexts.Owner(retainedClaim.Binding.WorkerConversationId)!;
            Check(postClaimReadFailure.State == WorkflowEffectState.Unknown && host.Store.TryGet(failedAttemptId) is null &&
                retainedClaim.State == "recovery" && retainedClaim.Binding.FullTask.Revision == recoveryTask.Task.Revision + 1 &&
                host.TaskWorkflow.MayHaveClaimedTask(failedAttemptId) && !retainedMember.Retired,
                "a committed claim followed by structured read rejection preserves recovery ownership and never retires or dispatches the missing worker");
            var uncertainClaimCall = transport.LastClaim!;
            var misleadingOldReceipt = RejectionCopy(node => node["structuredContent"]!["rejection"]!["request"] =
                JsonSerializer.SerializeToNode(uncertainClaimCall.Args));
            Check(!host.TaskWorkflow.IsFreshClaimRejection(uncertainClaimCall.Args, uncertainClaimCall.Context,
                    misleadingOldReceipt, newAdmission: true) &&
                state.Get<OwnedTaskWorkflow.Assignment>("owned-task-assignment", failedAttemptId)!.State == "recovery" &&
                host.Store.Get(coordinator.Id).Effect!.State == WorkflowEffectState.Unknown &&
                host.TaskWorkflow.MayHaveClaimedTask(failedAttemptId),
                "even an altered old rejection echo cannot clear a preexisting unknown claim or establish its original acknowledgment");
            return checks;
        }
        catch (Exception error)
        {
            primaryFailure = error;
            throw;
        }
        finally
        {
            // A native-provider initialization failure can also make ClearAllPools throw.
            // Preserve that primary failure and still attempt only this run's checked root.
            var cleanupFailures = new List<Exception>(2);
            try { SqliteConnection.ClearAllPools(); }
            catch (Exception error) { cleanupFailures.Add(error); }
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (!Path.IsPathFullyQualified(full) || !ScopedFilePolicy.IsWithin(full, canonicalParent) ||
                    Path.GetFileName(full) != leaf || !leaf.StartsWith("task-workflow-interface-", StringComparison.Ordinal))
                    throw new IOException("The fixture cleanup identity changed.");
                ScopedFilePolicy.RejectLinks(full);
                var pending = new Stack<string>(); pending.Push(full);
                while (pending.TryPop(out var directory))
                    foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Fixture tree contains a reparse point.");
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                    }
                Directory.Delete(full, recursive: true);
            }
            catch (Exception error) { cleanupFailures.Add(error); }
            if (cleanupFailures.Count > 0)
            {
                if (primaryFailure is null)
                    throw new AggregateException("Task workflow fixture cleanup failed.", cleanupFailures);
                Console.Error.WriteLine("Secondary task workflow fixture cleanup failure(s): " +
                    string.Join(", ", cleanupFailures.Select(error =>
                    {
                        var name = error.GetType().Name;
                        return name[..Math.Min(128, name.Length)];
                    })));
            }
        }
    }

    internal sealed class ControlledMcp(Func<string, JsonElement, CancellationToken, Task<JsonElement>> call,
        IReadOnlyList<ToolDescriptor> descriptors) : IToolDispatcher
    {
        internal sealed record Captured(string Tool, JsonElement Args, ToolExecutionContext Context);
        public Captured? Last; public Captured? LastClaim;
        public Action<Captured, ToolResult>? ObserveClaimRejection;
        public int Calls; public int SubmitCalls; public int MutationDispatchCalls; public bool DropNextCommittedSubmit;
        // Progress-only controlled faults: actual backend reply first, no forged positive receipt.
        public bool DropNextCommittedCapture;
        public Action<Captured>? ProgressReadPreflight;
        public Func<JsonElement, JsonElement>? ChangeNextProgressReply;
        public Action? BeforeDispatch; public Action? BeforeReply; public bool HideAtomicSchema;
        public Func<ToolCall, ToolExecutionContext, CancellationToken, Task<ToolResult>>? SourceCall;
        public Action<Captured>? RetainedArgumentsPreflight;
        public bool DropNextCommittedRetain;
        public Action<Captured, ToolResult>? ObserveRetainedReply;
        public Func<AgentProfile, Task>? BeforeListAsync;
        public bool RejectReadAfterCommittedClaim; private bool rejectReadPending;
        public ToolDescriptor[] Descriptors { get; } = descriptors.ToArray();
        public async Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token)
        {
            var beforeList = BeforeListAsync; BeforeListAsync = null;
            if (beforeList is not null) await beforeList(profile).ConfigureAwait(false);
            return HideAtomicSchema ? Descriptors.Select(WithoutAtomic).ToArray() : Descriptors;
        }
        public static ToolDescriptor WithoutAtomic(ToolDescriptor descriptor)
        {
            if (!descriptor.Name.EndsWith(".cortex_task", StringComparison.Ordinal)) return descriptor;
            var schema = System.Text.Json.Nodes.JsonNode.Parse(descriptor.InputSchema.GetRawText())!;
            var actions = schema["properties"]!["action"]!["enum"]!.AsArray();
            for (var index = actions.Count - 1; index >= 0; index--)
                if (actions[index]!.GetValue<string>() == "claimNext") actions.RemoveAt(index);
            return descriptor with { InputSchema = CerebralJson.Element(schema) };
        }
        public async Task<ToolResult> ExecuteAsync(ToolCall tool, ToolExecutionContext context, CancellationToken token)
        {
            if (tool.Name == "file.list" && SourceCall is { } sourceCall)
                return await sourceCall(tool, context, token).ConfigureAwait(false);
            var name = tool.Name.Split('.').Last();
            var scope = context.TaskWorkflowAuthority ?? throw new UnauthorizedAccessException("Host scope required.");
            scope.RequireDescriptor(Descriptors.Single(item => item.Name == tool.Name));
            scope.Require(name, tool.Arguments, context);
            if (CortexOperationPolicy.IsMutation(name, tool.Arguments))
                CortexOperationPolicy.ValidateWorkflowMutation(name, tool.Arguments, context);
            if (name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "progressSince")
            {
                CortexOperationPolicy.ValidateWorkflowProgress(name, tool.Arguments, context);
                var preflight = ProgressReadPreflight; ProgressReadPreflight = null;
                preflight?.Invoke(new(name, tool.Arguments.Clone(), context));
            }
            RetainedArgumentsPreflight?.Invoke(new(name, tool.Arguments.Clone(), context));
            var beforeDispatch = BeforeDispatch; BeforeDispatch = null; beforeDispatch?.Invoke();
            scope.ConsumeDispatch(name, tool.Arguments, context);
            var captured = new Captured(name, tool.Arguments.Clone(), context);
            Last = captured; Calls++;
            if (name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "claim") LastClaim = captured;
            if (name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "submit") SubmitCalls++;
            if (CortexOperationPolicy.IsMutation(name, tool.Arguments)) MutationDispatchCalls++;
            var result = await call(name, tool.Arguments, token);
            if (name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "retainJobEvidence" &&
                DropNextCommittedRetain && result.TryGetProperty("structuredContent", out var copied) &&
                copied.GetProperty("disposition").GetString() == "appended")
            { DropNextCommittedRetain = false; throw new IOException("Controlled loss after actual safe-copy commit."); }
            if (name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "captureCheckpoint" &&
                DropNextCommittedCapture && result.TryGetProperty("structuredContent", out var captureBody) &&
                captureBody.GetProperty("disposition").GetString() == "appended")
            {
                DropNextCommittedCapture = false;
                throw new IOException("Controlled capture reply loss after the actual metadata commit.");
            }
            if (name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "progressSince")
            {
                var corrupt = ChangeNextProgressReply; ChangeNextProgressReply = null;
                if (corrupt is not null) result = corrupt(result);
            }
            if (name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "submit")
            { var beforeReply = BeforeReply; BeforeReply = null; beforeReply?.Invoke(); }
            if (DropNextCommittedSubmit && name == "cortex_task" &&
                tool.Arguments.GetProperty("action").GetString() == "submit" &&
                result.TryGetProperty("structuredContent", out var committed) &&
                committed.TryGetProperty("disposition", out var disposition) && disposition.GetString() == "appended")
            {
                DropNextCommittedSubmit = false;
                throw new IOException("Controlled loss after the actual temporary backend committed its submission.");
            }
            scope.Require(name, tool.Arguments, context);
            if (RejectReadAfterCommittedClaim && name == "cortex_task" &&
                tool.Arguments.GetProperty("action").GetString() == "claim" &&
                result.TryGetProperty("structuredContent", out var claimReceipt) &&
                claimReceipt.TryGetProperty("disposition", out var claimDisposition) && claimDisposition.GetString() == "appended")
            { RejectReadAfterCommittedClaim = false; rejectReadPending = true; }
            if (rejectReadPending && name == "cortex_read")
            {
                rejectReadPending = false;
                // Controlled negative provider fault after an actual committed claim and actual read.
                // This is a failure envelope, never fabricated success or proof of native transport.
                return new(false, CerebralJson.Element(new { isError = true, structuredContent = new
                    { effectiveNamespaces = new[] { Space }, disposition = "not-found" } }).GetRawText());
            }
            var reply = new ToolResult(!result.TryGetProperty("isError", out var error) || !error.GetBoolean(), result.GetRawText());
            var confirmed = CortexOperationPolicy.IsMutation(name, tool.Arguments)
                ? CortexOperationPolicy.ConfirmMutation(name, tool.Arguments, reply) : reply;
            if (name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "claim" &&
                result.TryGetProperty("structuredContent", out var claimBody) &&
                claimBody.TryGetProperty("disposition", out var claimDispositionValue) && claimDispositionValue.GetString() == "rejected")
            {
                var observer = ObserveClaimRejection; ObserveClaimRejection = null;
                observer?.Invoke(captured, confirmed);
            }
            if ((name == "cortex_task" && tool.Arguments.GetProperty("action").GetString() == "retainJobEvidence") ||
                (name == "cortex_knowledge" && tool.Arguments.GetProperty("action").GetString() == "releaseJobEvidence"))
                ObserveRetainedReply?.Invoke(captured, confirmed);
            return confirmed;
        }
    }
    internal sealed class ProgrammingHarnessModule : IWorkflowModule
    {
        public string Id => "pegasus.programming";
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; } =
            [new AgentWorkflowDefinition(new ProgrammingTaskWorkflowAdapter())];
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [];
    }
    private sealed class NoModels : IModelRuntimeAdapter
    {
        public ModelAdapterDescriptor Descriptor { get; } = new("unused-interface-fixture", "1.0.0", ["text"]);
        public Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token) =>
            throw new InvalidOperationException("No model call belongs in this interface fixture.");
    }
    private sealed class NoExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("No legacy execution belongs in this interface fixture.");
    }
}
