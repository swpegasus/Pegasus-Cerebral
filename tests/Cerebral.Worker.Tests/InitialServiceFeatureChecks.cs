using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Routing;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Activation;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>Actual Planning package, registered Runtime and private SQLite with a controlled
/// backend and SCRIPTED native-owner commitment. No Desktop, native ingress, live provider,
/// network, model, installed-product or end-to-end qualification.</summary>
public static class InitialServiceFeatureChecks
{
    private const string Project = "initial-service-project", Space = "project.initial-service-fixture";
    private const string Provider = "pegasus.planning", ProviderVersion = "0.1.0";

    public static Task<int> RunAsync(string absoluteScratchParent) => RunSessionAsync(absoluteScratchParent, null);

    internal static Task<int> RunChannelHostAsync(InitialServiceFeatureChannelChecks.HostArguments args) =>
        RunSessionAsync(args.SessionRoot, args);

    private static async Task<int> RunSessionAsync(string absoluteScratchParent,
        InitialServiceFeatureChannelChecks.HostArguments? channel)
    {
        if (!Path.IsPathFullyQualified(absoluteScratchParent) || !Directory.Exists(absoluteScratchParent) ||
            (File.GetAttributes(absoluteScratchParent) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Use an existing absolute plain task-owned scratch parent.");
        var root = channel?.SessionRoot ?? Path.Combine(Path.GetFullPath(absoluteScratchParent), "initial-service-feature-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException(message); checks++; }
        var state = new StateStore(channel?.DataDirectory ?? Path.Combine(root, "state"));
        if (channel is not null) _ = ModelExecutionAccounting.For(state, coverageComplete: true, initiallyClosed: true);
        var config = new Configuration(state); var events = new EventHub();
        var settings = config.Get();
        settings.DefaultModelId = "initial-service-model"; settings.DefaultModelWorkerId = "local";
        settings.MaxConcurrentJobs = 1; settings.QueueCapacity = 100;
        settings.CortexNamespaces = [Space]; settings.CortexWriteNamespaces = [Space];
        settings.McpServers = [new() { Id = "cortex", Enabled = true, ViaUserConnector = false,
            CortexNative = new(Path.Combine(root, "never-started.exe"), Path.Combine(root, "never-read.credential"), 0) }];
        config.Save(settings);
        state.Put("navigation", "sidebar", new NavigationState
            { Nodes = [new() { Id = Project, Kind = "project", Title = "Controlled initial service", Path = root }] });
        new ProjectKnowledge(state, config, events).Save(new()
            { ProjectId = Project, CortexServerId = "cortex", ReadNamespaces = [Space], WriteNamespace = Space,
                AutomaticRetrieval = false, AutomaticContinuity = false, RequireKnowledgeApproval = false });
        state.Put("model", "initial-service-model", new ModelRecord
        { Id = "initial-service-model", Name = "Metadata only", Path = Path.Combine(root, "never-loaded.gguf"),
            AutomaticContextSizing = false, ContextTokens = 32768, MaximumContextTokens = 32768, RecommendedContextTokens = 32768 });
        state.Put("agent", "initial-service-lead", new AgentProfile
        { Id = "initial-service-lead", Name = "Controlled service lead", Role = "lead", Revision = 1,
            ModelId = "initial-service-model", FollowsDefaultModel = true, FollowsModelBudgets = false,
            AutomaticCompaction = false, ContextTokens = 32768, ResponseTokens = 1024,
            MaxSteps = 64, MaxSeconds = 600, AllowedRoots = [root],
            AllowedTools = ["mcp.cortex.cortex_task", "mcp.cortex.cortex_read"],
            Capabilities = ["agents.delegate", "agents.collaborate", "feature.invoke", "mcp.cortex", "cortex.write"],
            TaskBudgetPolicy = new(1, 32768, 4096, true) });
        _ = config.Get();
        var assets = Path.Combine(AppContext.BaseDirectory, "PlanningServiceFixture");
        var package = Path.Combine(root, "packages", Provider);
        Directory.CreateDirectory(package);
        foreach (var name in new[] { "Cerebral.PlanningPlugin.Service.dll", ServicePluginRuntime.ManifestFileName })
        {
            var source = Path.Combine(assets, name);
            ScopedFilePolicy.RejectLinks(source);
            File.Copy(source, Path.Combine(package, name));
        }
        using var plugins = new ServicePluginRuntime(Path.Combine(root, "packages"), Path.Combine(root, "plugin-data"),
            events, null, null, WorkerHostFeatureCatalog.CreateImplemented());
        var lifecycle = new ServicePackageLifecycle(Path.Combine(root, "packages"), plugins, events,
            hostBuiltInPackages: [ConversationWorkflowModule.PackageBinding]);
        var engineRoot = Path.Combine(root, "Engines"); EngineHostTests.Pack(engineRoot, "A", true);
        await using var engine = new EngineController(engineRoot, Path.Combine(root, "EngineState"));
        await engine.InitializeAsync();
        var models = new NoModels();
        WorkerWorkflows? host = null; CollaborationService? collaboration = null;
        TaskWorkflowInterfaceChecks.ControlledMcp? transport = null;
        var backendCalls = new List<string>();
        var records = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        (string Title, string Content, string Criteria)? selectedCreateExpected = null;
        var loseNextSelectedCreateReply = false;
        JsonElement Summary(string id, string kind, string coordinator, bool full, string title = "Visible plan",
            string content = "Exact plan body", long revision = 7)
        {
            var definition = new { projectId = Project, planTaskId = "seed-plan", coordinatorTaskId = coordinator,
                kind, acceptanceCriteria = "Explicit controlled acceptance", parentTaskId = (string?)null, order = 0, required = true };
            var flat = JsonSerializer.SerializeToNode(definition, CerebralJson.Options)!.AsObject();
            flat["state"] = "pending";
            var workflow = full ? new JsonObject { ["definition"] = JsonSerializer.SerializeToNode(definition, CerebralJson.Options),
                ["state"] = "pending" } : flat;
            return CerebralJson.Element(new { @namespace = Space, taskId = id, revision, title,
                content = full ? content : null, workflow });
        }
        JsonElement Envelope(object structured) => CerebralJson.Element(new
            { isError = false, content = Array.Empty<object>(), structuredContent = structured });
        transport = new TaskWorkflowInterfaceChecks.ControlledMcp((name, args, token) =>
        {
            token.ThrowIfCancellationRequested();
            var coordinator = transport!.Last!.Context.SessionId;
            if (name == "cortex_read")
            {
                backendCalls.Add("read");
                var id = args.GetProperty("recordId").GetString()!;
                var record = id == "seed-plan" ? Summary(id, "plan", coordinator, true) : records[id];
                Check(record.GetProperty("revision").GetInt64() == args.GetProperty("revision").GetInt64(),
                    "The controlled backend returns only the requested exact revision.");
                return Task.FromResult(Envelope(new { effectiveNamespaces = new[] { Space }, record }));
            }
            var action = args.GetProperty("action").GetString()!;
            backendCalls.Add(action);
            if (action == "list")
                return Task.FromResult(Envelope(new { effectiveNamespaces = new[] { Space },
                    items = new[] { Summary("seed-plan", "plan", coordinator, false),
                        Summary("seed-section", "section", coordinator, false) }, nextCursor = (string?)null }));
            if (action != "create") throw new InvalidOperationException("Only the three released domain operations are controlled here.");
            if (selectedCreateExpected is { } expected)
                Check(!args.TryGetProperty("goalSelection", out _) &&
                    args.GetProperty("title").GetString() == expected.Title &&
                    args.GetProperty("content").GetString() == expected.Content &&
                    args.GetProperty("workflow").GetProperty("acceptanceCriteria").GetString() == expected.Criteria,
                    "Only explicit user plan fields reach native HOST arguments; selected-entry metadata is not a grant or backend argument.");
            var createdId = args.GetProperty("taskId").GetString()!;
            Check(!records.ContainsKey(createdId) && args.GetProperty("workflow").GetProperty("kind").GetString() == "plan",
                "Explicit creation makes one new plan, with host-owned coordinates.");
            var definitionNode = JsonNode.Parse(args.GetProperty("workflow").GetRawText())!.AsObject();
            var summaryNode = JsonNode.Parse(definitionNode.ToJsonString())!.AsObject(); summaryNode["state"] = "pending";
            var created = CerebralJson.Element(new { @namespace = Space, taskId = createdId, revision = 1,
                title = args.GetProperty("title").GetString(), content = args.GetProperty("content").GetString(),
                workflow = new { definition = definitionNode, state = "pending" } });
            records.Add(createdId, created);
            var summary = CerebralJson.Element(new { @namespace = Space, taskId = createdId, revision = 1,
                title = args.GetProperty("title").GetString(), workflow = summaryNode });
            if (loseNextSelectedCreateReply)
            {
                loseNextSelectedCreateReply = false;
                // Controlled backend ambiguity AFTER this dictionary append, never a live Cortex call.
                throw new TaskWorkflowRecoveryException("Controlled selected-plan create reply is unknown; retain the original intent without replay.");
            }
            return Task.FromResult(Envelope(new { effectiveNamespaces = new[] { Space }, disposition = "appended", task = summary }));
        }, Descriptors());
        var effects = new WorkerWorkflowEffects(state, config, models, transport, workflowHost: () => host!,
            workflowSettingsRuntime: plugins, workflowSettingsLifecycle: lifecycle)
            { OwnedCoordinationService = () => collaboration ?? throw new InvalidOperationException("Actual owned service absent.") };
        host = new WorkerWorkflows(state, config, events,
            [new ConversationWorkflowModule(), effects, .. plugins.WorkflowModules],
            [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, []),
                .. plugins.PackageBindings], transport, engine: engine, contextRuntime: plugins,
            packageAdmission: (definition, request, create) => lifecycle.Admit(definition, request, create),
            packageAdmissionWithContributions: (definition, request, additional, create) =>
                lifecycle.Admit(definition, request, additional, create),
            contextPackageProblem: (definition, additional) => lifecycle.AdmissionProblem(definition, additional),
            workflowSettingsLifecycle: lifecycle);
        lifecycle.Attach(host.Store);
        plugins.AttachSourceBoundWorkflows(host);
        await using var unusedModels = new ModelRuntime(state, config.Get, events);
        using var scheduler = new JobScheduler(state, config, new NoExecutor(), unusedModels, events,
            NullLogger<JobScheduler>.Instance, host);
        var tasks = new CollaborationStore(host.Journal); var communication = new ConversationCommunicationStore(host.Journal);
        collaboration = new(tasks, new WorkerCollaborationWorkflowGateway(host, scheduler, tasks),
            new StoreCollaborationCommunicationGate(communication), events, communication);
        try
        {
            if (channel is { Recovery: true })
                return await CanonicalFeatureRecoveryChannelChecks.RunSessionAsync(channel, state, config, events,
                    host, scheduler, unusedModels, collaboration, transport, plugins, modelsCalls: () => models.Calls,
                    backendCalls);
            if (channel is not null)
                return await InitialServiceFeatureChannelChecks.RunSessionAsync(channel, state, config, events,
                    host, scheduler, unusedModels, collaboration, transport, plugins, modelsCalls: () => models.Calls,
                    backendCalls);
            Check(plugins.Status.Count == 1 && plugins.Status.Single().Loaded,
                "The actual Planning service DLL and its own required-host manifest load through the production loader.");
            Check(!ServicePluginRuntime.ReferencesContinuationSdkSurface(typeof(InitialServiceFeatureChecks).Assembly.Location) &&
                ServicePluginRuntime.ReferencesContinuationSdkSurface(Path.Combine(package, "Cerebral.PlanningPlugin.Service.dll")),
                "Phase TypeRefs remain in the real provider asset; Worker.Tests metadata classification is unchanged.");
            var profile = state.Get<AgentProfile>("agent", "initial-service-lead")!;
            var outsideCalls = 0;
            void Probe() => state.WithTransactionFreeGate(() => { outsideCalls++; return true; });
            var caller = new OwnerCaller("initial-service-main", profile.Revision, Probe);
            PluginFeatureProposalV1 Proposal(string op, JsonElement args)
            {
                // Hash the ACTUAL registered descriptor. No provider type, copied schema or fabricated availability.
                var descriptor = host.Registry.GetCommand(Provider + ":" + op, 1).Descriptor;
                var operation = new PluginFeatureOperationV1(op, "pegasus.planning." + op, 1,
                    PluginFeatureContractV1.ComputeSchemaSha256(descriptor.InputSchema),
                    PluginFeatureContractV1.ComputeSchemaSha256(descriptor.OutputSchema));
                return PluginFeatureContractV1.CreateProposal("initial-service-" + op,
                    new(caller.Identity.ChatGeneration, caller.Identity.ConversationId),
                    new("planning", "service", Provider, ProviderVersion, null, null, false, operation), args);
            }
            PluginFeatureIntentLookupV1 Lookup(PluginFeatureProposalV1 p) => new(1, p.IntentKey, p.ProposalSha256, p.ExpectedChat);
            Task<PluginFeatureReceiptV1> Inspect(PluginFeatureProposalV1 p) =>
                host.PluginFeatures.InspectIntentAsync(caller, Lookup(p), default);
            var browse = Proposal("browse-plans", CerebralJson.Element(new { limit = 8 }));
            caller.Commit(browse);
            var preclassified = await host.PluginFeatures.ProposeAsync(caller, browse, default);
            Check(preclassified.Status == "unadmitted" && preclassified.Code == "initial-owner-preparation-required" &&
                preclassified.Admission is null && preclassified.OriginalOutcome is null && preclassified.Output is null &&
                preclassified.IntentKey == browse.IntentKey && preclassified.ProposalSha256 == browse.ProposalSha256 &&
                caller.Dispatches == 0 && backendCalls.Count == 0,
                "Positive pre-path classification has no accepted receipt, provider boundary or backend invocation.");
            var firstId = PluginFeatureInitialOperationIdentity.MainRunId(browse);
            _ = new ConversationPathGrants(state, host, events).Save(caller.Identity.ConversationId, 0,
                [new(root, "read")], new(firstId, profile.Id, profile.Revision, Project, null));
            caller.SelectionCurrent = true;
            var roots = new List<string>(); string? coordinatorConversation = null;
            async Task<(WorkflowRun Main, WorkflowRun Child, PluginFeatureReceiptV1 Accepted)> Handoff(PluginFeatureProposalV1 proposal)
            {
                caller.Commit(proposal);
                var accepted = await host.PluginFeatures.ProposeAsync(caller, proposal, default);
                Check(accepted.Status == "queued-for-dispatch" && accepted.Admission is { } admission &&
                    admission.RunId == PluginFeatureInitialOperationIdentity.MainRunId(proposal) &&
                    admission.RunId != roots.LastOrDefault(), "Each original operation receives its own actual Main ROOT.");
                roots.Add(accepted.Admission!.RunId);
                var main = host.Publish(await host.Runtime.RunAsync(accepted.Admission.RunId, default));
                Check(main.Status == WorkflowStatus.Waiting && main.WaitingForRunIds.Count == 1,
                    "The built-in Main genuinely waits for its admitted owned Coordinator.");
                var child = host.Store.Get(main.WaitingForRunIds.Single());
                var context = ConversationInitialServiceOperation.ReadContext(child.Submission);
                Check(context.Mode == "coordinator" && context.Link is { } link && link.TargetRunId == child.Id &&
                    link.AttemptId == child.Id && tasks.Get(link.TaskId) is { } task &&
                    task.SourceRunId == main.Id && task.AttemptId == child.Id &&
                    child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.collaboration" } &&
                    child.Effect?.CommandId == Provider + ":" + proposal.Requirement.Operation.Id,
                    "The existing atomic task/attempt attachment selects the real provider-own command on actual C.");
                if (coordinatorConversation is null) coordinatorConversation = child.Submission.ConversationId;
                else Check(coordinatorConversation == child.Submission.ConversationId,
                    "Accepted-idle actions reuse the actual persistent Coordinator context, with new attempts.");
                Check(child.Id != main.Id && child.Submission.InitialHostOperation!.EffectId !=
                    main.Submission.InitialHostOperation!.EffectId, "External ROOT and C provider E0 receipts remain distinct.");
                return (main, child, accepted);
            }
            async Task<PluginFeatureReceiptV1> Finish(PluginFeatureProposalV1 proposal, WorkflowRun main, WorkflowRun child,
                WorkflowEffectState expectedOutcome = WorkflowEffectState.Succeeded)
            {
                var expectedStatus = expectedOutcome switch
                {
                    WorkflowEffectState.Succeeded => "succeeded",
                    WorkflowEffectState.Failed => "failed",
                    WorkflowEffectState.Cancelled => "cancelled",
                    _ => throw new ArgumentException("Only a confirmed terminal fixture outcome may settle here.")
                };
                var expectedRunStatus = expectedOutcome == WorkflowEffectState.Succeeded ? WorkflowStatus.Completed : WorkflowStatus.Failed;
                if (!child.IsTerminal) child = host.Publish(await host.Runtime.RunAsync(child.Id, default));
                Check(expectedOutcome == WorkflowEffectState.Cancelled
                        ? child.IsTerminal && (child.Status is WorkflowStatus.Failed or WorkflowStatus.Cancelled)
                        : child.Status == expectedRunStatus,
                    "The actual registered Planning composite reaches its expected confirmed outcome without inference.");
                var resumed = host.Store.ResumeCompletedDependencies().Select(host.Publish).ToArray();
                Check(resumed.Any(run => run.Id == main.Id),
                    "Only the genuine settled C dependency releases Main.");
                main = host.Publish(await host.Runtime.RunAsync(main.Id, default));
                Check(main.Status == expectedRunStatus, "The original Main ROOT settles its owned handoff without upgrading an unsuccessful C result.");
                var original = await Inspect(proposal);
                Check(original.Status == expectedStatus && original.OriginalOutcome == expectedStatus &&
                    (expectedOutcome != WorkflowEffectState.Succeeded || original.Output is not null) &&
                    original.Admission?.RunId == main.Id && original.Admission.EffectId ==
                        main.Submission.InitialHostOperation!.EffectId,
                    "The public projection keeps the external ROOT admission and original provider E0 result.");
                Check(caller.LastDispatch == (original.Admission!.RequestId, main.Id, original.Admission.EffectId) &&
                    caller.Dispatches == roots.Count, "Each actual provider Start ACKs its own external ROOT exactly once.");
                var before = backendCalls.Count; var acks = caller.Dispatches;
                var repeat = await host.PluginFeatures.ProposeAsync(caller, proposal, default);
                Check(repeat.Admission == original.Admission && repeat.Status == original.Status &&
                    backendCalls.Count == before && caller.Dispatches == acks,
                    "Repeated original observation returns stored identity without provider replay or another Start ACK.");
                return original;
            }
            var first = await Handoff(browse);
            var browsed = await Finish(browse, first.Main, first.Child);
            Check(browsed.Output!.Data.GetProperty("result").GetProperty("items").GetArrayLength() == 1 &&
                browsed.Output.Data.GetProperty("childObservation").GetProperty("originalOutcome").GetString() == "succeeded",
                "Actual Planning filters the visible native page to plans and retains the original child lineage.");
            var originalChild = host.Store.Get(first.Child.Id);
            var providerEntry = originalChild.HostCommands!.Single(e => e.EffectId == originalChild.Submission.InitialHostOperation!.EffectId);
            var innerEntry = originalChild.HostCommands!.Single(e => e.DependentSource is not null);
            var nativeInner = host.Store.GetEffectResult(originalChild.Id, innerEntry.EffectId);
            Check(providerEntry.EffectId != innerEntry.EffectId && nativeInner?.Data is { } innerData &&
                innerData.GetProperty("items").GetArrayLength() == 2 &&
                !JsonElement.DeepEquals(nativeInner.Data.Value, browsed.Output.Data),
                "Original E0 output never borrows or rewrites the successful inner HOST E1 native result.");

            var read = Proposal("read-plan", CerebralJson.Element(new { task = new
                { @namespace = Space, recordType = "task", recordId = "seed-plan", revision = 7 } }));
            var second = await Handoff(read); var readBack = await Finish(read, second.Main, second.Child);
            Check(readBack.Output!.Data.GetProperty("result").GetProperty("exactRevisionLoaded").GetBoolean() &&
                readBack.Output.Data.GetProperty("result").GetProperty("item").GetProperty("content").GetString() == "Exact plan body",
                "An accepted-idle action reads its exact selected revision in the same chat.");
            var create = Proposal("create-plan", CerebralJson.Element(new
                { title = "Explicit new plan", content = "User supplied plan body", acceptanceCriteria = "User supplied acceptance" }));
            var third = await Handoff(create); var createdResult = await Finish(create, third.Main, third.Child);
            Check(createdResult.Output!.Data.GetProperty("result").GetProperty("state").GetString() == "pending" &&
                !createdResult.Output.Data.GetProperty("result").GetProperty("accepted").GetBoolean() && records.Count == 1,
                "Explicit accepted-idle creation makes one pending plan, without claiming acceptance or workflow execution.");
            Check(roots.Distinct(StringComparer.Ordinal).Count() == 3 && roots[0] == firstId &&
                ConversationPathAuthority.Read(host.Store.Get(roots[2]).Submission.SettingsSnapshot.GetProperty("conversationPaths"))
                    .Initial?.FirstRequestId == firstId,
                "Same-chat later roots preserve the original FirstRunId and bound path context.");

            // One sequential data control at the actual durable Prepared safe point. The
            // observer delegates admission/cleanup unchanged, then calls the scripted owner's
            // real original SDK control API; it never seeds state or enters another executor.
            var cancel = Proposal("browse-plans", CerebralJson.Element(new { limit = 4 }));
            cancel = PluginFeatureContractV1.CreateProposal("initial-service-cancel", cancel.ExpectedChat,
                cancel.Requirement, cancel.Arguments);
            var cancelling = await Handoff(cancel);
            var beforeCancellation = backendCalls.Count;
            PluginFeatureReceiptV1? cancelReceipt = null; string? leafRequest = null, leafEffect = null;
            using (ObservePreparedAdmission(host.Runtime, () =>
            {
                var current = host.Store.Get(cancelling.Child.Id);
                var snapshot = CerebralJson.Element(current);
                if (!snapshot.TryGetProperty("pendingContinuationTarget", out var pending)) return;
                leafRequest = pending.GetProperty("requestId").GetString();
                leafEffect = pending.GetProperty("effectId").GetString();
                Check(current.Effect is { State: WorkflowEffectState.Prepared } && current.Effect.Id == leafEffect,
                    "Cancellation is requested after real nested admission and before its provider dispatch.");
                cancelReceipt = host.PluginFeatures.RequestCancellationAsync(caller, Lookup(cancel), default).GetAwaiter().GetResult();
            }))
            {
                _ = host.Publish(await host.Runtime.RunAsync(cancelling.Child.Id, default));
            }
            var cancelledChild = host.Store.Get(cancelling.Child.Id); var cancelledMain = host.Store.Get(cancelling.Main.Id);
            Check(cancelReceipt is not null && cancelReceipt.Admission == cancelling.Accepted.Admission &&
                cancelReceipt.Status is "cancellation-requested" or "cancelled" &&
                cancelledMain.HostCommands!.Single(e => e.RequestId == cancelledMain.Submission.InitialHostOperation!.HostRequestId &&
                    e.EffectId == cancelledMain.Submission.InitialHostOperation.EffectId).CancellationRequested && !cancelledMain.CancelRequested &&
                cancelledChild.HostCommands!.Single(e => e.RequestId == cancelledChild.Submission.InitialHostOperation!.HostRequestId &&
                    e.EffectId == cancelledChild.Submission.InitialHostOperation.EffectId).CancellationRequested && !cancelledChild.CancelRequested,
                "Original ROOT scoped control atomically reaches C E0 without global Main/C cancellation.");
            var refused = cancelledChild.HostCommands!.Single(e => e.RequestId == leafRequest && e.EffectId == leafEffect);
            Check(refused.Outcome == WorkflowEffectState.RejectedBeforeDispatch &&
                host.Store.GetEffectResult(cancelledChild.Id, leafEffect!)?.State == WorkflowEffectState.RejectedBeforeDispatch &&
                backendCalls.Count == beforeCancellation, "Only the exact Prepared inner leaf is refused; no backend call was made.");
            Check(caller.Dispatches == 4 && cancelledChild.IsTerminal &&
                cancelledChild.HostCommands!.Single(e => e.EffectId == cancelledChild.Submission.InitialHostOperation!.EffectId)
                    .EffectId != refused.EffectId, "The original provider E0 settles separately, without Start replay.");
            Check(models.Calls == 0 && outsideCalls > 0 && transport.Calls == 3 && transport.MutationDispatchCalls == 1,
                "This focused fixture runs only browse/read/create through its controlled backend; no model is prepared.");

            // Preserve the baseline counters above. New checks use the same registered
            // provider/executor, actual SQLite and scripted owner, not GoalCard/native input.
            var cancelledProvider = host.Store.GetEffectResult(cancelledChild.Id,
                cancelledChild.Submission.InitialHostOperation!.EffectId) ?? throw new InvalidDataException("The original cancelled provider outcome is missing.");
            Check(cancelledProvider.State is WorkflowEffectState.Failed or WorkflowEffectState.Cancelled,
                "The already-tested precise cancellation retained a confirmed unsuccessful E0, not Unknown or success.");
            _ = await Finish(cancel, cancelling.Main, cancelledChild, cancelledProvider.State);
            var goalText = "Fixture-only original goal reference: " + new string('g', 4200);
            var goalTurn = await host.SubmitAsync(new SubmitWorkflowRequest("initial-service-goal-original",
                caller.Identity.ConversationId, profile.Id, first.Main.Submission.DefinitionId,
                first.Main.Submission.DefinitionVersion, goalText, null, WorkflowContract.EmptyObject), null, default);
            _ = host.Store.Steer(new("initial-service-goal-correction", goalTurn.Id,
                "Keep every plan explicitly user-authored."));
            _ = host.Store.Cancel(goalTurn.Id); // No model run is requested for this accepted fixture turn.
            var goal = host.Store.ReadConversationGoal(ConversationWorkflowModule.DefinitionId, caller.Identity.ConversationId);
            Check(goalTurn.Submission.ConversationId == caller.Identity.ConversationId &&
                goalTurn.Submission.ProfileId == profile.Id &&
                goalTurn.Submission.ProjectId == first.Main.Submission.ProjectId && goalTurn.Submission.ProjectId == Project &&
                goal.ConversationId == caller.Identity.ConversationId && goal.Original.RunId == goalTurn.Id &&
                goal.Original.Sequence > 0 && goal.Revision >= goal.Original.Sequence &&
                goal.Original.Text == goalText[..4096] && goal.Original.Truncated &&
                host.Store.Get(goalTurn.Id).Submission.UserText == goalText && host.Store.Get(goalTurn.Id).IsTerminal,
                "The selected original is the actual accepted fixture Main journal entry, with full stored text and an honest bounded excerpt.");
            var correction = goal.LaterInstructions.Single();
            Check(correction.RunId == goalTurn.Id && correction.EventId != goal.Original.EventId && correction.Steering &&
                correction.Sequence > goal.Original.Sequence && !correction.Truncated && goal.Revision >= correction.Sequence,
                "An attributed correction stays a distinct real journal entry, not a synthesized replacement goal.");
            JsonElement Selection(ConversationGoalEntry entry) => CerebralJson.Element(new
            {
                schemaVersion = 1, conversationId = goal.ConversationId, eventId = entry.EventId, runId = entry.RunId,
                sequence = entry.Sequence, journalRevision = goal.Revision, visibleText = entry.Text, truncated = entry.Truncated
            });
            PluginFeatureProposalV1 SelectedProposal(string intent, JsonElement selection)
            {
                var actual = Proposal("create-plan", CerebralJson.Element(new
                {
                    title = "Explicit selected plan", content = "Separate user-authored plan content",
                    acceptanceCriteria = "Explicit selected acceptance", goalSelection = selection
                }));
                return PluginFeatureContractV1.CreateProposal(intent, actual.ExpectedChat, actual.Requirement, actual.Arguments);
            }
            var originalSelection = Selection(goal.Original);
            var correctionSelection = Selection(correction);
            selectedCreateExpected = ("Explicit selected plan", "Separate user-authored plan content", "Explicit selected acceptance");
            var selectedCreateBefore = records.Count; var selectedMutationsBefore = transport.MutationDispatchCalls;
            foreach (var selected in new[] { (Name: "original", Data: originalSelection), (Name: "correction", Data: correctionSelection) })
            {
                var selectedProposal = SelectedProposal("initial-service-goal-" + selected.Name, selected.Data);
                var selectedFlow = await Handoff(selectedProposal);
                var e0 = host.Store.Get(selectedFlow.Child.Id).Effect!;
                var frozen = ConversationInitialServiceOperation.ReadContext(selectedFlow.Child.Submission);
                Check(e0.CommandId == Provider + ":create-plan" && e0.CommandVersion == 1 &&
                    JsonElement.DeepEquals(e0.Arguments.GetProperty("goalSelection"), selected.Data) &&
                    JsonElement.DeepEquals(frozen.Proposal.Arguments.GetProperty("goalSelection"), selected.Data) &&
                    frozen.Proposal.ProposalSha256 == selectedProposal.ProposalSha256,
                    "Actual registered C E0 and its immutable original proposal retain every selected-entry coordinate/value.");
                var selectedResult = await Finish(selectedProposal, selectedFlow.Main, selectedFlow.Child);
                var persistedE0 = new WorkflowStore(host.Journal).GetEffectResult(selectedFlow.Child.Id, e0.Id);
                Check(selectedResult.Output is { } output && JsonElement.DeepEquals(output.Data.GetProperty("goalSelection"), selected.Data) &&
                    persistedE0 is { State: WorkflowEffectState.Succeeded, Data: { } persisted } &&
                    JsonElement.DeepEquals(persisted.GetProperty("goalSelection"), selected.Data),
                    "The domain result, external original receipt and a fresh SQLite reader preserve the same entry; this is not cold-Worker recovery.");
                var inspected = await Inspect(selectedProposal);
                Check(inspected.Admission == selectedResult.Admission && inspected.IntentKey == selectedProposal.IntentKey &&
                    inspected.ProposalSha256 == selectedProposal.ProposalSha256 &&
                    JsonElement.DeepEquals(inspected.Output!.Data.GetProperty("goalSelection"), selected.Data),
                    "Original inspection keeps admission, digest and selected reference, without resolving a newer goal.");
            }
            Check(records.Count == selectedCreateBefore + 2 && transport.MutationDispatchCalls == selectedMutationsBefore + 2 && models.Calls == 0,
                "Each explicit original/correction create adds exactly one controlled plan; the excerpt never supplies plan fields or model work.");

            // These are schema-valid but domain-invalid. E0 may already have dispatched;
            // it fails before yielding HOST E1, and that actual admission remains evidence.
            foreach (var badKind in new[] { "wrong-main", "revision-before-sequence" })
            {
                var selected = JsonNode.Parse(originalSelection.GetRawText())!.AsObject();
                if (badKind == "wrong-main") selected["conversationId"] = coordinatorConversation!;
                else selected["journalRevision"] = goal.Original.Sequence - 1;
                var invalid = SelectedProposal("initial-service-goal-" + badKind, CerebralJson.Element(selected));
                var callsBefore = transport.Calls; var mutationsBefore = transport.MutationDispatchCalls; var recordsBefore = records.Count;
                var rejectedFlow = await Handoff(invalid);
                var refusal = await Finish(invalid, rejectedFlow.Main, rejectedFlow.Child, WorkflowEffectState.Failed);
                Check(refusal.Admission == rejectedFlow.Accepted.Admission && refusal.OriginalOutcome == "failed" &&
                    host.Store.Get(rejectedFlow.Child.Id).HostCommands!.All(entry => entry.DependentSource is null) &&
                    transport.Calls == callsBefore && transport.MutationDispatchCalls == mutationsBefore && records.Count == recordsBefore,
                    "Wrong Main/revision ordering retains the real failed outer E0, with no inner HOST or backend create.");
            }

            // LAST: a controlled append followed by an unknown reply. Keep the original
            // journal state; do not manufacture completion/cancellation or a second create.
            var unknownProposal = SelectedProposal("initial-service-goal-unknown-create", originalSelection);
            var unknownFlow = await Handoff(unknownProposal);
            var unknownContext = ConversationInitialServiceOperation.ReadContext(unknownFlow.Child.Submission);
            var unknownBefore = records.Count; var unknownMutationsBefore = transport.MutationDispatchCalls;
            loseNextSelectedCreateReply = true;
            var unknownChild = host.Publish(await host.Runtime.RunAsync(unknownFlow.Child.Id, default));
            Check(unknownChild.Status == WorkflowStatus.Waiting && unknownChild.Effect is { State: WorkflowEffectState.Unknown } &&
                records.Count == unknownBefore + 1 && transport.MutationDispatchCalls == unknownMutationsBefore + 1,
                "The actual original inner effect is Unknown after one controlled append; no usable create result is fabricated.");
            var unknownLeaf = unknownChild.Effect!.Id;
            var unknownReceipt = await Inspect(unknownProposal);
            PluginFeatureContractV1.Validate(unknownReceipt);
            Check(unknownReceipt.Status == "dispatched" && unknownReceipt.Output is null &&
                unknownReceipt.OriginalOutcome is null && unknownReceipt.Admission == unknownFlow.Accepted.Admission &&
                unknownReceipt.IntentKey == unknownProposal.IntentKey && unknownReceipt.ProposalSha256 == unknownProposal.ProposalSha256,
                "External original inspection preserves the same unresolved admission/digest and never promotes an inner append to success.");
            var callsAfterUnknown = transport.Calls; var mutationsAfterUnknown = transport.MutationDispatchCalls;
            var recordsAfterUnknown = records.Count; var acknowledgmentsAfterUnknown = caller.Dispatches; var rootsAfterUnknown = roots.Count;
            var hostEntriesAfterUnknown = host.Store.Get(unknownChild.Id).HostCommands!.Count;
            _ = await Inspect(unknownProposal);
            _ = host.Publish(await host.Runtime.RunAsync(unknownChild.Id, default));
            var stillUnknown = await Inspect(unknownProposal);
            var retainedContext = ConversationInitialServiceOperation.ReadContext(host.Store.Get(unknownChild.Id).Submission);
            Check(stillUnknown.Admission == unknownReceipt.Admission && stillUnknown.IntentKey == unknownProposal.IntentKey &&
                stillUnknown.ProposalSha256 == unknownProposal.ProposalSha256 && stillUnknown.Output is null &&
                host.Store.GetEffectResult(unknownChild.Id, unknownLeaf)?.State == WorkflowEffectState.Unknown &&
                retainedContext.Proposal.ProposalSha256 == unknownContext.Proposal.ProposalSha256 &&
                JsonElement.DeepEquals(retainedContext.Arguments.GetProperty("goalSelection"), originalSelection) &&
                host.Store.Get(unknownChild.Id).HostCommands!.Count == hostEntriesAfterUnknown &&
                transport.Calls == callsAfterUnknown && transport.MutationDispatchCalls == mutationsAfterUnknown &&
                records.Count == recordsAfterUnknown && caller.Dispatches == acknowledgmentsAfterUnknown && roots.Count == rootsAfterUnknown &&
                !host.Store.Get(unknownFlow.Main.Id).IsTerminal && models.Calls == 0,
                "Inspect and normal continuation preserve selected provenance and Unknown without a new create, ACK, admission or forced settlement.");
            // The callback has returned and no real provider/model/native work exists here.
            // The fixture's task-owned SQLite remains retained, including its Unknown entry.
            return checks;
        }
        catch
        {
            Console.Error.WriteLine("Initial SERVICE fixture retained its task-owned scratch after failure.");
            throw;
        }
    }

    private static IDisposable ObservePreparedAdmission(object runtime, Action afterPrepared)
    {
        var property = runtime.GetType().GetProperty("CommandContinuationHost") ??
            throw new MissingMemberException("The actual Runtime continuation host property is absent.");
        var prior = property.GetValue(runtime) ?? throw new InvalidOperationException("The actual continuation host is absent.");
        var proxy = DispatchProxy.Create(property.PropertyType, typeof(PreparedBoundary));
        ((PreparedBoundary)proxy).Inner = prior; ((PreparedBoundary)proxy).AfterPrepared = afterPrepared;
        property.SetValue(runtime, proxy);
        return new Restore(() => property.SetValue(runtime, prior));
    }
    public class PreparedBoundary : DispatchProxy
    {
        internal object Inner = null!;
        internal Action? AfterPrepared;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object? result;
            try { result = method!.Invoke(Inner, args); }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
            if (method!.Name == "FinishAdmission") Interlocked.Exchange(ref AfterPrepared, null)?.Invoke();
            return result;
        }
    }
    private sealed class Restore(Action restore) : IDisposable
    {
        private Action? action = restore;
        public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
    }

    private static ToolDescriptor[] Descriptors()
    {
        JsonElement Fields(params string[] names) => CerebralJson.Element(new
            { type = "object", properties = names.ToDictionary(name => name, _ => new { type = "string" }) });
        var properties = new Dictionary<string, object>
        {
            ["action"] = new { type = "string", @enum = new[] { "create", "configureWorkflow", "claim", "claimNext", "submit", "reviewAccept",
                "reviewChanges", "recover", "reopen", "authorizeIndependent", "move", "dependencyAdd", "dependencyRemove", "list" } },
            ["workflow"] = Fields("projectId", "planTaskId", "coordinatorTaskId", "kind", "acceptanceCriteria"),
            ["submission"] = Fields("fullTask", "attemptId", "evidence"), ["review"] = Fields("submission", "attemptId", "verifiedEvidenceIds"),
            ["selection"] = CerebralJson.Element(new { type = "object", properties = new { projectId = new { type = "string" },
                plan = Fields("namespace", "recordType", "recordId", "revision") } }),
            ["limit"] = new { type = "integer", minimum = 1, maximum = 8 }, ["maxUtf8Bytes"] = new { type = "integer", minimum = 256, maximum = 131072 }
        };
        foreach (var name in new[] { "namespace", "taskId", "expectedRevision", "idempotencyKey", "participantTaskId", "attemptId",
                     "beforeTaskId", "afterSiblingTaskId", "dependencyId" }) properties[name] = new { type = "string" };
        var raw = new[] { new ToolDescriptor("mcp.cortex.cortex_task", "Controlled task descriptor", CerebralJson.Element(new
                { type = "object", properties }), "mcp.cortex"),
            new ToolDescriptor("mcp.cortex.cortex_read", "Controlled exact-read descriptor", Fields("namespace", "recordType", "recordId", "revision"), "mcp.cortex") };
        var normalize = typeof(ToolDispatcher).GetMethod("CortexDescriptor", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(ToolDescriptor)], null) ?? throw new MissingMethodException("The actual host Cortex descriptor transform changed.");
        return raw.Select(descriptor => (ToolDescriptor)normalize.Invoke(null, [descriptor])!).ToArray();
    }


