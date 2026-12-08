using System.Globalization;
using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

// Implemented only by the observed native ingress, never by a consumer DTO or legacy
// fixture caller. The original load token remains private to that ingress.
internal interface IWorkerNativeFeatureCaptureCaller : IWorkerPlanningFeatureCaller
{
    string RecoveryOwnerScope { get; }
    ConversationPathGrants.CaptureConsumer CaptureConsumer { get; }
}
internal interface IWorkerFeatureRecoveryDataCaller
{
    string OwnerScope { get; }
    string ConversationId { get; }
    string ChatGeneration { get; }
    void RequireCurrent();
}
internal interface IWorkerFeatureRecoveryDispatcher
{
    Task<LocalWorkerFeatureReplyV1> CaptureAsync(IWorkerNativeFeatureCaptureCaller caller,
        LocalWorkerFeatureCaptureRequestV1 request, CancellationToken token);
    Task<LocalWorkerFeatureReplyV1> RecommitAsync(IWorkerNativeFeatureCaptureCaller caller,
        LocalWorkerFeatureRecommitRequestV1 request, CancellationToken token);
    Task<LocalWorkerFeatureReplyV1> ReadRecoveryAsync(IWorkerFeatureRecoveryDataCaller caller,
        string action, JsonElement payload, CancellationToken token);
}
public sealed partial class CommandDispatcher : IWorkerFeatureRecoveryDispatcher
{
    private WorkerPluginFeatureAdmission RecoveryFeatures()
    {
        if (localRun?.SourceRecovery is { RuntimeAdmissionOpen: false })
            throw new NotSupportedException("Native recovery is held during source recovery.");
        return workflows?.PluginFeatures ?? throw new NotSupportedException("Native recovery is unavailable.");
    }
    Task<LocalWorkerFeatureReplyV1> IWorkerFeatureRecoveryDispatcher.CaptureAsync(
        IWorkerNativeFeatureCaptureCaller caller, LocalWorkerFeatureCaptureRequestV1 request, CancellationToken token) =>
        RecoveryFeatures().CaptureAsync(caller, request, token);
    Task<LocalWorkerFeatureReplyV1> IWorkerFeatureRecoveryDispatcher.RecommitAsync(
        IWorkerNativeFeatureCaptureCaller caller, LocalWorkerFeatureRecommitRequestV1 request, CancellationToken token) =>
        RecoveryFeatures().RecommitAsync(caller, request, token);
    Task<LocalWorkerFeatureReplyV1> IWorkerFeatureRecoveryDispatcher.ReadRecoveryAsync(
        IWorkerFeatureRecoveryDataCaller caller, string action, JsonElement payload, CancellationToken token) =>
        RecoveryFeatures().ReadRecoveryAsync(caller, action, payload, token);
}

internal sealed partial class WorkerPluginFeatureAdmission
{
    private readonly AsyncLocal<SavedFeatureProof?> savedFeature = new();
    private readonly AsyncLocal<RecoveryReadScope?> recoveryRead = new();
    private sealed record SavedFeatureProof(IWorkerNativeFeatureCaptureCaller Caller,
        ConversationPathGrants.CapturedProof Saved, bool Recommit)
    {
        private int verified;
        internal bool Verified => Volatile.Read(ref verified) != 0;
        internal void Recheck(StateStore state)
        {
            ConversationPathGrants.RecheckCapturedProof(state, Saved);
            Volatile.Write(ref verified, 1);
        }
    }
    private sealed record RecoveryReadScope(IWorkerFeatureRecoveryDataCaller Caller,
        ConversationPathGrants.CapturedEntry Entry);
    private sealed record OriginalConsumerEvidence(string Version, string Generation,
        string Fingerprint, string ChatGeneration);
    private sealed record CurrentConsumerEvidence(string Version, string Generation,
        string Fingerprint, string ChatGeneration, string OwnerEpoch);
    private sealed record OwnerAdmissionEvidence(int SchemaVersion, string Kind,
        long RowRevision, string RowFingerprint, string EntrySha256, string ProposalSha256,
        int SemanticDeclarationVersion, string SemanticDeclarationSha256,
        OriginalConsumerEvidence OriginalConsumer, CurrentConsumerEvidence CurrentConsumer);

