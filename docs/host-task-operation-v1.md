# Host task-workflow operation, version 1

This handoff describes the generic host operation in the source qualified on
2026-12-01. The focused backend selector passed 70 controlled checks. That result
uses actual Worker, Conversation, Engine and private SQLite code with a controlled
Cortex transport and a scripted explicit human reply. It does not establish live
Cortex, native-pipe, shown-UI, model, scheduler or installed-product behavior.

The public SDK envelope and validation are defined by
[PluginFeatureContractV1](../src/Cerebral.Contracts/Plugins/PluginFeatureContracts.cs).
Use the existing [extension/SDK guidance](EXTENSIONS.md),
[owned task-workflow contract](TASK-WORKFLOW.md) and
[workflow Engine boundary](ENGINE-PLUGIN-CONTRACT.md) alongside this document.
The host primitive contains no Planning or Goal domain translation.

## Declaration and supported input

The authoritative shared declaration, schemas, codec and identity helpers are in
[CerebralTaskWorkflowOperationContract](../src/Cerebral.Contracts/Collaboration/CerebralTaskWorkflowOperationContract.cs).

| Coordinate | Value |
| --- | --- |
| Provider runtime / ID | `host` / `cerebral.host` |
| Operation ID | `task-workflow-operation` |
| Contract / version | `cerebral.task-workflow-operation` / `1` |
| Host module version | Actual registered `WorkerWorkflowEffects.ModuleVersion`, currently `1.4.0` |
| Native command | `cerebral.host:task-workflow`, command version `1` |

`Operation` contains independently computed input and output schema hashes.
`IsTaskWorkflowOperation` matches that shared operation declaration; the Worker
also checks the actual host version, registry instance and native descriptor.
The public projected input is distinct from the native request schema. Both
schema identities and the mapping version are retained in original provenance.
Neither a declaration nor a matching hash grants authority or proves availability.

All variants are closed, case-sensitive objects. Unknown or duplicate properties,
cross-variant fields, malformed Unicode and non-integral numeric values refuse.
`ReadInput` additionally enforces exact signed Int64 representation and nonblank
business text where required.

| Action | Required fields | Optional fields and bounds |
| --- | --- | --- |
| `list` | `action` | `limit`: integer 1–32, default 8; `afterTaskId`: nonblank string, at most 128 characters. Actual accepted provider paging can impose a smaller ceiling. |
| `read` | `action`, `task` | `task` has exactly `namespace` (1–256 characters), `recordType:"task"`, `recordId` (1–128), and positive Int64 `revision`. No latest-head substitution. |
| `create` | `action`, nonblank `title` (at most 256), `definition` | `content`: at most 24,576 characters, defaults to empty. `definition` follows the per-kind rules below. |

A create definition requires `kind` (`plan`, `section` or `task`) and nonblank
`acceptanceCriteria` of at most 4,096 characters. Optional `order` is a signed
Int64, default 0; optional `required` is boolean, default true. A `plan` forbids
caller-supplied `planTaskId` and `parentTaskId`. A `section` or `task` requires both
as nonblank existing-record selections of at most 128 characters. The native
handler still validates actual project, Coordinator and hierarchy relationships.

For example, `{"action":"list","limit":8}` is a complete public argument object.
It is not a complete SDK proposal or an authorization request by itself. The
host reserves the native request ID and, for create, the new record ID/revision
0. It derives namespace, project and actual Coordinator identity from accepted
scope. A plan uses its reserved new ID as its plan ID. The host preserves supplied
title, content, criteria, hierarchy selections, order and required flag. It does
not invent missing business criteria. Other native lifecycle actions are not
exposed by this version.

## Typed output and completeness

The output schema is a closed, mutually exclusive union of the actual
[task DTOs](../src/Cerebral.Contracts/Collaboration/CerebralTaskWorkflowContracts.cs):

