using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pegasus.SetupBootstrap.Shared;

/// <summary>Observes one already-started inner installer. Never retries or terminates it.</summary>
internal static class OriginalChildLifetime
{
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;

    internal static int Wait(Process original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var observationFailed = false;
        while (true)
        {
            // The process object remains the same even if a PID is reused. Retain
            // every admitted kit/stage file in the caller while this loop runs.
            var result = WaitForSingleObject(original.SafeHandle, 1000);
            if (result == WaitObject0) break;
            if (result == WaitTimeout) continue;
            observationFailed = true;
            Thread.Sleep(1000);
        }

        if (observationFailed) return 3;
        try { return original.ExitCode; }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        { return 3; }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(System.Runtime.InteropServices.SafeHandle process, uint milliseconds);
}