    private sealed class OwnerCaller(string conversation, int profileRevision, Action externalProbe) : IWorkerPlanningFeatureCaller
    {
        public WorkerPluginFeatureCallerIdentity Identity { get; } = new("desktop", "controlled.initial-consumer", "1.0.0",
            "fixture-load", "fixture-origin:" + conversation, conversation, "fixture-chat", "fixture-owner");
        public CancellationToken Lifetime => CancellationToken.None;
        public bool IsCurrent => true;
        public bool SelectionCurrent;
        public bool IsOwnerChatSelectionCurrent => SelectionCurrent;
        public int SelectionReads, Dispatches, StoredReads;
        public string? LastDispatchRun;
        private PluginFeatureProposalV1? committed;
        public void Commit(PluginFeatureProposalV1 proposal) => committed = proposal;
        public void RequireCurrent() => externalProbe();
        public void RequireProposal(string key, string sha)
        { RequireCurrent(); if (committed?.IntentKey != key || committed.ProposalSha256 != sha) throw new UnauthorizedAccessException("No matching controlled host commitment."); }
        public WorkerPluginFeatureOwnerChatSelection RequireOwnerChatSelection(string key, string sha)
        { SelectionReads++; RequireProposal(key, sha); if (!SelectionCurrent) throw new UnauthorizedAccessException(); return new("initial-service-lead", profileRevision, Project, 1); }
        public void AcknowledgeStoredIntent() => StoredReads++;
        public void AcknowledgeProviderDispatch(string requestId, string runId, string effectId)
        { RequireCurrent(); Dispatches++; LastDispatchRun = runId; LastDispatch = (requestId, runId, effectId); }
        public (string RequestId, string RunId, string EffectId)? LastDispatch;
    }

    private sealed class NoModels : IModelRuntimeAdapter
    {
        public int Calls;
        public ModelAdapterDescriptor Descriptor { get; } = new("continuation.no-model", "1.0.0", ["text"]);
        public Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token)
        { Calls++; throw new InvalidOperationException("The fixture must not prepare a model."); }
    }
    private sealed class NoExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("No legacy executor is admitted.");
    }
}
