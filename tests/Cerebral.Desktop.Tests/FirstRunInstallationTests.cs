using System.IO;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.AccessControl;
using Cerebral.Core;
using Cerebral.SetupBootstrap;
using Pegasus.SetupBootstrap.Shared;

namespace Cerebral.Desktop.Tests;

internal static class FirstRunInstallationTests
{
    internal static int Run()
    {
        var checks = 0;
        void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); checks++; }
        void Reject(Action action, string message)
        {
            try { action(); }
            catch (Exception error) when (error is InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException) { checks++; return; }
            throw new InvalidOperationException(message);
        }
        const string install = @"C:\Fixture\Cerebral";
        const string data = @"C:\FixtureData\Cerebral";
        const string owner = "S-1-5-21-1-2-3-1001";
        var complete = new InstallationPaths.RegistrationSnapshot(1, InstallationPaths.RegistrationState.Complete,
            install, data, data, Path.Combine(data, "Users"));
        var absent = complete with { State = InstallationPaths.RegistrationState.Absent };
        Check(FirstRunInstallation.Decide(absent, install, false).Action == FirstRunInstallationAction.OfferSetup,
            "Clean absence did not offer setup.");
        Check(FirstRunInstallation.Decide(absent, install, true).Action == FirstRunInstallationAction.Repair,
            "Orphaned enrollment was replaced by fresh defaults.");
        foreach (var state in new[] { InstallationPaths.RegistrationState.Partial, InstallationPaths.RegistrationState.Unavailable })
            Check(FirstRunInstallation.Decide(complete with { State = state }, install, false).Action == FirstRunInstallationAction.Repair,
                "Malformed/unavailable registration became absence.");
        Check(FirstRunInstallation.Decide(complete, install.ToUpperInvariant() + "\\", true).Action == FirstRunInstallationAction.Continue,
            "Equivalent normal installed root refused.");
        Check(FirstRunInstallation.Decide(complete, @"C:\OtherPayload", true).Action == FirstRunInstallationAction.Repair,
            "Foreign payload acquired installed identity.");
        Check(FirstRunInstallation.ExplicitMode(["--source-local", data], false, false) &&
            FirstRunInstallation.ExplicitMode([], false, true) && FirstRunInstallation.ExplicitMode([], true, false) &&
            FirstRunInstallation.ExplicitMode(["--check-ui"], false, false) && FirstRunInstallation.ExplicitMode(["--inspect-desktop-instance"], false, false) &&
            !FirstRunInstallation.ExplicitMode([], false, false), "Explicit isolated/diagnostic mode classification changed.");
        var resident = new InstalledUserWorkerBinding(1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", owner,
            Path.Combine(install, "Cerebral.Worker.exe"), data);
        FirstRunInstallation.RequireCompleted(complete, resident, owner); checks++;
        Reject(() => FirstRunInstallation.RequireCompleted(complete, null, owner), "Path keys alone became complete setup.");
        Reject(() => FirstRunInstallation.RequireCompleted(complete, resident with { DataDirectory = @"C:\OtherData" }, owner), "Different resident data accepted.");
        Reject(() => FirstRunInstallation.RequireCompleted(complete, resident, "S-1-5-21-1-2-3-1002"), "Alternate elevated owner accepted.");
        Reject(() => FirstRunInstallation.RequireCompleted(complete with { UserDataDirectory = null }, resident, owner), "Incomplete root snapshot accepted.");
        var defaults = InstallationPaths.SetupDefaults;
        Check(defaults.BaseDirectory == defaults.DataDirectory && defaults.UserDataDirectory == Path.Combine(defaults.DataDirectory, "Users") &&
            defaults.ModelsDirectory == Path.Combine(defaults.DataDirectory, "Models") && defaults.ToolsDirectory == Path.Combine(defaults.DataDirectory, "Tools"),
            "Installer worksheet defaults diverged.");
        Check(!new CodeSignatureVerificationResult(CodeSignatureVerificationState.Bypassed, Issue: "fixture").IsTrusted,
            "A development bypass was described as trusted.");
        var pathPolicy = new InstalledWorkerRegistryProtection(InstalledWorkerAdmission.AdministratorsSid, true, false,
            [new(InstalledWorkerAdmission.SystemSid, 0x000f003f, true),
             new(InstalledWorkerAdmission.AdministratorsSid, 0x000f003f, true), new("S-1-1-0", 0x00020019, true)]);
        MachineRegistryProtection.RequireMachinePathProtection(pathPolicy); checks++;
        Reject(() => InstalledWorkerAdmission.RequireProtectedRegistry(pathPolicy), "Strict enrollment accepted an inherited DACL.");
        Reject(() => MachineRegistryProtection.RequireMachinePathProtection(pathPolicy with { OwnerSid = owner }), "A foreign path-key owner was accepted.");
        Reject(() => MachineRegistryProtection.RequireMachinePathProtection(pathPolicy with { DaclPresent = false }), "A missing path-key DACL was accepted.");
        Reject(() => MachineRegistryProtection.RequireMachinePathProtection(pathPolicy with { Entries = [.. pathPolicy.Entries, new(owner, 2, true)] }), "A foreign path-key writer was accepted.");
        Reject(() => MachineRegistryProtection.RequireMachinePathProtection(pathPolicy with { Entries = [.. pathPolicy.Entries, new(owner, 0x00010000, true)] }), "A foreign path-key deletion grant was accepted.");

        var row = new BootstrapKitAdmission.InstallationManifestFile("Cerebral-Setup.exe", 7, new string('a', 64));
        var manifest = new BootstrapKitAdmission.InstallationManifest("pegasus.cerebral.installation-kit", 1, "fixture-release", [row]);
        var parsed = BootstrapKitAdmission.ParseManifestEnvelope(Envelope(manifest));
        Check(parsed.ReleaseVersion == "fixture-release" && parsed.Files.SequenceEqual([row]),
            "Data-only manifest envelope did not preserve exact rows. This is parser evidence only.");
        var workerRow = new BootstrapKitAdmission.InstallationManifestFile("Cerebral-Worker-Setup.exe", 9, new string('b', 64));
        var mainEntry = new BootstrapKitAdmission.InstallationManifestEntryPoint("main", "Cerebral-Setup.exe");
        var workerEntry = new BootstrapKitAdmission.InstallationManifestEntryPoint("standalone-worker", "Cerebral-Worker-Setup.exe");
        var modern = new BootstrapKitAdmission.InstallationManifestV2("pegasus.cerebral.installation-kit", 2,
            "fixture-release", [row, workerRow], [mainEntry, workerEntry]);
        byte[] ModernEnvelope(BootstrapKitAdmission.InstallationManifestV2 value) =>
            Raw(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Check(BootstrapKitAdmission.ParseV2ManifestEnvelope(ModernEnvelope(modern))
            .Entrypoints.SequenceEqual([mainEntry, workerEntry]),
            "The closed v2 Worker entrypoint was not preserved as signed data. This is parser evidence only.");
        Reject(() => BootstrapKitAdmission.ParseV2ManifestEnvelope(Envelope(manifest)),
            "A v1 inventory granted standalone Worker installer authority.");
        Reject(() => BootstrapKitAdmission.ParseV2ManifestEnvelope(ModernEnvelope(modern with { Files = [row] })),
            "A Worker entrypoint without an exact inventory row was admitted.");
        Reject(() => BootstrapKitAdmission.ParseV2ManifestEnvelope(ModernEnvelope(modern with { Entrypoints = [workerEntry, mainEntry] })),
            "An ambiguous reordered entrypoint declaration was admitted.");
        Reject(() => BootstrapKitAdmission.ParseV2ManifestEnvelope(ModernEnvelope(modern with { Entrypoints = [mainEntry, mainEntry] })),
            "A duplicated installer role was admitted.");
        var modernJson = JsonSerializer.Serialize(modern, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Reject(() => BootstrapKitAdmission.ParseV2ManifestEnvelope(Raw(modernJson.Replace("\"entrypoints\":", "\"unknown\":true,\"entrypoints\":", StringComparison.Ordinal))),
            "An undeclared v2 authority field was admitted.");
        Reject(() => BootstrapKitAdmission.ParseV2ManifestEnvelope(Raw(modernJson.Replace("\"entrypoints\":", "\"entrypoints\":[],\"entrypoints\":", StringComparison.Ordinal))),
            "Repeated v2 entrypoints were admitted.");
        // Pure development-kit policy only. No native handoff, elevated token,
        // executable, kit root or unsigned installation is admitted here.
        var privateDevelopment = new RawSecurityDescriptor(
            "O:BAG:BAD:P(A;;GA;;;BA)(A;;GA;;;SY)(A;;GA;;;" + owner + ")");
        BootstrapKitAdmission.RequirePrivateDevelopmentSecurity(privateDevelopment, owner, requireProtected: true); checks++;
        Reject(() => BootstrapKitAdmission.RequirePrivateDevelopmentSecurity(new RawSecurityDescriptor(
            "O:BAG:BAD:P(A;;GA;;;BA)(A;;GA;;;WD)"), owner, requireProtected: true),
            "An unsigned development kit permitted a foreign reader or writer.");
        Reject(() => BootstrapKitAdmission.RequirePrivateDevelopmentSecurity(new RawSecurityDescriptor(
            "O:BAG:BAD:(A;;GA;;;BA)(A;;GA;;;SY)"), owner, requireProtected: true),
            "An inheritable development-kit ACL was treated as private.");
        Reject(() => BootstrapKitAdmission.RequirePrivateDevelopmentSecurity(new RawSecurityDescriptor(
            "O:WDG:WDD:P(A;;GA;;;BA)(A;;GA;;;SY)"), owner, requireProtected: true),
            "A foreign development-kit owner was admitted.");
        const string mainImage = @"C:\Fixture\Cerebral-Setup.exe";
        var developmentRequest = InstallerRequest.ParseOriginalCommandLine(
            mainImage + " /DEVELOPMENT=1 /S /D=C:\\Program Files\\Pegasus\\Cerebral", mainImage);
        Check(developmentRequest.UnsignedDevelopmentRequested &&
            developmentRequest.ToNsisRawTail() == @"/S /D=C:\Program Files\Pegasus\Cerebral",
            "The deliberate Main development choice was not consumed before the NSIS tail.");
        Check(developmentRequest.SelectUnsignedDevelopment(InstallerVerifierProfile.UnsignedDevelopment),
            "The explicit development verifier profile lost the one-launch request.");
        Reject(() => developmentRequest.SelectUnsignedDevelopment(InstallerVerifierProfile.SignedOnly),
            "The normal verifier profile admitted an unsigned development request.");
        var verification = InstallerRequest.ParseOriginalCommandLine(mainImage + " /VERIFY", mainImage);
        Check(verification.VerifyOnly && verification.ToNsisRawTail() == "/S /VERIFY" &&
            !verification.SelectUnsignedDevelopment(InstallerVerifierProfile.SignedOnly),
            "Desktop verification must use the exclusive signed verification route.");
        foreach (var suffix in new[] { " /S", " /PORTABLE", " /DEVELOPMENT=1", @" /D=C:\Fixture", " /VERIFY" })
            Reject(() => InstallerRequest.ParseOriginalCommandLine(mainImage + " /VERIFY" + suffix, mainImage),
                "Desktop verification accepted a second option.");
        var strictRequest = InstallerRequest.ParseOriginalCommandLine(mainImage + " /S", mainImage);
        Check(!strictRequest.UnsignedDevelopmentRequested &&
            !strictRequest.SelectUnsignedDevelopment(InstallerVerifierProfile.SignedOnly) &&
            !strictRequest.SelectUnsignedDevelopment(InstallerVerifierProfile.UnsignedDevelopment),
            "The default Main request enabled unsigned development admission.");
        Reject(() => InstallerRequest.ParseOriginalCommandLine(mainImage + " /DEVELOPMENT=0", mainImage),
            "An ambiguous development opt-out entered the unsigned policy.");
        Reject(() => InstallerRequest.ParseOriginalCommandLine(mainImage + " /DEVELOPMENT=1 /development=1", mainImage),
            "A duplicate unsigned development choice was admitted.");
        // Pure argument grammar only: no signed kit, pipe, child or Worker is opened.
        const string workerImage = @"C:\Fixture\Cerebral-Worker-Setup.exe";
        var workerRequest = WorkerInstallerRequest.ParseOriginalCommandLine(
            "\"" + workerImage + "\" /S /D=C:\\Program Files\\Pegasus\\Cerebral Worker", workerImage);
        Check(workerRequest.ToNsisRawTail() == @"/S /D=C:\Program Files\Pegasus\Cerebral Worker",
            "Standalone Worker silent setup lost the final unquoted directory path.");
        Check(WorkerInstallerRequest.ParseOriginalCommandLine("Cerebral-Worker-Setup.exe /S", workerImage)
            .ToNsisRawTail() == "/S", "The verified Worker's basename invocation was refused.");
        Check(WorkerInstallerRequest.ParseOriginalCommandLine(workerImage + " /VERIFY", workerImage)
            .ToNsisRawTail() == "/S /VERIFY", "Worker verification lost its fixed silent tail.");
        Reject(() => WorkerInstallerRequest.ParseOriginalCommandLine(workerImage + @" /VERIFY /D=C:\Fixture", workerImage),
            "Worker verification admitted a destination.");
        Reject(() => WorkerInstallerRequest.ParseOriginalCommandLine(workerImage + " /S /s", workerImage),
            "Duplicate standalone Worker switches were admitted.");
        Reject(() => WorkerInstallerRequest.ParseOriginalCommandLine(workerImage + " /UNKNOWN", workerImage),
            "An unknown standalone Worker switch was admitted.");
        Reject(() => WorkerInstallerRequest.ParseOriginalCommandLine(workerImage + " /TRUST=1", workerImage),
            "A main-setup-only option was admitted by the Worker.");
        Reject(() => WorkerInstallerRequest.ParseOriginalCommandLine(workerImage + " /DEVELOPMENT=1", workerImage),
            "The Main-only unsigned development option crossed into Worker setup.");
        Reject(() => WorkerInstallerRequest.ParseOriginalCommandLine(workerImage + " /PEGASUS_BOOTSTRAP_PIPE=fixture", workerImage),
            "A caller-supplied private guard selector was admitted.");
        Reject(() => WorkerInstallerRequest.ParseOriginalCommandLine(workerImage + @" /D=C:\Fixture\..\escape", workerImage),
            "A noncanonical Worker installation directory was admitted.");
        Reject(() => WorkerInstallerRequest.ParseOriginalCommandLine(@"C:\Fixture\Cerebral-Setup.exe /S", workerImage),
            "A foreign main-setup argv0 was admitted by the Worker.");
        // The same wire values must survive x86 signed IntPtr conversion. These
        // are pure width checks; no numeric value is admitted as a kernel handle.
        Check(NativeHandoff.ParseInheritedHandleBits("2147483648", 4) == 0x80000000UL &&
            NativeHandoff.UnsignedNativeHandleBits(int.MinValue, 4) == 0x80000000UL,
            "A valid x86 high-bit handle changed during decimal/IntPtr conversion.");
        Check(NativeHandoff.ParseInheritedHandleBits("4294967289", 4) == 0xFFFFFFF9UL &&
            NativeHandoff.UnsignedNativeHandleBits(unchecked((int)0xFFFFFFF9), 4) == 0xFFFFFFF9UL,
            "A valid x86 upper-bound handle changed during conversion.");
        Check(NativeHandoff.ParseInheritedHandleBits("2147483648", 8) == 0x80000000UL &&
            NativeHandoff.UnsignedNativeHandleBits(2147483648, 8) == 0x80000000UL,
            "An x64 verifier changed the x86 NSIS custody value.");
        foreach (var invalid in new[] { "0", "4294967290", "4294967294", "4294967295", "4294967296", "01", "-1" })
            Reject(() => NativeHandoff.ParseInheritedHandleBits(invalid, 4),
                "An invalid x86 handle boundary was admitted: " + invalid);
        foreach (var invalid in new[] { 0L, -1L, -2L, -6L, 2147483648L })
            Reject(() => NativeHandoff.UnsignedNativeHandleBits(invalid, 4),
                "A pseudo or non-sign-extended x86 handle was admitted: " + invalid);
        Reject(() => NativeHandoff.ParseInheritedHandleBits(ulong.MaxValue.ToString(), 8),
            "The x64 invalid-handle sentinel was admitted.");
        foreach (var path in new[] { "../escape", "/absolute", "a\\b", "x:stream", "folder/CON.txt", "folder/trailing.", "folder//empty" })
            Reject(() => BootstrapKitAdmission.ParseManifestEnvelope(Envelope(manifest with { Files = [row with { Path = path }] })),
                "Unsafe manifest path admitted: " + path);
        Reject(() => BootstrapKitAdmission.ParseManifestEnvelope(Envelope(manifest with { Files = [row, row with { Path = "cerebral-setup.EXE" }] })),
            "Case-colliding manifest files admitted.");
        Reject(() => BootstrapKitAdmission.ParseManifestEnvelope(Envelope(manifest with { Files = [row with { Bytes = -1 }] })), "Negative file extent admitted.");
        Reject(() => BootstrapKitAdmission.ParseManifestEnvelope(Envelope(manifest with { Files = [row with { Sha256 = new string('A', 64) }] })), "Noncanonical digest admitted.");
        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Reject(() => BootstrapKitAdmission.ParseManifestEnvelope(Raw(json.Replace("\"version\":1", "\"version\":1,\"version\":1", StringComparison.Ordinal))),
            "Repeated manifest property admitted.");
        Reject(() => BootstrapKitAdmission.ParseManifestEnvelope(Raw(json.Replace("\"version\":1", "\"version\":1,\"unknown\":true", StringComparison.Ordinal))),
            "Undeclared manifest property admitted.");
        Reject(() => BootstrapKitAdmission.ParseManifestEnvelope(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Envelope(manifest)) + "Write-Output anything\n")),
            "Executable envelope content admitted.");
        Reject(() => BootstrapKitAdmission.ParseManifestEnvelope(Envelope(manifest with { Files = [row with { Path = "installation-manifest.p7s" }] })),
            "The CMS sidecar was admitted as self-signed inventory.");
        Reject(() => BootstrapKitAdmission.VerifyDetachedSignature([1, 2], [], DateTimeOffset.UtcNow), "Empty CMS admitted.");
        Reject(() => BootstrapKitAdmission.VerifyDetachedSignature([1, 2], [0x30, 3, 1], DateTimeOffset.UtcNow), "Truncated CMS admitted.");
        Reject(() => BootstrapKitAdmission.VerifyDetachedSignature([1, 2], new byte[BootstrapKitAdmission.MaximumSignatureBytes + 1], DateTimeOffset.UtcNow), "Oversized CMS admitted.");
        // Ephemeral in-memory keys are fixture data; no certificate store or product
        // pin is replaced. This cannot produce a BootstrapQualified production lease.
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=First-run fixture root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var fixtureRoot = rootRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=First-run fixture publisher", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.3") }, true));
        using var issued = leafRequest.Create(fixtureRoot, now.AddHours(-1), now.AddHours(1), [1, 2, 3, 4]);
        using var fixturePublisher = issued.CopyWithPrivateKey(leafKey);
        var exactPayload = Encoding.UTF8.GetBytes("{\"fixture\":true}");
        var cms = new SignedCms(new ContentInfo(exactPayload), detached: true);
        var signer = new CmsSigner(fixturePublisher) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.EndCertOnly };
        signer.Certificates.Add(fixtureRoot); cms.ComputeSignature(signer, silent: true);
        var signed = cms.Encode();
        Reject(() => BootstrapKitAdmission.VerifyDetachedSignature(exactPayload, signed, now), "An arbitrary adjacent root/publisher replaced the fixed product pins.");
        Reject(() => BootstrapKitAdmission.VerifyDetachedSignature(Encoding.UTF8.GetBytes("{\"fixture\":false}"), signed, now), "CMS did not bind exact payload bytes.");
        Reject(() => BootstrapKitAdmission.VerifyDetachedSignature(exactPayload, [.. signed, 0], now), "Trailing CMS content was admitted.");
        Check(Enum.GetNames<BootstrapKitAdmissionState>().SequenceEqual(["BootstrapQualified", "UnsignedDevelopmentQualified"]),
            "The signed and unsigned development admissions lost their distinct states.");
        var unsignedSummary = new BootstrapKitAdmissionSummary(2, BootstrapKitAdmissionState.UnsignedDevelopmentQualified,
            "fixture-release", new string('a', 64), null, null, 2);
        Check(unsignedSummary.RootCertificateSha256 is null && unsignedSummary.PublisherCertificateSha256 is null &&
            unsignedSummary.State != BootstrapKitAdmissionState.BootstrapQualified,
            "An unsigned development parser fixture claimed a signed publisher.");
        return checks;
    }

    private static byte[] Envelope(BootstrapKitAdmission.InstallationManifest manifest) =>
        Raw(JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    private static byte[] Raw(string json) => Encoding.UTF8.GetBytes("# CEREBRAL_INSTALLATION_MANIFEST_V1:" +
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json)) + "\n");
}
