using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Cerebral.Core;
using Cerebral.Desktop;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Desktop.Tests;

// Local optional Books tests; excluded from a no-Books source publication.
public static partial class Program
{
    private static int CheckSeededBook(string fixture) { BookExample(fixture); return checks; }

    private static int BookExampleInChild(string sourceManifest)
    {
        var fixture = Path.Combine(Path.GetTempPath(), "PegasusCerebral.BookPluginTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try
        {
            var catalog = new DesktopPluginCatalog(fixture);
            var seeded = catalog.SeedBundled(Path.GetFullPath(sourceManifest));
            Assert(seeded is { Enabled: true, Id: "pegasus.books" }, "A fresh bundled Books package must seed enabled.");
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--book-child"); start.ArgumentList.Add(fixture);
            using var child = Process.Start(start) ?? throw new IOException("Could not start the isolated Books plugin check.");
            var output = child.StandardOutput.ReadToEndAsync(); var error = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(30_000)) { child.Kill(true); child.WaitForExit(); throw new TimeoutException("The isolated Books plugin check exceeded 30 seconds."); }
            var text = output.GetAwaiter().GetResult(); var errors = error.GetAwaiter().GetResult();
            if (child.ExitCode != 0) throw new InvalidOperationException("Books plugin check failed: " + errors + text);
            using var result = JsonDocument.Parse(text);
            nativePanelLayout = result.RootElement.GetProperty("nativePanelLayout").Clone();
            return result.RootElement.GetProperty("bookChecks").GetInt32();
        }
        finally
        {
            var resolved = Path.GetFullPath(fixture);
            if (resolved.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(resolved).StartsWith("PegasusCerebral.BookPluginTests-", StringComparison.Ordinal) && Directory.Exists(resolved))
                Directory.Delete(resolved, true);
        }
    }

