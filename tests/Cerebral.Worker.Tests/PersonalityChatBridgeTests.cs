using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;
using Cerebral.Core;
using Cerebral.Engine.Context;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;
using Cerebral.Worker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

/// <summary>Build the Personality service project and Worker.Tests with the same --artifacts-path.
/// The test runs in its own process. The caller removes its private parent after process exit.</summary>
internal static class PersonalityChatBridgeTests
{
    private const string Chat = "personality-chat";
    private const string Style = "pegasus.personality:style";
    private const string Modifier = "Be blunt and candid. Challenge weak assumptions and disagree when warranted; avoid automatic agreement and praise. Keep criticism specific and useful.";

    internal static async Task RunAsync(string root)
    {
        var repository = Path.Combine(root, "service-plugins");
        StageProject(repository, "pegasus.personality", "Cerebral.PersonalityServicePlugin", "1.2.3");
        StageProject(repository, "pegasus.conversation", "Cerebral.Conversation", "1.0.21");

        var state = new StateStore(Path.Combine(root, "state"));
        state.Put("settings", "host", new HostSettings
        {
            InstallationId = Guid.NewGuid().ToString("N"), Name = "Personality chat fixture",
            ModelDirectory = root, ProjectsDirectory = root, SharedDirectory = root, ToolsDirectory = root,
            LlamaServerPath = Path.Combine(root, "absent.exe"), BackgroundTasksEnabled = false,
            Workers = [], McpServers = [], Executables = []
        });
        var config = new Configuration(state);
        // Prevent first-run discovery, including installed registration or settings migration.
        config.AttachSourceRecoverySnapshot(() => state.Get<HostSettings>("settings", "host"));
        var events = new EventHub();
        using var plugins = new ServicePluginRuntime(repository, Path.Combine(root, "plugin-data"), events,
            (id, version, policy) => new ScopedPluginSettingsAccess(state, id, version, policy),
            null, WorkerHostFeatureCatalog.CreateImplemented());
        Check(plugins.Status.Count == 2 && plugins.Status.All(s => s.Loaded) &&
            plugins.Status.Any(s => s.Id == "pegasus.personality" && s.Version == "1.2.3") &&
            plugins.Status.Any(s => s.Id == "pegasus.conversation" && s.Version == "1.0.21"), "package loading");
        await using var runtime = new ModelRuntime(state, config.Get, events);
        await using var tools = new ToolDispatcher(config.Get);
        using var scheduler = new JobScheduler(state, config, new NoExecutor(), runtime, events,
            NullLogger<JobScheduler>.Instance);
        var dispatcher = new CommandDispatcher(state, config, runtime, scheduler, tools, events, servicePlugins: plugins);

        var selection = ConversationModuleSelection.Compose(plugins.WorkflowModules, plugins.PackageBindings);
        var lifecycle = new ServicePackageLifecycle(repository, plugins, events, selection.HostBuiltInPackages);
        var packages = new WorkflowPackageBindings([.. selection.Packages,
            new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion, true, [])]);
        var definition = selection.Modules.SelectMany(m => m.Workflows).Single(w =>
            w.Descriptor.Id == ConversationAgentHarness.Id && w.Descriptor.Version == ConversationAgentHarness.ContextContributionVersion);
        var provider = selection.Modules.SelectMany(m => m.Commands).OfType<IContextProviderCommandHandler>().Single();
        var host = new WorkerContextContributionHost(state, packages, plugins,
            (_, _) => definition.Descriptor.RequiredCapabilities.Concat(provider.Descriptor.RequiredCapabilities).ToArray(),
            lifecycle.AdmissionProblem, definitionDescriptor: (_, _) => definition.Descriptor);
        var receipts = new WorkflowStore(new EventJournal(Path.Combine(root, "workflow.db")));

        async Task<JsonElement> Send(string operation, object args)
        {
            var result = await dispatcher.ExecuteAsync(new(operation, CerebralJson.Element(args)));
            Check(result.Success, operation);
            return result.Data;
        }
        Task<JsonElement> Read(string chat = Chat) =>
            Send("personality.chat.get", new { schemaVersion = 1, conversationId = chat });

        async Task<JsonElement> SetStyle(JsonElement current, bool blunt)
        {
            var preset = current.GetProperty("catalog").EnumerateArray().Single(x =>
                x.GetProperty("kind").GetString() == "packaged" && x.GetProperty("id").GetString() == "succinct");
            var saved = await Send("personality.chat.save", new
            {
                schemaVersion = 1, conversationId = Chat, expectedRevision = current.GetProperty("revision"),
                enabled = true, bluntMode = blunt, catalogToken = current.GetProperty("catalogToken"),
                baseSelection = new { kind = "packaged", id = "succinct", revision = preset.GetProperty("revision"),
                    sha256 = preset.GetProperty("sha256") }
            });
            var actual = await Read();
            Check(saved.GetProperty("outcome").GetString() == "committed" &&
                JsonElement.DeepEquals(saved.GetProperty("state"), actual) &&
                actual.GetProperty("enabled").GetBoolean() && actual.GetProperty("bluntMode").GetBoolean() == blunt,
                "exact per-chat readback");
            return actual;
        }

