using System.Text.Json;
using Cerebral.Books;
using Cerebral.Contracts;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Deterministic Books/Engine integration; no model, network, or installed application is used.</summary>
public static class BooksContextProviderWorkflowTests
{
    public static async Task RunAsync()
    {
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("FAIL: " + message);
            checks++; Console.WriteLine("PASS: " + message);
        }

        var root = Path.Combine(Path.GetTempPath(), "cerebral-books-context-provider-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var library = new BookLibrary(root);
            var (book, chapter, input) = Fixture(library, "Context provider happy path");
            var binding = library.PrepareWorkflowContext(book.Id, chapter.ChapterId, input.RecordIds!,
                input.MaximumContextUtf8Bytes);
            var events = new List<string>();
            var books = new RecordedBooksModule(new BooksWorkflowModule(library), events);
            var host = new CapturingHost(events);
            var store = new WorkflowStore(new EventJournal(Path.Combine(root, "happy-engine.db")));
            var runtime = new WorkflowRuntime(store, new WorkflowRegistry([books, host]), PermitBooks);
            var run = store.Submit(Submission("books-context-happy", input));
            var completed = await runtime.RunAsync(run.Id);

            Check(completed.Status == WorkflowStatus.Completed && host.Calls == 2,
                "draft and review retain existing chapter behavior through real SQLite commits");
            Check(events.SequenceEqual(["context", "generate", "context", "generate"]),
                "each Books provider effect completes immediately before its matching inference effect");
            Check(books.Requests.Count == 2 &&
                  books.Requests[0].References.Count == binding.Sources.Count &&
                  books.Requests[0].References.Select(reference => reference.Id)
                      .SequenceEqual(binding.Sources.Select(source => source.Id)) &&
                  books.Requests[0].References.Zip(binding.Sources).All(pair =>
                      pair.First.ExpectedRevision == pair.Second.Revision) &&
                  books.Requests.All(request => request.References.All(reference =>
                      reference.Requirement == ContextRequirement.Required &&
                      reference.BeforeCurrentInput &&
                      !reference.SourceId.Contains("sha", StringComparison.OrdinalIgnoreCase))),
                "provider-owned locators preserve the exact source order and native revisions without hashes");
            Check(host.Contexts.Count == 2 && host.Contexts.All(window =>
                    window.Contributions.Count == binding.Sources.Count &&
                    window.Contributions.Select(source => source.Id)
                        .SequenceEqual(binding.Sources.Select(source => source.Id)) &&
                    window.Contributions.All(source => source.Requirement == ContextRequirement.Required &&
                        source.BeforeCurrentInput &&
                        !string.IsNullOrWhiteSpace(source.ExactReadHandle))),
                "the host generate command receives the normalized ContextWindow with every Books source required");
            Check(host.Contexts.All(window => window.Contributions.SelectMany(source => source.Messages)
                    .SelectMany(message => message.Content).OfType<TextContentPart>()
                    .Any(part => part.Text.Contains("cannot teleport", StringComparison.Ordinal))) &&
                  host.VisibleMessages.All(text => !text.Contains("cannot teleport", StringComparison.Ordinal)) &&
                  host.WorkPackages.All(package => !package.TryGetProperty("context", out _)),
                "Books context is carried only by GenerateArguments.Context and is absent from visible serialized work packages");

            var (staleBook, staleChapter, staleInput) = Fixture(library, "Context provider stale revision");
            var staleEvents = new List<string>();
            var staleBooks = new RecordedBooksModule(new BooksWorkflowModule(library), staleEvents,
                () => library.SaveChapterContinuitySummary(staleBook.Id, staleChapter.ChapterId,
                    "Changed after preparation and before context resolution."));
            var staleHost = new CapturingHost(staleEvents);
            var staleStore = new WorkflowStore(new EventJournal(Path.Combine(root, "stale-engine.db")));
            var staleRuntime = new WorkflowRuntime(staleStore,
                new WorkflowRegistry([staleBooks, staleHost]), PermitBooks);
            var staleRun = staleStore.Submit(Submission("books-context-stale", staleInput));
            var stale = await staleRuntime.RunAsync(staleRun.Id);
            Check(stale.Status == WorkflowStatus.Failed && staleHost.Calls == 0 &&
                  staleEvents.SequenceEqual(["context"]) &&
                  stale.Error?.Contains("no regeneration used", StringComparison.OrdinalIgnoreCase) == true,
                "a stale native source revision fails in the provider effect before any inference is dispatched");

            var (contentBook, contentChapter, contentInput) = Fixture(library, "Context provider stale unversioned content");
            var preparedContent = library.PrepareWorkflowContext(contentBook.Id, contentChapter.ChapterId,
                contentInput.RecordIds!, contentInput.MaximumContextUtf8Bytes);
            var preparedChapterRevision = preparedContent.Sources.Single(source => source.Id == "chapter").Revision;
            var preparedSections = preparedContent.Sources.Single(source => source.Id.EndsWith("/sections", StringComparison.Ordinal));
            Check(preparedSections.Revision is null,
                "the stale-content fixture selects a context source without a native source revision");
            var contentEvents = new List<string>();
            var contentBooks = new RecordedBooksModule(new BooksWorkflowModule(library), contentEvents,
                () => library.UpsertEntitySection(contentBook.Id, contentInput.RecordIds!.Single(),
                    "personality.baseline", "Baseline",
                    "Mira now follows a changed evidence order and still cannot teleport.", ["evidence"]));
            var contentHost = new CapturingHost(contentEvents);
            var contentStore = new WorkflowStore(new EventJournal(Path.Combine(root, "content-stale-engine.db")));
            var contentRuntime = new WorkflowRuntime(contentStore,
                new WorkflowRegistry([contentBooks, contentHost]), PermitBooks);
            var contentRun = contentStore.Submit(Submission("books-context-content-stale", contentInput));
            var contentStale = await contentRuntime.RunAsync(contentRun.Id);
            var currentContent = library.PrepareWorkflowContext(contentBook.Id, contentChapter.ChapterId,
                contentInput.RecordIds!, contentInput.MaximumContextUtf8Bytes);
            Check(contentStale.Status == WorkflowStatus.Failed && contentHost.Calls == 0 &&
                  contentEvents.SequenceEqual(["context"]) &&
                  contentStale.Error?.Contains("No inference used", StringComparison.Ordinal) == true &&
                  currentContent.Sources.Single(source => source.Id == "chapter").Revision == preparedChapterRevision &&
                  currentContent.Sources.Single(source => source.Id == preparedSections.Id).Content != preparedSections.Content,
                "changed unversioned source text fails exact binding comparison before inference even when the chapter revision is unchanged");

            Console.WriteLine($"Books context provider workflow: {checks} deterministic assertions passed (real Engine and Books SQLite; no model inference)." );
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static (BookSummary Book, BookChapterPlan Chapter, BooksChapterWorkflowInput Input) Fixture(
        BookLibrary library, string title)
    {
        var book = library.Create(title, null, null);
        var character = library.CreateEntity(book.Id, "character", "Mira",
            "An observant maintenance clerk who explains practical decisions.");
        var recordId = "entity:" + character.Id;
        library.UpsertEntitySection(book.Id, recordId, "personality.baseline", "Baseline",
            "Mira checks physical evidence before acting, cannot teleport, and speaks plainly.", ["evidence"]);
        var chapter = library.PlanChapter(book.Id, 1, "One movement",
            "Mira finds a faulty seal and completes the safe repair.", 500,
            [("Repair", "Find the faulty seal, explain its cause, and finish the safe repair.", 500)]);
        return (book, chapter, new(book.Id, chapter.ChapterId, [recordId], MaximumPassages: 2));
    }

    private static WorkflowSubmission Submission(string id, BooksChapterWorkflowInput input) => new(id,
        id + "-conversation", "author", BooksChapterWorkflow.Id, BooksChapterWorkflow.Version,
        "Write and review the planned chapter.", null, CerebralJson.Element(input),
        WorkflowContract.EmptyObject, StepLimit: 48);

    private static bool PermitBooks(WorkflowSubmission _, IReadOnlyList<string> capabilities) =>
        capabilities.All(value => value is "book.read" or "book.chapter.write" or "book.chapter.audit");

    private sealed class RecordedBooksModule : IWorkflowModule
    {
        private readonly List<string> events;
        private readonly Action? beforeFirstContext;
        private int contextCalls;
        public string Id { get; }
        public IReadOnlyList<IWorkflowDefinition> Workflows { get; }
        public IReadOnlyList<IWorkflowCommandHandler> Commands { get; }
        public List<ContextProviderRequest> Requests { get; } = [];

        public RecordedBooksModule(IWorkflowModule inner, List<string> events, Action? beforeFirstContext = null)
        {
            Id = inner.Id; Workflows = inner.Workflows; this.events = events;
            this.beforeFirstContext = beforeFirstContext;
            Commands = inner.Commands.Select(handler => handler is IContextProviderCommandHandler provider
                ? (IWorkflowCommandHandler)new RecordedProvider(this, provider) : handler).ToArray();
        }

        private sealed class RecordedProvider(RecordedBooksModule owner, IContextProviderCommandHandler inner)
            : IContextProviderCommandHandler
        {
            public WorkflowCommandDescriptor Descriptor => inner.Descriptor;
            public ContextProviderDescriptor Provider => inner.Provider;
            public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
                CancellationToken cancellationToken)
            {
                owner.events.Add("context");
                owner.Requests.Add(CerebralJson.Read<ContextProviderRequest>(context.Arguments));
                if (owner.contextCalls++ == 0) owner.beforeFirstContext?.Invoke();
                return inner.ExecuteAsync(context, cancellationToken);
            }
            public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context,
                CancellationToken cancellationToken) => inner.ReconcileAsync(context, cancellationToken);
        }
    }

    private sealed class CapturingHost : IWorkflowModule
    {
        private readonly List<string> events;
        public string Id => "cerebral.host";
        public int Calls { get; private set; }
        public List<ContextWindow> Contexts { get; } = [];
        public List<JsonElement> WorkPackages { get; } = [];
        public List<string> VisibleMessages { get; } = [];
        public IReadOnlyList<IWorkflowDefinition> Workflows => [];
        public IReadOnlyList<IWorkflowCommandHandler> Commands { get; }

        public CapturingHost(List<string> events)
        {
            this.events = events;
            Commands = [new GenerateHandler(this)];
        }

        private sealed class GenerateHandler(CapturingHost owner) : IWorkflowCommandHandler
        {
            public WorkflowCommandDescriptor Descriptor { get; } = new("cerebral.host:generate", 1,
                "Capture Books generation arguments.", WorkflowContract.EmptyObject,
                WorkflowContract.EmptyObject, []);
            public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                owner.events.Add("generate"); owner.Calls++;
                var args = CerebralJson.Read<WorkerWorkflowEffects.GenerateArguments>(context.Arguments);
                owner.Contexts.Add(args.Context ?? throw new InvalidOperationException("Books omitted its normalized context window."));
                foreach (var message in args.Messages)
                    foreach (var text in message.Content.OfType<TextContentPart>())
                    {
                        owner.VisibleMessages.Add(text.Text);
                        const string prefix = "Exact Books work package:\n";
                        if (!text.Text.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        using var document = JsonDocument.Parse(text.Text[prefix.Length..]);
                        owner.WorkPackages.Add(document.RootElement.Clone());
                    }
                var draft = args.ResponseSchema!.Value.GetProperty("properties")
                    .TryGetProperty("completeScene", out _);
                var prose = string.Join(' ', Enumerable.Range(1, 150)
                    .Select(index => "context" + owner.Calls + "-" + index)) + ".";
                var output = draft
                    ? JsonSerializer.Serialize(new { content = prose, completeScene = true,
                        completionReason = "The planned repair is complete." })
                    : JsonSerializer.Serialize(new { findings = Array.Empty<object>(),
                        resolutions = Array.Empty<object>(), note = "Every passage was reviewed." });
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    CerebralJson.Element(new
                    {
                        generation = new ModelGenerationResult(ModelGenerationFinish.Stop, output),
                        outputOmitted = false
                    })));
            }
        }
    }
}
