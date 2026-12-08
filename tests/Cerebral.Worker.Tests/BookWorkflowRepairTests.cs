using System.Text.Json;
using Cerebral.Books;
using Cerebral.Core;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

public static class BookWorkflowRepairTests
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
        void Conflict(Action action, string label)
        {
            try { action(); }
            catch (BookWorkflowConflictException) { checks++; return; }
            throw new InvalidOperationException(label);
        }
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Cerebral.BookWorkflowRepairTests"));
        var root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var library = new BookLibrary(root);
            var book = library.Create("Repair transaction fixture", null, null);
            var chapter = library.PlanChapter(book.Id, 1, "The transit hearing", "A completed three-scene chapter.", 600,
                [("Arrival", "Present the mistaken permit.", 200), ("Hearing", "Reveal why the permit changed.", 200),
                 ("Departure", "Leave with the resulting obligation.", 200)]);
            var revision = library.PrepareWorkflowChapter(book.Id, chapter.ChapterId).ChapterRevision;
            var passageIds = new List<long>();
            var prose = new Dictionary<long, string>();
            foreach (var scene in chapter.Scenes)
            {
                var content = Prose("original" + scene.Id, 100);
                var receipt = library.CommitWorkflowPassage(book.Id, chapter.ChapterId, scene.Id, revision,
                    "original-" + scene.Id, content, true, "The planned scene objective is complete.");
                revision = receipt.ChapterRevision; passageIds.Add(receipt.PassageId!.Value); prose.Add(receipt.PassageId.Value, content);
            }
            var baseline = revision;
            var empty = library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline);
            Check(empty.State == "ready-for-review" && empty.Target is null && empty.RelatedAudits.Count == 0 &&
                Scalar(book.DatabasePath, "SELECT COUNT(*) FROM sqlite_master WHERE name='book_workflow_repair_proofs';") == 0,
                "Read-only repair preparation must not create tables or invent an audit.");

            var audit = library.RecordChapterAudit(book.Id, chapter.ChapterId, "transition", "Explain the permit change",
                "The causal transition is missing.", "Repair both ends of the transition.", "major", [passageIds[0], passageIds[1]]);
            var related = library.RecordChapterAudit(book.Id, chapter.ChapterId, "passage", "Clarify the first speaker",
                "The first speaker is unclear.", "Identify the speaker in this passage.", "minor", [passageIds[0]]);
            var prepared = library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline);
            Check(prepared.State == "repair-required" && prepared.Target?.Id == passageIds[0] &&
                prepared.Target.Content == prose[passageIds[0]] && prepared.Before is null &&
                prepared.After?.Content == prose[passageIds[1]] && prepared.PendingPassageIds.SequenceEqual(passageIds.Take(2)) &&
                prepared.RelatedAudits.Select(x => x.Id).SequenceEqual(new[] { audit.Id, related.Id }),
                "Repair preparation must preserve complete target/neighbor text and group overlapping critiques deterministically.");
            Reject(() => library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline,
                maximumPreparationUtf8Bytes: 1024), "An oversized exact repair context must fail rather than clip.");
            Reject(() => library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, revision + 1),
                "A repair round cannot begin at a future revision.");
            Reject(() => library.CommitWorkflowRepair(book.Id, "forged-target", prepared with
                { Target = prepared.Target! with { Content = "Invented original prose" } }, Prose("replacement", 100)),
                "Model-provided substitutions for prepared source prose cannot be committed.");
            Reject(() => library.CommitWorkflowRepair(book.Id, "forged-audit", prepared with
                { Audit = prepared.Audit! with { Id = long.MaxValue } }, Prose("replacement", 100)),
                "A missing or wrong prepared audit must not be accepted.");
            Reject(() => library.CommitWorkflowRepair(book.Id, "no-change", prepared, prepared.Target!.Content),
                "Unchanged prose is not an applied repair.");
            Check(library.FindWorkflowRepairReceipt(book.Id, "missing-repair", prepared, Prose("replacement", 100)) is null,
                "Missing repair reconciliation must remain read-only.");

            var laterAudit = library.RecordChapterAudit(book.Id, chapter.ChapterId, "passage", "Add the final consequence",
                "The consequence is not concrete.", "State the concrete consequence.", "minor", [passageIds[2]]);
            Conflict(() => library.CommitWorkflowRepair(book.Id, "stale-audit-set", prepared, Prose("replacement", 100)),
                "A new audit anywhere in the chapter invalidates a prepared replacement.");
            prepared = library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline);
            library.ConfigureAudience(book.Id, BookLibrary.DefaultAudienceConfiguration() with { Guidance = "Use precise concrete descriptions." });
            Conflict(() => library.CommitWorkflowRepair(book.Id, "stale-context", prepared, Prose("replacement", 100)),
                "Changed canon or audience rejects the stale replacement without a manuscript write.");
            prepared = library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline);
            Check(prepared.OpenAudits.Count == 3 && prepared.PendingPassageIds.SequenceEqual(passageIds),
                "The complete audit manifest must be visible and frozen before a repair.");
            var firstPrepared = prepared;
            var replacement = Prose("repairedFirst", 100);
            var first = library.CommitWorkflowRepair(book.Id, "repair-first", prepared, replacement);
            revision = first.ChapterRevision;
            Check(revision == baseline + 1 && Scalar(book.DatabasePath,
                "SELECT COUNT(*) FROM book_workflow_repair_proofs;") == 2 &&
                library.ListChapterAudits(book.Id, chapter.ChapterId, "open", 10).Count == 3,
                "A single replacement must atomically retain proof for both related audits while leaving all critiques open.");
            var originalReceipt = JsonSerializer.Serialize(first, CerebralJson.Options);
            var reopened = new BookLibrary(root);
            Check(JsonSerializer.Serialize(reopened.CommitWorkflowRepair(book.Id, "repair-first", firstPrepared, "  " + replacement + "\r\n"),
                    CerebralJson.Options) == originalReceipt &&
                JsonSerializer.Serialize(reopened.FindWorkflowRepairReceipt(book.Id, "  repair-first  ", firstPrepared, replacement),
                    CerebralJson.Options) == originalReceipt,
                "A reopened library must return the exact original receipt for equivalent normalized repair input.");
            Reject(() => library.CommitWorkflowRepair(book.Id, "repair-first", firstPrepared, Prose("different", 100)),
                "The same repair operation cannot be reused with different replacement prose.");
            Reject(() => library.FindWorkflowRepairReceipt(book.Id, "repair-first", firstPrepared with
                { AfterRevision = 0 }, replacement), "Reconciliation must compare the exact original round and full preparation.");
            Conflict(() => library.CommitWorkflowRepair(book.Id, "stale-revision", firstPrepared, Prose("another", 100)),
                "A stale prepared revision cannot be committed under another operation ID.");

            var next = reopened.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline);
            Check(next.Target?.Id == passageIds[1] && next.Before?.Content == replacement &&
                next.After?.Content == prose[passageIds[2]] && next.PendingPassageIds.SequenceEqual(passageIds.Skip(1)),
                "After restart, the already repaired shared target must not be selected again; adjacent prose is current and complete.");
            var writesBefore = Scalar(book.DatabasePath, "SELECT COUNT(*) FROM book_workflow_writes;");
            var editsBefore = Scalar(book.DatabasePath, "SELECT COUNT(*) FROM chapter_edits;");
            var proofsBefore = Scalar(book.DatabasePath, "SELECT COUNT(*) FROM book_workflow_repair_proofs;");
            ExecuteSql(book.DatabasePath, """
                CREATE TRIGGER fail_repair_proof BEFORE INSERT ON book_workflow_repair_proofs
                BEGIN SELECT RAISE(ABORT,'fixture repair proof failure'); END;
                """);
            var failed = false;
            try { library.CommitWorkflowRepair(book.Id, "repair-second", next, Prose("repairedSecond", 100)); }
            catch (SqliteException error) when (error.SqliteErrorCode == 19) { failed = true; }
            finally { ExecuteSql(book.DatabasePath, "DROP TRIGGER fail_repair_proof;"); }
            Check(failed && library.PrepareWorkflowChapter(book.Id, chapter.ChapterId).ChapterRevision == revision &&
                library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline).Target?.Content == prose[passageIds[1]] &&
                Scalar(book.DatabasePath, "SELECT COUNT(*) FROM book_workflow_writes;") == writesBefore &&
                Scalar(book.DatabasePath, "SELECT COUNT(*) FROM chapter_edits;") == editsBefore &&
                Scalar(book.DatabasePath, "SELECT COUNT(*) FROM book_workflow_repair_proofs;") == proofsBefore,
                "A failed proof write must roll back prose, chapter revision, edit evidence and receipt atomically.");
            var second = library.CommitWorkflowRepair(book.Id, "repair-second", next, Prose("repairedSecond", 100));
            revision = second.ChapterRevision;
            var thirdPrepared = library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline);
            Check(thirdPrepared.Target?.Id == passageIds[2] && thirdPrepared.After is null &&
                thirdPrepared.RelatedAudits.Single().Id == laterAudit.Id,
                "Multi-passage audit repair advances once per deterministic passage, without cycling overlapping audits.");
            revision = library.CommitWorkflowRepair(book.Id, "repair-third", thirdPrepared, Prose("repairedThird", 100)).ChapterRevision;
            var ready = library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline);
            Check(ready.State == "ready-for-review" && ready.PendingPassageIds.Count == 0 && ready.Target is null &&
                library.ListChapterAudits(book.Id, chapter.ChapterId, "open", 10).Count == 3,
                "Current repairs complete a round without approving or resolving any audit.");
            Reject(() => library.CommitWorkflowRepair(book.Id, "invent-target", ready, Prose("unrequested", 100)),
                "A ready-for-review result is not permission to invent a replacement target.");
            var listedReady = library.ListChapterAudits(book.Id, chapter.ChapterId, "open", 10);
            Check(listedReady.Single(x => x.Id == audit.Id).HasAppliedRepair &&
                listedReady.Single(x => x.Id == related.Id).HasAppliedRepair,
                "The legacy audit view must report current grouped proof for primary and secondary critiques consistently.");
            var review = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, maximumBatchUtf8Bytes: 32768);
            Check(review.OpenAudits.Count == 3 && review.OpenAudits.All(x => x.HasAppliedRepair),
                "The fresh reviewer must receive applied-edit evidence for secondary overlapping audits too.");
            var nextRound = library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, revision);
            Check(nextRound.State == "repair-required" && nextRound.PendingPassageIds.SequenceEqual(passageIds),
                "A new bounded round must allow further repair when fresh review leaves previous critiques unresolved.");

            revision = library.CommitWorkflowRevision(book.Id, chapter.ChapterId, passageIds[0], revision,
                "manual-change", Prose("manualFirst", 100)).ChapterRevision;
            var afterManual = library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline);
            Check(afterManual.PendingPassageIds.SequenceEqual([passageIds[0]]) &&
                afterManual.Target?.Content == Prose("manualFirst", 100),
                "A later ordinary edit invalidates repair proof for that exact passage revision.");
            var listedStale = library.ListChapterAudits(book.Id, chapter.ChapterId, "open", 10);
            Check(!listedStale.Single(x => x.Id == audit.Id).HasAppliedRepair &&
                !listedStale.Single(x => x.Id == related.Id).HasAppliedRepair &&
                listedStale.Single(x => x.Id == laterAudit.Id).HasAppliedRepair,
                "The legacy audit view must reject stale primary proof despite its older generic edit record.");
            Reject(() => library.ResolveChapterAudit(book.Id, chapter.ChapterId, audit.Id, "repaired", "Try stale primary proof."),
                "Direct audit resolution must reject stale primary workflow proof.");
            Reject(() => library.ResolveChapterAudit(book.Id, chapter.ChapterId, related.Id, "repaired", "Try stale secondary proof."),
                "Direct audit resolution must reject stale grouped workflow proof.");
            var staleRepairReview = library.PrepareWorkflowReview(book.Id, chapter.ChapterId, revision, maximumBatchUtf8Bytes: 32768);
            Check(!staleRepairReview.OpenAudits.Single(x => x.Audit.Id == audit.Id).HasAppliedRepair &&
                !staleRepairReview.OpenAudits.Single(x => x.Audit.Id == related.Id).HasAppliedRepair &&
                staleRepairReview.OpenAudits.Single(x => x.Audit.Id == laterAudit.Id).HasAppliedRepair,
                "Stale primary and grouped audit proof cannot fall back to old generic edit evidence; unchanged passages retain current proof.");
            var invalidResolution = new BookWorkflowReviewAssessment(chapter.ChapterId, revision,
                staleRepairReview.AllPassageIds, staleRepairReview.BatchStartIndex, staleRepairReview.NextPassageIndex,
                staleRepairReview.MaximumBatchUtf8Bytes, staleRepairReview.Context,
                staleRepairReview.OpenAudits.Select(x => x.Audit.Id).ToArray(), [],
                [new(audit.Id, "repaired", "This must not revive stale repair evidence.")], "Review after manual change.");
            Reject(() => library.CommitWorkflowReview(book.Id, "reject-stale-repair-proof", invalidResolution),
                "Fresh review cannot resolve a primary audit after its revision-bound repair proof became stale.");
            Check(JsonSerializer.Serialize(library.FindWorkflowRepairReceipt(book.Id, "repair-first", firstPrepared, replacement),
                    CerebralJson.Options) == originalReceipt,
                "Later edits do not rewrite historical repair receipts.");

            revision = library.CommitWorkflowRepair(book.Id, "renew-current-proof", afterManual, Prose("renewedFirst", 100)).ChapterRevision;
            var resolved = library.ResolveChapterAudit(book.Id, chapter.ChapterId, related.Id, "repaired", "Author reviewed the exact repaired passage.");
            var listedResolved = library.ListChapterAudits(book.Id, chapter.ChapterId, "all", 10).Single(x => x.Id == related.Id);
            Check(resolved.State == "resolved" && listedResolved.HasAppliedRepair && listedResolved.State == "resolved",
                "Direct author resolution must accept current grouped proof and retain truthful evidence in the resolved audit view.");

            var auditPath = book.DatabasePath;
            ExecuteSql(auditPath, $"UPDATE chapter_audits SET passage_ids='999999' WHERE id={laterAudit.Id};");
            Reject(() => library.PrepareWorkflowRepair(book.Id, chapter.ChapterId, revision, baseline),
                "Missing or inactive audit passage references must fail explicitly rather than be skipped.");
            Console.WriteLine(JsonSerializer.Serialize(new { success = true, bookWorkflowRepairChecks = checks,
                evidence = "real isolated SQLite transactions with deterministic replacement prose", modelUsed = false }));
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var checkedRoot = Path.GetFullPath(root);
            if (!checkedRoot.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || checkedRoot == parent)
                throw new InvalidOperationException("Repair fixture cleanup escaped its owned parent.");
            if (Directory.Exists(checkedRoot)) Directory.Delete(checkedRoot, true);
        }
    }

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
