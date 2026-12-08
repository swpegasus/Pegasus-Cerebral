using System.Runtime.InteropServices;

namespace Pegasus.SetupBootstrap.Shared;

internal enum BootstrapProductRole : ushort
{
    Cortex = 1,
    Cerebral = 2
}

/// <summary>
/// A product-owned, already-admitted kit and owner lease. These fields are
/// coordinates and retained handles, never a substitute for product signature,
/// manifest, installer-argument or package policy. Only the product adapter
/// may implement this internal contract.
/// </summary>
internal interface IQualifiedBootstrapContext
{
    BootstrapProductRole Role { get; }
    string KitSourceRoot { get; }
    string StageRoot { get; }
    string InnerInstallerPath { get; }
    string ManifestSha256 { get; }
    long NativeParentStartFileTime { get; }
    void RequireStillOwned();
    void WithBorrowedCustodyHandles(Action<SafeHandle> inspect);
}
