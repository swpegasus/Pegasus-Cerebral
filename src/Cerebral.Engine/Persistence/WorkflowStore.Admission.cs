using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

public sealed partial class WorkflowStore
{
    // Bind once before recovery/runtime construction. Legacy is per-store, never a fallback
    // for a host which has discovered a required enrollment/head. The host owns that decision.
    public WorkflowAdmissionController Admission { get; init; } = new();
    private WorkflowAdmissionContext? operationContext;
    internal WorkflowStore ForAdmission(WorkflowAdmissionContext context)
    {
        if (!ReferenceEquals(context.Owner, Admission)) throw new ArgumentException("Admission owner differs.");
        return new WorkflowStore(journal) { Admission = Admission, operationContext = context };
    }
    public WorkflowRunAdmissionAnchor ReadAdmissionAnchor(string runId)
    {
        Identifier(runId, nameof(runId));
        using var connection = journal.Open();
        return AdmissionAnchor(connection, null, runId) ?? throw new KeyNotFoundException("Workflow run was not found.");
    }
    private static WorkflowRunAdmissionAnchor? AdmissionAnchor(SqliteConnection connection, SqliteTransaction? transaction, string id)
    {
        using var command = EventJournal.Command(connection, transaction,
            "SELECT conversation_id,length(CAST(submission AS BLOB)),CASE WHEN length(CAST(submission AS BLOB))<=$maximum THEN submission ELSE NULL END FROM workflow_runs WHERE id=$id;");
        command.Parameters.AddWithValue("$id", id); command.Parameters.AddWithValue("$maximum", MaximumRunBytes);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.GetInt64(1) > MaximumRunBytes || reader.IsDBNull(2))
            throw new InvalidDataException("Stored admission anchor exceeds its bound.");
        return new(id, reader.GetString(0), SubmissionSha(reader.GetString(2)));
    }
    private static string SubmissionSha(string submission) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(submission)));
    internal WorkflowAdmissionScope AdmissionScope(string id, WorkflowAdmissionOperation kind) => new(kind, ReadAdmissionAnchor(id));
    internal void BeginProvider(WorkflowRun run, string phase)
    {
        RequireCurrentAdmission(run.Id);
        Admission.Check(operationContext, ReadAdmissionAnchor(run.Id));
        operationContext?.BeginProvider(phase);
    }
    internal void RequireNewTurn()
    {
        if (operationContext is { } context) Admission.RequireNewTurn(context);
        else Admission.Execute(new(WorkflowAdmissionOperation.Run), _ => true).RequireValue();
    }
    internal void RequireMutable(string id)
    {
        RequireCurrentAdmission(id);
        Admission.Check(operationContext, ReadAdmissionAnchor(id));
    }
    // Explicit transaction-keyed contexts, never thread/AsyncLocal authority. Static helpers
    // already receive this exact transaction. Context cannot escape to another transaction.
    private sealed class MutationContext(WorkflowAdmissionController owner, WorkflowAdmissionContext operation)
    {
        public WorkflowAdmissionController Owner { get; } = owner;
        public WorkflowAdmissionContext Operation { get; } = operation;
        public Dictionary<string, FreshAdmissionIntent> Fresh { get; } = new(StringComparer.Ordinal);
        public Dictionary<WorkflowAdmissionResourceKey, AdmissionResourceProof> Resources { get; } = [];
        public Dictionary<WorkflowAdmissionResourceKey, SlotProof> Slots { get; } = [];
        public AdmissionReadBudget ReadBudget { get; } = new();
    }
    private static readonly ConditionalWeakTable<SqliteTransaction, MutationContext> mutationContexts = new();
    private T AdmissionTransact<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        T Commit(WorkflowAdmissionContext context) => journal.Transact((connection, transaction) =>
        {
            Admission.RequireContext(context);
            var mutation = new MutationContext(Admission, context);
            if (!Admission.IsLegacy)
            {
                RequireAdmissionEpochFormat(connection, transaction, Admission.Snapshot!.Binding, mutation.ReadBudget, default);
                if (UsesSlots) RequireAdmissionSlotsFormat(connection, transaction, Admission.Snapshot.Binding, mutation.ReadBudget, default);
            }
            mutationContexts.Add(transaction, mutation);
            try
            {
                ConfigureAdmissionQueries(connection, Admission);
                var result = action(connection, transaction);
                FinishAdmissionTransaction(connection, transaction, mutation);
                return result;
            }
            finally { mutationContexts.Remove(transaction); }
        });
        return operationContext is { } admitted ? Commit(admitted) :
            Admission.Execute(new(WorkflowAdmissionOperation.Mutation), Commit).RequireValue();
    }
    private static MutationContext Mutation(SqliteTransaction transaction) =>
        mutationContexts.TryGetValue(transaction, out var context) ? context :
            throw new InvalidOperationException("A workflow mutation has no explicit admission transaction.");
    private static void GuardMutation(SqliteConnection connection, SqliteTransaction transaction, WorkflowRun run)
    {
        var context = Mutation(transaction);
        context.Owner.RequireContext(context.Operation);
        if (context.Owner.IsLegacy) return;
        var anchor = AdmissionAnchor(connection, transaction, run.Id);
        if (anchor is null)
        {
            var intent = FreshAdmission(transaction, run.Submission);
            if (intent.Id != run.Id || intent.SubmissionText is null || intent.SubmissionText != Serialize(run.Submission))
                throw EpochDenied(context.Owner.Snapshot!.Binding, WorkflowAdmissionDenialCode.AnchorMismatch);
            context.Owner.Check(context.Operation, new(run.Id, run.Submission.ConversationId, SubmissionSha(intent.SubmissionText)));
        }
        else
        {
            context.Owner.Check(context.Operation, anchor);
            _ = ReadCurrentAdmissionStamp(connection, transaction, context.Owner.Snapshot!.Binding, run.Id, context.ReadBudget);
        }
    }
    private static void GuardMutation(SqliteConnection connection, SqliteTransaction transaction, string runId)
    {
        var run = Read(connection, transaction, runId);
        if (run is not null) GuardMutation(connection, transaction, run);
        else { var context = Mutation(transaction); context.Owner.CheckAbsent(context.Operation, runId); }
    }
    private static void GuardResource(SqliteConnection connection, SqliteTransaction transaction,
        string conversationId, WorkflowRetainedResourceKind kind, string resourceId)
    {
        var context = Mutation(transaction);
        context.Owner.CheckResource(context.Operation, conversationId, kind, resourceId);
        if (UsesSlotsIn(transaction))
        {
            CaptureSlot(connection, transaction, new(conversationId, kind, resourceId));
            return;
        }
        CaptureAdmissionResource(connection, transaction, new(conversationId, kind, resourceId));
        // These mutable cache/request rows have an actual owning run. A shared conversation
        // is not itself excluded; fresh append/index updates remain possible in that same CID.
        string? owner = null;
        if (kind == WorkflowRetainedResourceKind.ConversationCheckpoint)
        {
            using var query = EventJournal.Command(connection, transaction,
                "SELECT run_id FROM conversation_context_checkpoints WHERE conversation_id=$conversation;");
            query.Parameters.AddWithValue("$conversation", conversationId); owner = query.ExecuteScalar() as string;
        }
        else if (kind == WorkflowRetainedResourceKind.CompactionRequest)
        {
            using var query = EventJournal.Command(connection, transaction,
                "SELECT consumed_by_run_id FROM conversation_compaction_requests WHERE request_id=$id;");
            query.Parameters.AddWithValue("$id", resourceId); owner = query.ExecuteScalar() as string;
        }
        if (owner is not null) GuardMutation(connection, transaction, owner);
    }
    private static void GuardCancelTree(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        var context = Mutation(transaction);
        if (context.Owner.IsLegacy) return;
        var pending = new Stack<(string Id, bool Recurse)>();
        var seen = new HashSet<(string Id, bool Recurse)>(); pending.Push((id, true));
        while (pending.TryPop(out var next))
        {
            if (!seen.Add(next)) continue;
            if (seen.Count > 8192) throw new ArgumentException("Cancellation target closure exceeds its admission bound.");
            GuardMutation(connection, transaction, next.Id);
            if (!next.Recurse) continue;
            var run = Required(connection, transaction, next.Id);
            if (!run.IsTerminal && !run.CancelRequested)
            {
                if (run.PendingContinuationTarget is { } target && run.Effect?.State == WorkflowEffectState.Prepared)
                    pending.Push((target.Source.RunId, false));
                if (run.ContinuationFrames?.LastOrDefault() is { Route: WorkflowContinuationRoute.ParentHost } frame &&
                    run.Effect?.State == WorkflowEffectState.Dispatched && run.Effect.Id == frame.Invocation.Effect.Id &&
                    frame.Phase is WorkflowCommandFramePhase.HeldForParent or WorkflowCommandFramePhase.AwaitingChild or WorkflowCommandFramePhase.ResumeReady)
                    pending.Push((frame.TargetRunId, false));
            }
            // Match CancelTree's actual recursive selection. Terminal siblings are passive
            // dependencies, not mutation targets, and a parent waiter is not recursively cancelled.
            using var query = EventJournal.Command(connection, transaction,
                "SELECT id FROM workflow_runs WHERE json_extract(submission,'$.parentRunId')=$parent AND status NOT IN ('Completed','Failed','Cancelled');");
            query.Parameters.AddWithValue("$parent", next.Id); using var reader = query.ExecuteReader();
            while (reader.Read()) pending.Push((reader.GetString(0), true));
        }
    }
}
