# Durable workflow desktop adapter

`Cerebral.Client.WorkflowConversationClient` is the presentation adapter for one selected
workflow conversation. It uses the existing `jobs.workflow.*` commands through either a
`CerebralClient` or an injected `Func<CommandRequest, CancellationToken, Task<CommandResult>>`.
It owns no scheduler, database, transport lifetime, timer or model-context builder.

The normal **Chat** page embeds `Cerebral.Desktop.WorkflowWorkspace` and submits through
the built-in conversation harness. The same workspace remains callable through the internal
Work surface in `OrchestratorWorkflows.cs`; it is not a second ordinary-chat tab. It provides
a bounded recent-work list, reopening saved runs, history paging, current multi-field
question forms, stop/resume/reconciliation controls and an explicit retry of a retained
submission. The superseded jobs grid is no longer constructed; saved legacy jobs and
previous-generation sessions retain their separate compatibility routes. Attachment and
input-mode behavior remains with the host and its owning plugins.

The initial **New workflow** form discovers installed definitions and renders required
scalar fields from their schemas. Workflows needing nested objects or arrays require their
own guided module form. It uses the configured lead profile; it is not an independent
agent/profile editor. The current generic answer form collects the remaining required
fields together, while the underlying adapter and service also support partial answers.

Create one adapter with the conversation ID and a page size (default 40, range 1–200).
The desktop owns the underlying client and decides when to refresh. `Snapshot` is the most
recent detached presentation state; methods serialize access and return the new snapshot.

```csharp
var conversation = new WorkflowConversationClient(conversationId, serviceClient);
var request = new WorkflowConversationSubmission(
    requestId, profileId, definitionId, definitionVersion, visibleUserText,
    pluginInput, AssignmentText: privatePluginAssignment);
var view = await conversation.SubmitAsync(request, cancellationToken);
```

For a host-owned project workflow, the desktop may set `OwnerProjectId` on the
submission. The adapter validates the identifier, sends it as the top-level
`ownerProjectId` command field, and checks the saved run's project ID before
adopting a matching submitted run. This placement field is separate from
plug-in definition input and is omitted for ordinary Chat or unassigned work.
Keep it unchanged with the request ID on an explicit retry.

Generate the stable request ID before sending and keep it with the exact request across an
explicit retry. The accepted run ID equals that request ID. Do not regenerate it after a
timeout. A small bookmark containing run/conversation IDs may live in existing desktop
preferences; this adapter does not create a second conversation history store. Use the
service's bounded `jobs.workflow.recent` summaries to discover saved runs after restart,
then `OpenAsync(runId)` on an adapter for the returned conversation ID.

## Updates, questions and uncertain operations

- `IsRelevant(ServiceEvent)` identifies a `workflow.updated` notification for the selected
  run. Notifications are wake-ups only. Coalesce them in the desktop and call `RefreshAsync`;
  never use their payload as an authoritative completion state.
- `RefreshAsync()` and `OpenAsync()` query saved work. They never submit, resume, cancel or
  reconcile it. `RefreshAsync(latestEvents: false)` updates the run while preserving the
  history page the user is reading.
- `AnswerAsync(WorkflowAnswerRequest)` takes the form's exact question-set ID and revision,
  separately identified field values and stable answer request ID. The adapter rejects
  stale forms and changed reuse of its most recent answer ID. Partial answers retain the
  remaining fields. A successful answer always reads the current run because an identical
  retry can return an old saved receipt. Completed forms never reopen from that receipt.
- `CancelAsync()` sends the stop request for the existing run. `ResumeAsync(expectedRevision)`
  and `ReconcileAsync()` require explicit UI actions; neither is a reconnect side effect.
- Once a mutation reaches transport, cancellation or a broken response may mean it already
  committed. `MutationUncertain` retains the run/request identity and the adapter does not
  invent a completion or automatically replay it. Query the run. A failed query leaves the
  uncertainty visible; the current command envelope has no typed not-found code, so the
  adapter does not infer permission to create replacement work from an error string.

All adapter commands use the authenticated owner route (`CommandRequest.ProfileId` absent).
The selected execution profile belongs in the submission arguments. An agent identity must
not be substituted for an owner answer; service authorization remains authoritative.

## Completion status, slots and timing

Main distinguishes a submitted request, an acknowledged reply and a confirmed saved
completion. A submit acknowledgement or `workflow.updated` notification does not clear a
previous error. The completion presenter requires a later successful `Completed` observation
attributed to the tracked conversation/run, with no uncertainty, unresolved effect, cancellation
or error. Its revision and read-order guards reject stale callbacks and older completions.

Only the bounded display error may cross a reconnect to the same verified Worker instance,
installation and data root. The old client's read and mutation authority does not cross that
boundary. A different Worker scope drops the old scope's display state; this in-memory
mechanism does not claim persistence across an application restart. Plugins must preserve
the exact retained request for explicit outcome inspection or retry rather than infer success
from a healthy connection.

