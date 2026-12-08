using System.Collections;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Text;
using Cerebral.Core;

namespace Cerebral.Worker;

// No provider object is returned. These facades are operation-scoped and become
// inert before ownership can be released. They do not sandbox arbitrary native SQL.
internal sealed class OwnedDatabaseSession : IServiceOwnedDatabaseSessionV1
{
    private readonly object gate = new();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private Func<string, OwnedDatabaseOpenModeV1, DbConnection>? open;
    private Func<IReadOnlyList<string>>? list;
    private Action<DbConnection>? adopted;
    private sealed class OriginalTaskSlot(object owner, Task completion)
    { internal object Owner { get; } = owner; internal Task Completion { get; } = completion; internal Task? Original; }
    private readonly List<OriginalTaskSlot> originals = [];
    private readonly List<Connection> connections = [];
    private bool closing;
    internal bool CleanupFailed { get; private set; }
    internal int ConnectionsAttempted { get; private set; }
    internal int ConnectionsClosed { get; private set; }
    internal OwnedDatabaseSession(Func<string, OwnedDatabaseOpenModeV1, DbConnection> open,
        Func<IReadOnlyList<string>> list, Action<DbConnection>? adopted = null) { this.open = open; this.list = list; this.adopted = adopted; }
    internal void RequireLive()
    { lock (gate) if (closing) throw Failure(OwnedDatabaseFailureV1.StaleSession); }
    internal static OwnedDatabaseResourceExceptionV1 Failure(OwnedDatabaseFailureV1 code = OwnedDatabaseFailureV1.Unavailable) => new(code);
    internal T Call<T>(Func<T> action)
    {
        // Serialize synchronous access with revocation. Close cannot race an
        // unawaited synchronous provider call on another callback-owned thread.
        lock (gate)
        {
            RequireLive();
            try { return HostOwnedSqliteProvider.CallProvider(action); }
            catch (OwnedDatabaseResourceExceptionV1 error) { throw Failure(error.Code); }
            catch (OperationCanceledException) { throw new OperationCanceledException("Owned database operation canceled.", CancellationToken.None); }
            catch (Exception) { throw Failure(); }
        }
    }
    internal void Call(Action action) => Call(() => { action(); return true; });
    // Reserve before invoking a provider method, including synchronous failure.
    // The linked source prevents a provider from retaining a plugin registration
    // on the caller's cancellation source after the original task settles.
    internal Task<T> Track<T>(object owner, Func<CancellationToken, Task<T>> factory, CancellationToken callerToken, Func<T, T>? copy = null)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slot = new OriginalTaskSlot(owner, completion.Task);
        lock (gate) { RequireLive(); if (originals.Count >= 4096) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); originals.Add(slot); _ = Complete(); }
        return completion.Task;
        async Task Complete()
        {
            CancellationTokenSource? linked = null;
            T result = default!;
            OwnedDatabaseFailureV1? failure = null;
            var canceled = false;
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
                var original = HostOwnedSqliteProvider.CallProvider(() => factory(linked.Token)) ?? throw Failure(); slot.Original = original;
                var value = await original.ConfigureAwait(false);
                result = copy is null ? value : copy(value);
            }
            catch (OperationCanceledException) { canceled = true; }
            catch (OwnedDatabaseResourceExceptionV1 error) { failure = error.Code; }
            catch { failure = OwnedDatabaseFailureV1.Unavailable; }
            finally
            {
                try { linked?.Dispose(); }
                catch { failure = OwnedDatabaseFailureV1.CleanupUnverified; CleanupFailed = true; }
            }
            if (failure is { } code) completion.TrySetException(Failure(code));
            else if (canceled) completion.TrySetCanceled();
            else completion.TrySetResult(result);
        }
    }
    internal Task TrackVoid(object owner, Func<CancellationToken, Task> factory, CancellationToken callerToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slot = new OriginalTaskSlot(owner, completion.Task);
        lock (gate) { RequireLive(); if (originals.Count >= 4096) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); originals.Add(slot); _ = Complete(); }
        return completion.Task;
        async Task Complete()
        {
            CancellationTokenSource? linked = null;
            OwnedDatabaseFailureV1? failure = null;
            var canceled = false;
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
                var original = HostOwnedSqliteProvider.CallProvider(() => factory(linked.Token)) ?? throw Failure(); slot.Original = original;
                await original.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { canceled = true; }
            catch (OwnedDatabaseResourceExceptionV1 error) { failure = error.Code; }
            catch { failure = OwnedDatabaseFailureV1.Unavailable; }
            finally
            {
                try { linked?.Dispose(); }
                catch { failure = OwnedDatabaseFailureV1.CleanupUnverified; CleanupFailed = true; }
            }
            if (failure is { } code) completion.TrySetException(Failure(code));
            else if (canceled) completion.TrySetCanceled();
            else completion.TrySetResult();
        }
    }
    // Cache the original closure task BEFORE any disposal can synchronously
    // invoke a callback. A fault is sticky; a second call never retries cleanup.
    private sealed class Closure
    {
        private readonly object sync = new();
        private Task? task;
        private Task? original;
        internal bool Started { get { lock (sync) return task is not null; } }
        internal Task Join(Func<Task> close)
        {
            lock (sync)
            {
                if (task is not null) return task;
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                task = completion.Task;
                _ = Complete();
                return task;
                async Task Complete()
                {
                    try
                    {
                        original = close() ?? throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
                        await original.ConfigureAwait(false);
                        original = null;
                        completion.TrySetResult();
                    }
                    catch { completion.TrySetException(Failure(OwnedDatabaseFailureV1.CleanupUnverified)); }
                }
            }
        }
    }
    private Task BeginClose(Closure closure, Func<Task> close)
    { lock (gate) return closure.Join(close); }
    private async Task DrainForAsync(object owner)
    {
        OriginalTaskSlot[] pending;
        lock (gate) pending = originals.Where(slot => ReferenceEquals(slot.Owner, owner)).ToArray();
        foreach (var slot in pending)
        {
            try { await slot.Completion.ConfigureAwait(false); } catch { }
            if (slot.Original is { IsCompleted: false }) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
        }
    }
    public IReadOnlyList<string> ListResourceIds() => Call(() => Array.AsReadOnly(list!().ToArray()));
    public DbConnection OpenConnection(string resourceId, OwnedDatabaseOpenModeV1 mode)
    {
        RequireLive();
        if (!Enum.IsDefined(mode)) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
        lock (gate)
        {
            RequireLive(); if (connections.Count >= 128) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); ConnectionsAttempted++;
            // The manager owns failed creation/open paths and their physical reservation.
            var original = Call(() => open!(resourceId, mode));
            var facade = new Connection(this, original); connections.Add(facade); adopted?.Invoke(original); return facade;
        }
    }
    private readonly Closure sessionClose = new();
    internal Task CloseSessionAsync() => BeginClose(sessionClose, CloseSessionCore);
    private async Task CloseSessionCore()
    {
        OriginalTaskSlot[] pending; lock (gate) { closing = true; pending = originals.ToArray(); }
        foreach (var slot in pending)
        {
            try { await slot.Completion.ConfigureAwait(false); } catch { /* Neutral outcome already projected; original terminal is still required. */ }
            if (slot.Original is { IsCompleted: false }) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
        }
        foreach (var connection in connections.AsEnumerable().Reverse())
        {
            try { await connection.CloseOwnedAsync().ConfigureAwait(false); ConnectionsClosed++; }
            catch { CleanupFailed = true; }
        }
        if (!CleanupFailed)
        { connections.Clear(); originals.Clear(); open = null; list = null; adopted = null; }
        if (CleanupFailed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
    }
    internal static object CopyValue(object? value)
    {
        if (value is null || value == DBNull.Value) return DBNull.Value;
        if (value is byte[] bytes)
        { if (bytes.Length > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); return bytes.ToArray(); }
        if (value is string text)
        { if (StrictUtf8.GetByteCount(text) > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); return text; }
        var type = value.GetType();
        if (!Primitive(type) || value is double d && !double.IsFinite(d) || value is float single && !float.IsFinite(single) || value is char character && char.IsSurrogate(character))
            throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        return value;
    }
    private static bool Primitive(Type type) => type == typeof(bool) || type == typeof(byte) || type == typeof(sbyte) ||
        type == typeof(short) || type == typeof(ushort) || type == typeof(int) || type == typeof(uint) ||
        type == typeof(long) || type == typeof(ulong) || type == typeof(float) || type == typeof(double) ||
        type == typeof(decimal) || type == typeof(char) || type == typeof(Guid) || type == typeof(DateTime) ||
        type == typeof(DateTimeOffset) || type == typeof(string) || type == typeof(byte[]);

    private sealed class Connection(OwnedDatabaseSession session, DbConnection original) : DbConnection
    {
        private DbConnection? raw = original;
        private readonly List<Command> commands = [];
        private readonly List<Transaction> transactions = [];
        private readonly Closure close = new();
        private Task? originalDispose;
        private DbConnection Live => session.Call(() => !close.Started && raw is not null ? raw : throw Failure(OwnedDatabaseFailureV1.StaleSession));
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get { session.RequireLive(); return ""; } set => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); }
        public override string Database { get { session.RequireLive(); return "owned-resource"; } }
        public override string DataSource { get { session.RequireLive(); return "owned-resource"; } }
        public override string ServerVersion => session.Call(() => Live.ServerVersion);
        public override ConnectionState State => raw is null ? ConnectionState.Closed : session.Call(() => Live.State);
        public override int ConnectionTimeout => session.Call(() => Live.ConnectionTimeout);
        public override ISite? Site { get => null; set { if (value is not null) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); } }
        public override event StateChangeEventHandler? StateChange { add => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); remove => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); }
        protected override DbProviderFactory? DbProviderFactory => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override void ChangeDatabase(string databaseName) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override DataTable GetSchema() => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override DataTable GetSchema(string collectionName) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override DataTable GetSchema(string collectionName, string?[] restrictionValues) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override void Open() { session.RequireLive(); if (Live.State != ConnectionState.Open) throw Failure(OwnedDatabaseFailureV1.StaleSession); }
        public override Task OpenAsync(CancellationToken token)
        { if (token.IsCancellationRequested) return Task.FromCanceled(new CancellationToken(true)); Open(); return Task.CompletedTask; }
        public override void EnlistTransaction(System.Transactions.Transaction? transaction) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel level, CancellationToken token)
        {
            if (token.IsCancellationRequested) return ValueTask.FromCanceled<DbTransaction>(new CancellationToken(true));
            return ValueTask.FromResult(BeginDbTransaction(level));
        }
        public override void Close() => CloseOwnedAsync().GetAwaiter().GetResult();
        public override Task CloseAsync() => CloseOwnedAsync();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            return session.Call(() =>
            {
                if (transactions.Count >= 128) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
                var transaction = Live.BeginTransaction(isolationLevel);
                var result = new Transaction(session, this, transaction); transactions.Add(result); return result;
            });
        }
        protected override DbCommand CreateDbCommand()
        {
            return session.Call(() =>
            {
                if (commands.Count >= 4096) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
                var command = Live.CreateCommand();
                var result = new Command(session, this, command); commands.Add(result); return result;
            });
        }
        internal Task CloseOwnedAsync()
        {
            return session.BeginClose(close, CloseCore);
        }
        private async Task CloseCore()
        {
            await session.DrainForAsync(this).ConfigureAwait(false);
            var failed = false;
            foreach (var command in commands.AsEnumerable().Reverse()) try { await command.CloseOwnedAsync().ConfigureAwait(false); } catch { failed = true; }
            foreach (var transaction in transactions.AsEnumerable().Reverse()) try { await transaction.CloseOwnedAsync().ConfigureAwait(false); } catch { failed = true; }
            if (raw is not null) try { originalDispose = HostOwnedSqliteProvider.CallProvider(() => raw.DisposeAsync().AsTask()); await originalDispose.ConfigureAwait(false); raw = null; originalDispose = null; } catch { failed = true; }
            Events.Dispose();
            if (failed) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
            commands.Clear(); transactions.Clear();
        }
        protected override void Dispose(bool disposing) { if (disposing) CloseOwnedAsync().GetAwaiter().GetResult(); }
        public override ValueTask DisposeAsync() => new(CloseOwnedAsync());
    }

    private sealed class Transaction(OwnedDatabaseSession session, Connection connection, DbTransaction original) : DbTransaction
    {
        private DbTransaction? raw = original;
        private readonly Closure close = new();
        private Task? originalDispose;
        internal Connection Owner => connection;
        internal DbTransaction Live => session.Call(() => !close.Started && raw is not null ? raw : throw Failure(OwnedDatabaseFailureV1.StaleSession));
        public override IsolationLevel IsolationLevel => session.Call(() => Live.IsolationLevel);
        protected override DbConnection DbConnection { get { session.RequireLive(); return connection; } }
        public override void Commit() => session.Call(() => Live.Commit());
        public override void Rollback() => session.Call(() => Live.Rollback());
        public override bool SupportsSavepoints => false;
        public override void Save(string name) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override void Rollback(string name) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override void Release(string name) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override Task SaveAsync(string name, CancellationToken token = default) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override Task RollbackAsync(string name, CancellationToken token = default) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override Task ReleaseAsync(string name, CancellationToken token = default) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override Task CommitAsync(CancellationToken token = default) => session.TrackVoid(this, linked => Live.CommitAsync(linked), token);
        public override Task RollbackAsync(CancellationToken token = default) => session.TrackVoid(this, linked => Live.RollbackAsync(linked), token);
        internal Task CloseOwnedAsync() { return session.BeginClose(close, CloseCore); }
        private async Task CloseCore()
        {
            await session.DrainForAsync(this).ConfigureAwait(false);
            if (raw is null) return;
            try { originalDispose = HostOwnedSqliteProvider.CallProvider(() => raw.DisposeAsync().AsTask()); await originalDispose.ConfigureAwait(false); raw = null; originalDispose = null; }
            catch { throw Failure(OwnedDatabaseFailureV1.CleanupUnverified); }
        }
        protected override void Dispose(bool disposing) { if (disposing) CloseOwnedAsync().GetAwaiter().GetResult(); }
        public override ValueTask DisposeAsync() => new(CloseOwnedAsync());
    }

    private sealed class Command : DbCommand
    {
        private readonly OwnedDatabaseSession session;
        private readonly Connection connection;
        private DbCommand? raw;
        private readonly Parameters parameters;
        private const int MaximumReaders = 4096;
        private sealed class ReaderReservation
        {
            internal DbDataReader? Original;
            internal Reader? Facade;
            internal Task? OriginalDispose;
        }
        private readonly List<ReaderReservation> readers = [];
        private readonly List<Exception> cleanupErrors = [];
        private readonly List<Parameter> createdParameters = [];
        private Transaction? transaction;
        private readonly Closure close = new();
        private Task? originalDispose;
        internal Command(OwnedDatabaseSession session, Connection connection, DbCommand raw)
        { this.session = session; this.connection = connection; this.raw = raw; parameters = new(this, session, raw.Parameters); }
        private DbCommand Live => session.Call(() => !close.Started && raw is not null ? raw : throw Failure(OwnedDatabaseFailureV1.StaleSession));
        internal void RequireOpen() { if (close.Started || raw is null) throw Failure(OwnedDatabaseFailureV1.StaleSession); }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get => session.Call(() => Live.CommandText); set => session.Call(() =>
        { if (value is null || StrictUtf8.GetByteCount(value) > 1024 * 1024) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); Live.CommandText = value; }); }
        public override int CommandTimeout { get => session.Call(() => Live.CommandTimeout); set => session.Call(() =>
        { if (value is < 0 or > 3600) throw Failure(OwnedDatabaseFailureV1.InvalidInput); Live.CommandTimeout = value; }); }
        public override CommandType CommandType { get => CommandType.Text; set { if (value != CommandType.Text) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); session.RequireLive(); } }
        public override bool DesignTimeVisible { get => false; set { if (value) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); } }
        public override UpdateRowSource UpdatedRowSource { get => UpdateRowSource.None; set { if (value != UpdateRowSource.None) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); } }
        public override ISite? Site { get => null; set { if (value is not null) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); } }
        protected override DbConnection? DbConnection { get => connection; set { session.RequireLive(); if (!ReferenceEquals(value, connection)) throw Failure(OwnedDatabaseFailureV1.InvalidInput); } }
        protected override DbTransaction? DbTransaction
        {
            get => transaction;
            set => session.Call(() =>
            {
                if (value is null) { Live.Transaction = null; transaction = null; return; }
                if (value is not Transaction owned || !ReferenceEquals(owned.Owner, connection)) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
                Live.Transaction = owned.Live; transaction = owned;
            });
        }
        protected override DbParameterCollection DbParameterCollection => parameters;
        public override void Cancel() => session.Call(() => Live.Cancel());
        public override void Prepare() => session.Call(() => Live.Prepare());
        public override Task PrepareAsync(CancellationToken token = default) => session.TrackVoid(this, linked => Live.PrepareAsync(linked), token);
        public override int ExecuteNonQuery() => session.Call(() => Live.ExecuteNonQuery());
        public override object? ExecuteScalar() => session.Call(() => CopyValue(Live.ExecuteScalar()));
        public override Task<int> ExecuteNonQueryAsync(CancellationToken token) => session.Track(this, linked => Live.ExecuteNonQueryAsync(linked), token);
        public override Task<object?> ExecuteScalarAsync(CancellationToken token) => session.Track(this, linked => Live.ExecuteScalarAsync(linked), token, value => CopyValue(value));
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => session.Call(() =>
        {
            var reservation = ReserveReader();
            return (DbDataReader)Wrap(reservation, Live.ExecuteReader(Behavior(behavior)));
        });
        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken token)
        {
            var reservation = ReserveReader(); // Includes pending requests BEFORE provider entry.
            return session.Track(this, linked => Live.ExecuteReaderAsync(Behavior(behavior), linked), token,
                value => (DbDataReader)Wrap(reservation, value));
        }
        private static CommandBehavior Behavior(CommandBehavior value)
        {
            if (value != CommandBehavior.Default && value != CommandBehavior.SingleRow && value != CommandBehavior.SingleResult)
                throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
            return value;
        }
        private ReaderReservation ReserveReader() => session.Call(() =>
        {
            RequireOpen();
            if (readers.Count >= MaximumReaders) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            var reservation = new ReaderReservation(); readers.Add(reservation); return reservation;
        });
        private Reader Wrap(ReaderReservation reservation, DbDataReader reader)
        {
            reservation.Original = reader ?? throw Failure(); // Retain before facade construction.
            var owned = new Reader(session, reader); reservation.Facade = owned; return owned;
        }
        protected override DbParameter CreateDbParameter() => session.Call(() =>
        {
            if (createdParameters.Count >= 4096) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            var result = new Parameter(this, session, Live.CreateParameter()); createdParameters.Add(result); return result;
        });
        internal Task CloseOwnedAsync() { return session.BeginClose(close, CloseCore); }
        private async Task CloseCore()
        {
            await session.DrainForAsync(this).ConfigureAwait(false);
            foreach (var reader in readers.AsEnumerable().Reverse())
            {
                try
                {
                    if (reader.Facade is { } facade) await facade.CloseOwnedAsync().ConfigureAwait(false);
                    else if (reader.Original is { } original)
                    {
                        reader.OriginalDispose = HostOwnedSqliteProvider.CallProvider(() => original.DisposeAsync().AsTask());
                        await reader.OriginalDispose.ConfigureAwait(false);
                    }
                    reader.Original = null; reader.OriginalDispose = null;
                }
                catch (Exception error) { cleanupErrors.Add(error); }
            }
            foreach (var parameter in createdParameters)
                try { parameter.Detach(); } catch (Exception error) { cleanupErrors.Add(error); }
            try { parameters.Detach(); } catch (Exception error) { cleanupErrors.Add(error); }
            // A failed collection detach must not skip the independent command disposal.
            if (raw is not null)
                try { originalDispose = HostOwnedSqliteProvider.CallProvider(() => raw.DisposeAsync().AsTask()); await originalDispose.ConfigureAwait(false); raw = null; originalDispose = null; }
                catch (Exception error) { cleanupErrors.Add(error); }
            try { Events.Dispose(); } catch (Exception error) { cleanupErrors.Add(error); }
            if (cleanupErrors.Count != 0) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
            readers.Clear(); createdParameters.Clear(); transaction = null;
        }
        protected override void Dispose(bool disposing) { if (disposing) CloseOwnedAsync().GetAwaiter().GetResult(); }
        public override ValueTask DisposeAsync() => new(CloseOwnedAsync());
    }

    private sealed class Parameter(Command owner, OwnedDatabaseSession session, DbParameter original) : DbParameter
    {
        private DbParameter? raw = original;
        internal Command Owner => owner;
        internal DbParameter Live => session.Call(() => { owner.RequireOpen(); return raw ?? throw Failure(OwnedDatabaseFailureV1.StaleSession); });
        internal void Detach() { if (raw is not null) { HostOwnedSqliteProvider.CallProvider(() => raw.Value = DBNull.Value); raw = null; } }
        public override DbType DbType { get => session.Call(() => Live.DbType); set => session.Call(() =>
        { if (!Enum.IsDefined(value) || value == DbType.Object) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); Live.DbType = value; }); }
        public override ParameterDirection Direction { get => ParameterDirection.Input; set { session.RequireLive(); if (value != ParameterDirection.Input) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); } }
        public override bool IsNullable { get => session.Call(() => Live.IsNullable); set => session.Call(() => Live.IsNullable = value); }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ParameterName { get => session.Call(() => Live.ParameterName); set => session.Call(() =>
        { if (value is null || StrictUtf8.GetByteCount(value) > 128) throw Failure(OwnedDatabaseFailureV1.InvalidInput); Live.ParameterName = value; }); }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string SourceColumn { get => ""; set { session.RequireLive(); if (!string.IsNullOrEmpty(value)) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); } }
        public override bool SourceColumnNullMapping { get => false; set { session.RequireLive(); if (value) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); } }
        public override DataRowVersion SourceVersion { get => DataRowVersion.Current; set { session.RequireLive(); if (value != DataRowVersion.Current) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); } }
        public override object? Value { get => session.Call(() => CopyValue(Live.Value)); set => session.Call(() => Live.Value = CopyValue(value)); }
        public override int Size { get => session.Call(() => Live.Size); set => session.Call(() =>
        { if (value is < 0 or > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); Live.Size = value; }); }
        public override byte Precision { get => session.Call(() => Live.Precision); set => session.Call(() => Live.Precision = value); }
        public override byte Scale { get => session.Call(() => Live.Scale); set => session.Call(() => Live.Scale = value); }
        public override void ResetDbType() => session.Call(() => Live.ResetDbType());
    }

    private sealed class Parameters(Command owner, OwnedDatabaseSession session, DbParameterCollection original) : DbParameterCollection
    {
        private DbParameterCollection? raw = original;
        private readonly List<Parameter> values = [];
        private readonly List<Exception> cleanupErrors = [];
        private DbParameterCollection Live => session.Call(() =>
        { owner.RequireOpen(); return raw ?? throw Failure(OwnedDatabaseFailureV1.StaleSession); });
        public override int Count { get { session.RequireLive(); owner.RequireOpen(); return values.Count; } }
        public override object SyncRoot => this;
        private Parameter Require(object value)
        { if (value is not Parameter item || !ReferenceEquals(item.Owner, owner)) throw Failure(OwnedDatabaseFailureV1.InvalidInput); session.RequireLive(); owner.RequireOpen(); return item; }
        public override int Add(object value) => session.Call(() =>
        { var item = Require(value); if (values.Count >= 1024 || values.Contains(item)) throw Failure(OwnedDatabaseFailureV1.InvalidInput); var index = Live.Add(item.Live); values.Add(item); return index; });
        public override void AddRange(Array array) => session.Call(() =>
        {
            if (array is null || array.Length > 1024 || values.Count + array.Length > 1024) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            var additions = array.Cast<object>().Select(Require).ToArray();
            if (additions.Distinct().Count() != additions.Length || additions.Any(values.Contains)) throw Failure(OwnedDatabaseFailureV1.InvalidInput);
            foreach (var item in additions) Add(item);
        });
        public override void Clear() => session.Call(() => { Live.Clear(); values.Clear(); });
        public override bool Contains(object value) { session.RequireLive(); owner.RequireOpen(); return value is Parameter item && values.Contains(item); }
        public override bool Contains(string value) => IndexOf(value) >= 0;
        public override void CopyTo(Array array, int index) => session.Call(() => { owner.RequireOpen(); ((ICollection)values.ToArray()).CopyTo(array, index); });
        public override IEnumerator GetEnumerator() { session.RequireLive(); owner.RequireOpen(); return values.ToArray().GetEnumerator(); }
        public override int IndexOf(object value) { session.RequireLive(); owner.RequireOpen(); return value is Parameter item ? values.IndexOf(item) : -1; }
        public override int IndexOf(string name) { session.RequireLive(); owner.RequireOpen(); return values.FindIndex(value => value.ParameterName == name); }
        public override void Insert(int index, object value) => session.Call(() =>
        { var item = Require(value); if (values.Contains(item) || values.Count >= 1024) throw Failure(OwnedDatabaseFailureV1.InvalidInput); Live.Insert(index, item.Live); values.Insert(index, item); });
        public override void Remove(object value) { var index = IndexOf(value); if (index < 0) throw Failure(OwnedDatabaseFailureV1.InvalidInput); RemoveAt(index); }
        public override void RemoveAt(int index) => session.Call(() => { Live.RemoveAt(index); values.RemoveAt(index); });
        public override void RemoveAt(string name) => RemoveAt(IndexOf(name));
        protected override DbParameter GetParameter(int index) => session.Call(() => { owner.RequireOpen(); return (DbParameter)values[index]; });
        protected override DbParameter GetParameter(string name) => GetParameter(IndexOf(name));
        protected override void SetParameter(int index, DbParameter value) => session.Call(() =>
        { var item = Require(value); if (values.Contains(item) && !ReferenceEquals(values[index], item)) throw Failure(OwnedDatabaseFailureV1.InvalidInput); Live[index] = item.Live; values[index] = item; });
        protected override void SetParameter(string name, DbParameter value) => SetParameter(IndexOf(name), value);
        internal void Detach()
        {
            if (raw is not null)
                try { HostOwnedSqliteProvider.CallProvider(() => raw.Clear()); }
                catch (Exception error) { cleanupErrors.Add(error); }
            // Command owns every created parameter (including removed ones) and
            // attempts their reset once. Do not retry a failed reset here.
            if (cleanupErrors.Count != 0) throw Failure(OwnedDatabaseFailureV1.CleanupUnverified);
            values.Clear(); raw = null;
        }
    }

    private sealed class Reader(OwnedDatabaseSession session, DbDataReader original) : DbDataReader
    {
        private DbDataReader? raw = original;
        private readonly Closure close = new();
        private Task? originalDispose;
        private DbDataReader Live => session.Call(() => !close.Started && raw is not null ? raw : throw Failure(OwnedDatabaseFailureV1.StaleSession));
        public override int Depth => session.Call(() => Live.Depth);
        public override int FieldCount => session.Call(() => Live.FieldCount);
        public override bool HasRows => session.Call(() => Live.HasRows);
        public override bool IsClosed => raw is null;
        public override int RecordsAffected => session.Call(() => Live.RecordsAffected);
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));
        public override bool Read() => session.Call(() => Live.Read());
        public override bool NextResult() => session.Call(() => Live.NextResult());
        public override Task<bool> ReadAsync(CancellationToken token) => session.Track(this, linked => Live.ReadAsync(linked), token);
        public override Task<bool> NextResultAsync(CancellationToken token) => session.Track(this, linked => Live.NextResultAsync(linked), token);
        public override object GetValue(int ordinal) => session.Call(() => CopyValue(Live.GetValue(ordinal)));
        public override int GetValues(object[] values) => session.Call(() =>
        {
            if (values is null || values.Length > 1024) throw Failure(OwnedDatabaseFailureV1.LimitExceeded);
            var count = Math.Min(values.Length, FieldCount);
            for (var i = 0; i < count; i++) values[i] = GetValue(i);
            return count;
        });
        public override object GetProviderSpecificValue(int ordinal) => GetValue(ordinal);
        public override int GetProviderSpecificValues(object[] values) => GetValues(values);
        public override Type GetFieldType(int ordinal) => session.Call(() => { var type = Live.GetFieldType(ordinal); if (!Primitive(type)) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); return type; });
        public override Type GetProviderSpecificFieldType(int ordinal) => GetFieldType(ordinal);
        public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
        public override string GetName(int ordinal) => session.Call(() => { var name = Live.GetName(ordinal); if (StrictUtf8.GetByteCount(name) > 1024) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); return name; });
        public override int GetOrdinal(string name) => session.Call(() =>
        { if (name is null || StrictUtf8.GetByteCount(name) > 1024) throw Failure(OwnedDatabaseFailureV1.InvalidInput); return Live.GetOrdinal(name); });
        public override bool IsDBNull(int ordinal) => session.Call(() => Live.IsDBNull(ordinal));
        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken token) => session.Track(this, linked => Live.IsDBNullAsync(ordinal, linked), token);
        public override T GetFieldValue<T>(int ordinal) => session.Call(() =>
        { if (!Primitive(typeof(T))) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); return (T)CopyValue(Live.GetFieldValue<T>(ordinal)); });
        public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken token)
        { if (!Primitive(typeof(T))) throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface); return session.Track(this, linked => Live.GetFieldValueAsync<T>(ordinal, linked), token, value => (T)CopyValue(value)); }
        public override bool GetBoolean(int ordinal) => session.Call(() => Live.GetBoolean(ordinal));
        public override byte GetByte(int ordinal) => session.Call(() => Live.GetByte(ordinal));
        public override char GetChar(int ordinal) => session.Call(() => Live.GetChar(ordinal));
        public override DateTime GetDateTime(int ordinal) => session.Call(() => Live.GetDateTime(ordinal));
        public override decimal GetDecimal(int ordinal) => session.Call(() => Live.GetDecimal(ordinal));
        public override double GetDouble(int ordinal) => session.Call(() => (double)CopyValue(Live.GetDouble(ordinal)));
        public override float GetFloat(int ordinal) => session.Call(() => (float)CopyValue(Live.GetFloat(ordinal)));
        public override Guid GetGuid(int ordinal) => session.Call(() => Live.GetGuid(ordinal));
        public override short GetInt16(int ordinal) => session.Call(() => Live.GetInt16(ordinal));
        public override int GetInt32(int ordinal) => session.Call(() => Live.GetInt32(ordinal));
        public override long GetInt64(int ordinal) => session.Call(() => Live.GetInt64(ordinal));
        public override string GetString(int ordinal) => session.Call(() => (string)CopyValue(Live.GetString(ordinal)));
        public override long GetBytes(int ordinal, long offset, byte[]? buffer, int bufferOffset, int length) => session.Call(() =>
        { if (offset < 0 || length < 0 || length > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); var result = Live.GetBytes(ordinal, offset, buffer, bufferOffset, length); if (result > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); return result; });
        public override long GetChars(int ordinal, long offset, char[]? buffer, int bufferOffset, int length) => session.Call(() =>
        { if (offset < 0 || length < 0 || length > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); var result = Live.GetChars(ordinal, offset, buffer, bufferOffset, length); if (result > ServiceOwnedDatabaseContractV1.MaximumResultUtf8Bytes) throw Failure(OwnedDatabaseFailureV1.LimitExceeded); return result; });
        public override IEnumerator GetEnumerator() => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override DataTable? GetSchemaTable() => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override Stream GetStream(int ordinal) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        public override TextReader GetTextReader(int ordinal) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        protected override DbDataReader GetDbDataReader(int ordinal) => throw Failure(OwnedDatabaseFailureV1.UnsupportedSurface);
        internal Task CloseOwnedAsync() { return session.BeginClose(close, CloseCore); }
        private async Task CloseCore()
        { await session.DrainForAsync(this).ConfigureAwait(false); if (raw is null) return; try { originalDispose = HostOwnedSqliteProvider.CallProvider(() => raw.DisposeAsync().AsTask()); await originalDispose.ConfigureAwait(false); raw = null; originalDispose = null; } catch { throw Failure(OwnedDatabaseFailureV1.CleanupUnverified); } }
        public override void Close() => CloseOwnedAsync().GetAwaiter().GetResult();
        public override Task CloseAsync() => CloseOwnedAsync();
        protected override void Dispose(bool disposing) { if (disposing) CloseOwnedAsync().GetAwaiter().GetResult(); }
        public override ValueTask DisposeAsync() => new(CloseOwnedAsync());
    }
}
