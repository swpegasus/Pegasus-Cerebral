using System.Reflection;
using System.Data.Common;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Cerebral.Core;

namespace Cerebral.Worker;

/// <summary>One immutable, noncollectible provider association for the entire host process.</summary>
internal sealed class HostOwnedSqliteProvider
{
    private static readonly object BootstrapGate = new();
    private static HostOwnedSqliteProvider? retained;
    private static bool bootstrapAttempted;
    private readonly HostSqliteProviderProfile profile;
    private readonly Dictionary<string, Assembly> managed = new(StringComparer.Ordinal);
    // Anchors identify actual pool groups, not ownership. Only the physical registry can authorize clearing them.
    private readonly Dictionary<string, DbConnection> poolAnchors = new(StringComparer.Ordinal);
    private DbProviderFactory? factory;
    private MethodInfo? clearPool;
    private readonly object gate = new();
    private nint native;
    private bool nativeAttempted;
    private DbConnection? bootstrapConnection;
    private Task? bootstrapDispose;
    private bool bootstrapDisposeAttempted;
    private bool admitted;
    internal OwnedDatabaseCapabilityV1 Capability => new(1, HostOwnedDatabaseResources.DeclaredSupportV1.ResourcesImplementationVersion, HostSqliteProviderProfile.ProfileId,
        HostSqliteProviderProfile.ProfileVersion, profile.Sha256);
    private HostOwnedSqliteProvider(HostSqliteProviderProfile profile) => this.profile = profile;

