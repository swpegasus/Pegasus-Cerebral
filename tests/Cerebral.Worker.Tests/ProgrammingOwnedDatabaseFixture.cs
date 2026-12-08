using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Core;
using Cerebral.Programming;
using Cerebral.Worker;

namespace Cerebral.Worker.Tests;

// One fixed Programming test scope, not a provider resolver or a production hook.
// It is entered cold before the legacy async state machine is JIT-resolved.
internal sealed class ProgrammingOwnedDatabaseFixture : IDisposable
{
    private static ProgrammingOwnedDatabaseFixture? active;
    internal static ProgrammingOwnedDatabaseFixture Current => active ?? throw new InvalidOperationException("Programming SQL requires its cold owned fixture scope.");
    private readonly HostOwnedSqliteProvider provider;
    private readonly HostOwnedDatabaseResources manager;
    private readonly ServicePluginManifest manifest;
    private readonly HostDatabaseDeclaration declaration;
    private readonly HostDatabaseJsonStreamDeclaration streamDeclaration, inventoryDeclaration;
    private readonly List<(HostOwnedDatabaseResources.PackageOwner Owner, ProgrammingLibrary Library, IServiceOwnedDatabaseInventoryLibraryV1 Inventory)> owners = [];
    private readonly List<ServicePluginRuntime> runtimes = [];
    private readonly List<(FileStream Stream, string Hash)> held = [];
    private bool disposed;
    private readonly bool measureRetirement;
    private readonly List<RetirementWitness> retirementWitnesses = [];
    private readonly List<string> observedDatabases = [];
    private bool databaseEnumerationComplete;
    // Fixed post-frame probe custody. A failed close remains retained to process exit.
    private static FileStream?[]? postFrameProbeCustody;
    private sealed record RetirementWitness(WeakReference Runtime, WeakReference EntryAssembly, WeakReference Context);
    private sealed record RetirementReceipt(RetirementWitness[] Witnesses, string[] DatabasePaths);
    internal string Root { get; }
    internal string Repository { get; }
    internal string Package { get; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static HostOwnedSqliteProvider BootstrapProvider() => HostOwnedSqliteProvider.Bootstrap(AppContext.BaseDirectory)
        ?? throw new InvalidOperationException("An admitted Windows x64 test-host profile is required.");
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunCold(string mode, string? parent = null)
    {
        // These are the original tasks. No Task.Run, alternate process or lost task.
        var admitted = BootstrapProvider();
        if (mode == "serialization")
        {
            var receipt = RunSerializationSuccessFrame(admitted, parent ?? Path.GetTempPath());
            VerifyRetirement(receipt);
            return 0;
        }
        var original = RunOwnedAsync(admitted, mode, parent ?? Path.GetTempPath());
        original.GetAwaiter().GetResult(); return 0;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<RetirementReceipt?> RunOwnedAsync(HostOwnedSqliteProvider admitted, string mode, string parent)
    {
        Exception? failure = null; ProgrammingOwnedDatabaseFixture? scope = null;
        try
        {
            scope = new(admitted, parent, mode == "serialization"); active = scope;
            if (mode == "library") ProgrammingLibraryTests.Run();
            else if (mode == "serialization")
            {
                var originalSerialization = ProgrammingSourceGenerationTests.RunSerializationBoundaryAsync(scope.Root);
                var observed = await originalSerialization.ConfigureAwait(false);
                if (!originalSerialization.IsCompletedSuccessfully) throw new InvalidOperationException("Programming serialization original did not complete successfully.");
                Console.WriteLine(JsonSerializer.Serialize(new { schema = "cerebral.programming-owned-serialization/1", assertions = observed.Checks,
                    ownedChild = observed.OwnedChild, hostDataObservations = observed.HostDataObservations.Select(value => new
                        { caseLabel = value.Case, rawEqual = value.RawEqual, structuralEqual = value.StructuralEqual }).ToArray(), dataRetained = true,
                    databaseRetirementQualified = false, collectibleRetirementQualified = false,
                    tier = "actual admitted manager/runtime with controlled Programming SQL", installedQualified = false, modelQualified = false }));
            }
            else throw new ArgumentException("Unknown fixed Programming fixture mode.");
        }
        catch (Exception error) { failure = error; }
        finally
        {
            active = null;
            if (scope is not null) try { scope.Dispose(); } catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return mode == "serialization" ? scope!.CreateRetirementReceipt() : null;
    }
    // All strong task/state-machine/package references end in this synchronous frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static RetirementReceipt RunSerializationSuccessFrame(HostOwnedSqliteProvider admitted, string parent)
    {
        var original = RunOwnedAsync(admitted, "serialization", parent);
        var receipt = original.GetAwaiter().GetResult();
        if (!original.IsCompletedSuccessfully || receipt is null)
            throw new InvalidOperationException("Programming retirement success frame was not complete.");
        return receipt;
    }
    private RetirementWitness CaptureRetirementWitness(ServicePluginRuntime runtime)
    {
        var expectedEntry = Path.GetFullPath(Path.Combine(Package, manifest.Assembly));
        var copiedEntry = held.Where(item => string.Equals(Path.GetFullPath(item.Stream.Name), expectedEntry, ScopedFilePolicy.PathComparison)).ToArray();
        if (copiedEntry.Length != 1 || !copiedEntry[0].Stream.CanRead)
            throw new InvalidOperationException("Programming retirement requires its held copied entry.");
        var candidates = AssemblyLoadContext.All.SelectMany(context => context.Assemblies
            .Where(assembly => string.Equals(assembly.Location, expectedEntry, ScopedFilePolicy.PathComparison))
            .Select(assembly => (Context: context, Entry: assembly))).ToArray();
        if (candidates.Length != 1 || !candidates[0].Entry.IsCollectible || !candidates[0].Context.IsCollectible ||
            ReferenceEquals(candidates[0].Context, AssemblyLoadContext.Default) ||
            !ReferenceEquals(AssemblyLoadContext.GetLoadContext(candidates[0].Entry), candidates[0].Context))
            throw new InvalidOperationException("Programming retirement entry identity is unverified.");
        return new(new WeakReference(runtime), new WeakReference(candidates[0].Entry), new WeakReference(candidates[0].Context));
    }
    private RetirementReceipt CreateRetirementReceipt()
    {
        // Called only after the original body and every existing cleanup gate succeeded.
        if (!measureRetirement || !disposed || !databaseEnumerationComplete || retirementWitnesses.Count != 1 || observedDatabases.Count == 0)
            throw new InvalidOperationException("Programming retirement coverage is incomplete.");
        return new(retirementWitnesses.ToArray(), observedDatabases.ToArray());
    }
    private static void CollectTwenty()
    { for (var i = 0; i < 20; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Thread.Sleep(25); } }
    private static void VerifyRetirement(RetirementReceipt receipt)
    {
        if (receipt.Witnesses.Length != 1 || receipt.DatabasePaths.Length == 0)
            throw new InvalidOperationException("Programming retirement coverage is incomplete.");
        // Reserve error/custody storage before any post-frame native open.
        var failures = new List<Exception>(checked(4 + 2 * receipt.DatabasePaths.Length));
        var probes = new FileStream?[receipt.DatabasePaths.Length];
        if (Interlocked.CompareExchange(ref postFrameProbeCustody, probes, null) is not null)
            throw new InvalidOperationException("Programming post-frame probe custody is already retained.");
        var collectionCompleted = false; var closeUnverified = false; var completed = 0;
        try
        {
            try { CollectTwenty(); collectionCompleted = true; }
            catch (Exception error) { failures.Add(error); }
            foreach (var witness in receipt.Witnesses)
            {
                // Never retrieve Target: these tests must not create a new strong root.
                try { if (witness.Runtime.IsAlive) throw new InvalidOperationException("Programming runtime remained alive after bounded collection."); }
                catch (Exception error) { failures.Add(error); }
                try { if (witness.EntryAssembly.IsAlive) throw new InvalidOperationException("Programming entry remained alive after bounded collection."); }
                catch (Exception error) { failures.Add(error); }
                try { if (witness.Context.IsAlive) throw new InvalidOperationException("Programming context remained alive after bounded collection."); }
                catch (Exception error) { failures.Add(error); }
            }
            for (var index = 0; index < receipt.DatabasePaths.Length; index++)
            {
                try { probes[index] = new FileStream(receipt.DatabasePaths[index], FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (Exception error) { failures.Add(error); }
                finally
                {
                    if (probes[index] is { } originalProbe)
                        try
                        {
                            originalProbe.Dispose();
                            if (originalProbe.CanRead) throw new IOException("Programming post-frame probe release was not verified.");
                            completed++;
                        }
                        catch (Exception error) { closeUnverified = true; failures.Add(error); }
                }
            }
        }
        finally
        {
            // A failed close is never retried or released from custody by this control.
            if (!closeUnverified && !ReferenceEquals(Interlocked.CompareExchange(ref postFrameProbeCustody, null, probes), probes))
                failures.Add(new InvalidOperationException("Programming post-frame probe custody changed."));
        }
        if (failures.Count != 0)
            throw new AggregateException("Programming actual retirement is unverified; tree retained.", failures);
        if (!collectionCompleted || completed != receipt.DatabasePaths.Length)
            throw new InvalidOperationException("Programming actual retirement is incomplete; tree retained.");
        var report = JsonSerializer.Serialize(new
        {
            schema = "cerebral.programming-actual-retirement/1", status = "passed",
            originalOwnedTaskCompleted = true, originalSerializationTaskCompleted = true,
            runtimeWeakDead = true, entryAssemblyWeakDead = true, contextWeakDead = true,
            collectionIterations = 20, databaseCount = receipt.DatabasePaths.Length, databaseExclusiveClosed = completed,
            controlledProgrammingRetirementQualified = true, dataRetained = true,
            privatePluginInstanceDisposeObserved = false, privateTypedLibraryCloseCountsObserved = false,
            nativeProviderUnloadQualified = false, unknownSidecarsQualified = false,
            generalConcurrentRetirementQualified = false, installedQualified = false, modelQualified = false,
            historicalFailuresReclassified = false
        });
        if (Encoding.UTF8.GetByteCount(report) + Encoding.UTF8.GetByteCount(Environment.NewLine) > 2048)
            throw new InvalidOperationException("Programming retirement success record exceeds its fixed bound.");
        Console.WriteLine(report);
    }
    private ProgrammingOwnedDatabaseFixture(HostOwnedSqliteProvider admitted, string parent, bool measureRetirement)
    {
        this.measureRetirement = measureRetirement;
        provider = admitted;
        if (!Path.IsPathFullyQualified(parent)) throw new ArgumentException("An absolute fixture parent is required.");
        ScopedFilePolicy.RejectLinks(parent);
        Root = Path.Combine(Path.GetFullPath(parent), "programming-owned-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(Root) || File.Exists(Root)) throw new IOException("Fixture collision.");
        Directory.CreateDirectory(Root); ScopedFilePolicy.RejectLinks(Root);
        manager = HostOwnedDatabaseResources.Bootstrap(AppContext.BaseDirectory) ?? throw new InvalidOperationException("Owned resources are unavailable.");
        Repository = Path.Combine(Root, "Plugins"); Package = Path.Combine(Repository, "pegasus.programming");
        try
        {
        var source = FindCurrentPackage(); Directory.CreateDirectory(Package);
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Take(129).ToArray();
        if (files.Length is < 4 or > 128) throw new InvalidDataException("Unexpected fixed Programming package membership.");
        foreach (var file in files)
        {
            ScopedFilePolicy.RejectLinks(file); var relative = Path.GetRelativePath(source, file); var destination = Path.Combine(Package, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var original = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read); held.Add((original, Hash(original)));
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { original.Position = 0; original.CopyTo(output); output.Flush(true); }
            var copy = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read); var hash = Hash(copy); held.Add((copy, hash));
            if (hash != held[^2].Hash) throw new InvalidDataException("Programming package copy changed.");
        }
        manifest = JsonSerializer.Deserialize<ServicePluginManifest>(File.ReadAllText(Path.Combine(Package, ServicePluginRuntime.ManifestFileName)), CerebralJson.Options)
            ?? throw new InvalidDataException("Programming manifest is absent.");
        if (manifest.Id != "pegasus.programming" || manifest.Version != "1.7.0" || manifest.SchemaVersion != 2)
            throw new InvalidDataException("The exact current Programming package is required.");
        declaration = HostDatabaseDeclaration.Read(Package, manifest, provider);
        streamDeclaration = HostDatabaseJsonStreamDeclaration.Open(Package, manifest) ?? throw new InvalidDataException("Stream declaration required.");
        inventoryDeclaration = HostDatabaseJsonStreamDeclaration.OpenInventory(Package, manifest) ?? throw new InvalidDataException("Inventory declaration required.");
        streamDeclaration.RequireCurrent(); inventoryDeclaration.RequireCurrent();
        }
        catch (Exception primary)
        {
            // Constructor failures still own the original copied/held inputs. Close
            // independently here because no caller can receive this instance.
            try { Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
            throw;
        }
    }
    private static string Hash(Stream stream) { stream.Position = 0; var hash = Convert.ToHexStringLower(SHA256.HashData(stream)); stream.Position = 0; return hash; }
    private static string FindCurrentPackage()
    {
        // Same maintained build-output search, but only an exact current package can
        // be selected: version, assembly bytes, manifest and all three companions.
        var loaded = typeof(ProgrammingServicePlugin).Assembly.Location;
        var loadedHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(loaded)));
        var roots = new List<string>();
        for (var cursor = new DirectoryInfo(AppContext.BaseDirectory); cursor is not null; cursor = cursor.Parent)
            roots.Add(Path.Combine(cursor.FullName, "Cerebral.Worker"));
        roots.Add(Path.Combine(AppContext.BaseDirectory, "Plugins"));
        for (var cursor = new DirectoryInfo(Environment.CurrentDirectory); cursor is not null; cursor = cursor.Parent)
            if (File.Exists(Path.Combine(cursor.FullName, "Pegasus.Cerebral.slnx"))) { roots.Add(Path.Combine(cursor.FullName, "src", "Cerebral.Worker", "bin")); break; }
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, ServicePluginRuntime.ManifestFileName, SearchOption.AllDirectories).Take(32))
            {
                var package = Path.GetDirectoryName(file)!; if (Path.GetFileName(package) != "pegasus.programming") continue;
                ScopedFilePolicy.RejectLinks(file);
                var value = JsonSerializer.Deserialize<ServicePluginManifest>(File.ReadAllText(file), CerebralJson.Options);
                var assembly = Path.Combine(package, "Cerebral.Programming.dll");
                if (value?.Id != "pegasus.programming" || value.Version != "1.7.0" || !File.Exists(assembly) ||
                    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly))) != loadedHash) continue;
                if (!new[] { "database-resources.v1.json", "database-json-stream.v1.json", "database-inventory.v1.json" }.All(n => File.Exists(Path.Combine(package, n)))) continue;
                return package;
            }
        }
        throw new InvalidOperationException("The current coherent Programming 1.7.0 output package is required.");
    }
    internal string CreateChild(string label)
    {
        if (label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new ArgumentException("Fixed child label required.");
        var child = Path.Combine(Root, label + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(child); return child;
    }
    private void RequireOwned(string directory)
    {
        var value = Path.GetFullPath(directory);
        if (!value.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Outside owned Programming fixture.");
        ScopedFilePolicy.RejectLinks(Path.GetDirectoryName(value)!);
    }
    internal ProgrammingLibrary CreateLibrary(string data)
    {
        RequireOwned(data); streamDeclaration.RequireCurrent(); inventoryDeclaration.RequireCurrent(); provider.RequireCurrent();
        var owner = manager.RegisterPackage(manifest, Guid.NewGuid().ToString("N"), data, declaration, jsonStreamEnabled: true, inventoryEnabled: true);
        try
        {
            var inventory = owner.AcquireInventory("projects"); var library = new ProgrammingLibrary(data, inventory);
            owners.Add((owner, library, inventory)); return library;
        }
        catch (Exception primary)
        {
            try { owner.CloseAsync().GetAwaiter().GetResult(); owner.CompleteRetirement(); }
            catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
            throw;
        }
    }
    internal ServicePluginRuntime CreateRuntime(string dataRoot)
    {
        RequireOwned(dataRoot); streamDeclaration.RequireCurrent(); inventoryDeclaration.RequireCurrent();
        // Reserve tracking before acquisition; every later validation failure owns this runtime.
        runtimes.EnsureCapacity(checked(runtimes.Count + 1));
        if (measureRetirement) retirementWitnesses.EnsureCapacity(checked(retirementWitnesses.Count + 1));
        // Actual admitted package instance and real manager-enabled constructor.
        var runtime = new ServicePluginRuntime(Repository, dataRoot, new EventHub(), null, null, null, manager);
        runtimes.Add(runtime);
        var status = runtime.Status.Single(s => s.Id == "pegasus.programming");
        if (!status.Loaded || status.Version != "1.7.0" || runtime.CommandFor("programming.inspect") is null)
            throw new InvalidOperationException("Actual Programming package admission failed.");
        if (measureRetirement) retirementWitnesses.Add(CaptureRetirementWitness(runtime));
        return runtime;
    }
    internal (long Decisions, long Checks) HistoryCounts(ProgrammingLibrary library, string id)
    {
        var inventory = owners.Single(o => ReferenceEquals(o.Library, library)).Inventory; long decisions = 0, checks = 0;
        var original = inventory.UseExistingJsonStreamAsync(id, async (session, emitter, token) =>
        {
            using var connection = session.OpenConnection(); using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT COUNT(*) FROM decisions), (SELECT COUNT(*) FROM checks);";
            using var reader = command.ExecuteReader(); if (!reader.Read()) throw new InvalidDataException();
            await emitter.EmitAsync(CerebralJson.Element(new { decisions = reader.GetInt64(0), checks = reader.GetInt64(1) }), token).ConfigureAwait(false);
        }, (json, _) => { decisions = json.GetProperty("decisions").GetInt64(); checks = json.GetProperty("checks").GetInt64(); return Task.CompletedTask; });
        original.GetAwaiter().GetResult(); return (decisions, checks);
    }
    internal void SetLargePurpose(ProgrammingLibrary library, string id, string value)
    {
        var inventory = owners.Single(o => ReferenceEquals(o.Library, library)).Inventory;
        // Actual legal SQLite TEXT input, larger than a facade value. One original
        // transaction and reused bounded parameters; no pool/value/quota override.
        var original = inventory.UseExistingJsonStreamAsync(id, async (session, emitter, token) =>
        {
            using var connection = session.OpenConnection(); using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE project SET purpose='' WHERE id=$id;";
            var key = command.CreateParameter(); key.ParameterName = "$id"; key.Value = id; command.Parameters.Add(key); command.ExecuteNonQuery();
            command.CommandText = "UPDATE project SET purpose=purpose || $piece WHERE id=$id;";
            var piece = command.CreateParameter(); piece.ParameterName = "$piece"; command.Parameters.Add(piece);
            for (var offset = 0; offset < value.Length;)
            {
                token.ThrowIfCancellationRequested(); var count = Math.Min(4096, value.Length - offset);
                if (char.IsHighSurrogate(value[offset + count - 1]) && offset + count < value.Length) count--;
                piece.Value = value.Substring(offset, count); command.ExecuteNonQuery(); offset += count;
            }
            transaction.Commit(); await emitter.EmitAsync(CerebralJson.Element(new { written = true }), token).ConfigureAwait(false);
        }, (_, _) => Task.CompletedTask);
        original.GetAwaiter().GetResult();
    }
    internal void DisposeLibrary(ProgrammingLibrary library) => library.Dispose();
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        var failures = new List<Exception>();
        Exception? databaseObservationFailure = null;
        bool Attempt(Action original)
        {
            try { original(); return true; }
            catch (Exception failure) { failures.Add(failure); return false; }
        }
        foreach (var runtime in runtimes.AsEnumerable().Reverse())
            Attempt(() => runtime.Dispose());
        foreach (var item in owners.AsEnumerable().Reverse())
        {
            Attempt(() => item.Library.Dispose());
            Task? originalClose = null; var closeReturned = false;
            try { originalClose = item.Owner.CloseAsync(); originalClose.GetAwaiter().GetResult(); closeReturned = true; }
            catch (Exception error) { failures.Add(error); }
            // Complete retirement only after this same original close task succeeds.
            if (closeReturned) Attempt(() => item.Owner.CompleteRetirement());
        }
        foreach (var item in held)
            Attempt(() => { if (Hash(item.Stream) != item.Hash) throw new InvalidDataException("Held Programming input changed."); });
        Attempt(() => provider.RequireCurrent());
        if (streamDeclaration is not null) Attempt(() => streamDeclaration.RequireCurrent());
        if (inventoryDeclaration is not null) Attempt(() => inventoryDeclaration.RequireCurrent());
        if (inventoryDeclaration is not null) Attempt(() => inventoryDeclaration.Dispose());
        if (streamDeclaration is not null) Attempt(() => streamDeclaration.Dispose());
        foreach (var item in held)
        {
            if (Attempt(() => item.Stream.Dispose()))
                Attempt(() => { if (item.Stream.CanRead) throw new IOException("Programming fixture input release was not verified."); });
        }
        if (failures.Count == 0)
        {
            var enumerationReturned = Attempt(() =>
            {
                foreach (var file in Directory.EnumerateFiles(Root, "ProgrammingProject.db", SearchOption.AllDirectories))
                {
                    Attempt(() => { using var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); });
                    // A failed observation allocation cannot skip this or any later original probe.
                    if (measureRetirement && databaseObservationFailure is null)
                        try { observedDatabases.Add(file); }
                        catch (Exception error) { databaseObservationFailure = error; }
                }
            });
            if (measureRetirement) databaseEnumerationComplete = enumerationReturned && databaseObservationFailure is null;
        }
        Attempt(() => Console.WriteLine("PROGRAMMING_OWNED_DATA_RETAINED " + Path.GetFileName(Root)));
        if (databaseObservationFailure is not null)
        {
            if (failures.Count != 0)
                throw new AggregateException("Programming owned fixture closure failed; tree retained.",
                    new AggregateException("Programming owned cleanup failed.", failures), databaseObservationFailure);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(databaseObservationFailure).Throw();
        }
        if (failures.Count != 0)
            throw new AggregateException("Programming owned fixture closure failed; tree retained.", failures);
    }

    // Explicit metadata-only host. It supplies no admitted identity and refuses
    // every data operation. It is never used by the SQL/runtime fixture paths.
    internal sealed class MetadataHost(string data, string package) : IServicePluginHost, IServiceOwnedDatabaseInventoryHostV1
    {
        public string PluginId => "pegasus.programming";
        public string DataDirectory => Path.GetFullPath(data);
        public string PackageDirectory => Path.GetFullPath(package);
        public void Publish(string type, string? id, object? value) { }
        public OwnedDatabaseInventoryCapabilityV1 DatabaseInventoryCapability => throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable);
        public IServiceOwnedDatabaseInventoryLibraryV1 AcquireDatabaseInventoryLibrary(string id) => id == "projects" ? new NoSqlLibrary() : throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.InvalidInput);
    }
    private sealed class NoSqlLibrary : IServiceOwnedDatabaseInventoryLibraryV1
    {
        public Task<OwnedDatabaseInventoryReceiptV1> EnumerateAsync(Func<string, CancellationToken, Task> visit, Func<IServiceOwnedDatabaseCompletePassV1, CancellationToken, Task> complete, CancellationToken token = default)
            => Task.FromException<OwnedDatabaseInventoryReceiptV1>(new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable));
        public Task<OwnedDatabaseJsonStreamReceiptV1> UseExistingJsonStreamAsync(string id, Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer, Func<JsonElement, CancellationToken, Task> consume, CancellationToken token = default)
            => Task.FromException<OwnedDatabaseJsonStreamReceiptV1>(new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.Unavailable));
        private readonly Task<OwnedDatabaseCloseResultV1> close = Task.FromResult(new OwnedDatabaseCloseResultV1(OwnedDatabaseCloseStateV1.Closed, 0, 0, 0, 0, 0, true, "metadata-no-sql"));
        public Task<OwnedDatabaseCloseResultV1> CloseAsync() => close;
        public ValueTask DisposeAsync() => new(close);
    }
}
