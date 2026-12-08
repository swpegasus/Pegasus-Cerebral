using Pegasus.SetupBootstrap.Shared;
using System.Runtime.InteropServices;

namespace Cerebral.SetupBootstrap;

/// <summary>The Worker executable has one fixed v2 signed entrypoint. It can
/// reuse Cerebral product identity and custody, but cannot select the main
/// installer or broaden its public NSIS options.</summary>
internal sealed class WorkerQualifiedSetup : IInstallerSetup
{
    private readonly QualifiedSetup admitted;
    private readonly WorkerInstallerRequest request;

    private WorkerQualifiedSetup(QualifiedSetup admitted, WorkerInstallerRequest request)
    {
        this.admitted = admitted;
        this.request = request;
    }

    internal static WorkerQualifiedSetup Open(string[] arguments)
    {
        var admitted = QualifiedSetup.OpenWorker(arguments);
        try { return new WorkerQualifiedSetup(admitted, WorkerInstallerRequest.FromParsed(admitted.Request)); }
        catch { admitted.Dispose(); throw; }
    }

    public string ToNsisRawTail() => request.ToNsisRawTail();
    private IQualifiedBootstrapContext Context => admitted;
    BootstrapProductRole IQualifiedBootstrapContext.Role => Context.Role;
    string IQualifiedBootstrapContext.KitSourceRoot => Context.KitSourceRoot;
    string IQualifiedBootstrapContext.StageRoot => Context.StageRoot;
    string IQualifiedBootstrapContext.InnerInstallerPath => Context.InnerInstallerPath;
    string IQualifiedBootstrapContext.ManifestSha256 => Context.ManifestSha256;
    long IQualifiedBootstrapContext.NativeParentStartFileTime => Context.NativeParentStartFileTime;
    void IQualifiedBootstrapContext.RequireStillOwned() => Context.RequireStillOwned();
    void IQualifiedBootstrapContext.WithBorrowedCustodyHandles(Action<SafeHandle> inspect) =>
        Context.WithBorrowedCustodyHandles(inspect);
    public void Dispose() => admitted.Dispose();
}
