using Cerebral.Programming;

namespace Cerebral.Worker.Tests;

internal static class ProgrammingCohesiveLibraryTests
{
    internal static int Run()
    {
        var scope = ProgrammingOwnedDatabaseFixture.Current; var root = scope.CreateChild("cohesive"); var count = 0;
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); count++; }
        var data = Path.Combine(root, "PrivateStorage"); var source = Path.Combine(root, "Source"); Directory.CreateDirectory(source);
        var library = scope.CreateLibrary(data); var healthy = library.Create("Healthy", source, "");
        // One healthy database plus ignored metadata crosses v1's old total walk
        // ceiling. The inventory facet must observe the complete pass; exact
        // selection must remain independent of that full census.
        for (var index = 0; index < 4097; index++) File.WriteAllText(Path.Combine(data, "Projects", "ignored-" + index + ".txt"), "");
        Check(library.Inspect(healthy.Id).Project.Id == healthy.Id, "selected inspect succeeds without a full-root census");
        Check(library.Create("Same root", source, "").Id == healthy.Id && library.List().Count == 1,
            "complete inventory crosses work quanta and canonical-root dedup reuses the existing project");
        var plan = library.SavePlan(healthy.Id, [new("Milestone", "", [new("One", "", "code"), new("Two", "", "test")])]);
        var first = plan.Milestones[0].Items[0].Id; var second = plan.Milestones[0].Items[1].Id;
        string Status() => library.Inspect(healthy.Id).Milestones[0].Status;
        Check(Status() == "planned", "initial milestone is planned");
        library.UpdateItem(healthy.Id, first, "done", "", []); Check(Status() == "active", "partial completion advances milestone progress");
        library.UpdateItem(healthy.Id, second, "blocked", "", []); Check(Status() == "blocked", "blocked work is visible at milestone level");
        library.UpdateItem(healthy.Id, second, "done", "", []); Check(Status() == "done", "all completed items complete the milestone");
        library.UpdateItem(healthy.Id, first, "cancelled", "", []); library.UpdateItem(healthy.Id, second, "cancelled", "", []);
        Check(Status() == "cancelled" && library.Inspect(healthy.Id).Checks.Count == 0, "cancelled domain work creates no execution/check credit");
        library.UpdateItem(healthy.Id, first, "planned", "", []); library.UpdateItem(healthy.Id, second, "planned", "", []);
        Check(Status() == "planned", "replanned work restores planned progress");
        // Existing three fault controls use distinct owned namespaces. Do not remove
        // or repair a bound bad database to make the same owner healthy again.
        foreach (var fault in new[] { "corrupt", "missing-metadata", "locked" })
        {
            var faultRoot = scope.CreateChild(fault); var faultData = Path.Combine(faultRoot, "Data");
            FileStream? blocker = null;
            try
            {
                if (fault == "locked")
                {
                    var seedLibrary = scope.CreateLibrary(faultData);
                    var lockedProject = seedLibrary.Create("Healthy lock baseline", Path.Combine(faultRoot, "Source"), "");
                    Check(seedLibrary.Inspect(lockedProject.Id).Project.Id == lockedProject.Id && seedLibrary.List().Single().Id == lockedProject.Id,
                        "locked control starts from a healthy actual owned Programming project");
                    // Close the actual owner before taking the external exclusive lock;
                    // no provider fallback or global pool manipulation prepares this control.
                    scope.DisposeLibrary(seedLibrary);
                    var database = Path.Combine(faultData, "Projects", lockedProject.Id, "ProgrammingProject.db");
                    blocker = new(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                else
                {
                    var id = Guid.NewGuid().ToString("N"); var folder = Path.Combine(faultData, "Projects", id); Directory.CreateDirectory(folder);
                    var database = Path.Combine(folder, "ProgrammingProject.db");
                    // A zero-length SQLite leaf is only the missing-metadata control;
                    // an existing read must not run schema/WAL repair and make it healthy.
                    File.WriteAllBytes(database, fault == "corrupt" ? "This is not a SQLite database."u8.ToArray() : []);
                }
                var failing = scope.CreateLibrary(faultData);
                var listedFailure = false;
                try { _ = failing.List(); }
                catch (IOException error)
                {
                    listedFailure = !error.Message.Contains(root, StringComparison.OrdinalIgnoreCase) &&
                        !error.Message.Contains(faultRoot, StringComparison.OrdinalIgnoreCase) && error.Message.Contains("storage", StringComparison.OrdinalIgnoreCase);
                }
                Check(listedFailure, fault + " is an actionable complete-list refusal without private paths or invented provider codes");
                var before = Directory.GetDirectories(Path.Combine(faultData, "Projects")).Length; var creationBlocked = false;
                try { _ = failing.Create("Must not infer absence", Path.Combine(faultRoot, "UnknownRoot"), ""); }
                catch (Exception error) when (error is IOException or Cerebral.Core.OwnedDatabaseResourceExceptionV1) { creationBlocked = true; }
                Check(creationBlocked && Directory.GetDirectories(Path.Combine(faultData, "Projects")).Length == before,
                    fault + " prevents unhealthy discovery from allocating a new project");
            }
            finally { blocker?.Dispose(); }
            Check(library.List().Count == 1 && library.Create("Healthy reuse", source, "").Id == healthy.Id,
                "independent healthy storage remains exact after " + fault + " refusal");
        }
        return count;
    }
}
