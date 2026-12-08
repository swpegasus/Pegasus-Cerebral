namespace Cerebral.Contracts.Workflows;

/// <summary>Owner text for the current waiting run; retry with the original request ID and text.</summary>
public sealed record WorkflowOwnerMessageRequest(string RequestId, string RunId, long ExpectedRunRevision, string Text);

public sealed record WorkflowOwnerMessageReceipt(string RequestId, string RunId, string MessageEventId,
    long AcceptedRunRevision, DateTimeOffset AcceptedAt);

/// <summary>Saved identity and outcome; the human text remains in the conversation journal.</summary>
public sealed record WorkflowOwnerMessageEntry(string RequestId, string TextSha256, string MessageEventId,
    long AcceptedRunRevision, DateTimeOffset AcceptedAt, string WaitingForRunId,
    DateTimeOffset? SettledAt = null,
    string? Outcome = null);
