using Cerebral.Engine.Workflows;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

public sealed partial class WorkflowStore
{
    // A legal phase may duplicate the actual original effect and saved wait barrier inside
    // its frame, then add the bounded canonical request/state and a real target effect/entry.
    // Reserve that worst-case shape before entering user code; the run's ordinary result
    // headroom is separate and must remain available after the turn commits.
    private const int MaximumContinuationFrameBytes = 512 * 1024;
    private const int MaximumContinuationTargetExpansionBytes =
        64 * 1024 + 16 * 1024 + WorkflowContract.MaximumStateBytes + 20 * 1024 + 48 * 1024;

    private static void CheckContinuationTurnHeadroom(WorkflowRun run)
    {
        var effect = run.Effect ??
            throw Conflict("The actual opted-in command effect is missing before entry.");
        var invocationBytes = Encoding.UTF8.GetByteCount(Serialize(CaptureInvocation(run, effect)));
        var maximumFrameBytes = checked(invocationBytes + 64 * 1024 + 16 * 1024 + 32 * 1024);
        var maximumExpansion = checked(invocationBytes +
            MaximumContinuationTargetExpansionBytes);
        if (maximumFrameBytes > MaximumContinuationFrameBytes ||
            Encoding.UTF8.GetByteCount(Serialize(run)) > MaximumRunBytes -
                MaximumOutcomeExpansionBytes - maximumExpansion)
            throw Conflict("The original execution cannot retain a maximum legal yielded turn and final outcome.");
    }

    private static WorkflowRun ValidateContinuationRun(WorkflowRun run)
    {
        var frames = run.ContinuationFrames;
        var account = run.ContinuationAccounting;
        if (frames is { Count: > 8 } || run.ContinuationWaiters is { Count: > 8 } ||
            (frames is { Count: > 0 }) != (account is not null))
            throw new InvalidDataException("The bounded continuation stack or root account is incomplete.");
        if (account is not null && (account.RootReservedMilliseconds < 1 ||
            account.BaseActiveMilliseconds < 0 || account.SpentMilliseconds < 0 ||
            account.OutstandingMilliseconds < 0 || account.AllowanceMilliseconds < 0 ||
            account.ChargeSequence < 0 ||
            account.SpentMilliseconds + account.OutstandingMilliseconds +
                account.AllowanceMilliseconds > account.RootReservedMilliseconds &&
                run.Status is not (WorkflowStatus.Waiting or WorkflowStatus.Cancelled)))
            throw new InvalidDataException("The retained inclusive continuation account is invalid.");
        if (frames is not null)
        {
            if (frames.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != frames.Count ||
                frames.Select(x => x.Invocation.Effect.Id).Distinct(StringComparer.Ordinal).Count() != frames.Count)
                throw new InvalidDataException("The continuation stack has duplicate original effects.");
            foreach (var frame in frames)
            {
                if (frame.SchemaVersion != 1 || frame.Turn < 1 || frame.SourceBaseRevision < 1 ||
                    frame.Invocation.Effect.ContinuationBinding is null ||
                    Serialize(frame.Invocation.OriginalBinding) !=
                        Serialize(frame.Invocation.Effect.ContinuationBinding) ||
                    frame.Child is not null && frame.UnadmittedCode is not null ||
                    frame.Identity is null && (frame.Child is not null ||
                        frame.Phase is not (WorkflowCommandFramePhase.ResumeReady or
                            WorkflowCommandFramePhase.Resuming) ||
                        frame.UnadmittedCode is null) ||
                    frame.Identity is not null && frame.UnadmittedCode is null &&
                        frame.Phase == WorkflowCommandFramePhase.ResumeReady && frame.Child is null ||
                    frame.Phase == WorkflowCommandFramePhase.ResumeReady &&
                        frame.Child is null && frame.UnadmittedCode is null ||
                    frame.RecoveryUsedMilliseconds < 0 ||
                    frame.RecoveryUsedMilliseconds > frame.Yield.RecoveryMaximumMilliseconds ||
                    frame.InclusiveCapMilliseconds < 1 ||
                    Encoding.UTF8.GetByteCount(Serialize(frame)) > MaximumContinuationFrameBytes)
                    throw new InvalidDataException("A retained continuation frame lost its original bounded identity.");
                try
                {
                    Identifier(frame.Id, nameof(frame.Id));
                    ValidateClientIntentSha256(frame.YieldSha256);
                    _ = FreezeContinuationYield(frame.Yield);
                    _ = FreezeContinuationBinding(frame.Invocation.OriginalBinding);
                }
                catch (ArgumentException error)
                { throw new InvalidDataException("A retained continuation frame is malformed.", error); }
            }
        }
        var waiters = run.ContinuationWaiters;
        if (waiters is not null && (waiters.Count > run.WaitingForRunIds.Count ||
            waiters.Select(x => x.FrameId).Distinct(StringComparer.Ordinal).Count() != waiters.Count ||
            waiters.Any(x => x.Turn < 1 || x.Sequence < 1 ||
                !run.WaitingForRunIds.Contains(x.SourceRunId, StringComparer.Ordinal))))
            throw new InvalidDataException("The real parent barrier lost a continuation waiter.");
        if (run.PendingContinuationTarget is { } pending &&
            (run.Effect?.Id != pending.EffectId ||
             HostEntries(run).SingleOrDefault(x => x.RequestId == pending.RequestId)?.DependentSource !=
                 pending.Source))
            throw new InvalidDataException("The current continuation target lost its original intent.");
        return run;
    }

    private static WorkflowEffect? CurrentOrFramedEffect(WorkflowRun run, string effectId)
    {
        if (run.Effect?.Id == effectId) return run.Effect;
        var frames = run.ContinuationFrames;
        if (frames is null) return null;
        WorkflowEffect? original = null;
        foreach (var frame in frames)
        {
            if (frame.Invocation.Effect.Id != effectId) continue;
            if (original is not null)
                throw new InvalidDataException("A suspended effect has duplicate continuation frames.");
            original = frame.Invocation.Effect;
        }
        return original;
    }
    private static WorkflowCommandOriginalBinding? FreezeContinuationBinding(
        WorkflowCommandOriginalBinding? source)
    {
        if (source is null) return null;
        Identifier(source.Kind, nameof(source.Kind), 256);
        if (source.Version < 1)
            throw new ArgumentException("The continuation binding version is invalid.");
        var data = FreezeBoundedHostObject(source.Data, "Original continuation binding",
            4 * 1024, 12, 512);
        return source with { Data = data!.Value };
    }

