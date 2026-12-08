#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Pegasus.InstallerBuild.Shared;
using Pegasus.SharedInstallerPublication.V1;

namespace Cerebral.NativeBootstrap.V1;

/// <summary>One review-only fixed native compiler session. It does not provide
/// production toolchain admission, signing, image loading or publication.</summary>
public sealed class NativeBootstrapCompilerOwner : IDisposable
{
    // Frozen with the reviewed W source bundle. This binds actual retained
    // source bytes, not a publisher, a toolchain closure or execution authority.
    private const string SourceManifestSha256 = "1cec9a272936137b3e66ed47b40bb0496e27c0a33c93c59e402e3843b91412fb";
    private static readonly string[] NativeNames = {
        "BootstrapMain.cpp", "ChildLaunch.cpp", "ChildLaunch.h", "ProtectedStage.cpp", "ProtectedStage.h",
        "ResourceFile.cpp", "ResourceFile.h", "GuardFrame.cpp", "GuardFrame.h", "PegasusBootstrapGuard.cpp",
        "PegasusBootstrapGuard.def", "PegasusInstallerBootstrap.vcxproj", "PegasusBootstrapGuard.vcxproj",
        "New-PegasusManagedGuardHeader.ps1", "New-PegasusBootstrapResources.ps1", "LICENSE", "PROVENANCE.md",
        "OwnedBuildProcess.cs", "OwnedBuildJob.cs", "RetainedBuildInputs.cs", "RetainedWindowsPath.cs",
        "source-manifest.v1.json"
    };
    private enum Kind { MainGuard, WorkerGuard, MainInner, WorkerInner, MainOuter, WorkerOuter }
    private sealed class Attempt : IBuildAdmissionLifetime
    {
        private readonly NativeBootstrapCompilerOwner parent;
        internal readonly Kind Kind;
        internal readonly Guid Id = Guid.NewGuid();
        internal OwnedBuildProcess? Process;
        internal bool CaptureAttempted, Captured;
        internal Attempt(NativeBootstrapCompilerOwner parent, Kind kind) { this.parent = parent; Kind = kind; }
        void IBuildAdmissionLifetime.RequireHeld() => parent.RequireHeld();
    }
    private static readonly object registryGate = new();
    private static readonly Dictionary<NativeBootstrapInputs, NativeBootstrapCompilerOwner> Retained = new();
    private readonly object gate = new();
    private readonly NativeBootstrapInputs inputs;
    private readonly bool mainInnerEnabled;
    private readonly Dictionary<Kind, Attempt> attempts = new();
    private readonly List<DirectoryIdentityLease> createdDirectories = new();
    private readonly string projectRoot;
    private string workspace = "", nativeRoot = "", vsRoot = "", vcRoot = "", sdkRoot = "", vcTargets = "", msbuild = "", temp = "", user = "";
    private string ownerSid = "";
    private int ownerSession;
    private RetainedBuildInputs? sources;
    private NativeBootstrapNsisInputs? nsisInputs;
    private Attempt? current;
    private bool attached, admitted, disposed, observing, releaseFailed, nsisPrepared;

    private NativeBootstrapCompilerOwner(NativeBootstrapInputs inputs, string projectRoot, bool mainInnerEnabled)
    { this.inputs = inputs; this.projectRoot = projectRoot; this.mainInnerEnabled = mainInnerEnabled; }

