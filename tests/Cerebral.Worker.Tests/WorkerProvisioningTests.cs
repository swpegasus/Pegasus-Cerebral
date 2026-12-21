using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Cerebral.Client;
using Cerebral.Core;
using Cerebral.Worker;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

public static class WorkerProvisioningTests
{
    public static void Run()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cerebral-worker-provisioning-" + Guid.NewGuid().ToString("N")));
        var checks = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("FAIL: " + label);
            checks++;
            Console.WriteLine("PASS: " + label);
        }
        static bool Rejects(Action action)
        {
            try { action(); return false; }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException) { return true; }
        }
        static bool RejectsAccess(Action action)
        {
            try { action(); return false; }
            catch (Exception error) when (error is UnauthorizedAccessException or InvalidDataException) { return true; }
        }

        try
        {
            Directory.CreateDirectory(root);
            var unsupportedLinuxAbi = false;
            try { _ = WorkerInvitationOutputUnix.FlagsForArchitecture(Architecture.X86); }
            catch (PlatformNotSupportedException) { unsupportedLinuxAbi = true; }
            Check(WorkerInvitationOutputUnix.FlagsForArchitecture(Architecture.X64) == (0x10000, 0x20000) &&
                  WorkerInvitationOutputUnix.FlagsForArchitecture(Architecture.Arm64) == (0x4000, 0x8000) &&
                  unsupportedLinuxAbi,
                "Linux descriptor flags distinguish x64 and ARM64 rather than sharing unsafe values");
            Check(WorkerInvitationOutputUnix.SupportedFileSystem(0xEF53) &&
                  WorkerInvitationOutputUnix.SupportedFileSystem(0x58465342) &&
                  WorkerInvitationOutputUnix.SupportedFileSystem(0x9123683E) &&
                  WorkerInvitationOutputUnix.SupportedFileSystem(0x01021994) &&
                  !WorkerInvitationOutputUnix.SupportedFileSystem(0x794c7630) &&
                  !WorkerInvitationOutputUnix.SupportedFileSystem(0x6969) &&
                  !WorkerInvitationOutputUnix.SupportedFileSystem(0x9fa0),
                "Linux invitation output admits only the closed local filesystem profile");
            var statx = new byte[256];
            BinaryPrimitives.WriteUInt32LittleEndian(statx.AsSpan(0), 0x30f);
            BinaryPrimitives.WriteUInt32LittleEndian(statx.AsSpan(16), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(statx.AsSpan(20), 1001);
            BinaryPrimitives.WriteUInt16LittleEndian(statx.AsSpan(28), 0x81a4);
            BinaryPrimitives.WriteUInt64LittleEndian(statx.AsSpan(32), 0x1020304050607080);
            BinaryPrimitives.WriteUInt64LittleEndian(statx.AsSpan(40), 123);
            BinaryPrimitives.WriteUInt32LittleEndian(statx.AsSpan(136), 8);
            BinaryPrimitives.WriteUInt32LittleEndian(statx.AsSpan(140), 2);
            var decoded = WorkerInvitationOutputUnix.DecodeStatx(statx);
            BinaryPrimitives.WriteUInt32LittleEndian(statx.AsSpan(0), 0x30e);
            var missingStatxField = false;
            try { _ = WorkerInvitationOutputUnix.DecodeStatx(statx); }
            catch (PlatformNotSupportedException) { missingStatxField = true; }
            Check(decoded is { Uid: 1001, Mode: 0x81a4, Links: 1, Inode: 0x1020304050607080,
                      Major: 8, Minor: 2, Size: 123 } && missingStatxField,
                "Linux statx decoder uses fixed owner, mode, identity and size offsets and refuses missing fields");
            if (OperatingSystem.IsWindows())
            {
                using var operatorIdentity = WindowsIdentity.GetCurrent();
                var operatorSid = operatorIdentity.User ?? throw new InvalidOperationException("The fixture needs an operator SID.");
                var privateDirectory = Path.Combine(root, "private-invitations");
                var directorySecurity = new DirectorySecurity();
                directorySecurity.SetOwner(operatorSid);
                directorySecurity.SetAccessRuleProtection(true, false);
                foreach (var principal in new[] { operatorSid.Value, "S-1-5-18", "S-1-5-32-544" })
                    directorySecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(principal),
                        FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(root).SetAccessControl(directorySecurity);
                new DirectoryInfo(privateDirectory).Create(directorySecurity);
                var output = Path.Combine(privateDirectory, "Pegasus-Fixture.CerebralWorker");
                static byte[] Descriptor(SecurityIdentifier owner, params GenericAce[] entries)
                {
                    var acl = new RawAcl(2, entries.Length);
                    for (var index = 0; index < entries.Length; index++) acl.InsertAce(index, entries[index]);
                    var descriptor = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent, owner, null, null, acl);
                    var bytes = new byte[descriptor.BinaryLength];
                    descriptor.GetBinaryForm(bytes, 0);
                    return bytes;
                }
                static CommonAce Allow(SecurityIdentifier principal, int rights, AceFlags flags = AceFlags.None,
                    bool callback = false) => new(flags, AceQualifier.AccessAllowed, rights, principal, callback, []);
                static CommonAce Deny(SecurityIdentifier principal, int rights) =>
                    new(AceFlags.None, AceQualifier.AccessDenied, rights, principal, false, []);
                var foreign = new SecurityIdentifier("S-1-5-11");
                var ownerAllow = Allow(operatorSid, (int)FileSystemRights.FullControl);
                var safeRead = Allow(foreign, unchecked((int)0x001200A9));
                var volumeModify = Descriptor(new SecurityIdentifier("S-1-5-18"), Allow(foreign, 0x001301bf), ownerAllow);
                WorkerInvitationOutput.RequireRawAccessDescriptor(volumeModify, operatorSid.Value, false, systemVolume: true);
                Check(RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(volumeModify, operatorSid.Value, false)) &&
                      RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(volumeModify, operatorSid.Value, true, true)) &&
                      RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                          Descriptor(operatorSid, Allow(new SecurityIdentifier("S-1-5-32-545"), 0x001301bf)), operatorSid.Value, false, true)),
                    "only a verified system volume can carry the authenticated-users Modify rule");
                foreach (var dangerous in new[] { 0x40, 0x40000, 0x80000 })
                    Check(RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                        Descriptor(operatorSid, Allow(foreign, 0x001301bf | dangerous)), operatorSid.Value, false, true)),
                        "volume cannot grant child deletion, DACL changes or ownership");
                var safeDescriptor = Descriptor(operatorSid, Deny(foreign, 0x2), safeRead, ownerAllow);
                WorkerInvitationOutput.RequireRawAccessDescriptor(safeDescriptor, operatorSid.Value, privateLeaf: false);
                Check(RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(safeDescriptor,
                          operatorSid.Value, privateLeaf: true)) &&
                      RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                          Descriptor(operatorSid, Allow(foreign, unchecked((int)0x10000000)), ownerAllow), operatorSid.Value, false)) &&
                      RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                          Descriptor(operatorSid, Allow(foreign, unchecked((int)0x40000000)), ownerAllow), operatorSid.Value, false)) &&
                      RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                          Descriptor(operatorSid, Allow(foreign, 0x2), ownerAllow), operatorSid.Value, false)) &&
                      RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                          Descriptor(operatorSid, Allow(foreign, 0x100), ownerAllow), operatorSid.Value, false)),
                    "raw invitation ACL admits read-only ancestor access but rejects private foreign or generic mutation rights");
                WorkerInvitationOutput.RequireRawAccessDescriptor(
                    Descriptor(operatorSid, Allow(foreign, unchecked((int)0x10000000), AceFlags.InheritOnly), ownerAllow),
                    operatorSid.Value, privateLeaf: false);
                Check(RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                          Descriptor(operatorSid, Allow(foreign, 0x1, callback: true), ownerAllow), operatorSid.Value, false)) &&
                      RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                          Descriptor(operatorSid, new ObjectAce(AceFlags.None, AceQualifier.AccessAllowed, 0x1,
                              foreign, ObjectAceFlags.ObjectAceTypePresent, Guid.NewGuid(), Guid.Empty, false, []), ownerAllow),
                          operatorSid.Value, false)) &&
                      RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(
                          Descriptor(operatorSid, Allow(foreign, 0x02000000), ownerAllow), operatorSid.Value, false)),
                    "raw invitation ACL refuses callback, object and unknown rights while allowing inherit-only ancestor rules");
                foreach (var flags in new[] { ControlFlags.None, ControlFlags.DiscretionaryAclPresent })
                {
                    var nullAcl = new RawSecurityDescriptor(flags, operatorSid, null, null, null);
                    var bytes = new byte[nullAcl.BinaryLength];
                    nullAcl.GetBinaryForm(bytes, 0);
                    Check(RejectsAccess(() => WorkerInvitationOutput.RequireRawAccessDescriptor(bytes,
                        operatorSid.Value, privateLeaf: false)),
                        "missing or null invitation DACL never appears as an empty harmless rule list");
                }
                var unicodePath = @"C:\Temp\Pégasus-漢😀.CerebralWorker";
                var nsisBytes = WorkerInvitationOutput.EncodeNsisPath(unicodePath);
                Check(nsisBytes[0] == 'C' && nsisBytes[1] == 0 &&
                      new UnicodeEncoding(false, false, true).GetString(nsisBytes) == unicodePath + "\r\n" &&
                      !nsisBytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }) &&
                      Rejects(() => WorkerInvitationOutput.EncodeNsisPath("bad\rpath")) &&
                      Rejects(() => WorkerInvitationOutput.EncodeNsisPath("bad\npath")) &&
                      Rejects(() => WorkerInvitationOutput.EncodeNsisPath("bad\0path")) &&
                      Rejects(() => WorkerInvitationOutput.EncodeNsisPath("bad\uD800path")) &&
                      Rejects(() => WorkerInvitationOutput.Inspect(root, "Fixture",
                          Path.Combine(privateDirectory, "COM¹.txt.CerebralWorker"))),
                    "installer path projection preserves Unicode without BOM and rejects superscript device aliases");
                var closeOrder = new List<string>();
                var closeFailure = WorkerInvitationOutput.CloseAll(
                    () => { closeOrder.Add("stream"); throw new IOException("synthetic stream close"); },
                    new Action[] { () => { closeOrder.Add("parent2"); throw new IOException("synthetic parent close"); },
                        () => closeOrder.Add("parent1") });
                Check(closeOrder.SequenceEqual(["stream", "parent2", "parent1"]) &&
                      closeFailure is AggregateException { InnerExceptions.Count: 2 },
                    "a stream close failure does not skip retained ancestor releases or hide cleanup uncertainty");
                var preview = WorkerInvitationOutput.Inspect(root, "Fixture", output);
                Check(preview is { Intent: "explicit", Location: "explicit", Ready: true } &&
                      preview.Path == output && !File.Exists(output),
                    "invitation preview resolves an explicit private path without creating a file");
                var defaultName = "Fixture" + Guid.NewGuid().ToString("N");
                var selectedDefault = WorkerInvitationOutput.Inspect(root, defaultName, null);
                var staleDefault = Path.Combine(root, "earlier-default", "Pegasus-" + defaultName + ".CerebralWorker");
                var stalePinRejected = false;
                try { using var _ = WorkerInvitationOutput.Reserve(root, defaultName, null, staleDefault); }
                catch (InvalidOperationException) { stalePinRejected = true; }
                Check(stalePinRejected && selectedDefault.Location == "operator-profile" && !File.Exists(selectedDefault.Path),
                    "a stale reviewed default destination refuses before creating the newly selected output");
                using (var reserved = WorkerInvitationOutput.Reserve(root, "Fixture", output))
                {
                    Check(!reserved.Existing && reserved.Path == output && File.Exists(output),
                        "invitation reservation creates one private file before any provisioning mutation");
                    reserved.Stream.Write(Encoding.UTF8.GetBytes("fixture-only"));
                    reserved.Stream.Flush(true);
                }
                using (var retained = WorkerInvitationOutput.Reserve(root, "Fixture", output))
                {
                    var contents = new byte[checked((int)retained.Stream.Length)];
                    retained.Stream.ReadExactly(contents);
                    Check(retained.Existing && Encoding.UTF8.GetString(contents) == "fixture-only",
                        "invitation reuse retains the exact existing private file without overwrite");
                }
                directorySecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-19"),
                    FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(root).SetAccessControl(directorySecurity);
                var afterPlannedGrant = WorkerInvitationOutput.Inspect(root, defaultName, null);
                Check(afterPlannedGrant.Path == selectedDefault.Path && afterPlannedGrant.Location == "operator-profile" &&
                      !File.Exists(afterPlannedGrant.Path),
                    "planned Worker service access to data leaves the private default path stable without writing it");
            }
            var now = DateTimeOffset.UtcNow;
            var invitation = new WorkerProvisioningPackage("worker-1", "Garage % Worker = ARM64",
                "http://garage-worker:2667", "installation-1", "provisioning-1", now.AddHours(1), new string('A', 48));
            var encoded = new UTF8Encoding(false).GetBytes(invitation.Serialize());
            var parsed = WorkerProvisioningPackage.Parse(encoded);
            Check(parsed == invitation, "Worker invitation round-trips through the bounded INI contract");
            Check(parsed.ToPendingRegistration(new string('B', 48)) is { RequiresConfiguration: true, AccessKey.Length: 48 },
                "an imported invitation starts as a pending connection with a replacement management key");
            Check(Rejects(() => WorkerProvisioningPackage.Parse(Encoding.UTF8.GetBytes(invitation.Serialize() + "Unexpected=value\r\n"))) &&
                  Rejects(() => WorkerProvisioningPackage.Parse(Encoding.UTF8.GetBytes(invitation.Serialize().Replace(
                      "WorkerId=worker-1\r\n", "WorkerId=worker-1\r\nWorkerId=again\r\n", StringComparison.Ordinal)))) &&
                  Rejects(() => (invitation with { Url = "http://0.0.0.0:2667" }).Validate()) &&
                  Rejects(() => (invitation with { ExpiresAt = now.AddMinutes(-2) }).Validate()),
                "invitation parsing rejects unknown, duplicate, wildcard and expired input");

            var store = new StateStore(root);
            var configuration = new Configuration(store);
            var provisioned = configuration.ProvisionStandalone("Garage Worker", "http://0.0.0.0:2667", true, now);
            Check(provisioned.StandaloneWorker && !provisioned.Coordinator && provisioned.AllowLan && provisioned.AutoSelectAvailablePort &&
                  provisioned.ProvisioningExpiresAt == now.AddDays(7) && provisioned.AccessKey.Length >= 24 &&
                  configuration.ManagementStatus().State == "awaiting-claim",
                "new standalone Worker provisioning creates one bounded unassigned bootstrap state");
            var preserved = configuration.ProvisionStandalone("Ignored repair name", "http://0.0.0.0:2999", false, now.AddHours(1));
            Check(preserved.ProvisioningId == provisioned.ProvisioningId && preserved.AccessKey == provisioned.AccessKey &&
                  preserved.ListenUrl == "http://0.0.0.0:2667",
                "repair before claim preserves the invitation already issued to the owner");
            var pinned = configuration.PinStandaloneEndpoint("http://0.0.0.0:2669");
            Check(pinned.ListenUrl == "http://0.0.0.0:2669" && !pinned.AutoSelectAvailablePort,
                "setup can pin the actual port selected by the Worker before emitting its invitation");

            var controllerId = "cerebral-controller-1";
            var managementKey = new string('C', 48);
            var assigned = configuration.ClaimStandalone(provisioned.ProvisioningId!, controllerId, "Main Cerebral", managementKey, now.AddHours(2));
            Check(assigned is { State: "assigned", ControllerInstallationId: "cerebral-controller-1", ControllerName: "Main Cerebral",
                      ProvisioningExpiresAt: null } && configuration.Get().AccessKey == managementKey &&
                  configuration.Get().ProvisioningId is null,
                "claim atomically replaces the bootstrap credential and records the managing Cerebral installation");
            Check(configuration.ClaimStandalone(provisioned.ProvisioningId!, controllerId, "Main Cerebral", managementKey,
                      now.AddHours(2)).State == "assigned",
                "retrying a completed claim with the replacement credential is idempotent");
            Check(Rejects(() => configuration.ClaimStandalone(provisioned.ProvisioningId!, "different-controller", "Other",
                      new string('D', 48), now.AddHours(2))),
                "a claimed Worker rejects takeover by another Cerebral installation");

            var forbidden = configuration.Get();
            forbidden.AccessKey = new string('E', 48);
            Check(Rejects(() => configuration.Save(forbidden)) && configuration.Get().AccessKey == managementKey,
                "generic settings save cannot replace standalone Worker ownership or its management credential");
            var repaired = configuration.ProvisionStandalone("Repair must preserve assignment", "http://0.0.0.0:3000", true, now.AddDays(1));
            Check(repaired.ManagementControllerId == controllerId && repaired.AccessKey == managementKey &&
                  repaired.ListenUrl == "http://0.0.0.0:2669",
                "Worker repair and upgrade preserve an established Cerebral assignment");
            Check(Rejects(() => configuration.PinStandaloneEndpoint("http://0.0.0.0:2670")),
                "an assigned Worker cannot be silently rebound through bootstrap finalization");

            var ordinary = new Configuration(new StateStore(Path.Combine(root, "integrated")));
            Check(ordinary.ManagementStatus().State == "integrated",
                "an ordinary full Cerebral installation is distinguished from a standalone Worker");
            Check(Rejects(() => ordinary.ProvisionStandalone("Must not replace Cerebral", "http://0.0.0.0:2667", true, now)),
                "standalone provisioning cannot convert an existing full Cerebral data store");
            Console.WriteLine($"Worker provisioning: {checks} checks passed (real SQLite and temporary files; no service or firewall mutation).");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!root.StartsWith(temp, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected Worker provisioning fixture root.");
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public static async Task RunLiveAsync(string workerAssembly)
    {
        var worker = Path.GetFullPath(workerAssembly);
        if (!File.Exists(worker) || !Path.GetFileName(worker).Equals("Cerebral.Worker.dll", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Provide the built Cerebral.Worker.dll for live provisioning acceptance.", worker);
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cerebral-worker-provisioning-live-" + Guid.NewGuid().ToString("N")));
        Process? process = null;
        try
        {
            Directory.CreateDirectory(root);
            var configuration = new Configuration(new StateStore(root));
            var port = AvailableWildcardPort();
            var provisioned = configuration.ProvisionStandalone("Live provisioned Worker", $"http://0.0.0.0:{port}", false);
            var address = FindLanAddress();
            var url = $"http://{address}:{port}";
            var start = new ProcessStartInfo(FindDotnet())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(worker)!
            };
            start.ArgumentList.Add(worker);
            start.ArgumentList.Add("--data"); start.ArgumentList.Add(root);
            process = Process.Start(start) ?? throw new InvalidOperationException("Live Worker process did not start.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var health = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { BaseAddress = new Uri(url + "/"), Timeout = TimeSpan.FromSeconds(1) };
            health.DefaultRequestHeaders.Add("X-Cerebral-Key", provisioned.AccessKey);
            while (true)
            {
                if (process.HasExited)
                    throw new InvalidOperationException("Live Worker exited before readiness: " + await process.StandardError.ReadToEndAsync());
                try
                {
                    using var response = await health.GetAsync("health", deadline.Token);
                    if (response.IsSuccessStatusCode) break;
                }
                catch (Exception error) when ((error is HttpRequestException || error is TaskCanceledException) && !deadline.IsCancellationRequested) { }
                await Task.Delay(100, deadline.Token);
            }

            using (var noKey = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                       { BaseAddress = new Uri(url + "/"), Timeout = TimeSpan.FromSeconds(2) })
            using (var unauthorized = await noKey.GetAsync("health", deadline.Token))
                if (unauthorized.StatusCode != HttpStatusCode.Unauthorized)
                    throw new InvalidOperationException("The LAN Worker accepted an unauthenticated health request.");
            var wrongKeyRejected = false;
            try
            {
                using var wrong = new CerebralClient(url, new string('W', 48));
                _ = await wrong.GetAsync<WorkerManagementStatus>("worker.management.status", cancellationToken: deadline.Token);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized) { wrongKeyRejected = true; }
            if (!wrongKeyRejected) throw new InvalidOperationException("The LAN Worker accepted an incorrect management key.");

            using var bootstrap = new CerebralClient(url, provisioned.AccessKey);
            var waiting = await bootstrap.GetAsync<WorkerManagementStatus>("worker.management.status", cancellationToken: deadline.Token);
            if (waiting.State != "awaiting-claim" || waiting.WorkerInstallationId != provisioned.InstallationId)
                throw new InvalidOperationException("Live Worker did not expose its exact pending management identity.");
            var replacement = new string('R', 48);
            var claimed = await bootstrap.GetAsync<WorkerManagementStatus>("worker.management.claim", new
            {
                provisioningId = provisioned.ProvisioningId,
                controllerInstallationId = "live-controller",
                controllerName = "Live Cerebral",
                replacementManagementKey = replacement
            }, cancellationToken: deadline.Token);
            var bootstrapRetired = false;
            try { _ = await bootstrap.GetAsync<WorkerManagementStatus>("worker.management.status", cancellationToken: deadline.Token); }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized) { bootstrapRetired = true; }
            if (!bootstrapRetired) throw new InvalidOperationException("The LAN Worker retained its bootstrap credential after claim.");
            using var controller = new CerebralClient(url, replacement);
            var confirmed = await controller.GetAsync<WorkerManagementStatus>("worker.management.status", cancellationToken: deadline.Token);
            var settings = await controller.GetAsync<HostSettings>("settings.get", cancellationToken: deadline.Token);
            if (claimed.State != "assigned" || confirmed.ControllerInstallationId != "live-controller" ||
                settings.ManagementControllerId != "live-controller" || settings.AccessKey != replacement)
                throw new InvalidOperationException("Live Worker claim was not durable through the HTTP command dispatcher.");
            Console.WriteLine("Worker provisioning live: real Worker process, non-loopback LAN HTTP route, required-key middleware, command dispatch, SQLite claim, bootstrap retirement and replacement-key confirmation passed. Windows Firewall policy was not changed.");
        }
        finally
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            process?.Dispose();
            SqliteConnection.ClearAllPools();
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!root.StartsWith(temp, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected live Worker provisioning fixture root.");
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static int AvailableWildcardPort()
    {
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FindLanAddress() => Dns.GetHostAddresses(Dns.GetHostName())
        .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))?.ToString()
        ?? throw new InvalidOperationException("Live Worker provisioning acceptance requires one non-loopback IPv4 address.");

    private static string FindDotnet()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"),
            OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe")
                : "/usr/bin/dotnet",
            Environment.ProcessPath is { } process && Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? process : null
        };
        return candidates.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            ?? throw new FileNotFoundException("The .NET host for live Worker acceptance was not found.");
    }
}
