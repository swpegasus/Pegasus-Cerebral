using System.Diagnostics;
using Pegasus.SetupBootstrap.Shared;

namespace Cerebral.SetupBootstrap;

internal interface IInstallerSetup : IQualifiedBootstrapContext, IDisposable
{
    string ToNsisRawTail();
}

/// <summary>The two fixed Cerebral entrypoints share one original-child lifetime.
/// The caller supplies a product-owned, exact-entry admission factory, never a
/// command-line flavor or source path chosen by the installer caller.</summary>
internal static class InstallerCoordinator
{
    private const int AdmissionRefused = 2;
    private const int PostDispatchUncertain = 3;

    internal static int Run(string[] arguments, Func<string[], IInstallerSetup> admit)
    {
        IInstallerSetup? setup = null;
        BootstrapControlPipe? control = null;
        Process? inner = null;
        ProcessStartInfo? start = null;
        var associated = false;
        var observed = false;
        string publicTail;
        try
        {
            try
            {
                setup = admit(arguments);
                control = BootstrapControlPipe.Create();
                setup.RequireStillOwned();
                publicTail = setup.ToNsisRawTail();
                var privateSelector = "/PEGASUS_BOOTSTRAP_PIPE=" + control.Name;
                start = new ProcessStartInfo
                {
                    FileName = setup.InnerInstallerPath,
                    WorkingDirectory = setup.StageRoot,
                    UseShellExecute = false,
                    Arguments = publicTail.Length == 0 ? privateSelector : privateSelector + " " + publicTail
                };
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Console.Error.WriteLine("Cerebral Setup admission refused before inner dispatch.");
                return AdmissionRefused;
            }

            // One direct CreateProcess attempt, with no redirections, alternate
            // credentials, shell resolution, events or substitute child path.
            inner = new Process { StartInfo = start!, EnableRaisingEvents = false };
            try
            {
                if (!inner.Start()) throw new InvalidOperationException("The inner installer did not start.");
                associated = true;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                associated = HasAssociatedHandle(inner);
                if (associated)
                {
                    _ = OriginalChildLifetime.Wait(inner);
                    observed = true;
                    Console.Error.WriteLine("Cerebral Setup could not confirm the launched inner installer.");
                    return PostDispatchUncertain;
                }
                Console.Error.WriteLine("Cerebral Setup admission refused before inner dispatch.");
                return AdmissionRefused;
            }

            // A successful launch is a one-way boundary: retain the exact kit
            // and wait for this child even if private guard admission fails.
            using var cancellation = new CancellationTokenSource();
            Task guard;
            try { guard = control!.AdmitAndSendAsync(inner, setup!, cancellation.Token); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { guard = Task.FromException(error); }

            var childExit = OriginalChildLifetime.Wait(inner);
            observed = true;
            if (!guard.IsCompleted) cancellation.Cancel();
            try
            {
                guard.GetAwaiter().GetResult();
                setup!.RequireStillOwned();
                if (publicTail == "/S /VERIFY")
                    return childExit == 774 ? 0 : PostDispatchUncertain;
                return childExit;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Console.Error.WriteLine("Cerebral Setup could not confirm the private inner admission.");
                return PostDispatchUncertain;
            }
        }
        finally
        {
            if (inner is not null)
            {
                if (associated && !observed) _ = OriginalChildLifetime.Wait(inner);
                inner.Dispose();
            }
            control?.Dispose();
            setup?.Dispose();
        }
    }

    private static bool HasAssociatedHandle(Process process)
    {
        try { return !process.SafeHandle.IsInvalid && !process.SafeHandle.IsClosed; }
        catch (InvalidOperationException) { return false; }
    }
}
