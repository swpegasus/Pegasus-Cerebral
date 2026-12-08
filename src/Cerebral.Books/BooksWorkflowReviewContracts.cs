namespace Cerebral.Books;

/// <summary>Every selected passage is complete. BoundaryPassage is reference, not a new review cursor entry.</summary>
public sealed record BookWorkflowReviewPassage(long Id, long SceneId, string Content, int WordCount);
public sealed record BookWorkflowReviewAudit(BookChapterAudit Audit, bool HasAppliedRepair);

/// <summary>Read-only durable position for this exact manuscript revision and source context.</summary>
public sealed record BookWorkflowReviewStatus(string BookId, long ChapterId, long ChapterRevision,
    int NextPassageIndex, string State);

public sealed record BookWorkflowReviewPreparation(string BookId, BookChapterPlan Chapter, long ChapterRevision,
    IReadOnlyList<long> AllPassageIds, int BatchStartIndex, int NextPassageIndex, int BatchNumber, int BatchCount,
    int MaximumBatchUtf8Bytes, BookWorkflowContextBinding Context, BookAudienceProfile Audience,
    IReadOnlyList<BookWorkflowReviewPassage> Passages, BookWorkflowReviewPassage? BoundaryPassage,
    IReadOnlyList<BookWorkflowReviewAudit> OpenAudits, BookSimilarityReport Similarity,
    BookReadabilityMetrics Readability, int Utf8Bytes)
{
    public bool IsFinalBatch => NextPassageIndex == AllPassageIds.Count;
}

public sealed record BookWorkflowReviewFinding(string Scope, string Title, string Findings, string Recommendation,
    string Severity, IReadOnlyList<long> PassageIds)
{
    /// <summary>
    /// A constrained defect class used by Books policy to decide whether a model finding is advisory
    /// or requires repair. The model never controls actionability directly.
    /// </summary>
    public string Category { get; init; } = "continuity";
}
public sealed record BookWorkflowReviewResolution(long AuditId, string Disposition, string Resolution);

/// <summary>Binding fields come from the prepared effect; only findings/resolutions/note come from the auditor.</summary>
public sealed record BookWorkflowReviewAssessment(long ChapterId, long ChapterRevision,
    IReadOnlyList<long> AllPassageIds, int BatchStartIndex, int NextPassageIndex, int MaximumBatchUtf8Bytes,
    BookWorkflowContextBinding Context, IReadOnlyList<long> OpenAuditIds,
    IReadOnlyList<BookWorkflowReviewFinding> Findings, IReadOnlyList<BookWorkflowReviewResolution> Resolutions,
    string Note);

/// <summary>A fixed original commit receipt. Later repairs never rewrite prior review receipts.</summary>
public sealed record BookWorkflowReviewCommitReceipt(string OperationId, string BookId, long ChapterId,
    long ChapterRevision, int BatchStartIndex, int NextPassageIndex, string State,
    IReadOnlyList<long> AuditIds, IReadOnlyList<long> ResolvedAuditIds, string Note, DateTimeOffset CommittedAt)
{
    public IReadOnlyList<long> AdvisoryAuditIds { get; init; } = [];
}
