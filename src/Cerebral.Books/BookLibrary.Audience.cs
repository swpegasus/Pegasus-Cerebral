using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record BookAudienceConfiguration(int MinimumReaderAge, int MaximumReaderAge,
    string ReadingComplexity, int VocabularyComplexity, int SentenceComplexity,
    int DialogueRichness, int DescriptiveRichness, int ConceptualDepth,
    string ContentMaturity, string Violence, string Profanity, string SexualContent,
    string Fright, string? Guidance);

public sealed record BookAudienceProfile(string BookId, bool Configured, int MinimumReaderAge,
    int MaximumReaderAge, string ReadingComplexity, int VocabularyComplexity,
    int SentenceComplexity, int DialogueRichness, int DescriptiveRichness,
    int ConceptualDepth, string ContentMaturity, string Violence, string Profanity,
    string SexualContent, string Fright, string? Guidance, DateTimeOffset? UpdatedAt,
    string ModelSupport);

public sealed record BookReadabilityMetrics(int Words, int Sentences, int Syllables,
    double AverageWordsPerSentence, double AverageSyllablesPerWord,
    double FleschReadingEase, double FleschKincaidGrade, double EstimatedReadingAge,
    double LongWordPercent, double DialogueWordPercent, string TargetStatus);

public sealed record BookChapterReadability(long ChapterId, int ChapterNumber, string Title,
    BookReadabilityMetrics Metrics);

public sealed record BookReadabilityReport(string BookId, BookAudienceProfile Target,
    BookReadabilityMetrics Overall, IReadOnlyList<BookChapterReadability> Chapters,
    bool EnglishApproximation, string Guidance);

