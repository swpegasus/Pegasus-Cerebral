using System.Text.Json;
using Cerebral.Core;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Books;

public sealed class BooksServicePlugin : IServicePlugin, IWorkflowModule
{
    private BookLibrary? library;
    private BooksWorkflowModule? workflow;
    public string Id => "pegasus.books";
    public IReadOnlyList<IWorkflowDefinition> Workflows => workflow?.Workflows ?? [];
    IReadOnlyList<IWorkflowCommandHandler> IWorkflowModule.Commands => workflow?.Commands ?? [];
    private StoryReferenceLibrary? references;
    private IReadOnlyList<IToolExtension> tools = [];
    private IReadOnlyList<IServiceCommandExtension> commands = [];

    public IReadOnlyList<IToolExtension> ToolExtensions => tools;
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => commands;

    public void Initialize(IServicePluginHost host)
    {
        if (library is not null) throw new InvalidOperationException("Pegasus Books is already initialized.");
        library = new(host.DataDirectory);
        workflow = new(library);
        references = new(host.DataDirectory);
        references.EnsureBundled(Path.Combine(host.PackageDirectory, "Reference", "StoryArchitectureLibrary.db"));
        tools = [new BookToolExtension(library), new StoryReferenceToolExtension(references)];
        commands = [new BookCommands(library, references, host)];
    }

    public void Dispose()
    {
        tools = []; commands = []; library = null; references = null; workflow = null;
    }

    private sealed class BookCommands(BookLibrary library, StoryReferenceLibrary references, IServicePluginHost host) : IServiceCommandExtension
    {
        public IReadOnlyList<string> Operations { get; } =
            ["books.status", "books.list", "books.create", "books.inspect", "books.planning.context.v1", "books.canon.section.read", "books.proposals.decide",
             "books.audience.status", "books.audience.configure", "books.audience.readability",
             "books.story.status", "books.story.outline", "books.story.beats", "books.story.beat.assign", "books.lexicon.list", "books.lexicon.upsert", "books.entity.create", "books.entity.section.upsert",
             "books.production.configure", "books.production.status", "books.production.outline", "books.production.revise-plan", "books.production.rebalance", "books.production.trim-unwritten-tail", "books.production.pause", "books.production.retarget-current",
               "books.manuscript.status", "books.manuscript.audit", "books.export", "books.export.exact", "books.chapter.status", "books.chapter.context", "books.chapter.read", "books.chapter.summary", "books.chapter.audits", "books.chapter.copyedit", "books.chapter.scene.complete", "books.chapter.rebuild.begin", "books.chapter.rebuild.cancel", "books.chapter.export", "books.chapter.export.exact", "books.chapter.similarity",
             "books.references.list", "books.references.import", "books.references.search"];

