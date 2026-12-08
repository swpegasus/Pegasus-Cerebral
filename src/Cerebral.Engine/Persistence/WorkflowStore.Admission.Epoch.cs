using System.Globalization;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

public sealed partial class WorkflowStore
{
    // Feature-local format: never advance/downgrade the journal's optional formats 6-13.
    private const string AdmissionRunsTable = "workflow_admission_runs_v1";
    private const string AdmissionResourcesTable = "workflow_admission_resources_v1";
    private const string AdmissionRunsDdl = "CREATE TABLE workflow_admission_runs_v1 (" +
        "run_id TEXT NOT NULL PRIMARY KEY, conversation_id TEXT NOT NULL, " +
        "data_identity_sha256 TEXT NOT NULL CHECK(length(data_identity_sha256)=64), " +
        "epoch INTEGER NOT NULL CHECK(typeof(epoch)='integer' AND epoch>0), " +
        "required_head_sha256 TEXT NOT NULL CHECK(length(required_head_sha256)=64), " +
        "submission_sha256 TEXT NOT NULL CHECK(length(submission_sha256)=64));";
    private const string AdmissionResourcesDdl = "CREATE TABLE workflow_admission_resources_v1 (" +
        "kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 2), conversation_id TEXT NOT NULL, resource_id TEXT NOT NULL, " +
        "data_identity_sha256 TEXT NOT NULL CHECK(length(data_identity_sha256)=64), " +
        "epoch INTEGER NOT NULL CHECK(typeof(epoch)='integer' AND epoch>0), " +
        "required_head_sha256 TEXT NOT NULL CHECK(length(required_head_sha256)=64), " +
        "row_sha256 TEXT NOT NULL CHECK(length(row_sha256)=64), PRIMARY KEY(kind,conversation_id,resource_id));";
    private static readonly AdmissionColumn[] AdmissionStampColumns =
        [new("run_id", "TEXT", false, 1), new("conversation_id", "TEXT", false), new("data_identity_sha256", "TEXT", false),
            new("epoch", "INTEGER", false), new("required_head_sha256", "TEXT", false), new("submission_sha256", "TEXT", false)];
    private static readonly AdmissionColumn[] AdmissionResourceStampColumns =
        [new("kind", "INTEGER", false, 1), new("conversation_id", "TEXT", false, 2), new("resource_id", "TEXT", false, 3),
            new("data_identity_sha256", "TEXT", false), new("epoch", "INTEGER", false),
            new("required_head_sha256", "TEXT", false), new("row_sha256", "TEXT", false)];
    private sealed class FreshAdmissionIntent(string id, string conversation)
    {
        public string Id { get; } = id;
        public string Conversation { get; } = conversation;
        public string? SubmissionText { get; set; }
        public bool Consumed { get; set; }
    }
    private sealed record AdmissionResourceProof(string? BeforeSha, bool HadMarker);

    /// <summary>Explicit transition initialization ONLY, after the host has independently admitted
    /// its required head/data and exclusive owner custody. Never called by a lookup, reader, denied
    /// action, Run or recovery. This creates empty feature tables, not provenance for old rows.</summary>
    public void InitializeAdmissionEpoch()
    {
        if (Admission.IsLegacy) throw new InvalidOperationException("A required admitted transition is necessary.");
        Admission.Execute(new(WorkflowAdmissionOperation.Maintenance), context =>
        journal.Transact((connection, transaction) =>
        {
            Admission.RequireContext(context);
            var budget = new AdmissionReadBudget();
            RequireAdmissionBaseSchema(connection, transaction, budget, default);
            using var query = AdmissionReadCommand(connection, transaction,
                "SELECT count(*) FROM main.sqlite_schema WHERE name IN ('workflow_admission_runs_v1','workflow_admission_resources_v1') COLLATE BINARY;");
            var count = Convert.ToInt64(query.ExecuteScalar());
            if (count == 0)
            {
                using var create = AdmissionReadCommand(connection, transaction, AdmissionRunsDdl + AdmissionResourcesDdl);
                create.ExecuteNonQuery();
            }
            else if (count != 2) throw new InvalidDataException("The admission feature is partial; repair is forbidden.");
            RequireAdmissionEpochFormat(connection, transaction, Admission.Snapshot!.Binding, budget, default);
            return true;
        })).RequireValue();
    }

