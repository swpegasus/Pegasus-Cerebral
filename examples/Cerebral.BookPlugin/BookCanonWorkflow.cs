using System.Text.Json;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Cerebral.Desktop.Plugins;

namespace Cerebral.BookPlugin;

public sealed partial class BookPlugin
{
    internal static DesktopWorkflowSubmission CreateCanonSubmission(DesktopConversationBinding binding,
        string requestId, BookCanonSectionSnapshot section, CanonReplacement replacement) =>
        new(binding, requestId,
            $"Review a proposed canon change to “{section.Title}”.",
            "Pegasus Books staged one revision-bound section replacement. The shared Work question is the only accept or reject authority; this private context does not approve the patch.")
        {
            Target = new("pegasus.books:canon.decide", "1.0.0", JsonSerializer.SerializeToElement(new
            {
                bookId = section.BookId,
                targetSectionId = section.SectionId,
                expectedTargetRevision = section.Revision,
                proposalTitle = replacement.ProposalTitle,
                replacementTitle = replacement.ReplacementTitle,
                replacementBody = replacement.ReplacementBody
            }), 12)
        };

    private Task ProposeCanonReplacementAsync(BookSummary book, BookEntry entry)
    {
        if (ParseSectionId(entry.Id) is not { } sectionId)
        {
            if (!disposed) host?.ReportStatus("The selected Book Bible item is not a canonical section.");
            return Task.CompletedTask;
        }
        return LaunchBookWorkflowAsync(BookWorkflowKind.Canon, book.Id, sectionId, async context =>
        {
            var section = await ReadUiAsync<BookCanonSectionSnapshot>(context, "books.canon.section.read",
                new { bookId = book.Id, sectionId });
            if (section.BookId != book.Id || section.SectionId != sectionId || section.Status != "canon")
                throw new InvalidDataException("The Books service returned a different or non-canonical section.");
            RequireCurrentUi(context);
            var replacement = CanonReplacementDialog.Ask(Window.GetWindow(books), section);
            if (replacement is null) return null;
            RequireCurrentUi(context);
            return CreateCanonSubmission(context.Binding, Guid.NewGuid().ToString("N"), section, replacement);
        });
    }

    private static long? ParseSectionId(string value) => value.StartsWith("section:", StringComparison.Ordinal) &&
        long.TryParse(value.AsSpan("section:".Length), out var id) && id > 0 ? id : null;

    internal sealed record BookCanonSectionSnapshot(string BookId, long SectionId, long Revision,
        string Title, string Body, string Status);
    internal sealed record CanonReplacement(string ProposalTitle, string ReplacementTitle, string ReplacementBody);

    private sealed class CanonReplacementDialog : Window
    {
        private readonly TextBox proposalTitle = new() { MinWidth = 430 };
        private readonly TextBox replacementTitle = new() { MinWidth = 430 };
        private readonly TextBox replacementBody = new()
        {
            MinWidth = 430, MinHeight = 220, MaxHeight = 480, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        private CanonReplacement? choice;

        private CanonReplacementDialog(BookCanonSectionSnapshot section)
        {
            Title = "Propose Book Bible change";
            Width = 620; Height = 560; MinWidth = 500; MinHeight = 430;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            proposalTitle.Text = "Revise " + section.Title;
            replacementTitle.Text = section.Title;
            replacementBody.Text = section.Body;
            AutomationProperties.SetAutomationId(proposalTitle, "PegasusBooks.CanonProposalTitle");
            AutomationProperties.SetAutomationId(replacementTitle, "PegasusBooks.CanonReplacementTitle");
            AutomationProperties.SetAutomationId(replacementBody, "PegasusBooks.CanonReplacementBody");

            var root = new DockPanel { Margin = new Thickness(16) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var submit = new Button { Content = "Send for author decision", Padding = new Thickness(10, 6, 10, 6), IsDefault = true };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            AutomationProperties.SetAutomationId(submit, "PegasusBooks.SubmitCanonProposal");
            submit.Click += (_, _) =>
            {
                var proposed = Normalize(proposalTitle.Text, 160);
                var title = Normalize(replacementTitle.Text, 200);
                var body = Normalize(replacementBody.Text, 16_000);
                if (proposed.Length == 0 || title.Length == 0 || body.Length == 0)
                {
                    MessageBox.Show(this, "Proposal, replacement title, and replacement body are required.", Title,
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                if (title == section.Title && body == section.Body)
                {
                    MessageBox.Show(this, "Change the title or body before sending this proposal.", Title,
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                choice = new(proposed, title, body); DialogResult = true;
            };
            actions.Children.Add(submit); actions.Children.Add(cancel);
            DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);

            var fields = new StackPanel();
            fields.Children.Add(new TextBlock { Text = "Prepare a revision-bound replacement. The author accepts or rejects it in the shared Work form.", TextWrapping = TextWrapping.Wrap, Opacity = .75, Margin = new Thickness(0, 0, 0, 12) });
            AddField(fields, "Proposal", proposalTitle);
            AddField(fields, "Replacement title", replacementTitle);
            AddField(fields, "Replacement body", replacementBody);
            root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = root;
        }

        public static CanonReplacement? Ask(Window? owner, BookCanonSectionSnapshot section)
        {
            var dialog = new CanonReplacementDialog(section) { Owner = owner };
            return dialog.ShowDialog() == true ? dialog.choice : null;
        }

        private static void AddField(Panel root, string label, Control control)
        {
            root.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 4) });
            control.Margin = new Thickness(0, 0, 0, 10); root.Children.Add(control);
        }

        private static string Normalize(string value, int maximum)
        {
            var cleaned = new string((value ?? "").Where(c => c is '\n' or '\r' or '\t' || !char.IsControl(c)).ToArray()).Trim();
            return cleaned.Length <= maximum ? cleaned : cleaned[..maximum];
        }
    }
}