    private static LocalWorkerFeatureCapturedEntryV1 ProjectCaptured(ConversationPathGrants.CapturedEntry entry)
    {
        var value = entry.Value; var consumer = value.Consumer;
        return new(consumer.Id, value.ConversationId, value.IntentKey, value.ProposalSha256,
            entry.Sha256, value.Declaration,
            new(consumer.Id, consumer.Version, consumer.Generation, consumer.Fingerprint,
                consumer.ChatGeneration, consumer.OwnerEpoch));
    }
    private IDisposable EnterSavedFeature(SavedFeatureProof? proof)
    {
        var prior = savedFeature.Value; savedFeature.Value = proof;
        return new ActionLease(() => savedFeature.Value = prior);
    }
    private ConversationPathGrants.CapturedEntry? ReadCapturedFidelity(
        IWorkerPluginFeatureCaller caller, PluginFeatureProposalV1 proposal)
    {
        // This is stored DATA fidelity, not permission for a new execution. In particular,
        // saved semantic versions, package/load generations and path preparation are not
        // currentness requirements for recovering an already accepted original.
        var current = state.Locked(() => caller is IWorkerNativeFeatureCaptureCaller native
            ? ConversationPathGrants.ReadRecoveryRow(state, caller.Identity.ConversationId, native.RecoveryOwnerScope)
            : ConversationPathGrants.ReadStored(state, caller.Identity.ConversationId));
        var entry = ConversationPathGrants.FindCaptured(current, caller.Identity.PluginId, proposal.IntentKey);
        if (entry is null) return null;
        if (caller is not IWorkerNativeFeatureCaptureCaller)
            throw new UnauthorizedAccessException("A captured original requires its actual native owner attribution.");
        RequireCapturedFidelity(caller, proposal, entry);
        return entry;
    }
    private static void RequireCapturedFidelity(IWorkerPluginFeatureCaller caller,
        PluginFeatureProposalV1 proposal, ConversationPathGrants.CapturedEntry entry)
    {
        // Ordinary SDK proposals have no entry locator. The strict stored codec derives its
        // immutable entry digest, and this binds that entry to the exact original body.
        if (entry.Value.Consumer.Id != caller.Identity.PluginId ||
            entry.Value.ConversationId != caller.Identity.ConversationId ||
            entry.Value.OriginScope != caller.Identity.OriginScope ||
            entry.Value.IntentKey != proposal.IntentKey || entry.Value.ProposalSha256 != proposal.ProposalSha256 ||
            proposal.ExpectedChat.ConversationId != caller.Identity.ConversationId ||
            entry.Value.CanonicalBase64Url != LocalWorkerFeatureRecoveryProtocol.EncodeCanonicalBase64Url(
                PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal))))
            throw new UnauthorizedAccessException("The captured DATA entry differs from this exact original and owner.");
    }
    private SavedFeatureProof? ResolveCapturedCurrent(IWorkerPluginFeatureCaller caller,
        PluginFeatureProposalV1 proposal, ConversationPathGrants.CapturedEntry? expectedEntry)
    {
        if (savedFeature.Value is { } existing)
        {
            RequireSavedFeatureCaller(existing, caller, proposal);
            if (expectedEntry is null || expectedEntry.Reference != existing.Saved.Entry)
                throw new WorkflowConflictException("The exact captured original changed before new admission.");
            RequireCapturePreparation(existing, proposal);
            return existing;
        }
        var entry = ReadCapturedFidelity(caller, proposal);
        if (expectedEntry is not null && entry?.Reference != expectedEntry.Reference)
            throw new WorkflowConflictException("The captured original disappeared or changed before new admission.");
        if (entry is null) return null;
        if (caller is not IWorkerNativeFeatureCaptureCaller native ||
            !ConversationPathGrants.SameCaptureConsumer(entry.Value.Consumer, native.CaptureConsumer) ||
            entry.Value.OriginScope != caller.Identity.OriginScope ||
            entry.Value.CanonicalBase64Url != LocalWorkerFeatureRecoveryProtocol.EncodeCanonicalBase64Url(
                PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal))))
            throw new UnauthorizedAccessException("This retained original requires its exact current host capture or explicit recommit.");
        if (entry.Value.Declaration.SemanticDeclarationVersion != 1)
            throw new NotSupportedException("This saved declaration version is inspect-only.");
        var proof = ConversationPathGrants.CaptureProof(state, caller.Identity.ConversationId,
            native.RecoveryOwnerScope, entry.Reference);
        var resolved = new SavedFeatureProof(native, proof, false);
        RequireCapturePreparation(resolved, proposal);
        return resolved;
    }
    private void RequireCapturePreparation(SavedFeatureProof proof, PluginFeatureProposalV1 proposal)
    {
        if (host.Store.ReadOriginalConversationSubmission(ConversationWorkflowModule.DefinitionId,
                proof.Saved.ConversationId) is not null) return;
        var current = state.Locked(() => ConversationPathGrants.ReadRecoveryRow(state,
            proof.Saved.ConversationId, proof.Saved.OwnerScope));
        if (current?.InitialPreparation?.CaptureEntry != proof.Saved.Entry)
            throw new UnauthorizedAccessException("A first captured feature requires its exact owner-prepared entry reference.");
    }
    private static void RequireSavedFeatureCaller(SavedFeatureProof proof, IWorkerPluginFeatureCaller caller,
        PluginFeatureProposalV1 proposal)
    {
        if (!ReferenceEquals(proof.Caller, caller) || proof.Saved.OriginScope != caller.Identity.OriginScope ||
            proof.Saved.Original.Consumer.Id != caller.Identity.PluginId ||
            proof.Saved.ConversationId != caller.Identity.ConversationId ||
            proof.Saved.Original.CanonicalBase64Url != LocalWorkerFeatureRecoveryProtocol.EncodeCanonicalBase64Url(
                PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal))))
            throw new UnauthorizedAccessException("The saved original and actual current commitment differ.");
        caller.RequireProposal(proposal.IntentKey, proposal.ProposalSha256);
    }
    private bool IsSavedRecommit(IWorkerPluginFeatureCaller caller, PluginFeatureChatBindingV1 chat) =>
        savedFeature.Value is { Recommit: true } proof && ReferenceEquals(proof.Caller, caller) &&
        proof.Saved.ConversationId == chat.ConversationId &&
        proof.Saved.Original.Consumer.ChatGeneration == chat.Generation;
    private SavedFeatureProof? FreshChildProof(SavedFeatureProof? original)
    {
        if (original is null) return null;
        // The actual held parent ticket and Root-task-C linkage are checked by the caller.
        // Refresh only this child's private admission proof; accepted Root audit stays intact.
        var fresh = ConversationPathGrants.CaptureProof(state, original.Saved.ConversationId,
            original.Saved.OwnerScope, original.Saved.Entry);
        if (fresh.PathAuthorityRevision != original.Saved.PathAuthorityRevision ||
            fresh.PathAuthorityFingerprint != original.Saved.PathAuthorityFingerprint)
            throw new WorkflowConflictException("The original Main path authority changed before child admission.");
        return new(original.Caller, fresh, original.Recommit);
    }
    internal void RecheckSavedFeatureEntry()
    {
        var proof = initialServiceCommit.Value?.Capture.Recovery ??
            initialFeatureCommit.Value?.Capture.Recovery;
        if (proof is not null) proof.Recheck(state);
    }
    private static bool HasValidOwnerAdmission(FeatureProvenance value)
    {
        if (value.SchemaVersion == 1) return value.OwnerAdmission is null;
        var proof = value.OwnerAdmission;
        return value.SchemaVersion == 2 && proof is { SchemaVersion: 1, RowRevision: > 0 } &&
            proof.Kind is "captured-current" or "saved-original-recommit" &&
            IsSha256(proof.RowFingerprint) && IsSha256(proof.EntrySha256) &&
            IsSha256(proof.ProposalSha256) && proof.SemanticDeclarationVersion > 0 &&
            IsSha256(proof.SemanticDeclarationSha256) && proof.OriginalConsumer is not null &&
            proof.CurrentConsumer is not null && IsSha256(proof.OriginalConsumer.Fingerprint) &&
            IsSha256(proof.CurrentConsumer.Fingerprint) &&
            long.TryParse(proof.CurrentConsumer.OwnerEpoch, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) && epoch >= 0 && epoch < long.MaxValue;
    }
    private static FeatureProvenance WithSavedFeature(FeatureProvenance provenance, SavedFeatureProof? proof)
    {
        if (proof is null) return provenance;
        var saved = proof.Saved; var original = saved.Original.Consumer;
        var current = proof.Caller.CaptureConsumer;
        var result = provenance with { SchemaVersion = 2, OwnerAdmission = new(1,
            proof.Recommit ? "saved-original-recommit" : "captured-current",
            saved.RowRevision, saved.RowFingerprint, saved.Entry.EntrySha256, saved.Entry.ProposalSha256,
            saved.Original.Declaration.SemanticDeclarationVersion, saved.Original.Declaration.SemanticDeclarationSha256,
            new(original.Version, original.Generation, original.Fingerprint, original.ChatGeneration),
            new(current.Version, current.Generation, current.Fingerprint, current.ChatGeneration,
                proof.Caller.Identity.OwnerEpoch)) };
        if (JsonSerializer.SerializeToUtf8Bytes(result with
                { OutputSchema = JsonSerializer.SerializeToElement<object?>(null) }, ProvenanceJson).Length > 4096 ||
            JsonSerializer.SerializeToUtf8Bytes(result, ProvenanceJson).Length > WorkflowHostCommandContract.MaximumProvenanceBytes)
            throw new NotSupportedException("The original capture evidence exceeds bounded admission metadata.");
        return result;
    }
    internal Task<LocalWorkerFeatureReplyV1> CaptureAsync(IWorkerNativeFeatureCaptureCaller caller,
        LocalWorkerFeatureCaptureRequestV1 request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); LocalWorkerFeatureRecoveryProtocol.Validate(request);
        var proposal = LocalWorkerFeatureRecoveryProtocol.ReadCanonicalProposal(request.CanonicalBase64Url);
        using var scope = EnterCaller(caller, proposal.ExpectedChat);
        caller.RequireProposal(proposal.IntentKey, proposal.ProposalSha256);
        // The stable accepted index wins before current provider/capacity or path preparation.
        var original = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope,
            proposal.IntentKey, proposal.ProposalSha256);
        if (original is not null)
        {
            caller.AcknowledgeStoredIntent();
            return Task.FromResult(new LocalWorkerFeatureReplyV1("stored",
                Receipt: ProjectScopedFeatureReceipt(original, proposal.ProposalSha256)));
        }
        (ConversationPathGrants.CapturedEntry Entry, LocalWorkerFeatureRowV1 Row) captured;
        try { captured = ConversationPathGrants.AppendCaptured(state, caller.RecoveryOwnerScope, caller.Identity.OriginScope,
            caller.CaptureConsumer, request); }
        catch (ConversationPathGrants.CapturedCapacityException)
        {
            var row = state.Locked(() => ConversationPathGrants.RecoveryRow(
                ConversationPathGrants.ReadRecoveryRow(state, caller.Identity.ConversationId, caller.RecoveryOwnerScope)));
            return Task.FromResult(new LocalWorkerFeatureReplyV1("capture")
                { Capture = new(1, "capacity", false, row, null) });
        }
        var eligibility = CaptureEligibility(caller, proposal);
        return Task.FromResult(new LocalWorkerFeatureReplyV1("capture")
        { Capture = new(1, eligibility, eligibility == "eligible", captured.Row, ProjectCaptured(captured.Entry)) });
    }
    private string CaptureEligibility(IWorkerPluginFeatureCaller caller, PluginFeatureProposalV1 proposal)
    {
        caller.RequireCurrent();
        if (proposal.Requirement.ProviderRuntime == "host")
        {
            if (!CerebralTaskWorkflowOperationContract.IsTaskWorkflowOperation(proposal.Requirement) ||
                !HostTaskVersionCompatible(proposal.Requirement)) return "unsupported";
            try { _ = CaptureTaskOperationBinding(); }
            catch (NotSupportedException) { return "unavailable"; }
            return host.IsPlanningMainBusy(caller.Identity.ConversationId) ? "busy" : "eligible";
        }
        if (plugins is null || effects is null) return "unavailable";
        var provider = plugins.FindFeatureProvider(proposal.Requirement, out _);
        if (provider is null) return "unavailable";
        try { _ = CaptureInitialServiceBinding(proposal, provider); }
        catch (NotSupportedException) { return "unsupported"; }
        return host.IsInitialServiceMainBusy(caller.Identity.ConversationId) ? "busy" : "eligible";
    }
    internal async Task<LocalWorkerFeatureReplyV1> RecommitAsync(IWorkerNativeFeatureCaptureCaller caller,
        LocalWorkerFeatureRecommitRequestV1 request, CancellationToken token)
    {
        LocalWorkerFeatureRecoveryProtocol.Validate(request); token.ThrowIfCancellationRequested();
        caller.RequireCurrent();
        if (caller.Identity.PluginId != request.ConsumerId || caller.Identity.ConversationId != request.ConversationId)
            throw new UnauthorizedAccessException("The current loaded consumer does not own this retained original.");
        var reference = new LocalWorkerFeatureCaptureEntryRefV1(1, request.ConsumerId, request.IntentKey,
            request.ProposalSha256, request.EntrySha256);
        var retained = state.Locked(() => ConversationPathGrants.RequireCaptured(
            ConversationPathGrants.ReadRecoveryRow(state, request.ConversationId, caller.RecoveryOwnerScope), reference));
        var proposal = retained.Proposal;
        RequireCapturedFidelity(caller, proposal, retained);
        // The current native binding authenticates this DATA lookup. It does not replace
        // the original ExpectedChat carried by the saved canonical proposal.
        using var data = EnterCaller(caller, new(caller.Identity.ChatGeneration, caller.Identity.ConversationId));
        var original = host.Runtime.FindHostCommandByIntent(caller.Identity.OriginScope,
            proposal.IntentKey, proposal.ProposalSha256);
        if (original is not null)
        {
            caller.AcknowledgeStoredIntent();
            return new("stored", Receipt: ProjectScopedFeatureReceipt(original, proposal.ProposalSha256));
        }

        caller.RequireProposal(request.IntentKey, request.ProposalSha256);
        // Current declaration comparison is execution fidelity of actual Main attestation,
        // not a prerequisite for observing an accepted original, nor independent Worker
        // reconstruction of the omitted loaded declaration.
        if (retained.Value.Declaration.SemanticDeclarationVersion != 1 ||
            request.Declaration.SemanticDeclarationVersion != retained.Value.Declaration.SemanticDeclarationVersion ||
            request.Declaration.SemanticDeclarationSha256 != retained.Value.Declaration.SemanticDeclarationSha256 ||
            request.Declaration.Slot != retained.Value.Declaration.Slot ||
            request.Declaration.ActionId != retained.Value.Declaration.ActionId ||
            request.Declaration.InputKind != retained.Value.Declaration.InputKind)
            throw new UnauthorizedAccessException("The current declaration is not the same retained semantic action.");
        var saved = ConversationPathGrants.CaptureProof(state, request.ConversationId,
            caller.RecoveryOwnerScope, reference, request.RowRevision);
        var eligibility = proposal.Requirement.ProviderRuntime == "host" ? "unsupported" : CaptureEligibility(caller, proposal);
        if (!caller.IsOwnerChatSelectionCurrent)
        {
            var entry = state.Locked(() => ConversationPathGrants.RequireCaptured(
                ConversationPathGrants.ReadRecoveryRow(state, request.ConversationId, caller.RecoveryOwnerScope), reference));
            var row = state.Locked(() => ConversationPathGrants.RecoveryRow(
                ConversationPathGrants.ReadRecoveryRow(state, request.ConversationId, caller.RecoveryOwnerScope)));
            return new LocalWorkerFeatureReplyV1("capture") { Capture = new(1, eligibility,
                eligibility == "eligible", row, ProjectCaptured(entry)) };
        }
        if (proposal.Requirement.ProviderRuntime == "host")
            throw new NotSupportedException("Old-generation task recovery is inspect-only in this execution shape.");
        using var proof = EnterSavedFeature(new(caller, saved, true));
        using var originalBinding = EnterCaller(caller, proposal.ExpectedChat);
        return new("result", Receipt: await ProposeAsync(caller, proposal, token).ConfigureAwait(false));
    }

    internal Task<LocalWorkerFeatureReplyV1> ReadRecoveryAsync(IWorkerFeatureRecoveryDataCaller caller,
        string action, JsonElement payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); caller.RequireCurrent();
        if (action == "capture-list")
        {
            var request = LocalWorkerFeatureRecoveryProtocol.ReadList(payload);
            RequireRecoveryChat(caller, request.ConversationId, request.ChatGeneration);
            var snapshot = state.Locked(() =>
            {
                var current = ConversationPathGrants.ReadRecoveryRow(state, request.ConversationId, caller.OwnerScope);
                if (request.ExpectedRowRevision is { } expected && expected != (current?.Revision ?? 0))
                    throw new WorkflowConflictException("Captured history changed while paging.");
                var entries = current?.Recovery?.Entries.Select(value =>
                    ConversationPathGrants.FindCaptured(current,
                        value.GetProperty("consumer").GetProperty("id").GetString()!,
                        value.GetProperty("intentKey").GetString()!)!).OrderBy(x => x.Value.Consumer.Id, StringComparer.Ordinal)
                    .ThenBy(x => x.Value.IntentKey, StringComparer.Ordinal).ToArray() ?? [];
                return (Row: ConversationPathGrants.RecoveryRow(current), Entries: entries);
            });
            var tail = snapshot.Entries.Where(entry => request.After is null ||
                string.CompareOrdinal(entry.Value.Consumer.Id, request.After.ConsumerId) > 0 ||
                entry.Value.Consumer.Id == request.After.ConsumerId &&
                string.CompareOrdinal(entry.Value.IntentKey, request.After.IntentKey) > 0).ToArray();
            var page = new List<LocalWorkerFeatureCapturedEntryV1>();
            LocalWorkerFeatureReplyV1 reply = new("capture-list")
                { CaptureList = new(1, snapshot.Row, [], null) };
            var wire = new JsonSerializerOptions(CerebralJson.Options) { WriteIndented = false };
            for (var index = 0; index < tail.Length && page.Count < request.Limit; index++)
            {
                var item = ProjectCaptured(tail[index]);
                var candidate = page.Append(item).ToArray();
                var next = index + 1 < tail.Length
                    ? new LocalWorkerFeatureCaptureCursorV1(item.ConsumerId, item.IntentKey) : null;
                var sized = new LocalWorkerFeatureReplyV1("capture-list")
                    { CaptureList = new(1, snapshot.Row, candidate, next) };
                // Same writer options/attributes as the local protocol; no body is included.
                // Return a whole ordered prefix, never truncate or skip an entry to fit.
                if (JsonSerializer.SerializeToUtf8Bytes(sized, wire).Length >
                    LocalWorkerFeatureRecoveryProtocol.MaximumNonbodyBytes)
                {
                    if (page.Count == 0) throw new InvalidDataException("A saved entry exceeds the private metadata frame.");
                    break;
                }
                page.Add(item); reply = sized;
            }
            caller.RequireCurrent();
            return Task.FromResult(reply);
        }
        var read = LocalWorkerFeatureRecoveryProtocol.ReadRead(payload);
        RequireRecoveryChat(caller, read.ConversationId, read.ChatGeneration);
        var pair = state.Locked(() =>
        {
            var current = ConversationPathGrants.ReadRecoveryRow(state, read.ConversationId, caller.OwnerScope);
            if (current?.Revision != read.RowRevision)
                throw new WorkflowConflictException("Captured history changed before exact read.");
            var entry = ConversationPathGrants.RequireCaptured(current,
                new(1, read.ConsumerId, read.IntentKey, read.ProposalSha256, read.EntrySha256));
            return (Entry: entry, Row: ConversationPathGrants.RecoveryRow(current));
        });
        PluginFeatureReceiptV1? receipt = null; var code = "retained";
        if (read.View == "original")
        {
            var prior = recoveryRead.Value; recoveryRead.Value = new(caller, pair.Entry);
            try
            {
                var actual = host.Runtime.FindHostCommandByIntent(pair.Entry.Value.OriginScope,
                    read.IntentKey, read.ProposalSha256);
                if (actual is null) code = "unconfirmed";
                else
                {
                    // Runtime lookup and its authenticated exact-entry read guards completed
                    // above. Only retained-result decoding may degrade to unavailable DATA.
                    try { receipt = ProjectScopedFeatureReceipt(actual, read.ProposalSha256); }
                    catch (Exception error) when (error is InvalidDataException or NotSupportedException)
                    { code = "original-unavailable"; }
                }
            }
            finally { recoveryRead.Value = prior; }
        }
        caller.RequireCurrent();
        return Task.FromResult(new LocalWorkerFeatureReplyV1("capture-read")
        { CaptureRead = new(1, read.View, code, pair.Row, ProjectCaptured(pair.Entry),
            read.View == "intent" ? pair.Entry.Value.CanonicalBase64Url : null, receipt) });
    }
    private static void RequireRecoveryChat(IWorkerFeatureRecoveryDataCaller caller, string id, string generation)
    {
        caller.RequireCurrent();
        if (caller.ConversationId != id || caller.ChatGeneration != generation)
            throw new UnauthorizedAccessException("The current Main DATA view belongs to another chat.");
    }
    private bool HasRecoveryLookup(string originScope)
    {
        if (recoveryRead.Value is not { } read) return false;
        read.Caller.RequireCurrent();
        if (originScope != read.Entry.Value.OriginScope)
            throw new UnauthorizedAccessException("The recovery read is outside its exact stored consumer.");
        return true;
    }
    private bool HasRecoveryRead(WorkflowRun run, string origin)
    {
        if (recoveryRead.Value is not { } read) return false;
        read.Caller.RequireCurrent();
        var matches = run.HostCommands?.Where(entry => entry.Origin == origin &&
            entry.OriginScope == read.Entry.Value.OriginScope &&
            entry.IntentKey == read.Entry.Value.IntentKey &&
            entry.ClientIntentSha256 == read.Entry.Value.ProposalSha256).ToArray() ?? [];
        if (matches.Length != 1 || matches[0].HostProvenance is not { } provenance ||
            !provenance.TryGetProperty("consumerRuntime", out var runtime) || runtime.GetString() != "desktop" ||
            !provenance.TryGetProperty("consumerId", out var consumer) || consumer.GetString() != read.Entry.Value.Consumer.Id ||
            !provenance.TryGetProperty("mainConversationId", out var chat) || chat.GetString() != read.Caller.ConversationId)
            throw new UnauthorizedAccessException("The actual saved receipt is outside this exact captured DATA entry.");
        return true;
    }
}
