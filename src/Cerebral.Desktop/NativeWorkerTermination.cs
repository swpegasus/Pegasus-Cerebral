using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Cerebral.Client;
using Cerebral.Core;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Desktop;

/// <summary>One selected installed-user client generation, not a discovery instruction.
/// Host is the last actually validated health observation, or null when none was received.</summary>
public sealed record SelectedLocalWorkerExitTarget(int Version, LocalWorkerExpectedOwner Owner, HostInfo? Host)
{
    public bool Responsive { get; init; }
    internal static SelectedLocalWorkerExitTarget ForClient(LocalWorkerExpectedOwner owner,
        SelectedLocalWorkerExitTarget? previous)
    {
        if (previous is { Version: 1 })
        {
            try
            {
                LocalDevelopment.RequireSameSelectedOwner(previous.Owner, owner);
                return new(1, owner, previous.Host);
            }
            catch (UnauthorizedAccessException) { } // A replacement starts without old health/H.
        }
        return new(1, owner, null);
    }
}

/// <summary>Version-one selected installed-user shutdown lease. Capture before grace and keep
/// this same object through the explicit force decision. It never discovers a replacement.
/// Forced exit is dirty/uncertain work, not clean shutdown or proof of zero descendants.
/// Only newly contained Windows Workers acquire the lifetime-job child guarantee.</summary>
public sealed class LocalWorkerExitSession : IDisposable
{
    private readonly SelectedLocalWorkerExitTarget selected;
    private readonly LocalWorkerDiscoveryRecord record;
    private readonly NativeWorkerTermination original;
    private readonly Func<CancellationToken, Task<bool>>? gracefulOperation;
    private int graceRequested, forceRequested, gracefulAcknowledged;
    private readonly object observationGate = new();
    private uint? exitCode;
    public int Version => 1;
    public string? InstallationId => selected.Host?.InstallationId;
    public bool GracefulAcknowledged => Volatile.Read(ref gracefulAcknowledged) != 0;
    public bool ForceAttempted => Volatile.Read(ref forceRequested) != 0;
    public bool ExitObserved { get { lock (observationGate) return exitCode.HasValue; } }
    public uint? ObservedExitCode { get { lock (observationGate) return exitCode; } }

    internal LocalWorkerExitSession(SelectedLocalWorkerExitTarget selected, LocalWorkerDiscoveryRecord record,
        Func<CancellationToken, Task<bool>>? gracefulOperation = null)
    {
        this.selected = selected;
        this.record = record;
        this.gracefulOperation = gracefulOperation;
        original = NativeWorkerTermination.Capture(selected.Owner);
    }

    // The internal fixture substitution affects only RPC completion, never native target
    // capture, identity checks, discovery equality, exit observation or termination.
    private async Task<bool> RequestStopAsync(CerebralClient? client, CancellationToken token)
    {
        if (gracefulOperation is { } operation) return await operation(token).ConfigureAwait(false);
        var reply = await client!.CommandAsync("service.stop-local", cancellationToken: token).ConfigureAwait(false);
        return reply.Success;
    }

    private bool Observe(uint? code)
    {
        if (code is null) return false;
        lock (observationGate) exitCode = code;
        return true;
    }

