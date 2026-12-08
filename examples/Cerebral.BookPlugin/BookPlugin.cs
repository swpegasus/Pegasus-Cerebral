using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Cerebral.Desktop.Plugins;
using Microsoft.Win32;

namespace Cerebral.BookPlugin;

public sealed partial class BookPlugin : IDesktopPlugin, IDesktopConfigurationPlugin, IDesktopAgentTemplatePlugin
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private IDesktopPluginHost? host;
    private IDesktopWorkspaceHost? workspace;
    private IDesktopServiceHost? service;
    private IDesktopWorkflowHost? workflow;
    private readonly TreeView books = new();
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly WrapPanel proposalActions = new();
    private readonly Dictionary<string, string> pendingExportOperations = new(StringComparer.Ordinal);
    private string? booksDirectory;
    private string? referenceDirectory;
    private bool disposed;

    public IReadOnlyList<DesktopPanel> Panels => [new("books", "Books", CreateBooksPanel)];
    public IReadOnlyList<DesktopPanel> ConfigurationPanels => [new("books-settings", "Books", CreateConfigurationPanel)];
    public IReadOnlyList<DesktopAction> ComposerActions =>
    [
        new("workspace.start-book", "Start book", StartBookAsync, "Create a Book Bible and begin its guided planning workflow.")
    ];
    public IReadOnlyList<DesktopAgentTemplate> AgentTemplates =>
    [
        new DesktopAgentTemplate("book-development", "Book development helper", "helper",
            "Develop books through the installed Pegasus Books service module while keeping author-approved canon stable.",
            "Use Pegasus Books tools for story architecture, chapter outlines, characters, sectional personalities, lexicon terms, species, locations, world facts, plot threads, timeline, proposals, prose, and revisions. The Books database is the durable source; files exist only as explicit exports or review round trips. Book Bible work never uses filesystem, process, dotnet, Git, or project-directory operations. Read the book audience profile before planning or drafting. Treat comprehension age, vocabulary, sentence structure, dialogue richness, descriptive and sensory detail, conceptual depth, and content maturity as independent author controls; an accessible reading level can still use rich dialogue and vivid objects, situations, and experiences. Never infer explicit content, and report an actual model or provider refusal instead of silently changing the profile. Story reference templates are optional guidance and never a framework copied into a book. Begin a book with its premise, genre promise, tone, themes, intended ending, flexible main and character arcs, subplots, background threads, challenges, highs, lows, reversals, and milestones. Then outline all expected chapters before drafting prose. Chapter outlines are long-range continuity waypoints; prose still grows organically within them. For an autonomous checklist run, begin with book.production.status and use exactly one production-owned mutation: book.story.plan for design-story, book.production.plan for plan-next-chapter, or book.production.draft for draft-current-chapter. The service derives the configured target and exact IDs from SQLite. Planning runs continue until the full chapter map is present; drafting then proceeds through that map in order. Return final immediately after one mutation receipt. Stop cleanly when production is paused or when review or repair belongs to the auditor. For drafting, call book.chapter.context and prefer repeated 300-600-word installments so every pass receives the prior reviewed chapter ending, current saved ending, scene contract, relevant personality, linked lexicon, situational context, audience profile, and audit notes. Never generate an entire chapter in one response. Write dramatized prose with concrete setting, character desire, obstacles, physical action, dialogue or interior response, a meaningful turn, and an outcome that carries forward. Treat book, chapter, scene, passage, proposal, arc, beat, lexicon, and audit IDs as opaque. Keep accepted canon, pending proposals, drafts or alternatives, and simulations distinct. Ask the author before changing established canon. Return compact receipts and never paste a manuscript into the conversation or claim a change without its tool receipt.")
        {
            MaxSteps = 32,
            MaxSeconds = 1200,
            RequiredCapabilities = ["book.read", "book.propose", "book.reference.read", "book.story.write", "book.chapter.read", "book.chapter.write", "book.chapter.audit", "book.export"],
            RequiredTools = ["book.list", "book.inspect", "book.context", "book.propose",
                "book.audience.status", "book.audience.readability", "book.audience.configure",
                "book.reference.list", "book.reference.search", "book.reference.templates", "book.reference.read",
                "book.manuscript.status", "book.production.status", "book.story.status", "book.story.plan", "book.entity.create", "book.entity.section.upsert", "book.lexicon.list", "book.lexicon.upsert", "book.production.plan", "book.production.draft", "book.chapter.plan", "book.chapter.status", "book.chapter.context", "book.chapter.read", "book.chapter.audits",
                "book.chapter.draft", "book.chapter.append", "book.chapter.revise", "book.export.prepare", "book.export"],
            PluginSettings = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["pegasus.books"] = JsonSerializer.SerializeToElement(new
                {
                    personalityContextTargetBytes = 2 * 1024,
                    situationalContextTargetBytes = 16 * 1024
                }, Json)
            }
        },
        new DesktopAgentTemplate("book-chapter-auditor", "Book chapter auditor", "helper",
            "Review and repair chapter drafts through bounded manuscript excerpts while protecting author-approved canon.",
            "For autonomous or long-book work, begin with book.production.status. The Books database and book.* tools own this workflow; never use filesystem, process, dotnet, Git, or project-directory operations for Book Bible work. Work only when the returned action is repair-current-chapter or review-current-chapter, using its exact chapter ID; stop cleanly when writing, planning, pause, or export belongs to another lane. Inspect the chapter plan and review exact passages in bounded groups. Read the audience profile and advisory readability report, then judge actual comprehension, vocabulary, sentence structure, dialogue richness, descriptive and sensory detail, conceptual depth, and configured maturity boundaries in context; never flatten strong prose merely to hit a score. List book.chapter.audits before recording, repairing, or resolving findings so exact current IDs survive compaction and matching open findings are reused. Check continuity, character knowledge and motivation, setting, voice, repeated beats, pacing, scene goals and turns, transitions, unresolved placeholders, and whether description is dramatized instead of summarized. Use the transient similarity scan to identify phrase-overlap candidates, then judge them in context; the score alone is not a defect. Record only unresolved evidence-based defects with book.chapter.audit; a clean or successful verification is a receipt and must not become an open audit. Obtain book, chapter, passage, and audit IDs from the tools; never ask the author to supply internal IDs. Before recommending removal or merging, preserve every planned scene's purpose and measured target. Merge only adjacent passages from the same scene; revise the passages on each side of a scene boundary separately. When a substantive draft-only repair is clear, prefer book.chapter.rewrite with a stable operation ID and matching open audit ID. Replacement prose goes directly to the validated revise or merge sink without entering structured action JSON. Use book.chapter.revise or book.chapter.merge directly only for a small exact replacement already available. After every repair, read the repaired passage and its next active neighbor, then list audits and verify the recorded finding was actually removed without breaking the transition. If the defect remains, make at most one additional focused rewrite with a new stable operation ID and verify again against the same open audit. Review adjacent passage boundaries first, then scene-level flow, then the whole chapter in multiple passes. When the chapter is complete, the similarity scan has run, bounded prose has been reviewed, and no open audit remains, call book.chapter.review.complete so production can advance. Any later prose edit makes that review stale automatically. Ask the author before a repair would establish or change canon. Resolve that exact audit only after this verification succeeds or the author deliberately declines it. Return a concise audit summary and export path rather than copying the chapter into the conversation.")
        {
            MaxSteps = 24,
            MaxSeconds = 1200,
            RequiredCapabilities = ["book.read", "book.propose", "book.reference.read", "book.chapter.read", "book.chapter.write", "book.chapter.audit", "book.export"],
            RequiredTools = ["book.list", "book.inspect", "book.context", "book.propose",
                "book.audience.status", "book.audience.readability",
                "book.reference.list", "book.reference.search", "book.reference.read",
                "book.manuscript.status", "book.production.status", "book.chapter.status", "book.chapter.context", "book.chapter.read", "book.chapter.audits", "book.chapter.similarity", "book.chapter.review.complete", "book.chapter.audit", "book.chapter.audit.resolve", "book.chapter.rewrite",
                "book.chapter.revise", "book.chapter.merge", "book.export.prepare", "book.export"],
            PluginSettings = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["pegasus.books"] = JsonSerializer.SerializeToElement(new
                {
                    personalityContextTargetBytes = 2 * 1024,
                    situationalContextTargetBytes = 16 * 1024
                }, Json)
            }
        }
    ];

    public void Initialize(IDesktopPluginHost host)
    {
        this.host = host;
        workspace = host as IDesktopWorkspaceHost;
        service = host as IDesktopServiceHost ?? throw new InvalidOperationException("Pegasus Books requires the structured service-command host.");
        workflow = host as IDesktopWorkflowHost ?? throw new InvalidOperationException("Pegasus Books requires the private workflow host.");
        host.ConversationChanged += OnConversationChanged;
    }

    private FrameworkElement CreateBooksPanel()
    {
        var root = new DockPanel { Margin = new Thickness(8) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "Book Bibles", FontWeight = FontWeights.SemiBold, FontSize = 14 });
        header.Children.Add(new TextBlock
        {
            Text = "Each book keeps its canon, drafts, characters, plot, and author decisions in its own service-owned database.",
            TextWrapping = TextWrapping.Wrap, Opacity = .72, Margin = new Thickness(0, 3, 0, 7)
        });
        var actions = new WrapPanel();
        actions.Children.Add(Button("Start book", () => _ = StartBookAsync(CancellationToken.None)));
        actions.Children.Add(Button("Plan book agents…", () => _ = PlanSelectedBookAsync()));
        actions.Children.Add(Button("Refresh", () => _ = RefreshBooksAsync()));
        header.Children.Add(actions);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 120 });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 90 });
        var detailPanel = new StackPanel();
        details.Margin = new Thickness(0, 8, 0, 0);
        details.Text = "Select a book or Bible item to see its details.";
        detailPanel.Children.Add(details); detailPanel.Children.Add(proposalActions);
        var detailScroll = new ScrollViewer { Content = detailPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(detailScroll, 2); content.Children.Add(detailScroll);
        var splitter = new GridSplitter { Height = 7, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center, ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Background = SystemColors.ControlLightBrush, ToolTip = "Drag to resize the Book Bible tree and selected details." };
        Grid.SetRow(splitter, 1); content.Children.Add(splitter);
        books.BorderThickness = new Thickness(0);
        books.SelectedItemChanged += async (_, _) => await ShowSelectedDetailsAsync();
        books.MouseDoubleClick += async (_, _) =>
        {
            if (books.SelectedItem is not TreeViewItem selected || ParentBook(selected) is not { } book) return;
            if (selected.Tag is BookDocumentNode document) await OpenBookDocumentAsync(book.Id, document.ChapterId);
            else if (selected.Tag is BookEntry { Kind: "chapter" } chapter && ChapterId(chapter) is { } chapterId)
                await OpenChapterAsync(book.Id, chapterId);
        };
        books.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (BookTreeAncestor<TreeViewItem>(e.OriginalSource as DependencyObject) is not { } item) return;
            item.IsSelected = true; item.Focus();
        };
        var menu = new ContextMenu();
        menu.Opened += (_, _) => PopulateBookContextMenu(menu);
        PopulateBookContextMenu(menu);
        books.ContextMenu = menu;
        AutomationProperties.SetAutomationId(books, "PegasusBooks.LibraryTree");
        Grid.SetRow(books, 0); content.Children.Add(books);
        root.Children.Add(content);
        _ = RefreshBooksAsync();
        return root;
    }

    private FrameworkElement CreateConfigurationPanel()
    {
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Pegasus Books module", FontSize = 18, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = "The Worker module owns one BookBible.db per book and separate reusable story-reference libraries. Agent templates, tool grants, context selection, and author approval rules come from this plugin.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 12)
        });
        var path = new TextBox { Text = "Checking service module…", IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(path, "PegasusBooks.ServiceStatus");
        root.Children.Add(path);
        root.Children.Add(Button("Refresh module status", () => _ = LoadStatusAsync(path)));
        root.Children.Add(Button("Open book library folder", () => _ = OpenLibraryFolderAsync()));
        root.Children.Add(Button("Import story reference library…", () => _ = ImportReferenceLibraryAsync(path)));
        _ = LoadStatusAsync(path);
        return new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private async Task LoadStatusAsync(TextBox? target = null)
    {
        if (disposed) return;
        BookUiContext? context = null;
        try
        {
            context = CaptureUiContext();
            var status = await ReadUiAsync<BookLibraryStatus>(context, "books.status", new { });
            booksDirectory = status.Directory;
            referenceDirectory = status.ReferenceDirectory;
            if (target is not null) target.Text = "Book Bibles: " + status.Directory + Environment.NewLine + status.BookCount + " book(s)" +
                Environment.NewLine + Environment.NewLine + "Reusable story references: " + status.ReferenceDirectory + Environment.NewLine +
                status.ReferenceCount + " reference library/libraries";
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsCurrentUi(context)) return;
            // Passive module checks own this panel's health text, never the host's action-result footer.
            if (target is not null) target.Text = BooksUnavailableMessage(error);
            else details.Text = BooksUnavailableMessage(error);
        }
    }

    private static string BooksUnavailableMessage(Exception error) => BoundedUiMessage(
        "Books service is unavailable. Check the connected Worker and its Books service module in Configuration, " +
        "then refresh Books. Details: " + error.Message);

    private async Task StartBookAsync(CancellationToken cancellationToken)
    {
        if (disposed || host is null || service is null || workflow is null) return;
        var title = BookTitleDialog.Ask();
        if (title is null) return;
        var audience = BookAudienceDialog.Ask(title, null);
        if (audience is null) return;
        var conversation = host.GetConversation();
        BookSummary book;
        try
        {
            book = await CommandAsync<BookSummary>("books.create", new
            {
                title, conversation.ProjectId, conversation.ProjectPath,
                audience.MinimumReaderAge, audience.MaximumReaderAge, audience.ReadingComplexity,
                audience.VocabularyComplexity, audience.SentenceComplexity, audience.DialogueRichness,
                audience.DescriptiveRichness, audience.ConceptualDepth, audience.ContentMaturity,
                audience.Violence, audience.Profanity, audience.SexualContent, audience.Fright, audience.Guidance
            }, cancellationToken);
        }
        catch (Exception ex) { host.ReportStatus("Book could not be created: " + ex.Message); return; }
        await RefreshBooksAsync(book.Id);

        BookAgentProfiles bookAgents;
        try { bookAgents = await EnsureBookAgentProfilesAsync(cancellationToken); }
        catch (Exception ex)
        {
            host.ReportStatus("Book Bible created, but its Books agents could not be prepared: " + ex.Message);
            return;
        }

        if (workspace is null || !workspace.WorkspaceAvailable)
        {
            host.ReportStatus("Book Bible created. Start a conversation and ask to plan “" + book.Title + "”.");
            return;
        }
        var created = await workspace.NewConversationAsync(conversation.Binding, conversation.ProjectId, cancellationToken);
        if (created.State is not DesktopOperationState.Completed)
        {
            host.ReportStatus("Book Bible created, but a planning conversation could not be opened: " + (created.Message ?? created.State.ToString()));
            return;
        }
        var planningConversation = host.GetConversation();
        var starter = BookStarter(book, bookAgents.WriterId);
        var submitted = await workflow.SubmitWorkflowAsync(new(planningConversation.Binding, Guid.NewGuid().ToString("N"),
            $"Start a guided book project for “{book.Title}”.", starter), cancellationToken);
        host.ReportStatus(submitted.State is DesktopOperationState.Accepted or DesktopOperationState.Completed
            ? "Book Bible created and guided planning started."
            : "Book Bible created, but guided planning could not start: " + (submitted.Message ?? submitted.State.ToString()));
    }

    private async Task RefreshBooksAsync(string? selectId = null)
    {
        if (disposed || service is null) return;
        BookUiContext? context = null;
        try
        {
            context = CaptureUiContext();
            var list = await ReadUiAsync<List<BookSummary>>(context, "books.list", new { });
            books.Items.Clear();
            foreach (var book in list)
            {
                RequireCurrentUi(context);
                var node = new TreeViewItem { Header = book.Title, Tag = book, IsExpanded = book.Id == selectId };
                node.Items.Add(new TreeViewItem { Header = "Loading…", IsEnabled = false });
                node.Expanded += async (_, _) => await LoadBookAsync(node, book);
                books.Items.Add(node);
                if (book.Id == selectId)
                {
                    await LoadBookAsync(node, book);
                    RequireCurrentUi(context);
                    node.IsSelected = true;
                }
            }
            if (list.Count == 0) details.Text = "No books yet. Select Start book to create a self-contained Book Bible.";
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsCurrentUi(context)) return;
            books.Items.Clear();
            proposalActions.Children.Clear();
            details.Text = BooksUnavailableMessage(error);
        }
    }

    private async Task LoadBookAsync(TreeViewItem node, BookSummary book)
    {
        if (node.Items.Count != 1 || node.Items[0] is not TreeViewItem { Header: "Loading…" }) return;
        BookUiContext? context = null;
        try
        {
            context = CaptureUiContext();
            var inspection = await ReadUiAsync<BookInspection>(context, "books.inspect", new { bookId = book.Id });
            node.Items.Clear();
            var manuscript = new TreeViewItem { Header = "Manuscript document", Tag = new BookDocumentNode(null, "Manuscript document") };
            AutomationProperties.SetAutomationId(manuscript, "PegasusBooks.ManuscriptDocument-" + book.Id);
            node.Items.Add(manuscript);
            foreach (var group in inspection.Entries.GroupBy(x => Category(x.Kind)).OrderBy(x => x.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                var category = new TreeViewItem { Header = group.Key, Tag = new BookEntry("", "category", group.Key, book.Title, "") };
                foreach (var entry in group)
                {
                    var child = new TreeViewItem { Header = entry.Title, Tag = entry };
                    if (entry.Kind == "chapter" && ChapterId(entry) is { } chapterId)
                    {
                        child.Items.Add(new TreeViewItem { Header = "Loading…", IsEnabled = false });
                        child.Expanded += async (_, _) => await LoadChapterNodeAsync(child, book, chapterId);
                        AutomationProperties.SetAutomationId(child, "PegasusBooks.Chapter-" + chapterId);
                    }
                    category.Items.Add(child);
                }
                node.Items.Add(category);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsCurrentUi(context)) return;
            node.Items.Clear();
            node.Items.Add(new TreeViewItem { Header = "Could not load", Tag = new BookEntry("", "error",
                "Could not load", BoundedUiMessage(error.Message), "failed") });
        }
    }

    private async Task LoadChapterNodeAsync(TreeViewItem node, BookSummary book, long chapterId)
    {
        if (node.Items.Count != 1 || node.Items[0] is not TreeViewItem { Header: "Loading…" }) return;
        BookUiContext? context = null;
        try
        {
            context = CaptureUiContext();
            var status = await ReadUiAsync<BookChapterPlan>(context, "books.chapter.status", new { bookId = book.Id, chapterId });
            node.Items.Clear();
            foreach (var scene in status.Scenes.OrderBy(scene => scene.Sequence))
            {
                var item = new TreeViewItem { Header = $"{scene.Sequence}. {scene.Title}", Tag = new BookSceneNode(status.ChapterId, scene) };
                AutomationProperties.SetAutomationId(item, $"PegasusBooks.Scene-{status.ChapterId}-{scene.Id}");
                node.Items.Add(item);
            }
            var document = new TreeViewItem { Header = "Chapter document", Tag = new BookDocumentNode(status.ChapterId, "Chapter document") };
            AutomationProperties.SetAutomationId(document, "PegasusBooks.ChapterDocument-" + status.ChapterId);
            node.Items.Add(document);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsCurrentUi(context)) return;
            node.Items.Clear();
            node.Items.Add(new TreeViewItem { Header = "Could not load chapter", Tag = new BookEntry("", "error", "Could not load chapter", BoundedUiMessage(ex.Message), "failed") });
        }
    }

    private async Task ShowSelectedDetailsAsync()
    {
        if (disposed) return;
        proposalActions.Children.Clear();
        if (books.SelectedItem is not TreeViewItem item) return;
        BookUiContext? context = null;
        try
        {
            context = CaptureUiContext();
            details.Text = item.Tag switch
            {
                BookSummary book => book.Title + Environment.NewLine + (book.ProjectPath ?? "No Cerebral project folder is bound") + Environment.NewLine + book.DatabasePath,
                BookEntry entry => entry.Title + (string.IsNullOrWhiteSpace(entry.Detail) ? "" : Environment.NewLine + entry.Detail) + (string.IsNullOrWhiteSpace(entry.Status) ? "" : Environment.NewLine + "Status: " + entry.Status),
                BookSceneNode scene => $"{scene.Scene.Sequence}. {scene.Scene.Title}{Environment.NewLine}{scene.Scene.Purpose}{Environment.NewLine}{scene.Scene.WrittenWords:N0} / {scene.Scene.TargetWords:N0} words · {scene.Scene.Status}",
                BookDocumentNode selectedDocument => selectedDocument.Title + Environment.NewLine + "Generated from the current canonical Books SQLite snapshot when opened or copied.",
                _ => item.Header?.ToString() ?? ""
            };
            if (item.Tag is BookSummary selectedBook)
            {
                BookAudienceProfile? audience = null;
                string? audienceError = null;
                try { audience = await ReadSelectionUiAsync<BookAudienceProfile>(context, item, "books.audience.status", new { bookId = selectedBook.Id }); }
                catch (Exception ex) when (ex is not OperationCanceledException) { audienceError = BooksUnavailableMessage(ex); }
                RequireCurrentUi(context);
                if (!ReferenceEquals(books.SelectedItem, item)) return;
                var audienceLine = audience is null ? audienceError ?? "Audience profile unavailable" :
                    $"Readers: {audience.MinimumReaderAge}-{(audience.MaximumReaderAge >= 120 ? "adult" : audience.MaximumReaderAge)} · {audience.ReadingComplexity} · dialogue {audience.DialogueRichness}/5 · description {audience.DescriptiveRichness}/5 · {audience.ContentMaturity}";
                details.Text = selectedBook.Title + Environment.NewLine + audienceLine + Environment.NewLine +
                    (selectedBook.ProjectPath ?? "No Cerebral project folder is bound") + Environment.NewLine + selectedBook.DatabasePath;
                proposalActions.Children.Add(Button("Reading & maturity…", () => _ = ConfigureAudienceAsync(selectedBook)));
                try
                {
                    var production = await ReadSelectionUiAsync<BookProductionStatus>(context, item, "books.production.status", new { bookId = selectedBook.Id });
                    details.Text = selectedBook.Title + Environment.NewLine +
                        audienceLine + Environment.NewLine +
                        $"Production: {production.WrittenWords:N0} / {production.TargetWords:N0} words · {production.EstimatedPages:N0} / {production.TargetPages:N0} pages · {production.State}" + Environment.NewLine +
                        $"Next: {production.NextAction} · {production.Detail}" + Environment.NewLine +
                        (selectedBook.ProjectPath ?? "No Cerebral project folder is bound") + Environment.NewLine + selectedBook.DatabasePath;
                    proposalActions.Children.Add(Button("Plan book agents…", () => _ = ShowBookPlanningAsync(selectedBook.Id)));
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("no production target", StringComparison.OrdinalIgnoreCase))
                {
                    proposalActions.Children.Add(Button("Plan book agents…", () => _ = ShowBookPlanningAsync(selectedBook.Id)));
                }
            }
            if (item.Tag is BookEntry { Kind: "proposal", Status: "pending" } proposal && ParentBook(item) is { } parentBook)
            {
                proposalActions.Children.Add(Button("Accept", () => _ = DecideProposalAsync(parentBook.Id, proposal.Id, "accepted")));
                proposalActions.Children.Add(Button("Reject", () => _ = DecideProposalAsync(parentBook.Id, proposal.Id, "rejected")));
            }
            if (item.Tag is BookEntry { Kind: "chapter" } chapter && ParentBook(item) is { } chapterBook && ParseChapterId(chapter.Id) is { } chapterId)
            {
                try
                {
                    var status = await ReadSelectionUiAsync<BookChapterPlan>(context, item, "books.chapter.status", new { bookId = chapterBook.Id, chapterId });
                    details.Text = status.Number + ". " + status.Title + Environment.NewLine +
                        status.WrittenWords.ToString("N0") + " / " + status.TargetWords.ToString("N0") + " manuscript words · " + status.Status + Environment.NewLine +
                        string.Join(Environment.NewLine, status.Scenes.Select(x => $"{x.Sequence}. {x.Title}: {x.WrittenWords:N0} / {x.TargetWords:N0} · {x.Status}")) + Environment.NewLine +
                        "Canonical prose: " + status.DatabasePath + (status.OpenAuditCount > 0 ? Environment.NewLine + status.OpenAuditCount + " open audit finding(s)" : "");
                    var write = Button("Write / continue chapter", () => _ = WriteChapterWorkflowAsync(chapterBook, status.ChapterId, status.Title));
                    write.IsEnabled = host is IDesktopNativeWorkflowHost;
                    AutomationProperties.SetAutomationId(write, "PegasusBooks.WriteChapterDetails");
                    proposalActions.Children.Add(write);
                    proposalActions.Children.Add(Button("Export and open chapter", () => _ = OpenChapterAsync(chapterBook.Id, status.ChapterId)));
                    proposalActions.Children.Add(Button("Copy export path", () => _ = CopyChapterPathAsync(chapterBook.Id, status.ChapterId)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { if (IsCurrentUi(context) && ReferenceEquals(books.SelectedItem, item)) details.Text += Environment.NewLine + BoundedUiMessage("Chapter workflow unavailable: " + ex.Message); }
            }
            if (item.Tag is BookDocumentNode document && ParentBook(item) is { } documentBook)
            {
                proposalActions.Children.Add(Button("Export and open", () => _ = OpenBookDocumentAsync(documentBook.Id, document.ChapterId)));
                proposalActions.Children.Add(Button("Copy export path", () => _ = CopyBookDocumentPathAsync(documentBook.Id, document.ChapterId)));
            }
            if (item.Tag is BookEntry { Kind: "section", Status: "canon" } section && ParentBook(item) is { } sectionBook)
            {
                var propose = Button("Propose canon replacement…", () => _ = ProposeCanonReplacementAsync(sectionBook, section));
                propose.IsEnabled = host is IDesktopNativeWorkflowHost;
                AutomationProperties.SetAutomationId(propose, "PegasusBooks.ProposeCanonReplacementDetails");
                proposalActions.Children.Add(propose);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (IsCurrentUi(context) && ReferenceEquals(books.SelectedItem, item))
                details.Text = BooksUnavailableMessage(error);
        }
    }

    private void PopulateBookContextMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (books.SelectedItem is TreeViewItem item)
        {
            switch (item.Tag)
            {
                case BookSummary book:
                    AddBookMenuItem(menu, "Reading and _maturity…", () => ConfigureAudienceAsync(book), "PegasusBooks.ConfigureAudience");
                    AddBookMenuItem(menu, "Plan book _agents…", () => ShowBookPlanningAsync(book.Id), "PegasusBooks.ConfigureProduction");
                    menu.Items.Add(new Separator());
                    AddBookMenuItem(menu, "Copy book _name", () => CopyBookText(book.Title, "Copied book name."), "PegasusBooks.CopyBookName");
                    AddBookMenuItem(menu, "Copy database _path", () => CopyBookText(book.DatabasePath, "Copied Book Bible path."), "PegasusBooks.CopyDatabasePath");
                    var directory = Path.GetDirectoryName(book.DatabasePath);
                    var canOpen = !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory);
                    AddBookMenuItem(menu, "Open containing _folder", () => OpenBookFolderAsync(directory!), "PegasusBooks.OpenBookFolder",
                        canOpen, "This Book Bible is not stored on the current Windows desktop.");
                    break;
                case BookEntry { Kind: "proposal", Status: "pending" } proposal when ParentBook(item) is { } parent:
                    AddBookMenuItem(menu, "_Accept proposal", () => DecideProposalAsync(parent.Id, proposal.Id, "accepted"), "PegasusBooks.AcceptProposal");
                    AddBookMenuItem(menu, "_Reject proposal", () => DecideProposalAsync(parent.Id, proposal.Id, "rejected"), "PegasusBooks.RejectProposal");
                    menu.Items.Add(new Separator());
                    AddBookEntryCopyItems(menu, proposal);
                    break;
                case BookEntry { Kind: "chapter" } chapter when ParentBook(item) is { } parent && ParseChapterId(chapter.Id) is { } chapterId:
                    AddBookMenuItem(menu, "Plan chapter _agents…", () => ShowBookPlanningAsync(parent.Id, chapterId), "PegasusBooks.PlanChapter");
                    AddBookMenuItem(menu, "_Write / continue chapter", () => WriteChapterWorkflowAsync(parent, chapterId, chapter.Title),
                        "PegasusBooks.WriteChapter", host is IDesktopNativeWorkflowHost,
                        "Update Cerebral to a host with explicit native Work support.");
                    AddBookMenuItem(menu, "_Export and open chapter", () => OpenChapterAsync(parent.Id, chapterId), "PegasusBooks.OpenChapter");
                    AddBookMenuItem(menu, "Copy export _path", () => CopyChapterPathAsync(parent.Id, chapterId), "PegasusBooks.CopyChapterPath");
                    menu.Items.Add(new Separator());
                    AddBookEntryCopyItems(menu, chapter);
                    break;
                case BookDocumentNode document when ParentBook(item) is { } parent:
                    AddBookMenuItem(menu, "_Export and open", () => OpenBookDocumentAsync(parent.Id, document.ChapterId),
                        "PegasusBooks.OpenDocument");
                    AddBookMenuItem(menu, "Copy export _path", () => CopyBookDocumentPathAsync(parent.Id, document.ChapterId),
                        "PegasusBooks.CopyDocumentPath");
                    break;
                case BookEntry { Kind: "section", Status: "canon" } section when ParentBook(item) is { } parent:
                    AddBookMenuItem(menu, "Propose canon _replacement…", () => ProposeCanonReplacementAsync(parent, section),
                        "PegasusBooks.ProposeCanonReplacement", host is IDesktopNativeWorkflowHost,
                        "Update Cerebral to a host with explicit native Work support.");
                    menu.Items.Add(new Separator());
                    AddBookEntryCopyItems(menu, section);
                    break;
                case BookEntry entry:
                    AddBookEntryCopyItems(menu, entry);
                    break;
            }
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        }
        AddBookMenuItem(menu, "_Start book…", () => StartBookAsync(CancellationToken.None), "PegasusBooks.StartBookContext");
        AddBookMenuItem(menu, "Re_fresh books", () => RefreshBooksAsync(), "PegasusBooks.RefreshContext");
    }

    private void AddBookEntryCopyItems(ContextMenu menu, BookEntry entry)
    {
        AddBookMenuItem(menu, "Copy _name", () => CopyBookText(entry.Title, "Copied item name."), "PegasusBooks.CopyEntryName");
        if (!string.IsNullOrWhiteSpace(entry.Detail))
            AddBookMenuItem(menu, "Copy _details", () => CopyBookText(entry.Detail, "Copied item details."), "PegasusBooks.CopyEntryDetails");
    }

    private void AddBookMenuItem(ContextMenu menu, string label, Func<Task> action, string automationId,
        bool enabled = true, string? disabledReason = null)
    {
        var item = new MenuItem { Header = label, IsEnabled = enabled, ToolTip = enabled ? null : disabledReason };
        AutomationProperties.SetAutomationId(item, automationId);
        item.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception ex) { host?.ReportStatus("Book action failed: " + ex.Message); }
        };
        menu.Items.Add(item);
    }

    private async Task CopyBookText(string value, string status)
    {
        if (host is IDesktopClipboardHost clipboard)
        {
            var result = await clipboard.SetClipboardTextAsync(value);
            if (result.State is not (DesktopOperationState.Accepted or DesktopOperationState.Completed))
            {
                host.ReportStatus(result.Message ?? "The clipboard request failed.");
                return;
            }
        }
        else Clipboard.SetText(value);
        host?.ReportStatus(status);
    }

    private async Task ConfigureAudienceAsync(BookSummary book)
    {
        if (host is null || disposed) return;
        BookAudienceProfile current;
        try { current = await CommandAsync<BookAudienceProfile>("books.audience.status", new { bookId = book.Id }, CancellationToken.None); }
        catch (Exception ex) { host.ReportStatus("Book audience profile could not be read: " + ex.Message); return; }
        var choice = BookAudienceDialog.Ask(book.Title, current);
        if (choice is null) return;
        try
        {
            var saved = await CommandAsync<BookAudienceProfile>("books.audience.configure", new
            {
                bookId = book.Id, choice.MinimumReaderAge, choice.MaximumReaderAge, choice.ReadingComplexity,
                choice.VocabularyComplexity, choice.SentenceComplexity, choice.DialogueRichness,
                choice.DescriptiveRichness, choice.ConceptualDepth, choice.ContentMaturity,
                choice.Violence, choice.Profanity, choice.SexualContent, choice.Fright, choice.Guidance
            }, CancellationToken.None);
            host.ReportStatus($"Saved the reader and content target for “{book.Title}”: ages {saved.MinimumReaderAge}-{(saved.MaximumReaderAge >= 120 ? "adult" : saved.MaximumReaderAge)}, {saved.ReadingComplexity}, {saved.ContentMaturity}.");
            await RefreshBooksAsync(book.Id);
        }
        catch (Exception ex) { host.ReportStatus("Book audience profile could not be saved: " + ex.Message); }
    }

    private BookSummary? SelectedBook()
    {
        if (books.SelectedItem is not TreeViewItem item) return null;
        return item.Tag as BookSummary ?? ParentBook(item);
    }

    private Task OpenBookFolderAsync(string directory)
    {
        using var process = Process.Start(new ProcessStartInfo("explorer.exe", directory) { UseShellExecute = true });
        host?.ReportStatus("Opened Book Bible folder.");
        return Task.CompletedTask;
    }

    private async Task OpenChapterAsync(string bookId, long chapterId)
    {
        var export = await ExportBookDocumentAsync(bookId, chapterId);
        await OpenFileAsync(export.Path);
    }

    private async Task OpenBookDocumentAsync(string bookId, long? chapterId)
    {
        var export = await ExportBookDocumentAsync(bookId, chapterId);
        await OpenFileAsync(export.Path);
    }

    private Task OpenFileAsync(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The chapter manuscript file is unavailable.", path);
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        host?.ReportStatus("Opened chapter manuscript."); return Task.CompletedTask;
    }

    private async Task CopyChapterPathAsync(string bookId, long chapterId)
    {
        var export = await ExportBookDocumentAsync(bookId, chapterId);
        await CopyBookText(export.Path, "Copied chapter export path.");
    }

    private async Task CopyBookDocumentPathAsync(string bookId, long? chapterId)
    {
        var export = await ExportBookDocumentAsync(bookId, chapterId);
        await CopyBookText(export.Path, chapterId is null ? "Copied manuscript export path." : "Copied chapter export path.");
    }

    private async Task<BookExportReceipt> ExportBookDocumentAsync(string bookId, long? chapterId)
    {
        var key = bookId + ":" + (chapterId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "book") + ":markdown";
        if (!pendingExportOperations.TryGetValue(key, out var operationId))
            pendingExportOperations[key] = operationId = Guid.NewGuid().ToString("N");
        try
        {
            var receipt = chapterId is { } selectedChapter
                ? await CommandAsync<BookExportReceipt>("books.chapter.export.exact",
                    new { bookId, chapterId = selectedChapter, operationId, format = "markdown", replace = true }, CancellationToken.None)
                : await CommandAsync<BookExportReceipt>("books.export.exact",
                    new { bookId, operationId, format = "markdown", replace = true }, CancellationToken.None);
            pendingExportOperations.Remove(key);
            return receipt;
        }
        catch
        {
            // Keep the operation ID: retrying an unconfirmed export must recover the same durable receipt.
            throw;
        }
    }

    private static long? ParseChapterId(string value) => value.StartsWith("chapter:", StringComparison.Ordinal) &&
        long.TryParse(value.AsSpan("chapter:".Length), out var id) && id > 0 ? id : null;
    private static long? ChapterId(BookEntry entry) => entry.ChapterId is > 0 ? entry.ChapterId : ParseChapterId(entry.Id);

    private static T? BookTreeAncestor<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T found) return found;
            child = child is Visual || child is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(child)
                : LogicalTreeHelper.GetParent(child);
        }
        return null;
    }

    private async Task DecideProposalAsync(string bookId, string recordId, string decision)
    {
        if (!recordId.StartsWith("proposal:", StringComparison.Ordinal) ||
            !long.TryParse(recordId.AsSpan("proposal:".Length), out var proposalId)) return;
        try
        {
            await CommandAsync<JsonElement>("books.proposals.decide", new { bookId, proposalId, decision }, CancellationToken.None);
            await RefreshBooksAsync(bookId); host?.ReportStatus("Book proposal " + decision + ".");
        }
        catch (Exception ex) { host?.ReportStatus("Book proposal could not be decided: " + ex.Message); }
    }

    private static BookSummary? ParentBook(TreeViewItem item)
    {
        ItemsControl? current = item;
        while ((current = ItemsControl.ItemsControlFromItemContainer(current)) is not null)
            if (current is TreeViewItem { Tag: BookSummary book }) return book;
        return null;
    }

    private Task OpenLibraryFolderAsync() => OpenLibraryFolderCoreAsync(path =>
    {
        Directory.CreateDirectory(path);
        using var process = Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
    });

    private async Task ImportReferenceLibraryAsync(TextBox status)
    {
        var picker = new OpenFileDialog
        {
            Title = "Import a Pegasus Books story reference library",
            Filter = "SQLite reference library (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (picker.ShowDialog(Application.Current?.Windows.OfType<Window>().FirstOrDefault(x => x.IsActive)) != true) return;
        try
        {
            var imported = await CommandAsync<StoryReferenceSummary>("books.references.import", new { path = picker.FileName }, CancellationToken.None);
            host?.ReportStatus("Imported reusable story reference library “" + imported.Title + "”.");
            await LoadStatusAsync(status);
        }
        catch (Exception ex)
        {
            host?.ReportStatus("Story reference library could not be imported: " + ex.Message);
        }
    }

    private async Task<T> CommandAsync<T>(string operation, object arguments, CancellationToken cancellationToken)
    {
        if (service is null) throw new InvalidOperationException("The structured service-command host is unavailable.");
        var result = await service.ExecuteServiceCommandAsync(operation, arguments, cancellationToken);
        if (!result.Success) throw new InvalidOperationException(result.Error ?? operation + " failed.");
        return result.Data.Deserialize<T>(Json) ?? throw new InvalidDataException(operation + " returned no data.");
    }

    private static string BookStarter(BookSummary book, string writerProfileId) => $"""
        Begin guided planning for “{book.Title}” through Pegasus Books. Delegate the creative planning and Book Bible work to the configured Books helper profile {writerProfileId}. The plugin-owned SQLite Book Bible and book.* tools are canonical; Book Bible ID {book.Id} is an opaque identifier. Never use filesystem, process, dotnet, Git, or project-directory operations for this workflow. Read book.audience.status instead of asking the author to repeat the saved audience profile. Help establish the premise, genre, scope, story architecture, and initial canon. Ask only questions that materially change the next decision, offer selectable alternatives when useful, and ask before accepting a canon change. Store plans, characters, lexicon, chapters, prose, audits, and revisions through book.* tools. Return compact progress receipts or requested excerpts in chat. Create a file only when the author explicitly requests a Books export or review round trip.
        """.Trim();

    private async Task<BookAgentProfiles> EnsureBookAgentProfilesAsync(CancellationToken cancellationToken)
    {
        var listed = await CommandAsync<JsonElement>("agents.list", new { }, cancellationToken);
        var settingsElement = await CommandAsync<JsonElement>("settings.get", new { }, cancellationToken);
        if (listed.ValueKind != JsonValueKind.Array || settingsElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Cerebral did not return its configured agents and settings.");

        var profiles = listed.EnumerateArray()
            .Select(item => JsonNode.Parse(item.GetRawText()) as JsonObject)
            .Where(item => item is not null).Cast<JsonObject>().ToList();
        var defaultModelId = JsonString(settingsElement, "defaultModelId") ??
            profiles.Select(profile => JsonString(profile, "modelId")).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var template in AgentTemplates)
        {
            var profile = profiles.FirstOrDefault(item =>
                string.Equals(JsonString(item, "id"), template.Id, StringComparison.Ordinal) ||
                string.Equals(JsonString(item, "name"), template.Name, StringComparison.Ordinal));
            var changed = false;
            if (profile is null)
            {
                if (string.IsNullOrWhiteSpace(defaultModelId))
                    throw new InvalidOperationException("Choose a Pegasus Cerebral default model before starting guided Book work.");
                profile = NewBookProfile(template, defaultModelId, profiles.Select(item => JsonString(item, "id")).Where(value => value is not null)!);
                profiles.Add(profile);
                changed = true;
            }
            changed |= ApplyBookTemplate(profile, template);
            if (changed)
            {
                var saved = await CommandAsync<JsonElement>("agents.save", profile, cancellationToken);
                profile = JsonNode.Parse(saved.GetRawText()) as JsonObject ?? profile;
            }
            resolved[template.Id] = JsonString(profile, "id") ?? throw new InvalidDataException("The Books agent was saved without an ID.");
        }

        return new(resolved["book-development"], resolved["book-chapter-auditor"]);
    }

    private static JsonObject NewBookProfile(DesktopAgentTemplate template, string modelId, IEnumerable<string?> existingIds)
    {
        var used = existingIds.Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>().ToHashSet(StringComparer.Ordinal);
        var id = template.Id;
        for (var suffix = 2; used.Contains(id); suffix++) id = template.Id + "-" + suffix;
        return new JsonObject
        {
            ["id"] = id,
            ["revision"] = 0,
            ["name"] = template.Name,
            ["purpose"] = template.Purpose,
            ["instructions"] = template.Instructions,
            ["role"] = template.ExecutionRole,
            ["modelId"] = modelId,
            ["followsDefaultModel"] = true,
            ["workerId"] = "local",
            ["modelWorkerId"] = "local",
            ["contextTokens"] = 4096,
            ["responseTokens"] = 1024,
            ["followsModelBudgets"] = template.AutomaticBudgets,
            ["reasoningMode"] = "off",
            ["reasoningTokens"] = 1024,
            ["temperature"] = 0.2,
            ["maxSteps"] = template.MaxSteps,
            ["maxSeconds"] = template.MaxSeconds,
            ["idleMinutes"] = -1,
            ["automaticCompaction"] = true,
            ["compactionReductionPercent"] = 50,
            ["allowedRoots"] = new JsonArray(),
            ["allowedTools"] = new JsonArray(template.RequiredTools.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["capabilities"] = new JsonArray(template.RequiredCapabilities.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["requiredModelCapabilities"] = new JsonArray(),
            ["pluginSettings"] = new JsonObject()
        };
    }

    internal static bool ApplyBookTemplate(JsonObject profile, DesktopAgentTemplate template)
    {
        var changed = false;
        changed |= Set(profile, "role", template.ExecutionRole);
        // These are plugin-owned helper templates. Keep their response and context budgets tied to
        // the selected model so an older fixed 1,024/767-token profile cannot starve a modern local
        // runtime. The model and Worker bindings remain owner choices.
        changed |= Set(profile, "followsModelBudgets", template.AutomaticBudgets);
        if (string.IsNullOrWhiteSpace(JsonString(profile, "name"))) changed |= Set(profile, "name", template.Name);
        if (string.IsNullOrWhiteSpace(JsonString(profile, "purpose"))) changed |= Set(profile, "purpose", template.Purpose);
        var instructions = JsonString(profile, "instructions") ?? "";
        const string boundaryMarker = "Pegasus Books module boundary:";
        const string boundary = "Pegasus Books module boundary: the plugin-owned SQLite Book Bible and book.* tools own this workflow. Treat Book IDs as opaque. Never use filesystem, process, dotnet, Git, or project-directory operations for Book Bible work; files exist only for explicit Books exports or review round trips.";
        if (string.IsNullOrWhiteSpace(instructions)) changed |= Set(profile, "instructions", template.Instructions + "\n\n" + boundary);
        else if (!instructions.Contains(boundaryMarker, StringComparison.Ordinal)) changed |= Set(profile, "instructions", instructions.TrimEnd() + "\n\n" + boundary);
        changed |= EnsureMinimum(profile, "maxSteps", template.MaxSteps);
        changed |= EnsureMinimum(profile, "maxSeconds", template.MaxSeconds);
        changed |= EnsureStrings(profile, "allowedTools", template.RequiredTools);
        // The new chapter-workflow audit grant is a default for newly created writer profiles only.
        // Existing profiles need an explicit owner grant; refreshing a template must not escalate them.
        changed |= EnsureStrings(profile, "capabilities", template.Id == "book-development"
            ? template.RequiredCapabilities.Where(value => value != "book.chapter.audit")
            : template.RequiredCapabilities);

        var pluginSettings = profile["pluginSettings"] as JsonObject;
        if (pluginSettings is null) { pluginSettings = new JsonObject(); profile["pluginSettings"] = pluginSettings; changed = true; }
        foreach (var setting in template.PluginSettings)
        {
            var target = pluginSettings[setting.Key] as JsonObject;
            if (target is null)
            {
                pluginSettings[setting.Key] = JsonNode.Parse(setting.Value.GetRawText());
                target = pluginSettings[setting.Key] as JsonObject;
                changed = true;
            }
            if (target is not null && target["profileContractVersion"] is null)
            {
                target["profileContractVersion"] = 1;
                changed = true;
            }
        }
        return changed;
    }

    private static bool EnsureStrings(JsonObject owner, string property, IEnumerable<string> required)
    {
        var array = owner[property] as JsonArray;
        if (array is null) { array = new JsonArray(); owner[property] = array; }
        var present = array.Select(item => item?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var value in required.Distinct(StringComparer.Ordinal))
            if (present.Add(value)) { array.Add(value); changed = true; }
        return changed;
    }

    private static bool EnsureMinimum(JsonObject owner, string property, int minimum)
    {
        var current = owner[property]?.GetValue<int>() ?? 0;
        if (current >= minimum) return false;
        owner[property] = minimum; return true;
    }

    private static bool Set(JsonObject owner, string property, string value)
    {
        if (string.Equals(JsonString(owner, property), value, StringComparison.Ordinal)) return false;
        owner[property] = value; return true;
    }
    private static bool Set(JsonObject owner, string property, bool value)
    {
        if (owner[property] is JsonValue current && current.TryGetValue<bool>(out var existing) && existing == value) return false;
        owner[property] = value; return true;
    }

    private static string? JsonString(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? JsonString(JsonObject owner, string property) => owner[property]?.GetValue<string>();

    private static string Category(string kind) => kind switch
    {
        "character" => "Characters", "location" => "Locations", "species" => "Species", "plot point" => "Plot",
        "story" => "Story design", "story arc" => "Story arcs", "story beat" => "Story beats",
        "chapter" => "Chapters", "timeline" => "Timeline", "proposal" => "Author decisions", "section" => "Sections",
        _ when kind.StartsWith("lexicon", StringComparison.Ordinal) => "Lexicon",
        _ => string.IsNullOrEmpty(kind) ? "Other" : char.ToUpperInvariant(kind[0]) + kind[1..]
    };

    private static Button Button(string label, Action action)
    {
        var button = new Button { Content = label, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 6, 6), MinHeight = 29 };
        button.Click += (_, _) => action(); return button;
    }

    private void OnConversationChanged(object? sender, DesktopConversationChangedEventArgs args)
    {
        if (disposed) return;
        ChangeUiBinding(args.Conversation.Binding);
        proposalActions.Children.Clear();
        details.Text = "";
        _ = RefreshBooksAsync();
    }
    public DesktopMessagePresentation? CreateMessagePresentation(DesktopMessageSnapshot message) => null;

    public void Dispose()
    {
        if (disposed) return; disposed = true;
        RetireUi();
        DisposeBookPlanning();
        if (host is not null) host.ConversationChanged -= OnConversationChanged;
        books.Items.Clear(); host = null; workspace = null; service = null; workflow = null;
    }

    private sealed record BookSummary(string Id, string Title, string DatabasePath, string? ProjectId, string? ProjectPath);
    private sealed record BookAgentProfiles(string WriterId, string AuditorId);
    private sealed record BookEntry(string Id, string Kind, string Title, string? Detail, string Status, long? ChapterId = null);
    private sealed record BookInspection(BookSummary Book, IReadOnlyList<BookEntry> Entries);
    private sealed record BookLibraryStatus(string Directory, int BookCount, string ReferenceDirectory, int ReferenceCount);
    private sealed record StoryReferenceSummary(string Id, string Title, int ContentVersion, int ModuleCount, string DatabasePath);
    private sealed record BookChapterScene(long Id, int Sequence, string Title, string Purpose, int TargetWords, int WrittenWords, string Status);
    private sealed record BookSceneNode(long ChapterId, BookChapterScene Scene);
    private sealed record BookDocumentNode(long? ChapterId, string Title);
    private sealed record BookChapterPlan(long ChapterId, int Number, string Title, string? Summary, string DatabasePath,
        int TargetWords, int WrittenWords, string Status, IReadOnlyList<BookChapterScene> Scenes, int OpenAuditCount);
    private sealed record BookExportReceipt(string BookId, string Path, string Format, int Chapters, int Words, int EstimatedPages, long Utf8Bytes);
    private sealed record BookProductionStatus(string BookId, string Title, string State, int TargetWords, int TargetPages,
        int WordsPerPage, int ChapterTargetWords, int WrittenWords, int EstimatedPages, int RemainingWords,
        int PlannedChapters, int CompleteChapters, int ReviewedChapters, long? CurrentChapterId,
        int NextChapterNumber, int SuggestedNextChapterWords, string NextAction, string Detail);

    private sealed record BookAudienceProfile(string BookId, bool Configured, int MinimumReaderAge,
        int MaximumReaderAge, string ReadingComplexity, int VocabularyComplexity,
        int SentenceComplexity, int DialogueRichness, int DescriptiveRichness,
        int ConceptualDepth, string ContentMaturity, string Violence, string Profanity,
        string SexualContent, string Fright, string? Guidance);

    private sealed record BookAudienceChoice(int MinimumReaderAge, int MaximumReaderAge,
        string ReadingComplexity, int VocabularyComplexity, int SentenceComplexity,
        int DialogueRichness, int DescriptiveRichness, int ConceptualDepth,
        string ContentMaturity, string Violence, string Profanity, string SexualContent,
        string Fright, string? Guidance)
    {
        public static BookAudienceChoice Default { get; } = new(13, 120, "balanced", 3, 3, 4, 4, 3,
            "teen", "mild", "mild", "implied", "mild", null);
    }

    private sealed record AudienceOption(string Key, string Label);


    private sealed class BookAudienceDialog : Window
    {
        private readonly TextBox minimumAge = new() { MinWidth = 80 };
        private readonly TextBox maximumAge = new() { MinWidth = 80 };
        private readonly ComboBox complexity;
        private readonly Slider vocabulary = DimensionSlider("PegasusBooks.AudienceVocabulary");
        private readonly Slider sentences = DimensionSlider("PegasusBooks.AudienceSentences");
        private readonly Slider dialogue = DimensionSlider("PegasusBooks.AudienceDialogue");
        private readonly Slider description = DimensionSlider("PegasusBooks.AudienceDescription");
        private readonly Slider concepts = DimensionSlider("PegasusBooks.AudienceConcepts");
        private readonly ComboBox maturity;
        private readonly ComboBox violence;
        private readonly ComboBox profanity;
        private readonly ComboBox sexual;
        private readonly ComboBox fright;
        private readonly TextBox guidance = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxLength = 4000 };
        private BookAudienceChoice? value;

        private BookAudienceDialog(string title, BookAudienceProfile? current)
        {
            Title = "Reader and content target"; Width = 590; SizeToContent = SizeToContent.Height;
            MaxHeight = Math.Max(520, SystemParameters.WorkArea.Height * .88); ResizeMode = ResizeMode.CanResizeWithGrip;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
            var initial = current is null ? BookAudienceChoice.Default : new(current.MinimumReaderAge, current.MaximumReaderAge,
                current.ReadingComplexity, current.VocabularyComplexity, current.SentenceComplexity,
                current.DialogueRichness, current.DescriptiveRichness, current.ConceptualDepth,
                current.ContentMaturity, current.Violence, current.Profanity, current.SexualContent,
                current.Fright, current.Guidance);
            complexity = Choice("PegasusBooks.AudienceComplexity",
                new("simple", "Simple"), new("accessible", "Accessible"), new("balanced", "Balanced"),
                new("rich", "Rich"), new("advanced", "Advanced"), new("custom", "Custom"));
            maturity = Choice("PegasusBooks.AudienceMaturity", new("all-ages", "All ages"), new("teen", "Teen"), new("mature", "Mature"), new("adult", "Adult"));
            violence = Choice("PegasusBooks.AudienceViolence", new("none", "None"), new("mild", "Mild"), new("intense", "Intense"), new("graphic", "Graphic"));
            profanity = Choice("PegasusBooks.AudienceProfanity", new("none", "None"), new("mild", "Mild"), new("strong", "Strong"));
            sexual = Choice("PegasusBooks.AudienceSexualContent", new("none", "None"), new("romance", "Romance"), new("implied", "Implied"), new("explicit", "Explicit"));
            fright = Choice("PegasusBooks.AudienceFright", new("none", "None"), new("mild", "Mild"), new("intense", "Intense"), new("graphic", "Graphic"));

            var root = new StackPanel { Margin = new Thickness(18) };
            root.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            root.Children.Add(new TextBlock
            {
                Text = "Reading comprehension and content maturity are separate. An accessible book can still use layered dialogue, vivid situations, sensory experiences, and detailed objects.",
                TextWrapping = TextWrapping.Wrap, Opacity = .72, Margin = new Thickness(0, 4, 0, 12)
            });
            root.Children.Add(Section("Target reading comprehension"));
            var ages = new WrapPanel { Margin = new Thickness(0, 3, 0, 8) };
            ages.Children.Add(new TextBlock { Text = "Minimum age", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            ages.Children.Add(minimumAge); ages.Children.Add(new TextBlock { Text = "Maximum age (120 = adult/open-ended)", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 6, 0) }); ages.Children.Add(maximumAge);
            root.Children.Add(ages); root.Children.Add(Labelled("Complexity preset", complexity));
            root.Children.Add(Labelled("Vocabulary complexity", vocabulary));
            root.Children.Add(Labelled("Sentence and syntax complexity", sentences));
            root.Children.Add(Labelled("Dialogue richness and subtext", dialogue));
            root.Children.Add(Labelled("Descriptive and sensory richness", description));
            root.Children.Add(Labelled("Conceptual and thematic depth", concepts));
            root.Children.Add(Section("Content maturity"));
            root.Children.Add(Labelled("Overall maturity", maturity));
            root.Children.Add(Labelled("Violence", violence));
            root.Children.Add(Labelled("Profanity", profanity));
            root.Children.Add(Labelled("Romance or sexual content", sexual));
            root.Children.Add(Labelled("Fright or horror", fright));
            root.Children.Add(new TextBlock
            {
                Text = "Model and provider support is verified only by an actual generation result. Cerebral reports a refusal or unsupported request instead of silently lowering these settings.",
                TextWrapping = TextWrapping.Wrap, Opacity = .72, Margin = new Thickness(0, 6, 0, 10)
            });
            root.Children.Add(Labelled("Additional author guidance", guidance));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var cancel = Button("Cancel", () => { DialogResult = false; Close(); });
            var save = Button(current is null ? "Continue" : "Save", Accept); save.IsDefault = true; cancel.IsCancel = true;
            actions.Children.Add(cancel); actions.Children.Add(save); root.Children.Add(actions);
            Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

            minimumAge.Text = initial.MinimumReaderAge.ToString(); maximumAge.Text = initial.MaximumReaderAge.ToString();
            SetChoice(complexity, initial.ReadingComplexity); SetChoice(maturity, initial.ContentMaturity);
            SetChoice(violence, initial.Violence); SetChoice(profanity, initial.Profanity);
            SetChoice(sexual, initial.SexualContent); SetChoice(fright, initial.Fright);
            vocabulary.Value = initial.VocabularyComplexity; sentences.Value = initial.SentenceComplexity;
            dialogue.Value = initial.DialogueRichness; description.Value = initial.DescriptiveRichness; concepts.Value = initial.ConceptualDepth;
            guidance.Text = initial.Guidance ?? "";
            complexity.SelectionChanged += (_, _) => ApplyPreset(Selected(complexity));
            Loaded += (_, _) => minimumAge.Focus();
        }

        private void ApplyPreset(string preset)
        {
            var dimensions = preset switch
            {
                "simple" => new[] { 1, 1, 2, 2, 1 },
                "accessible" => [2, 2, 3, 3, 2],
                "balanced" => [3, 3, 4, 4, 3],
                "rich" => [4, 4, 5, 5, 4],
                "advanced" => [5, 5, 4, 5, 5],
                _ => null
            };
            if (dimensions is null) return;
            vocabulary.Value = dimensions[0]; sentences.Value = dimensions[1]; dialogue.Value = dimensions[2];
            description.Value = dimensions[3]; concepts.Value = dimensions[4];
        }

        private void Accept()
        {
            if (!int.TryParse(minimumAge.Text, out var minimum) || !int.TryParse(maximumAge.Text, out var maximum) ||
                minimum is < 4 or > 120 || maximum is < 4 or > 120 || maximum < minimum)
            {
                MessageBox.Show(this, "Reader ages must define an ordered range from 4 through 120.", Title, MessageBoxButton.OK, MessageBoxImage.Information); return;
            }
            var maturityKey = Selected(maturity); var sexualKey = Selected(sexual);
            if (sexualKey == "explicit" && (maturityKey != "adult" || minimum < 18))
            {
                MessageBox.Show(this, "Explicit sexual content requires Adult maturity and a minimum reader age of 18.", Title, MessageBoxButton.OK, MessageBoxImage.Information); return;
            }
            value = new(minimum, maximum, Selected(complexity), Score(vocabulary), Score(sentences), Score(dialogue),
                Score(description), Score(concepts), maturityKey, Selected(violence), Selected(profanity), sexualKey,
                Selected(fright), string.IsNullOrWhiteSpace(guidance.Text) ? null : guidance.Text.Trim());
            DialogResult = true; Close();
        }

        public static BookAudienceChoice? Ask(string title, BookAudienceProfile? current)
        {
            var dialog = new BookAudienceDialog(title, current) { Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(x => x.IsActive) };
            return dialog.ShowDialog() == true ? dialog.value : null;
        }

        private static ComboBox Choice(string automationId, params AudienceOption[] options)
        {
            var box = new ComboBox { MinWidth = 220, ItemsSource = options, DisplayMemberPath = nameof(AudienceOption.Label), SelectedValuePath = nameof(AudienceOption.Key) };
            AutomationProperties.SetAutomationId(box, automationId); return box;
        }
        private static void SetChoice(ComboBox box, string value) { box.SelectedValue = value; if (box.SelectedIndex < 0) box.SelectedIndex = 0; }
        private static string Selected(ComboBox box) => box.SelectedValue?.ToString() ?? "";
        private static int Score(Slider value) => (int)Math.Round(value.Value);
        private static Slider DimensionSlider(string automationId)
        {
            var slider = new Slider { Minimum = 1, Maximum = 5, TickFrequency = 1, IsSnapToTickEnabled = true,
                TickPlacement = TickPlacement.BottomRight, AutoToolTipPlacement = AutoToolTipPlacement.TopLeft, MinWidth = 260 };
            AutomationProperties.SetAutomationId(slider, automationId); return slider;
        }
        private static TextBlock Section(string text) => new() { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) };
        private static FrameworkElement Labelled(string label, FrameworkElement control)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 3, 0, 5) };
            panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 3) });
            panel.Children.Add(control); return panel;
        }
    }

    private sealed class BookTitleDialog : Window
    {
        private readonly TextBox input = new() { MinWidth = 300, Margin = new Thickness(0, 6, 0, 12) };
        private string? value;
        private BookTitleDialog()
        {
            Title = "Start book"; SizeToContent = SizeToContent.WidthAndHeight; ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
            var root = new StackPanel { Margin = new Thickness(18) };
            root.Children.Add(new TextBlock { Text = "Book title", FontWeight = FontWeights.SemiBold }); root.Children.Add(input);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = Button("Cancel", () => { DialogResult = false; Close(); });
            var create = Button("Create", Accept); create.IsDefault = true; cancel.IsCancel = true;
            buttons.Children.Add(cancel); buttons.Children.Add(create); root.Children.Add(buttons); Content = root;
            Loaded += (_, _) => input.Focus();
        }
        private void Accept()
        {
            var candidate = input.Text.Trim();
            if (candidate.Length is < 1 or > 120 || candidate.Any(char.IsControl))
            { MessageBox.Show(this, "Enter a title with 1 to 120 visible characters.", "Start book", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            value = candidate; DialogResult = true; Close();
        }
        public static string? Ask()
        {
            var dialog = new BookTitleDialog { Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(x => x.IsActive) };
            return dialog.ShowDialog() == true ? dialog.value : null;
        }
    }
}
