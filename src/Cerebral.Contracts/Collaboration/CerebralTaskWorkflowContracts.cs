using System.Text.Json.Serialization;

namespace Cerebral.Contracts.Collaboration;

/// <summary>Exact passive record coordinates. A coordinate or participant label never grants execution authority.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskCoordinate(string Namespace, string RecordType, string RecordId, long Revision);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskDefinition(string ProjectId, string PlanTaskId, string CoordinatorTaskId,
    string Kind, string AcceptanceCriteria, string? ParentTaskId = null, long Order = 0, bool Required = true);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskEvidence(string EvidenceId, CerebralTaskCoordinate Task, string AttemptId,
    string Source, string Summary, string Availability, string? ReceiptId = null, string? JobId = null,
    string? Location = null, string? Sha256 = null, bool Pinned = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CerebralTaskCoordinate? RetainedCopy = null);

/// <summary>Host-frozen assignment reference over existing Cortex tasks and actual local workflow identities.</summary>
public sealed record CerebralAgentTaskBinding(int SchemaVersion, string MainConversationId,
    string CoordinatorRunId, string WorkerContextId, string WorkerConversationId, string WorkerRunId,
    CerebralTaskCoordinate FullTask, string AttemptId, string ProviderFingerprint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SelectJobEvidenceBeforeSubmit = false);

/// <summary>One typed request family used by the native workflow handler and owner/headless interface.
/// Participant identities and evidence are resolved by the host, never supplied as authority here.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralTaskWorkflowRequest(string RequestId, string Action,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CerebralTaskCoordinate? Task = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CerebralTaskDefinition? Definition = null,
    string? Title = null, string? Content = null, string? TargetRunId = null,
    long? ExpectedTargetRunRevision = null, string? WorkerContextId = null,
    string? Note = null, IReadOnlyList<string>? VerifiedEvidenceIds = null,
    string? BeforeTaskId = null, string? AfterSiblingTaskId = null,
    string? DependencyId = null, int Limit = 32, string? AfterTaskId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? TargetRunIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CerebralTaskProgressInput? Progress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CerebralTaskRetainedEvidenceInput? RetainedEvidence = null);

public sealed record CerebralAgentInstanceView(string MainConversationId, string ContextId,
    string ConversationId, string ProfileId, string DisplayName, string Role, string Lifetime,
    bool Retired, string? CurrentRunId, long? CurrentRunRevision, string State,
    CerebralAgentTaskBinding? Assignment);

/// <summary>Stop/leave is a host-owned lifecycle request. It records exact targets and unresolved
/// effects; it is not a native process-exit flag or proof of completion.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CerebralAgentLifecycleRequest(string MainConversationId, string ContextId,
    string RunId, long ExpectedRunRevision, string Action, string Reason);

public sealed record CerebralTaskView(CerebralTaskCoordinate Task, string Title, string? Content,
    string ProjectId, string PlanTaskId, string CoordinatorTaskId, string? ParentTaskId,
    string Kind, long Order, string State, string? AttemptId, string? ParticipantTaskId,
    CerebralTaskCoordinate? SubmittedTask, string? AcceptanceCriteria,
    IReadOnlyList<CerebralTaskEvidence> Evidence, bool FullRecordLoaded,
    bool? ReviewAccepted = null, string? ReviewNote = null, bool Required = true,
    IReadOnlyList<CerebralTaskCoordinate>? AcceptedDependencySubmissions = null);

public sealed record CerebralTaskPage(string CoordinatorRunId, string Namespace,
    IReadOnlyList<CerebralTaskView> Items, string? NextAfterTaskId,
    bool PageComplete, bool ProjectComplete, int Limit);

public sealed record CerebralTaskRead(string CoordinatorRunId, CerebralTaskView Item,
    bool ExactRevisionLoaded);

public sealed record CerebralAgentInstancePage(string MainConversationId, long OwnershipRevision,
    string? CoordinatorRunId, string? TaskNamespace, IReadOnlyList<CerebralAgentInstanceView> Instances);

public sealed record CerebralTaskWorkflowReceipt(CerebralTaskCoordinate Task, string State,
    string? AttemptId, CerebralTaskCoordinate? Submission, bool Accepted);
