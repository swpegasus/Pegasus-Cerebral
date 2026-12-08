using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using Cerebral.Core;
using Cerebral.Desktop;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Orchestrator;

// Access is serialized on Main's dispatcher. Transport admission remains the pinned
// Desktop server's same-owner/session check; this token acknowledges a read reply.
internal sealed class MainExitAdmission(TimeProvider? clock = null)
{
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private string? admissionToken;
    private long preparedAt;
    private bool committed;

    internal DesktopControlResponse Handle(DesktopControlRequest request, string instanceId, bool exitAvailable, Action exit)
    {
        DesktopControlProtocol.Validate(request, instanceId);
        var fields = request.Arguments.EnumerateObject().ToArray();
        var prepare = request.Operation == DesktopControlProtocol.FullExitPrepare;
        if (!prepare && request.Operation != DesktopControlProtocol.FullExitCommit)
            throw new ArgumentException("Unknown Main exit operation.");
        if (fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            (prepare ? fields.Length != 0 : fields.Length != 2 ||
             fields.Any(field => field.Name is not ("instanceId" or "admissionToken") || field.Value.ValueKind != JsonValueKind.String)))
            throw new ArgumentException("Exit prepare takes no arguments; commit requires exactly instanceId and admissionToken.");
        if (committed)
            return DesktopControlProtocol.Result(request, "rejected", new { code = "exit_already_committed", instanceId },
                "Exit was already requested for this Main generation. Inspect Main; use its tray Exit if saving or Worker shutdown kept it open. Do not retry automatically.");
        if (!exitAvailable)
            return DesktopControlProtocol.Result(request, "rejected", new { code = "exit_not_ready", instanceId },
                "Main's ordinary Exit handler is not ready. Wait for startup and use tray Exit.");
        if (prepare)
        {
            if (admissionToken is null || Expired())
            {
                admissionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                preparedAt = clock.GetTimestamp();
            }
            return DesktopControlProtocol.Result(request, "completed", new
            {
                schema = "cerebral.main-exit-admission/1", instanceId, admissionToken, expiresAfterSeconds = 30,
                effect = "none", next = DesktopControlProtocol.FullExitCommit
            });
        }
        if (request.Arguments.GetProperty("instanceId").GetString() != instanceId ||
            admissionToken is null || Expired() ||
            request.Arguments.GetProperty("admissionToken").GetString() != admissionToken)
            return DesktopControlProtocol.Result(request, "rejected", new { code = "exit_admission_invalid", instanceId },
                "Exit admission is absent, expired, or belongs to another Main generation. No Exit was dispatched.");
        // A caller can return this unpredictable token only after reading prepare's reply.
        // Consume BEFORE invoking the existing tray route, even if it synchronously closes Main.
        committed = true;
        admissionToken = null;
        exit();
        return DesktopControlProtocol.Result(request, "accepted", new { instanceId, admissionAcknowledged = true, exitRequested = true });
    }

    private bool Expired() => clock.GetElapsedTime(preparedAt) >= TimeSpan.FromSeconds(30);
}

internal sealed class MainExitClientSession(string instanceId)
{
    internal bool CommitAttempted { get; private set; }

