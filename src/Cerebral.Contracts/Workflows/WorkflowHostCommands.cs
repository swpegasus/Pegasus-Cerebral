using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cerebral.Contracts.Workflows;

/// <summary>Engine storage bound for one opaque host provenance object. Product metadata and
/// its embedded operation schema must each satisfy their own smaller contract bounds.</summary>
public static class WorkflowHostCommandContract
{
    public const int MaximumProvenanceBytes = 20 * 1024;
    public const int MaximumProvenanceDepth = 18;
    public const int MaximumProvenanceNodes = 4352;
}

/// <summary>A host-constructed intent for one registered command. The origin
/// is descriptive provenance; the registered host admission service supplies authority.</summary>
public sealed record WorkflowHostCommandRequest(string OriginScope, string IntentKey, string ClientIntentSha256,
    string RunId, long ExpectedRunRevision, string Origin, string CommandId, int CommandVersion,
    JsonElement Arguments)
{
    /// <summary>Optional host-frozen feature binding. The Engine retains its exact bounded
    /// value but does not interpret it as a grant or provider admission.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? HostProvenance { get; init; }
    /// <summary>The exact source transition that produced a serial prepared command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SourceBaseRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDecisionSha256 { get; init; }
}

/// <summary>A durable admission identity. Its digest covers the entire original request, and
/// the actual command outcome remains in the existing effect-result table.</summary>
public sealed record WorkflowHostCommandEntry(string RequestId, string OriginScope, string Origin,
    string IntentKey, string ClientIntentSha256, string IntentSha256,
    string EffectId, long AcceptedRunRevision, DateTimeOffset AcceptedAt,
    WorkflowEffectState? Outcome = null, string? Refusal = null,
    bool CancellationRequested = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? HostProvenance { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SourceBaseRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDecisionSha256 { get; init; }
    /// <summary>Engine-owned exact suspended source of this original target receipt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkflowContinuationDependentSource? DependentSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PrimaryElapsedMilliseconds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContinuationChargeStage { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ContinuationChargeSequence { get; init; }
}

/// <summary>The original acceptance receipt is stable across lost-response retries.</summary>
public sealed record WorkflowHostCommandReceipt(string RequestId, string OriginScope, string Origin,
    string IntentKey, string RunId, string EffectId,
    long AcceptedRunRevision, DateTimeOffset AcceptedAt)
{
    /// <summary>Original full admission digest, including provenance when present.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IntentSha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? HostProvenance { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SourceBaseRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDecisionSha256 { get; init; }
}

/// <summary>Read-only view of the original admission and its stored outcome, if any.</summary>
public sealed record WorkflowHostCommandObservation(WorkflowHostCommandReceipt Receipt,
    WorkflowEffectState? Outcome, string? Refusal, WorkflowCommandResult? Result,
    bool CancellationRequested = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? HostProvenance { get; init; }
}

/// <summary>One exact original child barrier. The stamp is a bounded host-captured value, not
/// a caller assertion. It is checked before commit and again before provider dispatch.</summary>
public sealed record WorkflowPendingHostCommand(string RequestId, string EffectId, string Origin,
    string AdmissionStamp, WorkflowSignal SavedSignal, string? SavedWaitingReason,
    string? SavedError, IReadOnlyList<string> WaitingForRunIds,
    bool CancellationRequested = false);
