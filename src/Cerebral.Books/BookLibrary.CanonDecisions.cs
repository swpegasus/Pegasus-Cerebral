using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookCanonSectionSnapshot(string BookId, long SectionId, long Revision, string Title,
    string Body, string Status);

public sealed record BookCanonPatchProposal(long Id, string BookId, string OperationId, string PatchKind,
    string TargetRecordId, long ExpectedTargetRevision, string ProposalTitle, string OriginalTitle,
    string OriginalBodyPreview, string ReplacementTitle, string ReplacementBody, string State,
    DateTimeOffset CreatedAt, DateTimeOffset? DecidedAt = null);

/// <summary>
/// Host-produced authority. Books receives this from its workflow adapter after the Engine commits an
/// owner answer; it is never part of the model-facing Books tool or workflow input schemas.
/// </summary>
public sealed record BookCanonDecisionAuthority(string AuthorIdentity, string WorkflowRunId,
    string QuestionSetId, long AnsweredQuestionRevision);

public sealed record BookCanonDecisionReceipt(string BookId, long ProposalId, string OperationId,
    string Decision, string PatchKind, string TargetRecordId, long TargetRevisionBefore,
    long TargetRevisionAfter, string AuthorIdentity, string WorkflowRunId, string QuestionSetId,
    long AnsweredQuestionRevision, string DecisionReference, DateTimeOffset DecidedAt);

