using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.FeatureContinuationFixture;

// The harness calls only this closed pre-existing DTO/JsonElement surface. Every NEW phase
// TypeRef belongs to this separately loaded payload, not to Worker.Tests.
public static class ContinuationFixtureMetadata
{
    public const string GoalId = "fixture.goal", PlanningId = "fixture.planning";
    public const string GoalCommand = GoalId + ":execute", PlanningCommand = PlanningId + ":execute";
    public const string OrdinaryDefinition = GoalId + ":ordinary", FeatureDefinition = GoalId + ":feature";
    public const string QuestionDefinition = GoalId + ":question";
    public const string CancellationDefinition = GoalId + ":cancel-original", CancellationCommand = GoalId + ":cancel";
    public static string AssemblyPath => typeof(ContinuationFixtureMetadata).Assembly.Location;
    private static JsonElement Parse(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
    public static JsonElement InputSchema => Parse("""{"type":"object","properties":{"mode":{"type":"string","enum":["succeeded","failed","unknown","unusable","resume-unknown","unadmitted"]},"repeat":{"type":"integer","minimum":1,"maximum":3},"mainConversationId":{"type":"string","maxLength":128}},"required":["mode","repeat"],"additionalProperties":false}""");
    public static JsonElement PlanOutput => Parse("""{"type":"object","properties":{"value":{"type":"string","minLength":1,"maxLength":40000},"calls":{"type":"integer","minimum":0,"maximum":3}},"required":["value","calls"],"additionalProperties":false}""");
    public static JsonElement CancellationInput => Parse("""{"type":"object","properties":{"sourceProfileId":{"type":"string","minLength":1,"maxLength":128}},"required":["sourceProfileId"],"additionalProperties":false}""");
    public static JsonElement GoalOutput => Parse("""{"type":"object","properties":{"completed":{"type":"boolean"},"childStatus":{"type":"string","maxLength":100}},"required":["completed","childStatus"],"additionalProperties":false}""");
    private static PluginFeatureOperationV1 Operation(string id, string contract, JsonElement output) =>
        new(id, contract, 1, PluginFeatureContractV1.ComputeSchemaSha256(InputSchema),
            PluginFeatureContractV1.ComputeSchemaSha256(output));
    public static PluginFeatureOperationV1 PlanningOperation => Operation("execute-plan", "fixture.planning-operation", PlanOutput);
    public static PluginFeatureOperationV1 GoalOperation => Operation("execute-goal", "fixture.goal-operation", GoalOutput);
    public static PluginFeatureRequirementV1 PlanningRequirement => new("planning", "service", PlanningId,
        "1.0.0", null, null, false, PlanningOperation);
    public static PluginFeatureRequirementV1 UnavailableRequirement => PlanningRequirement with
        { Key = "unavailable", Optional = true,
            Operation = PlanningOperation with { OutputSchemaSha256 = new string('0', 64) } };
    public static PluginFeatureRequirementV1 GoalRequirement => new("goal", "service", GoalId,
        "1.0.0", null, null, true, GoalOperation);
    public static PluginFeatureRequirementV1 HostRequirement => new("task-operation", "host", "cerebral.host",
        null, "1.4.0", "2.0.0", false, CerebralTaskWorkflowOperationContract.Operation);
    public static ServicePluginManifest Manifest(bool goal, bool continuationFacet = true, bool badHostSchema = false)
    {
        var host = HostRequirement;
        if (badHostSchema) host = host with { Operation = host.Operation with { OutputSchemaSha256 = new string('0', 64) } };
        return new()
        {
            SchemaVersion = 2, Id = goal ? GoalId : PlanningId, Name = "Controlled Running continuation",
            Version = "1.0.0", Assembly = Path.GetFileName(AssemblyPath),
            EntryType = goal ? typeof(GoalFixturePlugin).FullName! : typeof(PlanningFixturePlugin).FullName!,
            RequiredHostFacets = continuationFacet
                ? [PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet,
                    PluginFeatureContinuationV1.RequiredHostFacet]
                : [PluginFeatureContractV1.RequiredHostFacet, PluginFeatureWorkflowV1.RequiredHostFacet],
            Dependencies = goal ? [new() { Id = PlanningId, ExactVersion = "1.0.0" }] : [],
            FeatureRequirements = goal ? [PlanningRequirement, GoalRequirement, UnavailableRequirement] : [host]
        };
    }
    public static JsonElement Input(string mode, int repeat, string? main = null)
    {
        var node = new JsonObject { ["mode"] = mode, ["repeat"] = repeat };
        if (main is not null) node["mainConversationId"] = main;
        return JsonSerializer.SerializeToElement(node);
    }
    public static bool ProbeForgedEmission(object actualHost, WorkflowRun source, WorkflowCommandDescriptor descriptor)
    {
        var contract = actualHost.GetType().GetInterface("Cerebral.Engine.Workflows.IWorkflowCommandContinuationHost") ??
            throw new InvalidOperationException("The actual continuation host interface is absent.");
        var main = source.Submission.Input.TryGetProperty("mainConversationId", out var value) ? value.GetString()! : "untrusted";
        var proposal = PluginFeatureContractV1.CreateProposal("forged-" + source.Id,
            new(source.Id, main), PlanningRequirement, Input("succeeded", 1));
        var yielded = new WorkflowCommandYield("cerebral.plugin-feature", 1,
            PluginFeatureContractV1.Serialize(proposal), Json(new() { ["phase"] = "forged" }), 1000);
        try { contract.GetMethod("ValidateOriginal")!.Invoke(actualHost, [source, descriptor, yielded, 1]); }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException is UnauthorizedAccessException)
        { return true; }
        return false;
    }
    public static bool ProbeTransactionScope(object actualHost, WorkflowRun source, IWorkflowCommandHandler handler)
    {
        var contract = actualHost.GetType().GetInterface("Cerebral.Engine.Workflows.IWorkflowCommandContinuationHost")!;
        try
        {
            var scope = (IDisposable)contract.GetMethod("BeginCommandTurn")!.Invoke(actualHost, [source, handler, 1, false])!;
            scope.Dispose();
        }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException is InvalidOperationException)
        { return true; }
        return false;
    }
    public static JsonElement Counts(object actualHost)
    {
        object Field(string name) => actualHost.GetType().GetField(name,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(actualHost)!;
        int Count(string name) => (int)Field(name).GetType().GetProperty("Count")!.GetValue(Field(name))!;
        return Json(new() { ["bindings"] = Count("originalCommands"), ["admissions"] = Count("continuationAdmissions"),
            ["turnSlots"] = ((SemaphoreSlim)Field("commandTurnCapacity")).CurrentCount,
            ["bindingSlots"] = ((SemaphoreSlim)Field("continuationCapacity")).CurrentCount });
    }
    public static IDisposable InterceptCapture(object runtime, object actualHost, Action afterCapture)
    {
        var property = runtime.GetType().GetProperty("CommandContinuationHost") ??
            throw new InvalidOperationException("The actual runtime continuation property is absent.");
        var prior = property.GetValue(runtime);
        var proxy = System.Reflection.DispatchProxy.Create(property.PropertyType, typeof(CaptureBoundary));
        ((CaptureBoundary)proxy).Inner = actualHost;
        ((CaptureBoundary)proxy).AfterCapture = afterCapture;
        property.SetValue(runtime, proxy);
        return new Restore(() => property.SetValue(runtime, prior));
    }
    public class CaptureBoundary : System.Reflection.DispatchProxy
    {
        internal object Inner = null!;
        internal Action? AfterCapture;
        protected override object? Invoke(System.Reflection.MethodInfo? target, object?[]? args)
        {
            object? result;
            try { result = target!.Invoke(Inner, args); }
            catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
            { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
            if (target!.Name == "CaptureOriginalBinding") Interlocked.Exchange(ref AfterCapture, null)?.Invoke();
            return result;
        }
    }
    private sealed class Restore(Action action) : IDisposable
    {
        private Action? restore = action;
        public void Dispose() => Interlocked.Exchange(ref restore, null)?.Invoke();
    }
    internal static JsonElement Json(JsonObject value) => JsonSerializer.SerializeToElement(value);
    internal static void Log(IServicePluginHost host, string name, string text) =>
        File.AppendAllLines(Path.Combine(host.DataDirectory, name + ".log"), [text]);
    internal static void Receipt(IServicePluginHost host, string effect, PluginFeatureReceiptV1 receipt) =>
        File.WriteAllText(Path.Combine(host.DataDirectory, "receipt-" + effect + ".json"),
            PluginFeatureContractV1.Serialize(receipt).GetRawText());
    internal static string Mode(JsonElement args) => args.GetProperty("mode").GetString()!;
    internal static JsonElement PlanData(string value, int calls) => Json(new() { ["value"] = value, ["calls"] = calls });
}

public sealed class GoalFixturePlugin : IServicePlugin, IWorkflowModule, IServicePluginFeatureModuleV1
{
    private IServicePluginHost host = null!;
    private readonly ConcurrentDictionary<string, PluginFeatureProposalV1> originalProposals = new(StringComparer.Ordinal);
    public string Id => ContinuationFixtureMetadata.GoalId;
    public IReadOnlyList<IToolExtension> ToolExtensions => [];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => [];
    public IReadOnlyList<IWorkflowDefinition> Workflows => [new Ordinary(host), new Feature(host, originalProposals), new Question(), new CancellationDefinition()];
    public IReadOnlyList<IWorkflowCommandHandler> Commands => [new Goal(host), new CancelOriginal(host, originalProposals)];
    public IReadOnlyList<PluginFeatureDeclarationV1> Features =>
        [new(ContinuationFixtureMetadata.GoalOperation, "workflow-command", ContinuationFixtureMetadata.GoalCommand, 1)];
    public void Initialize(IServicePluginHost value)
    { host = value; File.WriteAllText(Path.Combine(host.DataDirectory, "initialized.marker"), "actual Initialize"); }
    public void Dispose() { }

    private sealed class Goal(IServicePluginHost owner) : IPluginFeatureResumableCommandV1
    {
        public WorkflowCommandDescriptor Descriptor { get; } = new(ContinuationFixtureMetadata.GoalCommand, 1,
            "Actual controlled Running Goal.", ContinuationFixtureMetadata.InputSchema,
            ContinuationFixtureMetadata.GoalOutput, ["feature.invoke"], WorkflowReplayPolicy.Never, 60);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token)
        { ContinuationFixtureMetadata.Log(owner, "legacy-execute", context.EffectId); throw new InvalidOperationException("Legacy Execute is forbidden."); }
        public ValueTask<PluginFeatureCommandStepV1> StartFeatureAsync(PluginFeatureCommandContextV1 context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ContinuationFixtureMetadata.Log(owner, "start", context.Command.EffectId);
            // No Main ID is guessed from package state or profile defaults.
            var args = ContinuationFixtureMetadata.Input(ContinuationFixtureMetadata.Mode(context.Command.Arguments),
                context.Command.Arguments.GetProperty("repeat").GetInt32());
            return ValueTask.FromResult<PluginFeatureCommandStepV1>(PluginFeatureContinuationV1.Request(context,
                "planning-" + context.Command.EffectId,
                ContinuationFixtureMetadata.Mode(context.Command.Arguments) == "unadmitted"
                    ? ContinuationFixtureMetadata.UnavailableRequirement : ContinuationFixtureMetadata.PlanningRequirement, args,
                ContinuationFixtureMetadata.Json(new() { ["phase"] = "planning" }), 2000, 1000));
        }
        public ValueTask<PluginFeatureCommandStepV1> ResumeFeatureAsync(PluginFeatureCommandResumeV1 context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); PluginFeatureContractV1.Validate(context.Child);
            ContinuationFixtureMetadata.Log(owner, "resume", context.Invocation.Command.EffectId);
            ContinuationFixtureMetadata.Receipt(owner, context.Invocation.Command.EffectId, context.Child);
            var success = context.Child.Status == "succeeded";
            var data = ContinuationFixtureMetadata.Json(new()
                { ["completed"] = success, ["childStatus"] = context.Child.Status });
            return ValueTask.FromResult<PluginFeatureCommandStepV1>(new PluginFeatureCompletedV1(
                new(success ? WorkflowEffectState.Succeeded : WorkflowEffectState.Failed, data,
                    success ? null : "Controlled original child did not provide usable success.",
                    context.Invocation.Command.EffectId)));
        }
    }

    private class Ordinary(IServicePluginHost owner) : IWorkflowDefinition
    {
        public virtual WorkflowDefinitionDescriptor Descriptor { get; } = new(
            ContinuationFixtureMetadata.OrdinaryDefinition, "1", "Ordinary real Goal command root.",
            ContinuationFixtureMetadata.InputSchema, []);
        public virtual WorkflowStep Advance(WorkflowRun run)
        {
            if (run.Signal.Kind == WorkflowSignalKind.EffectResult)
            {
                var result = run.Signal.Data.Deserialize<WorkflowCommandResult>(CerebralJson.Options)!;
                return new(run.State, new CompleteWorkflow(result.Data ?? WorkflowContract.EmptyObject,
                    result.State == WorkflowEffectState.Succeeded));
            }
            return new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(
                ContinuationFixtureMetadata.GoalCommand, 1, run.Submission.Input.Clone()));
        }
    }
    private sealed class Feature(IServicePluginHost owner,
        ConcurrentDictionary<string, PluginFeatureProposalV1> originalProposals) : Ordinary(owner), IPluginFeatureWorkflowDefinitionV1
    {
        public override WorkflowDefinitionDescriptor Descriptor { get; } = new(
            ContinuationFixtureMetadata.FeatureDefinition, "1", "Feature-admitted real Goal command root.",
            ContinuationFixtureMetadata.InputSchema, []);
        public override WorkflowStep Advance(WorkflowRun run)
        {
            var main = run.Submission.Input.GetProperty("mainConversationId").GetString()!;
            var proposal = PluginFeatureContractV1.CreateProposal("goal-" + run.Id,
                new(run.Id, main), ContinuationFixtureMetadata.GoalRequirement, run.Submission.Input);
            // Only the actual producer records this canonical intent. A profile is a locator,
            // while the later host callback still proves the loaded consumer and current Main.
            var frozen = PluginFeatureContractV1.ReadProposal(PluginFeatureContractV1.Serialize(proposal));
            lock (originalProposals)
            {
                if (originalProposals.TryGetValue(run.Submission.ProfileId, out var recorded))
                {
                    if (!JsonElement.DeepEquals(PluginFeatureContractV1.Serialize(recorded),
                            PluginFeatureContractV1.Serialize(frozen)))
                        throw new InvalidOperationException("The original producer locator is ambiguous.");
                }
                else if (originalProposals.Count >= 128 ||
                    !originalProposals.TryAdd(run.Submission.ProfileId, frozen))
                    throw new InvalidOperationException("The bounded original producer record is unavailable.");
            }
            return new(WorkflowContract.EmptyObject, PluginFeatureWorkflowV1.Request(proposal));
        }
        public WorkflowStep AdvanceFeatureResult(WorkflowRun originalSnapshot, PluginFeatureReceiptV1 originalReceipt)
        {
            PluginFeatureContractV1.Validate(originalReceipt);
            ContinuationFixtureMetadata.Receipt(owner, originalSnapshot.Id, originalReceipt);
            return new(originalSnapshot.State, new CompleteWorkflow(
                PluginFeatureContractV1.Serialize(originalReceipt), originalReceipt.Status == "succeeded"));
        }
    }
    private sealed class CancellationDefinition : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new(
            ContinuationFixtureMetadata.CancellationDefinition, "1", "Own-consumer original intent control.",
            ContinuationFixtureMetadata.CancellationInput, []);
        public WorkflowStep Advance(WorkflowRun run)
        {
            if (run.Signal.Kind == WorkflowSignalKind.EffectResult)
            {
                var result = run.Signal.Data.Deserialize<WorkflowCommandResult>(CerebralJson.Options)!;
                return new(run.State, new CompleteWorkflow(result.Data ?? WorkflowContract.EmptyObject,
                    result.State == WorkflowEffectState.Succeeded));
            }
            return new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(
                ContinuationFixtureMetadata.CancellationCommand, 1, run.Submission.Input.Clone()));
        }
    }
    private sealed class CancelOriginal(IServicePluginHost owner,
        ConcurrentDictionary<string, PluginFeatureProposalV1> originalProposals) : IPluginFeatureResumableCommandV1
    {
        public WorkflowCommandDescriptor Descriptor { get; } = new(
            ContinuationFixtureMetadata.CancellationCommand, 1, "Cancel this loaded consumer's recorded original intent.",
            ContinuationFixtureMetadata.CancellationInput, WorkflowContract.EmptyObject,
            ["feature.invoke"], WorkflowReplayPolicy.Never, 10);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token) =>
            throw new InvalidOperationException("The actual control requires the admitted Start context.");
        public async ValueTask<PluginFeatureCommandStepV1> StartFeatureAsync(
            PluginFeatureCommandContextV1 context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var locator = context.Command.Arguments.GetProperty("sourceProfileId").GetString()!;
            if (!originalProposals.TryGetValue(locator, out var original) ||
                original.ExpectedChat.ConversationId != context.ExpectedChat.ConversationId)
                throw new UnauthorizedAccessException("The same loaded producer and actual Main are required.");
            var featureHost = owner as IServicePluginFeatureHostV1 ??
                throw new NotSupportedException("The actual service feature host is unavailable.");
            var lookup = new PluginFeatureIntentLookupV1(1, original.IntentKey,
                original.ProposalSha256, context.ExpectedChat);
            var receipt = await featureHost.RequestCancellationAsync(lookup, token);
            var repeated = await featureHost.RequestCancellationAsync(lookup, token);
            PluginFeatureContractV1.Validate(receipt); PluginFeatureContractV1.Validate(repeated);
            if (!JsonElement.DeepEquals(PluginFeatureContractV1.Serialize(receipt),
                    PluginFeatureContractV1.Serialize(repeated)))
                throw new InvalidDataException("Repeated original intent control changed its receipt.");
            ContinuationFixtureMetadata.Log(owner, "cancel-control", context.Command.EffectId);
            ContinuationFixtureMetadata.Receipt(owner, "cancel-" + context.Command.RunId, repeated);
            return new PluginFeatureCompletedV1(new(WorkflowEffectState.Succeeded,
                PluginFeatureContractV1.Serialize(repeated)));
        }
        public ValueTask<PluginFeatureCommandStepV1> ResumeFeatureAsync(
            PluginFeatureCommandResumeV1 context, CancellationToken token) =>
            throw new InvalidOperationException("The own-consumer control never yields.");
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token) =>
            Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Unknown,
                Error: "The original control receipt requires exact inspection; never replay control."));
    }
    private sealed class Question : IWorkflowDefinition
    {
        public WorkflowDefinitionDescriptor Descriptor { get; } = new(ContinuationFixtureMetadata.QuestionDefinition,
            "1", "Genuine controlled question sibling.", WorkflowContract.EmptyObject, []);
        public WorkflowStep Advance(WorkflowRun run) => run.Signal.Kind == WorkflowSignalKind.Answers
            ? new(WorkflowContract.EmptyObject, new CompleteWorkflow(WorkflowContract.EmptyObject))
            : new(WorkflowContract.EmptyObject, new AskWorkflowQuestions([new("continue", "Continue the controlled queued work?", true)]));
    }
}

