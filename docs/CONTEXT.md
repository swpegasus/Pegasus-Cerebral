# Context windows and continuation

## 2026-10-11 Cortex personal-context audit

The Codex Cortex route verified personal profile `me` loaded and exact-read the
canonical working/communication preference record revision 3. This is not proof
of Cerebral context use. Current Source shared settings revision 17 permits
native Cortex reads only from `project.pegasus-cerebral` and `knowledge.shared`,
and writes only to the project namespace; `knowledge.user` is excluded. The
current lead has Cortex tools but no `cortex.write` capability. A saved Source
workflow project has automatic retrieval/continuity disabled. Generic native
lookup hints and approved knowledge proposals exist, but there is no general
personal preference bootstrap or on/off/swappable personality preset. Keep
personal bodies out of public docs, starter packages and broad context dumps.
The next bounded integration attaches selected personal retrieval and the
optional compact personality preset only to the user-facing Cerebral agent.
Helpers, auditors, compactors and programming agents do not inherit that layer;
Cerebral may explicitly delegate relevant task constraints. Demonstrate canonical
preference updates and restart continuity through a separate scoped reviewed route.
See `.tmp/settings-local-binding-20261011/report.md` for the current UI checkpoint.


## 2026-10-11 recorded-artifact live checkpoint

The bounded historical-operation projection is now activated in Source. A fresh
local model wrote one exact 52-byte UTF-8 artifact, then answered a status-only
follow-up by reading that existing artifact; the follow-up did not rewrite,
build, install or present. The prepared historical index retained original event
coordinates. This is one real file/status continuation, not full autonomous
plugin-building or unbounded historical retention.

Final strict preservation observed `preview-local-01a129f7` revision 1 to 2
during model capacity adoption. The source increment path is identified, but
full pre/post profile bodies were not retained; do not infer that no other
profile field changed. That capacity-adoption behavior remains a follow-up.
See `.tmp/recorded-artifact-activation-20261011/report.md` for the exact evidence.


The rebuilt workflow route uses `Cerebral.Contracts.Context` and
`Cerebral.Engine.Context.ContextPlanner`. These interfaces are separate from
human transcript rendering. Collapsing activity does not remove model evidence.
The native workflow chat uses these shared contracts through its Worker harness.
The older legacy chat route retains its earlier context implementation.

## Contributions and measurements

A `ContextWindow` identifies a context revision and an exclusion revision. Its
contributions identify owner, semantic category, source revision, completeness,
priority and an optional exact-read handle. `Required` contributions are never
removed or summarized. `Optional` contributions can be omitted in ascending
priority groups, with explicit omission reasons. `Reducible` contributions may
be replaced by a validated checkpoint. A bounded excerpt sets `Complete=false`;
the original remains in its durable receipt.

`ContextPlanner.PrepareAsync(adapter, baseRequest, window, minimumResponseTokens,
cancellationToken)` renders and counts through the actual runtime adapter.
It never estimates tokens from bytes or characters. The returned prepared lease
is the same one used for generation; callers must dispose it. The default
minimum useful response is 64 tokens, capped by an explicitly smaller requested
response limit. The Worker raises this minimum to 256 for schema-constrained
actions. This compatibility entry preserves useful clamped generation for callers
that have disabled automatic compaction; desired and actual output remain distinct.

`PreparePreservingResponseAsync` is an additive planner entry for automatic
generation and automatic/idle compaction. It requires the prepared response to
satisfy both that useful minimum and the preparation's `DesiredResponseBudget`.
The adapter's measured desired budget may be smaller than the pre-load request
after a slot-capacity change. Required-only probes pin that measured desired
reserve, clear its percentage and preserve required input. If the required frame
cannot support that reserve, planning reports required overflow without spending
compactor inference. Optional sources may still be omitted before reducible
history is compacted. Exact current requests, tool evidence and source provenance
are not clipped or summarized.

The existing profile trigger defaults to 80% of **usable input capacity**:
effective context minus desired response, reasoning and safety reserves. It is
not 80% of the entire context. The default reduction remains 50% of history above
the required floor. A fresh checkpoint without new reducible history skips the
proactive trigger, but must still reserve the full measured desired output under
the automatic policy. Compaction generation itself keeps its fixed output
reservation, since a partial summary cannot be adopted.

