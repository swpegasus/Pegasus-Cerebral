using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookStoryBeatAssignment(long BeatId, long ArcId, string ArcTitle, string BeatTitle,
    string BeatKind, int Intensity, int SuggestedChapterNumber, int? ChapterNumber, long? ChapterId,
    string State, string? Note, IReadOnlyList<long> EvidencePassageIds, DateTimeOffset? UpdatedAt);
public sealed record BookStoryBeatMap(string BookId, int PlannedChapterGoal, int AssignedBeats,
    int FulfilledBeats, int OutstandingBeats, IReadOnlyList<BookStoryBeatAssignment> Beats);
public sealed record BookManuscriptAuditFinding(string Code, string Severity, int? ChapterNumber,
    long? ChapterId, IReadOnlyList<long> PassageIds, string Detail, string Recommendation);
public sealed record BookManuscriptAuditReport(string BookId, int ChapterCount, int WrittenWords,
    int PlannedTargetWords, int ProductionTargetWords, int UnassignedBeats, int OutstandingBeats,
    int FindingCount, bool Truncated, IReadOnlyList<BookManuscriptAuditFinding> Findings);
public sealed record BookChapterRebuildReceipt(long RebuildId, long ChapterId, int ChapterNumber,
    string OperationId, string State, int PreservedPassages, int ActivePassages, string Reason,
    DateTimeOffset UpdatedAt);

