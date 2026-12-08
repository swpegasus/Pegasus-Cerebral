using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Persistence;

namespace Cerebral.Engine.Tests;

public static class WorkflowOwnerMessageTests
{
    public static void Run(string fixtureRoot, Action<bool, string> check)
    {
        static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (WorkflowConflictException) { return true; }
        }
        var journal = new EventJournal(Path.Combine(fixtureRoot, "owner-message.db"));
        var store = new WorkflowStore(journal);
        var parent = store.Submit(new WorkflowSubmission("owner-parent", "owner-chat", "lead",
            "fixture:main", "1", "Finish the assigned work.", null, J(new { }), J(new { }))
        { ProjectId = "owned-project" });
        var child = store.Submit(new WorkflowSubmission("owner-child", "child-chat", "worker",
            "fixture:child", "1", "Complete the bounded assignment.", null, J(new { }), J(new { }),
            Caller: new(EventActorKind.Service, "cerebral.coordination"))
        { ProjectId = "owned-project", ParentRunId = parent.Id });
        parent = store.TryClaim(parent.Id)!;
        parent = store.ApplyStep(parent.Id, parent.Revision,
            new(J(new { phase = "children" }), new WaitForWorkflowRuns([child.Id])));
        check(parent.Status == WorkflowStatus.Waiting && parent.WaitingForRunIds.SequenceEqual([child.Id]),
            "owner-message fixture has one exact waiting child and no second conversation run");
        var first = new WorkflowOwnerMessageRequest("owner-message-1", parent.Id, parent.Revision,
            "What is happening while the child works?");
        var receipt = store.SubmitOwnerMessage(first);
        var sequence = journal.GetRevision("owner-chat");
        check(store.SubmitOwnerMessage(first) == receipt && journal.GetRevision("owner-chat") == sequence,
            "owner-message retry returns the original event receipt without a duplicate message or queue transition");
        check(Rejected(() => store.SubmitOwnerMessage(first with { Text = "A different message" })) &&
            Rejected(() => store.SubmitOwnerMessage(first with { ExpectedRunRevision = first.ExpectedRunRevision + 1 })) &&
            Rejected(() => store.SubmitOwnerMessage(new("owner-message-stale", parent.Id, parent.Revision,
                "A stale new request"))), "changed text, changed original revision and stale new admission refuse without replacing the saved wait");
        parent = store.TryClaim(parent.Id)!;
        check(parent.Signal.Kind == WorkflowSignalKind.OwnerMessage &&
            parent.WaitingForRunIds.SequenceEqual([child.Id]),
            "the owner message claims the same Main run with its original child barrier");
        parent = store.ApplyStep(parent.Id, parent.Revision,
            new(J(new { phase = "children" }), new ReplyWhileWaiting(first.RequestId,
                "The child is still working; no outcome is confirmed yet.")));
        var ownerEvents = journal.ReadPage("owner-chat").Events;
        check(parent.Status == WorkflowStatus.Waiting && parent.WaitingForRunIds.SequenceEqual([child.Id]) &&
            parent.OwnerMessages.Single().Outcome == "replied" &&
            ownerEvents.Count(item => item.Type == CerebralEventTypes.Message && item.Actor.Kind == EventActorKind.User) == 2 &&
            ownerEvents.Any(item => item.Type == CerebralEventTypes.Message && item.Actor.Kind == EventActorKind.Agent &&
                item.Projection.Human == HumanVisibility.Transcript),
            "confirmed reply is visible and nonterminal while the same child remains pending");
        var second = new WorkflowOwnerMessageRequest("owner-message-2", parent.Id, parent.Revision,
            "Can you answer this follow-up?");
        _ = store.SubmitOwnerMessage(second);
        parent = store.TryClaim(parent.Id)!;
        parent = store.ApplyStep(parent.Id, parent.Revision,
            new(J(new { phase = "children" }), new ReplyWhileWaiting(second.RequestId, null,
                "The reply generation failed with a confirmed outcome.")));
        check(parent.Status == WorkflowStatus.Waiting && parent.WaitingForRunIds.SequenceEqual([child.Id]) &&
            parent.OwnerMessages.Last().Outcome == "failed" &&
            journal.ReadPage("owner-chat").Events.Any(item => item.Type == "workflow.owner.reply.failed"),
            "confirmed failed reply reports an error and keeps the original Main child wait");
        var third = new WorkflowOwnerMessageRequest("owner-message-3", parent.Id, parent.Revision,
            "What if the reply operation is uncertain?");
        _ = store.SubmitOwnerMessage(third);
        parent = store.TryClaim(parent.Id)!;
        var generate = new WorkflowCommandDescriptor("fixture:generate", 1, "Synthetic generation intent",
            J(new { type = "object" }), J(new { type = "object" }), []);
        parent = store.ApplyStep(parent.Id, parent.Revision,
            new(J(new { phase = "owner-model" }), new InvokeWorkflowCommand(generate.Id, 1, J(new { }))), generate);
        parent = store.DispatchEffect(parent.Id, parent.Revision, executionMilliseconds: 120_000);
        check(parent.Effect!.ReservedExecutionMilliseconds == 60_000 &&
            parent.Submission.ActiveTimeLimitSeconds * 1000L - parent.ActiveMilliseconds >= 60_000,
            "owner generation reserves at most one minute and leaves the original continuation window");
        var effectId = parent.Effect!.Id;
        parent = store.CompleteEffect(parent.Id, effectId,
            new(WorkflowEffectState.Unknown, Error: "Original generation outcome is unknown."));
        var unknownRevision = parent.Revision;
        child = store.TryClaim(child.Id)!;
        _ = store.ApplyStep(child.Id, child.Revision,
            new(J(new { finished = true }), new CompleteWorkflow(J(new { summary = "Done" }))));
        check(store.ResumeCompletedDependencies().All(run => run.Id != parent.Id) &&
            store.Get(parent.Id) is { Status: WorkflowStatus.Waiting,
                Effect.State: WorkflowEffectState.Unknown } held && held.Revision == unknownRevision &&
            held.WaitingForRunIds.SequenceEqual([child.Id]) && held.OwnerMessages.Last().Outcome is null,
            "terminal child cannot overwrite an unresolved owner generation or its exact child wait");
        parent = store.CompleteReconciledEffect(parent.Id, parent.Revision, effectId,
            new(WorkflowEffectState.Succeeded, J(new { confirmed = true })));
        parent = store.TryClaim(parent.Id)!;
        parent = store.ApplyStep(parent.Id, parent.Revision,
            new(J(new { phase = "children" }), new ReplyWhileWaiting(third.RequestId,
                "I can confirm only the reply, while the child outcome remains pending review.")));
        var resumed = store.ResumeCompletedDependencies();
        check(resumed.Any(run => run.Id == parent.Id && run.Status == WorkflowStatus.Queued &&
                run.Signal.Kind == WorkflowSignalKind.DependencyResults) &&
            store.Get(parent.Id).OwnerMessages.Count == 3,
            "child completion after owner replies resumes the original Main dependency join exactly once");

