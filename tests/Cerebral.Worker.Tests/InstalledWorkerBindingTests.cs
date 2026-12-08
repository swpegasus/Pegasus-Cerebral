using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Client;
using Cerebral.Core;

namespace Cerebral.Worker.Tests;

/// <summary>Synthetic document/OS-fact policy fixtures. No registry, service, ACL, identity or pipe is modified or authenticated.</summary>
public static class InstalledWorkerBindingTests
{
    public static void Run()
    {
        var checks = 0;
        void Check(bool condition, string label) { if (!condition) throw new InvalidOperationException("FAIL: " + label); checks++; }
        void Reject<T>(Action action, string label) where T : Exception
        {
            try { action(); }
            catch (T) { checks++; return; }
            throw new InvalidOperationException("FAIL: " + label);
        }
        var owner = "S-1-5-21-100-200-300-1001";
        var binding = new InstalledWorkerBinding(1, "123456781234123412341234567890ab", owner,
            InstalledWorkerBinding.ExpectedServiceName, InstalledWorkerBinding.LocalServiceSid,
            @"C:\Program Files\Pegasus\Cerebral\Applications\Worker\Cerebral.Worker.exe", @"C:\ProgramData\Pegasus\Cerebral");
        byte[] Encode(InstalledWorkerBinding value) => JsonSerializer.SerializeToUtf8Bytes(value, CerebralJson.Options);
        var bytes = Encode(binding);
        Check(InstalledWorkerBinding.Parse(bytes) == binding, "strict enrollment document round trips");
        Check(InstalledWorkerBinding.Parse(Encoding.UTF8.GetBytes(binding.ToJson())) == binding,
            "canonical enrollment serialization revalidates and round trips");
        Check(binding.PipeEndpoint() == new LocalWorkerEndpoint("Pegasus.Cerebral.Service." + binding.BindingId, binding.BindingId),
            "installed pipe identity is derived only from the protected nonsecret binding ID");
        Check(InstalledWorkerBindingStore.RegistryPath == @"Software\Pegasus\Cerebral\LocalTransport"
            && InstalledWorkerBindingStore.BindingValueName == "BindingJson", "binding reader has a fixed machine registry location");
        void RejectDocument(Action<JsonObject> change)
        {
            var value = JsonNode.Parse(bytes)!.AsObject(); change(value);
            Reject<InvalidDataException>(() => InstalledWorkerBinding.Parse(Encoding.UTF8.GetBytes(value.ToJsonString())), "invalid enrollment document accepted");
        }
        RejectDocument(value => value.Remove("ownerSid"));
        RejectDocument(value => value["ownerSid"] = null);
        RejectDocument(value => value["OwnerSid"] = owner);
        RejectDocument(value => value["credential"] = "DO-NOT-EXPORT");
        RejectDocument(value => value["version"] = 2);
        RejectDocument(value => value["bindingId"] = Guid.Empty.ToString("N"));
        var duplicate = Encoding.UTF8.GetString(bytes).TrimEnd();
        duplicate = duplicate[..^1] + ",\"ownerSid\":\"" + owner + "\"}";
        Reject<InvalidDataException>(() => InstalledWorkerBinding.Parse(Encoding.UTF8.GetBytes(duplicate)), "duplicate owner field accepted");
        Reject<InvalidDataException>(() => InstalledWorkerBinding.Parse(new byte[InstalledWorkerBinding.MaximumDocumentBytes + 1]), "oversized enrollment accepted");
        Reject<InvalidDataException>(() => InstalledWorkerBinding.Parse([0x7B, 0x22, 0xFF, 0x22, 0x7D]), "malformed UTF-8 accepted");
        foreach (var sid in new[] { "S-1-5-18", "S-1-5-19", "S-1-5-32-544", "S-1-5-21-100-200-300", "S-1-5-21-100-200-300-01001", "current-user" })
            Reject<InvalidDataException>(() => (binding with { OwnerSid = sid }).Validate(), "implicit, service or noncanonical owner accepted");
        (binding with { OwnerSid = "S-1-12-1-100-200-300-400" }).Validate(); checks++;
        Reject<InvalidDataException>(() => (binding with { ServiceAccountSid = InstalledWorkerAdmission.SystemSid }).Validate(), "implicit LocalSystem elevation accepted");
        Reject<InvalidDataException>(() => (binding with { ServiceName = "OtherService" }).Validate(), "other service enrollment accepted");
        foreach (var path in new[] { @"\\server\share\state", @"\\?\C:\State", @"\\.\C:\State", @"C:\State:secret", @"C:\a\..\State", @"C:\State.", @"C:\", @"C:\NUL", @"C:\COM1.txt", "C:\\State\nOther" })
            Reject<InvalidDataException>(() => (binding with { DataDirectory = path }).Validate(), "unsafe data path accepted");
        Reject<InvalidDataException>(() => (binding with { DataDirectory = @"C:\Program Files\Pegasus\Cerebral\State" }).Validate(), "mutable data in program directory accepted");
        Reject<InvalidDataException>(() => (binding with { WorkerExecutable = @"C:\Tools\Other.exe" }).Validate(), "non-Worker executable accepted");

        var protectedKey = new InstalledWorkerRegistryProtection(InstalledWorkerAdmission.AdministratorsSid, true, true,
        [new(InstalledWorkerAdmission.AdministratorsSid, 0x000F003F, true), new(InstalledWorkerAdmission.SystemSid, 0x000F003F, true),
            new(InstalledWorkerBinding.LocalServiceSid, 0x00020019, true), new(owner, 0x00020019, true)]);
        InstalledWorkerAdmission.RequireProtectedRegistry(protectedKey); checks++;
        foreach (var protection in new[] { protectedKey with { OwnerSid = owner }, protectedKey with { DaclPresent = false }, protectedKey with { DaclProtected = false } })
            Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequireProtectedRegistry(protection), "unprotected enrollment registry accepted");
        foreach (var sid in new[] { owner, InstalledWorkerBinding.LocalServiceSid, "S-1-1-0" })
            foreach (var rights in new uint[] { 2, 4, 32, 0x10000, 0x40000, 0x80000, 0x40000000, 0x10000000, 0x02000000 })
                Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequireProtectedRegistry(protectedKey with
                { Entries = [.. protectedKey.Entries, new(sid, rights, true)] }), "unprivileged enrollment mutation right accepted");
        InstalledWorkerAdmission.RequireProtectedRegistry(protectedKey with { Entries = [.. protectedKey.Entries, new(owner, 2, false)] }); checks++;
        Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequireProtectedRegistry(protectedKey with
        { Entries = Enumerable.Repeat(new InstalledWorkerRegistryAce(owner, 0x20019, true), 129).ToArray() }), "unbounded ACL accepted");

