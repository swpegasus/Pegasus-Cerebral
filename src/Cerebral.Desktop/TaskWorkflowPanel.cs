using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Contracts.Collaboration;

namespace Cerebral.Desktop;

/// <summary>Bounded native projection over owner-routed task operations. No task ledger, scheduler or execution authority.</summary>
public sealed class TaskWorkflowPanel : Grid
{
    private readonly Func<CancellationToken, Task<CerebralAgentInstancePage>> readInstances;
    private readonly Func<string, string, string?, CancellationToken, Task<CerebralTaskPage>> readPage;
    private readonly Func<string, CerebralTaskCoordinate, CancellationToken, Task<CerebralTaskRead>> readTask;
    private readonly Action<CerebralTaskView, string> draftRequest;
    private readonly Func<bool> current;
    private readonly CancellationToken token;
    private readonly TreeView tree = new() { MinHeight = 100, MaxHeight = 360 };
    private readonly TextBlock status = Ui.Text("Refresh to read nested tasks for this Main.", 12, Ui.Muted);
    private readonly TextBlock details = Ui.Text("Select a task to load its exact saved revision.", 12);
    private readonly TextBlock instances = Ui.Text("", 12, Ui.Muted);
    private readonly TextBox note = Ui.Input(multiline: true);
    private readonly Button more, request, refresh;
    private readonly Dictionary<string, CerebralTaskView> rows = new(StringComparer.Ordinal);
    private CerebralAgentInstancePage? owner;
    private CerebralTaskView? selectedFull;
    private string? cursor;
    private bool complete, busy;
    private long generation;
    private readonly Func<CerebralTaskCheckpointListRequest, CancellationToken, Task<CerebralTaskCheckpointPage>>? readCheckpoints;
    private readonly Func<CerebralTaskProgressReadRequest, CancellationToken, Task<CerebralTaskProgressResult>>? readProgress;
    private readonly ComboBox checkpointChoices = new() { MaxDropDownHeight = 240, MinWidth = 180 };
    private readonly TextBlock progressStatus = Ui.Text("Select and exact-load a plan to compare saved progress.", 12, Ui.Muted);
    private readonly TextBlock progressSummary = Ui.Text("", 12);
    private readonly ListBox progressRows = new() { MaxHeight = 220 };
    private readonly List<CerebralTaskProgressItem> comparedItems = [];
    private Button checkpointRefresh = null!, checkpointOlder = null!, compare = null!, progressMore = null!;
    private long progressGeneration;
    private long? checkpointBefore, checkpointThrough;
    private CerebralTaskProgressResult? comparison;
    private CerebralTaskCoordinate? comparisonPlan, comparisonBaseline;
    private bool progressBusy, progressAvailable;
    private int progressPages;

