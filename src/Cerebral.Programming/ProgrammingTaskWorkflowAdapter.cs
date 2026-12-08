using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Programming;

/// <summary>Task-bound edition of the staged runner. It returns local verification evidence
/// for coordinator submission after terminal completion; it never writes Cortex or accepts a task.</summary>
public sealed class ProgrammingTaskWorkflowAdapter : IAgentHarness
{
    public const string Id = "pegasus.programming:task-repair";
    public const string Version = "1.0.0";
    private readonly ProgrammingAgentHarness programming = new(staged: true, taskBound: true);
    private static readonly JsonSerializerOptions Json = ProgrammingJson.Create(options =>
    {
        options.PropertyNameCaseInsensitive = false;
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        options.NumberHandling = JsonNumberHandling.Strict;
    });

    public AgentHarnessDescriptor Descriptor { get; } =
        new ProgrammingAgentHarness(staged: true, taskBound: true).Descriptor with
        {
            Id = Id, Version = Version,
            Description = "Execute one host-bound nested programming task and return its actual staged result and binding for coordinator submission after terminal completion."
        };

    private sealed record Continuation
    {
        public int SchemaVersion { get; init; } = 1;
        public string Phase { get; init; } = "programming";
        public required CerebralAgentTaskBinding Binding { get; init; }
        public JsonElement ProgrammingState { get; init; } = WorkflowContract.EmptyObject;
        public JsonElement? ProgrammingResult { get; init; }
    }

    public WorkflowStep Advance(AgentHarnessSnapshot snapshot)
    {
        Continuation? state = null;
        try
        {
            var binding = ValidateBinding(snapshot.Run);
            state = Restore(snapshot.State, binding);
            if (state.Phase == "readyForSubmission") return ReadyForSubmission(state);
            if (snapshot.Run.CancelRequested ||
                snapshot.Run.Status is WorkflowStatus.Cancelled or WorkflowStatus.Cancelling)
                return Failed(state, "Programming was cancelled; no new task operation was requested.");

            // The inner policy sees the actual accepted submission and original effect identity.
            // Only its private continuation is unwrapped; no input can manufacture a host binding.
            var step = programming.Advance(new AgentHarnessSnapshot(snapshot.Run with
            {
                State = state.ProgrammingState
            }));
            var next = state with { ProgrammingState = step.State.Clone() };
            if (step.Next is not CompleteWorkflow completed)
                return Bounded(state, next, step.Next);
            if (!completed.Success)
                return Bounded(state, next, completed);

            ValidateProgrammingResult(completed.Result);
            next = next with { Phase = "readyForSubmission", ProgrammingResult = completed.Result.Clone() };
            // Completing this local run precedes submission. The coordinator must read the
            // resulting terminal revision and submit with its own admitted identity/grants.
            return Bounded(state, next, ReadyForSubmission(next).Next);
        }
        catch (Exception error) when (error is ArgumentException or JsonException or
            InvalidOperationException or InvalidDataException or OverflowException or KeyNotFoundException)
        {
            return Failed(state, "Task-bound programming could not continue: " + Bound(error.Message, 1024), snapshot.State);
        }
    }

    private static CerebralAgentTaskBinding ValidateBinding(WorkflowRun run)
    {
        var binding = run.Submission.AgentTaskBinding ??
            throw new ArgumentException("A host-admitted task assignment is required; workflow Input cannot supply one.");
        if (binding.SchemaVersion != 1 ||
            binding.WorkerRunId != run.Id || binding.WorkerConversationId != run.Submission.ConversationId)
            throw new ArgumentException("The task binding does not belong to this exact worker run and conversation.");
        foreach (var value in new[] { binding.MainConversationId, binding.CoordinatorRunId,
            binding.WorkerContextId, binding.WorkerConversationId, binding.WorkerRunId,
            binding.AttemptId, binding.ProviderFingerprint })
            Required(value, 1024);
        ValidateCoordinate(binding.FullTask);
        return binding;
    }

    private static Continuation Restore(JsonElement value, CerebralAgentTaskBinding binding)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The programming continuation must be an object.");
        ProgrammingEvidence.Unique(value);
        if (!value.EnumerateObject().Any()) return new() { Binding = binding };
        var state = value.Deserialize<Continuation>(Json) ??
            throw new ArgumentException("The task-bound continuation is missing.");
        if (state.SchemaVersion != 1 || state.Phase is not ("programming" or "readyForSubmission") ||
            state.Binding != binding || state.ProgrammingState.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The saved task assignment or programming continuation changed.");
        if (state.Phase == "programming" && state.ProgrammingResult is not null)
            throw new ArgumentException("An unfinished programming continuation cannot claim a completed local result.");
        if (state.Phase != "programming")
        {
            if (state.ProgrammingResult is not { } result)
                throw new ArgumentException("The submission lost its original staged result.");
            ValidateProgrammingResult(result);
        }
        return state;
    }

    private static WorkflowStep ReadyForSubmission(Continuation state) => new(Element(state),
        new CompleteWorkflow(Element(new
        {
            state = "awaitingCoordinatorSubmission", binding = state.Binding,
            fullTask = state.Binding.FullTask, state.Binding.AttemptId, accepted = false,
            programmingResult = state.ProgrammingResult,
            scope = "Local staged work only. The coordinator must read this terminal run and its exact revision before submitting; backend acknowledgment and review remain separate."
        })));