        var main = new WorkflowSubmission("main", Chat, "lead", definition.Descriptor.Id, definition.Descriptor.Version,
            "Explain the supplied example.", null, WorkflowContract.EmptyObject, WorkflowContract.EmptyObject,
            Caller: new(EventActorKind.User, "owner"));
        async Task<WorkflowSubmission> Capture(WorkflowSubmission request, string? omission = null)
        {
            var profile = new AgentProfile { Id = request.ProfileId, Role = request.ProfileId, Revision = 1,
                WorkerId = "local", AllowedTools = [], Capabilities = [] };
            state.Put("agent", profile.Id, profile);
            var snapshot = await host.CaptureAsync(request, new(WorkerExecutionSnapshot.Version, profile, "", "",
                null, [], [], [], [], false, "private", packages.Capture(request.DefinitionId), []), default);
            var selected = snapshot.ContextContributions.Single().Selection;
            if (omission is not null)
            {
                Check(selected.Disposition == WorkflowContextDisposition.Omitted && selected.Reason == omission &&
                    selected.Request is null && selected.Payload is null, request.RequestId + " scope");
                return request;
            }
            Check(selected.Disposition == WorkflowContextDisposition.Ready, "ready selection");
            var accepted = request with { SettingsSnapshot = CerebralJson.Element(snapshot) };
            host.RecheckBeforeAccept(accepted);
            return receipts.Get(receipts.Submit(accepted).Id).Submission;
        }

        var initial = await Read();
        Check(!initial.GetProperty("enabled").GetBoolean(), "initially disabled");
        var plain = await SetStyle(initial, false);
        var plainRun = await Capture(main with { RequestId = "plain" });
        var modified = await SetStyle(plain, true);
        var pin = modified.GetProperty("bluntPin");
        Check(pin.GetProperty("id").GetString() == "blunt" && pin.GetProperty("revision").GetInt64() == 1 &&
            pin.GetProperty("sha256").GetString() == Hash(Modifier), "exact modifier");
        // Observe the original accepted selection after a change, then release that queued
        // turn. The store permits just one active submission per chat.
        var baseText = await GenerationStyle(plainRun, plain);
        Check(receipts.Cancel(plainRun.RequestId).Status == WorkflowStatus.Cancelled, "first fixture turn released");
        var modifiedRun = await Capture(main);
        await Capture(main with { RequestId = "other", ConversationId = "other" }, "disabled");
        await Capture(main with { RequestId = "coordinator", Caller = new(EventActorKind.Service, "cerebral.collaboration") }, "scope-excluded");
        await Capture(main with { RequestId = "helper", ProfileId = "helper", ParentRunId = "coordinator",
            Caller = new(EventActorKind.Service, "cerebral.coordination") }, "scope-excluded");
        await Capture(main with { RequestId = "nonlead", ProfileId = "helper" }, "scope-excluded");
        var disabled = await Send("personality.chat.save", new { schemaVersion = 1, conversationId = Chat,
            expectedRevision = modified.GetProperty("revision"), enabled = false, bluntMode = false });
        var off = await Read();
        Check(disabled.GetProperty("outcome").GetString() == "committed" &&
            !off.GetProperty("enabled").GetBoolean() && !off.GetProperty("bluntMode").GetBoolean() &&
            (!off.TryGetProperty("effectiveSource", out var stale) || stale.ValueKind == JsonValueKind.Null), "disable");
        await Capture(main with { RequestId = "disabled" }, "disabled");

        // The earlier accepted turn retains the exact modifier after disable. Drive the loaded
        // definition with synthetic history/catalog and execute the registered provider directly.
        var modifiedText = await GenerationStyle(modifiedRun, modified);
        Check(receipts.Cancel(modifiedRun.RequestId).Status == WorkflowStatus.Cancelled, "second fixture turn released");
        Check(Hash(baseText) == plain.GetProperty("baseSelection").GetProperty("sha256").GetString() &&
            modifiedText == baseText + "\n" + Modifier, "exact text and placement of modifier");
        Check(state.List<ModelRecord>("model").Count == 0 && state.List<AgentJob>("job").Count == 0, "no model or job");
        Console.WriteLine("PASS current Personality chat bridge: per-chat selection, scope exclusions, disable, immutable plain and modified generation context. No inference.");

