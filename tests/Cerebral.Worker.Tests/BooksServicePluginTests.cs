using System.Text.Json;
using Cerebral.Books;
using Cerebral.Contracts;
using Cerebral.Contracts.Routing;
using Cerebral.Core;
using Cerebral.Contracts.Workflows;
using Cerebral.Engine.Workflows;
using Cerebral.Tools;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

// Local optional Books tests; excluded from a no-Books source publication.
public static partial class ServicePluginTests
{
    private static async Task RunBooksAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "cerebral-service-plugin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); }
        try
        {
            using var plugin = new BooksServicePlugin();
            var host = new FixtureHost(root, FindBookPackageDirectory());
            plugin.Initialize(host);
            Check(plugin.ToolExtensions.SelectMany(x => x.Tools).Select(x => x.Name).SequenceEqual(
                     ["book.list", "book.inspect", "book.audience.status", "book.audience.readability", "book.audience.configure", "book.manuscript.status", "book.production.status", "book.production.outline", "book.story.status", "book.story.outline", "book.story.beats", "book.story.beat.assign", "book.story.plan", "book.production.plan", "book.production.revise-plan", "book.production.rebalance", "book.production.draft", "book.production.review", "book.context", "book.lexicon.list", "book.lexicon.upsert", "book.entity.create", "book.entity.section.upsert", "book.propose", "book.manuscript.audit",
                     "book.chapter.plan", "book.chapter.status", "book.chapter.context", "book.chapter.read", "book.chapter.summary", "book.chapter.audits", "book.chapter.draft", "book.chapter.scene.complete", "book.chapter.rewrite", "book.chapter.copyedit", "book.chapter.rebuild.begin", "book.chapter.rebuild.cancel",
                     "book.chapter.append", "book.chapter.review.assess", "book.chapter.audit", "book.chapter.similarity", "book.chapter.review.complete", "book.chapter.audit.resolve", "book.chapter.revise", "book.chapter.merge", "book.export.prepare", "book.export",
                     "book.reference.list", "book.reference.search", "book.reference.templates", "book.reference.read"]) &&
                  plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.references.import") &&
                   plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.production.configure") &&
                    plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.audience.configure") &&
                    plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.audience.readability") &&
                    plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.story.status") &&
                    plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.story.beats") &&
                    plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.story.beat.assign") &&
                   plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.lexicon.upsert") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.production.retarget-current") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.production.rebalance") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.production.trim-unwritten-tail") &&
                      plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.chapter.scene.complete") &&
                      plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.chapter.summary") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.chapter.rebuild.begin") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.manuscript.audit") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.export.exact") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.chapter.export.exact") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.canon.section.read") &&
                     plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.production.outline") &&
                    plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.production.revise-plan") &&
                    plugin.CommandExtensions.SelectMany(x => x.Operations).Contains("books.story.outline"),
                "a service plugin contributes its own typed agent tools and owner commands");

            var commands = plugin.CommandExtensions.Single();
            async Task<BookSceneCompletionReceipt> CompleteScene(string bookId, long chapterId, long sceneId, string reason)
            {
                var completed = (BookSceneCompletionReceipt)(await commands.ExecuteAsync("books.chapter.scene.complete",
                    CerebralJson.Element(new { bookId, chapterId, sceneId, reason }), default))!;
                Check(completed.ChapterId == chapterId && completed.SceneId == sceneId && completed.WrittenWords >= 100,
                    "an explicit fixture decision completes the intended durable scene after its natural ending");
                return completed;
            }
            var installedReferences = (IReadOnlyList<StoryReferenceLibrarySummary>)(await commands.ExecuteAsync(
                "books.references.list", CerebralJson.Element(new { }), default))!;
            Check(installedReferences.Count == 1 && installedReferences[0].ModuleCount == 44 &&
                  !Directory.EnumerateFiles(root, "BookBible.db", SearchOption.AllDirectories).Any(),
                "the Books module installs its reusable 44-module story library separately from book canon");

            var booksBeforeRejectedCreate = ((IReadOnlyList<BookSummary>)(await commands.ExecuteAsync(
                "books.list", CerebralJson.Element(new { }), default))!).Count;
            string? rejectedCreateError = null;
            try
            {
                await commands.ExecuteAsync("books.create", CerebralJson.Element(new
                {
                    title = "Rejected Audience Fixture", minimumReaderAge = 13, maximumReaderAge = 17,
                    readingComplexity = "accessible", vocabularyComplexity = 2, sentenceComplexity = 2,
                    dialogueRichness = 5, descriptiveRichness = 5, conceptualDepth = 4,
                    contentMaturity = "teen", violence = "moderate", profanity = "mild",
                    sexualContent = "implied", fright = "intense"
                }), default);
            }
            catch (ArgumentException ex) { rejectedCreateError = ex.Message; }
            var booksAfterRejectedCreate = ((IReadOnlyList<BookSummary>)(await commands.ExecuteAsync(
                "books.list", CerebralJson.Element(new { }), default))!).Count;
            Check(rejectedCreateError?.Contains("violence level", StringComparison.OrdinalIgnoreCase) == true &&
                  booksAfterRejectedCreate == booksBeforeRejectedCreate &&
                  !Directory.EnumerateFiles(root, "BookBible.db", SearchOption.AllDirectories).Any(),
                "an invalid audience profile is rejected before book creation leaves filesystem or database residue");

            var created = (BookSummary)(await commands.ExecuteAsync("books.create",
                CerebralJson.Element(new
                {
                    title = "Fixture Book", projectId = "fixture", projectPath = root,
                    minimumReaderAge = 9, maximumReaderAge = 12, readingComplexity = "accessible",
                    vocabularyComplexity = 2, sentenceComplexity = 2, dialogueRichness = 4,
                    descriptiveRichness = 5, conceptualDepth = 3, contentMaturity = "all-ages",
                    violence = "mild", profanity = "none", sexualContent = "none", fright = "mild",
                    guidance = "Keep invented objects concrete and explain consequences through action."
                }), default))!;
            var createdAudience = (BookAudienceProfile)(await commands.ExecuteAsync("books.audience.status",
                CerebralJson.Element(new { bookId = created.Id }), default))!;
            var createdInspection = (BookInspection)(await commands.ExecuteAsync("books.inspect",
                CerebralJson.Element(new { bookId = created.Id }), default))!;
            Check(File.Exists(created.DatabasePath) && created.DatabasePath.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                  host.Events.Single().Type == "books.updated" && createdAudience is
                  { Configured: true, MinimumReaderAge: 9, MaximumReaderAge: 12, DialogueRichness: 4, DescriptiveRichness: 5,
                    ContentMaturity: "all-ages", SexualContent: "none" } &&
                  createdInspection.Entries.Any(x => x.Kind == "audience" && x.Status == "configured"),
                "book creation atomically stores the author-selected comprehension, narrative-richness, and content profile");

            var profile = new AgentProfile
            {
                Id = "book-helper", Name = "Book helper", ModelId = "fixture",
                Capabilities = ["book.read", "book.propose", "book.reference.read", "book.story.write", "book.chapter.read", "book.chapter.write", "book.chapter.audit", "book.export"],
                AllowedTools = ["book.list", "book.inspect", "book.context", "book.propose", "book.story.status", "book.story.outline", "book.story.beats", "book.story.beat.assign", "book.story.plan", "book.lexicon.list", "book.lexicon.upsert", "book.entity.create", "book.entity.section.upsert", "book.reference.list",
                    "book.audience.status", "book.audience.readability", "book.audience.configure",
                    "book.reference.search", "book.reference.templates", "book.reference.read",
                     "book.manuscript.status", "book.manuscript.audit", "book.production.status", "book.production.outline", "book.production.plan", "book.production.revise-plan", "book.production.rebalance", "book.production.draft", "book.production.review", "book.chapter.plan", "book.chapter.status", "book.chapter.context", "book.chapter.read", "book.chapter.summary", "book.chapter.audits", "book.chapter.draft", "book.chapter.scene.complete", "book.chapter.rewrite", "book.chapter.copyedit", "book.chapter.rebuild.begin", "book.chapter.rebuild.cancel",
                    "book.chapter.append", "book.chapter.review.assess", "book.chapter.audit", "book.chapter.similarity", "book.chapter.review.complete", "book.chapter.audit.resolve", "book.chapter.revise", "book.chapter.merge", "book.export.prepare", "book.export"]
            };
            profile.PluginSettings["pegasus.books"] = CerebralJson.Element(new
            {
                personalityContextTargetBytes = 2048,
                situationalContextTargetBytes = 16384
            });
            await using var dispatcher = new ToolDispatcher(() => new HostSettings(), plugin.ToolExtensions);
            var execution = new ToolExecutionContext(profile, "fixture-session", "fixture-job");
            var audienceContext = await dispatcher.ExecuteAsync(new("book.context", CerebralJson.Element(new
            {
                bookId = created.Id, focus = "Explain the brass navigation key during a tense conversation.", lane = "situation"
            })), execution, default);
            Check(audienceContext.Success && audienceContext.Content.Contains("dialogue richness 4/5", StringComparison.Ordinal) &&
                  audienceContext.Content.Contains("descriptive and sensory richness", StringComparison.Ordinal) &&
                  audienceContext.Content.Contains("sexual content none", StringComparison.Ordinal),
                "bounded Book Bible context automatically carries independent comprehension, richness, and maturity guidance");
            async Task<ToolResult> DesignStory(string bookId, string jobId) => await dispatcher.ExecuteAsync(new("book.story.plan", CerebralJson.Element(new
            {
                bookId,
                premise = "A navigator must cross a deceptive harbor and decide which inherited warning deserves trust.",
                genre = "speculative adventure",
                tone = "wry, tense, and humane",
                themes = new[] { "trust versus inherited fear", "chosen responsibility" },
                endingDirection = "The navigator earns a truthful route by accepting responsibility for the choice.",
                arcs = new[]
                {
                    new
                    {
                        title = "The truthful route", kind = "main", sequence = 1.0,
                        summary = "Warnings, choices, reversals, and earned knowledge lead to a responsible crossing.",
                        beats = new[]
                        {
                            new { title = "Warning", kind = "setup", sequence = 1.0, intensity = 25, chapterHint = 1, summary = "An inherited warning complicates the apparent safe route." },
                            new { title = "False safety", kind = "reversal", sequence = 2.0, intensity = 65, chapterHint = 1, summary = "The safe route proves aligned with the deeper danger." },
                            new { title = "Chosen passage", kind = "resolution", sequence = 3.0, intensity = 80, chapterHint = 2, summary = "The navigator chooses and owns a truthful crossing." }
                        }
                    }
                }
            })), new ToolExecutionContext(profile, "story-session", jobId), default);
            var listed = await dispatcher.ListAsync(profile, default);
            Check(listed.Select(x => x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(profile.AllowedTools),
                "the generic dispatcher discovers plugin tools only through normal grants");
            Check(listed.Where(x => x.Name is "book.chapter.append" or "book.chapter.review.assess" or "book.chapter.revise" or "book.chapter.merge")
                    .All(x => !x.ModelVisible),
                "service-owned manuscript sinks remain available to validated workflows without entering model action schemas");
            Check(listed.Single(x => x.Name == "book.chapter.draft").PrerequisiteTools.SequenceEqual(
                     ["book.inspect", "book.chapter.plan", "book.chapter.status", "book.chapter.context"]) &&
                    listed.Single(x => x.Name == "book.chapter.draft").ActivationTools.SequenceEqual(
                      ["book.chapter.context"]) &&
                   listed.Single(x => x.Name == "book.chapter.audit.resolve").PrerequisiteTools.SequenceEqual(
                     ["book.chapter.audits", "book.chapter.read", "book.chapter.similarity"]) &&
                   listed.Single(x => x.Name == "book.chapter.audit.resolve").ActivationTools.SequenceEqual(
                     ["book.chapter.similarity"]) &&
                    listed.Single(x => x.Name == "book.chapter.read").ActivationTools.Contains("book.chapter.audits") &&
                      listed.Single(x => x.Name == "book.chapter.audits").ActivationTools.Count == 0 &&
                     listed.Single(x => x.Name == "book.chapter.rewrite").ActivationTools.SequenceEqual(["book.chapter.read"]) &&
                     listed.Single(x => x.Name == "book.chapter.rewrite").InputSchema.GetProperty("required").EnumerateArray().Any(x => x.GetString() == "auditId") &&
                     listed.Single(x => x.Name == "book.chapter.rewrite").SingleUsePerAssignment &&
                    listed.Single(x => x.Name == "book.chapter.status").ActivationTools.Contains("book.production.status") &&
                     listed.Single(x => x.Name == "book.chapter.scene.complete").ActivationTools.SequenceEqual(["book.chapter.draft"]) &&
                     listed.Single(x => x.Name == "book.production.revise-plan").PrerequisiteTools.SequenceEqual(["book.production.outline", "book.story.outline"]) &&
                      listed.Single(x => x.Name == "book.production.revise-plan").ActivationTools.SequenceEqual(["book.production.outline"]) &&
                      listed.Single(x => x.Name == "book.production.rebalance").ActivationTools.SequenceEqual(["book.production.outline"]) &&
                   listed.Single(x => x.Name == "book.chapter.similarity").ActivationTools.SequenceEqual(["book.chapter.read"]) &&
                    listed.Single(x => x.Name == "book.production.review").ActivationTools.SequenceEqual(["book.production.status"]) &&
                    listed.Single(x => x.Name == "book.chapter.review.assess").ActivationTools.SequenceEqual(["book.production.review"]) &&
                    listed.Single(x => x.Name == "book.chapter.append").ActivationTools.SequenceEqual(["book.chapter.draft"]) &&
                   listed.Single(x => x.Name == "book.chapter.revise").ActivationTools.SequenceEqual(["book.chapter.rewrite"]) &&
                   listed.Single(x => x.Name == "book.chapter.merge").ActivationTools.SequenceEqual(["book.chapter.rewrite"]),
                "the Books module declares its opaque-ID drafting workflow through the generic plugin tool contract");
            var repairedAuditRouting = AgentPrompt.SelectTools(
                "Reread the repaired passage, list audits, rerun similarity, and resolve the exact repaired audit.", listed,
                maxTools: AgentPrompt.MaxRoutedTools,
                successfulToolNames: ["book.production.status", "book.chapter.status", "book.chapter.audits", "book.chapter.read", "book.chapter.similarity"]);
            Check(repairedAuditRouting.Any(x => x.Name == "book.chapter.audit.resolve"),
                "listing the current audit keeps independently verified resolution inside the bounded plugin action catalog: " +
                string.Join(", ", repairedAuditRouting.Select(x => x.Name)));
            var productionBook = (BookSummary)(await commands.ExecuteAsync("books.create",
                CerebralJson.Element(new { title = "Production Tool Fixture", projectId = "production-tool", projectPath = root }), default))!;
            var rejectedAudience = await dispatcher.ExecuteAsync(new("book.audience.configure", CerebralJson.Element(new
            {
                bookId = productionBook.Id, minimumReaderAge = 13, maximumReaderAge = 17,
                readingComplexity = "rich", vocabularyComplexity = 3, sentenceComplexity = 3,
                dialogueRichness = 5, descriptiveRichness = 5, conceptualDepth = 4,
                contentMaturity = "teen", violence = "intense", profanity = "mild",
                sexualContent = "explicit", fright = "intense"
            })), execution, default);
            var configuredAudience = await dispatcher.ExecuteAsync(new("book.audience.configure", CerebralJson.Element(new
            {
                bookId = productionBook.Id, minimumReaderAge = 13, maximumReaderAge = 17,
                readingComplexity = "rich", vocabularyComplexity = 3, sentenceComplexity = 3,
                dialogueRichness = 5, descriptiveRichness = 5, conceptualDepth = 4,
                contentMaturity = "teen", violence = "intense", profanity = "mild",
                sexualContent = "implied", fright = "intense",
                guidance = "Use layered dialogue and concrete sensory descriptions without obscuring cause and effect."
            })), execution, default);
            Check(!rejectedAudience.Success && rejectedAudience.Content.Contains("adult content profile", StringComparison.OrdinalIgnoreCase) &&
                  configuredAudience.Success,
                "an explicit adult boundary cannot be assigned to an under-18 reader profile, while independent rich-dialogue and descriptive targets remain configurable");
            var productionNeedsStory = (BookProductionStatus)(await commands.ExecuteAsync("books.production.configure",
                CerebralJson.Element(new { bookId = productionBook.Id, targetPages = 20, wordsPerPage = 250, chapterTargetWords = 5000 }), default))!;
            var productionStory = await DesignStory(productionBook.Id, "production-story-job");
            Check(productionNeedsStory.NextAction == "design-story" && productionStory.Success && productionStory.CompleteAssignment,
                "production designs this book's flexible story architecture before outlining chapters");
            var storyWindowResult = await dispatcher.ExecuteAsync(new("book.story.outline", CerebralJson.Element(new
            {
                bookId = productionBook.Id, startArc = 1, arcCount = 1, maxUtf8Bytes = 4096
            })), new ToolExecutionContext(profile, "story-window-session", "story-window-job"), default);
            var storyWindow = JsonSerializer.Deserialize<BookStoryOutlineWindow>(storyWindowResult.Content, CerebralJson.Options)!;
            Check(storyWindowResult.Success && storyWindow.ArcCount == 1 && storyWindow.ReturnedArcs == 1 &&
                  storyWindow.NextArc is null && storyWindow.Content.Contains("The truthful route", StringComparison.Ordinal),
                "a bounded story-architecture window retains the selected arc and exposes its continuation cursor");
            var beatMapResult = await dispatcher.ExecuteAsync(new("book.story.beats", CerebralJson.Element(new
            {
                bookId = productionBook.Id, plannedChapterGoal = 2
            })), new ToolExecutionContext(profile, "beat-map-session", "beat-map-job"), default);
            var initialBeatMap = JsonSerializer.Deserialize<BookStoryBeatMap>(beatMapResult.Content, CerebralJson.Options)!;
            var warningBeat = initialBeatMap.Beats.Single(x => x.BeatTitle == "Warning");
            var assignedBeatResult = await dispatcher.ExecuteAsync(new("book.story.beat.assign", CerebralJson.Element(new
            {
                bookId = productionBook.Id, beatId = warningBeat.BeatId, chapterNumber = 1, state = "planned",
                note = "Author-approved opening assignment for the deterministic fixture."
            })), new ToolExecutionContext(profile, "beat-assign-session", "beat-assign-job"), default);
            var assignedBeat = JsonSerializer.Deserialize<BookStoryBeatAssignment>(assignedBeatResult.Content, CerebralJson.Options)!;
            var planningAfterAssignment = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = productionBook.Id }), default))!;
            Check(beatMapResult.Success && initialBeatMap.Beats.Count == 3 && initialBeatMap.AssignedBeats == 0 &&
                  assignedBeatResult.Success && assignedBeat.ChapterNumber == 1 && assignedBeat.State == "planned" &&
                  planningAfterAssignment.PlanningContext!.StoryArchitecture.Contains($"beat:{warningBeat.BeatId}", StringComparison.Ordinal) &&
                  planningAfterAssignment.PlanningContext.StoryArchitecture.Contains("chapter 1", StringComparison.Ordinal),
                "story beats remain unassigned until an explicit decision and then enter planning context with durable chapter state");
            var productionPlanResult = await dispatcher.ExecuteAsync(new("book.production.plan", CerebralJson.Element(new
            {
                bookId = productionBook.Id, title = "Chapter 1: Derived Target",
                summary = "Establish the central conflict, force a consequential choice, and carry its result into the next planned chapter.",
                scenes = new[]
                {
                    new { title = "Setup", purpose = "Establish the concrete conflict and character objective." },
                    new { title = "Pressure", purpose = "Escalate resistance and force a meaningful choice." },
                    new { title = "Turn", purpose = "Resolve the local turn and carry consequences forward." }
                }
            })), execution, default);
            using var productionPlanDocument = JsonDocument.Parse(productionPlanResult.Content);
            var productionPlanReceipt = productionPlanDocument.RootElement;
            var persistedProductionPlanResult = await dispatcher.ExecuteAsync(new("book.chapter.status", CerebralJson.Element(new
            {
                bookId = productionBook.Id,
                chapterId = productionPlanReceipt.GetProperty("chapterId").GetInt64()
            })), new ToolExecutionContext(profile, "production-plan-read-session", "production-plan-read-job"), default);
            var persistedProductionPlan = JsonSerializer.Deserialize<BookChapterPlan>(persistedProductionPlanResult.Content, CerebralJson.Options)!;
            var firstPlannedBeatMap = JsonSerializer.Deserialize<BookStoryBeatMap>((await dispatcher.ExecuteAsync(
                new("book.story.beats", CerebralJson.Element(new { bookId = productionBook.Id, plannedChapterGoal = 2 })),
                new ToolExecutionContext(profile, "first-planned-beat-map-session", "first-planned-beat-map-job"), default)).Content,
                CerebralJson.Options)!;
            var falseSafetyBeat = firstPlannedBeatMap.Beats.Single(x => x.BeatTitle == "False safety");
            var warningAfterPlan = firstPlannedBeatMap.Beats.Single(x => x.BeatId == warningBeat.BeatId);
            Check(productionPlanResult.Success && productionPlanResult.CompleteAssignment &&
                   productionPlanReceipt.GetProperty("number").GetInt32() == 1 &&
                   productionPlanReceipt.GetProperty("title").GetString() == "Derived Target" &&
                   productionPlanResult.Content.Length < 1024 && persistedProductionPlanResult.Success && persistedProductionPlan.TargetWords == 5000 &&
                   persistedProductionPlan.Scenes.Sum(x => x.TargetWords) == 5000 &&
                   warningAfterPlan.ChapterId == persistedProductionPlan.ChapterId &&
                   falseSafetyBeat is { ChapterNumber: 1, ChapterId: not null, State: "planned" },
                "the production planning tool normalizes the title, persists the derived target, binds explicit story-beat decisions and hints, and returns one compact terminal receipt");
            _ = await commands.ExecuteAsync("books.production.configure",
                CerebralJson.Element(new { bookId = productionBook.Id, targetPages = 20, wordsPerPage = 250, chapterTargetWords = 3500 }), default);
            var retargeted = (BookChapterPlan)(await commands.ExecuteAsync("books.production.retarget-current",
                CerebralJson.Element(new { bookId = productionBook.Id }), default))!;
            Check(retargeted.TargetWords == 3500 && retargeted.Scenes.Sum(x => x.TargetWords) == 3500,
                "an explicit production retarget preserves the chapter while repairing an early plan to current settings");
            var secondOutlinePlan = await dispatcher.ExecuteAsync(new("book.production.plan", CerebralJson.Element(new
            {
                bookId = productionBook.Id, title = "Consequences",
                summary = "Carry the first chapter's choice through an immediate cost and a new direction.",
                scenes = new[]
                {
                    new { title = "Aftermath", purpose = "Carry the first chapter's choice into an immediate cost." },
                    new { title = "Reckoning", purpose = "Force the lead to interpret the cost against the planned story arc." },
                    new { title = "New bearing", purpose = "Choose the next direction and preserve forward continuity." }
                }
            })), new ToolExecutionContext(profile, "production-outline-session", "production-outline-job"), default);
            Check(secondOutlinePlan.Success, "production completes the expected chapter map before starting sequential prose");
            using var secondOutlineReceiptDocument = JsonDocument.Parse(secondOutlinePlan.Content);
            var secondOutlineChapterId = secondOutlineReceiptDocument.RootElement.GetProperty("chapterId").GetInt64();
            var completeOutline = await dispatcher.ExecuteAsync(new("book.production.outline", CerebralJson.Element(new
            {
                bookId = productionBook.Id, startChapter = 1, chapterCount = 1, maxUtf8Bytes = 4096
            })), new ToolExecutionContext(profile, "production-outline-review-session", "production-outline-review-job"), default);
            var outline = JsonSerializer.Deserialize<BookProductionOutline>(completeOutline.Content, CerebralJson.Options)!;
            var revisedOutlinePlan = await dispatcher.ExecuteAsync(new("book.production.revise-plan", CerebralJson.Element(new
            {
                bookId = productionBook.Id, chapterId = secondOutlineChapterId, title = "Chapter 2 - Consequences Repaired",
                summary = "Replace the repeated waypoint with a distinct consequence, escalation, and forward handoff.",
                scenes = new[]
                {
                    new { title = "New cost", purpose = "Expose a distinct consequence that was not resolved in the prior chapter." },
                    new { title = "Escalation", purpose = "Force a harder choice grounded in the complete outline and selected story architecture." },
                    new { title = "Forward handoff", purpose = "Resolve the local turn and establish the next chapter's different objective." }
                }
            })), new ToolExecutionContext(profile, "production-outline-repair-session", "production-outline-repair-job"), default);
            using var revisedOutlineReceiptDocument = JsonDocument.Parse(revisedOutlinePlan.Content);
            var revisedOutlineReceipt = revisedOutlineReceiptDocument.RootElement;
            var revisedOutlineStatus = JsonSerializer.Deserialize<BookChapterPlan>((await dispatcher.ExecuteAsync(new("book.chapter.status", CerebralJson.Element(new
            {
                bookId = productionBook.Id, chapterId = secondOutlineChapterId
            })), new ToolExecutionContext(profile, "production-outline-verify-session", "production-outline-verify-job"), default)).Content, CerebralJson.Options)!;
            Check(completeOutline.Success && outline.ChapterCount == 2 && outline.ReturnedChapters == 1 && outline.NextChapterNumber == 2 &&
                  outline.Content.Contains("Chapter 1 [chapterId:", StringComparison.Ordinal) && revisedOutlinePlan.Success && revisedOutlinePlan.CompleteAssignment &&
                  revisedOutlineReceipt.GetProperty("title").GetString() == "Consequences Repaired" &&
                  revisedOutlineStatus.Summary!.Contains("distinct consequence", StringComparison.Ordinal),
                "a bounded outline window exposes its continuation and can replace one unwritten repetitive waypoint");
            var secondProductionStep = await dispatcher.ExecuteAsync(new("book.production.draft", CerebralJson.Element(new
            {
                bookId = productionBook.Id
            })), execution, default);
            Check(!secondProductionStep.Success && secondProductionStep.Content.Contains("one bounded production action", StringComparison.OrdinalIgnoreCase),
                "one autonomous assignment cannot plan a chapter and continue drafting in the same run");
            var nearlyFilledScene = retargeted.Scenes[0];
            var seededProductionPassage = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = productionBook.Id, chapterId = retargeted.ChapterId, sceneId = nearlyFilledScene.Id,
                operationId = "production-remaining-fixture", content = Prose("remaining", nearlyFilledScene.TargetWords - 120)
            })), new ToolExecutionContext(profile, "production-seed-session", "production-seed-job"), default);
            Check(seededProductionPassage.Success, "the production fixture accepts a bounded partial scene before deriving the next installment");
            var readabilityResult = await dispatcher.ExecuteAsync(new("book.audience.readability", CerebralJson.Element(new
            {
                bookId = productionBook.Id, chapterId = retargeted.ChapterId
            })), new ToolExecutionContext(profile, "production-readability-session", "production-readability-job"), default);
            var readability = JsonSerializer.Deserialize<BookReadabilityReport>(readabilityResult.Content, CerebralJson.Options)!;
            Check(readabilityResult.Success && readability.Target.Configured && readability.Overall.Words > 100 &&
                  readability.Overall.Sentences > 0 && readability.Overall.EstimatedReadingAge > 0 &&
                  readability.Chapters.Single().ChapterId == retargeted.ChapterId && readability.EnglishApproximation,
                "readability analysis measures saved SQLite prose and labels its numeric comprehension estimate as advisory English evidence");
            var seededReceipt = JsonSerializer.Deserialize<BookChapterReceipt>(seededProductionPassage.Content, CerebralJson.Options)!;
            var fulfilledCurrentBeat = await dispatcher.ExecuteAsync(new("book.story.beat.assign", CerebralJson.Element(new
            {
                bookId = productionBook.Id, beatId = warningBeat.BeatId, chapterNumber = 1, state = "fulfilled",
                note = "The opening passage contains the inherited warning.", evidencePassageIds = new[] { seededReceipt.PassageId }
            })), new ToolExecutionContext(profile, "beat-fulfill-session", "beat-fulfill-job"), default);
            var fulfilledBeatContextResult = await dispatcher.ExecuteAsync(new("book.chapter.context", CerebralJson.Element(new
            {
                bookId = productionBook.Id, chapterId = retargeted.ChapterId,
                focus = "Continue the current planned movement.", maxUtf8Bytes = 8192
            })), new ToolExecutionContext(profile, "beat-context-session", "beat-context-job"), default);
            var fulfilledBeatContext = JsonSerializer.Deserialize<BookChapterContext>(fulfilledBeatContextResult.Content, CerebralJson.Options)!;
            Check(fulfilledCurrentBeat.Success && fulfilledBeatContextResult.Success &&
                  fulfilledBeatContext.StoryContinuity.Contains($"beat:{warningBeat.BeatId} Warning [fulfilled", StringComparison.Ordinal),
                "chapter context retains the exact current chapter beat after it is fulfilled instead of replacing it with unrelated unresolved beats");
            var productionDraft = await dispatcher.ExecuteAsync(new("book.production.draft", CerebralJson.Element(new
            {
                bookId = productionBook.Id
            })), new ToolExecutionContext(profile, "production-draft-session", "production-draft-job"), default);
            Check(productionDraft.Success && productionDraft.Generation is
                  { SinkToolName: "book.chapter.append", CompleteAssignment: true, MaxAttempts: 6 } productionGeneration &&
                   productionGeneration.SinkArguments.GetProperty("minimumWords").GetInt32() == 195 &&
                   productionGeneration.SinkArguments.GetProperty("maximumWords").GetInt32() == 510 &&
                   productionGeneration.Prompt.Contains("approximately 300 words", StringComparison.Ordinal) &&
                   productionGeneration.Prompt.Contains("planned words saved", StringComparison.Ordinal) &&
                   productionGeneration.Prompt.Contains("dialogue richness 5/5", StringComparison.Ordinal) &&
                   productionGeneration.Prompt.Contains("descriptive and sensory richness", StringComparison.Ordinal),
                "the production drafting tool uses a shorter closing cadence, carries the audience-richness profile, owns retries, and ends after its durable append succeeds");
            var naturalCompletion = await dispatcher.ExecuteAsync(new("book.chapter.scene.complete", CerebralJson.Element(new
            {
                bookId = productionBook.Id, chapterId = retargeted.ChapterId, sceneId = nearlyFilledScene.Id,
                reason = "The saved passage already establishes the conflict and completes the scene's intended turn."
            })), new ToolExecutionContext(profile, "production-completion-session", "production-completion-job"), default);
            var naturalReceipt = JsonSerializer.Deserialize<BookSceneCompletionReceipt>(naturalCompletion.Content, CerebralJson.Options)!;
            Check(naturalCompletion.Success && naturalReceipt.PlannedWords == nearlyFilledScene.TargetWords &&
                  naturalReceipt.WrittenWords == nearlyFilledScene.TargetWords - 120 && naturalReceipt.NextScene is not null,
                "a completed narrative movement can advance without padding to an approximate scene target");
            var falseRepairCompletion = await dispatcher.ExecuteAsync(new("book.chapter.scene.complete", CerebralJson.Element(new
            {
                bookId = productionBook.Id, chapterId = retargeted.ChapterId, sceneId = nearlyFilledScene.Id,
                reason = "Pretend an unrelated text defect was repaired."
            })), new ToolExecutionContext(profile, "production-false-completion-session", "production-false-completion-job"), default);
            Check(!falseRepairCompletion.Success && falseRepairCompletion.Content.Contains("already explicitly complete", StringComparison.OrdinalIgnoreCase),
                "an already-complete scene cannot be reused as a false text-repair receipt");

            var rebalanceBook = (BookSummary)(await commands.ExecuteAsync("books.create",
                CerebralJson.Element(new { title = "Rebalance Fixture", projectId = "rebalance", projectPath = root }), default))!;
            _ = await commands.ExecuteAsync("books.production.configure",
                CerebralJson.Element(new { bookId = rebalanceBook.Id, targetPages = 20, wordsPerPage = 250, chapterTargetWords = 5000 }), default);
            _ = await DesignStory(rebalanceBook.Id, "rebalance-story-job");
            _ = await dispatcher.ExecuteAsync(new("book.production.plan", CerebralJson.Element(new
            {
                bookId = rebalanceBook.Id, title = "Long opening", summary = "Open the conflict and establish the route.",
                scenes = new[]
                {
                    new { title = "Arrival", purpose = "Establish the route and its first obstacle." },
                    new { title = "Pressure", purpose = "Escalate the obstacle through a consequential choice." },
                    new { title = "Turn", purpose = "Complete the local turn and hand off its consequence." }
                }
            })), new ToolExecutionContext(profile, "rebalance-plan-one-session", "rebalance-plan-one-job"), default);
            _ = await commands.ExecuteAsync("books.production.configure",
                CerebralJson.Element(new { bookId = rebalanceBook.Id, targetPages = 20, wordsPerPage = 250, chapterTargetWords = 3500 }), default);
            _ = await commands.ExecuteAsync("books.production.retarget-current",
                CerebralJson.Element(new { bookId = rebalanceBook.Id }), default);
            _ = await dispatcher.ExecuteAsync(new("book.production.plan", CerebralJson.Element(new
            {
                bookId = rebalanceBook.Id, title = "Compact resolution", summary = "Resolve the route without replaying the opening.",
                scenes = new[]
                {
                    new { title = "Consequence", purpose = "Pay the opening choice's immediate cost." },
                    new { title = "Answer", purpose = "Resolve the central route question." },
                    new { title = "Handoff", purpose = "Land the ending in a distinct final image." }
                }
            })), new ToolExecutionContext(profile, "rebalance-plan-two-session", "rebalance-plan-two-job"), default);
            var rebalanced = (BookProductionRebalanceReceipt)(await commands.ExecuteAsync("books.production.rebalance",
                CerebralJson.Element(new { bookId = rebalanceBook.Id }), default))!;
            var rebalancedStatus = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = rebalanceBook.Id }), default))!;
            Check(rebalanced.UnwrittenChapters == 2 && rebalanced.PreviousTargetWords == 5000 &&
                  rebalanced.TargetWords == 5250 && rebalanced.Chapters.All(x => x.TargetWords == 2625) &&
                  rebalanced.Chapters.All(x => x.SceneCount == 3) && rebalancedStatus.PlannedChapterGoal == 2 &&
                  rebalancedStatus.NextAction == "draft-current-chapter",
                "unwritten chapter estimates preserve every planned scene and retain a narrative floor for the ending even when it exceeds the raw word remainder");
            var trimmed = (BookProductionTrimReceipt)(await commands.ExecuteAsync("books.production.trim-unwritten-tail",
                CerebralJson.Element(new { bookId = rebalanceBook.Id, firstChapterNumber = 2 }), default))!;
            Check(trimmed.RemovedChapters == 1 && trimmed.FirstChapterNumber == 2 && trimmed.NextAction == "plan-next-chapter",
                "an explicitly selected empty chapter tail can be removed without touching drafted prose");

            var fixtureStory = await DesignStory(created.Id, "fixture-story-job");
            Check(fixtureStory.Success, "the selected story architecture is stored in the Book database rather than copied from a reference template");
            var maraEntityResult = await dispatcher.ExecuteAsync(new("book.entity.create", CerebralJson.Element(new
            {
                bookId = created.Id, kind = "character", name = "Mara", notes = "Lead navigator."
            })), new ToolExecutionContext(profile, "fixture-entity-session", "fixture-entity-job"), default);
            var maraEntity = JsonSerializer.Deserialize<BookEntityRecord>(maraEntityResult.Content, CerebralJson.Options)!;
            var personalityResult = await dispatcher.ExecuteAsync(new("book.entity.section.upsert", CerebralJson.Element(new
            {
                bookId = created.Id, entityRecordId = "entity:" + maraEntity.Id, sectionKey = "personality-baseline",
                title = "Mara baseline", body = "Dry humor masks vigilance; she checks claims against observed currents before trusting authority.",
                keywords = new[] { "Mara", "personality", "trust", "navigator" }
            })), new ToolExecutionContext(profile, "fixture-section-session", "fixture-section-job"), default);
            if (!personalityResult.Success) throw new Exception("Personality section creation failed: " + personalityResult.Content);
            var personality = JsonSerializer.Deserialize<BookSectionRecord>(personalityResult.Content, CerebralJson.Options)!;
            var canonSection = (BookCanonSectionSnapshot)(await commands.ExecuteAsync("books.canon.section.read",
                CerebralJson.Element(new { bookId = created.Id, sectionId = personality.Id }), default))!;
            Check(canonSection.BookId == created.Id && canonSection.SectionId == personality.Id && canonSection.Revision == 1 &&
                  canonSection.Title == personality.Title && canonSection.Body == personality.Body && canonSection.Status == "canon",
                "the owner service reads the exact current revision and body needed to launch a canon decision form");
            var lexiconResult = await dispatcher.ExecuteAsync(new("book.lexicon.upsert", CerebralJson.Element(new
            {
                bookId = created.Id, term = "Mara", kind = "person", definition = "The lead navigator responsible for choosing the harbor route.",
                aliases = new[] { "Navigator Mara" }, entityRecordId = "entity:" + maraEntity.Id
            })), new ToolExecutionContext(profile, "fixture-lexicon-session", "fixture-lexicon-job"), default);
            var lexiconContext = await dispatcher.ExecuteAsync(new("book.context", CerebralJson.Element(new
            {
                bookId = created.Id, focus = "Mara weighs the navigator's warning", lane = "personality"
            })), execution, default);
            Check(maraEntityResult.Success && personalityResult.Success && lexiconResult.Success &&
                  lexiconContext.Content.Contains("lead navigator responsible", StringComparison.OrdinalIgnoreCase) &&
                  lexiconContext.Content.Contains("Dry humor masks vigilance", StringComparison.Ordinal),
                "a person lexicon term resolves to its canonical character and selectively retrieved personality section");

            var configuredProduction = (BookProductionStatus)(await commands.ExecuteAsync("books.production.configure",
                CerebralJson.Element(new { bookId = created.Id, targetPages = 20, wordsPerPage = 250, chapterTargetWords = 3500 }), default))!;
            Check(configuredProduction.TargetWords == 5000 && configuredProduction.NextAction == "plan-next-chapter" &&
                  configuredProduction.NextChapterNumber == 1 && configuredProduction.CurrentChapterId is null,
                "a Book database stores its long-form target and exposes one compact next production action");

            var templateResult = await dispatcher.ExecuteAsync(new("book.reference.templates", CerebralJson.Element(new
            {
                libraryId = installedReferences[0].Id
            })), execution, default);
            var templates = JsonSerializer.Deserialize<List<StoryReferenceTemplate>>(templateResult.Content, CerebralJson.Options)!;
            Check(templateResult.Success && templates.Count == 11 && templates.All(x => x.ModuleIds.Count > 0),
                "reference templates expose ordered reusable module selections without modifying a Book Bible");

            var referenceResult = await dispatcher.ExecuteAsync(new("book.reference.read", CerebralJson.Element(new
            {
                libraryId = installedReferences[0].Id,
                moduleIds = templates[0].ModuleIds.Take(2).ToArray(),
                maxUtf8Bytes = 4096
            })), execution, default);
            Check(referenceResult.Success && referenceResult.Content.Contains("not book canon", StringComparison.OrdinalIgnoreCase),
                "an agent receives bounded reference guidance with an explicit non-canon boundary");

            var naturalSearch = await dispatcher.ExecuteAsync(new("book.reference.search", CerebralJson.Element(new
            {
                libraryId = installedReferences[0].Id,
                query = "character personality stress fear anxiety behavior",
                limit = 10
            })), execution, default);
            Check(naturalSearch.Success && naturalSearch.Content.Contains("architecture-character-arc-ledger", StringComparison.Ordinal),
                "a natural multiword reference query returns ranked modules instead of requiring one exact phrase");

            var proposed = await dispatcher.ExecuteAsync(new("book.propose", CerebralJson.Element(new
            {
                bookId = created.Id, title = "Navigator", body = "Mara is the lead navigator."
            })), execution, default);
            Check(proposed.Success, "an agent can create a pending author proposal through the plugin tool");
            using var proposalJson = JsonDocument.Parse(proposed.Content);
            var proposalId = proposalJson.RootElement.GetProperty("id").GetInt64();

            var before = await dispatcher.ExecuteAsync(new("book.context", CerebralJson.Element(new
            {
                bookId = created.Id, focus = "navigator", lane = "general"
            })), execution, default);
            Check(before.Success && !before.Content.Contains("Mara is the lead navigator", StringComparison.Ordinal),
                "pending proposals remain outside assembled story context");

            await commands.ExecuteAsync("books.proposals.decide",
                CerebralJson.Element(new { bookId = created.Id, proposalId, decision = "accepted" }), default);
            var after = await dispatcher.ExecuteAsync(new("book.context", CerebralJson.Element(new
            {
                bookId = created.Id, focus = "navigator", lane = "general"
            })), execution, default);
            Check(after.Success && !after.Content.Contains("Mara is the lead navigator", StringComparison.Ordinal),
                "an accepted source proposal is not silently injected into canonical context");
            var explicitlySelectedProposal = await dispatcher.ExecuteAsync(new("book.context", CerebralJson.Element(new
            {
                bookId = created.Id, focus = "Review the accepted navigator decision.", lane = "general",
                recordIds = new[] { "proposal:" + proposalId }
            })), execution, default);
            Check(explicitlySelectedProposal.Success && explicitlySelectedProposal.Content.Contains("Mara is the lead navigator", StringComparison.Ordinal),
                "an accepted proposal remains retrievable through its exact typed record ID");
            var multiwordFocus = await dispatcher.ExecuteAsync(new("book.context", CerebralJson.Element(new
            {
                bookId = created.Id, focus = "Mara enters the storm harbor under pressure", lane = "situation"
            })), execution, default);
            Check(multiwordFocus.Success && !multiwordFocus.Content.Contains("Mara is the lead navigator", StringComparison.Ordinal),
                "focus keywords cannot promote a source proposal into canon");

            var planned = await dispatcher.ExecuteAsync(new("book.chapter.plan", CerebralJson.Element(new
            {
                bookId = created.Id, number = 1, title = "The Glass Harbor", summary = "Mara enters the harbor, faces a warning, and chooses the dangerous channel.",
                targetWords = 900,
                scenes = new[]
                {
                    new { title = "Arrival", purpose = "Establish the harbor through Mara's senses, desire, and immediate obstacle." },
                    new { title = "Warning", purpose = "Escalate conflict through dialogue and reveal the cost of the dangerous channel." },
                    new { title = "Choice", purpose = "Force Mara to choose, show the consequence, and end on forward motion." }
                }
            })), execution, default);
            var plan = JsonSerializer.Deserialize<BookChapterPlan>(planned.Content, CerebralJson.Options)!;
            Check(planned.Success && plan.Scenes.Count == 3 && plan.Scenes.Sum(x => x.TargetWords) == 900 && plan.DatabasePath == created.DatabasePath &&
                  !Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories).Any(),
                "a chapter plan creates durable SQLite-owned prose state with measured scene targets and no implicit export");
            var outlineAfterFirstChapter = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = created.Id }), default))!;
            var skippedOutlineChapter = await dispatcher.ExecuteAsync(new("book.chapter.plan", CerebralJson.Element(new
            {
                bookId = created.Id, number = 3, title = "Skipped waypoint", targetWords = 900,
                scenes = new[] { new { title = "Impossible leap", purpose = "This must not bypass chapter two." } }
            })), new ToolExecutionContext(profile, "outline-sequence-session", "outline-sequence-job"), default);
            Check(outlineAfterFirstChapter.NextAction == "plan-next-chapter" && outlineAfterFirstChapter.NextChapterNumber == 2 &&
                  outlineAfterFirstChapter.PlannedChapterGoal == 3 && !skippedOutlineChapter.Success &&
                  skippedOutlineChapter.Content.Contains("sequential", StringComparison.OrdinalIgnoreCase),
                "the whole-book chapter outline is planned ahead in order and cannot leave a missing chapter waypoint");
            var inspectedChapter = ((BookInspection)(await commands.ExecuteAsync("books.inspect",
                CerebralJson.Element(new { bookId = created.Id }), default))!).Entries.Single(x => x.Kind == "chapter");
            Check(inspectedChapter.ChapterId == plan.ChapterId,
                "book inspection exposes the exact chapter workflow ID separately from its typed Bible record ID");

            var generatedDraft = await dispatcher.ExecuteAsync(new("book.chapter.draft", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, sceneId = plan.Scenes[0].Id,
                operationId = "arrival-generated", focus = "Open with Mara arriving under immediate pressure.",
                targetWords = 180, recordIds = Array.Empty<string>(), maxContextUtf8Bytes = 4096
            })), execution, default);
            Check(generatedDraft.Success, "a chapter draft request is accepted: " + generatedDraft.Content);
            var request = generatedDraft.Generation;
            Check(request is { SinkToolName: "book.chapter.append", ContentProperty: "content", CompleteAssignment: false, MaxAttempts: 3 },
                "an interactive chapter draft prepares a retry-bounded non-terminal raw generation handoff to the append sink");
            Check(request!.SinkArguments.GetProperty("operationId").GetString() == "arrival-generated" &&
                   request.SinkArguments.GetProperty("minimumWords").GetInt32() == 117 &&
                   request.SinkArguments.GetProperty("maximumWords").GetInt32() == 330 &&
                   request.Prompt.Contains("Return only manuscript prose", StringComparison.Ordinal) &&
                  JsonSerializer.Deserialize<BookChapterPlan>((await dispatcher.ExecuteAsync(new("book.chapter.status", CerebralJson.Element(new
                  { bookId = created.Id, chapterId = plan.ChapterId })), execution, default)).Content, CerebralJson.Options)!.WrittenWords == 0,
                "draft preparation retains the operation identity without changing canonical prose or embedding prose in action JSON");

            var oversizedGeneratedAppend = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, sceneId = plan.Scenes[0].Id,
                operationId = "oversized-generated", content = Prose("oversized", 150), maximumWords = 100
            })), execution, default);
            Check(!oversizedGeneratedAppend.Success && oversizedGeneratedAppend.Content.Contains("100-word ceiling", StringComparison.Ordinal),
                "the durable append sink rejects generated prose that exceeds its declared installment ceiling");
            var undersizedGeneratedAppend = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, sceneId = plan.Scenes[0].Id,
                operationId = "undersized-generated", content = Prose("undersized", 100), minimumWords = 117, maximumWords = 330
            })), execution, default);
            Check(!undersizedGeneratedAppend.Success && undersizedGeneratedAppend.Content.Contains("117-word floor", StringComparison.Ordinal),
                "the durable append sink rejects a generated installment that is too short to satisfy its service-owned request");

            var repeatedParagraph = Prose("internal-repeat", 70);
            var internallyDuplicatedAppend = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, sceneId = plan.Scenes[0].Id,
                operationId = "internal-duplicate", content = repeatedParagraph + "\n\n" + Prose("bridge", 35) + "\n\n" + repeatedParagraph
            })), execution, default);
            Check(!internallyDuplicatedAppend.Success && internallyDuplicatedAppend.Content.Contains("repeats a paragraph within itself", StringComparison.OrdinalIgnoreCase),
                "the durable manuscript sink rejects a candidate that repeats a long paragraph inside itself");

            async Task<BookChapterReceipt> Append(long sceneId, string operationId, string prose)
            {
                var result = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
                {
                    bookId = created.Id, chapterId = plan.ChapterId, sceneId, operationId, content = prose
                })), execution, default);
                Check(result.Success && !result.Content.Contains(prose, StringComparison.Ordinal),
                    "a chapter append returns a compact receipt instead of echoing manuscript prose");
                return JsonSerializer.Deserialize<BookChapterReceipt>(result.Content, CerebralJson.Options)!;
            }

            var arrivalA = await Append(plan.Scenes[0].Id, "arrival-a", Prose("arrival", 150));
            var arrivalB = await Append(plan.Scenes[0].Id, "arrival-b", Prose("harbor", 150));
            var replay = await Append(plan.Scenes[0].Id, "arrival-b", Prose("harbor", 150));
            Check(replay.PassageId == arrivalB.PassageId && replay.ChapterWords == 300,
                "a stable chapter operation ID makes an exact append retry idempotent");
            Check(arrivalB.Status == "writing" && replay.Status == "writing",
                "reaching a planned scene target does not implicitly complete its narrative movement");
            await CompleteScene(created.Id, plan.ChapterId, plan.Scenes[0].Id,
                "The two saved arrival passages establish the harbor and hand off to the warning.");
            var duplicateAppend = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, sceneId = plan.Scenes[1].Id,
                operationId = "arrival-copy", content = Prose("arrival", 150)
            })), execution, default);
            Check(!duplicateAppend.Success && duplicateAppend.Content.Contains("duplicates passage", StringComparison.OrdinalIgnoreCase),
                "a high-confidence transient phrase comparison rejects a repeated passage before it enters canonical prose");
            var dilutedPrefixCopy = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, sceneId = plan.Scenes[1].Id,
                operationId = "arrival-prefix-copy",
                content = Prose("harbor", 50) + " " + Prose("otherwise-new", 250)
            })), execution, default);
            Check(!dilutedPrefixCopy.Success && dilutedPrefixCopy.Content.Contains("duplicates passage", StringComparison.OrdinalIgnoreCase),
                "a large copied boundary is rejected even when enough new prose dilutes its proportional similarity score");

            var excerptResult = await dispatcher.ExecuteAsync(new("book.chapter.read", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId,
                passageIds = new[] { arrivalA.PassageId, arrivalB.PassageId }, maxUtf8Bytes = 8192
            })), execution, default);
            var excerpt = JsonSerializer.Deserialize<BookChapterExcerpt>(excerptResult.Content, CerebralJson.Options)!;
            Check(excerptResult.Success && excerpt.ChapterRevision > 0 && excerpt.PassageIds.Count == 2 &&
                  excerpt.Content.Contains("arrival1", StringComparison.Ordinal),
                "an auditor can read selected bounded manuscript passages with their exact canonical chapter revision");
            var partialExcerptResult = await dispatcher.ExecuteAsync(new("book.chapter.read", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId,
                passageIds = new[] { arrivalA.PassageId, 999_999L }, maxUtf8Bytes = 8192
            })), execution, default);
            var partialExcerpt = JsonSerializer.Deserialize<BookChapterExcerpt>(partialExcerptResult.Content, CerebralJson.Options)!;
            Check(partialExcerptResult.Success && partialExcerpt.ChapterRevision == excerpt.ChapterRevision &&
                  partialExcerpt.PassageIds.SequenceEqual([arrivalA.PassageId]) &&
                  partialExcerpt.UnavailablePassageIds.SequenceEqual([999_999L]),
                "a mixed passage request holds one chapter snapshot, returns valid prose and identifies unavailable IDs without losing the whole read");

            var auditResult = await dispatcher.ExecuteAsync(new("book.chapter.audit", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, scope = "transition", title = "Arrival transition repeats",
                findings = "The two arrival passages repeat the same environmental beat.",
                recommendation = "Merge the passages and preserve only one harbor reveal.", severity = "minor",
                passageIds = new[] { arrivalA.PassageId, arrivalB.PassageId }
            })), execution, default);
            Check(auditResult.Success, "the chapter auditor records review findings without changing manuscript prose");
            var audit = JsonSerializer.Deserialize<BookChapterAudit>(auditResult.Content, CerebralJson.Options)!;
            var duplicateAuditResult = await dispatcher.ExecuteAsync(new("book.chapter.audit", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, scope = "transition", title = "Arrival transition repeats",
                findings = "The two arrival passages repeat the same environmental beat.",
                recommendation = "Merge the passages and preserve only one harbor reveal.", severity = "minor",
                passageIds = new[] { arrivalA.PassageId, arrivalB.PassageId }
            })), execution, default);
            var duplicateAudit = JsonSerializer.Deserialize<BookChapterAudit>(duplicateAuditResult.Content, CerebralJson.Options)!;
            var openAuditsResult = await dispatcher.ExecuteAsync(new("book.chapter.audits", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, state = "open", limit = 20
            })), execution, default);
            var openAudits = JsonSerializer.Deserialize<List<BookChapterAuditEntry>>(openAuditsResult.Content, CerebralJson.Options)!;
            Check(duplicateAudit.Id == audit.Id && openAudits.Count == 1 && openAudits[0].Id == audit.Id && !openAudits[0].HasAppliedRepair,
                "the auditor can recover exact open audit IDs after compaction without duplicating the same finding");

            var generatedMerge = await dispatcher.ExecuteAsync(new("book.chapter.rewrite", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, auditId = audit.Id,
                passageIds = new[] { arrivalA.PassageId, arrivalB.PassageId }, operationId = "merge-arrival-generated",
                focus = "Remove the repeated environmental reveal while preserving Mara's forward choice.", targetWords = 300,
                recordIds = Array.Empty<string>(), maxContextUtf8Bytes = 8192
            })), execution, default);
            Check(generatedMerge.Success && generatedMerge.Generation is
                  { SinkToolName: "book.chapter.merge", ContentProperty: "content", CompleteAssignment: false } mergeRequest &&
                   mergeRequest.SinkArguments.GetProperty("firstPassageId").GetInt64() == arrivalA.PassageId &&
                      mergeRequest.SinkArguments.GetProperty("secondPassageId").GetInt64() == arrivalB.PassageId &&
                      mergeRequest.SinkArguments.GetProperty("auditId").GetInt64() == audit.Id &&
                      mergeRequest.SinkArguments.GetProperty("minimumWords").GetInt32() == 195 &&
                      mergeRequest.SinkArguments.GetProperty("maximumWords").GetInt32() == 450 &&
                     mergeRequest.Prompt.Contains("Synthesize one continuous replacement", StringComparison.Ordinal) &&
                     mergeRequest.Prompt.Contains("no more than 450 words", StringComparison.Ordinal) &&
                     mergeRequest.Prompt.Contains("Mandatory final repair constraints", StringComparison.Ordinal) &&
                     mergeRequest.Prompt.Contains("remove any remaining duplication", StringComparison.Ordinal),
                "an auditor can bind an unambiguous open finding and prepare a raw generated merge without placing replacement prose in action JSON");

            var freshMerge = await dispatcher.ExecuteAsync(new("book.chapter.rewrite", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, auditId = audit.Id,
                passageIds = new[] { arrivalA.PassageId, arrivalB.PassageId }, operationId = "merge-arrival-fresh",
                focus = "Replace the structurally defective arrival with only Mara's forward choice.", strategy = "fresh",
                targetWords = 220, recordIds = Array.Empty<string>(), maxContextUtf8Bytes = 8192
            })), execution, default);
            Check(freshMerge.Success && freshMerge.Generation is { } freshRequest &&
                  freshRequest.Prompt.Contains("defective selected prose is deliberately omitted", StringComparison.Ordinal) &&
                  !freshRequest.Prompt.Contains("arrival1", StringComparison.Ordinal) &&
                  !freshRequest.Prompt.Contains("arrival299", StringComparison.Ordinal),
                "a structural repair can preserve audit, canon, and continuity without anchoring generation on defective prose");

            var prematureResolution = await dispatcher.ExecuteAsync(new("book.chapter.audit.resolve", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, auditId = audit.Id, disposition = "repaired",
                resolution = "The repair has not actually been applied."
            })), execution, default);
            Check(!prematureResolution.Success && prematureResolution.Content.Contains("no applied repair", StringComparison.OrdinalIgnoreCase),
                "an audit cannot be resolved as repaired before an audit-bound edit succeeds");

            var mergeResult = await dispatcher.ExecuteAsync(new("book.chapter.merge", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, firstPassageId = arrivalA.PassageId,
                secondPassageId = arrivalB.PassageId, auditId = audit.Id,
                operationId = "merge-arrival", content = Prose("merged", 300)
            })), execution, default);
            var merged = JsonSerializer.Deserialize<BookChapterReceipt>(mergeResult.Content, CerebralJson.Options)!;
            var unverifiedResolution = await dispatcher.ExecuteAsync(new("book.chapter.audit.resolve", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, auditId = audit.Id, disposition = "repaired",
                resolution = "This must wait for a post-repair read."
            })), execution, default);
            Check(!unverifiedResolution.Success && unverifiedResolution.Content.Contains("verification incomplete", StringComparison.OrdinalIgnoreCase),
                "an applied repair cannot resolve its audit before fresh post-edit verification");
            var mergedRead = await dispatcher.ExecuteAsync(new("book.chapter.read", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId,
                passageIds = new[] { arrivalA.PassageId, arrivalB.PassageId }, maxUtf8Bytes = 8192
            })), execution, default);
            var mergedExcerpt = JsonSerializer.Deserialize<BookChapterExcerpt>(mergedRead.Content, CerebralJson.Options)!;
            Check(mergeResult.Success && merged.ChapterWords == 300 && mergedExcerpt.PassageIds.SequenceEqual([arrivalA.PassageId]) &&
                  mergedExcerpt.Content.Contains("merged299", StringComparison.Ordinal),
                "the auditor can merge adjacent draft passages while SQLite remains the canonical source");
            var repairedAudits = JsonSerializer.Deserialize<List<BookChapterAuditEntry>>((await dispatcher.ExecuteAsync(
                new("book.chapter.audits", CerebralJson.Element(new { bookId = created.Id, chapterId = plan.ChapterId, state = "open" })), execution, default)).Content,
                CerebralJson.Options)!;
            Check(repairedAudits.Single(x => x.Id == audit.Id) is { HasAppliedRepair: true } repairedAudit &&
                   repairedAudit.ActivePassageIds.SequenceEqual([arrivalA.PassageId]) &&
                   repairedAudit.SupersededPassageIds.SequenceEqual([arrivalB.PassageId]),
                "the audit list reports applied repair state and projects active replacements separately from superseded passage IDs");
            _ = await dispatcher.ExecuteAsync(new("book.chapter.similarity", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, minimumScore = 0.25, maximumFindings = 20
            })), execution, default);
            var resolved = await dispatcher.ExecuteAsync(new("book.chapter.audit.resolve", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, auditId = audit.Id, disposition = "repaired",
                resolution = "Merged the repeated arrival passages and preserved one harbor reveal."
            })), execution, default);
            Check(resolved.Success && resolved.CompleteAssignment,
                "the auditor can close one recorded finding after a fresh read, audit listing, and similarity scan");

            var warning = await Append(plan.Scenes[1].Id, "warning-a", Prose("warning", 300));
            await CompleteScene(created.Id, plan.ChapterId, plan.Scenes[1].Id,
                "The saved warning establishes the channel's cost and reaches the choice boundary.");
            var crossSceneMerge = await dispatcher.ExecuteAsync(new("book.chapter.merge", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, firstPassageId = arrivalA.PassageId,
                secondPassageId = warning.PassageId, operationId = "merge-scene-boundary", content = Prose("invalid", 300)
            })), execution, default);
            Check(!crossSceneMerge.Success && crossSceneMerge.Content.Contains("same scene", StringComparison.OrdinalIgnoreCase),
                "the auditor cannot collapse a planned scene boundary while merging passages");
            var oversizedGeneratedRevision = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = warning.PassageId,
                operationId = "revise-warning-oversized", content = Prose("oversized-revision", 150), maximumWords = 100
            })), execution, default);
            Check(!oversizedGeneratedRevision.Success && oversizedGeneratedRevision.Content.Contains("100-word ceiling", StringComparison.Ordinal),
                "the durable revision sink rejects generated replacement prose that exceeds its service-owned word ceiling");
            var undersizedGeneratedRevision = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = warning.PassageId,
                operationId = "revise-warning-undersized", content = Prose("undersized-revision", 100), minimumWords = 195, maximumWords = 450
            })), execution, default);
            Check(!undersizedGeneratedRevision.Success && undersizedGeneratedRevision.Content.Contains("195-word floor", StringComparison.Ordinal),
                "the durable revision sink enforces its explicit generation floor even when the scene's natural-completion floor is lower");
            var revisedResult = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = warning.PassageId,
                operationId = "revise-warning", content = Prose("revised", 300)
            })), execution, default);
            var revisedRead = await dispatcher.ExecuteAsync(new("book.chapter.read", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageIds = new[] { warning.PassageId }, maxUtf8Bytes = 8192
            })), execution, default);
            Check(revisedResult.Success && revisedRead.Content.Contains("revised299", StringComparison.Ordinal),
                "a reviewed passage can be revised in place inside the canonical database");
            var unchangedRevision = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = warning.PassageId,
                operationId = "revise-warning-unchanged", content = Prose("revised", 300)
            })), execution, default);
            Check(!unchangedRevision.Success && unchangedRevision.Content.Contains("unchanged", StringComparison.OrdinalIgnoreCase),
                "an audit repair cannot succeed by writing the exact existing passage again");
            var choice = await Append(plan.Scenes[2].Id, "choice-a", Prose("choice", 300));
            await CompleteScene(created.Id, plan.ChapterId, plan.Scenes[2].Id,
                "The saved choice resolves the local conflict and supplies the next chapter's forward handoff.");
            var resolvedAudits = JsonSerializer.Deserialize<List<BookChapterAuditEntry>>((await dispatcher.ExecuteAsync(
                new("book.chapter.audits", CerebralJson.Element(new { bookId = created.Id, chapterId = plan.ChapterId, state = "all" })), execution, default)).Content,
                CerebralJson.Options)!;
            Check(resolvedAudits.Single(x => x.Id == audit.Id) is { State: "resolved", HasAppliedRepair: true, Resolution: not null, ResolvedAt: not null },
                "the audit list preserves resolved findings and their repair evidence without reopening them");

            var statusResult = await dispatcher.ExecuteAsync(new("book.chapter.status", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId
            })), execution, default);
            var status = JsonSerializer.Deserialize<BookChapterPlan>(statusResult.Content, CerebralJson.Options)!;
            Check(statusResult.Success && status.Status == "complete" && status.WrittenWords == 900 && status.Scenes.All(x => x.Status == "complete") && status.OpenAuditCount == 0,
                "chapter completion requires explicit natural completion of every planned scene and reflects resolved audit work");

            var wouldReopenEarlierScene = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = warning.PassageId,
                operationId = "reopen-earlier-scene", content = Prose("too-short-for-order", 99)
            })), execution, default);
            Check(!wouldReopenEarlierScene.Success &&
                  wouldReopenEarlierScene.Content.Contains("reopen completed scene", StringComparison.OrdinalIgnoreCase),
                "a repair cannot reopen an earlier completed scene after later scene prose has been saved");

            async Task<ToolResult> PrepareAutomaticRepair() => await dispatcher.ExecuteAsync(new("book.chapter.rewrite", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, auditId = audit.Id,
                passageIds = new[] { choice.PassageId }, operationId = "auto-audit-choice-repair",
                focus = "Remove one repeated choice beat without changing canon.", targetWords = 220
            })), execution, default);
            var automaticRepair = await PrepareAutomaticRepair();
            var automaticReceipt = JsonDocument.Parse(automaticRepair.Content).RootElement;
            var automaticAuditId = automaticReceipt.GetProperty("auditId").GetInt64();
            var appliedAutomaticRepair = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = choice.PassageId, auditId = automaticAuditId,
                operationId = "auto-audit-choice-repair", content = Prose("automatic", 300)
            })), execution, default);
            _ = await dispatcher.ExecuteAsync(new("book.chapter.read", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageIds = new[] { choice.PassageId }, maxUtf8Bytes = 8192
            })), execution, default);
            _ = await dispatcher.ExecuteAsync(new("book.chapter.audits", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, state = "open", limit = 20
            })), execution, default);
            _ = await dispatcher.ExecuteAsync(new("book.chapter.similarity", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, minimumScore = 0.25, maximumFindings = 20
            })), execution, default);
            var resolvedAutomaticRepair = await dispatcher.ExecuteAsync(new("book.chapter.audit.resolve", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, auditId = automaticAuditId, disposition = "repaired",
                resolution = "Revised the repeated choice beat."
            })), execution, default);
            var automaticRetry = await PrepareAutomaticRepair();
            var retryAuditId = JsonDocument.Parse(automaticRetry.Content).RootElement.GetProperty("auditId").GetInt64();
            Check(automaticRepair.Success && automaticRepair.Generation is not null && automaticAuditId != audit.Id &&
                  appliedAutomaticRepair.Success && resolvedAutomaticRepair.Success && automaticRetry.Success && retryAuditId == automaticAuditId,
                "a stale audit ID creates one operation-bound repair audit and exact retries reuse it after resolution");

            var chapterSimilarity = await dispatcher.ExecuteAsync(new("book.chapter.similarity", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, minimumScore = 0.25, maximumFindings = 20
            })), execution, default);
            var similarity = JsonSerializer.Deserialize<BookSimilarityReport>(chapterSimilarity.Content, CerebralJson.Options)!;
            Check(chapterSimilarity.Success && similarity.PassageCount == 3 && similarity.ComparedPairs == 3,
                "the auditor can run a bounded transient comparison without storing a phrase index");

            _ = await dispatcher.ExecuteAsync(new("book.chapter.audits", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, state = "open", limit = 20
            })), execution, default);
            var incompleteCoverageReview = await dispatcher.ExecuteAsync(new("book.chapter.review.complete", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId,
                note = "This receipt must fail because the current assignment has not reread every active passage after the final repair."
            })), execution, default);
            Check(!incompleteCoverageReview.Success && incompleteCoverageReview.Content.Contains("book.chapter.read", StringComparison.Ordinal) &&
                  incompleteCoverageReview.Content.Contains("book.chapter.similarity", StringComparison.Ordinal),
                "a semantic review cannot certify unread active passages even when status, audits, and similarity succeeded");
            var finalCoverageRead = await dispatcher.ExecuteAsync(new("book.chapter.read", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageIds = status.PassageIds, maxUtf8Bytes = 24 * 1024
            })), execution, default);
            Check(finalCoverageRead.Success, "the auditor can read every active passage in bounded groups before certification");
            _ = await dispatcher.ExecuteAsync(new("book.chapter.similarity", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, minimumScore = 0.25, maximumFindings = 20
            })), execution, default);
            var completedReview = await dispatcher.ExecuteAsync(new("book.chapter.review.complete", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId,
                note = "Reviewed every passage boundary, transient phrase overlap, scene purpose, continuity, and all resolved audit records."
            })), execution, default);
            var productionAfterReview = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = created.Id }), default))!;
            Check(completedReview.Success && productionAfterReview.ReviewedChapters == 1 &&
                  productionAfterReview.NextAction == "plan-next-chapter" && productionAfterReview.NextChapterNumber == 2 &&
                  productionAfterReview.PlanningContext is { PriorChapterId: > 0, PriorChapterNumber: 1 } continuation &&
                  continuation.ChapterPlanContinuity.Contains("Chapter 1:", StringComparison.Ordinal) &&
                  continuation.PriorChapterEnding.Contains("automatic", StringComparison.Ordinal) &&
                  continuation.StoryArchitecture.Contains("Story architecture selected", StringComparison.Ordinal),
                "a current review receipt advances production with a bounded whole-map, prior-ending, and story-architecture continuation brief");

            var postReviewRevision = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = choice.PassageId,
                operationId = "post-review-revision", content = Prose("postreview", 300)
            })), execution, default);
            var productionAfterEdit = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = created.Id }), default))!;
            Check(postReviewRevision.Success && productionAfterEdit.ReviewedChapters == 0 &&
                   productionAfterEdit.CurrentChapterId == plan.ChapterId && productionAfterEdit.NextAction == "review-current-chapter",
                "any later prose edit makes the chapter review stale and routes production back through the auditor");
            var preparedReview = await dispatcher.ExecuteAsync(new("book.production.review", CerebralJson.Element(new
            {
                bookId = created.Id
            })), new ToolExecutionContext(profile, "owned-review-session", "owned-review-job"), default);
            var reviewGeneration = preparedReview.Generation;
            Check(preparedReview.Success && reviewGeneration is
                   { SinkToolName: "book.chapter.review.assess", ContentProperty: "assessment", CompleteAssignment: true, MaxAttempts: 4 } &&
                    reviewGeneration.Prompt.Contains("guides, not framework", StringComparison.OrdinalIgnoreCase) &&
                    reviewGeneration.Prompt.Contains("storage batch, not a story boundary", StringComparison.OrdinalIgnoreCase) &&
                    reviewGeneration.Prompt.Contains("one to three findings", StringComparison.OrdinalIgnoreCase) &&
                    reviewGeneration.Prompt.Contains("more than one reasonable reading", StringComparison.OrdinalIgnoreCase) &&
                   reviewGeneration.Prompt.Contains("Prior audit decisions are binding", StringComparison.Ordinal) &&
                   reviewGeneration.Prompt.Contains("Merged the repeated arrival passages", StringComparison.Ordinal) &&
                   reviewGeneration.Prompt.Contains("labeled scene ID", StringComparison.Ordinal) &&
                   reviewGeneration.Prompt.Contains("Immutable review evidence", StringComparison.Ordinal),
                "one production-owned review supplies immutable chapter evidence, resolved decisions, and factual scene labels while keeping templates advisory");
            var reviewRevision = reviewGeneration!.SinkArguments.GetProperty("chapterRevision").GetInt64();
            var reviewPassageIds = reviewGeneration.SinkArguments.GetProperty("passageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray();
            var cleanAssessment = JsonSerializer.Serialize(new
            {
                decision = "clean",
                note = "Reviewed all active passages, transitions, continuity, voice, plan fulfillment, and transient similarity evidence.",
                findings = Array.Empty<object>()
            }, CerebralJson.Options);
            var adoptedCleanReview = await dispatcher.ExecuteAsync(new("book.chapter.review.assess", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, chapterRevision = reviewRevision,
                passageIds = reviewPassageIds,
                allPassageIds = reviewGeneration.SinkArguments.GetProperty("allPassageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
                batchStartIndex = reviewGeneration.SinkArguments.GetProperty("batchStartIndex").GetInt32(),
                nextPassageIndex = reviewGeneration.SinkArguments.GetProperty("nextPassageIndex").GetInt32(),
                batchNumber = reviewGeneration.SinkArguments.GetProperty("batchNumber").GetInt32(),
                batchCount = reviewGeneration.SinkArguments.GetProperty("batchCount").GetInt32(),
                isFinalBatch = reviewGeneration.SinkArguments.GetProperty("isFinalBatch").GetBoolean(),
                assessment = cleanAssessment
            })), new ToolExecutionContext(profile, "owned-review-sink-session", "owned-review-job"), default);
            var productionAfterOwnedReview = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = created.Id }), default))!;
            Check(adoptedCleanReview.Success && adoptedCleanReview.CompleteAssignment &&
                  productionAfterOwnedReview.NextAction == "plan-next-chapter",
                "the hidden review sink adopts a clean assessment and advances production without a model-managed checklist");

            var staleSourceRevision = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = choice.PassageId,
                operationId = "owned-review-stale-source", content = Prose("stalereview", 300)
            })), execution, default);
            var preparedStaleReview = await dispatcher.ExecuteAsync(new("book.production.review", CerebralJson.Element(new
            {
                bookId = created.Id
            })), new ToolExecutionContext(profile, "stale-review-session", "stale-review-job"), default);
            var staleGeneration = preparedStaleReview.Generation!;
            var changedAfterPreparation = await dispatcher.ExecuteAsync(new("book.chapter.revise", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, passageId = choice.PassageId,
                operationId = "owned-review-after-prepare", content = Prose("changedreview", 300)
            })), execution, default);
            var rejectedStaleReview = await dispatcher.ExecuteAsync(new("book.chapter.review.assess", CerebralJson.Element(new
            {
                bookId = created.Id,
                chapterId = plan.ChapterId,
                chapterRevision = staleGeneration.SinkArguments.GetProperty("chapterRevision").GetInt64(),
                passageIds = staleGeneration.SinkArguments.GetProperty("passageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
                allPassageIds = staleGeneration.SinkArguments.GetProperty("allPassageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
                batchStartIndex = staleGeneration.SinkArguments.GetProperty("batchStartIndex").GetInt32(),
                nextPassageIndex = staleGeneration.SinkArguments.GetProperty("nextPassageIndex").GetInt32(),
                batchNumber = staleGeneration.SinkArguments.GetProperty("batchNumber").GetInt32(),
                batchCount = staleGeneration.SinkArguments.GetProperty("batchCount").GetInt32(),
                isFinalBatch = staleGeneration.SinkArguments.GetProperty("isFinalBatch").GetBoolean(),
                assessment = cleanAssessment
            })), new ToolExecutionContext(profile, "stale-review-sink-session", "stale-review-job"), default);
            Check(staleSourceRevision.Success && preparedStaleReview.Success && changedAfterPreparation.Success &&
                  !rejectedStaleReview.Success && rejectedStaleReview.Content.Contains("changed after review was prepared", StringComparison.OrdinalIgnoreCase),
                "a service-owned review refuses to adopt an assessment after the chapter revision changes");

            var preparedFindingReview = await dispatcher.ExecuteAsync(new("book.production.review", CerebralJson.Element(new
            {
                bookId = created.Id
            })), new ToolExecutionContext(profile, "finding-review-session", "finding-review-job"), default);
            var findingGeneration = preparedFindingReview.Generation!;
            var findingPassageIds = findingGeneration.SinkArguments.GetProperty("passageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray();
            var findingAssessment = JsonSerializer.Serialize(new
            {
                decision = "findings",
                note = "One concrete closing transition needs author review.",
                findings = new[]
                {
                    new
                    {
                        scope = "transition", title = "Abrupt closing handoff",
                        findings = "The final active passage changes direction without a visible causal handoff.",
                        recommendation = "Add one causal sentence connecting the decision to the closing movement.",
                        severity = "minor", passageIds = new[] { choice.PassageId }
                    }
                }
            }, CerebralJson.Options);
            var adoptedFindingReview = await dispatcher.ExecuteAsync(new("book.chapter.review.assess", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId,
                chapterRevision = findingGeneration.SinkArguments.GetProperty("chapterRevision").GetInt64(),
                passageIds = findingPassageIds,
                allPassageIds = findingGeneration.SinkArguments.GetProperty("allPassageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
                batchStartIndex = findingGeneration.SinkArguments.GetProperty("batchStartIndex").GetInt32(),
                nextPassageIndex = findingGeneration.SinkArguments.GetProperty("nextPassageIndex").GetInt32(),
                batchNumber = findingGeneration.SinkArguments.GetProperty("batchNumber").GetInt32(),
                batchCount = findingGeneration.SinkArguments.GetProperty("batchCount").GetInt32(),
                isFinalBatch = findingGeneration.SinkArguments.GetProperty("isFinalBatch").GetBoolean(),
                assessment = findingAssessment
            })), new ToolExecutionContext(profile, "finding-review-sink-session", "finding-review-job"), default);
            var ownedAudits = JsonSerializer.Deserialize<List<BookChapterAuditEntry>>((await dispatcher.ExecuteAsync(
                new("book.chapter.audits", CerebralJson.Element(new { bookId = created.Id, chapterId = plan.ChapterId, state = "open" })),
                new ToolExecutionContext(profile, "finding-audits-session", "finding-audits-job"), default)).Content, CerebralJson.Options)!;
            var ownedAudit = ownedAudits.Single(x => x.Title == "Abrupt closing handoff");
            Check(adoptedFindingReview.Success && adoptedFindingReview.CompleteAssignment && ownedAudit.PassageIds.SequenceEqual([choice.PassageId]),
                "the hidden review sink records only validated concrete findings against exact active passages");
            var declinedOwnedAudit = await dispatcher.ExecuteAsync(new("book.chapter.audit.resolve", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId, auditId = ownedAudit.Id, disposition = "declined",
                resolution = "Fixture author deliberately keeps the abrupt handoff."
            })), new ToolExecutionContext(profile, "decline-owned-audit-session", "decline-owned-audit-job"), default);
            var productionAfterDecline = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = created.Id }), default))!;
            Check(declinedOwnedAudit.Success && productionAfterDecline.ReviewedChapters == 1 &&
                  productionAfterDecline.NextAction == "plan-next-chapter",
                "resolving the last finding from an unchanged final batch certifies the assessed chapter without asking the model to judge it again");

            var batchedReviewBook = (BookSummary)(await commands.ExecuteAsync("books.create",
                CerebralJson.Element(new { title = "Batched Review Fixture", projectId = "batched-review", projectPath = root }), default))!;
            _ = await commands.ExecuteAsync("books.production.configure", CerebralJson.Element(new
            {
                bookId = batchedReviewBook.Id, targetPages = 20, wordsPerPage = 150, chapterTargetWords = 3000
            }), default);
            var batchedStory = await DesignStory(batchedReviewBook.Id, "batched-review-story");
            var batchedPlanResult = await dispatcher.ExecuteAsync(new("book.chapter.plan", CerebralJson.Element(new
            {
                bookId = batchedReviewBook.Id, number = 1, title = "The Bounded Crossing", targetWords = 3000,
                scenes = new[] { new { title = "Crossing", purpose = "Complete one continuous crossing without replaying prior beats.", targetWords = 3000 } }
            })), execution, default);
            var batchedPlan = JsonSerializer.Deserialize<BookChapterPlan>(batchedPlanResult.Content, CerebralJson.Options)!;
            for (var part = 1; part <= 4; part++)
            {
                var append = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
                {
                    bookId = batchedReviewBook.Id, chapterId = batchedPlan.ChapterId, sceneId = batchedPlan.Scenes[0].Id,
                    operationId = $"batched-review-part-{part}", content = Prose($"batch{part}-", 750)
                })), execution, default);
                if (!append.Success) throw new Exception("Batched review passage save failed: " + append.Content);
            }
            await CompleteScene(batchedReviewBook.Id, batchedPlan.ChapterId, batchedPlan.Scenes[0].Id,
                "All four saved passages complete the crossing and are ready for bounded chapter review.");
            var findingBatch = await dispatcher.ExecuteAsync(new("book.production.review", CerebralJson.Element(new
            {
                bookId = batchedReviewBook.Id
            })), new ToolExecutionContext(profile, "batched-finding-session", "batched-finding-job"), default);
            var findingBatchGeneration = findingBatch.Generation!;
            var findingBatchPassageIds = findingBatchGeneration.SinkArguments.GetProperty("passageIds")
                .EnumerateArray().Select(x => x.GetInt64()).ToArray();
            var boundedFindingAssessment = JsonSerializer.Serialize(new
            {
                decision = "findings",
                note = "One bounded concern is presented for an author decision.",
                findings = new[]
                {
                    new
                    {
                        scope = "passage", title = "Deliberate fixture choice",
                        findings = "The first visible passage uses the deliberate fixture wording.",
                        recommendation = "Let the author decide whether to retain the fixture wording.",
                        severity = "note", passageIds = new[] { findingBatchPassageIds[0] }
                    }
                }
            }, CerebralJson.Options);
            var adoptedBoundedFinding = await dispatcher.ExecuteAsync(new("book.chapter.review.assess", CerebralJson.Element(new
            {
                bookId = batchedReviewBook.Id,
                chapterId = batchedPlan.ChapterId,
                chapterRevision = findingBatchGeneration.SinkArguments.GetProperty("chapterRevision").GetInt64(),
                passageIds = findingBatchPassageIds,
                allPassageIds = findingBatchGeneration.SinkArguments.GetProperty("allPassageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
                batchStartIndex = findingBatchGeneration.SinkArguments.GetProperty("batchStartIndex").GetInt32(),
                nextPassageIndex = findingBatchGeneration.SinkArguments.GetProperty("nextPassageIndex").GetInt32(),
                batchNumber = findingBatchGeneration.SinkArguments.GetProperty("batchNumber").GetInt32(),
                batchCount = findingBatchGeneration.SinkArguments.GetProperty("batchCount").GetInt32(),
                isFinalBatch = findingBatchGeneration.SinkArguments.GetProperty("isFinalBatch").GetBoolean(),
                assessment = boundedFindingAssessment
            })), new ToolExecutionContext(profile, "batched-finding-sink", "batched-finding-job"), default);
            var boundedAudits = JsonSerializer.Deserialize<List<BookChapterAuditEntry>>((await dispatcher.ExecuteAsync(
                new("book.chapter.audits", CerebralJson.Element(new { bookId = batchedReviewBook.Id, chapterId = batchedPlan.ChapterId, state = "open" })),
                new ToolExecutionContext(profile, "batched-finding-audits", "batched-finding-audits-job"), default)).Content, CerebralJson.Options)!;
            var declinedBoundedFinding = await dispatcher.ExecuteAsync(new("book.chapter.audit.resolve", CerebralJson.Element(new
            {
                bookId = batchedReviewBook.Id, chapterId = batchedPlan.ChapterId, auditId = boundedAudits.Single().Id,
                disposition = "declined", resolution = "The fixture author deliberately retains this wording."
            })), new ToolExecutionContext(profile, "batched-finding-decline", "batched-finding-decline-job"), default);
            var reviewAfterDecline = await dispatcher.ExecuteAsync(new("book.production.review", CerebralJson.Element(new
            {
                bookId = batchedReviewBook.Id
            })), new ToolExecutionContext(profile, "batched-after-decline", "batched-after-decline-job"), default);
            Check(findingBatch.Success && !findingBatchGeneration.SinkArguments.GetProperty("isFinalBatch").GetBoolean() &&
                  adoptedBoundedFinding.Success && declinedBoundedFinding.Success && reviewAfterDecline.Success &&
                  reviewAfterDecline.Generation!.SinkArguments.GetProperty("batchNumber").GetInt32() == 2,
                "declining a finding from an unchanged nonfinal batch advances review instead of re-auditing the same author decision");
            var reviewedBatches = 0;
            var sawBoundaryTail = false;
            while (true)
            {
                var beforeBatch = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                    CerebralJson.Element(new { bookId = batchedReviewBook.Id }), default))!;
                if (beforeBatch.NextAction != "review-current-chapter") break;
                reviewedBatches++;
                var preparedBatch = await dispatcher.ExecuteAsync(new("book.production.review", CerebralJson.Element(new
                {
                    bookId = batchedReviewBook.Id
                })), new ToolExecutionContext(profile, $"batched-review-session-{reviewedBatches}", $"batched-review-job-{reviewedBatches}"), default);
                var batchGeneration = preparedBatch.Generation!;
                sawBoundaryTail |= batchGeneration.Prompt.Contains("boundary-tail", StringComparison.Ordinal);
                var adoptedBatch = await dispatcher.ExecuteAsync(new("book.chapter.review.assess", CerebralJson.Element(new
                {
                    bookId = batchedReviewBook.Id,
                    chapterId = batchedPlan.ChapterId,
                    chapterRevision = batchGeneration.SinkArguments.GetProperty("chapterRevision").GetInt64(),
                    passageIds = batchGeneration.SinkArguments.GetProperty("passageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
                    allPassageIds = batchGeneration.SinkArguments.GetProperty("allPassageIds").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
                    batchStartIndex = batchGeneration.SinkArguments.GetProperty("batchStartIndex").GetInt32(),
                    nextPassageIndex = batchGeneration.SinkArguments.GetProperty("nextPassageIndex").GetInt32(),
                    batchNumber = batchGeneration.SinkArguments.GetProperty("batchNumber").GetInt32(),
                    batchCount = batchGeneration.SinkArguments.GetProperty("batchCount").GetInt32(),
                    isFinalBatch = batchGeneration.SinkArguments.GetProperty("isFinalBatch").GetBoolean(),
                    assessment = cleanAssessment
                })), new ToolExecutionContext(profile, $"batched-review-sink-{reviewedBatches}", $"batched-review-job-{reviewedBatches}"), default);
                if (!adoptedBatch.Success) throw new Exception("Batched review assessment failed: " + adoptedBatch.Content);
                if (reviewedBatches > 8) throw new Exception("Batched review did not converge.");
            }
            var afterBatchedReview = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = batchedReviewBook.Id }), default))!;
            Check(batchedStory.Success && batchedPlanResult.Success && reviewedBatches > 1 && sawBoundaryTail &&
                  afterBatchedReview.ReviewedChapters == 1 && afterBatchedReview.NextAction == "export-completed-manuscript",
                "oversized chapters are audited through persisted bounded batches with an overlapping prior-passage tail");

            var guidanceBook = (BookSummary)(await commands.ExecuteAsync("books.create",
                CerebralJson.Element(new { title = "Guidance Target Fixture", projectId = "guidance-target", projectPath = root }), default))!;
            var guidancePlanResult = await dispatcher.ExecuteAsync(new("book.chapter.plan", CerebralJson.Element(new
            {
                bookId = guidanceBook.Id, number = 1, title = "A Natural Ending", targetWords = 1000,
                scenes = new[] { new { title = "Only scene", purpose = "Reach a natural ending without padding solely to hit an estimate.", targetWords = 1000 } }
            })), execution, default);
            var guidancePlan = JsonSerializer.Deserialize<BookChapterPlan>(guidancePlanResult.Content, CerebralJson.Options)!;
            var guidanceAppend = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = guidanceBook.Id, chapterId = guidancePlan.ChapterId, sceneId = guidancePlan.Scenes[0].Id,
                operationId = "guidance-natural-ending", content = Prose("natural-ending", 900)
            })), execution, default);
            var guidanceReceipt = JsonSerializer.Deserialize<BookChapterReceipt>(guidanceAppend.Content, CerebralJson.Options)!;
            var guidanceCompletion = await CompleteScene(guidanceBook.Id, guidancePlan.ChapterId, guidancePlan.Scenes[0].Id,
                "The saved movement has reached its natural ending without padding to the approximate target.");
            var guidanceStatus = JsonSerializer.Deserialize<BookChapterPlan>((await dispatcher.ExecuteAsync(new("book.chapter.status",
                CerebralJson.Element(new { bookId = guidanceBook.Id, chapterId = guidancePlan.ChapterId })), execution, default)).Content,
                CerebralJson.Options)!;
            Check(guidancePlanResult.Success && guidanceAppend.Success && guidanceReceipt.Status == "writing" &&
                  guidanceCompletion.PlannedWords == 1000 && guidanceCompletion.WrittenWords == 900 &&
                  guidanceCompletion.ChapterTargetWords == 1000 && guidanceCompletion.ChapterStatus == "complete" &&
                  guidanceStatus.Status == "complete" && guidanceStatus.WrittenWords == 900 && guidanceStatus.TargetWords == 1000 &&
                  guidanceStatus.Scenes.Single() is { Status: "complete", TargetWords: 1000 },
                "an explicit natural ending completes the scene while preserving advisory scene and chapter word targets");

            var chapterExportPreparationResult = await dispatcher.ExecuteAsync(new("book.export.prepare", CerebralJson.Element(new
            {
                bookId = created.Id, format = "markdown", path = "Exports/fixture-book.md"
            })), execution, default);
            if (!chapterExportPreparationResult.Success)
                throw new Exception("Chapter export preparation failed: " + chapterExportPreparationResult.Content);
            var chapterExportPreparation = JsonSerializer.Deserialize<BookExportPreparation>(chapterExportPreparationResult.Content, CerebralJson.Options)!;
            var chapterExport = await dispatcher.ExecuteAsync(new("book.export", CerebralJson.Element(new
            {
                bookId = created.Id, operationId = "fixture-book-export", format = chapterExportPreparation.Format,
                path = chapterExportPreparation.Path, replace = false, chapterSources = chapterExportPreparation.ChapterSources
            })), execution, default);
            var exported = JsonSerializer.Deserialize<BookExportReceipt>(chapterExport.Content, CerebralJson.Options)!;
            Check(chapterExportPreparationResult.Success && chapterExport.Success && File.Exists(exported.Path) && exported.Words == 900 &&
                  exported.ChapterSources.Count == 1 && exported.ChapterSources[0].ChapterId == plan.ChapterId &&
                  exported.ChapterSources[0].ChapterRevision > excerpt.ChapterRevision &&
                  exported.ChapterSources[0].PassageCount > 0 &&
                  exported.ChapterSources[0].Words == exported.Words &&
                  File.ReadAllText(exported.Path).Contains("## Chapter 1: The Glass Harbor", StringComparison.Ordinal),
                "an explicit export renders one SQLite snapshot and identifies the exact canonical chapter revision behind the artifact");
            var chapterExportRetry = await dispatcher.ExecuteAsync(new("book.export", CerebralJson.Element(new
            {
                bookId = created.Id, operationId = "fixture-book-export", format = chapterExportPreparation.Format,
                path = chapterExportPreparation.Path, replace = false, chapterSources = chapterExportPreparation.ChapterSources
            })), execution, default);
            var retriedExport = JsonSerializer.Deserialize<BookExportReceipt>(chapterExportRetry.Content, CerebralJson.Options)!;
            Check(chapterExportRetry.Success && retriedExport.Path == exported.Path &&
                  retriedExport.Utf8Bytes == exported.Utf8Bytes &&
                  retriedExport.ChapterSources.SequenceEqual(exported.ChapterSources),
                "an exact lost-ack export retry returns the durable receipt without touching the existing file again");
            var ownerChapterExport = (BookExportReceipt)(await commands.ExecuteAsync("books.chapter.export.exact",
                CerebralJson.Element(new
                {
                    bookId = created.Id, chapterId = plan.ChapterId, operationId = "native-fixture-chapter-export",
                    format = "markdown", path = "Exports/native-fixture-chapter.md", replace = false
                }), default))!;
            var ownerChapterExportRetry = (BookExportReceipt)(await commands.ExecuteAsync("books.chapter.export.exact",
                CerebralJson.Element(new
                {
                    bookId = created.Id, chapterId = plan.ChapterId, operationId = "native-fixture-chapter-export",
                    format = "markdown", path = "Exports/native-fixture-chapter.md", replace = false
                }), default))!;
            Check(File.Exists(ownerChapterExport.Path) && ownerChapterExport.Chapters == 1 &&
                  ownerChapterExport.ChapterSources.Single().ChapterId == plan.ChapterId &&
                  ownerChapterExportRetry.Path == ownerChapterExport.Path &&
                  ownerChapterExportRetry.Utf8Bytes == ownerChapterExport.Utf8Bytes &&
                  ownerChapterExportRetry.ChapterSources.SequenceEqual(ownerChapterExport.ChapterSources),
                "the owner chapter export prepares its source manifest inside the service and returns the durable receipt on retry");

            var ownerWholeExport = (BookExportReceipt)(await commands.ExecuteAsync("books.export.exact",
                CerebralJson.Element(new
                {
                    bookId = created.Id, operationId = "native-fixture-whole-export", format = "markdown",
                    path = "Exports/native-fixture-whole.md", replace = false
                }), default))!;
            var ownerWholeExportRetry = (BookExportReceipt)(await commands.ExecuteAsync("books.export.exact",
                CerebralJson.Element(new
                {
                    bookId = created.Id, operationId = "native-fixture-whole-export", format = "markdown",
                    path = "Exports/native-fixture-whole.md", replace = false
                }), default))!;
            Check(File.Exists(ownerWholeExport.Path) && ownerWholeExport.Chapters == 1 &&
                  ownerWholeExport.ChapterSources.SequenceEqual(ownerChapterExport.ChapterSources) &&
                  ownerWholeExportRetry.Path == ownerWholeExport.Path &&
                  ownerWholeExportRetry.Utf8Bytes == ownerWholeExport.Utf8Bytes &&
                  ownerWholeExportRetry.ChapterSources.SequenceEqual(ownerWholeExport.ChapterSources),
                "the owner whole-book export binds its internally prepared current revisions to one stable operation ID");

            string? changedOwnerOperationError = null;
            try
            {
                _ = await commands.ExecuteAsync("books.chapter.export.exact", CerebralJson.Element(new
                {
                    bookId = created.Id, chapterId = plan.ChapterId, operationId = "native-fixture-chapter-export",
                    format = "markdown", path = "Exports/native-fixture-chapter-changed.md", replace = false
                }), default);
            }
            catch (InvalidOperationException ex) { changedOwnerOperationError = ex.Message; }
            Check(changedOwnerOperationError?.Contains("bound to different inputs", StringComparison.OrdinalIgnoreCase) == true,
                "an owner export rejects reuse of a stable operation ID with changed inputs before writing another artifact");

            string? invalidOwnerOperationError = null;
            try
            {
                _ = await commands.ExecuteAsync("books.export.exact", CerebralJson.Element(new
                {
                    bookId = created.Id, operationId = "invalid owner operation", format = "markdown",
                    path = "Exports/native-invalid-operation.md", replace = false
                }), default);
            }
            catch (ArgumentException ex) { invalidOwnerOperationError = ex.Message; }
            Check(invalidOwnerOperationError?.Contains("operation ID", StringComparison.OrdinalIgnoreCase) == true,
                "an owner exact export requires the existing bounded stable operation-ID contract");

            var collision = await dispatcher.ExecuteAsync(new("book.export", CerebralJson.Element(new
            {
                bookId = created.Id, operationId = "fixture-book-export-collision", format = chapterExportPreparation.Format,
                path = chapterExportPreparation.Path, replace = false, chapterSources = chapterExportPreparation.ChapterSources
            })), execution, default);
            Check(!collision.Success && collision.Content.Contains("already exists", StringComparison.OrdinalIgnoreCase),
                "an existing export is not replaced without an explicit choice");
            _ = await commands.ExecuteAsync("books.chapter.summary", CerebralJson.Element(new
            {
                bookId = created.Id, chapterId = plan.ChapterId,
                summary = "The completed chapter now carries an updated continuity summary."
            }), default);
            var staleExport = await dispatcher.ExecuteAsync(new("book.export", CerebralJson.Element(new
            {
                bookId = created.Id, operationId = "fixture-book-export-stale", format = chapterExportPreparation.Format,
                path = chapterExportPreparation.Path, replace = true, chapterSources = chapterExportPreparation.ChapterSources
            })), execution, default);
            Check(!staleExport.Success && staleExport.Content.Contains("changed after export preparation", StringComparison.OrdinalIgnoreCase),
                "a changed canonical chapter revision rejects an old prepared export before replacing its artifact");

            var longBook = (BookSummary)(await commands.ExecuteAsync("books.create",
                CerebralJson.Element(new { title = "Three Hundred Page Fixture", projectId = "long-fixture", projectPath = root }), default))!;
            var longProductionStart = (BookProductionStatus)(await commands.ExecuteAsync("books.production.configure",
                CerebralJson.Element(new { bookId = longBook.Id, targetPages = 300, wordsPerPage = 250, chapterTargetWords = 2500 }), default))!;
            var longStory = await DesignStory(longBook.Id, "long-story-job");
            var longProductionAfterStory = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = longBook.Id }), default))!;
            Check(longProductionStart.TargetWords == 75_000 && longProductionStart.NextAction == "design-story" && longStory.Success &&
                  longProductionAfterStory.NextAction == "plan-next-chapter" && longProductionAfterStory.PlannedChapterGoal == 30,
                "the production ledger derives a 75,000-word target from the selected 300-page preset");
            for (var chapterNumber = 1; chapterNumber <= 30; chapterNumber++)
            {
                var chapterPlanResult = await dispatcher.ExecuteAsync(new("book.chapter.plan", CerebralJson.Element(new
                {
                    bookId = longBook.Id, number = chapterNumber, title = $"Segment {chapterNumber}", targetWords = 2500,
                    scenes = new[] { new { title = "Progression", purpose = $"Advance the distinct chapter {chapterNumber} conflict and outcome.", targetWords = 2500 } }
                })), execution, default);
                if (!chapterPlanResult.Success) throw new Exception("Long-book chapter plan failed: " + chapterPlanResult.Content);
                var chapterPlan = JsonSerializer.Deserialize<BookChapterPlan>(chapterPlanResult.Content, CerebralJson.Options)!;
                if (chapterNumber == 2)
                {
                    var continuationContextResult = await dispatcher.ExecuteAsync(new("book.chapter.context", CerebralJson.Element(new
                    {
                        bookId = longBook.Id, chapterId = chapterPlan.ChapterId,
                        focus = "Continue from the exact reviewed ending.", maxUtf8Bytes = 4096
                    })), execution, default);
                    var continuationContext = JsonSerializer.Deserialize<BookChapterContext>(continuationContextResult.Content, CerebralJson.Options)!;
                    Check(continuationContextResult.Success &&
                          continuationContext.PriorChapterEnding.Contains("c01p2-1249", StringComparison.Ordinal) &&
                          !continuationContext.PriorChapterEnding.Contains("c01p1-0", StringComparison.Ordinal),
                        "chapter drafting receives the exact tail of the latest prior passage instead of an older budget-filling excerpt");
                    var priorChapterCopy = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
                    {
                        bookId = longBook.Id, chapterId = chapterPlan.ChapterId, sceneId = chapterPlan.Scenes[0].Id,
                        operationId = "chapter-02-prior-copy", content = Prose("c01p2-", 1250)
                    })), execution, default);
                    Check(!priorChapterCopy.Success && priorChapterCopy.Content.Contains("previous chapter", StringComparison.OrdinalIgnoreCase),
                        "the transient SQL-backed admission scan rejects substantial prose copied from the immediately preceding chapter");
                }
                for (var part = 1; part <= 2; part++)
                {
                    var saved = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
                    {
                        bookId = longBook.Id, chapterId = chapterPlan.ChapterId, sceneId = chapterPlan.Scenes[0].Id,
                        operationId = $"chapter-{chapterNumber:D2}-part-{part}", content = Prose($"c{chapterNumber:D2}p{part}-", 1250)
                    })), execution, default);
                    if (!saved.Success) throw new Exception("Long-book passage save failed: " + saved.Content);
                }
                await CompleteScene(longBook.Id, chapterPlan.ChapterId, chapterPlan.Scenes[0].Id,
                    $"The two saved passages complete chapter {chapterNumber}'s distinct conflict and outcome.");
                var readyPlan = JsonSerializer.Deserialize<BookChapterPlan>((await dispatcher.ExecuteAsync(new("book.chapter.status", CerebralJson.Element(new
                {
                    bookId = longBook.Id, chapterId = chapterPlan.ChapterId
                })), execution, default)).Content, CerebralJson.Options)!;
                _ = await dispatcher.ExecuteAsync(new("book.chapter.audits", CerebralJson.Element(new
                {
                    bookId = longBook.Id, chapterId = chapterPlan.ChapterId, state = "open", limit = 20
                })), execution, default);
                foreach (var passageId in readyPlan.PassageIds)
                    _ = await dispatcher.ExecuteAsync(new("book.chapter.read", CerebralJson.Element(new
                    {
                        bookId = longBook.Id, chapterId = chapterPlan.ChapterId,
                        passageIds = new[] { passageId }, maxUtf8Bytes = 24 * 1024
                    })), execution, default);
                _ = await dispatcher.ExecuteAsync(new("book.chapter.similarity", CerebralJson.Element(new
                {
                    bookId = longBook.Id, chapterId = chapterPlan.ChapterId, minimumScore = 0.25, maximumFindings = 20
                })), execution, default);
                var reviewed = await dispatcher.ExecuteAsync(new("book.chapter.review.complete", CerebralJson.Element(new
                {
                    bookId = longBook.Id, chapterId = chapterPlan.ChapterId,
                    note = $"Deterministic fixture review for chapter {chapterNumber}; all active passage boundaries and open audits checked."
                })), execution, default);
                if (!reviewed.Success) throw new Exception("Long-book review receipt failed: " + reviewed.Content);
            }
            var longStatusResult = await dispatcher.ExecuteAsync(new("book.manuscript.status", CerebralJson.Element(new
            {
                bookId = longBook.Id
            })), execution, default);
            var longStatus = JsonSerializer.Deserialize<BookManuscriptStatus>(longStatusResult.Content, CerebralJson.Options)!;
            var longProduction = (BookProductionStatus)(await commands.ExecuteAsync("books.production.status",
                CerebralJson.Element(new { bookId = longBook.Id }), default))!;
            var extraChapter = await dispatcher.ExecuteAsync(new("book.chapter.plan", CerebralJson.Element(new
            {
                bookId = longBook.Id, number = 31, title = "Unwanted Epilogue", targetWords = 2500,
                scenes = new[] { new { title = "Accidental continuation", purpose = "This must not be admitted after production reaches its target.", targetWords = 2500 } }
            })), execution, default);
            var longExportPreparationResult = await dispatcher.ExecuteAsync(new("book.export.prepare", CerebralJson.Element(new
            {
                bookId = longBook.Id, format = "text", path = "Exports/three-hundred-page-fixture.txt"
            })), execution, default);
            if (!longExportPreparationResult.Success)
                throw new Exception("Long export preparation failed: " + longExportPreparationResult.Content);
            var longExportPreparation = JsonSerializer.Deserialize<BookExportPreparation>(longExportPreparationResult.Content, CerebralJson.Options)!;
            var longExportResult = await dispatcher.ExecuteAsync(new("book.export", CerebralJson.Element(new
            {
                bookId = longBook.Id, operationId = "three-hundred-page-fixture-export",
                format = longExportPreparation.Format, path = longExportPreparation.Path, replace = false,
                chapterSources = longExportPreparation.ChapterSources
            })), execution, default);
            var longExport = JsonSerializer.Deserialize<BookExportReceipt>(longExportResult.Content, CerebralJson.Options)!;
            Check(longStatusResult.Success && longStatus.ChapterCount == 30 && longStatus.CompleteChapters == 30 &&
                   longStatus.WrittenWords == 75_000 && longStatus.EstimatedPages == 300 && longStatus.NextChapterId is null &&
                   longProduction.State == "complete" && longProduction.ReviewedChapters == 30 && longProduction.NextAction == "export-completed-manuscript" &&
                   !extraChapter.Success && extraChapter.Content.Contains("not ready", StringComparison.OrdinalIgnoreCase) &&
                   longExportPreparationResult.Success && longExportResult.Success && longExport.Words == 75_000 && longExport.EstimatedPages == 300 &&
                   longExport.ChapterSources.Count == 30 &&
                   longExport.ChapterSources.Select(x => x.Number).SequenceEqual(Enumerable.Range(1, 30)) &&
                   longExport.ChapterSources.All(x => x.ReviewedRevision == x.ChapterRevision) &&
                   longExport.ChapterSources.Sum(x => x.Words) == longExport.Words && File.Exists(longExport.Path),
                 "the plugin persists, resumes, measures, and exports one revision-bound 30-chapter 75,000-word SQLite snapshot estimated at 300 pages");

            var rebuildBook = (BookSummary)(await commands.ExecuteAsync("books.create",
                CerebralJson.Element(new { title = "Rebuild Fixture", projectId = "rebuild", projectPath = root }), default))!;
            var rebuildPlan = JsonSerializer.Deserialize<BookChapterPlan>((await dispatcher.ExecuteAsync(new("book.chapter.plan", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, number = 1, title = "Recoverable Chapter", summary = "A complete chapter that can be safely rebuilt.", targetWords = 500,
                scenes = new[] { new { title = "Movement", purpose = "Complete one recoverable movement.", targetWords = 500 } }
            })), execution, default)).Content, CerebralJson.Options)!;
            var originalRebuildPassage = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId, sceneId = rebuildPlan.Scenes[0].Id,
                operationId = "rebuild-original", content = Prose("original-rebuild-", 500)
            })), execution, default);
            var originalRebuildReceipt = JsonSerializer.Deserialize<BookChapterReceipt>(originalRebuildPassage.Content, CerebralJson.Options)!;
            await CompleteScene(rebuildBook.Id, rebuildPlan.ChapterId, rebuildPlan.Scenes[0].Id,
                "The original movement is complete before exercising reversible chapter recovery.");
            var originalRebuildAudit = await dispatcher.ExecuteAsync(new("book.chapter.audit", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId, scope = "passage",
                title = "Recoverable fixture issue", findings = "This open finding must survive a cancelled full-chapter rebuild.",
                recommendation = "Rebuild the chapter or restore the original issue state.", severity = "major",
                passageIds = new[] { originalRebuildReceipt.PassageId }
            })), execution, default);
            var originalRebuildAuditRecord = JsonSerializer.Deserialize<BookChapterAudit>(originalRebuildAudit.Content, CerebralJson.Options)!;
            var beganRebuild = (BookChapterRebuildReceipt)(await commands.ExecuteAsync("books.chapter.rebuild.begin", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId, operationId = "chapter-one-recovery",
                reason = "Exercise reversible full-chapter recovery."
            }), default))!;
            var rebuildingStatus = (BookChapterPlan)(await commands.ExecuteAsync("books.chapter.status",
                CerebralJson.Element(new { bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId }), default))!;
            var rebuildingAudits = (IReadOnlyList<BookChapterAuditEntry>)(await commands.ExecuteAsync("books.chapter.audits",
                CerebralJson.Element(new { bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId, state = "all" }), default))!;
            var cancelledRebuild = (BookChapterRebuildReceipt)(await commands.ExecuteAsync("books.chapter.rebuild.cancel", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId, operationId = "chapter-one-recovery",
                reason = "Restore the preserved fixture after validating the recovery boundary."
            }), default))!;
            var restoredStatus = (BookChapterPlan)(await commands.ExecuteAsync("books.chapter.status",
                CerebralJson.Element(new { bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId }), default))!;
            var restoredAudits = (IReadOnlyList<BookChapterAuditEntry>)(await commands.ExecuteAsync("books.chapter.audits",
                CerebralJson.Element(new { bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId, state = "all" }), default))!;
            var summarizedRebuildChapter = (BookChapterPlan)(await commands.ExecuteAsync("books.chapter.summary", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId,
                summary = "The original movement remains canonical after the reversible recovery check and carries its unresolved audit forward."
            }), default))!;
            Check(originalRebuildPassage.Success && originalRebuildAudit.Success && beganRebuild.State == "active" && beganRebuild.PreservedPassages == 1 &&
                   rebuildingStatus.PassageIds.Count == 0 && rebuildingStatus.Status == "planned" &&
                   rebuildingAudits.Count == 1 && rebuildingAudits[0].State == "superseded" &&
                   cancelledRebuild.State == "cancelled" && restoredStatus.PassageIds.Count == 1 && restoredStatus.Status == "complete" &&
                   restoredAudits.Count == 1 && restoredAudits[0].State == "open" &&
                   summarizedRebuildChapter.Summary!.Contains("remains canonical", StringComparison.Ordinal),
                "a full-chapter rebuild preserves the manuscript and audit state, and cancellation atomically restores both");
            var exactCopyEdit = await dispatcher.ExecuteAsync(new("book.chapter.copyedit", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId, passageId = originalRebuildReceipt.PassageId,
                auditId = originalRebuildAuditRecord.Id, operationId = "rebuild-copyedit-proof",
                expectedText = "original-rebuild-1 original-rebuild-2", replacementText = "fixed-rebuild-1 original-rebuild-2"
            })), execution, default);
            var copyEditedExcerpt = (BookChapterExcerpt)(await commands.ExecuteAsync("books.chapter.read", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = rebuildPlan.ChapterId, passageIds = new[] { originalRebuildReceipt.PassageId }, maxUtf8Bytes = 32 * 1024
            }), default))!;
            Check(exactCopyEdit.Success && copyEditedExcerpt.Content.Contains("fixed-rebuild-1", StringComparison.Ordinal) &&
                  !copyEditedExcerpt.Content.Contains("original-rebuild-1 original-rebuild-2", StringComparison.Ordinal),
                "an audit-bound exact copy edit changes one known literal while retaining the durable passage");

            var gradualPlan = JsonSerializer.Deserialize<BookChapterPlan>((await dispatcher.ExecuteAsync(new("book.chapter.plan", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, number = 2, title = "Legacy Duplicate Recovery", summary = "Exercise bounded reduction of imported repeated boundaries.", targetWords = 500,
                scenes = new[]
                {
                    new { title = "Original", purpose = "Supply the baseline passage.", targetWords = 250 },
                    new { title = "Imported", purpose = "Supply the legacy passage repaired in bounded steps.", targetWords = 250 }
                }
            })), execution, default)).Content, CerebralJson.Options)!;
            var sharedOpening = Prose("legacy-shared-opening-", 90);
            var sharedTail = Prose("legacy-shared-tail-", 90);
            var baseline = sharedOpening + " " + Prose("baseline-middle-", 70) + " " + sharedTail;
            var imported = sharedOpening + " " + Prose("imported-middle-", 70) + " " + sharedTail;
            var baselineResult = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = gradualPlan.ChapterId, sceneId = gradualPlan.Scenes[0].Id,
                operationId = "gradual-baseline", content = baseline
            })), execution, default);
            var baselineReceipt = JsonSerializer.Deserialize<BookChapterReceipt>(baselineResult.Content, CerebralJson.Options)!;
            await CompleteScene(rebuildBook.Id, gradualPlan.ChapterId, gradualPlan.Scenes[0].Id,
                "The baseline movement is complete before the imported scene begins.");
            var safeImported = await dispatcher.ExecuteAsync(new("book.chapter.append", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = gradualPlan.ChapterId, sceneId = gradualPlan.Scenes[1].Id,
                operationId = "gradual-imported", content = Prose("initially-distinct-", 250)
            })), execution, default);
            var importedReceipt = JsonSerializer.Deserialize<BookChapterReceipt>(safeImported.Content, CerebralJson.Options)!;
            await CompleteScene(rebuildBook.Id, gradualPlan.ChapterId, gradualPlan.Scenes[1].Id,
                "The imported movement is complete before its repeated boundaries are repaired.");
            using (var legacy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = rebuildBook.DatabasePath }.ToString()))
            {
                legacy.Open(); using var update = legacy.CreateCommand();
                update.CommandText = "UPDATE chapter_passages SET content=$content,word_count=250 WHERE id=$id;";
                update.Parameters.AddWithValue("$content", imported); update.Parameters.AddWithValue("$id", importedReceipt.PassageId);
                update.ExecuteNonQuery();
            }
            var gradualAuditResult = await dispatcher.ExecuteAsync(new("book.chapter.audit", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = gradualPlan.ChapterId, scope = "transition", title = "Legacy repeated boundaries",
                findings = "The imported passage repeats both boundaries of the baseline passage.",
                recommendation = "Remove each repeated boundary through exact bounded edits.", severity = "major",
                passageIds = new[] { baselineReceipt.PassageId, importedReceipt.PassageId }
            })), execution, default);
            var gradualAudit = JsonSerializer.Deserialize<BookChapterAudit>(gradualAuditResult.Content, CerebralJson.Options)!;
            var beforeGradual = (BookSimilarityReport)(await commands.ExecuteAsync("books.chapter.similarity", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = gradualPlan.ChapterId, minimumScore = 0.1, maximumFindings = 20
            }), default))!;
            var gradualEdit = await dispatcher.ExecuteAsync(new("book.chapter.copyedit", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = gradualPlan.ChapterId, passageId = importedReceipt.PassageId,
                auditId = gradualAudit.Id, operationId = "gradual-remove-opening",
                expectedText = sharedOpening, replacementText = Prose("replacement-opening-", 30)
            })), execution, default);
            var afterGradual = (BookSimilarityReport)(await commands.ExecuteAsync("books.chapter.similarity", CerebralJson.Element(new
            {
                bookId = rebuildBook.Id, chapterId = gradualPlan.ChapterId, minimumScore = 0.1, maximumFindings = 20
            }), default))!;
            Check(gradualEdit.Success && beforeGradual.Findings.Count == 1 && afterGradual.Findings.Count == 1 &&
                  afterGradual.Findings[0].Score < beforeGradual.Findings[0].Score,
                "an audit-bound copy edit can measurably reduce legacy duplication in stages even while another repeated boundary remains");

            var deterministicAudit = (BookManuscriptAuditReport)(await commands.ExecuteAsync("books.manuscript.audit",
                CerebralJson.Element(new { bookId = productionBook.Id, maximumFindings = 50 }), default))!;
            Check(deterministicAudit.ChapterCount == 2 && deterministicAudit.UnassignedBeats == 0 &&
                  deterministicAudit.OutstandingBeats == 2 &&
                  deterministicAudit.Findings.Any(x => x.Code == "outstanding-story-beat"),
                "the whole-book audit finds unresolved structural state without loading full prose into an agent context");

            var denied = CerebralJson.Read<AgentProfile>(CerebralJson.Element(profile));
            denied.Capabilities.Remove("book.propose");
            var deniedResult = await dispatcher.ExecuteAsync(new("book.propose", CerebralJson.Element(new
            {
                bookId = created.Id, title = "Denied", body = "This must not be stored."
            })), execution with { Profile = denied }, default);
            Check(!deniedResult.Success, "the shared dispatcher enforces a plugin tool's declared capability");
            Console.WriteLine($"Service plugins: {checks} checks passed (real plugin-owned SQLite, no model or window).");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static string FindBookPackageDirectory()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var current = new DirectoryInfo(start);
            while (current is not null)
            {
                var candidate = Path.Combine(current.FullName, "src", "Cerebral.Books", "Reference", "StoryArchitectureLibrary.db");
                if (File.Exists(candidate)) return Path.GetDirectoryName(Path.GetDirectoryName(candidate))!;
                current = current.Parent;
            }
        }
        throw new FileNotFoundException("The bundled Pegasus Books story reference library was not found.");
    }

    private static string Prose(string stem, int words) => string.Join(' ', Enumerable.Range(0, words).Select(x => stem + x)) + ".";

    private sealed class FixtureHost(string dataDirectory, string packageDirectory) : IServicePluginHost
    {
        public string PluginId => "pegasus.books";
        public string PackageDirectory { get; } = packageDirectory;
        public string DataDirectory { get; } = dataDirectory;
        public List<(string Type, string? JobId, object? Data)> Events { get; } = [];
        public void Publish(string eventType, string? jobId, object? data) => Events.Add((eventType, jobId, data));
    }
}
