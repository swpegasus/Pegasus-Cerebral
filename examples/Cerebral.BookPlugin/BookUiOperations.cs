using System.IO;
using System.Text.Json;
using Cerebral.Desktop.Plugins;

namespace Cerebral.BookPlugin;

public sealed partial class BookPlugin
{
    private CancellationTokenSource uiCancellation = new();
    private DesktopConversationBinding? uiBinding;
    private long uiEpoch;
    private const int MaximumRetainedWorkflowRequests = 64;
    private enum BookWorkflowKind { Chapter, Canon }
    private sealed record BookUiContext(IDesktopPluginHost Host, IDesktopServiceHost Service,
        DesktopConversationBinding Binding, long Epoch, CancellationToken Token);
    private sealed record BookWorkflowRequest(string BookId, long TargetId, DesktopWorkflowSubmission Submission,
        bool Dispatched = false, bool Accepted = false, string? RunId = null);
    private readonly Dictionary<(BookWorkflowKind Kind, DesktopConversationBinding Binding), BookWorkflowRequest> workflowRequests = [];
    private readonly HashSet<(BookWorkflowKind Kind, DesktopConversationBinding Binding)> workflowSubmissions = [];

    private void ChangeUiBinding(DesktopConversationBinding binding)
    {
        if (disposed || uiBinding == binding) return;
        var previous = uiCancellation;
        uiCancellation = new();
        uiBinding = binding;
        uiEpoch++;
        booksDirectory = null;
        referenceDirectory = null;
        try { previous.Cancel(); }
        catch (AggregateException) { /* Foreign cancellation callbacks cannot prevent retiring this view. */ }
        finally { previous.Dispose(); }
    }

    private BookUiContext CaptureUiContext()
    {
        if (disposed || host is null || service is null) throw new OperationCanceledException();
        var owner = host;
        var binding = owner.GetConversation().Binding;
        ChangeUiBinding(binding);
        return new(owner, service, binding, uiEpoch, uiCancellation.Token);
    }

    private bool IsCurrentUi(BookUiContext? context)
    {
        if (context is null || disposed || context.Token.IsCancellationRequested ||
            context.Epoch != uiEpoch || !ReferenceEquals(host, context.Host)) return false;
        try { return context.Host.GetConversation().Binding == context.Binding; }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { return false; }
    }

    private void RequireCurrentUi(BookUiContext context)
    {
        context.Token.ThrowIfCancellationRequested();
        if (!IsCurrentUi(context)) throw new OperationCanceledException(context.Token);
    }

    private void RetireUi()
    {
        uiEpoch++;
        try { uiCancellation.Cancel(); }
        catch (AggregateException) { /* Disposal still detaches the view after a throwing callback. */ }
        finally { uiCancellation.Dispose(); }
    }

    private static string BoundedUiMessage(string value)
    {
        var message = new string(value.Take(360).Select(character => char.IsControl(character) ? ' ' : character).ToArray());
        return message.Length > 0 && char.IsHighSurrogate(message[^1]) ? message[..^1] : message;
    }

