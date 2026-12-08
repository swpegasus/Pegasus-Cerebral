using System.Text.Json;
using Cerebral.Core;
using Cerebral.Tools;
using Cerebral.Worker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

public static class AgentProfileNoOpSaveTests
{
    public static async Task<int> RunAsync(string privateParent)
    {
        if (!Path.IsPathFullyQualified(privateParent))
            throw new ArgumentException("An absolute private fixture parent is required.");
        var root = Path.Combine(Path.GetFullPath(privateParent), "profile-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var modelPath = Path.Combine(root, "fixture.gguf");
        await File.WriteAllBytesAsync(modelPath, "GGUF"u8.ToArray());
        var store = new StateStore(Path.Combine(root, "state"));
        var configuration = new Configuration(store);
        var events = new EventHub();
        var (subscription, reader) = events.Subscribe();
        await using var runtime = new ModelRuntime(store, configuration.Get, events);
        await using var tools = new ToolDispatcher(configuration.Get);
        using var scheduler = new JobScheduler(store, configuration, new NoExecutor(), runtime, events,
            NullLogger<JobScheduler>.Instance);
        var commands = new CommandDispatcher(store, configuration, runtime, scheduler, tools, events);
        store.Put("model", "fixture-model", new ModelRecord
        {
            Id = "fixture-model", Name = "Fixture model", Path = modelPath, ContextTokens = 8192
        });
        // A fresh host with no default model runs a separate legacy migration when its first
        // lead appears. Pin the normal explicit default so this fixture isolates agents.save.
        var defaults = configuration.Get();
        defaults.DefaultModelId = "fixture-model";
        configuration.Save(defaults);
        var checks = 0;
        void Check(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
            checks++;
        }
        int Updates()
        {
            var count = 0;
            while (reader.TryRead(out var item)) if (item.Type == "agents.updated") count++;
            return count;
        }
        async Task<CommandResult> Save(AgentProfile profile) =>
            await commands.ExecuteAsync(new("agents.save", CerebralJson.Element(profile)));
        async Task<CommandResult> InspectCapabilities(string id, string? actor = null) =>
            await commands.ExecuteAsync(new("agents.capabilities.inspect", CerebralJson.Element(new { id }), actor));
        async Task<CommandResult> PatchCapabilities(string id, int revision, string hash,
            string[] add, string[] remove, string? actor = null) =>
            await commands.ExecuteAsync(new("agents.capabilities.patch", CerebralJson.Element(new
            {
                schemaVersion = 1, id, expectedRevision = revision, expectedFullProfileSha256 = hash, add, remove
            }), actor));
        AgentProfile Clone(AgentProfile profile) => CerebralJson.Read<AgentProfile>(CerebralJson.Element(profile));

        try
        {
            using var canonicalVector = JsonDocument.Parse("{\"b\":2,\"a\":[2,1]}");
            var canonicalBytes = CanonicalComparisonJson.Encode(canonicalVector.RootElement, 1024, 8, 16,
                "structure", "size", "duplicate");
            Check(System.Text.Encoding.UTF8.GetString(canonicalBytes) == "{\"a\":[2,1],\"b\":2}",
                "The extracted canonical writer preserves the hardcoded ordinal-key and ordered-array byte vector.");
            var input = new AgentProfile { Id = "profile-a", Name = "Helper", ModelId = "fixture-model" };
            var created = await Save(input);
            var current = store.Get<AgentProfile>("agent", input.Id)!;
            Check(created.Success && current.Revision == 1 && Updates() == 1,
                "A new profile must still be written at revision one and publish an update.");

            var identical = await Save(Clone(current));
            var returned = CerebralJson.Read<AgentProfile>(identical.Data);
            Check(identical.Success && returned.Revision == 1 &&
                JsonElement.DeepEquals(CerebralJson.Element(returned), CerebralJson.Element(current)) &&
                store.Get<AgentProfile>("agent", input.Id)!.Revision == 1 && Updates() == 0,
                "An identical full-profile save must return the current record without a revision or event.");

            var changed = Clone(current); changed.Name = "Edited helper";
            var edited = await Save(changed);
            current = store.Get<AgentProfile>("agent", input.Id)!;
            Check(edited.Success && current.Revision == 2 && current.Name == "Edited helper" && Updates() == 1,
                "A real field edit must advance the revision and publish an update.");

            var stale = Clone(current); stale.Revision = 1;
            var refused = await Save(stale);
            Check(!refused.Success && store.Get<AgentProfile>("agent", input.Id)!.Revision == 2 && Updates() == 0,
                "An identical but stale expected revision must still refuse.");

            var granted = Clone(current); granted.Capabilities.Add("filesystem.read");
            var grantSave = await Save(granted);
            current = store.Get<AgentProfile>("agent", input.Id)!;
            Check(grantSave.Success && current.Revision == 3 &&
                current.Capabilities.Contains("filesystem.read", StringComparer.Ordinal) && Updates() == 1,
                "A changed grant must advance the revision and publish an update.");

            var second = Clone(current); second.Id = "profile-b"; second.Role = "lead"; second.Revision = 0;
            var newProfile = await Save(second);
            var lead = store.Get<AgentProfile>("agent", second.Id)!;
            Check(newProfile.Success && lead.Revision == 1 && lead.FollowsDefaultModel && Updates() == 1,
                "A new lead must remain a create and retain its normal default-model normalization.");
            var repeatedLead = await Save(Clone(lead));
            Check(repeatedLead.Success && store.Get<AgentProfile>("agent", second.Id)!.Revision == 1 && Updates() == 0,
                "A normalized, identical lead save must not stale an exact profile reference.");

            var helperRevisionAfterLead = store.Get<AgentProfile>("agent", input.Id)!.Revision;
            Check(helperRevisionAfterLead == current.Revision,
                $"Creating and repeating a separate lead must not edit this helper profile (stored={helperRevisionAfterLead}, captured={current.Revision}).");

            var left = Clone(current); left.Name = "First concurrent edit";
            var right = Clone(current); right.Name = "Second concurrent edit";
            var race = await Task.WhenAll(Save(left), Save(right));
            var raceRevision = store.Get<AgentProfile>("agent", input.Id)!.Revision;
            var raceUpdates = Updates();
            Check(race.Count(result => result.Success) == 1 && raceRevision == 4 && raceUpdates == 1,
                $"Two meaningful writes from one revision must still have one winner and one stale refusal " +
                $"(successes={race.Count(result => result.Success)}, revision={raceRevision}, updates={raceUpdates}, " +
                $"errors={string.Join(" | ", race.Select(result => result.Error))}).");

            current = store.Get<AgentProfile>("agent", input.Id)!;
            var inspected = await InspectCapabilities(input.Id);
            var hash = inspected.Data.GetProperty("fullProfileSha256").GetString()!;
            Check(inspected.Success && inspected.Data.GetProperty("revision").GetInt32() == current.Revision &&
                inspected.Data.GetProperty("changed").GetBoolean() == false && hash.Length == 64 && Updates() == 0,
                "Owner inspection must return one saved revision and full-profile comparison without a write.");
            var beforeCapability = Clone(current);
            var capabilityAdded = await PatchCapabilities(current.Id, current.Revision, hash, ["cortex.write"], []);
            current = store.Get<AgentProfile>("agent", input.Id)!;
            var expectedCapability = Clone(beforeCapability);
            expectedCapability.Capabilities.Add("cortex.write");
            expectedCapability.Revision++;
            Check(capabilityAdded.Success && current.Revision == expectedCapability.Revision &&
                JsonElement.DeepEquals(CerebralJson.Element(current), CerebralJson.Element(expectedCapability)) && Updates() == 1,
                "An exact owner capability patch must preserve every other saved profile field and publish once.");

            inspected = await InspectCapabilities(input.Id);
            hash = inspected.Data.GetProperty("fullProfileSha256").GetString()!;
            var repeatedCapability = await PatchCapabilities(current.Id, current.Revision, hash, ["cortex.write"], []);
            Check(repeatedCapability.Success && store.Get<AgentProfile>("agent", input.Id)!.Revision == current.Revision &&
                !repeatedCapability.Data.GetProperty("changed").GetBoolean() && Updates() == 0,
                "An exact already-present capability is a no-op without a new revision or event.");

            var wrongHash = (hash[0] == '0' ? "1" : "0") + hash[1..];
            var hashRefused = await PatchCapabilities(current.Id, current.Revision, wrongHash, [], ["cortex.write"]);
            var revisionRefused = await PatchCapabilities(current.Id, current.Revision - 1, hash, [], ["cortex.write"]);
            var duplicateRefused = await PatchCapabilities(current.Id, current.Revision, hash,
                ["cortex.write", "cortex.write"], []);
            var unknownRefused = await PatchCapabilities(current.Id, current.Revision, hash, ["filesystem.write"], []);
            var overlapRefused = await PatchCapabilities(current.Id, current.Revision, hash,
                ["cortex.write"], ["cortex.write"]);
            Check(new[] { hashRefused, revisionRefused, duplicateRefused, unknownRefused, overlapRefused }
                    .All(result => !result.Success) &&
                JsonElement.DeepEquals(CerebralJson.Element(current), CerebralJson.Element(store.Get<AgentProfile>("agent", input.Id)!)) &&
                Updates() == 0,
                "Stale or malformed capability requests must refuse before any profile commit or event.");

            var sameRevisionDifferentProfile = Clone(current);
            sameRevisionDifferentProfile.Instructions = "An unrelated concurrent owner edit";
            store.Put("agent", current.Id, sameRevisionDifferentProfile);
            var changedBodyRefused = await PatchCapabilities(current.Id, current.Revision, hash,
                [], ["cortex.write"]);
            Check(!changedBodyRefused.Success &&
                JsonElement.DeepEquals(CerebralJson.Element(sameRevisionDifferentProfile),
                    CerebralJson.Element(store.Get<AgentProfile>("agent", input.Id)!)) && Updates() == 0,
                "A changed full profile must refuse even when its saved revision was not advanced.");
            store.Put("agent", current.Id, current);

            var helperActorRefused = await PatchCapabilities(current.Id, current.Revision, hash,
                [], ["cortex.write"], current.Id);
            var administrator = Clone(current);
            administrator.Id = "fixture-admin"; administrator.Capabilities = ["administration"];
            store.Put("agent", administrator.Id, administrator);
            var adminActorRefused = await PatchCapabilities(current.Id, current.Revision, hash,
                [], ["cortex.write"], administrator.Id);
            var ownerInspectRefused = await InspectCapabilities(input.Id, administrator.Id);
            Check(!helperActorRefused.Success && !adminActorRefused.Success && !ownerInspectRefused.Success &&
                store.Get<AgentProfile>("agent", input.Id)!.Revision == current.Revision && Updates() == 0,
                "Even administration profiles cannot use the owner-only capability heads.");

            var capabilityRemoved = await PatchCapabilities(current.Id, current.Revision, hash, [], ["cortex.write"]);
            current = store.Get<AgentProfile>("agent", input.Id)!;
            Check(capabilityRemoved.Success && current.Revision == expectedCapability.Revision + 1 &&
                !current.Capabilities.Contains("cortex.write", StringComparer.Ordinal) && Updates() == 1,
                "The exact owner removal must change only the reviewed capability and revision.");

            hash = (await InspectCapabilities(input.Id)).Data.GetProperty("fullProfileSha256").GetString()!;
            var competingCapability = await Task.WhenAll(
                PatchCapabilities(current.Id, current.Revision, hash, ["cortex.write"], []),
                PatchCapabilities(current.Id, current.Revision, hash, ["cortex.write"], []));
            current = store.Get<AgentProfile>("agent", input.Id)!;
            Check(competingCapability.Count(result => result.Success) == 1 &&
                current.Capabilities.Count(capability => capability == "cortex.write") == 1 &&
                current.Revision == expectedCapability.Revision + 2 && Updates() == 1,
                "Concurrent patches from one revision and full hash must have exactly one winner.");

            // A legacy lead record can be valid but need normal lead normalization on save.
            // The narrow patch must refuse that extra change before Put rather than repair it.
            var leadBefore = Clone(lead); leadBefore.FollowsDefaultModel = false;
            store.Put("agent", leadBefore.Id, leadBefore);
            var leadHash = (await InspectCapabilities(leadBefore.Id)).Data.GetProperty("fullProfileSha256").GetString()!;
            var roleNormalizationRefused = await PatchCapabilities(leadBefore.Id, leadBefore.Revision, leadHash,
                ["cortex.write"], []);
            Check(!roleNormalizationRefused.Success &&
                JsonElement.DeepEquals(CerebralJson.Element(leadBefore),
                    CerebralJson.Element(store.Get<AgentProfile>("agent", leadBefore.Id)!)) && Updates() == 0,
                "Lead default-model normalization must refuse a capability-only commit without changing the saved lead.");

            // A normal settings read would migrate the saved default and follower profiles here.
            // Capability-only admission must refuse before any such transitive write.
            var settingsBeforeMigration = configuration.Get();
            var pendingMigration = CerebralJson.Read<HostSettings>(CerebralJson.Element(settingsBeforeMigration));
            pendingMigration.DefaultModelId = "";
            store.Put("settings", "host", pendingMigration);
            var profileBeforeMigration = Clone(current);
            hash = (await InspectCapabilities(input.Id)).Data.GetProperty("fullProfileSha256").GetString()!;
            var migrationRefused = await PatchCapabilities(current.Id, current.Revision, hash,
                [], ["cortex.write"]);
            Check(!migrationRefused.Success &&
                JsonElement.DeepEquals(CerebralJson.Element(pendingMigration),
                    CerebralJson.Element(store.Get<HostSettings>("settings", "host")!)) &&
                JsonElement.DeepEquals(CerebralJson.Element(profileBeforeMigration),
                    CerebralJson.Element(store.Get<AgentProfile>("agent", input.Id)!)) &&
                JsonElement.DeepEquals(CerebralJson.Element(leadBefore),
                    CerebralJson.Element(store.Get<AgentProfile>("agent", leadBefore.Id)!)) && Updates() == 0,
                "A pending settings migration must refuse without changing settings or any saved profile.");
            store.Put("settings", "host", settingsBeforeMigration);

            var remoteBinding = Clone(current);
            remoteBinding.ModelWorkerId = "peer-a";
            store.Put("agent", current.Id, remoteBinding);
            var remoteHash = (await InspectCapabilities(current.Id)).Data.GetProperty("fullProfileSha256").GetString()!;
            var remoteRefused = await PatchCapabilities(current.Id, current.Revision, remoteHash,
                [], ["cortex.write"]);
            Check(!remoteRefused.Success &&
                JsonElement.DeepEquals(CerebralJson.Element(remoteBinding),
                    CerebralJson.Element(store.Get<AgentProfile>("agent", current.Id)!)) && Updates() == 0,
                "A remote model binding must refuse before its owner connection can read or migrate settings.");
            store.Put("agent", current.Id, current);

            var modelBefore = store.Get<ModelRecord>("model", "fixture-model")!;
            modelBefore.ContextTokens = 16_384;
            store.Put("model", modelBefore.Id, modelBefore);
            var profileBeforeBudgetDrift = Clone(current);
            hash = (await InspectCapabilities(input.Id)).Data.GetProperty("fullProfileSha256").GetString()!;
            var budgetNormalizationRefused = await PatchCapabilities(current.Id, current.Revision, hash,
                [], ["cortex.write"]);
            Check(!budgetNormalizationRefused.Success &&
                JsonElement.DeepEquals(CerebralJson.Element(profileBeforeBudgetDrift),
                    CerebralJson.Element(store.Get<AgentProfile>("agent", input.Id)!)) && Updates() == 0,
                "A current-model budget change must refuse before committing any capability or token field.");
            var rawProfile = store.Get<JsonElement>("agent", current.Id);
            var originalComparison = await InspectCapabilities(current.Id);
            var unknownProfile = System.Text.Json.Nodes.JsonNode.Parse(rawProfile.GetRawText())!.AsObject();
            unknownProfile["futureCapabilityGrant"] = true;
            using (var injected = JsonDocument.Parse(unknownProfile.ToJsonString()))
                store.Put("agent", current.Id, injected.RootElement.Clone());
            var retainedProfile = store.Get<JsonElement>("agent", current.Id).GetRawText();
            Check(!(await InspectCapabilities(current.Id)).Success &&
                !(await PatchCapabilities(current.Id, current.Revision,
                    originalComparison.Data.GetProperty("fullProfileSha256").GetString()!, ["cortex.write"], [])).Success &&
                store.Get<JsonElement>("agent", current.Id).GetRawText() == retainedProfile && Updates() == 0,
                "Unknown saved profile fields refuse capability comparison without losing raw data.");
            store.Put("agent", current.Id, rawProfile);
            var aliasProfile = System.Text.Json.Nodes.JsonNode.Parse(rawProfile.GetRawText())!.AsObject();
            aliasProfile["Capabilities"] = new System.Text.Json.Nodes.JsonArray(
                System.Text.Json.Nodes.JsonValue.Create("cortex.write"));
            using (var injected = JsonDocument.Parse(aliasProfile.ToJsonString()))
                store.Put("agent", current.Id, injected.RootElement.Clone());
            retainedProfile = store.Get<JsonElement>("agent", current.Id).GetRawText();
            Check(!(await InspectCapabilities(current.Id)).Success &&
                store.Get<JsonElement>("agent", current.Id).GetRawText() == retainedProfile && Updates() == 0,
                "Case-alias saved profile fields refuse without a capability edit.");
            store.Put("agent", current.Id, rawProfile);
            checks += await ProjectKnowledgeTests.RunWriteNamespaceGuardAsync(privateParent);
            return checks;
        }
        finally { events.Unsubscribe(subscription); }
    }

    private sealed class NoExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("Profile-save checks never run model work.");
    }
}
