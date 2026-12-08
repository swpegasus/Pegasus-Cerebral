using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Cerebral.Core;

namespace Cerebral.Worker;

public static partial class HardwareProbe
{
    private static readonly object CpuGate = new();
    private static ulong previousIdle;
    private static ulong previousKernel;
    private static ulong previousUser;

    public static async Task<ResourceInfo> ReadAsync(CancellationToken token = default)
    {
        var gpus = new List<GpuInfo>();
        long? available = null; long? physicalTotal = null;
        if (OperatingSystem.IsWindows())
        {
            var info = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref info)) { available = (long)(info.AvailablePhysical / 1024 / 1024); physicalTotal = (long)(info.TotalPhysical / 1024 / 1024); }
        }
        else if (File.Exists("/proc/meminfo"))
        {
            var lines = await File.ReadAllLinesAsync("/proc/meminfo", token);
            var line = lines.FirstOrDefault(x => x.StartsWith("MemAvailable:"));
            if (long.TryParse(line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1), out var kb)) available = kb / 1024;
            var totalLine = lines.FirstOrDefault(x => x.StartsWith("MemTotal:"));
            if (long.TryParse(totalLine?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1), out var totalKb)) physicalTotal = totalKb / 1024;
        }
        try
        {
            var result = await RunNvidiaQueryAsync(NvidiaQuery.Inventory, token).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new IOException(result.Error.Text[..Math.Min(result.Error.Text.Length, 400)]);
            gpus.AddRange(ParseGpuInventory(result.Output.Text, physicalTotal, available));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested) { gpus.Add(new("GPU probe unavailable", null, null, false, ex.Message)); }
        return new(Environment.WorkingSet / 1024 / 1024, available, gpus)
        {
            SystemTotalMb = physicalTotal,
            CpuUtilizationPercent = ReadCpuUtilization()
        };
    }

    public static async Task<long?> ReadGpuProcessMemoryMbAsync(IReadOnlySet<int> processIds,
        CancellationToken token = default) => (await ReadGpuProcessMemoryAsync(processIds, token)).UsedMb;

    internal static async Task<GpuProcessMemoryProbe> ReadGpuProcessMemoryAsync(IReadOnlySet<int> processIds,
        CancellationToken token = default)
    {
        try
        {
            Queries.RequireOpen();
            if (processIds.Count == 0) return new(0, null);
            var result = await RunNvidiaQueryAsync(NvidiaQuery.ProcessMemory, token).ConfigureAwait(false);
            if (result.ExitCode != 0)
                return new(null, BoundProbeError(result.Error.Text, "The NVIDIA process-memory probe failed."));
            return ParseGpuProcessMemory(result.Output.Text, processIds);
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return new(null, BoundProbeError(error.Message, "Per-process GPU memory is unavailable."));
        }
    }


    private enum NvidiaQuery { Inventory, ProcessMemory }
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    internal const int MaximumProbeCharacters = 65_536;

    internal sealed record ProbeDrain(string Text, bool EndOfStream, bool Overflow, Exception? Failure);
    internal sealed record OwnedQueryResult(int ExitCode, ProbeDrain Output, ProbeDrain Error);

    private static readonly OwnedQueryLifetime Queries = new();

    // ApplicationStopping closes admission synchronously. The retained completion is awaited
    // again without a host deadline in Program's final cleanup, including failed startup.
    internal static void RequestShutdown() => _ = Queries.CloseAndDrainAsync();
    internal static Task CloseAndDrainAsync() => Queries.CloseAndDrainAsync();

    private static Task<OwnedQueryResult> RunNvidiaQueryAsync(NvidiaQuery query, CancellationToken token) =>
        Queries.RunAsync(queryToken =>
        {
            // Reservation precedes even Process construction, not just Start.
            var start = new ProcessStartInfo("nvidia-smi")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            start.ArgumentList.Add(query switch
            {
                NvidiaQuery.Inventory => "--query-gpu=name,memory.total,memory.used,memory.free,utilization.gpu",
                NvidiaQuery.ProcessMemory => "--query-compute-apps=pid,used_gpu_memory",
                _ => throw new ArgumentOutOfRangeException(nameof(query))
            });
            start.ArgumentList.Add("--format=csv,noheader,nounits");
            return ExecuteAndDisposeOwnedQueryAsync(new Process { StartInfo = start }, ProbeTimeout, queryToken, token);
        }, token);

    /// <summary>The fixed query wrapper; the internal unstarted-Process seam also serves friend tests.</summary>
    internal static async Task<OwnedQueryResult> ExecuteAndDisposeOwnedQueryAsync(Process process,
        TimeSpan timeout, CancellationToken queryToken, CancellationToken callerToken)
    {
        OwnedQueryResult? result = null;
        Exception? primary = null;
        var cleanup = new List<Exception>();
        try
        {
            result = await ExecuteOwnedQueryAsync(process, timeout, queryToken).ConfigureAwait(false);
            // Never parse a prefix as a complete inventory or a false zero process measurement.
            if (result.Output.Overflow || result.Error.Overflow)
                throw new IOException("GPU probe output exceeded its bounded capture.");
        }
        catch (Exception error) { primary = error; }
        // The core returns/throws only before start or after the original exit and both readers settle.
        try { process.Dispose(); } catch (Exception error) { cleanup.Add(error); }
        ThrowProbeFailure(primary, cleanup, callerToken);
        return result!;
    }

    /// <summary>Process-local admission and terminal-task ownership, not a process census.</summary>
    internal sealed class OwnedQueryLifetime
    {
        private sealed class Entry
        {
            internal readonly TaskCompletionSource<OwnedQueryResult> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task? Observer;
        }

        private readonly object gate = new();
        private readonly HashSet<Entry> active = [];
        private readonly CancellationTokenSource shutdown = new();
        private readonly TaskCompletionSource retired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool closing;
        private Task? shutdownWork;

        internal void RequireOpen()
        {
            lock (gate)
                if (closing) throw new IOException("GPU probe admission is closed for Worker shutdown.");
        }

        internal Task<OwnedQueryResult> RunAsync(Func<CancellationToken, Task<OwnedQueryResult>> operation,
            CancellationToken caller)
        {
            ArgumentNullException.ThrowIfNull(operation);
            caller.ThrowIfCancellationRequested();
            var entry = new Entry();
            lock (gate)
            {
                if (closing) throw new IOException("GPU probe admission is closed for Worker shutdown.");
                active.Add(entry);
            }
            // A close between registration and task publication still owns this entry. The
            // production factory only constructs one new query process and returns its task.
            entry.Observer = ObserveAsync(entry, operation, caller);
            return entry.Reply.Task;
        }

        private async Task ObserveAsync(Entry entry, Func<CancellationToken, Task<OwnedQueryResult>> operation,
            CancellationToken caller)
        {
            CancellationTokenSource? linked = null;
            OwnedQueryResult? result = null;
            Exception? primary = null;
            var cleanup = new List<Exception>();
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(caller, shutdown.Token);
                var originalTask = operation(linked.Token) ?? throw new InvalidOperationException("A GPU query returned no owned task.");
                // This await observes the actual wrapper task terminal AFTER its same-process
                // settlement and Dispose attempt. A disconnected caller does not own this await.
                result = await originalTask.ConfigureAwait(false);
            }
            catch (Exception error) { primary = error; }
            try { linked?.Dispose(); } catch (Exception error) { cleanup.Add(error); }
            try
            {
                ThrowProbeFailure(primary, cleanup, caller);
                entry.Reply.TrySetResult(result!);
            }
            catch (Exception error) { entry.Reply.TrySetException(error); }
            finally
            {
                lock (gate)
                {
                    active.Remove(entry);
                    if (closing && active.Count == 0) retired.TrySetResult();
                }
            }
        }

        internal Task CloseAndDrainAsync()
        {
            var begin = false;
            lock (gate)
            {
                if (!closing)
                {
                    closing = true;
                    if (active.Count == 0) retired.TrySetResult();
                    begin = true;
                }
            }
            // Retain the work and the one completion. No caller/host cancellation token can
            // detach the drain; callbacks observe failures later through the final owner await.
            if (begin) shutdownWork = FinishShutdownAsync();
            return closed.Task;
        }

        private async Task FinishShutdownAsync()
        {
            var failures = new List<Exception>();
            try { await shutdown.CancelAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await retired.Task.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { shutdown.Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count == 0) closed.TrySetResult();
            else closed.TrySetException(new AggregateException("Hardware query shutdown cleanup failed.", failures));
        }
    }

    /// <summary>Internal friend-test seam; ownership starts here on one new, unassociated Process.</summary>
    internal static async Task<OwnedQueryResult> ExecuteOwnedQueryAsync(Process process,
        TimeSpan timeout, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (process.StartInfo.UseShellExecute || !process.StartInfo.RedirectStandardOutput ||
            !process.StartInfo.RedirectStandardError)
            throw new ArgumentException("A probe requires two redirected streams and no shell.", nameof(process));
        var associated = true;
        try { _ = process.Id; } catch (InvalidOperationException) { associated = false; }
        if (associated) throw new ArgumentException("A probe requires a new unstarted Process.", nameof(process));
        token.ThrowIfCancellationRequested();

        Exception? primary = null;
        var cleanup = new List<Exception>();
        void Record(Exception error)
        {
            if (primary is null) primary = error;
            else cleanup.Add(error);
        }
        try
        {
            if (!process.Start()) throw new IOException("Cannot start GPU probe.");
        }
        catch (Exception error)
        {
            // A failed start normally has no association. If it acquired one before failing,
            // keep that same object and settle it rather than discarding a possible child.
            var hasOriginal = false;
            try { _ = process.Id; hasOriginal = true; } catch (InvalidOperationException) { }
            if (!hasOriginal) throw;
            Record(error);
        }

        var elapsed = Stopwatch.StartNew();
        Task<ProbeDrain> outputTask;
        Task<ProbeDrain> errorTask;
        Task? exitTask = null;
        try { outputTask = DrainOwnedProbeAsync(process.StandardOutput); }
        catch (Exception error) { outputTask = Task.FromResult(new ProbeDrain("", false, false, error)); }
        try { errorTask = DrainOwnedProbeAsync(process.StandardError); }
        catch (Exception error) { errorTask = Task.FromResult(new ProbeDrain("", false, false, error)); }
        try { exitTask = process.WaitForExitAsync(CancellationToken.None); }
        catch (Exception error) { Record(error); }

        ProbeDrain? output = null, errorOutput = null;
        var exitTaskObserved = false;
        var exitObserved = false;
        var exitObservationFailed = false;
        var stopRequested = false;
        var deadlineObserved = false;
        var cancellationObserved = false;
        var exitCode = 0;
        while (true)
        {
            if (output is null && outputTask.IsCompleted)
            {
                try { output = await outputTask.ConfigureAwait(false); }
                catch (Exception error) { output = new("", false, false, error); }
                if (output.Failure is { } failure) Record(failure);
                else if (!output.EndOfStream) Record(new IOException("GPU probe stdout ended without EOF."));
            }
            if (errorOutput is null && errorTask.IsCompleted)
            {
                try { errorOutput = await errorTask.ConfigureAwait(false); }
                catch (Exception error) { errorOutput = new("", false, false, error); }
                if (errorOutput.Failure is { } failure) Record(failure);
                else if (!errorOutput.EndOfStream) Record(new IOException("GPU probe stderr ended without EOF."));
            }
            if (!exitTaskObserved && exitTask is { IsCompleted: true })
            {
                exitTaskObserved = true;
                try { await exitTask.ConfigureAwait(false); }
                catch (Exception error) { Record(error); }
            }
            if (!exitObserved)
            {
                try
                {
                    if (process.HasExited) { exitCode = process.ExitCode; exitObserved = true; }
                }
                catch (Exception error)
                {
                    if (!exitObservationFailed) { Record(error); exitObservationFailed = true; }
                }
            }
            if (!cancellationObserved && token.IsCancellationRequested)
            {
                cancellationObserved = true;
                Record(new OperationCanceledException("GPU probe caller cancelled.", token));
            }
            if (!deadlineObserved && elapsed.Elapsed >= timeout)
            {
                deadlineObserved = true;
                Record(new TimeoutException("GPU probe timed out."));
            }
            if (primary is not null && !stopRequested)
            {
                stopRequested = true;
                if (!exitObserved)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception error) { Record(error); }
                }
            }
            // A failed reader is terminal, not EOF. It can settle a failed optional query only
            // after the exact original exits; it can never supply successful parsed GPU data.
            if (exitObserved && output is not null && errorOutput is not null &&
                (exitTask is null || exitTaskObserved)) break;
            // No cancelled wait, bounded cleanup escape, PID adoption or second stop request.
            // Unknown exit or a still-running reader retains this operation and all its owners.
            await Task.Delay(10, CancellationToken.None).ConfigureAwait(false);
        }

        ThrowProbeFailure(primary, cleanup, token);
        return new(exitCode, output!, errorOutput!);
    }

    internal static async Task<ProbeDrain> DrainOwnedProbeAsync(TextReader reader)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[4096];
        var overflow = false;
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                if (count == 0) return new(text.ToString(), true, overflow, null);
                var keep = Math.Min(count, MaximumProbeCharacters - text.Length);
                if (keep > 0) text.Append(buffer, 0, keep);
                if (keep < count) overflow = true;
                // Continue consuming both pipes after the retained prefix is full.
            }
        }
        catch (Exception error) { return new(text.ToString(), false, overflow, error); }
    }

    internal static void ThrowProbeFailure(Exception? primary, IReadOnlyList<Exception> cleanup,
        CancellationToken token)
    {
        Exception? combined = primary;
        if (cleanup.Count != 0)
        {
            var failures = new List<Exception>();
            if (primary is not null) failures.Add(primary);
            failures.AddRange(cleanup);
            combined = new AggregateException("GPU probe primary and cleanup failures.", failures);
        }
        // Keep cancellation outermost so existing optional-probe catch filters cannot swallow it.
        if (token.IsCancellationRequested)
            throw new OperationCanceledException("GPU probe cancelled after owned-query settlement.", combined, token);
        if (combined is null) return;
        if (cleanup.Count == 0)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(combined).Throw();
        throw new IOException("GPU probe failed during owned-query cleanup.", combined);
    }

    internal static IReadOnlyList<GpuInfo> ParseGpuInventory(string output, long? physicalTotalMb = null,
        long? physicalAvailableMb = null)
    {
        var result = new List<GpuInfo>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(',').Select(value => value.Trim()).ToArray();
            if (fields.Length < 5 || string.IsNullOrWhiteSpace(fields[0])) continue;
            var unified = fields[0].Contains("GB10", StringComparison.OrdinalIgnoreCase);
            var reportedTotal = ParseMetric(fields[1]);
            var reportedUsed = ParseMetric(fields[2]);
            var reportedFree = ParseMetric(fields[3]);
            var total = unified ? physicalTotalMb ?? reportedTotal : reportedTotal;
            var free = unified ? physicalAvailableMb ?? reportedFree : reportedFree;
            var used = unified && total is { } unifiedTotal && free is { } unifiedFree
                ? Math.Max(0, unifiedTotal - unifiedFree)
                : reportedUsed;
            var utilization = ParseMetric(fields[4]) is { } percent ? (int?)Math.Clamp(percent, 0, 100) : null;
            result.Add(new(fields[0], total, free, unified, UtilizationPercent: utilization) { UsedMb = used });
        }
        return result;
    }

    internal static GpuProcessMemoryProbe ParseGpuProcessMemory(string output, IReadOnlySet<int> processIds)
    {
        long total = 0;
        var matched = false;
        var unavailable = false;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(',').Select(value => value.Trim()).ToArray();
            if (fields.Length < 2 || !int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ||
                !processIds.Contains(pid)) continue;
            matched = true;
            if (ParseMetric(fields[1]) is { } memory) total += Math.Max(0, memory);
            else unavailable = true;
        }
        if (unavailable)
            return new(null, "The GPU driver listed a Cerebral process but did not expose its VRAM usage. This is common with NVIDIA WDDM drivers; device-wide VRAM remains available.");
        return new(matched ? total : 0, null);
    }

    private static long? ParseMetric(string value)
    {
        var token = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 ? parsed : null;
    }

    private static string BoundProbeError(string value, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(value) ? fallback : value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 320 ? text : text[..320] + "…";
    }

    internal sealed record GpuProcessMemoryProbe(long? UsedMb, string? Error);
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus { public uint Length, Load; public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtended; }
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime { public uint Low; public uint High; public readonly ulong Value => ((ulong)High << 32) | Low; }
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out NativeFileTime idle, out NativeFileTime kernel, out NativeFileTime user);

    private static double? ReadCpuUtilization()
    {
        if (!OperatingSystem.IsWindows() || !GetSystemTimes(out var idleTime, out var kernelTime, out var userTime)) return null;
        lock (CpuGate)
        {
            var idle = idleTime.Value; var kernel = kernelTime.Value; var user = userTime.Value;
            var oldIdle = previousIdle; var oldKernel = previousKernel; var oldUser = previousUser;
            previousIdle = idle; previousKernel = kernel; previousUser = user;
            if (oldKernel == 0 && oldUser == 0 || kernel < oldKernel || user < oldUser || idle < oldIdle) return null;
            var idleDelta = idle - oldIdle;
            var total = (kernel - oldKernel) + (user - oldUser);
            if (total == 0) return null;
            var busy = total > idleDelta ? total - idleDelta : 0;
            return Math.Round(Math.Clamp(busy * 100d / total, 0d, 100d), 1);
        }
    }
}
