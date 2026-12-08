namespace Cerebral.Books;

/// <summary>A prepared manuscript or source binding is stale; regenerate only after a fresh domain preparation.</summary>
public sealed class BookWorkflowConflictException(string message) : InvalidOperationException(message);

/// <summary>One SQLite snapshot of the plan and revision accepted for the next manuscript operation.</summary>
public sealed record BookWorkflowChapterSnapshot(BookChapterPlan Chapter, long ChapterRevision,
    BookWorkflowContextBinding? SourceBinding = null);

/// <summary>Compact durable write evidence. A retry returns this original result, even after later edits.</summary>
public sealed record BookWorkflowWriteReceipt(string BookId, long ChapterId, long SceneId, long? PassageId,
    string OperationId, string Kind, long ChapterRevision, int PassageWords, int SceneWords, int ChapterWords,
    bool SceneComplete, string ChapterStatus, BookChapterScene? NextScene, string? CompletionReason);
