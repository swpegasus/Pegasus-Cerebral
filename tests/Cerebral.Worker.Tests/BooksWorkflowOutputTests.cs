using System.Text.Json;
using Cerebral.Books;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Context;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Controlled model output against real Books transitions, handlers and disposable SQLite.</summary>
public static class BooksWorkflowOutputTests
{
    private const string Generate = "cerebral.host:generate";
    private const string Commit = "pegasus.books:chapter.commit";
    private const string ReviewCommit = "pegasus.books:review.commit";

    public static async Task RunAsync()
    {
        var temporaryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var root = Path.GetFullPath(Path.Combine(temporaryRoot, "cerebral-books-output-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var checks = 0;
        void Check(bool valid, string label)
        {
            if (!valid) throw new InvalidOperationException("FAIL: " + label);
            checks++;
        }
        try
        {
            var library = new BookLibrary(root);
            var module = new BooksWorkflowModule(library);
            var definition = module.Workflows.Single(item => item.Descriptor.Id == BooksChapterWorkflow.Id);
            var sequence = 0;
            string EffectId() => "output-effect-" + ++sequence;
            IWorkflowCommandHandler Handler(string id) => module.Commands.Single(command => command.Descriptor.Id == id);
            var contextProviderId = module.Commands.Single(command => command is IContextProviderCommandHandler).Descriptor.Id;
            static InvokeWorkflowCommand Invocation(WorkflowStep step) => step.Next as InvokeWorkflowCommand
                ?? throw new InvalidOperationException("The fixture expected an actual command transition.");
            WorkflowSubmission Submission(string name, string bookId, long chapterId) => new(
                name, name + "-chat", "author", BooksChapterWorkflow.Id, BooksChapterWorkflow.Version,
                "Write and review the planned chapter.", null,
                CerebralJson.Element(new BooksChapterWorkflowInput(bookId, chapterId)),
                WorkflowContract.EmptyObject, StepLimit: 32);
            WorkflowStep Outcome(WorkflowSubmission submission, WorkflowStep requested, WorkflowCommandResult result, string? effectId = null)
            {
                var command = Invocation(requested);
                return definition.Advance(new()
                {
                    Id = submission.RequestId, Submission = submission, State = requested.State,
                    Signal = new(WorkflowSignalKind.EffectResult, WorkflowContract.EmptyObject),
                    Effect = new(effectId ?? EffectId(), command.CommandId, command.CommandVersion, command.Arguments,
                        command.CommandId == Generate ? WorkflowReplayPolicy.Never : Handler(command.CommandId).Descriptor.ReplayPolicy,
                        result.State, result.Data, result.Error, result.ProviderReceiptId)
                });
            }
            WorkflowStep ModelOutput(WorkflowSubmission submission, WorkflowStep generation, string text,
                ModelGenerationFinish finish = ModelGenerationFinish.Stop, bool omitted = false) =>
                Outcome(submission, generation, new(WorkflowEffectState.Succeeded, CerebralJson.Element(new
                {
                    generation = new ModelGenerationResult(finish, text), outputOmitted = omitted
                })));
            async Task<WorkflowCommandResult> Execute(WorkflowSubmission submission,
                InvokeWorkflowCommand command, string effect)
            {
                var handler = Handler(command.CommandId);
                var result = await handler.ExecuteAsync(
                    new(effect, submission, command.Arguments) { RunId = submission.RequestId }, deadline.Token);
                if (handler is IContextProviderCommandHandler provider &&
                    result is { State: WorkflowEffectState.Succeeded, Data: { } data })
                {
                    var request = CerebralJson.Read<ContextProviderRequest>(command.Arguments);
                    var resolution = CerebralJson.Read<ContextProviderResolution>(data);
                    var normalized = ContextProviderNormalizer.Normalize(provider.Provider, request, resolution,
                        effect, result.ProviderReceiptId ?? effect);
                    result = result with { Data = CerebralJson.Element(normalized) };
                }
                return result;
            }
            async Task<WorkflowStep> AdvanceToGenerate(WorkflowSubmission submission, WorkflowStep step)
            {
                // The draft path needs chapter and provider preparation; an already-written chapter
                // also needs the real bounded review preparation. No private state is invented.
                for (var count = 0; count < 4; count++)
                {
                    var command = Invocation(step);
                    if (command.CommandId == Generate) return step;
                    var effect = EffectId();
                    var result = await Execute(submission, command, effect);
                    Check(result.State == WorkflowEffectState.Succeeded, "The real Books handler prepares the requested fixture.");
                    step = Outcome(submission, step, result, effect);
                }
                Check(Invocation(step).CommandId == Generate, "Preparation reaches bounded generation.");
                return step;
            }
            Task<WorkflowStep> Prepare(WorkflowSubmission submission) => AdvanceToGenerate(submission,
                definition.Advance(new() { Id = submission.RequestId, Submission = submission }));
            async Task RejectThree(WorkflowSubmission submission, WorkflowStep ready, string label, string output,
                ModelGenerationFinish finish = ModelGenerationFinish.Stop, bool omitted = false)
            {
                var next = ready;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    next = ModelOutput(submission, next, output, finish, omitted);
                    if (attempt < 2)
                    {
                        Check(next.Next is InvokeWorkflowCommand invocation && invocation.CommandId == contextProviderId,
                            label + " re-resolves exact context before bounded regeneration and never requests a Books write.");
                        next = await AdvanceToGenerate(submission, next);
                    }
                    else
                        Check(next.Next is CompleteWorkflow { Success: false },
                            label + " stops after the original generation and two retries.");
                }
            }

            var book = library.Create("Output rejection fixture", null, null);
            var chapter = library.PlanChapter(book.Id, 1, "Unwritten scene", "Resolve a concrete local problem.", 500,
                [("Scene", "Resolve the local problem without inventing canon.", 500)]);
            var submission = Submission("output-draft", book.Id, chapter.ChapterId);
            var draftReady = await Prepare(submission);
            var prose = Prose("arrival", 150);
            var validDraft = Draft(prose);
            var quotedProse = JsonSerializer.Serialize(prose);
            var rejectedDrafts = new (string Label, string Text)[]
            {
                ("Missing required decision", """{"content":""" + quotedProse + ""","completionReason":""}"""),
                ("Duplicate content", """{"content":""" + quotedProse + ""","content":""" + quotedProse + ""","completeScene":false,"completionReason":""}"""),
                ("Wrong field case", """{"Content":""" + quotedProse + ""","completeScene":false,"completionReason":""}"""),
                ("Null content", """{"content":null,"completeScene":false,"completionReason":""}"""),
                ("Malformed JSON", "{"),
                ("Malformed Unicode", """{"content":"\uD800","completeScene":false,"completionReason":""}"""),
                ("Control character", Draft(prose + "\0")),
                ("Too few words", Draft(Prose("short", 99))),
                ("Too many words", Draft(Prose("long", 221))),
                ("Literal JSON escape text", Draft(Prose("escaped", 100) + " \\n End.")),
                ("Oversized UTF8 prose", Draft(Prose(new string('é', 60), 100))),
                ("Oversized response", new string(' ', 65 * 1024) + validDraft),
                ("Inconsistent scene decision", JsonSerializer.Serialize(new
                    { content = prose, completeScene = false, completionReason = "This reason would imply completion." }))
            };
            foreach (var item in rejectedDrafts)
                await RejectThree(submission, draftReady, item.Label, item.Text);
            await RejectThree(submission, draftReady, "Length-ended response", validDraft, ModelGenerationFinish.Length);
            await RejectThree(submission, draftReady, "Host-omitted response", validDraft, omitted: true);
            Check(library.ChapterStatus(book.Id, chapter.ChapterId).WrittenWords == 0,
                "Rejected model output leaves the real manuscript untouched.");

            var unsentCommit = ModelOutput(submission, draftReady, validDraft);
            Check(unsentCommit.Next is InvokeWorkflowCommand { CommandId: Commit },
                "A valid draft reaches the actual commit action.");
            var unsent = Invocation(unsentCommit);
            var absent = await Handler(Commit).ReconcileAsync(
                new("missing-output-receipt", submission, unsent.Arguments) { RunId = submission.RequestId }, deadline.Token);
            Check(absent.State == WorkflowEffectState.Unknown &&
                  library.ChapterStatus(book.Id, chapter.ChapterId).WrittenWords == 0,
                "An absent receipt stays unknown; reconciliation never executes its valid write arguments.");

            var reviewBook = library.Create("Review rejection fixture", null, null);
            var reviewChapter = library.PlanChapter(reviewBook.Id, 1, "Completed scene", "Review one saved movement.", 500,
                [("Scene", "Finish the local movement before review.", 500)]);
            var reviewPassage = library.AppendChapterPassage(reviewBook.Id, reviewChapter.ChapterId,
                reviewChapter.Scenes[0].Id, "review-seed", Prose("review", 150));
            library.CompleteChapterScene(reviewBook.Id, reviewChapter.ChapterId, reviewChapter.Scenes[0].Id,
                "The fixture scene has reached its explicit natural ending.");
            var audit = library.RecordChapterAudit(reviewBook.Id, reviewChapter.ChapterId, "passage", "Unresolved issue",
                "This issue has not been repaired.", "Apply a real repair before resolving it.", "major", [reviewPassage.PassageId]);
            var reviewSubmission = Submission("output-review", reviewBook.Id, reviewChapter.ChapterId);
            var reviewReady = await Prepare(reviewSubmission);
            var reviewSchema = Invocation(reviewReady).Arguments.GetProperty("responseSchema").GetProperty("properties");
            Check(reviewSchema.GetProperty("resolutions").GetProperty("maxItems").GetInt32() == 0,
                "An initial review with no applied repairs cannot generate audit resolutions.");
            Check(reviewSchema.GetProperty("findings").GetProperty("items").GetProperty("properties").GetProperty("passageIds")
                    .GetProperty("items").GetProperty("enum").EnumerateArray().Select(x => x.GetInt64()).SequenceEqual([reviewPassage.PassageId]),
                "The review schema limits findings to the actual visible passage identities.");
            await RejectThree(reviewSubmission, reviewReady, "Invented audit resolution",
                """{"findings":[],"resolutions":[{"auditId":999999,"disposition":"repaired","resolution":"Invented."}],"note":"Cannot fabricate repair evidence."}""");
            var declined = JsonSerializer.Serialize(new
            {
                findings = Array.Empty<object>(),
                resolutions = new[] { new { auditId = audit.Id, disposition = "declined", resolution = "The model chose to dismiss this." } },
                note = "This must not certify the chapter."
            });
            await RejectThree(reviewSubmission, reviewReady, "Model-declined audit", declined);
            await RejectThree(reviewSubmission, reviewReady, "Null review findings",
                """{"findings":null,"resolutions":[],"note":"No valid review array."}""");
            await RejectThree(reviewSubmission, reviewReady, "Missing review note", """{"findings":[],"resolutions":[]}""");
            await RejectThree(reviewSubmission, reviewReady, "Nested duplicate review field",
                """{"findings":[],"resolutions":[{"auditId":""" + audit.Id +
                ""","disposition":"repaired","disposition":"declined","resolution":"Ambiguous decision."}],"note":"Ambiguous review."}""");
            var reviewPreparation = CerebralJson.Read<BookWorkflowReviewPreparation>(reviewReady.State.GetProperty("review"));
            var forgedAssessment = new BookWorkflowReviewAssessment(reviewChapter.ChapterId, reviewPreparation.ChapterRevision,
                reviewPreparation.AllPassageIds, reviewPreparation.BatchStartIndex, reviewPreparation.NextPassageIndex,
                reviewPreparation.MaximumBatchUtf8Bytes, reviewPreparation.Context, [audit.Id], [],
                [new(audit.Id, "declined", "A model cannot make this owner decision.")], "Invalid direct handler attempt.");
            var refusedDecision = await Handler(ReviewCommit).ExecuteAsync(
                new("declined-handler-receipt", reviewSubmission,
                    CerebralJson.Element(new { bookId = reviewBook.Id, assessment = forgedAssessment }))
                { RunId = reviewSubmission.RequestId }, deadline.Token);
            Check(refusedDecision.State == WorkflowEffectState.Failed &&
                  library.ListChapterAudits(reviewBook.Id, reviewChapter.ChapterId, "open", 10).Single().Id == audit.Id,
                "The real handler also rejects a direct declined decision and preserves the unresolved audit.");

            var duplicateBook = library.Create("Semantic retry fixture", null, null);
            var duplicateChapter = library.PlanChapter(duplicateBook.Id, 1, "Partial scene", "Continue without repetition.", 500,
                [("Scene", "Continue the same movement with new material.", 500)]);
            var repeated = Prose("repeated", 150);
            library.AppendChapterPassage(duplicateBook.Id, duplicateChapter.ChapterId, duplicateChapter.Scenes[0].Id,
                "duplicate-seed", repeated);
            var beforeDuplicate = library.PrepareWorkflowChapter(duplicateBook.Id, duplicateChapter.ChapterId);
            var duplicateSubmission = Submission("output-duplicate", duplicateBook.Id, duplicateChapter.ChapterId);
            var duplicateStep = await Prepare(duplicateSubmission);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var commitStep = ModelOutput(duplicateSubmission, duplicateStep, Draft(repeated));
                var command = Invocation(commitStep);
                Check(command.CommandId == Commit, "A structurally valid repeated passage reaches semantic admission.");
                var effect = EffectId();
                var rejected = await Handler(Commit).ExecuteAsync(
                    new(effect, duplicateSubmission, command.Arguments) { RunId = duplicateSubmission.RequestId }, deadline.Token);
                Check(rejected.State == WorkflowEffectState.Failed &&
                      rejected.Error?.Contains("duplicat", StringComparison.OrdinalIgnoreCase) == true &&
                      library.GetWorkflowWriteReceipt(duplicateBook.Id, duplicateChapter.ChapterId, effect) is null,
                    "Duplicate admission returns a confirmed failure without a committed receipt.");
                duplicateStep = Outcome(duplicateSubmission, commitStep, rejected, effect);
                Check(attempt < 2
                        ? duplicateStep.Next is InvokeWorkflowCommand invocation && invocation.CommandId == contextProviderId
                        : duplicateStep.Next is CompleteWorkflow { Success: false },
                    "Semantic commit failures share the bounded retry allowance and re-resolve context instead of resetting it.");
                if (attempt < 2) duplicateStep = await AdvanceToGenerate(duplicateSubmission, duplicateStep);
            }
            var afterDuplicate = library.PrepareWorkflowChapter(duplicateBook.Id, duplicateChapter.ChapterId);
            Check(afterDuplicate.ChapterRevision == beforeDuplicate.ChapterRevision &&
                  afterDuplicate.Chapter.PassageIds.SequenceEqual(beforeDuplicate.Chapter.PassageIds) &&
                  afterDuplicate.Chapter.WrittenWords == beforeDuplicate.Chapter.WrittenWords,
                "All rejected semantic attempts preserve the original manuscript and revision.");

            var uncertainBook = library.Create("Lost acknowledgement fixture", null, null);
            var uncertainChapter = library.PlanChapter(uncertainBook.Id, 1, "One durable movement", "Complete and review one scene.", 500,
                [("Scene", "Complete one concrete local outcome.", 500)]);
            var uncertainSubmission = Submission("output-uncertain", uncertainBook.Id, uncertainChapter.ChapterId);
            var lostReply = new LostReplyModule(module);
            var model = new ModelFixture();
            var journalPath = Path.Combine(root, "workflow-output-engine.db");
            var store = new WorkflowStore(new EventJournal(journalPath));
            var registry = new WorkflowRegistry([lostReply, model]);
            static bool PermitBooks(WorkflowSubmission _, IReadOnlyList<string> capabilities) =>
                capabilities.All(value => value is "book.read" or "book.chapter.write" or "book.chapter.audit");
            var runtime = new WorkflowRuntime(store, registry, PermitBooks);
            var accepted = store.Submit(uncertainSubmission);
            var uncertain = await runtime.RunAsync(accepted.Id, deadline.Token);
            var originalEffect = uncertain.Effect?.Id;
            Check(uncertain.Status == WorkflowStatus.Waiting && uncertain.Effect is { State: WorkflowEffectState.Unknown, CommandId: Commit } &&
                  lostReply.WriteCalls == 1 && model.Calls == 1 &&
                  library.ChapterStatus(uncertainBook.Id, uncertainChapter.ChapterId).PassageIds.Count == 1,
                "A lost acknowledgement preserves the real committed passage and the original unknown effect.");
            var restartedStore = new WorkflowStore(new EventJournal(journalPath));
            var restarted = new WorkflowRuntime(restartedStore, registry, PermitBooks);
            var stillUnknown = await restarted.RunAsync(accepted.Id, deadline.Token);
            Check(stillUnknown.Effect?.Id == originalEffect && stillUnknown.Effect?.State == WorkflowEffectState.Unknown &&
                  lostReply.WriteCalls == 1 && model.Calls == 1,
                "Restart does not regenerate or replay the uncertain Books write.");
            var reconciled = await restarted.ReconcileAsync(accepted.Id, deadline.Token);
            Check(reconciled.Effect?.Id == originalEffect && reconciled.Effect?.State == WorkflowEffectState.Succeeded &&
                  reconciled.Effect?.ProviderReceiptId == originalEffect && lostReply.ReconcileCalls == 1 && lostReply.WriteCalls == 1,
                "Reconciliation recovers the exact original receipt without another write.");
            var complete = await restarted.RunAsync(accepted.Id, deadline.Token);
            Check(complete.Status == WorkflowStatus.Completed && lostReply.WriteCalls == 1 && model.Calls == 2 &&
                  library.ChapterStatus(uncertainBook.Id, uncertainChapter.ChapterId).PassageIds.Count == 1,
                "Only after reconciliation does the workflow continue to its actual chapter review.");
            Console.WriteLine($"Books workflow output: {checks} checks passed (controlled model output, real handlers and SQLite; no model inference).");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (!string.Equals(Path.GetDirectoryName(root), temporaryRoot, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(root).StartsWith("cerebral-books-output-", StringComparison.Ordinal))
                throw new InvalidOperationException("The owned Books output fixture cleanup path is invalid.");
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string Prose(string prefix, int words) =>
        string.Join(' ', Enumerable.Range(1, words).Select(index => prefix + index)) + ".";
    private static string Draft(string content, bool complete = false) => JsonSerializer.Serialize(new
        { content, completeScene = complete, completionReason = complete ? "The local scene outcome is fulfilled." : "" });

    private sealed class LostReplyModule(BooksWorkflowModule inner) : IWorkflowModule
    {
        public string Id => inner.Id;
        public int WriteCalls { get; private set; }
        public int ReconcileCalls { get; private set; }
        public IReadOnlyList<IWorkflowDefinition> Workflows => inner.Workflows;
        public IReadOnlyList<IWorkflowCommandHandler> Commands => inner.Commands.Select(handler =>
            handler.Descriptor.Id == Commit ? (IWorkflowCommandHandler)new LostReplyHandler(this, handler) : handler).ToArray();
        private sealed class LostReplyHandler(LostReplyModule owner, IWorkflowCommandHandler innerHandler) : IWorkflowCommandHandler
        {
            public WorkflowCommandDescriptor Descriptor => innerHandler.Descriptor;
            public async Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
            {
                owner.WriteCalls++;
                var saved = await innerHandler.ExecuteAsync(context, cancellationToken);
                return saved.State == WorkflowEffectState.Succeeded
                    ? new(WorkflowEffectState.Unknown, Error: "Fixture lost the reply after the durable commit.")
                    : saved;
            }
            public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
            {
                owner.ReconcileCalls++;
                return innerHandler.ReconcileAsync(context, cancellationToken);
            }
        }
    }

    private sealed class ModelFixture : IWorkflowModule
    {
        public string Id => "cerebral.host";
        public int Calls { get; private set; }
        public IReadOnlyList<IWorkflowDefinition> Workflows => [];
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [new GenerateHandler(this)];
        private sealed class GenerateHandler(ModelFixture owner) : IWorkflowCommandHandler
        {
            public WorkflowCommandDescriptor Descriptor { get; } = new(Generate, 1, "Controlled model output fixture.",
                CerebralJson.Element(new { type = "object" }), CerebralJson.Element(new { type = "object" }), []);
            public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                owner.Calls++;
                var draft = context.Arguments.GetProperty("responseSchema").GetProperty("properties").TryGetProperty("content", out _);
                var text = draft ? Draft(Prose("durable", 150), complete: true)
                    : """{"findings":[],"resolutions":[],"note":"All supplied passages were reviewed."}""";
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    CerebralJson.Element(new { generation = new ModelGenerationResult(ModelGenerationFinish.Stop, text), outputOmitted = false })));
            }
        }
    }
}
