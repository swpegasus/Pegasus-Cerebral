using Cerebral.Core;
using Cerebral.Tools;

/// <summary>Pure policy and owned-stream lifetime fixtures. These do NOT authenticate Windows,
/// verify a signature, inspect installed registration, connect a pipe or prove deployed trust.</summary>
internal static class CortexResidentServerIdentityTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var enrollment = new InstalledUserWorkerBinding(1, "11111111111111111111111111111111", "S-1-5-21-1-2-3-1001",
            @"C:\Program Files\Pegasus\Cerebral\Applications\Worker\Cerebral.Worker.exe", @"C:\ProgramData\Pegasus\Cerebral");
        const string root = @"C:\Program Files\Pegasus\Cortex";
        const string host = root + @"\bin\host\PegasusCortex.Host.exe";
        var facts = new CortexResidentProcessFacts(123, 133000000000000000, enrollment.OwnerSid, 2, false, host, "synthetic-token");
        const string flatHost = root + @"\PegasusCortex.Host.exe";
        check(CortexResidentServerPolicy.HostExecutable(root, host) == host &&
            CortexResidentServerPolicy.HostExecutable(root, flatHost) == flatHost,
            "resident host policy preserves the exact selected legacy or root host path");
        CortexResidentServerPolicy.RequireProcess(enrollment, 2, host, facts);
        check(true, "synthetic matching owner/session/ordinary host facts satisfy the pure policy only");

        void Refuses(Action action, string label)
        {
            var refused = false;
            try { action(); }
            catch (Exception error) when (error is UnauthorizedAccessException or InvalidDataException or ArgumentException) { refused = true; }
            check(refused, label);
        }
        void RefusesPeer(CortexResidentProcessFacts changed, string label) =>
            Refuses(() => CortexResidentServerPolicy.RequireProcess(enrollment, 2, host, changed), label);

        Refuses(() => CortexResidentServerPolicy.HostExecutable(root, root + @"\PegasusCortex.exe"),
            "the registered launcher cannot replace a selected host");
        RefusesPeer(facts with { Executable = flatHost }, "a root host cannot satisfy a retained legacy host identity");
        Refuses(() => CortexResidentServerPolicy.RequireProcess(enrollment, 2, flatHost, facts),
            "a legacy host cannot satisfy a retained root host identity");
        RefusesPeer(facts with { AccountSid = "S-1-5-21-1-2-3-1002" }, "resident peer with another owner SID is refused");
        RefusesPeer(facts with { AccountSid = InstalledWorkerBinding.LocalServiceSid }, "resident peer cannot substitute the service account for the ordinary owner");
        RefusesPeer(facts with { SessionId = 3 }, "resident peer from another interactive session is refused");
        RefusesPeer(facts with { SessionId = 0 }, "resident peer from session zero is refused");
        Refuses(() => CortexResidentServerPolicy.RequireProcess(enrollment, 0, host, facts), "caller session zero is refused");
        RefusesPeer(facts with { Elevated = true }, "an elevated resident host is refused");
        RefusesPeer(facts with { Authenticated = false }, "unauthenticated resident token facts are refused");
        RefusesPeer(facts with { Anonymous = true }, "anonymous resident token facts are refused");
        RefusesPeer(facts with { Network = true }, "network-logon resident token facts are refused");
        RefusesPeer(facts with { ProcessId = 0 }, "missing kernel peer PID is refused");
        RefusesPeer(facts with { CreationTime = 0 }, "missing process creation identity is refused");
        RefusesPeer(facts with { TokenIdentity = "" }, "missing token identity is refused");
        RefusesPeer(facts with { Executable = @"C:\Users\Public\PegasusCortex.Host.exe" }, "matching executable basename in a different location is refused");
        RefusesPeer(facts with { Executable = root + @"\PegasusCortex.exe" }, "the tray executable cannot replace the registered host image");
        RefusesPeer(facts with { Executable = @"C:\Program Files\Pegasus\Cortex\bin\host\..\PegasusCortex.Host.exe" }, "noncanonical image spelling is refused");
        foreach (var invalidRoot in new[] { @"%ProgramFiles%\Pegasus\Cortex", @"\\server\share\Cortex", @"C:\", root + "\\", root + @"\..\Cortex", root + ":alternate", "" })
            Refuses(() => CortexResidentServerPolicy.HostExecutable(invalidRoot, host), "noncanonical or unregistered-root substitute is refused by the path policy");

        var observed = new InstalledWorkerProcessObservation(facts.ProcessId, facts.AccountSid, facts.Executable, facts.SessionId, facts.CreationTime);
        CortexResidentServerPolicy.RequireObservedGeneration(observed, facts);
        Refuses(() => CortexResidentServerPolicy.RequireObservedGeneration(observed, facts with { ProcessId = 124 }),
            "the retained handle must match the pipe's observed kernel PID");
        Refuses(() => CortexResidentServerPolicy.RequireObservedGeneration(observed, facts with { CreationTime = facts.CreationTime + 1 }),
            "PID reuse between initial observation and retained capture is refused");
        Refuses(() => CortexResidentServerPolicy.RequireUnchanged(facts, facts with { TokenIdentity = "changed-token" }),
            "changed token identity cannot retain the original proof");
        Refuses(() => CortexResidentServerPolicy.RequireUnchanged(facts, facts with { CreationTime = facts.CreationTime + 1 }),
            "changed process generation cannot retain the original proof");
        Refuses(() => CortexResidentServerPolicy.RequireUnchanged(facts, facts with { Elevated = true }),
            "elevation drift invalidates the retained proof");

        var publisher = new string('a', 64);
        CortexResidentServerPolicy.RequirePublisher(publisher, publisher.ToUpperInvariant());
        check(true, "identical synthetic certificate digests compare independently of hex case");
        Refuses(() => CortexResidentServerPolicy.RequirePublisher(publisher, new string('b', 64)), "another publisher certificate is refused");
        Refuses(() => CortexResidentServerPolicy.RequirePublisher("", publisher), "missing enrolled Worker publisher digest is refused");
        Refuses(() => CortexResidentServerPolicy.RequirePublisher(publisher, new string('x', 64)), "malformed host publisher digest is refused");
        CortexResidentServerPolicy.RequireTrustStatus(0);
        foreach (var status in new[] { unchecked((int)0x800b0109), unchecked((int)0x800b010a), unchecked((int)0x800b0101), unchecked((int)0x80096010), 1 })
            Refuses(() => CortexResidentServerPolicy.RequireTrustStatus(status),
                "untrusted-root, chaining, expiry, invalid-signature and other non-success trust statuses are refused");

        var registry = new InstalledWorkerRegistryProtection(InstalledWorkerAdmission.AdministratorsSid, true, true,
            [new(InstalledWorkerAdmission.AdministratorsSid, 0x000f003f, true), new(enrollment.OwnerSid, 0x00020019, true)]);
        InstalledWorkerAdmission.RequireProtectedRegistry(registry);
        check(true, "the production collector reuses Core's machine-owned protected registry admission policy");
        Refuses(() => InstalledWorkerAdmission.RequireProtectedRegistry(registry with { OwnerSid = enrollment.OwnerSid }),
            "user-owned registration is refused");
        Refuses(() => InstalledWorkerAdmission.RequireProtectedRegistry(registry with { DaclProtected = false }),
            "unprotected registration DACL is refused");
        Refuses(() => InstalledWorkerAdmission.RequireProtectedRegistry(registry with { DaclPresent = false }),
            "missing registration DACL is refused");
        Refuses(() => InstalledWorkerAdmission.RequireProtectedRegistry(registry with
            { Entries = [new(enrollment.OwnerSid, 0x0002001f, true)] }), "ordinary owner write access to registration is refused");

        var trace = new List<string>();
        var stream = new OwnedStream(() => trace.Add("stream"));
        var current = true; var observations = 0;
        var lease = new CortexResidentServerLease(stream, host, () =>
        {
            observations++;
            if (!current) throw CortexResidentServerPolicy.Refuse();
        }, [new OwnedResource(() => trace.Add("process")), new OwnedResource(() => trace.Add("code"))]);
        lease.RequireCurrent();
        check(observations == 1 && ReferenceEquals(lease.Stream, stream) && trace.Count == 0 && lease.ApprovedHostExecutable == host,
            "lease revalidation retains its synthetic process/code resources without writing protocol bytes");
        current = false;
        Refuses(lease.RequireCurrent, "a failed current-proof check is surfaced before caller-controlled credential dispatch");
        check(stream.Length == 0 && trace.Count == 0, "a rejected lease check sends nothing and does not prematurely release its identities");
        await lease.DisposeAsync();
        check(trace.SequenceEqual(new[] { "stream", "code", "process" }), "lease closes the stream before releasing held code and process resources");
        await lease.DisposeAsync();
        check(trace.Count == 3, "lease cleanup is idempotent");
        var disposed = false;
        try { lease.RequireCurrent(); } catch (ObjectDisposedException) { disposed = true; }
        check(disposed, "disposed identity lease refuses further revalidation");
        disposed = false;
        try { _ = lease.Stream; } catch (ObjectDisposedException) { disposed = true; }
        check(disposed, "disposed identity lease does not return its retired stream");

        trace.Clear();
        var failed = new CortexResidentServerLease(new OwnedStream(() => { trace.Add("stream"); throw new IOException("synthetic-close"); }),
            host, () => { }, [new OwnedResource(() => trace.Add("process"))]);
        var cleanupFailed = false;
        try { await failed.DisposeAsync(); } catch (AggregateException) { cleanupFailed = true; }
        check(cleanupFailed && trace.SequenceEqual(new[] { "stream", "process" }),
            "a stream-close error still releases identity resources and remains an explicit cleanup failure");
    }

    private sealed class OwnedResource(Action dispose) : IDisposable
    { public void Dispose() => dispose(); }
    private sealed class OwnedStream(Action dispose) : MemoryStream
    {
        private bool closed;
        protected override void Dispose(bool disposing)
        {
            if (closed) return;
            closed = true;
            try { if (disposing) dispose(); } finally { base.Dispose(disposing); }
        }
        public override ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
