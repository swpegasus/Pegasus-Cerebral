using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed partial class BookLibrary
{
    private static readonly JsonSerializerOptions WorkflowWriteJson = new(JsonSerializerDefaults.Web);

    public BookWorkflowChapterSnapshot PrepareWorkflowChapter(string bookId, long chapterId,
        BookWorkflowContextBinding? sourceBinding = null)
    {
        ValidateWorkflowCoordinates(chapterId, 0);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection);
        using var transaction = connection.BeginTransaction();
        if (sourceBinding is not null) ValidateWorkflowBindingCoordinates(bookId, chapterId, sourceBinding);
        if (sourceBinding is not null) ValidateWorkflowContext(connection, transaction, sourceBinding);
        var result = new BookWorkflowChapterSnapshot(ReadChapterPlan(connection, chapterId, transaction),
            ReadWorkflowChapterRevision(connection, transaction, chapterId), sourceBinding);
        transaction.Commit();
        return result;
    }

    public BookWorkflowWriteReceipt CommitWorkflowPassage(string bookId, long chapterId, long sceneId,
        long expectedRevision, string operationId, string content, bool completeScene, string? completionReason,
        int minimumWords = 25, int maximumWords = 1000, BookWorkflowContextBinding? sourceBinding = null)
    {
        ValidateWorkflowCoordinates(chapterId, expectedRevision);
        if (sceneId < 1) throw new ArgumentOutOfRangeException(nameof(sceneId));
        operationId = OperationId(operationId);
        content = NormalizeWorkflowProse(content, minimumWords, maximumWords);
        completionReason = NormalizeWorkflowCompletionReason(completeScene, completionReason);
        return CommitWorkflowWrite(new(bookId, chapterId, sceneId, null, expectedRevision, operationId, "append",
            content, completeScene, completionReason, minimumWords, maximumWords, null, sourceBinding));
    }

    public BookWorkflowWriteReceipt CommitWorkflowSceneCompletion(string bookId, long chapterId, long sceneId,
        long expectedRevision, string operationId, string completionReason, BookWorkflowContextBinding? sourceBinding = null)
    {
        ValidateWorkflowCoordinates(chapterId, expectedRevision);
        if (sceneId < 1) throw new ArgumentOutOfRangeException(nameof(sceneId));
        operationId = OperationId(operationId);
        completionReason = NormalizeWorkflowCompletionReason(true, completionReason)!;
        return CommitWorkflowWrite(new(bookId, chapterId, sceneId, null, expectedRevision, operationId, "complete-scene",
            null, true, completionReason, null, null, null, sourceBinding));
    }

    public BookWorkflowWriteReceipt CommitWorkflowRevision(string bookId, long chapterId, long passageId,
        long expectedRevision, string operationId, string content, long? auditId = null,
        int minimumWords = 25, int maximumWords = 1000, BookWorkflowContextBinding? sourceBinding = null)
    {
        ValidateWorkflowCoordinates(chapterId, expectedRevision);
        if (passageId < 1 || auditId is < 1) throw new ArgumentOutOfRangeException(nameof(passageId));
        operationId = OperationId(operationId);
        content = NormalizeWorkflowProse(content, minimumWords, maximumWords);
        return CommitWorkflowWrite(new(bookId, chapterId, null, passageId, expectedRevision, operationId, "revise",
            content, false, null, minimumWords, maximumWords, auditId, sourceBinding));
    }

    /// <summary>Read-only reconciliation: absence is not permission to replay an uncertain write.</summary>
    public BookWorkflowWriteReceipt? GetWorkflowWriteReceipt(string bookId, long chapterId, string operationId)
    {
        ValidateWorkflowCoordinates(chapterId, 0);
        operationId = OperationId(operationId);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath, readOnly: true);
        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='book_workflow_writes');";
        if (Convert.ToInt32(exists.ExecuteScalar()) == 0) return null;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT chapter_id,receipt_json FROM book_workflow_writes WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.GetInt64(0) != chapterId)
            throw new InvalidOperationException("The operation belongs to another chapter.");
        return ReadWorkflowWriteReceipt(reader.GetString(1), bookId, chapterId, operationId);
    }

    private BookWorkflowWriteReceipt CommitWorkflowWrite(WorkflowWriteRequest request, WorkflowRepairRequest? repair = null)
    {
        var book = Get(request.BookId);
        if (request.SourceBinding is not null)
            ValidateWorkflowBindingCoordinates(book.Id, request.ChapterId, request.SourceBinding);
        // Freeze nested binding collections before comparison, validation or persistence.
        var writeJson = JsonSerializer.Serialize(request, WorkflowWriteJson);
        request = JsonSerializer.Deserialize<WorkflowWriteRequest>(writeJson, WorkflowWriteJson)!;
        var normalizedJson = repair is null ? writeJson : JsonSerializer.Serialize(new { write = request, repair }, WorkflowWriteJson);
        var gate = chapterLocks.GetOrAdd(book.Id + ":" + request.ChapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath);
            EnsureChapterSchema(connection);
            EnsureWorkflowWriteSchema(connection);
            if (repair is not null) EnsureWorkflowRepairSchema(connection);
            using var transaction = connection.BeginTransaction();
            using (var previous = connection.CreateCommand())
            {
                previous.Transaction = transaction;
                previous.CommandText = "SELECT chapter_id,request_json,receipt_json FROM book_workflow_writes WHERE operation_id=$operation;";
                previous.Parameters.AddWithValue("$operation", request.OperationId);
                using var reader = previous.ExecuteReader();
                if (reader.Read())
                {
                    if (reader.GetInt64(0) != request.ChapterId ||
                        !string.Equals(reader.GetString(1), normalizedJson, StringComparison.Ordinal))
                        throw new InvalidOperationException("This operation ID already belongs to different normalized workflow input.");
                    var prior = ReadWorkflowWriteReceipt(reader.GetString(2), book.Id, request.ChapterId, request.OperationId);
                    reader.Close();
                    transaction.Commit();
                    return prior;
                }
            }
            var revision = ReadWorkflowChapterRevision(connection, transaction, request.ChapterId);
            if (revision != request.ExpectedRevision)
                throw new BookWorkflowConflictException("The chapter changed after preparation. Read a fresh snapshot before generating or committing another passage.");
            if (request.SourceBinding is not null) ValidateWorkflowContext(connection, transaction, request.SourceBinding);
            if (repair is not null) ValidateWorkflowRepairPreparation(connection, transaction, repair);
            var plan = ReadChapterPlan(connection, request.ChapterId, transaction);
            EnsureWorkflowOperationAvailable(connection, transaction, request);
            var words = request.Content is null ? 0 : CountWords(request.Content);
            long sceneId;
            long? passageId;
            if (request.Kind == "revise")
            {
                var passage = Passage(connection, request.ChapterId, request.PassageId!.Value, transaction);
                if (passage.Status != "active") throw new InvalidOperationException("Only an active passage can be revised.");
                if (string.Equals(passage.Content, request.Content, StringComparison.Ordinal))
                    throw new InvalidOperationException("The proposed revision is unchanged.");
                if (request.AuditId is { } auditId)
                {
                    var audit = OpenChapterAudit(connection, request.ChapterId, auditId, transaction);
                    if (!audit.PassageIds.Contains(passage.Id))
                        throw new InvalidOperationException("The selected open audit does not cite this passage.");
                }
                EnsureReplacementPreservesManuscriptOrder(connection, plan, [passage], words);
                EnsureCandidateIsDistinct(connection, request.ChapterId, request.Content!, [passage.Id], transaction: transaction);
                using var update = connection.CreateCommand(); update.Transaction = transaction;
                update.CommandText = "UPDATE chapter_passages SET content=$content,word_count=$words,revision=revision+1,updated_utc=$now WHERE id=$id AND chapter_id=$chapter AND status='active';";
                update.Parameters.AddWithValue("$content", request.Content);
                update.Parameters.AddWithValue("$words", words);
                update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                update.Parameters.AddWithValue("$id", passage.Id);
                update.Parameters.AddWithValue("$chapter", request.ChapterId);
                if (update.ExecuteNonQuery() != 1) throw new IOException("The active passage was not revised.");
                RecordEdit(connection, transaction, request.ChapterId, request.OperationId, "revise", passage.Id.ToString(), request.AuditId);
                sceneId = passage.SceneId;
                passageId = passage.Id;
            }
            else
            {
                var current = RequireCurrentWorkflowScene(plan, request.SceneId!.Value);
                sceneId = current.Id;
                passageId = null;
                if (request.Kind == "append")
                {
                    EnsureCandidateIsDistinct(connection, request.ChapterId, request.Content!, [], transaction: transaction);
                    using var append = connection.CreateCommand(); append.Transaction = transaction;
                    append.CommandText = """
                        INSERT INTO chapter_passages(chapter_id,scene_id,operation_id,position,content,word_count,status,created_utc,updated_utc)
                        SELECT $chapter,$scene,$operation,COALESCE(MAX(position),0)+1,$content,$words,'active',$now,$now
                        FROM chapter_passages WHERE chapter_id=$chapter;
                        SELECT last_insert_rowid();
                        """;
                    append.Parameters.AddWithValue("$chapter", request.ChapterId); append.Parameters.AddWithValue("$scene", sceneId);
                    append.Parameters.AddWithValue("$operation", request.OperationId); append.Parameters.AddWithValue("$content", request.Content);
                    append.Parameters.AddWithValue("$words", words); append.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                    passageId = (long)(append.ExecuteScalar() ?? throw new IOException("The new passage identity was not returned."));
                }
                if (request.CompleteScene)
                {
                    if (current.WrittenWords + words < 100)
                        throw new InvalidOperationException("A scene needs at least 100 measured words before it can be marked naturally complete.");
                    MarkWorkflowSceneComplete(connection, transaction, sceneId, request.CompletionReason!);
                }
            }
            RefreshChapterProgress(connection, request.ChapterId, transaction);
            var updated = ReadChapterPlan(connection, request.ChapterId, transaction);
            var currentScene = updated.Scenes.Single(scene => scene.Id == sceneId);
            var newRevision = ReadWorkflowChapterRevision(connection, transaction, request.ChapterId);
            if (newRevision != checked(revision + 1)) throw new IOException("The manuscript revision did not advance exactly once.");
            var receipt = new BookWorkflowWriteReceipt(book.Id, request.ChapterId, sceneId, passageId, request.OperationId,
                request.Kind, newRevision, words, currentScene.WrittenWords, updated.WrittenWords,
                currentScene.Status == "complete", updated.Status, updated.Scenes.FirstOrDefault(scene => scene.Status != "complete"),
                request.CompletionReason);
            using var retain = connection.CreateCommand(); retain.Transaction = transaction;
            retain.CommandText = "INSERT INTO book_workflow_writes(operation_id,chapter_id,request_json,receipt_json,created_utc) VALUES($operation,$chapter,$request,$receipt,$now);";
            retain.Parameters.AddWithValue("$operation", request.OperationId); retain.Parameters.AddWithValue("$chapter", request.ChapterId);
            retain.Parameters.AddWithValue("$request", normalizedJson);
            retain.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt, WorkflowWriteJson));
            retain.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            retain.ExecuteNonQuery();
            if (repair is not null) RetainWorkflowRepairProofs(connection, transaction, repair, receipt);
            transaction.Commit();
            return receipt;
        }
    }

    private static void EnsureWorkflowWriteSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS book_workflow_writes(
                operation_id TEXT PRIMARY KEY,chapter_id INTEGER NOT NULL REFERENCES chapters(id) ON DELETE CASCADE,
                request_json TEXT NOT NULL,receipt_json TEXT NOT NULL,created_utc TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    private static void ValidateWorkflowCoordinates(long chapterId, long expectedRevision)
    {
        if (chapterId < 1) throw new ArgumentOutOfRangeException(nameof(chapterId));
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
    }

    private static void ValidateWorkflowBindingCoordinates(string bookId, long chapterId, BookWorkflowContextBinding binding)
    {
        if (binding.BookId != bookId || binding.ChapterId != chapterId)
            throw new ArgumentException("The prepared source binding belongs to another book or chapter.");
    }

    private static string NormalizeWorkflowProse(string content, int minimumWords, int maximumWords)
    {
        if (minimumWords is < 25 or > 1000 || maximumWords is < 25 or > 1000 || minimumWords > maximumWords)
            throw new ArgumentOutOfRangeException(nameof(minimumWords), "A workflow passage requires a word range within 25–1000.");
        content = NormalizeText(content, MaximumChapterPassageCharacters, "workflow passage", preserveLines: true);
        ValidateWorkflowUnicode(content);
        ValidateGeneratedWordBounds(CountWords(content), minimumWords, maximumWords, "workflow passage");
        return content;
    }

    private static string? NormalizeWorkflowCompletionReason(bool complete, string? reason)
    {
        if (!complete)
        {
            if (!string.IsNullOrWhiteSpace(reason))
                throw new ArgumentException("A completion reason requires an explicit scene-complete decision.");
            return null;
        }
        var normalized = NormalizeText(reason!, 1_000, "scene completion reason", preserveLines: true);
        ValidateWorkflowUnicode(normalized);
        return normalized;
    }

    private static void ValidateWorkflowUnicode(string content)
    {
        try { _ = new UTF8Encoding(false, true).GetByteCount(content); }
        catch (EncoderFallbackException) { throw new ArgumentException("Workflow text contains invalid Unicode."); }
    }

    private static BookChapterScene RequireCurrentWorkflowScene(BookChapterPlan plan, long sceneId)
    {
        var requested = plan.Scenes.SingleOrDefault(scene => scene.Id == sceneId)
            ?? throw new ArgumentException("Chapter scene not found.");
        if (requested.Status == "complete")
            throw new InvalidOperationException("That scene is already explicitly complete. Revise its existing passages to repair prose.");
        var current = plan.Scenes.FirstOrDefault(scene => scene.Status != "complete")
            ?? throw new InvalidOperationException("Every chapter scene is already explicitly complete.");
        if (current.Id != sceneId)
            throw new InvalidOperationException("Scenes must be written and completed in their planned order.");
        return current;
    }

    private static void MarkWorkflowSceneComplete(SqliteConnection connection, SqliteTransaction transaction, long sceneId, string reason)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE chapter_scenes SET status='complete',completion_reason=$reason,completed_utc=$now WHERE id=$scene AND status<>'complete';";
        command.Parameters.AddWithValue("$reason", reason); command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$scene", sceneId);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The scene could not be marked complete.");
    }

    private static long ReadWorkflowChapterRevision(SqliteConnection connection, SqliteTransaction transaction, long chapterId)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT revision FROM chapter_workflows WHERE chapter_id=$chapter;";
        command.Parameters.AddWithValue("$chapter", chapterId);
        return command.ExecuteScalar() is long revision && revision >= 0 ? revision
            : throw new InvalidOperationException("The chapter workflow revision is unavailable.");
    }

    private static void EnsureWorkflowOperationAvailable(SqliteConnection connection, SqliteTransaction transaction, WorkflowWriteRequest request)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM chapter_passages WHERE chapter_id=$chapter AND operation_id=$operation)
                OR EXISTS(SELECT 1 FROM chapter_edits WHERE chapter_id=$chapter AND operation_id=$operation);
            """;
        command.Parameters.AddWithValue("$chapter", request.ChapterId); command.Parameters.AddWithValue("$operation", request.OperationId);
        if (Convert.ToInt32(command.ExecuteScalar()) != 0)
            throw new InvalidOperationException("This operation ID already belongs to a legacy manuscript mutation. Its original outcome must be inspected.");
    }

    private static BookWorkflowWriteReceipt ReadWorkflowWriteReceipt(string json, string bookId, long chapterId, string operationId)
    {
        var receipt = JsonSerializer.Deserialize<BookWorkflowWriteReceipt>(json, WorkflowWriteJson)
            ?? throw new InvalidDataException("The stored workflow receipt is missing.");
        if (receipt.BookId != bookId || receipt.ChapterId != chapterId || receipt.OperationId != operationId)
            throw new InvalidDataException("The stored workflow receipt identity does not match its operation.");
        return receipt;
    }

    private sealed record WorkflowWriteRequest(string BookId, long ChapterId, long? SceneId, long? PassageId,
        long ExpectedRevision, string OperationId, string Kind, string? Content, bool CompleteScene,
        string? CompletionReason, int? MinimumWords, int? MaximumWords, long? AuditId, BookWorkflowContextBinding? SourceBinding);
}