    // Called only after normal pure entry/root admission and BEFORE any StateStore/SQLite use.
    // Missing profile preserves the legacy host. Unknown earlier initialization cannot be adopted.
    internal static HostOwnedSqliteProvider? Bootstrap(string hostDirectory)
    {
        var path = Path.Combine(hostDirectory, HostSqliteProviderProfile.FileName);
        lock (BootstrapGate)
        {
            if (retained is { admitted: true } prior)
            {
                prior.RequireCurrent();
                RequirePriorCohort(prior);
                if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostDirectory)).Equals(prior.profile.Root,
                    ScopedFilePolicy.PathComparison)) throw Conflict();
                return prior;
            }
            if (bootstrapAttempted) throw Conflict();
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch { throw Conflict(); }
            bootstrapAttempted = true;
            RequirePriorCohort(null); // Read-only presence refusal before provider loading/initialization.
            var profile = HostSqliteProviderProfile.Open(hostDirectory);
            var owner = new HostOwnedSqliteProvider(profile);
            retained = owner; // Before the first load: failed initialization is sticky, never reconstructed/retried.
            try
            {
                foreach (var name in new[] { "SQLitePCLRaw.core", "SQLitePCLRaw.provider.e_sqlite3", "SQLitePCLRaw.batteries_v2", "Microsoft.Data.Sqlite" })
                {
                    var asset = profile.Managed(name);
                    var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(asset.Path);
                    if (assembly.IsCollectible || assembly.Location != asset.Path || assembly.GetName().FullName != asset.Identity!.FullName ||
                        assembly.ManifestModule.ModuleVersionId != asset.ModuleId ||
                        !ReferenceEquals(AssemblyLoadContext.GetLoadContext(assembly), AssemblyLoadContext.Default)) throw Conflict();
                    owner.managed.Add(name, assembly);
                }
                // Every import made by the shared provider is bound to this exact retained native input.
                NativeLibrary.SetDllImportResolver(owner.managed["SQLitePCLRaw.provider.e_sqlite3"], owner.ResolveNative);
                // Public provider API only. Keep vendor types out of this bootstrap type's
                // signatures/fields, so inspecting prior loads cannot initialize our own provider.
                var providerAssembly = owner.managed["Microsoft.Data.Sqlite"];
                var connectionType = providerAssembly.GetType("Microsoft.Data.Sqlite.SqliteConnection", true)!;
                var factoryType = providerAssembly.GetType("Microsoft.Data.Sqlite.SqliteFactory", true)!;
                if (!typeof(DbConnection).IsAssignableFrom(connectionType) || !typeof(DbProviderFactory).IsAssignableFrom(factoryType)) throw Conflict();
                var factoryField = factoryType.GetField("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                owner.factory = factoryField?.GetValue(null) as DbProviderFactory;
                owner.clearPool = connectionType.GetMethod("ClearPool", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
                    null, [connectionType], null);
                if (owner.factory is null || owner.factory.GetType() != factoryType || owner.clearPool?.ReturnType != typeof(void)) throw Conflict();
                // Initialize the actual shared factory/native association before any
                // StateStore or plugin context. No SQL or filesystem database is used.
                owner.bootstrapConnection = CallProvider(() => owner.factory.CreateConnection()) ?? throw Conflict();
                CallProvider(() =>
                {
                    owner.bootstrapConnection.ConnectionString = "Data Source=:memory:";
                    owner.bootstrapConnection.Open();
                });
                owner.CloseBootstrapOriginal();
                profile.RequireCurrent(); owner.admitted = true; return owner;
            }
            catch
            {
                if (owner.bootstrapConnection is not null && !owner.bootstrapDisposeAttempted)
                    try { owner.CloseBootstrapOriginal(); } catch { /* Retain the original failed close; never retry. */ }
                throw Conflict(); // Retain original identities/uncertain handles; fresh process required.
            }
        }
    }

    private static readonly HashSet<string> ReservedNativeMappings = new(StringComparer.OrdinalIgnoreCase)
    {
        "e_sqlite3", "e_sqlite3.dll", "libe_sqlite3", "libe_sqlite3.so",
        "sqlite3.dll", "winsqlite3.dll", "sqlite.interop.dll", "libsqlite3.so", "libsqlite3.so.0"
    };
    private static void RequirePriorCohort(HostOwnedSqliteProvider? own)
    {
        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (assemblies.Length > 4096) throw Conflict();
            foreach (var assembly in assemblies)
                if (ReservedManaged(assembly.GetName().Name) &&
                    (own is null || !own.managed.Values.Any(admitted => ReferenceEquals(admitted, assembly)))) throw Conflict();
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            // BCL obtains the snapshot first; this is an accepted-entry/count
            // bound, not a new transport allocator or an unloaded-history proof.
            var modules = process.Modules;
            if (modules.Count is < 1 or > 4096) throw Conflict();
            var ownNativeSeen = false;
            foreach (System.Diagnostics.ProcessModule module in modules)
            {
                var path = Path.GetFullPath(module.FileName);
                var leaf = Path.GetFileName(path);
                var nativeName = ReservedNativeMappings.Contains(leaf) || ReservedNativeMappings.Contains(module.ModuleName);
                var managedName = HostSqliteProviderProfile.ManagedNames.Any(name =>
                    leaf.Equals(name + ".dll", StringComparison.OrdinalIgnoreCase) || module.ModuleName.Equals(name + ".dll", StringComparison.OrdinalIgnoreCase));
                if (!nativeName && !managedName) continue;
                if (own is null) throw Conflict();
                if (nativeName)
                {
                    if (own.native == 0 || module.BaseAddress != own.native || !path.Equals(own.profile.Native.Path, ScopedFilePolicy.PathComparison)) throw Conflict();
                    ownNativeSeen = true;
                }
                else if (!own.managed.Keys.Any(name => path.Equals(own.profile.Managed(name).Path, ScopedFilePolicy.PathComparison))) throw Conflict();
            }
            if (own is not null && !ownNativeSeen) throw Conflict();
        }
        catch { throw Conflict(); }
    }

    private void CloseBootstrapOriginal()
    {
        if (bootstrapDisposeAttempted) throw Conflict();
        bootstrapDisposeAttempted = true;
        bootstrapDispose = CallProvider(() => bootstrapConnection!.DisposeAsync().AsTask());
        bootstrapDispose.GetAwaiter().GetResult();
        CallProvider(() => clearPool!.Invoke(null, [bootstrapConnection]));
        bootstrapConnection = null; bootstrapDispose = null;
    }

    private nint ResolveNative(string name, Assembly assembly, DllImportSearchPath? search)
    {
        lock (gate)
        {
            if (!ReferenceEquals(assembly, managed["SQLitePCLRaw.provider.e_sqlite3"]) || !ReservedNative(name)) throw Conflict();
            profile.RequireCurrent();
            if (native == 0)
            {
                if (nativeAttempted) throw Conflict();
                nativeAttempted = true;
                native = NativeLibrary.Load(profile.Native.Path);
            }
            // On this V1 Windows authority, HMODULE is the mapped base address.
            // Do not infer that an absolute input hash alone identifies the mapping.
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var matches = process.Modules.Cast<System.Diagnostics.ProcessModule>().Where(module => module.BaseAddress == native).ToArray();
            if (matches.Length != 1 || !Path.GetFullPath(matches[0].FileName).Equals(profile.Native.Path, ScopedFilePolicy.PathComparison))
                throw Conflict();
            return native; // Host-process lifetime; never handed to a collectible ALC or freed on package retirement.
        }
    }

    internal static bool ReservedManaged(string? name) => name is not null &&
        HostSqliteProviderProfile.ManagedNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    internal static bool ReservedNative(string name) => new[] { "e_sqlite3", "e_sqlite3.dll", "libe_sqlite3.so", "libe_sqlite3" }
        .Contains(name, StringComparer.OrdinalIgnoreCase);
    internal Assembly Resolve(AssemblyName requested)
    {
        RequireCurrent();
        if (!managed.TryGetValue(requested.Name ?? "", out var assembly) ||
            requested.FullName != assembly.GetName().FullName) throw Conflict();
        return assembly;
    }
    internal void RequireCurrent()
    {
        if (!admitted) throw Conflict();
        profile.RequireCurrent();
        foreach (var entry in managed)
        {
            var asset = profile.Managed(entry.Key);
            if (entry.Value.Location != asset.Path || entry.Value.ManifestModule.ModuleVersionId != asset.ModuleId ||
                !ReferenceEquals(AssemblyLoadContext.GetLoadContext(entry.Value), AssemblyLoadContext.Default)) throw Conflict();
        }
    }
    internal string PoolKey(string exactPhysicalPath)
    {
        // Custody retains the ordinary canonical path. Only SQLite receives the
        // extended drive spelling, with one VFS and pool key for every admitted path.
        var ordinary = CanonicalLocalPathValidation.CanonicalLocalPath(exactPhysicalPath, directory: false);
        var builder = new DbConnectionStringBuilder
        { ["Data Source"] = @"\\?\" + ordinary, ["Mode"] = "ReadWrite", ["Foreign Keys"] = true,
          ["Vfs"] = "win32-longpath" };
        return builder.ConnectionString;
    }

    // The caller reserves the original connection in its cleanup owner BEFORE
    // setting the connection string or opening it. No failed setter/open can
    // escape an untracked best-effort Dispose here.
    internal DbConnection NewConnection()
    {
        RequireCurrent();
        return CallProvider(() => factory!.CreateConnection()) ?? throw Conflict();
    }
    internal void ObserveOpened(string exactPoolKey, DbConnection original)
    {
        lock (gate)
        {
            poolAnchors[exactPoolKey] = original;
        }
    }
    internal int ReleasePools(IReadOnlyList<string> exactKeys)
    {
        var released = 0; var failed = false;
        lock (gate)
        {
            foreach (var key in exactKeys)
            {
                if (!poolAnchors.TryGetValue(key, out var original)) { failed = true; continue; }
                try
                {
                    CallProvider(() =>
                    {
                        if (original.ConnectionString != key) throw Conflict();
                        clearPool!.Invoke(null, [original]);
                    });
                    poolAnchors.Remove(key); released++;
                }
                catch { failed = true; }
            }
        }
        if (failed) throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified);
        return released;
    }
    // Suppress only capture into provider-owned work. The callback itself keeps
    // its normal context. Dispose the suppression before awaiting any task.
    internal static T CallProvider<T>(Func<T> action)
    {
        if (ExecutionContext.IsFlowSuppressed()) return action();
        using var flow = ExecutionContext.SuppressFlow();
        return action();
    }
    internal static void CallProvider(Action action) => CallProvider(() => { action(); return true; });
    private static OwnedDatabaseResourceExceptionV1 Conflict() => new(OwnedDatabaseFailureV1.ProviderConflict);
}
