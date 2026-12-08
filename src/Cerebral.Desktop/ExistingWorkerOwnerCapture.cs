using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Cerebral.Client;
using Cerebral.Core;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Desktop;

/// <summary>One original-launch Worker generation verified before attached UI construction.
/// Holding its process query handle never grants stop or replacement authority.</summary>
public sealed class ExistingWorkerOwnerCapture : IDisposable
{
    private Process? heldProcess;
    private SafeProcessHandle? heldQueryHandle;

    public ExistingWorkerDesktopOptions Options { get; }
    public LocalWorkerExpectedOwner Owner { get; }

    private ExistingWorkerOwnerCapture(ExistingWorkerDesktopOptions options, LocalWorkerExpectedOwner owner,
        Process process, SafeProcessHandle queryHandle)
    {
        Options = options;
        Owner = owner;
        heldProcess = process;
        heldQueryHandle = queryHandle;
    }

    public static async Task<ExistingWorkerOwnerCapture> CaptureAsync(
        ExistingWorkerDesktopOptions options, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Existing Worker capture requires Windows.");
        ArgumentNullException.ThrowIfNull(options);
        options = ExistingWorkerDesktopOptions.FromArguments(options.ToArguments())
            ?? throw new ArgumentException("An exact existing Worker attachment is required.", nameof(options));
        using var identity = WindowsIdentity.GetCurrent();
        var caller = InstalledWorkerWindows.ReadCurrentProcessIdentity();
        if (identity.IsSystem || caller.SessionId <= 0)
            throw new UnauthorizedAccessException("Existing Worker capture requires an ordinary desktop session.");

        Process? held = null;
        SafeProcessHandle? queryHandle = null;
        try
        {
            // Pin only the expected process generation with ordinary query and synchronize rights.
            // Process.GetProcessById alone need not retain a native handle across later checks.
            queryHandle = OpenProcess(0x00101000 /* SYNCHRONIZE | QUERY_LIMITED_INFORMATION */,
                false, checked((uint)options.WorkerGeneration.ProcessId));
            if (queryHandle.IsInvalid)
                throw new UnauthorizedAccessException("The original Worker process cannot be held for inspection.");
            RequirePinnedOriginal(queryHandle, options);
            held = Process.GetProcessById(options.WorkerGeneration.ProcessId);
            RequireOriginal(held, options, caller.SessionId);
            var argv = LocalWorkerNativeArguments.ReadNativeArgv(held.Id);
            if (!argv.Contains("--local-run", StringComparer.Ordinal) ||
                argv.Contains("--installed-user-pipe", StringComparer.Ordinal))
                throw new UnauthorizedAccessException("The original Worker is not a private local-run process.");
            var owner = new LocalWorkerExpectedOwner(options.Endpoint, held.Id,
                options.WorkerGeneration.ProcessStartUtcTicks, options.WorkerGeneration.Executable,
                caller.AccountSid, caller.SessionId, options.WorkerDataDirectory, argv);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            // The owner-bound client checks the OS pipe peer and its full argv before and after hello.
            // Health is meaningful only after those peer checks have completed.
            using (var client = new CerebralClient(owner))
            {
                var health = await client.GetAsync<HostInfo>("health", cancellationToken: deadline.Token)
                    .ConfigureAwait(false);
                ConnectionPreferences.ForLocalPipe(options.Endpoint, options.WorkerDataDirectory, autoStart: false)
                    .ValidateHost(health);
                if (!string.Equals(health.InstallationId, options.InstallationId, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("The original Worker returned a different installation identity.");
            }
            RequirePinnedOriginal(queryHandle, options);
            RequireOriginal(held, options, caller.SessionId);
            if (!LocalWorkerNativeArguments.ReadNativeArgv(held.Id).SequenceEqual(argv, StringComparer.Ordinal))
                throw new UnauthorizedAccessException("The original Worker arguments changed during owner capture.");
            RequirePinnedOriginal(queryHandle, options);
            var result = new ExistingWorkerOwnerCapture(options, owner, held, queryHandle);
            held = null;
            queryHandle = null;
            return result;
        }
        finally
        {
            try { held?.Dispose(); }
            finally { queryHandle?.Dispose(); }
        }
    }

    public void RequireOptions(ExistingWorkerDesktopOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var validated = ExistingWorkerDesktopOptions.FromArguments(options.ToArguments())
            ?? throw new ArgumentException("An exact existing Worker attachment is required.", nameof(options));
        if (Volatile.Read(ref heldProcess) is null || Volatile.Read(ref heldQueryHandle) is not { IsClosed: false } ||
            !validated.ToArguments().SequenceEqual(Options.ToArguments(), StringComparer.Ordinal))
            throw new InvalidOperationException("The original Worker capture differs from this attachment or is retired.");
    }

    private static void RequirePinnedOriginal(SafeProcessHandle handle, ExistingWorkerDesktopOptions options)
    {
        if (handle.IsClosed || handle.IsInvalid ||
            GetProcessId(handle) != options.WorkerGeneration.ProcessId ||
            !GetProcessTimes(handle, out var creation, out _, out _, out _) || creation <= 0 ||
            DateTime.FromFileTimeUtc(creation).Ticks != options.WorkerGeneration.ProcessStartUtcTicks ||
            WaitForSingleObject(handle, 0) != 0x00000102 /* WAIT_TIMEOUT: still running */)
            throw new UnauthorizedAccessException("The original Worker process generation changed.");
        var image = new StringBuilder(4096);
        var length = checked((uint)image.Capacity);
        if (!QueryFullProcessImageName(handle, 0, image, ref length) || length == 0 || length >= image.Capacity ||
            !string.Equals(image.ToString(), options.WorkerGeneration.Executable, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The original Worker executable changed.");
    }

    private static void RequireOriginal(Process process, ExistingWorkerDesktopOptions options, int sessionId)
    {
        if (process.HasExited || process.Id != options.WorkerGeneration.ProcessId ||
            process.StartTime.ToUniversalTime().Ticks != options.WorkerGeneration.ProcessStartUtcTicks ||
            process.SessionId != sessionId ||
            !string.Equals(process.MainModule?.FileName, options.WorkerGeneration.Executable,
                StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The original Worker process generation changed.");
    }

    public void Dispose()
    {
        var process = Interlocked.Exchange(ref heldProcess, null);
        var queryHandle = Interlocked.Exchange(ref heldQueryHandle, null);
        try { process?.Dispose(); }
        finally { queryHandle?.Dispose(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessId(SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation,
        out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        StringBuilder image, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
