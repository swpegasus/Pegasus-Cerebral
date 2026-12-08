using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Text;
using Cerebral.Tools;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Worker.Tests;

/// <summary>Opt-in Windows process/job controls using only this test executable and its
/// original harmless children. No Worker host, GPU, installed state or foreign PID discovery.</summary>
internal static class WorkerLifetimeJobChecks
{
    private static readonly List<Process> childReferences = [];
    private static ManagedProcess? nestedReference;

    internal static async Task<int> RunAsync(string parent)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        RequireDirectory(parent);
        var root = Path.Combine(parent, "worker-lifetime-job-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        var nativeChecks = 0;
        var managedChecks = 0;
        void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException("Worker lifetime job control failed: " + label);
            checks++;
        }
        // This neighbor is an original child of the controller, outside each test host's job.
        var neighbor = OwnedChild.Start("leaf", root, safety: false);
        var failures = new List<Exception>();
        try
        {
            await neighbor.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            foreach (var mode in new[] { "normal", "force", "nested", "gap" })
            {
                await WithOwnedAsync(OwnedChild.Start(mode, root, safety: true), async host =>
                {
                    await host.Boot.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    host.Admit();
                    await host.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    var children = host.CaptureDescendants();
                    try
                    {
                        Check(children.Count == (mode == "nested" ? 2 : 1), mode + " exact owned child count");
                        Check(children.All(x => !x.Exited), mode + " children live before the exit effect");
                        if (mode == "normal")
                        {
                            await host.Process.StandardInput.WriteLineAsync("exit");
                            await host.Process.StandardInput.FlushAsync();
                        }
                        else host.Process.Kill(entireProcessTree: false); // ONLY this original parent.
                        await host.SettleAsync();
                        Check(host.Process.HasExited && (mode != "normal" || host.Process.ExitCode == 0),
                            mode + " actual original parent exit; normal return is zero");
                        Check(children.All(x => x.WaitForExit(5000)), mode + " every recorded descendant exits before safety-job cleanup");
                        Check(host.OutputEof && host.ErrorEof && !host.Overflow, mode + " both actual reader EOFs without overflow");
                        Check(!neighbor.Process.HasExited, mode + " unrelated original neighbor survives");
                    }
                    finally { foreach (var child in children) child.Dispose(); }
                });
            }

            nativeChecks = checks;
            // Deterministic managed refusal of an unassigned fake candidate. This is NOT
            // an assertion that one particular enclosing Windows job must refuse nesting.
            using var candidate = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
            var assignmentCalls = 0;
            var sawOriginalOpenCandidate = false;
            var refused = false;
            var childDispatchReached = false;
            try
            {
                _ = ManagedProcess.RequireWorkerLifetimeAssignment(candidate, actual =>
                {
                    assignmentCalls++;
                    sawOriginalOpenCandidate = ReferenceEquals(actual, candidate) && !actual.IsClosed;
                    return false;
                });
                childDispatchReached = true;
            }
            catch (InvalidOperationException) { refused = true; }
            Check(assignmentCalls == 1, "managed refusal invokes assignment once");
            Check(sawOriginalOpenCandidate, "managed refusal uses the original unassigned candidate");
            Check(refused && !childDispatchReached, "managed refusal cannot dispatch a child");
            Check(candidate.IsClosed, "managed refusal disposes the unassigned candidate");
            managedChecks = checks - nativeChecks;
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            // Every original child scope is settled before the task-owned empty directory goes.
            try { await neighbor.DisposeAsync(); }
            catch (Exception error) { failures.Add(error); }
            try { RequireDirectory(root); Directory.Delete(root, recursive: false); }
            catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count != 0) throw new AggregateException("Owned lifetime-job controls failed.", failures);
        Console.WriteLine($"Worker lifetime job: PASS {checks} (actual harmless owned Windows children/jobs {nativeChecks}; managed assignment-refusal controls {managedChecks}; no Worker host, GPU, model, installed or global-process proof).");
        return checks;
    }

    private static async Task WithOwnedAsync(OwnedChild child, Func<OwnedChild, Task> body)
    {
        Exception? failure = null;
        try { await body(child); }
        catch (Exception error) { failure = error; }
        try { await child.DisposeAsync(); }
        catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal static async Task<int> RunChildAsync(string mode, string root)
    {
        if (!OperatingSystem.IsWindows() || mode is not ("normal" or "force" or "nested" or "gap" or "branch" or "leaf")) return 2;
        RequireDirectory(root);
        if (!Path.GetFileName(root).StartsWith("worker-lifetime-job-", StringComparison.Ordinal)) return 2;
        if (mode == "leaf")
        {
            Console.WriteLine("READY"); Console.Out.Flush();
            await Task.Delay(Timeout.InfiniteTimeSpan); // Intentionally survives stdin EOF.
            return 2;
        }
        if (mode == "branch")
        {
            var leaf = StartDirect("leaf", root); childReferences.Add(leaf);
            await RequireReadyAsync(leaf);
            WriteChild(leaf);
            Console.WriteLine("READY"); Console.Out.Flush();
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 2;
        }
        Console.WriteLine("BOOT"); Console.Out.Flush();
        if (await Console.In.ReadLineAsync() != "admit") return 2;
        ManagedProcess.EstablishCurrentWorkerLifetimeJob();
        ManagedProcess.EstablishCurrentWorkerLifetimeJob(); // Idempotent, no replacement job.
        Process direct;
        if (mode == "nested")
        {
            var start = SelfStart("branch", root);
            nestedReference = ManagedProcess.Start(start.FileName, start.ArgumentList, root);
            direct = nestedReference.Process;
        }
        else
        {
            // In gap mode this is the exact start-before-inner-job-assignment interval.
            // Only the current Worker's already established lifetime job contains the child.
            direct = StartDirect("leaf", root); childReferences.Add(direct);
        }
        await RequireReadyAsync(direct, relayChildren: mode == "nested");
        WriteChild(direct);
        Console.WriteLine("READY"); Console.Out.Flush();
        if (mode == "normal") return await Console.In.ReadLineAsync() == "exit" ? 0 : 2;
        await Task.Delay(Timeout.InfiniteTimeSpan); // No per-child Dispose can mask outer-job behavior.
        return 2;
    }

    private static void WriteChild(Process child)
    {
        Console.WriteLine($"CHILD {child.Id.ToString(CultureInfo.InvariantCulture)} {child.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)}");
        Console.Out.Flush();
    }
    private static async Task RequireReadyAsync(Process child, bool relayChildren = false)
    {
        while (true)
        {
            var line = await child.StandardOutput.ReadLineAsync();
            if (line == "READY") return;
            if (line is null || line.Length > 256 || !relayChildren || !line.StartsWith("CHILD ", StringComparison.Ordinal))
                throw new InvalidDataException("Owned child readiness was not observed.");
            Console.WriteLine(line); Console.Out.Flush();
        }
    }

    private static ProcessStartInfo SelfStart(string mode, string root)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No test host executable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(WorkerLifetimeJobChecks).Assembly.Location);
        start.ArgumentList.Add("--worker-lifetime-owned-child");
        start.ArgumentList.Add(mode); start.ArgumentList.Add(root);
        return start;
    }
    private static Process StartDirect(string mode, string root)
    {
        var process = new Process { StartInfo = SelfStart(mode, root) };
        try { if (!process.Start()) throw new IOException("Owned test child did not start."); return process; }
        catch { process.Dispose(); throw; }
    }
    private static void RequireDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new ArgumentException("An existing absolute owned fixture directory is required.");
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Owned fixture directories cannot be linked.");
    }

    private sealed class OwnedChild : IAsyncDisposable
    {
        internal Process Process { get; }
        internal TaskCompletionSource Boot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task output, error;
        private readonly SafeFileHandle? safety;
        private readonly List<(int Pid, long Birth)> descendants = [];
        private int disposed;
        internal bool OutputEof { get; private set; }
        internal bool ErrorEof { get; private set; }
        internal bool Overflow { get; private set; }
        internal bool Refused { get; private set; }
        internal int DescendantCount { get { lock (descendants) return descendants.Count; } }

        private OwnedChild(Process process, SafeFileHandle? safety)
        {
            Process = process; this.safety = safety;
            output = DrainAsync(process.StandardOutput, true);
            error = DrainAsync(process.StandardError, false);
        }
        internal static OwnedChild Start(string mode, string root, bool safety)
        {
            // Prepare cleanup before start; child cannot spawn until this controller says admit.
            var job = safety ? CreateSafetyJob() : null;
            Process? process = null;
            try
            {
                process = StartDirect(mode, root);
                if (job is not null && !AssignProcessToJobObject(job, process.Handle))
                    throw new InvalidOperationException("Owned safety job assignment failed.");
                return new(process, job);
            }
            catch
            {
                job?.Dispose();
                if (process is not null)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: false);
                    process.WaitForExit(); process.Dispose();
                }
                throw;
            }
        }
        internal void Admit() { Process.StandardInput.WriteLine("admit"); Process.StandardInput.Flush(); }

        private async Task DrainAsync(StreamReader reader, bool stdout)
        {
            var retained = new StringBuilder();
            var buffer = new char[1024]; var total = 0L;
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory()); // Never cancel a live drain.
                if (count == 0) { if (stdout) OutputEof = true; else ErrorEof = true; return; }
                total += count;
                if (total > 65536) Overflow = true;
                if (!stdout) continue;
                foreach (var value in buffer.AsSpan(0, count).ToArray())
                {
                    if (value == '\n')
                    {
                        if (retained.Length <= 256) Header(retained.ToString().TrimEnd('\r'));
                        retained.Clear();
                    }
                    else if (retained.Length < 257) retained.Append(value);
                }
            }
        }
        private void Header(string line)
        {
            if (line == "BOOT") Boot.TrySetResult();
            else if (line == "READY") Ready.TrySetResult();
            else if (line == "REFUSED") Refused = true;
            else if (line.StartsWith("CHILD ", StringComparison.Ordinal))
            {
                var fields = line.Split(' ');
                if (fields.Length != 3 || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
                    !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var birth) || birth <= 0)
                    throw new InvalidDataException("Invalid owned child identity header.");
                lock (descendants)
                {
                    if (descendants.Count >= 2 || descendants.Any(x => x.Pid == pid))
                        throw new InvalidDataException("Unexpected owned child identity count.");
                    descendants.Add((pid, birth));
                }
            }
        }
        internal List<OriginalChild> CaptureDescendants()
        {
            var result = new List<OriginalChild>();
            try
            {
                lock (descendants)
                    foreach (var child in descendants) result.Add(new(child.Pid, child.Birth));
                return result;
            }
            catch { foreach (var item in result) item.Dispose(); throw; }
        }
        internal async Task SettleAsync()
        {
            await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(15));
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try
            {
                safety?.Dispose(); // Test safety cleanup occurs AFTER observations, never proves them.
                if (!Process.HasExited) Process.Kill(entireProcessTree: false);
                await Process.WaitForExitAsync();
                await Task.WhenAll(output, error); // Fault is terminal failure, never EOF success.
            }
            finally { Process.Dispose(); }
        }
    }

    private sealed class OriginalChild : IDisposable
    {
        private readonly SafeProcessHandle handle;
        internal OriginalChild(int pid, long birth)
        {
            handle = OpenProcess(0x00101000, false, pid);
            try
            {
                if (handle.IsInvalid || GetProcessId(handle) != (uint)pid ||
                    !GetProcessTimes(handle, out var created, out _, out _, out _) || DateTime.FromFileTimeUtc(created).Ticks != birth ||
                    WaitForSingleObject(handle, 0) != 0x102)
                    throw new InvalidOperationException("Owned descendant identity was not retained live.");
                var image = new StringBuilder(32768); var size = (uint)image.Capacity;
                if (!QueryFullProcessImageName(handle, 0, image, ref size) ||
                    !image.ToString().Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Owned descendant image differs from the test host.");
            }
            catch { handle.Dispose(); throw; }
        }
        internal bool Exited => WaitForSingleObject(handle, 0) == 0;
        internal bool WaitForExit(uint milliseconds) => WaitForSingleObject(handle, milliseconds) == 0;
        public void Dispose() => handle.Dispose();
    }

    private static SafeFileHandle CreateSafetyJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var limits = new JobLimits { Basic = new BasicLimits { LimitFlags = 0x2000 } };
        try
        {
            if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>()))
                throw new InvalidOperationException("Cannot create owned fixture safety job.");
            return job;
        }
        catch { job.Dispose(); throw; }
    }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits { public long PerProcessUserTime, PerJobUserTime; public uint LimitFlags; public UIntPtr MinWorkingSet, MaxWorkingSet; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct JobLimits { public BasicLimits Basic; public IoCounters Io; public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits limits, uint size);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
    [DllImport("kernel32.dll")] private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref uint size);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
