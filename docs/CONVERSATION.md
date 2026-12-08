# Durable ordinary Chat

Status: the current private development Worker runs Conversation 1.0.8. The 1.0.9 source candidate has passed isolated CPU, package-loader and private SQLite verification; it has not been adopted or tested with a real model. Current runtime adoption, evidence tiers and remaining live cases are tracked in [DEVELOPMENT-STATUS.md](DEVELOPMENT-STATUS.md) and [COMPONENT-COORDINATION.md](COMPONENT-COORDINATION.md). This does not claim an update to the separate installed Windows service.

## Composition and ownership

The built-in module `pegasus.conversation` exposes the reusable
`pegasus.conversation:chat` agent harness. It depends on `cerebral.host` version
`1.2.0`. The harness is a pure state transition implementation; it does not own
processes, models, permissions, queues, files or persistence. The Worker composes it
through the same engine/module contract as other workflows.

New native Chat sends `jobs.workflow.submit` with a stable request ID and conversation
ID, exact profile/definition/version, visible user text and separate optional private
assignment. Model assembly labels that assignment as execution context while preserving its exact text; it is not another user message to acknowledge. Accepted work belongs to the service. Old sessions remain explicitly
available as previous chats; they are not silently rebound or duplicated in the new
journal. The composer is not a transport for plugin continuation instructions.

The optional input fields are `workingDirectory` (absolute, no automatic folder
creation), `projectId` (navigation metadata), `responseSharePercent` (5-50), and
up to eight distinct exact `requiredSuccessfulTools`. A required tool name grants
nothing and does not make an unavailable tool discoverable. It is a host-enforced
completion criterion: a generated final action is repaired until the current run
contains a successful receipt for each named tool or the existing bounded workflow
limits produce an honest failure.
The host measures the actual prepared request and enforces profile/model limits.
The desktop's `go@N` syntax updates the saved conversation response balance for
the submitted turn. This is a requested share, not a claim that every model has
that much available capacity.

## Bounded discovery and context

Every turn begins with the host's history and compact tool catalog. The engine
captures `ConversationSequence` in the same SQLite admission transaction before
appending that turn. The transport cannot supply this field. All historical reads
are pinned to this prior-event boundary and the saved conversation owner.

`cerebral.host:history` takes optional `beforeSequence` and `limit` (1-48).
The reply contains `context`, `hasOlder`, `beforeSequence`, `snapshotSequence`;
it is capped at 48 KiB. Reuse the advertised cursor to read older data. An exact
`eventId` plus UTF-8 `offset` instead reads a 4 KiB fragment of the immutable source
event. Fragments are not standalone JSON. They may be assembled only in order;
the reference never executes the old command again.

Human visibility and model inclusion are independent. Hidden assignments and
model-visible actual tool outcomes remain context. Excluded and Never-model events
are denied, including exact reads. Internal generation, context and catalog protocol
snapshots are compact references in historical projections, preventing recursive
replay of already-included context. Their source handles preserve explicit access
to original records. Attachment references are not decoded or misrepresented as
native image inference by this text-first Chat slice.

`cerebral.host:catalog` without names returns up to 64 concise permitted tool
descriptions. Supply `names` (1-8) for exact frozen input schemas. Saved and current
grants must both allow them; changed descriptors fail closed. Selecting new schemas
replaces the old selection. The harness uses `toolNames:[]` during generation
because its selected schemas already appear in the request. The host must not
inject the entire tool catalog a second time.

Historical contributions have `BeforeCurrentInput=true`: they follow leading system
guidance and precede the exact accepted current input. Current feedback follows
that input. A mixed historical/current checkpoint is a neutral reference summary;
placement derives from its covered sources and cannot be changed by the model.
Compaction preserves originals, cursors, grants, selected schemas and effect counters.
A measured overflow may compact reducible history; an unchanged failed projection
is not repeatedly compacted. Required current content is never silently discarded.

## Qualified 1.0.9 receipt and capacity changes

These source changes remain pending normal Worker adoption. They do not change the public SDK, the host's original receipt storage, or the seven existing saved workflow-definition versions.

The receipt reader accepts progress through advertised cursors instead of stopping after eight distinct receipt pages. A run permits 64 recognizable receipt proposals and 512 KiB of admitted requested data windows, with each window capped at the host's 16 KiB page limit. Malformed, refused and no-progress proposals count against attempts; an unrelated tool result does not reset the allowance. The window budget measures requested receipt data, not response-envelope bytes, model tokens or total conversation size. Confirmed receipt ranges are immutable. Uncertain ranges require their observed run revision, and a changed revision restarts at zero; reading them never repeats an effect or proves success.

Durable state has a separate 128 KiB UTF-8 bound. If the diagnostic for an actual state-capacity failure also exceeds that bound, the candidate produces a terminal omission record capped at 64 KiB. It retains exact workflow identity, omitted-state bytes/hash and bounded source/read coordinates while the host retains the original events and receipts. A fitting failure state is preserved exactly. The omission record cannot resume or be converted into execution or deliverable-success evidence.