    /// <summary>One bounded request. ACK alone, absence and nonzero exit are never clean.</summary>
    public Task<bool> RequestGracefulAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref graceRequested, 1) != 0)
            throw new InvalidOperationException("This selected Worker already received its graceful shutdown attempt.");
        return Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            original.RequireOriginal();
            if (LocalWorkerDiscovery.Read(record.DataDirectory) != record)
                throw new UnauthorizedAccessException("The selected Worker discovery changed before shutdown.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var client = gracefulOperation is null ? CerebralClient.ForInstalledUserWorker(selected.Owner) : null;
            try
            {
                if (!await RequestStopAsync(client, deadline.Token).ConfigureAwait(false)) return false;
                Volatile.Write(ref gracefulAcknowledged, 1);
                while (!deadline.IsCancellationRequested)
                {
                    var code = original.ObserveExit();
                    if (Observe(code))
                    {
                        if (code != 0 || ForceAttempted) return false;
                        LocalDevelopment.RequireCleanWorkerExit(checked((int)code.Value));
                        LocalWorkerDiscovery.AssertDataAvailable(record.DataDirectory);
                        LocalWorkerDiscovery.RemoveIfCurrent(record);
                        return true;
                    }
                    await Task.Delay(25, deadline.Token).ConfigureAwait(false);
                }
                return false;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
            catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
            { return false; }
        }, token);
    }

    /// <summary>One explicit force attempt, independent of the grace task. After the effect
    /// begins its finite observation uses no caller/UI cancellation. True means only that the
    /// same original Worker exit was observed; all unfinished work remains dirty/uncertain.</summary>
    public Task<bool> ForceAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref forceRequested, 1) != 0)
            throw new InvalidOperationException("This selected Worker already received its force attempt.");
        return Task.Run(() =>
        {
            try { return Observe(original.ForceAndObserve()); }
            catch (Exception error) when (error is IOException or Win32Exception) { return false; }
        }, token);
    }

    public void Dispose() => original.Dispose();
}

// No arbitrary-PID public entry point. Every effect uses the same retained native handle.
internal sealed class NativeWorkerTermination : IDisposable
{
    private readonly SafeProcessHandle handle;
    private readonly LocalWorkerExpectedOwner? expected;
    private sealed record ProcessIdentity(int Pid, long Birth, string Image, string Sid, int Session);
    private enum CaptureKind { Observation, Termination }
    private readonly ProcessIdentity identity;
    private readonly CaptureKind kind;
    private readonly object gate = new();
    private bool disposed;
    private NativeWorkerTermination(SafeProcessHandle handle, LocalWorkerExpectedOwner expected)
    {
        this.handle = handle; this.expected = expected; kind = CaptureKind.Termination;
        identity = new(expected.ProcessId, expected.ProcessStartUtcTicks, expected.Executable, expected.AccountSid, expected.SessionId);
    }
    private NativeWorkerTermination(SafeProcessHandle handle, ProcessIdentity identity)
    { this.handle = handle; this.identity = identity; kind = CaptureKind.Observation; }

