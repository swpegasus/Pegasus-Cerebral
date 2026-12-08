using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;

namespace Cerebral.Desktop.Plugins;

/// <summary>A host implementation capture, not a standalone SDK capability or reflection sandbox.
/// The receiving Main must check ownership against its actual Runtime before using it.</summary>
public sealed class DesktopHostedFeatureCapture
{
    internal DesktopHostedFeatureCapture(DesktopPluginRuntime runtime, object owner, object declaration,
        object original, DesktopConversationBinding binding, LocalWorkerNativeFeatureOriginV1 origin,
        PluginFeatureProposalV1 proposal, LocalWorkerFeatureDeclarationV1 display, Action requireCurrent,
        bool recommit = false, JsonElement? savedEntry = null)
    {
        Runtime = runtime; Owner = owner; DeclarationIdentity = declaration; Original = original;
        Binding = binding; Origin = origin; Declaration = display; RequireActualCurrent = requireCurrent;
        canonical = PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal));
        IsRecommit = recommit; SavedEntry = savedEntry?.Clone();
    }
    private readonly byte[] canonical;
    private int attempted;
    internal DesktopPluginRuntime Runtime { get; }
    internal object Owner { get; }
    internal object DeclarationIdentity { get; }
    internal object Original { get; }
    internal Action RequireActualCurrent { get; }
    public DesktopConversationBinding Binding { get; }
    public LocalWorkerNativeFeatureOriginV1 Origin { get; }
    public LocalWorkerFeatureDeclarationV1 Declaration { get; }
    public bool IsRecommit { get; }
    public JsonElement? SavedEntry { get; }
    public bool ProposeAttempted => Volatile.Read(ref attempted) != 0;
    public byte[] GetCanonicalProposalBytes() => (byte[])canonical.Clone();
    public PluginFeatureProposalV1 Proposal
    {
        get { using var document = JsonDocument.Parse(canonical); return PluginFeatureContractV1.ReadProposal(document.RootElement); }
    }
    public void RequireCurrent() => Runtime.RequireFeatureCaptureOwnership(this);
    // Observation only: this marks the point after which a transport failure must remain uncertain.
    public void MarkProposeAttempted() { RequireCurrent(); Interlocked.Exchange(ref attempted, 1); }
}

public enum DesktopFeatureCaptureDisposition { Busy, Unavailable, Unknown, Capacity, Incompatible, Held }

/// <summary>Capture DATA stopped before execution. This is deliberately not an SDK receipt.</summary>
public sealed class DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition disposition) : InvalidOperationException(MessageFor(disposition))
{
    public DesktopFeatureCaptureDisposition Disposition { get; } = disposition;
    internal static string MessageFor(DesktopFeatureCaptureDisposition value) => value switch
    {
        DesktopFeatureCaptureDisposition.Capacity => "Recovery capture is full. The original and editable draft are retained; inspect recovery before another commit.",
        DesktopFeatureCaptureDisposition.Busy => "Capture eligibility is busy. Inspect this same original action before an explicit retry.",
        DesktopFeatureCaptureDisposition.Unavailable => "The original is retained, but its current consumer or provider is unavailable. Inspect recovery.",
        DesktopFeatureCaptureDisposition.Incompatible => "The current declaration does not match this saved action. Inspect the original; its inputs were not replaced.",
        DesktopFeatureCaptureDisposition.Unknown => "Capture or eligibility is unconfirmed. Inspect this same original; do not resend it automatically.",
        _ => "This original action is held. Inspect recovery before an explicit same-original commit."
    };
}

public sealed partial class DesktopPluginRuntime
{
    private sealed class StaticFeatureOriginal(PluginFeatureProposalV1 proposal)
    {
        internal readonly PluginFeatureProposalV1 Proposal = proposal;
        internal PluginFeatureReceiptV1? Receipt;
        internal DesktopFeatureCaptureDisposition? Disposition;
    }
    private static bool StaticTerminal(StaticFeatureOriginal? original) => original?.Receipt is { Admission: not null } receipt &&
        receipt.OriginalOutcome is "succeeded" or "failed" or "cancelled" or "rejected-before-dispatch";