        public Task<object?> ExecuteAsync(string operation, JsonElement args, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object result = operation switch
            {
                "books.status" => Status(),
                "books.list" => library.List(),
                "books.create" => Create(args),
                "books.inspect" => library.Inspect(Text(args, "bookId")),
                "books.planning.context.v1" => PlanningContext(args),
                "books.canon.section.read" => library.ReadCanonSection(Text(args, "bookId"), Long(args, "sectionId")),
                "books.proposals.decide" => Decide(args),
                "books.audience.status" => library.AudienceProfile(Text(args, "bookId")),
                "books.audience.configure" => ConfigureAudience(args),
                "books.audience.readability" => library.AnalyzeReadability(Text(args, "bookId"),
                    args.TryGetProperty("chapterId", out var readableChapter) && readableChapter.ValueKind == JsonValueKind.Number ? readableChapter.GetInt64() : null),
                "books.story.status" => library.StoryPlan(Text(args, "bookId")) ?? (object)new { configured = false },
                "books.story.outline" => library.StoryOutline(Text(args, "bookId"), Integer(args, "startArc", 1),
                    Integer(args, "arcCount", 2), Integer(args, "maxUtf8Bytes", 7 * 1024)),
                "books.story.beats" => library.StoryBeatMap(Text(args, "bookId"), args.TryGetProperty("plannedChapterGoal", out var goal) && goal.ValueKind == JsonValueKind.Number ? goal.GetInt32() : null),
                "books.story.beat.assign" => library.AssignStoryBeat(Text(args, "bookId"), Long(args, "beatId"), Integer(args, "chapterNumber", 0), Text(args, "state"), Optional(args, "note"),
                    args.TryGetProperty("evidencePassageIds", out var evidence) && evidence.ValueKind == JsonValueKind.Array ? evidence.EnumerateArray().Select(x => x.GetInt64()).ToArray() : []),
                "books.lexicon.list" => library.ListLexicon(Text(args, "bookId"), Optional(args, "query"), Integer(args, "limit", 200)),
                "books.lexicon.upsert" => Lexicon(args),
                "books.entity.create" => library.CreateEntity(Text(args, "bookId"), Text(args, "kind"), Text(args, "name"), Optional(args, "notes")),
                "books.entity.section.upsert" => library.UpsertEntitySection(Text(args, "bookId"), Optional(args, "entityRecordId"), Text(args, "sectionKey"), Text(args, "title"), Text(args, "body"),
                    args.TryGetProperty("keywords", out var keywords) && keywords.ValueKind == JsonValueKind.Array ? keywords.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : []),
                "books.production.configure" => ConfigureProduction(args),
                "books.production.status" => library.ProductionStatus(Text(args, "bookId")),
                "books.production.outline" => library.ProductionOutline(Text(args, "bookId"), Integer(args, "startChapter", 1),
                    Integer(args, "chapterCount", 6), Integer(args, "maxUtf8Bytes", 7 * 1024)),
                "books.production.revise-plan" => library.RevisePlannedProductionChapter(Text(args, "bookId"), Long(args, "chapterId"),
                    Text(args, "title"), Text(args, "summary"), ProductionScenes(args)),
                "books.production.rebalance" => library.RebalanceUnwrittenProductionChapters(Text(args, "bookId")),
                "books.production.trim-unwritten-tail" => library.TrimUnwrittenProductionTail(Text(args, "bookId"), Integer(args, "firstChapterNumber", 0)),
                "books.production.pause" => library.SetProductionPaused(Text(args, "bookId"), Boolean(args, "paused", true)),
                "books.production.retarget-current" => library.RetargetCurrentProductionChapter(Text(args, "bookId")),
                "books.manuscript.status" => library.ManuscriptStatus(Text(args, "bookId")),
                "books.manuscript.audit" => library.AuditManuscript(Text(args, "bookId"), Integer(args, "maximumFindings", 200)),
                "books.export" => library.ExportBook(Text(args, "bookId"), Optional(args, "format") ?? "markdown", Optional(args, "path"), Boolean(args, "replace")),
                "books.export.exact" => ExportBookExact(args),
                "books.chapter.status" => library.ChapterStatus(Text(args, "bookId"), Long(args, "chapterId")),
                "books.chapter.context" => library.AssembleChapterContext(Text(args, "bookId"), Long(args, "chapterId"),
                    Optional(args, "focus") ?? "chapter continuity", StringArray(args, "recordIds"), Integer(args, "maxUtf8Bytes", 16 * 1024)),
                "books.chapter.read" => library.ReadChapterExcerpt(Text(args, "bookId"), Long(args, "chapterId"),
                    LongArray(args, "passageIds"), Integer(args, "maxUtf8Bytes", 32 * 1024)),
                "books.chapter.summary" => library.SaveChapterContinuitySummary(Text(args, "bookId"), Long(args, "chapterId"), Text(args, "summary")),
                "books.chapter.audits" => library.ListChapterAudits(Text(args, "bookId"), Long(args, "chapterId"),
                    Optional(args, "state") ?? "all", Integer(args, "limit", 100)),
                "books.chapter.copyedit" => library.CopyEditChapterPassage(Text(args, "bookId"), Long(args, "chapterId"),
                    Long(args, "passageId"), Long(args, "auditId"), Text(args, "operationId"), Text(args, "expectedText"), Text(args, "replacementText")),
                "books.chapter.scene.complete" => library.CompleteChapterScene(Text(args, "bookId"), Long(args, "chapterId"), Long(args, "sceneId"), Text(args, "reason")),
                "books.chapter.rebuild.begin" => library.BeginChapterRebuild(Text(args, "bookId"), Long(args, "chapterId"), Text(args, "operationId"), Text(args, "reason")),
                "books.chapter.rebuild.cancel" => library.CancelChapterRebuild(Text(args, "bookId"), Long(args, "chapterId"), Text(args, "operationId"), Text(args, "reason")),
                "books.chapter.export" => library.ExportChapter(Text(args, "bookId"), Long(args, "chapterId"), Optional(args, "format") ?? "markdown", Optional(args, "path"), Boolean(args, "replace", true)),
                "books.chapter.export.exact" => ExportChapterExact(args),
                "books.chapter.similarity" => library.AnalyzeChapterSimilarity(Text(args, "bookId"), Long(args, "chapterId"), Number(args, "minimumScore", 0.25), Integer(args, "maximumFindings", 20)),
                "books.references.list" => references.List(),
                "books.references.import" => ImportReference(args),
                "books.references.search" => references.Search(Optional(args, "libraryId"), Text(args, "query"),
                    Optional(args, "level"), Optional(args, "family"), Integer(args, "limit", 20)),
                _ => throw new ArgumentException("Unknown Pegasus Books command.")
            };
            return Task.FromResult<object?>(result);
        }

