namespace Cerebral.Contracts.Plugins;

/// <summary>Names for one immutable native service proposal. These predictable names are
/// correlation data; only the authorized durable intent index proves acceptance.</summary>
public static class PluginFeatureInitialOperationIdentity
{
    public static string MainRunId(PluginFeatureProposalV1 proposal) => Identity(proposal, "planning-main-");
    public static string CoordinateRequestId(PluginFeatureProposalV1 proposal) => Identity(proposal, "task-coordinate-");
    public static string ChildIntentKey(PluginFeatureProposalV1 proposal) => Identity(proposal, "task-child-");

    private static string Identity(PluginFeatureProposalV1 proposal, string prefix)
    {
        PluginFeatureContractV1.Validate(proposal);
        if (proposal.Requirement.ProviderRuntime != "service")
            throw new ArgumentException("An initial service identity requires the original service proposal.");
        return prefix + proposal.ProposalSha256;
    }
}