- `Ready` includes the prepared lease, measured capacity and included sources.
- `NeedsCompaction` includes the full attempted input measurement after optional
  omissions. An independently measured required-only floor fit; no inference ran.
- `RequiredOverflow` reports the required floor or an output allocation that
  cannot fit without changing required input. It does not request compaction.

`ModelContextLimitException` carries `PreparedModelMetadata` from the adapter's
actual template/tokenization. Ordinary provider errors and cancellation are not
context pressure. Model capabilities remain enforced by the adapter: the initial
Worker workflow adapter accepts text and rejects unsupported native binary input.

## Durable compaction

`cerebral.host:generate` accepts an optional `context` alongside required
`messages`, output preferences, schema and selected tool names. The Worker adds
the frozen guidance and exact accepted user/assignment text. A preparation
rejection returns typed `{context: ContextProjection}` data without generation.
Successful inference returns generation, measured preparation, timing and context
projection data. An adapter error cannot be dispatched as a successful action.

`cerebral.host:compact` uses the same arguments. Compaction is a separate durable
effect, not a recursive agent loop. Admission freezes automatic enablement,
reduction percentage, selected local compactor profile, model binding and
instructions. The compactor has no tool grants. Missing or changed bindings fail
explicitly. Matching roles can use the same loaded model, and every unused lead
lease is released before compaction so a one-slot runtime can continue.

The private compactor receives one immutable relevance frame, captured from the
accepted request/assignment and Required current text before inference. The frame
is limited to 4,096 characters, with at most 1,024 per excerpt and explicit clipping
markers; it cannot replace, edit or elevate the exact owner context. Instructions
prioritize concrete relevant APIs, complete paths, uncertain effects and ordering
within the existing measured output allowance. This is relevance guidance, not a
semantic acceptance guarantee.

Each source slice is fitted using actual preparation. Character boundaries only
choose candidate slices; they are not token estimates. At most 16 completed
passes roll previous summaries into subsequent slices. Every pass must return
`Stop` without error. Length-limited, empty, uncertain or cancelled results cannot
be adopted. Usage records retain actual counts and missing counts remain null.

The host measures the complete next normal request before returning a candidate.
The configured reduction applies to working-history tokens above the required
floor, not to immutable instructions. Before/floor/after use the same required
input. The candidate must make normal generation fit and meet that reduction
target. Under automatic or idle policy, the complete next request must retain
its full measured desired response; a smaller clamped response is insufficient.
Explicit manual compaction with automatic policy disabled retains the compatibility
useful-response floor. Otherwise the previous checkpoint is retained.

Compaction reads a matching pending workflow response-balance preference for both
before and final preparation without consuming it. Replacements invalidate the
candidate after inference or final preparation. Current instructions, tool grants
and model budgets are also checked again after the final preparation. Normal
generation compares and consumes its captured preference atomically immediately
before inference, including an expected absence. Appearance, replacement, removal,
identity mismatch or expiry rejects the unused preparation without inference or
deleting the replacement preference.

`CompactData` contains checkpoint, before/after preparation metadata, pass count
and per-pass usage. The checkpoint's source mappings and effect identity are
host-created; the model supplies only summary text. Normal continuation renders
exact covered IDs/revisions, compaction effect and host-owned `SourceLocators`
separately from the fallible summary. Each locator preserves the contribution's
owner, category, opaque exact-read handle and original projection completeness.
These coordinates are counted in actual preparation. `ContextSourceReference`
identity equality and existing `ContextCheckpoint` constructors are unchanged.
The optional init property is empty for legacy stored checkpoints; missing
attribution is explicitly unknown, not inferred from summary text. New candidates
must supply the exact ordered host-derived map, including null handles and
`Complete=false`. `Complete` describes source projection, not summary fidelity.
Plugins validate candidates
using the pure Contracts `ContextValidation.ValidateCandidate` API and adopt them
through their normal revision-checked workflow transition. Keep verified checks,
retry counters, pending actions and authoritative artifact references outside
the generated summary. On adoption, remove covered reducible projections and
resume normal generation. Do not compact the same unchanged window repeatedly.

