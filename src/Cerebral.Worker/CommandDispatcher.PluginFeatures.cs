using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;

namespace Cerebral.Worker;

// Only the authenticated owner ingress calls this private interface. The generic command
// dispatcher cannot manufacture a plugin caller from profile/owner/approval JSON fields.
internal interface IWorkerPluginFeatureIngressDispatcher
{
    string? PluginFeatureInstallationId { get; }
    Task<PluginFeatureReceiptV1> ExecutePluginFeatureAsync(IWorkerPluginFeatureCaller caller,
        string action, JsonElement payload, CancellationToken token);
    Task<IReadOnlyList<LocalWorkerFeatureRequirementStatus>> InspectPluginFeatureRequirementsAsync(
        IReadOnlyList<PluginFeatureRequirementV1> requirements, CancellationToken token);
}

public sealed partial class CommandDispatcher : IWorkerPluginFeatureIngressDispatcher
{
    string? IWorkerPluginFeatureIngressDispatcher.PluginFeatureInstallationId =>
        store.Get<HostSettings>("settings", "host")?.InstallationId is { Length: > 0 } id ? id : null;

    Task<PluginFeatureReceiptV1> IWorkerPluginFeatureIngressDispatcher.ExecutePluginFeatureAsync(
        IWorkerPluginFeatureCaller caller, string action, JsonElement payload, CancellationToken token)
    {
        if (localRun?.SourceRecovery is { RuntimeAdmissionOpen: false })
            throw new NotSupportedException("Feature invocation is unavailable while source recovery holds admission.");
        var feature = workflows?.PluginFeatures ??
            throw new NotSupportedException("This Worker has no composed plugin feature host.");
        return action switch
        {
            "propose" => feature.ProposeAsync(caller, PluginFeatureContractV1.ReadProposal(payload), token),
            "inspect" => feature.InspectIntentAsync(caller, PluginFeatureContractV1.ReadIntentLookup(payload), token),
            "cancel" => feature.RequestCancellationAsync(caller, PluginFeatureContractV1.ReadIntentLookup(payload), token),
            _ => throw new ArgumentException("Unsupported feature invocation action.", nameof(action))
        };
    }

    Task<IReadOnlyList<LocalWorkerFeatureRequirementStatus>> IWorkerPluginFeatureIngressDispatcher.InspectPluginFeatureRequirementsAsync(
        IReadOnlyList<PluginFeatureRequirementV1> requirements, CancellationToken token)
    {
        if (localRun?.SourceRecovery is { RuntimeAdmissionOpen: false })
            throw new NotSupportedException("Feature requirements are unavailable during source recovery.");
        return (workflows?.PluginFeatures ??
            throw new NotSupportedException("This Worker has no composed plugin feature host."))
            .InspectRequirementsAsync(requirements, token);
    }
}