        private BookTaskPlanningContextV1 PlanningContext(JsonElement args)
        {
            string[] allowed = ["bookId", "chapterId", "expectedChapterRevision", "expectedSnapshotSha256", "maximumUtf8Bytes"];
            if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("Books planning requires an object.");
            var names = args.EnumerateObject().Select(p => p.Name).ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
                names.Except(allowed, StringComparer.Ordinal).Any())
                throw new ArgumentException("Books planning accepts only its versioned domain coordinates and bounds.");
            long? Number(string name)
            {
                if (!args.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
                if (!value.TryGetInt64(out var number)) throw new ArgumentException("Books planning requires an exact integer: " + name);
                return number;
            }
            var maximum = Number("maximumUtf8Bytes") ?? 12288;
            if (maximum is < 2048 or > BookLibrary.MaximumTaskPlanningUtf8Bytes)
                throw new ArgumentOutOfRangeException(nameof(args), "Books planning context is bounded to 2048-16384 UTF8 bytes.");
            string? expectedSnapshot = null;
            if (args.TryGetProperty("expectedSnapshotSha256", out var snapshot) && snapshot.ValueKind != JsonValueKind.Null)
            {
                if (snapshot.ValueKind != JsonValueKind.String) throw new ArgumentException("The expected snapshot must be its exact digest.");
                expectedSnapshot = snapshot.GetString();
            }
            return library.PrepareTaskPlanningContext(Text(args, "bookId"), Number("chapterId"),
                Number("expectedChapterRevision"), expectedSnapshot, (int)maximum);
        }

        private object Status()
        {
            var books = library.Status();
            return new { books.Directory, books.BookCount, ReferenceDirectory = references.DirectoryPath, ReferenceCount = references.List().Count };
        }

        private BookSummary Create(JsonElement args)
        {
            var audience = args.TryGetProperty("minimumReaderAge", out var minimum) && minimum.ValueKind == JsonValueKind.Number
                ? AudienceConfiguration(args) : null;
            var result = library.Create(Text(args, "title"), Optional(args, "projectId"), Optional(args, "projectPath"), audience);
            host.Publish("books.updated", null, new { result.Id });
            return result;
        }

        private BookAudienceProfile ConfigureAudience(JsonElement args)
        {
            var result = library.ConfigureAudience(Text(args, "bookId"), AudienceConfiguration(args));
            host.Publish("books.updated", null, new { result.BookId, audience = true });
            return result;
        }

        private BookProposal Decide(JsonElement args)
        {
            var bookId = Text(args, "bookId");
            var proposalId = args.GetProperty("proposalId").GetInt32();
            if (proposalId < 1) throw new ArgumentOutOfRangeException(nameof(proposalId));
            var result = library.DecideProposal(bookId, proposalId, Text(args, "decision"));
            host.Publish("books.updated", null, new { bookId, proposalId });
            return result;
        }