public sealed partial class BookLibrary
{
    private static readonly IReadOnlySet<string> ReadingComplexities =
        new HashSet<string>(["simple", "accessible", "balanced", "rich", "advanced", "custom"], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> ContentMaturities =
        new HashSet<string>(["all-ages", "teen", "mature", "adult"], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> ViolenceLevels =
        new HashSet<string>(["none", "mild", "intense", "graphic"], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> ProfanityLevels =
        new HashSet<string>(["none", "mild", "strong"], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> SexualContentLevels =
        new HashSet<string>(["none", "romance", "implied", "explicit"], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> FrightLevels =
        new HashSet<string>(["none", "mild", "intense", "graphic"], StringComparer.Ordinal);

    public static BookAudienceConfiguration DefaultAudienceConfiguration() => new(13, 120,
        "balanced", 3, 3, 4, 4, 3, "teen", "mild", "mild", "implied", "mild", null);

    public BookAudienceProfile ConfigureAudience(string bookId, BookAudienceConfiguration configuration)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureAudienceSchema(connection);
        var normalized = NormalizeAudience(configuration);
        WriteAudience(connection, bookId, normalized);
        return ReadAudience(connection, bookId);
    }

    public BookAudienceProfile AudienceProfile(string bookId)
    {
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureAudienceSchema(connection);
        return ReadAudience(connection, bookId);
    }

    public BookReadabilityReport AnalyzeReadability(string bookId, long? chapterId = null)
    {
        if (chapterId is < 1) throw new ArgumentOutOfRangeException(nameof(chapterId));
        var book = Get(bookId);
        using var connection = Open(book.DatabasePath);
        EnsureAudienceSchema(connection);
        EnsureChapterSchema(connection);
        return AnalyzeReadability(connection, bookId, chapterId);
    }

    private static BookReadabilityReport AnalyzeReadability(SqliteConnection connection, string bookId, long? chapterId)
    {
        var target = ReadAudience(connection, bookId);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id,c.number,c.title,p.content
            FROM chapters c LEFT JOIN chapter_passages p ON p.chapter_id=c.id AND p.status='active'
            WHERE ($chapter IS NULL OR c.id=$chapter)
            ORDER BY c.number,p.position,p.id;
            """;
        command.Parameters.AddWithValue("$chapter", chapterId is null ? DBNull.Value : chapterId.Value);
        using var rows = command.ExecuteReader();
        var prose = new Dictionary<long, (int Number, string Title, List<string> Passages)>();
        while (rows.Read())
        {
            var id = rows.GetInt64(0);
            if (!prose.TryGetValue(id, out var chapter))
                prose[id] = chapter = (rows.GetInt32(1), rows.GetString(2), []);
            if (!rows.IsDBNull(3)) chapter.Passages.Add(rows.GetString(3));
        }
        if (chapterId is not null && prose.Count == 0) throw new ArgumentException("Chapter not found.");
        var chapters = prose.Select(x => new BookChapterReadability(x.Key, x.Value.Number, x.Value.Title,
                MeasureReadability(string.Join("\n\n", x.Value.Passages), target)))
            .OrderBy(x => x.ChapterNumber).ToArray();
        var combined = string.Join("\n\n", prose.OrderBy(x => x.Value.Number).SelectMany(x => x.Value.Passages));
        var overall = MeasureReadability(combined, target);
        return new(bookId, target, overall, chapters, true,
            "Readability scores are advisory English-language estimates. Use them with semantic review of voice, dialogue, description, concepts, genre vocabulary, and the configured maturity boundaries; never flatten good prose merely to hit a number.");
    }

    private static BookReadabilityMetrics MeasureReadability(string text, BookAudienceProfile target)
    {
        var words = Regex.Matches(text, @"[\p{L}\p{N}]+(?:['’\-][\p{L}\p{N}]+)*",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)).Select(x => x.Value).ToArray();
        var sentenceCount = Math.Max(0, Regex.Matches(text, """[.!?]+(?:["'”’\)\]]+)?(?=\s|$)""",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)).Count);
        if (words.Length > 0 && sentenceCount == 0) sentenceCount = 1;
        var syllables = words.Sum(EstimateEnglishSyllables);
        var averageWords = sentenceCount == 0 ? 0 : words.Length / (double)sentenceCount;
        var averageSyllables = words.Length == 0 ? 0 : syllables / (double)words.Length;
        var ease = words.Length == 0 ? 0 : 206.835 - 1.015 * averageWords - 84.6 * averageSyllables;
        var grade = words.Length == 0 ? 0 : Math.Max(0, 0.39 * averageWords + 11.8 * averageSyllables - 15.59);
        var age = words.Length == 0 ? 0 : Math.Clamp(grade + 5, 4, 120);
        var longWords = words.Length == 0 ? 0 : words.Count(x => x.Count(char.IsLetter) >= 7) * 100d / words.Length;
        var dialogueWords = Regex.Matches(text, "[\\\"“](.*?)[\\\"”]", RegexOptions.Singleline | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250)).SelectMany(x => Regex.Matches(x.Groups[1].Value,
                    @"[\p{L}\p{N}]+(?:['’\-][\p{L}\p{N}]+)*", RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)).Select(y => y.Value)).Count();
        var dialoguePercent = words.Length == 0 ? 0 : Math.Min(100, dialogueWords * 100d / words.Length);
        var status = words.Length < 100 || !target.Configured ? "insufficient-or-unconfigured" :
            age < target.MinimumReaderAge - 1 ? "below-target" :
            age > target.MaximumReaderAge + 1 ? "above-target" : "within-target";
        return new(words.Length, sentenceCount, syllables, Math.Round(averageWords, 2),
            Math.Round(averageSyllables, 2), Math.Round(ease, 2), Math.Round(grade, 2), Math.Round(age, 2),
            Math.Round(longWords, 2), Math.Round(dialoguePercent, 2), status);
    }

    private static int EstimateEnglishSyllables(string raw)
    {
        var word = new string(raw.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());
        if (word.Length == 0) return 0;
        var groups = 0; var previousVowel = false;
        foreach (var character in word)
        {
            var vowel = character is 'a' or 'e' or 'i' or 'o' or 'u' or 'y';
            if (vowel && !previousVowel) groups++;
            previousVowel = vowel;
        }
        if (word.Length > 3 && word.EndsWith('e') && !word.EndsWith("le", StringComparison.Ordinal) && groups > 1) groups--;
        return Math.Max(1, groups);
    }

    private static BookAudienceConfiguration NormalizeAudience(BookAudienceConfiguration value)
    {
        if (value.MinimumReaderAge is < 4 or > 120 || value.MaximumReaderAge is < 4 or > 120 ||
            value.MaximumReaderAge < value.MinimumReaderAge)
            throw new ArgumentException("Reader ages must define an ordered range from 4 through 120.");
        var complexity = NormalizeChoice(value.ReadingComplexity, ReadingComplexities, "reading complexity");
        var maturity = NormalizeChoice(value.ContentMaturity, ContentMaturities, "content maturity");
        var violence = NormalizeChoice(value.Violence, ViolenceLevels, "violence level");
        var profanity = NormalizeChoice(value.Profanity, ProfanityLevels, "profanity level");
        var sexual = NormalizeChoice(value.SexualContent, SexualContentLevels, "sexual-content level");
        var fright = NormalizeChoice(value.Fright, FrightLevels, "fright level");
        foreach (var dimension in new[] { value.VocabularyComplexity, value.SentenceComplexity, value.DialogueRichness,
                     value.DescriptiveRichness, value.ConceptualDepth })
            if (dimension is < 1 or > 5) throw new ArgumentException("Reading and narrative dimensions must be rated from 1 through 5.");
        if (sexual == "explicit" && (maturity != "adult" || value.MinimumReaderAge < 18))
            throw new ArgumentException("Explicit sexual content requires an adult content profile with a minimum reader age of 18.");
        var guidance = string.IsNullOrWhiteSpace(value.Guidance) ? null : NormalizeText(value.Guidance, 4_000, "audience guidance", true);
        return value with { ReadingComplexity = complexity, ContentMaturity = maturity, Violence = violence,
            Profanity = profanity, SexualContent = sexual, Fright = fright, Guidance = guidance };
    }

    private static string NormalizeChoice(string value, IReadOnlySet<string> allowed, string label)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        if (!allowed.Contains(normalized)) throw new ArgumentException($"Unsupported {label}: {value}.");
        return normalized;
    }

