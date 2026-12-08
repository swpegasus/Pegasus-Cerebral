using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Cerebral.BookPlugin;

internal sealed record BookChapterContextChoice(string Id, string Title, string Kind, bool IncludesSections)
{
    public string Label => $"{Title} · {Kind}" + (IncludesSections ? " · all canon sections" : "");
}

/// <summary>Book-owned selection of exact existing references; IDs never need to be typed by the author.</summary>
internal static class BookChapterContextPicker
{
    internal static bool IsSelectable(string id, string status)
    {
        var parts = id.Split(':');
        if (parts.Length != 2 || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            return false;
        return parts[0] switch
        {
            "entity" or "section" or "timeline" => status == "canon",
            "lexicon" => status == "active",
            "plot" => true,
            _ => false
        };
    }

    internal static string[]? Choose(Window? owner, string chapterTitle, IReadOnlyList<BookChapterContextChoice> choices)
    {
        if (choices.Count == 0) return [];
        // A detached plugin surface has nowhere safe to own a modal window. This is also the
        // deterministic host used by package diagnostics. Continue with the reversible default;
        // the chapter plan, audience, story beats and saved endings are still loaded by Books.
        if (owner is null) return [];
        if (choices.Count > 4096 || choices.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != choices.Count)
            throw new InvalidOperationException("The Bible reference list exceeds its bounded selection contract. Inspect the book before drafting.");
        var list = new ListBox
        {
            ItemsSource = choices.OrderBy(x => x.Kind, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            SelectionMode = SelectionMode.Multiple, DisplayMemberPath = nameof(BookChapterContextChoice.Label), MinHeight = 100
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetAutomationId(list, "PegasusBooks.ChapterContextRecords");
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            Text = "Choose up to 16 character, personality, world or plot references for this chapter. Click a name to select it. " +
                "A whole character includes all its canon sections; individual sections give narrower situational context. " +
                "The chapter plan, audience, story beats and saved endings are loaded automatically. Unselected references are not automatically included." };
        var count = new TextBlock { Text = "0 references selected", Margin = new Thickness(0, 8, 0, 8) };
        var start = new Button { Content = "Write chapter", Padding = new Thickness(12, 6, 12, 6), IsDefault = true };
        AutomationProperties.SetAutomationId(start, "PegasusBooks.ConfirmChapterContext");
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(start); actions.Children.Add(cancel);
        var bottom = new StackPanel(); bottom.Children.Add(count); bottom.Children.Add(actions);
        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(info, Dock.Top); root.Children.Add(info);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom); root.Children.Add(list);
        var window = new Window { Title = "Chapter references · " + chapterTitle, Content = root, Width = 600, Height = 480,
            MinWidth = 420, MinHeight = 300, WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner };
        if (owner is not null) window.Owner = owner;
        string[]? selected = null;
        list.SelectionChanged += (_, _) =>
        {
            count.Text = $"{list.SelectedItems.Count} / 16 references selected";
            start.IsEnabled = list.SelectedItems.Count <= 16;
        };
        start.Click += (_, _) =>
        {
            if (list.SelectedItems.Count > 16) return;
            selected = list.SelectedItems.Cast<BookChapterContextChoice>().Select(x => x.Id).Order(StringComparer.Ordinal).ToArray();
            window.DialogResult = true;
        };
        window.ShowDialog();
        return selected;
    }
}
