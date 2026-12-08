using System.Text.Json;
using Cerebral.Books;
using Cerebral.Contracts;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Real durable Books repair paths with deterministic model decisions and isolated SQLite.</summary>
public static class BooksChapterRepairWorkflowTests
{
    private const string Generate = "cerebral.host:generate";
    private const string RepairCommit = "pegasus.books:repair.commit";
    private const string RepairPrepare = "pegasus.books:repair.prepare";

    public static async Task RunAsync()
    {
        var temporaryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var root = Path.GetFullPath(Path.Combine(temporaryRoot, "cerebral-books-repair-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var checks = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("FAIL: " + label);
            checks++;
        }
        void Reject(Action action, string label)
        {
            try { action(); }
            catch (Exception error) when (error is ArgumentException or WorkflowConflictException)
            { checks++; return; }
            throw new InvalidOperationException("FAIL: " + label);
        }
        try
        {
            var repaired = await RunScenario("complete", RepairMode.Resolve);
            Check(repaired.Run.Status == WorkflowStatus.Completed, "A detected issue is repaired and the full chapter rereview completes: " + repaired.Run.Error);
            Check(repaired.Model.DraftCalls == 2 && repaired.Model.RepairCalls == 1 && repaired.Model.ReviewCalls == 2,
                "The successful path writes two passages, reviews, repairs once, and reviews again.");
            var repairPackage = repaired.Model.RepairPackages.Single();
            var repairPreparation = repaired.Trace.RepairPreparations.First(item => item.Target is not null);
            var target = repairPreparation.Target!;
            var after = repairPreparation.After!;
            Check(ExactStringCount(repairPackage, target.Content) == 1 && ExactStringCount(repairPackage, after.Content) == 1 &&
                  repairPackage.GetProperty("target").GetProperty("content").GetString() == target.Content &&
                  repairPackage.GetProperty("after").GetProperty("content").GetString() == after.Content,
                "Actual model input contains the complete target and adjacent passage exactly once.");
            var projectedEnding = ReadContextSource(repaired.Model.RepairContexts.Single(), "current-ending")[0];
            Check(projectedEnding.GetProperty("content").GetString() == after.Content &&
                  !repairPackage.TryGetProperty("context", out _) &&
                  repairPackage.EnumerateObject().Last().Name == "target",
                "The exact ending stays in the host context window while the visible package keeps one editable target last.");
            using (var scenes = JsonDocument.Parse(repairPreparation.SourceBinding.Sources.Single(source => source.Id == "scenes").Content))
            {
                var scene = scenes.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetInt64() == target.SceneId);
                var modelScene = repairPackage.GetProperty("targetScene");
                Check(modelScene.GetProperty("id").GetInt64() == target.SceneId &&
                      modelScene.GetProperty("title").GetString() == scene.GetProperty("title").GetString() &&
                      modelScene.GetProperty("purpose").GetString() == scene.GetProperty("purpose").GetString() &&
                      repairPackage.GetProperty("instruction").GetString()!.Contains($"target passage {target.Id} in scene {target.SceneId}", StringComparison.Ordinal),
                    "The actual repair input retains the exact target scene title/purpose and concrete passage identity.");
            }
            Check(repaired.Trace.RepairCommitBindings.Single() ==
                  JsonSerializer.Serialize(repairPreparation.SourceBinding, CerebralJson.Options) &&
                  ReadSource(repairPreparation.SourceBinding, "current-ending")[0].GetProperty("content").GetString() == after.Content,
                "The exact original source binding reaches repair commit unchanged and retains its full ending prose.");
            var repairedPlan = repaired.Library.ChapterStatus(repaired.Book.Id, repaired.ChapterId);
            Check(repairedPlan.PassageIds.Count == 2 && repairedPlan.Scenes.All(scene => scene.Status == "complete") &&
                  repaired.Model.ReviewManifests.Count == 2 &&
                  repaired.Model.ReviewManifests.All(ids => ids.SequenceEqual(repairedPlan.PassageIds)),
                "The second review covers the complete ordered chapter, including its unchanged passage.");
            var repairedAudits = repaired.Library.ListChapterAudits(repaired.Book.Id, repaired.ChapterId, "all", 20);
            Check(repairedAudits.Count == 1 && repairedAudits[0] is { State: "resolved", HasAppliedRepair: true } &&
                  repaired.Trace.RepairResults.Single().Result.State == WorkflowEffectState.Succeeded,
                "A resolved audit has actual applied-repair evidence and a successful durable repair receipt.");
            var repairedContext = repaired.Library.PrepareWorkflowContext(repaired.Book.Id, repaired.ChapterId,
                [repaired.RecordId], maximumUtf8Bytes: 12288);
            var repairedSnapshot = repaired.Library.PrepareWorkflowChapter(repaired.Book.Id, repaired.ChapterId, repairedContext);
            Check(repaired.Library.GetWorkflowReviewStatus(repaired.Book.Id, repaired.ChapterId,
                      repairedSnapshot.ChapterRevision, repairedContext).State == "reviewed",
                "The persisted review certifies the repaired chapter revision and current Bible context.");

            var unchangedOnce = await RunScenario("unchanged-once", RepairMode.UnchangedOnce);
            var retryPackage = unchangedOnce.Model.RepairPackages.Last();
            var retryContract = retryPackage.GetProperty("repairContract");
            Check(unchangedOnce.Run.Status == WorkflowStatus.Completed && unchangedOnce.Model.RepairCalls == 2 &&
                  unchangedOnce.Trace.RepairResults.Count == 2 &&
                  unchangedOnce.Trace.RepairResults[0].Result.State == WorkflowEffectState.Failed &&
                  unchangedOnce.Trace.RepairResults[1].Result.State == WorkflowEffectState.Succeeded,
                "An unchanged model repair is rejected, receives one focused retry, and converges through the normal exact commit path.");
            Check(unchangedOnce.Model.RepairInstructions.Last().Contains("byte-for-byte old target", StringComparison.Ordinal) &&
                  unchangedOnce.Model.RepairInstructions.Last().Contains("Missing explanation", StringComparison.Ordinal) &&
                  retryContract.GetProperty("mustDifferFromOriginal").GetBoolean() &&
                  retryContract.GetProperty("auditChecklist")[0].GetProperty("title").GetString() == "Missing explanation" &&
                  !string.IsNullOrWhiteSpace(retryContract.GetProperty("previousRejection").GetString()),
                "The retry carries a visible material-change requirement, exact audit checklist, and prior rejection reason.");

            var ambiguousOnce = await RunScenario("ambiguous-once", RepairMode.AmbiguousOnce);
            Check(ambiguousOnce.Run.Status == WorkflowStatus.Completed && ambiguousOnce.Model.RepairCalls == 2 &&
                  ambiguousOnce.Trace.RepairResults.Count == 1 && ambiguousOnce.Run.Questions is null,
                "Replacement prose combined with a refusal is retried as invalid model output instead of surfacing a false author question.");

            var lengthBound = await RunScenario("length-bound", RepairMode.LengthBound);
            var lengthPreparation = lengthBound.Trace.RepairPreparations.Single(item => item.Target is not null);
            var lengthMaximumWords = Math.Clamp((int)Math.Floor(lengthPreparation.Target!.WordCount * 0.60), 100, 220);
            var lengthContract = lengthBound.Model.RepairPackages.Single().GetProperty("repairContract");
            var lengthSchemaMaximum = lengthBound.Model.RepairSchemas.Single().GetProperty("properties")
                .GetProperty("content").GetProperty("maxLength").GetInt32();
            Check(lengthBound.Run.Status == WorkflowStatus.Completed && lengthBound.Model.RepairCalls == 1 &&
                  lengthMaximumWords < lengthPreparation.Target.WordCount &&
                  lengthContract.GetProperty("maximumWords").GetInt32() == lengthMaximumWords &&
                  lengthContract.GetProperty("minimumWords").GetInt32() == 100 &&
                  lengthContract.GetProperty("maximumContentCharacters").GetInt32() == lengthSchemaMaximum &&
                   lengthSchemaMaximum == Math.Clamp(lengthMaximumWords * 6, 700, 1599),
                "A length audit gives constrained decoding and the visible repair contract the same bounded hard ceiling.");
            Check(lengthBound.Model.RepairInstructions.Single().Contains($"100-{lengthMaximumWords} words", StringComparison.Ordinal) &&
                  lengthBound.Library.ChapterStatus(lengthBound.Book.Id, lengthBound.ChapterId).WrittenWords <
                  lengthPreparation.Target.WordCount * 2,
                "The length-repair instruction states the exact word range and the committed replacement is materially shorter.");

            var expansionBound = await RunScenario("expansion-bound", RepairMode.ExpansionBound);
            var expansionPreparation = expansionBound.Trace.RepairPreparations.Single(item => item.Target is not null);
            var expansionMaximumWords = Math.Clamp(expansionPreparation.Target!.WordCount + 80, 100, 260);
            var expansionContract = expansionBound.Model.RepairPackages.Single().GetProperty("repairContract");
            Check(expansionBound.Run.Status == WorkflowStatus.Completed && expansionBound.Model.RepairCalls == 1 &&
                  expansionContract.GetProperty("maximumWords").GetInt32() == expansionMaximumWords &&
                  expansionMaximumWords > expansionPreparation.Target.WordCount &&
                  expansionBound.Model.RepairInstructions.Single().Contains($"100-{expansionMaximumWords} words", StringComparison.Ordinal) &&
                  !expansionBound.Model.RepairInstructions.Single().Contains("materially shorter", StringComparison.OrdinalIgnoreCase),
                "A below-target expansion audit receives a larger bounded repair envelope and is never mislabeled as a shortening request.");

            var contradictoryReview = await RunScenario("contradictory-review", RepairMode.ContradictoryReviewOnce);
            Check(contradictoryReview.Run.Status == WorkflowStatus.Completed && contradictoryReview.Model.ReviewCalls == 2 &&
                  contradictoryReview.Library.ListChapterAudits(contradictoryReview.Book.Id, contradictoryReview.ChapterId, "all", 20)
                      .Single() is { State: "resolved", HasAppliedRepair: true },
                "An exact finding repeated beside its valid applied-repair resolution is deterministically omitted before commit, closing the original audit without duplicate rows or another model call.");

            var distinctEnding = await RunScenario("distinct-ending", RepairMode.Resolve, passageCount: 3);
            var distinctPreparation = distinctEnding.Trace.RepairPreparations.First(item => item.Target is not null);
            var distinctPackage = distinctEnding.Model.RepairPackages.Single();
            var distinctTarget = distinctPreparation.Target!;
            var distinctAfter = distinctPreparation.After!;
            using (var endingDocument = JsonDocument.Parse(distinctPreparation.SourceBinding.Sources.Single(source => source.Id == "current-ending").Content))
            {
                var ending = endingDocument.RootElement[0];
                var source = ReadContextSource(distinctEnding.Model.RepairContexts.Single(), "current-ending")[0];
                Check(distinctEnding.Run.Status == WorkflowStatus.Completed &&
                      ending.GetProperty("id").GetInt64() != distinctAfter.Id &&
                      source.GetProperty("content").GetString() == ending.GetProperty("content").GetString() &&
                      !source.TryGetProperty("contentReference", out _) &&
                      !distinctPackage.TryGetProperty("context", out _) &&
                      ExactStringCount(distinctPackage, ending.GetProperty("content").GetString()!) == 0 &&
                      ExactStringCount(distinctPackage, distinctTarget.Content) == 1 &&
                      ExactStringCount(distinctPackage, distinctAfter.Content) == 1,
                    "A different complete current ending remains in the context window without being copied into the visible work package.");
            }

            var bounded = await RunScenario("bounded", RepairMode.KeepIssueOpen);
            Check(bounded.Run.Status == WorkflowStatus.Failed && bounded.Model.RepairCalls == 2 &&
                  bounded.Model.ReviewCalls == 3 && bounded.Trace.RepairResults.Count == 2,
                "Repeated unresolved review stops after two repair passes and their full rereviews.");
            Check(bounded.Library.ListChapterAudits(bounded.Book.Id, bounded.ChapterId, "open", 20).Count == 1 &&
                  bounded.Trace.RepairResults.All(item => item.Result.State == WorkflowEffectState.Succeeded),
                "The repair budget stops an unresolved issue without erasing its audit or pretending the edits failed.");

            var unavailable = await RunScenario("author-needed", RepairMode.NeedsAuthor);
            Check(unavailable.Run.Status == WorkflowStatus.Waiting && unavailable.Model.RepairCalls == 1 &&
                  unavailable.Trace.RepairResults.Count == 0 && unavailable.Run.Questions is { } form &&
                  form.Fields.Single().Label.Contains(ModelFixture.AuthorReason, StringComparison.Ordinal) &&
                  form.Fields.Single() is { Id: "repair-guidance", Required: true },
                "A specific missing clarification becomes a durable waiting form before any repair write.");
            Check(unavailable.Library.ChapterStatus(unavailable.Book.Id, unavailable.ChapterId).PassageIds.Count == 2 &&
                  unavailable.Library.ListChapterAudits(unavailable.Book.Id, unavailable.ChapterId, "open", 20)
                      .Single() is { HasAppliedRepair: false },
                "A request for author input preserves the saved prose and unresolved audit.");
            var waitingForm = unavailable.Run.Questions!;
            var waitingStore = new WorkflowStore(new EventJournal(unavailable.JournalPath));
            var waitingRuntime = new WorkflowRuntime(waitingStore, unavailable.Registry, PermitBooks);
            var waitingAgain = await waitingRuntime.RunAsync(unavailable.Run.Id, deadline.Token);
            Check(waitingAgain.Status == WorkflowStatus.Waiting &&
                  JsonSerializer.Serialize(waitingAgain.Questions, CerebralJson.Options) == JsonSerializer.Serialize(waitingForm, CerebralJson.Options) &&
                  unavailable.Model.RepairCalls == 1 && unavailable.Trace.RepairResults.Count == 0,
                "Restart preserves the exact pending form identity, revision and fields without inference or SQL repair.");
            const string clarification = "Use the already observed seal damage to explain the cause; preserve the approved character facts and outcome.";
            var answers = new Dictionary<string, string> { ["repair-guidance"] = clarification };
            Reject(() => waitingStore.Answer(new("foreign-form", unavailable.Run.Id, "other-form", waitingForm.Revision, answers)),
                "An answer for a different form cannot resume Books.");
            Reject(() => waitingStore.Answer(new("wrong-revision", unavailable.Run.Id, waitingForm.Id, waitingForm.Revision + 1, answers)),
                "A stale or invented question revision cannot resume Books.");
            Reject(() => waitingStore.Answer(new("wrong-field", unavailable.Run.Id, waitingForm.Id, waitingForm.Revision,
                    new Dictionary<string, string> { ["other-guidance"] = clarification })),
                "An answer for an unknown field cannot replace the exact pending question.");
            Reject(() => waitingStore.Answer(new("partial-answer", unavailable.Run.Id, waitingForm.Id, waitingForm.Revision,
                    new Dictionary<string, string>())),
                "An incomplete empty answer set leaves the required clarification pending.");
            Reject(() => waitingStore.Answer(new("blank-answer", unavailable.Run.Id, waitingForm.Id, waitingForm.Revision,
                    new Dictionary<string, string> { ["repair-guidance"] = " " })),
                "A blank answer cannot satisfy the required clarification.");

            var emptyAnswers = new Dictionary<string, string>();
            var forgedPartial = unavailable.Run with
            {
                Signal = new(WorkflowSignalKind.Answers, CerebralJson.Element(emptyAnswers)),
                Questions = waitingForm with { Revision = 2, Answers = emptyAnswers }
            };
            var forgedFields = unavailable.Run with
            {
                Signal = new(WorkflowSignalKind.Answers, CerebralJson.Element(answers)),
                Questions = waitingForm with { Revision = 2, Fields = [new("repair-guidance", "A replaced question")], Answers = answers }
            };
            Check(new BooksChapterWorkflow().Advance(forgedPartial).Next is CompleteWorkflow { Success: false } &&
                  new BooksChapterWorkflow().Advance(forgedFields).Next is CompleteWorkflow { Success: false },
                "Books independently rejects incomplete or substituted question fields before any effect.");
            Check(waitingStore.Get(unavailable.Run.Id).Questions!.Revision == waitingForm.Revision &&
                  unavailable.Trace.RepairResults.Count == 0 &&
                  unavailable.Library.ListChapterAudits(unavailable.Book.Id, unavailable.ChapterId, "open", 20).Count == 1,
                "Rejected answers leave the durable form, manuscript and open audit unchanged.");

            const string updatedBaseline = "Mira now points to the existing seal damage and explains the causal chain explicitly.";
            unavailable.Library.UpsertEntitySection(unavailable.Book.Id, unavailable.RecordId, "personality.baseline", "Baseline",
                updatedBaseline, ["evidence"]);
            var updatedChapter = unavailable.Library.SaveChapterContinuitySummary(unavailable.Book.Id, unavailable.ChapterId,
                "The observed seal damage explains the failure; preserve the existing safe repair outcome.");
            var ownerRevision = unavailable.Library.PrepareWorkflowChapter(unavailable.Book.Id, unavailable.ChapterId).ChapterRevision;
            var acceptedAnswer = waitingStore.Answer(new("clarification-answer", unavailable.Run.Id, waitingForm.Id, waitingForm.Revision, answers));
            var acceptedQuestions = acceptedAnswer.Questions!;
            Check(acceptedAnswer.Status == WorkflowStatus.Queued && acceptedQuestions.Id == waitingForm.Id &&
                  acceptedQuestions.Revision == waitingForm.Revision + 1 &&
                  unavailable.Trace.RepairResults.Count == 0 &&
                  unavailable.Library.ListChapterAudits(unavailable.Book.Id, unavailable.ChapterId, "open", 20).Single().State == "open",
                "Answer acceptance records the exact guidance and new form revision without writing prose or dismissing an audit.");
            var answerStore = new WorkflowStore(new EventJournal(unavailable.JournalPath));
            var answerRuntime = new WorkflowRuntime(answerStore, unavailable.Registry, PermitBooks);
            var afterAnswer = await answerRuntime.RunAsync(unavailable.Run.Id, deadline.Token);
            var freshPreparation = unavailable.Trace.RepairPreparations.Where(item => item.Target is not null).Last();
            var answeredPackage = unavailable.Model.RepairPackages.Last();
            var receivedClarification = answeredPackage.GetProperty("clarifications")[0];
            Check(afterAnswer.Status == WorkflowStatus.Completed && unavailable.Model.RepairCalls == 2 &&
                  unavailable.Trace.RepairResults.Count == 1 && freshPreparation.ChapterRevision == ownerRevision &&
                  freshPreparation.SourceBinding.Sources.Any(source => source.Content.Contains(updatedBaseline, StringComparison.Ordinal)) &&
                  freshPreparation.SourceBinding.Sources.Single(source => source.Id == "chapter").Content.Contains(updatedChapter.Summary!, StringComparison.Ordinal),
                "After restart and an answer, Books prepares the current SQL chapter revision and changed personality before generating a repair.");
            Check(receivedClarification.GetProperty("questionSetId").GetString() == waitingForm.Id &&
                  receivedClarification.GetProperty("revision").GetInt64() == acceptedQuestions.Revision &&
                  receivedClarification.GetProperty("answers").GetProperty("repair-guidance").GetString() == clarification &&
                  JsonElement.DeepEquals(receivedClarification.GetProperty("fields"), CerebralJson.Element(waitingForm.Fields)),
                "The exact question identity, revision, fields and user response reach generation as clarification guidance.");
            Check(afterAnswer.State.GetProperty("repairPass").GetInt32() == 1 &&
                  afterAnswer.State.GetProperty("repairCount").GetInt32() == 1 &&
                  unavailable.Model.ReviewCalls == 2 &&
                  unavailable.Library.ListChapterAudits(unavailable.Book.Id, unavailable.ChapterId, "all", 20).Single() is { State: "resolved", HasAppliedRepair: true },
                "Clarification preserves repair budgets and the audit closes only after a real repair and full rereview.");

            var stale = await RunScenario("stale", RepairMode.StaleContext);
            Check(stale.Model.ChangedSource && stale.Run.Status == WorkflowStatus.Failed &&
                  stale.Trace.RepairResults.Count == 1 && stale.Model.RepairCalls == 1 &&
                  stale.Trace.RepairResults.All(item => item.Result.State == WorkflowEffectState.Failed),
                "A changed selected personality invalidates the prepared repair without useless regeneration against stale context.");
            var staleSnapshot = stale.Library.PrepareWorkflowChapter(stale.Book.Id, stale.ChapterId);
            Check(stale.Model.BeforeRepair is { } before &&
                  staleSnapshot.ChapterRevision == before.ChapterRevision &&
                  staleSnapshot.Chapter.PassageIds.SequenceEqual(before.Chapter.PassageIds) &&
                  staleSnapshot.Chapter.WrittenWords == before.Chapter.WrittenWords &&
                  stale.Trace.RepairResults.All(item =>
                      stale.Library.GetWorkflowWriteReceipt(stale.Book.Id, stale.ChapterId, item.EffectId) is null) &&
                  stale.Library.ListChapterAudits(stale.Book.Id, stale.ChapterId, "open", 20).Single() is { HasAppliedRepair: false },
                "Stale-source rejection leaves no replacement receipt, edit evidence, or manuscript revision change.");

            var uncertain = await RunScenario("lost-reply", RepairMode.Resolve, loseRepairReply: true);
            var originalEffectId = uncertain.Run.Effect?.Id;
            Check(uncertain.Run.Status == WorkflowStatus.Waiting &&
                  uncertain.Run.Effect is { CommandId: RepairCommit, State: WorkflowEffectState.Unknown } &&
                  uncertain.Trace.RepairResults.Count == 1 &&
                  uncertain.Trace.RepairResults[0].Result.State == WorkflowEffectState.Succeeded &&
                  uncertain.Model.RepairCalls == 1 && uncertain.Model.ReviewCalls == 1,
                "A lost repair acknowledgement retains the original unknown effect after the real edit.");
            var committedSnapshot = uncertain.Library.PrepareWorkflowChapter(uncertain.Book.Id, uncertain.ChapterId);
            var reopenedStore = new WorkflowStore(new EventJournal(uncertain.JournalPath));
            var restarted = new WorkflowRuntime(reopenedStore, uncertain.Registry, PermitBooks);
            var held = await restarted.RunAsync(uncertain.Run.Id, deadline.Token);
            Check(held.Effect?.Id == originalEffectId && held.Effect?.State == WorkflowEffectState.Unknown &&
                  uncertain.Trace.RepairResults.Count == 1 && uncertain.Model.RepairCalls == 1,
                "Engine restart preserves the same uncertain repair without another model or write attempt.");
            var reconciled = await restarted.ReconcileAsync(uncertain.Run.Id, deadline.Token);
            Check(reconciled.Effect?.Id == originalEffectId && reconciled.Effect?.State == WorkflowEffectState.Succeeded &&
                  reconciled.Effect?.ProviderReceiptId == originalEffectId &&
                  reconciled.Effect?.Result?.GetRawText() == uncertain.Trace.RepairResults[0].Result.Data?.GetRawText() &&
                  uncertain.Trace.RepairReconciliations == 1 && uncertain.Trace.RepairResults.Count == 1 &&
                  uncertain.Library.PrepareWorkflowChapter(uncertain.Book.Id, uncertain.ChapterId).ChapterRevision == committedSnapshot.ChapterRevision,
                "Read-only reconciliation returns the original exact repair receipt without applying a second edit.");
            var recovered = await restarted.RunAsync(uncertain.Run.Id, deadline.Token);
            Check(recovered.Status == WorkflowStatus.Completed && uncertain.Model.ReviewCalls == 2 &&
                  uncertain.Trace.RepairResults.Count == 1 &&
                  uncertain.Library.ChapterStatus(uncertain.Book.Id, uncertain.ChapterId).PassageIds.Count == 2 &&
                  uncertain.Library.ListChapterAudits(uncertain.Book.Id, uncertain.ChapterId, "all", 20)
                      .Single() is { State: "resolved", HasAppliedRepair: true },
                "The reconciled repair proceeds through full rereview before the chapter is completed.");
            Console.WriteLine($"Books chapter repair: {checks} checks passed (deterministic model, real Engine and Books SQLite; no model inference).");

            async Task<Scenario> RunScenario(string name, RepairMode mode, bool loseRepairReply = false, int passageCount = 2)
            {
                var scenarioRoot = Path.Combine(root, name);
                var library = new BookLibrary(scenarioRoot);
                var book = library.Create("Repair fixture " + name, null, null);
                var character = library.CreateEntity(book.Id, "character", "Mira",
                    "An observant maintenance clerk who explains practical decisions.");
                var recordId = "entity:" + character.Id;
                library.UpsertEntitySection(book.Id, recordId, "personality.baseline", "Baseline",
                    "Mira checks the physical evidence before acting and speaks plainly.", ["evidence"]);
                var chapter = library.PlanChapter(book.Id, 1, "The repairable movement",
                    "Mira identifies a faulty seal and explains the safe repair.", 500,
                    [("One movement", "Find the faulty seal, explain its cause, and finish the safe repair.", 500)]);
                var inner = new BooksWorkflowModule(library);
                var trace = new RecordedBooksModule(inner, loseRepairReply);
                var model = new ModelFixture(library, book.Id, chapter.ChapterId, recordId, mode, passageCount);
                var registry = new WorkflowRegistry([trace, model]);
                var journalPath = Path.Combine(scenarioRoot, "engine.db");
                var store = new WorkflowStore(new EventJournal(journalPath));
                var runtime = new WorkflowRuntime(store, registry, PermitBooks);
                var accepted = store.Submit(new("repair-" + name, "repair-chat-" + name, "author",
                    BooksChapterWorkflow.Id, BooksChapterWorkflow.Version, "Write, review and repair the planned chapter.", null,
                    CerebralJson.Element(new
                    {
                        bookId = book.Id, chapterId = chapter.ChapterId, recordIds = new[] { recordId },
                        maximumPassages = 4, maximumRepairPasses = 2, maximumRepairsPerPass = 8
                    }), WorkflowContract.EmptyObject, StepLimit: 128));
                var run = await runtime.RunAsync(accepted.Id, deadline.Token);
                return new(library, book, chapter.ChapterId, recordId, model, trace, registry, journalPath, run);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (!string.Equals(Path.GetDirectoryName(root), temporaryRoot, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(root).StartsWith("cerebral-books-repair-", StringComparison.Ordinal))
                throw new InvalidOperationException("The Books repair fixture cleanup path is invalid.");
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static bool PermitBooks(WorkflowSubmission _, IReadOnlyList<string> capabilities) =>
        capabilities.All(value => value is "book.read" or "book.chapter.write" or "book.chapter.audit");
    private static JsonElement ReadSource(BookWorkflowContextBinding binding, string id)
    {
        using var document = JsonDocument.Parse(binding.Sources.Single(source => source.Id == id).Content);
        return document.RootElement.Clone();
    }
    private static JsonElement ReadContextSource(ContextWindow window, string id)
    {
        var text = window.Contributions.Single(source => source.Id == id).Messages.Single()
            .Content.OfType<TextContentPart>().Single().Text;
        var separator = text.IndexOf('\n');
        if (separator < 0) throw new InvalidOperationException("The Books context source has no content boundary.");
        using var document = JsonDocument.Parse(text[(separator + 1)..]);
        return document.RootElement.Clone();
    }
    private static int ExactStringCount(JsonElement element, string content) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() == content ? 1 : 0,
        JsonValueKind.Array => element.EnumerateArray().Sum(item => ExactStringCount(item, content)),
        JsonValueKind.Object => element.EnumerateObject().Sum(item => ExactStringCount(item.Value, content)),
        _ => 0
    };
    private static string Prose(string prefix, int words = 150) =>
        string.Join(' ', Enumerable.Range(1, words).Select(index => prefix + index)) + ".";
    private enum RepairMode { Resolve, KeepIssueOpen, NeedsAuthor, StaleContext, UnchangedOnce, AmbiguousOnce, ContradictoryReviewOnce, LengthBound, ExpansionBound }
    private sealed record Scenario(BookLibrary Library, BookSummary Book, long ChapterId, string RecordId,
        ModelFixture Model, RecordedBooksModule Trace, WorkflowRegistry Registry, string JournalPath, WorkflowRun Run);
    private sealed record RecordedRepair(string EffectId, WorkflowCommandResult Result);

    private sealed class RecordedBooksModule(BooksWorkflowModule inner, bool loseRepairReply) : IWorkflowModule
    {
        public string Id => inner.Id;
        public List<RecordedRepair> RepairResults { get; } = [];
        public List<BookWorkflowRepairPreparation> RepairPreparations { get; } = [];
        public List<string> RepairCommitBindings { get; } = [];
        public int RepairReconciliations { get; private set; }
        public IReadOnlyList<IWorkflowDefinition> Workflows => inner.Workflows;
        public IReadOnlyList<IWorkflowCommandHandler> Commands => inner.Commands.Select(handler =>
            handler.Descriptor.Id is RepairCommit or RepairPrepare ? (IWorkflowCommandHandler)new RecordedHandler(this, handler, loseRepairReply) : handler).ToArray();
        private sealed class RecordedHandler(RecordedBooksModule owner, IWorkflowCommandHandler actual, bool loseReply) : IWorkflowCommandHandler
        {
            public WorkflowCommandDescriptor Descriptor => actual.Descriptor;
            public async Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
            {
                if (actual.Descriptor.Id == RepairCommit)
                    owner.RepairCommitBindings.Add(JsonSerializer.Serialize(
                        CerebralJson.Read<BookWorkflowRepairPreparation>(context.Arguments.GetProperty("preparation")).SourceBinding,
                        CerebralJson.Options));
                var result = await actual.ExecuteAsync(context, cancellationToken);
                if (actual.Descriptor.Id == RepairPrepare)
                {
                    if (result.State == WorkflowEffectState.Succeeded && result.Data is { } data)
                        owner.RepairPreparations.Add(CerebralJson.Read<BookWorkflowRepairPreparation>(data));
                    return result;
                }
                owner.RepairResults.Add(new(context.EffectId, result));
                return loseReply && result.State == WorkflowEffectState.Succeeded
                    ? new(WorkflowEffectState.Unknown, Error: "Fixture lost the acknowledgement after the real repair commit.")
                    : result;
            }
            public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
            {
                owner.RepairReconciliations++;
                return actual.ReconcileAsync(context, cancellationToken);
            }
        }
    }

    private sealed class ModelFixture(BookLibrary library, string bookId, long chapterId, string recordId, RepairMode mode, int passageCount) : IWorkflowModule
    {
        public const string AuthorReason = "The repair requires an author decision about an established fact.";
        public string Id => "cerebral.host";
        public int DraftCalls { get; private set; }
        public int RepairCalls { get; private set; }
        public int ReviewCalls { get; private set; }
        public bool ChangedSource { get; private set; }
        public BookWorkflowChapterSnapshot? BeforeRepair { get; private set; }
        public List<long[]> ReviewManifests { get; } = [];
        public List<JsonElement> RepairPackages { get; } = [];
        public List<JsonElement> RepairSchemas { get; } = [];
        public List<ContextWindow> RepairContexts { get; } = [];
        public List<string> RepairInstructions { get; } = [];
        public IReadOnlyList<IWorkflowDefinition> Workflows => [];
        public IReadOnlyList<IWorkflowCommandHandler> Commands => [new GenerateHandler(this)];

        private string GenerateText(JsonElement args)
        {
            var schema = args.GetProperty("responseSchema").GetProperty("properties");
            if (schema.TryGetProperty("cannotRepairReason", out _))
            {
                RepairCalls++;
                var repairPackage = ReadPackage(args);
                RepairPackages.Add(repairPackage);
                RepairSchemas.Add(args.GetProperty("responseSchema").Clone());
                RepairContexts.Add(CerebralJson.Read<ContextWindow>(args.GetProperty("context")));
                RepairInstructions.Add(ReadSystemInstruction(args));
                BeforeRepair ??= library.PrepareWorkflowChapter(bookId, chapterId);
                if (mode == RepairMode.StaleContext && !ChangedSource)
                {
                    library.UpsertEntitySection(bookId, recordId, "personality.baseline", "Baseline",
                        "Mira now explains the evidence in a newly revised, explicit order.", ["evidence"]);
                    ChangedSource = true;
                }
                return mode == RepairMode.NeedsAuthor && RepairCalls == 1
                    ? JsonSerializer.Serialize(new { content = "", cannotRepairReason = AuthorReason })
                    : mode == RepairMode.AmbiguousOnce && RepairCalls == 1
                    ? JsonSerializer.Serialize(new { content = Prose("discarded-candidate-"), cannotRepairReason = AuthorReason })
                    : mode == RepairMode.UnchangedOnce && RepairCalls == 1
                    ? JsonSerializer.Serialize(new { content = repairPackage.GetProperty("target").GetProperty("content").GetString(), cannotRepairReason = "" })
                    : mode == RepairMode.LengthBound
                    ? JsonSerializer.Serialize(new { content = Prose("shortened-", 110), cannotRepairReason = "" })
                    : mode == RepairMode.ExpansionBound
                    ? JsonSerializer.Serialize(new { content = Prose("expanded-", 230), cannotRepairReason = "" })
                    : JsonSerializer.Serialize(new { content = Prose("repaired" + RepairCalls + "-"), cannotRepairReason = "" });
            }
            if (schema.TryGetProperty("completeScene", out _))
            {
                DraftCalls++;
                return JsonSerializer.Serialize(new
                {
                    content = Prose(DraftCalls == 1 ? "discovery" : "consequence" + DraftCalls,
                        mode == RepairMode.LengthBound ? 200 : mode == RepairMode.ExpansionBound ? 194 : 150),
                    completeScene = DraftCalls == passageCount,
                    completionReason = DraftCalls == passageCount ? "The fixture's discovery and safe repair are complete." : ""
                });
            }
            ReviewCalls++;
            var package = ReadPackage(args);
            var passageIds = package.GetProperty("passages").EnumerateArray()
                .Select(passage => passage.GetProperty("id").GetInt64()).ToArray();
            ReviewManifests.Add(passageIds);
            var open = library.ListChapterAudits(bookId, chapterId, "open", 20);
            if (ReviewCalls == 1)
                return JsonSerializer.Serialize(new
                {
                    findings = new[] { new { scope = "passage",
                        title = mode == RepairMode.LengthBound ? "Overlong passage" : mode == RepairMode.ExpansionBound ? "Pacing and Word Count" : "Missing explanation",
                        findings = mode == RepairMode.LengthBound ? "The passage is overlong for the planned movement." : mode == RepairMode.ExpansionBound ? "The chapter is below its target and this passage feels rushed." : "The faulty seal needs a clear causal explanation.",
                        recommendation = mode == RepairMode.LengthBound ? "Shorten the passage while preserving its outcome." : mode == RepairMode.ExpansionBound ? "Expand this passage with more detail while preserving its outcome." : "Rewrite the cited passage to state the practical cause without changing the story.", severity = "major",
                        passageIds = new[] { passageIds[0] } } },
                    resolutions = Array.Empty<object>(), note = "One specific issue requires a repair."
                });
            var repairedResolutions = mode == RepairMode.KeepIssueOpen ? Array.Empty<object>() : open
                .Where(audit => audit.HasAppliedRepair)
                .Select(audit => (object)new { auditId = audit.Id, disposition = "repaired",
                    resolution = "The applied revision and reread text now address the recorded issue." }).ToArray();
            var repeatedFinding = mode == RepairMode.ContradictoryReviewOnce && ReviewCalls == 2
                ? new[] { new { scope = "passage", title = "Missing explanation", findings = "The faulty seal needs a clear causal explanation.",
                    recommendation = "Rewrite the cited passage to state the practical cause without changing the story.", severity = "major",
                    passageIds = new[] { passageIds[0] } } }
                : Array.Empty<object>();
            return JsonSerializer.Serialize(new
            {
                findings = repeatedFinding,
                resolutions = repairedResolutions,
                note = mode == RepairMode.KeepIssueOpen
                    ? "The existing issue remains unresolved after a full rereview."
                    : "Every chapter passage was reread after the applied repair."
            });
        }
        private static JsonElement ReadPackage(JsonElement args)
        {
            var messages = CerebralJson.Read<ModelInputMessage[]>(args.GetProperty("messages"));
            const string prefix = "Exact Books work package:\n";
            var text = messages.SelectMany(message => message.Content).OfType<TextContentPart>()
                .Select(part => part.Text).Single(value => value.StartsWith(prefix, StringComparison.Ordinal));
            using var document = JsonDocument.Parse(text[prefix.Length..]);
            return document.RootElement.Clone();
        }
        private static string ReadSystemInstruction(JsonElement args)
        {
            var messages = CerebralJson.Read<ModelInputMessage[]>(args.GetProperty("messages"));
            return messages.Single(message => message.Role == "system").Content.OfType<TextContentPart>().Single().Text;
        }
        private sealed class GenerateHandler(ModelFixture owner) : IWorkflowCommandHandler
        {
            public WorkflowCommandDescriptor Descriptor { get; } = new(Generate, 1, "Deterministic Books repair model fixture.",
                CerebralJson.Element(new { type = "object" }), CerebralJson.Element(new { type = "object" }), []);
            public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = owner.GenerateText(context.Arguments);
                return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    CerebralJson.Element(new { generation = new ModelGenerationResult(ModelGenerationFinish.Stop, text), outputOmitted = false })));
            }
        }
    }
}