    /// <summary>Normal stop retains only query/synchronize rights. This checks the original
    /// record tuple; existing pipe/health/enrollment/RPC checks remain the stop authority.
    /// It deliberately adds no argv prerequisite to legacy private normal-stop routes.</summary>
    internal static NativeWorkerTermination CaptureForGracefulStop(LocalWorkerDiscoveryRecord record)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        LocalWorkerDiscovery.Validate(record, record.DataDirectory);
        var current = InstalledWorkerWindows.ReadCurrentProcessIdentity();
        var identity = new ProcessIdentity(record.ProcessId, record.ProcessStartUtcTicks, record.Executable,
            current.AccountSid, current.SessionId);
        var handle = OpenProcess(0x00101000, false, record.ProcessId); // No TERMINATE, no fallback.
        if (handle.IsInvalid) { handle.Dispose(); throw new UnauthorizedAccessException("The original Worker query handle is unavailable. Recovery evidence was retained."); }
        var result = new NativeWorkerTermination(handle, identity);
        try { result.RequireOriginal(); return result; }
        catch { result.Dispose(); throw; }
    }

    internal static NativeWorkerTermination Capture(LocalWorkerExpectedOwner expected)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // TERMINATE | QUERY_LIMITED_INFORMATION | SYNCHRONIZE; never PROCESS_ALL_ACCESS.
        var handle = OpenProcess(0x00101001, false, expected.ProcessId);
        if (handle.IsInvalid) { handle.Dispose(); throw new UnauthorizedAccessException("The selected Worker handle could not be captured."); }
        var result = new NativeWorkerTermination(handle, expected);
        try { result.RequireOriginal(); return result; }
        catch { result.Dispose(); throw; }
    }

    private T WithHandle<T>(Func<IntPtr, T> action)
    {
        var retained = false;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            handle.DangerousAddRef(ref retained);
        }
        try { return action(handle.DangerousGetHandle()); }
        finally { if (retained) handle.DangerousRelease(); }
    }

    internal void RequireOriginal() => WithHandle(pointer => { RequireOriginal(pointer); return true; });

    private void RequireOriginal(IntPtr pointer)
    {
        RequireIdentity(pointer);
        if (expected is not null && (!ReadArgv(pointer).SequenceEqual(expected.NativeArgv, StringComparer.Ordinal) ||
            WaitForSingleObject(pointer, 0) != 0x102))
            throw new UnauthorizedAccessException("The selected Worker arguments or liveness changed.");
    }

    private void RequireIdentity(IntPtr pointer)
    {
        if (WaitForSingleObject(pointer, 0) != 0x102 || GetProcessId(pointer) != (uint)identity.Pid ||
            !GetProcessTimes(pointer, out var created, out _, out _, out _) ||
            DateTime.FromFileTimeUtc(created).Ticks != identity.Birth)
            throw new UnauthorizedAccessException("The original selected Worker is no longer live.");
        var image = new StringBuilder(32768); var size = (uint)image.Capacity;
        if (!QueryFullProcessImageName(pointer, 0, image, ref size) ||
            !image.ToString().Equals(identity.Image, StringComparison.OrdinalIgnoreCase) ||
            !ProcessIdToSessionId((uint)identity.Pid, out var session) || session != identity.Session)
            throw new UnauthorizedAccessException("The selected Worker image or session changed.");
        if (!OpenProcessToken(pointer, 8, out var token))
            throw new UnauthorizedAccessException("The selected Worker account could not be verified.");
        using (token)
        using (var account = new WindowsIdentity(token.DangerousGetHandle()))
            if (account.User?.Value != identity.Sid)
                throw new UnauthorizedAccessException("The selected Worker belongs to another account.");
        if (WaitForSingleObject(pointer, 0) != 0x102)
            throw new UnauthorizedAccessException("The original Worker is no longer live.");
    }

    // Reuse the public Windows argv parser, but read the command line on this held handle.
    private static string[] ReadArgv(IntPtr pointer)
    {
        var buffer = Marshal.AllocHGlobal(32768);
        try
        {
            var status = NtQueryInformationProcess(pointer, 60, buffer, 32768, out var returned);
            if (status < 0 || returned is < 16 or > 32768)
                throw new IOException("The selected Worker command line could not be observed.");
            var length = (ushort)Marshal.ReadInt16(buffer);
            var text = Marshal.ReadIntPtr(buffer, IntPtr.Size == 8 ? 8 : 4);
            var address = buffer.ToInt64();
            if (length is < 2 or > 16384 || length % 2 != 0 || text.ToInt64() < address ||
                text.ToInt64() + length > address + returned)
                throw new InvalidDataException("The selected Worker command line is invalid.");
            return LocalWorkerNativeArguments.ParseNativeCommandLine(Marshal.PtrToStringUni(text, length / 2)
                ?? throw new InvalidDataException("The selected Worker command line is unavailable."));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal uint? ObserveExit() => WithHandle(ObserveExit);
    private static uint? ObserveExit(IntPtr pointer)
    {
        var wait = WaitForSingleObject(pointer, 0);
        if (wait == 0x102) return null;
        if (wait != 0 || !GetExitCodeProcess(pointer, out var code))
            throw new IOException("The original Worker exit could not be observed.");
        return code;
    }

    internal uint? ForceAndObserve()
    {
        if (kind != CaptureKind.Termination)
            throw new UnauthorizedAccessException("A query-only Worker observation cannot request termination.");
        return WithHandle(pointer =>
        {
            if (ObserveExit(pointer) is { } completed) return completed;
            RequireOriginal(pointer); // Full tuple and argv again, immediately before any effect.
            if (!TerminateProcess(pointer, 1)) return ObserveExit(pointer);
            var wait = WaitForSingleObject(pointer, 5000); // Independent finite post-effect budget.
            if (wait == 0x102) return null;
            if (wait != 0) throw new IOException("The forced original Worker exit is unconfirmed.");
            return ObserveExit(pointer);
        });
    }

    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; handle.Dispose(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
    [DllImport("kernel32.dll")] private static extern uint GetProcessId(IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder image, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ProcessIdToSessionId(uint processId, out uint session);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr process, int informationClass, IntPtr information, int length, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(IntPtr process, uint code);
}
