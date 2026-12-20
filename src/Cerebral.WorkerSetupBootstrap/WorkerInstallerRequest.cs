namespace Cerebral.SetupBootstrap;

/// <summary>Standalone Worker supports an exclusive signed verification request,
/// or silent mode and a final directory. The shared Cerebral parser supplies the
/// bounded Windows argv0/path grammar; this type closes the Worker option set.</summary>
internal sealed class WorkerInstallerRequest
{
    private readonly string rawTail;

    private WorkerInstallerRequest(InstallerRequest parsed) => rawTail = parsed.ToStandaloneWorkerTail();

    internal static WorkerInstallerRequest ParseOriginalCommandLine(string commandLine, string expectedImage) =>
        new(InstallerRequest.ParseOriginalCommandLine(commandLine, expectedImage));

    internal static WorkerInstallerRequest FromParsed(InstallerRequest parsed) => new(parsed);

    internal string ToNsisRawTail() => rawTail;
}
