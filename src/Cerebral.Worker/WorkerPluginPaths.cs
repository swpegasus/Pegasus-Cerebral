using Cerebral.Core;

namespace Cerebral.Worker;

/// <summary>Selects bundled service code from the current admitted payload layout.</summary>
internal static class WorkerPluginPaths
{
    internal sealed record Repositories(string Primary, string? Fallback);

    // Only the already admitted installed-user composition may select user-writable
    // service code. Privileged, source/recovery and portable compositions retain
    // their original single machine/explicit root.
    internal static Repositories ResolveServiceRepositories(string? explicitPath, bool localRun,
        bool installedPipe, bool groupedPortable, string installDirectory, string workerBaseDirectory,
        InstalledUserWorkerBinding? installedUserEnrollment)
    {
        if (installedUserEnrollment is null)
            return new(ResolveServiceRoot(explicitPath, localRun, installedPipe, groupedPortable,
                installDirectory, workerBaseDirectory), null);
        InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
        installedUserEnrollment.Validate();
        if (installedPipe || groupedPortable || explicitPath is not null)
            throw new UnauthorizedAccessException("The ordinary component repository requires the admitted installed-user mode.");
        var primary = Path.Combine(installedUserEnrollment.DataDirectory, "Plugins", "Service");
        var fallback = Path.Combine(installDirectory, "Plugins", "Service");
        if (InstalledWorkerBinding.PathEquals(primary, fallback, true))
            throw new UnauthorizedAccessException("The ordinary and machine service repositories must remain distinct.");
        return new(primary, fallback);
    }

    internal static string ResolveServiceRoot(string? explicitPath, bool localRun, bool installedPipe,
        bool groupedPortable, string installDirectory, string workerBaseDirectory)
    {
        if (explicitPath is not null)
        {
            if (!localRun || !Path.IsPathFullyQualified(explicitPath))
                throw new ArgumentException("An explicit service plugin folder requires --local-run and an absolute path.");
            return explicitPath;
        }

        var root = installedPipe || groupedPortable ? installDirectory : workerBaseDirectory;
        return Path.Combine(root, "Plugins", "Service");
    }
}
