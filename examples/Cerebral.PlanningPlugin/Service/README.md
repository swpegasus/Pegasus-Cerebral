# Planning domain service 0.1.0

This package supplies three declared service features, each mapped to its own
registered resumable workflow command. It has no plan database, direct Cortex
transport, model dependency, native UI, or automatic plan creation.

| Operation | Contract at operation version 1 | Input |
| --- | --- | --- |
| `browse-plans` | `pegasus.planning.browse-plans` | Optional `limit` (default 8, maximum 32), `afterTaskId` cursor. |
| `read-plan` | `pegasus.planning.read-plan` | Exact `task` coordinate with positive revision. |
| `create-plan` | `pegasus.planning.create-plan` | Explicit `title`, `content`, nonblank `acceptanceCriteria`; optional `goalSelection`. |

Package SemVer `0.1.0` is distinct from the operation version and exact schema
digests. The schema-2 manifest requires both feature-invocation and continuation
host facets and the existing host `task-workflow-operation` contract from
`cerebral.host` in `[1.4.0, 2.0.0)`. The dependency is required. Loader compatibility
and declarations do not confer permissions or prove dispatch readiness.

For valid Start input that passes pure validation, the command yields exactly one
host operation through `PluginFeatureContinuationV1.Request`. Start is host turn 1
and the sole Resume is turn 2. A known `ArgumentException` from the stateless
input/selected-conversation validation instead returns completed `Failed` with
null Data, one fixed non-input Error and no child request or provider receipt.
Cancellation, invalid turn/re-entry and strict canonical-prefix violations remain
outside that conversion; duplicate-property and invalid-Unicode rejections retain
their existing exception behavior. Direct Execute refuses. The host frame retains
the original command and proposal, and the command never retries a child on Resume
or reconciliation.

Browse filters only the returned page to `kind=plan`, preserving the original
cursor, limit, `PageComplete`, and `ProjectComplete`. Empty filtered results with
a cursor still have unexamined pages. Read requires the exact requested
coordinate, full record, and plan kind. Create supplies only a plan definition and
explicit user text; the host reserves request/record IDs, namespace, project,
and actual Coordinator identity. `Accepted=false` in a successful pending create
is task-review state, not host-admission failure.

`goalSelection`, when present on create, has exactly `schemaVersion:1`,
`conversationId`, `eventId`, `runId`, positive Int64 `sequence`, Int64
`journalRevision >= sequence`, `visibleText` (at most 4096 characters), and
`truncated`. It represents one explicitly supplied visible original journal
entry or correction. Its conversation must match the host-supplied Main binding,
not the worker chat. It is provenance data, not a verified full-goal read, Cortex
Goal ID, or grant. It is never copied into native arguments, used to infer
criteria, or silently resolved to a newer goal. The native Planning package and GoalCard
now contain source-linked preparation/selection views; those views stage data for
separate host review and commitment, not provider or execution authority.

After a child was requested, domain results produced on Resume contain `result`
plus a closed `childObservation` projection. Pre-child validation refusal has null
Data and does not fabricate this envelope or a child observation. The projection
copies the original receipt's intent, proposal digest, status/code/summary,
original outcome and admission identities, without duplicating its output. It is
explicitly not an SDK receipt with an absent output; the full original child
remains in the host's execution record. Failed, unadmitted, unknown and unusable
children never become successful domain results. A child success that fails
domain checks remains recorded as child success while this adapter fails. The
adapter has itself run, so child rejection maps to adapter failure, not a claim
that the adapter was never dispatched. Unknown stays unresolved, never cleanup
or replay permission. The complete domain envelope must fit the SDK 32 KiB
output bound; oversize data is not truncated into success.

The linked pure contract is `examples/Shared/PlanningFeatureContractV1.cs`.
The focused verification passed 53 direct domain/unit checks in
`tests/Cerebral.PlanningPlugin.Tests`, using actual adapter methods with synthetic
contexts and host receipts. Those checks do not prove Worker launch, native pipe,
provider, permissions, physical input, installation or end-to-end operation.

Maintained source now includes the Planning desktop package, GoalCard action and
entry-selection UI, generic immutable input replacement/host commitment, native
service preparation/root adoption, and canonical original-proposal recovery and
captured-action recommit routes. Their source presence is separate from runtime
qualification. The same focused verification passed 128 registered controlled
checks in InitialServiceFeatureChecks, composing the actual registered Planning
service, Workflow runtime and private SQLite with a SCRIPTED owner and controlled
backend. Coverage includes selected original/correction provenance and truncation,
explicit plan fields, known pre-child refusals and a retained controlled Unknown
without replay. This does not establish loaded GoalCard/Planning native UI or
native ingress, cold-Worker restart recovery, live Cortex/provider, model work,
installed operation or full Goal delivery. The Unknown entry and task-owned SQLite
remain retained; this fixture provides no genuine Unknown cleanup authority.

Full Goal/Planning composition, shown native UI, real Cortex/provider and installed
acceptance remain separate gates. GenUI is optional; this package neither changes
the existing 0.1 renderer nor synthesizes assistant messages. This source package
is not advertised as end-to-end qualified.