    private static void EnsureAudienceSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS book_audience(
                id INTEGER PRIMARY KEY CHECK(id=1),minimum_reader_age INTEGER NOT NULL,maximum_reader_age INTEGER NOT NULL,
                reading_complexity TEXT NOT NULL,vocabulary_complexity INTEGER NOT NULL,sentence_complexity INTEGER NOT NULL,
                dialogue_richness INTEGER NOT NULL,descriptive_richness INTEGER NOT NULL,conceptual_depth INTEGER NOT NULL,
                content_maturity TEXT NOT NULL,violence TEXT NOT NULL,profanity TEXT NOT NULL,sexual_content TEXT NOT NULL,
                fright TEXT NOT NULL,guidance TEXT NULL,updated_utc TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    private static void WriteAudience(SqliteConnection connection, string bookId, BookAudienceConfiguration value)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO book_audience(id,minimum_reader_age,maximum_reader_age,reading_complexity,
                vocabulary_complexity,sentence_complexity,dialogue_richness,descriptive_richness,conceptual_depth,
                content_maturity,violence,profanity,sexual_content,fright,guidance,updated_utc)
            VALUES(1,$minimum,$maximum,$complexity,$vocabulary,$sentences,$dialogue,$description,$concepts,
                $maturity,$violence,$profanity,$sexual,$fright,$guidance,$updated)
            ON CONFLICT(id) DO UPDATE SET minimum_reader_age=$minimum,maximum_reader_age=$maximum,
                reading_complexity=$complexity,vocabulary_complexity=$vocabulary,sentence_complexity=$sentences,
                dialogue_richness=$dialogue,descriptive_richness=$description,conceptual_depth=$concepts,
                content_maturity=$maturity,violence=$violence,profanity=$profanity,sexual_content=$sexual,
                fright=$fright,guidance=$guidance,updated_utc=$updated;
            """;
        command.Parameters.AddWithValue("$minimum", value.MinimumReaderAge);
        command.Parameters.AddWithValue("$maximum", value.MaximumReaderAge);
        command.Parameters.AddWithValue("$complexity", value.ReadingComplexity);
        command.Parameters.AddWithValue("$vocabulary", value.VocabularyComplexity);
        command.Parameters.AddWithValue("$sentences", value.SentenceComplexity);
        command.Parameters.AddWithValue("$dialogue", value.DialogueRichness);
        command.Parameters.AddWithValue("$description", value.DescriptiveRichness);
        command.Parameters.AddWithValue("$concepts", value.ConceptualDepth);
        command.Parameters.AddWithValue("$maturity", value.ContentMaturity);
        command.Parameters.AddWithValue("$violence", value.Violence);
        command.Parameters.AddWithValue("$profanity", value.Profanity);
        command.Parameters.AddWithValue("$sexual", value.SexualContent);
        command.Parameters.AddWithValue("$fright", value.Fright);
        command.Parameters.AddWithValue("$guidance", (object?)value.Guidance ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static BookAudienceProfile ReadAudience(SqliteConnection connection, string bookId, SqliteTransaction? transaction = null)
    {
        if (!TableExists(connection, "book_audience", transaction)) return DefaultAudience(bookId);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT minimum_reader_age,maximum_reader_age,reading_complexity,vocabulary_complexity,
                   sentence_complexity,dialogue_richness,descriptive_richness,conceptual_depth,
                   content_maturity,violence,profanity,sexual_content,fright,guidance,updated_utc
            FROM book_audience WHERE id=1;
            """;
        using var row = command.ExecuteReader();
        if (!row.Read()) return DefaultAudience(bookId);
        return new(bookId, true, row.GetInt32(0), row.GetInt32(1), row.GetString(2), row.GetInt32(3),
            row.GetInt32(4), row.GetInt32(5), row.GetInt32(6), row.GetInt32(7), row.GetString(8),
            row.GetString(9), row.GetString(10), row.GetString(11), row.GetString(12),
            row.IsDBNull(13) ? null : row.GetString(13), DateTimeOffset.Parse(row.GetString(14)),
            "Requested guidance is passed to the selected text model. Provider or model support is not inferred from its name; a refusal or unsupported boundary is reported as an actual generation failure.");
    }