        async Task<string> GenerationStyle(WorkflowSubmission accepted, JsonElement saved)
        {
            var restored = await host.RestoreAsync(accepted, 100, 0, default);
            var effective = saved.GetProperty("effectiveSource");
            var source = restored.Items.Single().Request!.References.Single();
            Check(source.SourceId == effective.GetProperty("sourceId").GetString() && source.ExpectedRevision == 1,
                "restored source identity");
            var run = new WorkflowRun { Id = accepted.RequestId, Submission = accepted, Status = WorkflowStatus.Running };
            var step = definition.Advance(run);
            InvokeWorkflowCommand Expect(string id) => step.Next is InvokeWorkflowCommand command && command.CommandId == id
                ? command : throw new InvalidOperationException("Expected bridge command " + id);
            void Advance(InvokeWorkflowCommand command, string effect, JsonElement data, string? receipt = null)
            {
                step = definition.Advance(run with { State = step.State, Signal = new(WorkflowSignalKind.EffectResult, data),
                    Effect = new(effect, command.CommandId, command.CommandVersion, command.Arguments,
                        WorkflowReplayPolicy.Idempotent, WorkflowEffectState.Succeeded, data, ProviderReceiptId: receipt) });
            }
            Advance(Expect("cerebral.host:history"), "history", CerebralJson.Element(new
            {
                context = new ContextWindow(100, 0, []), hasOlder = false, beforeSequence = (long?)null,
                snapshotSequence = 100L, contextContributions = restored
            }));
            var command = Expect(provider.Provider.Id);
            var request = ContextProviderNormalizer.ReadRequest(provider.Provider, command.Arguments);
            var current = await host.RestoreAsync(accepted, request.ContextRevision, request.ExclusionRevision, default);
            Check(JsonElement.DeepEquals(command.Arguments, CerebralJson.Element(current.Items.Single().Request)),
                "actual command equals accepted request after revision rebase");
            var effect = "provider-" + accepted.RequestId;
            var raw = await provider.ExecuteAsync(new(effect, accepted, command.Arguments) { RunId = accepted.RequestId }, default);
            Check(raw.State == WorkflowEffectState.Succeeded && raw.ProviderReceiptId == effect, "provider receipt");
            var normalized = ContextProviderNormalizer.Normalize(provider.Provider, request,
                ContextProviderNormalizer.ReadResolution(raw.Data!.Value), effect, effect);
            Advance(command, effect, CerebralJson.Element(normalized), effect);
            Advance(Expect("cerebral.host:catalog"), "catalog", CerebralJson.Element(new
                { tools = Array.Empty<object>(), truncated = false, helpers = Array.Empty<object>() }));
            var generate = Expect("cerebral.host:generate");
            var window = generate.Arguments.GetProperty("context").Deserialize<ContextWindow>(CerebralJson.Options)!;
            var style = window.Contributions.Single(x => x.Id == Style);
            Check(style.Owner == provider.Provider.Id && style.Requirement == ContextRequirement.Optional &&
                style.BeforeCurrentInput && style.Messages.Single().Role == "user", "optional user contribution");
            var reference = ((TextContentPart)style.Messages.Single().Content.Single()).Text;
            var body = reference[(reference.IndexOf('\n') + 1)..];
            Check(Hash(body) == effective.GetProperty("sha256").GetString(), "generation context digest");
            return body;
        }
    }

    private static void StageProject(string repository, string id, string name, string version)
    {
        // Take only matching project outputs beside this test assembly, never a caller-supplied plugin path.
        var tests = new DirectoryInfo(AppContext.BaseDirectory);
        if (tests.Parent?.Name != "Cerebral.Worker.Tests" || tests.Parent.Parent?.Name != "bin")
            throw new InvalidOperationException("Use a common isolated --artifacts-path for both builds.");
        var source = Path.Combine(tests.Parent.Parent.FullName, name, tests.Name);
        var assembly = Path.Combine(source, name + ".dll");
        var manifest = Path.Combine(source, "service-plugin.json");
        ScopedFilePolicy.RejectLinks(assembly);
        ScopedFilePolicy.RejectLinks(manifest);
        var identity = AssemblyName.GetAssemblyName(assembly);
        using var description = JsonDocument.Parse(File.ReadAllBytes(manifest));
        var info = description.RootElement;
        Check(identity.Name == name && identity.Version?.ToString(3) == version &&
            info.GetProperty("id").GetString() == id && info.GetProperty("version").GetString() == version &&
            info.GetProperty("assembly").GetString() == name + ".dll", "matching project outputs");
        var target = Directory.CreateDirectory(Path.Combine(repository, id)).FullName;
        File.Copy(assembly, Path.Combine(target, name + ".dll"));
        File.Copy(manifest, Path.Combine(target, "service-plugin.json"));
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static void Check(bool ok, string stage)
    {
        if (!ok) throw new InvalidOperationException("Personality chat bridge: " + stage);
    }
    private sealed class NoExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) =>
            throw new InvalidOperationException("Model dispatch is forbidden in this fixture.");
    }
}
