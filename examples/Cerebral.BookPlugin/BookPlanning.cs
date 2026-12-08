using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Desktop.Plugins;
using Cerebral.Planning;

namespace Cerebral.BookPlugin;

public sealed partial class BookPlugin : IDesktopMountPlugin
{
    public IReadOnlyList<IDesktopMountContribution> MountContributions =>
        [PlanningNativeViewsV1.Action(PlanningFeatureContractV1.Create, optional: true)];
    private readonly Dictionary<Window, BookPlanningView> planningWindows = [];
    private static readonly JsonSerializerOptions BookPlanningWireJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions BookPlanningJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict, MaxDepth = 16
    };
    private sealed record BookPlanningContextV1(int SchemaVersion, string BookId, long? ChapterId,
        long? ChapterRevision, string SnapshotSha256, JsonElement Snapshot, string Title,
        string Content, string AcceptanceCriteria, int Utf8Bytes);

    private Task PlanSelectedBookAsync()
    {
        var selected = SelectedBook();
        if (selected is null) { host?.ReportStatus("Select a book or chapter before preparing its agent plan."); return Task.CompletedTask; }
        var chapterId = books.SelectedItem is TreeViewItem { Tag: BookEntry { Kind: "chapter" } entry }
            ? ChapterId(entry) : null;
        return ShowBookPlanningAsync(selected.Id, chapterId);
    }

    private async Task ShowBookPlanningAsync(string bookId, long? chapterId = null)
    {
        BookUiContext? context = null;
        BookPlanningView? view = null;
        try
        {
            context = CaptureUiContext();
            view = await CreateBookPlanningViewAsync(context, bookId, chapterId);
            RequireCurrentUi(context);
            if (planningWindows.Count >= 4) throw new InvalidOperationException("Close an existing Books planning window before opening another.");
            var window = new Window
            {
                Title = "Books · prepare agent plan", Content = new ScrollViewer
                { Content = view, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                Width = 660, Height = 660, MinWidth = 430, MinHeight = 400,
                Owner = Window.GetWindow(books)
            };
            planningWindows.Add(window, view);
            window.Closed += (_, _) => { if (planningWindows.Remove(window, out var closed)) closed.Dispose(); };
            window.Show();
        }
        catch (OperationCanceledException) { view?.Dispose(); }
        catch (Exception error)
        {
            view?.Dispose();
            if (IsCurrentUi(context)) ReportUi(context!, "Books plan could not be prepared: " + error.Message);
        }
    }

    // The view is also usable by unshown, synthetic host checks. Construction never commits.
    private async Task<BookPlanningView> CreateBookPlanningViewAsync(BookUiContext context, string bookId, long? chapterId)
    {
        if (context.Binding.SessionId is null) throw new InvalidOperationException("Open a saved chat before preparing a Books plan.");
        var saved = await ReadBookPlanningContextAsync(context, bookId, chapterId);
        RequireCurrentUi(context);
        return new(this, context, saved);
    }

    private async Task<BookPlanningContextV1> ReadBookPlanningContextAsync(BookUiContext context, string bookId,
        long? chapterId, BookPlanningContextV1? expected = null)
    {
        const int maximumUtf8Bytes = 12288;
        var raw = await ReadUiAsync<JsonElement>(context, "books.planning.context.v1", new
        {
            bookId, chapterId, expectedChapterRevision = expected?.ChapterRevision,
            expectedSnapshotSha256 = expected?.SnapshotSha256, maximumUtf8Bytes
        });
        RequireCurrentUi(context);
        if (Encoding.UTF8.GetByteCount(raw.GetRawText()) > 16384)
            throw new InvalidDataException("The Books planning response exceeds its bound.");
        var saved = raw.Deserialize<BookPlanningContextV1>(BookPlanningJson)
            ?? throw new InvalidDataException("The Books planning response is empty.");
        // Measure the typed v1 envelope with the producer's Web serialization convention.
        var measuredUtf8Bytes = JsonSerializer.SerializeToUtf8Bytes(saved, BookPlanningWireJson).Length;
        if (saved.Utf8Bytes != measuredUtf8Bytes || measuredUtf8Bytes > maximumUtf8Bytes)
            throw new InvalidDataException("The Books planning response has an incorrect byte count or exceeds the requested bound.");
        if (saved.SchemaVersion != 1 || saved.BookId != bookId || saved.ChapterId != chapterId ||
            saved.ChapterRevision is < 0 || (chapterId is null) != (saved.ChapterRevision is null) ||
            saved.Utf8Bytes is < 1 or > 12288 || saved.Snapshot.ValueKind != JsonValueKind.Object ||
            saved.Snapshot.GetProperty("book").GetProperty("id").GetString() != bookId ||
            saved.SnapshotSha256 != Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(saved.Snapshot, BookPlanningWireJson))) ||
            saved.Title.Length is < 1 or > 256 || saved.Content.Length > 16000 || saved.AcceptanceCriteria.Length is < 1 or > 4096 ||
            expected is not null && (saved.SnapshotSha256 != expected.SnapshotSha256 || saved.ChapterRevision != expected.ChapterRevision))
            throw new InvalidDataException("The Books planning response does not match the selected saved scope.");
        if (chapterId is { } selected)
        {
            var chapters = saved.Snapshot.GetProperty("chapters");
            if (chapters.GetArrayLength() != 1 || chapters[0][0].GetInt64() != selected ||
                chapters[0][5].GetInt64() != saved.ChapterRevision)
                throw new InvalidDataException("The Books planning response belongs to another chapter revision.");
        }
        return saved;
    }

    private void DisposeBookPlanning()
    {
        foreach (var window in planningWindows.Keys.ToArray()) window.Close();
        foreach (var view in planningWindows.Values) view.Dispose();
        planningWindows.Clear();
    }

    private sealed class BookPlanningView : StackPanel, IDisposable
    {
        private readonly BookPlugin owner;
        private readonly BookUiContext context;
        private readonly BookPlanningContextV1 saved;
        private readonly TextBox title = new() { MaxLength = 256 }, content = new() { MaxLength = 16000, AcceptsReturn = true, MinHeight = 90 },
            criteria = new() { MaxLength = 4096, AcceptsReturn = true, MinHeight = 90 };
        private readonly TextBlock status = PlanningNativeViewsV1.Text("Preparing inputs does not create a plan or start drafting."),
            result = PlanningNativeViewsV1.Text("");
        private readonly Button prepare = new() { Content = "Prepare plan for review", HorizontalAlignment = HorizontalAlignment.Left };
        private bool busy, disposed;

        public BookPlanningView(BookPlugin owner, BookUiContext context, BookPlanningContextV1 saved)
        {
            this.owner = owner; this.context = context; this.saved = saved;
            Margin = new Thickness(12);
            Children.Add(PlanningNativeViewsV1.Text(saved.Title));
            Children.Add(PlanningNativeViewsV1.Text("Edit the request and completion criteria. Saved Books references are attached separately and must be reread before writing."));
            Field("Plan title", title, "PegasusBooks.PlanTitle", saved.Title);
            Field("Request", content, "PegasusBooks.PlanContent", saved.Content);
            Field("Completion criteria", criteria, "PegasusBooks.PlanCriteria", saved.AcceptanceCriteria);
            Children.Add(PlanningNativeViewsV1.Text(saved.ChapterId is null ? "Scope: selected book." :
                "Scope: chapter " + saved.ChapterId + " at saved workflow revision " + saved.ChapterRevision + "."));
            AutomationProperties.SetAutomationId(prepare, "PegasusBooks.PreparePlan");
            prepare.Click += async (_, _) => await PrepareAsync();
            Children.Add(prepare); Children.Add(status); Children.Add(result);
            Children.Add(PlanningNativeViewsV1.Text("Then review the host’s Create plan action and choose Commit draft separately. This replaces creation of new periodic Books checklists. Existing saved checklists are preserved and may still run under their existing controls."));
            context.Host.ConversationChanged += Changed;
            if (context.Host is IDesktopFeatureInputHostV1 input) input.FeatureInputChanged += InputChanged;
            Refresh();
        }
        private void Field(string label, TextBox field, string id, string value)
        {
            Children.Add(PlanningNativeViewsV1.Text(label)); field.Text = value;
            AutomationProperties.SetAutomationId(field, id); Children.Add(field);
        }
        private async Task PrepareAsync()
        {
            if (disposed || busy) return;
            busy = true; prepare.IsEnabled = false;
            try
            {
                owner.RequireCurrentUi(context);
                if (context.Host is not IDesktopFeatureInputHostV1 inputs)
                    throw new NotSupportedException("Planning input preparation is unavailable on this host. Existing Books actions remain available.");
                var startingInput = inputs.ReadFeatureInput(PlanningNativeViewsV1.Slot, PlanningFeatureContractV1.Create, context.Binding);
                if (startingInput.Original is { Pending: true })
                {
                    status.Text = "The original Planning action is unresolved. Inspect that same host action; a replacement was not prepared.";
                    return;
                }
                _ = await owner.ReadBookPlanningContextAsync(context, saved.BookId, saved.ChapterId, saved);
                if (disposed) return;
                owner.RequireCurrentUi(context);
                // A different view may have staged or committed while the domain read awaited.
                var currentInput = inputs.ReadFeatureInput(PlanningNativeViewsV1.Slot, PlanningFeatureContractV1.Create, context.Binding);
                if (currentInput.Revision != startingInput.Revision || currentInput.Original is { Pending: true })
                {
                    status.Text = "The shared Planning draft changed while Books context was being read. Inspect the newer draft before preparing again.";
                    return;
                }
                // No await between the revision check and Stage's existing host CAS.
                // No actor identities, target chats, execution calls or caller-created intent keys.
                var args = JsonSerializer.SerializeToElement(new
                {
                    title = title.Text, content = content.Text + "\n\nSaved Books planning reference v1 (passive; reread before acting):\n" +
                        saved.Snapshot.GetRawText() + "\nSnapshot SHA256: " + saved.SnapshotSha256,
                    acceptanceCriteria = criteria.Text
                });
                var state = PlanningNativeViewsV1.Stage(context.Host, PlanningFeatureContractV1.Create,
                    context.Binding, args, "Plan Books work: " + title.Text.Trim());
                status.Text = state.CanCommitDraft ? "Draft prepared only. Review and commit the host’s Create plan action; writing has not started." :
                    "Draft prepared only. Planning cannot be committed: " + (state.Reason ?? "check the optional Planning provider and version.");
            }
            catch (OperationCanceledException) { status.Text = "The chat changed or Books closed. Prepare a new plan in the selected chat."; }
            catch (Exception error) when (PlanningNativeViewsV1.Recoverable(error))
            { status.Text = "Plan was not prepared: " + error.Message + " The original host action is preserved."; }
            finally { busy = false; Refresh(); }
        }
        private void Changed(object? sender, DesktopConversationChangedEventArgs args) => Refresh();
        private void InputChanged(object? sender, DesktopFeatureInputChangedEventArgs args)
        { if (args.Slot == PlanningNativeViewsV1.Slot && args.ActionId == PlanningFeatureContractV1.Create) Refresh(); }
        private void Refresh()
        {
            if (disposed) return;
            var current = owner.IsCurrentUi(context);
            prepare.IsEnabled = current && !busy && context.Host is IDesktopFeatureInputHostV1;
            if (!current) { result.Text = "Chat changed. This view cannot prepare work for another chat. The original host action is preserved."; return; }
            if (context.Host is not IDesktopFeatureInputHostV1)
            { result.Text = "Optional Planning is unavailable on this host. Existing Books actions remain available."; return; }
            try
            {
                var data = PlanningNativeViewsV1.ReadResult(context.Host, PlanningFeatureContractV1.Create,
                    optional: true, context.Binding, out var message);
                result.Text = data is { } created ? "Original plan created at revision " +
                    created.GetProperty("task").GetProperty("revision").GetInt64() +
                    ". It is pending; chapter writing, review and export are not yet accepted." : message;
                var state = ((IDesktopFeatureInputHostV1)context.Host).ReadFeatureInput(
                    PlanningNativeViewsV1.Slot, PlanningFeatureContractV1.Create, context.Binding);
                if (state.Original is { Pending: true }) prepare.IsEnabled = false;
            }
            catch (Exception error) when (PlanningNativeViewsV1.Recoverable(error))
            { prepare.IsEnabled = false; result.Text = "The original Planning result is unavailable. Inspect the same host action; do not repeat creation."; }
        }
        public void Dispose()
        {
            if (disposed) return; disposed = true; prepare.IsEnabled = false;
            context.Host.ConversationChanged -= Changed;
            if (context.Host is IDesktopFeatureInputHostV1 input) input.FeatureInputChanged -= InputChanged;
        }
    }
}
