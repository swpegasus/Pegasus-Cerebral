using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookProductionStatus(string BookId, string Title, string State,
    int TargetWords, int TargetPages, int WordsPerPage, int ChapterTargetWords,
    int WrittenWords, int EstimatedPages, int RemainingWords, int PlannedChapters, int PlannedChapterGoal,
    int CompleteChapters, int ReviewedChapters, long? CurrentChapterId,
    int NextChapterNumber, int SuggestedNextChapterWords, string NextAction, string Detail,
    BookProductionPlanningContext? PlanningContext);

public sealed record BookProductionPlanningContext(long? PriorChapterId, int? PriorChapterNumber,
    string? PriorChapterTitle, string ChapterPlanContinuity, string PriorChapterEnding,
    string StoryArchitecture, string BookBibleContext, int Utf8Bytes);
public sealed record BookProductionOutline(string BookId, int ChapterCount, int StartChapter,
    int ReturnedChapters, int? NextChapterNumber, int CompleteChapters,
    string Content, int Utf8Bytes, bool Truncated);
public sealed record BookProductionChapterTarget(long ChapterId, int Number, int SceneCount,
    int PreviousTargetWords, int TargetWords);
public sealed record BookProductionRebalanceReceipt(string BookId, int RemainingWords,
    int UnwrittenChapters, int PreviousTargetWords, int TargetWords,
    IReadOnlyList<BookProductionChapterTarget> Chapters);
public sealed record BookProductionTrimReceipt(string BookId, int FirstChapterNumber,
    int RemovedChapters, string NextAction);

public sealed record BookChapterReviewReceipt(long ChapterId, long ChapterRevision,
    string State, string Note, DateTimeOffset ReviewedAt);
public sealed record BookChapterReviewContext(BookChapterPlan Chapter, long ChapterRevision,
    BookChapterExcerpt Manuscript, BookSimilarityReport Similarity,
    IReadOnlyList<BookChapterAuditEntry> OpenAudits,
    IReadOnlyList<BookChapterAuditEntry> PriorAuditDecisions,
    string PriorChapterEnding, string NextChapterPlan, string StoryContinuity,
    BookAudienceProfile Audience, BookReadabilityMetrics Readability,
    IReadOnlyList<long> AllPassageIds, int BatchStartIndex, int NextPassageIndex,
    int BatchNumber, int BatchCount, bool IsFinalBatch);

