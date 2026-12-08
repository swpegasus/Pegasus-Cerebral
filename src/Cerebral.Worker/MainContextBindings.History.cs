namespace Cerebral.Worker;

internal sealed partial class MainContextBindings
{
    internal const int RetiredHistoryPageSize = 64;
    private sealed record RetiredPage(string MainConversationId, long Page,
        IReadOnlyList<string> ConversationIds);

    // Called only within the existing owner transaction. History pages contain references to
    // existing owner records; no conversation, run or evidence is copied, deleted or reassigned.
    private MainContextSet ArchiveLegacyRetired(MainContextSet root)
    {
        foreach (var member in root.Members.Where(item => item.Retired && item.Lifetime == "oneOff"))
        {
            var number = Math.Max(1, root.RetiredPages);
            var key = root.MainConversationId + ":retired:" + number;
            var page = store.Get<RetiredPage>(Roots, key) ?? new(root.MainConversationId, number, []);
            ValidatePage(root.MainConversationId, number, page);
            if (page.ConversationIds.Count == RetiredHistoryPageSize)
            {
                number = checked(number + 1); key = root.MainConversationId + ":retired:" + number;
                if (store.Get<RetiredPage>(Roots, key) is not null)
                    throw new UnauthorizedAccessException("The retained history page identity changed.");
                page = new(root.MainConversationId, number, []);
            }
            if (page.ConversationIds.Contains(member.ConversationId, StringComparer.Ordinal))
                throw new UnauthorizedAccessException("The retired context already appears in this history page.");
            store.Put(Roots, key, page with { ConversationIds = page.ConversationIds.Append(member.ConversationId).ToArray() });
            root = root with { RetiredPages = number };
        }
        return root with { Members = root.Members.Where(item => !item.Retired || item.Lifetime != "oneOff").ToArray() };
    }

    internal (IReadOnlyList<OwnedConversationContext> Items, long? NextBeforePage) History(
        string mainId, string profileId, string? projectId, long? beforePage)
    {
        var root = Read(mainId, profileId, projectId);
        if (beforePage is <= 0) throw new ArgumentOutOfRangeException(nameof(beforePage));
        var number = beforePage is { } cursor ? Math.Min(root.RetiredPages, cursor - 1) : root.RetiredPages;
        if (number == 0) return ([], null);
        var page = store.Get<RetiredPage>(Roots, mainId + ":retired:" + number) ??
            throw new UnauthorizedAccessException("A retained history page is unavailable.");
        ValidatePage(mainId, number, page);
        var items = page.ConversationIds.Select(id =>
        {
            var owner = Owner(id);
            if (owner is not { Retired: true, Lifetime: "oneOff" } || owner.MainConversationId != mainId ||
                owner.ProjectId != projectId)
                throw new UnauthorizedAccessException("The retired history reference no longer matches its owner.");
            return owner;
        }).ToArray();
        return (items, number > 1 ? number : null);
    }

    private static void ValidatePage(string mainId, long number, RetiredPage page)
    {
        if (page.MainConversationId != mainId || page.Page != number || page.ConversationIds.Count > RetiredHistoryPageSize ||
            page.ConversationIds.Distinct(StringComparer.Ordinal).Count() != page.ConversationIds.Count)
            throw new UnauthorizedAccessException("The bounded retired history page is invalid.");
    }
}
