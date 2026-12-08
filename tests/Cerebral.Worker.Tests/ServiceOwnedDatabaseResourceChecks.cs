using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Cerebral.Core;
using Cerebral.Worker;

namespace Cerebral.Worker.Tests;

internal static class ServiceOwnedDatabaseResourceChecks
{
    internal enum ControlPhase
    {
        Entry, PriorInput, PriorPresence, PriorProfile, PriorNativeLoad, PriorMapping,
        PriorBootstrapRefusal, PriorCurrentness, Inputs, ManagedFacades, CreateOwnedChild,
        ProviderBootstrap, OriginalClose, CanonicalCommandOrdering, JsonStreams, PreconstructionRefusal,
        LegacyMetadata, CoownerRetirement, ExclusiveFile, FailedInitialization,
        FailedCloseRetention, Complete
    }
    internal sealed class ControlProgress
    {
        internal ControlPhase Phase = ControlPhase.Entry;
        internal int? EntryManagedMask;
        internal int? BeforeBootstrapManagedMask;
        internal int? BeforeBootstrapManagedCount => BeforeBootstrapManagedMask is int mask
            ? System.Numerics.BitOperations.PopCount((uint)mask) : null;
        internal int? EntryManagedCount => EntryManagedMask is int mask
            ? System.Numerics.BitOperations.PopCount((uint)mask) : null;
    }
    // Metadata only; fixed bit order matches the admitted four managed names.
    internal static int ObserveManagedPresence()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        if (assemblies.Length > 4096) throw new InvalidOperationException("owned-control-assembly-bound");
        var mask = 0;
        foreach (var assembly in assemblies)
        {
            var name = assembly.GetName().Name;
            mask |= string.Equals(name, "Microsoft.Data.Sqlite", StringComparison.OrdinalIgnoreCase) ? 1 :
                string.Equals(name, "SQLitePCLRaw.batteries_v2", StringComparison.OrdinalIgnoreCase) ? 2 :
                string.Equals(name, "SQLitePCLRaw.core", StringComparison.OrdinalIgnoreCase) ? 4 :
                string.Equals(name, "SQLitePCLRaw.provider.e_sqlite3", StringComparison.OrdinalIgnoreCase) ? 8 : 0;
        }
        return mask;
    }
    internal static void WriteControlFailure(bool priorNative, ControlProgress progress, Exception error)
    {
        var category = error switch
        {
            OwnedDatabaseResourceExceptionV1 => "owned-resource",
            OperationCanceledException => "cancellation",
            AggregateException => "aggregate",
            UnauthorizedAccessException => "access",
            IOException => "io",
            InvalidOperationException => "state-or-assertion",
            ArgumentException => "argument",
            _ => "other"
        };
        var code = error is OwnedDatabaseResourceExceptionV1 resource && Enum.IsDefined(resource.Code)
            ? resource.Code.ToString() : null;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schema = priorNative ? "cerebral.prior-native-refusal/1" : "cerebral.service-owned-database-controls/1",
            status = "failed", phase = progress.Phase.ToString(), category, resourceCode = code,
            entryManagedMask = progress.EntryManagedMask, entryManagedCount = progress.EntryManagedCount,
            beforeBootstrapManagedMask = progress.BeforeBootstrapManagedMask,
            beforeBootstrapManagedCount = progress.BeforeBootstrapManagedCount,
            productionLifecycleQualified = false, installedQualified = false
        }));
    }
    private static nint retainedPriorNativeMapping;
    // Closed child-only refusal control: one fixed admitted native asset, never
    // a caller-selected DLL, and no Free/reset or subsequent positive cohort.
    internal static int RunPriorMappedNativeOnly(string hostRoot, ControlProgress progress)
    {
        progress.Phase = ControlPhase.PriorInput;
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64 ||
            !Path.IsPathFullyQualified(hostRoot)) throw new InvalidOperationException("prior-native-control-arguments");
        bool ManagedPresent() => AppDomain.CurrentDomain.GetAssemblies().Any(assembly =>
            HostSqliteProviderProfile.ManagedNames.Contains(assembly.GetName().Name, StringComparer.OrdinalIgnoreCase));
        progress.Phase = ControlPhase.PriorPresence;
        if (ManagedPresent())
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "cerebral.prior-native-refusal/1", status = "unavailable", reason = "managed-cohort-already-present",
                phase = progress.Phase.ToString(), entryManagedMask = progress.EntryManagedMask,
                entryManagedCount = progress.EntryManagedCount
            }));
            return 2;
        }
        var refused = false; var mapped = false;
        progress.Phase = ControlPhase.PriorProfile;
        using (var profile = HostSqliteProviderProfile.Open(Path.GetFullPath(hostRoot)))
        {
            progress.Phase = ControlPhase.PriorNativeLoad;
            retainedPriorNativeMapping = System.Runtime.InteropServices.NativeLibrary.Load(profile.Native.Path);
            progress.Phase = ControlPhase.PriorMapping;
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
            {
                var modules = process.Modules;
                if (modules.Count is < 1 or > 4096) throw new InvalidOperationException("prior-native-control-module-bound");
                mapped = modules.Cast<System.Diagnostics.ProcessModule>().Any(module => module.BaseAddress == retainedPriorNativeMapping &&
                    Path.GetFullPath(module.FileName).Equals(profile.Native.Path, StringComparison.OrdinalIgnoreCase));
            }
            if (!mapped || ManagedPresent()) throw new InvalidOperationException("prior-native-control-precondition");
            progress.Phase = ControlPhase.PriorBootstrapRefusal;
            try { _ = HostOwnedSqliteProvider.Bootstrap(Path.GetFullPath(hostRoot)); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.ProviderConflict) { refused = true; }
            if (!refused || ManagedPresent()) throw new InvalidOperationException("prior-native-control-not-prefactory");
            progress.Phase = ControlPhase.PriorCurrentness;
            profile.RequireCurrent();
        }
        // The one mapping remains until this original child exits naturally.
        progress.Phase = ControlPhase.Complete;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schema = "cerebral.prior-native-refusal/1", status = "passed", priorMappingObserved = true,
            prefactoryRefusal = true, managedCohortAbsent = true, mappingRetainedToProcessExit = true,
            providerInitialized = false, databaseOpened = false, installedQualified = false,
            entryManagedMask = progress.EntryManagedMask, entryManagedCount = progress.EntryManagedCount,
            phase = progress.Phase.ToString()
        }));
        return 0;
    }
    internal sealed record Observation(int ManagedFacadeChecks, bool LegacyMetadataRetired,
        bool NonLastOwnerRetiredWhileOtherActive, bool RuntimeWeakDead, bool ContextWeakDead,
        bool OwnedDatabaseExclusiveClosed, bool FailedInitializationOwnerReleased, bool FailedCloseModuleRetained)
    {
        // Legacy provider retirement is observed, not newly promised. The
        // private legacy route must remain private; opt-in retirement is mandatory.
        internal bool Passed => NonLastOwnerRetiredWhileOtherActive && RuntimeWeakDead && ContextWeakDead && OwnedDatabaseExclusiveClosed && FailedInitializationOwnerReleased && FailedCloseModuleRetained;
    }
    internal static async Task<Observation> RunAsync(string ownedParent, string hostRoot, ControlProgress progress)
    {
        progress.Phase = ControlPhase.Inputs;
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(ownedParent) || !Path.IsPathFullyQualified(hostRoot))
            throw new InvalidOperationException("owned-database-control-arguments");
        if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostRoot)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)), ScopedFilePolicy.PathComparison))
            throw new InvalidOperationException("owned-database-control-host-appbase");
        foreach (var path in new[] { Path.GetFullPath(ownedParent), Path.GetFullPath(hostRoot) })
            for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
                if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("owned-database-control-plain-input");
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var owner = System.IO.FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(Path.GetFullPath(ownedParent)),
                System.Security.AccessControl.AccessControlSections.Owner).GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
            if (identity.User is null || owner is null || !owner.Equals(identity.User)) throw new InvalidOperationException("owned-database-control-parent-owner");
        }
        progress.Phase = ControlPhase.ManagedFacades;
        var checks = await CheckFacadesAsync().ConfigureAwait(false);
        checks += CheckDeclaredSupportMetadata();
        progress.Phase = ControlPhase.CreateOwnedChild;
        var root = Path.Combine(Path.GetFullPath(ownedParent), "service-owned-databases-" + Guid.NewGuid().ToString("N"));
        ServicePluginTests.CreateOwnedDatabaseControlDirectory(root);
        // A real normal-output profile is necessary for this lane; the managed
        // controls above neither synthesize a provider nor qualify its lifetime.
        progress.Phase = ControlPhase.ProviderBootstrap;
        progress.BeforeBootstrapManagedMask = ObserveManagedPresence();
        var manager = HostOwnedDatabaseResources.Bootstrap(Path.GetFullPath(hostRoot)) ??
            throw new InvalidOperationException("owned-database-control-profile-unavailable");
        progress.Phase = ControlPhase.OriginalClose;
        checks += await CheckOriginalCloseAsync(root, manager).ConfigureAwait(false);
        progress.Phase = ControlPhase.CanonicalCommandOrdering;
        checks += await CheckCanonicalCommandOrderingAsync(root, manager).ConfigureAwait(false);
        progress.Phase = ControlPhase.JsonStreams;
        checks += await CheckJsonStreamsAsync(root, manager).ConfigureAwait(false);
        checks += await CheckInventoryAsync(root, manager).ConfigureAwait(false);
        checks += await CheckLongProviderPathAsync(root, manager).ConfigureAwait(false);
        progress.Phase = ControlPhase.PreconstructionRefusal;
        CheckPreconstructionRefusal(root);
        progress.Phase = ControlPhase.LegacyMetadata;
        var legacy = RunLegacyMetadataScope(root, hostRoot);
        CollectTwenty(); var legacyDead = legacy.All(item => !item.IsAlive);
        progress.Phase = ControlPhase.CoownerRetirement;
        var observation = RunCoownerScopes(root, manager);
        CollectTwenty();
        var runtimeDead = !observation.Weak[0].IsAlive && !observation.Weak[2].IsAlive;
        var contextDead = !observation.Weak[1].IsAlive && !observation.Weak[3].IsAlive;
        progress.Phase = ControlPhase.ExclusiveFile;
        var database = Path.Combine(root, "data", "resource.control", "library", "00000000000000000000000000000001", "ProgrammingProject.db");
        var exclusiveClosed = false;
        try
        {
            using (var exclusive = new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                if (exclusive.Length == 0) throw new InvalidOperationException("owned-database-control-database-empty");
            exclusiveClosed = true;
        }
        catch { /* Independent observation, never inferred from weak references. */ }
        progress.Phase = ControlPhase.FailedInitialization;
        var failedInit = CheckFailedInitialization(root, manager);
        progress.Phase = ControlPhase.FailedCloseRetention;
        var failedClose = RunFailedCloseScope(root, manager);
        CollectTwenty();
        var retained = failedClose.All(item => item.IsAlive);
        progress.Phase = ControlPhase.Complete;
        return new(checks, legacyDead, observation.NonLastRetired, runtimeDead, contextDead, exclusiveClosed, failedInit, retained);
    }
    private sealed class ForgedInventoryPass : IServiceOwnedDatabaseCompletePassV1
    {
        public Task<OwnedDatabaseJsonStreamReceiptV1> UseCreateNewJsonStreamAsync(string id,
            Func<IServiceOwnedDatabaseSelectedSessionV1, IServiceOwnedDatabaseJsonEmitterV1, CancellationToken, Task> producer,
            Func<JsonElement, CancellationToken, Task> consume, CancellationToken token = default) => Task.FromResult(new OwnedDatabaseJsonStreamReceiptV1(0, 0, 0));
    }
    private static int CheckDeclaredSupportMetadata()
    {
        var checks = 0;
        void Check(bool value) { if (!value) throw new InvalidOperationException("database-facet-descriptor-metadata"); checks++; }
        // Independent fixed expected declaration. No supplied descriptor object,
        // assembly load, reflection invocation, provider bootstrap or grant occurs.
        var expected = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["SchemaVersion"] = 1,
            ["ResourcesFacet"] = "cerebral.service.database-resources/1",
            ["ResourcesImplementationVersion"] = "1.0.0",
            ["JsonStreamFacet"] = "cerebral.service.database-json-stream/1",
            ["JsonStreamImplementationVersion"] = "1.0.0",
            ["InventoryFacet"] = "cerebral.service.database-inventory/1",
            ["InventoryImplementationVersion"] = "1.0.0"
        };
        Check(HostOwnedDatabaseResources.DeclaredSupportV1.SchemaVersion == 1 &&
            HostOwnedDatabaseResources.DeclaredSupportV1.ResourcesFacet == "cerebral.service.database-resources/1" &&
            HostOwnedDatabaseResources.DeclaredSupportV1.JsonStreamFacet == "cerebral.service.database-json-stream/1" &&
            HostOwnedDatabaseResources.DeclaredSupportV1.InventoryFacet == "cerebral.service.database-inventory/1");
        Check(HostOwnedDatabaseResources.DeclaredSupportV1.ResourcesImplementationVersion == "1.0.0" &&
            HostOwnedDatabaseResources.DeclaredSupportV1.JsonStreamImplementationVersion == "1.0.0" &&
            HostOwnedDatabaseResources.DeclaredSupportV1.InventoryImplementationVersion == "1.0.0");
        var assembly = typeof(HostOwnedDatabaseResources).Assembly;
        Check(!assembly.IsCollectible && AssemblyLoadContext.GetLoadContext(assembly) == AssemblyLoadContext.Default && assembly.GetName().Name == "Cerebral.Worker");
        using var input = new FileStream(assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read);
        Check(input.Length is > 0 and <= 67108864); // This fixed compiled Worker fixture, not a product file-size policy.
        var hash = SHA256.HashData(input); input.Position = 0;
        using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
        Check(pe.HasMetadata); var reader = pe.GetMetadataReader(); Check(reader.IsAssembly);
        Check(reader.GetString(reader.GetAssemblyDefinition().Name) == "Cerebral.Worker" &&
            reader.GetAssemblyDefinition().Version == assembly.GetName().Version &&
            reader.GetGuid(reader.GetModuleDefinition().Mvid) == assembly.ManifestModule.ModuleVersionId);
        Check(reader.TypeDefinitions.Count is > 0 and <= 65536);
        var found = 0;
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if (reader.GetString(type.Name) != "DeclaredSupportV1") continue;
            var declaringHandle = type.GetDeclaringType();
            if (declaringHandle.IsNil) continue;
            var declaring = reader.GetTypeDefinition(declaringHandle);
            if (reader.GetString(declaring.Namespace) != "Cerebral.Worker" || reader.GetString(declaring.Name) != "HostOwnedDatabaseResources" ||
                !declaring.GetDeclaringType().IsNil) continue;
            found++;
            Check(reader.GetString(type.Namespace).Length == 0 &&
                (type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.NestedAssembly &&
                (type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) == (TypeAttributes.Abstract | TypeAttributes.Sealed));
            Check(type.GetMethods().Count == 0 && type.GetFields().Count == 7);
            var remaining = new Dictionary<string, object>(expected, StringComparer.Ordinal);
            foreach (var fieldHandle in type.GetFields())
            {
                var field = reader.GetFieldDefinition(fieldHandle); var name = reader.GetString(field.Name);
                Check(remaining.Remove(name, out var value));
                Check((field.Attributes & (FieldAttributes.FieldAccessMask | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault | FieldAttributes.InitOnly)) ==
                    (FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault));
                var constantHandle = field.GetDefaultValue(); Check(!constantHandle.IsNil);
                var constant = reader.GetConstant(constantHandle); var blob = reader.GetBlobReader(constant.Value);
                if (value is int number)
                {
                    Check(constant.TypeCode == ConstantTypeCode.Int32 && blob.Length == 4 &&
                        reader.GetBlobBytes(field.Signature).SequenceEqual(new byte[] { 0x06, 0x08 }));
                    Check(blob.ReadInt32() == number);
                }
                else
                {
                    Check(value is string && constant.TypeCode == ConstantTypeCode.String && blob.Length <= 256 && (blob.Length & 1) == 0 &&
                        reader.GetBlobBytes(field.Signature).SequenceEqual(new byte[] { 0x06, 0x0e }));
                    Check(blob.ReadUTF16(blob.Length) == (string)value!);
                }
            }
            Check(remaining.Count == 0);
        }
        Check(found == 1);
        input.Position = 0; Check(SHA256.HashData(input).SequenceEqual(hash));
        return checks; // Declared metadata equality only, not provider usability or runtime admission.
    }
    private static async Task<int> CheckInventoryAsync(string root, HostOwnedDatabaseResources manager)
    {
        var checks = 0;
        void Check(bool value) { if (!value) throw new InvalidOperationException("inventory-control"); checks++; }
        async Task Refuse(Func<Task> action, OwnedDatabaseFailureV1 expected)
        {
            try { await action().ConfigureAwait(false); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == expected && error.InnerException is null && error.Data.Count == 0) { checks++; return; }
            throw new InvalidOperationException("inventory-refusal-missing");
        }
        var data = Path.Combine(root, "inventory-data");
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.inventory", Version = "1.0.0" }, "fixture", data, declaration, true, true);
        var inventory = owner.AcquireInventory("library"); var v1 = owner.Acquire("library");
        HostOwnedDatabaseResources.PackageOwner? peer = null; IServiceOwnedDatabaseLibraryV1? peerLibrary = null;
        Task<JsonElement>? peerUse = null; var peerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? primary = null; IServiceOwnedDatabaseCompletePassV1? stale = null;
        const string id = "00000000000000000000000000000011";
        try
        {
            Check(owner.Capability.ContractVersion == 1 && owner.Capability.ImplementationVersion == HostOwnedDatabaseResources.DeclaredSupportV1.ResourcesImplementationVersion);
            Check(owner.StreamCapability.ContractVersion == 1 && owner.StreamCapability.ImplementationVersion == HostOwnedDatabaseResources.DeclaredSupportV1.JsonStreamImplementationVersion);
            Check(owner.InventoryCapability.ContractVersion == 1 && owner.InventoryCapability.ImplementationVersion == HostOwnedDatabaseResources.DeclaredSupportV1.InventoryImplementationVersion);
            var empty = await inventory.EnumerateAsync((_, _) => throw new InvalidOperationException("empty-visitor"), (pass, _) =>
            { stale = pass; return Task.CompletedTask; }).ConfigureAwait(false);
            Check(empty.ResourcesVisited == 0 && !Directory.Exists(Path.Combine(data, "library")));
            await Refuse(() => stale!.UseCreateNewJsonStreamAsync(id, (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask), OwnedDatabaseFailureV1.StaleSession).ConfigureAwait(false);
            await Refuse(() => inventory.UseExistingJsonStreamAsync(id, (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask), OwnedDatabaseFailureV1.Unavailable).ConfigureAwait(false);
            // A forged interface/receipt is never submitted as authority to any host endpoint.
            await new ForgedInventoryPass().UseCreateNewJsonStreamAsync(id, (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask).ConfigureAwait(false);
            Check(!Directory.Exists(Path.Combine(data, "library", id)));
            var once = false;
            await inventory.EnumerateAsync((_, _) => Task.CompletedTask, async (pass, token) =>
            {
                stale = pass;
                await pass.UseCreateNewJsonStreamAsync(id, async (session, emitter, ct) =>
                {
                    using var connection = session.OpenConnection(); using var command = connection.CreateCommand();
                    command.CommandText = "CREATE TABLE fixture(value INTEGER NOT NULL); INSERT INTO fixture VALUES(7);"; command.ExecuteNonQuery();
                    await emitter.EmitAsync(Empty(), ct).ConfigureAwait(false);
                }, (_, _) => Task.CompletedTask, token).ConfigureAwait(false);
                try { _ = pass.UseCreateNewJsonStreamAsync("00000000000000000000000000000012", (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask); }
                catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.Unavailable) { once = true; }
            }).ConfigureAwait(false);
            Check(once);
            // Establish B before growing ordinary metadata; the old v1 path is deliberately unchanged.
            peer = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.inventory-peer", Version = "1.0.0" }, "fixture", data, declaration);
            peerLibrary = peer.Acquire("library");
            peerUse = peerLibrary.UseAsync(async (session, token) =>
            {
                using var connection = session.OpenConnection(id, OwnedDatabaseOpenModeV1.Existing);
                peerEntered.TrySetResult(); await peerRelease.Task.ConfigureAwait(false); return Empty();
            });
            if (await Task.WhenAny(peerEntered.Task, peerUse).ConfigureAwait(false) == peerUse && !peerEntered.Task.IsCompleted)
            { await peerUse.ConfigureAwait(false); throw new InvalidOperationException("inventory-peer-not-entered"); }
            var libraryRoot = Path.Combine(data, "library");
            for (var i = 0; i < 4097; i++) File.WriteAllText(Path.Combine(libraryRoot, "ordinary-" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + ".txt"), "metadata");
            await Refuse(() => v1.UseAsync((session, token) => Task.FromResult(CerebralJson.Element(session.ListResourceIds()))), OwnedDatabaseFailureV1.LimitExceeded).ConfigureAwait(false);
            var graph = CaptureOwnershipGraph(); var stable = graph();
            for (var i = 0; i < 4; i++)
            {
                var value = 0L;
                await inventory.UseExistingJsonStreamAsync(id, async (session, emitter, token) =>
                {
                    using var connection = session.OpenConnection(); using var command = connection.CreateCommand();
                    command.CommandText = "SELECT value FROM fixture;"; using var reader = command.ExecuteReader();
                    if (!reader.Read()) throw new InvalidOperationException("inventory-selected-row");
                    await emitter.EmitAsync(CerebralJson.Element(reader.GetInt64(0)), token).ConfigureAwait(false);
                }, (chunk, _) => { value = chunk.GetInt64(); return Task.CompletedTask; }).ConfigureAwait(false);
                Check(value == 7 && graph() == stable && !peerUse.IsCompleted);
            }
            var ids = new List<string>();
            var complete = await inventory.EnumerateAsync((value, _) => { ids.Add(value); return Task.CompletedTask; }, (_, _) => Task.CompletedTask).ConfigureAwait(false);
            Check(ids.SequenceEqual(new[] { id }) && complete.ResourcesVisited == 1 && complete.EntriesExamined > 4096 && complete.DirectorySweeps >= 3);
            var afterFault = false;
            await Refuse(() => inventory.EnumerateAsync((_, _) => Task.FromException(new InvalidOperationException("not-exported")), (_, _) => { afterFault = true; return Task.CompletedTask; }), OwnedDatabaseFailureV1.CallbackFailed).ConfigureAwait(false);
            Check(!afterFault);
            using (var cancellation = new CancellationTokenSource())
            {
                var afterCancel = false;
                try
                {
                    await inventory.EnumerateAsync((_, _) => { cancellation.Cancel(); return Task.CompletedTask; }, (_, _) => { afterCancel = true; return Task.CompletedTask; }, cancellation.Token).ConfigureAwait(false);
                    throw new InvalidOperationException("inventory-cancel-missing");
                }
                catch (OperationCanceledException) { Check(!afterCancel); }
            }
            var bad = Path.Combine(libraryRoot, "unknown.sqlite"); File.WriteAllText(bad, "not a database");
            await Refuse(() => inventory.EnumerateAsync((_, _) => Task.CompletedTask, (_, _) => throw new InvalidOperationException("unknown-layout-completed")), OwnedDatabaseFailureV1.OwnershipUnproven).ConfigureAwait(false);
            // Existing selection proves only its target, even while global enumeration refuses.
            await inventory.UseExistingJsonStreamAsync(id, async (session, emitter, token) =>
            {
                using var connection = session.OpenConnection(); using var command = connection.CreateCommand();
                command.CommandText = "SELECT value FROM fixture;";
                await emitter.EmitAsync(CerebralJson.Element((long)command.ExecuteScalar()!), token).ConfigureAwait(false);
            }, (chunk, _) => { Check(chunk.GetInt64() == 7); return Task.CompletedTask; }).ConfigureAwait(false);
            File.Delete(bad); // Owned deliberate input, not repair of an unknown production root.
            var closeRefused = false;
            await inventory.EnumerateAsync((_, _) => Task.CompletedTask, (pass, token) =>
            {
                try { _ = inventory.CloseAsync(); }
                catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.ReentrantClose) { closeRefused = true; }
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            Check(closeRefused);
            var collision = false;
            var completionRefused = false;
            try
            {
                await inventory.EnumerateAsync((_, _) => Task.CompletedTask, async (pass, token) =>
                {
                    try { await pass.UseCreateNewJsonStreamAsync(id, (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask, token).ConfigureAwait(false); }
                    catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.Unavailable) { collision = true; }
                }).ConfigureAwait(false);
            }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.Unavailable) { completionRefused = true; }
            Check(collision && completionRefused);
            CheckInventoryAdmission(root, manager, Check);
            checks += await CheckInventoryCreateFailurePreservationAsync(root, manager).ConfigureAwait(false);
            checks += await CheckInventoryUnawaitedCreateAsync(root, manager).ConfigureAwait(false);
            checks += await CheckInventoryTerminalCallbackAsync(root, manager).ConfigureAwait(false);
            checks += await CheckInventoryReturnedCallbackAsync(root, manager).ConfigureAwait(false);
            var weak = RunInventoryModuleScope(root, manager); CollectTwenty(); Check(weak.All(value => !value.IsAlive));
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            peerRelease.TrySetResult(); var failures = new List<Exception>();
            if (peerUse is not null) try { await peerUse.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (peerLibrary is not null) try { await peerLibrary.CloseAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (peer is not null) try { await peer.CloseAsync().ConfigureAwait(false); peer.CompleteRetirement(); } catch (Exception error) { failures.Add(error); }
            try { var original = inventory.CloseAsync(); Check(ReferenceEquals(original, inventory.CloseAsync())); await original.ConfigureAwait(false); await inventory.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) { if (primary is not null) failures.Insert(0, primary); throw new AggregateException("Inventory controls cleanup unverified.", failures); }
        }
        return checks;
    }
    private static async Task<int> CheckLongProviderPathAsync(string root, HostOwnedDatabaseResources manager)
    {
        var checks = 0;
        void Check(bool value) { if (!value) throw new InvalidOperationException("long-provider-path-control"); checks++; }
        // Keep the library root within the ordinary short-path range while the
        // selected directory and database cross it. The supplied scratch root is unchanged.
        var dataLength = Math.Max(245, root.Length + 2);
        if (dataLength > 251) throw new InvalidOperationException("long-provider-path-parent-bound");
        var dataName = new string('p', dataLength - root.Length - 1);
        var data = Path.Combine(root, dataName);
        const string id = "00000000000000000000000000000031";
        const string leaf = "ProgrammingProject.db";
        var selectedPath = Path.Combine(data, "library", id);
        var database = Path.Combine(selectedPath, leaf);
        Check(data.Length == dataLength && Path.Combine(data, "library").Length < 260 &&
            database.Length > 300 && database.Length <= 2048 &&
            CanonicalLocalPathValidation.CanonicalLocalPath(database, directory: false) == database);
        // The facade deliberately hides its raw connection string. Observe only the
        // fixed host provider field on this already-bootstrapped manager.
        var providerField = typeof(HostOwnedDatabaseResources).GetField("provider",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (providerField is null || providerField.DeclaringType != typeof(HostOwnedDatabaseResources) ||
            providerField.FieldType != typeof(HostOwnedSqliteProvider) || !providerField.IsPrivate ||
            providerField.IsStatic || !providerField.IsInitOnly)
            throw new InvalidOperationException("long-provider-fixed-host-field");
        if (providerField.GetValue(manager) is not HostOwnedSqliteProvider actualProvider)
            throw new InvalidOperationException("long-provider-fixed-host-field");
        var expectedPoolKey = actualProvider.PoolKey(database);

        // Every received native lease has a reserved slot before acquisition.
        var leases = new IDisposable?[5];
        // Each producer has one body slot, then independent command and connection close slots.
        var producerErrors = new Exception?[6];
        // Three original tasks, two closes, two disposals and five leases fit here.
        var cleanup = new Exception?[12]; var cleanupCount = 0;
        var graph = CaptureOwnershipGraph(); var before = graph();
        HostOwnedDatabaseResources.PackageOwner? owner = null;
        IServiceOwnedDatabaseInventoryLibraryV1? library = null;
        Task<OwnedDatabaseInventoryReceiptV1>? inventoryTask = null;
        Task<OwnedDatabaseJsonStreamReceiptV1>? createTask = null, readTask = null;
        Task<OwnedDatabaseCloseResultV1>? libraryClose = null;
        Task? ownerClose = null;
        var libraryCloseAttempted = false; var libraryClosed = false; var libraryDisposeAttempted = false;
        var ownerCloseAttempted = false; var retirementAttempted = false;
        string? observedFacadeConnectionString = null;
        Exception? primary = null;
        void AddCleanup(Exception error) { if (!ReferenceEquals(error, primary)) cleanup[cleanupCount++] = error; }
        void RethrowProducer(int first)
        {
            if (producerErrors[first] is { } body)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(body).Throw();
            if (producerErrors[first + 1] is { } commandFailure && producerErrors[first + 2] is { } connectionFailure)
                throw new AggregateException(commandFailure, connectionFailure);
            if (producerErrors[first + 1] is { } commandOnly)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(commandOnly).Throw();
            if (producerErrors[first + 2] is { } connectionOnly)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(connectionOnly).Throw();
        }
        try
        {
            leases[0] = HostPhysicalResourceCustody.OpenExistingDirectory(root);
            leases[1] = ((HostPhysicalResourceCustody.HeldDirectory)leases[0]!).ObserveMissingChild(dataName);
            leases[2] = ((HostPhysicalResourceCustody.HeldDirectory.MissingDirectory)leases[1]!).CreateOnce();
            var heldData = (HostPhysicalResourceCustody.HeldDirectory)leases[2]!;
            heldData.RequireHeld();
            Check(heldData.ExactPath == data && !Directory.Exists(Path.Combine(data, "library")));

            var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] {
                new HostDatabaseLibraryDeclaration("library", "library", leaf) }));
            owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.long-provider-path", Version = "1.0.0" },
                "fixture", data, declaration, true, true);
            library = owner.AcquireInventory("library");
            inventoryTask = library.EnumerateAsync((_, _) => throw new InvalidOperationException("long-provider-unexpected-resource"),
                async (pass, token) =>
                {
                    createTask = pass.UseCreateNewJsonStreamAsync(id, async (session, emitter, ct) =>
                    {
                        DbConnection? connection = null; DbCommand? command = null;
                        try
                        {
                            connection = session.OpenConnection();
                            observedFacadeConnectionString = connection.ConnectionString;
                            command = connection.CreateCommand();
                            command.CommandText = "CREATE TABLE fixture(value INTEGER NOT NULL); INSERT INTO fixture VALUES(7);";
                            command.ExecuteNonQuery();
                            await emitter.EmitAsync(Empty(), ct).ConfigureAwait(false);
                        }
                        catch (Exception error) { producerErrors[0] = error; }
                        finally
                        {
                            if (command is not null) try { command.Dispose(); } catch (Exception error) { producerErrors[1] = error; }
                            if (connection is not null) try { connection.Dispose(); } catch (Exception error) { producerErrors[2] = error; }
                        }
                        RethrowProducer(0);
                    }, (_, _) => Task.CompletedTask, token);
                    await createTask.ConfigureAwait(false);
                });
            var inventory = await inventoryTask.ConfigureAwait(false);
            Check(inventory.ResourcesVisited == 0);
            Check(observedFacadeConnectionString == "");
            var key = new DbConnectionStringBuilder { ConnectionString = expectedPoolKey };
            Check(key.TryGetValue("Data Source", out var source) && source is string path && path == @"\\?\" + database &&
                key.TryGetValue("Vfs", out var vfs) && vfs is string vfsName && vfsName == "win32-longpath" &&
                key.TryGetValue("Mode", out var mode) && mode is string modeName && modeName == "ReadWrite" &&
                key.TryGetValue("Foreign Keys", out var foreignKeys) &&
                string.Equals(foreignKeys?.ToString(), "True", StringComparison.OrdinalIgnoreCase));
            var observed = 0L;
            readTask = library.UseExistingJsonStreamAsync(id, async (session, emitter, token) =>
            {
                DbConnection? connection = null; DbCommand? command = null;
                try
                {
                    connection = session.OpenConnection();
                    command = connection.CreateCommand();
                    command.CommandText = "SELECT value FROM fixture;";
                    await emitter.EmitAsync(CerebralJson.Element((long)command.ExecuteScalar()!), token).ConfigureAwait(false);
                }
                catch (Exception error) { producerErrors[3] = error; }
                finally
                {
                    if (command is not null) try { command.Dispose(); } catch (Exception error) { producerErrors[4] = error; }
                    if (connection is not null) try { connection.Dispose(); } catch (Exception error) { producerErrors[5] = error; }
                }
                RethrowProducer(3);
            }, (chunk, _) => { observed = chunk.GetInt64(); return Task.CompletedTask; });
            await readTask.ConfigureAwait(false);
            Check(observed == 7);

            libraryCloseAttempted = true; libraryClose = library.CloseAsync();
            libraryClosed = (await libraryClose.ConfigureAwait(false)).State == OwnedDatabaseCloseStateV1.Closed;
            Check(libraryClosed);
            libraryDisposeAttempted = true; await library.DisposeAsync().ConfigureAwait(false);
            ownerCloseAttempted = true; ownerClose = owner.CloseAsync(); await ownerClose.ConfigureAwait(false);
            retirementAttempted = true; owner.CompleteRetirement();
            Check(graph() == before);

            leases[3] = HostPhysicalResourceCustody.OpenExistingDirectory(selectedPath);
            leases[4] = HostPhysicalResourceCustody.OpenExistingFile(database);
            var heldSelected = (HostPhysicalResourceCustody.HeldDirectory)leases[3]!;
            var heldFile = (HostPhysicalResourceCustody)leases[4]!;
            heldSelected.RequireHeld(); heldFile.RequireHeld();
            Check(heldFile.FileId is not null && heldFile.Slot.Parent == heldSelected.Identity &&
                heldFile.ExactPath == database && !heldFile.ExactPath.StartsWith(@"\\?\", StringComparison.Ordinal));
            HostPhysicalResourceCustody.ProbeExclusiveExisting(heldFile);
            Check(true);
        }
        catch (Exception error) { primary = error; }
        finally
        {
            if (createTask is not null) try { await createTask.ConfigureAwait(false); } catch (Exception error) { AddCleanup(error); }
            if (inventoryTask is not null) try { await inventoryTask.ConfigureAwait(false); } catch (Exception error) { AddCleanup(error); }
            if (readTask is not null) try { await readTask.ConfigureAwait(false); } catch (Exception error) { AddCleanup(error); }
            if (library is not null)
            {
                try { if (!libraryCloseAttempted) { libraryCloseAttempted = true; libraryClose = library.CloseAsync(); }
                    if (libraryClose is not null)
                        libraryClosed = (await libraryClose.ConfigureAwait(false)).State == OwnedDatabaseCloseStateV1.Closed; }
                catch (Exception error) { AddCleanup(error); }
                if (libraryClosed && !libraryDisposeAttempted)
                    try { libraryDisposeAttempted = true; await library.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { AddCleanup(error); }
            }
            if (owner is not null)
                try { if (!ownerCloseAttempted) { ownerCloseAttempted = true; ownerClose = owner.CloseAsync(); }
                    if (ownerClose is not null) { await ownerClose.ConfigureAwait(false);
                        if (!retirementAttempted) { retirementAttempted = true; owner.CompleteRetirement(); } } }
                catch (Exception error) { AddCleanup(error); }
            for (var index = leases.Length - 1; index >= 0; index--)
                if (leases[index] is { } lease) try { lease.Dispose(); } catch (Exception error) { AddCleanup(error); }
        }
        // Reconstruct the fixture's actual callback failures before neutral SDK task errors.
        // No bookkeeping allocation occurs until every original and cleanup has settled.
        var failures = new List<Exception>(producerErrors.Length + cleanupCount + (primary is null ? 0 : 1));
        void AddDistinct(Exception? error)
        {
            if (error is not null && !failures.Any(existing => ReferenceEquals(existing, error))) failures.Add(error);
        }
        for (var index = 0; index < producerErrors.Length; index++) AddDistinct(producerErrors[index]);
        AddDistinct(primary);
        for (var index = 0; index < cleanupCount; index++) AddDistinct(cleanup[index]);
        if (failures.Count > 1)
            throw new AggregateException("Long provider path cleanup unverified.", failures);
        if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        return checks;
    }
    private static async Task<int> CheckInventoryCreateFailurePreservationAsync(string root, HostOwnedDatabaseResources manager)
    {
        var checks = 0;
        void Check(bool value) { if (!value) throw new InvalidOperationException("inventory-create-failure-preservation"); checks++; }
        var data = Path.Combine(root, "inventory-create-failure-preservation");
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.inventory-create-failure", Version = "1.0.0" },
            "fixture", data, declaration, true, true);
        IServiceOwnedDatabaseInventoryLibraryV1? library = null;
        Task<OwnedDatabaseJsonStreamReceiptV1>? propagatedCreate = null, unpropagatedCreate = null;
        Task<OwnedDatabaseInventoryReceiptV1>? propagatedInventory = null, unpropagatedInventory = null;
        Exception? primary = null;
        try
        {
            library = owner.AcquireInventory("library");
            // The invalid ID fails in the issued host task with a neutral code distinct from Unavailable.
            propagatedInventory = library.EnumerateAsync((_, _) => throw new InvalidOperationException("unexpected-resource"),
                async (pass, token) =>
                {
                    propagatedCreate = pass.UseCreateNewJsonStreamAsync("invalid", (_, _, _) => Task.CompletedTask,
                        (_, _) => Task.CompletedTask, token);
                    await propagatedCreate.ConfigureAwait(false);
                });
            try { await propagatedInventory.ConfigureAwait(false); throw new InvalidOperationException("propagated-create-accepted"); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.InvalidInput &&
                error.InnerException is null && error.Data.Count == 0) { Check(true); }
            Check(propagatedCreate is { IsFaulted: true } && !Directory.Exists(Path.Combine(data, "library")));

            // A completed callback cannot convert its own failed issued create into healthy enumeration.
            unpropagatedInventory = library.EnumerateAsync((_, _) => throw new InvalidOperationException("unexpected-resource"),
                (pass, token) =>
                {
                    unpropagatedCreate = pass.UseCreateNewJsonStreamAsync("invalid", (_, _, _) => Task.CompletedTask,
                        (_, _) => Task.CompletedTask, token);
                    return Task.CompletedTask;
                });
            try { await unpropagatedInventory.ConfigureAwait(false); throw new InvalidOperationException("unpropagated-create-accepted"); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.Unavailable &&
                error.InnerException is null && error.Data.Count == 0) { Check(true); }
            Check(unpropagatedCreate is { IsFaulted: true } && !Directory.Exists(Path.Combine(data, "library")));
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            var failures = new List<Exception>();
            foreach (var issued in new[] { propagatedCreate, unpropagatedCreate })
                if (issued is not null)
                    try { await issued.ConfigureAwait(false); failures.Add(new InvalidOperationException("issued-create-unexpected-success")); }
                    catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.InvalidInput &&
                        error.InnerException is null && error.Data.Count == 0) { }
                    catch (Exception error) { failures.Add(error); }
            foreach (var original in new[] { propagatedInventory, unpropagatedInventory })
                if (original is not null)
                    try { await original.ConfigureAwait(false); failures.Add(new InvalidOperationException("inventory-unexpected-success")); }
                    catch (OwnedDatabaseResourceExceptionV1 error) when (
                        error.Code == (ReferenceEquals(original, propagatedInventory) ? OwnedDatabaseFailureV1.InvalidInput : OwnedDatabaseFailureV1.Unavailable) &&
                        error.InnerException is null && error.Data.Count == 0) { }
                    catch (Exception error) { failures.Add(error); }
            if (library is not null)
                try { var close = library.CloseAsync(); await close.ConfigureAwait(false); await library.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
            try { await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement(); }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) { if (primary is not null) failures.Insert(0, primary); throw new AggregateException("Inventory create failure cleanup unverified.", failures); }
        }
        return checks;
    }
    private static async Task<int> CheckInventoryUnawaitedCreateAsync(string root, HostOwnedDatabaseResources manager)
    {
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.inventory-unawaited", Version = "1.0.0" }, "fixture",
            Path.Combine(root, "inventory-unawaited"), declaration, true, true);
        var library = owner.AcquireInventory("library");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<OwnedDatabaseInventoryReceiptV1>? enumeration = null; Task<OwnedDatabaseJsonStreamReceiptV1>? creation = null;
        Task<OwnedDatabaseCloseResultV1>? close = null; IServiceOwnedDatabaseCompletePassV1? stale = null;
        Exception? primary = null; var closeRefused = false;
        try
        {
            enumeration = library.EnumerateAsync((_, _) => Task.CompletedTask, (pass, token) =>
            {
                stale = pass;
                creation = pass.UseCreateNewJsonStreamAsync("00000000000000000000000000000021", async (session, emitter, ct) =>
                {
                    using var connection = session.OpenConnection(); using var command = connection.CreateCommand();
                    command.CommandText = "CREATE TABLE fixture(value INTEGER); INSERT INTO fixture VALUES(7);"; command.ExecuteNonQuery();
                    Task issued;
                    using (ExecutionContext.SuppressFlow()) issued = Task.Run(() => emitter.EmitAsync(Empty(), ct));
                    await issued.ConfigureAwait(false);
                }, async (chunk, ct) =>
                {
                    try { _ = library.CloseAsync(); }
                    catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.ReentrantClose) { closeRefused = true; }
                    entered.TrySetResult(); await release.Task.ConfigureAwait(false);
                }, token);
                return Task.CompletedTask; // The issued original is deliberately not awaited here.
            });
            if (await Task.WhenAny(entered.Task, enumeration).ConfigureAwait(false) == enumeration && !entered.Task.IsCompleted)
            { await enumeration.ConfigureAwait(false); throw new InvalidOperationException("inventory-create-not-entered"); }
            if (enumeration.IsCompleted || creation is not { IsCompleted: false } || !closeRefused)
                throw new InvalidOperationException("inventory-unawaited-released");
            var refused = false;
            try { _ = stale!.UseCreateNewJsonStreamAsync("00000000000000000000000000000022", (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.StaleSession) { refused = true; }
            if (!refused) throw new InvalidOperationException("inventory-pass-not-revoked");
            close = library.CloseAsync();
            if (close.IsCompleted || !ReferenceEquals(close, library.CloseAsync())) throw new InvalidOperationException("inventory-original-close");
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            release.TrySetResult(); var failures = new List<Exception>();
            if (creation is not null) try { await creation.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (enumeration is not null) try { await enumeration.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { close ??= library.CloseAsync(); await close.ConfigureAwait(false); await library.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) { if (primary is not null) failures.Insert(0, primary); throw new AggregateException("Inventory unawaited cleanup unverified.", failures); }
        }
        return 4;
    }
    private static async Task<int> CheckInventoryTerminalCallbackAsync(string root, HostOwnedDatabaseResources manager)
    {
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var data = Path.Combine(root, "inventory-terminal-callback");
        var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.inventory-terminal-callback", Version = "1.0.0" },
            "fixture", data, declaration, true, true);
        var library = owner.AcquireInventory("library");
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<OwnedDatabaseInventoryReceiptV1>? enumeration = null;
        Task<OwnedDatabaseJsonStreamReceiptV1>? unexpectedCreate = null;
        IServiceOwnedDatabaseCompletePassV1? actualPass = null;
        Exception? primary = null; var producerCalls = 0; var refused = false; var noEffects = false;
        try
        {
            // Missing fresh root reaches afterComplete synchronously, then suspends
            // on THIS actual RCSA Task. No provider or fixture scheduler is substituted.
            enumeration = library.EnumerateAsync((_, _) => throw new InvalidOperationException("terminal-callback-empty-visitor"),
                (pass, _) => { actualPass = pass; return callback.Task; });
            const System.Reflection.BindingFlags nested = System.Reflection.BindingFlags.NonPublic;
            const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var libraryType = typeof(HostOwnedDatabaseResources).GetNestedType("Library", nested);
            var operationType = libraryType?.GetNestedType("InventoryOperation", nested);
            var gateField = libraryType?.GetField("gate", fields);
            var activeField = libraryType?.GetField("inventoryActive", fields);
            var originalField = operationType?.GetField("originalComplete", fields);
            var liveField = operationType?.GetField("passLive", fields);
            if (libraryType is null || operationType is null || library.GetType() != libraryType ||
                gateField?.DeclaringType != libraryType || gateField.FieldType != typeof(object) ||
                activeField?.DeclaringType != libraryType || activeField.FieldType != operationType ||
                originalField?.DeclaringType != operationType || originalField.FieldType != typeof(Task) ||
                liveField?.DeclaringType != operationType || liveField.FieldType != typeof(bool))
                throw new InvalidOperationException("terminal-callback-fixed-observation-shape");
            var sync = gateField.GetValue(library) ?? throw new InvalidOperationException("terminal-callback-no-gate");
            lock (sync)
            {
                var actual = activeField.GetValue(library);
                if (actual is null || actual.GetType() != operationType || actualPass is null ||
                    !ReferenceEquals(originalField.GetValue(actual), callback.Task) || liveField.GetValue(actual) is not true || enumeration.IsCompleted)
                    throw new InvalidOperationException("terminal-callback-original-not-registered");
                callback.SetResult();
                // The real callback Task is terminal; the host's revocation needs
                // this SAME gate, which this test holds only across synchronous work.
                if (!callback.Task.IsCompletedSuccessfully || liveField.GetValue(actual) is not true || enumeration.IsCompleted)
                    throw new InvalidOperationException("terminal-callback-window-not-established");
                try
                {
                    unexpectedCreate = actualPass.UseCreateNewJsonStreamAsync("00000000000000000000000000000031",
                        (_, _, _) => { Interlocked.Increment(ref producerCalls); return Task.CompletedTask; }, (_, _) => Task.CompletedTask);
                }
                catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.StaleSession && error.InnerException is null && error.Data.Count == 0)
                { refused = true; }
                noEffects = !Directory.Exists(Path.Combine(data, "library")) && Volatile.Read(ref producerCalls) == 0;
            }
            // An old implementation may have issued a real creation original.
            // Leave the gate before independently joining it and the host original.
            if (unexpectedCreate is not null) await unexpectedCreate.ConfigureAwait(false);
            await enumeration.ConfigureAwait(false);
            if (!refused || !noEffects || unexpectedCreate is not null || Directory.Exists(Path.Combine(data, "library")))
                throw new InvalidOperationException("terminal-callback-first-create-not-refused");
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            callback.TrySetResult(); var failures = new List<Exception>();
            if (unexpectedCreate is not null) try { await unexpectedCreate.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (enumeration is not null) try { await enumeration.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { var close = library.CloseAsync(); await close.ConfigureAwait(false); await library.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) { if (primary is not null) failures.Insert(0, primary); throw new AggregateException("Inventory terminal callback cleanup unverified.", failures); }
        }
        return 4;
    }
    private static async Task<int> CheckInventoryReturnedCallbackAsync(string root, HostOwnedDatabaseResources manager)
    {
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var data = Path.Combine(root, "inventory-returned-callback");
        var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.inventory-returned-callback", Version = "1.0.0" },
            "fixture", data, declaration, true, true);
        var library = owner.AcquireInventory("library");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<OwnedDatabaseInventoryReceiptV1>? enumeration = null;
        Task<OwnedDatabaseJsonStreamReceiptV1>? unexpectedCreate = null;
        Task? driver = null; IServiceOwnedDatabaseCompletePassV1? actualPass = null;
        Exception? primary = null; var producerCalls = 0; var refused = false; var noEffects = false;
        try
        {
            driver = Task.Run(async () =>
            {
                enumeration = library.EnumerateAsync((_, _) => throw new InvalidOperationException("returned-callback-empty-visitor"), (pass, _) =>
                {
                    actualPass = pass; entered.TrySetResult();
                    releaseReturn.Task.GetAwaiter().GetResult(); // Only this owned callback is held.
                    callback.SetResult(); return callback.Task;
                });
                await enumeration.ConfigureAwait(false);
            });
            if (await Task.WhenAny(entered.Task, driver).ConfigureAwait(false) == driver && !entered.Task.IsCompleted)
            { await driver.ConfigureAwait(false); throw new InvalidOperationException("returned-callback-not-entered"); }
            const System.Reflection.BindingFlags nested = System.Reflection.BindingFlags.NonPublic;
            const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var libraryType = typeof(HostOwnedDatabaseResources).GetNestedType("Library", nested);
            var operationType = libraryType?.GetNestedType("InventoryOperation", nested);
            var gateField = libraryType?.GetField("gate", fields);
            var activeField = libraryType?.GetField("inventoryActive", fields);
            var originalField = operationType?.GetField("originalComplete", fields);
            var returnedField = operationType?.GetField("returnedComplete", fields);
            var liveField = operationType?.GetField("passLive", fields);
            if (libraryType is null || operationType is null || library.GetType() != libraryType ||
                gateField?.DeclaringType != libraryType || gateField.FieldType != typeof(object) ||
                activeField?.DeclaringType != libraryType || activeField.FieldType != operationType ||
                originalField?.DeclaringType != operationType || originalField.FieldType != typeof(Task) ||
                returnedField?.DeclaringType != operationType || returnedField.FieldType != typeof(Task) ||
                liveField?.DeclaringType != operationType || liveField.FieldType != typeof(bool))
                throw new InvalidOperationException("returned-callback-fixed-observation-shape");
            var sync = gateField.GetValue(library) ?? throw new InvalidOperationException("returned-callback-no-gate");
            lock (sync)
            {
                var actual = activeField.GetValue(library);
                if (actual is null || actual.GetType() != operationType || actualPass is null ||
                    originalField.GetValue(actual) is not null || returnedField.GetValue(actual) is not null || liveField.GetValue(actual) is not true)
                    throw new InvalidOperationException("returned-callback-invocation-not-held");
                releaseReturn.TrySetResult();
                // Fixed READ-ONLY observation. returnedComplete is retained only
                // AFTER the real callback returns and its thread-local scope restores,
                // BEFORE the host waits to publish originalComplete under this gate.
                if (!SpinWait.SpinUntil(() => returnedField.GetValue(actual) is Task || driver.IsCompleted, TimeSpan.FromSeconds(10)) ||
                    driver.IsCompleted || !ReferenceEquals(returnedField.GetValue(actual), callback.Task) || !callback.Task.IsCompletedSuccessfully ||
                    originalField.GetValue(actual) is not null || liveField.GetValue(actual) is not true)
                    throw new InvalidOperationException("returned-callback-handoff-not-established");
                try
                {
                    unexpectedCreate = actualPass.UseCreateNewJsonStreamAsync("00000000000000000000000000000032",
                        (_, _, _) => { Interlocked.Increment(ref producerCalls); return Task.CompletedTask; }, (_, _) => Task.CompletedTask);
                }
                catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.StaleSession && error.InnerException is null && error.Data.Count == 0)
                { refused = true; }
                noEffects = !Directory.Exists(Path.Combine(data, "library")) && Volatile.Read(ref producerCalls) == 0;
            }
            if (unexpectedCreate is not null) await unexpectedCreate.ConfigureAwait(false);
            await driver.ConfigureAwait(false);
            if (!refused || !noEffects || unexpectedCreate is not null || Directory.Exists(Path.Combine(data, "library")))
                throw new InvalidOperationException("returned-callback-first-create-not-refused");
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            releaseReturn.TrySetResult(); var failures = new List<Exception>();
            if (unexpectedCreate is not null) try { await unexpectedCreate.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (driver is not null) try { await driver.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (enumeration is not null) try { await enumeration.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { var close = library.CloseAsync(); await close.ConfigureAwait(false); await library.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) { if (primary is not null) failures.Insert(0, primary); throw new AggregateException("Inventory returned callback cleanup unverified.", failures); }
        }
        return 4;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RunInventoryModuleScope(string root, HostOwnedDatabaseResources manager)
    {
        var package = MakeInventoryPackage(root, "inventory-module");
        var runtime = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "inventory-module-data"), new EventHub(), null, null, null, manager);
        try
        {
            if (runtime.Status.Count != 1 || !runtime.Status[0].Loaded) throw new InvalidOperationException("inventory-module-load");
            var weak = new WeakReference(runtime); var context = ContextAt(package);
            var result = runtime.CommandFor("resource.inventory.list")!.ExecuteAsync("resource.inventory.list", Empty(), default).GetAwaiter().GetResult();
            if (result is not JsonElement data || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 0)
                throw new InvalidOperationException("inventory-module-empty-list");
            return [weak, context];
        }
        finally { runtime.Dispose(); }
    }
    private static Func<(int Owners, int Resources, int Observations)> CaptureOwnershipGraph()
    {
        // Same approved bounded host graph seam as the physical foundation fixture.
        var registry = HostPhysicalResourceOwnership.Shared; var type = typeof(HostPhysicalResourceOwnership);
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var owners = type.GetField("owners", flags); var resources = type.GetField("resources", flags); var gate = type.GetField("gate", flags);
        if (owners?.FieldType != typeof(List<HostPhysicalResourceOwnership.Owner>) || resources?.FieldType != typeof(List<HostPhysicalResourceOwnership.Resource>) || gate?.FieldType != typeof(object))
            throw new InvalidOperationException("inventory-fixed-graph-shape");
        var sync = gate.GetValue(registry)!;
        return () =>
        {
            lock (sync)
            {
                var os = (List<HostPhysicalResourceOwnership.Owner>)owners.GetValue(registry)!;
                var rs = (List<HostPhysicalResourceOwnership.Resource>)resources.GetValue(registry)!;
                return (os.Count, rs.Count, rs.Sum(resource => resource.Custody.Count));
            }
        };
    }
    private static string MakeInventoryPackage(string root, string label)
    {
        var package = MakePackage(root, label, "resource.inventory");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName)));
        var manifest = CerebralJson.Read<ServicePluginManifest>(document.RootElement);
        manifest.RequiredHostFacets!.Add(ServiceOwnedDatabaseJsonStreamContractV1.RequiredHostFacet);
        manifest.RequiredHostFacets.Add(ServiceOwnedDatabaseInventoryContractV1.RequiredHostFacet);
        File.WriteAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName), JsonSerializer.Serialize(manifest, CerebralJson.Options));
        File.WriteAllText(Path.Combine(package, ServiceOwnedDatabaseJsonStreamContractV1.DeclarationFileName),
            "{\"schemaVersion\":1,\"packageId\":\"resource.inventory\",\"packageVersion\":\"1.0.0\",\"minimumStreamImplementationVersion\":\"1.0.0\",\"outerResultBudgetPolicyVersion\":1}");
        File.WriteAllText(Path.Combine(package, ServiceOwnedDatabaseInventoryContractV1.DeclarationFileName),
            "{\"schemaVersion\":1,\"packageId\":\"resource.inventory\",\"packageVersion\":\"1.0.0\",\"minimumInventoryImplementationVersion\":\"1.0.0\",\"layoutPolicyVersion\":1}");
        return package;
    }
    private static void CheckInventoryAdmission(string root, HostOwnedDatabaseResources manager, Action<bool> check)
    {
        var package = MakeInventoryPackage(root, "inventory-admission"); var path = Path.Combine(package, ServiceOwnedDatabaseInventoryContractV1.DeclarationFileName);
        var valid = File.ReadAllText(path);
        File.WriteAllText(path, valid.Replace("1.0.0\",\"layout", "99.0.0\",\"layout", StringComparison.Ordinal));
        using (var refused = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "inventory-admission-data"), new EventHub(), null, null, null, manager))
            check(refused.Status.Count == 1 && !refused.Status[0].Loaded && refused.CommandFor("resource.inventory.list") is null);
        File.Delete(path);
        using (var absent = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "inventory-absent-data"), new EventHub(), null, null, null, manager))
            check(absent.Status.Count == 1 && !absent.Status[0].Loaded && absent.CommandFor("resource.inventory.list") is null);
        File.WriteAllText(path, valid);
        using var legacy = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "inventory-legacy-data"), new EventHub());
        check(legacy.Status.Count == 1 && !legacy.Status[0].Loaded);
    }
    private sealed class StreamMetadataSession : IServiceOwnedDatabaseSessionV1
    {
        public IReadOnlyList<string> ListResourceIds() => Array.Empty<string>();
        public DbConnection OpenConnection(string id, OwnedDatabaseOpenModeV1 mode) => throw new InvalidOperationException("metadata-only-control");
    }
    private static async Task<int> CheckJsonStreamsAsync(string root, HostOwnedDatabaseResources manager)
    {
        var checks = 0;
        void Check(bool value) { if (!value) throw new InvalidOperationException("owned-json-stream-control"); checks++; }
        async Task Refuse(Func<Task> action, OwnedDatabaseFailureV1 expected)
        {
            try { await action().ConfigureAwait(false); }
            catch (OwnedDatabaseResourceExceptionV1 error) { Check(error.Code == expected && error.InnerException is null && error.Data.Count == 0); return; }
            throw new InvalidOperationException("owned-json-stream-refusal-missing");
        }
        var session = new StreamMetadataSession();
        IServiceOwnedDatabaseJsonEmitterV1? stale = null;
        var flow = new HostOwnedDatabaseResources.JsonStreamOperation(async (_, emitter, token) =>
        {
            stale = emitter;
            await emitter.EmitAsync(Empty(), token).ConfigureAwait(false);
            await emitter.EmitAsync(CerebralJson.Element("second"), token).ConfigureAwait(false);
        }, (_, _) => Task.CompletedTask);
        var receipt = await flow.RunAsync(session, default).ConfigureAwait(false);
        Check(receipt.ChunksAccepted == 2 && receipt.ChunksDelivered == 2 && receipt.Utf8BytesDelivered == 10);
        await Refuse(() => stale!.EmitAsync(Empty()), OwnedDatabaseFailureV1.StaleSession).ConfigureAwait(false);
        Check(!flow.CleanupFailed);
        // Exact chunk boundaries; neither a full source graph nor a cell is clipped.
        foreach (var text in new[] { new string('x', 1048575), "[" + string.Join(',', Enumerable.Repeat("0", 32768)) + "]" })
        {
            var chunk = text[0] == '[' ? JsonDocument.Parse(text) : JsonDocument.Parse(JsonSerializer.Serialize(text));
            using (chunk)
            {
                var invalid = new HostOwnedDatabaseResources.JsonStreamOperation((_, emitter, _) => emitter.EmitAsync(chunk.RootElement), (_, _) => Task.CompletedTask);
                await Refuse(() => invalid.RunAsync(session, default), OwnedDatabaseFailureV1.LimitExceeded).ConfigureAwait(false);
            }
        }
        using (var atLimit = JsonDocument.Parse(JsonSerializer.Serialize(new string('x', 1048574))))
        {
            var exact = new HostOwnedDatabaseResources.JsonStreamOperation((_, emitter, _) => emitter.EmitAsync(atLimit.RootElement), (_, _) => Task.CompletedTask);
            Check((await exact.RunAsync(session, default).ConfigureAwait(false)).Utf8BytesDelivered == 1048576);
        }
        // Null/synchronous callback faults remain neutral and terminal.
        foreach (var mode in new[] { 0, 1, 2, 3 })
        {
            var invalid = new HostOwnedDatabaseResources.JsonStreamOperation(
                (_, emitter, _) => mode == 0 ? null! : mode == 1 ? throw new InvalidOperationException("not-exported") : emitter.EmitAsync(Empty()),
                (_, _) => mode == 2 ? null! : throw new InvalidOperationException("not-exported"));
            await Refuse(() => invalid.RunAsync(session, default), OwnedDatabaseFailureV1.CallbackFailed).ConfigureAwait(false);
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backpressure = false; Task? unawaited = null;
        var pending = new HostOwnedDatabaseResources.JsonStreamOperation((_, emitter, _) =>
        {
            unawaited = emitter.EmitAsync(Empty());
            try { _ = emitter.EmitAsync(Empty()); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.LimitExceeded) { backpressure = true; }
            return Task.CompletedTask;
        }, async (_, _) => { entered.TrySetResult(); await release.Task.ConfigureAwait(false); });
        var original = pending.RunAsync(session, default);
        try
        {
            if (await Task.WhenAny(entered.Task, original).ConfigureAwait(false) == original && !entered.Task.IsCompleted)
            { await original.ConfigureAwait(false); throw new InvalidOperationException("stream-consumer-not-entered"); }
            Check(backpressure && unawaited is { IsCompleted: false } && !original.IsCompleted);
        }
        finally { release.TrySetResult(); await original.ConfigureAwait(false); }
        Check(unawaited!.IsCompletedSuccessfully);
        using (var cancel = new CancellationTokenSource())
        {
            var cancellationSeen = false;
            var canceled = new HostOwnedDatabaseResources.JsonStreamOperation((_, emitter, token) => emitter.EmitAsync(Empty(), token),
                async (_, token) => { cancel.Cancel(); try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); } catch (OperationCanceledException) { cancellationSeen = true; throw; } });
            var canceledTask = canceled.RunAsync(session, cancel.Token);
            try { await canceledTask.ConfigureAwait(false); throw new InvalidOperationException("stream-cancellation-missing"); }
            catch (OperationCanceledException) { Check(cancellationSeen && canceledTask.IsCompleted); }
        }
        using (var duplicate = JsonDocument.Parse("{\"a\":0,\"a\":1}"))
        {
            var invalid = new HostOwnedDatabaseResources.JsonStreamOperation((_, emitter, _) => emitter.EmitAsync(duplicate.RootElement), (_, _) => Task.CompletedTask);
            await Refuse(() => invalid.RunAsync(session, default), OwnedDatabaseFailureV1.InvalidInput).ConfigureAwait(false);
        }
        var producerCanceled = false;
        var fault = new HostOwnedDatabaseResources.JsonStreamOperation(async (_, emitter, token) =>
        {
            try { await emitter.EmitAsync(Empty(), token).ConfigureAwait(false); }
            catch (OwnedDatabaseResourceExceptionV1) { producerCanceled = token.IsCancellationRequested; throw; }
        }, (_, _) => Task.FromException(new InvalidOperationException("not-exported")));
        await Refuse(() => fault.RunAsync(session, default), OwnedDatabaseFailureV1.CallbackFailed).ConfigureAwait(false);
        Check(producerCanceled && !fault.CleanupFailed);
        using (var fit = JsonDocument.Parse(JsonSerializer.Serialize(new string('x', LocalWorkerProtocol.MaximumFrameBytes - 39))))
        {
            var detached = HostOwnedDatabaseResources.DetachOuterCommand(fit.RootElement);
            using var frame = new MemoryStream();
            var write = LocalWorkerProtocol.WriteAsync(frame, CommandResult.Ok(detached)); await write.ConfigureAwait(false);
            Check(write.IsCompletedSuccessfully && frame.Length == LocalWorkerProtocol.MaximumFrameBytes + 4L);
        }
        using (var over = JsonDocument.Parse(JsonSerializer.Serialize(new string('x', LocalWorkerProtocol.MaximumFrameBytes - 38))))
        {
            using var frame = new MemoryStream(); var refused = false;
            try { await LocalWorkerProtocol.WriteAsync(frame, CommandResult.Ok(over.RootElement)).ConfigureAwait(false); }
            catch (InvalidDataException) { refused = true; }
            Check(refused && frame.Length == 0);
            refused = false;
            try { _ = HostOwnedDatabaseResources.DetachOuterCommand(over.RootElement); } catch (InvalidDataException) { refused = true; }
            Check(refused);
        }
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var v1 = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.stream-v1", Version = "1.0.0" }, "fixture",
            Path.Combine(root, "stream-v1"), declaration);
        var v1Library = v1.Acquire("library"); Exception? v1Primary = null;
        try
        {
            using var graph = JsonDocument.Parse(AdmissionFixturePlugin.LargeStreamGraph());
            await Refuse(() => v1Library.UseAsync((_, _) => Task.FromResult(graph.RootElement)), OwnedDatabaseFailureV1.LimitExceeded).ConfigureAwait(false);
            await Refuse(() => v1.CommandAsync(() => Task.FromResult<object?>(graph.RootElement)), OwnedDatabaseFailureV1.LimitExceeded).ConfigureAwait(false);
            await Refuse(() => ((IServiceOwnedDatabaseJsonStreamLibraryV1)v1Library).UseJsonStreamAsync((_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask), OwnedDatabaseFailureV1.Unavailable).ConfigureAwait(false);
        }
        catch (Exception error) { v1Primary = error; throw; }
        finally
        {
            var failures = new List<Exception>();
            try { await v1Library.CloseAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await v1.CloseAsync().ConfigureAwait(false); v1.CompleteRetirement(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0)
            { if (v1Primary is not null) failures.Insert(0, v1Primary); throw new AggregateException("Stream v1 control cleanup unverified.", failures); }
        }
        var oldText = new string('a', 32767) + char.ConvertFromUtf32(128512) + "tail";
        var rawTool = new ToolResult(true, oldText, false, new ToolGenerationRequest("fixture", "fixture.sink", Empty()), true)
        { Evidence = new(ToolExecutionOutcome.Unknown, "fixture"), RequiredSuccessfulTools = ["fixture.done"] };
        var limitedTool = Cerebral.Tools.ToolDispatcher.ApplyExtensionOutputPolicyV1(rawTool);
        Check(!limitedTool.Success && limitedTool.Truncated && limitedTool.Content == oldText[..32768] &&
            ReferenceEquals(limitedTool.Generation, rawTool.Generation) && ReferenceEquals(limitedTool.Evidence, rawTool.Evidence) &&
            ReferenceEquals(limitedTool.RequiredSuccessfulTools, rawTool.RequiredSuccessfulTools) && limitedTool.CompleteAssignment);
        checks += await CheckSuppressedDeliveryCloseAsync(root, manager).ConfigureAwait(false);
        CheckStreamAbsencePolicy(root, Check);
        CheckStreamAdmission(root, manager, Check);
        var module = RunStreamModuleScope(root, manager);
        CollectTwenty(); Check(module.All(value => !value.IsAlive));
        checks += await CheckStreamCloseAndCellAsync(root, manager).ConfigureAwait(false);
        return checks;
    }
    private static async Task<int> CheckSuppressedDeliveryCloseAsync(string root, HostOwnedDatabaseResources manager)
    {
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.suppressed-stream", Version = "1.0.0" }, "fixture",
            Path.Combine(root, "suppressed-stream"), declaration, true);
        var library = owner.AcquireStream("library");
        Task<OwnedDatabaseJsonStreamReceiptV1>? use = null; Task<OwnedDatabaseCloseResultV1>? unexpectedClose = null;
        Task? background = null; Task? secondBackground = null;
        Task<OwnedDatabaseJsonStreamReceiptV1>? secondUse = null;
        IServiceOwnedDatabaseSessionV1? observedSession = null; Exception? primary = null;
        var closeRefused = false; var noSqlAuthority = false;
        try
        {
            use = library.UseJsonStreamAsync(async (session, emitter, token) =>
            {
                // Undo on this thread BEFORE awaiting. The background emission is
                // legitimate; only close reentrancy gets an explicit host binding.
                using (ExecutionContext.SuppressFlow())
                    background = Task.Run(() => emitter.EmitAsync(Empty(), token));
                await background.ConfigureAwait(false);
            }, (chunk, token) =>
            {
                try { unexpectedClose = library.CloseAsync(); } // Never await a wrong self-close.
                catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.ReentrantClose) { closeRefused = true; }
                return Task.CompletedTask;
            });
            await use.ConfigureAwait(false);
            if (!closeRefused) throw new InvalidOperationException("suppressed-delivery-close-not-refused");
            // An old wrong close can settle in finally after consumer/use return;
            // a correct refusal must not have changed Open or cached close state.
            await library.UseAsync((session, token) => Task.FromResult(Empty())).ConfigureAwait(false);
            // Independently demonstrate the close token did not grant the original
            // use's ambient session authority to a suppressed worker.
            secondUse = library.UseJsonStreamAsync(async (session, emitter, token) =>
            {
                observedSession = session;
                using (ExecutionContext.SuppressFlow())
                    secondBackground = Task.Run(() => emitter.EmitAsync(Empty(), token));
                await secondBackground.ConfigureAwait(false);
            }, (chunk, token) =>
            {
                // This executes INSIDE the close-only scope, still without the
                // original use's SQL ambient token.
                try { _ = observedSession!.ListResourceIds(); }
                catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.StaleSession) { noSqlAuthority = true; }
                return Task.CompletedTask;
            });
            await secondUse.ConfigureAwait(false);
            if (!noSqlAuthority) throw new InvalidOperationException("suppressed-delivery-minted-sql-authority");
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            var failures = new List<Exception>();
            if (background is not null) try { await background.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (secondBackground is not null) try { await secondBackground.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (secondUse is not null) try { await secondUse.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (use is not null) try { await use.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (unexpectedClose is not null) try { await unexpectedClose.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await library.CloseAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0)
            { if (primary is not null) failures.Insert(0, primary); throw new AggregateException("Suppressed delivery cleanup unverified.", failures); }
        }
        return 4;
    }
    private static void CheckStreamAbsencePolicy(string root, Action<bool> check)
    {
        var package = MakePackage(root, "stream-absence-policy");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName)));
        var manifest = CerebralJson.Read<ServicePluginManifest>(document.RootElement);
        check(!HostDatabaseJsonStreamDeclaration.Read(package, manifest)); // Initial false observation.
        ServicePluginRuntime.RequireJsonStreamDeclarationCurrent(package, manifest, null);
        ServicePluginRuntime.RequireJsonStreamDeclarationCurrent(package, manifest, null); // Unchanged absence remains valid.
        var downstreamAdmission = 0;
        File.WriteAllText(Path.Combine(package, ServiceOwnedDatabaseJsonStreamContractV1.DeclarationFileName),
            "{\"schemaVersion\":1,\"packageId\":\"resource.control\",\"packageVersion\":\"1.0.0\",\"minimumStreamImplementationVersion\":\"1.0.0\",\"outerResultBudgetPolicyVersion\":1}");
        var refused = false;
        try
        {
            ServicePluginRuntime.RequireJsonStreamDeclarationCurrent(package, manifest, null);
            downstreamAdmission++; // Helper boundary continuation, not an actual constructor claim.
        }
        catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.Unavailable &&
            error.InnerException is null && error.Data.Count == 0) { refused = true; }
        check(refused && downstreamAdmission == 0);
        var present = MakeStreamPackage(root, "stream-absence-held-positive");
        using var presentDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(present, ServicePluginRuntime.ManifestFileName)));
        var presentManifest = CerebralJson.Read<ServicePluginManifest>(presentDocument.RootElement);
        using var held = HostDatabaseJsonStreamDeclaration.Open(present, presentManifest);
        if (held is null) throw new InvalidOperationException("stream-absence-present-held-missing");
        ServicePluginRuntime.RequireJsonStreamDeclarationCurrent(present, presentManifest, held);
        check(true);
    }
    private static void CheckStreamAdmission(string root, HostOwnedDatabaseResources manager, Action<bool> check)
    {
        var package = MakeStreamPackage(root, "stream-admission");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName)));
        var manifest = CerebralJson.Read<ServicePluginManifest>(document.RootElement);
        var path = Path.Combine(package, ServiceOwnedDatabaseJsonStreamContractV1.DeclarationFileName);
        var valid = File.ReadAllText(path);
        check(HostDatabaseJsonStreamDeclaration.Read(package, manifest));
        // Helper-level custody control. Runtime integration ordering is reviewed
        // separately: it owns its own scope across both fingerprints/constructor.
        var replacement = path + ".replacement"; var retired = path + ".retired";
        using (var writer = new FileStream(replacement, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            var replacementBytes = System.Text.Encoding.UTF8.GetBytes(valid + "\n"); writer.Write(replacementBytes);
        }
        using (var held = HostDatabaseJsonStreamDeclaration.Open(package, manifest))
        {
            if (held is null) throw new InvalidOperationException("stream-held-declaration-missing");
            held.RequireCurrent(); var writeRefused = false; var substituteRefused = false;
            try { using var unexpected = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
            catch (IOException error) when ((error.HResult & 0xffff) == 32) { writeRefused = true; }
            check(writeRefused);
            try { File.Move(path, retired); }
            catch (IOException error) when ((error.HResult & 0xffff) == 32) { substituteRefused = true; }
            check(substituteRefused);
            held.RequireCurrent();
        }
        // No repair/adoption: these normal owned-input changes occur only after
        // the successfully released scope. A fresh read validates new actual bytes.
        File.Move(path, retired); File.Move(replacement, path);
        check(HostDatabaseJsonStreamDeclaration.Read(package, manifest));

        var bad = new[]
        {
            valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":1.0", StringComparison.Ordinal),
            valid.Replace("\"packageId\":", "\"PackageId\":", StringComparison.Ordinal),
            valid.Replace("\"packageVersion\":\"1.0.0\"", "\"packageVersion\":\"2.0.0\"", StringComparison.Ordinal),
            valid.Replace("1.0.0\",\"outerResult", "99.0.0\",\"outerResult", StringComparison.Ordinal),
            valid.Replace("\"outerResultBudgetPolicyVersion\":1", "\"outerResultBudgetPolicyVersion\":2", StringComparison.Ordinal),
            valid.Replace("{", "{\"schemaVersion\":1,", StringComparison.Ordinal),
            valid.Replace("{", "{\"unknown\":0,", StringComparison.Ordinal)
        };
        foreach (var value in bad)
        {
            File.WriteAllText(path, value); var refused = false;
            try { _ = HostDatabaseJsonStreamDeclaration.Read(package, manifest); } catch { refused = true; }
            check(refused);
            using var runtime = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "stream-admission-data"), new EventHub(), null, null, null, manager);
            check(runtime.Status.Count == 1 && !runtime.Status[0].Loaded && runtime.CommandFor("resource.stream.large") is null);
        }
        File.WriteAllBytes(path, [0xff]);
        try { _ = HostDatabaseJsonStreamDeclaration.Read(package, manifest); check(false); } catch (System.Text.DecoderFallbackException) { check(true); }
        File.WriteAllText(path, valid);
        manifest.RequiredHostFacets!.Remove(ServiceOwnedDatabaseJsonStreamContractV1.RequiredHostFacet);
        try { _ = HostDatabaseJsonStreamDeclaration.Read(package, manifest); check(false); } catch (OwnedDatabaseResourceExceptionV1) { check(true); }
        manifest.RequiredHostFacets.Add(ServiceOwnedDatabaseJsonStreamContractV1.RequiredHostFacet);
        manifest.RequiredHostFacets.Remove(ServiceOwnedDatabaseContractV1.RequiredHostFacet);
        try { _ = HostDatabaseJsonStreamDeclaration.Read(package, manifest); check(false); } catch (OwnedDatabaseResourceExceptionV1) { check(true); }
        manifest.RequiredHostFacets.Add(ServiceOwnedDatabaseContractV1.RequiredHostFacet);
        File.Delete(path); // Owned test input only, before any successful module load.
        try { _ = HostDatabaseJsonStreamDeclaration.Read(package, manifest); check(false); } catch (OwnedDatabaseResourceExceptionV1) { check(true); }
        File.WriteAllText(path, valid);
    }
    private static string MakeStreamPackage(string root, string label)
    {
        var package = MakePackage(root, label, "resource.stream");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName)));
        var manifest = CerebralJson.Read<ServicePluginManifest>(document.RootElement);
        manifest.RequiredHostFacets!.Add(ServiceOwnedDatabaseJsonStreamContractV1.RequiredHostFacet);
        File.WriteAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName), JsonSerializer.Serialize(manifest, CerebralJson.Options));
        File.WriteAllText(Path.Combine(package, ServiceOwnedDatabaseJsonStreamContractV1.DeclarationFileName),
            "{\"schemaVersion\":1,\"packageId\":\"resource.stream\",\"packageVersion\":\"1.0.0\",\"minimumStreamImplementationVersion\":\"1.0.0\",\"outerResultBudgetPolicyVersion\":1}");
        return package;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RunStreamModuleScope(string root, HostOwnedDatabaseResources manager)
    {
        var package = MakeStreamPackage(root, "stream-module");
        var runtime = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "stream-module-data"), new EventHub(), null, null, null, manager);
        try
        {
            if (runtime.Status.Count != 1 || !runtime.Status[0].Loaded) throw new InvalidOperationException("stream-module-load");
            var weak = new WeakReference(runtime); var context = ContextAt(package);
            var result = runtime.CommandFor("resource.stream.large")!.ExecuteAsync("resource.stream.large", Empty(), default).GetAwaiter().GetResult();
            if (result is not JsonElement data || EncodingBytes(data) <= 1048576 || CountNodes(data) != 50363)
                throw new InvalidOperationException("stream-large-result-shape");
            using (var full = new MemoryStream())
            {
                var original = LocalWorkerProtocol.WriteAsync(full, CommandResult.Ok(data)); original.GetAwaiter().GetResult();
                if (!original.IsCompletedSuccessfully || full.Length > LocalWorkerProtocol.MaximumFrameBytes + 4L)
                    throw new InvalidOperationException("stream-full-frame");
            }
            var refused = false;
            try { runtime.CommandFor("resource.stream.over-frame")!.ExecuteAsync("resource.stream.over-frame", Empty(), default).GetAwaiter().GetResult(); }
            catch (OwnedDatabaseResourceExceptionV1) { refused = true; }
            if (!refused) throw new InvalidOperationException("stream-over-frame");
            refused = false;
            try { runtime.CommandFor("resource.stream.failure")!.ExecuteAsync("resource.stream.failure", Empty(), default).GetAwaiter().GetResult(); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.CallbackFailed && error.InnerException is null && error.Data.Count == 0) { refused = true; }
            if (!refused) throw new InvalidOperationException("stream-module-fault-neutrality");
            var extension = runtime.ToolExtensions.Single();
            var tool = extension.ExecuteAsync(new ToolCall("fixture.stream", Empty()),
                new ToolExecutionContext(new AgentProfile(), "fixture", "fixture"), default).GetAwaiter().GetResult();
            if (tool.Content != new string('q', 32768) || !tool.Truncated || tool.Generation?.SinkToolName != "fixture.sink" ||
                EncodingBytes(tool.Generation.SinkArguments) <= 1048576 ||
                !tool.CompleteAssignment || tool.Evidence?.ProviderId != "fixture" || tool.RequiredSuccessfulTools?.Single() != "fixture.done")
                throw new InvalidOperationException("stream-tool-policy-metadata");
            return [weak, context];
        }
        finally { runtime.Dispose(); }
    }
    private static int EncodingBytes(JsonElement value) => System.Text.Encoding.UTF8.GetByteCount(value.GetRawText());
    private static int CountNodes(JsonElement value) => 1 + (value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().Sum(CountNodes) : value.ValueKind == JsonValueKind.Object
            ? value.EnumerateObject().Sum(property => CountNodes(property.Value)) : 0);
    private static async Task<int> CheckStreamCloseAndCellAsync(string root, HostOwnedDatabaseResources manager)
    {
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.stream", Version = "1.0.0" }, "fixture",
            Path.Combine(root, "stream-cell"), declaration, true);
        var library = owner.AcquireStream("library"); var reentrant = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<OwnedDatabaseJsonStreamReceiptV1>? use = null; Task<OwnedDatabaseCloseResultV1>? close = null;
        var result = new System.Text.StringBuilder(); var reads = 0; Exception? primary = null;
        try
        {
            var submitted = 0; var sinkFailed = false;
            try
            {
                await library.UseJsonStreamAsync(async (session, emitter, token) =>
                {
                    submitted++;
                    using var connection = session.OpenConnection("00000000000000000000000000000003", OwnedDatabaseOpenModeV1.CreateNew);
                    using var command = connection.CreateCommand();
                    command.CommandText = "CREATE TABLE committed(value INTEGER); INSERT INTO committed VALUES(1);";
                    command.ExecuteNonQuery();
                    await emitter.EmitAsync(Empty(), token).ConfigureAwait(false);
                }, (_, _) => Task.FromException(new InvalidOperationException("not-exported"))).ConfigureAwait(false);
            }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.CallbackFailed) { sinkFailed = true; }
            var committedCount = await library.UseAsync((session, token) =>
            {
                using var connection = session.OpenConnection("00000000000000000000000000000003", OwnedDatabaseOpenModeV1.Existing);
                using var command = connection.CreateCommand(); command.CommandText = "SELECT count(*) FROM committed;";
                return Task.FromResult(CerebralJson.Element((long)command.ExecuteScalar()!));
            }).ConfigureAwait(false);
            if (!sinkFailed || submitted != 1 || committedCount.GetInt64() != 1) throw new InvalidOperationException("stream-postcommit-no-replay");
            use = library.UseJsonStreamAsync(async (session, emitter, token) =>
            {
                using var connection = session.OpenConnection("00000000000000000000000000000002", OwnedDatabaseOpenModeV1.CreateNew);
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE fragment(value TEXT); INSERT INTO fragment VALUES(printf('%.*c',4095,'a') || char(128512) || printf('%.*c',1100000,'b'));";
                command.ExecuteNonQuery(); command.CommandText = "WITH RECURSIVE n(x) AS (VALUES(0) UNION ALL SELECT x+1 FROM n WHERE x<4999) SELECT CASE WHEN x=0 THEN value ELSE '' END FROM n,fragment ORDER BY x;";
                using var reader = command.ExecuteReader(); reads++;
                if (!reader.Read()) throw new InvalidOperationException("stream-cell-row");
                var buffer = new char[4096]; long offset = 0;
                while (true)
                {
                    var count = (int)reader.GetChars(0, offset, buffer, 0, buffer.Length); if (count == 0) break;
                    var bytes = new byte[count * 2];
                    for (var i = 0; i < count; i++) { bytes[2 * i] = (byte)buffer[i]; bytes[2 * i + 1] = (byte)(buffer[i] >> 8); }
                    await emitter.EmitAsync(CerebralJson.Element(Convert.ToBase64String(bytes)), token).ConfigureAwait(false);
                    offset += count;
                }
                var rows = 1;
                while (reader.Read())
                {
                    if (reader.GetString(0) != "") throw new InvalidOperationException("stream-cell-tail-row");
                    rows++;
                }
                if (rows != 5000) throw new InvalidOperationException("stream-synchronous-read-count");
            }, async (chunk, consumerToken) =>
            {
                try { _ = library.CloseAsync(); }
                catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.ReentrantClose) { reentrant = true; }
                var bytes = Convert.FromBase64String(chunk.GetString()!);
                for (var i = 0; i < bytes.Length; i += 2) result.Append((char)(bytes[i] | bytes[i + 1] << 8));
                entered.TrySetResult(); await release.Task.ConfigureAwait(false);
            });
            if (await Task.WhenAny(entered.Task, use).ConfigureAwait(false) == use && !entered.Task.IsCompleted)
            { await use.ConfigureAwait(false); throw new InvalidOperationException("stream-cell-consumer-not-entered"); }
            close = library.CloseAsync();
            if (!ReferenceEquals(close, library.CloseAsync()) || close.IsCompleted || use.IsCompleted) throw new InvalidOperationException("stream-close-original");
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            release.TrySetResult(); var failures = new List<Exception>();
            if (use is not null) try { await use.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { close ??= library.CloseAsync(); await close.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0)
            { if (primary is not null) failures.Insert(0, primary); throw new AggregateException("Stream control cleanup unverified.", failures); }
        }
        if (!reentrant || reads != 1 || result.ToString() != new string('a',4095) + char.ConvertFromUtf32(128512) + new string('b',1100000))
            throw new InvalidOperationException("stream-cell-lossless");
        return 4;
    }
    private static async Task<int> CheckOriginalCloseAsync(string root, HostOwnedDatabaseResources manager)
    {
        var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
        var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.sdk", Version = "1.0.0" },
            "fixture", Path.Combine(root, "sdk-data"), declaration);
        var library = owner.Acquire("library");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        Task<JsonElement>? originalCallback = null, use = null;
        Task<OwnedDatabaseCloseResultV1>? originalClose = null;
        OwnedDatabaseCloseResultV1? outcome = null;
        var reentrant = false; var checks = 0; Exception? primary = null;
        try
        {
            use = library.UseAsync((session, token) => originalCallback = Callback(), cancellation.Token);
            // A known early task failure must not strand a milestone wait.
            if (await Task.WhenAny(entered.Task, use).ConfigureAwait(false) == use && !entered.Task.IsCompleted)
            { await use.ConfigureAwait(false); throw new InvalidOperationException("owned-sdk-callback-not-entered"); }
            await entered.Task.ConfigureAwait(false);
            originalClose = library.CloseAsync();
            if (!ReferenceEquals(originalClose, library.CloseAsync()) || originalClose.IsCompleted || originalCallback is null || originalCallback.IsCompleted)
                throw new InvalidOperationException("owned-sdk-original-close-reservation");
            checks++;
            cancellation.Cancel();
            if (use.IsCompleted || originalClose.IsCompleted) throw new InvalidOperationException("owned-sdk-cancellation-released-original");
            checks++;
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            release.TrySetResult();
            var cleanup = new List<Exception>();
            if (use is not null) try { await use.ConfigureAwait(false); } catch (Exception error) { cleanup.Add(error); }
            try { originalClose ??= library.CloseAsync(); outcome = await originalClose.ConfigureAwait(false); } catch (Exception error) { cleanup.Add(error); }
            try { await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement(); } catch (Exception error) { cleanup.Add(error); }
            if (cleanup.Count != 0)
            { if (primary is not null) cleanup.Insert(0, primary); throw new AggregateException("Owned close control cleanup unverified.", cleanup); }
        }
        if (!reentrant || use is null || !use.IsCompleted || outcome?.State != OwnedDatabaseCloseStateV1.Closed || !ReferenceEquals(originalClose, library.CloseAsync()))
            throw new InvalidOperationException("owned-sdk-reentrant-original-close");
        checks++;
        return checks;
        async Task<JsonElement> Callback()
        {
            entered.TrySetResult(); await release.Task.ConfigureAwait(false);
            try { _ = library.CloseAsync(); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.ReentrantClose) { reentrant = true; }
            return Empty();
        }
    }
    private static async Task<int> CheckCanonicalCommandOrderingAsync(string root, HostOwnedDatabaseResources manager)
    {
        var checks = 0;
        foreach (var kind in new[] { "result", "fault", "cancel" })
        {
            var declaration = new HostDatabaseDeclaration(Array.AsReadOnly(new[] { new HostDatabaseLibraryDeclaration("library", "library", "ProgrammingProject.db") }));
            var owner = manager.RegisterPackage(new ServicePluginManifest { Id = "fixture.order." + kind, Version = "1.0.0" },
                "fixture", Path.Combine(root, "order-" + kind), declaration);
            var original = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var canonical = owner.CommandAsync(() => original.Task);
            var observedClose = Task.Run(async () =>
            {
                try { await original.Task.ConfigureAwait(false); } catch { }
                await owner.CloseAsync().ConfigureAwait(false);
                return canonical.IsCompleted;
            });
            try
            {
                if (kind == "result") original.TrySetResult(Empty());
                else if (kind == "fault") original.TrySetException(new InvalidOperationException("controlled-command-fault"));
                else original.TrySetCanceled(new CancellationToken(true));
                if (!await observedClose.ConfigureAwait(false)) throw new InvalidOperationException("canonical-command-not-terminal-before-close");
                checks++;
                try { await canonical.ConfigureAwait(false); if (kind != "result") throw new InvalidOperationException("canonical-outcome-missing"); }
                catch (OwnedDatabaseResourceExceptionV1 error) when (kind == "fault" && error.Code == OwnedDatabaseFailureV1.CallbackFailed) { }
                catch (OperationCanceledException) when (kind == "cancel") { }
                checks++;
            }
            finally
            {
                original.TrySetCanceled(new CancellationToken(true));
                await observedClose.ConfigureAwait(false);
                // Host-only carrier: no module was constructed, so no unload is credited.
                await owner.CloseAsync().ConfigureAwait(false); owner.CompleteRetirement();
            }
        }
        return checks;
    }
    private static bool CheckFailedInitialization(string root, HostOwnedDatabaseResources manager)
    {
        var package = MakePackage(root, "failed-init", "resource.failed-init");
        var events = new EventHub(); var subscription = events.Subscribe(); var before = manager.RetainedPackageCount;
        try
        {
            using var runtime = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "failed-init-data"), events, null, null, null, manager);
            return runtime.Status.Count == 1 && !runtime.Status[0].Loaded && eventsMarker() && manager.RetainedPackageCount == before;
        }
        finally { events.Unsubscribe(subscription.Id); }
        bool eventsMarker()
        {
            var found = false; var count = 0;
            while (subscription.Reader.TryRead(out var item))
            {
                if (++count > 256) throw new InvalidOperationException("owned-control-event-bound");
                if (item.Type == "fixture.database.initialization.entered") found = true;
            }
            return found;
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RunFailedCloseScope(string root, HostOwnedDatabaseResources manager)
    {
        // Last, intentionally retain the failed-close original and native custody
        // until this fixture process exits. No force-release or retry-to-pass.
        var package = MakePackage(root, "failed-close"); var before = manager.FailedRetirementCount;
        var runtime = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "failed-close-data"), new EventHub(), null, null, null, manager);
        var attempted = false;
        try
        {
        if (runtime.Status.Count != 1 || !runtime.Status[0].Loaded) throw new InvalidOperationException("owned-failed-close-load");
        runtime.CommandFor("resource.control.create")!.ExecuteAsync("resource.control.create", Empty(), default).GetAwaiter().GetResult();
        var weak = new WeakReference(runtime); var context = ContextAt(package);
        var database = Path.Combine(root, "failed-close-data", "resource.control", "library", "00000000000000000000000000000001", "ProgrammingProject.db");
        using var blocker = new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var refused = false;
        try { attempted = true; runtime.Dispose(); }
        catch (Exception failure) when (failure.GetBaseException() is OwnedDatabaseResourceExceptionV1 { Code: OwnedDatabaseFailureV1.CleanupUnverified }) { refused = true; }
        if (!refused || manager.FailedRetirementCount != before + 1) throw new InvalidOperationException("owned-failed-close-not-retained");
        return [weak, context];
        }
        finally { if (!attempted) runtime.Dispose(); }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RunLegacyMetadataScope(string root, string hostRoot)
    {
        var package = Path.Combine(root, "legacy", "resource.legacy"); Directory.CreateDirectory(package);
        using (var profile = HostSqliteProviderProfile.Open(hostRoot))
        {
            foreach (var name in HostSqliteProviderProfile.ManagedNames)
                CopyPublicInput(profile.Managed(name).Path, Path.Combine(package, name + ".dll"));
            profile.RequireCurrent();
        }
        CopyPublicInput(typeof(AdmissionFixturePlugin).Assembly.Location, Path.Combine(package, Path.GetFileName(typeof(AdmissionFixturePlugin).Assembly.Location)));
        WriteManifest(package, "resource.legacy", false);
        var runtime = new ServicePluginRuntime(Path.GetDirectoryName(package)!, Path.Combine(root, "legacy-data"), new EventHub());
        try
        {
            if (runtime.Status.Count != 1 || !runtime.Status[0].Loaded) throw new InvalidOperationException("legacy-provider-metadata-load");
            var context = ContextAt(package); var owner = new WeakReference(runtime);
            runtime.CommandFor("resource.legacy.inspect")!.ExecuteAsync("resource.legacy.inspect", Empty(), default).GetAwaiter().GetResult();
            return [owner, context];
        }
        finally { runtime.Dispose(); }
    }
    private static void CopyPublicInput(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var before = SHA256.HashData(input); input.Position = 0;
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) input.CopyTo(output);
        input.Position = 0; if (!before.SequenceEqual(SHA256.HashData(input))) throw new InvalidOperationException("owned-database-control-source-changed");
    }
    private static void CheckPreconstructionRefusal(string root)
    {
        var repository = Path.Combine(root, "refusal-packages"); var package = Path.Combine(repository, "resource.control");
        Directory.CreateDirectory(package);
        WriteManifest(package);
        // The intentionally absent DLL cannot be opened/constructed first. The
        // legacy constructor must reject the required composed facet beforehand.
        using var runtime = new ServicePluginRuntime(repository, Path.Combine(root, "refusal-data"), new EventHub());
        if (runtime.Status.Count != 1 || runtime.Status[0].Loaded || runtime.CommandFor("resource.control.create") is not null)
            throw new InvalidOperationException("owned-database-control-before-constructor");
        var wrong = "{\"schemaVersion\":1,\"packageId\":\"resource.control\",\"packageVersion\":\"1.0.0\",\"minimumHostImplementationVersion\":\"99.0.0\",\"providerProfileId\":\"cerebral.sqlite\",\"minimumProviderProfileVersion\":\"1.0.0\",\"maximumProviderProfileVersionExclusive\":\"2.0.0\",\"libraries\":[{\"id\":\"library\",\"directory\":\"library\",\"databaseFileName\":\"ProgrammingProject.db\",\"resourceIdFormat\":\"guid-n\"}]}";
        File.WriteAllText(Path.Combine(package, ServiceOwnedDatabaseContractV1.DeclarationFileName), wrong);
        // The composed incompatible declaration check is performed by the next
        // helper using the actual manager; no mismatched package is instantiated.
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference[] Weak, bool NonLastRetired) RunCoownerScopes(string root, HostOwnedDatabaseResources manager)
    {
        var refusal = new ServicePluginRuntime(Path.Combine(root, "refusal-packages"), Path.Combine(root, "refusal-data"), new EventHub(), null, null, null, manager);
        try { if (refusal.Status.Count != 1 || refusal.Status[0].Loaded || refusal.CommandFor("resource.control.create") is not null)
            throw new InvalidOperationException("owned-database-control-incompatible-construction"); }
        finally { refusal.Dispose(); }
        var first = RunFirstScope(root, manager);
        var second = first.Second;
        var secondWeak = new WeakReference(second); var secondContext = ContextAt(first.SecondPackage);
        var nonLast = false;
        try
        {
            CollectTwenty();
            nonLast = !first.Runtime.IsAlive && !first.Context.IsAlive && secondContext.IsAlive;
            second.CommandFor("resource.control.read")!.ExecuteAsync("resource.control.read", Empty(), default).GetAwaiter().GetResult();
        }
        finally { second.Dispose(); }
        return ([first.Runtime, first.Context, secondWeak, secondContext], nonLast);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Runtime, WeakReference Context, ServicePluginRuntime Second, string SecondPackage) RunFirstScope(string root, HostOwnedDatabaseResources manager)
    {
        var one = MakePackage(root, "first"); var two = MakePackage(root, "second");
        var first = new ServicePluginRuntime(Path.GetDirectoryName(one)!, Path.Combine(root, "data"), new EventHub(), null, null, null, manager);
        ServicePluginRuntime? second = null;
        var firstCloseAttempted = false; var handedOff = false;
        Exception? primary = null;
        try
        {
            if (first.Status.Count != 1 || !first.Status[0].Loaded) throw new InvalidOperationException("owned-database-control-load-first");
            var weak = new WeakReference(first); var context = ContextAt(one);
            first.CommandFor("resource.control.create")!.ExecuteAsync("resource.control.create", Empty(), default).GetAwaiter().GetResult();
            first.CommandFor("resource.control.reentrant")!.ExecuteAsync("resource.control.reentrant", Empty(), default).GetAwaiter().GetResult();
            second = new ServicePluginRuntime(Path.GetDirectoryName(two)!, Path.Combine(root, "data"), new EventHub(), null, null, null, manager);
            if (second.Status.Count != 1 || !second.Status[0].Loaded) throw new InvalidOperationException("owned-database-control-load-second");
            second.CommandFor("resource.control.read")!.ExecuteAsync("resource.control.read", Empty(), default).GetAwaiter().GetResult();
            firstCloseAttempted = true; first.Dispose(); handedOff = true;
            return (weak, context, second, two);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            var cleanup = new List<Exception>();
            if (!firstCloseAttempted) try { firstCloseAttempted = true; first.Dispose(); } catch (Exception error) { cleanup.Add(error); }
            if (!handedOff && second is not null) try { second.Dispose(); } catch (Exception error) { cleanup.Add(error); }
            if (cleanup.Count != 0)
            { if (primary is not null) cleanup.Insert(0, primary); throw new AggregateException("Owned control cleanup unverified.", cleanup); }
        }
    }
    private static string MakePackage(string root, string label, string id = "resource.control")
    {
        var directory = Path.Combine(root, label, id); Directory.CreateDirectory(directory);
        var source = typeof(AdmissionFixturePlugin).Assembly.Location;
        CopyPublicInput(source, Path.Combine(directory, Path.GetFileName(source)));
        WriteManifest(directory, id);
        File.WriteAllText(Path.Combine(directory, ServiceOwnedDatabaseContractV1.DeclarationFileName),
            "{\"schemaVersion\":1,\"packageId\":\"resource.control\",\"packageVersion\":\"1.0.0\",\"minimumHostImplementationVersion\":\"1.0.0\",\"providerProfileId\":\"cerebral.sqlite\",\"minimumProviderProfileVersion\":\"1.0.0\",\"maximumProviderProfileVersionExclusive\":\"2.0.0\",\"libraries\":[{\"id\":\"library\",\"directory\":\"library\",\"databaseFileName\":\"ProgrammingProject.db\",\"resourceIdFormat\":\"guid-n\"}]}".Replace("resource.control", id, StringComparison.Ordinal));
        return directory;
    }
    private static void WriteManifest(string directory, string id = "resource.control", bool owned = true) => File.WriteAllText(Path.Combine(directory, ServicePluginRuntime.ManifestFileName),
        JsonSerializer.Serialize(new ServicePluginManifest
        {
            SchemaVersion = 2, Id = id, Name = "Owned database control", Version = "1.0.0",
            Assembly = Path.GetFileName(typeof(AdmissionFixturePlugin).Assembly.Location), EntryType = typeof(AdmissionFixturePlugin).FullName!,
            RequiredHostFacets = owned ? [Cerebral.Contracts.Plugins.PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet, ServiceOwnedDatabaseContractV1.RequiredHostFacet]
                : [Cerebral.Contracts.Plugins.PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet]
        }, CerebralJson.Options));
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ContextAt(string package)
    {
        var contexts = AssemblyLoadContext.All.Where(context => context.IsCollectible && context.Assemblies.Any(assembly =>
            Path.GetDirectoryName(assembly.Location) == package)).ToArray();
        if (contexts.Length != 1) throw new InvalidOperationException("owned-database-control-one-context");
        return new WeakReference(contexts[0]);
    }
    private static JsonElement Empty() { using var doc = JsonDocument.Parse("{}"); return doc.RootElement.Clone(); }
    private static void CollectTwenty()
    { for (var i = 0; i < 20; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Thread.Sleep(25); } }

    // Managed facade controls only. No SQLite provider, native identity, DB or
    // collectible-module retirement credit comes from these controlled objects.
    internal static async Task<int> CheckFacadesAsync()
    {
        var checks = 0;
        void Check(bool value) { if (!value) throw new InvalidOperationException("owned-database-facade-control"); checks++; }
        void Refuse(Action action, OwnedDatabaseFailureV1 expected)
        {
            try { action(); } catch (OwnedDatabaseResourceExceptionV1 failure)
            { Check(failure.Code == expected && failure.InnerException is null && failure.Data.Count == 0); return; }
            throw new InvalidOperationException("owned-database-facade-refusal-missing");
        }
        var original = new ControlledConnection();
        var session = new OwnedDatabaseSession((_, _) => original, () => new[] { "00000000000000000000000000000001" });
        var connection = session.OpenConnection("00000000000000000000000000000001", OwnedDatabaseOpenModeV1.Existing);
        Check(!ReferenceEquals(connection, original) && connection.State == ConnectionState.Open);
        Refuse(() => connection.ConnectionString = "foreign", OwnedDatabaseFailureV1.UnsupportedSurface);
        Refuse(() => connection.ChangeDatabase("foreign"), OwnedDatabaseFailureV1.UnsupportedSurface);
        Refuse(() => connection.GetSchema(), OwnedDatabaseFailureV1.UnsupportedSurface);
        Refuse(() => connection.StateChange += (_, _) => { }, OwnedDatabaseFailureV1.UnsupportedSurface);
        var command = connection.CreateCommand(); var other = connection.CreateCommand();
        var parameter = command.CreateParameter(); parameter.ParameterName = "$value";
        Refuse(() => parameter.Value = new object(), OwnedDatabaseFailureV1.UnsupportedSurface);
        var source = new byte[] { 1, 2 }; parameter.Value = source; source[0] = 7;
        Check(((byte[])parameter.Value!)[0] == 1);
        command.Parameters.Add(parameter);
        Refuse(() => other.Parameters.Add(parameter), OwnedDatabaseFailureV1.InvalidInput);
        var foreignSession = new OwnedDatabaseSession((_, _) => new ControlledConnection(), () => Array.Empty<string>());
        try
        {
            var foreignConnection = foreignSession.OpenConnection("00000000000000000000000000000009", OwnedDatabaseOpenModeV1.Existing);
            using var foreignTransaction = foreignConnection.BeginTransaction();
            Refuse(() => command.Connection = foreignConnection, OwnedDatabaseFailureV1.InvalidInput);
            Refuse(() => command.Transaction = foreignTransaction, OwnedDatabaseFailureV1.InvalidInput);
        }
        finally { await foreignSession.CloseSessionAsync().ConfigureAwait(false); }
        using var cancellation = new CancellationTokenSource();
        var actual = command.ExecuteScalarAsync(cancellation.Token);
        Task? close = null; Exception? primary = null;
        try
        {
            close = session.CloseSessionAsync();
            Check(!actual.IsCompleted && !close.IsCompleted && original.Disposes == 0);
            cancellation.Cancel();
            Check(original.LastCommand!.ObservedToken.IsCancellationRequested && !close.IsCompleted);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            original.LastCommand!.Pending.TrySetResult(42L);
            var cleanup = new List<Exception>();
            try { var actualValue = await actual.ConfigureAwait(false); Check(actualValue is long number && number == 42L); } catch (Exception error) { cleanup.Add(error); }
            try { close ??= session.CloseSessionAsync(); await close.ConfigureAwait(false); } catch (Exception error) { cleanup.Add(error); }
            if (cleanup.Count != 0)
            { if (primary is not null) cleanup.Insert(0, primary); throw new AggregateException("Managed facade control cleanup unverified.", cleanup); }
        }
        Check(original.Disposes == 1 && ReferenceEquals(close, session.CloseSessionAsync()));
        Refuse(() => command.ExecuteNonQuery(), OwnedDatabaseFailureV1.StaleSession);
        Refuse(() => connection.Open(), OwnedDatabaseFailureV1.StaleSession);
        Check(session.ConnectionsAttempted == 1 && session.ConnectionsClosed == 1 && !session.CleanupFailed);

        // A terminal provider fault is projected neutrally and still joined;
        // it is neither a claim of no effect nor a reason to retry the command.
        var faultOriginal = new ControlledConnection();
        var faultSession = new OwnedDatabaseSession((_, _) => faultOriginal, () => Array.Empty<string>());
        var faultConnection = faultSession.OpenConnection("00000000000000000000000000000002", OwnedDatabaseOpenModeV1.Existing);
        var faultCommand = faultConnection.CreateCommand();
        var fault = faultCommand.ExecuteScalarAsync(CancellationToken.None);
        faultOriginal.LastCommand!.Pending.TrySetException(new InvalidOperationException("not-exported"));
        try { await fault.ConfigureAwait(false); throw new InvalidOperationException("fault-missing"); }
        catch (OwnedDatabaseResourceExceptionV1 failure)
        { Check(failure.Code == OwnedDatabaseFailureV1.Unavailable && failure.InnerException is null && failure.Data.Count == 0); }
        await faultSession.CloseSessionAsync().ConfigureAwait(false);
        Check(faultOriginal.Disposes == 1);

        var failedOriginal = new ControlledConnection { FailDispose = true };
        var failedSession = new OwnedDatabaseSession((_, _) => failedOriginal, () => Array.Empty<string>());
        failedSession.OpenConnection("00000000000000000000000000000003", OwnedDatabaseOpenModeV1.Existing);
        var failedClose = failedSession.CloseSessionAsync();
        for (var i = 0; i < 2; i++)
        {
            try { await failedClose.ConfigureAwait(false); throw new InvalidOperationException("cleanup-failure-missing"); }
            catch (OwnedDatabaseResourceExceptionV1 failure) { Check(failure.Code == OwnedDatabaseFailureV1.CleanupUnverified); }
            Check(ReferenceEquals(failedClose, failedSession.CloseSessionAsync()) && failedOriginal.Disposes == 1);
        }
        Check(failedSession.CleanupFailed);
        checks += await CheckCollectionAndReaderBoundariesAsync().ConfigureAwait(false);
        return checks;
    }

    private static async Task<int> CheckCollectionAndReaderBoundariesAsync()
    {
        var checks = 0;
        void Check(bool value) { if (!value) throw new InvalidOperationException("owned-facade-boundary-control"); checks++; }
        void Refuse(Action action, OwnedDatabaseFailureV1 code)
        {
            try { action(); } catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == code) { checks++; return; }
            throw new InvalidOperationException("owned-facade-boundary-refusal");
        }
        var detached = MakeClosedCollection(false);
        try
        {
            var calls = detached.Counters.Mutations;
            Refuse(() => detached.Facade.Clear(), OwnedDatabaseFailureV1.StaleSession);
            Refuse(() => detached.Facade.RemoveAt(0), OwnedDatabaseFailureV1.StaleSession);
            Check(detached.Counters.Mutations == calls && detached.Counters.CommandDisposes == 1);
            CollectTwenty();
            Check(!detached.Provider.IsAlive); // Keep the facade itself alive through this observation.
            GC.KeepAlive(detached.Facade);
        }
        finally { await detached.Session.CloseSessionAsync().ConfigureAwait(false); }
        var failed = MakeClosedCollection(true);
        try
        {
            Check(failed.Counters.CommandDisposes == 1);
            Refuse(() => failed.Facade.Clear(), OwnedDatabaseFailureV1.StaleSession);
            CollectTwenty(); Check(failed.Provider.IsAlive); GC.KeepAlive(failed.Facade);
        }
        finally
        {
            try { await failed.Session.CloseSessionAsync().ConfigureAwait(false); throw new InvalidOperationException("failed-collection-cleanup-missing"); }
            catch (OwnedDatabaseResourceExceptionV1 error) when (error.Code == OwnedDatabaseFailureV1.CleanupUnverified) { }
        }
        var original = new ControlledConnection();
        var session = new OwnedDatabaseSession((_, _) => original, () => Array.Empty<string>());
        var connection = session.OpenConnection("00000000000000000000000000000004", OwnedDatabaseOpenModeV1.Existing);
        var command = connection.CreateCommand(); var provider = original.LastCommand!;
        try
        {
            for (var i = 0; i < 4096; i++) { using var reader = command.ExecuteReader(); }
            Check(provider.ReaderCalls == 4096);
            Refuse(() => command.ExecuteReader(), OwnedDatabaseFailureV1.LimitExceeded);
            Check(provider.ReaderCalls == 4096);
        }
        finally { await session.CloseSessionAsync().ConfigureAwait(false); }
        var asyncOriginal = new ControlledConnection();
        var asyncSession = new OwnedDatabaseSession((_, _) => asyncOriginal, () => Array.Empty<string>());
        var asyncCommand = asyncSession.OpenConnection("00000000000000000000000000000005", OwnedDatabaseOpenModeV1.Existing).CreateCommand();
        var asyncProvider = asyncOriginal.LastCommand!; asyncProvider.HoldReaders = true;
        var pending = new List<Task<DbDataReader>>(); Task? closing = null;
        Exception? primary = null;
        try
        {
            // Leave async task capacity available: only the reader reservation
            // bound can reject the second pending request in this mixed case.
            asyncProvider.HoldReaders = false;
            for (var i = 0; i < 4095; i++) { using var reader = asyncCommand.ExecuteReader(); }
            asyncProvider.HoldReaders = true;
            pending.Add(asyncCommand.ExecuteReaderAsync());
            Check(asyncProvider.ReaderCalls == 4096 && pending.Count == 1 && !pending[0].IsCompleted);
            Refuse(() => asyncCommand.ExecuteReaderAsync(), OwnedDatabaseFailureV1.LimitExceeded);
            Check(asyncProvider.ReaderCalls == 4096);
            closing = asyncSession.CloseSessionAsync(); Check(!closing.IsCompleted);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            asyncProvider.CompleteReaders();
            var failures = new List<Exception>();
            try { await Task.WhenAll(pending).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { closing ??= asyncSession.CloseSessionAsync(); await closing.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) { if (primary is not null) failures.Insert(0, primary); throw new AggregateException("Reader control cleanup unverified.", failures); }
        }
        Check(pending.All(task => task.IsCompletedSuccessfully && task.Result.IsClosed));
        return checks;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (OwnedDatabaseSession Session, DbParameterCollection Facade, WeakReference Provider, ProviderCounters Counters) MakeClosedCollection(bool fail)
    {
        var original = new ControlledConnection();
        var session = new OwnedDatabaseSession((_, _) => original, () => Array.Empty<string>());
        var command = session.OpenConnection("00000000000000000000000000000006", OwnedDatabaseOpenModeV1.Existing).CreateCommand();
        var parameter = command.CreateParameter(); command.Parameters.Add(parameter);
        var provider = original.LastCommand!; var weak = provider.CollectionWeak(); var facade = command.Parameters;
        provider.Counters.FailClear = fail;
        try { command.Dispose(); if (fail) throw new InvalidOperationException("collection-failure-missing"); }
        catch (OwnedDatabaseResourceExceptionV1 error) when (fail && error.Code == OwnedDatabaseFailureV1.CleanupUnverified) { }
        return (session, facade, weak, provider.Counters);
    }
    private sealed class ProviderCounters
    { internal int Mutations, CommandDisposes; internal bool FailClear; }

    private sealed class ControlledConnection : DbConnection
    {
        internal int Disposes; internal bool FailDispose; internal ControlledCommand? LastCommand;
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = "controlled";
        public override string Database => "controlled";
        public override string DataSource => "controlled";
        public override string ServerVersion => "1";
        public override ConnectionState State => Disposes == 0 ? ConnectionState.Open : ConnectionState.Closed;
        public override void Open() { }
        public override void Close() { }
        public override void ChangeDatabase(string name) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolation) => new ControlledTransaction(this);
        protected override DbCommand CreateDbCommand() => LastCommand = new ControlledCommand(this);
        public override ValueTask DisposeAsync()
        { Disposes++; return FailDispose ? ValueTask.FromException(new InvalidOperationException("not-exported")) : ValueTask.CompletedTask; }
    }
    private sealed class ControlledTransaction(ControlledConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.Serializable;
        protected override DbConnection DbConnection => connection;
        public override void Commit() { }
        public override void Rollback() { }
    }
    private sealed class ControlledCommand(ControlledConnection connection) : DbCommand
    {
        internal readonly TaskCompletionSource<object?> Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken ObservedToken;
        internal readonly ProviderCounters Counters = new();
        private ControlledParameters? parameters;
        internal int ReaderCalls;
        internal bool HoldReaders;
        private readonly List<TaskCompletionSource<DbDataReader>> pendingReaders = [];
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal WeakReference CollectionWeak() => new(parameters ?? throw new InvalidOperationException("missing-controlled-collection"));
        internal void CompleteReaders()
        {
            foreach (var pending in pendingReaders)
            {
                var reader = new DataTable().CreateDataReader();
                if (!pending.TrySetResult(reader)) reader.Dispose();
            }
            pendingReaders.Clear();
        }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => parameters ??= new ControlledParameters(Counters);
        public override void Cancel() { }
        public override void Prepare() { }
        public override int ExecuteNonQuery() => 1;
        public override object? ExecuteScalar() => 1L;
        public override Task<object?> ExecuteScalarAsync(CancellationToken token) { ObservedToken = token; connection.LastCommand = this; return Pending.Task; }
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        { ReaderCalls++; return new DataTable().CreateDataReader(); }
        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken token)
        {
            ReaderCalls++;
            if (!HoldReaders) return Task.FromResult<DbDataReader>(new DataTable().CreateDataReader());
            var completion = new TaskCompletionSource<DbDataReader>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingReaders.Add(completion); return completion.Task;
        }
        protected override void Dispose(bool disposing)
        { if (disposing) { Counters.CommandDisposes++; parameters = null; } base.Dispose(disposing); }
        protected override DbParameter CreateDbParameter() => new ControlledParameter();
    }
    private sealed class ControlledParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ParameterName { get; set; } = "";
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string SourceColumn { get; set; } = "";
        public override object? Value { get; set; }
        public override bool SourceColumnNullMapping { get; set; }
        public override DataRowVersion SourceVersion { get; set; } = DataRowVersion.Current;
        public override int Size { get; set; }
        public override void ResetDbType() { }
    }
    private sealed class ControlledParameters(ProviderCounters counters) : DbParameterCollection
    {
        private readonly List<DbParameter> values = [];
        public override int Count => values.Count;
        public override object SyncRoot => this;
        public override int Add(object value) { counters.Mutations++; values.Add((DbParameter)value); return values.Count - 1; }
        public override void AddRange(Array array) { foreach (var item in array) Add(item!); }
        public override void Clear() { counters.Mutations++; if (counters.FailClear) throw new InvalidOperationException("controlled-clear-failure"); values.Clear(); }
        public override bool Contains(object value) => values.Contains((DbParameter)value);
        public override bool Contains(string name) => IndexOf(name) >= 0;
        public override void CopyTo(Array array, int index) => ((System.Collections.ICollection)values.ToArray()).CopyTo(array, index);
        public override System.Collections.IEnumerator GetEnumerator() => values.GetEnumerator();
        public override int IndexOf(object value) => values.IndexOf((DbParameter)value);
        public override int IndexOf(string name) => values.FindIndex(value => value.ParameterName == name);
        public override void Insert(int index, object value) { counters.Mutations++; values.Insert(index, (DbParameter)value); }
        public override void Remove(object value) { counters.Mutations++; values.Remove((DbParameter)value); }
        public override void RemoveAt(int index) { counters.Mutations++; values.RemoveAt(index); }
        public override void RemoveAt(string name) => RemoveAt(IndexOf(name));
        protected override DbParameter GetParameter(int index) => values[index];
        protected override DbParameter GetParameter(string name) => GetParameter(IndexOf(name));
        protected override void SetParameter(int index, DbParameter value) { counters.Mutations++; values[index] = value; }
        protected override void SetParameter(string name, DbParameter value) => SetParameter(IndexOf(name), value);
    }
}
