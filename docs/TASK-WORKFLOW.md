# Owned task workflows and progress

This is the Cerebral owner interface over Cortex managed tasks. Discover the
selected host's registered operation versions and accepted/current provider
schemas before using it. Source and controlled fixture qualification do not
prove that an installed host supports these operations.

The existing service workflow runner and pure agent-harness adapter remain the
execution owners; see [WORKFLOWS.md](WORKFLOWS.md) and [HARNESS.md](HARNESS.md).
Cortex retains coordination and evidence. A record, participant label, profile
name or tool descriptor grants no execution authority.

## One service for native and owner callers

Owner/headless calls use version 1 of the following operations. Native agents
use the registered `cerebral.host:task-workflow` command, version 1. Both enter
the same owned service and its current admission checks.

| Operation | Purpose |
| --- | --- |
| `collaboration.workflow.instances` | Actual contexts owned by one Main conversation. |
| `collaboration.workflow.history` | Bounded pages of settled retired context references. |
| `collaboration.workflow.tasks` | Compact managed-task pages under the actual owning Coordinator. |
| `collaboration.workflow.read` | One exact full task revision. |
| `collaboration.workflow.execute` | Typed request with the actual `sourceRunId`; no agent identity supplied in JSON. |
| `collaboration.workflow.selection` | Inspect a saved selection intent or explicitly reconcile its original metadata request. |
| `collaboration.workflow.checkpoints` | Bounded local checkpoint receipt choices. |
| `collaboration.workflow.progress` | Compare an exact baseline against the selected plan snapshot. |
| `collaboration.workflow.capacity` | Planning observation; no slot or worker reservation. |
| `collaboration.workflow.lifecycle` | Exact-current-run stop or leave with reason and revision. |
| `collaboration.workflow.retainedEvidence` | Inspect one saved retained-evidence operation. |

Use shared types in `Cerebral.Contracts.Collaboration`. Operation discovery
returns the actual closed schemas; it is not a generic Cortex passthrough.
An owner caller is distinct from an agent. Agent-profile labels cannot
authenticate owner RPCs or borrow the owning Coordinator's grants.

A full record coordinate has namespace, record type, record ID and positive
revision. Task-list rows are previews. Exact reads establish the task body used
for an assignment, submission or review.

## Owner CLI and operator MCP

The built Worker includes one closed source entry point:

```text
Cerebral.Worker.exe owner-task collaboration.workflow.instances --json-file C:\path\instances.json
```

The UTF8 file contains the operation's arguments, for example an actual owned
`mainConversationId`. Use an absolute ordinary local file; the held read is
bounded, duplicate fields are rejected, and the existing owning schema validates
the request. The CLI uses the current enrolled owner SDK connection and preserves
the original request ID. Normal global DevelopmentMode selection still applies.

The same eleven version-1 workflow declarations are contributed to
`mcp --operator`. These compiled declarations do not prove that an older
installed Worker supports them; the selected owner's handler remains
authoritative for availability, ownership and permissions.

Both presentations return `representation: "sanitized-presentation"` and
`exactBodyProof: false`. Sanitization can omit fields and rewrite any string,
including an identifier. Nested service load/review flags describe the source
observation, not the emitted body or its hash. Use the exact typed service/SDK
path where original-body proof is required.

Exit 0 means a completed/accepted command presentation, not completion of the
underlying work. Exit 1 reports a failed/rejected inspection or response; exit 2
reports input/binding refusal or cancellation before dispatch. Exit 3 means
reconciliation is required or a dispatched response is unconfirmed. Preserve the
original request identity and inspect its durable state before another action.

The focused extension passed 70 deterministic unit checks plus a real executable
mixed-argument refusal. A valid installed-owner CLI/MCP workflow invocation is
still unqualified under the protected installation admission boundary.

## Assignment, submission and uncertainty

A Main owns its Coordinator and worker contexts. Persistent contexts retain
conversation history across deliberate new attempts; one-off contexts retire
only when settled. Retired one-offs leave the active context set and remain in
bounded history pages. Existing finite per-run child and execution budgets
remain separate from context history.

An accepted binding freezes the actual plan/project, task revision, attempt,
worker context/conversation/run and provider identity. Accepted settings and
capabilities constrain the run; later admission also checks the current owner
ceiling. Worker tasks do not gain a Cortex write grant from their task binding.

Explicit claims and atomic next selection enforce the same eligibility.
Atomic selection pins an exact plan and returns a server-selected task; the
host reads that selected task before native admission. No eligible work creates
no child. Pending review prevents ordinary conflicting assignment; explicitly
authorized independent work is a separate decision.

Submission records the exact local terminal revision and proof observed before
the provider await. Coordinator acceptance checks that same revision, attempt,
submission and evidence. Programming additionally joins its original command
journal and retained effect results. Model prose and copied metadata do not
replace those checks.

An uncertain effect remains uncertain. Do not reset it, replay it, substitute a
new provider, infer success from a missing job, or silently choose another task.
A fresh claim may consume a fully request-bound invocation-local rejection
receipt; that receipt is not a durable rejection ledger or proof about another
concurrent call. Selection reconciliation can commit the identical original
metadata request if absent, but it does not dispatch a missing native child or
restore the original acknowledgment.