A prior checkpoint rolls into one locator; do not flatten every historical source
into each later summary. Its original document retains its earlier map. Earlier-turn
checkpoint handles use the accepted conversation's `history{eventId,offset}`;
current-run compaction effects use the current-run receipt reader. Provider handles
remain opaque and keep their provider-specific read route. Legacy roll-ups do not
invent a missing exact handle. Locators grant no access or authority.

The first history page also supplies a host-derived Required `historical-operations` contribution. Its `recordedArtifacts` index points to the latest complete file-destination or directory-ensure result among retained model-included rows; exact paths/hashes remain in those original rows. A later unscoped or uncertain outcome marks preceding facts with `uncertainAfterEventId`; only a new complete scoped result replaces its own recorded fact. Different kinds at one exact path retain distinct historical receipts without simultaneous applicability. Excluded results expose only omission counts. Every reference is regenerated after whole-row trimming, under eight entries and a complete serialized 8 KiB budget. The existing 512-event scan and 16-outcome cap do not guarantee unlimited retention. Missing rows or gaps establish neither absence nor permission to recreate/reinstall. Historical facts never populate current-run completion receipts or prove physical freshness; current state requires a permitted current observation when the request depends on it.

Normal baseline adoption now atomically appends an OnDemand `context.compaction`
event whose ID is the checkpoint ID, with the effect receipt and retained baseline.
Its real event sequence follows the current transactional journal head; the
baseline's source revision remains the admission-fixed coverage cutoff. Exact
completion retries append nothing. ID conflicts roll back all three effects.
Idle adoption retains its existing exact-ID event route. Current-run receipt
lookup remains bound to the accepted run; prior effects cannot be read through it.

If the exact adoption event is absent, the history tool may read only the exact
eligible legacy baseline of the accepted conversation. The checkpoint must have
no locators, a strictly earlier coverage cutoff and no event with that ID anywhere
in the journal, including future or foreign events. The bounded fallback is tagged
`retained-checkpoint-fallback`, returns `Sequence=0` (no original append event),
and carries `CheckpointCoverageThroughSequence` on every page plus the cutoff in
its JSON. The conversation harness validates this separate proof; ordinary event
pages cannot claim it. Corrupt, oversized, excluded or future events do not trigger
fallback. Legacy generations already overwritten without an exact event cannot be
reconstructed.

The complete normal baseline plus Required anchors must fit the existing 48 KiB
history result envelope. The 96 KiB checkpoint and 128-source admission limits also
include locator metadata. Reject overflow with the old checkpoint intact; never
clip an exact coordinate or Required source. The planner freezes both map and
coverage collections before preparation.

The host now checks for the shared SourceLocators checkpoint shape before opening
or creating journal data. It supports journal format 7, while opening legacy data
and preparing an idle candidate leave format 6 unchanged. Normal and idle adoption
mark format 7 inside the existing checkpoint/receipt/event or next-input transaction.
Invalid adoption and post-mark event collisions roll back the marker with the data;
duplicate completion neither replays nor downgrades it.

Actual old/new host constructors and checkpoint readers were exercised against
production-store SQLite fixtures. The preserved old host opens and reads legacy
format 6, but refuses format 7 before reading incompatible state, with the fixture
snapshot unchanged. The new host reads both formats and retains exact locators.
A new host with old shared Contracts fails actionably before creating a data
directory. Five cases passed 30 fixture assertions, including 11 production-store
SQLite checks. Actual assembly metadata still reports Shared Contracts 0.2.22.0
and the unchanged Engine SPI 1.0.0.0. Version equality alone is insufficient.

This admission check does not fence an already-open old writer or implement a
database downgrade. Quiesce the existing host before replacement. Strategy rollback
on a compatible host is separate from restoring an old host binary; never rewind
the database to erase newer confirmed effects. Quiesced Source host replacement is now verified at the development runtime
level: Worker, Chat and Configuration were published with one matching shared
checkpoint contract, while the existing A/B packages and owner data stayed in
place. The Worker checks the checkpoint contract before normal runtime startup
can create/open owner state, not only when EventJournal is constructed. Actual
mixed-binary startup tests passed 13 checks, including unchanged existing state;
positive tests used the existing native A/B packages. This detects the known
source-map shape mismatch, not every possible binary incompatibility.

