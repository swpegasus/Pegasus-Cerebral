using Cerebral.Core;
using System.Data.Common;
using System.Text;
using System.Text.Json;

namespace Cerebral.Programming;

public sealed record ProgrammingProjectSummary(string Id, string Name, string RootPath, string Purpose,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int MilestoneCount, int OpenItemCount);
public sealed record ProgrammingWorkItem(long Id, long MilestoneId, string Title, string Details, string Kind,
    string Status, string Notes, IReadOnlyList<string> FilePaths, DateTimeOffset UpdatedAt);
public sealed record ProgrammingMilestone(long Id, int Sequence, string Title, string Objective, string Status,
    IReadOnlyList<ProgrammingWorkItem> Items);
public sealed record ProgrammingDecision(long Id, string Title, string Decision, string Rationale, DateTimeOffset CreatedAt);
public sealed record ProgrammingCheck(long Id, string Kind, string Command, string Outcome, string Details, DateTimeOffset CreatedAt);
public sealed record ProgrammingProjectDetails(ProgrammingProjectSummary Project, IReadOnlyList<ProgrammingMilestone> Milestones,
    IReadOnlyList<ProgrammingDecision> Decisions, IReadOnlyList<ProgrammingCheck> Checks);
public sealed record ProgrammingPlanMilestone(string Title, string Objective, IReadOnlyList<ProgrammingPlanItem> Items);
public sealed record ProgrammingPlanItem(string Title, string Details, string Kind);

public sealed class ProgrammingLibrary : IDisposable
{
    private readonly string directory;
    private readonly IServiceOwnedDatabaseInventoryLibraryV1 inventory;
    private readonly object gate = new();
    private readonly HashSet<Task> operations = [];
    private readonly AsyncLocal<Task?> currentOperation = new();
    private bool closing;
    private Task? close;

