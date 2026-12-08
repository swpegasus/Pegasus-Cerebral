using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Cerebral.Books;

public sealed record StoryReferenceLibrarySummary(string Id, string Title, int ContentVersion, int ModuleCount, string DatabasePath);
public sealed record StoryReferenceModule(string LibraryId, string Id, string Level, string Family, string Title,
    string Purpose, string Keywords, int Version);
public sealed record StoryReferenceTemplate(string LibraryId, string Id, string Title, string Description, string Scope,
    IReadOnlyList<string> ModuleIds);
public sealed record StoryReferenceContext(string LibraryId, string Content, int Utf8Bytes,
    IReadOnlyList<string> ModuleIds, bool Truncated);

/// <summary>Owns reusable story guidance independently from every developing BookBible.db.</summary>
public sealed class StoryReferenceLibrary(string dataDirectory)
{
    private const long MaximumDatabaseBytes = 128L * 1024 * 1024;
    private const int MaximumModules = 5_000;
    private const int MaximumModuleBytes = 256 * 1024;
    private const int MaximumContextBytes = 64 * 1024;
    private readonly string root = Path.Combine(Path.GetFullPath(dataDirectory), "ReferenceLibraries");

    public string DirectoryPath => root;

    public void EnsureBundled(string sourcePath)
    {
        if (!File.Exists(sourcePath)) return;
        using var source = Open(sourcePath);
        var summary = Inspect(source, sourcePath);
        if (Find(summary.Id) is not null) return;
        _ = Import(sourcePath);
    }

