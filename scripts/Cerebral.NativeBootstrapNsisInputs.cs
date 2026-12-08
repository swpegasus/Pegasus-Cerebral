#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Pegasus.InstallerBuild.Shared;

namespace Cerebral.NativeBootstrap.V1;

// Internal, fixed review inputs. The parent roots THIS object before Prepare
// and holds its context gate for every call, including terminal-only Dispose.
// This is named-byte/custody admission, not publisher or complete loader proof.
internal sealed class NativeBootstrapNsisInputs : IDisposable
{
    private const string ArchivePath = @"C:\CodexProjects\Pegasus Cortex\artifacts\dependencies\nsis-3.12.zip";
    private const string ArchiveSha = "56581f90db321581c5381193d796fffcf2d24b2f8fed2160a6c6a3baa67f2c4f";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private static readonly HashSet<string> MachineOwners = new(new[] { "S-1-5-18", "S-1-5-32-544", TrustedInstaller }, StringComparer.Ordinal);
    private static readonly KeyValuePair<string, string>[] SourcePins = {
        new(@"setup\Cerebral.nsi", "55ef4a38d0432ae5e2e9d28abc77e4835a1471407f7080b17c30ab30168010be"),
        new(@"setup\Worker.nsi", "12b7a0d08bf10441ffed585dd960c2b4193230e18ee4b8dcf459c35d1dc75aae"),
        new("Directory.Build.props", "a86873d269676db3fb2c4ceb884ce6bda4f1253d960c4fbbbdb81d1249ea3035"),
        new(@"assets\branding\cerebral-setup.ico", "30c61037ad112c645818d48908c177af6df585479d0b2a5190a36d68d135fedf"),
        new(@"assets\branding\cerebral\cerebral-installer-sidebar.bmp", "edd0faed1caa9d0a37994ece8feea2221d796168792234ca2613f0a75ae941fc")
    };
    private readonly object parentGate, parent;
    private readonly NativeBootstrapInputs inputs;
    private readonly string projectRoot, workspace, ownerSid, projection;
    private readonly List<IDisposable> owned = new();
    private readonly Dictionary<string, SafeFileHandle> directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileProof> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> projected = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> wrapperAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> toolDirectories = new(StringComparer.OrdinalIgnoreCase);
    private FileStream? archiveStream;
    private ZipArchive? archive;
    private string toolRoot = "";
    private bool attempted, prepared, disposed;
    private long retainedBytes;
    private AggregateException? disposeFailure;
    private sealed record FileProof(FileStream Stream, long Bytes, string Sha, string Identity);
    internal sealed record InnerOperation(string Executable, string WorkingDirectory, IReadOnlyList<string> Arguments,
        IReadOnlyDictionary<string, string> Environment, RetainedBuildInputs Cohort);

