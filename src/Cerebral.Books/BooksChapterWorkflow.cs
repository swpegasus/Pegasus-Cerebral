using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cerebral.Contracts;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Books;

/// <summary>Pure chapter policy. Books owns sequence and SQL; the model supplies prose and review findings.</summary>
public sealed class BooksChapterWorkflow : IWorkflowDefinition
{
    public const string Id = "pegasus.books:chapter.write";
    public const string Version = "1.3.6";
    internal const string Prepare = "pegasus.books:chapter.prepare";
    internal const string Commit = "pegasus.books:chapter.commit";
    internal const string ReviewPrepare = "pegasus.books:review.prepare";
    internal const string ReviewCommit = "pegasus.books:review.commit";
    internal const string RepairPrepare = "pegasus.books:repair.prepare";
    internal const string RepairCommit = "pegasus.books:repair.commit";
    private const string Generate = "cerebral.host:generate";
    internal static readonly JsonSerializerOptions Json = new(CerebralJson.Options)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, WriteIndented = false };
    public WorkflowDefinitionDescriptor Descriptor { get; } = new(Id, Version,
        "Continue a planned chapter through bounded SQL passages, then review every passage and repair concrete findings within bounded passes. Prose stays in Books; canonical changes require separate author approval.",
        Parse("""{"type":"object","properties":{"bookId":{"type":"string","minLength":1,"maxLength":128},"chapterId":{"type":"integer","minimum":1},"recordIds":{"type":"array","maxItems":16,"items":{"type":"string","maxLength":128}},"maximumContextUtf8Bytes":{"type":"integer","minimum":1024,"maximum":24576},"maximumPassages":{"type":"integer","minimum":1,"maximum":40},"responseSharePercent":{"type":"integer","minimum":5,"maximum":50},"maximumRepairPasses":{"type":"integer","minimum":0,"maximum":3},"maximumRepairsPerPass":{"type":"integer","minimum":1,"maximum":16}},"required":["bookId","chapterId"],"additionalProperties":false}"""),
        ["book.read", "book.chapter.write", "book.chapter.audit"]);

    private const int WorkflowPassageMinimumWords = 100;
    private const int WorkflowPassageMaximumWords = 220;
    private const int WorkflowRepairMaximumWords = 260;
    private static readonly JsonElement DraftSchema = Parse("""
        {"type":"object","properties":{"content":{"type":"string","minLength":1,"maxLength":1599},"completeScene":{"type":"boolean"},"completionReason":{"type":"string","maxLength":1000}},"required":["content","completeScene","completionReason"],"additionalProperties":false}
        """);
    private static readonly JsonElement RepairSchema = Parse("""
        {"type":"object","properties":{"content":{"type":"string","maxLength":1599},"cannotRepairReason":{"type":"string","maxLength":1000}},"required":["content","cannotRepairReason"],"additionalProperties":false,
         "oneOf":[
           {"properties":{"content":{"minLength":1},"cannotRepairReason":{"const":""}}},
           {"properties":{"content":{"const":""},"cannotRepairReason":{"minLength":1}}}
         ]}
        """);
    private static readonly JsonElement ReviewSchema = Parse("""
        {"type":"object","properties":{"findings":{"type":"array","maxItems":3,"items":{"type":"object","properties":{"scope":{"type":"string","enum":["passage","chapter"]},"title":{"type":"string","maxLength":200},"findings":{"type":"string","maxLength":2000},"recommendation":{"type":"string","maxLength":2000},"severity":{"type":"string","enum":["note","minor","major","blocking"]},"category":{"type":"string","enum":["canon","continuity","scene-order","scene-outcome","audience","duplication","unfinished-prose","style","pacing","optional-expansion","dialogue-variety","tone"]},"passageIds":{"type":"array","maxItems":12,"items":{"type":"integer","minimum":1}}},"required":["scope","title","findings","recommendation","severity","category","passageIds"],"additionalProperties":false}},"resolutions":{"type":"array","maxItems":8,"items":{"type":"object","properties":{"auditId":{"type":"integer","minimum":1},"disposition":{"type":"string","enum":["repaired"]},"resolution":{"type":"string","maxLength":2000}},"required":["auditId","disposition","resolution"],"additionalProperties":false}},"note":{"type":"string","minLength":1,"maxLength":2000}},"required":["findings","resolutions","note"],"additionalProperties":false}
        """);

    public WorkflowStep Advance(WorkflowRun run)
    {
        var input = Read<BooksChapterWorkflowInput>(run.Submission.Input);
        var state = run.State.TryGetProperty("phase", out _) ? Read<ChapterState>(run.State) : new ChapterState();
        if (run.CancelRequested) return Finish(state, false, "Chapter work was cancelled.");
        if (state.Phase == "start") return PrepareChapter(input, state);
        if (state.Phase == "clarification")
            return run.Signal.Kind == WorkflowSignalKind.Answers ? ReceiveRepairClarification(input, state, run) :
                Finish(state, false, "Books is waiting for the exact saved clarification form.");
        var effect = run.Effect;
        if (run.Signal.Kind != WorkflowSignalKind.EffectResult || effect is null)
            return Finish(state, false, "The Books workflow has no matching saved effect.");
        var expected = state.Phase switch
        {
            "prepare" or "clarification-prepare" => Prepare,
            "draft-context" or "review-context" or "repair-context" => BooksWorkflowContextProvider.Id,
            "draft" or "review" or "repair" => Generate, "commit" => Commit,
            "review-prepare" => ReviewPrepare, "review-commit" => ReviewCommit,
            "repair-prepare" => RepairPrepare, "repair-commit" => RepairCommit, _ => ""
        };
        if (effect.CommandId != expected) return Finish(state, false, "A Books result belongs to another workflow phase.");
        if (effect.State != WorkflowEffectState.Succeeded || effect.Result is null)
        {
            if (effect.State == WorkflowEffectState.Failed && effect.Result is { ValueKind: JsonValueKind.Object } failure &&
                failure.TryGetProperty("failureKind", out var kind) && kind.GetString() == "stale-preparation")
                return Finish(state, false, (effect.Error ?? "The prepared Books input changed.") +
                    " Continue from a fresh chapter snapshot; no regeneration used the obsolete input.");
            if (effect.State == WorkflowEffectState.Failed && state.Phase is "commit" or "review-commit" or "repair-commit")
                return RetryGeneration(input, state with { Phase = state.Phase == "commit" ? "draft" : state.Phase == "repair-commit" ? "repair" : "review" },
                    effect.Error ?? "The prepared result did not meet Books validation.");
            return Finish(state, false, effect.Error ?? "Books work did not return a confirmed result. Saved manuscript remains available.");
        }
        switch (state.Phase)
        {
            case "clarification-prepare":
                var refreshed = Read<BooksChapterPreparation>(effect.Result.Value);
                if (refreshed.Snapshot.SourceBinding is null)
                    return Finish(state, false, "Fresh clarification preparation omitted its exact Bible context.");
                state = state with { ChapterRevision = refreshed.Snapshot.ChapterRevision, Chapter = null, Repair = null, Review = null };
                if (refreshed.ReviewStatus?.State is "reviewed" or "reviewed-with-advisories")
                    return Finish(state, true, refreshed.ReviewStatus.State == "reviewed"
                        ? "The current chapter and Bible context were reviewed while awaiting clarification."
                        : "The current chapter and Bible context were reviewed with nonblocking advisories while awaiting clarification.");
                if (refreshed.Snapshot.Chapter.Scenes.Any(item => item.Status != "complete"))
                    return Finish(state, false, "The chapter plan changed while awaiting clarification. Continue its incomplete scenes from a fresh run.");
                return PrepareRepair(input, state with { ResumeAfterClarification = true });
            case "prepare":
                var preparation = Read<BooksChapterPreparation>(effect.Result.Value);
                var prepared = preparation.Snapshot;
                if (prepared.SourceBinding is null) return Finish(state, false, "Chapter preparation omitted its exact Bible context.");
                state = state with { Chapter = prepared, ChapterRevision = prepared.ChapterRevision, Review = null };
                if (prepared.Chapter.Scenes.All(x => x.Status == "complete"))
                {
                    if (preparation.ReviewStatus?.State is "reviewed" or "reviewed-with-advisories")
                        return Finish(state, true, preparation.ReviewStatus.State == "reviewed"
                            ? "This exact chapter and Bible context already have a complete saved review."
                            : "This exact chapter and Bible context have a complete saved review with nonblocking advisories.");
                    if (preparation.ReviewStatus?.State == "needs-repair")
                        return BeginRepairPass(input, state, prepared.ChapterRevision);
                    return PrepareReview(input, state, preparation.ReviewStatus?.NextPassageIndex ?? 0);
                }
                if (state.PassageCount >= input.MaximumPassages)
                    return Finish(state, false, "The passage limit was reached. Continue this chapter in a new run; it has not been marked complete.");
                return ResolveDraftContext(input, state);
            case "draft-context":
                return ResolveGenerationContext(effect.Result.Value, state.Chapter?.SourceBinding,
                    state, window => GenerateDraft(input, state, window));
            case "draft":
                if (!TryOutput<Draft>(effect.Result.Value, out var draft, out var draftError))
                    return RetryGeneration(input, state, draftError!);
                var scene = state.Chapter!.Chapter.Scenes.First(x => x.Status != "complete");
                return Invoke(state with { Phase = "commit" }, Commit, new BooksPassageCommit(
                    input.BookId, input.ChapterId, scene.Id, state.Chapter.ChapterRevision,
                    state.Chapter.SourceBinding!, draft!.Content, draft.CompleteScene, draft.CompletionReason));
            case "commit":
                var saved = Read<BookWorkflowWriteReceipt>(effect.Result.Value);
                return PrepareChapter(input, state with { PassageCount = state.PassageCount + 1, ChapterRevision = saved.ChapterRevision, Chapter = null, Retries = 0, Correction = "" });
            case "review-prepare":
                state = state with { Review = Read<BookWorkflowReviewPreparation>(effect.Result.Value), Chapter = null };
                return ResolveReviewContext(input, state);
            case "review-context":
                return ResolveGenerationContext(effect.Result.Value, state.Review?.Context,
                    state, window => GenerateReview(input, state, window));
            case "review":
                if (!TryOutput<ReviewDraft>(effect.Result.Value, out var review, out var reviewError))
                    return RetryGeneration(input, state, reviewError!);
                var batch = state.Review!;
                review = RemoveResolvedDuplicateFindings(review!, batch);
                var reviewBindingError = ReviewBindingError(review!, batch);
                if (reviewBindingError is not null) return RetryGeneration(input, state, reviewBindingError);
                var assessment = new BookWorkflowReviewAssessment(input.ChapterId, batch.ChapterRevision,
                    batch.AllPassageIds, batch.BatchStartIndex, batch.NextPassageIndex, batch.MaximumBatchUtf8Bytes,
                    batch.Context, batch.OpenAudits.Select(x => x.Audit.Id).ToArray(),
                    review!.Findings, review.Resolutions, review.Note);
                return Invoke(state with { Phase = "review-commit" }, ReviewCommit,
                    new BooksReviewCommit(input.BookId, assessment));
            case "review-commit":
                var receipt = Read<BookWorkflowReviewCommitReceipt>(effect.Result.Value);
                if (receipt.State == "reviewing") return PrepareReview(input, state with { Retries = 0, Correction = "" }, receipt.NextPassageIndex);
                state = state with { ChapterRevision = receipt.ChapterRevision, Review = null, Chapter = null, Retries = 0, Correction = "" };
                return receipt.State switch
                {
                    "reviewed" => Finish(state, true, "The complete chapter is saved in Books and every passage has been reviewed cleanly."),
                    "reviewed-with-advisories" => Finish(state, true,
                        $"The complete chapter is saved and reviewed with {receipt.AdvisoryAuditIds.Count:N0} nonblocking advisory finding(s)."),
                    _ => BeginRepairPass(input, state, receipt.ChapterRevision)
                };
            case "repair-prepare":
                var repair = Read<BookWorkflowRepairPreparation>(effect.Result.Value);
                state = state with { Repair = repair, Chapter = null, Review = null, ChapterRevision = repair.ChapterRevision };
                if (repair.State == "ready-for-review")
                    return state.RepairCount == 0 && !state.ResumeAfterClarification
                        ? Finish(state, false, "The audit found issues but no eligible passage repair is available. Author review is required.")
                        : PrepareReview(input, state with { Repair = null, ResumeAfterClarification = false }, 0);
                if (repair.State != "repair-required" || repair.Target is null || repair.Audit is null)
                    return Finish(state, false, "Books did not provide an exact repair target.");
                if (state.RepairCount >= input.MaximumRepairsPerPass)
                    return Finish(state, false, "The audit found issues and the repair limit was reached. Saved revisions remain available; the chapter is not finished.");
                return ResolveRepairContext(input, state with { ResumeAfterClarification = false });
            case "repair-context":
                return ResolveGenerationContext(effect.Result.Value, state.Repair?.SourceBinding,
                    state, window => GenerateRepair(input, state, window));
            case "repair":
                if (!TryOutput<RepairDraft>(effect.Result.Value, out var replacement, out var repairError,
                        SuggestedRepairMaximumWords(state.Repair!)))
                    return RetryGeneration(input, state, repairError!);
                if (!string.IsNullOrEmpty(replacement!.CannotRepairReason))
                    return AskRepairClarification(state, replacement.CannotRepairReason);
                return Invoke(state with { Phase = "repair-commit" }, RepairCommit,
                    new BooksRepairCommit(input.BookId, state.Repair!, replacement.Content,
                        SuggestedRepairMaximumWords(state.Repair!) ?? 1000));
            case "repair-commit":
                var repaired = Read<BookWorkflowWriteReceipt>(effect.Result.Value);
                return PrepareRepair(input, state with { ChapterRevision = repaired.ChapterRevision,
                    RepairCount = state.RepairCount + 1, RepairsWritten = state.RepairsWritten + 1,
                    Repair = null, Retries = 0, Correction = "" });
            default: return Finish(state, false, "The saved Books workflow phase is unsupported.");
        }
    }

    private static WorkflowStep AskRepairClarification(ChapterState state, string reason)
    {
        if ((state.Clarifications?.Count ?? 0) >= 3)
            return Finish(state, false, "The three clarification exchanges for this run are exhausted. The saved chapter still needs author guidance: " + reason);
        var target = state.Repair?.Target;
        if (target is null) return Finish(state, false, "The clarification has no exact prepared repair target.");
        WorkflowQuestion[] fields = [new("repair-guidance",
            $"Repair passage {target.Id}: {reason}\nClarify how to proceed within the existing Book Bible. This form does not approve canon changes or dismiss findings.")];
        var pending = new PendingRepairClarification(target.Id, state.Repair!.ChapterRevision, fields);
        // Engine supplies the durable question-set identity/revision and stores answers separately.
        return new(Element(state with { Phase = "clarification", PendingClarification = pending,
            Chapter = null, Repair = null, Review = null }), new AskWorkflowQuestions(fields));
    }

    private static WorkflowStep ReceiveRepairClarification(BooksChapterWorkflowInput input, ChapterState state, WorkflowRun run)
    {
        var pending = state.PendingClarification;
        var questions = run.Questions;
        if (pending is null || questions is null || string.IsNullOrWhiteSpace(questions.Id) || questions.Revision < 2 ||
            !JsonElement.DeepEquals(Element(questions.Fields), Element(pending.Fields)) ||
            !JsonElement.DeepEquals(run.Signal.Data, Element(questions.Answers)) ||
            questions.Answers.Keys.Any(id => !pending.Fields.Any(field => field.Id == id)) ||
            pending.Fields.Any(field => field.Required && (!questions.Answers.TryGetValue(field.Id, out var answer) || string.IsNullOrWhiteSpace(answer))) ||
            pending.Fields.Any(field => field.Choices is { Count: > 0 } && questions.Answers.TryGetValue(field.Id, out var answer) &&
                !field.Choices.Contains(answer, StringComparer.Ordinal)))
            return Finish(state, false, "The answered form does not match Books' exact pending clarification.");
        foreach (var answer in questions.Answers.Values)
            ValidateOutputText(answer, 8192, "clarification answer");
        var entries = (state.Clarifications ?? []).Append(new RepairClarification(questions.Id, questions.Revision,
            pending.PassageId, pending.ChapterRevision, questions.Fields, questions.Answers)).ToArray();
        if (StrictOutputUtf8.GetByteCount(JsonSerializer.Serialize(entries, Json)) > 16 * 1024)
            return Finish(state, false, "The saved clarification context exceeds this run's 16 KiB budget. Answers remain in conversation history; continue with a narrower request.");
        // An answer guides prose inside existing canon. It never approves a canon patch or audit disposition.
        // Discard the old projection and re-read both chapter revision and complete SQL source bindings.
        return Invoke(state with { Phase = "clarification-prepare", PendingClarification = null, Clarifications = entries,
            Chapter = null, Repair = null, Review = null, Correction = "" }, Prepare, input);
    }

    private static WorkflowStep PrepareChapter(BooksChapterWorkflowInput input, ChapterState state) =>
        Invoke(state with { Phase = "prepare", Review = null }, Prepare, input);
    private static WorkflowStep PrepareReview(BooksChapterWorkflowInput input, ChapterState state, int cursor) =>
        Invoke(state with { Phase = "review-prepare", Review = null }, ReviewPrepare,
            new BooksReviewPrepare(input, state.Chapter?.ChapterRevision ?? state.ChapterRevision, cursor));
    private static WorkflowStep BeginRepairPass(BooksChapterWorkflowInput input, ChapterState state, long revision)
    {
        if (state.RepairPass >= input.MaximumRepairPasses)
            return Finish(state, false, "The audit found issues after the configured repair passes. The chapter remains saved but needs further revision.");
        return PrepareRepair(input, state with { RepairPass = state.RepairPass + 1, RepairCount = 0,
            RepairAfterRevision = revision, ChapterRevision = revision, Chapter = null, Review = null,
            Repair = null, Retries = 0, Correction = "" });
    }
    private static WorkflowStep PrepareRepair(BooksChapterWorkflowInput input, ChapterState state) =>
        Invoke(state with { Phase = "repair-prepare" }, RepairPrepare,
            new BooksRepairPrepare(input, state.ChapterRevision, state.RepairAfterRevision));
    private static WorkflowStep ResolveDraftContext(BooksChapterWorkflowInput input, ChapterState state) =>
        ResolveContext(state with { Phase = "draft-context" },
            state.Chapter?.SourceBinding ?? throw new InvalidOperationException("Draft generation requires an exact prepared context binding."));
    private static WorkflowStep ResolveReviewContext(BooksChapterWorkflowInput input, ChapterState state) =>
        ResolveContext(state with { Phase = "review-context" },
            state.Review?.Context ?? throw new InvalidOperationException("Review generation requires an exact prepared context binding."));
    private static WorkflowStep ResolveRepairContext(BooksChapterWorkflowInput input, ChapterState state) =>
        ResolveContext(state with { Phase = "repair-context" },
            state.Repair?.SourceBinding ?? throw new InvalidOperationException("Repair generation requires an exact prepared context binding."));
    private static WorkflowStep ResolveContext(ChapterState state, BookWorkflowContextBinding binding) =>
        Invoke(state, BooksWorkflowContextProvider.Id, BooksWorkflowContextProvider.Request(binding));
    private static WorkflowStep ResolveGenerationContext(JsonElement result,
        BookWorkflowContextBinding? binding, ChapterState state, Func<ContextWindow, WorkflowStep> next)
    {
        if (binding is null)
            return Finish(state, false, "Books lost the exact SQL context binding before inference.");
        try
        {
            var resolved = Read<ContextProviderResult>(result);
            if (resolved.ProviderId != BooksWorkflowContextProvider.Id ||
                resolved.ProviderVersion != BooksWorkflowContextProvider.Version)
                throw new BookWorkflowConflictException("Books received context from an unexpected provider version.");
            BooksWorkflowContextProvider.ValidateWindow(binding, resolved.Window);
            return next(resolved.Window);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException)
        {
            return Finish(state, false, error.Message + " No inference used the stale or incomplete context.");
        }
    }
    private static WorkflowStep GenerateRepair(BooksChapterWorkflowInput input, ChapterState state,
        ContextWindow context)
    {
        var repair = state.Repair ?? throw new InvalidOperationException("Repair generation requires an exact prepared target.");
        var target = repair.Target ?? throw new InvalidOperationException("Repair generation requires an exact prepared target.");
        var shorteningRepair = RequiresShorterRepair(repair);
        var suggestedMaximumWords = SuggestedRepairMaximumWords(repair);
        var auditChecklist = string.Join(" ", repair.RelatedAudits.Select(audit =>
            $"Audit {audit.Id} ({audit.Title}): {audit.Recommendation}"));
        var lengthDirection = shorteningRepair && suggestedMaximumWords is { } maximum
            ? $" A length audit applies: replace the current {target.WordCount}-word target with no more than {maximum} words."
            : "";
        var maximumWords = suggestedMaximumWords ?? WorkflowPassageMaximumWords;
        var preferredMaximumWords = Math.Max(WorkflowPassageMinimumWords,
            maximumWords - Math.Clamp(maximumWords / 6, 20, 40));
        return GenerateModel(input, state with { Phase = "repair" }, RepairResponseSchema(suggestedMaximumWords), context, 1024,
            $"Replace only target with one complete corrected passage of 100-{maximumWords} words. " +
            $"Aim for 100-{preferredMaximumWords} words and treat {maximumWords} as a hard ceiling, including on retries. " +
            "Rewrite the target from scratch and keep every established event in one bounded complete passage. Do not copy target.content and continue it. " +
            "The replacement must be materially different from target.content; returning target.content unchanged is a failed repair. " +
            "Address every related audit that applies to this target. Required repair checklist: " + auditChecklist + "." + lengthDirection + " " +
            "Preserve the established events, chapter order, character facts, audience and outcomes; use adjacent passages as continuity references. " +
            "Do not repeat adjacent prose, change canonical facts, delete an unresolved conflict, advance another scene, or declare an audit resolved. " +
            "Return exactly this JSON object: {\"content\":\"the complete corrected passage\",\"cannotRepairReason\":\"\"}. " +
            "Return the entire corrected target in content and an empty cannotRepairReason. " +
            "If this cannot be repaired without an author choice or changed canon, return empty content and explain the specific missing decision in cannotRepairReason. " +
            "Clarifications are user guidance within the existing approved canon, not approval to change canonical facts or dismiss audits. " +
            "Only Books will save the replacement and a separate fresh whole-chapter review will decide whether the issue is resolved.\n" + state.Correction,
            RepairModelData(repair, state.Clarifications, suggestedMaximumWords, state.Correction));
    }
    private static object RepairModelData(BookWorkflowRepairPreparation repair, IReadOnlyList<RepairClarification>? clarifications,
        int? suggestedMaximumWords, string retryCorrection)
    {
        var target = repair.Target ?? throw new InvalidOperationException("Repair preparation omitted its target.");
        var scenes = repair.SourceBinding.Sources.FirstOrDefault(x => x.Id == "scenes");
        JsonElement? targetScene = scenes is null ? null : Parse(scenes.Content).EnumerateArray()
            .Where(x => x.GetProperty("id").GetInt64() == target.SceneId).Cast<JsonElement?>().FirstOrDefault();
        return new { before = repair.Before, after = repair.After, audits = repair.RelatedAudits, clarifications = clarifications ?? [],
            repairContract = new
            {
                passageId = target.Id,
                originalWordCount = target.WordCount,
                mustDifferFromOriginal = true,
                suggestedMaximumWords,
                minimumWords = WorkflowPassageMinimumWords,
                maximumWords = suggestedMaximumWords ?? WorkflowPassageMaximumWords,
                preferredMaximumWords = Math.Max(WorkflowPassageMinimumWords,
                    (suggestedMaximumWords ?? WorkflowPassageMaximumWords) -
                    Math.Clamp((suggestedMaximumWords ?? WorkflowPassageMaximumWords) / 6, 20, 40)),
                maximumContentCharacters = RepairContentCharacterLimit(suggestedMaximumWords),
                auditChecklist = repair.RelatedAudits.Select(audit => new { audit.Id, audit.Title, audit.Findings, audit.Recommendation }).ToArray(),
                previousRejection = string.IsNullOrWhiteSpace(retryCorrection) ? null : retryCorrection
            },
            instruction = $"Replace only target passage {target.Id} in scene {target.SceneId}. Preserve this scene's events. Before and after are immutable references; never return either as the replacement. Address only the critiques that apply to this target, and stop before the next scene.",
            targetScene, target };
    }

    private static int? SuggestedRepairMaximumWords(BookWorkflowRepairPreparation repair)
    {
        var target = repair.Target;
        if (target is null) return null;
        if (RequiresShorterRepair(repair))
            return Math.Clamp((int)Math.Floor(target.WordCount * 0.60),
                WorkflowPassageMinimumWords, WorkflowPassageMaximumWords);
        var growth = repair.RelatedAudits.Any(IsExpansionAudit) ? 80 : 40;
        return Math.Clamp(target.WordCount + growth, WorkflowPassageMinimumWords, WorkflowRepairMaximumWords);
    }

    private static bool RequiresShorterRepair(BookWorkflowRepairPreparation repair) =>
        repair.Target is { WordCount: > 150 } && repair.RelatedAudits.Any(IsShorteningAudit);

    private static JsonElement RepairResponseSchema(int? maximumWords)
    {
        if (RepairContentCharacterLimit(maximumWords) is not { } maximumCharacters) return RepairSchema;
        var schema = JsonNode.Parse(RepairSchema.GetRawText()) ??
            throw new InvalidOperationException("The Books repair response schema is unavailable.");
        schema["properties"]!["content"]!["maxLength"] = maximumCharacters;
        return Parse(schema.ToJsonString());
    }

    private static int? RepairContentCharacterLimit(int? maximumWords) => maximumWords is { } maximum
        // A character ceiling gives constrained decoders a real stopping boundary while the
        // service still enforces the authoritative word ceiling. Keep it below the pinned
        // llama.cpp finite-repetition limit and leave room for at least 100 complete words.
        ? Math.Clamp(checked(maximum * 6), 700, 1599)
        : null;

    private static bool IsShorteningAudit(BookChapterAudit audit)
    {
        var evidence = string.Join(' ', audit.Title, audit.Findings, audit.Recommendation);
        return evidence.Contains("too long", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("overlong", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("above target", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("exceeds", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("trim", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("shorten", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExpansionAudit(BookChapterAudit audit)
    {
        var evidence = string.Join(' ', audit.Title, audit.Findings, audit.Recommendation);
        return evidence.Contains("below", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("too short", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("rushed", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("lack of detail", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("expand", StringComparison.OrdinalIgnoreCase) ||
               evidence.Contains("add more detail", StringComparison.OrdinalIgnoreCase);
    }
    private static WorkflowStep GenerateDraft(BooksChapterWorkflowInput input, ChapterState state,
        ContextWindow context) =>
        GenerateModel(input, state with { Phase = "draft" }, DraftSchema, context, 1024,
            "Your task in this step is ONLY currentScene.purpose. Write a compact 120-180 word installment, then stop after a complete sentence. " +
            "Start AFTER the last saved sentence. Saved prose is immutable reference: never quote, retell or paraphrase its events or closing paragraph. " +
            "Advance through new action and dialogue. No generic closing recap, repeated metaphor, or artificial suspense ending. " +
            "Other scenes are future plans: do not perform their events now. Follow the audience, assigned beats and selected character facts. " +
            "Targets are advisory; completeScene must be true as soon as this scene's stated purpose is fulfilled in the saved-plus-new prose. " +
            "For example, a discovery scene is complete when the object has been discovered, even if the later journey is unfinished. " +
            "When completeScene is true, explain the actual outcome; otherwise completionReason must be empty. " +
            "The content value contains prose only: no JSON fragments, fences, stray braces or workflow commentary. " +
            "Return exactly this JSON object: {\"content\":\"the new passage\",\"completeScene\":true,\"completionReason\":\"the scene outcome\"}. " +
            "The final non-whitespace character of content must be sentence-ending punctuation. Close the content string after this short installment, then supply completeScene and completionReason and close the object. " +
            "Do not write the entire chapter in this response. No tool calls or commentary.\n" + state.Correction,
            new { currentScene = state.Chapter!.Chapter.Scenes.First(x => x.Status != "complete"),
                priorPassageCount = state.Chapter.Chapter.PassageIds.Count });
    private static WorkflowStep GenerateReview(BooksChapterWorkflowInput input, ChapterState state,
        ContextWindow context) =>
        GenerateModel(input, state with { Phase = "review" }, ReviewResponseSchema(state.Review!), context, 2048,
            "Audit every complete passage in this batch against the chapter plan, selected Bible facts, continuity, audience and previous ending. " +
            "Check transitions, unfinished sentences, repetitions, dialogue and scene outcomes. The boundary passage is context, not newly reviewed work. " +
            "Before reporting a contradiction, check whether the supplied text already explains the transition. Distinguish spoken dialogue from internal thoughts. Cite the specific remaining defect, not a hypothetical concern. " +
            "Return at most the three highest-impact defects. A finding must be text-supported and materially break canon, scene order, continuity, audience limits, comprehension, or the stated scene outcome. " +
            "Do not block completion for style preferences, desired expansion, dialogue-tag variety, harmless pronoun ambiguity, unconventional comedy, or real-world protocol not established by the Book Bible. " +
            "Do not ask for slower pacing or more description when the planned scene movement is already understandable and complete. If the chapter is coherent and every scene purpose is fulfilled, findings must be empty. " +
            "Record concrete issues with exact passage IDs. Resolutions may use only allowedResolutionIds; when that list is empty, resolutions must be []. " +
            "Never invent an audit ID for a new finding: Books assigns its ID after this review. Resolve an eligible earlier audit only when the current text justifies it. " +
            "Existing open audits are supplied: do not duplicate an unchanged issue under a new title. Leave it unresolved when still present. " +
            "For applied repairs, read the current cited text and resolve the audit if that specific defect is now corrected; do not retain it merely because it existed before. " +
            "Return exactly this JSON object shape: {\"findings\":[],\"resolutions\":[],\"note\":\"a concise review summary\"}. " +
            "Each new finding has scope (passage or chapter), title, findings, recommendation, severity (note, minor, major or blocking), category, and passageIds (an array of the supplied integer IDs). " +
            "Category must be canon, continuity, scene-order, scene-outcome, audience, duplication, unfinished-prose, style, pacing, optional-expansion, dialogue-variety, or tone. Books applies host policy to category and severity; never describe actionability yourself. " +
            "Use note or minor for nonblocking advice. Use major only for a concrete text-supported defect that must be repaired before this exact chapter can be accepted; use blocking only when repair needs an author or canon decision. Never promote a style preference or hypothetical concern to major. " +
            "Each resolution has auditId (one allowedResolutionId), disposition (repaired), and resolution (why the specific defect is corrected). " +
            "Clarifications guide interpretation within existing approved canon; they do not approve canon changes or dismissal of any audit. " +
            "No tools or canon changes. Empty findings is valid only when no new issue was found.\n" + state.Correction,
            new { state.Review!.Passages, state.Review.BoundaryPassage, state.Review.OpenAudits,
                state.Review.Similarity, state.Review.Readability, allowedResolutionIds = ResolvableAuditIds(state.Review),
                clarifications = state.Clarifications ?? [] });
    private static long[] VisibleReviewPassageIds(BookWorkflowReviewPreparation batch) =>
        batch.Passages.Select(x => x.Id).Concat(batch.BoundaryPassage is { } boundary ? [boundary.Id] : []).Distinct().ToArray();
    private static long[] ResolvableAuditIds(BookWorkflowReviewPreparation batch)
    {
        var visible = VisibleReviewPassageIds(batch).ToHashSet();
        return batch.OpenAudits.Where(x => x.HasAppliedRepair && x.Audit.PassageIds.Count > 0 &&
            x.Audit.PassageIds.All(visible.Contains)).Select(x => x.Audit.Id).ToArray();
    }
    private static JsonElement ReviewResponseSchema(BookWorkflowReviewPreparation batch)
    {
        // The plugin knows these identities. Constraining the model's choices avoids invented
        // bookkeeping while the SQL transaction still independently revalidates every claim.
        var schema = JsonNode.Parse(ReviewSchema.GetRawText())!;
        var properties = schema["properties"]!;
        properties["findings"]!["items"]!["properties"]!["passageIds"]!["items"]!["enum"] =
            JsonSerializer.SerializeToNode(VisibleReviewPassageIds(batch));
        var resolutions = properties["resolutions"]!;
        var eligible = ResolvableAuditIds(batch);
        resolutions["maxItems"] = Math.Min(8, eligible.Length);
        if (eligible.Length > 0)
            resolutions["items"]!["properties"]!["auditId"]!["enum"] = JsonSerializer.SerializeToNode(eligible);
        return Parse(schema.ToJsonString());
    }
    private static string? ReviewBindingError(ReviewDraft review, BookWorkflowReviewPreparation batch)
    {
        var visible = VisibleReviewPassageIds(batch).ToHashSet();
        if (review.Findings.Any(x => x.PassageIds.Any(id => !visible.Contains(id))))
            return "A finding may cite only passage IDs from the current review batch.";
        var eligible = ResolvableAuditIds(batch).ToHashSet();
        if (review.Resolutions.Any(x => !eligible.Contains(x.AuditId)))
            return "A resolution must use allowedResolutionIds with applied repair evidence. If no IDs are allowed, return resolutions: []. Books assigns IDs to new findings.";
        return null;
    }

    private static ReviewDraft RemoveResolvedDuplicateFindings(ReviewDraft review, BookWorkflowReviewPreparation batch)
    {
        var resolved = review.Resolutions.Select(x => x.AuditId).ToHashSet();
        if (resolved.Count == 0 || review.Findings.Count == 0) return review;
        var resolvedAudits = batch.OpenAudits.Where(entry => resolved.Contains(entry.Audit.Id)).Select(entry => entry.Audit).ToArray();
        var filtered = review.Findings.Where(finding => !resolvedAudits.Any(audit =>
            finding.PassageIds.Order().SequenceEqual(audit.PassageIds.Order()) &&
            (string.Equals(finding.Title, audit.Title, StringComparison.Ordinal) ||
             string.Equals(finding.Findings, audit.Findings, StringComparison.Ordinal)))).ToArray();
        return filtered.Length == review.Findings.Count ? review : review with { Findings = filtered };
    }
    private static WorkflowStep GenerateModel(BooksChapterWorkflowInput input, ChapterState state,
        JsonElement schema, ContextWindow context, int responseLimit, string instruction, object? data) =>
        Invoke(state, Generate, new
        {
            messages = new ModelInputMessage[]
            {
                new("system", [new TextContentPart(instruction)]),
                new("user", [new TextContentPart("Exact Books work package:\n" + JsonSerializer.Serialize(data, Json))])
            },
            responseSharePercent = input.ResponseSharePercent,
            responseLimit,
            responseSchema = schema,
            toolNames = Array.Empty<string>(),
            context
        });
    private static WorkflowStep RetryGeneration(BooksChapterWorkflowInput input, ChapterState state, string error)
    {
        if (state.Retries >= 2) return Finish(state, false, error + " The two bounded generation retries are exhausted.");
        state = state with { Retries = state.Retries + 1,
            Correction = "Previous response was not saved: " + error + (state.Phase == "repair"
                ? RepairRetryCorrection(state.Repair, error)
                : state.Phase == "review"
                    ? " Return one internally consistent review. An eligible repaired audit belongs in resolutions only; do not repeat the same title, finding, or passage set in findings."
                    : DraftRetryCorrection(error)) };
        return state.Phase switch
        {
            "draft" => ResolveDraftContext(input, state),
            "repair" => ResolveRepairContext(input, state),
            _ => ResolveReviewContext(input, state)
        };
    }

    private static string RepairRetryCorrection(BookWorkflowRepairPreparation? repair, string error)
    {
        var checklist = repair is null ? "" : string.Join("; ", repair.RelatedAudits.Select(audit =>
            $"{audit.Title}: {audit.Recommendation}"));
        var unchanged = error.Contains("unchanged", StringComparison.OrdinalIgnoreCase)
            ? " The returned content was the byte-for-byte old target. Rewrite its wording and structure now; do not echo target.content."
            : "";
        var shortening = repair is not null && RequiresShorterRepair(repair) &&
                         SuggestedRepairMaximumWords(repair) is { } maximum
            ? $" The new target must be materially shorter and no more than {maximum} words."
            : "";
        var duplicated = error.Contains("duplicates passage", StringComparison.OrdinalIgnoreCase) ||
                         error.Contains("transient similarity", StringComparison.OrdinalIgnoreCase)
            ? " The returned prose copied or paraphrased another saved passage. Remove every reported shared phrase and write only the assigned scene's distinct events; do not reuse the neighboring passage's opening, beats, dialogue, or conclusion."
            : "";
        return unchanged + shortening + duplicated + " Correct only the assigned target passage. Copying or rewriting the neighboring reference is not a repair of this target." +
               (string.IsNullOrWhiteSpace(checklist) ? "" : " Complete this checklist: " + checklist + ".");
    }

    private static string DraftRetryCorrection(string error)
    {
        if (error.Contains("duplicates passage", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("transient similarity", StringComparison.OrdinalIgnoreCase))
            return " The proposed installment copied or paraphrased saved prose. Treat every reported shared sample as forbidden wording. Begin immediately after the last saved action, add only new scene movement, and do not restate the route, opening, dialogue, emotional conclusion, or events already present. Return a distinct 120-180 word continuation ending after a complete sentence.";
        return " Produce a smaller complete 120-180 word installment that advances only the current scene and ends after a complete sentence.";
    }
    private static readonly System.Text.UTF8Encoding StrictOutputUtf8 = new(false, true);
    private static readonly JsonSerializerOptions ModelOutputJson = new(Json)
    {
        PropertyNameCaseInsensitive = false, MaxDepth = 16,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };
    private static bool TryOutput<T>(JsonElement result, out T? value, out string? error,
        int? repairMaximumWords = null)
    {
        value = default; error = null;
        try
        {
            if (result.TryGetProperty("outputOmitted", out var omitted) && omitted.GetBoolean())
                throw new ArgumentException("The host omitted oversized output.");
            var generation = Read<ModelGenerationResult>(result.GetProperty("generation"));
            if (generation.Finish != ModelGenerationFinish.Stop || generation.Error is not null)
                throw new ArgumentException("Generation ended with " + generation.Finish + "; partial prose was not committed.");
            if (generation.Text is null || StrictOutputUtf8.GetByteCount(generation.Text) > 64 * 1024)
                throw new ArgumentException("The generated Books response must fit within 64 KiB.");
            using var document = JsonDocument.Parse(generation.Text, new JsonDocumentOptions { MaxDepth = 16 });
            RequireUniqueOutputFields(document.RootElement);
            // A provider schema constrains generation but is not an authorization or validation
            // boundary. Reject malformed and overbroad model data before creating a write effect.
            value = document.RootElement.Deserialize<T>(ModelOutputJson)
                ?? throw new ArgumentException("Missing generated Books response.");
            switch (value)
            {
                case Draft draft: ValidateDraft(draft); break;
                case ReviewDraft review: ValidateReview(review); break;
                case RepairDraft repair: ValidateRepair(repair, repairMaximumWords ?? WorkflowRepairMaximumWords); break;
                default: throw new ArgumentException("Unsupported generated Books response.");
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            value = default;
            error = ex.Message.Length <= 1024 ? ex.Message : ex.Message[..1024];
            return false;
        }
    }
    private static void RequireUniqueOutputFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw new ArgumentException("Generated Books JSON contains a duplicate field.");
                RequireUniqueOutputFields(field.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RequireUniqueOutputFields(item);
    }
    private static void ValidateDraft(Draft draft)
    {
        ValidateProse(draft.Content, WorkflowPassageMaximumWords);
        ValidateOutputText(draft.CompletionReason, 1000, "completion reason", allowEmpty: !draft.CompleteScene);
        if (!draft.CompleteScene && !string.IsNullOrWhiteSpace(draft.CompletionReason))
            throw new ArgumentException("Use an empty completionReason unless completeScene is true.");
    }
    private static void ValidateRepair(RepairDraft repair, int maximumWords)
    {
        ValidateOutputText(repair.CannotRepairReason, 1000, "repair decision", allowEmpty: true);
        if (!string.IsNullOrEmpty(repair.CannotRepairReason))
        {
            if (string.IsNullOrWhiteSpace(repair.CannotRepairReason))
                throw new ArgumentException("An author decision must have a specific reason; no replacement will be saved.");
            if (!string.IsNullOrEmpty(repair.Content))
                throw new ArgumentException("Choose exactly one repair outcome: complete replacement prose or a specific author decision, never both.");
            return;
        }
        ValidateProse(repair.Content, maximumWords);
    }
    private static void ValidateProse(string content, int maximumWords)
    {
        ValidateOutputText(content, 16_000, "passage");
        if (StrictOutputUtf8.GetByteCount(content) > 12_000)
            throw new ArgumentException("The generated passage exceeds 12000 UTF8 bytes; shorten it without truncating a sentence.");
        var wordCount = BookLibrary.CountWords(content);
        if (wordCount is < WorkflowPassageMinimumWords || wordCount > maximumWords)
            throw new ArgumentException($"The generated passage must contain {WorkflowPassageMinimumWords}–{maximumWords} measured words.");
        if (ContainsLiteralJsonEscape(content))
            throw new ArgumentException("The generated passage contains literal JSON escape text. Return actual punctuation, Unicode characters and line breaks instead.");
        if (!HasTerminalSentence(content))
            throw new ArgumentException("The generated passage ends mid-sentence; shorten it and finish the final sentence before returning JSON.");
    }
    private static bool ContainsLiteralJsonEscape(string content)
    {
        for (var index = 0; index + 1 < content.Length; index++)
        {
            if (content[index] != '\\') continue;
            var next = content[index + 1];
            if (next is 'n' or 'r' or 't') return true;
            if (next != 'u' || index + 5 >= content.Length) continue;
            if (content.AsSpan(index + 2, 4).ToArray().All(char.IsAsciiHexDigit)) return true;
        }
        return false;
    }
    private static bool HasTerminalSentence(string content)
    {
        var end = content.AsSpan().TrimEnd();
        while (end.Length > 0 && end[^1] is '\"' or '\'' or '\u2019' or '\u201D' or ')' or ']' or '}') end = end[..^1].TrimEnd();
        return end.Length > 0 && end[^1] is '.' or '!' or '?' or '\u2026';
    }
    private static void ValidateReview(ReviewDraft review)
    {
        ValidateOutputText(review.Note, 2000, "review note");
        if (review.Findings is null || review.Findings.Count > 3 || review.Resolutions is null || review.Resolutions.Count > 8)
            throw new ArgumentException("A review needs a findings array with at most three entries and a resolutions array with at most eight entries.");
        foreach (var finding in review.Findings)
        {
            if (finding is null || finding.Scope is not ("passage" or "chapter") ||
                finding.Severity is not ("note" or "minor" or "major" or "blocking"))
                throw new ArgumentException("A review finding needs a valid scope and severity.");
            ValidateOutputText(finding.Title, 200, "finding title");
            ValidateOutputText(finding.Findings, 2000, "finding details");
            ValidateOutputText(finding.Recommendation, 2000, "finding recommendation");
            if (finding.PassageIds is null || finding.PassageIds.Count is < 1 or > 12 ||
                finding.PassageIds.Any(id => id < 1) || finding.PassageIds.Distinct().Count() != finding.PassageIds.Count)
                throw new ArgumentException("Each finding must cite 1–12 distinct positive passage IDs from its review batch.");
        }
        var audits = new HashSet<long>();
        foreach (var resolution in review.Resolutions)
        {
            if (resolution is null || resolution.AuditId < 1 || resolution.Disposition != "repaired" || !audits.Add(resolution.AuditId))
                throw new ArgumentException("The model may only report repaired audits, once per positive audit ID; it cannot decline an author decision.");
            ValidateOutputText(resolution.Resolution, 2000, "audit resolution");
        }
    }
    private static void ValidateOutputText(string? value, int maximumCharacters, string label, bool allowEmpty = false)
    {
        if (value is null || value.Length > maximumCharacters || (!allowEmpty && string.IsNullOrWhiteSpace(value)) ||
            value.Replace("\r\n", "\n", StringComparison.Ordinal).Any(c => char.IsControl(c) && c is not '\n' and not '\t'))
            throw new ArgumentException($"The generated {label} is missing or exceeds its valid text limit.");
        _ = StrictOutputUtf8.GetByteCount(value);
    }
    private static WorkflowStep Invoke(ChapterState state, string command, object arguments) =>
        new(Element(state), new InvokeWorkflowCommand(command, 1, Element(arguments)));
    private static WorkflowStep Finish(ChapterState state, bool success, string message) =>
        new(Element(state with { Chapter = null, Review = null, Repair = null }), new CompleteWorkflow(
            Element(new { chapterRevision = state.ChapterRevision, passagesWritten = state.PassageCount, repairsWritten = state.RepairsWritten, repairPasses = state.RepairPass, summary = message }), success,
            success ? null : message));
    internal static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, Json);
    internal static JsonElement Parse(string value) { using var document = JsonDocument.Parse(value); return document.RootElement.Clone(); }
    internal static T Read<T>(JsonElement value) => value.Deserialize<T>(Json) ?? throw new ArgumentException("Missing Books workflow data.");
    private sealed record Draft(string Content, bool CompleteScene, string CompletionReason);
    private sealed record RepairDraft(string Content, string CannotRepairReason);
    private sealed record ReviewDraft(IReadOnlyList<BookWorkflowReviewFinding> Findings,
        IReadOnlyList<BookWorkflowReviewResolution> Resolutions, string Note);
    private sealed record PendingRepairClarification(long PassageId, long ChapterRevision, IReadOnlyList<WorkflowQuestion> Fields);
    private sealed record RepairClarification(string QuestionSetId, long Revision, long PassageId, long ChapterRevision,
        IReadOnlyList<WorkflowQuestion> Fields, IReadOnlyDictionary<string, string> Answers);
    private sealed record ChapterState(string Phase = "start", int PassageCount = 0, long ChapterRevision = 0,
        BookWorkflowChapterSnapshot? Chapter = null, BookWorkflowReviewPreparation? Review = null,
        int Retries = 0, string Correction = "", BookWorkflowRepairPreparation? Repair = null,
        int RepairPass = 0, int RepairCount = 0, int RepairsWritten = 0, long RepairAfterRevision = 0,
        PendingRepairClarification? PendingClarification = null, IReadOnlyList<RepairClarification>? Clarifications = null,
        bool ResumeAfterClarification = false);
}

public sealed record BooksChapterWorkflowInput(string BookId, long ChapterId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? RecordIds = null,
    int MaximumContextUtf8Bytes = 12288, int MaximumPassages = 24, int ResponseSharePercent = 40,
    int MaximumRepairPasses = 2, int MaximumRepairsPerPass = 8);
internal sealed record BooksChapterPreparation(BookWorkflowChapterSnapshot Snapshot, BookWorkflowReviewStatus? ReviewStatus);
internal sealed record BooksPassageCommit(string BookId, long ChapterId, long SceneId, long ExpectedRevision,
    BookWorkflowContextBinding Context, string Content, bool CompleteScene, string CompletionReason);
internal sealed record BooksReviewPrepare(BooksChapterWorkflowInput Input, long ExpectedRevision, int Cursor);
internal sealed record BooksReviewCommit(string BookId, BookWorkflowReviewAssessment Assessment);
internal sealed record BooksRepairPrepare(BooksChapterWorkflowInput Input, long ExpectedRevision, long AfterRevision);
internal sealed record BooksRepairCommit(string BookId, BookWorkflowRepairPreparation Preparation, string Content, int MaximumWords);
