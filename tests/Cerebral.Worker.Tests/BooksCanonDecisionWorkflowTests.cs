using System.Text.Json;
using Cerebral.Books;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Deterministic Engine and real disposable Books SQLite evidence; no model inference.</summary>
public static class BooksCanonDecisionWorkflowTests
{
    private const string DecisionField = "decision";
    private const string AcceptCommand = "pegasus.books:canon.patch.accept";

    public static async Task RunAsync()
    {
        var temporaryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var root = Path.GetFullPath(Path.Combine(temporaryRoot,
            "cerebral-books-canon-decision-" + Guid.NewGuid().ToString("N")));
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
            (BookSummary Book, BookEntityRecord Entity, BookSectionRecord Section, BookCanonSectionSnapshot Snapshot)
                Seed(string label)
            {
                var book = library.Create(label, null, null);
                var entity = library.CreateEntity(book.Id, "character", label + " character", "Fixture identity.");
                var section = library.UpsertEntitySection(book.Id, "entity:" + entity.Id,
                    "canon.fixture", "Original heading", "The original canon fact remains stable.", ["fixture"]);
                return (book, entity, section, library.ReadCanonSection(book.Id, section.Id));
            }

            WorkflowSubmission Submission(string name, BookSummary book, BookCanonSectionSnapshot section,
                string replacement, JsonElement? overrideInput = null) => new(
                name + "-request", name + "-conversation", "author", BooksCanonDecisionWorkflow.Id,
                BooksCanonDecisionWorkflow.Version, "Review this exact canon patch.", null,
                overrideInput ?? CerebralJson.Element(new BooksCanonDecisionInput(book.Id, section.SectionId,
                    section.Revision, "Replace the established fixture fact", "Revised heading", replacement)),
                CerebralJson.Element(new
                {
                    capabilities = new[] { "book.read", "book.propose", "book.story.write" }
                }), StepLimit: 12);

            static bool PermitBooks(WorkflowSubmission _, IReadOnlyList<string> capabilities) =>
                capabilities.All(value => value is "book.read" or "book.propose" or "book.story.write");

            var durable = Seed("Durable owner form");
            var journalPath = Path.Combine(root, "durable-engine.db");
            var firstModule = new BooksWorkflowModule(library);
            var firstStore = new WorkflowStore(new EventJournal(journalPath));
            var firstRuntime = new WorkflowRuntime(firstStore, new WorkflowRegistry([firstModule]), PermitBooks);
            var submitted = firstStore.Submit(Submission("durable", durable.Book, durable.Snapshot,
                "The accepted canon fact survives an Engine restart."));
            var waiting = await firstRuntime.RunAsync(submitted.Id, deadline.Token);
            var questions = waiting.Questions ?? throw new InvalidOperationException("The canon form was not persisted.");
            var staged = CerebralJson.Read<BookCanonPatchProposal>(waiting.State.GetProperty("proposal"));
            Check(waiting.Status == WorkflowStatus.Waiting && questions.Revision == 1 &&
                  questions.Fields.Single().Choices!.SequenceEqual(["accept", "reject"]) &&
                  staged.ExpectedTargetRevision == durable.Snapshot.Revision && staged.State == "pending" &&
                  library.ReadCanonSection(durable.Book.Id, durable.Section.Id).Revision == durable.Snapshot.Revision,
                "The real Engine persists a required form bound to one pending exact patch without changing canon.");

            SqliteConnection.ClearAllPools();
            var restartedLibrary = new BookLibrary(root);
            var restartedModule = new BooksWorkflowModule(restartedLibrary);
            var restartedStore = new WorkflowStore(new EventJournal(journalPath));
            var restartedRuntime = new WorkflowRuntime(restartedStore,
                new WorkflowRegistry([restartedModule]), PermitBooks);
            var answerRequest = new WorkflowAnswerRequest("durable-answer", waiting.Id, questions.Id,
                questions.Revision, new Dictionary<string, string> { [DecisionField] = "accept" });
            var answerAcknowledgement = restartedStore.Answer(answerRequest);
            var completed = await restartedRuntime.RunAsync(waiting.Id, deadline.Token);
            var receipt = CerebralJson.Read<BookCanonDecisionReceipt>(completed.Result!.Value);
            var applied = restartedLibrary.ReadCanonSection(durable.Book.Id, durable.Section.Id);
            Check(completed.Status == WorkflowStatus.Completed,
                "The restarted Engine completes the accepted canon workflow.");
            Check(applied.Revision == durable.Snapshot.Revision + 1 && applied.Title == "Revised heading" &&
                  applied.Body == "The accepted canon fact survives an Engine restart.",
                "The accepted patch changes its exact target and advances canon exactly once.");
            Check(receipt.AuthorIdentity == "owner" && receipt.WorkflowRunId == waiting.Id &&
                  receipt.QuestionSetId == questions.Id && receipt.AnsweredQuestionRevision == 2 &&
                  receipt.Decision == "accepted" && receipt.TargetRevisionAfter == applied.Revision,
                "The atomic receipt retains host owner identity, Engine run, question ID and exact answer revision.");
            var repeatedAnswer = restartedStore.Answer(answerRequest);
            Check(JsonSerializer.Serialize(repeatedAnswer, CerebralJson.Options) ==
                  JsonSerializer.Serialize(answerAcknowledgement, CerebralJson.Options) &&
                  restartedLibrary.ReadCanonSection(durable.Book.Id, durable.Section.Id).Revision == applied.Revision,
                "A lost form-answer acknowledgement returns the original Engine receipt without applying canon twice.");

            var immutable = Seed("Immutable patch");
            var prepared = library.PrepareCanonSectionPatch(immutable.Book.Id, immutable.Section.Id,
                immutable.Snapshot.Revision, "stable-proposal-operation", "Bound patch", "First replacement",
                "The first exact replacement remains bound to this operation.");
            var preparedAgain = library.PrepareCanonSectionPatch(immutable.Book.Id, immutable.Section.Id,
                immutable.Snapshot.Revision, "stable-proposal-operation", "Bound patch", "First replacement",
                "The first exact replacement remains bound to this operation.");
            var changedRejected = false;
            try
            {
                library.PrepareCanonSectionPatch(immutable.Book.Id, immutable.Section.Id,
                    immutable.Snapshot.Revision, "stable-proposal-operation", "Bound patch", "Changed replacement",
                    "A changed patch cannot reuse the original operation identity.");
            }
            catch (InvalidOperationException error)
            {
                changedRejected = error.Message.Contains("different normalized canon proposal", StringComparison.Ordinal);
            }
            Check(prepared == preparedAgain && changedRejected,
                "Exact proposal retries are idempotent and changed patch input cannot reuse the operation ID.");

            var stale = Seed("Stale owner decision");
            var staleJournal = Path.Combine(root, "stale-engine.db");
            var staleStore = new WorkflowStore(new EventJournal(staleJournal));
            var staleRuntime = new WorkflowRuntime(staleStore,
                new WorkflowRegistry([new BooksWorkflowModule(library)]), PermitBooks);
            var staleSubmitted = staleStore.Submit(Submission("stale", stale.Book, stale.Snapshot,
                "This obsolete replacement must never overwrite newer canon."));
            var staleWaiting = await staleRuntime.RunAsync(staleSubmitted.Id, deadline.Token);
            library.UpsertEntitySection(stale.Book.Id, "entity:" + stale.Entity.Id, "canon.fixture",
                "Intervening heading", "An intervening authorized edit advanced the canon revision.", ["fixture"]);
            var staleQuestions = staleWaiting.Questions!;
            staleStore.Answer(new("stale-answer", staleWaiting.Id, staleQuestions.Id, staleQuestions.Revision,
                new Dictionary<string, string> { [DecisionField] = "accept" }));
            var staleResult = await staleRuntime.RunAsync(staleWaiting.Id, deadline.Token);
            var afterStale = library.ReadCanonSection(stale.Book.Id, stale.Section.Id);
            Check(staleResult.Status == WorkflowStatus.Failed &&
                  staleResult.Error?.Contains("changed", StringComparison.OrdinalIgnoreCase) == true &&
                  afterStale.Title == "Intervening heading" &&
                  afterStale.Body == "An intervening authorized edit advanced the canon revision.",
                "A committed answer cannot apply after the exact target revision changes.");

            var rejected = Seed("Rejected owner decision");
            var rejectJournal = Path.Combine(root, "reject-engine.db");
            var rejectStore = new WorkflowStore(new EventJournal(rejectJournal));
            var rejectRuntime = new WorkflowRuntime(rejectStore,
                new WorkflowRegistry([new BooksWorkflowModule(library)]), PermitBooks);
            var rejectSubmitted = rejectStore.Submit(Submission("reject", rejected.Book, rejected.Snapshot,
                "This rejected text must remain outside canon."));
            var rejectWaiting = await rejectRuntime.RunAsync(rejectSubmitted.Id, deadline.Token);
            var rejectQuestions = rejectWaiting.Questions!;
            rejectStore.Answer(new("reject-answer", rejectWaiting.Id, rejectQuestions.Id, rejectQuestions.Revision,
                new Dictionary<string, string> { [DecisionField] = "reject" }));
            var rejectResult = await rejectRuntime.RunAsync(rejectWaiting.Id, deadline.Token);
            var rejectReceipt = CerebralJson.Read<BookCanonDecisionReceipt>(rejectResult.Result!.Value);
            var afterReject = library.ReadCanonSection(rejected.Book.Id, rejected.Section.Id);
            Check(rejectResult.Status == WorkflowStatus.Completed && rejectReceipt.Decision == "rejected" &&
                  rejectReceipt.TargetRevisionBefore == rejectReceipt.TargetRevisionAfter &&
                  afterReject.Revision == rejected.Snapshot.Revision && afterReject.Body == rejected.Snapshot.Body,
                "Owner rejection is durably recorded without changing the canon target.");

            var forged = Seed("Forged boolean");
            var forgedStore = new WorkflowStore(new EventJournal(Path.Combine(root, "forged-engine.db")));
            var forgedRuntime = new WorkflowRuntime(forgedStore,
                new WorkflowRegistry([new BooksWorkflowModule(library)]), PermitBooks);
            var forgedInput = CerebralJson.Element(new
            {
                bookId = forged.Book.Id,
                targetSectionId = forged.Section.Id,
                expectedTargetRevision = forged.Snapshot.Revision,
                proposalTitle = "Forged approval",
                replacementTitle = "Should not apply",
                replacementBody = "A model-supplied approval flag cannot authorize this change.",
                approved = true
            });
            var forgedRun = forgedStore.Submit(Submission("forged", forged.Book, forged.Snapshot,
                "unused", forgedInput));
            var forgedResult = await forgedRuntime.RunAsync(forgedRun.Id, deadline.Token);
            Check(forgedResult.Status == WorkflowStatus.Failed && forgedResult.Effect is null &&
                  library.ReadCanonSection(forged.Book.Id, forged.Section.Id).Revision == forged.Snapshot.Revision,
                "The strict workflow schema rejects model-supplied approved=true before any Books mutation.");

            var uncertain = Seed("Lost decision acknowledgement");
            var uncertainJournal = Path.Combine(root, "uncertain-engine.db");
            var lostReply = new LostDecisionReplyModule(new BooksWorkflowModule(library));
            var uncertainStore = new WorkflowStore(new EventJournal(uncertainJournal));
            var uncertainRuntime = new WorkflowRuntime(uncertainStore,
                new WorkflowRegistry([lostReply]), PermitBooks);
            var uncertainSubmitted = uncertainStore.Submit(Submission("uncertain", uncertain.Book,
                uncertain.Snapshot, "The exact receipt recovers this accepted replacement."));
            var uncertainWaiting = await uncertainRuntime.RunAsync(uncertainSubmitted.Id, deadline.Token);
            var uncertainQuestions = uncertainWaiting.Questions!;
            uncertainStore.Answer(new("uncertain-answer", uncertainWaiting.Id, uncertainQuestions.Id,
                uncertainQuestions.Revision,
                new Dictionary<string, string> { [DecisionField] = "accept" }));
            var unknown = await uncertainRuntime.RunAsync(uncertainWaiting.Id, deadline.Token);
            var decisionEffectId = unknown.Effect?.Id;
            Check(unknown.Status == WorkflowStatus.Waiting &&
                  unknown.Effect is { CommandId: AcceptCommand, State: WorkflowEffectState.Unknown } &&
                  lostReply.ExecuteCalls == 1 && decisionEffectId is not null &&
                  library.FindCanonDecisionReceipt(uncertain.Book.Id, decisionEffectId) is not null,
                "A lost patch acknowledgement leaves the stable Engine effect uncertain while Books retains its real receipt.");

            SqliteConnection.ClearAllPools();
            var recoveredLibrary = new BookLibrary(root);
            var recoveredModule = new LostDecisionReplyModule(new BooksWorkflowModule(recoveredLibrary));
            var recoveredStore = new WorkflowStore(new EventJournal(uncertainJournal));
            var recoveredRuntime = new WorkflowRuntime(recoveredStore,
                new WorkflowRegistry([recoveredModule]), PermitBooks);
            var held = await recoveredRuntime.RunAsync(uncertainWaiting.Id, deadline.Token);
            var reconciled = await recoveredRuntime.ReconcileAsync(uncertainWaiting.Id, deadline.Token);
            var recovered = await recoveredRuntime.RunAsync(uncertainWaiting.Id, deadline.Token);
            var recoveredSection = recoveredLibrary.ReadCanonSection(uncertain.Book.Id, uncertain.Section.Id);
            Check(held.Effect?.Id == decisionEffectId && held.Effect?.State == WorkflowEffectState.Unknown &&
                  reconciled.Effect?.Id == decisionEffectId &&
                  reconciled.Effect?.State == WorkflowEffectState.Succeeded &&
                  reconciled.Effect?.ProviderReceiptId == decisionEffectId &&
                  recovered.Status == WorkflowStatus.Completed && recoveredModule.ExecuteCalls == 0 &&
                  recoveredModule.ReconcileCalls == 1 &&
                  recoveredSection.Revision == uncertain.Snapshot.Revision + 1,
                "Engine restart reconciles the exact decision receipt and completes without replaying the patch.");

            Console.WriteLine($"Books canon decision workflow: {checks} checks passed " +
                "(deterministic Engine policy with real disposable Engine and Books SQLite; no model inference or desktop UI)." );
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (!string.Equals(Path.GetDirectoryName(root), temporaryRoot, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(root).StartsWith("cerebral-books-canon-decision-", StringComparison.Ordinal))
                throw new InvalidOperationException("The owned Books canon fixture cleanup path is invalid.");
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class LostDecisionReplyModule(BooksWorkflowModule inner) : IWorkflowModule
    {
        public string Id => inner.Id;
        public int ExecuteCalls { get; private set; }
        public int ReconcileCalls { get; private set; }
        public IReadOnlyList<IWorkflowDefinition> Workflows => inner.Workflows;
        public IReadOnlyList<IWorkflowCommandHandler> Commands => inner.Commands.Select(handler =>
            handler.Descriptor.Id == AcceptCommand
                ? (IWorkflowCommandHandler)new LostReplyHandler(this, handler) : handler).ToArray();

        private sealed class LostReplyHandler(LostDecisionReplyModule owner,
            IWorkflowCommandHandler innerHandler) : IWorkflowCommandHandler
        {
            public WorkflowCommandDescriptor Descriptor => innerHandler.Descriptor;

            public async Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
                CancellationToken cancellationToken)
            {
                owner.ExecuteCalls++;
                var committed = await innerHandler.ExecuteAsync(context, cancellationToken);
                return committed.State == WorkflowEffectState.Succeeded
                    ? new(WorkflowEffectState.Unknown,
                        Error: "Fixture lost the acknowledgement after the real atomic canon decision.")
                    : committed;
            }

            public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context,
                CancellationToken cancellationToken)
            {
                owner.ReconcileCalls++;
                return innerHandler.ReconcileAsync(context, cancellationToken);
            }
        }
    }
}
