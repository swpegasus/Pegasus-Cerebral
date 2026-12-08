using System.Text.Json;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Desktop.Plugins;
using GoalPlugin = Cerebral.GoalCardPlugin.GoalCardPlugin;
using PlanningPlugin = Cerebral.PlanningPlugin.Native.PlanningDesktopPlugin;

namespace Cerebral.PlanningPlugin.Native.Tests;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; var exit = 1;
        _ = app.Dispatcher.InvokeAsync(async () =>
        {
            try { await Run(); exit = 0; } catch (Exception error) { Console.Error.WriteLine(error); } finally { app.Shutdown(); }
        });
        app.Run(); return exit;
    }
    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var nested in Walk(child)) yield return nested;
    }
    private static T Find<T>(DependencyObject root, string id) where T : DependencyObject =>
        Walk(root).OfType<T>().Single(item => AutomationProperties.GetAutomationId(item) == id);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static string Texts(DependencyObject root) => string.Join("\n", Walk(root).OfType<TextBlock>().Select(t => t.Text));
    private static async Task Run()
    {
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
        void Manifest(string file, IDesktopMountPlugin plugin, bool optional)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file)));
            var root = document.RootElement;
            Check(root.GetProperty("schemaVersion").GetInt32() == 4 && root.GetProperty("requiredHostFacets").EnumerateArray()
                .Select(x => x.GetString()).ToHashSet().SetEquals([DesktopFeatureInputContractV1.RequiredHostFacet, DesktopPluginFeatureContractV1.RequiredHostFacet]),
                "Native manifest declares both actual SDK facets.");
            var declared = root.GetProperty("featureRequirements").Deserialize<DesktopPluginFeatureRequirementV1[]>(Json)!;
            var actions = plugin.MountContributions.OfType<DesktopMountFeatureInputAction>().ToArray();
            Check(declared.Length == actions.Length && actions.All(a => declared.Contains(a.Requirement)) && declared.All(r => r.Optional == optional),
                "Actual source-linked operation/schema digests and required/optional declarations match manifests.");
        }
        using var native = new global::Cerebral.PlanningPlugin.Native.PlanningDesktopPlugin();
        Manifest("planning-native-manifest.json", native, false);
        var host = new FakeHost(native);
        native.Initialize(host);
        var view = native.MountContributions.OfType<DesktopMountView>().Single().CreateView();
        Check(host.Stages == 0 && host.Submissions == 0 && host.ServiceReads == 0, "Opening Planning neither stages nor dispatches nor queries a provider.");
        Click(Find<Button>(view, "PlanningPrepareBrowse"));
        Check(host.Stages == 1 && host.State("browse-plans").Draft!.Arguments.GetProperty("limit").GetInt32() == 8,
            "Explicit browse prepares default8 data only.");
        Find<TextBox>(view, "PlanningPageLimit").Text = "33"; Click(Find<Button>(view, "PlanningPrepareBrowse"));
        Check(host.Stages == 1, "Invalid page size refuses before a replacement.");
        Find<TextBox>(view, "PlanningPageLimit").Text = "32"; Click(Find<Button>(view, "PlanningPrepareBrowse"));
        Check(host.State("browse-plans").Draft!.Arguments.GetProperty("limit").GetInt32() == 32, "Maximum32 prepares exact input.");
        var page = new CerebralTaskPage("coordinator", "tasks", [Plan("plan", full: false, revision: 7)], "next-cursor", true, false, 8);
        host.Result("browse-plans", page);
        var list = Find<ListBox>(view, "PlanningPlanList");
        Check(list.Items.Count == 1 && Texts(view).Contains("previews; full records have not been read", StringComparison.Ordinal) &&
            Texts(view).Contains("coverage is incomplete", StringComparison.Ordinal), "Confirmed list shows preview/completeness truth.");
        list.SelectedIndex = 0;
        Click(Find<Button>(view, "PlanningPrepareRead"));
        var coordinate = host.State("read-plan").Draft!.Arguments.GetProperty("task");
        Check(coordinate.GetProperty("recordId").GetString() == "plan" && coordinate.GetProperty("revision").GetInt64() == 7,
            "Selected preview prepares the exact coordinate/revision, never latest.");
        host.Result("read-plan", new CerebralTaskRead("coordinator", Plan("plan", true, 7), true));
        Check(Texts(view).Contains("Exact revision 7 · full record loaded", StringComparison.Ordinal) && Texts(view).Contains("Explicit full content", StringComparison.Ordinal),
            "Exact full original plan is displayed.");
        host.Result("read-plan", new CerebralTaskRead("coordinator", Plan("plan", true, 8), true));
        Check(Texts(view).Contains("No usable full plan result", StringComparison.Ordinal), "Wrong exact revision does not become a latest read.");
        host.Result("browse-plans", page with { Items = [] });
        Check(list.Items.Count == 0 && Find<Button>(view, "PlanningPrepareNext").IsEnabled &&
            Texts(view).Contains("even if this filtered page is empty", StringComparison.Ordinal), "Empty page preserves cursor/partial semantics.");
        Click(Find<Button>(view, "PlanningPrepareNext"));
        Check(host.State("browse-plans").Draft!.Arguments.GetProperty("afterTaskId").GetString() == "next-cursor", "Next-page preparation preserves exact cursor.");
        var before = host.Stages;
        host.Result("browse-plans", page, status: "result-unusable");
        Check(list.Items.Count == 0 && !Find<Button>(view, "PlanningPrepareNext").IsEnabled && host.Stages == before,
            "Unusable original output is not parsed or automatically replayed.");
        host.Result("browse-plans", page, status: "unknown");
        Check(Texts(view).Contains("unresolved", StringComparison.Ordinal) && host.Stages == before, "Unknown is visible without resend.");
        Find<TextBox>(view, "PlanningCreateTitle").Text = "Explicit plan";
        Find<TextBox>(view, "PlanningCreateContent").Text = "User content";
        Click(Find<Button>(view, "PlanningPrepareCreate"));
        Check(host.Stages == before, "Missing criteria refuses before staging.");
        Find<TextBox>(view, "PlanningCreateCriteria").Text = "Explicit acceptance";
        Click(Find<Button>(view, "PlanningPrepareCreate"));
        var createdInput = host.State("create-plan").Draft!.Arguments;
        Check(createdInput.GetProperty("content").GetString() == "User content" && !createdInput.TryGetProperty("task", out _) &&
            !createdInput.TryGetProperty("requestId", out _) && !createdInput.TryGetProperty("goalSelection", out _),
            "Create stages only explicit domain inputs, no reserved IDs or implied goal.");
        host.Result("create-plan", new CerebralTaskWorkflowReceipt(new("tasks", "task", "created-plan", 1), "pending", null, null, false));
        Check(Texts(view).Contains("task review has not been accepted", StringComparison.Ordinal), "Created pending Accepted=false is not host refusal.");
        var originalHash = host.State("create-plan").Original!.Proposal.ProposalSha256;
        host.Change("another-chat");
        Check(Find<TextBox>(view, "PlanningCreateContent").Text.Length == 0 && host.Stored("create-plan").Original!.Proposal.ProposalSha256 == originalHash,
            "Chat switch clears private form display without erasing original host identity.");
        Check(host.Submissions == 0 && host.ServiceReads == 0, "All Planning view actions remained DATA only, no service-command fallback.");
        native.Dispose(); var reads = host.Reads; host.Emit("browse-plans");
        Check(host.Reads == reads, "Native disposal unsubscribes view notification reads.");

        using var goal = new GoalPlugin(); Manifest("goal-card-manifest.json", goal, true);
        var goalHost = new FakeHost(goal) { Missing = true };
        goal.Initialize(goalHost);
        var goalView = (Expander)goal.MountContributions.OfType<DesktopMountView>().Single().CreateView();
        goalView.IsExpanded = true;
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(goalHost.ServiceReads == 1 && Texts(goalView).Contains("Original café goal", StringComparison.Ordinal) &&
            Texts(goalView).Contains("Earlier messages remain", StringComparison.Ordinal), "Optional missing Planning preserves journal baseline and omission truth.");
        Check(goal.MountContributions.OfType<DesktopMountAction>().Single().Descriptor.Id == "show-goal", "Original Goal popout action remains.");
        var readsBeforeSelection = goalHost.ServiceReads;
        Click(Find<Button>(goalView, "GoalSelectEntry-10"));
        Check(goalHost.ServiceReads == readsBeforeSelection && Texts(goalView).Contains("Selected journal entry 10", StringComparison.Ordinal),
            "Opening the nested plan form preserves the selected entry without refreshing the outer journal card.");
        Check(goalHost.Stages == 0 && Find<TextBox>(goalView, "PlanningCreateTitle").Text.Length == 0 &&
            Find<TextBox>(goalView, "PlanningCreateContent").Text.Length == 0 && Find<TextBox>(goalView, "PlanningCreateCriteria").Text.Length == 0,
            "Selecting one displayed update copies no content/criteria and creates nothing.");
        Find<TextBox>(goalView, "PlanningCreateTitle").Text = "User plan"; Find<TextBox>(goalView, "PlanningCreateContent").Text = "User-authored content";
        Find<TextBox>(goalView, "PlanningCreateCriteria").Text = "User acceptance"; Click(Find<Button>(goalView, "PlanningPrepareCreate"));
        var selected = goalHost.State("create-plan").Draft!.Arguments.GetProperty("goalSelection");
        Check(selected.GetProperty("sequence").GetInt64() == 10 && selected.GetProperty("journalRevision").GetInt64() == 20 &&
            selected.GetProperty("eventId").GetString() == "update-10" && selected.GetProperty("runId").GetString() == "goal-run" &&
            selected.GetProperty("visibleText").GetString() == "Keep source." && selected.GetProperty("truncated").GetBoolean(),
            "Exact one displayed entry coordinates/revision/excerpt/truncation are preserved.");
        Check(goalHost.State("create-plan").Draft!.Arguments.GetProperty("content").GetString() == "User-authored content" &&
            Texts(goalView).Contains("missing", StringComparison.OrdinalIgnoreCase) && !goalHost.State("create-plan").CanCommitDraft,
            "Optional missing provider leaves data preparation honest and host commitment disabled.");
        Click(Find<Button>(goalView, "ConversationGoalCorrection"));
        Check(goalHost.DraftUpdates == 1 && goalHost.GetDraft().Text == "Unsent text\n\nGoal correction: " && goalHost.Submissions == 0,
            "Baseline correction preserves draft and never submits.");
        var staleSelection = Find<Button>(goalView, "GoalSelectEntry-10"); var staged = goalHost.Stages;
        goalHost.Change("goal-other"); Click(staleSelection);
        Check(goalHost.Stages == staged && goalHost.Stored("create-plan").Draft!.Arguments.GetProperty("goalSelection").GetProperty("conversationId").GetString() == "chat",
            "Old displayed selection cannot retarget a staged reference into another chat.");
        goal.Dispose(); reads = goalHost.Reads; goalHost.Emit("create-plan");
        Check(goalHost.Reads == reads && goalHost.Submissions == 0, "Goal optional form disposal keeps no receipt polling/dispatch callback.");
        Console.WriteLine($"PASS {checks} Planning native view checks (unshown WPF/fake scoped host/synthetic receipts; no physical input/pipe/provider/installed proof).");
    }
    private static CerebralTaskView Plan(string id, bool full, long revision) => new(new("tasks", "task", id, revision),
        "Plan title", full ? "Explicit full content" : null, "project", id, "coordinator-chat", null, "plan", 0,
        "pending", null, null, null, full ? "Explicit acceptance" : null, [], full);

    private sealed class FakeHost : IDesktopPluginHost, IDesktopFeatureInputHostV1, IDesktopServiceHost
    {
        private readonly Dictionary<string, DesktopPluginFeatureRequirementV1> requirements;
        private readonly Dictionary<string, DesktopFeatureInputStateV1> states = new(StringComparer.Ordinal);
        private DesktopConversationBinding binding = new("generation", "chat");
        private DesktopDraftSnapshot draft;
        public bool Missing;
        public int Stages, Submissions, ServiceReads, Reads, DraftUpdates;
        public FakeHost(IDesktopMountPlugin plugin)
        {
            requirements = plugin.MountContributions.OfType<DesktopMountFeatureInputAction>().ToDictionary(a => a.Descriptor.Id, a => a.Requirement, StringComparer.Ordinal);
            draft = new(binding, 0, "Unsent text");
        }
        public event EventHandler<DesktopConversationChangedEventArgs>? ConversationChanged;
        public event EventHandler<DesktopLeadMessageEventArgs>? LeadMessageCommitted { add { } remove { } }
        public event EventHandler<DesktopFeatureInputChangedEventArgs>? FeatureInputChanged;
        public DesktopConversationSnapshot GetConversation() => new(binding, "Fake chat", null, null, false);
        public DesktopDraftSnapshot GetDraft() => draft;
        public DesktopFeatureInputStateV1 Stored(string op) => states[op];
        public DesktopFeatureInputStateV1 State(string op) => ReadFeatureInput(DesktopMountSlots.WorkspaceActions, op, binding);
        public DesktopFeatureInputStateV1 ReadFeatureInput(string slot, string actionId, DesktopConversationBinding expected)
        {
            Reads++; if (expected != binding || !requirements.ContainsKey(actionId) || slot != DesktopMountSlots.WorkspaceActions) throw new InvalidOperationException("Stale fake host read.");
            if (!states.TryGetValue(actionId, out var state)) state = new(slot, actionId, 0, null, null, false, "Prepare inputs explicitly.");
            var visibleDraft = state.Draft?.Binding == binding ? state.Draft : null;
            var original = state.Original?.Proposal.ExpectedChat.ConversationId == binding.SessionId ? state.Original : null;
            return state with { Draft = visibleDraft, Original = original, CanCommitDraft = !Missing && visibleDraft is not null && original?.Pending != true,
                Reason = Missing ? "Planning provider is missing. Install a compatible provider; journal and corrections remain available." : state.Reason };
        }
        public DesktopFeatureInputStateV1 ReplaceFeatureInput(DesktopFeatureInputUpdateV1 update)
        {
            var prior = ReadFeatureInput(update.Slot, update.ActionId, update.Binding);
            if (update.ExpectedRevision != prior.Revision) throw new InvalidOperationException("Stale fake host CAS.");
            var stored = states.GetValueOrDefault(update.ActionId) ?? prior;
            Stages++; states[update.ActionId] = stored with { Revision = prior.Revision + 1,
                Draft = new(prior.Revision + 1, binding, update.Summary, update.Arguments.Clone()) };
            Emit(update.ActionId); return State(update.ActionId);
        }
        public void Emit(string op) => FeatureInputChanged?.Invoke(this, new(DesktopMountSlots.WorkspaceActions, op, states.GetValueOrDefault(op)?.Revision ?? 0));
        public void Result(string op, object nativeResult, string status = "succeeded")
        {
            var state = states[op]; var args = state.Draft!.Arguments;
            var proposal = new DesktopPluginFeatureProposalV1(1, "synthetic-" + op, "", new(binding.Generation, binding.SessionId!), requirements[op], args.Clone());
            proposal = proposal with { ProposalSha256 = DesktopPluginFeatureContractV1.ComputeProposalSha256(proposal) };
            var admission = new DesktopPluginFeatureAdmissionV1("original-rid", "original-run", "original-effect", new string('a', 64),
                "service", "pegasus.planning", "0.1.0", "generation", requirements[op].Operation);
            var child = new { kind = "original-receipt", intentKey = "child-intent", proposalSha256 = new string('b', 64), status = "succeeded", code = "fixture",
                summary = "Synthetic child", originalOutcome = "succeeded", admission = new PluginFeatureAdmissionV1("child-rid", "child-run", "child-effect", new string('c', 64),
                    "host", "cerebral.host", "1.4.0", "child-generation", CerebralTaskWorkflowOperationContract.Operation) };
            var envelope = JsonSerializer.SerializeToNode(new { result = nativeResult, childObservation = child }, Json)!.AsObject();
            if (args.TryGetProperty("goalSelection", out var selected)) envelope["goalSelection"] = System.Text.Json.Nodes.JsonNode.Parse(selected.GetRawText());
            var receipt = new DesktopPluginFeatureReceiptV1(1, proposal.IntentKey, proposal.ProposalSha256, status, "fixture", "Synthetic original Planning result.", admission,
                status == "succeeded" ? new(JsonSerializer.SerializeToElement(envelope), requirements[op].Operation.OutputSchemaSha256, true, true, false) : null)
            { OriginalOutcome = status == "unknown" ? "unknown" : "succeeded" };
            states[op] = state with { Original = new(state.Draft.Revision, proposal, receipt, status == "unknown") }; Emit(op);
        }
        public void Change(string id)
        { binding = new("generation-" + id, id); draft = new(binding, 0, ""); ConversationChanged?.Invoke(this, new(GetConversation())); }
        public Task<DesktopServiceCommandResult> ExecuteServiceCommandAsync(string operation, object arguments, CancellationToken cancellationToken = default)
        {
            if (operation != "conversations.goal") throw new InvalidOperationException("No service invocation fallback is permitted.");
            ServiceReads++;
            return Task.FromResult(new DesktopServiceCommandResult(true, JsonSerializer.SerializeToElement(new { conversationId = binding.SessionId, revision = 20,
                original = new { eventId = "original", runId = "goal-run", sequence = 1, text = "Original café goal", truncated = false, steering = false, createdAt = DateTimeOffset.UtcNow },
                laterInstructions = Enumerable.Range(3, 8).Select(seq => new { eventId = "update-" + seq, runId = "goal-run", sequence = seq,
                    text = seq == 10 ? "Keep source." : "Update " + seq, truncated = seq == 10, steering = seq == 10, createdAt = DateTimeOffset.UtcNow }).ToArray(), hasOlderInstructions = true }, Json)));
        }
        public Task<DesktopOperationResult> ReplaceDraftAsync(DesktopDraftUpdate update, CancellationToken cancellationToken = default)
        { if (update.Binding != binding || update.ExpectedRevision != draft.Revision) throw new InvalidOperationException("Stale draft."); DraftUpdates++; draft = new(binding, draft.Revision + 1, update.Text); return Task.FromResult(new DesktopOperationResult(DesktopOperationState.Completed)); }
        public Task<DesktopOperationResult> SubmitAsync(DesktopSubmission submission, CancellationToken cancellationToken = default) { Submissions++; throw new InvalidOperationException("No submission allowed."); }
        public Task<DesktopOperationResult> SteerAsync(DesktopSubmission submission, CancellationToken cancellationToken = default) { Submissions++; throw new InvalidOperationException("No steering allowed."); }
        public Task<DesktopOperationResult> StopAsync(DesktopConversationBinding binding, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No stopping allowed.");
        public void DismissInputGuidance() { }
        public void ReportStatus(string text) { }
        public void RefreshPresentation() { }
    }
}
