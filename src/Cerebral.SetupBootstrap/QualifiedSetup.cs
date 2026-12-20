using Cerebral.Desktop;
using System.Runtime.InteropServices;
using Pegasus.SetupBootstrap.Shared;

namespace Cerebral.SetupBootstrap;

/// <summary>
/// Source-only product adapter for the generic native v1 handoff. The pinned
/// detached signature admits the adjacent kit, including the native outer;
/// this joins file generations under the documented elevated-parent threat
/// boundary and makes no claim about arbitrary in-memory process bytes.
/// </summary>
internal sealed class QualifiedSetup : IInstallerSetup
{
#if CEREBRAL_UNSIGNED_DEVELOPMENT_VERIFIER
    private const InstallerVerifierProfile VerifierProfile = InstallerVerifierProfile.UnsignedDevelopment;
#else
    private const InstallerVerifierProfile VerifierProfile = InstallerVerifierProfile.SignedOnly;
#endif
    private readonly NativeHandoff handoff;
    private readonly BootstrapKitAdmission kit;
    private readonly EmbeddedBootstrapIdentity.HeldStageFiles stageFiles;
    private readonly bool standaloneWorker;

    private QualifiedSetup(NativeHandoff handoff, InstallerRequest request, BootstrapKitAdmission kit,
        EmbeddedBootstrapIdentity identity, EmbeddedBootstrapIdentity.HeldStageFiles stageFiles, bool standaloneWorker)
    {
        this.handoff = handoff;
        this.kit = kit;
        this.stageFiles = stageFiles;
        this.standaloneWorker = standaloneWorker;
        Request = request;
        Identity = identity;
    }

    internal InstallerRequest Request { get; }
    public string ToNsisRawTail() => standaloneWorker ? Request.ToStandaloneWorkerTail() : Request.ToNsisRawTail();
    internal EmbeddedBootstrapIdentity Identity { get; }
    internal string KitSourceRoot => kit.DirectoryPath;
    internal string StageRoot => handoff.StagePath;
    internal string InnerInstallerPath => Path.Combine(StageRoot, Identity.Inner.Name);
    internal uint NativeParentId => handoff.ParentProcessId;
    internal long NativeParentStartFileTime => handoff.ParentStartFileTime;
    internal string ManifestSha256 => kit.Summary.ManifestPayloadSha256;

    BootstrapProductRole IQualifiedBootstrapContext.Role => BootstrapProductRole.Cerebral;
    string IQualifiedBootstrapContext.KitSourceRoot => KitSourceRoot;
    string IQualifiedBootstrapContext.StageRoot => StageRoot;
    string IQualifiedBootstrapContext.InnerInstallerPath => InnerInstallerPath;
    string IQualifiedBootstrapContext.ManifestSha256 => ManifestSha256;
    long IQualifiedBootstrapContext.NativeParentStartFileTime => NativeParentStartFileTime;
    void IQualifiedBootstrapContext.RequireStillOwned() => RequireStillOwned();
    void IQualifiedBootstrapContext.WithBorrowedCustodyHandles(Action<SafeHandle> inspect) =>
        WithBorrowedCustodyHandles(inspect);

    internal static QualifiedSetup Open(string[] arguments) => OpenCore(arguments, standaloneWorker: false);
    internal static QualifiedSetup OpenWorker(string[] arguments) => OpenCore(arguments, standaloneWorker: true);

    private static QualifiedSetup OpenCore(string[] arguments, bool standaloneWorker)
    {
        var handoff = standaloneWorker ? NativeHandoff.Open(arguments, BootstrapProcessArchitecture.X86) :
            NativeHandoff.Open(arguments);
        BootstrapKitAdmission? kit = null;
        EmbeddedBootstrapIdentity.HeldStageFiles? stageFiles = null;
        try
        {
            var expectedName = standaloneWorker ? "Cerebral-Worker-Setup.exe" : "Cerebral-Setup.exe";
            if (!Path.GetFileName(handoff.ParentImagePath).Equals(expectedName, StringComparison.Ordinal))
                throw new InvalidDataException("The native parent is not the selected Cerebral installer.");
            var request = InstallerRequest.ParseOriginalCommandLine(handoff.OriginalCommandLine,
                handoff.ParentImagePath);
            if (standaloneWorker) _ = request.ToStandaloneWorkerTail();
            var unsignedDevelopment = request.SelectUnsignedDevelopment(VerifierProfile);
            kit = unsignedDevelopment ?
                BootstrapKitAdmission.OpenUnsignedDevelopmentMain(handoff.ParentImagePath) :
                standaloneWorker ? BootstrapKitAdmission.OpenStandaloneWorker(handoff.ParentImagePath) :
                BootstrapKitAdmission.Open(handoff.ParentImagePath);
            if (!kit.InstallerPath.Equals(handoff.ParentImagePath, StringComparison.OrdinalIgnoreCase) ||
                kit.Summary.State != (unsignedDevelopment ?
                    BootstrapKitAdmissionState.UnsignedDevelopmentQualified : BootstrapKitAdmissionState.BootstrapQualified))
                throw new InvalidDataException("The admitted kit does not bind the native bootstrap image.");
            if (request.VerifyOnly)
                kit.RequireSetupPayload(standaloneWorker);
            var identity = EmbeddedBootstrapIdentity.ReadResourceData(handoff, kit.InstallerPath,
                kit.Summary.ReleaseVersion, BootstrapProductRole.Cerebral);
            stageFiles = identity.HoldStageFiles(handoff);
            handoff.RequireStillOwned();
            return new QualifiedSetup(handoff, request, kit, identity, stageFiles, standaloneWorker);
        }
        catch
        {
            stageFiles?.Dispose();
            kit?.Dispose();
            handoff.Dispose();
            throw;
        }
    }

    internal void RequireStillOwned() => handoff.RequireStillOwned();

    internal void WithBorrowedCustodyHandles(Action<SafeHandle> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        handoff.RequireStillOwned();
        kit.WithRetainedCustodyHandles(handles =>
        {
            // This callback runs under the kit's one lifetime lock. Never let
            // borrowed source handles escape; duplicate the exact stage object
            // that native handed us, not a path-based substitute.
            foreach (var handle in handles) inspect(handle);
            inspect(stageFiles.Managed.SafeFileHandle);
            inspect(stageFiles.Inner.SafeFileHandle);
            inspect(handoff.StageDirectoryHandle);
            handoff.RequireStillOwned();
        });
    }

    public void Dispose()
    {
        stageFiles.Dispose();
        kit.Dispose();
        handoff.Dispose();
    }
}
