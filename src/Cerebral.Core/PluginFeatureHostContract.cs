using System.Text.Json;
using Cerebral.Contracts.Plugins;

namespace Cerebral.Core;

/// <summary>
/// Optional future service host facet. A proposal requests reviewed admission, not automatic
/// owner consent or dispatch. The host supplies actual callback origin and scope; declarations,
/// expected chat and hashes confer no authority. Calls outside an admitted callback refuse.
/// Waiting-only foundation does not imply Running/reentrant/fresh-planning-context support.
/// </summary>
public interface IServicePluginFeatureHostV1
{
    Task<PluginFeatureReceiptV1> ProposeAsync(PluginFeatureProposalV1 proposal,
        CancellationToken cancellationToken = default);
    /// <summary>Reads the original intent under current caller/data scope without provider I/O.
    /// Original backend IDs may be unknown; not-observed is never proof of no dispatch.</summary>
    Task<PluginFeatureReceiptV1> InspectIntentAsync(PluginFeatureIntentLookupV1 lookup,
        CancellationToken cancellationToken = default);
    /// <summary>Invocation-scoped request only; not proof of stopping, rollback or cleanup.
    /// Does not cancel the parent run or its children. Never auto-replay after a lost reply.</summary>
    Task<PluginFeatureReceiptV1> RequestCancellationAsync(PluginFeatureIntentLookupV1 lookup,
        CancellationToken cancellationToken = default);
}

/// <summary>Passive mapping to an existing registered executor, not a peer object or handler.
/// Package range and exact operation/schema compatibility remain independent of permissions.</summary>
public sealed record PluginFeatureDeclarationV1(PluginFeatureOperationV1 Operation,
    string TargetKind, string TargetId, int TargetVersion)
{
    public PluginFeatureDeclarationV1 Freeze()
    {
        PluginFeatureContractV1.Validate(Operation);
        if (TargetKind is not ("tool" or "workflow-command") || TargetVersion is < 1 or > 65535 ||
            TargetKind == "tool" && TargetVersion != 1 || string.IsNullOrEmpty(TargetId) ||
            TargetId.Length > 256 || TargetId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ':' or '/')))
            throw new InvalidDataException("Invalid registered feature mapping.");
        return this;
    }
}
public interface IServicePluginFeatureModuleV1
{
    IReadOnlyList<PluginFeatureDeclarationV1> Features { get; }
}

/// <summary>Optional tool metadata. Input schema remains the original ToolDescriptor.InputSchema.
/// A host must freeze and verify both schema digests against the real admitted descriptor.</summary>
public sealed record PluginFeatureToolMetadataV1(PluginFeatureOperationV1 Operation, JsonElement OutputSchema)
{
    public PluginFeatureToolMetadataV1 Freeze(JsonElement actualInputSchema)
    {
        PluginFeatureContractV1.Validate(Operation);
        if (PluginFeatureContractV1.ComputeSchemaSha256(actualInputSchema) != Operation.InputSchemaSha256 ||
            PluginFeatureContractV1.ComputeSchemaSha256(OutputSchema) != Operation.OutputSchemaSha256)
            throw new InvalidDataException("Feature schema identities do not match the tool descriptor.");
        return this with { OutputSchema = OutputSchema.Clone() };
    }
}
