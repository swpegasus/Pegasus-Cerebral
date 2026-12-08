using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookWorkflowContextSource(string Id, long? Revision, string Content);
public sealed record BookWorkflowContextBinding(string BookId, long ChapterId, int MaximumUtf8Bytes,
    IReadOnlyList<string> RecordIds, IReadOnlyList<BookWorkflowContextSource> Sources);

public sealed partial class BookLibrary
{
    // This manifest is execution data, not an approval. Exact source text also binds legacy
    // rows without revisions; a changed Bible or adjoining chapter invalidates a prepared write.
    public BookWorkflowContextBinding PrepareWorkflowContext(string bookId, long chapterId,
        IReadOnlyList<string> recordIds, int maximumUtf8Bytes = 24576)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection); EnsureProductionSchema(connection);
        EnsureStorySchema(connection); EnsureAudienceSchema(connection);
        using var transaction = connection.BeginTransaction();
        return ReadWorkflowContext(connection, transaction, bookId, chapterId, recordIds, maximumUtf8Bytes);
    }

    private static BookWorkflowContextBinding ReadWorkflowContext(SqliteConnection connection,
        SqliteTransaction transaction, string bookId, long chapterId, IReadOnlyList<string> recordIds,
        int maximumUtf8Bytes)
    {
        if (chapterId < 1) throw new ArgumentOutOfRangeException(nameof(chapterId));
        if (maximumUtf8Bytes is < 1024 or > 49152)
            throw new ArgumentOutOfRangeException(nameof(maximumUtf8Bytes));
        if (recordIds is null || recordIds.Count > 16 || recordIds.Any(string.IsNullOrWhiteSpace) ||
            recordIds.Distinct(StringComparer.Ordinal).Count() != recordIds.Count)
            throw new ArgumentException("Select up to 16 distinct exact Bible record IDs.");
        using (var identity = connection.CreateCommand())
        {
            identity.Transaction = transaction;
            identity.CommandText = "SELECT COUNT(*) FROM books WHERE id=$book;";
            identity.Parameters.AddWithValue("$book", bookId);
            if (Convert.ToInt32(identity.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("The context belongs to a different Book Bible.");
        }
        using var chapter = connection.CreateCommand(); chapter.Transaction = transaction;
        chapter.CommandText = "SELECT number,revision FROM chapters WHERE id=$id;";
        chapter.Parameters.AddWithValue("$id", chapterId);
        int number; long revision;
        using (var row = chapter.ExecuteReader())
        {
            if (!row.Read()) throw new ArgumentException("The planned chapter was not found.");
            number = row.GetInt32(0); revision = row.GetInt64(1);
        }
        var sources = new List<BookWorkflowContextSource>();
        Add("chapter", revision, """
            SELECT c.id,c.number,c.title,c.summary,c.revision,w.target_words,w.status
            FROM chapters c JOIN chapter_workflows w ON w.chapter_id=c.id WHERE c.id=$id;
            """, ("$id", chapterId));
        Add("scenes", null, """
            SELECT id,sequence,title,purpose,target_words,status FROM chapter_scenes
            WHERE chapter_id=$id ORDER BY sequence,id;
            """, ("$id", chapterId));
        sources.Add(new("audience", null, JsonSerializer.Serialize(ReadAudience(connection, bookId, transaction))));
        Add("story", null, "SELECT premise,genre,tone,themes_json,ending_direction FROM story_plan WHERE id=1;");
        Add("chapter-beats", null, """
            SELECT b.id,b.title,b.kind,b.summary,b.sequence,b.intensity,
                a.id AS arc_id,a.title AS arc_title,a.kind AS arc_kind,a.summary AS arc_summary,
                x.state,x.note,x.revision AS assignment_revision
            FROM story_beats b JOIN story_arcs a ON a.id=b.arc_id
            LEFT JOIN story_beat_assignments x ON x.beat_id=b.id
            WHERE b.status='active' AND a.status='active'
                AND (x.chapter_number=$number OR (x.beat_id IS NULL AND b.chapter_hint=$number))
            ORDER BY a.sequence,a.id,b.sequence,b.id;
            """, ("$number", number));
        Add("previous-ending", null, """
            SELECT p.id,p.scene_id,p.content,p.revision FROM chapter_passages p
            JOIN chapters c ON c.id=p.chapter_id
            WHERE c.number=$number AND p.status='active' ORDER BY p.position DESC,p.id DESC LIMIT 1;
            """, ("$number", number - 1));
        Add("current-ending", null, """
            SELECT id,scene_id,content,revision FROM chapter_passages
            WHERE chapter_id=$id AND status='active' ORDER BY position DESC,id DESC LIMIT 1;
            """, ("$id", chapterId));
        Add("next-chapter", null, """
            SELECT id,number,title,summary,revision FROM chapters WHERE number=$number;
            """, ("$number", number + 1));
        foreach (var recordId in recordIds.Order(StringComparer.Ordinal))
        {
            var parts = recordId.Split(':');
            if (parts.Length != 2 || !long.TryParse(parts[1], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var id) || id < 1)
                throw new ArgumentException("Bible context requires an exact kind:positive-number record ID.");
            var sql = parts[0] switch
            {
                "entity" => "SELECT id,kind,name,notes,revision FROM entities WHERE id=$id AND status='canon';",
                "section" => "SELECT id,entity_id,section_key,title,body,keywords,revision FROM sections WHERE id=$id AND status='canon';",
                "plot" => "SELECT id,title,summary,sequence,status,revision FROM plot_points WHERE id=$id;",
                "timeline" => "SELECT id,title,summary,sequence,revision FROM timeline_events WHERE id=$id AND status='canon';",
                "lexicon" => "SELECT id,term,kind,definition,aliases_json,entity_id,updated_utc FROM book_lexicon WHERE id=$id AND status='active';",
                _ => throw new ArgumentException("Unsupported Bible context record kind.")
            };
            var exact = Query(sql, ("$id", id));
            if (exact == "[]") throw new InvalidOperationException($"Selected Bible record {recordId} is unavailable.");
            sources.Add(new(recordId, null, exact));
            if (parts[0] == "entity")
                Add(recordId + "/sections", null, """
                    SELECT id,section_key,title,body,keywords,revision FROM sections
                    WHERE entity_id=$id AND status='canon' ORDER BY section_key,id;
                    """, ("$id", id));
        }
        var binding = new BookWorkflowContextBinding(bookId, chapterId, maximumUtf8Bytes,
            recordIds.Order(StringComparer.Ordinal).ToArray(), sources);
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(binding)) > maximumUtf8Bytes)
            throw new InvalidOperationException("Selected Books context exceeds its byte budget. Select fewer exact sections or increase the configured budget; required text was not clipped.");
        return binding;

        void Add(string id, long? sourceRevision, string sql, params (string Key, object Value)[] parameters)
            => sources.Add(new(id, sourceRevision, Query(sql, parameters)));

        string Query(string sql, params (string Key, object Value)[] parameters)
        {
            using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Key, parameter.Value);
            using var reader = command.ExecuteReader();
            var rows = new List<Dictionary<string, object?>>();
            var bytes = 0;
            while (reader.Read())
            {
                if (rows.Count == 128) throw new InvalidOperationException("Selected Books context has too many records. Select a narrower set of Bible sections.");
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++)
                    row.Add(reader.GetName(i), reader.IsDBNull(i) ? null : reader.GetValue(i));
                bytes += Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(row));
                if (bytes > maximumUtf8Bytes)
                    throw new InvalidOperationException("A required Books context source exceeds its byte budget; no partial source was returned.");
                rows.Add(row);
            }
            return JsonSerializer.Serialize(rows);
        }
    }

    private static void ValidateWorkflowContext(SqliteConnection connection, SqliteTransaction transaction,
        BookWorkflowContextBinding binding)
    {
        var current = ReadWorkflowContext(connection, transaction, binding.BookId, binding.ChapterId,
            binding.RecordIds, binding.MaximumUtf8Bytes);
        if (!string.Equals(JsonSerializer.Serialize(current), JsonSerializer.Serialize(binding), StringComparison.Ordinal))
            throw new BookWorkflowConflictException("The chapter context changed after preparation. Prepare again before writing or reviewing.");
    }
}
