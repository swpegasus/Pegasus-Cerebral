using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;

namespace Cerebral.Worker.Tests;

public static partial class ConversationHarnessTests
{
    public static int RunStructuredRejectionRepairOnly()
    {
        var checks = 0;
        RunStructuredRejectionRepairChecks((condition, reason) =>
        {
            if (!condition) throw new InvalidOperationException("Conversation harness: " + reason);
            checks++;
        });
        return checks;
    }

    // Pure policy fixtures model committed host receipts. D's registered preparation tests,
    // not these fixtures, must prove that only actual native rejection can issue that receipt.
    private static void RunStructuredRejectionRepairChecks(Action<bool, string> check)
    {
        const string withheld = "WITHHELD_OUTPUT_MUST_NOT_ENTER_CONTEXT";
        var restarted = new StructuredRepairFixture();
        check(restarted.Command.CommandVersion == 5 &&
            restarted.Step.State.GetProperty("pendingTaskBudgetGeneration").GetProperty("commandVersion").GetInt32() == 5,
            "the explicit new edition pins its normal task-budget generation to version five");
        var original = restarted.Snapshot(WorkflowEffectState.Failed, restarted.Receipt(error: withheld), withheld);
        var reconstructed = JsonSerializer.Deserialize<WorkflowRun>(JsonSerializer.Serialize(original, CerebralJson.Options), CerebralJson.Options)!;
        restarted.Restore(reconstructed, ConversationAgentHarness.CreateStructuredRejectionRepairEdition());
        check(restarted.Step.Next is InvokeWorkflowCommand { CommandVersion: 5 } &&
            restarted.Step.State.GetProperty("repairs").GetInt32() == 1 &&
            restarted.Command.Arguments.GetProperty("contextLimit").GetInt32() == 8192 &&
            restarted.Command.Arguments.GetProperty("responseLimit").GetInt32() == 512 &&
            !restarted.Step.State.GetRawText().Contains(withheld, StringComparison.Ordinal) &&
            !restarted.Command.Arguments.GetRawText().Contains(withheld, StringComparison.Ordinal),
            "a fresh harness consumes a reconstructed committed rejection with fixed correction and unchanged allowances");
        var corrected = restarted.Snapshot(WorkflowEffectState.Succeeded, restarted.Receipt(
            finish: ModelGenerationFinish.Stop, text: "{\"action\":\"final\",\"text\":\"Completed bounded correction.\"}", error: null));
        check(!JsonElement.DeepEquals(corrected.Effect!.Arguments, original.Effect!.Arguments),
            "correction requests a new generation envelope rather than replaying the rejected request");
        restarted.Restore(corrected);
        check(restarted.Step.Next is CompleteWorkflow { Success: true },
            "a later complete valid action can finish after the known output rejection");

        var compacted = new StructuredRepairFixture(withReducibleHistory: true);
        compacted.AdoptCheckpoint();
        check(compacted.Window.Checkpoint is { CoveredSources.Count: 1 } &&
            compacted.Window.Contributions.All(source => source.Id != "prior-bounded-work"),
            "normal compaction adoption retains covered provenance outside the live contributions");
        var checkpointReceipt = compacted.Snapshot(WorkflowEffectState.Failed, compacted.Receipt());
        var checkpointRestart = JsonSerializer.Deserialize<WorkflowRun>(
            JsonSerializer.Serialize(checkpointReceipt, CerebralJson.Options), CerebralJson.Options)!;
        compacted.Restore(checkpointRestart, ConversationAgentHarness.CreateStructuredRejectionRepairEdition());
        check(compacted.Step.Next is InvokeWorkflowCommand { CommandVersion: 5 } &&
            compacted.Window.Checkpoint?.CoveredSources.Single() == new ContextSourceReference("prior-bounded-work", 60) &&
            compacted.Step.State.GetProperty("repairs").GetInt32() == 1 &&
            compacted.Command.Arguments.GetProperty("contextLimit").GetInt32() == 8192 &&
            compacted.Command.Arguments.GetProperty("responseLimit").GetInt32() == 512,
            "a reconstructed rejection after actual checkpoint adoption repairs with the same provenance and allowances");
        var staleCoverage = new StructuredRepairFixture(withReducibleHistory: true);
        staleCoverage.AdoptCheckpoint();
        var staleData = JsonNode.Parse(staleCoverage.Receipt().GetRawText())!.AsObject();
        staleData["context"]!["includedSources"]![0]!["revision"] = 59;
        staleCoverage.Restore(staleCoverage.Snapshot(WorkflowEffectState.Failed, CerebralJson.Element(staleData)));
        check(staleCoverage.Step.Next is CompleteWorkflow { Success: false },
            "a stale checkpoint source revision cannot authorize a correction");
        var foreignCoverage = new StructuredRepairFixture(withReducibleHistory: true);
        foreignCoverage.AdoptCheckpoint();
        var foreignData = JsonNode.Parse(foreignCoverage.Receipt().GetRawText())!.AsObject();
        foreignData["context"]!["includedSources"]![0]!["id"] = "foreign-covered-source";
        foreignCoverage.Restore(foreignCoverage.Snapshot(WorkflowEffectState.Failed, CerebralJson.Element(foreignData)));
        check(foreignCoverage.Step.Next is CompleteWorkflow { Success: false },
            "a foreign checkpoint source cannot authorize a correction");

        var limit = new StructuredRepairFixture();
        limit.Reject("parse diagnostic, first receipt");
        limit.Reject("non-object diagnostic, different receipt");
        check(limit.Step.Next is InvokeWorkflowCommand { CommandVersion: 5 } &&
            limit.Step.State.GetProperty("repairs").GetInt32() == 2 &&
            limit.Step.State.GetProperty("actionCorrections").GetArrayLength() == 1,
            "parse and non-object diagnostic differences share one two-correction identity");
        limit.Reject("another diagnostic cannot replenish corrections");
        check(limit.Step.Next is CompleteWorkflow { Success: false } &&
            limit.Step.State.GetProperty("repairs").GetInt32() == 2,
            "a third rejection terminates known failed without another model request");

        var wrongVersion = new StructuredRepairFixture();
        var versionReceipt = wrongVersion.Snapshot(WorkflowEffectState.Failed, wrongVersion.Receipt());
        wrongVersion.Restore(versionReceipt with { Effect = versionReceipt.Effect! with { CommandVersion = 4 } });
        check(wrongVersion.Step.Next is CompleteWorkflow { Success: false },
            "a version-four failure cannot authorize the version-five correction branch");
        var wrongArguments = new StructuredRepairFixture();
        var argumentReceipt = wrongArguments.Snapshot(WorkflowEffectState.Failed, wrongArguments.Receipt());
        var arguments = JsonNode.Parse(argumentReceipt.Effect!.Arguments.GetRawText())!.AsObject();
        arguments["responseLimit"] = 513;
        wrongArguments.Restore(argumentReceipt with { Effect = argumentReceipt.Effect with { Arguments = CerebralJson.Element(arguments) } });
        check(wrongArguments.Step.Next is CompleteWorkflow { Success: false },
            "the exact pending argument digest rejects a changed generation allowance");
        var wrongContext = new StructuredRepairFixture();
        var contextData = JsonNode.Parse(wrongContext.Receipt().GetRawText())!.AsObject();
        contextData["context"]!["contextRevision"] = wrongContext.Window.Revision + 1;
        wrongContext.Restore(wrongContext.Snapshot(WorkflowEffectState.Failed, CerebralJson.Element(contextData)));
        check(wrongContext.Step.Next is CompleteWorkflow { Success: false },
            "a Ready projection from another context revision does not authorize correction");
        var wrongMetadata = new StructuredRepairFixture();
        var metadata = JsonNode.Parse(wrongMetadata.Receipt().GetRawText())!.AsObject();
        metadata["prepared"]!["modelId"] = "another-model";
        wrongMetadata.Restore(wrongMetadata.Snapshot(WorkflowEffectState.Failed, CerebralJson.Element(metadata)));
        check(wrongMetadata.Step.Next is CompleteWorkflow { Success: false },
            "prepared metadata must match the measured Ready context receipt");
        var wrongRun = new StructuredRepairFixture();
        var runReceipt = wrongRun.Snapshot(WorkflowEffectState.Failed, wrongRun.Receipt());
        var savedState = JsonNode.Parse(runReceipt.State.GetRawText())!.AsObject();
        savedState["structuredRejectionRepair"]!["runId"] = "another-run";
        wrongRun.Restore(runReceipt with { State = CerebralJson.Element(savedState) });
        check(wrongRun.Step.Next is CompleteWorkflow { Success: false },
            "the new policy marker cannot be restored into another run");
        var wrongCaller = new StructuredRepairFixture();
        var callerReceipt = wrongCaller.Snapshot(WorkflowEffectState.Failed, wrongCaller.Receipt());
        wrongCaller.Restore(callerReceipt with { Submission = callerReceipt.Submission with
            { Caller = new(EventActorKind.Service, "unrelated.service", "Other service") } });
        check(wrongCaller.Step.Next is CompleteWorkflow { Success: false },
            "another service cannot borrow the accepted Coordinator policy lineage");

        var ordinaryFailure = new StructuredRepairFixture();
        ordinaryFailure.Restore(ordinaryFailure.Snapshot(WorkflowEffectState.Failed,
            ordinaryFailure.Receipt(finish: ModelGenerationFinish.Stop, text: "", error: "ordinary provider failure")));
        check(ordinaryFailure.Step.Next is CompleteWorkflow { Success: false } &&
            ordinaryFailure.Step.State.GetProperty("repairs").GetInt32() == 0,
            "Stop with an unrelated Failed error retains terminal failure behavior");
        var noGeneration = new StructuredRepairFixture();
        noGeneration.Restore(noGeneration.Snapshot(WorkflowEffectState.Failed, WorkflowContract.EmptyObject));
        check(noGeneration.Step.Next is CompleteWorkflow { Success: false },
            "ordinary preparation failure without a generation receipt is not repaired");
        var unknown = new StructuredRepairFixture();
        unknown.Restore(unknown.Snapshot(WorkflowEffectState.Unknown, unknown.Receipt(),
            "Reasoning did not return one structured JSON object; output was not adopted."));
        check(unknown.Step.Next is CompleteWorkflow { Success: false } &&
            unknown.Step.State.GetProperty("repairs").GetInt32() == 0,
            "direct synthetic Unknown does not request correction even with the native diagnostic prefix");
        // Real Engine advancement refuses Unknown before calling any harness. This direct
        // snapshot control proves only that the pure policy does not reinterpret its payload.
        var cancelled = new StructuredRepairFixture();
        var cancelledReceipt = cancelled.Snapshot(WorkflowEffectState.Failed, cancelled.Receipt());
        cancelled.Restore(cancelledReceipt with { CancelRequested = true });
        check(cancelled.Step.Next is CompleteWorkflow { Success: false },
            "accepted cancellation intent prevents a new correction generation");
        var outputPresent = new StructuredRepairFixture();
        outputPresent.Restore(outputPresent.Snapshot(WorkflowEffectState.Failed, outputPresent.Receipt(text: withheld)));
        check(outputPresent.Step.Next is CompleteWorkflow { Success: false } &&
            !outputPresent.Step.State.GetRawText().Contains(withheld, StringComparison.Ordinal),
            "a supposedly withheld rejection cannot carry visible output into the context");
        var absentBudget = new StructuredRepairFixture(includeBudget: false);
        check(absentBudget.Step.Next is CompleteWorkflow { Success: false },
            "the new edition cannot invent a missing host task-budget admission");

        var old = new StructuredRepairFixture(ConversationAgentHarness.CreateContextContributionEdition());
        check(old.Command.CommandVersion == 4 && !old.Step.State.TryGetProperty("structuredRejectionRepair", out _),
            "the accepted older edition retains version four and omits the new marker");
        old.Reject("known failed legacy receipt");
        check(old.Step.Next is CompleteWorkflow { Success: false } && old.Step.State.GetProperty("repairs").GetInt32() == 0,
            "an older edition does not repair Failed plus Unknown generation data");
        var builtin = new StructuredRepairFixture(new ConversationAgentHarness());
        check(builtin.Command.CommandVersion == 4 && !builtin.Step.State.TryGetProperty("structuredRejectionRepair", out _),
            "the original built-in edition also retains its old task-budget command and omitted marker");
        builtin.Reject("known failed built-in receipt");
        check(builtin.Step.Next is CompleteWorkflow { Success: false },
            "the old built-in policy does not gain corrective execution from the new implementation");
    }

