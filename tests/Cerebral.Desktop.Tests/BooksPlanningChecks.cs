#if CEREBRAL_BOOKS
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Desktop.Tests;

/// <summary>Authored synthetic checks: new scratch Books state and unshown native views with
/// fake host receipts. No installed composition, real Coordinator, model or visible UI claim.</summary>
internal static class BooksPlanningChecks
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static int Run(string serviceAssemblyPath, string desktopAssemblyPath)
    {
        var checks = 0;
        void Check(bool condition, string label)
        { if (!condition) throw new InvalidOperationException(label); checks++; }
        var scratch = Path.Combine(Path.GetTempPath(), "Cerebral-BooksPlanning-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var resolver = new AssemblyDependencyResolver(Path.GetFullPath(serviceAssemblyPath));
        Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
        { var path = resolver.ResolveAssemblyToPath(name); return path is null ? null : context.LoadFromAssemblyPath(path); }
        IntPtr Native(Assembly assembly, string name)
        { var path = resolver.ResolveUnmanagedDllToPath(name); return path is null ? IntPtr.Zero : System.Runtime.InteropServices.NativeLibrary.Load(path); }
        AssemblyLoadContext.Default.Resolving += Resolve;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += Native;
        try
        {
            var serviceAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(serviceAssemblyPath));
            var libraryType = serviceAssembly.GetType("Cerebral.Books.BookLibrary", throwOnError: true)!;
            var library = Activator.CreateInstance(libraryType, scratch)!;
            object? Call(string method, params object?[] arguments) => Invoke(library, method, arguments);
            JsonElement Wire(object? value) => JsonSerializer.SerializeToElement(value, Json);
            var book = Wire(Call("Create", "Synthetic planning book", null, null, null));
            var bookId = book.GetProperty("id").GetString()!;
            var chapter = Wire(Call("PlanChapter", bookId, 1, "A saved chapter", "An agreed purpose.", 1000,
                new (string Title, string Purpose, int? Words)[] { ("Arrival", "Discover a clue.", null), ("Decision", "Choose a response.", null) }));
            var chapterId = chapter.GetProperty("chapterId").GetInt64();
            object?[] ContextArgs(long? selected = null, long? revision = null, string? digest = null, int maximum = 12288) =>
                [bookId, selected, revision, digest, maximum];
            var context = Wire(Call("PrepareTaskPlanningContext", ContextArgs(chapterId)));
            var revision = context.GetProperty("chapterRevision").GetInt64();
            var digest = context.GetProperty("snapshotSha256").GetString()!;
            Check(context.GetProperty("schemaVersion").GetInt32() == 1 && context.GetProperty("bookId").GetString() == bookId &&
                context.GetProperty("snapshot").GetProperty("chapters")[0][0].GetInt64() == chapterId,
                "Preparation returns the exact book and selected saved chapter.");
            Check(context.GetProperty("utf8Bytes").GetInt32() == JsonSerializer.SerializeToUtf8Bytes(context, Json).Length &&
                context.GetProperty("utf8Bytes").GetInt32() <= 12288,
                "The complete context has an actual bounded serialized byte count.");
            Check(context.GetProperty("acceptanceCriteria").GetString()!.Contains("Draft:", StringComparison.Ordinal) &&
                context.GetProperty("acceptanceCriteria").GetString()!.Contains("Review:", StringComparison.Ordinal) &&
                context.GetProperty("acceptanceCriteria").GetString()!.Contains("Export:", StringComparison.Ordinal),
                "Draft, review and export have separate measurable criteria.");
            var database = book.GetProperty("databasePath").GetString()!;
            var databaseBefore = ReadOwnedMainDatabase(scratch, bookId, database);
            _ = Call("PrepareTaskPlanningContext", ContextArgs(chapterId, revision, digest));
            Check(databaseBefore.SequenceEqual(ReadOwnedMainDatabase(scratch, bookId, database)),
                "A planning read leaves the measured main Books database file bytes unchanged.");
            Reject(() => Call("PrepareTaskPlanningContext", ContextArgs(chapterId, revision + 1)), "A different expected chapter revision is rejected.");
            Reject(() => Call("PrepareTaskPlanningContext", ContextArgs(chapterId, revision, new string('0', 64))), "A different snapshot is rejected.");
            Reject(() => Call("PrepareTaskPlanningContext", ContextArgs(chapterId, maximum: 2048)), "An oversized complete snapshot is refused rather than clipped.");
            Reject(() => Call("PrepareTaskPlanningContext", ContextArgs(chapterId, maximum: 16385)), "A caller cannot expand the context bound.");
            var other = Wire(Call("Create", "Other synthetic book", null, null, null)).GetProperty("id").GetString()!;
            Reject(() => Call("PrepareTaskPlanningContext", other, chapterId, null, null, 12288), "A chapter from another book is rejected.");
            var sceneId = chapter.GetProperty("scenes")[0].GetProperty("id").GetInt64();
            _ = Call("CommitWorkflowPassage", bookId, chapterId, sceneId, revision, "planning-fixture-write",
                "A careful traveller reached the quiet station and found a folded map beneath the empty bench. She checked its markings before choosing the path beside the river.",
                false, null, 25, 1000, null);
            Reject(() => Call("PrepareTaskPlanningContext", ContextArgs(chapterId, revision, digest)), "An actual synthetic manuscript edit invalidates the earlier chapter preparation.");
            context = Wire(Call("PrepareTaskPlanningContext", ContextArgs(chapterId)));
            Check(!context.GetRawText().Contains("careful traveller", StringComparison.Ordinal) &&
                !context.GetRawText().Contains(JsonSerializer.Serialize(database).Trim('"'), StringComparison.Ordinal),
                "Planning exports references and measured counts without manuscript prose or database paths.");

            CheckBooksManifest(desktopAssemblyPath, scratch, Check);
            var desktop = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(desktopAssemblyPath));
            var pluginType = desktop.GetType("Cerebral.BookPlugin.BookPlugin", throwOnError: true)!;
            using var plugin = (IDesktopPlugin)Activator.CreateInstance(pluginType)!;
            var host = new InputHost { Reply = context };
            plugin.Initialize(host);
            var action = ((IDesktopMountPlugin)plugin).MountContributions.OfType<DesktopMountFeatureInputAction>().Single();
            Check(action.Requirement.Optional && action.Requirement.ProviderId == "pegasus.planning" &&
                action.Requirement.ExactVersion == "0.1.0" && action.Requirement.Operation.Version == 1,
                "The native action declares the existing optional, exact versioned Planning provider.");
            var view = View(plugin, bookId, chapterId);
            using var ownedView = (IDisposable)view;
            Check(host.Dispatches == 0 && host.Replacements == 0, "Constructing the editable view neither stages nor commits work.");
            Field(view, "PegasusBooks.PlanTitle").Text = "Author-edited chapter task";
            Field(view, "PegasusBooks.PlanContent").Text = "Continue this agreed scope.";
            Field(view, "PegasusBooks.PlanCriteria").Text = "Report saved revisions, review findings and the requested export receipt.";
            Prepare(view);
            Check(host.Replacements == 1 && host.Dispatches == 0 &&
                host.Draft!.Arguments.GetProperty("title").GetString() == "Author-edited chapter task" &&
                host.Draft.Arguments.GetProperty("content").GetString()!.Contains(context.GetProperty("snapshotSha256").GetString()!, StringComparison.Ordinal),
                "Preparing preserves editable author inputs and exact saved references, without commitment.");
            Check(host.Operations.All(operation => operation == "books.planning.context.v1"),
                "Preparing calls no global settings, checklist, profile, workflow or scheduler mutation.");
            host.CommitForFixture(action.Requirement);
            Check(host.Dispatches == 1 && host.Original is { Pending: true }, "Only the fixture's explicit host commitment creates its synthetic pending original.");
            var original = host.Original;
            Prepare(view);
            Check(host.Dispatches == 1 && host.Replacements == 1 && ReferenceEquals(original, host.Original),
                "A lost commitment reply retains the same original; preparation cannot replay or replace it.");
            Check(!Button(view).IsEnabled, "An unresolved original disables new preparation.");
            host.ChangeChat();
            Prepare(view);
            Check(host.Replacements == 1 && host.Dispatches == 1, "A stale chat binding cannot stage or commit Books work.");


            RunOnDispatcher(async () =>
            {
                Check(System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.STA &&
                    System.Threading.SynchronizationContext.Current is DispatcherSynchronizationContext,
                    "Delayed-read checks run on the STA dispatcher context.");
                using var closedPlugin = (IDesktopPlugin)Activator.CreateInstance(pluginType)!;
                var closedHost = new InputHost { Reply = context };
                closedPlugin.Initialize(closedHost);
                var closedView = await ViewAsync(closedPlugin, bookId, chapterId);
                using var viewLifetime = (IDisposable)closedView;
                var binding = closedHost.Binding;
                var gate = closedHost.DelayNextFreshnessRead();
                Task? preparing = null;
                try
                {
                    preparing = BeginPrepare(closedView);
                    await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(!preparing.IsCompleted, "The real freshness dependency is pending before disposal.");
                    viewLifetime.Dispose();
                    Check(closedHost.Binding == binding, "View disposal leaves the same chat binding in place for the regression.");
                    gate.Complete(context);
                    await preparing.WaitAsync(TimeSpan.FromSeconds(5));
                    await gate.Settled.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(closedHost.Replacements == 0 && closedHost.Draft is null && closedHost.Dispatches == 0,
                        "A disposed view cannot stage after its actual delayed freshness reply completes.");
                    Check(System.Threading.SynchronizationContext.Current is DispatcherSynchronizationContext,
                        "The delayed disposal continuation returns to the STA dispatcher.");
                }
                finally
                {
                    closedHost.CancelFreshnessRead(gate);
                    try { if (preparing is not null) await preparing; }
                    finally { await gate.Settled; }
                }
            });
            RunOnDispatcher(async () =>
            {
                using var racingPlugin = (IDesktopPlugin)Activator.CreateInstance(pluginType)!;
                var racingHost = new InputHost { Reply = context };
                racingPlugin.Initialize(racingHost);
                var viewA = await ViewAsync(racingPlugin, bookId, chapterId);
                using var lifetimeA = (IDisposable)viewA;
                var viewB = await ViewAsync(racingPlugin, bookId, chapterId);
                using var lifetimeB = (IDisposable)viewB;
                Field(viewA, "PegasusBooks.PlanTitle").Text = "Delayed draft A";
                Field(viewB, "PegasusBooks.PlanTitle").Text = "Newer draft B";
                var gate = racingHost.DelayNextFreshnessRead();
                Task? preparingA = null, preparingB = null;
                try
                {
                    preparingA = BeginPrepare(viewA);
                    await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(!preparingA.IsCompleted, "Draft A is awaiting an actual freshness reply.");
                    preparingB = BeginPrepare(viewB);
                    await preparingB.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(racingHost.Replacements == 1 &&
                        racingHost.Draft!.Arguments.GetProperty("title").GetString() == "Newer draft B",
                        "The second view stages B while A is still awaiting its domain read.");
                    var revisionB = racingHost.Draft!.Revision;
                    var bytesB = JsonSerializer.SerializeToUtf8Bytes(racingHost.Draft, Json);
                    gate.Complete(context);
                    await preparingA.WaitAsync(TimeSpan.FromSeconds(5));
                    await gate.Settled.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(racingHost.Replacements == 1 && racingHost.Draft.Revision == revisionB &&
                        bytesB.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(racingHost.Draft, Json)),
                        "Late A preserves the exact newer B draft bytes and shared input revision.");
                    Check(Text(viewA).Contains("changed", StringComparison.OrdinalIgnoreCase) &&
                        racingHost.Dispatches == 0 && racingHost.Original is null,
                        "Late A reports a changed shared draft without committing or inventing an original.");
                    Check(System.Threading.SynchronizationContext.Current is DispatcherSynchronizationContext,
                        "The shared-draft race settles on the STA dispatcher.");
                }
                finally
                {
                    racingHost.CancelFreshnessRead(gate);
                    try { await Task.WhenAll(new[] { preparingA ?? Task.CompletedTask, preparingB ?? Task.CompletedTask }); }
                    finally { await gate.Settled; }
                }
            });

            foreach (var reason in new[] { "Planning provider is missing.", "Planning provider version is incompatible." })
            {
                using var optional = (IDesktopPlugin)Activator.CreateInstance(pluginType)!;
                var unavailable = new InputHost { Reply = context, Available = false, Reason = reason };
                optional.Initialize(unavailable);
                var unavailableView = View(optional, bookId, chapterId);
                using var viewLifetime = (IDisposable)unavailableView;
                Prepare(unavailableView);
                Check(unavailable.Dispatches == 0 && unavailable.Draft is not null && optional.Panels.Count > 0 &&
                    Text(unavailableView).Contains(reason, StringComparison.Ordinal),
                    "An unavailable optional provider keeps baseline Books and reports why commitment is disabled.");
            }
            using (var baseline = (IDesktopPlugin)Activator.CreateInstance(pluginType)!)
            {
                baseline.Initialize(new BaseHost { Reply = context });
                var baselineView = View(baseline, bookId, chapterId);
                using var viewLifetime = (IDisposable)baselineView;
                Check(!Button(baselineView).IsEnabled && baseline.Panels.Count > 0, "A host without input preparation leaves baseline Books available.");
            }
            using (var wrong = (IDesktopPlugin)Activator.CreateInstance(pluginType)!)
            {
                var wrongHost = new InputHost { Reply = context };
                wrong.Initialize(wrongHost);
                Reject(() => View(wrong, other, chapterId), "A native reply from the wrong book is rejected.");
                var node = System.Text.Json.Nodes.JsonNode.Parse(context.GetRawText())!;
                node["chapterRevision"] = context.GetProperty("chapterRevision").GetInt64() + 1;
                wrongHost.Reply = JsonSerializer.SerializeToElement(node);
                Reject(() => View(wrong, bookId, chapterId), "A native reply with a mismatched saved chapter revision is rejected.");
                var understated = System.Text.Json.Nodes.JsonNode.Parse(context.GetRawText())!;
                understated["utf8Bytes"] = 1;
                wrongHost.Reply = JsonSerializer.SerializeToElement(understated, Json);
                Reject(() => View(wrong, bookId, chapterId), "A legal but understated envelope byte count is rejected.");
                var oversized = System.Text.Json.Nodes.JsonNode.Parse(context.GetRawText())!;
                oversized["content"] = "";
                oversized["utf8Bytes"] = 12288;
                var fixedBytes = JsonSerializer.SerializeToUtf8Bytes(oversized, Json).Length;
                oversized["content"] = new string('x', 12288 + 256 - fixedBytes);
                wrongHost.Reply = JsonSerializer.SerializeToElement(oversized, Json);
                var actualBytes = JsonSerializer.SerializeToUtf8Bytes(wrongHost.Reply, Json).Length;
                Check(actualBytes > 12288 && actualBytes <= 16384,
                    "The overflow fixture is above the requested 12KiB bound but inside the absolute 16KiB input guard.");
                Reject(() => View(wrong, bookId, chapterId),
                    "An actual requested-bound overflow cannot pass with a claimed legal byte count.");
            }
            return checks;

            void Reject(Action action, string label)
            {
                var rejected = false;
                try { action(); } catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
                { rejected = true; }
                Check(rejected, label);
            }
        }
        finally
        {
            var sqlite = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(assembly => assembly.GetName().Name == "Microsoft.Data.Sqlite");
            sqlite?.GetType("Microsoft.Data.Sqlite.SqliteConnection")?.GetMethod("ClearAllPools", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
            AssemblyLoadContext.Default.Resolving -= Resolve;
            AssemblyLoadContext.Default.ResolvingUnmanagedDll -= Native;
            // Never recurse outside this uniquely allocated test-owned scratch root.
            var resolved = Path.GetFullPath(scratch);
            if (Path.GetDirectoryName(resolved) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
                Path.GetFileName(resolved).StartsWith("Cerebral-BooksPlanning-", StringComparison.Ordinal))
                Directory.Delete(resolved, recursive: true);
        }
    }
    // Direct plugin construction bypasses raw package admission. Exercise the producer's
    // public manifest boundary against the actual adjacent manifest before loading the plugin.
    private static void CheckBooksManifest(string desktopAssemblyPath, string scratch, Action<bool, string> check)
    {
        var assemblyPath = Path.GetFullPath(desktopAssemblyPath);
        var manifestPath = Path.Combine(Path.GetDirectoryName(assemblyPath)!, "desktop-plugin.json");
        var identity = Cerebral.Core.NativeDesktopPluginPackage.InspectWithHostFacetRequirements(manifestPath);
        check(identity.SchemaVersion == 4 && identity.Id == "pegasus.books" && identity.Version == "1.12.0" &&
            identity.Assembly == "Cerebral.BookPlugin.dll" && identity.EntryType == "Cerebral.BookPlugin.BookPlugin" &&
            string.Equals(identity.AssemblyPath, assemblyPath, StringComparison.OrdinalIgnoreCase),
            "The actual adjacent Books manifest passes public schema-four admission and binds the supplied native DLL.");
        check(identity.Dependencies.Count == 0 && identity.DefaultEnabled && identity.ExclusiveGroup == "pegasus.books" &&
            identity.ExclusivePriority == 0,
            "Books explicitly declares empty native dependencies, legacy bundled enable default and its approved own-ID group at priority zero.");
        check(identity.RequiredHostFacets is { Count: 2 } facets && facets.ToHashSet(StringComparer.Ordinal)
            .SetEquals(["plugin-feature-invocation/1", "plugin-feature-input-snapshots/1"]),
            "The admitted manifest retains both required feature host facets.");
        var requirements = identity.FeatureRequirements;
        check(requirements is { Count: 1 } && requirements[0].Key == "create-plan" &&
            requirements[0].ProviderRuntime == "service" && requirements[0].ProviderId == "pegasus.planning" &&
            requirements[0].ExactVersion == "0.1.0" && requirements[0].MinimumVersion is null &&
            requirements[0].MaximumVersionExclusive is null && requirements[0].Optional &&
            requirements[0].Operation.Id == "create-plan" && requirements[0].Operation.ContractId == "pegasus.planning.create-plan" &&
            requirements[0].Operation.Version == 1 &&
            requirements[0].Operation.InputSchemaSha256 == "102834c4562017da9c04d48533f5b1f08bf7da1c00872b35ea4538b87cd82313" &&
            requirements[0].Operation.OutputSchemaSha256 == "cf9bc766b7104caac024dd5b2501608a90a6f119c66dd7305ca28515b1dfcbc3",
            "Actual manifest admission preserves the optional exact Planning operation and schema hashes.");
        System.Text.Json.Nodes.JsonObject template;
        using (var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length is < 2 or > 65536) throw new InvalidDataException("The Books manifest fixture exceeds its read bound.");
            template = System.Text.Json.Nodes.JsonNode.Parse(stream,
                documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) as System.Text.Json.Nodes.JsonObject
                ?? throw new InvalidDataException("The admitted Books manifest is not an object.");
        }
        const string shapeRefusal = "The native plugin schema four manifest must contain the schema three fields plus requiredHostFacets.";
        foreach (var missing in new[] { "dependencies", "defaultEnabled", "exclusiveGroup", "exclusivePriority" })
        {
            var caseRoot = Path.Combine(scratch, "native-manifest-missing", missing);
            Directory.CreateDirectory(caseRoot);
            var incomplete = template.DeepClone().AsObject();
            if (!incomplete.Remove(missing)) throw new InvalidOperationException("The admitted Books manifest is missing " + missing);
            var caseManifest = Path.Combine(caseRoot, "desktop-plugin.json");
            File.WriteAllText(caseManifest, incomplete.ToJsonString(Json), new System.Text.UTF8Encoding(false));
            // These cases intentionally have no DLL. Only the exact earlier shape refusal
            // satisfies the control; missing-payload or any unrelated exception must fail it.
            var refusedForShape = false;
            try { _ = Cerebral.Core.NativeDesktopPluginPackage.InspectWithHostFacetRequirements(caseManifest); }
            catch (InvalidDataException error) when (string.Equals(error.Message, shapeRefusal, StringComparison.Ordinal))
            { refusedForShape = true; }
            check(refusedForShape, "Public schema-four admission refuses the missing " + missing + " field for the exact shape reason.");
        }
    }

    // Measure only the exact test-owned main file, not WAL/SHM or a transaction-wide snapshot.
    // FileAccess stays read-only; sharing permits SQLite's existing writer handles to remain open.
    private static byte[] ReadOwnedMainDatabase(string scratch, string bookId, string databasePath)
    {
        const int maximumBytes = 16 * 1024 * 1024;
        var scratchRoot = Path.GetFullPath(scratch);
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(Path.GetDirectoryName(scratchRoot), tempRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(scratchRoot).StartsWith("Cerebral-BooksPlanning-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(bookId, "N", out _))
            throw new IOException("The main-file measurement requires an exact test-owned scratch book.");
        var booksRoot = Path.Combine(scratchRoot, "Books");
        var bookRoot = Path.Combine(booksRoot, bookId);
        var expectedFile = Path.Combine(bookRoot, "BookBible.db");
        var file = Path.GetFullPath(databasePath);
        if (!string.Equals(file, expectedFile, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The main-file measurement escaped its exact scratch BookBible.db.");
        foreach (var directory in new[] { scratchRoot, booksRoot, bookRoot })
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                throw new IOException("The scratch book directory must be an ordinary directory.");
        }
        var fileAttributes = File.GetAttributes(file);
        if ((fileAttributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("The scratch main database must be an ordinary file.");
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 4096, options: FileOptions.SequentialScan);
        var length = stream.Length;
        if (length is < 1 or > maximumBytes)
            throw new IOException("The scratch main database exceeds the bounded measurement size.");
        var bytes = new byte[checked((int)length)];
        stream.ReadExactly(bytes);
        if (stream.Length != length)
            throw new IOException("The scratch main database size changed during measurement.");
        return bytes;
    }

    private static object? Invoke(object target, string method, params object?[] arguments)
    {
        var member = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(method);
        try { return member.Invoke(target, arguments); }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
    }
    private static StackPanel View(IDesktopPlugin plugin, string bookId, long? chapterId)
    {
        var context = Invoke(plugin, "CaptureUiContext");
        var pending = (Task)Invoke(plugin, "CreateBookPlanningViewAsync", context, bookId, chapterId)!;
        pending.GetAwaiter().GetResult();
        return (StackPanel)pending.GetType().GetProperty("Result")!.GetValue(pending)!;
    }
    private static async Task<StackPanel> ViewAsync(IDesktopPlugin plugin, string bookId, long? chapterId)
    {
        var context = Invoke(plugin, "CaptureUiContext");
        var pending = (Task)Invoke(plugin, "CreateBookPlanningViewAsync", context, bookId, chapterId)!;
        await pending;
        return (StackPanel)pending.GetType().GetProperty("Result")!.GetValue(pending)!;
    }
    private static Task BeginPrepare(StackPanel view) => (Task)Invoke(view, "PrepareAsync")!;
    private static void Prepare(StackPanel view) => BeginPrepare(view).GetAwaiter().GetResult();

    private static void RunOnDispatcher(Func<Task> scenario)
    {
        var frame = new DispatcherFrame();
        Exception? failure = null;
        var completed = false;
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async () =>
        {
            try { await scenario(); }
            catch (Exception error) { failure = error; }
            finally { completed = true; frame.Continue = false; }
        }));
        Dispatcher.PushFrame(frame);
        if (!completed) throw new InvalidOperationException("The controlled Books scenario did not settle.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class FreshnessReadGate
    {
        private readonly TaskCompletionSource<bool> entered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<DesktopServiceCommandResult> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool started;
        public Task Entered => entered.Task;
        public Task Settled => started ? settled.Task : Task.CompletedTask;
        public Task<DesktopServiceCommandResult> ReadAsync(CancellationToken cancellationToken)
        {
            if (started) throw new InvalidOperationException("A freshness gate owns exactly one read.");
            started = true;
            entered.TrySetResult(true);
            return ObserveAsync(cancellationToken);
        }
        private async Task<DesktopServiceCommandResult> ObserveAsync(CancellationToken cancellationToken)
        {
            try { return await reply.Task.WaitAsync(cancellationToken); }
            finally { settled.TrySetResult(true); }
        }
        public void Complete(JsonElement value) => reply.TrySetResult(new(true, value.Clone()));
        public void Cancel() => reply.TrySetCanceled();
    }
    private static TextBox Field(StackPanel view, string id) => view.Children.OfType<TextBox>().Single(box => AutomationProperties.GetAutomationId(box) == id);
    private static Button Button(StackPanel view) => view.Children.OfType<Button>().Single();
    private static string Text(StackPanel view) => string.Join("\n", view.Children.OfType<TextBlock>().Select(x => x.Text));

    private class BaseHost : IDesktopPluginHost, IDesktopServiceHost, IDesktopNativeWorkflowHost
    {
        public JsonElement Reply { get; set; }
        public DesktopConversationBinding Binding { get; private set; } = new("fixture-generation", "fixture-main");
        public List<string> Operations { get; } = [];
        private FreshnessReadGate? nextFreshness;
        public FreshnessReadGate DelayNextFreshnessRead()
        {
            if (nextFreshness is not null) throw new InvalidOperationException("A freshness gate is already owned.");
            return nextFreshness = new();
        }
        public void CancelFreshnessRead(FreshnessReadGate gate)
        {
            if (ReferenceEquals(nextFreshness, gate)) nextFreshness = null;
            gate.Cancel();
        }
        public event EventHandler<DesktopConversationChangedEventArgs>? ConversationChanged;
        public event EventHandler<DesktopLeadMessageEventArgs>? LeadMessageCommitted { add { } remove { } }
        public DesktopConversationSnapshot GetConversation() => new(Binding, "Synthetic Books planning", null, null, false);
        public DesktopDraftSnapshot GetDraft() => new(Binding, 0, "");
        public Task<DesktopServiceCommandResult> ExecuteServiceCommandAsync(string operation, object arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Operations.Add(operation);
            if (operation == "books.planning.context.v1" && nextFreshness is { } gate)
            {
                var input = JsonSerializer.SerializeToElement(arguments, Json);
                if (input.TryGetProperty("expectedSnapshotSha256", out var expected) && expected.ValueKind == JsonValueKind.String)
                {
                    nextFreshness = null;
                    return gate.ReadAsync(cancellationToken);
                }
            }
            return Task.FromResult(new DesktopServiceCommandResult(operation == "books.planning.context.v1", Reply.Clone(), "Unsupported synthetic command."));
        }
        public void ChangeChat() { Binding = new("other-generation", "other-main"); ConversationChanged?.Invoke(this, new(GetConversation())); }
        public Task<DesktopOperationResult> ReplaceDraftAsync(DesktopDraftUpdate update, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected composer mutation.");
        public Task<DesktopOperationResult> SubmitAsync(DesktopSubmission submission, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected Chat submission.");
        public Task<DesktopOperationResult> SteerAsync(DesktopSubmission submission, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected steering.");
        public Task<DesktopOperationResult> StopAsync(DesktopConversationBinding binding, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected stop.");
        public Task<DesktopOperationResult> SubmitWorkflowAsync(DesktopWorkflowSubmission submission, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected workflow submission.");
        public void DismissInputGuidance() { }
        public void ReportStatus(string text) { }
        public void RefreshPresentation() { }
    }
    private sealed class InputHost : BaseHost, IDesktopFeatureInputHostV1
    {
        public bool Available { get; set; } = true;
        public string? Reason { get; set; }
        public int Replacements { get; private set; }
        public int Dispatches { get; private set; }
        public DesktopFeatureInputSnapshotV1? Draft { get; private set; }
        public DesktopFeatureOriginalV1? Original { get; private set; }
        public event EventHandler<DesktopFeatureInputChangedEventArgs>? FeatureInputChanged;
        public DesktopFeatureInputStateV1 ReadFeatureInput(string slot, string actionId, DesktopConversationBinding binding)
        {
            if (binding != Binding) throw new InvalidOperationException("Stale fixture chat.");
            return new(slot, actionId, Replacements, Draft, Original, Available && Draft is not null && Original is not { Pending: true }, Reason);
        }
        public DesktopFeatureInputStateV1 ReplaceFeatureInput(DesktopFeatureInputUpdateV1 update)
        {
            if (update.Binding != Binding || update.ExpectedRevision != Replacements || Original is { Pending: true })
                throw new InvalidOperationException("Stale input or unresolved original.");
            Replacements++;
            Draft = new(Replacements, update.Binding, update.Summary, update.Arguments.Clone());
            FeatureInputChanged?.Invoke(this, new(update.Slot, update.ActionId, Replacements));
            return ReadFeatureInput(update.Slot, update.ActionId, update.Binding);
        }
        public void CommitForFixture(DesktopPluginFeatureRequirementV1 requirement)
        {
            if (!Available || Draft is null || Original is not null) throw new InvalidOperationException("Fixture cannot commit.");
            Dispatches++;
            var proposal = new DesktopPluginFeatureProposalV1(1, "same-fixture-intent", new string('a', 64),
                new(Binding.Generation, Binding.SessionId!), requirement, Draft.Arguments.Clone());
            Original = new(Draft.Revision, proposal, null, true);
            FeatureInputChanged?.Invoke(this, new(DesktopMountSlots.WorkspaceActions, "create-plan", Replacements));
        }
    }
}
#endif