public sealed class PlanningFixturePlugin : IServicePlugin, IWorkflowModule, IServicePluginFeatureModuleV1
{
    private IServicePluginHost host = null!;
    public string Id => ContinuationFixtureMetadata.PlanningId;
    public IReadOnlyList<IToolExtension> ToolExtensions => [];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => [];
    public IReadOnlyList<IWorkflowDefinition> Workflows => [];
    public IReadOnlyList<IWorkflowCommandHandler> Commands => [new Planning(host)];
    public IReadOnlyList<PluginFeatureDeclarationV1> Features =>
        [new(ContinuationFixtureMetadata.PlanningOperation, "workflow-command", ContinuationFixtureMetadata.PlanningCommand, 1)];
    public void Initialize(IServicePluginHost value)
    { host = value; File.WriteAllText(Path.Combine(host.DataDirectory, "initialized.marker"), "actual Initialize"); }
    public void Dispose() { }

    private sealed class Planning(IServicePluginHost owner) : IPluginFeatureResumablePhaseReconciliationV1
    {
        public WorkflowCommandDescriptor Descriptor { get; } = new(ContinuationFixtureMetadata.PlanningCommand, 1,
            "Actual controlled Running Planning.", ContinuationFixtureMetadata.InputSchema,
            ContinuationFixtureMetadata.PlanOutput, ["feature.invoke"], WorkflowReplayPolicy.Never, 60);
        public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context, CancellationToken token)
        { ContinuationFixtureMetadata.Log(owner, "legacy-execute", context.EffectId); throw new InvalidOperationException("Legacy Execute is forbidden."); }
        public ValueTask<PluginFeatureCommandStepV1> StartFeatureAsync(PluginFeatureCommandContextV1 context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ContinuationFixtureMetadata.Log(owner, "start", context.Command.EffectId);
            var mode = ContinuationFixtureMetadata.Mode(context.Command.Arguments);
            if (mode is "failed" or "unknown" or "unusable")
            {
                var data = ContinuationFixtureMetadata.PlanData(mode == "unusable" ? new string('x', 33000) : "original", 0);
                return ValueTask.FromResult<PluginFeatureCommandStepV1>(new PluginFeatureCompletedV1(
                    new(mode == "failed" ? WorkflowEffectState.Failed :
                        mode == "unknown" ? WorkflowEffectState.Unknown : WorkflowEffectState.Succeeded,
                        data, mode == "failed" ? "Controlled original provider failure." : null, context.Command.EffectId)));
            }
            return ValueTask.FromResult<PluginFeatureCommandStepV1>(Request(context,
                context.Command.Arguments.GetProperty("repeat").GetInt32(), 0));
        }
        private static PluginFeatureYieldV1 Request(PluginFeatureCommandContextV1 invocation, int remaining, int completed) =>
            PluginFeatureContinuationV1.Request(invocation,
                "task-" + invocation.Command.EffectId + "-" + invocation.Turn,
                ContinuationFixtureMetadata.HostRequirement,
                ContinuationFixtureMetadata.Json(new() { ["action"] = "list", ["limit"] = 1 }),
                ContinuationFixtureMetadata.Json(new() { ["remaining"] = remaining, ["completed"] = completed }),
                2000, 1000);
        public ValueTask<PluginFeatureCommandStepV1> ResumeFeatureAsync(PluginFeatureCommandResumeV1 context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); PluginFeatureContractV1.Validate(context.Child);
            ContinuationFixtureMetadata.Log(owner, "resume", context.Invocation.Command.EffectId);
            ContinuationFixtureMetadata.Receipt(owner, context.Invocation.Command.EffectId, context.Child);
            if (context.Child.Status != "succeeded")
                return ValueTask.FromResult<PluginFeatureCommandStepV1>(new PluginFeatureCompletedV1(
                    new(WorkflowEffectState.Failed, Error: "The original host request did not yield usable confirmed data.")));
            if (ContinuationFixtureMetadata.Mode(context.Invocation.Command.Arguments) == "resume-unknown")
                return ValueTask.FromResult<PluginFeatureCommandStepV1>(new PluginFeatureCompletedV1(
                    new(WorkflowEffectState.Unknown, Error: "Controlled original Resume uncertainty.",
                        ProviderReceiptId: context.Invocation.Command.EffectId)));
            var remaining = context.State.GetProperty("remaining").GetInt32() - 1;
            var completed = context.State.GetProperty("completed").GetInt32() + 1;
            if (remaining > 0)
                return ValueTask.FromResult<PluginFeatureCommandStepV1>(Request(context.Invocation, remaining, completed));
            return ValueTask.FromResult<PluginFeatureCommandStepV1>(new PluginFeatureCompletedV1(
                new(WorkflowEffectState.Succeeded, ContinuationFixtureMetadata.PlanData("original", completed),
                    ProviderReceiptId: context.Invocation.Command.EffectId)));
        }
        public ValueTask<WorkflowCommandResult> ReconcileFeaturePhaseAsync(
            PluginFeatureCommandPhaseReconciliationV1 context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var effect = context.Original.Command.EffectId;
            ContinuationFixtureMetadata.Log(owner, "phase-reconcile",
                effect + ":" + context.Original.Turn + ":" + (context.Resume is null ? "start" : "resume"));
            if (context.Resume is { } resume &&
                (resume.Invocation != context.Original || resume.Invocation.Turn < 2 ||
                 resume.Child.Status != "succeeded" || resume.State.GetProperty("remaining").GetInt32() != 1))
                throw new InvalidDataException("The original phase evidence changed.");
            var confirmed = File.Exists(Path.Combine(owner.DataDirectory, "confirm-" + effect + ".marker"));
            return ValueTask.FromResult(confirmed
                ? new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    ContinuationFixtureMetadata.PlanData("confirmed", context.Resume is null ? 0 : 1),
                    ProviderReceiptId: effect)
                : new WorkflowCommandResult(WorkflowEffectState.Unknown,
                    Error: "The original controlled phase remains uncertain.", ProviderReceiptId: effect));
        }
        public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ContinuationFixtureMetadata.Log(owner, "reconcile", context.EffectId);
            return Task.FromResult(File.Exists(Path.Combine(owner.DataDirectory, "confirm-" + context.EffectId + ".marker"))
                ? new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                    ContinuationFixtureMetadata.PlanData("confirmed", 0), ProviderReceiptId: context.EffectId)
                : new WorkflowCommandResult(WorkflowEffectState.Unknown, Error: "Original controlled provider remains uncertain.",
                    ProviderReceiptId: context.EffectId));
        }
    }
}
