using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Cerebral.Client;
using Cerebral.Contracts;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;
using Cerebral.Desktop;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Orchestrator;

public sealed partial class OrchestratorWindow
{
    private static TextBox RecoveryReadOnlyData(string text) => new()
    {
        Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
        MaxHeight = 180, MaxWidth = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private OrchestratorPluginOwnerScope RecoveryOwner(CancellationToken lifetime) => new(DesktopPluginOwnerState(),
        () => Dispatcher.CheckAccess() ? DesktopPluginOwnerState() : Dispatcher.Invoke(DesktopPluginOwnerState), lifetime);

    private static DesktopFeatureCaptureDeferredException DeferredCapture(string code) => new(code switch
    {
        "capacity" or "capture-capacity" or "capture-capacity-exceeded" => DesktopFeatureCaptureDisposition.Capacity,
        "busy" => DesktopFeatureCaptureDisposition.Busy,
        "unsupported" or "unavailable" or "missing" or "disabled" => DesktopFeatureCaptureDisposition.Unavailable,
        "incompatible" => DesktopFeatureCaptureDisposition.Incompatible,
        "unknown" or "unconfirmed" => DesktopFeatureCaptureDisposition.Unknown,
        _ => DesktopFeatureCaptureDisposition.Held
    });

    private async Task<PluginFeatureReceiptV1> CaptureAndCommitOwnerFeatureAsync(DesktopPluginRuntime runtime,
        OrchestratorPluginOwnerScope owner, DesktopHostedFeatureCapture capture,
        Action<LocalWorkerFeatureDispatchAcknowledgment>? boundary, CancellationToken token)
    {
        Dispatcher.VerifyAccess();
        bool ViewCurrent() => !Lifetime.IsCancellationRequested && ReferenceEquals(desktopPlugins, runtime) &&
            owner.ObserveMatchesOwner() && PluginBinding() == capture.Binding && IsNativeChat;
        void Current()
        {
            token.ThrowIfCancellationRequested();
            if (!ViewCurrent()) throw new InvalidOperationException("The captured recovery owner or view changed.");
            runtime.RequireFeatureCaptureOwnership(capture);
        }
        Current(); var proposal = capture.Proposal;
        var privateRecommit = capture.IsRecommit && proposal.Requirement.ProviderRuntime == "service";
        var origin = capture.Origin with { CommitmentIntentKey = proposal.IntentKey, CommitmentProposalSha256 = proposal.ProposalSha256,
            OwnerChatSelection = null };
        LocalWorkerFeatureReplyV1 observed;
        LocalWorkerFeatureCapturedEntryV1? entry;
        LocalWorkerFeatureRowV1 row;
        try
        {
            if (privateRecommit)
            {
                var saved = capture.SavedEntry?.Deserialize<LocalWorkerFeatureCaptureReadResultV1>(CerebralJson.Options)
                    ?? throw new InvalidDataException("The exact saved recovery entry is unavailable.");
                LocalWorkerFeatureRecoveryProtocol.Validate(saved);
                if (saved.Entry.ConsumerId != origin.PluginId || saved.Entry.IntentKey != proposal.IntentKey ||
                    saved.Entry.ProposalSha256 != proposal.ProposalSha256 || saved.CanonicalBase64Url is null ||
                    !LocalWorkerFeatureRecoveryProtocol.DecodeCanonicalBase64Url(saved.CanonicalBase64Url).AsSpan().SequenceEqual(capture.GetCanonicalProposalBytes()))
                    throw new InvalidDataException("The saved recovery body differs from the original capture.");
                observed = await owner.RecommitFeature(origin, new(1, saved.Entry.ConsumerId, origin.ConversationId,
                    proposal.IntentKey, proposal.ProposalSha256, saved.Entry.EntrySha256, saved.Row.RowRevision, capture.Declaration),
                    null, ViewCurrent, token);
            }
            else
            {
                observed = await owner.CaptureFeature(origin, new(1, proposal.IntentKey, proposal.ProposalSha256, null,
                    LocalWorkerFeatureRecoveryProtocol.EncodeCanonicalBase64Url(capture.GetCanonicalProposalBytes()), capture.Declaration), ViewCurrent, token);
            }
            // Actual accepted originals win before current selection, path writes, or provider admission.
            if (observed.Receipt is { } stored)
            {
                PluginFeatureContractV1.Validate(stored);
                if (stored.IntentKey != proposal.IntentKey || stored.ProposalSha256 != proposal.ProposalSha256)
                    throw new InvalidDataException("The stored original differs from this capture.");
                return await ObserveOwnerTaskReceiptAsync(stored, origin, owner.Dispatch, ViewCurrent, token);
            }
            Current();
            var result = observed.Capture ?? throw DeferredCapture(observed.Code ?? "unknown");
            LocalWorkerFeatureRecoveryProtocol.Validate(result);
            if (!result.Eligible || result.Entry is null) throw DeferredCapture(result.Code);
            entry = result.Entry; row = result.Row;
            if (entry.ConsumerId != origin.PluginId || entry.ConversationId != origin.ConversationId || entry.IntentKey != proposal.IntentKey ||
                entry.ProposalSha256 != proposal.ProposalSha256 || entry.Declaration.SemanticDeclarationVersion != capture.Declaration.SemanticDeclarationVersion ||
                entry.Declaration.SemanticDeclarationSha256 != capture.Declaration.SemanticDeclarationSha256)
                throw new InvalidDataException("The durable capture differs from its actual declaration or original.");
            if (!privateRecommit && (entry.OriginalProvenance.Version != origin.Version || entry.OriginalProvenance.Generation != origin.Generation ||
                entry.OriginalProvenance.Fingerprint != origin.Fingerprint || entry.OriginalProvenance.ChatGeneration != origin.ChatGeneration))
                throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Held);
        }
        catch (DesktopFeatureCaptureDeferredException) { throw; }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException)
        { throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Unknown); }

        Current();
        var selected = CaptureOwnerChatSelection(origin) ?? throw DeferredCapture("unavailable");
        using var idle = proposal.Requirement.ProviderRuntime == "service" ? CaptureOwnerFeatureIdleAdoption() : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime.Token);
        using var selectionCancellation = selected.Token.Register(() => linked.Cancel());
        using var idleCancellation = (idle?.Token ?? CancellationToken.None).Register(() => linked.Cancel());
        var spent = 0;
        bool ExecutionCurrent()
        {
            bool Check() => ViewCurrent() && (Volatile.Read(ref spent) != 0 ||
                OwnerChatSelectionCurrent(selected) && (idle is null || nativeChat is { } workspace && idle.Matches(workspace)));
            return Dispatcher.CheckAccess() ? Check() : Dispatcher.Invoke(Check);
        }
        var selectedOrigin = origin with { OwnerChatSelection = selected.Selection };
        var reference = new LocalWorkerFeatureCaptureEntryRefV1(1, entry.ConsumerId, entry.IntentKey, entry.ProposalSha256, entry.EntrySha256);
        try
        {
            await PrepareInitialOwnerTaskOperationAsync(proposal, selectedOrigin, selected, linked.Token, row, reference, updated => row = updated);
            Current();
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or ArgumentException or OperationCanceledException)
        { throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Held); }
        void Acknowledged(LocalWorkerFeatureDispatchAcknowledgment ack)
        {
            Interlocked.Exchange(ref spent, 1); selectionCancellation.Dispose(); idleCancellation.Dispose(); boundary?.Invoke(ack);
        }
        capture.MarkProposeAttempted();
        PluginFeatureReceiptV1 receipt;
        if (privateRecommit)
        {
            var reply = await owner.RecommitFeature(selectedOrigin, new(1, entry.ConsumerId, origin.ConversationId,
                proposal.IntentKey, proposal.ProposalSha256, entry.EntrySha256, row.RowRevision, capture.Declaration),
                Acknowledged, ExecutionCurrent, linked.Token);
            receipt = reply.Receipt ?? throw new InvalidDataException("Selected recommit did not return an actual original receipt.");
        }
        else receipt = await owner.DispatchFeature(selectedOrigin, "propose", PluginFeatureContractV1.Serialize(proposal), Acknowledged, ExecutionCurrent, linked.Token);
        PluginFeatureContractV1.Validate(receipt);
        if (receipt.IntentKey != proposal.IntentKey || receipt.ProposalSha256 != proposal.ProposalSha256)
            throw new InvalidDataException("The actual original receipt changed during recovery admission.");
        return await ObserveOwnerTaskReceiptAsync(receipt, selectedOrigin, owner.Dispatch, ViewCurrent, token, idle);
    }

    private async Task<LocalWorkerFeatureRowV1?> ReadRecoveryRowAsync(string conversationId, Action current, CancellationToken token)
    {
        current();
        // HTTP/legacy owner routes cannot create native host captures. Preserve their existing
        // path API; no private-route fallback sends a command or fabricates a row.
        if (DesktopPluginOwnerState().Client?.IsLocalPipe != true) return null;
        var owner = RecoveryOwner(token); var binding = PluginBinding();
        bool View() => !Lifetime.IsCancellationRequested && PluginBinding() == binding && binding.SessionId == conversationId && owner.ObserveMatchesOwner();
        var reply = await owner.ListCapturedFeatures(new(1, conversationId, binding.Generation, null, null, 1), View, token);
        current();
        if (reply.Kind == "unavailable" && reply.Code == "unsupported") return null;
        var page = reply.CaptureList ?? throw new InvalidDataException("The capture-row observation is unavailable.");
        LocalWorkerFeatureRecoveryProtocol.Validate(page); return page.Row;
    }

    private static bool CapturedPathMatches(JsonElement paths, InitialOwnerPathPreparation expected,
        LocalWorkerFeatureRowV1 row, LocalWorkerFeatureCaptureEntryRefV1? reference)
    {
        LocalWorkerFeatureRecoveryProtocol.Validate(row);
        if (row.AuthorityState != "initial" || row.PreparationRevision is not > 0 || row.PreparationCaptureEntry != reference ||
            paths.ValueKind != JsonValueKind.Object) return false;
        bool Text(JsonElement value, string key, string? wanted) => value.TryGetProperty(key, out var field) &&
            (wanted is null ? field.ValueKind == JsonValueKind.Null : field.ValueKind == JsonValueKind.String && field.GetString() == wanted);
        if (!Text(paths, "id", expected.ConversationId) || !Text(paths, "profileId", expected.ProfileId) ||
            !Text(paths, "projectId", expected.ProjectId) || !Text(paths, "root", expected.WorkingDirectory) ||
            !Text(paths, "rootState", "prepared") || !Text(paths, "initialState", "prepared") ||
            !paths.TryGetProperty("initial", out var initial) || initial.ValueKind != JsonValueKind.Object || initial.EnumerateObject().Count() != 5 ||
            !Text(initial, "firstRequestId", expected.FirstRequestId) || !Text(initial, "profileId", expected.ProfileId) ||
            !Text(initial, "projectId", expected.ProjectId) || !Text(initial, "workingDirectory", expected.WorkingDirectory) ||
            !initial.TryGetProperty("expectedProfileRevision", out var profileRevision) || !profileRevision.TryGetInt32(out var profileNumber) ||
            profileNumber != expected.ProfileRevision || !paths.TryGetProperty("revision", out var revisionValue) || !revisionValue.TryGetInt64(out var revision)) return false;
        if (revision != row.PathAuthorityRevision) return false;
        if (!paths.TryGetProperty("grants", out var grantValues) || grantValues.ValueKind != JsonValueKind.Array || grantValues.GetArrayLength() > 32) return false;
        var grants = grantValues.EnumerateArray().ToArray();
        return grants.Length == expected.Grants.Length && grants.Select((grant, index) =>
            grant.ValueKind == JsonValueKind.Object && grant.EnumerateObject().Count() == 2 && Text(grant, "path", expected.Grants[index].Path) && Text(grant, "access", expected.Grants[index].Access)).All(value => value);
    }

    private async Task PrepareCapturedPathAuthorityAsync(InitialOwnerPathPreparation prepared, InitialOwnerPathState state,
        LocalWorkerFeatureRowV1 row, LocalWorkerFeatureCaptureEntryRefV1? reference, Action current, Action profileCurrent,
        Action publish, Action<LocalWorkerFeatureRowV1>? updated, CancellationToken token)
    {
        current(); profileCurrent();
        using var client = nativePreferenceCommandOverride is null ? CreateIndependentClient() : null;
        var command = NativePreferenceCommand(client);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime.Token); bounded.CancelAfter(TimeSpan.FromSeconds(15));
        async Task<bool> Read()
        {
            var paths = await command("conversations.paths.get", new { id = prepared.ConversationId }, bounded.Token); current();
            if (!paths.Success) return false;
            var latest = await ReadRecoveryRowAsync(prepared.ConversationId, current, bounded.Token);
            if (latest is null || !CapturedPathMatches(paths.Data, prepared, latest, reference)) return false;
            row = latest; updated?.Invoke(row); state.PreparedRevision = row.PreparationRevision;
            state.State = "prepared"; publish(); return true;
        }
        if (state.SaveAttempted && await Read()) return;
        if (row.AuthorityState == "initial")
        {
            if (await Read()) return;
            throw new InvalidOperationException("A different initial preparation is retained. Inspect it before continuing.");
        }
        if (row.AuthorityState != "captured-only") throw new InvalidDataException("Only an explicit captured-only row can acquire its first path preparation.");
        state.SaveAttempted = true; state.State = "held"; publish();
        try
        {
            var request = new Dictionary<string, object?> { ["id"] = prepared.ConversationId, ["expectedRevision"] = row.RowRevision,
                ["grants"] = prepared.Grants, ["initial"] = InitialOwnerPathTuple(prepared) };
            if (reference is not null) request["captureEntry"] = reference;
            var result = await command("conversations.paths.save", request, bounded.Token); current();
            if (!result.Success) throw new InvalidOperationException("The exact captured-only path transition was refused.");
            var joined = result.Data;
            if (joined.ValueKind != JsonValueKind.Object || joined.EnumerateObject().Count() != 2 ||
                !joined.TryGetProperty("paths", out var paths) || !joined.TryGetProperty("row", out var metadata))
                throw new InvalidDataException("The new preparation receipt has an invalid closed shape.");
            var saved = metadata.Deserialize<LocalWorkerFeatureRowV1>(CerebralJson.Options) ?? throw new InvalidDataException("Missing preparation row.");
            if (!CapturedPathMatches(paths, prepared, saved, reference)) throw new InvalidDataException("The preparation receipt differs from its actual frozen request.");
            profileCurrent(); row = saved; updated?.Invoke(saved);
            state.PreparedRevision = saved.PreparationRevision; state.State = "prepared"; publish();
        }
        catch
        {
            // An uncertain write is observed through the SAME Initial/ref; never rollback,
            // select another capture by RID, or automatically repeat the write.
            try { if (await Read()) return; } catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or ArgumentException or OperationCanceledException) { }
            state.State = "held"; publish(); throw;
        }
    }

    private static void ValidateOwnerRecoveryEvidence(JsonElement evidence, PluginFeatureProposalV1 proposal)
    {
        OwnerServiceFields(evidence, ["schemaVersion", "kind", "rowRevision", "rowFingerprint", "entrySha256", "proposalSha256",
            "semanticDeclarationVersion", "semanticDeclarationSha256", "originalConsumer", "currentConsumer"]);
        if (!OwnerServiceVersion(evidence) || OwnerServiceText(evidence, "kind", 32) is not ("captured-current" or "saved-original-recommit") ||
            !evidence.GetProperty("rowRevision").TryGetInt64(out var rowRevision) || rowRevision < 1 || rowRevision == long.MaxValue ||
            !evidence.GetProperty("semanticDeclarationVersion").TryGetInt32(out var semanticVersion) || semanticVersion < 1 ||
            OwnerServiceDigest(evidence, "proposalSha256") != proposal.ProposalSha256)
            throw new InvalidDataException("The recorded owner admission evidence differs from its original proposal.");
        _ = OwnerServiceDigest(evidence, "rowFingerprint"); _ = OwnerServiceDigest(evidence, "entrySha256"); _ = OwnerServiceDigest(evidence, "semanticDeclarationSha256");
        var original = evidence.GetProperty("originalConsumer"); var current = evidence.GetProperty("currentConsumer");
        OwnerServiceFields(original, ["version", "generation", "fingerprint", "chatGeneration"]);
        OwnerServiceFields(current, ["version", "generation", "fingerprint", "chatGeneration", "ownerEpoch"]);
        foreach (var consumer in new[] { original, current })
        {
            _ = PluginVersion.Parse(OwnerServiceText(consumer, "version", 160));
            var generation = OwnerServiceText(consumer, "generation", 32);
            if (generation.Length != 32 || generation.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9'))) throw new InvalidDataException("Invalid recorded consumer generation.");
            _ = OwnerServiceDigest(consumer, "fingerprint"); _ = OwnerServiceText(consumer, "chatGeneration", 160);
        }
        if (original.GetProperty("chatGeneration").GetString() != proposal.ExpectedChat.Generation ||
            !long.TryParse(OwnerServiceText(current, "ownerEpoch", 32), NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) || epoch < 0 || epoch == long.MaxValue)
            throw new InvalidDataException("The original/current owner provenance is invalid.");
        if (evidence.GetProperty("kind").GetString() == "captured-current" &&
            original.EnumerateObject().Any(field => !JsonElement.DeepEquals(field.Value, current.GetProperty(field.Name))))
            throw new InvalidDataException("A captured-current admission cannot retag its original consumer or view.");
        // This is historical DATA. It is intentionally not compared to today's package or
        // epoch when an authenticated owner observes an already accepted original.
    }

    private void MountFeatureRecoveryAction(Panel target)
    {
        var action = Ui.Button("Recover actions", () => Run(OpenFeatureRecoveryAsync));
        action.Tag = "desktop-plugin-workspace"; action.MinHeight = 29;
        action.Padding = new Thickness(8, 5, 8, 5); action.Margin = new Thickness(0, 0, 5, 5);
        action.IsEnabled = IsNativeChat && CurrentConversationId is not null && IsConnected && Client?.IsLocalPipe == true;
        action.ToolTip = "Observe retained actions for this chat. A missing consumer does not prevent data inspection.";
        target.Children.Add(action);
    }

    private async Task OpenFeatureRecoveryAsync()
    {
        Dispatcher.VerifyAccess();
        var binding = PluginBinding();
        if (!IsNativeChat || binding.SessionId is null) return;
        // The panel keeps its own lifetime after this initial loading method returns.
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        var owner = RecoveryOwner(lifetime.Token); var workspace = nativeChat; var source = desktopPluginHost;
        var closed = false; var retired = false;
        var content = new StackPanel { Margin = new Thickness(16) };
        var window = new Window { Owner = this, Title = "Recover retained actions", Width = 700, Height = 660,
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        bool Current() => !closed && !retired && !lifetime.IsCancellationRequested && !Lifetime.IsCancellationRequested &&
            IsNativeChat && PluginBinding() == binding && owner.ObserveMatchesOwner();
        void RequireCurrent() { if (!Current()) throw new InvalidOperationException("The recovery data belongs to its original current owner and chat."); }
        void Redact()
        {
            if (closed || retired) return;
            retired = true; lifetime.Cancel(); content.Children.Clear();
            content.Children.Add(Ui.Text("This recovery view retired. Reopen Recover actions in the current chat.", 12, Ui.Muted));
        }
        void WorkspaceChanged(object? sender, EventArgs args) { if (!Current()) Redact(); }
        void ConversationChanged(object? sender, DesktopConversationChangedEventArgs args) { if (!Current()) Redact(); }
        window.Deactivated += (_, _) => Redact();
        if (workspace is not null) workspace.SnapshotChanged += WorkspaceChanged;
        if (source is not null) source.ConversationChanged += ConversationChanged;
        window.Closed += (_, _) =>
        {
            closed = true; lifetime.Cancel();
            if (workspace is not null) workspace.SnapshotChanged -= WorkspaceChanged;
            if (source is not null) source.ConversationChanged -= ConversationChanged;
            lifetime.Dispose();
        };
        void Action(string label, Func<Task> work, bool enabled = true)
        {
            var button = Ui.Button(label, () => Run(async () =>
            {
                if (!Current()) { Redact(); return; }
                try { await work(); }
                catch (DesktopFeatureCaptureDeferredException deferred) { if (Current()) SetStatus(deferred.Message, true); }
                catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or ArgumentException or OperationCanceledException)
                { if (Current()) SetStatus("Recovery observation is unavailable or changed. If submission began, inspect this same saved original; do not resend automatically.", true); }
            }));
            button.IsEnabled = enabled; button.Margin = new Thickness(0, 6, 8, 3); content.Children.Add(button);
        }
        async Task<LocalWorkerFeatureCaptureReadResultV1> Read(LocalWorkerFeatureCapturedEntryV1 entry, LocalWorkerFeatureRowV1 row, string view)
        {
            RequireCurrent();
            var reply = await owner.ReadCapturedFeature(new(1, view, binding.SessionId, binding.Generation, entry.ConsumerId,
                entry.IntentKey, entry.ProposalSha256, entry.EntrySha256, row.RowRevision), Current, lifetime.Token);
            RequireCurrent();
            var read = reply.CaptureRead ?? throw new InvalidDataException("The exact retained entry is unavailable; refresh its row.");
            LocalWorkerFeatureRecoveryProtocol.Validate(read); return read;
        }
        async Task Review(LocalWorkerFeatureCapturedEntryV1 entry, LocalWorkerFeatureRowV1 row)
        {
            var saved = await Read(entry, row, "intent"); RequireCurrent();
            var proposal = LocalWorkerFeatureRecoveryProtocol.ReadCanonicalProposal(saved.CanonicalBase64Url ?? throw new InvalidDataException("No retained canonical body."));
            content.Children.Clear();
            content.Children.Add(Ui.Text(saved.Entry.Declaration.Label, 16));
            var summary = Ui.Text(saved.Entry.Declaration.Summary, 12); summary.TextWrapping = TextWrapping.Wrap; content.Children.Add(summary);
            content.Children.Add(Ui.Text("Original consumer: " + saved.Entry.ConsumerId + " / " + saved.Entry.OriginalProvenance.Version, 11, Ui.Muted));
            content.Children.Add(Ui.Text("Original package and view provenance remain unchanged. Reviewing inputs is data only.", 11, Ui.Muted));
            content.Children.Add(new Expander { Header = "Exact original operation and inputs", Content = RecoveryReadOnlyData(
                proposal.Requirement.ProviderId + " / " + proposal.Requirement.Operation.Id + "\n" + proposal.Arguments.GetRawText()) });
            Action("Inspect original outcome", async () =>
            {
                var outcome = await Read(saved.Entry, saved.Row, "original"); RequireCurrent();
                if (outcome.OriginalReceipt is not { } receipt)
                { content.Children.Add(Ui.Text("The original outcome is unconfirmed. Absence is not proof of no work.", 12, Ui.Muted)); return; }
                PluginFeatureContractV1.Validate(receipt);
                content.Children.Add(Ui.Text(receipt.Summary, 12));
                if (receipt.Output is { Complete: true, Validated: true, Truncated: false } result)
                    content.Children.Add(new Expander { Header = "Original typed result", Content = RecoveryReadOnlyData(result.Data.GetRawText()) });
            });
            var runtime = desktopPlugins;
            var reason = "The matching current consumer is unavailable. Data inspection remains available.";
            var canCommit = runtime?.CanRecommitRecoveredFeature(saved.Entry.ConsumerId, proposal, saved.Entry.Declaration, binding, out reason, saved.Entry.OriginalProvenance) == true;
            content.Children.Add(Ui.Text(reason, 11, Ui.Muted));
            Action("Recommit this exact original", async () =>
            {
                RequireCurrent();
                if (runtime is null || !ReferenceEquals(desktopPlugins, runtime)) throw new InvalidOperationException("The current Runtime changed.");
                var receipt = await runtime.RecommitRecoveredFeatureAsync(saved.Entry.ConsumerId, proposal, saved.Entry.Declaration,
                    CerebralJson.Element(saved), binding, lifetime.Token);
                if (Current()) SetStatus(receipt.Summary);
            }, canCommit);
            Action("Refresh saved actions", () => Load(null));
        }
        async Task Load(LocalWorkerFeatureCaptureCursorV1? after, long? expectedRowRevision = null)
        {
            RequireCurrent();
            var reply = await owner.ListCapturedFeatures(new(1, binding.SessionId, binding.Generation, expectedRowRevision, after, 16), Current, lifetime.Token);
            RequireCurrent();
            var page = reply.CaptureList ?? throw new InvalidDataException("Recovery data is unavailable for this owner.");
            LocalWorkerFeatureRecoveryProtocol.Validate(page);
            content.Children.Clear(); content.Children.Add(Ui.Text("Retained actions in this chat", 16));
            content.Children.Add(Ui.Text("Entries and unknown outcomes are preserved. Inspection does not submit an action or prepare paths.", 11, Ui.Muted));
            if (page.Entries.Count == 0) content.Children.Add(Ui.Text("No retained entry is visible in this page. This does not prove that an earlier request did no work.", 12, Ui.Muted));
            foreach (var entry in page.Entries)
            {
                var captured = entry;
                Action(captured.Declaration.Label + " — " + captured.ConsumerId, () => Review(captured, page.Row));
            }
            if (page.Next is { } next) Action("Next retained page", () => Load(next, page.Row.RowRevision));
            Action("Refresh saved actions", () => Load(null));
        }
        window.Show();
        try { await Load(null); }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or ArgumentException or OperationCanceledException)
        { if (Current()) content.Children.Add(Ui.Text("Recovery data could not be observed. This data read submitted no action; it does not resolve earlier uncertain work. Reopen this current-owner view to inspect again.", 12, Ui.Muted)); }
    }
}
