using System.Text.Json;
using Cerebral.Books;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

public static class BooksChapterWorkflowTests
{
    public static async Task RunAsync(bool live = false, string? retainedRoot = null)
    {
        var root = Path.GetFullPath(retainedRoot ?? Path.Combine(Path.GetTempPath(), "cerebral-books-workflow-" + Guid.NewGuid().ToString("N")));
        if (retainedRoot is not null && (!live ||
            !string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(root), "^cerebral-books-workflow-[0-9a-f]{32}$") ||
            !File.Exists(Path.Combine(root, "worker", "engine.db"))))
            throw new ArgumentException("Continuation must name an existing exact test-owned Books root under the local temporary directory.");
        Directory.CreateDirectory(root); var succeeded = false; var checks = 0;
        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("FAIL: " + message);
            checks++; Console.WriteLine("PASS: " + message);
        }
        try
        {
            var library = new BookLibrary(root);
            BookSummary book;
            BookChapterPlan chapter;
            BooksChapterWorkflowInput input;
            string recordId;
            if (retainedRoot is not null)
            {
                var previous = new WorkflowStore(new EventJournal(Path.Combine(root, "worker", "engine.db"))).Get("books-live-run");
                if (!previous.IsTerminal || previous.Submission.ProfileId != "books-live" ||
                    previous.Submission.DefinitionId != BooksChapterWorkflow.Id)
                    throw new InvalidOperationException("The retained fixture is not a completed Books live-test attempt.");
                input = previous.Submission.Input.Deserialize<BooksChapterWorkflowInput>(CerebralJson.Options)
                    ?? throw new InvalidOperationException("The retained Books input is missing.");
                book = library.List().Single(x => x.Id == input.BookId);
                chapter = library.ChapterStatus(book.Id, input.ChapterId);
                recordId = input.RecordIds?.Single() ?? throw new InvalidOperationException("The retained fixture lost its selected personality.");
                Check(chapter.PassageIds.Count > 0, "continuation uses the actual previously saved chapter");
            }
            else
            {
                book = library.Create("The Accidental Moon Clerk", null, null);
                var character = library.CreateEntity(book.Id, "character", "Mira",
                    "A resourceful lunar maintenance clerk who solves problems through observation and dry humor.");
                recordId = "entity:" + character.Id;
                var section = library.UpsertEntitySection(book.Id, recordId, "personality.baseline",
                    "Mira's baseline", "Mira asks precise questions, notices physical details, and jokes quietly when nervous. She cannot teleport or cast magic.", ["humor", "resourcefulness"]);
                chapter = library.PlanChapter(book.Id, 1, "A Stamp Too Far",
                    "Mira notices a wrongly delivered cargo crate, discovers it contains a malfunctioning tea robot, and safely returns it to the depot.",
                    500, [("Arrival", "Mira opens the wrongly addressed crate and discovers the tea robot.", 250),
                          ("Return", "Mira calms the robot and returns it to the depot. End with both safe.", 250)]);
                input = new BooksChapterWorkflowInput(book.Id, chapter.ChapterId, [recordId],
                    MaximumContextUtf8Bytes: 12288, MaximumPassages: 6, ResponseSharePercent: 40);
            }
            var binding = library.PrepareWorkflowContext(book.Id, chapter.ChapterId, [recordId]);
            Check(binding.Sources.Any(x => x.Content.Contains("cannot teleport", StringComparison.Ordinal)),
                "selected personality sections enter the exact workflow context");
            var tooSmall = false;
            try { library.PrepareWorkflowContext(book.Id, chapter.ChapterId, [recordId], 1024); }
            catch (InvalidOperationException) { tooSmall = true; }
            Check(tooSmall, "required context overflow is explicit rather than clipped");
            var module = new BooksWorkflowModule(library);
            WorkflowRun completed;
            EventJournal journal;
            if (live)
            {
                var modelPath = ProgrammingWorkflowLiveTests.DefaultModelPath;
                var serverPath = ProgrammingWorkflowLiveTests.DefaultServerPath;
                foreach (var path in new[] { modelPath, serverPath })
                    if (!File.Exists(path)) throw new FileNotFoundException("Live Books prerequisite missing.", path);
                var state = new StateStore(Path.Combine(root, "worker"));
                var config = new Configuration(state); var settings = config.Get();
                settings.LlamaServerPath = serverPath; settings.ReservedMemoryMb = 1024;
                settings.ModelDirectory = Path.Combine(root, "models"); settings.ProjectsDirectory = Path.Combine(root, "projects");
                settings.SharedDirectory = Path.Combine(root, "shared"); settings.McpServers = [];
                settings.CortexNamespaces = []; settings.CortexWriteNamespaces = [];
                config.Save(settings);
                var profile = new AgentProfile { Id = "books-live", Name = "Books live", Role = "helper",
                    ModelId = "books-live-model", WorkerId = "local", ModelWorkerId = "local", FollowsModelBudgets = false,
                    ContextTokens = 16384, ResponseTokens = 4096, ReasoningMode = "off", Temperature = 0.1,
                    MaxSteps = 64, MaxSeconds = 480, AllowedTools = [],
                    Capabilities = ["book.read", "book.chapter.write", "book.chapter.audit"],
                    Instructions = "Follow the Books workflow instructions and response schema. Generate concrete prose or audit findings only. Never call shell tools." };
                Configuration.ValidateProfile(profile); state.Put("agent", profile.Id, profile);
                state.Put("model", profile.ModelId, new ModelRecord { Id = profile.ModelId, Name = "Qwen Books acceptance",
                    Path = modelPath, SizeBytes = new FileInfo(modelPath).Length, ContextTokens = 16384, MaximumContextTokens = 16384,
                    RecommendedContextTokens = 16384, AutomaticContextSizing = false, ParallelRequests = 1, IdleMinutes = 0 });
                var events = new EventHub();
                await using var tools = new ToolDispatcher(config.Get);
                await using var models = new ModelRuntime(state, config.Get, events);
                var host = new WorkerWorkflowEffects(state, config, models, tools);
                var workflows = new WorkerWorkflows(state, config, events, [module, host],
                    [new(module.Id, "1.11.6", true, []), new(host.Id, WorkerWorkflowEffects.ModuleVersion, true, [])], tools);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(9));
                var run = await workflows.SubmitAsync(new(retainedRoot is null ? "books-live-run" : "books-live-continue-" + Guid.NewGuid().ToString("N"), "books-live-chat", profile.Id,
                    BooksChapterWorkflow.Id, BooksChapterWorkflow.Version,
                    "Write this short two-scene science fiction comedy chapter into Books, then audit the complete chapter. Keep it about 400-700 words.",
                    null, CerebralJson.Element(input), StepLimit: 64), null, deadline.Token);
                completed = await workflows.Runtime.RunAsync(run.Id, deadline.Token);
                var answeredClarifications = 0;
                while (completed.Status == WorkflowStatus.Waiting && completed.Questions is { } questions && answeredClarifications < 3)
                {
                    answeredClarifications++;
                    var answers = questions.Fields.ToDictionary(field => field.Id, _ =>
                        "Use only the approved chapter plan and existing character facts. Keep the earliest coherent event order, remove repeated or unfinished actions, return the robot to the depot once, and explicitly leave Mira and the robot safe. Do not add new canon.");
                    workflows.Answer(new("books-live-answer-" + answeredClarifications, completed.Id,
                        questions.Id, questions.Revision, answers), null);
                    completed = await workflows.Runtime.RunAsync(run.Id, deadline.Token);
                }
                if (answeredClarifications > 0)
                    Console.WriteLine($"LIVE BOOKS CLARIFICATIONS: {answeredClarifications} owner-guidance form(s) answered by the acceptance harness.");
                journal = workflows.Journal;
                Console.WriteLine("LIVE BOOKS: " + completed.Status + "; " + (completed.Error ?? completed.Result?.ToString()));
                Console.WriteLine("LIVE BOOKS RECEIPT: " + completed.Result?.GetRawText());
                await models.UnloadAsync(profile.ModelId, CancellationToken.None);
                Check(!models.IsLoaded(profile.ModelId), "test-owned real model runtime unloads");
                Check(completed.IsTerminal && completed.Result is not null,
                    "real model workflow reaches a reported terminal result");
                foreach (var finding in library.ListChapterAudits(book.Id, chapter.ChapterId, "open", 8))
                    Console.WriteLine("OPEN AUDIT: " + finding.Title + "; " + finding.Findings[..Math.Min(finding.Findings.Length, 240)]);
                Check(completed.Status == WorkflowStatus.Completed,
                    "real generation completes whole-chapter review after bounded repairs: " + completed.Error);
            }
            else
            {
                journal = new EventJournal(Path.Combine(root, "engine.db"));
                var store = new WorkflowStore(journal); var fake = new ModelFixture();
                var registry = new WorkflowRegistry([module, fake]);
                var runtime = new WorkflowRuntime(store, registry, PermitBooks);
                var run = store.Submit(new("books-run", "books-chat", "author", BooksChapterWorkflow.Id,
                    BooksChapterWorkflow.Version, "Write and review the planned chapter.", null,
                    CerebralJson.Element(input), WorkflowContract.EmptyObject, StepLimit: 64));
                completed = await runtime.RunAsync(run.Id);
                Check(completed.Status == WorkflowStatus.Completed, "deterministic generation passes through real SQL writes and whole-chapter review: " + (completed.Error ?? completed.WaitingReason ?? completed.Effect?.Error));
                Check(fake.Calls == 3, "two scenes require two generations and one complete review");
                Check(fake.DraftMaximumCharacters.Count == 2 && fake.DraftMaximumCharacters.All(x => x is > 0 and < 2000),
                    "draft generation exposes a finite decoder ceiling below the pinned llama.cpp repetition boundary");
                Check(fake.RequestedResponseLimits.SequenceEqual(new[] { 1024, 1024, 2048 }),
                    "drafts and review request bounded response limits from the model host");
                var reopened = new WorkflowStore(new EventJournal(Path.Combine(root, "engine.db"))).Get(run.Id);
                Check(reopened.Status == WorkflowStatus.Completed && reopened.Result?.GetRawText() == completed.Result?.GetRawText(),
                    "engine restart reads the durable outcome without repeating model or SQL effects");
                var length = new ModelFixture(length: true);
                var secondBook = library.Create("Length fixture", null, null);
                var secondChapter = library.PlanChapter(secondBook.Id, 1, "Incomplete", "Write one coherent scene.", 500,
                    [("Scene", "Reach a meaningful outcome.", 500)]);
                var secondInput = new BooksChapterWorkflowInput(secondBook.Id, secondChapter.ChapterId);
                var second = store.Submit(new("length-run", "length-chat", "author", BooksChapterWorkflow.Id,
                    BooksChapterWorkflow.Version, "Write the scene.", null, CerebralJson.Element(secondInput),
                    WorkflowContract.EmptyObject, StepLimit: 32));
                var partial = await new WorkflowRuntime(store, new WorkflowRegistry([module, length]), PermitBooks).RunAsync(second.Id);
                Check(partial.Status == WorkflowStatus.Failed && length.Calls == 3 &&
                    library.ChapterStatus(secondBook.Id, secondChapter.ChapterId).WrittenWords == 0,
                    "length-ended generation retries twice and never commits partial prose");
            }
            var persisted = new BookLibrary(root).ChapterStatus(book.Id, chapter.ChapterId);
            Check(persisted.Scenes.All(x => x.Status == "complete") && persisted.PassageIds.Count >= 2,
                "all planned scenes have durable explicit completion and saved passages");
            Check(persisted.TargetWords == 500, "natural chapter length preserves the advisory target");
            Check(!Directory.EnumerateFiles(library.BooksDirectory, "*.txt", SearchOption.AllDirectories).Any(),
                "manuscript remains SQL-only until export");
            var saved = library.PrepareWorkflowChapter(book.Id, chapter.ChapterId);
            Check(saved.ChapterRevision > 0, "manuscript has a durable revision");
            var eventsPage = journal.ReadPage(completed.Submission.ConversationId, 0, 100);
            Console.WriteLine($"Books workflow {(live ? "real local model" : "deterministic model / SQLite integration")}: {checks} checks; {persisted.WrittenWords} words; {persisted.PassageIds.Count} passages; {eventsPage.Events.Count} events.");
            succeeded = true;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            if (succeeded && root.StartsWith(temp, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(root).StartsWith("cerebral-books-workflow-", StringComparison.Ordinal))
                Directory.Delete(root, true);
            else Console.WriteLine("RETAINED FOR DIAGNOSIS: " + root);
        }
    }

    private static bool PermitBooks(WorkflowSubmission submission, IReadOnlyList<string> capabilities) =>
        capabilities.All(value => value is "book.read" or "book.chapter.write" or "book.chapter.audit");

    private sealed class ModelFixture(bool length = false) : IWorkflowModule
    {
        public int Calls { get; private set; }
        public List<int> DraftMaximumCharacters { get; } = [];
        public List<int> RequestedResponseLimits { get; } = [];
        public string Id => "cerebral.host";
        public IReadOnlyList<IWorkflowDefinition> Workflows => [];
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [new Generate(this, length)];
        private sealed class Generate(ModelFixture owner, bool length) : IWorkflowCommandHandler
        {
            public WorkflowCommandDescriptor Descriptor { get; } = new("cerebral.host:generate", 1, "Deterministic test generation.",
                CerebralJson.Element(new { type = "object" }), CerebralJson.Element(new { type = "object" }), []);
            public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
            {
                owner.Calls++;
                owner.RequestedResponseLimits.Add(context.Arguments.GetProperty("responseLimit").GetInt32());
                var draft = context.Arguments.GetProperty("responseSchema").GetProperty("properties").TryGetProperty("content", out var contentSchema);
                if (draft) owner.DraftMaximumCharacters.Add(contentSchema.GetProperty("maxLength").GetInt32());
                var prose = string.Join(' ', Enumerable.Range(1, 150).Select(i => (owner.Calls == 1 ? "arrival" : "return") + i)) + ".";
                var text = draft
                    ? JsonSerializer.Serialize(new { content = prose, completeScene = true, completionReason = "The planned scene outcome is complete." })
                    : JsonSerializer.Serialize(new { findings = Array.Empty<object>(), resolutions = Array.Empty<object>(), note = "Every selected passage was examined." });
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    CerebralJson.Element(new { generation = new ModelGenerationResult(length ? ModelGenerationFinish.Length : ModelGenerationFinish.Stop, text), outputOmitted = false })));
            }
        }
    }
}