    private static void BookExample(string fixture)
    {
        var catalog = new DesktopPluginCatalog(fixture);
        var dataRoot = Path.Combine(fixture, "plugin-data");
        var fixtureBook = new { id = "book-fixture", title = "Fixture book", databasePath = Path.Combine(dataRoot, "Books", "BookBible.db"), projectId = "fixture-project", projectPath = @"C:\Fixture\Book" };
        var savedWorkflowStatus = "Running";
        var bookServiceCalls = new List<(string Operation, JsonElement Arguments)>();
        Task<DesktopServiceCommandResult> BookService(string operation, object arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bookServiceCalls.Add((operation, CerebralJson.Element(arguments)));
            var value = operation switch
            {
                "books.status" => CerebralJson.Element(new
                {
                    directory = Path.Combine(dataRoot, "Books"), bookCount = 0,
                    referenceDirectory = Path.Combine(dataRoot, "ReferenceLibraries"), referenceCount = 1
                }),
                "books.list" => CerebralJson.Element(new[] { fixtureBook }),
                "books.inspect" => CerebralJson.Element(new { book = fixtureBook,
                    entries = new object[] {
                        new { id = "chapter:7", kind = "chapter", title = "A fixture chapter", detail = "A planned movement.", status = "planned", chapterId = 7 },
                        new { id = "section:11", kind = "section", title = "Mira · Baseline", detail = "Mira checks evidence before acting.", status = "canon", chapterId = (long?)null }
                    } }),
                "books.chapter.status" => CerebralJson.Element(new { chapterId = 7, number = 1, title = "A fixture chapter",
                    databasePath = fixtureBook.databasePath, targetWords = 1000, writtenWords = 0, status = "planned",
                    scenes = new[] {
                        new { id = 71, sequence = 1, title = "Arrival", purpose = "Discover the misplaced robot.", targetWords = 500, writtenWords = 0, status = "planned" },
                        new { id = 72, sequence = 2, title = "Return", purpose = "Return it safely.", targetWords = 500, writtenWords = 0, status = "planned" }
                    }, openAuditCount = 0 }),
                "books.canon.section.read" => CerebralJson.Element(new { bookId = "book-fixture", sectionId = 11, revision = 2, title = "Baseline", body = "Mira checks evidence before acting.", status = "canon" }),
                "books.export.exact" => CerebralJson.Element(new { bookId = "book-fixture", path = Path.Combine(dataRoot, "Fixture-book.md"), format = "markdown", chapters = 1, words = 0, estimatedPages = 0, utf8Bytes = 0 }),
                "books.chapter.export.exact" => CerebralJson.Element(new { bookId = "book-fixture", path = Path.Combine(dataRoot, "Fixture-chapter.md"), format = "markdown", chapters = 1, words = 0, estimatedPages = 0, utf8Bytes = 0 }),
                "jobs.workflow.get" => CerebralJson.Element(new { status = savedWorkflowStatus }),
                _ => CerebralJson.Element(null)
            };
            return Task.FromResult(operation is "books.status" or "books.list" or "books.inspect" or "books.chapter.status" or
                "books.canon.section.read" or "books.export.exact" or "books.chapter.export.exact" or "jobs.workflow.get"
                ? new DesktopServiceCommandResult(true, value)
                : new DesktopServiceCommandResult(false, value, "Fixture command unavailable."));
        }
        var configurationHost = new DesktopPluginHostAdapter(Dispatcher.CurrentDispatcher, _ => { }, dataRoot, BookService);
        using (var configuration = new DesktopPluginRuntime(catalog, configurationHost, Dispatcher.CurrentDispatcher))
        {
            configuration.LoadEnabled();
            var status = configuration.Status.Single();
            Assert(status.Loaded, "The Books DLL must load in Configuration through the public SDK. " + status.Error);
            Assert(configuration.Panels.Count == 1 && configuration.AgentTemplates.Select(x => x.Id).ToHashSet(StringComparer.Ordinal).SetEquals(["book-development", "book-chapter-auditor"]) &&
                   configuration.AgentTemplates.Single(x => x.Id == "book-development").CreateProfile().MaxSteps == 32 &&
                   configuration.AgentTemplates.Single(x => x.Id == "book-chapter-auditor").CreateProfile().MaxSteps == 24 &&
                   configuration.AgentTemplates.Single(x => x.Id == "book-chapter-auditor").CreateProfile().Instructions.Contains("After every repair", StringComparison.Ordinal) &&
                   configuration.ComposerActions.Count == 0 && configuration.InputModes.Count == 0,
                "Configuration must expose the Books setup panel and separate chapter writer and auditor templates.");
        }
        var binding = new DesktopConversationBinding("book-fixture", null);
        var draft = new DesktopDraftSnapshot(binding, 0, "");
        DesktopSubmission? submitted = null;
        DesktopWorkflowSubmission? workflowSubmitted = null;
        string? clipboardText = null;
        var orchestratorHost = new DesktopPluginHostAdapter(Dispatcher.CurrentDispatcher,
            () => new(binding, "Fixture", "fixture-project", @"C:\Fixture\Book", false), () => draft,
            (update, _) => { draft = new(binding, draft.Revision + 1, update.Text); return Done(); },
            (input, _) => { submitted = input; return Done(); }, (_, _) => Done(), (_, _) => Done(), _ => { }, DesktopPluginSurface.Orchestrator, dataRoot, BookService,
            submitWorkflow: (_, input, _) => { workflowSubmitted = input; return Done(); },
            setClipboardText: (text, _) => { clipboardText = text; return Done(); });
        using (var orchestrator = new DesktopPluginRuntime(catalog, orchestratorHost, Dispatcher.CurrentDispatcher))
        {
            orchestrator.LoadEnabled();
            Assert(orchestrator.Panels.Single().Title == "Books" && orchestrator.ComposerActions.Single().Id == "workspace.start-book" &&
                   orchestrator.InputModes.Single().Id == "book-planning",
                "The Orchestrator must receive one Books sidebar tab, one Start book workspace action, and one explicit input mode.");
            var panel = orchestrator.Panels.Single().View;
            var mount = new Border { Child = panel }; mount.Measure(new Size(285, 600)); mount.Arrange(new Rect(0, 0, 285, 600)); mount.UpdateLayout();
            nativePanelLayout = new { hostWidth = mount.ActualWidth, hostHeight = mount.ActualHeight, panelWidth = panel.ActualWidth, panelHeight = panel.ActualHeight };
            var bookTree = FindAutomationElement(panel, "PegasusBooks.LibraryTree") as TreeView;
            Assert(panel.ActualWidth > 0 && panel.ActualHeight > 0 && bookTree is not null,
                "The Books panel must fit the right sidebar and expose its hierarchy tree.");
            var bookMenuIds = bookTree!.ContextMenu?.Items.OfType<MenuItem>().Select(AutomationProperties.GetAutomationId).ToHashSet(StringComparer.Ordinal) ?? [];
            Assert(bookMenuIds.Contains("PegasusBooks.StartBookContext") && bookMenuIds.Contains("PegasusBooks.RefreshContext"),
                "The Books hierarchy must expose normal Start book and Refresh context actions even when no book is selected.");
            var bookNode = (TreeViewItem)bookTree.Items[0];
            bookNode.IsExpanded = true; mount.UpdateLayout();
            Assert(bookNode.Items.OfType<TreeViewItem>().Any(x => AutomationProperties.GetAutomationId(x).StartsWith("PegasusBooks.ManuscriptDocument-", StringComparison.Ordinal)),
                "Each book must expose a whole-manuscript document node without replacing the core Files page.");
            var chapterGroup = bookNode.Items.OfType<TreeViewItem>().Single(x => x.Header?.ToString() == "Chapters");
            chapterGroup.IsExpanded = true; mount.UpdateLayout();
            var chapterNode = chapterGroup.Items.OfType<TreeViewItem>().Single();
            chapterNode.IsExpanded = true; mount.UpdateLayout();
            Assert(chapterNode.Items.OfType<TreeViewItem>().Count(x => x.Tag?.GetType().Name == "BookSceneNode") == 2 &&
                   chapterNode.Items.OfType<TreeViewItem>().Any(x => AutomationProperties.GetAutomationId(x) == "PegasusBooks.ChapterDocument-7"),
                "Expanding one chapter must lazily expose its ordered scenes and canonical chapter document.");
            chapterNode.IsSelected = true; mount.UpdateLayout();
            bookTree.ContextMenu!.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            var writeChapter = bookTree.ContextMenu.Items.OfType<MenuItem>()
                .Single(x => AutomationProperties.GetAutomationId(x) == "PegasusBooks.WriteChapter");
            Assert(writeChapter.IsEnabled && FindAutomationElement(panel, "PegasusBooks.WriteChapterDetails") is Button { IsEnabled: true },
                "A selected chapter must expose native Write/continue actions in its menu and details.");
            writeChapter.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(workflowSubmitted?.Target is { DefinitionId: "pegasus.books:chapter.write", DefinitionVersion: "1.3.6", StepLimit: 128 } &&
                workflowSubmitted.Target.Input.GetProperty("bookId").GetString() == "book-fixture" &&
                workflowSubmitted.Target.Input.GetProperty("chapterId").GetInt64() == 7 &&
                submitted is null && draft.Text.Length == 0,
                "The real Books DLL action must submit a structured native chapter workflow without creating a Chat submission or draft.");
            var activeRequest = workflowSubmitted!.RequestId;
            writeChapter.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(workflowSubmitted.RequestId == activeRequest,
                "Clicking an active chapter action again must retain its saved run ID rather than duplicate work.");
            savedWorkflowStatus = "Completed";
            writeChapter.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(workflowSubmitted.RequestId != activeRequest,
                "A confirmed terminal chapter run permits a fresh continuation request.");
            var chapterDocument = chapterNode.Items.OfType<TreeViewItem>()
                .Single(x => AutomationProperties.GetAutomationId(x) == "PegasusBooks.ChapterDocument-7");
            chapterDocument.IsSelected = true; mount.UpdateLayout();
            bookTree.ContextMenu!.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            var copyDocument = bookTree.ContextMenu.Items.OfType<MenuItem>()
                .Single(x => AutomationProperties.GetAutomationId(x) == "PegasusBooks.CopyDocumentPath");
            copyDocument.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var exactExport = bookServiceCalls.Last(x => x.Operation == "books.chapter.export.exact");
            Assert(exactExport.Arguments.GetProperty("bookId").GetString() == "book-fixture" &&
                   exactExport.Arguments.GetProperty("chapterId").GetInt64() == 7 &&
                   !string.IsNullOrWhiteSpace(exactExport.Arguments.GetProperty("operationId").GetString()) &&
                   !exactExport.Arguments.TryGetProperty("chapterSources", out _) &&
                   clipboardText == Path.Combine(dataRoot, "Fixture-chapter.md") && submitted is null && draft.Text.Length == 0,
                "A chapter document export must keep the exact manifest service-side, use the host clipboard boundary, and leave Chat and the composer untouched.");
            var sectionGroup = bookNode.Items.OfType<TreeViewItem>().Single(x => x.Header?.ToString() == "Sections");
            sectionGroup.IsExpanded = true; mount.UpdateLayout();
            sectionGroup.Items.OfType<TreeViewItem>().Single().IsSelected = true; mount.UpdateLayout();
            Assert(FindAutomationElement(panel, "PegasusBooks.ProposeCanonReplacementDetails") is Button { IsEnabled: true },
                "A canonical section must expose a native revision-bound proposal launcher; the shared Work form owns the later decision.");
            workflowSubmitted = null;
            mount.Child = null;

            var submission = new DesktopSubmission(binding, Guid.NewGuid().ToString("N"), "Help me plan a character-led science-fiction novel.");
            var interception = orchestrator.InputModes.Single().InterceptAsync(
                new(new(binding, "Fixture", "fixture-project", @"C:\Fixture\Book", false), submission, false), CancellationToken.None).GetAwaiter().GetResult();
            Assert(interception.State == DesktopInputInterceptionState.Hold && interception.Guidance is ScrollViewer
                   {
                       VerticalScrollBarVisibility: ScrollBarVisibility.Auto,
                       HorizontalScrollBarVisibility: ScrollBarVisibility.Disabled
                   }, "The Books input mode must hold a new request in a bounded, vertically scrollable guidance view.");
            var guidance = interception.Guidance!;
            var guidanceMount = new Border { Child = guidance };
            guidanceMount.Measure(new Size(650, 260)); guidanceMount.Arrange(new Rect(0, 0, 650, 260)); guidanceMount.UpdateLayout();
            var continueDirectly = FindAutomationElement(guidance, "PegasusBooks.ContinueDirectly") as Button;
            Assert(submitted is null && FindAutomationElement(guidance, "PegasusBooks.GuidedPremise") is TextBox &&
                   FindAutomationElement(guidance, "PegasusBooks.GuidedGenre") is TextBox &&
                   FindAutomationElement(guidance, "PegasusBooks.GuidedAudience") is TextBox &&
                   FindAutomationElement(guidance, "PegasusBooks.GuidedReaderAges") is TextBox &&
                   FindAutomationElement(guidance, "PegasusBooks.GuidedComplexity") is ComboBox &&
                   FindAutomationElement(guidance, "PegasusBooks.GuidedRichness") is ComboBox &&
                   FindAutomationElement(guidance, "PegasusBooks.GuidedMaturity") is ComboBox &&
                   FindAutomationElement(guidance, "PegasusBooks.GuidedScope") is ComboBox &&
                   FindAutomationElement(guidance, "PegasusBooks.UseGuidedBrief") is Button &&
                   continueDirectly is not null,
                "The held Books guidance must expose its editable fields and both explicit continuation paths without submitting work.");
            continueDirectly!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(submitted == submission && guidance.Visibility == Visibility.Collapsed,
                "Continue directly must submit the exact held request once and close its guidance view.");
            guidanceMount.Child = null;

            submitted = null;
            var guidedSubmission = new DesktopSubmission(binding, Guid.NewGuid().ToString("N"), "Build a quirky science-fiction LitRPG novel.");
            var guidedInterception = orchestrator.InputModes.Single().InterceptAsync(
                new(new(binding, "Fixture", "fixture-project", @"C:\Fixture\Book", false), guidedSubmission, false), CancellationToken.None).GetAwaiter().GetResult();
            var guidedView = guidedInterception.Guidance!;
            var guidedBriefMount = new Border { Child = guidedView };
            guidedBriefMount.Measure(new Size(650, 260)); guidedBriefMount.Arrange(new Rect(0, 0, 650, 260)); guidedBriefMount.UpdateLayout();
            var guidedButton = (Button)FindAutomationElement(guidedView, "PegasusBooks.UseGuidedBrief");
            guidedButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(submitted is null && workflowSubmitted is not null && workflowSubmitted.RequestId == guidedSubmission.RequestId &&
                   workflowSubmitted.VisibleText == guidedSubmission.Text &&
                   workflowSubmitted.Context.Contains("plugin-owned SQLite Book Bible", StringComparison.Ordinal) &&
                   workflowSubmitted.Context.Contains("Never use filesystem, process, dotnet, Git, or project-directory operations", StringComparison.Ordinal) &&
                   draft.Text.Length == 0 && guidedView.Visibility == Visibility.Collapsed,
                "Use guided brief must keep the user's visible request separate from its private structured handoff and leave the composer untouched.");
            guidedBriefMount.Child = null;
            orchestrator.Disable("pegasus.books");
            Assert(orchestrator.InputModes.Count == 0 && orchestrator.Panels.Count == 0 && orchestrator.ComposerActions.Count == 0,
                "Disabling the Books package must detach its guidance, sidebar, and actions from the generic runtime.");
        }
        var package = catalog.List().Single(); var assemblyPath = Path.GetFullPath(Path.Combine(package.Directory, catalog.Inspect(package.ManifestPath).Assembly));
        var context = new DiagnosticLoadContext(assemblyPath); var assembly = context.LoadFromAssemblyPath(assemblyPath);
        var diagnostics = assembly.GetType("Cerebral.BookPlugin.BookPluginDiagnostics", true)!;
        var resultJson = (string)diagnostics.GetMethod("RunDeterministicChecks", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [Path.Combine(dataRoot, "diagnostics")])!;
        using var result = JsonDocument.Parse(resultJson);
            Assert(result.RootElement.GetProperty("success").GetBoolean() && result.RootElement.GetProperty("checks").GetInt32() == 9 &&
               result.RootElement.GetProperty("serviceBacked").GetBoolean() && result.RootElement.GetProperty("agentTemplateCount").GetInt32() == 2 &&
                  result.RootElement.GetProperty("toolCount").GetInt32() == 55,
            "The Books desktop package must declare its service-backed tools and UI contributions. " + resultJson);
        context.Unload();
    }

}
