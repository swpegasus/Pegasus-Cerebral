using System.Text.Json;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Books;

/// <summary>
/// Pure Engine policy for one bounded canon patch. The model may propose the patch, but only the
/// Engine's committed owner form can select the private accept or reject effect.
/// </summary>
public sealed class BooksCanonDecisionWorkflow : IWorkflowDefinition
{
    public const string Id = "pegasus.books:canon.decide";
    public const string Version = "1.0.0";
    internal const string Prepare = "pegasus.books:canon.patch.prepare";
    internal const string Accept = "pegasus.books:canon.patch.accept";
    internal const string Reject = "pegasus.books:canon.patch.reject";
    internal const string DecisionField = "decision";

    public WorkflowDefinitionDescriptor Descriptor { get; } = new(Id, Version,
        "Stage one exact revision-bound canon section patch and wait for an authenticated owner decision before applying it.",
        BooksChapterWorkflow.Parse("""
            {"type":"object","properties":{
              "bookId":{"type":"string","minLength":1,"maxLength":128},
              "targetSectionId":{"type":"integer","minimum":1},
              "expectedTargetRevision":{"type":"integer","minimum":1},
              "proposalTitle":{"type":"string","minLength":1,"maxLength":160},
              "replacementTitle":{"type":"string","minLength":1,"maxLength":200},
              "replacementBody":{"type":"string","minLength":1,"maxLength":16000}
            },"required":["bookId","targetSectionId","expectedTargetRevision","proposalTitle","replacementTitle","replacementBody"],
            "additionalProperties":false}
            """), ["book.read", "book.propose", "book.story.write"]);

    public WorkflowStep Advance(WorkflowRun run)
    {
        var input = BooksChapterWorkflow.Read<BooksCanonDecisionInput>(run.Submission.Input);
        var state = run.State.TryGetProperty("phase", out _)
            ? BooksChapterWorkflow.Read<CanonDecisionState>(run.State) : new CanonDecisionState();
        if (run.CancelRequested) return Finish(state, false, "The canon decision workflow was cancelled.");

        if (state.Phase == "start")
            return new(BooksChapterWorkflow.Element(state with { Phase = "prepare" }),
                new InvokeWorkflowCommand(Prepare, 1, BooksChapterWorkflow.Element(input)));

        if (state.Phase == "question")
        {
            if (run.Signal.Kind != WorkflowSignalKind.Answers || run.Questions is null)
                return Finish(state, false, "Books is waiting for the exact saved canon decision form.");
            if (run.Questions.Revision != 2 ||
                !run.Questions.Answers.TryGetValue(DecisionField, out var answer) ||
                answer is not ("accept" or "reject"))
                return Finish(state, false, "The saved canon form does not contain one valid committed decision.");
            if (state.Proposal is null)
                return Finish(state, false, "The durable canon proposal is missing from workflow state.");
            var decision = answer == "accept" ? "accepted" : "rejected";
            var command = answer == "accept" ? Accept : Reject;
            var authority = new BooksCanonWorkflowDecisionInput(state.Proposal.BookId, state.Proposal.Id,
                run.Questions.Id, run.Questions.Revision);
            return new(BooksChapterWorkflow.Element(state with { Phase = "decision", Decision = decision }),
                new InvokeWorkflowCommand(command, 1, BooksChapterWorkflow.Element(authority)));
        }

        if (run.Signal.Kind != WorkflowSignalKind.EffectResult || run.Effect is null)
            return Finish(state, false, "The Books canon workflow has no matching saved effect.");

        if (state.Phase == "prepare")
        {
            if (run.Effect.CommandId != Prepare)
                return Finish(state, false, "The canon proposal result belongs to another workflow phase.");
            if (run.Effect.State != WorkflowEffectState.Succeeded || run.Effect.Result is null)
                return Finish(state, false, run.Effect.Error ?? "The revision-bound canon proposal could not be staged.");
            var proposal = BooksChapterWorkflow.Read<BookCanonPatchProposal>(run.Effect.Result.Value);
            var label = BuildQuestionLabel(proposal);
            return new(BooksChapterWorkflow.Element(state with { Phase = "question", Proposal = proposal }),
                new AskWorkflowQuestions([new(DecisionField, label, Required: true, ["accept", "reject"])]));
        }

        if (state.Phase == "decision")
        {
            var expected = state.Decision == "accepted" ? Accept : Reject;
            if (run.Effect.CommandId != expected)
                return Finish(state, false, "The canon decision result belongs to another workflow phase.");
            if (run.Effect.State != WorkflowEffectState.Succeeded || run.Effect.Result is null)
                return Finish(state, false, run.Effect.Error ?? "The canon decision did not commit.");
            var receipt = BooksChapterWorkflow.Read<BookCanonDecisionReceipt>(run.Effect.Result.Value);
            return new(BooksChapterWorkflow.Element(state with { Phase = "complete" }),
                new CompleteWorkflow(BooksChapterWorkflow.Element(receipt)));
        }

        return Finish(state, false, "The Books canon workflow reached an unknown phase.");
    }

    private static WorkflowStep Finish(CanonDecisionState state, bool success, string message) =>
        new(BooksChapterWorkflow.Element(state with { Phase = "complete" }),
            new CompleteWorkflow(BooksChapterWorkflow.Element(new { success, message }), success,
                success ? null : message));

    private static string BuildQuestionLabel(BookCanonPatchProposal proposal)
    {
        static string OneLine(string value, int maximum)
        {
            var normalized = string.Join(' ', value.Split((char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return normalized.Length <= maximum ? normalized : normalized[..maximum] + "…";
        }
        return $"Apply exact canon proposal {proposal.Id} ({proposal.PatchKind}) to {proposal.TargetRecordId} " +
            $"at revision {proposal.ExpectedTargetRevision}? {OneLine(proposal.ProposalTitle, 160)}\n" +
            $"Current: {OneLine(proposal.OriginalTitle + " — " + proposal.OriginalBodyPreview, 640)}\n" +
            $"Replacement: {OneLine(proposal.ReplacementTitle + " — " + proposal.ReplacementBody, 900)}";
    }

    private sealed record CanonDecisionState(string Phase = "start", BookCanonPatchProposal? Proposal = null,
        string? Decision = null);
}

public sealed record BooksCanonDecisionInput(string BookId, long TargetSectionId,
    long ExpectedTargetRevision, string ProposalTitle, string ReplacementTitle, string ReplacementBody);

internal sealed record BooksCanonWorkflowDecisionInput(string BookId, long ProposalId,
    string QuestionSetId, long AnsweredQuestionRevision);
