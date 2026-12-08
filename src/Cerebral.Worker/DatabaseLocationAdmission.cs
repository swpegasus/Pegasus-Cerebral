using Cerebral.Core;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker;

/// <summary>Reads compatibility before any StateStore/EventJournal constructor can create or migrate SQLite.</summary>
internal static class DatabaseLocationAdmission
{
    private static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];

    internal static string VerifyForStartup(DatabaseLocationSnapshot location)
    {
        RequireDirectory(location.DatabaseDirectoryPath);
        var main = Exists(location.DatabasePath);
        var engine = Exists(location.EngineDatabasePath);
        if (location.ExplicitSelection && location.InitializationCompleted && (!main || !engine))
            throw new InvalidDataException("An initialized selected database is missing. Preserve this root and choose an admitted existing root; it will not be recreated.");
        foreach (var path in new[] { location.DatabasePath, location.EngineDatabasePath })
            if (!Exists(path) && Sidecars.Any(suffix => Exists(path + suffix)))
                throw new InvalidDataException("The selected database root contains orphan SQLite sidecars; no database was initialized.");
        if (!main && engine)
            throw new InvalidDataException("The selected root contains workflow state without its main database.");
        if (!main)
        {
            if (location.ExplicitSelection && location.Admission == "existing")
                throw new InvalidDataException("The selected existing database root is missing its databases.");
            if (location.ExplicitSelection) RequireFreshDirectory(location);
            return "fresh-empty";
        }
        ReadMain(location.DatabasePath);
        if (!engine)
        {
            // Existing installer provisioning historically writes settings before the
            // first Worker creates its journal. Do not reinterpret that legacy layout
            // as alternate-root creation provenance. Explicit roots require the pair.
            if (location.ExplicitSelection)
                throw new InvalidDataException("The selected root has a partial database pair. Preserve it and choose another empty diagnostic root or an admitted existing pair.");
            return "legacy-main-only";
        }
        ReadEngine(location.EngineDatabasePath);
        return "existing";
    }

    internal static string VerifySelection(DatabaseLocationSnapshot candidate, string admission)
    {
        if (admission == "fresh") { RequireFreshDirectory(candidate); return "fresh-empty"; }
        if (!Exists(candidate.DatabasePath) || !Exists(candidate.EngineDatabasePath))
            throw new InvalidDataException("An existing selection requires both cerebral.db and engine.db; nothing was created.");
        return VerifyForStartup(candidate);
    }

    private static void RequireFreshDirectory(DatabaseLocationSnapshot location)
    {
        RequireDirectory(location.DatabaseDirectoryPath);
        var count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(location.DatabaseDirectoryPath))
        {
            if (++count > 4096) throw new IOException("The database-root admission enumeration exceeded its bound.");
            ScopedFilePolicy.RejectLinks(entry);
            var name = Path.GetFileName(entry);
            if (name is DatabaseLocations.RootLeaseFileName or ".state-store-create.lock") continue;
            // Do not move or delete unrelated non-database files. Only the flat
            // operational DB namespace is selected; project databases stay separate.
            if (System.Text.RegularExpressions.Regex.IsMatch(name, "\\.(?:db|sqlite|sqlite3)(?:$|-)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                throw new InvalidDataException("A fresh diagnostic database root cannot contain database files or SQLite sidecars; existing files were preserved.");
            if (name.Equals("Engine", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(entry, "selection.ini")))
                throw new InvalidDataException("A fresh database root cannot adopt prior Engine selection state.");
        }
    }

    private static void ReadMain(string path)
    {
        using var database = OpenReadOnly(path);
        using var command = database.CreateCommand();
        command.CommandTimeout = 2;
        command.CommandText = "SELECT kind,id,body FROM records LIMIT 0";
        using var reader = command.ExecuteReader();
        if (reader.FieldCount != 3)
            throw new InvalidDataException("The main database has an unsupported records contract.");
    }

    private static void ReadEngine(string path)
    {
        using var database = OpenReadOnly(path);
        using var command = database.CreateCommand();
        command.CommandTimeout = 2;
        command.CommandText = "PRAGMA application_id";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0x50434556)
            throw new InvalidDataException("The workflow database belongs to another product.");
        command.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt64(command.ExecuteScalar());
        if (version is < 1 or > Cerebral.Engine.Persistence.EventJournal.SchemaVersion)
            throw new InvalidDataException("The workflow database schema is unsupported by this Worker.");
        command.CommandText = "SELECT conversation_id,revision FROM event_streams LIMIT 0";
        using var reader = command.ExecuteReader();
        if (reader.FieldCount != 2)
            throw new InvalidDataException("The workflow database has an unsupported journal contract.");
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        using (var header = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Span<byte> signature = stackalloc byte[16];
            if (header.Length < 100) throw new InvalidDataException("An existing database is empty or incomplete; it will not be initialized.");
            header.ReadExactly(signature);
            if (!signature.SequenceEqual("SQLite format 3\0"u8))
                throw new InvalidDataException("An existing database has an invalid SQLite signature.");
        }
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private,
            Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand(); command.CommandTimeout = 2;
            command.CommandText = "PRAGMA query_only=ON"; command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static void RequireDirectory(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("The selected database root is unavailable.");
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
