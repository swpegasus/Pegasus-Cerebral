using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cerebral.Core;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookManuscriptStatus(string BookId, string Title, int ChapterCount, int CompleteChapters,
    int WrittenWords, int TargetWords, int EstimatedPages, int TargetPages, long? NextChapterId);
public sealed record BookExportChapterSource(long ChapterId, int Number, long ChapterRevision,
    long? ReviewedRevision, int PassageCount, int Words);
public sealed record BookExportPreparation(string BookId, string Path, string Format,
    IReadOnlyList<BookExportChapterSource> ChapterSources);
public sealed record BookExportReceipt(string BookId, string Path, string Format, int Chapters, int Words,
    int EstimatedPages, long Utf8Bytes, IReadOnlyList<BookExportChapterSource> ChapterSources);
public sealed record BookSimilarityFinding(long FirstPassageId, long SecondPassageId, double Score,
    int SharedFiveWordPhrases, string Reason);
public sealed record BookSimilarityReport(long ChapterId, int PassageCount, int ComparedPairs,
    IReadOnlyList<BookSimilarityFinding> Findings);

public sealed partial class BookLibrary
{
    public BookManuscriptStatus ManuscriptStatus(string bookId)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(w.target_words),0),
                   COALESCE(SUM((SELECT COALESCE(SUM(p.word_count),0) FROM chapter_passages p WHERE p.chapter_id=c.id AND p.status='active')),0),
                   COALESCE(SUM(CASE WHEN w.status='complete' THEN 1 ELSE 0 END),0)
            FROM chapters c JOIN chapter_workflows w ON w.chapter_id=c.id;
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        var chapters = reader.GetInt32(0);
        var targetWords = Convert.ToInt32(reader.GetInt64(1));
        var writtenWords = Convert.ToInt32(reader.GetInt64(2));
        var completed = Convert.ToInt32(reader.GetInt64(3));
        reader.Close();
        using var next = connection.CreateCommand();
        next.CommandText = "SELECT c.id FROM chapters c JOIN chapter_workflows w ON w.chapter_id=c.id WHERE w.status<>'complete' ORDER BY c.number LIMIT 1;";
        var nextValue = next.ExecuteScalar();
        return new(book.Id, book.Title, chapters, completed, writtenWords, targetWords,
            EstimatePages(writtenWords), EstimatePages(targetWords), nextValue is null ? null : Convert.ToInt64(nextValue));
    }

    public BookExportPreparation PrepareBookExport(string bookId, string format, string? requestedPath)
    {
        var book = Get(bookId);
        format = NormalizeExportFormat(format);
        var path = ResolveExportPath(book, requestedPath, format, null);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection);
        using var transaction = connection.BeginTransaction();
        var sources = ReadExportSources(connection, transaction, null);
        transaction.Commit();
        if (sources.Count == 0) throw new InvalidOperationException("This book has no planned chapters to export.");
        return new(book.Id, path, format, sources);
    }

    public BookExportPreparation PrepareChapterExport(string bookId, long chapterId, string format, string? requestedPath)
    {
        var book = Get(bookId);
        format = NormalizeExportFormat(format);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection);
        using var transaction = connection.BeginTransaction();
        var plan = ReadChapterPlan(connection, chapterId, transaction);
        var path = ResolveExportPath(book, requestedPath, format, plan);
        var sources = ReadExportSources(connection, transaction, [chapterId]);
        transaction.Commit();
        return new(book.Id, path, format, sources);
    }

    public BookExportReceipt ExportBookExact(string bookId, string operationId, string format, string? requestedPath,
        bool replace, IReadOnlyList<BookExportChapterSource> expectedSources) =>
        ExportExact(bookId, operationId, format, requestedPath, replace, expectedSources, null);

    public BookExportReceipt ExportChapterExact(string bookId, long chapterId, string operationId, string format,
        string? requestedPath, bool replace, IReadOnlyList<BookExportChapterSource> expectedSources) =>
        ExportExact(bookId, operationId, format, requestedPath, replace, expectedSources, chapterId);

    /// <summary>Legacy owner command. Agent and workflow paths use prepare plus exact export.</summary>
    public BookExportReceipt ExportBook(string bookId, string format, string? requestedPath, bool replace)
        => ExportBookCore(bookId, format, requestedPath, replace, null);

    private BookExportReceipt ExportBookCore(string bookId, string format, string? requestedPath, bool replace,
        IReadOnlyList<BookExportChapterSource>? expectedSources)
    {
        var book = Get(bookId);
        format = NormalizeExportFormat(format);
        var path = ResolveExportPath(book, requestedPath, format, null);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection);
        using var transaction = connection.BeginTransaction();
        using var ids = connection.CreateCommand();
        ids.Transaction = transaction;
        ids.CommandText = "SELECT id FROM chapters ORDER BY number;";
        using var rows = ids.ExecuteReader();
        var chapterIds = new List<long>();
        while (rows.Read()) chapterIds.Add(rows.GetInt64(0));
        rows.Close();
        if (chapterIds.Count == 0) throw new InvalidOperationException("This book has no planned chapters to export.");

        var builder = new StringBuilder();
        if (format == "markdown") builder.Append("# ").Append(book.Title).Append("\n\n");
        else builder.Append(book.Title).Append("\n").Append(new string('=', Math.Min(80, book.Title.Length))).Append("\n\n");
        var words = 0;
        var sources = new List<BookExportChapterSource>(chapterIds.Count);
        foreach (var chapterId in chapterIds)
        {
            var plan = ReadChapterPlan(connection, chapterId, transaction);
            sources.Add(AppendChapterExport(connection, transaction, builder, plan, format, ref words));
        }
        EnsureExpectedExportSources(sources, expectedSources);
        transaction.Commit();
        return WriteExport(book.Id, path, format, chapterIds.Count, words, builder.ToString(), replace, sources);
    }

    /// <summary>Legacy owner command. Native workflow paths use prepare plus exact export.</summary>
    public BookExportReceipt ExportChapter(string bookId, long chapterId, string format, string? requestedPath, bool replace)
        => ExportChapterCore(bookId, chapterId, format, requestedPath, replace, null);

    private BookExportReceipt ExportChapterCore(string bookId, long chapterId, string format, string? requestedPath,
        bool replace, IReadOnlyList<BookExportChapterSource>? expectedSources)
    {
        var book = Get(bookId);
        format = NormalizeExportFormat(format);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection);
        using var transaction = connection.BeginTransaction();
        var plan = ReadChapterPlan(connection, chapterId, transaction);
        var path = ResolveExportPath(book, requestedPath, format, plan);
        var builder = new StringBuilder();
        var words = 0;
        var source = AppendChapterExport(connection, transaction, builder, plan, format, ref words);
        EnsureExpectedExportSources([source], expectedSources);
        transaction.Commit();
        return WriteExport(book.Id, path, format, 1, words, builder.ToString(), replace, [source]);
    }

    public BookSimilarityReport AnalyzeChapterSimilarity(string bookId, long chapterId, double minimumScore = 0.25, int maximumFindings = 20)
    {
        if (minimumScore is < 0.1 or > 1) throw new ArgumentOutOfRangeException(nameof(minimumScore));
        if (maximumFindings is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(maximumFindings));
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureChapterSchema(connection);
        _ = ReadChapterPlan(connection, chapterId);
        var passages = ActivePassages(connection, chapterId).ToArray();
        return AnalyzeChapterSimilarity(chapterId, passages, minimumScore, maximumFindings);
    }

    private static BookSimilarityReport AnalyzeChapterSimilarity(long chapterId, PassageRow[] passages,
        double minimumScore = 0.25, int maximumFindings = 20)
    {
        var fingerprints = passages.ToDictionary(x => x.Id, x => Fingerprint(x.Content));
        var findings = new List<BookSimilarityFinding>();
        var pairs = 0;
        for (var first = 0; first < passages.Length; first++)
        {
            for (var second = first + 1; second < passages.Length; second++)
            {
                pairs++;
                var comparison = Compare(fingerprints[passages[first].Id], fingerprints[passages[second].Id]);
                var score = Math.Max(comparison.PhraseScore, comparison.ContentCosine);
                var phraseReuse = comparison.SharedFiveWordPhrases >= 8;
                var repeatedContent = comparison.SharedContentWords >= 60 && comparison.ContentCosine >= 0.45;
                if (score < minimumScore || !phraseReuse && !repeatedContent) continue;
                findings.Add(new(passages[first].Id, passages[second].Id, Math.Round(score, 3), comparison.SharedFiveWordPhrases,
                    repeatedContent && !phraseReuse ? "Likely repeated beats or paraphrase" : score >= 0.8 ? "Substantial phrase reuse" : "Possible repeated phrasing"));
            }
        }
        return new(chapterId, passages.Length, pairs, findings.OrderByDescending(x => x.Score)
            .ThenBy(x => x.FirstPassageId).Take(maximumFindings).ToArray());
    }

    private static void EnsureCandidateIsDistinct(SqliteConnection connection, long chapterId, string content,
        IReadOnlyCollection<long> excludedPassageIds, string? originalContent = null, SqliteTransaction? transaction = null)
    {
        EnsureNoInternalDuplicateParagraphs(content);
        var candidate = Fingerprint(content);
        var original = originalContent is null ? null : Fingerprint(originalContent);
        long? priorChapterId;
        using (var previous = connection.CreateCommand())
        {
            previous.Transaction = transaction;
            previous.CommandText = "SELECT p.id FROM chapters c JOIN chapters p ON p.number=c.number-1 WHERE c.id=$chapter;";
            previous.Parameters.AddWithValue("$chapter", chapterId);
            priorChapterId = previous.ExecuteScalar() as long?;
        }
        var comparisons = ActivePassages(connection, chapterId, transaction)
            .Select(x => (Passage: x, Scope: "current chapter"));
        if (priorChapterId is { } priorId)
            comparisons = comparisons.Concat(ActivePassages(connection, priorId, transaction).Select(x => (Passage: x, Scope: "previous chapter")));
        foreach (var (passage, scope) in comparisons)
        {
            if (scope == "current chapter" && excludedPassageIds.Contains(passage.Id)) continue;
            var existing = Fingerprint(passage.Content);
            var comparison = Compare(candidate, existing);
            // A long candidate can dilute a verbatim copied boundary with enough new prose to push the proportional
            // score below 50%. Reject either strong proportional reuse or a large absolute copied block.
            if (IsMaterialDuplicate(comparison))
            {
                if (original is not null)
                {
                    var before = Compare(original, existing);
                    var candidateScore = Math.Max(comparison.PhraseScore, comparison.ContentCosine);
                    var originalScore = Math.Max(before.PhraseScore, before.ContentCosine);
                    var neverWorse = comparison.SharedFiveWordPhrases <= before.SharedFiveWordPhrases &&
                                     comparison.SharedContentWords <= before.SharedContentWords &&
                                     candidateScore <= originalScore;
                    var measurableReduction = before.SharedFiveWordPhrases - comparison.SharedFiveWordPhrases >= 4 ||
                                              originalScore - candidateScore >= 0.03;
                    if (IsMaterialDuplicate(before) && neverWorse && measurableReduction) continue;
                }
                var score = Math.Max(comparison.PhraseScore, comparison.ContentCosine);
                var repeatedWording = comparison.SharedFiveWordPhrases >= 12 ? RepeatedWording(candidate, existing) : "";
                throw new InvalidOperationException($"The proposed prose substantially duplicates passage {passage.Id} in the {scope}, or paraphrases the same material ({score:P0} transient similarity). Revise the passage before saving it.{repeatedWording}");
            }
        }
    }

    private static string RepeatedWording(TextFingerprint candidate, TextFingerprint existing)
    {
        // This is repair feedback after rejection, not another admission threshold. Select in candidate order,
        // skip overlapping word spans, and never echo a whole passage or suggest vector-only matches are verbatim.
        const int maximumCharacters = 120;
        var words = candidate.Normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var phrases = new List<string>(3);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var characters = 0;
        for (var index = 0; index + 5 <= words.Length && phrases.Count < 3; index++)
        {
            var phrase = string.Join(' ', words, index, 5);
            var additional = phrase.Length + 2 + (phrases.Count > 0 ? 2 : 0);
            if (!existing.FiveWordPhrases.Contains(phrase) || selected.Contains(phrase) ||
                characters + additional > maximumCharacters) continue;
            phrases.Add("\"" + phrase + "\"");
            selected.Add(phrase);
            characters += additional;
            index += 4;
        }
        return phrases.Count == 0 ? "" : " Shared five-word samples (normalized): " + string.Join("; ", phrases);
    }

    private static bool IsMaterialDuplicate(TextComparison comparison)
    {
        var repeatedPhrases = comparison.SharedFiveWordPhrases >= 12 && comparison.PhraseScore >= 0.5 ||
                              comparison.SharedFiveWordPhrases >= 30;
        // Recurring names, setting terms, and scene mechanics can produce a moderate cosine score even when
        // the events and wording are new. Admission rejects strong content-vector overlap only; the lower
        // threshold remains useful as transient evidence for the semantic chapter auditor above.
        var repeatedContent = comparison.SharedContentWords >= 80 &&
                              comparison.SharedContentCoverage >= 0.60 && comparison.ContentCosine >= 0.55;
        return repeatedPhrases || repeatedContent;
    }

    private static void EnsureNoInternalDuplicateParagraphs(string content)
    {
        var paragraphs = Regex.Split(content.Trim(), @"(?:\r?\n){2,}")
            .Select(x => x.Trim())
            .Where(x => CountWords(x) >= 35)
            .Select(x => (Text: x, Fingerprint: Fingerprint(x)))
            .ToArray();
        for (var first = 0; first < paragraphs.Length; first++)
        {
            for (var second = first + 1; second < paragraphs.Length; second++)
            {
                var comparison = Compare(paragraphs[first].Fingerprint, paragraphs[second].Fingerprint);
                var repeatedPhrases = comparison.SharedFiveWordPhrases >= 12 && comparison.PhraseScore >= 0.65;
                var repeatedContent = comparison.SharedContentWords >= 45 &&
                                      comparison.SharedContentCoverage >= 0.75 && comparison.ContentCosine >= 0.75;
                if (repeatedPhrases || repeatedContent)
                    throw new InvalidOperationException("The proposed prose repeats a paragraph within itself. Remove the duplicated beat before saving it.");
            }
        }
    }

    private static BookExportChapterSource AppendChapterExport(SqliteConnection connection, SqliteTransaction transaction,
        StringBuilder builder, BookChapterPlan plan, string format, ref int words)
    {
        if (format == "markdown") builder.Append("## Chapter ").Append(plan.Number).Append(": ").Append(plan.Title).Append("\n\n");
        else builder.Append("Chapter ").Append(plan.Number).Append(": ").Append(plan.Title).Append("\n")
            .Append(new string('-', Math.Min(80, plan.Title.Length + 12))).Append("\n\n");
        var chapterWords = 0;
        var passages = ActivePassages(connection, plan.ChapterId, transaction).ToArray();
        foreach (var passage in passages)
        {
            builder.Append(passage.Content.Trim()).Append("\n\n");
            words += passage.WordCount;
            chapterWords += passage.WordCount;
        }
        var revision = ReadWorkflowChapterRevision(connection, transaction, plan.ChapterId);
        object? reviewedValue = null;
        if (TableExists(connection, "chapter_reviews", transaction))
        {
            using var reviewed = connection.CreateCommand();
            reviewed.Transaction = transaction;
            reviewed.CommandText = "SELECT workflow_revision FROM chapter_reviews WHERE chapter_id=$chapter;";
            reviewed.Parameters.AddWithValue("$chapter", plan.ChapterId);
            reviewedValue = reviewed.ExecuteScalar();
        }
        long? reviewedRevision = reviewedValue is null or DBNull ? null : Convert.ToInt64(reviewedValue);
        return new(plan.ChapterId, plan.Number, revision, reviewedRevision, passages.Length, chapterWords);
    }

    private static IReadOnlyList<BookExportChapterSource> ReadExportSources(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyList<long>? selectedChapterIds)
    {
        var ids = selectedChapterIds;
        if (ids is null)
        {
            using var query = connection.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = "SELECT id FROM chapters ORDER BY number;";
            using var rows = query.ExecuteReader();
            var found = new List<long>();
            while (rows.Read()) found.Add(rows.GetInt64(0));
            ids = found;
        }
        var sources = new List<BookExportChapterSource>(ids.Count);
        foreach (var chapterId in ids)
        {
            var plan = ReadChapterPlan(connection, chapterId, transaction);
            var passages = ActivePassages(connection, chapterId, transaction).ToArray();
            var revision = ReadWorkflowChapterRevision(connection, transaction, chapterId);
            object? reviewedValue = null;
            if (TableExists(connection, "chapter_reviews", transaction))
            {
                using var reviewed = connection.CreateCommand();
                reviewed.Transaction = transaction;
                reviewed.CommandText = "SELECT workflow_revision FROM chapter_reviews WHERE chapter_id=$chapter;";
                reviewed.Parameters.AddWithValue("$chapter", chapterId);
                reviewedValue = reviewed.ExecuteScalar();
            }
            long? reviewedRevision = reviewedValue is null or DBNull ? null : Convert.ToInt64(reviewedValue);
            sources.Add(new(chapterId, plan.Number, revision, reviewedRevision, passages.Length,
                passages.Sum(x => x.WordCount)));
        }
        return sources;
    }

    private BookExportReceipt ExportExact(string bookId, string operationId, string format, string? requestedPath,
        bool replace, IReadOnlyList<BookExportChapterSource> expectedSources, long? chapterId)
    {
        operationId = OperationId(operationId);
        if (expectedSources is null || expectedSources.Count == 0 || expectedSources.Count > 10_000 ||
            expectedSources.Any(x => x.ChapterId < 1 || x.Number < 1 || x.ChapterRevision < 0 ||
                                     x.PassageCount < 0 || x.Words < 0) ||
            expectedSources.Select(x => x.ChapterId).Distinct().Count() != expectedSources.Count)
            throw new ArgumentException("Exact export requires a bounded distinct chapter source manifest from export preparation.");
        var book = Get(bookId);
        format = NormalizeExportFormat(format);
        var pathPlan = chapterId is { } selected ? ChapterStatus(bookId, selected) : null;
        var path = ResolveExportPath(book, requestedPath, format, pathPlan);
        var request = JsonSerializer.Serialize(new ExactExportRequest(bookId, chapterId, format, path, replace,
            expectedSources.ToArray()), CerebralJson.Options);
        var gate = chapterLocks.GetOrAdd(bookId + ":export", _ => new());
        lock (gate)
        {
            using (var connection = Open(book.DatabasePath))
            {
                EnsureExportOperationSchema(connection);
                if (ReadExportOperation(connection, operationId, request) is { } existing) return existing;
            }
            var receipt = chapterId is { } id
                ? ExportChapterCore(bookId, id, format, path, replace, expectedSources)
                : ExportBookCore(bookId, format, path, replace, expectedSources);
            using var saved = Open(book.DatabasePath);
            EnsureExportOperationSchema(saved);
            using var transaction = saved.BeginTransaction();
            using var insert = saved.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO book_export_operations(operation_id,request_json,receipt_json,created_utc)
                VALUES($operation,$request,$receipt,$now);
                """;
            insert.Parameters.AddWithValue("$operation", operationId);
            insert.Parameters.AddWithValue("$request", request);
            insert.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt, CerebralJson.Options));
            insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            insert.ExecuteNonQuery();
            transaction.Commit();
            return receipt;
        }
    }

    private static void EnsureExpectedExportSources(IReadOnlyList<BookExportChapterSource> actual,
        IReadOnlyList<BookExportChapterSource>? expected)
    {
        if (expected is null) return;
        if (!actual.SequenceEqual(expected))
            throw new BookWorkflowConflictException("The canonical manuscript changed after export preparation. Prepare the current revision and retry.");
    }

    private static BookExportReceipt? ReadExportOperation(SqliteConnection connection, string operationId, string request)
    {
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT request_json,receipt_json FROM book_export_operations WHERE operation_id=$operation;";
        query.Parameters.AddWithValue("$operation", operationId);
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        if (!string.Equals(row.GetString(0), request, StringComparison.Ordinal))
            throw new InvalidOperationException("This export operation ID is already bound to different inputs.");
        return JsonSerializer.Deserialize<BookExportReceipt>(row.GetString(1), CerebralJson.Options) ??
            throw new InvalidDataException("The saved export receipt is invalid.");
    }

    private static void EnsureExportOperationSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS book_export_operations(
                operation_id TEXT PRIMARY KEY,
                request_json TEXT NOT NULL,
                receipt_json TEXT NOT NULL,
                created_utc TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    private sealed record ExactExportRequest(string BookId, long? ChapterId, string Format, string Path,
        bool Replace, IReadOnlyList<BookExportChapterSource> ChapterSources);

    private static BookExportReceipt WriteExport(string bookId, string path, string format, int chapters, int words,
        string content, bool replace, IReadOnlyList<BookExportChapterSource> sources)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        if (IsLink(directory)) throw new IOException("The export directory cannot be a link.");
        if (File.Exists(path) && !replace) throw new IOException("The export destination already exists. Choose replace explicitly or select another path.");
        var temporary = path + ".cerebral.tmp";
        File.WriteAllText(temporary, content, new UTF8Encoding(false));
        try { File.Move(temporary, path, replace); }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
        return new(bookId, path, format, chapters, words, EstimatePages(words), new FileInfo(path).Length, sources);
    }

    private static string ResolveExportPath(BookSummary book, string? requestedPath, string format, BookChapterPlan? chapter)
    {
        var root = !string.IsNullOrWhiteSpace(book.ProjectPath) ? Path.GetFullPath(book.ProjectPath) : Path.GetDirectoryName(book.DatabasePath)!;
        if (Directory.Exists(root) && IsLink(root)) throw new IOException("The book project root cannot be a link.");
        var extension = format == "markdown" ? ".md" : ".txt";
        var defaultName = chapter is null ? SafeFileName(book.Title) : $"Chapter {chapter.Number:D2} - {SafeFileName(chapter.Title)}";
        var path = string.IsNullOrWhiteSpace(requestedPath)
            ? Path.Combine(root, "Exports", defaultName + extension)
            : Path.IsPathRooted(requestedPath) ? Path.GetFullPath(requestedPath) : Path.GetFullPath(Path.Combine(root, requestedPath));
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Book exports must stay inside the book project root.");
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"A {format} export must use the {extension} extension.");
        return path;
    }

    private static string NormalizeExportFormat(string value)
    {
        value = value.Trim().ToLowerInvariant();
        return value is "markdown" or "text" ? value : throw new ArgumentException("Export format must be markdown or text.");
    }

    private static string SafeFileName(string value)
    {
        var result = string.Concat(value.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        if (result.Length > 100) result = result[..100].Trim();
        return string.IsNullOrWhiteSpace(result) ? "Book" : result;
    }

    private static int EstimatePages(int words) => words == 0 ? 0 : (int)Math.Ceiling(words / 250m);

    private static readonly HashSet<string> SimilarityStopWords = new(StringComparer.Ordinal)
    {
        "about", "after", "again", "also", "because", "been", "before", "being", "between", "could", "does", "doing",
        "from", "have", "having", "into", "just", "more", "most", "only", "other", "over", "said", "same", "should",
        "some", "such", "than", "that", "their", "them", "then", "there", "these", "they", "this", "those", "through",
        "under", "very", "what", "when", "where", "which", "while", "with", "would", "your"
    };
    private sealed record TextFingerprint(string Normalized, HashSet<string> FiveWordPhrases,
        IReadOnlyDictionary<string, int> ContentWords);
    private sealed record TextComparison(double PhraseScore, int SharedFiveWordPhrases, double ContentCosine,
        int SharedContentWords, double SharedContentCoverage);
    private static TextFingerprint Fingerprint(string value)
    {
        var words = Regex.Matches(value.ToLowerInvariant(), @"[\p{L}\p{N}]+(?:['’\-][\p{L}\p{N}]+)*", RegexOptions.CultureInvariant)
            .Select(x => x.Value).ToArray();
        var phrases = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index + 5 <= words.Length; index++) phrases.Add(string.Join(' ', words, index, 5));
        var content = words.Where(x => x.Length >= 4 && !SimilarityStopWords.Contains(x))
            .GroupBy(x => x, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
        return new(string.Join(' ', words), phrases, content);
    }

    private static TextComparison Compare(TextFingerprint first, TextFingerprint second)
    {
        if (first.Normalized.Length > 0 && string.Equals(first.Normalized, second.Normalized, StringComparison.Ordinal))
            return new(1, Math.Min(first.FiveWordPhrases.Count, second.FiveWordPhrases.Count), 1,
                first.ContentWords.Sum(x => Math.Min(x.Value, second.ContentWords.GetValueOrDefault(x.Key))), 1);
        var smaller = first.FiveWordPhrases.Count <= second.FiveWordPhrases.Count ? first.FiveWordPhrases : second.FiveWordPhrases;
        var larger = ReferenceEquals(smaller, first.FiveWordPhrases) ? second.FiveWordPhrases : first.FiveWordPhrases;
        var sharedPhrases = smaller.Count == 0 ? 0 : smaller.Count(larger.Contains);
        var phraseScore = smaller.Count == 0 ? 0 : (double)sharedPhrases / smaller.Count;
        var sharedContent = first.ContentWords.Sum(x => Math.Min(x.Value, second.ContentWords.GetValueOrDefault(x.Key)));
        var dot = first.ContentWords.Sum(x => (long)x.Value * second.ContentWords.GetValueOrDefault(x.Key));
        var firstMagnitude = Math.Sqrt(first.ContentWords.Sum(x => (double)x.Value * x.Value));
        var secondMagnitude = Math.Sqrt(second.ContentWords.Sum(x => (double)x.Value * x.Value));
        var cosine = firstMagnitude == 0 || secondMagnitude == 0 ? 0 : dot / (firstMagnitude * secondMagnitude);
        var smallerContentCount = Math.Min(first.ContentWords.Sum(x => x.Value), second.ContentWords.Sum(x => x.Value));
        var coverage = smallerContentCount == 0 ? 0 : (double)sharedContent / smallerContentCount;
        return new(phraseScore, sharedPhrases, cosine, sharedContent, coverage);
    }
}