## Checkpoints and progress

Capture uses `execute` with action `captureCheckpoint`, an exact managed plan
in `Task`, and `Progress.Checkpoint` containing kind, label and optional note.
Kind is checkpoint or publication. Publication is an observed label, not proof
of a release or deployment.

Checkpoint choices are bounded projections of this owner's saved operation
receipts. They are a reference cache, not an authoritative server history or a
guessed latest-baseline catalog. Listing them performs no provider I/O.
Attempting/recovery choices are visible but nonselectable. An empty page with
older pages does not prove that no checkpoint exists. The UI uses labels and
keeps exact marker references internally.

A progress request pins the current exact plan and a knowledge baseline at
revision 1. Cortex validates that marker during comparison; Cerebral does not
broaden its task scope into general knowledge reads to load the manifest.
The caller's limit is an upper bound from 1 to 32. Cerebral derives the actual
page size from the accepted provider and existing host policy, at most eight.
The response reports the actual limit; callers must use its cursor.

Freeze Main/connection, Coordinator, exact plan, baseline, snapshot cursor and
summary while delivering a comparison chain. Continue with both the returned
raw task-ID cursor and the same snapshot cursor. A final page ends that chain;
it does not by itself prove earlier pages were delivered. Snapshot reconstruction
and page delivery are distinct states.

Stale/conflict responses discard counts and accumulated rows. Unavailable
history has a null summary, no inferred zero progress and a bounded diagnostic
subset of missing exact coordinates. No implicit head substitution or retry is
performed. Missing coordinates may identify task or retained-evidence knowledge
metadata; their appearance does not authorize another read.

Recorded kind/state groups include optional managed work. Required-work counts
come from the backend's complete metadata closure: a required child inside an
optional ancestor is excluded, while the selected root remains the anchor.
Work-task and section counts are separate, and actual plan review remains
separate. A zero work-task denominator has no completion percentage.
Unsupported required counts remain null. Recorded acceptance and retained-copy
fidelity are not external-effect attestations.

Explicit `reconcileCheckpoint` requires a reason and the saved original
capture request. It may recover the original metadata receipt with the same
payload/key. A private witness permits only that exact metadata reconciliation
from an Unknown native capture. The original effect and acknowledgment remain
uncertain; no hidden runtime resume occurs.

## Retained job evidence

Use the existing workflow execute/native task-workflow route with
`retainJobEvidence`, `reconcileRetainedEvidence` and `releaseJobEvidence`.
The read-only `collaboration.workflow.retainedEvidence@1` route inspects a known
saved operation. It does not browse arbitrary knowledge records.

Capture is explicit. The host resolves the original saved source effect,
provider, request/job IDs and exact task attempt; callers do not supply a
receipt, projection or hash verdict. The safe copy contains only the owner's
bounded public projection. Missing original sequence or incarnation remains
unknown; newly exported facts do not establish past source identity.

`SelectJobEvidenceBeforeSubmit` is an optional assignment choice, defaulting to
false. Opted-in terminal work with actual source candidates pauses before
submission so the Coordinator can explicitly retain and select copies, or
select an empty list. Default assignments and work without candidates preserve
normal automatic submission. Workers gain no PAO or Cortex write grant.

Submission keeps mandatory runtime/Programming evidence and its hashes intact.
Each selected copy is a separate `cortex.retained-job-evidence` item with an
exact knowledge revision-1 reference and its own projection digest. Its task
revision and attempt must match the original full submission exactly. A later
copy is an audit reference, not a rewrite of an accepted submission. Copy
fidelity gives no execution-success credit to missing, pruned, partial or
Unknown source work.

Lost or unverified capture replies reconcile by pure exact read of the saved
prospective copy. Recovery performs no new export and preserves the original
Unknown effect and uncertain acknowledgment. Unavailable copies stay explicit.

Release requires the current explicit provider capability and ordinary
knowledge-write consent. A project requiring unavailable native approval reports
release as unavailable. Cortex stamps the actor; callers supply only declared
provenance and a reason. Release appends one archived revision 2 while preserving
the source facts, body, link and acquisition. Revision-1 relevance describes that
exact capture revision; the revision-2 lifecycle receipt establishes release.
Incoming submission references still protect payload availability. No source
lease, PAO acknowledgment, automatic export or source deletion is implied.

## Evidence and limits

The controlled workflow session passed 66 checks through actual in-process
owner/native commands, Core/MCP and private stores with controlled host and
transport data. The progress session passed 26 typed checks and 42 native WPF
panel assertions, including actual stale/missing-history paths; its rendered
viewport was inspected. The retained-evidence session passed 39 checks with an
actual admitted private-owner listing/export and controlled Worker transport.
It covers separate runtime/copy proofs, release consent and pure lost-reply
recovery preserving Unknown. Neither session establishes enrolled pipes, model
execution, installed UI, physical display, deployment or production behavior.
Current milestone evidence and unfinished work are in
[DEVELOPMENT_AND_DEPLOYMENT_PLAN.md](DEVELOPMENT_AND_DEPLOYMENT_PLAN.md).
