using System.Text.Json;
using System.Security.Cryptography;

namespace Cerebral.Contracts.Workflows;

/// <summary>One returned phase of an explicitly resumable registered command. A yield is data
/// until the host reviews and atomically admits its real registered target.</summary>
public abstract record WorkflowCommandTurn;
public sealed record WorkflowCommandCompleted(WorkflowCommandResult Result) : WorkflowCommandTurn;
public sealed record WorkflowCommandYield(string PreparationKind, int PreparationVersion,
    JsonElement Request, JsonElement State, int ResumeMaximumMilliseconds,
    int RecoveryMaximumMilliseconds = 0) : WorkflowCommandTurn;

/// <summary>Only a positively accepted original target has an observation. An unadmitted
/// request has no request, effect, or provider receipt to invent.</summary>
public abstract record WorkflowContinuationChildOutcome;
public sealed record WorkflowContinuationAccepted(WorkflowHostCommandObservation Observation)
    : WorkflowContinuationChildOutcome;
public sealed record WorkflowContinuationUnadmitted(string Code)
    : WorkflowContinuationChildOutcome;

public sealed record WorkflowCommandResumeContext(WorkflowCommandContext Original,
    JsonElement State, WorkflowContinuationChildOutcome Child, int Turn);

/// <summary>Opt-in execution contract. Each method must return before its task is released;
/// a later Resume receives frozen data and may never re-enter the earlier Execute method.</summary>
public interface IWorkflowResumableCommandHandler : IWorkflowCommandHandler
{
    ValueTask<WorkflowCommandTurn> StartAsync(WorkflowCommandContext context, CancellationToken token);
    ValueTask<WorkflowCommandTurn> ResumeAsync(WorkflowCommandResumeContext context, CancellationToken token);
}

/// <summary>Optional original-instance receipt lookup for an exact Start or Resume phase.
/// This method reports only a confirmed result for that phase; it never yields or starts work.</summary>
public sealed record WorkflowCommandPhaseReconciliationContext(
    WorkflowCommandContext Original, int Turn, WorkflowCommandResumeContext? Resume);
public interface IWorkflowResumablePhaseReconciliationHandler : IWorkflowResumableCommandHandler
{
    ValueTask<WorkflowCommandResult> ReconcilePhaseAsync(
        WorkflowCommandPhaseReconciliationContext context, CancellationToken token);
}

public enum WorkflowContinuationRoute { SameRun, ParentHost }
public enum WorkflowInvocationKind { Ordinary, PreparedFeature, WaitingHost, InitialHost, ContinuationTarget }
public enum WorkflowCommandFramePhase { HeldForParent, AwaitingChild, ResumeReady, Resuming }

public sealed record WorkflowReceiptRef(string RunId, string RequestId,
    string EffectId, string IntentSha256);

/// <summary>Host-captured identity of the actual loaded handler and its immutable code,
/// descriptor, schema, accepted graph and resume contract. The payload grants no authority.</summary>
public sealed record WorkflowCommandOriginalBinding(string Kind, int Version, JsonElement Data);
public sealed record WorkflowCommandOriginalBindingCapture(
    WorkflowCommandOriginalBinding Binding, string Stamp);

public sealed record WorkflowInvocationAttachment(WorkflowInvocationKind Kind,
    WorkflowPendingPreparedCommand? Prepared = null, WorkflowPendingHostCommand? Waiting = null,
    WorkflowPendingContinuationTarget? Target = null);
public sealed record WorkflowInvocationBinding(WorkflowEffect Effect,
    WorkflowReceiptRef? Receipt, WorkflowInvocationAttachment Attachment,
    WorkflowCommandOriginalBinding OriginalBinding);

/// <summary>The source frame contains only an original target reference. The target result
/// remains in the existing effect-result table and is read again for Resume.</summary>
public sealed record WorkflowCommandFrame(int SchemaVersion, string Id, int Turn,
    long SourceBaseRevision, string YieldSha256, WorkflowInvocationBinding Invocation,
    WorkflowCommandYield Yield, WorkflowCommandPreparationIdentity? Identity,
    WorkflowContinuationRoute Route, string TargetRunId, WorkflowReceiptRef? Child,
    long SpentAtStartMilliseconds, int InclusiveCapMilliseconds,
    WorkflowCommandFramePhase Phase, string? UnadmittedCode = null,
    bool CancellationRequested = false, bool InterruptedResumeCharged = false,
    long RecoveryUsedMilliseconds = 0, bool UnknownResumeCharged = false);

public sealed record WorkflowContinuationAccounting(long BaseActiveMilliseconds,
    int RootReservedMilliseconds, long SpentMilliseconds, long OutstandingMilliseconds,
    long AllowanceMilliseconds, long ChargeSequence);
public sealed record WorkflowContinuationDependentSource(string RunId, string EffectId,
    string FrameId, int Turn, string YieldSha256);
public sealed record WorkflowContinuationWaiter(string SourceRunId, string SourceEffectId,
    string FrameId, int Turn, string YieldSha256, long Sequence);
/// <summary>A saved source decision awaiting its real parent safe point. No target command,
/// request identity, or provider receipt exists until parent admission commits.</summary>
public sealed record WorkflowContinuationHeldObservation(string SourceRunId,
    string SourceEffectId, string FrameId, int Turn, string YieldSha256,
    WorkflowCommandFramePhase Phase, string? UnadmittedCode);
/// <summary>One actual registered target prepared for an existing suspended source.
/// A parent-host target also retains the genuine PendingHostCommand child barrier.</summary>
public sealed record WorkflowPendingContinuationTarget(string RequestId, string EffectId,
    WorkflowContinuationDependentSource Source, WorkflowContinuationRoute Route,
    string AdmissionStamp, int MaximumExecutionMilliseconds,
    bool CancellationRequested = false);
public sealed record WorkflowContinuationAdmission(WorkflowContinuationRoute Route,
    WorkflowHostCommandRequest Target, string Stamp);

/// <summary>One versioned pure source decision digest shared by the Engine and its host.
/// The digest is correlation and integrity data, never an admission grant.</summary>
public static class WorkflowCommandContinuationContract
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ComputeYieldSha256(WorkflowRun source,
        WorkflowCommandDescriptor descriptor, WorkflowCommandYield yielded, int turn)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(yielded);
        var effect = source.Effect ?? throw new ArgumentException("The source has no actual effect.");
        if (source.Revision == long.MaxValue || turn < 1 ||
            effect.CommandId != descriptor.Id || effect.CommandVersion != descriptor.Version ||
            effect.State != WorkflowEffectState.Dispatched ||
            yielded.Request.ValueKind != JsonValueKind.Object ||
            yielded.State.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("The source decision is not an actual dispatched command turn.");
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = "workflow.command.yield/1", runId = source.Id, effectId = effect.Id,
            effect.CommandId, effect.CommandVersion, source.Revision, turn,
            yielded.PreparationKind, yielded.PreparationVersion, yielded.Request,
            yielded.State, yielded.ResumeMaximumMilliseconds, yielded.RecoveryMaximumMilliseconds
        }, Json)));
    }
}
