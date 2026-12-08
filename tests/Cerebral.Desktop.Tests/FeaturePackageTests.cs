using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Core;
using Cerebral.Desktop.Plugins;
using Cerebral.Contracts.Plugins;

namespace Cerebral.Desktop.Tests;

/// <summary>Actual bounded archive/native-metadata preparation plus pure retained-stream
/// fingerprint checks. No plugin construction, native/model load, installed state or deployment.</summary>
internal static class FeaturePackageTests
{
    private sealed record CandidateFailure(string Stage, Exception Original);
    private sealed record CandidateOutcome(IReadOnlyList<CandidateFailure> Failures,
        bool PreparedOwnerReturned, PreparedCerebralFeaturePackage? UnconfirmedPreparedOwner,
        FileStream? UnconfirmedArchiveOwner, Microsoft.Win32.SafeHandles.SafeFileHandle? UnconfirmedArchiveHandle);
    // Only this isolated single-run mode writes this slot. Originals/received owners
    // survive method return and reporting failure until the original process exits.
    private static CandidateOutcome? retainedCandidateOutcome;
    private static string CandidateFailureCategory(Exception error) => error switch
    {
        AggregateException => "aggregate",
        UnauthorizedAccessException => "access",
        IOException => "io",
        ArgumentException => "argument",
        InvalidOperationException => "state",
        NotSupportedException => "unsupported",
        System.Text.Json.JsonException => "json",
        System.Security.SecurityException => "security",
        OperationCanceledException => "cancellation",
        _ => "other"
    };
    // Isolated process only. Preparation never constructs Application, Window or service code.
    internal static int ConsumeCandidate(string archiveArgument, string expectedSha256, string scratchArgument)
    {
        const long expectedLength = 3924214;
        const string fixedSha256 = "26e02c49a32c8c29f4e0d1ee539b48b64d1ce2c9329c2172f2a4fa4d13de1107";
        var phase = "arguments"; var checks = 0;
        void Check(bool value) { if (!value) throw new InvalidOperationException("component-candidate-consumer-refused"); checks++; }
        static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        static void RequireDirectory(string path)
        {
            ScopedFilePolicy.RejectLinks(path);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("component-candidate-directory-refused");
        }
        static void RequireEmpty(string path)
        {
            RequireDirectory(path);
            using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            if (entries.MoveNext()) throw new IOException("component-candidate-parent-not-empty");
        }
        static void RequireMissing(string path, string parent)
        {
            RequireDirectory(parent);
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            throw new IOException("component-candidate-child-remains");
        }
        FileStream? heldArchive = null;
        Microsoft.Win32.SafeHandles.SafeFileHandle? heldHandle = null;
        PreparedCerebralFeaturePackage? prepared = null;
        string? scratch = null, privateChild = null, oldTemp = null, oldTmp = null, actualSha256 = null;
        var environmentCaptured = false; var tempRestored = false; var tmpRestored = false;
        var scanMatched = false; var preparationReturned = false; var currentReturned = false;
        var childObserved = false; var disposeReturned = false; var childMissing = false; var parentEmpty = false;
        var archivePostMatched = false; var archiveReleased = false;
        Exception? primary = null; string? primaryPhase = null; var cleanup = new List<CandidateFailure>();
        try
        {
            Check(OperatingSystem.IsWindows() && Path.IsPathFullyQualified(archiveArgument) && Path.IsPathFullyQualified(scratchArgument) &&
                expectedSha256.Length == 64 && expectedSha256.All(char.IsAsciiHexDigit) &&
                expectedSha256.Equals(fixedSha256, StringComparison.OrdinalIgnoreCase));
            InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
            var archivePath = Path.GetFullPath(archiveArgument);
            var inbox = ComponentPackageInbox.ValidateDirectory(Path.GetDirectoryName(archivePath)!);
            scratch = ComponentPackageInbox.ValidateDirectory(scratchArgument);
            Check(archivePath.EndsWith(ComponentPackageInbox.FeatureExtension, StringComparison.OrdinalIgnoreCase) &&
                !ScopedFilePolicy.IsWithin(archivePath, scratch) && !inbox.Equals(scratch, ScopedFilePolicy.PathComparison));
            RequireEmpty(scratch);
            using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                var owner = System.IO.FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(scratch),
                    System.Security.AccessControl.AccessControlSections.Owner).GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
                Check(identity.User is not null && owner is not null && owner.Equals(identity.User));
            }
            phase = "archive-input";
            ScopedFilePolicy.RejectLinks(archivePath);
            Check((File.GetAttributes(archivePath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0);
            heldArchive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            heldHandle = heldArchive.SafeFileHandle;
            Check(heldArchive.Length == expectedLength);
            actualSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(heldArchive));
            Check(actualSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)); heldArchive.Position = 0;
            phase = "inbox-scan";
            var rows = ComponentPackageInbox.Scan(inbox);
            var matches = rows.Where(row => row.CanonicalPath.Equals(archivePath, ScopedFilePolicy.PathComparison)).ToArray();
            Check(matches.Length == 1 && matches[0].InspectionError is null && matches[0].Length == expectedLength &&
                matches[0].ExtensionKind == "CerebralFeature" && matches[0].FileName == Path.GetFileName(archivePath));
            scanMatched = true;
            phase = "temporary-parent";
            // Nullable originals stay private. Capture BEFORE either process-only setter.
            oldTemp = Environment.GetEnvironmentVariable("TEMP", EnvironmentVariableTarget.Process);
            oldTmp = Environment.GetEnvironmentVariable("TMP", EnvironmentVariableTarget.Process);
            environmentCaptured = true;
            Environment.SetEnvironmentVariable("TEMP", scratch, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("TMP", scratch, EnvironmentVariableTarget.Process);
            Check(Full(Path.GetTempPath()).Equals(scratch, ScopedFilePolicy.PathComparison)); RequireEmpty(scratch);
            phase = "prepare";
            prepared = PreparedCerebralFeaturePackage.Prepare(archivePath); preparationReturned = true;
            phase = "prepared-identity";
            // The fixed full archive hash binds every manifest byte, including the
            // production-validated name. No replacement caller manifest is authority.
            Check(prepared.Manifest.Id == "pegasus.programming" && prepared.Manifest.Version == "1.7.0" &&
                prepared.Manifest.Name.Length is > 0 and <= 256 &&
                prepared.Manifest.Surfaces.SequenceEqual(new[] { "Plugins/Service" }, StringComparer.Ordinal) &&
                prepared.DesktopManifestPath is null && prepared.DesktopFingerprint is null &&
                prepared.ServiceManifestPath is not null && prepared.ServiceFingerprint is { Length: 64 } &&
                prepared.ServiceFingerprint.All(char.IsAsciiHexDigit) && prepared.ArchiveSha256 == actualSha256);
            var serviceManifest = Path.GetFullPath(prepared.ServiceManifestPath!);
            var roleRoot = Path.GetDirectoryName(serviceManifest)!;
            var child = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(roleRoot)!)!)!;
            var leaf = Path.GetFileName(child); const string prefix = "Cerebral-Feature-";
            Check(Path.GetDirectoryName(child)!.Equals(scratch, ScopedFilePolicy.PathComparison) &&
                ScopedFilePolicy.IsWithin(child, scratch) && leaf.StartsWith(prefix, StringComparison.Ordinal) &&
                leaf.Length == prefix.Length + 32 && Guid.TryParseExact(leaf[prefix.Length..], "N", out var generation) &&
                generation.ToString("N") == leaf[prefix.Length..] &&
                serviceManifest.Equals(Path.Combine(child, "Plugins", "Service", "pegasus.programming", "service-plugin.json"), ScopedFilePolicy.PathComparison));
            privateChild = child; RequireDirectory(privateChild); childObserved = true;
            phase = "require-current";
            prepared.RequireCurrent(); currentReturned = true;
            phase = "cleanup";
        }
        catch (Exception error) { primary = error; primaryPhase = phase; }
        finally
        {
            // Actual owner's Dispose validates against GetTempPath: restore env AFTER it.
            if (prepared is not null)
                try { prepared.Dispose(); disposeReturned = true; } catch (Exception error) { cleanup.Add(new CandidateFailure("prepared-dispose", error)); }
            if (privateChild is not null && scratch is not null)
                try { RequireMissing(privateChild, scratch); childMissing = true; } catch (Exception error) { cleanup.Add(new CandidateFailure("child-absence", error)); }
            if (environmentCaptured && scratch is not null)
                try { RequireEmpty(scratch); parentEmpty = true; } catch (Exception error) { cleanup.Add(new CandidateFailure("parent-empty", error)); }
            if (heldArchive is not null)
            {
                try
                {
                    heldArchive.Position = 0;
                    var post = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(heldArchive));
                    if (heldArchive.Length != expectedLength || post != actualSha256 || !post.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("component-candidate-archive-posthash");
                    archivePostMatched = true;
                }
                catch (Exception error) { cleanup.Add(new CandidateFailure("archive-posthash", error)); }
                try
                {
                    heldArchive.Dispose();
                    if (heldArchive.CanRead || heldHandle is null || !heldHandle.IsClosed) throw new IOException("component-candidate-archive-release");
                    archiveReleased = true;
                }
                catch (Exception error) { cleanup.Add(new CandidateFailure("archive-release", error)); }
            }
            if (environmentCaptured)
            {
                try
                {
                    Environment.SetEnvironmentVariable("TEMP", oldTemp, EnvironmentVariableTarget.Process);
                    if (Environment.GetEnvironmentVariable("TEMP", EnvironmentVariableTarget.Process) != oldTemp) throw new IOException("component-candidate-temp-restore");
                    tempRestored = true;
                }
                catch (Exception error) { cleanup.Add(new CandidateFailure("temp-restore", error)); }
                try
                {
                    Environment.SetEnvironmentVariable("TMP", oldTmp, EnvironmentVariableTarget.Process);
                    if (Environment.GetEnvironmentVariable("TMP", EnvironmentVariableTarget.Process) != oldTmp) throw new IOException("component-candidate-tmp-restore");
                    tmpRestored = true;
                }
                catch (Exception error) { cleanup.Add(new CandidateFailure("tmp-restore", error)); }
            }
        }
        var passed = primary is null && cleanup.Count == 0 && scanMatched && preparationReturned && currentReturned && childObserved &&
            disposeReturned && childMissing && parentEmpty && archivePostMatched && archiveReleased && tempRestored && tmpRestored;
        // Primary FIRST, independent cleanup SECOND. Keep ORIGINAL identities,
        // including a Prepare aggregate when no private owner was ever returned.
        var orderedFailures = new List<CandidateFailure>();
        if (primary is not null) orderedFailures.Add(new CandidateFailure(primaryPhase!, primary));
        orderedFailures.AddRange(cleanup);
        void RetainOutcome() => retainedCandidateOutcome = new CandidateOutcome(
            Array.AsReadOnly(orderedFailures.ToArray()), preparationReturned,
            prepared is not null && !(disposeReturned && childMissing && parentEmpty) ? prepared : null,
            heldArchive is not null && !archiveReleased ? heldArchive : null,
            heldArchive is not null && !archiveReleased ? heldHandle : null);
        if (!passed) RetainOutcome();
        var reportStage = "report-projection";
        try
        {
            const int maximumFailureRows = 16;
            var failures = orderedFailures.Take(maximumFailureRows).Select(failure => new
            {
                stage = failure.Stage, category = CandidateFailureCategory(failure.Original), hResult = failure.Original.HResult
            }).ToArray();
            var report = JsonSerializer.Serialize(new
            {
                schema = "cerebral.component-candidate-consumer/1", status = passed ? "passed" : "nonpass", checks,
                failurePhase = passed ? null : primaryPhase ?? phase,
                failureCode = primary is not null ? "candidate-refused" : cleanup.Count != 0 ? "cleanup-unverified" : passed ? null : "observation-incomplete",
                failureCount = orderedFailures.Count, cleanupFailures = cleanup.Count, failures,
                failuresOmitted = orderedFailures.Count - failures.Length, originalFailuresRetained = !passed,
                scanMatched, preparationReturned, requireCurrentReturned = currentReturned, childObserved,
                preparedDisposeReturned = disposeReturned, childMissing, parentEmpty, archivePostMatched, archiveReleased,
                processEnvironmentRestored = tempRestored && tmpRestored, archiveSha256 = actualSha256,
                serviceAssemblyLoaded = false, providerInitialized = false, applicationConstructed = false,
                installedQualified = false, activationQualified = false, hostCompatibilityQualified = false
            });
            reportStage = "report-output";
            Console.WriteLine(report);
        }
        catch (Exception reportError)
        {
            passed = false; orderedFailures.Add(new CandidateFailure(reportStage, reportError)); RetainOutcome();
            try
            {
                // One bounded neutral fallback, not cleanup or owner-close replay.
                var fallbackRows = orderedFailures.Take(16).Select(failure =>
                    "{\"stage\":\"" + failure.Stage + "\",\"category\":\"" + CandidateFailureCategory(failure.Original) +
                    "\",\"hResult\":" + failure.Original.HResult.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}").ToArray();
                var fallback = "{\"schema\":\"cerebral.component-candidate-consumer/1\",\"status\":\"nonpass\",\"failureCode\":\"reporting-failed\",\"failureCount\":" +
                    orderedFailures.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"failuresOmitted\":" +
                    (orderedFailures.Count - fallbackRows.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    ",\"failures\":[" + string.Join(",", fallbackRows) + "]}";
                if (fallback.Length > 8192) throw new InvalidOperationException("component-candidate-fallback-bound");
                Console.Error.WriteLine(fallback);
            }
            catch (Exception fallbackError)
            {
                orderedFailures.Add(new CandidateFailure("report-fallback", fallbackError)); RetainOutcome();
                // The failed fallback itself remains rooted; the original process
                // returns NONPASS even if neither output channel can accept bytes.
            }
        }
        return passed ? 0 : 1;
    }
    internal static int Run()
    {
        var contractChecks = RunFeatureContractChecks();
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var root = Path.Combine(parent, "Cerebral-Feature-Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = contractChecks;
        void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException("FAIL: " + label);
            checks++;
        }
        Exception? primary = null;
        try
        {
            const string id = "fixture.component";
            var assembly = File.ReadAllBytes(typeof(FeaturePackageTests).Assembly.Location);
            Dictionary<string, byte[]> Files(bool paired = true)
            {
                var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
                {
                    ["feature.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        contract = "pegasus.cerebral.installer-feature", schemaVersion = 1, id,
                        name = "Feature preparation fixture", version = "1.0.0",
                        surfaces = paired ? new[] { "Plugins/Service", "Plugins/Desktop" } : new[] { "Plugins/Desktop" }
                    })),
                    ["Plugins/Desktop/" + id + "/desktop-plugin.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1, contract = NativeDesktopPluginPackage.ContractId, apiVersion = 1,
                        id, name = "Preparation fixture", version = "1.0.0", description = "",
                        assembly = "Fixture.dll", entryType = typeof(FeaturePackageTests).FullName
                    })),
                    ["Plugins/Desktop/" + id + "/Fixture.dll"] = assembly
                };
                if (paired)
                {
                    // This is archive data only. Actual service validation belongs to the
                    // Worker review/Stage tests; no service owner is manufactured here.
                    files["Plugins/Service/" + id + "/service-plugin.json"] = Encoding.UTF8.GetBytes("{\"id\":\"" + id + "\",\"version\":\"1.0.0\"}");
                    files["Plugins/Service/" + id + "/fixture.data"] = [1, 2, 3];
                }
                return files;
            }
            // Legacy serializers must not emit the new property into strict schema-one/two/three JSON.
            using (var legacy = JsonDocument.Parse(JsonSerializer.Serialize(new DesktopPluginManifest
                { SchemaVersion = 2, Dependencies = [] }, CerebralJson.Options)))
                Check(!legacy.RootElement.TryGetProperty("requiredHostFacets", out _) && !legacy.RootElement.TryGetProperty("featureRequirements", out _),
                    "Actual legacy manifest DTO serialization omits absent facet and feature-requirement fields.");
            Check(!JsonSerializer.SerializeToElement(new ServicePluginManifest(), CerebralJson.Options).TryGetProperty("featureRequirements", out _),
                "Legacy service manifest serialization also omits absent feature requirements.");
            var schemaRoot = Path.Combine(root, "schema-four"); Directory.CreateDirectory(schemaRoot);
            var schemaAssembly = Path.Combine(schemaRoot, "Fixture.dll"); File.WriteAllBytes(schemaAssembly, assembly);
            var schemaManifest = Path.Combine(schemaRoot, "desktop-plugin.json");
            var schemaFour = new DesktopPluginManifest { SchemaVersion = 4, Id = id, Name = "Facet fixture",
                Version = "1.0.0", Assembly = "Fixture.dll", EntryType = typeof(FeaturePackageTests).FullName!,
                Dependencies = [], DefaultEnabled = false, ExclusiveGroup = id, ExclusivePriority = 0,
                RequiredHostFacets = ["dependency-availability/1"] };
            File.WriteAllText(schemaManifest, JsonSerializer.Serialize(schemaFour, CerebralJson.Options));
            var legacyRefused = false;
            try { NativeDesktopPluginPackage.Inspect(schemaManifest); } catch (InvalidDataException) { legacyRefused = true; }
            Check(legacyRefused, "The exact legacy Inspect ABI still refuses schema four when Core is new.");
            var facetIdentity = NativeDesktopPluginPackage.InspectWithHostFacetRequirements(schemaManifest);
            Check(NativeDesktopPluginPackage.ComputeFingerprint(schemaManifest) == NativeDesktopPluginPackage.ComputeFingerprint(schemaManifest, CancellationToken.None),
                "Completed cooperative and legacy fingerprint entry points retain identical files-v1 bytes.");
            using (var cancelledHash = new CancellationTokenSource())
            {
                cancelledHash.Cancel(); var cancelled = false;
                try { _ = NativeDesktopPluginPackage.ComputeFingerprint(schemaManifest, cancelledHash.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled, "An already-cancelled fingerprint refuses before work and cannot publish a partial identity.");
            }
            var hashRoot = Path.Combine(root, "hash-compat"); Directory.CreateDirectory(hashRoot);
            // Inert three-byte payload: only the structural fingerprint contract is exercised,
            // not a PE load or code-package admission. Golden computed independently from files-v1.
            File.WriteAllBytes(Path.Combine(hashRoot, "Fixture.dll"), [1, 2, 3]);
            const string hashManifest = "{\"schemaVersion\":1,\"contract\":\"pegasus.cerebral.desktop\",\"apiVersion\":1,\"id\":\"fixture.hash\",\"name\":\"Hash\",\"version\":\"1.0.0\",\"description\":\"\",\"assembly\":\"Fixture.dll\",\"entryType\":\"Fixture.Type\"}";
            File.WriteAllText(Path.Combine(hashRoot, "desktop-plugin.json"), hashManifest, new UTF8Encoding(false));
            Check(NativeDesktopPluginPackage.ComputeFingerprint(Path.Combine(hashRoot, "desktop-plugin.json"), CancellationToken.None) ==
                "8bbd1ac63f3aabb4ef6c7a49ee97f4018e0fa76bcecfd975a49c7208cf222911",
                "Completed cancellation-aware fingerprint preserves the independent files-v1 golden byte contract.");
            Check(facetIdentity.SchemaVersion == 4 && facetIdentity.RequiredHostFacets!.Single() == "dependency-availability/1" &&
                NativeDesktopPluginPackage.ComputeFingerprint(schemaManifest).Length == 64,
                "Opt-in structural inspection and metadata-only fingerprint accept schema four without implying host support.");
            foreach (var legacySchema in new[] { 1, 2, 3 })
            {
                var legacyNode = JsonSerializer.SerializeToNode(schemaFour, CerebralJson.Options)!.AsObject();
                legacyNode["schemaVersion"] = legacySchema; legacyNode.Remove("requiredHostFacets");
                if (legacySchema < 3)
                { legacyNode.Remove("defaultEnabled"); legacyNode.Remove("exclusiveGroup"); legacyNode.Remove("exclusivePriority"); }
                if (legacySchema == 1) legacyNode.Remove("dependencies");
                File.WriteAllText(schemaManifest, legacyNode.ToJsonString());
                var oldIdentity = NativeDesktopPluginPackage.Inspect(schemaManifest);
                using var serializedIdentity = JsonDocument.Parse(JsonSerializer.Serialize(oldIdentity, CerebralJson.Options));
                Check(oldIdentity.SchemaVersion == legacySchema &&
                    !serializedIdentity.RootElement.TryGetProperty("requiredHostFacets", out _) &&
                    NativeDesktopPluginPackage.ComputeFingerprint(schemaManifest).Length == 64,
                    "Actual legacy inspection and identity serialization preserve schema " + legacySchema + " without emitting new fields.");
            }
            schemaFour.RequiredHostFacets = ["unknown-host-facet/1"];
            File.WriteAllText(schemaManifest, JsonSerializer.Serialize(schemaFour, CerebralJson.Options));
            var unknownFacetRefused = false;
            try { NativeDesktopPluginPackage.InspectWithHostFacetRequirements(schemaManifest); }
            catch (InvalidDataException) { unknownFacetRefused = true; }
            Check(unknownFacetRefused, "Unknown native host facets refuse structural admission before constructor execution.");
            var metadata = new System.Reflection.Metadata.Ecma335.MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("FacetMetadata"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("FacetMetadata"), new Version(1, 0, 0, 0), default, default, default, default);
            var sdkReference = metadata.AddAssemblyReference(metadata.GetOrAddString("Cerebral.Desktop.Plugins"),
                new Version(1, 0, 0, 0), default, default, default, default);
            foreach (var typeName in new[] { "IDesktopTextEntrySubmissionLifecyclePlugin", "IDesktopPluginDependencyHostV1", "DesktopMountFeatureAction" })
                metadata.AddTypeReference(sdkReference, metadata.GetOrAddString("Cerebral.Desktop.Plugins"), metadata.GetOrAddString(typeName));
            var executable = new System.Reflection.PortableExecutable.ManagedPEBuilder(
                new System.Reflection.PortableExecutable.PEHeaderBuilder(imageCharacteristics:
                    System.Reflection.PortableExecutable.Characteristics.ExecutableImage | System.Reflection.PortableExecutable.Characteristics.Dll),
                new System.Reflection.Metadata.Ecma335.MetadataRootBuilder(metadata), new System.Reflection.Metadata.BlobBuilder(),
                flags: System.Reflection.PortableExecutable.CorFlags.ILOnly);
            var bytes = new System.Reflection.Metadata.BlobBuilder(); executable.Serialize(bytes);
            var metadataPath = Path.Combine(root, "facet-metadata.dll"); File.WriteAllBytes(metadataPath, bytes.ToArray());
            Check(Cerebral.Packaging.DesktopPluginHostFacetMetadata.ReadRequiredHostFacets(metadataPath).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { "cerebral.desktop.text-entry-submission-lifecycle/1", "dependency-availability/1", "plugin-feature-invocation/1" }),
                "Metadata-only inspection accumulates lifecycle, dependency and feature facets without loading code.");
            schemaFour.RequiredHostFacets = [PluginFeatureContractV1.RequiredHostFacet];
            schemaFour.FeatureRequirements = [InvocationFixturePlugin.FeatureRequirement()];
            File.WriteAllText(schemaManifest, JsonSerializer.Serialize(schemaFour, CerebralJson.Options));
            var featureIdentity = NativeDesktopPluginPackage.InspectWithHostFacetRequirements(schemaManifest);
            Check(featureIdentity.FeatureRequirements?.Single().Key == "planning" &&
                new DesktopPluginCatalog(Path.Combine(root, "feature-catalog")).Inspect(schemaManifest).FeatureRequirements?.Single().ProviderRuntime == "service",
                "Opt-in declaration survives one canonical parser and the standalone catalog projection without provider admission.");
            schemaFour.RequiredHostFacets = ["dependency-availability/1"];
            File.WriteAllText(schemaManifest, JsonSerializer.Serialize(schemaFour, CerebralJson.Options));
            var missingFeatureFacet = false;
            try { _ = NativeDesktopPluginPackage.InspectWithHostFacetRequirements(schemaManifest); }
            catch (InvalidDataException) { missingFeatureFacet = true; }
            Check(missingFeatureFacet, "A declared feature requirement cannot bypass the explicit pre-code host facet.");
            var sequence = 0;
            string Archive(IEnumerable<KeyValuePair<string, byte[]>> files)
            {
                var path = Path.Combine(root, (++sequence).ToString() + ComponentPackageInbox.FeatureExtension);
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var zip = new ZipArchive(output, ZipArchiveMode.Create);
                foreach (var file in files)
                {
                    using var entry = zip.CreateEntry(file.Key).Open();
                    entry.Write(file.Value);
                }
                return path;
            }
            void Refuse(IEnumerable<KeyValuePair<string, byte[]>> files, string label)
            {
                var refused = false;
                try { using var ignored = PreparedCerebralFeaturePackage.Prepare(Archive(files)); }
                catch (InvalidDataException) { refused = true; }
                Check(refused, label);
            }
            void ChangeManifest(Dictionary<string, byte[]> files, Action<JsonObject> change)
            {
                var json = JsonNode.Parse(files["feature.json"])!.AsObject();
                change(json);
                files["feature.json"] = Encoding.UTF8.GetBytes(json.ToJsonString());
            }

            using (var prepared = PreparedCerebralFeaturePackage.Prepare(Archive(Files())))
            {
                prepared.RequireCurrent();
                Check(prepared.Manifest.Id == id && prepared.Manifest.Version == "1.0.0" &&
                    prepared.Manifest.Surfaces.Count == 2 && prepared.ServiceManifestPath is not null &&
                    prepared.DesktopManifestPath is not null && prepared.ServiceFingerprint?.Length == 64 &&
                    prepared.DesktopFingerprint?.Length == 64 && prepared.ArchiveSha256.Length == 64,
                    "Paired v1 archive retains both exact role paths and independently framed fingerprints.");
                var writeRefused = false;
                try { using var write = File.OpenWrite(prepared.ServiceManifestPath!); }
                catch (IOException) { writeRefused = true; }
                Check(writeRefused, "Prepared role bytes remain held read-only during review.");
                var roleDirectory = Path.GetDirectoryName(prepared.ServiceManifestPath!)!;
                var extractionRoot = Directory.GetParent(roleDirectory)!.Parent!.Parent!.FullName;
                foreach (var directory in new[] { extractionRoot, roleDirectory })
                {
                    var moved = directory + "-rename-control";
                    var renameRefused = false;
                    try { Directory.Move(directory, moved); }
                    catch (IOException) { renameRefused = true; }
                    finally
                    {
                        if (Directory.Exists(moved) && !Directory.Exists(directory))
                            Directory.Move(moved, directory);
                    }
                    Check(renameRefused, "Actual prepared root and role namespaces cannot be renamed while held.");
                }
                var extra = Path.Combine(roleDirectory, "unadmitted-extra.data");
                File.WriteAllText(extra, "controlled extra");
                var extraRefused = false;
                try { prepared.RequireCurrent(); } catch (InvalidDataException) { extraRefused = true; }
                finally { File.Delete(extra); }
                Check(extraRefused, "Actual prepared inventory refuses an extra role file.");
                var extraDirectory = Path.Combine(roleDirectory, "unadmitted-directory");
                Directory.CreateDirectory(extraDirectory);
                var directoryRefused = false;
                try { prepared.RequireCurrent(); } catch (InvalidDataException) { directoryRefused = true; }
                finally { Directory.Delete(extraDirectory); }
                Check(directoryRefused, "Actual prepared inventory refuses an extra empty directory.");
                prepared.RequireCurrent();
            }
            var desktopOnly = PreparedCerebralFeaturePackage.Prepare(Archive(Files(paired: false)));
            var extractedDesktop = desktopOnly.DesktopManifestPath!;
            Check(desktopOnly.ServiceManifestPath is null && desktopOnly.DesktopFingerprint is not null,
                "A Desktop-only Feature has no invented service part.");
            desktopOnly.Dispose();
            var disposedRefused = false;
            try { desktopOnly.RequireCurrent(); } catch (ObjectDisposedException) { disposedRefused = true; }
            Check(disposedRefused && !File.Exists(extractedDesktop), "Settled disposal closes custody and removes only its extracted source.");
            desktopOnly.Dispose();

            var duplicate = Files().ToList();
            duplicate.Add(new("feature.json", duplicate.Single(file => file.Key == "feature.json").Value));
            Refuse(duplicate, "Duplicate archive entry is refused.");
            var unknown = Files(); ChangeManifest(unknown, json => json["unknown"] = true);
            Refuse(unknown, "Unknown Feature manifest member is refused.");
            var duplicateMember = Files();
            duplicateMember["feature.json"] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(duplicateMember["feature.json"])
                .Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":1", StringComparison.Ordinal));
            Refuse(duplicateMember, "Duplicate manifest members are refused.");
            var wrongContract = Files(); ChangeManifest(wrongContract, json => json["contract"] = "foreign.feature");
            Refuse(wrongContract, "Foreign Feature contract is refused.");
            var invalidVersion = Files(); ChangeManifest(invalidVersion, json => json["version"] = "not-a-version");
            Refuse(invalidVersion, "Invalid carrier version data is refused independently of plugin role versions.");
            var noncanonicalVersion = Files(); ChangeManifest(noncanonicalVersion, json => json["version"] = "01.0.0");
            Refuse(noncanonicalVersion, "Noncanonical carrier version data is refused.");
            var wrongSchemaKind = Files(); ChangeManifest(wrongSchemaKind, json => json["schemaVersion"] = "1");
            Refuse(wrongSchemaKind, "Schema strings cannot substitute for integer schema identity.");
            var duplicateRole = Files(); ChangeManifest(duplicateRole, json => json["surfaces"] = new JsonArray("Plugins/Desktop", "Plugins/Desktop"));
            Refuse(duplicateRole, "Role duplication is refused.");
            var undeclared = Files(); undeclared["Plugins/Service/foreign.component/extra.data"] = [0];
            Refuse(undeclared, "Undeclared role/component roots are refused.");
            var missing = Files(); missing.Remove("Plugins/Service/" + id + "/service-plugin.json");
            Refuse(missing, "Each declared role requires its exact inner manifest.");
            var wrongIdentity = Files();
            var native = JsonNode.Parse(wrongIdentity["Plugins/Desktop/" + id + "/desktop-plugin.json"])!.AsObject();
            native["id"] = "fixture.other";
            wrongIdentity["Plugins/Desktop/" + id + "/desktop-plugin.json"] = Encoding.UTF8.GetBytes(native.ToJsonString());
            Refuse(wrongIdentity, "Desktop identity cannot differ from the Feature container.");
            var independentVersions = Files();
            ChangeManifest(independentVersions, json => json["version"] = "3.0.0");
            var desktopKey = "Plugins/Desktop/" + id + "/desktop-plugin.json";
            var desktopJson = JsonNode.Parse(independentVersions[desktopKey])!.AsObject();
            desktopJson["version"] = "2.0.0";
            independentVersions[desktopKey] = Encoding.UTF8.GetBytes(desktopJson.ToJsonString());
            using (var independent = PreparedCerebralFeaturePackage.Prepare(Archive(independentVersions)))
            {
                using var serviceJson = JsonDocument.Parse(File.ReadAllBytes(independent.ServiceManifestPath!));
                Check(independent.Manifest.Version == "3.0.0" &&
                    NativeDesktopPluginPackage.Inspect(independent.DesktopManifestPath!).Version == "2.0.0" &&
                    serviceJson.RootElement.GetProperty("version").GetString() == "1.0.0",
                    "Carrier, service and Desktop retain their independent v1 versions without retagging.");
            }
            var wrongRole = Files();
            var wrongRoleJson = JsonNode.Parse(wrongRole[desktopKey])!.AsObject();
            wrongRoleJson["id"] = "fixture.foreign";
            wrongRole[desktopKey] = Encoding.UTF8.GetBytes(wrongRoleJson.ToJsonString());
            Refuse(wrongRole, "A different Desktop role identity cannot substitute under the declared component root.");
            foreach (var name in new[] { "plugin-resources.json", "portable-settings.default.json", "portable-settings.json" })
            {
                var resources = Files(); resources["Plugins/Desktop/" + id + "/" + name] = "{}"u8.ToArray();
                Refuse(resources, "Unreviewed Feature resource/preset declaration is refused before any Worker effect.");
            }
            foreach (var name in new[] { "../outside", "Plugins/Desktop/" + id + "/../alias", "Plugins/Desktop/" + id + "/Fixture.dll:stream" })
            {
                var unsafeFiles = Files(); unsafeFiles[name] = [0];
                Refuse(unsafeFiles, "Unsafe archive path is refused.");
            }
            using var left = new MemoryStream([1, 2, 3], writable: true);
            using var right = new MemoryStream([4, 5], writable: true);
            KeyValuePair<string, Stream>[] streams = [new("b.data", right), new("a.data", left)];
            var before = ServiceComponentPackageFingerprint.Compute(streams);
            Check(before == ServiceComponentPackageFingerprint.Compute(streams.Reverse().ToArray()),
                "One framed service fingerprint is invariant to supplied cohort order.");
            left.Position = 0; left.WriteByte(9);
            Check(before != ServiceComponentPackageFingerprint.Compute(streams),
                "Mutation of the same actual retained service stream changes the fingerprint.");
            var duplicatePathRefused = false;
            try { ServiceComponentPackageFingerprint.Compute([new("a", left), new("a", right)]); }
            catch (InvalidDataException) { duplicatePathRefused = true; }
            Check(duplicatePathRefused, "Duplicate framed service names are refused.");

            byte[] ZipBytes()
            {
                using var memory = new MemoryStream();
                using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
                using (var file = zip.CreateEntry("item.txt").Open()) file.WriteByte(1);
                return memory.ToArray();
            }
            var extractedRoot = Path.Combine(root, "extraction-join");
            Directory.CreateDirectory(extractedRoot);
            IReadOnlyList<BoundedContentZipArchive.ExtractedEntry> expected;
            using (var zipSource = new MemoryStream(ZipBytes()))
            using (var zip = BoundedContentZipArchive.OpenRead(zipSource, leaveOpen: false))
                expected = zip.ExtractToNewDirectoryWithHashes(extractedRoot);
            var extracted = Path.Combine(extractedRoot, "item.txt");
            using (var input = File.OpenRead(extracted))
                PreparedCerebralFeaturePackage.RequireExtractedEntry(expected.Single(), input);
            PreparedCerebralFeaturePackage.RequireExactInventory(extractedRoot, expected);
            Check(expected.Count == 1 && expected[0].Length == 1,
                "Expected extraction identities come from the actual admitted ZIP copy and accept the same file cohort.");
            File.WriteAllBytes(extracted, [2]); // Same length, after extraction but before retained admission.
            var replacementRefused = false;
            try
            {
                using var changed = File.OpenRead(extracted);
                PreparedCerebralFeaturePackage.RequireExtractedEntry(expected.Single(), changed);
            }
            catch (InvalidDataException) { replacementRefused = true; }
            Check(replacementRefused, "Post-extraction same-length replacement cannot acquire the original archive identity.");
            File.Delete(extracted);
            var missingRefused = false;
            try { PreparedCerebralFeaturePackage.RequireExactInventory(extractedRoot, expected); }
            catch (InvalidDataException) { missingRefused = true; }
            Check(missingRefused, "Complete extraction inventory refuses a missing expected file.");
            var retained = new MemoryStream(ZipBytes());
            using (var admitted = BoundedContentZipArchive.OpenRead(retained, leaveOpen: true))
                Check(admitted.Files.Count == 1, "Retained-stream overload uses actual bounded archive admission.");
            Check(retained.CanRead, "leaveOpen preserves caller source custody on success.");
            retained.Dispose();
            var owned = new MemoryStream(ZipBytes());
            BoundedContentZipArchive.OpenRead(owned, leaveOpen: false).Dispose();
            Check(!owned.CanRead, "Owned stream is disposed with its admitted archive.");
            foreach (var leaveOpen in new[] { false, true })
            {
                var invalid = new MemoryStream([1, 2, 3]);
                var refused = false;
                try { using var ignored = BoundedContentZipArchive.OpenRead(invalid, leaveOpen); }
                catch (InvalidDataException) { refused = true; }
                Check(refused && invalid.CanRead == leaveOpen, "Malformed archive preserves the requested failure custody.");
                invalid.Dispose();
            }
            return checks;
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try
            {
                if (!string.Equals(Path.GetDirectoryName(root), parent, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Refusing Feature fixture cleanup outside its exact temporary parent.");
                ScopedFilePolicy.RejectLinks(root);
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Feature fixture and cleanup both failed.", primary, cleanup); }
        }
    }

    // Pure SDK wire checks only: no feature host, owner gesture, provider or pipeline is exercised.
    private static int RunFeatureContractChecks()
    {
        var checks = 0;
        void Check(bool value, string label)
        { if (!value) throw new InvalidOperationException("FAIL: feature wire " + label); checks++; }
        void Refuses(Action action, string label)
        {
            var refused = false;
            try { action(); } catch (InvalidDataException) { refused = true; }
            Check(refused, label);
        }
        JsonElement Element(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
        JsonElement Wire<T>(T value) where T : class => PluginFeatureContractV1.Serialize(value);
        var inputHash = new string('a', 64); var outputHash = new string('b', 64);
        var operation = new PluginFeatureOperationV1("plan.read", "fixture.plan", 1, inputHash, outputHash);
        var requirement = new PluginFeatureRequirementV1("planning", "service", "fixture.planning",
            "1.2.3", null, null, true, operation);
        var chat = new PluginFeatureChatBindingV1("view-1", "chat-1");
        foreach (var id in new[] { "1fixture", "fixture_name", "a", "a_" })
        {
            PluginFeatureContractV1.Validate(requirement with { ProviderRuntime = "desktop", ProviderId = id });
            Check(true, "Native feature provider uses the actual leading-digit/underscore package grammar.");
        }
        foreach (var id in new[] { "UPPER_case", "1Provider", "Cerebral.Host", "con", new string('s', 65), new string('s', 100) })
        {
            PluginFeatureContractV1.Validate(requirement with { ProviderId = id });
            Check(true, "Service feature provider retains its independently wider ordinal package grammar.");
        }
        foreach (var id in new[] { new string('s', 101), "..", ".", "bad/id", "é", "cerebral.host", "valid\n" })
            Refuses(() => PluginFeatureContractV1.Validate(requirement with { ProviderId = id }), "Invalid/reserved service feature provider is refused.");
        foreach (var id in new[] { "UPPER", "con", "con.part", "com1", "lpt9.x", "native.", "valid\n", new string('a', 65) })
            Refuses(() => PluginFeatureContractV1.Validate(requirement with { ProviderRuntime = "desktop", ProviderId = id }),
                "Native-only grammar and reserved device stems remain strict without end-anchor loopholes.");
        PluginFeatureContractV1.Validate(requirement with { ProviderRuntime = "host", ProviderId = "cerebral.host" });
        Check(true, "Only the actual registered built-in host identity is valid for host runtime spelling; this does not assert presence.");
        Refuses(() => PluginFeatureContractV1.Validate(requirement with { ProviderRuntime = "host", ProviderId = "some.host" }), "An invented host provider identity is refused.");
        var args = Element("{\"n\":1,\"text\":\"plain\"}");
        var proposal = PluginFeatureContractV1.CreateProposal("intent-1", chat, requirement, args);
        var desktopOperation = new DesktopPluginFeatureOperationV1(operation.Id, operation.ContractId,
            operation.Version, inputHash, outputHash);
        var desktopRequirement = new DesktopPluginFeatureRequirementV1(requirement.Key, requirement.ProviderRuntime,
            requirement.ProviderId, requirement.ExactVersion, null, null, true, desktopOperation);
        var desktopChat = new DesktopPluginFeatureChatBindingV1(chat.Generation, chat.ConversationId);
        var desktopProposal = new DesktopPluginFeatureProposalV1(1, proposal.IntentKey, proposal.ProposalSha256,
            desktopChat, desktopRequirement, args);
        var canonical = Wire(proposal); var native = DesktopPluginFeatureContractV1.Serialize(desktopProposal);
        var origin = new LocalWorkerNativeFeatureOriginV1("fixture.native", "1.0.0", new string('a', 32), inputHash,
            new string('b', 32), chat.ConversationId, chat.Generation)
            { CommitmentIntentKey = proposal.IntentKey, CommitmentProposalSha256 = proposal.ProposalSha256 };
        var featureFrame = new LocalWorkerFeatureRequestV1("propose", 1, origin, canonical);
        LocalWorkerProtocol.ValidateRequest(new LocalWorkerRequest("feature") { Feature = featureFrame });
        Check(true, "Typed feature wire shape is bounded and separate from generic commands; this is not caller authentication proof.");
        var rejectedFrame = false;
        try { LocalWorkerProtocol.ValidateRequest(new LocalWorkerRequest("events") { Feature = featureFrame }); }
        catch (ArgumentException) { rejectedFrame = true; }
        Check(rejectedFrame, "An event frame cannot smuggle feature execution data.");
        Refuses(() => LocalWorkerProtocol.ValidateFeatureRequest(featureFrame with { Origin = origin with { CommitmentProposalSha256 = null } }),
            "A new proposal frame requires the exact host-attested commitment pair, not an approved flag.");
        var retainedLookup = Wire(new PluginFeatureIntentLookupV1(1, proposal.IntentKey, proposal.ProposalSha256, chat));
        LocalWorkerProtocol.ValidateFeatureRequest(new("inspect", 2, origin with { ChatGeneration = "reopened-view" }, retainedLookup));
        Check(true, "Stored lookup keeps original intent digest across a reopened view while remaining bound to the actual same chat.");
        Refuses(() => LocalWorkerProtocol.ValidateFeatureRequest(featureFrame with { Origin = origin with { ChatGeneration = "different-view" } }),
            "New execution cannot borrow a stale displayed generation.");
        var oldCommand = new CommandRequest("fixture.read", Element("{}"));
        var oldFrame = new LocalWorkerRequest("command", oldCommand);
        oldFrame.Deconstruct(out var frameKind, out var frameCommand);
        Check(frameKind == "command" && ReferenceEquals(frameCommand, oldCommand) &&
            JsonSerializer.Serialize(oldFrame, CerebralJson.Options) == JsonSerializer.Serialize(new { kind = "command", command = oldCommand }, CerebralJson.Options),
            "The old local request constructor/Deconstruct and null-omitted wire bytes are preserved.");
        Check(!Wire(origin).TryGetProperty("ownerChatSelection", out _),
            "Legacy native origin bytes omit absent private selection metadata.");
        var ownerSelection = new LocalWorkerOwnerChatSelectionV1("displayed-profile", 3, null, 7);
        var selectedOrigin = origin with { OwnerChatSelection = ownerSelection };
        var selectedFrame = new LocalWorkerRequest("feature") { Feature = featureFrame with { Origin = selectedOrigin } };
        Check(Wire(ownerSelection).GetProperty("projectId").ValueKind == JsonValueKind.Null,
            "Private selection explicitly serializes no-project rather than omitting its required nullable field.");
        using (var selectedMemory = new MemoryStream())
        {
            LocalWorkerProtocol.WriteAsync(selectedMemory, selectedFrame).GetAwaiter().GetResult(); selectedMemory.Position = 0;
            Check(LocalWorkerProtocol.ReadAsync<LocalWorkerRequest>(selectedMemory).GetAwaiter().GetResult().Feature!.Origin!.OwnerChatSelection == ownerSelection,
                "Pure strict local framing round-trips the four private selection expectations; this is not owner or pipe proof.");
        }
        foreach (var invalid in new[] { ownerSelection with { ProfileRevision = 0 }, ownerSelection with { SelectionVersion = -1 },
            ownerSelection with { ProfileId = "" }, ownerSelection with { ProjectId = "bad\nproject" } })
            Refuses(() => LocalWorkerProtocol.ValidateFeatureRequest(featureFrame with { Origin = origin with { OwnerChatSelection = invalid } }),
                "Malformed private selection metadata refuses at the typed transport boundary.");
        LocalWorkerProtocol.ValidateFeatureRequest(featureFrame with { Origin = selectedOrigin with {
            OwnerChatSelection = ownerSelection with { ProfileRevision = int.MaxValue, SelectionVersion = int.MaxValue } } });
        Check(true, "Selection versions retain the actual signed Int32 field bounds.");
        foreach (var malformed in new[] { "missing-project", "quoted-revision", "revision-overflow", "selection-overflow" })
        {
            var node = JsonSerializer.SerializeToNode(selectedFrame, CerebralJson.Options)!.AsObject();
            var selectionNode = node["feature"]!["origin"]!["ownerChatSelection"]!.AsObject();
            if (malformed == "missing-project") selectionNode.Remove("projectId");
            else if (malformed == "quoted-revision") selectionNode["profileRevision"] = "3";
            else selectionNode[malformed == "revision-overflow" ? "profileRevision" : "selectionVersion"] = 2147483648L;
            Refuses(() =>
            {
                using var memory = new MemoryStream();
                LocalWorkerProtocol.WriteAsync(memory, JsonSerializer.SerializeToElement(node)).GetAwaiter().GetResult(); memory.Position = 0;
                _ = LocalWorkerProtocol.ReadAsync<LocalWorkerRequest>(memory).GetAwaiter().GetResult();
            }, "Strict raw selection frames reject omission, coercion and integer overflow.");
        }
        const string golden = "b07958194620c48a832096ddb622710ba2fda4350111861f8675af2592df20f8";
        Check(proposal.ProposalSha256 == golden && DesktopPluginFeatureContractV1.ComputeProposalSha256(desktopProposal) == golden,
            "both SDKs match the fixed independently computed version-one proposal digest.");
        Check(canonical.GetRawText() == native.GetRawText(), "canonical and standalone native proposal bytes match.");
        Check(PluginFeatureContractV1.ReadProposal(native).ProposalSha256 == golden, "native projection passes canonical strict read.");
        Check(PluginFeatureContractV1.ComputeProposalSha256(proposal with { ProposalSha256 = inputHash }) == golden,
            "digest excludes itself and contains no backend admission fields.");
        Check(PluginFeatureContractV1.ComputeProposalSha256(proposal with { IntentKey = "other" }) != golden,
            "caller-stable intent belongs to the proposal preimage.");
        var numbers = Element("{\"b\":1.00e1,\"a\":-0.0,\"c\":1e-30}");
        const string expectedNumbers = "{\"a\":0,\"b\":1e1,\"c\":1e-30}";
        Check(Encoding.UTF8.GetString(PluginFeatureContractV1.CanonicalBytes(numbers)) == expectedNumbers &&
            Encoding.UTF8.GetString(DesktopPluginFeatureContractV1.CanonicalBytes(numbers)) == expectedNumbers,
            "numeric encoding is exact and mirrored without decimal underflow or binary rounding.");
        var lookup = new PluginFeatureIntentLookupV1(1, proposal.IntentKey, golden, chat);
        var nativeLookup = new DesktopPluginFeatureIntentLookupV1(1, proposal.IntentKey, golden, desktopChat);
        Check(Wire(lookup).GetRawText() == DesktopPluginFeatureContractV1.Serialize(nativeLookup).GetRawText() &&
            PluginFeatureContractV1.ReadIntentLookup(Wire(lookup)).KnownRequestId is null,
            "lost-first-response lookup needs neither backend run nor host request/effect IDs.");
        Check(!Wire(lookup).TryGetProperty("knownRequestId", out _), "null optional lookup guards are omitted.");
        Refuses(() => PluginFeatureContractV1.ReadIntentLookup(Element(Wire(lookup).GetRawText().Insert(1, "\"knownRequestId\":null,"))),
            "omitted-null rule is enforced on raw optional lookup guards.");
        var admission = new PluginFeatureAdmissionV1("host-rid-1", "backend-run-1", "effect-1", inputHash,
            "service", "fixture.planning", "1.2.3", "generation-1", operation);
        var receipt = new PluginFeatureReceiptV1(1, proposal.IntentKey, golden, "succeeded", "confirmed", "Stored original result.",
            admission, new(Element("null"), outputHash, true, true, false));
        var nativeReceipt = new DesktopPluginFeatureReceiptV1(1, proposal.IntentKey, golden, receipt.Status, receipt.Code, receipt.Summary,
            new(admission.RequestId, admission.RunId, admission.EffectId, admission.AdmissionSha256, admission.ProviderRuntime,
                admission.ProviderId, admission.ProviderVersion, admission.ProviderGeneration, desktopOperation),
            new(Element("null"), outputHash, true, true, false));
        Check(Wire(receipt).GetRawText() == DesktopPluginFeatureContractV1.Serialize(nativeReceipt).GetRawText(),
            "receipt projection preserves original backend lineage and separate admission digest.");
        var readReceipt = PluginFeatureContractV1.ReadReceipt(Wire(receipt));
        Check(readReceipt.Output is not null && readReceipt.Output.Data.ValueKind == JsonValueKind.Null &&
            readReceipt.Admission!.AdmissionSha256 != readReceipt.ProposalSha256,
            "successful JSON null has a typed wrapper and host admission digest is independent.");
        Check(!Wire(receipt).TryGetProperty("originalOutcome", out _) &&
            !DesktopPluginFeatureContractV1.Serialize(nativeReceipt).TryGetProperty("originalOutcome", out _),
            "optional original outcome is absent from both legacy-null receipt projections.");
        var usable = receipt with { OriginalOutcome = "succeeded" };
        Check(PluginFeatureContractV1.ReadReceipt(Wire(usable)).Output!.Data.ValueKind == JsonValueKind.Null,
            "explicit original success preserves a usable JSON-null output wrapper.");
        var unusable = usable with { Status = "result-unusable", Code = "typed-data-unusable", Output = null };
        var nativeUnusable = nativeReceipt with { Status = unusable.Status, Code = unusable.Code,
            OriginalOutcome = "succeeded", Output = null };
        var readUnusable = PluginFeatureContractV1.ReadReceipt(Wire(unusable));
        Check(readUnusable.OriginalOutcome == "succeeded" && readUnusable.Admission!.RequestId == admission.RequestId &&
            readUnusable.Output is null && Wire(unusable).GetRawText() == DesktopPluginFeatureContractV1.Serialize(nativeUnusable).GetRawText(),
            "unusable typed data preserves original confirmed success and lineage machine-readably across SDKs, never retry authority.");
        Refuses(() => PluginFeatureContractV1.Validate(unusable with { OriginalOutcome = null }), "unusable result cannot guess an absent original outcome.");
        Refuses(() => PluginFeatureContractV1.Validate(unusable with { Admission = null }), "unusable result requires original admission.");
        Refuses(() => PluginFeatureContractV1.Validate(unusable with { OriginalOutcome = "failed" }), "unusable result exclusively preserves original success; failures retain failed status.");
        Refuses(() => PluginFeatureContractV1.Validate(unusable with { Output = receipt.Output }), "unusable result cannot carry typed output.");
        Refuses(() => PluginFeatureContractV1.Validate(usable with { Status = "failed", Output = null }), "contradictory failed status and original success are refused.");
        Refuses(() => PluginFeatureContractV1.Validate(usable with { Admission = null }), "any supplied original outcome requires original admission.");
        Refuses(() => PluginFeatureContractV1.Validate(usable with { Status = "dispatched", Output = null }), "nonterminal dispatch cannot assert terminal original success.");
        Refuses(() => PluginFeatureContractV1.Validate(usable with { Status = "busy", Output = null }), "busy cannot assert an admitted terminal original outcome.");
        Refuses(() => PluginFeatureContractV1.Validate(usable with { Status = "unadmitted", Output = null }), "unadmitted cannot assert an original terminal outcome.");
        var cancelUnknown = receipt with { Status = "cancellation-requested", OriginalOutcome = "unknown", Output = null };
        Check(PluginFeatureContractV1.ReadReceipt(Wire(cancelUnknown)).OriginalOutcome == "unknown",
            "cancellation acknowledgment may preserve original unresolved outcome, not a stopped or cleanup claim.");
        Check(PluginFeatureContractV1.ReadReceipt(Wire(usable with { Status = "receipt-unavailable", Output = null })).OriginalOutcome == "succeeded",
            "unavailable result data does not erase original confirmed execution success.");
        Refuses(() => PluginFeatureContractV1.Validate(cancelUnknown with { Admission = null }),
            "a control acknowledgment carrying original outcome still requires the same original admission.");
        Refuses(() => PluginFeatureContractV1.Validate(usable with { Status = "queued-for-dispatch", Output = null }),
            "queued state cannot fabricate original success.");
        Refuses(() => PluginFeatureContractV1.ReadReceipt(Element(Wire(receipt).GetRawText().Insert(1, "\"originalOutcome\":null,"))),
            "raw null original outcome follows the same omission rule as the optional receipt fields.");
        foreach (var pair in new[] { ("failed", "failed"), ("cancelled", "cancelled"), ("unknown", "unknown"), ("rejected", "rejected-before-dispatch") })
            Check(PluginFeatureContractV1.ReadReceipt(Wire(receipt with { Status = pair.Item1, OriginalOutcome = pair.Item2, Output = null })).OriginalOutcome == pair.Item2,
                "supplied terminal outcome agrees with status; rejection is confirmed no-dispatch.");
        foreach (var status in new[] { "unknown", "failed", "busy", "unadmitted", "unconfirmed", "not-observed", "cancellation-requested", "result-unusable" })
        {
            var hasAdmission = status is "unknown" or "failed" or "cancellation-requested" or "result-unusable";
            var observation = receipt with { Status = status, Admission = hasAdmission ? admission : null, Output = null,
                OriginalOutcome = status == "result-unusable" ? "succeeded" : null };
            Check(PluginFeatureContractV1.ReadReceipt(Wire(observation)).Output is null,
                status + " carries no typed success; cancellation-requested is not stopped.");
        }
        Refuses(() => PluginFeatureContractV1.Validate(receipt with { Status = "unknown" }), "unknown cannot carry typed output.");
        Refuses(() => PluginFeatureContractV1.Validate(receipt with { Status = "failed" }), "failed cannot carry typed output.");
        Refuses(() => PluginFeatureContractV1.Validate(receipt with { Output = receipt.Output! with { Truncated = true } }),
            "truncated output cannot masquerade as complete success.");
        Refuses(() => PluginFeatureContractV1.Validate(receipt with { Output = receipt.Output! with { Validated = false } }),
            "unvalidated output cannot masquerade as typed success.");
        Refuses(() => PluginFeatureContractV1.Validate(receipt with { Output = null }), "missing output is not success.");
        Refuses(() => PluginFeatureContractV1.Validate(receipt with { Status = "busy", Output = null }),
            "busy is not admitted or queued.");
        var raw = canonical.GetRawText();
        Refuses(() => PluginFeatureContractV1.ReadProposal(Element(raw.Replace("\"schemaVersion\":1", "\"schemaVersion\":\"1\"", StringComparison.Ordinal))),
            "quoted schema version is not an integer wire field.");
        Refuses(() => PluginFeatureContractV1.ReadProposal(Element(raw.Replace("\"version\":1", "\"version\":\"1\"", StringComparison.Ordinal))),
            "quoted operation version cannot normalize into an otherwise valid proposal digest.");
        Refuses(() => PluginFeatureContractV1.ReadReceipt(Element(Wire(receipt).GetRawText().Replace("\"schemaVersion\":1", "\"schemaVersion\":\"1\"", StringComparison.Ordinal))),
            "receipt parser uses the same strict numeric field policy.");
        Refuses(() => PluginFeatureContractV1.ReadProposal(Element(raw.Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"SchemaVersion\":1", StringComparison.Ordinal))),
            "duplicate field aliases are refused before deserialization/hash.");
        Refuses(() => PluginFeatureContractV1.ReadProposal(Element(raw.Insert(1, "\"approved\":true,"))),
            "unmapped approved flag is not owner commitment.");
        Refuses(() => PluginFeatureContractV1.ReadProposal(Element(raw.Insert(1, "\"profileId\":\"owner\","))),
            "caller-selected authority fields are refused.");
        Refuses(() => PluginFeatureContractV1.Validate(proposal with { ProposalSha256 = inputHash }), "altered digest is refused.");
        Refuses(() => PluginFeatureContractV1.Validate(requirement with { ProviderRuntime = "mcp" }), "runtime is a closed kind, not transport routing.");
        Refuses(() => PluginFeatureContractV1.Validate(requirement with { MinimumVersion = "1.0.0" }), "exact and range cannot be combined.");
        Refuses(() => PluginFeatureContractV1.Validate(requirement with { ExactVersion = null, MinimumVersion = "2.0.0", MaximumVersionExclusive = "1.0.0" }),
            "empty or reversed package precedence range is refused.");
        Refuses(() => PluginFeatureContractV1.Validate(requirement with { ExactVersion = "1.0.0-01" }), "noncanonical numeric prerelease is refused.");
        Refuses(() => PluginFeatureContractV1.Validate(operation with { OutputSchemaSha256 = "not-a-schema-hash" }), "exact output schema identity is required.");
        Refuses(() => PluginFeatureContractV1.CreateProposal("large", chat, requirement,
            JsonSerializer.SerializeToElement(new { value = new string('x', PluginFeatureContractV1.MaximumArgumentsBytes) })),
            "canonical argument byte bound includes wrappers.");
        Refuses(() => PluginFeatureContractV1.CanonicalBytes(Element("{\"a\":1,\"A\":2}")), "argument duplicate aliases are refused.");
        Refuses(() => DesktopPluginFeatureContractV1.CanonicalBytes(Element("{\"a\":1,\"A\":2}")), "native encoder has the same duplicate refusal.");
        Refuses(() => PluginFeatureContractV1.CanonicalBytes(Element(new string('[', 18) + "0" + new string(']', 18))), "canonical depth is bounded.");
        var schema = Element("{\"type\":\"object\"}");
        var schemaHash = PluginFeatureContractV1.ComputeSchemaSha256(schema);
        Check(schemaHash == DesktopPluginFeatureContractV1.ComputeSchemaSha256(schema), "schema identity encoding is the same across standalone SDKs.");
        var metadata = new PluginFeatureToolMetadataV1(operation with { InputSchemaSha256 = schemaHash, OutputSchemaSha256 = schemaHash }, schema);
        Check(metadata.Freeze(schema).OutputSchema.GetRawText() == schema.GetRawText(), "tool metadata validates and copies its actual schema.");
        Refuses(() => (metadata with { Operation = operation }).Freeze(schema), "metadata cannot substitute client schema identities.");
        var descriptor = new ToolDescriptor("fixture.tool", "Description", schema, "fixture.capability");
        descriptor.Deconstruct(out var name, out var description, out var input, out var capability);
        Check(name == descriptor.Name && description == descriptor.Description && input.GetRawText() == schema.GetRawText() &&
            capability == descriptor.Capability && typeof(ToolDescriptor).GetConstructor([typeof(string), typeof(string), typeof(JsonElement), typeof(string)]) is not null,
            "original four-argument constructor and Deconstruct remain callable.");
        var legacy = JsonSerializer.SerializeToUtf8Bytes(new
        {
            descriptor.Name, descriptor.Description, descriptor.InputSchema, descriptor.Capability,
            descriptor.ModelVisible, descriptor.SingleUsePerAssignment, descriptor.PrerequisiteTools, descriptor.ActivationTools
        }, CerebralJson.Options);
        Check(JsonSerializer.SerializeToUtf8Bytes(descriptor, CerebralJson.Options).SequenceEqual(legacy),
            "null metadata preserves actual legacy descriptor serialization/fingerprint bytes.");
        Check(JsonSerializer.SerializeToElement(descriptor with { Feature = metadata }, CerebralJson.Options).TryGetProperty("feature", out _),
            "metadata appears only for an explicit feature declaration.");
        Check(PluginFeatureContractV1.ProposalSchema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False &&
            PluginFeatureContractV1.IntentLookupSchema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False &&
            PluginFeatureContractV1.ReceiptSchema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False,
            "published structural schemas are closed; strict readers enforce cross-field invariants.");
        var schemaKeywords = new HashSet<string>(StringComparer.Ordinal)
        { "type", "properties", "required", "additionalProperties", "enum", "minimum", "maximum", "minLength", "maxLength", "items", "minItems", "maxItems", "title", "description", "default", "oneOf" };
        bool UsesExistingSchemaKeywords(JsonElement value)
        {
            foreach (var field in value.EnumerateObject())
            {
                if (!schemaKeywords.Contains(field.Name)) return false;
                if (field.Name == "properties" && field.Value.EnumerateObject().Any(x => !UsesExistingSchemaKeywords(x.Value))) return false;
                if (field.Name == "oneOf" && field.Value.EnumerateArray().Any(x => !UsesExistingSchemaKeywords(x))) return false;
                if (field.Name == "items" && !UsesExistingSchemaKeywords(field.Value)) return false;
            }
            return true;
        }
        foreach (var pair in new[]
        {
            (PluginFeatureContractV1.ProposalSchema, DesktopPluginFeatureContractV1.ProposalSchema),
            (PluginFeatureContractV1.IntentLookupSchema, DesktopPluginFeatureContractV1.IntentLookupSchema),
            (PluginFeatureContractV1.ReceiptSchema, DesktopPluginFeatureContractV1.ReceiptSchema)
        })
            Check(pair.Item1.GetRawText() == pair.Item2.GetRawText() && UsesExistingSchemaKeywords(pair.Item1),
                "SDK schema bytes match and use only the existing execution schema keyword subset (not runtime registration proof).");
        return checks;
    }
}