Qualification includes deterministic harness checks, actual isolated package loading and private Engine/SQLite failure persistence. It does not establish live model inference, successful plugin creation or normal runtime adoption.

## Model actions and continuation

The model returns one complete schema-constrained action: direct final text, an
explicit blocked result, tool schema selection, semantic tool invocation, a question
set, exact receipt retrieval or a history read. Simple answers do not require tools
or delegation. Partial/length-limited JSON is not executable. Bounded repair may
request a smaller valid action; exhaustion reports the actual failure.

Tool failures feed back to the next model step. Confirmed outcomes retain their
receipt identity; uncertain effects hold according to the engine's existing policy.
The harness does not invent success or reset host attempt/time budgets.

Related necessary questions share one durable form, up to eight fields. Answers
use `jobs.workflow.answer`, the displayed question-set revision, a stable request
ID and field IDs. They resume the same run and never pass through editable composer
text. Reconnect queries that saved run before any retry.

Question fields retain their existing constructor and single-choice wire shape.
The optional `multiple:true` flag renders a checkbox group: one field can return
several exact offered choices together. A missing optional selection is omitted;
a required selection needs at least one choice. The existing string answer
envelope carries these selections as a JSON string array, validated for allowed
values, uniqueness and the 8192-character answer bound by Client, Store and
harness. Human/model-facing answer content contains an actual array, rather than
double-encoded JSON. Old fields omit the flag and remain single choice; existing
pending question intent is never guessed from a label or rewritten automatically.
Fresh model-generation schemas require explicit `required` and `multiple`
booleans plus a `description` on each field so answer necessity, presentation mode
and the information needed to decide are deliberate choices. Optional fields and choices that allow selecting none use `required:false`.
Admission remains compatible with retained older actions: omitted `required`
still means true, and omitted `multiple` still means single choice. Requested
explanations or comparison tables belong in the same field's `description`.

The optional `description` field (1-8192 characters) supplies a Markdown
explanation above the input, reusing the text-only message renderer for lists,
links and comparison tables before the user chooses an answer. Notes can be another
optional free-text field, with multiline entry and wrapping. The common CheckBox
style keeps multiple selections readable in both themes and supplies native toggle
and accessibility behavior. Refreshing the same question form preserves selections
and exact note text; accepted answers remove the form from the conversation page.
The model should use a structured question action for a decision it needs, with
concise labels and richer explanation in descriptions. A numbered reply refers
to the offered option rather than an invented quantity. Requests to disable
items mean reversible enable/disable state; they do not imply deletion or uninstall.

The optional Prompt Review plugin keeps the original request unchanged, presents
an editable interpretation, and shows the exact text range that changed. Refine
accepts an optional correction; sending the interpretation, sending the original,
putting it in the composer, and canceling are separate choices. The card content
uses its natural height inside the host's existing scrollable guidance viewport.
Late results and draft changes use the existing binding,
revision and cancellation guards. Each review resolves the configured prompt-clarifier's
current model and model-worker placement. Remote clarification uses the paired owner
route `workers.inference.generate`; missing clarifier configuration reports an actionable
error rather than silently falling back to the lead or a local GPU.

The optional Conversation Goal plugin displays the original accepted user
request and the latest eight later user messages or corrections from the existing
journal. Large messages are explicitly marked as excerpts. It does not synthesize
a new objective, replace the model's context, or maintain a second goal store.
Add goal correction appends editable text through the draft revision guard and
never submits or steers automatically. A workspace Goal action remains available
when a pending question hides the composer accessory.

Desktop plugin installation reviews show the exact package and version, current
state, intended install/update and enablement, dynamic library/data locations,
source and manifest paths, native trust and exclusive-provider effects. Correct
request preserves the current draft and appends editable correction instructions;
it does not approve, install, enable, or submit the package. Existing owner review
and immutable package fingerprint checks remain required. The owner-only desktop
control operation `interface.correct` invokes the same guarded correction handler
for the selected pending request and inspected package fingerprint; it returns a
composer result without approving installation or submitting a message.

## Navigation and native surface

Owner-only `conversations.recent` accepts `limit` (1-200, default40), optional
`beforeRow` and `snapshotRow`. It returns one compact summary per ordinary
conversation and `nextBeforeRow`. Reuse the snapshot while paging. SQL extracts
only bounded title, profile/project, latest run, status and update time; full run
state is not materialized for the sidebar. `conversations.get {id}` resolves an
exact conversation to the same summary without scanning the desktop's page cache.
Pins and project navigation accept these durable identities.

The native Chat mounts the shared workflow transcript/form/activity view inside the
existing composer, project/pin navigation and plugin surfaces. Activity starts
collapsed. Stop targets the accepted workflow. Steer and durable conversation rename
use owner-only commands below. Manual compaction uses the durable
`conversations.compact` owner command. It stores a one-time request against the
conversation revision without adding a prompt or model-context event. The next
accepted ordinary Chat turn consumes that request in the same transaction as run
admission, performs one measured compaction before its first model call, then loads
the normal catalog and processes the real owner input. Automatic measured compaction
remains active. Never send a legacy session command with a new workflow ID.

