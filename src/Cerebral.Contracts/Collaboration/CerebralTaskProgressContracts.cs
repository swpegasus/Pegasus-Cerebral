using System.Text.Json.Serialization;

namespace Cerebral.Contracts.Collaboration;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskCheckpointInput(string Kind, string Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

/// <summary>Data for the fixed owned task command. These references and labels are never authority.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskProgressInput(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CerebralTaskCheckpointInput? Checkpoint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CerebralTaskCoordinate? Baseline = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SnapshotCursor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? BeforeRowId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ThroughRowId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OriginalCaptureRequestId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CheckpointRequestId = null);

/// <summary>Immutable marker receipt. It contains no task bodies, manifest, retained job or publication proof.</summary>
public sealed record CerebralTaskProgressBaseline([property: JsonRequired] CerebralTaskCoordinate Record,
    [property: JsonRequired] string Schema,
    [property: JsonRequired] string ProjectId,
    [property: JsonRequired] CerebralTaskCoordinate AnchorPlan,
    [property: JsonRequired] string CoordinatorTaskId,
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string Label,
    [property: JsonRequired] DateTimeOffset CapturedAtUtc,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] long SnapshotRevisionCount,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int TaskCount,
    [property: JsonRequired] string ManifestSha256);

public sealed record CerebralTaskCheckpointCapture([property: JsonRequired] string CoordinatorRunId,
    [property: JsonRequired] CerebralTaskCoordinate Plan,
    [property: JsonRequired] string Disposition, CerebralTaskProgressBaseline? Receipt,
    [property: JsonRequired] string RequestId,
    string? OriginalCaptureRequestId,
    [property: JsonRequired] bool OriginalAcknowledgmentEstablished);

public sealed record CerebralTaskProgressGroup([property: JsonRequired] string Kind,
    [property: JsonRequired] string State,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int Count,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int EffectiveAccepted);

/// <summary>Authoritative optional backend projection. The selected root anchors the required path.
/// Work tasks and structural sections have separate counts. Zero work tasks defines no ratio;
/// PlanAccepted is actual effective plan review, never inferred from counts.</summary>
public sealed record CerebralTaskProgressRequiredCounts([property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int WorkTasks,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int AcceptedWorkTasks,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int Sections,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int AcceptedSections,
    [property: JsonRequired] bool PlanAccepted);

public sealed record CerebralTaskProgressSummary([property: JsonRequired] IReadOnlyList<CerebralTaskProgressGroup> Before,
    [property: JsonRequired] IReadOnlyList<CerebralTaskProgressGroup> Current,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int Added,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int RevisionChanged,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int NewlyAccepted,
    CerebralTaskProgressRequiredCounts? BeforeRequired = null,
    CerebralTaskProgressRequiredCounts? CurrentRequired = null);

public sealed record CerebralTaskProgressItem([property: JsonRequired] string TaskId, CerebralTaskCoordinate? Baseline,
    CerebralTaskCoordinate? Current, string? BaselineState, string? CurrentState,
    [property: JsonRequired] bool BaselineEffectiveAccepted,
    [property: JsonRequired] bool CurrentEffectiveAccepted,
    [property: JsonRequired] bool Changed,
    [property: JsonRequired] bool NewlyAccepted);

/// <summary>The SAME typed comparison is used by native and headless clients. SnapshotComplete
/// describes reconstruction, not delivered pages. FinalPage describes this page only. Missing is a
/// non-exhaustive diagnostic subset. Recorded groups include optional managed records and exclude
/// legacy unclassified records. A baseline receipt matched by comparison is not a loaded manifest.</summary>
public sealed record CerebralTaskProgressResult([property: JsonRequired] string CoordinatorRunId,
    [property: JsonRequired] CerebralTaskCoordinate Plan,
    [property: JsonRequired] string Disposition, CerebralTaskProgressBaseline? Baseline,
    [property: JsonRequired] bool BaselineValidatedForComparison,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] long? CurrentSnapshotRevisionCount, string? SnapshotCursor, bool? SnapshotComplete,
    [property: JsonRequired] bool PageComplete,
    [property: JsonRequired] bool FinalPage, CerebralTaskProgressSummary? Summary,
    [property: JsonRequired] IReadOnlyList<CerebralTaskProgressItem> Items,
    [property: JsonRequired] IReadOnlyList<CerebralTaskCoordinate> Missing,
    string? NextAfterTaskId,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int Limit);

public sealed record CerebralTaskCheckpointChoice([property: JsonRequired] string RequestId,
    [property: JsonRequired] string State,
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string Label,
    [property: JsonRequired] DateTimeOffset RequestedAtUtc, CerebralTaskProgressBaseline? Receipt,
    string? OriginalCaptureRequestId,
    [property: JsonRequired] bool OriginalAcknowledgmentEstablished,
    [property: JsonRequired] bool Selectable);

/// <summary>Bounded references from existing owner operation receipts. The row cursor pins only
/// the local receipt cohort, not a server snapshot or all server checkpoints. Unknown receipts are
/// visible but cannot be selected. ProgressAvailable means only local accepted/configured readiness,
/// not a checked current provider. Every comparison revalidates its exact backend marker/provider.</summary>
public sealed record CerebralTaskCheckpointPage([property: JsonRequired] string CoordinatorRunId,
    [property: JsonRequired] CerebralTaskCoordinate Plan,
    [property: JsonRequired] IReadOnlyList<CerebralTaskCheckpointChoice> Items,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] long ThroughRowId,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] long? NextBeforeRowId,
    [property: JsonRequired] bool PageComplete,
    [property: JsonRequired] bool ReferenceCacheOnly,
    [property: JsonRequired] bool ServerHistoryComplete,
    [property: JsonRequired] bool ProgressAvailable, string? UnavailableReason);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskProgressReadRequest(string CoordinatorRunId, CerebralTaskCoordinate Plan,
    CerebralTaskCoordinate Baseline, int Limit = 32, string? AfterTaskId = null, string? SnapshotCursor = null,
    string? CheckpointRequestId = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskCheckpointListRequest(string CoordinatorRunId, CerebralTaskCoordinate Plan,
    int Limit = 32, long? BeforeRowId = null, long? ThroughRowId = null);