    public TaskWorkflowPanel(Func<CancellationToken, Task<CerebralAgentInstancePage>> readInstances,
        Func<string, string, string?, CancellationToken, Task<CerebralTaskPage>> readPage,
        Func<string, CerebralTaskCoordinate, CancellationToken, Task<CerebralTaskRead>> readTask,
        Action<CerebralTaskView, string> draftRequest, Func<bool> current, CancellationToken token,
        Func<CerebralTaskCheckpointListRequest, CancellationToken, Task<CerebralTaskCheckpointPage>>? readCheckpoints = null,
        Func<CerebralTaskProgressReadRequest, CancellationToken, Task<CerebralTaskProgressResult>>? readProgress = null)
    {
        this.readInstances = readInstances; this.readPage = readPage; this.readTask = readTask;
        this.draftRequest = draftRequest; this.current = current; this.token = token;
        this.readCheckpoints = readCheckpoints; this.readProgress = readProgress;
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        var top = new StackPanel();
        refresh = Ui.Button("Refresh nested tasks", () => _ = RefreshAsync());
        more = Ui.Button("Load more tasks", () => _ = LoadAsync(true));
        top.Children.Add(Ui.Bar(refresh, more)); top.Children.Add(status); top.Children.Add(instances);
        instances.TextWrapping = TextWrapping.Wrap;
        status.TextWrapping = TextWrapping.Wrap;
        Children.Add(top); Grid.SetRow(tree, 1); Children.Add(tree);
        var bottom = new StackPanel { Margin = new Thickness(8) };
        details.TextWrapping = TextWrapping.Wrap;
        bottom.Children.Add(new ScrollViewer { Content = details, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        bottom.Children.Add(CreateProgressControls());
        note.MaxLength = 2000; note.MinHeight = 48; note.MaxHeight = 100;
        bottom.Children.Add(Ui.Text("Optional user request to Main (draft only). Task mutation controls are not provided in this panel; Coordinator reviews use the typed workflow independently.", 12, Ui.Muted));
        bottom.Children.Add(note);
        request = Ui.Button("Draft request in Main", Draft);
        bottom.Children.Add(request); Grid.SetRow(bottom, 2); Children.Add(bottom);
        AutomationProperties.SetAutomationId(this, "TaskWorkflowPanel");
        AutomationProperties.SetAutomationId(tree, "TaskWorkflowTree");
        AutomationProperties.SetAutomationId(details, "TaskWorkflowExactDetails");
        AutomationProperties.SetAutomationId(note, "TaskWorkflowRequestNote");
        AutomationProperties.SetAutomationId(request, "TaskWorkflowDraftRequest");
        tree.SelectedItemChanged += (_, _) => _ = SelectAsync();
        note.TextChanged += (_, _) => UpdateButtons();
        Unloaded += (_, _) => { generation++; selectedFull = null; ResetProgressSelection(); UpdateButtons(); };
        UpdateButtons();
    }

    public void Invalidate()
    {
        Dispatcher.VerifyAccess(); generation++; selectedFull = null; ResetProgressSelection();
        owner = null; cursor = null; complete = false; rows.Clear(); tree.Items.Clear();
        status.Text = "Nested tasks are unavailable for this Main or connection. Saved task records remain below.";
        details.Text = "Refresh after selecting a connected Main."; UpdateButtons();
    }

    public Task RefreshAsync() => LoadAsync(false);
    public bool HasRequestDraft => note.Text.Length != 0;
    /// <summary>Explicit user discard of this panel's local note only; never clears Main's composer or saved work.</summary>
    public void ClearRequestDraft() { Dispatcher.VerifyAccess(); note.Clear(); }

    private async Task LoadAsync(bool append)
    {
        if (busy || !current() || token.IsCancellationRequested) return;
        if (append && (cursor is null || owner?.CoordinatorRunId is null || owner.TaskNamespace is null)) return;
        var ticket = ++generation; busy = true; selectedFull = null; ResetProgressSelection();
        details.Text = "Task scope is refreshing; no exact task is selected."; UpdateButtons();
        try
        {
            if (!append)
            {
                var loaded = await readInstances(token);
                if (!Current(ticket)) return;
                if (loaded.Instances is null || loaded.Instances.Count > 512 || loaded.OwnershipRevision < 1)
                    throw new InvalidDataException("The instance projection is outside its bounds.");
                owner = loaded; rows.Clear(); cursor = null; complete = false;
                instances.Text = string.Join(" · ", loaded.Instances.Take(16).Select(item =>
                    $"{Bounded(item.DisplayName, 64)} ({item.Role}, {item.Lifetime}): {item.State}")) +
                    (loaded.Instances.Count > 16 ? " · more instances available in Workers" : "");
                if (owner.CoordinatorRunId is null || owner.TaskNamespace is null)
                { tree.Items.Clear(); status.Text = "No accepted task namespace and Coordinator scope is available for this Main."; return; }
            }
            var page = await readPage(owner!.CoordinatorRunId!, owner.TaskNamespace!, append ? cursor : null, token);
            if (!Current(ticket)) return;
            if (page.CoordinatorRunId != owner.CoordinatorRunId || page.Namespace != owner.TaskNamespace ||
                page.Items is null || page.Limit is < 1 or > 8 || page.Items.Count > page.Limit ||
                !page.PageComplete || page.Items.Any(item => item is null || !Valid(item.Task) || item.Task.Namespace != owner.TaskNamespace || item.FullRecordLoaded) ||
                page.Items.Select(item => item.Task.RecordId).Distinct(StringComparer.Ordinal).Count() != page.Items.Count)
                throw new InvalidDataException("The task page is incomplete or mismatched; no progress total is confirmed.");
            if (append && page.NextAfterTaskId == cursor && cursor is not null)
                throw new InvalidDataException("The task page cursor did not advance.");
            foreach (var item in page.Items)
            {
                if (!rows.ContainsKey(item.Task.RecordId) && rows.Count >= 512)
                    throw new InvalidDataException("The native task view reached its 512-item bound; progress remains partial.");
                rows[item.Task.RecordId] = item;
            }
            cursor = page.NextAfterTaskId;
            complete = page.ProjectComplete && cursor is null;
            RenderTree();
            var accepted = rows.Values.Count(item => item.Kind == "task" && item.Required && item.State == "accepted");
            var tasks = rows.Values.Count(item => item.Kind == "task" && item.Required);
            status.Text = $"{accepted} accepted of {tasks} loaded required tasks · " +
                (complete ? "list complete" : "partial list; load more or refresh") +
                ". Pending review is not acceptance. Progress is a saved-state projection, not execution proof.";
        }
        catch (OperationCanceledException) { if (Current(ticket)) status.Text = "Task read cancelled. Refresh to read current state."; }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or TimeoutException)
        {
            if (Current(ticket)) { complete = false; status.Text = "Nested tasks unavailable or incomplete. Saved task records remain below. " + Bounded(error.Message, 300); }
        }
        finally { busy = false; UpdateButtons(); }
    }

    private void RenderTree()
    {
        tree.Items.Clear();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        TreeViewItem Node(CerebralTaskView item, HashSet<string> path)
        {
            placed.Add(item.Task.RecordId);
            var node = new TreeViewItem { Header = Bounded(item.Title, 160) + " · " + item.State, Tag = item, IsExpanded = true,
                ToolTip = item.Task.RecordId + " · revision " + item.Task.Revision };
            AutomationProperties.SetAutomationId(node, "TaskWorkflowNode-" + item.Task.RecordId);
            if (path.Count >= 32 || !path.Add(item.Task.RecordId))
            { node.Items.Add("Nested task depth/cycle is unresolved."); return node; }
            foreach (var child in rows.Values.Where(child => child.ParentTaskId == item.Task.RecordId &&
                child.ProjectId == item.ProjectId && child.PlanTaskId == item.PlanTaskId).OrderBy(child => child.Order).ThenBy(child => child.Task.RecordId, StringComparer.Ordinal))
                if (!placed.Contains(child.Task.RecordId)) node.Items.Add(Node(child, new(path, StringComparer.Ordinal)));
            return node;
        }
        foreach (var item in rows.Values.OrderBy(item => item.Order).ThenBy(item => item.Task.RecordId, StringComparer.Ordinal))
            if (item.ParentTaskId is null || !rows.TryGetValue(item.ParentTaskId, out var parent) ||
                parent.ProjectId != item.ProjectId || parent.PlanTaskId != item.PlanTaskId)
            {
                var root = Node(item, new(StringComparer.Ordinal));
                if (item.ParentTaskId is not null) root.Header += " · parent not loaded";
                tree.Items.Add(root);
            }
        foreach (var item in rows.Values.Where(item => !placed.Contains(item.Task.RecordId)).ToArray())
        { var unresolved = Node(item, new(StringComparer.Ordinal)); unresolved.Header += " · hierarchy unresolved"; tree.Items.Add(unresolved); }
    }

    private async Task SelectAsync()
    {
        selectedFull = null; ResetProgressSelection(); UpdateButtons();
        if (busy || tree.SelectedItem is not TreeViewItem { Tag: CerebralTaskView selected } || owner?.CoordinatorRunId is null || !current()) return;
        var ticket = ++generation;
        details.Text = "Reading the selected exact task revision…";
        try
        {
            var read = await readTask(owner.CoordinatorRunId, selected.Task, token);
            if (!Current(ticket)) return;
            if (read.CoordinatorRunId != owner.CoordinatorRunId || !read.ExactRevisionLoaded || read.Item is null || !read.Item.FullRecordLoaded ||
                read.Item.Task != selected.Task || !Valid(read.Item.Task) || read.Item.Evidence is null || read.Item.Evidence.Count > 16)
                throw new InvalidDataException("The exact selected task revision was not loaded.");
            selectedFull = read.Item;
            var text = new StringBuilder();
            text.AppendLine(Bounded(selectedFull.Title, 256));
            text.AppendLine($"{selected.Task.Namespace} / {selected.Task.RecordId} / revision {selected.Task.Revision}");
            text.AppendLine($"State: {selectedFull.State} · attempt: {selectedFull.AttemptId ?? "none"}");
            text.AppendLine("Acceptance criteria: " + Bounded(selectedFull.AcceptanceCriteria, 4096));
            text.AppendLine("Task: " + Bounded(selectedFull.Content, 4096));
            text.AppendLine("Submission: " + (selectedFull.SubmittedTask is { } submission ? $"{submission.RecordId} / revision {submission.Revision}" : "none"));
            text.AppendLine("Review: " + Bounded(selectedFull.ReviewNote, 2048));
            foreach (var evidence in selectedFull.Evidence)
                text.AppendLine($"Evidence {Bounded(evidence.EvidenceId, 128)} · {evidence.Availability} · {Bounded(evidence.Summary, 1024)}");
            text.AppendLine("References and pinned flags do not prove evidence was inspected. Questions remain in the owning conversation.");
            details.Text = text.ToString();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or OperationCanceledException or TimeoutException)
        { if (Current(ticket)) { selectedFull = null; details.Text = "Exact task unavailable. " + Bounded(error.Message, 300); } }
        finally { UpdateButtons(); }
    }

    private void Draft()
    {
        if (!IsLoaded || !current() || busy || selectedFull is not { } full || !full.FullRecordLoaded || string.IsNullOrWhiteSpace(note.Text) ||
            tree.SelectedItem is not TreeViewItem { Tag: CerebralTaskView selected } || selected.Task != full.Task) return;
        draftRequest(full, note.Text);
    }
    private bool Current(long ticket) => ticket == generation && current() && !token.IsCancellationRequested;
    private void UpdateButtons()
    {
        var admitted = current() && !token.IsCancellationRequested;
        refresh.IsEnabled = admitted && !busy;
        more.IsEnabled = admitted && !busy && cursor is not null && rows.Count < 512;
        request.IsEnabled = admitted && !busy && selectedFull is not null && !string.IsNullOrWhiteSpace(note.Text);
        UpdateProgressButtons();
    }

    private FrameworkElement CreateProgressControls()
    {
        var body = new StackPanel { Margin = new Thickness(0, 8, 0, 8) };
        checkpointRefresh = Ui.Button("Load known checkpoints", () => _ = LoadCheckpointChoicesAsync(false));
        checkpointOlder = Ui.Button("Older local receipts", () => _ = LoadCheckpointChoicesAsync(true));
        compare = Ui.Button("Compare selected checkpoint", () => _ = CompareProgressAsync(false));
        progressMore = Ui.Button("More comparison rows", () => _ = CompareProgressAsync(true));
        body.Children.Add(Ui.Text("Progress since checkpoint", 13));
        body.Children.Add(Ui.Text("Labels are references from this owner's bounded local capture receipts, not all server checkpoints. A publication-labelled baseline does not prove an external release.", 12, Ui.Muted));
        body.Children.Add(Ui.Bar(checkpointRefresh, checkpointOlder));
        body.Children.Add(checkpointChoices); body.Children.Add(Ui.Bar(compare, progressMore));
        progressStatus.TextWrapping = progressSummary.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(progressStatus); body.Children.Add(progressSummary); body.Children.Add(progressRows);
        AutomationProperties.SetAutomationId(checkpointChoices, "TaskWorkflowCheckpointChoices");
        AutomationProperties.SetAutomationId(checkpointRefresh, "TaskWorkflowLoadCheckpoints");
        AutomationProperties.SetAutomationId(compare, "TaskWorkflowCompareProgress");
        AutomationProperties.SetAutomationId(progressMore, "TaskWorkflowMoreProgress");
        AutomationProperties.SetAutomationId(progressStatus, "TaskWorkflowProgressStatus");
        AutomationProperties.SetAutomationId(progressSummary, "TaskWorkflowProgressSummary");
        AutomationProperties.SetAutomationId(progressRows, "TaskWorkflowProgressRows");
        checkpointChoices.SelectionChanged += (_, _) => ResetComparison();
        return body;
    }

    private bool ProgressPlan(out CerebralTaskView plan)
    {
        plan = selectedFull!;
        return current() && !token.IsCancellationRequested && !busy && plan is { FullRecordLoaded: true, Kind: "plan" } &&
            Valid(plan.Task) && owner?.CoordinatorRunId is not null;
    }

    private void ResetComparison()
    {
        progressGeneration++; progressBusy = false; comparison = null;
        comparisonPlan = comparisonBaseline = null; comparedItems.Clear(); progressPages = 0;
        progressSummary.Text = ""; progressRows.Items.Clear();
        progressStatus.Text = readCheckpoints is null || readProgress is null
            ? "Progress comparison is unavailable on this service; task inspection remains available."
            : "Choose a confirmed labelled checkpoint for the selected exact plan. No comparison is loaded.";
        UpdateProgressButtons();
    }

    private void ResetProgressSelection()
    {
        checkpointBefore = checkpointThrough = null; progressAvailable = false;
        checkpointChoices.Items.Clear(); ResetComparison();
    }

    private void UpdateProgressButtons()
    {
        if (checkpointRefresh is null) return;
        var allowed = ProgressPlan(out _) && !progressBusy && readCheckpoints is not null && readProgress is not null;
        checkpointRefresh.IsEnabled = allowed;
        checkpointOlder.IsEnabled = allowed && checkpointBefore is not null && checkpointChoices.Items.Count < 128;
        compare.IsEnabled = allowed && progressAvailable && checkpointChoices.SelectedItem is ComboBoxItem
            { IsEnabled: true, Tag: CerebralTaskCheckpointChoice { Selectable: true, Receipt: not null } };
        progressMore.IsEnabled = compare.IsEnabled && comparison is { SnapshotComplete: true, NextAfterTaskId: not null } && comparedItems.Count < 512;
    }

    private async Task LoadCheckpointChoicesAsync(bool older)
    {
        if (!ProgressPlan(out var plan) || progressBusy || readCheckpoints is null ||
            older && (checkpointBefore is null || checkpointThrough is null || checkpointChoices.Items.Count >= 128)) return;
        if (!older) { checkpointChoices.Items.Clear(); checkpointBefore = checkpointThrough = null; }
        ResetComparison();
        var ticket = ++progressGeneration; var run = owner!.CoordinatorRunId!; progressBusy = true; UpdateProgressButtons();
        try
        {
            var page = await readCheckpoints(new(run, plan.Task, 32, older ? checkpointBefore : null, older ? checkpointThrough : null), token);
            if (!ProgressCurrent(ticket, plan.Task)) return;
            if (page.CoordinatorRunId != run || page.Plan != plan.Task || !page.PageComplete || !page.ReferenceCacheOnly || page.ServerHistoryComplete ||
                page.Items is null || page.Items.Count > 32 || page.ThroughRowId < 0 ||
                older && (page.ThroughRowId != checkpointThrough || page.NextBeforeRowId is { } next && next >= checkpointBefore!.Value))
                throw new InvalidDataException("The local checkpoint receipt page changed scope or is incomplete.");
            var ids = checkpointChoices.Items.OfType<ComboBoxItem>().Select(item => ((CerebralTaskCheckpointChoice)item.Tag).RequestId).ToHashSet(StringComparer.Ordinal);
            foreach (var choice in page.Items)
            {
                if (choice is null || string.IsNullOrWhiteSpace(choice.RequestId) || !ids.Add(choice.RequestId) || checkpointChoices.Items.Count >= 128)
                    throw new InvalidDataException("The bounded checkpoint receipt cohort contains a duplicate or exceeds 128 choices.");
                var validReceipt = choice.Receipt is { } receipt && ValidMarker(receipt.Record) && receipt.Record.Namespace == plan.Task.Namespace && receipt.Schema == "cortex.progress-baseline/1" &&
                    receipt.ProjectId == plan.ProjectId && receipt.CoordinatorTaskId == plan.CoordinatorTaskId &&
                    Valid(receipt.AnchorPlan) && receipt.AnchorPlan.Namespace == plan.Task.Namespace && receipt.AnchorPlan.RecordId == plan.Task.RecordId;
                if (choice.Selectable && !validReceipt) throw new InvalidDataException("The confirmed checkpoint receipt does not match the selected plan.");
                checkpointChoices.Items.Add(new ComboBoxItem
                {
                    Content = $"{Bounded(choice.Label, 256)} · {choice.Kind} · {choice.RequestedAtUtc:u} · {choice.State}" +
                        (choice.OriginalAcknowledgmentEstablished ? "" : " · original acknowledgment unconfirmed"),
                    Tag = choice, IsEnabled = choice.Selectable && validReceipt
                });
            }
            checkpointBefore = page.NextBeforeRowId; checkpointThrough = page.ThroughRowId; progressAvailable = page.ProgressAvailable;
            progressStatus.Text = !page.ProgressAvailable ? "Comparison unavailable here. " + Bounded(page.UnavailableReason, 300) :
                checkpointChoices.Items.Count == 0 ? "No known saved checkpoints on this computer. The list may be incomplete. Cortex is checked when you compare." :
                "Saved checkpoints on this computer; the list may be incomplete. Cortex is checked when you compare. Uncertain outcomes cannot be selected.";
        }
        catch (Exception error) when (ProgressReadError(error))
        { if (ProgressCurrent(ticket, plan.Task)) { progressAvailable = false; progressStatus.Text = "Checkpoint choices unavailable. " + Bounded(error.Message, 300); } }
        finally { if (ticket == progressGeneration) { progressBusy = false; UpdateProgressButtons(); } }
    }

    private async Task CompareProgressAsync(bool nextPage)
    {
        if (!ProgressPlan(out var plan) || progressBusy || !progressAvailable || readProgress is null ||
            checkpointChoices.SelectedItem is not ComboBoxItem { IsEnabled: true, Tag: CerebralTaskCheckpointChoice { Selectable: true, Receipt: { } receipt } }) return;
        var previous = nextPage ? comparison : null;
        if (nextPage && (previous is not { SnapshotComplete: true, NextAfterTaskId: not null, SnapshotCursor: not null } ||
            comparisonPlan != plan.Task || comparisonBaseline != receipt.Record || comparedItems.Count >= 512)) return;
        if (!nextPage) ResetComparison();
        var ticket = ++progressGeneration; var run = owner!.CoordinatorRunId!; progressBusy = true; UpdateProgressButtons();
        try
        {
            var selectedChoice = (CerebralTaskCheckpointChoice)((ComboBoxItem)checkpointChoices.SelectedItem).Tag;
            var report = await readProgress(new(run, plan.Task, receipt.Record, 8, previous?.NextAfterTaskId, previous?.SnapshotCursor, selectedChoice.RequestId), token);
            if (!ProgressCurrent(ticket, plan.Task)) return;
            if (report.CoordinatorRunId != run || report.Plan != plan.Task || report.Items is null || report.Missing is null ||
                report.Items.Count > 8 || report.Missing.Count > 512 || report.Limit is < 1 or > 8 || report.Items.Count > report.Limit)
                throw new InvalidDataException("The comparison reply is outside its identity or page bounds.");
            if (report.Disposition != "progress" || !report.BaselineValidatedForComparison || report.Baseline != receipt || !report.PageComplete || report.SnapshotComplete != true)
            {
                if (report.Summary is not null || report.Items.Count != 0 || report.NextAfterTaskId is not null)
                    throw new InvalidDataException("An unavailable comparison carried an unusable summary or continuation.");
                comparison = null; comparedItems.Clear(); progressRows.Items.Clear(); progressSummary.Text = "";
                progressStatus.Text = "Comparison unavailable (" + Bounded(report.Disposition, 80) + "). No summary counts are available." +
                    (report.Missing.Count == 0 ? "" : " Missing references are a bounded diagnostic subset, not a total: " +
                        string.Join(", ", report.Missing.Take(8).Select(item => Bounded(item.RecordId, 128) + "@" + item.Revision)));
                return;
            }
            if (report.Summary is null || report.Missing.Count != 0 || string.IsNullOrWhiteSpace(report.SnapshotCursor) || report.SnapshotCursor.Length > 256 ||
                report.CurrentSnapshotRevisionCount is null or < 0 || report.FinalPage != (report.NextAfterTaskId is null) ||
                report.NextAfterTaskId is { } nextId && (string.IsNullOrWhiteSpace(nextId) || nextId.Length > 128 || nextId.Any(char.IsControl)) ||
                !ValidSummary(report.Summary) || report.Items.Any(item => !ValidProgressItem(item) ||
                    item.Baseline is { } before && before.Namespace != plan.Task.Namespace || item.Current is { } after && after.Namespace != plan.Task.Namespace))
                throw new InvalidDataException("The reconstructed comparison is missing its bounded snapshot or summary.");
            if (previous is not null && (report.SnapshotCursor != previous.SnapshotCursor ||
                report.CurrentSnapshotRevisionCount != previous.CurrentSnapshotRevisionCount || report.NextAfterTaskId == previous.NextAfterTaskId ||
                System.Text.Json.JsonSerializer.Serialize(report.Summary) != System.Text.Json.JsonSerializer.Serialize(previous.Summary)))
                throw new InvalidDataException("The comparison snapshot or cursor changed; the page chain was discarded.");
            var seen = comparedItems.Select(item => item.TaskId).ToHashSet(StringComparer.Ordinal);
            if (comparedItems.Count + report.Items.Count > 512 || report.Items.Any(item => !seen.Add(item.TaskId)))
                throw new InvalidDataException("The comparison page chain repeated an item or exceeded 512 rows.");
            comparedItems.AddRange(report.Items); progressPages++;
            comparison = report; comparisonPlan = plan.Task; comparisonBaseline = receipt.Record;
            RenderProgress(report);
        }
        catch (Exception error) when (ProgressReadError(error))
        {
            if (ProgressCurrent(ticket, plan.Task))
            {
                comparison = null; comparedItems.Clear(); progressRows.Items.Clear(); progressSummary.Text = "";
                progressStatus.Text = "Comparison unavailable; its page chain was discarded. " + Bounded(error.Message, 300) + " Start a new comparison explicitly; no current-head fallback was used.";
            }
        }
        finally { if (ticket == progressGeneration) { progressBusy = false; UpdateProgressButtons(); } }
    }

    private void RenderProgress(CerebralTaskProgressResult report)
    {
        var summary = report.Summary!;
        var text = new StringBuilder();
        static string Required(CerebralTaskProgressRequiredCounts? counts) => counts is null ? "unsupported by this producer" :
            (counts.WorkTasks == 0 ? "work ratio undefined (zero required work tasks)" : $"required work: {counts.AcceptedWorkTasks}/{counts.WorkTasks} accepted ({100d * counts.AcceptedWorkTasks / counts.WorkTasks:0.#}%)") +
            $"; sections: {counts.AcceptedSections}/{counts.Sections} accepted; plan review accepted: {counts.PlanAccepted}";
        text.AppendLine("Baseline " + Required(summary.BeforeRequired)); text.AppendLine("Current " + Required(summary.CurrentRequired));
        text.AppendLine($"Snapshot delta: {summary.Added} added, {summary.RevisionChanged} exact revisions changed, {summary.NewlyAccepted} new accepted review/submission identities.");
        text.AppendLine("Recorded managed-state groups (include optional work; legacy unclassified records excluded, their count unknown):");
        foreach (var (label, groups) in new[] { ("Baseline", summary.Before), ("Current", summary.Current) })
            foreach (var group in groups) text.AppendLine($"{label} {group.Kind} / {group.State}: {group.Count} records; {group.EffectiveAccepted} effectively accepted.");
        text.AppendLine("These are snapshot deltas, not every intermediate event or proof that evidence/content/effects were verified.");
        progressSummary.Text = text.ToString();
        progressStatus.Text = $"Baseline validated for comparison; snapshot reconstructed. {progressPages} page(s), {comparedItems.Count} rows loaded · " +
            (report.FinalPage ? "all pages in this comparison chain delivered." : "more comparison rows remain; reconstruction does not mean all pages were delivered.");
        progressRows.Items.Clear();
        foreach (var item in comparedItems)
            progressRows.Items.Add(Bounded(item.TaskId, 128) + $" · {item.BaselineState ?? "absent/outside selection"} → {item.CurrentState ?? "absent/outside selection"}" +
                $" · effective acceptance {item.BaselineEffectiveAccepted} → {item.CurrentEffectiveAccepted}" + (item.NewlyAccepted ? " · new accepted review" : item.Changed ? " · changed" : ""));
    }

    private bool ProgressCurrent(long ticket, CerebralTaskCoordinate plan) => ticket == progressGeneration &&
        current() && !token.IsCancellationRequested && selectedFull is { FullRecordLoaded: true } full && full.Task == plan;
    private static bool ValidMarker(CerebralTaskCoordinate? marker) => marker is not null && marker.RecordType == "knowledge" && marker.Revision == 1 &&
        !string.IsNullOrWhiteSpace(marker.Namespace) && marker.Namespace.Length <= 256 && !string.IsNullOrWhiteSpace(marker.RecordId) && marker.RecordId.Length <= 256;
    private static bool ValidProgressItem(CerebralTaskProgressItem? item) => item is not null && !string.IsNullOrWhiteSpace(item.TaskId) && item.TaskId.Length <= 128 &&
        (item.Baseline is null || Valid(item.Baseline) && item.Baseline.RecordId == item.TaskId) &&
        (item.Current is null || Valid(item.Current) && item.Current.RecordId == item.TaskId);
    private static bool ValidSummary(CerebralTaskProgressSummary summary)
    {
        static bool Counts(CerebralTaskProgressRequiredCounts? counts) => counts is null || counts.WorkTasks is >= 0 and <= 512 &&
            counts.AcceptedWorkTasks >= 0 && counts.AcceptedWorkTasks <= counts.WorkTasks && counts.Sections is >= 0 and <= 512 &&
            counts.AcceptedSections >= 0 && counts.AcceptedSections <= counts.Sections;
        return summary.Before is not null && summary.Current is not null && summary.Before.Count <= 64 && summary.Current.Count <= 64 &&
            summary.Before.Concat(summary.Current).All(group => group is not null && group.Count is >= 0 and <= 512 && group.EffectiveAccepted >= 0 && group.EffectiveAccepted <= group.Count &&
                group.Kind is "plan" or "section" or "task" && group.State is { Length: <= 64 }) &&
            summary.Added is >= 0 and <= 512 && summary.RevisionChanged is >= 0 and <= 512 && summary.NewlyAccepted is >= 0 and <= 512 &&
            Counts(summary.BeforeRequired) && Counts(summary.CurrentRequired);
    }
    private static bool ProgressReadError(Exception error) => error is IOException or InvalidOperationException or ArgumentException or
        System.Text.Json.JsonException or OperationCanceledException or TimeoutException;
    private static bool Valid(CerebralTaskCoordinate? value) => value is not null && value.RecordType == "task" && value.Revision > 0 &&
        !string.IsNullOrWhiteSpace(value.Namespace) && value.Namespace.Length <= 256 && !value.Namespace.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(value.RecordId) && value.RecordId.Length <= 128 && !value.RecordId.Any(char.IsControl);
    private static string Bounded(string? value, int maximum) => value is null ? "not loaded" : value.Length <= maximum ? value : value[..maximum] + "…";
}
