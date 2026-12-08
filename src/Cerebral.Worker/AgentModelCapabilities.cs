using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Worker;

public sealed partial class CommandDispatcher
{
    private const string CortexWriteCapability = "cortex.write";
    private const int MaximumCapabilityProfileBytes = 6 * 1024 * 1024;
    private sealed record AgentCapabilityPatchGuard(int ExpectedRevision, string ExpectedFullProfileSha256,
        IReadOnlyList<string> ExpectedCapabilities);

    private static readonly WorkerWorkflows.OperationDescriptor AgentCapabilityInspectOperation = new(
        "agents.capabilities.inspect", 1, "Read an exact saved agent capability comparison without its instructions or plugin settings.",
        AgentCapabilitySchema("""
            {"type":"object","properties":{"id":{"type":"string","pattern":"^[A-Za-z0-9._-]{1,100}$"}},
             "required":["id"],"additionalProperties":false}
            """), OwnerOnly: true);
    private static readonly WorkerWorkflows.OperationDescriptor AgentCapabilityPatchOperation = new(
        "agents.capabilities.patch", 1, "Change only the reviewed cortex.write capability at an exact saved profile revision and full-profile hash.",
        AgentCapabilitySchema("""
            {"type":"object","properties":{
              "schemaVersion":{"const":1},"id":{"type":"string","pattern":"^[A-Za-z0-9._-]{1,100}$"},
              "expectedRevision":{"type":"integer","minimum":1},
              "expectedFullProfileSha256":{"type":"string","pattern":"^[0-9a-f]{64}$"},
              "add":{"type":"array","maxItems":1,"uniqueItems":true,"items":{"const":"cortex.write"}},
              "remove":{"type":"array","maxItems":1,"uniqueItems":true,"items":{"const":"cortex.write"}}},
             "required":["schemaVersion","id","expectedRevision","expectedFullProfileSha256","add","remove"],
             "additionalProperties":false}
            """), OwnerOnly: true);

    private static JsonElement AgentCapabilitySchema(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private object InspectAgentCapabilities(JsonElement args)
    {
        RequireAgentCapabilityFields(args, "id");
        var id = AgentCapabilityId(args);
        return store.Locked(() =>
        {
            var profile = store.Get<AgentProfile>("agent", id) ?? throw new ArgumentException("The agent does not exist.");
            CanonicalComparisonJson.RequireLosslessRow(store, "agent", id, profile,
                MaximumCapabilityProfileBytes, 32, 65_536);
            return AgentCapabilityProjection(profile, false);
        });
    }

    private async Task<object> PatchAgentCapabilitiesAsync(JsonElement args, CancellationToken token)
    {
        RequireAgentCapabilityFields(args, "schemaVersion", "id", "expectedRevision",
            "expectedFullProfileSha256", "add", "remove");
        if (!args.GetProperty("schemaVersion").TryGetInt32(out var schema) || schema != 1 ||
            !args.GetProperty("expectedRevision").TryGetInt32(out var revision) || revision < 1)
            throw new ArgumentException("An exact version-one capability request and positive agent revision are required.");
        var id = AgentCapabilityId(args);
        var hashValue = args.GetProperty("expectedFullProfileSha256");
        var expectedHash = hashValue.ValueKind == JsonValueKind.String ? hashValue.GetString() : null;
        if (expectedHash is null || expectedHash.Length != 64 ||
            expectedHash.Any(c => !char.IsAsciiDigit(c) && c is < 'a' or > 'f'))
            throw new ArgumentException("An exact lowercase full-profile SHA-256 comparison is required.");
        var add = AgentCapabilityDelta(args.GetProperty("add"));
        var remove = AgentCapabilityDelta(args.GetProperty("remove"));
        if (add.Length != 0 && remove.Length != 0)
            throw new ArgumentException("One capability cannot be added and removed in the same request.");

        var current = store.Locked(() =>
        {
            var profile = store.Get<AgentProfile>("agent", id) ?? throw new ArgumentException("The agent does not exist.");
            CanonicalComparisonJson.RequireLosslessRow(store, "agent", id, profile,
                MaximumCapabilityProfileBytes, 32, 65_536);
            return profile;
        });
        if (current.WorkerId != "local" || current.ModelWorkerId != "local")
            throw new InvalidOperationException("Capability-only edits require an existing local agent and model binding.");
        if (current.Revision != revision || AgentProfileHash(current) != expectedHash)
            throw new InvalidOperationException("The full saved agent profile changed. Refresh the capability comparison before saving.");
        var proposed = CerebralJson.Read<AgentProfile>(CerebralJson.Element(current));
        var capabilities = current.Capabilities.ToList();
        if (add.Length != 0 && !capabilities.Contains(CortexWriteCapability, StringComparer.Ordinal))
            capabilities.Add(CortexWriteCapability);
        if (remove.Length != 0) capabilities.Remove(CortexWriteCapability);
        proposed.Capabilities = capabilities;
        var guard = new AgentCapabilityPatchGuard(revision, expectedHash, capabilities.ToArray());
        var saved = await SaveAgentAsync(proposed, token, guard).ConfigureAwait(false);
        return AgentCapabilityProjection(saved, saved.Revision != revision);
    }

    private static void RequireAgentCapabilityFields(JsonElement args, params string[] expected)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("Capability arguments must be an object.");
        var actual = args.EnumerateObject().Select(field => field.Name).ToArray();
        if (actual.Length != expected.Length || actual.Distinct(StringComparer.Ordinal).Count() != actual.Length ||
            actual.Any(field => !expected.Contains(field, StringComparer.Ordinal)))
            throw new ArgumentException("Capability arguments have missing, duplicate or unsupported fields.");
    }

