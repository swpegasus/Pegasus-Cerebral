using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

internal static partial class CoordinationHarnessBindingTests
{
    private static async Task<int> RunStructuredRepairOwnedFiveAsync(string root, StateStore state,
        Configuration config, EventHub events, WorkerWorkflows host, DeterministicModels models,
        EmptyTools tools, Action<CollaborationService> bindOwnedCollaboration)
    {
        var checks = 0;
        void Check(bool condition, string reason, Func<string>? failureDiagnostic = null)
        {
            if (!condition)
            {
                var suffix = "";
                if (failureDiagnostic is not null)
                {
                    try { suffix = " " + failureDiagnostic(); }
                    catch (Exception) { suffix = " activation-main/1 diagnostic=unavailable"; }
                }
                throw new InvalidOperationException("Structured repair ownership: " + reason + suffix);
            }
            checks++;
        }
        var edition = ConversationAgentHarness.StructuredRejectionRepairVersion;
        await using var unusedRuntime = new ModelRuntime(state, config.Get, events);
        using var scheduler = new JobScheduler(state, config, new NeverLegacyExecutor(), unusedRuntime,
            events, NullLogger<JobScheduler>.Instance, host);
        var collaborationStore = new CollaborationStore(host.Journal);
        var communication = new ConversationCommunicationStore(host.Journal);
        var collaboration = new CollaborationService(collaborationStore,
            new WorkerCollaborationWorkflowGateway(host, scheduler, collaborationStore),
            new StoreCollaborationCommunicationGate(communication), events, communication);
        bindOwnedCollaboration(collaboration);
        await using var ordinaryTools = new ToolDispatcher(config.Get, stateDirectory: root);
        var dispatcher = new CommandDispatcher(state, config, unusedRuntime, scheduler, ordinaryTools,
            events, workflows: host, collaboration: collaboration);
        async Task<CommandResult> OwnerCall(string operation, object input, string? actor = null) =>
            await dispatcher.ExecuteAsync(new(operation, CerebralJson.Element(input), actor));
        async Task<AgentDirectoryRead> Read(string mainId, object request)
        {
            var result = await OwnerCall("collaboration.workflow.directory",
                new { mainConversationId = mainId, request });
            if (!result.Success) throw new InvalidOperationException("Structured directory read failed: " + result.Error);
            return AgentDirectoryContract.ParseRead(result.Data);
        }
        bool GeneratedWith(WorkflowRun run, int version) =>
            host.Journal.ReadPage(run.Submission.ConversationId).Events.Any(item =>
                item.Type == CerebralEventTypes.ToolCall && item.Data is { } data &&
                data.TryGetProperty("toolName", out var name) && name.GetString() == WorkerWorkflowEffects.GenerateCommand &&
                data.GetProperty("commandVersion").GetInt32() == version);

        // Failure-only metadata: read the same retained run once, never expose state, output or error text.
        string RunFailureDiagnostic(string runId, AgentProfile? requestedLegacy = null,
            AgentProfile? requestedProgrammer = null)
        {
            try
            {
                var saved = host.Store.Get(runId);
                var state = saved.State;
                bool ObjectProperty(JsonElement value, string name, out JsonElement field)
                {
                    field = default;
                    return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out field);
                }
                bool Matches(JsonElement value, string name, string expected) =>
                    ObjectProperty(value, name, out var field) && field.ValueKind == JsonValueKind.String &&
                    field.GetString() == expected;
                var markerPresent = ObjectProperty(state, "structuredRejectionRepair", out var marker) &&
                    marker.ValueKind == JsonValueKind.Object;
                var budgetPresent = ObjectProperty(state, "taskBudget", out var budget) &&
                    budget.ValueKind == JsonValueKind.Object;
                var phase = ObjectProperty(state, "phase", out var phaseValue) && phaseValue.ValueKind == JsonValueKind.String
                    ? phaseValue.GetString() switch
                    {
                        "start" => "start", "history" => "history", "catalog" => "catalog",
                        "context-contribution" => "context-contribution", "model" => "model",
                        "owned-coordinate" => "owned-coordinate", "delegate" => "delegate", "children" => "children",
                        "compact" => "compact", "questions" => "questions", _ => "other"
                    } : "absent";
                var command = saved.Effect?.CommandId switch
                {
                    WorkerWorkflowEffects.GenerateCommand => "generate", "cerebral.host:history" => "history",
                    "cerebral.host:catalog" => "catalog", WorkerWorkflowEffects.OwnedCoordinateCommand => "coordinate",
                    WorkerWorkflowEffects.DelegateCommand => "delegate",
                    null => "absent", _ => "other"
                };
                var status = Enum.IsDefined(saved.Status) ? saved.Status.ToString() : "other";
                var effectState = saved.Effect is { } effect && Enum.IsDefined(effect.State)
                    ? effect.State.ToString() : "absent-or-other";
                // Helpers are a saved admitted catalog. Unknown shape is never reported as a missing pair.
                var helperCoverage = "unavailable";
                int? helperCount = null;
                bool? legacyPairPresent = null, programmerPairPresent = null;
                if (ObjectProperty(state, "helpers", out var helperRows) && helperRows.ValueKind == JsonValueKind.Array)
                {
                    helperCount = helperRows.GetArrayLength();
                    var valid = helperRows.GetArrayLength() <= 16 && helperRows.EnumerateArray().All(row =>
                        ObjectProperty(row, "id", out var id) && id.ValueKind == JsonValueKind.String &&
                        id.GetString() is { Length: > 0 and <= 128 } &&
                        ObjectProperty(row, "revision", out var revision) && revision.ValueKind == JsonValueKind.Number &&
                        revision.TryGetInt32(out var value) && value >= 0);
                    helperCoverage = valid ? "complete" : "shape-unknown";
                    bool Pair(AgentProfile expected) => helperRows.EnumerateArray().Any(row =>
                        Matches(row, "id", expected.Id) && row.GetProperty("revision").GetInt32() == expected.Revision);
                    if (valid && requestedLegacy is not null) legacyPairPresent = Pair(requestedLegacy);
                    if (valid && requestedProgrammer is not null) programmerPairPresent = Pair(requestedProgrammer);
                }

                // One existing bounded journal page; retained results stay scoped to this exact run/call.
                // Coverage and nullable observations distinguish absence from partial or unreadable evidence.
                var journalCoverage = "unavailable";
                var delegateResultCoverage = "unavailable";
                bool? delegateCallSeen = null, delegateKnownFailed = null;
                bool? generate5Seen = null;
                string? firstDelegateFailureState = null, firstDelegateErrorSha256 = null;
                int? firstDelegateErrorLength = null;
                try
                {
                    var page = host.Journal.ReadPage(saved.Submission.ConversationId);
                    var calls = page.Events.Where(item => item.TurnId == saved.Id &&
                        item.Type == CerebralEventTypes.ToolCall).ToArray();
                    var callShape = calls.All(item => item.Data is { ValueKind: JsonValueKind.Object } data &&
                        ObjectProperty(data, "toolName", out var name) && name.ValueKind == JsonValueKind.String &&
                        ObjectProperty(data, "commandVersion", out var version) && version.ValueKind == JsonValueKind.Number &&
                        version.TryGetInt32(out var number) && number > 0 &&
                        ObjectProperty(data, "callId", out var id) && id.ValueKind == JsonValueKind.String &&
                        id.GetString() is { Length: > 0 and <= 256 });
                    var complete = page.NextAfterSequence is null && page.RetentionGap is null && callShape;
                    journalCoverage = !callShape ? "shape-unknown" : page.RetentionGap is not null
                        ? "retention-gap" : page.NextAfterSequence is not null ? "partial" : "complete";
                    var delegates = callShape ? calls.Where(item => Matches(item.Data!.Value,
                        "toolName", WorkerWorkflowEffects.DelegateCommand) &&
                        item.Data.Value.GetProperty("commandVersion").GetInt32() == 1).OrderBy(item => item.Sequence).ToArray() : [];
                    if (callShape)
                    {
                        var generated = calls.Any(item => Matches(item.Data!.Value, "toolName", WorkerWorkflowEffects.GenerateCommand) &&
                            item.Data.Value.GetProperty("commandVersion").GetInt32() == 5);
                        generate5Seen = generated ? true : complete ? false : null;
                        delegateCallSeen = delegates.Length > 0 ? true : complete ? false : null;
                    }
                    if (delegates.Length == 0)
                    {
                        delegateResultCoverage = complete ? "not-applicable" : "incomplete";
                        if (complete) delegateKnownFailed = false;
                    }
                    else if (delegates.Length > 8)
                        delegateResultCoverage = "overbound";
                    else
                    {
                        var allKnown = complete;
                        foreach (var call in delegates)
                        {
                            try
                            {
                                var delegateResult = host.Store.GetEffectResult(saved.Id,
                                    call.Data!.Value.GetProperty("callId").GetString()!, out var revision);
                                if (revision != saved.Revision)
                                {
                                    allKnown = false;
                                    delegateResultCoverage = "revision-drift";
                                    continue;
                                }
                                if (delegateResult.State is WorkflowEffectState.Failed or WorkflowEffectState.RejectedBeforeDispatch)
                                {
                                    delegateKnownFailed = true;
                                    if (firstDelegateFailureState is null)
                                    {
                                        firstDelegateFailureState = delegateResult.State.ToString();
                                        var bytes = Encoding.UTF8.GetBytes(delegateResult.Error ?? "");
                                        firstDelegateErrorLength = bytes.Length;
                                        firstDelegateErrorSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
                                    }
                                }
                                else if (delegateResult.State != WorkflowEffectState.Succeeded)
                                    allKnown = false;
                            }
                            catch (Exception)
                            {
                                allKnown = false;
                                delegateResultCoverage = "unavailable";
                            }
                        }
                        if (allKnown)
                        {
                            delegateResultCoverage = "complete";
                            delegateKnownFailed ??= false;
                        }
                        else if (delegateResultCoverage == "unavailable" && firstDelegateFailureState is not null)
                            delegateResultCoverage = "partial-known-failure";
                        else if (delegateResultCoverage == "unavailable")
                            delegateResultCoverage = "incomplete";
                    }
                }
                catch (Exception) { journalCoverage = "unavailable"; delegateResultCoverage = "unavailable"; }
                var errorBytes = Encoding.UTF8.GetBytes(saved.Error ?? "");
                var resultBytes = Encoding.UTF8.GetBytes(saved.Result?.GetRawText() ?? "");
                var result = JsonSerializer.Serialize(new
                {
                    schema = "activation-main/1", status, phase, command, effectState,
                    revision = saved.Revision, waitingCount = saved.WaitingForRunIds.Count,
                    commandVersion = saved.Effect?.CommandVersion,
                    markerPresent, markerRunMatches = markerPresent && Matches(marker, "runId", saved.Id),
                    budgetPresent, budgetRunMatches = budgetPresent && Matches(budget, "runId", saved.Id),
                    budgetProfileMatches = budgetPresent && Matches(budget, "profileId", saved.Submission.ProfileId),
                    budgetOriginOwner = budgetPresent && Matches(budget, "origin", "owner"),
                    budgetOriginCoordinator = budgetPresent && Matches(budget, "origin", "coordinator"),
                    generate5Seen, preparations = models.Preparations,
                    helperCoverage, helperCount, legacyPairPresent, programmerPairPresent,
                    journalCoverage, delegateCallSeen, delegateResultCoverage, delegateKnownFailed,
                    firstDelegateFailureState, firstDelegateErrorLength, firstDelegateErrorSha256,
                    scriptRemaining = models.Script.Count,
                    errorLength = errorBytes.Length, errorSha256 = Convert.ToHexStringLower(SHA256.HashData(errorBytes)),
                    resultLength = resultBytes.Length, resultSha256 = Convert.ToHexStringLower(SHA256.HashData(resultBytes))
                });
                return Encoding.UTF8.GetByteCount(result) <= 2048
                    ? result : "activation-main/1 diagnostic=overbound";
            }
            catch (Exception) { return "activation-main/1 diagnostic=unavailable"; }
        }