    private static string ContinuationIntentSha256(WorkflowHostCommandRequest frozen,
        WorkflowContinuationDependentSource source)
    {
        Identifier(source.RunId, nameof(source.RunId));
        Identifier(source.EffectId, nameof(source.EffectId));
        Identifier(source.FrameId, nameof(source.FrameId));
        if (source.Turn < 1) throw new ArgumentException("Continuation turn is invalid.");
        ValidateClientIntentSha256(source.YieldSha256);
        var requestDigest = HostIntentSha256Frozen(frozen);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            Serialize(new { domain = "workflow.continuation.intent/1", requestDigest,
                source.RunId, source.EffectId, source.FrameId, source.Turn, source.YieldSha256 }))));
    }

    private static WorkflowCommandYield FreezeContinuationYield(WorkflowCommandYield source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Identifier(source.PreparationKind, nameof(source.PreparationKind), 256);
        if (source.PreparationVersion < 1 || source.ResumeMaximumMilliseconds < 1 ||
            source.ResumeMaximumMilliseconds > 3_600_000 ||
            source.RecoveryMaximumMilliseconds is < 0 or > 3_600_000)
            throw new ArgumentException("The continuation version or requested window is invalid.");
        var request = FreezeBoundedHostObject(source.Request, "Continuation request", 64 * 1024, 16, 4096);
        if (source.State.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("Continuation state must be defined JSON.");
        var wrapped = JsonSerializer.SerializeToElement(new { state = source.State }, Json);
        var checkedState = FreezeBoundedHostObject(wrapped, "Continuation state", 16 * 1024, 24, 8192);
        return source with { Request = request!.Value, State = checkedState!.Value.GetProperty("state").Clone() };
    }

    private static string ContinuationYieldSha256(WorkflowRun source, WorkflowEffect effect,
        WorkflowCommandYield yielded, int turn)
    {
        if (source.Effect?.Id != effect.Id)
            throw Conflict("The source effect changed before its continuation digest was frozen.");
        return WorkflowCommandContinuationContract.ComputeYieldSha256(source,
            new(effect.CommandId, effect.CommandVersion, string.Empty,
                WorkflowContract.EmptyObject, WorkflowContract.EmptyObject, [], effect.ReplayPolicy),
            yielded, turn);
    }

    private static WorkflowInvocationBinding CaptureInvocation(WorkflowRun source, WorkflowEffect effect)
    {
        var binding = effect.ContinuationBinding ??
            throw Conflict("The original handler binding was not committed before its continuation.");
        var entry = HostEntries(source).SingleOrDefault(x => x.EffectId == effect.Id);
        var receipt = entry is null ? null : new WorkflowReceiptRef(source.Id,
            entry.RequestId, entry.EffectId, entry.IntentSha256);
        var kind = source.PendingContinuationTarget?.EffectId == effect.Id
            ? WorkflowInvocationKind.ContinuationTarget
            : source.PendingPreparedCommand?.EffectId == effect.Id
            ? WorkflowInvocationKind.PreparedFeature
            : source.PendingHostCommand?.EffectId == effect.Id
                ? WorkflowInvocationKind.WaitingHost
                : source.Submission.InitialHostOperation?.EffectId == effect.Id
                    ? WorkflowInvocationKind.InitialHost : WorkflowInvocationKind.Ordinary;
        var attachment = new WorkflowInvocationAttachment(kind,
            kind == WorkflowInvocationKind.PreparedFeature ? source.PendingPreparedCommand : null,
            kind == WorkflowInvocationKind.WaitingHost ? source.PendingHostCommand : null,
            kind == WorkflowInvocationKind.ContinuationTarget ? source.PendingContinuationTarget : null);
        return new(effect with { Arguments = effect.Arguments.Clone(),
            ContinuationBinding = FreezeContinuationBinding(binding) }, receipt, attachment,
            FreezeContinuationBinding(binding)!);
    }

    /// <summary>Commit one returned yield and its real target in one journal transaction.
    /// A busy parent retains only a bounded waiter and the immutable source proposal;
    /// it has no target effect, receipt, or intent index until a later safe point.</summary>
    internal WorkflowRun CommitContinuationYield(string sourceId, long expectedRevision,
        string effectId, int turn, WorkflowCommandYield returned, long localElapsedMilliseconds,
        WorkflowCommandPreparationIdentity original, WorkflowContinuationAdmission admission,
        WorkflowCommandDescriptor targetDescriptor,
        Func<WorkflowRun, WorkflowRun, WorkflowContinuationAdmission, string, bool> matches)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(targetDescriptor);
        ArgumentNullException.ThrowIfNull(matches);
        if (localElapsedMilliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(localElapsedMilliseconds));
        var yielded = FreezeContinuationYield(returned);
        var request = admission.Target;
        if (request is null || request.OriginScope != original.OriginScope ||
            request.IntentKey != original.IntentKey ||
            request.ClientIntentSha256 != original.ClientIntentSha256 ||
            request.Origin != original.Origin ||
            targetDescriptor.Id != request.CommandId ||
            targetDescriptor.Version != request.CommandVersion)
            throw new ArgumentException("The resolved continuation target changed the original source identity.");
        request = request with { Arguments = request.Arguments.Clone(),
            HostProvenance = FreezeHostProvenance(request.HostProvenance) };
        BoundedJson(request.Arguments, nameof(request.Arguments));
        Identifier(admission.Stamp, nameof(admission.Stamp), 256);
        var frozenAdmission = admission with { Target = request };
        return AdmissionTransact((connection, transaction) =>
        {
            GuardMutation(connection, transaction, sourceId);
            var prior = FindHostIntent(connection, transaction, request.OriginScope, request.IntentKey);
            if (prior is not null)
            {
                var link = prior.Value.Entry.DependentSource;
                if (link is null || link.RunId != sourceId || link.EffectId != effectId ||
                    link.Turn != turn || prior.Value.Entry.ClientIntentSha256 != request.ClientIntentSha256 ||
                    prior.Value.Entry.Origin != request.Origin ||
                    !SameHostProvenance(prior.Value.Entry.HostProvenance, request.HostProvenance) ||
                    prior.Value.Entry.IntentSha256 != ContinuationIntentSha256(request, link))
                    throw Conflict("The indexed continuation intent belongs to a different original source decision.");
                var replayedSource = Required(connection, transaction, sourceId);
                GuardMutation(connection, transaction, replayedSource);
                var matching = replayedSource.ContinuationFrames?.SingleOrDefault(x =>
                    x.Id == link.FrameId && x.Turn == turn &&
                    x.Invocation.Effect.Id == effectId &&
                    x.Child?.RequestId == prior.Value.Entry.RequestId &&
                    x.Phase is WorkflowCommandFramePhase.AwaitingChild or WorkflowCommandFramePhase.ResumeReady);
                if (matching is null || matching.SourceBaseRevision != expectedRevision ||
                    matching.YieldSha256 != link.YieldSha256 ||
                    matching.YieldSha256 != ContinuationYieldSha256(
                        replayedSource with { Revision = expectedRevision, Effect = matching.Invocation.Effect },
                        matching.Invocation.Effect, yielded, turn))
                    throw Conflict("The original continuation turn was consumed or changed; inspect its exact receipt.");
                return replayedSource;
            }
            RequireContinuationFormat(connection, transaction);
            var source = Expected(connection, transaction, sourceId, expectedRevision);
            GuardMutation(connection, transaction, source);
            var effect = source.Effect;
            if (source.Status != WorkflowStatus.Running || source.CancelRequested ||
                effect?.Id != effectId || effect.State != WorkflowEffectState.Dispatched ||
                effect.ContinuationBinding is null || source.Revision == long.MaxValue)
                throw Conflict("The original resumable effect changed before its yielded turn committed.");
            var existingFrames = source.ContinuationFrames ?? [];
            var resumedTop = existingFrames.LastOrDefault();
            var replacing = resumedTop?.Invocation.Effect.Id == effectId &&
                resumedTop.Phase == WorkflowCommandFramePhase.Resuming &&
                turn == resumedTop.Turn + 1;
            if (existingFrames.Count - (replacing ? 1 : 0) >= 8 || turn < 1 ||
                existingFrames.Any(x => x.CancellationRequested) ||
                (replacing && resumedTop!.CancellationRequested) ||
                (!replacing && existingFrames.Any(x => x.Invocation.Effect.Id == effectId)))
                throw Conflict("The bounded continuation stack or original turn changed.");
            var yieldSha = ContinuationYieldSha256(source, effect, yielded, turn);
            var target = admission.Route == WorkflowContinuationRoute.SameRun
                ? source : Required(connection, transaction, request.RunId);
            GuardMutation(connection, transaction, target);
            if (target.Id != request.RunId || target.Revision != request.ExpectedRunRevision ||
                !matches(source, target, frozenAdmission, yieldSha))
                throw Conflict("The captured continuation admission changed before acceptance.");
            var previousAccounting = source.ContinuationAccounting;
            var rootReserved = previousAccounting?.RootReservedMilliseconds ?? effect.ReservedExecutionMilliseconds;
            var baseActive = previousAccounting?.BaseActiveMilliseconds ??
                source.ActiveMilliseconds - rootReserved;
            var spent = checked((previousAccounting?.SpentMilliseconds ?? 0) +
                Math.Max(1, localElapsedMilliseconds));
            var consumedAllowance = replacing
                ? (resumedTop!.InterruptedResumeCharged ? 0 :
                    resumedTop.Yield.ResumeMaximumMilliseconds) +
                    resumedTop.Yield.RecoveryMaximumMilliseconds -
                    resumedTop.RecoveryUsedMilliseconds
                : 0;
            var allowance = checked((previousAccounting?.AllowanceMilliseconds ?? 0) -
                consumedAllowance +
                yielded.ResumeMaximumMilliseconds + yielded.RecoveryMaximumMilliseconds);
            if (rootReserved < 1 || spent + allowance > rootReserved ||
                spent - (existingFrames.LastOrDefault()?.SpentAtStartMilliseconds ?? 0) >
                    effect.ReservedExecutionMilliseconds ||
                source.Steps > source.Submission.EffectiveStepLimit - 2)
                throw Conflict("The original continuation has insufficient inclusive time or step budget.");
            var account = new WorkflowContinuationAccounting(baseActive, rootReserved,
                spent, 0, allowance, previousAccounting?.ChargeSequence ?? 0);
            var frameId = Guid.NewGuid().ToString("N");
            var dependent = new WorkflowContinuationDependentSource(source.Id, effect.Id,
                frameId, turn, yieldSha);
            var binding = CaptureInvocation(source, effect);
            var initialFrame = new WorkflowCommandFrame(1, frameId, turn, source.Revision,
                yieldSha, binding, yielded, original, admission.Route, target.Id, null,
                spent, effect.ReservedExecutionMilliseconds, WorkflowCommandFramePhase.HeldForParent);
            var sourceFrames = replacing
                ? existingFrames.Take(existingFrames.Count - 1).Append(initialFrame).ToArray()
                : existingFrames.Append(initialFrame).ToArray();
            var sourceCandidate = source with { ContinuationFrames = sourceFrames,
                ContinuationAccounting = account, Steps = checked(source.Steps + 1) };
            if (admission.Route == WorkflowContinuationRoute.ParentHost)
            {
                if (source.Submission.ParentRunId != target.Id || source.Id == target.Id ||
                    target.IsTerminal || target.CancelRequested ||
                    !target.WaitingForRunIds.Contains(source.Id, StringComparer.Ordinal))
                    throw Conflict("The real waiting parent no longer owns this source worker.");
                if (!ParentContinuationSafe(target))
                {
                    var waiters = target.ContinuationWaiters ?? [];
                    if (waiters.Count >= Math.Min(8, target.WaitingForRunIds.Count) ||
                        waiters.Any(x => x.SourceRunId == source.Id && x.SourceEffectId == effect.Id))
                        throw Conflict("The parent continuation waiter bound is exhausted or duplicated.");
                    var waiter = new WorkflowContinuationWaiter(source.Id, effect.Id,
                        frameId, turn, yieldSha, checked(target.Revision + 1));
                    var heldParent = target with { ContinuationWaiters = [.. waiters, waiter] };
                    sourceCandidate = sourceCandidate with { Status = WorkflowStatus.Waiting,
                        WaitingReason = "Waiting for the original parent command safe point." };
                    CheckContinuationRunHeadroom(sourceCandidate);
                    CheckContinuationRunHeadroom(heldParent);
                    Save(connection, transaction, heldParent, "continuation.waiter");
                    return Save(connection, transaction, sourceCandidate, "continuation.held");
                }
            }
            var cap = Math.Min(targetDescriptor.TimeoutSeconds * 1000L,
                rootReserved - spent - allowance);
            if (admission.Route == WorkflowContinuationRoute.ParentHost)
                cap = Math.Min(cap, target.Submission.ActiveTimeLimitSeconds * 1000L -
                    target.ActiveMilliseconds - HostContinuationMilliseconds);
            if (cap < 1 || cap > 3_600_000)
                throw Conflict("The target cannot retain the original continuation window.");
            var effectIdNew = Guid.NewGuid().ToString("N");
            var requestId = Guid.NewGuid().ToString("N");
            var digest = ContinuationIntentSha256(request, dependent);
            var entry = new WorkflowHostCommandEntry(requestId, request.OriginScope,
                request.Origin, request.IntentKey, request.ClientIntentSha256, digest,
                effectIdNew, checked(target.Revision + 1), DateTimeOffset.UtcNow)
            { HostProvenance = request.HostProvenance?.Clone(), DependentSource = dependent };
            var pending = new WorkflowPendingContinuationTarget(requestId, effectIdNew,
                dependent, admission.Route, admission.Stamp, (int)cap);
            var child = new WorkflowReceiptRef(target.Id, requestId, effectIdNew, digest);
            sourceFrames[^1] = initialFrame with { Child = child,
                Phase = WorkflowCommandFramePhase.AwaitingChild };
            sourceCandidate = sourceCandidate with { ContinuationFrames = sourceFrames,
                Status = admission.Route == WorkflowContinuationRoute.SameRun
                    ? WorkflowStatus.Running : WorkflowStatus.Waiting,
                WaitingReason = admission.Route == WorkflowContinuationRoute.SameRun
                    ? null : "Waiting for the original parent command receipt." };
            var targetCandidate = target with
            {
                HostCommands = [.. HostEntries(target), entry],
                PendingContinuationTarget = pending,
                Effect = new(effectIdNew, targetDescriptor.Id, targetDescriptor.Version,
                    request.Arguments.Clone(), targetDescriptor.ReplayPolicy,
                    WorkflowEffectState.Prepared),
                Status = admission.Route == WorkflowContinuationRoute.SameRun
                    ? WorkflowStatus.Running : WorkflowStatus.Queued,
                WaitingReason = null,
                Steps = admission.Route == WorkflowContinuationRoute.SameRun
                    ? sourceCandidate.Steps : checked(target.Steps + 1)
            };
            if (admission.Route == WorkflowContinuationRoute.ParentHost)
                targetCandidate = targetCandidate with { PendingHostCommand =
                    new(requestId, effectIdNew, request.Origin, admission.Stamp,
                        target.Signal, target.WaitingReason, target.Error,
                        Freeze(target.WaitingForRunIds)) };
            else
                sourceCandidate = sourceCandidate with { Effect = targetCandidate.Effect,
                    HostCommands = targetCandidate.HostCommands,
                    PendingContinuationTarget = pending };
            if (admission.Route == WorkflowContinuationRoute.ParentHost)
                sourceCandidate = sourceCandidate with { ContinuationAccounting = account with
                    { OutstandingMilliseconds = cap, ChargeSequence = account.ChargeSequence + 1 } };
            CheckContinuationRunHeadroom(sourceCandidate);
            if (admission.Route == WorkflowContinuationRoute.ParentHost)
                CheckContinuationRunHeadroom(targetCandidate);
            Append(connection, transaction, targetCandidate, CerebralEventTypes.ToolCall,
                new(EventActorKind.Service, "cerebral.engine"), [],
                new(ModelInclusion.Required, HumanVisibility.Activity),
                new(EventSourceKind.Service, "cerebral.engine"),
                Element(new { callId = effectIdNew, hostRequestId = requestId,
                    request.IntentKey, intentSha256 = digest, targetDescriptor.Id,
                    targetDescriptor.Version, arguments = request.Arguments }));
            WorkflowRun savedSource;
            if (admission.Route == WorkflowContinuationRoute.SameRun)
                savedSource = Save(connection, transaction, sourceCandidate, "continuation.accepted");
            else
            {
                Save(connection, transaction, targetCandidate, "continuation.target.accepted");
                savedSource = Save(connection, transaction, sourceCandidate, "continuation.accepted");
            }
            InsertContinuationIntentIndex(connection, transaction, target.Id, entry);
            return savedSource;
        });
    }

    /// <summary>A returned Yield is durable even when its proposed target was positively
    /// unavailable before admission. It has no target effect, intent index, or receipt.</summary>
    internal WorkflowRun CommitUnadmittedContinuationYield(string sourceId, long expectedRevision,
        string effectId, int turn, WorkflowCommandYield returned, long localElapsedMilliseconds,
        WorkflowCommandPreparationIdentity? original, string code)
    {
        Text(code, nameof(code), 128, required: true);
        if (localElapsedMilliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(localElapsedMilliseconds));
        var yielded = FreezeContinuationYield(returned);
        return AdmissionTransact((connection, transaction) =>
        {
            RequireContinuationFormat(connection, transaction);
            var source = Expected(connection, transaction, sourceId, expectedRevision);
            GuardMutation(connection, transaction, source);
            var effect = source.Effect;
            if (source.Status != WorkflowStatus.Running || source.CancelRequested ||
                effect?.Id != effectId || effect.State != WorkflowEffectState.Dispatched ||
                effect.ContinuationBinding is null || source.Revision == long.MaxValue)
                throw Conflict("The original yielded effect changed before its unadmitted decision committed.");
            var priorFrames = source.ContinuationFrames ?? [];
            var previous = priorFrames.LastOrDefault();
            var replacing = previous?.Invocation.Effect.Id == effectId &&
                previous.Phase == WorkflowCommandFramePhase.Resuming && turn == previous.Turn + 1;
            var scopedCancellation = source.PendingPreparedCommand is
                { CancellationRequested: true } prepared &&
                HostEntries(source).Any(x => x.RequestId == prepared.RequestId &&
                    x.EffectId == prepared.EffectId && x.SourceDecisionSha256 is not null &&
                    x.CancellationRequested &&
                    (x.Outcome is null or WorkflowEffectState.Unknown) &&
                    priorFrames.FirstOrDefault()?.Invocation.Receipt?.IntentSha256 == x.IntentSha256) &&
                priorFrames.FirstOrDefault() is { } root &&
                root.Invocation.Attachment.Kind == WorkflowInvocationKind.PreparedFeature &&
                root.Invocation.Attachment.Prepared is { } frozenPrepared &&
                (frozenPrepared with { CancellationRequested = false }) ==
                    (prepared with { CancellationRequested = false }) &&
                root.Invocation.Receipt is { } receipt &&
                receipt.RunId == source.Id && receipt.RequestId == prepared.RequestId &&
                receipt.EffectId == prepared.EffectId &&
                root.Invocation.Effect.Id == prepared.EffectId &&
                priorFrames.All(x => x.CancellationRequested);
            scopedCancellation |= IsScopedInitialContinuationCancellation(source, priorFrames);
            if (turn < 1 || priorFrames.Count - (replacing ? 1 : 0) >= 8 ||
                priorFrames.Any(x => x.CancellationRequested) && !scopedCancellation ||
                (replacing && previous!.CancellationRequested && !scopedCancellation) ||
                (!replacing && priorFrames.Any(x => x.Invocation.Effect.Id == effectId)))
                throw Conflict("The bounded continuation turn changed.");
            var account = source.ContinuationAccounting;
            var reserved = account?.RootReservedMilliseconds ?? effect.ReservedExecutionMilliseconds;
            var spent = checked((account?.SpentMilliseconds ?? 0) +
                Math.Max(1, localElapsedMilliseconds));
            var releasedAllowance = replacing
                ? (previous!.InterruptedResumeCharged ? 0 :
                    previous.Yield.ResumeMaximumMilliseconds) +
                    previous.Yield.RecoveryMaximumMilliseconds -
                    previous.RecoveryUsedMilliseconds
                : 0;
            var allowance = checked((account?.AllowanceMilliseconds ?? 0) - releasedAllowance +
                yielded.ResumeMaximumMilliseconds + yielded.RecoveryMaximumMilliseconds);
            var stepExhausted = source.Steps > source.Submission.EffectiveStepLimit - 2;
            var exhausted = spent + allowance > reserved || stepExhausted;
            if (reserved < 1 || allowance < 0 || exhausted && !scopedCancellation)
                throw Conflict("The original yielded decision has insufficient continuation headroom.");
            var binding = scopedCancellation && replacing
                ? previous!.Invocation : CaptureInvocation(source, effect);
            var frame = new WorkflowCommandFrame(1, Guid.NewGuid().ToString("N"), turn,
                source.Revision, ContinuationYieldSha256(source, effect, yielded, turn),
                binding, yielded, original, WorkflowContinuationRoute.SameRun, source.Id,
                null, spent, effect.ReservedExecutionMilliseconds,
                 WorkflowCommandFramePhase.ResumeReady,
                 scopedCancellation ? "cancelled-before-admission" : code,
                 CancellationRequested: scopedCancellation);
            var frames = replacing
                ? priorFrames.Take(priorFrames.Count - 1).Append(frame).ToArray()
                : priorFrames.Append(frame).ToArray();
            var changed = source with { ContinuationFrames = frames,
                ContinuationAccounting = new(account?.BaseActiveMilliseconds ??
                    source.ActiveMilliseconds - reserved, reserved, spent, 0, allowance,
                     account?.ChargeSequence ?? 0),
                Status = scopedCancellation && exhausted ? WorkflowStatus.Waiting : WorkflowStatus.Queued,
                WaitingReason = scopedCancellation && exhausted ?
                    "The original inclusive continuation window or step limit was exhausted." : null,
                Steps = stepExhausted && scopedCancellation ? source.Steps :
                    checked(source.Steps + 1) };
            CheckContinuationRunHeadroom(changed);
            return Save(connection, transaction, changed, "continuation.unadmitted");
        });
    }

    private static bool IsScopedInitialContinuationCancellation(WorkflowRun source,
        IReadOnlyList<WorkflowCommandFrame> frames)
    {
        var marker = source.Submission.InitialHostOperation;
        var root = frames.FirstOrDefault();
        var entry = marker is null ? null : HostEntries(source).SingleOrDefault(x =>
            x.RequestId == marker.HostRequestId && x.EffectId == marker.EffectId);
        var receipt = root?.Invocation.Receipt;
        return marker is not null && root is not null &&
            root.Invocation.Attachment.Kind == WorkflowInvocationKind.InitialHost &&
            root.Invocation.Effect.Id == marker.EffectId &&
            Serialize(root.Invocation.Effect.ContinuationBinding) ==
                Serialize(root.Invocation.OriginalBinding) &&
            receipt is not null && receipt.RunId == source.Id &&
            receipt.RequestId == marker.HostRequestId &&
            receipt.EffectId == marker.EffectId &&
            entry is { CancellationRequested: true } &&
            entry.IntentSha256 == receipt.IntentSha256 &&
            entry.Outcome is null or WorkflowEffectState.Unknown &&
            frames.All(x => x.CancellationRequested);
    }

    /// <summary>An owner may cancel after the actual handler returned a legal Yield but
    /// before that source decision reached SQLite. Only the exact one-revision owner cancel
    /// may close the returned canonical turn; no provider or child is replayed.</summary>
    internal WorkflowRun CommitCancelledReturnedContinuationYield(WorkflowRun original,
        int turn, WorkflowCommandYield returned, long localElapsedMilliseconds,
        WorkflowCommandPreparationIdentity? identity) =>
        AdmissionTransact((connection, transaction) =>
        {
            ArgumentNullException.ThrowIfNull(original);
            if (original.Revision == long.MaxValue || localElapsedMilliseconds < 0)
                throw Conflict("The original returned turn cannot be fenced after cancellation.");
            var yielded = FreezeContinuationYield(returned);
            var current = Required(connection, transaction, original.Id);
            GuardMutation(connection, transaction, current);
            var normalized = current with { Revision = original.Revision,
                UpdatedAt = original.UpdatedAt,
                CancelRequested = original.CancelRequested,
                Status = original.Status, WaitingReason = original.WaitingReason };
            if (current.Revision != original.Revision + 1 ||
                !current.CancelRequested || current.Status != WorkflowStatus.Cancelling ||
                current.Effect is null || original.Effect is null ||
                current.Effect.Id != original.Effect.Id ||
                current.Effect.State != WorkflowEffectState.Dispatched ||
                current.Effect.ContinuationBinding is null ||
                Serialize(normalized) != Serialize(original))
                throw Conflict("The original source changed beyond its exact owner cancellation.");
            var effect = current.Effect;
            var previousFrames = current.ContinuationFrames ?? [];
            var top = previousFrames.LastOrDefault();
            var replacing = top?.Invocation.Effect.Id == effect.Id &&
                top.Phase == WorkflowCommandFramePhase.Resuming && turn == top.Turn + 1;
            if (turn < 1 || previousFrames.Count - (replacing ? 1 : 0) >= 8 ||
                !replacing && previousFrames.Any(x => x.Invocation.Effect.Id == effect.Id))
                throw Conflict("The cancelled source turn cannot replace another original frame.");
            var previousAccount = current.ContinuationAccounting;
            var reserved = previousAccount?.RootReservedMilliseconds ??
                effect.ReservedExecutionMilliseconds;
            var baseActive = previousAccount?.BaseActiveMilliseconds ??
                current.ActiveMilliseconds - reserved;
            var spent = checked((previousAccount?.SpentMilliseconds ?? 0) +
                Math.Max(1, localElapsedMilliseconds));
            var account = new WorkflowContinuationAccounting(baseActive, reserved,
                spent, 0, previousAccount?.AllowanceMilliseconds ?? 0,
                previousAccount?.ChargeSequence ?? 0);
            var frame = new WorkflowCommandFrame(1, Guid.NewGuid().ToString("N"),
                turn, original.Revision,
                ContinuationYieldSha256(original, original.Effect!, yielded, turn),
                CaptureInvocation(current, effect), yielded, identity,
                WorkflowContinuationRoute.SameRun, current.Id, null,
                spent, effect.ReservedExecutionMilliseconds,
                WorkflowCommandFramePhase.ResumeReady, "cancelled-before-admission",
                CancellationRequested: true);
            var frames = replacing
                ? previousFrames.Take(previousFrames.Count - 1).Append(frame).ToArray()
                : previousFrames.Append(frame).ToArray();
            var cancelled = FinalizeCleanCancelledContinuationSourceInTransaction(
                connection, transaction,
                current with { ContinuationAccounting = account }, frames, account);
            CheckContinuationRunHeadroom(cancelled);
            return Save(connection, transaction, cancelled,
                "continuation.returned-yield.cancelled-before-admission");
        });

    /// <summary>A scoped original receipt can win while a nested handler is returning its
    /// canonical Yield. Retain that exact returned turn as an unadmitted child decision;
    /// only cancellation control is allowed to differ from the callback's source snapshot.</summary>
    internal WorkflowRun CommitScopedCancelledReturnedContinuationYield(WorkflowRun original,
        int turn, WorkflowCommandYield returned, long localElapsedMilliseconds,
        WorkflowCommandPreparationIdentity? identity) =>
        AdmissionTransact((connection, transaction) =>
        {
            ArgumentNullException.ThrowIfNull(original);
            if (original.Revision == long.MaxValue || original.Effect is null ||
                localElapsedMilliseconds < 0)
                throw Conflict("The original returned turn cannot be fenced after scoped cancellation.");
            var yielded = FreezeContinuationYield(returned);
            var current = Required(connection, transaction, original.Id);
            GuardMutation(connection, transaction, current);
            var pending = current.PendingPreparedCommand;
            var originalPending = original.PendingPreparedCommand;
            var originalInitial = original.Submission.InitialHostOperation;
            var currentInitial = current.Submission.InitialHostOperation;
            var initialRace = originalPending is null && pending is null &&
                originalInitial is not null &&
                Serialize(currentInitial) == Serialize(originalInitial) &&
                (original.ContinuationFrames?.FirstOrDefault()?.Invocation.Attachment.Kind ==
                    WorkflowInvocationKind.InitialHost ||
                 (original.ContinuationFrames is null or { Count: 0 }) &&
                     original.Effect.Id == originalInitial.EffectId);
            var originalFrames = original.ContinuationFrames?.ToArray() ?? [];
            var currentFrames = current.ContinuationFrames?.ToArray() ?? [];
            var originalRequestId = initialRace ? originalInitial!.HostRequestId :
                originalPending?.RequestId;
            var originalEffectId = initialRace ? originalInitial!.EffectId :
                originalPending?.EffectId;
            var originalEntry = originalRequestId is null ? null : HostEntries(original)
                .SingleOrDefault(x => x.RequestId == originalRequestId &&
                    x.EffectId == originalEffectId);
            var currentEntry = originalRequestId is null ? null : HostEntries(current)
                .SingleOrDefault(x => x.RequestId == originalRequestId &&
                    x.EffectId == originalEffectId);
            if (current.Revision != original.Revision + 1 ||
                current.CancelRequested || original.CancelRequested ||
                current.Status != original.Status || current.Status != WorkflowStatus.Running ||
                current.Effect?.Id != original.Effect.Id ||
                current.Effect.State != WorkflowEffectState.Dispatched ||
                current.Effect.ContinuationBinding is null ||
                (!initialRace && (pending is not { CancellationRequested: true } ||
                    originalPending is null ||
                    (pending with { CancellationRequested = false }) != originalPending)) ||
                originalEntry is null || currentEntry is not { CancellationRequested: true } ||
                Serialize(currentEntry with { CancellationRequested = false }) !=
                    Serialize(originalEntry) ||
                (originalFrames.Length == 0 &&
                    original.Effect.Id != originalEffectId) ||
                currentFrames.Length != originalFrames.Length ||
                currentFrames.Any(x => !x.CancellationRequested) ||
                (currentFrames.Length > 0 &&
                    (currentFrames[0].Invocation.Effect.Id != originalEffectId ||
                     initialRace && currentFrames[0].Invocation.Attachment.Kind !=
                         WorkflowInvocationKind.InitialHost)))
                throw Conflict("The original source changed beyond its exact scoped cancellation.");
            var currentTarget = current.PendingContinuationTarget;
            var originalTarget = original.PendingContinuationTarget;
            if (currentTarget is not null &&
                (originalTarget is null || !currentTarget.CancellationRequested ||
                 (currentTarget with { CancellationRequested = false }) != originalTarget ||
                 HostEntries(current).SingleOrDefault(x =>
                     x.RequestId == currentTarget.RequestId &&
                     x.EffectId == currentTarget.EffectId &&
                     x.DependentSource == currentTarget.Source) is not
                         { CancellationRequested: true }))
                throw Conflict("A separate linked target changed after scoped cancellation.");
            var normalizedEntries = HostEntries(current).Select(x =>
                (x.RequestId == originalRequestId &&
                    x.EffectId == originalEffectId) ||
                (currentTarget is not null && x.RequestId == currentTarget.RequestId &&
                    x.EffectId == currentTarget.EffectId)
                    ? x with { CancellationRequested = false } : x).ToArray();
            var normalized = current with
            {
                Revision = original.Revision, UpdatedAt = original.UpdatedAt,
                HostCommands = normalizedEntries,
                PendingPreparedCommand = pending is null ? null :
                    pending with { CancellationRequested = false },
                PendingContinuationTarget = currentTarget is null ? null :
                    currentTarget with { CancellationRequested = false },
                ContinuationFrames = original.ContinuationFrames is null ? null :
                    currentFrames.Select((x, index) => x with
                    { CancellationRequested = originalFrames[index].CancellationRequested }).ToArray()
            };
            if (Serialize(normalized) != Serialize(original))
                throw Conflict("A separate source or target decision changed after scoped cancellation.");
            var effect = current.Effect;
            var previous = currentFrames.LastOrDefault();
            var replacing = previous?.Invocation.Effect.Id == effect.Id &&
                previous.Phase == WorkflowCommandFramePhase.Resuming &&
                turn == previous.Turn + 1;
            if (turn < 1 || currentFrames.Length - (replacing ? 1 : 0) >= 8 ||
                (!replacing && currentFrames.Any(x => x.Invocation.Effect.Id == effect.Id)))
                throw Conflict("The returned turn cannot replace another original frame.");
            var account = current.ContinuationAccounting;
            var reserved = account?.RootReservedMilliseconds ?? effect.ReservedExecutionMilliseconds;
            var spent = checked((account?.SpentMilliseconds ?? 0) +
                Math.Max(1, localElapsedMilliseconds));
            var releasedAllowance = replacing
                ? (previous!.InterruptedResumeCharged ? 0 :
                    previous.Yield.ResumeMaximumMilliseconds) +
                    previous.Yield.RecoveryMaximumMilliseconds - previous.RecoveryUsedMilliseconds
                : 0;
            var allowance = checked((account?.AllowanceMilliseconds ?? 0) - releasedAllowance +
                yielded.ResumeMaximumMilliseconds + yielded.RecoveryMaximumMilliseconds);
            if (reserved < 1 || allowance < 0)
                throw Conflict("The returned turn lost its original continuation account.");
            var frame = new WorkflowCommandFrame(1, Guid.NewGuid().ToString("N"), turn,
                original.Revision,
                ContinuationYieldSha256(original, original.Effect, yielded, turn),
                replacing ? previous!.Invocation : CaptureInvocation(original, original.Effect),
                yielded, identity, WorkflowContinuationRoute.SameRun, current.Id,
                null, spent, effect.ReservedExecutionMilliseconds,
                WorkflowCommandFramePhase.ResumeReady, "cancelled-before-admission",
                CancellationRequested: true);
            var frames = replacing
                ? currentFrames.Take(currentFrames.Length - 1).Append(frame).ToArray()
                : currentFrames.Append(frame).ToArray();
            var stepExhausted = current.Steps > current.Submission.EffectiveStepLimit - 2;
            var exhausted = spent + allowance > reserved || stepExhausted;
            var changed = current with { ContinuationFrames = frames,
                ContinuationAccounting = new(account?.BaseActiveMilliseconds ??
                    current.ActiveMilliseconds - reserved, reserved, spent, 0, allowance,
                    account?.ChargeSequence ?? 0),
                Status = exhausted ? WorkflowStatus.Waiting : WorkflowStatus.Queued,
                WaitingReason = exhausted ?
                    "The original inclusive continuation window or step limit was exhausted." : null,
                Steps = stepExhausted ? current.Steps : checked(current.Steps + 1) };
            CheckContinuationRunHeadroom(changed);
            return Save(connection, transaction, changed,
                "continuation.returned-yield.scoped-cancelled-before-admission");
        });

    private static bool ParentContinuationSafe(WorkflowRun parent) =>
        parent.Status == WorkflowStatus.Waiting && parent.PendingHostCommand is null &&
        parent.PendingContinuationTarget is null && parent.Questions is null &&
        parent.LocalChildQuestionRelay is null &&
        parent.OwnerMessages.All(x => x.Outcome is not null) &&
        parent.PreparedInterventions?.Any(x => !x.Consumed) != true &&
        parent.Effect?.State is not (WorkflowEffectState.Prepared or
            WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown);

    internal WorkflowRun DeferContinuationReview(string parentId, long expectedRevision,
        string reason) => AdmissionTransact((connection, transaction) =>
    {
        var parent = Expected(connection, transaction, parentId, expectedRevision);
        GuardMutation(connection, transaction, parent);
        if (parent.Status != WorkflowStatus.Running || !parent.ContinuationReviewRequested)
            throw Conflict("The parent continuation review claim changed.");
        Text(reason, nameof(reason), 512, required: true);
        return Save(connection, transaction, parent with { Status = WorkflowStatus.Waiting,
            ContinuationReviewRequested = false, WaitingReason = reason },
            "continuation.review.deferred");
    });

    internal WorkflowRun PromoteQueuedParentContinuation(string parentId, long expectedRevision,
        WorkflowContinuationAdmission admission, WorkflowCommandDescriptor descriptor,
        Func<WorkflowRun, WorkflowRun, WorkflowContinuationAdmission, string, bool> matches)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(matches);
        var request = admission.Target with { Arguments = admission.Target.Arguments.Clone(),
            HostProvenance = FreezeHostProvenance(admission.Target.HostProvenance) };
        var frozen = admission with { Target = request };
        return AdmissionTransact((connection, transaction) =>
        {
            var parent = Expected(connection, transaction, parentId, expectedRevision);
            GuardMutation(connection, transaction, parent);
            var waiter = parent.ContinuationWaiters?.FirstOrDefault();
            if (parent.Status != WorkflowStatus.Running || !parent.ContinuationReviewRequested ||
                waiter is null || parent.CancelRequested || parent.Questions is not null ||
                parent.LocalChildQuestionRelay is not null ||
                parent.OwnerMessages.Any(x => x.Outcome is null) ||
                parent.PendingHostCommand is not null || parent.PendingContinuationTarget is not null ||
                parent.Effect?.State is WorkflowEffectState.Prepared or
                    WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown ||
                request.RunId != parent.Id || request.ExpectedRunRevision != parent.Revision ||
                request.CommandId != descriptor.Id || request.CommandVersion != descriptor.Version)
                throw Conflict("The parent safe point or original queued turn changed.");
            var source = Required(connection, transaction, waiter.SourceRunId);
            GuardMutation(connection, transaction, source);
            var frames = source.ContinuationFrames?.ToArray() ?? [];
            var position = Array.FindIndex(frames, x => x.Id == waiter.FrameId &&
                x.Invocation.Effect.Id == waiter.SourceEffectId && x.Turn == waiter.Turn &&
                x.YieldSha256 == waiter.YieldSha256 &&
                x.Phase == WorkflowCommandFramePhase.HeldForParent && x.Child is null);
            if (source.Status != WorkflowStatus.Waiting || source.CancelRequested ||
                source.Submission.ParentRunId != parent.Id || position < 0 ||
                !parent.WaitingForRunIds.Contains(source.Id, StringComparer.Ordinal) ||
                frames[position].Identity is not { } identity ||
                request.OriginScope != identity.OriginScope ||
                request.IntentKey != identity.IntentKey ||
                request.ClientIntentSha256 != identity.ClientIntentSha256 ||
                request.Origin != identity.Origin ||
                !matches(source, parent, frozen, waiter.YieldSha256))
                throw Conflict("The queued source no longer matches its original parent admission.");
            if (FindHostIntent(connection, transaction, request.OriginScope, request.IntentKey) is not null)
                throw Conflict("The queued source intent already has an original target.");
            RequireContinuationFormat(connection, transaction);
            var accounting = source.ContinuationAccounting ??
                throw Conflict("The source's original inclusive reservation is missing.");
            var cap = Math.Min(descriptor.TimeoutSeconds * 1000L,
                Math.Min(accounting.RootReservedMilliseconds - accounting.SpentMilliseconds -
                    accounting.AllowanceMilliseconds,
                    parent.Submission.ActiveTimeLimitSeconds * 1000L - parent.ActiveMilliseconds -
                    HostContinuationMilliseconds));
            if (cap < 1 || cap > 3_600_000 || parent.Steps > parent.Submission.EffectiveStepLimit - 3)
                throw Conflict("The original queued parent or source has insufficient time or steps.");
            var dependent = new WorkflowContinuationDependentSource(source.Id,
                waiter.SourceEffectId, waiter.FrameId, waiter.Turn, waiter.YieldSha256);
            var effectId = Guid.NewGuid().ToString("N");
            var requestId = Guid.NewGuid().ToString("N");
            var digest = ContinuationIntentSha256(request, dependent);
            var entry = new WorkflowHostCommandEntry(requestId, request.OriginScope,
                request.Origin, request.IntentKey, request.ClientIntentSha256, digest,
                effectId, checked(parent.Revision + 1), DateTimeOffset.UtcNow)
            { HostProvenance = request.HostProvenance?.Clone(), DependentSource = dependent };
            var pending = new WorkflowPendingContinuationTarget(requestId, effectId, dependent,
                WorkflowContinuationRoute.ParentHost, admission.Stamp, (int)cap);
            var child = new WorkflowReceiptRef(parent.Id, requestId, effectId, digest);
            frames[position] = frames[position] with { Child = child,
                Phase = WorkflowCommandFramePhase.AwaitingChild };
            var savedSource = source with { ContinuationFrames = frames,
                ContinuationAccounting = accounting with
                { OutstandingMilliseconds = cap, ChargeSequence = accounting.ChargeSequence + 1 },
                WaitingReason = "Waiting for the original parent command receipt." };
            var rest = parent.ContinuationWaiters!.Skip(1).ToArray();
            var candidate = parent with { Status = WorkflowStatus.Queued,
                ContinuationReviewRequested = false,
                ContinuationWaiters = rest.Length == 0 ? null : rest,
                HostCommands = [.. HostEntries(parent), entry],
                PendingContinuationTarget = pending,
                PendingHostCommand = new(requestId, effectId, request.Origin,
                    admission.Stamp, parent.Signal, parent.WaitingReason, parent.Error,
                    Freeze(parent.WaitingForRunIds)),
                Effect = new(effectId, descriptor.Id, descriptor.Version,
                    request.Arguments.Clone(), descriptor.ReplayPolicy, WorkflowEffectState.Prepared),
                Steps = checked(parent.Steps + 1), WaitingReason = null };
            CheckContinuationRunHeadroom(savedSource);
            CheckContinuationRunHeadroom(candidate);
            Append(connection, transaction, candidate, CerebralEventTypes.ToolCall,
                new(EventActorKind.Service, "cerebral.engine"), [],
                new(ModelInclusion.Required, HumanVisibility.Activity),
                new(EventSourceKind.Service, "cerebral.engine"),
                Element(new { callId = effectId, hostRequestId = requestId,
                    request.IntentKey, intentSha256 = digest, descriptor.Id,
                    descriptor.Version, arguments = request.Arguments }));
            Save(connection, transaction, savedSource, "continuation.waiter.promoted");
            var savedParent = Save(connection, transaction, candidate, "continuation.parent.accepted");
            InsertContinuationIntentIndex(connection, transaction, savedParent.Id, entry);
            return savedParent;
        });
    }

    private static void CheckContinuationRunHeadroom(WorkflowRun run)
    {
        ValidateHostEntries(run, reserveSettlement: true);
        if (Encoding.UTF8.GetByteCount(Serialize(run)) > MaximumRunBytes - MaximumOutcomeExpansionBytes)
            throw Conflict("The accepted continuation cannot retain its original outcome headroom.");
    }

    private static void InsertContinuationIntentIndex(SqliteConnection connection,
        SqliteTransaction transaction, string targetRunId, WorkflowHostCommandEntry entry)
    {
        using var index = EventJournal.Command(connection, transaction, """
            INSERT INTO workflow_host_intents(origin_scope,intent_key,client_sha256,run_id,request_id,effect_id)
            VALUES($scope,$intent,$digest,$run,$request,$effect);
            """);
        index.Parameters.AddWithValue("$scope", entry.OriginScope);
        index.Parameters.AddWithValue("$intent", entry.IntentKey);
        index.Parameters.AddWithValue("$digest", entry.ClientIntentSha256);
        index.Parameters.AddWithValue("$run", targetRunId);
        index.Parameters.AddWithValue("$request", entry.RequestId);
        index.Parameters.AddWithValue("$effect", entry.EffectId);
        index.ExecuteNonQuery();
    }

    /// <summary>Dispatch an actual continuation target without charging a same-run child
    /// a second run reservation. A parent target reserves its own run normally; the source
    /// already holds the inclusive root reservation.</summary>
    internal WorkflowRun DispatchContinuationTarget(string targetRunId, long expectedRevision,
        string effectId, string? failureBudgetKey, WorkflowCommandOriginalBinding? binding,
        Func<WorkflowRun, WorkflowRun, WorkflowCommandFrame, bool> matches)
    {
        ArgumentNullException.ThrowIfNull(matches);
        var frozenBinding = FreezeContinuationBinding(binding);
        return AdmissionTransact((connection, transaction) =>
        {
            var target = Expected(connection, transaction, targetRunId, expectedRevision);
            GuardMutation(connection, transaction, target);
            var pending = target.PendingContinuationTarget ??
                throw Conflict("The continuation target marker is missing.");
            if (target.Status != WorkflowStatus.Running || target.CancelRequested ||
                pending.CancellationRequested || target.Effect?.Id != effectId ||
                target.Effect.State != WorkflowEffectState.Prepared || pending.EffectId != effectId)
                throw Conflict("The original continuation target is no longer Prepared.");
            var source = pending.Source.RunId == target.Id
                ? target : Required(connection, transaction, pending.Source.RunId);
            GuardMutation(connection, transaction, source);
            var frame = source.ContinuationFrames?.SingleOrDefault(x =>
                x.Id == pending.Source.FrameId && x.Turn == pending.Source.Turn &&
                x.YieldSha256 == pending.Source.YieldSha256 &&
                x.Invocation.Effect.Id == pending.Source.EffectId &&
                x.Child?.RunId == target.Id && x.Child.EffectId == effectId);
            var entry = HostEntries(target).SingleOrDefault(x => x.RequestId == pending.RequestId);
            if (frame is null || frame.Phase != WorkflowCommandFramePhase.AwaitingChild ||
                source.ContinuationFrames?.Any(x => x.CancellationRequested) == true ||
                entry?.EffectId != effectId || entry.DependentSource != pending.Source ||
                entry.Outcome is not null || source.CancelRequested ||
                source.ContinuationAccounting is null ||
                (pending.Route == WorkflowContinuationRoute.ParentHost &&
                 (target.PendingHostCommand?.EffectId != effectId ||
                  !target.WaitingForRunIds.Contains(source.Id, StringComparer.Ordinal))) ||
                !matches(source, target, frame))
                throw Conflict("The original source frame, parent barrier, or captured admission changed.");
            var reservation = pending.MaximumExecutionMilliseconds;
            var remaining = target.Submission.ActiveTimeLimitSeconds * 1000L - target.ActiveMilliseconds;
            if (reservation is < 1 or > 3_600_000 ||
                (pending.Route == WorkflowContinuationRoute.ParentHost &&
                 remaining - reservation < HostContinuationMilliseconds))
                throw Conflict("The original target execution window is unavailable.");
            WorkflowPreparedInterventionRecord? consumedPermit = null;
            if (failureBudgetKey is not null)
            {
                Identifier(failureBudgetKey, nameof(failureBudgetKey));
                if (!target.Submission.FailureLimits.TryGetValue(failureBudgetKey, out var limit))
                    throw Conflict("The target's accepted failure budget is unavailable.");
                var pendingAttempts = target.ContinuationFrames?.Count(x =>
                    x.Invocation.Effect.FailureBudgetKey == failureBudgetKey) ?? 0;
                if (target.FailedEffects.GetValueOrDefault(failureBudgetKey) + pendingAttempts >= limit)
                {
                    var effectHash = WorkflowPreparedEffectIdentity.Sha256(target.Effect);
                    consumedPermit = target.PreparedInterventions?.SingleOrDefault(x =>
                        x.Kind == WorkflowPreparedInterventionKind.PermitOnce && !x.Consumed &&
                        x.EffectId == target.Effect.Id && x.EffectSha256 == effectHash &&
                        x.BudgetKey == failureBudgetKey);
                    if (consumedPermit is null)
                        throw Conflict("The target's pending and failed attempts exhaust its accepted category limit.");
                }
            }
            if (frozenBinding is not null) RequireContinuationFormat(connection, transaction);
            var dispatched = target with
            {
                ActiveMilliseconds = pending.Route == WorkflowContinuationRoute.ParentHost
                    ? checked(target.ActiveMilliseconds + reservation) : target.ActiveMilliseconds,
                Effect = target.Effect with { State = WorkflowEffectState.Dispatched,
                    ReservedExecutionMilliseconds = reservation, FailureBudgetKey = failureBudgetKey,
                    ContinuationBinding = frozenBinding },
                PreparedInterventions = consumedPermit is null ? target.PreparedInterventions :
                    target.PreparedInterventions!.Select(x => x.RequestId == consumedPermit.RequestId
                        ? x with { Consumed = true } : x).ToArray()
            };
            CheckContinuationRunHeadroom(dispatched);
            if (frozenBinding is not null) CheckContinuationTurnHeadroom(dispatched);
            if (consumedPermit is not null)
                Append(connection, transaction, dispatched, "workflow.effect.permit-consumed",
                    new(EventActorKind.Service, "cerebral.engine"), [],
                    new(ModelInclusion.OnDemand, HumanVisibility.Activity),
                    new(EventSourceKind.Service, "cerebral.engine"),
                    Element(new { runId = dispatched.Id, effectId = dispatched.Effect!.Id,
                        permitRequestId = consumedPermit.RequestId, budgetKey = failureBudgetKey }));
            return Save(connection, transaction, dispatched, "continuation.target.dispatched");
        });
    }

    private WorkflowRun CompleteContinuationTargetCore(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowRun target, string effectId,
        WorkflowCommandResult result, long? elapsedMilliseconds,
        long recoveryElapsedMilliseconds, bool localAlreadyCharged = false,
        bool targetRecoveryAlreadyCharged = false)
    {
        var pending = target.PendingContinuationTarget!;
        var effect = target.Effect!;
        var entryPosition = HostEntries(target).ToList().FindIndex(x =>
            x.RequestId == pending.RequestId && x.EffectId == effectId);
        if (entryPosition < 0 || pending.EffectId != effectId)
            throw Conflict("The continuation target lost its original receipt.");
        var entries = HostEntries(target).ToArray();
        var entry = entries[entryPosition];
        if (entry.DependentSource != pending.Source ||
            entry.Outcome is not (null or WorkflowEffectState.Unknown))
            throw Conflict("The target receipt changed from its suspended source.");
        var source = pending.Source.RunId == target.Id
            ? target : Required(connection, transaction, pending.Source.RunId);
        GuardMutation(connection, transaction, source);
        var frames = source.ContinuationFrames?.ToArray() ?? [];
        var framePosition = Array.FindIndex(frames, x =>
            x.Id == pending.Source.FrameId && x.Invocation.Effect.Id == pending.Source.EffectId &&
            x.Turn == pending.Source.Turn && x.YieldSha256 == pending.Source.YieldSha256 &&
            x.Child?.RunId == target.Id && x.Child.EffectId == effectId);
        if (framePosition < 0 || frames[framePosition].Phase != WorkflowCommandFramePhase.AwaitingChild ||
            source.ContinuationAccounting is not { } accounting)
            throw Conflict("The source lost its exact suspended continuation frame.");
        var wasUnknown = effect.State == WorkflowEffectState.Unknown ||
            entry.ContinuationChargeStage == "unknown";
        if (recoveryElapsedMilliseconds < 0 || (recoveryElapsedMilliseconds != 0 && !wasUnknown))
            throw Conflict("Only an uncertain original target can charge receipt recovery work.");
        if (frames[framePosition].RecoveryUsedMilliseconds + recoveryElapsedMilliseconds >
            frames[framePosition].Yield.RecoveryMaximumMilliseconds)
            throw Conflict("The original target receipt lookup exceeded its saved recovery allowance.");
        var measured = elapsedMilliseconds is { } elapsed ? Math.Max(1, elapsed) :
            effect.ReservedExecutionMilliseconds;
        var unknown = result.State == WorkflowEffectState.Unknown;
        var chargedTarget = target.ActiveMilliseconds;
        if (pending.Route == WorkflowContinuationRoute.ParentHost && elapsedMilliseconds is not null)
            chargedTarget = checked(chargedTarget - effect.ReservedExecutionMilliseconds +
                (wasUnknown || unknown ? Math.Max(effect.ReservedExecutionMilliseconds, measured) : measured));
        if (recoveryElapsedMilliseconds != 0 && !targetRecoveryAlreadyCharged &&
            pending.Route == WorkflowContinuationRoute.ParentHost)
            chargedTarget = checked(chargedTarget + recoveryElapsedMilliseconds);
        // The uncertain primary reservation was already posted to the source, on either route.
        var spentDelta = localAlreadyCharged || wasUnknown ? 0 :
            unknown ? Math.Max(effect.ReservedExecutionMilliseconds, measured) : measured;
        spentDelta = checked(spentDelta + recoveryElapsedMilliseconds);
        var outstanding = pending.Route == WorkflowContinuationRoute.ParentHost && !wasUnknown
            ? accounting.OutstandingMilliseconds : 0;
        if (pending.Route == WorkflowContinuationRoute.ParentHost && !wasUnknown &&
            outstanding != effect.ReservedExecutionMilliseconds)
            throw Conflict("The original source's outstanding target reservation changed.");
        var updatedAccounting = accounting with
        {
            SpentMilliseconds = checked(accounting.SpentMilliseconds + spentDelta),
            OutstandingMilliseconds = wasUnknown ? accounting.OutstandingMilliseconds :
                Math.Max(0, accounting.OutstandingMilliseconds - outstanding),
            AllowanceMilliseconds = checked(accounting.AllowanceMilliseconds - recoveryElapsedMilliseconds),
            ChargeSequence = checked(accounting.ChargeSequence + 1)
        };
        if (updatedAccounting.AllowanceMilliseconds < 0 ||
            updatedAccounting.SpentMilliseconds + updatedAccounting.OutstandingMilliseconds +
            updatedAccounting.AllowanceMilliseconds > updatedAccounting.RootReservedMilliseconds)
            throw Conflict("The original inclusive continuation window was exceeded.");
        var nextEffect = effect with { State = result.State, Result = result.Data?.Clone(),
            Error = result.Error, ProviderReceiptId = result.ProviderReceiptId };
        var failures = new Dictionary<string, int>(target.FailedEffects, StringComparer.Ordinal);
        if (result.State == WorkflowEffectState.Failed &&
            entry.Outcome != WorkflowEffectState.Failed && effect.FailureBudgetKey is { } key)
            failures[key] = checked(failures.GetValueOrDefault(key) + 1);
        entries[entryPosition] = entry with { Outcome = result.State,
            PrimaryElapsedMilliseconds = wasUnknown ? entry.PrimaryElapsedMilliseconds : measured,
            ContinuationChargeStage = unknown || wasUnknown ? "unknown" : "known",
            ContinuationChargeSequence = updatedAccounting.ChargeSequence };
        var changedTarget = target with { Effect = nextEffect, HostCommands = entries,
            ActiveMilliseconds = chargedTarget, FailedEffects = failures,
            Signal = new(WorkflowSignalKind.EffectResult, Element(result)),
            Error = result.Error,
            Status = unknown ? WorkflowStatus.Waiting : WorkflowStatus.Queued,
            WaitingReason = unknown ? "The original continuation target is uncertain." : null,
            PendingContinuationTarget = unknown ? pending : null };
        if (pending.Route == WorkflowContinuationRoute.ParentHost)
        {
            if (target.PendingHostCommand?.EffectId != effectId)
                throw Conflict("The parent target lost its real child barrier.");
            if (!unknown)
                changedTarget = RestoreHostWait(changedTarget, target.PendingHostCommand,
                    result.State, refusal: null);
            if (!unknown && changedTarget.ContinuationWaiters is { Count: > 0 } &&
                ParentContinuationSafe(changedTarget))
                changedTarget = changedTarget with { Status = WorkflowStatus.Queued,
                    ContinuationReviewRequested = true };
        }
        else if (!unknown)
        {
            var original = frames[framePosition].Invocation.Effect;
            changedTarget = changedTarget with { Effect = original,
                PendingContinuationTarget = frames[framePosition].Invocation.Attachment.Target,
                Status = WorkflowStatus.Queued };
        }
        frames[framePosition] = frames[framePosition] with
        {
            Phase = unknown ? frames[framePosition].Phase : WorkflowCommandFramePhase.ResumeReady,
            RecoveryUsedMilliseconds = checked(frames[framePosition].RecoveryUsedMilliseconds +
                recoveryElapsedMilliseconds)
        };
        var changedSource = pending.Route == WorkflowContinuationRoute.SameRun
            ? changedTarget with { ContinuationFrames = frames,
                ContinuationAccounting = updatedAccounting }
            : source with { ContinuationFrames = frames,
                ContinuationAccounting = updatedAccounting,
                Status = unknown ? WorkflowStatus.Waiting : WorkflowStatus.Queued,
                WaitingReason = unknown ? "The original child outcome is uncertain." : null };
        if (source.CancelRequested || source.IsTerminal)
            changedSource = changedSource with { Status = unknown ? WorkflowStatus.Waiting : WorkflowStatus.Cancelled,
                CancelRequested = true,
                WaitingReason = unknown ? "Cancellation retains the original uncertain target receipt." : null };
        if (pending.Route == WorkflowContinuationRoute.ParentHost &&
            !unknown && source.CancelRequested)
            changedSource = FinalizeCleanCancelledContinuationSourceInTransaction(
                connection, transaction, changedSource, frames, updatedAccounting);
        CommitConversationCheckpoint(connection, transaction, changedTarget, nextEffect, result);
        using (var retain = EventJournal.Command(connection, transaction, """
            INSERT INTO workflow_effect_results(effect_id,run_id,result) VALUES($id,$run,$result)
            ON CONFLICT(effect_id) DO UPDATE SET result=excluded.result;
            """))
        {
            retain.Parameters.AddWithValue("$id", effectId);
            retain.Parameters.AddWithValue("$run", target.Id);
            retain.Parameters.AddWithValue("$result", Serialize(result));
            retain.ExecuteNonQuery();
        }
        Append(connection, transaction, changedTarget, CerebralEventTypes.ToolResult,
            new(EventActorKind.Tool, effect.CommandId),
            [new StructuredContentPart("workflow.command.result", Element(result))],
            new(ModelInclusion.Evidence, HumanVisibility.Activity),
            new(EventSourceKind.Tool, effect.CommandId),
            Element(new ToolResultData(effect.Id, effect.CommandId,
                result.State == WorkflowEffectState.Succeeded, Error: result.Error,
                DurationMilliseconds: elapsedMilliseconds)));
        if (pending.Route == WorkflowContinuationRoute.SameRun)
            return Save(connection, transaction, changedSource,
                unknown ? "continuation.target.uncertain" : "continuation.target.finished");
        var savedTarget = Save(connection, transaction, changedTarget,
            unknown ? "continuation.target.uncertain" : "continuation.target.finished");
        Save(connection, transaction, changedSource,
            unknown ? "continuation.child.uncertain" : "continuation.child.ready");
        return savedTarget;
    }

    /// <summary>Only the exact still-Prepared target may be refused without claiming provider
    /// dispatch. The saved source receives its original accepted child outcome.</summary>
    internal WorkflowRun RefusePreparedContinuationTarget(string targetRunId,
        string requestId, string reason, bool cancellationRequested = false) =>
        AdmissionTransact((connection, transaction) =>
            RefusePreparedContinuationTargetInTransaction(connection, transaction,
                Required(connection, transaction, targetRunId), requestId, reason,
                cancellationRequested));

    private static WorkflowRun RefusePreparedContinuationTargetInTransaction(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowRun target,
        string requestId, string reason, bool cancellationRequested,
        WorkflowRun? originalSource = null)
    {
            Text(reason, nameof(reason), 512, required: true);
            var pending = target.PendingContinuationTarget ??
                throw Conflict("The exact continuation target is unavailable.");
            if (originalSource is not null)
            {
                if (originalSource.Id != pending.Source.RunId)
                    throw Conflict("The original source changed before target refusal.");
                if (target.Id == originalSource.Id) target = originalSource;
            }
            GuardMutation(connection, transaction, target);
            var effect = target.Effect;
            var entries = HostEntries(target).ToArray();
            var position = Array.FindIndex(entries, x => x.RequestId == requestId &&
                x.EffectId == pending.EffectId && x.DependentSource == pending.Source);
            if (position < 0 || pending.RequestId != requestId ||
                effect?.Id != pending.EffectId || effect.State != WorkflowEffectState.Prepared ||
                entries[position].Outcome is not null)
                throw Conflict("Only the original still-Prepared target can be refused.");
            var source = originalSource ?? (pending.Source.RunId == target.Id ? target :
                Required(connection, transaction, pending.Source.RunId));
            GuardMutation(connection, transaction, source);
            var frames = source.ContinuationFrames?.ToArray() ?? [];
            var framePosition = Array.FindIndex(frames, x => x.Id == pending.Source.FrameId &&
                x.Turn == pending.Source.Turn && x.YieldSha256 == pending.Source.YieldSha256 &&
                x.Invocation.Effect.Id == pending.Source.EffectId &&
                x.Child?.RequestId == requestId && x.Child.EffectId == effect.Id &&
                x.Phase == WorkflowCommandFramePhase.AwaitingChild);
            if (framePosition < 0 || source.ContinuationAccounting is not { } accounting)
                throw Conflict("The original suspended source no longer owns this target.");
            var result = new WorkflowCommandResult(WorkflowEffectState.RejectedBeforeDispatch,
                Error: reason);
            entries[position] = entries[position] with { Outcome = result.State,
                Refusal = reason, CancellationRequested = cancellationRequested };
            frames[framePosition] = frames[framePosition] with
            { Phase = WorkflowCommandFramePhase.ResumeReady,
                CancellationRequested = cancellationRequested || frames[framePosition].CancellationRequested };
            var outstanding = pending.Route == WorkflowContinuationRoute.ParentHost
                ? effect.ReservedExecutionMilliseconds > 0
                    ? effect.ReservedExecutionMilliseconds : pending.MaximumExecutionMilliseconds
                : 0;
            if (accounting.OutstandingMilliseconds != outstanding)
                throw Conflict("The original source reservation changed before refusal.");
            var updatedAccounting = accounting with { OutstandingMilliseconds = 0,
                ChargeSequence = checked(accounting.ChargeSequence + 1) };
            var changedTarget = target with { HostCommands = entries,
                Effect = effect with { State = result.State, Error = reason },
                PendingContinuationTarget = null, Status = WorkflowStatus.Queued };
            if (pending.Route == WorkflowContinuationRoute.ParentHost)
            {
                var barrier = target.PendingHostCommand ??
                    throw Conflict("The real parent child barrier was lost.");
                changedTarget = RestoreHostWait(changedTarget, barrier, result.State, reason);
            }
            else
                changedTarget = changedTarget with
                { Effect = frames[framePosition].Invocation.Effect,
                    PendingContinuationTarget = frames[framePosition].Invocation.Attachment.Target };
            var changedSource = pending.Route == WorkflowContinuationRoute.SameRun
                ? changedTarget with { ContinuationFrames = frames,
                    ContinuationAccounting = updatedAccounting }
                : source with { ContinuationFrames = frames,
                    ContinuationAccounting = updatedAccounting, Status = WorkflowStatus.Queued,
                    WaitingReason = null };
            using (var retain = EventJournal.Command(connection, transaction, """
                INSERT INTO workflow_effect_results(effect_id,run_id,result)
                VALUES($effect,$run,$result);
                """))
            {
                retain.Parameters.AddWithValue("$effect", effect.Id);
                retain.Parameters.AddWithValue("$run", target.Id);
                retain.Parameters.AddWithValue("$result", Serialize(result));
                retain.ExecuteNonQuery();
            }
            Append(connection, transaction, changedTarget, "workflow.continuation.target.refused",
                new(EventActorKind.Service, "cerebral.engine"), [],
                new(ModelInclusion.OnDemand, HumanVisibility.Activity),
                new(EventSourceKind.Service, "cerebral.engine"),
                Element(new { requestId, effectId = effect.Id, reason }));
            if (pending.Route == WorkflowContinuationRoute.SameRun)
                return Save(connection, transaction, changedSource, "continuation.target.refused");
            var savedTarget = Save(connection, transaction, changedTarget,
                "continuation.target.refused");
            Save(connection, transaction, changedSource, "continuation.child.refused");
            return savedTarget;
    }

    /// <summary>A serial receipt still owns its original invocation after the current effect
    /// has moved into a bounded continuation stack. This changes only cancellation control;
    /// the frozen invocation, yielded proposal and original source binding stay intact.</summary>
    private static WorkflowRun RequestFramedPreparedCommandCancellationInTransaction(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowRun source,
        WorkflowHostCommandEntry originalEntry, WorkflowPendingPreparedCommand originalPending)
    {
        var frames = source.ContinuationFrames?.ToArray() ?? [];
        var root = frames.FirstOrDefault() ??
            throw Conflict("The original serial invocation is not suspended.");
        var receipt = root.Invocation.Receipt;
        var attachment = root.Invocation.Attachment;
        if (source.IsTerminal || source.CancelRequested ||
            root.Invocation.Effect.Id != originalPending.EffectId ||
            Serialize(root.Invocation.Effect.ContinuationBinding) !=
                Serialize(root.Invocation.OriginalBinding) ||
            receipt is null || receipt.RunId != source.Id ||
            receipt.RequestId != originalPending.RequestId ||
            receipt.EffectId != originalPending.EffectId ||
            receipt.IntentSha256 != originalEntry.IntentSha256 ||
            attachment.Kind != WorkflowInvocationKind.PreparedFeature ||
            attachment.Prepared is null ||
            (attachment.Prepared with { CancellationRequested = false }) !=
                (originalPending with { CancellationRequested = false }) ||
            originalEntry.EffectId != originalPending.EffectId ||
            originalEntry.SourceDecisionSha256 is null ||
            originalEntry.Outcome is not (null or WorkflowEffectState.Unknown) ||
            frames.Length > 8)
            throw Conflict("The original serial receipt no longer owns this suspended invocation.");
        RequireOriginalSameRunAncestry(source, frames);
        var top = frames[^1];
        var entries = HostEntries(source).ToArray();
        var originalPosition = Array.FindIndex(entries, x =>
            x.RequestId == originalPending.RequestId &&
            x.EffectId == originalPending.EffectId &&
            x.IntentSha256 == originalEntry.IntentSha256);
        if (originalPosition < 0)
            throw Conflict("The original serial receipt changed before cancellation.");
        entries[originalPosition] = entries[originalPosition] with { CancellationRequested = true };
        frames = frames.Select(x => x with { CancellationRequested = true }).ToArray();
        source = source with { HostCommands = entries, ContinuationFrames = frames,
            PendingPreparedCommand = originalPending with { CancellationRequested = true } };

        if (top.Phase == WorkflowCommandFramePhase.HeldForParent &&
            top.Route == WorkflowContinuationRoute.ParentHost && top.Child is null &&
            source.Status == WorkflowStatus.Waiting &&
            source.Effect is { State: WorkflowEffectState.Dispatched } heldEffect &&
            heldEffect.Id == top.Invocation.Effect.Id)
        {
            var parent = Required(connection, transaction, top.TargetRunId);
            GuardMutation(connection, transaction, parent);
            var waiters = parent.ContinuationWaiters?.ToArray() ?? [];
            var position = Array.FindIndex(waiters, x => x.SourceRunId == source.Id &&
                x.SourceEffectId == top.Invocation.Effect.Id && x.FrameId == top.Id &&
                x.Turn == top.Turn && x.YieldSha256 == top.YieldSha256);
            if (position < 0 || source.Submission.ParentRunId != parent.Id ||
                !parent.WaitingForRunIds.Contains(source.Id, StringComparer.Ordinal))
                throw Conflict("The real parent waiter or child barrier changed.");
            frames[^1] = frames[^1] with { Phase = WorkflowCommandFramePhase.ResumeReady,
                UnadmittedCode = "cancelled-before-admission" };
            var remaining = waiters.Where((_, index) => index != position).ToArray();
            var changedParent = parent with
            { ContinuationWaiters = remaining.Length == 0 ? null : remaining };
            var changedSource = source with { ContinuationFrames = frames,
                Status = WorkflowStatus.Queued, WaitingReason = null };
            CheckContinuationRunHeadroom(changedParent);
            CheckContinuationRunHeadroom(changedSource);
            Save(connection, transaction, changedParent, "continuation.waiter.original-cancelled");
            return Save(connection, transaction, changedSource,
                "prepared-command.continuation-held.cancel-requested");
        }

        if (top.Phase == WorkflowCommandFramePhase.AwaitingChild &&
            top.Child is { } childRef)
        {
            var target = childRef.RunId == source.Id ? source :
                Required(connection, transaction, childRef.RunId);
            GuardMutation(connection, transaction, target);
            var targetEffect = target.Effect;
            var pending = target.PendingContinuationTarget ??
                throw Conflict("The original linked target is unavailable.");
            var link = pending.Source;
            var targetEntries = HostEntries(target).ToArray();
            var position = Array.FindIndex(targetEntries, x =>
                x.RequestId == childRef.RequestId && x.EffectId == childRef.EffectId &&
                x.IntentSha256 == childRef.IntentSha256 && x.DependentSource == link &&
                (x.Outcome is null or WorkflowEffectState.Unknown));
            if (position < 0 || pending.RequestId != childRef.RequestId ||
                pending.EffectId != childRef.EffectId ||
                link.RunId != source.Id || link.EffectId != top.Invocation.Effect.Id ||
                link.FrameId != top.Id || link.Turn != top.Turn ||
                link.YieldSha256 != top.YieldSha256 ||
                targetEffect?.Id != childRef.EffectId)
                throw Conflict("The original linked target changed before cancellation.");
            if (targetEffect.State == WorkflowEffectState.Prepared)
            {
                RefusePreparedContinuationTargetInTransaction(connection, transaction,
                    target, childRef.RequestId, "Original invocation cancellation before dispatch.",
                    cancellationRequested: true, originalSource: source);
                return Required(connection, transaction, source.Id);
            }
            if (targetEffect.State is not
                (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                throw Conflict("The linked target is no longer an active original leaf.");
            targetEntries[position] = targetEntries[position] with { CancellationRequested = true };
            target = target with { HostCommands = targetEntries,
                PendingContinuationTarget = pending with { CancellationRequested = true } };
            if (target.Id == source.Id)
                return Save(connection, transaction, target,
                    "prepared-command.continuation-leaf.cancel-requested");
            Save(connection, transaction, target,
                "continuation.leaf.original-cancel-requested");
            return Save(connection, transaction, source,
                "prepared-command.continuation-leaf.cancel-requested");
        }

        if (top.Phase is WorkflowCommandFramePhase.ResumeReady or
            WorkflowCommandFramePhase.Resuming)
        {
            var resumeEffect = source.Effect;
            if (resumeEffect?.Id != top.Invocation.Effect.Id ||
                resumeEffect.State is not
                    (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                throw Conflict("The original resumable phase changed before cancellation.");
            return Save(connection, transaction, source,
                "prepared-command.continuation-resume.cancel-requested");
        }
        throw Conflict("The original continuation turn changed before cancellation.");
    }

    /// <summary>The original initial receipt on the actual Coordinator owns its suspended
    /// provider effect, while each nested same-run receipt remains separately identified.</summary>
    private static WorkflowRun RequestFramedInitialHostCancellationInTransaction(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowRun source,
        WorkflowHostCommandEntry originalEntry, WorkflowInitialHostOperationMarker marker)
    {
        var frames = source.ContinuationFrames?.ToArray() ?? [];
        var root = frames.FirstOrDefault() ??
            throw Conflict("The original initial invocation is not suspended.");
        var receipt = root.Invocation.Receipt;
        var attachment = root.Invocation.Attachment;
        if (source.IsTerminal || source.CancelRequested || frames.Length > 8 ||
            root.Invocation.Effect.Id != marker.EffectId ||
            Serialize(root.Invocation.Effect.ContinuationBinding) !=
                Serialize(root.Invocation.OriginalBinding) ||
            receipt is null || receipt.RunId != source.Id ||
            receipt.RequestId != marker.HostRequestId ||
            receipt.EffectId != marker.EffectId ||
            receipt.IntentSha256 != originalEntry.IntentSha256 ||
            attachment.Kind != WorkflowInvocationKind.InitialHost ||
            originalEntry.EffectId != marker.EffectId ||
            originalEntry.Outcome is not (null or WorkflowEffectState.Unknown))
            throw Conflict("The original initial receipt no longer owns this suspended invocation.");
        RequireOriginalSameRunAncestry(source, frames);
        var top = frames[^1];
        var entries = HostEntries(source).ToArray();
        var originalPosition = Array.FindIndex(entries, x =>
            x.RequestId == marker.HostRequestId && x.EffectId == marker.EffectId &&
            x.IntentSha256 == originalEntry.IntentSha256);
        if (originalPosition < 0)
            throw Conflict("The original initial receipt changed before cancellation.");
        entries[originalPosition] = entries[originalPosition] with { CancellationRequested = true };
        frames = frames.Select(x => x with { CancellationRequested = true }).ToArray();
        source = source with { HostCommands = entries, ContinuationFrames = frames };

        if (top.Phase == WorkflowCommandFramePhase.AwaitingChild &&
            top.Route == WorkflowContinuationRoute.SameRun &&
            top.Child is { } childRef && childRef.RunId == source.Id)
        {
            var targetEffect = source.Effect;
            var pending = source.PendingContinuationTarget ??
                throw Conflict("The original linked target is unavailable.");
            var link = pending.Source;
            entries = HostEntries(source).ToArray();
            var position = Array.FindIndex(entries, x =>
                x.RequestId == childRef.RequestId && x.EffectId == childRef.EffectId &&
                x.IntentSha256 == childRef.IntentSha256 && x.DependentSource == link &&
                (x.Outcome is null or WorkflowEffectState.Unknown));
            if (position < 0 || pending.Route != WorkflowContinuationRoute.SameRun ||
                pending.RequestId != childRef.RequestId || pending.EffectId != childRef.EffectId ||
                link.RunId != source.Id || link.EffectId != top.Invocation.Effect.Id ||
                link.FrameId != top.Id || link.Turn != top.Turn ||
                link.YieldSha256 != top.YieldSha256 || targetEffect?.Id != childRef.EffectId)
                throw Conflict("The original linked target changed before cancellation.");
            if (targetEffect.State == WorkflowEffectState.Prepared)
                return RefusePreparedContinuationTargetInTransaction(connection, transaction,
                    source, childRef.RequestId, "Original invocation cancellation before dispatch.",
                    cancellationRequested: true, originalSource: source);
            if (targetEffect.State is not
                (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                throw Conflict("The linked target is no longer an active original leaf.");
            entries[position] = entries[position] with { CancellationRequested = true };
            return Save(connection, transaction, source with { HostCommands = entries,
                PendingContinuationTarget = pending with { CancellationRequested = true } },
                "initial-host-operation.continuation-leaf.cancel-requested");
        }
        if (top.Phase is WorkflowCommandFramePhase.ResumeReady or
            WorkflowCommandFramePhase.Resuming)
        {
            var effect = source.Effect;
            if (effect?.Id != top.Invocation.Effect.Id || effect.State is not
                (WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                throw Conflict("The original resumable phase changed before cancellation.");
            return Save(connection, transaction, source,
                "initial-host-operation.continuation-resume.cancel-requested");
        }
        throw Conflict("The original initial continuation turn changed before cancellation.");
    }

    private static void RequireOriginalSameRunAncestry(WorkflowRun source,
        WorkflowCommandFrame[] frames)
    {
        for (var index = 1; index < frames.Length; index++)
        {
            var ancestor = frames[index - 1];
            var descendant = frames[index];
            var child = ancestor.Child;
            var attached = descendant.Invocation.Attachment.Target;
            var link = new WorkflowContinuationDependentSource(source.Id,
                ancestor.Invocation.Effect.Id, ancestor.Id, ancestor.Turn,
                ancestor.YieldSha256);
            if (child is null || child.RunId != source.Id ||
                child.EffectId != descendant.Invocation.Effect.Id ||
                child != descendant.Invocation.Receipt ||
                descendant.Invocation.Attachment.Kind != WorkflowInvocationKind.ContinuationTarget ||
                attached is null || attached.RequestId != child.RequestId ||
                attached.EffectId != child.EffectId || attached.Source != link ||
                HostEntries(source).SingleOrDefault(x =>
                    x.RequestId == child.RequestId && x.EffectId == child.EffectId &&
                    x.IntentSha256 == child.IntentSha256 && x.DependentSource == link &&
                    (x.Outcome is null or WorkflowEffectState.Unknown)) is null)
                throw Conflict("The original continuation ancestry changed before cancellation.");
        }
    }

    private static WorkflowRun CancelPreparedContinuationTargetInTransaction(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowRun target)
    {
        var pending = target.PendingContinuationTarget ??
            throw Conflict("The exact prepared continuation target is missing.");
        var effect = target.Effect ?? throw Conflict("The exact target effect is missing.");
        var entries = HostEntries(target).ToArray();
        var position = Array.FindIndex(entries, x => x.RequestId == pending.RequestId &&
            x.EffectId == effect.Id && x.DependentSource == pending.Source && x.Outcome is null);
        if (position < 0 || effect.State != WorkflowEffectState.Prepared)
            throw Conflict("Global cancellation cannot retag a dispatched continuation target.");
        const string reason = "Global cancellation before linked target dispatch.";
        var result = new WorkflowCommandResult(WorkflowEffectState.Cancelled, Error: reason);
        entries[position] = entries[position] with { Outcome = result.State,
            Refusal = reason, CancellationRequested = true };
        using (var retain = EventJournal.Command(connection, transaction, """
            INSERT INTO workflow_effect_results(effect_id,run_id,result)
            VALUES($effect,$run,$result);
            """))
        {
            retain.Parameters.AddWithValue("$effect", effect.Id);
            retain.Parameters.AddWithValue("$run", target.Id);
            retain.Parameters.AddWithValue("$result", Serialize(result));
            retain.ExecuteNonQuery();
        }
        var cancelledTarget = target with
        {
            CancelRequested = true, Status = WorkflowStatus.Cancelled,
            HostCommands = entries, PendingContinuationTarget = null,
            PendingHostCommand = null,
            Effect = effect with { State = WorkflowEffectState.Cancelled, Error = reason },
            Error = reason, WaitingReason = null
        };
        if (pending.Route == WorkflowContinuationRoute.SameRun)
        {
            var frames = target.ContinuationFrames?.ToArray() ?? [];
            var account = target.ContinuationAccounting ??
                throw Conflict("The same-run cancelled target lost its original account.");
            cancelledTarget = FinalizeCleanCancelledContinuationSourceInTransaction(
                connection, transaction, cancelledTarget, frames, account);
            return Save(connection, transaction, cancelledTarget,
                "continuation.target.global-cancelled-before-dispatch");
        }
        var source = Required(connection, transaction, pending.Source.RunId);
        GuardMutation(connection, transaction, source);
        var sourceFrames = source.ContinuationFrames?.ToArray() ?? [];
        if (!source.CancelRequested || sourceFrames.LastOrDefault() is not { } top ||
            top.Id != pending.Source.FrameId || top.Turn != pending.Source.Turn ||
            top.YieldSha256 != pending.Source.YieldSha256 ||
            top.Child?.RunId != target.Id || top.Child.EffectId != effect.Id ||
            source.ContinuationAccounting is not { } sourceAccount ||
            sourceAccount.OutstandingMilliseconds != pending.MaximumExecutionMilliseconds)
            throw Conflict("The globally cancelled target lost its exact source chain.");
        var released = sourceAccount with { OutstandingMilliseconds = 0,
            ChargeSequence = checked(sourceAccount.ChargeSequence + 1) };
        var cancelledSource = FinalizeCleanCancelledContinuationSourceInTransaction(
            connection, transaction, source with { ContinuationAccounting = released },
            sourceFrames, released);
        var savedTarget = Save(connection, transaction, cancelledTarget,
            "continuation.target.global-cancelled-before-dispatch");
        Save(connection, transaction, cancelledSource,
            "continuation.source.global-cancelled-before-dispatch");
        return savedTarget;
    }

    /// <summary>Read a canonical source decision that has no accepted target identity yet.
    /// The caller's authenticated scope is enforced by the Runtime, never by the run ID.</summary>
    public WorkflowContinuationHeldObservation? FindHeldContinuationByIntent(string sourceRunId,
        string originScope, string intentKey, string clientIntentSha256)
    {
        Identifier(sourceRunId, nameof(sourceRunId));
        Identifier(originScope, nameof(originScope));
        Identifier(intentKey, nameof(intentKey), 128);
        ValidateClientIntentSha256(clientIntentSha256);
        var source = TryGet(sourceRunId);
        if (source is null) return null;
        var matching = source.ContinuationFrames?.Where(frame =>
            frame.Route == WorkflowContinuationRoute.ParentHost && frame.Child is null &&
            frame.TargetRunId == source.Submission.ParentRunId &&
            frame.Identity is { } identity &&
            identity.OriginScope == originScope &&
            identity.IntentKey == intentKey &&
            identity.ClientIntentSha256 == clientIntentSha256 &&
            frame.Phase is WorkflowCommandFramePhase.HeldForParent or
                WorkflowCommandFramePhase.ResumeReady).ToArray() ?? [];
        if (matching.Length > 1)
            throw new InvalidDataException("The original held intent has duplicate source frames.");
        if (matching.Length == 0) return null;
        var held = matching[0];
        return new(source.Id, held.Invocation.Effect.Id, held.Id, held.Turn,
            held.YieldSha256, held.Phase, held.UnadmittedCode);
    }

    /// <summary>Cancel one unadmitted source turn without granting target authority. The real
    /// parent waiter and original source frame change in one journal transaction.</summary>
    public WorkflowRun RequestHeldContinuationCancellation(string sourceRunId,
        string originScope, string intentKey, string clientIntentSha256,
        string frameId, string sourceEffectId, int turn, string yieldSha256) =>
        AdmissionTransact((connection, transaction) =>
        {
            Identifier(sourceRunId, nameof(sourceRunId));
            Identifier(originScope, nameof(originScope));
            Identifier(intentKey, nameof(intentKey), 128);
            ValidateClientIntentSha256(clientIntentSha256);
            Identifier(frameId, nameof(frameId));
            Identifier(sourceEffectId, nameof(sourceEffectId));
            ValidateClientIntentSha256(yieldSha256);
            if (turn < 1) throw new ArgumentOutOfRangeException(nameof(turn));
            var source = Required(connection, transaction, sourceRunId);
            GuardMutation(connection, transaction, source);
            var frames = source.ContinuationFrames?.ToArray() ?? [];
            var position = Array.FindIndex(frames, frame =>
                frame.Id == frameId && frame.Invocation.Effect.Id == sourceEffectId &&
                frame.Turn == turn && frame.YieldSha256 == yieldSha256 &&
                frame.Route == WorkflowContinuationRoute.ParentHost && frame.Child is null &&
                frame.TargetRunId == source.Submission.ParentRunId &&
                frame.Identity is { } identity &&
                identity.OriginScope == originScope &&
                identity.IntentKey == intentKey &&
                identity.ClientIntentSha256 == clientIntentSha256);
            if (position < 0 || position != frames.Length - 1)
                throw Conflict("The original held continuation turn changed.");
            var frame = frames[position];
            if (frame.Phase == WorkflowCommandFramePhase.ResumeReady &&
                frame.UnadmittedCode == "cancelled-before-admission") return source;
            if (source.CancelRequested || source.IsTerminal ||
                source.Status != WorkflowStatus.Waiting ||
                frame.Phase != WorkflowCommandFramePhase.HeldForParent ||
                source.Effect?.Id != sourceEffectId ||
                source.Effect.State != WorkflowEffectState.Dispatched)
                throw Conflict("Only the exact unadmitted held turn can be cancelled.");
            var parent = Required(connection, transaction, frame.TargetRunId);
            GuardMutation(connection, transaction, parent);
            var waiters = parent.ContinuationWaiters?.ToArray() ?? [];
            var waiterPosition = Array.FindIndex(waiters, waiter =>
                waiter.SourceRunId == source.Id && waiter.SourceEffectId == sourceEffectId &&
                waiter.FrameId == frameId && waiter.Turn == turn &&
                waiter.YieldSha256 == yieldSha256);
            if (waiterPosition < 0 ||
                !parent.WaitingForRunIds.Contains(source.Id, StringComparer.Ordinal))
                throw Conflict("The original parent waiter or child barrier changed.");
            frames[position] = frame with { Phase = WorkflowCommandFramePhase.ResumeReady,
                UnadmittedCode = "cancelled-before-admission", CancellationRequested = true };
            var rest = waiters.Where((_, index) => index != waiterPosition).ToArray();
            var changedParent = parent with
            { ContinuationWaiters = rest.Length == 0 ? null : rest };
            var changedSource = source with { ContinuationFrames = frames,
                Status = WorkflowStatus.Queued, WaitingReason = null };
            CheckContinuationRunHeadroom(changedParent);
            CheckContinuationRunHeadroom(changedSource);
            Save(connection, transaction, changedParent, "continuation.waiter.cancelled");
            return Save(connection, transaction, changedSource,
                "continuation.held.cancelled-before-admission");
        });

    public WorkflowRun RequestContinuationCommandCancellation(string targetRunId,
        string requestId)
    {
        var observed = Get(targetRunId);
        if (observed.PendingContinuationTarget?.RequestId == requestId &&
            observed.Effect?.Id == observed.PendingContinuationTarget.EffectId &&
            observed.Effect.State == WorkflowEffectState.Prepared)
            return RefusePreparedContinuationTarget(targetRunId, requestId,
                "Invocation cancellation before dispatch.", cancellationRequested: true);
        return AdmissionTransact((connection, transaction) =>
    {
        var target = Required(connection, transaction, targetRunId);
        GuardMutation(connection, transaction, target);
        var entries = HostEntries(target).ToArray();
        var position = Array.FindIndex(entries, x => x.RequestId == requestId &&
            x.DependentSource is not null);
        if (position < 0)
            throw new KeyNotFoundException("The original continuation target was not found.");
        var entry = entries[position];
        if (entry.CancellationRequested || entry.Outcome is WorkflowEffectState.Failed or
            WorkflowEffectState.Cancelled or WorkflowEffectState.RejectedBeforeDispatch)
            return target;
        var pending = target.PendingContinuationTarget;
        if (pending is null && entry.Outcome == WorkflowEffectState.Succeeded &&
            entry.DependentSource is { } completedSource)
        {
            var sourceAfterChild = completedSource.RunId == target.Id ? target :
                Required(connection, transaction, completedSource.RunId);
            GuardMutation(connection, transaction, sourceAfterChild);
            var savedFrames = sourceAfterChild.ContinuationFrames?.ToArray() ?? [];
            if (!savedFrames.Any(x => x.Id == completedSource.FrameId &&
                x.Invocation.Effect.Id == completedSource.EffectId &&
                x.YieldSha256 == completedSource.YieldSha256))
                return target; // The exact source already consumed this known child.
            entries[position] = entry with { CancellationRequested = true };
            savedFrames = savedFrames.Select(x => x with { CancellationRequested = true }).ToArray();
            if (sourceAfterChild.Id == target.Id)
                return Save(connection, transaction, target with
                { HostCommands = entries, ContinuationFrames = savedFrames },
                    "continuation.settled-child.cancel-requested");
            var settledTarget = Save(connection, transaction, target with { HostCommands = entries },
                "continuation.settled-child.cancel-requested");
            Save(connection, transaction, sourceAfterChild with
            { ContinuationFrames = savedFrames }, "continuation.source.cancel-requested");
            return settledTarget;
        }
        if (pending is null || pending.RequestId != requestId ||
            pending.Source != entry.DependentSource)
            return target; // A settled original receipt is immutable.
        if (target.Effect?.Id != entry.EffectId ||
            target.Effect.State is not (WorkflowEffectState.Prepared or
                WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
            throw Conflict("The original target changed before scoped cancellation.");
        var source = pending.Source.RunId == target.Id ? target :
            Required(connection, transaction, pending.Source.RunId);
        GuardMutation(connection, transaction, source);
        var frames = source.ContinuationFrames?.ToArray() ?? [];
        if (!frames.Any(x => x.Id == pending.Source.FrameId &&
            x.Invocation.Effect.Id == pending.Source.EffectId &&
            x.YieldSha256 == pending.Source.YieldSha256))
            throw Conflict("The original source chain changed before scoped cancellation.");
        entries[position] = entry with { CancellationRequested = true };
        frames = frames.Select(x => x with { CancellationRequested = true }).ToArray();
        var changedTarget = target with { HostCommands = entries,
            PendingContinuationTarget = pending with { CancellationRequested = true } };
        var changedSource = pending.Route == WorkflowContinuationRoute.SameRun
            ? changedTarget with { ContinuationFrames = frames }
            : source with { ContinuationFrames = frames };
        if (pending.Route == WorkflowContinuationRoute.SameRun)
            return Save(connection, transaction, changedSource, "continuation.cancel-requested");
        var savedTarget = Save(connection, transaction, changedTarget,
            "continuation.cancel-requested");
        Save(connection, transaction, changedSource, "continuation.source.cancel-requested");
        return savedTarget;
    });
    }

    private static WorkflowRun FinalizeCleanCancelledContinuationSourceInTransaction(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowRun source,
        WorkflowCommandFrame[] frames, WorkflowContinuationAccounting accounting)
    {
        var result = new WorkflowCommandResult(WorkflowEffectState.Cancelled,
            Error: "Global cancellation of a cleanly suspended command.");
        var cancelledEffects = frames.Select(x => x.Invocation.Effect.Id)
            .Append(source.Effect?.Id ?? throw Conflict("The cancelled source effect is missing."))
            .Distinct(StringComparer.Ordinal).ToArray();
        var entries = HostEntries(source).Select(entry =>
            cancelledEffects.Contains(entry.EffectId, StringComparer.Ordinal) &&
            entry.Outcome is null or WorkflowEffectState.Unknown
                ? entry with { Outcome = WorkflowEffectState.Cancelled,
                    CancellationRequested = true } : entry).ToArray();
        foreach (var effectId in cancelledEffects)
        {
            using (var existing = EventJournal.Command(connection, transaction,
                "SELECT result FROM workflow_effect_results WHERE effect_id=$effect AND run_id=$run;"))
            {
                existing.Parameters.AddWithValue("$effect", effectId);
                existing.Parameters.AddWithValue("$run", source.Id);
                if (existing.ExecuteScalar() is string retained)
                {
                    if (Deserialize<WorkflowCommandResult>(retained).State !=
                        WorkflowEffectState.Cancelled)
                        throw Conflict("A cancelled source effect has a different original outcome.");
                    continue;
                }
            }
            using var retain = EventJournal.Command(connection, transaction, """
                INSERT INTO workflow_effect_results(effect_id,run_id,result)
                VALUES($effect,$run,$result);
                """);
            retain.Parameters.AddWithValue("$effect", effectId);
            retain.Parameters.AddWithValue("$run", source.Id);
            retain.Parameters.AddWithValue("$result", Serialize(result));
            retain.ExecuteNonQuery();
        }
        frames = frames.Select(x => x with { CancellationRequested = true }).ToArray();
        if (frames[^1].Child is null)
            frames[^1] = frames[^1] with
            { Phase = WorkflowCommandFramePhase.ResumeReady,
                UnadmittedCode = "cancelled-before-admission" };
        return source with { CancelRequested = true,
            Status = WorkflowStatus.Cancelled, WaitingReason = null,
            Error = result.Error,
            ActiveMilliseconds = checked(accounting.BaseActiveMilliseconds +
                accounting.SpentMilliseconds),
            Effect = source.Effect with { State = WorkflowEffectState.Cancelled,
                Error = result.Error },
            HostCommands = entries,
            PendingContinuationTarget = null,
            PendingPreparedCommand = null,
            PendingHostCommand = null,
            ContinuationFrames = frames,
            Signal = new(WorkflowSignalKind.EffectResult, Element(result)) };
    }

    /// <summary>Owner cancellation of a cleanly yielded source is different from a scoped
    /// feature cancellation. It closes the whole source without running Resume, and it never
    /// turns its suspended original effects into provider uncertainty.</summary>
    private static WorkflowRun? CancelSuspendedContinuationSourceInTransaction(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowRun source)
    {
        var frames = source.ContinuationFrames?.ToArray();
        var top = frames?.LastOrDefault();
        if (top is null || source.CancelRequested ||
            source.Effect?.Id != top.Invocation.Effect.Id ||
            source.Effect.State != WorkflowEffectState.Dispatched ||
            top.Route != WorkflowContinuationRoute.ParentHost ||
            top.Phase is not (WorkflowCommandFramePhase.HeldForParent or
                WorkflowCommandFramePhase.AwaitingChild or
                WorkflowCommandFramePhase.ResumeReady))
            return null;
        var parent = Required(connection, transaction, top.TargetRunId);
        GuardMutation(connection, transaction, parent);
        if (source.Submission.ParentRunId != parent.Id ||
            !parent.WaitingForRunIds.Contains(source.Id, StringComparer.Ordinal))
            throw Conflict("The cancelled source lost its real parent child barrier.");
        if (top.Phase == WorkflowCommandFramePhase.AwaitingChild)
        {
            var child = top.Child ?? throw Conflict("The active child receipt is missing.");
            var pending = parent.PendingContinuationTarget;
            var entries = HostEntries(parent).ToArray();
            var position = Array.FindIndex(entries, x => x.RequestId == child.RequestId &&
                x.EffectId == child.EffectId && x.DependentSource is { } dependent &&
                dependent.RunId == source.Id && dependent.FrameId == top.Id &&
                dependent.Turn == top.Turn && dependent.YieldSha256 == top.YieldSha256);
            if (position < 0 || pending?.RequestId != child.RequestId ||
                pending.EffectId != child.EffectId || parent.Effect?.Id != child.EffectId ||
                parent.Effect.State is not (WorkflowEffectState.Prepared or
                    WorkflowEffectState.Dispatched or WorkflowEffectState.Unknown))
                throw Conflict("The active parent leaf changed before source cancellation.");
            if (parent.Effect.State == WorkflowEffectState.Prepared)
            {
                // No provider entered. Settle only this linked leaf and restore the real
                // Coordinator's child barrier; its siblings and run remain live.
                var barrier = parent.PendingHostCommand ??
                    throw Conflict("The cancelled leaf lost its real parent barrier.");
                var account = source.ContinuationAccounting ??
                    throw Conflict("The cancelled source lost its inclusive reservation.");
                if (barrier.EffectId != child.EffectId ||
                    account.OutstandingMilliseconds != pending.MaximumExecutionMilliseconds)
                    throw Conflict("The cancelled leaf changed its original reservation.");
                const string reason = "Global source cancellation before linked target dispatch.";
                var refusal = new WorkflowCommandResult(
                    WorkflowEffectState.RejectedBeforeDispatch, Error: reason);
                entries[position] = entries[position] with
                { Outcome = refusal.State, Refusal = reason, CancellationRequested = true };
                var restoredParent = RestoreHostWait(parent with
                { HostCommands = entries, PendingContinuationTarget = null,
                    Effect = parent.Effect with { State = refusal.State, Error = reason } },
                    barrier, refusal.State, reason);
                using (var retain = EventJournal.Command(connection, transaction, """
                    INSERT INTO workflow_effect_results(effect_id,run_id,result)
                    VALUES($effect,$run,$result);
                    """))
                {
                    retain.Parameters.AddWithValue("$effect", child.EffectId);
                    retain.Parameters.AddWithValue("$run", parent.Id);
                    retain.Parameters.AddWithValue("$result", Serialize(refusal));
                    retain.ExecuteNonQuery();
                }
                var released = account with { OutstandingMilliseconds = 0,
                    ChargeSequence = checked(account.ChargeSequence + 1) };
                var preparedSourceCancellation = FinalizeCleanCancelledContinuationSourceInTransaction(
                    connection, transaction,
                    source with { ContinuationAccounting = released }, frames!, released);
                Save(connection, transaction, restoredParent,
                    "continuation.source-cancel.prepared-leaf-refused");
                CheckContinuationRunHeadroom(preparedSourceCancellation);
                return Save(connection, transaction, preparedSourceCancellation,
                    "continuation.source-cancel.confirmed-clean");
            }
            entries[position] = entries[position] with { CancellationRequested = true };
            frames = frames!.Select(x => x with { CancellationRequested = true }).ToArray();
            Save(connection, transaction, parent with { HostCommands = entries,
                PendingContinuationTarget = pending with { CancellationRequested = true } },
                "continuation.source-cancel.leaf-requested");
            return Save(connection, transaction, source with { CancelRequested = true,
                ContinuationFrames = frames,
                Status = parent.Effect.State == WorkflowEffectState.Unknown
                    ? WorkflowStatus.Waiting : WorkflowStatus.Cancelling,
                WaitingReason = parent.Effect.State == WorkflowEffectState.Unknown
                    ? "Cancellation retains the original uncertain parent leaf." :
                    "Cancellation requested for the exact active parent leaf." },
                "continuation.source-cancel.requested");
        }
        if (top.Phase == WorkflowCommandFramePhase.HeldForParent)
        {
            var waiters = parent.ContinuationWaiters?.ToArray() ?? [];
            var position = Array.FindIndex(waiters, x => x.SourceRunId == source.Id &&
                x.SourceEffectId == source.Effect.Id && x.FrameId == top.Id &&
                x.Turn == top.Turn && x.YieldSha256 == top.YieldSha256);
            if (position < 0)
                throw Conflict("The exact held parent waiter changed before owner cancellation.");
            var rest = waiters.Where((_, index) => index != position).ToArray();
            Save(connection, transaction, parent with
            { ContinuationWaiters = rest.Length == 0 ? null : rest },
                "continuation.source-cancel.waiter-detached");
        }
        var accounting = source.ContinuationAccounting ??
            throw Conflict("The cleanly suspended source lost its original charge.");
        var cancelled = FinalizeCleanCancelledContinuationSourceInTransaction(
            connection, transaction, source, frames!, accounting);
        CheckContinuationRunHeadroom(cancelled);
        return Save(connection, transaction, cancelled,
            "continuation.source-cancel.confirmed-clean");
    }

    /// <summary>Restart fences an actual linked target and its source charge in one journal
    /// transaction. The unknown primary window is a locked floor, never a later refund.</summary>
    private void RecoverInterruptedContinuationTarget(SqliteConnection connection,
        SqliteTransaction transaction, WorkflowRun target)
    {
        var pending = target.PendingContinuationTarget ??
            throw Conflict("The interrupted linked target is missing.");
        var effect = target.Effect ?? throw Conflict("The interrupted target effect is missing.");
        var entries = HostEntries(target).ToArray();
        var entryPosition = Array.FindIndex(entries, x => x.RequestId == pending.RequestId &&
            x.EffectId == effect.Id && x.DependentSource == pending.Source);
        if (entryPosition < 0 || entries[entryPosition].Outcome is not null)
            throw Conflict("The interrupted target lost its original intent.");
        var source = pending.Source.RunId == target.Id ? target :
            Required(connection, transaction, pending.Source.RunId);
        GuardMutation(connection, transaction, source);
        var frames = source.ContinuationFrames?.ToArray() ?? [];
        var frame = frames.SingleOrDefault(x => x.Id == pending.Source.FrameId &&
            x.Invocation.Effect.Id == pending.Source.EffectId &&
            x.Turn == pending.Source.Turn && x.YieldSha256 == pending.Source.YieldSha256 &&
            x.Child?.RunId == target.Id && x.Child.EffectId == effect.Id &&
            x.Phase == WorkflowCommandFramePhase.AwaitingChild);
        if (frame is null || source.ContinuationAccounting is not { } account)
            throw Conflict("The interrupted target lost its suspended source frame.");
        var floor = effect.ReservedExecutionMilliseconds;
        if (floor < 1 || (pending.Route == WorkflowContinuationRoute.ParentHost &&
            account.OutstandingMilliseconds != floor))
            throw Conflict("The interrupted target's original reservation changed.");
        var charged = account with
        {
            SpentMilliseconds = checked(account.SpentMilliseconds + floor),
            OutstandingMilliseconds = pending.Route == WorkflowContinuationRoute.ParentHost
                ? account.OutstandingMilliseconds - floor : account.OutstandingMilliseconds,
            ChargeSequence = checked(account.ChargeSequence + 1)
        };
        if (charged.SpentMilliseconds + charged.OutstandingMilliseconds +
            charged.AllowanceMilliseconds > charged.RootReservedMilliseconds)
            throw Conflict("The interrupted target exceeded the original inclusive window.");
        entries[entryPosition] = entries[entryPosition] with
        { Outcome = WorkflowEffectState.Unknown,
            ContinuationChargeStage = "unknown",
            ContinuationChargeSequence = charged.ChargeSequence };
        var changedTarget = target with { HostCommands = entries,
            Effect = effect with { State = WorkflowEffectState.Unknown },
            Status = WorkflowStatus.Waiting,
            WaitingReason = "The original linked target may have executed; reconcile its exact receipt." };
        if (pending.Route == WorkflowContinuationRoute.SameRun)
        {
            Save(connection, transaction, changedTarget with { ContinuationAccounting = charged },
                "continuation.target.recovered-unknown");
            return;
        }
        Save(connection, transaction, changedTarget, "continuation.target.recovered-unknown");
        Save(connection, transaction, source with { ContinuationAccounting = charged,
            Status = WorkflowStatus.Waiting,
            WaitingReason = "The original child target is uncertain; inspect its exact receipt." },
            "continuation.source.recovered-unknown");
    }

    internal WorkflowRun ClaimContinuationResume(string sourceRunId, long expectedRevision,
        string frameId, string effectId, int turn)
    {
        Identifier(frameId, nameof(frameId));
        Identifier(effectId, nameof(effectId));
        return AdmissionTransact((connection, transaction) =>
        {
            var run = Expected(connection, transaction, sourceRunId, expectedRevision);
            GuardMutation(connection, transaction, run);
            var frames = run.ContinuationFrames?.ToArray() ?? [];
            var position = Array.FindIndex(frames, x => x.Id == frameId &&
                x.Invocation.Effect.Id == effectId && x.Turn == turn);
            if (run.Status != WorkflowStatus.Running || run.CancelRequested ||
                position != frames.Length - 1 || position < 0 ||
                frames[position].Phase != WorkflowCommandFramePhase.ResumeReady ||
                run.Effect?.Id != effectId || run.Effect.State != WorkflowEffectState.Dispatched)
                throw Conflict("The exact original continuation turn is not ready for Resume.");
            var frame = frames[position];
            if (frame.Child is null && frame.UnadmittedCode is null ||
                frame.Child is not null && frame.UnadmittedCode is not null)
                throw Conflict("A ready continuation needs exactly one original child outcome.");
            frames[position] = frame with { Phase = WorkflowCommandFramePhase.Resuming };
            return Save(connection, transaction, run with { ContinuationFrames = frames },
                "continuation.resume.claimed");
        });
    }

    /// <summary>Format 13 is first written with the original opted-in binding, even when
    /// Start completes without yielding. All prior format helpers must remain monotonic.</summary>
    private static void RequireContinuationFormat(SqliteConnection connection,
        SqliteTransaction transaction)
    {
        RequireHostIntentFormat(connection, transaction);
        using var query = EventJournal.Command(connection, transaction, "PRAGMA user_version;");
        var version = Convert.ToInt32(query.ExecuteScalar());
        if (version == 13) return;
        if (version is not (10 or 11 or 12))
            throw new InvalidOperationException("The event journal cannot retain a command continuation.");
        using var mark = EventJournal.Command(connection, transaction, "PRAGMA user_version = 13;");
        mark.ExecuteNonQuery();
    }
}