        var service = new InstalledWorkerServiceIdentity(binding.ServiceName, binding.ServiceAccountSid, binding.WorkerExecutable,
            binding.DataDirectory, 1234, InstalledWorkerServiceState.Running);
        var process = new InstalledWorkerProcessIdentity(1234, binding.ServiceAccountSid, binding.WorkerExecutable, 0);
        InstalledWorkerAdmission.RequireServiceHost(binding, service, process); checks++;
        Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequireServiceHost(binding, service with { State = InstalledWorkerServiceState.StartPending }, process), "StartPending PID is not a verified running service identity");
        InstalledWorkerAdmission.RequirePipeServer(binding, service, process, 1234); checks++;
        var endpoint = new InstalledWorkerPipeEndpoint(1234, 0,
            new(binding.ServiceAccountSid, true, true,
            [new(binding.ServiceAccountSid, 0x001f01ff), new(owner, 0x0012019b)]));
        InstalledWorkerAdmission.RequirePipeServer(binding, service, endpoint); checks++;
        foreach (var changed in new[] { service with { State = InstalledWorkerServiceState.Stopped }, service with { State = InstalledWorkerServiceState.StopPending },
            service with { ProcessId = 4321 }, service with { ServiceName = "OtherService" }, service with { AccountSid = InstalledWorkerAdmission.SystemSid },
            service with { Executable = @"C:\Other\Cerebral.Worker.exe" }, service with { DataDirectory = @"C:\Other\State" } })
            Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequireServiceHost(binding, changed, process), "wrong observed service accepted");
        foreach (var changed in new[] { process with { ProcessId = 4321 }, process with { AccountSid = owner }, process with { SessionId = 1 },
            process with { Executable = @"C:\Other\Cerebral.Worker.exe" } })
            Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequireServiceHost(binding, service, changed), "wrong observed process accepted");
        Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequirePipeServer(binding, service, process, 4321), "spoofed pipe PID accepted");
        Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequirePipeServer(binding, service with { State = InstalledWorkerServiceState.StartPending }, process, 1234), "client admitted before service running");
        Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequirePipeServer(binding, service, endpoint with { ProcessId = 4321 }), "SCM/pipe PID mismatch accepted");
        Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequirePipeServer(binding, service, endpoint with { SessionId = 1 }), "interactive-session service pipe accepted");
        var client = new InstalledWorkerClientIdentity(owner, 1, true, false, false);
        InstalledWorkerAdmission.RequireOwnerClient(binding, client); checks++;
        InstalledWorkerAdmission.RequireOwnerClient(binding, client with { SessionId = 7 }); checks++;
        foreach (var changed in new[] { client with { UserSid = "S-1-5-21-100-200-300-1002" }, client with { SessionId = 0 },
            client with { Authenticated = false }, client with { NetworkLogon = true }, client with { Anonymous = true } })
            Reject<UnauthorizedAccessException>(() => InstalledWorkerAdmission.RequireOwnerClient(binding, changed), "nonowner or remote/anonymous caller accepted");
        var userBinding = new InstalledUserWorkerBinding(1, binding.BindingId, owner,
            binding.WorkerExecutable, binding.DataDirectory);
        var userArguments = new[] { "--installed-user-pipe", "--data", binding.DataDirectory,
            "--pipe-name", "Pegasus.Cerebral.User." + binding.BindingId,
            "--pipe-instance", "abcdefabcdefabcdefabcdefabcdefab" };
        InstalledUserWorkerAdmission.RequireStartupArguments(userArguments); checks++;
        Reject<ArgumentException>(() => InstalledUserWorkerAdmission.RequireStartupArguments(
            [.. userArguments, "--installed-pipe"]), "mixed installed host modes accepted");
        Reject<ArgumentException>(() => InstalledUserWorkerAdmission.RequireStartupArguments(
            [.. userArguments, "--data", @"C:\Other"]), "duplicate desktop data argument accepted");
        Check(InstalledUserWorkerBinding.Parse(Encoding.UTF8.GetBytes(userBinding.ToJson())) == userBinding,
            "desktop enrollment round trips without service registration fields");
        Check(InstalledWorkerBindingStore.UserBindingValueName != InstalledWorkerBindingStore.BindingValueName,
            "desktop enrollment has a distinct protected registry value");
        var locator = new RetainedGenerationFenceLocator(1, userBinding.BindingId, userBinding.OwnerSid,
            userBinding.WorkerExecutable, userBinding.DataDirectory, RetainedGenerationFenceLocator.Pending);
        var locatorJson = JsonSerializer.Serialize(locator, CerebralJson.Options);
        Check(RetainedGenerationFenceLocator.Parse(Encoding.UTF8.GetBytes(locatorJson)) == locator &&
            locator.Matches(userBinding) && InstalledWorkerBindingStore.RetainedFenceLocatorValueName !=
            InstalledWorkerBindingStore.UserBindingValueName,
            "bounded transition locator binds independent user enrollment on the protected key");
        Reject<InvalidDataException>(() => RetainedGenerationFenceLocator.Parse(Encoding.UTF8.GetBytes(
            locatorJson.TrimEnd('}') + ",\"state\":\"pending\"}")), "duplicate locator state accepted");
        Reject<InvalidDataException>(() => RetainedGenerationFenceLocator.Parse(Encoding.UTF8.GetBytes(
            locatorJson.TrimEnd('}') + ",\"head\":\"unverified\"}")), "future locator field accepted by legacy refusal parser");
        Reject<InvalidDataException>(() => (locator with { Version = 2 }).Validate(), "v2 locator accepted as legacy");
        byte[] VersionTwo(byte[] document)
        {
            var value = JsonNode.Parse(Encoding.UTF8.GetString(document))!.AsObject();
            value["version"] = 2;
            return Encoding.UTF8.GetBytes(value.ToJsonString());
        }
        var validUserBytes = Encoding.UTF8.GetBytes(userBinding.ToJson());
        var validServiceBytes = Encoding.UTF8.GetBytes(binding.ToJson());
        var validLocatorBytes = Encoding.UTF8.GetBytes(locatorJson);
        var observationType = typeof(InstalledUserWorkerFenceObservation);
        var originalConstructor = observationType.GetConstructor(
            [typeof(InstalledUserWorkerBinding), typeof(RetainedGenerationFenceLocator), typeof(InstalledWorkerBinding)]);
        var requiredConstructor = observationType.GetConstructor(
            [typeof(InstalledUserWorkerBinding), typeof(RetainedGenerationFenceLocator),
                typeof(InstalledWorkerBinding), typeof(InstalledUserWorkerGenerationCarrier)]);
        Check(originalConstructor is not null &&
            originalConstructor.GetParameters().Select(parameter => parameter.Name)
                .SequenceEqual(["UserBinding", "Locator", "ServiceBinding"], StringComparer.Ordinal) &&
            originalConstructor.GetParameters()[2].IsOptional &&
            requiredConstructor is not null &&
            requiredConstructor.GetParameters().Select(parameter => parameter.Name)
                .SequenceEqual(["UserBinding", "Locator", "ServiceBinding", "RequiredGeneration"], StringComparer.Ordinal) &&
            requiredConstructor.GetParameters().All(parameter => !parameter.IsOptional),
            "the original three-argument public constructor and explicit four-argument addition have exact signatures");
        Check(observationType.GetMethods().Where(method => method.Name == "Deconstruct")
            .Select(method => method.GetParameters().Length).SequenceEqual([3]),
            "the record retains only its original three-value deconstruction shape");
        var originalObservation = new InstalledUserWorkerFenceObservation(userBinding, locator, binding);
        var (originalUser, originalLocator, originalService) = originalObservation;
        Check(originalUser == userBinding && originalLocator == locator && originalService == binding &&
            new InstalledUserWorkerFenceObservation(userBinding, locator).ServiceBinding is null,
            "the original constructor and deconstruction retain their values and optional service default");
        var carrier = new InstalledUserWorkerGenerationCarrier(2, userBinding.BindingId, userBinding.OwnerSid,
            userBinding.WorkerExecutable, userBinding.DataDirectory, "223456781234123412341234567890ab", 1,
            new string('a', 64), new string('b', 64), new string('c', 64), new string('d', 64),
            @"C:\Users\Owner\AppData\Local\Pegasus\Cerebral\RetainedGeneration\head.v1.json",
            DatabaseLocations.MissingSelection, 1, 1);
        carrier.Validate(); checks++;
        var expandedObservation = new InstalledUserWorkerFenceObservation(userBinding, locator, binding, carrier);
        var copiedObservation = expandedObservation with { Locator = null };
        Check(expandedObservation.RequiredGeneration == carrier && copiedObservation.RequiredGeneration == carrier &&
            copiedObservation.UserBinding == userBinding && copiedObservation.Locator is null &&
            (originalObservation with { RequiredGeneration = carrier }).ServiceBinding == binding,
            "the explicit four-argument carrier and additive init property survive a record copy");
        var carrierBytes = JsonSerializer.SerializeToUtf8Bytes(carrier, CerebralJson.Options);
        Check(InstalledUserWorkerGenerationCarrier.Parse(carrierBytes) == carrier && carrier.Matches(locator),
            "version-two owner carrier has a closed passive document and matches the independent notice");
        var selectedCarrier = carrier with { DatabaseSelectionSha256 = new string('e', 64) };
        Check(InstalledUserWorkerGenerationCarrier.Parse(JsonSerializer.SerializeToUtf8Bytes(
            selectedCarrier, CerebralJson.Options)) == selectedCarrier,
            "an exact lowercase database-selection hash is distinct from absent selection metadata");
        Check(InstalledWorkerBindingStore.ParseFenceObservation(carrierBytes, validLocatorBytes, validServiceBytes, false) is
            { UserBinding: null, Locator: not null, ServiceBinding: not null, RequiredGeneration: not null } joined &&
            joined.RequiredGeneration == carrier,
            "same protected observation classifies version-two owner metadata without treating service as its owner");
        Check(InstalledWorkerBindingStore.ParseFenceObservation(carrierBytes, null, null, false) is
            { UserBinding: null, Locator: null, RequiredGeneration: not null },
            "a version-two owner carrier without its mandatory notice remains visible to the refusal gate");
        Reject<InvalidDataException>(() => InstalledUserWorkerBinding.Parse(carrierBytes),
            "the unchanged version-one getter parser accepted version-two enrollment");
        void RejectCarrier(Action<JsonObject> change, string label)
        {
            var value = JsonNode.Parse(carrierBytes)!.AsObject(); change(value);
            Reject<InvalidDataException>(() => InstalledWorkerBindingStore.ParseFenceObservation(
                Encoding.UTF8.GetBytes(value.ToJsonString()), validLocatorBytes, null, false), label);
        }
        RejectCarrier(value => value.Remove("headDocumentSha256"), "missing version-two field accepted");
        RejectCarrier(value => value["HeadPath"] = carrier.HeadPath, "case-aliased version-two field accepted");
        RejectCarrier(value => value["Version"] = 2, "case-aliased version accepted beside the exact field");
        RejectCarrier(value => value["serviceName"] = binding.ServiceName, "service role field accepted as owner carrier");
        RejectCarrier(value => value["version"] = "2", "string version accepted as a genuine integer");
        RejectCarrier(value => value["version"] = 3, "future owner carrier version fell back to legacy");
        RejectCarrier(value => value["epoch"] = 1.5, "fractional epoch accepted");
        RejectCarrier(value => value["epoch"] = 0, "zero epoch accepted");
        RejectCarrier(value => value["requiredHeadSha256"] = new string('A', 64), "uppercase commitment accepted");
        RejectCarrier(value => value["transitionId"] = Guid.Empty.ToString("N"), "empty transition ID accepted");
        RejectCarrier(value => value["headPath"] = @"C:\Other\..\head.json", "unsafe head path accepted");
        RejectCarrier(value => value["databaseSelectionSha256"] = "Missing", "noncanonical missing-selection token accepted");
        RejectCarrier(value => value["markerFormat"] = "1", "string marker format accepted");
        Reject<InvalidDataException>(() => InstalledWorkerBindingStore.ParseFenceObservation(
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(carrierBytes).TrimEnd('}') + ",\"version\":2}"),
            validLocatorBytes, null, false), "duplicate owner carrier version accepted");
        Reject<InvalidDataException>(() => InstalledWorkerBindingStore.ParseFenceObservation(
            new byte[InstalledUserWorkerGenerationCarrier.MaximumDocumentBytes + 1], null, null, false),
            "oversized owner carrier accepted");
        Check(InstalledWorkerBindingStore.ParseFenceObservation(null, null, null, false) is
            { UserBinding: null, Locator: null, ServiceBinding: null, RequiredGeneration: null },
            "true owner-binding and locator absence remains legacy without inventing service state");
        Check(InstalledWorkerBindingStore.ParseFenceObservation(validUserBytes, null, null, false).UserBinding == userBinding,
            "valid v1 owner enrollment is parsed even without a locator");
        Reject<InvalidDataException>(() => InstalledWorkerBindingStore.ParseFenceObservation(
            VersionTwo(validUserBytes), null, null, false), "v2 owner enrollment without locator became legacy absence");
        Reject<InvalidDataException>(() => InstalledWorkerBindingStore.ParseFenceObservation(
            Encoding.UTF8.GetBytes(userBinding.ToJson().TrimEnd('}') + ",\"unknown\":true}"), null, null, false),
            "malformed owner enrollment without locator became legacy absence");
        Check(InstalledWorkerBindingStore.ParseFenceObservation(validUserBytes, null, validServiceBytes, true).ServiceBinding == binding,
            "selected-root entry separately parses a present service enrollment without a locator");
        Reject<InvalidDataException>(() => InstalledWorkerBindingStore.ParseFenceObservation(
            validUserBytes, null, VersionTwo(validServiceBytes), true),
            "v2 service enrollment without locator became selected-root legacy");
        Reject<InvalidDataException>(() => InstalledWorkerBindingStore.ParseFenceObservation(
            validUserBytes, null, Encoding.UTF8.GetBytes(binding.ToJson().TrimEnd('}') + ",\"unknown\":true}"), true),
            "malformed service enrollment without locator became selected-root legacy");
        Check(InstalledWorkerBindingStore.ParseFenceObservation(validUserBytes, null, VersionTwo(validServiceBytes), false)
            is { ServiceBinding: null }, "bound-user entry does not require an unrelated service enrollment");
        Check(InstalledWorkerBindingStore.ParseFenceObservation(validUserBytes, validLocatorBytes, validServiceBytes, false)
            is { UserBinding: not null, Locator: not null, ServiceBinding: not null },
            "present locator retains all three independently parsed roles");
        Reject<InvalidDataException>(() => InstalledUserWorkerBinding.Parse(Encoding.UTF8.GetBytes(
            userBinding.ToJson().TrimEnd('}') + ",\"serviceName\":\"PegasusCerebral\"}")),
            "service-shaped fields accepted by desktop enrollment");
        InstalledUserWorkerAdmission.RequireLegacyTransition(binding, userBinding); checks++;
        Reject<UnauthorizedAccessException>(() => InstalledUserWorkerAdmission.RequireLegacyTransition(binding,
            userBinding with { DataDirectory = @"C:\Other\Data" }), "different durable data root accepted during desktop transition");
        Reject<UnauthorizedAccessException>(() => InstalledUserWorkerAdmission.RequireLegacyTransition(binding,
            userBinding with { OwnerSid = "S-1-5-21-100-200-300-1002" }), "different owner accepted during desktop transition");
        Reject<UnauthorizedAccessException>(() => InstalledUserWorkerAdmission.RequireLegacyTransition(binding,
            userBinding with { BindingId = Guid.NewGuid().ToString("N") }), "different installation accepted during desktop transition");
        var userProcess = new InstalledWorkerProcessIdentity(4567, owner, userBinding.WorkerExecutable, 1);
        InstalledUserWorkerAdmission.RequireHost(userBinding, userProcess); checks++;
        InstalledUserWorkerAdmission.RequireOwnerClient(userBinding,
            new InstalledWorkerProcessIdentity(8910, owner, @"C:\Program Files\Pegasus\Cerebral\Applications\Desktop\Cerebral.Orchestrator.exe", 1)); checks++;
        foreach (var changed in new[] { userProcess with { ProcessId = 0 }, userProcess with { SessionId = 0 },
            userProcess with { AccountSid = binding.ServiceAccountSid },
            userProcess with { Executable = @"C:\Other\Cerebral.Worker.exe" } })
            Reject<UnauthorizedAccessException>(() => InstalledUserWorkerAdmission.RequireHost(userBinding, changed),
                "nonowner desktop Worker host accepted");
        Reject<UnauthorizedAccessException>(() => InstalledUserWorkerAdmission.RequireOwnerClient(userBinding,
            userProcess with { AccountSid = binding.ServiceAccountSid }), "service account accepted as desktop client");
        var desktopCaller = new InstalledWorkerClientIdentity(owner, 1, true, false, false);
        InstalledUserWorkerAdmission.RequireOwnerClient(userBinding, desktopCaller, 1); checks++;
        foreach (var changed in new[] { desktopCaller with { SessionId = 2 },
            desktopCaller with { UserSid = binding.ServiceAccountSid }, desktopCaller with { Authenticated = false },
            desktopCaller with { NetworkLogon = true }, desktopCaller with { Anonymous = true } })
            Reject<UnauthorizedAccessException>(() => InstalledUserWorkerAdmission.RequireOwnerClient(userBinding,
                changed, 1), "wrong installed desktop caller admitted");
        var userEndpoint = new LocalWorkerEndpoint("Pegasus.Cerebral.User." + binding.BindingId,
            "abcdefabcdefabcdefabcdefabcdefab");
        InstalledUserWorkerAdmission.RequireEndpoint(userBinding, userEndpoint); checks++;
        Reject<UnauthorizedAccessException>(() => InstalledUserWorkerAdmission.RequireEndpoint(userBinding,
            userEndpoint with { PipeName = binding.PipeEndpoint().PipeName }), "service endpoint accepted for desktop mode");
        Reject<ArgumentException>(() => InstalledUserWorkerAdmission.RequireEndpoint(userBinding,
            userEndpoint with { InstanceId = Guid.Empty.ToString("N") }), "empty desktop generation accepted");
        var expectedUser = new LocalWorkerExpectedOwner(userEndpoint, 4567, 123456789,
            binding.WorkerExecutable, owner, 1, binding.DataDirectory,
            [binding.WorkerExecutable, "--installed-user-pipe", "--data", binding.DataDirectory,
                "--pipe-name", userEndpoint.PipeName, "--pipe-instance", userEndpoint.InstanceId]);
        Check(expectedUser.Endpoint == userEndpoint, "exact installed-user native arguments admitted");
        var dotnetHost = @"C:\Program Files\dotnet\dotnet.exe";
        var workerEntry = Path.ChangeExtension(binding.WorkerExecutable, ".dll")!;
        string[][] hostForms = [[binding.WorkerExecutable], [dotnetHost, workerEntry],
            [dotnetHost, "exec", workerEntry]];
        foreach (var host in hostForms)
        {
            foreach (var mode in new[] { "--dev-mode", "--no-dev-mode" })
            {
                string[] trailing = [.. host, .. userArguments, mode];
                var expected = new LocalWorkerExpectedOwner(userEndpoint, 4567, 123456789,
                    host[0], owner, 1, binding.DataDirectory, trailing);
                Check(expected.NativeArgv.SequenceEqual(trailing, StringComparer.Ordinal),
                    "the reviewed native argv retains the exact development flag and host form");
                string[] leading = [.. host, mode, .. userArguments];
                expected = new LocalWorkerExpectedOwner(userEndpoint, 4567, 123456789,
                    host[0], owner, 1, binding.DataDirectory, leading);
                Check(expected.NativeArgv.SequenceEqual(leading, StringComparer.Ordinal),
                    "the reviewed native argv retains an early development flag without moving it");
            }
            string[][] invalidDevelopmentTails =
            [
                ["--dev-mode", "--dev-mode"], ["--no-dev-mode", "--no-dev-mode"],
                ["--dev-mode", "--no-dev-mode"], ["--no-dev-mode", "--dev-mode"],
                ["--dev-mode", "true"], ["--no-dev-mode", "false"],
                ["--Dev-mode", "true"], ["--NO-DEV-MODE", "false"],
                ["--dev-mode=1", "true"], ["--other", "value"]
            ];
            foreach (var tail in invalidDevelopmentTails)
                Reject<ArgumentException>(() => new LocalWorkerExpectedOwner(userEndpoint, 4567, 123456789,
                    host[0], owner, 1, binding.DataDirectory, [.. host, .. userArguments, .. tail]),
                    "duplicate, conflicting, valued or unknown development flag accepted");
        }
        string[] localFlags = ["--local-run", "--data", binding.DataDirectory,
            "--pipe-name", userEndpoint.PipeName, "--pipe-instance", userEndpoint.InstanceId,
            "--engines", @"C:\Program Files\Pegasus\Cerebral\Engines", "--model-admission-closed"];
        foreach (var mode in new[] { "--dev-mode", "--no-dev-mode" })
        {
            string[] native = [binding.WorkerExecutable, .. localFlags, mode];
            var expected = new LocalWorkerExpectedOwner(userEndpoint, 4567, 123456789,
                binding.WorkerExecutable, owner, 1, binding.DataDirectory, native);
            Check(expected.NativeArgv.SequenceEqual(native, StringComparer.Ordinal),
                "the local-run native argv retains its exact closed model and development flags");
        }
        Reject<ArgumentException>(() => new LocalWorkerExpectedOwner(userEndpoint, 4567, 123456789,
            binding.WorkerExecutable, owner, 1, binding.DataDirectory,
            [binding.WorkerExecutable, "--installed-user-pipe", "--data", binding.DataDirectory,
                "--pipe-name", userEndpoint.PipeName, "--pipe-instance", userEndpoint.InstanceId,
                "--service-plugins", @"C:\Other"]), "installed user mode accepted injected code path");
        Console.WriteLine($"Installed Worker binding: {checks} synthetic document, ACL and identity-policy assertions passed. No installed enrollment, Windows pipe authentication or service was exercised.");
    }
}
