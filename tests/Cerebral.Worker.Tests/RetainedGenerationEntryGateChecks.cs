using Cerebral.Client;
using Cerebral.Core;
using Cerebral.Worker;
using System.Text;
using System.Text.Json;

namespace Cerebral.Worker.Tests;

/// <summary>Pure observations only. Production always reads the protected key itself.</summary>
internal static class RetainedGenerationEntryGateChecks
{
    internal static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool condition, string label)
        { if (!condition) throw new InvalidDataException("Retained entry gate: " + label); checks++; }
        void Denied(InstalledUserWorkerFenceObservation observation, string? root, bool userRoute, string label)
        {
            try { RetainedGenerationEntryGate.RequireObservation(observation, root, userRoute); }
            catch (RetainedGenerationEntryDeniedException) { checks++; return; }
            throw new InvalidDataException("Retained entry gate accepted " + label);
        }
        var user = new InstalledUserWorkerBinding(1, "123456781234123412341234567890ab",
            "S-1-5-21-100-200-300-1001",
            @"C:\Program Files\Pegasus\Cerebral\Applications\Worker\Cerebral.Worker.exe",
            @"C:\ProgramData\Pegasus\Cerebral");
        user.Validate();
        var locator = new RetainedGenerationFenceLocator(1, user.BindingId, user.OwnerSid,
            user.WorkerExecutable, user.DataDirectory, RetainedGenerationFenceLocator.Pending);
        locator.Validate();
        RetainedGenerationEntryGate.RequireObservation(new(user, null), user.DataDirectory, false);
        Check(true, "clean v1 retains legacy route");
        RetainedGenerationEntryGate.RequireObservation(new(null, null), user.DataDirectory, false);
        Check(true, "absent optional user binding does not invent a locator");
        Denied(new(user with { Version = 2 }, null), user.DataDirectory, false,
            "supplied unsupported owner enrollment without locator");
        var required = new InstalledUserWorkerGenerationCarrier(2, user.BindingId, user.OwnerSid,
            user.WorkerExecutable, user.DataDirectory, "223456781234123412341234567890ab", 1,
            new string('a', 64), new string('b', 64), new string('c', 64), new string('d', 64),
            @"C:\Users\Owner\AppData\Local\Pegasus\Cerebral\RetainedGeneration\head.v1.json",
            DatabaseLocations.MissingSelection, 1, 1);
        required.Validate();
        Denied(new(null, null, null, required), user.DataDirectory, false,
            "version-two carrier without its mandatory notice");
        Denied(new(null, locator, null, required), user.DataDirectory, false,
            "matching notice and version-two carrier remain nonenabling");
        var classifiedRequired = InstalledWorkerBindingStore.ParseFenceObservation(
            JsonSerializer.SerializeToUtf8Bytes(required, CerebralJson.Options),
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(locator, CerebralJson.Options)), null, false);
        Denied(classifiedRequired, user.DataDirectory, false,
            "the production byte classifier does not turn a matching protected pair into authority");
        Denied(new(null, locator with { BindingId = "323456781234123412341234567890ab" }, null, required),
            user.DataDirectory, false, "mismatched notice and version-two carrier");
        Denied(new(user, locator, null, required), user.DataDirectory, false,
            "conflicting version-one and version-two owner roles");
        Denied(new(null, locator, null, required with { Epoch = 0 }), user.DataDirectory, false,
            "invalid version-two carrier");
        var requiredDownstream = 0;
        try
        {
            RetainedGenerationEntryGate.RequireObservation(new(null, locator, null, required), null, true);
            requiredDownstream++;
        }
        catch (RetainedGenerationEntryDeniedException) { }
        Check(requiredDownstream == 0, "a matching protected pair refuses before owner-route downstream effects");
        Denied(new(user, locator), user.DataDirectory, false, "matching selected data root");
        Denied(new(user, locator), null, true, "owner route");
        Denied(new(user, locator), null, false, "unknown direct target");
        Denied(new(null, locator), user.DataDirectory, false, "orphan locator");
        Denied(new(user, locator with { BindingId = "223456781234123412341234567890ab" }), user.DataDirectory,
            false, "different binding");
        Denied(new(user, locator with { State = "ready" }), user.DataDirectory, false, "unsupported state");
        Denied(new(user, locator), @"C:\Other\RegisteredData", false,
            "unbound different spelling is not an unrelated registered root");
        var service = new InstalledWorkerBinding(1, user.BindingId, user.OwnerSid,
            InstalledWorkerBinding.ExpectedServiceName, InstalledWorkerBinding.LocalServiceSid,
            user.WorkerExecutable, @"C:\Other\RegisteredData");
        service.Validate();
        RetainedGenerationEntryGate.RequireObservation(new(user, null, service), service.DataDirectory, false);
        Check(true, "valid independent service enrollment without locator remains legacy");
        RetainedGenerationEntryGate.RequireObservation(new(user, null, service), null, false);
        Check(true, "valid independent service enrollment does not make an unknown target a required generation");
        Denied(new(user, null, service with { Version = 2 }), service.DataDirectory, false,
            "supplied unsupported service enrollment without locator");
        RetainedGenerationEntryGate.RequireObservation(new(user, null, service with { Version = 2 }),
            user.DataDirectory, true);
        Check(true, "bound user route does not depend on unrelated service enrollment");
        var downstream = 0;
        try
        {
            RetainedGenerationEntryGate.RequireObservation(new(user, locator, service), service.DataDirectory, false);
            downstream++;
        }
        catch (RetainedGenerationEntryDeniedException) { Check(downstream == 0,
            "different protected service string is unproven and refuses before downstream work"); }
        Check(downstream == 0, "different protected service root never admits an aliased target");
        var directCalls = 0;
        var keyPath = Path.Combine(Path.GetTempPath(), "retained-gate-unread-" + Guid.NewGuid().ToString("N"));
        try { _ = await global::DirectAccess.RunAsync(
            ["command", "health", "--key-file", keyPath, "--profile", "fixture-profile"],
            () => { directCalls++; throw new RetainedGenerationEntryDeniedException(); }); }
        catch (RetainedGenerationEntryDeniedException) { }
        Check(directCalls == 1 && !File.Exists(keyPath), "unknown direct target refuses before key read or HTTP");
        try { _ = await global::DirectAccess.RunAsync(["command", "health", "--profile", "fixture-profile"],
            () => directCalls++); }
        catch (ArgumentException) { }
        Check(directCalls == 1, "invalid direct arguments refuse before protected observation");
        try { _ = await global::DirectAccess.RunAsync(
            ["command", "--key-file", keyPath, "--profile", "fixture-profile"], () => directCalls++); }
        catch (ArgumentException) { }
        Check(directCalls == 1, "missing direct command operation refuses before protected observation");
        return checks;
    }
}
