using System.IO;
using System.Text;
using Cerebral.Core;

namespace Cerebral.Integrator;

/// <summary>Pure parser/outcome transitions with synthetic model replies; no file, Worker, window or inference effects.</summary>
internal static class InstallerModelSetupChecks
{
    internal static int Run()
    {
        var checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; }
        void Refuse(Action action, string label)
        {
            try { action(); }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException or IOException)
            { checks++; return; }
            throw new InvalidOperationException(label);
        }
        var scratch = Path.Combine(Path.GetTempPath(), "Cerebral.InstallerModelSetupContract");
        var source = Path.Combine(scratch, "Models");
        var data = Path.Combine(scratch, "Data");
        var database = Path.Combine(scratch, "Diagnostic");
        const string basename = "selected.CerebralLLM";
        var marker = $"[Cerebral]\nProduct=PegasusCerebral\nPortable=0\n[Setup]\nModelsPendingOwnerConfiguration=1\nModelPackageSource={source}\n[Components]\nModel.{basename}=1\nModel.skipped.CerebralLLM=0\n";
        InstallerModelIntent? Parse(string text) => InstallerModelSetup.ParseIntent(Encoding.UTF8.GetBytes(text));
        var intent = Parse(marker)!;
        Check(intent.SelectedPackages.SequenceEqual([basename]) && intent.SourceDirectory == source, "Only explicitly selected package hints should be admitted.");
        var reordered = Parse(marker.Replace($"Model.{basename}=1\nModel.skipped.CerebralLLM=0", $"Model.skipped.CerebralLLM=0\nModel.{basename}=1"))!;
        Check(intent.SelectionSha256 == reordered.SelectionSha256 && intent.MarkerSha256 != reordered.MarkerSha256, "Intent canonicalization and exact marker custody were conflated.");
        Check(Parse(marker.Replace("ModelsPendingOwnerConfiguration=1", "ModelsPendingOwnerConfiguration=0")) is null, "An absent pending request should not start setup.");
        var unicode = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(marker)).ToArray();
        Check(InstallerModelSetup.ParseIntent(unicode)!.SelectionSha256 == intent.SelectionSha256, "UTF-16 installer hints lost their intent.");
        Refuse(() => Parse(marker + $"Model.{basename}=1\n"), "Duplicate model choice admitted.");
        Refuse(() => Parse(marker.Replace("ModelsPendingOwnerConfiguration=1", "ModelsPendingOwnerConfiguration=yes")), "Unsupported pending state admitted.");
        Refuse(() => Parse(marker.Replace("Portable=0", "Portable=1")), "Portable marker admitted as registered setup.");
        Refuse(() => Parse(marker.Replace("Product=PegasusCerebral", "Product=Other")), "Foreign marker admitted.");
        Refuse(() => Parse(marker.Replace($"Model.{basename}=1", "Model...\\escape.CerebralLLM=1")), "Traversal basename admitted.");
        Refuse(() => Parse(marker + string.Join("\n", Enumerable.Range(0, 8).Select(index => $"Model.extra{index}.CerebralLLM=1"))), "More than eight choices admitted.");
        Refuse(() => Parse(marker + new string('\n', 512)), "Oversized line count admitted.");
        Refuse(() => InstallerModelSetup.ParseIntent(new byte[65537]), "Oversized marker admitted.");
        Refuse(() => InstallerModelSetup.RequireBasename("CON.CerebralLLM"), "Device basename admitted.");
        Refuse(() => InstallerModelSetup.RequireBasename("a.CerebralLLM:stream"), "Alternate data stream admitted.");
        Refuse(() => InstallerModelSetup.LocalDirectory("\\\\server\\models"), "Network package source admitted.");
        var target = new InstallerModelTarget("S-1-5-21-1-2-3-1001", "enrolled-test", "worker-test", data, database, "missing", intent.SelectionSha256);
        var sha = new string('a', 64);
        var empty = new InstallerModelLedger(1, target.OwnerSid, 0, []);
        var declined = InstallerModelSetup.Decline(empty, target, basename);
        Check(declined.Attempts.Single().State == "declined", "Explicit decline lost its own state.");
        var attempted = InstallerModelSetup.Begin(declined, target, basename, sha);
        Check(attempted.Attempts.Single().State == "attempted" && attempted.Revision == 2, "Durable dispatch intent transition is missing.");
        Refuse(() => InstallerModelSetup.Begin(attempted, target, basename, sha), "Unknown import was dispatched twice.");
        Refuse(() => InstallerModelSetup.Begin(attempted, target with { InstallerSelectionSha256 = new string('b', 64), WorkerInstallationId = "replacement" }, basename, sha), "Changed intent or Worker generation bypassed an unknown import.");
        var reenrolled = target with { EnrollmentId = "replacement-enrollment" };
        Refuse(() => InstallerModelSetup.Begin(attempted, reenrolled, basename, sha), "Re-enrollment bypassed an unknown import on the same database root.");
        var legacyKey = InstallerModelSetup.Digest(Encoding.UTF8.GetBytes(string.Join("\n", target.OwnerSid, target.EnrollmentId,
            target.DataDirectory.ToUpperInvariant(), target.DatabaseDirectory.ToUpperInvariant(), basename.ToUpperInvariant())));
        var legacy = attempted with { Attempts = [attempted.Attempts.Single() with { Key = legacyKey }] };
        Check(InstallerModelSetup.Find(legacy, reenrolled, basename)?.Key == legacyKey, "Original v1 attempt was lost or rekeyed during lookup.");
        Refuse(() => InstallerModelSetup.Begin(legacy, reenrolled, basename, sha), "An old v1 unknown row was bypassed after re-enrollment.");
        var conflicting = attempted with { Attempts = [attempted.Attempts.Single(), legacy.Attempts.Single()] };
        Refuse(() => InstallerModelSetup.Begin(conflicting, target, "another.CerebralLLM", sha), "Conflicting old/new retry barriers were silently merged or reset.");
        Refuse(() => InstallerModelSetup.Begin(attempted, target, basename, new string('c', 64)), "Changed source bytes bypassed an unknown import.");
        Refuse(() => InstallerModelSetup.Decline(attempted, target, basename), "Decline erased an unresolved dispatch.");
        Refuse(() => InstallerModelSetup.Begin(empty, target, basename, new string('A', 64)), "Noncanonical archive digest admitted.");
        var model = new ModelRecord { Id = "returned-model", PackageId = "fixture-package", PackageVersion = "1", State = "unloaded" };
        Refuse(() => InstallerModelSetup.Confirm(attempted, target, basename, sha, model, [model]), "Completion skipped durable received-response evidence.");
        var acknowledged = InstallerModelSetup.RecordResponse(attempted, target, basename, sha, model, matchesReview: true);
        Check(acknowledged.Attempts.Single().State == "acknowledged" && acknowledged.Attempts.Single().ModelId == model.Id &&
            acknowledged.Attempts.Single().PackageId == model.PackageId && acknowledged.Attempts.Single().PackageVersion == model.PackageVersion,
            "Received model identity was not retained before follow-up.");
        Refuse(() => InstallerModelSetup.Confirm(attempted, target, basename, sha, model, []), "Receipt alone proved completion without actual model ID.");
        Refuse(() => InstallerModelSetup.Confirm(acknowledged, target with { DatabaseSelectionSha256 = new string('b', 64) }, basename, sha, model, [model]), "Changed database selection inherited completion.");
        Refuse(() => InstallerModelSetup.Confirm(acknowledged, target, basename, new string('b', 64), model, [model]), "Wrong package digest completed an import.");
        var other = new ModelRecord { Id = "same-name-other-id", PackageId = model.PackageId, PackageVersion = model.PackageVersion, State = "unloaded" };
        Refuse(() => InstallerModelSetup.Confirm(acknowledged, target, basename, sha, model, [other]), "Name/version guess replaced exact imported model identity.");
        var confirmed = InstallerModelSetup.Confirm(acknowledged, target, basename, sha, model, [model]);
        var receipt = confirmed.Attempts.Single();
        Check(InstallerModelSetup.IsConfirmed(receipt, target, [model]), "Exact actual model ID did not prove an acknowledged import.");
        Check(!InstallerModelSetup.IsConfirmed(receipt, target, []), "Fresh empty diagnostic DB inherited file-only completion.");
        Check(!InstallerModelSetup.IsConfirmed(receipt, target with { DatabaseDirectory = Path.Combine(scratch, "Other") }, [model]), "Different database root inherited completion.");
        Refuse(() => InstallerModelSetup.Begin(confirmed, target, basename, sha), "Confirmed import was assigned another GUID via retry.");
        var full = empty;
        for (var index = 0; index < InstallerModelSetup.MaximumAttempts; index++)
            full = InstallerModelSetup.Begin(full, target, $"selected{index}.CerebralLLM", sha);
        Refuse(() => InstallerModelSetup.Begin(full, target, "overflow.CerebralLLM", sha), "Full tracking pruned unknown outcomes or admitted another dispatch.");
        Check(full.Attempts.All(entry => entry.State == "attempted"), "Bound handling discarded an unresolved outcome.");
        // A lost synthetic reply occurs after recording Attempted. Reopening reads that
        // state and refuses another invocation instead of issuing a fresh import GUID.
        var calls = 0; var durable = empty;
        try { durable = InstallerModelSetup.Begin(durable, target, basename, sha); calls++; throw new IOException("synthetic lost reply"); }
        catch (IOException) { }
        Refuse(() => { durable = InstallerModelSetup.Begin(durable, target, basename, sha); calls++; }, "Synthetic lost reply caused another import call.");
        Check(calls == 1, "Unknown import was automatically replayed.");
        // The reply arrived, but the next client/connection check was lost. Its exact
        // original ID remains durable and can be checked later without another import.
        durable = InstallerModelSetup.RecordResponse(durable, target, basename, sha, model, matchesReview: true);
        try { throw new IOException("synthetic lost follow-up"); } catch (IOException) { }
        Check(durable.Attempts.Single().State == "acknowledged" && durable.Attempts.Single().ModelId == model.Id,
            "A received reply ID was discarded after a lost follow-up.");
        Refuse(() => { durable = InstallerModelSetup.Begin(durable, reenrolled, basename, sha); calls++; }, "Received ID plus re-enrollment caused another import.");
        Check(ReferenceEquals(InstallerModelSetup.RecheckAcknowledged(durable, target, []), durable), "Fresh empty database confirmed an acknowledged ID from the file alone.");
        Check(ReferenceEquals(InstallerModelSetup.RecheckAcknowledged(durable, reenrolled, [model]), durable), "Different enrollment confirmed the original response.");
        Check(ReferenceEquals(InstallerModelSetup.RecheckAcknowledged(durable, target, [other]), durable), "Similar package metadata confirmed a different model ID.");
        var recovered = InstallerModelSetup.RecheckAcknowledged(durable, target, [model]);
        Check(recovered.Attempts.Single().State == "confirmed" && calls == 1, "Original actual ID could not be rechecked without importing again.");
        var mismatchedReply = InstallerModelSetup.RecordResponse(attempted, target, basename, sha, model, matchesReview: false);
        Check(mismatchedReply.Attempts.Single().ModelId == model.Id &&
            ReferenceEquals(InstallerModelSetup.RecheckAcknowledged(mismatchedReply, target, [model]), mismatchedReply),
            "Mismatched review response was lost or promoted by an ID-only refresh.");
        Console.WriteLine($"Installer model setup: {checks} deterministic parser/outcome/synthetic-reply checks passed; no files, Worker, windows, model loading or inference.");
        return 0;
    }
}
