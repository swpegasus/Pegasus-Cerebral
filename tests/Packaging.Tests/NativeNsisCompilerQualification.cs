#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Pegasus.InstallerBuild.Shared;

namespace Cerebral.NativeBootstrap.Qualification;

// Fixed task-owned negative qualification, not a production compiler or toolchain
// admission API. Source holds are cooperative custody, not proof of loaded code.
public sealed class NativeNsisCompilerQualification : IDisposable
{
    private const string Root = @"C:\CodexProjects\Pegasus Cerebral";
    private const string ArchivePath = @"C:\CodexProjects\Pegasus Cortex\artifacts\dependencies\nsis-3.12.zip";
    private const string ArchiveSha = "56581f90db321581c5381193d796fffcf2d24b2f8fed2160a6c6a3baa67f2c4f";
    private const long ArchiveBytes = 2362938, ExpandedBytes = 7138790, CompressedBytes = 2292920;
    private const int ArchiveEntries = 441;
    private const string CompilerSha = "25d1aa7081db1a9de9690b59983f9652b7409a189c3444328cc1841eff693e8d";
    private const string LicenseSha = "388357c1215ff403c5ebde3a5ecd273e68f8b79a579996775245d1ee65442aba";
    private const string Marker = "CEREBRAL_NSIS_QUALIFICATION_EXPECTED_ERROR_01a12d3c";
    private const string ScriptText = "Unicode true\r\n!include \"${NSISDIR}\\Include\\LogicLib.nsh\"\r\nOutFile \"must-not-exist.exe\"\r\n!error \"" + Marker + "\"\r\n";
    private static readonly object RegistryGate = new();
    private static NativeNsisCompilerQualification? retained;
    private static bool everAttempted;
    private readonly object gate = new();
    private readonly Guid instanceId = Guid.NewGuid(), operationId = Guid.NewGuid();
    private readonly Context context;
    private readonly string stage = Path.Combine(Root, "build", "NativeNsisCompilerQualification-01a12d3c-20261130");
    private readonly List<IDisposable> owned = new();
    private readonly Dictionary<string, SafeFileHandle> directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileProof> proofs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> shape = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PlannedEntry> plan = new();
    private RetainedBuildInputs? codeInputs, childInputs;
    private FileStream? archiveStream;
    private ZipArchive? archive;
    private OwnedBuildProcess? process;
    private OwnedBuildObservation? last;
    private string ownerSid = "";
    private int ownerSession, stagedFileCount;
    private bool staged, startAttempted, observing, validationAttempted, disposed, releaseFailed;
    private sealed record FileProof(long Bytes, string Sha256, string NativeId);
    private sealed record PlannedEntry(ZipArchiveEntry Entry, string Path, bool Directory);
    private sealed class Context : IBuildAdmissionLifetime
    {
        private readonly NativeNsisCompilerQualification parent;
        internal Context(NativeNsisCompilerQualification parent) { this.parent = parent; }
        void IBuildAdmissionLifetime.RequireHeld() => parent.RequireHeld();
    }
    private NativeNsisCompilerQualification() { context = new Context(this); }
    public Guid InstanceId => instanceId;
    public Guid OperationId => operationId;

    public static NativeNsisCompilerQualification StageFixedArchive()
    {
        var owner = new NativeNsisCompilerQualification();
        lock (RegistryGate)
        {
            if (everAttempted) throw new InvalidOperationException("Preserve the original NSIS qualification; this host cannot stage another.");
            everAttempted = true; retained = owner; // before archive capture or any staging effect
        }
        // Partial staging stays strongly registered. The fixture recovers THIS
        // owner and closes only after proving no unresolved child exists.
        lock (owner.gate) owner.Stage();
        return owner;
    }
    public static NativeNsisCompilerQualification? FindRetained() { lock (RegistryGate) return retained; }

