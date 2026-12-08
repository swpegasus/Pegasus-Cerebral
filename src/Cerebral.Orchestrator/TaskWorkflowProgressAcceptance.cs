using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Cerebral.Contracts.Collaboration;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Orchestrator;

/// <summary>One fixed controlled Worker/Core/MCP session observed through the actual native panel. Never starts Main.</summary>
internal static class TaskWorkflowProgressAcceptance
{
    private const string Flag = "--check-task-workflow-progress-interface";
    private static readonly HashSet<string> ReadOperations = new(StringComparer.Ordinal)
    { "sdk.discover", "collaboration.workflow.instances", "collaboration.workflow.tasks", "collaboration.workflow.read", "collaboration.workflow.checkpoints", "collaboration.workflow.progress" };

    internal static int Run(string[] args)
    {
        if (args.Length != 6 || args[0] != Flag)
        { Console.Error.WriteLine("The progress diagnostic requires the fixed flag, Worker.Tests path/hash, Cortex fixture path/hash and scratch parent."); return 2; }
        try
        {
            if (!Path.IsPathFullyQualified(args[1]) || !Path.IsPathFullyQualified(args[3]) || !Path.IsPathFullyQualified(args[5]) ||
                !Hash(args[2]) || !Hash(args[4])) throw new ArgumentException("Explicit absolute paths and SHA-256 pins are required.");
            var workerPath = Path.GetFullPath(args[1]);
            if (Path.GetFileName(workerPath) != "Cerebral.Worker.Tests.dll") throw new InvalidDataException("The fixed Worker test assembly is required.");
            using var custody = new FileStream(workerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!Convert.ToHexString(SHA256.HashData(custody)).Equals(args[2], StringComparison.OrdinalIgnoreCase) ||
                AssemblyName.GetAssemblyName(workerPath).Name != "Cerebral.Worker.Tests") throw new InvalidDataException("Worker test artifact pin mismatch.");
            // Default LoadFrom behavior only. No resolver, dependency copying or production service discovery.
            var assembly = Assembly.LoadFrom(workerPath);
            if (assembly.GetName().Name != "Cerebral.Worker.Tests" || !Path.GetFullPath(assembly.Location).Equals(workerPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Another Worker test artifact is already loaded.");
            var type = assembly.GetType("Cerebral.Worker.Tests.TaskProgressInterfaceChecks", throwOnError: true)!;
            var signature = typeof(Func<JsonElement, Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task>);
            var method = type.GetMethod("RunWithFixtureAsync", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
                binder: null, types: [typeof(string), typeof(string), typeof(string), signature], modifiers: null);
            if (method is null || method.ReturnType != typeof(Task<int>)) throw new InvalidDataException("The fixed progress fixture signature changed.");

            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Ui.ApplyTheme(application);
            Ui.ApplyAppearanceTheme(AppearanceThemePolicy.Light);
            using var finished = new ManualResetEventSlim();
            var watchdog = new Thread(() =>
            {
                if (!finished.Wait(TimeSpan.FromSeconds(120)))
                { Console.Error.WriteLine("Controlled native progress diagnostic exceeded its 120-second deadline."); Environment.Exit(124); }
            }) { IsBackground = true, Name = "Cerebral controlled progress diagnostic deadline" };
            watchdog.Start();
            using var session = new NativeSession(application.Dispatcher, Path.GetFullPath(args[5]));
            var exit = 0;
            application.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    Func<JsonElement, Func<string, JsonElement, CancellationToken, Task<JsonElement>>, Task> observer =
                        (context, read) => application.Dispatcher.InvokeAsync(() => session.ObserveAsync(context, read)).Task.Unwrap();
                    var task = method.Invoke(null, [Path.GetFullPath(args[5]), Path.GetFullPath(args[3]), args[4], observer]) as Task<int>
                        ?? throw new InvalidDataException("The fixed progress fixture did not return Task<int>.");
                    var headlessChecks = await task;
                    session.Finish();
                    Console.WriteLine($"Controlled progress interface: {headlessChecks} actual typed-session checks; {session.Checks} native WPF panel assertions. No enrolled pipe, model, installed UI or screen/hardware verification.");
                }
                catch (Exception error) { Console.Error.WriteLine(error); exit = 1; }
                finally
                {
                    try { session.Dispose(); }
                    catch (Exception cleanup) { exit = 1; Console.Error.WriteLine("Native progress session cleanup failed: " + cleanup); }
                    finally
                    {
                        try { application.Shutdown(); }
                        catch (Exception cleanup) { exit = 1; Console.Error.WriteLine("Native progress application shutdown failed: " + cleanup); }
                    }
                }
            }));
            try { application.Run(); }
            finally { finished.Set(); }
            watchdog.Join(TimeSpan.FromSeconds(1));
            return exit;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 2; }
    }

    private static bool Hash(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    private sealed class NativeSession(Dispatcher dispatcher, string scratchParent) : IDisposable
    {
        private Window? window;
        private ScrollViewer? viewport;
        private TaskWorkflowPanel? panel;
        private bool current = true;
        private int stage;
        private CerebralTaskCoordinate? plan;
        private string? mainId, coordinatorId;
        private int reads;
        private bool disposed;
        private CommandResult? lastProgressEnvelope;
        private CerebralTaskProgressResult? lastProgress;
        private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(110));
        public int Checks { get; private set; }
        private void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException("Native progress acceptance: " + message); Checks++; }

        public async Task ObserveAsync(JsonElement context, Func<string, JsonElement, CancellationToken, Task<JsonElement>> read)
        {
            dispatcher.VerifyAccess();
            if (context.ValueKind != JsonValueKind.Object || context.GetRawText().Length > 16_384 || context.GetProperty("schemaVersion").GetInt32() != 1)
                throw new InvalidDataException("The fixed native observer context changed.");
            var name = context.GetProperty("stage").GetString();
            var names = new[] { "ready", "stale", "unavailable" };
            Check(stage < names.Length && name == names[stage], "closed stage ordering in one actual session");
            var selectedPlan = CerebralJson.Read<CerebralTaskCoordinate>(context.GetProperty("plan"));
            var main = context.GetProperty("mainConversationId").GetString()!;
            var coordinator = context.GetProperty("coordinatorRunId").GetString()!;
            Check(selectedPlan.RecordType == "task" && selectedPlan.Revision > 0 && !string.IsNullOrWhiteSpace(main) && !string.IsNullOrWhiteSpace(coordinator), "exact fixture expectations are references, not execution grants");
            if (stage == 0) { plan = selectedPlan; mainId = main; coordinatorId = coordinator; }
            Check(main == mainId && coordinator == coordinatorId && selectedPlan.Namespace == plan!.Namespace && selectedPlan.RecordId == plan.RecordId,
                "same actual owner and plan identity across stages");
            var expectedDisposition = context.GetProperty("expectedDisposition").GetString()!;
            var expectedId = context.GetProperty("expectedConfirmedRequestId").GetString()!;
            var expectedLabel = context.GetProperty("expectedConfirmedLabel").GetString()!;
            var uncertainId = context.GetProperty("expectedUncertainRequestId").GetString()!;
            var uncertainLabel = context.GetProperty("expectedUncertainLabel").GetString()!;
            Check(expectedDisposition == new[] { "progress", "stale-revision", "progress-unavailable" }[stage], "closed actual-scenario outcome expectation");

            async Task<T> Read<T>(string operation, object arguments, CancellationToken token)
            {
                if (!ReadOperations.Contains(operation)) throw new InvalidOperationException("The native observer cannot call mutation operations.");
                reads++;
                if (operation == "collaboration.workflow.progress") { lastProgressEnvelope = null; lastProgress = null; }
                var envelope = await read(operation, CerebralJson.Element(arguments), token);
                var response = CerebralJson.Read<CommandResult>(envelope);
                if (operation == "collaboration.workflow.progress")
                {
                    lastProgressEnvelope = response;
                    if (response.Success) lastProgress = CerebralJson.Read<CerebralTaskProgressResult>(response.Data);
                }
                if (!response.Success) throw new InvalidOperationException(response.Error ?? "Actual typed fixture read failed.");
                return CerebralJson.Read<T>(response.Data);
            }

            if (stage == 0)
            {
                var discovered = await Read<JsonElement>("sdk.discover", new { }, lifetime.Token);
                var ids = discovered.GetProperty("operations").EnumerateArray()
                    .Where(item => item.GetProperty("version").GetInt32() == 1).Select(item => item.GetProperty("id").GetString()).ToHashSet(StringComparer.Ordinal);
                Check(ids.Contains("collaboration.workflow.checkpoints") && ids.Contains("collaboration.workflow.progress"), "actual progress read descriptors advertised");
                panel = new TaskWorkflowPanel(token => Read<CerebralAgentInstancePage>("collaboration.workflow.instances", new { mainConversationId = main }, token),
                    (run, space, after, token) => Read<CerebralTaskPage>("collaboration.workflow.tasks", new { coordinatorRunId = run, @namespace = space, limit = 8, afterTaskId = after }, token),
                    (run, task, token) => Read<CerebralTaskRead>("collaboration.workflow.read", new { coordinatorRunId = run, task }, token),
                    (_, _) => throw new InvalidOperationException("The read-only native fixture cannot draft requests."), () => current, lifetime.Token,
                    (query, token) => Read<CerebralTaskCheckpointPage>("collaboration.workflow.checkpoints", query, token),
                    (query, token) => Read<CerebralTaskProgressResult>("collaboration.workflow.progress", query, token));
                viewport = new ScrollViewer { Content = panel, Background = Ui.Surface, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                window = new Window { Title = "Controlled task progress fixture", Width = 1100, Height = 900, Content = viewport,
                    ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = 0 };
                window.Show();
                await SelectPlanAsync(selectedPlan);
                await LoadChoicesAsync();
                var choices = Find<ComboBox>("TaskWorkflowCheckpointChoices");
                Check(!choices.IsEditable && choices.SelectedIndex == -1, "label selector has no internal-coordinate input or automatic latest choice");
                var entries = choices.Items.OfType<ComboBoxItem>().ToArray();
                Check(entries.Any(item => item.IsEnabled) && entries.Any(item => !item.IsEnabled), "actual confirmed and uncertain capture outcomes rendered");
                Check(entries.All(item => item.Tag is CerebralTaskCheckpointChoice choice && item.IsEnabled == choice.Selectable), "receipt selectability remains host-owned");
                foreach (var entry in entries)
                {
                    var choice = (CerebralTaskCheckpointChoice)entry.Tag;
                    Check(entry.Content.ToString()!.Contains(choice.Label, StringComparison.Ordinal), "actual capture label displayed");
                }
                var confirmed = entries.Single(item => ((CerebralTaskCheckpointChoice)item.Tag).RequestId == expectedId);
                var uncertain = entries.Single(item => ((CerebralTaskCheckpointChoice)item.Tag).RequestId == uncertainId);
                Check(confirmed.IsEnabled && confirmed.Content.ToString()!.Contains(expectedLabel, StringComparison.Ordinal) &&
                    !uncertain.IsEnabled && uncertain.Content.ToString()!.Contains(uncertainLabel, StringComparison.Ordinal), "fixed actual confirmed and original lost-acknowledgment labels retained");
                choices.SelectedItem = confirmed;
                await ClickAsync("TaskWorkflowCompareProgress", "TaskWorkflowCompareProgress");
                Check(lastProgress is { SnapshotComplete: true, BaselineValidatedForComparison: true, Limit: 8 } && lastProgress.Items.Count == 8 && lastProgress.Disposition == expectedDisposition &&
                    (lastProgress.NextAfterTaskId is not null) == context.GetProperty("expectedNextPage").GetBoolean(), "actual typed first-page comparison outcome");
                Check(Find<TextBlock>("TaskWorkflowProgressStatus").Text.Contains("snapshot reconstructed", StringComparison.OrdinalIgnoreCase) &&
                    Find<Button>("TaskWorkflowMoreProgress").IsEnabled, "complete reconstruction is distinct from delivered pages");
                var firstRows = Find<ListBox>("TaskWorkflowProgressRows").Items.Count;
                var pages = 0;
                while (Find<Button>("TaskWorkflowMoreProgress").IsEnabled && pages++ < 16)
                    await ClickAsync("TaskWorkflowMoreProgress", "TaskWorkflowCompareProgress");
                Check(!Find<Button>("TaskWorkflowMoreProgress").IsEnabled && Find<ListBox>("TaskWorkflowProgressRows").Items.Count > firstRows,
                    "same real snapshot continuation delivers more rows");
                var summary = Find<TextBlock>("TaskWorkflowProgressSummary").Text;
                Check(summary.Contains("Recorded managed-state groups", StringComparison.Ordinal) && summary.Contains("include optional work", StringComparison.Ordinal), "recorded optional groups clearly labelled");
                Check(summary.Contains("plan review accepted:", StringComparison.Ordinal), "authoritative required work and separate plan review rendered");
                var required = lastProgress?.Summary?.CurrentRequired;
                Check(required is not null && required.WorkTasks == context.GetProperty("expectedWorkTasks").GetInt32() &&
                    required.AcceptedWorkTasks == context.GetProperty("expectedAcceptedWorkTasks").GetInt32() &&
                    required.PlanAccepted == context.GetProperty("expectedPlanAccepted").GetBoolean() &&
                    summary.Contains($"Current required work: {required.AcceptedWorkTasks}/{required.WorkTasks} accepted", StringComparison.Ordinal) &&
                    summary.Contains($"plan review accepted: {required.PlanAccepted}", StringComparison.Ordinal), "actual required aggregate rendered without inferring plan acceptance");
                await SavePngAsync();
                // Leave the first page of a new chain for the scenario's deliberate actual namespace change.
                await ClickAsync("TaskWorkflowCompareProgress", "TaskWorkflowCompareProgress");
                Check(Find<Button>("TaskWorkflowMoreProgress").IsEnabled, "live first page retained for the actual stale-cursor stage");
            }
            else if (stage == 1)
            {
                await ClickAsync("TaskWorkflowMoreProgress", "TaskWorkflowCompareProgress");
                Check(lastProgress?.Disposition == expectedDisposition ||
                    lastProgressEnvelope is { Success: false, Error: { } error } && error.Contains(expectedDisposition, StringComparison.Ordinal), "real stale-revision response observed");
                Check(Find<TextBlock>("TaskWorkflowProgressSummary").Text.Length == 0 && Find<ListBox>("TaskWorkflowProgressRows").Items.Count == 0 &&
                    Find<TextBlock>("TaskWorkflowProgressStatus").Text.Contains("unavailable", StringComparison.OrdinalIgnoreCase), "actual stale snapshot discards the comparison chain without fallback");
                var prior = reads; current = false;
                await panel!.RefreshAsync();
                Check(reads == prior, "stale native owner cannot issue another read"); current = true;
            }
            else
            {
                await SelectPlanAsync(selectedPlan); await LoadChoicesAsync();
                var choices = Find<ComboBox>("TaskWorkflowCheckpointChoices");
                choices.SelectedItem = choices.Items.OfType<ComboBoxItem>().Single(item => item.Tag is CerebralTaskCheckpointChoice choice && choice.RequestId == expectedId && item.IsEnabled);
                await ClickAsync("TaskWorkflowCompareProgress", "TaskWorkflowCompareProgress");
                Check(lastProgress is { SnapshotComplete: false, Summary: null } && lastProgress.Disposition == expectedDisposition &&
                    lastProgress.Items.Count == 0 && lastProgress.NextAfterTaskId is null, "real missing-metadata comparison is unavailable, not a fabricated zero report");
                Check(Find<TextBlock>("TaskWorkflowProgressStatus").Text.Contains("unavailable", StringComparison.OrdinalIgnoreCase) &&
                    Find<TextBlock>("TaskWorkflowProgressSummary").Text.Length == 0 && Find<ListBox>("TaskWorkflowProgressRows").Items.Count == 0,
                    "actual unavailable comparison displays no zero summary or inferred percentage");
            }
            stage++;
        }

        private async Task SelectPlanAsync(CerebralTaskCoordinate expected)
        {
            await panel!.RefreshAsync();
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            TreeViewItem? SelectedNode() => TaskNodes(Walk(panel).OfType<TreeView>().Single()).FirstOrDefault(item => item.Tag is CerebralTaskView view && view.Task == expected);
            var pages = 0;
            while (SelectedNode() is null && pages++ < 16)
            {
                var more = Walk(panel).OfType<Button>().Single(item => Equals(item.Content, "Load more tasks"));
                if (!more.IsEnabled) break;
                more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitAsync(() => Walk(panel).OfType<Button>().Single(item => Equals(item.Content, "Refresh nested tasks")).IsEnabled);
            }
            var selected = SelectedNode() ?? throw new InvalidDataException("The actual plan did not appear in bounded task pages.");
            selected.IsSelected = true;
            await WaitAsync(() => Find<Button>("TaskWorkflowLoadCheckpoints").IsEnabled);
            Check(selected.Tag is CerebralTaskView view && view.Task == expected, "native selection exact-loads the expected plan revision");
        }
        private Task LoadChoicesAsync() => ClickAsync("TaskWorkflowLoadCheckpoints", "TaskWorkflowLoadCheckpoints");
        private async Task ClickAsync(string id, string completion)
        {
            var button = Find<Button>(id); Check(button.IsEnabled, "native action enabled: " + id);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => Find<Button>(completion).IsEnabled);
        }
        private async Task WaitAsync(Func<bool> complete)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            do { await Task.Delay(20, lifetime.Token); if (complete()) return; } while (DateTime.UtcNow < deadline);
            throw new TimeoutException("The controlled native panel did not settle within ten seconds.");
        }
        private T Find<T>(string id) where T : FrameworkElement => Walk(panel!).OfType<T>().Single(item => AutomationProperties.GetAutomationId(item) == id);
        private static IEnumerable<TreeViewItem> TaskNodes(ItemsControl parent)
        {
            foreach (var child in parent.Items.OfType<TreeViewItem>())
            {
                yield return child;
                foreach (var nested in TaskNodes(child)) yield return nested;
            }
        }
        private static IEnumerable<DependencyObject> Walk(DependencyObject root)
        {
            yield return root;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var item in Walk(VisualTreeHelper.GetChild(root, i))) yield return item;
        }
        private async Task SavePngAsync()
        {
            Find<TextBlock>("TaskWorkflowProgressSummary").BringIntoView();
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            window!.UpdateLayout();
            var child = Path.GetFullPath(Path.Combine(scratchParent, "native-progress-panel"));
            if (!child.StartsWith(Path.TrimEndingDirectorySeparator(scratchParent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The native PNG must remain below the explicit scratch parent.");
            Directory.CreateDirectory(child);
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("The native PNG child cannot be a link.");
            var file = Path.Combine(child, "panel.png");
            var width = Math.Clamp((int)Math.Ceiling(viewport!.ActualWidth), 1, 1200);
            var height = Math.Clamp((int)Math.Ceiling(viewport.ActualHeight), 1, 1000);
            var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); image.Render(viewport);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
            using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) encoder.Save(output);
            using var pin = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            Console.WriteLine(JsonSerializer.Serialize(new { fixturePng = file, sha256 = Convert.ToHexString(SHA256.HashData(pin)).ToLowerInvariant() }));
        }
        public void Finish() => Check(stage == 3, "all closed observation stages ran once in one actual session");
        public void Dispose()
        {
            if (disposed) return; disposed = true;
            current = false;
            List<Exception>? failures = null;
            try { lifetime.Cancel(); }
            catch (Exception error) { (failures ??= []).Add(error); }
            finally
            {
                try
                {
                    try { window?.Close(); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                    finally { window = null; }
                }
                finally
                {
                    try { lifetime.Dispose(); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
            }
            if (failures is not null) throw new AggregateException("Native progress fixture resources did not clean up normally.", failures);
        }
    }
}
