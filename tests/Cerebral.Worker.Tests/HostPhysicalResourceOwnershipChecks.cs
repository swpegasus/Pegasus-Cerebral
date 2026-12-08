using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Reflection;
using Cerebral.Core;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Worker.Tests;

/// <summary>Owned Windows files and original tasks only; no SQLite or plugin load.</summary>
internal static class HostPhysicalResourceOwnershipChecks
{
    internal sealed record Result(int Checks, string RetainedQuarantinePath);
    private sealed class PendingCallback(Task task)
    {
        internal Task Invoke(HostPhysicalResourceOwnership.Operation _) => task;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference StartDroppedCaller(HostPhysicalResourceOwnership registry,
        HostPhysicalResourceOwnership.Owner owner, HostPhysicalResourceCustody selected, Task original)
    {
        var target = new PendingCallback(original);
        _ = registry.RunAsync(owner, selected, "host-profile", "pool-lost", [], target.Invoke);
        return new WeakReference(target);
    }

    internal static async Task<Result> RunAsync(string fixtureParent)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var parent = Path.GetFullPath(fixtureParent);
        var root = Path.Combine(parent, "host-physical-" + Guid.NewGuid().ToString("N"));
        var quarantineRoot = Path.Combine(root, "retained-uncertain");
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, ".host-physical-fixture");
        File.WriteAllText(marker, Path.GetFileName(root));
        var registry = HostPhysicalResourceOwnership.Shared;
        var owners = new List<HostPhysicalResourceOwnership.Owner>();
        var outstanding = new List<TaskCompletionSource>();
        var checks = 0;
        void Check(bool yes, string reason)
        { if (!yes) throw new InvalidOperationException(reason); checks++; }
        void Refuse<T>(Action action, string reason) where T : Exception
        {
            Exception? error = null;
            try { action(); } catch (Exception observed) { error = observed; }
            Check(error?.GetType() == typeof(T), reason);
        }
        static async Task RequireMilestoneAsync(Task milestone, Task original, string phase)
        {
            var first = await Task.WhenAny(milestone, original);
            if (ReferenceEquals(first, original))
            {
                await original; // Preserve the exact original failure or cancellation.
                throw new InvalidOperationException($"The creator completed before {phase}.");
            }
            await milestone;
            if (original.IsCompleted)
            {
                await original;
                throw new InvalidOperationException($"The creator completed prematurely at {phase}.");
            }
        }
        HostPhysicalResourceOwnership.Owner Owner(string name,
            HostPhysicalResourceOwnership.CoownerGroup? group = null)
        {
            var owner = registry.RegisterHostOwner("owned-physical-fixture", name, group);
            owners.Add(owner);
            return owner;
        }
        static HostPhysicalResourceCustody Existing(string path) =>
            HostPhysicalResourceCustody.OpenExistingFile(path);
        static HostPhysicalResourceCustody Missing(string parentPath, string leaf) =>
            HostPhysicalResourceCustody.ObserveMissingLeaf(parentPath, leaf);
        async Task Settle(HostPhysicalResourceOwnership.Owner owner)
        {
            var close = registry.BeginClose(owner);
            await close.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var final in close.RetireOwner()) final.FinalizeNative();
            owners.Remove(owner);
        }

        Exception? primary = null;
        try
        {
            var data = Path.Combine(root, "Data");
            var project = Path.Combine(data, "Projects");
            Directory.CreateDirectory(project);
            var emptyDirectory = Path.Combine(project, "EmptyHeld");
            var renamedDirectory = Path.Combine(project, "EmptyRenamed");
            Directory.CreateDirectory(emptyDirectory);
            HostPhysicalResourceCustody.PhysicalId emptyIdentity;
            using (var heldDirectory = HostPhysicalResourceCustody.OpenExistingDirectory(emptyDirectory))
            {
                emptyIdentity = heldDirectory.Identity;
                heldDirectory.RequireHeld();
                Check(emptyIdentity != default && Directory.Exists(emptyDirectory),
                    "an existing empty directory has a held native identity without new birth");
                Exception? renameFailure = null;
                try { Directory.Move(emptyDirectory, renamedDirectory); }
                catch (Exception error) { renameFailure = error; }
                if (Directory.Exists(renamedDirectory))
                    Refuse<IOException>(() => heldDirectory.RequireHeld(),
                        "a moved held directory cannot silently retain its old selected path");
                else
                {
                    Check((renameFailure is IOException or UnauthorizedAccessException) &&
                        Directory.Exists(emptyDirectory),
                        "the held parent namespace refuses substitution while the lease is live");
                    heldDirectory.RequireHeld();
                }
            }
            if (!Directory.Exists(renamedDirectory)) Directory.Move(emptyDirectory, renamedDirectory);
            using (var reacquired = HostPhysicalResourceCustody.OpenExistingDirectory(renamedDirectory))
                Check(reacquired.Identity == emptyIdentity,
                    "postrelease reacquisition reads the moved directory's actual identity");

            var passivePath = Path.Combine(project, "Passive Missing");
            using (var passive = HostPhysicalResourceCustody.ObserveMissingDirectory(project, "Passive Missing"))
            {
                passive.RequireStillMissing();
                Check(passive.ParentIdentity != default && passive.ExactPath == passivePath &&
                    !Directory.Exists(passivePath),
                    "a missing-directory observation holds a real parent without creating a directory");
            }
            Check(!Directory.Exists(passivePath), "disposing a passive observation causes no directory birth");
            using (var appeared = HostPhysicalResourceCustody.ObserveMissingDirectory(project, "Appeared Directory"))
            {
                Directory.CreateDirectory(appeared.ExactPath);
                Refuse<IOException>(() => appeared.RequireStillMissing(),
                    "an appeared directory cannot satisfy the old missing observation");
                Refuse<IOException>(() => appeared.CreateOnce(),
                    "an appeared directory cannot be adopted by the exclusive creator");
                Refuse<InvalidOperationException>(() => appeared.CreateOnce(),
                    "a refused creation attempt cannot be retried");
            }
            using (var appearedFile = HostPhysicalResourceCustody.ObserveMissingDirectory(project, "Appeared File"))
            {
                File.WriteAllBytes(appearedFile.ExactPath, [3]);
                Refuse<IOException>(() => appearedFile.CreateOnce(),
                    "an appeared file is not a missing directory and cannot be adopted");
            }
            using (var parentDirectory = HostPhysicalResourceCustody.OpenExistingDirectory(project))
            using (var first = parentDirectory.ObserveMissingChild("Library α"))
            using (var second = parentDirectory.ObserveMissingChild("Library α"))
            {
                var selectedParent = first.ParentIdentity;
                Check(selectedParent == parentDirectory.Identity && !Directory.Exists(first.ExactPath),
                    "two passive observations bind one held parent and do not create the child");
                using (var createdDirectory = first.CreateOnce())
                {
                    createdDirectory.RequireHeld();
                    using (var independent = HostPhysicalResourceCustody.OpenExistingDirectory(first.ExactPath))
                        Check(independent.Identity == createdDirectory.Identity &&
                            createdDirectory.Identity != default,
                            "the exclusive creator returns and retains the actual newly created handle identity");
                    Refuse<IOException>(() => second.CreateOnce(),
                        "the second creator cannot adopt the first creator's directory");
                    Refuse<InvalidOperationException>(() => second.CreateOnce(),
                        "the losing creator is consumed after its one attempt");
                    Refuse<InvalidOperationException>(() => first.CreateOnce(),
                        "the successful creator cannot repeat its effect");
                    using (var nested = createdDirectory.ObserveMissingChild("Model β"))
                    using (var nestedCreated = nested.CreateOnce())
                    {
                        nestedCreated.RequireHeld();
                        Check(nested.ParentIdentity == createdDirectory.Identity &&
                            nestedCreated.Identity != createdDirectory.Identity &&
                            Directory.Exists(nestedCreated.ExactPath),
                            "nested creation advances one held parent and one Unicode child at a time");
                    }
                }
            }
            // Root plus at most five child observations/leases, then reopen, leaf,
            // and an unexpected native-prefix return: fourteen owned objects.
            var longObjects = new IDisposable?[14];
            var longErrors = new List<Exception>(longObjects.Length + 1);
            var longObjectCount = 0;
            int ReserveLongSlot()
            {
                if (longObjectCount >= longObjects.Length)
                    throw new InvalidOperationException("The owned long-path custody bound was exceeded.");
                return longObjectCount++;
            }
            Exception? longPrimary = null;
            try
            {
                var parentSlot = ReserveLongSlot();
                longObjects[parentSlot] = HostPhysicalResourceCustody.OpenExistingDirectory(project);
                var longParent = (HostPhysicalResourceCustody.HeldDirectory)longObjects[parentSlot]!;
                var longPath = longParent.ExactPath;
                for (var index = 0; longPath.Length <= 300; index++)
                {
                    if (index >= 5) throw new InvalidOperationException("The owned native path chain did not reach the long-path boundary.");
                    var observationSlot = ReserveLongSlot();
                    longObjects[observationSlot] = longParent.ObserveMissingChild("Native" + index + new string('x', 64));
                    var longChildObservation = (HostPhysicalResourceCustody.HeldDirectory.MissingDirectory)longObjects[observationSlot]!;
                    var createdSlot = ReserveLongSlot();
                    longObjects[createdSlot] = longChildObservation.CreateOnce();
                    var longCreatedDirectory = (HostPhysicalResourceCustody.HeldDirectory)longObjects[createdSlot]!;
                    longParent = longCreatedDirectory;
                    longPath = longCreatedDirectory.ExactPath;
                }
                Check(longPath.Length > 260 && longPath.Length + 1 + "ProgrammingProject.db".Length <= 2048 &&
                    CanonicalLocalPathValidation.CanonicalLocalPath(longPath, directory: true) == longPath,
                    "the held native chain has a bounded ordinary canonical long path");
                var reopenedSlot = ReserveLongSlot();
                longObjects[reopenedSlot] = HostPhysicalResourceCustody.OpenExistingDirectory(longPath);
                var reopened = (HostPhysicalResourceCustody.HeldDirectory)longObjects[reopenedSlot]!;
                reopened.RequireHeld();
                Check(reopened.Identity == longParent.Identity,
                    "a long ordinary path reopens the same held directory identity");
                const string leaf = "ProgrammingProject.db";
                var missingSlot = ReserveLongSlot();
                longObjects[missingSlot] = HostPhysicalResourceCustody.ObserveMissingLeaf(longPath, leaf);
                var missing = (HostPhysicalResourceCustody)longObjects[missingSlot]!;
                missing.RequireHeld(); missing.RequireStillAbsent();
                Check(missing.FileId is null && missing.Slot.Parent == reopened.Identity &&
                    missing.ExactPath == Path.Combine(longPath, leaf) &&
                    !missing.ExactPath.StartsWith(@"\\?\", StringComparison.Ordinal),
                    "long-path missing-leaf custody retains the actual parent without birth or native spelling escape");
                Refuse<InvalidDataException>(() =>
                {
                    var unexpectedSlot = ReserveLongSlot();
                    longObjects[unexpectedSlot] = HostPhysicalResourceCustody.OpenExistingDirectory(@"\\?\" + longPath);
                }, "caller-supplied native spelling remains outside the ordinary canonical path contract");
            }
            catch (Exception error) { longPrimary = error; }
            if (longPrimary is not null) longErrors.Add(longPrimary);
            for (var index = longObjectCount - 1; index >= 0; index--)
            {
                if (longObjects[index] is not { } owned) continue;
                try { owned.Dispose(); } catch (Exception error) { longErrors.Add(error); }
            }
            if (longErrors.Count > 1)
                throw new AggregateException("Owned long-path custody cleanup was not confirmed.", longErrors);
            if (longErrors.Count == 1) ExceptionDispatchInfo.Capture(longErrors[0]).Throw();
            var appPath = Path.Combine(data, "application.db");
            var childPath = Path.Combine(project, "programming.db");
            File.WriteAllBytes(appPath, [1, 2, 3]);
            File.WriteAllBytes(childPath, [4, 5, 6]);
            var group = registry.IssueCoownerGroup();
            var a = Owner("a", group);
            var b = Owner("b", group);
            var app = Existing(appPath);
            registry.Bind(a, app);
            var alias = Existing(appPath.ToUpperInvariant());
            Check(alias.FileId == app.FileId && alias.Slot == app.Slot,
                "case aliases share one actual held file and parent slot");
            registry.Bind(b, alias);
            var outsider = Owner("outsider");
            var unshared = Existing(appPath);
            Refuse<InvalidOperationException>(() => registry.Bind(outsider, unshared),
                "uncoordinated coownership is refused");
            unshared.Dispose();
            var child = Owner("child");
            var distinct = Existing(childPath);
            registry.Bind(child, distinct);
            Check(distinct.FileId != app.FileId && distinct.Slot != app.Slot,
                "shared ancestors do not make distinct database leaves exclusive");

            var future = Missing(project, "future.db");
            var reserved = Owner("reserved");
            registry.Bind(reserved, future);
            Check(future.FileId is null && !File.Exists(future.ExactPath),
                "missing leaf admission holds a native parent without creating a file");
            var duplicateSlot = Missing(project, "FUTURE.DB");
            var duplicateOwner = Owner("duplicate");
            Refuse<InvalidOperationException>(() => registry.Bind(duplicateOwner, duplicateSlot),
                "one native creation slot cannot be independently acquired");
            duplicateSlot.Dispose();
            Refuse<InvalidDataException>(() => Missing(project, "../escape.db"),
                "creation-leaf traversal is refused");
            var hard = Path.Combine(root, "hard.db");
            var hardAlias = Path.Combine(root, "hard-alias.db");
            File.WriteAllBytes(hard, [7]);
            if (!CreateHardLink(hardAlias, hard, IntPtr.Zero))
                throw new IOException("The owned hard-link control could not be prepared.");
            Refuse<IOException>(() => { using var rejected = Existing(hard); },
                "a multiply linked file cannot receive native custody");
            File.Delete(hardAlias);
            File.Delete(hard);

            var aOriginal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var aNested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var aEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startNested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var nestedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bOriginal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            outstanding.AddRange([aOriginal, aNested, aEntered, startNested, nestedEntered, bOriginal]);
            var aWork = registry.RunAsync(a, app, "host-profile", "pool-a", ["session"],
                async operation =>
                {
                    aEntered.SetResult();
                    await startNested.Task;
                    _ = operation.RunNestedAsync("session", async _ => await aNested.Task);
                    nestedEntered.SetResult();
                    await aOriginal.Task;
                });
            await aEntered.Task;
            var bWork = registry.RunAsync(b, alias, "host-profile", "pool-b", [],
                _ => bOriginal.Task);
            var aClose = registry.BeginClose(a);
            Check(ReferenceEquals(aClose, registry.BeginClose(a)) &&
                registry.StateOf(a) == HostPhysicalResourceOwnership.OwnerState.Closing,
                "close is idempotent and rejects new owner work");
            Refuse<InvalidOperationException>(() => registry.RunAsync(a, app, "host-profile", "pool-a",
                [], _ => Task.CompletedTask), "a closing owner cannot admit a fresh operation");
            using (var cancel = new CancellationTokenSource())
            {
                cancel.Cancel();
                try { await aClose.DrainAsync(cancel.Token); throw new InvalidOperationException("Canceled close was admitted."); }
                catch (OperationCanceledException) { }
            }
            Check(registry.ActiveCount(a) == 1, "canceling a waiter does not retire an original");
            startNested.SetResult();
            await nestedEntered.Task;
            Check(registry.ActiveCount(a) == 2, "declared nested work is counted during close");
            aOriginal.SetResult();
            await aWork;
            Check(registry.ActiveCount(a) == 1 && !aClose.DrainAsync().IsCompleted,
                "outer completion does not retire a live nested original");
            aNested.SetResult();
            await aClose.DrainAsync();
            Check(aClose.RetireOwner().Count == 0 &&
                registry.StateOf(a) == HostPhysicalResourceOwnership.OwnerState.Retired &&
                registry.ActiveCount(b) == 1,
                "A retires while B remains active and physical custody remains shared");
            owners.Remove(a);
            var c = Owner("c", group);
            var cFile = Existing(appPath);
            registry.Bind(c, cFile);
            await registry.RunAsync(c, cFile, "host-profile", "pool-c", [],
                _ => Task.CompletedTask);
            var cClose = registry.BeginClose(c);
            await cClose.DrainAsync();
            Check(cClose.RetireOwner().Count == 0 &&
                registry.StateOf(a) == HostPhysicalResourceOwnership.OwnerState.Retired &&
                registry.ActiveCount(b) == 1,
                "same-group C can join live B after A retired without rewriting A's close");
            owners.Remove(c);
            var graphType = typeof(HostPhysicalResourceOwnership);
            var graphFlags = BindingFlags.NonPublic | BindingFlags.Instance;
            var graphOwnersField = graphType.GetField("owners", graphFlags);
            var graphResourcesField = graphType.GetField("resources", graphFlags);
            var graphGateField = graphType.GetField("gate", graphFlags);
            Check(graphOwnersField?.FieldType == typeof(List<HostPhysicalResourceOwnership.Owner>) &&
                graphResourcesField?.FieldType == typeof(List<HostPhysicalResourceOwnership.Resource>) &&
                graphGateField?.FieldType == typeof(object),
                "the bounded graph inspection uses exact host registry field types");
            var graphGate = graphGateField?.GetValue(registry) ??
                throw new InvalidOperationException("The host ownership gate is absent.");
            (int Owners, int Resources) GraphCounts()
            {
                lock (graphGate)
                {
                    var registered = (List<HostPhysicalResourceOwnership.Owner>)(graphOwnersField?.GetValue(registry)
                        ?? throw new InvalidOperationException("The owner graph is absent."));
                    var physical = (List<HostPhysicalResourceOwnership.Resource>)(graphResourcesField?.GetValue(registry)
                        ?? throw new InvalidOperationException("The resource graph is absent."));
                    return (registered.Count, physical.Count);
                }
            }
            var sharedRecord = b.Resources.Single();
            var stableGraph = GraphCounts();
            var selectedPath = Path.Combine(project, "checked-existing.db");
            File.WriteAllBytes(selectedPath, [11, 12]);
            var selectedGroup = registry.IssueCoownerGroup();
            var selectedOwner = Owner("selected-first", selectedGroup);
            var unboundGraph = GraphCounts();
            using (var externalBlocker = new FileStream(selectedPath, FileMode.Open,
                       FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                var callerHeld = Existing(selectedPath);
                Exception? refusal = null;
                Exception? primaryRefusal = null;
                try
                {
                    try { registry.BindSelectedExisting(selectedOwner, callerHeld); }
                    catch (Exception error) { refusal = error; }
                    Check(refusal is HostPhysicalResourceOwnership.ExistingFileUnavailableException
                            { InnerException: IOException { InnerException: System.ComponentModel.Win32Exception native } } &&
                          native.NativeErrorCode == 32,
                        "a held incompatible data handle causes the exact native sharing refusal before first binding");
                    callerHeld.RequireHeld();
                    Check(GraphCounts() == unboundGraph && selectedOwner.Resources.Count == 0 &&
                        registry.StateOf(selectedOwner) == HostPhysicalResourceOwnership.OwnerState.Open,
                        "failed first-file proof leaves the registry graph, owner state and caller custody unchanged");
                }
                catch (Exception error) { primaryRefusal = error; throw; }
                finally
                {
                    if (selectedOwner.Resources.Count == 0)
                        try { callerHeld.Dispose(); }
                        catch (Exception cleanup)
                        {
                            if (primaryRefusal is not null) throw new AggregateException(primaryRefusal, cleanup);
                            throw;
                        }
                }
            }
            var selectedFile = Existing(selectedPath);
            try { registry.BindSelectedExisting(selectedOwner, selectedFile); }
            catch (Exception selectedBindFailure)
            {
                try { selectedFile.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(selectedBindFailure, cleanup); }
                throw;
            }
            Check(selectedOwner.Resources.Count == 1 && GraphCounts().Resources == unboundGraph.Resources + 1,
                "releasing the external blocker permits the same registered owner to bind the held file");
            var peerBlockerHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePeerBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            outstanding.AddRange([peerBlockerHeld, releasePeerBlocker]);
            var selectedOriginal = registry.RunAsync(selectedOwner, selectedFile, "host-profile", "pool-selected", [],
                async _ =>
                {
                    using var dataHandle = new FileStream(selectedPath, FileMode.Open,
                        FileAccess.ReadWrite, FileShare.ReadWrite);
                    peerBlockerHeld.SetResult();
                    await releasePeerBlocker.Task;
                });
            await RequireMilestoneAsync(peerBlockerHeld.Task, selectedOriginal, "the live peer data handle");
            var selectedPeer = Owner("selected-peer", selectedGroup);
            var peerFile = Existing(selectedPath);
            Exception? peerPrimary = null;
            try
            {
                Exception? peerProbe = null;
                try { HostPhysicalResourceCustody.ProbeExclusiveExisting(peerFile); }
                catch (Exception error) { peerProbe = error; }
                Check(peerProbe is IOException { InnerException: System.ComponentModel.Win32Exception blocked } &&
                    blocked.NativeErrorCode == 32,
                    "the live peer data handle really prevents a share-none probe");
                registry.BindSelectedExisting(selectedPeer, peerFile);
            }
            catch (Exception error) { peerPrimary = error; throw; }
            finally
            {
                if (selectedPeer.Resources.Count == 0)
                    try { peerFile.Dispose(); }
                    catch (Exception cleanup)
                    {
                        if (peerPrimary is not null) throw new AggregateException(peerPrimary, cleanup);
                        throw;
                    }
            }
            Check(ReferenceEquals(selectedPeer.Resources.Single(), selectedOwner.Resources.Single()) &&
                peerFile.FileId == selectedFile.FileId,
                "a verified live same-group peer joins the original physical file without a share-none probe");
            await registry.RunAsync(selectedPeer, peerFile, "host-profile", "pool-selected-peer", [],
                _ => Task.CompletedTask);
            await Settle(selectedPeer);
            Check(selectedOwner.Resources.Single().PoolKeys.SetEquals(["pool-selected", "pool-selected-peer"]) &&
                selectedPeer.Resources.Count == 0,
                "non-last selected peer retirement preserves both exact pool keys with the live first owner");
            releasePeerBlocker.SetResult();
            await selectedOriginal;
            await Settle(selectedOwner);
            Check(GraphCounts() == stableGraph && File.ReadAllBytes(selectedPath).SequenceEqual(new byte[] { 11, 12 }),
                "the recovered first owner and admitted peer drain, finalize and preserve owned file bytes");
            for (var index = 0; index < 4; index++)
            {
                var transient = Owner("transient-" + index, group);
                var transientFile = Existing(appPath);
                registry.Bind(transient, transientFile);
                await registry.RunAsync(transient, transientFile, "host-profile", "pool-transient-" + index,
                    [], _ => Task.CompletedTask);
                var transientClose = registry.BeginClose(transient);
                await transientClose.DrainAsync();
                Check(transientClose.RetireOwner().Count == 0,
                    "a live B permits each short-lived coowner to detach without final proof");
                owners.Remove(transient);
                alias.RequireHeld();
                Check(GraphCounts() == stableGraph && transient.Resources.Count == 0 &&
                    !sharedRecord.Members.Contains(transient) &&
                    !sharedRecord.Observations.ContainsKey(transient) &&
                    !sharedRecord.Custody.Contains(transientFile) &&
                    sharedRecord.Members.SetEquals([b]) && sharedRecord.Custody.Count == 1 &&
                    registry.ActiveCount(b) == 1,
                    "repeated A scopes leave no owner or native observation in B's live graph");
            }
            bOriginal.SetResult();
            await bWork;
            var bClose = registry.BeginClose(b);
            await bClose.DrainAsync();
            var last = bClose.RetireOwner();
            Check(last.Count == 1 && last[0].ExactPoolKeys.SequenceEqual(new[] {
                "pool-a", "pool-b", "pool-c", "pool-transient-0", "pool-transient-1",
                "pool-transient-2", "pool-transient-3" }),
                "last physical coowner receives all actual pool keys once every original drains");
            last[0].FinalizeNative();
            owners.Remove(b);
            Check(!File.Exists(Path.Combine(project, "future.db")) &&
                File.ReadAllBytes(appPath).SequenceEqual(new byte[] { 1, 2, 3 }),
                "exclusive native finalization changes no database bytes or absent leaf");

            var racePath = Path.Combine(data, "retire-bind-race.db");
            File.WriteAllBytes(racePath, [7]);
            var raceGroup = registry.IssueCoownerGroup();
            var raceRetiring = Owner("retire-bind-owner", raceGroup);
            var retireRaceFile = Existing(racePath);
            registry.Bind(raceRetiring, retireRaceFile);
            var raceJoining = Owner("retire-bind-joiner", raceGroup);
            var joiningFile = Existing(racePath);
            var retireRaceStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            outstanding.Add(retireRaceStart);
            var retirement = Task.Run(async () =>
            {
                await retireRaceStart.Task;
                var close = registry.BeginClose(raceRetiring);
                await close.DrainAsync();
                return close.RetireOwner();
            });
            var joining = Task.Run(async () =>
            {
                await retireRaceStart.Task;
                try { registry.Bind(raceJoining, joiningFile); return true; }
                catch (InvalidOperationException) { return false; }
            });
            retireRaceStart.SetResult();
            await Task.WhenAll(retirement, joining); // Settle both originals before any fixture cleanup.
            var raceTickets = await retirement;
            var joined = await joining;
            Check(joined ? raceTickets.Count == 0 : raceTickets.Count == 1,
                "retirement and fresh binding choose one native ownership order under the same gate");
            if (joined)
            {
                owners.Remove(raceRetiring);
                await Settle(raceJoining);
            }
            else
            {
                joiningFile.Dispose();
                raceTickets[0].FinalizeNative();
                owners.Remove(raceRetiring);
                await Settle(raceJoining);
            }
            Check(File.ReadAllBytes(racePath).SequenceEqual(new byte[] { 7 }),
                "both retirement orders preserve the raced resource bytes");

            var creatorCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var creatorHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowPromotion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var promotionObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            outstanding.AddRange([creatorCompletion, creatorHeld, allowPromotion, promotionObserved]);
            var created = registry.RunAsync(reserved, future, "host-profile", "pool-new", [],
                async operation =>
                {
                    using var creator = new FileStream(future.ExactPath, FileMode.CreateNew,
                        FileAccess.ReadWrite, FileShare.ReadWrite);
                    creator.WriteByte(9);
                    creatorHeld.SetResult();
                    await allowPromotion.Task;
                    var promoted = registry.PromoteCreatedFile(operation, future, creator.SafeFileHandle);
                    Check(promoted.FileId is not null && promoted.Slot == future.Slot,
                        "the live creator handle and independent held observation bind one exact file during close");
                    promotionObserved.SetResult();
                    await creatorCompletion.Task;
                });
            await RequireMilestoneAsync(creatorHeld.Task, created, "the held creator milestone");
            var creatingClose = registry.BeginClose(reserved);
            Check(registry.ActiveCount(reserved) == 1 &&
                registry.StateOf(reserved) == HostPhysicalResourceOwnership.OwnerState.Closing,
                "the creator remains counted while close begins before promotion");
            allowPromotion.SetResult();
            await RequireMilestoneAsync(promotionObserved.Task, created, "the promotion milestone");
            creatorCompletion.SetResult();
            await created;
            await creatingClose.DrainAsync();
            foreach (var final in creatingClose.RetireOwner()) final.FinalizeNative();
            owners.Remove(reserved);
            Check(File.ReadAllBytes(future.ExactPath).SequenceEqual(new byte[] { 9 }),
                "native promotion does not change the created file's content");

            await Settle(child);

            var lost = Owner("lost");
            var lostFile = Existing(childPath);
            registry.Bind(lost, lostFile);
            var lostOriginal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            outstanding.Add(lostOriginal);
            var weakTarget = StartDroppedCaller(registry, lost, lostFile, lostOriginal.Task);
            var ownerType = typeof(HostPhysicalResourceOwnership);
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var operationsField = ownerType.GetField("operations", flags);
            var gateField = ownerType.GetField("gate", flags);
            Check(operationsField?.FieldType == typeof(Dictionary<long, HostPhysicalResourceOwnership.Operation>) &&
                gateField?.FieldType == typeof(object),
                "the fixed registry original-task inspection has exact field types");
            var stableGate = gateField?.GetValue(registry) ?? throw new InvalidOperationException("The host registry gate is absent.");
            HostPhysicalResourceOwnership.Operation heldOriginal;
            lock (stableGate)
            {
                var operations = (Dictionary<long, HostPhysicalResourceOwnership.Operation>)(operationsField?.GetValue(registry)
                    ?? throw new InvalidOperationException("The registered original-task dictionary is absent."));
                heldOriginal = operations.Values.Single(value => ReferenceEquals(value.Owner, lost));
                Check(ReferenceEquals(heldOriginal.Original, lostOriginal.Task) &&
                    ReferenceEquals(heldOriginal.Callback?.Target, weakTarget.Target),
                    "one live registry entry strongly retains the exact original Task and dropped-caller callback");
            }
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            Check(weakTarget.IsAlive, "the registered callback target survives bounded collection while its original is pending");
            var lostClose = registry.BeginClose(lost);
            Check(!lostClose.DrainAsync().IsCompleted && registry.ActiveCount(lost) == 1,
                "the registry strongly retains a dropped-caller original");
            lostOriginal.SetResult();
            await lostClose.DrainAsync();
            Check(heldOriginal.Completed && heldOriginal.Original is null && heldOriginal.Callback is null &&
                heldOriginal.Completion.Task.IsCompleted,
                "terminal registry cleanup clears original and callback references after completion publication");
            foreach (var final in lostClose.RetireOwner()) final.FinalizeNative();
            owners.Remove(lost);

            var depthOwner = Owner("depth");
            var depthFile = Existing(childPath);
            registry.Bind(depthOwner, depthFile);
            Task Descend(HostPhysicalResourceOwnership.Operation current)
            {
                if (current.Depth == 8)
                {
                    Refuse<InvalidOperationException>(() =>
                        current.RunNestedAsync("child", Descend),
                        "a real ninth nested level is refused");
                    return Task.CompletedTask;
                }
                return current.RunNestedAsync("child", Descend);
            }
            await registry.RunAsync(depthOwner, depthFile, "host-profile", "pool-depth",
                ["child"], Descend);
            await Settle(depthOwner);

            var reentrant = Owner("reentrant");
            var reentrantFile = Existing(childPath);
            registry.Bind(reentrant, reentrantFile);
            await registry.RunAsync(reentrant, reentrantFile, "host-profile", "pool-reentrant",
                [], _ =>
                {
                    Refuse<InvalidOperationException>(() => registry.BeginClose(reentrant),
                        "a live neutral operation token refuses its own BeginClose");
                    Check(registry.StateOf(reentrant) == HostPhysicalResourceOwnership.OwnerState.Open,
                        "reentrant denial precedes owner state mutation");
                    return Task.CompletedTask;
                });
            await Settle(reentrant);
            var racer = Owner("racer");
            var raceFile = Existing(childPath);
            registry.Bind(racer, raceFile);
            var raceStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var raceOriginal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            outstanding.AddRange([raceStart, raceOriginal]);
            var raceAdmission = Task.Run(async () =>
            {
                await raceStart.Task;
                try
                {
                    await registry.RunAsync(racer, raceFile, "host-profile", "pool-race", [],
                        _ => raceOriginal.Task);
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            });
            var raceClose = Task.Run(async () => { await raceStart.Task; return registry.BeginClose(racer); });
            raceStart.SetResult();
            var raceTicket = await raceClose;
            raceOriginal.SetResult();
            _ = await raceAdmission;
            await raceTicket.DrainAsync();
            Check(registry.ActiveCount(racer) == 0,
                "an open-versus-close race either joins its admitted original or refuses before callback");
            foreach (var final in raceTicket.RetireOwner()) final.FinalizeNative();
            owners.Remove(racer);
            await Settle(outsider);
            await Settle(duplicateOwner);

            // A deliberately failed native/provider close retains its OWN marked scratch
            // namespace until the isolated test process exits. No force release is exposed.
            Directory.CreateDirectory(quarantineRoot);
            File.WriteAllText(Path.Combine(quarantineRoot, ".retained-uncertain"), Path.GetFileName(quarantineRoot));
            var uncertainPath = Path.Combine(quarantineRoot, "uncertain.db");
            File.WriteAllBytes(uncertainPath, [8]);
            var uncertainGroup = registry.IssueCoownerGroup();
            var retiredPeer = registry.RegisterHostOwner("owned-physical-fixture", "retired-peer", uncertainGroup);
            var retiredPeerFile = Existing(uncertainPath);
            registry.Bind(retiredPeer, retiredPeerFile);
            var uncertain = registry.RegisterHostOwner("owned-physical-fixture", "uncertain", uncertainGroup);
            var uncertainFile = Existing(uncertainPath);
            registry.Bind(uncertain, uncertainFile);
            var retiredPeerClose = registry.BeginClose(retiredPeer);
            await retiredPeerClose.DrainAsync();
            Check(retiredPeerClose.RetireOwner().Count == 0 &&
                registry.StateOf(retiredPeer) == HostPhysicalResourceOwnership.OwnerState.Retired,
                "a peer retires before a later coowner's uncertain close");
            var uncertainClose = registry.BeginClose(uncertain);
            await uncertainClose.DrainAsync();
            uncertainClose.ReportFailure();
            Check(registry.StateOf(uncertain) == HostPhysicalResourceOwnership.OwnerState.CloseUncertain,
                "failure quarantines the physical record and retains native custody");
            Check(registry.StateOf(retiredPeer) == HostPhysicalResourceOwnership.OwnerState.Retired &&
                retiredPeer.Resources.Count == 0,
                "a later B failure cannot rewrite an already detached A retirement");
            Refuse<InvalidOperationException>(() => uncertainClose.RetireOwner(),
                "an uncertain close cannot be revived as a successful retirement");
            var later = registry.RegisterHostOwner("owned-physical-fixture", "later");
            var laterFile = Existing(uncertainPath);
            Refuse<InvalidOperationException>(() => registry.Bind(later, laterFile),
                "uncertain native ownership refuses fresh acquisition");
            laterFile.Dispose();
        }
        catch (Exception error) { primary = error; }
        finally
        {
            foreach (var source in outstanding) source.TrySetResult();
            var cleanup = new List<Exception>();
            foreach (var owner in owners.ToArray())
                try { await Settle(owner); }
                catch (Exception error) { cleanup.Add(error); }
            try
            {
                if (!ScopedFilePolicy.IsWithin(root, parent) || !File.Exists(marker) ||
                    File.ReadAllText(marker) != Path.GetFileName(root))
                    throw new IOException("The owned physical fixture identity changed.");
                RejectLinks(root);
                if (cleanup.Count == 0 && primary is null && !Directory.Exists(quarantineRoot))
                    Directory.Delete(root, recursive: true);
            }
            catch (Exception error) { cleanup.Add(error); }
            if (cleanup.Count > 0)
            {
                if (primary is not null) cleanup.Insert(0, primary);
                throw new AggregateException("Owned native fixture cleanup was not confirmed.", cleanup);
            }
        }
        if (primary is not null) ExceptionDispatchInfo.Capture(primary).Throw();
        if (!ScopedFilePolicy.IsWithin(quarantineRoot, root) ||
            File.ReadAllText(Path.Combine(quarantineRoot, ".retained-uncertain")) != Path.GetFileName(quarantineRoot))
            throw new IOException("The retained uncertain coordinate changed.");
        return new Result(checks, quarantineRoot);
    }

    private static void RejectLinks(string directory)
    {
        ScopedFilePolicy.RejectLinks(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            ScopedFilePolicy.RejectLinks(entry);
            if (Directory.Exists(entry)) RejectLinks(entry);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);
}
