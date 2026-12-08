using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

public sealed record WorkflowAdmissionResourceKey(string ConversationId, WorkflowRetainedResourceKind Kind, string ResourceId);

public sealed partial class WorkflowStore
{
    private const long MaximumAdmissionReadBytes = 64L * 1024 * 1024;
    // Formats 7-13 are optional feature-on-use upgrades; initialized base format is 6.
    // ApplicationId below is a compile-time reference to the existing journal constant.
    private sealed record AdmissionColumn(string Name, string Type, bool Nullable, int PrimaryKey = 0);
    private static readonly AdmissionColumn[] AdmissionRunColumns =
    [new("id", "TEXT", true, 1), new("request_id", "TEXT", false), new("conversation_id", "TEXT", false),
        new("profile_id", "TEXT", false), new("status", "TEXT", false), new("revision", "INTEGER", false),
        new("submission", "TEXT", false), new("payload", "TEXT", false)];
    private static readonly AdmissionColumn[] AdmissionTitleColumns =
        [new("conversation_id", "TEXT", true, 1), new("title", "TEXT", false), new("revision", "INTEGER", false)];
    private static readonly AdmissionColumn[] AdmissionCheckpointColumns =
        [new("conversation_id", "TEXT", true, 1), new("source_revision", "INTEGER", false), new("run_id", "TEXT", false),
            new("effect_id", "TEXT", false), new("checkpoint", "TEXT", false), new("adopted_at", "TEXT", false)];
    private static readonly AdmissionColumn[] AdmissionCompactionColumns =
        [new("request_id", "TEXT", true, 1), new("conversation_id", "TEXT", false), new("definition_id", "TEXT", false),
            new("expected_revision", "INTEGER", false), new("requested_at", "TEXT", false),
            new("consumed_by_run_id", "TEXT", true), new("consumed_at", "TEXT", true)];

