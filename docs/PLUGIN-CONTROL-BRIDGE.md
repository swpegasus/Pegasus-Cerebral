# Installed plugin control bridge

This Source implementation lets the conversation's scoped lead inspect native
sidebar state, update an exact editable field, invoke a button, or recreate the
installed plugin after explicit owner opt-in. It uses the existing local
Worker/desktop connection and adds no network listener.

A successful plugin.present queues review. interface.status reads the actual
owner outcome. A completed installation can include a schema-1 plugin receipt:
Id, Version, exact immutable Generation and ManifestPath, actual sidebar mount
coordinates, and ControlTestsAllowed. The review checkbox is off by default.
Neither model arguments, source manifests, Full Access nor an old receipt grants
testing. Other contribution slots are not implicitly exposed.

## Agent tool

plugin.controls has a closed input object:
- presentationId: exact nonempty 32-character owner presentation receipt.
- operation: inspect, setText, invoke or reopen.
- mountId: one exact sidebar ID in the installed receipt.
- buttonName: exact native button name, required only for invoke.
- fieldId, expectedText and text: required only for setText. The opaque field ID
  belongs to the inspected live view; expectedText must equal its current value
  before a changed value is delivered. Text is bounded to 4,096 characters and
  16,384 UTF-8 bytes, preserving ordinary Unicode and newlines.
- expectedTexts: optional for invoke and reopen, declared before dispatch. It is
  a detached list of one to eight distinct exact nonempty values, each at most
  256 characters with no NUL, totaling at most 2,048 UTF-8 bytes.

The tool checks accepted and current saved lead/local identity, tool grant,
desktop.plugins.manage capability and retained conversation ownership. It never
accepts model-authored conversation/profile/claim/generation parameters.
The durable host EffectId becomes the control receipt identifier. Identical
recovery reads that same effect without invoking again.

The result contains receipt, status, bounded before/after text and named buttons,
and an actual error if present. Each snapshot has at most 20 text entries, 2,048
characters per entry, 4,096 total text characters, and 20 button entries with
256-character names. Limited=true reports reduction. Completed means the requested
inspection/click was observed; the model must assess visible errors separately.
Click delivery, mounting, compilation, metadata verification and screenshots
cannot prove correctness or persistence.

An asserted invoke checks exact visible text and unlimited visible field values
in the actual after-view only. Its expected values need not appear before the
click. Missing values fail the semantic assertion while retaining native click
completion; missing or limited observations are inconclusive. This is a declared
visible postcondition, not a specific-field, persistence or whole-task proof.
An invoke without expectations remains minimum interaction evidence.

An asserted reopen retains different preservation semantics: exact declared
values must appear before and after the genuinely recreated instance. Current
editable-view assertions require a nonempty actual editable before-value and
an unlimited editable after-field in the new instance; static labels cannot
substitute. An unasserted reopen remains lifecycle-only. Exact reconciliation
retains the same operation, button and expectation list and never redelivers a
native mutation, including after a failed assertion or Unknown outcome.

## Owner and runtime boundary

The existing owner UI/semantic interface.review route supplies controlTestsAllowed.
interface.controls.claim/complete are owner-only, even for administration agents.
A newly arriving live pending event in the selected conversation may be claimed
once. Reconnect/window reopen never replays a pending or claimed effect.

Before and after asynchronous work the desktop checks its current catalog and the
actual runtime-loaded package directory/version against the immutable receipt.
It uses the actual attached panel, never a fresh CreateView replacement. Invocation
requires exactly one visible enabled native button with the requested name.
A changed view/connection/conversation/package before delivery is rejected; an
unconfirmed outcome after delivery remains uncertain and must not be replayed.

After layout settles, the desktop reads owner-only interface.controls.ready. It
rechecks the exact live dispatched workflow effect, durable cancellation/failure,
current grants, claim, deadline and receipt before delivery. Local mount/package
checks run again after the response. This closes the asynchronous layout gap;
it is a preflight, not atomic cancellation across two processes. A truthful late
observation can still resolve a click that was delivered.

