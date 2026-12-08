using System.Runtime.CompilerServices;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Core;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Collaboration;

namespace Cerebral.Worker.Tests;

public static class PluginDependencyTests
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "cerebral-plugin-dependencies-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var contexts = RunScope(root);
            contexts.AddRange(OverlaySnapshotScope(root));
            contexts.AddRange(FeatureRequirementScope(root));
            for (var attempt = 0; attempt < 10 && contexts.Any(x => x.IsAlive); attempt++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                if (contexts.Any(x => x.IsAlive)) Thread.Sleep(25);
            }
            if (contexts.Any(x => x.IsAlive)) throw new Exception("Dependency fixture context remained alive after disposal.");
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var tempParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var scratch = Path.GetFullPath(root);
            const string prefix = "cerebral-plugin-dependencies-";
            var name = Path.GetFileName(scratch);
            if (!string.Equals(Path.GetDirectoryName(scratch), tempParent,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !name.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[prefix.Length..], "N", out _) ||
                (File.GetAttributes(tempParent) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(scratch) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the exact owned dependency fixture root.");
            Directory.Delete(scratch, recursive: true);
        }
        catch
        {
            Console.Error.WriteLine("Dependency fixture failed; retained owned scratch: " + root);
            throw;
        }
        await ServicePackageLifecycleTests.RunAsync();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> OverlaySnapshotScope(string root)
    {
        var contexts = new List<WeakReference>();
        foreach (var supersededId in new[] { "overlay.provider", "overlay.consumer" })
        {
            var caseRoot = Path.Combine(root, supersededId);
            var primary = Path.Combine(caseRoot, "primary");
            var bundled = Path.Combine(caseRoot, "bundled");
            var data = Path.Combine(caseRoot, "data");
            Directory.CreateDirectory(primary);
            void Package(string repository, string id)
            {
                var directory = Path.Combine(repository, id); Directory.CreateDirectory(directory);
                var assembly = Path.GetFileName(typeof(DependencyFixturePlugin).Assembly.Location);
                File.Copy(typeof(DependencyFixturePlugin).Assembly.Location, Path.Combine(directory, assembly));
                File.WriteAllText(Path.Combine(directory, ServicePluginRuntime.ManifestFileName), JsonSerializer.Serialize(
                    new ServicePluginManifest { SchemaVersion = 2, Id = id, Name = "Overlay observation fixture", Version = "1.0.0",
                        Assembly = assembly, EntryType = typeof(DependencyFixturePlugin).FullName!,
                        RequiredHostFacets = ["dependency-availability/1"],
                        Dependencies = id == "overlay.consumer" ? [new() { Id = "overlay.provider", ExactVersion = "1.0.0" }] : [] },
                    CerebralJson.Options));
            }
            Package(bundled, "overlay.provider"); Package(bundled, "overlay.consumer");
            using (var runtime = new ServicePluginRuntime(primary, data, new EventHub(), null, bundled))
            {
                var observer = runtime.CommandFor("overlay.consumer.observe") ?? throw new Exception("Missing fixture observer.");
                var before = JsonSerializer.SerializeToElement(observer.ExecuteAsync("overlay.consumer.observe",
                    JsonSerializer.SerializeToElement(new { }), default).GetAwaiter().GetResult(), CerebralJson.Options);
                if (before.GetProperty("dependencies")[0].GetProperty("code").GetString() != "available")
                    throw new Exception("Initial bundled dependency was not observed.");
                var starts = File.ReadAllLines(Path.Combine(data, "order.log")).Length;
                Package(primary, supersededId);
                var selected = ServicePackageLifecycle.ObserveRepository(primary, bundled, [supersededId]).Single();
                if (selected.Generation != "legacy" || !selected.Directory.Equals(Path.Combine(primary, supersededId), ScopedFilePolicy.PathComparison))
                    throw new Exception("Overlay fixture did not supersede the selected legacy directory.");
                var refused = false;
                try { observer.ExecuteAsync("overlay.consumer.observe", JsonSerializer.SerializeToElement(new { }), default).GetAwaiter().GetResult(); }
                catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException) { refused = true; }
                if (!refused || File.ReadAllLines(Path.Combine(data, "order.log")).Length != starts || runtime.PackageBindings.Any(item => !item.Loaded))
                    throw new Exception("The old snapshot retargeted or loaded a legacy overlay instead of refusing it.");
                contexts.AddRange(AssemblyLoadContext.All.Where(context => context.IsCollectible && context.Assemblies.Any(assembly =>
                    assembly.Location.StartsWith(caseRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    .Select(context => new WeakReference(context)));
                Console.WriteLine("PASS: " + supersededId + " bundled-to-primary legacy selection refuses the captured observer without loading a replacement.");
            }
        }
        return contexts;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> FeatureRequirementScope(string root)
    {
        var caseRoot = Path.Combine(root, "features");
        var packages = Path.Combine(caseRoot, "packages");
        var data = Path.Combine(caseRoot, "data");
        var requirement = FeatureFixturePlugin.Requirement;
        if (ServicePluginRuntime.ReferencesFeatureSdkSurface(typeof(DependencyFixturePlugin).Assembly.Location) ||
            !ServicePluginRuntime.ReferencesFeatureSdkSurface(typeof(FeatureFixturePlugin).Assembly.Location))
            throw new Exception("Old-surface fixture and evolved feature fixture must have distinct actual SDK metadata footprints.");
        void Package(string id, List<PluginFeatureRequirementV1>? requirements = null, bool facet = true,
            bool dependency = false)
        {
            var directory = Path.Combine(packages, id); Directory.CreateDirectory(directory);
            var entry = id is "feature.legacy" or "feature.helper-loader" ? typeof(DependencyFixturePlugin) : typeof(FeatureFixturePlugin);
            var assembly = Path.GetFileName(entry.Assembly.Location);
            File.Copy(entry.Assembly.Location, Path.Combine(directory, assembly));
            File.WriteAllText(Path.Combine(directory, ServicePluginRuntime.ManifestFileName), JsonSerializer.Serialize(
                new ServicePluginManifest { SchemaVersion = 2, Id = id, Name = "Feature admission fixture", Version = "1.0.0",
                    Assembly = assembly, EntryType = entry.FullName!, FeatureRequirements = requirements,
                    RequiredHostFacets = facet ? [PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet] : null,
                    Dependencies = dependency ? [new() { Id = requirement.ProviderId, ExactVersion = "1.0.0" }] : [] },
                CerebralJson.Options));
        }
        Package("feature.provider");
        Package("feature.consumer", [requirement], dependency: true);
        Package("feature.missing", [requirement with { ProviderId = "feature.absent" }]);
        Package("feature.optional", [requirement with { ProviderId = "feature.absent", Optional = true }]);
        Package("feature.bad-facet", [requirement], facet: false);
        Package("feature.unmarked-provider", facet: false);
        Package("feature.legacy", facet: false);
        Package("feature.helper-loader", facet: false);
        File.Copy(typeof(FeatureFixturePlugin).Assembly.Location,
            Path.Combine(packages, "feature.helper-loader", Path.GetFileName(typeof(FeatureFixturePlugin).Assembly.Location)));
        // Exceeds only the feature/portable fingerprint closure count. The unmarked legacy
        // loader never needed to hash unrelated package files, and must keep that behavior.
        for (var index = 0; index < 513; index++)
            File.WriteAllText(Path.Combine(packages, "feature.legacy", "unrelated-" + index + ".txt"), "fixture");
        var contexts = new List<WeakReference>();
        var loadedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AssemblyLoadEventHandler observeLoad = (_, args) =>
        {
            if (args.LoadedAssembly.IsDynamic) return;
            var path = args.LoadedAssembly.Location;
            if (path.StartsWith(packages + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                lock (loadedAssemblies) loadedAssemblies.Add(path);
        };
        AppDomain.CurrentDomain.AssemblyLoad += observeLoad;
        try
        {
            using (var runtime = new ServicePluginRuntime(packages, data, new EventHub()))
            {
                if (!runtime.Status.Single(x => x.Id == "feature.consumer").Loaded ||
                    !runtime.Status.Single(x => x.Id == "feature.optional").Loaded ||
                    !runtime.Status.Single(x => x.Id == "feature.legacy").Loaded ||
                    runtime.Status.Single(x => x.Id == "feature.missing").Loaded ||
                    runtime.Status.Single(x => x.Id == "feature.bad-facet").Loaded ||
                    runtime.Status.Single(x => x.Id == "feature.unmarked-provider").Loaded ||
                    runtime.Status.Single(x => x.Id == "feature.helper-loader").Loaded ||
                    Directory.Exists(Path.Combine(data, "feature.missing")) || Directory.Exists(Path.Combine(data, "feature.bad-facet")) ||
                    Directory.Exists(Path.Combine(data, "feature.unmarked-provider")))
                    throw new Exception("Required feature/facet admission must precede construction, while optional absence stays local.");
                var constructors = File.ReadAllLines(Path.Combine(caseRoot, "construct.log"));
                if (constructors.Contains("feature.missing") || constructors.Contains("feature.bad-facet") || constructors.Contains("feature.unmarked-provider"))
                    throw new Exception("A rejected feature package constructor executed.");
                var featureAssemblyName = Path.GetFileName(typeof(FeatureFixturePlugin).Assembly.Location);
                lock (loadedAssemblies)
                    if (loadedAssemblies.Contains(Path.Combine(packages, "feature.unmarked-provider", featureAssemblyName)) ||
                        loadedAssemblies.Contains(Path.Combine(packages, "feature.helper-loader", featureAssemblyName)) ||
                        !loadedAssemblies.Contains(Path.Combine(packages, "feature.helper-loader", Path.GetFileName(typeof(DependencyFixturePlugin).Assembly.Location))) ||
                        !loadedAssemblies.Contains(Path.Combine(packages, "feature.provider", featureAssemblyName)))
                        throw new Exception("SDK metadata refusal must precede unmarked entry/helper loading, while old entries and marked providers load normally.");
                if (runtime.Status.Single(x => x.Id == "feature.unmarked-provider").Error?.Contains("references the feature SDK", StringComparison.Ordinal) != true)
                    throw new Exception("The missing facet must be refused by the raw SDK metadata boundary.");
                var provider = runtime.FindFeatureProvider(requirement, out var code);
                if (provider is null || code != "available" || runtime.InspectFeatureRequirement(requirement) is not
                        { Available: true, Code: "available", ProviderVersion: "1.0.0", ProviderGeneration: "legacy" } ||
                    runtime.InspectFeatureRequirement(requirement with { ExactVersion = "2.0.0" }).Code != "incompatible" ||
                    runtime.InspectFeatureRequirement(requirement with { ProviderId = "feature.absent" }).Code != "missing")
                    throw new Exception("Feature compatibility must report exact current provider facts and fixed observation codes.");
                var held = runtime.AcquireFeatureProvider(provider);
                contexts.AddRange(AssemblyLoadContext.All.Where(context => context.IsCollectible && context.Assemblies.Any(assembly =>
                        assembly.Location.StartsWith(packages + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    .Select(context => new WeakReference(context)));
                runtime.Dispose();
                if (provider.Lifetime.IsCurrent || File.Exists(Path.Combine(data, "feature.provider", "disposed")))
                    throw new Exception("Retirement must reject new admission and retain the already leased original provider.");
                held.Dispose();
                if (!File.Exists(Path.Combine(data, "feature.provider", "disposed")))
                    throw new Exception("Confirmed final lease release must dispose the original provider.");
            }
        }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= observeLoad; }
        Console.WriteLine("PASS: SDK metadata guards new-surface entry/helper loads; old-surface payload, optional absence and original provider retirement remain bounded.");
        return contexts;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> RunScope(string root)
    {
        var checks = 0;
        void Check(bool value, string label)
        {
            if (!value) throw new Exception("FAIL: " + label);
            checks++; Console.WriteLine("PASS: " + label);
        }
        using (var noPlugins = new ServicePluginRuntime(Path.Combine(root, "absent-packages"),
                   Path.Combine(root, "absent-data"), new EventHub()))
        {
            Check(noPlugins.Status.Count == 0 && noPlugins.PackageBindings.Count == 0 &&
                  noPlugins.ToolExtensions.Count == 0 && noPlugins.WorkflowModules.Count == 0,
                "an absent optional plugin repository produces an empty contribution set without blocking the core host");
        }
        var precedence = new[] { "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.0.1" };
        Check(precedence.Zip(precedence.Skip(1)).All(pair => PluginVersion.Parse(pair.First).CompareTo(PluginVersion.Parse(pair.Second)) < 0) &&
              PluginVersion.Parse("1.2.3+build.1").CompareTo(PluginVersion.Parse("1.2.3+build.2")) == 0,
            "SemVer orders numeric prereleases correctly and excludes build metadata from precedence");
        Check(new[] { "1", "1.2", "1.2.3.4", "01.2.3", "1.2.3-alpha.01", "1.2.3-", "1.2.3+", "1.2.3-α", "1.2.3+bad+extra", "4294967296.0.0" }
                .All(value => !PluginVersion.TryParse(value, out _)) && PluginVersion.TryParse("1.2.3-alpha.99999999999999999999+001", out _),
            "package versions reject malformed and unbounded numeric cores without truncating long prerelease numbers");

        var observationRoot = Path.Combine(root, "selection-observation");
        var lifecycleRoot = Path.Combine(observationRoot, ".lifecycle"); Directory.CreateDirectory(lifecycleRoot);
        void Selection(string id, bool active, string? desired, string? staged) =>
            File.WriteAllText(Path.Combine(lifecycleRoot, id + ".json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1, id, revision = 1L, desiredActive = active,
                desiredVersion = desired is null ? null : "1.0.0", desiredGeneration = desired,
                stagedVersion = staged is null ? null : "2.0.0", stagedGeneration = staged
            }, CerebralJson.Options));
        Directory.CreateDirectory(Path.Combine(observationRoot, "fixture.active"));
        Selection("fixture.disabled", false, null, null);
        Selection("fixture.active", true, "legacy", "staged-only");
        Selection("fixture.blocked", true, "missing-generation", null);
        File.WriteAllText(Path.Combine(lifecycleRoot, "fixture.unknown.json"), "{invalid");
        var observations = ServicePackageLifecycle.ObserveRepository(observationRoot, null);
        Check(observations.Single(item => item.Id == "fixture.disabled").ObservationCode == "disabled" &&
            ServicePackageLifecycle.ResolveRepository(observationRoot).All(item => item.Id != "fixture.disabled"),
            "Disabled observations do not become executable load candidates.");
        Check(observations.Single(item => item.Id == "fixture.active") is { Error: null, ObservationCode: null, Generation: "legacy" },
            "Staging a new generation alone preserves the selected active generation.");
        Check(observations.Single(item => item.Id == "fixture.blocked").ObservationCode == "blocked" &&
            observations.Single(item => item.Id == "fixture.unknown").ObservationCode == "unknown",
            "Missing selected generation and unreadable selection are blocked/unknown rather than guessed load failures.");
        var packages = Path.Combine(root, "packages");
        var data = Path.Combine(root, "data");
        void Package(string id, string version = "1.0.0", params ServicePluginDependency[] dependencies)
        {
            var package = Path.Combine(packages, id);
            Directory.CreateDirectory(package);
            var assemblyName = Path.GetFileName(typeof(DependencyFixturePlugin).Assembly.Location);
            File.Copy(typeof(DependencyFixturePlugin).Assembly.Location, Path.Combine(package, assemblyName));
            var manifest = JsonSerializer.SerializeToNode(new ServicePluginManifest
            {
                Id = id, Name = "Dependency fixture", Version = version, Assembly = assemblyName,
                EntryType = typeof(DependencyFixturePlugin).FullName!, Dependencies = dependencies.ToList()
            }, CerebralJson.Options)!.AsObject();
            // Schema 1 does not carry the schema-2-only member, even as null.
            manifest.Remove("portableSettings");
            File.WriteAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName), manifest.ToJsonString(CerebralJson.Options));
        }
        static ServicePluginDependency Exact(string id, string version = "1.0.0", bool optional = false) =>
            new() { Id = id, ExactVersion = version, Optional = optional };
        Package("a.consumer", "1.0.0", new ServicePluginDependency { Id = "z.base", MinimumVersion = "1.2.0-alpha.2", MaximumVersionExclusive = "2.0.0" });
        Package("b.optional", "1.0.0", Exact("absent.optional", optional: true), Exact("z.base", "9.0.0", true));
        Package("c.missing", "1.0.0", Exact("absent.required"));
        Package("d.transitive", "1.0.0", Exact("c.missing"));
        Package("e.exclusive", "1.0.0", new ServicePluginDependency { Id = "z.base", MinimumVersion = "1.0.0", MaximumVersionExclusive = "1.2.0-beta.1" });
        Package("f.failure");
        Package("g.failed-dependent", "1.0.0", Exact("f.failure"));
        Package("h.cycle", "1.0.0", Exact("i.cycle"));
        Package("i.cycle", "1.0.0", Exact("h.cycle"));
        Package("j.cycle-dependent", "1.0.0", Exact("h.cycle"));
        Package("k.optional-cycle", "1.0.0", Exact("h.cycle", optional: true));
        Package("l.overlap-cycle", "1.0.0", Exact("m.overlap-cycle"), Exact("n.overlap-cycle"));
        Package("m.overlap-cycle", "1.0.0", Exact("l.overlap-cycle"));
        Package("n.overlap-cycle", "1.0.0", Exact("m.overlap-cycle", optional: true));
        Package("o.duplicate", "1.0.0", Exact("z.base"), Exact("z.base"));
        Package("p.empty-range", "1.0.0", new ServicePluginDependency { Id = "z.base", MinimumVersion = "2.0.0", MaximumVersionExclusive = "1.0.0" });
        Package("q.ambiguous-range", "1.0.0", new ServicePluginDependency { Id = "z.base", ExactVersion = "1.0.0", MinimumVersion = "1.0.0" });
        Package("r.optional-present", "1.0.0", Exact("z.base", "1.2.0-beta.1", true));
        Package("s.four-parts", "1.0.0.0");
        Package("t.metadata", "1.0.0", Exact("z.metadata", "1.0.0+different"));
        Package("u.independent");
        Package("v.too-many", "1.0.0", Enumerable.Range(0, 33).Select(index => Exact("fixture." + index, optional: true)).ToArray());
        Package("w.unconstrained", "1.0.0", new ServicePluginDependency { Id = "z.base" });
        Package("x.private-binding");
        Package("y.bad-settings");
        Package("y.duplicate-manifest");
        Package("y.missing-schema");
        Package("y.missing-version");
        Package("y.wrong-case-version");
        Package("y.nested-duplicate-settings");
        Package("y.schema-one-null");
        Package("y.missing-settings-version");
        Package("z.base", "1.2.0-beta.1");
        Package("z.metadata", "1.0.0+source");
        var portableManifestPath = Path.Combine(packages, "z.base", ServicePluginRuntime.ManifestFileName);
        var portableManifest = JsonSerializer.Deserialize<ServicePluginManifest>(File.ReadAllText(portableManifestPath), CerebralJson.Options)!;
        portableManifest.SchemaVersion = 2;
        portableManifest.PortableSettings = new()
        {
            Version = 3,
            Fields =
            [
                new() { Name = "enabled", Type = "boolean" },
                new() { Name = "mode", Type = "string", Required = true, MaximumUtf8Bytes = 32, AllowedValues = ["brief", "detailed"] },
                new() { Name = "limits", Type = "string-list", MaximumUtf8Bytes = 16, MaximumItems = 4 }
            ]
        };
        File.WriteAllText(portableManifestPath, JsonSerializer.Serialize(portableManifest, CerebralJson.Options));
        var invalidSettingsPath = Path.Combine(packages, "y.bad-settings", ServicePluginRuntime.ManifestFileName);
        var invalidSettings = JsonSerializer.Deserialize<ServicePluginManifest>(File.ReadAllText(invalidSettingsPath), CerebralJson.Options)!;
        invalidSettings.SchemaVersion = 2;
        invalidSettings.PortableSettings = new()
        {
            Fields = [new() { Name = "duplicate", Type = "boolean" }, new() { Name = "duplicate", Type = "boolean" }]
        };
        File.WriteAllText(invalidSettingsPath, JsonSerializer.Serialize(invalidSettings, CerebralJson.Options));
        string ManifestPath(string id) => Path.Combine(packages, id, ServicePluginRuntime.ManifestFileName);
        var duplicateManifestPath = ManifestPath("y.duplicate-manifest");
        var duplicateManifest = File.ReadAllText(duplicateManifestPath);
        File.WriteAllText(duplicateManifestPath, duplicateManifest.Insert(duplicateManifest.IndexOf('{') + 1,
            "\"SchemaVersion\":1,"));
        var missingSchemaPath = ManifestPath("y.missing-schema");
        var missingSchema = JsonNode.Parse(File.ReadAllText(missingSchemaPath))!.AsObject();
        missingSchema.Remove("schemaVersion");
        File.WriteAllText(missingSchemaPath, missingSchema.ToJsonString(CerebralJson.Options));
        var missingVersionPath = ManifestPath("y.missing-version");
        var missingVersion = JsonNode.Parse(File.ReadAllText(missingVersionPath))!.AsObject();
        missingVersion.Remove("version");
        File.WriteAllText(missingVersionPath, missingVersion.ToJsonString(CerebralJson.Options));
        var wrongCaseVersionPath = ManifestPath("y.wrong-case-version");
        var wrongCaseVersion = JsonNode.Parse(File.ReadAllText(wrongCaseVersionPath))!.AsObject();
        wrongCaseVersion["Version"] = wrongCaseVersion["version"]!.DeepClone();
        wrongCaseVersion.Remove("version");
        File.WriteAllText(wrongCaseVersionPath, wrongCaseVersion.ToJsonString(CerebralJson.Options));
        var nestedDuplicatePath = ManifestPath("y.nested-duplicate-settings");
        var nestedDuplicate = JsonNode.Parse(File.ReadAllText(nestedDuplicatePath))!.AsObject();
        nestedDuplicate["schemaVersion"] = 2;
        nestedDuplicate["portableSettings"] = new JsonObject
        {
            ["version"] = 1,
            ["fields"] = new JsonArray(new JsonObject { ["name"] = "enabled", ["type"] = "boolean" })
        };
        var nestedDuplicateText = nestedDuplicate.ToJsonString(CerebralJson.Options);
        var portableStart = nestedDuplicateText.IndexOf("\"portableSettings\"", StringComparison.Ordinal);
        var nestedVersion = nestedDuplicateText.IndexOf("\"version\": 1", portableStart, StringComparison.Ordinal);
        File.WriteAllText(nestedDuplicatePath, nestedDuplicateText.Insert(nestedVersion, "\"Version\": 1, "));
        var schemaOneNullPath = ManifestPath("y.schema-one-null");
        var schemaOneNull = JsonNode.Parse(File.ReadAllText(schemaOneNullPath))!.AsObject();
        schemaOneNull["portableSettings"] = null;
        File.WriteAllText(schemaOneNullPath, schemaOneNull.ToJsonString(CerebralJson.Options));
        var missingSettingsVersionPath = ManifestPath("y.missing-settings-version");
        var missingSettingsVersion = JsonNode.Parse(File.ReadAllText(missingSettingsVersionPath))!.AsObject();
        missingSettingsVersion["schemaVersion"] = 2;
        missingSettingsVersion["portableSettings"] = new JsonObject
        {
            ["fields"] = new JsonArray(new JsonObject
                { ["name"] = "enabled", ["type"] = "boolean", ["required"] = false })
        };
        File.WriteAllText(missingSettingsVersionPath, missingSettingsVersion.ToJsonString(CerebralJson.Options));

        List<string> successful;
        List<WeakReference> contexts;
        using (var plugins = new ServicePluginRuntime(packages, data, new EventHub()))
        {
            var packageBindings = plugins.PackageBindings;
            successful = plugins.Status.Where(x => x.Loaded).Select(x => x.Id).ToList();
            if (!successful.SequenceEqual(["z.base", "a.consumer", "b.optional", "k.optional-cycle", "r.optional-present", "u.independent", "z.metadata"]))
                Console.WriteLine("Plugin admission diagnostics: " + string.Join(" | ", plugins.Status.Select(x =>
                    x.Id + "=" + (x.Loaded ? "loaded" : x.Error))));
            Check(successful.SequenceEqual(["z.base", "a.consumer", "b.optional", "k.optional-cycle", "r.optional-present", "u.independent", "z.metadata"]),
                "the real DLL loader initializes a deterministic dependency order and leaves unrelated packages available");
            Check(plugins.Status.Single(x => x.Id == "a.consumer").Loaded &&
                  packageBindings.Single(x => x.Id == "a.consumer").Dependencies.Single() is { Available: true, ResolvedVersion: "1.2.0-beta.1" },
                "required range resolution records the exact loaded prerelease version");
            using var availableSnapshot = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "a.consumer", "dependency-availability.json")));
            Check(availableSnapshot.RootElement.GetProperty("contractVersion").GetInt32() == 1 &&
                availableSnapshot.RootElement.GetProperty("dependencies")[0].GetProperty("code").GetString() == "available",
                "The actual service host exposes a copied version-one observation during initialization.");
            using var optionalSnapshot = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "b.optional", "dependency-availability.json")));
            var codes = optionalSnapshot.RootElement.GetProperty("dependencies").EnumerateArray()
                .Select(item => item.GetProperty("code").GetString()).ToArray();
            Check(codes.Contains("missing") && codes.Contains("incompatible"), "Optional service missing/incompatible outcomes are typed.");
            var optional = packageBindings.Single(x => x.Id == "b.optional");
            Check(optional.Loaded && optional.Dependencies.Count == 2 && optional.Dependencies.All(x => !x.Available && x.Optional && x.Reason is not null) &&
                  optional.Dependencies.Single(x => x.Id == "z.base").ResolvedVersion == "1.2.0-beta.1" &&
                  File.ReadAllText(Path.Combine(data, "b.optional", "dependency-state.txt")).Contains("z.base:False:1.2.0-beta.1", StringComparison.Ordinal),
                "missing and incompatible optional dependencies are unavailable in both diagnostics and the plugin host");
            Check(packageBindings.Single(x => x.Id == "r.optional-present").Dependencies.Single().Available,
                "an installed compatible optional dependency is available before its consumer initializes");
            Check(new[] { "c.missing", "d.transitive", "e.exclusive", "g.failed-dependent", "j.cycle-dependent", "t.metadata" }
                    .All(id => !plugins.Status.Single(x => x.Id == id).Loaded && !File.Exists(Path.Combine(data, id, "dependency-state.txt"))),
                "missing, exclusive upper bound, failed, cyclic, and exact-metadata mismatches stop dependent initialization");
            Check(new[] { "h.cycle", "i.cycle", "l.overlap-cycle", "m.overlap-cycle", "n.overlap-cycle" }
                    .All(id => plugins.Status.Single(x => x.Id == id).Error!.Contains("cycle", StringComparison.OrdinalIgnoreCase)) &&
                  packageBindings.Single(x => x.Id == "k.optional-cycle").Dependencies.Single() is { Available: false, Optional: true },
                "cycles including overlapping optional edges block all cycle members but not optional consumers outside the cycle");
            Check(new[] { "o.duplicate", "p.empty-range", "q.ambiguous-range", "s.four-parts", "v.too-many", "w.unconstrained" }
                    .All(id => !plugins.Status.Single(x => x.Id == id).Loaded && !Directory.Exists(Path.Combine(data, id))),
                "duplicate, ambiguous, unbounded, oversized and malformed metadata is rejected before plugin construction");
            Check(plugins.Status.Single(x => x.Id == "x.private-binding") is { Loaded: false, Error: { } privateError } &&
                  privateError.Contains("Cerebral.Tools", StringComparison.Ordinal),
                "a package cannot silently bind an undeclared private assembly from the Worker default load context");
            Check(packageBindings is not ServicePluginPackageBinding[] && packageBindings.All(x => x.Dependencies is not ServicePluginDependencyBinding[]),
                "resolved package snapshots do not expose mutable dependency arrays");
            Check(plugins.PortableSettingsSchemas.Single() is { Key: "z.base", Value: { Version: 3 } } schema &&
                  schema.Value.Fields.Count == 3 && schema.Value.Fields.All(field => field.AllowedValues is not List<string>),
                "schema 2 exposes an immutable validated portable-settings declaration without executing settings code");
            Check(!plugins.Status.Single(x => x.Id == "y.bad-settings").Loaded &&
                  !plugins.PortableSettingsSchemas.ContainsKey("y.bad-settings"),
                "invalid portable-settings declarations fail before plugin construction or publication");
            Check(new[] { "y.duplicate-manifest", "y.missing-schema", "y.missing-version", "y.wrong-case-version",
                        "y.nested-duplicate-settings", "y.schema-one-null", "y.missing-settings-version" }
                    .All(id => !plugins.Status.Single(x => x.Id == id).Loaded && !Directory.Exists(Path.Combine(data, id))),
                "duplicate, case-aliased, omitted and null manifest contract fields fail before plugin construction");
            contexts = AssemblyLoadContext.All.Where(x => x.IsCollectible && x.Assemblies.Any(a =>
                a.Location.StartsWith(packages + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                .Select(x => new WeakReference(x)).ToList();
        }
        var stopped = File.ReadAllLines(Path.Combine(data, "order.log")).Where(x => x.StartsWith("stop ", StringComparison.Ordinal))
            .Select(x => x[5..]).Where(successful.Contains).ToList();
        Check(stopped.SequenceEqual(successful.AsEnumerable().Reverse()), "plugins dispose consumers before their dependencies");
        Console.WriteLine($"Plugin dependencies: {checks} checks passed (real loader with native deterministic fixture DLLs; no model or external provider).");
        return contexts;
    }
}

/// <summary>Loaded through the actual service package boundary; no host internals or provider I/O.</summary>
public sealed class FeatureFixturePlugin : IServicePlugin, IServicePluginFeatureModuleV1, IToolExtension
{
    private IServicePluginHost? host;
    public static JsonElement Schema
    {
        get
        {
            // Do not put a collectible fixture CLR type in the process-wide serializer cache.
            using var document = JsonDocument.Parse("""{"type":"object","additionalProperties":false}""");
            return document.RootElement.Clone();
        }
    }
    public static PluginFeatureOperationV1 Operation => new("fixture.echo", "fixture.echo", 1,
        PluginFeatureContractV1.ComputeSchemaSha256(Schema), PluginFeatureContractV1.ComputeSchemaSha256(Schema));
    public static PluginFeatureRequirementV1 Requirement => new("echo", "service", "feature.provider", "1.0.0", null, null, false, Operation);
    public static JsonElement TaskOutput
    {
        get
        {
            using var document = JsonDocument.Parse("""{"type":"object"}""");
            return document.RootElement.Clone();
        }
    }
    public static PluginFeatureOperationV1 TaskOperation => new("fixture.task-list", "fixture.task-list", 1,
        PluginFeatureContractV1.ComputeSchemaSha256(CerebralTaskWorkflowSchema.Request), PluginFeatureContractV1.ComputeSchemaSha256(TaskOutput));
    public static PluginFeatureRequirementV1 TaskRequirement => new("task-list", "service", "feature.task-provider", "1.0.0", null, null, false, TaskOperation);
    public FeatureFixturePlugin()
    {
        var package = Path.GetDirectoryName(typeof(FeatureFixturePlugin).Assembly.Location)!;
        File.AppendAllLines(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(package))!, "construct.log"), [Path.GetFileName(package)]);
    }
    public IReadOnlyList<IToolExtension> ToolExtensions => host?.PluginId == "feature.provider" ? [this] : [];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => [];
    public IReadOnlyList<PluginFeatureDeclarationV1> Features => host?.PluginId switch
    {
        "feature.provider" => [new(Operation, "tool", "feature.echo", 1)],
        "feature.task-provider" => [new(TaskOperation, "workflow-command", CerebralTaskWorkflowSchema.CommandId, 1)],
        _ => []
    };
    public IReadOnlyList<ToolDescriptor> Tools => [new("feature.echo", "Fixture echo", Schema, "files")
        { Feature = new(Operation, Schema) }];
    public void Initialize(IServicePluginHost value) => host = value;
    public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken token) =>
        Task.FromResult(new ToolResult(true, "{}"));
    public void Dispose() { if (host is not null) File.WriteAllText(Path.Combine(host.DataDirectory, "disposed"), "disposed"); }
}