public sealed partial class BookLibrary
{
    public BookProductionStatus ConfigureProduction(string bookId, int targetPages = 300,
        int wordsPerPage = 250, int chapterTargetWords = 3500)
    {
        if (targetPages is < 20 or > 2000)
            throw new ArgumentOutOfRangeException(nameof(targetPages), "Production length must be 20-2,000 pages.");
        if (wordsPerPage is < 150 or > 500)
            throw new ArgumentOutOfRangeException(nameof(wordsPerPage), "Words per page must be 150-500.");
        if (chapterTargetWords is < 1000 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(chapterTargetWords), "Chapter target must be 1,000-10,000 words.");
        var targetWords = checked(targetPages * wordsPerPage);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureProductionSchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO book_production(id,target_words,target_pages,words_per_page,chapter_target_words,state,created_utc,updated_utc)
            VALUES(1,$words,$pages,$wordsPerPage,$chapterWords,'active',$now,$now)
            ON CONFLICT(id) DO UPDATE SET target_words=$words,target_pages=$pages,words_per_page=$wordsPerPage,
                chapter_target_words=$chapterWords,state='active',updated_utc=$now;
            """;
        command.Parameters.AddWithValue("$words", targetWords);
        command.Parameters.AddWithValue("$pages", targetPages);
        command.Parameters.AddWithValue("$wordsPerPage", wordsPerPage);
        command.Parameters.AddWithValue("$chapterWords", chapterTargetWords);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
        return ReadProductionStatus(connection, book);
    }

    public BookProductionStatus SetProductionPaused(string bookId, bool paused)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureProductionSchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE book_production SET state=$state,updated_utc=$now WHERE id=1;";
        command.Parameters.AddWithValue("$state", paused ? "paused" : "active");
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Configure the book production target before changing autonomous drafting.");
        return ReadProductionStatus(connection, book);
    }

    public BookProductionStatus ProductionStatus(string bookId)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureProductionSchema(connection);
        return ReadProductionStatus(connection, book);
    }

    public BookChapterPlan PlanNextProductionChapter(string bookId, string title, string summary,
        IReadOnlyList<(string Title, string Purpose)> scenes)
    {
        var production = ProductionStatus(bookId);
        if (production.State != "active" || production.NextAction != "plan-next-chapter")
            throw new InvalidOperationException("Production is not ready to plan a new chapter. Refresh book.production.status and follow its exact nextAction.");
        title = NormalizeProductionChapterTitle(production.NextChapterNumber, title);
        if (string.IsNullOrWhiteSpace(summary)) throw new ArgumentException("A production chapter requires a concise continuity summary.");
        return PlanChapter(bookId, production.NextChapterNumber, title, summary.Trim(), production.SuggestedNextChapterWords,
            scenes.Select(x => (x.Title, x.Purpose, (int?)null)).ToArray());
    }

    private static string NormalizeProductionChapterTitle(int chapterNumber, string title)
    {
        title = title.Trim();
        var normalized = Regex.Replace(title, $@"^(?:chapter\s+)?{chapterNumber}\s*[.::\-\u2013\u2014]\s*", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)).Trim();
        normalized = Regex.Replace(normalized, $@"\s*[::\-\u2013\u2014]\s*chapter\s+{chapterNumber}$", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)).Trim();
        return string.IsNullOrWhiteSpace(normalized) ? title : normalized;
    }

    private static string CompactInline(string value) => Regex.Replace(value, @"\s+", " ",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)).Trim();

    private static string ClipUtf8Inline(string value, int maximumUtf8Bytes)
    {
        value = CompactInline(value);
        if (Encoding.UTF8.GetByteCount(value) <= maximumUtf8Bytes) return value;
        const string suffix = "…";
        var clipped = BoundUtf8(value, Math.Max(1, maximumUtf8Bytes - Encoding.UTF8.GetByteCount(suffix)));
        var boundary = clipped.LastIndexOf(' ');
        if (boundary > clipped.Length / 2) clipped = clipped[..boundary];
        return clipped.TrimEnd() + suffix;
    }

    private static string BoundUtf8Tail(string value, int maximumUtf8Bytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maximumUtf8Bytes) return value;
        var low = 0; var high = value.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Encoding.UTF8.GetByteCount(value.AsSpan(middle)) <= maximumUtf8Bytes) high = middle;
            else low = middle + 1;
        }
        return value[low..];
    }

    public BookProductionOutline ProductionOutline(string bookId, int startChapter = 1, int chapterCount = 6,
        int maximumUtf8Bytes = 7 * 1024)
    {
        if (startChapter < 1) throw new ArgumentOutOfRangeException(nameof(startChapter));
        chapterCount = Math.Clamp(chapterCount, 1, 8);
        maximumUtf8Bytes = Math.Clamp(maximumUtf8Bytes, 2048, 7 * 1024);
        var book = Get(bookId); using var connection = Open(book.DatabasePath); EnsureProductionSchema(connection);
        using var chapters = connection.CreateCommand();
        chapters.CommandText = "SELECT c.id,c.number,c.title,COALESCE(c.summary,''),w.target_words,w.status FROM chapters c JOIN chapter_workflows w ON w.chapter_id=c.id ORDER BY c.number;";
        using var rows = chapters.ExecuteReader();
        var planned = new List<(long Id, int Number, string Title, string Summary, int TargetWords, string Status)>();
        while (rows.Read()) planned.Add((rows.GetInt64(0), rows.GetInt32(1), rows.GetString(2), rows.GetString(3), rows.GetInt32(4), rows.GetString(5)));
        rows.Close();
        var selected = planned.Where(x => x.Number >= startChapter).Take(chapterCount).ToArray();
        var builder = new StringBuilder(); var truncated = false;
        var perChapterBudget = selected.Length == 0 ? maximumUtf8Bytes : Math.Max(512, maximumUtf8Bytes / selected.Length);
        foreach (var chapter in selected)
        {
            var block = new StringBuilder();
            block.Append("Chapter ").Append(chapter.Number).Append(" [chapterId:").Append(chapter.Id).Append("]: ").Append(chapter.Title)
                .Append(" [").Append(chapter.Status).Append(", target ").Append(chapter.TargetWords).AppendLine(" words]");
            if (!string.IsNullOrWhiteSpace(chapter.Summary))
                block.Append("Summary: ").AppendLine(ClipUtf8Inline(chapter.Summary, Math.Max(160, perChapterBudget / 4)));
            using var scenes = connection.CreateCommand();
            scenes.CommandText = "SELECT sequence,title,purpose FROM chapter_scenes WHERE chapter_id=$chapter ORDER BY sequence;";
            scenes.Parameters.AddWithValue("$chapter", chapter.Id); using var sceneRows = scenes.ExecuteReader();
            var sceneData = new List<(int Sequence, string Title, string Purpose)>();
            while (sceneRows.Read()) sceneData.Add((sceneRows.GetInt32(0), sceneRows.GetString(1), sceneRows.GetString(2)));
            sceneRows.Close();
            var sceneBudget = Math.Max(96, (perChapterBudget - 320) / Math.Max(1, sceneData.Count));
            foreach (var scene in sceneData)
                block.Append("  ").Append(scene.Sequence).Append(". ").Append(scene.Title).Append(": ")
                    .AppendLine(ClipUtf8Inline(scene.Purpose, sceneBudget));
            block.AppendLine();
            var bounded = BoundUtf8(block.ToString(), Math.Min(perChapterBudget, maximumUtf8Bytes - Encoding.UTF8.GetByteCount(builder.ToString())));
            builder.AppendLine(bounded.TrimEnd());
            if (bounded.Length != block.Length) truncated = true;
        }
        var content = builder.ToString().Trim();
        int? nextChapter = selected.Length == 0 ? null : planned.FirstOrDefault(x => x.Number > selected[^1].Number).Number;
        return new(bookId, planned.Count, startChapter, selected.Length, nextChapter == 0 ? null : nextChapter,
            planned.Count(x => x.Status == "complete"), content, Encoding.UTF8.GetByteCount(content), truncated);
    }

    public BookChapterPlan RevisePlannedProductionChapter(string bookId, long chapterId, string title, string summary,
        IReadOnlyList<(string Title, string Purpose)> scenes)
    {
        if (scenes.Count is < 3 or > 5) throw new ArgumentException("A production chapter revision requires three to five scenes.");
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureProductionSchema(connection);
            var plan = ReadChapterPlan(connection, chapterId);
            if (plan.WrittenWords != 0 || plan.PassageIds.Count != 0 || plan.Status != "planned")
                throw new InvalidOperationException("Only an unwritten planned chapter can be revised through the outline workflow.");
            title = NormalizeProductionChapterTitle(plan.Number, NormalizeText(title, 160, "chapter title"));
            summary = NormalizeText(summary, 8_000, "chapter summary", preserveLines: true);
            var normalized = scenes.Select(x => (NormalizeText(x.Title, 160, "scene title"),
                NormalizeText(x.Purpose, 2_000, "scene purpose", preserveLines: true))).ToArray();
            if (normalized.Select(x => x.Item1).Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
                throw new ArgumentException("Scene titles must be distinct within a chapter.");
            var allocations = AllocateTargets(plan.TargetWords, new int?[normalized.Length]);
            using var transaction = connection.BeginTransaction();
            using (var chapter = connection.CreateCommand())
            {
                chapter.Transaction = transaction;
                chapter.CommandText = "UPDATE chapters SET title=$title,summary=$summary,revision=revision+1 WHERE id=$id;";
                chapter.Parameters.AddWithValue("$title", title); chapter.Parameters.AddWithValue("$summary", summary);
                chapter.Parameters.AddWithValue("$id", chapterId); chapter.ExecuteNonQuery();
            }
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction; delete.CommandText = "DELETE FROM chapter_scenes WHERE chapter_id=$chapter;";
                delete.Parameters.AddWithValue("$chapter", chapterId); delete.ExecuteNonQuery();
            }
            for (var index = 0; index < normalized.Length; index++)
            {
                using var scene = connection.CreateCommand(); scene.Transaction = transaction;
                scene.CommandText = "INSERT INTO chapter_scenes(chapter_id,sequence,title,purpose,target_words,status) VALUES($chapter,$sequence,$title,$purpose,$target,'planned');";
                scene.Parameters.AddWithValue("$chapter", chapterId); scene.Parameters.AddWithValue("$sequence", index + 1);
                scene.Parameters.AddWithValue("$title", normalized[index].Item1); scene.Parameters.AddWithValue("$purpose", normalized[index].Item2);
                scene.Parameters.AddWithValue("$target", allocations[index]); scene.ExecuteNonQuery();
            }
            using (var workflow = connection.CreateCommand())
            {
                workflow.Transaction = transaction;
                workflow.CommandText = "UPDATE chapter_workflows SET revision=revision+1,updated_utc=$now WHERE chapter_id=$chapter;";
                workflow.Parameters.AddWithValue("$chapter", chapterId); workflow.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                workflow.ExecuteNonQuery();
            }
            transaction.Commit();
            return ReadChapterPlan(connection, chapterId);
        }
    }

    public BookChapterPlan RetargetCurrentProductionChapter(string bookId)
    {
        var production = ProductionStatus(bookId);
        if (production.State != "active" || production.NextAction != "draft-current-chapter" || production.CurrentChapterId is not { } chapterId)
            throw new InvalidOperationException("Only the current incomplete production chapter can be retargeted.");
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureProductionSchema(connection);
            var plan = ReadChapterPlan(connection, chapterId);
            var lastWritten = -1;
            for (var index = 0; index < plan.Scenes.Count; index++)
                if (plan.Scenes[index].WrittenWords > 0) lastWritten = index;
            var allocationStart = Math.Max(0, lastWritten);
            var preservedWords = plan.Scenes.Take(allocationStart).Sum(x => x.WrittenWords);
            var remainingTarget = Math.Max(plan.Scenes.Count - allocationStart, production.ChapterTargetWords - preservedWords);
            var allocations = AllocateTargets(remainingTarget, new int?[plan.Scenes.Count - allocationStart]);
            var effectiveTarget = 0;
            for (var index = 0; index < plan.Scenes.Count; index++)
            {
                var scene = plan.Scenes[index];
                var target = index < allocationStart ? scene.WrittenWords : Math.Max(allocations[index - allocationStart], scene.WrittenWords);
                effectiveTarget += target;
                using var update = connection.CreateCommand();
                update.CommandText = "UPDATE chapter_scenes SET target_words=$target WHERE id=$id;";
                update.Parameters.AddWithValue("$target", target); update.Parameters.AddWithValue("$id", scene.Id); update.ExecuteNonQuery();
            }
            using (var workflow = connection.CreateCommand())
            {
                workflow.CommandText = "UPDATE chapter_workflows SET target_words=$target WHERE chapter_id=$chapter;";
                workflow.Parameters.AddWithValue("$target", Math.Max(production.ChapterTargetWords, effectiveTarget));
                workflow.Parameters.AddWithValue("$chapter", chapterId); workflow.ExecuteNonQuery();
            }
            RefreshChapterProgress(connection, chapterId);
            return ReadChapterPlan(connection, chapterId);
        }
    }

    public BookProductionRebalanceReceipt RebalanceUnwrittenProductionChapters(string bookId)
    {
        var production = ProductionStatus(bookId);
        if (production.State != "active")
            throw new InvalidOperationException("Only active book production can rebalance unwritten chapter guidance.");
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":production-rebalance", _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureProductionSchema(connection); EnsureStorySchema(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT c.id,c.number,w.target_words,COUNT(s.id),
                       COALESCE((SELECT COUNT(*) FROM story_beat_assignments x WHERE x.chapter_number=c.number AND x.state IN ('planned','deferred')),0),
                       COALESCE((SELECT MAX(b.intensity) FROM story_beat_assignments x JOIN story_beats b ON b.id=x.beat_id WHERE x.chapter_number=c.number AND x.state IN ('planned','deferred')),0),
                       COALESCE((SELECT SUM(CASE WHEN lower(b.kind) IN ('climax','resolution','finale') THEN 1 ELSE 0 END) FROM story_beat_assignments x JOIN story_beats b ON b.id=x.beat_id WHERE x.chapter_number=c.number AND x.state IN ('planned','deferred')),0)
                FROM chapters c
                JOIN chapter_workflows w ON w.chapter_id=c.id
                JOIN chapter_scenes s ON s.chapter_id=c.id
                WHERE w.status='planned'
                  AND NOT EXISTS(SELECT 1 FROM chapter_passages p WHERE p.chapter_id=c.id AND p.status='active')
                GROUP BY c.id,c.number,w.target_words
                ORDER BY c.number;
                """;
            using var rows = command.ExecuteReader();
            var chapters = new List<(long Id, int Number, int PreviousTarget, int SceneCount, int Beats, int Intensity, int Critical)>();
            while (rows.Read()) chapters.Add((rows.GetInt64(0), rows.GetInt32(1), rows.GetInt32(2), rows.GetInt32(3),
                rows.GetInt32(4), rows.GetInt32(5), rows.GetInt32(6)));
            rows.Close();
            if (chapters.Count == 0)
                throw new InvalidOperationException("There are no unwritten planned chapters to rebalance.");

            const int reliableSceneCadence = 500;
            using var lastChapter = connection.CreateCommand(); lastChapter.CommandText = "SELECT COALESCE(MAX(number),0) FROM chapters;";
            var finalChapterNumber = Convert.ToInt32(lastChapter.ExecuteScalar());
            var minimums = chapters.Select(x =>
            {
                var sceneFloor = checked(x.SceneCount * reliableSceneCadence);
                var narrativeFloor = x.Critical > 0 || x.Number > finalChapterNumber - 3
                    ? (int)Math.Ceiling(production.ChapterTargetWords * 0.75m) : 0;
                return Math.Max(sceneFloor, narrativeFloor);
            }).ToArray();
            var maximums = chapters.Select((chapter, index) => Math.Max(minimums[index],
                (int)Math.Ceiling(production.ChapterTargetWords * (chapter.Critical > 0 || chapter.Beats >= 2 ? 1.25m : 1m)))).ToArray();
            var minimumTotal = minimums.Sum();
            var maximumTotal = maximums.Sum();
            var desiredTotal = Math.Clamp(production.RemainingWords, minimumTotal, maximumTotal);
            var targets = minimums.ToArray();
            var extra = desiredTotal - minimumTotal;
            while (extra > 0)
            {
                var available = Enumerable.Range(0, targets.Length).Where(index => targets[index] < maximums[index]).ToArray();
                if (available.Length == 0) break;
                var weightTotal = available.Sum(index => Math.Max(1, chapters[index].Beats + chapters[index].Intensity / 25 + chapters[index].Critical * 4));
                var changed = false;
                foreach (var index in available)
                {
                    if (extra <= 0) break;
                    var weight = Math.Max(1, chapters[index].Beats + chapters[index].Intensity / 25 + chapters[index].Critical * 4);
                    var share = Math.Max(1, (int)Math.Ceiling(extra * (weight / (decimal)weightTotal)));
                    var added = Math.Min(share, Math.Min(extra, maximums[index] - targets[index]));
                    targets[index] += added; extra -= added; changed |= added > 0;
                }
                if (!changed) break;
            }

            using var transaction = connection.BeginTransaction();
            for (var index = 0; index < chapters.Count; index++)
            {
                var chapter = chapters[index];
                var allocations = AllocateTargets(targets[index], new int?[chapter.SceneCount]);
                using var sceneIds = connection.CreateCommand(); sceneIds.Transaction = transaction;
                sceneIds.CommandText = "SELECT id FROM chapter_scenes WHERE chapter_id=$chapter ORDER BY sequence;";
                sceneIds.Parameters.AddWithValue("$chapter", chapter.Id);
                using var sceneRows = sceneIds.ExecuteReader(); var ids = new List<long>();
                while (sceneRows.Read()) ids.Add(sceneRows.GetInt64(0));
                sceneRows.Close();
                for (var sceneIndex = 0; sceneIndex < ids.Count; sceneIndex++)
                {
                    using var scene = connection.CreateCommand(); scene.Transaction = transaction;
                    scene.CommandText = "UPDATE chapter_scenes SET target_words=$target WHERE id=$id;";
                    scene.Parameters.AddWithValue("$target", allocations[sceneIndex]);
                    scene.Parameters.AddWithValue("$id", ids[sceneIndex]); scene.ExecuteNonQuery();
                }
                using var workflow = connection.CreateCommand(); workflow.Transaction = transaction;
                workflow.CommandText = "UPDATE chapter_workflows SET target_words=$target,updated_utc=$now,revision=revision+1 WHERE chapter_id=$chapter;";
                workflow.Parameters.AddWithValue("$target", targets[index]);
                workflow.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                workflow.Parameters.AddWithValue("$chapter", chapter.Id); workflow.ExecuteNonQuery();
            }
            transaction.Commit();
            var adjustments = chapters.Select((chapter, index) => new BookProductionChapterTarget(
                chapter.Id, chapter.Number, chapter.SceneCount, chapter.PreviousTarget, targets[index])).ToArray();
            return new(bookId, production.RemainingWords, chapters.Count,
                chapters.Sum(x => x.PreviousTarget), targets.Sum(), adjustments);
        }
    }

    public BookProductionTrimReceipt TrimUnwrittenProductionTail(string bookId, int firstChapterNumber)
    {
        if (firstChapterNumber < 1) throw new ArgumentOutOfRangeException(nameof(firstChapterNumber));
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":production-trim", _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureProductionSchema(connection);
            using var inspect = connection.CreateCommand();
            inspect.CommandText = """
                SELECT c.id,c.number,w.status,
                       (SELECT COUNT(*) FROM chapter_passages p WHERE p.chapter_id=c.id),
                       (SELECT COUNT(*) FROM chapter_audits a WHERE a.chapter_id=c.id),
                       (SELECT COUNT(*) FROM chapter_reviews r WHERE r.chapter_id=c.id)
                FROM chapters c JOIN chapter_workflows w ON w.chapter_id=c.id
                WHERE c.number >= $first ORDER BY c.number;
                """;
            inspect.Parameters.AddWithValue("$first", firstChapterNumber);
            using var rows = inspect.ExecuteReader();
            var selected = new List<(long Id, int Number, string Status, int Passages, int Audits, int Reviews)>();
            while (rows.Read()) selected.Add((rows.GetInt64(0), rows.GetInt32(1), rows.GetString(2),
                rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5)));
            rows.Close();
            if (selected.Count == 0)
                throw new InvalidOperationException("No planned chapter tail begins at that chapter number.");
            if (selected.Any(x => x.Status != "planned" || x.Passages != 0 || x.Audits != 0 || x.Reviews != 0))
                throw new InvalidOperationException("Only a completely unwritten, unaudited, unreviewed chapter tail can be removed.");
            for (var index = 0; index < selected.Count; index++)
                if (selected[index].Number != firstChapterNumber + index)
                    throw new InvalidOperationException("The selected chapter tail is not contiguous.");

            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM chapters WHERE number >= $first;";
            delete.Parameters.AddWithValue("$first", firstChapterNumber);
            var removed = delete.ExecuteNonQuery();
            var status = ReadProductionStatus(connection, book);
            return new(bookId, firstChapterNumber, removed, status.NextAction);
        }
    }

    public BookChapterReviewContext PrepareChapterReview(string bookId, long chapterId)
    {
        var plan = ChapterStatus(bookId, chapterId);
        if (plan.Status != "complete")
            throw new InvalidOperationException("A chapter can be reviewed only after every planned scene reaches its measured target.");
        if (plan.OpenAuditCount != 0)
            throw new InvalidOperationException("Repair or deliberately decline every open chapter audit before starting a clean review pass.");

        var book = Get(bookId);
        long revision;
        BookChapterExcerpt manuscript;
        using (var connection = Open(book.DatabasePath))
        {
            EnsureProductionSchema(connection);
            using var revisionCommand = connection.CreateCommand();
            revisionCommand.CommandText = "SELECT revision FROM chapter_workflows WHERE chapter_id=$chapter;";
            revisionCommand.Parameters.AddWithValue("$chapter", chapterId);
            revision = Convert.ToInt64(revisionCommand.ExecuteScalar() ??
                throw new InvalidOperationException("Chapter workflow revision is unavailable."));

            var active = ActivePassages(connection, chapterId).ToArray();
            if (active.Length == 0)
                throw new InvalidOperationException("The completed chapter has no active manuscript passages to review.");
            var batches = BuildChapterReviewBatches(active);
            var startIndex = ReviewProgressIndex(connection, chapterId, revision, active.Length);
            var batchIndex = batches.FindIndex(x => x.StartIndex == startIndex);
            if (batchIndex < 0)
                throw new InvalidOperationException("The saved chapter review position is invalid. Restart the bounded review for this chapter.");
            var batch = batches[batchIndex];
            manuscript = BuildChapterReviewExcerpt(chapterId, revision, plan.DatabasePath, active, batch);

            var openAudits = ListChapterAudits(bookId, chapterId, "open", 100)
                .Where(x => x.Actionability == "repair-required").ToArray();
            if (openAudits.Length != 0)
                throw new InvalidOperationException("Chapter audits changed while review was being prepared. Repair them before retrying review.");
            var priorAuditDecisions = ListChapterAudits(bookId, chapterId, "resolved", 100).TakeLast(20).ToArray();
            var priorEnding = plan.Number > 1 ? ReadAdjacentChapterEnding(connection, plan.Number - 1, 2 * 1024) : "";
            var nextPlan = ReadAdjacentChapterPlan(connection, plan.Number + 1, 2 * 1024);
            var storyContinuity = StoryArchitectureContext(connection, 4 * 1024, plan.Number, ReadPlannedChapterGoal(connection));
            var audience = ReadAudience(connection, bookId);
            var readability = AnalyzeReadability(connection, bookId, chapterId).Overall;
            return new(plan, revision, manuscript, AnalyzeChapterSimilarity(bookId, chapterId), openAudits,
                priorAuditDecisions, priorEnding, nextPlan, storyContinuity, audience, readability,
                active.Select(x => x.Id).ToArray(), batch.StartIndex, batch.NextIndex,
                batchIndex + 1, batches.Count, batchIndex == batches.Count - 1);
        }
    }

    private static string ReadAdjacentChapterEnding(SqliteConnection connection, int chapterNumber, int maximumUtf8Bytes)
    {
        using var chapter = connection.CreateCommand();
        chapter.CommandText = "SELECT id FROM chapters WHERE number=$number;";
        chapter.Parameters.AddWithValue("$number", chapterNumber);
        var value = chapter.ExecuteScalar();
        return value is null or DBNull ? "" : ReadChapterEnding(connection, Convert.ToInt64(value), maximumUtf8Bytes);
    }

    public void AdvanceChapterReview(string bookId, long chapterId, long expectedRevision,
        IReadOnlyList<long> expectedPassageIds, int expectedStartIndex, int nextPassageIndex)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureProductionSchema(connection);
        var active = ValidateChapterReviewSnapshot(connection, chapterId, expectedRevision, expectedPassageIds);
        var batches = BuildChapterReviewBatches(active);
        var currentIndex = ReviewProgressIndex(connection, chapterId, expectedRevision, active.Length);
        var batch = batches.SingleOrDefault(x => x.StartIndex == currentIndex)
            ?? throw new InvalidOperationException("The saved chapter review position is invalid. Restart the bounded review for this chapter.");
        if (expectedStartIndex != currentIndex || nextPassageIndex != batch.NextIndex || nextPassageIndex > active.Length)
            throw new InvalidOperationException("The chapter review batch changed before its assessment was adopted. Refresh the bounded review and retry.");
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO chapter_review_progress(chapter_id,workflow_revision,next_passage_index,updated_utc)
            VALUES($chapter,$revision,$next,$now)
            ON CONFLICT(chapter_id) DO UPDATE SET workflow_revision=$revision,next_passage_index=$next,updated_utc=$now;
            """;
        command.Parameters.AddWithValue("$chapter", chapterId);
        command.Parameters.AddWithValue("$revision", expectedRevision);
        command.Parameters.AddWithValue("$next", nextPassageIndex);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static List<BookChapterReviewBatch> BuildChapterReviewBatches(IReadOnlyList<PassageRow> active)
    {
        const int maximumBatchBytes = 18 * 1024;
        const int boundaryTailBytes = 2 * 1024;
        var batches = new List<BookChapterReviewBatch>();
        var start = 0;
        while (start < active.Count)
        {
            var bytes = start == 0 ? 0 : Math.Min(boundaryTailBytes, Encoding.UTF8.GetByteCount(active[start - 1].Content)) + 96;
            var next = start;
            while (next < active.Count)
            {
                var passage = active[next];
                var labeledBytes = Encoding.UTF8.GetByteCount($"\n[passage:{passage.Id}; scene:{passage.SceneId}]\n{passage.Content}\n");
                if (next > start && bytes + labeledBytes > maximumBatchBytes) break;
                if (next == start && bytes + labeledBytes > maximumBatchBytes)
                    throw new InvalidOperationException($"Passage {passage.Id} does not fit one bounded chapter review batch. Revise that passage into a smaller unit before retrying review.");
                bytes += labeledBytes;
                next++;
            }
            batches.Add(new(start, next));
            start = next;
        }
        return batches;
    }

    private static BookChapterExcerpt BuildChapterReviewExcerpt(long chapterId, long chapterRevision, string databasePath,
        IReadOnlyList<PassageRow> active, BookChapterReviewBatch batch)
    {
        var content = new StringBuilder();
        var selected = new List<long>();
        if (batch.StartIndex > 0)
        {
            var previous = active[batch.StartIndex - 1];
            content.Append("[passage:").Append(previous.Id).Append("; scene:").Append(previous.SceneId)
                .AppendLine("; boundary-tail]")
                .AppendLine(BoundUtf8Tail(previous.Content, 2 * 1024))
                .AppendLine();
            selected.Add(previous.Id);
        }
        for (var index = batch.StartIndex; index < batch.NextIndex; index++)
        {
            var passage = active[index];
            content.Append("[passage:").Append(passage.Id).Append("; scene:").Append(passage.SceneId).AppendLine("]")
                .AppendLine(passage.Content)
                .AppendLine();
            selected.Add(passage.Id);
        }
        var text = content.ToString().Trim();
        return new(chapterId, chapterRevision, databasePath, text, Encoding.UTF8.GetByteCount(text), selected, [], false);
    }

    private static int ReviewProgressIndex(SqliteConnection connection, long chapterId, long revision, int passageCount)
    {
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT workflow_revision,next_passage_index FROM chapter_review_progress WHERE chapter_id=$chapter;";
        query.Parameters.AddWithValue("$chapter", chapterId);
        using var row = query.ExecuteReader();
        if (!row.Read()) return 0;
        var savedRevision = row.GetInt64(0);
        var nextIndex = row.GetInt32(1);
        row.Close();
        if (savedRevision == revision && nextIndex >= 0 && nextIndex <= passageCount) return nextIndex;
        using var clear = connection.CreateCommand();
        clear.CommandText = "DELETE FROM chapter_review_progress WHERE chapter_id=$chapter;";
        clear.Parameters.AddWithValue("$chapter", chapterId);
        clear.ExecuteNonQuery();
        return 0;
    }

    private static PassageRow[] ValidateChapterReviewSnapshot(SqliteConnection connection, long chapterId,
        long expectedRevision, IReadOnlyList<long> expectedPassageIds)
    {
        if (expectedPassageIds.Count == 0 || expectedPassageIds.Distinct().Count() != expectedPassageIds.Count)
            throw new ArgumentException("A review snapshot requires the exact distinct active passage IDs.");
        using var revisionCommand = connection.CreateCommand();
        revisionCommand.CommandText = "SELECT revision FROM chapter_workflows WHERE chapter_id=$chapter;";
        revisionCommand.Parameters.AddWithValue("$chapter", chapterId);
        var revision = Convert.ToInt64(revisionCommand.ExecuteScalar() ??
            throw new InvalidOperationException("Chapter workflow revision is unavailable."));
        var active = ActivePassages(connection, chapterId).ToArray();
        if (revision != expectedRevision || !active.Select(x => x.Id).SequenceEqual(expectedPassageIds))
            throw new InvalidOperationException("The chapter changed after review was prepared. Discard this assessment and start a new bounded review.");
        return active;
    }

    private sealed record BookChapterReviewBatch(int StartIndex, int NextIndex);

    public BookChapterPlan ValidateChapterReviewSnapshot(string bookId, long chapterId, long expectedRevision,
        IReadOnlyList<long> expectedPassageIds)
    {
        if (expectedPassageIds.Count == 0 || expectedPassageIds.Distinct().Count() != expectedPassageIds.Count)
            throw new ArgumentException("A review snapshot requires the exact distinct active passage IDs.");
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureProductionSchema(connection);
        var plan = ReadChapterPlan(connection, chapterId);
        _ = ValidateChapterReviewSnapshot(connection, chapterId, expectedRevision, expectedPassageIds);
        return plan;
    }

    public BookChapterReviewReceipt CompleteChapterReview(string bookId, long chapterId, string note,
        long? expectedRevision = null, IReadOnlyList<long>? expectedPassageIds = null)
    {
        note = NormalizeText(note, 2_000, "chapter review note", preserveLines: true);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureProductionSchema(connection);
        var plan = ReadChapterPlan(connection, chapterId);
        if (plan.Status != "complete")
            throw new InvalidOperationException("A chapter review can be completed only after every planned scene reaches its measured target.");
        if (plan.OpenAuditCount != 0)
            throw new InvalidOperationException("Resolve or deliberately decline every open chapter audit before completing review.");
        using var revision = connection.CreateCommand();
        revision.CommandText = "SELECT revision FROM chapter_workflows WHERE chapter_id=$chapter;";
        revision.Parameters.AddWithValue("$chapter", chapterId);
        var chapterRevision = Convert.ToInt64(revision.ExecuteScalar() ??
            throw new InvalidOperationException("Chapter workflow revision is unavailable."));
        if (expectedRevision is { } requiredRevision && chapterRevision != requiredRevision)
            throw new InvalidOperationException("The chapter changed after review was prepared. Discard this assessment and start a new bounded review.");
        if (expectedPassageIds is not null)
        {
            var activePassageIds = ActivePassages(connection, chapterId).Select(x => x.Id).ToArray();
            if (!activePassageIds.SequenceEqual(expectedPassageIds))
                throw new InvalidOperationException("The chapter passage set changed after review was prepared. Discard this assessment and start a new bounded review.");
        }
        var reviewedAt = DateTimeOffset.UtcNow;
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO chapter_reviews(chapter_id,workflow_revision,note,reviewed_utc)
            VALUES($chapter,$revision,$note,$now)
            ON CONFLICT(chapter_id) DO UPDATE SET workflow_revision=$revision,note=$note,reviewed_utc=$now;
            """;
        command.Parameters.AddWithValue("$chapter", chapterId);
        command.Parameters.AddWithValue("$revision", chapterRevision);
        command.Parameters.AddWithValue("$note", note);
        command.Parameters.AddWithValue("$now", reviewedAt.ToString("O"));
        command.ExecuteNonQuery();
        using var clear = connection.CreateCommand();
        clear.CommandText = "DELETE FROM chapter_review_progress WHERE chapter_id=$chapter;";
        clear.Parameters.AddWithValue("$chapter", chapterId);
        clear.ExecuteNonQuery();
        CompleteActiveChapterRebuild(connection, chapterId);
        return new(chapterId, chapterRevision, "reviewed", note, reviewedAt);
    }

    public BookChapterReviewReceipt? CompleteResolvedReviewIfReady(string bookId, long chapterId, string note)
    {
        var book = Get(bookId);
        long revision;
        long savedRevision;
        int nextPassageIndex;
        long[] passageIds;
        using (var connection = Open(book.DatabasePath))
        {
            EnsureProductionSchema(connection);
            var plan = ReadChapterPlan(connection, chapterId);
            if (plan.Status != "complete" || plan.OpenAuditCount != 0) return null;
            using var progress = connection.CreateCommand();
            progress.CommandText = "SELECT workflow_revision,next_passage_index FROM chapter_review_progress WHERE chapter_id=$chapter;";
            progress.Parameters.AddWithValue("$chapter", chapterId);
            using var progressRow = progress.ExecuteReader();
            if (!progressRow.Read()) return null;
            savedRevision = progressRow.GetInt64(0);
            nextPassageIndex = progressRow.GetInt32(1);
            progressRow.Close();
            using var revisionCommand = connection.CreateCommand();
            revisionCommand.CommandText = "SELECT revision FROM chapter_workflows WHERE chapter_id=$chapter;";
            revisionCommand.Parameters.AddWithValue("$chapter", chapterId);
            revision = Convert.ToInt64(revisionCommand.ExecuteScalar() ??
                throw new InvalidOperationException("Chapter workflow revision is unavailable."));
            passageIds = ActivePassages(connection, chapterId).Select(x => x.Id).ToArray();
            if (savedRevision != revision)
            {
                using var clear = connection.CreateCommand();
                clear.CommandText = "DELETE FROM chapter_review_progress WHERE chapter_id=$chapter;";
                clear.Parameters.AddWithValue("$chapter", chapterId);
                clear.ExecuteNonQuery();
                return null;
            }
            if (nextPassageIndex != passageIds.Length) return null;
        }
        return CompleteChapterReview(bookId, chapterId, note, revision, passageIds);
    }

    private static void EnsureProductionSchema(SqliteConnection connection)
    {
        EnsureChapterSchema(connection);
        EnsureStorySchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS book_production(
                id INTEGER PRIMARY KEY CHECK(id=1),
                target_words INTEGER NOT NULL,
                target_pages INTEGER NOT NULL,
                words_per_page INTEGER NOT NULL,
                chapter_target_words INTEGER NOT NULL,
                state TEXT NOT NULL DEFAULT 'active',
                created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS chapter_reviews(
                chapter_id INTEGER PRIMARY KEY REFERENCES chapters(id) ON DELETE CASCADE,
                workflow_revision INTEGER NOT NULL,
                note TEXT NOT NULL,
                reviewed_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS chapter_review_progress(
                chapter_id INTEGER PRIMARY KEY REFERENCES chapters(id) ON DELETE CASCADE,
                workflow_revision INTEGER NOT NULL,
                next_passage_index INTEGER NOT NULL,
                updated_utc TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
        EnsureColumn(connection, "chapter_workflows", "revision", "INTEGER NOT NULL DEFAULT 0");
    }

    private BookProductionStatus ReadProductionStatus(SqliteConnection connection, BookSummary book)
    {
        using var settings = connection.CreateCommand();
        settings.CommandText = "SELECT target_words,target_pages,words_per_page,chapter_target_words,state FROM book_production WHERE id=1;";
        using var row = settings.ExecuteReader();
        if (!row.Read())
            throw new InvalidOperationException("This book has no production target. Configure its page and chapter targets first.");
        var targetWords = row.GetInt32(0);
        var targetPages = row.GetInt32(1);
        var wordsPerPage = row.GetInt32(2);
        var chapterTargetWords = row.GetInt32(3);
        var configuredState = row.GetString(4);
        row.Close();
        using var storyPlan = connection.CreateCommand();
        storyPlan.CommandText = "SELECT COUNT(*) FROM story_plan WHERE id=1;";
        var storyPlanned = Convert.ToInt32(storyPlan.ExecuteScalar()) == 1;

        using var chapters = connection.CreateCommand();
        chapters.CommandText = """
            SELECT c.id,c.number,w.status,w.revision,
                   w.target_words,
                   COALESCE((SELECT SUM(p.word_count) FROM chapter_passages p WHERE p.chapter_id=c.id AND p.status='active'),0),
                    COALESCE((SELECT COUNT(*) FROM chapter_audits a WHERE a.chapter_id=c.id AND a.state='open'
                        AND a.actionability='repair-required'),0),
                   (SELECT r.workflow_revision FROM chapter_reviews r WHERE r.chapter_id=c.id)
            FROM chapters c JOIN chapter_workflows w ON w.chapter_id=c.id
            ORDER BY c.number;
            """;
        using var rows = chapters.ExecuteReader();
        var progress = new List<ProductionChapter>();
        while (rows.Read())
            progress.Add(new(rows.GetInt64(0), rows.GetInt32(1), rows.GetString(2), rows.GetInt64(3),
                rows.GetInt32(4), Convert.ToInt32(rows.GetInt64(5)), Convert.ToInt32(rows.GetInt64(6)),
                rows.IsDBNull(7) ? null : rows.GetInt64(7)));
        rows.Close();

        for (var index = 0; index < progress.Count; index++)
            if (progress[index].Number != index + 1)
                throw new InvalidOperationException($"The chapter sequence is invalid at position {index + 1}. Production cannot skip chapter numbers because each chapter depends on reviewed prior work.");

        var writtenWords = progress.Sum(x => x.WrittenWords);
        // Completed prose is authoritative. Targets remain guidance only for work that has not finished;
        // otherwise an oversize completed chapter followed by smaller rebalanced ending chapters can be
        // misread as missing outline coverage and cause needless chapters to be planned.
        var unfinishedTargetWords = progress.Where(x => x.Status != "complete").Sum(x => x.TargetWords);
        var projectedWords = checked(writtenWords + unfinishedTargetWords);
        var plannedChapterGoal = Math.Max(1, progress.Count +
            (int)Math.Ceiling(Math.Max(0, targetWords - projectedWords) / (decimal)chapterTargetWords));
        var completeChapters = progress.Count(x => x.Status == "complete");
        var reviewedChapters = progress.Count(x => x.Status == "complete" && x.OpenAudits == 0 && x.ReviewedRevision == x.Revision);
        var openAuditChapter = progress.FirstOrDefault(x => x.OpenAudits > 0);
        var draftingChapter = progress.FirstOrDefault(x => x.Status != "complete");
        var reviewChapter = progress.FirstOrDefault(x => x.Status == "complete" &&
            (x.OpenAudits > 0 || x.ReviewedRevision != x.Revision));
        var remainingWords = Math.Max(0, targetWords - writtenWords);
        var nextChapterNumber = progress.Count == 0 ? 1 : progress.Max(x => x.Number) + 1;
        var suggestedChapterWords = Math.Max(500, Math.Min(chapterTargetWords, Math.Max(0, targetWords - projectedWords)));

        long? currentChapterId;
        string nextAction;
        string detail;
        string state;
        if (configuredState == "paused")
        {
            currentChapterId = openAuditChapter?.Id ?? draftingChapter?.Id ?? reviewChapter?.Id;
            nextAction = "paused";
            detail = "Autonomous book work is paused. Existing prose and review state remain durable.";
            state = "paused";
        }
        else if (openAuditChapter is not null)
        {
            currentChapterId = openAuditChapter.Id;
            nextAction = "repair-current-chapter";
            detail = $"Chapter {openAuditChapter.Number} has {openAuditChapter.OpenAudits:N0} open audit finding(s).";
            state = "active";
        }
        else if (reviewChapter is not null)
        {
            currentChapterId = reviewChapter.Id;
            nextAction = "review-current-chapter";
            detail = $"Chapter {reviewChapter.Number} needs a current bounded audit before production continues.";
            state = "active";
        }
        else if (!storyPlanned)
        {
            currentChapterId = null;
            nextAction = "design-story";
            detail = "Define this book's premise, tone, themes, intended ending, flexible story arcs, high and low points, challenges, reversals, and background threads before completing its chapter outline.";
            state = "active";
        }
        else if (progress.Count < plannedChapterGoal)
        {
            currentChapterId = null;
            nextAction = "plan-next-chapter";
            detail = $"Continue the book outline with chapter {nextChapterNumber} of approximately {plannedChapterGoal}. The service returns the existing chapter plan chain and accepted Book Bible context.";
            state = "active";
        }
        else if (draftingChapter is not null)
        {
            currentChapterId = draftingChapter.Id;
            nextAction = "draft-current-chapter";
            detail = $"Draft planned chapter {draftingChapter.Number}. Earlier chapters must remain complete and currently reviewed before prose advances.";
            state = "active";
        }
        else if (writtenWords >= targetWords)
        {
            currentChapterId = null;
            nextAction = "export-completed-manuscript";
            detail = "The measured manuscript target is reached and every completed chapter has a current review receipt.";
            state = "complete";
        }
        else
        {
            currentChapterId = null;
            nextAction = "plan-next-chapter";
            detail = $"Extend the chapter outline with chapter {nextChapterNumber} using accepted Book Bible canon and the existing plan chain.";
            state = "active";
        }

        var planningContext = nextAction is "design-story" or "plan-next-chapter"
            ? BuildProductionPlanningContext(connection, book, progress, nextChapterNumber, plannedChapterGoal)
            : null;
        return new(book.Id, book.Title, state, targetWords, targetPages, wordsPerPage, chapterTargetWords,
            writtenWords, writtenWords == 0 ? 0 : (int)Math.Ceiling(writtenWords / (decimal)wordsPerPage),
            remainingWords, progress.Count, plannedChapterGoal, completeChapters, reviewedChapters, currentChapterId,
            nextChapterNumber, suggestedChapterWords, nextAction, detail, planningContext);
    }

    private BookProductionPlanningContext BuildProductionPlanningContext(SqliteConnection connection, BookSummary book,
        IReadOnlyList<ProductionChapter> progress, int nextChapterNumber, int plannedChapterGoal)
    {
        using var chapters = connection.CreateCommand();
        chapters.CommandText = """
            SELECT c.id,c.number,c.title,COALESCE(c.summary,''),
                   COALESCE((SELECT GROUP_CONCAT(s.title||': '||s.purpose, ' | ')
                             FROM chapter_scenes s WHERE s.chapter_id=c.id ORDER BY s.sequence),'')
            FROM chapters c
            ORDER BY c.number;
            """;
        using var rows = chapters.ExecuteReader();
        var planned = new List<(long Id, int Number, string Title, string Summary, string Scenes)>();
        while (rows.Read())
            planned.Add((rows.GetInt64(0), rows.GetInt32(1), rows.GetString(2), rows.GetString(3), rows.GetString(4)));
        rows.Close();

        var continuity = new StringBuilder();
        const int completeMapBudget = 2800;
        var summaryBudget = planned.Count == 0 ? 160 : Math.Clamp(1800 / planned.Count, 48, 160);
        foreach (var chapter in planned)
        {
            var compactSummary = string.IsNullOrWhiteSpace(chapter.Summary) ? "" :
                " — " + ClipUtf8Inline(chapter.Summary, summaryBudget);
            var line = $"Chapter {chapter.Number}: {chapter.Title}{compactSummary}\n";
            var bounded = BoundUtf8(line, completeMapBudget - Encoding.UTF8.GetByteCount(continuity.ToString()));
            if (bounded.Length == 0) break;
            continuity.Append(bounded);
            if (bounded.Length != line.Length) break;
        }
        if (planned.Count > 0)
        {
            continuity.AppendLine("Recent detailed chapter waypoints:");
            foreach (var chapter in planned.TakeLast(2))
            {
                var line = $"Chapter {chapter.Number}: {chapter.Title} | {chapter.Scenes}\n";
                var bounded = BoundUtf8(line, 3600 - Encoding.UTF8.GetByteCount(continuity.ToString()));
                if (bounded.Length == 0) break;
                continuity.Append(bounded);
                if (bounded.Length != line.Length) break;
            }
        }

        var prior = planned.LastOrDefault();
        var ending = "";
        if (prior.Id > 0)
        {
            var passage = ActivePassages(connection, prior.Id).LastOrDefault();
            if (passage is not null)
                ending = $"[passage:{passage.Id} tail]\n" + BoundUtf8Tail(passage.Content, 720);
        }

        var focus = prior.Id > 0
            ? $"Continue the planned book after chapter {prior.Number}, {prior.Title}. {prior.Summary} {prior.Scenes} {BoundUtf8(ending, 1200)}"
            : "Establish the opening chapter from accepted characters, setting, plot threads, and world facts.";
        var architecture = StoryArchitectureContext(connection, 4800, nextChapterNumber, plannedChapterGoal);
        var bible = AssembleContext(book.Id, focus, "situation", [], 1600).Content;
        var chain = continuity.ToString().Trim();
        var bytes = Encoding.UTF8.GetByteCount(chain) + Encoding.UTF8.GetByteCount(ending) +
            Encoding.UTF8.GetByteCount(architecture) + Encoding.UTF8.GetByteCount(bible);
        return new(prior.Id > 0 ? prior.Id : null, prior.Id > 0 ? prior.Number : null,
            prior.Id > 0 ? prior.Title : null, chain, ending, architecture, bible, bytes);
    }

    private sealed record ProductionChapter(long Id, int Number, string Status, long Revision,
        int TargetWords, int WrittenWords, int OpenAudits, long? ReviewedRevision);
}
