using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Worker;

// Compatibility and immutable-byte admission only. No provider initialization occurs here.
internal sealed class HostSqliteProviderProfile : IDisposable
{
    internal const string FileName = HostSqliteProfileAdmission.FileName;
    internal const string ProfileId = HostSqliteProfileAdmission.ProfileId;
    internal const string ProfileVersion = HostSqliteProfileAdmission.ProfileVersion;
    internal static readonly string[] ManagedNames = HostSqliteProfileAdmission.ManagedNames;
    internal sealed record Asset(string Name, string Path, long Length, string Sha256,
        AssemblyName? Identity, Guid? ModuleId, FileStream Stream, HostPhysicalResourceCustody Custody);
    internal IReadOnlyList<Asset> Assets { get; }
    internal string Sha256 { get; }
    internal string Rid { get; }
    internal string Root => Path.GetDirectoryName(manifest.Name)!;
    private readonly FileStream manifest;
    private readonly HostPhysicalResourceCustody manifestCustody;
    private readonly object currentGate = new();
    // A failed admission may release inputs once. A failed release remains
    // strongly owned until process exit; it is never retried or silently dropped.
    private static readonly object failureGate = new();
    private static readonly List<IDisposable> uncertainAdmissionInputs = [];
    private bool disposed;

    private HostSqliteProviderProfile(FileStream manifest, HostPhysicalResourceCustody manifestCustody, string sha, string rid, Asset[] assets)
    { this.manifest = manifest; this.manifestCustody = manifestCustody; Sha256 = sha; Rid = rid; Assets = Array.AsReadOnly(assets); }

    internal static HostSqliteProviderProfile Open(string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        ScopedFilePolicy.RejectLinks(root);
        var held = new List<Asset>(); var acquired = new List<IDisposable>(); FileStream? source = null;
        try
        {
            var manifestCustody = HostPhysicalResourceCustody.OpenExistingFile(Path.Combine(root, FileName)); acquired.Add(manifestCustody);
            source = OpenRead(Path.Combine(root, FileName)); acquired.Add(source);
            if (source.Length is < 1 or > 16384) throw Invalid();
            var bytes = new byte[checked((int)source.Length)]; source.ReadExactly(bytes);
            var expectedRid = OperatingSystem.IsWindows() ? RuntimeInformation.ProcessArchitecture switch
            { Architecture.X64 => "win-x64", Architecture.Arm64 => "win-arm64", _ => "unsupported" }
                : OperatingSystem.IsLinux() ? RuntimeInformation.ProcessArchitecture switch
                { Architecture.Arm64 => "linux-arm64", Architecture.X64 => "linux-x64", _ => "unsupported" } : "unsupported";
            var profile = HostSqliteProfileAdmission.Parse(bytes, expectedRid);
            foreach (var row in profile.Managed)
            {
                var asset = ReadAsset(root, row, acquired);
                held.Add(asset);
            }
            held.Add(ReadAsset(root, profile.Native, acquired));
            var result = new HostSqliteProviderProfile(source, manifestCustody, Convert.ToHexStringLower(SHA256.HashData(bytes)), profile.Rid, held.ToArray());
            source = null; return result;
        }
        catch
        {
            var uncertain = false;
            foreach (var input in acquired)
                try { input.Dispose(); }
                catch { lock (failureGate) uncertainAdmissionInputs.Add(input); uncertain = true; }
            throw new OwnedDatabaseResourceExceptionV1(uncertain ? OwnedDatabaseFailureV1.CleanupUnverified : OwnedDatabaseFailureV1.Unavailable);
        }
    }

    internal static void RetainUncertainAdmissionInput(IDisposable input)
    { lock (failureGate) uncertainAdmissionInputs.Add(input); }

