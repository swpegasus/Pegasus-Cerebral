using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Routing;
using Cerebral.Contracts.Workflows;
using Cerebral.Client;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>Owned Worker/Conversation/Engine/private SQLite. The default mode uses controlled
/// Cortex and a scripted human reply; the closed native mode requires an admitted isolated endpoint.
/// Neither entry establishes installed-product, actual UI, scheduler or inference acceptance.</summary>
public static class InitialPlanningOperationChecks
{
    private const string Project = "initial-operation-project", Space = "project.initial-operation-fixture";

    public static Task<int> RunAsync(string absoluteScratchParent) => RunSessionAsync(absoluteScratchParent, null, default);

    internal static async Task<int> RunNativeAsync(string absoluteScratchParent, string absoluteEndpointJson)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The native fixture requires the signed-in Windows owner.");
        var apphost = Path.Combine(AppContext.BaseDirectory, "Cerebral.Worker.Tests.exe");
        var assembly = Path.Combine(AppContext.BaseDirectory, "Cerebral.Worker.Tests.dll");
        ScopedFilePolicy.RejectLinks(apphost); ScopedFilePolicy.RejectLinks(assembly);
        if (Environment.ProcessPath is not { } process || !Path.IsPathFullyQualified(process) ||
            !Path.GetFullPath(process).Equals(Path.GetFullPath(apphost), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(typeof(InitialPlanningOperationChecks).Assembly.Location).Equals(
                Path.GetFullPath(assembly), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run the exact Worker.Tests apphost enrolled by the isolated provider; no dotnet DLL fallback.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        // Admission owns the metadata-only key lease. All inner clients are disposed before it.
        await using var admission = await NativeContinuityInteropProbe.AdmitDescriptorAsync(absoluteEndpointJson, deadline.Token);
        return await RunSessionAsync(absoluteScratchParent, admission, deadline.Token);
    }

    private static async Task<int> RunSessionAsync(string absoluteScratchParent,
        NativeContinuityInteropProbe.Admission? native, CancellationToken token)
    {
        var Space = native is null ? InitialPlanningOperationChecks.Space : "project.cerebral-interop";
        if (!Path.IsPathFullyQualified(absoluteScratchParent) || !Directory.Exists(absoluteScratchParent) ||
            (File.GetAttributes(absoluteScratchParent) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Use an existing absolute plain task-owned scratch parent.");
        var parent = Path.GetFullPath(absoluteScratchParent);
        var root = Path.Combine(parent, "initial-task-operation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); checks++; }
        void Refuse(Action action, string message)
        {
            try { action(); }
            catch (Exception error) when (error is ArgumentException or JsonException or InvalidOperationException or IOException or InvalidDataException)
            { checks++; return; }
            throw new InvalidOperationException(message);
        }
        var state = new StateStore(Path.Combine(root, "state"));
        var config = new Configuration(state); var events = new EventHub();
        var settings = config.Get(); settings.DefaultModelId = "initial-model"; settings.DefaultModelWorkerId = "local";
        settings.QueueCapacity = 100; settings.CortexNamespaces = [Space]; settings.CortexWriteNamespaces = [Space];
        settings.McpServers = native?.Host.McpServers ?? [new() { Id = "cortex", Enabled = true, ViaUserConnector = false,
            CortexNative = new(Path.Combine(root, "never-started.exe"), Path.Combine(root, "never-read.credential"), 0) }];
        config.Save(settings);
        var controlledServer = config.Get().McpServers.Single(server => server.Id == "cortex");
        Check(controlledServer is { Enabled: true, ViaUserConnector: false, CortexNative: { Relay: null } },
            "The actual saved fixture configuration selects direct native mode, without a user connector or relay.");
        state.Put("navigation", "sidebar", new NavigationState
            { Nodes = [new() { Id = Project, Kind = "project", Title = "Controlled initial operation", Path = root }] });
        new ProjectKnowledge(state, config, events).Save(new()
            { ProjectId = Project, CortexServerId = "cortex", ReadNamespaces = [Space], WriteNamespace = Space,
                AutomaticRetrieval = false, AutomaticContinuity = false, RequireKnowledgeApproval = false });
        state.Put("model", "initial-model", new ModelRecord { Id = "initial-model", Name = "Scripted metadata only",
            Path = Path.Combine(root, "never-loaded.gguf"), AutomaticContextSizing = false,
            ContextTokens = 32768, MaximumContextTokens = 32768, RecommendedContextTokens = 32768 });
        state.Put("agent", "initial-lead", new AgentProfile { Id = "initial-lead", Name = "Controlled initial lead",
            Role = "lead", Revision = 1, ModelId = "initial-model", FollowsDefaultModel = true,
            FollowsModelBudgets = false, AutomaticCompaction = false, ContextTokens = 32768, ResponseTokens = 1024,
            MaxSteps = 12, MaxSeconds = 600, AllowedRoots = [root],
            AllowedTools = ["mcp.cortex.cortex_task", "mcp.cortex.cortex_read"],
            Capabilities = ["agents.delegate", "agents.collaborate", "mcp.cortex", "cortex.write"],
            TaskBudgetPolicy = new(1, 32768, 4096, true) });
        _ = config.Get(); // Complete existing default-model normalization before capturing a revision.
        var models = new HumanReplyModels();
        var unknownNext = false;
        var descriptors = native is null ? ControlledDescriptors() : [];
        var controlled = native is null ? new TaskWorkflowInterfaceChecks.ControlledMcp((name, arguments, callToken) =>
        {
            callToken.ThrowIfCancellationRequested();
            if (name != "cortex_task" || arguments.GetProperty("action").GetString() != "list")
                throw new InvalidOperationException("This controlled transport permits only an empty task list.");
            if (unknownNext)
            {
                unknownNext = false;
                throw new TaskWorkflowRecoveryException("Controlled initial native invocation uncertainty; do not replay.");
            }
            return Task.FromResult(CerebralJson.Element(new { isError = false,
                content = new[] { new { type = "text", text = "Controlled empty task list." } },
                structuredContent = new { effectiveNamespaces = new[] { Space }, items = Array.Empty<object>(), nextCursor = (string?)null } }));
        }, descriptors) : null;
        await using var nativeTools = native is null ? null : new ToolDispatcher(config.Get,
            stateDirectory: Path.Combine(root, "native-client"));
        var transport = new ObservedInitialTools((IToolDispatcher?)nativeTools ?? controlled!);
        WorkerWorkflows? host = null; CollaborationService? collaboration = null;
        var effects = new WorkerWorkflowEffects(state, config, models, transport, workflowHost: () => host!)
            { OwnedCoordinationService = () => collaboration ?? throw new InvalidOperationException("The actual owned gateway is absent.") };
        host = new WorkerWorkflows(state, config, events, [new ConversationWorkflowModule(), effects],
            [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])], transport);
        await using var unusedRuntime = new ModelRuntime(state, config.Get, events);
        using var scheduler = new JobScheduler(state, config, new NeverLegacyExecutor(), unusedRuntime,
            events, NullLogger<JobScheduler>.Instance, host);
        var tasks = new CollaborationStore(host.Journal);
        var communications = new ConversationCommunicationStore(host.Journal);
        var gateway = new ImmediateCoordinatorGateway(new WorkerCollaborationWorkflowGateway(host, scheduler, tasks));
        collaboration = new(tasks, gateway,
            new StoreCollaborationCommunicationGate(communications), events, communications);
        await using var ownerTools = new ToolDispatcher(config.Get, stateDirectory: Path.Combine(root, "owner-read-adapter"));
        var dispatcher = new CommandDispatcher(state, config, unusedRuntime, scheduler, ownerTools, events,
            recordedTools: transport, workflows: host, collaboration: collaboration);
        try
        {
            var requirement = new PluginFeatureRequirementV1("task-operation", "host", "cerebral.host",
                WorkerWorkflowEffects.ModuleVersion, null, null, false, CerebralTaskWorkflowOperationContract.Operation);
            var profile = state.Get<AgentProfile>("agent", "initial-lead")!;
            var externalProbeCount = 0;
            var transactionProbeRefusals = 0;
            void ExternalCallerProbe()
            {
                try { state.WithTransactionFreeGate(() => { Interlocked.Increment(ref externalProbeCount); return true; }); }
                catch (InvalidOperationException) { Interlocked.Increment(ref transactionProbeRefusals); throw; }
            }
            var caller = new OwnerCaller("fresh-main", profile.Revision, ExternalCallerProbe);
            Refuse(() => state.Locked(() => { caller.RequireCurrent(); return true; }),
                "The caller instrumentation failed to detect an ambient StateStore transaction.");
            PluginFeatureProposalV1 Proposal(string key, OwnerCaller selected) => PluginFeatureContractV1.CreateProposal(key,
                new(selected.Identity.ChatGeneration, selected.Identity.ConversationId), requirement,
                CerebralJson.Element(new { action = "list", limit = 8 }));
            void Prepare(PluginFeatureProposalV1 proposal, OwnerCaller selected)
            {
                _ = new ConversationPathGrants(state, host, events).Save(selected.Identity.ConversationId, 0,
                    [new(root, "read")], new(CerebralTaskWorkflowOperationContract.MainRunId(proposal),
                        "initial-lead", state.Get<AgentProfile>("agent", "initial-lead")!.Revision, Project, null));
                selected.Commit(proposal);
            }
            Task<PluginFeatureReceiptV1> Inspect(PluginFeatureProposalV1 proposal, OwnerCaller selected) =>
                host.PluginFeatures.InspectIntentAsync(selected, new(1, proposal.IntentKey, proposal.ProposalSha256, proposal.ExpectedChat), token);
            async Task<(PluginFeatureReceiptV1 Receipt, WorkflowRun Main)> Admit(PluginFeatureProposalV1 proposal, OwnerCaller selected)
            {
                selected.Commit(proposal);
                var receipt = await host.PluginFeatures.ProposeAsync(selected, proposal, token);
                Check(receipt.Status == "queued-for-dispatch" && receipt.Admission is { EffectId: not null } &&
                    receipt.Admission.RunId == CerebralTaskWorkflowOperationContract.MainRunId(proposal),
                    "An actual initial Main and Prepared effect are accepted; handoff is not domain success.");
                return (receipt, host.Store.Get(receipt.Admission!.RunId));
            }
            async Task<WorkflowRun> Handoff(WorkflowRun main)
            {
                main = await host.Runtime.RunAsync(main.Id, token);
                Check(main.Status == WorkflowStatus.Waiting && main.WaitingForRunIds.Count == 1 &&
                    main.State.TryGetProperty("pendingCollaboration", out _), "Main waits on its actual owned Coordinator.");
                return main;
            }
            async Task<WorkflowRun> Complete(WorkflowRun main)
            {
                var child = await host.Runtime.RunAsync(main.WaitingForRunIds.Single(), token);
                if (!(child.Status == WorkflowStatus.Completed && child.Submission.UserText.Length == 0 &&
                    child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.collaboration" }))
                {
                    var marker = child.Submission.InitialHostOperation;
                    var entry = marker is null ? null : child.HostCommands?.SingleOrDefault(item => item.RequestId == marker.HostRequestId && item.EffectId == marker.EffectId);
                    var original = marker is null ? null : host.Store.InspectHostCommand(child.Id, marker.HostRequestId);
                    var reason = SafeDiagnosticReason(original?.Result?.Error ?? original?.Refusal ?? child.Error ?? child.WaitingReason);
                    string Diagnostic() => JsonSerializer.Serialize(new
                    {
                        diagnostic = "initial-task-child-incomplete", status = child.Status.ToString(),
                        effectId = child.Effect?.Id, command = child.Effect?.CommandId, version = child.Effect?.CommandVersion,
                        effectState = child.Effect?.State.ToString(), markerRequestId = marker?.HostRequestId,
                        markerEffectId = marker?.EffectId, entryMatches = entry is not null,
                        outcome = original?.Outcome?.ToString(), resultState = original?.Result?.State.ToString(),
                        cancellationRequested = original?.CancellationRequested ?? false, reason
                    });
                    var diagnostic = Diagnostic();
                    while (System.Text.Encoding.UTF8.GetByteCount(diagnostic) > 2048 && reason.Length > 0)
                    { reason = reason[..(reason.Length / 2)]; diagnostic = Diagnostic(); }
                    if (System.Text.Encoding.UTF8.GetByteCount(diagnostic) > 2048)
                        diagnostic = "{\"diagnostic\":\"initial-task-child-incomplete\",\"metadata\":\"exceeds-bound\"}";
                    Console.Error.WriteLine(diagnostic);
                }
                Check(child.Status == WorkflowStatus.Completed && child.Submission.UserText.Length == 0 &&
                    child.Submission.Caller is { Kind: EventActorKind.Service, Id: "cerebral.collaboration" },
                    "The genuine service Coordinator completes its actual first native task command without inference.");
                Check(host.Store.ResumeCompletedDependencies().Any(item => item.Id == main.Id), "The original real dependency releases Main.");
                return await host.Runtime.RunAsync(main.Id, token);
            }

            if (native is not null)
            {
                var report = await nativeTools!.InspectCortexAsync("cortex", token);
                Check(report.State == "ready" && report.Transport == "cortex-native-pipe" && report.Network == false &&
                    report.McpIdentity is null && report.NativeIdentity is { Network: false } identity &&
                    identity.Contract == CortexNativeProtocol.Contract && identity.ClientId == "cerebral" &&
                    identity.OwnerSid == native.Owner.AccountSid && identity.Session == native.Owner.SessionId &&
                    identity.StorageKind == "sqlite-v2" && identity.State == "ready",
                    "The real production client authenticates the isolated source provider and its SQLite readiness.");
                var nativeFirst = Proposal("native-fresh-list", caller); Prepare(nativeFirst, caller);
                var nativeAccepted = await Admit(nativeFirst, caller);
                Check(nativeAccepted.Main.Effect is { State: WorkflowEffectState.Prepared } &&
                    nativeAccepted.Main.Submission.UserText.Length == 0 && nativeAccepted.Main.Submission.AcceptedContent.Count == 0 &&
                    transport.Calls == 0 && models.Preparations == 0 &&
                    transport.Discovered.Any(item => item.Name == "mcp.cortex.cortex_task") &&
                    transport.Discovered.Any(item => item.Name == "mcp.cortex.cortex_read"),
                    "Real descriptor discovery admits a fresh genuine Main before any task call or model preparation.");
                var nativeObserver = new WorkflowConversationClient(caller.Identity.ConversationId,
                    (request, cancellation) => dispatcher.ExecuteAsync(request, cancellation));
                await nativeObserver.OpenAsync(nativeAccepted.Receipt.Admission!.RunId, token);
                var nativeView = await nativeObserver.ExpandRecentTranscriptAsync(token: token);
                Check(nativeView.OriginalMessage is { Type: CerebralEventTypes.WorkflowHostOperation,
                        Projection.Human: HumanVisibility.Activity } && nativeView.RunId == nativeAccepted.Main.Id &&
                    nativeView.Events.All(item => item.Type != CerebralEventTypes.Message),
                    "The actual typed client attaches to the admitted owner activity without a fabricated user message.");
                var nativeReplay = new OwnerCaller(caller.Identity.ConversationId, profile.Revision, ExternalCallerProbe) { SelectionCurrent = false };
                var recoveredNative = await host.PluginFeatures.ProposeAsync(nativeReplay, nativeFirst, token);
                Check(recoveredNative.Admission == nativeAccepted.Receipt.Admission && nativeReplay.SelectionReads == 0 &&
                    nativeReplay.StoredReads == 1 && transport.Calls == 0,
                    "Lost first-response lookup returns the original native admission without fresh selection or task dispatch.");
                var nativeWaiting = await Handoff(nativeAccepted.Main);
                var nativeChild = host.Store.Get(nativeWaiting.WaitingForRunIds.Single());
                var nativeContext = ConversationInitialHostOperation.ReadContext(nativeChild.Submission);
                Check(nativeContext.Link is { } link && tasks.Get(link.TaskId) is { } attached &&
                    attached.SourceRunId == nativeAccepted.Main.Id && attached.AttemptId == nativeChild.Id &&
                    attached.TargetRunId == nativeChild.Id && nativeChild.Effect?.State == WorkflowEffectState.Prepared,
                    "The native leaf is its real atomically attached original Main task and Coordinator attempt.");
                var handoffNative = await Inspect(nativeFirst, caller);
                Check(handoffNative.Output is null && handoffNative.Status == "queued-for-dispatch" &&
                    host.Store.InspectHostCommand(nativeWaiting.Id, nativeAccepted.Receipt.Admission!.RequestId)?.Outcome == WorkflowEffectState.Succeeded,
                    "A native handoff receipt still does not claim the task operation completed.");
                var nativeCompleted = await Complete(nativeWaiting);
                var nativeResult = await Inspect(nativeFirst, caller);
                Check(nativeCompleted.Status == WorkflowStatus.Completed && nativeResult.Status == "succeeded" &&
                    nativeResult.Admission == nativeAccepted.Receipt.Admission &&
                    nativeResult.Output is { Complete: true, Validated: true, Truncated: false } &&
                    nativeResult.Output.Data.GetProperty("namespace").GetString() == "project.cerebral-interop" &&
                    nativeResult.Output.Data.GetProperty("items").GetArrayLength() == 0 && transport.Calls == 1 &&
                    caller.Dispatches == 1 && caller.LastDispatchRun == nativeAccepted.Main.Id,
                    "Only the original real native list result supplies the typed empty page and one root acknowledgement.");
                Check(transport.Last is { Call.Name: "mcp.cortex.cortex_task", Context.TaskWorkflowAuthority: not null } actualCall &&
                    actualCall.Call.Arguments.GetProperty("namespace").GetString() == "project.cerebral-interop" &&
                    actualCall.Context.JobId == nativeChild.Id && actualCall.Context.EffectId == nativeChild.Submission.InitialHostOperation!.EffectId,
                    "The production dispatcher consumes the genuine original leaf scope at its real provider boundary.");

                var nativeIdleProposal = Proposal("native-idle-list", caller);
                var nativeIdle = await Admit(nativeIdleProposal, caller);
                var nativeIdleWait = await Handoff(nativeIdle.Main);
                Check(nativeIdle.Main.Id != nativeCompleted.Id &&
                    host.Store.Get(nativeIdleWait.WaitingForRunIds.Single()).Submission.ConversationId == nativeChild.Submission.ConversationId &&
                    ConversationPathGrants.ReadStored(state, caller.Identity.ConversationId)!.InitialPreparation!.Initial.FirstRequestId == nativeAccepted.Main.Id,
                    "Native idle admission reuses its persistent Coordinator and historical owner path binding with a new root identity.");
                _ = await Complete(nativeIdleWait);
                var nativeIdleResult = await Inspect(nativeIdleProposal, caller);
                Check(nativeIdleResult.Status == "succeeded" && nativeIdleResult.Admission == nativeIdle.Receipt.Admission &&
                    transport.Calls == 2 && caller.Dispatches == 2,
                    "A second real list remains bound to its own original root and leaf.");

                var nativeCancelProposal = Proposal("native-cancel-prepared-leaf", caller);
                var nativeCancelled = await Admit(nativeCancelProposal, caller);
                var nativeCancelWait = await Handoff(nativeCancelled.Main);
                var callsBeforeCancel = transport.Calls;
                var nativeCancellation = await host.PluginFeatures.RequestCancellationAsync(caller,
                    new(1, nativeCancelProposal.IntentKey, nativeCancelProposal.ProposalSha256, nativeCancelProposal.ExpectedChat), token);
                var nativeCancelledLeaf = host.Store.Get(nativeCancelWait.WaitingForRunIds.Single());
                Check(nativeCancelledLeaf.Effect?.State == WorkflowEffectState.RejectedBeforeDispatch &&
                    !nativeCancelWait.CancelRequested && host.Store.InspectHostCommand(nativeCancelWait.Id,
                        nativeCancelled.Receipt.Admission!.RequestId) is { Outcome: WorkflowEffectState.Succeeded, CancellationRequested: true },
                    "Native cancellation preserves root handoff success and refuses only its exact still-Prepared leaf.");
                await host.Runtime.RunAsync(nativeCancelledLeaf.Id, token);
                Check(host.Store.ResumeCompletedDependencies().Any(item => item.Id == nativeCancelWait.Id),
                    "The rejected native leaf releases only its actual original parent wait.");
                await host.Runtime.RunAsync(nativeCancelWait.Id, token);
                Check(nativeCancellation.Status == "rejected" && transport.Calls == callsBeforeCancel && caller.Dispatches == 2,
                    "Prepared native leaf cancellation performs no extra semantic call or provider acknowledgement.");
                var nativeCalls = host.Journal.ReadPage(caller.Identity.ConversationId).Events
                    .Concat(host.Journal.ReadPage(nativeChild.Submission.ConversationId).Events)
                    .Where(item => item.Type == CerebralEventTypes.ToolCall);
                Check(models.Preparations == 0 && nativeCalls.All(item => item.Data?.GetProperty("toolName").GetString() is not
                        (WorkerWorkflowEffects.HistoryCommand or WorkerWorkflowEffects.GenerateCommand)),
                    "This native passive lane issues no History or Generate; it claims no scripted fault, inference or UI proof.");
                Console.WriteLine("Initial native operation private SQLite retained for Root inspection: " + root);
                return checks;
            }

            var policyNumber = 0;
            async Task PolicyRefusal(WorkerWorkflows selectedHost, string label)
            {
                var selected = new OwnerCaller("policy-main-" + ++policyNumber, profile.Revision, ExternalCallerProbe);
                var proposal = Proposal(label, selected); Prepare(proposal, selected);
                var calls = transport.Calls;
                var receipt = await selectedHost.PluginFeatures.ProposeAsync(selected, proposal, default);
                Check(receipt.Status == "unavailable" && receipt.Code == "deterministic-output-policy-unavailable" &&
                    receipt.Admission is null && selectedHost.Store.TryGet(CerebralTaskWorkflowOperationContract.MainRunId(proposal)) is null &&
                    selectedHost.Store.FindHostCommandByIntent(selected.Identity.OriginScope, proposal.IntentKey, proposal.ProposalSha256) is null &&
                    transport.Calls == calls && models.Preparations == 0,
                    "An incompatible " + label + " refuses before initial run/index/provider/model admission.");
            }
            var savedSettings = new Dictionary<string, JsonElement>(profile.PluginSettings, StringComparer.Ordinal);
            try
            {
                foreach (var policy in new[] { new WorkflowAuditPolicy("controlled.optional-auditor"),
                             new WorkflowAuditPolicy("controlled.required-auditor", true), new WorkflowAuditPolicy(Required: true) })
                {
                    profile.PluginSettings["cerebral.audit"] = CerebralJson.Element(policy); state.Put("agent", profile.Id, profile);
                    await PolicyRefusal(host, "configured-audit-" + policyNumber);
                }
            }
            finally { profile.PluginSettings = savedSettings; state.Put("agent", profile.Id, profile); }
            var externalOutput = new ExternalOutputPolicy();
            await using (var hookHost = new WorkerWorkflows(state, config, events, [new ConversationWorkflowModule(), effects],
                [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])],
                transport, responseHooks: [externalOutput]))
                await PolicyRefusal(hookHost, "selected-output-hook");
            await using (var observerHost = new WorkerWorkflows(state, config, events, [new ConversationWorkflowModule(), effects],
                [ConversationWorkflowModule.PackageBinding, new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])],
                transport, outputObservers: [externalOutput]))
                await PolicyRefusal(observerHost, "selected-output-observer");
            Check(externalOutput.Calls == 0, "Unknown output policies were never invoked to determine their compatibility.");

            var first = Proposal("fresh-list", caller); Prepare(first, caller);
            var accepted = await Admit(first, caller);
            Check(accepted.Main.Effect is { State: WorkflowEffectState.Prepared } && accepted.Main.Steps == 1 &&
                accepted.Main.Submission.ActiveTimeLimitSeconds == 600 && models.Preparations == 0 && transport.Calls == 0,
                "Default six-hundred-second profile is retained, with no initial History, Generate or Cortex call.");
            Check(host.Journal.ReadPage(caller.Identity.ConversationId).Events.Any(item => item.Type == CerebralEventTypes.WorkflowHostOperation) &&
                host.Journal.ReadPage(caller.Identity.ConversationId).Events.All(item => item.Type != CerebralEventTypes.Message),
                "Initial action is typed activity, never an invented user utterance.");
            var observer = new WorkflowConversationClient(caller.Identity.ConversationId,
                (request, requestToken) => dispatcher.ExecuteAsync(request, requestToken));
            await observer.OpenAsync(accepted.Receipt.Admission!.RunId);
            var observedInitial = await observer.ExpandRecentTranscriptAsync();
            Check(observedInitial.RunId == accepted.Main.Id && observedInitial.OriginalMessage is
                { Type: CerebralEventTypes.WorkflowHostOperation, Projection.Human: HumanVisibility.Activity } &&
                observedInitial.OriginalMessage.Content is [TextContentPart] &&
                observedInitial.Events.All(item => item.Type != CerebralEventTypes.Message),
                "The real typed owner client opens and expands the actual initial activity without inventing a user message.");
            var replayCaller = new OwnerCaller(caller.Identity.ConversationId, profile.Revision, ExternalCallerProbe) { SelectionCurrent = false };
            var recovered = await host.PluginFeatures.ProposeAsync(replayCaller, first, default);
            Check(recovered.Admission == accepted.Receipt.Admission && replayCaller.SelectionReads == 0 && replayCaller.StoredReads == 1,
                "Lost first reply recovers the same original index before current action/selection capture.");
            Refuse(() => host.PluginFeatures.ProposeAsync(caller, first with
                { Arguments = CerebralJson.Element(new { action = "list", limit = 7 }) }, default).GetAwaiter().GetResult(),
                "Copied proposal digest admitted divergent public input.");
            var actualRootReservation = 0;
            transport.BeforeListAsync = _ =>
            {
                actualRootReservation = host.Store.Get(accepted.Main.Id).Effect!.ReservedExecutionMilliseconds;
                return Task.CompletedTask;
            };
            var waiting = await Handoff(accepted.Main);
            transport.BeforeListAsync = null;
            var steeringRevision = waiting.Revision;
            var steeringEvents = host.Journal.ReadPage(caller.Identity.ConversationId).Events.Select(item => item.Id).ToArray();
            Refuse(() => host.Steer(new("immutable-operation-steer", waiting.Id, "Change the committed operation."), null),
                "An immutable initial task operation accepted generic steering.");
            Check(host.Store.Get(waiting.Id).Revision == steeringRevision && host.Store.Get(waiting.Id).Steering.Count == 0 &&
                host.Journal.ReadPage(caller.Identity.ConversationId).Events.Select(item => item.Id).SequenceEqual(steeringEvents),
                "Steering refusal leaves the original run revision, journal and committed operation unchanged.");
            Check(actualRootReservation == 540_000,
                "The actual default-profile root dispatch reserves at most 540 seconds and preserves its 60-second continuation.");
            var beforeLeaf = await Inspect(first, caller);
            Check(beforeLeaf.Status == "queued-for-dispatch" && beforeLeaf.Output is null &&
                host.Store.InspectHostCommand(waiting.Id, accepted.Receipt.Admission!.RequestId)!.Outcome == WorkflowEffectState.Succeeded,
                "Successful coordination does not masquerade as task completion.");
            var originalCoordinatorConversation = host.Store.Get(waiting.WaitingForRunIds.Single()).Submission.ConversationId;
            var completed = await Complete(waiting);
            var result = await Inspect(first, caller);
            Check(completed.Status == WorkflowStatus.Completed && result.Status == "succeeded" && result.Output is { Complete: true, Validated: true, Truncated: false } &&
                result.Admission == accepted.Receipt.Admission && result.Output.Data.GetProperty("items").GetArrayLength() == 0 &&
                caller.Dispatches == 1 && caller.LastDispatchRun == accepted.Main.Id && models.Preparations == 0,
                "Only the original verified native leaf yields typed output and acknowledges the original root once.");
            Check(transport.Calls == 1 && transport.Last?.Context.TaskWorkflowAuthority is not null,
                "Actual opaque one-use task dispatch reaches only the controlled Cortex transport.");
            var passiveEvents = host.Journal.ReadPage(caller.Identity.ConversationId).Events.Where(item => item.TurnId == completed.Id).ToArray();
            Check(passiveEvents.Any(item => item.Type == "workflow.result" && item.Projection.Human == HumanVisibility.Activity &&
                    item.Content is [StructuredContentPart { Schema: "workflow.result" }]) &&
                passiveEvents.All(item => item.Type != CerebralEventTypes.Message),
                "The passive result retains typed content as Activity, without a fabricated assistant or user message.");

            var immediateProposal = Proposal("immediate-attached-leaf", caller);
            var immediate = await Admit(immediateProposal, caller);
            var immediateObserved = false;
            gateway.AfterAccepted = async (task, run) =>
            {
                var attached = tasks.Get(task.Id);
                Check(attached.TargetRunId == run.Id && attached.AttemptId == run.Id &&
                    attached.SourceRunId == immediate.Main.Id && run.Effect?.State == WorkflowEffectState.Prepared,
                    "A newly visible Prepared Coordinator is already attached before the gateway returns to Main.");
                var actual = await host.Runtime.RunAsync(run.Id);
                Check(actual.Status == WorkflowStatus.Completed && host.Store.InspectHostCommand(actual.Id,
                        actual.Submission.InitialHostOperation!.HostRequestId)?.Outcome == WorkflowEffectState.Succeeded,
                    "Immediate direct Runtime execution can reach the real first handler without an unattached-attempt race.");
                immediateObserved = true;
            };
            var immediateWait = await Handoff(immediate.Main);
            Check(immediateObserved && (await Complete(immediateWait)).Status == WorkflowStatus.Completed && models.Preparations == 0,
                "A child finishing before handoff acknowledgement preserves the original real join and zero passive generation.");

            var second = Proposal("idle-list-human", caller);
            var idle = await Admit(second, caller); // Accepted chat: no new initial preparation or historical first-RID reuse.
            Check(idle.Main.Id != completed.Id && ConversationPathGrants.ReadStored(state, caller.Identity.ConversationId)!
                .InitialPreparation!.Initial.FirstRequestId == accepted.Main.Id,
                "Idle chat preserves original owner/grants and accepts a new operation identity.");
            waiting = await Handoff(idle.Main);
            var coordinatorId = waiting.WaitingForRunIds.Single();
            Check(host.Store.Get(coordinatorId).Submission.ConversationId == originalCoordinatorConversation,
                "The persistent owned Coordinator is reused with a genuine new task and attempt.");
            var originalWait = waiting.WaitingForRunIds.ToArray();
            var human = new WorkflowOwnerMessageRequest("explicit-human-reply", waiting.Id, waiting.Revision,
                "Please explain what is happening while this operation continues.");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            models.BeforePrepare = async () => { entered.TrySetResult(); await release.Task; };
            host.OwnerMessage(human, null);
            var replyTask = host.Runtime.RunAsync(waiting.Id);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(host.Store.Get(waiting.Id).State.GetProperty("historyLoaded").GetBoolean() && models.Preparations == 1,
                    "Only the explicit human subturn performs real History adoption and scripted generation.");
                var child = await host.Runtime.RunAsync(coordinatorId);
                Check(child.Status == WorkflowStatus.Completed && !host.Store.ResumeCompletedDependencies().Any(item => item.Id == waiting.Id),
                    "Actual child completion cannot overwrite the unresolved human subturn.");
            }
            finally { release.TrySetResult(); await replyTask; }
            var replied = await replyTask;
            Check(replied.Status == WorkflowStatus.Waiting && replied.WaitingForRunIds.SequenceEqual(originalWait) &&
                replied.OwnerMessages.Single().Outcome == "replied" && models.SawReplyOnlySchema,
                "Ordinary human reply restores the same real wait without delegation or domain mutation.");
            Check(host.Journal.ReadPage(caller.Identity.ConversationId).Events.Any(item => item.TurnId == idle.Main.Id &&
                item.Type == CerebralEventTypes.Message && item.Projection.Human == HumanVisibility.Transcript &&
                item.Content.OfType<TextContentPart>().Any(part => part.Text.StartsWith("The original task operation is underway", StringComparison.Ordinal))),
                "The explicit human reply remains an ordinary transcript message.");
            var humanCalls = host.Journal.ReadPage(caller.Identity.ConversationId).Events.Where(item =>
                item.TurnId == idle.Main.Id && item.Type == CerebralEventTypes.ToolCall).ToArray();
            Check(humanCalls.Count(item => item.Data?.GetProperty("toolName").GetString() == WorkerWorkflowEffects.HistoryCommand) == 1 &&
                humanCalls.Count(item => item.Data?.GetProperty("toolName").GetString() == WorkerWorkflowEffects.GenerateCommand) == 1 &&
                humanCalls.Any(item => item.Data?.GetProperty("toolName").GetString() == WorkerWorkflowEffects.GenerateCommand &&
                    item.Data.Value.GetProperty("commandVersion").GetInt32() == 4),
                "The separate human bootstrap is one History plus the actual policy-bound version-four reply.");
            Check(host.Store.ResumeCompletedDependencies().Any(item => item.Id == waiting.Id), "After reply the original dependency can resume.");
            Check((await host.Runtime.RunAsync(waiting.Id)).Status == WorkflowStatus.Completed && models.Preparations == 1,
                "Original operation settles without autonomous result-generation or replacement work.");

            var cancelledProposal = Proposal("cancel-prepared-leaf", caller);
            var cancelled = await Admit(cancelledProposal, caller);
            waiting = await Handoff(cancelled.Main);
            var beforeCancel = transport.Calls;
            var cancellation = await host.PluginFeatures.RequestCancellationAsync(caller,
                new(1, cancelledProposal.IntentKey, cancelledProposal.ProposalSha256, cancelledProposal.ExpectedChat), default);
            var leaf = host.Store.Get(waiting.WaitingForRunIds.Single());
            Check(leaf.Effect?.State == WorkflowEffectState.RejectedBeforeDispatch && !waiting.CancelRequested &&
                host.Store.InspectHostCommand(waiting.Id, cancelled.Receipt.Admission!.RequestId) is { Outcome: WorkflowEffectState.Succeeded, CancellationRequested: true },
                "Sticky logical cancellation preserves handoff success and refuses only the exact Prepared leaf.");
            await host.Runtime.RunAsync(leaf.Id); host.Store.ResumeCompletedDependencies(); await host.Runtime.RunAsync(waiting.Id);
            Check(transport.Calls == beforeCancel && cancellation.Status == "rejected", "Prepared-leaf cancellation performs zero provider calls.");

            var refusedProposal = Proposal("selection-refusal", caller);
            var refused = await Admit(refusedProposal, caller);
            caller.SelectionCurrent = false;
            var refusal = await host.Runtime.RunAsync(refused.Main.Id);
            var refusalReceipt = await Inspect(refusedProposal, replayCaller);
            Check(refusal.Status == WorkflowStatus.Failed && refusalReceipt.Status == "rejected" &&
                refusalReceipt.OriginalOutcome == "rejected-before-dispatch" && transport.Calls == beforeCancel,
                "Selection invalidation rejects the original Prepared Main before any handoff/provider effect.");
            caller.SelectionCurrent = true;

            var unknownProposal = Proposal("unknown-original-leaf", caller);
            var uncertain = await Admit(unknownProposal, caller);
            waiting = await Handoff(uncertain.Main); unknownNext = true;
            var unknown = await host.Runtime.RunAsync(waiting.WaitingForRunIds.Single());
            Check(unknown.Status == WorkflowStatus.Waiting && unknown.Effect?.State == WorkflowEffectState.Unknown,
                "Controlled uncertain native outcome is retained on the actual original leaf.");
            var unknownCalls = transport.Calls;
            await host.Runtime.RunAsync(unknown.Id);
            var unknownReceipt = await Inspect(unknownProposal, caller);
            Check(unknownReceipt.Status == "unknown" && unknownReceipt.OriginalOutcome == "unknown" && unknownReceipt.Output is null &&
                transport.Calls == unknownCalls, "Lookup and ordinary continuation never replay the Unknown effect.");
            _ = await host.PluginFeatures.RequestCancellationAsync(caller,
                new(1, unknownProposal.IntentKey, unknownProposal.ProposalSha256, unknownProposal.ExpectedChat), default);
            Check(host.Store.Get(unknown.Id).Effect?.State == WorkflowEffectState.Unknown && !host.Store.Get(waiting.Id).CancelRequested &&
                transport.Calls == unknownCalls, "Cancellation intent does not upgrade Unknown or cancel the Main tree.");
            var busyProposal = Proposal("busy-main", caller); caller.Commit(busyProposal);
            var busy = await host.PluginFeatures.ProposeAsync(caller, busyProposal, default);
            Check(busy.Status == "busy" && busy.Admission is null &&
                host.Store.TryGet(CerebralTaskWorkflowOperationContract.MainRunId(busyProposal)) is null,
                "A live Main has no fabricated fresh safe-point queue or parallel Main.");

            ContractChecks(Check, Refuse);
            var probesBeforeClosedScope = externalProbeCount;
            Refuse(() => state.Locked(() =>
                { ((IWorkflowInitialHostCommandAdmission)host.PluginFeatures).RequireLookupScope(caller.Identity.OriginScope); return true; }),
                "A closed commit scope fell back to external caller probes inside a transaction.");
            Check(externalProbeCount == probesBeforeClosedScope && transactionProbeRefusals == 1,
                "Missing commit proof refuses before probing an external caller inside SQLite.");
            Check(externalProbeCount > 0 && transactionProbeRefusals == 1,
                "Live caller checks ran outside SQLite; only the explicit instrumentation negative attempted a transactional probe.");
            Check(models.Preparations == 1, "All automatic operation paths used zero model preparations; only the explicit human reply generated.");
            Console.WriteLine("Initial operation private SQLite retained for Root inspection: " + root);
            return checks;
        }
        finally
        {
            await host.DisposeAsync();
            SqliteConnection.ClearAllPools();
            // Root owns this explicit scratch parent and final evidence cleanup. Retain failed
            // and controlled Unknown state; this fixture never deletes or resets an operation.
        }
    }

