using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Desktop.Plugins;

namespace Cerebral.BookPlugin;

/// <summary>Deterministic package check used by the desktop plugin harness; it opens no window or service.</summary>
public static class BookPluginDiagnostics
{
    public static string RunDeterministicChecks(string unusedDataDirectory)
    {
        var plugin = new BookPlugin();
        var writer = plugin.AgentTemplates.Single(x => x.Id == "book-development");
        var auditor = plugin.AgentTemplates.Single(x => x.Id == "book-chapter-auditor");
        var profileSettings = writer.PluginSettings["pegasus.books"];
        var checks = 0;
        Ensure(writer.RequiredCapabilities.Contains("book.read") && writer.RequiredCapabilities.Contains("book.story.write") &&
               writer.RequiredCapabilities.Contains("book.chapter.write") && writer.RequiredCapabilities.Contains("book.chapter.audit") && writer.RequiredCapabilities.Contains("book.export")); checks++;
        Ensure(writer.RequiredTools.Contains("book.chapter.plan") && writer.RequiredTools.Contains("book.chapter.append") &&
               writer.RequiredTools.Contains("book.chapter.revise") && writer.RequiredTools.Contains("book.manuscript.status") &&
               writer.RequiredTools.Contains("book.production.status") && writer.RequiredTools.Contains("book.production.plan") &&
               writer.RequiredTools.Contains("book.production.draft") && writer.RequiredTools.Contains("book.audience.status") &&
               writer.RequiredTools.Contains("book.audience.configure") && writer.RequiredTools.Contains("book.audience.readability") &&
               writer.RequiredTools.Contains("book.export.prepare") && writer.RequiredTools.Contains("book.export")); checks++;
        Ensure(auditor.RequiredCapabilities.Contains("book.chapter.audit") && auditor.RequiredCapabilities.Contains("book.export") &&
               auditor.RequiredTools.Contains("book.chapter.merge") && auditor.RequiredTools.Contains("book.chapter.audit.resolve") &&
               auditor.RequiredTools.Contains("book.chapter.similarity") && auditor.RequiredTools.Contains("book.chapter.review.complete") &&
               auditor.RequiredTools.Contains("book.production.status") && auditor.RequiredTools.Contains("book.audience.status") &&
               auditor.RequiredTools.Contains("book.audience.readability") && auditor.RequiredTools.Contains("book.export.prepare") &&
               auditor.Instructions.Contains("whole chapter", StringComparison.OrdinalIgnoreCase)); checks++;
        Ensure(profileSettings.GetProperty("personalityContextTargetBytes").GetInt32() == 2048 &&
               profileSettings.GetProperty("situationalContextTargetBytes").GetInt32() == 16384); checks++;
        Ensure(plugin.Panels.Single().Id == "books" && plugin.ConfigurationPanels.Single().Id == "books-settings" &&
               plugin.ComposerActions.Single().Id == "workspace.start-book"); checks++;
        Ensure(!typeof(IDesktopInputModePlugin).IsAssignableFrom(plugin.GetType())); checks++;
        var staleWriter = new JsonObject
        {
            ["id"] = "existing-writer",
            ["name"] = writer.Name,
            ["purpose"] = "Custom purpose",
            ["instructions"] = "Keep this user-authored specialization.",
            ["role"] = "helper",
            ["followsModelBudgets"] = false,
            ["maxSteps"] = 2,
            ["maxSeconds"] = 30,
            ["allowedTools"] = new JsonArray("custom.tool"),
            ["capabilities"] = new JsonArray("custom.capability"),
            ["pluginSettings"] = new JsonObject()
        };
        Ensure(BookPlugin.ApplyBookTemplate(staleWriter, writer) &&
               staleWriter["instructions"]!.GetValue<string>().StartsWith("Keep this user-authored specialization.", StringComparison.Ordinal) &&
               staleWriter["followsModelBudgets"]!.GetValue<bool>() &&
               staleWriter["instructions"]!.GetValue<string>().Contains("Pegasus Books module boundary:", StringComparison.Ordinal) &&
               staleWriter["allowedTools"]!.AsArray().Any(x => x?.GetValue<string>() == "custom.tool") &&
               writer.RequiredTools.All(required => staleWriter["allowedTools"]!.AsArray().Any(x => x?.GetValue<string>() == required)) &&
               staleWriter["capabilities"]!.AsArray().Any(x => x?.GetValue<string>() == "custom.capability") &&
               !staleWriter["capabilities"]!.AsArray().Any(x => x?.GetValue<string>() == "book.chapter.audit") &&
               staleWriter["pluginSettings"]!["pegasus.books"]!["profileContractVersion"]!.GetValue<int>() == 1); checks++;
        Ensure(BookChapterContextPicker.IsSelectable("entity:3", "canon") &&
               BookChapterContextPicker.IsSelectable("section:4", "canon") &&
               BookChapterContextPicker.IsSelectable("lexicon:5", "active") &&
               !BookChapterContextPicker.IsSelectable("entity:3", "draft") &&
               !BookChapterContextPicker.IsSelectable("proposal:6", "pending") &&
               !BookChapterContextPicker.IsSelectable("section:0", "canon")); checks++;
        var canonSubmission = BookPlugin.CreateCanonSubmission(new DesktopConversationBinding("fixture", null), "canon-request",
            new BookPlugin.BookCanonSectionSnapshot("book", 7, 3, "Current title", "Current body", "canon"),
            new BookPlugin.CanonReplacement("Improve the established fact", "Replacement title", "Replacement body"));
        Ensure(canonSubmission.Target is { DefinitionId: "pegasus.books:canon.decide", DefinitionVersion: "1.0.0", StepLimit: 12 } &&
               canonSubmission.Target.Input.GetProperty("bookId").GetString() == "book" &&
               canonSubmission.Target.Input.GetProperty("targetSectionId").GetInt64() == 7 &&
               canonSubmission.Target.Input.GetProperty("expectedTargetRevision").GetInt64() == 3 &&
               canonSubmission.Target.Input.GetProperty("replacementBody").GetString() == "Replacement body" &&
               !canonSubmission.Target.Input.TryGetProperty("approved", out _) &&
               !canonSubmission.Target.Input.TryGetProperty("decision", out _)); checks++;
        plugin.Dispose();
        return JsonSerializer.Serialize(new { success = true, checks, serviceBacked = true,
            agentTemplateCount = plugin.AgentTemplates.Count, toolCount = writer.RequiredTools.Count + auditor.RequiredTools.Count });
    }

    private static void Ensure(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Pegasus Books desktop package check failed.");
    }
}
