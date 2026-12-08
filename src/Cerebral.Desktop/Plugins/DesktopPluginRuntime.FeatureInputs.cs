using System.IO;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;

namespace Cerebral.Desktop.Plugins;

/// <summary>A host-captured display handle, not plugin-supplied authority. Old uncommitted
/// drafts become stale; an original handle remains data-only for its original intent.</summary>
public sealed class DesktopHostedFeatureInputAction
{
    internal DesktopHostedFeatureInputAction(object slot, object? draft, object? original, string pluginId,
        string label, DesktopConversationBinding binding, DesktopFeatureInputStateV1 state, bool inspect, bool retry)
    { SlotIdentity = slot; DraftIdentity = draft; OriginalIdentity = original; PluginId = pluginId;
        Label = label; Binding = binding; State = state; CanInspectOriginal = inspect; CanRetryOriginal = retry; }
    internal object SlotIdentity { get; }
    internal object? DraftIdentity { get; }
    internal object? OriginalIdentity { get; }
    internal DesktopConversationBinding Binding { get; }
    public string PluginId { get; }
    public string Label { get; }
    public DesktopFeatureInputStateV1 State { get; }
    public bool HasOriginal => OriginalIdentity is not null;
    public bool CanInspectOriginal { get; }
    public bool CanRetryOriginal { get; }
}

public sealed partial class DesktopPluginRuntime
{
    // At most 32 dynamic declarations per plugin (existing 16-per-slot limits),
    // 128 across this runtime and 192 KiB retained per declaration (<24 MiB total).
    // Caller-owned old handles are immutable references, not a runtime history/index.
    private const int MaximumFeatureInputSlots = 128, MaximumFeatureInputRetainedBytes = 192 * 1024;
    private sealed record FeatureInputDraft(long Revision, DesktopConversationBinding Binding,
        string Summary, string IntentKey, JsonElement Arguments);
    private sealed class FeatureInputOriginal(FeatureInputDraft draft, PluginFeatureProposalV1 proposal)
    {
        internal readonly FeatureInputDraft Draft = draft;
        internal readonly PluginFeatureProposalV1 Proposal = proposal;
        internal PluginFeatureReceiptV1? Receipt;
        internal DesktopFeatureCaptureDisposition? CaptureDisposition;
        internal bool InFlight, HadUncertainty, RetryAllowed;
    }
    private sealed class FeatureInputSlot(LoadedPlugin owner, DesktopMountFeatureInputAction declaration,
        PluginFeatureRequirementV1 requirement)
    {
        internal readonly LoadedPlugin Owner = owner;
        internal readonly DesktopMountFeatureInputAction Declaration = declaration;
        internal readonly PluginFeatureRequirementV1 Requirement = requirement;
        internal long Revision;
        internal FeatureInputDraft? Draft;
        internal FeatureInputOriginal? Original;
        internal bool Publishing, RouteInFlight;
    }

    private FeatureInputSlot FreezeFeatureInput(LoadedPlugin owner, DesktopMountDescriptor descriptor,
        DesktopMountFeatureInputAction action, DesktopPluginManifest manifest, IReadOnlyList<string> declaredFacets,
        IReadOnlyList<PluginFeatureRequirementV1> requirements)
    {
        if (manifest.SchemaVersion != 4 ||
            !declaredFacets.Contains(PluginFeatureContractV1.RequiredHostFacet, StringComparer.Ordinal) ||
            !declaredFacets.Contains(DesktopFeatureInputContractV1.RequiredHostFacet, StringComparer.Ordinal) ||
            descriptor.Slot is not (DesktopMountSlots.ComposerActions or DesktopMountSlots.WorkspaceActions))
            throw new InvalidDataException("Dynamic feature inputs require schema four, both facets and an action slot.");
        ValidateInputText(action.Label, 100, 400);
        if (action.ToolTip is { } tip) ValidateInputText(tip, 512, 2048);
        var requirement = PluginFeatureRequirementsPolicy.Read(JsonSerializer.SerializeToElement(new[] { action.Requirement },
            new JsonSerializerOptions(JsonSerializerDefaults.Web))).Single();
        if (requirements.SingleOrDefault(item => item.Key == requirement.Key) != requirement)
            throw new InvalidDataException("Dynamic feature input requires its exact declared feature requirement.");
        if (loaded.Values.Sum(item => item.Mounts.Count(mount => mount.Value is FeatureInputSlot)) +
            owner.Mounts.Count(mount => mount.Value is FeatureInputSlot) >= MaximumFeatureInputSlots)
            throw new InvalidDataException("The runtime feature input declaration limit was reached.");
        return new(owner, action with { Descriptor = descriptor }, requirement);
    }

