using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Desktop.Tests;

public static class GoalCardPluginTests
{
    /// <summary>Owned synthetic component renders; separate from the accepted journal/lifetime suite.</summary>
    public static int RenderComponents(string goalAssemblyPath, string planningAssemblyPath, string outputDirectory)
    {
        const int width = 800, height = 1100;
        if (System.Windows.Media.RenderOptions.ProcessRenderMode != System.Windows.Interop.RenderMode.SoftwareOnly ||
            Application.Current is null)
            throw new InvalidOperationException("The render-only runner must select software rendering before creating its Application.");
        var app = Application.Current ?? throw new InvalidOperationException("The render runner requires its own Application.");
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); checks++; }
        var goalPath = RenderAssemblyPath(goalAssemblyPath);
        var planningPath = RenderAssemblyPath(planningAssemblyPath);
        var directory = RenderOutputPath(outputDirectory);
        var observations = new List<object>();
        var failures = new List<Exception>();
        var plugins = new List<IDesktopPlugin>();
        var roots = new List<Border>();
        var hosts = new List<InputHost>();
        var directoryCreated = false;
        try
        {
            Directory.CreateDirectory(directory);
            directoryCreated = true;
            RejectRenderReparseAncestors(directory);
            Check(!Directory.EnumerateFileSystemEntries(directory).Any(), "The owned render directory must be empty at creation.");
            Check(app.Windows.Count == 0, "Component rendering must not own or show a Window.");
            var goalAssembly = Assembly.LoadFrom(goalPath);
            var planningAssembly = Assembly.LoadFrom(planningPath);
            IDesktopPlugin Create(Assembly assembly, string name)
            {
                var plugin = (IDesktopPlugin)Activator.CreateInstance(assembly.GetType(name, true)!)!;
                plugins.Add(plugin);
                return plugin;
            }
            static Dictionary<string, DesktopPluginFeatureRequirementV1> Requirements(IDesktopPlugin plugin) =>
                ((IDesktopMountPlugin)plugin).MountContributions.OfType<DesktopMountFeatureInputAction>()
                    .ToDictionary(action => action.Requirement.Key, action => action.Requirement, StringComparer.Ordinal);
            static FrameworkElement View(IDesktopPlugin plugin) =>
                ((IDesktopMountPlugin)plugin).MountContributions.OfType<DesktopMountView>().Single().CreateView();

            var goal = Create(goalAssembly, "Cerebral.GoalCardPlugin.GoalCardPlugin");
            var goalHost = new InputHost(Requirements(goal)) { TrackTasks = true };
            hosts.Add(goalHost); goal.Initialize(goalHost);
            var card = (Expander)View(goal);
            var goalRoot = RenderRoot(card); roots.Add(goalRoot);
            card.IsExpanded = true;
            var body = (StackPanel)card.Content;
            var preparation = body.Children.OfType<Expander>().Single(item => Equals(item.Header, "Prepare a plan (optional)"));
            preparation.IsExpanded = true;
            ArrangeRenderRoot(goalRoot, width, height);
            Check(body.Children.OfType<TextBlock>().Any(text => text.Text == "Build café.\nKeep notes.") &&
                  body.Children.OfType<TextBlock>().Any(text => text.Text == "Keep source files."),
                "The rendered Goal card must retain its synthetic original and separately attributed correction.");
            var fields = RenderFields(goalRoot);
            ObserveRenderInputs(goalRoot, "goal-before-entry", observations, Check);
            RenderControl<Button>(goalRoot, "GoalSelectEntry-1").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(fields.All(field => field.Text.Length == 0) && goalHost.Replacements == 0,
                "Journal selection must not fill or stage explicit plan inputs.");
            var correct = body.Children.OfType<WrapPanel>().Single().Children.OfType<Button>()
                .Single(button => Equals(button.Content, "Add goal correction"));
            correct.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(goalHost.Draft.Text == "Unsent text\n\nGoal correction: " && goalHost.Updates == 1 && goalHost.Submissions == 0,
                "The rendered correction must preserve the synthetic draft and never submit.");
            RenderControl<TextBox>(goalRoot, "PlanningCreateTitle").Text = "Plan café notes";
            RenderControl<TextBox>(goalRoot, "PlanningCreateContent").Text = "Keep original instructions and later corrections separate.";
            RenderControl<TextBox>(goalRoot, "PlanningCreateCriteria").Text = "A reviewer can identify the selected journal entry.";
            RenderControl<Button>(goalRoot, "PlanningPrepareCreate").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var staged = goalHost.ReadFeatureInput(DesktopMountSlots.WorkspaceActions, "create-plan", goalHost.Conversation.Binding);
            Check(staged.Draft is { } draft && draft.Binding == goalHost.Conversation.Binding &&
                  draft.Arguments.GetProperty("goalSelection").GetProperty("sequence").GetInt64() == 1 &&
                  draft.Arguments.GetProperty("title").GetString() == "Plan café notes" && !staged.CanCommitDraft &&
                  staged.Original is null && goalHost.Replacements == 1 && goalHost.Submissions == 0,
                "Preparation must retain only a synthetic current-binding draft with commitment unavailable.");
            Check(RenderElements(goalRoot).OfType<TextBlock>().Any(text =>
                    text.Text.Contains("Plan draft prepared only.", StringComparison.Ordinal) &&
                    text.Text.Contains("unavailable", StringComparison.OrdinalIgnoreCase)),
                "Optional Planning unavailability must remain visible after preparation.");
            CaptureRender(goalRoot, directory, "goal-journal.png", observations, Check);

            var planning = Create(planningAssembly, "Cerebral.PlanningPlugin.Native.PlanningDesktopPlugin");
            var planningRequirements = Requirements(planning);
            var planningHost = new InputHost(planningRequirements) { TrackTasks = true };
            hosts.Add(planningHost); planning.Initialize(planningHost);
            var nativeView = View(planning);
            Check(nativeView is ScrollViewer, "The actual Native Planning contribution must be constructed.");
            var planningRoot = RenderRoot(nativeView); roots.Add(planningRoot);
            var refresh = RenderElements(planningRoot).OfType<Button>()
                .Single(button => Equals(button.Content, "Refresh displayed action status"));
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var list = RenderControl<ListBox>(planningRoot, "PlanningPlanList");
            Check(list.Items.Count == 0 && !RenderControl<Button>(planningRoot, "PlanningPrepareRead").IsEnabled &&
                  !RenderControl<Button>(planningRoot, "PlanningPrepareNext").IsEnabled,
                "The unavailable Native page must retain an empty list and disabled read/continuation controls.");
            CaptureRender(planningRoot, directory, "planning-empty.png", observations, Check);

            var original = SyntheticBrowseOriginal(planningAssembly, planningRequirements["browse-plans"], planningHost.Conversation.Binding);
            planningHost.SetRenderOriginal("browse-plans", original);
            Check(list.Items.Count == 1 && list.Items[0] is ListBoxItem { Tag: Cerebral.Contracts.Collaboration.CerebralTaskCoordinate },
                "The real reader must project exactly one synthetic retained browse result.");
            list.SelectedIndex = 0;
            Check(RenderControl<Button>(planningRoot, "PlanningPrepareRead").IsEnabled &&
                  !RenderControl<Button>(planningRoot, "PlanningPrepareNext").IsEnabled &&
                  planningHost.Replacements == 0 && planningHost.Reads == 0 && planningHost.Submissions == 0,
                "Selecting the projected plan must not prepare, read, commit or dispatch anything.");
            Check(RenderElements(planningRoot).OfType<TextBlock>().Any(text =>
                    text.Text.Contains("List entries are previews; full records have not been read.", StringComparison.Ordinal)),
                "The Native page must distinguish a selected preview from a full plan read.");
            CaptureRender(planningRoot, directory, "planning-selected.png", observations, Check);
            ArrangeRenderRoot(planningRoot, 400, height);
            ObserveRenderInputs(planningRoot, "planning-compact-400", observations, Check);
            Check(app.Windows.Count == 0 && roots.All(root => PresentationSource.FromVisual(root) is null),
                "No component may acquire a presentation source or Window.");
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            // Every fake asynchronous operation is observed before releasing controls/plugins.
            foreach (var host in hosts)
                foreach (var task in host.OwnedTasks)
                    try
                    {
                        if (!task.IsCompleted) throw new InvalidOperationException("A synthetic host operation did not settle.");
                        task.GetAwaiter().GetResult();
                    }
                    catch (Exception error) { failures.Add(error); }
            foreach (var plugin in plugins.AsEnumerable().Reverse())
                try { plugin.Dispose(); } catch (Exception error) { failures.Add(error); }
            foreach (var root in roots)
                try { root.Child = null; } catch (Exception error) { failures.Add(error); }
            foreach (var host in hosts)
                try
                {
                    Check(host.ConversationSubscriptions == 0 && host.LeadSubscriptions == 0 && host.InputSubscriptions == 0 &&
                          host.Submissions == 0 && host.OwnedTasks.All(task => task.IsCompletedSuccessfully),
                        "Component cleanup must settle operations and release every subscription without submission.");
                }
                catch (Exception error) { failures.Add(error); }
            if (directoryCreated)
                try
                {
                    var report = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        schema = "cerebral.goal-planning.component-render/1",
                        success = failures.Count == 0, checks, softwareOnly = true, shownWindow = false,
                        evidence = "Synthetic offscreen WPF bitmap, layout and direct component peers only.",
                        peerCoverage = new { goal = "Before and after explicit text entry.",
                            native = "Empty, selected and 400-DIP layouts; no Native text entry." },
                        observations,
                        hosts = hosts.Select(host => new { host.Reads, host.Updates, host.Submissions, host.InputReads,
                            host.Replacements, tasks = host.OwnedTasks.Count,
                            host.ConversationSubscriptions, host.LeadSubscriptions, host.InputSubscriptions }).ToArray(),
                        failures = failures.Select(error => new { type = error.GetType().FullName, error.HResult }).ToArray()
                    }, new JsonSerializerOptions { WriteIndented = true });
                    if (report.Length > 65536) throw new InvalidDataException("The bounded component report is too large.");
                    WriteRenderArtifact(directory, "component-geometry.json", report);
                }
                catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count != 0) throw new AggregateException("Owned component rendering failed; partial artifacts are retained.", failures);
        return checks;
    }

    private static string RenderAssemblyPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Supply an absolute existing source-built plugin DLL.");
        var full = Path.GetFullPath(path);
        RejectRenderReparseAncestors(full);
        return full;
    }
    private static string RenderOutputPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Supply an absolute fresh owned artifact directory.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !Directory.Exists(parent)) throw new ArgumentException("The owned artifact parent must already exist.");
        RejectRenderReparseAncestors(parent);
        try { _ = File.GetAttributes(full); }
        catch (FileNotFoundException) { return full; }
        catch (DirectoryNotFoundException) { return full; }
        throw new IOException("The render directory must be absent; existing artifacts are never overwritten.");
    }
    private static void RejectRenderReparseAncestors(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Render inputs and output ancestry must not contain reparse points.");
    }
    private static void WriteRenderArtifact(string directory, string name, byte[] bytes)
    {
        if (name is not ("goal-journal.png" or "planning-empty.png" or "planning-selected.png" or "component-geometry.json"))
            throw new InvalidDataException("Unknown component artifact name.");
        RejectRenderReparseAncestors(directory);
        using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
    }
    private static Border RenderRoot(FrameworkElement view)
    {
        var root = new Border { Background = System.Windows.Media.Brushes.White, Padding = new Thickness(12), Child = view };
        root.Resources[DesktopThemeResourceKeys.TextBrush] = System.Windows.Media.Brushes.Black;
        return root;
    }
    private static void ArrangeRenderRoot(FrameworkElement root, int width, int height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }
    private static IEnumerable<FrameworkElement> RenderElements(DependencyObject root)
    {
        if (root is FrameworkElement element) yield return element;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in RenderElements(child)) yield return descendant;
    }
    private static T RenderControl<T>(FrameworkElement root, string id) where T : FrameworkElement =>
        RenderElements(root).OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == id);
    private static TextBox[] RenderFields(FrameworkElement root) => RenderElements(root).OfType<TextBox>()
        .Where(field => AutomationProperties.GetAutomationId(field).StartsWith("PlanningCreate", StringComparison.Ordinal)).ToArray();
    private static void ObserveRenderInputs(FrameworkElement root, string state, List<object> observations, Action<bool, string> check)
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["PlanningCreateTitle"] = "Plan title", ["PlanningCreateContent"] = "Plan content",
            ["PlanningCreateCriteria"] = "Plan acceptance criteria (required)", ["PlanningPageLimit"] = "Plans per page (1–32)" };
        var fields = RenderElements(root).OfType<TextBox>().Where(field => expected.ContainsKey(AutomationProperties.GetAutomationId(field))).ToArray();
        check(RenderFields(root).Length == 3, "Each actual component must contain all three explicit plan inputs.");
        Rect? previous = null;
        foreach (var field in fields)
        {
            var id = AutomationProperties.GetAutomationId(field);
            if (AutomationProperties.GetLabeledBy(field) is not TextBlock caption)
                throw new InvalidOperationException("The actual input must retain its visible caption.");
            var captionPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(caption)
                ?? throw new InvalidOperationException("The unshown caption peer is unavailable; no shown-window fallback is allowed.");
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(field)
                ?? throw new InvalidOperationException("The unshown input peer is unavailable; no shown-window fallback is allowed.");
            var labelPeer = peer.GetLabeledBy();
            check(peer.GetName() == expected[id] && peer.GetAutomationId() == id &&
                  labelPeer is System.Windows.Automation.Peers.UIElementAutomationPeer label &&
                  ReferenceEquals(label.Owner, caption) && labelPeer.GetName() == captionPeer.GetName() &&
                  captionPeer.GetName() == caption.Text,
                "Actual input peers must expose constant descriptive names and their actual visible caption.");
            var bounds = field.TransformToAncestor(root).TransformBounds(new Rect(field.RenderSize));
            var captionBounds = caption.TransformToAncestor(root).TransformBounds(new Rect(caption.RenderSize));
            check(bounds.Width >= (id == "PlanningPageLimit" ? 50 : 100) && bounds.Height > 0 && bounds.Left >= 0 && bounds.Right <= root.ActualWidth + 0.5 &&
                  captionBounds.Left >= 0 && captionBounds.Right <= root.ActualWidth + 0.5 &&
                  captionBounds.Height > 0 && captionBounds.Bottom <= bounds.Top + 0.5 &&
                  caption.DesiredSize.Width <= caption.ActualWidth + 0.5 &&
                  (previous is null || previous.Value.Bottom <= captionBounds.Top + 0.5),
                "Measured input/caption geometry must remain readable without horizontal clipping or overlap.");
            previous = bounds;
            observations.Add(new { state, id, name = peer.GetName(), label = captionPeer.GetName(),
                x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height,
                captionX = captionBounds.X, captionY = captionBounds.Y, captionWidth = captionBounds.Width,
                captionHeight = captionBounds.Height, viewportWidth = root.ActualWidth, viewportHeight = root.ActualHeight });
        }
        foreach (var scroll in RenderElements(root).OfType<ScrollViewer>())
            observations.Add(new { state, verticalScroll = scroll.ExtentHeight > scroll.ViewportHeight,
                scroll.ExtentHeight, scroll.ViewportHeight, scroll.ExtentWidth, scroll.ViewportWidth });
    }
    private static void CaptureRender(FrameworkElement root, string directory, string name, List<object> observations, Action<bool, string> check)
    {
        const int width = 800, height = 1100;
        ArrangeRenderRoot(root, width, height);
        ObserveRenderInputs(root, name, observations, check);
        check(PresentationSource.FromVisual(root) is null &&
              System.Windows.Media.RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly,
            "Capture must remain a detached software-rendered component.");
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(root);
        var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
        var opaquePixels = 0; var opaqueBackgroundPixels = 0; var opaqueContentPixels = 0; var transparentPixels = 0;
        for (var index = 0; index < pixels.Length; index += 4)
        {
            var alpha = pixels[index + 3];
            if (alpha == 0) { transparentPixels++; continue; }
            if (alpha != 255) continue;
            opaquePixels++;
            if (pixels[index] == 255 && pixels[index + 1] == 255 && pixels[index + 2] == 255) opaqueBackgroundPixels++;
            else opaqueContentPixels++;
        }
        observations.Add(new { image = name, width, height, dpi = 96, opaquePixels, opaqueBackgroundPixels,
            opaqueContentPixels, transparentPixels, partialAlphaPixels = width * height - opaquePixels - transparentPixels });
        // Partially-alpha WPF edge pixels remain visible. Require no fully transparent holes
        // plus independent opaque background/content evidence; the captured pixels stay unchanged.
        check(transparentPixels == 0 && opaqueBackgroundPixels > 1000 && opaqueContentPixels > 1000,
            "A component bitmap must have full visible coverage, opaque neutral background and meaningful opaque content.");
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream(); encoder.Save(buffer);
        check(buffer.Length <= 8 * 1024 * 1024, "A component PNG must remain within its fixed byte budget.");
        WriteRenderArtifact(directory, name, buffer.ToArray());
        observations.Add(new { artifact = name, bytes = buffer.Length });
    }

    private static DesktopFeatureOriginalV1 SyntheticBrowseOriginal(Assembly assembly,
        DesktopPluginFeatureRequirementV1 requirement, DesktopConversationBinding binding)
    {
        // Public DTO/schema helpers construct passive fixture data, never an admission credential.
        var contract = assembly.GetType("Cerebral.Planning.PlanningFeatureContractV1", true)!;
        if (!contract.IsPublic || contract.Assembly != assembly)
            throw new InvalidDataException("Planning schema helpers must be public and declared by the explicitly supplied Native assembly.");
        JsonElement Schema(string name)
        {
            var method = contract.GetMethod(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, null, [typeof(string)], null)
                ?? throw new InvalidOperationException("The public Planning schema helper is unavailable.");
            if (method.DeclaringType != contract || method.ReturnType != typeof(JsonElement) || method.IsGenericMethod)
                throw new InvalidDataException("The public Planning schema signature changed.");
            return (JsonElement)(method.Invoke(null, ["browse-plans"])
                ?? throw new InvalidOperationException("The public Planning schema helper returned no schema."));
        }
        var inputSchema = Schema("InputSchema"); var outputSchema = Schema("OutputSchema");
        if (DesktopPluginFeatureContractV1.ComputeSchemaSha256(inputSchema) != requirement.Operation.InputSchemaSha256 ||
            DesktopPluginFeatureContractV1.ComputeSchemaSha256(outputSchema) != requirement.Operation.OutputSchemaSha256)
            throw new InvalidDataException("The actual Planning schemas do not match its public mount requirement.");
        if (requirement.Key != "browse-plans" || requirement.Optional || requirement.ProviderRuntime != "service" ||
            requirement.ProviderId != "pegasus.planning" || requirement.ExactVersion is not { } providerVersion)
            throw new InvalidDataException("The selected Native action is not the exact required Planning browse operation.");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var arguments = JsonSerializer.SerializeToElement(new { limit = 8 }, json);
        Cerebral.Engine.Workflows.WorkflowSchema.Validate(arguments, inputSchema);
        var expectedChat = new DesktopPluginFeatureChatBindingV1("synthetic-render-generation",
            binding.SessionId ?? throw new InvalidOperationException("The synthetic chat must be saved."));
        var proposal = new DesktopPluginFeatureProposalV1(1, "render-browse-intent", "", expectedChat, requirement, arguments);
        proposal = proposal with { ProposalSha256 = DesktopPluginFeatureContractV1.ComputeProposalSha256(proposal) };
        _ = Cerebral.Contracts.Plugins.PluginFeatureContractV1.ReadProposal(DesktopPluginFeatureContractV1.Serialize(proposal));

        var coordinate = new Cerebral.Contracts.Collaboration.CerebralTaskCoordinate("project.synthetic-render", "task", "render-plan", 1);
        var item = new Cerebral.Contracts.Collaboration.CerebralTaskView(coordinate, "Review café plan", null,
            "render-project", "render-plan", "render-coordinator", null, "plan", 0, "pending", null, null, null,
            "Keep original instructions and corrections separate.", [], false);
        var page = new Cerebral.Contracts.Collaboration.CerebralTaskPage("render-coordinator-run", coordinate.Namespace,
            [item], null, true, true, 8);
        var pageData = JsonSerializer.SerializeToElement(page, json);
        Cerebral.Engine.Workflows.WorkflowSchema.Validate(pageData, Cerebral.Contracts.Collaboration.CerebralTaskWorkflowOperationContract.OutputSchema);
        Cerebral.Contracts.Collaboration.CerebralTaskWorkflowOperationContract.ValidateOutput(pageData);
        var nativeChild = Cerebral.Contracts.Collaboration.CerebralTaskWorkflowOperationContract.Operation;
        var childOperation = new DesktopPluginFeatureOperationV1(nativeChild.Id, nativeChild.ContractId, nativeChild.Version,
            nativeChild.InputSchemaSha256, nativeChild.OutputSchemaSha256);
        var childRequirement = new DesktopPluginFeatureRequirementV1("task-workflow", "host", "cerebral.host",
            null, "1.4.0", "2.0.0", false, childOperation);
        var childProposal = new DesktopPluginFeatureProposalV1(1, "render-child-intent", "", expectedChat,
            childRequirement, JsonSerializer.SerializeToElement(new { action = "list", limit = 8 }, json));
        Cerebral.Engine.Workflows.WorkflowSchema.Validate(childProposal.Arguments, Cerebral.Contracts.Collaboration.CerebralTaskWorkflowOperationContract.InputSchema);
        childProposal = childProposal with { ProposalSha256 = DesktopPluginFeatureContractV1.ComputeProposalSha256(childProposal) };
        _ = Cerebral.Contracts.Plugins.PluginFeatureContractV1.ReadProposal(DesktopPluginFeatureContractV1.Serialize(childProposal));
        var childReceipt = new DesktopPluginFeatureReceiptV1(1, childProposal.IntentKey, childProposal.ProposalSha256,
            "succeeded", "render-fixture", "Synthetic retained task page.",
            new("render-child-request", "render-child-run", null, new string('a', 64), "host", "cerebral.host", "1.4.0",
                "synthetic-host-generation", childOperation),
            new(pageData, childOperation.OutputSchemaSha256, true, true, false));
        var canonicalChild = Cerebral.Contracts.Plugins.PluginFeatureContractV1.ReadReceipt(
            DesktopPluginFeatureContractV1.Serialize(childReceipt));
        var observe = contract.GetMethod("Observe", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, null,
            [typeof(Cerebral.Contracts.Plugins.PluginFeatureReceiptV1)], null)
            ?? throw new InvalidOperationException("The public Planning observation helper is unavailable.");
        if (observe.DeclaringType != contract || observe.ReturnType != typeof(JsonElement) || observe.IsGenericMethod)
            throw new InvalidDataException("The public Planning observation signature changed.");
        var childObservation = (JsonElement)(observe.Invoke(null, [canonicalChild])
            ?? throw new InvalidOperationException("The public Planning observation helper returned no value."));
        var envelope = JsonSerializer.SerializeToElement(new { result = pageData, childObservation }, json);
        Cerebral.Engine.Workflows.WorkflowSchema.Validate(envelope, outputSchema);
        var receipt = new DesktopPluginFeatureReceiptV1(1, proposal.IntentKey, proposal.ProposalSha256,
            "succeeded", "render-fixture", "Synthetic retained browse result.",
            new("render-browse-request", "render-browse-run", null, new string('b', 64), requirement.ProviderRuntime,
                requirement.ProviderId, providerVersion, "synthetic-planning-generation", requirement.Operation),
            new(envelope, requirement.Operation.OutputSchemaSha256, true, true, false));
        _ = Cerebral.Contracts.Plugins.PluginFeatureContractV1.ReadReceipt(DesktopPluginFeatureContractV1.Serialize(receipt));
        return new(1, proposal, receipt, false);
    }

    public static int Run(string assemblyPath)
    {
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
        var type = Assembly.LoadFrom(Path.GetFullPath(assemblyPath)).GetType("Cerebral.GoalCardPlugin.GoalCardPlugin", true)!;
        using var plugin = (IDesktopPlugin)Activator.CreateInstance(type)!;
        var host = new Host();
        plugin.Initialize(host);
        Check(plugin.Panels.Count == 0 && plugin.ComposerActions.Count == 0, "Goal feature contributes only the required mount.");
        var mount = ((IDesktopMountPlugin)plugin).MountContributions.OfType<DesktopMountView>().Single();
        Check(mount.Descriptor.Slot == DesktopMountSlots.ComposerAccessories, "Goal uses an existing stable accessory slot.");
        var card = (Expander)mount.CreateView();
        Check(!card.IsExpanded && host.Reads == 0, "Collapsed card does not poll.");
        card.IsExpanded = true;
        var body = (StackPanel)card.Content;
        string[] Texts() => body.Children.OfType<TextBlock>().Select(block => block.Text).ToArray();
        Check(host.Reads == 1 && Texts().Contains("Build café.\nKeep notes."), "Expansion renders exact original Unicode request.");
        Check(Texts().Contains("Later messages and corrections") && Texts().Contains("Keep source files."), "Later instructions remain separately attributed.");
        var correct = body.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Single(button => Equals(button.Content, "Add goal correction"));
        correct.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(host.Draft.Text == "Unsent text\n\nGoal correction: " && host.Updates == 1 && host.Submissions == 0, "Correction preserves current draft and never submits.");
        host.Reject = true;
        var before = host.Draft;
        correct.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(host.Draft == before && host.Status.Contains("changed"), "Draft compare-and-swap rejection preserves text.");
        host.Reject = false;
        host.Conversation = host.Conversation with { Binding = new("second", "another-chat") };
        correct.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(host.Draft == before && host.Status.Contains("conversation changed", StringComparison.OrdinalIgnoreCase), "Old card cannot mutate another conversation.");
        host.Draft = new(host.Conversation.Binding, 8, "Other unsent text");
        host.Change();
        Check(Texts().Any(text => text.Contains("invalid ownership")), "Wrong conversation response is a visible failure.");
        host.ReplyConversationId = "another-chat";
        host.Change();
        Check(Texts().Contains("Build café.\nKeep notes."), "New conversation can refresh normally.");
        var slow = new TaskCompletionSource<DesktopServiceCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Pending = slow.Task;
        host.Change();
        host.Conversation = host.Conversation with { Binding = new("third", null) };
        host.Pending = null;
        host.Change();
        Check(Texts().Single().Contains("first accepted request"), "Unsaved chat clears previous goal immediately.");
        slow.SetResult(host.Result());
        Application.Current.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        Check(!Texts().Contains("Build café.\nKeep notes."), "Late reply cannot populate a different chat.");
        plugin.Dispose();
        var reads = host.Reads;
        host.Change();
        Check(host.Reads == reads, "Dispose removes callbacks.");
        RunRetirementChecks(type, Check);
        return checks;
    }

    private static void RunRetirementChecks(Type type, Action<bool, string> Check)
    {
        // Same ordinary plugin construction seam as the existing fixture. All
        // observations below use public controls/events; no private reflection.
        using var plugin = (IDesktopPlugin)Activator.CreateInstance(type)!;
        var host = new InputHost(); plugin.Initialize(host);
        var mount = ((IDesktopMountPlugin)plugin).MountContributions.OfType<DesktopMountView>().Single();
        var card = (Expander)mount.CreateView(); var body = (StackPanel)card.Content;
        Check(host.ConversationSubscriptions == 1 && host.LeadSubscriptions == 1 && host.InputSubscriptions == 0,
            "Only the plugin owns subscriptions before a journal result creates a form.");
        // No RunContinuationsAsynchronously here: SetResult completes the known
        // registered await inline or posts it synchronously to this dispatcher.
        // The lower-priority dispatcher barrier then drains that posted reply.
        var noFormReply = new TaskCompletionSource<DesktopServiceCommandResult>();
        host.Pending = noFormReply.Task; card.IsExpanded = true;
        Check(host.Reads == 1 && host.InputSubscriptions == 0 && body.Tag is not null,
            "A pending same-binding journal read has no Planning subscriptions yet.");
        card.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Check(body.Tag is null && body.Children.Count == 0 && host.ConversationSubscriptions == 1,
            "Unloading invalidates and clears a body even before a form exists.");
        noFormReply.SetResult(host.Result()); DrainReply();
        Check(body.Children.Count == 0 && host.InputSubscriptions == 0 && host.ConversationSubscriptions == 1,
            "A delayed same-binding reply cannot recreate a retired form or subscriptions.");
        var reads = host.Reads; host.Change();
        Check(host.Reads == reads, "An unloaded view is absent from conversation refresh dispatch.");

        host.Pending = null; card.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var form = Form(body); form.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Check(host.Reads == reads + 1 && host.InputSubscriptions == 1 && host.ConversationSubscriptions == 2,
            "Reloading an expanded card performs one fresh read and owns exactly one form.");
        Check(body.Children.OfType<TextBlock>().Any(text => text.Text == "Build café.\nKeep notes."),
            "Reload retains the exact journal-only original request.");
        var fields = form.Children.OfType<TextBox>().ToArray();
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PlanningCreateTitle"] = "Plan title", ["PlanningCreateContent"] = "Plan content",
            ["PlanningCreateCriteria"] = "Plan acceptance criteria (required)"
        };
        Check(fields.Length == 3 && fields.All(field => field.Text.Length == 0),
            "Planning fields remain explicit blank inputs after reading the journal.");
        foreach (var field in fields)
        {
            var id = AutomationProperties.GetAutomationId(field);
            Check(expected.TryGetValue(id, out var name) && AutomationProperties.GetName(field) == name &&
                AutomationProperties.GetLabeledBy(field) is TextBlock caption &&
                form.Children.IndexOf(caption) == form.Children.IndexOf(field) - 1,
                "Plan input has a descriptive constant name and its existing visible caption.");
            field.Text = "Controlled entered content";
            Check(AutomationProperties.GetName(field) == expected[id], "Entered content never becomes an accessible name.");
            field.Clear();
        }
        var original = body.Children.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "GoalSelectEntry-1");
        original.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(fields.All(field => field.Text.Length == 0) && host.Replacements == 0 && host.Submissions == 0,
            "Selecting a journal reference never copies content/criteria, stages a plan or submits work.");
        Check(form.Children.OfType<TextBlock>().Any(text => text.Text.Contains("Planning unavailable", StringComparison.Ordinal)),
            "The controlled unavailable Planning state preserves the goal display.");

        card.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Check(host.InputSubscriptions == 0 && host.ConversationSubscriptions == 1 && body.Children.Count == 0,
            "Retiring an existing form releases both form subscriptions and removes its content.");
        var status = host.Status; var inputReads = host.InputReads;
        original.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); host.InputChanged();
        Check(host.Status == status && host.InputReads == inputReads,
            "Retired selection handlers and removed input subscriptions cannot act in the same binding.");

        card.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Check(host.InputSubscriptions == 1 && host.ConversationSubscriptions == 2,
            "A second reload recreates one form without accumulating subscriptions.");
        var staleReply = new TaskCompletionSource<DesktopServiceCommandResult>();
        host.Pending = staleReply.Task; host.Change();
        card.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        host.Pending = null; card.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var replacement = Form(body);
        staleReply.SetResult(host.Result()); DrainReply();
        Check(ReferenceEquals(replacement, Form(body)) && host.InputSubscriptions == 1 && host.ConversationSubscriptions == 2,
            "An older same-binding reply cannot replace the fresh reload form or add subscriptions.");

        host.Conversation = host.Conversation with { Binding = new("reloaded", "reload-chat") };
        host.ReplyConversationId = "reload-chat"; host.Change();
        original.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(host.Replacements == 0 && host.Submissions == 0,
            "A retired journal selection cannot act after the current conversation changes.");
        var disposingReply = new TaskCompletionSource<DesktopServiceCommandResult>();
        host.Pending = disposingReply.Task; host.Change();
        plugin.Dispose(); plugin.Dispose(); reads = host.Reads;
        disposingReply.SetResult(host.Result()); DrainReply(); host.Change(); host.InputChanged();
        card.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Check(host.Reads == reads && host.ConversationSubscriptions == 0 && host.LeadSubscriptions == 0 && host.InputSubscriptions == 0,
            "Dispose remains idempotent and neither a late reply nor a later load recreates callbacks.");
        Check(body.Tag is null && body.Children.Count == 0 && host.Replacements == 0 && host.Submissions == 0,
            "Disposed views stay retired without plan staging, inference or submission.");
    }
    private static StackPanel Form(StackPanel body) => (StackPanel)body.Children.OfType<Expander>()
        .Single(expander => Equals(expander.Header, "Prepare a plan (optional)")).Content;
    private static void DrainReply() => Application.Current.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

    private class Host : IDesktopPluginHost, IDesktopServiceHost
    {
        public DesktopConversationSnapshot Conversation = new(new("first", "goal-chat"), "Goal", null, null, false);
        public DesktopDraftSnapshot Draft = new(new("first", "goal-chat"), 7, "Unsent text");
        public int Reads, Updates, Submissions;
        public bool Reject;
        public bool TrackTasks;
        public List<Task> OwnedTasks { get; } = [];
        private Task<T> Track<T>(Task<T> task)
        { if (TrackTasks) OwnedTasks.Add(task); return task; }
        public string Status = "", ReplyConversationId = "goal-chat";
        public Task<DesktopServiceCommandResult>? Pending;
        private readonly List<EventHandler<DesktopConversationChangedEventArgs>> conversationChanged = [];
        private readonly List<EventHandler<DesktopLeadMessageEventArgs>> leadMessageCommitted = [];
        public int ConversationSubscriptions => conversationChanged.Count;
        public int LeadSubscriptions => leadMessageCommitted.Count;
        public event EventHandler<DesktopConversationChangedEventArgs>? ConversationChanged
        {
            add { if (value is not null) conversationChanged.Add(value); }
            remove { if (value is not null && conversationChanged.LastIndexOf(value) is var index && index >= 0) conversationChanged.RemoveAt(index); }
        }
        public event EventHandler<DesktopLeadMessageEventArgs>? LeadMessageCommitted
        {
            add { if (value is not null) leadMessageCommitted.Add(value); }
            remove { if (value is not null && leadMessageCommitted.LastIndexOf(value) is var index && index >= 0) leadMessageCommitted.RemoveAt(index); }
        }
        public DesktopConversationSnapshot GetConversation() => Conversation;
        public DesktopDraftSnapshot GetDraft() => Draft;
        public void Change() { foreach (var handler in conversationChanged.ToArray()) handler(this, new(Conversation)); }
        public DesktopServiceCommandResult Result() => new(true, JsonSerializer.SerializeToElement(new
        {
            conversationId = ReplyConversationId, revision = 40,
            original = new { eventId = "original", runId = "run", sequence = 1, text = "Build café.\nKeep notes.", truncated = false, steering = false, createdAt = DateTimeOffset.UtcNow },
            laterInstructions = new[] { new { eventId = "correction", runId = "run", sequence = 10, text = "Keep source files.", truncated = false, steering = true, createdAt = DateTimeOffset.UtcNow } },
            hasOlderInstructions = false
        }));
        public Task<DesktopServiceCommandResult> ExecuteServiceCommandAsync(string operation, object arguments, CancellationToken cancellationToken = default)
        {
            if (operation != "conversations.goal") throw new Exception("Unexpected operation.");
            if (TrackTasks && Pending is not null)
                throw new InvalidOperationException("The render-only host refuses deferred service tasks.");
            Reads++; return Track(Pending ?? Task.FromResult(Result()));
        }
        public Task<DesktopOperationResult> ReplaceDraftAsync(DesktopDraftUpdate update, CancellationToken cancellationToken = default)
        {
            Updates++;
            if (Reject || update.Binding != Draft.Binding || update.ExpectedRevision != Draft.Revision)
                return Track(Task.FromResult(new DesktopOperationResult(DesktopOperationState.Rejected, "Draft changed.")));
            Draft = new(update.Binding, Draft.Revision + 1, update.Text);
            return Track(Task.FromResult(new DesktopOperationResult(DesktopOperationState.Completed)));
        }
        public Task<DesktopOperationResult> SubmitAsync(DesktopSubmission input, CancellationToken token = default) { Submissions++; throw new Exception("Unexpected submission."); }
        public Task<DesktopOperationResult> SteerAsync(DesktopSubmission input, CancellationToken token = default) => throw new Exception("Unexpected steering.");
        public Task<DesktopOperationResult> StopAsync(DesktopConversationBinding binding, CancellationToken token = default) => throw new Exception("Unexpected stop.");
        public void DismissInputGuidance() { }
        public void ReportStatus(string text) => Status = text;
        public void RefreshPresentation() { }
    }
    private sealed class InputHost : Host, IDesktopFeatureInputHostV1
    {
        private readonly List<EventHandler<DesktopFeatureInputChangedEventArgs>> inputChanged = [];
        private string slot = "", action = "";
        public int InputSubscriptions => inputChanged.Count;
        public int InputReads, Replacements;
        private readonly IReadOnlyDictionary<string, DesktopPluginFeatureRequirementV1>? renderRequirements;
        private readonly Dictionary<string, DesktopFeatureInputStateV1> renderStates = new(StringComparer.Ordinal);
        private const string RenderUnavailable = "Planning unavailable in the synthetic fixture. Commitment is disabled.";
        public InputHost(IReadOnlyDictionary<string, DesktopPluginFeatureRequirementV1>? renderRequirements = null)
        { this.renderRequirements = renderRequirements; }
        public void SetRenderOriginal(string actionId, DesktopFeatureOriginalV1 original)
        {
            if (renderRequirements is null || !renderRequirements.TryGetValue(actionId, out var requirement) ||
                original.Proposal.Requirement != requirement || original.Pending ||
                original.Proposal.ExpectedChat.ConversationId != Conversation.Binding.SessionId)
                throw new InvalidOperationException("Only an exact synthetic current-chat original may be installed.");
            var previous = ReadFeatureInput(DesktopMountSlots.WorkspaceActions, actionId, Conversation.Binding);
            var state = previous with { Revision = checked(previous.Revision + 1), Original = original };
            renderStates[actionId] = state;
            PublishRenderInput(state);
        }
        private void PublishRenderInput(DesktopFeatureInputStateV1 state)
        {
            foreach (var handler in inputChanged.ToArray()) handler(this, new(state.Slot, state.ActionId, state.Revision));
        }
        public event EventHandler<DesktopFeatureInputChangedEventArgs>? FeatureInputChanged
        {
            add { if (value is not null) inputChanged.Add(value); }
            remove { if (value is not null && inputChanged.LastIndexOf(value) is var index && index >= 0) inputChanged.RemoveAt(index); }
        }
        public DesktopFeatureInputStateV1 ReadFeatureInput(string slot, string actionId, DesktopConversationBinding binding)
        {
            if (binding != Conversation.Binding) throw new InvalidOperationException("Controlled binding changed.");
            this.slot = slot; action = actionId; InputReads++;
            if (renderRequirements is null)
                return new(slot, actionId, 0, null, null, false, "Planning unavailable in the controlled fixture.");
            if (slot != DesktopMountSlots.WorkspaceActions || !renderRequirements.ContainsKey(actionId))
                throw new InvalidOperationException("Unexpected synthetic Planning action.");
            return renderStates.TryGetValue(actionId, out var state) ? state :
                new(slot, actionId, 0, null, null, false, RenderUnavailable);
        }
        public DesktopFeatureInputStateV1 ReplaceFeatureInput(DesktopFeatureInputUpdateV1 update)
        {
            Replacements++;
            if (renderRequirements is null) throw new InvalidOperationException("Unexpected Planning input mutation.");
            var state = ReadFeatureInput(update.Slot, update.ActionId, update.Binding);
            if (update.Binding != Conversation.Binding || update.ExpectedRevision != state.Revision)
                throw new InvalidOperationException("The synthetic input revision or binding changed.");
            var revision = checked(state.Revision + 1);
            state = state with { Revision = revision, Draft = new(revision, update.Binding, update.Summary, update.Arguments.Clone()),
                CanCommitDraft = false, Reason = RenderUnavailable };
            renderStates[update.ActionId] = state;
            PublishRenderInput(state);
            return state;
        }
        public void InputChanged() { foreach (var handler in inputChanged.ToArray()) handler(this, new(slot, action, 0)); }
    }

}
