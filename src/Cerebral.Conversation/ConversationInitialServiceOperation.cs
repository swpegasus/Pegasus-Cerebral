using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Contracts;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Conversation;

/// <summary>Retained mapping data, never a provider instance or an execution grant.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InitialServiceTarget(string ProviderId, string ProviderVersion,
    string ProviderGeneration, string ProviderFingerprint, string MappingSha256,
    string CommandId, int CommandVersion, string InputSchemaSha256, string OutputSchemaSha256);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InitialServiceCommandContext(int SchemaVersion, string ExecutionShape,
    string Mode, string MainConversationId, string RootRunId, string CoordinateRequestId,
    PluginFeatureProposalV1 Proposal, InitialServiceTarget Target,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InitialTaskOperationLink? Link = null)
{
    [JsonIgnore] public string IntentKey => Proposal.IntentKey;
    [JsonIgnore] public string ProposalSha256 => Proposal.ProposalSha256;
    [JsonIgnore] public JsonElement Arguments => Proposal.Arguments;
}

public static class ConversationInitialServiceOperation
{
    public const string ExecutionShape = "service-command/1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, WriteIndented = false, MaxDepth = 24
    };

    // A discriminator only. A matching shape must still pass the complete closed parser.
    public static bool IsServiceContext(JsonElement? value) => value is { ValueKind: JsonValueKind.Object } data &&
        data.TryGetProperty("executionShape", out var shape) && shape.ValueKind == JsonValueKind.String &&
        shape.GetString() == ExecutionShape;
    public static bool IsServiceContext(WorkflowSubmission submission) =>
        IsServiceContext(submission.InitialHostOperation?.HostContext);

    public static InitialServiceCommandContext ReadContext(WorkflowSubmission submission)
    {
        if (submission.InitialHostOperation is not { SchemaVersion: 1, HostContext: { } value }) throw Invalid();
        return ReadContext(value);
    }

    public static InitialServiceCommandContext ReadContext(JsonElement value)
    {
        ConversationInitialHostOperation.ValidateServiceContextData(value);
        var context = value.Deserialize<InitialServiceCommandContext>(Json) ?? throw Invalid();
        PluginFeatureContractV1.Validate(context.Proposal);
        if (context.SchemaVersion != 1 || context.ExecutionShape != ExecutionShape ||
            context.Mode is not ("main" or "coordinator") || context.Target is not { } target ||
            context.Proposal.Requirement.ProviderRuntime != "service" ||
            context.MainConversationId != context.Proposal.ExpectedChat.ConversationId ||
            context.RootRunId != PluginFeatureInitialOperationIdentity.MainRunId(context.Proposal) ||
            context.CoordinateRequestId != PluginFeatureInitialOperationIdentity.CoordinateRequestId(context.Proposal) ||
            target.ProviderId != context.Proposal.Requirement.ProviderId ||
            string.IsNullOrWhiteSpace(target.CommandId) ||
            !target.CommandId.StartsWith(target.ProviderId + ":", StringComparison.Ordinal) ||
            target.CommandVersion is < 1 or > 65535 ||
            target.InputSchemaSha256 != context.Proposal.Requirement.Operation.InputSchemaSha256 ||
            target.OutputSchemaSha256 != context.Proposal.Requirement.Operation.OutputSchemaSha256)
            throw Invalid();
        foreach (var id in new[] { context.MainConversationId, context.RootRunId, context.CoordinateRequestId, context.IntentKey })
            Bounded(id, 128);
        Bounded(target.ProviderVersion, 160); Bounded(target.ProviderGeneration, 160); Bounded(target.CommandId, 256);
        foreach (var digest in new[] { target.ProviderFingerprint, target.MappingSha256,
                     target.InputSchemaSha256, target.OutputSchemaSha256 })
            if (digest is not { Length: 64 } || digest.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f'))) throw Invalid();
        if (context.Mode == "main")
        {
            if (context.Link is not null || value.TryGetProperty("link", out _)) throw Invalid();
        }
        else
        {
            if (context.Link is not { } link || link.AttemptId != link.TargetRunId) throw Invalid();
            foreach (var id in new[] { link.RootHostRequestId, link.RootEffectId, link.TaskId, link.AttemptId, link.TargetRunId })
                Bounded(id, 128);
        }
        return context with { Proposal = context.Proposal with { Arguments = context.Arguments.Clone() } };
    }

    public static JsonElement Freeze(InitialServiceCommandContext context)
    {
        var value = JsonSerializer.SerializeToElement(context, Json);
        _ = ReadContext(value);
        return value;
    }

    private static void Bounded(string value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(char.IsControl)) throw Invalid();
    }
    private static InvalidDataException Invalid() => new("The immutable initial service-operation context is invalid.");
}

public sealed partial class ConversationAgentHarness
{
    private sealed record InitialOperationView(string Mode, string MainConversationId, string RootRunId,
        string CoordinateRequestId, string? DomainRequestId, InitialTaskOperationLink? Link,
        InitialTaskOperationContext? Task, InitialServiceCommandContext? Service);

    private static InitialOperationView ReadInitialOperationView(WorkflowSubmission submission)
    {
        if (ConversationInitialServiceOperation.IsServiceContext(submission))
        {
            var service = ConversationInitialServiceOperation.ReadContext(submission);
            return new(service.Mode, service.MainConversationId, service.RootRunId,
                service.CoordinateRequestId, null, service.Link, null, service);
        }
        var task = ConversationInitialHostOperation.ReadContext(submission);
        return new(task.Mode, task.MainConversationId, task.RootRunId, task.CoordinateRequestId,
            task.DomainRequestId, task.Link, task, null);
    }

    private WorkflowStep CompleteInitialServiceOperation(HarnessState state,
        InitialServiceCommandContext context, WorkflowEffect effect)
    {
        if (effect.CommandId != context.Target.CommandId || effect.CommandVersion != context.Target.CommandVersion ||
            !JsonElement.DeepEquals(effect.Arguments, context.Arguments))
            throw new ArgumentException("The initial service result is not its original registered provider command.");
        // Engine retains the original InitialHost attachment across nested effects. Only
        // the final original E0 result can reach this definition continuation.
        return effect.State == WorkflowEffectState.Succeeded && effect.Result is { } data
            ? new(Element(state), new CompleteWorkflow(data.Clone()))
            : Finish(state, false, "The original service operation has a confirmed unsuccessful outcome; it was not replayed.");
    }
}
