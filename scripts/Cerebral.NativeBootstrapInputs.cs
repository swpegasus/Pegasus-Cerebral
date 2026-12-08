#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Pegasus.SharedInstallerPublication.V1;

namespace Cerebral.NativeBootstrap.V1;

// Fixed generation coordinates and custody only. This does not authenticate a
// compiler, a source snapshot, a PE architecture, a signature or an output.
// Compile with the existing Pegasus.DirectoryIdentity.cs source, not a second
// native directory-identity implementation. No runtime compiler is used here.
public sealed class NativeBootstrapInputs : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, DirectoryIdentityLease> directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HeldFile> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Profile main, worker;
    private bool borrowed, disposed;
    private object? compilerOwner;
    private bool compilerCapture;
    private StructuralInspection? activeInspection;
    private readonly Dictionary<string, UnsignedDeltaCandidate> deltaCandidates = new(StringComparer.Ordinal);

    // Mechanical precondition only. A candidate is never an admitted compiler
    // input or a signer/publisher grant, and a certificate-shaped tail is not
    // evidence of a cryptographically valid signature.
    internal UnsignedDeltaCandidate CreateUnsignedDeltaCandidate(object? expectedCompiler, string profile, string release)
    {
        ValidateRelease(release);
        lock (gate)
        {
            RequireCompilerEntry(expectedCompiler);
            if (compilerOwner is not null || expectedCompiler is not null)
                throw new InvalidOperationException("This mechanical precondition requires unattached inputs; compiler-owner integration is not implemented.");
            return CreateDeltaCandidateCore(expectedCompiler, profile, release);
        }
    }

    internal UnsignedDeltaCandidate? FindUnsignedDeltaCandidate(object? expectedCompiler, string profile)
    {
        lock (gate)
        {
            RequireCompilerEntry(expectedCompiler);
            if (compilerOwner is not null || expectedCompiler is not null)
                throw new InvalidOperationException("This mechanical precondition requires unattached inputs; compiler-owner integration is not implemented.");
            return FindDeltaCandidateCore(expectedCompiler, profile);
        }
    }

    // Separate internal custody route. The actual CompilerOwner proves its
    // original successful stages before entering; an object seal alone is not
    // process success, signing authority, or a public qualification witness.
    internal UnsignedDeltaCandidate CreateCompilerOwnedCandidate(object expectedCompiler, string profile, string release)
    {
        ValidateRelease(release);
        lock (gate)
        {
            RequireAttachedCompiler(expectedCompiler);
            return CreateDeltaCandidateCore(expectedCompiler, profile, release);
        }
    }
    internal UnsignedDeltaCandidate? FindCompilerOwnedCandidate(object expectedCompiler, string profile)
    {
        lock (gate)
        {
            RequireAttachedCompiler(expectedCompiler);
            return FindDeltaCandidateCore(expectedCompiler, profile);
        }
    }
    internal void RequireNoActiveCandidate(object expectedCompiler)
    {
        lock (gate)
        {
            RequireAttachedCompiler(expectedCompiler);
            foreach (var candidate in deltaCandidates.Values)
                if (!candidate.IsReleased) throw new InvalidOperationException("Release the original candidate before compiler start or release.");
        }
    }
    private void RequireAttachedCompiler(object expectedCompiler)
    {
        ArgumentNullException.ThrowIfNull(expectedCompiler);
        RequireCompilerEntry(expectedCompiler);
        if (!ReferenceEquals(compilerOwner, expectedCompiler))
            throw new InvalidOperationException("The original attached compiler owner is required.");
    }
    private UnsignedDeltaCandidate CreateDeltaCandidateCore(object? expectedCompiler, string profile, string release)
    {
        var p = Select(profile);
        if (!p.GuardCaptureAttempted || !p.InnerCaptureAttempted || !p.OuterCaptureAttempted)
            throw new InvalidOperationException("The original profile outputs are not retained.");
        if (deltaCandidates.ContainsKey(profile)) throw new InvalidOperationException("The candidate was already attempted; no retry is permitted.");
        var candidate = new UnsignedDeltaCandidate(this, expectedCompiler, profile, release);
        deltaCandidates.Add(profile, candidate); // root custody BEFORE the first candidate effect
        candidate.Initialize();
        return candidate;
    }
    private UnsignedDeltaCandidate? FindDeltaCandidateCore(object? expectedCompiler, string profile)
    {
        _ = Select(profile);
        if (!deltaCandidates.TryGetValue(profile, out var candidate)) return null;
        if (!candidate.IsBoundTo(expectedCompiler))
            throw new InvalidOperationException("The candidate belongs to a different original owner.");
        return candidate;
    }

    internal sealed class UnsignedDeltaObservation
    {
        private readonly UnsignedDeltaCandidate owner;
        public string CandidatePath { get; }
        public string NativeFileIdentity { get; }
        public long OriginalLength { get; }
        public string OriginalSha256 { get; }
        public long CandidateLength { get; }
        public string CandidateSha256 { get; }
        internal UnsignedDeltaObservation(UnsignedDeltaCandidate owner, string path, string identity,
            long originalLength, string originalSha, long candidateLength, string candidateSha)
        {
            this.owner = owner; CandidatePath = path; NativeFileIdentity = identity;
            OriginalLength = originalLength; OriginalSha256 = originalSha;
            CandidateLength = candidateLength; CandidateSha256 = candidateSha;
        }
        public void RequireCurrent() => owner.RequireObservation(this);
        internal void WithReadOnlyFile(Action<SafeFileHandle> inspect) => owner.WithFinalFile(this, inspect);
    }

    // Separate from files: transition bytes may change and cannot acquire the
    // immutable-input map's authority. The enclosing Inputs roots failed and
    // partial attempts until an explicit, writer-excluding Dispose succeeds.
    internal sealed class UnsignedDeltaCandidate : IDisposable
    {
        private readonly NativeBootstrapInputs owner;
        private readonly object? compiler;
        private readonly string profile, release, sourcePath, managedPath, innerPath, identityPath;
        private readonly HeldFile source;
        private FileStream? writer;
        private HeldFile? transition, final;
        private string? nativeIdentity;
        private bool initializationAttempted, initialized, observationAttempted, released;
        private PeDeltaFields originalFields;
        private UnsignedDeltaObservation? active;
        public string CandidatePath { get; }
        internal bool IsReleased => released;
        internal bool IsBoundTo(object? expectedCompiler) => ReferenceEquals(compiler, expectedCompiler);

        internal UnsignedDeltaCandidate(NativeBootstrapInputs owner, object? compiler, string profile, string release)
        {
            this.owner = owner; this.compiler = compiler; this.profile = profile; this.release = release;
            var p = owner.Select(profile);
            sourcePath = Path.Combine(p.Root, profile == "Main" ? "Cerebral-Setup.exe" : "Cerebral-Worker-Setup.exe");
            managedPath = p.Managed; innerPath = Path.Combine(p.Root, "inner-installer.exe");
            identityPath = Path.Combine(p.OuterDirectory, "bootstrap-identity.json");
            CandidatePath = Path.Combine(p.Root, "outer-candidate.exe");
            source = owner.RequireFile(sourcePath);
        }
        private void RequireEntry()
        {
            if (!System.Threading.Monitor.IsEntered(owner.gate)) throw new InvalidOperationException("The original input gate is required.");
            ObjectDisposedException.ThrowIf(released, this);
            owner.RequireCompilerEntry(compiler);
            if (!ReferenceEquals(owner.compilerOwner, compiler) ||
                !owner.deltaCandidates.TryGetValue(profile, out var same) || !ReferenceEquals(same, this))
                throw new InvalidOperationException("The original candidate owner is required.");
        }
        internal void RequireRelease(string expectedRelease)
        {
            lock (owner.gate)
            {
                RequireEntry();
                if (!StringComparer.Ordinal.Equals(release, expectedRelease))
                    throw new InvalidOperationException("The candidate belongs to a different selected release.");
            }
        }
        private OuterReader Inspect(HeldFile file)
        {
            var reader = new OuterReader(file);
            reader.Inspect(profile, release, owner.RequireFile(managedPath),
                owner.RequireFile(innerPath), owner.RequireFile(identityPath));
            return reader;
        }
        internal void Initialize()
        {
            RequireEntry();
            if (initializationAttempted) throw new InvalidOperationException("Candidate preparation was already attempted.");
            initializationAttempted = true;
            owner.RequireUnchanged(sourcePath);
            originalFields = Inspect(source).DeltaFields;
            if (originalFields.CertificateOffset != 0 || originalFields.CertificateBytes != 0) throw DeltaBad();
            owner.HoldAncestors(Path.GetDirectoryName(CandidatePath)!);
            // No automatic closes on failure: this object is already rooted.
            writer = new FileStream(CandidatePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            nativeIdentity = FileIdentity(writer.SafeFileHandle, CandidatePath);
            var buffer = new byte[65536];
            for (long offset = 0; offset < source.Length;)
            {
                var count = (int)Math.Min(buffer.Length, source.Length - offset);
                ReadExactRange(source.Handle, offset, buffer.AsSpan(0, count));
                writer.Write(buffer, 0, count); offset += count;
            }
            writer.Flush(true);
            transition = HeldFile.Open(CandidatePath, FileShare.ReadWrite, allowEmpty: true);
            RequireIdentity(transition);
            if (transition.Length != source.Length || transition.Sha256 != source.Sha256) throw DeltaBad();
            writer.Dispose(); writer = null;
            owner.RequireUnchanged(sourcePath);
            initialized = true;
        }
        private void RequireIdentity(HeldFile held)
        {
            // The transition's INITIAL length/hash are not immutable while a
            // writer is allowed. Bind its native object/path; freeze bytes only
            // after the final no-write-sharing reader has been acquired.
            if (nativeIdentity is null || held.Identity != nativeIdentity ||
                FileIdentity(held.Handle, CandidatePath) != nativeIdentity) throw DeltaBad();
        }
        private void CaptureReadOnly()
        {
            if (transition is null) throw new InvalidOperationException("The original transition handle is unavailable.");
            RequireIdentity(transition);
            // A writer still open anywhere makes this acquisition fail. The
            // transition (and original) stay held; no close/reopen workaround.
            final ??= HeldFile.Open(CandidatePath, allowEmpty: true);
            RequireIdentity(final);
            transition.Dispose(); transition = null; // final reader ALREADY owns the same object
        }
        internal void WithDeltaObservation(Action<object> inspect)
        {
            ArgumentNullException.ThrowIfNull(inspect);
            lock (owner.gate)
            {
                RequireEntry();
                if (!initialized || observationAttempted) throw new InvalidOperationException("The delta observation is unavailable or already attempted.");
                observationAttempted = true; // failure never permits comparison/signing replay
                CaptureReadOnly();
                owner.RequireUnchanged(sourcePath);
                CompareDelta(Inspect(final!).DeltaFields);
                var observation = new UnsignedDeltaObservation(this, CandidatePath, final!.Identity,
                    source.Length, source.Sha256, final.Length, final.Sha256);
                active = observation; owner.borrowed = true;
                Exception? primary = null;
                try { inspect(observation); }
                catch (Exception error) { primary = error; throw; }
                finally
                {
                    try { RequireObservation(observation); }
                    catch (Exception cleanup)
                    {
                        if (primary is not null) throw new AggregateException("Delta callback and custody revalidation failed.", primary, cleanup);
                        throw;
                    }
                    finally { active = null; owner.borrowed = false; }
                }
            }
        }
        internal void RequireObservation(UnsignedDeltaObservation observation)
        {
            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(released, this);
                owner.RequireHeld();
                if (!owner.borrowed || !ReferenceEquals(active, observation) ||
                    !ReferenceEquals(owner.compilerOwner, compiler) || final is null)
                    throw new InvalidOperationException("The delta observation is outside its original live borrow.");
                owner.RequireUnchanged(sourcePath); final.RequireAt(CandidatePath);
                if (HashRange(final.Handle, 0, final.Length) != final.Sha256) throw DeltaBad();
            }
        }
        internal void WithFinalFile(UnsignedDeltaObservation observation, Action<SafeFileHandle> inspect)
        {
            ArgumentNullException.ThrowIfNull(inspect);
            lock (owner.gate)
            {
                // Expired scope refuses before acquiring any new file handle.
                RequireObservation(observation);
                HeldFile? borrow = null;
                Exception? primary = null;
                var cleanupErrors = new List<Exception>();
                try
                {
                    // Keep the original final reader and stable namespace
                    // private/held. The callback may dispose ONLY this separate
                    // no-write/no-delete reader, never our custody-owning one.
                    borrow = HeldFile.Open(CandidatePath, FileShare.Read);
                    if (borrow.Identity != final!.Identity || borrow.Length != final.Length || borrow.Sha256 != final.Sha256)
                        throw DeltaBad();
                    inspect(borrow.Handle);
                }
                catch (Exception error) { primary = error; }
                finally
                {
                    // Both must run even when the callback closed its reader
                    // or either cleanup step fails. Revalidate the ORIGINAL;
                    // an already-closed borrower is an allowed callback result.
                    try { borrow?.Dispose(); } catch (Exception error) { cleanupErrors.Add(error); }
                    try { RequireObservation(observation); } catch (Exception error) { cleanupErrors.Add(error); }
                }
                if (cleanupErrors.Count != 0)
                {
                    if (primary is not null) cleanupErrors.Insert(0, primary);
                    throw new AggregateException("Final-file callback, borrower release or original custody revalidation failed.", cleanupErrors);
                }
                if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
            }
        }
        private void CompareDelta(PeDeltaFields fields)
        {
            var candidate = final!;
            if (fields.Checksum != originalFields.Checksum || fields.SecurityDirectory != originalFields.SecurityDirectory) throw DeltaBad();
            var certificateOffset = checked((source.Length + 7) & ~7L);
            var tableBytes = (long)fields.CertificateBytes;
            if (fields.CertificateOffset != certificateOffset || tableBytes < 16 || (tableBytes & 7) != 0 ||
                certificateOffset > candidate.Length || tableBytes != candidate.Length - certificateOffset) throw DeltaBad();
            var certificate = ReadBounded(candidate, certificateOffset, 8);
            var recordBytes = (long)U32(certificate, 0);
            if (recordBytes <= 8 || recordBytes > tableBytes || checked((recordBytes + 7) & ~7L) != tableBytes ||
                U16(certificate, 4) != 0x0200 || U16(certificate, 6) != 0x0002) throw DeltaBad();
            RequireZeros(candidate, source.Length, certificateOffset - source.Length);
            RequireZeros(candidate, certificateOffset + recordBytes, tableBytes - recordBytes);
            var left = new byte[65536]; var right = new byte[65536];
            for (long offset = 0; offset < source.Length;)
            {
                var count = (int)Math.Min(left.Length, source.Length - offset);
                ReadExactRange(source.Handle, offset, left.AsSpan(0, count));
                ReadExactRange(candidate.Handle, offset, right.AsSpan(0, count));
                for (var i = 0; i < count; i++)
                {
                    var position = offset + i;
                    if (position >= fields.Checksum && position < fields.Checksum + 4 ||
                        position >= fields.SecurityDirectory && position < fields.SecurityDirectory + 8) continue;
                    if (left[i] != right[i]) throw DeltaBad();
                }
                offset += count;
            }
        }
        private static void RequireZeros(HeldFile file, long offset, long bytes)
        {
            if (bytes < 0 || bytes > 7) throw DeltaBad();
            foreach (var value in ReadBounded(file, offset, (int)bytes)) if (value != 0) throw DeltaBad();
        }
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (released) return;
                RequireEntry();
                // Explicit abandonment is mechanical release, not delta credit
                // or evidence that a future signer PROCESS has settled. No
                // process is started/admitted by this nonpublic precondition.
                if (writer is not null)
                {
                    transition ??= HeldFile.Open(CandidatePath, FileShare.ReadWrite, allowEmpty: true);
                    RequireIdentity(transition);
                    writer.Dispose(); writer = null;
                }
                if (transition is not null) CaptureReadOnly();
                final?.Dispose(); final = null;
                released = true; // record remains in owner's one-use map
            }
        }
    }

    private static InvalidDataException DeltaBad() => new("The candidate differs outside the permitted unsigned PE certificate delta.");
    internal readonly struct PeDeltaFields
    {
        internal readonly long Checksum, SecurityDirectory;
        internal readonly uint CertificateOffset, CertificateBytes;
        internal PeDeltaFields(long checksum, long directory, uint offset, uint bytes)
        { Checksum = checksum; SecurityDirectory = directory; CertificateOffset = offset; CertificateBytes = bytes; }
    }

    private static ushort U16(byte[] b, int o) => (ushort)((uint)b[o] | (uint)b[o + 1] << 8);
    private static uint U32(byte[] b, int o) => (uint)b[o] | (uint)b[o + 1] << 8 | (uint)b[o + 2] << 16 | (uint)b[o + 3] << 24;
    private static void ReadExactRange(SafeFileHandle handle, long offset, Span<byte> bytes)
    {
        var done = 0;
        while (done < bytes.Length)
        {
            var count = RandomAccess.Read(handle, bytes[done..], offset + done);
            if (count <= 0) throw new InvalidDataException("A held bootstrap range is truncated.");
            done += count;
        }
    }
    private static byte[] ReadBounded(HeldFile file, long offset, int length)
    {
        if (length < 0 || length > 65536 || offset < 0 || offset > file.Length || length > file.Length - offset) throw DeltaBad();
        var bytes = new byte[length]; ReadExactRange(file.Handle, offset, bytes); return bytes;
    }
    private static void RequireFileLength(long length, bool allowEmpty)
    {
        if (length < (allowEmpty ? 0 : 1) || length > 512L * 1024 * 1024)
            throw new InvalidDataException("Bootstrap input length is outside its bound.");
    }

    // Current-byte inspection is deliberately separate from captured compiler
    // output. No compiler owner, attempted stage, candidate or trust is restored.
    public static void WithPassiveCurrentOuterInspection(string profile, string workspace,
        string managedVerifier, string expectedRelease, long expectedManagedLength,
        string expectedManagedSha256, Action<PassiveCurrentOuterObservation> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        new PassiveCurrentOuterScope(profile, workspace, managedVerifier, expectedRelease,
            expectedManagedLength, expectedManagedSha256).Run(inspect);
    }

    // Snapshot fields remain data after return. Currentness and read borrows
    // require the exact active scope; this type grants no execution or trust.
    public sealed class PassiveCurrentOuterObservation
    {
        private readonly PassiveCurrentOuterScope owner;
        public string Profile { get; }
        public string ReleaseVersion { get; }
        public string Machine { get; }
        public string OuterPath { get; }
        public string NativeFileIdentity { get; }
        public long Length { get; }
        public string Sha256 { get; }
        public long ManagedVerifierLength { get; }
        public string ManagedVerifierSha256 { get; }
        public long InnerInstallerLength { get; }
        public string InnerInstallerSha256 { get; }
        public long IdentityLength { get; }
        public string IdentitySha256 { get; }

        internal PassiveCurrentOuterObservation(PassiveCurrentOuterScope owner)
        {
            this.owner = owner;
            Profile = owner.Profile; ReleaseVersion = owner.ReleaseVersion;
            Machine = Profile == "Main" ? "AMD64" : "I386";
            OuterPath = owner.OuterPath; NativeFileIdentity = owner.OuterIdentity;
            Length = owner.OuterLength; Sha256 = owner.OuterSha256;
            ManagedVerifierLength = owner.ManagedLength; ManagedVerifierSha256 = owner.ManagedSha256;
            InnerInstallerLength = owner.InnerLength; InnerInstallerSha256 = owner.InnerSha256;
            IdentityLength = owner.IdentityLength; IdentitySha256 = owner.IdentitySha256;
        }

        public void RequireCurrent() => owner.RequireCurrent(this);

        // The kind is closed; it is never a caller-supplied pathname. The handle
        // is a separate synchronous borrow, not any original custody handle.
        public void WithReadOnlyFile(string kind, Action<SafeFileHandle> inspect) =>
            owner.WithReadOnlyFile(this, kind, inspect);
    }

    internal sealed class PassiveCurrentOuterScope
    {
        private readonly object gate = new();
        private readonly Dictionary<string, DirectoryIdentityLease> directories = new(StringComparer.OrdinalIgnoreCase);
        private readonly HeldFile?[] files = new HeldFile?[4];
        private readonly string[] paths;
        private readonly long expectedManagedLength;
        private readonly string expectedManagedSha256;
        private bool entered, active, borrowingFile;
        private PassiveCurrentOuterObservation? observation;
        private Exception? custodyFailure;
        internal string Profile { get; }
        internal string ReleaseVersion { get; }
        internal string OuterPath => paths[0];
        internal string OuterIdentity => files[0]!.Identity;
        internal long OuterLength => files[0]!.Length;
        internal string OuterSha256 => files[0]!.Sha256;
        internal long ManagedLength => files[1]!.Length;
        internal string ManagedSha256 => files[1]!.Sha256;
        internal long InnerLength => files[2]!.Length;
        internal string InnerSha256 => files[2]!.Sha256;
        internal long IdentityLength => files[3]!.Length;
        internal string IdentitySha256 => files[3]!.Sha256;

        internal PassiveCurrentOuterScope(string profile, string workspace, string managedVerifier,
            string release, long managedLength, string managedSha256)
        {
            if (profile is not ("Main" or "Worker"))
                throw new InvalidDataException("Only the fixed passive Main and Worker profiles exist.");
            ValidateRelease(release); RequireFileLength(managedLength, allowEmpty: false);
            if (managedSha256 is null || managedSha256.Length != 64)
                throw new InvalidDataException("An exact lowercase managed input digest is required.");
            foreach (var value in managedSha256)
                if (value is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                    throw new InvalidDataException("An exact lowercase managed input digest is required.");
            var root = Canonical(workspace); var managed = Canonical(managedVerifier);
            if (!Path.GetFileName(managed).Equals("managed-verifier.exe", StringComparison.Ordinal))
                throw new InvalidDataException("The passive managed input has the wrong fixed name.");
            var profileRoot = Path.Combine(root, profile == "Main" ? "main" : "worker");
            paths = new[] { Path.Combine(profileRoot, profile == "Main" ? "Cerebral-Setup.exe" : "Cerebral-Worker-Setup.exe"),
                managed, Path.Combine(profileRoot, "inner-installer.exe"),
                Path.Combine(profileRoot, "outer", "bootstrap-identity.json") };
            for (var index = 0; index < paths.Length; index++) paths[index] = Canonical(paths[index]);
            Profile = profile; ReleaseVersion = release;
            expectedManagedLength = managedLength; expectedManagedSha256 = managedSha256;
        }

        internal void Run(Action<PassiveCurrentOuterObservation> inspect)
        {
            ArgumentNullException.ThrowIfNull(inspect);
            Exception? primary = null; var failures = new List<Exception>();
            // Synchronous callbacks cannot hand custody to another thread. A
            // blocked late observer sees expiry after this lock is released.
            lock (gate)
            {
                if (entered) throw new InvalidOperationException("A passive scope cannot be replayed.");
                entered = true;
                try
                {
                    foreach (var path in paths) HoldAncestors(directories, Path.GetDirectoryName(path)!);
                    for (var index = 0; index < paths.Length; index++) files[index] = HeldFile.Open(paths[index]);
                    var admissionFailures = new List<Exception>();
                    Revalidate(admissionFailures); ThrowPassiveFailures(null, admissionFailures);
                    if (ManagedLength != expectedManagedLength || ManagedSha256 != expectedManagedSha256)
                        throw new InvalidDataException("The passive managed input differs from the independently selected bytes.");
                    new OuterReader(files[0]!).Inspect(Profile, ReleaseVersion, files[1]!, files[2]!, files[3]!);
                    observation = new PassiveCurrentOuterObservation(this); active = true;
                    inspect(observation);
                }
                catch (Exception error) { primary = error; }
                finally
                {
                    // Check every retained object independently, even after
                    // partial admission or a failing callback, before closing.
                    if (custodyFailure is not null) failures.Add(custodyFailure);
                    Revalidate(failures); active = false; observation = null;
                    foreach (var file in files)
                        if (file is not null) try { file.Dispose(); } catch (Exception error) { failures.Add(error); }
                    foreach (var directory in directories.Values)
                        try { directory.Dispose(); } catch (Exception error) { failures.Add(error); }
                }
            }
            ThrowPassiveFailures(primary, failures);
        }

        internal void RequireCurrent(PassiveCurrentOuterObservation expected)
        {
            lock (gate)
            {
                if (!active || !ReferenceEquals(observation, expected))
                    throw new InvalidOperationException("The passive observation is outside its original synchronous scope.");
                if (custodyFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(custodyFailure).Throw();
                var failures = new List<Exception>(); Revalidate(failures);
                if (failures.Count != 0) RememberCustodyFailure(new AggregateException("Passive custody revalidation failed.", failures));
                ThrowPassiveFailures(null, failures);
            }
        }

        internal void WithReadOnlyFile(PassiveCurrentOuterObservation expected, string kind,
            Action<SafeFileHandle> inspect)
        {
            ArgumentNullException.ThrowIfNull(inspect);
            lock (gate)
            {
                RequireCurrent(expected); // Expiry refuses before any new open.
                if (borrowingFile) throw new InvalidOperationException("A passive file borrow is already active.");
                var index = kind switch
                {
                    "outer" => 0, "managed" => 1, "inner" => 2, "identity" => 3,
                    _ => throw new InvalidDataException("The passive file kind is not one of the four retained inputs.")
                };
                HeldFile? borrow = null; Exception? primary = null; var failures = new List<Exception>();
                var callbackEntered = false;
                borrowingFile = true;
                try
                {
                    var original = files[index]!;
                    borrow = HeldFile.Open(paths[index]);
                    if (borrow.Identity != original.Identity || borrow.Length != original.Length || borrow.Sha256 != original.Sha256)
                        throw new InvalidDataException("The passive read borrow differs from its retained original.");
                    callbackEntered = true; inspect(borrow.Handle);
                }
                catch (Exception error)
                {
                    primary = error;
                    if (!callbackEntered) RememberCustodyFailure(error);
                }
                finally
                {
                    // The callback may close its borrow. Never require that
                    // borrow to remain open or expose an original owned handle.
                    if (borrow is not null) try { borrow.Dispose(); }
                        catch (Exception error) { failures.Add(error); RememberCustodyFailure(error); }
                    // Recheck originals even if disposal already poisoned the
                    // scope; a caught custody error can never restore success.
                    var recheck = new List<Exception>(); Revalidate(recheck);
                    if (recheck.Count != 0)
                    {
                        var error = new AggregateException("Passive originals failed their post-borrow check.", recheck);
                        failures.Add(error); RememberCustodyFailure(error);
                    }
                    borrowingFile = false;
                }
                ThrowPassiveFailures(primary, failures);
            }
        }

        private void RememberCustodyFailure(Exception error) => custodyFailure = custodyFailure is null ? error :
            new AggregateException("Multiple passive custody observations failed.", custodyFailure, error);

        private void Revalidate(List<Exception> failures)
        {
            foreach (var pair in directories)
                try { pair.Value.AssertAt(pair.Key); } catch (Exception error) { failures.Add(error); }
            for (var index = 0; index < files.Length; index++)
            {
                var file = files[index]; if (file is null) continue;
                try
                {
                    file.RequireAt(paths[index]);
                    if (HashRange(file.Handle, 0, file.Length) != file.Sha256)
                        throw new InvalidDataException("The passive retained bytes changed.");
                }
                catch (Exception error) { failures.Add(error); }
            }
        }
    }

    private static void ThrowPassiveFailures(Exception? primary, List<Exception> failures)
    {
        if (primary is null && failures.Count == 0) return;
        if (primary is not null && failures.Count == 0)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        if (primary is null && failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        var all = new List<Exception>(); if (primary is not null) all.Add(primary); all.AddRange(failures);
        throw new AggregateException("Passive inspection, revalidation or release failed; preserve every original outcome.", all);
    }

    /// <summary>Structural facts over one live retained input set, not a trust or
    /// execution grant. The observation expires when its synchronous borrow ends;
    /// it cannot qualify different final signed bytes or later installation.</summary>
    public sealed class StructuralInspection
    {
        private readonly NativeBootstrapInputs owner;
        internal readonly object? Compiler;
        internal readonly string ManagedPath, InnerPath, IdentityPath;
        public string Profile { get; }
        public string ReleaseVersion { get; }
        public string Machine { get; }
        public string OuterPath { get; }
        public string NativeFileIdentity { get; }
        public long Length { get; }
        public string Sha256 { get; }
        public long ManagedVerifierLength { get; }
        public string ManagedVerifierSha256 { get; }
        public long InnerInstallerLength { get; }
        public string InnerInstallerSha256 { get; }
        public long IdentityLength { get; }
        public string IdentitySha256 { get; }
        internal StructuralInspection(NativeBootstrapInputs owner, object? compiler, string profile,
            string release, string[] paths, string identity, long length, string sha,
            long managedLength, string managedSha, long innerLength, string innerSha,
            long identityLength, string identitySha)
        {
            this.owner = owner; Compiler = compiler;
            ManagedPath = paths[1]; InnerPath = paths[2]; IdentityPath = paths[3];
            Profile = profile; ReleaseVersion = release; Machine = profile == "Main" ? "AMD64" : "I386";
            OuterPath = paths[0]; NativeFileIdentity = identity; Length = length; Sha256 = sha;
            ManagedVerifierLength = managedLength; ManagedVerifierSha256 = managedSha;
            InnerInstallerLength = innerLength; InnerInstallerSha256 = innerSha;
            IdentityLength = identityLength; IdentitySha256 = identitySha;
        }
        public void RequireCurrent() => owner.RequireCurrentInspection(this);
    }

    // Internal custody/parser seam; it makes no compiler-success claim. Only the
    // sealed compiler owner's public wrapper establishes actual stage lineage.
    internal void WithCapturedOuterInspection(object? expectedCompiler, string profile, string expectedRelease,
        Action<StructuralInspection> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        ValidateRelease(expectedRelease);
        lock (gate)
        {
            RequireCompilerEntry(expectedCompiler);
            if (!ReferenceEquals(compilerOwner, expectedCompiler))
                throw new InvalidOperationException("The original compiler input owner is required.");
            var p = Select(profile);
            if (!p.GuardCaptureAttempted || !p.InnerCaptureAttempted || !p.OuterCaptureAttempted)
                throw new InvalidOperationException("All three actual profile outputs must be retained.");
            var paths = new[] { Path.Combine(p.Root, profile == "Main" ? "Cerebral-Setup.exe" : "Cerebral-Worker-Setup.exe"),
                p.Managed, Path.Combine(p.Root, "inner-installer.exe"), Path.Combine(p.OuterDirectory, "bootstrap-identity.json") };
            foreach (var path in paths) RequireUnchanged(path);
            var outer = RequireFile(paths[0]); var managed = RequireFile(paths[1]);
            var inner = RequireFile(paths[2]); var identity = RequireFile(paths[3]);
            new OuterReader(outer).Inspect(profile, expectedRelease, managed, inner, identity);
            var observation = new StructuralInspection(this, expectedCompiler, profile, expectedRelease, paths,
                outer.Identity, outer.Length, outer.Sha256, managed.Length, managed.Sha256,
                inner.Length, inner.Sha256, identity.Length, identity.Sha256);
            borrowed = true; activeInspection = observation;
            Exception? primary = null;
            try { inspect(observation); }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                try { RequireCurrentInspection(observation); }
                catch (Exception cleanup)
                {
                    if (primary is not null) throw new AggregateException("Inspection callback and custody revalidation failed.", primary, cleanup);
                    throw;
                }
                finally { activeInspection = null; borrowed = false; }
            }
        }
    }

    private void RequireCurrentInspection(StructuralInspection observation)
    {
        lock (gate)
        {
            RequireHeld();
            if (!borrowed || !ReferenceEquals(activeInspection, observation) ||
                !ReferenceEquals(compilerOwner, observation.Compiler))
                throw new InvalidOperationException("The structural observation is outside its original live borrow.");
            RequireUnchanged(observation.OuterPath); RequireUnchanged(observation.ManagedPath);
            RequireUnchanged(observation.InnerPath); RequireUnchanged(observation.IdentityPath);
        }
    }

    private void RequireUnchanged(string path)
    {
        var file = RequireFile(path); file.RequireAt(path);
        if (HashRange(file.Handle, 0, file.Length) != file.Sha256)
            throw new InvalidDataException("Retained bootstrap bytes changed during structural inspection.");
    }

    private static void ValidateRelease(string release)
    {
        if (string.IsNullOrEmpty(release) || release.Length > 128 || !AsciiAlphaNumeric(release[0]))
            throw new InvalidDataException("An independently selected bounded release is required.");
        foreach (var c in release)
            if (!AsciiAlphaNumeric(c) && c != '.' && c != '_' && c != '-')
                throw new InvalidDataException("The selected release spelling is invalid.");
    }
    private static bool AsciiAlphaNumeric(char c) => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9';

    private static string HashRange(SafeFileHandle handle, long offset, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        while (length > 0)
        {
            var count = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(length, buffer.Length)), offset);
            if (count <= 0) throw new InvalidDataException("A retained bootstrap range is truncated.");
            hash.AppendData(buffer, 0, count); offset = checked(offset + count); length -= count;
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    // Bounded PE data reader. It never loads a module, extracts an executable or
    // follows an RVA through virtual padding. All metadata and payload intervals
    // are checked against both the file and the declared resource section.
    private sealed class OuterReader
    {
        private readonly HeldFile file;
        private readonly List<Section> sections = new();
        private readonly List<Interval> metadata = new(), payloads = new();
        private readonly HashSet<uint> directories = new();
        private readonly Dictionary<uint, string> names = new();
        private readonly Dictionary<uint, Resource> bootstrap = new();
        private uint resourceRva, resourceBytes;
        private long resourceFile;
        private int entries;
        private PeDeltaFields? deltaFields;
        internal PeDeltaFields DeltaFields => deltaFields ?? throw DeltaBad();
        private sealed class Section
        {
            internal readonly long Rva, Span, Raw, Bytes;
            internal Section(long rva, long span, long raw, long bytes) { Rva = rva; Span = span; Raw = raw; Bytes = bytes; }
        }
        private readonly struct Interval
        {
            internal readonly long Start, End;
            internal Interval(long start, long length) { Start = start; End = checked(start + length); }
            internal bool Overlaps(Interval other) => Start < other.End && other.Start < End;
        }
        private sealed class Resource
        {
            internal readonly long Offset, Bytes; internal readonly ushort Language;
            internal Resource(long offset, long bytes, ushort language) { Offset = offset; Bytes = bytes; Language = language; }
        }
        internal OuterReader(HeldFile file) { this.file = file; }
        private static InvalidDataException Bad() => new("The held native outer has invalid or ambiguous PE/bootstrap resources.");
        private static long End(long offset, long length, long limit)
        {
            if (offset < 0 || length < 0 || offset > limit || length > limit - offset) throw Bad();
            return offset + length;
        }
        private byte[] Read(long offset, int length)
        {
            End(offset, length, file.Length);
            if (length < 0 || length > 65536) throw Bad();
            var bytes = new byte[length];
            ReadExactRange(file.Handle, offset, bytes);
            return bytes;
        }
        private long Map(long rva, long length)
        {
            long? found = null;
            foreach (var s in sections)
            {
                if (rva < s.Rva || rva - s.Rva > s.Bytes || length > s.Bytes - (rva - s.Rva)) continue;
                if (found is not null) throw Bad();
                found = s.Raw + (rva - s.Rva); End(found.Value, length, file.Length);
            }
            return found ?? throw Bad();
        }
        internal void Inspect(string profile, string release, HeldFile managed, HeldFile inner, HeldFile identity)
        {
            var dos = Read(0, 64); if (U16(dos, 0) != 0x5a4d) throw Bad();
            var pe = (long)U32(dos, 60); if (pe < 64) throw Bad();
            var header = Read(pe, 24); if (U32(header, 0) != 0x4550) throw Bad();
            var machine = U16(header, 4); var count = U16(header, 6); var optionalBytes = U16(header, 20);
            var flags = U16(header, 22); var main = profile == "Main";
            if (machine != (main ? 0x8664 : 0x14c) || count < 1 || count > 96 ||
                (flags & 2) == 0 || (flags & 0x2000) != 0 || optionalBytes < (main ? 112 : 96) || optionalBytes > 512) throw Bad();
            var optional = Read(pe + 24, optionalBytes);
            if (U16(optional, 0) != (main ? 0x20b : 0x10b)) throw Bad();
            var dataStart = main ? 112 : 96; var number = U32(optional, dataStart - 4);
            if (number < 3 || number > 16 || dataStart + number * 8L > optionalBytes) throw Bad();
            if (number >= 5) deltaFields = new PeDeltaFields(pe + 24 + 64, pe + 24 + dataStart + 32,
                U32(optional, dataStart + 32), U32(optional, dataStart + 36));
            var sectionAlignment = U32(optional, 32); var fileAlignment = U32(optional, 36);
            var imageBytes = U32(optional, 56); var headerBytes = U32(optional, 60);
            var table = pe + 24 + optionalBytes; var tableEnd = End(table, count * 40L, file.Length);
            if (!PowerOfTwo(sectionAlignment) || !PowerOfTwo(fileAlignment) || fileAlignment > sectionAlignment ||
                fileAlignment > 65536 || (sectionAlignment < 4096 ? fileAlignment != sectionAlignment : fileAlignment < 512) ||
                imageBytes == 0 || headerBytes < tableEnd || headerBytes > file.Length ||
                headerBytes % fileAlignment != 0) throw Bad();
            // The supported outer is native. A CLR directory is not a bootstrap substitute.
            if (number > 14 && (U32(optional, dataStart + 14 * 8) != 0 || U32(optional, dataStart + 14 * 8 + 4) != 0)) throw Bad();
            for (var i = 0; i < count; i++)
            {
                var row = Read(table + i * 40L, 40);
                var rva = (long)U32(row, 12); var raw = (long)U32(row, 20); var bytes = (long)U32(row, 16);
                var span = Math.Max((long)U32(row, 8), bytes);
                if (span == 0 || rva < headerBytes || rva % sectionAlignment != 0 || End(rva, span, imageBytes) > imageBytes ||
                    bytes > 0 && (raw < headerBytes || raw % fileAlignment != 0 || bytes % fileAlignment != 0 ||
                        End(raw, bytes, file.Length) > file.Length)) throw Bad();
                var next = new Section(rva, span, raw, bytes);
                foreach (var prior in sections)
                    if (new Interval(rva, span).Overlaps(new(prior.Rva, prior.Span)) ||
                        bytes > 0 && prior.Bytes > 0 && new Interval(raw, bytes).Overlaps(new(prior.Raw, prior.Bytes))) throw Bad();
                sections.Add(next);
            }
            resourceRva = U32(optional, dataStart + 16); resourceBytes = U32(optional, dataStart + 20);
            if (resourceBytes < 16) throw Bad();
            resourceFile = Map(resourceRva, resourceBytes);
            Directory(0, 0, null, null);
            if (bootstrap.Count != 3 || !bootstrap.TryGetValue(101, out var m) || !bootstrap.TryGetValue(102, out var n) ||
                !bootstrap.TryGetValue(103, out var j) || m.Language != n.Language || m.Language != j.Language ||
                j.Bytes < 1 || j.Bytes > 65536 || j.Bytes != identity.Length ||
                HashRange(file.Handle, j.Offset, j.Bytes) != identity.Sha256) throw Bad();
            using var document = ParseIdentity(Read(j.Offset, (int)j.Bytes));
            var root = document.RootElement;
            Fields(root, "contract", "version", "productRole", "releaseVersion", "resources");
            if (Text(root, "contract") != "pegasus.windows-installer.bootstrap" ||
                root.GetProperty("version").ValueKind != JsonValueKind.Number ||
                !root.GetProperty("version").TryGetInt32(out var version) || version != 1 ||
                Text(root, "productRole") != "cerebral" || Text(root, "releaseVersion") != release) throw Bad();
            var records = root.GetProperty("resources");
            if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() != 2) throw Bad();
            var seen = new HashSet<uint>();
            foreach (var item in records.EnumerateArray())
            {
                Fields(item, "id", "name", "bytes", "sha256");
                if (item.GetProperty("id").ValueKind != JsonValueKind.Number ||
                    !item.GetProperty("id").TryGetUInt32(out var id) || (id != 101 && id != 102) || !seen.Add(id)) throw Bad();
                var input = id == 101 ? managed : inner; var resource = id == 101 ? m : n;
                if (Text(item, "name") != (id == 101 ? "managed-verifier.exe" : "inner-installer.exe") ||
                    item.GetProperty("bytes").ValueKind != JsonValueKind.Number ||
                    !item.GetProperty("bytes").TryGetInt64(out var length) || length != input.Length || length != resource.Bytes ||
                    Text(item, "sha256") != input.Sha256 || HashRange(file.Handle, resource.Offset, resource.Bytes) != input.Sha256) throw Bad();
            }
        }
        private static bool PowerOfTwo(uint x) => x != 0 && (x & (x - 1)) == 0;
        private static JsonDocument ParseIdentity(byte[] bytes)
        {
            try { return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 }); }
            catch (JsonException error) { throw new InvalidDataException("The retained bootstrap identity is malformed JSON.", error); }
        }
        private byte[] Relative(uint offset, int length)
        {
            End(offset, length, resourceBytes); return Read(resourceFile + offset, length);
        }
        private void Reserve(uint offset, long length)
        {
            End(offset, length, resourceBytes); if (length <= 0 || metadata.Count >= 4096) throw Bad();
            var range = new Interval(resourceFile + offset, length);
            foreach (var prior in metadata) if (range.Overlaps(prior)) throw Bad();
            foreach (var prior in payloads) if (range.Overlaps(prior)) throw Bad();
            metadata.Add(range);
        }
        private string Name(uint offset)
        {
            if (names.TryGetValue(offset, out var old)) return old;
            if ((offset & 1) != 0) throw Bad();
            var length = U16(Relative(offset, 2), 0); if (length == 0 || length > 255) throw Bad();
            Reserve(offset, 2 + length * 2L);
            var text = new UnicodeEncoding(false, false, true).GetString(Relative(checked(offset + 2), length * 2));
            if (text.IndexOf('\0') >= 0) throw Bad(); names.Add(offset, text); return text;
        }
        private void Directory(uint offset, int depth, uint? type, uint? id)
        {
            if (depth > 2 || (offset & 3) != 0 || !directories.Add(offset) || directories.Count > 512) throw Bad();
            var header = Relative(offset, 16); var named = U16(header, 12); var numeric = U16(header, 14);
            var count = named + numeric; entries = checked(entries + count); if (entries > 2048) throw Bad();
            Reserve(offset, 16 + count * 8L);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                var row = Relative(checked(offset + 16u + (uint)i * 8u), 8);
                var key = U32(row, 0); var namedKey = (key & 0x80000000) != 0;
                if (namedKey != (i < named) || !namedKey && key > ushort.MaxValue || depth == 2 && namedKey) throw Bad();
                var spelling = namedKey ? "n:" + Name(key & 0x7fffffff) : "i:" + key;
                if (!seen.Add(spelling)) throw Bad();
                var target = U32(row, 4); var child = target & 0x7fffffff;
                if ((target & 0x80000000) != 0)
                {
                    if (depth == 2) throw Bad();
                    Directory(child, depth + 1, depth == 0 && !namedKey ? key : type,
                        depth == 1 && !namedKey ? key : id);
                }
                else
                {
                    if (depth != 2 || (child & 3) != 0) throw Bad();
                    Reserve(child, 16); var data = Relative(child, 16);
                    var rva = U32(data, 0); var bytes = U32(data, 4);
                    if (bytes == 0 || rva < resourceRva || U32(data, 12) != 0) throw Bad();
                    End((long)rva - resourceRva, bytes, resourceBytes);
                    var start = Map(rva, bytes); var range = new Interval(start, bytes);
                    foreach (var prior in metadata) if (range.Overlaps(prior)) throw Bad();
                    foreach (var prior in payloads) if (range.Overlaps(prior)) throw Bad();
                    payloads.Add(range);
                    if (type == 10)
                    {
                        var resourceId = id.GetValueOrDefault();
                        if (id is null || resourceId is not (101 or 102 or 103) || (key != 0 && key != 1033) || U32(data, 8) != 0 ||
                            !bootstrap.TryAdd(resourceId, new Resource(start, bytes, (ushort)key))) throw Bad();
                    }
                }
            }
        }
        private static void Fields(JsonElement value, params string[] required)
        {
            if (value.ValueKind != JsonValueKind.Object) throw Bad();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject()) if (!names.Add(p.Name)) throw Bad();
            if (names.Count != required.Length) throw Bad();
            foreach (var name in required) if (!names.Contains(name)) throw Bad();
        }
        private static string Text(JsonElement value, string name) =>
            value.GetProperty(name).ValueKind == JsonValueKind.String ? value.GetProperty(name).GetString()! : throw Bad();
    }

    private sealed class Profile
    {
        internal readonly string Name, Root, Managed;
        internal bool HeaderAttempted, ResourcesAttempted, GuardCaptureAttempted, InnerCaptureAttempted, OuterCaptureAttempted;
        internal Profile(string name, string root, string managed) { Name = name; Root = root; Managed = managed; }
        internal string GuardDirectory => Path.Combine(Root, "guard");
        internal string OuterDirectory => Path.Combine(Root, "outer");
    }

    public sealed class ProfileInputs
    {
        public string Name { get; }
        public string ManagedVerifier { get; }
        public string GuardDirectory { get; }
        public string OuterDirectory { get; }
        public string InnerInstaller { get; }
        public string OuterInstaller { get; }
        internal ProfileInputs(string name, string managed, string root)
        {
            Name = name; ManagedVerifier = managed;
            GuardDirectory = Path.Combine(root, "guard"); OuterDirectory = Path.Combine(root, "outer");
            InnerInstaller = Path.Combine(root, "inner-installer.exe");
            OuterInstaller = Path.Combine(root, name == "Main" ? "Cerebral-Setup.exe" : "Cerebral-Worker-Setup.exe");
        }
    }

    private NativeBootstrapInputs(string root, string mainVerifier, string workerVerifier)
    {
        main = new Profile("Main", Path.Combine(root, "main"), mainVerifier);
        worker = new Profile("Worker", Path.Combine(root, "worker"), workerVerifier);
    }

    public static NativeBootstrapInputs OpenPair(string workspace, string mainVerifier, string workerVerifier)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native bootstrap custody requires Windows.");
        var root = Canonical(workspace);
        var mainPath = Canonical(mainVerifier); var workerPath = Canonical(workerVerifier);
        if (!Path.GetFileName(mainPath).Equals("managed-verifier.exe", StringComparison.Ordinal) ||
            !Path.GetFileName(workerPath).Equals("managed-verifier.exe", StringComparison.Ordinal) ||
            mainPath.Equals(workerPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Separate Main and Worker managed-verifier.exe inputs are required.");
        var owner = new NativeBootstrapInputs(root, mainPath, workerPath);
        try
        {
            // All directories already exist. This API does not create or
            // authorize a build workspace, alter ACLs, or claim private trust.
            foreach (var path in new[] { root, owner.main.Root, owner.main.GuardDirectory, owner.main.OuterDirectory,
                owner.worker.Root, owner.worker.GuardDirectory, owner.worker.OuterDirectory,
                Path.GetDirectoryName(mainPath)!, Path.GetDirectoryName(workerPath)! }) owner.HoldAncestors(path);
            var a = owner.Retain(mainPath); var b = owner.Retain(workerPath);
            if (a.Identity == b.Identity) throw new InvalidDataException("Main and Worker cannot share one native file object.");
            return owner;
        }
        catch (Exception original)
        {
            try { owner.Dispose(); } catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
            throw;
        }
    }

    // A callback is only a borrow, not evidence that a compiler completed.
    // The later real process owner must retain THIS object until every actual
    // child and drain is terminal, including failure/Unknown. No auto-runner,
    // task-returning callback or implicit disposal is provided by this unit.
    public void WithProfileInputs(string profile, Action<ProfileInputs> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        lock (gate)
        {
            RequireHeld();
            if (borrowed) throw new InvalidOperationException("Nested bootstrap input borrowing is not supported.");
            var selected = Select(profile);
            borrowed = true;
            try { inspect(new ProfileInputs(selected.Name, selected.Managed, selected.Root)); }
            finally { borrowed = false; }
        }
    }

    // Text is produced by the imported generators while the exact source
    // streams and namespace are held. It is data, never a custody descriptor.
    public void CreateGuardHeader(string profile, string text)
    {
        lock (gate)
        {
            RequireHeld(); var p = Select(profile);
            if (p.HeaderAttempted) throw new InvalidOperationException("The guard header creation was already attempted; preserve the original outcome.");
            p.HeaderAttempted = true;
            CreateHeld(Path.Combine(p.GuardDirectory, "PegasusGuardIdentity.generated.h"), text, 16384);
        }
    }

    public void RetainGuardOutput(string profile)
    {
        lock (gate)
        {
            RequireHeld(); RequireCaptureEntry(); var p = Select(profile);
            RequireFile(Path.Combine(p.GuardDirectory, "PegasusGuardIdentity.generated.h"));
            if (p.GuardCaptureAttempted) throw new InvalidOperationException("The guard capture was already attempted.");
            p.GuardCaptureAttempted = true;
            RetainOnce(Path.Combine(p.GuardDirectory, "PegasusBootstrap.dll"));
        }
    }

    public void RetainInnerOutput(string profile)
    {
        lock (gate)
        {
            RequireHeld(); RequireCaptureEntry(); var p = Select(profile);
            RequireFile(Path.Combine(p.GuardDirectory, "PegasusBootstrap.dll"));
            if (p.InnerCaptureAttempted) throw new InvalidOperationException("The inner capture was already attempted.");
            p.InnerCaptureAttempted = true;
            RetainOnce(Path.Combine(p.Root, "inner-installer.exe"));
        }
    }

    public void CreateResources(string profile, string identityText, string headerText, string resourceText)
    {
        lock (gate)
        {
            RequireHeld(); var p = Select(profile);
            RequireFile(Path.Combine(p.Root, "inner-installer.exe"));
            if (p.ResourcesAttempted) throw new InvalidOperationException("Resource creation was already attempted; preserve the original outcome.");
            p.ResourcesAttempted = true;
            CreateHeld(Path.Combine(p.OuterDirectory, "bootstrap-identity.json"), identityText, 65536);
            CreateHeld(Path.Combine(p.OuterDirectory, "BootstrapIdentity.generated.h"), headerText, 16384);
            CreateHeld(Path.Combine(p.OuterDirectory, "BootstrapResources.generated.rc"), resourceText, 16384);
        }
    }

    public void RetainOuterOutput(string profile)
    {
        lock (gate)
        {
            RequireHeld(); RequireCaptureEntry(); var p = Select(profile);
            RequireFile(Path.Combine(p.OuterDirectory, "bootstrap-identity.json"));
            RequireFile(Path.Combine(p.OuterDirectory, "BootstrapIdentity.generated.h"));
            RequireFile(Path.Combine(p.OuterDirectory, "BootstrapResources.generated.rc"));
            if (p.OuterCaptureAttempted) throw new InvalidOperationException("The outer capture was already attempted.");
            p.OuterCaptureAttempted = true;
            RetainOnce(Path.Combine(p.Root, p.Name == "Main" ? "Cerebral-Setup.exe" : "Cerebral-Worker-Setup.exe"));
        }
    }

    public string GetManagedSha256(string profile)
    {
        lock (gate) { RequireHeld(); return RequireFile(Select(profile).Managed).Sha256; }
    }

    private Profile Select(string profile) => profile switch
    {
        "Main" => main, "Worker" => worker,
        _ => throw new InvalidDataException("Only the fixed Main and Worker bootstrap profiles exist.")
    };

    // These internal methods are mechanical lifetime coupling, not admission
    // claims. Keeping signatures independent of the optional compiler facade
    // preserves the standalone Inputs+DirectoryIdentity compilation.
    internal string RequireCompilerEntry(object? expected)
    {
        lock (gate)
        {
            RequireHeld();
            if (borrowed) throw new InvalidOperationException("A compiler entry cannot run from an input borrow.");
            if (expected is not null && !ReferenceEquals(compilerOwner, expected))
                throw new InvalidOperationException("The compiler owner is not the original input owner.");
            return Path.GetDirectoryName(main.Root)!;
        }
    }

    internal string AttachCompilerOwner(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (gate)
        {
            RequireCompilerEntry(null);
            if (compilerOwner is not null) throw new InvalidOperationException("A compiler owner already holds these inputs.");
            foreach (var candidate in deltaCandidates.Values)
                if (!candidate.IsReleased) throw new InvalidOperationException("Release the original mechanical candidate before attaching a compiler owner.");
            var workspace = Path.GetDirectoryName(main.Root)!;
            compilerOwner = owner;
            return workspace;
        }
    }

    internal void ReleaseCompilerOwner(object owner)
    {
        lock (gate)
        {
            RequireCompilerEntry(owner);
            RequireNoActiveCandidate(owner);
            compilerOwner = null;
        }
    }

    internal ProfileInputs ReadCompilerInputs(object owner, string profile, bool outer)
    {
        lock (gate)
        {
            RequireCompilerEntry(owner);
            var p = Select(profile);
            if (outer)
            {
                RequireFile(Path.Combine(p.Root, "inner-installer.exe"));
                foreach (var name in new[] { "bootstrap-identity.json", "BootstrapIdentity.generated.h", "BootstrapResources.generated.rc" })
                    RequireFile(Path.Combine(p.OuterDirectory, name));
            }
            else RequireFile(Path.Combine(p.GuardDirectory, "PegasusGuardIdentity.generated.h"));
            return new ProfileInputs(p.Name, p.Managed, p.Root);
        }
    }

    internal ProfileInputs ReadCompilerInnerInputs(object owner, string profile)
    {
        lock (gate)
        {
            RequireCompilerEntry(owner); var p = Select(profile);
            RequireFile(Path.Combine(p.GuardDirectory, "PegasusBootstrap.dll"));
            return new ProfileInputs(p.Name, p.Managed, p.Root);
        }
    }
    internal void BorrowCompilerInnerInputs(object owner, string profile, Action<ProfileInputs, SafeFileHandle> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        lock (gate)
        {
            RequireCompilerEntry(owner); var p = Select(profile);
            var guard = RequireFile(Path.Combine(p.GuardDirectory, "PegasusBootstrap.dll"));
            borrowed = true;
            try { inspect(new ProfileInputs(p.Name, p.Managed, p.Root), guard.Handle); }
            finally { borrowed = false; }
        }
    }
    private enum CompilerOutput { Guard, Inner, Outer }
    internal void CaptureCompilerGuard(object owner, string profile) => CaptureCompilerOutput(owner, profile, CompilerOutput.Guard);
    internal void CaptureCompilerInner(object owner, string profile) => CaptureCompilerOutput(owner, profile, CompilerOutput.Inner);
    internal void CaptureCompilerOuter(object owner, string profile) => CaptureCompilerOutput(owner, profile, CompilerOutput.Outer);
    private void CaptureCompilerOutput(object owner, string profile, CompilerOutput output)
    {
        lock (gate)
        {
            RequireCompilerEntry(owner);
            if (compilerCapture) throw new InvalidOperationException("Compiler output capture cannot be nested.");
            compilerCapture = true;
            try
            {
                switch (output)
                {
                    case CompilerOutput.Guard: RetainGuardOutput(profile); break;
                    case CompilerOutput.Inner: RetainInnerOutput(profile); break;
                    case CompilerOutput.Outer: RetainOuterOutput(profile); break;
                    default: throw new InvalidOperationException("The compiler output kind is unknown.");
                }
            }
            finally { compilerCapture = false; }
        }
    }

    private void RequireCaptureEntry()
    {
        if (compilerOwner is not null && !compilerCapture)
            throw new InvalidOperationException("Only the same compiler owner's successful-terminal path may capture this output.");
    }

    private void HoldAncestors(string path) => HoldAncestors(directories, path);

    private static void HoldAncestors(Dictionary<string, DirectoryIdentityLease> directories, string path)
    {
        var chain = new Stack<string>();
        for (var cursor = Canonical(path); ; cursor = Path.GetDirectoryName(cursor)!)
        {
            if (directories.ContainsKey(cursor)) break;
            chain.Push(cursor);
            if (cursor.Equals(Path.GetPathRoot(cursor), StringComparison.OrdinalIgnoreCase)) break;
        }
        while (chain.Count != 0)
        {
            if (directories.Count >= 256) throw new InvalidDataException("Bootstrap directory custody exceeds its bound.");
            var next = chain.Pop();
            directories.Add(next, DirectoryIdentityLease.Open(next, stableNamespace: true));
        }
    }

    private HeldFile Retain(string path)
    {
        if (files.Count >= 16) throw new InvalidDataException("Bootstrap file custody exceeds its bound.");
        var held = HeldFile.Open(path);
        try { files.Add(path, held); return held; }
        catch { held.Dispose(); throw; }
    }

    private void RetainOnce(string path)
    {
        if (files.ContainsKey(path)) throw new InvalidOperationException("The original output is already retained; no recapture is permitted.");
        Retain(path);
    }

    private HeldFile RequireFile(string path) => files.TryGetValue(path, out var file) ? file :
        throw new InvalidOperationException("The preceding fixed input has not been retained.");

    private void CreateHeld(string path, string text, int max)
    {
        if (text is null) throw new InvalidDataException("Generated input text is absent.");
        var bytes = new UTF8Encoding(false, true).GetBytes(text);
        if (bytes.Length == 0 || bytes.Length > max || files.ContainsKey(path))
            throw new InvalidDataException("Generated input exceeds its fixed bound or already exists.");
        FileStream? writer = null;
        HeldFile? transition = null;
        HeldFile? candidate = null;
        Exception? failure = null;
        try
        {
            writer = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            writer.Write(bytes); writer.Flush(true);
            // Read/write share admits the existing writer; that reader keeps
            // no-delete custody while the writer closes. The final reader can
            // then deny both write and delete, with the SAME native file ID.
            transition = HeldFile.Open(path, FileShare.ReadWrite);
            writer.Dispose(); writer = null;
            if (files.Count >= 16) throw new InvalidDataException("Bootstrap file custody exceeds its bound.");
            candidate = HeldFile.Open(path);
            if (candidate.Identity != transition.Identity || candidate.Length != bytes.Length ||
                candidate.Sha256 != Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant())
                throw new InvalidDataException("Generated bytes or native identity changed during reader handoff.");
            // Only validated bytes become a preceding input for later stages.
            files.Add(path, candidate);
            candidate = null;
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            // A partial file is never removed, overwritten or retried here.
            var errors = new List<Exception>();
            try { writer?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { transition?.Dispose(); } catch (Exception error) { errors.Add(error); }
            try { candidate?.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
            {
                if (failure is not null) errors.Insert(0, failure);
                throw new AggregateException("Generated input release failed; preserve the files and original outcome.", errors);
            }
        }
    }

    private void RequireHeld()
    {
        if (disposed) throw new ObjectDisposedException(nameof(NativeBootstrapInputs));
        foreach (var pair in directories) pair.Value.AssertAt(pair.Key);
        foreach (var pair in files) pair.Value.RequireAt(pair.Key);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (borrowed) throw new InvalidOperationException("Cannot release bootstrap inputs during a borrow.");
            if (compilerOwner is not null) throw new InvalidOperationException("The original compiler owner still holds the bootstrap inputs.");
            foreach (var candidate in deltaCandidates.Values)
                if (!candidate.IsReleased) throw new InvalidOperationException("An original candidate still holds its custody; release it explicitly first.");
            disposed = true;
            var errors = new List<Exception>();
            foreach (var file in files.Values) try { file.Dispose(); } catch (Exception error) { errors.Add(error); }
            foreach (var directory in directories.Values) try { directory.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Bootstrap custody release failed; all closes were attempted.", errors);
        }
    }

    private static string Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new InvalidDataException("An absolute local bootstrap path is required.");
        var result = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (result.Length < 3 || result.Length > 500 || !char.IsAsciiLetter(result[0]) || result[1] != ':' || result[2] != '\\' ||
            !result.Equals(Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase) ||
            result.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0 || result.IndexOf(':', 2) >= 0)
            throw new InvalidDataException("Bootstrap inputs require canonical local-drive paths.");
        return result;
    }

    private sealed class HeldFile : IDisposable
    {
        private readonly FileStream stream;
        internal SafeFileHandle Handle => stream.SafeFileHandle;
        internal readonly string Identity, Sha256;
        internal readonly long Length;
        private HeldFile(FileStream stream, string identity, string sha256, long length)
        { this.stream = stream; Identity = identity; Sha256 = sha256; Length = length; }
        internal static HeldFile Open(string path, FileShare share = FileShare.Read, bool allowEmpty = false)
        {
            var handle = CreateFile(path, 0x80000000, (uint)share, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new IOException("Bootstrap input cannot be retained.", new Win32Exception(error)); }
            FileStream? stream = null;
            try
            {
                stream = new FileStream(handle, FileAccess.Read);
                var identity = FileIdentity(handle, path);
                var length = stream.Length;
                // Empty is used only to abandon an owned partial candidate;
                // every admitted original/compiler input keeps the default.
                RequireFileLength(length, allowEmpty);
                var sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                stream.Position = 0;
                return new HeldFile(stream, identity, sha, length);
            }
            catch { if (stream is null) handle.Dispose(); else stream.Dispose(); throw; }
        }
        internal void RequireAt(string path)
        {
            if (stream.SafeFileHandle.IsClosed || stream.Length != Length || FileIdentity(stream.SafeFileHandle, path) != Identity)
                throw new InvalidDataException("The retained bootstrap input changed identity or length.");
        }
        public void Dispose() => stream.Dispose();
    }

    private static string FileIdentity(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x410) != 0 || info.Links != 1)
            throw new InvalidDataException("Bootstrap input is not one plain single-link file.");
        var id = new byte[24];
        if (!GetFileInformationByHandleEx(handle, 18, id, id.Length)) throw new IOException("Bootstrap file identity is unavailable.");
        var nonzero = false;
        for (var index = 8; index < id.Length; index++) nonzero |= id[index] != 0;
        if (!nonzero) throw new InvalidDataException("Bootstrap input has no usable native file identity.");
        var text = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, 0);
        if (length < 7 || length >= text.Capacity || !text.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !text.ToString()[4..].Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Bootstrap input resolves through a different namespace.");
        return Convert.ToHexString(id);
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo
    {
        internal uint Attributes; internal FileTime Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo information);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, [Out] byte[] information, int bytes);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
}
