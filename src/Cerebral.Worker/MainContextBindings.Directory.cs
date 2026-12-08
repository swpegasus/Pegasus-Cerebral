using System.Text;
using Cerebral.Contracts.Collaboration;

namespace Cerebral.Worker;

internal sealed partial class MainContextBindings
{
    private static void ValidateDirectoryRoot(MainContextSet root)
    {
        long bytes = 0;
        foreach (var member in root.Members)
        {
            _ = AgentDirectoryContract.SavedMetadata(member.DirectoryMetadata);
            bytes += member.DirectoryMetadata is null ? 0 : Encoding.UTF8.GetByteCount(member.DirectoryMetadata);
        }
        if (bytes > AgentDirectoryContract.MaximumAggregateBytes)
            throw new InvalidDataException("The current public directory metadata exceeds 256 KiB.");
        var receipts = root.DirectoryPublications ?? [];
        if (receipts.Count > 16 || receipts.Select(x => x.RequestId).Distinct(StringComparer.Ordinal).Count() != receipts.Count)
            throw new InvalidDataException("Invalid recent directory publication window.");
        foreach (var receipt in receipts)
        {
            if (receipt.MainConversationId != root.MainConversationId || receipt.ProjectId != root.ProjectId ||
                receipt.ExpectedOwnershipRevision < 0 || receipt.ExpectedOwnershipRevision == long.MaxValue ||
                receipt.CommittedOwnershipRevision != receipt.ExpectedOwnershipRevision + 1 ||
                receipt.CommittedOwnershipRevision > root.Revision || receipt.PublishedAtUtc.Offset != TimeSpan.Zero ||
                !receipt.RequestId.StartsWith("directory.publish.v1.", StringComparison.Ordinal) || receipt.RequestId.Length != 85)
                throw new InvalidDataException("The directory publication receipt changed its scope or revision.");
            AgentDirectoryContract.Hash(receipt.RequestId[21..]);
        }
    }

    internal AgentDirectoryPublicationReceipt PublishDirectory(string mainId, string profileId, string? projectId,
        AgentDirectoryPublication request) => store.Locked(() =>
    {
        var root = Read(mainId, profileId, projectId);
        if (request.MainConversationId != mainId || request.ProjectId != projectId)
            throw new UnauthorizedAccessException("Directory publication belongs to another Main/project.");
        var encoded = AgentDirectoryContract.PublicationIdentity(mainId, request.ContextId, projectId,
            request.ExpectedOwnershipRevision, request.Metadata);
        if (request.RequestId != encoded.RequestId)
            throw new ArgumentException("Publication identity changed its complete original input.");
        var member = root.Members.SingleOrDefault(x => x.ContextId == request.ContextId) ??
            throw new UnauthorizedAccessException("Directory publication requires a current owned context.");
        foreach (var reference in request.Metadata.References)
            if (reference.Kind is "project" or "root" && reference.ProjectId != projectId ||
                reference.Kind == "context" && !root.Members.Any(x => x.ContextId == reference.ContextId))
                throw new UnauthorizedAccessException("A public reference belongs to another Main/project.");
        // Revalidate current scope first, then replay the original receipt before fresh CAS.
        var receipts = root.DirectoryPublications ?? [];
        if (receipts.SingleOrDefault(x => x.RequestId == request.RequestId) is { } original)
        {
            if (original.ContextId != request.ContextId || original.ExpectedOwnershipRevision != request.ExpectedOwnershipRevision)
                throw new InvalidDataException("The retained publication identity changed.");
            return original;
        }
        if (root.Revision != request.ExpectedOwnershipRevision)
            throw new InvalidOperationException("directory_publication_expired_or_stale: inspect current metadata; absence of a recent receipt does not prove non-commit. Do not rewrite and retry the original action.");
        if (root.AdmissionClosed) throw new InvalidOperationException("This Main no longer admits publication.");
        var updated = member with { DirectoryMetadata = encoded.CanonicalMetadata };
        var receipt = new AgentDirectoryPublicationReceipt(request.RequestId, mainId, member.ContextId, projectId,
            root.Revision, checked(root.Revision + 1), DateTimeOffset.UtcNow);
        var next = root with { Revision = receipt.CommittedOwnershipRevision,
            Members = root.Members.Select(x => x.ContextId == member.ContextId ? updated : x).ToArray(),
            DirectoryPublications = receipts.Append(receipt).TakeLast(16).ToArray() };
        ValidateDirectoryRoot(next);
        // Same canonical STRING preserves separately deserialized Owner/member record equality.
        PutOwnership(updated, next);
        return receipt;
    });
}
