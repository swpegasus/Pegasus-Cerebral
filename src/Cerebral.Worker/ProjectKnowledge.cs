using System.Text;
using System.Text.Json;
using Cerebral.Core;
using Cerebral.Tools;

namespace Cerebral.Worker;

public sealed class ProjectKnowledge(StateStore store, Configuration configuration, EventHub events)
{
    private const string ProjectHashDomain = "cerebral.project-knowledge.full-settings/1";
    private const string HostHashDomain = "cerebral.project-knowledge.host-scope/1";
    private const string ComparisonError = "Project knowledge comparison exceeds its closed bounds.";

    internal static WorkerWorkflows.OperationDescriptor WriteNamespaceInspectOperation { get; } = new(
        "projects.knowledge.write-namespace.inspect", 1,
        "Inspect an exact saved project and current host comparison without returning private provider settings.",
        Schema("""{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-Za-z0-9._-]{1,100}$"}},"required":["projectId"],"additionalProperties":false}"""), OwnerOnly: true);
    internal static WorkerWorkflows.OperationDescriptor WriteNamespacePatchOperation { get; } = new(
        "projects.knowledge.write-namespace.patch", 1,
        "Change only a reviewed project write namespace at an exact saved project and host comparison.",
        Schema("""{"type":"object","properties":{"schemaVersion":{"const":1},"projectId":{"type":"string","pattern":"^[A-Za-z0-9._-]{1,100}$"},"expectedRevision":{"type":"integer","minimum":1},"expectedFullSettingsSha256":{"type":"string","pattern":"^[0-9a-f]{64}$"},"expectedHostScopeSha256":{"type":"string","pattern":"^[0-9a-f]{64}$"},"writeNamespace":{"type":["string","null"],"maxLength":256}},"required":["schemaVersion","projectId","expectedRevision","expectedFullSettingsSha256","expectedHostScopeSha256","writeNamespace"],"additionalProperties":false}"""), OwnerOnly: true);

    private static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Read only saved rows. Get() intentionally has a different, default-creating contract.</summary>
    public object InspectWriteNamespace(JsonElement args)
    {
        RequireFields(args, "projectId");
        var projectId = RequiredProjectId(args);
        return store.Locked(() =>
        {
            Project(projectId);
            var saved = store.Get<ProjectKnowledgeSettings>("project-knowledge", projectId)
                ?? throw new InvalidOperationException("Project knowledge has no saved row; initialize it normally before inspection.");
            var host = configuration.ReadExistingInitializedForCapabilityPatch();
            CanonicalComparisonJson.RequireLosslessRow(store, "project-knowledge", projectId, saved,
                32 * 1024, 12, 512);
            CanonicalComparisonJson.RequireLosslessRow(store, "settings", "host", host,
                1024 * 1024, 32, 16_384);
            var provider = RequireReadyProvider(saved, host);
            ValidateComparisonShape(saved, host, projectId, provider);
            return Comparison(saved, host, provider, false);
        });
    }