    private static string SafeDiagnosticReason(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "none";
        var text = new string(value.Take(2048).Select(character => char.IsControl(character) ? ' ' : character).ToArray());
        if (System.Text.RegularExpressions.Regex.IsMatch(text, """(?:[A-Za-z]:[\\/]|\\\\|/)"""))
            return "[path-redacted]";
        var structured = text.IndexOfAny(['{', '[']);
        // Redaction markers are fixed text; JSON/array fragments from an error are never emitted.
        if (structured >= 0) text = text[..structured] + "[structured]";
        return text.Length <= 512 ? text : text[..512];
    }

    private static void ContractChecks(Action<bool, string> check, Action<Action, string> refuse)
    {
        var contract = CerebralTaskWorkflowOperationContract.InputSchema;
        foreach (var order in new[] { long.MinValue, long.MaxValue })
        {
            var input = CerebralJson.Element(new { action = "create", title = "A real supplied title", definition = new
                { kind = "plan", acceptanceCriteria = "A real supplied criterion", order } });
            WorkflowSchema.Validate(input, contract);
            check(CerebralTaskWorkflowOperationContract.ReadInput(input).Definition!.Order == order, "Input order is an exact signed Int64.");
        }
        foreach (var number in new[] { "9223372036854775808", "-9223372036854775809" })
            refuse(() => CerebralTaskWorkflowOperationContract.ReadInput(JsonDocument.Parse(
                "{\"action\":\"create\",\"title\":\"x\",\"definition\":{\"kind\":\"plan\",\"acceptanceCriteria\":\"x\",\"order\":" + number + "}}").RootElement),
                "Out-of-range Int64 order passed the pure input codec.");
        var view = new CerebralTaskView(new(Space, "task", "selected-task", long.MaxValue), new string('t', 512), "Full supplied record",
            Project, "selected-task", "actual-coordinator", null, "plan", long.MaxValue, "pending", null, null, null,
            "Supplied criterion", [], true);
        var read = CerebralJson.Element(new CerebralTaskRead("actual-run", view, true));
        WorkflowSchema.Validate(read, CerebralTaskWorkflowOperationContract.OutputSchema);
        CerebralTaskWorkflowOperationContract.ValidateOutput(read); check(true, "A real read shape permits the native 512-character title and Int64 maximum.");
        var tooLong = CerebralJson.Element(new CerebralTaskRead("actual-run", view with { Title = new string('t', 513) }, true));
        refuse(() => WorkflowSchema.Validate(tooLong, CerebralTaskWorkflowOperationContract.OutputSchema), "Oversized native title passed public schema.");
        refuse(() => CerebralTaskWorkflowOperationContract.ReadInput(CerebralJson.Element(new
            { action = "create", title = new string('t', 257), definition = new { kind = "plan", acceptanceCriteria = "x" } })),
            "Public create title exceeded its unchanged 256-character input limit.");
        var overflow = JsonNode.Parse(read.GetRawText())!; overflow["item"]!["order"] = JsonNode.Parse("9223372036854775808");
        refuse(() => CerebralTaskWorkflowOperationContract.ValidateOutput(CerebralJson.Element(overflow)), "Typed output accepted an unrepresentable Int64.");
        foreach (var malformed in new[] { "{\"action\":\"list\",\"Action\":\"read\"}", "{\"action\":\"list\",\"action\":\"list\"}",
                     "{\"action\":\"list\",\"requestId\":\"caller-minted\"}", "{\"action\":\"read\",\"task\":{\"namespace\":\"x\",\"recordType\":\"task\",\"recordId\":\"x\",\"revision\":0}}" })
            refuse(() => CerebralTaskWorkflowOperationContract.ReadInput(JsonDocument.Parse(malformed).RootElement), "Malformed/cross-authority projected input passed.");
    }