After replacement, real pipe health and desktop control confirmed the fresh
Source owners, unchanged A/epoch 5 and local GPU paused. Read-only SQLite
comparison preserved 207 chat identities, 315 runs and message events, 6 answers,
17,204 confirmed effects, 28 checkpoints and all 12 Waiting requests. This is
Source runtime acceptance, not installed-product, clean-system or post-format-7
host downgrade acceptance. See
.tmp/coherent-source-activation-20261011/report.md and the earlier
.tmp/checkpoint-format-binary-admission-20261011/report.md.

The combined manifest is bounded to 128 unique sources. Accepted checkpoint
coverage is disjoint from live contributions. Exclusion revisions must match;
an older checkpoint cannot reintroduce excluded content. Source and checkpoint
bounds are admission limits, not evidence of semantic summary fidelity. A bounded
private GB10 before/after probe restored exact APIs and paths with the relevance
frame, but still omitted one permission qualification and resumed source attribution.
Host-owned ID/revision coordinates survived independently. The later native locator comparison
preserved the complete typed source map and improved attribution, but still omitted the
non-OS/process-sandbox qualification. Ordinary-runtime recovery comparisons answered without
reading that missing source, so automatic exact-detail recovery is not accepted.
Strict factual/semantic retention, automatic-threshold and full-scheduler acceptance remain open; see
`ENGINE-DIAGNOSTICS.md`. Explicit exclusion controls in the rebuilt UI remain pending.

Fresh exact history and receipt pages are Required current-turn reference contributions.
All pages in a chained history/receipt read stay exact through intervening preparation
and compaction. A schema-valid model decision other than another reference read releases
these consumed host-owned projections to Reducible; their original text and durable
source remain intact. Malformed, incomplete or unconfirmed model output cannot release
them. Prior-turn Required contributions and foreign provider-owned sources are unaffected.
Existing page, lookup, UTF-8, snapshot and state limits still apply. This lifetime rule
prevents a newly fetched qualification from immediately entering another lossy summary;
it cannot force the model to select or correctly use the source.

History and receipt projections now put lookup/outcome/bounds metadata in a compact
header, followed by the exact decoded page as reference text. The page is not parsed,
rewritten or nested in another JSON string. Unicode, path quotes, fragments and UTF-8
continuation coordinates remain exact; failed/Unknown outcomes never become success.
Seventeen deterministic checks cover this projection and its admission boundaries.
For one captured GB10 request, changing only this text using the actual formatter
reduced preparation input from 5,625 to 5,237 tokens (388 saved), while retaining the
full 3,072 response reserve. Both leases were released; no generation ran in that
comparison. A separate one-shot native follow-on from the exact previously
undispatched recovered request produced a faithful final proposal including the
non-OS/process-sandbox qualification and WorkingDirectory grants no access.
That explicit-retrieval control does not establish automatic missing-source selection
or ordinary workflow final commit. See
.tmp/compaction-recovered-continuation-native-20261011/report.md.

A failed exact schema selection retains its names and real host effect identity in
private harness state. Repeating the same selection, including a reordered batch,
receives at most two corrections without a duplicate catalog dispatch; a third unchanged
proposal stops visibly. Successful catalog progress clears that guard. Different selections
and real history reads remain available. Discovery selects tool names, not file paths;
retained conversation evidence uses the shown history coordinate and file access still
requires a real granted tool. No failed lookup creates a semantic execution receipt or
expands tool grants.

