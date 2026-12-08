using System.IO;
using System.Text.Json;
using Cerebral.Desktop.Plugins;

namespace Cerebral.BookPlugin;

public sealed partial class BookPlugin
{
    private Task WriteChapterWorkflowAsync(BookSummary book, long chapterId, string title) =>
        LaunchBookWorkflowAsync(BookWorkflowKind.Chapter, book.Id, chapterId, async context =>
        {
            var inspection = await ReadUiAsync<BookInspection>(context, "books.inspect", new { bookId = book.Id });
            if (inspection.Book.Id != book.Id) throw new InvalidDataException("The Bible inspection returned a different book.");
            var choices = inspection.Entries.Where(entry => BookChapterContextPicker.IsSelectable(entry.Id, entry.Status))
                .Select(entry => new BookChapterContextChoice(entry.Id, entry.Title, entry.Kind,
                    entry.Id.StartsWith("entity:", StringComparison.Ordinal))).ToArray();
            RequireCurrentUi(context);
            var recordIds = BookChapterContextPicker.Choose(System.Windows.Window.GetWindow(books), title, choices);
            if (recordIds is null) return null;
            RequireCurrentUi(context);
            return new DesktopWorkflowSubmission(context.Binding, Guid.NewGuid().ToString("N"),
                $"Write or continue chapter “{title}” in “{book.Title}”.",
                "Continue the selected chapter from its saved Book Bible plan and manuscript. Preserve accepted canon and audience settings. " +
                "The Books workflow owns drafting, SQL persistence and review; return its measured outcome without exporting or copying prose into Chat.")
            {
                Target = new("pegasus.books:chapter.write", "1.3.6",
                    JsonSerializer.SerializeToElement(new { bookId = book.Id, chapterId, recordIds, maximumPassages = 12 }), 128)
            };
        });
}
