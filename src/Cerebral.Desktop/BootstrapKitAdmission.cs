using System.Formats.Asn1;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Desktop;

public enum BootstrapKitAdmissionState { BootstrapQualified, UnsignedDevelopmentQualified }
public sealed record BootstrapKitAdmissionSummary(int Version, BootstrapKitAdmissionState State,
    string ReleaseVersion, string ManifestPayloadSha256, string? RootCertificateSha256,
    string? PublisherCertificateSha256, int FileCount);

/// <summary>Installer-only pinned admission, not Windows code trust. Contains no WPF,
/// credential, registry or trust-store operations; an embedded bootstrap can source-link
/// this boundary. The initial executable still needs authentic release provenance.</summary>
public sealed class BootstrapKitAdmission : IDisposable
{
    private enum InstallerEntry { Main, StandaloneWorker }
    public const string RootCertificateSha256 = "5eeef174f585431c5651c307c8d78e5b097ed3f4755b0be488ed0fe80aec94c1";
    public const string PublisherCertificateSha256 = "337c1fe02f8d5a2735fa1ce5760694f4e396d6c517d28df922d1d23a67036fdf";
    public const int MaximumSignatureBytes = 1_048_576;
    private const string CodeSigningOid = "1.3.6.1.5.5.7.3.3";
    private const string Sha256Oid = "2.16.840.1.101.3.4.2.1";
    private readonly Dictionary<string, FileStream> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SafeFileHandle> directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InstallationManifestFile> rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InstallationManifestFile> installedCore = new(StringComparer.OrdinalIgnoreCase);
    private readonly object lifecycle = new();
    private bool custodyBorrowed;
    private string? runningApphost;
    private bool disposed;
    private bool unsignedDevelopment;
    private string corePrefix = "";
    public string InstallerPath { get; private init; } = "";
    public string DirectoryPath => Path.GetDirectoryName(InstallerPath)!;
    public BootstrapKitAdmissionSummary Summary { get; private set; } = null!;

    public static BootstrapKitAdmission Open(string installerPath) => Open(installerPath, InstallerEntry.Main);

    // A manifest v1 lists Worker bytes but does not authorize that executable
    // as an installer entrypoint. Only the closed v2 declaration can do so.
    internal static BootstrapKitAdmission OpenStandaloneWorker(string installerPath) =>
        Open(installerPath, InstallerEntry.StandaloneWorker);

    // Only the explicitly built Main development verifier calls this entry.
    // Internal hashes establish kit consistency, never publisher authenticity.
    internal static BootstrapKitAdmission OpenUnsignedDevelopmentMain(string installerPath) =>
        Open(installerPath, InstallerEntry.Main, unsignedDevelopment: true);

