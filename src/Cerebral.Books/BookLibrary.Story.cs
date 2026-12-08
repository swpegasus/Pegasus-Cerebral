using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookStoryPlan(string BookId, string Premise, string Genre, string Tone,
    IReadOnlyList<string> Themes, string EndingDirection, IReadOnlyList<BookStoryArc> Arcs,
    DateTimeOffset CreatedAt);
public sealed record BookStoryArc(long Id, string Title, string Kind, string Summary, double Sequence,
    IReadOnlyList<BookStoryBeat> Beats);
public sealed record BookStoryBeat(long Id, long ArcId, string Title, string Kind, string Summary,
    double Sequence, int Intensity, int? ChapterHint);
public sealed record BookStoryOutlineWindow(string BookId, int ArcCount, int StartArc,
    int ReturnedArcs, int? NextArc, string Content, int Utf8Bytes, bool Truncated);
public sealed record BookLexiconEntry(long Id, string Term, string Kind, string Definition,
    IReadOnlyList<string> Aliases, string? EntityRecordId, DateTimeOffset UpdatedAt);
public sealed record BookEntityRecord(long Id, string Kind, string Name, string? Notes, string Status);
public sealed record BookSectionRecord(long Id, string? EntityRecordId, string SectionKey, string Title,
    string Body, IReadOnlyList<string> Keywords, string Status);