    private sealed class StructuredRepairFixture
    {
        private ConversationAgentHarness harness;
        private readonly WorkflowSubmission submission;
        private int sequence;
        public WorkflowStep Step { get; private set; }
        public InvokeWorkflowCommand Command => (InvokeWorkflowCommand)Step.Next;
        public ContextWindow Window => Command.Arguments.GetProperty("context").Deserialize<ContextWindow>(CerebralJson.Options)!;

        public StructuredRepairFixture(ConversationAgentHarness? selected = null, bool includeBudget = true,
            bool withReducibleHistory = false)
        {
            harness = selected ?? ConversationAgentHarness.CreateStructuredRejectionRepairEdition();
            submission = new("structured-repair-run", "structured-repair-context", "general",
                harness.Descriptor.Id, harness.Descriptor.Version, "Return the bounded public arithmetic result.",
                null, WorkflowContract.EmptyObject, WorkflowContract.EmptyObject)
            { Caller = new(EventActorKind.Service, "cerebral.collaboration", "Coordinator") };
            Step = harness.Advance(new(new WorkflowRun { Id = submission.RequestId,
                Submission = submission, Status = WorkflowStatus.Running }));
            var page = new Dictionary<string, object?>
            {
                ["context"] = new ContextWindow(100, 0, withReducibleHistory ?
                    [new("prior-bounded-work", "fixture", "history", 60, ContextRequirement.Reducible,
                        [new("user", [new TextContentPart("Earlier bounded public arithmetic work.")])], BeforeCurrentInput: true)] : []),
                ["hasOlder"] = false,
                ["beforeSequence"] = null, ["snapshotSequence"] = 100
            };
            if (includeBudget) page["taskBudget"] = new
            {
                schemaVersion = 1, runId = submission.RequestId, profileId = submission.ProfileId,
                profileRevision = 7, origin = "coordinator", maxContextTokens = 8192, maxResponseTokens = 512,
                currentContextTokens = 8192, defaultContextTokens = 8192, defaultResponseTokens = 512,
                contextSelectable = false, responseSelectable = false, allowSelection = false
            };
            Restore(Snapshot(WorkflowEffectState.Succeeded, CerebralJson.Element(page)));
            if (Step.Next is InvokeWorkflowCommand { CommandId: "cerebral.host:catalog" })
                Restore(Snapshot(WorkflowEffectState.Succeeded, CerebralJson.Element(new { tools = Array.Empty<object>(), truncated = false })));
        }