public sealed partial class BookLibrary
{
    public BookStoryBeatMap StoryBeatMap(string bookId, int? plannedChapterGoal = null)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureStorySchema(connection);
        var goal = plannedChapterGoal ?? ReadPlannedChapterGoal(connection);
        return ReadStoryBeatMap(connection, bookId, goal);
    }

    public BookStoryBeatAssignment AssignStoryBeat(string bookId, long beatId, int chapterNumber,
        string state, string? note, IReadOnlyList<long> evidencePassageIds)
    {
        if (beatId < 1) throw new ArgumentOutOfRangeException(nameof(beatId));
        if (chapterNumber is < 1 or > 10_000) throw new ArgumentOutOfRangeException(nameof(chapterNumber));
        if (state is not ("planned" or "fulfilled" or "deferred" or "replaced"))
            throw new ArgumentException("Beat assignment state must be planned, fulfilled, deferred, or replaced.");
        note = string.IsNullOrWhiteSpace(note) ? null : NormalizeText(note, 4_000, "beat assignment note", true);
        if (evidencePassageIds.Count > 32 || evidencePassageIds.Any(x => x < 1) ||
            evidencePassageIds.Distinct().Count() != evidencePassageIds.Count)
            throw new ArgumentException("Beat evidence accepts at most 32 distinct positive passage IDs.");

        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureStorySchema(connection);
        using (var beat = connection.CreateCommand())
        {
            beat.CommandText = "SELECT COUNT(*) FROM story_beats WHERE id=$id AND status='active';";
            beat.Parameters.AddWithValue("$id", beatId);
            if (Convert.ToInt32(beat.ExecuteScalar()) != 1) throw new ArgumentException("The active story beat was not found.");
        }
        long? chapterId;
        using (var chapter = connection.CreateCommand())
        {
            chapter.CommandText = "SELECT id FROM chapters WHERE number=$number;";
            chapter.Parameters.AddWithValue("$number", chapterNumber);
            var value = chapter.ExecuteScalar();
            chapterId = value is null or DBNull ? null : Convert.ToInt64(value);
        }
        if (state == "fulfilled" && chapterId is null)
            throw new InvalidOperationException("A beat can be fulfilled only against an existing chapter.");
        if (state == "fulfilled" && evidencePassageIds.Count == 0)
            throw new ArgumentException("A fulfilled beat requires exact active passage evidence.");
        if (evidencePassageIds.Count != 0)
        {
            if (chapterId is null) throw new ArgumentException("Passage evidence requires an existing assigned chapter.");
            using var evidence = connection.CreateCommand();
            evidence.CommandText = $"SELECT COUNT(*) FROM chapter_passages WHERE chapter_id=$chapter AND status='active' AND id IN ({string.Join(',', evidencePassageIds)});";
            evidence.Parameters.AddWithValue("$chapter", chapterId.Value);
            if (Convert.ToInt32(evidence.ExecuteScalar()) != evidencePassageIds.Count)
                throw new ArgumentException("Every beat evidence passage must be active in the assigned chapter.");
        }
        var now = DateTimeOffset.UtcNow;
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO story_beat_assignments(beat_id,chapter_number,chapter_id,state,note,evidence_json,revision,updated_utc)
            VALUES($beat,$number,$chapter,$state,$note,$evidence,1,$now)
            ON CONFLICT(beat_id) DO UPDATE SET chapter_number=$number,chapter_id=$chapter,state=$state,
                note=$note,evidence_json=$evidence,revision=revision+1,updated_utc=$now;
            """;
        command.Parameters.AddWithValue("$beat", beatId);
        command.Parameters.AddWithValue("$number", chapterNumber);
        command.Parameters.AddWithValue("$chapter", chapterId is null ? DBNull.Value : chapterId.Value);
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        command.Parameters.AddWithValue("$evidence", JsonSerializer.Serialize(evidencePassageIds));
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();
        return ReadStoryBeatMap(connection, bookId, Math.Max(ReadPlannedChapterGoal(connection), chapterNumber)).Beats
            .Single(x => x.BeatId == beatId);
    }

    public BookManuscriptAuditReport AuditManuscript(string bookId, int maximumFindings = 200)
    {
        if (maximumFindings is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(maximumFindings));
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureProductionSchema(connection);
        EnsureStorySchema(connection);
        var findings = new List<BookManuscriptAuditFinding>();
        using var chapters = connection.CreateCommand();
        chapters.CommandText = """
            SELECT c.id,c.number,c.title,COALESCE(c.summary,''),c.status,w.status,w.target_words,
                   COALESCE((SELECT SUM(p.word_count) FROM chapter_passages p WHERE p.chapter_id=c.id AND p.status='active'),0)
            FROM chapters c JOIN chapter_workflows w ON w.chapter_id=c.id ORDER BY c.number;
            """;
        using var rows = chapters.ExecuteReader();
        var chapterData = new List<(long Id, int Number, string Title, string Summary, string CanonStatus, string WorkflowStatus, int Target, int Words)>();
        while (rows.Read()) chapterData.Add((rows.GetInt64(0), rows.GetInt32(1), rows.GetString(2), rows.GetString(3),
            rows.GetString(4), rows.GetString(5), rows.GetInt32(6), Convert.ToInt32(rows.GetInt64(7))));
        rows.Close();
        foreach (var chapter in chapterData)
        {
            if (string.IsNullOrWhiteSpace(chapter.Summary))
                findings.Add(new("missing-chapter-summary", "major", chapter.Number, chapter.Id, [],
                    $"Chapter {chapter.Number}, {chapter.Title}, has no durable continuity summary.",
                    "Save a concise outcome summary before rebuilding later chapters."));
            if (!string.Equals(chapter.CanonStatus, chapter.WorkflowStatus, StringComparison.Ordinal))
                findings.Add(new("chapter-status-mismatch", "minor", chapter.Number, chapter.Id, [],
                    $"Chapter row state is {chapter.CanonStatus} while its workflow state is {chapter.WorkflowStatus}.",
                    "Refresh the chapter state from active manuscript passages."));
            if (chapter.Target > 0 && chapter.Words > chapter.Target * 1.4)
                findings.Add(new("chapter-length-review", "note", chapter.Number, chapter.Id, [],
                    $"Chapter {chapter.Number} contains {chapter.Words:N0} words against a {chapter.Target:N0}-word planning target.",
                    "Planning targets are guides. Review pacing and repeated beats, but retain the organic length when the prose carries necessary story work."));
            if (chapter.Target > 0 && chapter.WorkflowStatus == "complete" && chapter.Words < chapter.Target * 0.65)
                findings.Add(new("chapter-under-target", "major", chapter.Number, chapter.Id, [],
                    $"Chapter {chapter.Number} contains {chapter.Words:N0} words against a {chapter.Target:N0}-word planning target.",
                    "Check whether climax, consequence, or transition work was compressed before accepting the short chapter."));
        }

        var passages = new List<(long Id, long ChapterId, int ChapterNumber, string Content, TextFingerprint Fingerprint)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT p.id,p.chapter_id,c.number,p.content FROM chapter_passages p
                JOIN chapters c ON c.id=p.chapter_id WHERE p.status='active' ORDER BY c.number,p.position,p.id;
                """;
            using var passageRows = command.ExecuteReader();
            while (passageRows.Read())
            {
                var content = passageRows.GetString(3);
                passages.Add((passageRows.GetInt64(0), passageRows.GetInt64(1), passageRows.GetInt32(2), content, Fingerprint(content)));
                if (Regex.IsMatch(content, @"[\p{IsCJKUnifiedIdeographs}]", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    findings.Add(new("unexpected-script", "major", passageRows.GetInt32(2), passageRows.GetInt64(1), [passageRows.GetInt64(0)],
                        "The passage contains CJK characters inside a predominantly English manuscript.",
                        "Inspect the exact text and replace accidental language contamination without changing intended proper names."));
            }
        }
        for (var first = 0; first < passages.Count && findings.Count < maximumFindings; first++)
        {
            for (var second = first + 1; second < passages.Count && findings.Count < maximumFindings; second++)
            {
                var comparison = Compare(passages[first].Fingerprint, passages[second].Fingerprint);
                var exact = comparison.ContentCosine == 1 && comparison.PhraseScore == 1;
                var substantial = comparison.SharedFiveWordPhrases >= 30 ||
                    comparison.SharedContentWords >= 80 && comparison.SharedContentCoverage >= 0.60 && comparison.ContentCosine >= 0.55;
                if (!exact && !substantial) continue;
                findings.Add(new(exact ? "duplicate-passage" : "passage-similarity", exact ? "blocking" : "major",
                    passages[second].ChapterNumber, passages[second].ChapterId, [passages[first].Id, passages[second].Id],
                    $"Passages {passages[first].Id} and {passages[second].Id} share {comparison.SharedFiveWordPhrases:N0} five-word phrases and similarity {Math.Max(comparison.PhraseScore, comparison.ContentCosine):P0}.",
                    "Review the pair once and rebuild or merge only the duplicated story movement."));
            }
        }
        var readability = AnalyzeReadability(connection, bookId, null);
        if (readability.Target.Configured && readability.Overall.Words >= 100 &&
            readability.Overall.TargetStatus is "above-target" or "below-target" && findings.Count < maximumFindings)
            findings.Add(new("readability-target-review", "note", null, null, [],
                $"The advisory English readability estimate is age {readability.Overall.EstimatedReadingAge:N1} " +
                $"against the configured {readability.Target.MinimumReaderAge}-{(readability.Target.MaximumReaderAge >= 120 ? "adult" : readability.Target.MaximumReaderAge)} reader range " +
                $"({readability.Overall.TargetStatus}).",
                "Review representative prose for actual comprehension, vocabulary, sentence structure, dialogue, descriptive richness, and genre terminology. The score is evidence for review, not an automatic rewrite requirement."));
        var map = ReadStoryBeatMap(connection, bookId, ReadPlannedChapterGoal(connection));
        foreach (var beat in map.Beats.Where(x => x.ChapterNumber is null).Take(Math.Max(0, maximumFindings - findings.Count)))
            findings.Add(new("unassigned-story-beat", "major", null, null, [],
                $"Story beat {beat.BeatId}, {beat.BeatTitle}, has no saved chapter assignment (suggested chapter {beat.SuggestedChapterNumber}).",
                "Assign the beat to an explicit chapter after author or recovery-plan review."));
        foreach (var beat in map.Beats.Where(x => x.ChapterNumber is not null && x.State is "planned" or "deferred")
                     .Take(Math.Max(0, maximumFindings - findings.Count)))
            findings.Add(new("outstanding-story-beat", beat.State == "deferred" ? "minor" : "major", beat.ChapterNumber, beat.ChapterId, beat.EvidencePassageIds,
                $"Story beat {beat.BeatId}, {beat.BeatTitle}, remains {beat.State} for chapter {beat.ChapterNumber}.",
                "Fulfill it with exact passage evidence, deliberately defer it, or record an author-approved replacement."));

        var productionTarget = 0;
        if (TableExists(connection, "book_production"))
        {
            using var target = connection.CreateCommand();
            target.CommandText = "SELECT target_words FROM book_production WHERE id=1;";
            var value = target.ExecuteScalar(); if (value is not null) productionTarget = Convert.ToInt32(value);
        }
        var totalFindings = findings.Count;
        var result = findings.Take(maximumFindings).ToArray();
        return new(bookId, chapterData.Count, chapterData.Sum(x => x.Words), chapterData.Sum(x => x.Target),
            productionTarget, map.Beats.Count(x => x.ChapterNumber is null), map.OutstandingBeats,
            totalFindings, totalFindings > maximumFindings, result);
    }

    public BookChapterRebuildReceipt BeginChapterRebuild(string bookId, long chapterId, string operationId, string reason)
    {
        operationId = OperationId(operationId);
        reason = NormalizeText(reason, 4_000, "chapter rebuild reason", true);
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureProductionSchema(connection); EnsureStorySchema(connection);
            var plan = ReadChapterPlan(connection, chapterId);
            using (var existing = connection.CreateCommand())
            {
                existing.CommandText = "SELECT id,state,original_passage_ids,reason,updated_utc FROM chapter_rebuilds WHERE chapter_id=$chapter AND operation_id=$operation;";
                existing.Parameters.AddWithValue("$chapter", chapterId); existing.Parameters.AddWithValue("$operation", operationId);
                using var row = existing.ExecuteReader();
                if (row.Read()) return RebuildReceipt(connection, row.GetInt64(0), plan, operationId, row.GetString(1),
                    JsonSerializer.Deserialize<long[]>(row.GetString(2))?.Length ?? 0, row.GetString(3), DateTimeOffset.Parse(row.GetString(4)));
            }
            using (var active = connection.CreateCommand())
            {
                active.CommandText = "SELECT COUNT(*) FROM chapter_rebuilds WHERE chapter_id=$chapter AND state='active';";
                active.Parameters.AddWithValue("$chapter", chapterId);
                if (Convert.ToInt32(active.ExecuteScalar()) != 0)
                    throw new InvalidOperationException("This chapter already has an active rebuild. Complete or cancel it before starting another.");
            }
            var originalIds = ActivePassages(connection, chapterId).Select(x => x.Id).ToArray();
            if (originalIds.Length == 0) throw new InvalidOperationException("The chapter has no active manuscript to preserve for a rebuild.");
            var auditStates = new List<PreservedAuditState>();
            using (var audits = connection.CreateCommand())
            {
                audits.CommandText = "SELECT id,state,resolution,resolved_utc FROM chapter_audits WHERE chapter_id=$chapter ORDER BY id;";
                audits.Parameters.AddWithValue("$chapter", chapterId);
                using var rows = audits.ExecuteReader();
                while (rows.Read()) auditStates.Add(new(rows.GetInt64(0), rows.GetString(1),
                    rows.IsDBNull(2) ? null : rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3)));
            }
            string originalWorkflowStatus;
            long originalWorkflowRevision;
            using (var workflow = connection.CreateCommand())
            {
                workflow.CommandText = "SELECT status,revision FROM chapter_workflows WHERE chapter_id=$chapter;";
                workflow.Parameters.AddWithValue("$chapter", chapterId);
                using var row = workflow.ExecuteReader();
                if (!row.Read()) throw new InvalidOperationException("The chapter workflow was not found.");
                originalWorkflowStatus = row.GetString(0); originalWorkflowRevision = row.GetInt64(1);
            }
            var now = DateTimeOffset.UtcNow;
            long rebuildId;
            using (var transaction = connection.BeginTransaction())
            {
                using var insert = connection.CreateCommand(); insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO chapter_rebuilds(chapter_id,operation_id,state,reason,original_passage_ids,original_audit_states,original_workflow_status,original_workflow_revision,created_utc,updated_utc) VALUES($chapter,$operation,'active',$reason,$passages,$audits,$workflowStatus,$workflowRevision,$now,$now); SELECT last_insert_rowid();";
                insert.Parameters.AddWithValue("$chapter", chapterId); insert.Parameters.AddWithValue("$operation", operationId);
                insert.Parameters.AddWithValue("$reason", reason); insert.Parameters.AddWithValue("$passages", JsonSerializer.Serialize(originalIds));
                insert.Parameters.AddWithValue("$audits", JsonSerializer.Serialize(auditStates));
                insert.Parameters.AddWithValue("$workflowStatus", originalWorkflowStatus);
                insert.Parameters.AddWithValue("$workflowRevision", originalWorkflowRevision);
                insert.Parameters.AddWithValue("$now", now.ToString("O")); rebuildId = Convert.ToInt64(insert.ExecuteScalar());
                using var passages = connection.CreateCommand(); passages.Transaction = transaction;
                passages.CommandText = "UPDATE chapter_passages SET status='superseded',updated_utc=$now WHERE chapter_id=$chapter AND status='active';";
                passages.Parameters.AddWithValue("$chapter", chapterId); passages.Parameters.AddWithValue("$now", now.ToString("O")); passages.ExecuteNonQuery();
                using var audits = connection.CreateCommand(); audits.Transaction = transaction;
                audits.CommandText = "UPDATE chapter_audits SET state='superseded',resolution=$resolution,resolved_utc=$now WHERE chapter_id=$chapter AND state='open';";
                audits.Parameters.AddWithValue("$resolution", "Superseded by full chapter rebuild " + operationId + ".");
                audits.Parameters.AddWithValue("$chapter", chapterId); audits.Parameters.AddWithValue("$now", now.ToString("O")); audits.ExecuteNonQuery();
                using var reviewProgress = connection.CreateCommand(); reviewProgress.Transaction = transaction;
                reviewProgress.CommandText = "DELETE FROM chapter_review_progress WHERE chapter_id=$chapter;";
                reviewProgress.Parameters.AddWithValue("$chapter", chapterId); reviewProgress.ExecuteNonQuery();
                transaction.Commit();
            }
            RefreshChapterProgress(connection, chapterId);
            return RebuildReceipt(connection, rebuildId, ReadChapterPlan(connection, chapterId), operationId, "active", originalIds.Length, reason, now);
        }
    }

    public BookChapterRebuildReceipt CancelChapterRebuild(string bookId, long chapterId, string operationId, string reason)
    {
        operationId = OperationId(operationId);
        reason = NormalizeText(reason, 4_000, "chapter rebuild cancellation reason", true);
        var book = Get(bookId); var gate = chapterLocks.GetOrAdd(bookId + ":" + chapterId, _ => new());
        lock (gate)
        {
            using var connection = Open(book.DatabasePath); EnsureProductionSchema(connection); EnsureStorySchema(connection);
            var plan = ReadChapterPlan(connection, chapterId);
            using var find = connection.CreateCommand();
            find.CommandText = "SELECT id,original_passage_ids,original_audit_states,original_workflow_status,original_workflow_revision FROM chapter_rebuilds WHERE chapter_id=$chapter AND operation_id=$operation AND state='active';";
            find.Parameters.AddWithValue("$chapter", chapterId); find.Parameters.AddWithValue("$operation", operationId);
            using var row = find.ExecuteReader();
            if (!row.Read()) throw new InvalidOperationException("The active chapter rebuild was not found.");
            var rebuildId = row.GetInt64(0); var originalIds = JsonSerializer.Deserialize<long[]>(row.GetString(1)) ?? [];
            var auditStates = JsonSerializer.Deserialize<PreservedAuditState[]>(row.GetString(2)) ?? [];
            var originalWorkflowStatus = row.GetString(3); var originalWorkflowRevision = row.GetInt64(4);
            row.Close(); var now = DateTimeOffset.UtcNow;
            using (var transaction = connection.BeginTransaction())
            {
                using var hide = connection.CreateCommand(); hide.Transaction = transaction;
                hide.CommandText = "UPDATE chapter_passages SET status='superseded',updated_utc=$now WHERE chapter_id=$chapter AND status='active';";
                hide.Parameters.AddWithValue("$chapter", chapterId); hide.Parameters.AddWithValue("$now", now.ToString("O")); hide.ExecuteNonQuery();
                if (originalIds.Length != 0)
                {
                    using var restore = connection.CreateCommand(); restore.Transaction = transaction;
                    restore.CommandText = $"UPDATE chapter_passages SET status='active',updated_utc=$now WHERE chapter_id=$chapter AND id IN ({string.Join(',', originalIds)});";
                    restore.Parameters.AddWithValue("$chapter", chapterId); restore.Parameters.AddWithValue("$now", now.ToString("O"));
                    if (restore.ExecuteNonQuery() != originalIds.Length) throw new InvalidDataException("The preserved chapter passages could not all be restored.");
                }
                var originalAuditIds = auditStates.Select(x => x.Id).ToArray();
                using (var supersedeNewAudits = connection.CreateCommand())
                {
                    supersedeNewAudits.Transaction = transaction;
                    supersedeNewAudits.CommandText = originalAuditIds.Length == 0
                        ? "UPDATE chapter_audits SET state='superseded',resolution=$resolution,resolved_utc=$now WHERE chapter_id=$chapter;"
                        : $"UPDATE chapter_audits SET state='superseded',resolution=$resolution,resolved_utc=$now WHERE chapter_id=$chapter AND id NOT IN ({string.Join(',', originalAuditIds)});";
                    supersedeNewAudits.Parameters.AddWithValue("$resolution", "Superseded because chapter rebuild " + operationId + " was cancelled.");
                    supersedeNewAudits.Parameters.AddWithValue("$chapter", chapterId); supersedeNewAudits.Parameters.AddWithValue("$now", now.ToString("O"));
                    supersedeNewAudits.ExecuteNonQuery();
                }
                foreach (var audit in auditStates)
                {
                    using var restoreAudit = connection.CreateCommand(); restoreAudit.Transaction = transaction;
                    restoreAudit.CommandText = "UPDATE chapter_audits SET state=$state,resolution=$resolution,resolved_utc=$resolved WHERE id=$id AND chapter_id=$chapter;";
                    restoreAudit.Parameters.AddWithValue("$state", audit.State);
                    restoreAudit.Parameters.AddWithValue("$resolution", (object?)audit.Resolution ?? DBNull.Value);
                    restoreAudit.Parameters.AddWithValue("$resolved", (object?)audit.ResolvedUtc ?? DBNull.Value);
                    restoreAudit.Parameters.AddWithValue("$id", audit.Id); restoreAudit.Parameters.AddWithValue("$chapter", chapterId);
                    restoreAudit.ExecuteNonQuery();
                }
                using var reviewProgress = connection.CreateCommand(); reviewProgress.Transaction = transaction;
                reviewProgress.CommandText = "DELETE FROM chapter_review_progress WHERE chapter_id=$chapter;";
                reviewProgress.Parameters.AddWithValue("$chapter", chapterId); reviewProgress.ExecuteNonQuery();
                using var update = connection.CreateCommand(); update.Transaction = transaction;
                update.CommandText = "UPDATE chapter_rebuilds SET state='cancelled',reason=reason||char(10)||$reason,updated_utc=$now WHERE id=$id;";
                update.Parameters.AddWithValue("$reason", reason); update.Parameters.AddWithValue("$now", now.ToString("O")); update.Parameters.AddWithValue("$id", rebuildId); update.ExecuteNonQuery();
                transaction.Commit();
            }
            RefreshChapterProgress(connection, chapterId);
            using (var restoreWorkflow = connection.CreateCommand())
            {
                restoreWorkflow.CommandText = "UPDATE chapter_workflows SET status=$status,revision=$revision,updated_utc=$now WHERE chapter_id=$chapter; UPDATE chapters SET status=$status WHERE id=$chapter;";
                restoreWorkflow.Parameters.AddWithValue("$status", originalWorkflowStatus);
                restoreWorkflow.Parameters.AddWithValue("$revision", originalWorkflowRevision);
                restoreWorkflow.Parameters.AddWithValue("$now", now.ToString("O")); restoreWorkflow.Parameters.AddWithValue("$chapter", chapterId);
                restoreWorkflow.ExecuteNonQuery();
            }
            return RebuildReceipt(connection, rebuildId, ReadChapterPlan(connection, chapterId), operationId, "cancelled", originalIds.Length, reason, now);
        }
    }

    internal static string BeatContinuityContext(SqliteConnection connection, int maximumUtf8Bytes,
        int? chapterNumber, int plannedChapterGoal)
    {
        maximumUtf8Bytes = Math.Clamp(maximumUtf8Bytes, 512, 16 * 1024);
        var map = ReadStoryBeatMap(connection, "", Math.Max(1, plannedChapterGoal));
        var header = new StringBuilder();
        header.AppendLine("Saved story-beat continuity (assignments are authoritative; suggestions are planning aids only):");
        if (chapterNumber is { } number)
            header.Append("Current planning chapter: ").Append(number).AppendLine(". Do not resolve beats assigned to later chapters early.");
        var arcs = map.Beats.GroupBy(x => new { x.ArcId, x.ArcTitle }).ToArray();
        var remaining = maximumUtf8Bytes - Encoding.UTF8.GetByteCount(header.ToString());
        var perArc = arcs.Length == 0 ? remaining : Math.Max(160, remaining / arcs.Length);
        foreach (var arc in arcs)
        {
            var candidates = chapterNumber is null
                ? arc.OrderBy(x => x.State == "fulfilled" ? 1 : 0)
                    .ThenBy(x => x.ChapterNumber ?? x.SuggestedChapterNumber)
                    .ThenByDescending(x => x.Intensity).Take(3).ToArray()
                : arc.OrderBy(x => BeatContextPriority(x, chapterNumber.Value))
                    .ThenBy(x => Math.Abs((x.ChapterNumber ?? x.SuggestedChapterNumber) - chapterNumber.Value))
                    .ThenByDescending(x => x.Intensity).Take(3).ToArray();
            var block = new StringBuilder(); block.Append("Arc ").Append(arc.Key.ArcTitle).AppendLine(":");
            foreach (var beat in candidates)
            {
                block.Append("- beat:").Append(beat.BeatId).Append(' ').Append(beat.BeatTitle).Append(" [")
                    .Append(beat.State).Append(", ").Append(beat.BeatKind).Append(", intensity ").Append(beat.Intensity)
                    .Append(beat.ChapterNumber is { } assigned ? $", chapter {assigned}" : $", unassigned; suggested chapter {beat.SuggestedChapterNumber}")
                    .AppendLine("]");
                if (!string.IsNullOrWhiteSpace(beat.Note))
                    block.Append("  Mapping note: ").AppendLine(ClipUtf8Inline(beat.Note, 320));
            }
            var available = maximumUtf8Bytes - Encoding.UTF8.GetByteCount(header.ToString());
            if (available <= 0) break;
            var boundedBlock = BoundUtf8(block.ToString().TrimEnd(), Math.Min(perArc, available));
            if (!string.IsNullOrWhiteSpace(boundedBlock)) header.AppendLine(boundedBlock);
            if (Encoding.UTF8.GetByteCount(header.ToString()) >= maximumUtf8Bytes) break;
        }
        return BoundUtf8(header.ToString().Trim(), maximumUtf8Bytes);
    }

    private static int BeatContextPriority(BookStoryBeatAssignment beat, int chapterNumber)
    {
        var assigned = beat.ChapterNumber ?? beat.SuggestedChapterNumber;
        if (beat.ChapterNumber == chapterNumber) return 0;
        if (beat.State is "unassigned" or "planned" or "deferred") return assigned >= chapterNumber ? 1 : 4;
        if (assigned > chapterNumber) return 2;
        if (assigned < chapterNumber) return 3;
        return 5;
    }

    internal static void CompleteActiveChapterRebuild(SqliteConnection connection, long chapterId)
    {
        if (!TableExists(connection, "chapter_rebuilds")) return;
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE chapter_rebuilds SET state='complete',updated_utc=$now WHERE chapter_id=$chapter AND state='active';";
        update.Parameters.AddWithValue("$chapter", chapterId); update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); update.ExecuteNonQuery();
    }

    private static BookStoryBeatMap ReadStoryBeatMap(SqliteConnection connection, string bookId, int plannedChapterGoal)
    {
        EnsureStorySchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT b.id,a.id,a.title,b.title,b.kind,b.intensity,b.sequence,b.chapter_hint,
                   x.chapter_number,x.chapter_id,x.state,x.note,x.evidence_json,x.updated_utc,
                   (SELECT MIN(b2.sequence) FROM story_beats b2 WHERE b2.arc_id=b.arc_id AND b2.status='active'),
                   (SELECT MAX(b2.sequence) FROM story_beats b2 WHERE b2.arc_id=b.arc_id AND b2.status='active')
            FROM story_beats b JOIN story_arcs a ON a.id=b.arc_id
            LEFT JOIN story_beat_assignments x ON x.beat_id=b.id
            WHERE b.status='active' AND a.status='active' ORDER BY a.sequence,a.id,b.sequence,b.id;
            """;
        using var rows = command.ExecuteReader(); var beats = new List<BookStoryBeatAssignment>();
        while (rows.Read())
        {
            var sequence = rows.GetDouble(6); var minimum = rows.GetDouble(14); var maximum = rows.GetDouble(15);
            var suggested = rows.IsDBNull(7)
                ? 1 + (int)Math.Round((maximum <= minimum ? 0 : (sequence - minimum) / (maximum - minimum)) * (Math.Max(1, plannedChapterGoal) - 1), MidpointRounding.AwayFromZero)
                : rows.GetInt32(7);
            beats.Add(new(rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetInt32(5),
                suggested, rows.IsDBNull(8) ? null : rows.GetInt32(8), rows.IsDBNull(9) ? null : rows.GetInt64(9),
                rows.IsDBNull(10) ? "unassigned" : rows.GetString(10), rows.IsDBNull(11) ? null : rows.GetString(11),
                rows.IsDBNull(12) ? [] : JsonSerializer.Deserialize<long[]>(rows.GetString(12)) ?? [],
                rows.IsDBNull(13) ? null : DateTimeOffset.Parse(rows.GetString(13))));
        }
        return new(bookId, plannedChapterGoal, beats.Count(x => x.ChapterNumber is not null), beats.Count(x => x.State == "fulfilled"),
            beats.Count(x => x.State is "planned" or "deferred"), beats);
    }

    private static int ReadPlannedChapterGoal(SqliteConnection connection)
    {
        using var chapters = connection.CreateCommand(); chapters.CommandText = "SELECT COALESCE(MAX(number),0) FROM chapters;";
        var current = Convert.ToInt32(chapters.ExecuteScalar());
        if (!TableExists(connection, "book_production")) return Math.Max(1, current);
        using var production = connection.CreateCommand();
        production.CommandText = "SELECT target_words,chapter_target_words FROM book_production WHERE id=1;";
        using var row = production.ExecuteReader();
        if (!row.Read()) return Math.Max(1, current);
        return Math.Max(current, (int)Math.Ceiling(row.GetInt32(0) / (decimal)row.GetInt32(1)));
    }

    private static BookChapterRebuildReceipt RebuildReceipt(SqliteConnection connection, long rebuildId,
        BookChapterPlan plan, string operationId, string state, int preservedPassages, string reason, DateTimeOffset updatedAt) =>
        new(rebuildId, plan.ChapterId, plan.Number, operationId, state, preservedPassages,
            ActivePassages(connection, plan.ChapterId).Count(), reason, updatedAt);

    private sealed record PreservedAuditState(long Id, string State, string? Resolution, string? ResolvedUtc);
}
