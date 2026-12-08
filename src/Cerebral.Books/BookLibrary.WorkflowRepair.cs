using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed partial class BookLibrary
{
    public const int MaximumWorkflowRepairPreparationBytes = 96 * 1024;
    public const int MaximumWorkflowRepairProseBytes = 12_000;

    public BookWorkflowRepairPreparation PrepareWorkflowRepair(string bookId, long chapterId, long expectedRevision,
        long afterRevision, IReadOnlyList<string>? recordIds = null, int maximumContextUtf8Bytes = 24 * 1024,
        int maximumPreparationUtf8Bytes = MaximumWorkflowRepairPreparationBytes)
    {
        ValidateWorkflowRepairCoordinates(chapterId, expectedRevision, afterRevision, maximumPreparationUtf8Bytes);
        using var connection = Open(Get(bookId).DatabasePath, readOnly: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var result = ReadWorkflowRepairPreparation(connection, transaction, bookId, chapterId, expectedRevision,
            afterRevision, recordIds ?? [], maximumContextUtf8Bytes, maximumPreparationUtf8Bytes);
        transaction.Commit();
        return result;
    }

    public BookWorkflowWriteReceipt CommitWorkflowRepair(string bookId, string operationId,
        BookWorkflowRepairPreparation preparation, string content, int minimumWords = 25, int maximumWords = 1000)
    {
        var (write, repair) = NormalizeWorkflowRepair(bookId, operationId, preparation, content, minimumWords, maximumWords);
        return CommitWorkflowWrite(write, repair);
    }

    /// <summary>Read-only recovery of the original exact repair. A missing receipt does not authorize replay.</summary>
    public BookWorkflowWriteReceipt? FindWorkflowRepairReceipt(string bookId, string operationId,
        BookWorkflowRepairPreparation preparation, string content, int minimumWords = 25, int maximumWords = 1000)
    {
        var (write, repair) = NormalizeWorkflowRepair(bookId, operationId, preparation, content, minimumWords, maximumWords);
        var requestJson = JsonSerializer.Serialize(new { write, repair }, WorkflowWriteJson);
        using var connection = Open(Get(bookId).DatabasePath, readOnly: true);
        if (!TableExists(connection, "book_workflow_writes")) return null;
        using var command = WorkflowReviewCommand(connection, null,
            "SELECT chapter_id,request_json,receipt_json FROM book_workflow_writes WHERE operation_id=$operation;",
            ("$operation", write.OperationId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.GetInt64(0) != write.ChapterId || !string.Equals(reader.GetString(1), requestJson, StringComparison.Ordinal))
            throw new InvalidOperationException("This repair operation ID belongs to different normalized inputs. Reconcile the original repair.");
        return ReadWorkflowWriteReceipt(reader.GetString(2), bookId, write.ChapterId, write.OperationId);
    }

    private static (WorkflowWriteRequest Write, WorkflowRepairRequest Repair) NormalizeWorkflowRepair(string bookId,
        string operationId, BookWorkflowRepairPreparation preparation, string content, int minimumWords, int maximumWords)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        if (ReviewBytes(preparation) > MaximumWorkflowRepairPreparationBytes)
            throw new ArgumentException("The complete repair binding exceeds 96 KiB.");
        preparation = JsonSerializer.Deserialize<BookWorkflowRepairPreparation>(ReviewJson(preparation), Cerebral.Core.CerebralJson.Options)
            ?? throw new ArgumentException("An exact repair preparation is required.");
        ValidateWorkflowRepairCoordinates(preparation.ChapterId, preparation.ChapterRevision,
            preparation.AfterRevision, preparation.MaximumPreparationUtf8Bytes);
        if (preparation.BookId != bookId || preparation.State != "repair-required" ||
            preparation.Target is null || preparation.Audit is null || preparation.SourceBinding is null ||
            preparation.RelatedAudits is null || preparation.RelatedAudits.Count is < 1 or > MaximumWorkflowReviewAudits ||
            preparation.PendingPassageIds is null || preparation.PendingPassageIds.Count is < 1 or > MaximumWorkflowReviewPassages)
            throw new ArgumentException("A repair requires the exact prepared book, target passage and open audits.");
        ValidateWorkflowBindingCoordinates(bookId, preparation.ChapterId, preparation.SourceBinding);
        operationId = OperationId(operationId);
        content = NormalizeWorkflowProse(content, minimumWords, maximumWords);
        if (Encoding.UTF8.GetByteCount(content) > MaximumWorkflowRepairProseBytes)
            throw new ArgumentException("A replacement passage may contain at most 12000 UTF8 bytes; split oversized prose instead of clipping it.");
        var write = new WorkflowWriteRequest(bookId, preparation.ChapterId, null, preparation.Target.Id,
            preparation.ChapterRevision, operationId, "revise", content, false, null, minimumWords, maximumWords,
            preparation.Audit.Id, preparation.SourceBinding);
        return (write, new(preparation));
    }

    private static BookWorkflowRepairPreparation ReadWorkflowRepairPreparation(SqliteConnection connection,
        SqliteTransaction transaction, string bookId, long chapterId, long expectedRevision, long afterRevision,
        IReadOnlyList<string> recordIds, int maximumContextUtf8Bytes, int maximumPreparationUtf8Bytes)
    {
        var snapshot = ReadWorkflowReviewSnapshot(connection, transaction, chapterId, expectedRevision);
        var context = ReadWorkflowContext(connection, transaction, bookId, chapterId, recordIds, maximumContextUtf8Bytes);
        // ReadWorkflowReviewAudits returns only open repair-required findings. Advisory findings stay
        // durable and visible to the author but never enter automatic replacement selection.
        var audits = ReadWorkflowReviewAudits(connection, transaction, chapterId).Select(x => x.Audit).ToArray();
        var passageIds = snapshot.Passages.Select(x => x.Id).ToHashSet();
        foreach (var audit in audits)
            if (audit.PassageIds.Count is < 1 or > 12 || audit.PassageIds.Distinct().Count() != audit.PassageIds.Count ||
                audit.PassageIds.Any(id => !passageIds.Contains(id)))
                throw new InvalidOperationException($"Open audit {audit.Id} has missing, inactive or invalid passage references. An author must correct it before automatic repair.");

        var pending = new List<long>();
        var revisions = new Dictionary<long, long>();
        var hasProofTable = TableExists(connection, "book_workflow_repair_proofs", transaction);
        foreach (var passage in snapshot.Passages)
        {
            var related = audits.Where(x => x.PassageIds.Contains(passage.Id)).ToArray();
            if (related.Length == 0) continue;
            var revision = ReadWorkflowRepairPassageRevision(connection, transaction, chapterId, passage.Id);
            revisions.Add(passage.Id, revision);
            if (related.Any(audit => !hasProofTable || !HasCurrentWorkflowRepair(connection, transaction,
                    chapterId, audit, passage.Id, revision, afterRevision)))
                pending.Add(passage.Id);
        }
        BookWorkflowRepairPassage? target = null, before = null, after = null;
        BookChapterAudit[] relatedAudits = [];
        if (pending.Count > 0)
        {
            var index = Array.FindIndex(snapshot.Passages, x => x.Id == pending[0]);
            target = Materialize(snapshot.Passages[index]);
            if (index > 0) before = Materialize(snapshot.Passages[index - 1]);
            if (index + 1 < snapshot.Passages.Length) after = Materialize(snapshot.Passages[index + 1]);
            relatedAudits = audits.Where(x => x.PassageIds.Contains(target.Id)).ToArray();
        }
        var result = new BookWorkflowRepairPreparation(bookId, chapterId, expectedRevision, afterRevision,
            target is null ? "ready-for-review" : "repair-required", context, relatedAudits.FirstOrDefault(),
            relatedAudits, target, before, after, pending, maximumPreparationUtf8Bytes) { OpenAudits = audits };
        if (ReviewBytes(result) > maximumPreparationUtf8Bytes)
            throw new InvalidOperationException($"The complete repair preparation exceeds {maximumPreparationUtf8Bytes} UTF8 bytes. Select fewer canon records or split oversized passages; no text was clipped.");
        return result;

        BookWorkflowRepairPassage Materialize(PassageRow passage)
        {
            var revision = revisions.TryGetValue(passage.Id, out var saved) ? saved :
                ReadWorkflowRepairPassageRevision(connection, transaction, chapterId, passage.Id);
            return new(passage.Id, passage.SceneId, revision, passage.Content, passage.WordCount);
        }
    }

    private static void ValidateWorkflowRepairPreparation(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowRepairRequest repair)
    {
        var original = repair.Preparation;
        var current = ReadWorkflowRepairPreparation(connection, transaction, original.BookId, original.ChapterId,
            original.ChapterRevision, original.AfterRevision, original.SourceBinding.RecordIds,
            original.SourceBinding.MaximumUtf8Bytes, original.MaximumPreparationUtf8Bytes);
        if (!string.Equals(ReviewJson(original), ReviewJson(current), StringComparison.Ordinal))
            throw new BookWorkflowConflictException("The repair target, adjacent prose, source context or open audits changed after preparation. Prepare a fresh repair.");
    }

    private static void RetainWorkflowRepairProofs(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowRepairRequest repair, BookWorkflowWriteReceipt receipt)
    {
        var preparation = repair.Preparation;
        var target = preparation.Target!;
        var revision = ReadWorkflowRepairPassageRevision(connection, transaction, preparation.ChapterId, target.Id);
        if (revision != checked(target.Revision + 1))
            throw new InvalidOperationException("The repaired passage revision did not advance exactly once.");
        foreach (var audit in preparation.RelatedAudits)
        {
            using var retain = WorkflowReviewCommand(connection, transaction, """
                INSERT INTO book_workflow_repair_proofs(chapter_id,audit_id,passage_id,passage_revision,
                    chapter_revision,operation_id,audit_json)
                VALUES($chapter,$audit,$passage,$passageRevision,$chapterRevision,$operation,$auditJson)
                ON CONFLICT(audit_id,passage_id) DO UPDATE SET passage_revision=$passageRevision,
                    chapter_revision=$chapterRevision,operation_id=$operation,audit_json=$auditJson;
                """, ("$chapter", preparation.ChapterId), ("$audit", audit.Id), ("$passage", target.Id),
                ("$passageRevision", revision), ("$chapterRevision", receipt.ChapterRevision),
                ("$operation", receipt.OperationId), ("$auditJson", ReviewJson(audit)));
            retain.ExecuteNonQuery();
        }
    }

    private static bool? CurrentWorkflowRepairEvidenceForAudit(SqliteConnection connection, SqliteTransaction transaction,
        BookChapterAudit audit)
    {
        using var proof = WorkflowReviewCommand(connection, transaction, """
            SELECT COUNT(*),COALESCE(SUM(CASE WHEN r.audit_json=$auditJson
                AND p.status='active' AND p.revision=r.passage_revision THEN 1 ELSE 0 END),0)
            FROM book_workflow_repair_proofs r
            LEFT JOIN chapter_passages p ON p.id=r.passage_id AND p.chapter_id=r.chapter_id
            WHERE r.chapter_id=$chapter AND r.audit_id=$audit;
            """, ("$chapter", audit.ChapterId), ("$audit", audit.Id), ("$auditJson", ReviewJson(audit with { State = "open" })));
        using var row = proof.ExecuteReader(); row.Read();
        // Once this audit used revision-bound workflow repair, an old generic edit cannot revive stale proof.
        // Audits that never used this route retain their separate legacy applied-edit semantics.
        if (row.GetInt64(0) == 0) return null;
        return audit.PassageIds.Count > 0 && row.GetInt64(1) == audit.PassageIds.Distinct().Count();
    }

    private static bool HasCurrentWorkflowRepair(SqliteConnection connection, SqliteTransaction transaction,
        long chapterId, BookChapterAudit audit, long passageId, long passageRevision, long afterRevision)
    {
        using var proof = WorkflowReviewCommand(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM book_workflow_repair_proofs WHERE chapter_id=$chapter AND audit_id=$audit
                AND passage_id=$passage AND passage_revision=$passageRevision AND chapter_revision>$afterRevision
                AND audit_json=$auditJson);
            """, ("$chapter", chapterId), ("$audit", audit.Id), ("$passage", passageId),
            ("$passageRevision", passageRevision), ("$afterRevision", afterRevision), ("$auditJson", ReviewJson(audit)));
        return Convert.ToInt32(proof.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    private static long ReadWorkflowRepairPassageRevision(SqliteConnection connection, SqliteTransaction transaction,
        long chapterId, long passageId)
    {
        using var query = WorkflowReviewCommand(connection, transaction,
            "SELECT revision FROM chapter_passages WHERE chapter_id=$chapter AND id=$passage AND status='active';",
            ("$chapter", chapterId), ("$passage", passageId));
        return query.ExecuteScalar() is long revision && revision >= 1 ? revision :
            throw new InvalidOperationException("An active repair passage revision is unavailable.");
    }

    private static void ValidateWorkflowRepairCoordinates(long chapterId, long revision, long afterRevision, int maximumBytes)
    {
        ValidateWorkflowCoordinates(chapterId, revision);
        if (afterRevision < 0 || afterRevision > revision)
            throw new ArgumentOutOfRangeException(nameof(afterRevision), "A repair round must start at an existing chapter revision.");
        if (maximumBytes is < 1024 or > MaximumWorkflowRepairPreparationBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes), "Complete repair preparation supports 1024–98304 UTF8 bytes.");
    }

    private static void EnsureWorkflowRepairSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS book_workflow_repair_proofs(
                chapter_id INTEGER NOT NULL REFERENCES chapters(id),audit_id INTEGER NOT NULL REFERENCES chapter_audits(id),
                passage_id INTEGER NOT NULL REFERENCES chapter_passages(id),passage_revision INTEGER NOT NULL,
                chapter_revision INTEGER NOT NULL,operation_id TEXT NOT NULL,audit_json TEXT NOT NULL,
                PRIMARY KEY(audit_id,passage_id));
            """;
        command.ExecuteNonQuery();
    }

    private sealed record WorkflowRepairRequest(BookWorkflowRepairPreparation Preparation);
}