        private BookExportReceipt ExportBookExact(JsonElement args)
        {
            var bookId = Text(args, "bookId");
            var operationId = Text(args, "operationId");
            var preparation = library.PrepareBookExport(bookId, Optional(args, "format") ?? "markdown", Optional(args, "path"));
            return library.ExportBookExact(bookId, operationId, preparation.Format, preparation.Path,
                Boolean(args, "replace"), preparation.ChapterSources);
        }

        private BookExportReceipt ExportChapterExact(JsonElement args)
        {
            var bookId = Text(args, "bookId");
            var chapterId = Long(args, "chapterId");
            var operationId = Text(args, "operationId");
            var preparation = library.PrepareChapterExport(bookId, chapterId, Optional(args, "format") ?? "markdown", Optional(args, "path"));
            return library.ExportChapterExact(bookId, chapterId, operationId, preparation.Format, preparation.Path,
                Boolean(args, "replace", true), preparation.ChapterSources);
        }

        private BookProductionStatus ConfigureProduction(JsonElement args)
        {
            var result = library.ConfigureProduction(Text(args, "bookId"), Integer(args, "targetPages", 300),
                Integer(args, "wordsPerPage", 250), Integer(args, "chapterTargetWords", 3500));
            host.Publish("books.updated", null, new { result.BookId, production = true });
            return result;
        }

        private static BookAudienceConfiguration AudienceConfiguration(JsonElement args) => new(
            Integer(args, "minimumReaderAge", 13), Integer(args, "maximumReaderAge", 120),
            Optional(args, "readingComplexity") ?? "balanced", Integer(args, "vocabularyComplexity", 3),
            Integer(args, "sentenceComplexity", 3), Integer(args, "dialogueRichness", 4),
            Integer(args, "descriptiveRichness", 4), Integer(args, "conceptualDepth", 3),
            Optional(args, "contentMaturity") ?? "teen", Optional(args, "violence") ?? "mild",
            Optional(args, "profanity") ?? "mild", Optional(args, "sexualContent") ?? "implied",
            Optional(args, "fright") ?? "mild", Optional(args, "guidance"));

        private BookLexiconEntry Lexicon(JsonElement args)
        {
            var result = library.UpsertLexicon(Text(args, "bookId"), Text(args, "term"), Text(args, "kind"),
                Text(args, "definition"), args.TryGetProperty("aliases", out var aliases) && aliases.ValueKind == JsonValueKind.Array
                    ? aliases.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [], Optional(args, "entityRecordId"));
            host.Publish("books.updated", null, new { bookId = Text(args, "bookId"), lexiconId = result.Id });
            return result;
        }

        private StoryReferenceLibrarySummary ImportReference(JsonElement args)
        {
            var result = references.Import(Text(args, "path"));
            host.Publish("books.updated", null, new { referenceLibraryId = result.Id });
            return result;
        }

        private static IReadOnlyList<(string Title, string Purpose)> ProductionScenes(JsonElement args)
        {
            if (!args.TryGetProperty("scenes", out var scenes) || scenes.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("scenes is required.");
            return scenes.EnumerateArray().Select(x => (Text(x, "title"), Text(x, "purpose"))).ToArray();
        }

        private static IReadOnlyList<long> LongArray(JsonElement args, string name) =>
            args.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().Select(x => x.GetInt64()).ToArray() : [];

        private static IReadOnlyList<string> StringArray(JsonElement args, string name) =>
            args.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length != 0).ToArray() : [];

        private static string Text(JsonElement args, string name) =>
            args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()! : throw new ArgumentException(name + " is required.");
        private static string? Optional(JsonElement args, string name) =>
            args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        private static int Integer(JsonElement args, string name, int fallback) =>
            args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : fallback;
        private static double Number(JsonElement args, string name, double fallback) =>
            args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var result) ? result : fallback;
        private static bool Boolean(JsonElement args, string name, bool fallback = false) =>
            args.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
        private static long Long(JsonElement args, string name) =>
            args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var result) && result > 0
                ? result : throw new ArgumentException(name + " is required.");
    }
}
