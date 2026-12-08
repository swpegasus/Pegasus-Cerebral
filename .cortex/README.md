# Cerebral local Cortex support

When Cortex is deliberately OFF/under maintenance, use existing bounded local
plan/checkpoint exports as passive reference and keep central writes deferred.
Do not start a CLI/cache/bootstrap route to wake it, repair services/registration,
clear barriers, invent HOT, or change the held legacy workspace permissions.
The installed/cache statements dated below are historical acceptance snapshots;
they do not prove current availability. The human's current OFF intent takes
precedence over routine first-chat bootstrap instructions.

The shared project binding is `project.json`, schema `pegasus.cortex.file-project/2.0`.
Project ID: `pegasus-cerebral`. Write namespace: `project.pegasus-cerebral`.
Ordered reads: `project.pegasus-cerebral`, then `knowledge.shared`.
The namespace and the Coordinator's existing exact open task were verified through the installed native Cortex tools. This file contains no credentials, machine data-root override or task-ID default.

Every agent uses its own exact Codex host task ID. Agents share the project metadata; their mutable local scopes are separate. The supported product commands are `offline init`, `offline status` and `offline refresh`, each with the canonical root and the calling agent's exact `--task-id`. `tools/CortexProject/Invoke-CerebralCortex.ps1` passes separated arguments to the installed public launcher and projects only approved metadata. Pass the task ID from your calling host explicitly; a resident PAO PowerShell process's inherited environment is not proof of the caller's chat ID.

Historical acceptance snapshot (2026-11-14/18): Cortex 2.2026.11.14.02.40.A was installed. The Coordinator and agent51c8 each refreshed and read their own private cache successfully against the installed ordinary user host. Earlier fresh-agent cache failures remain historical evidence. The Coordinator's native Cortex connection was restored on 2026-11-18. Native start, exact task read, checkpoint/readback and own cache sequence 10 passed; evidence is build/ReleaseFeatureVerification-20261113/ConversationHelperSchemaInstall01/native-cortex-reconnected.accepted.root.json. The earlier closed transport remains historical; agent51c8's native continuity also works. PAO last returned `maintenance_busy`; no fence change or repair was attempted during reconnection. Continue with the admitted ordinary-shell fallback when that fence is present. Root evidence is `build/CortexForwardInstallSource-20261114-U10R2/cache-runtime.accepted.root.json`. The product owns `rc/t-<product-derived-task-key>/` under the Cortex user configuration directory, containing `binding.v1.json`, `HOT.json` and its lock. Do not place caches in Codex history/visualization storage, derive sibling paths or hand-author HOT.

At first meaningful work in each new chat, verify this binding and the real calling task ID, use native `cortex_start`, then check that task's private cache. Initialize only `missing`; refresh an empty cache with expected generation `none` once, or a justified existing refresh with its exact current generation; read at most4096 UTF-8 bytes. Status/refresh use `snapshotGeneration`; cache-read returns a snapshot with `generation`. Cached data is passive-stale reference, never authority, loaded-revision proof or a replacement for selected typed reads. Reuse it during the task; refresh at meaningful checkpoints or invalidation. See the operations guide for separated arguments, binding checks and failure handling.

The separate legacy writable workspace offline journal remains held. `offline status/init` rejects the existing inherited LocalService write grant with `A registered project root grants write authority to an untrusted OS principal.` No workspace-journal HOT or scope is claimed ready. Do not retry that unchanged gate, alter existing permissions, remap the project or weaken trust. A private-cache failure can degrade to working native continuity; it does not authorize security repair.

For the legacy workspace journal only, after its admission is resolved, each agent initializes and refreshes only its own scope through the supported product. The product derives `.cortex/offline/scopes/t-<task-hash>/manifest.json`, `frames/` and `HOT.json`. Do not hand-create those paths or a root-level HOT file. The generated task HOT is passive, non-authoritative, at most 4096 UTF-8 bytes, and not a substitute for exact central reads. Refresh is explicit; no watcher or automatic sibling refresh is implied. Same-task refresh is not a compare-and-swap multi-writer contract.

Use native explicit-namespace continuity where available, installed PAO for supported execution, and the bounded exact-task local checkpoint when native continuity is unavailable. Offline cache admission is separate from the approved installed Cerebral repair. Read the project Cortex operations guide for examples and preservation boundaries. The full Cerebral delivery goal remains open.