    // Existing callers retain guard-only Main semantics. The named opt-in below
    // selects one fixed generic source; it never accepts a component or path.
    public static NativeBootstrapCompilerOwner OpenReview(NativeBootstrapInputs inputs, string projectRoot) =>
        OpenReviewCore(inputs, projectRoot, false);
    public static NativeBootstrapCompilerOwner OpenMainReview(NativeBootstrapInputs inputs, string projectRoot) =>
        OpenReviewCore(inputs, projectRoot, true);
    private static NativeBootstrapCompilerOwner OpenReviewCore(NativeBootstrapInputs inputs, string projectRoot, bool mainInnerEnabled)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        // Reject input-borrow reentry BEFORE the context/registry gate. The
        // input callback must never introduce input -> context lock ordering.
        projectRoot = RequireLiteralCallerPath(projectRoot);
        _ = RequireLiteralCallerPath(inputs.RequireCompilerEntry(null));
        var owner = new NativeBootstrapCompilerOwner(inputs, projectRoot, mainInnerEnabled);
        lock (registryGate)
        {
            if (Retained.Count >= 8 || Retained.ContainsKey(inputs))
                throw new InvalidOperationException("The original review compiler session is still retained.");
            Retained.Add(inputs, owner); // before source capture or workspace effects
        }
        try
        {
            lock (owner.gate)
            {
                owner.workspace = inputs.AttachCompilerOwner(owner); owner.attached = true;
                lock (registryGate)
                    if (Retained.Values.Any(other => !ReferenceEquals(other, owner) &&
                        other.workspace.Equals(owner.workspace, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("Another original compiler session holds this workspace.");
                owner.AdmitReviewSources();
                if (mainInnerEnabled)
                {
                    // Validate the fixed NSIS tool/source cohort before any
                    // compiler stage. Keep this partial owner attached on a
                    // refusal so the same original handles can be released.
                    owner.nsisInputs = new NativeBootstrapNsisInputs(owner.gate, owner, inputs,
                        projectRoot, owner.workspace, owner.ownerSid);
                    owner.nsisInputs.Prepare();
                    owner.nsisPrepared = true;
                }
            }
            return owner;
        }
        catch (Exception primary)
        {
            try { owner.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
            throw;
        }
    }

    // Recovery is by the SAME actual Inputs instance, not a request DTO or ID.
    public static NativeBootstrapCompilerOwner? FindRetained(NativeBootstrapInputs inputs)
    {
        inputs.RequireCompilerEntry(null);
        lock (registryGate) return Retained.TryGetValue(inputs, out var owner) ? owner : null;
    }

    public Guid StartMainGuard() => Start(Kind.MainGuard);
    public Guid StartWorkerGuard() => Start(Kind.WorkerGuard);
    public Guid StartMainInner() => Start(Kind.MainInner);
    public Guid StartWorkerInner() => Start(Kind.WorkerInner);
    public Guid StartMainOuter() => Start(Kind.MainOuter);
    public Guid StartWorkerOuter() => Start(Kind.WorkerOuter);
    public void CaptureMainGuard() => Capture(Kind.MainGuard);
    public void CaptureWorkerGuard() => Capture(Kind.WorkerGuard);
    public void CaptureMainInner() => Capture(Kind.MainInner);
    public void CaptureWorkerInner() => Capture(Kind.WorkerInner);
    public void CaptureMainOuter() => Capture(Kind.MainOuter);
    public void CaptureWorkerOuter() => Capture(Kind.WorkerOuter);

    /// <summary>Borrow structural observations from the same successful profile
    /// stages. This neither executes an image nor qualifies production/trust.</summary>
    public void WithOuterInspection(string profile, string expectedRelease,
        Action<NativeBootstrapInputs.StructuralInspection> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        Enter();
        try
        {
            var outer = RequireSuccessfulCapturedProfile(profile);
            outer.Process!.WithSuccessfulTerminal(outer, () =>
                inputs.WithCapturedOuterInspection(this, profile, expectedRelease, inspect));
        }
        finally { Monitor.Exit(gate); }
    }

    private Attempt RequireSuccessfulCapturedProfile(string profile)
    {
        RequireHeld();
        if (observing) throw new InvalidOperationException("A compiler observer still owns this session.");
        var kinds = profile switch
        {
            "Main" => new[] { Kind.MainGuard, Kind.MainInner, Kind.MainOuter },
            "Worker" => new[] { Kind.WorkerGuard, Kind.WorkerInner, Kind.WorkerOuter },
            _ => throw new InvalidDataException("Only the fixed Main and Worker profiles may be inspected.")
        };
        foreach (var kind in kinds)
        {
            if (!attempts.TryGetValue(kind, out var stage) || !stage.Captured || stage.Process is null)
                throw new InvalidOperationException("The same owner has not captured all successful profile stages.");
            stage.Process.WithSuccessfulTerminal(stage, () => { });
        }
        return attempts[kinds[2]];
    }

    // Internal mechanical byte custody only. No signer/process callback,
    // publisher identity, caller success flag or production qualification.
    internal NativeBootstrapInputs.UnsignedDeltaCandidate CreateCapturedCandidate(string profile, string expectedRelease)
    {
        Enter();
        try
        {
            var outer = RequireSuccessfulCapturedProfile(profile);
            NativeBootstrapInputs.UnsignedDeltaCandidate? candidate = null;
            outer.Process!.WithSuccessfulTerminal(outer, () =>
                candidate = inputs.CreateCompilerOwnedCandidate(this, profile, expectedRelease));
            return candidate ?? throw new InvalidOperationException("The original candidate was not retained.");
        }
        finally { Monitor.Exit(gate); }
    }
    internal NativeBootstrapInputs.UnsignedDeltaCandidate? FindCapturedCandidate(string profile)
    {
        Enter();
        try
        {
            var outer = RequireSuccessfulCapturedProfile(profile);
            NativeBootstrapInputs.UnsignedDeltaCandidate? candidate = null;
            outer.Process!.WithSuccessfulTerminal(outer, () => candidate = inputs.FindCompilerOwnedCandidate(this, profile));
            return candidate;
        }
        finally { Monitor.Exit(gate); }
    }
    internal void WithCapturedCandidateInspection(string profile, string expectedRelease, Action<object> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        Enter();
        try
        {
            var outer = RequireSuccessfulCapturedProfile(profile);
            outer.Process!.WithSuccessfulTerminal(outer, () =>
            {
                var candidate = inputs.FindCompilerOwnedCandidate(this, profile)
                    ?? throw new InvalidOperationException("The same owner has not attempted this candidate.");
                candidate.RequireRelease(expectedRelease);
                candidate.WithDeltaObservation(inspect);
            });
        }
        finally { Monitor.Exit(gate); }
    }

    private Guid Start(Kind kind)
    {
        Enter();
        try
        {
            RequireHeld();
            if (observing) throw new InvalidOperationException("An observer still holds the compiler session.");
            inputs.RequireNoActiveCandidate(this);
            if (attempts.ContainsKey(kind)) throw new InvalidOperationException("This fixed compiler stage was already attempted; no replay is permitted.");
            if (current is not null)
            {
                current.Process ??= OwnedBuildProcess.FindFor(current.Id, current);
                current.Process?.RequireTerminalForRelease();
            }
            var outer = kind is Kind.MainOuter or Kind.WorkerOuter;
            var inner = kind is Kind.MainInner or Kind.WorkerInner;
            var profile = kind is Kind.MainGuard or Kind.MainInner or Kind.MainOuter ? "Main" : "Worker";
            if (kind == Kind.MainInner && !mainInnerEnabled)
                throw new InvalidOperationException("Main inner compilation requires the original named OpenMainReview owner.");
            if ((inner || outer) && (!attempts.TryGetValue(profile == "Main" ? Kind.MainGuard : Kind.WorkerGuard, out var guard) || !guard.Captured))
                throw new InvalidOperationException("The same session has not captured this profile's guard.");
            if (outer && (!attempts.TryGetValue(profile == "Main" ? Kind.MainInner : Kind.WorkerInner, out var innerAttempt) || !innerAttempt.Captured))
                throw new InvalidOperationException("The same session has not captured this profile's actual inner compiler output.");
            if (inner)
            {
                var heldInner = inputs.ReadCompilerInnerInputs(this, profile);
                RequireAbsent(heldInner.InnerInstaller);
                var attemptInner = NewAttempt(kind); // before projection/wrapper/directory effects
                if (kind == Kind.MainInner)
                {
                    if (!nsisPrepared || nsisInputs is null)
                        throw new InvalidOperationException("The original Main NSIS/source cohort was not prepared by OpenMainReview.");
                }
                else
                {
                    nsisInputs ??= new NativeBootstrapNsisInputs(gate, this, inputs, projectRoot, workspace, ownerSid);
                    if (!nsisPrepared) { nsisInputs.Prepare(); nsisPrepared = true; }
                }
                var operation = nsisInputs.CreateInner(profile, heldInner, FixedEnvironment(profile));
                return Dispatch(attemptInner, operation.Executable, operation.Arguments, operation.WorkingDirectory, operation.Environment, operation.Cohort);
            }
            var held = inputs.ReadCompilerInputs(this, profile, outer);
            var generated = outer ? held.OuterDirectory : held.GuardDirectory;
            var output = outer ? Path.GetDirectoryName(held.InnerInstaller)! : held.GuardDirectory;
            var target = outer ? Path.GetFileNameWithoutExtension(held.OuterInstaller) : "PegasusBootstrap";
            var project = Path.Combine(nativeRoot, outer ? "PegasusInstallerBootstrap.vcxproj" : "PegasusBootstrapGuard.vcxproj");
            RequireAbsent(project + ".user");
            foreach (var name in new[] { target + ".dll", target + ".exe", target + ".pdb", target + ".ilk", target + ".lib", target + ".exp" })
                RequireAbsent(Path.Combine(output, name));
            RequireClosedDirectory(generated, outer ?
                new[] { "bootstrap-identity.json", "BootstrapIdentity.generated.h", "BootstrapResources.generated.rc" } :
                new[] { "PegasusGuardIdentity.generated.h" });
            var intermediate = Path.Combine(Path.GetDirectoryName(held.InnerInstaller)!, outer ? "obj-outer" : "obj-guard");
            RequireAbsent(intermediate);
            var attempt = NewAttempt(kind);
            CreateDirectoryHeld(intermediate);
            var args = FixedArguments(project, profile, outer, generated, output, intermediate, target);
            return Dispatch(attempt, msbuild, args, generated, FixedEnvironment(profile), sources!);
        }
        finally { Monitor.Exit(gate); }
    }
    private Attempt NewAttempt(Kind kind)
    {
        var attempt = new Attempt(this, kind);
        if (attempts.Values.Any(existing => existing.Id == attempt.Id) || OwnedBuildProcess.Find(attempt.Id) is not null)
            throw new InvalidOperationException("The new internal compiler operation identity is already occupied.");
        attempts.Add(kind, attempt); current = attempt; // one-way before first workspace effect
        return attempt;
    }
    private static Guid Dispatch(Attempt attempt, string executable, IReadOnlyList<string> arguments, string directory,
        IReadOnlyDictionary<string, string> environment, RetainedBuildInputs cohort)
    {
        try
        {
            var started = OwnedBuildProcess.Start(attempt.Id, executable, arguments, directory, environment, cohort, attempt);
            attempt.Process = started.Owner ?? throw new InvalidOperationException("The fixed compiler did not return its owned operation.");
        }
        catch
        {
            attempt.Process ??= OwnedBuildProcess.FindFor(attempt.Id, attempt);
            if (attempt.Process is null) throw;
        }
        return attempt.Id;
    }

    public CompilerObservation Observe(TimeSpan softDeadline, CancellationToken cancellationToken)
    {
        OwnedBuildProcess process; Attempt attempt;
        Enter();
        try
        {
            RequireHeld();
            if (observing) throw new InvalidOperationException("Only one compiler observation may run at a time.");
            attempt = current ?? throw new InvalidOperationException("No fixed compiler was attempted.");
            var associated = attempt.Process ?? OwnedBuildProcess.FindFor(attempt.Id, attempt);
            // The internal substrate registers before its only CreateProcess
            // call. No associated owner therefore means preparation failed
            // before that call; it never permits repeating this stage.
            if (associated is null) return new CompilerObservation(attempt.Id, attempt.Kind.ToString());
            process = associated;
            attempt.Process = process; observing = true;
        }
        finally { Monitor.Exit(gate); }
        try
        {
            // No context/input gate across a blocking observation. Cancellation
            // ends observation only; the static registry still roots everything.
            var result = process.Observe(softDeadline, cancellationToken);
            return new CompilerObservation(attempt.Id, attempt.Kind.ToString(), result);
        }
        finally { lock (gate) observing = false; }
    }

    private void Capture(Kind kind)
    {
        Enter();
        try
        {
            RequireHeld();
            if (observing || !attempts.TryGetValue(kind, out var attempt) || attempt.Process is null || attempt.CaptureAttempted)
                throw new InvalidOperationException("The original compiler output is not available for one-shot capture.");
            attempt.Process.WithSuccessfulTerminal(attempt, () =>
            {
                attempt.CaptureAttempted = true;
                var profile = kind is Kind.MainGuard or Kind.MainInner or Kind.MainOuter ? "Main" : "Worker";
                if (kind is Kind.MainOuter or Kind.WorkerOuter) inputs.CaptureCompilerOuter(this, profile);
                else if (kind is Kind.MainInner or Kind.WorkerInner) inputs.CaptureCompilerInner(this, profile);
                else inputs.CaptureCompilerGuard(this, profile);
                attempt.Captured = true;
            });
        }
        finally { Monitor.Exit(gate); }
    }

    private void Enter()
    {
        // This must precede context acquisition even for Observe/Dispose.
        inputs.RequireCompilerEntry(attached ? this : null);
        if (!Monitor.TryEnter(gate)) throw new InvalidOperationException("The review compiler context is busy.");
    }
    private void RequireHeld()
    {
        if (!Monitor.IsEntered(gate)) throw new InvalidOperationException("The review compiler context gate is required.");
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!admitted || releaseFailed) throw new InvalidOperationException("The original review compiler context is unavailable.");
        inputs.RequireCompilerEntry(this);
        RequireOrdinaryOwner(ownerSid, ownerSession);
        nsisInputs?.RequireHeld();
        sources!.WithBorrowedObjects((_, all, _) =>
        {
            if (all.Count == 0 || all.Any(handle => handle.IsClosed || handle.IsInvalid))
                throw new IOException("The original review source/tool objects are unavailable.");
        });
    }

    private void AdmitReviewSources()
    {
        (ownerSid, ownerSession) = RequireOrdinaryOwner(null, null);
        nativeRoot = Path.Combine(projectRoot, "tools", "SharedInstallerNative", "v1");
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        vsRoot = Path.Combine(pf, "Microsoft Visual Studio", "18", "BuildTools");
        vcRoot = Path.Combine(vsRoot, "VC", "Tools", "MSVC", "14.51.36231");
        sdkRoot = Path.Combine(pf, "Windows Kits", "10");
        vcTargets = Path.Combine(vsRoot, "MSBuild", "Microsoft", "VC", "v180");
        msbuild = Path.Combine(vsRoot, "MSBuild", "Current", "Bin", "MSBuild.exe");
        var paths = NativeNames.Select(name => Path.Combine(nativeRoot, name)).ToList();
        paths.Add(msbuild);
        foreach (var arch in new[] { "x64", "x86" })
        {
            paths.Add(Path.Combine(vcRoot, "bin", "Hostx64", arch, "cl.exe"));
            paths.Add(Path.Combine(vcRoot, "bin", "Hostx64", arch, "link.exe"));
            paths.Add(Path.Combine(sdkRoot, "bin", "10.0.26100.0", arch, "rc.exe"));
            paths.Add(Path.Combine(sdkRoot, "bin", "10.0.26100.0", arch, "mt.exe"));
        }
        foreach (var name in new[] { "Microsoft.Cpp.Default.props", "Microsoft.Cpp.props", "Microsoft.Cpp.targets", "Microsoft.Cpp.Current.targets", "Microsoft.Build.CppTasks.Common.dll" })
            paths.Add(Path.Combine(vcTargets, name));
        sources = RetainedBuildInputs.Open(paths);
        VerifySourceManifest();
        RequireClosedDirectory(nativeRoot, NativeNames);
        // These are private mutable review coordinates, not redirected normal
        // user configuration. Creation is exclusive; old outcomes are preserved.
        temp = Path.Combine(workspace, "compiler-temp"); user = Path.Combine(workspace, "compiler-user");
        CreateDirectoryHeld(temp); CreateDirectoryHeld(user);
        admitted = true;
    }

    private void VerifySourceManifest()
    {
        sources!.WithBorrowedObjects((rows, _, handles) =>
        {
            var manifestPath = Path.Combine(nativeRoot, "source-manifest.v1.json");
            var index = rows.ToList().FindIndex(row => row.Path.Equals(manifestPath, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || rows[index].Sha256 != SourceManifestSha256 || rows[index].Bytes is < 1 or > 32768)
                throw new InvalidDataException("The exact reviewed native source manifest is not held.");
            var bytes = new byte[checked((int)rows[index].Bytes)];
            var read = 0;
            while (read < bytes.Length)
            {
                var count = RandomAccess.Read(handles[index], bytes.AsSpan(read), read);
                if (count == 0) throw new InvalidDataException("The retained source manifest is truncated.");
                read += count;
            }
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
            var root = json.RootElement;
            if (root.GetProperty("contract").GetString() != "pegasus.cerebral.native-bootstrap-source" || root.GetProperty("version").GetInt32() != 1)
                throw new InvalidDataException("The native source manifest contract differs.");
            var expected = new HashSet<string>(NativeNames, StringComparer.Ordinal);
            var names = root.GetProperty("closedNames").EnumerateArray().Select(value => value.GetString()).ToArray();
            if (names.Length != expected.Count || names.Any(name => name is null || !expected.Remove(name)))
                throw new InvalidDataException("The reviewed native source set is not closed.");
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in root.GetProperty("files").EnumerateArray())
            {
                var name = item.GetProperty("path").GetString();
                if (name is null || name == "source-manifest.v1.json" || !NativeNames.Contains(name, StringComparer.Ordinal) || !found.Add(name))
                    throw new InvalidDataException("A native source row differs from the fixed source profile.");
                var row = rows.Single(value => value.Path.Equals(Path.Combine(nativeRoot, name), StringComparison.OrdinalIgnoreCase));
                if (row.Bytes != item.GetProperty("bytes").GetInt64() || row.Sha256 != item.GetProperty("sha256").GetString())
                    throw new InvalidDataException("An actual retained native source differs from the reviewed bytes.");
            }
            if (found.Count != NativeNames.Length - 1) throw new InvalidDataException("The native source inventory is incomplete.");
        });
    }

    private IReadOnlyList<string> FixedArguments(string project, string profile, bool outer, string generated, string output, string intermediate, string target)
    {
        var platform = outer && profile == "Main" ? "x64" : "Win32";
        return Array.AsReadOnly(new[] {
            project, "/nologo", "/noAutoResponse", "/v:minimal", "/m:1", "/nr:false", "/t:Build",
            "/p:Configuration=Release", "/p:Platform=" + platform, "/p:PlatformToolset=v145", "/p:VCToolsVersion=14.51.36231",
            "/p:WindowsTargetPlatformVersion=10.0.26100.0", "/p:PreferredToolArchitecture=x64",
            "/p:VCTargetsPath=" + vcTargets + "\\", "/p:VsInstallRoot=" + vsRoot + "\\",
            "/p:VCToolsInstallDir=" + vcRoot + "\\", "/p:WindowsSdkDir=" + sdkRoot + "\\",
            "/p:EnableIncompleteBootstrap=true", "/p:BootstrapProductRole=" + profile,
            "/p:BootstrapGeneratedDir=" + generated, "/p:OutDir=" + output + "\\", "/p:IntDir=" + intermediate + "\\",
            "/p:TargetName=" + target, "/p:UseSharedCompilation=false", "/p:BuildInParallel=false",
            "/p:ImportDirectoryBuildProps=false", "/p:ImportDirectoryBuildTargets=false", "/p:EnableVcpkgArtifactsIntegration=false",
            "/p:DisableInstalledVCTargetsDefaultsUse=true", "/p:UserRootDir=" + user + "\\",
            "/p:ForceImportBeforeCppProps=", "/p:ForceImportAfterCppProps=", "/p:ForceImportAfterCppDefaultProps=",
            "/p:ForceImportBeforeCppTargets=", "/p:ForceImportAfterCppTargets="
        });
    }

    private IReadOnlyDictionary<string, string> FixedEnvironment(string profile)
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        // The measured Full Framework known-folder lookup needs SystemDrive
        // in this isolated map; derive only the actual OS Windows drive.
        var canonicalWindows = RetainedWindowsPath.RequireCanonicalPath(win, false);
        var drive = Path.GetPathRoot(canonicalWindows);
        if (drive is null || drive.Length != 3 || !char.IsAsciiLetter(drive[0]) || drive[1] != ':' || drive[2] != '\\')
            throw new InvalidDataException("Windows has no canonical local ASCII drive root for tracked compilation.");
        var commonData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(commonData))
            throw new InvalidDataException("Windows CommonApplicationData is unavailable for tracked compilation.");
        commonData = RetainedWindowsPath.RequireCanonicalPath(commonData, allowVolumeRoot: false);
        var arch = profile == "Main" && current!.Kind == Kind.MainOuter ? "x64" : "x86";
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["SystemRoot"] = win, ["WINDIR"] = win, ["ComSpec"] = Path.Combine(win, "System32", "cmd.exe"),
            ["SystemDrive"] = drive[..2].ToUpperInvariant(),
            ["ProgramData"] = commonData, ["ALLUSERSPROFILE"] = commonData,
            ["PATH"] = Path.Combine(vsRoot, "MSBuild", "Current", "Bin") + ";" + Path.Combine(vcRoot, "bin", "Hostx64", arch) + ";" + Path.Combine(sdkRoot, "bin", "10.0.26100.0", arch) + ";" + Path.Combine(win, "System32"),
            ["TEMP"] = temp, ["TMP"] = temp, ["MSBUILDDISABLENODEREUSE"] = "1"
        };
    }

    private void CreateDirectoryHeld(string path)
    {
        RequireAbsent(path);
        if (!CreateDirectory(path, IntPtr.Zero)) throw new IOException("A fixed review directory could not be created exclusively.", new Win32Exception(Marshal.GetLastWin32Error()));
        createdDirectories.Add(DirectoryIdentityLease.Open(path, stableNamespace: true));
    }
    private static string RequireLiteralCallerPath(string path)
    {
        var canonical = RetainedWindowsPath.RequireCanonicalPath(path, false);
        // Windows argv quoting does not neutralize MSBuild /p list separators,
        // percent escapes, property/item expressions or other downstream syntax.
        // Apply this conservative profile ONLY to caller coordinates; fixed
        // ProgramFiles(x86) tool coordinates have a separate named profile.
        if (canonical.Any(value => !char.IsLetterOrDigit(value) && value is not (' ' or '.' or '-' or '_' or '\\' or ':')))
            throw new InvalidDataException("Caller compiler coordinates must be MSBuild-literal paths.");
        return canonical;
    }
    private static void RequireAbsent(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new IOException("A fixed review coordinate already exists; preserve the original attempt.");
    }
    private static void RequireClosedDirectory(string path, IReadOnlyList<string> names)
    {
        var expected = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var entries = Directory.EnumerateFileSystemEntries(path).Take(names.Count + 1).ToArray();
        if (entries.Length != names.Count || entries.Any(entry => !expected.Remove(Path.GetFileName(entry))))
            throw new IOException("A fixed source/generated namespace differs from its named input set.");
        // The named files themselves are separately held and hashed. This
        // bounded enumeration is not a claim against future directory additions.
    }

    public void Dispose()
    {
        if (disposed) return;
        Enter();
        try
        {
            if (observing) throw new InvalidOperationException("The original observer is still running.");
            // Attach may itself have failed during OpenReview. That partial
            // owner must still clean up; a live attached owner must refuse
            // BEFORE any process/source/directory/input close is attempted.
            if (attached) inputs.RequireNoActiveCandidate(this);
            foreach (var attempt in attempts.Values)
                (attempt.Process ?? OwnedBuildProcess.FindFor(attempt.Id, attempt))?.RequireTerminalForRelease();
            var errors = new List<Exception>();
            foreach (var attempt in attempts.Values)
                try { (attempt.Process ?? OwnedBuildProcess.FindFor(attempt.Id, attempt))?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { nsisInputs?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { sources?.Dispose(); } catch (Exception error) { errors.Add(error); }
            for (var i = createdDirectories.Count - 1; i >= 0; i--)
                try { createdDirectories[i].Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
            {
                releaseFailed = true;
                throw new AggregateException("Compiler release failed; all closes were attempted and the original input seal remains retained.", errors);
            }
            if (attached) { inputs.ReleaseCompilerOwner(this); attached = false; }
            disposed = true;
            lock (registryGate) if (Retained.TryGetValue(inputs, out var same) && ReferenceEquals(same, this)) Retained.Remove(inputs);
            // No outputs, intermediate directories or temporary files are deleted.
        }
        finally { Monitor.Exit(gate); }
    }

    private static (string Sid, int Session) RequireOrdinaryOwner(string? expectedSid, int? expectedSession)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("Review compilation requires an ordinary x64 Windows host.");
        using var identity = WindowsIdentity.GetCurrent();
        using var self = Process.GetCurrentProcess();
        var session = self.SessionId;
        var sid = identity.User?.Value ?? throw new InvalidDataException("The actual review owner SID is unavailable.");
        if (session <= 0 || identity.ImpersonationLevel != TokenImpersonationLevel.None ||
            expectedSid is not null && sid != expectedSid || expectedSession.HasValue && session != expectedSession.Value)
            throw new InvalidDataException("The review compiler owner/session changed.");
        if (!GetTokenInformation(identity.AccessToken, 20, out var elevated, 4, out var returned) || returned != 4 || elevated != 0)
            throw new InvalidDataException("Review compilation must remain unelevated.");
        _ = GetTokenInformationSize(identity.AccessToken, 25, IntPtr.Zero, 0, out var bytes);
        if (bytes is < 16 or > 512) throw new InvalidDataException("The review integrity token is unavailable.");
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            if (!GetTokenInformationSize(identity.AccessToken, 25, buffer, bytes, out returned) || returned != bytes)
                throw new InvalidDataException("The review integrity token is unavailable.");
            var label = Marshal.ReadIntPtr(buffer); var count = GetSidSubAuthorityCount(label);
            if (count == IntPtr.Zero || Marshal.ReadByte(count) is < 1 or > 15 ||
                Marshal.ReadInt32(GetSidSubAuthority(label, (uint)(Marshal.ReadByte(count) - 1))) != 0x2000)
                throw new InvalidDataException("Review compilation requires the actual Medium integrity token.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return (sid, session);
    }

    public sealed class CompilerObservation
    {
        public Guid OperationId { get; }
        public string Operation { get; }
        public string State { get; }
        public int? ExitCode { get; }
        public string Stdout { get; }
        public string Stderr { get; }
        public bool StdoutTruncated { get; }
        public bool StderrTruncated { get; }
        public int StartError { get; }
        public string? StartCause { get; }
        public IReadOnlyList<string> CleanupErrors { get; }
        internal CompilerObservation(Guid id, string operation)
        {
            OperationId = id; Operation = operation; State = "PreparationFailed";
            Stdout = ""; Stderr = ""; StartCause = "NoAssociatedOwner"; CleanupErrors = Array.Empty<string>();
        }
        internal CompilerObservation(Guid id, string operation, OwnedBuildObservation actual)
        {
            OperationId = id; Operation = operation; State = actual.State.ToString(); ExitCode = actual.ExitCode;
            Stdout = Encoding.UTF8.GetString(actual.Stdout); Stderr = Encoding.UTF8.GetString(actual.Stderr);
            StdoutTruncated = actual.StdoutTruncated; StderrTruncated = actual.StderrTruncated;
            StartError = actual.StartError; StartCause = actual.StartCause;
            CleanupErrors = Array.AsReadOnly(actual.CleanupErrors.ToArray());
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int bytes, out int returned);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformationSize(SafeAccessTokenHandle token, int kind, IntPtr value, int bytes, out int returned);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
}