| Shape | Meaning |
| --- | --- |
| `CerebralTaskPage` | `coordinatorRunId`, `namespace`, bounded `items`, nullable `nextAfterTaskId`, `pageComplete`, `projectComplete`, `limit`. Rows are previews, not loaded exact bodies. An empty filtered page can still have a continuation. Do not infer project completeness from page completeness. |
| `CerebralTaskRead` | `coordinatorRunId`, one full `item`, `exactRevisionLoaded:true`. The selected exact coordinate and accepted scope must match; no plan-kind assumption is made by the generic host. |
| `CerebralTaskWorkflowReceipt` | Exact `task`, `state`, nullable `attemptId` and `submission`, and `accepted`. This last boolean is task-review acceptance, not host invocation acceptance. A fresh create is pending and unclaimed, without an attempt/submission or review acceptance. |

Task views preserve nullable fields and the explicitly optional legacy review,
dependency-submission and retained-copy fields. Output titles allow the native
512-character maximum; public create titles remain limited to 256. Views contain
at most 16 evidence entries and, when present, at most 512 accepted dependency
submission references. The shared schema specifies each coordinate and field
bound; it is not an arbitrary-object output declaration.

The projector requires both the retained original output schema and the shared
`ValidateOutput` strict typed read. The latter proves representable Int64 values
that a generic validator using floating-point bounds alone cannot prove.
Oversized, truncated or unusable data is not presented as loaded exact output.
A confirmed original success with unusable data remains original success and is
reported as `result-unusable`; it does not authorize replay.

## Genuine initial admission and original identity

The product implementation is in
[WorkerWorkflows.PlanningOperations.cs](../src/Cerebral.Worker/WorkerWorkflows.PlanningOperations.cs)
and [ConversationInitialHostOperation.cs](../src/Cerebral.Conversation/ConversationInitialHostOperation.cs).
The internal filename does not make the public primitive Planning-specific.

An authenticated host-recorded owner action can admit a real built-in Main
operation even when the chat has no prior accepted human turn. The private native
witness carries the actual UI-selected profile ID/revision, explicit nullable
project and selection version, bound to owner/chat/load identity and the original
intent/proposal. It carries no grants. Public role labels, profile fields,
serialized approval flags and service-plugin identity cannot manufacture it.
The entry uses the actual registered built-in Conversation definition; it does
not claim to execute a selected third-party workflow edition or override a saved
conflicting owner/context binding.

The normal snapshot still resolves configured model and compactor metadata.
Passive execution makes no History or Generate call, but admission is not
model-configuration-independent. The real host path-preparation record supplies
the first-operation authority. A never-accepted chat must match its exact prepared
first request. An accepted idle chat preserves its original owner/path binding
and uses a new operation identity. A live Main returns Busy; there is no hidden
safe-point queue or parallel Main.

The neutral
[initial-operation kernel](../src/Cerebral.Contracts/Workflows/WorkflowInitialHostOperation.cs)
and [runtime](../src/Cerebral.Engine/Workflows/WorkflowRuntime.cs)
accept a real run, Prepared first effect, ToolCall, retained host entry/index and
typed `workflow.host-operation` Activity in one Engine journal transaction.
`ActionSummary` is activity text, not a fabricated user message. Ordinary Submit
cannot supply the Engine-created initial marker. Private `HostContext` is inert
retained data and is not echoed by the public receipt.

The original authorized scope + intent key + canonical proposal digest lookup
precedes fresh provider, profile, selection or path resolution. The public SDK
recomputes the proposal digest; the initial adapter also binds the retained full
proposal and expanded native arguments before indexed replay. A copied digest
does not admit changed payload. Lost first replies recover the original receipt.
Index absence is not proof of no dispatch.

The shared helpers retain these fixed prefixes followed by validated proposal
SHA-256: `MainRunId` uses `planning-main-`, `CoordinateRequestId` uses
`task-coordinate-`, `DomainRequestId` uses `task-operation-`, and `NewTaskId` uses
`task-record-`. They supply identities only. They are never acceptance evidence,
a predictable-ID lookup fallback or permission to borrow another run. A collision
under a different original binding refuses.

## Main, Coordinator and actual leaf outcome

1. Main's real first command is `cerebral.host:coordinate-owned@1`.
2. The normal live-Main gateway reserves/reuses the genuine persistent owned
   Coordinator and creates the real collaboration task and first attempt.
3. Initial child acceptance and the exact collaboration attachment commit in the
   same journal transaction. A scheduler or direct runtime cannot observe an
   eligible initial child before its attachment. Ordinary attachment CAS remains.