        var questionParent = store.Submit(new WorkflowSubmission("owner-question-parent", "owner-question-chat",
            "lead", "fixture:main", "1", "Keep the child question available.", null, J(new { }), J(new { }))
        { ProjectId = "owned-project" });
        var questionChild = store.Submit(new WorkflowSubmission("owner-question-child", "question-child-chat",
            "worker", "fixture:child", "1", "Ask one bounded question.", null, J(new { }), J(new { }),
            Caller: new(EventActorKind.Service, "cerebral.coordination"))
        { ProjectId = "owned-project", ParentRunId = questionParent.Id });
        questionParent = store.TryClaim(questionParent.Id)!;
        questionParent = store.ApplyStep(questionParent.Id, questionParent.Revision,
            new(J(new { phase = "children" }), new WaitForWorkflowRuns([questionChild.Id])));
        var questionRequest = new WorkflowOwnerMessageRequest("owner-message-question", questionParent.Id,
            questionParent.Revision, "Is the child waiting for anything?");
        _ = store.SubmitOwnerMessage(questionRequest);
        questionParent = store.TryClaim(questionParent.Id)!;
        questionParent = store.ApplyStep(questionParent.Id, questionParent.Revision,
            new(J(new { phase = "owner-model" }), new InvokeWorkflowCommand(generate.Id, 1, J(new { }))), generate);
        questionParent = store.DispatchEffect(questionParent.Id, questionParent.Revision);
        var questionEffectId = questionParent.Effect!.Id;
        questionParent = store.CompleteEffect(questionParent.Id, questionEffectId,
            new(WorkflowEffectState.Unknown, Error: "The question reply outcome is unknown."));
        var questionRevision = questionParent.Revision;
        questionChild = store.TryClaim(questionChild.Id)!;
        _ = store.ApplyStep(questionChild.Id, questionChild.Revision,
            new(J(new { asking = true }), new AskWorkflowQuestions([new("choice", "Choose one", true,
                ["one", "two"])])));
        check(store.ResumeCompletedDependencies().All(run => run.Id != questionParent.Id) &&
            store.Get(questionParent.Id) is { Questions: null, LocalChildQuestionRelay: null } blocked &&
            blocked.Revision == questionRevision && blocked.WaitingForRunIds.SequenceEqual([questionChild.Id]) &&
            blocked.OwnerMessages.Single().Outcome is null,
            "child question cannot replace the saved Main wait during an unresolved owner reply");
        questionParent = store.CompleteReconciledEffect(questionParent.Id, questionParent.Revision,
            questionEffectId, new(WorkflowEffectState.Succeeded, J(new { confirmed = true })));
        questionParent = store.TryClaim(questionParent.Id)!;
        _ = store.ApplyStep(questionParent.Id, questionParent.Revision,
            new(J(new { phase = "children" }), new ReplyWhileWaiting(questionRequest.RequestId,
                "The child has a question; inspect the current question before answering.")));
        var questionResumed = store.ResumeCompletedDependencies();
        check(questionResumed.Any(run => run.Id == questionParent.Id && run.Questions is not null &&
                run.LocalChildQuestionRelay?.ChildRunId == questionChild.Id) &&
            store.Get(questionParent.Id).WaitingForRunIds.SequenceEqual([questionChild.Id]),
            "settled owner reply permits the original child question to reach Main exactly once");

