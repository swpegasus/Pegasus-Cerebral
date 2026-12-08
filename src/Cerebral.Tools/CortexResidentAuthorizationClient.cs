using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Core;
using Protocol = Cerebral.Tools.CortexResidentApplicationProtocol;

namespace Cerebral.Tools;

/// <summary>Private owner boundary. Fixture transports are internal and cannot be selected by model JSON.
/// Only a successful connect on a retained authenticated peer establishes a usable session.</summary>
internal sealed class CortexResidentAuthorizationClient : IAsyncDisposable
{
    private readonly InstalledUserWorkerBinding binding;
    private readonly ICortexResidentCredentialStore store;
    private readonly Func<CancellationToken, Task<ICortexResidentServerLease>> connect;
    private readonly Func<ICortexResidentServerLease, string[], CancellationToken, Task<int>> control;
    private readonly SemaphoreSlim gate = new(1);
    private ICortexResidentServerLease? session;
    private Protocol.Result? connected;
    private bool remembered, disposed;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private const int OperationMaximumBytes = 4 * 1024 * 1024;

    internal CortexResidentAuthorizationClient(InstalledUserWorkerBinding binding, ICortexResidentCredentialStore store,
        Func<CancellationToken, Task<ICortexResidentServerLease>> connect,
        Func<ICortexResidentServerLease, string[], CancellationToken, Task<int>>? control = null)
    {
        binding.Validate(); this.binding = binding; this.store = store; this.connect = connect;
        this.control = control ?? RunFixedControlAsync;
    }

    internal FullAccessSnapshot Snapshot()
    {
        var result = connected;
        var full = session is not null && result is { Ok: true, State: "active", OrdinaryAccess: true, FullControl: true };
        return new(full, remembered, result?.ScopeId, result?.GrantRevision, null,
            full ? "Cerebral Full Access is connected through the private resident Cortex pipe."
                : remembered ? "Resident Cortex authorization is remembered. Inspect or approve its current grant before Full Access is available."
                : "Resident Cortex Full Access is off.");
    }

    internal Task<FullAccessSnapshot> EnableAsync(CancellationToken token) => ChangeFullControlAsync(true, token);
    internal Task<FullAccessSnapshot> DisableAsync(CancellationToken token) => ChangeFullControlAsync(false, token);