    public object PatchWriteNamespace(JsonElement args)
    {
        RequireFields(args, "schemaVersion", "projectId", "expectedRevision",
            "expectedFullSettingsSha256", "expectedHostScopeSha256", "writeNamespace");
        if (!ExactPositiveInteger(args.GetProperty("schemaVersion"), out var version) || version != 1 ||
            !ExactPositiveInteger(args.GetProperty("expectedRevision"), out var revision))
            throw new ArgumentException("An exact version-one request and positive project revision are required.");
        var projectId = RequiredProjectId(args);
        var expectedProjectHash = RequiredHash(args.GetProperty("expectedFullSettingsSha256"));
        var expectedHostHash = RequiredHash(args.GetProperty("expectedHostScopeSha256"));
        var target = args.GetProperty("writeNamespace");
        if (target.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
            throw new ArgumentException("Write namespace must be an explicit string or null.");
        var writeNamespace = target.ValueKind == JsonValueKind.Null ? null : target.GetString();
        if (writeNamespace is not null && (writeNamespace.Length is < 1 or > 256 ||
            Encoding.UTF8.GetByteCount(writeNamespace) > 512 || writeNamespace.Any(char.IsControl)))
            throw new ArgumentException("Write namespace exceeds the closed comparison bounds.");

        var effectAttempted = false;
        (ProjectKnowledgeSettings Saved, HostSettings Host, McpRegistration Provider, bool Changed) result;
        try
        {
            result = store.Locked(() =>
            {
                Project(projectId);
                var saved = store.Get<ProjectKnowledgeSettings>("project-knowledge", projectId)
                    ?? throw new InvalidOperationException("Project knowledge has no saved row.");
                var host = configuration.ReadExistingInitializedForCapabilityPatch();
                CanonicalComparisonJson.RequireLosslessRow(store, "project-knowledge", projectId, saved,
                    32 * 1024, 12, 512);
                CanonicalComparisonJson.RequireLosslessRow(store, "settings", "host", host,
                    1024 * 1024, 32, 16_384);
                var provider = RequireReadyProvider(saved, host);
                ValidateComparisonShape(saved, host, projectId, provider);
                if (saved.Revision != revision || FullSettingsHash(saved) != expectedProjectHash ||
                    HostScopeHash(host, provider) != expectedHostHash)
                    throw new InvalidOperationException("The saved project or host scope changed; inspect again before saving.");

                var proposed = CerebralJson.Read<ProjectKnowledgeSettings>(CerebralJson.Element(saved));
                proposed.WriteNamespace = writeNamespace;
                ValidateAgainstHost(proposed, host);
                if (writeNamespace is not null && !saved.ReadNamespaces.Contains(writeNamespace, StringComparer.Ordinal))
                    throw new UnauthorizedAccessException("Project write namespace must already be selected for reading.");
                var unchangedFields = CerebralJson.Read<ProjectKnowledgeSettings>(CerebralJson.Element(proposed));
                unchangedFields.WriteNamespace = saved.WriteNamespace;
                if (FullSettingsHash(unchangedFields) != FullSettingsHash(saved))
                    throw new InvalidOperationException("The project candidate changes another field; no settings were saved.");
                if (string.Equals(saved.WriteNamespace, writeNamespace, StringComparison.Ordinal))
                    return (saved, host, provider, false);
                proposed.Revision = checked(saved.Revision + 1);
                effectAttempted = true;
                store.Put("project-knowledge", projectId, proposed);
                return (proposed, host, provider, true);
            });
        }
        catch (Exception error) when (effectAttempted)
        {
            throw new InvalidOperationException("Project write namespace may have applied. Inspect the saved result before retrying.", error);
        }
        if (result.Changed)
        {
            try { events.Publish("project.knowledge.updated", null,
                new { result.Saved.ProjectId, result.Saved.Revision }); }
            catch (Exception error)
            {
                throw new InvalidOperationException("Project write namespace may have applied. Inspect the saved result before retrying.", error);
            }
        }
        try { return Comparison(result.Saved, result.Host, result.Provider, result.Changed); }
        catch (Exception error) when (result.Changed)
        {
            throw new InvalidOperationException("Project write namespace may have applied. Inspect the saved result before retrying.", error);
        }
    }

    private static object Comparison(ProjectKnowledgeSettings saved, HostSettings host, McpRegistration provider, bool changed) => new
    {
        schema = "cerebral.project-knowledge.write-namespace/1", saved.ProjectId, saved.Revision,
        saved.CortexServerId, readNamespaces = saved.ReadNamespaces.ToArray(), saved.WriteNamespace,
        saved.AutomaticRetrieval, saved.AutomaticContinuity, saved.RequireKnowledgeApproval,
        fullSettingsSha256 = FullSettingsHash(saved), hostRevision = host.Revision,
        providerId = provider.Id, providerFingerprint = CortexOperationPolicy.ProviderFingerprint(provider),
        hostScopeSha256 = HostScopeHash(host, provider), changed
    };

    private static string FullSettingsHash(ProjectKnowledgeSettings saved) =>
        CanonicalComparisonJson.DomainHash(ProjectHashDomain, CerebralJson.Element(saved), 32 * 1024, 12, 512,
            ComparisonError, ComparisonError, "Project knowledge comparison has duplicate fields.");

    private static string HostScopeHash(HostSettings host, McpRegistration provider) =>
        CanonicalComparisonJson.DomainHash(HostHashDomain, CerebralJson.Element(new
        {
            host.Revision, providerId = provider.Id,
            providerFingerprint = CortexOperationPolicy.ProviderFingerprint(provider),
            provider.Enabled, provider.RequiresConfiguration, provider.CortexNativeRequired,
            readNamespaces = host.CortexNamespaces, writeNamespaces = host.CortexWriteNamespaces
        }), 64 * 1024, 12, 512, ComparisonError, ComparisonError,
            "Host scope comparison has duplicate fields.");