    private static PluginFeatureReceiptV1 RetainStaticReceipt(StaticFeatureOriginal original, PluginFeatureReceiptV1 received)
    {
        var receipt = PluginFeatureContractV1.ReadReceipt(PluginFeatureContractV1.Serialize(received));
        var requirement = original.Proposal.Requirement;
        if (receipt.IntentKey != original.Proposal.IntentKey || receipt.ProposalSha256 != original.Proposal.ProposalSha256 ||
            receipt.Admission is { } admission && (admission.ProviderRuntime != requirement.ProviderRuntime ||
                admission.ProviderId != requirement.ProviderId || admission.Operation != requirement.Operation))
            throw new InvalidDataException("The static feature observation differs from its original intent.");
        if (original.Receipt?.Admission is { } previous && receipt.Admission is { } next &&
            (previous with { EffectId = previous.EffectId ?? next.EffectId }) != next)
            throw new InvalidDataException("The original admitted static feature identity changed.");
        if (StaticTerminal(original) && receipt.OriginalOutcome is { } observed && observed != "unknown" &&
            observed != original.Receipt!.OriginalOutcome)
            throw new InvalidDataException("A later static observation contradicts the known original outcome.");
        if (StaticTerminal(original))
        {
            // A known outcome may gain its actual typed result, but never lose it to a
            // control/unavailable observation or silently change already-usable data.
            if (receipt.Admission is not null && receipt.OriginalOutcome == original.Receipt!.OriginalOutcome)
            {
                if (original.Receipt.Output is { } priorOutput && receipt.Output is { } nextOutput &&
                    !JsonElement.DeepEquals(PluginFeatureContractV1.Serialize(priorOutput), PluginFeatureContractV1.Serialize(nextOutput)))
                    throw new InvalidDataException("A later static observation contradicts the original typed result.");
                if (original.Receipt.Output is null || receipt.Output is not null) original.Receipt = receipt;
            }
        }
        // Unknown may resolve; an unavailable read cannot erase an admitted identity.
        else if (original.Receipt?.Admission is null || receipt.Admission is not null)
            original.Receipt = receipt;
        return original.Receipt ?? receipt;
    }

