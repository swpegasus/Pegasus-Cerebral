using System.Text.Json;
using Cerebral.Contracts.Workflows;
using Cerebral.Conversation;

namespace Cerebral.Worker;

// Saved identity is shared by passive reads and idempotent replies. Execution policy is
// deliberately separate: a saved header or marker never grants a new operation.
internal static class NativeConversationEditionPolicy
{
    internal static bool IsNewEdition(string definitionId, string version) =>
        definitionId == ConversationWorkflowModule.DefinitionId &&
        version == ConversationAgentHarness.StructuredRejectionRepairVersion;

    internal static bool IsSupportedEdition(string definitionId, string version) =>
        definitionId == ConversationWorkflowModule.DefinitionId &&
        (version == ConversationWorkflowModule.DefinitionVersion || IsNewEdition(definitionId, version));

    // These exact Main editions retain Conversation's input and owner contracts.
    // Neither is admitted as a helper or typed child workflow.
    internal static bool IsSupportedMainEdition(string definitionId, string version) =>
        IsSupportedEdition(definitionId, version) ||
        (definitionId == ConversationWorkflowModule.DefinitionId &&
         version is ConversationAgentHarness.ContextContributionVersion or
             ConversationAgentHarness.ToolContextProjectionVersion);

    internal static bool IsSupportedSavedMain(WorkflowSubmission saved) =>
        ConversationRolePolicy.IsMain(saved) && IsSupportedMainEdition(saved.DefinitionId, saved.DefinitionVersion);

    internal static void RequireCompatibleOwnerTurn(SubmitWorkflowRequest input,
        WorkflowSubmission? firstOwner, ConversationSummary? nativeConversation)
    {
        if (input.DefinitionId != ConversationWorkflowModule.DefinitionId) return;
        var requestedNew = IsNewEdition(input.DefinitionId, input.DefinitionVersion);
        var originalNew = firstOwner is not null && IsNewEdition(firstOwner.DefinitionId, firstOwner.DefinitionVersion);
        if (!requestedNew && !originalNew) return;
        if (firstOwner is null)
        {
            if (nativeConversation is not null)
                throw new WorkflowConflictException("This native conversation has no unambiguous original owner edition. Start a fresh chat.");
            return;
        }
        if (!ConversationRolePolicy.IsMain(firstOwner) ||
            firstOwner.DefinitionId != input.DefinitionId || firstOwner.ConversationId != input.ConversationId ||
            firstOwner.ProfileId != input.ProfileId || nativeConversation is null ||
            nativeConversation.Id != input.ConversationId || nativeConversation.ProfileId != firstOwner.ProfileId ||
            nativeConversation.ProjectId != firstOwner.ProjectId || !requestedNew || !originalNew)
            throw new WorkflowConflictException("A native conversation cannot change its original owner edition. Start a fresh chat.");
    }

    internal static void RequireMarkerIfPresent(WorkflowRun saved)
    {
        if (!IsNewEdition(saved.Submission.DefinitionId, saved.Submission.DefinitionVersion)) return;
        if (saved.State.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The saved native policy state must be an object.");
        var matches = saved.State.EnumerateObject().Where(field =>
            field.Name.Equals("structuredRejectionRepair", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return; // A genuine accepted run may not have advanced yet.
        if (matches.Length != 1 || matches[0].Name != "structuredRejectionRepair")
            throw new InvalidDataException("The saved native policy marker is ambiguous.");
        var marker = matches[0].Value;
        RequireFields(marker, ["schemaVersion", "runId"]);
        if (marker.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number ||
            !marker.GetProperty("schemaVersion").TryGetInt32(out var schema) || schema != 1 ||
            marker.GetProperty("runId").ValueKind != JsonValueKind.String ||
            marker.GetProperty("runId").GetString() != saved.Id || saved.Submission.RequestId != saved.Id)
            throw new InvalidDataException("The saved native policy marker belongs to another run.");
    }

    internal static void RequireOwnerReplyPolicy(WorkflowRun saved)
    {
        if (!IsNewEdition(saved.Submission.DefinitionId, saved.Submission.DefinitionVersion)) return;
        RequireMarkerIfPresent(saved);
        if (!saved.State.TryGetProperty("structuredRejectionRepair", out _) ||
            !saved.State.TryGetProperty("taskBudget", out var budget))
            throw new UnauthorizedAccessException("The new Main reply requires its accepted policy and task budget.");
        RequireFields(budget, ["schemaVersion", "runId", "profileId", "profileRevision", "origin",
            "maxContextTokens", "maxResponseTokens", "currentContextTokens", "defaultContextTokens",
            "defaultResponseTokens", "contextSelectable", "responseSelectable", "allowSelection"]);
        var accepted = WorkerExecutionSnapshot.Read(saved.Submission.SettingsSnapshot).Profile;
        if (!IsSupportedSavedMain(saved.Submission) ||
            budget.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number ||
            !budget.GetProperty("schemaVersion").TryGetInt32(out var schema) || schema != 1 ||
            budget.GetProperty("runId").GetString() != saved.Id ||
            budget.GetProperty("profileId").GetString() != saved.Submission.ProfileId ||
            !budget.GetProperty("profileRevision").TryGetInt64(out var revision) || revision != accepted.Revision ||
            budget.GetProperty("origin").GetString() != "owner" || accepted.Id != saved.Submission.ProfileId ||
            accepted.TaskBudgetPolicy is not { SchemaVersion: 1 } ||
            budget.GetProperty("allowSelection").ValueKind != JsonValueKind.False)
            throw new UnauthorizedAccessException("The new Main reply task budget belongs to another accepted owner.");
    }

    private static void RequireFields(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("A saved native policy object is missing.");
        var names = value.EnumerateObject().Select(field => field.Name).ToArray();
        if (names.Length != expected.Length || names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            names.Except(expected, StringComparer.Ordinal).Any())
            throw new InvalidDataException("A saved native policy object has unexpected fields.");
    }
}
