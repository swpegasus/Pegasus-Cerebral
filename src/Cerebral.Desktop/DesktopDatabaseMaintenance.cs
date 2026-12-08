using System.Diagnostics;
using System.Security.Principal;

namespace Cerebral.Desktop;

public sealed class DesktopDatabaseMaintenanceBusyException(string message) : InvalidOperationException(message);

/// <summary>Desktop admission gate, held across an owner-requested offline database handoff.
/// This does not publish an application owner or replace Worker/data-root leases.</summary>
public sealed class DesktopDatabaseMaintenance : IDisposable
{
    private readonly Mutex gate;
    private bool disposed;

    private DesktopDatabaseMaintenance(Mutex gate) => this.gate = gate;

    public static DesktopDatabaseMaintenance Acquire()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Desktop database maintenance requires Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException("The desktop owner identity is unavailable.");
        using var process = Process.GetCurrentProcess();
        var mutex = new Mutex(false, $"Local\\Pegasus.Cerebral.DatabaseMaintenance.{sid}.{process.SessionId}");
        try
        {
            bool entered;
            try { entered = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { entered = true; }
            if (!entered) throw new DesktopDatabaseMaintenanceBusyException("Cerebral is changing its database location. Wait for Configuration to reopen before starting another window.");
            return new(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }

    // Mutex ownership stays on the calling thread. The private helper runs synchronously
    // on its bootstrap thread until selection has a known outcome.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        gate.ReleaseMutex(); gate.Dispose();
    }
}
