#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.ComponentModel;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.InstallerBuild.Shared;

internal enum OwnedBuildState { NeverStarted, Running, Completed, CaptureFailed, Unknown }
internal sealed record OwnedBuildObservation(OwnedBuildState State, int? ExitCode, byte[] Stdout, byte[] Stderr,
    bool StdoutTruncated, bool StderrTruncated, int StartError, string? StartCause, IReadOnlyList<string> CleanupErrors);
internal sealed record OwnedBuildStart(OwnedBuildState State, OwnedBuildProcess? Owner, int ErrorCode);

// A lifetime hook only, never an authorization assertion. The product-owned
// adapter must implement this with its private, actually admitted lease and
// must not expose that lease to disposal while an owner is active or unknown.
internal interface IBuildAdmissionLifetime { void RequireHeld(); }

// Build-only child ownership; no package, key, signer or execution authority.
// The product adapter remains responsible for its own admitted lease and must
// strongly retain this object and that lease whenever observation is Unknown.
internal sealed class OwnedBuildProcess : IDisposable
{
    private readonly OwnedBuildJob job;
    private static readonly ConcurrentDictionary<Guid, OwnedBuildProcess> Pending = new();
    private readonly object lifecycle = new();
    private readonly Guid operationId;
    private readonly IBuildAdmissionLifetime productContext;
    private SafeProcessHandle? root;
    private IntPtr rawProcess, rawThread;
    private readonly List<SafeFileHandle> inputHandles;
    private readonly Capture stdout, stderr;
    private readonly Task stdoutDrain, stderrDrain;
    private AnonymousPipeServerStream? pendingInput;
    private readonly List<string> cleanupErrors = [];
    private int startError;
    private string? startCause;
    private bool terminal, disposed, observing, noDispatch, borrowingTerminal;
    private OwnedBuildState terminalState;
    private int? exitCode;

    private OwnedBuildProcess(Guid operationId, IBuildAdmissionLifetime productContext, OwnedBuildJob job, List<SafeFileHandle> inputHandles,
        Capture stdout, Capture stderr, Task stdoutDrain, Task stderrDrain)
    {
        this.operationId = operationId; this.productContext = productContext; this.job = job; this.inputHandles = inputHandles;
        this.stdout = stdout; this.stderr = stderr; this.stdoutDrain = stdoutDrain; this.stderrDrain = stderrDrain;
    }

