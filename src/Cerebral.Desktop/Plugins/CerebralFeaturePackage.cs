using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Pegasus.SharedInstallerPublication.V1;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cerebral.Core;
using Cerebral.Packaging;

namespace Cerebral.Desktop.Plugins;

public sealed record CerebralFeatureManifest(string Id, string Name, string Version, IReadOnlyList<string> Surfaces);

/// <summary>An actual bounded v1 Feature archive retained for one owner review. Preparation
/// never publishes code, resources, preferences, grants or lifecycle selection.</summary>
public sealed class PreparedCerebralFeaturePackage : IDisposable
{
    private sealed record RetainedFile(string Path, FileStream Stream, BoundedContentZipArchive.ExtractedEntry Expected);
    private sealed record RetainedDirectory(string Path, DirectoryIdentityLease Lease);
    private readonly string temporary;
    private readonly FileStream archive;
    private readonly IReadOnlyList<RetainedFile> files;
    private readonly IReadOnlyList<RetainedDirectory> directories;
    private bool disposed;

    public CerebralFeatureManifest Manifest { get; }
    public string ArchiveSha256 { get; }
    public string? DesktopManifestPath { get; }
    public string? DesktopFingerprint { get; }
    public string? ServiceManifestPath { get; }
    public string? ServiceFingerprint { get; }

    private PreparedCerebralFeaturePackage(string temporary, FileStream archive, IReadOnlyList<RetainedFile> files,
        IReadOnlyList<RetainedDirectory> directories, CerebralFeatureManifest manifest, string archiveSha256, string? desktopManifestPath, string? desktopFingerprint,
        string? serviceManifestPath, string? serviceFingerprint)
    {
        this.temporary = temporary; this.archive = archive; this.files = files; this.directories = directories;
        Manifest = manifest; ArchiveSha256 = archiveSha256;
        DesktopManifestPath = desktopManifestPath; DesktopFingerprint = desktopFingerprint;
        ServiceManifestPath = serviceManifestPath; ServiceFingerprint = serviceFingerprint;
    }