    internal async Task<DesktopControlResponse> ExecuteAsync(Func<string, string, string, Task<DesktopControlResponse>> call)
    {
        var capabilities = await call(DesktopControlProtocol.CapabilitiesInspect, Guid.NewGuid().ToString("N"), "{}");
        if (!capabilities.Success ||
            !capabilities.Data.TryGetProperty("endpoint", out var endpoint) ||
            endpoint.GetProperty("instanceId").GetString() != instanceId ||
            !capabilities.Data.TryGetProperty("desktopControl", out var control) ||
            control.GetProperty("mode").GetString() != "normal-semantic" ||
            !control.GetProperty("admittedOperations").EnumerateArray().Any(value => value.GetString() == DesktopControlProtocol.FullExitPrepare) ||
            !control.GetProperty("admittedOperations").EnumerateArray().Any(value => value.GetString() == DesktopControlProtocol.FullExitCommit))
            throw new InvalidOperationException("This Main does not advertise supported CLI Exit. Use its tray Exit; install the new candidate after that manual exit.");
        var prepare = await call(DesktopControlProtocol.FullExitPrepare, Guid.NewGuid().ToString("N"), "{}");
        if (prepare.State != "completed" || prepare.Data.GetProperty("schema").GetString() != "cerebral.main-exit-admission/1" ||
            prepare.Data.GetProperty("instanceId").GetString() != instanceId ||
            prepare.Data.GetProperty("effect").GetString() != "none" ||
            prepare.Data.GetProperty("next").GetString() != DesktopControlProtocol.FullExitCommit)
            throw new InvalidOperationException(prepare.Error ?? "Main did not return valid Exit admission. No commit was sent.");
        var token = prepare.Data.GetProperty("admissionToken").GetString();
        if (token is null || token.Length != 64 || !token.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Main returned invalid Exit admission. No commit was sent.");
        var arguments = JsonSerializer.Serialize(new { instanceId, admissionToken = token }, CerebralJson.Options);
        CommitAttempted = true;
        return await call(DesktopControlProtocol.FullExitCommit, Guid.NewGuid().ToString("N"), arguments);
    }
}

internal static class MainExitCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (!(args.Length == 1 && args[0] == "--exit") &&
            !(args.Length == 3 && args[0] == "--exit" && args[1] == "--endpoint"))
        {
            Console.Error.WriteLine("Usage: --exit [--endpoint <absolute-control.json>]. Use the installed Main payload in the signed-in user's session.");
            return 2;
        }
        try
        {
            var descriptor = args.Length == 3 ? args[2] : Path.Combine(InstallationPaths.CurrentUserDataDirectory, "Desktop", "control.json");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var endpoint = await SemanticControlIdentity.ReadEndpointAsync(descriptor, DesktopControlProtocol.Product,
                DesktopControlProtocol.PipePrefix, deadline.Token);
            using var target = Process.GetProcessById(endpoint.ProcessId);
            _ = target.SafeHandle; // Hold this process generation across a lost commit reply; never follow a recycled PID.
            if (target.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture) != endpoint.ProcessStartUtcTicks ||
                target.SessionId != endpoint.SessionId)
                throw new InvalidOperationException("Main's descriptor is stale. No Exit was dispatched; inspect the current Main.");
            var session = new MainExitClientSession(endpoint.InstanceId);
            DesktopControlResponse? commit = null;
            string? dispatchError = null;
            try
            {
                commit = await session.ExecuteAsync((operation, requestId, arguments) =>
                    DesktopControlClient.ExecuteAsync(descriptor, operation, requestId, arguments, deadline.Token));
            }
            catch (Exception error) when (session.CommitAttempted) { dispatchError = error.Message; }
            if (commit is { Success: false })
            {
                Write(false, commit.State, endpoint.InstanceId, commit.Error ?? "Main refused Exit. Inspect Main before another action.");
                return commit.State == "uncertain" ? 3 : 2;
            }
            try
            {
                if (commit is not null && (commit.State != "accepted" ||
                    commit.Data.GetProperty("instanceId").GetString() != endpoint.InstanceId ||
                    !commit.Data.GetProperty("admissionAcknowledged").GetBoolean() || !commit.Data.GetProperty("exitRequested").GetBoolean()))
                    dispatchError = "The commit reply did not confirm this generation's acknowledged Exit request.";
            }
            catch (Exception error) { dispatchError = "Invalid commit reply; dispatch remains unconfirmed. " + error.Message; }
            using var observation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await target.WaitForExitAsync(observation.Token); }
            catch (OperationCanceledException)
            {
                Write(false, "uncertain", endpoint.InstanceId,
                    "Exit commit was attempted; this exact Main has not exited within 30 seconds. Inspect Main for draft-save or Worker-stop refusal; do not retry automatically. " + dispatchError);
                return 3;
            }
            Write(true, "exited", endpoint.InstanceId,
                "The original Main process exited after acknowledged admission and a commit attempt. " +
                (dispatchError is null ? "Commit was accepted." : "The commit reply was unconfirmed; process exit was observed. Worker shutdown was not independently observed."));
            return 0;
        }
        catch (Exception error)
        {
            Write(false, "refused", null, "No confirmed Exit commit. " + error.Message + " Use the tray Exit if Main remains open. No automatic retry was made.");
            return 2;
        }
    }

    private static void Write(bool ok, string state, string? instanceId, string detail) =>
        Console.WriteLine(JsonSerializer.Serialize(new { ok, state, instanceId, detail }, CerebralJson.Options));
}