The request has a 20-second deadline. Unclaimed expiry/cancellation prevents
delivery. Claimed interruption remains Unknown; late exact owner observations may
resolve it. IToolRecoveryExtension is an optional host extension seam for exact
receipt inspection, never retry execution. Unsupported providers stay Unknown.

## Installed desktop plugin management

Installed native packages have a separate agent tool catalog from source projects
(`plugin.projects`) and MCP registrations (`plugins.list`):

- `desktop.plugins.list` accepts an optional bounded `query` matching an exact
  ID first, then ID/name text. It returns a retained receipt and compact rows
  with ID, name, version, enabled state, actual loaded state and bounded errors.
  At most 25 rows reach the model; narrow the query when `omitted` is nonzero.
- `desktop.plugins.set-enabled` accepts `catalogRequestId`, one exact
  `pluginId` from this conversation's completed list receipt, and `enabled`.
  The host derives the immutable generation, package fingerprint and full
  catalog fingerprint from that receipt. Models do not supply these identities.
- `desktop.plugins.status` accepts one exact retained `requestId` and reads
  its state without dispatching or repeating the change.

All three require the accepted and current local lead profile, matching revision,
tool grant and `desktop.plugins.manage`. Durable native workflow ownership is
authoritative; native conversations need not have legacy TaskSession metadata.
Execution also binds the exact dispatched effect, conversation and cancellation
state. A foreign conversation or retained receipt cannot borrow that binding.

The signed-in desktop answers new read-only list requests in the selected live
conversation without activating a window. Enable/disable requests show a
nonmodal owner review card with the actual package identity and current state.
Enabling also shows the native-code trust notice. Pending or claimed is not
completion, and reconnect/startup does not replay requests automatically.

The catalog applies the reviewed change under its publication lease only if the
full catalog and exact target generation/package/state still match. Existing
validation, dependency and alternative-provider rules remain authoritative.
A pre-effect rejection changes nothing. After any setting write or load begins,
an unconfirmed outcome stays uncertain and is never retried automatically.
Completion requires the actual enabled/loaded states and matching loaded package;
side effects on alternative providers are included in the bounded result.

List requests expire after 30 seconds; owner-reviewed changes after 10 minutes.
The native extension supplies matching per-operation dispatcher defaults: list and
status retain 30 seconds, while set-enabled uses 600 seconds. The generic dispatcher
still uses its ordinary 30-second fallback for extensions without a valid policy;
caller cancellation, engine cancellation and dispatcher disposal remain active.
Model arguments cannot inject a timeout into these closed native schemas.
There are at most eight unfinished requests per conversation. Retained receipts
distinguish completed, rejected, cancelled and uncertain outcomes. Recovery reads
the exact effect and never redelivers a native mutation. This is host management
over the existing connection; it adds no shared SDK interface or network listener.

## Evidence and remaining work

Source-local acceptance on 2026-10-11 exercised real-model installed-plugin
management in one chat: enable with owner review and actual loaded-state proof,
a short disable follow-up with actual unload proof, and cancellation of an
unapproved fresh review. A stale catalog receipt was rejected; the model read a
fresh catalog and recovered without replaying the completed enable. The cancelled
request retained no claim or result, its card disappeared, and the target stayed
disabled. These operations changed only the inert acceptance fixture. It was
operator-built; these checks do not prove autonomous plugin creation, installer
acceptance or another machine's runtime. The fixture was removed afterward.

Windows cleanup first exposed a live defect: an open Configurator could retain a
disabled plugin DLL after Chat released it, while removal deleted its companion
files before failing. The 2026-10-11 private host fix retires catalog selection
before cleanup. Updated listings, management snapshots and selection checks honor
the removal marker; saved plugin data is kept. Exclusive delete-capable handles
are held for the complete generation before deletion is staged. Ordinary lock or
staging failures leave the complete package and return cleanup pending; failure to
withdraw a staged deletion is reported as uncertain. Only empty directories are
pruned. This is not crash-atomic cleanup or proof of WPF memory reclamation.