    private static void ValidateComparisonShape(ProjectKnowledgeSettings saved, HostSettings host,
        string selectedId, McpRegistration provider)
    {
        Configuration.ValidateId(saved.ProjectId);
        if (saved.ProjectId != selectedId || saved.Revision < 1 || host.Revision < 1 ||
            saved.ReadNamespaces is null || saved.ReadNamespaces.Count is < 1 or > 8 ||
            host.CortexNamespaces is null || host.CortexWriteNamespaces is null ||
            host.CortexNamespaces.Count > 128 || host.CortexWriteNamespaces.Count > 128 ||
            saved.ReadNamespaces.Distinct(StringComparer.Ordinal).Count() != saved.ReadNamespaces.Count ||
            host.CortexNamespaces.Distinct(StringComparer.Ordinal).Count() != host.CortexNamespaces.Count ||
            host.CortexWriteNamespaces.Distinct(StringComparer.Ordinal).Count() != host.CortexWriteNamespaces.Count ||
            saved.ReadNamespaces.Concat(host.CortexNamespaces).Concat(host.CortexWriteNamespaces)
                .Any(item => item is null || item.Length is < 1 or > 256 || Encoding.UTF8.GetByteCount(item) > 512 || item.Any(char.IsControl)))
            throw new InvalidDataException(ComparisonError);
        if (provider.Arguments is null || provider.Arguments.Count > 128 ||
            new[] { provider.Id, provider.Executable, provider.Url }.Any(item =>
                item is not null && (item.Length > 4096 || Encoding.UTF8.GetByteCount(item) > 8192)) ||
            provider.Arguments.Any(item => item is null || item.Length > 4096 ||
                Encoding.UTF8.GetByteCount(item) > 8192))
            throw new InvalidDataException(ComparisonError);
        provider.CortexNative?.Validate();
        if (Encoding.UTF8.GetByteCount(CerebralJson.Element(provider).GetRawText()) > 128 * 1024)
            throw new InvalidDataException(ComparisonError);
    }

    private static McpRegistration RequireReadyProvider(ProjectKnowledgeSettings saved, HostSettings host)
    {
        if (string.IsNullOrEmpty(saved.CortexServerId) || saved.CortexServerId.Length > 100 ||
            host.McpServers is null || host.McpServers.Count > 128)
            throw new InvalidOperationException("The saved Cortex provider is unavailable.");
        var providers = host.McpServers.Where(item => item.Id == saved.CortexServerId).Take(2).ToArray();
        if (providers.Length != 1 || !providers[0].Enabled || providers[0].RequiresConfiguration ||
            providers[0].CortexNativeRequired && providers[0].CortexNative is null)
            throw new InvalidOperationException("The saved Cortex provider is not ready for an exact write comparison.");
        return providers[0];
    }

