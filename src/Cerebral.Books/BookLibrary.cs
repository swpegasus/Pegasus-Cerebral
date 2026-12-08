using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookSummary(string Id, string Title, string DatabasePath, string? ProjectId, string? ProjectPath);
public sealed record BookEntry(string Id, string Kind, string Title, string? Detail, string Status, long? ChapterId = null);
public sealed record BookInspection(BookSummary Book, IReadOnlyList<BookEntry> Entries);
public sealed record BookLibraryStatus(string Directory, int BookCount);
public sealed record BookProposal(long Id, string BookId, string Title, string Body, string State, string? TargetId,
    DateTimeOffset CreatedAt, DateTimeOffset? DecidedAt);
public sealed record BookContextResult(string BookId, string Focus, string Lane, string Content, int Utf8Bytes,
    IReadOnlyList<string> RecordIds, bool Truncated);

/// <summary>Owns one portable BookBible.db per book, independently of Cortex and replaceable program output.</summary>
public sealed partial class BookLibrary(string dataDirectory)
{
    private const int MaximumBooks = 500;
    private const int MaximumEntryText = 256_000;
    private readonly string booksDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "Books");

    public string BooksDirectory => booksDirectory;
    public BookLibraryStatus Status() => new(booksDirectory, List().Count);

    public BookSummary Create(string title, string? projectId, string? projectPath,
        BookAudienceConfiguration? audience = null)
    {
        title = NormalizeText(title, 120, "book title");
        if (projectId is { Length: > 100 } || projectId?.Contains('\0') == true) throw new ArgumentException("Project ID is invalid.");
        if (projectPath?.Contains('\0') == true) throw new ArgumentException("Project path is invalid.");
        // Validate the optional profile before allocating a book ID or touching the filesystem.
        var normalizedAudience = audience is null ? null : NormalizeAudience(audience);
        Directory.CreateDirectory(booksDirectory);
        if (List().Count >= MaximumBooks) throw new InvalidOperationException($"The Book library limit is {MaximumBooks} books.");
        var id = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(booksDirectory, id);
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "BookBible.db");
        try
        {
            // A failed first-time initialization must be removable immediately on Windows.
            using var connection = Open(databasePath, pooling: false);
            InitializeSchema(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO books (id,title,project_id,project_path,created_utc,updated_utc)
                VALUES ($id,$title,$projectId,$projectPath,$now,$now);
                """;
            var now = DateTimeOffset.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$projectId", (object?)projectId ?? DBNull.Value);
            command.Parameters.AddWithValue("$projectPath", (object?)projectPath ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", now);
            command.ExecuteNonQuery();
            if (normalizedAudience is not null)
            {
                EnsureAudienceSchema(connection);
                WriteAudience(connection, id, normalizedAudience);
            }
            return new(id, title, databasePath, projectId, projectPath);
        }
        catch
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
            throw;
        }
    }

    public IReadOnlyList<BookSummary> List()
    {
        if (!Directory.Exists(booksDirectory)) return [];
        var result = new List<BookSummary>();
        foreach (var directory in Directory.EnumerateDirectories(booksDirectory).Take(MaximumBooks))
        {
            var id = Path.GetFileName(directory);
            if (!ValidBookId(id) || IsLink(directory)) continue;
            var databasePath = Path.Combine(directory, "BookBible.db");
            try { result.Add(ReadSummary(databasePath, id)); }
            catch (Exception ex) when (ex is IOException or SqliteException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return result.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public BookInspection Inspect(string id)
    {
        var book = Get(id);
        using var connection = Open(book.DatabasePath);
        EnsureStorySchema(connection);
        EnsureAudienceSchema(connection);
        var entries = new List<BookEntry>();
        var audience = ReadAudience(connection, id);
        entries.Add(new("audience:1", "audience", audience.Configured
                ? $"Readers {audience.MinimumReaderAge}-{(audience.MaximumReaderAge >= 120 ? "adult" : audience.MaximumReaderAge)} · {audience.ReadingComplexity}"
                : "Audience profile not configured",
            $"Vocabulary {audience.VocabularyComplexity}/5 · sentences {audience.SentenceComplexity}/5 · dialogue {audience.DialogueRichness}/5 · description {audience.DescriptiveRichness}/5 · concepts {audience.ConceptualDepth}/5 · {audience.ContentMaturity}",
            audience.Configured ? "configured" : "default"));
        Read(entries, connection, "Story", "SELECT 'story:1','story','Story architecture',premise,'active' FROM story_plan WHERE id=1;");
        Read(entries, connection, "Story arc", "SELECT 'arc:'||id,'story arc',title,summary,status FROM story_arcs ORDER BY sequence,id LIMIT 500;");
        Read(entries, connection, "Story beat", "SELECT 'beat:'||id,'story beat',title,summary,status FROM story_beats ORDER BY sequence,id LIMIT 500;");
        Read(entries, connection, "Beat assignment", """
            SELECT 'assignment:'||x.beat_id,'beat assignment',b.title||' → chapter '||x.chapter_number,
                   COALESCE(x.note,''),x.state
            FROM story_beat_assignments x JOIN story_beats b ON b.id=x.beat_id
            ORDER BY x.chapter_number,b.sequence,b.id LIMIT 500;
            """);
        Read(entries, connection, "Lexicon", "SELECT 'lexicon:'||id,'lexicon '||kind,term,definition,status FROM book_lexicon ORDER BY kind,normalized_term LIMIT 500;");
        Read(entries, connection, "Entity", "SELECT 'entity:'||id,kind,name,notes,status FROM entities ORDER BY kind,name LIMIT 500;");
        Read(entries, connection, "Section", """
            SELECT 'section:'||s.id,'section',COALESCE(e.name||' · ','')||s.title,s.body,s.status
            FROM sections s LEFT JOIN entities e ON e.id=s.entity_id ORDER BY COALESCE(e.name,''),s.section_key LIMIT 500;
            """);
        Read(entries, connection, "Plot point", "SELECT 'plot:'||id,'plot point',title,summary,status FROM plot_points ORDER BY sequence,title LIMIT 500;");
        Read(entries, connection, "Chapter", "SELECT 'chapter:'||id,'chapter',printf('%d. %s',number,title),summary,status FROM chapters ORDER BY number LIMIT 500;");
        Read(entries, connection, "Timeline", "SELECT 'timeline:'||id,'timeline',title,summary,status FROM timeline_events ORDER BY sequence,title LIMIT 500;");
        Read(entries, connection, "Proposal", "SELECT 'proposal:'||id,'proposal',title,body,state FROM proposals ORDER BY created_utc DESC LIMIT 500;");
        Read(entries, connection, "Chapter rebuild", """
            SELECT 'rebuild:'||r.id,'chapter rebuild',printf('Chapter %d · %s',c.number,c.title),r.reason,r.state
            FROM chapter_rebuilds r JOIN chapters c ON c.id=r.chapter_id ORDER BY r.created_utc DESC LIMIT 500;
            """);
        return new(book, entries);
    }

    public BookProposal Propose(string bookId, string title, string body, string? targetId)
    {
        title = NormalizeText(title, 160, "proposal title");
        body = NormalizeText(body, 64_000, "proposal body", preserveLines: true);
        var (targetKind, targetNumber) = ParseRecordId(targetId, allowEmpty: true);
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO proposals(title,body,target_kind,target_id,state,created_utc)
            VALUES($title,$body,$kind,$target,'pending',$now);
            SELECT last_insert_rowid();
            """;
        var now = DateTimeOffset.UtcNow;
        command.Parameters.AddWithValue("$title", title); command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$kind", (object?)targetKind ?? DBNull.Value);
        command.Parameters.AddWithValue("$target", targetNumber is null ? DBNull.Value : targetNumber.Value);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        var id = (long)(command.ExecuteScalar() ?? throw new IOException("Proposal ID was not returned."));
        return new(id, bookId, title, body, "pending", targetId, now, null);
    }

    public BookProposal DecideProposal(string bookId, long proposalId, string decision)
    {
        if (proposalId < 1) throw new ArgumentOutOfRangeException(nameof(proposalId));
        if (decision is not ("accepted" or "rejected")) throw new ArgumentException("Decision must be accepted or rejected.");
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        using var transaction = connection.BeginTransaction();
        using var update = connection.CreateCommand(); update.Transaction = transaction;
        update.CommandText = "UPDATE proposals SET state=$state,decided_utc=$now WHERE id=$id AND state='pending';";
        var now = DateTimeOffset.UtcNow; update.Parameters.AddWithValue("$state", decision); update.Parameters.AddWithValue("$now", now.ToString("O")); update.Parameters.AddWithValue("$id", proposalId);
        if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("The proposal is missing or was already decided.");
        using var read = connection.CreateCommand(); read.Transaction = transaction;
        read.CommandText = "SELECT title,body,state,target_kind,target_id,created_utc,decided_utc FROM proposals WHERE id=$id;"; read.Parameters.AddWithValue("$id", proposalId);
        using var reader = read.ExecuteReader(); if (!reader.Read()) throw new InvalidDataException("The decided proposal disappeared.");
        var result = new BookProposal(proposalId, bookId, reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) || reader.IsDBNull(4) ? null : reader.GetString(3) + ":" + reader.GetInt64(4),
            DateTimeOffset.Parse(reader.GetString(5)), DateTimeOffset.Parse(reader.GetString(6)));
        reader.Close(); transaction.Commit(); return result;
    }

    public BookContextResult AssembleContext(string bookId, string focus, string lane, IReadOnlyList<string> recordIds, int maximumUtf8Bytes)
    {
        focus = NormalizeText(focus, 4_000, "scene focus", preserveLines: true);
        if (lane is not ("personality" or "situation" or "general")) throw new ArgumentException("Context lane must be personality, situation, or general.");
        if (recordIds.Count > 8) throw new ArgumentException("Select at most eight Book Bible record IDs per context request.");
        var book = Get(bookId); var selected = recordIds.Distinct(StringComparer.Ordinal).ToArray();
        var pieces = new List<(string Id, string Title, string Body)>();
        using var connection = Open(book.DatabasePath, readOnly: true);
        foreach (var recordId in selected)
        {
            var (kind, id) = ParseRecordId(recordId);
            ReadContextPiece(connection, pieces, kind!, id!.Value, lane);
        }
        if (pieces.Count == 0) ReadFocusedSections(connection, pieces, focus, lane);
        ReadLexiconMatches(connection, pieces, focus, lane);
        var audience = AudienceGuidance(connection, bookId);
        var header = $"Book Bible reference for {book.Title}. Lane={lane}. Focus={focus}\n{audience}\nCanonical records are included by focus. Accepted proposals remain source decisions and appear only when selected by exact proposal ID.\n";
        var builder = new StringBuilder(header); var used = new List<string>(); var truncated = false;
        foreach (var piece in pieces.DistinctBy(x => x.Id).Take(32))
        {
            var block = $"\n[{piece.Id}] {Clean(piece.Title)}\n{Clean(piece.Body)}\n";
            var remaining = maximumUtf8Bytes - Encoding.UTF8.GetByteCount(builder.ToString());
            if (remaining <= 0) { truncated = true; break; }
            var bounded = BoundUtf8(block, remaining);
            builder.Append(bounded); used.Add(piece.Id);
            if (bounded.Length != block.Length) { truncated = true; break; }
        }
        var content = builder.ToString();
        return new(bookId, focus, lane, content, Encoding.UTF8.GetByteCount(content), used, truncated);
    }

    private BookSummary Get(string id)
    {
        if (!ValidBookId(id)) throw new ArgumentException("Book ID is invalid.");
        var directory = Path.Combine(booksDirectory, id); var database = Path.Combine(directory, "BookBible.db");
        if (!Directory.Exists(directory) || !File.Exists(database)) throw new ArgumentException("Book not found.");
        if (IsLink(directory) || IsLink(database)) throw new IOException("Book Bible paths cannot traverse links.");
        return ReadSummary(database, id);
    }

    private static BookSummary ReadSummary(string databasePath, string expectedId)
    {
        using var connection = Open(databasePath, readOnly: true); using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,title,project_id,project_path FROM books LIMIT 1;"; using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != expectedId) throw new InvalidDataException("Book identity does not match its directory.");
        return new(expectedId, reader.GetString(1), databasePath, reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    private static void Read(List<BookEntry> target, SqliteConnection connection, string fallbackKind, string sql)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql; using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var kind = reader.IsDBNull(1) ? fallbackKind : reader.GetString(1);
            long? chapterId = kind == "chapter" && id.StartsWith("chapter:", StringComparison.Ordinal) &&
                long.TryParse(id.AsSpan("chapter:".Length), out var parsedChapterId) ? parsedChapterId : null;
            target.Add(new(id, kind, reader.GetString(2),
                reader.IsDBNull(3) ? null : Limit(reader.GetString(3), MaximumEntryText), reader.GetString(4), chapterId));
        }
    }

    private static void ReadContextPiece(SqliteConnection connection, List<(string Id, string Title, string Body)> target, string kind, long id, string lane)
    {
        using var command = connection.CreateCommand(); command.Parameters.AddWithValue("$id", id);
        command.CommandText = kind switch
        {
            "entity" => "SELECT 'entity:'||id,kind||': '||name,COALESCE(notes,'') FROM entities WHERE id=$id AND status='canon';",
            "section" => "SELECT 'section:'||s.id,COALESCE(e.name||' · ','')||s.title,s.body FROM sections s LEFT JOIN entities e ON e.id=s.entity_id WHERE s.id=$id AND s.status='canon';",
            "plot" => "SELECT 'plot:'||id,title,COALESCE(summary,'') FROM plot_points WHERE id=$id AND status IN ('canon','accepted');",
            "chapter" => "SELECT 'chapter:'||id,title,COALESCE(summary,'') FROM chapters WHERE id=$id AND status IN ('canon','accepted','draft');",
            "timeline" => "SELECT 'timeline:'||id,title,COALESCE(summary,'') FROM timeline_events WHERE id=$id AND status='canon';",
            "proposal" => "SELECT 'proposal:'||id,title,body FROM proposals WHERE id=$id AND state='accepted';",
            "arc" => "SELECT 'arc:'||id,kind||': '||title,summary FROM story_arcs WHERE id=$id AND status='active';",
            "beat" => "SELECT 'beat:'||id,kind||': '||title,summary FROM story_beats WHERE id=$id AND status='active';",
            "lexicon" => "SELECT 'lexicon:'||id,kind||': '||term,definition FROM book_lexicon WHERE id=$id AND status='active';",
            "assignment" => "SELECT 'assignment:'||x.beat_id,'beat assignment',b.title||' is '||x.state||' in chapter '||x.chapter_number||'. '||COALESCE(x.note,'') FROM story_beat_assignments x JOIN story_beats b ON b.id=x.beat_id WHERE x.beat_id=$id;",
            "rebuild" => "SELECT 'rebuild:'||r.id,'chapter rebuild',printf('Chapter %d is %s. %s',c.number,r.state,r.reason) FROM chapter_rebuilds r JOIN chapters c ON c.id=r.chapter_id WHERE r.id=$id;",
            _ => throw new ArgumentException("Unknown Book Bible record kind.")
        };
        using var reader = command.ExecuteReader();
        if (reader.Read()) target.Add((reader.GetString(0), reader.GetString(1), Limit(reader.GetString(2), MaximumEntryText)));
        if (kind == "entity")
        {
            reader.Close(); using var sections = connection.CreateCommand(); sections.Parameters.AddWithValue("$id", id);
            sections.CommandText = lane == "personality"
                ? "SELECT 'section:'||id,title,body FROM sections WHERE entity_id=$id AND status='canon' AND (section_key LIKE '%person%' OR section_key LIKE '%trait%' OR section_key LIKE '%baseline%') ORDER BY section_key LIMIT 16;"
                : "SELECT 'section:'||id,title,body FROM sections WHERE entity_id=$id AND status='canon' ORDER BY section_key LIMIT 16;";
            using var rows = sections.ExecuteReader(); while (rows.Read()) target.Add((rows.GetString(0), rows.GetString(1), Limit(rows.GetString(2), MaximumEntryText)));
        }
    }

    private static void ReadFocusedSections(SqliteConnection connection, List<(string Id, string Title, string Body)> target, string focus, string lane)
    {
        var terms = Regex.Matches(focus, @"[\p{L}\p{N}]{3,}").Select(x => x.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
        using var command = connection.CreateCommand();
        var filters = new List<string>();
        for (var i = 0; i < terms.Length; i++) { filters.Add($"(s.title LIKE $q{i} OR s.keywords LIKE $q{i} OR e.name LIKE $q{i})"); command.Parameters.AddWithValue($"$q{i}", "%" + terms[i] + "%"); }
        var laneFilter = lane == "personality" ? " AND (s.section_key LIKE '%person%' OR s.section_key LIKE '%trait%' OR s.section_key LIKE '%baseline%')" : "";
        command.CommandText = "SELECT 'section:'||s.id,COALESCE(e.name||' · ','')||s.title,s.body FROM sections s LEFT JOIN entities e ON e.id=s.entity_id WHERE s.status='canon'" + laneFilter +
            (filters.Count == 0 ? "" : " AND (" + string.Join(" OR ", filters) + ")") + " ORDER BY s.updated_utc DESC LIMIT 16;";
        using var reader = command.ExecuteReader(); while (reader.Read()) target.Add((reader.GetString(0), reader.GetString(1), Limit(reader.GetString(2), MaximumEntryText)));
    }

    private static void ReadAcceptedProposals(SqliteConnection connection, List<(string Id, string Title, string Body)> target, string focus)
    {
        var terms = Regex.Matches(focus, @"[\p{L}\p{N}]{3,}").Select(x => x.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
        if (terms.Length == 0) return;
        using var command = connection.CreateCommand();
        var filters = new List<string>();
        for (var index = 0; index < terms.Length; index++)
        {
            filters.Add($"(title LIKE $proposal{index} OR body LIKE $proposal{index})");
            command.Parameters.AddWithValue($"$proposal{index}", "%" + terms[index] + "%");
        }
        command.CommandText = "SELECT 'proposal:'||id,title,body FROM proposals WHERE state='accepted' AND (" +
            string.Join(" OR ", filters) + ") ORDER BY decided_utc DESC LIMIT 8;";
        using var reader = command.ExecuteReader(); while (reader.Read()) target.Add((reader.GetString(0), reader.GetString(1), Limit(reader.GetString(2), MaximumEntryText)));
    }

    private static (string? Kind, long? Id) ParseRecordId(string? value, bool allowEmpty = false)
    {
        if (allowEmpty && string.IsNullOrWhiteSpace(value)) return (null, null);
        var parts = value?.Split(':', 2) ?? []; if (parts.Length != 2 || !long.TryParse(parts[1], out var id) || id < 1 || parts[0] is not ("entity" or "section" or "plot" or "chapter" or "timeline" or "proposal" or "arc" or "beat" or "lexicon" or "assignment" or "rebuild"))
            throw new ArgumentException("Book record IDs use a returned kind:number value.");
        return (parts[0], id);
    }

    private static SqliteConnection Open(string path, bool readOnly = false, bool pooling = true)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate, Pooling = pooling, DefaultTimeout = 5 }.ConnectionString);
        connection.Open(); using var setup = connection.CreateCommand(); setup.CommandText = readOnly ? "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;" : "PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;"; setup.ExecuteNonQuery(); return connection;
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand(); command.CommandText = """
            CREATE TABLE schema_info(version INTEGER NOT NULL); INSERT INTO schema_info(version) VALUES(1);
            CREATE TABLE books(id TEXT PRIMARY KEY,title TEXT NOT NULL,project_id TEXT NULL,project_path TEXT NULL,created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL);
            CREATE TABLE entities(id INTEGER PRIMARY KEY,kind TEXT NOT NULL,name TEXT NOT NULL,status TEXT NOT NULL DEFAULT 'canon',notes TEXT NULL,revision INTEGER NOT NULL DEFAULT 1,created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL);
            CREATE INDEX ix_entities_kind_name ON entities(kind,name);
            CREATE TABLE sections(id INTEGER PRIMARY KEY,entity_id INTEGER NULL REFERENCES entities(id) ON DELETE CASCADE,section_key TEXT NOT NULL,title TEXT NOT NULL,body TEXT NOT NULL,status TEXT NOT NULL DEFAULT 'canon',keywords TEXT NULL,revision INTEGER NOT NULL DEFAULT 1,created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL);
            CREATE INDEX ix_sections_entity_key ON sections(entity_id,section_key);
            CREATE TABLE relationships(id INTEGER PRIMARY KEY,from_entity_id INTEGER NOT NULL REFERENCES entities(id),to_entity_id INTEGER NOT NULL REFERENCES entities(id),kind TEXT NOT NULL,notes TEXT NULL,status TEXT NOT NULL DEFAULT 'canon',revision INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE plot_points(id INTEGER PRIMARY KEY,title TEXT NOT NULL,summary TEXT NULL,sequence REAL NOT NULL DEFAULT 0,status TEXT NOT NULL DEFAULT 'draft',revision INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE chapters(id INTEGER PRIMARY KEY,number INTEGER NOT NULL,title TEXT NOT NULL,summary TEXT NULL,manuscript TEXT NULL,status TEXT NOT NULL DEFAULT 'draft',revision INTEGER NOT NULL DEFAULT 1);
            CREATE UNIQUE INDEX ix_chapters_number ON chapters(number);
            CREATE TABLE timeline_events(id INTEGER PRIMARY KEY,title TEXT NOT NULL,summary TEXT NULL,sequence REAL NOT NULL DEFAULT 0,status TEXT NOT NULL DEFAULT 'canon',revision INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE proposals(id INTEGER PRIMARY KEY,title TEXT NOT NULL,body TEXT NOT NULL,target_kind TEXT NULL,target_id INTEGER NULL,state TEXT NOT NULL DEFAULT 'pending',created_utc TEXT NOT NULL,decided_utc TEXT NULL);
            """; command.ExecuteNonQuery(); EnsureStorySchema(connection); EnsureAudienceSchema(connection);
    }

    private static string NormalizeText(string value, int maximum, string label, bool preserveLines = false)
    {
        if (value is null || value.Contains('\0')) throw new ArgumentException($"The {label} is invalid.");
        var text = preserveLines ? value.Replace("\r\n", "\n", StringComparison.Ordinal).Trim() : string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length is < 1 || text.Length > maximum || text.Any(c => char.IsControl(c) && c is not '\n' and not '\t')) throw new ArgumentException($"The {label} must contain 1-{maximum:N0} valid characters.");
        return text;
    }
    private static string Clean(string value) => value.Replace("\0", "", StringComparison.Ordinal).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    private static string Limit(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];
    private static bool ValidBookId(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigit) && value.All(c => !char.IsLetter(c) || char.IsLower(c));
    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static string BoundUtf8(string value, int maximum)
    {
        if (maximum <= 0) return ""; if (Encoding.UTF8.GetByteCount(value) <= maximum) return value;
        var length = Math.Min(value.Length, maximum); while (length > 0 && Encoding.UTF8.GetByteCount(value.AsSpan(0, length)) > maximum) length--;
        if (length > 0 && length < value.Length && char.IsHighSurrogate(value[length - 1])) length--; return value[..length];
    }
}