    public void RequireFeatureCaptureOwnership(DesktopHostedFeatureCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture); dispatcher.VerifyAccess();
        if (!ReferenceEquals(capture.Runtime, this) || disposed || capture.Owner is not LoadedPlugin owner ||
            !loaded.TryGetValue(owner.Id, out var current) || !ReferenceEquals(current, owner) || owner.Lifetime.IsCancellationRequested)
            throw new InvalidOperationException("The actual feature capture Runtime or loaded instance changed.");
        capture.RequireActualCurrent();
    }

    private static string DeclarationComponent(string domain, JsonElement value)
    {
        var bytes = PluginFeatureContractV1.CanonicalBytes(value);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(domain)); hash.AppendData(bytes);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    private static string SemanticDeclaration(LoadedPlugin owner, DesktopMountDescriptor descriptor,
        string inputKind, PluginFeatureRequirementV1 requirement, string? staticIntent, JsonElement? staticArguments)
    {
        // Components keep an otherwise-valid maximum proposal below the SDK's independent
        // canonical byte/node ceilings. Selector order/case is exactly the frozen declaration.
        var requirementSha256 = DeclarationComponent("pegasus.cerebral.desktop-feature.requirement/1\n", PluginFeatureContractV1.Serialize(requirement));
        var argumentsSha256 = staticArguments is { } arguments
            ? DeclarationComponent("pegasus.cerebral.desktop-feature.static-arguments/1\n", arguments) : null;
        return DeclarationComponent("pegasus.cerebral.desktop-feature.semantic-declaration/1\n", PluginFeatureContractV1.Serialize(new
        {
            schemaVersion = 1, consumerId = owner.Id,
            descriptor = new { contractVersion = descriptor.ContractVersion, slot = descriptor.Slot, actionId = descriptor.Id,
                mountKind = "action", applicability = new { surfaces = (int)descriptor.Applicability.Surfaces,
                    messageRoles = descriptor.Applicability.MessageRoles.ToArray(), textEntryIds = descriptor.Applicability.TextEntryIds.ToArray() },
                replaces = descriptor.Replaces },
            inputKind, requirementSha256,
            staticTemplate = staticIntent is null ? null : new { intentKey = staticIntent, argumentsSha256 }
        }));
    }
    private DesktopHostedFeatureCapture CaptureStatic(FeatureActionTemplate template, DesktopHostedFeatureAction action,
        PluginFeatureProposalV1 proposal, bool recommit = false, JsonElement? savedEntry = null)
    {
        var descriptor = template.Action.Descriptor;
        void Current()
        {
            RequireInputBinding(action.Binding);
            if (!ActiveMounts.Any(mount => ReferenceEquals(mount.Value, template)))
                throw new InvalidOperationException("The captured static declaration is no longer published.");
            if (action.RecoveryOriginal is { } retained && !ReferenceEquals(template.Original, retained))
                throw new InvalidOperationException("The retained static original changed.");
        }
        Current();
        return new(this, template.Owner, template, action, action.Binding, FeatureOrigin(template.Owner, action.Binding), proposal,
            new("static", descriptor.Slot, descriptor.Id, null, action.Label, action.Summary, 1,
                SemanticDeclaration(template.Owner, descriptor, "static", template.Requirement, template.Action.IntentKey, template.Arguments)),
            Current, recommit, savedEntry);
    }
    private DesktopHostedFeatureCapture CaptureInput(FeatureInputSlot slot, FeatureInputOriginal original,
        DesktopConversationBinding currentBinding, bool recommit = false, JsonElement? savedEntry = null)
    {
        void Current()
        {
            RequireInputBinding(currentBinding); RequireInputSlot(slot);
            if (!ReferenceEquals(slot.Original, original)) throw new InvalidOperationException("The retained original input changed.");
        }
        Current(); var descriptor = slot.Declaration.Descriptor;
        return new(this, slot.Owner, slot, original, currentBinding, FeatureOrigin(slot.Owner, currentBinding), original.Proposal,
            new("snapshot", descriptor.Slot, descriptor.Id, original.Draft.Revision, slot.Declaration.Label, original.Draft.Summary, 1,
                SemanticDeclaration(slot.Owner, descriptor, "snapshot", slot.Requirement, null, null)), Current, recommit, savedEntry);
    }

    public bool CanRecommitRecoveredFeature(string consumerId, PluginFeatureProposalV1 proposal,
        LocalWorkerFeatureDeclarationV1 declaration, DesktopConversationBinding binding, out string reason,
        LocalWorkerFeatureOriginalProvenanceV1? originalProvenance = null)
    {
        dispatcher.VerifyAccess();
        reason = "The matching current consumer declaration is unavailable. Inspect the saved original.";
        if (disposed || !host.HasFeatureRecovery || declaration.SemanticDeclarationVersion != 1 || binding.SessionId != proposal.ExpectedChat.ConversationId ||
            !loaded.TryGetValue(consumerId, out var owner)) return false;
        if (proposal.ExpectedChat.Generation != binding.Generation && proposal.Requirement.ProviderRuntime != "service")
        { reason = "This saved task action is inspect-only across view generations in this host version."; return false; }
        if (proposal.Requirement.ProviderRuntime == "host" && originalProvenance is { } original &&
            (original.Version != owner.Version || original.Generation != owner.ObservationGeneration || original.Fingerprint != owner.FeatureFingerprint))
        { reason = "This saved task action is inspect-only after a consumer reload in this host version."; return false; }
        using var reader = BeginInvocation(owner);
        if (declaration.InputKind == "snapshot")
        {
            var slot = ActiveMounts.Select(mount => mount.Value).OfType<FeatureInputSlot>().SingleOrDefault(item =>
                ReferenceEquals(item.Owner, owner) && item.Declaration.Descriptor.Slot == declaration.Slot && item.Declaration.Descriptor.Id == declaration.ActionId);
            if (slot is null || declaration.InputRevision is not > 0 || SemanticDeclaration(owner, slot.Declaration.Descriptor,
                "snapshot", slot.Requirement, null, null) != declaration.SemanticDeclarationSha256) return false;
            if (slot.RouteInFlight || slot.Original is { } pendingInput && !Terminal(pendingInput) &&
                (pendingInput.Proposal.IntentKey != proposal.IntentKey || pendingInput.Proposal.ProposalSha256 != proposal.ProposalSha256))
            { reason = "A different original on this same action is unresolved. Inspect it before replacing this action."; return false; }
        }
        else if (declaration.InputKind == "static")
        {
            var template = ActiveMounts.Select(mount => mount.Value).OfType<FeatureActionTemplate>().SingleOrDefault(item =>
                ReferenceEquals(item.Owner, owner) && item.Action.Descriptor.Slot == declaration.Slot && item.Action.Descriptor.Id == declaration.ActionId);
            if (template is null || template.Action.IntentKey != proposal.IntentKey ||
                !JsonElement.DeepEquals(PluginFeatureContractV1.Serialize(template.Requirement), PluginFeatureContractV1.Serialize(proposal.Requirement)) ||
                !PluginFeatureContractV1.CanonicalBytes(template.Arguments).SequenceEqual(PluginFeatureContractV1.CanonicalBytes(proposal.Arguments)) ||
                SemanticDeclaration(owner, template.Action.Descriptor, "static", template.Requirement, template.Action.IntentKey, template.Arguments) != declaration.SemanticDeclarationSha256) return false;
            if (template.Original is { } pending && !StaticTerminal(pending) &&
                (pending.Proposal.IntentKey != proposal.IntentKey || pending.Proposal.ProposalSha256 != proposal.ProposalSha256))
            { reason = "A different original on this same static action is unresolved. Inspect it before replacing this action."; return false; }
        }
        else return false;
        reason = "Review this exact saved action, then explicitly recommit it with the current owner selection.";
        return true; // DATA availability only; the gesture path rechecks every condition.
    }

    /// <summary>Fresh host gesture resolves an actual current declaration. Saved data alone cannot mint this capture.</summary>
    public async Task<DesktopPluginFeatureReceiptV1> RecommitRecoveredFeatureAsync(string consumerId,
        PluginFeatureProposalV1 proposal, LocalWorkerFeatureDeclarationV1 savedDeclaration, JsonElement savedEntry,
        DesktopConversationBinding currentBinding, CancellationToken token = default)
    {
        dispatcher.VerifyAccess(); RequireInputBinding(currentBinding); PluginFeatureContractV1.Validate(proposal);
        var retainedEntry = savedEntry.Deserialize<LocalWorkerFeatureCaptureReadResultV1>(CerebralJson.Options)
            ?? throw new InvalidDataException("The exact saved recovery entry is unavailable.");
        LocalWorkerFeatureRecoveryProtocol.Validate(retainedEntry);
        if (!CanRecommitRecoveredFeature(consumerId, proposal, savedDeclaration, currentBinding, out _, retainedEntry.Entry.OriginalProvenance))
            throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Incompatible);
        if (proposal.ExpectedChat.ConversationId != currentBinding.SessionId || savedDeclaration.SemanticDeclarationVersion != 1 ||
            !loaded.TryGetValue(consumerId, out var owner))
            throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Unavailable);
        if (proposal.ExpectedChat.Generation != currentBinding.Generation && proposal.Requirement.ProviderRuntime != "service")
            throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Incompatible);
        if (savedDeclaration.InputKind == "snapshot")
        {
            var slot = InputSlot(owner, savedDeclaration.Slot, savedDeclaration.ActionId);
            var semantic = SemanticDeclaration(owner, slot.Declaration.Descriptor, "snapshot", slot.Requirement, null, null);
            if (semantic != savedDeclaration.SemanticDeclarationSha256 || !JsonElement.DeepEquals(
                PluginFeatureContractV1.Serialize(slot.Requirement), PluginFeatureContractV1.Serialize(proposal.Requirement)))
                throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Incompatible);
            if (slot.RouteInFlight || slot.Original is { } other && !Terminal(other) &&
                (other.Proposal.IntentKey != proposal.IntentKey || other.Proposal.ProposalSha256 != proposal.ProposalSha256))
                throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Held);
            var original = slot.Original is { } existing && existing.Proposal.IntentKey == proposal.IntentKey && existing.Proposal.ProposalSha256 == proposal.ProposalSha256
                ? existing : new FeatureInputOriginal(new(savedDeclaration.InputRevision!.Value,
                    new(proposal.ExpectedChat.Generation, proposal.ExpectedChat.ConversationId), savedDeclaration.Summary, proposal.IntentKey, proposal.Arguments.Clone()), proposal);
            RequireInputBudget(slot.Draft, original); var inputReader = BeginInvocation(owner); slot.Original = original;
            return await RouteInput(slot, original, "propose", token, inputReader, savedEntry);
        }
        var template = ActiveMounts.Select(mount => mount.Value).OfType<FeatureActionTemplate>().SingleOrDefault(item =>
            ReferenceEquals(item.Owner, owner) && item.Action.Descriptor.Slot == savedDeclaration.Slot && item.Action.Descriptor.Id == savedDeclaration.ActionId);
        if (template is null || savedDeclaration.InputKind != "static" || template.Action.IntentKey != proposal.IntentKey ||
            !JsonElement.DeepEquals(PluginFeatureContractV1.Serialize(template.Requirement), PluginFeatureContractV1.Serialize(proposal.Requirement)) ||
            !PluginFeatureContractV1.CanonicalBytes(template.Arguments).SequenceEqual(PluginFeatureContractV1.CanonicalBytes(proposal.Arguments)) ||
            SemanticDeclaration(owner, template.Action.Descriptor, "static", template.Requirement, template.Action.IntentKey, template.Arguments) != savedDeclaration.SemanticDeclarationSha256)
            throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Incompatible);
        IDisposable? reader = BeginInvocation(owner);
        void ReleaseReader() => Interlocked.Exchange(ref reader, null)?.Dispose();
        DesktopHostedFeatureCapture? capture = null;
        StaticFeatureOriginal? retainedStatic = null;
        try
        {
            if (template.Original is { } pending && !StaticTerminal(pending) &&
                (pending.Proposal.IntentKey != proposal.IntentKey || pending.Proposal.ProposalSha256 != proposal.ProposalSha256))
                throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Held);
            retainedStatic = template.Original is { } same && same.Proposal.IntentKey == proposal.IntentKey && same.Proposal.ProposalSha256 == proposal.ProposalSha256
                ? same : new StaticFeatureOriginal(proposal);
            template.Original = retainedStatic;
            var display = new DesktopHostedFeatureAction(template, owner.Id, savedDeclaration.ActionId, savedDeclaration.Label,
                savedDeclaration.Summary, currentBinding, proposal, null) { Committed = 1, RecoveryOriginal = retainedStatic };
            capture = CaptureStatic(template, display, proposal, true, savedEntry);
            var result = await host.RouteCapturedFeatureAsync(capture, _ => ReleaseReader(), token);
            retainedStatic.Disposition = null;
            return NativeReceipt(RetainStaticReceipt(retainedStatic, result));
        }
        catch (DesktopFeatureCaptureDeferredException deferred)
        {
            if (capture?.ProposeAttempted == true) throw new InvalidOperationException("The original may have been submitted. Inspect it before another action.", deferred);
            if (retainedStatic is not null) retainedStatic.Disposition = deferred.Disposition; throw;
        }
        catch (Exception error) when (capture?.ProposeAttempted != true && error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            if (retainedStatic is not null) retainedStatic.Disposition = DesktopFeatureCaptureDisposition.Unknown;
            throw new DesktopFeatureCaptureDeferredException(DesktopFeatureCaptureDisposition.Unknown);
        }
        finally { ReleaseReader(); }
    }
}
