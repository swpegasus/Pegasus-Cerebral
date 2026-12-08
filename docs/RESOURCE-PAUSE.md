# Resource Pause

Pegasus Resource Pause is a native desktop plugin backed by owner-only Worker commands:

- `resources.local.status`
- `resources.local.pause` with `rerouteEligibleWork`
- `resources.local.resume`

Pause closes local model admission first. The scheduler stops claiming local-model-bound legacy assignments and native workflow runs, but keeps owner submissions in their existing durable queues. Work bound to remote inference is not globally stopped by this local-resource barrier. Work that already owns an execution slot is allowed to finish. The model runtime then verifies that no accepted request still owns a model slot before it unloads every resident local model. An unsafe or incomplete transition leaves local admission closed and reports a fault; it never forces an unload.

Resume considers the models resident when pause began and reloads those still locally assigned, plus deliberately loaded models that remain unassigned. A model now assigned exclusively to remote inference is not reloaded locally. Local admission reopens only after every required reload succeeds.

The pause intent persists across Worker restart. A restart during draining or resuming restores a paused state; invalid retained pause data leaves admission closed with an actionable fault.

Resource Pause and `engine.work-hold` are separate durable owner controls. Work hold coordinates the engine's admitted work and has its own captured work, revisions and resume/cancel behavior. Resuming a work hold does not reopen local resources, and resuming local resources does not clear a work hold. Cleanup of a temporary transition must preserve any independently requested human resource pause.

The optional network policy uses the existing paired Worker protocol. A legacy root assignment is eligible only when an already paired endpoint advertises its exact receiver profile and reports immediate capacity. The scheduler changes that retained assignment's Worker binding before the existing remote execution path claims it. If no peer is reachable, eligible, or available, the assignment remains queued locally without an ownership change.

Native workflow runs remain local during this version of Resource Pause. Their durable workflow/effect ownership cannot be transferred through the legacy peer assignment contract. A future remote workflow protocol can extend this policy only after it preserves the same run, effect, receipt, cancellation, and reconciliation identities across the transfer; it must continue using the existing scheduler rather than create a plugin-owned queue.

The desktop mount contract exposes `menus` as an action-only Orchestrator slot. The tray reads this slot when its context menu opens, so a plugin can add bounded owner actions without taking ownership of the tray or application lifetime.

## 2026-10-13 central desired-model preference candidate

Resource Pause stores its desired local model ID in the central global `pegasus.resource-pause` settings coordinate, settings version one. The package retains the existing 1–100-character ASCII model-ID validator and 4 KiB bound. Complete nonsecret transfer includes this declared identity; portable transfer omits it and preserves the destination choice. An unavailable saved ID is shown as unavailable rather than replaced by another model.

The local-model panel separates saving preferences from **Activate saved local model**. Opening, reading, preparing legacy/pending data, saving or importing settings never starts an engine/GPU/model transition. Explicit activation first reads acknowledged central preferences and continues through the existing exact resource, model, engine and profile checks.

The original `resource-pause.json` is retained as a migration input. Preparation is explicit, requires an empty central coordinate, and reads at most 4 KiB before allocation. Save rechecks the file's SHA-256 preimage and uses central revision CAS. Each preparation is consumed by a save attempt; stale/failed/uncertain attempts require explicit reconciliation and have no legacy-write fallback. The original file is not deleted or rewritten by central adoption.

Workspace's related display preference is separate: `pegasus.workspace-actions/global` stores schema-one `plainResponses`, default false, in portable and complete transfer. Its checkbox is a draft until an acknowledged save changes presentation across conversations. Clipboard and draft actions remain explicit actions and are not invoked by preference hydration.
