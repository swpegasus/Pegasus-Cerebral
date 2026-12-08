using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

/// <summary>Owner configuration selects a helper's feature workflow; model assignments never carry grants or schemas.</summary>
internal sealed record CoordinationWorkflowBinding(string DefinitionId, string DefinitionVersion, JsonElement Input)
{
    internal const string SettingsKey = "cerebral.coordination";

    internal static CoordinationWorkflowBinding Read(AgentProfile profile, string? parentProjectId)
    {
        if (!profile.PluginSettings.TryGetValue(SettingsKey, out var value))
            return new(ConversationWorkflowModule.DefinitionId, ConversationWorkflowModule.DefinitionVersion,
                parentProjectId is null ? WorkflowContract.EmptyObject :
                    CerebralJson.Element(new { projectId = parentProjectId }));

        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > 8192)
            throw new ArgumentException("Helper workflow binding must be an object of at most 8 KiB.");
        var members = value.EnumerateObject().Select(property => property.Name).ToArray();
        string[] expected = ["schemaVersion", "definitionId", "definitionVersion", "input"];
        if (members.Length != expected.Length || members.Distinct(StringComparer.Ordinal).Count() != members.Length ||
            members.Except(expected, StringComparer.Ordinal).Any() ||
            !value.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var version) || version != 1 ||
            !value.TryGetProperty("definitionId", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 and <= 256 } definitionId || definitionId.Contains('\0') ||
            !value.TryGetProperty("definitionVersion", out var revision) || revision.ValueKind != JsonValueKind.String ||
            revision.GetString() is not { Length: > 0 and <= 64 } definitionVersion || definitionVersion.Contains('\0') ||
            !value.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Helper workflow binding requires schemaVersion 1, exact definitionId/definitionVersion and object input.");

