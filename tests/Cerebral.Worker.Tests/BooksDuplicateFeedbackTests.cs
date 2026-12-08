using System.Text.RegularExpressions;
using Cerebral.Books;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Actual local SQLite passage admission with bounded duplicate-repair feedback; no inference.</summary>
public static class BooksDuplicateFeedbackTests
{
    public static Task RunAsync()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cerebral-books-duplicate-feedback-" + Guid.NewGuid().ToString("N")));
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("Books duplicate feedback: " + message);
            checks++;
        }
        string Rejection(Action action)
        {
            try { action(); }
            catch (InvalidOperationException error) { return error.Message; }
            throw new InvalidOperationException("Books duplicate feedback: expected duplicate rejection.");
        }
        try
        {
            var library = new BookLibrary(root);
            var book = library.Create("Duplicate feedback fixture", null, null);
            var plan = library.PlanChapter(book.Id, 1, "A repeated boundary", null, 1000,
                [("Movement", "Reach a decision without repeating the boundary.", 1000)]);
            const string repeated = "The brass captain folded his map beneath the silent console while a nervous mechanic " +
                "counted sparks along the damaged corridor. Beyond the station windows three pale moons watched " +
                "the crew prepare their unlikely escape. Nobody mentioned the missing shuttle because everyone " +
                "had already agreed that discussing an absent vehicle would only encourage the navigation computer " +
                "to invent another parking charge.";
            var original = Prose("original", 100) + " " + repeated;
            var first = library.CommitWorkflowPassage(book.Id, plan.ChapterId, plan.Scenes[0].Id, 0,
                "original", original, false, null);
            var candidate = Prose("newopening", 100) + " " + repeated + " " + Prose("newending", 100);
            string RejectCopy() => Rejection(() => library.CommitWorkflowPassage(book.Id, plan.ChapterId,
                plan.Scenes[0].Id, first.ChapterRevision, "duplicate", candidate, false, null));
            var message = RejectCopy();
            const string marker = " Shared five-word samples (normalized): ";
            var markerIndex = message.IndexOf(marker, StringComparison.Ordinal);
            Check(markerIndex > 0 && message.Contains("substantially duplicates passage " + first.PassageId, StringComparison.Ordinal),
                "material copied wording remains rejected and identifies the existing passage");
            var samples = message[(markerIndex + marker.Length)..];
            Check(samples.Length <= 120 && !message.Contains(repeated, StringComparison.Ordinal),
                "diagnostic samples are bounded and never echo the full copied passage");
            var phrases = Regex.Matches(samples, "\"([^\"]+)\"").Select(x => x.Groups[1].Value).ToArray();
            Check(phrases.Length is >= 1 and <= 3 && phrases.All(x => x.Split(' ').Length == 5),
                "feedback contains at most three complete five-word samples");
            var expectedWords = Regex.Matches(repeated.ToLowerInvariant(), @"[\p{L}\p{N}]+")
                .Select(x => x.Value).ToArray();
            Check(phrases.Select((phrase, index) => phrase == string.Join(' ', expectedWords, index * 5, 5)).All(x => x),
                "samples follow candidate order and do not overlap");
            Check(!samples.Contains("original", StringComparison.Ordinal) &&
                !samples.Contains("newopening", StringComparison.Ordinal) && !samples.Contains("newending", StringComparison.Ordinal),
                "feedback exposes only shared wording, never unrelated source or candidate text");
            Check(RejectCopy() == message, "identical rejected requests produce deterministic repair feedback");
            Check(library.PrepareWorkflowChapter(book.Id, plan.ChapterId).ChapterRevision == first.ChapterRevision &&
                library.ChapterStatus(book.Id, plan.ChapterId).PassageIds.Count == 1 &&
                library.GetWorkflowWriteReceipt(book.Id, plan.ChapterId, "duplicate") is null,
                "duplicate feedback does not persist rejected prose, revision changes, or a success receipt");

            var briefReuse = "The brass captain folded his " + Prose("continuation", 120);
            var next = library.CommitWorkflowPassage(book.Id, plan.ChapterId, plan.Scenes[0].Id,
                first.ChapterRevision, "ordinary-continuation", briefReuse, false, null);
            Check(next.ChapterRevision == first.ChapterRevision + 1,
                "one incidental shared five-word phrase does not become a new rejection threshold");

            var vectorBook = library.Create("Content-vector feedback fixture", null, null);
            var vectorPlan = library.PlanChapter(vectorBook.Id, 1, "Repeated content without copied phrases", null, 500,
                [("Movement", "Exercise content evidence independently.", 500)]);
            var vocabulary = Enumerable.Range(1, 120).Select(x => "material" + x).ToArray();
            var source = library.CommitWorkflowPassage(vectorBook.Id, vectorPlan.ChapterId, vectorPlan.Scenes[0].Id, 0,
                "vector-source", string.Join(' ', vocabulary), false, null);
            var vectorMessage = Rejection(() => library.CommitWorkflowPassage(vectorBook.Id, vectorPlan.ChapterId,
                vectorPlan.Scenes[0].Id, source.ChapterRevision, "vector-copy", string.Join(' ', vocabulary.Reverse()), false, null));
            Check(vectorMessage.Contains("substantially duplicates", StringComparison.Ordinal) &&
                !vectorMessage.Contains(marker, StringComparison.Ordinal) && !vectorMessage.Contains("material1", StringComparison.Ordinal),
                "content-vector rejection remains enforced without inventing verbatim evidence");

            var slightReuse = string.Join(' ', vocabulary.Take(5)) + " " + string.Join(' ', vocabulary.Skip(5).Reverse());
            var slightMessage = Rejection(() => library.CommitWorkflowPassage(vectorBook.Id, vectorPlan.ChapterId,
                vectorPlan.Scenes[0].Id, source.ChapterRevision, "vector-incidental-phrase", slightReuse, false, null));
            Check(!slightMessage.Contains(marker, StringComparison.Ordinal),
                "an incidental phrase in a content-vector rejection is not presented as material copied wording");
            Console.WriteLine($"Books duplicate feedback: {checks} local SQLite assertions passed.");
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string Prose(string prefix, int words) =>
        string.Join(' ', Enumerable.Range(1, words).Select(index => prefix + index)) + ".";
}
