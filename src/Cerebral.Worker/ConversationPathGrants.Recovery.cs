using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Contracts.Collaboration;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

internal sealed partial class ConversationPathGrants
{
    private const int RecoverySchemaVersion = 3;
    // This is a capacity refusal, never a pruning policy. Every retained entry survives.
    private const int MaximumCapturedEntries = 128;
    internal sealed class CapturedCapacityException : InvalidOperationException { }
    private static readonly JsonSerializerOptions RecoveryJson = new(CerebralJson.Options)
    {
        WriteIndented = false, PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record CaptureConsumer(string Id, string Version, string Generation,
        string Fingerprint, string ChatGeneration, long OwnerEpoch);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record CapturedIntent(int SchemaVersion, string OriginScope, CaptureConsumer Consumer,
        string ConversationId, string IntentKey, string ProposalSha256, string CanonicalBase64Url,
        LocalWorkerFeatureDeclarationV1 Declaration, DateTimeOffset CapturedAt);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record RecoveryHistory(int SchemaVersion, string OwnerScope, string AuthorityKind,
        long PathAuthorityRevision, DateTimeOffset? PathUpdatedAt, IReadOnlyList<JsonElement> Entries);
    internal sealed record CapturedEntry(CapturedIntent Value, JsonElement Saved, string Sha256)
    {
        internal LocalWorkerFeatureCaptureEntryRefV1 Reference => new(1, Value.Consumer.Id,
            Value.IntentKey, Value.ProposalSha256, Sha256);
        internal PluginFeatureProposalV1 Proposal => LocalWorkerFeatureRecoveryProtocol.ReadCanonicalProposal(Value.CanonicalBase64Url);
    }
    internal sealed record CapturedProof(string ConversationId, string OwnerScope, string OriginScope,
        LocalWorkerFeatureCaptureEntryRefV1 Entry, long RowRevision, string RowFingerprint,
        long PathAuthorityRevision, string? PathAuthorityFingerprint, CapturedIntent Original);
    internal sealed record CapturedPreparation(Snapshot Paths, LocalWorkerFeatureRowV1 Row);

    private static byte[] RecoveryBytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, RecoveryJson);
    private static string RecoveryHash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(RecoveryBytes(value)));
    private static bool Sha(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static long PathRevision(Stored? value) => value?.Recovery?.PathAuthorityRevision ?? value?.Revision ?? 0;
    internal static DateTimeOffset? PathUpdatedAt(Stored? value) => value?.Recovery?.PathUpdatedAt ?? value?.UpdatedAt;
    internal static bool IsCapturedOnly(Stored? value) => value?.Recovery?.AuthorityKind == "captured-only";
    internal static string? PathFingerprint(Stored? value)
    {
        if (value is null || IsCapturedOnly(value)) return null;
        // Legacy hashes keep their exact historical representation. New rows intentionally
        // exclude unrelated history and its global CAS generation from path authority.
        return value.Recovery is null
            ? Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, CerebralJson.Options)))
            : RecoveryHash(new { schemaVersion = 1, value.ProfileId, value.ProjectId,
                revision = PathRevision(value), updatedAt = PathUpdatedAt(value), value.Grants, value.InitialPreparation });
    }
    internal static LocalWorkerFeatureRowV1 RecoveryRow(Stored? value) => value is null
        ? new(0, null, "absent", 0, null, null, null)
        : new(value.Revision, Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, CerebralJson.Options))), value.Recovery?.AuthorityKind ??
            (value.InitialPreparation is null ? "legacy" : "initial"), PathRevision(value),
            PathFingerprint(value), value.InitialPreparation?.Revision, value.InitialPreparation?.CaptureEntry);
    private static CapturedEntry ReadEntry(JsonElement saved)
    {
        var entry = saved.Deserialize<CapturedIntent>(RecoveryJson) ??
            throw new InvalidDataException("A captured original is missing.");
        if (entry.SchemaVersion != 1 || entry.Consumer is null || entry.Declaration is null ||
            entry.CapturedAt == default || !Sha(entry.OriginScope) || !Sha(entry.ProposalSha256) ||
            !Sha(entry.Consumer.Fingerprint))
            throw new InvalidDataException("A captured original has invalid metadata.");
        ValidateId(entry.ConversationId); ValidateId(entry.Consumer.Id);
        var canonical = LocalWorkerFeatureRecoveryProtocol.DecodeCanonicalBase64Url(entry.CanonicalBase64Url);
        using var document = JsonDocument.Parse(canonical);
        var proposal = PluginFeatureContractV1.ReadProposal(document.RootElement);
        if (proposal.ExpectedChat.ConversationId != entry.ConversationId ||
            proposal.ExpectedChat.Generation != entry.Consumer.ChatGeneration ||
            proposal.IntentKey != entry.IntentKey || proposal.ProposalSha256 != entry.ProposalSha256 ||
            !canonical.AsSpan().SequenceEqual(PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal))))
            throw new InvalidDataException("The retained original differs from its immutable canonical body.");
        LocalWorkerFeatureRecoveryProtocol.Validate(entry.Declaration with { SemanticDeclarationVersion = 1 });
        if (entry.Declaration.SemanticDeclarationVersion < 1) throw new InvalidDataException("Invalid semantic declaration version.");
        return new(entry, saved.Clone(), RecoveryHash(saved));
    }
    private static RecoveryHistory ValidateHistory(Stored value)
    {
        var history = value.Recovery ?? throw new InvalidDataException("Captured history is missing.");
        if (history.SchemaVersion != 1 || !Sha(history.OwnerScope) ||
            history.AuthorityKind is not ("captured-only" or "legacy" or "initial") ||
            history.Entries is null || history.Entries.Count > MaximumCapturedEntries ||
            (history.AuthorityKind == "captured-only"
                ? history.PathAuthorityRevision != 0 || history.PathUpdatedAt is not null ||
                  value.InitialPreparation is not null || value.Grants.Count != 0 ||
                  value.ProfileId != "" || value.ProjectId is not null
                : history.PathAuthorityRevision < 1 || history.PathUpdatedAt is null ||
                  (history.AuthorityKind == "initial") != (value.InitialPreparation is not null)))
            throw new InvalidDataException("Captured history has invalid authority metadata.");
        var keys = new HashSet<(string, string)>();
        foreach (var saved in history.Entries)
        {
            var entry = ReadEntry(saved);
            if (!keys.Add((entry.Value.Consumer.Id, entry.Value.IntentKey)))
                throw new InvalidDataException("Captured history contains an ambiguous immutable key.");
        }
        return history;
    }
    internal static Stored? ReadRecoveryRow(StateStore state, string id, string ownerScope)
    {
        var current = ReadStored(state, id);
        if (current?.Recovery is { } history && history.OwnerScope != ownerScope)
            throw new UnauthorizedAccessException("The captured history belongs to another native owner.");
        return current;
    }
    internal static (CapturedEntry Entry, LocalWorkerFeatureRowV1 Row) AppendCaptured(
        StateStore store, string ownerScope, string originScope, CaptureConsumer consumer,
        LocalWorkerFeatureCaptureRequestV1 request)
    {
        LocalWorkerFeatureRecoveryProtocol.Validate(request);
        var bytes = LocalWorkerFeatureRecoveryProtocol.DecodeCanonicalBase64Url(request.CanonicalBase64Url);
        using var document = JsonDocument.Parse(bytes);
        var proposal = PluginFeatureContractV1.ReadProposal(document.RootElement);
        if (proposal.ExpectedChat.Generation != consumer.ChatGeneration ||
            proposal.IntentKey != request.IntentKey || proposal.ProposalSha256 != request.ProposalSha256)
            throw new UnauthorizedAccessException("The captured original does not match its current host.");
        var id = proposal.ExpectedChat.ConversationId;
        return store.Locked(() =>
        {
            var current = ReadRecoveryRow(store, id, ownerScope);
            var prior = FindCaptured(current, consumer.Id, proposal.IntentKey);
            if (prior is not null)
            {
                // Idempotence precedes quota and an obsolete optional row CAS. Preserve the
                // original display/provenance even after an unrelated entry grew this row.
                if (prior.Value.ProposalSha256 != proposal.ProposalSha256 ||
                    prior.Value.CanonicalBase64Url != request.CanonicalBase64Url ||
                    !SameCaptureConsumer(prior.Value.Consumer, consumer) ||
                    prior.Value.Declaration != request.Declaration || prior.Value.OriginScope != originScope)
                    throw new WorkflowConflictException("This captured action already has a different immutable original.");
                return (prior, RecoveryRow(current));
            }
            if (request.ExpectedRowRevision is { } expected && expected != (current?.Revision ?? 0))
                throw new WorkflowConflictException("Captured history changed before append.");
            var history = current?.Recovery ?? new RecoveryHistory(1, ownerScope,
                current is null ? "captured-only" : current.InitialPreparation is null ? "legacy" : "initial",
                current?.Revision ?? 0, current?.UpdatedAt, []);
            if (history.Entries.Count >= MaximumCapturedEntries)
                throw new CapturedCapacityException();
            var value = new CapturedIntent(1, originScope, consumer, id, proposal.IntentKey,
                proposal.ProposalSha256, request.CanonicalBase64Url, request.Declaration, DateTimeOffset.UtcNow);
            var saved = JsonSerializer.SerializeToElement(value, RecoveryJson);
            var next = current is null
                ? new Stored(RecoverySchemaVersion, "", null, 1, DateTimeOffset.UtcNow, [])
                : current with { SchemaVersion = RecoverySchemaVersion, Revision = checked(current.Revision + 1), UpdatedAt = DateTimeOffset.UtcNow };
            next = next with { Recovery = history with { Entries = history.Entries.Append(saved).ToArray() } };
            if (JsonSerializer.SerializeToUtf8Bytes(next, CerebralJson.Options).Length > 256 * 1024)
                throw new CapturedCapacityException();
            RequireStoredBound(next); ValidateHistory(next);
            store.Put(RecordKind, id, next);
            return (ReadEntry(saved), RecoveryRow(next));
        });
    }
    internal static bool SameCaptureConsumer(CaptureConsumer left, CaptureConsumer right) =>
        left.Id == right.Id && left.Version == right.Version && left.Generation == right.Generation &&
        left.Fingerprint == right.Fingerprint && left.ChatGeneration == right.ChatGeneration;
    internal static CapturedEntry? FindCaptured(Stored? row, string consumerId, string intentKey) =>
        row?.Recovery?.Entries.Select(ReadEntry).SingleOrDefault(entry =>
            entry.Value.Consumer.Id == consumerId && entry.Value.IntentKey == intentKey);
    internal static CapturedEntry RequireCaptured(Stored? row, LocalWorkerFeatureCaptureEntryRefV1 reference)
    {
        var entry = FindCaptured(row, reference.ConsumerId, reference.IntentKey);
        if (entry is null || reference.SchemaVersion != 1 || entry.Value.ProposalSha256 != reference.ProposalSha256 ||
            entry.Sha256 != reference.EntrySha256)
            throw new WorkflowConflictException("The exact captured original is unavailable or changed.");
        return entry;
    }
    internal static CapturedProof CaptureProof(StateStore state, string id, string ownerScope,
        LocalWorkerFeatureCaptureEntryRefV1 reference, long? expectedRowRevision = null)
    {
        return state.Locked(() =>
        {
            var current = ReadRecoveryRow(state, id, ownerScope);
            var entry = RequireCaptured(current, reference);
            if (expectedRowRevision is { } expected && current!.Revision != expected)
                throw new WorkflowConflictException("Captured history changed; inspect it before recommitting.");
            var row = RecoveryRow(current);
            return new CapturedProof(id, ownerScope, entry.Value.OriginScope, reference, row.RowRevision,
                row.RowFingerprint!, row.PathAuthorityRevision, row.PathAuthorityFingerprint, entry.Value);
        });
    }
    internal static void RecheckCapturedProof(StateStore state, CapturedProof proof)
    {
        // Called inside WorkerWorkflows' existing BEGIN IMMEDIATE StateStore transaction.
        // No process/provider I/O is allowed in this check or the Engine matcher.
        var current = ReadRecoveryRow(state, proof.ConversationId, proof.OwnerScope);
        var retained = RequireCaptured(current, proof.Entry);
        if (current?.InitialPreparation is { } preparation)
        {
            var rootId = retained.Proposal.Requirement.ProviderRuntime == "host"
                ? CerebralTaskWorkflowOperationContract.MainRunId(retained.Proposal)
                : PluginFeatureInitialOperationIdentity.MainRunId(retained.Proposal);
            if (preparation.Initial.FirstRequestId == rootId && preparation.CaptureEntry != proof.Entry)
                throw new UnauthorizedAccessException("The first feature preparation lost its exact captured entry.");
        }
        var row = RecoveryRow(current);
        if (row.RowRevision != proof.RowRevision || row.RowFingerprint != proof.RowFingerprint ||
            row.PathAuthorityRevision != proof.PathAuthorityRevision ||
            row.PathAuthorityFingerprint != proof.PathAuthorityFingerprint || row.AuthorityState == "captured-only")
            throw new WorkflowConflictException("The saved original or path authority changed during admission.");
    }
    internal static Stored PreserveHistoryForPathChange(Stored next, Stored? current)
    {
        if (current?.Recovery is not { } history) return next;
        return next with { SchemaVersion = RecoverySchemaVersion,
            Revision = checked(current.Revision + 1),
            Recovery = history with { AuthorityKind = next.InitialPreparation is null ? "legacy" : "initial",
                PathAuthorityRevision = checked(history.PathAuthorityRevision + 1), PathUpdatedAt = next.UpdatedAt } };
    }
    internal CapturedPreparation PrepareCaptured(string id, long expectedRowRevision,
        IReadOnlyList<Grant> grants, Initial initial, LocalWorkerFeatureCaptureEntryRefV1? reference)
    {
        ValidateId(id); initial = NormalizeInitial(initial);
        if (grants.Count > MaximumExternalGrants || expectedRowRevision < 1)
            throw new ArgumentException("An exact captured-only row revision and finite path rules are required.");
        var scope = Normalize(grants.Select(grant => new ScopedPathGrant(grant.Path, grant.Access switch
            { "read" => ScopedPathAccess.Read, "write" => ScopedPathAccess.Write, _ => throw new ArgumentException("Invalid path access.") })).ToArray());
        return store.Locked<CapturedPreparation>(() =>
        {
            var current = ReadStored(store, id) ?? throw new WorkflowConflictException("Captured history is unavailable.");
            var history = current.Recovery ?? throw new WorkflowConflictException("This is not a captured draft.");
            if (current.InitialPreparation is { } prior)
            {
                if (!SameInitial(prior.Initial, initial) || !Equivalent(prior.Grants, scope.Grants) || prior.CaptureEntry != reference)
                    throw new WorkflowConflictException("The immutable first preparation differs.");
                var original = workflows.Store.ReadOriginalConversationSubmission(ConversationWorkflowModule.DefinitionId, id);
                if (original is not null && (original.ProfileId != current.ProfileId || original.ProjectId != current.ProjectId))
                    throw new InvalidDataException("The immutable preparation conflicts with its actual accepted owner.");
                var receiptRoot = original is null ? initial.WorkingDirectory : ConversationRootPolicy.ReadDirectory(original.Input);
                return new(Project(id, current.ProfileId, current.ProjectId, receiptRoot,
                    current with { Revision = prior.Revision, UpdatedAt = prior.UpdatedAt, Grants = prior.Grants },
                    prepared: original is null), RecoveryRow(current));
            }
            if (!IsCapturedOnly(current) || current.Revision != expectedRowRevision ||
                store.GetSessionMetadata(id) is not null ||
                workflows.Store.GetConversation(ConversationWorkflowModule.DefinitionId, id) is not null ||
                workflows.Store.ReadOriginalConversationSubmission(ConversationWorkflowModule.DefinitionId, id) is not null ||
                workflows.Store.TryGet(initial.FirstRequestId) is not null)
                throw new WorkflowConflictException("The captured-only draft changed or already has accepted authority.");
            if (reference is not null)
            {
                var entry = RequireCaptured(current, reference);
                if (entry.Proposal.ExpectedChat.ConversationId != id ||
                    (entry.Proposal.Requirement.ProviderRuntime == "host"
                        ? CerebralTaskWorkflowOperationContract.MainRunId(entry.Proposal)
                        : PluginFeatureInitialOperationIdentity.MainRunId(entry.Proposal)) != initial.FirstRequestId)
                    throw new UnauthorizedAccessException("The path preparation does not name this exact captured original.");
            }
            var profile = RequireInitialProfile(store, initial);
            var shared = Configuration.RegisteredProjectsRoot(store);
            RequireWithinProfile(Scope(initial.WorkingDirectory, scope.Grants, shared), profile, shared);
            if (IsSeparateRoot(initial.WorkingDirectory, shared) && scope.Grants.Any(grant => Paths.Equals(initial.WorkingDirectory, grant.Path)))
                throw new ArgumentException("The initial working path is already an immutable authority entry.");
            var now = DateTimeOffset.UtcNow;
            var revision = checked(current.Revision + 1);
            var preparation = new Preparation(initial, revision, now, scope.Grants, ProfileFingerprint(profile)) { CaptureEntry = reference };
            var next = current with { ProfileId = initial.ProfileId, ProjectId = initial.ProjectId,
                Revision = revision, UpdatedAt = now, Grants = scope.Grants, InitialPreparation = preparation,
                Recovery = history with { AuthorityKind = "initial", PathAuthorityRevision = 1, PathUpdatedAt = now } };
            RequireStoredBound(next);
            store.Put(RecordKind, id, next);
            return new(Project(id, initial.ProfileId, initial.ProjectId, initial.WorkingDirectory, next, prepared: true), RecoveryRow(next));
        });
    }
}