A successful measured compaction commits its validated checkpoint in the same SQLite
transaction as the confirmed effect receipt. Later turns receive that checkpoint as
their older-history baseline and page only events newer than its saved journal
boundary. The summary never replaces durable originals: covered event IDs remain
exact-readable. Failed, cancelled, uncertain, stale, malformed or insufficiently
reduced compaction leaves the prior checkpoint authoritative.

The command accepts `{requestId,definitionId,conversationId,
expectedConversationRevision}` and returns a stable retained receipt. An exact retry
returns that receipt without adding activity. A stale revision, active run, unknown
conversation or second pending request is rejected. Reconnect queries the pending
request before offering an explicit retry, so a lost response cannot create two
compactions or silently replace newer conversation state.

### Steering an active run

The version 1 owner command `jobs.workflow.steer` accepts
`{requestId,runId,text,assignmentText?}` and returns
`{requestId,runId,sequence,acceptedAt}`. Each text field is strict UTF-8, at most
8192 bytes; visible text must be nonblank. A run accepts at most 32 corrections and
64 KiB combined text. The receipt proves durable acceptance, not execution.
`WorkflowDefinitionDescriptor.SupportsSteering` advertises policy support; modules
default to false. Agents cannot impersonate this owner action, including with
administration grants.

Steering is appended transactionally to the run and journal, preserving visible
text and separate hidden assignment. It never changes the original submission,
grants, pending form, unknown-effect state or time/step/failure budgets. An exact
request-ID/payload retry returns its original receipt after completion or package
removal; changed input with the same ID conflicts. New steering on terminal or
stopping work is rejected.

At its next policy boundary, Chat includes each correction as exact required model
context. If generation was already in flight, its recorded response proposes no
executable action; Chat generates again with the correction. A tool intent already
committed as Prepared is not retracted by steering: it retains its identity and
actual result, then the next model step sees the correction. Use Stop to request
cancellation. Required questions still need answers; uncertain effects still need
reconciliation. Compaction is validated against its original source revision
before incorporating later corrections.

### Conversation titles and uncertain control requests

The version 1 owner command `conversations.rename` accepts
`{requestId,definitionId,conversationId,expectedTitleRevision,title}` and returns
`{conversationId,title,titleRevision}`. The dispatcher restricts this surface to
`pegasus.conversation:chat`. Titles permit 160 Unicode scalars / 640 UTF-8 bytes,
with no controls or line separators. Unrenamed summaries have TitleRevision=0;
each newly accepted rename increments it, including same-text updates. A stale
revision conflicts. An identical retry returns its saved receipt without reverting
a newer title. Title metadata and its receipt commit together; messages, model
context, workflow revision and event history do not change.

Native controls capture the service connection, conversation binding and exact
request before dispatch. Unconfirmed acceptance retains that payload and offers
**Retry pending action**; refresh does not resend it. Switching chats/connections
is blocked while an acknowledgement is pending or uncertain. Rejection of an
already uncertain retry cannot prove the original operation did not commit.
Only a matching receipt clears that uncertainty. A newer composer draft is never
cleared by a late steering receipt. Pending request retention is window-local; service
receipts persist, but desktop crash/exit recovery of pending controls is not added here.

## Focused checks

- Engine tests cover SQLite conversation summaries, stable paging, exact lookup,
  engine-owned history boundaries and context placement.
- Worker `--conversation-harness-only` and `--conversation-effects-only` use
  deterministic model/tool fixtures and isolated SQLite; they are not inference evidence.
- Worker `--conversation-live` is opt-in actual installed model/tokenizer and PAO
  file reading, hidden-history recall, multi-question continuation and facade reopen.
  Run directly in the signed-in user session with no visible console, outside PAO's
  serialized mutation queue. It uses disposable settings and retains failed evidence.
- Worker `--conversation-pipe-live` uses two actual child Worker processes and the installed
  model over the same-user pipe. It checks saved random-fact recall after clean process restart,
  measured generation receipts and exact/compact conversation navigation, without MCP or PAO.
- Engine `--workflow-steering-only` and `--conversation-rename-only` check SQLite
  receipts, exact retries, restart, limits and controlled runtime races.
- Worker `--conversation-controls-only` checks shared dispatcher owner admission;
  `--conversation-steering-live` uses the actual local model and SQLite. A delivery
  gate holds the first real generation receipt while owner steering is accepted,
  then verifies a second actual model response using visible and hidden corrections.
- Orchestrator `--check-conversation-controls-ui` checks native control bindings,
  uncertainty, explicit retry and draft preservation with deterministic delegates.
- Desktop/pipe rendering is verified separately; a passing model test does not
  establish rendering, installed deployment, native images, speech or LAN behavior.