public sealed partial class BookLibrary
{
    private const string ReplaceSectionPatch = "replace-section";
    private static readonly JsonSerializerOptions CanonDecisionJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = false
    };
    private readonly ConcurrentDictionary<string, object> canonDecisionLocks = new(StringComparer.Ordinal);

    public BookCanonSectionSnapshot ReadCanonSection(string bookId, long sectionId)
    {
        if (sectionId < 1) throw new ArgumentOutOfRangeException(nameof(sectionId));
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath, readOnly: true);
        return ReadCanonSection(connection, null, book.Id, sectionId);
    }

    /// <summary>
    /// Stages one immutable, revision-bound section replacement. The Engine effect ID is the stable
    /// operation ID, so an interrupted prepare returns the original proposal instead of duplicating it.
    /// </summary>
    public BookCanonPatchProposal PrepareCanonSectionPatch(string bookId, long targetSectionId,
        long expectedTargetRevision, string operationId, string proposalTitle, string replacementTitle,
        string replacementBody)
    {
        operationId = OperationId(operationId);
        var request = NormalizeCanonPatchRequest(bookId, targetSectionId, expectedTargetRevision,
            proposalTitle, replacementTitle, replacementBody);
        proposalTitle = request.ProposalTitle;
        replacementTitle = request.ReplacementTitle;
        replacementBody = request.ReplacementBody;
        var normalizedInput = JsonSerializer.Serialize(request, CanonDecisionJson);
        var book = Get(bookId);
        var gate = canonDecisionLocks.GetOrAdd(book.Id, static _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath);
            EnsureCanonDecisionSchema(connection);
            using var transaction = connection.BeginTransaction();
            var prior = ReadCanonProposalByOperation(connection, transaction, book.Id, operationId,
                normalizedInput, requireEquivalent: true);
            if (prior is not null)
            {
                transaction.Commit();
                return prior;
            }

            var target = ReadCanonSection(connection, transaction, book.Id, targetSectionId);
            if (target.Revision != expectedTargetRevision)
                throw new BookWorkflowConflictException("The canon section changed before the proposal was staged. Read its current revision and create a fresh patch.");
            if (string.Equals(target.Title, replacementTitle, StringComparison.Ordinal) &&
                string.Equals(target.Body, replacementBody, StringComparison.Ordinal))
                throw new ArgumentException("The proposed canon patch does not change the selected section.");

            var createdAt = DateTimeOffset.UtcNow;
            long proposalId;
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO book_canon_patch_proposals(
                        operation_id,request_json,patch_kind,target_section_id,expected_target_revision,
                        proposal_title,original_title,original_body,replacement_title,replacement_body,
                        state,created_utc)
                    VALUES($operation,$request,$kind,$target,$revision,$proposal,$originalTitle,$originalBody,
                        $replacementTitle,$replacementBody,'pending',$created);
                    SELECT last_insert_rowid();
                    """;
                insert.Parameters.AddWithValue("$operation", operationId);
                insert.Parameters.AddWithValue("$request", normalizedInput);
                insert.Parameters.AddWithValue("$kind", ReplaceSectionPatch);
                insert.Parameters.AddWithValue("$target", targetSectionId);
                insert.Parameters.AddWithValue("$revision", expectedTargetRevision);
                insert.Parameters.AddWithValue("$proposal", proposalTitle);
                insert.Parameters.AddWithValue("$originalTitle", target.Title);
                insert.Parameters.AddWithValue("$originalBody", target.Body);
                insert.Parameters.AddWithValue("$replacementTitle", replacementTitle);
                insert.Parameters.AddWithValue("$replacementBody", replacementBody);
                insert.Parameters.AddWithValue("$created", createdAt.ToString("O"));
                proposalId = (long)(insert.ExecuteScalar() ??
                    throw new IOException("The canon proposal identity was not returned."));
            }
            var proposal = new BookCanonPatchProposal(proposalId, book.Id, operationId,
                ReplaceSectionPatch, "section:" + targetSectionId, expectedTargetRevision, proposalTitle,
                target.Title, Preview(target.Body), replacementTitle, replacementBody, "pending", createdAt);
            transaction.Commit();
            return proposal;
        }
    }

    public BookCanonPatchProposal? FindCanonPatchProposal(string bookId, string operationId)
    {
        operationId = OperationId(operationId);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath, readOnly: true);
        if (!HasTable(connection, "book_canon_patch_proposals")) return null;
        return ReadCanonProposalByOperation(connection, null, book.Id, operationId, null, requireEquivalent: false);
    }

    /// <summary>Read-only exact-input reconciliation; absence never stages a replacement proposal.</summary>
    public BookCanonPatchProposal? FindCanonPatchProposal(string bookId, long targetSectionId,
        long expectedTargetRevision, string operationId, string proposalTitle, string replacementTitle,
        string replacementBody)
    {
        operationId = OperationId(operationId);
        var request = NormalizeCanonPatchRequest(bookId, targetSectionId, expectedTargetRevision,
            proposalTitle, replacementTitle, replacementBody);
        var normalizedInput = JsonSerializer.Serialize(request, CanonDecisionJson);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath, readOnly: true);
        if (!HasTable(connection, "book_canon_patch_proposals")) return null;
        return ReadCanonProposalByOperation(connection, null, book.Id, operationId,
            normalizedInput, requireEquivalent: true);
    }

    /// <summary>
    /// Records the authenticated author decision, conditionally applies the exact stored patch and
    /// saves the replay receipt in one Books transaction.
    /// </summary>
    public BookCanonDecisionReceipt CommitCanonDecision(string bookId, long proposalId, string operationId,
        string decision, BookCanonDecisionAuthority authority)
    {
        if (proposalId < 1) throw new ArgumentOutOfRangeException(nameof(proposalId));
        operationId = OperationId(operationId);
        if (decision is not ("accepted" or "rejected"))
            throw new ArgumentException("A canon decision must be accepted or rejected.", nameof(decision));
        ValidateCanonDecisionAuthority(authority);
        var book = Get(bookId);
        var normalizedInput = JsonSerializer.Serialize(new CanonDecisionRequest(book.Id, proposalId,
            decision, authority), CanonDecisionJson);
        var gate = canonDecisionLocks.GetOrAdd(book.Id, static _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath);
            EnsureCanonDecisionSchema(connection);
            using var transaction = connection.BeginTransaction();
            var prior = ReadCanonDecisionByOperation(connection, transaction, book.Id, operationId,
                normalizedInput, requireEquivalent: true);
            if (prior is not null)
            {
                transaction.Commit();
                return prior;
            }

            var proposal = ReadCanonProposalById(connection, transaction, book.Id, proposalId)
                ?? throw new ArgumentException("The canon proposal was not found.", nameof(proposalId));
            if (proposal.State != "pending")
                throw new InvalidOperationException("The canon proposal was already decided by another operation.");
            var targetId = ParseSectionRecordId(proposal.TargetRecordId);
            var target = ReadCanonSection(connection, transaction, book.Id, targetId);
            if (target.Revision != proposal.ExpectedTargetRevision ||
                !string.Equals(target.Title, proposal.OriginalTitle, StringComparison.Ordinal) ||
                !string.Equals(target.Body, ReadOriginalBody(connection, transaction, proposal.Id), StringComparison.Ordinal))
                throw new BookWorkflowConflictException("The canon target changed after the author form was prepared. Create and answer a fresh revision-bound proposal.");

            var targetRevisionAfter = target.Revision;
            if (decision == "accepted")
            {
                using var apply = connection.CreateCommand();
                apply.Transaction = transaction;
                apply.CommandText = """
                    UPDATE sections SET title=$title,body=$body,revision=revision+1,updated_utc=$now
                    WHERE id=$id AND revision=$revision AND title=$originalTitle AND body=$originalBody AND status='canon';
                    """;
                apply.Parameters.AddWithValue("$title", proposal.ReplacementTitle);
                apply.Parameters.AddWithValue("$body", proposal.ReplacementBody);
                apply.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                apply.Parameters.AddWithValue("$id", targetId);
                apply.Parameters.AddWithValue("$revision", target.Revision);
                apply.Parameters.AddWithValue("$originalTitle", target.Title);
                apply.Parameters.AddWithValue("$originalBody", target.Body);
                if (apply.ExecuteNonQuery() != 1)
                    throw new BookWorkflowConflictException("The canon target changed while the accepted patch was being applied.");
                targetRevisionAfter = checked(target.Revision + 1);
            }

            var decidedAt = DateTimeOffset.UtcNow;
            using (var decide = connection.CreateCommand())
            {
                decide.Transaction = transaction;
                decide.CommandText = """
                    UPDATE book_canon_patch_proposals SET state=$state,decided_utc=$decided
                    WHERE id=$id AND state='pending';
                    """;
                decide.Parameters.AddWithValue("$state", decision);
                decide.Parameters.AddWithValue("$decided", decidedAt.ToString("O"));
                decide.Parameters.AddWithValue("$id", proposalId);
                if (decide.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("The canon proposal decision could not be committed.");
            }

            var reference = $"{authority.WorkflowRunId}:{authority.QuestionSetId}:{authority.AnsweredQuestionRevision}";
            var receipt = new BookCanonDecisionReceipt(book.Id, proposalId, operationId, decision,
                proposal.PatchKind, proposal.TargetRecordId, target.Revision, targetRevisionAfter,
                authority.AuthorIdentity, authority.WorkflowRunId, authority.QuestionSetId,
                authority.AnsweredQuestionRevision, reference, decidedAt);
            using (var retain = connection.CreateCommand())
            {
                retain.Transaction = transaction;
                retain.CommandText = """
                    INSERT INTO book_canon_decisions(operation_id,proposal_id,normalized_input,receipt_json,created_utc)
                    VALUES($operation,$proposal,$input,$receipt,$created);
                    """;
                retain.Parameters.AddWithValue("$operation", operationId);
                retain.Parameters.AddWithValue("$proposal", proposalId);
                retain.Parameters.AddWithValue("$input", normalizedInput);
                retain.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt, CanonDecisionJson));
                retain.Parameters.AddWithValue("$created", decidedAt.ToString("O"));
                retain.ExecuteNonQuery();
            }
            transaction.Commit();
            return receipt;
        }
    }

    public BookCanonDecisionReceipt? FindCanonDecisionReceipt(string bookId, string operationId)
    {
        operationId = OperationId(operationId);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath, readOnly: true);
        if (!HasTable(connection, "book_canon_decisions")) return null;
        return ReadCanonDecisionByOperation(connection, null, book.Id, operationId, null, requireEquivalent: false);
    }

    /// <summary>Read-only exact-input reconciliation; absence never records or applies a decision.</summary>
    public BookCanonDecisionReceipt? FindCanonDecisionReceipt(string bookId, long proposalId,
        string operationId, string decision, BookCanonDecisionAuthority authority)
    {
        if (proposalId < 1) throw new ArgumentOutOfRangeException(nameof(proposalId));
        operationId = OperationId(operationId);
        if (decision is not ("accepted" or "rejected"))
            throw new ArgumentException("A canon decision must be accepted or rejected.", nameof(decision));
        ValidateCanonDecisionAuthority(authority);
        var book = Get(bookId);
        var normalizedInput = JsonSerializer.Serialize(new CanonDecisionRequest(book.Id, proposalId,
            decision, authority), CanonDecisionJson);
        using var connection = Open(book.DatabasePath, readOnly: true);
        if (!HasTable(connection, "book_canon_decisions")) return null;
        return ReadCanonDecisionByOperation(connection, null, book.Id, operationId,
            normalizedInput, requireEquivalent: true);
    }

    private static BookCanonSectionSnapshot ReadCanonSection(SqliteConnection connection,
        SqliteTransaction? transaction, string bookId, long sectionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id,revision,title,body,status FROM sections WHERE id=$id;";
        command.Parameters.AddWithValue("$id", sectionId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new ArgumentException("The target canon section was not found.", nameof(sectionId));
        var result = new BookCanonSectionSnapshot(bookId, reader.GetInt64(0), reader.GetInt64(1),
            reader.GetString(2), reader.GetString(3), reader.GetString(4));
        if (result.Status != "canon") throw new InvalidOperationException("Only an established canon section can use this patch workflow.");
        return result;
    }

    private static BookCanonPatchProposal? ReadCanonProposalByOperation(SqliteConnection connection,
        SqliteTransaction? transaction, string bookId, string operationId, string? normalizedInput,
        bool requireEquivalent)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CanonProposalSelect + " WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        if (requireEquivalent && !string.Equals(reader.GetString(1), normalizedInput, StringComparison.Ordinal))
            throw new InvalidOperationException("This operation ID already belongs to a different normalized canon proposal.");
        return ReadCanonProposal(reader, bookId);
    }

    private static BookCanonPatchProposal? ReadCanonProposalById(SqliteConnection connection,
        SqliteTransaction transaction, string bookId, long proposalId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CanonProposalSelect + " WHERE id=$id;";
        command.Parameters.AddWithValue("$id", proposalId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadCanonProposal(reader, bookId) : null;
    }

    private static BookCanonPatchProposal ReadCanonProposal(SqliteDataReader reader, string bookId) =>
        new(reader.GetInt64(0), bookId, reader.GetString(2), reader.GetString(3),
            "section:" + reader.GetInt64(4), reader.GetInt64(5), reader.GetString(6), reader.GetString(7),
            Preview(reader.GetString(8)), reader.GetString(9), reader.GetString(10), reader.GetString(11),
            DateTimeOffset.Parse(reader.GetString(12)), reader.IsDBNull(13) ? null : DateTimeOffset.Parse(reader.GetString(13)));

    private static string ReadOriginalBody(SqliteConnection connection, SqliteTransaction transaction, long proposalId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT original_body FROM book_canon_patch_proposals WHERE id=$id;";
        command.Parameters.AddWithValue("$id", proposalId);
        return command.ExecuteScalar() as string ?? throw new InvalidDataException("The stored canon proposal lost its target snapshot.");
    }

    private static BookCanonDecisionReceipt? ReadCanonDecisionByOperation(SqliteConnection connection,
        SqliteTransaction? transaction, string bookId, string operationId, string? normalizedInput,
        bool requireEquivalent)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT normalized_input,receipt_json FROM book_canon_decisions WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        if (requireEquivalent && !string.Equals(reader.GetString(0), normalizedInput, StringComparison.Ordinal))
            throw new InvalidOperationException("This operation ID already belongs to a different normalized canon decision.");
        var receipt = JsonSerializer.Deserialize<BookCanonDecisionReceipt>(reader.GetString(1), CanonDecisionJson)
            ?? throw new InvalidDataException("The stored canon decision receipt is missing.");
        if (receipt.BookId != bookId || receipt.OperationId != operationId)
            throw new InvalidDataException("The canon decision receipt identity does not match its operation.");
        return receipt;
    }

    private static void ValidateCanonDecisionAuthority(BookCanonDecisionAuthority authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!string.Equals(authority.AuthorIdentity, "owner", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Canon decisions require the host-authenticated owner identity.");
        try { _ = OperationId(authority.WorkflowRunId); }
        catch (ArgumentException error)
        {
            throw new ArgumentException("The canon decision requires a bounded Engine workflow run identity.", error);
        }
        if (!Guid.TryParseExact(authority.QuestionSetId, "N", out _))
            throw new ArgumentException("The canon decision requires the Engine question-set identity.");
        if (authority.AnsweredQuestionRevision != 2)
            throw new ArgumentException("The canon decision requires the exact committed answer revision.");
    }

    private static CanonPatchRequest NormalizeCanonPatchRequest(string bookId, long targetSectionId,
        long expectedTargetRevision, string proposalTitle, string replacementTitle, string replacementBody)
    {
        if (targetSectionId < 1) throw new ArgumentOutOfRangeException(nameof(targetSectionId));
        if (expectedTargetRevision < 1) throw new ArgumentOutOfRangeException(nameof(expectedTargetRevision));
        proposalTitle = NormalizeText(proposalTitle, 160, "canon proposal title");
        replacementTitle = NormalizeText(replacementTitle, 200, "replacement section title");
        replacementBody = NormalizeText(replacementBody, 16_000, "replacement section body", preserveLines: true);
        return new(bookId, targetSectionId, expectedTargetRevision,
            proposalTitle, replacementTitle, replacementBody);
    }

    private static long ParseSectionRecordId(string targetRecordId)
    {
        if (!targetRecordId.StartsWith("section:", StringComparison.Ordinal) ||
            !long.TryParse(targetRecordId.AsSpan("section:".Length), out var id) || id < 1)
            throw new InvalidDataException("The stored canon patch target is invalid.");
        return id;
    }

    private static bool HasTable(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$table);";
        command.Parameters.AddWithValue("$table", table);
        return Convert.ToInt32(command.ExecuteScalar()) == 1;
    }

    private static void EnsureCanonDecisionSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS book_canon_patch_proposals(
                id INTEGER PRIMARY KEY,operation_id TEXT NOT NULL UNIQUE,request_json TEXT NOT NULL,
                patch_kind TEXT NOT NULL,target_section_id INTEGER NOT NULL REFERENCES sections(id),
                expected_target_revision INTEGER NOT NULL,proposal_title TEXT NOT NULL,
                original_title TEXT NOT NULL,original_body TEXT NOT NULL,replacement_title TEXT NOT NULL,
                replacement_body TEXT NOT NULL,state TEXT NOT NULL,created_utc TEXT NOT NULL,decided_utc TEXT NULL);
            CREATE TABLE IF NOT EXISTS book_canon_decisions(
                operation_id TEXT PRIMARY KEY,proposal_id INTEGER NOT NULL UNIQUE REFERENCES book_canon_patch_proposals(id),
                normalized_input TEXT NOT NULL,receipt_json TEXT NOT NULL,created_utc TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    private static string Preview(string value) => value.Length <= 1_000 ? value : value[..1_000] + "…";

    private const string CanonProposalSelect = """
        SELECT id,request_json,operation_id,patch_kind,target_section_id,expected_target_revision,
               proposal_title,original_title,original_body,replacement_title,replacement_body,state,
               created_utc,decided_utc
        FROM book_canon_patch_proposals
        """;

    private sealed record CanonPatchRequest(string BookId, long TargetSectionId, long ExpectedTargetRevision,
        string ProposalTitle, string ReplacementTitle, string ReplacementBody);
    private sealed record CanonDecisionRequest(string BookId, long ProposalId, string Decision,
        BookCanonDecisionAuthority Authority);
}