The status bar shows the allocator's observed **free / total / quarantined** counters separately
from slot occupants. An occupant requires a positively captured physical lease, loaded-instance
identity and native slot coordinate. A vision label also requires that exact slot mapping; an
instance-only image check remains a separate observation with its slot unobserved. Retained
logical contexts and saved agent profiles are not free-slot or currently-generating counts.
Allocator and ownership reads are separate samples, so missing, stale, partial or conflicting
rows must remain unknown or ambiguous. These observations do not establish a model's maximum
context, a safe hardware maximum or KV residency.

The [source reconciliation](../build/Core/OwnerQuiescence/ConversationProgress-01a12d3b/ui-status-source-reconciliation.root797.json)
verifies seven canonical source roles against the selected Main composition. Earlier focused
fixtures qualify source behavior; they do not establish that a surviving application session
has loaded or shown it. Do not replace these later roles with older private packet bytes.

The canonical provisional public response uses one persistent selectable document and literal text Run. Its normal font and paragraph spacing are shared with the final Markdown renderer; headings, links, lists and code formatting still apply when the saved message is adopted. Copy uses admitted public text, excluding WPF paragraph terminators. Event identity/sequence admission, UTF16 selection, manual-scroll and lifecycle fences remain. The normal five-project build0W/E and actual normal Desktop with retainedSDK4 offscreen385 checks qualify source and binary compatibility. Root857 separately adopts the two Main renderer leaves and visibly observes one real-model partial preview through completion on Main43612, with all3drafts preserved. The250ms Worker publication cadence and model/context/resource limits remain unchanged; external preview/final width/origin/scroll layout differences remain, and no smoothness/frame-time or interface-efficiency benchmark is claimed. [Exact normal-source build](../build/Core/OwnerQuiescence/StreamingPresentationCandidate/RendererCandidate/renderer-canonical-source.normal-build.root857.json), [native acceptance and limits](../build/Core/OwnerQuiescence/StreamingPresentationCandidate/RendererCandidate/renderer-desktop.main-only.native-acceptance.f172e70767cb460ca123de4084e6be53.root.json).

Root859 subsequently rebuilt Desktop/Main/Configuration coherently from the qualified canonical source, retained the complete distribution and SDK4, and adopted eight UI DLL/PDB leaves. Actual Configuration pane resizing and central save/normal reopen are accepted separately. It did not replay the closed real-model streaming trial, alter publication cadence, add a new plugin SDK member or establish a new streaming-efficiency measurement. [Current UI/persistence acceptance](../build/Configurator/SettingsPresets/PaneResizing-20261017/PrivateLayoutV2/CanonicalIntegrationProposal/RuntimeAdoption/configuration-pane.native-acceptance.root859.json).

Worker first-content and effect timings measure their own process-local work. They are not
Send-to-visible-text timings. Canonical Main source now has an optional one-request timing
probe with one process-local monotonic origin. It independently records Send to submit call,
confirmed acknowledgement, first correlated preview envelope, admitted public preview,
public preview content mutation, preview render scheduling callback and final transcript-card
mutation. A preview or terminal observation can arrive before the acknowledgement; missing
stages retain a reason and no fabricated timestamp. The render callback measures WPF scheduling,
not physical display presentation. Never subtract clocks across processes or machines.

Set `CEREBRAL_MAIN_CHAT_TIMING_CASE` to exactly 32 lowercase hexadecimal characters before
starting Main to opt in for one native Send in that process. The bounded scalar result is
created without overwrite at
`%LOCALAPPDATA%/Pegasus/Cerebral/Diagnostics/main-chat-timing-<case>.json`. It contains
identities, durations and fixed outcome/missing-stage codes, without prompt, response, preview
body or private reasoning. Selection or connection changes, disposal, cancellation, terminal
state or the ten-minute diagnostic timeout close and detach the probe once. The timeout does
not cancel the workflow. Output is queued after closure; an immediate process exit can prevent
the write, so an absent file remains unavailable evidence.

`WorkflowWorkspace.PresentationMarked` is the additive optional observer seam. Its immutable
`WorkflowPresentationMark` carries `PreviewAdmitted`, `PublicPreviewContentMutated` or
`FinalCardMutated`, exact conversation/request/run/agent and available effect/event identity,
and a same-process `Stopwatch` timestamp. Marks follow the existing selection, connection and
sequence admission guards. Rendering can issue another mark for the same content; consumers
must correlate and deduplicate their own request, avoid blocking the UI callback and unsubscribe
when finished. Observer exceptions are isolated individually. A mark observes presentation
work; it neither grants mutation authority nor proves physical display or model execution.

