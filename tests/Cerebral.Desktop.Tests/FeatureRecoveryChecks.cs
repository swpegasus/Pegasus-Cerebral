using System.Collections;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Desktop.Tests;

// Real Catalog/Runtime and an unshown dispatcher; synthetic host receipts/boundaries only.
// Reflection avoids adding feature-SDK TypeRefs to this shared legacy fixture assembly.
internal static class FeatureRecoveryChecks
{
    private const string Id = "feature-recovery.fixture";
    internal static readonly PluginFeatureRequirementV1 Requirement = new("fixture", "service", "fixture.provider",
        null, "1.0.0", "2.0.0", false, new("observe", "fixture.observe", 1, new('a', 64), new('b', 64)));
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); checks++; }
        async Task Reject(Func<Task> action, string message)
        {
            try { await action(); }
            catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException)
            { checks++; return; }
            throw new InvalidOperationException(message);
        }
        var root = Path.Combine(Path.GetTempPath(), "Cerebral.FeatureRecovery-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
        var assembly = typeof(FeatureRecoveryFixturePlugin).Assembly;
        File.Copy(assembly.Location, Path.Combine(source, "Fixture.dll"));
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 4, ["contract"] = DesktopPluginContract.Id, ["apiVersion"] = 1,
            ["id"] = Id, ["name"] = "Recovery fixture", ["version"] = "1.0.0",
            ["description"] = "Controlled Runtime fixture; synthetic host only.",
            ["dependencies"] = new JsonArray(), ["defaultEnabled"] = false,
            ["exclusiveGroup"] = Id, ["exclusivePriority"] = 0,
            ["assembly"] = "Fixture.dll", ["entryType"] = typeof(FeatureRecoveryFixturePlugin).FullName,
            ["requiredHostFacets"] = new JsonArray("plugin-feature-invocation/1", "dependency-availability/1",
                "cerebral.desktop.text-entry-submission-lifecycle/1"),
            ["featureRequirements"] = JsonNode.Parse(PluginFeatureContractV1.Serialize(new[] { Requirement }).GetRawText())
        };
        var manifestPath = Path.Combine(source, DesktopPluginCatalog.ManifestFileName);
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var binding = new DesktopConversationBinding("fixture-view", "fixture-chat");
        var dispatcher = Dispatcher.CurrentDispatcher;
        var adapter = new DesktopPluginHostAdapter(dispatcher,
            () => new(binding, "Fixture", null, null, false), () => new(binding, 0, ""),
            (_, _) => Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected)),
            (_, _) => Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected)),
            (_, _) => Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected)),
            (_, _) => Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected)), _ => { },
            pluginDataRoot: Path.Combine(root, "data"));
        var catalog = new DesktopPluginCatalog(Path.Combine(root, "catalog"));
        var inspect = 0; var captures = 0; var routeFailures = 0; var recoveryMode = false; var fail = false;
        PluginFeatureProposalV1? observed = null;
        var entered = Signal(); var allowAck = Signal(); var acked = Signal(); var finish = Signal();
        PluginFeatureReceiptV1 Receipt(PluginFeatureProposalV1 proposal, string status, string? outcome, string? data = null)
        {
            var admission = status == "unconfirmed" ? null : new PluginFeatureAdmissionV1("rid-" + proposal.IntentKey,
                "run-" + proposal.IntentKey, "effect-" + proposal.IntentKey, new('c', 64), "service", "fixture.provider",
                "1.0.0", "fixture-provider-generation", proposal.Requirement.Operation);
            return new(1, proposal.IntentKey, proposal.ProposalSha256, status, "fixture-observation", "Synthetic host observation.",
                admission, data is null ? null : new(JsonSerializer.SerializeToElement(new { value = data }),
                    proposal.Requirement.Operation.OutputSchemaSha256, true, true, false)) { OriginalOutcome = outcome };
        }
        adapter.ConfigureFeatureBridge((requirements, _) => Task.FromResult<IReadOnlyList<LocalWorkerFeatureRequirementStatus>>(
            requirements.Select(r => new LocalWorkerFeatureRequirementStatus(r.Key, true, "available", "1.0.0", "fixture")).ToArray()),
            (_, action, _, _, _) =>
            {
                if (action != "inspect" || observed is null) throw new InvalidOperationException("Unexpected legacy route.");
                var result = (++inspect) switch
                {
                    1 => Receipt(observed, "receipt-unavailable", "succeeded"),
                    2 => Receipt(observed, "succeeded", "succeeded", "complete"),
                    3 => Receipt(observed, "unconfirmed", null),
                    _ => Receipt(observed, "succeeded", "succeeded", "contradiction")
                };
                return Task.FromResult(result);
            });
        using var runtime = new DesktopPluginRuntime(catalog, adapter, dispatcher);
        using var otherRuntime = new DesktopPluginRuntime(new DesktopPluginCatalog(Path.Combine(root, "other")), adapter, dispatcher);
        adapter.ConfigureFeatureRecovery(async (capture, boundary, token) =>
        {
            captures++; runtime.RequireFeatureCaptureOwnership(capture);
            if (!recoveryMode)
            {
                Check(capture.Declaration.Slot == DesktopMountSlots.WorkspaceActions && capture.Declaration.InputRevision is null,
                    "Static capture binds its real frozen declaration and static revision.");
                var wrongOwner = false;
                try { otherRuntime.RequireFeatureCaptureOwnership(capture); }
                catch (InvalidOperationException) { wrongOwner = true; }
                Check(wrongOwner, "A different actual Runtime cannot adopt this capture.");
                observed = capture.Proposal; capture.MarkProposeAttempted();
                boundary?.Invoke(new("rid-" + observed.IntentKey, "run-" + observed.IntentKey, "effect-" + observed.IntentKey));
                return Receipt(observed, "unknown", "unknown");
            }
            if (fail) { routeFailures++; throw new IOException("Controlled pre-send fixture failure."); }
            entered.TrySetResult(); await allowAck.Task.WaitAsync(token);
            capture.MarkProposeAttempted();
            var original = capture.Proposal;
            boundary?.Invoke(new("rid-" + original.IntentKey, "run-" + original.IntentKey, "effect-" + original.IntentKey));
            acked.TrySetResult(); await finish.Task.WaitAsync(token); // Synthetic post-ACK observer suspension.
            return Receipt(original, "succeeded", "succeeded", "recovered");
        });
        Exception? scenarioFailure = null;
        try
        {
            catalog.Install(manifestPath); catalog.SetEnabled(Id, true); runtime.LoadEnabled();
            await runtime.FeaturePreflightSettlement.WaitAsync(TimeSpan.FromSeconds(5));
            Check(runtime.Status.Single(x => x.Id == Id).Loaded, "Actual fixture package loads through Catalog and Runtime.");
            var display = runtime.FeatureActionsFor(DesktopMountSlots.WorkspaceActions).Single(x => x.Id == "resolve");
            var template = display.Template;
            var owner = Property(template, "Owner");
            var plugin = Property(owner, "Plugin");
            var originalRoles = (string[])Property(plugin, "OriginalRoles");
            originalRoles[0] = "assistant";
            var action = Property(template, "Action");
            var frozenDescriptor = (DesktopMountDescriptor)Property(action, "Descriptor");
            var mounts = (IEnumerable)Property(owner, "Mounts");
            var published = mounts.Cast<object>().Single(x => ReferenceEquals(Property(x, "Value"), template));
            Check(ReferenceEquals(frozenDescriptor, Property(published, "Descriptor")) &&
                frozenDescriptor.Applicability.MessageRoles.Single() == "user" && !ReferenceEquals(frozenDescriptor.Applicability.MessageRoles, originalRoles),
                "Static semantics use the actual published detached descriptor despite a plugin-retained array edit.");
            var unknown = await Commit(runtime, display);
            Check(unknown.OriginalOutcome == "unknown", "First synthetic admitted Unknown remains unresolved.");
            var known = await Commit(runtime, display);
            Check(known.OriginalOutcome == "succeeded" && known.Output is null, "Same-original Inspect resolves Unknown to a recorded known outcome.");
            var usable = await Commit(runtime, display);
            Check(usable.Output?.Data.GetProperty("value").GetString() == "complete", "Known unavailable result gains matching actual usable output.");
            var preserved = await Commit(runtime, display);
            Check(preserved.Output?.Data.GetProperty("value").GetString() == "complete" && captures == 1,
                "Unresolved read preserves known output without another capture or Propose.");
            await Reject(() => Commit(runtime, display), "Contradictory same-original typed output must refuse.");

            var next = runtime.FeatureActionsFor(DesktopMountSlots.WorkspaceActions).Single(x => x.Id == "recover");
            var nextTemplate = next.Template;
            var factory = typeof(DesktopPluginRuntime).GetMethod("CaptureStatic", Private)!;
            // Read the actual host factory's immutable declaration; do not inject an owner or capture.
            var captured = (DesktopHostedFeatureCapture)factory.Invoke(runtime, new object?[] { nextTemplate, next, next.Proposal!, true, null })!;
            var proposal = captured.Proposal; var declaration = captured.Declaration;
            var row = new LocalWorkerFeatureRowV1(1, new('d', 64), "captured-only", 0, null, null, null);
            var entry = new LocalWorkerFeatureCapturedEntryV1(Id, binding.SessionId!, proposal.IntentKey, proposal.ProposalSha256,
                new('e', 64), declaration, new(Id, captured.Origin.Version, captured.Origin.Generation,
                    captured.Origin.Fingerprint, binding.Generation, 1));
            var saved = new LocalWorkerFeatureCaptureReadResultV1(1, "intent", "retained", row, entry,
                LocalWorkerFeatureRecoveryProtocol.EncodeCanonicalBase64Url(captured.GetCanonicalProposalBytes()), null);
            var wire = JsonSerializer.SerializeToElement(saved, CerebralJson.Options);
            var lockPath = Path.Combine(catalog.RootDirectory, ".settings", ".catalog-publication.lock");
            recoveryMode = true;
            var originalBefore = Field(nextTemplate, "Original");
            var busy = false; var callsBeforeBusy = captures;
            using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try { await Recommit(runtime, proposal, declaration, wire, binding); }
                catch (IOException) { busy = true; }
            }
            Check(busy && callsBeforeBusy == captures && ReferenceEquals(originalBefore, Field(nextTemplate, "Original")),
                "Public-entry Busy leaves Original untouched (does not isolate the later final-acquisition interval).");
            var pending = Recommit(runtime, proposal, declaration, wire, binding);
            Exception? observerFailure = null;
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!WriterAvailable(lockPath), "Actual independent publication reader is held before synthetic ACK.");
                allowAck.TrySetResult(); await acked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!pending.IsCompleted && WriterAvailable(lockPath), "Actual ACK callback releases reader while post-ACK observer is still suspended.");
            }
            catch (Exception error) { observerFailure = error; throw; }
            finally
            {
                allowAck.TrySetResult(); finish.TrySetResult();
                try { await pending; }
                catch when (observerFailure is not null) { /* Keep the behavior failure primary; the task was observed. */ }
            }
            fail = true;
            await Reject(() => Recommit(runtime, proposal, declaration, wire, binding), "Controlled route failure must stay deferred.");
            Check(routeFailures == 1 && WriterAvailable(lockPath), "Actual controlled route failure cleanup releases the independent reader.");
            return checks;
        }
        catch (Exception error) { scenarioFailure = error; throw; }
        finally
        {
            allowAck.TrySetResult(); finish.TrySetResult(); runtime.Dispose();
            try { await runtime.ObserveRetirementAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch when (scenarioFailure is not null) { /* Do not replace the original failed assertion with cleanup. */ }
            // Files intentionally remain task-owned: no collectible unload or physical UI claim.
            Console.WriteLine("Retained owned recovery fixture: " + root);
        }
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static object Property(object target, string name) => target.GetType().GetProperty(name,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target)!;
    private static object? Field(object target, string name) => target.GetType().GetField(name,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target);
    private static bool WriterAvailable(string path)
    {
        try { using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
        catch (IOException) { return false; }
    }
    private static async Task<PluginFeatureReceiptV1> InvokeReceipt(DesktopPluginRuntime runtime, string method, params object?[] arguments)
    {
        Task task;
        try { task = (Task)typeof(DesktopPluginRuntime).GetMethod(method)!.Invoke(runtime, arguments)!; }
        catch (TargetInvocationException error) when (error.InnerException is { } inner)
        { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw(); throw; }
        await task;
        return PluginFeatureContractV1.ReadReceipt(JsonSerializer.SerializeToElement(Property(task, "Result"), CerebralJson.Options));
    }
    private static Task<PluginFeatureReceiptV1> Commit(DesktopPluginRuntime runtime, DesktopHostedFeatureAction action) =>
        InvokeReceipt(runtime, "CommitFeatureActionAsync", action, CancellationToken.None);
    private static Task<PluginFeatureReceiptV1> Recommit(DesktopPluginRuntime runtime, PluginFeatureProposalV1 proposal,
        LocalWorkerFeatureDeclarationV1 declaration, JsonElement saved, DesktopConversationBinding binding) =>
        InvokeReceipt(runtime, "RecommitRecoveredFeatureAsync", Id, proposal, declaration, saved, binding, CancellationToken.None);
}

// Loaded from the real copied test assembly. String-based SDK construction preserves its
// existing raw metadata surface, so unrelated legacy fixture manifests need no new facets.
public sealed class FeatureRecoveryFixturePlugin : DesktopPluginBase, IDesktopMountPlugin
{
    public string[] OriginalRoles { get; } = ["user"];
    public IReadOnlyList<IDesktopMountContribution> MountContributions { get; private set; } = [];
    public override void Initialize(IDesktopPluginHost host)
    {
        base.Initialize(host);
        var sdk = typeof(DesktopPluginBase).Assembly;
        var requirementType = sdk.GetType("Cerebral.Desktop.Plugins.DesktopPluginFeatureRequirementV1", true)!;
        var requirement = JsonSerializer.Deserialize(PluginFeatureContractV1.Serialize(FeatureRecoveryChecks.Requirement).GetRawText(),
            requirementType, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var actionType = sdk.GetType("Cerebral.Desktop.Plugins.DesktopMountFeatureAction", true)!;
        MountContributions = new[] { "resolve", "recover" }.Select(id =>
        {
            var descriptor = new DesktopMountDescriptor(id, DesktopMountSlots.WorkspaceActions)
                { Applicability = new() { MessageRoles = OriginalRoles } };
            return (IDesktopMountContribution)Activator.CreateInstance(actionType, descriptor, "Fixture " + id,
                "Explicit fixture " + id, "fixture-" + id, requirement, JsonSerializer.SerializeToElement(new { value = id }), null)!;
        }).ToArray();
    }
}
