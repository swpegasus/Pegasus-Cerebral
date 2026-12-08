using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Cerebral.Core;
using Cerebral.Tools;
using Protocol = Cerebral.Tools.CortexResidentApplicationProtocol;

/// <summary>Deterministic memory-stream/custody fakes only; no Windows identity, trust, grant or installed runtime proof.</summary>
internal static class CortexResidentAuthorizationTests
{
    private static readonly InstalledUserWorkerBinding Binding = new(1, "11111111111111111111111111111111",
        "S-1-5-21-1-2-3-1001", @"C:\Program Files\Pegasus\Cerebral\Applications\Worker\Cerebral.Worker.exe", @"C:\ProgramData\Pegasus\Cerebral");
    private const string Scope = "22222222222222222222222222222222";
    private const string Generation = "33333333333333333333333333333333";
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        CortexResidentCredential Credential(bool attempted = true) => new(Binding, Scope,
            Protocol.EncodeCredential(new byte[32]), attempted);
        async Task Refuses(Func<Task> action, string label)
        {
            try { await action(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            { check(true, label); return; }
            throw new InvalidOperationException(label);
        }

        var deniedStore = new Store { Value = Credential() };
        await using (var client = new CortexResidentAuthorizationClient(Binding, deniedStore,
            _ => throw new UnauthorizedAccessException("synthetic untrusted peer")))
        {
            await Refuses(() => client.EnsureReadyAsync(default), "untrusted peer refuses before credential custody is read");
            check(deniedStore.Reads == 0 && deniedStore.Writes == 0, "spoof refusal neither reads nor replaces secret custody");
        }

        var failStore = new Store { Value = Credential(false), FailWrite = true };
        var failWire = new Server();
        await using (var client = new CortexResidentAuthorizationClient(Binding, failStore, failWire.Connect))
        {
            await Refuses(() => client.EnableAsync(default), "custody publication failure refuses enrollment");
            check(failWire.Actions.Count == 0, "no public enrollment is sent until durable custody publication succeeds");
        }

        var store = new Store { Value = Credential(false) };
        var server = new Server { DropEnrollment = true };
        await using (var client = new CortexResidentAuthorizationClient(Binding, store, server.Connect))
        {
            await Refuses(() => client.EnableAsync(default), "lost enrollment remains unconfirmed");
            check(store.Value is { EnrollmentAttempted: true } && store.Value.ScopeId == Scope,
                "lost enrollment preserves the original scope and secret");
            server.DropEnrollment = false;
            await Refuses(() => client.EnableAsync(default), "an absent scope after an attempted enrollment does not replay enrollment");
            check(server.Actions.SequenceEqual(new[] { "enroll", "status" }), "recovery observes status once without enrollment replay");
        }

        var pendingStore = new Store { Value = Credential(false) };
        var pendingServer = new Server();
        var helpers = 0;
        async Task<int> Approve(ICortexResidentServerLease lease, string[] arguments, CancellationToken token)
        {
            try
            {
                lease.RequireCurrent(); helpers++;
                check(arguments.SequenceEqual(new[] { "--resident-application-control", "approve", Scope, Hash, "0", "full" }),
                    "approval is the frozen six-field fixed selector with no credential or path");
                check(pendingStore.Value is { ControlRevision: 0, ControlAction: "approve" },
                    "helper attempt is durable before helper dispatch");
                pendingServer.State = "active"; pendingServer.Full = true; pendingServer.Revision = 1;
                return await Task.FromResult(0);
            }
            finally { await lease.DisposeAsync(); }
        }
        await using (var client = new CortexResidentAuthorizationClient(Binding, pendingStore, pendingServer.Connect, Approve))
        {
            check(!client.Snapshot().Active, "a new resident client never projects pending status as Full Access");
            var snapshot = await client.EnableAsync(default);
            check(snapshot.Active && snapshot.Remembered && helpers == 1, "Full Access requires helper readback and successful authenticated connect");
            check(pendingServer.Actions.SequenceEqual(new[] { "enroll", "connect" }), "enrollment does not substitute for the connect handshake");
            var enroll = pendingServer.Requests[0];
            check(enroll.Credential is null && enroll.CredentialSha256 == Protocol.CredentialSha256(pendingStore.Value!.Credential),
                "enrollment carries only the decoded-byte digest and exact selectors");
            pendingServer.DropOperation = true;
            await Refuses(() => client.ExecuteUnifiedAsync(CerebralJson.Element(new { op = "stat", src = @"C:\fixture" }), null, default),
                "lost operation receipt is unconfirmed and retires the session");
            check(pendingServer.OperationWrites == 1 && !client.Snapshot().Active, "lost submitted operation is sent once and never remains active");
        }

        var uncertainStore = new Store { Value = Credential(false) };
        var uncertainServer = new Server();
        var uncertainHelpers = 0;
        async Task<int> Lose(ICortexResidentServerLease lease, string[] arguments, CancellationToken token)
        { uncertainHelpers++; await lease.DisposeAsync(); throw new IOException("synthetic lost helper"); }
        await using (var client = new CortexResidentAuthorizationClient(Binding, uncertainStore, uncertainServer.Connect, Lose))
        {
            await Refuses(() => client.EnableAsync(default), "lost helper result retains its attempt");
            await Refuses(() => client.EnableAsync(default), "unchanged pending helper selector is not replayed");
            check(uncertainHelpers == 1 && uncertainStore.Value!.ScopeId == Scope, "uncertain helper preserves one scope and one dispatch");
        }

        var cancelledStore = new Store { Value = Credential(false) };
        var cancelledServer = new Server();
        var cancelledHelpers = 0;
        await using (var client = new CortexResidentAuthorizationClient(Binding, cancelledStore, cancelledServer.Connect,
            async (lease, arguments, token) =>
            {
                cancelledHelpers++; await lease.DisposeAsync();
                throw new CortexResidentAuthorizationClient.CortexResidentControlNotStartedException();
            }))
        {
            await Refuses(() => client.EnableAsync(default), "proven helper cancellation before process start preserves the scope");
            check(cancelledStore.Value is { ControlPending: false, ControlAction: "approve" },
                "a proven not-started helper is distinguished from an unknown dispatched helper");
            await Refuses(() => client.EnableAsync(default), "an explicit later approval can retry a proven not-started helper");
            check(cancelledHelpers == 2 && cancelledStore.Value!.ScopeId == Scope,
                "known cancelled helpers retain one scope without blocking a later explicit user action");
        }

        var ordinaryStore = new Store { Value = Credential() };
        var ordinaryServer = new Server { State = "active", Revision = 1 };
        await using (var client = new CortexResidentAuthorizationClient(Binding, ordinaryStore, ordinaryServer.Connect,
            async (lease, arguments, token) =>
            {
                try
                {
                    check(arguments.SequenceEqual(new[] { "--resident-application-control", "revoke-full", Scope, "-", "1", "ordinary" }),
                        "Full Access revocation uses its exact existing revision and fixed ordinary selector");
                    ordinaryServer.Full = false; ordinaryServer.Revision = 2; return 0;
                }
                finally { await lease.DisposeAsync(); }
            }))
        {
            await client.EnsureReadyAsync(default);
            check(!client.Snapshot().Active, "ordinary resident access is not projected as Full Access");
            await Refuses(() => client.ExecuteUnifiedAsync(CerebralJson.Element(new { op = "stat", system = true }), null, default),
                "System intent refuses before dispatch without an explicit full-control flag");
            check(ordinaryServer.OperationWrites == 0, "ordinary authorization cannot write a System operation frame");
            ordinaryServer.Full = true;
            await client.EnsureReadyAsync(default);
            var disabled = await client.DisableAsync(default);
            check(!disabled.Active && disabled.Remembered && ordinaryServer.Revision == 2,
                "revoke-full preserves ordinary custody after exact next-revision readback");
        }

        var upgradeStore = new Store { Value = Credential() };
        var upgradeServer = new Server { State = "active", Revision = 4 };
        await using (var client = new CortexResidentAuthorizationClient(Binding, upgradeStore, upgradeServer.Connect,
            async (lease, arguments, token) =>
            {
                try
                {
                    check(arguments[4] == "4" && upgradeStore.Value is { EnrollmentRevision: 4, Approval.ExpectedRevision: 4 },
                        "ordinary-to-full upgrade retains its exact revision-bound public approval reference");
                    upgradeServer.Full = true; upgradeServer.Revision = 5; return 0;
                }
                finally { await lease.DisposeAsync(); }
            }))
        {
            var upgraded = await client.EnableAsync(default);
            check(upgraded.Active && upgradeServer.Actions.SequenceEqual(new[] { "status", "enroll", "connect" }),
                "Full Access can be re-enabled through one explicit upgrade enrollment and authenticated next-revision readback");
        }
        var lostUpgradeStore = new Store { Value = Credential() };
        var lostUpgradeServer = new Server { State = "active", Revision = 4, DropEnrollment = true };
        await using (var client = new CortexResidentAuthorizationClient(Binding, lostUpgradeStore, lostUpgradeServer.Connect))
        {
            await Refuses(() => client.EnableAsync(default), "lost active-scope upgrade reference is unconfirmed");
            lostUpgradeServer.DropEnrollment = false;
            await Refuses(() => client.EnableAsync(default), "lost active upgrade is not replayed at the same observed revision");
            check(lostUpgradeStore.Value!.EnrollmentRevision == 4 &&
                lostUpgradeServer.Actions.SequenceEqual(new[] { "status", "enroll", "status" }),
                "uncertain upgrade retains one scope and one revision-bound enrollment dispatch");
        }

        var staleStore = new Store { Value = Credential() with { Binding = Binding with { DataDirectory = @"C:\OtherData" } } };
        var staleServer = new Server();
        await using (var client = new CortexResidentAuthorizationClient(Binding, staleStore, staleServer.Connect))
        {
            await Refuses(() => client.EnsureReadyAsync(default), "changed protected enrollment tuple refuses saved custody");
            check(staleServer.Actions.Count == 0, "changed custody never exposes a credential frame");
        }
        var changedServer = new Server { State = "active", Revision = 1, RefuseCurrent = true };
        await using (var client = new CortexResidentAuthorizationClient(Binding, new Store { Value = Credential() }, changedServer.Connect))
        {
            await Refuses(() => client.EnsureReadyAsync(default), "changed retained peer refuses immediately before handshake");
            check(changedServer.Actions.Count == 0, "a changed peer receives zero credential bytes");
        }

        var invalidSelectors = new[]
        {
            () => CortexResidentAuthorizationClient.ControlArguments("approve", Scope, Hash, -1),
            () => CortexResidentAuthorizationClient.ControlArguments("rotate", Scope, Hash, 1),
            () => CortexResidentAuthorizationClient.ControlArguments("revoke-full", Scope, null, 0),
            () => CortexResidentAuthorizationClient.ControlArguments("approve", Scope, "secret", 0),
            () => CortexResidentAuthorizationClient.ControlArguments("approve", Scope, Hash, long.MaxValue)
        };
        foreach (var selector in invalidSelectors)
            await Refuses(() => { selector(); return Task.CompletedTask; }, "invalid helper selector refuses before launch");
        check(Credential().ToString() == "ResidentCredential { redacted }", "credential record printing never reveals its secret");

        var malformed = JsonSerializer.SerializeToUtf8Bytes(Credential(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        try
        {
            var decoded = CortexResidentCredentialStore.Decode(malformed, Binding);
            check(decoded.ScopeId == Scope, "bounded custody decoder retains the original scope");
            var duplicate = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(malformed).Replace(
                "\"scopeId\":", "\"scopeId\":\"" + Scope + "\",\"scopeId\":", StringComparison.Ordinal));
            await Refuses(() => { CortexResidentCredentialStore.Decode(duplicate, Binding); return Task.CompletedTask; },
                "duplicate custody fields refuse without replacing the stored scope");
        }
        finally { CryptographicOperations.ZeroMemory(malformed); }
    }

    private sealed class Store : ICortexResidentCredentialStore
    {
        internal CortexResidentCredential? Value;
        internal int Reads, Writes;
        internal bool FailWrite;
        public CortexResidentCredential? Read() { Reads++; return Value; }
        public void Write(CortexResidentCredential value, CortexResidentCredential? expected)
        { if (FailWrite || Value != expected) throw new IOException("synthetic custody publication refusal"); Writes++; Value = value; }
    }
    private sealed class Server
    {
        internal string State = "absent";
        internal bool Full, DropEnrollment, DropOperation, RefuseCurrent;
        internal long Revision;
        internal int OperationWrites;
        internal List<string> Actions = [];
        internal List<Protocol.Request> Requests = [];
        internal Task<ICortexResidentServerLease> Connect(CancellationToken token) =>
            Task.FromResult<ICortexResidentServerLease>(new CortexResidentServerLease(new Wire(this), @"C:\fixture\Host.exe",
                () => { if (RefuseCurrent) throw new UnauthorizedAccessException("synthetic changed peer"); }, []));
        internal byte[] Reply(byte[] written)
        {
            var payload = written.AsMemory(8);
            using var parsed = JsonDocument.Parse(payload);
            if (!parsed.RootElement.TryGetProperty("action", out _))
            {
                OperationWrites++;
                return DropOperation ? [] : Frame(JsonSerializer.SerializeToUtf8Bytes(new { ok = true }));
            }
            var request = Protocol.ParseRequest(payload); Actions.Add(request.Action); Requests.Add(request);
            if (request.Action == "enroll")
            {
                if (DropEnrollment) return [];
                if (State != "active") State = "pending";
            }
            var approval = State == "pending" || request.Action == "enroll" && State == "active"
                ? new Protocol.ApprovalReference(request.ScopeId!, Hash, State == "active" ? Revision : 0) : null;
            var hasGrant = State is "active" or "revoked";
            var result = new Protocol.Result(2, true, State, ApplicationId: Protocol.ApplicationId, Mode: Protocol.Mode,
                BindingId: request.BindingId, ScopeId: request.ScopeId, CredentialGeneration: hasGrant ? Generation : null,
                GrantRevision: hasGrant ? Revision : null, OrdinaryAccess: State == "active", FullControl: State == "active" && Full, Approval: approval);
            return Frame(Protocol.SerializeResult(result, request));
        }
        private static byte[] Frame(byte[] payload)
        { var frame = new byte[payload.Length + 8]; Protocol.CreateHandshakeHeader(payload.Length).CopyTo(frame, 0); payload.CopyTo(frame, 8); return frame; }
    }
    private sealed class Wire(Server server) : Stream
    {
        private MemoryStream output = new(), input = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => output.WriteAsync(buffer, token);
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => input.ReadAsync(buffer, token);
        public override void Flush() { input.Dispose(); input = new(server.Reply(output.ToArray())); output.SetLength(0); }
        public override Task FlushAsync(CancellationToken token) { Flush(); return Task.CompletedTask; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { input.Dispose(); output.Dispose(); } base.Dispose(disposing); }
    }
}