    private static WorkflowStep Bounded(Continuation previous, Continuation next, WorkflowAction action)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(next, Json).Length > WorkflowContract.MaximumStateBytes)
            return Failed(previous, "Task-bound programming state exceeds the durable bound. Original host effects remain saved; no next action was dispatched.");
        return new(Element(next), action);
    }

    private static WorkflowStep Failed(Continuation? state, string reason, JsonElement? original = null)
    {
        // Preserve an original object continuation even when its version/binding cannot
        // be restored. A failure must not erase uncertain effects or cause automatic replay.
        var saved = state is not null ? Element(state) :
            original.HasValue && original.Value.ValueKind == JsonValueKind.Object
                ? original.Value.Clone() : WorkflowContract.EmptyObject;
        return new(saved, new CompleteWorkflow(Element(new
        {
            summary = reason, state = "recovery", accepted = false,
            fullTask = state?.Binding.FullTask, attemptId = state?.Binding.AttemptId,
            scope = "This is a local continuation outcome; it does not mutate or settle the Cortex task."
        }), false, reason));
    }

    private static void ValidateProgrammingResult(JsonElement result)
    {
        ProgrammingEvidence.Unique(result);
        if (result.ValueKind != JsonValueKind.Object ||
            result.GetProperty("definitionId").GetString() != ProgrammingAgentHarness.StagedId ||
            result.GetProperty("definitionVersion").GetString() != ProgrammingAgentHarness.StagedVersion ||
            result.GetProperty("schemaVersion").GetInt32() != 1)
            throw new ArgumentException("The local result is not the supported staged programming edition.");
        var epoch = result.GetProperty("epoch").GetInt32();
        var manifest = result.GetProperty("sourceManifestSha256").GetString();
        if (epoch < 0 || !ProgrammingEvidence.IsHash(manifest))
            throw new ArgumentException("The staged result has invalid generation coordinates.");
        var build = result.GetProperty("currentBuild");
        var check = result.GetProperty("currentCheck");
        foreach (var fact in new[] { build, check })
        {
            Required(fact.GetProperty("effectId").GetString(), 1024);
            if (fact.GetProperty("exitCode").GetInt32() != 0 ||
                fact.GetProperty("epoch").GetInt32() != epoch ||
                fact.GetProperty("manifestSha256").GetString() != manifest ||
                !ProgrammingEvidence.IsHash(fact.GetProperty("commandSha256").GetString()) ||
                !ProgrammingEvidence.IsHash(fact.GetProperty("resultSha256").GetString()))
                throw new ArgumentException("The staged build/check references are inconsistent.");
        }
        if (check.GetProperty("buildEffectId").GetString() != build.GetProperty("effectId").GetString())
            throw new ArgumentException("The staged check does not reference its exact current build.");
        // Structural checks are not host receipt verification. The task host reads the actual
        // immutable effects before classifying evidence; this adapter never creates PAO proof.
    }

    /// <summary>Passive view over the same saved run used by headless and UI clients; no storage or dispatch.</summary>
    public static ProgrammingTaskWorkflowProgress? Describe(WorkflowRun run)
    {
        if (run.Submission.DefinitionId != Id || run.Submission.DefinitionVersion != Version) return null;
        var state = Restore(run.State, ValidateBinding(run));
        var stage = state.ProgrammingState.TryGetProperty("stages", out var stages) ? stages : default;
        var name = stage.ValueKind == JsonValueKind.Object && stage.TryGetProperty("step", out var step)
            ? step.GetString() : null;
        int? epoch = stage.ValueKind == JsonValueKind.Object && stage.TryGetProperty("epoch", out var value)
            ? value.GetInt32() : null;
        var evidence = new List<string>();
        var source = state.ProgrammingResult ?? stage;
        if (source.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in new[] { "currentBuild", "currentCheck", "baselineBuild", "baselineCheck" })
                if (source.TryGetProperty(field, out var fact) && fact.ValueKind == JsonValueKind.Object &&
                    fact.TryGetProperty("effectId", out var id) && id.ValueKind == JsonValueKind.String)
                    evidence.Add(id.GetString()!);
        }
        return new(state.Binding.FullTask, state.Binding.AttemptId, run.Id, run.Revision,
            state.Phase, name, epoch, evidence.Distinct(StringComparer.Ordinal).ToArray(),
            run.Questions, false);
    }

    private static void ValidateCoordinate(CerebralTaskCoordinate? value)
    {
        if (value is null || value.RecordType != "task" || value.Revision < 1)
            throw new ArgumentException("A full exact task coordinate with a positive revision is required.");
        Required(value.Namespace, 1024); Required(value.RecordId, 1024);
    }

    private static bool SameTask(CerebralTaskCoordinate first, CerebralTaskCoordinate second) =>
        first.Namespace == second.Namespace && first.RecordType == second.RecordType &&
        first.RecordId == second.RecordId;
    private static void Required(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(char.IsControl))
            throw new ArgumentException("A required task identity is missing or exceeds its bounded contract.");
    }
    private static string Bound(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
}

public sealed record ProgrammingTaskWorkflowProgress(CerebralTaskCoordinate FullTask, string AttemptId,
    string RunId, long RunRevision, string Phase, string? Stage, int? Epoch,
    IReadOnlyList<string> EvidenceEffectIds,
    WorkflowQuestionSet? Questions, bool AcceptanceEstablishedByAdapter);
