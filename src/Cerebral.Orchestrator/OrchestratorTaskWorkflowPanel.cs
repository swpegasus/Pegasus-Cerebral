using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Client;
using Cerebral.Contracts.Collaboration;
using Cerebral.Core;
using Cerebral.Desktop;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Orchestrator;

public sealed partial class OrchestratorWindow
{
    private sealed record TaskWorkflowOwner(string MainId, CerebralClient Client, object Connection,
        string Identity, int Version, DesktopConversationBinding Binding);
    private TaskWorkflowOwner? taskWorkflowOwner;
    private TaskWorkflowPanel? taskWorkflowPanel;
    private readonly ContentControl taskWorkflowContent = new();
    private readonly TextBlock taskWorkflowFeedback = Ui.Text("Optional native task projection. Saved task records remain below.", 12, Ui.Muted);
    private bool taskWorkflowOpening;

    private FrameworkElement CreateTaskWorkflowHost()
    {
        var body = new StackPanel { Margin = new Thickness(8) };
        body.Children.Add(Ui.Button("Open / refresh nested tasks for this Main", () => Run(OpenTaskWorkflowPanelAsync)));
        body.Children.Add(Ui.Button("Clear retained task request note", () => taskWorkflowPanel?.ClearRequestDraft()));
        taskWorkflowFeedback.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(taskWorkflowFeedback); body.Children.Add(taskWorkflowContent);
        var section = new Expander { Header = "Nested task workflow", Content = body, IsExpanded = false };
        AutomationProperties.SetAutomationId(section, "TaskWorkflowSection");
        return section;
    }

    private bool TaskWorkflowCurrent(TaskWorkflowOwner owner) =>
        IsConnected && IsNativeChat && !Lifetime.IsCancellationRequested && durableConversationId == owner.MainId &&
        ReferenceEquals(Client, owner.Client) && ReferenceEquals(ServiceConnection, owner.Connection) &&
        ServiceConnectionIdentity == owner.Identity && knowledgeConnectionVersion == owner.Version && PluginBinding() == owner.Binding;

    private void RefreshTaskWorkflowAdmission()
    {
        if (taskWorkflowPanel is null || taskWorkflowOwner is null) return;
        taskWorkflowPanel.IsEnabled = TaskWorkflowCurrent(taskWorkflowOwner);
        if (!taskWorkflowPanel.IsEnabled)
            taskWorkflowFeedback.Text = "The task projection belongs to another Main or connection. Its draft is retained. Return there or open a fresh view after finishing that draft.";
    }