4. The Coordinator's first Prepared command is the expanded, schema-validated
   `cerebral.host:task-workflow@1`. It completes on a confirmed result; Unknown
   stays on its existing recovery path. Main waits only on the real returned child.

Observation follows saved root entry/marker → original coordinate request →
real task/source run/attempt/target → Coordinator marker and source binding →
original leaf entry/effect. Missing, unattached, changed or ambiguous links remain
unconfirmed. It does not select today's Coordinator, a plan head or a dependency
summary, and observation makes no provider call.

The public admission tuple always denotes the original Main run/root host
request/root coordination effect. Root handoff success is not task-operation
success. Only the exact linked original leaf supplies the domain outcome and
typed output. Provider-boundary acknowledgement validates that same saved chain
plus the held current caller/provider ticket, then acknowledges root correlation
once. Lookup results are data, not dispatch or cancellation capabilities.

## Path, selection, policy and output boundaries

Normal async admission captures and binds actual path authority. Final admission
rechecks it under the owner-state lock, rebinds it and compares the exact captured
candidate before the Engine commit. Live caller/process/selection checks for the
new feature callbacks occur before that owner transaction; its private one-use
commit scope permits only captured pure checks inside it. This does not claim
that every unrelated legacy callback has been refactored.

`ConversationPathAuthority.Resolve` is execution-only: it joins the actual saved
submission and frozen path binding, then applies current narrowing before first
dispatch. A new candidate cannot use that resolver as if it were already accepted.
No fabricated run, path fallback, grant widening or commit outside the owner lock
is used.

Selection invalidation is cooperative across the actual native connection. The
receiver observes closure/cancellation; a serialized selection version is not
instantaneous remote UI proof. Crossing or lost races retain original uncertainty.
Original authorized data lookup does not require today's execution selection.

Passive admission refuses selected audit adapters (including optional ones),
required unavailable review, and selected external output hooks or observers
without a supported deterministic guarantee. The code neither invokes them to
probe behavior nor disables their policy. Refusal before root capture uses
`deterministic-output-policy-unavailable`. Main and Coordinator candidates are
checked separately; ordinary audit admission remains active.

The private `cerebral.host:initial-task-operation.presentation@1.0.0` response
hook runs after configured hooks in the existing pipeline. It preserves typed
source/content and presents only a recognized initial `workflow.result` as
Activity. It does not create a chat bubble or UI card. Hold/Reject and audit remain
effective. Explicit human replies keep ordinary Transcript visibility.
Compatibility delta: this always-registered no-op hook also adds its identity to
ordinary committed outputs' `InvokedHooks` metadata. Ordinary content/visibility
is unchanged; historical receipt bytes are not claimed identical.

New public steering on this immutable product mode refuses before journaling;
use the existing scoped owner-message path while Main waits, or a new action
after settlement. An explicit human subturn alone bootstraps one real History
result and uses ordinary policy-bound generation/reply, restoring the exact
operation wait through child-completion races. It grants no tool or task mutation.
Direct trusted Engine steering on this product mode is unsupported; internal
accepted-steering policy remains an open framework follow-up.

## Cancellation, uncertainty and bounds

Cancellation persists intent on the same original root entry, even after a
successful handoff, without changing that handoff outcome. The initial child
acceptance transaction fences a previously cancelled source. Once an exact leaf
exists, cancellation targets only that original invocation. A proven still-
Prepared refusal can establish rejected-before-dispatch. Missing linkage remains
unconfirmed; dispatched/Unknown work is not replayed or relabelled as no-effect.
No Main/Coordinator/tree/global cancellation or replacement target is implied.

| Bound | Implemented value |
| --- | --- |
| Public SDK wire / arguments / usable output | 64 KiB / 32 KiB / 32 KiB UTF-8 |
| Public schema / canonical depth / nodes | 16 KiB / 16 / 4,096 |
| Private initial context | 64 KiB, depth 24, 8,192 nodes |
| Full original host provenance | 20 KiB, depth 18, 4,352 nodes; product metadata has its separate 4 KiB bound and the original schema its separate 16 KiB bound |
| Action summary | 512 characters and 2,048 UTF-8 bytes |
| First-effect timeout | Minimum of registered maximum and actual remaining budget minus 60,000 ms; nonpositive headroom refuses |
| Registered coordinate / task maxima | 600 seconds / 120 seconds; actual persisted reservation and cancellation remain authoritative |
| Minimum initial steps | Main 3; Coordinator 2 |
| New human bootstrap | At least 5 remaining steps and the actual registered History timeout plus the ordinary 120-second continuation requirement; no budget top-up |