    private static ToolDescriptor[] ControlledDescriptors()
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
        public bool SelectionCurrent = true;
        public bool IsOwnerChatSelectionCurrent => SelectionCurrent;
        public int SelectionReads, Dispatches, StoredReads;
        public string? LastDispatchRun;
        private PluginFeatureProposalV1? committed;
        public void Commit(PluginFeatureProposalV1 proposal) => committed = proposal;
        public void RequireCurrent() => externalProbe();
        public void RequireProposal(string key, string sha)
        { RequireCurrent(); if (committed?.IntentKey != key || committed.ProposalSha256 != sha) throw new UnauthorizedAccessException("No matching controlled host commitment."); }
        public WorkerPluginFeatureOwnerChatSelection RequireOwnerChatSelection(string key, string sha)
        { SelectionReads++; RequireProposal(key, sha); if (!SelectionCurrent) throw new UnauthorizedAccessException(); return new("initial-lead", profileRevision, Project, 1); }
        public void AcknowledgeStoredIntent() => StoredReads++;
        public void AcknowledgeProviderDispatch(string requestId, string runId, string effectId) { Dispatches++; LastDispatchRun = runId; }
    }
    private sealed record ObservedInitialCall(ToolCall Call, ToolExecutionContext Context);

    // Observation only. The production dispatcher owns descriptor admission and the single
    // ConsumeDispatch at its native boundary; this wrapper never spends or replaces authority.
    private sealed class ObservedInitialTools(IToolDispatcher inner) : IToolDispatcher
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public bool FullAccessActive => inner.FullAccessActive;
        public ObservedInitialCall? Last;
        public IReadOnlyList<ToolDescriptor> Discovered = [];
        public Func<AgentProfile, Task>? BeforeListAsync;
        public async Task<IReadOnlyList<ToolDescriptor>> ListAsync(AgentProfile profile, CancellationToken token)
        {
            var before = BeforeListAsync; BeforeListAsync = null;
            if (before is not null) await before(profile);
            var result = await inner.ListAsync(profile, token);
            Discovered = result;
            return result;
        }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) > 32) throw new InvalidOperationException("The fixed initial-operation call bound was exceeded.");
            Last = new(call with { Arguments = call.Arguments.Clone() }, context);
            return inner.ExecuteAsync(call, context, token);
        }
        public Task<ToolResult> ReconcileAsync(ToolCall call, ToolExecutionContext context,
            ToolExecutionEvidence? previousEvidence, CancellationToken token) => inner.ReconcileAsync(call, context, previousEvidence, token);
    }

    private sealed class ImmediateCoordinatorGateway(WorkerCollaborationWorkflowGateway actual)
        : ICollaborationWorkflowGateway, IMainOwnedCollaborationGateway, ICollaborationViewGateway
    {
        public Func<CollaborationTask, WorkflowRun, Task>? AfterAccepted;
        public ConversationSummary GetConversation(string id) => actual.GetConversation(id);
        public WorkflowRun? TryGet(string id) => actual.TryGet(id);
        public WorkflowQuestionSet ReadSourceOwnerAnswer(string run, string question, long revision) => actual.ReadSourceOwnerAnswer(run, question, revision);
        public async Task<WorkflowRun> SubmitAsync(CollaborationTask task, CancellationToken token)
        {
            var run = await actual.SubmitAsync(task, token);
            if (AfterAccepted is { } observe) { AfterAccepted = null; await observe(task, run); }
            return run;
        }
        public WorkflowRun Answer(CollaborationTask task, CollaborationAnswerRequest request) => actual.Answer(task, request);
        public WorkflowRun Steer(CollaborationTask task, CollaborationSteerRequest request) => actual.Steer(task, request);
        public WorkflowRun Cancel(CollaborationTask task) => actual.Cancel(task);
        public Task<WorkflowRun> ReconcileAsync(CollaborationTask task, CancellationToken token) => actual.ReconcileAsync(task, token);
        public IReadOnlyList<string> ChildRunIdsForView(string parent) => actual.ChildRunIdsForView(parent);
        public ConversationSummary PrepareCoordinator(WorkflowSubmission source) => actual.PrepareCoordinator(source);
        public bool IsOwnedCoordinator(string main, string conversation) => actual.IsOwnedCoordinator(main, conversation);
        public bool IsOwnedWorker(string main, WorkflowSubmission submission) => actual.IsOwnedWorker(main, submission);
        public object ReadMembers(string main) => actual.ReadMembers(main);
        public object ReadActivity(JsonElement arguments, CancellationToken token) => actual.ReadActivity(arguments, token);
    }

    private sealed class ExternalOutputPolicy : IResponseOutputHook, ICommittedOutputObserver
    {
        public int Calls;
        OutputHookDescriptor IResponseOutputHook.Descriptor { get; } = new("controlled:external-output", "1.0.0", OutputHookBoundary.ResponseBeforeCommit);
        OutputHookDescriptor ICommittedOutputObserver.Descriptor { get; } = new("controlled:external-observer", "1.0.0", OutputHookBoundary.OutputAfterCommit);
        public ValueTask<ResponseOutputHookResult> InvokeAsync(ResponseOutputHookContext context, CancellationToken token)
        { Calls++; throw new InvalidOperationException("The passive compatibility check must not invoke an external output hook."); }
        public ValueTask<OutputObserverResult> ObserveAsync(CommittedOutputContext context, CancellationToken token)
        { Calls++; throw new InvalidOperationException("The passive compatibility check must not invoke an external output observer."); }
    }

    private sealed class NeverLegacyExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) => throw new InvalidOperationException("No legacy execution in this fixture.");
    }
    private sealed class HumanReplyModels : IModelRuntimeAdapter
    {
        public ModelAdapterDescriptor Descriptor { get; } = new("initial-human-script", "1.0.0", ["text"]);
        public int Preparations;
        public bool SawReplyOnlySchema;
        public Func<Task>? BeforePrepare;
        public async Task<IPreparedModelGeneration> PrepareAsync(ModelGenerationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Preparations++;
            SawReplyOnlySchema = request.ResponseSchema is { ValueKind: JsonValueKind.Object } schema &&
                schema.TryGetProperty("oneOf", out var alternatives) && alternatives.GetArrayLength() == 1 &&
                alternatives[0].GetProperty("properties").GetProperty("action").GetProperty("const").GetString() == "reply";
            if (BeforePrepare is { } barrier) { BeforePrepare = null; await barrier(); }
            return new Prepared(request);
        }
        private sealed class Prepared(ModelGenerationRequest request) : IPreparedModelGeneration
        {
            public PreparedModelMetadata Metadata { get; } = new("fixture", "initial-human-script", "1.0.0", request.ModelId,
                42, request.ContextLimit, request.ResponseLimit, "Scripted explicit human reply only");
            public Task<ModelGenerationResult> GenerateAsync(Action<string>? onText, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new ModelGenerationResult(ModelGenerationFinish.Stop,
                    "{\"action\":\"reply\",\"text\":\"The original task operation is underway; its final result is separate from this human reply.\"}", 24, 42));
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
