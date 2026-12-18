using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Tools;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Private SQLite admission fixtures and actual local typed file dispatch only.
/// No installed application, Cortex provider, model inference, network or live permission changes.</summary>
public static class WorkflowToolAccessChecks
{
    public static async Task<int> RunAsync(string evidenceRoot)
    {
        if (!Path.IsPathFullyQualified(evidenceRoot))
            throw new ArgumentException("A task-owned absolute fixture root is required.", nameof(evidenceRoot));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceRoot));
        ScopedFilePolicy.RejectLinks(parent);
        var runDirectoryName = "workflow-tool-access-" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(parent, runDirectoryName);
        var workspace = Path.Combine(root, "workspace");
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException("The private workflow fixture root already exists.");
        try
        {
            Directory.CreateDirectory(workspace);
            var checks = 0;
            void Check(bool condition, string message)
            {
                if (!condition) throw new InvalidOperationException("Workflow tool access: " + message);
                checks++;
            }
            void Reject(Action action, string message)
            {
                try { action(); }
                catch (UnauthorizedAccessException) { checks++; return; }
                throw new InvalidOperationException("Workflow tool access: " + message);
            }
            var store = new StateStore(Path.Combine(root, "state"));
            var configuration = new Configuration(store);
            configuration.Get();
            var profile = new AgentProfile
            {
                Id = "access-fixture", Name = "Fixture", Role = "lead", Revision = 1,
                WorkerId = "local", ModelWorkerId = "local", ModelId = "access-model",
                AutomaticCompaction = false, FollowsModelBudgets = false,
                AllowedTools = ["*"], AllowedRoots = [workspace],
                Capabilities = ["filesystem.read", "filesystem.write", "process.execute",
                    "git.read", "network.http", "agents.delegate"]
            };
            store.Put("agent", profile.Id, profile);
            store.Put("model", profile.ModelId, new ModelRecord
            {
                Id = profile.ModelId, Path = Path.Combine(root, "never-loaded.gguf"),
                AutomaticContextSizing = false, ContextTokens = 4096, MaximumContextTokens = 4096
            });
            // Empty provider configuration ensures these checks exercise only the owned local route.
            await using var dispatcher = new ToolDispatcher(() => new HostSettings(),
                stateDirectory: Path.Combine(root, "authorization"));
            var registered = await dispatcher.ListRegisteredAsync(default);
            var owner = new EventActor(EventActorKind.User, "owner");
            var main = ConversationRolePolicy.Narrow(profile, ConversationWorkflowModule.DefinitionId, owner, null);
            Check(main.AllowedTools.All(name => name is CollaborationToolExtension.CoordinateTool or
                    CollaborationToolExtension.SubmitTool or CollaborationToolExtension.RelayAnswerTool) &&
                !main.AllowedTools.Contains("file.write"),
                "Main retains its conversation and handoff ceiling");
            var coordinator = ConversationRolePolicy.NarrowCoordinator(profile);
            var coordinatorTools = await dispatcher.ListAsync(coordinator, default);
            Check(new[] { "file.read", "file.inspect", "file.list", "file.copy", "file.write",
                    "file.append", "file.edit", "file.mkdir" }.All(name => coordinatorTools.Any(tool => tool.Name == name)),
                "light file tools survive coordinator visibility and permission filters");
            Check(!coordinatorTools.Any(tool => tool.Name is "file.search" or "process.run" or
                    "git.run" or "git.status" or "http.fetch"),
                "search, process, Git and network execution remain with workers");
            Check((await dispatcher.ListAsync(profile, default)).Any(tool => tool.Name == "file.search") &&
                profile.AllowedTools.SequenceEqual(["*"]),
                "worker tool access remains admitted and role narrowing does not mutate the saved profile");

            var explicitProfile = CerebralJson.Read<AgentProfile>(CerebralJson.Element(profile));
            explicitProfile.AllowedTools = ["file.inspect", "process.run"];
            var exact = ConversationRolePolicy.NarrowCoordinator(explicitProfile);
            Check(exact.AllowedTools.SequenceEqual(["file.inspect"]), "role selection never adds an ungranted file tool");

            var file = Path.Combine(workspace, "coordination-note.txt");
            var context = new ToolExecutionContext(coordinator, "fixture-chat", "fixture-run", workspace)
                { EnforceProfileScope = true };
            var written = await dispatcher.ExecuteAsync(new("file.write",
                CerebralJson.Element(new { path = file, content = "bounded coordination note" })), context, default);
            var read = await dispatcher.ExecuteAsync(new("file.read",
                CerebralJson.Element(new { path = file })), context, default);
            Check(written.Success && read.Success && File.ReadAllText(file) == "bounded coordination note",
                "visible admitted coordinator file tools dispatch through the real local implementation");
            var denied = await dispatcher.ExecuteAsync(new("file.search",
                CerebralJson.Element(new { path = workspace, text = "note" })), context, default);
            Check(!denied.Success, "a forged coordinator search call is refused before dispatch");
            var outside = Path.Combine(root, "outside.txt");
            Check(!(await dispatcher.ExecuteAsync(new("file.write",
                    CerebralJson.Element(new { path = outside, content = "must not write" })), context, default)).Success &&
                !File.Exists(outside), "coordinator housekeeping cannot widen file roots");

            var captured = ChatToolPermissions.Capture(profile, null, registered, "fixture-chat", null);
            var snapshotJson = await WorkerExecutionSnapshot.CaptureWithLocalGenerationAsync(
                store, captured.Effective, configuration, dispatcher, [], default, false, null, null, null,
                authenticatedCaller: owner, definitionId: ConversationWorkflowModule.DefinitionId);
            var snapshot = WorkerExecutionSnapshot.Read(snapshotJson) with
            {
                ResolvedSettingsVersion = WorkerExecutionSnapshot.ChatPermissionsVersion,
                SourceSettingsVersion = WorkerExecutionSnapshot.ChatPermissionsVersion,
                ChatPermissions = captured.Binding
            };
            var narrowed = CerebralJson.Read<AgentProfile>(CerebralJson.Element(profile));
            narrowed.Revision++;
            narrowed.AllowedTools = [];
            narrowed.Capabilities = [];
            narrowed.AllowedRoots = [];
            store.Put("agent", narrowed.Id, narrowed);
            var retained = WorkerExecutionSnapshot.EffectiveProfile(store, snapshot, profile.Id);
            Check(retained.AllowedTools.Contains("file.write") && retained.Capabilities.Contains("filesystem.write") &&
                retained.AllowedRoots.SequenceEqual([workspace]),
                "an accepted native chat retains its frozen tool, capability and root ceiling after a profile edit");
            var newAdmission = ChatToolPermissions.Capture(narrowed, null, registered, "fixture-chat", null);
            Check(newAdmission.Effective.AllowedTools.Count == 0 && newAdmission.Effective.Capabilities.Count == 0,
                "a new admission uses the changed profile authority");
            Check(!retained.AllowedTools.Contains("unregistered.future.tool"),
                "an accepted wildcard never grows beyond its captured descriptors");

            var policy = new ChatToolPermissions.Policy(ChatToolPermissions.Schema, "fixture-chat", profile.Id,
                null, 1, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, ChatToolPermissions.OwnerProvenance,
                [new("file.write", ChatToolPermissions.Deny, null, null)], []);
            store.Put(ConversationProperties.RecordKind, "fixture-chat",
                new ConversationProperties.Settings(1, DateTimeOffset.UtcNow, null, policy));
            store.Put("agent", profile.Id, profile);
            var deniedAdmission = ChatToolPermissions.Capture(profile, policy, registered, "fixture-chat", null);
            Check(!deniedAdmission.Effective.AllowedTools.Contains("file.write") &&
                WorkerExecutionSnapshot.EffectiveProfile(store, snapshot, profile.Id).AllowedTools.Contains("file.write"),
                "new saved chat denial narrows new capture without revoking the accepted run");
            var childCeiling = WorkerExecutionSnapshot.NewInstanceProfile(store, snapshot, profile.Id);
            Check(!childCeiling.AllowedTools.Contains("file.write") && childCeiling.AllowedTools.Contains("file.read") &&
                WorkerExecutionSnapshot.EffectiveProfile(store, snapshot, profile.Id).AllowedTools.Contains("file.write"),
                "a newly spawned child applies current chat denial while its admitted parent keeps its snapshot");
            var exceptionBase = CerebralJson.Read<AgentProfile>(CerebralJson.Element(profile));
            exceptionBase.AllowedTools = ["file.read"];
            exceptionBase.Capabilities = ["filesystem.read"];
            var authority = ChatToolPermissions.AuthorityFingerprint(exceptionBase);
            var writeEntry = registered.Tools.Single(entry => entry.Descriptor.Name == "file.write");
            var exceptionPolicy = policy with
            {
                Generation = 2, DecisionId = Guid.NewGuid().ToString("N"),
                Tools = [new("file.write", ChatToolPermissions.Allow, authority, writeEntry.SourceFingerprint)],
                Capabilities = [new("filesystem.write", ChatToolPermissions.Allow, authority, null)]
            };
            var approvedException = ChatToolPermissions.Capture(exceptionBase, exceptionPolicy, registered, "fixture-chat", null);
            Check(approvedException.Binding.ToolExceptions.Any(item => item.Name == "file.write") &&
                approvedException.Binding.CapabilityExceptions.Contains("filesystem.write") &&
                ChatToolPermissions.Effective(store, approvedException.Effective,
                    registered.Tools.Select(entry => entry.Descriptor).ToArray(),
                    approvedException.Binding).AllowedTools.Contains("file.write"),
                "a captured owner-approved exact tool and capability exception survives later policy edits");
            Check(!ChatToolPermissions.Capture(exceptionBase, policy, registered, "fixture-chat", null)
                    .Effective.AllowedTools.Contains("file.write"),
                "a new instance cannot reuse a removed owner exception");
            store.Put("agent", exceptionBase.Id, exceptionBase);
            store.Put(ConversationProperties.RecordKind, "fixture-chat",
                new ConversationProperties.Settings(2, DateTimeOffset.UtcNow, null, exceptionPolicy));
            var allDescriptors = registered.Tools.Select(entry => entry.Descriptor).ToArray();
            Check(ChatToolPermissions.ForNewInstance(store, approvedException.Effective,
                    allDescriptors, approvedException.Binding).AllowedTools.Contains("file.write"),
                "new admission retains an unchanged exact owner exception under matching current authority");
            store.Put(ConversationProperties.RecordKind, "fixture-chat",
                new ConversationProperties.Settings(3, DateTimeOffset.UtcNow, null, policy));
            Check(!ChatToolPermissions.ForNewInstance(store, approvedException.Effective,
                    allDescriptors, approvedException.Binding).AllowedTools.Contains("file.write"),
                "new admission cannot inherit an owner exception removed after parent acceptance");
            store.Put("agent", profile.Id, narrowed);

            using var stop = new CancellationTokenSource();
            stop.Cancel();
            var cancelledPath = Path.Combine(workspace, "cancelled.txt");
            try
            {
                await dispatcher.ExecuteAsync(new("file.write",
                    CerebralJson.Element(new { path = cancelledPath, content = "must not write" })), context, stop.Token);
                throw new InvalidOperationException("A cancelled typed dispatch was not cancelled.");
            }
            catch (OperationCanceledException) { Check(!File.Exists(cancelledPath), "explicit cancellation still prevents dispatch"); }

            var legacy = snapshot with { SourceSettingsVersion = WorkerExecutionSnapshot.Version, ChatPermissions = null };
            Check(WorkerExecutionSnapshot.EffectiveProfile(store, legacy, profile.Id).AllowedTools.Count == 0,
                "snapshots without an accepted owner binding retain conservative legacy behavior");
            narrowed.WorkerId = "another-worker";
            store.Put("agent", narrowed.Id, narrowed);
            Reject(() => WorkerExecutionSnapshot.EffectiveProfile(store, snapshot, profile.Id),
                "frozen permissions cannot bypass a changed local execution identity");
            Reject(() => WorkerExecutionSnapshot.EffectiveProfile(store, snapshot, "different-profile"),
                "frozen permissions cannot bypass an accepted profile identity mismatch");
            Check(!dispatcher.FullAccessActive, "fixture checks create no application Full Access grant");
            CheckResearchHandoff(store, snapshot, Check);
            return checks;
        }
        finally
        {
            // The scoped dispatcher is disposed before this finally; StateStore operations
            // release their connections synchronously. Release pooled handles before deletion.
            SqliteConnection.ClearAllPools();
            var cleanupRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!Path.IsPathFullyQualified(cleanupRoot) ||
                !ScopedFilePolicy.IsWithin(cleanupRoot, parent) ||
                !string.Equals(Path.GetDirectoryName(cleanupRoot), parent, comparison) ||
                !string.Equals(Path.GetFileName(cleanupRoot), runDirectoryName, StringComparison.Ordinal) ||
                !Path.GetFileName(cleanupRoot).StartsWith("workflow-tool-access-", StringComparison.Ordinal))
                throw new IOException("The private workflow fixture cleanup identity changed.");
            if (Directory.Exists(cleanupRoot))
            {
                ScopedFilePolicy.RejectLinks(cleanupRoot);
                // Inspect only this run's tree. A reparse point is refused before recursive deletion.
                var pending = new Stack<string>();
                pending.Push(cleanupRoot);
                while (pending.TryPop(out var directory))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("The private workflow fixture cleanup tree contains a reparse point.");
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                    }
                }
                Directory.Delete(cleanupRoot, recursive: true);
            }
        }
    }

    private static void CheckResearchHandoff(StateStore store, WorkerExecutionSnapshot.Snapshot template,
        Action<bool, string> check)
    {
        const string chatId = "research-access-chat";
        var lead = new AgentProfile { Id = "research-access-lead", Role = "lead", WorkerId = "local" };
        var helper = new AgentProfile
        {
            Id = "research-access-helper", Role = "helper", WorkerId = "local",
            AllowedTools = ["browser.open", "browser.screenshot", "browser.click"],
            Capabilities = ["browser.navigate", "browser.read", "browser.interact"]
        };
        store.Put("agent", lead.Id, lead);
        store.Put("agent", helper.Id, helper);
        var fingerprint = ChatToolPermissions.AuthorityFingerprint(lead);
        RegisteredToolEntry Entry(string name, string cap, char digest) =>
            new(new(name, name, WorkflowContract.EmptyObject, cap), "extension:pegasus.browser", new string(digest, 64));
        var catalog = new RegisteredToolCatalog([
            Entry("browser.open", "browser.navigate", '1'), Entry("browser.screenshot", "browser.read", '2'),
            Entry("browser.click", "browser.interact", '3')], [], new string('4', 64));
        var policy = new ChatToolPermissions.Policy(ChatToolPermissions.Schema, chatId, lead.Id,
            null, 1, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, ChatToolPermissions.OwnerProvenance,
            catalog.Tools.Select(entry => new ChatToolPermissions.Choice(entry.Descriptor.Name,
                ChatToolPermissions.Allow, fingerprint, entry.SourceFingerprint)).ToArray(),
            helper.Capabilities.Select(cap => new ChatToolPermissions.Choice(cap, ChatToolPermissions.Allow,
                fingerprint, null)).ToArray());
        store.Put(ConversationProperties.RecordKind, chatId,
            new ConversationProperties.Settings(1, DateTimeOffset.UtcNow, null, policy));
        var before = ChatToolPermissions.Capture(lead, policy, catalog, chatId, null);
        var selected = catalog.Tools.Select(entry => entry.Descriptor).ToArray();
        var frozen = template with
        {
            Profile = before.Effective, Tools = selected, AllowedTools = before.Effective.AllowedTools,
            Capabilities = before.Effective.Capabilities, ChatPermissions = before.Binding,
            SelectedToolOwners = selected.OrderBy(tool => tool.Name, StringComparer.Ordinal)
                .Select(tool => new WorkerExecutionSnapshot.SelectedToolOwner(tool.Name, null)).ToArray()
        };
        var engine = new WorkflowStore(new EventJournal(store.EngineDatabasePath));
        var main = engine.Submit(new WorkflowSubmission("research-main-run", chatId, lead.Id,
            ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
            "Research access fixture", null, WorkflowContract.EmptyObject, WorkerExecutionSnapshot.Bounded(frozen),
            Caller: new EventActor(EventActorKind.User, "owner")));
        var coordinator = new MainContextBindings(store).Reserve(chatId, lead.Id, null, lead.Id,
            main.Submission.DefinitionId, main.Submission.DefinitionVersion, "coordinator", "Coordinator");
        var parent = main.Submission with
        {
            RequestId = "research-coordinator-run", ConversationId = coordinator.ConversationId,
            Caller = new EventActor(EventActorKind.Service, "cerebral.collaboration")
        };
        store.Put("coordination-source", parent.RequestId,
            new CoordinatorSourceBinding(parent.RequestId, main.Id, chatId));
        var grants = ChatToolPermissions.OwnedBrowserGrants(store, engine, parent, helper, forNewInstance: true);
        check(grants.Select(grant => grant.Name).SequenceEqual(["browser.open", "browser.screenshot"]),
            "only read-only tools from the exact Main grant reach the owned helper");
        check(grants.All(grant => ChatToolPermissions.IsCurrentBrowserGrant(grant, catalog)) &&
            !ChatToolPermissions.IsCurrentBrowserGrant(grants[0] with { SourceFingerprint = new string('0', 64) }, catalog),
            "browser handoff requires the exact registered provider fingerprint");
        check(ChatToolPermissions.OwnedBrowserGrants(store, engine, parent with { RequestId = "unowned-run" },
            helper, forNewInstance: true).Length == 0, "a service caller without an owned Main link grants nothing");
        helper.AllowedTools.Remove("browser.screenshot");
        check(ChatToolPermissions.OwnedBrowserGrants(store, engine, parent, helper, forNewInstance: true)
            .Select(grant => grant.Name).SequenceEqual(["browser.open"]), "the helper's tool ceiling still applies");
        store.Put(ConversationProperties.RecordKind, chatId, new ConversationProperties.Settings(2,
            DateTimeOffset.UtcNow, null, policy with { Generation = 2, DecisionId = Guid.NewGuid().ToString("N"), Tools = [] }));
        check(ChatToolPermissions.OwnedBrowserGrants(store, engine, parent, helper,
            forNewInstance: true).Length == 0, "removed owner grants do not reach new helpers");
    }
}
