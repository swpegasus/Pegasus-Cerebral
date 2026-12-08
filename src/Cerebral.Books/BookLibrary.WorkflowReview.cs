using System.Globalization;
using System.Text;
using System.Text.Json;
using Cerebral.Core;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed partial class BookLibrary
{
    public const int MaximumWorkflowReviewPreparationBytes = 96 * 1024;
    private const int MaximumWorkflowReviewPassages = 256;
    private const int MaximumWorkflowReviewManuscriptBytes = 1024 * 1024;
    private const int MaximumWorkflowReviewAudits = 128;

    /// <summary>Resume a saved review without mutation; changed manuscript or canon requires a new complete pass.</summary>
    public BookWorkflowReviewStatus GetWorkflowReviewStatus(string bookId, long chapterId, long expectedRevision,
        BookWorkflowContextBinding context)
    {
        ValidateWorkflowReviewLimits(chapterId, expectedRevision, 0, 12 * 1024);
        ArgumentNullException.ThrowIfNull(context);
        if (context.BookId != bookId || context.ChapterId != chapterId)
            throw new ArgumentException("The review context belongs to a different book or chapter.");
        using var connection = Open(Get(bookId).DatabasePath, readOnly: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var snapshot = ReadWorkflowReviewSnapshot(connection, transaction, chapterId, expectedRevision);
        ValidateWorkflowContext(connection, transaction, context);
        var position = ReadWorkflowReviewPosition(connection, transaction, chapterId, expectedRevision,
            ReviewJson(context), snapshot.Passages.Length);
        transaction.Commit();
        return new(bookId, chapterId, expectedRevision, position.NextPassageIndex, position.State);
    }

    public BookWorkflowReviewPreparation PrepareWorkflowReview(string bookId, long chapterId, long expectedRevision,
        int batchStartIndex = 0, int maximumBatchUtf8Bytes = 12 * 1024,
        IReadOnlyList<string>? recordIds = null, int maximumContextUtf8Bytes = 24 * 1024)
    {
        ValidateWorkflowReviewLimits(chapterId, expectedRevision, batchStartIndex, maximumBatchUtf8Bytes);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureWorkflowReviewSchema(connection);
        using var transaction = connection.BeginTransaction(deferred: true);
        var snapshot = ReadWorkflowReviewSnapshot(connection, transaction, chapterId, expectedRevision);
        var context = ReadWorkflowContext(connection, transaction, bookId, chapterId, recordIds ?? [], maximumContextUtf8Bytes);
        var contextJson = ReviewJson(context);
        var next = ReadWorkflowReviewPosition(connection, transaction, chapterId, expectedRevision, contextJson,
            snapshot.Passages.Length).NextPassageIndex;
        if (next != batchStartIndex)
            throw new InvalidOperationException($"Review is at passage index {next}; use that exact saved cursor for this chapter revision.");
        var batches = WorkflowReviewBatches(snapshot.Passages, maximumBatchUtf8Bytes);
        var batchNumber = batches.FindIndex(x => x.StartIndex == batchStartIndex);
        if (batchNumber < 0) throw new InvalidOperationException("This exact chapter review is already complete; a manuscript or context change requires a fresh review.");
        var batch = batches[batchNumber];
        var passages = snapshot.Passages[batch.StartIndex..batch.NextIndex].Select(WorkflowReviewPassage).ToArray();
        var boundary = batch.StartIndex == 0 ? null : WorkflowReviewPassage(snapshot.Passages[batch.StartIndex - 1]);
        var audience = ReadAudience(connection, bookId, transaction);
        var audits = ReadWorkflowReviewAudits(connection, transaction, chapterId);
        var similarity = AnalyzeChapterSimilarity(chapterId, snapshot.Passages);
        var readability = MeasureReadability(string.Join("\n\n", snapshot.Passages.Select(x => x.Content)), audience);
        var preparation = new BookWorkflowReviewPreparation(bookId, snapshot.Plan, expectedRevision,
            snapshot.Passages.Select(x => x.Id).ToArray(), batch.StartIndex, batch.NextIndex, batchNumber + 1, batches.Count,
            maximumBatchUtf8Bytes, context, audience, passages, boundary, audits, similarity, readability, 0);
        var bytes = ReviewBytes(preparation);
        while (preparation.Utf8Bytes != bytes)
        {
            preparation = preparation with { Utf8Bytes = bytes };
            bytes = ReviewBytes(preparation);
        }
        if (preparation.Utf8Bytes > MaximumWorkflowReviewPreparationBytes)
            throw new InvalidOperationException("The complete review preparation exceeds 96 KiB. Select fewer canon records or a smaller passage batch; required text was not clipped.");
        transaction.Commit();
        return preparation;
    }

    public BookWorkflowReviewCommitReceipt CommitWorkflowReview(string bookId, string operationId,
        BookWorkflowReviewAssessment assessment)
    {
        ValidateWorkflowReviewOperationId(operationId);
        var normalized = NormalizeWorkflowReviewAssessment(assessment);
        var requestJson = ReviewJson(new { bookId, assessment = normalized });
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureWorkflowReviewSchema(connection);
        using var transaction = connection.BeginTransaction();
        // A matching old receipt wins even after a later repair changed the manuscript.
        var existing = ReadWorkflowReviewReceipt(connection, transaction, operationId, requestJson);
        if (existing is not null) { transaction.Commit(); return existing; }
        var snapshot = ReadWorkflowReviewSnapshot(connection, transaction, normalized.ChapterId, normalized.ChapterRevision);
        if (!snapshot.Passages.Select(x => x.Id).SequenceEqual(normalized.AllPassageIds))
            throw new InvalidOperationException("The full ordered passage manifest changed. Discard this review assessment and prepare it again.");
        if (normalized.Context.BookId != bookId || normalized.Context.ChapterId != normalized.ChapterId)
            throw new ArgumentException("The review context belongs to a different book or chapter.");
        ValidateWorkflowContext(connection, transaction, normalized.Context);
        var contextJson = ReviewJson(normalized.Context);
        var cursor = ReadWorkflowReviewPosition(connection, transaction, normalized.ChapterId, normalized.ChapterRevision,
            contextJson, snapshot.Passages.Length).NextPassageIndex;
        var batches = WorkflowReviewBatches(snapshot.Passages, normalized.MaximumBatchUtf8Bytes);
        var batch = batches.SingleOrDefault(x => x.StartIndex == cursor);
        if (batch is null || normalized.BatchStartIndex != cursor || normalized.NextPassageIndex != batch.NextIndex)
            throw new InvalidOperationException("The review batch changed or was already committed. Refresh its exact saved cursor.");
        var audits = ReadWorkflowReviewAudits(connection, transaction, normalized.ChapterId);
        if (!audits.Select(x => x.Audit.Id).SequenceEqual(normalized.OpenAuditIds))
            throw new InvalidOperationException("Open audit decisions changed while this assessment was generated. Prepare a fresh assessment.");
        var visiblePassages = snapshot.Passages[batch.StartIndex..batch.NextIndex].Select(x => x.Id).ToHashSet();
        if (batch.StartIndex > 0) visiblePassages.Add(snapshot.Passages[batch.StartIndex - 1].Id);
        foreach (var finding in normalized.Findings)
            if (finding.PassageIds.Any(id => !visiblePassages.Contains(id)))
                throw new ArgumentException("Every finding must cite passages supplied completely in this review batch or its boundary.");
        var now = DateTimeOffset.UtcNow;
        var resolved = new List<long>();
        foreach (var resolution in normalized.Resolutions)
        {
            var audit = audits.SingleOrDefault(x => x.Audit.Id == resolution.AuditId) ??
                throw new ArgumentException("A resolution must identify an open audit in this prepared review.");
            if (audit.Audit.PassageIds.Count == 0 || audit.Audit.PassageIds.Any(id => !visiblePassages.Contains(id)))
                throw new ArgumentException("Resolve an audit only in a batch containing all of its affected passages.");
            if (resolution.Disposition == "repaired" && !audit.HasAppliedRepair)
                throw new InvalidOperationException("A repaired audit requires an applied audit-bound edit as well as this fresh review.");
            using var update = WorkflowReviewCommand(connection, transaction,
                "UPDATE chapter_audits SET state='resolved',resolution=$resolution,resolved_utc=$now WHERE id=$id AND chapter_id=$chapter AND state='open';",
                ("$resolution", resolution.Disposition + ": " + resolution.Resolution), ("$now", now.ToString("O")),
                ("$id", resolution.AuditId), ("$chapter", normalized.ChapterId));
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("The audit changed before its decision could be committed.");
            resolved.Add(resolution.AuditId);
        }
        using var openBeforeCommand = WorkflowReviewCommand(connection, transaction,
            "SELECT COUNT(*) FROM chapter_audits WHERE chapter_id=$chapter AND state='open';",
            ("$chapter", normalized.ChapterId));
        var totalOpenAudits = Convert.ToInt32(openBeforeCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        var created = new List<long>();
        foreach (var finding in normalized.Findings)
        {
            var actionability = WorkflowFindingActionability(finding);
            // Repeated critique at a batch boundary reuses the existing open issue, matching the
            // legacy audit rule, without relying on the tool layer's volatile read tracking.
            using (var previous = WorkflowReviewCommand(connection, transaction,
                "SELECT id FROM chapter_audits WHERE chapter_id=$chapter AND state='open' AND passage_ids=$passages AND (title=$title OR findings=$findings) ORDER BY id LIMIT 1;",
                ("$chapter", normalized.ChapterId), ("$passages", string.Join(',', finding.PassageIds)),
                ("$title", finding.Title), ("$findings", finding.Findings)))
            {
                using var known = previous.ExecuteReader();
                if (known.Read())
                {
                    var knownId = known.GetInt64(0); created.Add(knownId);
                    continue;
                }
            }
            if (totalOpenAudits == MaximumWorkflowReviewAudits)
                throw new InvalidOperationException("Resolve or decline existing chapter findings before adding another; the open-audit limit is 128.");
            using var insert = WorkflowReviewCommand(connection, transaction, """
                INSERT INTO chapter_audits(chapter_id,scope,title,findings,recommendation,severity,state,passage_ids,
                    created_utc,actionability,observed_revision)
                VALUES($chapter,$scope,$title,$findings,$recommendation,$severity,'open',$passages,$now,$actionability,$revision);
                SELECT last_insert_rowid();
                """, ("$chapter", normalized.ChapterId), ("$scope", finding.Scope), ("$title", finding.Title),
                ("$findings", finding.Findings), ("$recommendation", finding.Recommendation), ("$severity", finding.Severity),
                ("$passages", string.Join(',', finding.PassageIds)), ("$now", now.ToString("O")),
                ("$actionability", actionability), ("$revision", normalized.ChapterRevision));
            var createdId = Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
            totalOpenAudits++; created.Add(createdId);
        }
        using var count = WorkflowReviewCommand(connection, transaction,
            "SELECT COUNT(*) FROM chapter_audits WHERE chapter_id=$chapter AND state='open' AND actionability='repair-required';",
            ("$chapter", normalized.ChapterId));
        var openCount = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        using var advisoryCountCommand = WorkflowReviewCommand(connection, transaction,
            "SELECT COUNT(*) FROM chapter_audits WHERE chapter_id=$chapter AND state='open' AND actionability='advisory';",
            ("$chapter", normalized.ChapterId));
        var advisoryCount = Convert.ToInt32(advisoryCountCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        var final = normalized.NextPassageIndex == snapshot.Passages.Length;
        var state = !final ? "reviewing" : openCount != 0 ? "needs-repair" :
            advisoryCount == 0 ? "reviewed" : "reviewed-with-advisories";
        var allAdvisoryIds = new List<long>();
        using (var advisoryIds = WorkflowReviewCommand(connection, transaction,
            "SELECT id FROM chapter_audits WHERE chapter_id=$chapter AND state='open' AND actionability='advisory' ORDER BY id LIMIT 129;",
            ("$chapter", normalized.ChapterId)))
        using (var rows = advisoryIds.ExecuteReader())
            while (rows.Read()) allAdvisoryIds.Add(rows.GetInt64(0));
        if (allAdvisoryIds.Count > MaximumWorkflowReviewAudits)
            throw new InvalidDataException("The saved advisory set exceeds the bounded open-audit limit.");
        using (var progress = WorkflowReviewCommand(connection, transaction, """
            INSERT INTO book_workflow_review_progress(chapter_id,workflow_revision,next_passage_index,source_json,state,updated_utc)
            VALUES($chapter,$revision,$next,$sources,$state,$now)
            ON CONFLICT(chapter_id) DO UPDATE SET workflow_revision=$revision,next_passage_index=$next,
                source_json=$sources,state=$state,updated_utc=$now;
            DELETE FROM chapter_review_progress WHERE chapter_id=$chapter;
            DELETE FROM chapter_reviews WHERE chapter_id=$chapter;
            """, ("$chapter", normalized.ChapterId), ("$revision", normalized.ChapterRevision),
            ("$next", normalized.NextPassageIndex), ("$sources", contextJson), ("$state", state), ("$now", now.ToString("O"))))
            progress.ExecuteNonQuery();
        if (state is "reviewed" or "reviewed-with-advisories")
        {
            using var reviewed = WorkflowReviewCommand(connection, transaction, """
                INSERT INTO chapter_reviews(chapter_id,workflow_revision,note,reviewed_utc)
                VALUES($chapter,$revision,$note,$now);
                """, ("$chapter", normalized.ChapterId), ("$revision", normalized.ChapterRevision),
                ("$note", normalized.Note), ("$now", now.ToString("O")));
            reviewed.ExecuteNonQuery();
        }
        var receipt = new BookWorkflowReviewCommitReceipt(operationId, bookId, normalized.ChapterId, normalized.ChapterRevision,
            normalized.BatchStartIndex, normalized.NextPassageIndex, state, created, resolved, normalized.Note, now)
            { AdvisoryAuditIds = allAdvisoryIds };
        using (var save = WorkflowReviewCommand(connection, transaction, """
            INSERT INTO book_workflow_review_writes(operation_id,chapter_id,request_json,receipt_json,created_utc)
            VALUES($operation,$chapter,$request,$receipt,$now);
            """, ("$operation", operationId), ("$chapter", normalized.ChapterId), ("$request", requestJson),
            ("$receipt", ReviewJson(receipt)), ("$now", now.ToString("O"))))
            save.ExecuteNonQuery();
        transaction.Commit();
        return receipt;
    }

    /// <summary>Read-only outcome recovery: never prepares, resolves, advances or replays a review.</summary>
    public BookWorkflowReviewCommitReceipt? FindWorkflowReviewReceipt(string bookId, string operationId,
        BookWorkflowReviewAssessment assessment)
    {
        ValidateWorkflowReviewOperationId(operationId);
        var normalized = NormalizeWorkflowReviewAssessment(assessment);
        using var connection = Open(Get(bookId).DatabasePath, readOnly: true);
        if (!TableExists(connection, "book_workflow_review_writes")) return null;
        return ReadWorkflowReviewReceipt(connection, null, operationId, ReviewJson(new { bookId, assessment = normalized }));
    }

    private static (BookChapterPlan Plan, PassageRow[] Passages) ReadWorkflowReviewSnapshot(
        SqliteConnection connection, SqliteTransaction transaction, long chapterId, long expectedRevision)
    {
        using var sizes = WorkflowReviewCommand(connection, transaction, """
            SELECT COUNT(*),COALESCE(SUM(length(CAST(content AS BLOB))),0)
            FROM chapter_passages WHERE chapter_id=$chapter AND status='active';
            """, ("$chapter", chapterId));
        using (var row = sizes.ExecuteReader())
        {
            row.Read();
            if (row.GetInt64(0) is < 1 or > MaximumWorkflowReviewPassages || row.GetInt64(1) > MaximumWorkflowReviewManuscriptBytes)
                throw new InvalidOperationException("A bounded chapter review supports 1–256 active passages and at most 1 MiB of prose. Split oversized chapters before review.");
        }
        var revision = ReadWorkflowChapterRevision(connection, transaction, chapterId);
        if (revision != expectedRevision)
            throw new BookWorkflowConflictException("The chapter revision changed. Discard this assessment and prepare the current manuscript.");
        var plan = ReadChapterPlan(connection, chapterId, transaction);
        if (plan.Status != "complete") throw new InvalidOperationException("Complete each planned scene before whole-chapter review.");
        return (plan, ActivePassages(connection, chapterId, transaction).ToArray());
    }

    private static IReadOnlyList<BookWorkflowReviewAudit> ReadWorkflowReviewAudits(
        SqliteConnection connection, SqliteTransaction transaction, long chapterId)
    {
        using var query = WorkflowReviewCommand(connection, transaction, """
            SELECT a.id,a.scope,a.title,a.findings,a.recommendation,a.severity,a.passage_ids,a.created_utc,
                   EXISTS(SELECT 1 FROM chapter_edits e WHERE e.chapter_id=a.chapter_id AND e.audit_id=a.id)
            FROM chapter_audits a WHERE a.chapter_id=$chapter AND a.state='open'
                AND a.actionability='repair-required' ORDER BY a.id LIMIT 129;
            """, ("$chapter", chapterId));
        var hasRepairProofs = TableExists(connection, "book_workflow_repair_proofs", transaction);
        using var rows = query.ExecuteReader(); var audits = new List<BookWorkflowReviewAudit>();
        while (rows.Read())
        {
            if (audits.Count == MaximumWorkflowReviewAudits)
                throw new InvalidOperationException("Resolve existing audits before adding another review; the open-audit limit is 128.");
            var ids = rows.GetString(6).Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            var audit = new BookChapterAudit(rows.GetInt64(0), chapterId, rows.GetString(1), rows.GetString(2), rows.GetString(3),
                rows.GetString(4), rows.GetString(5), "open", ids, DateTimeOffset.Parse(rows.GetString(7), CultureInfo.InvariantCulture));
            var workflowEvidence = hasRepairProofs ? CurrentWorkflowRepairEvidenceForAudit(connection, transaction, audit) : null;
            var repaired = workflowEvidence ?? (rows.GetInt64(8) != 0);
            audits.Add(new(audit, repaired));
        }
        return audits;
    }

    private static List<BookChapterReviewBatch> WorkflowReviewBatches(PassageRow[] passages, int maximumBytes)
    {
        var batches = new List<BookChapterReviewBatch>();
        for (var start = 0; start < passages.Length;)
        {
            var bytes = start == 0 ? 0 : ReviewPassageBytes(passages[start - 1]);
            var next = start;
            while (next < passages.Length && bytes + ReviewPassageBytes(passages[next]) <= maximumBytes)
                bytes += ReviewPassageBytes(passages[next++]);
            if (next == start)
                throw new InvalidOperationException($"Passage {passages[start].Id} and its complete prior boundary do not fit the {maximumBytes}-byte review batch. Increase the review batch budget or split oversized prose; no text was clipped.");
            batches.Add(new(start, next)); start = next;
        }
        return batches;
    }

    private static int ReviewPassageBytes(PassageRow passage) => checked(Encoding.UTF8.GetByteCount(passage.Content) + 128);
    private static BookWorkflowReviewPassage WorkflowReviewPassage(PassageRow passage) => new(passage.Id, passage.SceneId, passage.Content, passage.WordCount);

    private static (int NextPassageIndex, string State) ReadWorkflowReviewPosition(SqliteConnection connection,
        SqliteTransaction transaction, long chapterId, long revision, string contextJson, int passageCount)
    {
        if (!TableExists(connection, "book_workflow_review_progress", transaction)) return (0, "needs-review");
        int next;
        string state;
        using (var query = WorkflowReviewCommand(connection, transaction,
            "SELECT workflow_revision,next_passage_index,source_json,state FROM book_workflow_review_progress WHERE chapter_id=$chapter;",
            ("$chapter", chapterId)))
        using (var row = query.ExecuteReader())
        {
            // A repair or changed canon/audience starts a new complete pass without deleting old receipts.
            if (!row.Read() || row.GetInt64(0) != revision || row.GetString(2) != contextJson) return (0, "needs-review");
            next = row.GetInt32(1); state = row.GetString(3);
        }
        if (next < 1 || next > passageCount || state is not ("reviewing" or "reviewed" or "reviewed-with-advisories" or "needs-repair") ||
            (state == "reviewing") != (next < passageCount))
            throw new InvalidDataException("The saved review cursor is invalid; inspect the retained review receipts before continuing.");
        if (state == "reviewing") return (next, state);
        using var open = WorkflowReviewCommand(connection, transaction,
            "SELECT COUNT(*) FROM chapter_audits WHERE chapter_id=$chapter AND state='open' AND actionability='repair-required';",
            ("$chapter", chapterId));
        if (Convert.ToInt32(open.ExecuteScalar(), CultureInfo.InvariantCulture) > 0) return (next, "needs-repair");
        // A separate author action may close findings. It does not itself prove a fresh chapter review.
        if (state == "needs-repair" || !TableExists(connection, "chapter_reviews", transaction)) return (0, "needs-review");
        using var reviewed = WorkflowReviewCommand(connection, transaction,
            "SELECT workflow_revision FROM chapter_reviews WHERE chapter_id=$chapter;", ("$chapter", chapterId));
        var savedRevision = reviewed.ExecuteScalar();
        if (savedRevision is null || Convert.ToInt64(savedRevision, CultureInfo.InvariantCulture) != revision)
            return (0, "needs-review");
        using var advisories = WorkflowReviewCommand(connection, transaction,
            "SELECT COUNT(*) FROM chapter_audits WHERE chapter_id=$chapter AND state='open' AND actionability='advisory';",
            ("$chapter", chapterId));
        return Convert.ToInt32(advisories.ExecuteScalar(), CultureInfo.InvariantCulture) == 0
            ? (next, "reviewed") : (next, "reviewed-with-advisories");
    }

    private static BookWorkflowReviewCommitReceipt? ReadWorkflowReviewReceipt(SqliteConnection connection,
        SqliteTransaction? transaction, string operationId, string requestJson)
    {
        using var query = WorkflowReviewCommand(connection, transaction,
            "SELECT request_json,receipt_json FROM book_workflow_review_writes WHERE operation_id=$operation;", ("$operation", operationId));
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        if (!string.Equals(row.GetString(0), requestJson, StringComparison.Ordinal))
            throw new InvalidOperationException("This review operation ID is already bound to different inputs. Reconcile the original operation.");
        return JsonSerializer.Deserialize<BookWorkflowReviewCommitReceipt>(row.GetString(1), CerebralJson.Options) ??
            throw new InvalidDataException("The saved review receipt is invalid.");
    }

    private static BookWorkflowReviewAssessment NormalizeWorkflowReviewAssessment(BookWorkflowReviewAssessment value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (ReviewBytes(value) > MaximumWorkflowReviewPreparationBytes)
            throw new ArgumentException("The review assessment exceeds 96 KiB.");
        // Freeze caller-owned lists before a transaction uses their values.
        value = JsonSerializer.Deserialize<BookWorkflowReviewAssessment>(ReviewJson(value), CerebralJson.Options) ??
            throw new ArgumentException("A review assessment is required.");
        ValidateWorkflowReviewLimits(value.ChapterId, value.ChapterRevision, value.BatchStartIndex, value.MaximumBatchUtf8Bytes);
        ArgumentNullException.ThrowIfNull(value.Context);
        ValidateReviewIds(value.AllPassageIds, 1, MaximumWorkflowReviewPassages, "full passage manifest");
        ValidateReviewIds(value.OpenAuditIds, 0, MaximumWorkflowReviewAudits, "open audit manifest");
        if (value.NextPassageIndex <= value.BatchStartIndex || value.NextPassageIndex > value.AllPassageIds.Count)
            throw new ArgumentException("Review cursors must identify a nonempty complete batch.");
        if (value.Findings is null || value.Findings.Count > 12 || value.Resolutions is null || value.Resolutions.Count > 32)
            throw new ArgumentException("A review batch supports at most twelve findings and thirty-two audit decisions.");
        var findings = value.Findings.Select(finding =>
        {
            ArgumentNullException.ThrowIfNull(finding);
            if (finding.Scope is not ("passage" or "transition" or "scene" or "chapter") ||
                finding.Severity is not ("note" or "minor" or "major" or "blocking") ||
                finding.Category is not ("canon" or "continuity" or "scene-order" or "scene-outcome" or "audience" or
                    "duplication" or "unfinished-prose" or "style" or "pacing" or "optional-expansion" or
                    "dialogue-variety" or "tone"))
                throw new ArgumentException("A finding has an unsupported scope, severity, or category.");
            ValidateReviewIds(finding.PassageIds, 1, 12, "finding passages");
            return finding with { Title = NormalizeText(finding.Title, 200, "audit title"),
                Findings = NormalizeText(finding.Findings, 4000, "audit findings", true),
                Recommendation = NormalizeText(finding.Recommendation, 4000, "audit recommendation", true),
                PassageIds = finding.PassageIds.Order().ToArray() };
        }).ToArray();
        var resolutions = value.Resolutions.Select(resolution =>
        {
            ArgumentNullException.ThrowIfNull(resolution);
            if (resolution.AuditId < 1 || resolution.Disposition != "repaired")
                throw new ArgumentException("Automatic review can only resolve an applied repair. Declining an audit requires the separate author decision route.");
            return resolution with { Resolution = NormalizeText(resolution.Resolution, 4000, "audit resolution", true) };
        }).OrderBy(x => x.AuditId).ToArray();
        if (resolutions.Select(x => x.AuditId).Distinct().Count() != resolutions.Length)
            throw new ArgumentException("An audit can be resolved only once in an assessment.");
        var normalized = value with { Findings = findings, Resolutions = resolutions,
            OpenAuditIds = value.OpenAuditIds.Order().ToArray(), Note = NormalizeText(value.Note, 2000, "review note", true) };
        if (ReviewBytes(normalized) > MaximumWorkflowReviewPreparationBytes) throw new ArgumentException("The normalized assessment exceeds 96 KiB.");
        return normalized;
    }

    private static void ValidateReviewIds(IReadOnlyList<long>? values, int minimum, int maximum, string label)
    {
        if (values is null || values.Count < minimum || values.Count > maximum || values.Any(x => x < 1) ||
            values.Distinct().Count() != values.Count)
            throw new ArgumentException($"The {label} must contain {minimum}–{maximum} distinct positive IDs.");
    }

    private static string WorkflowFindingActionability(BookWorkflowReviewFinding finding)
    {
        // A small reviewer is allowed to retain nuance, but it cannot turn its own note/minor
        // classification into mandatory rewriting. Concrete defects that block completion must
        // be classified major/blocking. Manual audits keep the schema default repair-required.
        return finding.Severity is "major" or "blocking" ? "repair-required" : "advisory";
    }

    private static void ValidateWorkflowReviewLimits(long chapterId, long revision, int start, int batchBytes)
    {
        if (chapterId < 1 || revision < 0 || start < 0 || start > MaximumWorkflowReviewPassages ||
            batchBytes is < 1024 or > 32 * 1024)
            throw new ArgumentException("Review requires a chapter revision, valid cursor and a batch budget from 1024 to 32768 UTF8 bytes.");
    }

    private static void ValidateWorkflowReviewOperationId(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 ||
            operationId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':')))
            throw new ArgumentException("Use the stable Engine effect ID as the bounded review operation ID.");
    }

    private static string ReviewJson<T>(T value) => JsonSerializer.Serialize(value, CerebralJson.Options);
    private static int ReviewBytes<T>(T value) => new UTF8Encoding(false, true).GetByteCount(ReviewJson(value));

    private static SqliteCommand WorkflowReviewCommand(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void EnsureWorkflowReviewSchema(SqliteConnection connection)
    {
        EnsureProductionSchema(connection); EnsureAudienceSchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS book_workflow_review_writes(
                operation_id TEXT PRIMARY KEY,chapter_id INTEGER NOT NULL REFERENCES chapters(id),
                request_json TEXT NOT NULL,receipt_json TEXT NOT NULL,created_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS book_workflow_review_progress(
                chapter_id INTEGER PRIMARY KEY REFERENCES chapters(id),workflow_revision INTEGER NOT NULL,
                next_passage_index INTEGER NOT NULL,source_json TEXT NOT NULL,state TEXT NOT NULL,updated_utc TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }
}