        public JsonElement Receipt(ModelGenerationFinish finish = ModelGenerationFinish.Unknown,
            string text = "", string? error = "Safe host rejection diagnostic")
        {
            var metadata = new PreparedModelMetadata("fixture-instance", "fixture-adapter", "1.0.0",
                "fixture-model", 128, 8192, 512, "deterministic-fixture")
                { SafetyReserveTokens = 128, ReasoningReserveTokens = 1024 };
            var window = Window;
            var projection = new ContextProjection(ContextProjectionStatus.Ready, window.Revision,
                window.ExclusionRevision, (window.Checkpoint?.CoveredSources ?? []).Concat(window.Contributions.Select(source =>
                    new ContextSourceReference(source.Id, source.SourceRevision))).ToArray(), [], metadata);
            return CerebralJson.Element(new WorkerWorkflowEffects.GenerationData(
                new(finish, text, 24, 128, Error: error), metadata, 1, null, Context: projection));
        }

        public void AdoptCheckpoint()
        {
            var window = Window;
            var metadata = new PreparedModelMetadata("fixture-instance", "fixture-adapter", "1.0.0",
                "fixture-model", 256, 8192, 512, "deterministic-fixture")
                { SafetyReserveTokens = 128, ReasoningReserveTokens = 1024 };
            var overflow = new ContextProjection(ContextProjectionStatus.NeedsCompaction, window.Revision,
                window.ExclusionRevision, window.Contributions.Select(source =>
                    new ContextSourceReference(source.Id, source.SourceRevision)).ToArray(), [], metadata);
            Restore(Snapshot(WorkflowEffectState.Failed, CerebralJson.Element(new { context = overflow })));
            if (Step.Next is not InvokeWorkflowCommand { CommandId: "cerebral.host:compact", CommandVersion: 2 })
                throw new InvalidOperationException("Checkpoint fixture did not request normal task-budget compaction.");
            window = Window;
            var effectId = Guid.NewGuid().ToString("N");
            var checkpoint = new ContextCheckpoint("fixture-checkpoint", window.Revision, window.ExclusionRevision,
                ContextValidation.GetCoveredManifest(window), "Earlier bounded public work, retained in this checkpoint.",
                effectId, ContextValidation.CheckpointBeforeCurrentInput(window))
                { SourceLocators = ContextValidation.GetCoveredLocators(window) };
            Restore(Snapshot(WorkflowEffectState.Succeeded, CerebralJson.Element(new
            {
                checkpoint, before = metadata, after = metadata with { InputTokens = 128 }
            }), effectId: effectId));
        }

        public WorkflowRun Snapshot(WorkflowEffectState state, JsonElement data, string? error = "Host outcome",
            string? effectId = null)
        {
            var command = Command;
            return new WorkflowRun
            {
                Id = submission.RequestId, Submission = submission, Status = WorkflowStatus.Running,
                Revision = ++sequence, State = Step.State,
                Signal = new(WorkflowSignalKind.EffectResult, CerebralJson.Element(new WorkflowCommandResult(state, data, Error: error))),
                Effect = new(effectId ?? Guid.NewGuid().ToString("N"), command.CommandId, command.CommandVersion,
                    command.Arguments.Clone(), WorkflowReplayPolicy.Never, state, data.Clone(), error)
            };
        }

        public void Restore(WorkflowRun snapshot, ConversationAgentHarness? fresh = null)
        {
            harness = fresh ?? harness;
            Step = harness.Advance(new(snapshot));
        }

        public void Reject(string error) => Restore(Snapshot(WorkflowEffectState.Failed, Receipt(error: error), error));
    }
}