    /// <summary>Selected current stamps only, in the host's already-open read-only snapshot.
    /// Unlike retained-anchor capture, this refuses an absent feature or unproven selected row.
    /// It neither initializes nor attests the outside-rollback head; the host owns that binding.
    /// A stamp is provenance only; the required exclusion policy still independently denies execution.</summary>
    public static IReadOnlyList<WorkflowRunAdmissionStamp> ReadCurrentAdmissionStampsReadOnly(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowAdmissionBinding binding, IReadOnlyList<string> runIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runIds); _ = WorkflowAdmissionSnapshot.Create(binding, []);
        RequireAdmissionReadConnection(connection, transaction);
        var ids = runIds.Take(WorkflowAdmissionSnapshot.MaximumAnchors + 1).ToArray();
        if (ids.Length > WorkflowAdmissionSnapshot.MaximumAnchors || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ArgumentException("Current admission selections must be unique and bounded.");
        foreach (var id in ids) Identifier(id, nameof(runIds));
        cancellationToken.ThrowIfCancellationRequested(); var budget = new AdmissionReadBudget();
        RequireAdmissionBaseSchema(connection, transaction, budget, cancellationToken);
        RequireAdmissionEpochFormat(connection, transaction, binding, budget, cancellationToken);
        var result = new List<WorkflowRunAdmissionStamp>();
        foreach (var id in ids.Order(StringComparer.Ordinal))
            result.Add(ReadCurrentAdmissionStamp(connection, transaction, binding, id, budget, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested(); return result.AsReadOnly();
    }
    private static WorkflowAdmissionDeniedException EpochDenied(WorkflowAdmissionBinding binding,
        WorkflowAdmissionDenialCode code = WorkflowAdmissionDenialCode.ProvenanceMissing) => new(new(code, binding.Epoch));
    private static void RequireAdmissionEpochFormat(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowAdmissionBinding binding, AdmissionReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            RequireAdmissionBaseSchema(connection, transaction, budget, token);
            RequireAdmissionReadTable(connection, transaction, AdmissionRunsTable, AdmissionStampColumns, budget, token);
            RequireAdmissionReadTable(connection, transaction, AdmissionResourcesTable, AdmissionResourceStampColumns, budget, token);
            foreach (var definition in new[] { (AdmissionRunsTable, AdmissionRunsDdl), (AdmissionResourcesTable, AdmissionResourcesDdl) })
            {
                using var schema = AdmissionReadCommand(connection, transaction,
                    "SELECT CASE WHEN length(CAST(sql AS BLOB))<=65536 THEN sql END FROM main.sqlite_schema WHERE name=$name COLLATE BINARY;");
                schema.Parameters.AddWithValue("$name", definition.Item1);
                if (schema.ExecuteScalar() is not string sql || sql != definition.Item2.TrimEnd(';'))
                    throw new InvalidDataException("Unsupported admission feature definition.");
                budget.Consume(32 + System.Text.Encoding.UTF8.GetByteCount(sql));
            }
        }
        catch (InvalidDataException) { throw EpochDenied(binding, WorkflowAdmissionDenialCode.BindingInvalid); }
    }
    private static WorkflowRunAdmissionStamp ReadCurrentAdmissionStamp(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowAdmissionBinding binding, string id, AdmissionReadBudget budget, CancellationToken token = default)
    {
        object?[] stamp, row;
        try
        {
            stamp = ReadAdmissionRow(connection, transaction, AdmissionRunsTable, AdmissionStampColumns, "run_id", id, budget, token);
            row = ReadAdmissionRow(connection, transaction, "workflow_runs", [AdmissionRunColumns[0], AdmissionRunColumns[2], AdmissionRunColumns[6]],
                "id", id, budget, token);
        }
        catch (KeyNotFoundException) { throw EpochDenied(binding); }
        catch (InvalidDataException) { throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch); }
        var actualBinding = new WorkflowAdmissionBinding((string)stamp[2]!, (long)stamp[3]!, (string)stamp[4]!);
        if (actualBinding != binding) throw EpochDenied(binding, WorkflowAdmissionDenialCode.EpochMismatch);
        if ((string)stamp[0]! != id || (string)row[0]! != id || (string)stamp[1]! != (string)row[1]! ||
            (string)stamp[5]! != SubmissionSha((string)row[2]!))
            throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        return new(id, (string)row[1]!, binding, (string)stamp[5]!);
    }
    internal void RequireCurrentAdmission(string id)
    {
        Admission.RequirePolicy(operationContext);
        if (Admission.IsLegacy) return;
        using var connection = journal.Open(); using var transaction = connection.BeginTransaction(deferred: true);
        var binding = Admission.Snapshot?.Binding ?? throw new InvalidOperationException("A required admission binding is absent.");
        var budget = new AdmissionReadBudget(); RequireAdmissionEpochFormat(connection, transaction, binding, budget, default);
        if (UsesSlots) RequireAdmissionSlotsFormat(connection, transaction, binding, budget, default);
        var stamp = ReadCurrentAdmissionStamp(connection, transaction, binding, id, budget);
        Admission.Check(operationContext, new(id, stamp.ConversationId, stamp.AcceptedSubmissionSha256));
    }
    private static void ConfigureAdmissionQueries(SqliteConnection connection, WorkflowAdmissionController owner)
    {
        connection.CreateFunction<string, bool>("workflow_admission_excluded", owner.Excluded, isDeterministic: true);
        connection.CreateFunction<string?, string?>("workflow_admission_sha", text => text is not null &&
            System.Text.Encoding.UTF8.GetByteCount(text) <= MaximumRunBytes ? SubmissionSha(text) : null, isDeterministic: true);
    }
    private static string EpochEligibility(WorkflowAdmissionController owner, string alias)
    {
        if (alias is not ("workflow_runs" or "run" or "p" or "child")) throw new ArgumentException("Closed admission SQL alias required.");
        var exclusion = "workflow_admission_excluded(" + alias + ".id)=0";
        if (owner.IsLegacy) return exclusion;
        var binding = owner.Snapshot?.Binding ?? throw new InvalidOperationException("A required admission binding is absent.");
        // Only previously validated lowercase hashes/invariant integer and closed aliases enter SQL.
        return exclusion + " AND EXISTS(SELECT 1 FROM main.workflow_admission_runs_v1 admission WHERE admission.run_id=" + alias + ".id" +
            " AND admission.conversation_id=" + alias + ".conversation_id AND admission.data_identity_sha256='" + binding.DataIdentitySha256 +
            "' AND admission.epoch=" + binding.Epoch.ToString(CultureInfo.InvariantCulture) + " AND admission.required_head_sha256='" +
            binding.RequiredHeadSha256 + "' AND admission.submission_sha256=CASE WHEN typeof(" + alias +
            ".submission)='text' AND length(CAST(" + alias + ".submission AS BLOB))<=" + MaximumRunBytes.ToString(CultureInfo.InvariantCulture) +
            " THEN workflow_admission_sha(" + alias + ".submission) END)";
    }
    private static void BeginFreshAdmission(SqliteConnection connection, SqliteTransaction transaction, WorkflowSubmission submission)
    {
        var context = Mutation(transaction); if (context.Owner.IsLegacy) return;
        context.Owner.CheckAbsent(context.Operation, submission.RequestId);
        if (Read(connection, transaction, submission.RequestId) is not null) throw EpochDenied(context.Owner.Snapshot!.Binding);
        using var existing = AdmissionReadCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM main.workflow_admission_runs_v1 WHERE run_id=$id);");
        existing.Parameters.AddWithValue("$id", submission.RequestId);
        if (Convert.ToInt64(existing.ExecuteScalar()) != 0 || context.Fresh.Count >= WorkflowAdmissionSnapshot.MaximumAnchors ||
            !context.Fresh.TryAdd(submission.RequestId, new(submission.RequestId, submission.ConversationId)))
            throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
    }
    private static FreshAdmissionIntent FreshAdmission(SqliteTransaction transaction, WorkflowSubmission submission)
    {
        var context = Mutation(transaction);
        if (!context.Fresh.TryGetValue(submission.RequestId, out var intent) || intent.Conversation != submission.ConversationId || intent.Consumed)
            throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        return intent;
    }
    private static void FinalizeFreshAdmission(SqliteTransaction transaction, WorkflowSubmission submission)
    {
        var context = Mutation(transaction); if (context.Owner.IsLegacy) return;
        var intent = FreshAdmission(transaction, submission);
        if (intent.SubmissionText is not null) throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        var text = Serialize(submission);
        if (System.Text.Encoding.UTF8.GetByteCount(text) > MaximumRunBytes) throw new ArgumentException("Fresh admission input exceeds its bound.");
        intent.SubmissionText = text;
    }
    private static WorkflowSubmission PreviewFreshBinding(SqliteConnection connection, SqliteTransaction transaction, WorkflowSubmission submission)
    {
        if (Mutation(transaction).Owner.IsLegacy) return submission;
        using var query = AdmissionReadCommand(connection, transaction, "SELECT profile_id,project_id FROM main.workflow_conversations WHERE conversation_id=$id;");
        query.Parameters.AddWithValue("$id", submission.ConversationId); using var reader = query.ExecuteReader();
        if (!reader.Read()) return submission;
        var project = reader.IsDBNull(1) ? null : reader.GetString(1);
        if (reader.GetString(0) != submission.ProfileId || project is not null && submission.ProjectId is not null && project != submission.ProjectId)
            throw Conflict("Conversation owner binding changed.");
        if (project is null && submission.ProjectId is not null)
            throw EpochDenied(Mutation(transaction).Owner.Snapshot!.Binding); // Never rewrite an old unversioned owner row.
        return submission with { ProjectId = project };
    }
    private static void GuardFreshBinding(SqliteTransaction transaction, WorkflowSubmission submission)
    {
        if (!Mutation(transaction).Owner.IsLegacy) _ = FreshAdmission(transaction, submission);
    }
    private static void WriteFreshAdmissionStamp(SqliteConnection connection, SqliteTransaction transaction, WorkflowRun run, string text)
    {
        var context = Mutation(transaction); if (context.Owner.IsLegacy) return;
        var intent = FreshAdmission(transaction, run.Submission);
        if (intent.SubmissionText != text) throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        var binding = context.Owner.Snapshot!.Binding;
        using var insert = AdmissionReadCommand(connection, transaction, """
            INSERT INTO workflow_admission_runs_v1(run_id,conversation_id,data_identity_sha256,epoch,required_head_sha256,submission_sha256)
            VALUES($id,$conversation,$data,$epoch,$head,$sha);
            """);
        insert.Parameters.AddWithValue("$id", run.Id); insert.Parameters.AddWithValue("$conversation", run.Submission.ConversationId);
        BindAdmissionStamp(insert, binding); insert.Parameters.AddWithValue("$sha", SubmissionSha(text));
        if (insert.ExecuteNonQuery() != 1) throw EpochDenied(binding); intent.Consumed = true;
    }
    private static void BindAdmissionStamp(SqliteCommand command, WorkflowAdmissionBinding binding)
    {
        command.Parameters.AddWithValue("$data", binding.DataIdentitySha256); command.Parameters.AddWithValue("$epoch", binding.Epoch);
        command.Parameters.AddWithValue("$head", binding.RequiredHeadSha256);
    }
    private static (string Table, AdmissionColumn[] Columns, string KeyColumn) AdmissionResourceDescriptor(WorkflowAdmissionResourceKey key) => key.Kind switch
    {
        WorkflowRetainedResourceKind.ConversationTitle => ("workflow_conversation_titles", AdmissionTitleColumns, "conversation_id"),
        WorkflowRetainedResourceKind.ConversationCheckpoint => ("conversation_context_checkpoints", AdmissionCheckpointColumns, "conversation_id"),
        WorkflowRetainedResourceKind.CompactionRequest => ("conversation_compaction_requests", AdmissionCompactionColumns, "request_id"),
        _ => throw new ArgumentException("Unknown admission resource kind.")
    };
    private static string? ReadAdmissionResourceSha(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowAdmissionResourceKey key, AdmissionReadBudget budget)
    {
        var mutation = Mutation(transaction);
        mutation.Owner.RequireContext(mutation.Operation);
        try
        {
            if (UsesSlotsIn(transaction))
            {
                var body = ReadAddressedBody(connection, transaction, SlotAddress(mutation.Owner.Snapshot!.Binding, key), budget);
                return body is null ? null : SlotBodySha(key.Kind, body);
            }
            var descriptor = AdmissionResourceDescriptor(key);
            var row = ReadAdmissionRow(connection, transaction, descriptor.Table, descriptor.Columns, descriptor.KeyColumn, key.ResourceId, budget, default);
            if ((string)row[key.Kind == WorkflowRetainedResourceKind.CompactionRequest ? 1 : 0]! != key.ConversationId)
                throw new InvalidDataException("Resource identity changed.");
            return AdmissionResourceSha(key.Kind, descriptor.Columns, row);
        }
        catch (KeyNotFoundException) { return null; }
        // Only this owner's proof validation is a policy refusal. Action/business, SQLite/I/O,
        // cancellation and fatal exceptions retain their original handling outside this boundary.
        catch (InvalidDataException) when (!mutation.Owner.IsLegacy)
        { throw EpochDenied(mutation.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch); }
    }
    private static void CaptureAdmissionResource(SqliteConnection connection, SqliteTransaction transaction, WorkflowAdmissionResourceKey key)
    {
        var context = Mutation(transaction);
        if (UsesSlotsIn(transaction)) { CaptureSlot(connection, transaction, key); return; }
        if (context.Owner.IsLegacy || context.Resources.ContainsKey(key)) return;
        if (context.Resources.Count >= WorkflowAdmissionSnapshot.MaximumAnchors) throw EpochDenied(context.Owner.Snapshot!.Binding);
        var before = ReadAdmissionResourceSha(connection, transaction, key, context.ReadBudget);
        using var command = AdmissionReadCommand(connection, transaction, """
            SELECT CASE WHEN typeof(data_identity_sha256)='text' AND length(CAST(data_identity_sha256 AS BLOB))=64 THEN data_identity_sha256 END,
                CASE WHEN typeof(epoch)='integer' THEN epoch END,
                CASE WHEN typeof(required_head_sha256)='text' AND length(CAST(required_head_sha256 AS BLOB))=64 THEN required_head_sha256 END,
                CASE WHEN typeof(row_sha256)='text' AND length(CAST(row_sha256 AS BLOB))=64 THEN row_sha256 END
            FROM main.workflow_admission_resources_v1
            WHERE kind=$kind AND conversation_id=$conversation AND resource_id=$resource;
            """);
        BindResourceKey(command, key);
        try
        {
            context.ReadBudget.Consume(256);
            using var reader = command.ExecuteReader(); var exists = reader.Read();
            if (exists)
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3) || reader.GetFieldType(0) != typeof(string) || reader.GetFieldType(1) != typeof(long) || reader.GetFieldType(2) != typeof(string) ||
                    reader.GetFieldType(3) != typeof(string) || before is null ||
                    new WorkflowAdmissionBinding(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)) != context.Owner.Snapshot!.Binding ||
                    reader.GetString(3) != before) throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
            }
            else if (before is not null) throw EpochDenied(context.Owner.Snapshot!.Binding);
            context.Resources.Add(key, new(before, exists));
        }
        catch (InvalidDataException)
        { throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch); }
    }
    private static void BindResourceKey(SqliteCommand command, WorkflowAdmissionResourceKey key)
    {
        command.Parameters.AddWithValue("$kind", (int)key.Kind); command.Parameters.AddWithValue("$conversation", key.ConversationId);
        command.Parameters.AddWithValue("$resource", key.ResourceId);
    }
    private static void FinishAdmissionTransaction(SqliteConnection connection, SqliteTransaction transaction, MutationContext context)
    {
        if (context.Owner.IsLegacy) return;
        var binding = context.Owner.Snapshot!.Binding;
        if (context.Fresh.Values.Any(x => !x.Consumed)) throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        if (context.Owner.Snapshot!.ResourceFormat == 1) FinishSlotTransaction(connection, transaction, context);
        foreach (var pair in context.Resources)
        {
            var after = ReadAdmissionResourceSha(connection, transaction, pair.Key, context.ReadBudget);
            if (after == pair.Value.BeforeSha) continue; // No-op/cache miss must not manufacture provenance.
            if (after is null) throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
            using var update = AdmissionReadCommand(connection, transaction, pair.Value.HadMarker ? """
                UPDATE workflow_admission_resources_v1 SET row_sha256=$sha
                WHERE kind=$kind AND conversation_id=$conversation AND resource_id=$resource
                    AND data_identity_sha256=$data AND epoch=$epoch AND required_head_sha256=$head AND row_sha256=$before;
                """ : """
                INSERT INTO workflow_admission_resources_v1(kind,conversation_id,resource_id,data_identity_sha256,epoch,required_head_sha256,row_sha256)
                VALUES($kind,$conversation,$resource,$data,$epoch,$head,$sha);
                """);
            BindResourceKey(update, pair.Key); BindAdmissionStamp(update, binding); update.Parameters.AddWithValue("$sha", after);
            if (pair.Value.HadMarker) update.Parameters.AddWithValue("$before", pair.Value.BeforeSha!);
            if (update.ExecuteNonQuery() != 1) throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        }
    }
    private static bool CanMutateAdmissionTargets(SqliteConnection connection, SqliteTransaction transaction, IEnumerable<string> ids)
    {
        try
        {
            foreach (var id in ids.Distinct(StringComparer.Ordinal))
            {
                var run = Read(connection, transaction, id);
                if (run is null && !Mutation(transaction).Owner.IsLegacy) throw EpochDenied(Mutation(transaction).Owner.Snapshot!.Binding);
                GuardMutation(connection, transaction, id);
            }
            return true;
        }
        catch (WorkflowAdmissionDeniedException) { return false; } // Pure preflight only; never catch after writes.
    }
}
