using System.IO;
using System.Text.Json;
using System.Net.Http;
using Cerebral.Client;
using Cerebral.Desktop;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts;

namespace Cerebral.Orchestrator;

public sealed partial class OrchestratorWindow
{
    private sealed record InitialChatPathGrant(string Path, string Access);
    private sealed record FreshChatSelection(string? ProfileId, int? ProfileRevision, InitialChatPathGrant[] Grants);
    private sealed record FreshChatDraft(string ConversationId, FreshChatSelection Selection,
        CerebralClient? Client, object Connection, string Identity, int Source, int SelectionVersion);
    private sealed record FreshChatPreparation(FreshChatDraft Draft, WorkflowConversationSubmission Request,
        string ProfileId, int ProfileRevision, string? ProjectId, string? WorkingDirectory,
        InitialChatPathGrant[] Grants, CerebralClient? Client, object Connection, string Identity, int Source, int SelectionVersion);
    private FreshChatDraft? freshChatDraft;
    // Kept after acceptance: this is the initial preparation's provenance, not a replacement owner.
    private FreshChatPreparation? freshChatPreparation;
    private string freshChatAuthorityState = "intent";
    private bool freshChatAuthoritySaveAttempted;
    private long? freshChatPreparedRevision;
    private bool freshChatInitialAccepted;
    private bool freshChatInitialDispatchAttempted;
    private (string Id, int Revision)? displayedOwnerChatProfile;
    private OwnerChatSelectionState? ownerChatSelection;
    private OwnerOperationPathPreparation? ownerOperationPathPreparation;
    private bool ownerChatSelectionShutdownRegistered;
    private bool ownerChatProjectChangePending;
    private sealed class OwnerChatSelectionState : IDisposable
    {
        internal readonly LocalWorkerOwnerChatSelectionV1 Selection;
        internal readonly string ConversationId;
        internal readonly string Generation;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly CancellationToken Token;
        internal OwnerChatSelectionState(LocalWorkerOwnerChatSelectionV1 selection, string conversationId, string generation)
        { Selection = selection; ConversationId = conversationId; Generation = generation; Token = Lifetime.Token; }
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Lifetime.Cancel(); Lifetime.Dispose();
        }
    }
    // Called only after Main renders the actual profile summary (including its real default).
    // This never rewrites a draft's null/default profile choice or selects a Worker fallback.
    private void RecordDisplayedOwnerChatProfile(AgentProfile? profile)
    {
        Dispatcher.VerifyAccess();
        (string Id, int Revision)? displayed = profile is null ? null : (profile.Id, profile.Revision);
        if (displayedOwnerChatProfile != displayed) InvalidateOwnerChatSelection();
        displayedOwnerChatProfile = displayed;
        if (ownerChatSelection is { } state && !OwnerChatSelectionCurrent(state)) InvalidateOwnerChatSelection();
    }
    private void InvalidateOwnerChatSelection() => Interlocked.Exchange(ref ownerChatSelection, null)?.Dispose();
    private void BeginOwnerChatProjectChange() { ownerChatProjectChangePending = true; InvalidateOwnerChatSelection(); }
    private void EndOwnerChatProjectChange() { ownerChatProjectChangePending = false; InvalidateOwnerChatSelection(); }
    private bool OwnerChatSelectionCurrent(OwnerChatSelectionState state)
    {
        Dispatcher.VerifyAccess();
        return ReferenceEquals(ownerChatSelection, state) && !ownerChatProjectChangePending && !Lifetime.IsCancellationRequested &&
            !state.Token.IsCancellationRequested && state.ConversationId == CurrentConversationId &&
            state.Generation == pluginGeneration && state.Selection.SelectionVersion == conversationSelectionVersion &&
            state.Selection.ProjectId == ConversationProjectId &&
            displayedOwnerChatProfile == (state.Selection.ProfileId, state.Selection.ProfileRevision) &&
            TryConversationProfile() is { } profile && profile.Id == state.Selection.ProfileId && profile.Revision == state.Selection.ProfileRevision;
    }
    private OwnerChatSelectionState? CaptureOwnerChatSelection(LocalWorkerNativeFeatureOriginV1 origin)
    {
        Dispatcher.VerifyAccess();
        if (Lifetime.IsCancellationRequested || ownerChatProjectChangePending || origin.ConversationId != CurrentConversationId || origin.ChatGeneration != pluginGeneration ||
            TryConversationProfile() is not { } profile || displayedOwnerChatProfile != (profile.Id, profile.Revision)) return null;
        if (ownerChatSelection is { } current && OwnerChatSelectionCurrent(current)) return current;
        InvalidateOwnerChatSelection();
        if (!ownerChatSelectionShutdownRegistered)
        {
            // The window lifetime owns this one shutdown registration.
            _ = Lifetime.Token.Register(InvalidateOwnerChatSelection);
            ownerChatSelectionShutdownRegistered = true;
        }
        var state = new OwnerChatSelectionState(new(profile.Id, profile.Revision, ConversationProjectId, conversationSelectionVersion),
            origin.ConversationId, origin.ChatGeneration);
        ownerChatSelection = state;
        if (Lifetime.IsCancellationRequested) { InvalidateOwnerChatSelection(); return null; }
        return state;
    }
    private string? InitialAcceptedProfileId => freshChatInitialAccepted &&
        freshChatPreparation is { } initial && FreshChatPreparationBindingCurrent(initial) ? initial.ProfileId : null;

    private void MarkInitialChatDispatchAttempt(WorkflowConversationSubmission request)
    {
        if (KeepInitialChatRequest(request)) freshChatInitialDispatchAttempted = true;
    }

    private void MarkInitialChatAccepted(string requestId)
    {
        if (freshChatPreparation is { } prepared && prepared.Draft.ConversationId == durableConversationId &&
            prepared.Request.RequestId == requestId)
        {
            freshChatInitialAccepted = true;
            freshChatAuthorityState = "accepted";
        }
    }

    private static InitialChatPathGrant[] ReadInitialChatGrants(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("initialPathGrants", out var value)) return [];
        return ReadInitialChatGrantValues(value);
    }
    private static InitialChatPathGrant[] ReadInitialChatGrantValues(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 32)
            throw new ArgumentException("Choose at most 32 initial path grants.");
        var grants = new List<InitialChatPathGrant>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in value.EnumerateArray())
        {
            EnsureSemanticArguments(item, "path", "access");
            if (item.EnumerateObject().Count() != 2 ||
                !item.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("access", out var accessValue) || accessValue.ValueKind != JsonValueKind.String)
                throw new ArgumentException("Each initial path grant needs a path and access.");
            var path = pathValue.GetString()!;
            var access = accessValue.GetString()!;
            if (path.Length is 0 or > 2048 || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
                path.IndexOf(':', 2) >= 0 || path.Split(new[] { '\\', '/' }).Any(x => x is "." or "..") ||
                access is not ("read" or "write"))
                throw new ArgumentException("Use a fully qualified local path and read or write access.");
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!paths.Add(path)) throw new ArgumentException("Initial path grants must have unique normalized paths.");
            grants.Add(new(path, access));
        }
        return grants.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static FreshChatSelection ReadFreshChatSelection(JsonElement arguments)
    {
        var hasProfile = arguments.TryGetProperty("profileId", out var profile);
        var hasRevision = arguments.TryGetProperty("profileRevision", out var revision);
        if (hasProfile != hasRevision)
            throw new ArgumentException("profileId and profileRevision must be supplied together.");
        string? id = null; int? expected = null;
        if (hasProfile)
        {
            if (profile.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(profile.GetString()) ||
                profile.GetString()!.Length > 128 || profile.GetString()!.Any(char.IsControl) ||
                revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt32(out var number) || number < 1)
                throw new ArgumentException("Choose an existing local lead or helper and its persisted positive revision.");
            id = profile.GetString(); expected = number;
        }
        if (!hasProfile && arguments.TryGetProperty("initialPathGrants", out _))
            throw new ArgumentException("Initial path grants require an explicit profile and persisted revision.");
        return new(id, expected, ReadInitialChatGrants(arguments));
    }

    private static AgentProfile ResolveFreshChatProfile(IReadOnlyList<AgentProfile> available, FreshChatSelection selection)
    {
        var matches = available.Where(x => x.Id == selection.ProfileId).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].WorkerId != "local" || matches[0].Role is not ("lead" or "helper") ||
            matches[0].Revision != selection.ProfileRevision)
            throw new InvalidOperationException("The selected local lead or helper no longer has the expected persisted revision.");
        return matches[0];
    }

    private void InstallFreshChatDraft(FreshChatSelection? selection)
    {
        InvalidateOwnerChatSelection(); ownerOperationPathPreparation = null;
        freshChatDraft = new(durableConversationId!, selection ?? new(null, null, []),
            SemanticAttachClient(), ServiceConnection, ServiceConnectionIdentity,
            knowledgeConnectionVersion, conversationSelectionVersion);
        freshChatPreparation = null; freshChatAuthorityState = "intent";
        freshChatAuthoritySaveAttempted = false; freshChatPreparedRevision = null; freshChatInitialAccepted = false; freshChatInitialDispatchAttempted = false;
    }

    private bool FreshChatDraftBindingCurrent(FreshChatDraft draft) =>
        draft.ConversationId == durableConversationId && draft.SelectionVersion == conversationSelectionVersion &&
        ReferenceEquals(draft.Client, SemanticAttachClient()) && ReferenceEquals(draft.Connection, ServiceConnection) &&
        draft.Identity == ServiceConnectionIdentity && draft.Source == knowledgeConnectionVersion &&
        NativePreferenceConnectionCurrent(draft.Connection, draft.Identity);

    private AgentProfile? FreshChatSelectedProfile()
    {
        if (freshChatDraft is { } draft && draft.ConversationId == durableConversationId &&
            draft.Selection.ProfileId is { } id)
            return FreshChatDraftBindingCurrent(draft)
                ? profiles.SingleOrDefault(x => x.Id == id && x.Revision == draft.Selection.ProfileRevision &&
                    x.WorkerId == "local" && (x.Role is "lead" or "helper")) : null;
        return leadProfile is { WorkerId: "local", Role: "lead" } lead ? lead : null;
    }

    // Discovery, currentness and detailed choice admission use the same selected-profile policy.
    private bool FreshChatProfileAdmissible(AgentProfile profile) =>
        FreshChatSelectedProfile() is { } selected && ReferenceEquals(selected, profile) && ReferenceEquals(TryConversationProfile(), profile);

    private object FreshChatProfileSelectionSnapshot()
    {
        var selected = TryConversationProfile();
        var saved = NativeChatProfileId;
        var draft = freshChatDraft is { } current && current.ConversationId == durableConversationId ? current : null;
        var explicitDraft = saved is null && draft?.Selection.ProfileId is not null;
        return new
        {
            origin = nativeChat?.Snapshot is { } snapshot && snapshot.ConversationId == durableConversationId && snapshot.Run is not null ? "accepted_run" :
                durableConversationId is { } id && durableConversations.ContainsKey(id) ? "saved_conversation" :
                attachmentReservedOwner is { } reserved && reserved.ConversationId == durableConversationId ? "reserved_owner" :
                retainedNativeSubmission is not null && RetainedNativeOwnerCurrent() ? "retained_request" :
                InitialAcceptedProfileId is not null ? "accepted_owner" : explicitDraft ? "explicit_draft" : "default_local_lead",
            profileId = saved ?? (explicitDraft ? draft?.Selection.ProfileId : selected?.Id),
            expectedProfileRevision = explicitDraft ? draft?.Selection.ProfileRevision : null,
            initialAccepted = freshChatInitialAccepted && freshChatPreparation?.Draft.ConversationId == durableConversationId,
            currentProfileRevision = selected?.Revision,
            available = selected is not null,
            role = selected?.Role,
            workerId = selected?.WorkerId
        };
    }

    private object FreshChatPathAuthoritySnapshot()
    {
        var current = freshChatPreparation is { } prepared && prepared.Draft.ConversationId == durableConversationId
            ? prepared : null;
        var draft = freshChatDraft?.ConversationId == durableConversationId ? freshChatDraft : null;
        return new
        {
            state = current is null ? draft?.Selection.ProfileId is not null ? "intent" : "legacy_profile_authority" : freshChatAuthorityState,
            firstRequestId = current?.Request.RequestId,
            profileId = current?.ProfileId ?? draft?.Selection.ProfileId,
            expectedProfileRevision = current is null ? draft?.Selection.ProfileRevision : current.ProfileRevision,
            projectId = current?.ProjectId ?? ConversationProjectId,
            workingDirectory = current?.WorkingDirectory,
            preparedRevision = current is null ? null : freshChatPreparedRevision,
            initialPathGrants = current?.Grants ?? draft?.Selection.Grants ?? [],
            firstSubmitAttempted = current is not null && freshChatInitialDispatchAttempted,
            bindingCurrent = current is not null && FreshChatPreparationBindingCurrent(current),
            evidence = current is not null && freshChatInitialAccepted ? "accepted_submission_and_initial_paths_readback" :
                current is not null && freshChatAuthorityState == "accepted_owner_observed" ? "accepted_owner_readback_requires_submission_receipt" :
                current is not null && freshChatPreparedRevision is not null ? "initial_paths_readback" : "intent_only"
        };
    }

    private void CaptureFreshChatPreparation(WorkflowConversationSubmission request, AgentProfile profile,
        string? mainProjectId, string? mainWorkingDirectory, bool exactDefinition)
    {
        if (ownerOperationPathPreparation is { State.SaveAttempted: true } owner &&
            owner.Paths.ConversationId == durableConversationId && owner.State.State != "accepted_owner_observed" && nativeChat?.Snapshot?.Run is null)
            throw new InvalidOperationException("Resolve the original retained owner operation before preparing a different first human request.");
        if (freshChatDraft?.Selection.ProfileId is null || nativeChat?.Snapshot?.Run is not null || freshChatInitialAccepted && freshChatPreparation?.Draft.ConversationId == durableConversationId) return;
        if (freshChatPreparation is { } existing)
        {
            if (!ReferenceEquals(existing.Request, request))
                throw new InvalidOperationException("Retry the original first request or start a new chat.");
            return;
        }
        var draft = freshChatDraft;
        if (draft is null || draft.ConversationId != durableConversationId)
            throw new InvalidOperationException("Start a new chat before preparing its first request.");
        if (draft.Selection.ProfileId is not null && !FreshChatDraftBindingCurrent(draft))
            throw new InvalidOperationException("The draft belongs to its original connection. Start a new chat after reconnecting.");
        if (!FreshChatProfileAdmissible(profile) || profile.Revision < 1)
            throw new InvalidOperationException("The selected draft profile is unavailable.");
        string? ReadNullable(string name) => request.Input.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : throw new InvalidDataException("The frozen request workspace is invalid.")
            : null;
        // Exact plugin input owns all of its field names. Main's first-chat path authority comes
        // from its independently resolved project and root, never from a plugin schema payload.
        var root = exactDefinition ? mainWorkingDirectory : ReadNullable("workingDirectory");
        if (root is not null) root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        freshChatPreparation = new(draft, request, profile.Id, profile.Revision,
            exactDefinition ? mainProjectId : ReadNullable("projectId"), root,
            draft.Selection.Grants.ToArray(), SemanticAttachClient(), ServiceConnection, ServiceConnectionIdentity,
            knowledgeConnectionVersion, conversationSelectionVersion);
        freshChatAuthorityState = "intent";
    }

    private bool FreshChatPreparationBindingCurrent(FreshChatPreparation prepared) =>
        prepared.Draft.ConversationId == durableConversationId && prepared.SelectionVersion == conversationSelectionVersion &&
        ReferenceEquals(prepared.Client, SemanticAttachClient()) && ReferenceEquals(prepared.Connection, ServiceConnection) &&
        prepared.Identity == ServiceConnectionIdentity && prepared.Source == knowledgeConnectionVersion &&
        NativePreferenceConnectionCurrent(prepared.Connection, prepared.Identity) && RetainedNativeOwnerCurrent();

    private bool TryInitialAcceptedRoot(out string? root)
    {
        root = null;
        if (!freshChatInitialAccepted || freshChatPreparation is not { } prepared ||
            !FreshChatPreparationBindingCurrent(prepared)) return false;
        root = prepared.WorkingDirectory;
        return true;
    }

    private bool KeepInitialChatRequest(WorkflowConversationSubmission request) =>
        freshChatPreparation is { } prepared && ReferenceEquals(prepared.Request, request) &&
        prepared.Draft.ConversationId == durableConversationId;

    private sealed record InitialOwnerPathPreparation(string ConversationId, string FirstRequestId,
        string ProfileId, int ProfileRevision, string? ProjectId, string? WorkingDirectory, InitialChatPathGrant[] Grants);
    private sealed class InitialOwnerPathState
    {
        internal bool SaveAttempted;
        internal bool DispatchAttempted;
        internal string State = "intent";
        internal long? PreparedRevision;
    }
    private sealed record OwnerOperationPathPreparation(InitialOwnerPathPreparation Paths, InitialOwnerPathState State,
        LocalWorkerNativeFeatureOriginV1 Origin, string IntentKey, string ProposalSha256,
        LocalWorkerOwnerChatSelectionV1 Selection, CerebralClient? Client, object Connection, string Identity, int Source);
    private async Task PrepareInitialOwnerTaskOperationAsync(PluginFeatureProposalV1 proposal,
        LocalWorkerNativeFeatureOriginV1 origin, OwnerChatSelectionState selection, CancellationToken token,
        LocalWorkerFeatureRowV1? captureRow = null, LocalWorkerFeatureCaptureEntryRefV1? captureEntry = null,
        Action<LocalWorkerFeatureRowV1>? rowUpdated = null)
    {
        Dispatcher.VerifyAccess();
        string firstRequestId;
        if (CerebralTaskWorkflowOperationContract.IsTaskWorkflowOperation(proposal.Requirement))
        {
            _ = CerebralTaskWorkflowOperationContract.ReadInput(proposal.Arguments);
            firstRequestId = CerebralTaskWorkflowOperationContract.MainRunId(proposal);
        }
        else
        {
            // SERVICE reaches this private preparation only after the Worker's positive
            // loaded-own-command classification. This pure name is not that proof.
            firstRequestId = PluginFeatureInitialOperationIdentity.MainRunId(proposal);
        }
        var client = SemanticAttachClient(); var connection = ServiceConnection;
        var identity = ServiceConnectionIdentity; var source = knowledgeConnectionVersion;
        void Current()
        {
            token.ThrowIfCancellationRequested(); RequireSemanticAttachCurrent();
            if (!OwnerChatSelectionCurrent(selection) || !ReferenceEquals(client, SemanticAttachClient()) ||
                !ReferenceEquals(connection, ServiceConnection) || identity != ServiceConnectionIdentity || source != knowledgeConnectionVersion)
                throw new InvalidOperationException("The captured task-operation owner selection changed.");
        }
        Current();
        using var captured = nativePreferenceCommandOverride is null ? CreateIndependentClient() : null;
        var command = NativePreferenceCommand(captured);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime.Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(15));
        var read = await command("conversations.paths.get", new { id = origin.ConversationId }, bounded.Token);
        Current();
        if (read.Success && read.Data.ValueKind == JsonValueKind.Object && read.Data.TryGetProperty("rootState", out var rootState) &&
            rootState.ValueKind == JsonValueKind.String && rootState.GetString() is "bound" or "unbound")
        {
            // Existing accepted conversations keep their historical path owner. The NEW
            // operation identity is never substituted for that historical first request.
            var saved = ConversationPathSnapshot.Read(read.Data, origin.ConversationId);
            if (saved.ProfileId != selection.Selection.ProfileId || saved.ProjectId != selection.Selection.ProjectId)
                throw new InvalidOperationException("The saved conversation owner differs from the displayed task-operation selection.");
            if (ownerOperationPathPreparation is { } prior && prior.Paths.ConversationId == origin.ConversationId)
            { prior.State.State = "accepted_owner_observed"; prior.State.DispatchAttempted = true; }
            return;
        }
        if (freshChatPreparation is not null || retainedNativeSubmission is not null || freshChatInitialDispatchAttempted ||
            freshChatAuthoritySaveAttempted || nativeChat?.Snapshot?.Run is not null)
            throw new InvalidOperationException("Resolve the retained first human request before starting a different initial owner operation.");
        var draft = freshChatDraft;
        if (draft is null || draft.ConversationId != origin.ConversationId ||
            draft.Selection.ProfileId is not null && !FreshChatDraftBindingCurrent(draft))
            throw new InvalidOperationException("The original fresh-chat selection is unavailable for this owner operation.");
        var retained = ownerOperationPathPreparation;
        if (retained is not null)
        {
            if (retained.IntentKey != proposal.IntentKey || retained.ProposalSha256 != proposal.ProposalSha256 ||
                retained.Origin != origin || retained.Selection != selection.Selection ||
                !ReferenceEquals(retained.Client, client) || !ReferenceEquals(retained.Connection, connection) ||
                retained.Identity != identity || retained.Source != source)
                throw new InvalidOperationException("Inspect the original retained owner operation; its preparation cannot be retargeted.");
        }
        else
        {
            // An existing unaccepted owner record is not evidence that THIS feature action
            // created it. In particular never borrow another human/plugin's first request.
            var exactSavedPreparation = read.Success && captureRow is { AuthorityState: "initial", PreparationRevision: > 0 } &&
                captureEntry is not null && captureRow.PreparationCaptureEntry == captureEntry &&
                captureEntry.ConsumerId == origin.PluginId && captureEntry.IntentKey == proposal.IntentKey &&
                captureEntry.ProposalSha256 == proposal.ProposalSha256;
            if (read.Success && !exactSavedPreparation)
                throw new InvalidOperationException("An existing initial preparation has no matching retained owner-action commitment.");
            var profile = ConversationProfile();
            var projectRoot = EffectiveNavigation().FirstOrDefault(item => item.Id == selection.Selection.ProjectId && item.Kind == "project")?.Path;
            var root = string.IsNullOrWhiteSpace(projectRoot) ? null : ConversationPathSnapshot.CanonicalPath(projectRoot);
            if (root is not null && !profile.AllowedRoots.Any(allowed => NavigationPathInside(root, allowed)))
                throw new InvalidOperationException("The selected project folder is outside the displayed profile's granted paths.");
            // Restart recovery uses the exact already-approved grants only after the saved
            // entry reference matches. The new matcher still checks Initial/FID/profile/root.
            var grants = exactSavedPreparation ? ReadInitialChatGrantValues(read.Data.GetProperty("grants")) : draft.Selection.Grants.ToArray();
            var paths = new InitialOwnerPathPreparation(origin.ConversationId, firstRequestId, profile.Id, profile.Revision,
                selection.Selection.ProjectId, root, grants);
            if (exactSavedPreparation && !CapturedPathMatches(read.Data, paths, captureRow!, captureEntry))
                throw new InvalidOperationException("The saved preparation differs from this exact original action and current owner selection.");
            retained = new(paths, new(), origin,
                proposal.IntentKey, proposal.ProposalSha256, selection.Selection, client, connection, identity, source);
            ownerOperationPathPreparation = retained;
        }
        if (retained.Paths.FirstRequestId != firstRequestId)
            throw new InvalidOperationException("The retained initial owner-operation identity differs from the original proposal.");
        void ProfileCurrent()
        {
            Current();
            if (TryConversationProfile() is not { } profile || profile.Id != retained.Paths.ProfileId || profile.Revision != retained.Paths.ProfileRevision)
                throw new InvalidOperationException("The displayed profile changed during initial owner preparation.");
        }
        if (captureRow is not null)
            await PrepareCapturedPathAuthorityAsync(retained.Paths, retained.State, captureRow, captureEntry, Current,
                ProfileCurrent, () => { }, rowUpdated, bounded.Token);
        else await EnsureInitialOwnerPathAuthorityAsync(retained.Paths, retained.State, Current, ProfileCurrent, () => { }, bounded.Token);
        Current();
    }
    private sealed class OwnerFeatureIdleAdoption : IDisposable
    {
        private readonly WorkflowWorkspace workspace;
        private readonly string runId, conversationId;
        private readonly CancellationTokenSource invalidation = new();
        private string? observedRoot;
        private bool changed, disposed;
        internal OwnerFeatureIdleAdoption(WorkflowWorkspace workspace, string runId, string conversationId)
        { this.workspace = workspace; this.runId = runId; this.conversationId = conversationId; workspace.SnapshotChanged += Changed; }
        private void Changed(object? sender, EventArgs args)
        {
            if (disposed || changed) return;
            if (!workspace.MutationPending && workspace.Snapshot is { MutationUncertain: false } snapshot && snapshot.ConversationId == conversationId &&
                (observedRoot is not null && snapshot.RunId == observedRoot || snapshot.RunId == runId &&
                    snapshot.Run is { IsTerminal: true } prior && prior.EffectState != WorkflowEffectState.Unknown)) return;
            changed = true; invalidation.Cancel(); // Sticky: selecting away then back cannot rebase this capture.
        }
        internal bool Matches(WorkflowWorkspace current) => !disposed && !changed && ReferenceEquals(current, workspace) &&
            !workspace.MutationPending && workspace.Snapshot is { MutationUncertain: false, Run: { IsTerminal: true } run } snapshot &&
            snapshot.ConversationId == conversationId && snapshot.RunId == runId && run.Id == runId && run.EffectState != WorkflowEffectState.Unknown;
        internal string RunId => runId;
        internal CancellationToken Token => invalidation.Token;
        internal void AllowObservedRoot(string actualRunId) { if (!disposed && !changed) observedRoot = actualRunId; }
        public void Dispose() { if (disposed) return; disposed = true; workspace.SnapshotChanged -= Changed; invalidation.Dispose(); }
    }
    private OwnerFeatureIdleAdoption? CaptureOwnerFeatureIdleAdoption()
    {
        Dispatcher.VerifyAccess();
        if (!IsNativeChat || nativeChat is not { MutationPending: false } workspace ||
            workspace.Snapshot is not { MutationUncertain: false, Run: { IsTerminal: true } run } snapshot ||
            snapshot.RunId != run.Id || snapshot.ConversationId != CurrentConversationId || run.EffectState == WorkflowEffectState.Unknown)
            return null;
        return new(workspace, run.Id, snapshot.ConversationId);
    }
    private async Task<bool> ObserveAcceptedOwnerTaskRunAsync(PluginFeatureReceiptV1 receipt,
        LocalWorkerNativeFeatureOriginV1 origin, OwnerFeatureRead read, Func<bool> bindingCurrent, CancellationToken token,
        OwnerFeatureIdleAdoption? idleAdoption = null)
    {
        Dispatcher.VerifyAccess();
        var admission = receipt.Admission ?? throw new InvalidDataException("The original admission is unavailable.");
        var workspace = nativeChat;
        if (!IsNativeChat || workspace is null || TryConversationProfile() is not { } visible) return false;
        // A stored receipt after a lost reply may be observed after the proposing call ended.
        // Capture only the exact currently displayed terminal run; chronological proof below
        // prevents an older original from replacing a newer selection. This is not a latest lookup.
        using var observedIdle = admission.ProviderRuntime == "service" && idleAdoption is null ? CaptureOwnerFeatureIdleAdoption() : null;
        var idle = idleAdoption ?? observedIdle;
        var displayed = new LocalWorkerOwnerChatSelectionV1(visible.Id, visible.Revision, ConversationProjectId, conversationSelectionVersion);
        if (origin.OwnerChatSelection is { } committed && committed != displayed) return false;
        var generation = pluginGeneration; var workflowChoice = mainChatWorkflowChoiceRevision;
        bool CanAdopt()
        {
            Dispatcher.VerifyAccess();
            return !Lifetime.IsCancellationRequested && bindingCurrent() && ReferenceEquals(nativeChat, workspace) &&
                IsNativeChat && CurrentConversationId == origin.ConversationId && pluginGeneration == generation &&
                conversationSelectionVersion == displayed.SelectionVersion && mainChatWorkflowChoiceRevision == workflowChoice &&
                !ownerChatProjectChangePending && ConversationProjectId == displayed.ProjectId &&
                TryConversationProfile() is { } current && current.Id == displayed.ProfileId && current.Revision == displayed.ProfileRevision &&
                pendingSubmission is null && retainedNativeSubmission is null && !workspace.MutationPending &&
                workspace.Snapshot is { MutationUncertain: false } snapshot && snapshot.ConversationId == origin.ConversationId &&
                (snapshot.RunId is null || snapshot.RunId == admission.RunId ||
                    admission.ProviderRuntime == "service" && idle?.Matches(workspace) == true);
        }
        if (!CanAdopt()) return false;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime.Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(15));
        // Read only the ACTUAL returned original RID. Predictable names never select work.
        var reply = await read("jobs.workflow.get", new { id = admission.RunId }, bounded.Token);
        if (!CanAdopt()) return false;
        if (!reply.Success || reply.Data.ValueKind != JsonValueKind.Object ||
            System.Text.Encoding.UTF8.GetByteCount(reply.Data.GetRawText()) > 1024 * 1024)
            throw new InvalidDataException("The original Main run could not be confirmed.");
        var run = CerebralJson.Read<WorkflowRun>(reply.Data);
        if (run.Id != admission.RunId || run.Submission is not { } submitted || submitted.RequestId != admission.RunId ||
            submitted.ConversationId != origin.ConversationId || submitted.ProfileId != displayed.ProfileId ||
            submitted.ProjectId != displayed.ProjectId || submitted.ParentRunId is not null ||
            submitted.DefinitionId != ConversationControlClient.ChatDefinitionId ||
            submitted.InitialHostOperation is not { } marker || marker.SchemaVersion != WorkflowInitialHostOperationContract.SchemaVersion ||
            marker.HostRequestId != admission.RequestId || marker.EffectId != admission.EffectId ||
            run.HostCommands is null || run.HostCommands.Any(item => item is null))
            throw new InvalidDataException("The original Main run differs from its recorded owner admission.");
        var originals = run.HostCommands.Where(item => item.RequestId == admission.RequestId).ToArray();
        if (originals.Length != 1 || originals[0].EffectId != admission.EffectId || originals[0].IntentKey != receipt.IntentKey ||
            originals[0].ClientIntentSha256 != receipt.ProposalSha256 || originals[0].IntentSha256 != admission.AdmissionSha256)
            throw new InvalidDataException("The original Main entry differs from its feature receipt.");
        if (admission.ProviderRuntime == "service")
        {
            ValidateOwnerInitialServiceRoot(run, originals[0], receipt, origin);
            if (idle?.Matches(workspace) == true && idle.RunId != run.Id)
            {
                var previousReply = await read("jobs.workflow.get", new { id = idle.RunId }, bounded.Token);
                if (!CanAdopt()) return false;
                if (!previousReply.Success || previousReply.Data.ValueKind != JsonValueKind.Object ||
                    System.Text.Encoding.UTF8.GetByteCount(previousReply.Data.GetRawText()) > 1024 * 1024)
                    throw new InvalidDataException("The captured prior Main run could not be confirmed.");
                var previous = CerebralJson.Read<WorkflowRun>(previousReply.Data);
                if (previous.Id != idle.RunId || previous.Submission.ConversationId != origin.ConversationId ||
                    previous.Submission.ProfileId != submitted.ProfileId || previous.Submission.ProjectId != submitted.ProjectId ||
                    previous.Submission.ParentRunId is not null || previous.Submission.DefinitionId != ConversationControlClient.ChatDefinitionId ||
                    previous.Status is not (WorkflowStatus.Completed or WorkflowStatus.Failed or WorkflowStatus.Cancelled) ||
                    previous.Effect?.State == WorkflowEffectState.Unknown || submitted.ConversationSequence <= previous.Submission.ConversationSequence)
                    throw new InvalidDataException("The returned service root does not advance the captured terminal Main run.");
            }
        }
        var paths = await read("conversations.paths.get", new { id = origin.ConversationId }, bounded.Token);
        if (!CanAdopt()) return false;
        if (!paths.Success) throw new InvalidDataException("The accepted Main path owner could not be read.");
        var saved = ConversationPathSnapshot.Read(paths.Data, origin.ConversationId);
        if (saved.ProfileId != submitted.ProfileId || saved.ProjectId != submitted.ProjectId ||
            submitted.ConversationSequence == 0 && saved.Initial?.FirstRequestId != run.Id)
            throw new InvalidDataException("The recorded Main path owner differs from its actual initial admission.");
        idle?.AllowObservedRoot(run.Id); // Only after actual root/context/entry/path proof, never a derived-ID hint.
        var selected = await workspace.OpenRunSnapshotAsync(admission.RunId, CanAdopt, bounded.Token);
        if (!CanAdopt() || selected.RunId != run.Id || selected.ConversationId != origin.ConversationId || selected.Run?.ProfileId != submitted.ProfileId)
            throw new InvalidDataException("The original Main view was not adopted by its captured owner.");
        if (ownerOperationPathPreparation is { } retained && retained.Paths.ConversationId == origin.ConversationId)
        { retained.State.State = "accepted_owner_observed"; retained.State.DispatchAttempted = true; }
        return true;
    }
    private static void ValidateOwnerInitialServiceRoot(WorkflowRun run, WorkflowHostCommandEntry entry,
        PluginFeatureReceiptV1 receipt, LocalWorkerNativeFeatureOriginV1 origin)
    {
        // Main has no Conversation/Worker dependency. This closed DATA join is deliberately
        // limited to the original native ROOT, not a provider instance or descendant frame.
        var admission = receipt.Admission ?? throw new InvalidDataException("The original service admission is unavailable.");
        var context = run.Submission.InitialHostOperation?.HostContext ?? throw new InvalidDataException("The original service context is unavailable.");
        if (JsonSerializer.SerializeToUtf8Bytes(context).Length > WorkflowInitialHostOperationContract.MaximumContextBytes)
            throw new InvalidDataException("The original service context exceeds its bound.");
        OwnerServiceFields(context, ["schemaVersion", "executionShape", "mode", "mainConversationId", "rootRunId", "coordinateRequestId", "proposal", "target"]);
        if (!OwnerServiceVersion(context) || OwnerServiceText(context, "executionShape", 64) != "service-command/1" ||
            OwnerServiceText(context, "mode", 16) != "main" || OwnerServiceText(context, "mainConversationId", 128) != origin.ConversationId ||
            OwnerServiceText(context, "rootRunId", 128) != run.Id)
            throw new InvalidDataException("The service context is not the actual original Main root.");
        var proposal = PluginFeatureContractV1.ReadProposal(context.GetProperty("proposal"));
        if (proposal.ExpectedChat.ConversationId != origin.ConversationId || proposal.IntentKey != receipt.IntentKey ||
            proposal.ProposalSha256 != receipt.ProposalSha256 || proposal.Requirement.ProviderRuntime != "service" ||
            proposal.Requirement.ProviderId != admission.ProviderId || proposal.Requirement.Operation != admission.Operation ||
            PluginFeatureInitialOperationIdentity.MainRunId(proposal) != run.Id ||
            OwnerServiceText(context, "coordinateRequestId", 128) != PluginFeatureInitialOperationIdentity.CoordinateRequestId(proposal))
            throw new InvalidDataException("The original service proposal differs from the returned Main root.");
        var target = context.GetProperty("target");
        OwnerServiceFields(target, ["providerId", "providerVersion", "providerGeneration", "providerFingerprint", "mappingSha256",
            "commandId", "commandVersion", "inputSchemaSha256", "outputSchemaSha256"]);
        var command = OwnerServiceText(target, "commandId", 256);
        var commandVersion = target.GetProperty("commandVersion");
        if (OwnerServiceText(target, "providerId", 100) != admission.ProviderId ||
            OwnerServiceText(target, "providerVersion", 160) != admission.ProviderVersion ||
            OwnerServiceText(target, "providerGeneration", 160) != admission.ProviderGeneration ||
            !command.StartsWith(admission.ProviderId + ":", StringComparison.Ordinal) ||
            commandVersion.ValueKind != JsonValueKind.Number || !commandVersion.TryGetInt32(out var version) || version is < 1 or > 65535 ||
            OwnerServiceDigest(target, "inputSchemaSha256") != admission.Operation.InputSchemaSha256 ||
            OwnerServiceDigest(target, "outputSchemaSha256") != admission.Operation.OutputSchemaSha256)
            throw new InvalidDataException("The original service mapping differs from its admission.");
        var fingerprint = OwnerServiceDigest(target, "providerFingerprint");
        var mapping = OwnerServiceDigest(target, "mappingSha256");
        var provenance = entry.HostProvenance ?? throw new InvalidDataException("The original service provenance is unavailable.");
        if (JsonSerializer.SerializeToUtf8Bytes(provenance).Length > WorkflowHostCommandContract.MaximumProvenanceBytes)
            throw new InvalidDataException("The original service provenance exceeds its bound.");
        if (!provenance.TryGetProperty("schemaVersion", out var provenanceSchema) || !provenanceSchema.TryGetInt32(out var provenanceVersion))
            throw new InvalidDataException("The original service provenance version is invalid.");
        string[] provenanceFields = ["schemaVersion", "providerRuntime", "providerId", "providerVersion", "providerGeneration", "providerFingerprint",
            "operation", "targetKind", "targetId", "targetVersion", "mappingSha256", "outputSchema", "consumerRuntime", "consumerId", "mainConversationId", "hostOperation"];
        if (provenanceVersion == 2)
        {
            OwnerServiceFields(provenance, [.. provenanceFields, "ownerAdmission"]);
            ValidateOwnerRecoveryEvidence(provenance.GetProperty("ownerAdmission"), proposal);
        }
        else
        {
            if (provenanceVersion != 1) throw new InvalidDataException("Unsupported original service provenance version.");
            OwnerServiceFields(provenance, provenanceFields);
        }
        var hostOperation = provenance.GetProperty("hostOperation");
        OwnerServiceFields(hostOperation, ["executionShape", "nativeInputSchemaSha256", "nativeOutputSchemaSha256"]);
        if (OwnerServiceText(provenance, "providerRuntime", 16) != "service" ||
            OwnerServiceText(provenance, "providerId", 100) != admission.ProviderId ||
            OwnerServiceText(provenance, "providerVersion", 160) != admission.ProviderVersion ||
            OwnerServiceText(provenance, "providerGeneration", 160) != admission.ProviderGeneration ||
            OwnerServiceDigest(provenance, "providerFingerprint") != fingerprint || OwnerServiceDigest(provenance, "mappingSha256") != mapping ||
            OwnerServiceText(provenance, "targetKind", 32) != "workflow-command" || OwnerServiceText(provenance, "targetId", 256) != command ||
            provenance.GetProperty("targetVersion").ValueKind != JsonValueKind.Number ||
            !provenance.GetProperty("targetVersion").TryGetInt32(out var retainedVersion) || retainedVersion != version ||
            OwnerServiceText(provenance, "consumerRuntime", 16) != "desktop" || OwnerServiceText(provenance, "consumerId", 100) != origin.PluginId ||
            OwnerServiceText(provenance, "mainConversationId", 128) != origin.ConversationId ||
            OwnerServiceText(hostOperation, "executionShape", 64) != "owned-main-service-command/1" ||
            OwnerServiceDigest(hostOperation, "nativeInputSchemaSha256") != admission.Operation.InputSchemaSha256 ||
            OwnerServiceDigest(hostOperation, "nativeOutputSchemaSha256") != admission.Operation.OutputSchemaSha256 ||
            PluginFeatureContractV1.ComputeSchemaSha256(provenance.GetProperty("outputSchema")) != admission.Operation.OutputSchemaSha256)
            throw new InvalidDataException("The retained service provenance differs from the original root.");
        var operation = provenance.GetProperty("operation");
        OwnerServiceFields(operation, ["id", "contractId", "version", "inputSchemaSha256", "outputSchemaSha256"]);
        if (OwnerServiceText(operation, "id", 128) != admission.Operation.Id || OwnerServiceText(operation, "contractId", 128) != admission.Operation.ContractId ||
            operation.GetProperty("version").ValueKind != JsonValueKind.Number || !operation.GetProperty("version").TryGetInt32(out var operationVersion) ||
            operationVersion != admission.Operation.Version || OwnerServiceDigest(operation, "inputSchemaSha256") != admission.Operation.InputSchemaSha256 ||
            OwnerServiceDigest(operation, "outputSchemaSha256") != admission.Operation.OutputSchemaSha256)
            throw new InvalidDataException("The retained service operation differs from its receipt.");
    }
    private static void OwnerServiceFields(JsonElement value, string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The service metadata must be a closed object.");
        var fields = value.EnumerateObject().Select(field => field.Name).ToArray();
        if (fields.Length != names.Length || fields.Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            fields.Except(names, StringComparer.Ordinal).Any()) throw new InvalidDataException("The service metadata contains ambiguous or unsupported fields.");
    }
    private static bool OwnerServiceVersion(JsonElement value) => value.GetProperty("schemaVersion").ValueKind == JsonValueKind.Number &&
        value.GetProperty("schemaVersion").TryGetInt32(out var version) && version == 1;
    private static string OwnerServiceText(JsonElement value, string name, int maximum)
    {
        var field = value.GetProperty(name);
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } text || string.IsNullOrWhiteSpace(text) ||
            text.Length > maximum || text.Any(char.IsControl)) throw new InvalidDataException("The original service metadata has invalid text.");
        _ = new System.Text.UTF8Encoding(false, true).GetByteCount(text); return text;
    }
    private static string OwnerServiceDigest(JsonElement value, string name)
    {
        var digest = OwnerServiceText(value, name, 64);
        if (digest.Length != 64 || digest.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("The original service metadata digest is invalid.");
        return digest;
    }
    private static InitialOwnerPathPreparation OwnerPathPreparation(FreshChatPreparation prepared) => new(
        prepared.Draft.ConversationId, prepared.Request.RequestId, prepared.ProfileId, prepared.ProfileRevision,
        prepared.ProjectId, prepared.WorkingDirectory, prepared.Grants);
    private static object FreshChatInitialTuple(FreshChatPreparation prepared) => InitialOwnerPathTuple(OwnerPathPreparation(prepared));
    private static object InitialOwnerPathTuple(InitialOwnerPathPreparation prepared) => new
    {
        firstRequestId = prepared.FirstRequestId, profileId = prepared.ProfileId,
        expectedProfileRevision = prepared.ProfileRevision, projectId = prepared.ProjectId,
        workingDirectory = prepared.WorkingDirectory
    };

    private static bool InitialChatReadbackMatches(JsonElement value, FreshChatPreparation prepared, bool acceptedOwner = false) =>
        OwnerPathReadbackMatches(value, OwnerPathPreparation(prepared), acceptedOwner);
    private static bool OwnerPathReadbackMatches(JsonElement value, InitialOwnerPathPreparation prepared, bool acceptedOwner = false)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != value.EnumerateObject().Count()) return false;
        bool Text(JsonElement item, string name, string? expected) => item.TryGetProperty(name, out var actual) &&
            (expected is null ? actual.ValueKind == JsonValueKind.Null :
                actual.ValueKind == JsonValueKind.String && actual.GetString() == expected);
        if (!Text(value, "id", prepared.ConversationId) || !Text(value, "profileId", prepared.ProfileId) ||
            !Text(value, "projectId", prepared.ProjectId) || !Text(value, "root", prepared.WorkingDirectory) ||
            !Text(value, "rootState", acceptedOwner ? prepared.WorkingDirectory is null ? "unbound" : "bound" : "prepared") ||
            !Text(value, "initialState", acceptedOwner ? "accepted" : "prepared") ||
            !value.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt64(out var number) || (acceptedOwner ? number < 1 : number != 1) ||
            !value.TryGetProperty("initial", out var initial) || initial.ValueKind != JsonValueKind.Object ||
            initial.EnumerateObject().Count() != 5 ||
            !Text(initial, "firstRequestId", prepared.FirstRequestId) || !Text(initial, "profileId", prepared.ProfileId) ||
            !Text(initial, "projectId", prepared.ProjectId) || !Text(initial, "workingDirectory", prepared.WorkingDirectory) ||
            !initial.TryGetProperty("expectedProfileRevision", out var expected) || expected.ValueKind != JsonValueKind.Number || !expected.TryGetInt32(out var profileRevision) ||
            profileRevision != prepared.ProfileRevision) return false;
        // After accepted-owner readback the SDK must resolve its original RID; later grant revisions do not reprepare it.
        if (acceptedOwner) return true;
        if (!value.TryGetProperty("grants", out var grants) || grants.ValueKind != JsonValueKind.Array ||
            grants.GetArrayLength() != prepared.Grants.Length) return false;
        var returned = grants.EnumerateArray().ToArray();
        for (var i = 0; i < returned.Length; i++)
            if (returned[i].ValueKind != JsonValueKind.Object || returned[i].EnumerateObject().Count() != 2 ||
                !Text(returned[i], "path", prepared.Grants[i].Path) || !Text(returned[i], "access", prepared.Grants[i].Access)) return false;
        return true;
    }

    private async Task EnsureFreshChatAuthorityAsync(WorkflowConversationSubmission request, CancellationToken token)
    {
        // Accepted retry and every later turn use the saved immutable owner, never fresh preparation.
        if (freshChatDraft?.Selection.ProfileId is null || nativeChat?.Snapshot?.Run is not null || freshChatInitialAccepted && freshChatPreparation?.Draft.ConversationId == durableConversationId) return;
        var prepared = freshChatPreparation;
        if (prepared is null || !ReferenceEquals(prepared.Request, request))
            throw new InvalidOperationException("The first request has no frozen path preparation. Start a new chat.");
        // SDK submission may have committed despite a lost acknowledgement. Its exact retained retry
        // must reach accepted-RID lookup before any fresh profile or path-preparation admission.
        if (freshChatInitialDispatchAttempted && FreshChatPreparationBindingCurrent(prepared)) return;
        void Current()
        {
            token.ThrowIfCancellationRequested();
            RequireSemanticAttachCurrent();
            if (!FreshChatPreparationBindingCurrent(prepared))
                throw new InvalidOperationException("The first request belongs to its original connection. Start a new chat.");
        }
        void ProfileCurrent()
        {
            Current();
            if (TryConversationProfile() is not { } profile || profile.Id != prepared.ProfileId || profile.Revision != prepared.ProfileRevision)
                throw new InvalidOperationException("The first request's persisted profile changed. Start a new chat.");
        }
        var state = new InitialOwnerPathState { SaveAttempted = freshChatAuthoritySaveAttempted,
            DispatchAttempted = freshChatInitialDispatchAttempted, State = freshChatAuthorityState, PreparedRevision = freshChatPreparedRevision };
        void Publish()
        {
            if (!ReferenceEquals(freshChatPreparation, prepared)) return;
            freshChatAuthoritySaveAttempted = state.SaveAttempted; freshChatInitialDispatchAttempted = state.DispatchAttempted;
            freshChatAuthorityState = state.State; freshChatPreparedRevision = state.PreparedRevision;
        }
        // This is the SAME real retained human request, not a synthetic plugin or JSON
        // approval. Captured-only DATA reserved no Initial, so it cannot lock this chat.
        var recoveryRow = await ReadRecoveryRowAsync(prepared.Draft.ConversationId, Current, token);
        ProfileCurrent();
        if (recoveryRow is { AuthorityState: "captured-only" } ||
            state.SaveAttempted && recoveryRow is { AuthorityState: "initial", PreparationCaptureEntry: null })
            await PrepareCapturedPathAuthorityAsync(OwnerPathPreparation(prepared), state, recoveryRow!, null,
                Current, ProfileCurrent, Publish, null, token);
        else await EnsureInitialOwnerPathAuthorityAsync(OwnerPathPreparation(prepared), state, Current, ProfileCurrent, Publish, token);
    }

    private async Task EnsureInitialOwnerPathAuthorityAsync(InitialOwnerPathPreparation prepared, InitialOwnerPathState state,
        Action Current, Action ProfileCurrent, Action Publish, CancellationToken token)
    {
        Current();
        using var captured = nativePreferenceCommandOverride is null ? CreateIndependentClient() : null;
        var command = NativePreferenceCommand(captured);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime.Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(15));
        async Task<bool> Read()
        {
            var reply = await command("conversations.paths.get", new { id = prepared.ConversationId }, bounded.Token);
            Current();
            if (!reply.Success) return false;
            if (OwnerPathReadbackMatches(reply.Data, prepared, acceptedOwner: true))
            {
                state.DispatchAttempted = true;
                state.State = "accepted_owner_observed"; Publish();
                return true;
            }
            if (!OwnerPathReadbackMatches(reply.Data, prepared)) return false;
            ProfileCurrent();
            state.PreparedRevision = 1; state.State = "prepared"; Publish(); return true;
        }
        try
        {
            // An uncertain earlier attempt is read first. Only an explicit retry can reach this method again.
            if (state.SaveAttempted && await Read()) return;
            ProfileCurrent();
            state.SaveAttempted = true;
            state.State = "held"; Publish();
            try
            {
                var reply = await command("conversations.paths.save", new
                {
                    id = prepared.ConversationId, expectedRevision = 0,
                    grants = prepared.Grants, initial = InitialOwnerPathTuple(prepared)
                }, bounded.Token);
                Current();
                if (!reply.Success) throw new InvalidOperationException("The initial path preparation was refused.");
            }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or IOException or
                ArgumentException or JsonException or TimeoutException or OperationCanceledException)
            {
                // A failure response does not prove rollback. Confirm only the exact original initial tuple.
                try { if (await Read()) return; }
                catch (Exception readError) when (readError is InvalidOperationException or HttpRequestException or IOException or
                    ArgumentException or JsonException or TimeoutException or OperationCanceledException)
                { throw new InvalidOperationException("No generation was submitted. Initial path authority is held; retry the same request or start a new chat.", new AggregateException(error, readError)); }
                throw new InvalidOperationException("No generation was submitted. Initial path authority is unconfirmed; retry this same request or start a new chat.", error);
            }
            if (!await Read())
                throw new InvalidOperationException("No generation was submitted. Initial path authority did not match the original request; retry it or start a new chat.");
        }
        catch
        {
            state.State = "held"; state.PreparedRevision = null; Publish();
            throw;
        }
    }
}