    public void RequireCurrent()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        foreach (var directory in directories) directory.Lease.AssertAt(directory.Path);
        RequirePrivateRoot(temporary);
        RequireExactInventory(temporary, files.Select(file => file.Expected).ToArray());
        if (DesktopManifestPath is not null && NativeDesktopPluginPackage.ComputeFingerprint(DesktopManifestPath) != DesktopFingerprint)
            throw new IOException("The reviewed desktop feature bytes changed.");
        if (ServiceManifestPath is not null && FingerprintServiceFiles(files, Path.GetDirectoryName(ServiceManifestPath)!) != ServiceFingerprint)
            throw new IOException("The retained service feature bytes changed.");
    }

    public static PreparedCerebralFeaturePackage Prepare(string path, CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(path);
        if (!source.EndsWith(ComponentPackageInbox.FeatureExtension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select an existing .CerebralFeature package.");
        ScopedFilePolicy.RejectLinks(source);
        var retainedArchive = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var retainedFiles = new List<RetainedFile>();
        var retainedDirectories = new List<RetainedDirectory>();
        string? temporary = null;
        try
        {
            if (retainedArchive.Length is < 1 or > 2L * 1024 * 1024 * 1024)
                throw new InvalidDataException("Feature archives must contain at most 2 GiB.");
            var sha = Hash(retainedArchive, cancellationToken);
            retainedArchive.Position = 0;
            using var contents = BoundedContentZipArchive.OpenRead(retainedArchive, leaveOpen: true);
            var entry = contents.Files.SingleOrDefault(file => file.FullName == "feature.json")
                ?? throw new InvalidDataException("The feature archive requires one root feature.json.");
            var manifest = ReadManifest(contents.ReadEntryBytes(entry, 65_536));
            var prefixes = manifest.Surfaces.Select(role => role + "/" + manifest.Id + "/").ToArray();
            if (contents.Files.Count < 2 || contents.Files.Sum(file => file.Length) > 1L * 1024 * 1024 * 1024)
                throw new InvalidDataException("Feature payloads require bounded files with at most 1 GiB expanded.");
            foreach (var file in contents.Files.Where(file => file.FullName != "feature.json"))
                if (!prefixes.Any(prefix => file.FullName.StartsWith(prefix, StringComparison.Ordinal)))
                    throw new InvalidDataException("The feature archive contains an undeclared component root.");
            foreach (var role in manifest.Surfaces)
            {
                var name = role == "Plugins/Desktop" ? NativeDesktopPluginPackage.ManifestFileName : "service-plugin.json";
                if (!contents.Files.Any(file => file.FullName == role + "/" + manifest.Id + "/" + name))
                    throw new InvalidDataException("Each declared feature role requires its exact plugin manifest.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            var temporaryParent = Path.GetFullPath(Path.GetTempPath());
            HoldAncestors(temporaryParent, retainedDirectories);
            var candidate = Path.Combine(temporaryParent, "Cerebral-Feature-" + Guid.NewGuid().ToString("N"));
            CreatePrivateRoot(candidate); // Atomic create; a preexisting coordinate is never repaired or reused.
            temporary = candidate;
            HoldDirectory(temporary, retainedDirectories);
            RequirePrivateRoot(temporary);
            var expected = contents.ExtractToNewDirectoryWithHashes(temporary, cancellationToken);
            foreach (var directory in ExpectedDirectories(expected).OrderBy(name => name.Count(character => character == '/')).ThenBy(name => name, StringComparer.Ordinal))
                HoldDirectory(Path.Combine(temporary, directory.Replace('/', Path.DirectorySeparatorChar)), retainedDirectories);
            RequireExactInventory(temporary, expected);
            foreach (var file in expected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(temporary, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                var retained = new RetainedFile(target, new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read), file);
                retainedFiles.Add(retained);
                RequireExtractedEntry(file, retained.Stream, cancellationToken);
            }
            // Initial role fingerprints cannot absorb an extra/replaced extracted file
            // under the original archive hash. All expected files are now held no-write/delete.
            foreach (var directory in retainedDirectories) directory.Lease.AssertAt(directory.Path);
            RequireExactInventory(temporary, expected);
            string? desktopManifest = null, desktopFingerprint = null, serviceManifest = null, serviceFingerprint = null;
            if (manifest.Surfaces.Contains("Plugins/Desktop", StringComparer.Ordinal))
            {
                var desktopRoot = Path.Combine(temporary, "Plugins", "Desktop", manifest.Id);
                // Feature v1 has no reviewed resource or preset outer contract. Do
                // not silently copy these as code or omit them from the review.
                if (new[] { "plugin-resources.json", CerebralPluginPackageContract.DefaultSettingsFileName,
                        CerebralPluginPackageContract.CurrentSettingsFileName }.Any(name => File.Exists(Path.Combine(desktopRoot, name))))
                    throw new InvalidDataException("This Feature desktop part declares resources or portable presets. Use its self-contained .CerebralPlugin package for the reviewed resource/settings workflow.");
                desktopManifest = Path.Combine(desktopRoot, NativeDesktopPluginPackage.ManifestFileName);
                var native = NativeDesktopPluginPackage.InspectWithHostFacetRequirements(desktopManifest);
                if (native.Id != manifest.Id) throw new InvalidDataException("The desktop feature identity differs from its container.");
                if (DesktopPluginHostFacetMetadata.ReadRequiredHostFacets(native.AssemblyPath)
                    .Any(facet => !DesktopPluginRuntime.RecognizesRequiredHostFacet(facet)))
                    throw new InvalidDataException("The feature requires an unsupported desktop host facet.");
                desktopFingerprint = NativeDesktopPluginPackage.ComputeFingerprint(desktopManifest, cancellationToken);
            }
            if (manifest.Surfaces.Contains("Plugins/Service", StringComparer.Ordinal))
            {
                serviceManifest = Path.Combine(temporary, "Plugins", "Service", manifest.Id, "service-plugin.json");
                serviceFingerprint = FingerprintServiceFiles(retainedFiles, Path.GetDirectoryName(serviceManifest)!, cancellationToken);
            }
            var prepared = new PreparedCerebralFeaturePackage(temporary, retainedArchive, retainedFiles.AsReadOnly(),
                retainedDirectories.AsReadOnly(), manifest, sha, desktopManifest, desktopFingerprint, serviceManifest, serviceFingerprint);
            prepared.RequireCurrent();
            return prepared;
        }
        catch (Exception primary)
        {
            try { Cleanup(temporary, retainedFiles, retainedDirectories, retainedArchive); }
            catch (Exception cleanup) { throw new AggregateException("Feature preparation and cleanup both failed.", primary, cleanup); }
            throw;
        }
    }

    internal static void RequireExtractedEntry(BoundedContentZipArchive.ExtractedEntry expected, Stream input,
        CancellationToken cancellationToken = default)
    {
        if (!input.CanRead || !input.CanSeek || expected.Length < 0 ||
            expected.Length > BoundedContentZipArchive.MaximumExpandedBytes || input.Length != expected.Length)
            throw new InvalidDataException("The extracted file length differs from the actual archive bytes.");
        if (Hash(input, cancellationToken) != expected.Sha256)
            throw new InvalidDataException("The extracted file content differs from the actual archive bytes.");
        input.Position = 0;
    }

    private static HashSet<string> ExpectedDirectories(IReadOnlyList<BoundedContentZipArchive.ExtractedEntry> expected)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in expected)
        {
            var index = file.RelativePath.LastIndexOf('/');
            while (index > 0)
            {
                var name = file.RelativePath[..index];
                result.Add(name);
                index = name.LastIndexOf('/');
            }
        }
        return result;
    }

    internal static void RequireExactInventory(string root, IReadOnlyList<BoundedContentZipArchive.ExtractedEntry> expected)
    {
        if (expected.Count > BoundedContentZipArchive.MaximumEntries)
            throw new InvalidDataException("The feature inventory exceeds its bounded archive.");
        var files = expected.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal);
        var directories = ExpectedDirectories(expected);
        if (files.Count != expected.Count || directories.Count > BoundedContentZipArchive.MaximumDirectories)
            throw new InvalidDataException("The feature inventory is ambiguous or oversized.");
        var pending = new Stack<string>(); pending.Push(root);
        var actualFiles = new HashSet<string>(StringComparer.Ordinal);
        var actualDirectories = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("The extracted feature namespace contains a link.");
                var name = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!directories.Contains(name) || !actualDirectories.Add(name))
                        throw new InvalidDataException("The extracted feature has an unexpected directory.");
                    pending.Push(entry);
                }
                else if (!files.Contains(name) || !actualFiles.Add(name))
                    throw new InvalidDataException("The extracted feature has an unexpected file.");
            }
        }
        if (!actualFiles.SetEquals(files) || !actualDirectories.SetEquals(directories))
            throw new InvalidDataException("The extracted feature inventory differs from its retained archive.");
    }

    private static void HoldDirectory(string path, List<RetainedDirectory> directories) =>
        directories.Add(new(path, DirectoryIdentityLease.Open(path, stableNamespace: true)));

    private static void HoldAncestors(string path, List<RetainedDirectory> directories)
    {
        var ancestors = new Stack<string>();
        for (var cursor = new DirectoryInfo(path); cursor is not null; cursor = cursor.Parent)
            ancestors.Push(cursor.FullName);
        while (ancestors.TryPop(out var ancestor)) HoldDirectory(ancestor, directories);
    }

    private static SecurityIdentifier CurrentOwner()
    {
        InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new UnauthorizedAccessException("Feature source custody needs an ordinary Windows owner.");
    }

    private static void CreatePrivateRoot(string path)
    {
        var owner = CurrentOwner();
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var principal in new[] { owner, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var descriptor = security.GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pinned.AddrOfPinnedObject(), Inherit = false
            };
            if (!CreateDirectory(path, ref attributes))
                throw new IOException("Feature staging requires a new private directory; existing paths are never reused.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { pinned.Free(); }
    }

    private static void RequirePrivateRoot(string path)
    {
        var owner = CurrentOwner();
        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            owner.Value, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value
        };
        if (!owner.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected)
            throw new UnauthorizedAccessException("Feature staging is not owned and protected by the ordinary caller.");
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (rules.Count != allowed.Count)
            throw new UnauthorizedAccessException("Feature staging has an unexpected private access policy.");
        foreach (FileSystemAccessRule rule in rules)
            if (rule.IsInherited || rule.AccessControlType != AccessControlType.Allow ||
                !allowed.Contains(((SecurityIdentifier)rule.IdentityReference).Value) ||
                rule.FileSystemRights != FileSystemRights.FullControl ||
                rule.InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
                rule.PropagationFlags != PropagationFlags.None)
                throw new UnauthorizedAccessException("Feature staging permits an unreviewed principal or access rule.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        [MarshalAs(UnmanagedType.Bool)] internal bool Inherit;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes security);

    private static CerebralFeatureManifest ReadManifest(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 16 });
        var root = document.RootElement;
        var expected = new[] { "contract", "schemaVersion", "id", "name", "version", "surfaces" };
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Feature metadata must be an object.");
        var fields = root.EnumerateObject().ToArray();
        if (fields.Length != expected.Length || fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            !fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal).SetEquals(expected) ||
            root.GetProperty("contract").ValueKind != JsonValueKind.String ||
            root.GetProperty("contract").GetString() != "pegasus.cerebral.installer-feature" ||
            root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("schemaVersion").TryGetInt32(out var schemaVersion) || schemaVersion != 1)
            throw new InvalidDataException("Unsupported or ambiguous Feature v1 metadata.");
        string Text(string name, int maximum)
        {
            var value = root.GetProperty(name);
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text ||
                text.Length > maximum || text.Any(char.IsControl))
                throw new InvalidDataException("A feature identity field is invalid.");
            return text;
        }
        var id = Text("id", 100);
        if (id is "." or ".." || id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))
            throw new InvalidDataException("The feature ID is invalid.");
        var surfaces = root.GetProperty("surfaces");
        if (surfaces.ValueKind != JsonValueKind.Array || surfaces.GetArrayLength() is < 1 or > 2)
            throw new InvalidDataException("A feature requires one or two exact plugin surfaces.");
        var roles = surfaces.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : null).ToArray();
        if (roles.Any(role => role is not ("Plugins/Service" or "Plugins/Desktop")) ||
            roles.Distinct(StringComparer.Ordinal).Count() != roles.Length)
            throw new InvalidDataException("Feature surfaces must be unique exact service/desktop roots.");
        // The outer package version identifies the carrier, not either plugin role.
        // Existing v1 producers may deliberately ship distinct service/Desktop versions.
        var version = Text("version", 128);
        if (!System.Version.TryParse(version, out var parsedVersion) || parsedVersion.ToString() != version)
            throw new InvalidDataException("The feature carrier requires a canonical version.");
        return new(id, Text("name", 256), version, Array.AsReadOnly(roles.Select(role => role!).ToArray()));
    }

    private static string FingerprintServiceFiles(IReadOnlyList<RetainedFile> files, string root, CancellationToken cancellationToken = default)
    {
        var inputs = files.Where(file => ScopedFilePolicy.IsWithin(file.Path, root))
            .Select(file => new KeyValuePair<string, Stream>(Path.GetRelativePath(root, file.Path).Replace('\\', '/'), file.Stream)).ToArray();
        return ServiceComponentPackageFingerprint.Compute(inputs, cancellationToken);
    }

    private static string Hash(Stream stream, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81_920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            digest.AppendData(buffer, 0, read);
        }
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Cleanup(temporary, files, directories, archive);
    }

    private static void Cleanup(string? temporary, IEnumerable<RetainedFile> files,
        IEnumerable<RetainedDirectory> directories, FileStream archive)
    {
        var failures = new List<Exception>();
        foreach (var file in files.Reverse())
            try { file.Stream.Dispose(); } catch (Exception failure) { failures.Add(failure); }
        foreach (var directory in directories.Reverse())
            try { directory.Lease.Dispose(); } catch (Exception failure) { failures.Add(failure); }
        try { archive.Dispose(); } catch (Exception failure) { failures.Add(failure); }
        if (temporary is not null)
        {
            try
            {
                var full = Path.GetFullPath(temporary);
                var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
                if (Path.GetDirectoryName(full) != parent || !Regex.IsMatch(Path.GetFileName(full), "^Cerebral-Feature-[a-f0-9]{32}$"))
                    throw new IOException("Feature cleanup refused an unexpected temporary directory.");
                ScopedFilePolicy.RejectLinks(full);
                if (Directory.Exists(full)) Directory.Delete(full, true);
            }
            catch (Exception failure) { failures.Add(failure); }
        }
        if (failures.Count != 0) throw new AggregateException("Feature preparation custody cleanup failed.", failures);
    }
}
