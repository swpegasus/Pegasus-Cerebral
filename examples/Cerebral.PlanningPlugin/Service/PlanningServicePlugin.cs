using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using System.IO;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Planning;

namespace Cerebral.PlanningPlugin;

/// <summary>Stateless domain adapters over the existing host task workflow. No task store,
/// peer object, direct provider transport, model invocation, or implicit plan creation.</summary>
public sealed class PlanningServicePlugin : IServicePlugin, IWorkflowModule, IServicePluginFeatureModuleV1
{
    public string Id => PlanningFeatureContractV1.ProviderId;
    public IReadOnlyList<IWorkflowDefinition> Workflows => [];
    public IReadOnlyList<IWorkflowCommandHandler> Commands { get; } = Array.AsReadOnly(
        PlanningFeatureContractV1.Operations.Select(op => (IWorkflowCommandHandler)new PlanningCommand(op)).ToArray());
    public IReadOnlyList<PluginFeatureDeclarationV1> Features { get; } = Array.AsReadOnly(
        PlanningFeatureContractV1.Operations.Select(op => new PluginFeatureDeclarationV1(
            PlanningFeatureContractV1.Operation(op), "workflow-command", CommandId(op), 1)).ToArray());
    public IReadOnlyList<IToolExtension> ToolExtensions => [];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => [];
    public void Initialize(IServicePluginHost host)
    {
        if (host.PluginId != Id) throw new InvalidOperationException("Planning requires its admitted package identity.");
    }
    public void Dispose() { }
    public static string CommandId(string operation) => PlanningFeatureContractV1.ProviderId + ":" + operation;

    private sealed class PlanningCommand(string operation) : IPluginFeatureResumableCommandV1
    {
        public WorkflowCommandDescriptor Descriptor { get; } = new(CommandId(operation), 1,
            "Explicit Planning " + operation + " over one original host task operation.",
            PlanningFeatureContractV1.InputSchema(operation), PlanningFeatureContractV1.OutputSchema(operation),
            [], WorkflowReplayPolicy.Never, TimeoutSeconds: 30);

        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token) =>
            throw new InvalidOperationException("Planning requires the admitted feature continuation protocol.");

        public ValueTask<PluginFeatureCommandStepV1> StartFeatureAsync(PluginFeatureCommandContextV1 context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (context.Turn != 1) throw new InvalidOperationException("Planning cannot restart a continuation.");
            PlanningInputV1 input;
            try
            {
                input = PlanningFeatureContractV1.ReadInput(operation, context.Command.Arguments);
                if (input.GoalSelection is { } selection &&
                    selection.GetProperty("conversationId").GetString() != context.ExpectedChat.ConversationId)
                    throw new ArgumentException("The selected journal entry belongs to another conversation.");
            }
            catch (ArgumentException)
            {
                // Pure input validation has not requested a child. Confirm only this
                // stateless refusal; cancellation, re-entry and later effects stay outside.
                return ValueTask.FromResult<PluginFeatureCommandStepV1>(new PluginFeatureCompletedV1(
                    new WorkflowCommandResult(WorkflowEffectState.Failed, Data: null,
                        Error: "The Planning input is invalid for the selected Main conversation.")));
            }
            var intent = ChildIntent(context.Command.EffectId);
            // The host frame already retains the immutable original command arguments and
            // proposal. Do not duplicate a potentially 32 KiB input in continuation state.
            var state = JsonSerializer.SerializeToElement(new JsonObject { ["version"] = 1, ["operation"] = operation });
            return ValueTask.FromResult<PluginFeatureCommandStepV1>(PluginFeatureContinuationV1.Request(context, intent,
                PlanningFeatureContractV1.TaskRequirement, input.HostArguments, state, resumeMaximumMilliseconds: 5000));
        }

        public ValueTask<PluginFeatureCommandStepV1> ResumeFeatureAsync(PluginFeatureCommandResumeV1 context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var state = context.State;
            _ = PluginFeatureContractV1.CanonicalBytes(state);
            if (context.Invocation.Turn != 2 || state.ValueKind != JsonValueKind.Object ||
                state.EnumerateObject().Count() != 2 || state.GetProperty("version").GetInt32() != 1 ||
                state.GetProperty("operation").GetString() != operation) throw new ArgumentException("Invalid Planning continuation state.");
            var input = PlanningFeatureContractV1.ReadInput(operation, context.Invocation.Command.Arguments);
            var child = context.Child;
            PluginFeatureContractV1.Validate(child);
            var expected = PluginFeatureContractV1.CreateProposal(ChildIntent(context.Invocation.Command.EffectId),
                context.Invocation.ExpectedChat, PlanningFeatureContractV1.TaskRequirement, input.HostArguments);
            if (child.IntentKey != expected.IntentKey || child.ProposalSha256 != expected.ProposalSha256 ||
                child.Admission is { } admission && (admission.ProviderRuntime != "host" ||
                    admission.ProviderId != PlanningFeatureContractV1.TaskRequirement.ProviderId ||
                    admission.Operation != PlanningFeatureContractV1.TaskRequirement.Operation))
                throw new ArgumentException("The child receipt differs from the original Planning intent.");
            var observation = PlanningFeatureContractV1.Observe(child);
            if (child.Status != "succeeded")
            {
                // The Engine normally holds Unknown rather than resuming. If observed here it
                // remains unresolved; it never yields again or becomes an executed failure.
                var outcome = child.Status switch {
                    "cancelled" => WorkflowEffectState.Cancelled,
                    "unknown" or "unconfirmed" or "receipt-unavailable" or "prepared" or "dispatched" or
                        "queued-for-dispatch" or "queued-for-safe-point" or "cancellation-requested" => WorkflowEffectState.Unknown,
                    _ => WorkflowEffectState.Failed };
                return Completed(outcome, input, observation, null, "The original host task operation did not supply usable success.");
            }
            try
            {
                var result = PlanningFeatureContractV1.ProjectResult(input, child.Output!.Data);
                return Completed(WorkflowEffectState.Succeeded, input, observation, result, null);
            }
            catch (Exception error) when (error is ArgumentException or JsonException or InvalidOperationException or OverflowException or InvalidDataException)
            {
                // Domain projection can fail after confirmed child success. Preserve that child
                // outcome; failure of this adapter is no permission to repeat the host create.
                return Completed(WorkflowEffectState.Failed, input, observation, null,
                    "The original host result is unusable for this Planning operation.");
            }
        }
        private static ValueTask<PluginFeatureCommandStepV1> Completed(WorkflowEffectState state, PlanningInputV1 input,
            JsonElement observation, JsonElement? result, string? error) =>
            ValueTask.FromResult<PluginFeatureCommandStepV1>(new PluginFeatureCompletedV1(
                new WorkflowCommandResult(state, PlanningFeatureContractV1.Result(input, observation, result), error)));

        // A bounded, deterministic child correlation key, not a host request ID or approval.
        private static string ChildIntent(string effectId) => "planning-child-" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(effectId))).ToLowerInvariant();
    }
}