    private static Asset ReadAsset(string root, HostSqliteProfileAdmission.AssetRow row, List<IDisposable> acquired)
    {
        var path = Path.Combine(root, row.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var custody = HostPhysicalResourceCustody.OpenExistingFile(path); acquired.Add(custody);
        var stream = OpenRead(path); acquired.Add(stream);
        {
            var verified = HostSqliteProfileAdmission.Verify(row, stream);
            return new(row.Name, path, row.Length, row.Sha256, verified.Identity, verified.ModuleId, stream, custody);
        }
    }

    internal void RequireCurrent()
    {
        lock (currentGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            foreach (var asset in Assets)
            {
                asset.Custody.RequireHeld(); ScopedFilePolicy.RejectLinks(asset.Path); asset.Stream.Position = 0;
                if (asset.Stream.Length != asset.Length || Convert.ToHexStringLower(SHA256.HashData(asset.Stream)) != asset.Sha256)
                    throw Invalid();
                asset.Stream.Position = 0;
            }
            manifestCustody.RequireHeld(); manifest.Position = 0;
            if (Convert.ToHexStringLower(SHA256.HashData(manifest)) != Sha256) throw Invalid();
            manifest.Position = 0;
        }
    }

    internal Asset Managed(string name) => Assets.Single(asset => asset.Identity is not null && asset.Name == name);
    internal Asset Native => Assets.Single(asset => asset.Identity is null);
    internal static bool Relative(string value) => HostSqliteProfileAdmission.Relative(value);
    internal static void Members(JsonElement value, params string[] expected)
    {
        try { HostSqliteProfileAdmission.Members(value, expected); }
        catch (InvalidDataException) { throw Invalid(); }
    }
    internal static string Text(JsonElement value, string name)
    {
        try { return HostSqliteProfileAdmission.Text(value, name); }
        catch (InvalidDataException) { throw Invalid(); }
    }
    private static FileStream OpenRead(string path)
    { ScopedFilePolicy.RejectLinks(path); return new(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
    internal static OwnedDatabaseResourceExceptionV1 Invalid() => new(OwnedDatabaseFailureV1.Unavailable);
    public void Dispose()
    {
        if (disposed) return; disposed = true; var failed = false;
        foreach (var input in Assets.SelectMany(asset => new IDisposable[] { asset.Stream, asset.Custody }).Concat(new IDisposable[] { manifest, manifestCustody }))
            try { input.Dispose(); }
            catch { lock (failureGate) uncertainAdmissionInputs.Add(input); failed = true; }
        if (failed) throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified);
    }
}

internal sealed record HostDatabaseLibraryDeclaration(string Id, string Directory, string DatabaseFileName);
internal sealed record HostDatabaseDeclaration(IReadOnlyList<HostDatabaseLibraryDeclaration> Libraries)
{
    private static bool OrdinaryLeaf(string value) => value.Length is > 0 and <= 128 && value[0] != '.' &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    private static bool CanonicalVersion(string text, out Version value)
    {
        if (!Version.TryParse(text, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString(3) != text)
        { value = new Version(0, 0, 0); return false; }
        value = parsed; return true;
    }
    internal static HostDatabaseDeclaration Read(string package, ServicePluginManifest manifest, HostOwnedSqliteProvider provider)
    {
        var path = Path.Combine(package, ServiceOwnedDatabaseContractV1.DeclarationFileName);
        ScopedFilePolicy.RejectLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 16384) throw HostSqliteProviderProfile.Invalid();
        using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 6 }); var row = doc.RootElement;
        HostSqliteProviderProfile.Members(row, "schemaVersion", "packageId", "packageVersion", "minimumHostImplementationVersion",
            "providerProfileId", "minimumProviderProfileVersion", "maximumProviderProfileVersionExclusive", "libraries");
        string Text(string key) => HostSqliteProviderProfile.Text(row, key);
        if (!row.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
            Text("packageId") != manifest.Id || Text("packageVersion") != manifest.Version ||
            Text("providerProfileId") != HostSqliteProviderProfile.ProfileId ||
            !CanonicalVersion(Text("minimumHostImplementationVersion"), out var minimumHost) || minimumHost > new Version(HostOwnedDatabaseResources.DeclaredSupportV1.ResourcesImplementationVersion) ||
            !CanonicalVersion(Text("minimumProviderProfileVersion"), out var minimum) || minimum > new Version(HostSqliteProviderProfile.ProfileVersion) ||
            !CanonicalVersion(Text("maximumProviderProfileVersionExclusive"), out var maximum) || maximum <= new Version(HostSqliteProviderProfile.ProfileVersion))
            throw HostSqliteProviderProfile.Invalid();
        provider.RequireCurrent();
        var array = row.GetProperty("libraries");
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 16) throw HostSqliteProviderProfile.Invalid();
        var libraries = new List<HostDatabaseLibraryDeclaration>();
        foreach (var item in array.EnumerateArray())
        {
            HostSqliteProviderProfile.Members(item, "id", "directory", "databaseFileName", "resourceIdFormat");
            var id = HostSqliteProviderProfile.Text(item, "id"); var directory = HostSqliteProviderProfile.Text(item, "directory");
            var leaf = HostSqliteProviderProfile.Text(item, "databaseFileName");
            if (id.Length is < 1 or > 64 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-') ||
                !HostSqliteProviderProfile.Relative(directory) || directory.Split('/').Length > 4 || !directory.Split('/').All(OrdinaryLeaf) ||
                !HostSqliteProviderProfile.Relative(leaf) || leaf.Contains('/') || !OrdinaryLeaf(leaf) ||
                HostSqliteProviderProfile.Text(item, "resourceIdFormat") != "guid-n" || libraries.Any(x => x.Id == id || x.Directory.Equals(directory, ScopedFilePolicy.PathComparison) ||
                    directory.StartsWith(x.Directory + "/", ScopedFilePolicy.PathComparison) || x.Directory.StartsWith(directory + "/", ScopedFilePolicy.PathComparison)))
                throw HostSqliteProviderProfile.Invalid();
            libraries.Add(new(id, directory, leaf));
        }
        return new(Array.AsReadOnly(libraries.ToArray()));
    }
}