    internal static OwnedBuildStart Start(Guid operationId, string executable, IReadOnlyList<string> arguments, string directory,
        IReadOnlyDictionary<string, string> environment, RetainedBuildInputs inputs, IBuildAdmissionLifetime productContext)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("A build operation identity is required.");
        ArgumentNullException.ThrowIfNull(arguments); ArgumentNullException.ThrowIfNull(environment); ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(productContext);
        productContext.RequireHeld();
        executable = RetainedWindowsPath.RequireCanonicalPath(executable, allowVolumeRoot: false);
        directory = RetainedWindowsPath.RequireCanonicalPath(directory, allowVolumeRoot: false);
        var command = BuildCommandLine(executable, arguments);
        var environmentBlock = BuildEnvironment(environment);
        var duplicates = new List<SafeFileHandle>();
        inputs.WithBorrowedHandles((rows, handles) => {
            if (!rows.Any(row => string.Equals(row.Path, executable, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The build executable is not in the actual held input cohort.");
            try {
                foreach (var source in handles) {
                    if (source.IsInvalid || source.IsClosed || !DuplicateHandle(GetCurrentProcess(), source, GetCurrentProcess(),
                            out var duplicate, 0, false, 2))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "A build input could not be duplicated.");
                    duplicates.Add(duplicate);
                }
            } catch (Exception primary) {
                var failures = new List<Exception> { primary };
                foreach (var duplicate in duplicates) try { duplicate.Dispose(); } catch (Exception cleanup) { failures.Add(cleanup); }
                duplicates.Clear();
                if (failures.Count != 1) throw new AggregateException("Input duplication and release failed.", failures);
                throw;
            }
        });

        OwnedBuildJob? job = null;
        AnonymousPipeServerStream? input = null, output = null, error = null;
        IntPtr attributes = IntPtr.Zero, handleList = IntPtr.Zero, jobList = IntPtr.Zero, environmentPointer = IntPtr.Zero;
        bool attributesInitialized = false, childCreated = false;
        bool registered = false;
        OwnedBuildProcess? owner = null;
        Exception? preparationFailure = null;
        try
        {
            // Hold the actual working directory and each ancestor; a canonical
            // string alone cannot prevent replacement between admission and use.
            var cwdAncestors = new Stack<string>();
            for (string? path = directory; path is not null; path = Path.GetDirectoryName(path)) cwdAncestors.Push(path);
            while (cwdAncestors.TryPop(out var path)) duplicates.Add(RetainedWindowsPath.OpenDirectory(path));
            job = OwnedBuildJob.Create();
            input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            var handles = new[] { input.ClientSafePipeHandle, output.ClientSafePipeHandle, error.ClientSafePipeHandle };
            nuint attributeSize = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeSize);
            if (attributeSize == 0 || attributeSize > 65536) throw new IOException("Build child handle metadata is unavailable.");
            attributes = Marshal.AllocHGlobal(checked((int)attributeSize));
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref attributeSize)) throw new Win32Exception(Marshal.GetLastWin32Error());
            attributesInitialized = true;
            handleList = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
            for (int i = 0; i < handles.Length; i++) Marshal.WriteIntPtr(handleList, i * IntPtr.Size, handles[i].DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, new IntPtr(0x00020002), handleList,
                    checked((nuint)(handles.Length * IntPtr.Size)), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
            // PROC_THREAD_ATTRIBUTE_JOB_LIST (Win10+): keep the job handle and
            // backing array alive until the attribute list is destroyed. An
            // unsupported or incompatible parent job refuses creation; no
            // separate post-create assignment or breakaway fallback exists.
            jobList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobList, job.CreationHandle.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, new IntPtr(0x0002000D), jobList,
                    checked((nuint)IntPtr.Size), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var startup = new StartupInfoEx { Startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100,
                StdInput = handles[0].DangerousGetHandle(), StdOutput = handles[1].DangerousGetHandle(), StdError = handles[2].DangerousGetHandle() }, Attributes = attributes };
            environmentPointer = Marshal.StringToHGlobalUni(environmentBlock);
            var stdout = new Capture(output); var stderr = new Capture(error);
            var stdoutDrain = Task.Run(stdout.Drain); var stderrDrain = Task.Run(stderr.Drain);
            owner = new OwnedBuildProcess(operationId, productContext, job, duplicates, stdout, stderr, stdoutDrain, stderrDrain);
            owner.pendingInput = input;
            // The locator is registered before CreateProcess. It retains the
            // already allocated owner even if later handle adoption fails.
            lock (owner.lifecycle)
            {
            if (!Pending.TryAdd(operationId, owner)) throw new InvalidOperationException("A build operation with this identity already exists.");
            registered = true;
            owner.productContext.RequireHeld();
            if (!CreateProcess(executable, new StringBuilder(command, command.Length + 1), IntPtr.Zero, IntPtr.Zero, true,
                    0x00080004 | 0x00000400 | 0x08000000, environmentPointer, directory, ref startup, out var created))
            {
                var errorCode = Marshal.GetLastWin32Error();
                owner.startError = errorCode;
                owner.startCause = "CreateProcess";
                // The preallocated owner remains discoverable until the empty
                // job and both pipe readers have actually been observed.
                return new(OwnedBuildState.Unknown, owner, errorCode);
            }
            // These assignments do not allocate. The registered owner now
            // retains both exact native handles before any managed wrapper,
            // pipe cleanup, assignment, resume or task construction.
            owner.rawProcess = created.Process;
            owner.rawThread = created.Thread;
            childCreated = true;
            output = null; error = null; // the preallocated owner retains capture pipes
            job = null; duplicates = []; // the registered owner retains input custody
            var root = owner.Root();
            input.DisposeLocalCopyOfClientHandle(); stdout.CloseLocalCopy(); stderr.CloseLocalCopy();
            input.Dispose(); input = null; owner.pendingInput = null; // fixed EOF on stdin
            try
            {
                owner.job.VerifyAssignment(root);
                var priorSuspendCount = ResumeThread(owner.rawThread);
                if (priorSuspendCount == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
                // A zero prior count means the child was already runnable; it
                // must be treated as potentially having spawned descendants.
                if (priorSuspendCount != 1) throw new InvalidOperationException("The build child suspend count was unexpected.");
                if (!CloseHandle(owner.rawThread)) throw new Win32Exception(Marshal.GetLastWin32Error());
                owner.rawThread = IntPtr.Zero;
                return new(OwnedBuildState.Running, owner, 0);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                owner.startError = failure is Win32Exception winError ? winError.NativeErrorCode : 0;
                owner.startCause = failure.GetType().Name;
                // The exact child may be suspended or running. Retain its
                // handles and all custody; never terminate or replay it.
                return new(OwnedBuildState.Unknown, owner, failure is Win32Exception win ? win.NativeErrorCode : 0);
            }
            }
        }
        catch (Exception failure) when (failure is not OutOfMemoryException && childCreated && owner is not null)
        {
            owner.startError = failure is Win32Exception winError ? winError.NativeErrorCode : 0;
            owner.startCause = failure.GetType().Name;
            return new(OwnedBuildState.Unknown, owner, failure is Win32Exception win ? win.NativeErrorCode : 0);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException && !childCreated && registered && owner is not null)
        {
            owner.startError = failure is Win32Exception win ? win.NativeErrorCode : 0;
            owner.startCause = failure.GetType().Name;
            return new(OwnedBuildState.Unknown, owner, owner.startError);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            preparationFailure = failure;
            throw;
        }
        finally
        {
            // Publish the root-absent state before any cleanup that can fail;
            // the registered owner remains the recovery anchor in that case.
            if (!childCreated && registered && owner is not null)
                lock (owner.lifecycle) owner.noDispatch = true;
            if (attributesInitialized) DeleteProcThreadAttributeList(attributes);
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (jobList != IntPtr.Zero) Marshal.FreeHGlobal(jobList);
            if (environmentPointer != IntPtr.Zero) Marshal.FreeHGlobal(environmentPointer);
            if (registered && owner is not null) {
                lock (owner.lifecycle) owner.CleanupLocalHandles();
            } else {
                var failures = new List<Exception>();
                try { input?.Dispose(); } catch (Exception cleanup) { failures.Add(cleanup); }
                try { output?.Dispose(); } catch (Exception cleanup) { failures.Add(cleanup); }
                try { error?.Dispose(); } catch (Exception cleanup) { failures.Add(cleanup); }
                foreach (var duplicate in duplicates) try { duplicate.Dispose(); } catch (Exception cleanup) { failures.Add(cleanup); }
                try { job?.CloseEmptyBeforeDispatch(); } catch (Exception cleanup) { failures.Add(cleanup); }
                if (failures.Count != 0) {
                    if (preparationFailure is not null) failures.Insert(0, preparationFailure);
                    throw new AggregateException("Undispatched preparation release failed; all closes were attempted.", failures);
                }
            }
        }
    }

    // An operation ID is a locator only. The product adapter must retain its
    // own actual admission lease; looking up this owner grants no authority.
    internal static OwnedBuildProcess? Find(Guid id) => Pending.TryGetValue(id, out var owner) ? owner : null;
    internal static OwnedBuildProcess? FindFor(Guid id, IBuildAdmissionLifetime context) =>
        Pending.TryGetValue(id, out var owner) && ReferenceEquals(owner.productContext, context) ? owner : null;

    // An output-capture owner must hold its own context gate before entering
    // this callback. A locator or caller-supplied success flag is not proof:
    // only this exact owner and its observed successful terminal generation
    // may enter. No process/file authority is created by the callback itself.
    internal void WithSuccessfulTerminal(IBuildAdmissionLifetime expectedContext, Action capture)
    {
        ArgumentNullException.ThrowIfNull(expectedContext);
        ArgumentNullException.ThrowIfNull(capture);
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!ReferenceEquals(productContext, expectedContext) || !terminal ||
                terminalState != OwnedBuildState.Completed || exitCode != 0 || borrowingTerminal)
                throw new InvalidOperationException("The exact owned build is not confirmed successfully terminal.");
            borrowingTerminal = true;
            try { capture(); }
            finally { borrowingTerminal = false; }
        }
    }

    // Observation only; callers cannot alter process or terminal state.
    internal bool IsObserving { get { lock (lifecycle) return observing; } }

    internal void RequireTerminalForRelease()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!terminal || observing || borrowingTerminal)
                throw new InvalidOperationException("The exact build owner is not available for terminal release.");
        }
    }

    // Each closure is attempted independently and retried on observation.
    // Errors are bounded diagnostics; they do not change child disposition.
    private void CleanupLocalHandles()
    {
        var closures = new List<(string, Action)> {
            ("stdin", () => { pendingInput?.Dispose(); pendingInput = null; }),
            ("stdout client", stdout.CloseLocalCopy), ("stderr client", stderr.CloseLocalCopy)
        };
        if (noDispatch)
        {
            closures.Add(("stdout server", stdout.CloseServer));
            closures.Add(("stderr server", stderr.CloseServer));
        }
        AttemptCleanup(closures, cleanupErrors);
    }

    internal static void AttemptCleanup(IEnumerable<(string Name, Action Close)> closures, List<string> errors)
    {
        foreach (var (name, close) in closures)
            try { close(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { if (errors.Count < 8) errors.Add(name + ": " + error.GetType().Name); }
    }

    private SafeProcessHandle Root()
    {
        if (root is not null) return root;
        if (rawProcess == IntPtr.Zero) throw new InvalidOperationException("The exact build child handle is unavailable.");
        var adopted = new SafeProcessHandle(rawProcess, ownsHandle: true);
        root = adopted;
        rawProcess = IntPtr.Zero;
        return adopted;
    }

    internal OwnedBuildObservation Observe(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(timeout));
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (observing) throw new InvalidOperationException("Only one build observation may run at a time.");
            observing = true;
        }
        var deadline = Environment.TickCount64 + checked((long)timeout.TotalMilliseconds);
        try
        {
        while (true)
        {
            lock (lifecycle)
            {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (terminal) return Snapshot(terminalState);
            CleanupLocalHandles();
            // This token/deadline belongs to the observer only. The same
            // child, drains, job and input cohort remain owned for reobserve.
            if (cancellationToken.IsCancellationRequested || Environment.TickCount64 >= deadline)
                return Snapshot(OwnedBuildState.Unknown);
            try
            {
                if (noDispatch)
                {
                    if (stdoutDrain.IsCompleted && stderrDrain.IsCompleted)
                    {
                        job.CloseEmptyBeforeDispatch();
                        terminalState = OwnedBuildState.NeverStarted;
                        terminal = true;
                        return Snapshot(terminalState);
                    }
                }
                else
                {
                var signal = WaitForSingleObject(Root(), 0);
                if (signal != 0 && signal != 258) return Snapshot(OwnedBuildState.Unknown);
                if (signal == 0 && stdoutDrain.IsCompleted && stderrDrain.IsCompleted && job.ObserveNoLiveMembers())
                {
                    exitCode = job.ConfirmTerminal(Root(), stdoutDrain, stderrDrain);
                    terminalState = !stdoutDrain.IsCompletedSuccessfully || !stderrDrain.IsCompletedSuccessfully
                        ? OwnedBuildState.CaptureFailed : OwnedBuildState.Completed;
                    terminal = true;
                    return Snapshot(terminalState);
                }
                }
            }
            catch (Exception failure) when (failure is IOException or Win32Exception or InvalidOperationException)
            { return Snapshot(OwnedBuildState.Unknown); }
            }
            Thread.Sleep(50);
        }
        }
        finally { lock (lifecycle) observing = false; }
    }

    private OwnedBuildObservation Snapshot(OwnedBuildState state)
    {
        var output = stdout.Snapshot(); var errors = stderr.Snapshot();
        return new(state, exitCode, output.Bytes, errors.Bytes, output.Truncated, errors.Truncated, startError, startCause, cleanupErrors.ToArray());
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
        if (disposed) return;
        if (borrowingTerminal) throw new InvalidOperationException("An owned build cannot be released inside output capture.");
        if (observing) throw new InvalidOperationException("An owned build cannot be released during observation.");
        if (!terminal) throw new InvalidOperationException("An active or unknown build process cannot be released.");
        disposed = true;
        var errors = new List<Exception>();
        try { job.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { root?.Dispose(); } catch (Exception error) { errors.Add(error); }
        if (rawProcess != IntPtr.Zero) { if (!CloseHandle(rawProcess)) errors.Add(new Win32Exception(Marshal.GetLastWin32Error())); else rawProcess = IntPtr.Zero; }
        if (rawThread != IntPtr.Zero) { if (!CloseHandle(rawThread)) errors.Add(new Win32Exception(Marshal.GetLastWin32Error())); else rawThread = IntPtr.Zero; }
        foreach (var handle in inputHandles) try { handle.Dispose(); } catch (Exception error) { errors.Add(error); }
        inputHandles.Clear();
        if (errors.Count != 0) throw new AggregateException("Terminal build release failed; all closes were attempted and the owner remains retained.", errors);
        ((ICollection<KeyValuePair<Guid, OwnedBuildProcess>>)Pending).Remove(new(operationId, this));
        }
    }

    internal static string BuildCommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var result = new StringBuilder();
        foreach (var value in new[] { executable }.Concat(arguments))
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Contains('\0')) throw new ArgumentException("Build argument contains a null character.");
            if (result.Length != 0) result.Append(' ');
            result.Append('"'); int slashes = 0;
            foreach (var c in value) {
                if (c == '\\') { slashes++; continue; }
                result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c); slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('"');
            if (result.Length >= 32767) throw new ArgumentException("Build command line exceeds the Windows limit.");
        }
        return result.ToString();
    }

    private static string BuildEnvironment(IReadOnlyDictionary<string, string> values)
    {
        if (values.Count is < 1 or > 256) throw new ArgumentException("Build environment count is outside its bound.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new StringBuilder();
        foreach (var pair in values.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(pair.Key) || pair.Key.Contains('=') || pair.Key.Contains('\0') ||
                pair.Value is null || pair.Value.Contains('\0') || !names.Add(pair.Key)) throw new ArgumentException("Build environment is invalid.");
            result.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
            if (result.Length > 32765) throw new ArgumentException("Build environment exceeds its bound.");
        }
        result.Append('\0'); return result.ToString();
    }

    private sealed class Capture(AnonymousPipeServerStream pipe)
    {
        private readonly object gate = new(); private readonly MemoryStream data = new(); private bool truncated, localClosed;
        internal void CloseLocalCopy() { lock (gate) { if (!localClosed) { pipe.DisposeLocalCopyOfClientHandle(); localClosed = true; } } }
        internal void CloseServer() => pipe.Dispose();
        internal void Drain()
        {
            using (pipe) {
                var buffer = new byte[8192]; int count;
                while ((count = pipe.Read(buffer, 0, buffer.Length)) != 0) lock (gate) {
                    int keep = Math.Min(count, 65536 - checked((int)data.Length));
                    if (keep > 0) data.Write(buffer, 0, keep);
                    if (keep != count) truncated = true;
                }
            }
        }
        internal (byte[] Bytes, bool Truncated) Snapshot() { lock (gate) return (data.ToArray(), truncated); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo { internal int Size; internal string? Reserved, Desktop, Title; internal int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags; internal short ShowWindow, Reserved2; internal IntPtr ReservedPointer, StdInput, StdOutput, StdError; }
    [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { internal StartupInfo Startup; internal IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { internal IntPtr Process, Thread; internal uint ProcessId, ThreadId; }
    [DllImport("kernel32.dll", EntryPoint="CreateProcessW", CharSet=CharSet.Unicode, SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeHandle source, IntPtr targetProcess, out SafeFileHandle target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError=true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
