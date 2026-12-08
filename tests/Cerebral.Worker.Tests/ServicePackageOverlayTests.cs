using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Actual task-owned repositories, lifecycle, private SQLite pins and controlled
/// managed plugin recomposition. No installed enrollment, machine ACL, native/model or deployment.</summary>
internal static class ServicePackageOverlayTests
{
    private sealed record DisposedPhase(ServicePackageLifecycleStatus Status,
        IReadOnlyList<WeakReference> Contexts, WeakReference Runtime);

    internal static Task<int> RunAsync() => Task.FromResult(Run());

    private static int Run()
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var root = Path.Combine(parent, "cerebral-service-overlay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException("FAIL: " + label);
            checks++;
        }
        Exception? primary = null;
        try
        {
            var bundled = Path.Combine(root, "bundled");
            var overlay = Path.Combine(root, "owner-service");
            var data = Path.Combine(root, "plugin-data");
            var store = new WorkflowStore(new EventJournal(Path.Combine(root, "engine.db")));
            const string id = "fixture.overlay";
            WritePackage(Path.Combine(bundled, id), id, "1.0.0");
            var source = WritePackage(Path.Combine(root, "source"), id, "2.0.0");
            var baseline = Snapshot(bundled);
            var selected = StageAndSelect(overlay, bundled, data, store, source, Check);
            ServicePackageLifecycleTests.WaitForUnload(selected.Contexts, selected.Runtime, Check);
            Check(Same(baseline, Snapshot(bundled)), "Owner stage/select never changes bundled code or lifecycle state.");
            var inactive = ObserveAndDeactivate(overlay, bundled, data, store, source, selected.Status, Check);
            ServicePackageLifecycleTests.WaitForUnload(inactive.Contexts, inactive.Runtime, Check);
            RemoveInactive(overlay, bundled, data, store, inactive.Status, Check);
            Check(Same(baseline, Snapshot(bundled)), "Deactivation/removal leaves bundled files unchanged.");
            Check(ServicePackageLifecycle.ResolveRepository(overlay, bundled).All(item => item.Id != id),
                "Removal tombstone prevents bundled legacy resurrection on the next composition.");
            var managed = ManagedFallback(root, overlay, bundled, data, store, Check);
            ServicePackageLifecycleTests.WaitForUnload(managed.Contexts, managed.Runtime, Check);
            return checks;
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try
            {
                SqliteConnection.ClearAllPools();
                // Collectible fixture contexts must release their task-owned assembly
                // mappings before exact-root cleanup; no production process is involved.
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                if (!string.Equals(Path.GetDirectoryName(root), parent, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Refusing overlay fixture cleanup outside its exact temporary parent.");
                ScopedFilePolicy.RejectLinks(root);
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Overlay fixture and cleanup both failed.", primary, cleanup); }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DisposedPhase StageAndSelect(string primary, string fallback, string data,
        WorkflowStore store, string source, Action<bool, string> check)
    {
        using var runtime = new ServicePluginRuntime(primary, data, new EventHub(), null, fallback);
        var lifecycle = new ServicePackageLifecycle(primary, runtime, new EventHub(), fallbackRepositoryRoot: fallback);
        lifecycle.Attach(store);
        var review = lifecycle.Review(source, "fixture.overlay");
        check(review.CanSelect && review.RepositoryMode == "installed-user-overlay" &&
            review.Selection.ObservedLoaded && review.Selection.ObservedVersion == "1.0.0" &&
            review.Selection.ObservedGeneration == "legacy" && review.Selection.ObservedPreloadFingerprint is null,
            "Overlay observes bundled legacy code while honest preload fingerprint remains unknown.");
        var fingerprint = review.CandidateFingerprint;
        Reject<IOException>(() => lifecycle.Stage(source, 0, review.Id, new string('0', 64)));
        check(!Directory.Exists(primary), "Wrong reviewed fingerprint refuses before creating the owner repository.");

        var protectedRoot = Path.Combine(Path.GetDirectoryName(primary)!, "protected-manual");
        using (var protectedRuntime = new ServicePluginRuntime(protectedRoot, Path.Combine(data, "protected"), new EventHub()))
        {
            var manual = new ServicePackageLifecycle(protectedRoot, protectedRuntime, new EventHub());
            manual.Attach(store);
            Reject<InvalidOperationException>(() => manual.Stage(source, 0, review.Id, fingerprint));
            Reject<InvalidOperationException>(() => manual.Activate(review.Id, 0, fingerprint));
            check(!Directory.Exists(protectedRoot),
                "New fingerprint-pinned component calls refuse a non-overlay host before any stage/selection effect.");
            var oldManual = manual.Stage(source, 0, review.Id);
            check(oldManual.Revision == 1, "Existing unpinned manual Stage retains its separate compatibility path.");
        }

        var staged = lifecycle.Stage(source, review.Selection.Revision, review.Id, fingerprint);
        check(staged.Revision == 1 && staged.StagedGeneration is not null && staged.DesiredVersion == "1.0.0" &&
            staged.ObservedGeneration == "legacy" && staged.ObservedVersion == "1.0.0",
            "Actual Stage adds an immutable owner candidate without replacing the observed bundled generation.");
        var saved = Snapshot(primary);
        Reject<InvalidOperationException>(() => lifecycle.Stage(source, 0, review.Id, fingerprint));
        check(Same(saved, Snapshot(primary)), "Stale stage revision preserves every staged/state byte.");
        var marker = Path.Combine(Path.GetDirectoryName(source)!, "marker.data");
        File.WriteAllText(marker, "changed same source");
        Reject<IOException>(() => lifecycle.Stage(source, staged.Revision, review.Id, fingerprint));
        check(Same(saved, Snapshot(primary)), "Mutation of the reviewed source cohort refuses without changing retained state.");
        File.WriteAllText(marker, "original");
        Reject<IOException>(() => lifecycle.Activate(review.Id, staged.Revision, new string('0', 64)));
        check(Same(saved, Snapshot(primary)), "Wrong selected-candidate fingerprint refuses without changing desired generation.");

        var pinned = store.Submit(new WorkflowSubmission("overlay-pinned", "overlay-chat", "owner",
            "fixture.overlay:fixture", "1.0.0", "Controlled durable pin", null,
            WorkflowContract.EmptyObject, CerebralJson.Element(new { packageBindings = runtime.PackageBindings })));
        check(!pinned.IsTerminal, "Actual private workflow store retains an active package-generation pin.");
        Reject<InvalidOperationException>(() => lifecycle.Activate(review.Id, staged.Revision, fingerprint));
        check(Same(saved, Snapshot(primary)), "Active durable pins prevent selection of the new generation.");
        store.Cancel(pinned.Id);
        var selected = lifecycle.Activate(review.Id, staged.Revision, fingerprint);
        check(selected.Revision == 2 && selected.DesiredActive && selected.DesiredVersion == "2.0.0" &&
            selected.DesiredGeneration == staged.StagedGeneration && selected.ObservedGeneration == "legacy" &&
            selected.RestartRequired, "Selection records the exact candidate and requires normal Worker recomposition.");
        return CaptureDisposedPhase(selected, runtime, primary, fallback);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DisposedPhase ObserveAndDeactivate(string primary, string fallback, string data,
        WorkflowStore store, string source, ServicePackageLifecycleStatus selected, Action<bool, string> check)
    {
        using var runtime = new ServicePluginRuntime(primary, data, new EventHub(), null, fallback);
        var binding = runtime.PackageBindings.Single(item => item.Id == selected.Id);
        check(binding.Loaded && binding.Version == "2.0.0" && binding.Generation == selected.DesiredGeneration,
            "A fresh actual runtime loads the exact owner-selected managed generation.");
        var lifecycle = new ServicePackageLifecycle(primary, runtime, new EventHub(), fallbackRepositoryRoot: fallback);
        lifecycle.Attach(store);
        var review = lifecycle.Review(source, selected.Id);
        check(review.Selection.DesiredGeneration == selected.DesiredGeneration &&
            review.Selection.ObservedGeneration == selected.DesiredGeneration && !review.Selection.RestartRequired &&
            review.Selection.DesiredCurrentFingerprint == review.CandidateFingerprint,
            "Post-restart review joins selected/observed generation and current candidate bytes.");
        var inactive = lifecycle.Deactivate(selected.Id, selected.Revision);
        check(!inactive.DesiredActive && inactive.RestartRequired,
            "Deactivation changes desired state and truthfully retains the still-loaded generation.");
        return CaptureDisposedPhase(inactive, runtime, primary, fallback);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RemoveInactive(string primary, string fallback, string data, WorkflowStore store,
        ServicePackageLifecycleStatus inactive, Action<bool, string> check)
    {
        using var runtime = new ServicePluginRuntime(primary, data, new EventHub(), null, fallback);
        check(runtime.PackageBindings.All(item => item.Id != inactive.Id),
            "A fresh runtime respects inactive owner state instead of falling back to bundled code.");
        var lifecycle = new ServicePackageLifecycle(primary, runtime, new EventHub(), fallbackRepositoryRoot: fallback);
        lifecycle.Attach(store);
        var removed = lifecycle.Remove(inactive.Id, inactive.Revision);
        check(removed.State == "removed" && removed.Revision == inactive.Revision + 1 &&
            File.Exists(Path.Combine(primary, ".lifecycle", inactive.Id + ".json")) &&
            !Directory.Exists(Path.Combine(primary, ".packages", inactive.Id)),
            "Removal prunes owner candidate bytes while preserving its inactive fallback tombstone.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DisposedPhase ManagedFallback(string root, string primary, string fallback, string data,
        WorkflowStore store, Action<bool, string> check)
    {
        const string id = "fixture.managed";
        var oldSource = WritePackage(Path.Combine(root, "managed-source-one"), id, "1.0.0");
        ServicePackageLifecycleStatus selected;
        IReadOnlyList<WeakReference> priorContexts;
        using (var old = new ServicePluginRuntime(fallback, Path.Combine(data, "legacy-maintenance"), new EventHub()))
        {
            var oldLifecycle = new ServicePackageLifecycle(fallback, old, new EventHub());
            oldLifecycle.Attach(store);
            var staged = oldLifecycle.Stage(oldSource, 0, id);
            selected = oldLifecycle.Activate(id, staged.Revision);
            priorContexts = ServicePackageLifecycleTests.PackageContexts(fallback);
        }
        var fallbackBefore = Snapshot(fallback);
        var nextSource = WritePackage(Path.Combine(root, "managed-source-two"), id, "2.0.0");
        using var runtime = new ServicePluginRuntime(primary, data, new EventHub(), null, fallback);
        var binding = runtime.PackageBindings.Single(item => item.Id == id);
        check(binding.Loaded && binding.Generation == selected.DesiredGeneration,
            "Overlay enumeration preserves an existing bundled lifecycle generation through its original resolver.");
        var lifecycle = new ServicePackageLifecycle(primary, runtime, new EventHub(), fallbackRepositoryRoot: fallback);
        lifecycle.Attach(store);
        var review = lifecycle.Review(nextSource, id);
        check(!review.CanSelect && review.Selection.Error?.Contains("migration", StringComparison.OrdinalIgnoreCase) == true,
            "Managed fallback state reports explicit pinned-migration-required instead of guessing its origin.");
        var primaryBefore = Snapshot(primary);
        Reject<InvalidOperationException>(() => lifecycle.Stage(nextSource, review.Selection.Revision, id, review.CandidateFingerprint));
        check(Same(primaryBefore, Snapshot(primary)) && Same(fallbackBefore, Snapshot(fallback)),
            "Refused managed-fallback update changes neither owner nor bundled state.");
        var unrelated = WritePackage(Path.Combine(root, "other-source"), "fixture.unrelated", "1.0.0");
        var otherReview = lifecycle.Review(unrelated, "fixture.unrelated");
        var otherStage = lifecycle.Stage(unrelated, otherReview.Selection.Revision, otherReview.Id, otherReview.CandidateFingerprint);
        check(otherReview.CanSelect && otherStage.Revision == 1 && Same(fallbackBefore, Snapshot(fallback)),
            "An unrelated component remains independently stageable without modifying managed fallback.");
        var phase = CaptureDisposedPhase(otherStage, runtime, primary, fallback);
        return phase with { Contexts = priorContexts.Concat(phase.Contexts).ToArray() };
    }

    // Capture weak observations before using-disposal; the caller waits only after
    // the owning NoInlining frame has returned and completed its disposal.
    private static DisposedPhase CaptureDisposedPhase(ServicePackageLifecycleStatus status,
        ServicePluginRuntime runtime, string primary, string fallback) =>
        new(status, ServicePackageLifecycleTests.PackageContexts(primary)
            .Concat(ServicePackageLifecycleTests.PackageContexts(fallback)).ToArray(), new WeakReference(runtime));

    private static string WritePackage(string directory, string id, string version)
    {
        Directory.CreateDirectory(directory);
        var assembly = typeof(DependencyFixturePlugin).Assembly.Location;
        File.Copy(assembly, Path.Combine(directory, Path.GetFileName(assembly)));
        var manifest = new ServicePluginManifest
        {
            Id = id, Name = "Overlay controlled fixture", Version = version,
            Assembly = Path.GetFileName(assembly), EntryType = typeof(DependencyFixturePlugin).FullName!
        };
        var json = JsonSerializer.SerializeToNode(manifest, CerebralJson.Options)!.AsObject();
        json.Remove("portableSettings");
        var path = Path.Combine(directory, ServicePluginRuntime.ManifestFileName);
        File.WriteAllText(path, json.ToJsonString(CerebralJson.Options));
        File.WriteAllText(Path.Combine(directory, "marker.data"), "original");
        return path;
    }

    private static Dictionary<string, string> Snapshot(string directory) => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(
            file => Path.GetRelativePath(directory, file), file => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))),
            StringComparer.Ordinal)
        : new(StringComparer.Ordinal);

    private static bool Same(Dictionary<string, string> left, Dictionary<string, string> right) =>
        left.Count == right.Count && left.All(item => right.TryGetValue(item.Key, out var value) && value == item.Value);

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected exact lifecycle refusal: " + typeof(T).Name);
    }
}
