using System.Collections.Concurrent;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Books;

public sealed class BookToolExtension(BookLibrary library) : IToolExtension
{
    private const int MaximumToolContextBytes = 24 * 1024;
    private const int DefaultPersonalityContextBytes = 2 * 1024;
    private const int DefaultSituationalContextBytes = 16 * 1024;
    private const int MinimumContextBytes = 512;
    private readonly ConcurrentDictionary<ReviewKey, ReviewProgress> reviewProgress = new();
    private readonly ConcurrentDictionary<string, string> productionSteps = new(StringComparer.Ordinal);
    public IReadOnlyList<ToolDescriptor> Tools { get; } =
    [
        Tool("book.list", "List the configured Book Bibles and their opaque book IDs.", "book.read", [], new { }),
        Tool("book.inspect", "Inspect one Book Bible hierarchy and retrieve typed record IDs for bounded follow-up context.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID returned by book.list.") }),
        Tool("book.audience.status", "Read this book's configured reader-age, comprehension, narrative-richness, maturity, and explicit-content targets. Reading complexity and content maturity are independent.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID returned by book.list.") }),
        Tool("book.audience.readability", "Measure advisory English readability for the active manuscript or one exact chapter. The report includes sentence and vocabulary signals plus dialogue share; semantic richness and maturity still require review.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Optional exact chapter workflow ID.") }, ["book.audience.status", "book.chapter.status"]),
        Tool("book.audience.configure", "Save an explicit author-selected reader and content target. Use separate controls for comprehension, dialogue, description, concepts, maturity, violence, profanity, sexual content, and fright. Never infer explicit sexual content; it requires an adult profile and reader age.", "book.story.write",
            ["bookId", "minimumReaderAge", "maximumReaderAge", "readingComplexity", "vocabularyComplexity", "sentenceComplexity", "dialogueRichness", "descriptiveRichness", "conceptualDepth", "contentMaturity", "violence", "profanity", "sexualContent", "fright"],
            new { bookId = Text("Exact book ID."), minimumReaderAge = Integer(4, 120, "Youngest intended reader for comprehension."), maximumReaderAge = Integer(4, 120, "Oldest intended reader; use 120 for adult/open-ended."), readingComplexity = Enum("simple", "accessible", "balanced", "rich", "advanced", "custom"), vocabularyComplexity = Integer(1, 5, "Vocabulary complexity target."), sentenceComplexity = Integer(1, 5, "Sentence and syntax complexity target."), dialogueRichness = Integer(1, 5, "Layering, subtext, and distinctiveness of dialogue."), descriptiveRichness = Integer(1, 5, "Sensory and concrete detail for settings, situations, experiences, and objects."), conceptualDepth = Integer(1, 5, "Abstraction, inference, and thematic depth."), contentMaturity = Enum("all-ages", "teen", "mature", "adult"), violence = Enum("none", "mild", "intense", "graphic"), profanity = Enum("none", "mild", "strong"), sexualContent = Enum("none", "romance", "implied", "explicit"), fright = Enum("none", "mild", "intense", "graphic"), guidance = Text("Optional author-specific audience, accessibility, and content guidance.") }, ["book.audience.status"], ["book.audience.status"]),
        Tool("book.manuscript.status", "Read whole-book chapter, measured-word, target, estimated-page, and next-incomplete-chapter progress without loading prose.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID returned by book.list.") }),
        Tool("book.production.status", "Read the configured long-book target and the single next bounded production action. During story design or chapter planning it returns a bounded service-assembled brief containing the whole chapter map, detailed recent waypoints, prior ending, length-normalized story beats, and relevant accepted Book Bible context.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID returned by book.list.") }),
        Tool("book.production.outline", "Read one bounded window of the saved chapter map for outline audit. Begin with startChapter 1 and follow nextChapterNumber until null so every chapter is reviewed without truncating the middle of the book.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID returned by book.list."), startChapter = Integer(1, 10_000, "First chapter number in this window; defaults to 1."), chapterCount = Integer(1, 8, "Chapters in this window; defaults to 6."), maxUtf8Bytes = Integer(2048, 7 * 1024, "Maximum model-visible window size including room for its structured envelope.") }),
        Tool("book.story.status", "Read this book's selected story architecture from its SQLite Book Bible: premise, genre, tone, themes, ending direction, flexible arcs, beats, intensity, and optional chapter hints. Reference templates are guidance only and are not copied into this plan.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID returned by book.list.") }),
        Tool("book.story.outline", "Read one bounded window of the selected story arcs and beats. Begin with startArc 1 and follow nextArc until null when auditing the complete book; templates remain optional guides outside this selected architecture.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID returned by book.list."), startArc = Integer(1, 10_000, "One-based arc position; defaults to 1."), arcCount = Integer(1, 4, "Arcs in this window; defaults to 2."), maxUtf8Bytes = Integer(2048, 7 * 1024, "Maximum model-visible window size including room for its structured envelope.") }),
        Tool("book.story.beats", "Read every selected story beat with its durable chapter assignment, state, exact evidence, and a computed suggestion for still-unassigned beats. Suggestions are planning aids and never become canon by being read.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID."), plannedChapterGoal = Integer(1, 10_000, "Optional chapter goal used only to compute suggestions for unassigned beats.") }),
        Tool("book.story.beat.assign", "Save or update one author-approved story-beat assignment. Use planned before drafting, fulfilled only with exact active passage evidence, deferred when it remains intentionally open, or replaced for an explicitly approved alternative. Never infer approval from an accepted proposal or draft prose.", "book.story.write", ["bookId", "beatId", "chapterNumber", "state"],
            new { bookId = Text("Exact book ID."), beatId = Integer(1, int.MaxValue, "Exact beat ID returned by book.story.status, book.story.outline, or book.story.beats."), chapterNumber = Integer(1, 10_000, "Author-approved chapter assignment."), state = Enum("planned", "fulfilled", "deferred", "replaced"), note = Text("Optional decision, continuity note, or replacement explanation."), evidencePassageIds = new { type = "array", maxItems = 32, uniqueItems = true, items = Integer(1, int.MaxValue, "Exact active passage ID proving fulfillment.") } }, ["book.story.beats"], ["book.story.beats"]),
        Tool("book.story.plan", "Create this book's story architecture before completing its chapter outline. Save the plan actually chosen for this story, including main or character arcs, subplots, background threads, challenges, highs, lows, reversals, climax, and resolution. Story reference templates may inform the design but never become a mandatory framework. Existing architecture cannot be silently replaced.", "book.story.write", ["bookId", "premise", "genre", "tone", "themes", "endingDirection", "arcs"],
            new { bookId = Text("Exact book ID."), premise = Text("The central story idea, protagonist drive, conflict, stakes, and genre promise."), genre = Text("Genre and relevant subgenres."), tone = Text("Voice, emotional range, humor, darkness, and pacing intent."), themes = new { type = "array", minItems = 1, maxItems = 12, items = Text("A recurring thematic question or concern.") }, endingDirection = Text("The intended destination and emotional or plot resolution, with room for organic scene development."), arcs = new { type = "array", minItems = 1, maxItems = 12, items = new { type = "object", properties = new { title = Text("Arc title."), kind = Text("Flexible label such as main, character, subplot, background, progression, mystery, or custom."), summary = Text("Arc progression and purpose."), sequence = new { type = "number", minimum = 0, maximum = 10000 }, beats = new { type = "array", minItems = 1, maxItems = 24, items = new { type = "object", properties = new { title = Text("Beat title."), kind = Text("Flexible beat label such as setup, challenge, high, low, reversal, midpoint, climax, resolution, background, or custom."), summary = Text("What changes and why it matters."), sequence = new { type = "number", minimum = 0, maximum = 10000 }, intensity = Integer(0, 100, "Relative tension or emotional intensity."), chapterHint = Integer(1, 10000, "Optional preliminary chapter placement; omit when placement should remain open.") }, required = new[] { "title", "kind", "summary", "sequence", "intensity" }, additionalProperties = false } } }, required = new[] { "title", "kind", "summary", "sequence", "beats" }, additionalProperties = false } } }, ["book.reference.templates", "book.reference.read", "book.inspect"], ["book.production.status"]),
        Tool("book.production.plan", "Perform the one production-owned planning transition returned by book.production.status. The service supplies the exact next chapter number, configured word target, reviewed chapter chain, prior ending, and relevant Book Bible context. Base the title, summary, and three to five sequential scene contracts on that continuation brief; never jump ahead. The tool saves the full plan in SQLite and returns a compact receipt. Return final immediately after its receipt.", "book.chapter.write", ["bookId", "title", "summary", "scenes"],
            new { bookId = Text("Exact book ID."), title = Text("Chapter title continuing the returned planningContext, without a guessed number prefix."), summary = Text("Bounded chapter objective grounded in the returned planningContext."), scenes = new { type = "array", minItems = 3, maxItems = 5, items = new { type = "object", properties = new { title = Text("Distinct sequential scene title."), purpose = Text("Concrete continuation goal, conflict, turn, and outcome grounded in the returned prior ending and accepted canon.") }, required = new[] { "title", "purpose" }, additionalProperties = false } } }, ["book.production.status"], ["book.production.status"]),
        Tool("book.production.revise-plan", "Replace one unwritten planned chapter after a complete-outline review finds repetition, missing escalation, weak continuity, or failure to reach the saved ending direction. The service preserves the chapter number and word target, replaces its summary and three to five scene contracts in SQLite, and returns a compact receipt. Revise only one chapter per assignment.", "book.chapter.write", ["bookId", "chapterId", "title", "summary", "scenes"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact unwritten chapter workflow ID returned by the outline."), title = Text("Corrected title without a chapter-number prefix or suffix."), summary = Text("Corrected continuity objective and outcome."), scenes = new { type = "array", minItems = 3, maxItems = 5, items = new { type = "object", properties = new { title = Text("Distinct sequential scene title."), purpose = Text("Concrete goal, conflict, turn, and outcome that repairs the outline finding.") }, required = new[] { "title", "purpose" }, additionalProperties = false } } }, ["book.production.outline", "book.story.outline"], ["book.production.outline"]),
        Tool("book.production.rebalance", "Rebalance every unwritten planned chapter against the manuscript's measured remaining length while preserving its titles, purposes, order, and story destination. Chapter and scene targets are guides, not a framework; this prevents old estimates from forcing filler after the story runs longer or shorter than expected.", "book.chapter.write", ["bookId"],
            new { bookId = Text("Exact book ID.") }, ["book.production.status", "book.production.outline"], ["book.production.outline"]),
        Tool("book.production.draft", "Perform the one production-owned drafting transition returned by book.production.status. The service supplies the exact current chapter and scene IDs, a stable operation ID, and a 500-word installment target, then sends generated prose directly to the durable append sink. Return final immediately after its receipt.", "book.chapter.write", ["bookId"],
            new { bookId = Text("Exact book ID."), focus = Text("Optional refinement of the current scene's next beat; omit to use its saved purpose."), recordIds = new { type = "array", maxItems = 8, items = Text("Optional typed Book Bible record ID.") }, maxContextUtf8Bytes = Integer(1024, MaximumToolContextBytes, "Maximum assembled context size.") }, ["book.production.status"], ["book.production.status"]),
        Tool("book.production.review", "Perform the one production-owned semantic review returned by book.production.status. The service supplies the immutable completed chapter, plan, passage IDs, and transient similarity evidence in one bounded generation request, then validates and stores either concrete audit findings or a current clean-review receipt. Return final immediately after its receipt.", "book.chapter.audit", ["bookId"],
            new { bookId = Text("Exact book ID.") }, ["book.production.status"], ["book.production.status"]),
        Tool("book.context", "Assemble sanitized, bounded canonical Book Bible reference for a scene or decision. Accepted proposals are source decisions, not automatically injected canon; select an exact proposal ID only when its full decision text is needed.", "book.read", ["bookId", "focus", "lane"],
            new { bookId = Text("Exact book ID."), focus = Text("Current scene, question, or decision."), lane = new { type = "string", @enum = new[] { "personality", "situation", "general" } }, recordIds = new { type = "array", items = Text("Typed record ID returned by book.inspect."), maxItems = 8 }, maxUtf8Bytes = new { type = "integer", minimum = 512, maximum = MaximumToolContextBytes } }),
        Tool("book.lexicon.list", "Find canonical book-specific terms, aliases, definitions, types, and optional linked Book Bible entities without loading unrelated prose.", "book.read", ["bookId"],
            new { bookId = Text("Exact book ID."), query = Text("Optional term, alias, type, or definition fragment."), limit = Integer(1, 500, "Maximum entries to return.") }),
        Tool("book.lexicon.upsert", "Create or update one canonical book lexicon entry for a unique person, place, object, species, organization, concept, or custom term. A person may link to an exact entity:number record so personality and situational sections are retrieved with the term.", "book.story.write", ["bookId", "term", "kind", "definition"],
            new { bookId = Text("Exact book ID."), term = Text("Canonical spelling."), kind = Text("Flexible type such as person, place, object, species, organization, concept, or custom."), definition = Text("Short canonical usage and meaning."), aliases = new { type = "array", maxItems = 24, items = Text("Alternate spelling, title, nickname, or abbreviation.") }, entityRecordId = Text("Optional exact entity:number record ID for a character or other linked Book Bible entity.") }, ["book.inspect"], ["book.context"]),
        Tool("book.entity.create", "Create or recover one canonical Book Bible entity such as a character, location, species, organization, or object. Reusing the same kind and name returns the existing entity.", "book.story.write", ["bookId", "kind", "name"],
            new { bookId = Text("Exact book ID."), kind = Text("Flexible entity kind such as character, location, species, organization, or object."), name = Text("Canonical entity name."), notes = Text("Optional concise canonical identity note.") }),
        Tool("book.entity.section.upsert", "Create or update a named canonical section for an entity or the general Book Bible. Character sections may hold baseline personality, motives, stress behavior, fear, anxiety, relationships, voice, or other selectively retrieved context.", "book.story.write", ["bookId", "sectionKey", "title", "body"],
            new { bookId = Text("Exact book ID."), entityRecordId = Text("Optional exact entity:number record ID."), sectionKey = Text("Stable key such as personality-baseline, stress-response, fear, voice, relationship, location-rules, or custom."), title = Text("Readable section title."), body = Text("Canonical sectional context."), keywords = new { type = "array", maxItems = 32, items = Text("Retrieval keyword.") } }, ["book.entity.create"], ["book.context"]),
        Tool("book.propose", "Create a pending Book Bible proposal for author review. This never changes accepted canon by itself.", "book.propose", ["bookId", "title", "body"],
            new { bookId = Text("Exact book ID."), title = Text("Short proposal title."), body = Text("Proposed story fact, revision, or structured note."), targetId = Text("Optional exact kind:number record ID returned by book.inspect when revising an existing record. Omit for a new standalone proposal; never use the Book ID.") }),
        Tool("book.manuscript.audit", "Run a bounded deterministic whole-book audit over saved SQLite state. It reports missing summaries, status drift, pacing imbalance, unexpected script, substantial passage duplication, and unassigned or outstanding story beats without loading the whole manuscript into model context.", "book.chapter.audit", ["bookId"],
            new { bookId = Text("Exact book ID."), maximumFindings = Integer(1, 500, "Maximum findings returned; defaults to 200.") }),
        Tool("book.chapter.plan", "Create one durable SQLite-backed chapter and a sequential scene plan. The service allocates scene targets when targetWords is omitted from every scene. Prose belongs in the Book database, not the conversation.", "book.chapter.write", ["bookId", "number", "title", "targetWords", "scenes"],
            new { bookId = Text("Exact book ID."), number = Integer(1, 10000, "Chapter number."), title = Text("Chapter title."), summary = Text("Optional chapter objective or outline summary."), targetWords = Integer(500, 150000, "Measured prose target."), scenes = new { type = "array", minItems = 1, maxItems = 30, items = new { type = "object", properties = new { title = Text("Scene title."), purpose = Text("Scene goal, conflict, turn, and intended outcome."), targetWords = Integer(100, 150000, "Optional target; provide it for every scene or none.") }, required = new[] { "title", "purpose" }, additionalProperties = false } } }, ["book.inspect"]),
        Tool("book.chapter.status", "Read progress for an existing planned chapter. Use only the exact chapterId returned by book.chapter.plan or the chapterId field from book.inspect; a requested chapter number is not an ID. Plan an absent chapter before calling this tool.", "book.chapter.read", ["bookId", "chapterId"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact chapterId returned by production status, plan, or inspect. Never substitute the requested chapter number.") }, ["book.production.status", "book.inspect", "book.chapter.plan"], ["book.production.status", "book.inspect", "book.chapter.plan"]),
        Tool("book.chapter.context", "Assemble the current scene contract, recent manuscript ending, selected Book Bible context, and unresolved audit notes for an existing planned chapter. Use only an exact returned chapterId.", "book.chapter.read", ["bookId", "chapterId", "focus"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact chapterId returned by plan, status, or inspect; never guess from chapter number."), focus = Text("Current scene or revision focus."), recordIds = new { type = "array", maxItems = 8, items = Text("Optional typed Book Bible record ID.") }, maxUtf8Bytes = Integer(1024, MaximumToolContextBytes, "Maximum combined context size.") }, ["book.inspect", "book.chapter.plan", "book.chapter.status"], ["book.chapter.plan", "book.chapter.status"]),
        Tool("book.chapter.read", "Read bounded exact manuscript passages for continuity or audit. Omit passageIds to read the three most recent active passages. Valid requested passages are returned even when another requested ID is missing or superseded; inspect unavailablePassageIds instead of guessing replacements.", "book.chapter.read", ["bookId", "chapterId"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), passageIds = new { type = "array", maxItems = 8, items = Integer(1, int.MaxValue, "Passage ID.") }, maxUtf8Bytes = Integer(512, MaximumToolContextBytes, "Maximum excerpt size.") }, ["book.inspect", "book.chapter.status", "book.chapter.draft", "book.chapter.audits"], ["book.chapter.status", "book.chapter.draft", "book.chapter.audits"]),
        Tool("book.chapter.summary", "Save one concise durable continuity summary for an existing chapter after reading its active manuscript and plan. Record only established outcomes, character changes, unresolved threads, and the handoff to the next chapter; do not invent canon or use the original planning objective as proof that it occurred.", "book.chapter.write", ["bookId", "chapterId", "summary"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact existing chapter workflow ID."), summary = Text("Concise factual outcome summary grounded in the saved active passages.") }, ["book.chapter.status", "book.chapter.read"], ["book.chapter.read"]),
        Tool("book.chapter.audits", "List exact chapter audit IDs and states after status, repair, or compaction. Call this before recording, repairing, or resolving a finding so existing open audits are reused. A clean review is not an audit and must not be stored.", "book.chapter.read", ["bookId", "chapterId"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact chapterId returned by plan or inspect."), state = new { type = "string", @enum = new[] { "open", "resolved", "all" }, description = "Defaults to open." }, limit = Integer(1, 100, "Maximum audit records; defaults to 20.") }, ["book.chapter.status"]),
        Tool("book.chapter.draft", "Generate and append one short scene installment through a service-owned raw-text stage. Prefer several 300-600-word passes that reread the saved ending over one whole-scene response. The service returns only the compact append receipt to the conversation.", "book.chapter.write", ["bookId", "chapterId", "sceneId", "operationId", "focus", "targetWords"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), sceneId = Integer(1, int.MaxValue, "Exact current scene ID."), operationId = Text("Stable unique ID for this exact generated passage."), focus = Text("The next specific beat, boundary, and intended turn; do not restate beats already present in the recent excerpt."), targetWords = Integer(100, 600, "Approximate installment size; 300-600 words is preferred and scene completion remains organic."), recordIds = new { type = "array", maxItems = 8, items = Text("Optional typed Book Bible record ID.") }, maxContextUtf8Bytes = Integer(1024, MaximumToolContextBytes, "Maximum assembled chapter context size.") }, ["book.inspect", "book.chapter.plan", "book.chapter.status", "book.chapter.context"], ["book.chapter.context"]),
        Tool("book.chapter.scene.complete", "After drafting in this assignment, mark the current incomplete scene complete when its saved purpose has been achieved naturally before its approximate word target. This command cannot verify or repair prose and rejects a scene that is already complete.", "book.chapter.write", ["bookId", "chapterId", "sceneId", "reason"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), sceneId = Integer(1, int.MaxValue, "Exact current scene ID."), reason = Text("Concrete narrative outcome already present in the saved prose that makes another installment unnecessary.") }, ["book.chapter.status", "book.chapter.read", "book.chapter.draft"], ["book.chapter.draft"]),
        Tool("book.chapter.rewrite", "Generate a replacement for one passage or merge two adjacent same-scene passages through the raw-text stage. First list audits and supply the exact matching open audit ID. Create a concrete audit before invoking this tool when no matching finding exists. A missing, stale, or unrelated audit ID is rejected.", "book.chapter.write", ["bookId", "chapterId", "auditId", "passageIds", "operationId", "focus", "targetWords"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), auditId = Integer(1, int.MaxValue, "Exact matching open audit ID returned by book.chapter.audits."), passageIds = new { type = "array", minItems = 1, maxItems = 2, uniqueItems = true, items = Integer(1, int.MaxValue, "One passage to revise or two adjacent same-scene passages to merge in manuscript order.") }, operationId = Text("Stable unique ID for this exact generated repair and its audit."), focus = Text("Evidence-based repair finding and exact objective."), strategy = Enum("preserve", "fresh"), targetWords = Integer(100, 2000, "Approximate words for the complete replacement or merged passage."), recordIds = new { type = "array", maxItems = 8, items = Text("Optional typed Book Bible record ID.") }, maxContextUtf8Bytes = Integer(2048, MaximumToolContextBytes, "Maximum selected-passage and Book Bible context size.") },
            ["book.chapter.audits", "book.chapter.read"], ["book.chapter.read"], singleUsePerAssignment: true),
        Tool("book.chapter.copyedit", "Apply one audit-bound exact literal replacement inside an active passage without regenerating any surrounding prose. Use for spelling, encoding, punctuation, or similarly mechanical corrections when the expected and replacement text are known exactly. The service requires one exact occurrence and preserves all other characters.", "book.chapter.write", ["bookId", "chapterId", "passageId", "auditId", "operationId", "expectedText", "replacementText"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact chapter workflow ID."), passageId = Integer(1, int.MaxValue, "Exact active passage ID cited by the audit."), auditId = Integer(1, int.MaxValue, "Exact open audit ID authorizing this copy edit."), operationId = Text("Stable unique ID for this exact copy edit."), expectedText = Text("Exact literal text that must occur once in the active passage."), replacementText = Text("Exact replacement text; every other character is preserved.") },
            ["book.chapter.audits"], ["book.chapter.audits"]),
        Tool("book.chapter.rebuild.begin", "Begin an explicit full-chapter rebuild while preserving the current passages as superseded recovery material. The saved scene plan becomes writable from its first scene and normal production drafting resumes. Use only for an author-approved chapter-level repair; use book.chapter.rewrite for a bounded segment.", "book.chapter.write", ["bookId", "chapterId", "operationId", "reason"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact chapter workflow ID."), operationId = Text("Stable unique rebuild operation ID."), reason = Text("Author-approved chapter-level defect and recovery objective.") }, ["book.manuscript.audit", "book.chapter.status"], ["book.manuscript.audit"]),
        Tool("book.chapter.rebuild.cancel", "Cancel one active chapter rebuild and atomically restore its preserved original passages. Newly drafted rebuild passages remain superseded for audit history.", "book.chapter.write", ["bookId", "chapterId", "operationId", "reason"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact chapter workflow ID."), operationId = Text("Exact active rebuild operation ID."), reason = Text("Why the rebuild is being cancelled and the preserved chapter restored.") }, ["book.chapter.status"]),
        Tool("book.chapter.append", "Append one bounded prose passage to the current planned scene in the durable manuscript. Use a stable operationId so a retry cannot duplicate the passage. The result is a compact progress receipt, not the prose.", "book.chapter.write", ["bookId", "chapterId", "sceneId", "operationId", "content"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), sceneId = Integer(1, int.MaxValue, "Current scene ID."), operationId = Text("Stable unique ID for this exact append."), content = Text("25 or more words of manuscript prose."), minimumWords = Integer(25, 1000, "Optional service-owned generation floor."), maximumWords = Integer(100, 1000, "Optional service-owned generation ceiling. Omit for an ordinary direct append.") }, ["book.chapter.draft"], ["book.chapter.draft"], modelVisible: false),
        Tool("book.chapter.review.assess", "Validate and adopt one service-prepared chapter review batch. This service-owned sink is not a model action.", "book.chapter.audit", ["bookId", "chapterId", "chapterRevision", "passageIds", "allPassageIds", "batchStartIndex", "nextPassageIndex", "batchNumber", "batchCount", "isFinalBatch", "assessment"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Prepared chapter workflow ID."), chapterRevision = Integer(1, int.MaxValue, "Prepared workflow revision."), passageIds = new { type = "array", minItems = 1, maxItems = 64, uniqueItems = true, items = Integer(1, int.MaxValue, "Exact passage ID visible in this bounded review batch.") }, allPassageIds = new { type = "array", minItems = 1, maxItems = 64, uniqueItems = true, items = Integer(1, int.MaxValue, "Exact full active passage snapshot.") }, batchStartIndex = Integer(0, 63, "Zero-based first newly reviewed passage index."), nextPassageIndex = Integer(1, 64, "Exclusive next passage index after this batch."), batchNumber = Integer(1, 64, "One-based review batch number."), batchCount = Integer(1, 64, "Total bounded review batches for this chapter revision."), isFinalBatch = new { type = "boolean", description = "True only for the final bounded review batch." }, assessment = Text("Strict JSON semantic review returned by the generation stage.") },
            ["book.production.review"], ["book.production.review"], modelVisible: false),
        Tool("book.chapter.audit", "Record one unresolved continuity, pacing, voice, repetition, transition, or structure defect against exact passages. List current audits first and reuse an existing matching audit. Never record a clean check, successful verification, or already-resolved issue as a new audit.", "book.chapter.audit", ["bookId", "chapterId", "scope", "title", "findings", "recommendation", "severity"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), scope = Enum("passage", "transition", "scene", "chapter"), title = Text("Concise unresolved defect title."), findings = Text("Concrete evidence of the unresolved defect; never a clean or resolved result."), recommendation = Text("Specific revision or merge needed to resolve the defect."), severity = Enum("note", "minor", "major", "blocking"), passageIds = new { type = "array", maxItems = 12, items = Integer(1, int.MaxValue, "Passage ID supporting the finding.") } }, ["book.chapter.read", "book.chapter.similarity", "book.chapter.audits"], ["book.chapter.read", "book.chapter.similarity"]),
        Tool("book.chapter.similarity", "Run one transient phrase-overlap scan across active chapter passages. The scan stores no word, phrase, or comparison index; findings are bounded evidence for the semantic auditor.", "book.chapter.audit", ["bookId", "chapterId"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), minimumScore = new { type = "number", minimum = 0.1, maximum = 1.0 }, maximumFindings = Integer(1, 100, "Maximum returned candidate pairs.") }, ["book.chapter.status", "book.chapter.read"], ["book.chapter.read"]),
        Tool("book.chapter.review.complete", "Record that one completed chapter passed a current bounded semantic review. Call similarity, read the relevant passages, list audits, and resolve every concrete defect first. Any later append, revision, or merge automatically makes this receipt stale.", "book.chapter.audit", ["bookId", "chapterId", "note"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Exact completed chapter workflow ID."), note = Text("Concise review coverage and result; never manuscript prose.") },
            ["book.chapter.status", "book.chapter.read", "book.chapter.audits", "book.chapter.similarity"], ["book.chapter.similarity"]),
        Tool("book.chapter.audit.resolve", "Resolve one exact open audit after an audit-bound revision or merge has been applied and independently verified. After the edit, list audits again, read every active passage attached to the finding, and rerun the transient similarity scan. Pre-edit evidence is cleared. A deliberate author-approved decline remains available through an explicit structured command, but is not inferred during an autonomous review.", "book.chapter.audit", ["bookId", "chapterId", "auditId", "disposition", "resolution"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), auditId = Integer(1, int.MaxValue, "Open audit ID."), disposition = Enum("repaired", "declined"), resolution = Text("What changed, or the author's reason for declining the finding.") },
            ["book.chapter.audits", "book.chapter.read", "book.chapter.similarity"], ["book.chapter.similarity"]),
        Tool("book.chapter.revise", "Replace one marked draft passage in the manuscript after reviewing its exact excerpt. Supply auditId when applying a recorded repair. This changes draft prose, not accepted Book Bible canon.", "book.chapter.write", ["bookId", "chapterId", "passageId", "operationId", "content"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), passageId = Integer(1, int.MaxValue, "Passage ID."), auditId = Integer(1, int.MaxValue, "Optional exact open audit ID authorizing this revision."), operationId = Text("Stable unique ID for this exact revision."), content = Text("Complete replacement prose for the passage."), minimumWords = Integer(25, 4000, "Optional service-owned floor for generated replacement prose."), maximumWords = Integer(100, 4000, "Optional service-owned ceiling for generated replacement prose.") }, ["book.chapter.rewrite"], ["book.chapter.rewrite"], modelVisible: false),
        Tool("book.chapter.merge", "Merge two adjacent marked passages from the same scene into one replacement. Read both first, use a stable operationId, and supply auditId when applying a recorded repair. Revise boundary passages separately.", "book.chapter.write", ["bookId", "chapterId", "firstPassageId", "secondPassageId", "operationId", "content"],
            new { bookId = Text("Exact book ID."), chapterId = Integer(1, int.MaxValue, "Chapter workflow ID."), firstPassageId = Integer(1, int.MaxValue, "Earlier adjacent passage ID."), secondPassageId = Integer(1, int.MaxValue, "Later adjacent passage ID."), auditId = Integer(1, int.MaxValue, "Optional exact open audit ID authorizing this merge."), operationId = Text("Stable unique ID for this exact merge."), content = Text("Complete merged replacement prose."), minimumWords = Integer(25, 4000, "Optional service-owned floor for generated merged prose."), maximumWords = Integer(100, 4000, "Optional service-owned ceiling for generated merged prose.") }, ["book.chapter.rewrite"], ["book.chapter.rewrite"], modelVisible: false),
        Tool("book.export.prepare", "Prepare one exact canonical manuscript snapshot without creating a file. The receipt supplies the normalized destination and ordered chapter revision manifest required by book.export.", "book.read", ["bookId", "format"],
            new { bookId = Text("Exact book ID."), format = Enum("markdown", "text"), path = Text("Optional exact destination inside the configured project root. Omit it for the canonical export path.") }, ["book.manuscript.status", "book.chapter.read"]),
        Tool("book.export", "Export exactly the canonical manuscript snapshot returned by book.export.prepare. Supply a stable operationId and the complete unchanged chapterSources manifest; a changed manuscript is rejected and an exact lost-ack retry returns the saved receipt.", "book.export", ["bookId", "operationId", "format", "chapterSources"],
            new { bookId = Text("Exact book ID."), operationId = Text("Stable unique ID for this exact export."), format = Enum("markdown", "text"), path = Text("Exact destination returned by book.export.prepare."), replace = new { type = "boolean", description = "Replace an existing export only when true." }, chapterSources = new { type = "array", minItems = 1, maxItems = 10_000, items = new { type = "object", properties = new { chapterId = Integer(1, int.MaxValue, "Exact chapter ID."), number = Integer(1, 10_000, "Chapter number."), chapterRevision = Integer(0, int.MaxValue, "Exact canonical chapter workflow revision."), reviewedRevision = new { type = new[] { "integer", "null" }, minimum = 0 }, passageCount = Integer(0, 100_000, "Active passage count."), words = Integer(0, 150_000, "Measured active words.") }, required = new[] { "chapterId", "number", "chapterRevision", "reviewedRevision", "passageCount", "words" }, additionalProperties = false } } }, ["book.export.prepare"], ["book.export.prepare"])
    ];

    public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var args = call.Arguments;
            if (call.Name == "book.chapter.draft") return Task.FromResult(Draft(args));
            if (call.Name == "book.chapter.scene.complete") return Task.FromResult(CompleteScene(args));
            if (call.Name == "book.production.draft") return Task.FromResult(ProductionDraft(args, context));
            if (call.Name == "book.production.review") return Task.FromResult(ProductionReview(args, context));
            if (call.Name == "book.chapter.review.assess") return Task.FromResult(AdoptProductionReview(args));
            if (call.Name == "book.production.plan") return Task.FromResult(ProductionPlan(args, context));
            if (call.Name == "book.production.revise-plan") return Task.FromResult(ReviseProductionPlan(args, context));
            if (call.Name == "book.production.rebalance") return Task.FromResult(RebalanceProduction(args));
            if (call.Name == "book.story.plan") return Task.FromResult(StoryPlan(args, context));
            if (call.Name == "book.chapter.rewrite") return Task.FromResult(Rewrite(args));
            if (call.Name == "book.chapter.audit.resolve") return Task.FromResult(ResolveAudit(args, context));
            if (call.Name == "book.chapter.rebuild.begin") return Task.FromResult(RebuildBegin(args));
            if (call.Name == "book.chapter.rebuild.cancel") return Task.FromResult(RebuildCancel(args));
            object value = call.Name switch
            {
                "book.list" => library.List(),
                "book.inspect" => library.Inspect(String(args, "bookId")),
                "book.audience.status" => library.AudienceProfile(String(args, "bookId")),
                "book.audience.readability" => library.AnalyzeReadability(String(args, "bookId"),
                    args.TryGetProperty("chapterId", out var readableChapter) && readableChapter.ValueKind == JsonValueKind.Number ? readableChapter.GetInt64() : null),
                "book.audience.configure" => library.ConfigureAudience(String(args, "bookId"), AudienceConfiguration(args)),
                "book.manuscript.status" => library.ManuscriptStatus(String(args, "bookId")),
                "book.production.status" => library.ProductionStatus(String(args, "bookId")),
                "book.production.outline" => library.ProductionOutline(String(args, "bookId"), OptionalInt(args, "startChapter", 1),
                    OptionalInt(args, "chapterCount", 6), OptionalInt(args, "maxUtf8Bytes", 7 * 1024)),
                "book.story.status" => library.StoryPlan(String(args, "bookId")) ?? (object)new { configured = false },
                "book.story.outline" => library.StoryOutline(String(args, "bookId"), OptionalInt(args, "startArc", 1),
                    OptionalInt(args, "arcCount", 2), OptionalInt(args, "maxUtf8Bytes", 7 * 1024)),
                "book.story.beats" => library.StoryBeatMap(String(args, "bookId"), args.TryGetProperty("plannedChapterGoal", out var goal) && goal.ValueKind == JsonValueKind.Number ? goal.GetInt32() : null),
                "book.story.beat.assign" => library.AssignStoryBeat(String(args, "bookId"), Long(args, "beatId"), Int(args, "chapterNumber"), String(args, "state"), Optional(args, "note"), Longs(args, "evidencePassageIds")),
                "book.context" => Context(args, context.Profile),
                "book.lexicon.list" => library.ListLexicon(String(args, "bookId"), Optional(args, "query"), OptionalInt(args, "limit", 200)),
                "book.lexicon.upsert" => library.UpsertLexicon(String(args, "bookId"), String(args, "term"), String(args, "kind"), String(args, "definition"), Strings(args, "aliases"), Optional(args, "entityRecordId")),
                "book.entity.create" => library.CreateEntity(String(args, "bookId"), String(args, "kind"), String(args, "name"), Optional(args, "notes")),
                "book.entity.section.upsert" => library.UpsertEntitySection(String(args, "bookId"), Optional(args, "entityRecordId"), String(args, "sectionKey"), String(args, "title"), String(args, "body"), Strings(args, "keywords")),
                "book.propose" => library.Propose(String(args, "bookId"), String(args, "title"), String(args, "body"), Optional(args, "targetId")),
                "book.manuscript.audit" => library.AuditManuscript(String(args, "bookId"), OptionalInt(args, "maximumFindings", 200)),
                "book.chapter.plan" => library.PlanChapter(String(args, "bookId"), Int(args, "number"), String(args, "title"), Optional(args, "summary"), Int(args, "targetWords"), Scenes(args)),
                "book.chapter.status" => library.ChapterStatus(String(args, "bookId"), Long(args, "chapterId")),
                "book.chapter.context" => library.AssembleChapterContext(String(args, "bookId"), Long(args, "chapterId"), String(args, "focus"), Strings(args, "recordIds"), OptionalInt(args, "maxUtf8Bytes", 16 * 1024)),
                "book.chapter.read" => ReadChapter(args, context),
                "book.chapter.summary" => library.SaveChapterContinuitySummary(String(args, "bookId"), Long(args, "chapterId"), String(args, "summary")),
                "book.chapter.audits" => ListAudits(args, context),
                "book.chapter.copyedit" => CopyEditChapter(args),
                "book.chapter.append" => AppendChapter(args),
                "book.chapter.audit" => library.RecordChapterAudit(String(args, "bookId"), Long(args, "chapterId"), String(args, "scope"), String(args, "title"), String(args, "findings"), String(args, "recommendation"), String(args, "severity"), Longs(args, "passageIds")),
                "book.chapter.similarity" => Similarity(args, context),
                "book.chapter.review.complete" => CompleteReview(args, context),
                "book.chapter.revise" => ReviseChapter(args),
                "book.chapter.merge" => MergeChapter(args),
                "book.export.prepare" => library.PrepareBookExport(String(args, "bookId"), String(args, "format"), Optional(args, "path")),
                "book.export" => library.ExportBookExact(String(args, "bookId"), String(args, "operationId"),
                    String(args, "format"), Optional(args, "path"), OptionalBool(args, "replace"), ExportSources(args)),
                _ => throw new ArgumentException("Unknown Book tool.")
            };
            return Task.FromResult(new ToolResult(true, JsonSerializer.Serialize(value, CerebralJson.Options)));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return Task.FromResult(new ToolResult(false, ex.Message)); }
    }

    private ToolResult RebuildBegin(JsonElement args)
    {
        var receipt = library.BeginChapterRebuild(String(args, "bookId"), Long(args, "chapterId"),
            String(args, "operationId"), String(args, "reason"));
        return new ToolResult(true, JsonSerializer.Serialize(receipt, CerebralJson.Options), CompleteAssignment: true);
    }

    private ToolResult RebuildCancel(JsonElement args)
    {
        var receipt = library.CancelChapterRebuild(String(args, "bookId"), Long(args, "chapterId"),
            String(args, "operationId"), String(args, "reason"));
        return new ToolResult(true, JsonSerializer.Serialize(receipt, CerebralJson.Options), CompleteAssignment: true);
    }

    private ToolResult CompleteScene(JsonElement args)
    {
        var receipt = library.CompleteChapterScene(String(args, "bookId"), Long(args, "chapterId"), Long(args, "sceneId"), String(args, "reason"));
        return new ToolResult(true, JsonSerializer.Serialize(receipt, CerebralJson.Options), CompleteAssignment: true);
    }

    private ToolResult RebalanceProduction(JsonElement args)
    {
        var receipt = library.RebalanceUnwrittenProductionChapters(String(args, "bookId"));
        return new ToolResult(true, JsonSerializer.Serialize(receipt, CerebralJson.Options), CompleteAssignment: true);
    }

    private ToolResult ProductionPlan(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId");
        var production = library.ProductionStatus(bookId);
        if (production.State != "active" || production.NextAction != "plan-next-chapter")
            throw new InvalidOperationException("Production is not ready to plan a new chapter. Refresh book.production.status and follow its exact nextAction.");
        ReserveProductionStep(context.JobId, "plan:" + bookId + ":" + String(args, "title"));
        var plan = library.PlanNextProductionChapter(bookId, String(args, "title"), String(args, "summary"), ProductionScenes(args));
        var receipt = new
        {
            saved = true,
            plan.ChapterId,
            plan.Number,
            plan.Title,
            plan.TargetWords,
            sceneCount = plan.Scenes.Count,
            plan.Status,
            message = "The full chapter plan is stored in the canonical Book database."
        };
        return new ToolResult(true, JsonSerializer.Serialize(receipt, CerebralJson.Options), CompleteAssignment: true);
    }

    private ToolResult StoryPlan(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId");
        try
        {
            var production = library.ProductionStatus(bookId);
            if (production.State == "active" && production.NextAction == "design-story")
                ReserveProductionStep(context.JobId, "story:" + bookId);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("no production target", StringComparison.OrdinalIgnoreCase)) { }
        var result = library.CreateStoryPlan(bookId, String(args, "premise"), String(args, "genre"), String(args, "tone"),
            Strings(args, "themes"), String(args, "endingDirection"), StoryArcs(args));
        var receipt = new
        {
            saved = true,
            result.BookId,
            arcCount = result.Arcs.Count,
            beatCount = result.Arcs.Sum(x => x.Beats.Count),
            message = "The selected story architecture is stored in the canonical Book database. Reference templates remain optional guidance."
        };
        return new ToolResult(true, JsonSerializer.Serialize(receipt, CerebralJson.Options), CompleteAssignment: true);
    }

    private ToolResult ReviseProductionPlan(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        ReserveProductionStep(context.JobId, "revise-plan:" + bookId + ":" + chapterId);
        var plan = library.RevisePlannedProductionChapter(bookId, chapterId, String(args, "title"),
            String(args, "summary"), ProductionScenes(args));
        var receipt = new
        {
            saved = true,
            revised = true,
            plan.ChapterId,
            plan.Number,
            plan.Title,
            plan.TargetWords,
            sceneCount = plan.Scenes.Count,
            message = "The corrected chapter waypoint is stored in the canonical Book database."
        };
        return new ToolResult(true, JsonSerializer.Serialize(receipt, CerebralJson.Options), CompleteAssignment: true);
    }

    private ToolResult ProductionDraft(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId");
        var production = library.ProductionStatus(bookId);
        if (production.State != "active" || production.NextAction != "draft-current-chapter" || production.CurrentChapterId is not { } chapterId)
            throw new InvalidOperationException("Production is not ready for a prose installment. Refresh book.production.status and follow its exact nextAction.");
        var plan = library.ChapterStatus(bookId, chapterId);
        var scene = plan.Scenes.FirstOrDefault(x => x.Status != "complete") ??
            throw new InvalidOperationException("The current production chapter has no incomplete scene.");
        var operationId = "production-" + chapterId + "-" + context.JobId;
        ReserveProductionStep(context.JobId, "draft:" + bookId + ":" + operationId);
        // Scene targets are guides, not a reason to pad a nearly complete movement. Keep the normal
        // 500-word cadence for open-ended work, but use one bounded 300-word closing pass when the
        // measured remainder is small. The sink still requires a complete sentence and natural beat.
        var remainingSceneWords = Math.Max(0, scene.TargetWords - scene.WrittenWords);
        var targetWords = remainingSceneWords <= 600 ? 300 : 500;
        var requestedFocus = Optional(args, "focus");
        var focus = requestedFocus ?? (scene.WrittenWords == 0
            ? scene.Purpose
            : $"Continue forward from the exact saved ending toward the next consequence and a natural closing beat. " +
              $"The original scene contract is: {scene.Purpose} This scene already has {scene.WrittenWords:N0} of its approximately " +
              $"{scene.TargetWords:N0} planned words saved. Treat its established setup, actions, dialogue, and decisions as past events; " +
              "do not replay or paraphrase them. If the contract is already fulfilled, show only the immediate consequence that hands off to the next planned scene.");
        return Draft(bookId, chapterId, scene.Id, operationId, focus, targetWords,
            Strings(args, "recordIds"), OptionalInt(args, "maxContextUtf8Bytes", 12 * 1024), completeAssignment: true, maxAttempts: 6);
    }

    private ToolResult ProductionReview(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId");
        var production = library.ProductionStatus(bookId);
        if (production.State != "active" || production.NextAction != "review-current-chapter" ||
            production.CurrentChapterId is not { } chapterId)
            throw new InvalidOperationException("Production is not ready for chapter review. Refresh book.production.status and follow its exact nextAction.");
        var recovered = library.CompleteResolvedReviewIfReady(bookId, chapterId,
            "Completed the final bounded review after every recorded finding was repaired or deliberately declined against the unchanged chapter revision.");
        if (recovered is not null)
            return new ToolResult(true, JsonSerializer.Serialize(recovered, CerebralJson.Options), CompleteAssignment: true);
        var review = library.PrepareChapterReview(bookId, chapterId);
        ReserveProductionStep(context.JobId, "review:" + bookId + ":" + chapterId + ":" + review.ChapterRevision);
        var reviewEvidence = new
        {
            chapter = new
            {
                review.Chapter.ChapterId,
                review.Chapter.Number,
                review.Chapter.Title,
                review.Chapter.Summary,
                review.Chapter.TargetWords,
                review.Chapter.WrittenWords,
                review.Chapter.Status,
                review.Chapter.Scenes
            },
            review.ChapterRevision,
            reviewBatch = new
            {
                review.BatchNumber,
                review.BatchCount,
                review.BatchStartIndex,
                review.NextPassageIndex,
                review.IsFinalBatch,
                visiblePassageIds = review.Manuscript.PassageIds,
                allPassageIds = review.AllPassageIds,
                boundaryTail = review.BatchStartIndex > 0
            },
            passageIds = review.Manuscript.PassageIds,
            manuscript = review.Manuscript.Content,
            similarity = review.Similarity,
            priorChapterEnding = review.PriorChapterEnding,
            nextChapterPlan = review.NextChapterPlan,
            storyContinuity = review.StoryContinuity,
            audience = review.Audience,
            readability = review.Readability,
            priorAuditDecisions = review.PriorAuditDecisions.Select(x => new
            {
                x.Id,
                x.Title,
                x.PassageIds,
                resolution = x.Resolution is { Length: > 600 } ? x.Resolution[..600] : x.Resolution
            })
        };
        const string assessmentShape = """{"decision":"clean|findings","note":"concise coverage and result","findings":[{"scope":"passage|transition|scene|chapter","title":"concise defect","findings":"specific evidence","recommendation":"specific repair","severity":"note|minor|major|blocking","passageIds":[1]}]}""";
        var prompt = $"""
            Review bounded batch {review.BatchNumber} of {review.BatchCount} from this completed chapter as a careful second-pass fiction auditor. Judge continuity from the prior chapter ending, duplicated events or wording, scene transitions, pacing, character motivation and voice, internal logic, clarity, whether this portion supports the saved chapter plan, and whether it consumes a later assigned beat early or fails an assigned current beat. Use the supplied next-chapter plan to protect the handoff boundary. Evaluate material alignment with the configured reader and content target: vocabulary and sentence comprehension, dialogue richness, descriptive and sensory detail for situations, experiences, settings, and objects, conceptual depth, maturity, violence, profanity, sexual-content, and fright boundaries. The supplied readability measurements are advisory English approximations; never demand flat prose or a rewrite solely to hit a numeric score. The supplied story, character, personality, and arc references are guides, not framework: do not demand a prescribed beat pattern, rewrite the author's chosen structure, or invent canon. Treat the transient whole-chapter similarity scan only as evidence to inspect, not an automatic defect.

            Return exactly one JSON object and no code fence, explanation, or surrounding prose. Use this shape:
            {assessmentShape}

            Use decision clean when there is no concrete, material defect worth changing in this batch, and then return an empty findings array. Use decision findings with one to three findings when repair is needed, ranked by impact. Every finding must cite one or more exact visible passage IDs and identify the specific facts or wording that cannot coexist. When the evidence supports more than one reasonable reading, return clean rather than enforcing a preference.

            This is a storage batch, not a story boundary. Unless isFinalBatch is true, later passages exist and may pay off an unresolved beat, so do not report that the batch itself lacks an ending, resolution, consequence, or later scene. A passage labeled boundary-tail is deliberately partial context for the transition into this batch; do not claim its omitted beginning is missing. Do not report mere preferences, template deviations, unconventional but coherent choices, or already-resolved concerns. Prior audit decisions are binding for unchanged prose; do not recreate or rename a declined or repaired concern. A revised passage justifies reopening a related concern only when you cite specific current text that makes the prior resolution no longer apply. Verify each passage's labeled scene ID before claiming that passages belong to the same scene, are consecutive, or should be merged.

            Immutable review evidence:
            {JsonSerializer.Serialize(reviewEvidence, CerebralJson.Options)}
            """;
        var sinkArguments = CerebralJson.Element(new
        {
            bookId,
            chapterId,
            chapterRevision = review.ChapterRevision,
            passageIds = review.Manuscript.PassageIds,
            allPassageIds = review.AllPassageIds,
            batchStartIndex = review.BatchStartIndex,
            nextPassageIndex = review.NextPassageIndex,
            batchNumber = review.BatchNumber,
            batchCount = review.BatchCount,
            isFinalBatch = review.IsFinalBatch
        });
        var generation = new ToolGenerationRequest(prompt, "book.chapter.review.assess", sinkArguments,
            ContentProperty: "assessment", MaxTokens: 1800, CompleteAssignment: true, MaxAttempts: 4);
        var receipt = JsonSerializer.Serialize(new
        {
            prepared = true,
            chapterId,
            review.ChapterRevision,
            review.BatchNumber,
            review.BatchCount,
            review.IsFinalBatch,
            passageCount = review.Manuscript.PassageIds.Count,
            manuscriptBytes = review.Manuscript.Utf8Bytes,
            similarityCandidates = review.Similarity.Findings.Count,
            message = review.IsFinalBatch
                ? "The service will validate the final bounded assessment and certify the unchanged chapter when clean."
                : "The service will validate this bounded assessment and persist the next review position when clean."
        }, CerebralJson.Options);
        return new ToolResult(true, receipt, Generation: generation);
    }

    private ToolResult AdoptProductionReview(JsonElement args)
    {
        var bookId = String(args, "bookId");
        var chapterId = Long(args, "chapterId");
        var chapterRevision = Long(args, "chapterRevision");
        var passageIds = Longs(args, "passageIds");
        var allPassageIds = Longs(args, "allPassageIds");
        var batchStartIndex = Int(args, "batchStartIndex");
        var nextPassageIndex = Int(args, "nextPassageIndex");
        var batchNumber = Int(args, "batchNumber");
        var batchCount = Int(args, "batchCount");
        var isFinalBatch = args.GetProperty("isFinalBatch").GetBoolean();
        library.ValidateChapterReviewSnapshot(bookId, chapterId, chapterRevision, allPassageIds);
        var prepared = library.PrepareChapterReview(bookId, chapterId);
        if (prepared.ChapterRevision != chapterRevision ||
            !prepared.Manuscript.PassageIds.SequenceEqual(passageIds) ||
            !prepared.AllPassageIds.SequenceEqual(allPassageIds) ||
            prepared.BatchStartIndex != batchStartIndex || prepared.NextPassageIndex != nextPassageIndex ||
            prepared.BatchNumber != batchNumber || prepared.BatchCount != batchCount || prepared.IsFinalBatch != isFinalBatch)
            throw new InvalidOperationException("The chapter review batch changed before its assessment was adopted. Refresh the bounded review and retry.");

        using var document = JsonDocument.Parse(String(args, "assessment"), new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow
        });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The chapter assessment must be one JSON object.");
        var allowed = new HashSet<string>(["decision", "note", "findings"], StringComparer.Ordinal);
        if (root.EnumerateObject().Any(x => !allowed.Contains(x.Name)))
            throw new ArgumentException("The chapter assessment contains an unsupported property.");
        var decision = ReviewText(root, "decision", 20);
        var note = ReviewText(root, "note", 2_000);
        if (decision is not ("clean" or "findings"))
            throw new ArgumentException("The chapter assessment decision must be clean or findings.");
        if (!root.TryGetProperty("findings", out var findingsElement) || findingsElement.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("The chapter assessment requires a findings array.");
        var findings = findingsElement.EnumerateArray().Select(ParseReviewFinding).ToArray();
        if (decision == "clean")
        {
            if (findings.Length != 0)
                throw new ArgumentException("A clean chapter assessment must have an empty findings array.");
            if (!isFinalBatch)
            {
                library.AdvanceChapterReview(bookId, chapterId, chapterRevision, allPassageIds,
                    batchStartIndex, nextPassageIndex);
                return new ToolResult(true, JsonSerializer.Serialize(new
                {
                    decision,
                    chapterId,
                    chapterRevision,
                    state = "reviewing",
                    note,
                    completedBatch = batchNumber,
                    batchCount,
                    nextAction = "review-current-chapter"
                }, CerebralJson.Options), CompleteAssignment: true);
            }
            var completed = library.CompleteChapterReview(bookId, chapterId,
                $"Completed {batchCount:N0} bounded review batch(es). Final batch: {note}",
                chapterRevision, allPassageIds);
            return new ToolResult(true, JsonSerializer.Serialize(new
            {
                decision,
                completed.ChapterId,
                completed.ChapterRevision,
                completed.State,
                completed.Note,
                nextAction = "refresh-production-status"
            }, CerebralJson.Options), CompleteAssignment: true);
        }
        if (findings.Length is < 1 or > 3)
            throw new ArgumentException("A findings assessment requires one to three concrete findings.");
        var passageSet = passageIds.ToHashSet();
        var audits = new List<BookChapterAudit>(findings.Length);
        foreach (var finding in findings)
        {
            if (finding.PassageIds.Length == 0 || finding.PassageIds.Distinct().Count() != finding.PassageIds.Length ||
                finding.PassageIds.Any(id => !passageSet.Contains(id)))
                throw new ArgumentException("Every review finding must cite distinct active passage IDs from the prepared chapter.");
            audits.Add(library.RecordChapterAudit(bookId, chapterId, finding.Scope, finding.Title,
                finding.Findings, finding.Recommendation, finding.Severity, finding.PassageIds));
        }
        library.AdvanceChapterReview(bookId, chapterId, chapterRevision, allPassageIds,
            batchStartIndex, nextPassageIndex);
        return new ToolResult(true, JsonSerializer.Serialize(new
        {
            decision,
            chapterId,
            chapterRevision,
            batchNumber,
            batchCount,
            note,
            findingCount = audits.Count,
            auditIds = audits.Select(x => x.Id).ToArray(),
            reviewBatchAdvanced = true,
            nextAction = "repair-current-chapter"
        }, CerebralJson.Options), CompleteAssignment: true);
    }

    private void ReserveProductionStep(string jobId, string operation)
    {
        var selected = productionSteps.GetOrAdd(jobId, operation);
        if (selected != operation)
            throw new InvalidOperationException("This assignment already performed its one bounded production action. Return a compact final receipt and let the next checklist run continue.");
    }

    private BookChapterExcerpt ReadChapter(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        var result = library.ReadChapterExcerpt(bookId, chapterId, Longs(args, "passageIds"), OptionalInt(args, "maxUtf8Bytes", 12 * 1024));
        var progress = reviewProgress.GetOrAdd(new(context.JobId, bookId, chapterId), _ => new());
        lock (progress.Gate) foreach (var id in result.PassageIds) progress.ReadPassageIds.Add(id);
        return result;
    }

    private IReadOnlyList<BookChapterAuditEntry> ListAudits(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        var result = library.ListChapterAudits(bookId, chapterId, Optional(args, "state") ?? "open", OptionalInt(args, "limit", 20));
        var progress = reviewProgress.GetOrAdd(new(context.JobId, bookId, chapterId), _ => new());
        lock (progress.Gate) progress.AuditsListed = true;
        return result;
    }

    private BookSimilarityReport Similarity(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        var result = library.AnalyzeChapterSimilarity(bookId, chapterId, OptionalDouble(args, "minimumScore", 0.25), OptionalInt(args, "maximumFindings", 20));
        var progress = reviewProgress.GetOrAdd(new(context.JobId, bookId, chapterId), _ => new());
        lock (progress.Gate) progress.SimilarityScanned = true;
        return result;
    }

    private BookChapterReviewReceipt CompleteReview(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        var key = new ReviewKey(context.JobId, bookId, chapterId);
        if (!reviewProgress.TryGetValue(key, out var progress))
            throw new InvalidOperationException("Review incomplete. Call book.chapter.audits, call book.chapter.read for every active passage, and call book.chapter.similarity in this assignment before retrying book.chapter.review.complete.");
        var plan = library.ChapterStatus(bookId, chapterId);
        lock (progress.Gate)
        {
            if (!progress.AuditsListed)
                throw new InvalidOperationException("Review incomplete. Call book.chapter.audits in this assignment before retrying book.chapter.review.complete.");
            var missing = plan.PassageIds.Where(id => !progress.ReadPassageIds.Contains(id)).ToArray();
            if (missing.Length != 0)
            {
                progress.SimilarityScanned = false;
                throw new InvalidOperationException("Review incomplete. Call book.chapter.read with passageIds [" +
                    string.Join(",", missing) + "] in this same assignment, inspect the returned prose, call book.chapter.similarity again, and then retry book.chapter.review.complete.");
            }
            if (!progress.SimilarityScanned)
                throw new InvalidOperationException("Review incomplete. Call book.chapter.similarity in this assignment before retrying book.chapter.review.complete.");
        }
        var receipt = library.CompleteChapterReview(bookId, chapterId, String(args, "note"));
        reviewProgress.TryRemove(key, out _);
        return receipt;
    }

    private BookChapterReceipt AppendChapter(JsonElement args)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        var minimumWords = args.TryGetProperty("minimumWords", out var minimum) && minimum.ValueKind == JsonValueKind.Number
            ? minimum.GetInt32() : (int?)null;
        var maximumWords = args.TryGetProperty("maximumWords", out var maximum) && maximum.ValueKind == JsonValueKind.Number
            ? maximum.GetInt32() : (int?)null;
        var result = library.AppendChapterPassage(bookId, chapterId, Long(args, "sceneId"), String(args, "operationId"), String(args, "content"), minimumWords, maximumWords);
        ClearReviewProgress(bookId, chapterId); return result;
    }

    private BookChapterReceipt ReviseChapter(JsonElement args)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        var minimumWords = args.TryGetProperty("minimumWords", out var minimum) && minimum.ValueKind == JsonValueKind.Number
            ? minimum.GetInt32() : (int?)null;
        var maximumWords = args.TryGetProperty("maximumWords", out var maximum) && maximum.ValueKind == JsonValueKind.Number
            ? maximum.GetInt32() : (int?)null;
        var result = library.ReviseChapterPassage(bookId, chapterId, Long(args, "passageId"), String(args, "operationId"), String(args, "content"), OptionalLong(args, "auditId"), minimumWords, maximumWords);
        ClearReviewProgress(bookId, chapterId); return result;
    }

    private BookChapterReceipt CopyEditChapter(JsonElement args)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        var result = library.CopyEditChapterPassage(bookId, chapterId, Long(args, "passageId"), Long(args, "auditId"),
            String(args, "operationId"), String(args, "expectedText"), String(args, "replacementText"));
        ClearReviewProgress(bookId, chapterId); return result;
    }

    private BookChapterReceipt MergeChapter(JsonElement args)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId");
        var minimumWords = args.TryGetProperty("minimumWords", out var minimum) && minimum.ValueKind == JsonValueKind.Number
            ? minimum.GetInt32() : (int?)null;
        var maximumWords = args.TryGetProperty("maximumWords", out var maximum) && maximum.ValueKind == JsonValueKind.Number
            ? maximum.GetInt32() : (int?)null;
        var result = library.MergeChapterPassages(bookId, chapterId, Long(args, "firstPassageId"), Long(args, "secondPassageId"), String(args, "operationId"), String(args, "content"), OptionalLong(args, "auditId"), minimumWords, maximumWords);
        ClearReviewProgress(bookId, chapterId); return result;
    }

    private ToolResult ResolveAudit(JsonElement args, ToolExecutionContext context)
    {
        var bookId = String(args, "bookId"); var chapterId = Long(args, "chapterId"); var auditId = Long(args, "auditId");
        var disposition = String(args, "disposition");
        if (disposition == "repaired")
        {
            var audit = library.ListChapterAudits(bookId, chapterId, "open", 100).SingleOrDefault(x => x.Id == auditId)
                ?? throw new InvalidOperationException("The selected open audit was not found. List current audits and use its exact ID.");
            if (!audit.HasAppliedRepair)
                throw new InvalidOperationException("This audit has no applied repair. Revise or merge its active passage before resolving it as repaired.");
            var key = new ReviewKey(context.JobId, bookId, chapterId);
            if (!reviewProgress.TryGetValue(key, out var progress))
                throw new InvalidOperationException("Repair verification incomplete. After the edit, list audits, read every active audit passage, and rerun similarity before resolving the finding.");
            lock (progress.Gate)
            {
                if (!progress.AuditsListed)
                    throw new InvalidOperationException("Repair verification incomplete. List current audits again after the edit.");
                var missing = audit.ActivePassageIds.Where(id => !progress.ReadPassageIds.Contains(id)).ToArray();
                if (missing.Length != 0)
                    throw new InvalidOperationException("Repair verification incomplete. Read the repaired audit's active passage IDs: " + string.Join(", ", missing) + ".");
                if (!progress.SimilarityScanned)
                    throw new InvalidOperationException("Repair verification incomplete. Rerun the transient chapter similarity scan after the edit.");
            }
        }
        var receipt = library.ResolveChapterAudit(bookId, chapterId, auditId, disposition, String(args, "resolution"));
        _ = library.CompleteResolvedReviewIfReady(bookId, chapterId,
            "Completed the final bounded review after every recorded finding was repaired or deliberately declined against the unchanged chapter revision.");
        reviewProgress.TryRemove(new(context.JobId, bookId, chapterId), out _);
        return new ToolResult(true, JsonSerializer.Serialize(receipt, CerebralJson.Options), CompleteAssignment: true);
    }

    private void ClearReviewProgress(string bookId, long chapterId)
    {
        foreach (var key in reviewProgress.Keys.Where(x => x.BookId == bookId && x.ChapterId == chapterId))
            reviewProgress.TryRemove(key, out _);
    }

    private readonly record struct ReviewKey(string JobId, string BookId, long ChapterId);
    private sealed class ReviewProgress
    {
        public object Gate { get; } = new();
        public HashSet<long> ReadPassageIds { get; } = [];
        public bool AuditsListed { get; set; }
        public bool SimilarityScanned { get; set; }
    }

    private BookContextResult Context(JsonElement args, AgentProfile profile)
    {
        var lane = String(args, "lane");
        var settings = Settings(profile);
        var configured = lane == "personality" ? settings.PersonalityContextTargetBytes : settings.SituationalContextTargetBytes;
        var maximum = args.TryGetProperty("maxUtf8Bytes", out var max) && max.ValueKind == JsonValueKind.Number ? max.GetInt32() : Math.Min(configured, MaximumToolContextBytes);
        maximum = Math.Clamp(maximum, MinimumContextBytes, MaximumToolContextBytes);
        var ids = args.TryGetProperty("recordIds", out var records) && records.ValueKind == JsonValueKind.Array
            ? records.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
        return library.AssembleContext(String(args, "bookId"), String(args, "focus"), lane, ids, maximum);
    }

    private ToolResult Draft(JsonElement args)
    {
        var bookId = String(args, "bookId");
        var chapterId = Long(args, "chapterId");
        var sceneId = Long(args, "sceneId");
        var operationId = String(args, "operationId");
        var focus = String(args, "focus");
        var targetWords = Int(args, "targetWords");
        return Draft(bookId, chapterId, sceneId, operationId, focus, targetWords, Strings(args, "recordIds"),
            OptionalInt(args, "maxContextUtf8Bytes", 12 * 1024));
    }

    private ToolResult Draft(string bookId, long chapterId, long sceneId, string operationId, string focus, int targetWords,
        IReadOnlyList<string> recordIds, int maximumContextUtf8Bytes, bool completeAssignment = false, int maxAttempts = 3)
    {
        if (targetWords is < 100 or > 600) throw new ArgumentOutOfRangeException(nameof(targetWords));
        var context = library.AssembleChapterContext(bookId, chapterId, focus, recordIds, maximumContextUtf8Bytes);
        if (context.CurrentScene is null) throw new InvalidOperationException("The chapter has no remaining planned scene.");
        if (context.CurrentScene.Id != sceneId)
            throw new InvalidOperationException($"The current planned scene is {context.CurrentScene.Id}, not {sceneId}. Refresh chapter status before drafting.");
        var prompt = $"""
            Write one polished scene installment of approximately {targetWords:N0} words and no more than {Math.Max(targetWords + 150, (int)Math.Ceiling(targetWords * 1.70)):N0} words. Return only manuscript prose with no heading, code fence, planning notes, receipt, or commentary. Continue from the exact saved ending when present; do not restart the scene, restate its setup, or repeat dialogue and decisions already shown. Advance only the requested next beat, use concrete setting, character desire, physical action, dialogue or interior response, and finish at a natural beat boundary in a complete sentence before the hard word ceiling. Apply the reader and content target embedded in the Book Bible context: preserve its intended comprehension level while honoring the independent dialogue, descriptive and sensory richness, conceptual depth, maturity, explicit-content, and graphic-content boundaries. Several short installments should grow the scene organically, so do not rush to finish the entire scene unless the supplied plan and measured progress show that its current purpose is satisfied. Preserve accepted canon and distinguish stable personality from the current pressure state. Do not invent a new accepted fact when the supplied context leaves it unresolved.

            Requested focus:
            {focus}

            Sanitized chapter context:
            {JsonSerializer.Serialize(context, CerebralJson.Options)}
            """;
        // Small local models can land past a requested prose target while still closing on the intended natural
        // beat. Keep a bounded tolerance rather than cutting off a coherent completion; the normal 500-word
        // production target remains capped at 850 words and is still far below a complete scene or chapter.
        var maximumWords = Math.Max(targetWords + 150, (int)Math.Ceiling(targetWords * 1.70));
        var minimumWords = Math.Max(25, (int)Math.Floor(targetWords * 0.65));
        var sinkArguments = CerebralJson.Element(new { bookId, chapterId, sceneId, operationId, minimumWords, maximumWords });
        var generation = new ToolGenerationRequest(prompt, "book.chapter.append", sinkArguments,
            MaxTokens: Math.Clamp(targetWords * 3, 384, 2400), CompleteAssignment: completeAssignment, MaxAttempts: maxAttempts);
        var receipt = JsonSerializer.Serialize(new
        {
            prepared = true,
            chapterId,
            sceneId,
            operationId,
            targetWords,
            contextBytes = System.Text.Encoding.UTF8.GetByteCount(prompt),
            message = "The service will generate ordinary prose and pass it directly to the validated append tool."
        }, CerebralJson.Options);
        return new ToolResult(true, receipt, Generation: generation);
    }

    private ToolResult Rewrite(JsonElement args)
    {
        var bookId = String(args, "bookId");
        var chapterId = Long(args, "chapterId");
        var requestedAuditId = OptionalLong(args, "auditId");
        var passageIds = Longs(args, "passageIds");
        var operationId = String(args, "operationId");
        var focus = String(args, "focus");
        var targetWords = Int(args, "targetWords");
        if (targetWords is < 100 or > 2000) throw new ArgumentOutOfRangeException(nameof(targetWords));
        var context = library.PrepareChapterRewrite(bookId, chapterId, requestedAuditId, passageIds, operationId, focus,
            Optional(args, "strategy") ?? "preserve", Strings(args, "recordIds"),
            OptionalInt(args, "maxContextUtf8Bytes", 16 * 1024));
        var auditId = context.Audit.Id;
        var sinkTool = context.Mode == "revise" ? "book.chapter.revise" : "book.chapter.merge";
        if (context.MinimumReplacementWords > 4_000)
            throw new InvalidOperationException("This completed scene cannot be safely regenerated within one bounded replacement. Use a smaller audit-bound copy edit or the chapter rebuild workflow.");
        var effectiveTargetWords = Math.Max(targetWords, context.MinimumReplacementWords);
        var maximumWords = Math.Max(effectiveTargetWords + 150, (int)Math.Ceiling(effectiveTargetWords * 1.25));
        var minimumWords = Math.Max(context.MinimumReplacementWords, (int)Math.Floor(effectiveTargetWords * 0.65));
        var sinkArguments = context.Mode == "revise"
            ? CerebralJson.Element(new { bookId, chapterId, passageId = passageIds[0], auditId, operationId, minimumWords, maximumWords })
            : CerebralJson.Element(new { bookId, chapterId, firstPassageId = passageIds[0], secondPassageId = passageIds[1], auditId, operationId, minimumWords, maximumWords });
        var sourceDirection = context.Strategy == "fresh"
            ? "The defective selected prose is deliberately omitted. Build a fresh replacement from the scene purpose, exact prior continuity, accepted canon, and audit constraints. Do not reconstruct the omitted passage or imitate its length and structure."
            : "Preserve every necessary fact, voice, and forward transition from the selected passage or passages. Synthesize one continuous replacement instead of concatenating or lightly paraphrasing the selected passages.";
        var prompt = $"""
            Produce the complete {context.Mode}d manuscript passage of approximately {effectiveTargetWords:N0} words, at least {minimumWords:N0} words, and no more than {maximumWords:N0} words for the supplied audit repair. Return only replacement manuscript prose with no heading, code fence, planning notes, receipt, or commentary. {sourceDirection} Apply the requested repair without changing accepted canon. When the focus identifies repeated beats, express each affected event, sensation, image, or decision once unless recurrence is explicitly required. Before returning, silently compare the replacement against the repair focus and remove any remaining duplication. The result replaces the selected text; it is not an addendum.

            Repair focus:
            {focus}

            Sanitized rewrite context:
            {JsonSerializer.Serialize(context, CerebralJson.Options)}

            Mandatory final repair constraints:
            {focus}
            These constraints override conflicting material in the selected draft. Remove any beat, phrase, or event the focus excludes instead of preserving it from the old passage. Do not advance into a later scene or planned beat. Return a complete sentence before the {maximumWords:N0}-word ceiling.
            """;
        var generation = new ToolGenerationRequest(prompt, sinkTool, sinkArguments,
            MaxTokens: Math.Clamp(effectiveTargetWords * 3, 512, 6000), CompleteAssignment: false, MaxAttempts: 3);
        var receipt = JsonSerializer.Serialize(new
        {
            prepared = true,
            mode = context.Mode,
            auditId,
            chapterId,
            passageIds,
            operationId,
            requestedTargetWords = targetWords,
            targetWords = effectiveTargetWords,
            minimumWords,
            contextBytes = System.Text.Encoding.UTF8.GetByteCount(prompt),
            message = "The service will generate ordinary replacement prose and pass it directly to the validated chapter repair tool."
        }, CerebralJson.Options);
        return new ToolResult(true, receipt, Generation: generation);
    }

    private static ReviewFinding ParseReviewFinding(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Every chapter review finding must be one JSON object.");
        var allowed = new HashSet<string>(
            ["scope", "title", "findings", "recommendation", "severity", "passageIds"], StringComparer.Ordinal);
        if (value.EnumerateObject().Any(x => !allowed.Contains(x.Name)))
            throw new ArgumentException("A chapter review finding contains an unsupported property.");
        if (!value.TryGetProperty("passageIds", out var passageIds) || passageIds.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Every chapter review finding requires a passageIds array.");
        var ids = passageIds.EnumerateArray().Select(x =>
        {
            if (x.ValueKind != JsonValueKind.Number || !x.TryGetInt64(out var id) || id < 1)
                throw new ArgumentException("Chapter review passage IDs must be positive integers.");
            return id;
        }).ToArray();
        if (ids.Length > 12)
            throw new ArgumentException("A chapter review finding can cite at most twelve passages.");
        return new(ReviewText(value, "scope", 20), ReviewText(value, "title", 200),
            ReviewText(value, "findings", 16_000), ReviewText(value, "recommendation", 16_000),
            ReviewText(value, "severity", 20), ids);
    }

    private static string ReviewText(JsonElement value, string name, int maximumLength)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(property.GetString()))
            throw new ArgumentException("The chapter assessment requires a non-empty " + name + ".");
        var result = property.GetString()!.Trim();
        if (result.Length > maximumLength)
            throw new ArgumentException("The chapter assessment " + name + " exceeds its bounded length.");
        return result;
    }

    private static BookAudienceConfiguration AudienceConfiguration(JsonElement value) => new(
        Int(value, "minimumReaderAge"), Int(value, "maximumReaderAge"), String(value, "readingComplexity"),
        Int(value, "vocabularyComplexity"), Int(value, "sentenceComplexity"), Int(value, "dialogueRichness"),
        Int(value, "descriptiveRichness"), Int(value, "conceptualDepth"), String(value, "contentMaturity"),
        String(value, "violence"), String(value, "profanity"), String(value, "sexualContent"),
        String(value, "fright"), Optional(value, "guidance"));

    private static BookAgentSettings Settings(AgentProfile profile)
    {
        if (!profile.PluginSettings.TryGetValue("pegasus.books", out var value) || value.ValueKind != JsonValueKind.Object)
            return new();
        var result = value.Deserialize<BookAgentSettings>(CerebralJson.Options) ?? new();
        if (result.PersonalityContextTargetBytes is < MinimumContextBytes or > MaximumToolContextBytes ||
            result.SituationalContextTargetBytes is < MinimumContextBytes or > MaximumToolContextBytes)
            throw new ArgumentException($"Pegasus Books agent context targets must be {MinimumContextBytes}-{MaximumToolContextBytes} UTF-8 bytes.");
        return result;
    }

    private static ToolDescriptor Tool(string name, string description, string capability, string[] required, object properties,
        string[]? prerequisiteTools = null, string[]? activationTools = null, bool modelVisible = true, bool singleUsePerAssignment = false) =>
        new(name, description, CerebralJson.Element(new { type = "object", properties, required, additionalProperties = false }), capability)
        { PrerequisiteTools = prerequisiteTools ?? [], ActivationTools = activationTools ?? [], ModelVisible = modelVisible,
            SingleUsePerAssignment = singleUsePerAssignment };
    private static object Text(string description) => new { type = "string", minLength = 1, maxLength = 64_000, description };
    private static object Integer(int minimum, int maximum, string description) => new { type = "integer", minimum, maximum, description };
    private static object Enum(params string[] values) => new { type = "string", @enum = values };
    private static string String(JsonElement value, string name) => value.GetProperty(name).GetString() ?? throw new ArgumentException(name + " is required.");
    private static string? Optional(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    private static int Int(JsonElement value, string name) => value.GetProperty(name).GetInt32();
    private static long Long(JsonElement value, string name) => value.GetProperty(name).GetInt64();
    private static long? OptionalLong(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number ? item.GetInt64() : null;
    private static int OptionalInt(JsonElement value, string name, int fallback) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number ? item.GetInt32() : fallback;
    private static double OptionalDouble(JsonElement value, string name, double fallback) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number ? item.GetDouble() : fallback;
    private static bool OptionalBool(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.True;
    private static IReadOnlyList<string> Strings(JsonElement value, string name) => value.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
    private static IReadOnlyList<long> Longs(JsonElement value, string name) => value.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray().Select(x => x.GetInt64()).ToArray() : [];
    private static IReadOnlyList<BookExportChapterSource> ExportSources(JsonElement value) =>
        value.GetProperty("chapterSources").EnumerateArray().Select(item => new BookExportChapterSource(
            Long(item, "chapterId"), Int(item, "number"), Long(item, "chapterRevision"),
            item.TryGetProperty("reviewedRevision", out var reviewed) && reviewed.ValueKind == JsonValueKind.Number
                ? reviewed.GetInt64() : null,
            Int(item, "passageCount"), Int(item, "words"))).ToArray();
    private static IReadOnlyList<(string Title, string Purpose, int? TargetWords)> Scenes(JsonElement value) => value.GetProperty("scenes").EnumerateArray().Select(x =>
        (String(x, "title"), String(x, "purpose"), x.TryGetProperty("targetWords", out var target) && target.ValueKind == JsonValueKind.Number ? (int?)target.GetInt32() : null)).ToArray();
    private static IReadOnlyList<(string Title, string Purpose)> ProductionScenes(JsonElement value) => value.GetProperty("scenes").EnumerateArray().Select(x =>
        (String(x, "title"), String(x, "purpose"))).ToArray();
    private static IReadOnlyList<(string Title, string Kind, string Summary, double Sequence,
        IReadOnlyList<(string Title, string Kind, string Summary, double Sequence, int Intensity, int? ChapterHint)> Beats)> StoryArcs(JsonElement value) =>
        value.GetProperty("arcs").EnumerateArray().Select(arc =>
            (String(arc, "title"), String(arc, "kind"), String(arc, "summary"), arc.GetProperty("sequence").GetDouble(),
                (IReadOnlyList<(string Title, string Kind, string Summary, double Sequence, int Intensity, int? ChapterHint)>)arc.GetProperty("beats").EnumerateArray().Select(beat =>
                    (String(beat, "title"), String(beat, "kind"), String(beat, "summary"), beat.GetProperty("sequence").GetDouble(), Int(beat, "intensity"),
                        beat.TryGetProperty("chapterHint", out var hint) && hint.ValueKind == JsonValueKind.Number ? (int?)hint.GetInt32() : null)).ToArray())).ToArray();

    private sealed class BookAgentSettings
    {
        public int PersonalityContextTargetBytes { get; set; } = DefaultPersonalityContextBytes;
        public int SituationalContextTargetBytes { get; set; } = DefaultSituationalContextBytes;
    }

    private sealed record ReviewFinding(string Scope, string Title, string Findings,
        string Recommendation, string Severity, long[] PassageIds);
}
