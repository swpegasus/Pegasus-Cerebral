using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookChapterScene(long Id, int Sequence, string Title, string Purpose, int TargetWords,
    int WrittenWords, string Status);
public sealed record BookChapterPlan(long ChapterId, int Number, string Title, string? Summary, string DatabasePath,
    int TargetWords, int WrittenWords, string Status, IReadOnlyList<BookChapterScene> Scenes,
    IReadOnlyList<long> PassageIds, int OpenAuditCount);
public sealed record BookChapterReceipt(long ChapterId, long SceneId, long PassageId, string DatabasePath,
    int PassageWords, int SceneWords, int ChapterWords, int TargetWords, string Status, string? NextScene);
public sealed record BookSceneCompletionReceipt(long ChapterId, long SceneId, int PlannedWords,
    int WrittenWords, int ChapterTargetWords, string ChapterStatus, string? NextScene, string Reason);
public sealed record BookChapterExcerpt(long ChapterId, long ChapterRevision, string DatabasePath, string Content, int Utf8Bytes,
    IReadOnlyList<long> PassageIds, IReadOnlyList<long> UnavailablePassageIds, bool Truncated);
public sealed record BookChapterContext(long ChapterId, string DatabasePath, string Status, int WrittenWords,
    int TargetWords, BookChapterScene? CurrentScene, string ChapterPlan, string PriorChapterEnding,
    string RecentExcerpt, string NextChapterPlan, string StoryContinuity, string BibleContext,
    IReadOnlyList<string> OpenAudits);
public sealed record BookChapterRewriteContext(string Mode, string Strategy, BookChapterPlan Chapter,
    BookChapterExcerpt SelectedPassages, string ContinuityBefore, BookChapterAudit Audit, string BibleContext,
    int MinimumReplacementWords);
public sealed record BookChapterAudit(long Id, long ChapterId, string Scope, string Title, string Findings,
    string Recommendation, string Severity, string State, IReadOnlyList<long> PassageIds, DateTimeOffset CreatedAt)
{
    public string Actionability { get; init; } = "repair-required";
    public long? ObservedRevision { get; init; }
}
public sealed record BookChapterAuditEntry(long Id, long ChapterId, string Scope, string Title, string Findings,
    string Recommendation, string Severity, string State, IReadOnlyList<long> PassageIds, DateTimeOffset CreatedAt,
    string? Resolution, DateTimeOffset? ResolvedAt, bool HasAppliedRepair,
    IReadOnlyList<long> ActivePassageIds, IReadOnlyList<long> SupersededPassageIds)
{
    public string Actionability { get; init; } = "repair-required";
    public long? ObservedRevision { get; init; }
}
public sealed record BookChapterAuditResolution(long Id, long ChapterId, string State, string Resolution, DateTimeOffset ResolvedAt);

public sealed partial class BookLibrary
{
    private const int MaximumChapterWords = 150_000;
    private const int MaximumChapterPassageCharacters = 64_000;
    private const int MaximumChapterExcerptBytes = 32 * 1024;
    private readonly ConcurrentDictionary<string, object> chapterLocks = new(StringComparer.OrdinalIgnoreCase);

