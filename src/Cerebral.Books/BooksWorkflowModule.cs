using System.Text.Json;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Books;

/// <summary>Trusted Books adapters; effect IDs come from the engine, never generated model arguments.</summary>
public sealed class BooksWorkflowModule(BookLibrary library) : IWorkflowModule
{
    public string Id => "pegasus.books";
    public IReadOnlyList<IWorkflowDefinition> Workflows { get; } =
        [new BooksChapterWorkflow(), new BooksCanonDecisionWorkflow()];
    public IReadOnlyList<IWorkflowCommandHandler> Commands { get; } =
    [
        new BooksWorkflowContextProvider(library),
        new BookHandler(library, BooksChapterWorkflow.Prepare, false),
        new BookHandler(library, BooksChapterWorkflow.Commit, true),
        new BookHandler(library, BooksChapterWorkflow.ReviewPrepare, false),
        new BookHandler(library, BooksChapterWorkflow.ReviewCommit, true),
        new BookHandler(library, BooksChapterWorkflow.RepairPrepare, false),
        new BookHandler(library, BooksChapterWorkflow.RepairCommit, true),
        new CanonHandler(library, BooksCanonDecisionWorkflow.Prepare),
        new CanonHandler(library, BooksCanonDecisionWorkflow.Accept),
        new CanonHandler(library, BooksCanonDecisionWorkflow.Reject)
    ];