    private async Task<FullAccessSnapshot> ChangeFullControlAsync(bool enable, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await RetireAsync().ConfigureAwait(false);
            ICortexResidentServerLease? peer = await connect(token).ConfigureAwait(false);
            try
            {
                peer.RequireCurrent();
                var custody = store.Read();
                if (custody is null)
                {
                    if (!enable) return Snapshot();
                    var secret = RandomNumberGenerator.GetBytes(32);
                    try { custody = new(binding, Guid.NewGuid().ToString("N"), Protocol.EncodeCredential(secret)); }
                    finally { CryptographicOperations.ZeroMemory(secret); }
                    // Durable custody precedes enrollment; failure never publishes a digest.
                    store.Write(custody, expected: null);
                }
                CortexResidentCredentialStore.Validate(custody, binding); remembered = true;
                Protocol.Result status;
                if (enable && !custody.EnrollmentAttempted)
                {
                    var beforeEnrollment = custody;
                    custody = custody with { EnrollmentAttempted = true };
                    store.Write(custody, beforeEnrollment);
                    var enroll = Request("enroll", custody, Protocol.CredentialSha256(custody.Credential));
                    status = await HandshakeAsync(peer, enroll, token).ConfigureAwait(false);
                }
                else status = await HandshakeAsync(peer, Request("status", custody), token).ConfigureAwait(false);

                if (!status.Ok) throw Denied();
                if (status.State == "absent" && custody.EnrollmentAttempted) throw Unknown();
                if (!enable && status.State is "absent" or "pending" or "revoked") return Snapshot();
                if (enable && status.State == "active" && status.FullControl == true ||
                    !enable && status.State == "active" && status.FullControl == false)
                {
                    await peer.DisposeAsync().ConfigureAwait(false); peer = null;
                    await ConnectSavedAsync(custody, token).ConfigureAwait(false);
                    return Snapshot();
                }
                if (enable && status.State is not ("pending" or "active") ||
                    !enable && status.State != "active") throw Denied();
                if (enable && status.State == "active" && status.FullControl == false && status.Approval is null &&
                    (custody.Approval is null || custody.Approval.ExpectedRevision != status.GrantRevision))
                {
                    var currentRevision = status.GrantRevision ?? throw Denied();
                    // Active status intentionally has no upgrade reference. Admit one new
                    // public enrollment per observed grant revision, never replaying an
                    // attempted upgrade whose response/reference was lost.
                    if (custody.EnrollmentRevision == currentRevision) throw Unknown();
                    await peer.DisposeAsync().ConfigureAwait(false); peer = null;
                    peer = await connect(token).ConfigureAwait(false); peer.RequireCurrent();
                    var beforeUpgrade = custody;
                    custody = custody with { EnrollmentRevision = currentRevision, Approval = null };
                    store.Write(custody, beforeUpgrade);
                    status = await HandshakeAsync(peer, Request("enroll", custody,
                        Protocol.CredentialSha256(custody.Credential)), token).ConfigureAwait(false);
                    if (!status.Ok || status.State != "active" || status.GrantRevision != currentRevision) throw Denied();
                }
                var approval = status.Approval ?? custody.Approval;
                if (enable && status.Approval is { } observedApproval && custody.Approval != observedApproval)
                {
                    var beforeReference = custody;
                    custody = custody with { Approval = observedApproval, EnrollmentRevision = observedApproval.ExpectedRevision };
                    store.Write(custody, beforeReference);
                }
                var action = enable ? "approve" : "revoke-full";
                var revision = enable ? approval?.ExpectedRevision : status.GrantRevision;
                if (revision is null) throw Denied();
                if (custody.ControlPending && custody.ControlRevision == revision.Value && custody.ControlAction == action) throw Unknown();
                var arguments = ControlArguments(action, custody.ScopeId,
                    enable ? approval?.RequestSha256 : null, revision.Value);
                var attemptedControl = custody with { ControlRevision = revision.Value, ControlAction = action, ControlPending = true };
                store.Write(attemptedControl, custody);
                // The helper runner consumes this identity lease, including on cancellation.
                var transferred = peer; peer = null;
                int exit;
                try { exit = await control(transferred, arguments, token).ConfigureAwait(false); }
                catch (CortexResidentControlNotStartedException)
                {
                    store.Write(attemptedControl with { ControlPending = false }, attemptedControl);
                    throw new UnauthorizedAccessException("The resident approval helper was cancelled before it started. Existing scope and grant were preserved.");
                }
                if (exit != 0) throw Unknown();
                await ConnectSavedAsync(custody, token).ConfigureAwait(false);
                if (connected?.FullControl != enable || connected.GrantRevision != revision.Value + 1 ||
                    status.CredentialGeneration is { } previous && connected.CredentialGeneration != previous)
                { await RetireAsync().ConfigureAwait(false); throw Unknown(); }
                store.Write(attemptedControl with { ControlPending = false }, attemptedControl);
                return Snapshot();
            }
            finally { if (peer is not null) await peer.DisposeAsync().ConfigureAwait(false); }
        }
        catch { await RetireAsync().ConfigureAwait(false); throw; }
        finally { gate.Release(); }
    }

    internal async Task EnsureReadyAsync(CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session is not null) { session.RequireCurrent(); return; }
            // Authenticate a peer before custody access, even for a missing credential.
            ICortexResidentServerLease? peer = await connect(token).ConfigureAwait(false);
            try
            {
                peer.RequireCurrent();
                var custody = store.Read() ?? throw Denied();
                remembered = true;
                await EstablishAsync(peer, custody, token).ConfigureAwait(false); peer = null;
            }
            finally { if (peer is not null) await peer.DisposeAsync().ConfigureAwait(false); }
        }
        catch { await RetireAsync().ConfigureAwait(false); throw; }
        finally { gate.Release(); }
    }

    private async Task ConnectSavedAsync(CortexResidentCredential custody, CancellationToken token)
    {
        ICortexResidentServerLease? peer = await connect(token).ConfigureAwait(false);
        try { await EstablishAsync(peer, custody, token).ConfigureAwait(false); peer = null; }
        finally { if (peer is not null) await peer.DisposeAsync().ConfigureAwait(false); }
    }

    private async Task EstablishAsync(ICortexResidentServerLease peer, CortexResidentCredential custody, CancellationToken token)
    {
        CortexResidentCredentialStore.Validate(custody, binding);
        var result = await HandshakeAsync(peer, Request("connect", custody), token).ConfigureAwait(false);
        if (!result.Ok || result.State != "active" || result.OrdinaryAccess != true) throw Denied();
        peer.RequireCurrent();
        connected = result; session = peer;
    }

    private Protocol.Request Request(string action, CortexResidentCredential custody, string? digest = null) =>
        new(2, Protocol.ApplicationId, Protocol.Mode, action, binding.BindingId, custody.ScopeId,
            digest, action == "connect" ? custody.Credential : null);

    private static async Task<Protocol.Result> HandshakeAsync(ICortexResidentServerLease peer, Protocol.Request request,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var stream = peer.Stream;
        using var close = deadline.Token.Register(stream.Dispose);
        // Includes kernel process generation, owner/session, protected registration and held images.
        peer.RequireCurrent();
        await Protocol.WriteHandshakeRequestAsync(peer.Stream, request, deadline.Token).ConfigureAwait(false);
        var reply = await Protocol.ReadHandshakeResultAsync(peer.Stream, request, deadline.Token).ConfigureAwait(false);
        peer.RequireCurrent();
        return reply;
    }

    internal async Task<JsonElement> ExecuteUnifiedAsync(JsonElement arguments, string? cwd, CancellationToken token,
        Action? beforeDispatch = null)
    {
        // Finish syntax/authority admission before acquiring a session or beginning dispatch.
        var request = UnifiedPaoRequest.From(arguments, cwd);
        await EnsureReadyAsync(token).ConfigureAwait(false);
        await gate.WaitAsync(token).ConfigureAwait(false);
        var dispatched = false;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session is null || connected is not { OrdinaryAccess: true }) throw Denied();
            if (arguments.TryGetProperty("system", out var system) && system.ValueKind == JsonValueKind.True &&
                connected.FullControl != true) throw Denied();
            var payload = JsonSerializer.SerializeToUtf8Bytes(request, Json);
            try
            {
                if (payload.Length is < 1 or > OperationMaximumBytes) throw new ArgumentException("PAO operation frame exceeds its bound.");
                var header = new byte[8];
                BinaryPrimitives.WriteUInt16LittleEndian(header, 1);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), payload.Length);
                var stream = session.Stream;
                using var close = token.Register(stream.Dispose);
                token.ThrowIfCancellationRequested();
                session.RequireCurrent(); beforeDispatch?.Invoke(); session.RequireCurrent();
                dispatched = true;
                await session.Stream.WriteAsync(header, token).ConfigureAwait(false);
                await session.Stream.WriteAsync(payload, token).ConfigureAwait(false);
                await session.Stream.FlushAsync(token).ConfigureAwait(false);
                var reply = await ReadOperationAsync(session.Stream, token).ConfigureAwait(false);
                session.RequireCurrent();
                return reply;
            }
            finally { CryptographicOperations.ZeroMemory(payload); }
        }
        catch
        {
            await RetireAsync().ConfigureAwait(false);
            if (dispatched) throw Unknown();
            throw;
        }
        finally { gate.Release(); }
    }

    private static async Task<JsonElement> ReadOperationAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[8]; await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (BinaryPrimitives.ReadUInt16LittleEndian(header) != 1 || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2)) != 0 ||
            length is < 1 or > OperationMaximumBytes) throw new InvalidDataException("Resident PAO operation frame is invalid.");
        var payload = new byte[length];
        try
        {
            await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload, new() { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Resident PAO receipt is invalid.");
            return document.RootElement.Clone();
        }
        catch (JsonException) { throw new InvalidDataException("Resident PAO receipt is invalid."); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    internal static string[] ControlArguments(string action, string scope, string? hash, long revision)
    {
        if (!Protocol.IsId(scope) || revision < 0 || revision == long.MaxValue ||
            action == "approve" && !Protocol.IsHash(hash) ||
            action is "revoke-full" or "revoke-all" && (hash is not null || revision < 1) ||
            action is not ("approve" or "revoke-full" or "revoke-all")) throw new ArgumentException("Resident approval selector is invalid.");
        return ["--resident-application-control", action, scope, hash ?? "-", revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            action == "approve" ? "full" : action == "revoke-full" ? "ordinary" : "disabled"];
    }

    private static readonly ConcurrentDictionary<Process, Task> OutstandingHelpers = new();
    private static async Task<int> RunFixedControlAsync(ICortexResidentServerLease peer, string[] arguments, CancellationToken token)
    {
        Task<int>? observing = null;
        try
        {
            token.ThrowIfCancellationRequested(); peer.RequireCurrent();
            var start = new ProcessStartInfo(peer.ApprovedHostExecutable)
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            var process = Process.Start(start) ?? throw Unknown();
            // A cancelled caller does not kill/retry the elevated helper or release pinned code.
            observing = ObserveAsync(process, peer);
            OutstandingHelpers[process] = observing;
            _ = observing.ContinueWith(_ => OutstandingHelpers.TryRemove(process, out var ignored),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return await observing.WaitAsync(token).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception error) when (observing is null && error.NativeErrorCode == 1223)
        { throw new CortexResidentControlNotStartedException(); }
        catch (OperationCanceledException) when (observing is null) { throw new CortexResidentControlNotStartedException(); }
        catch (OperationCanceledException) when (observing is not null) { throw Unknown(); }
        finally { if (observing is null) await peer.DisposeAsync().ConfigureAwait(false); }
        static async Task<int> ObserveAsync(Process process, ICortexResidentServerLease lease)
        {
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); return process.ExitCode; }
            finally { process.Dispose(); await lease.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private async Task RetireAsync()
    {
        var old = session; session = null; connected = null;
        if (old is not null) await old.DisposeAsync().ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (!disposed) { disposed = true; await RetireAsync().ConfigureAwait(false); } }
        finally { gate.Release(); }
    }
    internal sealed class CortexResidentControlNotStartedException : Exception;
    private static UnauthorizedAccessException Denied() => new("Resident Cortex authorization is not active for this exact binding and scope.");
    private static IOException Unknown() => new("Resident Cortex outcome is unconfirmed. Inspect the existing scope and grant; no request was replayed or credential rotated.");
}
