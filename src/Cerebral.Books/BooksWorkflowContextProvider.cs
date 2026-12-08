using System.Globalization;
using System.Text;
using Cerebral.Contracts;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Models;
using Cerebral.Contracts.Workflows;

namespace Cerebral.Books;

/// <summary>Read-only adapter from Books' exact SQLite context binding to the host context SPI.</summary>
internal sealed class BooksWorkflowContextProvider(BookLibrary library) : IContextProviderCommandHandler
{
    internal const string Id = "pegasus.books:context.resolve";
    internal const int Version = 1;
    internal const string ReferenceKind = "books.workflow-context";
    private const int MaximumResultUtf8Bytes = ContextProviderContract.MaximumUtf8Bytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public WorkflowCommandDescriptor Descriptor { get; } = new(Id, Version,
        "Resolve exact revision-bound Books workflow context from SQLite.",
        WorkflowContract.EmptyObject, WorkflowContract.EmptyObject, ["book.read"],
        WorkflowReplayPolicy.Idempotent);

    public ContextProviderDescriptor Provider { get; } = new(Id, Version,
        "Resolve exact revision-bound Books workflow context from SQLite.",
        [ReferenceKind], ContextProviderContract.MaximumReferences, MaximumResultUtf8Bytes);

    public Task<WorkflowCommandResult> ExecuteAsync(WorkflowCommandContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var request = BooksChapterWorkflow.Read<ContextProviderRequest>(context.Arguments);
            var locators = request.References.Select(reference =>
                (Reference: reference, Locator: ParseLocator(reference.SourceId))).ToArray();
            if (locators.Length == 0)
                throw new BookWorkflowConflictException("The Books context request has no exact source locators.");
            var first = locators[0].Locator;
            if (locators.Any(item => item.Locator.BookId != first.BookId ||
                                     item.Locator.ChapterId != first.ChapterId ||
                                     item.Locator.MaximumUtf8Bytes != first.MaximumUtf8Bytes))
                throw new BookWorkflowConflictException("Books context locators do not identify one exact chapter binding.");

            var recordIds = locators.Select(item => item.Locator.SourceId)
                .Where(IsSelectedRecordId).Order(StringComparer.Ordinal).ToArray();
            var binding = library.PrepareWorkflowContext(first.BookId, first.ChapterId,
                recordIds, first.MaximumUtf8Bytes);
            if (binding.Sources.Count != locators.Length)
                throw new BookWorkflowConflictException("The prepared Books context source set changed before inference.");

            var sources = new ContextProviderSource[locators.Length];
            for (var index = 0; index < locators.Length; index++)
            {
                var (reference, locator) = locators[index];
                var source = binding.Sources[index];
                if (reference.Id != source.Id || locator.SourceId != source.Id ||
                    reference.Kind != ReferenceKind || reference.Requirement != ContextRequirement.Required ||
                    reference.Priority != index || !reference.BeforeCurrentInput ||
                    reference.ExpectedRevision != source.Revision)
                    throw new BookWorkflowConflictException("The prepared Books context identity or revision changed before inference.");
                sources[index] = new(source.Id, ReferenceKind, source.Revision ?? 0,
                    ContextRequirement.Required,
                    [new ModelInputMessage("user", [new TextContentPart(SourceText(source))])],
                    Priority: index, BeforeCurrentInput: true);
            }
            return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Succeeded,
                BooksChapterWorkflow.Element(new ContextProviderResolution(Id, Version, sources)),
                ProviderReceiptId: context.EffectId));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
        {
            return Task.FromResult(new WorkflowCommandResult(WorkflowEffectState.Failed,
                BooksChapterWorkflow.Element(new { failureKind = "stale-preparation" }),
                Error: error.Message));
        }
    }

    public Task<WorkflowCommandResult> ReconcileAsync(WorkflowCommandContext context,
        CancellationToken cancellationToken) => ExecuteAsync(context, cancellationToken);

    internal static ContextProviderRequest Request(BookWorkflowContextBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var references = binding.Sources.Select((source, index) => new ContextProviderReference(
            source.Id, ReferenceKind, Locator(binding, source.Id), source.Revision,
            ContextRequirement.Required, index, BeforeCurrentInput: true)).ToArray();
        var contextRevision = binding.Sources.Single(source => source.Id == "chapter").Revision ?? 0;
        return new(Id, Version, references, MaximumResultUtf8Bytes, contextRevision);
    }

    internal static void ValidateWindow(BookWorkflowContextBinding binding, ContextWindow window)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(window);
        var expectedRevision = binding.Sources.Single(source => source.Id == "chapter").Revision ?? 0;
        if (window.Revision != expectedRevision || window.ExclusionRevision != 0 ||
            window.Contributions.Count != binding.Sources.Count)
            throw new BookWorkflowConflictException("The resolved Books context window no longer matches its prepared binding.");
        for (var index = 0; index < binding.Sources.Count; index++)
        {
            var expected = binding.Sources[index];
            var actual = window.Contributions[index];
            if (actual.Id != expected.Id || actual.Owner != Id || actual.Category != ReferenceKind ||
                actual.SourceRevision != (expected.Revision ?? 0) ||
                actual.Requirement != ContextRequirement.Required || actual.Priority != index ||
                !actual.BeforeCurrentInput || !actual.Complete || string.IsNullOrWhiteSpace(actual.ExactReadHandle) ||
                actual.Messages.Count != 1 || actual.Messages[0].Role != "user" ||
                actual.Messages[0].Content.Count != 1 ||
                actual.Messages[0].Content[0] is not TextContentPart text ||
                text.Text != SourceText(expected))
                throw new BookWorkflowConflictException("The resolved Books context source changed before inference.");
        }
    }

    private static string SourceText(BookWorkflowContextSource source) =>
        $"Exact Books context source '{source.Id}':\n{source.Content}";

    private static string Locator(BookWorkflowContextBinding binding, string sourceId) => string.Join('/',
        "books-context:v1", Token(binding.BookId),
        binding.ChapterId.ToString(CultureInfo.InvariantCulture),
        binding.MaximumUtf8Bytes.ToString(CultureInfo.InvariantCulture), Token(sourceId));

    private static SourceLocator ParseLocator(string value)
    {
        var parts = value.Split('/');
        if (parts.Length != 5 || parts[0] != "books-context:v1" ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var chapterId) || chapterId < 1 ||
            !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var maximumUtf8Bytes) ||
            maximumUtf8Bytes is < 1024 or > 24576)
            throw new FormatException("A Books context locator is invalid.");
        var locator = new SourceLocator(Untoken(parts[1]), chapterId, maximumUtf8Bytes, Untoken(parts[4]));
        var canonical = string.Join('/', "books-context:v1", Token(locator.BookId),
            chapterId.ToString(CultureInfo.InvariantCulture), maximumUtf8Bytes.ToString(CultureInfo.InvariantCulture),
            Token(locator.SourceId));
        if (canonical != value)
            throw new FormatException("A Books context locator is not canonical.");
        return locator;
    }

    private static bool IsSelectedRecordId(string id)
    {
        if (id.EndsWith("/sections", StringComparison.Ordinal)) return false;
        var parts = id.Split(':');
        return parts.Length == 2 && parts[0] is "entity" or "section" or "plot" or "timeline" or "lexicon" &&
               long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0;
    }

    private static string Token(string value) => Convert.ToBase64String(StrictUtf8.GetBytes(value))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Untoken(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return StrictUtf8.GetString(Convert.FromBase64String(padded));
    }

    private sealed record SourceLocator(string BookId, long ChapterId, int MaximumUtf8Bytes, string SourceId);
}