public sealed partial class BookLibrary
{
    public BookStoryPlan? StoryPlan(string bookId)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureStorySchema(connection);
        return ReadStoryPlan(connection, bookId);
    }

    public BookStoryOutlineWindow StoryOutline(string bookId, int startArc = 1, int arcCount = 2,
        int maximumUtf8Bytes = 7 * 1024)
    {
        if (startArc < 1) throw new ArgumentOutOfRangeException(nameof(startArc));
        arcCount = Math.Clamp(arcCount, 1, 4); maximumUtf8Bytes = Math.Clamp(maximumUtf8Bytes, 2048, 7 * 1024);
        var plan = StoryPlan(bookId) ?? throw new InvalidOperationException("This book has no selected story architecture.");
        var selected = plan.Arcs.Skip(startArc - 1).Take(arcCount).ToArray();
        var builder = new StringBuilder(); var truncated = false;
        builder.AppendLine("Selected story architecture for this book:");
        builder.Append("Premise: ").AppendLine(ClipUtf8Inline(plan.Premise, 800));
        builder.Append("Ending direction: ").AppendLine(ClipUtf8Inline(plan.EndingDirection, 800));
        builder.Append("Genre/tone: ").Append(plan.Genre).Append(" / ").AppendLine(ClipUtf8Inline(plan.Tone, 400));
        var remaining = maximumUtf8Bytes - Encoding.UTF8.GetByteCount(builder.ToString());
        var perArcBudget = selected.Length == 0 ? remaining : Math.Max(512, remaining / selected.Length);
        foreach (var arc in selected)
        {
            var block = new StringBuilder();
            block.Append("Arc ").Append(arc.Id).Append(" — ").Append(arc.Title).Append(" (").Append(arc.Kind).AppendLine(")");
            block.Append("Purpose: ").AppendLine(ClipUtf8Inline(arc.Summary, Math.Max(160, perArcBudget / 4)));
            foreach (var beat in arc.Beats)
                block.Append("- ").Append(beat.Title).Append(" [").Append(beat.Kind).Append(", intensity ").Append(beat.Intensity)
                    .Append(beat.ChapterHint is null ? "" : $", original hint {beat.ChapterHint}").Append("]: ")
                    .AppendLine(ClipUtf8Inline(beat.Summary, Math.Max(120, perArcBudget / Math.Max(6, arc.Beats.Count + 2))));
            block.AppendLine();
            var bounded = BoundUtf8(block.ToString(), Math.Min(perArcBudget, maximumUtf8Bytes - Encoding.UTF8.GetByteCount(builder.ToString())));
            builder.Append(bounded); if (bounded.Length != block.Length) truncated = true;
        }
        var content = builder.ToString().Trim();
        var nextArc = startArc + selected.Length <= plan.Arcs.Count ? startArc + selected.Length : (int?)null;
        return new(bookId, plan.Arcs.Count, startArc, selected.Length, nextArc, content,
            Encoding.UTF8.GetByteCount(content), truncated);
    }

    public BookStoryPlan CreateStoryPlan(string bookId, string premise, string genre, string tone,
        IReadOnlyList<string> themes, string endingDirection,
        IReadOnlyList<(string Title, string Kind, string Summary, double Sequence,
            IReadOnlyList<(string Title, string Kind, string Summary, double Sequence, int Intensity, int? ChapterHint)> Beats)> arcs)
    {
        premise = NormalizeText(premise, 12_000, "story premise", true);
        genre = NormalizeText(genre, 500, "story genre");
        tone = NormalizeText(tone, 2_000, "story tone", true);
        endingDirection = NormalizeText(endingDirection, 8_000, "ending direction", true);
        var normalizedThemes = themes.Select(x => NormalizeText(x, 300, "theme")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (normalizedThemes.Length is < 1 or > 12) throw new ArgumentException("A story plan requires 1-12 themes.");
        if (arcs.Count is < 1 or > 12) throw new ArgumentException("A story plan requires 1-12 story, character, subplot, or background arcs.");
        if (arcs.Sum(x => x.Beats.Count) is < 3 or > 96) throw new ArgumentException("A story plan requires 3-96 total beats.");
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureStorySchema(connection);
        if (ReadStoryPlan(connection, bookId) is not null)
            throw new InvalidOperationException("This book already has a story plan. Propose material story changes for author review instead of silently replacing its architecture.");
        using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow;
        using (var plan = connection.CreateCommand())
        {
            plan.Transaction = transaction;
            plan.CommandText = "INSERT INTO story_plan(id,premise,genre,tone,themes_json,ending_direction,created_utc,updated_utc) VALUES(1,$premise,$genre,$tone,$themes,$ending,$now,$now);";
            plan.Parameters.AddWithValue("$premise", premise); plan.Parameters.AddWithValue("$genre", genre);
            plan.Parameters.AddWithValue("$tone", tone); plan.Parameters.AddWithValue("$themes", JsonSerializer.Serialize(normalizedThemes));
            plan.Parameters.AddWithValue("$ending", endingDirection); plan.Parameters.AddWithValue("$now", now.ToString("O"));
            plan.ExecuteNonQuery();
        }
        foreach (var arc in arcs.OrderBy(x => x.Sequence))
        {
            var title = NormalizeText(arc.Title, 200, "story arc title");
            var kind = NormalizeText(arc.Kind, 80, "story arc kind");
            var summary = NormalizeText(arc.Summary, 8_000, "story arc summary", true);
            using var insertArc = connection.CreateCommand(); insertArc.Transaction = transaction;
            insertArc.CommandText = "INSERT INTO story_arcs(title,kind,summary,sequence,status) VALUES($title,$kind,$summary,$sequence,'active'); SELECT last_insert_rowid();";
            insertArc.Parameters.AddWithValue("$title", title); insertArc.Parameters.AddWithValue("$kind", kind);
            insertArc.Parameters.AddWithValue("$summary", summary); insertArc.Parameters.AddWithValue("$sequence", arc.Sequence);
            var arcId = (long)(insertArc.ExecuteScalar() ?? throw new IOException("Story arc ID was not returned."));
            foreach (var beat in arc.Beats.OrderBy(x => x.Sequence))
            {
                if (beat.Intensity is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(arcs), "Beat intensity must be 0-100.");
                if (beat.ChapterHint is < 1 or > 10_000) throw new ArgumentOutOfRangeException(nameof(arcs), "A chapter hint must be 1-10,000.");
                using var insertBeat = connection.CreateCommand(); insertBeat.Transaction = transaction;
                insertBeat.CommandText = "INSERT INTO story_beats(arc_id,title,kind,summary,sequence,intensity,chapter_hint,status) VALUES($arc,$title,$kind,$summary,$sequence,$intensity,$chapter,'active');";
                insertBeat.Parameters.AddWithValue("$arc", arcId);
                insertBeat.Parameters.AddWithValue("$title", NormalizeText(beat.Title, 200, "story beat title"));
                insertBeat.Parameters.AddWithValue("$kind", NormalizeText(beat.Kind, 80, "story beat kind"));
                insertBeat.Parameters.AddWithValue("$summary", NormalizeText(beat.Summary, 4_000, "story beat summary", true));
                insertBeat.Parameters.AddWithValue("$sequence", beat.Sequence); insertBeat.Parameters.AddWithValue("$intensity", beat.Intensity);
                insertBeat.Parameters.AddWithValue("$chapter", beat.ChapterHint is null ? DBNull.Value : beat.ChapterHint.Value);
                insertBeat.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        return ReadStoryPlan(connection, bookId) ?? throw new IOException("The saved story plan could not be read.");
    }

    public IReadOnlyList<BookLexiconEntry> ListLexicon(string bookId, string? query = null, int limit = 200)
    {
        if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        var book = Get(bookId); using var connection = Open(book.DatabasePath); EnsureStorySchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT l.id,l.term,l.kind,l.definition,l.aliases_json,l.entity_id,l.updated_utc
            FROM book_lexicon l
            WHERE l.status='active' AND ($query='' OR l.term LIKE $like OR l.aliases_json LIKE $like OR l.definition LIKE $like)
            ORDER BY l.term COLLATE NOCASE LIMIT $limit;
            """;
        var normalizedQuery = query?.Trim() ?? ""; command.Parameters.AddWithValue("$query", normalizedQuery);
        command.Parameters.AddWithValue("$like", "%" + normalizedQuery + "%"); command.Parameters.AddWithValue("$limit", limit);
        using var rows = command.ExecuteReader(); var result = new List<BookLexiconEntry>();
        while (rows.Read()) result.Add(ReadLexiconRow(rows));
        return result;
    }

    public BookEntityRecord CreateEntity(string bookId, string kind, string name, string? notes)
    {
        kind = NormalizeText(kind, 80, "entity kind"); name = NormalizeText(name, 200, "entity name");
        notes = string.IsNullOrWhiteSpace(notes) ? null : NormalizeText(notes, 8_000, "entity notes", true);
        var book = Get(bookId); using var connection = Open(book.DatabasePath);
        using var existing = connection.CreateCommand();
        existing.CommandText = "SELECT id,kind,name,notes,status FROM entities WHERE kind=$kind AND name=$name COLLATE NOCASE LIMIT 1;";
        existing.Parameters.AddWithValue("$kind", kind); existing.Parameters.AddWithValue("$name", name);
        using var row = existing.ExecuteReader();
        if (row.Read()) return new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3), row.GetString(4));
        row.Close();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO entities(kind,name,status,notes,created_utc,updated_utc) VALUES($kind,$name,'canon',$notes,$now,$now); SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$kind", kind); command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$notes", (object?)notes ?? DBNull.Value); command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        var id = (long)(command.ExecuteScalar() ?? throw new IOException("Entity ID was not returned."));
        return new(id, kind, name, notes, "canon");
    }

    public BookSectionRecord UpsertEntitySection(string bookId, string? entityRecordId, string sectionKey,
        string title, string body, IReadOnlyList<string> keywords)
    {
        long? entityId = null;
        if (!string.IsNullOrWhiteSpace(entityRecordId))
        {
            var parsed = ParseRecordId(entityRecordId);
            if (parsed.Kind != "entity") throw new ArgumentException("A section link must use an exact entity:number record ID.");
            entityId = parsed.Id;
        }
        sectionKey = NormalizeText(sectionKey, 120, "section key"); title = NormalizeText(title, 200, "section title");
        body = NormalizeText(body, 64_000, "section body", true);
        var normalizedKeywords = keywords.Select(x => NormalizeText(x, 120, "section keyword")).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        var book = Get(bookId); using var connection = Open(book.DatabasePath);
        if (entityId is { } linked)
        {
            using var exists = connection.CreateCommand(); exists.CommandText = "SELECT COUNT(*) FROM entities WHERE id=$id AND status='canon';";
            exists.Parameters.AddWithValue("$id", linked); if (Convert.ToInt32(exists.ExecuteScalar()) != 1) throw new ArgumentException("The linked entity is missing or is not canon.");
        }
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var find = connection.CreateCommand();
        find.CommandText = "SELECT id FROM sections WHERE (($entity IS NULL AND entity_id IS NULL) OR entity_id=$entity) AND section_key=$key LIMIT 1;";
        find.Parameters.AddWithValue("$entity", entityId is null ? DBNull.Value : entityId.Value); find.Parameters.AddWithValue("$key", sectionKey);
        var existingId = find.ExecuteScalar() as long?;
        long id;
        if (existingId is { } current)
        {
            id = current; using var update = connection.CreateCommand();
            update.CommandText = "UPDATE sections SET title=$title,body=$body,keywords=$keywords,status='canon',revision=revision+1,updated_utc=$now WHERE id=$id;";
            update.Parameters.AddWithValue("$title", title); update.Parameters.AddWithValue("$body", body);
            update.Parameters.AddWithValue("$keywords", string.Join(' ', normalizedKeywords)); update.Parameters.AddWithValue("$now", now); update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }
        else
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO sections(entity_id,section_key,title,body,status,keywords,created_utc,updated_utc) VALUES($entity,$key,$title,$body,'canon',$keywords,$now,$now); SELECT last_insert_rowid();";
            insert.Parameters.AddWithValue("$entity", entityId is null ? DBNull.Value : entityId.Value); insert.Parameters.AddWithValue("$key", sectionKey);
            insert.Parameters.AddWithValue("$title", title); insert.Parameters.AddWithValue("$body", body);
            insert.Parameters.AddWithValue("$keywords", string.Join(' ', normalizedKeywords)); insert.Parameters.AddWithValue("$now", now);
            id = (long)(insert.ExecuteScalar() ?? throw new IOException("Section ID was not returned."));
        }
        return new(id, entityId is null ? null : "entity:" + entityId.Value, sectionKey, title, body, normalizedKeywords, "canon");
    }

    public BookLexiconEntry UpsertLexicon(string bookId, string term, string kind, string definition,
        IReadOnlyList<string> aliases, string? entityRecordId)
    {
        term = NormalizeText(term, 160, "lexicon term"); kind = NormalizeText(kind, 80, "lexicon kind");
        definition = NormalizeText(definition, 4_000, "lexicon definition", true);
        var normalizedAliases = aliases.Select(x => NormalizeText(x, 160, "lexicon alias"))
            .Where(x => !x.Equals(term, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToArray();
        long? entityId = null;
        if (!string.IsNullOrWhiteSpace(entityRecordId))
        {
            var parsed = ParseRecordId(entityRecordId);
            if (parsed.Kind != "entity") throw new ArgumentException("A lexicon personality link must use an exact entity:number record ID.");
            entityId = parsed.Id;
        }
        var book = Get(bookId); using var connection = Open(book.DatabasePath); EnsureStorySchema(connection);
        if (entityId is { } linked)
        {
            using var exists = connection.CreateCommand(); exists.CommandText = "SELECT COUNT(*) FROM entities WHERE id=$id AND status='canon';";
            exists.Parameters.AddWithValue("$id", linked);
            if (Convert.ToInt32(exists.ExecuteScalar()) != 1) throw new ArgumentException("The linked Book Bible entity is missing or is not canon.");
        }
        var now = DateTimeOffset.UtcNow;
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO book_lexicon(term,normalized_term,kind,definition,aliases_json,entity_id,status,created_utc,updated_utc)
            VALUES($term,$normalized,$kind,$definition,$aliases,$entity,'active',$now,$now)
            ON CONFLICT(normalized_term) DO UPDATE SET term=$term,kind=$kind,definition=$definition,
                aliases_json=$aliases,entity_id=$entity,status='active',updated_utc=$now
            RETURNING id,term,kind,definition,aliases_json,entity_id,updated_utc;
            """;
        command.Parameters.AddWithValue("$term", term); command.Parameters.AddWithValue("$normalized", term.ToUpperInvariant());
        command.Parameters.AddWithValue("$kind", kind); command.Parameters.AddWithValue("$definition", definition);
        command.Parameters.AddWithValue("$aliases", JsonSerializer.Serialize(normalizedAliases));
        command.Parameters.AddWithValue("$entity", entityId is null ? DBNull.Value : entityId.Value);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        using var row = command.ExecuteReader(); row.Read(); return ReadLexiconRow(row);
    }

    internal static void EnsureStorySchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS story_plan(
                id INTEGER PRIMARY KEY CHECK(id=1),premise TEXT NOT NULL,genre TEXT NOT NULL,tone TEXT NOT NULL,
                themes_json TEXT NOT NULL,ending_direction TEXT NOT NULL,created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS story_arcs(
                id INTEGER PRIMARY KEY,title TEXT NOT NULL,kind TEXT NOT NULL,summary TEXT NOT NULL,
                sequence REAL NOT NULL,status TEXT NOT NULL DEFAULT 'active');
            CREATE INDEX IF NOT EXISTS ix_story_arcs_sequence ON story_arcs(sequence,id);
            CREATE TABLE IF NOT EXISTS story_beats(
                id INTEGER PRIMARY KEY,arc_id INTEGER NOT NULL REFERENCES story_arcs(id) ON DELETE CASCADE,
                title TEXT NOT NULL,kind TEXT NOT NULL,summary TEXT NOT NULL,sequence REAL NOT NULL,
                intensity INTEGER NOT NULL CHECK(intensity BETWEEN 0 AND 100),chapter_hint INTEGER NULL,
                status TEXT NOT NULL DEFAULT 'active');
            CREATE INDEX IF NOT EXISTS ix_story_beats_arc_sequence ON story_beats(arc_id,sequence,id);
            CREATE TABLE IF NOT EXISTS story_beat_assignments(
                beat_id INTEGER PRIMARY KEY REFERENCES story_beats(id) ON DELETE CASCADE,
                chapter_number INTEGER NOT NULL,chapter_id INTEGER NULL REFERENCES chapters(id) ON DELETE SET NULL,
                state TEXT NOT NULL DEFAULT 'planned',note TEXT NULL,evidence_json TEXT NOT NULL DEFAULT '[]',
                revision INTEGER NOT NULL DEFAULT 1,updated_utc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_story_beat_assignments_chapter ON story_beat_assignments(chapter_number,state,beat_id);
            CREATE TABLE IF NOT EXISTS chapter_rebuilds(
                id INTEGER PRIMARY KEY,chapter_id INTEGER NOT NULL REFERENCES chapters(id) ON DELETE CASCADE,
                operation_id TEXT NOT NULL,state TEXT NOT NULL,reason TEXT NOT NULL,original_passage_ids TEXT NOT NULL,
                original_audit_states TEXT NOT NULL DEFAULT '[]',original_workflow_status TEXT NOT NULL DEFAULT 'planned',
                original_workflow_revision INTEGER NOT NULL DEFAULT 0,
                created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL,UNIQUE(chapter_id,operation_id));
            CREATE UNIQUE INDEX IF NOT EXISTS ix_chapter_rebuilds_active ON chapter_rebuilds(chapter_id) WHERE state='active';
            CREATE TABLE IF NOT EXISTS book_lexicon(
                id INTEGER PRIMARY KEY,term TEXT NOT NULL,normalized_term TEXT NOT NULL UNIQUE,kind TEXT NOT NULL,
                definition TEXT NOT NULL,aliases_json TEXT NOT NULL DEFAULT '[]',entity_id INTEGER NULL REFERENCES entities(id),
                status TEXT NOT NULL DEFAULT 'active',created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_book_lexicon_kind_term ON book_lexicon(kind,normalized_term);
            """;
        command.ExecuteNonQuery();
        EnsureColumn(connection, "chapter_rebuilds", "original_audit_states", "TEXT NOT NULL DEFAULT '[]'");
        EnsureColumn(connection, "chapter_rebuilds", "original_workflow_status", "TEXT NOT NULL DEFAULT 'planned'");
        EnsureColumn(connection, "chapter_rebuilds", "original_workflow_revision", "INTEGER NOT NULL DEFAULT 0");
    }

    private static void BindExplicitStoryBeatsToChapter(SqliteConnection connection, SqliteTransaction transaction,
        long chapterId, int chapterNumber, string now)
    {
        // Preserve editorial decisions made before the chapter existed, then turn explicit architecture hints into
        // planned assignments. A hint is planning intent, not evidence that prose fulfilled the beat.
        using (var existing = connection.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText = """
                UPDATE story_beat_assignments
                SET chapter_id=$chapter,revision=revision+1,updated_utc=$now
                WHERE chapter_number=$number AND chapter_id IS NULL;
                """;
            existing.Parameters.AddWithValue("$chapter", chapterId);
            existing.Parameters.AddWithValue("$number", chapterNumber);
            existing.Parameters.AddWithValue("$now", now);
            existing.ExecuteNonQuery();
        }

        using var hinted = connection.CreateCommand();
        hinted.Transaction = transaction;
        hinted.CommandText = """
            INSERT INTO story_beat_assignments(
                beat_id,chapter_number,chapter_id,state,note,evidence_json,revision,updated_utc)
            SELECT beat.id,$number,$chapter,'planned',
                   'Assigned from the approved story architecture chapter hint when this chapter plan was saved.',
                   '[]',1,$now
            FROM story_beats beat
            JOIN story_arcs arc ON arc.id=beat.arc_id
            WHERE beat.status='active' AND arc.status='active' AND beat.chapter_hint=$number
              AND NOT EXISTS(
                  SELECT 1 FROM story_beat_assignments assignment WHERE assignment.beat_id=beat.id);
            """;
        hinted.Parameters.AddWithValue("$chapter", chapterId);
        hinted.Parameters.AddWithValue("$number", chapterNumber);
        hinted.Parameters.AddWithValue("$now", now);
        hinted.ExecuteNonQuery();
    }

    internal static string StoryArchitectureContext(SqliteConnection connection, int maximumUtf8Bytes,
        int? nextChapterNumber = null, int? plannedChapterGoal = null)
    {
        maximumUtf8Bytes = Math.Clamp(maximumUtf8Bytes, 512, 16 * 1024);
        using var plan = connection.CreateCommand();
        plan.CommandText = "SELECT premise,genre,tone,themes_json,ending_direction FROM story_plan WHERE id=1;";
        using var row = plan.ExecuteReader();
        if (!row.Read()) return "No story architecture has been saved.";
        var premise = row.GetString(0); var genre = row.GetString(1); var tone = row.GetString(2);
        var themes = string.Join(", ", JsonSerializer.Deserialize<string[]>(row.GetString(3)) ?? []);
        var ending = row.GetString(4); row.Close();
        var headerBudget = Math.Clamp(maximumUtf8Bytes / 3, 320, 2_400);
        var header = new StringBuilder();
        header.AppendLine("Story architecture selected for this book:");
        header.Append("Premise: ").AppendLine(ClipUtf8Inline(premise, Math.Max(120, headerBudget / 3)));
        header.Append("Genre/tone: ").Append(ClipUtf8Inline(genre, 160)).Append(" / ").AppendLine(ClipUtf8Inline(tone, Math.Max(100, headerBudget / 5)));
        header.Append("Themes: ").AppendLine(ClipUtf8Inline(themes, Math.Max(80, headerBudget / 6)));
        header.Append("Ending direction: ").AppendLine(ClipUtf8Inline(ending, Math.Max(120, headerBudget / 3)));
        var boundedHeader = BoundUtf8(header.ToString(), headerBudget);
        var continuity = BeatContinuityContext(connection,
            Math.Max(512, maximumUtf8Bytes - Encoding.UTF8.GetByteCount(boundedHeader)), nextChapterNumber,
            plannedChapterGoal ?? ReadPlannedChapterGoal(connection));
        return BoundUtf8((boundedHeader.TrimEnd() + "\n\n" + continuity).Trim(), maximumUtf8Bytes);
    }

    internal static void ReadLexiconMatches(SqliteConnection connection, List<(string Id, string Title, string Body)> target,
        string focus, string lane)
    {
        if (!TableExists(connection, "book_lexicon")) return;
        var terms = Regex.Matches(focus, @"[\p{L}\p{N}'-]{2,}").Select(x => x.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        if (terms.Length == 0) return;
        using var command = connection.CreateCommand(); var filters = new List<string>();
        for (var index = 0; index < terms.Length; index++)
        {
            filters.Add($"(normalized_term=$term{index} OR aliases_json LIKE $alias{index})");
            command.Parameters.AddWithValue($"$term{index}", terms[index].ToUpperInvariant());
            command.Parameters.AddWithValue($"$alias{index}", "%\"" + terms[index] + "\"%");
        }
        command.CommandText = "SELECT id,term,kind,definition,entity_id FROM book_lexicon WHERE status='active' AND (" + string.Join(" OR ", filters) + ") LIMIT 16;";
        using var rows = command.ExecuteReader(); var linkedEntities = new List<long>();
        while (rows.Read())
        {
            target.Add(($"lexicon:{rows.GetInt64(0)}", $"Lexicon · {rows.GetString(1)} ({rows.GetString(2)})", rows.GetString(3)));
            if (!rows.IsDBNull(4)) linkedEntities.Add(rows.GetInt64(4));
        }
        rows.Close();
        foreach (var entityId in linkedEntities.Distinct()) ReadContextPiece(connection, target, "entity", entityId, lane);
    }

    private static BookStoryPlan? ReadStoryPlan(SqliteConnection connection, string bookId)
    {
        using var plan = connection.CreateCommand();
        plan.CommandText = "SELECT premise,genre,tone,themes_json,ending_direction,created_utc FROM story_plan WHERE id=1;";
        using var row = plan.ExecuteReader(); if (!row.Read()) return null;
        var premise = row.GetString(0); var genre = row.GetString(1); var tone = row.GetString(2);
        var themes = JsonSerializer.Deserialize<string[]>(row.GetString(3)) ?? [];
        var ending = row.GetString(4); var created = DateTimeOffset.Parse(row.GetString(5)); row.Close();
        using var arcs = connection.CreateCommand();
        arcs.CommandText = "SELECT id,title,kind,summary,sequence FROM story_arcs WHERE status='active' ORDER BY sequence,id;";
        using var arcRows = arcs.ExecuteReader();
        var arcData = new List<(long Id, string Title, string Kind, string Summary, double Sequence)>();
        while (arcRows.Read()) arcData.Add((arcRows.GetInt64(0), arcRows.GetString(1), arcRows.GetString(2), arcRows.GetString(3), arcRows.GetDouble(4)));
        arcRows.Close();
        var result = new List<BookStoryArc>();
        foreach (var arc in arcData)
        {
            var arcId = arc.Id; var beats = new List<BookStoryBeat>();
            using var beatCommand = connection.CreateCommand();
            beatCommand.CommandText = "SELECT id,title,kind,summary,sequence,intensity,chapter_hint FROM story_beats WHERE arc_id=$arc AND status='active' ORDER BY sequence,id;";
            beatCommand.Parameters.AddWithValue("$arc", arcId); using var beatRows = beatCommand.ExecuteReader();
            while (beatRows.Read()) beats.Add(new(beatRows.GetInt64(0), arcId, beatRows.GetString(1), beatRows.GetString(2), beatRows.GetString(3),
                beatRows.GetDouble(4), beatRows.GetInt32(5), beatRows.IsDBNull(6) ? null : beatRows.GetInt32(6)));
            result.Add(new(arcId, arc.Title, arc.Kind, arc.Summary, arc.Sequence, beats));
        }
        return new(bookId, premise, genre, tone, themes, ending, result, created);
    }

    private static BookLexiconEntry ReadLexiconRow(SqliteDataReader row) => new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3),
        JsonSerializer.Deserialize<string[]>(row.GetString(4)) ?? [], row.IsDBNull(5) ? null : "entity:" + row.GetInt64(5), DateTimeOffset.Parse(row.GetString(6)));

    private static bool TableExists(SqliteConnection connection, string name, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name;";
        command.Parameters.AddWithValue("$name", name); return Convert.ToInt32(command.ExecuteScalar()) == 1;
    }
}
