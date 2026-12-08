using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Activation;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>Real isolated SQLite history with deterministic model/dispatcher doubles. No installed
/// Worker, PAO, provider connection, actual tokenizer or inference is exercised.</summary>
public static class WorkflowConversationEffectsTests
{
    public static async Task RunAsync()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cerebral-conversation-effects-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string message)
        { if (!value) throw new InvalidOperationException("Conversation effects: " + message); checks++; }
        try
        {
            var store = new StateStore(Path.Combine(root, "data"));
            var configuration = new Configuration(store);
            var settings = configuration.Get();
            settings.AccessKey = "fixture-private-key-never-in-model-context";
            store.Put("settings", "host", settings);
            var profile = new AgentProfile
            {
                Id = "conversation-agent", Name = "Conversation", ModelId = "fixture-model", AutomaticCompaction = false,
                FollowsModelBudgets = false, ContextTokens = 8192, ResponseTokens = 512,
                AllowedRoots = [root], AllowedTools = ["*"], Capabilities = ["files"],
                PluginSettings = new() { ["opaque"] = Element("fixture-private-plugin-setting") }
            };
            store.Put("agent", profile.Id, profile);
            store.Put("model", profile.ModelId, new ModelRecord
            {
                Id = profile.ModelId, Path = Path.Combine(root, "fixture.gguf"), AutomaticContextSizing = false,
                ContextTokens = 8192, MaximumContextTokens = 8192, RecommendedContextTokens = 8192
            });
            var automaticProfile = new AgentProfile
            {
                Id = "automatic-context-agent", Name = "Automatic context", ModelId = "automatic-context-model",
                AutomaticCompaction = false, FollowsModelBudgets = true, AllowedRoots = [root], AllowedTools = ["*"], Capabilities = ["files"]
            };
            store.Put("agent", automaticProfile.Id, automaticProfile);
            store.Put("model", automaticProfile.ModelId, new ModelRecord
            {
                Id = automaticProfile.ModelId, Path = Path.Combine(root, "automatic.gguf"), State = "unloaded",
                AutomaticContextSizing = true, ContextTokens = 48_128, RecommendedContextTokens = 16_384,
                NativeContextTokens = 262_144, ParallelRequests = 1
            });
            var journal = new EventJournal(Path.Combine(store.DirectoryPath, "engine.db"));
            var workflows = new WorkflowStore(journal);
            var models = new Models(); var tools = new Tools();
            var bridge = new WorkerWorkflowEffects(store, configuration, models, tools);
            _ = new WorkflowRegistry([bridge]);
            var automaticSnapshotJson = await WorkerExecutionSnapshot.CaptureAsync(store,
                automaticProfile, configuration, tools, [], default);
            var automaticSnapshot = WorkerExecutionSnapshot.Read(automaticSnapshotJson);
            Check(automaticSnapshot.Profile.ContextTokens == 48_128 && automaticSnapshot.Profile.ResponseTokens == 12_032,
                "an unloaded automatic model reuses its last measured safe context for a new workflow instead of falling back to the smaller import recommendation");
            var history = bridge.Commands.Single(x => x.Descriptor.Id == WorkerWorkflowEffects.HistoryCommand);
            var catalog = bridge.Commands.Single(x => x.Descriptor.Id == WorkerWorkflowEffects.CatalogCommand && x.Descriptor.Version == 1);
            var generate = bridge.Commands.Single(x => x.Descriptor.Id == WorkerWorkflowEffects.GenerateCommand && x.Descriptor.Version == 1);
            CerebralEvent Append(string id, string conversation, string text, bool hidden = false, bool excluded = false,
                ModelInclusion inclusion = ModelInclusion.Recent, string type = CerebralEventTypes.Message, JsonElement? data = null,
                IReadOnlyList<ContentPart>? parts = null, EventActorKind? actorKind = null) => journal.Append(new(id, conversation, "earlier-turn", 0, type,
                    new(actorKind ?? (type == CerebralEventTypes.Message ? EventActorKind.User : EventActorKind.Tool), "fixture"),
                    parts ?? [new TextContentPart(text)], new(inclusion, hidden ? HumanVisibility.Hidden : HumanVisibility.Transcript),
                    new(EventSourceKind.User), DateTimeOffset.UtcNow, data, ExcludedFromContext: excluded), journal.GetRevision(conversation)).Event;
            async Task<WorkflowRun> Submit(string id, string conversation)
            {
                var snapshot = await WorkerExecutionSnapshot.CaptureAsync(store, profile, configuration, tools,
                    [new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])], default);
                return workflows.Submit(new(id, conversation, profile.Id, "fixture:conversation", "1.0.0", "EXACT CURRENT REQUEST",
                    "HIDDEN CURRENT ASSIGNMENT", Element(new { }), snapshot));
            }
            WorkflowCommandContext Context(WorkflowRun run, object args) => new("lookup-" + Guid.NewGuid().ToString("N"), run.Submission, Element(args)) { RunId = run.Id };
            async Task<WorkerWorkflowEffects.HistoryData> Page(WorkflowRun run, object args)
            {
                var result = await history.ExecuteAsync(Context(run, args), default);
                if (result.State != WorkflowEffectState.Succeeded) throw new InvalidOperationException(result.Error);
                WorkflowSchema.Validate(result.Data!.Value, history.Descriptor.OutputSchema);
                return result.Data.Value.Deserialize<WorkerWorkflowEffects.HistoryData>(CerebralJson.Options)!;
            }

            // These are accepted non-owner messages, not display-card User goals. Keep real
            // caller/parent provenance and commit a checkpoint through the normal SQLite path.
            const string parentPrivate = "HISTORY-PARENT-PRIVATE-CANARY";
            var parentProfile = CerebralJson.Read<AgentProfile>(Element(profile));
            parentProfile.Id = "history-parent"; parentProfile.Role = "lead"; parentProfile.FollowsDefaultModel = false;
            parentProfile.Capabilities.Add("agents.delegate"); store.Put("agent", parentProfile.Id, parentProfile);
            var childProfile = CerebralJson.Read<AgentProfile>(Element(profile));
            childProfile.Id = "history-child"; childProfile.Role = "helper"; childProfile.FollowsDefaultModel = false;
            store.Put("agent", childProfile.Id, childProfile);
            var parentSnapshot = await WorkerExecutionSnapshot.CaptureAsync(store, parentProfile, configuration, tools,
                [new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])], default);
            var historyParent = workflows.Submit(new("history-parent-run", "history-parent-chat", parentProfile.Id,
                ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion, parentPrivate, null,
                Element(new { }), parentSnapshot));

            async Task CheckNonOwnerHistory(string key, EventActor caller, AgentProfile selectedProfile, string? parentId = null)
            {
                var conversation = key + "-chat";
                var snapshot = await WorkerExecutionSnapshot.CaptureAsync(store, selectedProfile, configuration, tools,
                    [new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])], default);
                WorkflowRun Accept(string id, string text, string assignment) => workflows.Submit(new(id, conversation,
                    selectedProfile.Id, ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                    text, assignment, Element(new { }), snapshot, Caller: caller) { ParentRunId = parentId });
                var prior = Accept(key + "-prior", key + "-LOCAL-SOURCE", key + "-LOCAL-ASSIGNMENT");
                var priorMessage = journal.ReadPage(conversation, prior.Submission.ConversationSequence, 1).Events.Single();
                prior = workflows.TryClaim(prior.Id)!;
                workflows.ApplyStep(prior.Id, prior.Revision, new(WorkflowContract.EmptyObject,
                    new CompleteWorkflow(Element(new { text = key + "-LOCAL-RESULT" }))));
                var next = Accept(key + "-next", key + "-CURRENT-SOURCE", key + "-CURRENT-ASSIGNMENT");
                var hasUserGoal = true;
                try { workflows.ReadConversationGoal(ConversationWorkflowModule.DefinitionId, conversation); }
                catch (KeyNotFoundException) { hasUserGoal = false; }
                Check(!hasUserGoal && priorMessage.Actor == caller && next.Submission.Caller == caller &&
                    next.Submission.ParentRunId == parentId,
                    key + ": genuine caller/parent history has no display-only User goal");
                var projected = await Page(next, new { });
                Check(projected.Context.Checkpoint is null &&
                    projected.Context.Contributions.All(item => !item.Id.StartsWith("idle-goal-", StringComparison.Ordinal)) &&
                    Text(projected.Context).Contains(key + "-LOCAL-SOURCE", StringComparison.Ordinal) &&
                    Text(projected.Context).Contains(key + "-LOCAL-ASSIGNMENT", StringComparison.Ordinal) &&
                    !Text(projected.Context).Contains(parentPrivate, StringComparison.Ordinal),
                    key + ": history keeps its local accepted sources without inventing an owner anchor or importing parent context");

                var claimed = workflows.TryClaim(next.Id)!;
                var compactDescriptor = bridge.Commands.Single(item => item.Descriptor.Id == WorkerWorkflowEffects.CompactCommand && item.Descriptor.Version == 1).Descriptor;
                var prepared = workflows.ApplyStep(claimed.Id, claimed.Revision,
                    new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(WorkerWorkflowEffects.CompactCommand, 1,
                        WorkflowContract.EmptyObject)), compactDescriptor);
                var dispatched = workflows.DispatchEffect(prepared.Id, prepared.Revision, 1000);
                var checkpoint = new ContextCheckpoint(dispatched.Effect!.Id, next.Submission.ConversationSequence, 0,
                    [new(priorMessage.Id, priorMessage.Sequence)], key + "-LOCAL-CHECKPOINT", dispatched.Effect.Id, true);
                workflows.CompleteEffect(dispatched.Id, dispatched.Effect.Id,
                    new(WorkflowEffectState.Succeeded, WorkflowContract.EmptyObject) { ConversationCheckpoint = checkpoint }, 1);
                var retained = workflows.GetConversationCheckpoint(conversation, next.Submission.ConversationSequence);
                var withCheckpoint = await Page(next, new { });
                Check(retained?.Checkpoint.Id == checkpoint.Id && withCheckpoint.Context.Checkpoint?.Id == checkpoint.Id &&
                    withCheckpoint.Context.Contributions.All(item => !item.Id.StartsWith("idle-goal-", StringComparison.Ordinal)) &&
                    !Text(withCheckpoint.Context).Contains(parentPrivate, StringComparison.Ordinal),
                    key + ": actual committed checkpoint remains usable without a User goal or parent-source adoption");
            }

            await CheckNonOwnerHistory("delegated-history", new(EventActorKind.Service, "cerebral.coordination"),
                childProfile, historyParent.Id);
            await CheckNonOwnerHistory("service-history", new(EventActorKind.Service, "history-fixture"), profile);
            await CheckNonOwnerHistory("agent-history", new(EventActorKind.Agent, profile.Id), profile);
            workflows.Cancel(historyParent.Id);

            var automaticRun = workflows.Submit(new("automatic-context-run", "automatic-context-chat", automaticProfile.Id,
                "fixture:conversation", "1.0.0", "USE THE MEASURED AUTOMATIC CONTEXT", null,
                Element(new { }), automaticSnapshotJson));
            var automaticGeneration = await generate.ExecuteAsync(Context(automaticRun,
                new WorkerWorkflowEffects.GenerateArguments(
                    [new("system", [new TextContentPart("AUTOMATIC CONTEXT POLICY")])], ToolNames: [])), default);
            Check(automaticGeneration.State == WorkflowEffectState.Succeeded &&
                models.Last is { ContextLimit: 48_128, ResponseLimit: 12_032 },
                "an actual generation request retains the unloaded model's measured 48,128-token context instead of collapsing to its 16,384-token import recommendation");

            var first = Append("prior-user", "chat", "EARLIER USER", inclusion: ModelInclusion.Required);
            var hidden = Append("hidden-tool", "chat", "", hidden: true, inclusion: ModelInclusion.Evidence,
                type: CerebralEventTypes.ToolResult, data: Element(new { content = "HIDDEN ACTUAL TOOL RESULT", exitCode = 0 }));
            Append("excluded", "chat", "EXCLUDED CANARY", excluded: true);
            Append("never", "chat", "NEVER CANARY", inclusion: ModelInclusion.Never);
            Append("on-demand", "chat", "ON DEMAND REFERENCE", inclusion: ModelInclusion.OnDemand);
            var run = await Submit("chat-run", "chat");
            Check(run.Submission.ConversationSequence == 5, "admission snapshots the prior journal sequence before current input");
            var later = Append("later-event", "chat", "LATER CANARY");
            var other = Append("foreign-event", "other-chat", "FOREIGN CANARY");
            var data = await Page(run, new { });
            Check(data.SnapshotSequence == 5 && data.Context.Revision == 5 && data.Context.ExclusionRevision == 0 && !data.HasOlder,
                "history remains pinned after later events arrive");
            Check(data.Context.Contributions.Select(x => x.Id).SequenceEqual([first.Id, hidden.Id]),
                "history includes hidden model evidence and omits excluded, Never and unrequested OnDemand material");
            Check(data.Context.Contributions.All(x => x.BeforeCurrentInput && x.Requirement == ContextRequirement.Reducible && x.ExactReadHandle == x.Id) &&
                data.Context.Contributions.Select(x => x.SourceRevision).SequenceEqual([1L, 2L]),
                "historical sources have chronological revision coordinates and exact source handles");
            Check(Text(data.Context).Contains("HIDDEN ACTUAL TOOL RESULT", StringComparison.Ordinal) &&
                !Text(data.Context).Contains("CANARY", StringComparison.Ordinal), "structured hidden tool results are retained in model context");
            var responseSource = Append("response-source", "output-history", "", hidden: true, inclusion: ModelInclusion.Evidence,
                type: "workflow.result.source", parts: [new StructuredContentPart("workflow.result", Element(new { summary = "ORIGINAL RESPONSE" }))],
                actorKind: EventActorKind.Agent);
            Append("response-presentation", "output-history", "", inclusion: ModelInclusion.Never, type: "workflow.result",
                parts: [new StructuredContentPart("workflow.result", Element(new { summary = "PRESENTED RESPONSE" }))], actorKind: EventActorKind.Agent);
            var responseRun = await Submit("output-history-run", "output-history");
            var responseContext = await Page(responseRun, new { });
            Check(responseContext.Context.Contributions.Single() is { } projectedResponse &&
                projectedResponse.Id == responseSource.Id && projectedResponse.Category == "conversation" &&
                projectedResponse.ExactReadHandle == responseSource.Id &&
                projectedResponse.Messages.Single().Role == "assistant" &&
                Text(responseContext.Context).Contains("ORIGINAL RESPONSE", StringComparison.Ordinal) &&
                !Text(responseContext.Context).Contains("PRESENTED RESPONSE", StringComparison.Ordinal),
                "hidden response source reaches the actual model projection as assistant context while presentation stays model-never");
            var recent = await Page(run, new { limit = 2 });
            var older = await Page(run, new { beforeSequence = recent.BeforeSequence, limit = 2 });
            var oldest = await Page(run, new { beforeSequence = older.BeforeSequence, limit = 2 });
            Check(recent.Context.Contributions.Count == 0 && recent.HasOlder && older.Context.Contributions.Single().Id == hidden.Id &&
                oldest.Context.Contributions.Single().Id == first.Id && !oldest.HasOlder,
                "pagination advances through excluded rows without losing included earlier entries");
            var invalid = await history.ExecuteAsync(Context(run, new { beforeSequence = 7 }), default);
            Check(invalid.State == WorkflowEffectState.Failed &&
                (await history.ExecuteAsync(Context(run, new { beforeSequence = 0 }), default)).State == WorkflowEffectState.Failed &&
                (await history.ExecuteAsync(Context(run, new { limit = 49 }), default)).State == WorkflowEffectState.Failed,
                "future cursors, zero cursors and oversized page requests are rejected");
            var source = await history.ExecuteAsync(Context(run, new { eventId = hidden.Id }), default);
            WorkflowSchema.Validate(source.Data!.Value, history.Descriptor.OutputSchema);
            Check(source.State == WorkflowEffectState.Succeeded && source.Data.Value.GetProperty("json").GetString()!.Contains("HIDDEN ACTUAL TOOL RESULT", StringComparison.Ordinal),
                "exact lookup reads the saved source instead of re-executing its tool");
            Check((await history.ExecuteAsync(Context(run, new { eventId = "on-demand" }), default)).State == WorkflowEffectState.Succeeded,
                "explicit exact lookup can retrieve OnDemand reference data");
            foreach (var id in new[] { "excluded", "never", other.Id, later.Id, "missing" })
            {
                var rejected = await history.ExecuteAsync(Context(run, new { eventId = id }), default);
                Check(rejected.State == WorkflowEffectState.Failed && rejected.Error == "Conversation source is unavailable in this accepted snapshot.",
                    "exact lookup denies unavailable source without disclosing whether it exists: " + id);
            }
            Check((await history.ExecuteAsync(Context(run, new { eventId = hidden.Id, beforeSequence = 2 }), default)).State == WorkflowEffectState.Failed &&
                (await history.ExecuteAsync(Context(run, new { offset = 1 }), default)).State == WorkflowEffectState.Failed,
                "exact and page cursor modes cannot be combined");
            var wrongOwner = Context(run, new { }) with { Submission = run.Submission with { ConversationId = "other-chat" } };
            Check((await history.ExecuteAsync(wrongOwner, default)).State == WorkflowEffectState.Failed &&
                (await catalog.ExecuteAsync(wrongOwner, default)).State == WorkflowEffectState.Failed &&
                (await history.ExecuteAsync(Context(run, new { }) with { RunId = null }, default)).State == WorkflowEffectState.Failed,
                "history and catalog enforce host-bound same-run conversation ownership");
            var forgedBoundary = Context(run, new { }) with { Submission = run.Submission with { ConversationSequence = later.Sequence } };
            var forgedResult = await history.ExecuteAsync(forgedBoundary, default);
            Check(forgedResult.Data!.Value.GetProperty("snapshotSequence").GetInt64() == 5,
                "a supplied submission cannot expand the saved history boundary");

            var generation = await generate.ExecuteAsync(Context(run, new WorkerWorkflowEffects.GenerateArguments(
                [new("system", [new TextContentPart("HARNESS POLICY")]), new("user", [new TextContentPart("LATEST CURRENT TOOL FEEDBACK")])],
                ToolNames: [], Context: data.Context)), default);
            var assembled = models.Last!.Messages.Select(x => string.Concat(x.Content.OfType<TextContentPart>().Select(p => p.Text))).ToArray();
            var retainedGeneration = generation.Data!.Value.Deserialize<WorkerWorkflowEffects.GenerationData>(CerebralJson.Options)!;
            Check(retainedGeneration.Generation.PromptCache is null && retainedGeneration.Generation.EvaluatedTokens == 42 &&
                store.ReadPromptCacheDiagnostics().Any(x => x.ModelId == profile.ModelId && x.CachedTokens == 21),
                "cache metrics live only in rolling history; durable generation keeps full token accounting without cache telemetry");
            Check(generation.State == WorkflowEffectState.Succeeded && assembled[1] == "HARNESS POLICY" &&
                assembled[2].StartsWith("Host-provided lookup coordinates", StringComparison.Ordinal) &&
                models.Last.Messages[2].Role == "system" &&
                assembled[3].Contains("EARLIER USER", StringComparison.Ordinal) && assembled[4].Contains("HIDDEN ACTUAL TOOL RESULT", StringComparison.Ordinal) &&
                assembled[5] == "EXACT CURRENT REQUEST" && assembled[6].StartsWith("Internal workflow assignment:", StringComparison.Ordinal) &&
                assembled[6].EndsWith("HIDDEN CURRENT ASSIGNMENT", StringComparison.Ordinal) && assembled[^1] == "LATEST CURRENT TOOL FEEDBACK",
                "actual host preparation orders policy, earlier context, immutable request and latest current feedback");
            Check(!assembled[0].Contains("Accepted semantic tool descriptions", StringComparison.Ordinal) &&
                !string.Join('\n', assembled).Contains("fixture-private", StringComparison.Ordinal),
                "empty ToolNames suppresses built-in catalog injection and private settings do not enter context");

            var catalogResult = await catalog.ExecuteAsync(Context(run, new { }), default);
            WorkflowSchema.Validate(catalogResult.Data!.Value, catalog.Descriptor.OutputSchema);
            var compact = catalogResult.Data.Value.Deserialize<WorkerWorkflowEffects.CatalogData>(CerebralJson.Options)!;
            Check(compact.Tools.Count == 64 && compact.Truncated && compact.Tools.All(x => x.InputSchema is null && x.Description.Length <= 256),
                "discovery returns bounded compact entries without schemas");
            var exactCatalog = await catalog.ExecuteAsync(Context(run, new { names = new[] { "file.read" } }), default);
            WorkflowSchema.Validate(exactCatalog.Data!.Value, catalog.Descriptor.OutputSchema);
            Check(exactCatalog.Data.Value.GetProperty("tools")[0].GetProperty("inputSchema").GetProperty("type").GetString() == "object",
                "explicit exact name returns the frozen schema");
            Check(exactCatalog.Data.Value.Deserialize<WorkerWorkflowEffects.CatalogData>(CerebralJson.Options)!.Tools.Single()
                    .PrerequisiteTools!.SequenceEqual(["file.fixture0"]) && tools.Executions == 0,
                "exact catalog transports only permitted preparation hints without executing related tools");
            var v1FullDescription = await catalog.ExecuteAsync(Context(run, new { names = new[] { "file.fixture0" } }), default);
            Check(v1FullDescription.State == WorkflowEffectState.Succeeded &&
                  v1FullDescription.Data!.Value.GetProperty("tools")[0].GetProperty("description").GetString()!.Length == 300 &&
                  compact.Tools.Single(tool => tool.Name == "file.fixture0").Description.Length == 256,
                "ordinary exact-name catalog retains the full descriptor while its summary remains concise");
            var catalogV2 = bridge.Commands.Single(x => x.Descriptor.Id == WorkerWorkflowEffects.CatalogCommand && x.Descriptor.Version == 2);
            var firstPage = await catalogV2.ExecuteAsync(Context(run, new { }), default);
            WorkflowSchema.Validate(firstPage.Data!.Value, catalogV2.Descriptor.OutputSchema);
            var firstCatalogPage = firstPage.Data.Value.Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options)!;
            Check(firstCatalogPage.SchemaVersion == 2 && firstCatalogPage.Mode == "page" && firstCatalogPage.Tools.Count == 64 &&
                firstCatalogPage.Truncated && firstCatalogPage.Remaining == 7 && firstCatalogPage.NextAfterName == firstCatalogPage.Tools[^1].Name &&
                firstCatalogPage.Tools.All(item => item.InputSchema is null && item.Name != "file.service-sink") &&
                firstCatalogPage.Request.ValueKind == JsonValueKind.Object && !firstCatalogPage.Request.EnumerateObject().Any(),
                "v2 page reports exact remaining rows and its last actually emitted cursor without exposing schemas or service sinks");
            var secondPage = await catalogV2.ExecuteAsync(Context(run, new { afterName = firstCatalogPage.NextAfterName }), default);
            WorkflowSchema.Validate(secondPage.Data!.Value, catalogV2.Descriptor.OutputSchema);
            var second = secondPage.Data.Value.Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options)!;
            Check(second.Tools.Count == 7 && !second.Truncated && second.Remaining == 0 && second.NextAfterName is null &&
                second.Request.GetProperty("afterName").GetString() == firstCatalogPage.NextAfterName &&
                firstCatalogPage.Tools.Concat(second.Tools).Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() == 71,
                "v2 continuation reaches every accepted model-visible name once without treating the cursor as a lease");
            var queried = await catalogV2.ExecuteAsync(Context(run, new { query = "FIXTURE69" }), default);
            var filtered = queried.Data!.Value.Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options)!;
            Check(filtered.Tools.Select(item => item.Name).SequenceEqual(["file.fixture69"]) &&
                filtered.Request.GetProperty("query").GetString() == "FIXTURE69" && !filtered.Truncated &&
                filtered.Remaining == 0 && filtered.NextAfterName is null,
                "v2 bounded case-insensitive query returns a correlated terminal page");
            var v2Exact = await catalogV2.ExecuteAsync(Context(run, new { names = new[] { "file.read" } }), default);
            WorkflowSchema.Validate(v2Exact.Data!.Value, catalogV2.Descriptor.OutputSchema);
            var selectedV2 = v2Exact.Data.Value.Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options)!;
            Check(selectedV2.Mode == "names" && selectedV2.Tools.Single().InputSchema is { } selectedSchema &&
                selectedSchema.GetProperty("type").GetString() == "object" &&
                !selectedV2.Truncated && selectedV2.Remaining == 0 && selectedV2.NextAfterName is null &&
                selectedV2.Request.GetProperty("names")[0].GetString() == "file.read" && tools.Executions == 0,
                "v2 exact names return only frozen admitted schemas and never call a semantic tool");
            var v2FullDescription = await catalogV2.ExecuteAsync(Context(run, new { names = new[] { "file.fixture0" } }), default);
            Check(v2FullDescription.State == WorkflowEffectState.Succeeded &&
                  v2FullDescription.Data!.Value.GetProperty("tools")[0].GetProperty("description").GetString()!.Length == 300 &&
                  firstCatalogPage.Tools.Single(tool => tool.Name == "file.fixture0").Description.Length == 256,
                "v2 exact-name catalog preserves full argument guidance without enlarging summary pages");
            tools.HugeReadDescription = true;
            var oversizedRun = await Submit("oversized-exact-description", "oversized-exact-description");
            var oversizedV1 = await catalog.ExecuteAsync(Context(oversizedRun, new { names = new[] { "file.read" } }), default);
            var oversizedV2 = await catalogV2.ExecuteAsync(Context(oversizedRun, new { names = new[] { "file.read" } }), default);
            Check(oversizedV1.State == WorkflowEffectState.Failed && oversizedV2.State == WorkflowEffectState.Failed &&
                  tools.Executions == 0,
                "both exact-name catalogs reject descriptions exceeding the existing 48 KiB response budget");
            tools.HugeReadDescription = false;
            Check((await catalogV2.ExecuteAsync(Context(run, new { names = new[] { "file.service-sink" } }), default)).State == WorkflowEffectState.Failed &&
                (await catalogV2.ExecuteAsync(Context(run, new { names = new[] { "file.read", "file.read" } }), default)).State == WorkflowEffectState.Failed &&
                (await catalogV2.ExecuteAsync(Context(run, new { names = new[] { "file.read" }, query = "read" }), default)).State == WorkflowEffectState.Failed &&
                (await catalogV2.ExecuteAsync(Context(run, new { query = " " }), default)).State == WorkflowEffectState.Failed &&
                tools.Executions == 0,
                "v2 refuses hidden sinks, duplicate names, mixed modes and invalid queries before any callback");
            using (var duplicatePageRequest = JsonDocument.Parse("{\"query\":\"file\",\"query\":\"read\"}"))
                Check((await catalogV2.ExecuteAsync(Context(run, duplicatePageRequest.RootElement), default)).State == WorkflowEffectState.Failed,
                    "v2 refuses duplicate request fields even when invoked directly without registry schema validation");
            tools.HeavyHints = true;
            var heavyRun = await Submit("heavy-catalog-run", "heavy-catalog");
            var heavyEffect = await catalogV2.ExecuteAsync(Context(heavyRun, new { }), default);
            WorkflowSchema.Validate(heavyEffect.Data!.Value, catalogV2.Descriptor.OutputSchema);
            var heavyPage = heavyEffect.Data.Value.Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options)!;
            Check(heavyPage.Tools.Count is > 0 and < 64 && heavyPage.Truncated &&
                heavyPage.Remaining == 79 - heavyPage.Tools.Count &&
                heavyPage.NextAfterName == heavyPage.Tools[^1].Name &&
                JsonSerializer.SerializeToUtf8Bytes(heavyEffect.Data.Value).Length <= WorkerWorkflowEffects.MaximumConversationEffectBytes &&
                tools.Executions == 0,
                "v2 byte trimming advances only to its last emitted row and reports the exact remaining count");
            tools.HeavyHints = false;
            tools.IncludeNew = true;
            Check((await catalogV2.ExecuteAsync(Context(run, new { names = new[] { "file.new" } }), default)).State == WorkflowEffectState.Failed,
                "v2 exact lookup cannot add a tool installed after workflow admission");
            Check((await catalog.ExecuteAsync(Context(run, new { names = new[] { "file.new" } }), default)).State == WorkflowEffectState.Failed,
                "newly discovered tools cannot widen an accepted catalog");
            tools.ChangeRead = true;
            Check((await catalogV2.ExecuteAsync(Context(run, new { names = new[] { "file.read" } }), default)).State == WorkflowEffectState.Failed,
                "v2 exact lookup refuses a changed live descriptor");
            Check((await catalog.ExecuteAsync(Context(run, new { names = new[] { "file.read" } }), default)).State == WorkflowEffectState.Failed,
                "changed live descriptors cannot replace accepted schemas");
            tools.ChangeRead = false;
            profile.AllowedTools = ["file.read"]; store.Put("agent", profile.Id, profile);
            var narrowed = await catalog.ExecuteAsync(Context(run, new { }), default);
            var narrowedV2 = await catalogV2.ExecuteAsync(Context(run, new { afterName = firstCatalogPage.NextAfterName }), default);
            var narrowedV2Data = narrowedV2.Data!.Value.Deserialize<WorkerWorkflowEffects.CatalogPageData>(CerebralJson.Options)!;
            Check(narrowedV2Data.Tools.Select(item => item.Name).SequenceEqual(["file.read"]) &&
                narrowedV2Data.Remaining == 0 && !narrowedV2Data.Truncated && narrowedV2Data.NextAfterName is null,
                "v2 seek position survives current grant removals without reviving earlier rows");
            Check(narrowed.Data!.Value.GetProperty("tools").GetArrayLength() == 1, "current grants narrow compact discovery");
            WorkflowSchema.Validate(narrowed.Data.Value, catalog.Descriptor.OutputSchema);
            Check(narrowed.Data.Value.Deserialize<WorkerWorkflowEffects.CatalogData>(CerebralJson.Options)!.Tools.Single()
                    .PrerequisiteTools is { Count: 0 },
                "revoked related tools disappear from preparation hints even when the parent tool remains permitted");
            tools.OnList = () => { profile.Capabilities = []; store.Put("agent", profile.Id, profile); };
            Check((await catalog.ExecuteAsync(Context(run, new { names = new[] { "file.read" } }), default)).State == WorkflowEffectState.Failed,
                "revocation during asynchronous discovery is checked again before output");
            tools.OnList = null; profile.Capabilities = ["files"]; profile.AllowedTools = ["*"]; store.Put("agent", profile.Id, profile);
            Check((await catalog.ExecuteAsync(Context(run, new { names = Array.Empty<string>() }), default)).State == WorkflowEffectState.Failed &&
                (await catalog.ExecuteAsync(Context(run, new { names = Enumerable.Repeat("file.read", 9).ToArray() }), default)).State == WorkflowEffectState.Failed,
                "schema discovery rejects empty and oversized explicit name lists");

            var unicode = string.Concat(Enumerable.Repeat("é中 ", 2300)) + "🦄 retained end";
            Append("unicode", "large", unicode);
            var large = await Submit("large-run", "large");
            var excerpt = await Page(large, new { });
            Check(excerpt.Context.Contributions.Single() is { Complete: false, ExactReadHandle: "unicode" },
                "large source projection explicitly declares an excerpt and retains exact lookup");
            var recovered = new StringBuilder(); var offset = 0; var pageCount = 0;
            while (true)
            {
                var result = await history.ExecuteAsync(Context(large, new { eventId = "unicode", offset }), default);
                if (result.State != WorkflowEffectState.Succeeded) throw new InvalidOperationException(result.Error);
                var fragment = result.Data!.Value.Deserialize<WorkerWorkflowEffects.HistorySourceData>(CerebralJson.Options)!;
                Check(fragment.Offset == offset && Encoding.UTF8.GetByteCount(fragment.Json) <= 4096 && !fragment.Json.Contains('\ufffd'),
                    "exact source page respects UTF-8 boundaries");
                recovered.Append(fragment.Json);
                if (fragment.NextOffset is not { } next) break;
                if (next <= offset || ++pageCount > 20) throw new InvalidOperationException("Unbounded exact source paging.");
                offset = next;
            }
            using (var decoded = JsonDocument.Parse(recovered.ToString()))
                Check(decoded.RootElement.GetProperty("content")[0].GetProperty("text").GetString() == unicode,
                    "exact source pages reconstruct all retained Unicode content");
            var bytes = Encoding.UTF8.GetBytes(recovered.ToString());
            var continuation = Array.FindIndex(bytes, b => (b & 0xc0) == 0x80);
            Check(continuation >= 0 && (await history.ExecuteAsync(Context(large, new { eventId = "unicode", offset = continuation }), default)).State == WorkflowEffectState.Failed,
                "exact source rejects an offset inside a UTF-8 character");

            for (var index = 0; index < 60; index++) Append("bounded-" + index, "bounded", new string('x', 6000));
            var bounded = await Submit("bounded-run", "bounded");
            var boundedResult = await history.ExecuteAsync(Context(bounded, new { limit = 48 }), default);
            var boundedData = boundedResult.Data!.Value.Deserialize<WorkerWorkflowEffects.HistoryData>(CerebralJson.Options)!;
            Check(JsonSerializer.SerializeToUtf8Bytes(boundedResult.Data.Value).Length <= WorkerWorkflowEffects.MaximumConversationEffectBytes &&
                boundedData.HasOlder && boundedData.Context.Contributions.Count is > 0 and < 48,
                "serialized history stays within 48 KiB with an honest earlier cursor");
            var boundedOlder = await Page(bounded, new { beforeSequence = boundedData.BeforeSequence, limit = 48 });
            Check(boundedOlder.Context.Contributions.All(sourceItem => sourceItem.SourceRevision < boundedData.Context.Contributions[0].SourceRevision),
                "byte-bound pagination resumes before the oldest returned event without duplicates");
            Append("image-reference", "binary", "", parts: [new ImageContentPart(new("image", 1, "image/png", "image.png", 32))]);
            var binary = await Page(await Submit("binary-run", "binary"), new { });
            Check(binary.Context.Contributions[0].Complete && binary.Context.Contributions[0].Messages
                .SelectMany(message => message.Content).OfType<ImageContentPart>().Single().Attachment is { Id: "image", Revision: 1 } &&
                !Text(binary.Context).Contains("image/png", StringComparison.Ordinal),
                "historical image coordinates remain typed without flattening metadata into text or claiming inference");

            // Exercise the journal's real call/result envelopes. Internal preparation and read effects
            // must retain exact evidence without feeding copied snapshots recursively into later turns.
            var priorRun = await Submit("projection-prior", "projection");
            var internalCalls = new List<(string Command, string Effect)>();
            foreach (var commandId in new[] { WorkerWorkflowEffects.GenerateCommand, WorkerWorkflowEffects.HistoryCommand,
                WorkerWorkflowEffects.CatalogCommand, WorkerWorkflowEffects.CompactCommand, WorkerWorkflowEffects.ReceiptCommand })
            {
                var claimed = workflows.TryClaim(priorRun.Id)!;
                var command = bridge.Commands.Single(handler => handler.Descriptor.Id == commandId && handler.Descriptor.Version == 1).Descriptor;
                var prepared = workflows.ApplyStep(claimed.Id, claimed.Revision,
                    new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(commandId, 1,
                        Element(new { nestedSnapshot = "INTERNAL-SNAPSHOT-CANARY" }))), command);
                var dispatched = workflows.DispatchEffect(prepared.Id, prepared.Revision);
                workflows.CompleteEffect(dispatched.Id, dispatched.Effect!.Id, new(WorkflowEffectState.Succeeded,
                    Element(new { context = new { sourceText = "INTERNAL-SNAPSHOT-CANARY" }, catalog = "INTERNAL-SNAPSHOT-CANARY" })), 1);
                internalCalls.Add((commandId, dispatched.Effect.Id));
            }
            var semanticClaim = workflows.TryClaim(priorRun.Id)!;
            var semanticPrepared = workflows.ApplyStep(semanticClaim.Id, semanticClaim.Revision,
                new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(WorkerWorkflowEffects.ToolCommand, 1,
                    Element(new WorkerWorkflowEffects.ToolArguments("file.read", Element(new { path = "ACTUAL-SEMANTIC-PATH" }))))),
                bridge.Commands.Single(handler => handler.Descriptor.Id == WorkerWorkflowEffects.ToolCommand).Descriptor);
            var semanticDispatched = workflows.DispatchEffect(semanticPrepared.Id, semanticPrepared.Revision);
            workflows.CompleteEffect(semanticDispatched.Id, semanticDispatched.Effect!.Id, new(WorkflowEffectState.Succeeded,
                Element(new WorkerWorkflowEffects.ToolData("file.read", "ACTUAL-SEMANTIC-RESULT", false,
                    new(ToolExecutionOutcome.Succeeded, "fixture", semanticDispatched.Effect.Id, ExitCode: 0)))), 1);
            var finalClaim = workflows.TryClaim(priorRun.Id)!;
            workflows.ApplyStep(finalClaim.Id, finalClaim.Revision, new(WorkflowContract.EmptyObject,
                new CompleteWorkflow(Element(new { summary = "ACTUAL-ASSISTANT-ANSWER" }))));
            var followup = await Submit("projection-followup", "projection");
            var projected = await Page(followup, new { limit = 48 });
            var projectedText = Text(projected.Context);
            Check(!projectedText.Contains("INTERNAL-SNAPSHOT-CANARY", StringComparison.Ordinal) &&
                internalCalls.All(call => projectedText.Contains(call.Command, StringComparison.Ordinal) && projectedText.Contains(call.Effect, StringComparison.Ordinal)),
                "internal context effects remain compact provenance references without recursively replaying nested snapshots");
            Check(projectedText.Contains("ACTUAL-SEMANTIC-PATH", StringComparison.Ordinal) &&
                projectedText.Contains("ACTUAL-SEMANTIC-RESULT", StringComparison.Ordinal) &&
                projectedText.Contains("ACTUAL-ASSISTANT-ANSWER", StringComparison.Ordinal) &&
                projectedText.Contains("HIDDEN CURRENT ASSIGNMENT", StringComparison.Ordinal),
                "semantic tool arguments, real outcomes, assistant response and hidden assignment stay in model history");
            var savedInternal = journal.ReadPreviousPage("projection", limit: 100,
                snapshotSequence: followup.Submission.ConversationSequence).Events.First(item =>
                    item.Type == CerebralEventTypes.ToolCall && item.Data?.GetProperty("toolName").GetString() == WorkerWorkflowEffects.GenerateCommand);
            var exactInternal = await history.ExecuteAsync(Context(followup, new { eventId = savedInternal.Id }), default);
            Check(exactInternal.State == WorkflowEffectState.Succeeded &&
                exactInternal.Data!.Value.GetProperty("json").GetString()!.Contains("INTERNAL-SNAPSHOT-CANARY", StringComparison.Ordinal) &&
                projected.Context.Contributions.Single(item => item.Id == savedInternal.Id) is { Complete: false },
                "original internal snapshots remain available through their explicit exact source handle");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            Check((await history.ExecuteAsync(Context(run, new { }), cancelled.Token)).State == WorkflowEffectState.Cancelled &&
                (await catalog.ExecuteAsync(Context(run, new { }), cancelled.Token)).State == WorkflowEffectState.Cancelled,
                "cancelled lookup does not proceed");
            Check(tools.Executions == 0 && models.Generated == 2, "history and discovery perform no tool execution or extra generation");

            var skills = new SkillCatalog(store);
            var skill = skills.Install(new SkillManifest { Id = "fence-check", Name = "Fence check", Version = "1.0.0",
                Description = "Check instruction admission.", Triggers = ["fence-check"] },
                "FROZEN-SKILL-CANARY", "fixture", null);
            skill = skills.Configure(skill.Summary.Id, true, [new("profile", profile.Id)], skill.Summary.Revision);
            var skillSnapshot = await WorkerExecutionSnapshot.CaptureAsync(store, profile, configuration, tools,
                [new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])], default);
            var snapshotPin = skillSnapshot.GetRawText();
            WorkflowRun SkillRun(string id) => workflows.Submit(new(id, id + "-chat", profile.Id, "fixture:conversation", "1.0.0",
                "fence-check", null, Element(new { }), skillSnapshot));
            var skillModels = new Models();
            var skillBridge = new WorkerWorkflowEffects(store, configuration, skillModels, new Tools());
            var skillGenerate = skillBridge.Commands.Single(x => x.Descriptor.Id == WorkerWorkflowEffects.GenerateCommand && x.Descriptor.Version == 1);
            var skillArgs = new WorkerWorkflowEffects.GenerateArguments([new("user", [new TextContentPart("fence-check")])], ToolNames: []);
            skill = skills.Configure(skill.Summary.Id, false, skill.Summary.Bindings, skill.Summary.Revision);
            var disabledInput = await skillGenerate.ExecuteAsync(Context(SkillRun("skill-disabled"), skillArgs), default);
            Check(disabledInput.State == WorkflowEffectState.Succeeded && skillModels.Generated == 1 &&
                  !skillModels.Last!.Messages.SelectMany(message => message.Content).OfType<TextContentPart>()
                      .Any(part => part.Text.Contains("FROZEN-SKILL-CANARY", StringComparison.Ordinal)),
                "workflow future input filters disabled guidance from its frozen accepted snapshot");

            skill = skills.Configure(skill.Summary.Id, true, skill.Summary.Bindings, skill.Summary.Revision);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            skillModels.BeforePrepareAsync = async token =>
            { entered.TrySetResult(true); await release.Task.WaitAsync(token); };
            var disposedBefore = skillModels.Disposed;
            using (var skillDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                var pending = skillGenerate.ExecuteAsync(Context(SkillRun("skill-preparing"), skillArgs), skillDeadline.Token);
                try
                {
                    await entered.Task.WaitAsync(skillDeadline.Token);
                    skill = skills.Configure(skill.Summary.Id, false, skill.Summary.Bindings, skill.Summary.Revision);
                }
                finally { release.TrySetResult(true); }
                var rejected = await pending;
                Check(rejected.State == WorkflowEffectState.Failed && skillModels.Generated == 1 &&
                      skillModels.Disposed == disposedBefore + 1 &&
                      skillModels.Last!.Messages.SelectMany(message => message.Content).OfType<TextContentPart>()
                          .Any(part => part.Text.Contains("FROZEN-SKILL-CANARY", StringComparison.Ordinal)) &&
                      skillSnapshot.GetRawText() == snapshotPin,
                    "workflow validates the actual prepared skill input, releases it after revocation and preserves the accepted snapshot");
            }

            // First-use host normalization is not an external profile edit. Keep its timing separate
            // from the real overlapping edit below so the final equality gate remains meaningful.
            var admissionStore = new StateStore(Path.Combine(root, "admission"));
            var admissionConfiguration = new Configuration(admissionStore);
            admissionConfiguration.Get();
            var lead = new AgentProfile
            {
                Id = "lead", Name = "Cerebral", Role = "lead", Revision = 7, ModelId = "admission-model",
                AutomaticCompaction = false, FollowsDefaultModel = false, FollowsModelBudgets = false,
                ContextTokens = 8192, ResponseTokens = 512, AllowedTools = ["*"], Capabilities = ["files"], AllowedRoots = [root]
            };
            admissionStore.Put("agent", lead.Id, lead);
            admissionStore.Put("model", lead.ModelId, new ModelRecord
            {
                Id = lead.ModelId, Path = Path.Combine(root, "admission-model.gguf"), AutomaticContextSizing = false,
                ContextTokens = 8192, MaximumContextTokens = 8192, RecommendedContextTokens = 8192
            });
            var admissionTools = new Tools();
            var admissionBridge = new WorkerWorkflowEffects(admissionStore, admissionConfiguration, new Models(), admissionTools);
            var admissionHost = new WorkerWorkflows(admissionStore, admissionConfiguration, new EventHub(),
                [admissionBridge, new ConversationWorkflowModule()],
                [new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []), ConversationWorkflowModule.PackageBinding], admissionTools);
            SubmitWorkflowRequest Admission(string id) => new(id, id + "-conversation", lead.Id,
                ConversationWorkflowModule.DefinitionId, ConversationAgentHarness.Version, "A direct answer please.", null, Element(new { }));
            Check(string.IsNullOrWhiteSpace(admissionStore.Get<HostSettings>("settings", "host")!.DefaultModelId) &&
                !admissionStore.Get<AgentProfile>("agent", lead.Id)!.FollowsDefaultModel,
                "first admission fixture begins with sole lead and no normalized default model");
            var firstAdmission = await admissionHost.SubmitAsync(Admission("normalized-admission"), null, default);
            var normalizedLead = admissionStore.Get<AgentProfile>("agent", lead.Id)!;
            Check(firstAdmission.Status == WorkflowStatus.Queued && normalizedLead.FollowsDefaultModel &&
                normalizedLead.Revision == lead.Revision + 1 &&
                admissionStore.Get<HostSettings>("settings", "host")!.DefaultModelId == lead.ModelId &&
                WorkerExecutionSnapshot.Read(firstAdmission.Submission.SettingsSnapshot).Profile.Revision == normalizedLead.Revision,
                "first async admission completes lazy normalization before freezing the accepted profile");
            admissionHost.Store.Cancel(firstAdmission.Id);
            using var admissionDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var listEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            admissionTools.BeforeListAsync = async token => { listEntered.SetResult(); await releaseList.Task.WaitAsync(token); };
            var pendingAdmission = admissionHost.SubmitAsync(Admission("concurrent-profile-edit"), null, admissionDeadline.Token);
            await listEntered.Task.WaitAsync(admissionDeadline.Token);
            var editedLead = admissionStore.Get<AgentProfile>("agent", lead.Id)!;
            editedLead.Instructions = "A real profile edit while asynchronous discovery is pending.";
            editedLead.Revision++;
            admissionStore.Put("agent", editedLead.Id, editedLead);
            releaseList.SetResult();
            var concurrentRejected = false;
            try { await pendingAdmission; }
            catch (WorkflowConflictException error) when (error.Message.Contains("profile changed during admission", StringComparison.Ordinal))
            { concurrentRejected = true; }
            Check(concurrentRejected && admissionHost.Store.TryGet("concurrent-profile-edit") is null &&
                admissionHost.Journal.GetRevision("concurrent-profile-edit-conversation") == 0 &&
                admissionStore.Get<AgentProfile>("agent", lead.Id)!.Instructions == editedLead.Instructions,
                "a genuine profile edit during suspended discovery still rejects admission without inserting a run or losing the edit");
            admissionTools.BeforeListAsync = null;
            var afterEdit = await admissionHost.SubmitAsync(Admission("admission-after-edit"), null, default);
            Check(WorkerExecutionSnapshot.Read(afterEdit.Submission.SettingsSnapshot).Profile.Instructions == editedLead.Instructions,
                "a fresh admission accepts the revised profile after the rejected overlapping request");
            checks += await StructuredRejectionEffectsAsync(Path.Combine(root, "structured-rejection"));
            checks += await PluginFeatureBridgeAsync(Path.Combine(root, "plugin-feature"));
            checks += await PluginFeatureBridgeAsync(Path.Combine(root, "plugin-feature-relay"), relay: true);
            checks += await PluginFeatureBridgeAsync(Path.Combine(root, "plugin-feature-context-main"), genericMain: true);
            checks += await PluginFeatureBridgeAsync(Path.Combine(root, "plugin-feature-detailed-main"), detailedMain: true);
            checks += PluginFeatureReceiptProjection();
            checks += await PluginFeatureToolOutcomeProjectionAsync(Path.Combine(root, "plugin-feature-tool-outcome"));
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            SqliteConnection.ClearAllPools();
            var tempParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var scratch = Path.GetFullPath(root);
            const string prefix = "cerebral-conversation-effects-";
            var name = Path.GetFileName(scratch);
            if (!string.Equals(Path.GetDirectoryName(scratch), tempParent,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !name.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[prefix.Length..], "N", out _) ||
                (File.GetAttributes(tempParent) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(scratch) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the exact owned conversation effects fixture root.");
            Directory.Delete(scratch, recursive: true);
        }
        catch
        {
            Console.Error.WriteLine("Conversation effects fixture failed; retained owned scratch: " + root);
            throw;
        }
        checks += await ToolGenerationEffectsTests.RunAsync();
        Console.WriteLine($"Conversation host bridge: {checks} SQLite/deterministic-adapter checks passed; no live inference or PAO.");
    }

    private static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, CerebralJson.Options);

    private sealed class FeatureConversationModule : IWorkflowModule
    {
        public FeatureConversationModule(bool detailedMain)
        {
            Workflows = [.. new ConversationWorkflowModule().Workflows,
                new AgentWorkflowDefinition(detailedMain
                    ? ConversationAgentHarness.CreateToolContextProjectionEdition()
                    : ConversationAgentHarness.CreateContextContributionEdition())];
        }

        public string Id => ConversationWorkflowModule.ModuleId;
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; }
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [];
    }

    // Actual journal/owned-route/registered-command composition. Cortex replies and generation are
    // deterministic fixture doubles; this does not exercise a native pipe, live plugin UI or model.
    private static async Task<int> PluginFeatureBridgeAsync(string root, bool relay = false,
        bool genericMain = false, bool detailedMain = false)
    {
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException("Feature bridge: " + label); checks++; }
        var state = new StateStore(Path.Combine(root, "state"));
        var config = new Configuration(state); var events = new EventHub();
        const string project = "feature-project", space = "project.feature-fixture";
        var settings = config.Get(); settings.DefaultModelId = "feature-model"; settings.DefaultModelWorkerId = "local";
        settings.CortexNamespaces = [space]; settings.CortexWriteNamespaces = [space];
        settings.McpServers = [new() { Id = "cortex", Enabled = true, ViaUserConnector = false,
            CortexNative = new(Path.Combine(root, "never-started.exe"), Path.Combine(root, "never-read.credential"), 0,
                relay ? new("fixture-never-connected", "S-1-5-21-1000", 0, Path.Combine(root, "never-started-relay.exe")) : null) }];
        config.Save(settings);
        var configuredTransport = config.Get().McpServers.Single(server => server.Id == "cortex");
        Check(configuredTransport.CortexNative is not null && !configuredTransport.ViaUserConnector &&
            (configuredTransport.CortexNative.Relay is not null) == relay,
            "saved fixture native transport has direct mode and exactly the requested relay presence");
        state.Put("navigation", "sidebar", new NavigationState
            { Nodes = [new() { Id = project, Kind = "project", Title = "Feature fixture", Path = root }] });
        new ProjectKnowledge(state, config, events).Save(new()
            { ProjectId = project, CortexServerId = "cortex", ReadNamespaces = [space], WriteNamespace = space,
                AutomaticRetrieval = false, AutomaticContinuity = false, RequireKnowledgeApproval = false });
        state.Put("model", "feature-model", new ModelRecord { Id = "feature-model", Path = Path.Combine(root, "never-loaded.gguf"),
            AutomaticContextSizing = false, ContextTokens = 32768, MaximumContextTokens = 32768, RecommendedContextTokens = 32768 });
        foreach (var (id, role) in new[] { ("feature-lead", "lead"), ("feature-helper", "helper") })
            state.Put("agent", id, new AgentProfile { Id = id, Role = role, Revision = 1, ModelId = "feature-model", Name = id,
                FollowsDefaultModel = false, FollowsModelBudgets = false, ContextTokens = 32768, ResponseTokens = 1024,
                AutomaticCompaction = false, MaxSteps = 128, MaxSeconds = 600, AllowedRoots = [root],
                AllowedTools = ["mcp.cortex.cortex_task", "mcp.cortex.cortex_read"],
                Capabilities = ["agents.delegate", "agents.collaborate", "mcp.cortex", "cortex.write"] });
        var packages = Path.Combine(root, "packages"); var package = Path.Combine(packages, "feature.task-provider");
        Directory.CreateDirectory(package);
        var assemblyName = Path.GetFileName(typeof(FeatureFixturePlugin).Assembly.Location);
        File.Copy(typeof(FeatureFixturePlugin).Assembly.Location, Path.Combine(package, assemblyName));
        File.WriteAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName), JsonSerializer.Serialize(new ServicePluginManifest
        {
            SchemaVersion = 2, Id = "feature.task-provider", Name = "Task feature fixture", Version = "1.0.0",
            Assembly = assemblyName, EntryType = typeof(FeatureFixturePlugin).FullName!,
            RequiredHostFacets = [PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet]
        }, CerebralJson.Options));
        using var plugins = new ServicePluginRuntime(packages, Path.Combine(root, "plugin-data"), events);
        Check(plugins.Status.Single().Loaded, "real package loader freezes the declared task-command mapping");
        var engineRoot = Path.Combine(root, "Engines");
        EngineHostTests.Pack(engineRoot, "A", true);
        await using var engine = new EngineController(engineRoot, Path.Combine(root, "EngineState"));
        await engine.InitializeAsync();
        Check(engine.SupportsWork("cerebral.agents.plan", 1), "real controlled Engine exposes the ordinary delegation-plan contract");
        var transport = new FeatureTaskTools(space);
        var models = new Models(); WorkerWorkflows? host = null; CollaborationService? collaboration = null;
        var effects = new WorkerWorkflowEffects(state, config, models, transport, workflowHost: () => host!)
            { OwnedCoordinationService = () => collaboration ?? throw new InvalidOperationException("Fixture collaboration is absent.") };
        IWorkflowModule conversationModule = genericMain || detailedMain
            ? new FeatureConversationModule(detailedMain) : new ConversationWorkflowModule();
        host = new WorkerWorkflows(state, config, events, [conversationModule, effects],
            [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []),
                .. plugins.PackageBindings], transport, engine: engine, contextRuntime: plugins);
        await using var unusedRuntime = new ModelRuntime(state, config.Get, events);
        using var scheduler = new JobScheduler(state, config, new FeatureNeverExecutor(), unusedRuntime, events,
            NullLogger<JobScheduler>.Instance, host);
        var collaborationStore = new CollaborationStore(host.Journal);
        var communication = new ConversationCommunicationStore(host.Journal);
        collaboration = new CollaborationService(collaborationStore,
            new WorkerCollaborationWorkflowGateway(host, scheduler, collaborationStore),
            new StoreCollaborationCommunicationGate(communication), events, communication);
        var mainVersion = detailedMain ? ConversationAgentHarness.ToolContextProjectionVersion
            : genericMain ? ConversationAgentHarness.ContextContributionVersion : ConversationWorkflowModule.DefinitionVersion;
        var main = await host.SubmitAsync(new("feature-main", "feature-main-chat", "feature-lead",
            ConversationWorkflowModule.DefinitionId, mainVersion,
            "Coordinate the bounded feature fixture.", null, Element(new { projectId = project, workingDirectory = root })), null, default);
        Check(main.Submission.DefinitionVersion == mainVersion && main.Submission.ProjectId == project &&
            main.Submission.Input.GetProperty("workingDirectory").GetString() == root,
            "the persisted selected Main edition carries its exact project and absolute working directory");
        if (genericMain || detailedMain)
        {
            Check(NativeConversationEditionPolicy.IsSupportedSavedMain(main.Submission) &&
                !NativeConversationEditionPolicy.IsSupportedSavedMain(main.Submission with { ParentRunId = "foreign-parent" }) &&
                !NativeConversationEditionPolicy.IsSupportedSavedMain(main.Submission with
                    { Caller = new(EventActorKind.Service, "cerebral.collaboration") }) &&
                !NativeConversationEditionPolicy.IsSupportedSavedMain(main.Submission with { DefinitionVersion = mainVersion + "-unsupported" }) &&
                !NativeConversationEditionPolicy.IsSupportedEdition(main.Submission.DefinitionId, main.Submission.DefinitionVersion),
                "only the actual owner Main admits its exact selected edition without widening helper editions");
            models.Script.Enqueue("""{"action":"coordinate","instruction":"Coordinate one bounded fixture helper."}""");
            main = await host.Runtime.RunAsync(main.Id);
            Check(main.Status == WorkflowStatus.Waiting && main.WaitingForRunIds.Count == 1 &&
                main.State.TryGetProperty("pendingCollaboration", out _),
                "the actual selected Main reaches its saved owned-Coordinator wait");
            var genericCoordinator = host.Store.Get(main.WaitingForRunIds.Single());
            Check(genericCoordinator.Submission.DefinitionVersion == ConversationWorkflowModule.DefinitionVersion &&
                genericCoordinator.Submission.ProjectId == project &&
                genericCoordinator.Submission.Input.GetProperty("projectId").GetString() == project &&
                genericCoordinator.Submission.Input.GetProperty("workingDirectory").GetString() == root,
                "the actual owned gateway persists the selected Main's directory in the default-edition Coordinator");
            var wrongProject = false;
            try { _ = CoordinationWorkflowBinding.CollaborationDirectory(main.Submission, "foreign-project", null); }
            catch (UnauthorizedAccessException) { wrongProject = true; }
            var wrongTarget = genericCoordinator.Submission with
            {
                Input = Element(new { projectId = project, workingDirectory = Path.Combine(root, "other-directory") })
            };
            var genericWrongTargetRefused = false;
            try { _ = CoordinationWorkflowBinding.CollaborationDirectory(main.Submission, project, wrongTarget); }
            catch (WorkflowConflictException) { genericWrongTargetRefused = true; }
            var unbound = main.Submission with { Input = Element(new { projectId = project }) };
            var explicitlyUnbound = main.Submission with
            {
                Input = Element(new { projectId = project, workingDirectory = (string?)null })
            };
            Check(wrongProject && genericWrongTargetRefused &&
                CoordinationWorkflowBinding.CollaborationDirectory(unbound, project, null) is null &&
                CoordinationWorkflowBinding.CollaborationDirectory(explicitlyUnbound, project, null) is null &&
                CoordinationWorkflowBinding.CollaborationDirectory(
                    main.Submission with { ParentRunId = "foreign-parent" }, project, null) is null &&
                CoordinationWorkflowBinding.CollaborationDirectory(
                    main.Submission with { Caller = new(EventActorKind.Service, "cerebral.collaboration") }, project, null) is null,
                "selected Main propagation retains project, bound-target and null-source refusal");
            models.Script.Enqueue("""{"action":"delegate","assignments":[{"profileId":"feature-helper","profileRevision":1,"instruction":"Wait for one bounded fixture decision."}]}""");
            genericCoordinator = await host.Runtime.RunAsync(genericCoordinator.Id);
            Check(genericCoordinator.Status == WorkflowStatus.Waiting && genericCoordinator.WaitingForRunIds.Count == 1,
                "the real default-edition Coordinator delegates one owned helper");
            var genericChild = host.Store.Get(genericCoordinator.WaitingForRunIds.Single());
            Check(genericChild.Submission.ProjectId == project &&
                genericChild.Submission.Input.GetProperty("projectId").GetString() == project &&
                genericChild.Submission.Input.GetProperty("workingDirectory").GetString() == root,
                "the actual helper persists the same project and inherited directory");
            await using var ordinaryTools = new ToolDispatcher(config.Get, stateDirectory: root);
            var dispatcher = new CommandDispatcher(state, config, unusedRuntime, scheduler, ordinaryTools,
                events, workflows: host, collaboration: collaboration);
            var directory = await dispatcher.ExecuteAsync(new("collaboration.workflow.directory",
                Element(new { mainConversationId = main.Submission.ConversationId, request = new { limit = 8 } }), null));
            Check(directory.Success && AgentDirectoryContract.ParseRead(directory.Data).Items.Count == 2,
                "the normal owned directory accepts the actual selected Main and its two contexts");
            var foreignDirectory = await dispatcher.ExecuteAsync(new("collaboration.workflow.directory",
                Element(new { mainConversationId = "foreign-main", request = new { limit = 8 } }), null));
            Check(!foreignDirectory.Success, "the normal directory still refuses a foreign Main");
            main = host.Store.Get(main.Id);
            var staleOwnerMessage = false;
            try { _ = host.OwnerMessage(new("stale-generic-owner-message", main.Id, main.Revision - 1,
                "Report the current work."), null); }
            catch (InvalidOperationException) { staleOwnerMessage = true; }
            var wrongRoleMessage = false;
            try { _ = host.OwnerMessage(new("coordinator-owner-message", genericCoordinator.Id, genericCoordinator.Revision,
                "Report the current work."), null); }
            catch (UnauthorizedAccessException) { wrongRoleMessage = true; }
            var ownerMessage = new WorkflowOwnerMessageRequest("generic-owner-message", main.Id, main.Revision,
                "Report what the helper is doing without cancelling it.");
            var receipt = host.OwnerMessage(ownerMessage, null);
            Check(staleOwnerMessage && wrongRoleMessage && receipt.RunId == main.Id &&
                host.OwnerMessage(ownerMessage, null) == receipt &&
                !host.Store.Get(genericChild.Id).IsTerminal,
                "the current selected Main accepts one owner message while stale and non-Main sources refuse");
            return checks;
        }
        var coordinate = effects.Commands.Single(x => x.Descriptor.Id == WorkerWorkflowEffects.OwnedCoordinateCommand);
        var coordinateArgs = Element(new { requestId = "feature-owned-coordinate", instruction = "Coordinate one passive helper." });
        main = host.Store.TryClaim(main.Id)!;
        main = host.Store.ApplyStep(main.Id, main.Revision, new(WorkflowContract.EmptyObject,
            new InvokeWorkflowCommand(coordinate.Descriptor.Id, 1, coordinateArgs)), coordinate.Descriptor);
        main = host.Store.DispatchEffect(main.Id, main.Revision);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var coordinated = await coordinate.ExecuteAsync(new(main.Effect!.Id, main.Submission, coordinateArgs) { RunId = main.Id }, default);
        Check(coordinated.State == WorkflowEffectState.Succeeded, "saved Main action enters the actual owned collaboration gateway");
        var coordinateData = coordinated.Data!.Value.Deserialize<WorkerWorkflowEffects.ToolData>(CerebralJson.Options)!;
        using var coordinateBody = JsonDocument.Parse(coordinateData.Content);
        var coordinator = host.Store.Get(coordinateBody.RootElement.GetProperty("targetRunId").GetString()!);
        var attempt = collaborationStore.Get(coordinateBody.RootElement.GetProperty("taskId").GetString()!);
        Check(attempt.SourceRunId == main.Id && attempt.TargetRunId == coordinator.Id &&
            host.OwnedContexts.Owner(coordinator.Submission.ConversationId)?.MainConversationId == main.Submission.ConversationId,
            "Coordinator target joins the genuine saved Main and collaboration attempt");
        Check(coordinator.Submission.DefinitionVersion == ConversationWorkflowModule.DefinitionVersion &&
            coordinator.Submission.ProjectId == project &&
            coordinator.Submission.Input.GetProperty("projectId").GetString() == project &&
            coordinator.Submission.Input.GetProperty("workingDirectory").GetString() == root,
            "the owned Coordinator persists the Main source's exact project and working directory");
        var wrongProjectRefused = false;
        try { _ = CoordinationWorkflowBinding.CollaborationDirectory(main.Submission, "foreign-project", null); }
        catch (UnauthorizedAccessException) { wrongProjectRefused = true; }
        Check(wrongProjectRefused, "source working directory cannot cross the saved project boundary");
        var wrongTargetDirectory = coordinator.Submission with
        {
            Input = Element(new { projectId = project, workingDirectory = Path.Combine(root, "other-directory") })
        };
        var wrongTargetRefused = false;
        try { _ = CoordinationWorkflowBinding.CollaborationDirectory(main.Submission, project, wrongTargetDirectory); }
        catch (WorkflowConflictException) { wrongTargetRefused = true; }
        Check(wrongTargetRefused, "an already-bound target cannot adopt a different source directory");
        var unboundSource = main.Submission with { Input = Element(new { projectId = project }) };
        var unboundDirectory = CoordinationWorkflowBinding.CollaborationDirectory(unboundSource, project, null);
        var nullDirectorySource = main.Submission with
        {
            Input = Element(new { projectId = project, workingDirectory = (string?)null })
        };
        var unboundHelper = CoordinationWorkflowBinding.Read(state.Get<AgentProfile>("agent", "feature-helper")!, project)
            .InheritConversationWorkingDirectory(unboundSource);
        Check(unboundDirectory is null &&
            CoordinationWorkflowBinding.CollaborationDirectory(nullDirectorySource, project, null) is null &&
            !unboundHelper.Input.TryGetProperty("workingDirectory", out _),
            "missing or null source directory does not invent a Coordinator or helper working directory");
        host.Store.CompleteEffect(main.Id, main.Effect.Id, coordinated,
            Math.Max(1, (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        models.Script.Enqueue("""{"action":"delegate","assignments":[{"profileId":"feature-helper","profileRevision":1,"instruction":"Wait for a bounded fixture decision."}]}""");
        coordinator = await host.Runtime.RunAsync(coordinator.Id);
        Check(coordinator.Status == WorkflowStatus.Waiting && coordinator.WaitingForRunIds.Count == 1,
            "actual Conversation delegation admits a real Waiting child barrier");
        var childId = coordinator.WaitingForRunIds.Single();
        var child = host.Store.Get(childId);
        Check(child.Submission.ProjectId == project &&
            child.Submission.Input.GetProperty("projectId").GetString() == project &&
            child.Submission.Input.GetProperty("workingDirectory").GetString() == root,
            "the delegated helper persists the same owned project and inherited working directory");
        var accepted = coordinator.Submission.SettingsSnapshot.Clone();
        var caller = new FeatureCaller(main.Submission.ConversationId);
        PluginFeatureProposalV1 Proposal(string key) => PluginFeatureContractV1.CreateProposal(key,
            new(caller.Identity.ChatGeneration, main.Submission.ConversationId), FeatureFixturePlugin.TaskRequirement,
            Element(new { requestId = key, action = "list", limit = 1 }));
        var first = Proposal("feature-list-original");
        var unscoped = false;
        try
        {
            using var invalid = host.PluginFeatures.EnterServiceCallback("feature.task-provider", "1.0.0", "legacy",
                new object(), new WorkerPluginFeatureLifetime(), new(state.Get<AgentProfile>("agent", "feature-lead")!,
                    coordinator.Submission.ConversationId, coordinator.Submission.RequestId, EffectId: "fabricated-public-effect"));
        }
        catch (UnauthorizedAccessException) { unscoped = true; }
        Check(unscoped && transport.Executions == 0,
            "public context/profile/effect values cannot mint an absent private service callback scope");
        var denied = false;
        try { await host.PluginFeatures.ProposeAsync(caller, first, default); }
        catch (UnauthorizedAccessException) { denied = true; }
        Check(denied && host.Store.Get(coordinator.Id).PendingHostCommand is null && transport.Executions == 0,
            "mere process/chat attribution cannot replace the exact host action commitment");
        caller.Commit(first);
        if (relay)
        {
            var relayRefused = false;
            try { await host.PluginFeatures.ProposeAsync(caller, first, default); }
            catch (NotSupportedException) { relayRefused = true; }
            Check(relayRefused && host.Store.Get(coordinator.Id).PendingHostCommand is null && transport.Executions == 0,
                "a genuinely admitted matching relay configuration refuses this direct-native-only feature before command/provider dispatch");
            return checks;
        }
        var queued = await host.PluginFeatures.ProposeAsync(caller, first, default);
        Check(queued.Status == "queued-for-dispatch" && queued.Admission?.RunId == coordinator.Id && caller.Dispatches == 0,
            "proposal atomically queues the existing registered command without claiming provider admission");
        var retry = new FeatureCaller(main.Submission.ConversationId);
        var recovered = await host.PluginFeatures.ProposeAsync(retry, first, default);
        Check(recovered.Admission == queued.Admission && retry.Stored == 1 && retry.Dispatches == 0,
            "lost-first-reply retry recovers original identity before a new commitment/provider admission");
        var divergent = PluginFeatureContractV1.CreateProposal(first.IntentKey, first.ExpectedChat, first.Requirement,
            Element(new { requestId = first.IntentKey, action = "list", limit = 2 }));
        var conflict = false;
        try { await host.PluginFeatures.ProposeAsync(retry, divergent, default); }
        catch (WorkflowConflictException) { conflict = true; }
        Check(conflict && host.Store.Get(coordinator.Id).HostCommands!.Count == 1 && transport.Executions == 0,
            "same stable intent with changed client input refuses without a second command or provider call");
        coordinator = await host.Runtime.RunAsync(coordinator.Id);
        var lookup = new PluginFeatureIntentLookupV1(1, first.IntentKey, first.ProposalSha256, first.ExpectedChat);
        var completed = await host.PluginFeatures.InspectIntentAsync(retry, lookup, default);
        Check(completed.Status == "succeeded" && completed.OriginalOutcome == "succeeded" && completed.Output is not null &&
            caller.Dispatches == 1 && transport.Executions == 1 && caller.LastEffect == queued.Admission!.EffectId &&
            coordinator.Status == WorkflowStatus.Waiting && coordinator.WaitingForRunIds.SequenceEqual([childId]) &&
            JsonElement.DeepEquals(accepted, coordinator.Submission.SettingsSnapshot),
            "real registered task handler consumes original authority once and atomically restores the unchanged barrier/pin");
        var cancelProposal = Proposal("feature-list-cancel"); caller.Commit(cancelProposal);
        var pending = await host.PluginFeatures.ProposeAsync(caller, cancelProposal, default);
        var cancelled = await host.PluginFeatures.RequestCancellationAsync(retry,
            new(1, cancelProposal.IntentKey, cancelProposal.ProposalSha256, cancelProposal.ExpectedChat), default);
        Check(cancelled.Status == "rejected" && cancelled.OriginalOutcome == "rejected-before-dispatch" &&
            transport.Executions == 1 && !host.Store.Get(childId).CancelRequested &&
            host.Store.Get(coordinator.Id).WaitingForRunIds.SequenceEqual([childId]),
            "invocation cancellation before dispatch has positive no-dispatch evidence and never cancels children");
        var staleProposal = Proposal("feature-list-stale"); caller.Commit(staleProposal);
        await host.PluginFeatures.ProposeAsync(caller, staleProposal, default);
        caller.Current = false;
        var refused = await host.Runtime.RunAsync(coordinator.Id);
        Check(refused.Status == WorkflowStatus.Waiting && transport.Executions == 1 &&
            (await host.PluginFeatures.InspectIntentAsync(retry,
                new(1, staleProposal.IntentKey, staleProposal.ProposalSha256, staleProposal.ExpectedChat), default)).Status == "rejected",
            "retired native source refuses the queued original before provider I/O");
        plugins.Dispose();
        var afterRetirement = await host.PluginFeatures.InspectIntentAsync(retry, lookup, default);
        var replay = await host.PluginFeatures.ProposeAsync(retry, first, default);
        Check(afterRetirement.Admission == completed.Admission && afterRetirement.Output is not null &&
            replay.Admission == completed.Admission && transport.Executions == 1,
            "stored terminal original provider/schema/result stay readable after provider retirement with no retarget/replay");
        return checks;
    }

    // Explicitly synthetic immutable observation values exercise the actual data-only projector.
    // They are never inserted into a journal, retagged as native results or treated as admissions.
    private static int PluginFeatureReceiptProjection()
    {
        var original = ProjectionReceipt();
        var toolData = Element(new WorkerWorkflowEffects.ToolData("feature.echo", "{}", false,
            new(ToolExecutionOutcome.Succeeded, "feature.provider", RequestId: "synthetic-effect", State: "completed")));
        var checks = 0;
        foreach (var state in new[] { WorkflowEffectState.Unknown, WorkflowEffectState.Failed, WorkflowEffectState.Succeeded })
        {
            var observed = new WorkflowHostCommandObservation(original, state, null, new(state, toolData));
            var projected = WorkerPluginFeatureAdmission.ProjectOriginalReceipt(observed, new string('d', 64));
            var expected = state == WorkflowEffectState.Unknown ? "unknown" : state == WorkflowEffectState.Failed ? "failed" : "succeeded";
            if (projected.Status != expected || projected.OriginalOutcome != expected ||
                (projected.Output is not null) != (state == WorkflowEffectState.Succeeded))
                throw new InvalidOperationException("Nested tool success must not override the durable host outcome or admit unusable typed data.");
            checks++;
        }
        return checks;
    }

    private static WorkflowHostCommandReceipt ProjectionReceipt()
    {
        var operation = FeatureFixturePlugin.Operation;
        var provenance = Element(new { schemaVersion = 1, providerRuntime = "service", providerId = "feature.provider",
            providerVersion = "1.0.0", providerGeneration = "synthetic-generation", providerFingerprint = new string('a', 64),
            operation, targetKind = "tool", targetId = "feature.echo", targetVersion = 1, mappingSha256 = new string('b', 64),
            outputSchema = FeatureFixturePlugin.Schema, consumerRuntime = "desktop", consumerId = "feature.consumer",
            mainConversationId = "synthetic-main" });
        return new WorkflowHostCommandReceipt("synthetic-request", "synthetic-scope", "synthetic-origin",
            "synthetic-intent", "synthetic-run", "synthetic-effect", 2, DateTimeOffset.UnixEpoch)
            { IntentSha256 = new string('c', 64), HostProvenance = provenance };
    }

    // Actual standard ToolAsync produces and persists both outcomes. Only the admission header
    // passed to the pure projector is synthetic; it is never stored as a real host admission.
    private static async Task<int> PluginFeatureToolOutcomeProjectionAsync(string root)
    {
        var state = new StateStore(root); var config = new Configuration(state);
        var settings = config.Get(); settings.DefaultModelId = "outcome-model"; settings.DefaultModelWorkerId = "local"; config.Save(settings);
        var profile = new AgentProfile { Id = "outcome-helper", Role = "helper", ModelId = "outcome-model",
            FollowsDefaultModel = false, FollowsModelBudgets = false, ContextTokens = 8192, ResponseTokens = 512,
            AutomaticCompaction = false, AllowedTools = ["feature.echo"], Capabilities = ["files"], AllowedRoots = [root] };
        state.Put("agent", profile.Id, profile);
        state.Put("model", profile.ModelId, new ModelRecord { Id = profile.ModelId, Path = Path.Combine(root, "never-loaded.gguf"),
            AutomaticContextSizing = false, ContextTokens = 8192, MaximumContextTokens = 8192, RecommendedContextTokens = 8192 });
        var tools = new FeatureOutcomeTools(); var effects = new WorkerWorkflowEffects(state, config, new Models(), tools);
        var handler = effects.Commands.Single(x => x.Descriptor.Id == WorkerWorkflowEffects.ToolCommand);
        var store = new WorkflowStore(new EventJournal(state.EngineDatabasePath));
        var snapshot = await WorkerExecutionSnapshot.CaptureAsync(state, profile, config, tools,
            [new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])], default);
        var checks = 0;
        foreach (var followUp in new[] { false, true })
        {
            tools.InvalidFollowUp = followUp;
            var id = followUp ? "outcome-follow-up-refused" : "outcome-confirmed-success";
            var run = store.Submit(new(id, id + "-chat", profile.Id, "fixture:feature-tool", "1.0.0", "Controlled tool outcome.", null,
                WorkflowContract.EmptyObject, snapshot));
            run = store.TryClaim(run.Id)!;
            var arguments = Element(new WorkerWorkflowEffects.ToolArguments("feature.echo", WorkflowContract.EmptyObject));
            run = store.ApplyStep(run.Id, run.Revision, new(WorkflowContract.EmptyObject,
                new InvokeWorkflowCommand(handler.Descriptor.Id, 1, arguments)), handler.Descriptor);
            run = store.DispatchEffect(run.Id, run.Revision, 1);
            var result = await handler.ExecuteAsync(new(run.Effect!.Id, run.Submission, arguments) { RunId = run.Id }, default);
            store.CompleteEffect(run.Id, run.Effect.Id, result, 1);
            var saved = store.GetEffectResult(run.Id, run.Effect.Id)!;
            var data = saved.Data!.Value.Deserialize<WorkerWorkflowEffects.ToolData>(CerebralJson.Options)!;
            var originalBytes = saved.Data.Value.GetRawText();
            var observed = new WorkflowHostCommandObservation(ProjectionReceipt(), saved.State, null, saved);
            var projected = WorkerPluginFeatureAdmission.ProjectOriginalReceipt(observed, new string('d', 64));
            var expected = followUp ? "failed" : "succeeded";
            if (projected.Status != expected || projected.OriginalOutcome != expected ||
                (projected.Output is not null) != !followUp || data.Evidence?.Outcome != ToolExecutionOutcome.Succeeded ||
                store.GetEffectResult(run.Id, run.Effect.Id)!.Data!.Value.GetRawText() != originalBytes || tools.Executions != (followUp ? 2 : 1))
                throw new InvalidOperationException("Actual tool outcome/follow-up failure must remain authoritative without changing provider evidence or replay.");
            checks++;
        }
        return checks;
    }

    private sealed class FeatureOutcomeTools : IToolDispatcher
    {
        public int Executions;
        public bool InvalidFollowUp;
        public Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ToolDescriptor>>([new("feature.echo", "Controlled tool provider", FeatureFixturePlugin.Schema, "files")]);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Executions++;
            return Task.FromResult(new ToolResult(true, "{}", Generation: InvalidFollowUp
                ? new("invalid\0follow-up", "feature.echo", WorkflowContract.EmptyObject) : null)
                { Evidence = new(ToolExecutionOutcome.Succeeded, "feature.provider", RequestId: context.EffectId, State: "completed") });
        }
    }

    private sealed class FeatureCaller(string conversation) : IWorkerPluginFeatureCaller
    {
        public WorkerPluginFeatureCallerIdentity Identity { get; } = new("desktop", "feature.consumer", "1.0.0", "fixture-generation",
            "fixture-feature-origin", conversation, "fixture-chat-generation", "1");
        public CancellationToken Lifetime => CancellationToken.None;
        public bool Current = true;
        public bool IsCurrent => Current;
        private string? intent, digest;
        public int Dispatches, Stored;
        public string? LastEffect;
        public void Commit(PluginFeatureProposalV1 value) { intent = value.IntentKey; digest = value.ProposalSha256; }
        public void RequireCurrent() { if (!Current) throw new UnauthorizedAccessException("Fixture source retired."); }
        public void RequireProposal(string key, string sha) { RequireCurrent(); if (intent != key || digest != sha) throw new UnauthorizedAccessException("Fixture action was not committed."); }
        public void AcknowledgeStoredIntent() => Stored++;
        public void AcknowledgeProviderDispatch(string requestId, string runId, string effectId)
        { RequireCurrent(); Dispatches++; LastEffect = effectId; }
    }
    private sealed class FeatureNeverExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("The feature fixture never starts the legacy executor.");
    }
    private sealed class FeatureTaskTools(string space) : IToolDispatcher
    {
        public int Executions;
        private static JsonElement Fields(params string[] names) => Element(new
            { type = "object", properties = names.ToDictionary(x => x, _ => new { type = "string" }) });
        private static JsonElement TaskSchema()
        {
            var fields = new Dictionary<string, object>
            {
                ["action"] = new { type = "string", @enum = new[] { "create", "configureWorkflow", "claim", "claimNext", "submit",
                    "reviewAccept", "reviewChanges", "recover", "reopen", "authorizeIndependent", "move", "dependencyAdd", "dependencyRemove", "list" } },
                ["workflow"] = Fields("projectId", "planTaskId", "coordinatorTaskId", "kind", "acceptanceCriteria"),
                ["submission"] = Fields("fullTask", "attemptId", "evidence"), ["review"] = Fields("submission", "attemptId", "verifiedEvidenceIds"),
                ["selection"] = Element(new { type = "object", properties = new { projectId = new { type = "string" }, plan = Fields("namespace", "recordType", "recordId", "revision") } }),
                ["limit"] = new { type = "integer", minimum = 1, maximum = 8 }
            };
            foreach (var field in new[] { "namespace", "taskId", "expectedRevision", "idempotencyKey", "participantTaskId", "attemptId", "beforeTaskId", "afterSiblingTaskId", "dependencyId" })
                fields[field] = new { type = "string" };
            return Element(new { type = "object", properties = fields });
        }
        private readonly ToolDescriptor[] descriptors = [new("mcp.cortex.cortex_task", "Synthetic task metadata", TaskSchema(), "mcp.cortex"),
            new("mcp.cortex.cortex_read", "Synthetic exact-read metadata", Fields("namespace", "recordType", "recordId", "revision"), "mcp.cortex")];
        public Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token) => Task.FromResult<IReadOnlyList<ToolDescriptor>>(descriptors);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (call.Name != "mcp.cortex.cortex_task" || call.Arguments.GetProperty("action").GetString() != "list")
                throw new InvalidOperationException("The feature fixture permits only its fixed synthetic read.");
            var authority = context.TaskWorkflowAuthority ?? throw new UnauthorizedAccessException("Actual task authority required.");
            authority.RequireDescriptor(descriptors[0]); authority.ConsumeDispatch("cortex_task", call.Arguments, context);
            Executions++;
            return Task.FromResult(new ToolResult(true, Element(new { structuredContent = new
                { effectiveNamespaces = new[] { space }, items = Array.Empty<object>() } }).GetRawText()));
        }
    }
    private static string Text(ContextWindow window) => string.Join('\n', window.Contributions.SelectMany(x => x.Messages)
        .SelectMany(x => x.Content).OfType<TextContentPart>().Select(x => x.Text));
    private sealed class Tools : IToolDispatcher
    {
        public bool FullAccessActive => false;
        public bool IncludeNew, ChangeRead, HeavyHints, HugeReadDescription;
        public Action? OnList;
        public Func<CancellationToken, Task>? BeforeListAsync;
        public int Executions;
        public async Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); OnList?.Invoke();
            if (BeforeListAsync is not null) await BeforeListAsync(token);
            var hintNames = Enumerable.Range(0, 8).Select(i => "file.hint" + i + new string('x', 55)).ToArray();
            var result = Enumerable.Range(0, 70).Select(i => new ToolDescriptor("file.fixture" + i,
                new string('d', 300), Element(new { type = "object", additionalProperties = false }), "files")
                { PrerequisiteTools = HeavyHints ? hintNames : Array.Empty<string>() }).ToList();
            if (HeavyHints)
                result.AddRange(hintNames.Select(name => new ToolDescriptor(name, "Read hint",
                    Element(new { type = "object", additionalProperties = false }), "files")));
            result.Add(new("file.read", HugeReadDescription ? new string('h', 50_000) : ChangeRead ? "changed read" : "Read a file",
                Element(new { type = "object" }), "files")
                { PrerequisiteTools = ["file.fixture0", "unavailable.tool"] });
            result.Add(new("file.service-sink", "Host-owned sink", Element(new { type = "object" }), "files")
                { ModelVisible = false });
            if (IncludeNew) result.Add(new("file.new", "New after admission", Element(new { type = "object" }), "files"));
            return result;
        }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        { Executions++; throw new InvalidOperationException("Lookup must not execute tools."); }
    }
    private static async Task<int> StructuredRejectionEffectsAsync(string root)
    {
        var checks = 0;
        void Check(bool condition, string label)
        { if (!condition) throw new InvalidOperationException("Structured rejection effects: " + label); checks++; }
        var store = new StateStore(Path.Combine(root, "data"));
        var configuration = new Configuration(store);
        _ = configuration.Get();
        var profile = new AgentProfile
        {
            Id = "rejection-owner", Name = "Fixture owner", ModelId = "rejection-fixture",
            FollowsModelBudgets = false, ContextTokens = 8192, ResponseTokens = 512,
            ReasoningMode = "on", ReasoningTokens = 128, AutomaticCompaction = false,
            TaskBudgetPolicy = new(1, 8192, 512, false), AllowedRoots = [root], AllowedTools = [], Capabilities = []
        };
        store.Put("agent", profile.Id, profile);
        store.Put("model", profile.ModelId, new ModelRecord
        {
            Id = profile.ModelId, Path = Path.Combine(root, "fixture.gguf"), AutomaticContextSizing = false,
            ContextTokens = 8192, MaximumContextTokens = 8192, RecommendedContextTokens = 8192
        });
        var tools = new Tools();
        await using var meter = new ModelRuntime(store, configuration.Get, new EventHub());
        var workflows = new WorkflowStore(new EventJournal(store.EngineDatabasePath));
        async Task<(WorkflowCommandResult Result, RegisteredReasoningIntegrationChecks.ProtocolComposition Fixture)> Execute(
            string id, int commandVersion, string edition, bool generic = false)
        {
            var fixture = new RegisteredReasoningIntegrationChecks.ProtocolComposition(meter, profile.ModelId);
            try
            {
                var bridge = new WorkerWorkflowEffects(store, configuration,
                    generic ? new RejectionShapedGenericAdapter() : fixture.Adapter, tools);
                var snapshot = await WorkerExecutionSnapshot.CaptureAsync(store, profile, configuration, tools,
                    [new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])], default);
                var run = workflows.Submit(new(id, id + "-chat", profile.Id, ConversationWorkflowContract.DefinitionId,
                    edition, "Fixed public fixture request", null, Element(new { }), snapshot,
                    Caller: new(EventActorKind.User, "owner")));
                var args = Element(new WorkerWorkflowEffects.GenerateArguments(
                    [new("user", [new TextContentPart("fixed fixture")])],
                    ResponseLimit: 512, ResponseSchema: Element(new { type = "object" }),
                    Context: new(0, 0, []), ContextLimit: 8192));
                var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(args, new JsonSerializerOptions(CerebralJson.Options) { WriteIndented = false })));
                var state = Element(new
                {
                    phase = "model", structuredRejectionRepair = new { schemaVersion = 1, runId = run.Id },
                    pendingOwnerReplyRequestId = (string?)null, pendingArguments = (object?)null,
                    pendingTaskBudgetGeneration = new { schemaVersion = 1, runId = run.Id,
                        commandVersion, argumentsSha256 = digest }
                });
                var handler = bridge.Commands.Single(command => command.Descriptor.Id == WorkerWorkflowEffects.GenerateCommand &&
                    command.Descriptor.Version == commandVersion);
                run = workflows.TryClaim(run.Id)!;
                run = workflows.ApplyStep(run.Id, run.Revision,
                    new(state, new InvokeWorkflowCommand(WorkerWorkflowEffects.GenerateCommand, commandVersion, args)), handler.Descriptor);
                run = workflows.DispatchEffect(run.Id, run.Revision);
                var result = await handler.ExecuteAsync(new(run.Effect!.Id, run.Submission, args) { RunId = run.Id }, default);
                return (result, fixture);
            }
            catch { await fixture.DisposeAsync(); throw; }
        }
        var known = await Execute("known-native-rejection", 5, ConversationAgentHarness.StructuredRejectionRepairVersion);
        await using (known.Fixture)
        {
            var data = known.Result.Data!.Value.Deserialize<WorkerWorkflowEffects.GenerationData>(CerebralJson.Options)!;
            Check(known.Result.State == WorkflowEffectState.Failed &&
                data is { Generation.Finish: ModelGenerationFinish.Unknown, Generation.Text.Length: 0,
                    OutputOmitted: false, Context.Status: ContextProjectionStatus.Ready } &&
                data.Generation.GeneratedTokens == 7 && data.Generation.EvaluatedTokens == 3 &&
                data.Generation.PromptCache is null && data.Context.Metadata == data.Prepared &&
                known.Fixture.Protocol.Pool.AvailableCount == 1 && known.Fixture.Service.Observe().ActiveCallbacks == 0,
                "only new accepted task-budget effect promotes actual fully settled native JSON rejection, preserving safe payload/usage");
        }
        var old = await Execute("old-command-rejection", 4, ConversationAgentHarness.StructuredRejectionRepairVersion);
        await using (old.Fixture)
            Check(old.Result.State == WorkflowEffectState.Unknown &&
                old.Result.Data!.Value.GetProperty("generation").GetProperty("text").GetString() == "",
                "version four retains the original Unknown behavior even on the new edition");
        var wrongEdition = await Execute("wrong-edition-rejection", 5, ConversationAgentHarness.ContextContributionVersion);
        await using (wrongEdition.Fixture)
            Check(wrongEdition.Result.State == WorkflowEffectState.Failed && wrongEdition.Result.Data is null &&
                wrongEdition.Fixture.Protocol.Generated is null,
                "old accepted edition cannot invoke the new command or acquire native generation proof");
        var external = await Execute("generic-rejection-shaped-error", 5, ConversationAgentHarness.StructuredRejectionRepairVersion, generic: true);
        await using (external.Fixture)
            Check(external.Result.State == WorkflowEffectState.Unknown && external.Fixture.Protocol.Generated is null,
                "generic Unknown with identical safe error text never gains native rejection authority");

        // Final cleanup is exercised with real native-parser/registry/configured preparations.
        // These are deterministic HTTP fixtures, not native inference or business-run retries.
        foreach (var knownReadinessFailure in new[] { true, false })
        {
            await using var fixture = new RegisteredReasoningIntegrationChecks.ProtocolComposition(meter, profile.ModelId);
            var cleanup = new WorkflowGenerationCleanup();
            var prepared = await cleanup.Track(fixture.Adapter).PrepareAsync(new(profile.ModelId,
                [new("user", [new TextContentPart("fixed fixture")])], 8192, 512,
                ResponseSchema: Element(new { type = "object" })) { ReasoningTokens = 128 }, default);
            ModelGenerationResult? actual = null;
            var result = await cleanup.RunPreparedAsync(prepared, async () =>
            {
                actual = await prepared.GenerateAsync(null, default);
                var projection = new WorkerWorkflowEffects.GenerationData(actual with { PromptCache = null },
                    prepared.Metadata, 1, null, Context: new(ContextProjectionStatus.Ready, 0, 0, [], [], prepared.Metadata));
                cleanup.CaptureGeneration(prepared, actual, projection, new(0, 0, []));
                return new(WorkflowEffectState.Unknown, Element(projection), Error: actual.Error);
            });
            Check(!cleanup.CanClassifyKnownOutputRejection(result, default),
                "prepared settlement alone cannot classify before readiness cleanup");
            result = cleanup.DisposeReadiness(null, result);
            Check(actual?.PromptCache is not null && cleanup.CanClassifyKnownOutputRejection(result, default) &&
                !cleanup.CanClassifyKnownOutputRejection(result with { Data = Element(new { generation = actual }) }, default),
                "raw result identity survives only the exact host PromptCache-null projection");
            Exception failure = knownReadinessFailure
                ? new RegisteredNativeReadinessException(new IOException("fixed fixture readiness failure"),
                    new("fixture-attempt", profile.ModelId, RegisteredNativeReadinessStage.Release,
                        RegisteredNativeReadinessCleanup.KnownResident, "fixture-accounting", "fixture-runtime",
                        fixture.Protocol.InstanceId, null, [], true))
                : new IOException("fixed fixture unconfirmed readiness cleanup");
            result = cleanup.DisposeReadiness(new RejectionReadinessFailure(failure), result);
            Check(result.State == WorkflowEffectState.Unknown &&
                cleanup.CleanupUnconfirmed == !knownReadinessFailure &&
                !cleanup.CanClassifyKnownOutputRejection(result, default),
                knownReadinessFailure ? "known readiness failure vetoes promotion despite confirmed native release" :
                    "unconfirmed readiness cleanup vetoes promotion despite confirmed native release");
        }
        return checks;
    }

    private sealed class RejectionReadinessFailure(Exception error) : IDisposable
    { public void Dispose() => throw error; }

    private sealed class RejectionShapedGenericAdapter : IModelRuntimeAdapter
    {
        public ModelAdapterDescriptor Descriptor => LlamaPreparedReasoningGeneration.Adapter;
        public Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token) =>
            Task.FromResult<IPreparedModelGeneration>(new GenericPreparation(request));
        private sealed class GenericPreparation(ModelGenerationRequest request) : IPreparedModelGeneration
        {
            public PreparedModelMetadata Metadata { get; } = LlamaPreparedGeneration.ResolveBudget("generic-fixture",
                LlamaPreparedReasoningGeneration.Adapter, request, 3, 8192, "Deterministic generic fixture, no native proof.");
            public Task<ModelGenerationResult> GenerateAsync(Action<string>? onText, CancellationToken token) =>
                Task.FromResult(new ModelGenerationResult(ModelGenerationFinish.Unknown, "", 7, 3,
                    Error: "Reasoning did not return one structured JSON object; output was not adopted."));
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Models : IModelRuntimeAdapter
    {
        public ModelAdapterDescriptor Descriptor { get; } = new("conversation-fixture", "1.0.0", ["text"]);
        public ModelGenerationRequest? Last;
        public int Generated;
        public int Disposed;
        public Func<CancellationToken, Task>? BeforePrepareAsync;
        public Queue<string> Script { get; } = new();
        public async Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Last = request;
            if (BeforePrepareAsync is not null) await BeforePrepareAsync(token);
            return new Lease(this, request);
        }
        private sealed class Lease(Models owner, ModelGenerationRequest request) : IPreparedModelGeneration
        {
            private bool disposed;
            public PreparedModelMetadata Metadata { get; } = new("fixture", "conversation-fixture", "1.0.0", request.ModelId,
                42, request.ContextLimit, request.ResponseLimit, "deterministic fixture");
            public Task<ModelGenerationResult> GenerateAsync(Action<string>? onText, CancellationToken token)
            { token.ThrowIfCancellationRequested(); owner.Generated++; return Task.FromResult(new ModelGenerationResult(ModelGenerationFinish.Stop,
                owner.Script.TryDequeue(out var scripted) ? scripted : "Fixture reply", 2, 42)
                { PromptCache = new(42, 21, 21, 100) }); }
            public ValueTask DisposeAsync()
            { if (!disposed) { disposed = true; owner.Disposed++; } return ValueTask.CompletedTask; }
        }
    }
}
