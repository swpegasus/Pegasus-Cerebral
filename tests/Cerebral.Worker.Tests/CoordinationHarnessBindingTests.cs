using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Collaboration;
using Cerebral.Tools;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Activation;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>Actual engine, command admission and SQLite with a trusted deterministic plugin-shaped
/// workflow and deterministic Conversation generation. No compiler, network or live model inference.</summary>
internal static partial class CoordinationHarnessBindingTests
{
    private const string ProjectId = "binding-owner-project";
    private const string SettingsKey = "cerebral.coordination";

    public static Task RunAsync() => RunCoreAsync(false);
    public static Task RunChildOutcomeOnlyAsync() => RunCoreAsync(true);
    public static async Task RunOwnerMessageOnlyAsync()
    {
        await RunCoreAsync(false, ownerOnly: true);
        await RunCoreAsync(false, structuredRepair: true);
    }
    public static Task RunAgentDirectoryOnlyAsync() => RunCoreAsync(false, directoryOnly: true);

    private static async Task RunCoreAsync(bool childOnly, bool ownerOnly = false, bool directoryOnly = false,
        bool structuredRepair = false)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cerebral-coordination-binding-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        try
        {
            var state = new StateStore(root);
            var config = new Configuration(state);
            var events = new EventHub();
            var settings = config.Get();
            settings.QueueCapacity = 100;
            config.Save(settings);
            state.Put("model", "binding-fixture", new ModelRecord
            {
                Id = "binding-fixture", Name = "Deterministic binding fixture",
                Path = Path.Combine(root, "not-loaded.gguf"), AutomaticContextSizing = false,
                ContextTokens = childOnly || ownerOnly || directoryOnly || structuredRepair ? 32768 : 8192,
                MaximumContextTokens = childOnly || ownerOnly || directoryOnly || structuredRepair ? 32768 : 8192,
                RecommendedContextTokens = childOnly || ownerOnly || directoryOnly || structuredRepair ? 32768 : 8192
            });
            foreach (var (id, role) in new[] { ("binding-lead", "lead"), ("legacy", "helper"),
                         ("programmer", "helper") }.Concat(ownerOnly
                             ? new[] { ("legacy-two", "helper") } : Array.Empty<(string, string)>()))
                state.Put("agent", id, new AgentProfile
                {
                    Id = id, Name = id, Purpose = "Independent bounded binding fixture", Role = role,
                    Revision = 1, Instructions = directoryOnly ? "DIRECTORY_PRIVATE_INSTRUCTIONS_CANARY" : "Return only this role's bounded fixture evidence.",
                    ModelId = "binding-fixture", FollowsDefaultModel = false, FollowsModelBudgets = false,
                    AutomaticCompaction = false, ContextTokens = childOnly || ownerOnly || directoryOnly || structuredRepair ? 32768 : 8192,
                    ResponseTokens = 1024, MaxSteps = childOnly || ownerOnly || directoryOnly || structuredRepair ? 128 : 24,
                    MaxSeconds = ownerOnly || directoryOnly || structuredRepair ? 900 : 60, AllowedRoots = [root], AllowedTools = [],
                    TaskBudgetPolicy = structuredRepair || ownerOnly && id == "binding-lead" ? new(1, 32768, 4096, true) : null,
                    Capabilities = ["agents.delegate", "agents.collaborate", "filesystem.read", "filesystem.write", "process.execute"]
                });
            var engineRoot = Path.Combine(root, "Engines");
            EngineHostTests.Pack(engineRoot, "A", true);
            await using var engine = new EngineController(engineRoot, Path.Combine(root, "EngineState"));
            await engine.InitializeAsync();
            var models = new DeterministicModels();
            var tools = new EmptyTools();
            var plugin = new ProgrammingFixtureModule();
            WorkerWorkflows? host = null;
            CollaborationService? ownedCollaboration = null;
            var effects = new WorkerWorkflowEffects(state, config, models, tools, workflowHost: () => host!)
            {
                OwnedCoordinationService = childOnly || ownerOnly || directoryOnly || structuredRepair
                    ? () => ownedCollaboration ?? throw new InvalidOperationException("The owned fixture service is not composed.")
                    : null
            };
            host = new WorkerWorkflows(state, config, events,
                [new ConversationWorkflowModule(), effects, plugin],
                [ConversationWorkflowModule.PackageBinding,
                    new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []),
                    new(ProgrammingFixtureModule.ModuleId, ProgrammingFixtureDefinition.Version, true, [],
                        Generation: "binding-fixture-generation")],
                tools, engine: engine);

            if (structuredRepair)
            {
                try
                {
                    var count = await RunStructuredRepairOwnedFiveAsync(root, state, config, events, host,
                        models, tools, value => ownedCollaboration = value);
                    Console.WriteLine($"Structured-repair owned coordination: {count} Engine/SQLite/scripted-model checks passed; no native inference or physical tools.");
                }
                finally { await host.DisposeAsync(); }
                return;
            }

