using Cerebral.Client;
using Cerebral.Core;

namespace Cerebral.Worker.Tests;

internal static class InstalledUserWorkerEnrollmentTests
{
    internal static int Run()
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("SKIP resident enrollment fixtures require Windows path semantics."); return 0; }
        const string owner = "S-1-5-21-100-200-300-1001";
        const string worker = @"C:\Program Files\Pegasus\Cerebral\Applications\Worker\Cerebral.Worker.exe";
        const string data = @"C:\ProgramData\Pegasus\Cerebral";
        var checks = 0;
        void Check(bool value, string name) { if (!value) throw new InvalidOperationException(name); checks++; }
        void Refuse(Action action, string name)
        {
            try { action(); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or UnauthorizedAccessException or IOException)
            { checks++; return; }
            throw new InvalidOperationException(name);
        }
        var fresh = InstalledUserWorkerEnrollment.Prepare(owner, worker, data);
        Check(!fresh.PreservesBindingId && fresh.Binding.Version == 1 && Guid.TryParseExact(fresh.Binding.BindingId, "N", out var id) && id != Guid.Empty,
            "A new resident plan has a unique versioned nonsecret identity.");
        var existing = fresh.Binding;
        var retained = InstalledUserWorkerEnrollment.Prepare(owner, worker, data, existing);
        Check(retained.Binding == existing && retained.PreservesBindingId, "An exact resident identity is retained.");
        Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, worker, data + "Other", existing), "A different data root replaced an existing enrollment.");
        Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, worker, data, existing with { OwnerSid = "S-1-5-21-100-200-300-1002" }), "A different owner was adopted.");
        var legacy = new InstalledWorkerBinding(1, existing.BindingId, owner, InstalledWorkerBinding.ExpectedServiceName,
            InstalledWorkerBinding.LocalServiceSid, worker, data);
        Check(InstalledUserWorkerEnrollment.Prepare(owner, worker, data, legacy: legacy).Binding == existing,
            "A deliberate matching legacy identity is retained without a service change.");
        Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, worker, data, existing, legacy with { BindingId = Guid.NewGuid().ToString("N") }),
            "Conflicting service/resident identities were merged.");
        Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, worker, @"C:\Program Files\Pegasus\Cerebral\Data"), "Code-overlapping data was admitted.");

        InstalledUserWorkerBinding? stored = null;
        var writes = 0;
        var published = InstalledUserWorkerEnrollment.PublishPrepared(fresh, () => stored, () => null, value => { writes++; stored = value; });
        Check(published == existing && writes == 1, "An admitted fake publication occurs exactly once and confirms its readback.");
        _ = InstalledUserWorkerEnrollment.PublishPrepared(retained, () => stored, () => null, _ => writes++);
        Check(writes == 1, "Idempotent publication rewrote an existing exact document.");
        const string groupedWorker = @"C:\Program Files\Pegasus\Cerebral\Cerebral.Worker.exe";
        var upgrade = InstalledUserWorkerEnrollment.Prepare(owner, groupedWorker, data, existing);
        Check(upgrade.Binding == existing with { WorkerExecutable = groupedWorker },
            "Only the Worker executable path should change when updating the prior application layout.");
        Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, groupedWorker, data + "Other", existing),
            "A layout migration redirected the existing data root.");
        Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, groupedWorker, data,
            existing with { WorkerExecutable = worker.Replace("Cerebral\\Applications", "Other\\Applications") }),
            "A layout migration adopted the Worker of another installation.");
        var dual = InstalledUserWorkerEnrollment.Prepare(owner, groupedWorker, data, existing, legacy);
        Check(dual.Binding == upgrade.Binding && dual.ExpectedService == legacy && dual.ExpectedUser == existing,
            "Updating the desktop must retain the previous service record unchanged.");
        var reread = InstalledUserWorkerEnrollment.Prepare(owner, groupedWorker, data, dual.Binding, legacy);
        Check(reread.Binding == dual.Binding && reread.ExpectedService == legacy,
            "A stopped service at the prior path prevented the desktop readback.");
        Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, groupedWorker, data, legacy: legacy),
            "The previous service alone authorized a different executable.");
        foreach (var conflict in new[] {
            legacy with { OwnerSid = "S-1-5-21-100-200-300-1002" },
            legacy with { DataDirectory = data + "Other" },
            legacy with { BindingId = Guid.NewGuid().ToString("N") },
            legacy with { WorkerExecutable = worker.Replace(@"Cerebral\Applications", @"Other\Applications") }
        })
        {
            Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, groupedWorker, data, existing, conflict),
                "A foreign service record authorized a move.");
            Refuse(() => InstalledUserWorkerEnrollment.Prepare(owner, groupedWorker, data, dual.Binding, conflict),
                "A foreign service record passed readback.");
        }
        Refuse(() => InstalledUserWorkerEnrollment.PublishPrepared(dual, () => existing, () => null,
            _ => throw new Exception("Service loss must prevent publication.")), "Service loss was ignored.");
        var migrationWrites = 0;
        InstalledUserWorkerBinding? migrating = existing;
        var upgraded = InstalledUserWorkerEnrollment.PublishPrepared(upgrade, () => migrating, () => null,
            value => { migrationWrites++; migrating = value; });
        Check(upgraded == upgrade.Binding && migrationWrites == 1, "The grouped Worker binding was not published exactly once.");
        Refuse(() => InstalledUserWorkerEnrollment.PublishPrepared(upgrade, () => migrating, () => null, _ => migrationWrites++),
            "A consumed layout migration was replayed.");
        Refuse(() => InstalledUserWorkerEnrollment.PublishPrepared(fresh, () => stored, () => null, _ => writes++), "A changed current enrollment was overwritten.");
        Check(writes == 1, "A changed enrollment reached the fake writer.");
        Refuse(() => InstalledUserWorkerEnrollment.PublishPrepared(fresh, () => throw new InvalidDataException("malformed fixture"), () => null, _ => writes++),
            "Malformed current state was treated as absent.");
        Check(writes == 1, "Malformed state reached publication.");
        stored = null;
        Refuse(() => InstalledUserWorkerEnrollment.PublishPrepared(fresh, () => stored, () => null, value =>
        { writes++; stored = value; throw new IOException("lost fixture reply"); }), "A lost publication outcome was suppressed.");
        Check(writes == 2 && stored == existing, "A lost reply was retried or its original published state was discarded.");

        var scratch = Path.Combine(Path.GetTempPath(), "cerebral-resident-enrollment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            using (InstalledUserWorkerEnrollment.AcquireDataLeases(scratch))
                Refuse(() => { using var second = InstalledUserWorkerEnrollment.AcquireDataLeases(scratch); }, "An active root lease was ignored.");
            using (InstalledUserWorkerEnrollment.AcquireDataLeases(scratch)) { checks++; }
            var discovery = Path.Combine(scratch, "local-pipe.json");
            File.WriteAllText(discovery, "{\"fixture\":\"unknown original launch\"}");
            var before = File.ReadAllBytes(discovery);
            Refuse(() => { using var ignored = InstalledUserWorkerEnrollment.AcquireDataLeases(scratch); }, "A retained launch record was silently repaired.");
            Check(File.ReadAllBytes(discovery).SequenceEqual(before), "Unknown discovery history was changed.");
            using var released = new FileStream(Path.Combine(scratch, "service.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            checks++;
        }
        finally { Directory.Delete(scratch, recursive: true); }
        Console.WriteLine($"Resident enrollment: {checks} pure/fake and owned scratch-lock checks; no registry, SCM, ACL setter, installed code or Worker launch.");
        return checks;
    }
}
