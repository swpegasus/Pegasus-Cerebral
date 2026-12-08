using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Cerebral.Client;
using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Desktop;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Orchestrator;

public sealed partial class OrchestratorWindow
{
    /// <summary>Deterministic transport + active WPF dispatcher checks; no service, settings, or model calls.</summary>
    public async Task<int> CheckConversationControlsAsync()
    {
        Dispatcher.VerifyAccess();
        if (SynchronizationContext.Current is not DispatcherSynchronizationContext)
            throw new InvalidOperationException("Run conversation controls checks on the active WPF dispatcher.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; }
        async Task Reject(Func<Task> action, string label)
        {
            try { await action(); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or InvalidDataException or OperationCanceledException)
            { checks++; return; }
            throw new InvalidOperationException(label);
        }

        var clientCalls = new List<CommandRequest>();
        var firstReceipt = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ConversationControlClient("controls", (request, token) =>
        {
            clientCalls.Add(request);
            return clientCalls.Count == 1 ? firstReceipt.Task.WaitAsync(token) :
                Task.FromResult(CommandResult.Ok(new WorkflowSteeringReceipt("steer-1", "run-1", 1, DateTimeOffset.UnixEpoch.AddSeconds(1))));
        });
        var steering = new WorkflowSteeringRequest("steer-1", "run-1", "Original instruction", "Private context");
        var first = client.SteerAsync(steering, deadline.Token);
        Check(client.Snapshot.DispatchPending && client.Snapshot.RequestId == steering.RequestId, "Pending steering must retain its ID before acceptance.");
        await Reject(() => client.SteerAsync(steering, deadline.Token), "Concurrent control calls must not dispatch twice.");
        firstReceipt.SetException(new IOException("Fixture lost receipt"));
        await Reject(async () => await first, "Lost receipt must remain uncertain.");
        Check(client.Snapshot.Uncertain && client.Snapshot.Steering == steering, "Uncertainty retains exact public and private steering input.");
        await Reject(() => client.SteerAsync(steering with { Text = "Changed" }, deadline.Token), "Changed uncertain payload must be rejected.");
        Check(clientCalls.Count == 1, "Neither concurrency nor changed retry may dispatch.");
        var retried = await client.RetryAsync(deadline.Token);
        Check(retried.Steering?.Sequence == 1 && !client.Snapshot.Uncertain &&
            clientCalls.Count == 2 && clientCalls[0].Arguments.GetRawText() == clientCalls[1].Arguments.GetRawText() &&
            clientCalls.All(x => x.ProfileId is null), "Explicit retry must use exact original payload and owner route.");

        var rejectedRetryCount = 0;
        var uncertainRename = new ConversationControlClient("controls", (_, _) =>
        {
            rejectedRetryCount++;
            return rejectedRetryCount switch
            {
                1 => Task.FromException<CommandResult>(new IOException("Receipt lost after dispatch")),
                2 => Task.FromResult(CommandResult.Fail("Owner access temporarily unavailable")),
                _ => Task.FromResult(CommandResult.Ok(new ConversationRenameResult("controls", "Retained", 6)))
            };
        });
        var retainedRename = new ConversationRenameRequest("retained-rename", ConversationControlClient.ChatDefinitionId, "controls", 5, "Retained");
        await Reject(() => uncertainRename.RenameAsync(retainedRename, deadline.Token), "Initial rename receipt loss must be uncertain.");
        await Reject(() => uncertainRename.RetryAsync(deadline.Token), "An explicit retry rejection must be surfaced.");
        Check(uncertainRename.Snapshot.Uncertain && uncertainRename.Snapshot.Rename == retainedRename,
            "Rejection of a retry cannot erase evidence of the initially ambiguous mutation.");
        var recoveredRename = await uncertainRename.RetryAsync(deadline.Token);
        Check(!uncertainRename.Snapshot.Uncertain && recoveredRename.Rename?.TitleRevision == 6 && rejectedRetryCount == 3,
            "Only the matching saved receipt clears a previously ambiguous rename.");

        var invalid = new ConversationControlClient("controls", (_, _) => Task.FromResult(CommandResult.Ok(
            new WorkflowSteeringReceipt("foreign", "run-1", 1, DateTimeOffset.UtcNow))));
        await Reject(() => invalid.SteerAsync(steering, deadline.Token), "Foreign receipt must be rejected.");
        Check(invalid.Snapshot.Uncertain, "Malformed acceptance cannot be treated as a confirmed rejection.");
        var rejected = new ConversationControlClient("controls", (_, _) => Task.FromResult(CommandResult.Fail("Title revision changed.")));
        await Reject(() => rejected.RenameAsync(new("rename", ConversationControlClient.ChatDefinitionId, "controls", 3, "New title"), deadline.Token), "Stale title must reject.");
        Check(!rejected.Snapshot.Uncertain && rejected.Snapshot.RequestId is null, "An explicit stale-title rejection permits a fresh reviewed rename.");
        var cancelledCalls = 0;
        var cancelled = new ConversationControlClient("controls", (_, _) => { cancelledCalls++; return Task.FromResult(CommandResult.Ok()); });
        using (var cancelledToken = new CancellationTokenSource())
        {
            cancelledToken.Cancel();
            await Reject(() => cancelled.SteerAsync(steering, cancelledToken.Token), "Pre-dispatch cancellation must stop before transport.");
        }
        Check(cancelledCalls == 0 && !cancelled.Snapshot.Uncertain, "Pre-dispatch cancellation must not invent uncertainty.");
        await Reject(() => cancelled.RenameAsync(new("rename", "other:workflow", "controls", 0, "Name"), deadline.Token), "Rename cannot target a foreign definition.");
        await Reject(() => cancelled.RenameAsync(new("rename", ConversationControlClient.ChatDefinitionId, "controls", 0, "Bad\nname"), deadline.Token), "Rename cannot contain control characters.");

        await Reject(() => cancelled.RenameAsync(new("rename", ConversationControlClient.ChatDefinitionId, "controls", 0, "Bad\u2028name"), deadline.Token), "Rename cannot contain Unicode line separators.");
        await Reject(() => cancelled.SteerAsync(steering with { Text = new string('x', 8193) }, deadline.Token), "Steering must respect the exact 8192-byte service bound.");
        Check(cancelledCalls == 0, "Invalid control input must be rejected before transport.");

        var originalWorkspace = nativeChat; var originalSession = session; var originalId = durableConversationId;
        var originalTitle = durableConversationTitle; var originalGeneration = pluginGeneration; var originalPrompt = prompt.Text;
        var originalNavigation = navigation; var originalSessions = navigationSessions;
        var originalFactory = conversationControlFactory; var originalEditor = conversationRenameEditor;
        var originalSummary = durableConversations.GetValueOrDefault("control-chat"); var originalPendingSteering = pendingSteering;
        var originalHeading = sessionHeading.Text;
        var uiCalls = new List<CommandRequest>();
        var uiReceipt = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<DesktopOperationResult>? uiDispatch = null;
        Task<DesktopOperationResult>? ownerDispatch = null;
        TaskCompletionSource<CommandResult>? ownerPending = null;
        var renameAttempts = 0; var disposedAfterRenameDispatch = false; var disposedRenameAttempts = 0;
        var ownerActor = new EventActor(EventActorKind.User, "owner", "You");
        var run = new WorkflowRun
        {
            Id = "control-run", Revision = 1, Status = WorkflowStatus.Running,
            Submission = new("control-run", "control-chat", "lead", ConversationControlClient.ChatDefinitionId,
                ConversationControlClient.ChatDefinitionVersion, "Original message", null,
                WorkflowContract.EmptyObject, WorkflowContract.EmptyObject, Caller: ownerActor)
        };
        var messageEvent = new CerebralEvent("control-message", "control-chat", "control-run", 1,
            CerebralEventTypes.Message, ownerActor, [new TextContentPart("Original message")],
            new(ModelInclusion.Required), new(EventSourceKind.User, "owner"), DateTimeOffset.UnixEpoch);
        using var isolated = new WorkflowWorkspace((request, _) => Task.FromResult(request.Operation == "jobs.workflow.events.previous"
            ? CommandResult.Ok(new { events = new[] { messageEvent }, snapshotSequence = 1L, nextBeforeSequence = (long?)null })
            : CommandResult.Ok(run)), () => Array.Empty<AgentProfile>(), (_, _) => { }, embedded: true);
        try
        {
            session = null; durableConversationId = "control-chat"; durableConversationTitle = "Before";
            navigation = new(); navigationSessions = [new() { Id = "control-chat", Title = "Before", ProfileId = "lead" }];
            durableConversations["control-chat"] = new("control-chat", "Before", "lead", null, "control-run", WorkflowStatus.Running, DateTimeOffset.UnixEpoch) { TitleRevision = 3 };
            nativeChat = isolated; await isolated.OpenRunAsync("control-run");
            conversationControlFactory = id => new(id, (request, token) =>
            {
                uiCalls.Add(request);
                if (request.Operation == "conversations.rename")
                {
                    renameAttempts++;
                    if (disposedAfterRenameDispatch)
                    {
                        disposedRenameAttempts++;
                        return disposedRenameAttempts == 1
                            ? Task.FromException<CommandResult>(new ObjectDisposedException("fixture transport after rename dispatch"))
                            : Task.FromResult(CommandResult.Ok(new ConversationRenameResult("control-chat", "Recovered", 5)));
                    }
                    if (renameAttempts == 1) return Task.FromException<CommandResult>(new IOException("Fixture rename receipt lost"));
                    return Task.FromResult(CommandResult.Ok(new ConversationRenameResult("control-chat", "Renamed", 4)));
                }
                if (request.Operation == "conversations.compact")
                {
                    var value = request.Arguments.Deserialize<ConversationCompactionRequest>(CerebralJson.Options)!;
                    return Task.FromResult(CommandResult.Ok(new ConversationCompactionReceipt(value.RequestId,
                        value.ConversationId, value.ExpectedConversationRevision, DateTimeOffset.UtcNow)));
                }
                return uiCalls.Count == 1 ? uiReceipt.Task.WaitAsync(token) :
                    Task.FromResult(CommandResult.Ok(new WorkflowSteeringReceipt("ui-steer", "control-run", 2, DateTimeOffset.UtcNow)));
            });
            prompt.Text = "Original steering";
            var binding = PluginBinding();
            uiDispatch = desktopPluginHost!.SteerAsync(new(binding, "ui-steer", prompt.Text), deadline.Token);
            Check(NativeMutationPending && conversationControl?.Snapshot.Steering?.RunId == "control-run",
                "Plugin steering must enter durable control dispatch, not the legacy job route.");
            NewConversation();
            Check(PluginBinding() == binding && prompt.Text == "Original steering", "New chat must preserve a pending steering request.");
            await Reject(() => SelectSession("another", deadline.Token), "Selection cannot discard a pending steering receipt.");
            await Reject(() => { ConnectionChanged(); return Task.CompletedTask; }, "Changing service cannot discard a pending steering receipt.");
            prompt.Text = "New draft while waiting";
            uiReceipt.SetException(new IOException("Fixture steering receipt lost"));
            var unknown = await uiDispatch;
            Check(unknown.State == DesktopOperationState.Uncertain && ControlUncertain && !ControlPending, "Lost UI steering receipt must remain retained.");
            Check(ConversationActionsMenu().Items.OfType<MenuItem>().Any(x => AutomationProperties.GetAutomationId(x) == "RetryConversationAction"),
                "An uncertain action must expose an explicit retry command.");
            await Reject(() => SelectSession("another", deadline.Token), "Selection cannot discard uncertain steering.");
            await Steer();
            Check(uiCalls.Count == 2 && uiCalls[0].Arguments.GetRawText() == uiCalls[1].Arguments.GetRawText() &&
                prompt.Text == "New draft while waiting" && !ControlUncertain && conversationControl is null,
                "Steer retry must bypass input reinterpretation, preserve a newer draft, and release only after acceptance.");

            var stalePluginRename = await desktopPluginHost.RenameConversationAsync(
                binding with { Generation = "stale-generation" }, "Wrong service", deadline.Token);
            Check(stalePluginRename.State == DesktopOperationState.Rejected && renameAttempts == 0,
                "A stale plugin binding cannot dispatch a durable rename.");
            var pluginRename = await desktopPluginHost.RenameConversationAsync(binding, "Renamed", deadline.Token);
            Check(pluginRename.State == DesktopOperationState.Uncertain && pluginRename.RequestId is not null &&
                uiCalls[^1].Operation == "conversations.rename", "Plugin rename uses the guarded durable command and exposes an unconfirmed receipt.");
            Check(ControlUncertain && conversationControl?.Snapshot.Rename is { ExpectedTitleRevision: 3, Title: "Renamed" },
                "Rename must retain its exact title and CAS revision after uncertainty.");
            var beforeDuplicate = uiCalls.Count;
            var duplicate = await desktopPluginHost.RenameConversationAsync(binding, "Different", deadline.Token);
            Check(duplicate.State == DesktopOperationState.Uncertain && uiCalls.Count == beforeDuplicate &&
                conversationControl?.Snapshot.Rename?.Title == "Renamed", "Plugin retry cannot reinterpret or redispatch a retained uncertain rename.");
            NewConversation();
            Check(PluginBinding() == binding, "Uncertain rename must block navigation.");
            await RetryConversationControlAsync();
            Check(!ControlUncertain && renameAttempts == 2 &&
                uiCalls[^1].Arguments.GetRawText() == uiCalls[^2].Arguments.GetRawText() &&
                durableConversations["control-chat"].TitleRevision == 4 && durableConversationTitle == "Renamed" &&
                navigationSessions.Single().Title == "Renamed" && prompt.Text == "New draft while waiting",
                "Rename retry must update only title projections, keep composer contents, and retain exact payload.");
            ApplyConversationRename(new("control-chat", "Stale title", 3));
            Check(durableConversationTitle == "Renamed", "An older rename receipt cannot overwrite a newer title revision.");

            disposedAfterRenameDispatch = true;
            var disposedRename = await desktopPluginHost.RenameConversationAsync(binding, "Recovered", deadline.Token);
            Check(disposedRename.State == DesktopOperationState.Uncertain && disposedRename.RequestId is not null &&
                ControlUncertain && conversationControl?.Snapshot.Rename is { ExpectedTitleRevision: 4, Title: "Recovered" },
                "A disposed transport after dispatch retains the exact rename as uncertain, never pre-dispatch rejected.");
            var beforeDisposedDuplicate = uiCalls.Count;
            var disposedDuplicate = await desktopPluginHost.RenameConversationAsync(binding, "Different", deadline.Token);
            Check(disposedDuplicate.State == DesktopOperationState.Uncertain && uiCalls.Count == beforeDisposedDuplicate,
                "A second rename cannot replace the retained request after a disposed transport.");
            await RetryConversationControlAsync();
            Check(disposedRenameAttempts == 2 && !ControlUncertain &&
                uiCalls[^1].Arguments.GetRawText() == uiCalls[^2].Arguments.GetRawText() &&
                durableConversations["control-chat"].TitleRevision == 5 && durableConversationTitle == "Recovered",
                "The explicit retry uses the same request and projects only its matching receipt.");

            var beforeModalCalls = uiCalls.Count;
            conversationRenameEditor = _ => { pluginGeneration = Guid.NewGuid().ToString("N"); return "Stale editor"; };
            await Reject(() => RenameDurableConversationAsync("control-chat"), "Modal source changes must reject before rename dispatch.");
            Check(uiCalls.Count == beforeModalCalls && conversationControl is null, "Stale editor binding must not dispatch through its old service.");
            pluginGeneration = binding.Generation;
            run = run with { Status = WorkflowStatus.Completed, Revision = 3 };
            await CompactSession();
            var compactCall = uiCalls.Last();
            Check(compactCall.Operation == "conversations.compact" && compactCall.ProfileId is null &&
                compactCall.Arguments.GetProperty("conversationId").GetString() == "control-chat" &&
                compactCall.Arguments.GetProperty("expectedConversationRevision").GetInt64() == 1,
                "manual compaction is an owner-only one-time service request and never a fake user message");
            // UI eligibility only: the fake transport does not attest a live Coordinator
            // relation, Worker authority, installed definition selection or generation.
            Check(conversationControl is null && !ControlPending && !ControlUncertain,
                "Owner-message controls start only after the previous fixture controls settle.");
            var ownerCalls = new List<CommandRequest>();
            var ownerMode = "accept";
            var ownerTemplate = run;
            WorkflowRun OwnerRun(string id, string version) => ownerTemplate with
            {
                Id = id, Revision = 10, Status = WorkflowStatus.Waiting, Questions = null,
                Effect = null, CancelRequested = false,
                Submission = ownerTemplate.Submission with { RequestId = id, DefinitionVersion = version }
            };
            async Task ShowOwnerRun(WorkflowRun value)
            {
                run = value;
                messageEvent = messageEvent with { Id = "message-" + value.Id, TurnId = value.Id };
                await isolated.OpenRunAsync(value.Id);
            }
            conversationControlFactory = id => new(id, (request, token) =>
            {
                if (request.Operation != "jobs.workflow.owner-message") throw new InvalidOperationException("Unexpected owner fixture command.");
                ownerCalls.Add(request);
                var value = request.Arguments.Deserialize<WorkflowOwnerMessageRequest>(CerebralJson.Options)
                    ?? throw new InvalidDataException("Missing typed owner message.");
                if (ownerMode == "hold") return ownerPending!.Task.WaitAsync(token);
                return Task.FromResult(CommandResult.Ok(new WorkflowOwnerMessageReceipt(value.RequestId, value.RunId,
                    "event-" + value.RequestId, value.ExpectedRunRevision + 1, DateTimeOffset.UnixEpoch.AddSeconds(3))));
            });
            var legacyOwner = OwnerRun("owner-legacy-run", ConversationControlClient.ChatDefinitionVersion);
            await ShowOwnerRun(legacyOwner); prompt.Text = "Legacy owner reply";
            var legacyReply = await OwnerMessageNativeDesktopInput(new(binding, "owner-legacy", prompt.Text), deadline.Token);
            var legacyProjection = isolated.Snapshot!.Run!;
            Check(legacyReply.State == DesktopOperationState.Accepted && legacyReply.JobId == legacyOwner.Id && prompt.Text.Length == 0 &&
                ownerCalls.Single().ProfileId is null && ownerCalls[0].Arguments.GetProperty("expectedRunRevision").GetInt64() == legacyOwner.Revision,
                "The existing exact legacy edition still sends an owner-only reply to its actual waiting RID/revision.");
            var repairOwner = OwnerRun("owner-repair-run", StructuredRejectionRepairDefinitionVersion);
            await ShowOwnerRun(repairOwner); prompt.Text = "Repair edition owner reply";
            var repairReply = await OwnerMessageNativeDesktopInput(new(binding, "owner-repair", prompt.Text), deadline.Token);
            Check(repairReply.State == DesktopOperationState.Accepted && repairReply.JobId == repairOwner.Id && ownerCalls.Count == 2 &&
                ownerCalls[^1].ProfileId is null && ownerCalls[^1].Arguments.GetProperty("requestId").GetString() == "owner-repair" &&
                ownerCalls[^1].Arguments.GetProperty("runId").GetString() == repairOwner.Id && prompt.Text.Length == 0,
                "The exact repair edition retains the unchanged typed owner-message UI route.");
            foreach (var (edition, label) in new[]
            {
                (NormalMainChatDefinitionVersion, "generic"),
                (DetailedToolFeedbackDefinitionVersion, "detailed")
            })
            {
                var waitingOwner = OwnerRun("owner-" + label + "-run", edition);
                await ShowOwnerRun(waitingOwner);
                var requestId = "owner-" + label;
                var text = label + " edition owner reply";
                prompt.Text = text;
                var before = ownerCalls.Count;
                var reply = await OwnerMessageNativeDesktopInput(new(binding, requestId, text), deadline.Token);
                Check(reply.State == DesktopOperationState.Accepted && reply.RequestId == requestId && reply.JobId == waitingOwner.Id &&
                    ownerCalls.Count == before + 1 && ownerCalls[^1].ProfileId is null &&
                    ownerCalls[^1].Arguments.GetProperty("requestId").GetString() == requestId &&
                    ownerCalls[^1].Arguments.GetProperty("runId").GetString() == waitingOwner.Id &&
                    ownerCalls[^1].Arguments.GetProperty("expectedRunRevision").GetInt64() == waitingOwner.Revision &&
                    ownerCalls[^1].Arguments.GetProperty("text").GetString() == text,
                    "The exact " + label + " edition sends one owner-only reply with its original request/RID/revision/text.");
                Check(prompt.Text.Length == 0 && conversationControl is null && !ControlPending && !ControlUncertain,
                    "The matching " + label + " reply receipt clears only its unchanged draft and settles the control.");
            }
            await ShowOwnerRun(repairOwner);
            var retainedOld = new WorkflowConversationSubmission("pending-old-owner", "lead", ConversationControlClient.ChatDefinitionId,
                ConversationControlClient.ChatDefinitionVersion, "Retained old text", WorkflowContract.EmptyObject);
            Check(ResolveMainChatDefinitionVersion(null, legacyProjection, false, true) == ConversationControlClient.ChatDefinitionVersion &&
                ResolveMainChatDefinitionVersion(retainedOld, isolated.Snapshot!.Run, true, true) == retainedOld.DefinitionVersion,
                "New UI eligibility never retargets an accepted legacy run or retained old submission to another edition.");

            ownerMode = "hold"; ownerPending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            prompt.Text = "Retain exact repair owner reply";
            ownerDispatch = OwnerMessageNativeDesktopInput(new(binding, "owner-retained", prompt.Text), deadline.Token);
            var retainedOwner = conversationControl?.Snapshot.OwnerMessage;
            Check(ControlPending && retainedOwner is { RequestId: "owner-retained" } && retainedOwner.RunId == repairOwner.Id &&
                retainedOwner.ExpectedRunRevision == repairOwner.Revision && retainedOwner.Text == prompt.Text,
                "Owner input reserves the exact request/RID/revision/text while its receipt is pending.");
            var beforePendingReply = ownerCalls.Count;
            var pendingReply = await OwnerMessageNativeDesktopInput(new(binding, "owner-concurrent", "Different pending input"), deadline.Token);
            Check(pendingReply.State == DesktopOperationState.Rejected && ownerCalls.Count == beforePendingReply,
                "A concurrent owner reply cannot replace or dispatch beside the pending original.");
            prompt.Text = "New draft typed while owner acceptance waits";
            ownerPending.SetException(new IOException("Controlled owner receipt loss"));
            var lostOwner = await ownerDispatch;
            Check(lostOwner.State == DesktopOperationState.Uncertain && ControlUncertain && !ControlPending &&
                conversationControl!.Snapshot.OwnerMessage == retainedOwner && prompt.Text == "New draft typed while owner acceptance waits",
                "Lost owner receipt keeps exact uncertainty and the newer editable draft.");
            var changedOwner = await OwnerMessageNativeDesktopInput(new(binding, "owner-retained", "Changed retained text"), deadline.Token);
            Check(changedOwner.State == DesktopOperationState.Rejected && ownerCalls.Count == beforePendingReply &&
                conversationControl!.Snapshot.OwnerMessage == retainedOwner,
                "An uncertain owner retry cannot reinterpret the retained text or create another request.");
            await ShowOwnerRun(repairOwner with { Status = WorkflowStatus.Completed, Revision = repairOwner.Revision + 1 });
            ownerMode = "accept";
            await RetryConversationControlAsync();
            Check(ownerCalls.Count == beforePendingReply + 1 && ownerCalls[^1].Arguments.GetRawText() == ownerCalls[^2].Arguments.GetRawText() &&
                ownerCalls[^1].ProfileId is null && ownerCalls[^1].Arguments.GetProperty("runId").GetString() == repairOwner.Id &&
                ownerCalls[^1].Arguments.GetProperty("expectedRunRevision").GetInt64() == repairOwner.Revision &&
                !ControlUncertain && conversationControl is null && prompt.Text == "New draft typed while owner acceptance waits",
                "Explicit retry remains exact after the saved run advances, with no new eligibility interpretation or draft clearing.");

            var negatives = new[]
            {
                OwnerRun("owner-unsupported-generic", "1.0.2-generic-context.2"),
                OwnerRun("owner-unsupported-detailed", "1.0.3-tool-context.2"),
                OwnerRun("owner-forged-edition", "1.0.9-structured-rejection-repair.2"),
                OwnerRun("owner-foreign-definition", StructuredRejectionRepairDefinitionVersion) with
                    { Submission = repairOwner.Submission with { RequestId = "owner-foreign-definition", DefinitionId = "fixture:foreign" } },
                OwnerRun("owner-question", StructuredRejectionRepairDefinitionVersion) with
                    { Questions = new("owner-question-set", 1, [new("q", "Answer the current question")], new Dictionary<string, string>()) },
                OwnerRun("owner-effect-unknown", StructuredRejectionRepairDefinitionVersion) with
                    { Effect = new("owner-effect", "fixture:effect", 1, WorkflowContract.EmptyObject, WorkflowReplayPolicy.Never, WorkflowEffectState.Unknown) },
                OwnerRun("owner-cancelled", StructuredRejectionRepairDefinitionVersion) with { CancelRequested = true },
                OwnerRun("owner-running", StructuredRejectionRepairDefinitionVersion) with { Status = WorkflowStatus.Running },
                OwnerRun("owner-generic-running", NormalMainChatDefinitionVersion) with { Status = WorkflowStatus.Running },
                OwnerRun("owner-detailed-question", DetailedToolFeedbackDefinitionVersion) with
                    { Questions = new("owner-detailed-question-set", 1, [new("q", "Answer the current question")], new Dictionary<string, string>()) }
            };
            foreach (var negative in negatives)
            {
                await ShowOwnerRun(negative); prompt.Text = "KEEP REFUSED OWNER DRAFT";
                var before = ownerCalls.Count;
                var refusedOwner = await OwnerMessageNativeDesktopInput(new(binding, "reply-" + negative.Id, prompt.Text), deadline.Token);
                Check(refusedOwner.State == DesktopOperationState.Rejected && ownerCalls.Count == before &&
                    conversationControl is null && prompt.Text == "KEEP REFUSED OWNER DRAFT",
                    "Wrong edition/definition or an ineligible wait/question/effect/cancel state refuses before owner transport: " + negative.Id);
            }
            await ShowOwnerRun(repairOwner with { Revision = 20 });
            var beforeStaleOwner = ownerCalls.Count;
            var staleOwner = await OwnerMessageNativeDesktopInput(new(binding with { Generation = "stale-owner-view" }, "owner-stale", "Wrong view"), deadline.Token);
            Check(staleOwner.State == DesktopOperationState.Rejected && ownerCalls.Count == beforeStaleOwner,
                "A stale view cannot dispatch an owner message even for the exact eligible repair edition.");

            ownerMode = "hold"; ownerPending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            prompt.Text = "Original late owner reply";
            ownerDispatch = OwnerMessageNativeDesktopInput(new(binding, "owner-late", prompt.Text), deadline.Token);
            var lateRequest = conversationControl!.Snapshot.OwnerMessage!;
            prompt.Text = "Preserve newer draft after view change";
            pluginGeneration = Guid.NewGuid().ToString("N");
            ownerPending.SetResult(CommandResult.Ok(new WorkflowOwnerMessageReceipt(lateRequest.RequestId, lateRequest.RunId,
                "event-owner-late", lateRequest.ExpectedRunRevision + 1, DateTimeOffset.UnixEpoch.AddSeconds(4))));
            var lateOwner = await ownerDispatch;
            Check(lateOwner.State == DesktopOperationState.Accepted && lateOwner.RequestId == lateRequest.RequestId && lateOwner.JobId == lateRequest.RunId &&
                prompt.Text == "Preserve newer draft after view change" && PluginBinding() != binding && conversationControl is null,
                "A known late receipt retains its original identity but cannot clear or retarget the new view's draft.");
            pluginGeneration = binding.Generation;

            var repairDescriptor = new WorkflowDefinitionDescriptor(ConversationControlClient.ChatDefinitionId,
                StructuredRejectionRepairDefinitionVersion, "Controlled repair declaration", CerebralJson.Element(new { type = "object" }), []);
            JsonElement RepairCatalog(bool present = true) => CerebralJson.Element(new { contract = WorkflowContract.Id,
                version = WorkflowContract.Version, workflows = new[] { new { id = ConversationControlClient.ChatDefinitionId,
                    version = present ? StructuredRejectionRepairDefinitionVersion : NormalMainChatDefinitionVersion, description = "Controlled declaration" } } });
            JsonElement RepairDescription(params WorkflowDefinitionDescriptor[] definitions) => CerebralJson.Element(new
                { contract = WorkflowContract.Id, version = WorkflowContract.Version, definitions });
            var discoveryCalls = new List<CommandRequest>();
            Task<CommandResult> DiscoverRepair(CommandRequest request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); discoveryCalls.Add(request);
                return Task.FromResult(CommandResult.Ok(request.Operation switch
                {
                    "sdk.discover" => RepairCatalog(),
                    "sdk.describe" => RepairDescription(repairDescriptor),
                    _ => throw new InvalidOperationException("Unexpected exact repair discovery operation.")
                }));
            }
            var exactRepair = await DiscoverMainExactWorkflowAsync(DiscoverRepair, ConversationControlClient.ChatDefinitionId,
                StructuredRejectionRepairDefinitionVersion, [], () => true, deadline.Token);
            Check(exactRepair.Version == StructuredRejectionRepairDefinitionVersion && discoveryCalls.Count == 2 &&
                discoveryCalls[0].Operation == "sdk.discover" && discoveryCalls[1].Operation == "sdk.describe" &&
                discoveryCalls[1].Arguments.GetProperty("id").GetString() == ConversationControlClient.ChatDefinitionId && discoveryCalls.All(x => x.ProfileId is null),
                "Exact discovery uses the existing catalog/describe owner route; this synthetic declaration is not backend drift qualification.");
            await Reject(() => DiscoverMainExactWorkflowAsync((request, _) => Task.FromResult(CommandResult.Ok(
                request.Operation == "sdk.discover" ? RepairCatalog(false) : RepairDescription(repairDescriptor))),
                ConversationControlClient.ChatDefinitionId, StructuredRejectionRepairDefinitionVersion, [], () => true, deadline.Token),
                "A catalog without the exact repair edition cannot fall back to the normal edition.");
            await Reject(() => DiscoverMainExactWorkflowAsync((request, _) => Task.FromResult(CommandResult.Ok(
                request.Operation == "sdk.discover" ? RepairCatalog() : RepairDescription(repairDescriptor with { Version = NormalMainChatDefinitionVersion }))),
                ConversationControlClient.ChatDefinitionId, StructuredRejectionRepairDefinitionVersion, [], () => true, deadline.Token),
                "A changed sdk.describe edition must refuse without retargeting the request.");
            await Reject(() => DiscoverMainExactWorkflowAsync((request, _) => Task.FromResult(CommandResult.Ok(
                request.Operation == "sdk.discover" ? RepairCatalog() : RepairDescription(repairDescriptor, repairDescriptor))),
                ConversationControlClient.ChatDefinitionId, StructuredRejectionRepairDefinitionVersion, [], () => true, deadline.Token),
                "Duplicate exact repair declarations must remain ambiguous.");
            var discoveryCurrent = true; var staleDiscoveryCalls = 0;
            await Reject(() => DiscoverMainExactWorkflowAsync((_, _) =>
                { staleDiscoveryCalls++; discoveryCurrent = false; return Task.FromResult(CommandResult.Ok(RepairCatalog())); },
                ConversationControlClient.ChatDefinitionId, StructuredRejectionRepairDefinitionVersion, [], () => discoveryCurrent, deadline.Token),
                "Currentness lost during discovery prevents a subsequent describe or admission.");
            Check(staleDiscoveryCalls == 1, "A changed discovery binding stops before another service read.");

            Console.WriteLine(JsonSerializer.Serialize(new { success = true, conversationControlChecks = checks,
                evidence = "deterministic captured transport and active WPF dispatcher", serviceCommandsExecuted = false, networkUsed = false, windowShown = false }));
            return checks;
        }
        finally
        {
            deadline.Cancel(); uiReceipt.TrySetCanceled(); ownerPending?.TrySetCanceled();
            if (uiDispatch is not null) { try { await uiDispatch; } catch (Exception) { } }
            if (ownerDispatch is not null) { try { await ownerDispatch; } catch (Exception) { } }
            conversationControl = null; conversationControlPreparing = false; conversationControlBinding = null;
            conversationControlTransport?.Dispose(); conversationControlTransport = null;
            conversationControlFactory = originalFactory; conversationRenameEditor = originalEditor; pendingSteering = originalPendingSteering;
            nativeChat = originalWorkspace; session = originalSession; durableConversationId = originalId;
            durableConversationTitle = originalTitle; pluginGeneration = originalGeneration; prompt.Text = originalPrompt; sessionHeading.Text = originalHeading;
            navigation = originalNavigation; navigationSessions = originalSessions;
            if (originalSummary is null) durableConversations.Remove("control-chat"); else durableConversations["control-chat"] = originalSummary;
        }
    }
}
