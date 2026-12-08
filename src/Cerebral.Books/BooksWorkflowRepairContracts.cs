namespace Cerebral.Books;

/// <summary>Complete exact prose at a specific passage revision, never a clipped context fragment.</summary>
public sealed record BookWorkflowRepairPassage(long Id, long SceneId, long Revision, string Content, int WordCount);

/// <summary>The host owns this binding; the model can only supply replacement prose for Target.</summary>
public sealed record BookWorkflowRepairPreparation(string BookId, long ChapterId, long ChapterRevision,
    long AfterRevision, string State, BookWorkflowContextBinding SourceBinding, BookChapterAudit? Audit,
    IReadOnlyList<BookChapterAudit> RelatedAudits, BookWorkflowRepairPassage? Target,
    BookWorkflowRepairPassage? Before, BookWorkflowRepairPassage? After, IReadOnlyList<long> PendingPassageIds,
    int MaximumPreparationUtf8Bytes)
{
    public IReadOnlyList<BookChapterAudit> OpenAudits { get; init; } = [];
}
