using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cerebral.Contracts.Workflows;

/// <summary>Bounds for inert host context retained with a first prepared operation.
/// Product owners apply their own narrower schema and authority checks.</summary>
public static class WorkflowInitialHostOperationContract
{
    public const int SchemaVersion = 1;
    public const int MaximumContextBytes = 64 * 1024;
    public const int MaximumContextDepth = 24;
    public const int MaximumContextNodes = 8192;
    public const int MaximumActionSummaryCharacters = 512;
    public const int MaximumActionSummaryBytes = 2048;
}

/// <summary>A host-constructed proposal for the first effect of a fresh workflow. Neither
/// this data nor the persisted marker is an authorization assertion.</summary>
public sealed record WorkflowInitialHostOperationRequest(WorkflowSubmission Submission,
    string OriginScope, string IntentKey, string ClientIntentSha256, string Origin,
    string CommandId, int CommandVersion, JsonElement Arguments, string ActionSummary)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? HostProvenance { get; init; }

    /// <summary>Private, inert product context. It is retained with the original run and
    /// never echoed in the public host-command receipt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? HostContext { get; init; }
}

/// <summary>Created only by the Engine's registered initial-operation entry point. The
/// original scope, command and provenance remain in the retained host entry and effect.</summary>
public sealed record WorkflowInitialHostOperationMarker(int SchemaVersion, string HostRequestId,
    string EffectId, string AdmissionStamp, string ActionSummary)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? HostContext { get; init; }
}
