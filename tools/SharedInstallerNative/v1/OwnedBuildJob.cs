#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.InstallerBuild.Shared;

// Mechanical, build-only job ownership. This is not package admission or
// permission to execute. The enclosing owner must remain strongly reachable
// while state is unknown. This W derivative never requests termination and
// deliberately has no kill-on-close policy; host-crash custody is unqualified.
internal sealed class OwnedBuildJob : IDisposable
{
    private readonly SafeFileHandle job;
    private readonly Dictionary<uint, SafeProcessHandle> members = [];
    private bool terminal, disposed;
    private OwnedBuildJob(SafeFileHandle job) => this.job = job;

    internal static OwnedBuildJob Create()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) { var error = Marshal.GetLastWin32Error(); job.Dispose(); throw new Win32Exception(error); }
        try
        {
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0 } };
            var size = Marshal.SizeOf<ExtendedLimits>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(limits, buffer, false);
                if (!SetInformationJobObject(job, 9, buffer, checked((uint)size))) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return new(job);
        }
        catch { job.Dispose(); throw; }
    }

    // The native creation attribute borrows this exact job object; the owner
    // holds it throughout CreateProcess and never passes it to the child as a
    // standard or general inherited handle.
    internal SafeFileHandle CreationHandle { get { RequireLive(); return job; } }

    // Called only for a newly created, still-suspended exact child. Creation
    // requested this job atomically; no inherited-job fallback is accepted.
    internal void VerifyAssignment(SafeProcessHandle child)
    {
        RequireLive();
        if (!IsProcessInJob(child, job, out var assigned) || !assigned)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The exact suspended build child is not in the owned job.");
    }

    // Returns true only after two bounded job inventories and every previously
    // observed member handle show no live member. Incomplete observations throw
    // and must be reported Unknown, with this object and all custody retained.
    internal bool ObserveNoLiveMembers()
    {
        RequireLive();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var before = Inventory();
            foreach (var pair in members.ToArray())
            {
                var state = WaitForSingleObject(pair.Value, 0);
                if (state == 0) { members.Remove(pair.Key); pair.Value.Dispose(); }
                else if (state != 258) throw new IOException("A retained build member could not be observed.");
            }
            foreach (var pid in before)
            {
                if (members.ContainsKey(pid)) continue;
                if (members.Count >= 256) throw new IOException("The build job membership exceeds its observation bound.");
                var process = OpenProcess(0x00101000, false, pid);
                if (process.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error(); process.Dispose();
                    if (error == 87) continue;
                    throw new Win32Exception(error, "A build member could not be retained.");
                }
                if (!IsProcessInJob(process, job, out var assigned)) { var error = Marshal.GetLastWin32Error(); process.Dispose(); throw new Win32Exception(error); }
                if (!assigned) { process.Dispose(); continue; }
                members.Add(pid, process);
            }
            bool live = false;
            foreach (var process in members.Values)
            {
                var state = WaitForSingleObject(process, 0);
                if (state == 258) live = true;
                else if (state != 0) throw new IOException("A retained build member could not be observed.");
            }
            var after = Inventory();
            // Signaled processes can remain listed while the owner retains a
            // handle. A stable inventory plus their actual signals is decisive.
            if (after.All(before.Contains)) return !live;
        }
        throw new IOException("The build job membership did not stabilize.");
    }

    // No caller-supplied completion flag is accepted: inspect the retained
    // root, current job membership and actual drain tasks before release.
    internal int ConfirmTerminal(SafeProcessHandle root, Task stdoutDrain, Task stderrDrain)
    {
        RequireLive();
        if (WaitForSingleObject(root, 0) != 0 || !GetExitCodeProcess(root, out var code) ||
            !stdoutDrain.IsCompleted || !stderrDrain.IsCompleted || !ObserveNoLiveMembers())
            throw new IOException("The build process cohort is not confirmed terminal.");
        terminal = true;
        return unchecked((int)code);
    }

    // Used only when CreateProcess returned failure and no child handle exists.
    // The kernel job is still checked before it is released.
    internal void CloseEmptyBeforeDispatch()
    {
        RequireLive();
        if (!ObserveNoLiveMembers()) throw new IOException("The undispatched build job is not empty.");
        terminal = true;
        Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        if (!terminal) throw new InvalidOperationException("An active or unknown build job must remain retained.");
        disposed = true;
        var errors = new List<Exception>();
        foreach (var member in members.Values) try { member.Dispose(); } catch (Exception error) { errors.Add(error); }
        members.Clear();
        try { job.Dispose(); } catch (Exception error) { errors.Add(error); }
        if (errors.Count != 0) throw new AggregateException("Terminal build job release failed; all closes were attempted.", errors);
    }

    private uint[] Inventory()
    {
        const int capacity = 256;
        int size = checked(8 + capacity * IntPtr.Size);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(job, 3, buffer, checked((uint)size), out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The build job inventory is incomplete.");
            int assigned = Marshal.ReadInt32(buffer), count = Marshal.ReadInt32(buffer, 4);
            if (assigned < 0 || count < 0 || count > capacity || count < assigned)
                throw new IOException("The build job inventory is truncated.");
            var ids = new uint[count];
            for (int i = 0; i < count; i++) ids[i] = checked((uint)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size).ToInt64());
            return ids;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private void RequireLive() { ObjectDisposedException.ThrowIf(disposed, this); }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits { internal long PerProcessTime, PerJobTime; internal uint Flags; internal UIntPtr MinimumWorkingSet, MaximumWorkingSet; internal uint ActiveProcessLimit; internal UIntPtr Affinity; internal uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { internal ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits { internal BasicLimits Basic; internal IoCounters Io; internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, IntPtr data, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, IntPtr data, uint length, out uint returned);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}
