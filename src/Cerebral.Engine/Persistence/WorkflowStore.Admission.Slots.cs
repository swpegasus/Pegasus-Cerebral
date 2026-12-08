using System.Globalization;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

public sealed partial class WorkflowStore
{
    private const string SlotEmptySha = "0000000000000000000000000000000000000000000000000000000000000000";
    private const string SlotRenameOrigin = "cerebral.addressed-conversation-rename/1";
    private const string SlotPendingIndex = "workflow_compaction_slots_v1_pending";
    private const string SlotPendingDdl = "CREATE UNIQUE INDEX workflow_compaction_slots_v1_pending ON workflow_compaction_slots_v1" +
        "(data_identity_sha256,epoch,required_head_sha256,conversation_id) WHERE consumed_by_run_id IS NULL";
    private sealed record SlotRenameRequest(string Origin, WorkflowResourceSelection Selection,
        ConversationRenameRequest Rename, SourceBoundConversationRenameGuard? Guard);
    private sealed record SlotProof(string? BeforeSha)
    {
        public bool Written { get; set; }
    }
    private bool UsesSlots => Admission.Snapshot?.ResourceFormat == 1;
    private static bool UsesSlotsIn(SqliteTransaction transaction) => Mutation(transaction).Owner.Snapshot?.ResourceFormat == 1;
    private static WorkflowResourceAddress SlotAddress(WorkflowAdmissionBinding binding, WorkflowAdmissionResourceKey key) =>
        new(WorkflowResourceRepresentation.EpochSlotV1, binding, key.ConversationId, key.Kind, key.ResourceId);
    private static (string Table, AdmissionColumn[] Body, string Key) SlotDescriptor(WorkflowRetainedResourceKind kind) => kind switch
    {
        WorkflowRetainedResourceKind.ConversationTitle => ("workflow_title_slots_v1", AdmissionTitleColumns, "conversation_id"),
        WorkflowRetainedResourceKind.ConversationCheckpoint => ("workflow_checkpoint_slots_v1", AdmissionCheckpointColumns, "conversation_id"),
        WorkflowRetainedResourceKind.CompactionRequest => ("workflow_compaction_slots_v1", AdmissionCompactionColumns, "request_id"),
        _ => throw new ArgumentException("Unsupported slot kind.")
    };
    private static AdmissionColumn[] SlotColumns(WorkflowRetainedResourceKind kind)
    {
        var request = kind == WorkflowRetainedResourceKind.CompactionRequest;
        return [new("data_identity_sha256", "TEXT", false, request ? 0 : 1),
            new("epoch", "INTEGER", false, request ? 0 : 2), new("required_head_sha256", "TEXT", false, request ? 0 : 3),
            new("body_sha256", "TEXT", false), .. SlotDescriptor(kind).Body.Select(x =>
                new AdmissionColumn(x.Name, x.Type, x.PrimaryKey != 0 ? false : x.Nullable,
                    x.PrimaryKey != 0 ? request ? 1 : 4 : 0))];
    }
    private static string SlotDdl(WorkflowRetainedResourceKind kind)
    {
        var columns = SlotColumns(kind);
        var definitions = columns.Select(x => x.Name + " " + x.Type + (x.Nullable ? "" : " NOT NULL")).ToList();
        definitions.Add("CHECK(length(data_identity_sha256)=64 AND typeof(epoch)='integer' AND epoch>0 AND length(required_head_sha256)=64 AND length(body_sha256)=64)");
        definitions.Add("PRIMARY KEY(" + string.Join(",", columns.Where(x => x.PrimaryKey != 0).OrderBy(x => x.PrimaryKey).Select(x => x.Name)) + ")");
        return "CREATE TABLE " + SlotDescriptor(kind).Table + " (" + string.Join(", ", definitions) + ")";
    }
    /// <summary>Explicit post-head transition only. Epoch and slot creation are separate transactions:
    /// an intermediate store is not restart-ready. No ordinary route fills a missing feature.</summary>
    public void InitializeAdmissionSlots()
    {
        if (!UsesSlots) throw new InvalidOperationException("An explicitly required resource format is necessary.");
        Admission.Execute(new(WorkflowAdmissionOperation.Maintenance), operation => journal.Transact((connection, transaction) =>
        {
            Admission.RequireContext(operation);
            var budget = new AdmissionReadBudget(); var binding = Admission.Snapshot!.Binding;
            RequireAdmissionEpochFormat(connection, transaction, binding, budget, default);
            using var count = AdmissionReadCommand(connection, transaction,
                "SELECT count(*) FROM main.sqlite_schema WHERE name IN ('workflow_title_slots_v1','workflow_checkpoint_slots_v1','workflow_compaction_slots_v1','workflow_compaction_slots_v1_pending');");
            var existing = Convert.ToInt64(count.ExecuteScalar());
            if (existing == 0)
            {
                using var create = AdmissionReadCommand(connection, transaction,
                    string.Join(";", Enum.GetValues<WorkflowRetainedResourceKind>().Select(SlotDdl)) + ";" + SlotPendingDdl + ";");
                create.ExecuteNonQuery();
            }
            else if (existing != 4) throw EpochDenied(binding, WorkflowAdmissionDenialCode.BindingInvalid);
            RequireAdmissionSlotsFormat(connection, transaction, binding, budget, default);
            return true;
        })).RequireValue();
    }
    private static void RequireAdmissionSlotsFormat(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowAdmissionBinding binding, AdmissionReadBudget budget, CancellationToken token)
    {
        try
        {
            foreach (var kind in Enum.GetValues<WorkflowRetainedResourceKind>())
            {
                var descriptor = SlotDescriptor(kind);
                RequireAdmissionReadTable(connection, transaction, descriptor.Table, SlotColumns(kind), budget, token);
                using var schema = AdmissionReadCommand(connection, transaction,
                    "SELECT CASE WHEN length(CAST(sql AS BLOB))<=65536 THEN sql END FROM main.sqlite_schema WHERE name=$name COLLATE BINARY;");
                schema.Parameters.AddWithValue("$name", descriptor.Table);
                if (schema.ExecuteScalar() is not string sql || sql != SlotDdl(kind))
                    throw new InvalidDataException("Unsupported resource slot definition.");
                budget.Consume(Encoding.UTF8.GetByteCount(sql) + 32);
            }
            using var index = AdmissionReadCommand(connection, transaction,
                "SELECT CASE WHEN length(CAST(sql AS BLOB))<=65536 THEN sql END FROM main.sqlite_schema WHERE name=$name COLLATE BINARY AND type='index';");
            index.Parameters.AddWithValue("$name", SlotPendingIndex);
            if (index.ExecuteScalar() is not string indexSql || indexSql != SlotPendingDdl)
                throw new InvalidDataException("Unsupported pending slot index.");
            budget.Consume(Encoding.UTF8.GetByteCount(indexSql) + 32);
        }
        catch (InvalidDataException) { throw EpochDenied(binding, WorkflowAdmissionDenialCode.BindingInvalid); }
    }
    private static void RequireSlotPolicy(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowAdmissionController owner, AdmissionReadBudget budget)
    {
        owner.RequireResourceReadPolicy();
        if (owner.Snapshot?.ResourceFormat != 1) throw new InvalidOperationException("Addressed slots require resource format one.");
        RequireAdmissionEpochFormat(connection, transaction, owner.Snapshot.Binding, budget, default);
        RequireAdmissionSlotsFormat(connection, transaction, owner.Snapshot.Binding, budget, default);
    }
    private static object?[]? ReadAddressedBody(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowResourceAddress address, AdmissionReadBudget budget, CancellationToken token = default, bool validateHash = true, bool allowStagedProof = true)
    {
        WorkflowAdmissionSnapshot.ValidateAddress(address);
        try
        {
            var key = new WorkflowAdmissionResourceKey(address.ConversationId, address.Kind, address.ResourceId);
            var legacy = AdmissionResourceDescriptor(key);
            object?[] body;
            if (address.Representation == WorkflowResourceRepresentation.Legacy)
                body = ReadAdmissionRow(connection, transaction, legacy.Table, legacy.Columns, legacy.KeyColumn,
                    key.ResourceId, budget, token);
            else
            {
                var descriptor = SlotDescriptor(address.Kind);
                var row = ReadAdmissionRow(connection, transaction, descriptor.Table, SlotColumns(address.Kind),
                    descriptor.Key, key.ResourceId, budget, token, address.Binding);
                if (new WorkflowAdmissionBinding((string)row[0]!, (long)row[1]!, (string)row[2]!) != address.Binding)
                    throw new InvalidDataException("Slot namespace mismatches.");
                body = row[4..];
                var expectedProof = AdmissionResourceSha(address.Kind, descriptor.Body, body);
                if (allowStagedProof && mutationContexts.TryGetValue(transaction, out var mutation) && mutation.Owner.Snapshot?.Binding == address.Binding &&
                    mutation.Slots.TryGetValue(key, out var owned) && owned.Written)
                    expectedProof = owned.BeforeSha ?? SlotEmptySha; // SAME transaction owns the pending final hash.
                if (validateHash && (string)row[3]! != expectedProof)
                    throw new InvalidDataException("Slot body proof mismatches.");
            }
            if ((string)body[address.Kind == WorkflowRetainedResourceKind.CompactionRequest ? 1 : 0]! != address.ConversationId)
                throw new InvalidDataException("Slot conversation mismatches.");
            if (address.Kind == WorkflowRetainedResourceKind.ConversationTitle && (long)body[2]! <= 0 ||
                address.Kind == WorkflowRetainedResourceKind.ConversationCheckpoint && (long)body[1]! < 0 ||
                address.Kind == WorkflowRetainedResourceKind.CompactionRequest && ((long)body[3]! < 0 || (body[5] is null) != (body[6] is null)))
                throw new InvalidDataException("Slot revision is invalid.");
            return body;
        }
        catch (KeyNotFoundException) { return null; }
    }
    private static object?[]? ReadCurrentSlotBody(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowAdmissionResourceKey key, AdmissionReadBudget budget)
    {
        var binding = Mutation(transaction).Owner.Snapshot!.Binding;
        try { return ReadAddressedBody(connection, transaction, SlotAddress(binding, key), budget); }
        catch (InvalidDataException) { throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch); }
    }
    private static string SlotBodySha(WorkflowRetainedResourceKind kind, object?[] body) =>
        AdmissionResourceSha(kind, SlotDescriptor(kind).Body, body);
    private static WorkflowAddressedResourceAnchor AddressedAnchor(WorkflowResourceAddress address, object?[] body)
    {
        var sha = SlotBodySha(address.Kind, body);
        return new(address, sha, WorkflowAdmissionSnapshot.ResourceAddressSha(address, sha));
    }
    private static object?[]? ReadBaseline(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowAdmissionSnapshot snapshot, string conversation, WorkflowRetainedResourceKind kind, AdmissionReadBudget budget,
        out WorkflowAddressedResourceAnchor? anchor)
    {
        anchor = snapshot.Baselines.SingleOrDefault(x => x.Anchor.Address.ConversationId == conversation && x.Anchor.Address.Kind == kind)?.Anchor;
        if (anchor is null) return null;
        var body = ReadAddressedBody(connection, transaction, anchor.Address, budget);
        if (body is null || AddressedAnchor(anchor.Address, body) != anchor)
            throw EpochDenied(snapshot.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        return body;
    }
    private static (object?[]? Body, WorkflowResourceOrigin Origin, WorkflowResourceSelection Selection) SelectSlot(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowAdmissionSnapshot snapshot,
        string conversation, WorkflowRetainedResourceKind kind, string resource, AdmissionReadBudget budget)
    {
        try
        {
            var address = new WorkflowResourceAddress(WorkflowResourceRepresentation.EpochSlotV1, snapshot.Binding, conversation, kind, resource);
            var body = ReadAddressedBody(connection, transaction, address, budget);
            string? sha = body is null ? null : SlotBodySha(kind, body);
            WorkflowAddressedResourceAnchor? baseline = null;
            var effective = body;
            var origin = body is null ? WorkflowResourceOrigin.None : WorkflowResourceOrigin.Current;
            if (body is null && kind != WorkflowRetainedResourceKind.CompactionRequest)
            {
                effective = ReadBaseline(connection, transaction, snapshot, conversation, kind, budget, out baseline);
                if (effective is not null) origin = WorkflowResourceOrigin.ReadOnlyBaseline;
            }
            var revision = effective is null ? 0 : (long)effective[kind == WorkflowRetainedResourceKind.ConversationTitle ? 2 : kind == WorkflowRetainedResourceKind.ConversationCheckpoint ? 1 : 3]!;
            return (effective, origin, new(snapshot.Binding, address, body is not null, sha, revision, baseline));
        }
        catch (InvalidDataException) { throw EpochDenied(snapshot.Binding, WorkflowAdmissionDenialCode.AnchorMismatch); }
    }
    private static void ValidateSlotSelectionShape(WorkflowResourceSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection); ArgumentNullException.ThrowIfNull(selection.Binding);
        WorkflowAdmissionSnapshot.Hash(selection.Binding.DataIdentitySha256); WorkflowAdmissionSnapshot.Hash(selection.Binding.RequiredHeadSha256);
        WorkflowAdmissionSnapshot.ValidateAddress(selection.Current);
        if (selection.Binding.Epoch < 1 || selection.EffectiveRevision < 0 ||
            selection.Current.Representation != WorkflowResourceRepresentation.EpochSlotV1 || selection.Current.Binding != selection.Binding ||
            selection.Present != (selection.BodySha256 is not null) || selection.Present && selection.Baseline is not null)
            throw new ArgumentException("Malformed captured resource selection.");
        if (selection.BodySha256 is { } sha) WorkflowAdmissionSnapshot.Hash(sha);
        if (selection.Baseline is { } baseline)
        {
            WorkflowAdmissionSnapshot.ValidateAddress(baseline.Address); WorkflowAdmissionSnapshot.Hash(baseline.BodySha256);
            WorkflowAdmissionSnapshot.Hash(baseline.AddressSha256);
            if (WorkflowAdmissionSnapshot.ResourceAddressSha(baseline.Address, baseline.BodySha256) != baseline.AddressSha256)
                throw new ArgumentException("Captured baseline address hash mismatches.");
        }
    }
    private static void RequireSelectionNamespace(SqliteTransaction transaction, WorkflowResourceSelection selection,
        WorkflowAdmissionResourceKey key)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var binding = Mutation(transaction).Owner.Snapshot!.Binding;
        if (selection.Binding != binding || selection.Current != SlotAddress(binding, key))
            throw EpochDenied(binding, WorkflowAdmissionDenialCode.EpochMismatch);
        try { ValidateSlotSelectionShape(selection); }
        catch (ArgumentException) { throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch); }
    }
    private static void ValidateSelection(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowResourceSelection selection, WorkflowAdmissionResourceKey key)
    {
        RequireSelectionNamespace(transaction, selection, key);
        var context = Mutation(transaction); var snapshot = context.Owner.Snapshot!;
        var actual = SelectSlot(connection, transaction, snapshot, key.ConversationId, key.Kind, key.ResourceId, context.ReadBudget);
        if (actual.Selection != selection) throw EpochDenied(snapshot.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
    }
    private static void CaptureSlot(SqliteConnection connection, SqliteTransaction transaction, WorkflowAdmissionResourceKey key)
    {
        var context = Mutation(transaction); if (context.Slots.ContainsKey(key)) return;
        if (context.Slots.Count + context.Resources.Count >= WorkflowAdmissionSnapshot.MaximumAnchors)
            throw EpochDenied(context.Owner.Snapshot!.Binding);
        try
        {
            var body = ReadAddressedBody(connection, transaction, SlotAddress(context.Owner.Snapshot!.Binding, key), context.ReadBudget);
            // Only a CURRENT row's actual owner is a mutation target. An explicit baseline is passive.
            var owner = body is null ? null : key.Kind switch
            {
                WorkflowRetainedResourceKind.ConversationCheckpoint => body[2] as string,
                WorkflowRetainedResourceKind.CompactionRequest => body[5] as string,
                _ => null
            };
            if (owner is not null) GuardMutation(connection, transaction, owner);
            context.Slots.Add(key, new(body is null ? null : SlotBodySha(key.Kind, body)));
        }
        catch (InvalidDataException) { throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch); }
    }
    private static string SlotWhere => "data_identity_sha256=$data AND epoch=$epoch AND required_head_sha256=$head";
    private static void FinishSlotTransaction(SqliteConnection connection, SqliteTransaction transaction, MutationContext context)
    {
        var binding = context.Owner.Snapshot!.Binding;
        foreach (var pair in context.Slots)
        {
            try
            {
                var descriptor = SlotDescriptor(pair.Key.Kind);
                var address = SlotAddress(binding, pair.Key);
                var body = ReadAddressedBody(connection, transaction, address, context.ReadBudget, validateHash: false);
                var after = body is null ? null : SlotBodySha(pair.Key.Kind, body);
                if (after is null) { if (pair.Value.Written || pair.Value.BeforeSha is not null) throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch); continue; }
                if (after == pair.Value.BeforeSha)
                {
                    _ = ReadAddressedBody(connection, transaction, address, context.ReadBudget);
                    continue; // Validate proof, but never stamp a no-op.
                }
                // A trigger cannot forge a stamp.
                using var update = AdmissionReadCommand(connection, transaction, "UPDATE " + descriptor.Table +
                    " SET body_sha256=$after WHERE " + SlotWhere + " AND " + descriptor.Key + "=$resource AND body_sha256=$before;");
                BindAdmissionStamp(update, binding); update.Parameters.AddWithValue("$resource", pair.Key.ResourceId);
                update.Parameters.AddWithValue("$before", pair.Value.BeforeSha ?? SlotEmptySha);
                update.Parameters.AddWithValue("$after", after);
                if (update.ExecuteNonQuery() != 1) throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
                var committed = ReadAddressedBody(connection, transaction, address, context.ReadBudget, allowStagedProof: false);
                if (committed is null || SlotBodySha(pair.Key.Kind, committed) != after)
                    throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
            }
            catch (InvalidDataException) { throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch); }
        }
    }
    private static void SaveSlotBody(SqliteConnection connection, SqliteTransaction transaction, WorkflowAdmissionResourceKey key, object?[] body)
    {
        GuardResource(connection, transaction, key.ConversationId, key.Kind, key.ResourceId);
        var context = Mutation(transaction); var binding = context.Owner.Snapshot!.Binding; var descriptor = SlotDescriptor(key.Kind);
        if (body.Length != descriptor.Body.Length || (string)body[key.Kind == WorkflowRetainedResourceKind.CompactionRequest ? 1 : 0]! != key.ConversationId)
            throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        using var save = AdmissionReadCommand(connection, transaction, "INSERT INTO " + descriptor.Table +
            "(data_identity_sha256,epoch,required_head_sha256,body_sha256," + string.Join(",", descriptor.Body.Select(x => x.Name)) + ")" +
            " VALUES($data,$epoch,$head,$proof," + string.Join(",", descriptor.Body.Select((_, i) => "$v" + i)) + ")" +
            " ON CONFLICT(" + (key.Kind == WorkflowRetainedResourceKind.CompactionRequest ? "request_id" : "data_identity_sha256,epoch,required_head_sha256,conversation_id") +
            ") DO UPDATE SET " + string.Join(",", descriptor.Body.Where(x => x.Name != descriptor.Key).Select(x => x.Name + "=excluded." + x.Name)) +
            " WHERE " + descriptor.Table + ".data_identity_sha256=$data AND " + descriptor.Table + ".epoch=$epoch AND " + descriptor.Table + ".required_head_sha256=$head;");
        BindAdmissionStamp(save, binding);
        save.Parameters.AddWithValue("$proof", context.Slots[key].BeforeSha ?? SlotEmptySha);
        for (var i = 0; i < body.Length; i++) save.Parameters.AddWithValue("$v" + i, body[i] ?? DBNull.Value);
        if (save.ExecuteNonQuery() != 1) throw EpochDenied(binding, WorkflowAdmissionDenialCode.EpochMismatch);
        context.Slots[key].Written = true;
    }
    public WorkflowSlotRead<string> ReadConversationTitleSlot(string conversationId)
    {
        Identifier(conversationId, nameof(conversationId));
        using var connection = journal.Open(); using var transaction = connection.BeginTransaction(deferred: true);
        var budget = new AdmissionReadBudget(); RequireSlotPolicy(connection, transaction, Admission, budget);
        var read = SelectSlot(connection, transaction, Admission.Snapshot!, conversationId,
            WorkflowRetainedResourceKind.ConversationTitle, conversationId, budget);
        return new(read.Body is null ? null : (string)read.Body[1]!, read.Origin, read.Selection);
    }
    public WorkflowSlotRead<ConversationContextCheckpoint> ReadConversationCheckpointSlot(string conversationId, long throughRevision)
    {
        Identifier(conversationId, nameof(conversationId)); if (throughRevision < 0) throw new ArgumentOutOfRangeException(nameof(throughRevision));
        using var connection = journal.Open(); using var transaction = connection.BeginTransaction(deferred: true);
        var budget = new AdmissionReadBudget(); RequireSlotPolicy(connection, transaction, Admission, budget);
        var read = SelectSlot(connection, transaction, Admission.Snapshot!, conversationId,
            WorkflowRetainedResourceKind.ConversationCheckpoint, conversationId, budget);
        // A too-new CURRENT row never falls back to a historical baseline.
        var value = read.Body is null || (long)read.Body[1]! > throughRevision ? null :
            new ConversationContextCheckpoint((long)read.Body[1]!, Deserialize<ContextCheckpoint>((string)read.Body[4]!));
        return new(value, read.Origin, read.Selection);
    }
    private static void SaveCheckpointSlot(SqliteConnection connection, SqliteTransaction transaction, string conversation,
        long sourceRevision, string run, string effect, string checkpoint, string adoptedAt) =>
        SaveSlotBody(connection, transaction, new(conversation, WorkflowRetainedResourceKind.ConversationCheckpoint, conversation),
            [conversation, sourceRevision, run, effect, checkpoint, adoptedAt]);
    private static ConversationSummary SlotSummary(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowAdmissionSnapshot snapshot, ConversationSummary summary, AdmissionReadBudget budget)
    {
        var read = SelectSlot(connection, transaction, snapshot, summary.Id,
            WorkflowRetainedResourceKind.ConversationTitle, summary.Id, budget);
        return read.Body is null ? summary with { TitleRevision = 0 } :
            summary with { Title = ((string)read.Body[1]!).Replace('\r', ' ').Replace('\n', ' '), TitleRevision = read.Selection.EffectiveRevision };
    }

    private static string ReadDefaultTitle(SqliteConnection connection, SqliteTransaction transaction, string conversation, string definition)
    {
        using var first = AdmissionReadCommand(connection, transaction, """
            SELECT CASE WHEN length(trim(replace(replace(substr(json_extract(submission,'$.userText'),1,160),char(13),' '),char(10),' ')))=0
                THEN CASE WHEN json_array_length(json_extract(submission,'$.acceptedContent'))>0
                    THEN 'Attachments' ELSE 'Untitled conversation' END
                ELSE substr(json_extract(submission,'$.userText'),1,160) END
            FROM workflow_runs WHERE conversation_id=$conversation AND json_extract(submission,'$.definitionId')=$definition
            ORDER BY rowid LIMIT 1;
            """);
        first.Parameters.AddWithValue("$conversation", conversation); first.Parameters.AddWithValue("$definition", definition);
        return (first.ExecuteScalar() as string ?? throw new KeyNotFoundException("Conversation was not found.")).Replace('\r', ' ').Replace('\n', ' ');
    }
    private static T? ReadSlotRenameReceipt<T>(SqliteConnection connection, SqliteTransaction transaction,
        SlotRenameRequest expected, out bool found) where T : class
    {
        ValidateSlotSelectionShape(expected.Selection);
        using var receipt = AdmissionReadCommand(connection, transaction, """
            SELECT length(CAST(request AS BLOB)),CASE WHEN length(CAST(request AS BLOB))<=$max THEN request END,
                length(CAST(response AS BLOB)),CASE WHEN length(CAST(response AS BLOB))<=$max THEN response END
            FROM workflow_conversation_renames WHERE request_id=$id;
            """);
        receipt.Parameters.AddWithValue("$id", expected.Rename.RequestId); receipt.Parameters.AddWithValue("$max", MaximumRunBytes);
        using var reader = receipt.ExecuteReader(); found = reader.Read(); if (!found) return null;
        if (reader.IsDBNull(1) || reader.IsDBNull(3) || reader.GetString(1) != Serialize(expected))
            throw EpochDenied(expected.Selection.Binding, WorkflowAdmissionDenialCode.EpochMismatch);
        return Deserialize<T>(reader.GetString(3));
    }
    private static T SaveSlotRenameReceipt<T>(SqliteConnection connection, SqliteTransaction transaction, SlotRenameRequest request, T result)
    {
        using var save = AdmissionReadCommand(connection, transaction,
            "INSERT INTO workflow_conversation_renames(request_id,request,response) VALUES($id,$request,$response);");
        save.Parameters.AddWithValue("$id", request.Rename.RequestId); save.Parameters.AddWithValue("$request", Serialize(request));
        save.Parameters.AddWithValue("$response", Serialize(result)); save.ExecuteNonQuery(); return result;
    }
    private static ConversationRenameResult RenameSlot(SqliteConnection connection, SqliteTransaction transaction,
        ConversationRenameRequest request, WorkflowResourceSelection selection, SourceBoundConversationRenameGuard? guard)
    {
        RequireSelectionNamespace(transaction, selection,
            new(request.ConversationId, WorkflowRetainedResourceKind.ConversationTitle, request.ConversationId));
        var envelope = new SlotRenameRequest(SlotRenameOrigin, selection, request, guard);
        if (ReadSlotRenameReceipt<ConversationRenameResult>(connection, transaction, envelope, out var found) is { } known && found)
            return known;
        var key = new WorkflowAdmissionResourceKey(request.ConversationId, WorkflowRetainedResourceKind.ConversationTitle, request.ConversationId);
        ValidateSelection(connection, transaction, selection, key);
        var context = Mutation(transaction);
        var read = SelectSlot(connection, transaction, context.Owner.Snapshot!, key.ConversationId, key.Kind, key.ResourceId, context.ReadBudget);
        var title = read.Body is null ? ReadDefaultTitle(connection, transaction, request.ConversationId, request.DefinitionId) : (string)read.Body[1]!;
        // Always validate definition membership, even when an explicit title is already present.
        _ = ReadDefaultTitle(connection, transaction, request.ConversationId, request.DefinitionId);
        if (request.ExpectedTitleRevision != selection.EffectiveRevision)
            throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        var result = title == request.Title ? new ConversationRenameResult(request.ConversationId, title, selection.EffectiveRevision) :
            WriteConversationTitle(connection, transaction, request, selection.EffectiveRevision);
        return SaveSlotRenameReceipt(connection, transaction, envelope, result);
    }

    private static SqliteCommand CurrentCheckpointCommand(SqliteConnection connection, SqliteTransaction transaction, bool includeOwner)
    {
        var slots = UsesSlotsIn(transaction);
        var command = AdmissionReadCommand(connection, transaction, "SELECT source_revision,checkpoint" + (includeOwner ? ",run_id" : "") +
            " FROM " + (slots ? "workflow_checkpoint_slots_v1" : "conversation_context_checkpoints") +
            " WHERE conversation_id=$conversation" + (slots ? " AND " + SlotWhere : "") + ";");
        if (slots) BindAdmissionStamp(command, Mutation(transaction).Owner.Snapshot!.Binding);
        return command;
    }

    public WorkflowSlotRead<ConversationCompactionReceipt> ReadConversationCompactionSlot(string conversationId, string requestId)
    {
        Identifier(conversationId, nameof(conversationId)); Identifier(requestId, nameof(requestId));
        using var connection = journal.Open(); using var transaction = connection.BeginTransaction(deferred: true);
        var budget = new AdmissionReadBudget(); RequireSlotPolicy(connection, transaction, Admission, budget);
        var read = SelectSlot(connection, transaction, Admission.Snapshot!, conversationId,
            WorkflowRetainedResourceKind.CompactionRequest, requestId, budget);
        return new(read.Body is null ? null : SlotCompactionReceipt(read.Body), read.Origin, read.Selection);
    }
    private static ConversationCompactionReceipt SlotCompactionReceipt(object?[] body) =>
        new((string)body[0]!, (string)body[1]!, (long)body[3]!,
            DateTimeOffset.Parse((string)body[4]!, CultureInfo.InvariantCulture), body[5] as string);
    private ConversationCompactionReceipt? ReadPendingCompactionSlot(string conversation)
    {
        using var connection = journal.Open(); using var transaction = connection.BeginTransaction(deferred: true);
        var budget = new AdmissionReadBudget(); RequireSlotPolicy(connection, transaction, Admission, budget);
        using var pending = AdmissionReadCommand(connection, transaction,
            "SELECT request_id FROM workflow_compaction_slots_v1 WHERE " + SlotWhere + " AND conversation_id=$conversation AND consumed_by_run_id IS NULL;");
        BindAdmissionStamp(pending, Admission.Snapshot!.Binding); pending.Parameters.AddWithValue("$conversation", conversation);
        var id = pending.ExecuteScalar() as string; if (id is null) return null; Identifier(id, nameof(conversation));
        var body = ReadAddressedBody(connection, transaction,
            SlotAddress(Admission.Snapshot.Binding, new(conversation, WorkflowRetainedResourceKind.CompactionRequest, id)), budget);
        return body is null ? throw EpochDenied(Admission.Snapshot.Binding) : SlotCompactionReceipt(body);
    }
    private static ConversationCompactionReceipt RequestSlotCompaction(SqliteConnection connection, SqliteTransaction transaction,
        ConversationCompactionRequest request, WorkflowResourceSelection selection)
    {
        var context = Mutation(transaction); var binding = context.Owner.Snapshot!.Binding;
        // A global historical RID must never become a new namespace's authority.
        using (var legacy = AdmissionReadCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM conversation_compaction_requests WHERE request_id=$id);"))
        {
            legacy.Parameters.AddWithValue("$id", request.RequestId);
            if (Convert.ToInt64(legacy.ExecuteScalar()) != 0) throw EpochDenied(binding, WorkflowAdmissionDenialCode.EpochMismatch);
        }
        using (var any = AdmissionReadCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM workflow_compaction_slots_v1 WHERE request_id=$id);"))
        {
            any.Parameters.AddWithValue("$id", request.RequestId);
            if (Convert.ToInt64(any.ExecuteScalar()) != 0)
            {
                var prior = ReadCurrentSlotBody(connection, transaction,
                    new(request.ConversationId, WorkflowRetainedResourceKind.CompactionRequest, request.RequestId), context.ReadBudget);
                if (prior is null) throw EpochDenied(binding, WorkflowAdmissionDenialCode.EpochMismatch);
                if ((string)prior[2]! != request.DefinitionId || (long)prior[3]! != request.ExpectedConversationRevision)
                    throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
                // The captured binding must still be the original one; receipt replay does not
                // revalidate a now-consumed row's old presence/hash.
                if (selection.Binding != binding || selection.Current != SlotAddress(binding,
                    new(request.ConversationId, WorkflowRetainedResourceKind.CompactionRequest, request.RequestId)))
                    throw EpochDenied(binding, WorkflowAdmissionDenialCode.EpochMismatch);
                return SlotCompactionReceipt(prior);
            }
        }
        var key = new WorkflowAdmissionResourceKey(request.ConversationId, WorkflowRetainedResourceKind.CompactionRequest, request.RequestId);
        ValidateSelection(connection, transaction, selection, key);
        using (var owner = AdmissionReadCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM workflow_conversations WHERE conversation_id=$conversation);"))
        {
            owner.Parameters.AddWithValue("$conversation", request.ConversationId);
            if (Convert.ToInt64(owner.ExecuteScalar()) != 1) throw new KeyNotFoundException("Conversation was not found.");
        }
        using (var active = AdmissionReadCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM workflow_runs WHERE conversation_id=$conversation AND (" +
            EpochEligibility(context.Owner, "workflow_runs") + ") AND status NOT IN ('Completed','Failed','Cancelled'));"))
        {
            active.Parameters.AddWithValue("$conversation", request.ConversationId);
            if (Convert.ToInt64(active.ExecuteScalar()) != 0) throw Conflict("Finish current admitted work before requesting compaction.");
        }
        var revision = EventJournal.ReadRevision(connection, transaction, request.ConversationId);
        if (revision != request.ExpectedConversationRevision) throw new JournalRevisionException(request.ExpectedConversationRevision, revision);
        using (var pending = AdmissionReadCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM workflow_compaction_slots_v1 WHERE " +
            SlotWhere + " AND conversation_id=$conversation AND consumed_by_run_id IS NULL);"))
        {
            BindAdmissionStamp(pending, binding); pending.Parameters.AddWithValue("$conversation", request.ConversationId);
            if (Convert.ToInt64(pending.ExecuteScalar()) != 0) throw Conflict("This namespace already has a pending request.");
        }
        var at = DateTimeOffset.UtcNow;
        SaveSlotBody(connection, transaction, key, [request.RequestId, request.ConversationId, request.DefinitionId,
            request.ExpectedConversationRevision, at.ToString("O"), null, null]);
        var item = new Cerebral.Contracts.CerebralEvent(request.RequestId, request.ConversationId, request.RequestId, 0,
            Cerebral.Contracts.CerebralEventTypes.ContextCompactionRequested, new(Cerebral.Contracts.EventActorKind.User, "owner", "You"), [],
            new(Cerebral.Contracts.ModelInclusion.Never, Cerebral.Contracts.HumanVisibility.Activity),
            new(Cerebral.Contracts.EventSourceKind.User, "owner"), at,
            Element(new { request.RequestId, request.ExpectedConversationRevision, oneTime = true, resource = SlotAddress(binding, key) }));
        EventJournal.AppendInTransaction(connection, transaction, item, revision);
        return new(request.RequestId, request.ConversationId, request.ExpectedConversationRevision, at);
    }
    private static void ConsumeSlotCompaction(SqliteConnection connection, SqliteTransaction transaction,
        WorkflowSubmission submission, string requestId, DateTimeOffset consumedAt)
    {
        var context = Mutation(transaction); var binding = context.Owner.Snapshot!.Binding;
        var key = new WorkflowAdmissionResourceKey(submission.ConversationId, WorkflowRetainedResourceKind.CompactionRequest, requestId);
        GuardResource(connection, transaction, key.ConversationId, key.Kind, key.ResourceId);
        var body = ReadCurrentSlotBody(connection, transaction, key, context.ReadBudget);
        if (body is null || (string)body[2]! != submission.DefinitionId || body[5] is not null)
            throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        // Submit has already inserted BOTH the run and its strict stamp. This is the
        // consumed phase of THIS transaction's fresh intent, never a provisional/replay path.
        if (!context.Fresh.TryGetValue(submission.RequestId, out var intent) ||
            intent.Id != submission.RequestId || intent.Conversation != submission.ConversationId ||
            !intent.Consumed || intent.SubmissionText is not { } finalizedText || finalizedText != Serialize(submission))
            throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        var stamp = ReadCurrentAdmissionStamp(connection, transaction, binding, submission.RequestId, context.ReadBudget);
        if (stamp.ConversationId != submission.ConversationId ||
            stamp.AcceptedSubmissionSha256 != SubmissionSha(finalizedText))
            throw EpochDenied(binding, WorkflowAdmissionDenialCode.AnchorMismatch);
        context.Owner.Check(context.Operation, new(submission.RequestId, stamp.ConversationId, stamp.AcceptedSubmissionSha256));
        body[5] = submission.RequestId; body[6] = consumedAt.ToString("O");
        SaveSlotBody(connection, transaction, key, body);
    }

    private static JsonElement SlotReceiptEvidence(JsonElement evidence, WorkflowResourceSelection selection)
    {
        if (evidence.ValueKind != JsonValueKind.Object) throw new ArgumentException("Idle evidence must be an object.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in evidence.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value.Clone())) throw new ArgumentException("Duplicate idle evidence field.");
        if (!fields.TryAdd("admissionResource", Element(selection.Current)) ||
            !fields.TryAdd("admissionBaseline", Element(selection)))
            throw new ArgumentException("Idle evidence conflicts with reserved admission fields.");
        return Element(fields);
    }
}