    private FeatureInputSlot InputSlot(LoadedPlugin owner, string slot, string id)
    {
        dispatcher.VerifyAccess();
        if (disposed || !loaded.TryGetValue(owner.Id, out var current) || !ReferenceEquals(current, owner))
            throw new InvalidOperationException("The feature input owner is not published or has retired.");
        return owner.Mounts.Where(mount => mount.Descriptor.Slot == slot && mount.Descriptor.Id == id)
            .Select(mount => mount.Value).OfType<FeatureInputSlot>().SingleOrDefault()
            ?? throw new InvalidOperationException("No such dynamic feature input was declared by this plugin.");
    }
    private void RequireInputSlot(FeatureInputSlot slot)
    {
        if (!ReferenceEquals(InputSlot(slot.Owner, slot.Declaration.Descriptor.Slot, slot.Declaration.Descriptor.Id), slot))
            throw new InvalidOperationException("The dynamic feature declaration changed.");
    }
    private DesktopFeatureInputStateV1 ReadFeatureInput(LoadedPlugin owner, string slot, string id, DesktopConversationBinding binding)
    {
        var input = InputSlot(owner, slot, id);
        using var reader = BeginInvocation(owner);
        RequireInputBinding(binding);
        return InputState(input, binding);
    }
    private DesktopFeatureInputStateV1 ReplaceFeatureInput(LoadedPlugin owner, DesktopFeatureInputUpdateV1 update)
    {
        ArgumentNullException.ThrowIfNull(update);
        var slot = InputSlot(owner, update.Slot, update.ActionId);
        DesktopFeatureInputStateV1 result;
        using (BeginInvocation(owner))
        {
            RequireInputBinding(update.Binding);
            if (slot.Publishing || changingContributions || notifyingChanged || presentationDepth != 0)
                throw new InvalidOperationException("Stage feature inputs after the current presentation callback completes.");
            if (slot.Revision != update.ExpectedRevision || slot.Revision == long.MaxValue)
                throw new InvalidOperationException("The feature input revision changed or is exhausted.");
            ValidateInputText(update.Summary, 512, 2048);
            // Same canonical validator as actual proposals: closed duplicate aliases, valid
            // Unicode, object args, input byte/depth/node bounds. The clone owns its bytes.
            var intent = "input-" + Guid.NewGuid().ToString("N");
            var proposal = PluginFeatureContractV1.CreateProposal(intent,
                new(update.Binding.Generation, update.Binding.SessionId!), slot.Requirement, update.Arguments);
            var draft = new FeatureInputDraft(checked(slot.Revision + 1), update.Binding, update.Summary,
                intent, proposal.Arguments.Clone());
            RequireInputBudget(draft, slot.Original);
            slot.Revision = draft.Revision; slot.Draft = draft;
            result = InputState(slot, update.Binding);
        }
        PublishInputChange(slot);
        return result;
    }
    private void RequireInputBinding(DesktopConversationBinding binding)
    {
        if (binding.SessionId is null || binding != host.GetConversation().Binding)
            throw new InvalidOperationException("The feature input chat changed or is not saved.");
    }
    private static void ValidateInputText(string value, int maxCharacters, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxCharacters || value.Any(char.IsControl) ||
            new UTF8Encoding(false, true).GetByteCount(value) > maxBytes)
            throw new InvalidDataException("Feature input display text must be bounded, visible and valid Unicode.");
    }
    private string? InputCompatibility(FeatureInputSlot slot)
    {
        var availability = featurePreflights.GetValueOrDefault(slot.Owner.Id)?.Requirements
            .SingleOrDefault(item => item.Key == slot.Requirement.Key);
        return availability?.Available == true ? null : FeatureMessage(availability?.Code ?? "unknown");
    }
    private static bool Terminal(FeatureInputOriginal? original) => original?.Receipt is { Admission: not null } receipt &&
        receipt.OriginalOutcome is "succeeded" or "failed" or "cancelled" or "rejected-before-dispatch";
    private string? CannotCommitInput(FeatureInputSlot slot, DesktopConversationBinding binding)
    {
        if (slot.RouteInFlight) return "Wait for the current original observation to finish.";
        if (slot.Draft is not { } draft || draft.Binding != binding) return "Stage inputs for this current chat.";
        if (slot.Original is { } original)
        {
            if (original.InFlight || !Terminal(original)) return original.Proposal.ExpectedChat.ConversationId != binding.SessionId
                ? "Return to the original chat to inspect its unresolved action."
                : original.CaptureDisposition is { } deferred ? DesktopFeatureCaptureDeferredException.MessageFor(deferred)
                : original.HadUncertainty ? "The original observation is uncertain. Inspect this same action; do not resend it."
                : "Inspect the original action before committing a different draft.";
            if (original.Draft.Revision == draft.Revision) return "Stage a new draft before committing another action.";
        }
        if (!ActiveMounts.Any(mount => ReferenceEquals(mount.Value, slot))) return "This action is not currently displayed.";
        return InputCompatibility(slot);
    }
    private DesktopFeatureInputStateV1 InputState(FeatureInputSlot slot, DesktopConversationBinding binding)
    {
        var draft = slot.Draft is { } input && input.Binding == binding
            ? new DesktopFeatureInputSnapshotV1(input.Revision, binding, input.Summary, input.Arguments.Clone()) : null;
        var original = slot.Original is { } prior && prior.Proposal.ExpectedChat.ConversationId == binding.SessionId
            ? new DesktopFeatureOriginalV1(prior.Draft.Revision, NativeProposal(prior.Proposal),
                prior.Receipt is { } receipt ? NativeReceipt(receipt) : null, prior.InFlight || !Terminal(prior)) : null;
        var reason = CannotCommitInput(slot, binding);
        return new(slot.Declaration.Descriptor.Slot, slot.Declaration.Descriptor.Id, slot.Revision, draft, original, reason is null, reason);
    }
    private static DesktopPluginFeatureProposalV1 NativeProposal(PluginFeatureProposalV1 proposal) =>
        PluginFeatureContractV1.Serialize(proposal).Deserialize<DesktopPluginFeatureProposalV1>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict })!;
    private static void RequireInputBudget(FeatureInputDraft? draft, FeatureInputOriginal? original,
        PluginFeatureReceiptV1? candidateReceipt = null)
    {
        var size = draft is null ? 0 : PluginFeatureContractV1.CanonicalBytes(draft.Arguments).Length +
            Encoding.UTF8.GetByteCount(draft.Summary) + 1024;
        if (original is not null)
        {
            size += PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(original.Proposal)).Length +
                Encoding.UTF8.GetByteCount(original.Draft.Summary) + 1024;
            if ((candidateReceipt ?? original.Receipt) is { } receipt)
                size += PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(receipt)).Length;
        }
        if (size > MaximumFeatureInputRetainedBytes) throw new InvalidDataException("The retained feature input bound was reached; nothing changed.");
    }
    public IReadOnlyList<DesktopHostedFeatureInputAction> FeatureInputActionsFor(string slot)
    {
        dispatcher.VerifyAccess();
        var binding = host.GetConversation().Binding;
        return ActiveMounts.Where(mount => mount.Descriptor.Slot == slot).Select(mount => mount.Value).OfType<FeatureInputSlot>()
            .Select(input =>
            {
                using var reader = BeginInvocation(input.Owner);
                var original = input.Original;
                var sameChat = binding.SessionId is not null && original?.Proposal.ExpectedChat.ConversationId == binding.SessionId;
                var state = InputState(input, binding);
                return new DesktopHostedFeatureInputAction(input, input.Draft, original, input.Owner.Id,
                    input.Declaration.Label, binding, state, sameChat && !input.RouteInFlight && original?.InFlight == false,
                    sameChat && !input.RouteInFlight && original is { InFlight: false, RetryAllowed: true, HadUncertainty: false } &&
                        original.Draft.Binding == binding && InputCompatibility(input) is null);
            }).ToArray();
    }
    public async Task<DesktopPluginFeatureReceiptV1> CommitFeatureInputAsync(DesktopHostedFeatureInputAction display,
        CancellationToken token = default)
    {
        dispatcher.VerifyAccess();
        if (display.SlotIdentity is not FeatureInputSlot slot) throw new ArgumentException("Invalid feature display.");
        RequireInputSlot(slot);
        RequireInputBinding(display.Binding);
        if (display.DraftIdentity is not FeatureInputDraft draft || !ReferenceEquals(slot.Draft, draft) ||
            slot.Revision != display.State.Revision || CannotCommitInput(slot, display.Binding) is { })
            throw new InvalidOperationException("The displayed draft changed or its original action is unresolved.");
        // Reserve before any await. Draft changes after this point cannot rewrite Original.
        var proposal = PluginFeatureContractV1.CreateProposal(draft.IntentKey,
            new(display.Binding.Generation, display.Binding.SessionId!), slot.Requirement, draft.Arguments);
        var original = new FeatureInputOriginal(draft, proposal);
        RequireInputBudget(slot.Draft, original);
        // Acquire the actual instance reader before mutating state or entering a provider route.
        var reader = BeginInvocation(slot.Owner);
        slot.Original = original;
        return await RouteInput(slot, original, "propose", token, reader);
    }
    public Task<DesktopPluginFeatureReceiptV1> InspectFeatureInputAsync(DesktopHostedFeatureInputAction display,
        CancellationToken token = default) => OriginalInput(display, "inspect", token);
    public Task<DesktopPluginFeatureReceiptV1> CancelFeatureInputAsync(DesktopHostedFeatureInputAction display,
        CancellationToken token = default) => OriginalInput(display, "cancel", token);
    public Task<DesktopPluginFeatureReceiptV1> RetryFeatureInputAsync(DesktopHostedFeatureInputAction display,
        CancellationToken token = default) => OriginalInput(display, "propose", token);
    private Task<DesktopPluginFeatureReceiptV1> OriginalInput(DesktopHostedFeatureInputAction display, string operation, CancellationToken token)
    {
        dispatcher.VerifyAccess();
        if (display.SlotIdentity is not FeatureInputSlot slot || display.OriginalIdentity is not FeatureInputOriginal original)
            throw new ArgumentException("No original feature action is captured.");
        RequireInputSlot(slot);
        var binding = host.GetConversation().Binding;
        RequireInputBinding(binding);
        if (slot.RouteInFlight || original.InFlight || binding.SessionId != original.Proposal.ExpectedChat.ConversationId)
            throw new InvalidOperationException("Return to the original chat and wait for its current observation.");
        if (operation == "propose" && (!ReferenceEquals(slot.Original, original) || !original.RetryAllowed || original.HadUncertainty ||
            original.Draft.Binding != binding || InputCompatibility(slot) is not null))
            throw new InvalidOperationException("Only the same positively refused original can be explicitly retried.");
        return RouteInput(slot, original, operation, token, BeginInvocation(slot.Owner));
    }
    private async Task<DesktopPluginFeatureReceiptV1> RouteInput(FeatureInputSlot slot, FeatureInputOriginal original,
        string operation, CancellationToken token, IDisposable initialReader, JsonElement? savedEntry = null)
    {
        IDisposable? reader = initialReader;
        void ReleaseReader() => Interlocked.Exchange(ref reader, null)?.Dispose();
        var binding = host.GetConversation().Binding;
        slot.RouteInFlight = true;
        original.InFlight = true;
        DesktopHostedFeatureCapture? capture = null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, slot.Owner.Lifetime.Token);
        void Changed(object? sender, DesktopConversationChangedEventArgs args) { if (args.Conversation.Binding != binding) linked.Cancel(); }
        host.ConversationChanged += Changed;
        try
        {
            var origin = FeatureOrigin(slot.Owner, binding);
            JsonElement payload;
            if (operation == "propose")
            {
                origin = origin with { CommitmentIntentKey = original.Proposal.IntentKey,
                    CommitmentProposalSha256 = original.Proposal.ProposalSha256 };
                payload = PluginFeatureContractV1.Serialize(original.Proposal);
            }
            else payload = PluginFeatureContractV1.Serialize(new PluginFeatureIntentLookupV1(1,
                original.Proposal.IntentKey, original.Proposal.ProposalSha256, new(binding.Generation, binding.SessionId!)));
            capture = operation == "propose" && host.HasFeatureRecovery ? CaptureInput(slot, original, binding, savedEntry is not null, savedEntry) : null;
            var received = capture is not null
                ? await host.RouteCapturedFeatureAsync(capture, _ => ReleaseReader(), linked.Token)
                : await host.RouteFeatureAsync(origin, operation, payload, _ => ReleaseReader(), linked.Token);
            var receipt = PluginFeatureContractV1.ReadReceipt(PluginFeatureContractV1.Serialize(received));
            original.CaptureDisposition = null;
            if (receipt.IntentKey != original.Proposal.IntentKey || receipt.ProposalSha256 != original.Proposal.ProposalSha256 ||
                receipt.Admission is { } admission && (admission.ProviderRuntime != slot.Requirement.ProviderRuntime ||
                    admission.ProviderId != slot.Requirement.ProviderId || admission.Operation != slot.Requirement.Operation))
                throw new InvalidDataException("The feature observation differs from its original intent.");
            if (original.Receipt?.Admission is { } previous && receipt.Admission is { } next &&
                (previous with { EffectId = previous.EffectId ?? next.EffectId }) != next)
                throw new InvalidDataException("The original admitted feature identity changed.");
            if (Terminal(original) && receipt.OriginalOutcome is { } observed && observed != "unknown" &&
                observed != original.Receipt!.OriginalOutcome)
                throw new InvalidDataException("A later observation contradicts the known original outcome.");
            RequireInputBudget(ReferenceEquals(slot.Original, original) ? slot.Draft : null, original, receipt);
            // A later unavailable view or unresolved read cannot erase an already-known outcome.
            if (!Terminal(original) && (original.Receipt?.Admission is null || receipt.Admission is not null))
                original.Receipt = receipt;
            if (receipt.Status is "unknown" or "unconfirmed" or "not-observed" or "receipt-unavailable") original.HadUncertainty = true;
            original.RetryAllowed = operation == "propose" && receipt.Admission is null && !original.HadUncertainty &&
                receipt.Status is "busy" or "unadmitted" or "unsupported" or "unavailable";
            return NativeReceipt(original.Receipt ?? receipt);
        }
        catch (DesktopFeatureCaptureDeferredException deferred)
        {
            if (capture?.ProposeAttempted == true)
            {
                if (!Terminal(original)) original.HadUncertainty = true;
                original.RetryAllowed = false;
                throw new InvalidOperationException("The original action may have been submitted. Inspect it; do not resend automatically.", deferred);
            }
            original.CaptureDisposition = deferred.Disposition;
            original.RetryAllowed = false;
            // Previous uncertainty/known receipts remain untouched. Capture is not a new
            // SDK execution outcome, and editing Draft cannot replace this Original.
            throw;
        }
        catch (Exception error) when (capture is { ProposeAttempted: false } &&
            error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            original.CaptureDisposition = DesktopFeatureCaptureDisposition.Unknown;
            original.RetryAllowed = false;
            throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Unknown);
        }
        catch
        {
            if (!Terminal(original)) original.HadUncertainty = true;
            original.RetryAllowed = false;
            throw;
        }
        finally
        {
            host.ConversationChanged -= Changed;
            original.InFlight = false;
            slot.RouteInFlight = false;
            ReleaseReader();
            // Old data-only handles never overwrite or notify the newer retained Original.
            if (ReferenceEquals(slot.Original, original)) PublishInputChange(slot);
        }
    }
    private void PublishInputChange(FeatureInputSlot slot)
    {
        dispatcher.VerifyAccess();
        if (slot.Publishing || disposed || !loaded.TryGetValue(slot.Owner.Id, out var current) || !ReferenceEquals(current, slot.Owner)) return;
        slot.Publishing = true;
        try
        {
            using var callback = BeginInvocation(slot.Owner);
            slot.Owner.Host.PublishFeatureInputChanged(new(slot.Declaration.Descriptor.Slot, slot.Declaration.Descriptor.Id, slot.Revision));
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or IOException or UnauthorizedAccessException)
        { /* State remains retained; an unavailable presentation is not a new execution outcome. */ }
        finally { slot.Publishing = false; }
        RaiseChanged();
    }
}