        var budgetParent = store.Submit(new WorkflowSubmission("owner-budget-parent", "owner-budget-chat",
            "lead", "fixture:main", "1", "Preserve the original continuation.", null,
            J(new { }), J(new { }), StepLimit: 3)
        { ProjectId = "owned-project" });
        var budgetChild = store.Submit(new WorkflowSubmission("owner-budget-child", "budget-child-chat",
            "worker", "fixture:child", "1", "Continue the original work.", null, J(new { }), J(new { }),
            Caller: new(EventActorKind.Service, "cerebral.coordination"))
        { ProjectId = "owned-project", ParentRunId = budgetParent.Id });
        budgetParent = store.TryClaim(budgetParent.Id)!;
        budgetParent = store.ApplyStep(budgetParent.Id, budgetParent.Revision,
            new(J(new { phase = "children" }), new WaitForWorkflowRuns([budgetChild.Id])));
        var budgetRevision = journal.GetRevision("owner-budget-chat");
        check(Rejected(() => store.SubmitOwnerMessage(new("owner-budget-refused", budgetParent.Id,
                budgetParent.Revision, "Do not spend the continuation budget."))) &&
            store.Get(budgetParent.Id) is { Status: WorkflowStatus.Waiting } preserved &&
            preserved.Revision == budgetParent.Revision &&
            preserved.WaitingForRunIds.SequenceEqual([budgetChild.Id]) &&
            journal.GetRevision("owner-budget-chat") == budgetRevision,
            "owner reply refuses before message append when it would consume the original work's last steps");
    }
}
