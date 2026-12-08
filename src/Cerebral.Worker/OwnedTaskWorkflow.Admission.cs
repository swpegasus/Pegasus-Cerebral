using Cerebral.Core;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    // Only this owner service creates the friend-assembly admission object. A copied context
    // cannot substitute effects, lifecycle, lineage or the accepted execution ceiling.
    private sealed class DispatchAdmission(OwnedTaskWorkflow owner, WorkflowRun accepted,
        bool newAdmission, string tool, System.Text.Json.JsonElement payload,
        CaptureReconciliation? captureReconciliation = null, RetainedDispatch? retainedDispatch = null) : ICortexTaskWorkflowAdmission, ICortexTaskWorkflowDispatchObserver
    {
        private readonly bool mutating = CortexOperationPolicy.IsMutation(tool, payload);
        private readonly bool recoveryDecision = tool == "cortex_task" &&
            payload.TryGetProperty("action", out var action) && action.GetString() is "recover" or "reopen";
        private readonly string submissionHash = Hash(CerebralJson.Element(accepted.Submission));
        public void OnDispatch(ToolExecutionContext context) => owner.host.PluginFeatures.OnTaskProviderDispatch(context);
        public void Revalidate(ToolExecutionContext context)
        {
            var current = owner.host.Store.Get(accepted.Id);
            retainedDispatch?.Validate(owner, current, tool, payload);
            var reconcilesThisUnknown = captureReconciliation?.Validate(owner, current, tool, payload) == true;
            if (Hash(CerebralJson.Element(current.Submission)) != submissionHash ||
                current.Submission.ConversationId != context.SessionId ||
                current.Effect?.Id != context.EffectId ||
                mutating && !recoveryDecision &&
                    (current.CancelRequested || current.Effect?.State == WorkflowEffectState.Unknown && !reconcilesThisUnknown))
                throw new UnauthorizedAccessException("The exact owned task dispatch lifecycle changed.");
            var coordinator = owner.Coordinator(current.Id);
            if (coordinator.CancelRequested && mutating && !recoveryDecision)
                throw new UnauthorizedAccessException("The owning Coordinator was stopped.");
            var snapshot = WorkerExecutionSnapshot.Read(current.Submission.SettingsSnapshot);
            var settings = owner.configuration.Get();
            var scope = WorkflowReferenceRouting.EffectiveCortexScope(owner.state, owner.configuration,
                snapshot, current.Submission.ProjectId);
            if (snapshot.RoutingFingerprint != WorkerExecutionSnapshot.RoutingFingerprint(settings) ||
                scope is null || context.Cortex is null ||
                !WorkflowReferenceRouting.SameScope(scope with { KnowledgeWriteApproved = false }, context.Cortex) ||
                !payload.TryGetProperty("namespace", out var requestedNamespace) ||
                requestedNamespace.ValueKind != System.Text.Json.JsonValueKind.String ||
                (mutating ? scope.WriteNamespace != requestedNamespace.GetString() ||
                    !settings.CortexWriteNamespaces.Contains(requestedNamespace.GetString()!, StringComparer.Ordinal)
                    : !scope.ReadNamespaces.Contains(requestedNamespace.GetString()!, StringComparer.Ordinal) ||
                    !settings.CortexNamespaces.Contains(requestedNamespace.GetString()!, StringComparer.Ordinal)))
                throw new UnauthorizedAccessException("The actual project Cortex routing, consent or host namespace policy changed before dispatch.");
            var profile = newAdmission
                ? WorkerExecutionSnapshot.NewInstanceProfile(owner.state, snapshot, current.Submission.ProfileId)
                : WorkerExecutionSnapshot.EffectiveProfile(owner.state, snapshot, current.Submission.ProfileId);
            profile = owner.host.NarrowOwnedExecutionPolicy(current.Submission, profile, forNewInstance: newAdmission);
            var name = "mcp." + scope.ServerId + "." + tool;
            var descriptor = snapshot.Tools.SingleOrDefault(item => item.Name == name);
            if (descriptor is null || !WorkerExecutionSnapshot.AllowsTool(profile, name) ||
                !profile.Capabilities.Contains(descriptor.Capability, StringComparer.Ordinal) ||
                mutating && !profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal) ||
                ChatToolPermissions.AuthorityFingerprint(profile) != ChatToolPermissions.AuthorityFingerprint(context.Profile))
                throw new UnauthorizedAccessException("The actual inherited task workflow ceiling changed.");
        }
    }
}
