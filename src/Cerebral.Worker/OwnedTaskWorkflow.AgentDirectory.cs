using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    private WorkflowRun DirectoryMain(string mainId)
    {
        AgentDirectoryContract.Id(mainId);
        var conversation = host.Store.GetConversation(ConversationWorkflowModule.DefinitionId, mainId) ??
            throw new UnauthorizedAccessException("The owning Main is unavailable.");
        var main = host.Store.Get(conversation.LatestRunId);
        if (!NativeConversationEditionPolicy.IsSupportedSavedMain(main.Submission) ||
            main.Submission.ConversationId != mainId || main.Submission.ProfileId != conversation.ProfileId ||
            main.Submission.ProjectId != conversation.ProjectId ||
            host.OwnedContexts.Owner(mainId) is not null)
            throw new UnauthorizedAccessException("The directory requires the actual built-in Main ownership.");
        NativeConversationEditionPolicy.RequireMarkerIfPresent(main);
        return main;
    }

    internal string DirectorySourceMain(WorkflowSubmission submission)
    {
        var source = host.Store.Get(submission.RequestId);
        if (source.Submission.ConversationId != submission.ConversationId ||
            source.Submission.ProfileId != submission.ProfileId || source.Submission.ProjectId != submission.ProjectId ||
            source.Submission.DefinitionId != submission.DefinitionId || source.Submission.DefinitionVersion != submission.DefinitionVersion)
            throw new UnauthorizedAccessException("Directory source tuple changed.");
        if (ConversationRolePolicy.IsMain(source.Submission))
        {
            if (DirectoryMain(source.Submission.ConversationId).Id != source.Id)
                throw new UnauthorizedAccessException("The directory source is not the current Main run.");
            return source.Submission.ConversationId;
        }
        if (host.Store.GetConversation(source.Submission.DefinitionId, source.Submission.ConversationId)?.LatestRunId != source.Id)
            throw new UnauthorizedAccessException("The directory source is not the current context run.");
        _ = Coordinator(source.Id); // Existing exact worker/Coordinator lineage and current source ceiling.
        return host.OwnedContexts.Owner(source.Submission.ConversationId)!.MainConversationId;
    }

    internal AgentDirectoryRead ReadDirectory(string mainId, AgentDirectoryRequest request) => state.Locked(() =>
    {
        // One owner transaction binds current members, public metadata, revision and seek token.
        var main = DirectoryMain(mainId);
        var root = host.OwnedContexts.Read(mainId, main.Submission.ProfileId, main.Submission.ProjectId);
        var rows = root.Members.OrderBy(x => x.ContextId, StringComparer.Ordinal).Select(member =>
        {
            var instance = Instance(member);
            var run = instance.CurrentRunId is { } runId ? host.Store.TryGet(runId) : null;
            AgentDirectoryProfileBrief? brief = null;
            if (run is not null)
            {
                if (run.Submission.ConversationId != member.ConversationId || run.Submission.ProfileId != member.ProfileId ||
                    run.Submission.ProjectId != member.ProjectId || run.Submission.DefinitionId != member.DefinitionId ||
                    run.Submission.DefinitionVersion != member.DefinitionVersion)
                    throw new UnauthorizedAccessException("An observed context run changed its owner.");
                try
                {
                    var accepted = WorkerExecutionSnapshot.Read(run.Submission.SettingsSnapshot).Profile;
                    if (accepted.Id != member.ProfileId) throw new UnauthorizedAccessException("Accepted brief profile changed.");
                    brief = new(accepted.Id, accepted.Revision, ClipDirectoryText(accepted.Name, 128),
                        ClipDirectoryText(accepted.Purpose, 1024), accepted.Purpose.Length > 1024);
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException)
                { /* An unavailable accepted brief is never replaced by private/current instructions. */ }
            }
            var metadata = AgentDirectoryContract.SavedMetadata(member.DirectoryMetadata);
            var entry = new AgentDirectoryEntry(member.ContextId, member.DisplayName, member.Role,
                brief is null ? "" : ClipDirectoryText(brief.Purpose, 256),
                brief is not null && (brief.PurposeTruncated || brief.Purpose.Length > 256),
                brief is null ? "unavailable" : "accepted", instance.State, member.Lifetime, member.Retired,
                member.DirectoryMetadata is not null, metadata.References.Any(x => x.Location is not null));
            return new { Member = member, Instance = instance, Brief = brief, Metadata = metadata, Entry = entry };
        }).ToArray();
        // Stable PUBLIC search projection, not run revision/status: this read advances its caller's own run.
        var snapshot = AgentDirectoryContract.Element(new { mainConversationId = mainId, main.Submission.ProjectId, ownershipRevision = root.Revision, request.Query, rows = rows.Select(row => new
        {
            row.Entry.AgentId, row.Entry.Name, row.Entry.Role, row.Entry.Purpose,
            row.Entry.PurposeTruncated, row.Entry.BriefSource, briefProfile = row.Brief?.ProfileId,
            briefRevision = row.Brief?.Revision, briefName = row.Brief?.Name, briefPurpose = row.Brief?.Purpose,
            row.Member.DirectoryMetadata
        }).ToArray() });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot.GetRawText()))).ToLowerInvariant();
        AgentDirectoryRead Result(string disposition, IReadOnlyList<AgentDirectoryEntry> items,
            AgentDirectoryDetail? detail = null, string? after = null) =>
            new(1, mainId, main.Submission.ProjectId, root.Revision, hash, DateTimeOffset.UtcNow,
                disposition, request.Limit, items, detail, after, after is not null, after is null && disposition != "stale", false);
        AgentDirectoryRead result;
        if (request.AgentId is { } id)
        {
            var row = rows.SingleOrDefault(x => x.Member.ContextId == id) ??
                throw new KeyNotFoundException("The agent ID is not a current owned context in this Main/project.");
            result = Result("detail", [], new(row.Entry, row.Brief, row.Member.ConversationId,
                row.Instance.CurrentRunId, row.Instance.CurrentRunRevision, row.Instance.Assignment?.FullTask,
                row.Instance.Assignment?.AttemptId, row.Metadata));
        }
        else if (request.AfterAgentId is not null &&
            (request.OwnershipRevision != root.Revision || request.SnapshotToken != hash))
            result = Result("stale", []);
        else
        {
            var terms = request.Query?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            var matching = rows.Where(row =>
            {
                var fields = new[] { row.Entry.AgentId, row.Entry.Name, row.Entry.Role, row.Brief?.Purpose ?? "",
                    main.Submission.ProjectId ?? "" }.Concat(row.Metadata.Keywords).Concat(row.Metadata.ProjectTerms)
                    .Concat(row.Metadata.References.Select(x => x.Label));
                return terms.All(term => fields.Any(field => field.Contains(term, StringComparison.OrdinalIgnoreCase)));
            }).ToArray();
            if (request.AfterAgentId is not null && !matching.Any(x => x.Entry.AgentId == request.AfterAgentId))
                throw new ArgumentException("The cursor is not in this exact query snapshot.");
            var selected = matching.Where(x => request.AfterAgentId is null ||
                StringComparer.Ordinal.Compare(x.Entry.AgentId, request.AfterAgentId) > 0).Take(request.Limit + 1).ToArray();
            var items = selected.Take(request.Limit).Select(x => x.Entry).ToArray();
            result = Result("page", items, after: selected.Length > request.Limit ? items[^1].AgentId : null);
        }
        _ = AgentDirectoryContract.ParseRead(AgentDirectoryContract.Element(result));
        if (Encoding.UTF8.GetByteCount(CerebralJson.Element(result).GetRawText()) > AgentDirectoryContract.MaximumResponseBytes)
            throw new ArgumentException("The complete directory response exceeds 16 KiB; explicitly request a smaller page.");
        return result;
    });

    internal AgentDirectoryPublicationReceipt PublishDirectory(AgentDirectoryPublication request) => state.Locked(() =>
    {
        var main = DirectoryMain(request.MainConversationId);
        return host.OwnedContexts.PublishDirectory(request.MainConversationId, main.Submission.ProfileId,
            main.Submission.ProjectId, request);
    });

    private static string ClipDirectoryText(string value, int limit)
    {
        var length = 0;
        foreach (var rune in value.EnumerateRunes())
        { if (length + rune.Utf16SequenceLength > limit) break; length += rune.Utf16SequenceLength; }
        return value[..length];
    }
}
