using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Worker;

namespace Cerebral.Worker.Tests;

/// <summary>Actual component/storage controls with synthetic attribution DATA only.
/// No native caller, provider, model, workflow dispatch or installed-state proof.</summary>
internal static class CanonicalFeatureRecoveryChecks
{
    internal static async Task<int> RunAsync(string scratchParent)
    {
        if (!Path.IsPathFullyQualified(scratchParent) || !Directory.Exists(scratchParent))
            throw new ArgumentException("An existing absolute owned scratch parent is required.");
        var parent = Path.GetFullPath(scratchParent);
        ScopedFilePolicy.RejectLinks(parent);
        var root = Path.Combine(parent, "canonical-feature-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root); // Retained on success and failure for the coordinating owner.
        var data = Path.Combine(root, "state");
        var state = new StateStore(data);
        var configuration = new Configuration(state);
        var events = new EventHub();
        // Keep ordinary host metadata in this private database. Do not run first-use discovery.
        state.Put("settings", "host", new HostSettings
        {
            InstallationId = "canonical-recovery-fixture",
            ModelDirectory = Path.Combine(root, "models"), ProjectsDirectory = Path.Combine(root, "projects"),
            SharedDirectory = Path.Combine(root, "shared"), ToolsDirectory = Path.Combine(root, "tools")
        });
        // Only normal store/query composition is needed; no workflow is submitted and no
        // local-generation consumer or provider handler is registered for this component test.
        await using var host = new WorkerWorkflows(state, configuration, events, [], []);
        var paths = new ConversationPathGrants(state, host, events);
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Canonical recovery storage: " + message);
            checks++;
        }
        void Conflict(Action action, Func<bool> unchanged, string message)
        {
            try { action(); }
            catch (WorkflowConflictException)
            {
                Check(unchanged(), message);
                return;
            }
            throw new InvalidOperationException("Canonical recovery storage accepted a conflicting action: " + message);
        }
        const string conversation = "captured-only-chat";
        var ownerScope = new string('1', 64);
        var originScope = new string('2', 64);
        var consumer = new ConversationPathGrants.CaptureConsumer("fixture.consumer", "1.0.0",
            new string('3', 32), new string('4', 64), "original-view", 1);
        var schema = CerebralJson.Element(new { type = "object" });
        var digest = PluginFeatureContractV1.ComputeSchemaSha256(schema);
        var requirement = new PluginFeatureRequirementV1("fixture-operation", "service", "fixture.provider",
            "1.0.0", null, null, false, new("observe", "fixture.observe", 1, digest, digest));
        var declaration = new LocalWorkerFeatureDeclarationV1("snapshot", "composer.actions", "observe",
            1, "Fixture original", "Controlled retained input", 1, new string('5', 64));
        LocalWorkerFeatureCaptureRequestV1 Request(string key, string text, long? expected = null)
        {
            var proposal = PluginFeatureContractV1.CreateProposal(key,
                new(consumer.ChatGeneration, conversation), requirement, CerebralJson.Element(new { text }));
            return new(1, proposal.IntentKey, proposal.ProposalSha256, expected,
                LocalWorkerFeatureRecoveryProtocol.EncodeCanonicalBase64Url(
                    PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal))), declaration);
        }
        ConversationPathGrants.Stored Row() =>
            state.Locked(() => ConversationPathGrants.ReadRecoveryRow(state, conversation, ownerScope)) ??
                throw new InvalidOperationException("The private captured row disappeared.");
        string RowHash() => ConversationPathGrants.RecoveryRow(Row()).RowFingerprint!;
        bool Fence(ConversationPathGrants.CapturedProof proof) => state.Locked(() =>
        {
            ConversationPathGrants.RecheckCapturedProof(state, proof);
            return true;
        });

        var originalRequest = Request("original-action", "original input");
        var first = ConversationPathGrants.AppendCaptured(state, ownerScope, originScope, consumer, originalRequest);
        Check(first.Row is { AuthorityState: "captured-only", RowRevision: 1, PathAuthorityRevision: 0,
                PathAuthorityFingerprint: null, PreparationRevision: null, PreparationCaptureEntry: null } &&
            Row().InitialPreparation is null && first.Entry.Value.CanonicalBase64Url == originalRequest.CanonicalBase64Url,
            "durable capture is DATA without Initial, first-request or path authority");

        // A second actual StateStore instance reads the committed SQLite record, not a test cache.
        var reopened = new StateStore(data);
        var reopenedRow = reopened.Locked(() => ConversationPathGrants.ReadRecoveryRow(reopened, conversation, ownerScope));
        var recovered = ConversationPathGrants.RequireCaptured(reopenedRow, first.Entry.Reference);
        Check(recovered.Sha256 == first.Entry.Sha256 &&
            JsonElement.DeepEquals(recovered.Saved, first.Entry.Saved) &&
            LocalWorkerFeatureRecoveryProtocol.DecodeCanonicalBase64Url(recovered.Value.CanonicalBase64Url)
                .SequenceEqual(LocalWorkerFeatureRecoveryProtocol.DecodeCanonicalBase64Url(originalRequest.CanonicalBase64Url)),
            "a reopened private database retains the exact original entry, canonical bytes and digest");
        var noPathAuthority = false;
        try { _ = paths.Get(conversation); }
        catch (KeyNotFoundException) { noPathAuthority = true; }
        Check(noPathAuthority, "capture-only data cannot be projected as ordinary path authority");

        // Grow the row before any preparation, without assigning a first request.
        _ = ConversationPathGrants.AppendCaptured(state, ownerScope, originScope, consumer,
            Request("second-action", "separate original"));
        var beforeConflict = RowHash();
        Conflict(() => ConversationPathGrants.AppendCaptured(state, ownerScope, originScope, consumer,
                Request("original-action", "different immutable input")),
            () => RowHash() == beforeConflict &&
                ConversationPathGrants.RequireCaptured(Row(), first.Entry.Reference).Sha256 == first.Entry.Sha256,
            "same consumer/key with a different canonical original refuses without overwriting history");
        Conflict(() => ConversationPathGrants.AppendCaptured(state, ownerScope, originScope, consumer,
                Request("stale-new-action", "new input", 0)),
            () => RowHash() == beforeConflict,
            "a new entry with stale explicit row CAS refuses without an append");

        state.Put("agent", "fixture-lead", new AgentProfile
        {
            Id = "fixture-lead", Role = "lead", WorkerId = "local", Revision = 1,
            AutomaticCompaction = false, AllowedRoots = [root]
        });
        var human = new ConversationPathGrants.Initial("human-first-request", "fixture-lead", 1, null, root);
        var prepared = paths.PrepareCaptured(conversation, Row().Revision, [], human, null);
        Check(prepared.Row.AuthorityState == "initial" && prepared.Row.PathAuthorityRevision == 1 &&
            prepared.Row.PreparationRevision == prepared.Row.RowRevision &&
            prepared.Row.PreparationCaptureEntry is null && prepared.Paths.Initial == human &&
            Row().Recovery?.Entries.Count == 2 &&
            ConversationPathGrants.RequireCaptured(Row(), first.Entry.Reference).Sha256 == first.Entry.Sha256,
            "the explicit human first-preparation transition preserves all captured originals and assigns Initial once");

        var originalProof = ConversationPathGrants.CaptureProof(state, conversation, ownerScope, first.Entry.Reference,
            prepared.Row.RowRevision);
        Check(Fence(originalProof), "an exact current row/entry/path proof passes the real StateStore transaction fence");
        var afterPreparation = ConversationPathGrants.AppendCaptured(state, ownerScope, originScope, consumer,
            Request("third-action", "history after preparation"));
        Check(afterPreparation.Row.RowRevision > prepared.Row.RowRevision &&
            afterPreparation.Row.PathAuthorityRevision == prepared.Row.PathAuthorityRevision &&
            afterPreparation.Row.PathAuthorityFingerprint == prepared.Row.PathAuthorityFingerprint &&
            afterPreparation.Row.PreparationRevision == prepared.Row.PreparationRevision &&
            ConversationPathGrants.RequireCaptured(Row(), first.Entry.Reference).Sha256 == first.Entry.Sha256,
            "unrelated history advances row CAS while retaining path identity, preparation and original entry");
        var grownHash = RowHash();
        Conflict(() => Fence(originalProof), () => RowHash() == grownHash,
            "a stale whole-row proof refuses even when the path authority is unchanged");
        Conflict(() => ConversationPathGrants.CaptureProof(state, conversation, ownerScope, first.Entry.Reference,
                prepared.Row.RowRevision), () => RowHash() == grownHash,
            "an explicit stale recommit row expectation refuses");
        Conflict(() => ConversationPathGrants.RequireCaptured(Row(),
                first.Entry.Reference with { EntrySha256 = new string('f', 64) }), () => RowHash() == grownHash,
            "an incorrect immutable entry digest refuses");
        var refreshed = ConversationPathGrants.CaptureProof(state, conversation, ownerScope, first.Entry.Reference);
        Check(refreshed.PathAuthorityFingerprint == originalProof.PathAuthorityFingerprint &&
            refreshed.Entry == originalProof.Entry && Fence(refreshed),
            "a fresh distinct admission proof can use the same original and path after unrelated append");

        // One capacity scenario, not a size matrix. Each new body is valid SDK input, and
        // the actual combined 256 KiB codec decides where to refuse without pruning.
        var full = false;
        string? fullHash = null;
        for (var index = 0; index < 8 && !full; index++)
        {
            var before = RowHash();
            try
            {
                _ = ConversationPathGrants.AppendCaptured(state, ownerScope, originScope, consumer,
                    Request("capacity-action-" + index, new string('x', 27000)));
            }
            catch (ConversationPathGrants.CapturedCapacityException)
            {
                full = true; fullHash = before;
            }
        }
        Check(full && RowHash() == fullHash &&
            ConversationPathGrants.RequireCaptured(Row(), first.Entry.Reference).Sha256 == first.Entry.Sha256,
            "actual combined-row capacity refuses a new original while retaining every prior entry");
        var rowAtCapacity = ConversationPathGrants.RecoveryRow(Row());
        var replay = ConversationPathGrants.AppendCaptured(state, ownerScope, originScope, consumer,
            originalRequest with { ExpectedRowRevision = 0 });
        Check(replay.Entry.Sha256 == first.Entry.Sha256 &&
            JsonElement.DeepEquals(replay.Entry.Saved, first.Entry.Saved) &&
            replay.Row == rowAtCapacity && RowHash() == fullHash,
            "exact replay wins before stale CAS and capacity without replacing original bytes or growing the row");

        var samePreparation = paths.PrepareCaptured(conversation, prepared.Row.RowRevision, [], human, null);
        Check(samePreparation.Row.PreparationRevision == prepared.Row.PreparationRevision &&
            samePreparation.Row.RowRevision == rowAtCapacity.RowRevision &&
            samePreparation.Row.PathAuthorityFingerprint == prepared.Row.PathAuthorityFingerprint &&
            samePreparation.Paths.Initial == human && RowHash() == fullHash,
            "same immutable human preparation readback retains its receipt revision after history growth and capacity");

        return checks;
    }
}
