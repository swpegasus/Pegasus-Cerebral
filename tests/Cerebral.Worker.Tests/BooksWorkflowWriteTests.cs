using System.Text.Json;
using Cerebral.Books;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Exercises the real Book Bible database; no model inference or exported manuscript files.</summary>
public static class BooksWorkflowWriteTests
{
    public static async Task RunAsync()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cerebral-books-workflow-writes-" + Guid.NewGuid().ToString("N")));
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("Books workflow writes: " + message);
            checks++;
        }
        void Reject(Action action, string message)
        {
            try { action(); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or SqliteException)
            { checks++; return; }
            throw new InvalidOperationException("Books workflow writes: " + message);
        }
        try
        {
            var library = new BookLibrary(root);
            var book = library.Create("Durable chapter fixture", null, null);
            var plan = library.PlanChapter(book.Id, 1, "First chapter", "Two natural narrative movements.", 1000,
                [("First movement", "Reach a decision.", 500), ("Second movement", "Show its consequence.", 500)]);
            var snapshot = library.PrepareWorkflowChapter(book.Id, plan.ChapterId);
            Check(snapshot.ChapterRevision == 0 && snapshot.Chapter.Scenes.Count == 2,
                "preparation returns the plan and initial chapter revision from one database snapshot");
            var firstScene = plan.Scenes[0].Id; var secondScene = plan.Scenes[1].Id;
            var firstText = Prose("arrival", 600);
            var binding = library.PrepareWorkflowContext(book.Id, plan.ChapterId, []);
            var first = library.CommitWorkflowPassage(book.Id, plan.ChapterId, firstScene, 0, "first-effect",
                "  " + firstText + "\r\n", false, null, sourceBinding: binding);
            Check(first.PassageWords == 600 && first.ChapterWords == 600 && first.ChapterRevision == 1 &&
                first.ChapterStatus == "writing" && !first.SceneComplete && first.NextScene?.Id == firstScene,
                "passing an advisory scene target does not complete that scene or advance the manuscript");
            Check(library.ReadChapterExcerpt(book.Id, plan.ChapterId, [first.PassageId!.Value], 32000).Content.Contains(firstText, StringComparison.Ordinal),
                "actual normalized prose is stored in SQL and can be read by its exact passage ID");
            Check(Json(first) == Json(library.CommitWorkflowPassage(book.Id, plan.ChapterId, firstScene, 0,
                "first-effect", firstText, false, null, sourceBinding: binding)),
                "normalized lost-ack retry returns the original receipt despite the now-stale source and chapter revision");
            foreach (var changed in new Action[]
            {
                () => library.CommitWorkflowPassage(book.Id, plan.ChapterId, firstScene, 1, "first-effect", firstText, false, null, sourceBinding: binding),
                () => library.CommitWorkflowPassage(book.Id, plan.ChapterId, secondScene, 0, "first-effect", firstText, false, null, sourceBinding: binding),
                () => library.CommitWorkflowPassage(book.Id, plan.ChapterId, firstScene, 0, "first-effect", Prose("different", 600), false, null, sourceBinding: binding),
                () => library.CommitWorkflowPassage(book.Id, plan.ChapterId, firstScene, 0, "first-effect", firstText, true, "Changed decision.", sourceBinding: binding),
                () => library.CommitWorkflowPassage(book.Id, plan.ChapterId, firstScene, 0, "first-effect", firstText, false, null, maximumWords: 900, sourceBinding: binding),
                () => library.CommitWorkflowPassage(book.Id, plan.ChapterId, firstScene, 0, "first-effect", firstText, false, null)
            }) Reject(changed, "operation retry must preserve every normalized target, revision, prose, decision, bound and source binding");
            Check(library.ChapterStatus(book.Id, plan.ChapterId).PassageIds.Count == 1 &&
                library.PrepareWorkflowChapter(book.Id, plan.ChapterId).ChapterRevision == 1,
                "conflicting retries neither append duplicate prose nor advance the chapter revision");
            Reject(() => library.CommitWorkflowPassage(book.Id, plan.ChapterId, secondScene, 1, "out-of-order",
                Prose("sequence", 100), false, null), "later scenes cannot be written before explicit completion of the current scene");
            Reject(() => library.CommitWorkflowPassage(book.Id, plan.ChapterId, firstScene, 0, "stale",
                Prose("stale", 100), false, null), "a new operation cannot commit against an old chapter revision");

            var completedFirst = library.CommitWorkflowSceneCompletion(book.Id, plan.ChapterId, firstScene, 1,
                "finish-first", "The decision and reaction are fully dramatized.");
            Check(completedFirst.PassageId is null && completedFirst.PassageWords == 0 &&
                completedFirst.SceneComplete && completedFirst.NextScene?.Id == secondScene && completedFirst.ChapterRevision == 2 &&
                library.ChapterStatus(book.Id, plan.ChapterId).TargetWords == 1000 &&
                library.ChapterStatus(book.Id, plan.ChapterId).Scenes[0].TargetWords == 500,
                "explicit completion advances to the next scene without adding prose or rewriting advisory targets");
            Reject(() => library.CommitWorkflowSceneCompletion(book.Id, plan.ChapterId, firstScene, 2,
                "finish-again", "Already complete."), "a new completion operation cannot complete an already closed scene");
            var last = library.CommitWorkflowPassage(book.Id, plan.ChapterId, secondScene, 2, "last-effect",
                Prose("consequence", 180), true, "The consequence resolves this chapter's turn.");
            Check(last.ChapterStatus == "complete" && last.ChapterWords == 780 && last.NextScene is null &&
                library.ChapterStatus(book.Id, plan.ChapterId).TargetWords == 1000,
                "all explicit natural completions finish a chapter even below its advisory word target");
            var reopened = new BookLibrary(root);
            Check(Json(first) == Json(reopened.GetWorkflowWriteReceipt(book.Id, plan.ChapterId, "first-effect")) &&
                Json(completedFirst) == Json(reopened.CommitWorkflowSceneCompletion(book.Id, plan.ChapterId, firstScene, 1,
                    "finish-first", "The decision and reaction are fully dramatized.")),
                "reopened libraries return historical receipts unchanged after later chapter operations");
            Check(reopened.GetWorkflowWriteReceipt(book.Id, plan.ChapterId, "not-executed") is null,
                "receipt reconciliation distinguishes an absent operation without executing it");
            Reject(() => reopened.GetWorkflowWriteReceipt(book.Id, plan.ChapterId + 1, "first-effect"),
                "receipt lookup rejects another chapter's operation identity");

            var audit = library.RecordChapterAudit(book.Id, plan.ChapterId, "passage", "Clarify the decision",
                "The decision needs a clearer consequence.", "Replace the first passage.", "minor", [first.PassageId.Value]);
            var revisedText = Prose("revision", 120);
            var revised = library.CommitWorkflowRevision(book.Id, plan.ChapterId, first.PassageId.Value, 3,
                "revise-first", revisedText, audit.Id);
            Check(revised.Kind == "revise" && revised.PassageId == first.PassageId && revised.PassageWords == 120 &&
                revised.SceneWords == 120 && revised.SceneComplete && revised.ChapterStatus == "complete" && revised.ChapterRevision == 4,
                "revision preserves an explicitly complete scene above the natural minimum without enforcing its advisory target");
            Check(library.ListChapterAudits(book.Id, plan.ChapterId, "open", 10).Single().HasAppliedRepair &&
                library.ListChapterAudits(book.Id, plan.ChapterId, "open", 10).Single().State == "open",
                "an audit-bound revision stores repair evidence but does not claim the audit is resolved");
            Check(Json(revised) == Json(reopened.CommitWorkflowRevision(book.Id, plan.ChapterId, first.PassageId.Value,
                3, "revise-first", revisedText, audit.Id)), "revision retries return the original revision receipt");
            Reject(() => library.CommitWorkflowRevision(book.Id, plan.ChapterId, first.PassageId.Value, 4,
                "unsafe-shrink", Prose("tiny", 30), audit.Id), "revision cannot reopen an earlier completed scene after later prose exists");
            Reject(() => library.CommitWorkflowRevision(book.Id, plan.ChapterId, first.PassageId.Value, 4,
                "revise-first", Prose("changed", 120), audit.Id), "revision operation IDs reject changed payloads");
            Check(library.ChapterStatus(book.Id, plan.ChapterId).PassageIds.Count == 2 &&
                library.PrepareWorkflowChapter(book.Id, plan.ChapterId).ChapterRevision == 4,
                "revisions replace the selected passage without creating a duplicate segment");

            var validationBook = library.Create("Validation fixture", null, null);
            var validationPlan = library.PlanChapter(validationBook.Id, 1, "Validation", null, 500,
                [("Movement", "Reach a natural outcome.", 500)]);
            var scene = validationPlan.Scenes.Single().Id;
            var beforeInvalid = Json(library.PrepareWorkflowChapter(validationBook.Id, validationPlan.ChapterId));
            foreach (var invalid in new[] { Prose("short", 24), Prose("oversized", 1001), Prose("nul", 30) + "\0", Prose("unicode", 30) + "\ud800" })
                Reject(() => library.CommitWorkflowPassage(validationBook.Id, validationPlan.ChapterId, scene, 0,
                    "invalid", invalid, false, null), "invalid prose is rejected before any manuscript write");
            Reject(() => library.CommitWorkflowPassage(validationBook.Id, validationPlan.ChapterId, scene, 0,
                "bounds", Prose("range", 50), false, null, 100, 25), "inverted passage bounds are rejected");
            Reject(() => library.CommitWorkflowPassage(validationBook.Id, validationPlan.ChapterId, scene, 0,
                "finish-empty", Prose("valid", 110), true, " "), "scene completion requires an explicit useful reason");
            Reject(() => library.CommitWorkflowPassage(validationBook.Id, validationPlan.ChapterId, scene, 0,
                "false-reason", Prose("valid", 110), false, "Not actually complete."), "a completion reason cannot imply a missing completion decision");
            Reject(() => library.CommitWorkflowPassage(validationBook.Id, validationPlan.ChapterId, scene, 0,
                "too-short-complete", Prose("shortscene", 50), true, "A claimed ending."), "short scene completion rolls back the just-inserted passage");
            Reject(() => library.CommitWorkflowPassage(validationBook.Id, validationPlan.ChapterId, scene, -1,
                "negative-revision", Prose("valid", 110), false, null), "negative expected revisions are rejected");
            Reject(() => library.CommitWorkflowPassage(validationBook.Id, validationPlan.ChapterId, scene, 0,
                "foreign-binding", Prose("foreign", 110), false, null, sourceBinding: binding), "a source binding cannot authorize another book's write");
            Check(Json(library.PrepareWorkflowChapter(validationBook.Id, validationPlan.ChapterId)) == beforeInvalid &&
                library.GetWorkflowWriteReceipt(validationBook.Id, validationPlan.ChapterId, "too-short-complete") is null,
                "failed validation and completion leave prose, status, revision and receipts unchanged");

            var unversionedBinding = library.PrepareWorkflowContext(validationBook.Id, validationPlan.ChapterId, []);
            Execute(validationBook.DatabasePath, "UPDATE chapter_scenes SET purpose='A changed canonical scene purpose' WHERE id=$id;", ("$id", scene));
            Reject(() => library.CommitWorkflowPassage(validationBook.Id, validationPlan.ChapterId, scene, 0,
                "changed-canon", Prose("canon", 110), false, null, sourceBinding: unversionedBinding),
                "changed unversioned planning context is rejected even when the chapter revision is unchanged");
            Check(library.PrepareWorkflowChapter(validationBook.Id, validationPlan.ChapterId).ChapterRevision == 0 &&
                library.GetWorkflowWriteReceipt(validationBook.Id, validationPlan.ChapterId, "changed-canon") is null,
                "stale source binding cannot produce partial manuscript state");

            var rollbackBook = library.Create("Rollback fixture", null, null);
            var rollbackPlan = library.PlanChapter(rollbackBook.Id, 1, "Atomic writes", null, 500,
                [("Movement", "Stay atomic.", 500)]);
            var rollbackScene = rollbackPlan.Scenes.Single().Id;
            library.CommitWorkflowPassage(rollbackBook.Id, rollbackPlan.ChapterId, rollbackScene, 0,
                "rollback-seed", Prose("seed", 110), false, null);
            _ = library.PrepareWorkflowContext(rollbackBook.Id, rollbackPlan.ChapterId, []);
            Execute(rollbackBook.DatabasePath,
                "INSERT INTO chapter_reviews(chapter_id,workflow_revision,note,reviewed_utc) VALUES($id,1,'Old review','2026-01-01T00:00:00Z');",
                ("$id", rollbackPlan.ChapterId));
            var beforeRollback = Json(library.PrepareWorkflowChapter(rollbackBook.Id, rollbackPlan.ChapterId));
            var chapterRevision = Scalar(rollbackBook.DatabasePath, "SELECT revision FROM chapters WHERE id=$id;", rollbackPlan.ChapterId);
            Execute(rollbackBook.DatabasePath, """
                CREATE TRIGGER abort_workflow_receipt BEFORE INSERT ON book_workflow_writes
                WHEN NEW.operation_id='atomic-finish'
                BEGIN SELECT RAISE(ABORT,'fixture receipt failure'); END;
                """);
            Reject(() => library.CommitWorkflowPassage(rollbackBook.Id, rollbackPlan.ChapterId, rollbackScene, 1,
                "atomic-finish", Prose("atomic", 110), true, "Complete after the second movement."),
                "a forced receipt-write failure aborts the complete manuscript transaction");
            Check(Json(library.PrepareWorkflowChapter(rollbackBook.Id, rollbackPlan.ChapterId)) == beforeRollback &&
                Scalar(rollbackBook.DatabasePath, "SELECT revision FROM chapters WHERE id=$id;", rollbackPlan.ChapterId) == chapterRevision &&
                library.GetWorkflowWriteReceipt(rollbackBook.Id, rollbackPlan.ChapterId, "atomic-finish") is null,
                "receipt failure rolls back prose, scene completion, chapter revision and operation evidence together");
            Execute(rollbackBook.DatabasePath, "DROP TRIGGER abort_workflow_receipt;");
            var atomic = library.CommitWorkflowPassage(rollbackBook.Id, rollbackPlan.ChapterId, rollbackScene, 1,
                "atomic-finish", Prose("atomic", 110), true, "Complete after the second movement.");
            Check(atomic.ChapterRevision == 2 && atomic.SceneComplete &&
                Scalar(rollbackBook.DatabasePath, "SELECT workflow_revision FROM chapter_reviews WHERE chapter_id=$id;", rollbackPlan.ChapterId) == 1,
                "successful mutation advances revision and makes an older review inapplicable without rewriting its evidence");

            var raceBook = library.Create("Concurrent writers", null, null);
            var racePlan = library.PlanChapter(raceBook.Id, 1, "Single revision", null, 500, [("Movement", "One writer wins.", 500)]);
            var races = await Task.WhenAll(Enumerable.Range(0, 2).Select(index => Task.Run(() =>
            {
                var instance = new BookLibrary(root);
                try
                {
                    instance.CommitWorkflowPassage(raceBook.Id, racePlan.ChapterId, racePlan.Scenes[0].Id, 0,
                        "race-" + index, Prose(index == 0 ? "orange" : "violet", 100), false, null);
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            })));
            Check(races.Count(value => value) == 1 && library.PrepareWorkflowChapter(raceBook.Id, racePlan.ChapterId).ChapterRevision == 1 &&
                library.ChapterStatus(raceBook.Id, racePlan.ChapterId).PassageIds.Count == 1,
                "separate library instances admit exactly one writer for the same expected revision");

            var legacyBook = library.Create("Legacy compatibility", null, null);
            var legacyPlan = library.PlanChapter(legacyBook.Id, 1, "Explicit completion", null, 500, [("Movement", "Complete explicitly.", 500)]);
            var legacy = library.AppendChapterPassage(legacyBook.Id, legacyPlan.ChapterId, legacyPlan.Scenes[0].Id,
                "legacy-append", Prose("legacy", 500));
            Check(legacy.Status == "writing" && library.ChapterStatus(legacyBook.Id, legacyPlan.ChapterId).Scenes[0].Status == "writing",
                "legacy append remains source-compatible but no longer completes a scene at its target");
            var legacyComplete = library.CompleteChapterScene(legacyBook.Id, legacyPlan.ChapterId,
                legacyPlan.Scenes[0].Id, "The natural movement is complete.");
            Check(legacyComplete.ChapterStatus == "complete" && legacyComplete.ChapterTargetWords == 500,
                "legacy explicit completion retains the original planned target");
            var legacyRevision = library.PrepareWorkflowChapter(legacyBook.Id, legacyPlan.ChapterId).ChapterRevision;
            library.SaveChapterContinuitySummary(legacyBook.Id, legacyPlan.ChapterId, "A corrected continuity summary.");
            Check(library.PrepareWorkflowChapter(legacyBook.Id, legacyPlan.ChapterId).ChapterRevision == legacyRevision + 1,
                "changing chapter continuity invalidates revision-bound prepared work and prior review");
            Console.WriteLine($"Books workflow writes: {checks} local SQLite assertions passed.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string Prose(string prefix, int words) =>
        string.Join(' ', Enumerable.Range(1, words).Select(index => prefix + index)) + ".";
    private static string Json<T>(T value) => JsonSerializer.Serialize(value);
    private static void Execute(string path, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadWrite }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        command.ExecuteNonQuery();
    }
    private static long Scalar(string path, string sql, long id)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadWrite }.ConnectionString);
        connection.Open(); using var command = connection.CreateCommand(); command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id); return Convert.ToInt64(command.ExecuteScalar());
    }
}
