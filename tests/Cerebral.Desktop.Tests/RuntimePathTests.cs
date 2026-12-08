using System.IO;
using System.Reflection;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Cerebral.Desktop;
using Pegasus.SharedInstallerPublication.V1;
using Cerebral.Core;
using Microsoft.Win32;

namespace Cerebral.Desktop.Tests;

internal static class RuntimePathTests
{
    public static int Run(string? ownedScratchParent = null)
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        var parent = ownedScratchParent ?? Path.GetTempPath();
        var root = Path.Combine(parent, "cerebral-runtime-roots-" + Guid.NewGuid().ToString("N"));
        var owned = ownedScratchParent is null ? null : new OwnedRuntimeScratch(parent, root);
        var payload = Path.Combine(root, "Copied payload");
        var home = Path.Combine(root, "Selected data");
        var infer = typeof(InstallationPaths).GetMethod("InferInstallDirectory", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("The runtime-root resolver is unavailable.");
        var portable = typeof(InstallationPaths).GetMethod("ResolvePortableRoot", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("The portable-marker resolver is unavailable.");
        var projectRegistration = typeof(InstallationPaths).GetMethod("ProjectRegistration", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("The registered-root projector is unavailable.");
        var selectRegisteredPath = typeof(InstallationPaths).GetMethod("SelectRegisteredPath", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("The registered-root selector is unavailable.");
        var registeredStringValue = typeof(InstallationPaths).GetMethod("RegisteredStringValue", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("The registered-root value-kind admission is unavailable.");
        string Infer(string path) => (string)infer.Invoke(null, [path])!;
        string? Portable(string path) => (string?)portable.Invoke(null, [path]);
        object Project(bool present, object? install, object? baseDirectory, object? data, object? userData, bool unavailable = false) =>
            projectRegistration.Invoke(null, [present, install, baseDirectory, data, userData, unavailable])!;
        string State(object projection) => projection.GetType().GetProperty("State")!.GetValue(projection)!.ToString()!;
        string? Root(object projection, string property) => (string?)projection.GetType().GetProperty(property)!.GetValue(projection);
        string? Select(object projection, string name) => (string?)selectRegisteredPath.Invoke(null, [projection, name]);
        object? Value(RegistryValueKind kind, object? value) => registeredStringValue.Invoke(null, [kind, value]);
        bool Refuses(object projection)
        {
            foreach (var name in new[] { "BaseDir", "DataDir", "UserDataDir" })
            {
                try { _ = Select(projection, name); return false; }
                catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { }
            }
            return true;
        }
        var savedHome = Environment.GetEnvironmentVariable(InstallationPaths.HomeEnvironmentVariable);
        if (owned is null) Directory.CreateDirectory(root);
        Exception? primary = null;
        var cleanupFailures = new List<Exception>();
        var result = 0;
        try
        {
            owned?.Create();
            Check(Infer(payload) == payload, "A flat copied payload must resolve to its own running directory.");
            Check(Infer(Path.Combine(payload, "Applications", "Desktop")) == payload,
                "Grouped Desktop binaries must resolve their payload root.");
            Check(Infer(Path.Combine(payload, "Applications", "Worker")) == payload,
                "Grouped Worker binaries must resolve the same payload root.");
            Check(Infer(Path.Combine(payload, "Orchestrator")) == payload &&
                Infer(Path.Combine(payload, "Integrator")) == payload &&
                Infer(Path.Combine(payload, "Worker")) == payload,
                "Legacy sibling application folders must retain their payload root.");
            Check(ManagementProcess.RegisteredRootMatches(payload, payload.ToUpperInvariant() + Path.DirectorySeparatorChar, false),
                "Installed-management identity must compare canonical paths without case sensitivity.");
            Check(!ManagementProcess.RegisteredRootMatches(payload, Path.Combine(root, "Installed payload"), false),
                "A copied payload cannot acquire another installation's management identity.");
            Check(!ManagementProcess.RegisteredRootMatches(payload, null, false) &&
                !ManagementProcess.RegisteredRootMatches(payload, payload, true),
                "Unregistered and explicit portable payloads must not acquire installed-management identity.");
            var absent = Project(false, null, null, null, null);
            var programData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Pegasus", "Cerebral");
            Check(State(absent) == "Absent" && Select(absent, "DataDir") is null &&
                Root(absent, "InstallDirectory") == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Pegasus", "Cerebral") &&
                Root(absent, "BaseDirectory") == programData && Root(absent, "DataDirectory") == programData &&
                Root(absent, "UserDataDirectory") == Path.Combine(programData, "Users"),
                "Program Files and ProgramData are installation defaults, not a silent new legacy writer location.");
            var registeredInstall = Path.Combine(root, "Registered payload");
            var registeredBase = Path.Combine(root, "Registered data");
            var registeredUsers = Path.Combine(registeredBase, "Users");
            var registered = Project(true, registeredInstall, registeredBase, registeredBase, registeredUsers);
            Check(State(registered) == "Complete" && Select(registered, "DataDir") == registeredBase &&
                Select(registered, "BaseDir") == registeredBase && Select(registered, "UserDataDir") == registeredUsers &&
                Infer(payload) == payload && !ManagementProcess.RegisteredRootMatches(payload, registeredInstall, false),
                "A copied payload reads an exact registered DataDir even when DataDir equals BaseDir, without gaining installed-management identity.");
            Check(Value(RegistryValueKind.String, registeredBase) is string admitted && admitted == registeredBase &&
                new[] { Value(RegistryValueKind.ExpandString, registeredBase),
                        Value(RegistryValueKind.MultiString, new[] { registeredBase }),
                        Value(RegistryValueKind.DWord, 1), Value(RegistryValueKind.String, 1) }
                    .All(value => value is null) &&
                Refuses(Project(true, registeredInstall, registeredBase,
                    Value(RegistryValueKind.ExpandString, registeredBase), registeredUsers)),
                "Only literal REG_SZ paths may enter the registered-root projection.");
            var separateData = Path.Combine(root, "Separate service data");
            var separated = Project(true, registeredInstall, registeredBase, separateData, registeredUsers);
            Check(State(separated) == "Complete" && Select(separated, "DataDir") == separateData &&
                Select(separated, "BaseDir") == registeredBase,
                "An explicit DataDir remains authoritative instead of becoming a child of BaseDir.");
            Check(new[] { Project(true, null, registeredBase, separateData, registeredUsers),
                    Project(true, registeredInstall, null, separateData, registeredUsers),
                    Project(true, registeredInstall, registeredBase, null, registeredUsers),
                    Project(true, registeredInstall, registeredBase, separateData, null) }
                .All(projection => State(projection) == "Partial" && Refuses(projection)),
                "Any missing registered root must be refused before a fresh store is selected.");
            Check(new object?[] { "relative", @"\\server\share", registeredBase + ":stream", " ",
                    registeredBase + "\\bad\"name", registeredBase + "\\bad*name", registeredBase + "\\bad?name",
                    Path.GetPathRoot(registeredBase),
                    new string('x', 2049) }
                .All(path => Refuses(Project(true, registeredInstall, registeredBase, path, registeredUsers))),
                "Malformed registered local roots must be refused before state access.");
            if (OperatingSystem.IsWindows())
            {
                foreach (var alias in new[] { "//server/share/Cerebral", "//?/UNC/server/share/Cerebral" })
                for (var rootIndex = 0; rootIndex < 4; rootIndex++)
                {
                    object?[] roots = [registeredInstall, registeredBase, separateData, registeredUsers];
                    roots[rootIndex] = alias;
                    var aliased = Project(true, roots[0], roots[1], roots[2], roots[3]);
                    Check(State(aliased) == "Partial" && Refuses(aliased),
                        $"Alternate-separator UNC/device root {rootIndex} must be malformed, never complete or absent.");
                }
                var forwardSlashes = Project(true, registeredInstall.Replace('\\', '/'), registeredBase.Replace('\\', '/'),
                    separateData.Replace('\\', '/'), registeredUsers.Replace('\\', '/'));
                Check(State(forwardSlashes) == "Complete" && Root(forwardSlashes, "InstallDirectory") == registeredInstall &&
                    Root(forwardSlashes, "BaseDirectory") == registeredBase && Root(forwardSlashes, "DataDirectory") == separateData &&
                    Root(forwardSlashes, "UserDataDirectory") == registeredUsers,
                    "Ordinary local drive roots with forward separators must retain their exact normalized registration.");
            }
            var unavailable = Project(false, null, null, null, null, unavailable: true);
            Check(State(unavailable) == "Unavailable" && Refuses(unavailable),
                "An unreadable registration must not be treated as absent.");
            Directory.CreateDirectory(payload);
            var application = Path.Combine(payload, "Applications", "Desktop");
            Check(Portable(application) is null, "A copy alone must not opt into self-contained data.");
            var marker = Path.Combine(payload, "installation.ini");
            File.WriteAllText(marker, "[Cerebral]\nProduct=PegasusCerebral\nPortable=0\n");
            Check(Portable(application) is null, "A non-portable installation marker must keep durable-data selection.");
            File.WriteAllText(marker, "[Cerebral]\nProduct=PegasusCerebral\nPortable=1\n");
            Check(Portable(application) == payload, "An explicit portable marker must resolve the containing payload.");
            File.WriteAllText(marker, "[Cerebral]\nProduct=AnotherProduct\nPortable=1\n");
            Check(Portable(application) is null, "Another product's marker must not select Cerebral portable data.");
            var runningRoot = InstallationPaths.InstallDirectory;
            Check(ManagementProcess.SourceProgramDirectory == runningRoot &&
                BundledDesktopPluginPaths.DirectoryPath == Path.Combine(runningRoot, "Plugins", "Desktop") &&
                InstallationPaths.ToolsDirectory == Path.Combine(runningRoot, "Tools"),
                "Runtime code, bundled plugins and tools must share the executing payload.");
            Environment.SetEnvironmentVariable(InstallationPaths.HomeEnvironmentVariable, home);
            Check(InstallationPaths.InstallDirectory == runningRoot &&
                InstallationPaths.ToolsDirectory == Path.Combine(runningRoot, "Tools"),
                "A selected data home must not redirect binaries or bundled tools.");
            Check(InstallationPaths.IsPortable ||
                InstallationPaths.BaseDirectory == home && InstallationPaths.DataDirectory == Path.Combine(home, "Data") &&
                InstallationPaths.CurrentUserDataDirectory.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "An explicit data home must retain durable settings independently from the running payload.");
            result = checks + FirstRunInstallationTests.Run();
        }
        catch (Exception error) { primary = error; }
        finally
        {
            try { Environment.SetEnvironmentVariable(InstallationPaths.HomeEnvironmentVariable, savedHome); }
            catch (Exception error) { cleanupFailures.Add(error); }
            try
            {
                if (owned is not null) owned.DeleteCreatedChild();
                else if (Path.GetFullPath(root).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
            }
            catch (Exception error) { cleanupFailures.Add(error); }
            try { owned?.Dispose(); }
            catch (Exception error) { cleanupFailures.Add(error); }
        }
        if (primary is not null)
        {
            if (cleanupFailures.Count == 0) ExceptionDispatchInfo.Capture(primary).Throw();
            cleanupFailures.Insert(0, primary);
        }
        if (cleanupFailures.Count != 0)
            throw new AggregateException("Runtime-path body and independent cleanup failures are retained in order.", cleanupFailures);
        return result;
    }


    // Opt-in custody for one caller-owned diagnostic parent. This is not a store,
    // publication, installation, or general filesystem resolver.
    private sealed class OwnedRuntimeScratch(string parent, string child) : IDisposable
    {
        private DirectoryPublicationCustody? parentCustody;
        private DirectoryIdentityLease? childIdentity;
        private SecurityIdentifier? owner;
        private bool created;

        internal void Create()
        {
            if (!OperatingSystem.IsWindows() || parent.Length is < 4 or > 400 ||
                !char.IsAsciiLetter(parent[0]) || parent[1] != ':' || parent[2] != '\\' ||
                parent.Any(char.IsControl) || parent.Contains('"'))
                throw new ArgumentException("Owned scratch requires a canonical local Windows directory.");
            var normalized = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(parent);
            if (!normalized.Equals(parent, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Owned scratch requires the exact canonical directory coordinate.");
            InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
            using (var identity = WindowsIdentity.GetCurrent())
                owner = identity.User ?? throw new UnauthorizedAccessException("The ordinary owner is unavailable.");
            // Stage is the existing parent itself: retain its entire existing ancestry
            // BEFORE a child is created. No directory publication is performed.
            parentCustody = DirectoryPublicationCustody.Open(parent, parent);
            RequireOwner(parent);
            if (Directory.EnumerateFileSystemEntries(parent).Any())
                throw new IOException("The explicit owned scratch parent must already exist and be empty.");
            parentCustody.AssertOriginal(parent, parent);
            if (!CreateDirectoryNew(child, IntPtr.Zero))
                throw new IOException("A unique diagnostic child could not be created; existing collisions are never adopted.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            created = true; // Ownership survives every later failure; uncertain identity is never deleted.
            parentCustody.AssertOriginal(parent, parent);
            childIdentity = DirectoryIdentityLease.Open(child, stableNamespace: true);
            RequireOwner(child);
            if (Directory.EnumerateFileSystemEntries(child).Any())
                throw new IOException("The newly owned diagnostic child is not empty.");
        }

        private void RequireOwner(string path)
        {
            var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner);
            if (owner is null || !owner.Equals(security.GetOwner(typeof(SecurityIdentifier))))
                throw new UnauthorizedAccessException("Owned diagnostic storage must retain the current user's ownership.");
        }

        internal void DeleteCreatedChild()
        {
            if (!created) return;
            if (parentCustody is null || childIdentity is null)
                throw new IOException("The created diagnostic child's identity is uncertain; it is preserved.");
            var exact = Path.GetFullPath(child);
            if (!exact.Equals(child, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetDirectoryName(exact)!.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
                !exact.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The diagnostic cleanup target escaped its exact admitted parent.");
            parentCustody.AssertOriginal(parent, parent);
            childIdentity.AssertAt(child);
            RequireOwner(parent); RequireOwner(child);
            var expectedPayload = Path.Combine(child, "Copied payload");
            foreach (var entry in new DirectoryInfo(child).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    (entry.Attributes & FileAttributes.Directory) == 0 ||
                    !entry.FullName.Equals(expectedPayload, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The owned diagnostic inventory changed; the child is preserved.");
                foreach (var file in ((DirectoryInfo)entry).EnumerateFileSystemInfos())
                    if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                        file.Name != "installation.ini")
                        throw new IOException("The owned payload inventory changed; the child is preserved.");
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
                if (!entry.Equals(child, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The admitted parent changed; the diagnostic child is preserved.");
            // Retain the same native child identity while permitting deletion. The stable
            // body lease is dropped only after this second lease has captured that identity.
            var deletingIdentity = DirectoryIdentityLease.Open(child);
            Exception? deleteFailure = null;
            Exception? disposeFailure = null;
            try
            {
                childIdentity.AssertAt(child);
                childIdentity.Dispose(); childIdentity = null;
                parentCustody.AssertOriginal(parent, parent);
                deletingIdentity.AssertAt(child);
                RequireOwner(parent); RequireOwner(child);
                Directory.Delete(child, recursive: true);
                created = false;
            }
            catch (Exception error) { deleteFailure = error; }
            finally
            {
                try { deletingIdentity.Dispose(); }
                catch (Exception error) { disposeFailure = error; }
            }
            if (deleteFailure is not null && disposeFailure is not null)
                throw new AggregateException("Diagnostic child cleanup and lease disposal failed in order.", deleteFailure, disposeFailure);
            if (deleteFailure is not null) ExceptionDispatchInfo.Capture(deleteFailure).Throw();
            if (disposeFailure is not null) ExceptionDispatchInfo.Capture(disposeFailure).Throw();
        }

        public void Dispose()
        {
            var failures = new List<Exception>();
            try { childIdentity?.Dispose(); }
            catch (Exception error) { failures.Add(error); }
            try { parentCustody?.Dispose(); }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0)
                throw new AggregateException("Diagnostic directory custody cleanup failed.", failures);
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode,
            ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryNew(string path, IntPtr securityAttributes);
    }
}
