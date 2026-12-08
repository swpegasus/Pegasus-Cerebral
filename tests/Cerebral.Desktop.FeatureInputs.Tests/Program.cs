using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Desktop.FeatureInputs.Tests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Supply the compiled fixture DLL and a NEW owned test directory.");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var exit = 1;
        app.Dispatcher.InvokeAsync(async () =>
        {
            try { await Run(Path.GetFullPath(args[0]), Path.GetFullPath(args[1])); exit = 0; }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { app.Shutdown(); }
        });
        app.Run(); return exit;
    }
    private static async Task Run(string payload, string root)
    {
        if (!File.Exists(payload) || Directory.Exists(root) || File.Exists(root) || root == Path.GetPathRoot(root))
            throw new ArgumentException("Fixture payload must exist and the explicitly owned test directory must be new.");
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
        async Task Reject(Func<Task> action, string message)
        {
            try { await action(); } catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            { checks++; return; }
            throw new Exception(message);
        }
        JsonElement Data(string value) => JsonSerializer.SerializeToElement(new { value });
        var binding = new DesktopConversationBinding("generation-a", "chat-a");
        var dispatcher = Dispatcher.CurrentDispatcher;
        DesktopPluginHostAdapter Adapter() => new(dispatcher,
            () => new(binding, "Fixture", null, null, false), () => new(binding, 0, ""),
            (_, _) => Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected)),
            (_, _) => Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected)),
            (_, _) => Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected)),
            (_, _) => Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected)), _ => { },
            pluginDataRoot: Path.Combine(root, "data"));
        var adapter = Adapter();
        var calls = new List<(string Action, string Intent, string Hash, string Generation, JsonElement Payload)>();
        var proposals = new Dictionary<string, PluginFeatureProposalV1>(StringComparer.Ordinal);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdFirst = true;
        var nextStatus = "unconfirmed";
        PluginFeatureReceiptV1 Receipt(PluginFeatureProposalV1 proposal)
        {
            var admission = nextStatus is "busy" or "unconfirmed" or "not-observed" ? null :
                new PluginFeatureAdmissionV1("rid-" + proposal.IntentKey, "run-" + proposal.IntentKey, "effect-" + proposal.IntentKey,
                    new string('a', 64), "service", "fixture.provider", "1.0.0", "provider-generation", proposal.Requirement.Operation);
            return new(1, proposal.IntentKey, proposal.ProposalSha256, nextStatus, "fixture-result", "Controlled synthetic feature observation.", admission,
                nextStatus == "succeeded" ? new(Data("typed-result"), proposal.Requirement.Operation.OutputSchemaSha256, true, true, false) : null)
            { OriginalOutcome = nextStatus switch { "succeeded" or "result-unusable" => "succeeded", "failed" => "failed", "unknown" => "unknown", _ => null } };
        }
        adapter.ConfigureFeatureBridge((requirements, _) => Task.FromResult<IReadOnlyList<LocalWorkerFeatureRequirementStatus>>(
            requirements.Select(r => new LocalWorkerFeatureRequirementStatus(r.Key, true, "available", "1.0.0", "synthetic-provider")).ToArray()),
            async (origin, operation, wire, boundary, token) =>
            {
                var intent = wire.GetProperty("intentKey").GetString()!;
                var hash = wire.GetProperty("proposalSha256").GetString()!;
                calls.Add((operation, intent, hash, origin.ChatGeneration, wire.Clone()));
                if (operation == "propose")
                {
                    var proposal = PluginFeatureContractV1.ReadProposal(wire);
                    Check(origin.CommitmentIntentKey == intent && origin.CommitmentProposalSha256 == hash,
                        "Host commits exact frozen key and digest, never a public approved flag.");
                    proposals[intent] = proposal;
                    if (holdFirst)
                    {
                        holdFirst = false; entered.TrySetResult();
                        await release.Task.WaitAsync(token);
                    }
                    boundary?.Invoke(new("synthetic-rid", "synthetic-run", "synthetic-effect"));
                }
                return Receipt(proposals[intent]);
            });
        var marker = Path.Combine(root, "entry.marker");
        var previousMarker = Environment.GetEnvironmentVariable("CEREBRAL_FEATURE_INPUT_FIXTURE_ENTRY");
        Environment.SetEnvironmentVariable("CEREBRAL_FEATURE_INPUT_FIXTURE_ENTRY", marker);
        var catalog = new DesktopPluginCatalog(Path.Combine(root, "catalog"));
        using var runtime = new DesktopPluginRuntime(catalog, adapter, dispatcher);
        try
        {
            string Package(string name, bool inputFacet)
            {
                var dir = Path.Combine(root, name); Directory.CreateDirectory(dir);
                File.Copy(payload, Path.Combine(dir, Path.GetFileName(payload)));
                var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(payload)!, "desktop-plugin.json")))!.AsObject();
                manifest["assembly"] = Path.GetFileName(payload);
                if (!inputFacet) manifest["requiredHostFacets"] = new JsonArray("plugin-feature-invocation/1");
                var path = Path.Combine(dir, "desktop-plugin.json"); File.WriteAllText(path, manifest.ToJsonString()); return path;
            }
            var missingCatalog = new DesktopPluginCatalog(Path.Combine(root, "missing-catalog"));
            missingCatalog.Install(Package("missing-facet", false)); missingCatalog.SetEnabled("feature-input.fixture", true);
            using (var missingFacet = new DesktopPluginRuntime(missingCatalog, adapter, dispatcher))
            {
                missingFacet.LoadEnabled();
                var refusal = missingFacet.Status.Single(s => s.Id == "feature-input.fixture");
                Check(!refusal.Loaded && refusal.Error?.Contains("undeclared host facet", StringComparison.Ordinal) == true && !File.Exists(marker),
                    "Raw metadata refuses the missing new facet before actual plugin entry.");
            }
            catalog.Install(Package("good", true)); catalog.SetEnabled("feature-input.fixture", true);
            using (var noBridge = new DesktopPluginRuntime(catalog, Adapter(), dispatcher))
            {
                noBridge.LoadEnabled();
                Check(!noBridge.Status.Single(s => s.Id == "feature-input.fixture").Loaded && !File.Exists(marker),
                    "Known vocabulary without an actual bridge refuses before plugin entry.");
            }
            runtime.LoadEnabled(); await runtime.FeaturePreflightSettlement.WaitAsync(TimeSpan.FromSeconds(5));
            Check(runtime.Status.Single(s => s.Id == "feature-input.fixture").Loaded && File.Exists(marker), "Actual fixture loaded after declared synthetic bridge preflight.");
            var view = (StackPanel)runtime.ComposerAccessories.Single().View;
            var host = (IDesktopFeatureInputHostV1)view.Tag;
            Check((bool)view.Resources["PrepublicationRefused"], "Early bound scope refused before declaration publication.");
            var slot = DesktopMountSlots.WorkspaceActions;
            DesktopFeatureInputStateV1 Read() => host.ReadFeatureInput(slot, "input", binding);
            DesktopHostedFeatureInputAction Display() => runtime.FeatureInputActionsFor(slot).Single();
            var eventReads = 0; var receiptReads = 0;
            host.FeatureInputChanged += (_, args) =>
            { var observed = host.ReadFeatureInput(args.Slot, args.ActionId, binding); eventReads++; if (observed.Original?.Receipt is not null) receiptReads++; };
            Check(Read().Revision == 0 && Read().Draft is null, "Dynamic declaration begins empty without a dispatch.");
            using (var args = JsonDocument.Parse("{\"value\":\"first\"}"))
                host.ReplaceFeatureInput(new(slot, "input", binding, 0, "First reviewed draft", args.RootElement));
            Check(Read().Draft!.Arguments.GetProperty("value").GetString() == "first", "Input clone survives source document disposal.");
            var stale = Display();
            host.ReplaceFeatureInput(new(slot, "input", binding, 1, "Second reviewed draft", Data("second")));
            await Reject(() => { host.ReplaceFeatureInput(new(slot, "input", binding, 1, "Stale CAS", Data("lost"))); return Task.CompletedTask; }, "Stale CAS refuses.");
            await Reject(() => runtime.CommitFeatureInputAsync(stale), "Old uncommitted display cannot commit a replacement.");
            await Reject(() => { host.ReplaceFeatureInput(new(slot, "static", binding, 0, "Cannot edit static", Data("changed"))); return Task.CompletedTask; }, "Static actions are isolated.");
            Check(runtime.FeatureActionsFor(slot).Single().Details.Contains("static", StringComparison.Ordinal), "Legacy static proposal remains unchanged.");
            Check(host.ReadFeatureInput(DesktopMountSlots.ComposerActions, "input", binding).Revision == 0, "Same local ID in another slot is independent.");
            var firstDisplay = Display();
            var pending = runtime.CommitFeatureInputAsync(firstDisplay);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var original = Read().Original!;
            host.ReplaceFeatureInput(new(slot, "input", binding, Read().Revision, "Typed while original waits", Data("third")));
            Check(Read().Original!.Proposal.ProposalSha256 == original.Proposal.ProposalSha256 &&
                Read().Original!.Proposal.Arguments.GetProperty("value").GetString() == "second", "Typing during await cannot change reserved original.");
            await Reject(() => runtime.CommitFeatureInputAsync(Display()), "Pending original blocks another dispatch.");
            release.TrySetResult(); await pending;
            Check(!Read().CanCommitDraft && !Display().CanRetryOriginal && calls.Count(c => c.Action == "propose") == 1, "Unconfirmed original blocks new intent and retry.");
            var originalHandle = Display();
            binding = new("generation-b", "chat-b"); adapter.PublishConversationChanged();
            Check(Read().Original is null && Read().Draft is null, "Unresolved original is redacted in another chat.");
            host.ReplaceFeatureInput(new(slot, "input", binding, Read().Revision, "Other chat draft", Data("other-chat")));
            Check(!Read().CanCommitDraft, "Unresolved old chat blocks a new chat dispatch without dropping its original.");
            binding = new("generation-a", "chat-a"); adapter.PublishConversationChanged();
            host.ReplaceFeatureInput(new(slot, "input", binding, Read().Revision, "Return to original chat draft", Data("third")));
            nextStatus = "not-observed";
            await runtime.InspectFeatureInputAsync(originalHandle);
            Check(!Read().CanCommitDraft && !Display().CanRetryOriginal, "Index absence after uncertainty is not a reset or replay grant.");
            nextStatus = "succeeded";
            await runtime.InspectFeatureInputAsync(originalHandle);
            Check(Read().CanCommitDraft && calls.Count(c => c.Action == "propose") == 1, "Known accepted terminal allows explicit next draft but never auto-submits.");
            var terminal = Read().Original!.Receipt!;
            nextStatus = "unconfirmed";
            await runtime.InspectFeatureInputAsync(originalHandle);
            Check(Read().Original!.Receipt!.OriginalOutcome == "succeeded" && Read().Original!.Receipt!.Output is not null,
                "Uncertain view cannot erase already-known original outcome or output.");
            binding = new("generation-b", "chat-b"); adapter.PublishConversationChanged();
            Check(Read().Draft is null && Read().Original is null, "Cross-chat reads redact both old input and result.");
            host.ReplaceFeatureInput(new(slot, "input", binding, Read().Revision, "Next explicit chat draft", Data("chat-b")));
            Check(Read().CanCommitDraft, "Terminal old chat does not permanently trap the slot.");
            var next = Display(); nextStatus = "succeeded";
            await runtime.CommitFeatureInputAsync(next);
            var newest = Read().Original!.Proposal.ProposalSha256;
            Check(newest != original.Proposal.ProposalSha256 && calls.Count(c => c.Action == "propose") == 2, "Only explicit host next commit advances intent.");
            await Reject(() => runtime.InspectFeatureInputAsync(originalHandle), "Original data requires exact current CID.");
            binding = new("generation-a-new", "chat-a"); adapter.PublishConversationChanged();
            nextStatus = "succeeded";
            var oldRead = await runtime.InspectFeatureInputAsync(originalHandle);
            await runtime.CancelFeatureInputAsync(originalHandle);
            Check(oldRead.ProposalSha256 == terminal.ProposalSha256 && calls[^1].Action == "cancel" &&
                calls[^1].Hash == original.Proposal.ProposalSha256 && calls[^1].Generation == "generation-a-new" &&
                proposals[original.Proposal.IntentKey].ExpectedChat.Generation == "generation-a", "Old committed handle uses current data binding without retagging original proposal.");
            binding = new("generation-b-new", "chat-b"); adapter.PublishConversationChanged();
            Check(Read().Original!.Proposal.ProposalSha256 == newest, "Old original observations cannot overwrite the latest original.");
            Check(eventReads > 0 && receiptReads > 0, "Current plugin view can explicitly read receipt data on notification, without polling.");
            var beforeRetirement = calls.Count;
            runtime.Disable("feature-input.fixture");
            await Reject(() => { _ = Read(); return Task.CompletedTask; }, "Retired scoped input access refuses.");
            await Reject(() => runtime.InspectFeatureInputAsync(originalHandle), "Retired handles cannot revive a generation.");
            Check(calls.Count == beforeRetirement, "Retirement refusals never route a provider operation.");
            runtime.Dispose(); await runtime.ObserveRetirementAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Console.WriteLine($"PASS {checks} feature-input checks (unshown WPF, compiled fixture, synthetic bridge; no native pipe/provider/physical-input proof).");
            Console.WriteLine("Owned test directory retained for coordinator cleanup after process exit: " + root);
        }
        finally
        {
            release.TrySetResult();
            runtime.Dispose();
            Environment.SetEnvironmentVariable("CEREBRAL_FEATURE_INPUT_FIXTURE_ENTRY", previousMarker);
        }
    }
}