            var acceptedInput = CerebralJson.Element(new { rootPath = root, projectFile = "fixture.csproj" });
            JsonElement Binding(JsonElement input, string definitionId = ProgrammingFixtureDefinition.Id,
                string definitionVersion = ProgrammingFixtureDefinition.Version, int schemaVersion = 1) =>
                CerebralJson.Element(new { schemaVersion, definitionId, definitionVersion, input });
            void SetBinding(JsonElement? binding, bool hasRequiredGrants = true)
            {
                var profile = state.Get<AgentProfile>("agent", "programmer")!;
                profile.Revision++;
                profile.PluginSettings.Clear();
                if (binding is { } value) profile.PluginSettings[SettingsKey] = value.Clone();
                profile.Capabilities = hasRequiredGrants
                    ? ["agents.delegate", "agents.collaborate", "filesystem.read", "filesystem.write", "process.execute"]
                    : ["agents.delegate", "agents.collaborate"];
                state.Put("agent", profile.Id, profile);
            }
            JsonElement Assignments() => CerebralJson.Element(new
            {
                assignments = new[]
                {
                    new { profileId = "legacy", profileRevision = state.Get<AgentProfile>("agent", "legacy")!.Revision,
                        instruction = "Return LEGACY_EVIDENCE without the parent's private context." },
                    new { profileId = "programmer", profileRevision = state.Get<AgentProfile>("agent", "programmer")!.Revision,
                        instruction = "Return only the configured plugin's deterministic evidence." }
                }
            });
            async Task<Invocation> Invoke(string id, string commandId, JsonElement arguments, int commandVersion = 1)
            {
                var parent = await host.SubmitAsync(new(id, id + "-context", "binding-lead",
                    ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                    "PARENT_ONLY_PRIVATE. Coordinate the bounded independent assignments.",
                    null, CerebralJson.Element(new { projectId = ProjectId })), null, default);
                var handler = effects.Commands.Single(command => command.Descriptor.Id == commandId && command.Descriptor.Version == commandVersion);
                WorkflowSchema.Validate(arguments, handler.Descriptor.InputSchema);
                var claimed = host.Store.TryClaim(parent.Id)!;
                var prepared = host.Store.ApplyStep(parent.Id, claimed.Revision,
                    new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(commandId, handler.Descriptor.Version, arguments)),
                    handler.Descriptor);
                var dispatched = host.Store.DispatchEffect(parent.Id, prepared.Revision);
                var context = new WorkflowCommandContext(dispatched.Effect!.Id, dispatched.Submission, arguments)
                    { RunId = parent.Id };
                return new(dispatched, handler, context, await handler.ExecuteAsync(context, default));
            }
            if (directoryOnly)
            {
                try
                {
                    await using var unusedRuntime = new ModelRuntime(state, config.Get, events);
                    using var scheduler = new JobScheduler(state, config, new NeverLegacyExecutor(), unusedRuntime,
                        events, NullLogger<JobScheduler>.Instance, host);
                    var collaborationStore = new CollaborationStore(host.Journal);
                    var communication = new ConversationCommunicationStore(host.Journal);
                    ownedCollaboration = new CollaborationService(collaborationStore,
                        new WorkerCollaborationWorkflowGateway(host, scheduler, collaborationStore),
                        new StoreCollaborationCommunicationGate(communication), events, communication);
                    await using var ordinaryTools = new ToolDispatcher(config.Get, stateDirectory: root);
                    var dispatcher = new CommandDispatcher(state, config, unusedRuntime, scheduler, ordinaryTools,
                        events, workflows: host, collaboration: ownedCollaboration);
                    models.Script.Enqueue("""{"action":"coordinate","instruction":"Coordinate five named passive-directory workers."}""");
                    var main = await host.SubmitAsync(new("directory-main", "directory-main-context", "binding-lead",
                        ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                        "Coordinate five independent workers.", null, CerebralJson.Element(new { projectId = ProjectId })), null, default);
                    main = await host.Runtime.RunAsync(main.Id);
                    Check(main.Status == WorkflowStatus.Waiting && main.WaitingForRunIds.Count == 1,
                        "Actual Main hands off to its one owned Coordinator.");
                    var coordinatorId = main.WaitingForRunIds.Single();
                    models.Script.Enqueue(JsonSerializer.Serialize(new { action = "delegate",
                        assignments = Enumerable.Range(1, 5).Select(index => new
                        {
                            profileId = "legacy", profileRevision = state.Get<AgentProfile>("agent", "legacy")!.Revision,
                            instruction = "Inspect only passive same-Main directory references when requested.",
                            workerName = "Directory reader " + index, workerLifetime = "persistent"
                        }).ToArray() }));
                    var coordinator = await host.Runtime.RunAsync(coordinatorId);
                    Check(coordinator.Status == WorkflowStatus.Waiting && coordinator.WaitingForRunIds.Count == 5,
                        "Actual Coordinator admits five distinct named worker contexts.");
                    var workerIds = coordinator.WaitingForRunIds.ToArray();
                    var worker = host.Store.Get(workerIds[0]);
                    Check(!WorkerExecutionSnapshot.Read(worker.Submission.SettingsSnapshot).Profile.Capabilities
                        .Contains("agents.delegate", StringComparer.Ordinal), "Passive worker has no delegation grant.");
                    async Task<CommandResult> OwnerCall(string operation, object arguments, string? profile = null) =>
                        await dispatcher.ExecuteAsync(new(operation, CerebralJson.Element(arguments), profile));
                    async Task<AgentDirectoryRead> ReadOwner(object request)
                    {
                        var result = await OwnerCall("collaboration.workflow.directory",
                            new { mainConversationId = main.Submission.ConversationId, request });
                        if (!result.Success) throw new InvalidOperationException("Directory owner read failed: " + result.Error);
                        return AgentDirectoryContract.ParseRead(result.Data);
                    }
                    var initial = await ReadOwner(new { limit = 16 });
                    Check(initial.Items.Count == 6 && initial.ScopeComplete && !initial.HistoryIncluded &&
                        initial.Items.Count(x => x.Role == "worker") == 5 &&
                        initial.Items.Select(x => x.AgentId).Distinct(StringComparer.Ordinal).Count() == 6,
                        "Root list is six current owned contexts, not global helper profiles or history.");
                    var member = host.OwnedContexts.Owner(worker.Submission.ConversationId)!;
                    var declaredPath = @"C:\Public\DirectoryFixture";
                    var metadata = new AgentDirectoryPublicMetadata(["compiler", "labels"], ["fixture-project"],
                    [
                        new("root", "Public source folder")
                        {
                            ProjectId = ProjectId, RootId = "source-root",
                            Location = new("folderPath", "owner-declared-fixture-host", "windows-drive-absolute", declaredPath)
                        },
                        new("context", "Owned Coordinator") { ContextId = host.OwnedContexts.Owner(coordinator.Submission.ConversationId)!.ContextId }
                    ]);
                    AgentDirectoryPublication Publication(long revision, AgentDirectoryPublicMetadata value)
                    {
                        var encoded = AgentDirectoryContract.PublicationIdentity(main.Submission.ConversationId,
                            member.ContextId, ProjectId, revision, value);
                        return new(encoded.RequestId, main.Submission.ConversationId, member.ContextId, ProjectId, revision, value);
                    }
                    async Task<AgentDirectoryPublicationReceipt> Publish(AgentDirectoryPublication request)
                    {
                        var result = await OwnerCall("collaboration.workflow.directory.publish", request);
                        if (!result.Success) throw new InvalidOperationException("Directory publication failed: " + result.Error);
                        return result.Data.Deserialize<AgentDirectoryPublicationReceipt>(AgentDirectoryContract.Json)!;
                    }
                    var original = Publication(initial.OwnershipRevision, metadata);
                    var receipt = await Publish(original); // Deliberately drop the first response, then recover exact same action.
                    var replay = await Publish(original);
                    var listed = await ReadOwner(new { limit = 16 });
                    Check(replay == receipt && listed.OwnershipRevision == initial.OwnershipRevision + 1,
                        "Lost-ack exact replay returns original publication receipt without a second CAS write.");
                    Check(!(await OwnerCall("collaboration.workflow.directory.publish", original with { Metadata = AgentDirectoryContract.Empty })).Success &&
                        !(await OwnerCall("collaboration.workflow.directory.publish", original with { ProjectId = "foreign-project" })).Success &&
                        !(await OwnerCall("collaboration.workflow.directory.publish", original, "legacy")).Success,
                        "Divergent content-bound ID, foreign project and profile-label publication all refuse.");
                    var search = await ReadOwner(new { query = "compiler fixture-project", limit = 2 });
                    Check(search.Items.Count == 1 && search.Items[0].AgentId == member.ContextId &&
                        search.Items[0].LocationDeclared && !AgentDirectoryContract.Element(search).GetRawText().Contains(declaredPath, StringComparison.Ordinal),
                        "Declared keywords/project terms select exact context while list omits published location.");
                    var detail = await ReadOwner(new { agentId = member.ContextId });
                    Check(detail.Detail?.PublicMetadata.References.Single(x => x.Kind == "root").Location?.Value == declaredPath &&
                        detail.Detail.Profile?.ProfileId == "legacy" && detail.Detail.Entry.BriefSource == "accepted",
                        "Exact detail returns accepted brief and explicit human-owner-published unverified folder reference.");
                    var publicJson = AgentDirectoryContract.Element(detail).GetRawText();
                    Check(!publicJson.Contains("DIRECTORY_PRIVATE_INSTRUCTIONS_CANARY", StringComparison.Ordinal) &&
                        !publicJson.Contains(root, StringComparison.OrdinalIgnoreCase) &&
                        !publicJson.Contains("allowedRoots", StringComparison.OrdinalIgnoreCase) &&
                        !publicJson.Contains("sourceId", StringComparison.OrdinalIgnoreCase),
                        "No private instructions, working/grant path, permissions or provider-private SourceId in directory.");
                    var first = await ReadOwner(new { limit = 2 });
                    models.Script.Enqueue("""{"action":"agentDirectory","request":{"limit":2}}""");
                    models.Script.Enqueue("""{"action":"questions","fields":[{"id":"directory-hold","label":"Hold this worker?","required":false}]}""");
                    worker = await host.Runtime.RunAsync(worker.Id);
                    Check(worker.Status == WorkflowStatus.Waiting && tools.Executions == 0,
                        "Ordinary worker uses actual Conversation action/native directory without tools or delegate authority.");
                    var nativeEvent = host.Journal.ReadPreviousPage(worker.Submission.ConversationId, limit: 32).Events
                        .Where(x => x.Type == CerebralEventTypes.ToolResult && x.Actor.Kind == EventActorKind.Tool &&
                            x.Actor.Id == AgentDirectoryContract.CommandId).OrderBy(x => x.Sequence).LastOrDefault();
                    var nativeReceipt = nativeEvent?.Data is { } nativeEnvelope
                        ? nativeEnvelope.Deserialize<ToolResultData>(CerebralJson.Options) : null;
                    var nativeOutcome = nativeReceipt is null ? null : host.Store.GetEffectResult(worker.Id, nativeReceipt.CallId);
                    var nativeRead = nativeOutcome is { State: WorkflowEffectState.Succeeded, Data: { } nativeData }
                        ? AgentDirectoryContract.ParseRead(nativeData) : null;
                    Check(nativeReceipt?.Success == true && nativeRead is { HasMore: true } &&
                        nativeRead.MainConversationId == main.Submission.ConversationId && nativeRead.Items.Count == 2,
                        "Actual journal CallId joins native bounded directory page in the same Main/project.");
                    var ids = first.Items.Select(x => x.AgentId).ToHashSet(StringComparer.Ordinal);
                    var page = first;
                    while (page.HasMore)
                    {
                        page = await ReadOwner(new { limit = 2, afterAgentId = page.NextAfterAgentId,
                            ownershipRevision = page.OwnershipRevision, snapshotToken = page.SnapshotToken });
                        Check(page.Disposition == "page" && page.Items.All(x => ids.Add(x.AgentId)),
                            "Caller run revision advancement does not self-invalidate stable public page chain.");
                    }
                    Check(ids.Count == 6 && page.ScopeComplete, "Seek pages deliver every current owned context once.");
                    var staleFirst = await ReadOwner(new { limit = 2 });
                    await Publish(Publication(staleFirst.OwnershipRevision, new(["updated"], [], [])));
                    var stalePage = await ReadOwner(new { limit = 2, afterAgentId = staleFirst.NextAfterAgentId,
                        ownershipRevision = staleFirst.OwnershipRevision, snapshotToken = staleFirst.SnapshotToken });
                    Check(stalePage.Disposition == "stale" && !stalePage.ScopeComplete &&
                        stalePage.Items.Count == 0 && !stalePage.HasMore, "Publication invalidates chain without mixing rows.");
                    for (var index = 0; index < 17; index++)
                    {
                        var current = await ReadOwner(new { limit = 1 });
                        await Publish(Publication(current.OwnershipRevision, new(["round-" + index], [], [])));
                    }
                    var afterWindow = await ReadOwner(new { limit = 1 });
                    Check(!(await OwnerCall("collaboration.workflow.directory.publish", original)).Success &&
                        (await ReadOwner(new { limit = 1 })).OwnershipRevision == afterWindow.OwnershipRevision &&
                        host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId).DirectoryPublications?.Count == 16,
                        "Rolling recent window allows forward progress; pruned original request refuses stale without rewrite.");
                    var emptyReceipt = await Publish(Publication(afterWindow.OwnershipRevision, AgentDirectoryContract.Empty));
                    var cleared = await ReadOwner(new { agentId = member.ContextId });
                    Check(cleared.Detail!.Entry.PublicMetadataDeclared && cleared.Detail.PublicMetadata.References.Count == 0 &&
                        host.OwnedContexts.Owner(member.ConversationId)!.DirectoryMetadata is not null,
                        "Explicit empty publication differs from null legacy and preserves member equality.");
                    var malformed = JsonSerializer.Serialize(AgentDirectoryContract.Element(original));
                    foreach (var raw in new[]
                    {
                        malformed.Replace("\"contextId\":", "\"ContextId\":", StringComparison.Ordinal),
                        malformed.Replace("\"contextId\":", "\"contextId\":\"duplicate\",\"contextId\":", StringComparison.Ordinal),
                        malformed.Replace("\"expectedOwnershipRevision\":" + original.ExpectedOwnershipRevision,
                            "\"expectedOwnershipRevision\":true", StringComparison.Ordinal)
                    })
                    {
                        Check(raw != malformed, "Malformed publication fixture actually changes raw input.");
                        try { _ = AgentDirectoryContract.ParsePublication(JsonDocument.Parse(raw).RootElement); Check(false, "Malformed publication admitted."); }
                        catch (ArgumentException) { Check(true, "Raw closed publication grammar refuses aliases/duplicates/noninteger."); }
                    }
                    foreach (var path in new[] { @"C:\Data:stream", @"C:\Mixed/..\secret", @"\\server\share", "/a//b", "/a/../b" })
                    {
                        var invalid = metadata with { References = [new("root", "Invalid") { ProjectId = ProjectId,
                            RootId = "source-root", Location = new("folderPath", "declared", path.StartsWith('/') ? "posix-absolute" : "windows-drive-absolute", path) }] };
                        try { _ = AgentDirectoryContract.PublicationIdentity(main.Submission.ConversationId, member.ContextId,
                            ProjectId, emptyReceipt.CommittedOwnershipRevision, invalid); Check(false, "Invalid literal path admitted."); }
                        catch (ArgumentException) { Check(true, "Invalid literal path refused without resolution."); }
                    }
                    foreach (var invalid in new[]
                    {
                        new AgentDirectoryPublicMetadata(Enumerable.Range(0, 17).Select(x => "term-" + x).ToArray(), [], []),
                        metadata with { References = Enumerable.Range(0, 9).Select(x => new AgentDirectoryReference("root", "Root")
                            { ProjectId = ProjectId, RootId = "root-" + x }).ToArray() },
                        new AgentDirectoryPublicMetadata([new string('x', 64)], [], Enumerable.Range(0, 8).Select(x =>
                            new AgentDirectoryReference("root", "Root") { ProjectId = ProjectId, RootId = "root-" + x,
                                Location = new("folderPath", "declared", "posix-absolute", "/" + new string('x', 1000)) }).ToArray()),
                        new AgentDirectoryPublicMetadata(["term", "TERM"], [], [])
                    })
                    {
                        try { _ = AgentDirectoryContract.PublicationIdentity(main.Submission.ConversationId, member.ContextId,
                            ProjectId, emptyReceipt.CommittedOwnershipRevision, invalid); Check(false, "Metadata bounds admitted."); }
                        catch (ArgumentException) { Check(true, "Declared terms/references/whole-metadata bytes/uniqueness bounded."); }
                    }
                    var foreignReference = Publication(emptyReceipt.CommittedOwnershipRevision,
                        new([], [], [new("context", "Foreign") { ContextId = "not-owned-context" }]));
                    Check(!(await OwnerCall("collaboration.workflow.directory.publish", foreignReference)).Success &&
                        (await ReadOwner(new { limit = 1 })).OwnershipRevision == emptyReceipt.CommittedOwnershipRevision,
                        "Unowned context reference refuses before publication mutation.");
                    var saved = state.Get<MainContextSet>("coordination-contexts", main.Submission.ConversationId)!;
                    state.Put("coordination-owner", member.ConversationId, host.OwnedContexts.Owner(member.ConversationId)! with { DirectoryMetadata = "{}" });
                    try
                    {
                        try { _ = host.OwnedContexts.Owner(member.ConversationId); Check(false, "Invalid present owner metadata admitted."); }
                        catch (ArgumentException) { Check(true, "Direct owner-directory metadata validation refuses malformed present value."); }
                    }
                    finally { state.Put("coordination-owner", member.ConversationId, saved.Members.Single(x => x.ContextId == member.ContextId)); }
                    Check((await ReadOwner(new { limit = 16 })).Items.Count == 6 &&
                        host.Store.Get(main.Id).WaitingForRunIds.SequenceEqual([coordinatorId]) &&
                        host.Store.Get(coordinatorId).WaitingForRunIds.SequenceEqual(workerIds) &&
                        workerIds.All(id => !host.Store.Get(id).IsTerminal) && tools.Executions == 0,
                        "Directory/publication preserves actual Main/Coordinator/workers and introduces no execution authority.");
                    var reserved = host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                        ProjectId, "legacy", ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                        "worker", "Reserved public context", lifetime: "persistent");
                    var reservedRead = await ReadOwner(new { agentId = reserved.ContextId });
                    Check(reservedRead.Detail is { Profile: null, RunId: null } &&
                        reservedRead.Detail.Entry is { BriefSource: "unavailable", Status: "reserved", PublicMetadataDeclared: false },
                        "Unadmitted context has no fabricated accepted brief, availability or public metadata.");
                    host.OwnedContexts.Retire(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId, reserved.ContextId);
                    Check((await ReadOwner(new { agentId = reserved.ContextId })).Detail!.Entry.Retired,
                        "Known retired persistent context remains explicitly retired, not available for work.");
                    try { _ = AgentDirectoryContract.PublicationIdentity(main.Submission.ConversationId, reserved.ContextId,
                        ProjectId, long.MaxValue, AgentDirectoryContract.Empty); Check(false, "Overflow CAS admitted."); }
                    catch (ArgumentException) { Check(true, "Publication overflow refuses before mutation."); }
                    Check(AgentDirectoryContract.ParseRequest(AgentDirectoryContract.Element(new AgentDirectoryRequest(AgentId: member.ContextId))).AgentId == member.ContextId &&
                        AgentDirectoryContract.ParseRequest(AgentDirectoryContract.Element(new AgentDirectoryRequest(Limit: 2))).Limit == 2,
                        "Typed request serialization preserves closed detail/list grammar.");
                    var extraContexts = new List<OwnedConversationContext>();
                    for (var index = 0; index < 57; index++)
                        extraContexts.Add(host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                            ProjectId, "legacy", ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                            "worker", "Additional retained context " + index, lifetime: "persistent"));
                    var defaultFull = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                    Check(defaultFull.Members.Count == 64, "The default policy admits the existing sixty-fourth identity.");
                    try
                    {
                        _ = host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                            ProjectId, "legacy", ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                            "worker", "Default refusal", lifetime: "persistent");
                        Check(false, "Default policy admitted a sixty-fifth identity.");
                    }
                    catch (InvalidOperationException error) when (error.Message.Contains("bounded owned-context limit", StringComparison.Ordinal))
                    {
                        var unchanged = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                        Check(unchanged.Revision == defaultFull.Revision &&
                            unchanged.Members.Select(x => x.ContextId).SequenceEqual(defaultFull.Members.Select(x => x.ContextId)),
                            "Default64 refuses a new identity without changing the saved owner set.");
                    }
                    var policy = config.Get();
                    Check(policy.OwnedContextAdmissionLimit is null,
                        "An absent owned-context policy keeps the historical effective default of 64.");
                    var stalePolicy = CerebralJson.Read<HostSettings>(CerebralJson.Element(policy));
                    policy.OwnedContextAdmissionLimit = 70;
                    config.Save(policy);
                    try { config.Save(stalePolicy); Check(false, "Stale owned-context policy save committed."); }
                    catch (InvalidOperationException error) when (error.Message.Contains("Service settings changed", StringComparison.Ordinal)) { Check(config.Get().OwnedContextAdmissionLimit == 70,
                        "Owned-context policy obeys the existing settings revision CAS."); }
                    var nullPolicy = config.Get();
                    nullPolicy.OwnedContextAdmissionLimit = null;
                    config.Save(nullPolicy);
                    Check(config.Get().OwnedContextAdmissionLimit == 70,
                        "An old client's null policy preserves the current explicit limit.");
                    var omittedObject = System.Text.Json.Nodes.JsonNode.Parse(CerebralJson.Element(config.Get()).GetRawText())!.AsObject();
                    omittedObject.Remove("ownedContextAdmissionLimit");
                    using (var omittedDocument = JsonDocument.Parse(omittedObject.ToJsonString()))
                        config.Save(CerebralJson.Read<HostSettings>(omittedDocument.RootElement));
                    Check(config.Get().OwnedContextAdmissionLimit == 70,
                        "An old client's omitted policy preserves the current explicit limit.");
                    foreach (var invalidLimit in new[] { 0, -1 })
                    {
                        var beforeInvalidPolicy = config.Get();
                        beforeInvalidPolicy.OwnedContextAdmissionLimit = invalidLimit;
                        try { config.Save(beforeInvalidPolicy); Check(false, "Nonpositive owned-context policy committed."); }
                        catch (ArgumentException error) when (error.Message.Contains("must be positive", StringComparison.Ordinal))
                        {
                            Check(config.Get().OwnedContextAdmissionLimit == 70,
                                "Nonpositive policy refuses before changing saved settings.");
                        }
                    }

                    // The six admitted identities and one retired persistent identity above remain exact.
                    for (var index = 57; index < 59; index++)
                        extraContexts.Add(host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                            ProjectId, "legacy", ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                            "worker", "Additional retained context " + index, lifetime: "persistent"));
                    var enlarged = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                    Check(enlarged.Members.Count == 66 && extraContexts.Count == 59 &&
                        extraContexts.All(x => enlarged.Members.Contains(x)),
                        "Configurable admission retains more than 64 actual stable identities without changing an owner.");
                    var largeIds = new HashSet<string>(StringComparer.Ordinal);
                    var largePage = await ReadOwner(new { limit = 16 });
                    while (true)
                    {
                        Check(largePage.Items.Count <= 16 && largePage.Items.All(x => largeIds.Add(x.AgentId)),
                            "Bounded directory pages preserve unique stable IDs above 64 retained identities.");
                        if (!largePage.HasMore) break;
                        largePage = await ReadOwner(new { limit = 16, afterAgentId = largePage.NextAfterAgentId,
                            ownershipRevision = largePage.OwnershipRevision, snapshotToken = largePage.SnapshotToken });
                    }
                    Check(largePage.ScopeComplete && largeIds.Count == enlarged.Members.Count &&
                        enlarged.Members.All(x => largeIds.Contains(x.ContextId)),
                        "Paged public directory covers the full saved owner set without widening the page size.");
                    var lowered = config.Get();
                    lowered.OwnedContextAdmissionLimit = 64;
                    config.Save(lowered);
                    Check(host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId).Members.Count == 66 &&
                        host.OwnedContexts.Require(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId,
                            extraContexts[0].ContextId) == extraContexts[0],
                        "Lowering new admission does not invalidate saved ownership or selected reads.");
                    var same = host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                        ProjectId, "legacy", ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                        "worker", extraContexts[0].DisplayName, reuseContextId: extraContexts[0].ContextId);
                    Check(same.ContextId == extraContexts[0].ContextId && same.ConversationId == extraContexts[0].ConversationId,
                        "A valid same-context reuse remains possible below the saved count.");
                    var receiptReplay = await Publish(Publication(afterWindow.OwnershipRevision, AgentDirectoryContract.Empty));
                    Check(receiptReplay == emptyReceipt, "Lower policy preserves the original retained publication receipt.");
                    var beforeRefusal = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                    try
                    {
                        _ = host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                            ProjectId, "legacy", ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                            "worker", "Refused new identity", lifetime: "persistent");
                        Check(false, "New identity admitted above lowered policy.");
                    }
                    catch (InvalidOperationException error) when (error.Message.Contains("bounded owned-context limit", StringComparison.Ordinal))
                    {
                        var afterRefusal = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                        Check(afterRefusal.Revision == beforeRefusal.Revision &&
                            afterRefusal.Members.Select(x => x.ContextId).SequenceEqual(beforeRefusal.Members.Select(x => x.ContextId)),
                            "Policy refusal leaves the saved owner set and revision unchanged.");
                    }
                    var restoredPolicy = config.Get();
                    restoredPolicy.OwnedContextAdmissionLimit = 70;
                    config.Save(restoredPolicy);
                    var newAfterRestore = host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                        ProjectId, "legacy", ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                        "worker", "Admitted after policy restore", lifetime: "persistent");
                    Check(host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId).Members
                        .Any(x => x.ContextId == newAfterRestore.ContextId),
                        "Restoring admission policy permits one new identity through the ordinary owner transaction.");
                    var beforeLargeAfterimage = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                    try
                    {
                        _ = host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                            ProjectId, "legacy", new string('x', 16 * 1024), ConversationWorkflowModule.DefinitionVersion,
                            "worker", "Oversized afterimage", lifetime: "persistent");
                        Check(false, "Oversized owner afterimage committed.");
                    }
                    catch (InvalidDataException error) when (error.Message.Contains("bounded format", StringComparison.Ordinal))
                    {
                        var afterLargeAfterimage = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                        Check(afterLargeAfterimage.Revision == beforeLargeAfterimage.Revision &&
                            afterLargeAfterimage.Members.Select(x => x.ContextId).SequenceEqual(beforeLargeAfterimage.Members.Select(x => x.ContextId)),
                            "Bounded serialization refuses before either selected ownership row is written.");
                    }
                    var savedRoot = state.Get<MainContextSet>("coordination-contexts", main.Submission.ConversationId)!;
                    state.Put("coordination-contexts", main.Submission.ConversationId,
                        savedRoot with { MainConversationId = new string('r', 4 * 1024 * 1024) });
                    try
                    {
                        try { _ = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                            Check(false, "Oversized selected root admitted."); }
                        catch (InvalidDataException error) when (error.Message.Contains("bounded format", StringComparison.Ordinal)) { Check(true, "Oversized saved root refuses before DTO allocation."); }
                    }
                    finally { state.Put("coordination-contexts", main.Submission.ConversationId, savedRoot); }
                    var malformedRoot = System.Text.Json.Nodes.JsonNode.Parse(CerebralJson.Element(savedRoot).GetRawText())!.AsObject();
                    malformedRoot["Members"] = new System.Text.Json.Nodes.JsonArray();
                    var malformedRootJson = malformedRoot.ToJsonString();
                    using (var malformedRootDocument = JsonDocument.Parse(malformedRootJson))
                        state.Put("coordination-contexts", main.Submission.ConversationId, malformedRootDocument.RootElement);
                    var storedMalformedRootBeforeRead = state.Get<JsonElement>("coordination-contexts",
                        main.Submission.ConversationId).GetRawText();
                    try
                    {
                        try { _ = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                            Check(false, "Alias field in saved root admitted."); }
                        catch (InvalidDataException)
                        {
                            Check(state.Get<JsonElement>("coordination-contexts", main.Submission.ConversationId).GetRawText() == storedMalformedRootBeforeRead,
                                "Malformed saved root refuses without normalization or repair.");
                        }
                    }
                    finally { state.Put("coordination-contexts", main.Submission.ConversationId, savedRoot); }
                    var savedOwner = host.OwnedContexts.Owner(newAfterRestore.ConversationId)!;
                    state.Put("coordination-owner", savedOwner.ConversationId,
                        savedOwner with { DisplayName = new string('o', 16 * 1024) });
                    try
                    {
                        try { _ = host.OwnedContexts.Owner(savedOwner.ConversationId);
                            Check(false, "Oversized selected owner admitted."); }
                        catch (InvalidDataException error) when (error.Message.Contains("bounded format", StringComparison.Ordinal)) { Check(true, "Oversized saved owner refuses before DTO allocation."); }
                    }
                    finally { state.Put("coordination-owner", savedOwner.ConversationId, savedOwner); }
                    var fittingOwner = savedOwner with { DisplayName = new string('A', 512) };
                    var expectedFittingBytes = JsonSerializer.SerializeToUtf8Bytes(fittingOwner, CerebralJson.Options);
                    var fittingBytes = expectedFittingBytes.Length;
                    var fittingPrepared = state.PrepareBoundedRecord("coordination-owner", fittingOwner.ConversationId,
                        fittingOwner, fittingBytes);
                    Check(fittingPrepared.ByteCount == fittingBytes &&
                        Encoding.UTF8.GetBytes(fittingPrepared.Body).SequenceEqual(expectedFittingBytes),
                        "A fitting saved afterimage preserves the ordinary JSON codec byte for byte despite conservative writer reservations.");
                    try
                    {
                        _ = state.PrepareBoundedRecord("coordination-owner", fittingOwner.ConversationId,
                            fittingOwner, fittingBytes - 1);
                        Check(false, "An oversized saved afterimage was prepared.");
                    }
                    catch (InvalidDataException error) when (error.Message.Contains("bounded format", StringComparison.Ordinal))
                    {
                        Check(host.OwnedContexts.Owner(savedOwner.ConversationId) == savedOwner,
                            "An oversized prepared afterimage leaves the saved owner unchanged.");
                    }
                    var legacyRoot = JsonNode.Parse(CerebralJson.Element(savedRoot).GetRawText())!.AsObject();
                    legacyRoot.Remove("retiredPages");
                    var legacyMember = legacyRoot["members"]!.AsArray().Single(item =>
                        item!["conversationId"]!.GetValue<string>() == savedOwner.ConversationId)!.AsObject();
                    legacyMember.Remove("lifetime");
                    legacyMember.Remove("retired");
                    legacyMember.Remove("pendingAdmissionRunId");
                    var legacyOwner = JsonNode.Parse(CerebralJson.Element(savedOwner).GetRawText())!.AsObject();
                    legacyOwner.Remove("lifetime");
                    legacyOwner.Remove("retired");
                    legacyOwner.Remove("pendingAdmissionRunId");
                    using (var legacyRootDocument = JsonDocument.Parse(legacyRoot.ToJsonString()))
                        state.Put("coordination-contexts", main.Submission.ConversationId, legacyRootDocument.RootElement);
                    using (var legacyOwnerDocument = JsonDocument.Parse(legacyOwner.ToJsonString()))
                        state.Put("coordination-owner", savedOwner.ConversationId, legacyOwnerDocument.RootElement);
                    try
                    {
                        Check(host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId)
                                .Members.Any(item => item.ConversationId == savedOwner.ConversationId) &&
                            host.OwnedContexts.Require(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId,
                                savedOwner.ContextId) == savedOwner &&
                            host.OwnedContexts.Owner(savedOwner.ConversationId) == savedOwner,
                            "Supported absent legacy root/member/owner defaults remain readable without a migration.");
                        var legacyReuse = host.OwnedContexts.Reserve(main.Submission.ConversationId, main.Submission.ProfileId,
                            ProjectId, savedOwner.ProfileId, savedOwner.DefinitionId, savedOwner.DefinitionVersion,
                            savedOwner.Role, savedOwner.DisplayName, reuseContextId: savedOwner.ContextId);
                        Check(legacyReuse.ContextId == savedOwner.ContextId,
                            "Supported legacy defaults permit exact saved-context reuse.");
                    }
                    finally
                    {
                        state.Put("coordination-contexts", main.Submission.ConversationId, savedRoot);
                        state.Put("coordination-owner", savedOwner.ConversationId, savedOwner);
                    }
                    var divergentPresent = JsonNode.Parse(CerebralJson.Element(savedRoot).GetRawText())!.AsObject();
                    divergentPresent["retiredPages"] = "0";
                    using (var divergentDocument = JsonDocument.Parse(divergentPresent.ToJsonString()))
                        state.Put("coordination-contexts", main.Submission.ConversationId, divergentDocument.RootElement);
                    try
                    {
                        try { _ = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                            Check(false, "A divergent present legacy field was normalized."); }
                        catch (InvalidDataException error) when (error.Message.Contains("lose stored fields", StringComparison.Ordinal))
                        {
                            Check(true, "A present quoted numeric field is never treated as an absent default.");
                        }
                    }
                    finally { state.Put("coordination-contexts", main.Submission.ConversationId, savedRoot); }
                    var blobJson = Encoding.UTF8.GetBytes(CerebralJson.Element(savedRoot).GetRawText());
                    using (var blobConnection = new SqliteConnection(new SqliteConnectionStringBuilder
                           { DataSource = state.DatabasePath }.ToString()))
                    {
                        blobConnection.Open();
                        using var blobWrite = blobConnection.CreateCommand();
                        blobWrite.CommandText = "UPDATE records SET body=$body WHERE kind='coordination-contexts' AND id=$id";
                        blobWrite.Parameters.Add("$body", SqliteType.Blob).Value = blobJson;
                        blobWrite.Parameters.AddWithValue("$id", main.Submission.ConversationId);
                        Check(blobWrite.ExecuteNonQuery() == 1, "The owned fixture selected exactly one raw storage row.");
                    }
                    try
                    {
                        try { _ = host.OwnedContexts.Read(main.Submission.ConversationId, main.Submission.ProfileId, ProjectId);
                            Check(false, "A JSON BLOB was admitted as a saved TEXT record."); }
                        catch (InvalidDataException error) when (error.Message.Contains("wrong storage type", StringComparison.Ordinal))
                        {
                            Check(true, "A valid JSON BLOB is refused by its actual SQLite storage class.");
                        }
                    }
                    finally { state.Put("coordination-contexts", main.Submission.ConversationId, savedRoot); }
                    var malformedOwner = System.Text.Json.Nodes.JsonNode.Parse(CerebralJson.Element(savedOwner).GetRawText())!.AsObject();
                    malformedOwner["role"] = 42;
                    var malformedOwnerJson = malformedOwner.ToJsonString();
                    using (var malformedOwnerDocument = JsonDocument.Parse(malformedOwnerJson))
                        state.Put("coordination-owner", savedOwner.ConversationId, malformedOwnerDocument.RootElement);
                    var storedMalformedOwnerBeforeRead = state.Get<JsonElement>("coordination-owner",
                        savedOwner.ConversationId).GetRawText();
                    try
                    {
                        try { _ = host.OwnedContexts.Owner(savedOwner.ConversationId);
                            Check(false, "Malformed saved owner admitted."); }
                        catch (InvalidDataException)
                        {
                            Check(state.Get<JsonElement>("coordination-owner", savedOwner.ConversationId).GetRawText() == storedMalformedOwnerBeforeRead,
                                "Malformed saved owner refuses without normalization or repair.");
                        }
                    }
                    finally { state.Put("coordination-owner", savedOwner.ConversationId, savedOwner); }
                    Console.WriteLine($"Agent directory: {checks} actual owned Conversation/native-handler/private SQLite checks with scripted models; no provider, filesystem, live model or installed-state action.");
                }
                finally { await host.DisposeAsync(); }
                return;
            }

            if (ownerOnly)
            {
                try
                {
                    await using var unusedRuntime = new ModelRuntime(state, config.Get, events);
                    using var scheduler = new JobScheduler(state, config, new NeverLegacyExecutor(), unusedRuntime,
                        events, NullLogger<JobScheduler>.Instance, host);
                    var collaborationStore = new CollaborationStore(host.Journal);
                    var communication = new ConversationCommunicationStore(host.Journal);
                    ownedCollaboration = new CollaborationService(collaborationStore,
                        new WorkerCollaborationWorkflowGateway(host, scheduler, collaborationStore),
                        new StoreCollaborationCommunicationGate(communication), events, communication);
                    models.Script.Enqueue("""{"action":"coordinate","instruction":"Coordinate two independent fixture workers."}""");
                    var main = await host.SubmitAsync(new("owner-reply-main", "owner-reply-main-context",
                        "binding-lead", ConversationWorkflowModule.DefinitionId,
                        ConversationWorkflowModule.DefinitionVersion,
                        "Coordinate two bounded workers, then report their actual results.", null,
                        CerebralJson.Element(new { projectId = ProjectId })), null, default);
                    main = await host.Runtime.RunAsync(main.Id);
                    Check(main.Status == WorkflowStatus.Waiting && main.WaitingForRunIds.Count == 1 &&
                        main.State.TryGetProperty("pendingCollaboration", out _) &&
                        main.State.TryGetProperty("taskBudget", out _),
                        "actual Main generation admits the owned Coordinator and retained task budget");
                    var coordinatorId = main.WaitingForRunIds.Single();
                    var forged = JsonNode.Parse(main.State.GetRawText())!.AsObject();
                    forged["phase"] = "model";
                    forged["pendingOwnerReplyRequestId"] = "unbound-owner-reply";
                    var unbound = new ConversationAgentHarness().Advance(new AgentHarnessSnapshot(main with
                    { State = CerebralJson.Element(forged), Status = WorkflowStatus.Running }));
                    Check(unbound.Next is CompleteWorkflow { Success: false } &&
                        host.Store.Get(main.Id).OwnerMessages.Count == 0,
                        "an unbound owner-reply marker cannot turn ordinary Main state into a reply effect");

                    models.QueueDelegation(("legacy", "Return first bounded worker result."),
                        ("legacy-two", "Return second bounded worker result."));
                    var coordinator = await host.Runtime.RunAsync(coordinatorId);
                    Check(coordinator.Status == WorkflowStatus.Waiting && coordinator.WaitingForRunIds.Count == 2 &&
                        coordinator.WaitingForRunIds.All(id => !host.Store.Get(id).IsTerminal),
                        "actual Coordinator retains two unfinished worker attempts");
                    var originalChildren = coordinator.WaitingForRunIds.ToArray();
                    var ownerText = "Please tell me what is underway while those workers continue.";
                    var request = new WorkflowOwnerMessageRequest("owner-reply-request", main.Id, main.Revision, ownerText);
                    var receipt = host.OwnerMessage(request, null);
                    Check(receipt.RunId == main.Id && receipt.MessageEventId.Length > 0 &&
                        host.OwnerMessage(request, null) == receipt,
                        "typed human-owner control accepts once and returns the original same-run receipt");
                    models.Script.Enqueue("""{"action":"reply","text":"Two workers are underway; their results are not confirmed yet."}""");
                    var replied = await host.Runtime.RunAsync(main.Id);
                    var ownerEvents = host.Journal.ReadPage(main.Submission.ConversationId).Events;
                    Check(replied.Status == WorkflowStatus.Waiting &&
                        replied.WaitingForRunIds.SequenceEqual([coordinatorId]) &&
                        replied.OwnerMessages.Single().Outcome == "replied" &&
                        originalChildren.All(id => !host.Store.Get(id).IsTerminal) &&
                        models.SawOwnerReplyOnlySchema && ownerEvents.Any(item =>
                            item.Type == CerebralEventTypes.ToolCall && item.Data is { } data &&
                            data.TryGetProperty("toolName", out var name) &&
                            name.GetString() == WorkerWorkflowEffects.GenerateCommand &&
                            data.GetProperty("commandVersion").GetInt32() == 4) &&
                        ownerEvents.Any(item => item.Type == CerebralEventTypes.Message &&
                            item.Actor.Kind == EventActorKind.Agent &&
                            item.Projection.Human == HumanVisibility.Transcript && item.Data is { } data &&
                            data.TryGetProperty("ownerMessageRequestId", out var id) &&
                            id.GetString() == request.RequestId),
                        "one budget-version-four reply is visible without completing Main or either worker");
                    foreach (var id in originalChildren)
                    {
                        models.Script.Enqueue("""{"action":"final","text":"Bounded worker evidence complete."}""");
                        var completed = await host.Runtime.RunAsync(id);
                        Check(completed.Status == WorkflowStatus.Completed,
                            "one original worker completes without a replacement assignment");
                    }
                    Check(host.Store.ResumeCompletedDependencies().Any(run => run.Id == coordinatorId),
                        "original Coordinator receives only its two admitted workers");
                    models.Script.Enqueue("""{"action":"final","text":"Both original worker results are complete."}""");
                    coordinator = await host.Runtime.RunAsync(coordinatorId);
                    Check(coordinator.Status == WorkflowStatus.Completed &&
                        host.Store.Get(main.Id).WaitingForRunIds.SequenceEqual([coordinatorId]),
                        "Coordinator completes while Main retains its original dependency");
                    Check(host.Store.ResumeCompletedDependencies().Any(run => run.Id == main.Id),
                        "Main joins the same completed Coordinator once after the interim reply");
                    models.Script.Enqueue("""{"action":"final","text":"The original coordinated work is complete."}""");
                    var finalMain = await host.Runtime.RunAsync(main.Id);
                    Check(finalMain.Status == WorkflowStatus.Completed &&
                        finalMain.OwnerMessages.Single().Outcome == "replied" && tools.Executions == 0,
                        "Main completes original work after one interim reply with no physical tool effect");
                    Console.WriteLine($"Main owner reply: {checks} admitted SQLite/scripted-provider checks passed; no live model or tools.");
                }
                finally { await host.DisposeAsync(); }
                return;
            }
            if (childOnly)
            {
                try
                {
                    const string report = "BEGIN_" + "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";
                    var longReport = report + new string('x', 3000) + "REPORT_TAIL";
                    models.QueueDelegation(("legacy", "Return fixture report."));
                    await using var unusedRuntime = new ModelRuntime(state, config.Get, events);
                    using var scheduler = new JobScheduler(state, config, new NeverLegacyExecutor(), unusedRuntime, events,
                        NullLogger<JobScheduler>.Instance, host);
                    var collaborationStore = new CollaborationStore(host.Journal);
                    var communication = new ConversationCommunicationStore(host.Journal);
                    ownedCollaboration = new CollaborationService(collaborationStore,
                        new WorkerCollaborationWorkflowGateway(host, scheduler, collaborationStore),
                        new StoreCollaborationCommunicationGate(communication), events, communication);
                    async Task<WorkflowRun> CreateOwnedCoordinator(string id)
                    {
                        var main = await host.SubmitAsync(new(id + "-main", id + "-main-context", "binding-lead",
                            ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                            "Coordinate one report then inspect it.", null,
                            CerebralJson.Element(new { projectId = ProjectId })), null, default);
                        // Use the saved native Main handoff, so only its actual owned Coordinator
                        // receives delegation support. The scheduler/runtime remain unstarted.
                        var coordinate = effects.Commands.Single(item =>
                            item.Descriptor.Id == WorkerWorkflowEffects.OwnedCoordinateCommand);
                        var coordinateArguments = CerebralJson.Element(new { requestId = id + "-owned-coordinate",
                            instruction = "Coordinate one report then inspect it." });
                        main = host.Store.TryClaim(main.Id)!;
                        main = host.Store.ApplyStep(main.Id, main.Revision, new(WorkflowContract.EmptyObject,
                            new InvokeWorkflowCommand(coordinate.Descriptor.Id, 1, coordinateArguments)), coordinate.Descriptor);
                        main = host.Store.DispatchEffect(main.Id, main.Revision);
                        var coordinateStarted = Stopwatch.GetTimestamp();
                        var coordinateResult = await coordinate.ExecuteAsync(new(main.Effect!.Id, main.Submission,
                            main.Effect.Arguments)
                            { RunId = main.Id }, default);
                        var coordinateElapsed = Math.Max(1, (long)Stopwatch.GetElapsedTime(coordinateStarted).TotalMilliseconds);
                        if (coordinateResult.State != WorkflowEffectState.Succeeded || coordinateResult.Data is not { } coordinateData)
                            throw new InvalidOperationException("Actual owned coordination failed: " + coordinateResult.Error);
                        var coordinateReceipt = CerebralJson.Read<WorkerWorkflowEffects.ToolData>(coordinateData);
                        using var coordinateBody = JsonDocument.Parse(coordinateReceipt.Content);
                        var coordinator = host.Store.Get(coordinateBody.RootElement.GetProperty("targetRunId").GetString()!);
                        var member = host.OwnedContexts.Owner(coordinator.Submission.ConversationId);
                        var actualAttempt = collaborationStore.Get(coordinateBody.RootElement.GetProperty("taskId").GetString()!);
                        Check(ConversationRolePolicy.IsMain(main.Submission) &&
                            !ConversationRolePolicy.IsMain(coordinator.Submission) &&
                            actualAttempt.AttemptId == coordinator.Id && actualAttempt.TargetRunId == coordinator.Id &&
                            actualAttempt.SourceRunId == main.Id && member is { Role: "coordinator" } &&
                            member.MainConversationId == main.Submission.ConversationId &&
                            coordinator.Submission.ProjectId == ProjectId,
                            "Saved Main action creates the exact owned Coordinator and actual collaboration attempt.");
                        host.Store.CompleteEffect(main.Id, main.Effect.Id, coordinateResult, coordinateElapsed);
                        return coordinator;
                    }
                    var parent = await CreateOwnedCoordinator("child-reader");
                    var waiting = await host.Runtime.RunAsync(parent.Id);
                    if (waiting.Status != WorkflowStatus.Waiting || waiting.WaitingForRunIds.Count != 1)
                    {
                        var diagnostic = waiting.Error ?? waiting.WaitingReason ?? "";
                        if (diagnostic.Contains('{') || diagnostic.Contains('[')) diagnostic = "[structured omitted]";
                        diagnostic = System.Text.RegularExpressions.Regex.Replace(diagnostic,
                            @"(?i)\b[a-z]:\S*|\\\\\S*", "[path]", System.Text.RegularExpressions.RegexOptions.None,
                            TimeSpan.FromMilliseconds(100));
                        diagnostic = new string(diagnostic.Take(512).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
                        Console.WriteLine($"Barrier diagnostic: status={waiting.Status}; error={diagnostic}; " +
                            $"waitCount={waiting.WaitingForRunIds.Count}; preparations={models.Preparations}; " +
                            $"remaining={models.Script.Count}; last={models.LastAction}");
                    }
                    Check(waiting.Status == WorkflowStatus.Waiting && waiting.WaitingForRunIds.Count == 1,
                        "Actual Conversation delegates and preserves its barrier.");
                    var childId = waiting.WaitingForRunIds.Single();
                    models.Script.Enqueue(JsonSerializer.Serialize(new { action = "final", text = longReport }));
                    var child = await host.Runtime.RunAsync(childId);
                    Check(child.Status == WorkflowStatus.Completed, "Actual owned child completes only via scripted provider.");
                    var joined = host.Store.ResumeCompletedDependencies().Single(run => run.Id == parent.Id);
                    var emitted = joined.Signal.Data.GetProperty("children")[0];
                    var current = new ChildOutcomeHandle(childId, emitted.GetProperty("revision").GetInt64(),
                        emitted.GetProperty("outcomeSha256").GetString()!);
                    var oldOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
                    var oldBytes = Encoding.UTF8.GetBytes(JsonSerializer.SerializeToElement(
                        new { child.Id, child.Revision, child.Status, child.Result, child.Error }, oldOptions).GetRawText());
                    Check(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(oldBytes)) == current.OutcomeSha256,
                        "Shared producer is byte-identical to the original formula.");
                    models.Script.Enqueue(JsonSerializer.Serialize(new { action = "childResult", runId = current.RunId,
                        revision = current.Revision, outcomeSha256 = current.OutcomeSha256, offset = 0, limit = 4096 }));
                    models.Script.Enqueue("""{"action":"questions","fields":[{"id":"hold","label":"Hold?","description":"Controlled wait.","required":false}]}""");
                    waiting = await host.Runtime.RunAsync(parent.Id);
                    Check(waiting.Status == WorkflowStatus.Waiting && models.SawChildSchema && models.SawChildPage,
                        "Actual schema/action/handler/SQLite/page reaches the same Conversation without physical tools.");
                    Check(models.SawTail && tools.Executions == 0, "Exact tail survives truncation without replay/native tools.");
                    var resultEvent = host.Journal.ReadPreviousPage(parent.Submission.ConversationId, limit:32).Events
                        .Where(item => item.Type == CerebralEventTypes.ToolResult &&
                            item.Actor.Kind == EventActorKind.Tool && item.Actor.Id == ChildOutcomeContract.CommandId)
                        .OrderBy(item => item.Sequence).LastOrDefault();
                    var receipt = resultEvent?.Data is { } resultData
                        ? resultData.Deserialize<ToolResultData>(CerebralJson.Options) : null;
                    var nativeResult = receipt is { ToolName: ChildOutcomeContract.CommandId }
                        ? host.Store.GetEffectResult(parent.Id, receipt.CallId) : null;
                    var admittedPage = nativeResult is { State: WorkflowEffectState.Succeeded, Data: { } nativeData }
                        ? ChildOutcomeContract.ParseRead(nativeData) : null;
                    Check(receipt?.Success == true && admittedPage is { Disposition: "page", Status: WorkflowStatus.Completed } &&
                        admittedPage.ParentRunId == parent.Id && admittedPage.Requested == current && admittedPage.Current == current &&
                        admittedPage.Page is { Offset: 0, Limit: 4096 } fragment &&
                        fragment.Json.Contains("REPORT_TAIL", StringComparison.Ordinal),
                        "The native child-result receipt is this exact terminal child and page, not a matching prompt fragment.");
                    host.Store.Resume(parent.Id, waiting.Revision);

                    var handler = effects.Commands.Single(item => item.Descriptor.Id == ChildOutcomeContract.CommandId);
                    async Task<WorkflowCommandResult> Read(JsonElement args)
                    {
                        var run = host.Store.Get(parent.Id);
                        var claimed = host.Store.TryClaim(run.Id) ?? throw new InvalidOperationException("Read parent not queued.");
                        var prepared = host.Store.ApplyStep(run.Id, claimed.Revision,
                            new(claimed.State, new InvokeWorkflowCommand(handler.Descriptor.Id, 1, args)), handler.Descriptor);
                        var dispatched = host.Store.DispatchEffect(run.Id, prepared.Revision);
                        var ctx = new WorkflowCommandContext(dispatched.Effect!.Id, dispatched.Submission,
                            dispatched.Effect.Arguments) { RunId = run.Id };
                        var readStarted = Stopwatch.GetTimestamp();
                        var outcome = await handler.ExecuteAsync(ctx, default);
                        var readElapsed = Math.Max(1, (long)Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds);
                        host.Store.CompleteEffect(run.Id, ctx.EffectId, outcome, readElapsed);
                        return outcome;
                    }
                    JsonElement Args(ChildOutcomeHandle handle, int offset = 0, int limit = 4096) =>
                        CerebralJson.Element(new { runId = handle.RunId, revision = handle.Revision,
                            outcomeSha256 = handle.OutcomeSha256, offset, limit });
                    var stale = await Read(Args(current with { Revision = current.Revision - 1 }));
                    var staleData = ChildOutcomeContract.ParseRead(stale.Data!.Value);
                    Check(stale.State == WorkflowEffectState.Succeeded && staleData.Disposition == "stale" &&
                        staleData.Page is null && staleData.Current == current, "Stale is metadata-only, explicit restart usable.");
                    var fresh = await Read(Args(staleData.Current!, 0));
                    var page = ChildOutcomeContract.ParseRead(fresh.Data!.Value);
                    Check(page.Disposition == "page" && page.Page!.Json == Encoding.UTF8.GetString(oldBytes),
                        "Explicit fresh restart preserves exact original envelope bytes.");
                    var digest = await Read(Args(current with { OutcomeSha256 = new string('0', 64) }));
                    Check(digest.State == WorkflowEffectState.Succeeded && ChildOutcomeContract.ParseRead(digest.Data!.Value).Page is null,
                        "Wrong digest cannot receive bytes or silently current-forward.");
                    foreach (var (offset, limit) in new[] { (-1, 4096), (0, 3), (0, 16385), (oldBytes.Length + 1, 4096) })
                        Check((await Read(Args(current, offset, limit))).State == WorkflowEffectState.Failed,
                            "Actual bounds refuse without clamping.");
                    var foreign = await CreateOwnedCoordinator("foreign-reader");
                    var foreignDelegate = effects.Commands.Single(item => item.Descriptor.Id == WorkerWorkflowEffects.DelegateCommand);
                    var legacyRevision = state.Get<AgentProfile>("agent", "legacy")!.Revision;
                    var foreignArguments = CerebralJson.Element(new
                    { assignments = new[] { new { profileId = "legacy", profileRevision = legacyRevision, instruction = "Foreign." } } });
                    foreign = host.Store.TryClaim(foreign.Id)!;
                    foreign = host.Store.ApplyStep(foreign.Id, foreign.Revision,
                        new(foreign.State, new InvokeWorkflowCommand(foreignDelegate.Descriptor.Id, 1, foreignArguments)),
                        foreignDelegate.Descriptor);
                    foreign = host.Store.DispatchEffect(foreign.Id, foreign.Revision);
                    var foreignContext = new WorkflowCommandContext(foreign.Effect!.Id, foreign.Submission,
                        foreign.Effect.Arguments)
                        { RunId = foreign.Id };
                    var foreignStarted = Stopwatch.GetTimestamp();
                    var foreignResult = await foreignDelegate.ExecuteAsync(foreignContext, default);
                    var foreignElapsed = Math.Max(1, (long)Stopwatch.GetElapsedTime(foreignStarted).TotalMilliseconds);
                    host.Store.CompleteEffect(foreign.Id, foreignContext.EffectId, foreignResult, foreignElapsed);
                    var foreignChildren = host.Store.ChildRunIds(foreign.Id);
                    Check(foreignResult.State == WorkflowEffectState.Succeeded && foreignChildren.Count == 1,
                        "The second owned Coordinator admits exactly one actual foreign child.");
                    var foreignId = foreignChildren.Single();
                    Check((await Read(Args(current with { RunId = foreignId }))).State == WorkflowEffectState.Failed,
                        "Foreign child selector fails before refresh metadata.");
                    var second = effects.Commands.Single(item => item.Descriptor.Id == WorkerWorkflowEffects.DelegateCommand);
                    var queued = host.Store.TryClaim(parent.Id)!;
                    var delegation = CerebralJson.Element(new { assignments = new[] { new { profileId = "legacy", profileRevision = legacyRevision, instruction = "Not run." } } });
                    var prepared2 = host.Store.ApplyStep(parent.Id, queued.Revision,
                        new(queued.State, new InvokeWorkflowCommand(second.Descriptor.Id, 1, delegation)), second.Descriptor);
                    var dispatched2 = host.Store.DispatchEffect(parent.Id, prepared2.Revision);
                    var ctx2 = new WorkflowCommandContext(dispatched2.Effect!.Id, dispatched2.Submission,
                        dispatched2.Effect.Arguments) { RunId = parent.Id };
                    var secondStarted = Stopwatch.GetTimestamp();
                    var created = await second.ExecuteAsync(ctx2, default);
                    var secondElapsed = Math.Max(1, (long)Stopwatch.GetElapsedTime(secondStarted).TotalMilliseconds);
                    host.Store.CompleteEffect(parent.Id, ctx2.EffectId, created, secondElapsed);
                    var liveId = created.Data!.Value.GetProperty("runIds").EnumerateArray().Select(v => v.GetString()!).Single();
                    Check((await Read(Args(new(liveId, 1, new string('0', 64))))).State == WorkflowEffectState.Failed,
                        "Own nonterminal child gives neither body nor refresh.");
                    host.Store.Cancel(liveId);
                    var cancelled = await Read(Args(new(liveId, 1, new string('0', 64))));
                    var cancelledHandle = ChildOutcomeContract.ParseRead(cancelled.Data!.Value).Current!;
                    var cancelledPage = ChildOutcomeContract.ParseRead((await Read(Args(cancelledHandle))).Data!.Value);
                    Check(cancelledPage.Status == WorkflowStatus.Cancelled && cancelledPage.Disposition == "page",
                        "Read success preserves actual cancelled state, never execution success.");
                    Check((await Read(Args(current with { RunId = "absent-child" }))).State == WorkflowEffectState.Failed,
                        "Absent selector fails without refresh.");
                    static string ReplaceExact(string json, string before, string after)
                    {
                        if (!json.Contains(before, StringComparison.Ordinal))
                            throw new InvalidOperationException("The malformed child-read fixture token is absent.");
                        return json.Replace(before, after, StringComparison.Ordinal);
                    }
                    var rawRequest = JsonSerializer.Serialize(Args(current));
                    foreach (var raw in new[]
                    {
                        ReplaceExact(rawRequest, "\"revision\":" + current.Revision, "\"revision\":true"),
                        ReplaceExact(rawRequest, "\"runId\":", "\"RunId\":"),
                        rawRequest.Insert(1, "\"runId\":\"duplicate\","),
                        ReplaceExact(rawRequest, "\"limit\":4096", "\"limit\":null")
                    })
                    {
                        using var invalid = JsonDocument.Parse(raw);
                        Check((await Read(invalid.RootElement.Clone())).State == WorkflowEffectState.Failed,
                            "Distinct raw type/case/duplicate/null fields refuse without credit.");
                    }
                    var utf = Encoding.UTF8.GetBytes("éabcé");
                    var utfPage = ChildOutcomeContract.CreatePage(utf, 0, 4);
                    Check(utfPage.Json == "éab" && utfPage.NextOffset == 4 && utfPage.Truncated,
                        "Actual slicer advances exact UTF8 bytes (data-only control).");
                    var splitRefused = false;
                    try { ChildOutcomeContract.CreatePage(utf, 1, 4); } catch (ArgumentException) { splitRefused = true; }
                    Check(splitRefused, "Actual slicer refuses interior UTF8 offset without clamp.");
                    // Parse the actual handler response, then mutate only its shape.
                    var valid = (await Read(Args(current))).Data!.Value;
                    var rawResult = JsonSerializer.Serialize(valid);
                    foreach (var raw in new[]
                    {
                        ReplaceExact(rawResult, "\"schemaVersion\":1", "\"schemaVersion\":true"),
                        rawResult.Insert(1, "\"SchemaVersion\":1,"),
                        ReplaceExact(rawResult, "\"disposition\":\"page\"", "\"disposition\":\"stale\"")
                    })
                    {
                        using var invalid = JsonDocument.Parse(raw);
                        var refused = false;
                        try { ChildOutcomeContract.ParseRead(invalid.RootElement); } catch (InvalidDataException) { refused = true; }
                        Check(refused, "Actual-result type/case/stale-body shape refuses.");
                    }
                    Check(host.Store.Get(childId).Revision == child.Revision &&
                        models.Preparations == 4 && tools.Executions == 0, "Reader is read-only; no extra generation or tools.");
                    Console.WriteLine($"Child outcome: {checks} checks (actual owned engine/handler/private SQLite; scripted models only).");
                }
                finally { await host.DisposeAsync(); }
                return;
            }
            async Task CheckUnavailableCatalog(string id)
            {
                var catalog = await Invoke(id, WorkerWorkflowEffects.CatalogCommand, WorkflowContract.EmptyObject);
                Check(catalog.Result.State == WorkflowEffectState.Succeeded &&
                    catalog.Result.Data!.Value.GetProperty("helpers").EnumerateArray()
                        .Any(item => item.GetProperty("id").GetString() == "legacy") &&
                    !catalog.Result.Data.Value.GetProperty("helpers").EnumerateArray()
                        .Any(item => item.GetProperty("id").GetString() == "programmer"),
                    "An invalid optional helper is omitted without breaking ordinary helper discovery: " + id + ".");
                host.Store.CompleteEffect(catalog.Parent.Id, catalog.Context.EffectId, catalog.Result);
                host.Store.Cancel(catalog.Parent.Id);
            }
            async Task RejectBinding(string id, JsonElement binding, bool hasRequiredGrants = true, bool verifyCatalog = false)
            {
                SetBinding(binding, hasRequiredGrants);
                // The valid legacy helper is first. A bad second binding must be rejected before
                // admission begins, rather than leaving an avoidable partially admitted wave.
                var wave = await Invoke("reject-" + id, WorkerWorkflowEffects.DelegateCommand, Assignments());
                Check(wave.Result.State == WorkflowEffectState.Failed && !string.IsNullOrWhiteSpace(wave.Result.Error),
                    "Invalid helper binding is a visible ordinary rejection: " + id + ". " + wave.Result.Error);
                Check(host.Store.ChildRunIds(wave.Parent.Id).Count == 0,
                    "The complete wave is validated before any child is admitted: " + id + ".");
                host.Store.CompleteEffect(wave.Parent.Id, wave.Context.EffectId, wave.Result);
                host.Store.Cancel(wave.Parent.Id);
                if (verifyCatalog) await CheckUnavailableCatalog("invalid-binding-" + id + "-catalog");
            }

            await RejectBinding("unsupported-schema", Binding(acceptedInput, schemaVersion: 2));
            await RejectBinding("unknown-definition", Binding(acceptedInput, definitionId: "fixture.programming:missing"));
            await RejectBinding("unknown-version", Binding(acceptedInput, definitionVersion: "9.0.0"));
            await RejectBinding("invalid-input", Binding(CerebralJson.Element(new { rootPath = root })));
            await RejectBinding("extra-input-field", Binding(CerebralJson.Element(new
                { rootPath = root, projectFile = "fixture.csproj", projectId = "other-project" })));
            await RejectBinding("missing-grants", Binding(acceptedInput), hasRequiredGrants: false);
            await RejectBinding("recursive-delegation-grant", Binding(acceptedInput,
                definitionId: ProgrammingFixtureDefinition.DelegateId), verifyCatalog: true);
            await RejectBinding("recursive-collaboration-grant", Binding(acceptedInput,
                definitionId: ProgrammingFixtureDefinition.CollaborateId), verifyCatalog: true);
            await RejectBinding("project-substitution", Binding(CerebralJson.Element(new { projectId = "other-project" }),
                ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion));
            await RejectBinding("extra-setting-field", CerebralJson.Element(new
            {
                schemaVersion = 1, definitionId = ProgrammingFixtureDefinition.Id,
                definitionVersion = ProgrammingFixtureDefinition.Version, input = acceptedInput, unexpected = true
            }));
            await RejectBinding("nonobject-input", Binding(CerebralJson.Element("not an input object")));
            await RejectBinding("missing-setting-field", CerebralJson.Element(new
            {
                schemaVersion = 1, definitionId = ProgrammingFixtureDefinition.Id,
                definitionVersion = ProgrammingFixtureDefinition.Version
            }));
            var oversizedText = Binding(acceptedInput).GetRawText()
                .Replace("fixture.csproj", new string('é', 4000) + ".csproj", StringComparison.Ordinal);
            using (var oversized = JsonDocument.Parse(oversizedText))
            {
                Check(Encoding.UTF8.GetByteCount(oversizedText) > 8192 && oversizedText.Length < 8192,
                    "The oversized fixture crosses the UTF-8 byte bound while remaining below 8192 characters.");
                await RejectBinding("utf8-size", oversized.RootElement);
            }
            Check(models.Preparations == 0 && plugin.Definition.Advances == 0 &&
                plugin.DelegateDefinition.Advances == 0 && plugin.CollaborateDefinition.Advances == 0 && tools.Executions == 0,
                "Rejected waves execute no model, plugin workflow or semantic tool.");
            await CheckUnavailableCatalog("invalid-binding-catalog");

            SetBinding(Binding(acceptedInput));
            var catalog = await Invoke("binding-catalog", WorkerWorkflowEffects.CatalogCommand, WorkflowContract.EmptyObject);
            Check(catalog.Result.State == WorkflowEffectState.Succeeded, "Helper catalog is available through actual command admission.");
            var helper = catalog.Result.Data!.Value.GetProperty("helpers").EnumerateArray()
                .Single(item => item.GetProperty("id").GetString() == "programmer");
            var advertisedWorkflow = helper.GetProperty("workflow");
            Check(advertisedWorkflow.GetProperty("definitionId").GetString() == ProgrammingFixtureDefinition.Id &&
                advertisedWorkflow.GetProperty("definitionVersion").GetString() == ProgrammingFixtureDefinition.Version &&
                advertisedWorkflow.GetProperty("description").GetString() == "Deterministic programming-shaped workflow" &&
                advertisedWorkflow.EnumerateObject().Count() == 3,
                "The helper advertises only its exact compact workflow identity and description.");
            Check(!helper.GetRawText().Contains(root, StringComparison.Ordinal) &&
                !helper.GetRawText().Contains("rootPath", StringComparison.Ordinal) &&
                !helper.GetRawText().Contains("projectFile", StringComparison.Ordinal) &&
                !helper.GetRawText().Contains("schemaVersion", StringComparison.Ordinal),
                "The helper catalog excludes configured input and private settings.");
            host.Store.CompleteEffect(catalog.Parent.Id, catalog.Context.EffectId, catalog.Result);
            host.Store.Cancel(catalog.Parent.Id);

            // This helper is valid only for the accepted parent project. A supplied effect context
            // with the same owner IDs may vary ProjectId or ParentRunId, but cannot choose helper metadata.
            var projectBound = CerebralJson.Read<AgentProfile>(
                CerebralJson.Element(state.Get<AgentProfile>("agent", "legacy")!));
            projectBound.Id = "project-bound";
            projectBound.Name = "project-bound";
            projectBound.PluginSettings[SettingsKey] = Binding(CerebralJson.Element(new { projectId = ProjectId }),
                ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion);
            state.Put("agent", projectBound.Id, projectBound);
            var pagedCatalog = await Invoke("binding-catalog-v2", WorkerWorkflowEffects.CatalogCommand,
                WorkflowContract.EmptyObject, commandVersion: 2);
            Check(pagedCatalog.Result.State == WorkflowEffectState.Succeeded,
                "Version-two helper catalog is admitted through the actual workflow command registry.");
            WorkflowSchema.Validate(pagedCatalog.Result.Data!.Value, pagedCatalog.Handler.Descriptor.OutputSchema);
            var acceptedPage = pagedCatalog.Result.Data!.Value
                .Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options)!;
            var changedProject = pagedCatalog.Context with
                { Submission = pagedCatalog.Context.Submission with { ProjectId = "different-project" } };
            var changedParent = pagedCatalog.Context with
                { Submission = pagedCatalog.Context.Submission with { ParentRunId = "foreign-parent" } };
            var projectResult = await pagedCatalog.Handler.ExecuteAsync(changedProject, default);
            var parentResult = await pagedCatalog.Handler.ExecuteAsync(changedParent, default);
            if (projectResult.Data is { } projectData) WorkflowSchema.Validate(projectData, pagedCatalog.Handler.Descriptor.OutputSchema);
            if (parentResult.Data is { } parentData) WorkflowSchema.Validate(parentData, pagedCatalog.Handler.Descriptor.OutputSchema);
            var projectPage = projectResult.Data?.Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options);
            var parentPage = parentResult.Data?.Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options);
            Check(projectResult.State == WorkflowEffectState.Succeeded && parentResult.State == WorkflowEffectState.Succeeded &&
                acceptedPage.Helpers is { } acceptedHelpers && projectPage?.Helpers is { } projectHelpers &&
                parentPage?.Helpers is { } parentHelpers &&
                acceptedHelpers.Any(item => item.Id == "project-bound") &&
                projectHelpers.Select(item => item.Id).SequenceEqual(acceptedHelpers.Select(item => item.Id)) &&
                parentHelpers.Select(item => item.Id).SequenceEqual(acceptedHelpers.Select(item => item.Id)) &&
                models.Preparations == 0 && tools.Executions == 0,
                "Version-two helper metadata follows durable accepted project and parent identity, not same-owner supplied context fields.");
            host.Store.CompleteEffect(pagedCatalog.Parent.Id, pagedCatalog.Context.EffectId, pagedCatalog.Result);
            host.Store.Cancel(pagedCatalog.Parent.Id);

            var accepted = await Invoke("mixed-harness-wave", WorkerWorkflowEffects.DelegateCommand, Assignments());
            Check(accepted.Result.State == WorkflowEffectState.Succeeded, "Legacy Conversation and configured plugin children are admitted together.");
            var children = host.Store.ChildRunIds(accepted.Parent.Id).Select(host.Store.Get).ToArray();
            Check(children.Length == 2, "Exactly the two selected independent helpers are durable.");
            var legacy = children.Single(child => child.Submission.ProfileId == "legacy");
            var programmed = children.Single(child => child.Submission.ProfileId == "programmer");
            Check(legacy.Submission.DefinitionId == ConversationWorkflowModule.DefinitionId &&
                legacy.Submission.DefinitionVersion == ConversationWorkflowModule.DefinitionVersion &&
                legacy.Submission.Input.GetProperty("projectId").GetString() == ProjectId,
                "An unconfigured helper retains the legacy Conversation binding and project input.");
            Check(programmed.Submission.DefinitionId == ProgrammingFixtureDefinition.Id,
                "The configured helper keeps its exact registered workflow ID; observed " + programmed.Submission.DefinitionId + ".");
            Check(programmed.Submission.DefinitionVersion == ProgrammingFixtureDefinition.Version,
                "The configured helper keeps its exact registered workflow version; observed " + programmed.Submission.DefinitionVersion + ".");
            Check(JsonElement.DeepEquals(programmed.Submission.Input, acceptedInput),
                "The configured helper keeps its complete admitted input. Expected " + acceptedInput.GetRawText() +
                "; observed " + programmed.Submission.Input.GetRawText() + ".");
            Check(programmed.Submission.ProjectId == ProjectId && !programmed.Submission.Input.TryGetProperty("projectId", out _),
                "The plugin child's project is inherited host metadata, independent of its strict input schema.");
            Check(children.All(child => child.Submission.ParentRunId == accepted.Parent.Id &&
                child.Submission.ProjectId == ProjectId &&
                child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.coordination" }) &&
                children.Select(child => child.Submission.ConversationId).Append(accepted.Parent.Submission.ConversationId).Distinct().Count() == 3,
                "Both children preserve host lineage/project provenance and separate conversations.");
            Check(children.All(child =>
            {
                var snapshot = WorkerExecutionSnapshot.Read(child.Submission.SettingsSnapshot);
                return snapshot.Profile.Role == "helper" && snapshot.Profile.ContextTokens == 8192 &&
                    snapshot.Profile.ResponseTokens == 1024 && snapshot.AllowedRoots.SequenceEqual(new[] { root }) &&
                    !snapshot.Capabilities.Contains("agents.delegate") && !snapshot.Capabilities.Contains("agents.collaborate") &&
                    !snapshot.Profile.Capabilities.Contains("agents.delegate") && !snapshot.Profile.Capabilities.Contains("agents.collaborate") &&
                    snapshot.Profile.PluginSettings.Count == 0;
            }), "Child snapshots retain their own limits/root while stripping recursive grants and arbitrary settings.");
            var packages = WorkerExecutionSnapshot.Read(programmed.Submission.SettingsSnapshot).PackageBindings;
            Check(packages.Any(package => package.Id == ProgrammingFixtureModule.ModuleId &&
                package.Version == ProgrammingFixtureDefinition.Version && package.Generation == "binding-fixture-generation") &&
                packages.Any(package => package.Id == WorkerWorkflowEffects.ModuleId),
                "The alternate child's exact feature generation and host package are frozen at admission.");
            var savedPlan = state.Get<JsonElement>("coordination-plan", accepted.Context.EffectId).GetRawText();
            Check(savedPlan.Contains(ProgrammingFixtureDefinition.Id, StringComparison.Ordinal) &&
                savedPlan.Contains(ProgrammingFixtureDefinition.Version, StringComparison.Ordinal) &&
                savedPlan.Contains("fixture.csproj", StringComparison.Ordinal),
                "The committed delegation plan retains the resolved immutable workflow binding.");

            Check((await host.Runtime.RunAsync(legacy.Id)).Status == WorkflowStatus.Completed,
                "The legacy Conversation child completes with deterministic model behavior.");
            Check((await host.Runtime.RunAsync(programmed.Id)).Status == WorkflowStatus.Completed,
                "The registered deterministic plugin-shaped child completes through the actual engine runtime.");
            var pluginResult = host.Store.Get(programmed.Id).Result!.Value;
            Check(JsonElement.DeepEquals(pluginResult.GetProperty("bindingInput"), acceptedInput),
                "The plugin consumes the complete admitted input. Expected " + acceptedInput.GetRawText() +
                "; observed " + pluginResult.GetProperty("bindingInput").GetRawText() + ".");
            Check(plugin.Definition.Advances == 1 && models.Preparations == 1 && tools.Executions == 0,
                "The plugin executes once with no compiler or semantic effects; only the legacy child uses deterministic generation.");
            Check(!models.SawParentPrivateContext && !models.SawDelegationGrammar,
                "The Conversation child receives no parent transcript or recursive delegation grammar.");

            var beforeRetry = children.Select(child => CerebralJson.Element(host.Store.Get(child.Id)).GetRawText()).ToArray();
            SetBinding(Binding(CerebralJson.Element(new { rootPath = root, projectFile = "replacement.csproj" })));
            var decisionsBeforeRetry = engine.Status().CommittedDecisions;
            var repeated = await accepted.Handler.ExecuteAsync(accepted.Context, default);
            Check(repeated.State == WorkflowEffectState.Succeeded &&
                repeated.Data!.Value.GetRawText() == accepted.Result.Data!.Value.GetRawText() &&
                repeated.ProviderReceiptId == accepted.Context.EffectId,
                "A repeated effect retrieves the original child identities after helper binding changes.");
            Check(host.Store.ChildRunIds(accepted.Parent.Id).SequenceEqual(children.Select(child => child.Id)) &&
                children.Select(child => CerebralJson.Element(host.Store.Get(child.Id)).GetRawText()).SequenceEqual(beforeRetry) &&
                state.Get<JsonElement>("coordination-plan", accepted.Context.EffectId).GetRawText() == savedPlan &&
                engine.Status().CommittedDecisions == decisionsBeforeRetry,
                "Retry neither retargets saved children nor replaces the plan or reruns engine planning.");
            host.Store.CompleteEffect(accepted.Parent.Id, accepted.Context.EffectId, accepted.Result);
            var parentClaim = host.Store.TryClaim(accepted.Parent.Id)!;
            host.Store.ApplyStep(parentClaim.Id, parentClaim.Revision,
                new(WorkflowContract.EmptyObject, new WaitForWorkflowRuns(children.Select(child => child.Id).ToArray())));
            var collected = host.Store.ResumeCompletedDependencies().Single(run => run.Id == accepted.Parent.Id);
            var outcomes = collected.Signal.Data.GetProperty("children").EnumerateArray().ToArray();
            var outcomeDiagnostic = collected.Signal.Data.GetRawText();
            Check(collected.Signal.Kind == WorkflowSignalKind.DependencyResults,
                "The existing barrier returns a dependency-result signal; observed " + collected.Signal.Kind + ". " + outcomeDiagnostic);
            Check(outcomes.Length == 2 && outcomes.Select(item => item.GetProperty("runId").GetString())
                .OrderBy(id => id, StringComparer.Ordinal)
                .SequenceEqual(children.Select(child => child.Id).OrderBy(id => id, StringComparer.Ordinal)),
                "The barrier contains exactly one outcome for each admitted child. " + outcomeDiagnostic);
            foreach (var originalChild in children)
            {
                var terminalChild = host.Store.Get(originalChild.Id);
                var outcome = outcomes.Single(item => item.GetProperty("runId").GetString() == terminalChild.Id);
                Check(outcome.GetProperty("status").GetString() == "Completed" &&
                    outcome.GetProperty("profileId").GetString() == terminalChild.Submission.ProfileId &&
                    outcome.GetProperty("revision").GetInt64() == terminalChild.Revision &&
                    !outcome.GetProperty("truncated").GetBoolean() &&
                    outcome.GetProperty("outcomeSha256").GetString() is { Length: 64 } digest && digest.All(Uri.IsHexDigit),
                    "The barrier preserves terminal status, profile, revision and a bounded sealed-outcome handle for " +
                    terminalChild.Submission.ProfileId + ". " + outcomeDiagnostic);
            }
            var legacyResult = host.Store.Get(legacy.Id).Result!.Value;
            Check(legacyResult.GetProperty("summary").GetString() == "LEGACY_EVIDENCE",
                "The retained Conversation child still contains its exact expected evidence. " + legacyResult.GetRawText());
            var legacyOutcome = outcomes.Single(item => item.GetProperty("runId").GetString() == legacy.Id);
            Check(legacyOutcome.GetProperty("summary").GetString() == "LEGACY_EVIDENCE",
                "The Conversation barrier outcome projects its exact declared summary evidence. " + outcomeDiagnostic);
            var programmedOutcome = outcomes.Single(item => item.GetProperty("runId").GetString() == programmed.Id);
            Check(pluginResult.GetProperty("text").GetString() == "PROGRAM_EVIDENCE" &&
                programmedOutcome.GetProperty("summary").GetString() == "PROGRAM_EVIDENCE",
                "The plugin child retains its exact evidence and the barrier projects its declared text result. " + outcomeDiagnostic);
            host.Store.Cancel(accepted.Parent.Id);
            Check(engine.Status().Error is null, "Binding rejections remain ordinary work evidence and leave the engine healthy.");
            Console.WriteLine($"Coordination harness binding checks passed: {checks} (actual engine/admission/SQLite; deterministic workflow/model, no compiler or live inference).");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                !Path.GetFileName(root).StartsWith("cerebral-coordination-binding-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unsafe binding fixture cleanup target.");
            Directory.Delete(root, true);
        }
    }

    private sealed record Invocation(WorkflowRun Parent, IWorkflowCommandHandler Handler,
        WorkflowCommandContext Context, WorkflowCommandResult Result);

    private sealed class ProgrammingFixtureModule : IWorkflowModule
    {
        public const string ModuleId = "fixture.programming";
        public ProgrammingFixtureDefinition Definition { get; } = new();
        public string Id => ModuleId;
        public ProgrammingFixtureDefinition DelegateDefinition { get; } = new(ProgrammingFixtureDefinition.DelegateId, "agents.delegate");
        public ProgrammingFixtureDefinition CollaborateDefinition { get; } = new(ProgrammingFixtureDefinition.CollaborateId, "agents.collaborate");
        public IReadOnlyList<IWorkflowDefinition> Workflows => [Definition, DelegateDefinition, CollaborateDefinition];
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [];
    }

    private sealed class ProgrammingFixtureDefinition(string definitionId = ProgrammingFixtureDefinition.Id, string? coordinationCapability = null) : IWorkflowDefinition
    {
        public const string Id = "fixture.programming:develop", Version = "1.0.0";
        public const string DelegateId = "fixture.programming:recursive-delegate";
        public const string CollaborateId = "fixture.programming:recursive-collaborate";
        public int Advances;
        public WorkflowDefinitionDescriptor Descriptor { get; } = new(definitionId, Version,
            "Deterministic programming-shaped workflow",
            JsonSerializer.SerializeToElement(new
            {
                type = "object", properties = new
                {
                    rootPath = new { type = "string", minLength = 1, maxLength = 32768 },
                    projectFile = new { type = "string", minLength = 1, maxLength = 4096 }
                },
                required = new[] { "rootPath", "projectFile" }, additionalProperties = false
            }),
            coordinationCapability is null
                ? ["filesystem.read", "filesystem.write", "process.execute"]
                : ["filesystem.read", "filesystem.write", "process.execute", coordinationCapability]);
        public WorkflowStep Advance(WorkflowRun run)
        {
            Advances++;
            return new(WorkflowContract.EmptyObject, new CompleteWorkflow(CerebralJson.Element(new
            {
                text = "PROGRAM_EVIDENCE", bindingInput = run.Submission.Input.Clone(), evidenceTier = "deterministic-workflow"
            })));
        }
    }

    private sealed class NeverLegacyExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("This fixture never starts legacy job execution.");
    }

    private sealed class EmptyTools : IToolDispatcher
    {
        public bool FullAccessActive => false;
        public int Executions;
        public Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ToolDescriptor>>([]);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        {
            Executions++;
            throw new InvalidOperationException("This fixture executes no semantic tools.");
        }
    }

    private sealed class DeterministicModels : IModelRuntimeAdapter
    {
        public ModelAdapterDescriptor Descriptor { get; } = new("binding-model-fixture", "1.0.0", ["text"]);
        public int Preparations;
        public string LastAction = "none";
        public Queue<string> Script { get; } = new();
        public void QueueDelegation(params (string Id, string Instruction)[] requested) =>
            Script.Enqueue(JsonSerializer.Serialize(new { fixtureDelegateFromSchema = requested.Select(item =>
                new { profileId = item.Id, instruction = item.Instruction }).ToArray() }));
        private static string ResolveDelegationFromSchema(JsonElement? schema, JsonElement requested)
        {
            if (schema is not { ValueKind: JsonValueKind.Object } selected ||
                requested.ValueKind != JsonValueKind.Array || requested.GetArrayLength() is < 1 or > 8)
                throw new InvalidOperationException("The actual helper delegation schema was unavailable.");
            var branch = selected.GetProperty("oneOf").EnumerateArray().Single(item =>
                item.GetProperty("properties").GetProperty("action").GetProperty("const").GetString() == "delegate");
            var advertised = branch.GetProperty("properties").GetProperty("assignments")
                .GetProperty("items").GetProperty("oneOf").EnumerateArray().ToArray();
            var assignments = requested.EnumerateArray().Select(item =>
            {
                var id = item.GetProperty("profileId").GetString()!;
                var instruction = item.GetProperty("instruction").GetString()!;
                var exact = advertised.Single(helper => helper.GetProperty("properties")
                    .GetProperty("profileId").GetProperty("const").GetString() == id);
                var profileRevision = exact.GetProperty("properties")
                    .GetProperty("profileRevision").GetProperty("const").GetInt32();
                var hasName = item.TryGetProperty("workerName", out var name);
                var hasLifetime = item.TryGetProperty("workerLifetime", out var lifetime);
                if (!hasName && !hasLifetime)
                    return (object)new { profileId = id, profileRevision, instruction };
                var assignment = new Dictionary<string, object>
                {
                    ["profileId"] = id, ["profileRevision"] = profileRevision, ["instruction"] = instruction
                };
                // Only these named-context fields may augment the existing three-field fixture action.
                if (hasName)
                {
                    if (name.ValueKind != JsonValueKind.String || name.GetString() is not { Length: > 0 and <= 128 } label ||
                        string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl))
                        throw new InvalidOperationException("The fixture worker name must be a bounded readable string.");
                    assignment["workerName"] = label;
                }
                if (hasLifetime)
                {
                    if (lifetime.ValueKind != JsonValueKind.String || lifetime.GetString() is not ("persistent" or "oneOff"))
                        throw new InvalidOperationException("The fixture worker lifetime must be persistent or oneOff.");
                    assignment["workerLifetime"] = lifetime.GetString()!;
                }
                return assignment;
            }).ToArray();
            return JsonSerializer.Serialize(new { action = "delegate", assignments });
        }
        public bool SawChildSchema, SawChildPage, SawTail;
        public bool SawParentPrivateContext, SawDelegationGrammar, SawOwnerReplyOnlySchema;
        public Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Preparations++;
            var text = string.Join('\n', request.Messages.SelectMany(message => message.Content)
                .OfType<TextContentPart>().Select(part => part.Text));
            SawParentPrivateContext |= text.Contains("PARENT_ONLY_PRIVATE", StringComparison.Ordinal);
            SawDelegationGrammar |= request.ResponseSchema?.GetRawText().Contains("\"delegate\"", StringComparison.Ordinal) == true;
            SawOwnerReplyOnlySchema |= request.ResponseSchema is { ValueKind: JsonValueKind.Object } schema &&
                schema.TryGetProperty("oneOf", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() == 1 &&
                choices[0].GetProperty("properties").GetProperty("action").GetProperty("const").GetString() == "reply";
            SawChildSchema |= request.ResponseSchema?.GetRawText().Contains("\"childResult\"", StringComparison.Ordinal) == true;
            SawChildPage |= text.Contains("Read-only child evidence; not execution/review success. Fragment, not complete JSON.",
                StringComparison.Ordinal);
            SawTail |= text.Contains("REPORT_TAIL", StringComparison.Ordinal);
            var response = Script.Count == 0 ? """{"action":"final","text":"LEGACY_EVIDENCE"}""" : Script.Dequeue();
            using (var parsed = JsonDocument.Parse(response))
            {
                if (parsed.RootElement.TryGetProperty("fixtureDelegateFromSchema", out var requested))
                    response = ResolveDelegationFromSchema(request.ResponseSchema, requested);
            }
            using (var parsed = JsonDocument.Parse(response))
            {
                var label = parsed.RootElement.GetProperty("action").GetString();
                LastAction = label is "delegate" or "final" or "questions" or "childResult" ? label : "other";
            }
            return Task.FromResult<IPreparedModelGeneration>(new Prepared(request, response));
        }
        private sealed class Prepared(ModelGenerationRequest request, string response) : IPreparedModelGeneration
        {
            public PreparedModelMetadata Metadata { get; } = new("fixture", "binding-model-fixture", "1.0.0",
                request.ModelId, 42, request.ContextLimit, request.ResponseLimit, "deterministic fixture");
            public Task<ModelGenerationResult> GenerateAsync(Action<string>? onText, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new ModelGenerationResult(ModelGenerationFinish.Stop,
                    response, 24, 42));
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