    private void Stage()
    {
        (ownerSid, ownerSession) = RequireOrdinaryOwner(null, null);
        // Bound the actual archive BEFORE the generic cohort hashes any bytes.
        // This reader, its object and canonical ancestors stay held through use.
        HoldExistingAncestors(Path.GetDirectoryName(ArchivePath)!);
        var archiveHandle = Track(RetainedWindowsPath.OpenRetainedEntry(ArchivePath, 0x80000000));
        try { archiveStream = new FileStream(archiveHandle, FileAccess.Read); }
        catch (Exception primary) { CloseAfterFailure(archiveHandle, primary); throw; }
        if (archiveStream.Length != ArchiveBytes) throw new InvalidDataException("The original NSIS archive length differs.");
        var archiveIdentity = NativeId(archiveStream.SafeFileHandle, ArchivePath, false);
        if (Convert.ToHexStringLower(SHA256.HashData(archiveStream)) != ArchiveSha)
            throw new InvalidDataException("The same retained archive bytes differ.");
        archiveStream.Position = 0;
        var shared = Path.Combine(Root, "tools", "SharedInstallerNative", "v1");
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            [Path.Combine(shared, "OwnedBuildProcess.cs")] = "f2e7b9b8c00d5438c54faf25204f72fab20a8577630434495efb24e3e1088a41",
            [Path.Combine(shared, "OwnedBuildJob.cs")] = "f0f5dffd63c30a3faa50b694c17141e27c542eabf1b00ff8b3abef5cf6de528d",
            [Path.Combine(shared, "RetainedBuildInputs.cs")] = "34ea0d954c58386b39bd84be8957fdab3b6df2e483bbe32197bf7276b47cdb69",
            [Path.Combine(shared, "RetainedWindowsPath.cs")] = "db8724b2cd416cb309b392fb51c96d8231c3142fbc6de57bd9def0571452941f",
            [ArchivePath] = ArchiveSha
        };
        var paths = expected.Keys.Concat(new[] {
            Path.Combine(Root, "tests", "Packaging.Tests", "NativeNsisCompilerQualification.cs"),
            Path.Combine(Root, "tests", "Packaging.Tests", "NativeNsisCompilerQualification.Tests.ps1")
        }).ToArray();
        codeInputs = RetainedBuildInputs.Open(paths);
        codeInputs.WithBorrowedObjects((rows, _, handles) => {
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (expected.TryGetValue(row.Path, out var sha) && row.Sha256 != sha)
                    throw new InvalidDataException("An original qualification source/archive differs from its fixed pin.");
                proofs.Add(row.Path, new(row.Bytes, row.Sha256, NativeId(handles[i], row.Path, false)));
                if (row.Path.Equals(ArchivePath, StringComparison.OrdinalIgnoreCase))
                {
                    if (row.Bytes != ArchiveBytes || proofs[row.Path].NativeId != archiveIdentity)
                        throw new InvalidDataException("The source cohort did not capture the original archive object.");
                }
            }
        });
        var actualArchive = archiveStream ?? throw new InvalidDataException("The same held archive was not captured.");
        if (actualArchive.Length != ArchiveBytes || NativeId(actualArchive.SafeFileHandle, ArchivePath, false) != proofs[ArchivePath].NativeId)
            throw new InvalidDataException("The reader is not the original admitted archive.");
        actualArchive.Position = 0;
        archive = new ZipArchive(actualArchive, ZipArchiveMode.Read, leaveOpen: true);
        ValidateArchive(); // complete bounded namespace/metadata BEFORE target creation
        HoldExistingAncestors(Path.GetDirectoryName(stage)!);
        CreatePrivateDirectory(stage);
        foreach (var directory in shape.Values.OrderBy(path => path.Length).ThenBy(path => path, StringComparer.Ordinal))
            CreatePrivateDirectory(directory);
        foreach (var entry in plan.Where(entry => !entry.Directory))
            WriteNewFile(entry.Path, entry.Entry.Length, entry.Entry.Open);
        stagedFileCount = plan.Count(entry => !entry.Directory);
        var compiler = Path.Combine(stage, "nsis-3.12", "Bin", "makensis.exe");
        var license = Path.Combine(stage, "nsis-3.12", "COPYING");
        if (!proofs.TryGetValue(compiler, out var compilerProof) || compilerProof.Bytes != 468992 || compilerProof.Sha256 != CompilerSha ||
            !proofs.TryGetValue(license, out var licenseProof) || licenseProof.Bytes != 15632 || licenseProof.Sha256 != LicenseSha)
            throw new InvalidDataException("The fixed Bin compiler or retained license differs from the original archive.");
        var source = Path.Combine(stage, "work", "expected-error.nsi");
        var bytes = new UTF8Encoding(false, true).GetBytes(ScriptText);
        WriteNewFile(source, bytes.Length, () => new MemoryStream(bytes, writable: false));
        childInputs = RetainedBuildInputs.Open(proofs.Keys.OrderBy(path => path, StringComparer.Ordinal));
        childInputs.WithBorrowedObjects((rows, _, handles) => {
            if (rows.Count != proofs.Count) throw new InvalidDataException("The actual child input cohort is incomplete.");
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i]; var original = proofs[row.Path];
                if (row.Bytes != original.Bytes || row.Sha256 != original.Sha256 ||
                    NativeId(handles[i], row.Path, false) != original.NativeId)
                    throw new InvalidDataException("The actual child input is not the original retained object and bytes.");
            }
        });
        RequireNoOutput();
        staged = true;
    }

    private void ValidateArchive()
    {
        var actual = archive ?? throw new InvalidOperationException("The original archive is unavailable.");
        if (actual.Entries.Count != ArchiveEntries) throw new InvalidDataException("The fixed distribution entry count differs.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var coordinates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0, compressed = 0;
        AddDirectory(Path.Combine(stage, "nsis-3.12"));
        AddDirectory(Path.Combine(stage, "work")); AddDirectory(Path.Combine(stage, "temp"));
        foreach (var entry in actual.Entries)
        {
            var name = entry.FullName;
            if (name.Length == 0 || name.Length > 240 || name.Contains('\\') || name.Any(char.IsControl) ||
                !name.StartsWith("nsis-3.12/", StringComparison.Ordinal) || !names.Add(name))
                throw new InvalidDataException("The fixed distribution contains an unsupported or duplicate entry name.");
            var directory = name.EndsWith("/", StringComparison.Ordinal);
            var parts = (directory ? name[..^1] : name).Split('/');
            if (parts.Length > 16 || parts.Any(part => part.Length == 0 || part is "." or ".."))
                throw new InvalidDataException("An NSIS archive coordinate has invalid segments or depth.");
            var unixKind = (entry.ExternalAttributes >> 16) & 0xf000;
            if (unixKind != 0 && unixKind != (directory ? 0x4000 : 0x8000) ||
                (entry.ExternalAttributes & 0x400) != 0 || !directory && (entry.ExternalAttributes & 0x10) != 0)
                throw new InvalidDataException("An NSIS archive entry has link, reparse or unsupported file-kind metadata.");
            if (entry.Length < 0 || entry.Length > 8L * 1024 * 1024 || directory && entry.Length != 0 || entry.CompressedLength < 0)
                throw new InvalidDataException("An NSIS archive entry exceeds its bound.");
            expanded = checked(expanded + entry.Length); compressed = checked(compressed + entry.CompressedLength);
            if (expanded > ExpandedBytes || compressed > CompressedBytes) throw new InvalidDataException("The distribution exceeds its fixed byte totals.");
            var path = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(stage, string.Join("\\", parts)), false);
            if (!path.StartsWith(stage + "\\", StringComparison.Ordinal) || !coordinates.TryAdd(path, directory))
                throw new InvalidDataException("NSIS archive entries collide in the fixed Windows namespace.");
            if (directory) AddDirectory(path); else AddDirectory(Path.GetDirectoryName(path)!);
            plan.Add(new(entry, path, directory));
        }
        if (expanded != ExpandedBytes || compressed != CompressedBytes) throw new InvalidDataException("The fixed distribution byte totals differ.");
        foreach (var pair in coordinates)
            if (!pair.Value && shape.ContainsKey(pair.Key)) throw new InvalidDataException("An archive file also names an implied directory.");
    }
    private void AddDirectory(string path)
    {
        path = RetainedWindowsPath.RequireCanonicalPath(path, false);
        if (path.Equals(stage, StringComparison.Ordinal)) return;
        if (!path.StartsWith(stage + "\\", StringComparison.Ordinal)) throw new InvalidDataException("A directory escaped the fixed staging child.");
        if (shape.TryGetValue(path, out var prior))
        {
            if (!path.Equals(prior, StringComparison.Ordinal)) throw new InvalidDataException("Archive directory spelling has a Windows case collision.");
            return;
        }
        if (shape.Count >= 512) throw new InvalidDataException("The fixed distribution has too many directories.");
        AddDirectory(Path.GetDirectoryName(path)!); shape.Add(path, path);
    }

    private void WriteNewFile(string path, long expectedLength, Func<Stream> openSource)
    {
        var writer = Track(new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
        string id, sha; long written = 0;
        Exception? primary = null; Stream? source = null; IncrementalHash? hash = null;
        try
        {
            RequirePrivateSecurity(writer.SafeFileHandle, directory: false);
            id = NativeId(writer.SafeFileHandle, path, false);
            hash = Track(IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
            source = Track(openSource());
            var buffer = new byte[65536]; int read;
            while ((read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, expectedLength - written + 1))) != 0)
            {
                written = checked(written + read);
                if (written > expectedLength) throw new InvalidDataException("An original archive entry expanded beyond its admitted length.");
                writer.Write(buffer, 0, read); hash.AppendData(buffer, 0, read);
            }
            if (written != expectedLength) throw new InvalidDataException("An original archive entry ended before its admitted length.");
            writer.Flush(true); sha = Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            var errors = new List<Exception>();
            foreach (var value in new IDisposable?[] { source, hash, writer })
                if (value is not null) try { value.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
            {
                if (primary is not null) errors.Insert(0, primary);
                throw new AggregateException("Staging copy/close failed; preserve the partial file and original owner.", errors);
            }
        }
        // The private namespace plus this exact native-ID/length/hash join
        // bridges writable creation to the read-only retained object. A rejected
        // file remains on disk; it is never adopted into the input proof table.
        var handle = Track(RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000));
        FileStream reader;
        try { reader = Track(new FileStream(handle, FileAccess.Read)); }
        catch (Exception error) { CloseAfterFailure(handle, error); throw; }
        RequirePrivateSecurity(reader.SafeFileHandle, directory: false);
        if (NativeId(reader.SafeFileHandle, path, false) != id || reader.Length != expectedLength ||
            Convert.ToHexStringLower(SHA256.HashData(reader)) != sha)
            throw new InvalidDataException("A newly staged file changed before read-only custody.");
        reader.Position = 0; proofs.Add(path, new(expectedLength, sha, id));
    }

    public Guid StartExpectedCompilerError()
    {
        lock (gate)
        {
            RequireHeld();
            if (observing || startAttempted) throw new InvalidOperationException("The original NSIS error operation cannot be dispatched again.");
            startAttempted = true; // one-way before dispatch; never reset on an uncertain result
            RequireNoOutput();
            var windows = RetainedWindowsPath.RequireCanonicalPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows), false);
            var drive = Path.GetPathRoot(windows);
            if (drive is null || drive.Length != 3 || !char.IsAsciiLetter(drive[0]) || drive[1] != ':' || drive[2] != '\\')
                throw new InvalidDataException("The OS Windows drive is unavailable.");
            var distribution = Path.Combine(stage, "nsis-3.12");
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                ["SystemRoot"] = windows, ["WINDIR"] = windows, ["SystemDrive"] = drive[..2].ToUpperInvariant(),
                ["ComSpec"] = Path.Combine(windows, "System32", "cmd.exe"), ["PATH"] = Path.Combine(windows, "System32"),
                ["NSISDIR"] = distribution, ["TEMP"] = Path.Combine(stage, "temp"), ["TMP"] = Path.Combine(stage, "temp")
            };
            var arguments = Array.AsReadOnly(new[] { "/NOCONFIG", "/V4", "/WX", Path.Combine(stage, "work", "expected-error.nsi") });
            try
            {
                var started = OwnedBuildProcess.Start(operationId, Path.Combine(distribution, "Bin", "makensis.exe"),
                    arguments, Path.Combine(stage, "work"), environment, childInputs!, context);
                process = started.Owner ?? OwnedBuildProcess.FindFor(operationId, context) ?? throw new InvalidOperationException("The original NSIS process owner was not returned.");
            }
            catch
            {
                process ??= OwnedBuildProcess.FindFor(operationId, context);
                if (process is null) throw;
            }
            return operationId;
        }
    }
    private void RequireHeld()
    {
        if (!Monitor.IsEntered(gate)) throw new InvalidOperationException("The actual NSIS qualification context gate is required.");
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!staged || releaseFailed || childInputs is null) throw new InvalidOperationException("The original staged qualification is unavailable.");
        RequireOrdinaryOwner(ownerSid, ownerSession);
        childInputs.WithBorrowedObjects((_, all, _) => {
            if (all.Count == 0 || all.Any(handle => handle.IsClosed || handle.IsInvalid) || directories.Values.Any(handle => handle.IsClosed || handle.IsInvalid))
                throw new IOException("The original qualification input or namespace custody is unavailable.");
        });
    }
    public Observation Observe(TimeSpan softDeadline, CancellationToken token)
    {
        OwnedBuildProcess actual;
        lock (gate)
        {
            RequireHeld();
            if (observing) throw new InvalidOperationException("Only one original NSIS observer may run.");
            actual = process ?? OwnedBuildProcess.FindFor(operationId, context) ?? throw new InvalidOperationException("No original NSIS child is associated.");
            process = actual; observing = true;
        }
        try
        {
            var observed = actual.Observe(softDeadline, token);
            lock (gate) last = observed;
            return new(instanceId, operationId, observed);
        }
        finally { lock (gate) observing = false; }
    }
    public string ValidateExpectedError()
    {
        lock (gate)
        {
            RequireHeld();
            if (observing || validationAttempted || process is null) throw new InvalidOperationException("The original error result is unavailable for one-shot validation.");
            process.RequireTerminalForRelease();
            validationAttempted = true;
            var actual = last ?? throw new InvalidDataException("The original physical terminal result was not observed.");
            if (actual.State != OwnedBuildState.Completed || actual.ExitCode != 1 || actual.StdoutTruncated || actual.StderrTruncated || actual.StartError != 0 || actual.CleanupErrors.Count != 0)
                throw new InvalidDataException("The original child did not yield the complete expected compiler-error outcome.");
            var utf8 = new UTF8Encoding(false, true);
            var stdout = utf8.GetString(actual.Stdout); var stderr = utf8.GetString(actual.Stderr);
            if (!stdout.Contains(Marker, StringComparison.Ordinal) && !stderr.Contains(Marker, StringComparison.Ordinal))
                throw new InvalidDataException("The actual compiler did not reach the fixed expected error marker.");
            RequireNoOutput();
            var work = Path.Combine(stage, "work");
            var entries = Directory.EnumerateFileSystemEntries(work).Take(3).ToArray();
            if (entries.Length != 1 || !entries[0].Equals(Path.Combine(work, "expected-error.nsi"), StringComparison.Ordinal))
                throw new InvalidDataException("The fixed error operation left unexpected work entries; preserve them.");
            return JsonSerializer.Serialize(new {
                schema = "cerebral.nsis-fixed-error-qualification/1", instanceId, operationId,
                archiveBytes = ArchiveBytes, archiveSha256 = ArchiveSha, archiveEntries = ArchiveEntries,
                expandedBytes = ExpandedBytes, stagedFileCount, compilerSha256 = CompilerSha,
                state = actual.State.ToString(), exitCode = actual.ExitCode, expectedErrorObserved = true,
                stdoutBytes = actual.Stdout.Length, stderrBytes = actual.Stderr.Length,
                installerProduced = false, installerAdmitted = false,
                scope = "One actual fixed NSIS expected-error process; no successful installer build, generated image execution, publisher or complete toolchain proof."
            });
        }
    }
    private void RequireNoOutput()
    {
        foreach (var name in new[] { "must-not-exist.exe", "expected-error.exe" })
        {
            try { _ = File.GetAttributes(Path.Combine(stage, "work", name)); }
            catch (FileNotFoundException error) when ((error.HResult & 0xffff) == 2) { continue; }
            throw new IOException("An original or unexpected installer output exists; preserve it.");
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (observing) throw new InvalidOperationException("The original observer is still running.");
            var actual = process ?? OwnedBuildProcess.FindFor(operationId, context);
            actual?.RequireTerminalForRelease(); // before ANY input, namespace or archive release
            var errors = new List<Exception>();
            void Close(IDisposable? value) { if (value is not null) try { value.Dispose(); } catch (Exception error) { errors.Add(error); } }
            Close(actual); Close(childInputs); Close(archive); Close(archiveStream); Close(codeInputs);
            for (var i = owned.Count - 1; i >= 0; i--) Close(owned[i]);
            if (errors.Count != 0) { releaseFailed = true; throw new AggregateException("NSIS qualification release failed; original owner remains retained.", errors); }
            disposed = true;
            lock (RegistryGate) if (ReferenceEquals(retained, this)) retained = null;
            // All staged tools, partial files, TEMP and failure evidence remain.
        }
    }

    private T Track<T>(T value) where T : IDisposable
    {
        try { owned.Add(value); return value; }
        catch (Exception error) { CloseAfterFailure(value, error); throw; }
    }
    private static void CloseAfterFailure(IDisposable value, Exception primary)
    { try { value.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } }
    private void HoldExistingAncestors(string path)
    {
        var stack = new Stack<string>();
        for (string? item = RetainedWindowsPath.RequireCanonicalPath(path, true); item is not null; item = Path.GetDirectoryName(item)) stack.Push(item);
        while (stack.TryPop(out var item))
            if (!directories.ContainsKey(item)) directories.Add(item, Track(RetainedWindowsPath.OpenDirectory(item)));
    }
    private void CreatePrivateDirectory(string path)
    {
        if (!directories.ContainsKey(Path.GetDirectoryName(path)!)) throw new InvalidOperationException("The actual parent namespace is not held.");
        var sddl = "O:" + ownerSid + "D:P(A;OICI;FA;;;" + ownerSid + ")(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
        nint descriptor = 0; Exception? primary = null;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out descriptor, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor, Inherit = false };
            if (!CreateDirectory(path, ref attributes)) throw new IOException("The create-only private staging directory exists or cannot be created; preserve it.", new Win32Exception(Marshal.GetLastWin32Error()));
            var handle = Track(RetainedWindowsPath.OpenDirectory(path));
            directories.Add(path, handle); RequirePrivateSecurity(handle, directory: true); _ = NativeId(handle, path, true);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            if (descriptor != 0 && LocalFree(descriptor) != 0)
            { var cleanup = new Win32Exception(Marshal.GetLastWin32Error()); if (primary is not null) throw new AggregateException(primary, cleanup); throw cleanup; }
        }
    }
    private void RequirePrivateSecurity(SafeFileHandle handle, bool directory)
    {
        RetainedWindowsPath.RequireKind(handle, directory);
        var result = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var descriptor);
        Exception? primary = null;
        try
        {
            if (result != 0 || descriptor == 0) throw new IOException("The actual private staging object's security is unavailable.", new Win32Exception((int)result));
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 65536) throw new InvalidDataException("The private descriptor exceeds its bound.");
            var bytes = new byte[length]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var security = new RawSecurityDescriptor(bytes, 0); var acl = security.DiscretionaryAcl;
            if (security.Owner?.Value != ownerSid || (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 || acl is null || acl.Count != 3 ||
                directory && (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
                throw new InvalidDataException("The staged object's actual owner/DACL differs from the private profile.");
            var expected = new HashSet<string>(new[] { ownerSid, "S-1-5-18", "S-1-5-32-544" }, StringComparer.Ordinal);
            foreach (GenericAce ace in acl)
            {
                var flags = directory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.Inherited;
                if (ace is not CommonAce allow || allow.AceType != AceType.AccessAllowed || allow.IsCallback || allow.OpaqueLength != 0 ||
                    allow.AceFlags != flags || allow.AccessMask != 0x001f01ff || !expected.Remove(allow.SecurityIdentifier.Value))
                    throw new InvalidDataException("The private staging DACL contains an unsupported ACE.");
            }
            if (expected.Count != 0) throw new InvalidDataException("The private staging DACL is incomplete.");
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            if (descriptor != 0 && LocalFree(descriptor) != 0)
            { var cleanup = new Win32Exception(Marshal.GetLastWin32Error()); if (primary is not null) throw new AggregateException(primary, cleanup); throw cleanup; }
        }
    }
    private static string NativeId(SafeFileHandle handle, string path, bool directory)
    {
        RetainedWindowsPath.RequireKind(handle, directory);
        if (!GetFileInformationByHandle(handle, out var info) || !directory && info.Links != 1) throw new IOException("A retained file is not one ordinary single-link object.");
        var id = new byte[24];
        if (!GetFileInformationByHandleEx(handle, 18, id, id.Length) || !id.Skip(8).Any(value => value != 0)) throw new IOException("The actual native file identity is unavailable.");
        var text = new StringBuilder(512); var length = GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, 0);
        if (length == 0 || length >= text.Capacity || !text.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !text.ToString()[4..].Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("An actual held object resolves through a different namespace.");
        return Convert.ToHexString(id);
    }
    private static (string Sid, int Session) RequireOrdinaryOwner(string? expectedSid, int? expectedSession)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("Use a fresh ordinary x64 Windows PowerShell 7 host.");
        using var identity = WindowsIdentity.GetCurrent(); using var self = Process.GetCurrentProcess();
        var sid = identity.User?.Value ?? throw new InvalidDataException("The actual ordinary owner SID is unavailable.");
        if (self.SessionId <= 0 || identity.ImpersonationLevel != TokenImpersonationLevel.None ||
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) || expectedSid is not null && sid != expectedSid ||
            expectedSession.HasValue && self.SessionId != expectedSession.Value) throw new InvalidDataException("Preserve the original ordinary interactive owner.");
        return (sid, self.SessionId);
    }
    public sealed class Observation
    {
        public Guid InstanceId { get; }
        public Guid OperationId { get; }
        public string State { get; }
        public int? ExitCode { get; }
        public string Stdout { get; }
        public string Stderr { get; }
        public bool StdoutTruncated { get; }
        public bool StderrTruncated { get; }
        public int StartError { get; }
        public string? StartCause { get; }
        public IReadOnlyList<string> CleanupErrors { get; }
        internal Observation(Guid instance, Guid operation, OwnedBuildObservation actual)
        {
            InstanceId = instance; OperationId = operation; State = actual.State.ToString(); ExitCode = actual.ExitCode;
            Stdout = Encoding.UTF8.GetString(actual.Stdout); Stderr = Encoding.UTF8.GetString(actual.Stderr);
            StdoutTruncated = actual.StdoutTruncated; StderrTruncated = actual.StderrTruncated;
            StartError = actual.StartError; StartCause = actual.StartCause; CleanupErrors = Array.AsReadOnly(actual.CleanupErrors.ToArray());
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { internal int Length; internal nint Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool Inherit; }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo { internal uint Attributes; internal FileTime Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out nint descriptor, out uint length);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetSecurityInfo(SafeFileHandle handle, int kind, uint information, out nint owner, out nint group, out nint dacl, out nint sacl, out nint descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern nint LocalFree(nint memory);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, [Out] byte[] information, int bytes);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
}