    public StoryReferenceLibrarySummary Import(string sourcePath)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(sourcePath) || IsLink(sourcePath)) throw new FileNotFoundException("Select an existing ordinary SQLite reference-library file.", sourcePath);
        if (new FileInfo(sourcePath).Length is < 1 or > MaximumDatabaseBytes) throw new InvalidDataException("Reference library must be 1 byte to 128 MiB.");
        StoryReferenceLibrarySummary sourceSummary;
        using (var source = Open(sourcePath)) sourceSummary = Inspect(source, sourcePath);
        Directory.CreateDirectory(root);
        var folder = Path.Combine(root, sourceSummary.Id);
        if (Directory.Exists(folder)) throw new IOException("A reference library with this ID is already installed.");
        var incoming = Path.Combine(root, ".incoming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(incoming);
        var staged = Path.Combine(incoming, "StoryArchitectureLibrary.db");
        try
        {
            File.Copy(sourcePath, staged, false);
            StoryReferenceLibrarySummary copied;
            using (var connection = Open(staged)) copied = Inspect(connection, staged);
            if (copied.Id != sourceSummary.Id || copied.ContentVersion != sourceSummary.ContentVersion || copied.ModuleCount != sourceSummary.ModuleCount)
                throw new InvalidDataException("The reference library changed while it was imported.");
            Directory.Move(incoming, folder);
            return copied with { DatabasePath = Path.Combine(folder, "StoryArchitectureLibrary.db") };
        }
        finally { if (Directory.Exists(incoming)) Directory.Delete(incoming, true); }
    }

    public IReadOnlyList<StoryReferenceLibrarySummary> List()
    {
        if (!Directory.Exists(root)) return [];
        var result = new List<StoryReferenceLibrarySummary>();
        foreach (var folder in Directory.EnumerateDirectories(root).Take(100))
        {
            if (IsLink(folder) || Path.GetFileName(folder).StartsWith(".incoming-", StringComparison.Ordinal)) continue;
            var path = Path.Combine(folder, "StoryArchitectureLibrary.db");
            try
            {
                using var connection = Open(path);
                var summary = Inspect(connection, path);
                if (summary.Id == Path.GetFileName(folder)) result.Add(summary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException) { }
        }
        return result.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public IReadOnlyList<StoryReferenceModule> Search(string? libraryId, string query, string? level, string? family, int limit)
    {
        query = Clean(query, 2_000, "reference search");
        if (limit is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(limit));
        // Agents naturally describe a planning problem with several words. Treat those words as
        // ranked alternatives instead of requiring the database to contain the whole phrase.
        // Keep the complete phrase first so an exact title or purpose still ranks highest.
        var patterns = new[] { query }.Concat(Regex.Matches(query, @"[\p{L}\p{N}][\p{L}\p{N}'-]*")
                .Select(match => match.Value).Where(term => term.Length >= 2))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(13).ToArray();
        var result = new List<StoryReferenceModule>();
        foreach (var library in SelectLibraries(libraryId))
        {
            using var connection = Open(library.DatabasePath);
            using var command = connection.CreateCommand();
            var matches = new List<string>();
            var scores = new List<string>();
            for (var i = 0; i < patterns.Length; i++)
            {
                var parameter = "$query" + i;
                matches.Add($"(title LIKE {parameter} ESCAPE '\\' OR purpose LIKE {parameter} ESCAPE '\\' OR keywords_json LIKE {parameter} ESCAPE '\\' OR body LIKE {parameter} ESCAPE '\\')");
                var phraseWeight = i == 0 ? 2 : 1;
                scores.Add($"(CASE WHEN title LIKE {parameter} ESCAPE '\\' THEN {8 * phraseWeight} ELSE 0 END + " +
                           $"CASE WHEN purpose LIKE {parameter} ESCAPE '\\' THEN {4 * phraseWeight} ELSE 0 END + " +
                           $"CASE WHEN keywords_json LIKE {parameter} ESCAPE '\\' THEN {6 * phraseWeight} ELSE 0 END + " +
                           $"CASE WHEN body LIKE {parameter} ESCAPE '\\' THEN {phraseWeight} ELSE 0 END)");
                command.Parameters.AddWithValue(parameter, "%" + EscapeLike(patterns[i]) + "%");
            }
            command.CommandText = $"""
                SELECT id,level,family,title,purpose,keywords_json,version
                FROM architecture_modules
                WHERE ($level IS NULL OR level=$level) AND ($family IS NULL OR family=$family)
                  AND ({string.Join(" OR ", matches)})
                ORDER BY ({string.Join(" + ", scores)}) DESC, level,family,title
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$level", (object?)Optional(level, 100, "level") ?? DBNull.Value);
            command.Parameters.AddWithValue("$family", (object?)Optional(family, 100, "family") ?? DBNull.Value);
            command.Parameters.AddWithValue("$limit", limit - result.Count);
            using var reader = command.ExecuteReader();
            while (reader.Read()) result.Add(new(library.Id, reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6)));
            if (result.Count >= limit) break;
        }
        return result;
    }

    public IReadOnlyList<StoryReferenceTemplate> Templates(string? libraryId)
    {
        var result = new List<StoryReferenceTemplate>();
        foreach (var library in SelectLibraries(libraryId))
        {
            using var connection = Open(library.DatabasePath);
            using var templates = connection.CreateCommand();
            templates.CommandText = "SELECT id,title,description,scope FROM architecture_templates ORDER BY title LIMIT 200;";
            var rows = new List<(string Id, string Title, string Description, string Scope)>();
            using (var reader = templates.ExecuteReader())
            {
                while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
            foreach (var row in rows)
                result.Add(new(library.Id, row.Id, row.Title, row.Description, row.Scope, TemplateModules(connection, row.Id)));
        }
        return result;
    }

    public StoryReferenceContext Read(string libraryId, IReadOnlyList<string> moduleIds, int maximumUtf8Bytes)
    {
        if (moduleIds.Count is < 1 or > 8) throw new ArgumentException("Select 1-8 reference module IDs.");
        maximumUtf8Bytes = Math.Clamp(maximumUtf8Bytes, 512, MaximumContextBytes);
        var library = Require(libraryId);
        var pieces = new List<(string Id, string Title, string Purpose, string Body)>();
        using var connection = Open(library.DatabasePath);
        foreach (var id in moduleIds.Distinct(StringComparer.Ordinal))
        {
            ValidateId(id, "module ID");
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT title,purpose,body FROM architecture_modules WHERE id=$id;";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new ArgumentException("Reference module not found: " + id);
            pieces.Add((id, reader.GetString(0), reader.GetString(1), Clean(reader.GetString(2), MaximumModuleBytes, "module body")));
        }
        var builder = new StringBuilder("Reusable story architecture reference. This guidance is not book canon or an author-approved story fact.\n");
        var included = new List<string>(); var truncated = false;
        foreach (var piece in pieces)
        {
            var section = $"\n[{piece.Title}]\nPurpose: {piece.Purpose}\n{piece.Body.Trim()}\n";
            if (Encoding.UTF8.GetByteCount(builder.ToString() + section) > maximumUtf8Bytes) { truncated = true; break; }
            builder.Append(section); included.Add(piece.Id);
        }
        var content = builder.ToString().Trim();
        return new(library.Id, content, Encoding.UTF8.GetByteCount(content), included, truncated);
    }

    private IReadOnlyList<StoryReferenceLibrarySummary> SelectLibraries(string? id) => id is null ? List() : [Require(id)];
    private StoryReferenceLibrarySummary Require(string id) => Find(id) ?? throw new ArgumentException("Reference library not found.");
    private StoryReferenceLibrarySummary? Find(string id)
    {
        ValidateId(id, "library ID");
        return List().FirstOrDefault(x => x.Id == id);
    }

    private static StoryReferenceLibrarySummary Inspect(SqliteConnection connection, string path)
    {
        using var integrity = connection.CreateCommand(); integrity.CommandText = "PRAGMA quick_check;";
        if (!string.Equals(integrity.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Reference library SQLite check failed.");
        using var info = connection.CreateCommand();
        info.CommandText = "SELECT id,schema_version,content_version,title,module_count FROM library_info LIMIT 2;";
        using var reader = info.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("Reference library has no library_info row.");
        var id = reader.GetString(0); ValidateId(id, "library ID");
        var schema = reader.GetInt32(1); var version = reader.GetInt32(2);
        var title = Clean(reader.GetString(3), 200, "library title");
        var declared = reader.GetInt32(4);
        if (reader.Read() || schema != 1 || version < 1 || declared is < 1 or > MaximumModules)
            throw new InvalidDataException("Reference library identity or schema is unsupported.");
        reader.Close();
        using var modules = connection.CreateCommand();
        modules.CommandText = "SELECT COUNT(*),COALESCE(MAX(length(CAST(body AS BLOB))),0) FROM architecture_modules;";
        using var values = modules.ExecuteReader(); values.Read();
        if (values.GetInt32(0) != declared || values.GetInt64(1) > MaximumModuleBytes)
            throw new InvalidDataException("Reference library module count or body size is invalid.");
        return new(id, title, version, declared, path);
    }

    private static IReadOnlyList<string> TemplateModules(SqliteConnection connection, string templateId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT module_id FROM architecture_template_modules WHERE template_id=$id ORDER BY sequence LIMIT 100;";
        command.Parameters.AddWithValue("$id", templateId);
        using var reader = command.ExecuteReader(); var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    private static SqliteConnection Open(string path)
    {
        if (!File.Exists(path) || IsLink(path)) throw new FileNotFoundException("Reference library database is unavailable.", path);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 5
        }.ToString());
        connection.Open();
        using var setup = connection.CreateCommand(); setup.CommandText = "PRAGMA query_only=ON; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;"; setup.ExecuteNonQuery();
        return connection;
    }

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
    private static string? Optional(string? value, int maximum, string label) => string.IsNullOrWhiteSpace(value) ? null : Clean(value, maximum, label);
    private static string Clean(string value, int maximum, string label)
    {
        var cleaned = new string(value.Where(c => c is '\n' or '\r' or '\t' || !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length < 1 || Encoding.UTF8.GetByteCount(cleaned) > maximum) throw new InvalidDataException($"{label} is empty or exceeds its bound.");
        return cleaned;
    }
    private static void ValidateId(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new InvalidDataException($"{label} is invalid.");
    }
    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
