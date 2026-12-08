using System.Security.Cryptography;
using System.Text;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Private scratch SQLite/files only; never selects or opens an installed/user database.</summary>
internal static class DatabaseLocationTests
{
    private const string Marker = ".database-location-fixture";
    private sealed record Sentinel(string Value);

    internal static async Task<int> RunAsync(string fixtureParent)
    {
        if (!Path.IsPathFullyQualified(fixtureParent)) throw new ArgumentException("Supply an absolute private fixture parent.");
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixtureParent));
        Directory.CreateDirectory(parent); ScopedFilePolicy.RejectLinks(parent);
        var root = Path.Combine(parent, "database-location-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, Marker), Path.GetFileName(root));
        var checks = 0;
        Exception? primary = null;
        HostPhysicalResourceOwnershipChecks.Result? physicalResult = null;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        void Refuse(Action action, string message)
        {
            var refused = false;
            try { action(); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                InvalidOperationException or ArgumentException or SqliteException or System.Text.Json.JsonException) { refused = true; }
            Check(refused, message);
        }
        try
        {
            checks += await RetainedGenerationEntryGateChecks.RunAsync();
            checks += RetainedGenerationHeadDecoderChecks.Run(root);
            physicalResult = await HostPhysicalResourceOwnershipChecks.RunAsync(root);
            checks += physicalResult.Checks;
            var owner = DatabaseLocationManagement.CurrentProcessOwnerId();
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            var initial = DatabaseLocations.Resolve(data, owner);
            Check(!initial.ExplicitSelection && initial.SelectionSha256 == "missing" && initial.IsLegacyRoot &&
                initial.DatabasePath == Path.Combine(data, "cerebral.db"), "missing selection preserves the legacy database root");

            // Core exposes this inspection lease to Worker, not to the test assembly.
            // Resolve one exact internal signature; fixture failures unwrap only the invoked operation.
            var existingLeaseMethod = typeof(DatabaseLocations).GetMethod("AcquireExistingRootLease",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                binder: null, types: [typeof(DatabaseLocationSnapshot)], modifiers: null);
            Check(existingLeaseMethod is not null && existingLeaseMethod.IsAssembly &&
                existingLeaseMethod.ReturnType == typeof(DatabaseRootLease),
                "the existing-only lease has one internal snapshot-taking signature");
            var selectedLeaseMethod = existingLeaseMethod ?? throw new InvalidOperationException("Existing-only lease unavailable.");
            DatabaseRootLease AcquireExisting(DatabaseLocationSnapshot snapshot)
            {
                try { return (DatabaseRootLease)(selectedLeaseMethod.Invoke(null, [snapshot])
                    ?? throw new InvalidOperationException("Existing-only lease returned no handle.")); }
                catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                    throw;
                }
            }
            void RequireExistingFailure(DatabaseLocationSnapshot snapshot, Type expectedType,
                int? expectedHResult, string message)
            {
                Exception? observed = null;
                try { using var lease = AcquireExisting(snapshot); }
                catch (Exception error) { observed = error; }
                Check(observed is not null && observed.GetType() == expectedType &&
                    (expectedHResult is null || observed.HResult == expectedHResult.Value), message);
            }

            var missingLeaseRoot = Path.Combine(root, "missing-existing-lease-root");
            var missingLeaseLocation = initial with { DatabaseDirectoryPath = missingLeaseRoot };
            RequireExistingFailure(missingLeaseLocation, typeof(DirectoryNotFoundException), null,
                "existing-only lease refuses a missing directory");
            Check(!Directory.Exists(missingLeaseRoot) && !File.Exists(Path.Combine(missingLeaseRoot, DatabaseLocations.RootLeaseFileName)),
                "existing-only refusal does not create a directory or lock");

            var existingLeaseRoot = Path.Combine(root, "existing-lease-root");
            Directory.CreateDirectory(existingLeaseRoot);
            var existingLeaseLocation = initial with { DatabaseDirectoryPath = existingLeaseRoot };
            var existingLeasePath = Path.Combine(existingLeaseRoot, DatabaseLocations.RootLeaseFileName);
            RequireExistingFailure(existingLeaseLocation, typeof(FileNotFoundException), null,
                "existing-only lease refuses an absent lock in an existing directory");
            Check(!File.Exists(existingLeasePath) && !File.Exists(existingLeaseLocation.DatabasePath) &&
                !File.Exists(existingLeaseLocation.EngineDatabasePath),
                "absent-lock refusal creates neither lock nor database files");
            byte[] preservedLeaseBytes = [0x43, 0x4c, 0x4b, 0x31];
            File.WriteAllBytes(existingLeasePath, preservedLeaseBytes);
            using (var held = AcquireExisting(existingLeaseLocation))
            {
                Check(held.Location == existingLeaseLocation, "existing-only lease retains the exact selected snapshot");
                RequireExistingFailure(existingLeaseLocation, typeof(IOException), unchecked((int)0x80070020),
                    "existing-only lease excludes a second holder");
            }
            Check(File.ReadAllBytes(existingLeasePath).SequenceEqual(preservedLeaseBytes),
                "existing-only custody preserves exact lock bytes");
            using (var reopened = AcquireExisting(existingLeaseLocation))
                Check(reopened.Location == existingLeaseLocation, "released existing-only lease can be reacquired");
            Check(File.ReadAllBytes(existingLeasePath).SequenceEqual(preservedLeaseBytes) &&
                !File.Exists(existingLeaseLocation.DatabasePath) && !File.Exists(existingLeaseLocation.EngineDatabasePath),
                "reacquisition preserves lock bytes and never opens or creates databases");

            var publicExistingRoot = Path.Combine(root, "public-existing-lease-root");
            Directory.CreateDirectory(publicExistingRoot);
            var publicExistingLocation = initial with { DatabaseDirectoryPath = publicExistingRoot };
            using (var held = DatabaseLocations.AcquireRootLease(publicExistingLocation))
                Check(held.Location == publicExistingLocation,
                    "the existing public lease still opens or creates its selected lock");
            Check(File.Exists(Path.Combine(publicExistingRoot, DatabaseLocations.RootLeaseFileName)),
                "the public lease still creates a missing lock in an existing directory");
            var publicCreatedRoot = Path.Combine(root, "public-created-lease-root");
            var publicCreatedLocation = initial with { DatabaseDirectoryPath = publicCreatedRoot };
            using (var held = DatabaseLocations.AcquireRootLease(publicCreatedLocation, createDirectory: true))
                Check(held.Location == publicCreatedLocation,
                    "the public create-directory option still admits a missing selected root");
            Check(Directory.Exists(publicCreatedRoot) &&
                File.Exists(Path.Combine(publicCreatedRoot, DatabaseLocations.RootLeaseFileName)),
                "the public create-directory option still creates its directory and lock");

            var original = new StateStore(data);
            _ = new EventJournal(original.EngineDatabasePath);
            original.Put("database-location-fixture", "sentinel", new Sentinel("original"));
            Directory.CreateDirectory(Path.Combine(data, "Engine"));
            var engineSelection = Path.Combine(data, "Engine", "selection.ini");
            File.WriteAllText(engineSelection, "fixture-package-selection-preserved");
            Directory.CreateDirectory(Path.Combine(data, "Instructions"));
            var legacyPrompt = Path.Combine(data, "Instructions", "SYSTEM.md");
            File.WriteAllText(legacyPrompt, "Synthetic original legacy instructions.");
            var preferences = Path.Combine(data, "retained-plugin-preferences.json");
            File.WriteAllText(preferences, "{\"fixture\":true}");
            SqliteConnection.ClearAllPools();
            var originalFiles = new[] { original.DatabasePath, original.EngineDatabasePath, engineSelection, legacyPrompt, preferences }
                .ToDictionary(path => path, Hash, StringComparer.Ordinal);

            var diagnostic = Path.Combine(root, "diagnostic");
            var selected = DatabaseLocationManagement.SelectOfflineForOwner(data, owner, diagnostic, "missing", "fresh");
            Check(selected.DatabaseDirectoryPath == diagnostic && selected.StorageState == "fresh-empty" &&
                !File.Exists(selected.DatabasePath) && !File.Exists(selected.EngineDatabasePath),
                "fresh selection writes only root selection and lease metadata, never database files");
            Check(originalFiles.All(file => Hash(file.Key) == file.Value), "fresh selection preserves original databases and non-database files");
            var location = DatabaseLocations.Resolve(data, owner);
            string? freshOwnership = null;
            using (var dataLease = new FileStream(Path.Combine(data, "service.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var rootLease = DatabaseLocations.AcquireRootLease(location))
            {
                var scratch = new StateStore(location);
                _ = new EventJournal(scratch.EngineDatabasePath);
                var completed = DatabaseLocationManagement.CompleteInitialization(rootLease, dataLease);
                Check(completed.InitializationCompleted && completed.Revision == location.Revision + 1,
                    "valid fresh pair completion is recorded outside SQLite under both owner leases");
                var ownership = scratch.Get<System.Text.Json.JsonElement>("remote-prepared-routes", "quarantine");
                Check(ownership.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    ownership.GetProperty("version").GetInt32() == 1 && ownership.GetProperty("entries").GetArrayLength() == 0,
                    "selected fresh creation retains transactional empty-ledger provenance");
                freshOwnership = ownership.GetRawText();
                Check(scratch.DirectoryPath == data && scratch.DatabaseDirectoryPath == diagnostic &&
                    scratch.DatabasePath != original.DatabasePath && scratch.EngineDatabasePath != original.EngineDatabasePath,
                    "StateStore separates stable data identity from both selected database paths");
                var prompts = new SystemInstructions(scratch);
                Check(prompts.Get("system").Content == SystemInstructions.DefaultContent &&
                    prompts.Get("lead").Content == SystemInstructions.CerebralContent &&
                    prompts.Get("helper").Content == SystemInstructions.AgentContent &&
                    prompts.Get("compactor").Content == SystemInstructions.CompactorContent,
                    "fresh diagnostic shared and role prompts use built-ins without reading legacy fallback files");
                scratch.Put("database-location-fixture", "sentinel", new Sentinel("diagnostic"));
                var prompt = prompts.Get("system");
                prompts.Save("Synthetic diagnostic override.", prompt.Sha256, "system");
                Refuse(() => { using var other = DatabaseLocations.AcquireRootLease(location); },
                    "a second selected-root lease is refused while the first generation owns it");
            }
            SqliteConnection.ClearAllPools();
            var restartedStatus = DatabaseLocationManagement.StatusOfflineForOwner(data, owner);
            selected = restartedStatus;
            var restarted = new StateStore(data);
            Check(restartedStatus.StorageState == "existing" && restartedStatus.ReadOnlyAdmitted &&
                restarted.Get<Sentinel>("database-location-fixture", "sentinel")?.Value == "diagnostic" &&
                new SystemInstructions(restarted).Get("system").Content == "Synthetic diagnostic override.",
                "admission=fresh permits its legitimate initialized pair on restart without resetting data");
            Check(restarted.Get<System.Text.Json.JsonElement>("remote-prepared-routes", "quarantine").GetRawText() == freshOwnership,
                "restart retains existing ownership bytes rather than issuing another fresh proof");
            Check(originalFiles.All(file => Hash(file.Key) == file.Value), "diagnostic work leaves original database and file bytes unchanged");
            var selectionPath = Path.Combine(data, DatabaseLocations.SelectionFileName);
            var exactSelection = File.ReadAllBytes(selectionPath);
            Refuse(() => DatabaseLocationManagement.SelectOfflineForOwner(data, owner, Path.Combine(root, "stale"), "missing", "fresh"),
                "stale expected-current CAS refuses before target creation");
            Check(!Directory.Exists(Path.Combine(root, "stale")) && File.ReadAllBytes(selectionPath).SequenceEqual(exactSelection),
                "CAS refusal preserves exact selection bytes");
            Refuse(() => DatabaseLocations.Resolve(data, "unadmitted-owner"), "selection is bound to the expected admitted owner");
            using (new FileStream(selectionPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Refuse(() => DatabaseLocations.Resolve(data, owner), "unreadable selection never falls back to legacy");
            var otherData = Path.Combine(root, "other-data"); Directory.CreateDirectory(otherData);
            File.WriteAllBytes(Path.Combine(otherData, DatabaseLocations.SelectionFileName), exactSelection);
            Refuse(() => DatabaseLocations.Resolve(otherData, owner), "copied selection cannot retarget another data identity");
            var orphan = Path.Combine(root, "orphan"); Directory.CreateDirectory(orphan);
            var orphanPath = Path.Combine(orphan, "engine.db-wal"); File.WriteAllBytes(orphanPath, [1, 2, 3]);
            Refuse(() => DatabaseLocationManagement.SelectOfflineForOwner(data, owner, orphan, selected.SelectionSha256, "fresh"),
                "fresh selection refuses orphan SQLite sidecars");
            Check(File.ReadAllBytes(orphanPath).SequenceEqual(new byte[] { 1, 2, 3 }) &&
                File.ReadAllBytes(selectionPath).SequenceEqual(exactSelection), "orphan refusal preserves artifact and original selection");
            var zero = Path.Combine(root, "zero"); Directory.CreateDirectory(zero);
            File.WriteAllBytes(Path.Combine(zero, "cerebral.db"), []); _ = new EventJournal(Path.Combine(zero, "engine.db"));
            Refuse(() => DatabaseLocationManagement.SelectOfflineForOwner(data, owner, zero, selected.SelectionSha256, "existing"),
                "read-only existing admission refuses a zero-byte main instead of initializing it");
            Check(new FileInfo(Path.Combine(zero, "cerebral.db")).Length == 0,
                "failed existing admission never initializes a zero-byte file");

            using (new FileStream(Path.Combine(data, "service.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Refuse(() => DatabaseLocationManagement.SelectOfflineForOwner(data, owner, Path.Combine(root, "online"), selected.SelectionSha256, "fresh"),
                    "online Worker/data custody prevents a selection change");
            Check(!Directory.Exists(Path.Combine(root, "online")), "offline gate precedes new-root creation");
            var back = DatabaseLocationManagement.SelectOfflineForOwner(data, owner, data, selected.SelectionSha256, "existing");
            Check(back.DatabaseDirectoryPath == data && back.ReadOnlyAdmitted && originalFiles.All(file => Hash(file.Key) == file.Value),
                "switch-back admits originals read-only without copying, merging or modifying their bytes");
            var restored = new StateStore(data);
            Check(restored.Get<Sentinel>("database-location-fixture", "sentinel")?.Value == "original" &&
                new SystemInstructions(restored).Get("system").Content == "Synthetic original legacy instructions.",
                "switch-back restores original database content and legacy prompt fallback");

            var beforePartial = DatabaseLocations.Resolve(data, owner);
            var partialRoot = Path.Combine(root, "partial");
            var partial = DatabaseLocationManagement.SelectOfflineForOwner(data, owner, partialRoot, beforePartial.SelectionSha256, "fresh");
            _ = new StateStore(DatabaseLocations.Resolve(data, owner)); // simulate exit before journal initialization
            SqliteConnection.ClearAllPools();
            Refuse(() => DatabaseLocationManagement.StatusOfflineForOwner(data, owner),
                "an interrupted explicit fresh pair is refused on restart, not silently completed");
            Check(!File.Exists(partial.EngineDatabasePath), "partial-pair refusal does not create workflow storage");
            _ = DatabaseLocationManagement.SelectOfflineForOwner(data, owner, data, partial.SelectionSha256, "existing");
            Check(File.Exists(partial.DatabasePath), "returning to originals preserves the interrupted diagnostic root");

            var beforeLoss = DatabaseLocations.Resolve(data, owner);
            _ = DatabaseLocationManagement.SelectOfflineForOwner(data, owner, Path.Combine(root, "lost"), beforeLoss.SelectionSha256, "fresh");
            var lost = DatabaseLocations.Resolve(data, owner);
            using (var dataLease = new FileStream(Path.Combine(data, "service.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var rootLease = DatabaseLocations.AcquireRootLease(lost))
            {
                var lostStore = new StateStore(lost); _ = new EventJournal(lostStore.EngineDatabasePath);
                lost = DatabaseLocationManagement.CompleteInitialization(rootLease, dataLease);
            }
            SqliteConnection.ClearAllPools();
            File.Delete(lost.DatabasePath); File.Delete(lost.EngineDatabasePath);
            Refuse(() => DatabaseLocationManagement.StatusOfflineForOwner(data, owner),
                "an initialized root whose entire DB pair disappeared is not treated as fresh again");
            Refuse(() => { _ = new StateStore(data); }, "StateStore cannot silently recreate a lost initialized selected pair");
            Check(!File.Exists(lost.DatabasePath) && !File.Exists(lost.EngineDatabasePath), "lost-pair refusal creates no database or fresh proof");
            _ = DatabaseLocationManagement.SelectOfflineForOwner(data, owner, data, lost.SelectionSha256, "existing");

            var raceToken = DatabaseLocations.Resolve(data, owner).SelectionSha256;
            using var ready = new Barrier(2);
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(index => Task.Run(() =>
            {
                ready.SignalAndWait();
                try { DatabaseLocationManagement.SelectOfflineForOwner(data, owner, Path.Combine(root, "race-" + index), raceToken, "fresh"); return true; }
                catch (Exception error) when (error is IOException or InvalidOperationException) { return false; }
            })));
            Check(outcomes.Count(success => success) == 1, "concurrent offline selectors have exactly one CAS/data-lease winner");
            var winner = DatabaseLocations.Resolve(data, owner);
            _ = DatabaseLocationManagement.SelectOfflineForOwner(data, owner, data, winner.SelectionSha256, "existing");
            var good = File.ReadAllBytes(selectionPath);
            var compact = System.Text.Json.Nodes.JsonNode.Parse(good)!.ToJsonString();
            foreach (var invalid in new[] { "{invalid", "{}", compact.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal),
                compact.Replace("\"version\":1", "\"version\":1,\"version\":1", StringComparison.Ordinal) })
            {
                File.WriteAllText(selectionPath, invalid);
                Refuse(() => DatabaseLocations.Resolve(data, owner), "malformed/unsupported/duplicate selections never fall back to legacy");
            }
            File.WriteAllBytes(selectionPath, good);
            Refuse(() => DatabaseLocations.ValidateDatabaseDirectory(data, root), "database root cannot be an ancestor of data identity");
            Refuse(() => DatabaseLocations.ValidateDatabaseDirectory(data, Path.Combine(data, "Engine", "database")),
                "database selection cannot overlap retained A/B Engine state");
            Refuse(() => DatabaseLocations.ValidateDatabaseDirectory(data, Path.Combine(root, "..", "escape")),
                "database selection rejects parent-traversal spelling before normalization");
            Check(File.ReadAllText(engineSelection) == "fixture-package-selection-preserved" &&
                File.ReadAllText(preferences) == "{\"fixture\":true}", "Engine selection and file-backed plugin preferences remain unchanged");
            var freshDefault = Path.Combine(root, "fresh-default"); Directory.CreateDirectory(Path.Combine(freshDefault, "Instructions"));
            File.WriteAllText(Path.Combine(freshDefault, "Instructions", "SYSTEM.md"), "Preserved synthetic legacy file.");
            _ = DatabaseLocationManagement.SelectOfflineForOwner(freshDefault, owner, freshDefault, "missing", "fresh");
            var defaultLocation = DatabaseLocations.Resolve(freshDefault, owner);
            using (var dataLease = new FileStream(Path.Combine(freshDefault, "service.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var rootLease = DatabaseLocations.AcquireRootLease(defaultLocation))
            {
                var initialDefault = new StateStore(defaultLocation); _ = new EventJournal(initialDefault.EngineDatabasePath);
                _ = DatabaseLocationManagement.CompleteInitialization(rootLease, dataLease);
            }
            SqliteConnection.ClearAllPools();
            var defaultStore = new StateStore(freshDefault);
            Check(new SystemInstructions(defaultStore).Get("system").Content == SystemInstructions.DefaultContent &&
                File.ReadAllText(Path.Combine(freshDefault, "Instructions", "SYSTEM.md")) == "Preserved synthetic legacy file.",
                "an explicitly fresh default-path selection also bypasses legacy prompts without modifying their files");
            var previousOut = Console.Out; var previousError = Console.Error;
            using var catalog = new StringWriter(); using var rejected = new StringWriter();
            try
            {
                Console.SetOut(catalog); Console.SetError(rejected);
                Check(await ManagementCommands.TryRunAsync(["manage", "help"]) == 0 &&
                    catalog.ToString().Contains("database-location-status", StringComparison.Ordinal) &&
                    catalog.ToString().Contains("--expected-selection-sha256", StringComparison.Ordinal),
                    "management help advertises the exact offline database routes");
                Check(await ManagementCommands.TryRunAsync(["manage", "database-location-status", "--data", data, "--owner", owner]) == 1,
                    "management rejects a caller-supplied owner option before owner/registry/database access");
                Check(await ManagementCommands.TryRunAsync(["manage", "database-location-select", "--data", data]) == 1 &&
                    await ManagementCommands.TryRunAsync(["manage", "database-location-status", "--data", data, "--data", data]) == 1,
                    "management rejects incomplete or duplicate database-location options before execution");
                var gateCalls = 0;
                Check(await ManagementCommands.TryRunWithAdmissionAsync(
                    ["manage", "database-location-status", "--data", data],
                    selected => { Check(selected == data, "management gate sees exact selected root"); gateCalls++; throw new RetainedGenerationEntryDeniedException(); },
                    () => throw new InvalidDataException("unexpected unknown route")) == 1 && gateCalls == 1,
                    "valid management request refuses before database status read");
                Check(await ManagementCommands.TryRunWithAdmissionAsync(
                    ["manage", "database-location-status", "--data", data, "--data", data],
                    _ => gateCalls++, null) == 1 && gateCalls == 1,
                    "invalid management request refuses before protected observation");
                var uncreated = Path.Combine(root, "prepare-user-data-uncreated");
                rejected.GetStringBuilder().Clear();
                Check(await ManagementCommands.TryRunWithAdmissionAsync(
                    ["manage", "prepare-user-data", "--directory", uncreated],
                    selected =>
                    {
                        Check(selected == uncreated, "preparation gate sees the exact selected directory");
                        gateCalls++;
                        throw new RetainedGenerationEntryDeniedException();
                    }, null) == 1 && gateCalls == 2 && !Directory.Exists(uncreated) &&
                    rejected.ToString().Contains("retained_generation_bridge_required", StringComparison.Ordinal),
                    "valid preparation refuses at the selected-data gate before directory birth or privileged effects");
                Check(await ManagementCommands.TryRunWithAdmissionAsync(
                    ["manage", "prepare-user-data", "--directory", uncreated, "--directory", uncreated],
                    _ => gateCalls++, null) == 1 && gateCalls == 2 && !Directory.Exists(uncreated),
                    "duplicate preparation option refuses before protected observation or directory birth");
                Check(await ManagementCommands.TryRunWithAdmissionAsync(
                    ["manage", "prepare-user-data"], _ => gateCalls++, null) == 1 &&
                    gateCalls == 2 && !Directory.Exists(uncreated),
                    "missing preparation directory refuses before protected observation or directory birth");
            }
            finally { Console.SetOut(previousOut); Console.SetError(previousError); }
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            try
            {
                SqliteConnection.ClearAllPools();
                if (!ScopedFilePolicy.IsWithin(root, parent) || !File.Exists(Path.Combine(root, Marker)) ||
                    File.ReadAllText(Path.Combine(root, Marker)) != Path.GetFileName(root))
                    throw new IOException("The private database fixture cleanup identity changed.");
                RejectTreeLinks(root);
                if (primary is null && physicalResult is { } retained)
                {
                    var coordinate = retained.RetainedQuarantinePath;
                    if (!ScopedFilePolicy.IsWithin(coordinate, root) ||
                        File.ReadAllText(Path.Combine(coordinate, ".retained-uncertain")) != Path.GetFileName(coordinate))
                        throw new IOException("The retained uncertain scratch coordinate changed.");
                    var retainedHostRoot = Path.GetDirectoryName(coordinate) ??
                        throw new IOException("The retained host fixture parent is absent.");
                    if (!ScopedFilePolicy.IsWithin(retainedHostRoot, root) ||
                        File.ReadAllText(Path.Combine(retainedHostRoot, ".host-physical-fixture")) !=
                            Path.GetFileName(retainedHostRoot))
                        throw new IOException("The retained host fixture marker changed.");
                    foreach (var entry in Directory.EnumerateFileSystemEntries(retainedHostRoot))
                    {
                        if (entry.Equals(coordinate, StringComparison.OrdinalIgnoreCase) ||
                            entry.Equals(Path.Combine(retainedHostRoot, ".host-physical-fixture"), StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                        else File.Delete(entry);
                    }
                    foreach (var entry in Directory.EnumerateFileSystemEntries(root))
                    {
                        if (entry.Equals(Path.Combine(root, Marker), StringComparison.OrdinalIgnoreCase) ||
                            entry.Equals(retainedHostRoot, StringComparison.OrdinalIgnoreCase)) continue;
                        if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                        else File.Delete(entry);
                    }
                    Console.WriteLine($"Retained uncertain host fixture: {coordinate}");
                }
                else if (primary is null) Directory.Delete(root, recursive: true);
            }
            catch (Exception cleanup)
            {
                if (primary is not null)
                    throw new AggregateException("Database fixture and cleanup both failed.", primary, cleanup);
                throw;
            }
        }
        Console.WriteLine($"Database-location checks passed ({checks}; private scratch SQLite/files, no installed database, registry, model or UI actions).");
        return checks;
    }

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static void RejectTreeLinks(string directory)
    {
        ScopedFilePolicy.RejectLinks(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            ScopedFilePolicy.RejectLinks(entry);
            if (Directory.Exists(entry)) RejectTreeLinks(entry);
        }
    }
}