internal sealed record MainForceExitResult(bool Ok, string State, string? InstanceId, string Detail);

// Force Exit is an exact-process fallback. It does not ask Main's dispatcher to
// answer while that dispatcher or graceful cleanup may be stuck, and it never
// treats termination as proof that drafts, plugins, or Worker work completed.
internal static class MainForceExitCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (!(args.Length == 1 && args[0] == "--force-exit") &&
            !(args.Length == 3 && args[0] == "--force-exit" && args[1] == "--endpoint"))
        {
            Console.Error.WriteLine("Usage: --force-exit [--endpoint <absolute-control.json>]. Use this Cerebral payload as the signed-in owner.");
            return 2;
        }
        MainForceExitResult result;
        try
        {
            var descriptor = args.Length == 3 ? args[2] :
                Path.Combine(InstallationPaths.CurrentUserDataDirectory, "Desktop", "control.json");
            result = await ExecuteAsync(descriptor);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            result = new(false, "refused", null,
                "No Main process was terminated. Selected owner-root admission failed: " + error.GetType().Name);
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = result.Ok, state = result.State, instanceId = result.InstanceId, detail = result.Detail
        }, CerebralJson.Options));
        return result.Ok ? 0 : result.State == "uncertain" ? 3 : 2;
    }

    internal static async Task<MainForceExitResult> ExecuteAsync(string descriptorPath)
    {
        SemanticControlEndpoint? endpoint = null;
        MainRecoveryOwner? recoveryOwner = null;
        var terminationAttempted = false;
        try
        {
            using var admissionDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                endpoint = await SemanticControlIdentity.ReadEndpointAsync(descriptorPath, DesktopControlProtocol.Product,
                    DesktopControlProtocol.PipePrefix, admissionDeadline.Token);
            }
            catch (FileNotFoundException)
            {
                // Startup can hang before the normal endpoint is published. Only an
                // exactly absent descriptor may use the already-durable owner marker.
            }
            catch (DirectoryNotFoundException)
            {
                // A fresh isolated workspace may not have published Desktop yet.
                // The existing dirty owner marker still has to admit the exact process.
            }
            recoveryOwner = MainProcessRecoveryMarker.ReadDirtyOwner(descriptorPath);
            if (endpoint is not null) MainProcessRecoveryMarker.RequireDirtyGeneration(descriptorPath, endpoint);
            using var pinned = OpenProcess(0x00101001 /* SYNCHRONIZE | QUERY_LIMITED_INFORMATION | TERMINATE */,
                false, recoveryOwner.ProcessId);
            if (pinned.IsInvalid)
                throw new UnauthorizedAccessException("The exact Main process cannot be held for Force Exit.");
            using var target = Process.GetProcessById(recoveryOwner.ProcessId);
            // The kernel cannot recycle this PID while its exact process object is held.
            using var caller = Process.GetCurrentProcess();
            using var owner = WindowsIdentity.GetCurrent();
            var callerSid = owner.User?.Value ?? throw new UnauthorizedAccessException("The signed-in account is unavailable.");
            var started = target.StartTime.ToUniversalTime();
            if (target.HasExited || target.SessionId != recoveryOwner.SessionId ||
                caller.SessionId != recoveryOwner.SessionId ||
                started.Ticks.ToString(CultureInfo.InvariantCulture) != recoveryOwner.ProcessStartUtcTicks)
                throw new InvalidOperationException("The exact Main process generation is no longer present.");
            if (!OpenProcessToken(pinned, 0x0008 /* TOKEN_QUERY */, out var token) || token.IsInvalid)
                throw new UnauthorizedAccessException("The exact Main process owner cannot be inspected.");
            using (token)
            using (var targetOwner = new WindowsIdentity(token.DangerousGetHandle()))
                if (targetOwner.User?.Value != callerSid)
                    throw new UnauthorizedAccessException("The Main process belongs to another account.");
            var image = target.MainModule?.FileName
                ?? throw new InvalidOperationException("The exact Main process image is unavailable.");
            var entry = typeof(Program).Assembly.Location;
            if (string.IsNullOrEmpty(entry) || !Path.IsPathFullyQualified(entry))
                throw new InvalidOperationException("This Cerebral payload has no pinnable managed entry.");
            var appHost = Path.ChangeExtension(entry, ".exe");
            var managedHost = image.Equals(appHost, StringComparison.OrdinalIgnoreCase)
                ? null : SemanticControlIdentity.ResolveManagedHost();
            var argv = WindowsProcessArguments.ReadNativeArgv(recoveryOwner.ProcessId);
            var observed = new InstalledWorkerProcessObservation(recoveryOwner.ProcessId, callerSid, image,
                target.SessionId, started.ToFileTimeUtc());
            var imageAdmitted = endpoint is not null
                ? SemanticControlIdentity.PeerMatches(endpoint, observed, argv, callerSid, caller.SessionId,
                    appHost, managedHost, entry)
                : MarkerOnlyImageMatches(image, argv, appHost, managedHost, entry);
            if (!imageAdmitted ||
                !WindowsProcessArguments.ReadNativeArgv(recoveryOwner.ProcessId).SequenceEqual(argv, StringComparer.Ordinal))
                throw new UnauthorizedAccessException("The exact process is not this Cerebral Main payload.");
            var payloadIndex = SameLocalFile(image, appHost) ? 1 : 2;
            var launchHash = MainLaunchArguments.HashAndValidate(argv, payloadIndex,
                recoveryOwner.Mode, recoveryOwner.UserDataDirectory);
            if (launchHash != recoveryOwner.LaunchArgvSha256)
                throw new UnauthorizedAccessException("The live Main launch differs from its durable owner coordinate.");
            // Terminate the retained process handle only. This call cannot select a later
            // process by name or PID and intentionally leaves the durable marker dirty.
            terminationAttempted = true;
            if (!TerminateProcess(pinned, 122))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            using var observation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await target.WaitForExitAsync(observation.Token);
            return new(true, "forced-exit", endpoint?.InstanceId ?? recoveryOwner.Generation,
                "The exact Main process exited forcibly. Draft, plugin, and Worker outcomes remain unconfirmed; review the unclean marker on next launch.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(false, terminationAttempted ? "uncertain" : "refused",
                endpoint?.InstanceId ?? recoveryOwner?.Generation,
                terminationAttempted
                    ? "Termination was attempted on the retained Main process, but its exit was not confirmed. Inspect that exact generation; do not retry automatically. " + error.GetType().Name
                    : "No Main process was terminated. Exact owner admission failed: " + error.GetType().Name);
        }
    }

    private static bool MarkerOnlyImageMatches(string image, string[] argv, string appHost,
        string? managedHost, string entry) =>
        argv.Length > 0 && SameLocalFile(argv[0], image) &&
        (SameLocalFile(image, appHost) || managedHost is not null &&
            SameLocalFile(image, managedHost) && argv.Length > 1 && SameLocalFile(argv[1], entry));

    private static bool SameLocalFile(string supplied, string expected)
    {
        if (string.IsNullOrWhiteSpace(supplied) || supplied.Length < 4 ||
            !char.IsAsciiLetter(supplied[0]) || supplied[1] != ':' ||
            supplied[2] is not ('\\' or '/') || !Path.IsPathFullyQualified(supplied) ||
            supplied.StartsWith(@"\\", StringComparison.Ordinal) || supplied.AsSpan(2).Contains(':')) return false;
        var path = Path.GetFullPath(supplied);
        _ = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(Path.GetDirectoryName(path)!);
        return path.Equals(Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit,
        int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}

// This effect is available only inside the current Main process after an explicit choice.
// It does not read the recovery marker or resolve a PID, so a failed marker write cannot
// strand the user in a blocked Main. Native termination skips Closing/ProcessExit callbacks;
// the marker and every unconfirmed receipt therefore remain dirty.
internal sealed class MainNativeSelfExit(Func<bool> terminate)
{
    private int attempted;
    internal bool Attempted => Volatile.Read(ref attempted) != 0;

    internal static MainNativeSelfExit ForCurrentProcess() =>
        new(() => TerminateProcess(GetCurrentProcess(), 122));

    internal void TerminateOnce()
    {
        if (Interlocked.Exchange(ref attempted, 1) != 0)
            throw new InvalidOperationException("Native Main termination was already attempted. Inspect this process.");
        if (!terminate()) throw new Win32Exception(Marshal.GetLastPInvokeError(),
            "Native termination of this Main process was not confirmed.");
        // On Windows a successful termination of the current process does not return here.
        throw new InvalidOperationException("Native Main termination returned without observed process exit. Do not retry automatically.");
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
