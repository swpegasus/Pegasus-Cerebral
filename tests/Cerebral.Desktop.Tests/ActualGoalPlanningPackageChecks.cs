using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Desktop.Tests;

/// <summary>Actual current archives and public metadata/preparation consumers only.
/// No plugin construction, assembly load, catalog mutation, Worker, provider or UI window.</summary>
internal static class ActualGoalPlanningPackageChecks
{
    private const string Root = @"C:\CodexProjects\Pegasus Cerebral\build\GoalPlanningComponents-20261203-r1";
    private const string Invocation = "plugin-feature-invocation/1", Input = "plugin-feature-input-snapshots/1";
    private sealed record Spec(string Label, string Relative, long Bytes, string Sha);
    private static readonly Spec[] Inputs =
    [
        new("goal-dll", "SourceStage/Desktop/pegasus.goal-card/Cerebral.GoalCardPlugin.dll", 61952, "65205cb5d71c41b6d03e43c830bd27b49f20289e2f0a6343c72bbeee184295df"),
        new("goal-manifest", "SourceStage/Desktop/pegasus.goal-card/desktop-plugin.json", 1232, "fcad12f0734e7ce62d28fad8f613bcc36ec52dcb0326eda99c0b61364f6ea730"),
        new("native-dll", "SourceStage/PlanningFeature/Plugins/Desktop/pegasus.planning/Cerebral.PlanningPlugin.Native.dll", 46592, "69519cc5b2cc42254335e1f9191f4e948842693b1971e9ab89f0000366525f59"),
        new("native-manifest", "SourceStage/PlanningFeature/Plugins/Desktop/pegasus.planning/desktop-plugin.json", 2430, "feaef72f3711b1bfcaf82c399a11a4df8cc4f943d23aa65dbd7d26d617c038b8"),
        new("service-dll", "SourceStage/PlanningFeature/Plugins/Service/pegasus.planning/Cerebral.PlanningPlugin.Service.dll", 27648, "2bc773b354f48a86720f3a87d677a4c9c7de4341a42e6ffd8f49bf746785f0de"),
        new("service-manifest", "SourceStage/PlanningFeature/Plugins/Service/pegasus.planning/service-plugin.json", 1179, "6609dc105a58c4ff35aa2f564f265233b1ddc80e6e767c07b9adff9673b4f71d"),
        new("goal-archive", "Packages/pegasus.goal-card-1.0.0.CerebralPlugin", 27824, "5d7875ee8d1ffbf7e2d334f98454e7d216b004ac615897a52a772e13f80bf6d1"),
        new("planning-archive", "Packages/pegasus.planning-0.1.0.CerebralFeature", 34865, "19faddefdc87639ff639f108fa1f86cc67827896dc1deffaa1bc55e2ad2a2c7d")
    ];
    private sealed class Pin : IDisposable
    {
        internal readonly string Label, Path, Sha;
        internal readonly long Bytes;
        internal readonly FileStream Stream;
        internal Pin(string label, string path, long bytes, string sha)
        {
            Label = label; Path = path; Bytes = bytes; Sha = sha;
            ScopedFilePolicy.RejectLinks(path);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Expected a plain metadata input.");
            Stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { Verify(); } catch { Stream.Dispose(); throw; }
        }
        internal void Verify()
        {
            ScopedFilePolicy.RejectLinks(Path);
            if (Stream.Length != Bytes) throw new InvalidDataException("Input length changed.");
            Stream.Position = 0;
            var hash = Convert.ToHexStringLower(SHA256.HashData(Stream));
            Stream.Position = 0;
            if (hash != Sha) throw new InvalidDataException("Input digest changed.");
        }
        internal byte[] SmallBytes()
        {
            if (Bytes > 65536) throw new InvalidDataException("Manifest bound exceeded.");
            Stream.Position = 0; var bytes = new byte[checked((int)Bytes)]; Stream.ReadExactly(bytes); Stream.Position = 0;
            return bytes;
        }
        public void Dispose() => Stream.Dispose();
    }
    private sealed record Header(string Role, string AssemblyVersion, string Machine, int MatchedHostReferences);