    /// <summary>Read selected existing metadata in the HOST's already-open read-only main-database
    /// snapshot. The host owns connection/transaction/root/sidecar custody and a consistent WAL view.
    /// No EventJournal constructor, open, schema initializer, migration, repair or host disposal occurs.
    /// Mode=ReadOnly does not attest native identity or guarantee zero SQLite sidecar I/O. No immutable URI.
    /// Binding is host-supplied verified metadata, not a database/epoch attestation by this method.</summary>
    public static WorkflowAdmissionSnapshot ReadAdmissionSnapshotReadOnly(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowAdmissionBinding binding, IReadOnlyList<string> runIds,
        IReadOnlyList<WorkflowAdmissionResourceKey> resourceKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection); ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(runIds); ArgumentNullException.ThrowIfNull(resourceKeys);
        _ = WorkflowAdmissionSnapshot.Create(binding, []); // Validate the closed binding before database access.
        var runs = runIds.Take(WorkflowAdmissionSnapshot.MaximumAnchors + 1).ToArray();
        var resources = resourceKeys.Take(WorkflowAdmissionSnapshot.MaximumAnchors + 1).ToArray();
        if (runs.Length > WorkflowAdmissionSnapshot.MaximumAnchors || resources.Length > WorkflowAdmissionSnapshot.MaximumAnchors)
            throw new ArgumentException("Passive admission selection exceeds its version-one bound.");
        foreach (var id in runs) Identifier(id, nameof(runIds));
        foreach (var key in resources)
        {
            ArgumentNullException.ThrowIfNull(key); Identifier(key.ConversationId, nameof(resourceKeys)); Identifier(key.ResourceId, nameof(resourceKeys));
            if (!Enum.IsDefined(key.Kind) || key.Kind != WorkflowRetainedResourceKind.CompactionRequest && key.ResourceId != key.ConversationId)
                throw new ArgumentException("Unsupported admission resource key.");
        }
        if (runs.Distinct(StringComparer.Ordinal).Count() != runs.Length || resources.Distinct().Count() != resources.Length)
            throw new ArgumentException("Duplicate passive admission selection.");
        RequireAdmissionReadConnection(connection, transaction);
        cancellationToken.ThrowIfCancellationRequested();
        var budget = new AdmissionReadBudget();
        RequireAdmissionBaseSchema(connection, transaction, budget, cancellationToken);
        var anchors = new List<WorkflowRunAdmissionAnchor>();
        foreach (var id in runs.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = ReadAdmissionRow(connection, transaction, "workflow_runs", [AdmissionRunColumns[0], AdmissionRunColumns[2], AdmissionRunColumns[6]],
                "id", id, budget, cancellationToken);
            if ((string)row[0]! != id) throw new InvalidDataException("Saved admission run identity mismatches.");
            var conversation = (string)row[1]!; Identifier(conversation, nameof(runIds));
            // One shared Engine hash owner: exact saved COLUMN TEXT, never a run DTO reserialization.
            anchors.Add(new(id, conversation, SubmissionSha((string)row[2]!)));
        }
        var resourceAnchors = new List<WorkflowRetainedResourceAnchor>();
        foreach (var key in resources.OrderBy(x => x.ConversationId, StringComparer.Ordinal).ThenBy(x => x.Kind).ThenBy(x => x.ResourceId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descriptor = AdmissionResourceDescriptor(key);
            var row = ReadAdmissionRow(connection, transaction, descriptor.Table, descriptor.Columns,
                descriptor.KeyColumn, key.ResourceId, budget, cancellationToken);
            var conversation = (string)row[key.Kind == WorkflowRetainedResourceKind.CompactionRequest ? 1 : 0]!;
            if (conversation != key.ConversationId) throw new InvalidDataException("Saved admission resource identity mismatches.");
            resourceAnchors.Add(new(key.ConversationId, key.Kind, key.ResourceId, AdmissionResourceSha(key.Kind, descriptor.Columns, row)));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return WorkflowAdmissionSnapshot.Create(binding, anchors, resourceAnchors);
    }

    /// <summary>Validate a parsed expected head snapshot against that same host-owned read transaction.
    /// Returns only actual immutable identifiers/hashes, or refuses; never truncates or repairs.</summary>
    public static WorkflowAdmissionSnapshot ValidateAdmissionSnapshotReadOnly(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowAdmissionSnapshot expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var actual = expected.ResourceFormat == 1 ? ReadAdmissionSnapshotWithSlotsReadOnly(connection, transaction, expected.Binding,
            expected.ExcludedRuns.Select(x => x.RunId).ToArray(), expected.AddressedResources.Select(x => x.Address).ToArray(),
            expected.Baselines.Select(x => x.Anchor.Address).ToArray(), cancellationToken) :
            ReadAdmissionSnapshotReadOnly(connection, transaction, expected.Binding,
            expected.ExcludedRuns.Select(x => x.RunId).ToArray(), expected.RetainedResources
                .Select(x => new WorkflowAdmissionResourceKey(x.ConversationId, x.Kind, x.ResourceId)).ToArray(), cancellationToken);
        if (!actual.ExcludedRuns.SequenceEqual(expected.ExcludedRuns) || !actual.RetainedResources.SequenceEqual(expected.RetainedResources) ||
            actual.SnapshotSha256 != expected.SnapshotSha256 || actual.ResourceFormat != expected.ResourceFormat ||
            !actual.AddressedResources.SequenceEqual(expected.AddressedResources) || !actual.Baselines.SequenceEqual(expected.Baselines))
            throw new InvalidDataException("The selected saved admission anchors changed.");
        return actual;
    }
    /// <summary>Exact addressed capture only, never "latest epoch" selection. Shares one aggregate
    /// budget for runs AND legacy/versioned resources. Host owns the already-open WAL snapshot.</summary>
    public static WorkflowAdmissionSnapshot ReadAdmissionSnapshotWithSlotsReadOnly(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowAdmissionBinding binding, IReadOnlyList<string> runIds,
        IReadOnlyList<WorkflowResourceAddress> resourceAddresses, IReadOnlyList<WorkflowResourceAddress> baselineAddresses,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runIds); ArgumentNullException.ThrowIfNull(resourceAddresses);
        ArgumentNullException.ThrowIfNull(baselineAddresses);
        _ = WorkflowAdmissionSnapshot.Create(binding, []);
        var ids = runIds.Take(WorkflowAdmissionSnapshot.MaximumAnchors + 1).ToArray();
        var addresses = resourceAddresses.Take(WorkflowAdmissionSnapshot.MaximumAnchors + 1).ToArray();
        var baselines = baselineAddresses.Take(WorkflowAdmissionSnapshot.MaximumAnchors + 1).ToArray();
        if (ids.Length > WorkflowAdmissionSnapshot.MaximumAnchors || addresses.Length > WorkflowAdmissionSnapshot.MaximumAnchors ||
            baselines.Length > WorkflowAdmissionSnapshot.MaximumAnchors || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
            addresses.Distinct().Count() != addresses.Length || baselines.Distinct().Count() != baselines.Length ||
            baselines.Any(x => !addresses.Contains(x)))
            throw new ArgumentException("Unique bounded selected addresses are required.");
        foreach (var id in ids) Identifier(id, nameof(runIds));
        foreach (var address in addresses) WorkflowAdmissionSnapshot.ValidateAddress(address);
        RequireAdmissionReadConnection(connection, transaction);
        var budget = new AdmissionReadBudget(); RequireAdmissionBaseSchema(connection, transaction, budget, cancellationToken);
        RequireAdmissionEpochFormat(connection, transaction, binding, budget, cancellationToken);
        RequireAdmissionSlotsFormat(connection, transaction, binding, budget, cancellationToken);
        var runs = new List<WorkflowRunAdmissionAnchor>();
        foreach (var id in ids.Order(StringComparer.Ordinal))
        {
            var row = ReadAdmissionRow(connection, transaction, "workflow_runs",
                [AdmissionRunColumns[0], AdmissionRunColumns[2], AdmissionRunColumns[6]], "id", id, budget, cancellationToken);
            var conversation = (string)row[1]!; Identifier(conversation, nameof(runIds));
            if ((string)row[0]! != id) throw new InvalidDataException("Saved run identity mismatches.");
            runs.Add(new(id, conversation, SubmissionSha((string)row[2]!)));
        }
        var anchors = new List<WorkflowAddressedResourceAnchor>();
        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = ReadAddressedBody(connection, transaction, address, budget, cancellationToken)
                ?? throw new KeyNotFoundException("A selected resource address is missing.");
            anchors.Add(AddressedAnchor(address, body));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return WorkflowAdmissionSnapshot.CreateWithSlots(binding, runs, anchors,
            baselines.Select(address => new WorkflowResourceBaseline(anchors.Single(x => x.Address == address))));
    }
    private static void RequireAdmissionReadConnection(SqliteConnection connection, SqliteTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection); ArgumentNullException.ThrowIfNull(transaction);
        var options = new SqliteConnectionStringBuilder(connection.ConnectionString);
        if (connection.State != ConnectionState.Open || options.Mode != SqliteOpenMode.ReadOnly ||
            !Path.IsPathFullyQualified(options.DataSource) || !ReferenceEquals(transaction.Connection, connection) ||
            transaction.IsolationLevel != IsolationLevel.Serializable)
            throw new ArgumentException("Supply the same existing ordinary read-only connection and deferred read transaction.");
    }
    private static void RequireAdmissionBaseSchema(SqliteConnection connection, SqliteTransaction transaction,
        AdmissionReadBudget budget, CancellationToken cancellationToken)
    {
        budget.Consume(16); // Header integers; the cap is logical selected values/metadata, not physical SQLite I/O.
        using (var application = AdmissionReadCommand(connection, transaction, "PRAGMA main.application_id;"))
            if (Convert.ToInt64(application.ExecuteScalar()) != EventJournal.ApplicationId)
                throw new InvalidDataException("The database is not an admitted event journal format.");
        cancellationToken.ThrowIfCancellationRequested();
        using (var version = AdmissionReadCommand(connection, transaction, "PRAGMA main.user_version;"))
        {
            var schema = Convert.ToInt64(version.ExecuteScalar());
            if (schema is < 6 or > 13) throw new InvalidDataException("Unsupported passive admission schema version.");
        }
        RequireAdmissionReadTable(connection, transaction, "workflow_runs", AdmissionRunColumns, budget, cancellationToken);
        RequireAdmissionReadTable(connection, transaction, "workflow_conversation_titles", AdmissionTitleColumns, budget, cancellationToken);
        RequireAdmissionReadTable(connection, transaction, "conversation_context_checkpoints", AdmissionCheckpointColumns, budget, cancellationToken);
        RequireAdmissionReadTable(connection, transaction, "conversation_compaction_requests", AdmissionCompactionColumns, budget, cancellationToken);
    }
    private sealed class AdmissionReadBudget
    {
        public long Remaining { get; private set; } = MaximumAdmissionReadBytes;
        public void Consume(long count)
        {
            if (count < 0 || count > Remaining) throw new InvalidDataException("Passive admission aggregate read bound exceeded.");
            Remaining -= count;
        }
    }
    private static SqliteCommand AdmissionReadCommand(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        command.CommandTimeout = 5; return command;
    }
    private static void RequireAdmissionReadTable(SqliteConnection connection, SqliteTransaction transaction, string table,
        AdmissionColumn[] expected, AdmissionReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using (var tableQuery = AdmissionReadCommand(connection, transaction,
            "SELECT type,length(CAST(sql AS BLOB)),CASE WHEN length(CAST(sql AS BLOB))<=65536 THEN sql END FROM main.sqlite_schema WHERE name=$name COLLATE BINARY;"))
        {
            tableQuery.Parameters.AddWithValue("$name", table);
            using var reader = tableQuery.ExecuteReader();
            if (!reader.Read() || reader.GetString(0) != "table" || reader.IsDBNull(1) || reader.GetInt64(1) > 65_536 ||
                reader.IsDBNull(2) || !reader.GetString(2).StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("An expected admission table is missing or unsupported.");
            budget.Consume(reader.GetInt64(1) + 32);
        }
        using var columns = AdmissionReadCommand(connection, transaction,
            "SELECT cid,name,type,\"notnull\",pk,hidden FROM pragma_table_xinfo($table,'main');");
        columns.Parameters.AddWithValue("$table", table);
        using var rows = columns.ExecuteReader(); var index = 0;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (index >= expected.Length || rows.GetInt64(0) != index || rows.GetString(1) != expected[index].Name ||
                !rows.GetString(2).Equals(expected[index].Type, StringComparison.OrdinalIgnoreCase) ||
                rows.GetInt64(3) != (expected[index].Nullable ? 0 : 1) || rows.GetInt64(4) != expected[index].PrimaryKey ||
                rows.GetInt64(5) != 0)
                throw new InvalidDataException("Unsupported admission table columns.");
            budget.Consume(32 + System.Text.Encoding.UTF8.GetByteCount(rows.GetString(1)) + System.Text.Encoding.UTF8.GetByteCount(rows.GetString(2)));
            index++;
        }
        if (index != expected.Length) throw new InvalidDataException("Required admission columns are missing.");
    }
    private static object?[] ReadAdmissionRow(SqliteConnection connection, SqliteTransaction transaction, string table,
        AdmissionColumn[] columns, string keyColumn, string key, AdmissionReadBudget budget, CancellationToken token, WorkflowAdmissionBinding? slotBinding = null)
    {
        // All identifiers originate in the closed table/column descriptors above, never input SQL.
        var bytes = string.Join("+", columns.Select(x => "COALESCE(length(CAST(\"" + x.Name + "\" AS BLOB)),0)"));
        var projection = string.Join(",", columns.Select(x => "typeof(\"" + x.Name + "\"),CASE WHEN (" + bytes +
            ")<=$maximum AND (" + bytes + ")+128<=$remaining THEN \"" + x.Name + "\" END"));
        using var command = AdmissionReadCommand(connection, transaction,
            "SELECT (" + bytes + ")," + projection + " FROM main.\"" + table + "\" WHERE \"" + keyColumn + "\"=$key COLLATE BINARY" + (slotBinding is null ? "" : " AND " + SlotWhere) + ";");
        command.Parameters.AddWithValue("$maximum", MaximumRunBytes); command.Parameters.AddWithValue("$remaining", budget.Remaining);
        command.Parameters.AddWithValue("$key", key); if (slotBinding is not null) BindAdmissionStamp(command, slotBinding); token.ThrowIfCancellationRequested();
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new KeyNotFoundException("A selected admission row is missing.");
        var length = reader.GetInt64(0);
        if (length > MaximumRunBytes || length + 128 > budget.Remaining) throw new InvalidDataException("Passive admission row/aggregate bound exceeded.");
        budget.Consume(length + 128); var result = new object?[columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            token.ThrowIfCancellationRequested(); var kind = reader.GetString(1 + i * 2);
            if (kind == "null" && columns[i].Nullable) { result[i] = null; continue; }
            if (kind != (columns[i].Type == "INTEGER" ? "integer" : "text") || reader.IsDBNull(2 + i * 2))
                throw new InvalidDataException("Unsupported admission row storage type.");
            result[i] = columns[i].Type == "INTEGER" ? reader.GetInt64(2 + i * 2) : reader.GetString(2 + i * 2);
        }
        token.ThrowIfCancellationRequested();
        if (reader.Read()) throw new InvalidDataException("Duplicate saved admission row identity.");
        return result;
    }
    private static string AdmissionResourceSha(WorkflowRetainedResourceKind kind, AdmissionColumn[] columns, object?[] row)
    {
        using var output = new MemoryStream();
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartArray(); json.WriteStringValue("cerebral.workflow-admission-resource/1"); json.WriteStringValue(kind.ToString());
            for (var i = 0; i < columns.Length; i++)
            {
                json.WriteStartArray(); json.WriteStringValue(columns[i].Name);
                if (row[i] is null) json.WriteNullValue();
                else if (row[i] is long number) json.WriteNumberValue(number);
                else json.WriteStringValue((string)row[i]!);
                json.WriteEndArray();
            }
            json.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(output.ToArray()));
    }
}