Configurator now reports logical removal separately from pending file cleanup and
offers a bounded, explicit **Clean up removed** action. Normal Refresh stays
read-only. Legacy reinstall must detach the whole retired namespace before clearing
its marker; a blocked detach rejects safely. Exact ID plus GUID matching isolates
retired folders, and the existing eight-generation retention bound stays in place.
The shared desktop SDK and engine contracts did not change.

Final isolated coverage passed 241 related checks; 57 retirement checks also passed
against the exact activated dependency set. Real Source acceptance then mapped the
task fixture in both Chat and Configurator: normal catalog removal returned cleanup
pending with all four file hashes intact. After both windows stopped, cleanup
completed. Both windows reopened; all 41 owner plugins/settings, retained draft
hashes, 14 Waiting runs, model/profile/theme/engine state and 19 protected assembly
and engine hashes were preserved. This live test used a guarded catalog helper,
not the Configurator Remove button. See
`.tmp/native-package-retirement-20261011/checkpoint.json`.

The Source main conversation harness has exercised actual inspection, one native
Increment click returning the generated plugin's save error, and rejection of an
old generation before click after owner refresh. The acceptance log records exact
receipts. SQLite/metadata fixtures separately test grants, ownership, idempotency,
expiry, cancellation, bounds and receipt recovery.

## Post-review test continuation

A successful workflow-origin plugin installation with a typed schema-1 receipt
and explicit sidebar-test opt-in also saves a host-owned PluginTests intent in the
same interface record. The scheduler admits one service-authored native
conversation run with request ID plugin-tests-<presentationId>. Installation
remains completed independently of the follow-up result.

The continuation retains the exact original user request, accepted content,
input, private assignment and frozen execution settings. New current tools,
roots, prompts, full access or models cannot broaden it. Current grants still
revoke access; changed role/model/provider routing blocks new admission.
Current lower execution limits apply. A completed original run is required;
active work or a full queue defers admission. Cancellation, failure or a newer
conversation turn suppresses stale work. Exact admitted-request recovery occurs
before current settings checks, without executing an effect again.

Accepted owner steering and question answers currently require an explicit
continuation request. They must not be silently dropped into reducible history.
This is a deliberate limitation until exact changed-owner-input carry-forward
is implemented.

The marker distinguishes pending, admitted, finished, failed, cancelled and
blocked. Finished means the test run completed; it does not certify functional
correctness. interface.status returns this separate marker without owner claim
tokens. A replacement presented by a test run retains its original request
lineage, requires another owner review/opt-in, and is limited to three approved
test/repair rounds. Failed test runs never restart automatically.

The minimum completion ledger requires a complete observation for each approved
mount and at least one delivered interaction for an interactive mount. It does
not prove every requested operation. QA must test each operation from the original
task through an actual effect and observable result, and report untested required
operations as limitations. To test requested restoration, establish saved A,
change the editor to distinct unsaved B, then invoke the requested enabled restore
control with expectedTexts containing exact saved A and inspect actual after-fields
and errors. A save/reopen result does not exercise a separate restore control.

For persistence, invoke the requested save operation while changed non-default A
is current and confirm its actual result/errors. Reopen with exact saved A still
visible in the before-view. Unsaved B disappearing under an explicit-save contract
does not prove a persistence defect; correct that setup before inferring a source
defect. Invocation postconditions and reopen assertions retain their existing
bounded values and do not establish full application-restart or save-failure behavior.

SQLite/engine/metadata fixtures cover these boundaries, including restart and
admission-before-marker crash recovery. Real-model post-review repair acceptance
remains pending; no functional success is inferred from fixture passes.

The ProgrammingAgentHarness closed selectedTools list does not yet include these
optional tools. Native controls in other mount slots, text entry outside an exact
inspected editable field and
arbitrary owner desktop commands are not part of this bridge.
