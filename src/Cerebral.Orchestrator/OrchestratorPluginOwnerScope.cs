using Cerebral.Client;
using Cerebral.Desktop.Plugins;
using Cerebral.Core;
using Cerebral.Contracts.Plugins;
using System.Text.Json;

namespace Cerebral.Orchestrator;

// A package generation retains the verified owner it was opened against, even across reconnects.
internal sealed record OrchestratorPluginOwnerState(CerebralClient? Client, string Identity, long Epoch, bool Online);

internal sealed class OrchestratorPluginOwnerScope(OrchestratorPluginOwnerState captured,
    Func<OrchestratorPluginOwnerState> current, CancellationToken lifetime)
{
    private int retired;
    internal long OwnerEpoch => captured.Epoch;

    internal Task<LocalWorkerFeatureReplyV1> CaptureFeature(LocalWorkerNativeFeatureOriginV1 origin,
        LocalWorkerFeatureCaptureRequestV1 payload, Func<bool> currentView, CancellationToken token) =>
        RecoveryData("capture", origin, LocalWorkerFeatureRecoveryProtocol.WriteCapture(payload), currentView, token);
    internal Task<LocalWorkerFeatureReplyV1> ListCapturedFeatures(LocalWorkerFeatureCaptureListRequestV1 payload,
        Func<bool> currentView, CancellationToken token) => RecoveryData("capture-list", null, LocalWorkerFeatureRecoveryProtocol.WriteList(payload), currentView, token);
    internal Task<LocalWorkerFeatureReplyV1> ReadCapturedFeature(LocalWorkerFeatureCaptureReadRequestV1 payload,
        Func<bool> currentView, CancellationToken token) => RecoveryData("capture-read", null, LocalWorkerFeatureRecoveryProtocol.WriteRead(payload), currentView, token);
    private async Task<LocalWorkerFeatureReplyV1> RecoveryData(string action, LocalWorkerNativeFeatureOriginV1? origin,
        JsonElement payload, Func<bool> currentView, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        linked.Token.ThrowIfCancellationRequested();
        if (!MatchesOwner() || !currentView() || !captured.Online || captured.Client is null || !captured.Client.IsLocalPipe)
            throw new InvalidOperationException("The current authenticated local owner is unavailable for recovery observation.");
        var request = new LocalWorkerFeatureRequestV1(action, captured.Epoch, origin, payload);
        var result = action switch
        {
            "capture" => await captured.Client.CaptureFeatureAsync(request, linked.Token),
            "capture-list" => await captured.Client.ListCapturedFeaturesAsync(request, linked.Token),
            "capture-read" => await captured.Client.ReadCapturedFeatureAsync(request, linked.Token),
            _ => throw new InvalidOperationException("Unsupported fixed recovery observation.")
        };
        if (!MatchesOwner() || !currentView()) throw new InvalidOperationException("The recovery observation belongs to its original owner and view.");
        return result;
    }
    internal async Task<LocalWorkerFeatureReplyV1> RecommitFeature(LocalWorkerNativeFeatureOriginV1 origin,
        LocalWorkerFeatureRecommitRequestV1 payload, Action<LocalWorkerFeatureDispatchAcknowledgment>? boundary,
        Func<bool> currentView, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        if (!MatchesOwner() || !currentView() || !captured.Online || captured.Client is null || !captured.Client.IsLocalPipe)
            throw new InvalidOperationException("The captured recovery owner changed before recommit.");
        var result = await captured.Client.RecommitFeatureAsync(new("recommit", captured.Epoch, origin, LocalWorkerFeatureRecoveryProtocol.WriteRecommit(payload)), ack =>
        {
            if (!MatchesOwner() || !currentView()) throw new InvalidOperationException("The recovery owner changed at actual transport admission.");
            boundary?.Invoke(ack);
        }, linked.Token);
        if (result.Receipt is { } receipt) PluginFeatureContractV1.Validate(receipt);
        if (!MatchesOwner() || !currentView())
        {
            if (result.Receipt?.OriginalOutcome is not null) return result;
            throw new LocalWorkerFeatureUncertainException(new InvalidOperationException("The original recovery response belongs to a changed owner."));
        }
        return result;
    }
    internal void Retire() => Interlocked.Exchange(ref retired, 1);

    // Diagnostics may observe a stale owner but must not retire it or refresh its views.
    internal bool ObserveMatchesOwner() => Volatile.Read(ref retired) == 0 && CapturedOwnerIsCurrent();

    private bool CapturedOwnerIsCurrent()
    {
        var now = current();
        return !lifetime.IsCancellationRequested && ReferenceEquals(captured.Client, now.Client) &&
            captured.Identity == now.Identity && captured.Epoch == now.Epoch && captured.Online == now.Online;
    }

    internal bool MatchesOwner()
    {
        if (Volatile.Read(ref retired) != 0) return false;
        if (!CapturedOwnerIsCurrent()) Retire();
        return Volatile.Read(ref retired) == 0;
    }

    internal async Task<DesktopServiceCommandResult> Dispatch(string operation, object arguments, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        linked.Token.ThrowIfCancellationRequested();
        if (!MatchesOwner())
            return new(false, default, "The Chat owner changed. Reopen this view before another operation.");
        if (!captured.Online || captured.Client is null)
            return new(false, default, "Connect before opening plugin settings.");

        // Never resolve the mutable window client here. Its transport retains its own owner guards.
        var result = await captured.Client.CommandAsync(operation, arguments, cancellationToken: linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        if (!MatchesOwner())
            throw new InvalidOperationException("The previous owner may have accepted this operation. Reopen to inspect its state; do not replay it on the new owner.");
        return new(result.Success, result.Data, result.Error);
    }
    internal async Task<IReadOnlyList<LocalWorkerFeatureRequirementStatus>> InspectFeatureRequirements(
        IReadOnlyList<PluginFeatureRequirementV1> requirements, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        if (!MatchesOwner() || captured.Client is null || !captured.Online || !captured.Client.IsLocalPipe)
            return requirements.Select(item => new LocalWorkerFeatureRequirementStatus(item.Key, false, "unsupported")).ToArray();
        var payload = JsonSerializer.SerializeToElement(PluginFeatureRequirementsPolicy.Freeze(requirements), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var reply = await captured.Client.PluginFeatureAsync(new("requirements", captured.Epoch, null, payload), cancellationToken: linked.Token);
        if (!MatchesOwner()) throw new InvalidOperationException("The feature observation owner changed.");
        return reply.Kind == "requirements" && reply.Requirements is { } values ? values :
            requirements.Select(item => new LocalWorkerFeatureRequirementStatus(item.Key, false, "unsupported")).ToArray();
    }
    internal async Task<PluginFeatureReceiptV1> DispatchFeature(LocalWorkerNativeFeatureOriginV1 origin, string action,
        JsonElement payload, Action<LocalWorkerFeatureDispatchAcknowledgment>? boundary, Func<bool> currentView, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        var intent = payload.GetProperty("intentKey").GetString()!;
        var digest = payload.GetProperty("proposalSha256").GetString()!;
        PluginFeatureReceiptV1 Refusal(string status, string code, string summary) => new(1, intent, digest, status, code, summary);
        if (!MatchesOwner() || !currentView())
            return Refusal("unadmitted", "owner-changed", "The captured owner or displayed chat changed. Inspect any original intent before continuing.");
        if (!captured.Online || captured.Client is null || !captured.Client.IsLocalPipe)
            return Refusal("unsupported", "local-owner-required", "This feature requires the captured local authenticated owner route.");
        try
        {
            var reply = await captured.Client.PluginFeatureAsync(new(action, captured.Epoch, origin, payload.Clone()), ack =>
            {
                if (!MatchesOwner() || !currentView()) throw new InvalidOperationException("The feature owner changed at transport admission.");
                boundary?.Invoke(ack);
            }, linked.Token);
            if (!MatchesOwner() || !currentView())
            {
                // Stale UI cannot authorize another operation, but it cannot erase a validated
                // original outcome either. The runtime separately guards late view application.
                if (reply.Kind is "result" or "stored" && reply.Receipt is { } original &&
                    (original.OriginalOutcome is not null || original.Status is "succeeded" or "failed" or "cancelled" or "unknown" or "rejected"))
                    return original;
                return Refusal("unconfirmed", "owner-changed", "The owner changed after submission. Inspect the same original intent; do not replay it.");
            }
            return reply.Kind is "result" or "stored" && reply.Receipt is { } receipt ? receipt :
                Refusal("unsupported", "feature-route-unavailable", "The captured local host does not expose this feature route.");
        }
        catch (LocalWorkerFeatureUncertainException)
        { return Refusal("unconfirmed", "original-intent-unconfirmed", "The response was lost or cancelled. Inspect the same original intent; do not replay or mint a new request."); }
    }
}
