namespace Cerebral.Worker;

public sealed partial class StateStore
{
    // Fixed owned-state projection, never an unbounded List<T> or a second baseline ledger.
    internal IReadOnlyList<(long RowId, string Id)> TaskCaptureOperationPage(string main, string coordinator,
        string project, string provider, string ns, string planId, int limit, long? before, long? through)
    {
        if (limit is < 1 or > 32 || before is <= 0 || through is < 0 || (before is null) != (through is null))
            throw new ArgumentException("Capture history requires a bounded page and its complete row cursor.");
        return WithConnection(connection =>
        {
            using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandTimeout = 1;
            command.CommandText = """
                SELECT rowid,id,length(CAST(body AS BLOB))
                FROM records
                WHERE kind='owned-task-operation'
                  AND ($before IS NULL OR rowid < $before) AND ($through IS NULL OR rowid <= $through)
                  AND CASE WHEN length(CAST(body AS BLOB)) NOT BETWEEN 1 AND 131072 THEN 1
                           WHEN NOT json_valid(body) THEN 1
                           ELSE json_extract(body,'$.capture.mainConversationId')=$main
                            AND json_extract(body,'$.capture.coordinatorConversationId')=$coordinator
                            AND json_extract(body,'$.capture.projectId')=$project
                            AND json_extract(body,'$.capture.providerFingerprint')=$provider
                            AND json_extract(body,'$.capture.plan.namespace')=$ns
                            AND json_extract(body,'$.capture.plan.recordId')=$plan END
                ORDER BY rowid DESC LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$main", main); command.Parameters.AddWithValue("$coordinator", coordinator);
            command.Parameters.AddWithValue("$project", project); command.Parameters.AddWithValue("$provider", provider);
            command.Parameters.AddWithValue("$ns", ns); command.Parameters.AddWithValue("$plan", planId);
            command.Parameters.AddWithValue("$before", before is null ? DBNull.Value : before.Value);
            command.Parameters.AddWithValue("$through", through is null ? DBNull.Value : through.Value);
            command.Parameters.AddWithValue("$limit", limit + 1);
            using var reader = command.ExecuteReader();
            var result = new List<(long RowId, string Id)>(limit + 1);
            while (reader.Read())
            {
                if (reader.IsDBNull(1) || reader.IsDBNull(2) || reader.GetInt64(2) is < 1 or > 131072)
                    throw new InvalidDataException("A saved operation reference is oversized or invalid; no complete checkpoint history was inferred.");
                var id = reader.GetString(1);
                if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl))
                    throw new InvalidDataException("A saved operation reference identity is invalid.");
                result.Add((reader.GetInt64(0), id));
            }
            return result;
        });
    }
}