The default 600-second controlled Main reserved 540,000 ms for its first handler
and preserved 60 seconds. These caps change no profile/default/global descriptor.
Confirmed effects use measured accounting; Unknown preserves its conservative
reservation/accounting and original recovery identity.

## Evidence and open work

The focused entry is
[InitialPlanningOperationChecks.RunAsync](../tests/Cerebral.Worker.Tests/InitialPlanningOperationChecks.cs),
selected by `--initial-planning-operation-only <absoluteScratchParent>` in the
existing Worker test executable. The owner packet is
[source v9](../build/InitialTaskOperation-01a2261c-d95d/source-v9/source-freeze.json).
Earlier compiler/selector failures remain historical failures in the preserved
source/evidence lineage; the later pass does not rewrite them.
Root's [qualification-status report, revision 1](../build/PluginFeatureBridge-20261201/initial-operation.qualification-status.r1.json)
records an earlier cohort, including the failed first-child selector. It is
historical failure evidence, not the PASS70 receipt. The earlier
[Root backend verification report](../build/PluginFeatureBridge-20261201/initial-operation.backend-verification.r1.json)
records the original PASS70 operation and its controlled tier, Conversation
PASS124 and other qualified lanes, and the then-failing Main observer negative.
The final [Root CPU verification report](../build/PluginFeatureBridge-20261201/initial-operation.cpu-verification.r1.json)
records the controlled Main119 pass alongside backend70/Conversation124 and
other lanes, with 110 affected source posthashes and 47 distinct primary/runtime-
copy DLLs matched. Earlier failures remain failed and retained. These are separate
lane results, not an aggregate unique check count, product or deployment pass.

| Result | Actual tier and limit |
| --- | --- |
| Initial backend PASS70, exit 0; no timeout/truncation | Actual Worker/Conversation/Engine/private SQLite, real registered handlers and dispatch hooks; controlled Cortex empty-list transport; scripted explicit human reply. Covers fresh/idle admission, original lookup, refusal, immediate attached-child execution, human History/reply race, cancellation, Unknown, policy gates and strict schema controls. |
| Latest affected Worker build, exit 0, 10 warnings; no truncation | Compilation only. |
| Main PASS119; latest Main build exit 0 with 8 nullable warnings | Controlled Main/WPF and fake-owner adapter checks. No actual native pipe, provider, shown-UI or installed qualification; other lane build warnings remain as recorded. |
| Real Cortex database and native pipe | OPEN; controlled transport does not qualify either. |
| Actual scheduler/provider, live model/hardware, shown UI and installed adoption | OPEN; manually driven runtime and scripted/unshown fixtures do not qualify these boundaries. |

Full framework and Goal/Planning delivery remain OPEN. Newer maintained source
contains the actual Planning service/native packages, GoalCard selected-entry
preparation, generic immutable input staging/host commitment, native service
preparation/root adoption, and canonical original-proposal capture/read and
captured-action recommit routes. These sources are not qualified by the historical
PASS70/PASS119 cohorts above. The registered Planning selected-entry fixture uses
private SQLite, a scripted owner and a controlled backend; authored checks do not
establish a pass, loaded GoalCard/native ingress, cold-Worker recovery or a live
Cortex/provider.

Broader Running/reentrant feature admission outside the supported continuation
protocols, ordinary service-tool ceilings, third-party initial-operation editions
and genuine native/provider/restart/installed composition remain separate work.
Main/Coordinator grants are not widened for tests. Planning owns browse/read-plan/
create-plan translation, plan-kind filtering and pagination; selected journal
entries remain reference data. Goal-to-Planning uses the general declared pipeline
rather than a special host relay. No plugin installation, activation or domain
readiness follows from this host contract or its controlled backend pass.
