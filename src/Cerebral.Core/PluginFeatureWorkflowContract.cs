using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Core;

/// <summary>A service workflow proposes a feature through the host's registered command
/// preparation path. A consumer declares this facet together with the existing feature
/// invocation facet; neither declaration grants a provider, profile, or execution authority.</summary>
public static class PluginFeatureWorkflowV1
{
    public const string PreparationKind = "cerebral.plugin-feature";
    public const int PreparationVersion = 1;
    public const string RequiredHostFacet = "plugin-feature-workflow/1";

    public static PrepareWorkflowCommand Request(PluginFeatureProposalV1 proposal)
    {
        PluginFeatureContractV1.Validate(proposal);
        return new(PreparationKind, PreparationVersion, PluginFeatureContractV1.Serialize(proposal));
    }
}

/// <summary>Optional service definition contract. The host supplies a receipt projected only
/// from the matching saved original effect and feature schema; an uncertain effect never resumes.</summary>
public interface IPluginFeatureWorkflowDefinitionV1 : IWorkflowDefinition
{
    WorkflowStep AdvanceFeatureResult(WorkflowRun originalSnapshot, PluginFeatureReceiptV1 originalReceipt);
}
