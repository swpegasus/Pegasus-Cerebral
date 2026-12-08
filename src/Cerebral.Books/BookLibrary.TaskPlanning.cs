using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

/// <summary>Passive, bounded planning data. No task, actor identity, execution grant or completion receipt.</summary>
public sealed record BookTaskPlanningContextV1(int SchemaVersion, string BookId, long? ChapterId,
    long? ChapterRevision, string SnapshotSha256, JsonElement Snapshot, string Title,
    string Content, string AcceptanceCriteria, int Utf8Bytes);

public sealed partial class BookLibrary
{
    public const int MaximumTaskPlanningUtf8Bytes = 16384;
    private static readonly JsonSerializerOptions TaskPlanningJson = new(JsonSerializerDefaults.Web);

    /// <summary>Reads one saved snapshot without schema initialization, migration, exports or scheduler writes.
    /// Expected values detect stale preparation; they never authorize subsequent domain writes.</summary>
    public BookTaskPlanningContextV1 PrepareTaskPlanningContext(string bookId, long? chapterId = null,
        long? expectedChapterRevision = null, string? expectedSnapshotSha256 = null, int maximumUtf8Bytes = 12288)
    {
        if (chapterId is < 1 || expectedChapterRevision is < 0 ||
            chapterId is null && expectedChapterRevision is not null)
            throw new ArgumentException("Select an exact chapter before supplying a chapter revision.");
        if (maximumUtf8Bytes is < 2048 or > MaximumTaskPlanningUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(maximumUtf8Bytes));
        if (expectedSnapshotSha256 is not null &&
            (expectedSnapshotSha256.Length != 64 || expectedSnapshotSha256.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c))))
            throw new ArgumentException("A saved planning snapshot uses its exact lowercase SHA256.");
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath, readOnly: true, pooling: false);
        using var transaction = connection.BeginTransaction(deferred: true);
        var identity = PlanningRows(connection, transaction,
            "SELECT id,title FROM books WHERE id=$book LIMIT 2;", 1, ("$book", bookId));
        if (identity.Count != 1 || identity[0][0]?.ToString() != bookId)
            throw new InvalidDataException("The planning context belongs to a different book.");
        var bookTitle = identity[0][1]?.ToString() ?? throw new InvalidDataException("The saved book title is absent.");
        var hasWorkflows = PlanningTable(connection, transaction, "chapter_workflows");
        if (chapterId is not null && !hasWorkflows)
            throw new InvalidOperationException("Select a saved planned chapter. This read does not initialize chapter state.");
        var chapterSql = hasWorkflows
            ? "SELECT c.id,c.number,c.title,c.summary,c.revision,w.revision,w.target_words,w.status FROM chapters c LEFT JOIN chapter_workflows w ON w.chapter_id=c.id"
            : "SELECT c.id,c.number,c.title,c.summary,c.revision,NULL,NULL,c.status FROM chapters c";
        var chapters = PlanningRows(connection, transaction, chapterSql +
            (chapterId is null ? " ORDER BY c.number,c.id LIMIT 65;" : " WHERE c.id=$chapter LIMIT 2;"),
            chapterId is null ? 64 : 1, chapterId is null ? [] : [("$chapter", (object)chapterId.Value)]);
        long? workflowRevision = null;
        if (chapterId is not null)
        {
            if (chapters.Count != 1 || chapters[0][5] is not long revision)
                throw new ArgumentException("The selected chapter has no saved workflow in this book.");
            workflowRevision = revision;
            if (expectedChapterRevision is { } expected && expected != revision)
                throw new BookWorkflowConflictException("The chapter revision changed. Prepare a fresh Books plan.");
        }
        // No manuscript bodies or filesystem locations cross this planning boundary.
        List<object?[]> scenes = chapterId is null ? [] : PlanningRows(connection, transaction,
            "SELECT id,sequence,title,purpose,target_words,status FROM chapter_scenes WHERE chapter_id=$chapter ORDER BY sequence,id LIMIT 41;",
            40, ("$chapter", chapterId.Value));
        List<object?[]> passages = chapterId is null ? [] : PlanningRows(connection, transaction,
            "SELECT id,revision,word_count,scene_id FROM chapter_passages WHERE chapter_id=$chapter AND status='active' ORDER BY position,id LIMIT 129;",
            128, ("$chapter", chapterId.Value));
        List<object?[]> findings = chapterId is null ? [] : PlanningRows(connection, transaction,
            "SELECT id,state,actionability,observed_revision FROM chapter_audits WHERE chapter_id=$chapter AND state='open' ORDER BY id LIMIT 65;",
            64, ("$chapter", chapterId.Value));
        var audience = PlanningTable(connection, transaction, "book_audience")
            ? JsonSerializer.SerializeToElement(ReadAudience(connection, bookId, transaction), TaskPlanningJson)
            : JsonSerializer.SerializeToElement(new { configured = false }, TaskPlanningJson);
        List<object?[]> story = PlanningTable(connection, transaction, "story_plan") ? PlanningRows(connection, transaction,
            "SELECT premise,genre,tone,themes_json,ending_direction FROM story_plan WHERE id=1 LIMIT 2;", 1) : [];
        var snapshot = JsonSerializer.SerializeToElement(new
        {
            book = new { id = bookId, title = bookTitle },
            // Column names are part of this versioned projection. Null revision means unversioned.
            chapterColumns = new[] { "id", "number", "title", "summary", "recordRevision", "workflowRevision", "targetWords", "state" },
            chapters, sceneColumns = new[] { "id", "sequence", "title", "purpose", "targetWords", "state" }, scenes,
            passageColumns = new[] { "id", "revision", "words", "sceneId" }, passages,
            findingColumns = new[] { "id", "state", "actionability", "observedRevision" }, findings,
            audience, storyColumns = new[] { "premise", "genre", "tone", "themesJson", "endingDirection" }, story,
            unversionedValuesRequireReread = true
        }, TaskPlanningJson);
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot, TaskPlanningJson)));
        if (expectedSnapshotSha256 is not null && !string.Equals(expectedSnapshotSha256, digest, StringComparison.Ordinal))
            throw new BookWorkflowConflictException("Saved Books planning references changed. Prepare a fresh plan.");
        var title = chapterId is null ? "Develop " + bookTitle : "Develop chapter " + chapters[0][1] + " of " + bookTitle;
        var content = "Develop the selected saved book" + (chapterId is null ? "." : " chapter.") +
            " Use the Books plugin for plans, canon, drafts, review, repair and exact exports. " +
            "Read current book status and exact domain references before each action; this snapshot is passive reference data. " +
            "Preserve author-approved canon and audience settings. Ask the author about missing requirements or consequential canon changes. " +
            "Use the shared Coordinator/task/delegate/wait/resume/evidence path for agent work. " +
            "Do not enable background tasks, create periodic checklists, invent actor IDs, or treat plan creation as completed writing. " +
            "Before assigning writes, reconcile existing Books work and retained checklist ownership; report conflicts and wait rather than cancelling or adopting old work. " +
            "Keep prose in Books and report compact measured evidence. Audio and Bible-library work are deferred.";
        var criteria = "Planning: save and identify the author-agreed outline and ordered scene purposes; report missing author decisions.\n" +
            "Draft: continue only the selected scope; cite the exact resulting chapter revision, saved passage/scene IDs and measured words. A budget stop is incomplete.\n" +
            "Review: inspect every passage and transition at that revision; report unresolved findings and author decisions. Repairs require a fresh review.\n" +
            "Export: only when requested, use a revision-bound Markdown/text export and report its original receipt/path. Export is not editorial approval.\n" +
            "Completion: the Coordinator accepts actual domain receipts against this scope; plan creation or a child status alone does not prove the book is complete.";
        var result = new BookTaskPlanningContextV1(1, bookId, chapterId, workflowRevision, digest, snapshot,
            title, content, criteria, 0);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result, TaskPlanningJson).Length;
            if (bytes > maximumUtf8Bytes)
                throw new InvalidOperationException("The complete Books planning snapshot exceeds its bound. Select a narrower chapter; no partial snapshot was returned.");
            if (bytes == result.Utf8Bytes) { transaction.Commit(); return result; }
            result = result with { Utf8Bytes = bytes };
        }
        throw new InvalidOperationException("The planning snapshot byte count could not be established.");
    }

    private static bool PlanningTable(SqliteConnection connection, SqliteTransaction transaction, string name)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name);";
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }

    private static List<object?[]> PlanningRows(SqliteConnection connection, SqliteTransaction transaction,
        string sql, int maximumRows, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        using var rows = command.ExecuteReader(); var result = new List<object?[]>();
        while (rows.Read())
        {
            if (result.Count == maximumRows)
                throw new InvalidOperationException("The complete Books planning reference set exceeds its row bound. Select a narrower chapter.");
            var values = new object?[rows.FieldCount];
            for (var column = 0; column < values.Length; column++)
            {
                var value = rows.IsDBNull(column) ? null : rows.GetValue(column);
                if (value is string text && Encoding.UTF8.GetByteCount(text) > MaximumTaskPlanningUtf8Bytes)
                    throw new InvalidOperationException("A saved planning field exceeds the complete-context bound.");
                values[column] = value;
            }
            result.Add(values);
        }
        return result;
    }
}
