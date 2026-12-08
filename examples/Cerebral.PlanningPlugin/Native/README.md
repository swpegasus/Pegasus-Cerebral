# Planning native UI 0.1.0

This native package prepares browse, exact-read and explicit plan-create inputs
for the `pegasus.planning` service. It uses the existing immutable feature-input
snapshot SDK. Its view never proposes, commits, submits, invokes a provider, or
calls a generic service-command fallback. The separate host-owned action controls
display and commit the staged operation and arguments.

Browse is one page, default 8 and maximum 32. Plan-kind filtering preserves the
returned cursor and independent page/project completeness flags. An empty
filtered page with a cursor still has unexplored records. A selected preview
prepares an exact coordinate/revision read; it never substitutes a latest head.
Only a complete, validated, matching original receipt supplies visible results.
Unknown, failed, truncated and unusable data do not become plan content or a
repeated request.

Create requires the human's explicit title, content and nonblank acceptance
criteria. It creates kind `plan`; record/request IDs, namespace, project and
Coordinator remain host-reserved. Opening the view and browsing do not create,
claim, spawn, or infer anything. Pending `Accepted=false` is task-review state.

The shared create form is also source-linked into GoalCard. Selecting one visible
journal original or update there supplies only bounded entry coordinates,
revision, visible text and its truncation flag. It does not copy text into title,
content or criteria, synthesize a full goal, or identify a Cortex Goal record.
GoalCard's existing journal reader, popout and draft-only correction remain.
Its Planning dependency is optional; missing/incompatible service disables host
commitment while passive GoalCard behavior remains. Preparing data is not a grant
or provider-readiness proof.

Both manifests require schema 4, `plugin-feature-invocation/1` and
`plugin-feature-input-snapshots/1`. This package requires all three exact service
operations at package version `0.1.0` and operation version 1 with exact schema
digests. Package version and operation version are separate. The source-linked
pure service contract remains unchanged. No peer CLR object, private task store,
new host Planning operation or GenUI modification is introduced.

`tests/Cerebral.PlanningPlugin.Native.Tests` is a dedicated unshown WPF view test
with fake scoped host state and synthetic original receipts. Source authoring
does not establish a test pass. Root alone builds/runs the focused checks.
Physical input, native pipe, loaded-service/provider and installed operation are
not established by that fixture.

The generic host source now contains native service eligibility/preparation/root
adoption, durable canonical-proposal capture/read and captured-action recommit
routes. This UI uses that framework; it does not implement a private substitute.
Source presence does not qualify their live composition. The unshown fake-host
fixture and the controlled registered-service fixture remain separate evidence;
neither proves loaded GoalCard/native ingress, cold-Worker recovery, real
Cortex/provider, shown UI or installed Goal/Planning delivery.