    internal NativeBootstrapNsisInputs(object parentGate, object parent, NativeBootstrapInputs inputs,
        string projectRoot, string workspace, string ownerSid)
    {
        this.parentGate = parentGate; this.parent = parent; this.inputs = inputs;
        this.projectRoot = projectRoot; this.workspace = workspace; this.ownerSid = ownerSid;
        projection = Path.Combine(workspace, "nsis-source");
    }
    private void RequireGate()
    {
        if (!Monitor.IsEntered(parentGate)) throw new InvalidOperationException("The original parent context gate is required for NSIS inputs.");
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!inputs.RequireCompilerEntry(parent).Equals(workspace, StringComparison.Ordinal))
            throw new InvalidOperationException("NSIS inputs are not the same actual bootstrap generation.");
    }
    internal void Prepare()
    {
        RequireGate();
        if (attempted) throw new InvalidOperationException("NSIS preparation was already attempted; preserve the original outcome.");
        attempted = true;
        toolRoot = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "NSIS"), false);
        HoldAncestors(Path.GetDirectoryName(toolRoot)!, machineAncestor: true);
        HoldDirectory(toolRoot, machine: true);
        var raw = OpenOriginal(ArchivePath, 2362938, ArchiveSha, machine: false);
        archiveStream = raw.Stream;
        archiveStream.Position = 0;
        archive = Track(new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true));
        if (archive.Entries.Count != 441) throw new InvalidDataException("The fixed NSIS archive entry count differs.");
        long expanded = 0, compressed = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith("nsis-3.12/", StringComparison.Ordinal) || entry.FullName.Contains('\\') ||
                entry.FullName.Any(char.IsControl) || !names.Add(entry.FullName))
                throw new InvalidDataException("The original NSIS archive namespace differs.");
            // The pinned distribution has 441 regular files and no directory
            // entries. Directory coordinates are derived from those names.
            var parts = entry.FullName[10..].Split('/');
            if (parts.Length is < 1 or > 16 || parts.Any(part => part.Length == 0 || part is "." or "..") ||
                entry.Length < 0 || entry.Length > 8L * 1024 * 1024 || entry.CompressedLength < 0)
                throw new InvalidDataException("An original NSIS archive entry exceeds its fixed shape.");
            var unixKind = (entry.ExternalAttributes >> 16) & 0xf000;
            if (unixKind is not (0 or 0x8000) || (entry.ExternalAttributes & 0x410) != 0)
                throw new InvalidDataException("The archive contains unsupported link/directory metadata.");
            expanded = checked(expanded + entry.Length); compressed = checked(compressed + entry.CompressedLength);
            if (expanded > 7138790 || compressed > 2292920) throw new InvalidDataException("The NSIS distribution exceeds its fixed totals.");
            var path = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(toolRoot, string.Join("\\", parts)), false);
            if (!path.StartsWith(toolRoot + "\\", StringComparison.Ordinal)) throw new InvalidDataException("An NSIS tool coordinate escaped its fixed root.");
            AddToolDirectory(Path.GetDirectoryName(path)!);
            var expectedSha = HashEntry(entry);
            OpenOriginal(path, entry.Length, expectedSha, machine: true);
        }
        if (expanded != 7138790 || compressed != 2292920) throw new InvalidDataException("The original NSIS archive totals differ.");
        RequireToolNamespace();
        foreach (var name in new[] { "Cerebral.NativeBootstrapNsisInputs.cs", "Cerebral.NativeBootstrapCompilerOwner.cs", "Cerebral.NativeBootstrapInputs.cs", "Cerebral.NativeBootstrapProfiles.psm1" })
            OpenOriginal(Path.Combine(projectRoot, "scripts", name), null, null, machine: false);
        OpenOriginal(Path.Combine(projectRoot, "tests", "Packaging.Tests", "NativeBootstrapCompilerOwner.Tests.ps1"), null, null, machine: false);
        foreach (var pair in SourcePins) OpenOriginal(Path.Combine(projectRoot, pair.Key), null, pair.Value, machine: false);
        HoldAncestors(workspace, machineAncestor: false);
        CreatePrivateDirectory(projection);
        foreach (var relative in new[] { "setup", "assets", @"assets\branding", @"assets\branding\cerebral" })
            CreatePrivateDirectory(Path.Combine(projection, relative));
        foreach (var pair in SourcePins)
        {
            var original = files[Path.Combine(projectRoot, pair.Key)];
            var destination = Path.Combine(projection, pair.Key);
            original.Stream.Position = 0;
            CreateHeld(destination, original.Stream, original.Bytes, original.Sha);
            original.Stream.Position = 0; projected.Add(destination);
        }
        prepared = true;
    }

    internal InnerOperation CreateInner(string profile, NativeBootstrapInputs.ProfileInputs held,
        IReadOnlyDictionary<string, string> baseEnvironment)
    {
        RequireHeld();
        var sourceName = profile == "Worker" ? "Worker.nsi" : "Cerebral.nsi";
        if (profile is not ("Main" or "Worker") || held.Name != profile || !wrapperAttempts.Add(profile))
            throw new InvalidOperationException("The fixed profile's inner preparation is unavailable or already attempted.");
        var expectedRoot = Path.Combine(workspace, profile == "Main" ? "main" : "worker");
        if (!held.InnerInstaller.Equals(Path.Combine(expectedRoot, "inner-installer.exe"), StringComparison.Ordinal) ||
            !held.GuardDirectory.Equals(Path.Combine(expectedRoot, "guard"), StringComparison.Ordinal))
            throw new InvalidDataException("The inner locators differ from the original profile.");
        RequireAbsent(held.InnerInstaller);
        var guardDlls = Directory.EnumerateFiles(held.GuardDirectory, "*.dll").Take(2).ToArray();
        if (guardDlls.Length != 1 || !guardDlls[0].Equals(Path.Combine(held.GuardDirectory, "PegasusBootstrap.dll"), StringComparison.Ordinal))
            throw new InvalidDataException("The explicit guard plugin directory has an unrecognized DLL.");
        var setup = Path.Combine(projection, "setup");
        var wrapper = Path.Combine(setup, profile == "Main" ? "main-inner-installer.nsi" : "worker-inner-installer.nsi");
        var text = "!define CEREBRAL_BOOTSTRAP_GUARD_PLUGIN_DIR \"" + Literal(held.GuardDirectory) + "\"\r\n" +
            "!cd \"" + Literal(setup) + "\"\r\n!include \"" + sourceName + "\"\r\n";
        var bytes = new UTF8Encoding(false, true).GetBytes(text);
        using (var source = new MemoryStream(bytes, writable: false))
            CreateHeld(wrapper, source, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        projected.Add(wrapper);
        RequireProjectionNamespace(); RequireToolNamespace();
        RetainedBuildInputs? cohort = null;
        // These locators are not proof. Borrow the SAME Inputs guard object and
        // compare it with the actual child cohort while both lifetimes are held.
        inputs.BorrowCompilerInnerInputs(parent, profile, (profileInputs, guard) => {
            var guardPath = Path.Combine(held.GuardDirectory, "PegasusBootstrap.dll");
            var guardId = NativeId(guard, guardPath, false);
            cohort = Track(RetainedBuildInputs.Open(files.Keys.Append(guardPath).OrderBy(path => path, StringComparer.Ordinal)));
            cohort.WithBorrowedObjects((rows, _, handles) => {
                if (rows.Count != files.Count + 1) throw new InvalidDataException("The actual inner input cohort is incomplete.");
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i]; var id = NativeId(handles[i], row.Path, false);
                    if (row.Path.Equals(guardPath, StringComparison.Ordinal))
                    { if (id != guardId) throw new InvalidDataException("The inner compiler did not capture the original guard object."); }
                    else if (!files.TryGetValue(row.Path, out var original) || id != original.Identity || row.Bytes != original.Bytes || row.Sha256 != original.Sha)
                        throw new InvalidDataException("The actual inner cohort differs from its original retained objects/bytes.");
                }
            });
        });
        var environment = baseEnvironment.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        environment.Add("NSISDIR", toolRoot);
        return new(Path.Combine(toolRoot, "Bin", "makensis.exe"), setup,
            // Script-level /V4 traces exceed the existing bounded capture on
            // real installers. /V2 retains warnings/errors; /WX is unchanged.
            Array.AsReadOnly(new[] { "/NOCONFIG", "/V2", "/WX", "/DPAO_OUT=" + held.InnerInstaller, wrapper }),
            environment, cohort ?? throw new InvalidOperationException("The original inner cohort was not captured."));
    }
    internal void RequireHeld()
    {
        RequireGate();
        if (!prepared || files.Count == 0 || files.Values.Any(file => file.Stream.SafeFileHandle.IsClosed || file.Stream.SafeFileHandle.IsInvalid) ||
            directories.Values.Any(handle => handle.IsClosed || handle.IsInvalid))
            throw new IOException("The original NSIS/source projection custody is unavailable.");
    }
    private static string Literal(string path)
    {
        if (path.Any(char.IsControl) || path.IndexOfAny(new[] { '"', '$' }) >= 0) throw new InvalidDataException("The fixed NSIS path cannot be represented literally.");
        return path;
    }
    private FileProof OpenOriginal(string path, long? expectedLength, string? expectedSha, bool machine,
        string? expectedIdentity = null, bool privateObject = false)
    {
        path = RetainedWindowsPath.RequireCanonicalPath(path, false);
        if (files.ContainsKey(path) || files.Count >= 512) throw new InvalidDataException("A fixed NSIS input is duplicate or exceeds its bound.");
        if (machine) HoldMachineParents(Path.GetDirectoryName(path)!); else HoldAncestors(Path.GetDirectoryName(path)!, false);
        var handle = Track(RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000));
        var stream = Track(new FileStream(handle, FileAccess.Read));
        if (machine) RequireMachineSecurity(handle, ancestor: false);
        var id = NativeId(handle, path, false); var length = stream.Length;
        if (length < 0 || length > 8L * 1024 * 1024 || expectedLength.HasValue && length != expectedLength.Value ||
            length > 64L * 1024 * 1024 - retainedBytes)
            throw new InvalidDataException("A fixed NSIS/source input exceeds its pre-hash length bound.");
        if (expectedIdentity is not null && id != expectedIdentity) throw new InvalidDataException("A created projection file changed its original native object.");
        if (privateObject) RequirePrivateSecurity(handle, directory: false);
        var sha = Convert.ToHexStringLower(SHA256.HashData(stream)); stream.Position = 0;
        if (expectedSha is not null && sha != expectedSha) throw new InvalidDataException("A fixed NSIS/source input differs from its pinned bytes.");
        var proof = new FileProof(stream, length, sha, id); files.Add(path, proof); retainedBytes += length; return proof;
    }
    private void AddToolDirectory(string path)
    {
        if (path.Equals(toolRoot, StringComparison.Ordinal)) return;
        if (!path.StartsWith(toolRoot + "\\", StringComparison.Ordinal)) throw new InvalidDataException("A tool directory escaped NSIS.");
        if (toolDirectories.TryGetValue(path, out var spelling))
        { if (path != spelling) throw new InvalidDataException("Tool directory spelling collides on Windows."); return; }
        if (toolDirectories.Count >= 512) throw new InvalidDataException("The NSIS directory cohort exceeds its bound.");
        AddToolDirectory(Path.GetDirectoryName(path)!); toolDirectories.Add(path, path);
    }
    private void HoldMachineParents(string path)
    {
        HoldAncestors(Path.GetDirectoryName(toolRoot)!, true);
        var stack = new Stack<string>();
        for (var item = path; ; item = Path.GetDirectoryName(item)!)
        { stack.Push(item); if (item.Equals(toolRoot, StringComparison.Ordinal)) break; }
        while (stack.TryPop(out var item)) HoldDirectory(item, machine: true);
    }
    private void HoldAncestors(string path, bool machineAncestor)
    {
        var stack = new Stack<string>();
        for (string? item = RetainedWindowsPath.RequireCanonicalPath(path, true); item is not null; item = Path.GetDirectoryName(item)) stack.Push(item);
        while (stack.TryPop(out var item)) HoldDirectory(item, machine: machineAncestor, ancestor: machineAncestor);
    }
    private void HoldDirectory(string path, bool machine, bool ancestor = false)
    {
        if (directories.ContainsKey(path)) return;
        if (directories.Count >= 1024) throw new InvalidDataException("The fixed NSIS/source ancestor cohort exceeds its bound.");
        var handle = Track(RetainedWindowsPath.OpenDirectory(path));
        _ = NativeId(handle, path, true);
        if (machine) RequireMachineSecurity(handle, ancestor);
        directories.Add(path, handle);
    }
    private void RequireToolNamespace()
    {
        var expected = new HashSet<string>(files.Keys.Where(path => path.StartsWith(toolRoot + "\\", StringComparison.Ordinal)), StringComparer.Ordinal);
        var pending = new Queue<string>(); pending.Enqueue(toolRoot); var count = 0;
        while (pending.TryDequeue(out var directory))
        {
            if (++count > 512) throw new InvalidDataException("The actual NSIS namespace exceeds its directory bound.");
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("The normal NSIS namespace contains a redirect.");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!toolDirectories.TryGetValue(path, out var spelling) || spelling != path) throw new InvalidDataException("The normal NSIS namespace has an unrecognized directory.");
                    pending.Enqueue(path);
                }
                else if (path.Equals(Path.Combine(toolRoot, "uninst-nsis.exe"), StringComparison.Ordinal)) { /* passive installer extra; never consumed */ }
                else if (!expected.Remove(path)) throw new InvalidDataException("The normal NSIS namespace has an unrecognized file.");
            }
        }
        if (expected.Count != 0) throw new InvalidDataException("The normal NSIS namespace is incomplete.");
    }
    private void RequireProjectionNamespace()
    {
        var expected = new HashSet<string>(projected, StringComparer.Ordinal); var pending = new Queue<string>(); pending.Enqueue(projection);
        var count = 0;
        while (pending.TryDequeue(out var directory))
        {
            if (++count > 8) throw new InvalidDataException("The finite source projection has extra directories.");
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("The source projection contains a redirect.");
                if ((attributes & FileAttributes.Directory) != 0)
                { if (!directories.ContainsKey(path)) throw new InvalidDataException("An unheld directory entered the source projection."); pending.Enqueue(path); }
                else if (!expected.Remove(path)) throw new InvalidDataException("An unrecognized file entered the source projection.");
            }
        }
        if (expected.Count != 0) throw new InvalidDataException("The finite source projection is incomplete.");
    }
    private void CreateHeld(string path, Stream source, long length, string expectedSha)
    {
        var writer = Track(new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
        string id; Exception? primary = null;
        try
        {
            RequirePrivateSecurity(writer.SafeFileHandle, false); id = NativeId(writer.SafeFileHandle, path, false);
            var buffer = new byte[65536]; long copied = 0;
            while (copied < length)
            {
                var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, length - copied));
                if (read == 0) throw new InvalidDataException("A held source ended before its admitted length.");
                writer.Write(buffer, 0, read); copied += read;
            }
            if (source.ReadByte() != -1) throw new InvalidDataException("A held source exceeds its admitted length.");
            writer.Flush(true);
        }
        catch (Exception error) { primary = error; throw; }
        finally { try { writer.Dispose(); } catch (Exception cleanup) { if (primary is not null) throw new AggregateException(primary, cleanup); throw; } }
        _ = OpenOriginal(path, length, expectedSha, machine: false, expectedIdentity: id, privateObject: true);
    }
    private string HashEntry(ZipArchiveEntry entry)
    {
        var payload = Track(entry.Open()); var hash = Track(IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
        Exception? primary = null;
        try
        {
            var buffer = new byte[65536]; long total = 0; int read;
            while ((read = payload.Read(buffer, 0, (int)Math.Min(buffer.Length, entry.Length - total + 1))) != 0)
            {
                total += read;
                if (total > entry.Length) throw new InvalidDataException("An original archive payload exceeds its admitted length.");
                hash.AppendData(buffer, 0, read);
            }
            if (total != entry.Length) throw new InvalidDataException("An original archive payload is incomplete.");
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            var errors = new List<Exception>();
            foreach (var resource in new IDisposable[] { hash, payload }) try { resource.Dispose(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) { if (primary is not null) errors.Insert(0, primary); throw new AggregateException("Archive payload close failed.", errors); }
        }
    }
    private void CreatePrivateDirectory(string path)
    {
        if (!directories.ContainsKey(Path.GetDirectoryName(path)!)) throw new InvalidOperationException("The private projection parent is not held.");
        nint descriptor = 0; Exception? primary = null;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor("O:" + ownerSid + "D:P(A;OICI;FA;;;" + ownerSid + ")(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", 1, out descriptor, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor, Inherit = false };
            if (!CreateDirectory(path, ref attributes)) throw new IOException("The create-only source projection exists or cannot be created; preserve it.", new Win32Exception(Marshal.GetLastWin32Error()));
            HoldDirectory(path, machine: false); RequirePrivateSecurity(directories[path], true);
        }
        catch (Exception error) { primary = error; throw; }
        finally { Free(descriptor, primary); }
    }
    private static RawSecurityDescriptor ReadSecurity(SafeFileHandle handle)
    {
        var result = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var descriptor); Exception? primary = null;
        try
        {
            if (result != 0 || descriptor == 0) throw new IOException("The actual held NSIS input security is unavailable.", new Win32Exception((int)result));
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 65536) throw new InvalidDataException("The actual descriptor exceeds its bound.");
            var bytes = new byte[length]; Marshal.Copy(descriptor, bytes, 0, bytes.Length); return new RawSecurityDescriptor(bytes, 0);
        }
        catch (Exception error) { primary = error; throw; }
        finally { Free(descriptor, primary); }
    }
    private static void RequireMachineSecurity(SafeFileHandle handle, bool ancestor)
    {
        var security = ReadSecurity(handle); var acl = security.DiscretionaryAcl;
        if (security.Owner is null || !MachineOwners.Contains(security.Owner.Value) || acl is null ||
            (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 || acl.Count > 128)
            throw new InvalidDataException("A held machine tool object has an unsupported owner/DACL.");
        foreach (GenericAce ace in acl)
        {
            if (ace is not CommonAce common || common.IsCallback || common.OpaqueLength != 0 ||
                common.AceType is not (AceType.AccessAllowed or AceType.AccessDenied) ||
                (common.AceFlags & ~(AceFlags.ObjectInherit | AceFlags.ContainerInherit | AceFlags.NoPropagateInherit | AceFlags.InheritOnly | AceFlags.Inherited)) != 0)
                throw new InvalidDataException("A machine tool DACL contains an unsupported ACE shape.");
            if (common.AceQualifier == AceQualifier.AccessDenied || (common.AceFlags & AceFlags.InheritOnly) != 0 || MachineOwners.Contains(common.SecurityIdentifier.Value)) continue;
            // Read/execute and READ_CONTROL/SYNCHRONIZE are safe. Only the
            // existing ancestor profile may grant creation of unrelated dirs.
            // Generic write/all, DELETE_CHILD, DAC/owner changes and other
            // unknown rights are never silently mapped into read permission.
            uint allowed = 0xa01200a9u | (ancestor ? 4u : 0u);
            if ((unchecked((uint)common.AccessMask) & ~allowed) != 0)
                throw new InvalidDataException("An untrusted principal can mutate the actual tool object or named ancestor.");
        }
    }
    private void RequirePrivateSecurity(SafeFileHandle handle, bool directory)
    {
        var security = ReadSecurity(handle); var acl = security.DiscretionaryAcl;
        if (security.Owner?.Value != ownerSid || acl is null || acl.Count != 3 ||
            (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 || directory && (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
            throw new InvalidDataException("A new projection object is not private to the actual owner.");
        var expected = new HashSet<string>(new[] { ownerSid, "S-1-5-18", "S-1-5-32-544" }, StringComparer.Ordinal);
        foreach (GenericAce ace in acl)
            if (ace is not CommonAce common || common.AceType != AceType.AccessAllowed || common.IsCallback || common.OpaqueLength != 0 ||
                common.AccessMask != 0x001f01ff || common.AceFlags != (directory ? AceFlags.ObjectInherit | AceFlags.ContainerInherit : AceFlags.Inherited) ||
                !expected.Remove(common.SecurityIdentifier.Value)) throw new InvalidDataException("A new projection DACL differs from its fixed private profile.");
        if (expected.Count != 0) throw new InvalidDataException("The projection DACL is incomplete.");
    }
    private static string NativeId(SafeFileHandle handle, string path, bool directory)
    {
        RetainedWindowsPath.RequireKind(handle, directory);
        if (!GetFileInformationByHandle(handle, out var info) || !directory && info.Links != 1) throw new IOException("An input is not one plain retained object.");
        var identity = new byte[24];
        if (!GetFileInformationByHandleEx(handle, 18, identity, identity.Length) || !identity.Skip(8).Any(value => value != 0)) throw new IOException("The actual NSIS input identity is unavailable.");
        var text = new StringBuilder(512); var length = GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, 0);
        if (length == 0 || length >= text.Capacity || !text.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) || !text.ToString()[4..].Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("A retained NSIS input resolves through another namespace.");
        return Convert.ToHexString(identity);
    }
    private static void RequireAbsent(string path)
    {
        try { _ = File.GetAttributes(path); } catch (FileNotFoundException error) when ((error.HResult & 0xffff) == 2) { return; }
        throw new IOException("The fixed inner output already exists; preserve the original attempt.");
    }
    public void Dispose()
    {
        if (!Monitor.IsEntered(parentGate)) throw new InvalidOperationException("The parent gate is required for NSIS input release.");
        if (disposed) { if (disposeFailure is not null) throw new InvalidOperationException("The original NSIS input release failed and remains unresolved.", disposeFailure); return; }
        disposed = true; // no reuse, even if a later close fails
        var errors = new List<Exception>();
        for (var i = owned.Count - 1; i >= 0; i--) try { owned[i].Dispose(); } catch (Exception error) { errors.Add(error); }
        if (errors.Count != 0) { disposeFailure = new AggregateException("NSIS input release failed; all original close attempts were made.", errors); throw disposeFailure; }
        // No tool, original source, projection, wrapper or output is deleted.
    }
    private T Track<T>(T value) where T : IDisposable
    { try { owned.Add(value); return value; } catch (Exception primary) { try { value.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; } }
    private static void Free(nint descriptor, Exception? primary)
    { if (descriptor != 0 && LocalFree(descriptor) != 0) { var cleanup = new Win32Exception(Marshal.GetLastWin32Error()); if (primary is not null) throw new AggregateException(primary, cleanup); throw cleanup; } }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { internal int Length; internal nint Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool Inherit; }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo { internal uint Attributes; internal FileTime Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out nint descriptor, out uint length);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetSecurityInfo(SafeFileHandle handle, int kind, uint information, out nint owner, out nint group, out nint dacl, out nint sacl, out nint descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern nint LocalFree(nint memory);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, [Out] byte[] information, int bytes);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
}