Full outcomes are stored in the existing `workflow_effect_results` table.
Chat and Programming share a compact model-facing receipt header. Source reads and
SDK contracts follow that header as ordinary text, preserving paths, quotes and
line breaks without an additional JSON string layer. Large source reads expose
complete lines and the next bounded range; duplicate reads of retained unchanged
ranges are corrected before execution. Confirmed action JSON is omitted from later
prompts because its exact request and outcome remain in the durable effect ledger.
Programming runs its accepted build once when an agent repeats retained source
or proposes a no-op edit after an unchecked edit. This supplies compiler diagnostics
without repeating the rejected action or treating the diagnostic build as completion;
unchanged failures cannot trigger another automatic build.
`jobs.workflow.receipt` provides bounded same-run receipt pages without loading
all earlier events. The equivalent `cerebral.host:receipt` workflow effect takes
`effectId`, `offset`, `limit` and optional `expectedRevision`; the runtime injects
the run identity and model arguments cannot choose another run. Programming's
receipt action requests 4 KiB pages and does not award verification credit for
reading them. Diagnostic lookup retains prior partial/uncertain data when
the provider has no newer evidence; an unknown effect is never replayed by lookup.

Known command tools keep successful model receipts small. Confirmed `file.write`
and `file.edit` receipts additionally expose the resulting `sha256` when it is a
valid complete hash; use it for the next `expectedSha256`. A receipt ID is an
operation identity, never a file hash. Partial or failed results do not supply a
confirmed postimage hash through this projection.

Failures retain an actionable immediate diagnostic rather than only an instruction
to fetch the full receipt. Plain admission messages are bounded to 512 characters.
Compiler failures retain up to four distinct diagnostic lines, each bounded to
512 characters, with repeated MSBuild project suffixes removed. The workflow bridge
extracts these before shortening a large provider payload, so incomplete retained
JSON cannot erase the immediate correction. The durable ledger keeps the admitted
bounded result and its truncation evidence; provider receipts or logs may supply
additional detail where available. A receipt lookup cannot recover bytes that its
provider never retained. Native process capture now drains both streams with a
bounded prefix and rolling tail (16,384 characters per stream), preserving final
compiler diagnostics after long warning output. If JSON escaping requires another
reduction, process serialization also preserves both ends and marks truncation.
This does not create an unbounded log or turn a failed exit into success.
Native exact text edits distinguish absent from ambiguous
matches and reject both before changing the file; matching and revision admission
remain strict. This projection does not manufacture missing execution evidence or
convert an uncertain outcome into a safe-to-retry failure.

The conversation harness specializes its output schema with bounded, inline
argument contracts for currently selected tools. This gives the native structured
decoder the real argument fields as well as supplying them in readable guidance.
An unselected tool must be described before generation may execute it. A merely
advertised tool can also be selected with an empty `arguments` object. This is a
schema lookup only: the host acknowledges the exact selection and returns to
generation without executing the tool. Actual execution requires another action
using its selected contract. The bounded generic execution fallback includes only
selected contracts that cannot be embedded, including root-relative `$ref` values,
so wrapping them does not break reference resolution. Host admission retains its
existing deferred-lookup compatibility; generation does not use that path to guess
argument shapes.
For those inline generation contracts, properties with a declared default must
be emitted explicitly. This prevents repeated omission of options such as file
collision policy. It does not supply their values or change the published tool
schema; a model still chooses the value and the host still admits every action.
Generation schemas remain guidance: ordinary host validation, uniqueness checks,
grants and execution admission still apply to every proposed action.

Successful tool providers may introduce bounded `RequiredSuccessfulTools`
completion milestones. The harness requires successful receipts after the
milestone was introduced, and a later failure invalidates an earlier pass. These
obligations survive context compaction and do not grant execution authority. The
tool wrapper preserves them alongside execution evidence. Repeated premature
final responses exhaust the ordinary bounded correction window. Generated desktop
presentation separately rechecks implementation, construction metadata and source
freshness, so a stale or inert scaffold cannot bypass a failed verification.

## Cortex failure projection and SDK discovery

The Cortex owner subsequently reported this contract implemented and installed
in signed Prod Alpha `1.2026.09.29.22.18.A`. On October 5 the current route here
returned receipt-first `OK <jid>` results and `FAIL <jid> <code>` results with
source-attributed execution/retry facts and detail/log availability. Structured
output remains available for machine consumers. The owner's bounded installed
acceptance report is at
`C:\CodexProjects\Pegasus Cortex\artifacts\validation\pao-compact-receipt-current.json`;
its signing/installer claims remain owner evidence. A harmless registered
`dotnet --version` call here returned a compact success receipt, followed by a
successful ordinary-user `job_log` lookup returning `10.0.401` from that exact
retained job. No Cerebral installer or installed application was changed by
this handoff.