        // Explicit custom owner configuration remains exact, while absent settings get the new default.
        var programmer = state.Get<AgentProfile>("agent", "programmer")!;
        programmer.PluginSettings[SettingsKey] = CerebralJson.Element(new
        {
            schemaVersion = 1, definitionId = ProgrammingFixtureDefinition.Id,
            definitionVersion = ProgrammingFixtureDefinition.Version,
            input = new { rootPath = root, projectFile = "fixture.csproj" }
        });
        state.Put("agent", programmer.Id, programmer);
        models.Script.Enqueue("""{"action":"coordinate","instruction":"Coordinate five independent fixture workers."}""");
        var main = await host.SubmitAsync(new("repair-owner-main", "repair-owner-main-context", "binding-lead",
            ConversationWorkflowModule.DefinitionId, edition,
            "Coordinate five bounded workers and return their actual results.", null,
            CerebralJson.Element(new { projectId = ProjectId })), null, default);
        var beforeAdvance = await Read(main.Submission.ConversationId, new { limit = 2 });
        Check(beforeAdvance.Items.Count == 0 && beforeAdvance.ScopeComplete &&
            !main.State.TryGetProperty("structuredRejectionRepair", out _) && models.Preparations == 0,
            "genuine accepted empty-state Main permits passive directory before first Advance without minting a marker");
        main = await host.Runtime.RunAsync(main.Id);
        Check(main.Status == WorkflowStatus.Waiting && main.WaitingForRunIds.Count == 1 &&
            main.State.GetProperty("structuredRejectionRepair").GetProperty("runId").GetString() == main.Id &&
            main.State.GetProperty("taskBudget").GetProperty("origin").GetString() == "owner" && GeneratedWith(main, 5),
            "actual new Main has frozen owner policy and normal generate@5 before its original Coordinator wait",
            () => RunFailureDiagnostic(main.Id));
        bool PolicyRefuses(Action action)
        {
            try { action(); return false; }
            catch (Exception error) when (error is InvalidDataException or UnauthorizedAccessException) { return true; }
        }
        var altered = JsonNode.Parse(main.State.GetRawText())!.AsObject();
        altered["structuredRejectionRepair"]!["runId"] = "foreign-run";
        Check(PolicyRefuses(() => NativeConversationEditionPolicy.RequireMarkerIfPresent(main with
            { State = CerebralJson.Element(altered) })), "a present policy marker cannot name a foreign run even for passive data");
        altered = JsonNode.Parse(main.State.GetRawText())!.AsObject();
        altered["taskBudget"]!["origin"] = "worker";
        Check(PolicyRefuses(() => NativeConversationEditionPolicy.RequireOwnerReplyPolicy(main with
            { State = CerebralJson.Element(altered) })), "new reply policy refuses an altered accepted task-budget owner");
        var coordinatorId = main.WaitingForRunIds.Single();
        var queuedCoordinator = host.Store.Get(coordinatorId);
        var coordinatorMember = host.OwnedContexts.Owner(queuedCoordinator.Submission.ConversationId)!;
        Check(queuedCoordinator.Submission.DefinitionVersion == edition &&
            queuedCoordinator.Submission.ParentRunId is null &&
            queuedCoordinator.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.collaboration" } &&
            coordinatorMember.Role == "coordinator" && coordinatorMember.DefinitionVersion == edition &&
            coordinatorMember.MainConversationId == main.Submission.ConversationId,
            "fresh C derives the exact new edition from actual accepted Main and reserved ownership");
        var helper = state.Get<AgentProfile>("agent", "legacy")!;
        var newDefault = host.ResolveHelperWorkflow(helper, ProjectId, queuedCoordinator.Submission);
        var custom = host.ResolveHelperWorkflow(programmer, ProjectId, queuedCoordinator.Submission);
        Check(newDefault.DefinitionVersion == edition && custom.DefinitionId == ProgrammingFixtureDefinition.Id &&
            custom.DefinitionVersion == ProgrammingFixtureDefinition.Version &&
            CoordinationWorkflowBinding.Read(helper, ProjectId).DefinitionVersion == ConversationWorkflowModule.DefinitionVersion,
            "only the saved owned new C changes an absent default; explicit custom binding and legacy overload remain exact");
        var explicitOld = CerebralJson.Read<AgentProfile>(CerebralJson.Element(helper));
        explicitOld.PluginSettings[SettingsKey] = CerebralJson.Element(new
        {
            schemaVersion = 1, definitionId = ConversationWorkflowModule.DefinitionId,
            definitionVersion = ConversationWorkflowModule.DefinitionVersion, input = new { projectId = ProjectId }
        });
        Check(host.ResolveHelperWorkflow(explicitOld, ProjectId, queuedCoordinator.Submission).DefinitionVersion ==
            ConversationWorkflowModule.DefinitionVersion, "an explicit old helper binding wins over the fresh new default");