    private sealed class BookHandler : IWorkflowCommandHandler
    {
        private readonly BookLibrary library;
        public WorkflowCommandDescriptor Descriptor { get; }
        public BookHandler(BookLibrary library, string id, bool writes)
        {
            this.library = library;
            var (description, schema, capabilities) = id switch
            {
                BooksChapterWorkflow.Prepare => ("Read a revision-bound chapter and exact selected Bible context.",
                    new BooksChapterWorkflow().Descriptor.InputSchema, new[] { "book.read" }),
                BooksChapterWorkflow.Commit => ("Save one complete bounded generated passage with explicit scene outcome.",
                    Schema(["bookId", "chapterId", "sceneId", "expectedRevision", "context", "content", "completeScene", "completionReason"]),
                    new[] { "book.read", "book.chapter.write" }),
                BooksChapterWorkflow.ReviewPrepare => ("Read a bounded complete passage batch for a revision-bound chapter audit.",
                    Schema(["input", "expectedRevision", "cursor"]), new[] { "book.read" }),
                BooksChapterWorkflow.RepairPrepare => ("Read an exact audit-bound passage and its adjacent context for repair.",
                    Schema(["input", "expectedRevision", "afterRevision"]), new[] { "book.read", "book.chapter.audit" }),
                BooksChapterWorkflow.RepairCommit => ("Replace only the prepared passage and retain current audit repair evidence atomically.",
                    Schema(["bookId", "preparation", "content", "maximumWords"]), new[] { "book.read", "book.chapter.write", "book.chapter.audit" }),
                _ => ("Commit a complete review batch and its findings using the engine effect receipt.",
                    Schema(["bookId", "assessment"]), new[] { "book.read", "book.chapter.audit" })
            };
            Descriptor = new(id, 1, description, schema, BooksChapterWorkflow.Parse("""{"type":"object"}"""),
                capabilities, writes ? WorkflowReplayPolicy.Idempotent : WorkflowReplayPolicy.Never);
        }
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                object result = Descriptor.Id switch
                {
                    BooksChapterWorkflow.Prepare => Prepare(BooksChapterWorkflow.Read<BooksChapterWorkflowInput>(context.Arguments)),
                    BooksChapterWorkflow.Commit => Commit(BooksChapterWorkflow.Read<BooksPassageCommit>(context.Arguments), context.EffectId),
                    BooksChapterWorkflow.ReviewPrepare => Review(BooksChapterWorkflow.Read<BooksReviewPrepare>(context.Arguments)),
                    BooksChapterWorkflow.ReviewCommit => CommitReview(BooksChapterWorkflow.Read<BooksReviewCommit>(context.Arguments), context.EffectId),
                    BooksChapterWorkflow.RepairPrepare => PrepareRepair(BooksChapterWorkflow.Read<BooksRepairPrepare>(context.Arguments)),
                    BooksChapterWorkflow.RepairCommit => CommitRepair(BooksChapterWorkflow.Read<BooksRepairCommit>(context.Arguments), context.EffectId),
                    _ => throw new ArgumentException("Unknown Books workflow effect.")
                };
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    BooksChapterWorkflow.Element(result), ProviderReceiptId: context.EffectId));
            }
            catch (BookWorkflowConflictException error)
            {
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Failed,
                    BooksChapterWorkflow.Element(new { failureKind = "stale-preparation" }), Error: error.Message));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException)
            {
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Failed, Error: error.Message));
            }
        }
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A reread may safely prepare current data; a write must only inspect its original receipt.
            if (Descriptor.Id is BooksChapterWorkflow.Prepare or BooksChapterWorkflow.ReviewPrepare or BooksChapterWorkflow.RepairPrepare)
                return ExecuteAsync(context, cancellationToken);
            object? receipt;
            if (Descriptor.Id == BooksChapterWorkflow.Commit)
            {
                var args = BooksChapterWorkflow.Read<BooksPassageCommit>(context.Arguments);
                receipt = library.GetWorkflowWriteReceipt(args.BookId, args.ChapterId, context.EffectId);
            }
            else if (Descriptor.Id == BooksChapterWorkflow.RepairCommit)
            {
                var args = BooksChapterWorkflow.Read<BooksRepairCommit>(context.Arguments);
                receipt = library.FindWorkflowRepairReceipt(args.BookId, context.EffectId, args.Preparation, args.Content, 100, args.MaximumWords);
            }
            else
            {
                var args = BooksChapterWorkflow.Read<BooksReviewCommit>(context.Arguments);
                receipt = library.FindWorkflowReviewReceipt(args.BookId, context.EffectId, args.Assessment);
            }
            return Task.FromResult(receipt is null
                ? new WorkflowCommandResult(WorkflowEffectState.Unknown, Error: "Books has no committed receipt for this effect; reconciliation did not replay it.")
                : new WorkflowCommandResult(WorkflowEffectState.Succeeded, BooksChapterWorkflow.Element(receipt), ProviderReceiptId: context.EffectId));
        }
        private BooksChapterPreparation Prepare(BooksChapterWorkflowInput input)
        {
            var binding = library.PrepareWorkflowContext(input.BookId, input.ChapterId,
                input.RecordIds ?? [], input.MaximumContextUtf8Bytes);
            var snapshot = library.PrepareWorkflowChapter(input.BookId, input.ChapterId, binding);
            var review = snapshot.Chapter.Scenes.All(x => x.Status == "complete")
                ? library.GetWorkflowReviewStatus(input.BookId, input.ChapterId, snapshot.ChapterRevision, binding) : null;
            return new(snapshot, review);
        }
        private BookWorkflowWriteReceipt Commit(BooksPassageCommit args, string effectId)
        {
            ArgumentNullException.ThrowIfNull(args.Context);
            if (args.Content is null || System.Text.Encoding.UTF8.GetByteCount(args.Content) > 12000)
                throw new ArgumentException("A workflow passage is limited to 12000 UTF8 bytes so complete review boundaries remain bounded.");
            return library.CommitWorkflowPassage(args.BookId, args.ChapterId, args.SceneId, args.ExpectedRevision,
                effectId, args.Content, args.CompleteScene, args.CompletionReason, 100, 220, args.Context);
        }
        private BookWorkflowReviewPreparation Review(BooksReviewPrepare args) =>
            library.PrepareWorkflowReview(args.Input.BookId, args.Input.ChapterId, args.ExpectedRevision,
                args.Cursor, 32768, args.Input.RecordIds, args.Input.MaximumContextUtf8Bytes);
        private BookWorkflowReviewCommitReceipt CommitReview(BooksReviewCommit args, string effectId) =>
            library.CommitWorkflowReview(args.BookId, effectId, args.Assessment);

        private BookWorkflowRepairPreparation PrepareRepair(BooksRepairPrepare args) =>
            library.PrepareWorkflowRepair(args.Input.BookId, args.Input.ChapterId, args.ExpectedRevision,
                args.AfterRevision, args.Input.RecordIds, args.Input.MaximumContextUtf8Bytes);
        private BookWorkflowWriteReceipt CommitRepair(BooksRepairCommit args, string effectId)
        {
            if (args.Content is null || System.Text.Encoding.UTF8.GetByteCount(args.Content) > 12000)
                throw new ArgumentException("A repaired passage is limited to 12000 UTF8 bytes so complete review boundaries remain bounded.");
            if (args.MaximumWords is < 100 or > 1000)
                throw new ArgumentOutOfRangeException(nameof(args.MaximumWords), "A workflow repair word ceiling must be between 100 and 1000 words.");
            return library.CommitWorkflowRepair(args.BookId, effectId, args.Preparation, args.Content, 100, args.MaximumWords);
        }

        private static JsonElement Schema(string[] required) => BooksChapterWorkflow.Element(new
        {
            type = "object", properties = required.ToDictionary(x => x, _ => new { }),
            required, additionalProperties = false
        });
    }

    /// <summary>
    /// Package-private workflow effects. They are not Books tools or owner commands, and the handler
    /// requires the exact canon workflow binding plus the Engine-injected run identity.
    /// </summary>
    private sealed class CanonHandler : IWorkflowCommandHandler
    {
        private readonly BookLibrary library;
        public WorkflowCommandDescriptor Descriptor { get; }

        public CanonHandler(BookLibrary library, string id)
        {
            this.library = library;
            var preparing = id == BooksCanonDecisionWorkflow.Prepare;
            var input = preparing
                ? new BooksCanonDecisionWorkflow().Descriptor.InputSchema
                : BooksChapterWorkflow.Parse("""
                    {"type":"object","properties":{
                      "bookId":{"type":"string","minLength":1,"maxLength":128},
                      "proposalId":{"type":"integer","minimum":1},
                      "questionSetId":{"type":"string","minLength":32,"maxLength":32},
                      "answeredQuestionRevision":{"type":"integer","minimum":2,"maximum":2}
                    },"required":["bookId","proposalId","questionSetId","answeredQuestionRevision"],
                    "additionalProperties":false}
                    """);
            var description = id switch
            {
                BooksCanonDecisionWorkflow.Prepare => "Persist one immutable revision-bound canon section proposal.",
                BooksCanonDecisionWorkflow.Accept => "Atomically record the authenticated owner acceptance and apply its exact canon patch.",
                BooksCanonDecisionWorkflow.Reject => "Atomically record the authenticated owner rejection without changing canon.",
                _ => throw new ArgumentException("Unknown Books canon workflow effect.", nameof(id))
            };
            Descriptor = new(id, 1, description, input,
                BooksChapterWorkflow.Parse("""{"type":"object"}"""),
                ["book.read", "book.propose", "book.story.write"], WorkflowReplayPolicy.Idempotent);
        }

        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                ValidateWorkflowBinding(context);
                object result;
                if (Descriptor.Id == BooksCanonDecisionWorkflow.Prepare)
                {
                    var input = BooksChapterWorkflow.Read<BooksCanonDecisionInput>(context.Arguments);
                    result = library.PrepareCanonSectionPatch(input.BookId, input.TargetSectionId,
                        input.ExpectedTargetRevision, context.EffectId, input.ProposalTitle,
                        input.ReplacementTitle, input.ReplacementBody);
                }
                else
                {
                    var input = BooksChapterWorkflow.Read<BooksCanonWorkflowDecisionInput>(context.Arguments);
                    var decision = Descriptor.Id == BooksCanonDecisionWorkflow.Accept ? "accepted" : "rejected";
                    var authority = new BookCanonDecisionAuthority("owner", context.RunId!,
                        input.QuestionSetId, input.AnsweredQuestionRevision);
                    result = library.CommitCanonDecision(input.BookId, input.ProposalId,
                        context.EffectId, decision, authority);
                }
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    BooksChapterWorkflow.Element(result), ProviderReceiptId: context.EffectId));
            }
            catch (BookWorkflowConflictException error)
            {
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Failed,
                    BooksChapterWorkflow.Element(new { failureKind = "stale-canon-target" }),
                    Error: error.Message));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                                          UnauthorizedAccessException or JsonException)
            {
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Failed,
                    Error: error.Message));
            }
        }

        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                ValidateWorkflowBinding(context);
                object? receipt;
                if (Descriptor.Id == BooksCanonDecisionWorkflow.Prepare)
                {
                    var input = BooksChapterWorkflow.Read<BooksCanonDecisionInput>(context.Arguments);
                    receipt = library.FindCanonPatchProposal(input.BookId, input.TargetSectionId,
                        input.ExpectedTargetRevision, context.EffectId, input.ProposalTitle,
                        input.ReplacementTitle, input.ReplacementBody);
                }
                else
                {
                    var input = BooksChapterWorkflow.Read<BooksCanonWorkflowDecisionInput>(context.Arguments);
                    var decision = Descriptor.Id == BooksCanonDecisionWorkflow.Accept ? "accepted" : "rejected";
                    var authority = new BookCanonDecisionAuthority("owner", context.RunId!,
                        input.QuestionSetId, input.AnsweredQuestionRevision);
                    receipt = library.FindCanonDecisionReceipt(input.BookId, input.ProposalId,
                        context.EffectId, decision, authority);
                }
                return Task.FromResult(receipt is null
                    ? new WorkflowCommandResult(WorkflowEffectState.Unknown,
                        Error: "Books has no committed receipt for this canon effect; reconciliation did not replay it.")
                    : new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                        BooksChapterWorkflow.Element(receipt), ProviderReceiptId: context.EffectId));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                                          UnauthorizedAccessException or JsonException)
            {
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Failed,
                    Error: error.Message));
            }
        }

        private static void ValidateWorkflowBinding(WorkflowCommandContext context)
        {
            if (context.RunId is null ||
                context.Submission.DefinitionId != BooksCanonDecisionWorkflow.Id ||
                context.Submission.DefinitionVersion != BooksCanonDecisionWorkflow.Version)
                throw new UnauthorizedAccessException("Canon decision effects require the exact Engine-owned Books workflow binding.");
        }
    }
}
