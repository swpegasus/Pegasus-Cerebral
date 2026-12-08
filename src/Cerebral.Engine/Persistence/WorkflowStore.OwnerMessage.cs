using Cerebral.Engine.Workflows;
using System.Security.Cryptography;
using System.Text;
using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Cerebral.Contracts.Routing;
using Microsoft.Data.Sqlite;

namespace Cerebral.Engine.Persistence;

public sealed partial class WorkflowStore
{
    /// <summary>Queues one message on the same waiting run. Product role admission belongs to the host.</summary>
    public WorkflowOwnerMessageReceipt SubmitOwnerMessage(WorkflowOwnerMessageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Identifier(request.RequestId, nameof(request.RequestId));
        Identifier(request.RunId, nameof(request.RunId));
        if (request.ExpectedRunRevision is < 1 or long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(request.ExpectedRunRevision));
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Contains('\0'))
            throw new ArgumentException("A nonempty owner message is required.", nameof(request.Text));
        byte[] bytes;
        try { bytes = new UTF8Encoding(false, true).GetBytes(request.Text); }
        catch (EncoderFallbackException error) { throw new ArgumentException("Owner message contains invalid Unicode.", nameof(request.Text), error); }
        if (bytes.Length > 8192) throw new ArgumentException("Owner message exceeds 8 KiB.", nameof(request.Text));
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return AdmissionTransact((connection, transaction) =>
        {
            var run = Required(connection, transaction, request.RunId);
            GuardMutation(connection, transaction, run);
            var prior = run.OwnerMessages.SingleOrDefault(entry => entry.RequestId == request.RequestId);
            if (prior is not null)
            {
                if (prior.TextSha256 != digest ||
                    prior.AcceptedRunRevision - 1 != request.ExpectedRunRevision)
                    throw Conflict("Owner message request ID belongs to different input.");
                return new WorkflowOwnerMessageReceipt(prior.RequestId, run.Id, prior.MessageEventId,
                    prior.AcceptedRunRevision, prior.AcceptedAt);
            }
            if (run.Revision != request.ExpectedRunRevision || run.Status != WorkflowStatus.Waiting ||
                run.CancelRequested || run.Questions is not null || run.LocalChildQuestionRelay is not null ||
                run.Effect is not null || run.WaitingForRunIds.Count != 1 ||
                run.OwnerMessages.Any(entry => entry.Outcome is null))
                throw Conflict("The exact waiting workflow is not ready for an owner message.");
            // The owner generation and reply consume two steps and at most one minute of
            // active effect time. Leave a model decision and completion step plus one
            // normal generation window for the already accepted child-work continuation.
            if (run.OwnerMessages.Count >= 16 || run.Steps > run.Submission.EffectiveStepLimit - 4 ||
                run.Submission.ActiveTimeLimitSeconds * 1000L - run.ActiveMilliseconds < 120_000)
                throw Conflict("The waiting workflow has no remaining owner-reply capacity.");
            ValidateChildren(connection, transaction, run, run.WaitingForRunIds);
            var child = Required(connection, transaction, run.WaitingForRunIds[0]);
            if (child.IsTerminal || child.Questions is not null || child.CancelRequested)
                throw Conflict("The child outcome or question is ready; refresh the waiting workflow first.");
            var acceptedAt = DateTimeOffset.UtcNow;
            var message = Append(connection, transaction, run, CerebralEventTypes.Message,
                new(EventActorKind.User), [new TextContentPart(request.Text)],
                new(ModelInclusion.Required), new(EventSourceKind.User),
                Element(new { ownerMessageRequestId = request.RequestId }));
            var acceptedRevision = checked(run.Revision + 1);
            var entry = new WorkflowOwnerMessageEntry(request.RequestId, digest, message.Id,
                acceptedRevision, acceptedAt, run.WaitingForRunIds[0]);
            run = run with
            {
                OwnerMessages = run.OwnerMessages.Append(entry).ToArray(),
                Status = WorkflowStatus.Queued,
                WaitingReason = null,
                Signal = new(WorkflowSignalKind.OwnerMessage,
                    Element(new { requestId = request.RequestId, text = request.Text,
                        waitingForRunIds = run.WaitingForRunIds }))
            };
            var saved = Save(connection, transaction, run, "owner.message.accepted");
            return new WorkflowOwnerMessageReceipt(entry.RequestId, saved.Id, entry.MessageEventId,
                entry.AcceptedRunRevision, entry.AcceptedAt);
        });
    }

    private static (WorkflowRun Run, CommittedOutputContext? Output) ApplyOwnerReply(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowRun run,
        ReplyWhileWaiting reply, ResponseOutputOutcome? response)
    {
        Identifier(reply.RequestId, nameof(reply.RequestId));
        var success = reply.Text is not null && reply.Error is null;
        if ((reply.Text is null) == (reply.Error is null) ||
            success && string.IsNullOrWhiteSpace(reply.Text))
            throw new ArgumentException("An owner reply must contain either confirmed text or one failure reason.", nameof(reply));
        if (success) Text(reply.Text, nameof(reply.Text), 32768, required: true);
        else Text(reply.Error, nameof(reply.Error), 2048, required: true);
        var pending = run.OwnerMessages.LastOrDefault();
        if (pending is null || pending.RequestId != reply.RequestId || pending.Outcome is not null ||
            run.WaitingForRunIds.Count != 1 || pending.WaitingForRunId != run.WaitingForRunIds[0])
            throw Conflict("The owner message is missing or already settled.");
        ValidateChildren(connection, transaction, run, run.WaitingForRunIds);
        CommittedOutputContext? output = null;
        if (success)
        {
            var original = new ContentPart[] { new TextContentPart(reply.Text!) };
            if (response is null)
            {
                var saved = Append(connection, transaction, run, CerebralEventTypes.Message,
                    FrozenSubmissionAgent(run.Submission), original,
                    new(ModelInclusion.Evidence, HumanVisibility.Transcript),
                    new(EventSourceKind.Service, "cerebral.engine"),
                    Element(new { ownerMessageRequestId = reply.RequestId }));
                output = new(run.Id, saved, saved, []);
            }
            else
            {
                ValidateResponse(response, run, original);
                if (!response.Snapshot.Derived)
                {
                    var saved = Append(connection, transaction, run, CerebralEventTypes.Message,
                        FrozenSubmissionAgent(run.Submission), response.Snapshot.Content,
                        new(ModelInclusion.Evidence, response.Snapshot.HumanVisibility),
                        new(EventSourceKind.Service, "cerebral.engine"),
                        Element(new { ownerMessageRequestId = reply.RequestId }));
                    output = new(run.Id, saved, saved, response.Snapshot.InvokedHooks);
                }
                else
                {
                    var source = Append(connection, transaction, run, CerebralEventTypes.Message,
                        FrozenSubmissionAgent(run.Submission), response.Snapshot.OriginalContent,
                        response.Snapshot.OriginalProjection with { Human = HumanVisibility.Hidden },
                        new(EventSourceKind.Service, "cerebral.engine"),
                        Element(new { ownerMessageRequestId = reply.RequestId }));
                    var presentation = Append(connection, transaction, run, CerebralEventTypes.Message,
                        FrozenSubmissionAgent(run.Submission), response.Snapshot.Content,
                        new(ModelInclusion.Never, response.Snapshot.HumanVisibility,
                            response.Snapshot.OriginalProjection.Retention),
                        new(EventSourceKind.Service, "cerebral.engine"),
                        Element(new { contract = ResponseOutputHookContract.Id,
                            version = ResponseOutputHookContract.Version, sourceEventId = source.Id,
                            hooks = response.Snapshot.InvokedHooks, ownerMessageRequestId = reply.RequestId }), source.Id);
                    output = new(run.Id, source, presentation, response.Snapshot.InvokedHooks);
                }
            }
        }
        else
        {
            if (response is not null) throw new ArgumentException("A failed owner reply cannot carry presentation output.", nameof(response));
            Append(connection, transaction, run, "workflow.owner.reply.failed",
                new(EventActorKind.Service, "cerebral.engine"),
                [new TextContentPart(reply.Error!)],
                new(ModelInclusion.OnDemand, HumanVisibility.Activity),
                new(EventSourceKind.Service, "cerebral.engine"),
                Element(new { ownerMessageRequestId = reply.RequestId }));
        }
        var entries = run.OwnerMessages.ToArray();
        entries[^1] = pending with { SettledAt = DateTimeOffset.UtcNow, Outcome = success ? "replied" : "failed" };
        return (run with
        {
            OwnerMessages = entries, Status = WorkflowStatus.Waiting,
            WaitingReason = success ? "Waiting for child agents." : "Owner reply failed; child work remains pending.",
            Signal = new(WorkflowSignalKind.Start, WorkflowContract.EmptyObject)
        }, output);
    }
}
