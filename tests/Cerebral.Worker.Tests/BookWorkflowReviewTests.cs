using System.Text;
using System.Text.Json;
using Cerebral.Books;
using Cerebral.Core;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

public static class BookWorkflowReviewTests
{
    public static Task RunAsync()
    {
        var checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; }
        void Reject(Action action, string label)
        {
            try { action(); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            { checks++; return; }
            throw new InvalidOperationException(label);
        }
        var scratch = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Cerebral.BookWorkflowReviewTests"));
        var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var library = new BookLibrary(root);
            var book = library.Create("Durable review fixture", null, null);
            var chapter = library.PlanChapter(book.Id, 1, "The permit counter", "Three ordered scenes reach a completed outcome.", 600,
                [("Arrival", "Reach the counter.", 200), ("Dispute", "Reveal the mistaken identity.", 200), ("Departure", "Leave with a consequence.", 200)]);
            var revision = library.PrepareWorkflowChapter(book.Id, chapter.ChapterId).ChapterRevision;
            var originals = new Dictionary<long, string>();
            for (var scene = 0; scene < chapter.Scenes.Count; scene++)
                for (var part = 0; part < 2; part++)
                {
                    var content = Prose($"scene{scene}part{part}", 100);
                    var write = library.CommitWorkflowPassage(book.Id, chapter.ChapterId, chapter.Scenes[scene].Id,
                        revision, $"passage-{scene}-{part}", content, part == 1, part == 1 ? "The planned scene objective is complete." : null);
                    revision = write.ChapterRevision; originals.Add(write.PassageId!.Value, content);
                }
            Check(library.PrepareWorkflowChapter(book.Id, chapter.ChapterId).Chapter.Status == "complete",
                "The fixture must complete each planned scene explicitly.");
            var initialContext = library.PrepareWorkflowContext(book.Id, chapter.ChapterId, []);
            var initialStatus = library.GetWorkflowReviewStatus(book.Id, chapter.ChapterId, revision, initialContext);
            Check(initialStatus.State == "needs-review" && initialStatus.NextPassageIndex == 0 &&
                Scalar(book.DatabasePath, "SELECT COUNT(*) FROM sqlite_master WHERE name='book_workflow_review_progress';") == 0,
                "Initial status must be read only, reporting the first cursor without creating review tables.");
            var prepared = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, maximumBatchUtf8Bytes: 4096);
            Check(prepared.BatchCount > 1 && prepared.AllPassageIds.Count == 6 && prepared.BatchStartIndex == 0 &&
                prepared.Passages.All(x => originals[x.Id] == x.Content) && prepared.BoundaryPassage is null,
                "Preparation must return exact complete selected passages and the entire ordered passage manifest.");
            Check(prepared.Utf8Bytes == Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(prepared, CerebralJson.Options)) &&
                prepared.Context.Sources.Any(x => x.Id == "chapter") && prepared.Context.Sources.Any(x => x.Id == "audience"),
                "Preparation must report its exact byte size with plan/audience source bindings.");
            Reject(() => library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, prepared.NextPassageIndex, 4096),
                "A caller cannot jump ahead of committed review progress.");
            Reject(() => library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, maximumBatchUtf8Bytes: 1024),
                "An oversized complete passage must fail explicitly rather than return clipped prose.");

            var reviewedPassage = prepared.Passages[0].Id;
            var firstAssessment = Assessment(prepared) with { Findings = [new("passage", "Clarify the motive",
                "The motive is absent from this passage.", "Add the specific motive at this location.", "major", [reviewedPassage])] };
            Check(library.FindWorkflowReviewReceipt(book.Id, "review-first", firstAssessment) is null,
                "Read-only reconciliation reports a missing receipt without writing or advancing.");
            var firstReceipt = library.CommitWorkflowReview(book.Id, "review-first", firstAssessment);
            Check(firstReceipt.State == "reviewing" && firstReceipt.AuditIds.Count == 1,
                "A nonfinal batch must retain its finding and advance only the review cursor.");
            var serializedReceipt = JsonSerializer.Serialize(firstReceipt, CerebralJson.Options);
            var reopened = new BookLibrary(root);
            var resumedStatus = reopened.GetWorkflowReviewStatus(book.Id, chapter.ChapterId, revision, prepared.Context);
            Check(resumedStatus.State == "reviewing" && resumedStatus.NextPassageIndex == firstReceipt.NextPassageIndex &&
                reopened.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, resumedStatus.NextPassageIndex, 4096).BatchStartIndex == resumedStatus.NextPassageIndex,
                "A new workflow can resume the exact saved review cursor after a process interruption.");
            Check(JsonSerializer.Serialize(reopened.CommitWorkflowReview(book.Id, "review-first", firstAssessment), CerebralJson.Options) == serializedReceipt &&
                JsonSerializer.Serialize(reopened.FindWorkflowReviewReceipt(book.Id, "review-first", firstAssessment), CerebralJson.Options) == serializedReceipt,
                "A reopened library must recover exactly the original receipt without duplicate findings.");
            Check(Scalar(book.DatabasePath, "SELECT COUNT(*) FROM chapter_audits;") == 1 &&
                Scalar(book.DatabasePath, "SELECT COUNT(*) FROM book_workflow_review_writes;") == 1,
                "Lost-acknowledgement retry must have one audit and one durable review commit.");
            Reject(() => library.CommitWorkflowReview(book.Id, "review-first", firstAssessment with { Note = "Different assessment" }),
                "The same effect ID cannot be reused with different normalized input.");
            Reject(() => library.FindWorkflowReviewReceipt(book.Id, "review-first", firstAssessment with { NextPassageIndex = 1 }),
                "Reconciliation must compare original complete arguments.");
            var cursor = firstReceipt.NextPassageIndex;
            BookWorkflowReviewAssessment? lastAssessment = null;
            BookWorkflowReviewCommitReceipt lastReceipt = firstReceipt;
            while (cursor < prepared.AllPassageIds.Count)
            {
                var next = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, cursor, 4096);
                Check(next.BoundaryPassage is { } boundary && boundary.Content == originals[boundary.Id] &&
                    next.Passages.All(x => originals[x.Id] == x.Content), "Every review boundary must be a complete exact passage.");
                var assessment = Assessment(next);
                if (lastAssessment is null)
                {
                    var reordered = assessment.AllPassageIds.Reverse().ToArray();
                    Reject(() => library.CommitWorkflowReview(book.Id, "bad-manifest", assessment with { AllPassageIds = reordered }),
                        "A review cannot commit against a reordered full manuscript manifest.");
                    var foreign = assessment.Context with { BookId = new string('a', 32) };
                    Reject(() => library.CommitWorkflowReview(book.Id, "bad-context-book", assessment with { Context = foreign }),
                        "A review cannot adopt context belonging to another book.");
                    var tamperedSources = assessment.Context.Sources.ToArray();
                    tamperedSources[0] = tamperedSources[0] with { Content = tamperedSources[0].Content + " changed" };
                    Reject(() => library.CommitWorkflowReview(book.Id, "bad-context-content",
                        assessment with { Context = assessment.Context with { Sources = tamperedSources } }),
                        "A review cannot adopt changed source text.");
                }
                lastAssessment = assessment;
                lastReceipt = library.CommitWorkflowReview(book.Id, "review-" + cursor, assessment);
                cursor = lastReceipt.NextPassageIndex;
            }
            Check(lastReceipt.State == "needs-repair" && Scalar(book.DatabasePath, "SELECT COUNT(*) FROM chapter_reviews;") == 0,
                "Completing all review batches with an unresolved finding must not promote the chapter as reviewed.");
            var repairStatus = library.GetWorkflowReviewStatus(book.Id, chapter.ChapterId, revision, prepared.Context);
            Check(repairStatus.State == "needs-repair" && repairStatus.NextPassageIndex == prepared.AllPassageIds.Count,
                "A restarted workflow must see completed review coverage and outstanding repair without reviewing again.");
            Reject(() => library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, 0, 4096),
                "A completed review cursor cannot be silently restarted with the same manuscript and source context.");

            var repair = library.CommitWorkflowRevision(book.Id, chapter.ChapterId, reviewedPassage, revision, "repair-motive",
                Prose("repairedMotive", 100), firstReceipt.AuditIds[0]);
            var oldRevision = revision; revision = repair.ChapterRevision;
            Check(revision == oldRevision + 1 && library.ListChapterAudits(book.Id, chapter.ChapterId, "open", 10).Count == 1,
                "Applying a repair must advance revision while leaving critique resolution to a fresh review.");
            Reject(() => library.CommitWorkflowReview(book.Id, "stale-after-repair", lastAssessment!),
                "A repair invalidates a previously prepared review assessment.");
            Check(JsonSerializer.Serialize(library.FindWorkflowReviewReceipt(book.Id, "review-first", firstAssessment), CerebralJson.Options) == serializedReceipt,
                "A later repair must not rewrite an earlier review receipt.");
            var repairedContext = library.PrepareWorkflowContext(book.Id, chapter.ChapterId, []);
            var restartedStatus = library.GetWorkflowReviewStatus(book.Id, chapter.ChapterId, revision, repairedContext);
            Check(restartedStatus.State == "needs-review" && restartedStatus.NextPassageIndex == 0,
                "A manuscript revision invalidates old review coverage and exposes a fresh read-only cursor.");
            Reject(() => library.GetWorkflowReviewStatus(book.Id, chapter.ChapterId, oldRevision, prepared.Context),
                "A status query cannot claim readiness using stale manuscript revision and context.");
            var afterRepair = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, 0, 4096);
            Check(afterRepair.BatchStartIndex == 0 && afterRepair.OpenAudits.Single().HasAppliedRepair,
                "A repaired manuscript starts a new complete pass with durable applied-edit evidence.");
            var resolution = Assessment(afterRepair) with { Resolutions = [new(firstReceipt.AuditIds[0], "repaired", "The revised passage now states the motive.")] };
            lastReceipt = library.CommitWorkflowReview(book.Id, "repair-review-first", resolution);
            Check(lastReceipt.ResolvedAuditIds.SequenceEqual(firstReceipt.AuditIds) &&
                library.ListChapterAudits(book.Id, chapter.ChapterId, "open", 10).Count == 0,
                "Fresh review must atomically resolve an audit only with applied repair evidence.");
            cursor = lastReceipt.NextPassageIndex;
            while (cursor < afterRepair.AllPassageIds.Count)
            {
                var next = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, cursor, 4096);
                lastReceipt = library.CommitWorkflowReview(book.Id, "repair-review-" + cursor, Assessment(next));
                cursor = lastReceipt.NextPassageIndex;
            }
            Check(lastReceipt.State == "reviewed" &&
                Scalar(book.DatabasePath, "SELECT workflow_revision FROM chapter_reviews;") == revision,
                "Only a fully reviewed fixed revision without open findings may be promoted.");
            var completeStatus = reopened.GetWorkflowReviewStatus(book.Id, chapter.ChapterId, revision, afterRepair.Context);
            Check(completeStatus.State == "reviewed" && completeStatus.NextPassageIndex == afterRepair.AllPassageIds.Count,
                "A new run must recover exact reviewed readiness without repeating or rewriting the completed pass.");
            Check(Scalar(book.DatabasePath, "SELECT COUNT(*) FROM chapter_passages;") == 6,
                "Review and repair receipts must not create another manuscript corpus.");

            var otherPassage = afterRepair.AllPassageIds[1];
            var changed = library.CommitWorkflowRevision(book.Id, chapter.ChapterId, otherPassage, revision, "later-edit", Prose("laterEdit", 100));
            revision = changed.ChapterRevision;
            Check(Scalar(book.DatabasePath, "SELECT workflow_revision FROM chapter_reviews;") != revision,
                "A later manuscript edit must invalidate the prior completed review revision.");
            var beforeAudienceChange = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, 0, 4096);
            library.ConfigureAudience(book.Id, BookLibrary.DefaultAudienceConfiguration() with { Guidance = "Emphasize concrete descriptions." });
            Reject(() => library.CommitWorkflowReview(book.Id, "stale-audience", Assessment(beforeAudienceChange)),
                "Changed audience/context must reject assessment even if the manuscript revision is unchanged.");
            Reject(() => library.GetWorkflowReviewStatus(book.Id, chapter.ChapterId, revision, beforeAudienceChange.Context),
                "A status query rejects stale canon/audience binding instead of claiming old review coverage.");
            var changedContext = library.PrepareWorkflowContext(book.Id, chapter.ChapterId, []);
            var changedContextStatus = library.GetWorkflowReviewStatus(book.Id, chapter.ChapterId, revision, changedContext);
            Check(changedContextStatus.State == "needs-review" && changedContextStatus.NextPassageIndex == 0,
                "Changed canon/audience restarts a fresh exact-context review pass.");
            var refreshed = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, 0, 4096);
            var unsupportedResolutionAudit = library.RecordChapterAudit(book.Id, chapter.ChapterId, "passage", "Unapplied repair",
                "This critique has no applied edit.", "Revise the exact affected passage.", "minor", [refreshed.Passages[0].Id]);
            refreshed = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, 0, 4096);
            var invalidResolution = Assessment(refreshed) with
            { Resolutions = [new(unsupportedResolutionAudit.Id, "repaired", "Claim without an edit.")] };
            var receiptsBefore = Scalar(book.DatabasePath, "SELECT COUNT(*) FROM book_workflow_review_writes;");
            Reject(() => library.CommitWorkflowReview(book.Id, "unproved-resolution", invalidResolution),
                "The reviewer cannot assert repaired without a durable audit-bound edit.");
            Check(Scalar(book.DatabasePath, "SELECT COUNT(*) FROM book_workflow_review_writes;") == receiptsBefore &&
                library.ListChapterAudits(book.Id, chapter.ChapterId, "open", 10).Any(x => x.Id == unsupportedResolutionAudit.Id),
                "Failed review validation must leave audits and receipts unchanged.");
            Reject(() => library.CommitWorkflowReview(book.Id, "automatic-decline", invalidResolution with
                { Resolutions = [new(unsupportedResolutionAudit.Id, "declined", "Model prefers ignoring it.")] }),
                "An automatic reviewer cannot decline an audit without an author decision.");
            var auditCount = Scalar(book.DatabasePath, "SELECT COUNT(*) FROM chapter_audits;");
            var progressRevision = Scalar(book.DatabasePath, "SELECT workflow_revision FROM book_workflow_review_progress;");
            ExecuteSql(book.DatabasePath, """
                CREATE TRIGGER fail_review_receipt BEFORE INSERT ON book_workflow_review_writes
                BEGIN SELECT RAISE(ABORT,'fixture review receipt failure'); END;
                """);
            var aborted = false;
            try
            {
                library.CommitWorkflowReview(book.Id, "rollback-review", Assessment(refreshed) with
                { Findings = [new("passage", "Atomic finding", "This should roll back.", "Repair this exact site.", "minor", [refreshed.Passages[0].Id])] });
            }
            catch (SqliteException error) when (error.SqliteErrorCode == 19) { aborted = true; }
            finally { ExecuteSql(book.DatabasePath, "DROP TRIGGER fail_review_receipt;"); }
            Check(aborted && Scalar(book.DatabasePath, "SELECT COUNT(*) FROM chapter_audits;") == auditCount &&
                Scalar(book.DatabasePath, "SELECT workflow_revision FROM book_workflow_review_progress;") == progressRevision &&
                Scalar(book.DatabasePath, "SELECT COUNT(*) FROM book_workflow_review_writes;") == receiptsBefore,
                "A receipt-write failure must roll back findings, review progress and completion in the same SQL transaction.");

            var advisoryBook = library.Create("Advisory review fixture", null, null);
            var advisoryChapter = library.PlanChapter(advisoryBook.Id, 1, "The quiet handoff", "Three complete scenes.", 501,
                [("Handoff", "Complete the planned handoff.", 167), ("Departure", "Leave with the result.", 167),
                    ("Aftermath", "Show the immediate consequence.", 167)]);
            var advisoryRevision = library.PrepareWorkflowChapter(advisoryBook.Id, advisoryChapter.ChapterId).ChapterRevision;
            var advisoryWrite = library.CommitWorkflowPassage(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryChapter.Scenes[0].Id, advisoryRevision, "advisory-passage", Prose("adv", 100), true,
                "The handoff is complete.");
            advisoryRevision = advisoryWrite.ChapterRevision;
            var advisorySecondWrite = library.CommitWorkflowPassage(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryChapter.Scenes[1].Id, advisoryRevision, "advisory-second-passage", Prose("adv2", 100), true,
                "The departure is complete.");
            advisoryRevision = advisorySecondWrite.ChapterRevision;
            var advisoryThirdWrite = library.CommitWorkflowPassage(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryChapter.Scenes[2].Id, advisoryRevision, "advisory-third-passage", Prose("adv3", 100), true,
                "The aftermath is complete.");
            advisoryRevision = advisoryThirdWrite.ChapterRevision;
            var advisoryReview = library.PrepareWorkflowReview(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryRevision, maximumBatchUtf8Bytes: 2000);
            var advisoryAssessment = Assessment(advisoryReview) with
            {
                Findings =
                [
                    new("passage", "Optional pace trim", "The scene could be shorter.", "Consider a tighter cadence.",
                        "minor", [advisoryWrite.PassageId!.Value]) { Category = "pacing" },
                    new("passage", "Tone transition", "The opening tone shifts softly.", "Consider smoothing the transition.",
                        "note", [advisoryWrite.PassageId.Value]) { Category = "tone" },
                    new("passage", "Possible continuity nuance", "A transition may deserve another look.",
                        "Consider checking it during author review.", "minor", [advisoryWrite.PassageId.Value])
                        { Category = "continuity" }
                ]
            };
            var advisoryFirstReceipt = library.CommitWorkflowReview(advisoryBook.Id, "advisory-review", advisoryAssessment);
            var advisoryFinalReview = library.PrepareWorkflowReview(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryRevision, advisoryFirstReceipt.NextPassageIndex, maximumBatchUtf8Bytes: 2000);
            var advisoryReceipt = library.CommitWorkflowReview(advisoryBook.Id, "advisory-review-final", Assessment(advisoryFinalReview));
            var advisoryRows = library.ListChapterAudits(advisoryBook.Id, advisoryChapter.ChapterId, "open", 10);
            Check(advisoryFirstReceipt.State == "reviewing" && advisoryReceipt.State == "reviewed-with-advisories" &&
                advisoryReceipt.AdvisoryAuditIds.Count == 3 &&
                advisoryRows.Count == 3 && advisoryRows.All(x => x.Actionability == "advisory" &&
                    x.ObservedRevision == advisoryRevision) &&
                library.ChapterStatus(advisoryBook.Id, advisoryChapter.ChapterId).OpenAuditCount == 0,
                "Workflow notes and stylistic minor findings must remain durable advisories without blocking chapter readiness.");
            Check(new BookLibrary(root).GetWorkflowReviewStatus(advisoryBook.Id, advisoryChapter.ChapterId,
                    advisoryRevision, advisoryReview.Context).State == "reviewed-with-advisories" &&
                library.PrepareWorkflowRepair(advisoryBook.Id, advisoryChapter.ChapterId, advisoryRevision,
                    advisoryRevision).State == "ready-for-review",
                "Advisory readiness must survive restart and advisories must never enter automatic repair selection.");
            Reject(() => library.CommitWorkflowReview(advisoryBook.Id, "bad-advisory-category", advisoryAssessment with
                { Findings = [advisoryAssessment.Findings[0] with { Category = "model-choice" }] }),
                "The host must reject an unrecognized model-authored category instead of accepting model-defined actionability.");

            var changedAdvisory = library.CommitWorkflowRevision(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryWrite.PassageId.Value, advisoryRevision, "advisory-revision", Prose("chg", 100));
            advisoryRevision = changedAdvisory.ChapterRevision;
            var requiredReview = library.PrepareWorkflowReview(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryRevision, maximumBatchUtf8Bytes: 2000);
            var requiredFirstReceipt = library.CommitWorkflowReview(advisoryBook.Id, "required-review", Assessment(requiredReview) with
            {
                Findings = [new("passage", "Broken continuity", "The handoff contradicts the prior event.",
                    "Restore the established event.", "major", [advisoryWrite.PassageId.Value]) { Category = "continuity" }]
            });
            var requiredFinalReview = library.PrepareWorkflowReview(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryRevision, requiredFirstReceipt.NextPassageIndex, maximumBatchUtf8Bytes: 2000);
            var requiredReceipt = library.CommitWorkflowReview(advisoryBook.Id, "required-review-final", Assessment(requiredFinalReview));
            var mixedRows = library.ListChapterAudits(advisoryBook.Id, advisoryChapter.ChapterId, "open", 10);
            var requiredRepair = library.PrepareWorkflowRepair(advisoryBook.Id, advisoryChapter.ChapterId,
                advisoryRevision, advisoryRevision);
            Check(requiredReceipt.State == "needs-repair" && mixedRows.Count == 4 &&
                mixedRows.Count(x => x.Actionability == "advisory") == 3 &&
                mixedRows.Count(x => x.Actionability == "repair-required") == 1 &&
                requiredRepair.OpenAudits.Count == 1 && requiredRepair.Audit?.Title == "Broken continuity",
                "A major concrete defect must block review and automatic repair must exclude retained advisories.");
            Console.WriteLine(JsonSerializer.Serialize(new { success = true, bookWorkflowReviewChecks = checks,
                evidence = "real isolated SQLite domain transactions with deterministic assessments", modelUsed = false }));
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var checkedRoot = Path.GetFullPath(root);
            if (!checkedRoot.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || checkedRoot == scratch)
                throw new InvalidOperationException("Scratch cleanup escaped its owned parent.");
            if (Directory.Exists(checkedRoot)) Directory.Delete(checkedRoot, true);
        }
    }

    private static BookWorkflowReviewAssessment Assessment(BookWorkflowReviewPreparation value) =>
        new(value.Chapter.ChapterId, value.ChapterRevision, value.AllPassageIds, value.BatchStartIndex, value.NextPassageIndex,
            value.MaximumBatchUtf8Bytes, value.Context, value.OpenAudits.Select(x => x.Audit.Id).ToArray(), [], [],
            "Reviewed the complete supplied passages against the chapter plan, audience and continuity.");

    private static string Prose(string prefix, int words) =>
        string.Join(' ', Enumerable.Range(0, words).Select(x => prefix + x.ToString("D3"))) + ".";

    private static void ExecuteSql(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open(); using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
    }

    private static long Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path,
            Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open(); using var command = connection.CreateCommand(); command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
