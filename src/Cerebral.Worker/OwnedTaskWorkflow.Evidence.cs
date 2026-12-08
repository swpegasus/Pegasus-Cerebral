using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    private static JsonElement RuntimeProof(WorkflowRun run)
    {
        if (run.Submission.DefinitionId == "pegasus.programming:task-repair")
        {
            if (run.Result is { ValueKind: JsonValueKind.Object } result &&
                result.TryGetProperty("programmingResult", out var terminal) && terminal.ValueKind == JsonValueKind.Object)
                return terminal;
            if (run.State.ValueKind == JsonValueKind.Object &&
                run.State.TryGetProperty("programmingResult", out var retained) && retained.ValueKind == JsonValueKind.Object)
                return retained;
        }
        return run.Result ?? CerebralJson.Element(new { runId = run.Id, run.Revision,
            status = run.Status.ToString(), effectId = run.Effect?.Id, effectState = run.Effect?.State.ToString() });
    }

    private static JsonElement ObservedRuntimeProof(WorkflowRun run, CerebralTaskCoordinate task, string attemptId)
    {
        var proof = CerebralJson.Element(new { schemaVersion = 1, runId = run.Id, runRevision = run.Revision,
            status = run.Status.ToString(), task, attemptId, resultSha256 = Hash(RuntimeProof(run)) });
        if (System.Text.Encoding.UTF8.GetByteCount(proof.GetRawText()) > 8192)
            throw new InvalidDataException("The exact observed local proof envelope exceeds its bound.");
        return proof;
    }

    // This host-owned envelope uses compact JSON identity: nesting it in saved state
    // changes indentation. Inner result/command/effect hashes keep their original byte domains.
    private static readonly JsonSerializerOptions HostProofEncoding = new(CerebralJson.Options) { WriteIndented = false };
    private static string HostProofHash(JsonElement proof) =>
        Hash(JsonSerializer.SerializeToElement(proof, HostProofEncoding));

    private CerebralTaskEvidence RuntimeEvidence(WorkflowRun run, CerebralTaskCoordinate task, string attemptId)
    {
        var proof = ObservedRuntimeProof(run, task, attemptId);
        var digest = HostProofHash(proof);
        return new("cerebral-run-" + run.Id + "-" + digest[..12], task, attemptId,
            "cerebral.workflow.run", "Exact local run " + run.Id + " revision " + run.Revision +
            "; status " + run.Status + ". Scope: local runtime/staged receipt observations; model prose is not verification.",
            "available", ReceiptId: null, JobId: null, Location: run.Id,
            Sha256: digest, Pinned: true);
    }

    private void VerifyProgrammingStageResult(WorkflowRun run)
    {
        var proof = RuntimeProof(run);
        if (proof.ValueKind != JsonValueKind.Object ||
            Optional(proof, "definitionId") != "pegasus.programming:staged-repair" ||
            Optional(proof, "definitionVersion") != "1.0.0")
            throw new UnauthorizedAccessException("Programming submission needs the exact retained staged result and original host effects.");
        var build = proof.GetProperty("currentBuild"); var check = proof.GetProperty("currentCheck");
        var epoch = proof.GetProperty("epoch").GetInt64();
        var manifest = proof.GetProperty("sourceManifestSha256").GetString();
        if (build.GetProperty("exitCode").GetInt32() != 0 || check.GetProperty("exitCode").GetInt32() != 0 ||
            build.GetProperty("epoch").GetInt64() != epoch || check.GetProperty("epoch").GetInt64() != epoch ||
            build.GetProperty("manifestSha256").GetString() != manifest ||
            check.GetProperty("manifestSha256").GetString() != manifest ||
            check.GetProperty("buildEffectId").GetString() != build.GetProperty("effectId").GetString())
            throw new UnauthorizedAccessException("The staged build/check epoch or declared source manifest changed.");
        VerifyProgrammingCommands(run, build, check);
        foreach (var fact in new[] { build, check })
        {
            var effectId = fact.GetProperty("effectId").GetString()!;
            var receipt = host.Store.GetEffectResult(run.Id, effectId);
            if (receipt.State != WorkflowEffectState.Succeeded || receipt.Data is not { } data ||
                Hash(data) != fact.GetProperty("resultSha256").GetString() ||
                receipt.ProviderReceiptId != Optional(fact, "providerReceiptId"))
                throw new UnauthorizedAccessException("A staged check does not match its exact original host effect result.");
            var tool = CerebralJson.Read<WorkerWorkflowEffects.ToolData>(data);
            if (tool.Name != "process.run" || tool.Truncated || tool.FollowUpRequired ||
                tool.Evidence is not { Outcome: ToolExecutionOutcome.Succeeded, ExitCode: 0 } execution ||
                execution.Partial == true || execution.RequestId != effectId ||
                execution.ProviderId != "cerebral.process" && !execution.ProviderId.StartsWith("mcp.", StringComparison.Ordinal))
                throw new UnauthorizedAccessException("The staged check lacks its actual complete successful host execution evidence.");
            // Provider payload parsing stays in its existing dispatcher and staged adapter.
            // This bridge exact-reads the original host result and verifies its typed evidence,
            // not a second interpretation of PAO or native stdout JSON.
        }
    }

    private void VerifyProgrammingCommands(WorkflowRun run, JsonElement build, JsonElement check)
    {
        var facts = new[] { build, check };
        var wanted = facts.Select(fact => fact.GetProperty("effectId").GetString()!).ToHashSet(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (wanted.Count != 2) throw new UnauthorizedAccessException("Build and check must be distinct actual commands.");
        var compact = new JsonSerializerOptions(CerebralJson.Options) { WriteIndented = false };
        long? before = null, snapshot = null;
        var completeRunWindow = false;
        for (var pageNumber = 0; pageNumber < 16; pageNumber++)
        {
            var page = host.Journal.ReadPreviousPage(run.Submission.ConversationId, before, 100, snapshot);
            snapshot ??= page.SnapshotSequence;
            foreach (var item in page.Events)
            {
                if (item.Sequence <= run.Submission.ConversationSequence ||
                    item.Type != CerebralEventTypes.ToolCall || item.TurnId != run.Id ||
                    item.CorrelationId is not { } effectId || !wanted.Contains(effectId)) continue;
                if (!found.Add(effectId))
                    throw new UnauthorizedAccessException("The original command identity is ambiguous in the owned run journal.");
                var data = item.Data ?? throw new UnauthorizedAccessException("The original command journal body is unavailable.");
                var command = data.GetProperty("arguments");
                var originalArguments = command.GetProperty("arguments");
                var fact = facts.Single(value => value.GetProperty("effectId").GetString() == effectId);
                if (data.GetProperty("callId").GetString() != effectId ||
                    data.GetProperty("toolName").GetString() != WorkerWorkflowEffects.ToolCommand ||
                    data.GetProperty("commandVersion").GetInt32() != 1 ||
                    command.GetProperty("name").GetString() != "process.run" ||
                    Hash(JsonSerializer.SerializeToElement(originalArguments, compact)) !=
                        fact.GetProperty("commandSha256").GetString())
                    throw new UnauthorizedAccessException("The staged command hash differs from its original exact host command.");
            }
            before = page.NextBeforeSequence;
            if (before is null || page.Events.Any(item => item.Sequence <= run.Submission.ConversationSequence))
            { completeRunWindow = true; break; }
        }
        if (!completeRunWindow || found.Count != 2)
            throw new UnauthorizedAccessException("The exact unambiguous build/check commands and run boundary were not established within the bounded journal snapshot; no verification credit was inferred.");
    }

    private void VerifyReviewEvidence(WorkflowRun target, Assignment assignment,
        CerebralTaskView submission, IReadOnlyList<string> verified, bool accepting)
    {
        if (submission.SubmittedTask != assignment.SubmittedTask ||
            assignment.SubmittedRunRevision is null || target.Revision != assignment.SubmittedRunRevision ||
            assignment.SubmittedProof is not { } observed ||
            !JsonElement.DeepEquals(observed, ObservedRuntimeProof(target, target.Submission.AgentTaskBinding!.FullTask, assignment.Binding.AttemptId)) ||
            assignment.SubmittedRunHash != HostProofHash(observed) ||
            verified.Count > 16 || verified.Distinct(StringComparer.Ordinal).Count() != verified.Count)
            throw new UnauthorizedAccessException("The exact submitted attempt evidence changed or was not loaded.");
        if (!accepting) return;
        if (!target.IsTerminal || target.Status != WorkflowStatus.Completed ||
            target.Effect?.State == WorkflowEffectState.Unknown || submission.Evidence.Count == 0 ||
            verified.Count != submission.Evidence.Count)
            throw new UnauthorizedAccessException("Acceptance requires the exact completed local attempt and every available evidence reference.");
        var expectedTask = target.Submission.AgentTaskBinding!.FullTask;
        var current = RuntimeEvidence(target, expectedTask, assignment.Binding.AttemptId);
        if (submission.Evidence.Count(item => item.Source == "cerebral.workflow.run") != 1 ||
            submission.Evidence.Select(item => item.EvidenceId).Distinct(StringComparer.Ordinal).Count() != submission.Evidence.Count)
            throw new UnauthorizedAccessException("Exactly one unchanged local runtime evidence item is mandatory.");
        foreach (var evidence in submission.Evidence)
        {
            if (!verified.Contains(evidence.EvidenceId, StringComparer.Ordinal) ||
                evidence.Task != expectedTask || evidence.AttemptId != assignment.Binding.AttemptId)
                throw new UnauthorizedAccessException("Evidence belongs to another exact task attempt.");
            if (evidence.Source == "cortex.retained-job-evidence")
            { VerifySubmittedCopy(target, assignment, evidence); continue; }
            if (evidence.Source != "cerebral.workflow.run" || evidence.RetainedCopy is not null ||
                evidence.Availability != "available" || !evidence.Pinned ||
                evidence.EvidenceId != current.EvidenceId || evidence.Sha256 != current.Sha256 ||
                evidence.Location != target.Id)
                throw new UnauthorizedAccessException("Evidence is missing, unverified or belongs to another exact task attempt.");
        }
        if (target.Submission.DefinitionId == "pegasus.programming:task-repair") VerifyProgrammingStageResult(target);
    }
}