    private static string AgentCapabilityId(JsonElement args)
    {
        var value = args.GetProperty("id");
        if (value.ValueKind != JsonValueKind.String) throw new ArgumentException("An exact agent ID is required.");
        var id = value.GetString()!;
        Configuration.ValidateId(id);
        return id;
    }

    private static string[] AgentCapabilityDelta(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) throw new ArgumentException("Capability delta must be an array.");
        var entries = value.EnumerateArray().Take(2).ToArray();
        if (entries.Length > 1 || entries.Any(item => item.ValueKind != JsonValueKind.String ||
            item.GetString() != CortexWriteCapability))
            throw new ArgumentException("Version one permits only a single reviewed cortex.write capability delta.");
        return entries.Select(item => item.GetString()!).ToArray();
    }

    private static object AgentCapabilityProjection(AgentProfile profile, bool changed)
    {
        var hash = AgentProfileHash(profile);
        return new { schema = "cerebral.agent-capabilities/1", profile.Id, profile.Revision,
            fullProfileSha256 = hash, capabilities = profile.Capabilities.ToArray(), changed };
    }

    private static void RequireCapabilityOnlyCommit(AgentProfile? current, AgentProfile proposed,
        AgentCapabilityPatchGuard guard)
    {
        if (current is null || current.Revision != guard.ExpectedRevision ||
            AgentProfileHash(current) != guard.ExpectedFullProfileSha256 ||
            !proposed.Capabilities.SequenceEqual(guard.ExpectedCapabilities, StringComparer.Ordinal))
            throw new InvalidOperationException("The exact capability comparison changed; no agent profile was saved.");
        var nonCapabilityProposal = CerebralJson.Read<AgentProfile>(CerebralJson.Element(proposed));
        nonCapabilityProposal.Revision = current.Revision;
        nonCapabilityProposal.Capabilities = current.Capabilities.ToList();
        if (!AgentProfileCanonicalBytes(current).SequenceEqual(AgentProfileCanonicalBytes(nonCapabilityProposal)))
            throw new InvalidOperationException("Normal profile admission would change another field; no capability was saved.");
    }

    private static string AgentProfileHash(AgentProfile profile) =>
        Convert.ToHexStringLower(SHA256.HashData(AgentProfileCanonicalBytes(profile)));

    private static byte[] AgentProfileCanonicalBytes(AgentProfile profile)
    {
        // This token is issued and checked by the same host. Objects are Ordinal-key sorted;
        // arrays retain order. Numbers keep JsonElement's saved lexical representation, with
        // no floating-point conversion. Duplicate fields, excessive depth and size refuse.
        Configuration.ValidateProfile(profile);
        if (profile.Capabilities.Count > 64 || profile.Capabilities.Distinct(StringComparer.Ordinal).Count() != profile.Capabilities.Count ||
            profile.AllowedRoots.Count > 128 || profile.AllowedTools.Count > 128 ||
            profile.RequiredModelCapabilities.Count > 128 ||
            new[] { profile.Name, profile.Purpose, profile.Instructions }.Any(value => Encoding.UTF8.GetByteCount(value) > 512 * 1024) ||
            profile.AllowedRoots.Concat(profile.AllowedTools).Concat(profile.Capabilities)
                .Concat(profile.RequiredModelCapabilities).Any(value => value is null || Encoding.UTF8.GetByteCount(value) > 4096))
            throw new InvalidDataException("The saved agent profile exceeds capability comparison bounds.");
        return CanonicalComparisonJson.Encode(CerebralJson.Element(profile), MaximumCapabilityProfileBytes, 32, 65_536,
            "The saved agent profile exceeds canonical comparison bounds.",
            "The saved agent profile is too large for capability comparison.",
            "The saved agent profile has duplicate fields.");
    }

    private async Task<AgentProfile> SaveTaskBudgetPolicyAsync(JsonElement args, CancellationToken token)
    {
        var fields = args.EnumerateObject().Select(x => x.Name).ToArray();
        if (fields.Length != 3 || fields.Distinct(StringComparer.Ordinal).Count() != 3 ||
            fields.Any(x => x is not ("id" or "expectedRevision" or "policy")))
            throw new ArgumentException("Task budget policy update requires exactly id, expectedRevision and policy.");
        var id = Text(args, "id");
        Configuration.ValidateId(id);
        if (!args.GetProperty("expectedRevision").TryGetInt32(out var revision) || revision < 0)
            throw new ArgumentException("A nonnegative agent revision is required.");
        var policyValue = args.GetProperty("policy");
        if (policyValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
            throw new ArgumentException("Policy must be a closed object or null to clear it.");
        if (policyValue.ValueKind == JsonValueKind.Object)
        {
            var names = policyValue.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Length < 2 || names.Length > 4 ||
                names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
                names.Any(x => x is not ("schemaVersion" or "maxContextTokens" or
                    "maxResponseTokens" or "allowAutonomousSelection")) ||
                !policyValue.TryGetProperty("schemaVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema != 1 ||
                !policyValue.TryGetProperty("allowAutonomousSelection", out var selection) ||
                selection.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException("Task budget policy has an unsupported or ambiguous shape.");
            foreach (var name in new[] { "maxContextTokens", "maxResponseTokens" })
                if (policyValue.TryGetProperty(name, out var ceiling) &&
                    ceiling.ValueKind is not JsonValueKind.Null &&
                    (ceiling.ValueKind != JsonValueKind.Number || !ceiling.TryGetInt32(out _)))
                    throw new ArgumentException("Task budget ceilings must be integer tokens or null.");
        }
        var policy = policyValue.ValueKind == JsonValueKind.Null ? null :
            CerebralJson.Read<AgentTaskBudgetPolicy>(policyValue);
        await modelFiles.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var before = store.Get<AgentProfile>("agent", id) ?? throw new ArgumentException("The agent does not exist.");
            if (before.Revision != revision)
                throw new InvalidOperationException("The agent changed while this policy was open. Refresh before saving.");
            ModelRecord model;
            Action? revalidate = null;
            if (before.ModelWorkerId == "local")
                model = store.Get<ModelRecord>("model", before.ModelId) ?? throw new ArgumentException("The selected model is unavailable.");
            else
            {
                using var owner = await remoteModels.ConnectAsync(before.ModelWorkerId, token).ConfigureAwait(false);
                model = await owner.InspectAsync(before.ModelId, token).ConfigureAwait(false);
                await owner.RevalidateAsync(token).ConfigureAwait(false);
                revalidate = owner.EnsureCurrent;
                return Publish(CommitPolicy());
            }
            return Publish(CommitPolicy());

            AgentProfile Publish((AgentProfile Profile, bool Changed) result)
            {
                if (result.Changed) events.Publish("agents.updated", null, new { profileId = id });
                return result.Profile;
            }

            (AgentProfile Profile, bool Changed) CommitPolicy() => store.Locked(() =>
            {
                revalidate?.Invoke();
                var current = store.Get<AgentProfile>("agent", id) ?? throw new InvalidOperationException("The agent was removed.");
                if (current.Revision != revision || current.ModelId != before.ModelId ||
                    current.ModelWorkerId != before.ModelWorkerId)
                    throw new InvalidOperationException("The agent changed while this policy was open. Refresh before saving.");
                var proposed = CerebralJson.Read<AgentProfile>(CerebralJson.Element(current));
                proposed.TaskBudgetPolicy = policy;
                Configuration.ValidateProfile(proposed);
                if (policy is { } grant)
                {
                    var native = model.NativeContextTokens ?? model.ContextTokens;
                    var registered = model.MaximumContextTokens > 0 ? model.MaximumContextTokens : native;
                    var maximum = Math.Min(1_048_576, Math.Min(native, registered));
                    if (grant.MaxContextTokens is { } context && context > maximum)
                        throw new ArgumentException("The owner context ceiling exceeds the registered model limit.");
                    if (grant.MaxResponseTokens is { } output && output >= (grant.MaxContextTokens ?? maximum))
                        throw new ArgumentException("The owner output ceiling leaves no input room under this model.");
                }
                if (policy == current.TaskBudgetPolicy) return (current, false);
                proposed.Revision = checked(current.Revision + 1);
                store.Put("agent", id, proposed);
                return (proposed, true);
            });
        }
        finally { modelFiles.Release(); }
    }

    private async Task<AgentProfile> SaveAgentAsync(AgentProfile profile, CancellationToken token,
        AgentCapabilityPatchGuard? capabilityPatch = null)
    {
        Configuration.ValidateProfile(profile);
        await modelFiles.WaitAsync(token);
        try
        {
            var current = store.Get<AgentProfile>("agent", profile.Id);
            if (profile.Revision != (current?.Revision ?? 0))
                throw new InvalidOperationException("The agent changed while this copy was open. Refresh before saving; current settings were preserved.");
            var needsImage = ModelCapabilityPolicy.Requirements(profile).Contains(ModelCapabilityIds.ImageInput);
            var unchangedImageBinding = current is not null && current.ModelId == profile.ModelId &&
                current.WorkerId == profile.WorkerId && current.ModelWorkerId == profile.ModelWorkerId &&
                ModelCapabilityPolicy.Requirements(current).Contains(ModelCapabilityIds.ImageInput);
            // An existing/restored role remains editable while its runtime is idle. New image
            // assignments prove the actual instance before the short revision-bound commit.
            var verify = needsImage && !unchangedImageBinding;
            // The capability-only operation cannot enter the remote owner connection path:
            // its ordinary settings read may migrate other saved profiles before this guard.
            if (capabilityPatch is not null && (current is null ||
                current.WorkerId != "local" || current.ModelWorkerId != "local" ||
                profile.WorkerId != "local" || profile.ModelWorkerId != "local" ||
                current.ModelId != profile.ModelId || verify))
                throw new InvalidOperationException("Capability-only edits require the unchanged local model binding.");
            if (profile.ModelWorkerId != "local")
            {
                using var owner = await remoteModels.ConnectAsync(profile.ModelWorkerId, token);
                var model = await owner.InspectAsync(profile.ModelId, token);
                if (verify)
                {
                    var proof = await owner.VerifyImageAsync(profile.ModelId, token);
                    if (proof.ModelId != profile.ModelId) throw new InvalidOperationException("Remote image readiness returned a different model identity.");
                    model = await owner.InspectAsync(profile.ModelId, token);
                }
                RemoteManagedWorkerSession.EnsureCapabilities(profile, model, configurationOnly: !verify);
                await owner.RevalidateAsync(token);
                token.ThrowIfCancellationRequested();
                return CommitAgent(profile, verify, model, owner.EnsureCurrent, noOpWhenUnchanged: true,
                    capabilityPatch: capabilityPatch);
            }
            using var readiness = verify ? await runtime.AcquireRequiredCapabilitiesAsync(profile, token) : null;
            token.ThrowIfCancellationRequested();
            return CommitAgent(profile, verify, noOpWhenUnchanged: true, capabilityPatch: capabilityPatch);
        }
        finally { modelFiles.Release(); }
    }

    private async Task<ModelImageVerification> VerifyModelImageAsync(JsonElement args, CancellationToken token)
    {
        if (args.EnumerateObject().Any(x => x.Name != "id") || args.EnumerateObject().Count() != 1)
            throw new ArgumentException("Image verification accepts only a model id.");
        var id = Text(args, "id"); Configuration.ValidateId(id);
        await modelFiles.WaitAsync(token);
        try { return await runtime.VerifyImageInputAsync(id, token); }
        finally { modelFiles.Release(); }
    }
}