    private void ReportUi(BookUiContext? context, string message)
    {
        if (!IsCurrentUi(context)) return;
        try { context!.Host.ReportStatus(BoundedUiMessage(message)); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { }
    }

    private async Task<T> ReadUiAsync<T>(BookUiContext context, string operation, object arguments)
    {
        RequireCurrentUi(context);
        var pending = context.Service.ExecuteServiceCommandAsync(operation, arguments, context.Token);
        // A provider may finish after this UI wait is cancelled. Read failures still need observation.
        _ = pending.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var result = await pending.WaitAsync(context.Token);
        RequireCurrentUi(context);
        if (!result.Success) throw new InvalidOperationException(result.Error ?? operation + " failed.");
        return result.Data.Deserialize<T>(Json) ?? throw new InvalidDataException(operation + " returned no data.");
    }

    private async Task<T> ReadSelectionUiAsync<T>(BookUiContext context, System.Windows.Controls.TreeViewItem item,
        string operation, object arguments)
    {
        var value = await ReadUiAsync<T>(context, operation, arguments);
        if (!ReferenceEquals(books.SelectedItem, item)) throw new OperationCanceledException(context.Token);
        return value;
    }

    private void ApplyWorkflowReceipt((BookWorkflowKind Kind, DesktopConversationBinding Binding) key,
        string requestId, DesktopOperationResult result)
    {
        if (!workflowRequests.TryGetValue(key, out var retained) || retained.Submission.RequestId != requestId) return;
        if (result.RequestId is not null && result.RequestId != requestId) return;
        if (result.State is DesktopOperationState.Accepted or DesktopOperationState.Completed)
            workflowRequests[key] = retained with { Accepted = true, RunId = result.JobId ?? retained.RunId ?? requestId };
        else if (result.State == DesktopOperationState.Rejected)
            workflowRequests.Remove(key);
        else if (!string.IsNullOrWhiteSpace(result.JobId))
            workflowRequests[key] = retained with { RunId = result.JobId };
        // Failed without an accepted run receipt is not proof that a post-dispatch write did not occur.
        // Uncertain/Failed retain the original ID for the owner's exact reconciliation path.
    }

    private async Task ObserveLateWorkflowReceipt(Task<DesktopOperationResult> pending,
        (BookWorkflowKind Kind, DesktopConversationBinding Binding) key, string requestId)
    {
        try { ApplyWorkflowReceipt(key, requestId, await pending); }
        catch (Exception) { /* Observed fault: retain uncertainty; never dispatch a replacement. */ }
    }

    private async Task LaunchBookWorkflowAsync(BookWorkflowKind kind, string bookId, long targetId,
        Func<BookUiContext, Task<DesktopWorkflowSubmission?>> prepare)
    {
        if (disposed) return;
        if (host is not IDesktopNativeWorkflowHost)
        {
            host?.ReportStatus("This Cerebral version cannot submit native Books workflows.");
            return;
        }
        BookUiContext? context = null;
        BookWorkflowRequest? attempt = null;
        (BookWorkflowKind Kind, DesktopConversationBinding Binding) key = default;
        var entered = false;
        var invoked = false;
        var label = kind == BookWorkflowKind.Chapter ? "Chapter work" : "Canon proposal";
        try
        {
            context = CaptureUiContext();
            key = (kind, context.Binding);
            if (!workflowSubmissions.Add(key)) { ReportUi(context, label + " is awaiting its receipt."); return; }
            entered = true;
            if (workflowRequests.TryGetValue(key, out var retained))
            {
                if (!retained.Dispatched) workflowRequests.Remove(key);
                else
                {
                    var runId = retained.RunId ?? retained.Submission.RequestId;
                    var saved = await ReadUiAsync<JsonElement>(context, "jobs.workflow.get", new { id = runId });
                    if (!saved.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                        id.GetString() != runId ||
                        !saved.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("The saved Work result does not identify this exact request.");
                    if (status.GetString() is "Completed" or "Failed" or "Cancelled") workflowRequests.Remove(key);
                    else
                    {
                        ReportUi(context, label + " request " + retained.Submission.RequestId + " is retained in Work. Inspect that run before starting another.");
                        return;
                    }
                }
            }
            if (workflowRequests.Count >= MaximumRetainedWorkflowRequests)
            {
                ReportUi(context, "Books is retaining unresolved Work request IDs. Confirm existing requests in Work before opening another.");
                return;
            }
            var submission = await prepare(context);
            if (submission is null) return;
            RequireCurrentUi(context);
            if (submission.Binding != context.Binding) throw new InvalidDataException("The prepared Work binding changed.");
            attempt = new(bookId, targetId, submission);
            workflowRequests[key] = attempt;
            RequireCurrentUi(context); // Cancellation here is known to precede entry into the host.
            attempt = attempt with { Dispatched = true };
            workflowRequests[key] = attempt;
            invoked = true;
            var pending = ((IDesktopNativeWorkflowHost)context.Host).SubmitWorkflowAsync(submission, context.Token);
            DesktopOperationResult receipt;
            try { receipt = await pending.WaitAsync(context.Token); }
            catch (OperationCanceledException)
            {
                // Waiting is cancelled, not the durable run. A late owner receipt still belongs to this ID/binding.
                _ = ObserveLateWorkflowReceipt(pending, key, submission.RequestId);
                throw;
            }
            ApplyWorkflowReceipt(key, submission.RequestId, receipt);
            var message = receipt.RequestId is not null && receipt.RequestId != submission.RequestId
                ? "Work returned a different request ID; the original request remains unconfirmed."
                : receipt.State switch
                {
                    DesktopOperationState.Accepted or DesktopOperationState.Completed => receipt.Message ?? label + " is open in Work.",
                    DesktopOperationState.Rejected => receipt.Message ?? label + " was rejected before acceptance.",
                    _ => label + " request " + submission.RequestId + " is unconfirmed. Inspect Work; do not start a replacement."
                };
            ReportUi(context, message);
        }
        catch (OperationCanceledException)
        {
            if (!invoked && attempt is not null && workflowRequests.TryGetValue(key, out var retained) &&
                retained.Submission.RequestId == attempt.Submission.RequestId && !retained.Dispatched)
                workflowRequests.Remove(key);
            ReportUi(context, invoked
                ? label + " request " + attempt?.Submission.RequestId + " is unconfirmed. Inspect Work."
                : label + " was cancelled before submission.");
        }
        catch (Exception error)
        {
            var retainedId = attempt?.Submission.RequestId ??
                (entered && workflowRequests.TryGetValue(key, out var retained) ? retained.Submission.RequestId : null);
            ReportUi(context, label + (retainedId is null ? " could not start: " : " request " + retainedId + " could not be confirmed: ") +
                error.Message + (retainedId is null ? "" : " Inspect Work before starting another."));
        }
        finally { if (entered) workflowSubmissions.Remove(key); }
    }

    private async Task OpenLibraryFolderCoreAsync(Action<string> open)
    {
        BookUiContext? context = null;
        try
        {
            context = CaptureUiContext();
            var status = await ReadUiAsync<BookLibraryStatus>(context, "books.status", new { });
            RequireCurrentUi(context);
            if (string.IsNullOrWhiteSpace(status.Directory)) throw new InvalidDataException("The Books service returned no library directory.");
            booksDirectory = status.Directory;
            referenceDirectory = status.ReferenceDirectory;
            open(status.Directory);
            ReportUi(context, "Requested the Books library folder.");
        }
        catch (OperationCanceledException) { ReportUi(context, "Opening the Books library folder was cancelled."); }
        catch (Exception error) { ReportUi(context, "The Books library folder could not be opened: " + error.Message); }
    }
}