    internal static int Run(string absoluteComponentRoot)
    {
        var checks = 0; var stage = "arguments"; var failure = "none"; var cleanupFailures = 0;
        var original = new List<Pin>(); var extracted = new List<Pin>();
        var hostPins = new List<Pin>(); var headers = new List<Header>();
        PreparedCerebralPluginPackage? goal = null; PreparedCerebralFeaturePackage? planning = null;
        var goalPrepared = false; var planningPrepared = false; var goalDisposed = false; var planningDisposed = false;
        var sourcePostHashes = 0; var extractedPostHashes = 0; var hostPostHashes = 0; var currentnessChecks = 0;
        var discoveredPackageCount = 0; var discoveryKindsQualified = false;
        string? desktopFingerprint = null, serviceFingerprint = null;
        void Check(bool value) { if (!value) throw new InvalidDataException("Actual package metadata check refused."); checks++; }
        try
        {
            Check(OperatingSystem.IsWindows() && Environment.Is64BitProcess && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA);
            Check(Path.IsPathFullyQualified(absoluteComponentRoot) && absoluteComponentRoot == Path.GetFullPath(absoluteComponentRoot) && absoluteComponentRoot == Root);
            InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
            ScopedFilePolicy.RejectLinks(Root);
            stage = "original-inputs";
            foreach (var spec in Inputs)
                original.Add(new(spec.Label, Path.Combine(Root, spec.Relative.Replace('/', Path.DirectorySeparatorChar)), spec.Bytes, spec.Sha));
            Check(original.Count == 8);
            foreach (var directory in Inputs.Select(spec => Path.GetDirectoryName(spec.Relative)!).Distinct(StringComparer.Ordinal))
            {
                var expected = Inputs.Where(spec => Path.GetDirectoryName(spec.Relative) == directory)
                    .Select(spec => Path.GetFileName(spec.Relative)).ToHashSet(StringComparer.Ordinal);
                var count = 0;
                foreach (var entry in Directory.EnumerateFileSystemEntries(Path.Combine(Root, directory)))
                {
                    Check(++count <= 8 && expected.Remove(Path.GetFileName(entry)));
                    ScopedFilePolicy.RejectLinks(entry);
                    Check((File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0);
                }
                Check(expected.Count == 0);
            }
            stage = "directory-discovery";
            // Discovery supplies candidate facts only; the original archive leases remain live.
            var discovered = ComponentPackageInbox.Scan(Path.Combine(Root, "Packages"));
            discoveredPackageCount = discovered.Count;
            Check(discoveredPackageCount == 2);
            foreach (var expected in new[] { (Label: "goal-archive", Kind: "CerebralPlugin"), (Label: "planning-archive", Kind: "CerebralFeature") })
            {
                var archive = original.Single(pin => pin.Label == expected.Label);
                var rows = discovered.Where(row => string.Equals(row.CanonicalPath, archive.Path, StringComparison.Ordinal)).ToArray();
                Check(rows.Length == 1);
                var row = rows[0];
                Check(row.InspectionError is null && row.Length == archive.Bytes &&
                    string.Equals(row.FileName, Path.GetFileName(archive.Path), StringComparison.Ordinal) &&
                    string.Equals(row.ExtensionKind, expected.Kind, StringComparison.Ordinal));
            }
            discoveryKindsQualified = true;
            var host = new Dictionary<string, AssemblyName>(StringComparer.Ordinal);
            foreach (var assembly in new[] { typeof(IDesktopPlugin).Assembly, typeof(PluginFeatureContractV1).Assembly, typeof(NativeDesktopPluginPackage).Assembly })
            {
                var name = assembly.GetName(); Check(name.Name is "Cerebral.Desktop.Plugins" or "Cerebral.Contracts" or "Cerebral.Core");
                Check(!assembly.IsDynamic && Path.IsPathFullyQualified(assembly.Location) && host.TryAdd(name.Name!, name));
                ScopedFilePolicy.RejectLinks(assembly.Location);
                using var snapshot = new FileStream(assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read);
                Check(snapshot.Length is > 0 and <= 67108864);
                var hash = Convert.ToHexStringLower(SHA256.HashData(snapshot));
                hostPins.Add(new("host-" + name.Name, assembly.Location, snapshot.Length, hash));
            }
            Check(host.Count == 3 && host["Cerebral.Desktop.Plugins"].Version == new Version(1, 0, 0, 0));
            Pin At(string label) => original.Single(pin => pin.Label == label);
            Pin Extract(string label, string path)
            {
                var source = At(label); var pin = new Pin(label, path, source.Bytes, source.Sha); extracted.Add(pin); return pin;
            }
            stage = "goal-prepare";
            goal = CerebralPluginPackage.Prepare(At("goal-archive").Path); goalPrepared = true;
            var outer = goal.Inspection.Package;
            Check(outer.SchemaVersion == 3 && outer.Contract == "pegasus.cerebral.plugin" && outer.Kind == "desktop" &&
                outer.Id == "pegasus.goal-card" && outer.Version == "1.0.0" && outer.Payload == "plugin/desktop-plugin.json" &&
                outer.SettingsMode == "none" && outer.SettingsEntry is null && outer.Resources is { Count: 0 } && goal.Settings is null &&
                goal.Inspection.FileCount == 3 && goal.Inspection.PackageBytes == 27824);
            var goalManifest = Extract("goal-manifest", goal.DesktopManifestPath);
            var goalDll = Extract("goal-dll", Path.Combine(Path.GetDirectoryName(goal.DesktopManifestPath)!, "Cerebral.GoalCardPlugin.dll"));
            Check(goalManifest.SmallBytes().AsSpan().SequenceEqual(At("goal-manifest").SmallBytes()));
            var goalIdentity = NativeDesktopPluginPackage.InspectWithHostFacetRequirements(goal.DesktopManifestPath);
            CheckNative(goalIdentity, "pegasus.goal-card", "1.0.0", "Cerebral.GoalCardPlugin.GoalCardPlugin", true, Check);
            NativeDesktopPluginPackage.ValidateEntryPoint(goalIdentity); checks++;
            var goalFacets = Cerebral.Packaging.DesktopPluginHostFacetMetadata.ReadRequiredHostFacets(goalDll.Path);
            var union = goalIdentity.RequiredHostFacets!.Concat(goalFacets).ToHashSet(StringComparer.Ordinal);
            Check(outer.RequiredHostFacets is { Count: > 0 and <= 8 } && outer.RequiredHostFacets.Count == union.Count && union.SetEquals(outer.RequiredHostFacets));
            Check(goalFacets.Contains(Invocation, StringComparer.Ordinal) && goalFacets.Contains(Input, StringComparer.Ordinal));
            headers.Add(ReadHeader(goalDll, "goal", "Cerebral.GoalCardPlugin", ["Cerebral.Desktop.Plugins", "Cerebral.Contracts"], host, Check));
            stage = "planning-prepare";
            planning = PreparedCerebralFeaturePackage.Prepare(At("planning-archive").Path); planningPrepared = true;
            planning.RequireCurrent(); currentnessChecks++;
            Check(planning.Manifest.Id == "pegasus.planning" && planning.Manifest.Version == "0.1.0" &&
                planning.Manifest.Surfaces.Count == 2 && planning.Manifest.Surfaces.ToHashSet(StringComparer.Ordinal)
                    .SetEquals(["Plugins/Desktop", "Plugins/Service"]) && planning.ArchiveSha256 == At("planning-archive").Sha &&
                planning.DesktopManifestPath is not null && planning.ServiceManifestPath is not null);
            var nativeManifest = Extract("native-manifest", planning.DesktopManifestPath!);
            var nativeDll = Extract("native-dll", Path.Combine(Path.GetDirectoryName(planning.DesktopManifestPath!)!, "Cerebral.PlanningPlugin.Native.dll"));
            var serviceManifest = Extract("service-manifest", planning.ServiceManifestPath!);
            var serviceDll = Extract("service-dll", Path.Combine(Path.GetDirectoryName(planning.ServiceManifestPath!)!, "Cerebral.PlanningPlugin.Service.dll"));
            Check(nativeManifest.SmallBytes().AsSpan().SequenceEqual(At("native-manifest").SmallBytes()));
            Check(serviceManifest.SmallBytes().AsSpan().SequenceEqual(At("service-manifest").SmallBytes()));
            stage = "entrypoints-and-headers";
            var nativeIdentity = NativeDesktopPluginPackage.InspectWithHostFacetRequirements(planning.DesktopManifestPath!);
            CheckNative(nativeIdentity, "pegasus.planning", "0.1.0", "Cerebral.PlanningPlugin.Native.PlanningDesktopPlugin", false, Check);
            NativeDesktopPluginPackage.ValidateEntryPoint(nativeIdentity); checks++;
            var nativeFacets = Cerebral.Packaging.DesktopPluginHostFacetMetadata.ReadRequiredHostFacets(nativeDll.Path);
            Check(nativeFacets.Contains(Invocation, StringComparer.Ordinal) && nativeFacets.Contains(Input, StringComparer.Ordinal));
            headers.Add(ReadHeader(nativeDll, "native", "Cerebral.PlanningPlugin.Native", ["Cerebral.Desktop.Plugins", "Cerebral.Contracts"], host, Check));
            headers.Add(ReadHeader(serviceDll, "service", "Cerebral.PlanningPlugin.Service", ["Cerebral.Core", "Cerebral.Contracts"], host, Check));
            CheckServiceHeader(serviceManifest, Check);
            desktopFingerprint = planning.DesktopFingerprint; serviceFingerprint = planning.ServiceFingerprint;
            Check(IsHash(desktopFingerprint) && IsHash(serviceFingerprint) &&
                desktopFingerprint == NativeDesktopPluginPackage.ComputeFingerprint(planning.DesktopManifestPath!));
            planning.RequireCurrent(); currentnessChecks++;
            stage = "complete";
        }
        catch { failure = stage + "-refused"; }
        finally
        {
            // Product APIs alone dispose their own extractions. Goal uses inherited Temp;
            // Feature has its own private-root contract. No manual tree deletion is added.
            if (planning is not null)
                try { planning.RequireCurrent(); currentnessChecks++; } catch { cleanupFailures++; }
            foreach (var pin in extracted)
                try { pin.Verify(); extractedPostHashes++; } catch { cleanupFailures++; }
            foreach (var pin in extracted)
                try { pin.Dispose(); } catch { cleanupFailures++; }
            if (planning is not null)
                try { planning.Dispose(); planningDisposed = true; } catch { cleanupFailures++; }
            if (goal is not null)
                try { goal.Dispose(); goalDisposed = true; } catch { cleanupFailures++; }
            foreach (var pin in original)
                try { pin.Verify(); sourcePostHashes++; } catch { cleanupFailures++; }
            foreach (var pin in hostPins)
                try { pin.Verify(); hostPostHashes++; } catch { cleanupFailures++; }
            foreach (var pin in original.Concat(hostPins))
                try { pin.Dispose(); } catch { cleanupFailures++; }
        }
        var passed = failure == "none" && cleanupFailures == 0 && goalPrepared && planningPrepared && goalDisposed && planningDisposed &&
            discoveredPackageCount == 2 && discoveryKindsQualified && original.Count == 8 && sourcePostHashes == 8 && extracted.Count == 6 && extractedPostHashes == 6 && hostPostHashes == 3;
        var report = JsonSerializer.Serialize(new
        {
            schema = "cerebral.actual-goal-planning-package-checks/1", status = passed ? "pass" : "nonpass", failureCode = failure, checks,
            originalInputCount = original.Count, sourcePostHashes, extractedInputCount = extracted.Count, extractedPostHashes, hostPostHashes,
            discoveredPackageCount, discoveryKindsQualified,
            goalPrepared, planningPrepared, goalDisposed, planningDisposed, currentnessChecks, desktopFingerprint, serviceFingerprint, headers,
            expectedGoalArchiveSha256 = Inputs[6].Sha, expectedPlanningArchiveSha256 = Inputs[7].Sha, cleanupFailures,
            goalExtractionPrivateAclIndependentlyProven = false, cooperativeScopeOnly = true,
            productOwnedTempExtractionOnly = true, sourceStageOrPackagesDeleted = false, pluginAssemblyLoadedOrInstantiated = false,
            sdkReferenceComparisonIsNotCryptographicMappedImageAttestation = true, serviceRuntimeValidationQualified = false,
            installedOrActivationAuthority = false, workerOrModelOrProviderInvoked = false, nativeUiQualified = false, fullGoalComplete = false
        });
        if (Encoding.UTF8.GetByteCount(report) > 16384)
        {
            Console.WriteLine("{\"schema\":\"cerebral.actual-goal-planning-package-checks/1\",\"status\":\"nonpass\",\"failureCode\":\"report-bound\"}");
            return 1;
        }
        Console.WriteLine(report);
        return passed ? 0 : 1;
    }

    internal static int ReadPrivateCatalog(string canonicalRoot)
    {
        var checks = 0; var stage = "arguments"; var failure = "none"; var cleanupFailures = 0;
        var pins = new List<Pin>(); var postHashes = 0; var installedCount = 0;
        string? observedId = null, observedVersion = null, packageFingerprint = null;
        bool? observedEnabled = null;
        var contentQualified = false;
        void Check(bool value) { if (!value) throw new InvalidDataException("Private catalog readback refused."); checks++; }
        void ExistingDirectory(string directory)
        {
            for (string? current = directory; current is not null; current = Path.GetDirectoryName(current))
            {
                ScopedFilePolicy.RejectLinks(current);
                Check((File.GetAttributes(current) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory);
            }
        }
        void Members(string directory, string[] directories, string[] files)
        {
            ExistingDirectory(directory);
            var expectedDirectories = directories.ToHashSet(StringComparer.Ordinal);
            var expectedFiles = files.ToHashSet(StringComparer.Ordinal);
            var count = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                Check(++count <= 8);
                ScopedFilePolicy.RejectLinks(entry);
                var attributes = File.GetAttributes(entry);
                Check((attributes & FileAttributes.ReparsePoint) == 0);
                Check((attributes & FileAttributes.Directory) != 0
                    ? expectedDirectories.Remove(Path.GetFileName(entry)) : expectedFiles.Remove(Path.GetFileName(entry)));
            }
            Check(expectedDirectories.Count == 0 && expectedFiles.Count == 0);
        }
        try
        {
            Check(OperatingSystem.IsWindows() && Environment.Is64BitProcess && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA);
            InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
            using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                Check(identity.User?.Value == "S-1-5-21-1064206094-724938797-970556320-1001" &&
                    identity.ImpersonationLevel == System.Security.Principal.TokenImpersonationLevel.None && process.SessionId == 1);
            var expectedRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CerebralGoalCard-01a12d3c-r2");
            Check(Path.IsPathFullyQualified(canonicalRoot) && canonicalRoot == Path.GetFullPath(canonicalRoot) &&
                string.Equals(canonicalRoot, expectedRoot, StringComparison.Ordinal));
            var catalogRoot = Path.Combine(expectedRoot, "config-ui", "Plugins", "Desktop");
            stage = "existing-catalog";
            ExistingDirectory(catalogRoot);
            var settings = Path.Combine(catalogRoot, ".settings");
            var packages = Path.Combine(catalogRoot, ".packages");
            var store = Path.Combine(packages, "pegasus.goal-card");
            Members(catalogRoot, [".packages", ".settings"], []);
            Members(packages, ["pegasus.goal-card"], []);
            Members(settings, [], [".catalog-publication.lock", "pegasus.goal-card.active.json", "pegasus.goal-card.json"]);
            ExistingDirectory(store);
            string? generation = null; var generationCount = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries(store))
            {
                Check(++generationCount == 1);
                generation = Path.GetFileName(entry);
                Check(System.Text.RegularExpressions.Regex.IsMatch(generation, @"\A1\.0\.0-[a-f0-9]{32}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant));
                ExistingDirectory(entry);
            }
            Check(generationCount == 1 && generation is not null);
            var selectedDirectory = Path.Combine(store, generation!);
            var manifestPath = Path.Combine(selectedDirectory, "desktop-plugin.json");
            Members(selectedDirectory, [], ["desktop-plugin.json", "Cerebral.GoalCardPlugin.dll"]);
            // The public reader calls CreateDirectory/OpenOrCreate for its lock. Admit and
            // retain the existing empty lock first, so this observation cannot initialize it.
            pins.Add(new("publication-lock", Path.Combine(settings, ".catalog-publication.lock"), 0,
                "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"));
            foreach (var name in new[] { "pegasus.goal-card.active.json", "pegasus.goal-card.json" })
            {
                var statePath = Path.Combine(settings, name);
                ScopedFilePolicy.RejectLinks(statePath);
                using var snapshot = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                Check(snapshot.Length is > 0 and <= 4096);
                pins.Add(new("catalog-state", statePath, snapshot.Length, Convert.ToHexStringLower(SHA256.HashData(snapshot))));
            }
            pins.Add(new("installed-manifest", manifestPath, Inputs[1].Bytes, Inputs[1].Sha));
            pins.Add(new("installed-dll", Path.Combine(selectedDirectory, "Cerebral.GoalCardPlugin.dll"), Inputs[0].Bytes, Inputs[0].Sha));
            stage = "typed-catalog";
            var catalog = new DesktopPluginCatalog(catalogRoot);
            var rows = catalog.List(); installedCount = rows.Count;
            Check(installedCount == 1);
            var selected = rows[0]; observedId = selected.Id; observedVersion = selected.Version; observedEnabled = selected.Enabled;
            Check(selected.Id == "pegasus.goal-card" && selected.Version == "1.0.0" && !selected.Enabled && selected.Error is null &&
                string.Equals(selected.Directory, selectedDirectory, StringComparison.Ordinal) &&
                string.Equals(selected.ManifestPath, manifestPath, StringComparison.Ordinal) &&
                Path.GetFullPath(selected.Directory) == selected.Directory && Path.GetFullPath(selected.ManifestPath) == selected.ManifestPath);
            var typed = catalog.Inspect(selected.ManifestPath);
            Check(typed.Id == selected.Id && typed.Version == selected.Version && typed.SchemaVersion == 4);
            var raw = NativeDesktopPluginPackage.InspectWithHostFacetRequirements(selected.ManifestPath);
            CheckNative(raw, "pegasus.goal-card", "1.0.0", "Cerebral.GoalCardPlugin.GoalCardPlugin", true, Check);
            packageFingerprint = NativeDesktopPluginPackage.ComputeFingerprint(selected.ManifestPath);
            Check(IsHash(packageFingerprint));
            var after = catalog.List();
            Check(after.Count == 1 && after[0] == selected);
            Members(catalogRoot, [".packages", ".settings"], []);
            Members(packages, ["pegasus.goal-card"], []);
            Members(store, [generation!], []);
            Members(settings, [], [".catalog-publication.lock", "pegasus.goal-card.active.json", "pegasus.goal-card.json"]);
            Members(selectedDirectory, [], ["desktop-plugin.json", "Cerebral.GoalCardPlugin.dll"]);
            contentQualified = true;
        }
        catch { failure = stage + "-refused"; }
        finally
        {
            foreach (var pin in pins)
            {
                try { pin.Verify(); postHashes++; } catch { cleanupFailures++; }
            }
            foreach (var pin in pins) { try { pin.Dispose(); } catch { cleanupFailures++; } }
        }
        var passed = failure == "none" && contentQualified && pins.Count == 5 && postHashes == 5 && cleanupFailures == 0;
        var report = JsonSerializer.Serialize(new
        {
            schema = "cerebral.goal-card-private-catalog-checks/1", status = passed ? "pass" : "nonpass", failureCode = failure,
            checks, installedCount, observedId, observedVersion, observedEnabled, packageFingerprint, contentQualified,
            heldInputs = pins.Count, postHashes, cleanupFailures,
            expectedManifestSha256 = Inputs[1].Sha, expectedDllSha256 = Inputs[0].Sha,
            measuredManifestSha256 = postHashes == 5 ? Inputs[1].Sha : null,
            measuredDllSha256 = postHashes == 5 ? Inputs[0].Sha : null,
            independentTypedCatalogSnapshot = contentQualified, liveOwnerOrConnectionAttested = false, privateAclAttested = false,
            runtimeAbsenceAttested = false, pluginLoadedOrEnabled = false, installationOrUpdateAttempted = false,
            workerOrModelOrProviderInvoked = false, acceptedGoalUiQualified = false, fullGoalComplete = false
        });
        if (Encoding.UTF8.GetByteCount(report) > 8192)
        {
            Console.WriteLine("{\"schema\":\"cerebral.goal-card-private-catalog-checks/1\",\"status\":\"nonpass\",\"failureCode\":\"report-bound\"}");
            return 1;
        }
        Console.WriteLine(report);
        return passed ? 0 : 1;
    }

    private static Header ReadHeader(Pin pin, string role, string expectedName, string[] required,
        IReadOnlyDictionary<string, AssemblyName> host, Action<bool> check)
    {
        pin.Verify(); pin.Stream.Position = 0;
        using var pe = new PEReader(pin.Stream, PEStreamOptions.LeaveOpen);
        check(pe.HasMetadata && pe.PEHeaders.CorHeader is { } cor &&
            (cor.Flags & CorFlags.ILOnly) != 0 && (cor.Flags & CorFlags.Requires32Bit) == 0);
        // I386 is a normal AnyCPU managed library header, not a Windows x86 Worker apphost.
        var machine = pe.PEHeaders.CoffHeader.Machine;
        check(machine is Machine.I386 or Machine.Amd64 or Machine.Arm64);
        var metadata = pe.GetMetadataReader(); var definition = metadata.GetAssemblyDefinition();
        check(metadata.GetString(definition.Name) == expectedName);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in metadata.AssemblyReferences)
        {
            var reference = metadata.GetAssemblyReference(handle); var name = metadata.GetString(reference.Name);
            if (!host.TryGetValue(name, out var current)) continue;
            byte[] token = reference.PublicKeyOrToken.IsNil ? [] : metadata.GetBlobBytes(reference.PublicKeyOrToken);
            check((reference.Flags & AssemblyFlags.PublicKey) == 0 && reference.Version == current.Version &&
                (reference.Culture.IsNil ? "" : metadata.GetString(reference.Culture)) == (current.CultureName ?? "") &&
                token.AsSpan().SequenceEqual(current.GetPublicKeyToken() ?? []) && matched.Add(name));
        }
        check(required.All(matched.Contains));
        return new(role, definition.Version.ToString(), "0x" + ((ushort)machine).ToString("x4"), matched.Count);
    }
    private static void CheckNative(NativeDesktopPluginIdentity identity, string id, string version, string entry, bool optional, Action<bool> check)
    {
        check(identity.SchemaVersion == 4 && identity.Id == id && identity.Version == version && identity.EntryType == entry &&
            identity.Dependencies.Count == 0 && identity.RequiredHostFacets is { Count: 2 } &&
            identity.RequiredHostFacets.ToHashSet(StringComparer.Ordinal).SetEquals([Invocation, Input]));
        var requirements = identity.FeatureRequirements!;
        check(requirements is not null && requirements.Count == (optional ? 1 : 3));
        var expected = new Dictionary<string, (string Input, string Output)>(StringComparer.Ordinal)
        {
            ["browse-plans"] = ("225f1e9f04de4999a79cff1ffffcd26b767b521a9893c46ffc8399423c9bf945", "eae4d7aea41e432e931b2dc16e7bce32b586de7fbb0b0b3fde692b0526808edb"),
            ["read-plan"] = ("52db02a45fbce5869edfd32349ad9dfd28f834a906a8a52479d85bb57cfe8d38", "3dd36aa827a3d776706844aa4325cdba795d95dd690b0ff9b689f12a0a336f14"),
            ["create-plan"] = ("102834c4562017da9c04d48533f5b1f08bf7da1c00872b35ea4538b87cd82313", "cf9bc766b7104caac024dd5b2501608a90a6f119c66dd7305ca28515b1dfcbc3")
        };
        foreach (var r in requirements!)
        {
            check(expected.TryGetValue(r.Key, out var hashes) && (!optional || r.Key == "create-plan") && r.ProviderRuntime == "service" &&
                r.ProviderId == "pegasus.planning" && r.ExactVersion == "0.1.0" && r.MinimumVersion is null && r.MaximumVersionExclusive is null &&
                r.Optional == optional && r.Operation.Id == r.Key && r.Operation.ContractId == "pegasus.planning." + r.Key &&
                r.Operation.Version == 1 && r.Operation.InputSchemaSha256 == hashes.Input && r.Operation.OutputSchemaSha256 == hashes.Output);
        }
    }
    private static void CheckServiceHeader(Pin pin, Action<bool> check)
    {
        using var document = JsonDocument.Parse(pin.SmallBytes()); var value = document.RootElement;
        check(value.GetProperty("schemaVersion").GetInt32() == 2 && value.GetProperty("contract").GetString() == "pegasus.cerebral.service" &&
            value.GetProperty("apiVersion").GetInt32() == 1 && value.GetProperty("id").GetString() == "pegasus.planning" &&
            value.GetProperty("version").GetString() == "0.1.0" && value.GetProperty("assembly").GetString() == "Cerebral.PlanningPlugin.Service.dll" &&
            value.GetProperty("entryType").GetString() == "Cerebral.PlanningPlugin.PlanningServicePlugin" && value.GetProperty("dependencies").GetArrayLength() == 0);
        var facets = value.GetProperty("requiredHostFacets").EnumerateArray().Select(x => x.GetString()).ToArray();
        check(facets.Length == 2 && facets.ToHashSet(StringComparer.Ordinal).SetEquals([Invocation, "plugin-feature-continuation/1"]));
        var requirements = PluginFeatureRequirementsPolicy.Read(value.GetProperty("featureRequirements"));
        check(requirements.Count == 1);
        var r = requirements.Single();
        check(r.Key == "task-workflow" && r.ProviderRuntime == "host" && r.ProviderId == "cerebral.host" && r.ExactVersion is null &&
            r.MinimumVersion == "1.4.0" && r.MaximumVersionExclusive == "2.0.0" && !r.Optional &&
            r.Operation.Id == "task-workflow-operation" && r.Operation.ContractId == "cerebral.task-workflow-operation" && r.Operation.Version == 1 &&
            r.Operation.InputSchemaSha256 == "9ef1ee655be9b1ec8b54991156cf5f559bbc87a647a33fd2b7b53d3f87cbcc8d" &&
            r.Operation.OutputSchemaSha256 == "e9dbe0902c0d7c5ac84df448abb3950eeeb09e4a68e22c77d1bd1e5435245812");
    }
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