    // A path describes existing public metadata. It cannot mint a database owner.
    public ProgrammingLibrary(string dataDirectory, IServiceOwnedDatabaseInventoryLibraryV1 admittedLibrary)
    {
        inventory = admittedLibrary ?? throw new ArgumentNullException(nameof(admittedLibrary));
        directory = Path.Combine(Path.GetFullPath(dataDirectory), "Projects");
    }
    private Task<T> Run<T>(Func<Task<T>> start)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) { if (closing) throw new ObjectDisposedException(nameof(ProgrammingLibrary)); operations.Add(result.Task); }
        _ = Complete(); return result.Task;
        async Task Complete()
        {
            var prior = currentOperation.Value; currentOperation.Value = result.Task;
            T value = default!; Exception? failure = null;
            try { value = await start().ConfigureAwait(false); } catch (Exception error) { failure = error; }
            finally { currentOperation.Value = prior; }
            lock (gate)
            {
                if (failure is OperationCanceledException) result.TrySetCanceled();
                else if (failure is not null) result.TrySetException(failure); else result.TrySetResult(value);
                operations.Remove(result.Task);
            }
        }
    }
    public Task CloseAsync()
    {
        Task[] pending; TaskCompletionSource done;
        lock (gate)
        {
            if (currentOperation.Value is { } own && operations.Contains(own)) throw new InvalidOperationException("A Programming operation cannot close its own library.");
            if (close is not null) return close;
            closing = true; pending = operations.ToArray(); done = new(TaskCreationOptions.RunContinuationsAsynchronously); close = done.Task;
        }
        _ = Close(); return done.Task;
        async Task Close()
        {
            try
            {
                foreach (var original in pending) try { await original.ConfigureAwait(false); } catch { /* Terminal domain failures do not abandon resource close. */ }
                var outcome = await inventory.CloseAsync().ConfigureAwait(false);
                if (outcome.State != OwnedDatabaseCloseStateV1.Closed || !outcome.OwnershipReleased)
                    throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified);
                done.TrySetResult();
            }
            catch (Exception error) { done.TrySetException(error); }
        }
    }
    public void Dispose() => CloseAsync().GetAwaiter().GetResult();

    public object Status() => StatusAsync().GetAwaiter().GetResult();
    public IReadOnlyList<ProgrammingProjectSummary> List() => ListAsync().GetAwaiter().GetResult();
    public ProgrammingProjectSummary Create(string name, string rootPath, string purpose) => CreateAsync(name, rootPath, purpose).GetAwaiter().GetResult();
    public ProgrammingProjectDetails Inspect(string projectId) => InspectAsync(projectId).GetAwaiter().GetResult();
    public ProgrammingProjectDetails SavePlan(string projectId, IReadOnlyList<ProgrammingPlanMilestone> plan) => SavePlanAsync(projectId, plan).GetAwaiter().GetResult();
    public ProgrammingWorkItem UpdateItem(string projectId, long itemId, string status, string notes, IReadOnlyList<string> filePaths) => UpdateItemAsync(projectId, itemId, status, notes, filePaths).GetAwaiter().GetResult();
    public ProgrammingDecision RecordDecision(string projectId, string title, string decision, string rationale) => RecordDecisionAsync(projectId, title, decision, rationale).GetAwaiter().GetResult();
    public ProgrammingCheck RecordCheck(string projectId, string kind, string commandText, string outcome, string details) => RecordCheckAsync(projectId, kind, commandText, outcome, details).GetAwaiter().GetResult();
    public object Context(string projectId, string focus, int maximumBytes) => ContextAsync(projectId, focus, maximumBytes).GetAwaiter().GetResult();
    public Task<object> StatusAsync(CancellationToken token = default) => Run(async () => (object)new ProgrammingLibraryStatus(directory, (await ListCoreAsync(token).ConfigureAwait(false)).Count));
    public Task<IReadOnlyList<ProgrammingProjectSummary>> ListAsync(CancellationToken token = default) => Run(() => ListCoreAsync(token));
    public Task<ProgrammingProjectSummary> CreateAsync(string name, string rootPath, string purpose, CancellationToken token = default) => Run(() => CreateCoreAsync(name, rootPath, purpose, token));
    public Task<ProgrammingProjectDetails> InspectAsync(string projectId, CancellationToken token = default) => Run(() => InspectCoreAsync(projectId, token));
    public Task<ProgrammingProjectDetails> SavePlanAsync(string projectId, IReadOnlyList<ProgrammingPlanMilestone> plan, CancellationToken token = default) => Run(() => SavePlanCoreAsync(projectId, plan, token));
    public Task<ProgrammingWorkItem> UpdateItemAsync(string projectId, long itemId, string status, string notes, IReadOnlyList<string> filePaths, CancellationToken token = default) => Run(() => UpdateCoreAsync(projectId, itemId, status, notes, filePaths, token));
    public Task<ProgrammingDecision> RecordDecisionAsync(string projectId, string title, string decision, string rationale, CancellationToken token = default) => Run(() => DecisionCoreAsync(projectId, title, decision, rationale, token));
    public Task<ProgrammingCheck> RecordCheckAsync(string projectId, string kind, string commandText, string outcome, string details, CancellationToken token = default) => Run(() => CheckCoreAsync(projectId, kind, commandText, outcome, details, token));
    public Task<object> ContextAsync(string projectId, string focus, int maximumBytes, CancellationToken token = default) => Run(() => ContextCoreAsync(projectId, focus, maximumBytes, token));

    private sealed class DiscoveryFailures
    {
        private long count; private readonly List<string> labels = [];
        internal void Add(string id, Exception error)
        {
            count = checked(count + 1);
            if (labels.Count < 8) labels.Add(id + " (" + (error is OwnedDatabaseResourceExceptionV1 sdk ? "storage " + sdk.Code : error is JsonException or FormatException or InvalidDataException ? "invalid metadata" : error is UnauthorizedAccessException ? "access denied" : "I/O error") + ")");
        }
        internal void RequireHealthy()
        {
            if (count != 0) throw new IOException($"Programming project storage could not read {count} project(s): {string.Join("; ", labels)}" +
                (count > labels.Count ? "; additional failures omitted" : "") + ". Check the named project storage and access, then refresh. No project was removed or repaired.");
        }
    }
    private static bool StorageFailure(Exception error) => error is OwnedDatabaseResourceExceptionV1 or IOException or UnauthorizedAccessException or FormatException or JsonException or InvalidDataException;
    private async Task<IReadOnlyList<ProgrammingProjectSummary>> ListCoreAsync(CancellationToken token)
    {
        var projects = new List<ProgrammingProjectSummary>(); var failures = new DiscoveryFailures();
        try
        {
            await inventory.EnumerateAsync(async (id, ct) =>
            {
                try { projects.Add(await SummaryAsync(id, ct).ConfigureAwait(false)); }
                catch (Exception error) when (StorageFailure(error)) { failures.Add(id, error); }
            }, (_, _) => Task.CompletedTask, token).ConfigureAwait(false);
        }
        catch (OwnedDatabaseResourceExceptionV1 error) { throw new IOException("Programming project storage enumeration could not be completed (" + error.Code + "). Check storage availability and access, then refresh. No project was removed or repaired."); }
        failures.RequireHealthy();
        return projects.OrderByDescending(p => p.UpdatedAt).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private async Task<ProgrammingProjectSummary> CreateCoreAsync(string name, string rootPath, string purpose, CancellationToken token)
    {
        name = Required(name, nameof(name), 160); purpose = Bounded(purpose, nameof(purpose), 4000);
        if (!Path.IsPathFullyQualified(rootPath)) throw new ArgumentException("The programming project root must be an absolute path.");
        rootPath = Path.GetFullPath(rootPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        ProgrammingProjectSummary? existing = null, created = null; var failures = new DiscoveryFailures();
        await inventory.EnumerateAsync(async (id, ct) =>
        {
            try
            {
                var summary = await SummaryAsync(id, ct).ConfigureAwait(false);
                if (string.Equals(Path.GetFullPath(summary.RootPath), rootPath, comparison) &&
                    (existing is null || summary.UpdatedAt > existing.UpdatedAt || summary.UpdatedAt == existing.UpdatedAt && StringComparer.OrdinalIgnoreCase.Compare(summary.Name, existing.Name) < 0)) existing = summary;
            }
            catch (Exception error) when (StorageFailure(error)) { failures.Add(id, error); }
        }, async (pass, ct) =>
        {
            failures.RequireHealthy(); if (existing is not null) return;
            // This capability is used once, only inside the actual successful host
            // completion callback. Receipt/count data never authorizes a create.
            var id = Guid.NewGuid().ToString("N"); var sink = new ProgrammingDatabaseJsonStream.Consumer("project");
            var receipt = await pass.UseCreateNewJsonStreamAsync(id, async (selected, emitter, stop) =>
            {
                try
                {
                    using var connection = selected.OpenConnection(); EnsureSchema(connection);
                    var now = DateTimeOffset.UtcNow.ToString("O");
                    // Normally all bound values fit the SDK cell guard. A legal long
                    // root is written in bounded pieces under one atomic transaction,
                    // preserving the old single INSERT's all-or-nothing visibility.
                    var segmentedRoot = Encoding.UTF8.GetByteCount(rootPath) > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes;
                    using var transaction = segmentedRoot ? connection.BeginTransaction() : null;
                    using (var command = connection.CreateCommand())
                    {
                        command.Transaction = transaction;
                        command.CommandText = "INSERT INTO project(id,name,root_path,purpose,created_at,updated_at) VALUES($id,$name,$root,$purpose,$now,$now);";
                        Set(command, "$id", id); Set(command, "$name", name); Set(command, "$root", segmentedRoot ? "" : rootPath); Set(command, "$purpose", purpose); Set(command, "$now", now); command.ExecuteNonQuery();
                    }
                    if (segmentedRoot) AppendRoot(connection, transaction!, id, rootPath);
                    transaction?.Commit();
                    await ReadSummaryAsync(connection, emitter, stop).ConfigureAwait(false);
                    await ProgrammingDatabaseJsonStream.FinishAsync(emitter, stop).ConfigureAwait(false);
                }
                catch (Exception error) when (DomainRefusal(error)) { await ProgrammingDatabaseJsonStream.RefuseAsync(emitter, error, stop).ConfigureAwait(false); }
            }, sink.AcceptAsync, ct).ConfigureAwait(false);
            sink.Complete(receipt); created = sink.Summary();
        }, token).ConfigureAwait(false);
        failures.RequireHealthy(); return existing ?? created ?? throw new InvalidDataException("Programming creation did not complete.");
    }
    private static void AppendRoot(DbConnection connection, DbTransaction transaction, string id, string value)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE project SET root_path=root_path || $piece WHERE id=$id;"; Set(command, "$id", id); Set(command, "$piece", "");
        foreach (var piece in ProgrammingDatabaseJsonStream.InputPieces(value))
        { Set(command, "$piece", piece); command.ExecuteNonQuery(); }
    }
    private async Task<ProgrammingProjectSummary> SummaryAsync(string id, CancellationToken token)
    { var result = await SelectedAsync(id, ["project"], async (session, emitter, ct) => { using var connection = session.OpenConnection(); await ReadSummaryAsync(connection, emitter, ct).ConfigureAwait(false); }, token).ConfigureAwait(false); return result.Summary(); }
    private async Task<ProgrammingProjectDetails> InspectCoreAsync(string id, CancellationToken token)
    { var result = await SelectedAsync(id, Parts, ReadGraphAsync, token).ConfigureAwait(false); return result.Details(); }
    private static readonly string[] Parts = ["project", "items", "milestones", "decisions", "checks"];
    private static bool DomainRefusal(Exception error) => error is ArgumentException or InvalidOperationException or InvalidDataException;
    private async Task<ProgrammingDatabaseJsonStream.Consumer> SelectedAsync(string id, string[] parts,
        Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> operation, CancellationToken token)
    {
        id = ProjectId(id); var sink = new ProgrammingDatabaseJsonStream.Consumer(parts);
        var receipt = await inventory.UseExistingJsonStreamAsync(id, async (selected, emitter, ct) =>
        {
            try { ct.ThrowIfCancellationRequested(); await operation(selected, emitter, ct).ConfigureAwait(false); await ProgrammingDatabaseJsonStream.FinishAsync(emitter, ct).ConfigureAwait(false); }
            catch (Exception error) when (DomainRefusal(error)) { await ProgrammingDatabaseJsonStream.RefuseAsync(emitter, error, ct).ConfigureAwait(false); }
        }, sink.AcceptAsync, token).ConfigureAwait(false);
        sink.Complete(receipt); return sink;
    }
    private static async Task ReadGraphAsync(IServiceOwnedDatabaseSelectedSessionV1 selected, IServiceOwnedDatabaseJsonEmitterV1 emitter, CancellationToken token)
    {
        using (var summary = selected.OpenConnection()) await ReadSummaryAsync(summary, emitter, token).ConfigureAwait(false);
        using var connection = selected.OpenConnection();
        await QueryAsync(connection, "SELECT id,milestone_id,title,details,kind,status,notes,file_paths,updated_at FROM work_items ORDER BY id;", "items", emitter, token).ConfigureAwait(false);
        await QueryAsync(connection, "SELECT id,sequence,title,objective,status FROM milestones ORDER BY sequence,id;", "milestones", emitter, token).ConfigureAwait(false);
        await QueryAsync(connection, "SELECT id,title,decision,rationale,created_at FROM decisions ORDER BY id DESC LIMIT 100;", "decisions", emitter, token).ConfigureAwait(false);
        await QueryAsync(connection, "SELECT id,kind,command,outcome,details,created_at FROM checks ORDER BY id DESC LIMIT 100;", "checks", emitter, token).ConfigureAwait(false);
    }
    private static Task ReadSummaryAsync(DbConnection connection, IServiceOwnedDatabaseJsonEmitterV1 emitter, CancellationToken token) => QueryAsync(connection,
        "SELECT id,name,root_path,purpose,created_at,updated_at,(SELECT COUNT(*) FROM milestones),(SELECT COUNT(*) FROM work_items WHERE status NOT IN ('done','cancelled')) FROM project LIMIT 1;", "project", emitter, token);
    private static async Task QueryAsync(DbConnection connection, string sql, string part, IServiceOwnedDatabaseJsonEmitterV1 emitter, CancellationToken token)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql;
        using var reader = command.ExecuteReader(); await ProgrammingDatabaseJsonStream.RowsAsync(reader, part, emitter, token).ConfigureAwait(false);
    }
    private async Task<ProgrammingProjectDetails> SavePlanCoreAsync(string id, IReadOnlyList<ProgrammingPlanMilestone> plan, CancellationToken token)
    {
        if (plan.Count is < 1 or > 50) throw new ArgumentException("A programming plan needs 1-50 milestones.");
        var result = await SelectedAsync(id, Parts, async (selected, emitter, ct) =>
        {
            using (var connection = selected.OpenConnection())
            using (var transaction = connection.BeginTransaction())
            {
                using (var check = connection.CreateCommand()) { check.Transaction = transaction; check.CommandText = "SELECT COUNT(*) FROM milestones;"; if (Convert.ToInt32(check.ExecuteScalar()) > 0) throw new InvalidOperationException("This project already has a plan. Update its individual work items instead of silently replacing it."); }
                using var add = connection.CreateCommand(); add.Transaction = transaction;
                add.CommandText = "INSERT INTO milestones(sequence,title,objective,status) VALUES($sequence,$title,$objective,'planned'); SELECT last_insert_rowid();";
                using var work = connection.CreateCommand(); work.Transaction = transaction;
                work.CommandText = "INSERT INTO work_items(milestone_id,title,details,kind,status,notes,file_paths,updated_at) VALUES($milestone,$title,$details,$kind,'planned','', '[]',$now);";
                for (var index = 0; index < plan.Count; index++)
                {
                    ct.ThrowIfCancellationRequested(); var milestone = plan[index];
                    Set(add, "$sequence", index + 1); Set(add, "$title", Required(milestone.Title, "milestone title", 200)); Set(add, "$objective", Bounded(milestone.Objective, "milestone objective", 8000)); var milestoneId = Convert.ToInt64(add.ExecuteScalar());
                    if (milestone.Items.Count is < 1 or > 100) throw new ArgumentException("Each milestone needs 1-100 work items.");
                    foreach (var item in milestone.Items)
                    {
                        ct.ThrowIfCancellationRequested(); Set(work, "$milestone", milestoneId); Set(work, "$title", Required(item.Title, "work item title", 240)); Set(work, "$details", Bounded(item.Details, "work item details", 12000));
                        Set(work, "$kind", Required(item.Kind, "work item kind", 60)); Set(work, "$now", DateTimeOffset.UtcNow.ToString("O")); work.ExecuteNonQuery();
                    }
                }
                Touch(connection, transaction); transaction.Commit();
            }
            // Post-image reads were always after commit, on separate reads. Failure
            // here does not roll back or authorize replay of the committed plan.
            await ReadGraphAsync(selected, emitter, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false); return result.Details();
    }
    private async Task<ProgrammingWorkItem> UpdateCoreAsync(string id, long itemId, string status, string notes, IReadOnlyList<string> filePaths, CancellationToken token)
    {
        if (status is not ("planned" or "active" or "blocked" or "done" or "cancelled")) throw new ArgumentException("Work item status is invalid.");
        if (filePaths.Count > 32 || filePaths.Any(p => p.Length > 1000)) throw new ArgumentException("A work item supports at most 32 bounded file paths.");
        var result = await SelectedAsync(id, Parts, async (selected, emitter, ct) =>
        {
            using (var connection = selected.OpenConnection()) using (var transaction = connection.BeginTransaction())
            {
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "UPDATE work_items SET status=$status,notes=$notes,file_paths=$paths,updated_at=$now WHERE id=$id;";
                Set(command, "$status", status); Set(command, "$notes", Bounded(notes, nameof(notes), 16000)); Set(command, "$paths", JsonSerializer.Serialize(filePaths)); Set(command, "$now", DateTimeOffset.UtcNow.ToString("O")); Set(command, "$id", itemId);
                if (command.ExecuteNonQuery() != 1) throw new ArgumentException("The programming work item was not found."); Touch(connection, transaction); transaction.Commit();
            }
            await ReadGraphAsync(selected, emitter, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false); return result.Details().Milestones.SelectMany(m => m.Items).Single(i => i.Id == itemId);
    }
    private async Task<ProgrammingDecision> DecisionCoreAsync(string id, string title, string decision, string rationale, CancellationToken token)
    {
        var values = new[] { Required(title, nameof(title), 240), Bounded(decision, nameof(decision), 12000), Bounded(rationale, nameof(rationale), 12000) };
        var result = await InsertAsync(id, "INSERT INTO decisions(title,decision,rationale,created_at) VALUES($a,$b,$c,$now); SELECT last_insert_rowid();", values, token).ConfigureAwait(false);
        return result.Graph.Decisions.Single(d => d.Id == result.Id);
    }
    private async Task<ProgrammingCheck> CheckCoreAsync(string id, string kind, string commandText, string outcome, string details, CancellationToken token)
    {
        var values = new[] { Required(kind, nameof(kind), 60), Bounded(commandText, "command", 4000), Required(outcome, nameof(outcome), 60), Bounded(details, nameof(details), 16000) };
        var result = await InsertAsync(id, "INSERT INTO checks(kind,command,outcome,details,created_at) VALUES($a,$b,$c,$d,$now); SELECT last_insert_rowid();", values, token).ConfigureAwait(false);
        return result.Graph.Checks.Single(c => c.Id == result.Id);
    }
    private async Task<(long Id, ProgrammingProjectDetails Graph)> InsertAsync(string id, string sql, string[] values, CancellationToken token)
    {
        var result = await SelectedAsync(id, ["insert", .. Parts], async (selected, emitter, ct) =>
        {
            long inserted;
            using (var connection = selected.OpenConnection()) using (var transaction = connection.BeginTransaction())
            {
                using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
                for (var i = 0; i < values.Length; i++) Set(command, "$" + (char)('a' + i), values[i]); Set(command, "$now", DateTimeOffset.UtcNow.ToString("O")); inserted = Convert.ToInt64(command.ExecuteScalar());
                Touch(connection, transaction); transaction.Commit();
            }
            await ProgrammingDatabaseJsonStream.NumberAsync("insert", inserted, emitter, ct).ConfigureAwait(false);
            await ReadGraphAsync(selected, emitter, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false); return (result.Number("insert"), result.Details());
    }
    internal static string MilestoneStatus(IReadOnlyList<ProgrammingWorkItem> items)
    {
        if (items.Any(item => item.Status is not ("planned" or "active" or "blocked" or "done" or "cancelled")))
            throw new InvalidDataException("A programming work item has an invalid status. Inspect its project metadata before continuing.");
        if (items.Count == 0) return "planned";
        if (items.All(item => item.Status == "cancelled")) return "cancelled";
        if (items.All(item => item.Status is "done" or "cancelled")) return "done";
        if (items.Any(item => item.Status == "blocked")) return "blocked";
        return items.Any(item => item.Status is "active" or "done") ? "active" : "planned";
    }

    private async Task<object> ContextCoreAsync(string projectId, string focus, int maximumBytes, CancellationToken token)
    {
        maximumBytes = Math.Clamp(maximumBytes, 1024, 24 * 1024);
        focus = Bounded(focus, nameof(focus), 2000);
        var project = await InspectCoreAsync(projectId, token).ConfigureAwait(false);
        var active = project.Milestones.SelectMany(milestone => milestone.Items
            .Where(item => item.Status is "planned" or "active" or "blocked")
            .Select(item => new ProgrammingContextActive(milestone.Title, item))).ToArray();
        var decisions = project.Decisions.ToArray();
        var checks = project.Checks.ToArray();
        var activeIds = active.Select(entry => entry.Item.Id).ToArray();
        var decisionIds = decisions.Select(entry => entry.Id).ToArray();
        var checkIds = checks.Select(entry => entry.Id).ToArray();
        var limits = new[] { Math.Min(40, active.Length), Math.Min(20, decisions.Length), Math.Min(20, checks.Length) };

        object Projection(bool reducedProject, int[] counts)
        {
            var identity = reducedProject ? new ProgrammingProjectIdentity(project.Project.Id, project.Project.RootPath) : null;
            var fullProject = reducedProject ? null : project.Project;
            var selectedActive = active.Take(counts[0]).ToArray();
            var selectedDecisions = decisions.Take(counts[1]).ToArray();
            var selectedChecks = checks.Take(counts[2]).ToArray();
            var truncated = reducedProject || counts[0] < active.Length || counts[1] < decisions.Length || counts[2] < checks.Length;
            var omitted = new ProgrammingContextOmitted(
                "ordered inspect suffixes; active=planned|active|blocked; history=latest100",
                reducedProject ? new[] { "name", "purpose", "createdAt", "updatedAt", "milestoneCount", "openItemCount" } : [],
                OmittedSuffix(activeIds, counts[0]), OmittedSuffix(decisionIds, counts[1]), OmittedSuffix(checkIds, counts[2]));
            var recovery = new ProgrammingContextRecovery("program.inspect", new ProgrammingContextArguments(project.Project.Id));
            return reducedProject
                ? new ProgrammingReducedContext(identity!, focus, selectedActive, selectedDecisions, selectedChecks, truncated, omitted, recovery)
                : new ProgrammingFullContext(fullProject!, focus, selectedActive, selectedDecisions, selectedChecks, truncated, omitted, recovery);
        }
        // The service serializes with these indented options. Compact/default JSON undercounts
        // the actual response, including omission metadata and escaped Unicode.
        static int Bytes(object value) => ProgrammingLibraryJson.Utf8(value).Length;
        var full = Projection(false, limits);
        if (Bytes(full) <= maximumBytes) return full;

        var counts = new int[3];
        var bounded = Projection(true, counts);
        var floor = Bytes(bounded);
        if (floor > maximumBytes)
            throw new InvalidOperationException($"Required programming project/root/focus and recovery metadata need {floor} UTF-8 bytes, exceeding maxUtf8Bytes={maximumBytes}. Increase the budget up to 24576 or narrow focus; required values were not clipped.");

        // Admit whole prefixes only. A suffix's first/last IDs are exact recovery endpoints
        // in program.inspect order, not an integer range or an immutable plan revision.
        for (var collection = 0; collection < counts.Length; collection++)
        {
            while (counts[collection] < limits[collection])
            {
                counts[collection]++;
                var candidate = Projection(true, counts);
                if (Bytes(candidate) > maximumBytes) { counts[collection]--; break; }
                bounded = candidate;
            }
        }
        return bounded;
    }

    private static ProgrammingContextOmission? OmittedSuffix(long[] ids, int included) => included == ids.Length
        ? null : new(ids.Length - included, ids[included], ids[^1]);


    private static string ProjectId(string id)
    {
        if (id is null || id.Length != 32 || id.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("The programming project ID is invalid.");
        return id.ToLowerInvariant();
    }
    private static void Set(DbCommand command, string name, object value)
    {
        if (command.Parameters.Contains(name)) { command.Parameters[name].Value = value; return; }
        var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
    }
    private static void Touch(DbConnection connection, DbTransaction transaction)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "UPDATE project SET updated_at=$now;"; Set(command, "$now", DateTimeOffset.UtcNow.ToString("O")); command.ExecuteNonQuery();
    }
    private static void EnsureSchema(DbConnection connection)
    {
        using var command = connection.CreateCommand(); command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS project(id TEXT PRIMARY KEY,name TEXT NOT NULL,root_path TEXT NOT NULL,purpose TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS milestones(id INTEGER PRIMARY KEY AUTOINCREMENT,sequence INTEGER NOT NULL,title TEXT NOT NULL,objective TEXT NOT NULL,status TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS work_items(id INTEGER PRIMARY KEY AUTOINCREMENT,milestone_id INTEGER NOT NULL REFERENCES milestones(id) ON DELETE CASCADE,title TEXT NOT NULL,details TEXT NOT NULL,kind TEXT NOT NULL,status TEXT NOT NULL,notes TEXT NOT NULL,file_paths TEXT NOT NULL,updated_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS decisions(id INTEGER PRIMARY KEY AUTOINCREMENT,title TEXT NOT NULL,decision TEXT NOT NULL,rationale TEXT NOT NULL,created_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS checks(id INTEGER PRIMARY KEY AUTOINCREMENT,kind TEXT NOT NULL,command TEXT NOT NULL,outcome TEXT NOT NULL,details TEXT NOT NULL,created_at TEXT NOT NULL);
            """; command.ExecuteNonQuery();
    }
    private static string Required(string value, string field, int max) { value = (value ?? "").Trim(); if (value.Length is 0 || value.Length > max || value.Contains('\0')) throw new ArgumentException($"{field} must contain 1-{max} safe characters."); return value; }
    private static string Bounded(string value, string field, int max) { value ??= ""; if (value.Length > max || value.Contains('\0')) throw new ArgumentException($"{field} exceeds {max} safe characters."); return value.Trim(); }
}