    private static void RequireFields(JsonElement args, params string[] names)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("A closed project knowledge request is required.");
        var fields = args.EnumerateObject().Select(item => item.Name).ToArray();
        if (fields.Length != names.Length || fields.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            fields.Any(field => !names.Contains(field, StringComparer.Ordinal)))
            throw new ArgumentException("Project knowledge request has missing, duplicate, or unsupported fields.");
    }
    private static string RequiredProjectId(JsonElement args)
    {
        var field = args.GetProperty("projectId");
        if (field.ValueKind != JsonValueKind.String) throw new ArgumentException("An exact project ID is required.");
        var id = field.GetString()!;
        Configuration.ValidateId(id);
        return id;
    }
    private static string RequiredHash(JsonElement field)
    {
        var hash = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        if (hash is null || hash.Length != 64 || hash.Any(ch => !char.IsAsciiDigit(ch) && ch is < 'a' or > 'f'))
            throw new ArgumentException("An exact lowercase SHA-256 comparison is required.");
        return hash;
    }
    private static bool ExactPositiveInteger(JsonElement field, out int value)
    {
        value = 0;
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out value) && value > 0 &&
            field.GetRawText().All(char.IsAsciiDigit);
    }
    public NavigationNode Project(string id)
    {
        Configuration.ValidateId(id);
        return (store.Get<NavigationState>("navigation", "sidebar") ?? new()).Nodes.SingleOrDefault(x => x.Id == id && x.Kind == "project")
            ?? throw new ArgumentException("Project binding no longer names an existing sidebar project. Choose a project in the conversation.");
    }
    public ProjectKnowledgeSettings Get(string projectId)
    {
        Project(projectId);
        var saved = store.Get<ProjectKnowledgeSettings>("project-knowledge", projectId);
        if (saved is not null) return saved;
        var host = configuration.Get();
        var enabled = host.McpServers.Where(x => x.Enabled).ToList();
        var provider = enabled.FirstOrDefault(x => x.Id.Equals("cortex", StringComparison.OrdinalIgnoreCase))
            ?? (enabled.Count == 1 ? enabled[0] : null);
        if (provider is null || host.CortexNamespaces.Count == 0) return new() { ProjectId = projectId };
        // A newly added project inherits the service's already reviewed read scope. Writes remain disabled
        // until explicitly selected, and author approval remains on if they are enabled later.
        var defaults = new ProjectKnowledgeSettings
        {
            ProjectId = projectId, Revision = 1, CortexServerId = provider.Id,
            ReadNamespaces = host.CortexNamespaces.Distinct(StringComparer.Ordinal).Take(8).ToList(),
            AutomaticRetrieval = true, AutomaticContinuity = false, RequireKnowledgeApproval = true
        };
        store.Put("project-knowledge", projectId, defaults);
        events.Publish("project.knowledge.updated", null, new { defaults.ProjectId, defaults.Revision, automatic = true });
        return defaults;
    }
    public List<ProjectKnowledgeSettings> List() => store.List<ProjectKnowledgeSettings>("project-knowledge")
        .Where(x => (store.Get<NavigationState>("navigation", "sidebar") ?? new()).Nodes.Any(n => n.Id == x.ProjectId && n.Kind == "project")).ToList();
    public ProjectKnowledgeSettings Save(ProjectKnowledgeSettings value) => store.Locked(() =>
    {
        Project(value.ProjectId); Validate(value);
        var current = store.Get<ProjectKnowledgeSettings>("project-knowledge", value.ProjectId);
        if ((current?.Revision ?? 0) != value.Revision) throw new InvalidOperationException("Project knowledge settings changed. Refresh before saving; the current settings were preserved.");
        value = CerebralJson.Read<ProjectKnowledgeSettings>(CerebralJson.Element(value));
        value.ReadNamespaces = value.ReadNamespaces.Distinct(StringComparer.Ordinal).ToList();
        value.Revision++; store.Put("project-knowledge", value.ProjectId, value);
        events.Publish("project.knowledge.updated", null, new { value.ProjectId, value.Revision }); return value;
    });
    public void Validate(ProjectKnowledgeSettings value)
    {
        var host = configuration.Get();
        ValidateAgainstHost(value, host);
    }
    private static void ValidateAgainstHost(ProjectKnowledgeSettings value, HostSettings host)
    {
        if (value.Revision < 0) throw new ArgumentException("Project settings revision cannot be negative.");
        if (string.IsNullOrWhiteSpace(value.CortexServerId) || !host.McpServers.Any(x => x.Id == value.CortexServerId))
            throw new ArgumentException("Choose a configured Cortex MCP connection.");
        if (value.ReadNamespaces is null || value.ReadNamespaces.Count is < 1 or > 8 || value.ReadNamespaces.Any(x => !host.CortexNamespaces.Contains(x, StringComparer.Ordinal)))
            throw new UnauthorizedAccessException("Project read namespaces must be an explicit selection of one to eight host-allowed Cortex namespaces.");
        if (value.AutomaticContinuity && (value.WriteNamespace is null || !value.ReadNamespaces.Contains(value.WriteNamespace, StringComparer.Ordinal)))
            throw new ArgumentException("Automatic Cortex continuity requires a write namespace that is also selected for reading.");
        if (value.WriteNamespace is not null && !host.CortexWriteNamespaces.Contains(value.WriteNamespace, StringComparer.Ordinal))
            throw new UnauthorizedAccessException("Project write namespace is outside the host Cortex write allowlist.");
    }
    /// <summary>Host-resolved project scope; an unconfigured project never inherits a wider operation at execution.</summary>
    public CortexAccessScope ScopeFor(string projectId, bool approvedKnowledgeWrite = false)
    {
        Configuration.ValidateId(projectId);
        var project = (store.Get<NavigationState>("navigation", "sidebar") ?? new()).Nodes
            .SingleOrDefault(node => node.Id == projectId && node.Kind == "project");
        // Workflow project lineage can exist without a desktop sidebar entry. It has no implicit Cortex grant.
        if (project is null) return new(projectId, "", [], null, true, false, "unavailable");
        var value = Get(project.Id);
        // Intersect again at execution time: a later host restriction cannot be bypassed by old project settings.
        var host = configuration.Get();
        return new CortexAccessScope(project.Id, value.CortexServerId,
            value.ReadNamespaces.Intersect(host.CortexNamespaces, StringComparer.Ordinal).ToArray(),
            value.WriteNamespace is { } target && host.CortexWriteNamespaces.Contains(target, StringComparer.Ordinal) ? target : null,
            value.RequireKnowledgeApproval, approvedKnowledgeWrite,
            host.McpServers.SingleOrDefault(x => x.Id == value.CortexServerId && x.Enabled) is { } provider
                ? CortexOperationPolicy.ProviderFingerprint(provider) : "unavailable");
    }
    public ToolExecutionContext ContextFor(TaskSession session, AgentProfile profile, string jobId, bool approvedKnowledgeWrite = false)
    {
        if (session.ProjectId is null) return new(profile, session.Id, jobId, profile.AllowedRoots.FirstOrDefault());
        var project = Project(session.ProjectId);
        var scope = ScopeFor(project.Id, approvedKnowledgeWrite);
        string? directory = null;
        if (project.Path is not null)
            try { directory = ToolDispatcher.ValidateWorkingDirectory(project.Path, profile); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
        // Missing/ungranted project paths never fall back to another project's working directory.
        return new(profile, session.Id, jobId, directory, scope);
    }
    public void RestrictUnmappedRemoteGrant(TaskSession session, AgentProfile grant)
    {
        if (session.ProjectId is null) return;
        var provider = Get(session.ProjectId).CortexServerId;
        if (string.IsNullOrWhiteSpace(provider)) return;
        grant.Capabilities.RemoveAll(x => x == "mcp." + provider);
        grant.AllowedTools.RemoveAll(x => x.StartsWith("mcp." + provider + ".", StringComparison.Ordinal));
    }
    public TaskSession BindSession(string id, string? projectId) => store.Locked(() =>
    {
        var session = store.GetSessionMetadata(id) ?? throw new ArgumentException("Conversation not found.");
        var jobs = store.List<AgentJob>("job");
        var related = jobs.Where(x => x.SessionId == id).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var expanded = true;
        while (expanded)
        {
            expanded = false;
            foreach (var job in jobs.Where(x => x.ParentJobId is not null && related.Contains(x.ParentJobId)))
                expanded |= related.Add(job.Id);
        }
        if (jobs.Any(x => related.Contains(x.Id) && JobScheduler.IsActive(x)))
            throw new InvalidOperationException("Wait for or stop the active conversation before changing its project.");
        if (projectId is not null) Project(projectId);
        ValidateGrouping(session.Id, projectId);
        if (session.ProjectId != projectId)
        {
            session.ProjectId = projectId; session.RemoteSessionIds.Clear(); session.Revision++;
            store.Put("session", session.Id, session);
        }
        GroupConversation(session);
        events.Publish("session.updated", null, new { id });
        return store.GetSession(id, messageLimit: 200)!;
    });
    public void ValidateGrouping(string sessionId, string? projectId)
    {
        if (projectId is null) return;
        var navigation = store.Get<NavigationState>("navigation", "sidebar") ?? new();
        if (navigation.Nodes.Count >= 1000 && !navigation.Nodes.Any(x => x.Kind == "conversation" && x.TargetId == sessionId))
            throw new InvalidOperationException("The sidebar has reached its 1000-entry limit.");
    }
    public void GroupConversation(TaskSession session)
    {
        var navigation = store.Get<NavigationState>("navigation", "sidebar") ?? new();
        var nodes = navigation.Nodes.Where(x => x.Kind == "conversation" && x.TargetId == session.Id).ToList();
        if (nodes.Count == 0 && session.ProjectId is not null)
        {
            if (navigation.Nodes.Count >= 1000) throw new InvalidOperationException("The sidebar has reached its 1000-entry limit.");
            var node = new NavigationNode { Kind = "conversation", TargetId = session.Id, Title = session.Title, ParentId = session.ProjectId };
            navigation.Nodes.Add(node); nodes.Add(node);
        }
        if (nodes.Count == 0) return;
        foreach (var node in nodes) node.ParentId = session.ProjectId;
        navigation.Revision++; store.Put("navigation", "sidebar", navigation);
        events.Publish("navigation.updated", null, new { navigation.Revision });
    }
}