        models.Script.Enqueue(JsonSerializer.Serialize(new
        {
            fixtureDelegateFromSchema = Enumerable.Range(1, 5).Select(index => new
            {
                profileId = index == 5 ? programmer.Id : helper.Id,
                instruction = "Return only this distinct worker's bounded fixture evidence.",
                workerName = "Repair worker " + index, workerLifetime = "persistent"
            }).ToArray()
        }));
        var coordinator = await host.Runtime.RunAsync(coordinatorId);
        Check(coordinator.Status == WorkflowStatus.Waiting && coordinator.WaitingForRunIds.Count == 5 &&
            coordinator.State.GetProperty("taskBudget").GetProperty("origin").GetString() == "coordinator" &&
            GeneratedWith(coordinator, 5), "actual new C uses normal@5 and waits on its five committed child attempts",
            () => RunFailureDiagnostic(coordinator.Id, helper, programmer));
        var workerIds = coordinator.WaitingForRunIds.ToArray();
        var workers = workerIds.Select(id => host.Store.Get(id)).ToArray();
        var members = workers.Select(run => host.OwnedContexts.Owner(run.Submission.ConversationId)!).ToArray();
        Check(workers.Select(run => run.Id).Distinct(StringComparer.Ordinal).Count() == 5 &&
            workers.Select(run => run.Submission.ConversationId).Distinct(StringComparer.Ordinal).Count() == 5 &&
            members.Select(member => member.ContextId).Distinct(StringComparer.Ordinal).Count() == 5 &&
            workers.All(run => run.Submission.ParentRunId == coordinatorId &&
                run.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.coordination" }) &&
            members.All(member => member.MainConversationId == main.Submission.ConversationId),
            "five actual runs and contexts retain exact original C/Main lineage despite repeated helper profile");
        Check(workers.Count(run => run.Submission.DefinitionVersion == edition) == 4 &&
            workers.Single(run => run.Submission.ProfileId == programmer.Id).Submission.DefinitionId == ProgrammingFixtureDefinition.Id,
            "four default workers use new edition and one actual Programming member preserves its configured definition");

        var page = await Read(main.Submission.ConversationId, new { limit = 2 });
        var seen = page.Items.Select(item => item.AgentId).ToHashSet(StringComparer.Ordinal);
        while (page.HasMore)
        {
            page = await Read(main.Submission.ConversationId, new { limit = 2, afterAgentId = page.NextAfterAgentId,
                ownershipRevision = page.OwnershipRevision, snapshotToken = page.SnapshotToken });
            if (!page.Items.All(item => seen.Add(item.AgentId)))
                throw new InvalidOperationException("Structured directory repeated a context.");
        }
        Check(seen.Count == 6 && page.ScopeComplete, "passive paging sees exactly C plus five current same-Main members");
        var detail = await Read(main.Submission.ConversationId, new { agentId = members.Single(member => member.ProfileId == programmer.Id).ContextId });
        Check(detail.Detail is not null && detail.Detail.Entry.AgentId == members.Single(member => member.ProfileId == programmer.Id).ContextId &&
            detail.Detail.Profile?.ProfileId == programmer.Id, "exact custom member detail remains visible without a builtin-version claim");
        Check(!(await OwnerCall("collaboration.workflow.directory",
                new { mainConversationId = main.Submission.ConversationId, request = new { limit = 2 } }, helper.Id)).Success &&
            !(await OwnerCall("collaboration.workflow.directory",
                new { mainConversationId = "foreign-main", request = new { agentId = members[0].ContextId } })).Success,
            "profile impersonation and foreign Main/member scope refuse");

        var message = new WorkflowOwnerMessageRequest("repair-owner-reply", main.Id, main.Revision,
            "Please report progress while the original workers continue.");
        var receipt = host.OwnerMessage(message, null);
        Check(receipt.RunId == main.Id && host.OwnerMessage(message, null) == receipt,
            "owner message accepts once against the actual new Main task/member wait");
        models.Script.Enqueue("""{"action":"reply","text":"The five original worker attempts remain underway."}""");
        var replied = await host.Runtime.RunAsync(main.Id);
        Check(replied.Status == WorkflowStatus.Waiting && replied.WaitingForRunIds.SequenceEqual([coordinatorId]) &&
            replied.OwnerMessages.Single().Outcome == "replied" && workers.All(run => !host.Store.Get(run.Id).IsTerminal) &&
            models.SawOwnerReplyOnlySchema && GeneratedWith(replied, 4),
            "interim reply uses@4 while original Main/C/five-worker wait and unfinished children stay unchanged");
        Check(host.OwnerMessage(message, null) == receipt &&
            host.Store.Get(main.Id).OwnerMessages.Count == 1, "same owner RID returns original after reply settlement");

        foreach (var worker in workers)
        {
            if (worker.Submission.DefinitionId == ConversationWorkflowModule.DefinitionId)
                models.Script.Enqueue("""{"action":"final","text":"Original bounded worker evidence complete."}""");
            var completed = await host.Runtime.RunAsync(worker.Id);
            Check(completed.Status == WorkflowStatus.Completed &&
                (worker.Submission.DefinitionId != ConversationWorkflowModule.DefinitionId ||
                 GeneratedWith(completed, 5) &&
                 completed.State.GetProperty("taskBudget").GetProperty("origin").GetString() == "worker"),
                "one actual original worker completes with its exact saved custom or new@5 binding");
        }
        Check(host.Store.ResumeCompletedDependencies().Any(run => run.Id == coordinatorId),
            "original C resumes only after its five children settle");
        models.Script.Enqueue("""{"action":"final","text":"All five original worker results are complete."}""");
        coordinator = await host.Runtime.RunAsync(coordinatorId);
        Check(coordinator.Status == WorkflowStatus.Completed &&
            host.Store.Get(main.Id).WaitingForRunIds.SequenceEqual([coordinatorId]),
            "C completion preserves the original Main dependency");
        Check(host.Store.ResumeCompletedDependencies().Any(run => run.Id == main.Id), "original Main joins its settled C");
        models.Script.Enqueue("""{"action":"final","text":"The original coordinated work is complete."}""");
        var finalMain = await host.Runtime.RunAsync(main.Id);
        Check(finalMain.Status == WorkflowStatus.Completed && host.OwnerMessage(message, null) == receipt,
            "normal original completion does not invalidate stored owner-message RID readback");

        var preparations = models.Preparations;
        var savedProfile = state.Get<AgentProfile>("agent", "binding-lead")!;
        savedProfile.ModelId = "fixture-provider-unavailable";
        savedProfile.Revision++;
        state.Put("agent", savedProfile.Id, savedProfile);
        var terminalDirectory = await Read(main.Submission.ConversationId, new { limit = 16 });
        Check(terminalDirectory.Items.Count == 6 && terminalDirectory.ScopeComplete &&
            models.Preparations == preparations && tools.Executions == 0 && host.OwnerMessage(message, null) == receipt,
            "terminal directory remains passive with unavailable current model reference and no execution or liveness requirement");
        return checks;
    }
}