    private static BookAudienceProfile DefaultAudience(string bookId)
    {
        var value = DefaultAudienceConfiguration();
        return new(bookId, false, value.MinimumReaderAge, value.MaximumReaderAge, value.ReadingComplexity,
            value.VocabularyComplexity, value.SentenceComplexity, value.DialogueRichness,
            value.DescriptiveRichness, value.ConceptualDepth, value.ContentMaturity, value.Violence,
            value.Profanity, value.SexualContent, value.Fright, value.Guidance, null,
            "No author-configured audience profile exists. Neutral defaults are supplied as reversible guidance until one is saved.");
    }

    private static string AudienceGuidance(SqliteConnection connection, string bookId)
    {
        var profile = ReadAudience(connection, bookId);
        var configured = profile.Configured ? "Author-configured" : "Default, not yet author-configured";
        var custom = string.IsNullOrWhiteSpace(profile.Guidance) ? "" : $" Custom guidance: {profile.Guidance}";
        return $"Reader and content target ({configured}): ages {profile.MinimumReaderAge}-{(profile.MaximumReaderAge >= 120 ? "adult" : profile.MaximumReaderAge)}, " +
            $"reading complexity {profile.ReadingComplexity}; vocabulary {profile.VocabularyComplexity}/5; sentence structure {profile.SentenceComplexity}/5; " +
            $"dialogue richness {profile.DialogueRichness}/5; descriptive and sensory richness for settings, objects, and experiences {profile.DescriptiveRichness}/5; " +
            $"conceptual depth {profile.ConceptualDepth}/5. Content maturity {profile.ContentMaturity}; violence {profile.Violence}; profanity {profile.Profanity}; " +
            $"sexual content {profile.SexualContent}; fright or horror {profile.Fright}.{custom} Preserve clarity for the target reader without flattening voice, dialogue, or useful detail.";
    }
}