The [normal timing qualification](../build/Core/OwnerQuiescence/MainChatTimingQualification/main-chat-timing.normal-qualification.root.json)
passed a normal project-reference Release build with zero warnings/errors and 15 checks in an
actual executable with an offscreen WPF dispatcher and deterministic service responses. The
checks include terminal-before-ack/card ordering. No Worker, model, network or visible Main
session was exercised. Actual interface latency and adoption into the selected runtime remain
unmeasured; the [earlier source timing map](../build/Core/OwnerQuiescence/ConversationProgress-01a12d3b/InferenceQualification/main-chat-interface-timing.source-map.json)
is historical boundary analysis.

## Bounded human display

The run view contains user text, definition/profile identity, status/revision, actionable
questions, final result, waiting/error text and the latest effect identity/state. It does
not retain harness state, settings/grants, tool arguments or private assignment text.

`Snapshot.Events` contains **one** chronological service event page, bounded by requested
count and a 4 MiB defensive client limit. The service emits at most 3 MiB of serialized event content per page, leaving room for metadata inside the 4 MiB local pipe frame. `LoadOlderAsync()` and `LoadNewerAsync()` replace
that page using the same saved snapshot sequence. They do not accumulate the entire history.
Refreshing latest history deliberately starts a new snapshot. Run responses are bounded to
1 MiB; submission input and answers retain the service contract's 128 KiB bounds.

Render `Transcript`, `Activity` and `Sidebar` according to each source event's human
visibility. Hidden events stay out of human display. These predicates do not change source
model inclusion or `ExcludedFromContext`; the desktop projection is never fed back as the
model's history. Activity can appear as a collapsed branch in chronological message order,
and detailed receipts remain available through the service's bounded receipt command.

Transport page size must leave room for its enclosing command/frame metadata. The adapter
rejects invalid pages instead of clipping source content or fabricating a continuation.
Workflow discovery, generic input forms, recent-run lists, WPF rendering and prompt/attachment
composition belong to the host UI or their owning plugin, not this adapter.

The workspace owns its refresh timer and coalesces service notifications. Embedded Chat filters notifications to its selected run; standalone Work also updates recent work. A synchronous MutationPending guard covers the interval before a request has either a saved run or an uncertainty receipt. Navigation/reset must preserve that pending request. Confirmed submission/cancellation followed by failed display reads remains accepted with a refresh warning. The embedded form keeps Stop visible while the outer composer is replaced by questions. UI input must be
bound to the displayed question-set revision, not stamped with a newer revision from a
background refresh. Retain exact retry packets only while their outcomes are uncertain;
definitive validation failures must allow correction. Connection-bound command delegates
must never route an existing workflow's mutations to a different service after reconnect.
These are UI integration requirements in addition to the adapter's service-side checks.

`WorkflowConversationClientTests` exercises the adapter with deterministic command responses.
Those tests prove request/revision handling and projection behavior; they are not live
network, renderer, inference or end-to-end workflow evidence.

## Native Work surface

`WorkflowWorkspace` mounts the adapter in the desktop's named Work page. It loads at most
40 compact recent summaries or 40 event rows by default, replaces pages while browsing,
keeps active forms bound to their displayed question revision and preserves drafts across
partial answers. Current activity is collapsed and hydrated on expansion; service events
appear in chronological activity along with command events. Accepted answers render as
selectable field/value text, not editable composer content. Hidden assignment context is
never projected into the display or erased from the model's source journal.

The generic Start form discovers installed workflow descriptors and their required scalar
inputs. Complex guided inputs remain the owning module's responsibility. No Programming or
Books workflow ID is compiled into this UI. The lead profile is selected from Configuration.
Reconnect queries an existing run; retained uncertain mutations require explicit retry or
inspection. A connection-generation change invalidates old mutation delegates. The native UI performs
its generation check and current-client invocation together on the WPF dispatcher so an
adapter continuation on a pool thread cannot cross a service switch. Failed selected-run
refresh reports its own error without marking a verified healthy connection offline; an
uncertain submission remains available for an explicit retry with the same request ID.

`jobs.workflow.recent` is owner-only even for profiles with administrative capability.
Its SQL projection includes ID, conversation/profile, short title, definition, state, revision
and update time, without loading full run context or effect payloads. Continue using
`nextBeforeRow` and the returned `snapshotRow`; concurrent inserts do not duplicate pages.

A separate opt-in `--workflow-desktop-live` Worker test starts an actual hidden Worker with
an isolated review plugin, shows the native WPF Work view and exercises its real answer
button over the pipe. The completed SQL result is checked independently. This is native
UI/service integration evidence; it does not establish LLM inference, speech, or the final
Cerebral-generated plugin acceptance. The normal Chat page now mounts the same view and submits through the built-in conversation harness;
see [CONVERSATION.md](CONVERSATION.md). Previous-generation sessions remain explicitly separate.
