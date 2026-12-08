using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cerebral.Contracts.Collaboration;

/// <summary>References only. Source job/selector/projection bytes are resolved by the owned host.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskRetainedEvidenceInput(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EffectId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OperationRequestId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CopyRequestIds = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralRetainedEvidenceReadRequest(string CoordinatorRunId, string OperationRequestId);

public sealed record CerebralJobEvidenceSelector(
    [property: JsonRequired] string Jid,
    string? ExpectedRid = null, string? ExpectedSequence = null, string? ExpectedSourceIncarnation = null);

public sealed record CerebralJobEvidenceLink(
    [property: JsonRequired] string ProjectId,
    [property: JsonRequired] CerebralTaskCoordinate Task,
    [property: JsonRequired] string AttemptId,
    [property: JsonRequired] string ParticipantTaskId,
    [property: JsonRequired] string CoordinatorTaskId);

/// <summary>Safe owner observations, never raw output or proof that an external effect succeeded.</summary>
public sealed record CerebralJobEvidenceFacts(
    [property: JsonRequired] string SourceKind,
    [property: JsonRequired] string SourceIncarnation,
    [property: JsonRequired] DateTimeOffset SourceIdentityEstablishedAtUtc,
    [property: JsonRequired] string SourceProvenance,
    [property: JsonRequired] string SourceState,
    [property: JsonRequired] string RequestedJid,
    [property: JsonRequired] DateTimeOffset ObservedAtUtc,
    [property: JsonRequired] bool Pruned,
    [property: JsonRequired] bool Discarded,
    [property: JsonRequired] string DetailAvailability,
    string? Rid, string? Sequence, DateTimeOffset? UpdatedAtUtc, bool? Ok, string? State, bool? Partial,
    string? OutcomeUncertainty, string? Execution, string? Retry,
    string? CurrentReceiptSha256, string? OriginalReceiptSha256,
    [property: JsonRequired] string OriginalDigestProvenance,
    [property: JsonRequired] string Retention,
    string? Operation = null, string? ErrorCode = null);

/// <summary>copy_verified establishes fidelity of this exact safe copy. Relevant is AS OF Record;
/// an exact capture revision never establishes today's relevance or a PAO source lease.</summary>
public sealed record CerebralRetainedEvidenceAck(
    [property: JsonRequired] string Verification,
    CerebralTaskCoordinate? Record,
    [property: JsonRequired] string EvidenceId,
    [property: JsonRequired] CerebralJobEvidenceLink Link,
    [property: JsonRequired] CerebralJobEvidenceSelector Selector,
    [property: JsonRequired] string SourceStatus,
    string? ProjectionSha256, CerebralJobEvidenceFacts? Facts,
    [property: JsonRequired] bool Relevant,
    DateTimeOffset? ReadBackAtUtc,
    string? IssueCode = null,
    string? RelevanceScope = null);

/// <summary>One-way relevance transition. Capture remains immutable; Release is backend-stamped
/// provenance, not model authority, operation-success proof or PAO retention.</summary>
public sealed record CerebralRetainedEvidenceRelease(
    [property: JsonRequired] CerebralTaskCoordinate Capture,
    [property: JsonRequired] CerebralTaskCoordinate Released,
    [property: JsonRequired] bool Relevant,
    [property: JsonRequired] JsonElement Release);

public sealed record CerebralRetainedEvidenceReceipt(
    [property: JsonRequired] string CoordinatorRunId,
    [property: JsonRequired] string RequestId,
    [property: JsonRequired] string OperationRequestId,
    [property: JsonRequired] string State,
    [property: JsonRequired] CerebralTaskCoordinate Task,
    [property: JsonRequired] string AttemptId,
    [property: JsonRequired] string SourceRunId,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] long SourceRunRevision,
    [property: JsonRequired] string SourceEffectId,
    CerebralRetainedEvidenceAck? RetainedEvidence,
    CerebralRetainedEvidenceRelease? Release,
    [property: JsonRequired] bool OriginalAcknowledgmentEstablished,
    [property: JsonRequired] bool RuntimeEffectResolved);

/// <summary>Candidate identities come from an exact bounded owned run/journal, not caller JSON.</summary>
public sealed record CerebralJobEvidenceCandidate(
    [property: JsonRequired] string EffectId,
    [property: JsonRequired] string ToolName,
    [property: JsonRequired] string ProviderId,
    [property: JsonRequired] string RequestId,
    [property: JsonRequired] string JobId);

public sealed record CerebralJobEvidenceSelection(
    [property: JsonRequired] string State,
    [property: JsonRequired] string RunId,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] long RunRevision,
    [property: JsonRequired] CerebralTaskCoordinate Task,
    [property: JsonRequired] string AttemptId,
    [property: JsonRequired] IReadOnlyList<CerebralJobEvidenceCandidate> Candidates,
    [property: JsonRequired] bool Complete);