// Separate opt-in: the base declaration and its implementation/profile versions are unchanged.
// Single-admission owner: no shared cursor or independently disposed alias is exposed.
internal sealed class HostDatabaseJsonStreamDeclaration : IDisposable
{
    private FileStream? input;
    private HostPhysicalResourceCustody? custody;
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle readHandle;
    private readonly long length;
    private readonly string sha256;
    private bool releaseAttempted, releaseFailed;
    private HostDatabaseJsonStreamDeclaration(FileStream input, HostPhysicalResourceCustody custody, byte[] bytes)
    {
        this.input = input; this.custody = custody; readHandle = input.SafeFileHandle;
        length = bytes.Length; sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
    // Existing helper seam obtains its OWN observation and never returns an expired one.
    internal static bool Read(string package, ServicePluginManifest manifest)
    {
        using var observed = Open(package, manifest);
        observed?.RequireCurrent();
        return observed is not null;
    }
    internal static HostDatabaseJsonStreamDeclaration? Open(string package, ServicePluginManifest manifest)
    {
        var declared = manifest.RequiredHostFacets?.Contains(ServiceOwnedDatabaseJsonStreamContractV1.RequiredHostFacet, StringComparer.Ordinal) == true;
        var baseDeclared = manifest.RequiredHostFacets?.Contains(ServiceOwnedDatabaseContractV1.RequiredHostFacet, StringComparer.Ordinal) == true;
        return OpenCompanion(package, ServiceOwnedDatabaseJsonStreamContractV1.DeclarationFileName,
            declared, baseDeclared, bytes => Validate(bytes, manifest));
    }
    internal static HostDatabaseJsonStreamDeclaration? OpenInventory(string package, ServicePluginManifest manifest)
    {
        var declared = manifest.RequiredHostFacets?.Contains(ServiceOwnedDatabaseInventoryContractV1.RequiredHostFacet, StringComparer.Ordinal) == true;
        var supported = manifest.RequiredHostFacets?.Contains(ServiceOwnedDatabaseContractV1.RequiredHostFacet, StringComparer.Ordinal) == true &&
            manifest.RequiredHostFacets.Contains(ServiceOwnedDatabaseJsonStreamContractV1.RequiredHostFacet, StringComparer.Ordinal);
        return OpenCompanion(package, ServiceOwnedDatabaseInventoryContractV1.DeclarationFileName,
            declared, supported, bytes => ValidateInventory(bytes, manifest));
    }
    internal static bool ReadInventory(string package, ServicePluginManifest manifest)
    {
        using var observed = OpenInventory(package, manifest); observed?.RequireCurrent(); return observed is not null;
    }
    private static HostDatabaseJsonStreamDeclaration? OpenCompanion(string package, string leaf,
        bool declared, bool baseDeclared, Action<byte[]> validate)
    {
        var path = Path.Combine(package, leaf);
        ScopedFilePolicy.RejectLinks(path);
        var exists = true;
        try { if ((File.GetAttributes(path) & FileAttributes.Directory) != 0) throw HostSqliteProviderProfile.Invalid(); }
        catch (FileNotFoundException) { exists = false; }
        catch (DirectoryNotFoundException) { exists = false; }
        if (!declared)
        {
            if (exists) throw HostSqliteProviderProfile.Invalid();
            return null;
        }
        if (!baseDeclared || !exists) throw HostSqliteProviderProfile.Invalid();
        var acquired = new List<IDisposable>();
        try
        {
            var custody = HostPhysicalResourceCustody.OpenExistingFile(path); acquired.Add(custody);
            var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); acquired.Add(input);
            if (input.Length is < 1 or > 16384) throw HostSqliteProviderProfile.Invalid();
            var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
            validate(bytes);
            var observed = new HostDatabaseJsonStreamDeclaration(input, custody, bytes);
            observed.RequireCurrent();
            return observed;
        }
        catch
        {
            var uncertain = false;
            foreach (var owned in acquired.AsEnumerable().Reverse())
                try { owned.Dispose(); }
                catch { HostSqliteProviderProfile.RetainUncertainAdmissionInput(owned); uncertain = true; }
            if (uncertain) throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified);
            throw;
        }
    }
    private static void Validate(byte[] bytes, ServicePluginManifest manifest)
    {
        _ = new UTF8Encoding(false, true).GetCharCount(bytes);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6 });
        var value = document.RootElement;
        HostSqliteProviderProfile.Members(value, "schemaVersion", "packageId", "packageVersion",
            "minimumStreamImplementationVersion", "outerResultBudgetPolicyVersion");
        var minimumText = HostSqliteProviderProfile.Text(value, "minimumStreamImplementationVersion");
        if (!value.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
            HostSqliteProviderProfile.Text(value, "packageId") != manifest.Id ||
            HostSqliteProviderProfile.Text(value, "packageVersion") != manifest.Version ||
            !Version.TryParse(minimumText, out var minimum) || minimum.Build < 0 || minimum.Revision >= 0 ||
            minimum.ToString(3) != minimumText || minimum > new Version(HostOwnedDatabaseResources.DeclaredSupportV1.JsonStreamImplementationVersion) ||
            !value.GetProperty("outerResultBudgetPolicyVersion").TryGetInt32(out var policy) || policy != 1)
            throw HostSqliteProviderProfile.Invalid();
    }
    private static void ValidateInventory(byte[] bytes, ServicePluginManifest manifest)
    {
        _ = new UTF8Encoding(false, true).GetCharCount(bytes);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6 });
        var value = document.RootElement;
        HostSqliteProviderProfile.Members(value, "schemaVersion", "packageId", "packageVersion",
            "minimumInventoryImplementationVersion", "layoutPolicyVersion");
        var text = HostSqliteProviderProfile.Text(value, "minimumInventoryImplementationVersion");
        if (!value.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
            HostSqliteProviderProfile.Text(value, "packageId") != manifest.Id ||
            HostSqliteProviderProfile.Text(value, "packageVersion") != manifest.Version ||
            !Version.TryParse(text, out var minimum) || minimum.Build < 0 || minimum.Revision >= 0 ||
            minimum.ToString(3) != text || minimum > new Version(HostOwnedDatabaseResources.DeclaredSupportV1.InventoryImplementationVersion) ||
            !value.GetProperty("layoutPolicyVersion").TryGetInt32(out var layout) || layout != 1)
            throw HostSqliteProviderProfile.Invalid();
    }
    internal void RequireCurrent()
    {
        if (releaseAttempted || input is null || custody is null) throw HostSqliteProviderProfile.Invalid();
        custody.RequireHeld();
        input.Position = 0;
        if (input.Length != length || Convert.ToHexStringLower(SHA256.HashData(input)) != sha256)
            throw HostSqliteProviderProfile.Invalid();
        input.Position = 0;
    }
    public void Dispose()
    {
        if (releaseAttempted)
        {
            if (releaseFailed) throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified);
            return;
        }
        releaseAttempted = true;
        // Each actual input is attempted once, independently; failed inputs join
        // the existing process-held admission quarantine rather than disappearing.
        if (input is { } stream)
        {
            try
            {
                stream.Dispose();
                if (!readHandle.IsClosed) throw new IOException("Declaration read handle did not close.");
                input = null;
            }
            catch
            {
                HostSqliteProviderProfile.RetainUncertainAdmissionInput(stream);
                HostSqliteProviderProfile.RetainUncertainAdmissionInput(readHandle);
                releaseFailed = true;
            }
        }
        if (custody is { } held)
        {
            try { held.Dispose(); custody = null; }
            catch { HostSqliteProviderProfile.RetainUncertainAdmissionInput(held); releaseFailed = true; }
        }
        if (releaseFailed) throw new OwnedDatabaseResourceExceptionV1(OwnedDatabaseFailureV1.CleanupUnverified);
    }
}