    public BookChapterPlan SaveChapterContinuitySummary(string bookId, long chapterId, string summary)
    {
        summary = NormalizeText(summary, 8_000, "chapter continuity summary", preserveLines: true);
        var book = Get(bookId);
        var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath);
            EnsureChapterSchema(connection);
            using var transaction = connection.BeginTransaction();
            _ = ReadChapterPlan(connection, chapterId, transaction);
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE chapters SET summary=$summary,revision=revision+1 WHERE id=$chapter; UPDATE chapter_workflows SET revision=revision+1 WHERE chapter_id=$chapter;";
            command.Parameters.AddWithValue("$summary", summary);
            command.Parameters.AddWithValue("$chapter", chapterId);
            if (command.ExecuteNonQuery() != 2) throw new IOException("The chapter summary was not saved.");
            var updated = ReadChapterPlan(connection, chapterId, transaction);
            transaction.Commit();
            return updated;
        }
    }

    public BookChapterPlan PlanChapter(string bookId, int number, string title, string? summary, int targetWords,
        IReadOnlyList<(string Title, string Purpose, int? TargetWords)> scenes)
    {
        if (number is < 1 or > 10_000) throw new ArgumentOutOfRangeException(nameof(number));
        title = NormalizeText(title, 160, "chapter title");
        summary = string.IsNullOrWhiteSpace(summary) ? null : NormalizeText(summary, 8_000, "chapter summary", preserveLines: true);
        if (targetWords is < 500 or > MaximumChapterWords) throw new ArgumentOutOfRangeException(nameof(targetWords), "Chapter target must be 500-150,000 words.");
        if (scenes.Count is < 1 or > 30) throw new ArgumentException("A chapter plan requires 1-30 scenes.");
        var normalized = scenes.Select(x => (NormalizeText(x.Title, 160, "scene title"),
            NormalizeText(x.Purpose, 2_000, "scene purpose", preserveLines: true), x.TargetWords)).ToList();
        if (normalized.Select(x => x.Item1).Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Count)
            throw new ArgumentException("Scene titles must be distinct within a chapter.");
        var allocations = AllocateTargets(targetWords, normalized.Select(x => x.TargetWords).ToArray());
        var book = Get(bookId);
        var gate = chapterLocks.GetOrAdd(bookId + ":" + number, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath);
            EnsureChapterSchema(connection);
            EnsureProductionSchema(connection);
            EnsureStorySchema(connection);
            using (var sequence = connection.CreateCommand())
            {
                sequence.CommandText = "SELECT COUNT(*),COALESCE(MAX(number),0) FROM chapters;";
                using var row = sequence.ExecuteReader(); row.Read();
                var count = row.GetInt32(0); var maximum = row.GetInt32(1); row.Close();
                if (maximum != count)
                    throw new InvalidOperationException("The existing chapter sequence contains a gap. Repair that sequence before planning more prose.");
                var expected = count + 1;
                if (number != expected)
                     throw new InvalidOperationException($"Chapter plans are sequential. Chapter {expected} is next; chapter {number} cannot be planned ahead of reviewed prior work.");
            }
            using (var configured = connection.CreateCommand())
            {
                configured.CommandText = "SELECT COUNT(*) FROM book_production WHERE id=1;";
                if (Convert.ToInt32(configured.ExecuteScalar()) == 1)
                {
                    var production = ReadProductionStatus(connection, book);
                    if (production.State != "active" || production.NextAction != "plan-next-chapter" ||
                        number != production.NextChapterNumber)
                        throw new InvalidOperationException("Production is not ready to plan a new chapter. Refresh book.production.status and follow its exact nextAction.");
                }
            }
            using var exists = connection.CreateCommand();
            exists.CommandText = "SELECT COUNT(*) FROM chapters WHERE number=$number;";
            exists.Parameters.AddWithValue("$number", number);
            if (Convert.ToInt32(exists.ExecuteScalar()) != 0) throw new InvalidOperationException("That chapter number already exists.");
            using var transaction = connection.BeginTransaction();
                using var chapter = connection.CreateCommand(); chapter.Transaction = transaction;
                chapter.CommandText = "INSERT INTO chapters(number,title,summary,status) VALUES($number,$title,$summary,'draft'); SELECT last_insert_rowid();";
                chapter.Parameters.AddWithValue("$number", number); chapter.Parameters.AddWithValue("$title", title);
                chapter.Parameters.AddWithValue("$summary", (object?)summary ?? DBNull.Value);
                var chapterId = (long)(chapter.ExecuteScalar() ?? throw new IOException("Chapter ID was not returned."));
                var now = DateTimeOffset.UtcNow.ToString("O");
                using var workflow = connection.CreateCommand(); workflow.Transaction = transaction;
                workflow.CommandText = "INSERT INTO chapter_workflows(chapter_id,manuscript_path,target_words,status,created_utc,updated_utc) VALUES($id,$path,$target,'planned',$now,$now);";
                workflow.Parameters.AddWithValue("$id", chapterId); workflow.Parameters.AddWithValue("$path", book.DatabasePath);
                workflow.Parameters.AddWithValue("$target", targetWords); workflow.Parameters.AddWithValue("$now", now); workflow.ExecuteNonQuery();
                for (var index = 0; index < normalized.Count; index++)
                {
                    using var scene = connection.CreateCommand(); scene.Transaction = transaction;
                    scene.CommandText = "INSERT INTO chapter_scenes(chapter_id,sequence,title,purpose,target_words,status) VALUES($chapter,$sequence,$title,$purpose,$target,'planned');";
                    scene.Parameters.AddWithValue("$chapter", chapterId); scene.Parameters.AddWithValue("$sequence", index + 1);
                    scene.Parameters.AddWithValue("$title", normalized[index].Item1); scene.Parameters.AddWithValue("$purpose", normalized[index].Item2);
                    scene.Parameters.AddWithValue("$target", allocations[index]); scene.ExecuteNonQuery();
                }
                BindExplicitStoryBeatsToChapter(connection, transaction, chapterId, number, now);
            transaction.Commit();
            return ReadChapterPlan(connection, chapterId);
        }
    }

    public BookChapterPlan ChapterStatus(string bookId, long chapterId)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection);
        return ReadChapterPlan(connection, chapterId);
    }

    public BookSceneCompletionReceipt CompleteChapterScene(string bookId, long chapterId, long sceneId, string reason)
    {
        reason = NormalizeText(reason, 1_000, "scene completion reason", preserveLines: true);
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
            using var transaction = connection.BeginTransaction();
            var plan = ReadChapterPlan(connection, chapterId, transaction);
            var current = RequireCurrentWorkflowScene(plan, sceneId);
            if (current.WrittenWords < 100)
                throw new InvalidOperationException("A scene needs at least 100 measured words before it can be marked naturally complete.");
            MarkWorkflowSceneComplete(connection, transaction, sceneId, reason);
            RefreshChapterProgress(connection, chapterId, transaction);
            plan = ReadChapterPlan(connection, chapterId, transaction);
            var next = plan.Scenes.FirstOrDefault(x => x.Status != "complete");
            var result = new BookSceneCompletionReceipt(chapterId, sceneId, current.TargetWords, current.WrittenWords,
                plan.TargetWords, plan.Status, next is null ? null : $"{next.Sequence}. {next.Title}", reason);
            transaction.Commit();
            return result;
        }
    }

    public BookChapterReceipt AppendChapterPassage(string bookId, long chapterId, long sceneId, string operationId, string content,
        int? minimumWords = null, int? maximumWords = null)
    {
        operationId = OperationId(operationId);
        content = NormalizeText(content, MaximumChapterPassageCharacters, "chapter passage", preserveLines: true);
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
            using var transaction = connection.BeginTransaction();
            var plan = ReadChapterPlan(connection, chapterId, transaction);
            if (ExistingPassage(connection, chapterId, operationId, transaction) is { } existing)
            {
                if (!string.Equals(existing.Content, content, StringComparison.Ordinal))
                    throw new InvalidOperationException("This operation ID already belongs to different chapter prose.");
                return CommitChapterReceipt(connection, transaction, plan, existing.SceneId, existing.Id, existing.WordCount);
            }
            var current = plan.Scenes.FirstOrDefault(x => x.Status != "complete") ?? throw new InvalidOperationException("Every chapter scene is already explicitly complete.");
            if (current.Id != sceneId) throw new InvalidOperationException($"Scene {current.Sequence}, {current.Title}, is the next scene that needs prose.");
            var words = CountWords(content); if (words < 25) throw new ArgumentException("A chapter passage must contain at least 25 words.");
            ValidateGeneratedWordBounds(words, minimumWords, maximumWords, "chapter passage");
            EnsureCandidateIsDistinct(connection, chapterId, content, [], transaction: transaction);
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "INSERT INTO chapter_passages(chapter_id,scene_id,operation_id,position,content,word_count,status,created_utc,updated_utc) SELECT $chapter,$scene,$operation,COALESCE(MAX(position),0)+1,$content,$words,'active',$now,$now FROM chapter_passages WHERE chapter_id=$chapter; SELECT last_insert_rowid();";
            command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$scene", sceneId);
            command.Parameters.AddWithValue("$operation", operationId); command.Parameters.AddWithValue("$words", words);
            command.Parameters.AddWithValue("$content", content);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            var passageId = (long)(command.ExecuteScalar() ?? throw new IOException("Passage ID was not returned."));
            RefreshChapterProgress(connection, chapterId, transaction);
            return CommitChapterReceipt(connection, transaction, ReadChapterPlan(connection, chapterId, transaction), sceneId, passageId, words);
        }
    }

    public BookChapterExcerpt ReadChapterExcerpt(string bookId, long chapterId, IReadOnlyList<long> passageIds, int maximumUtf8Bytes)
    {
        maximumUtf8Bytes = Math.Clamp(maximumUtf8Bytes, 512, MaximumChapterExcerptBytes);
        if (passageIds.Count > 8 || passageIds.Any(x => x < 1)) throw new ArgumentException("Select at most eight valid passage IDs.");
        var book = Get(bookId); using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
        using var transaction = connection.BeginTransaction();
        var plan = ReadChapterPlan(connection, chapterId, transaction);
        var chapterRevision = ReadWorkflowChapterRevision(connection, transaction, chapterId);
        var selected = new List<long>(); var unavailable = new List<long>();
        var builder = new StringBuilder(); var truncated = false;
        if (passageIds.Count == 0)
        {
            var active = ActivePassages(connection, chapterId, transaction).TakeLast(3).Select(x => x.Id).ToArray();
            passageIds = active;
        }
        foreach (var id in passageIds.Distinct())
        {
            var passage = TryPassage(connection, chapterId, id, transaction);
            if (passage is null || passage.Status != "active") { unavailable.Add(id); continue; }
            var labeled = $"\n[passage:{id}; scene:{passage.SceneId}]\n{passage.Content}\n";
            var remaining = maximumUtf8Bytes - Encoding.UTF8.GetByteCount(builder.ToString());
            if (remaining <= 0) { truncated = true; break; }
            var bounded = BoundUtf8(labeled, remaining); builder.Append(bounded);
            if (bounded.Length != labeled.Length) { truncated = true; break; }
            selected.Add(id);
        }
        var result = builder.ToString().Trim();
        transaction.Commit();
        return new(chapterId, chapterRevision, plan.DatabasePath, result, Encoding.UTF8.GetByteCount(result), selected, unavailable, truncated);
    }

    public BookChapterContext AssembleChapterContext(string bookId, long chapterId, string focus,
        IReadOnlyList<string> recordIds, int maximumUtf8Bytes)
    {
        maximumUtf8Bytes = Math.Clamp(maximumUtf8Bytes, 1024, MaximumChapterExcerptBytes);
        var plan = ChapterStatus(bookId, chapterId);
        var book = Get(bookId); using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
        var current = plan.Scenes.FirstOrDefault(x => x.Status != "complete");
        var planContext = ChapterPlanContext(plan, Math.Clamp(maximumUtf8Bytes / 8, 640, 2 * 1024));
        var priorEnding = "";
        if (plan.Number > 1)
        {
            long? priorChapterId;
            using (var previous = connection.CreateCommand())
            {
                previous.CommandText = "SELECT id FROM chapters WHERE number=$number;";
                previous.Parameters.AddWithValue("$number", plan.Number - 1);
                priorChapterId = previous.ExecuteScalar() as long?;
            }
            if (priorChapterId is { } priorId)
                priorEnding = ReadChapterEnding(connection, priorId, Math.Min(4 * 1024, maximumUtf8Bytes / 5));
        }
        var excerptBudget = Math.Min(4 * 1024, Math.Max(768, maximumUtf8Bytes / 5));
        var excerpt = ReadChapterEnding(connection, chapterId, excerptBudget);
        var nextPlan = ReadAdjacentChapterPlan(connection, plan.Number + 1, Math.Clamp(maximumUtf8Bytes / 10, 512, 1600));
        var storyBudget = Math.Clamp(maximumUtf8Bytes / 4, 1024, 5 * 1024);
        var story = StoryArchitectureContext(connection, storyBudget, plan.Number, ReadPlannedChapterGoal(connection));
        var used = Encoding.UTF8.GetByteCount(planContext) + Encoding.UTF8.GetByteCount(priorEnding) +
            Encoding.UTF8.GetByteCount(excerpt) + Encoding.UTF8.GetByteCount(nextPlan) + Encoding.UTF8.GetByteCount(story) + 600;
        var bibleBudget = Math.Max(512, maximumUtf8Bytes - used);
        var bible = AssembleContext(bookId, focus, "situation", recordIds, Math.Min(24 * 1024, bibleBudget)).Content;
        var audits = OpenAuditSummaries(connection, chapterId, 8);
        return new(chapterId, plan.DatabasePath, plan.Status, plan.WrittenWords, plan.TargetWords, current,
            planContext, priorEnding, excerpt, nextPlan, story, bible, audits);
    }

    private static string ChapterPlanContext(BookChapterPlan plan, int maximumUtf8Bytes)
    {
        var builder = new StringBuilder();
        builder.Append("Chapter ").Append(plan.Number).Append(": ").Append(plan.Title)
            .Append(" [").Append(plan.WrittenWords).Append('/').Append(plan.TargetWords).AppendLine(" words]");
        if (!string.IsNullOrWhiteSpace(plan.Summary)) builder.Append("Outcome: ").AppendLine(plan.Summary);
        foreach (var scene in plan.Scenes)
            builder.Append(scene.Sequence).Append(". ").Append(scene.Title).Append(" [").Append(scene.Status).Append("]: ")
                .AppendLine(scene.Purpose);
        return BoundUtf8(builder.ToString().Trim(), maximumUtf8Bytes);
    }

    private static string ReadAdjacentChapterPlan(SqliteConnection connection, int chapterNumber, int maximumUtf8Bytes)
    {
        using var chapter = connection.CreateCommand();
        chapter.CommandText = "SELECT id FROM chapters WHERE number=$number;";
        chapter.Parameters.AddWithValue("$number", chapterNumber);
        var value = chapter.ExecuteScalar();
        if (value is null or DBNull) return "No next chapter is planned yet.";
        return ChapterPlanContext(ReadChapterPlan(connection, Convert.ToInt64(value)), maximumUtf8Bytes);
    }

    private static string ReadChapterEnding(SqliteConnection connection, long chapterId, int maximumUtf8Bytes)
    {
        var passage = ActivePassages(connection, chapterId).LastOrDefault();
        if (passage is null) return "";
        var label = $"[passage:{passage.Id}; scene:{passage.SceneId}; ending]\n";
        var available = Math.Max(1, maximumUtf8Bytes - Encoding.UTF8.GetByteCount(label));
        var ending = BoundUtf8Tail(passage.Content, available);
        if (ending.Length > 0 && char.IsLowSurrogate(ending[0])) ending = ending[1..];
        if (ending.Length != passage.Content.Length)
        {
            var boundary = ending.IndexOfAny([' ', '\t', '\r', '\n']);
            if (boundary >= 0 && boundary < Math.Min(ending.Length, 160)) ending = ending[(boundary + 1)..].TrimStart();
        }
        return label + ending;
    }

    public BookChapterRewriteContext PrepareChapterRewrite(string bookId, long chapterId, long? auditId, IReadOnlyList<long> passageIds,
        string operationId, string focus, string strategy, IReadOnlyList<string> recordIds, int maximumUtf8Bytes)
    {
        if (passageIds.Count is < 1 or > 2 || passageIds.Distinct().Count() != passageIds.Count)
            throw new ArgumentException("Select one active passage to revise or two distinct adjacent passages to merge.");
        strategy = strategy is "preserve" or "fresh" ? strategy : throw new ArgumentException("Rewrite strategy must be preserve or fresh.");
        maximumUtf8Bytes = Math.Clamp(maximumUtf8Bytes, 2048, MaximumChapterExcerptBytes);
        if (strategy == "fresh") maximumUtf8Bytes = Math.Min(maximumUtf8Bytes, 8 * 1024);
        var book = Get(bookId);
        BookChapterPlan plan;
        BookChapterAudit audit;
        long chapterRevision;
        string continuityBefore;
        int minimumReplacementWords;
        using (var connection = Open(book.DatabasePath))
        {
            EnsureChapterSchema(connection);
            plan = ReadChapterPlan(connection, chapterId);
            using (var revision = connection.CreateCommand())
            {
                revision.CommandText = "SELECT revision FROM chapter_workflows WHERE chapter_id=$chapter;";
                revision.Parameters.AddWithValue("$chapter", chapterId);
                chapterRevision = Convert.ToInt64(revision.ExecuteScalar() ??
                    throw new InvalidOperationException("Chapter workflow revision is unavailable."));
            }
            var selected = passageIds.Select(id => Passage(connection, chapterId, id)).ToArray();
            if (selected.Any(x => x.Status != "active")) throw new InvalidOperationException("Only active passages can be rewritten.");
            var active = ActivePassages(connection, chapterId).ToArray();
            var first = Array.FindIndex(active, x => x.Id == selected[0].Id);
            if (first < 0) throw new InvalidOperationException("The first selected passage is no longer active.");
            if (selected.Length == 2)
            {
                var second = Array.FindIndex(active, x => x.Id == selected[1].Id);
                if (second != first + 1 || selected[0].SceneId != selected[1].SceneId)
                    throw new InvalidOperationException("A generated merge requires two adjacent active passages from the same scene in manuscript order.");
            }
            if (first > 0)
            {
                var previous = active[first - 1];
                continuityBefore = $"[passage:{previous.Id}; scene:{previous.SceneId}; ending]\n" +
                    BoundUtf8Tail(previous.Content, Math.Min(4 * 1024, maximumUtf8Bytes / 4));
            }
            else if (plan.Number > 1)
            {
                using var previousChapter = connection.CreateCommand();
                previousChapter.CommandText = "SELECT id FROM chapters WHERE number=$number;";
                previousChapter.Parameters.AddWithValue("$number", plan.Number - 1);
                var previousChapterId = previousChapter.ExecuteScalar() as long?;
                continuityBefore = previousChapterId is { } priorId
                    ? ReadChapterEnding(connection, priorId, Math.Min(4 * 1024, maximumUtf8Bytes / 4)) : "";
            }
            else continuityBefore = "";
            audit = EnsureRepairAudit(connection, chapterId, auditId, passageIds, operationId, focus);
            var selectedScene = plan.Scenes.Single(x => x.Id == selected[0].SceneId);
            var laterSceneHasProse = plan.Scenes.Any(x => x.Sequence > selectedScene.Sequence && x.WrittenWords > 0);
            minimumReplacementWords = selectedScene.Status == "complete" && laterSceneHasProse
                ? Math.Max(25, 100 -
                    (selectedScene.WrittenWords - selected.Sum(x => x.WordCount)))
                : 25;
        }
        BookChapterExcerpt excerpt;
        if (strategy == "fresh")
            excerpt = new(chapterId, chapterRevision, plan.DatabasePath, "", 0, passageIds.ToArray(), [], false);
        else
        {
            var excerptBudget = Math.Min(20 * 1024, maximumUtf8Bytes * 2 / 3);
            excerpt = ReadChapterExcerpt(bookId, chapterId, passageIds, excerptBudget);
            if (excerpt.PassageIds.Count != passageIds.Count || excerpt.Truncated)
                throw new InvalidOperationException("The selected passage text does not fit the configured rewrite context. Increase the rewrite context or select a smaller passage.");
        }
        var bibleBudget = Math.Max(512, maximumUtf8Bytes - excerpt.Utf8Bytes - Encoding.UTF8.GetByteCount(continuityBefore) - 1200);
        var bible = AssembleContext(bookId, focus, "situation", recordIds, Math.Min(24 * 1024, bibleBudget)).Content;
        return new(passageIds.Count == 1 ? "revise" : "merge", strategy, plan, excerpt, continuityBefore, audit, bible,
            minimumReplacementWords);
    }

    public BookChapterAudit RecordChapterAudit(string bookId, long chapterId, string scope, string title,
        string findings, string recommendation, string severity, IReadOnlyList<long> passageIds)
    {
        scope = scope is "passage" or "transition" or "scene" or "chapter" ? scope : throw new ArgumentException("Audit scope must be passage, transition, scene, or chapter.");
        severity = severity is "note" or "minor" or "major" or "blocking" ? severity : throw new ArgumentException("Audit severity must be note, minor, major, or blocking.");
        title = NormalizeText(title, 200, "audit title"); findings = NormalizeText(findings, 16_000, "audit findings", true);
        recommendation = NormalizeText(recommendation, 16_000, "audit recommendation", true);
        if (passageIds.Count > 12 || passageIds.Any(x => x < 1)) throw new ArgumentException("An audit can reference at most twelve valid passage IDs.");
        var book = Get(bookId); using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection); _ = ReadChapterPlan(connection, chapterId);
        foreach (var id in passageIds.Distinct()) _ = Passage(connection, chapterId, id);
        var distinctPassageIds = passageIds.Distinct().ToArray();
        var passageKey = string.Join(',', distinctPassageIds);
        using (var existing = connection.CreateCommand())
        {
            existing.CommandText = "SELECT id,created_utc FROM chapter_audits WHERE chapter_id=$chapter AND state='open' AND passage_ids=$passages AND (title=$title OR findings=$findings) ORDER BY id LIMIT 1;";
            existing.Parameters.AddWithValue("$chapter", chapterId); existing.Parameters.AddWithValue("$passages", passageKey);
            existing.Parameters.AddWithValue("$title", title); existing.Parameters.AddWithValue("$findings", findings);
            using var row = existing.ExecuteReader();
            if (row.Read()) return new(row.GetInt64(0), chapterId, scope, title, findings, recommendation, severity,
                "open", distinctPassageIds, DateTimeOffset.Parse(row.GetString(1)));
        }
        var now = DateTimeOffset.UtcNow;
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO chapter_audits(chapter_id,scope,title,findings,recommendation,severity,state,passage_ids,created_utc) VALUES($chapter,$scope,$title,$findings,$recommendation,$severity,'open',$passages,$now); SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$title", title); command.Parameters.AddWithValue("$findings", findings);
        command.Parameters.AddWithValue("$recommendation", recommendation); command.Parameters.AddWithValue("$severity", severity);
        command.Parameters.AddWithValue("$passages", passageKey); command.Parameters.AddWithValue("$now", now.ToString("O"));
        var idValue = (long)(command.ExecuteScalar() ?? throw new IOException("Audit ID was not returned."));
        return new(idValue, chapterId, scope, title, findings, recommendation, severity, "open", distinctPassageIds, now);
    }

    public IReadOnlyList<BookChapterAuditEntry> ListChapterAudits(string bookId, long chapterId, string state, int limit)
    {
        if (state is not ("open" or "resolved" or "all")) throw new ArgumentException("Audit state must be open, resolved, or all.");
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var book = Get(bookId); using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
        using var transaction = connection.BeginTransaction(deferred: true);
        _ = ReadChapterPlan(connection, chapterId, transaction);
        var hasWorkflowProofs = TableExists(connection, "book_workflow_repair_proofs", transaction);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT a.id,a.scope,a.title,a.findings,a.recommendation,a.severity,a.state,a.passage_ids,a.created_utc,
                   a.resolution,a.resolved_utc,a.actionability,a.observed_revision,
                   EXISTS(SELECT 1 FROM chapter_edits e WHERE e.chapter_id=a.chapter_id AND e.audit_id=a.id)
            FROM chapter_audits a
            WHERE a.chapter_id=$chapter AND ($state='all' OR a.state=$state)
            ORDER BY CASE WHEN a.state='open' THEN 0 ELSE 1 END,a.id
            LIMIT $limit;
            """;
        var activePassageIds = ActivePassages(connection, chapterId, transaction).Select(x => x.Id).ToHashSet();
        command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$limit", limit); using var reader = command.ExecuteReader();
        var result = new List<BookChapterAuditEntry>();
        while (reader.Read())
        {
            var ids = reader.GetString(7).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray();
            var audit = new BookChapterAudit(reader.GetInt64(0), chapterId, reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), ids, DateTimeOffset.Parse(reader.GetString(8)));
            var workflowEvidence = hasWorkflowProofs ? CurrentWorkflowRepairEvidenceForAudit(connection, transaction, audit) : null;
            result.Add(new BookChapterAuditEntry(audit.Id, chapterId, audit.Scope, audit.Title, audit.Findings, audit.Recommendation, audit.Severity,
                audit.State, ids, audit.CreatedAt, reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : DateTimeOffset.Parse(reader.GetString(10)), workflowEvidence ?? (reader.GetInt64(13) != 0),
                ids.Where(activePassageIds.Contains).ToArray(), ids.Where(id => !activePassageIds.Contains(id)).ToArray())
                { Actionability = reader.GetString(11), ObservedRevision = reader.IsDBNull(12) ? null : reader.GetInt64(12) });
        }
        reader.Close(); transaction.Commit();
        return result;
    }

    public BookChapterAuditResolution ResolveChapterAudit(string bookId, long chapterId, long auditId, string disposition, string resolution)
    {
        if (auditId < 1) throw new ArgumentOutOfRangeException(nameof(auditId));
        if (disposition is not ("repaired" or "declined")) throw new ArgumentException("Audit disposition must be repaired or declined.");
        resolution = NormalizeText(resolution, 4_000, "audit resolution", true);
        var book = Get(bookId); using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
        using var transaction = connection.BeginTransaction();
        _ = ReadChapterPlan(connection, chapterId, transaction);
        var audit = OpenChapterAudit(connection, chapterId, auditId, transaction);
        if (disposition == "repaired")
        {
            var workflowEvidence = TableExists(connection, "book_workflow_repair_proofs", transaction)
                ? CurrentWorkflowRepairEvidenceForAudit(connection, transaction, audit) : null;
            if (workflowEvidence is false)
                throw new InvalidOperationException("This audit has missing or stale workflow repair proof. Repair its cited passages at their current revisions before resolving it.");
            if (workflowEvidence is null)
            {
                using var proof = connection.CreateCommand(); proof.Transaction = transaction;
                proof.CommandText = "SELECT COUNT(*) FROM chapter_edits WHERE chapter_id=$chapter AND audit_id=$audit;";
                proof.Parameters.AddWithValue("$chapter", chapterId); proof.Parameters.AddWithValue("$audit", auditId);
                if (Convert.ToInt32(proof.ExecuteScalar()) == 0)
                    throw new InvalidOperationException("This audit has no applied repair. Apply an audit-bound revise or merge before resolving it as repaired.");
            }
        }
        var now = DateTimeOffset.UtcNow;
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE chapter_audits SET state='resolved',resolution=$resolution,resolved_utc=$now WHERE id=$id AND chapter_id=$chapter AND state='open';";
        command.Parameters.AddWithValue("$resolution", resolution); command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$id", auditId); command.Parameters.AddWithValue("$chapter", chapterId);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The audit is missing or was already resolved.");
        transaction.Commit();
        return new(auditId, chapterId, "resolved", resolution, now);
    }

    public BookChapterReceipt ReviseChapterPassage(string bookId, long chapterId, long passageId, string operationId, string content,
        long? auditId = null, int? minimumWords = null, int? maximumWords = null)
    {
        operationId = OperationId(operationId); content = NormalizeText(content, MaximumChapterPassageCharacters, "revised passage", true);
        var words = CountWords(content); if (words < 25) throw new ArgumentException("A revised chapter passage must contain at least 25 words.");
        ValidateGeneratedWordBounds(words, minimumWords, maximumWords, "chapter revision");
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
            using var transaction = connection.BeginTransaction();
            var plan = ReadChapterPlan(connection, chapterId, transaction); var passage = Passage(connection, chapterId, passageId, transaction);
            if (passage.Status != "active") throw new InvalidOperationException("Only an active passage can be revised.");
            if (EditExists(connection, chapterId, operationId, transaction)) return CommitChapterReceipt(connection, transaction, plan, passage.SceneId, passage.Id, passage.WordCount);
            if (auditId.HasValue)
            {
                var audit = OpenChapterAudit(connection, chapterId, auditId.Value, transaction);
                if (!audit.PassageIds.Contains(passageId)) throw new InvalidOperationException("The selected open audit does not cite this passage.");
            }
            if (string.Equals(passage.Content.Trim(), content.Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException("The generated revision is unchanged. Keep the audit open and try a more specific repair focus.");
            EnsureReplacementPreservesManuscriptOrder(connection, plan, [passage], words);
            EnsureCandidateIsDistinct(connection, chapterId, content, [passageId], transaction: transaction);
            using var update = connection.CreateCommand(); update.Transaction = transaction;
            update.CommandText = "UPDATE chapter_passages SET content=$content,word_count=$words,revision=revision+1,updated_utc=$now WHERE id=$id;";
            update.Parameters.AddWithValue("$content", content); update.Parameters.AddWithValue("$words", words); update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); update.Parameters.AddWithValue("$id", passageId); update.ExecuteNonQuery();
            RecordEdit(connection, transaction, chapterId, operationId, "revise", passageId + "", auditId);
            RefreshChapterProgress(connection, chapterId, transaction);
            return CommitChapterReceipt(connection, transaction, ReadChapterPlan(connection, chapterId, transaction), passage.SceneId, passageId, words);
        }
    }

    public BookChapterReceipt CopyEditChapterPassage(string bookId, long chapterId, long passageId, long auditId,
        string operationId, string expectedText, string replacementText)
    {
        operationId = OperationId(operationId);
        if (string.IsNullOrEmpty(expectedText) || expectedText.Length > 4_000 || expectedText.Contains('\0'))
            throw new ArgumentException("Expected copy-edit text must contain 1-4,000 characters without a null character.");
        if (replacementText.Length > 4_000 || replacementText.Contains('\0'))
            throw new ArgumentException("Replacement copy-edit text must contain at most 4,000 characters without a null character.");
        if (string.Equals(expectedText, replacementText, StringComparison.Ordinal))
            throw new ArgumentException("The copy-edit replacement must differ from the expected text.");
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
            using var transaction = connection.BeginTransaction();
            var plan = ReadChapterPlan(connection, chapterId, transaction); var passage = Passage(connection, chapterId, passageId, transaction);
            if (passage.Status != "active") throw new InvalidOperationException("Only an active passage can be copy-edited.");
            if (EditExists(connection, chapterId, operationId, transaction)) return CommitChapterReceipt(connection, transaction, plan, passage.SceneId, passage.Id, passage.WordCount);
            var audit = OpenChapterAudit(connection, chapterId, auditId, transaction);
            if (!audit.PassageIds.Contains(passageId)) throw new InvalidOperationException("The selected open audit does not cite this passage.");
            var first = passage.Content.IndexOf(expectedText, StringComparison.Ordinal);
            if (first < 0) throw new InvalidOperationException("The expected copy-edit text is not present in the active passage. Reread the passage instead of approximating it.");
            if (passage.Content.IndexOf(expectedText, first + expectedText.Length, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException("The expected copy-edit text occurs more than once. Use a longer exact selection so only one location can change.");
            var revised = passage.Content[..first] + replacementText + passage.Content[(first + expectedText.Length)..];
            var words = CountWords(revised); if (words < 25) throw new InvalidOperationException("The copy edit would leave an invalid passage shorter than 25 words.");
            EnsureReplacementPreservesManuscriptOrder(connection, plan, [passage], words);
            // Legacy or imported prose can already contain the duplication this exact, audit-bound edit is
            // repairing. Permit a bounded intermediate edit only when it measurably reduces every remaining
            // duplicate comparison; subsequent edits can then remove another repeated boundary.
            EnsureCandidateIsDistinct(connection, chapterId, revised, [passageId], passage.Content, transaction);
            using var update = connection.CreateCommand(); update.Transaction = transaction;
            update.CommandText = "UPDATE chapter_passages SET content=$content,word_count=$words,revision=revision+1,updated_utc=$now WHERE id=$id;";
            update.Parameters.AddWithValue("$content", revised); update.Parameters.AddWithValue("$words", words);
            update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); update.Parameters.AddWithValue("$id", passageId); update.ExecuteNonQuery();
            RecordEdit(connection, transaction, chapterId, operationId, "copyedit", passageId.ToString(), auditId);
            RefreshChapterProgress(connection, chapterId, transaction);
            return CommitChapterReceipt(connection, transaction, ReadChapterPlan(connection, chapterId, transaction), passage.SceneId, passageId, words);
        }
    }

    public BookChapterReceipt MergeChapterPassages(string bookId, long chapterId, long firstPassageId, long secondPassageId,
        string operationId, string mergedContent, long? auditId = null, int? minimumWords = null, int? maximumWords = null)
    {
        operationId = OperationId(operationId); mergedContent = NormalizeText(mergedContent, MaximumChapterPassageCharacters, "merged passage", true);
        var words = CountWords(mergedContent); if (words < 25) throw new ArgumentException("A merged chapter passage must contain at least 25 words.");
        ValidateGeneratedWordBounds(words, minimumWords, maximumWords, "merged chapter passage");
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureChapterSchema(connection);
            using var transaction = connection.BeginTransaction();
            var plan = ReadChapterPlan(connection, chapterId, transaction);
            var first = Passage(connection, chapterId, firstPassageId, transaction); var second = Passage(connection, chapterId, secondPassageId, transaction);
            if (EditExists(connection, chapterId, operationId, transaction)) return CommitChapterReceipt(connection, transaction, plan, first.SceneId, first.Id, first.WordCount);
            if (first.Status != "active" || second.Status != "active") throw new InvalidOperationException("Only active passages can be merged.");
            if (first.SceneId != second.SceneId)
                throw new InvalidOperationException("Passages must belong to the same scene. Revise the scene boundary passages separately.");
            var active = ActivePassages(connection, chapterId, transaction).ToList(); var index = active.FindIndex(x => x.Id == firstPassageId);
            if (index < 0 || index + 1 >= active.Count || active[index + 1].Id != secondPassageId)
                throw new InvalidOperationException("Passages must be adjacent and supplied in manuscript order.");
            if (auditId.HasValue)
            {
                var audit = OpenChapterAudit(connection, chapterId, auditId.Value, transaction);
                if (!audit.PassageIds.Contains(firstPassageId) || !audit.PassageIds.Contains(secondPassageId))
                    throw new InvalidOperationException("The selected open audit does not cite both merged passages.");
            }
            EnsureReplacementPreservesManuscriptOrder(connection, plan, [first, second], words);
            EnsureCandidateIsDistinct(connection, chapterId, mergedContent, [firstPassageId, secondPassageId], transaction: transaction);
            using var update = connection.CreateCommand(); update.Transaction = transaction;
            update.CommandText = "UPDATE chapter_passages SET content=$content,word_count=$words,revision=revision+1,updated_utc=$now WHERE id=$first; UPDATE chapter_passages SET status='merged',merged_into_id=$first,updated_utc=$now WHERE id=$second;";
            update.Parameters.AddWithValue("$content", mergedContent); update.Parameters.AddWithValue("$words", words); update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            update.Parameters.AddWithValue("$first", firstPassageId); update.Parameters.AddWithValue("$second", secondPassageId); update.ExecuteNonQuery();
            RecordEdit(connection, transaction, chapterId, operationId, "merge", firstPassageId + "," + secondPassageId, auditId);
            RefreshChapterProgress(connection, chapterId, transaction);
            return CommitChapterReceipt(connection, transaction, ReadChapterPlan(connection, chapterId, transaction), first.SceneId, firstPassageId, words);
        }
    }

    private static int[] AllocateTargets(int total, IReadOnlyList<int?> requested)
    {
        if (requested.Any(x => x is < 100 or > MaximumChapterWords)) throw new ArgumentException("Explicit scene targets must be 100-150,000 words.");
        if (requested.All(x => x.HasValue))
        {
            var result = requested.Select(x => x!.Value).ToArray();
            if (result.Sum() != total) throw new ArgumentException("Explicit scene targets must add up to the chapter target.");
            return result;
        }
        if (requested.Any(x => x.HasValue)) throw new ArgumentException("Either provide every scene target or let the service allocate all of them.");
        var values = Enumerable.Repeat(total / requested.Count, requested.Count).ToArray();
        for (var index = 0; index < total % requested.Count; index++) values[index]++;
        return values;
    }

    private static void ValidateGeneratedWordBounds(int words, int? minimumWords, int? maximumWords, string label)
    {
        if (minimumWords is < 25) throw new ArgumentOutOfRangeException(nameof(minimumWords), "A generated word floor must be at least 25 words.");
        if (maximumWords is < 25) throw new ArgumentOutOfRangeException(nameof(maximumWords), "A generated word ceiling must be at least 25 words.");
        if (minimumWords is { } floor && maximumWords is { } ceiling && floor > ceiling)
            throw new ArgumentException("The generated word floor cannot exceed its ceiling.");
        if (minimumWords is { } minimum && words < minimum)
            throw new ArgumentException($"The generated {label} contains {words:N0} words and is below its validated {minimum:N0}-word floor. Regenerate a complete longer replacement.");
        if (maximumWords is { } maximum && words > maximum)
            throw new ArgumentException($"The generated {label} contains {words:N0} words and exceeds its validated {maximum:N0}-word ceiling. Regenerate a shorter replacement.");
    }

    private static void EnsureReplacementPreservesManuscriptOrder(SqliteConnection connection, BookChapterPlan plan,
        IReadOnlyList<PassageRow> replacedPassages, int replacementWords)
    {
        var scene = plan.Scenes.Single(x => x.Id == replacedPassages[0].SceneId);
        if (scene.Status != "complete") return;
        var resultingWords = scene.WrittenWords - replacedPassages.Sum(x => x.WordCount) + replacementWords;
        const int completionFloor = 100;
        if (resultingWords >= completionFloor ||
            !plan.Scenes.Any(x => x.Sequence > scene.Sequence && x.WrittenWords > 0)) return;
        throw new InvalidOperationException(
            $"The replacement would reopen completed scene {scene.Sequence} while later scene prose already exists. " +
            $"Keep at least {completionFloor:N0} words in this scene or use the bounded chapter rebuild workflow.");
    }

    private static void EnsureChapterSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand(); command.CommandText = """
            CREATE TABLE IF NOT EXISTS chapter_workflows(chapter_id INTEGER PRIMARY KEY REFERENCES chapters(id) ON DELETE CASCADE,manuscript_path TEXT NOT NULL,target_words INTEGER NOT NULL,status TEXT NOT NULL DEFAULT 'planned',created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS chapter_scenes(id INTEGER PRIMARY KEY,chapter_id INTEGER NOT NULL REFERENCES chapters(id) ON DELETE CASCADE,sequence INTEGER NOT NULL,title TEXT NOT NULL,purpose TEXT NOT NULL,target_words INTEGER NOT NULL,status TEXT NOT NULL DEFAULT 'planned',UNIQUE(chapter_id,sequence));
            CREATE TABLE IF NOT EXISTS chapter_passages(id INTEGER PRIMARY KEY,chapter_id INTEGER NOT NULL REFERENCES chapters(id) ON DELETE CASCADE,scene_id INTEGER NOT NULL REFERENCES chapter_scenes(id) ON DELETE CASCADE,operation_id TEXT NOT NULL,position INTEGER NOT NULL,content TEXT NOT NULL,word_count INTEGER NOT NULL,status TEXT NOT NULL DEFAULT 'active',revision INTEGER NOT NULL DEFAULT 1,merged_into_id INTEGER NULL REFERENCES chapter_passages(id),created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL,UNIQUE(chapter_id,operation_id));
            CREATE INDEX IF NOT EXISTS ix_chapter_passages_order ON chapter_passages(chapter_id,position,id);
            CREATE TABLE IF NOT EXISTS chapter_audits(id INTEGER PRIMARY KEY,chapter_id INTEGER NOT NULL REFERENCES chapters(id) ON DELETE CASCADE,scope TEXT NOT NULL,title TEXT NOT NULL,findings TEXT NOT NULL,recommendation TEXT NOT NULL,severity TEXT NOT NULL,state TEXT NOT NULL DEFAULT 'open',passage_ids TEXT NOT NULL,created_utc TEXT NOT NULL,resolution TEXT NULL,resolved_utc TEXT NULL);
            CREATE TABLE IF NOT EXISTS chapter_edits(id INTEGER PRIMARY KEY,chapter_id INTEGER NOT NULL REFERENCES chapters(id) ON DELETE CASCADE,operation_id TEXT NOT NULL,kind TEXT NOT NULL,detail TEXT NOT NULL,created_utc TEXT NOT NULL,UNIQUE(chapter_id,operation_id));
            """; command.ExecuteNonQuery();
        EnsureColumn(connection, "chapter_audits", "resolution", "TEXT NULL");
        EnsureColumn(connection, "chapter_audits", "repair_operation_id", "TEXT NULL");
        // Existing and manually created findings remain mandatory. Only the versioned workflow
        // may explicitly persist a newly classified advisory.
        EnsureColumn(connection, "chapter_audits", "actionability", "TEXT NOT NULL DEFAULT 'repair-required'");
        EnsureColumn(connection, "chapter_audits", "observed_revision", "INTEGER NULL");
        EnsureColumn(connection, "chapter_edits", "audit_id", "INTEGER NULL REFERENCES chapter_audits(id)");
        EnsureColumn(connection, "chapter_passages", "position", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "chapter_passages", "content", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "chapter_workflows", "revision", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "chapter_scenes", "completion_reason", "TEXT NULL");
        EnsureColumn(connection, "chapter_scenes", "completed_utc", "TEXT NULL");
        using var index = connection.CreateCommand();
        index.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS ix_chapter_audits_repair_operation ON chapter_audits(chapter_id,repair_operation_id) WHERE repair_operation_id IS NOT NULL;";
        index.ExecuteNonQuery();
        using var derivedState = connection.CreateCommand();
        derivedState.CommandText = """
            UPDATE chapters
            SET status=(SELECT w.status FROM chapter_workflows w WHERE w.chapter_id=chapters.id)
            WHERE EXISTS(SELECT 1 FROM chapter_workflows w WHERE w.chapter_id=chapters.id AND w.status<>chapters.status);
            """;
        derivedState.ExecuteNonQuery();
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string declaration)
    {
        using var inspect = connection.CreateCommand(); inspect.CommandText = $"PRAGMA table_info({table});";
        using var rows = inspect.ExecuteReader(); var found = false;
        while (rows.Read()) if (rows.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
        rows.Close(); if (found) return;
        using var alter = connection.CreateCommand(); alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declaration};"; alter.ExecuteNonQuery();
    }

    private static BookChapterPlan ReadChapterPlan(SqliteConnection connection, long chapterId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT c.number,c.title,c.summary,w.manuscript_path,w.target_words,w.status FROM chapters c JOIN chapter_workflows w ON w.chapter_id=c.id WHERE c.id=$id;";
        command.Parameters.AddWithValue("$id", chapterId); using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new ArgumentException("Chapter workflow not found. Do not guess chapter or scene IDs; call book.inspect and, when the chapter is not planned, call book.chapter.plan before using the exact returned IDs.");
        var number = reader.GetInt32(0); var title = reader.GetString(1); var summary = reader.IsDBNull(2) ? null : reader.GetString(2);
        var path = reader.GetString(3); var target = reader.GetInt32(4); var status = reader.GetString(5); reader.Close();
        using var scenesCommand = connection.CreateCommand(); scenesCommand.Transaction = transaction;
        scenesCommand.CommandText = "SELECT s.id,s.sequence,s.title,s.purpose,s.target_words,COALESCE(SUM(CASE WHEN p.status='active' THEN p.word_count ELSE 0 END),0),s.status FROM chapter_scenes s LEFT JOIN chapter_passages p ON p.scene_id=s.id WHERE s.chapter_id=$id GROUP BY s.id ORDER BY s.sequence;";
        scenesCommand.Parameters.AddWithValue("$id", chapterId); using var rows = scenesCommand.ExecuteReader(); var scenes = new List<BookChapterScene>();
        while (rows.Read()) scenes.Add(new(rows.GetInt64(0), rows.GetInt32(1), rows.GetString(2), rows.GetString(3), rows.GetInt32(4), Convert.ToInt32(rows.GetInt64(5)), rows.GetString(6)));
        rows.Close();
        var passageIds = ActivePassages(connection, chapterId, transaction).Select(x => x.Id).ToArray();
        using var audits = connection.CreateCommand(); audits.Transaction = transaction;
        audits.CommandText = "SELECT COUNT(*) FROM chapter_audits WHERE chapter_id=$id AND state='open' AND actionability='repair-required';"; audits.Parameters.AddWithValue("$id", chapterId);
        return new(chapterId, number, title, summary, path, target, scenes.Sum(x => x.WrittenWords), status, scenes, passageIds, Convert.ToInt32(audits.ExecuteScalar()));
    }

    private static void RefreshChapterProgress(SqliteConnection connection, long chapterId, SqliteTransaction? transaction = null)
    {
        var plan = ReadChapterPlan(connection, chapterId, transaction);
        foreach (var scene in plan.Scenes)
        {
            // Targets guide pacing. Only an explicit completion decision can end a scene.
            // A rewrite below the existing natural-completion floor reopens that scene.
            var status = scene.Status == "complete" && scene.WrittenWords >= 100
                ? "complete" : scene.WrittenWords > 0 ? "writing" : "planned";
            using var update = connection.CreateCommand(); update.Transaction = transaction;
            update.CommandText = "UPDATE chapter_scenes SET status=$status,completion_reason=CASE WHEN $status='complete' THEN completion_reason ELSE NULL END,completed_utc=CASE WHEN $status='complete' THEN completed_utc ELSE NULL END WHERE id=$id;";
            update.Parameters.AddWithValue("$status", status); update.Parameters.AddWithValue("$id", scene.Id); update.ExecuteNonQuery();
        }
        plan = ReadChapterPlan(connection, chapterId, transaction);
        var chapterStatus = plan.Scenes.All(x => x.Status == "complete")
            ? "complete" : plan.WrittenWords > 0 ? "writing" : "planned";
        using var workflow = connection.CreateCommand(); workflow.Transaction = transaction;
        workflow.CommandText = "UPDATE chapter_workflows SET status=$status,updated_utc=$now,revision=revision+1 WHERE chapter_id=$id; UPDATE chapters SET status=$status,manuscript=NULL,revision=revision+1 WHERE id=$id;";
        workflow.Parameters.AddWithValue("$status", chapterStatus);
        workflow.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); workflow.Parameters.AddWithValue("$id", chapterId); workflow.ExecuteNonQuery();
    }

    private static int CompletionFloor(int targetWords) => Math.Max(1, (int)Math.Ceiling(targetWords * 0.9));

    private sealed record PassageRow(long Id, long SceneId, string OperationId, int Position, string Content, int WordCount, string Status);
    private static PassageRow? ExistingPassage(SqliteConnection connection, long chapterId, string operationId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT id,scene_id,operation_id,position,content,word_count,status FROM chapter_passages WHERE chapter_id=$chapter AND operation_id=$operation;";
        command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$operation", operationId); using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetInt32(5), reader.GetString(6)) : null;
    }
    private static PassageRow Passage(SqliteConnection connection, long chapterId, long passageId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT id,scene_id,operation_id,position,content,word_count,status FROM chapter_passages WHERE chapter_id=$chapter AND id=$id;";
        command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$id", passageId); using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetInt32(5), reader.GetString(6)) : throw new ArgumentException("Chapter passage not found.");
    }
    private static PassageRow? TryPassage(SqliteConnection connection, long chapterId, long passageId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT id,scene_id,operation_id,position,content,word_count,status FROM chapter_passages WHERE chapter_id=$chapter AND id=$id;";
        command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$id", passageId); using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetInt32(5), reader.GetString(6)) : null;
    }
    private static IEnumerable<PassageRow> ActivePassages(SqliteConnection connection, long chapterId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT id,scene_id,operation_id,position,content,word_count,status FROM chapter_passages WHERE chapter_id=$chapter AND status='active' ORDER BY position,id;";
        command.Parameters.AddWithValue("$chapter", chapterId); using var reader = command.ExecuteReader(); var result = new List<PassageRow>();
        while (reader.Read()) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetInt32(5), reader.GetString(6))); return result;
    }
    private static BookChapterReceipt CommitChapterReceipt(SqliteConnection connection, SqliteTransaction transaction,
        BookChapterPlan plan, long sceneId, long passageId, int passageWords)
    {
        var receipt = Receipt(connection, plan, sceneId, passageId, passageWords, transaction);
        transaction.Commit();
        return receipt;
    }

    private static BookChapterReceipt Receipt(SqliteConnection connection, BookChapterPlan plan, long sceneId, long passageId, int passageWords, SqliteTransaction? transaction = null)
    {
        plan = ReadChapterPlan(connection, plan.ChapterId, transaction); var scene = plan.Scenes.Single(x => x.Id == sceneId);
        var next = plan.Scenes.FirstOrDefault(x => x.Status != "complete");
        return new(plan.ChapterId, sceneId, passageId, plan.DatabasePath, passageWords, scene.WrittenWords, plan.WrittenWords, plan.TargetWords, plan.Status, next is null ? null : $"{next.Sequence}. {next.Title}");
    }
    private static IReadOnlyList<string> OpenAuditSummaries(SqliteConnection connection, long chapterId, int limit)
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT severity||': '||title||' — '||recommendation FROM chapter_audits WHERE chapter_id=$id AND state='open' AND actionability='repair-required' ORDER BY id DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$id", chapterId); command.Parameters.AddWithValue("$limit", limit); using var reader = command.ExecuteReader(); var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0)); return result;
    }
    private static BookChapterAudit OpenChapterAudit(SqliteConnection connection, long chapterId, long auditId, SqliteTransaction? transaction = null)
    {
        if (auditId < 1) throw new ArgumentOutOfRangeException(nameof(auditId));
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT id,scope,title,findings,recommendation,severity,state,passage_ids,created_utc,actionability,observed_revision FROM chapter_audits WHERE chapter_id=$chapter AND id=$id;";
        command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$id", auditId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new ArgumentException("Chapter audit not found. Record a new evidence-based audit for this issue instead of asking the author for an internal audit ID.");
        var state = reader.GetString(6);
        if (state != "open") throw new InvalidOperationException("Only an open chapter audit can authorize a generated rewrite. Record a new evidence-based audit for this issue instead of asking the author for an internal audit ID.");
        var passageIds = reader.GetString(7).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(long.Parse).ToArray();
        return new BookChapterAudit(reader.GetInt64(0), chapterId, reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), state, passageIds, DateTimeOffset.Parse(reader.GetString(8)))
            { Actionability = reader.GetString(9), ObservedRevision = reader.IsDBNull(10) ? null : reader.GetInt64(10) };
    }
    private static BookChapterAudit EnsureRepairAudit(SqliteConnection connection, long chapterId, long? auditId,
        IReadOnlyList<long> passageIds, string operationId, string focus)
    {
        operationId = OperationId(operationId);
        if (auditId.HasValue)
        {
            using var selected = connection.CreateCommand();
            selected.CommandText = "SELECT id,scope,title,findings,recommendation,severity,state,passage_ids,created_utc,actionability,observed_revision FROM chapter_audits WHERE chapter_id=$chapter AND id=$id;";
            selected.Parameters.AddWithValue("$chapter", chapterId); selected.Parameters.AddWithValue("$id", auditId.Value);
            using var rows = selected.ExecuteReader();
            if (rows.Read() && rows.GetString(6) == "open" && rows.GetString(9) == "repair-required")
            {
                var ids = rows.GetString(7).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray();
                if (ids.Length == 0 || passageIds.Any(id => !ids.Contains(id)))
                    throw new InvalidOperationException("Every rewritten passage must be cited by the selected open audit.");
                return new BookChapterAudit(rows.GetInt64(0), chapterId, rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4),
                    rows.GetString(5), "open", ids, DateTimeOffset.Parse(rows.GetString(8)))
                    { Actionability = rows.GetString(9), ObservedRevision = rows.IsDBNull(10) ? null : rows.GetInt64(10) };
            }
        }
        using (var existing = connection.CreateCommand())
        {
            existing.CommandText = "SELECT id,scope,title,findings,recommendation,severity,state,passage_ids,created_utc FROM chapter_audits WHERE chapter_id=$chapter AND repair_operation_id=$operation;";
            existing.Parameters.AddWithValue("$chapter", chapterId); existing.Parameters.AddWithValue("$operation", operationId);
            using var rows = existing.ExecuteReader();
            if (rows.Read())
            {
                var ids = rows.GetString(7).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray();
                return new(rows.GetInt64(0), chapterId, rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4),
                    rows.GetString(5), rows.GetString(6), ids, DateTimeOffset.Parse(rows.GetString(8)));
            }
        }
        if (!auditId.HasValue)
        {
            var matching = new List<BookChapterAudit>();
            using var open = connection.CreateCommand();
            open.CommandText = "SELECT id,scope,title,findings,recommendation,severity,state,passage_ids,created_utc FROM chapter_audits WHERE chapter_id=$chapter AND state='open' AND actionability='repair-required' ORDER BY id;";
            open.Parameters.AddWithValue("$chapter", chapterId);
            using var rows = open.ExecuteReader();
            while (rows.Read())
            {
                var ids = rows.GetString(7).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray();
                if (!passageIds.All(ids.Contains)) continue;
                matching.Add(new(rows.GetInt64(0), chapterId, rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4),
                    rows.GetString(5), rows.GetString(6), ids, DateTimeOffset.Parse(rows.GetString(8))));
            }
            if (matching.Count == 1) return matching[0];
            if (matching.Count > 1)
                throw new InvalidOperationException("Multiple open audits cite the selected passage set. List current audits and provide the exact auditId for this repair.");
        }
        var normalizedFocus = NormalizeText(focus, 16_000, "repair focus", true);
        var compactTitle = Regex.Replace(normalizedFocus, @"\s+", " ").Trim();
        if (compactTitle.Length > 140) compactTitle = compactTitle[..140].TrimEnd() + "…";
        var now = DateTimeOffset.UtcNow;
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO chapter_audits(chapter_id,scope,title,findings,recommendation,severity,state,passage_ids,created_utc,repair_operation_id) VALUES($chapter,$scope,$title,$focus,$focus,'minor','open',$passages,$now,$operation); SELECT last_insert_rowid();";
        insert.Parameters.AddWithValue("$chapter", chapterId);
        insert.Parameters.AddWithValue("$scope", passageIds.Count == 1 ? "passage" : "transition");
        insert.Parameters.AddWithValue("$title", "Generated repair: " + compactTitle);
        insert.Parameters.AddWithValue("$focus", normalizedFocus);
        insert.Parameters.AddWithValue("$passages", string.Join(',', passageIds));
        insert.Parameters.AddWithValue("$now", now.ToString("O")); insert.Parameters.AddWithValue("$operation", operationId);
        var createdId = Convert.ToInt64(insert.ExecuteScalar());
        return new(createdId, chapterId, passageIds.Count == 1 ? "passage" : "transition", "Generated repair: " + compactTitle,
            normalizedFocus, normalizedFocus, "minor", "open", passageIds.ToArray(), now);
    }
    private static bool EditExists(SqliteConnection connection, long chapterId, string operationId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT COUNT(*) FROM chapter_edits WHERE chapter_id=$chapter AND operation_id=$operation;";
        command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$operation", operationId); return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }
    private static void RecordEdit(SqliteConnection connection, SqliteTransaction transaction, long chapterId, string operationId, string kind, string detail, long? auditId)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO chapter_edits(chapter_id,operation_id,kind,detail,created_utc,audit_id) VALUES($chapter,$operation,$kind,$detail,$now,$audit);";
        command.Parameters.AddWithValue("$chapter", chapterId); command.Parameters.AddWithValue("$operation", operationId); command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$detail", detail); command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$audit", auditId.HasValue ? auditId.Value : DBNull.Value); command.ExecuteNonQuery();
    }

    private static string OperationId(string value)
    {
        value = NormalizeText(value, 100, "chapter operation ID");
        if (!Regex.IsMatch(value, "^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))) throw new ArgumentException("Chapter operation IDs use letters, digits, dot, underscore, or dash.");
        return value;
    }
    internal static int CountWords(string value) => Regex.Matches(value, @"\b[\p{L}\p{N}]+(?:['’\-][\p{L}\p{N}]+)*\b", RegexOptions.CultureInvariant).Count;
}