    private async Task OpenTaskWorkflowPanelAsync()
    {
        if (taskWorkflowOpening) return;
        if (!IsConnected || !IsNativeChat || durableConversationId is not { } main)
        { taskWorkflowFeedback.Text = "Select a connected Main chat. Saved task records remain available below."; return; }
        if (taskWorkflowPanel is not null && taskWorkflowOwner is not null && TaskWorkflowCurrent(taskWorkflowOwner))
        { taskWorkflowPanel.IsEnabled = true; await taskWorkflowPanel.RefreshAsync(); return; }
        if (taskWorkflowPanel?.HasRequestDraft == true)
        { taskWorkflowFeedback.Text = "A task request draft is retained for the original Main. Return there to finish or clear it before replacing the view."; return; }
        var owner = new TaskWorkflowOwner(main, Client, ServiceConnection, ServiceConnectionIdentity, knowledgeConnectionVersion, PluginBinding());
        taskWorkflowOpening = true;
        try
        {
            var discovery = await owner.Client.CommandAsync("sdk.discover", cancellationToken: Lifetime.Token);
            if (!TaskWorkflowCurrent(owner)) return;
            var required = new HashSet<string>(StringComparer.Ordinal)
                { "collaboration.workflow.instances", "collaboration.workflow.tasks", "collaboration.workflow.read" };
            var advertised = new HashSet<string>(StringComparer.Ordinal);
            if (!discovery.Success || !discovery.Data.TryGetProperty("operations", out var operations) ||
                operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() > 4096)
                throw new InvalidDataException("The service did not advertise the native task read contract.");
            foreach (var operation in operations.EnumerateArray())
                if (operation.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                    operation.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number &&
                    version.TryGetInt32(out var value) && value == 1)
                { required.Remove(id.GetString()!); advertised.Add(id.GetString()!); }
            if (required.Count != 0) throw new InvalidOperationException("The connected service has no supported nested-task read interface. Saved task records remain below.");
            var progressSupported = advertised.Contains("collaboration.workflow.checkpoints") && advertised.Contains("collaboration.workflow.progress");

            async Task<T> Read<T>(string operation, object arguments, CancellationToken token)
            {
                if (!TaskWorkflowCurrent(owner)) throw new InvalidOperationException("The task owner or service changed.");
                var response = await owner.Client.CommandAsync(operation, arguments, cancellationToken: token);
                if (!TaskWorkflowCurrent(owner)) throw new InvalidOperationException("The task owner or service changed during the read.");
                if (!response.Success) throw new InvalidOperationException(response.Error ?? "The typed task read was refused.");
                return CerebralJson.Read<T>(response.Data);
            }
            taskWorkflowOwner = owner;
            taskWorkflowPanel = new TaskWorkflowPanel(async token =>
            {
                var page = await Read<CerebralAgentInstancePage>("collaboration.workflow.instances", new { mainConversationId = owner.MainId }, token);
                if (page.MainConversationId != owner.MainId || page.Instances is null || page.Instances.Any(item => item.MainConversationId != owner.MainId))
                    throw new InvalidDataException("The instance read belongs to another Main.");
                return page;
            },
                (run, space, after, token) => Read<CerebralTaskPage>("collaboration.workflow.tasks",
                    new { coordinatorRunId = run, @namespace = space, limit = 8, afterTaskId = after }, token),
                (run, task, token) => Read<CerebralTaskRead>("collaboration.workflow.read", new { coordinatorRunId = run, task }, token),
                (task, note) => DraftTaskWorkflowRequest(owner, task, note), () => TaskWorkflowCurrent(owner), Lifetime.Token,
                readCheckpoints: progressSupported ? (query, token) => Read<CerebralTaskCheckpointPage>("collaboration.workflow.checkpoints", query, token) : null,
                readProgress: progressSupported ? (query, token) => Read<CerebralTaskProgressResult>("collaboration.workflow.progress", query, token) : null);
            taskWorkflowContent.Content = taskWorkflowPanel;
            taskWorkflowFeedback.Text = "Task state is read through the same typed headless interface. Questions and execution controls stay with the owning conversation.";
            await taskWorkflowPanel.RefreshAsync();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or JsonException or OperationCanceledException or TimeoutException)
        { if (TaskWorkflowCurrent(owner)) taskWorkflowFeedback.Text = "Nested task view unavailable. " + TaskRequestFeedback(error.Message); }
        finally { taskWorkflowOpening = false; }
    }

    private void DraftTaskWorkflowRequest(TaskWorkflowOwner owner, CerebralTaskView task, string note)
    {
        if (!TaskWorkflowCurrent(owner) || !task.FullRecordLoaded || task.Task.RecordType != "task" || task.Task.Revision < 1)
        { taskWorkflowFeedback.Text = "The exact selected task or Main binding is no longer current. Refresh before drafting."; return; }
        if (prompt.Text.Length != 0 || NativeMutationPending || NativeMutationUncertain || ControlUncertain || pendingSubmission is not null || retainedNativeSubmission is not null)
        { taskWorkflowFeedback.Text = "Finish the existing Main draft or unresolved request first. Its contents are preserved."; return; }
        // Draft only: Main's ordinary submission/steering path retains request IDs, permissions and mutation outcomes.
        var text = "Task workflow request for Main " + owner.MainId + ". Review the exact saved state before acting.\n" +
            "Task: " + JsonSerializer.Serialize(task.Task) + "\n" +
            "Observed state: " + task.State + "\nAttempt: " + (task.AttemptId ?? "none") + "\n" +
            "Submission: " + (task.SubmittedTask is null ? "none" : JsonSerializer.Serialize(task.SubmittedTask)) + "\n" +
            "Request (draft only; no task mutation has occurred):\n" + note;
        if (Encoding.UTF8.GetByteCount(text) > 8192)
        { taskWorkflowFeedback.Text = "Keep the complete task request within 8 KB."; return; }
        prompt.Text = text;
        taskWorkflowFeedback.Text = "Exact task, revision, submission and attempt copied to Main's draft. Review and send there; nothing was executed.";
    }
}
