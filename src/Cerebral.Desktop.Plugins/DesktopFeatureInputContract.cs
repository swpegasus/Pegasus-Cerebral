using System.Text.Json;

namespace Cerebral.Desktop.Plugins;

public static class DesktopFeatureInputContractV1
{
    public const string RequiredHostFacet = "plugin-feature-input-snapshots/1";
}

/// <summary>Declares a dynamic input slot. Read/Replace only stage data; the host owns
/// commitment. Requirement, descriptor, slot, label and kind are immutable at load.</summary>
public sealed record DesktopMountFeatureInputAction(DesktopMountDescriptor Descriptor, string Label,
    DesktopPluginFeatureRequirementV1 Requirement, string? ToolTip = null) : IDesktopMountContribution
{
    public DesktopMountKind Kind => DesktopMountKind.Action;
}

public sealed record DesktopFeatureInputUpdateV1(string Slot, string ActionId,
    DesktopConversationBinding Binding, long ExpectedRevision, string Summary, JsonElement Arguments);
public sealed record DesktopFeatureInputSnapshotV1(long Revision, DesktopConversationBinding Binding,
    string Summary, JsonElement Arguments);
/// <summary>An original immutable proposal and latest known receipt, never authority to replay.
/// Pending includes unresolved observation; it does not assert that a provider dispatched.</summary>
public sealed record DesktopFeatureOriginalV1(long InputRevision, DesktopPluginFeatureProposalV1 Proposal,
    DesktopPluginFeatureReceiptV1? Receipt, bool Pending);
public sealed record DesktopFeatureInputStateV1(string Slot, string ActionId, long Revision,
    DesktopFeatureInputSnapshotV1? Draft, DesktopFeatureOriginalV1? Original, bool CanCommitDraft, string? Reason);
public sealed class DesktopFeatureInputChangedEventArgs(string slot, string actionId, long revision) : EventArgs
{
    public string Slot { get; } = slot;
    public string ActionId { get; } = actionId;
    public long Revision { get; } = revision;
}

/// <summary>Actual-plugin-scoped DATA APIs, available only after declaration publication.
/// Revision is monotonic within this loaded instance, including across chat switches.
/// No method commits, approves, dispatches, clears an unknown original, or changes a static action.</summary>
public interface IDesktopFeatureInputHostV1
{
    DesktopFeatureInputStateV1 ReadFeatureInput(string slot, string actionId, DesktopConversationBinding binding);
    DesktopFeatureInputStateV1 ReplaceFeatureInput(DesktopFeatureInputUpdateV1 update);
    event EventHandler<DesktopFeatureInputChangedEventArgs>? FeatureInputChanged;
}