        var binding = new CoordinationWorkflowBinding(definitionId, definitionVersion, input.Clone());
        ValidateProject(binding, parentProjectId);
        // Conversation's feature context needs the same project as the host-owned lineage.
        // Other feature schemas receive only their configured input, never a synthetic projectId.
        if (definitionId == ConversationWorkflowModule.DefinitionId && parentProjectId is not null &&
            (!input.TryGetProperty("projectId", out var project) || project.ValueKind == JsonValueKind.Null))
        {
            var scoped = input.EnumerateObject().ToDictionary(property => property.Name,
                property => (object)property.Value.Clone(), StringComparer.Ordinal);
            scoped["projectId"] = parentProjectId;
            binding = binding with { Input = CerebralJson.Element(scoped) };
        }
        return binding;
    }

    internal static CoordinationWorkflowBinding Read(AgentProfile profile, string? parentProjectId,
        WorkflowSubmission acceptedCoordinator)
    {
        var binding = Read(profile, parentProjectId);
        // The caller proves actual saved ownership; explicit owner configuration always wins.
        return !profile.PluginSettings.ContainsKey(SettingsKey) &&
            ConversationRolePolicy.IsCoordinator(acceptedCoordinator) &&
            NativeConversationEditionPolicy.IsNewEdition(acceptedCoordinator.DefinitionId, acceptedCoordinator.DefinitionVersion)
                ? binding with { DefinitionVersion = acceptedCoordinator.DefinitionVersion } : binding;
    }

    // A helper's working directory is execution context, not a path grant. Inherit only
    // the accepted built-in Conversation input; feature workflow JSON has other semantics.
    internal CoordinationWorkflowBinding InheritConversationWorkingDirectory(WorkflowSubmission parent)
    {
        if (!NativeConversationEditionPolicy.IsSupportedEdition(DefinitionId, DefinitionVersion) ||
            !NativeConversationEditionPolicy.IsSupportedEdition(parent.DefinitionId, parent.DefinitionVersion) ||
            Input.TryGetProperty("workingDirectory", out _))
            return this;

        var directory = ConversationRootPolicy.ReadDirectory(parent.Input);
        if (directory is null) return this;
        var scoped = Input.EnumerateObject().ToDictionary(property => property.Name,
            property => (object)property.Value.Clone(), StringComparer.Ordinal);
        scoped["workingDirectory"] = CerebralJson.Element(directory);
        return this with { Input = CerebralJson.Element(scoped) };
    }

    internal static string? CollaborationDirectory(WorkflowSubmission source, string? targetProjectId,
        WorkflowSubmission? target)
    {
        // Only an actual owner Main can pass its generic-context directory to a Coordinator;
        // helper edition admission remains under the narrower existing predicate.
        if (!(ConversationRolePolicy.IsMain(source)
                ? NativeConversationEditionPolicy.IsSupportedMainEdition(source.DefinitionId, source.DefinitionVersion)
                : NativeConversationEditionPolicy.IsSupportedEdition(source.DefinitionId, source.DefinitionVersion)))
            return null;
        var directory = ConversationRootPolicy.ReadDirectory(source.Input);
        if (directory is null) return null;
        if (source.ProjectId != targetProjectId)
            throw new UnauthorizedAccessException("A Main working directory cannot cross a collaboration project boundary.");
        if (target is not null)
        {
            var targetDirectory = ConversationRootPolicy.ReadDirectory(target.Input);
            if (targetDirectory is null || !string.Equals(directory, targetDirectory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new WorkflowConflictException("The target has a different or explicitly unbound working directory. Resolve its binding before delegation.");
        }
        return directory;
    }

    internal static void ValidateProject(CoordinationWorkflowBinding binding, string? parentProjectId)
    {
        if (binding.DefinitionId != ConversationWorkflowModule.DefinitionId ||
            !binding.Input.TryGetProperty("projectId", out var project) || project.ValueKind == JsonValueKind.Null)
            return;
        if (project.ValueKind != JsonValueKind.String || project.GetString() != parentProjectId)
            throw new UnauthorizedAccessException("A helper workflow cannot substitute the parent project scope.");
    }
}


// Communication is never ownership. Only this host creates these bindings for fresh contexts.
// Active admission is bounded separately from settled, paged history. Saved conversations and owner links are retained.
internal sealed record OwnedConversationContext(string MainConversationId, string ContextId,
    string ConversationId, string ProfileId, string? ProjectId, string DefinitionId,
    string DefinitionVersion, string Role, string DisplayName)
{
    // Retained contexts predate the explicit lifetime and remain persistent.
    public string Lifetime { get; init; } = "persistent";
    public bool Retired { get; init; }
    public string? PendingAdmissionRunId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DirectoryMetadata { get; init; }
}
internal sealed record MainContextSet(string MainConversationId, string ProfileId, string? ProjectId,
    long Revision, bool AdmissionClosed, IReadOnlyList<OwnedConversationContext> Members)
{
    public long RetiredPages { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Cerebral.Contracts.Collaboration.AgentDirectoryPublicationReceipt>? DirectoryPublications { get; init; }
}

internal sealed partial class MainContextBindings(StateStore store)
{
    private const string Roots = "coordination-contexts", Owners = "coordination-owner";
    private const int RootRecordBytes = 4 * 1024 * 1024;
    private const int OwnerRecordBytes = 16 * 1024;
    private const int SettingsRecordBytes = 4 * 1024 * 1024;
    private const long SelectedOwnerBudget = 64L * 1024 * 1024;

    private void PutOwnership(OwnedConversationContext owner, MainContextSet root)
    {
        var ownerWrite = store.PrepareBoundedRecord(Owners, owner.ConversationId, owner, OwnerRecordBytes);
        var rootWrite = store.PrepareBoundedRecord(Roots, root.MainConversationId, root, RootRecordBytes);
        // Both prepared afterimages and the complete selected owner budget are checked
        // before the first DML in this already-held StateStore transaction.
        long selectedBytes = 0;
        foreach (var member in root.Members)
        {
            var remaining = SelectedOwnerBudget - selectedBytes;
            if (remaining <= 0)
                throw new InvalidDataException("Selected owner records exceed their aggregate read budget.");
            var size = member.ConversationId == owner.ConversationId
                ? ownerWrite.ByteCount
                : store.GetBoundedRecord<OwnedConversationContext>(Owners, member.ConversationId,
                    (int)Math.Min(OwnerRecordBytes, remaining)).ByteCount;
            if (size <= 0 || size > remaining)
                throw new InvalidDataException("Selected owner records exceed their aggregate read budget.");
            selectedBytes = checked(selectedBytes + size);
        }
        store.PutPreparedBounded(ownerWrite);
        store.PutPreparedBounded(rootWrite);
    }

    private int NewIdentityLimit()
    {
        var (settings, bytes) = store.GetBoundedRecord<HostSettings>("settings", "host", SettingsRecordBytes);
        if (bytes == 0 || settings is null)
            throw new InvalidDataException("Saved host settings are required for new owned-context admission.");
        var limit = settings.OwnedContextAdmissionLimit ?? 64;
        if (limit <= 0)
            throw new InvalidDataException("Saved owned-context admission policy is not a positive integer.");
        return limit;
    }

    internal MainContextSet Read(string mainId, string profileId, string? projectId)
    {
        var value = store.GetBoundedRecord<MainContextSet>(Roots, mainId, RootRecordBytes).Value ??
            new(mainId, profileId, projectId, 0, false, []);
        if (value.MainConversationId != mainId || value.ProfileId != profileId ||
            value.ProjectId != projectId || value.RetiredPages < 0 || value.Members is null ||
            value.Members.Any(x => x is null) ||
            value.Members.Select(x => x.ContextId).Distinct(StringComparer.Ordinal).Count() != value.Members.Count ||
            value.Members.Select(x => x.ConversationId).Distinct(StringComparer.Ordinal).Count() != value.Members.Count)
            throw new UnauthorizedAccessException("The Main context ownership binding changed or is invalid.");
        long selectedOwnerBytes = 0;
        foreach (var member in value.Members)
        {
            var remaining = SelectedOwnerBudget - selectedOwnerBytes;
            if (remaining <= 0)
                throw new InvalidDataException("Selected owner records exceed their aggregate read budget.");
            var (owner, ownerBytes) = store.GetBoundedRecord<OwnedConversationContext>(Owners, member.ConversationId,
                (int)Math.Min(OwnerRecordBytes, remaining));
            selectedOwnerBytes = checked(selectedOwnerBytes + ownerBytes);
            if (selectedOwnerBytes > SelectedOwnerBudget)
                throw new InvalidDataException("Selected owner records exceed their aggregate read budget.");
            if (member.MainConversationId != mainId || member.ProjectId != projectId ||
                member.ConversationId == mainId || member.Role is not ("coordinator" or "worker") ||
                member.Lifetime is not ("persistent" or "oneOff") ||
                owner != member)
                throw new UnauthorizedAccessException("An owned context no longer matches its Main binding.");
        }
        ValidateDirectoryRoot(value);
        return value;
    }

    // Initial-service preclassification needs only the selected saved root. It never
    // supplies a profile/project from the caller or treats an invalid row as absence.
    internal bool HasSavedMembers(string mainId)
    {
        var saved = store.GetBoundedRecord<MainContextSet>(Roots, mainId, RootRecordBytes).Value;
        if (saved is null) return false;
        Configuration.ValidateId(saved.ProfileId);
        if (saved.ProjectId is not null) Configuration.ValidateId(saved.ProjectId);
        if (saved.Revision < 0)
            throw new InvalidDataException("A selected Main ownership revision is invalid.");
        return Read(mainId, saved.ProfileId, saved.ProjectId).Members.Count > 0;
    }

    internal OwnedConversationContext? Owner(string conversationId)
    {
        var member = store.GetBoundedRecord<OwnedConversationContext>(Owners, conversationId, OwnerRecordBytes).Value;
        if (member is not null) _ = Cerebral.Contracts.Collaboration.AgentDirectoryContract.SavedMetadata(member.DirectoryMetadata);
        return member;
    }

    internal OwnedConversationContext Require(string mainId, string profileId, string? projectId, string contextId)
    {
        var root = Read(mainId, profileId, projectId);
        if (root.AdmissionClosed) throw new InvalidOperationException("This Main context no longer admits work or context reuse.");
        return root.Members.SingleOrDefault(x => x.ContextId == contextId) ??
            throw new UnauthorizedAccessException("The worker context does not belong to this Main chat.");
    }

    internal OwnedConversationContext Reserve(string mainId, string rootProfileId, string? projectId,
        string profileId, string definitionId, string definitionVersion, string role, string label,
        string? reuseContextId = null, string lifetime = "persistent") => store.Locked(() =>
    {
        Configuration.ValidateId(mainId); Configuration.ValidateId(profileId);
        if (role is not ("coordinator" or "worker") || lifetime is not ("persistent" or "oneOff") ||
            role == "coordinator" && lifetime != "persistent" || string.IsNullOrWhiteSpace(label) ||
            label.Length > 128 || label.Any(char.IsControl))
            throw new ArgumentException("An owned context requires a bounded readable label and host role.");
        var root = ArchiveLegacyRetired(Read(mainId, rootProfileId, projectId));
        if (root.AdmissionClosed) throw new InvalidOperationException("This Main context no longer admits new work.");
        var member = reuseContextId is null ? null :
            root.Members.SingleOrDefault(x => x.ContextId == reuseContextId) ??
                throw new UnauthorizedAccessException("The context handle is not owned by this Main.");
        if (member is not null && (member.Retired || member.Lifetime != "persistent" || lifetime != "persistent" ||
            member.Role != role || member.ProfileId != profileId ||
            member.DefinitionId != definitionId || member.DefinitionVersion != definitionVersion))
            throw new UnauthorizedAccessException("A context cannot change profile, role or workflow binding.");
        if (member is null && root.Members.Count >= NewIdentityLimit())
            throw new InvalidOperationException("This Main reached its bounded owned-context limit.");
        member = member is null
            ? new(mainId, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), profileId,
                projectId, definitionId, definitionVersion, role, label) { Lifetime = lifetime }
            : member with { DisplayName = label };
        var members = root.Members.Where(x => x.ContextId != member.ContextId).Append(member).ToArray();
        PutOwnership(member, root with { Revision = checked(root.Revision + 1), Members = members });
        return member;
    });

    // The callback is synchronous owner code only: validate saved intent/native status and
    // persist immutable intent in this SAME StateStore transaction. Never await a provider here.
    internal void BindPendingAdmission(OwnedConversationContext expected, string mainProfileId,
        string runId, Action<OwnedConversationContext> persistIntent) => store.Locked(() =>
    {
        var root = Read(expected.MainConversationId, mainProfileId, expected.ProjectId);
        var member = root.Members.SingleOrDefault(value => value.ContextId == expected.ContextId) ??
            throw new UnauthorizedAccessException("The pending admission belongs to another Main.");
        if (root.AdmissionClosed || member.Retired || member.ConversationId != expected.ConversationId ||
            member.ProfileId != expected.ProfileId || member.DefinitionId != expected.DefinitionId ||
            member.DefinitionVersion != expected.DefinitionVersion || member.Lifetime != expected.Lifetime ||
            member.PendingAdmissionRunId != expected.PendingAdmissionRunId)
            throw new UnauthorizedAccessException("The actual owned instance or pending admission changed before commit.");
        persistIntent(member);
        var pending = member with { PendingAdmissionRunId = runId };
        PutOwnership(pending, root with { Revision = checked(root.Revision + 1),
            Members = root.Members.Select(value => value.ContextId == member.ContextId ? pending : value).ToArray() });
        return true;
    });

    internal void Retire(string mainId, string profileId, string? projectId, string contextId) => store.Locked(() =>
    {
        var root = Read(mainId, profileId, projectId);
        var member = root.Members.SingleOrDefault(value => value.ContextId == contextId) ??
            throw new UnauthorizedAccessException("The instance belongs to another Main.");
        if (member.Role != "worker") throw new UnauthorizedAccessException("Coordinator retirement has its own owner lifecycle.");
        var retired = member with { Retired = true };
        root = root with { Members = root.Members.Select(value => value.ContextId == contextId ? retired : value).ToArray() };
        // A known settled one-off relinquishes its active admission row, never its saved owner/run/evidence.
        root = ArchiveLegacyRetired(root);
        PutOwnership(retired, root with { Revision = checked(root.Revision + 1) });
        return true;
    });
}

internal sealed record CoordinatorSourceBinding(string TargetRunId, string SourceRunId, string MainConversationId)
{
    // Optional immutable correlation for a genuine initial task operation. Missing is the
    // original collaboration contract; this reference confers no authority by itself.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Cerebral.Conversation.InitialTaskOperationLink? InitialOperation { get; init; }
}