    private static BootstrapKitAdmission Open(string installerPath, InstallerEntry entry, bool unsignedDevelopment = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installer custody requires Windows.");
        if (unsignedDevelopment && entry != InstallerEntry.Main)
            throw new InvalidDataException("Unsigned development admission is Main-only.");
        if (unsignedDevelopment) RequireElevatedDevelopmentOperator();
        var lease = new BootstrapKitAdmission { InstallerPath = CanonicalFile(installerPath), unsignedDevelopment = unsignedDevelopment };
        try
        {
            var expectedName = entry == InstallerEntry.Main ? "Cerebral-Setup.exe" : "Cerebral-Worker-Setup.exe";
            if (!Path.GetFileName(lease.InstallerPath).Equals(expectedName, StringComparison.Ordinal))
                throw new InvalidDataException("Select the declared installer entrypoint from the complete kit.");
            var envelope = lease.HoldPlain(Path.Combine(lease.DirectoryPath, "installation-manifest.ps1"), 16_777_216);
            var signature = unsignedDevelopment ? null :
                lease.HoldPlain(Path.Combine(lease.DirectoryPath, "installation-manifest.p7s"), MaximumSignatureBytes);
            var payload = DecodeEnvelope(ReadExactly(envelope));
            if (signature is not null) VerifyDetachedSignature(payload, ReadExactly(signature), DateTimeOffset.UtcNow);
            var manifest = ParsePayloadForEntry(payload, entry);
            if (unsignedDevelopment && manifest.Version != 2)
                throw new InvalidDataException("Unsigned development setup requires the closed v2 entrypoints.");
            foreach (var row in manifest.Files)
            {
                lease.rows.Add(row.Path, row);
                lease.RequireFileMatches(Path.Combine(lease.DirectoryPath, row.Path.Replace('/', Path.DirectorySeparatorChar)), row);
            }
            foreach (var name in new[] { "Cerebral-Setup.exe", "kit.ini", "Support/Get-CerebralInstallerState.ps1", "Support/Register-CerebralUserWorker.ps1" })
                if (!lease.rows.ContainsKey(name)) throw new InvalidDataException("The signed kit omits a required setup file.");
            if (manifest.Version == 2 && !lease.rows.ContainsKey("Cerebral-Worker-Setup.exe"))
                throw new InvalidDataException("The signed kit omits the standalone Worker entrypoint.");
            var modern = lease.rows.ContainsKey("Core/win-x64/Cerebral.Worker.exe");
            var legacy = lease.rows.ContainsKey("win-x64/Cerebral.Worker.exe");
            if (modern == legacy) throw new InvalidDataException("The signed kit must contain exactly one supported Core layout.");
            lease.corePrefix = modern ? "Core/win-x64/" : "win-x64/";
            foreach (var role in new[] { "Orchestrator", "Integrator", "Worker" })
                foreach (var extension in new[] { ".exe", ".dll" })
                {
                    var relative = "Cerebral." + role + extension;
                    if (!lease.rows.TryGetValue(lease.corePrefix + relative, out var row))
                        throw new InvalidDataException("The signed kit omits a required Core entry image.");
                    lease.installedCore.Add(relative, row);
                }
            // The envelope and, in the signed mode, its detached signature are
            // the only files outside the closed inventory.
            var pending = new Stack<string>(); pending.Push(lease.DirectoryPath); var count = 0;
            while (pending.TryPop(out var directory))
                foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    if (++count > 40_000 || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("The setup inventory is linked or oversized.");
                    if (item is DirectoryInfo) { lease.HoldDirectory(item.FullName); pending.Push(item.FullName); }
                    else
                    {
                        var relative = Path.GetRelativePath(lease.DirectoryPath, item.FullName).Replace('\\', '/');
                        if (relative != "installation-manifest.ps1" &&
                            !(relative == "installation-manifest.p7s" && !unsignedDevelopment) &&
                            !lease.rows.ContainsKey(relative))
                            throw new InvalidDataException("The setup kit contains an undeclared file.");
                    }
                }
            if (unsignedDevelopment) lease.RequirePrivateDevelopmentKit();
            lease.Summary = new(manifest.Version, unsignedDevelopment ?
                    BootstrapKitAdmissionState.UnsignedDevelopmentQualified : BootstrapKitAdmissionState.BootstrapQualified,
                manifest.ReleaseVersion, Convert.ToHexStringLower(SHA256.HashData(payload)),
                unsignedDevelopment ? null : RootCertificateSha256,
                unsignedDevelopment ? null : PublisherCertificateSha256, manifest.Files.Length);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>Binds this desktop launch's physical files to the admitted role inventory.
    /// Metadata matching detects an already-loaded/disk generation mismatch; it is not a
    /// measurement of process memory or a replacement for authentic initial distribution.</summary>
    [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles("Desktop bootstrap admission requires the physical loose assembly files for exact signed-inventory and loaded-generation checks.")]
    public void RequireRunningDesktop()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var apphost = CanonicalFile(Environment.ProcessPath ?? throw new InvalidDataException("The running desktop apphost is unavailable."));
        var name = Path.GetFileNameWithoutExtension(apphost);
        if (name is not ("Cerebral.Orchestrator" or "Cerebral.Integrator") || Path.GetExtension(apphost) != ".exe")
            throw new InvalidDataException("Use the original desktop apphost for automatic setup.");
        var directory = Path.GetDirectoryName(apphost)!;
        RequireDesktopFile(apphost, name + ".exe");
        var entry = Assembly.GetEntryAssembly() ?? throw new InvalidDataException("The entry assembly is unavailable.");
        if (entry.GetName().Name != name) throw new InvalidDataException("The desktop apphost and entry role differ.");
        var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(assembly =>
            assembly.GetName().Name?.StartsWith("Cerebral.", StringComparison.Ordinal) == true).ToArray();
        if (assemblies.Length is < 1 or > 64 || !assemblies.Contains(entry) || !assemblies.Contains(typeof(BootstrapKitAdmission).Assembly))
            throw new InvalidDataException("The desktop assembly cohort is unavailable or oversized.");
        foreach (var assembly in assemblies)
        {
            if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location)) throw new InvalidDataException("A desktop assembly has no retained physical origin.");
            var identity = assembly.GetName();
            var expected = Path.Combine(directory, identity.Name + ".dll");
            if (!Same(assembly.Location, expected)) throw new InvalidDataException("A loaded desktop assembly is outside the running cohort.");
            var held = RequireDesktopFile(CanonicalFile(assembly.Location), identity.Name + ".dll");
            held.Position = 0;
            using var pe = new PEReader(held, PEStreamOptions.LeaveOpen);
            if (!pe.HasMetadata) throw new InvalidDataException("A desktop assembly has no metadata.");
            var metadata = pe.GetMetadataReader(); var definition = metadata.GetAssemblyDefinition();
            if (metadata.GetString(definition.Name) != identity.Name || definition.Version != identity.Version ||
                metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != assembly.ManifestModule.ModuleVersionId)
                throw new InvalidDataException("A loaded desktop assembly differs from its admitted disk generation.");
        }
        runningApphost = apphost;
    }

    private FileStream RequireDesktopFile(string path, string fileName)
    {
        if (!rows.TryGetValue(corePrefix + "" + fileName, out var row))
            throw new InvalidDataException("The signed kit does not bind the running desktop cohort.");
        return RequireFileMatches(path, row);
    }

    /// <summary>Visits only retained own-code/setup/envelope handles for the caller's
    /// unchanged ordinary trust policy. This method itself grants no system-trust state.</summary>
    public void InspectRetainedCode(Action<SafeFileHandle, string> inspect)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ArgumentNullException.ThrowIfNull(inspect);
        if (runningApphost is null) throw new InvalidOperationException("Bind the running desktop before ordinary trust inspection.");
        foreach (var path in new[] { runningApphost, InstallerPath, Path.Combine(DirectoryPath, "installation-manifest.ps1") })
            inspect(files[path].SafeFileHandle, path);
    }

    public void RequireInstalledPayload(string installRoot)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        foreach (var pair in installedCore)
            RequireFileMatches(Path.Combine(installRoot, pair.Key.Replace('/', Path.DirectorySeparatorChar)), pair.Value);
    }

    internal void RequireSetupPayload(bool standaloneWorker)
    {
        if (Summary.State != BootstrapKitAdmissionState.BootstrapQualified || Summary.Version != 2)
            throw new InvalidDataException("Verification requires a signed version 2 installation kit.");
        if (standaloneWorker)
        {
            Require("Support/Install-CerebralWorker.ps1");
            Require("Support/Register-CerebralOwnerPipe.ps1");
            foreach (var runtime in new[] { "win-x64", "win-arm64" })
            {
                Require($"Workers/{runtime}/Cerebral.Worker.exe");
                Require($"Workers/{runtime}/Cerebral.Worker.dll");
                Require($"Workers/{runtime}/Cerebral.Core.dll");
            }
        }
        else
        {
            Require("Support/Install-CerebralCore.ps1");
            Require("Support/Register-CerebralUserWorker.ps1");
        }

        void Require(string name)
        {
            if (!rows.TryGetValue(name, out var row) || row.Path != name || row.Bytes < 1)
                throw new InvalidDataException("The selected installer payload is incomplete.");
        }
    }

    private FileStream RequireFileMatches(string path, InstallationManifestFile row)
    {
        var held = HoldPlain(path, long.MaxValue, allowEmpty: true); held.Position = 0;
        if (held.Length != row.Bytes || Convert.ToHexStringLower(SHA256.HashData(held)) != row.Sha256)
            throw new InvalidDataException("A setup or running program file differs from the signed inventory.");
        return held;
    }
    private static byte[] ReadExactly(FileStream held)
    { var bytes = new byte[checked((int)held.Length)]; held.Position = 0; held.ReadExactly(bytes); return bytes; }

    internal static void VerifyDetachedSignature(byte[] payload, byte[] signature, DateTimeOffset at)
    {
        if (payload.Length is < 2 or > 8_388_608 || signature.Length is < 1 or > MaximumSignatureBytes)
            throw new InvalidDataException("The bootstrap signature or payload exceeds its bound.");
        ValidatePinnedSignature(signature, payload, at);
    }

    private static void ValidatePinnedSignature(byte[] signature, byte[] payload, DateTimeOffset at)
    {
        var cms = new SignedCms(new ContentInfo(payload), detached: true);
        try
        {
            var encoded = new AsnReader(signature, AsnEncodingRules.DER);
            _ = encoded.ReadSequence(); encoded.ThrowIfNotEmpty();
            cms.Decode(signature);
        }
        catch (Exception error) when (error is CryptographicException or AsnContentException)
        { throw new InvalidDataException("The detached installation signature is invalid.", error); }
        if (!cms.Detached || cms.SignerInfos.Count != 1 || cms.Certificates.Count != 2)
            throw new InvalidDataException("The installation signature must be detached with one signer and two public certificates.");
        try { cms.CheckSignature(verifySignatureOnly: true); }
        catch (CryptographicException error) { throw new InvalidDataException("The detached installation signature is invalid.", error); }
        var signer = cms.SignerInfos[0];
        if (signer.Certificate is null || signer.CounterSignerInfos.Count != 0 || signer.UnsignedAttributes.Count != 0 ||
            signer.DigestAlgorithm.Value != Sha256Oid || signer.SignatureAlgorithm.Value is not ("1.2.840.113549.1.1.1" or "1.2.840.113549.1.1.11") ||
            Digest(signer.Certificate) != PublisherCertificateSha256)
            throw new InvalidDataException("The installation signer is not the pinned SHA256-RSA publisher.");
        var root = cms.Certificates.Cast<X509Certificate2>().SingleOrDefault(certificate => Digest(certificate) == RootCertificateSha256);
        var publisher = cms.Certificates.Cast<X509Certificate2>().SingleOrDefault(certificate => Digest(certificate) == PublisherCertificateSha256);
        if (root is null || publisher is null || root.HasPrivateKey || publisher.HasPrivateKey)
            throw new InvalidDataException("The installation signature does not carry the exact pinned public root and publisher.");
        using var rsa = publisher.GetRSAPublicKey();
        var eku = publisher.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        if (rsa is null || eku is null || eku.EnhancedKeyUsages.Count != 1 || eku.EnhancedKeyUsages[0].Value != CodeSigningOid ||
            new[] { root, publisher }.Any(certificate => at.UtcDateTime < certificate.NotBefore.ToUniversalTime() || at.UtcDateTime > certificate.NotAfter.ToUniversalTime()))
            throw new InvalidDataException("The pinned bootstrap certificates are outside their code-signing policy or validity window.");
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root); chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; chain.ChainPolicy.VerificationTime = at.UtcDateTime;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigningOid));
        if (!chain.Build(publisher) || chain.ChainElements.Count != 2 || Digest(chain.ChainElements[^1].Certificate) != RootCertificateSha256)
            throw new InvalidDataException("The bootstrap publisher does not chain to the fixed product root.");
    }
    private static string Digest(X509Certificate2 certificate) => Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    private static string CanonicalFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) || path.Contains('"')) throw new InvalidDataException("Setup requires a canonical absolute file path.");
        var full = Path.GetFullPath(path);
        if (!full.Equals(path, StringComparison.OrdinalIgnoreCase) || full.StartsWith(@"\\", StringComparison.Ordinal) || full.Length > 240 ||
            !File.Exists(full) || (File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("A required setup file is missing, linked or noncanonical.");
        return full;
    }
    private FileStream HoldPlain(string path, long maximum, bool allowEmpty = false)
    {
        path = CanonicalFile(path);
        if (files.TryGetValue(path, out var existing)) return existing;
        for (var directory = Path.GetDirectoryName(path); directory is not null; directory = Path.GetDirectoryName(directory)) HoldDirectory(directory);
        var handle = OpenRetainedPath(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        FileStream held;
        try { RequireObject(handle, path, directory: false); held = new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
        if ((!allowEmpty && held.Length <= 0) || held.Length > maximum) { held.Dispose(); throw new InvalidDataException("A setup file exceeds its bound."); }
        files.Add(path, held); return held;
    }
    private void HoldDirectory(string path)
    {
        if (directories.ContainsKey(path)) return;
        // Directory read-data participates in no-delete sharing; attributes alone do not.
        var handle = OpenRetainedPath(path, unsignedDevelopment ? 0x00020081u : 0x81u,
            3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        try { RequireObject(handle, path, directory: true); directories.Add(path, handle); }
        catch { handle.Dispose(); throw; }
    }
    private static void RequireElevatedDevelopmentOperator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is null || !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Unsigned development setup requires the elevated current operator.");
    }
    private void RequirePrivateDevelopmentKit()
    {
        RequireElevatedDevelopmentOperator();
        var root = DirectoryPath;
        if (!directories.ContainsKey(root)) throw new InvalidDataException("The development kit root is not retained.");
        using var identity = WindowsIdentity.GetCurrent();
        var operatorSid = identity.User?.Value ?? throw new UnauthorizedAccessException("The development operator has no SID.");
        foreach (var pair in directories)
        {
            RequireObject(pair.Value, pair.Key, directory: true);
            if (Same(pair.Key, root) || pair.Key.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                RequirePrivateDevelopmentObject(pair.Value, operatorSid, requireProtected: Same(pair.Key, root));
        }
        foreach (var pair in files)
        {
            RequireObject(pair.Value.SafeFileHandle, pair.Key, directory: false);
            RequirePrivateDevelopmentObject(pair.Value.SafeFileHandle, operatorSid, requireProtected: false);
        }
    }
    private static void RequirePrivateDevelopmentObject(SafeFileHandle handle, string operatorSid, bool requireProtected)
    {
        const uint ownerAndDacl = 0x1 | 0x4;
        var status = GetSecurityInfo(handle, 1, ownerAndDacl, out _, out _, out _, out _, out var native);
        if (status != 0 || native == IntPtr.Zero)
        {
            if (native != IntPtr.Zero) _ = LocalFree(native);
            throw new UnauthorizedAccessException("The development kit access policy is unavailable.");
        }
        try
        {
            var length = GetSecurityDescriptorLength(native);
            if (length is < 20 or > 65_536)
                throw new UnauthorizedAccessException("The development kit access policy exceeds its bound.");
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(native, bytes, 0, bytes.Length);
            RequirePrivateDevelopmentSecurity(new RawSecurityDescriptor(bytes, 0), operatorSid, requireProtected);
        }
        finally { _ = LocalFree(native); }
    }
    // Pure policy seam for bounded tests. Runtime always supplies a descriptor
    // from the same retained native file or directory handle.
    internal static void RequirePrivateDevelopmentSecurity(RawSecurityDescriptor security, string operatorSid,
        bool requireProtected)
    {
        var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value;
        var owner = security.Owner?.Value;
        var rules = security.DiscretionaryAcl;
        if (owner is null || owner != operatorSid && owner != admin && owner != system ||
            !security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) ||
            requireProtected && !security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) ||
            rules is null || rules.Count is < 1 or > 32)
            throw new UnauthorizedAccessException("The development kit owner or private access list is invalid.");
        foreach (GenericAce rule in rules)
        {
            if (rule is not CommonAce allowed || allowed.IsCallback ||
                allowed.AceQualifier != AceQualifier.AccessAllowed ||
                requireProtected && (allowed.AceFlags & AceFlags.Inherited) != 0)
                throw new UnauthorizedAccessException("The development kit grants access outside the operator boundary.");
            var sid = allowed.SecurityIdentifier.Value;
            if (sid != operatorSid && sid != admin && sid != system)
                throw new UnauthorizedAccessException("The development kit grants access outside the operator boundary.");
        }
    }
    private static void RequireObject(SafeFileHandle handle, string path, bool directory)
    {
        if (handle.IsInvalid || GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & 0x410) != (directory ? 0x10 : 0)) throw new IOException("A setup file or parent directory could not be retained safely.");
        var final = new StringBuilder(512); var count = GetFinalPathNameByHandle(handle, final, final.Capacity, 0);
        var actual = final.ToString();
        if (count is 0 or >= 512 || !actual.StartsWith(@"\\?\", StringComparison.Ordinal) || !Same(actual[4..], path))
            throw new IOException("A setup file or parent directory changed identity.");
    }
    private static bool Same(string left, string right) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    /// <summary>One synchronous borrow of the complete admitted file/directory cohort.
    /// Handles belong to this lease: inspect must not close them or use them after return.
    /// The caller must duplicate its entire required cohort inside this callback.</summary>
    internal void WithRetainedCustodyHandles(Action<IReadOnlyList<SafeFileHandle>> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (custodyBorrowed) throw new InvalidOperationException("A retained-custody callback is already active.");
            if (Summary is not { Version: 1 or 2, FileCount: > 0 and <= 20_000 } ||
                (unsignedDevelopment ?
                    Summary is not { Version: 2, State: BootstrapKitAdmissionState.UnsignedDevelopmentQualified,
                        RootCertificateSha256: null, PublisherCertificateSha256: null } :
                    Summary.State != BootstrapKitAdmissionState.BootstrapQualified ||
                    Summary.RootCertificateSha256 != RootCertificateSha256 ||
                    Summary.PublisherCertificateSha256 != PublisherCertificateSha256) ||
                Summary.FileCount != rows.Count ||
                string.IsNullOrWhiteSpace(Summary.ReleaseVersion) || Summary.ReleaseVersion.Length > 128 || Summary.ReleaseVersion.Any(char.IsControl) ||
                Summary.ManifestPayloadSha256 is not { Length: 64 } ||
                Summary.ManifestPayloadSha256.Any(value => value is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
                !files.ContainsKey(InstallerPath) || !files.ContainsKey(Path.Combine(DirectoryPath, "installation-manifest.ps1")) ||
                (unsignedDevelopment ? files.ContainsKey(Path.Combine(DirectoryPath, "installation-manifest.p7s")) :
                    !files.ContainsKey(Path.Combine(DirectoryPath, "installation-manifest.p7s"))) || directories.Count == 0)
                throw new InvalidDataException("The retained custody cohort has no complete bootstrap admission.");
            if (unsignedDevelopment) RequirePrivateDevelopmentKit();
            var cohort = new List<SafeFileHandle>();
            var values = new HashSet<IntPtr>();
            foreach (var handle in files.Values.Select(file => file.SafeFileHandle).Concat(directories.Values))
            {
                if (handle.IsClosed || handle.IsInvalid)
                    throw new InvalidDataException("A retained custody handle is closed or invalid.");
                if (values.Add(handle.DangerousGetHandle())) cohort.Add(handle);
                if (cohort.Count > 60_000) throw new InvalidDataException("The retained custody cohort exceeds its bound.");
            }
            if (cohort.Count == 0) throw new InvalidDataException("The retained custody cohort is empty.");
            custodyBorrowed = true;
            try { inspect(cohort.AsReadOnly()); }
            finally { custodyBorrowed = false; }
        }
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            // Monitor is reentrant: explicitly refuse callback-local disposal,
            // while another thread waits for the complete borrow to finish.
            if (custodyBorrowed) throw new InvalidOperationException("Cannot dispose the kit during a retained-custody callback.");
            if (disposed) return; disposed = true;
            foreach (var file in files.Values) file.Dispose(); files.Clear();
            foreach (var directory in directories.Values) directory.Dispose(); directories.Clear();
        }
    }

    internal sealed record InstallationManifestFile(string Path, long Bytes, string Sha256);
    internal sealed record InstallationManifest(string Contract, int Version, string ReleaseVersion, InstallationManifestFile[] Files);
    internal sealed record InstallationManifestEntryPoint(string Role, string Path);
    internal sealed record InstallationManifestV2(string Contract, int Version, string ReleaseVersion,
        InstallationManifestFile[] Files, InstallationManifestEntryPoint[] Entrypoints);
    private sealed record ParsedInstallationManifest(int Version, string ReleaseVersion, InstallationManifestFile[] Files);
    internal static InstallationManifest ParseManifestEnvelope(byte[] envelope) => ParsePayload(DecodeEnvelope(envelope));
    internal static InstallationManifestV2 ParseV2ManifestEnvelope(byte[] envelope) =>
        ParsePayloadV2(DecodeEnvelope(envelope));
    private static byte[] DecodeEnvelope(byte[] envelope)
    {
        const string prefix = "# CEREBRAL_INSTALLATION_MANIFEST_V1:";
        if (envelope.Length is < 1 or > 16_777_216) throw new InvalidDataException("The installation envelope exceeds its bound.");
        var text = new UTF8Encoding(false, true).GetString(envelope); var newline = text.IndexOf('\n');
        if (newline < 0) throw new InvalidDataException("The installation envelope is incomplete.");
        var line = text[..newline].TrimEnd('\r');
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("The installation manifest prefix is invalid.");
        var encoded = line[prefix.Length..]; byte[] payload;
        try { payload = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new InvalidDataException("The installation manifest encoding is invalid."); }
        if (payload.Length is < 2 or > 8_388_608 || Convert.ToBase64String(payload) != encoded)
            throw new InvalidDataException("The installation manifest encoding is noncanonical or oversized.");
        if (text[(newline + 1)..].Split('\n').Select(value => value.TrimEnd('\r')).Any(value => value.Length != 0 && !value.StartsWith('#')))
            throw new InvalidDataException("The installation envelope must contain data comments only.");
        return payload;
    }
    private static InstallationManifest ParsePayload(byte[] payload)
    {
        using var document = JsonDocument.Parse(payload, new() { MaxDepth = 8 }); UniqueProperties(document.RootElement);
        var manifest = JsonSerializer.Deserialize<InstallationManifest>(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false,
            RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 8 })
            ?? throw new InvalidDataException("The installation manifest is empty.");
        if (manifest.Version != 1) throw new InvalidDataException("The installation manifest contract is unsupported.");
        ValidateManifestFields(manifest.Contract, manifest.ReleaseVersion, manifest.Files);
        return manifest;
    }
    private static ParsedInstallationManifest ParsePayloadForEntry(byte[] payload, InstallerEntry entry)
    {
        using var document = JsonDocument.Parse(payload, new() { MaxDepth = 8 }); UniqueProperties(document.RootElement);
        if (!document.RootElement.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number))
            throw new InvalidDataException("The installation manifest contract is unsupported.");
        if (number == 1 && entry == InstallerEntry.Main)
        {
            var legacy = ParsePayload(payload);
            return new(1, legacy.ReleaseVersion, legacy.Files);
        }
        if (number != 2) throw new InvalidDataException("The requested installer has no signed entrypoint.");
        var modern = ParsePayloadV2(payload);
        return new(2, modern.ReleaseVersion, modern.Files);
    }
    private static InstallationManifestV2 ParsePayloadV2(byte[] payload)
    {
        using var document = JsonDocument.Parse(payload, new() { MaxDepth = 8 }); UniqueProperties(document.RootElement);
        var manifest = JsonSerializer.Deserialize<InstallationManifestV2>(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false,
            RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 8 })
            ?? throw new InvalidDataException("The installation manifest is empty.");
        if (manifest.Version != 2) throw new InvalidDataException("The installation manifest contract is unsupported.");
        ValidateManifestFields(manifest.Contract, manifest.ReleaseVersion, manifest.Files);
        if (manifest.Entrypoints is not { Length: 2 } ||
            manifest.Entrypoints[0] is not { Role: "main", Path: "Cerebral-Setup.exe" } ||
            manifest.Entrypoints[1] is not { Role: "standalone-worker", Path: "Cerebral-Worker-Setup.exe" } ||
            !manifest.Files.Any(row => row.Path == "Cerebral-Setup.exe") ||
            !manifest.Files.Any(row => row.Path == "Cerebral-Worker-Setup.exe"))
            throw new InvalidDataException("The signed installer entrypoints are incomplete or unsupported.");
        return manifest;
    }
    private static void ValidateManifestFields(string contract, string releaseVersion, InstallationManifestFile[] files)
    {
        if (contract != "pegasus.cerebral.installation-kit" || string.IsNullOrWhiteSpace(releaseVersion) ||
            releaseVersion.Length > 128 || releaseVersion.Any(char.IsControl) || files is not { Length: > 0 and <= 20_000 })
            throw new InvalidDataException("The installation manifest contract is unsupported.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in files)
            if (row is null || string.IsNullOrWhiteSpace(row.Path) || row.Path.Length > 240 || row.Path.Contains('\\') || row.Path.StartsWith('/') ||
                row.Path.Any(value => char.IsControl(value) || value is ':' or '"' or '<' or '>' or '|' or '?' or '*') ||
                row.Path.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || ReservedName(part)) ||
                row.Path.Equals("installation-manifest.ps1", StringComparison.OrdinalIgnoreCase) || row.Path.Equals("installation-manifest.p7s", StringComparison.OrdinalIgnoreCase) ||
                !names.Add(row.Path) || row.Bytes < 0 || row.Sha256 is not { Length: 64 } || row.Sha256.Any(value => value is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new InvalidDataException("An installation manifest row is invalid, escaping or repeated.");
    }
    private static bool ReservedName(string part)
    {
        var stem = part.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9';
    }
    private static void UniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        { var names = new HashSet<string>(StringComparer.Ordinal); foreach (var property in value.EnumerateObject())
          { if (!names.Add(property.Name)) throw new InvalidDataException("Repeated manifest property."); UniqueProperties(property.Value); } }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) UniqueProperties(item);
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeFileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeFileInformation
    { internal uint Attributes; internal NativeFileTime Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle OpenRetainedPath(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out NativeFileInformation information);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int length, uint flags);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityInfo(SafeFileHandle file, uint objectType, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