The end user describes behavior, not SDK types or frameworks. Cerebral's built-in
`plugin.projects` and `plugin.contract` tools provide current source inventory,
exact public signatures and topic-specific guidance. The contract discovery
description maps persistence/settings to `storage`, sidebar entry to
`desktop-base`, draft access to `draft`, and starter UI to `new-conversation`.
The base topic explains that its `Environment` is the plugin host capability,
and directs persistence authors to the storage contract before implementation.
The storage topic distinguishes inherited environment access from direct
interface initialization. These are research aids; every execution still uses
ordinary grant, path and package checks. Verification of a component/output
directory now rejects it with a bounded exact admitted ancestor project root
when one is proven. It never verifies a different root automatically.

The following records the original reviewed contract and its boundaries:

The Cortex review recommends compact immediate failure information rather than
forcing help/log round trips to learn a rejected field or bound. Keep successful
command receipts small, retaining one retrievable receipt reference unless the
same reference is already exposed by the caller's effect/transport envelope.
The reference normally identifies the retained job; the idempotency RID is a
separate retry/reconciliation identity, not an additional mandatory display field.
Pre-admission failures must not invent a receipt. On failure expose:

- Stable category/code and the exact invalid field, where known.
- Required/admitted shape or the violated bound; never echo an entire request.
- Execution disposition established by the responsible layer: not dispatched,
  started with a known terminal outcome, partial, or unknown. A failed status
  alone cannot establish this. Include source-owned retry disposition: safe,
  after correction, reconcile first, or unsupported. Partial/unknown effects
  always require reconciliation before retry.
- One actionable correction. Compiler failures may add up to four distinct
  diagnostics with source locations. Bound each line and mark omitted details.
- Receipt/job identity, whether further logs exist, and the supported lookup.

For example, an admitted operation rejected before dispatch can be rendered as compact text:

```text
rejected · <code> · execution=not_dispatched · receipt=<id>
field=<name> · limit=<verified bound> · hint=<one correction>
log=available|empty|not_retained|route_unavailable|unknown
```

Unknown facts must remain unknown; do not fabricate a field, limit, execution
disposition, log or safe-retry promise. Do not replay a possibly executed effect
to obtain diagnostics. Generate help examples from the live operation contract
and validate them so help itself does not introduce another rejected call.
At the original review, Cerebral's bounded diagnostics above were implemented
and the local advertised Cortex job_log route was unavailable. The subsequent
Cortex owner update reports that route repaired. Availability must still be
reported by the actual retained operation, not inferred from help. Field limits
and full submitted-field sizes must be measured at the rejecting source,
without echoing argv/source contents.


## Owner native-continuity inspection and staged reference routing

Owner command `cortex.native-continuity.inspect` takes exactly one nonempty `conversationId`. Ordinary model/admin actors and duplicate/unknown arguments are rejected. Under the continuity lock, the host validates saved/frozen and current consent, namespace, profile and provider binding, performs one bounded native exact task read with cancellation/20-second timeout, validates complete coordinates/revision, then rechecks current authority/binding before returning. This saved-state diagnostic requires current lifecycle/write grants. Saved and provider revisions are independent with `writeReconciled=false`; uncertain writes are never marked confirmed or replayed. The final focused suite passed 101 deterministic/SQLite checks plus 15 admission/scheduler assertions; actual Source inspected confirmed native revisions 4 and 6.

WorkflowReferenceRouting emits a small hint from the actual granted tool names and read namespaces. Relevant Cortex guide/contract topics and exact copied SDK are fetched when needed. Personal aliases and project glossaries remain passive reference data and do not automatically enter every profile. Native asset owner access is separate from model discovery; no generic URI gateway/full catalog injection follows. See `.tmp/activated-source-continuity-20261011/report.md` for scoped Source evidence and remaining limits.
