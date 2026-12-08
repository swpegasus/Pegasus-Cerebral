using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Threading;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Integrator;

public sealed partial class IntegratorWindow
{
    /// <summary>Deterministic controller/native-field checks; synthetic service, no network or saved settings.</summary>
    public async Task<int> CheckSettingsAutoSaveAsync()
    {
        Dispatcher.VerifyAccess();
        if (SynchronizationContext.Current is not DispatcherSynchronizationContext)
            throw new InvalidOperationException("Run settings autosave checks from an active WPF dispatcher callback.");
        _ = new WindowInteropHelper(this).EnsureHandle();
        if (IsVisible || IsLoaded) throw new InvalidOperationException("Settings autosave checks require an unshown owner window.");

        var checks = 0;
        void Check(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); checks++; }
        static HostSettings Copy(HostSettings value) => CerebralJson.Read<HostSettings>(CerebralJson.Element(value));
        static async Task WaitUntilAsync(Func<bool> predicate)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!predicate()) await Task.Delay(5, deadline.Token);
        }

        var backend = new HostSettings { Revision = 10, QueueCapacity = 32, AccessKey = "synthetic-owner-access-key" };
        var saves = 0; var adopted = 0; var candidateRevisions = new List<int>();
        var statuses = new List<ExpectedRevisionAutoSaveStatus>();
        var delayRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var form = new FieldsDialog(this, "Autosave fixture").Add("capacity", "Capacity", "32");
        await using var controller = new ExpectedRevisionAutoSave<HostSettings>(Copy(backend),
            baseline =>
            {
                var candidate = Copy(baseline);
                candidate.QueueCapacity = form.Number("capacity", 1, 1000);
                return candidate;
            },
            (candidate, token) =>
            {
                token.ThrowIfCancellationRequested(); saves++; candidateRevisions.Add(candidate.Revision);
                if (candidate.Revision != backend.Revision)
                    throw new SettingsRevisionConflictException("The service settings changed elsewhere. The draft remains visible and was not applied.");
                backend = Copy(candidate); backend.Revision++;
                return Task.FromResult(Copy(backend));
            },
            _ => adopted++,
            status => { statuses.Add(status); form.SetInlineStatus(status.Message, status.Phase is ExpectedRevisionAutoSavePhase.Invalid or ExpectedRevisionAutoSavePhase.Conflict or ExpectedRevisionAutoSavePhase.Failed); },
            TimeSpan.FromSeconds(30), wait: (_, token) => delayRelease.Task.WaitAsync(token));
        form.WhenAnyInputChanged(controller.Changed).ConfigureSubmitAsync("Done", controller.FlushAsync);

        form.SetValue("capacity", "not-a-number");
        Check(!await controller.FlushAsync() && saves == 0 && backend.QueueCapacity == 32 &&
              form.Value("capacity") == "not-a-number" && statuses[^1].Phase == ExpectedRevisionAutoSavePhase.Invalid && form.InlineStatusIsError,
            "invalid draft remains visible while the last valid service value stays active");

        delayRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        form.SetValue("capacity", "40");
        form.SetValue("capacity", "41");
        delayRelease.TrySetResult();
        await WaitUntilAsync(() => saves == 1 && statuses[^1].Phase == ExpectedRevisionAutoSavePhase.Saved);
        Check(backend.QueueCapacity == 41 && backend.Revision == 11 && candidateRevisions.SequenceEqual([10]) && adopted == 1,
            "rapid valid edits debounce to one exact expected-revision save and adopt its acknowledged revision");

        backend.QueueCapacity = 88; backend.Revision++;
        delayRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        form.SetValue("capacity", "42");
        delayRelease.TrySetResult();
        await WaitUntilAsync(() => statuses[^1].Phase == ExpectedRevisionAutoSavePhase.Conflict);
        Check(saves == 2 && candidateRevisions[^1] == 11 && backend.QueueCapacity == 88 && backend.Revision == 12 &&
              form.Value("capacity") == "42" && form.InlineStatusIsError,
            "a concurrent revision wins without overwriting or hiding the local draft");
        form.SetValue("capacity", "43");
        Check(!await controller.FlushAsync() && saves == 2 && backend.QueueCapacity == 88,
            "a conflicted editor stays blocked instead of retrying against an unknown newer baseline");
        form.DiscardDraftAndClose();

        var closeBackend = new HostSettings { Revision = 20, QueueCapacity = 20, AccessKey = "synthetic-owner-access-key" };
        var closeSaves = 0;
        var closeForm = new FieldsDialog(this, "Close fixture").Add("capacity", "Capacity", "20");
        var neverDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var closeController = new ExpectedRevisionAutoSave<HostSettings>(Copy(closeBackend),
            baseline => { var value = Copy(baseline); value.QueueCapacity = closeForm.Number("capacity", 1, 1000); return value; },
            (candidate, token) =>
            {
                token.ThrowIfCancellationRequested(); closeSaves++;
                closeBackend = Copy(candidate); closeBackend.Revision++;
                return Task.FromResult(Copy(closeBackend));
            }, _ => { }, status => closeForm.SetInlineStatus(status.Message, status.Phase == ExpectedRevisionAutoSavePhase.Invalid),
            TimeSpan.FromMinutes(1), wait: (_, token) => neverDelay.Task.WaitAsync(token));
        closeForm.WhenAnyInputChanged(closeController.Changed).ConfigureSubmitAsync("Done", closeController.FlushAsync);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        closeForm.Closed += (_, _) => closed.TrySetResult();
        _ = new WindowInteropHelper(closeForm).EnsureHandle();
        closeForm.SetValue("capacity", "21");
        closeForm.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(closeSaves == 1 && closeBackend.QueueCapacity == 21 && closeBackend.Revision == 21,
            "closing a valid editor flushes a change still inside the debounce interval");

        var previousDispatch = registrationCommandOverride;
        var previousDialog = registrationDialogOverride;
        var previousSettings = settings;
        var previousSettingsEpoch = settingsConnectionEpoch;
        try
        {
            var service = new HostSettings
            {
                Revision = 30, AccessKey = "synthetic-owner-access-key", QueueCapacity = 32,
                ProjectsDirectory = @"C:\Fixture\Projects", ModelDirectory = @"C:\Fixture\Models",
                SharedDirectory = @"C:\Fixture\Shared"
            };
            var commandSaves = 0; var expectedRevisions = new List<int>();
            registrationCommandOverride = (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (request.Operation == "settings.get") return Task.FromResult(CommandResult.Ok(Copy(service)));
                if (request.Operation != "settings.save") return Task.FromResult(CommandResult.Fail("Unexpected fixture command."));
                var candidate = CerebralJson.Read<HostSettings>(request.Arguments);
                commandSaves++; expectedRevisions.Add(candidate.Revision);
                if (candidate.Revision != service.Revision) return Task.FromResult(CommandResult.Fail("Service settings changed while this copy was open. Refresh and apply the intended change again."));
                if (candidate.ModelDirectory == "relative") return Task.FromResult(CommandResult.Fail("Model directory must be an absolute service-accessible path."));
                service = Copy(candidate); service.Revision++;
                return Task.FromResult(CommandResult.Ok(Copy(service)));
            };
            registrationDialogOverride = dialog =>
            {
                dialog.SetValue("capacity", "44");
                dialog.SetValue("memory", "2048");
                dialog.SetValue("processorMaximum", "3");
                dialog.SetValue("processors", "5, 1, 3");
                dialog.SetValue("workflowExpiry", "14");
                return true;
            };
            await EditQueueSettings();
            Check(commandSaves == 1 && expectedRevisions.SequenceEqual([30]) && service.QueueCapacity == 44 &&
                  service.ReservedMemoryMb == 2048 && service.MaxLogicalProcessorCount == 3 &&
                  service.WorkflowIdleExpiryDays == 14 &&
                  service.AllowedLogicalProcessors.SequenceEqual([1, 3, 5]) && settings.Revision == 31,
                "the existing Queues and limits editor uses one autosaved private snapshot and adopts the acknowledged service result");

            FieldsDialog? invalidProcessorDraft = null;
            registrationDialogOverride = dialog =>
            {
                invalidProcessorDraft = dialog;
                dialog.SetValue("processors", "1, 1");
                return true;
            };
            await EditQueueSettings();
            Check(commandSaves == 1 && invalidProcessorDraft is { InlineStatusIsError: true } processorDraft &&
                  processorDraft.Value("processors") == "1, 1" &&
                  processorDraft.InlineStatusText.Contains("duplicates", StringComparison.Ordinal),
                "the processor-list editor retains an invalid duplicate draft and explains it without sending a settings mutation");

            registrationDialogOverride = dialog =>
            {
                dialog.SetValue("projects", @"C:\Fixture\NewProjects");
                dialog.SetValue("runtime", @"C:\Fixture\llama-server.exe");
                return true;
            };
            await EditRepositorySettings();
            Check(commandSaves == 2 && expectedRevisions.SequenceEqual([30, 31]) &&
                  service.ProjectsDirectory == @"C:\Fixture\NewProjects" && service.LlamaServerPath == @"C:\Fixture\llama-server.exe" && settings.Revision == 32,
                "the existing Folders and runtime editor composes on the latest acknowledged revision without a parallel settings store");

            FieldsDialog? invalidFolderDraft = null;
            registrationDialogOverride = dialog =>
            {
                invalidFolderDraft = dialog;
                dialog.SetValue("models", "relative");
                return true;
            };
            await EditRepositorySettings();
            Check(commandSaves == 3 && service.Revision == 32 && invalidFolderDraft is { } invalidDraft &&
                  invalidDraft.Value("models") == "relative" && invalidDraft.InlineStatusIsError &&
                  invalidDraft.InlineStatusText.Contains("absolute", StringComparison.Ordinal),
                "service-side folder validation is shown inline without replacing the typed draft or acknowledged settings");

            var resourceSnapshot = Copy(service);
            registrationDialogOverride = dialog =>
            {
                dialog.SetValue("timeout", "3600");
                dialog.SetSelection("action", "assume");
                return true;
            };
            await EditQuestionSettings();
            Check(commandSaves == 4 && service.Revision == 33 && settings.Revision == 33 &&
                  service.QuestionTimeoutSeconds == 3600 && service.QuestionTimeoutAction == "assume" &&
                  service.QueueCapacity == resourceSnapshot.QueueCapacity &&
                  service.ReservedMemoryMb == resourceSnapshot.ReservedMemoryMb &&
                  service.JobHistoryLimit == resourceSnapshot.JobHistoryLimit &&
                  service.EngineEventHistoryMegabytes == resourceSnapshot.EngineEventHistoryMegabytes,
                "the focused question editor saves the current revision without changing capacity or retention settings");

            FieldsDialog? invalidQuestionDraft = null;
            registrationDialogOverride = dialog =>
            {
                invalidQuestionDraft = dialog;
                dialog.SetValue("timeout", "86401");
                return true;
            };
            await EditQuestionSettings();
            Check(commandSaves == 4 && service.Revision == 33 &&
                  invalidQuestionDraft is { InlineStatusIsError: true } questionDraft &&
                  questionDraft.Value("timeout") == "86401" && service.QuestionTimeoutSeconds == 3600,
                "an out-of-range question timeout stays visible and is not submitted");

            registrationDialogOverride = dialog =>
            {
                dialog.SetValue("history", "12");
                dialog.SetValue("days", "4");
                dialog.SetValue("activity", "200");
                dialog.SetValue("activityDays", "7");
                dialog.SetValue("engineEvents", "432");
                dialog.SetValue("engineMegabytes", "8");
                dialog.SetValue("engineDays", "9");
                dialog.SetSelection("cacheDiagnostics", "enabled");
                dialog.SetValue("cacheThreshold", "9");
                return true;
            };
            await EditRetentionSettings();
            Check(commandSaves == 5 && service.Revision == 34 && settings.Revision == 34 &&
                  service.JobHistoryLimit == 12 && service.JobHistoryDays == 4 &&
                  service.ActivityHistoryLimit == 200 && service.ActivityHistoryDays == 7 &&
                  service.EngineEventHistoryLimit == 432 && service.EngineEventHistoryMegabytes == 8 &&
                  service.EngineEventHistoryDays == 9 && service.PromptCacheDiagnosticsEnabled &&
                  service.PromptCacheDiagnosticsChangePercentagePoints == 9 &&
                  service.QueueCapacity == resourceSnapshot.QueueCapacity &&
                  service.MaxConcurrentJobs == resourceSnapshot.MaxConcurrentJobs &&
                  service.ReservedMemoryMb == resourceSnapshot.ReservedMemoryMb &&
                  service.QuestionTimeoutSeconds == 3600 && service.QuestionTimeoutAction == "assume",
                "the focused retention editor saves only history and collection fields on the latest acknowledged revision");

            FieldsDialog? invalidRetentionDraft = null;
            registrationDialogOverride = dialog =>
            {
                invalidRetentionDraft = dialog;
                dialog.SetValue("activityDays", "0");
                return true;
            };
            await EditRetentionSettings();
            Check(commandSaves == 5 && service.Revision == 34 &&
                  invalidRetentionDraft is { InlineStatusIsError: true } retentionDraft &&
                  retentionDraft.Value("activityDays") == "0" && service.ActivityHistoryDays == 7,
                "an invalid retention draft cannot silently replace the saved history settings");

            var serviceForm = CreateServiceSettingsForm(service);
            serviceForm.SetValue("name", "Renamed fixture worker");
            var ordinaryCandidate = ServiceSettingsCandidate(service, serviceForm);
            var expectedOrdinaryCandidate = Copy(service);
            expectedOrdinaryCandidate.Name = "Renamed fixture worker";
            Check(CerebralJson.Element(ordinaryCandidate).GetRawText() == CerebralJson.Element(expectedOrdinaryCandidate).GetRawText() &&
                  ordinaryCandidate.AccessKey == service.AccessKey && commandSaves == 5,
                "the actual ordinary service editor preserves credentials and every unrelated setting while preparing a name edit");

            // The same native resource form/candidate/save path, with raw synthetic reply shapes.
            var policyService = Copy(service);
            var policySaves = 0; var unexpectedPolicyCommands = 0;
            var getShape = "current"; var saveShape = "current";
            var policyForms = new List<FieldsDialog>();
            static JsonElement PolicyReply(HostSettings value, string shape)
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(CerebralJson.Element(value).GetRawText())!.AsObject();
                if (shape == "nonobject") return JsonSerializer.SerializeToElement(new[] { 1 });
                switch (shape)
                {
                    case "missing": node.Remove(OwnedContextAdmissionField); break;
                    case "null": node[OwnedContextAdmissionField] = null; break;
                    case "alias":
                        node["OwnedContextAdmissionLimit"] = node[OwnedContextAdmissionField]?.DeepClone();
                        node.Remove(OwnedContextAdmissionField); break;
                    case "ambiguous": node["OwnedContextAdmissionLimit"] = 64; break;
                    case "zero": node[OwnedContextAdmissionField] = 0; break;
                    case "negative": node[OwnedContextAdmissionField] = -1; break;
                    case "text": node[OwnedContextAdmissionField] = "70"; break;
                    case "overflow": node[OwnedContextAdmissionField] = 2147483648L; break;
                    case "fraction": node[OwnedContextAdmissionField] = 1.5; break;
                    case "object": node[OwnedContextAdmissionField] = new System.Text.Json.Nodes.JsonObject { ["limit"] = 70 }; break;
                    case "wrong-value": node[OwnedContextAdmissionField] = 71; break;
                    case "wrong-revision": node["revision"] = value.Revision - 1; break;
                    case "revision-alias":
                        node["Revision"] = node["revision"]?.DeepClone(); node.Remove("revision"); break;
                    case "duplicate":
                        using (var duplicate = JsonDocument.Parse(node.ToJsonString()[..^1] + ",\"ownedContextAdmissionLimit\":64}"))
                            return duplicate.RootElement.Clone();
                }
                return JsonSerializer.SerializeToElement(node);
            }
            static IEnumerable<System.Windows.DependencyObject> PolicyElements(System.Windows.DependencyObject root)
            {
                yield return root;
                foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>())
                    foreach (var descendant in PolicyElements(child)) yield return descendant;
            }
            static System.Windows.Controls.TextBox PolicyBox(FieldsDialog dialog) =>
                PolicyElements(dialog).OfType<System.Windows.Controls.TextBox>().Single(input =>
                    System.Windows.Automation.AutomationProperties.GetAutomationId(input) == OwnedContextAdmissionField);
            void CheckPolicyPeer(FieldsDialog dialog)
            {
                var input = PolicyBox(dialog);
                // Fixture-only unshown direct-peer preparation, not product initialization
                // or shown/external-UIA accessibility proof. Keep the real dialog/control objects.
                if (dialog.Content is not System.Windows.FrameworkElement root ||
                    dialog.IsVisible || System.Windows.PresentationSource.FromVisual(root) is not null)
                    throw new InvalidOperationException("Policy peer checks require the unshown detached dialog content.");
                if (System.Windows.Automation.AutomationProperties.GetLabeledBy(input) is not System.Windows.Controls.TextBlock attachedCaption ||
                    attachedCaption.Text != OwnedContextAdmissionCaption || !PolicyElements(root).Contains(attachedCaption))
                    throw new InvalidOperationException("The actual owned-limit input must retain its expected caption in this content root.");
                root.Measure(new System.Windows.Size(800, 1100));
                root.Arrange(new System.Windows.Rect(0, 0, 800, 1100));
                root.UpdateLayout();
                var captionPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(attachedCaption)
                    ?? throw new InvalidOperationException("The unshown owned-limit caption peer is unavailable.");
                if (captionPeer is not System.Windows.Automation.Peers.UIElementAutomationPeer captionElementPeer ||
                    !ReferenceEquals(captionElementPeer.Owner, attachedCaption) || captionPeer.GetName() != OwnedContextAdmissionCaption)
                    throw new InvalidOperationException("The actual caption peer must expose the expected caption object and name.");
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(input)
                    ?? throw new InvalidOperationException("The owned-limit input peer is unavailable.");
                var label = peer.GetLabeledBy() as System.Windows.Automation.Peers.UIElementAutomationPeer;
                Check(peer.GetAutomationId() == OwnedContextAdmissionField && peer.GetName() == OwnedContextAdmissionCaption &&
                      label?.Owner is System.Windows.Controls.TextBlock caption && caption.Text == OwnedContextAdmissionCaption &&
                      ReferenceEquals(System.Windows.Automation.AutomationProperties.GetLabeledBy(input), caption),
                    "the actual policy input peer exposes its constant ID/name and the real caption, independent of entered text");
            }
            void ResetPolicy(int? limit, string shape = "current")
            {
                policyService.Revision += 10;
                policyService.OwnedContextAdmissionLimit = limit;
                getShape = shape; saveShape = "current"; policySaves = 0;
            }
            registrationCommandOverride = (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (request.Operation == "settings.get")
                    return Task.FromResult(new CommandResult(true, PolicyReply(Copy(policyService), getShape)));
                if (request.Operation != "settings.save")
                {
                    unexpectedPolicyCommands++;
                    return Task.FromResult(CommandResult.Fail("Unexpected policy fixture command."));
                }
                policySaves++;
                var candidate = CerebralJson.Read<HostSettings>(request.Arguments);
                if (saveShape == "conflict" || candidate.Revision != policyService.Revision)
                    return Task.FromResult(CommandResult.Fail("Service settings changed while this copy was open. Refresh and apply the intended change again."));
                if (saveShape == "validation")
                    return Task.FromResult(CommandResult.Fail("Owned-context admission limit must be positive."));
                if (saveShape == "validation-suffix")
                    return Task.FromResult(CommandResult.Fail("Owned-context admission limit must be positive. Unrecognized suffix."));
                var retained = policyService.OwnedContextAdmissionLimit;
                policyService = Copy(candidate);
                policyService.OwnedContextAdmissionLimit ??= retained;
                policyService.Revision++;
                if (saveShape == "cancel")
                    return Task.FromCanceled<CommandResult>(new CancellationToken(canceled: true));
                if (saveShape == "unknown")
                    return Task.FromException<CommandResult>(new System.IO.IOException("Synthetic acknowledgement loss."));
                if (saveShape == "binding") queueConnectionEpoch++;
                return Task.FromResult(new CommandResult(true, PolicyReply(Copy(policyService), saveShape)));
            };
            try
            {
                ResetPolicy(null);
                registrationDialogOverride = dialog =>
                {
                    policyForms.Add(dialog);
                    Check(!PolicyBox(dialog).IsReadOnly && dialog.Value(OwnedContextAdmissionField) == "" && policySaves == 0,
                        "a present null field hydrates a supported blank/default draft without writing64 or any settings");
                    CheckPolicyPeer(dialog);
                    return true;
                };
                await EditQueueSettings();
                Check(policySaves == 0 && policyService.OwnedContextAdmissionLimit is null,
                    "unchanged Done preserves supported null and performs zero saves");
                registrationDialogOverride = dialog =>
                {
                    policyForms.Add(dialog); dialog.SetValue("capacity", "45"); return true;
                };
                await EditQueueSettings();
                Check(policySaves == 1 && policyService.QueueCapacity == 45 && policyService.OwnedContextAdmissionLimit is null,
                    "an unrelated resource save does not silently materialize the initial64 policy");

                foreach (var limit in new[] { 70, int.MaxValue, 1 })
                {
                    ResetPolicy(64);
                    var untouched = Copy(policyService);
                    registrationDialogOverride = dialog =>
                    {
                        policyForms.Add(dialog);
                        Check(dialog.Value(OwnedContextAdmissionField) == "64", "a supported scalar is prefilled from the selected revision");
                        CheckPolicyPeer(dialog);
                        dialog.SetValue(OwnedContextAdmissionField, limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        CheckPolicyPeer(dialog);
                        return true;
                    };
                    await EditQueueSettings();
                    untouched.OwnedContextAdmissionLimit = limit; untouched.Revision++;
                    Check(policySaves == 1 && policyService.OwnedContextAdmissionLimit == limit &&
                          CerebralJson.Element(policyService).GetRawText() == CerebralJson.Element(untouched).GetRawText(),
                        "explicit70/maxInt32/lowered1 changes only policy and revision, preserving credentials/model/queues/retention/registered workers");
                }
                ResetPolicy(70);
                registrationDialogOverride = dialog =>
                {
                    policyForms.Add(dialog); dialog.SetValue(OwnedContextAdmissionField, ""); return true;
                };
                await EditQueueSettings();
                Check(policySaves == 1 && policyService.OwnedContextAdmissionLimit == 70,
                    "clearing the field preserves the cloned current scalar instead of resetting or removing it");

                foreach (var invalid in new[] { "0", "-1", "not-a-number", "2147483648" })
                {
                    ResetPolicy(64);
                    FieldsDialog? invalidPolicy = null;
                    registrationDialogOverride = dialog =>
                    {
                        policyForms.Add(dialog); invalidPolicy = dialog;
                        dialog.SetValue(OwnedContextAdmissionField, invalid); return true;
                    };
                    await EditQueueSettings();
                    Check(policySaves == 0 && policyService.OwnedContextAdmissionLimit == 64 &&
                          invalidPolicy is { InlineStatusIsError: true } invalidForm && invalidForm.Value(OwnedContextAdmissionField) == invalid,
                        "nonpositive/noninteger/overflow input stays visible and is rejected before dispatch");
                }

                ResetPolicy(null, "missing");
                registrationDialogOverride = dialog =>
                {
                    policyForms.Add(dialog);
                    Check(PolicyBox(dialog).IsReadOnly && dialog.Value(OwnedContextAdmissionField) == "",
                        "a historical Worker missing the raw property is unavailable/read-only without version guessing");
                    dialog.SetValue("capacity", "46"); return true;
                };
                await EditQueueSettings();
                Check(policySaves == 1 && policyService.QueueCapacity == 46 && policyService.OwnedContextAdmissionLimit is null,
                    "other known resource settings remain usable on a Worker that does not report policy support");
                ResetPolicy(null, "missing");
                FieldsDialog? unsupportedPolicy = null;
                registrationDialogOverride = dialog =>
                {
                    policyForms.Add(dialog); unsupportedPolicy = dialog;
                    dialog.SetValue(OwnedContextAdmissionField, "70"); return true;
                };
                await EditQueueSettings();
                Check(policySaves == 0 && unsupportedPolicy is { InlineStatusIsError: true } unsupported &&
                      unsupported.Value(OwnedContextAdmissionField) == "70",
                    "even a programmatic edit of an unsupported field cannot become a falsely successful70 save");

                foreach (var shape in new[] { "alias", "ambiguous", "duplicate", "zero", "negative", "text", "overflow", "fraction", "object", "nonobject", "revision-alias" })
                {
                    ResetPolicy(64, shape);
                    var opened = false;
                    registrationDialogOverride = dialog => { opened = true; policyForms.Add(dialog); return true; };
                    var refused = false;
                    try { await EditQueueSettings(); }
                    catch (InvalidOperationException) { refused = true; }
                    Check(refused && !opened && policySaves == 0 && policyService.OwnedContextAdmissionLimit == 64,
                        "aliased/duplicate/malformed/nonpositive raw policy snapshots never advertise support or repair data on save");
                }

                // Reuse the actual native form, candidate builder and save delegate while keeping
                // the existing controller alive to verify its conflict/unconfirmed replay gates.
                foreach (var acknowledgement in new[] { "missing", "null", "wrong-value", "wrong-revision", "alias", "duplicate", "revision-alias", "cancel", "unknown", "conflict", "validation", "validation-suffix", "binding" })
                {
                    ResetPolicy(64);
                    var epoch = queueConnectionEpoch;
                    var session = await BeginRegistrationEditAsync();
                    var policyForm = CreateQueueSettingsForm(session); policyForms.Add(policyForm);
                    var priorAdopted = CerebralJson.Element(settings).GetRawText();
                    var states = new List<ExpectedRevisionAutoSaveStatus>();
                    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await using var policyController = new ExpectedRevisionAutoSave<HostSettings>(Copy(session.Settings),
                        baseline => QueueSettingsCandidate(session, baseline, policyForm),
                        (candidate, token) => SaveHostSettingsSnapshotAsync(session, candidate, token),
                        _ => { }, state => { states.Add(state); policyForm.SetInlineStatus(state.Message,
                            state.Phase is ExpectedRevisionAutoSavePhase.Invalid or ExpectedRevisionAutoSavePhase.Conflict or ExpectedRevisionAutoSavePhase.Failed); },
                        TimeSpan.FromSeconds(30), wait: (_, token) => waiting.Task.WaitAsync(token));
                    policyForm.WhenAnyInputChanged(policyController.Changed).ConfigureSubmitAsync("Done", policyController.FlushAsync);
                    saveShape = acknowledgement;
                    policyForm.SetValue(OwnedContextAdmissionField, "70");
                    try
                    {
                        Check(!await policyController.FlushAsync() && policySaves == 1 &&
                              policyForm.Value(OwnedContextAdmissionField) == "70" && policyForm.InlineStatusIsError &&
                              CerebralJson.Element(settings).GetRawText() == priorAdopted,
                            "an unconfirmed/rejected/stale-binding policy save retains the actual draft without adopting its reply");
                        var expectedPhase = acknowledgement is "conflict" or "binding" ? ExpectedRevisionAutoSavePhase.Conflict :
                            acknowledgement == "validation" ? ExpectedRevisionAutoSavePhase.Invalid : ExpectedRevisionAutoSavePhase.Failed;
                        Check(states[^1].Phase == expectedPhase &&
                              (expectedPhase != ExpectedRevisionAutoSavePhase.Failed || policyForm.InlineStatusText.Contains("unconfirmed", StringComparison.Ordinal)),
                            "only exact known precommit validation/conflict is classified as such; bad or lost acknowledgements remain unconfirmed");
                        if (expectedPhase != ExpectedRevisionAutoSavePhase.Invalid)
                        {
                            policyForm.SetValue(OwnedContextAdmissionField, "71");
                            Check(!await policyController.FlushAsync() && policySaves == 1 &&
                                  policyForm.Value(OwnedContextAdmissionField) == "71",
                                "changing/Flushing a conflicted or unconfirmed draft cannot replay the policy mutation");
                        }
                    }
                    finally { queueConnectionEpoch = epoch; }
                }

                ResetPolicy(64);
                var cancelSession = await BeginRegistrationEditAsync();
                var cancelForm = CreateQueueSettingsForm(cancelSession); policyForms.Add(cancelForm);
                var cancelWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var cancelled = new CancellationTokenSource();
                await using (var cancelController = new ExpectedRevisionAutoSave<HostSettings>(Copy(cancelSession.Settings),
                    baseline => QueueSettingsCandidate(cancelSession, baseline, cancelForm),
                    (candidate, token) => SaveHostSettingsSnapshotAsync(cancelSession, candidate, token),
                    _ => { }, _ => { }, TimeSpan.FromSeconds(30), cancellationToken: cancelled.Token,
                    wait: (_, token) => cancelWait.Task.WaitAsync(token)))
                {
                    cancelForm.WhenAnyInputChanged(cancelController.Changed);
                    cancelForm.SetValue(OwnedContextAdmissionField, "70");
                    cancelled.Cancel();
                    Check(!await cancelController.FlushAsync() && policySaves == 0,
                        "caller cancellation before dispatch does not send an owned-policy update");
                }

                ResetPolicy(64);
                var priorEpoch = queueConnectionEpoch;
                registrationDialogOverride = dialog =>
                {
                    policyForms.Add(dialog); dialog.SetValue(OwnedContextAdmissionField, "70");
                    queueConnectionEpoch++; return true;
                };
                var connectionRefused = false;
                try { await EditQueueSettings(); }
                catch (InvalidOperationException) { connectionRefused = true; }
                finally { queueConnectionEpoch = priorEpoch; }
                Check(connectionRefused && policySaves == 0 && policyService.OwnedContextAdmissionLimit == 64,
                    "a connection change before submit cannot apply the draft or its support observation to another Worker");
                Check(unexpectedPolicyCommands == 0, "policy edits issue only existing settings get/save, never model/worker lifecycle/queue/provider commands");
            }
            finally
            {
                foreach (var policyForm in policyForms) policyForm.DiscardDraftAndClose();
            }

        }
        finally
        {
            registrationCommandOverride = previousDispatch;
            registrationDialogOverride = previousDialog;
            settingsConnectionEpoch = -1;
            AdoptRegistrationSettings(previousSettings, queueConnectionEpoch);
            settingsConnectionEpoch = previousSettingsEpoch == queueConnectionEpoch ? previousSettingsEpoch : -1;
        }

        Console.WriteLine(JsonSerializer.Serialize(new { success = true, settingsAutoSaveChecks = checks,
            evidence = "deterministic revision controller and native FieldsDialog events", serviceCommandsExecuted = false,
            networkUsed = false, windowShown = false }));
        return checks;
    }

    private sealed class OwnedContextFormRenderState
    {
        public string Evidence { get; } = "synthetic software/offscreen actual form, unshown native owner handle and direct peers; not shown or external UIA";
        public bool Success { get; set; }
        public int Checks { get; set; }
        public int SettingsGets { get; set; }
        public int SettingsSavesAttempted { get; set; }
        public int OtherCommandsAttempted { get; set; }
        public int Dialogs { get; set; }
        public int ScrollAdjustments { get; set; }
        public bool OriginalSettled { get; set; }
        public bool OverridesRestored { get; set; }
        public bool FormClosed { get; set; }
        public bool OwnerHandleInitialized { get; set; }
        public bool OwnerClosed { get; set; }
        public bool ApplicationShutdown { get; set; }
        public bool NetworkUsed { get; } = false;
        public bool WindowShown { get; } = false;
        public string Check { get; set; } = "initialization";
        public List<object> Geometry { get; } = [];
        public object? Pixels { get; set; }
        public List<object> Failures { get; } = [];
    }

    // This separate mode never invokes the 90-check suite or normal desktop startup.
    // Its only artifacts and path binding belong to the explicitly supplied fresh directory.
    internal static int RunOwnedContextFormRender(string outputDirectory)
    {
        if (System.Windows.Media.RenderOptions.ProcessRenderMode != System.Windows.Interop.RenderMode.SoftwareOnly)
            throw new InvalidOperationException("The form capture requires process-local software rendering before WPF construction.");
        var directory = RequireFreshOwnedContextRenderDirectory(outputDirectory);
        var state = new OwnedContextFormRenderState();
        var failures = new List<Exception>();
        void Failed(string phase, Exception error)
        {
            failures.Add(error);
            state.Failures.Add(new { phase, check = state.Check, kind = error is OperationCanceledException ? "canceled" :
                error is System.IO.IOException ? "io" : error is UnauthorizedAccessException ? "access" :
                error is InvalidOperationException ? "invalid-operation" : "other" });
        }

        System.Windows.Application? app = null;
        try
        {
            var catalogRoot = System.IO.Path.Combine(directory, "catalog-not-created");
            var pluginDataRoot = System.IO.Path.Combine(directory, "plugin-data-not-created");
            DesktopInstancePaths.UseAttachedExisting(directory, AppContext.BaseDirectory);
            app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            Ui.ApplyTheme(app, AppearanceThemePolicy.Light, observeSystemPreferences: false);
            var application = app;
            application.Dispatcher.BeginInvoke(new Action(async () =>
            {
                IntegratorWindow? owner = null;
                EventHandler closed = (_, _) => state.OwnerClosed = true;
                try
                {
                    state.Check = "isolated-owner-construction";
                    owner = new IntegratorWindow(persistWindowPreferences: false, isolatedSettingsFixture: true,
                        desktopPluginCatalog: new Cerebral.Desktop.Plugins.DesktopPluginCatalog(catalogRoot),
                        desktopPluginDataDirectory: pluginDataRoot, seedBundledDesktopPlugins: false);
                    owner.Closed += closed;
                    // The actual FieldsDialog requires this same owner's native handle.
                    // Keep it unshown/unloaded; only the form content is captured detached.
                    state.OwnerHandleInitialized = new WindowInteropHelper(owner).EnsureHandle() != IntPtr.Zero;
                    if (!state.OwnerHandleInitialized || owner.IsVisible || owner.IsLoaded)
                        throw new InvalidOperationException("The isolated owner handle must remain unshown and unloaded.");
                    await owner.CaptureOwnedContextFormAsync(directory, state);
                    if (owner.IsVisible || owner.IsLoaded)
                        throw new InvalidOperationException("The isolated owner must remain unshown and unloaded after capture.");
                }
                catch (Exception error) { Failed("capture", error); }
                finally
                {
                    if (owner is not null)
                    {
                        try
                        {
                            owner.Close();
                            if (!state.OwnerClosed || !owner.Lifetime.IsCancellationRequested)
                                throw new InvalidOperationException("The isolated owner did not retire its lifetime.");
                        }
                        catch (Exception error) { Failed("owner-cleanup", error); }
                        finally { owner.Closed -= closed; }
                    }
                    try { application.Shutdown(failures.Count == 0 ? 0 : 1); }
                    catch (Exception error) { Failed("application-shutdown", error); }
                }
            }));
            _ = application.Run();
        }
        catch (Exception error) { Failed("application", error); }
        finally
        {
            if (app is not null)
            {
                try
                {
                    if (!app.Dispatcher.HasShutdownFinished) app.Shutdown(failures.Count == 0 ? 0 : 1);
                    state.ApplicationShutdown = app.Dispatcher.HasShutdownFinished;
                    if (!state.ApplicationShutdown)
                        throw new InvalidOperationException("The isolated Application did not finish shutdown.");
                }
                catch (Exception error) { Failed("application-cleanup", error); }
            }
        }

        state.Success = failures.Count == 0 && state.OriginalSettled && state.OverridesRestored &&
            state.FormClosed && state.OwnerHandleInitialized && state.OwnerClosed && state.ApplicationShutdown &&
            state.SettingsGets == 1 && state.SettingsSavesAttempted == 0 && state.OtherCommandsAttempted == 0 && state.Dialogs == 1;
        if (!state.Success && failures.Count == 0)
            Failed("final-invariants", new InvalidOperationException("The isolated form capture did not settle all required invariants."));
        try
        {
            var report = JsonSerializer.SerializeToUtf8Bytes(state,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
            if (report.Length > 32 * 1024) throw new InvalidOperationException("The bounded form report exceeded its byte budget.");
            using var output = new System.IO.FileStream(System.IO.Path.Combine(directory, "owned-context-form.geometry.json"),
                System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None);
            output.Write(report);
        }
        catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0)
            throw new AggregateException("Owned-context form capture failed; primary and independent cleanup outcomes are retained.", failures);
        Console.WriteLine($"Owned-context form: {state.Checks} synthetic software/offscreen checks passed after cleanup.");
        return 0;
    }

    private static string RequireFreshOwnedContextRenderDirectory(string value)
    {
        if (!System.IO.Path.IsPathFullyQualified(value) || value.Contains('\0'))
            throw new ArgumentException("The form capture requires an absolute fresh owned directory.");
        var directory = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(value));
        if (!System.IO.Directory.Exists(directory))
            throw new ArgumentException("The fresh owned capture directory must already exist.");
        for (string? current = directory; current is not null; current = System.IO.Path.GetDirectoryName(current))
            if ((System.IO.File.GetAttributes(current) & System.IO.FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Capture output ancestry must not contain reparse points.");
        if (System.IO.Directory.EnumerateFileSystemEntries(directory).Any())
            throw new InvalidOperationException("The owned capture directory must be empty.");
        return directory;
    }

    private async Task CaptureOwnedContextFormAsync(string directory, OwnedContextFormRenderState state)
    {
        Dispatcher.VerifyAccess();
        if (SynchronizationContext.Current is not DispatcherSynchronizationContext || IsVisible || IsLoaded ||
            !isolatedSettingsPresetFixture || persistCentralSettingsLayout || !state.OwnerHandleInitialized)
            throw new InvalidOperationException("The form capture requires the isolated, unshown owner on its dispatcher.");
        var previousDispatch = registrationCommandOverride;
        var previousDialog = registrationDialogOverride;
        FieldsDialog? captured = null;
        System.Windows.FrameworkElement? content = null;
        System.Windows.Controls.Border? surface = null;
        Exception? callbackFailure = null;
        var failures = new List<Exception>();
        EventHandler closed = (_, _) => state.FormClosed = true;
        void Check(bool condition, string label)
        {
            state.Check = label;
            if (!condition) throw new InvalidOperationException(label);
            state.Checks++;
        }
        void Failed(string phase, Exception error)
        {
            failures.Add(error);
            state.Failures.Add(new { phase, check = state.Check, kind = error is OperationCanceledException ? "canceled" :
                error is System.IO.IOException ? "io" : error is InvalidOperationException ? "invalid-operation" : "other" });
        }
        try
        {
            var backend = new HostSettings
            {
                Revision = 41, AccessKey = "synthetic-form-render-no-auth", OwnedContextAdmissionLimit = 70,
                QueueCapacity = 32, PeerQueueCapacity = 16,
                MaxConcurrentJobs = 2, ReservedOwnerSlots = 1, WorkflowIdleExpiryDays = 7,
                MaxLogicalProcessorCount = 0, AllowedLogicalProcessors = [], ReservedMemoryMb = 1024,
                DefaultModelIdleMinutes = 15, MaxExecutableAttemptsPerAssignment = 3
            };
            registrationCommandOverride = (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (request.Operation == "settings.get")
                {
                    state.SettingsGets++;
                    Check(state.SettingsGets == 1 && request.ProfileId is null &&
                        request.Arguments.ValueKind == JsonValueKind.Object && !request.Arguments.EnumerateObject().Any(),
                        "one synthetic unscoped settings.get with empty arguments");
                    return Task.FromResult(new CommandResult(true, CerebralJson.Element(backend)));
                }
                if (request.Operation == "settings.save") state.SettingsSavesAttempted++;
                else state.OtherCommandsAttempted++;
                throw new InvalidOperationException("The capture refuses settings saves and every other command.");
            };
            registrationDialogOverride = dialog =>
            {
                try
                {
                    state.Dialogs++;
                    captured = dialog;
                    dialog.Closed += closed;
                    Check(state.Dialogs == 1 && !dialog.IsVisible && !dialog.IsLoaded &&
                        dialog.Content is System.Windows.FrameworkElement,
                        "one actual unshown Resources and queues form");
                    var actualContent = dialog.Content as System.Windows.FrameworkElement
                        ?? throw new InvalidOperationException("The actual form content is unavailable.");
                    content = actualContent;
                    Check(System.Windows.PresentationSource.FromVisual(actualContent) is null,
                        "actual form content has no presentation source");
                    // Only reparent the real configured content into a neutral, detached surface.
                    // The original owner has an unshown handle; no substitute fields or extra capture Window are used.
                    dialog.Content = null;
                    var renderSurface = new System.Windows.Controls.Border { Background = Ui.Surface, Child = actualContent };
                    surface = renderSurface;
                    var input = OwnedContextRenderElements(actualContent).OfType<System.Windows.Controls.TextBox>().Single(box =>
                        System.Windows.Automation.AutomationProperties.GetAutomationId(box) == OwnedContextAdmissionField);
                    Check(input.Text == "70" && !input.IsReadOnly,
                        "the real raw-supported policy input displays synthetic 70 and is editable");
                    Check(System.Windows.Automation.AutomationProperties.GetLabeledBy(input) is System.Windows.Controls.TextBlock,
                        "the real policy input has its actual separate caption");
                    var caption = System.Windows.Automation.AutomationProperties.GetLabeledBy(input) as System.Windows.Controls.TextBlock
                        ?? throw new InvalidOperationException("The actual policy caption is unavailable.");
                    Check(caption.Text == OwnedContextAdmissionCaption && OwnedContextRenderElements(actualContent).Contains(caption),
                        "the real caption retains its constant descriptive text and content ownership");
                    var heading = OwnedContextRenderElements(actualContent).OfType<System.Windows.Controls.TextBlock>()
                        .Single(text => text.Text == "Resources & queues");
                    var help = OwnedContextRenderElements(actualContent).OfType<System.Windows.Controls.TextBlock>()
                        .Single(text => text.Text.Contains("This identity policy admits NEW retained Coordinator and worker identities.", StringComparison.Ordinal));
                    var done = OwnedContextRenderElements(actualContent).OfType<System.Windows.Controls.Button>()
                        .Single(button => button.Content as string == "Done");
                    var discard = OwnedContextRenderElements(actualContent).OfType<System.Windows.Controls.Button>()
                        .Single(button => button.Content as string == "Discard unsaved draft");
                    var scroller = OwnedContextRenderElements(actualContent).OfType<System.Windows.Controls.ScrollViewer>().Single();
                    ObserveOwnedContextFormLayout(renderSurface, input, caption, heading, help, done, discard, scroller, 800, state, Check);
                    state.Check = "create-new-fixed-component-png";
                    SaveOffscreenSettingsCapture(renderSurface, new System.Windows.Size(800, 1100),
                        System.IO.Path.Combine(directory, "owned-context-form.png"), createNew: true);
                    QualifyOwnedContextFormPixels(directory, state, Check);
                    ObserveOwnedContextFormLayout(renderSurface, input, caption, heading, help, done, discard, scroller, 420, state, Check);
                    return false; // No Done/submit/flush, edit, commit or backend call.
                }
                catch (Exception error)
                {
                    // Retain this exact callback failure before await-using disposal can replace it.
                    callbackFailure = error;
                    throw;
                }
            };

            var original = EditQueueSettings();
            try { await original; }
            finally { state.OriginalSettled = original.IsCompleted; }
            Check(state.SettingsGets == 1 && state.SettingsSavesAttempted == 0 &&
                state.OtherCommandsAttempted == 0 && state.Dialogs == 1,
                "capture settled exactly one synthetic read and no save or other operation");
        }
        catch (Exception error)
        {
            if (callbackFailure is not null)
            {
                Failed("callback", callbackFailure);
                if (!ReferenceEquals(callbackFailure, error)) Failed("original-or-disposal", error);
            }
            else Failed("form", error);
        }
        finally
        {
            // Each cleanup runs even when rendering, peers or another cleanup failed.
            try
            {
                registrationCommandOverride = previousDispatch;
                registrationDialogOverride = previousDialog;
                state.OverridesRestored = ReferenceEquals(registrationCommandOverride, previousDispatch) &&
                    ReferenceEquals(registrationDialogOverride, previousDialog);
            }
            catch (Exception error) { Failed("override-cleanup", error); }
            try
            {
                if (surface is not null) surface.Child = null;
                if (captured is not null && content is not null) captured.Content = content;
            }
            catch (Exception error) { Failed("content-cleanup", error); }
            try
            {
                if (captured is not null)
                {
                    captured.DiscardDraftAndClose();
                    Check(state.FormClosed, "the actual configured form closed without submitting");
                }
            }
            catch (Exception error) { Failed("form-cleanup", error); }
            finally { if (captured is not null) captured.Closed -= closed; }
        }
        if (failures.Count != 0)
            throw new AggregateException("The original form operation and independent cleanup failures are retained.", failures);
    }

    private static IReadOnlyList<System.Windows.DependencyObject> OwnedContextRenderElements(System.Windows.DependencyObject root)
    {
        var result = new List<System.Windows.DependencyObject>();
        var pending = new Stack<System.Windows.DependencyObject>();
        var seen = new HashSet<System.Windows.DependencyObject>();
        pending.Push(root);
        while (pending.TryPop(out var item))
        {
            if (!seen.Add(item)) continue;
            if (result.Count == 256) throw new InvalidOperationException("The synthetic form tree exceeded its component bound.");
            result.Add(item);
            foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(item).OfType<System.Windows.DependencyObject>())
                pending.Push(child);
        }
        return result;
    }

    private static void ObserveOwnedContextFormLayout(System.Windows.FrameworkElement root,
        System.Windows.Controls.TextBox input, System.Windows.Controls.TextBlock caption,
        System.Windows.Controls.TextBlock heading, System.Windows.Controls.TextBlock help,
        System.Windows.Controls.Button done, System.Windows.Controls.Button discard,
        System.Windows.Controls.ScrollViewer scroller, int width, OwnedContextFormRenderState state,
        Action<bool, string> check)
    {
        root.Measure(new System.Windows.Size(width, 1100));
        root.Arrange(new System.Windows.Rect(0, 0, width, 1100));
        root.UpdateLayout();
        System.Windows.Rect Bounds(System.Windows.FrameworkElement element) =>
            element.TransformToAncestor(root).TransformBounds(new System.Windows.Rect(new System.Windows.Point(), element.RenderSize));
        static bool Finite(System.Windows.Rect rect) => double.IsFinite(rect.X) && double.IsFinite(rect.Y) &&
            double.IsFinite(rect.Width) && double.IsFinite(rect.Height) && rect.Width > 0 && rect.Height > 0;
        var viewport = Bounds(scroller);
        var inputBounds = Bounds(input);
        var captionBounds = Bounds(caption);
        if (captionBounds.Top < viewport.Top - .5 || inputBounds.Bottom > viewport.Bottom + .5)
        {
            check(state.ScrollAdjustments == 0, "at most one bounded real scroller adjustment is needed");
            var delta = captionBounds.Top < viewport.Top ? captionBounds.Top - viewport.Top : inputBounds.Bottom - viewport.Bottom;
            scroller.ScrollToVerticalOffset(Math.Clamp(scroller.VerticalOffset + delta, 0, scroller.ScrollableHeight));
            state.ScrollAdjustments++;
            root.UpdateLayout();
            inputBounds = Bounds(input); captionBounds = Bounds(caption);
        }
        var headingBounds = Bounds(heading); var helpBounds = Bounds(help);
        var doneBounds = Bounds(done); var discardBounds = Bounds(discard);
        check(new[] { viewport, inputBounds, captionBounds, headingBounds, helpBounds, doneBounds, discardBounds }.All(Finite),
            "all actual component bounds are finite and nonempty");
        check(new[] { inputBounds, captionBounds, headingBounds, helpBounds, doneBounds, discardBounds }
            .All(rect => rect.Left >= -.5 && rect.Right <= width + .5),
            "actual captions inputs help and buttons have no horizontal clipping");
        check(caption.DesiredSize.Width <= caption.ActualWidth + .5 &&
            heading.DesiredSize.Width <= heading.ActualWidth + .5 && help.DesiredSize.Width <= help.ActualWidth + .5,
            "actual wrapped captions and help fit their measured width");
        check(captionBounds.Bottom <= inputBounds.Top + .5 && !doneBounds.IntersectsWith(discardBounds),
            "the actual caption input and Done Discard controls do not overlap");
        check(captionBounds.Top >= viewport.Top - .5 && inputBounds.Bottom <= viewport.Bottom + .5 &&
            headingBounds.Top >= -.5 && helpBounds.Bottom <= viewport.Top + .5 &&
            doneBounds.Bottom <= 1100.5 && discardBounds.Bottom <= 1100.5,
            "the policy caption and input are in the real viewport with heading help and actions readable");
        // Deliberate unshown direct-peer setup, not product initialization or external UIA.
        var captionPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(caption)
            ?? throw new InvalidOperationException("The actual caption peer is unavailable.");
        check(captionPeer is System.Windows.Automation.Peers.UIElementAutomationPeer captionElementPeer &&
            ReferenceEquals(captionElementPeer.Owner, caption) && captionPeer.GetName() == OwnedContextAdmissionCaption,
            "the actual caption peer exposes its constant descriptive caption");
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(input)
            ?? throw new InvalidOperationException("The actual input peer is unavailable.");
        var label = peer.GetLabeledBy() as System.Windows.Automation.Peers.UIElementAutomationPeer;
        check(peer.GetAutomationId() == OwnedContextAdmissionField && peer.GetName() == OwnedContextAdmissionCaption &&
            label?.Owner is System.Windows.Controls.TextBlock actualCaption && actualCaption.Text == OwnedContextAdmissionCaption &&
            ReferenceEquals(actualCaption, caption) &&
            ReferenceEquals(System.Windows.Automation.AutomationProperties.GetLabeledBy(input), actualCaption),
            "the actual input peer retains exact constant ID name and real caption association");
        object Rect(System.Windows.Rect rect) => new { x = Math.Round(rect.X, 2), y = Math.Round(rect.Y, 2),
            width = Math.Round(rect.Width, 2), height = Math.Round(rect.Height, 2) };
        state.Geometry.Add(new { width, height = 1100, dpi = 96, viewport = Rect(viewport), input = Rect(inputBounds),
            caption = Rect(captionBounds), heading = Rect(headingBounds), help = Rect(helpBounds),
            done = Rect(doneBounds), discard = Rect(discardBounds), scrollOffset = Math.Round(scroller.VerticalOffset, 2),
            scrollableHeight = Math.Round(scroller.ScrollableHeight, 2), directCaptionPeer = true, directInputAssociation = true,
            shown = false, externalUia = false });
    }

    private static void QualifyOwnedContextFormPixels(string directory, OwnedContextFormRenderState state,
        Action<bool, string> check)
    {
        var path = System.IO.Path.Combine(directory, "owned-context-form.png");
        var length = new System.IO.FileInfo(path).Length;
        check(length > 0 && length <= 8 * 1024 * 1024, "the fixed create-new PNG stays within its encoded byte budget");
        using var source = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read);
        var decoder = new System.Windows.Media.Imaging.PngBitmapDecoder(source,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        check(decoder.Frames.Count == 1 && decoder.Frames[0].PixelWidth == 800 && decoder.Frames[0].PixelHeight == 1100 &&
            Math.Abs(decoder.Frames[0].DpiX - 96) < .1 && Math.Abs(decoder.Frames[0].DpiY - 96) < .1,
            "the actual encoded component is one 800 by 1100 image at 96 dpi");
        var image = new System.Windows.Media.Imaging.FormatConvertedBitmap(decoder.Frames[0],
            System.Windows.Media.PixelFormats.Pbgra32, null, 0);
        var pixels = new byte[800 * 1100 * 4];
        image.CopyPixels(pixels, 800 * 4, 0);
        var transparent = 0; var partialAlpha = 0; var opaqueBackground = 0; var opaqueContent = 0;
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            var alpha = pixels[offset + 3];
            if (alpha == 0) transparent++;
            else if (alpha < 255) partialAlpha++;
            else if (pixels[offset] >= 250 && pixels[offset + 1] >= 250 && pixels[offset + 2] >= 250) opaqueBackground++;
            else if (pixels[offset] < 245 || pixels[offset + 1] < 245 || pixels[offset + 2] < 245) opaqueContent++;
        }
        state.Pixels = new { width = 800, height = 1100, encodedBytes = length, transparent, partialAlpha,
            visible = 800 * 1100 - transparent, opaqueBackground, opaqueContent };
        check(transparent == 0 && opaqueBackground >= 800 * 1100 / 20 && opaqueContent >= 250,
            "visible coverage includes meaningful opaque light background and opaque content while permitting partial alpha");
    }
}
