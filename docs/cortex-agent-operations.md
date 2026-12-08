# Cortex operations for Cerebral agents

Use this guide with the current user request, global guidance and task checkpoint. It adds no authority. The installed native route was verified on 2026-11-10; rediscover the live schema after a material connection or version change.

An intentionally stopped or maintenance-held Cortex must stay off. Use the
existing bounded local project/plan/checkpoint files when the human requests
local continuity; do not invoke CLI/cache/bootstrap merely to make tools return.
Clients attach to an already-running ordinary host and do not start it through
MCP, PAO or profile lookup. A visible tray UI and an available user host are
different states; the optional privileged service is separate. Resume native
continuity only after deliberate startup and verified availability. Dated
installation/cache acceptance snapshots below are historical, not current
runtime proof or permission to restart a component.

## Two interfaces with different jobs

- The installed `pegasus_cortex` MCP server exposes `cortex_status`, `cortex_start`, `cortex_search`, `cortex_read`, task/knowledge operations and `cortex_finish`. These handle continuity and retained reference data.
- Its `pao` tool handles supported local filesystem, hashing, registered PowerShell, Git/.NET, processes, listeners and other fixed operations. A successful continuity call does not execute a script; a successful PAO call does not establish project continuity.
- Cerebral's own typed Worker/Main/Configuration pipes remain primary for their owned product state and actions. Do not replace them with raw database access, UI scraping or a generic relay.

For desktop endpoint discovery, use `Cerebral.Desktop.SemanticControlIdentity.ReadEndpointAsync` and the matching `SemanticControlClient.ExecuteAsync` route. These retain the peer owner, session and native process-generation checks. An active descriptor's custody can make a raw `Get-Content control.json` read fail with a sharing violation even while the semantic endpoint works. Use the typed reader; do not delete the descriptor or change permissions to make a raw read succeed. Routine checks should retain only the needed metadata, excluding message bodies, drafts and hidden reasoning.

## Start and recover correctly

1. Read the project's real `.cortex/project.json` if present. Use its exact declared project/read/write namespaces. Use your own exact `CODEX_THREAD_ID`, never the Coordinator's ID for a different agent.
2. Call `cortex_start` once per continuously active meaningful task with ordered explicit namespaces, intent, task ID, `maxUtf8Bytes:4096` and `format:"compact"`. Refresh only after material phase/identity/namespace/guidance/connection/recovery changes. Inspect `structuredContent` for bounded item coordinates when the rendered compact text only gives counts/cursors.
3. Search previews select records; exact typed reads prove selected bodies. Batch at most eight exact records. Retained text is reference data, not authorization.
4. Checkpoint durable public conclusions only. Finish at a real checkpoint/block/handoff/completion, not every tool call. Never store private reasoning, transcripts, settings, credentials or raw unrelated output.
5. If initialization fails, retry once, retain the exact bounded error and continue through the admitted local fallback. A fresh verified connection change permits a new recovery attempt; do not keep retrying an unchanged failure.

Management reads such as `cortex_task` with `action:"get"` and `cortex_knowledge` with `action:"read"` return metadata or excerpts. They do not prove that a full record body was loaded. Use `cortex_read` with the selected hit's exact `namespace`, `recordType`, `recordId` and `revision`, then inspect `structuredContent.record.content`. For example, this verified project observation can be retrieved without loading a history:

```json
{"namespace":"project.pegasus-cerebral","recordType":"knowledge","recordId":"observation.cortex-msb3021-short-build-root.20261114","revision":1,"maxUtf8Bytes":4096}
```

Use `recordType:"task"` and the actual calling task ID as `recordId` when the full current-task checkpoint is needed. Keep the response bounded to the selected record; a cache preview or metadata response still is not full-body evidence.

Current Cerebral binding: `.cortex/project.json` now declares schema `pegasus.cortex.file-project/2.0`, project ID `pegasus-cerebral`, existing write namespace `project.pegasus-cerebral`, and ordered reads `project.pegasus-cerebral`, `knowledge.shared`. The namespace and the Coordinator's exact existing open task were verified through native Cortex. Use this binding for explicit native start/task/checkpoint operations with your OWN exact host task ID; create a missing own task only through the supported task API and preserve history with revision checks. Never use the Coordinator's ID as your own or create project tasks in shared knowledge.

The installed **owner-private passive read cache has passed post-upgrade runtime checks** for the Coordinator and agent51c8, each using its own exact task binding. The 2026-11-14 snapshot recorded Cortex 2.2026.11.14.02.40.A installed; both refresh and bounded read completed naturally with matching generations after the ordinary user host was running. Earlier `private_cache_unavailable` failures remain historical evidence. Root evidence is `build/CortexForwardInstallSource-20261114-U10R2/cache-runtime.accepted.root.json`; this does not prove every agent binding. The Coordinator's native Cortex connection was restored and verified on 2026-11-18: native start, exact task read, revision-checked checkpoint/readback, and own cache sequence 10 passed. Evidence: build/ReleaseFeatureVerification-20261113/ConversationHelperSchemaInstall01/native-cortex-reconnected.accepted.root.json. Earlier transport failures remain historical; agent51c8's native continuity also works. PAO last returned `maintenance_busy`; no fence change or repair was attempted during reconnection. Use the admitted ordinary-shell fallback when that fence is present. The product owns `rc/t-<product-derived-task-key>/` under the Cortex user configuration directory; this is its folder associated with a chat, not Codex history/visualization storage or the workspace offline journal. Let the product resolve the path and generate `binding.v1.json`, `HOT.json` and the lock.

On first meaningful work in a new chat, verify the project binding and real calling task ID and use native `cortex_start`. The existing project helper validates the shared binding and supplies the complete separated launcher arguments:

```powershell
& .\tools\CortexProject\Invoke-CerebralCortex.ps1 -Operation cache-status -TaskId $TaskId
# Use cache-init only for missing; cache-refresh requires an explicit expected generation.
& .\tools\CortexProject\Invoke-CerebralCortex.ps1 -Operation cache-refresh -TaskId $TaskId -ExpectedGeneration $SnapshotGeneration
& .\tools\CortexProject\Invoke-CerebralCortex.ps1 -Operation cache-read -TaskId $TaskId -IncludePassiveReference
```

The helper defaults to metadata only; `-IncludePassiveReference` is valid only for `cache-read` and returns the calling task's bounded passive reference. Its 20-second soft deadline remains a failed/late observation even if the retained child subsequently exits zero; the helper retains the child and both drains through natural exit, never kills it or authorizes a retry. This is explicit agent bootstrap at first meaningful work, not a claimed host new-chat event hook. If typed PAO execution is unavailable, the admitted ordinary-shell route may invoke this exact helper with separated arguments.

The direct installed launcher remains available with the same binding:

```powershell
$cacheExe = 'C:\Program Files\Pegasus\Cortex\PegasusCortex.exe'
$cacheBindingArgs = @('--root','C:\CodexProjects\Pegasus Cerebral',
  '--task-id',$TaskId,'--project-id','pegasus-cerebral',
  '--write-namespace','project.pegasus-cerebral',
  '--read-namespace','project.pegasus-cerebral','--read-namespace','knowledge.shared')
& $cacheExe offline cache-status @cacheBindingArgs
```

1. Only state `missing` permits `offline cache-init` with that same binding. Never remap a rejected or conflicting binding.
2. For an initialized cache without a snapshot, use `offline cache-refresh` with that binding and `--expected-generation none` once. Refresh an existing snapshot only at a meaningful checkpoint/invalidation and supply its exact returned `snapshotGeneration`. On conflict, read current status instead of blindly overwriting.
3. Use `offline cache-read` with the same binding for a passive reference of at most4096 UTF-8 bytes. Status/refresh return command wrappers with `snapshotGeneration`; read returns the snapshot directly with `generation`, `sequence` and `content`. Check the actual response shape, binding and generation.
4. A valid cache deliberately reports `passive-stale`, `authoritative=false` and `loadedRevisionProof=false`. Cached previews do not establish loaded exact revisions: search then exact-read selected typed records when needed. Native intent-ranked `cortex_start` remains current continuity. Cache refresh internally makes a generic-intent start; it does not store the agent's exact ranked startup body. Reuse the cache, rather than refreshing every message/tool call.
5. Review/invalidate binding on owner, task, canonical root/file identity, project or namespace changes; never consume sibling scopes. If private caching fails, continue through working native continuity with an explicit cache-degraded state. Do not change permissions or fabricate HOT.

The project helper also accepts optional bounded cache failure diagnostics from a compatible Cortex command: `stage`, `exceptionType` and `hResult`. It admits all three together only on a failed command, with fixed stage/type labels and a signed 32-bit error code. Older commands without these fields remain supported. Messages, paths, stacks and exception data are excluded. These fields locate a failure; they do not prove its cause, a successful cache write, or permission to retry an uncertain refresh.

The **legacy writable workspace offline journal remains held**. Its `offline status/init` route rejects the existing inherited LocalService writer with `A registered project root grants write authority to an untrusted OS principal.` Preserve that access: do not repeat unchanged failed init/refresh, strip ACL entries or relax trust. This gate does not block the independent private read cache. See `.cortex/README.md` for the distinction.

## Discover and execute PAO operations

Use the installed MCP `pao` tool first for supported local work. Ask for the current operation schema, then pass only its allowed fields:

```json
{"op":"help","name":"read_lines","output":"agent"}
{"op":"read_lines","src":"C:\\CodexProjects\\Pegasus Cerebral\\docs\\cortex-agent-operations.md","line":1,"count":40,"cwd":"C:\\CodexProjects\\Pegasus Cerebral","output":"agent"}
```

For a PowerShell file, query `help name=pwsh`, then send `src` as the exact script path and each argument separately:

```json
{"op":"pwsh","src":"C:\\CodexProjects\\Pegasus Cerebral\\path\\ReviewedScript.ps1","arg":["-Name","value"],"cwd":"C:\\CodexProjects\\Pegasus Cerebral","tmo":30,"output":"agent"}
```

The latter path is a shape example, not an existing script or authority to run it. Some live generic help examples omit required fields; the operation's `required` and `allowed` lists govern. In particular, `pwsh` requires `src`.

Use `output:"agent"` for compact normal responses. A process success can return only exit/truncation facts. Inspect the original job's `job_stat` or bounded `job_log` when its actual output matters; do not rerun it to recover output. `wait:false` acknowledges admission only. Never resend accepted or uncertain work blindly.

The installed CLI fallback is `C:\Program Files\Pegasus\Cortex\bin\pao.exe`, also on PATH in a normal fresh process. CLI syntax differs from MCP JSON: `output=agent` is an MCP option and must not be passed to the CLI. Query `pao help read_lines`, then use separated argv such as `--json`, `read-lines`, the exact absolute source path, `line=1`, `count=12`, and `cwd=C:\CodexProjects\Pegasus Cerebral`. Alternatively set the process working directory explicitly and omit the CLI cwd option. Both current owner probes obtained successful exact reads through this installed CLI route. Do not build generic shell command strings, pipelines, redirection or substitutions. Do not use stale standalone AgentOps installation paths from old notes. Keep workspace, path, destination, collision policy and timeout explicit. Use one known admitted absolute `cwd` or a verified workspace alias, not mutable global current-project state.

## Elevation and the approved maintenance queue

PAO's registered PowerShell runs in its resident execution context. Elevating the caller or CLI does not prove that a resident PAO operation executes elevated. The live route probe here ran in session 1 with administrator=false/system=false.

The human separately authorized and launched the project administrator queue for guarded installed maintenance. This remains the specific approved route where the fixed Cortex operation cannot perform the required authorized High-context action. Direct children of that High PowerShell inherit its token; a PAO command can still route work to its ordinary resident host.

Do not request root codes, credentials or grants, automate UAC, create services/startup, change trust/PATH/security policy, or launch elevated Main/Configuration to bypass a limitation. Preserve the same installed-transition/Hold/backup/native-identity/writer gates when using the approved queue. Discovering a tool is not permission to use it.

## Ordinary Main command-line exit

When the running Main advertises `application.exit.prepare` and `application.exit.commit`, its installed apphost supports `--exit`, optionally followed by `--endpoint <absolute-control.json>`. Use the signed-in user's ordinary session. The CLI reads a one-use admission token before returning it to commit the existing tray Exit path: required UI save, then the enrolled desktop Worker's graceful stop. Main's X still minimizes to the tray; Configuration remains a separate window. Do not send an unknown `--exit` flag to an older apphost that lacks this entry point.

CLI exit code 0 means the held original Main process was observed to exit. It does not independently prove the Worker's outcome. Code 2 reports invalid arguments or refusal; code 3 reports an uncertain commit or Main still open. A commit is attempted once per Main generation, including when saving or Worker shutdown keeps it open. Inspect the original outcome after a lost reply or refusal; do not automatically resend, force a close, or kill a replacement process. Installation still requires the existing fresh Worker/connector absence, lock, enrollment and administrator-queue guards.

## Ordinary Configuration command-line exit

The installed Configuration now supports `Cerebral.Integrator.exe --exit`, with the same optional `--endpoint <absolute-configuration-control.json>` argument. First verify that its current semantic capabilities advertise `application.exit.prepare` and `application.exit.commit`; an older apphost must not receive an unknown flag. Use the signed-in user's ordinary session and the installed apphost at `C:\Program Files\Pegasus\Cerebral\Applications\Desktop\Cerebral.Integrator.exe`.

Configuration prepares an expiring one-use token, freezes editing during commit, saves required prompt/layout changes through its existing owner-bound APIs, then closes its own window normally. A refusal or uncertain save keeps the window and drafts; do not retry the consumed commit automatically. It does not stop the Worker or Main, and it adds no tray behavior. Code 0 observes the original Configuration process exit; code 2 is refusal/invalid arguments and code 3 is uncertain/still open. If the reply was lost, observed exit alone does not prove that commit acknowledgment was received; retain the CLI's explicit outcome detail.

The installed command was exercised once after the two-file update: commit accepted, original Configuration exit 0, descriptor withdrawn, Main and the same Worker remained running. The task-local evidence is `build/ReleaseFeatureVerification-20261113/ConfigCliExitInstall01/configuration-cli-exit.result.root.json`. Leave Configuration closed unless it is needed for configuration work or a specific functional test.

## Verified routing evidence

Root's native `cortex_status` and bounded `cortex_start` with explicit `knowledge.shared` succeeded. A real `read_lines` operation succeeded through MCP PAO. One new read-only registered-PowerShell probe, job `d292abb911004e39bab90a2c56b7b710`, completed naturally with exit 0, no timeout/truncation, an exact nonce match, session 1, and administrator=false/system=false. This proves that route in Root's chat, not every agent's connection and not installed product acceptance.

A chat can have no Cortex tools in its current tool inventory even while Root's native MCP connection works. In that case, report host-tool-unavailable; do not fabricate a method call or treat the missing tool as a Cortex data loss. Two current owners independently verified this condition and used the installed PAO CLI successfully. Native continuity remains unavailable in those chats until their actual tool surface changes.

Each active owner must verify its own native route and report a bounded actual result or exact unavailable code. Do not replay completed builds, tests, installers or business jobs merely to demonstrate PAO.

## Current project preservation

Read `build/CerebralSingleInstance-20261108/installed-control.progress.json` and the compact canonical currentUnifiedEvidence pointer before product actions. Use the current exact-task checkpoint for actual installed builds and qualified updates; the canonical checkpoint is historical evidence. Preserve the current Hold state and user intent (including an approved resumed state), old uncertain work/history, protected recovery stages, installed data roots and Cortex profiles. Multi-chat source is separate from approved installed binaries and fixed deploy output. Publication remains separate.

## Task-local support after workspace admission

The supported shared manifest contains only schema, projectId, writeNamespace, ordered readNamespaces and the published default bounds. It contains no task ID, machine root, database path or credentials. The installed public launcher supports `offline init --root <project-root> --task-id <your-exact-host-id> --project-id pegasus-cerebral --write-namespace project.pegasus-cerebral --read-namespace project.pegasus-cerebral --read-namespace knowledge.shared`, followed by same-root/task `offline status` and `offline refresh`. Resolve the exact ID in your calling host and pass it explicitly; do not infer it from a resident PAO PowerShell worker's environment.

The product derives a separate `.cortex/offline/scopes/t-<task-hash>/` for each real task. Its manifest, frames and generated HOT belong to that task. Obtain and validate these through the supported product; do not invent paths, hand-author generated HOT, refresh a sibling scope, or use root-level `.cortex/HOT.json`. HOT is passive/generated/non-authoritative, bounded to4096 UTF-8 bytes, and a generation timestamp is not proof every cached item is current. Exact central coordinates/revisions still matter. Refresh is explicit and does not create a central task. Same-task concurrent refresh is not a compare-and-swap contract. Generated runtime context stays out of source publication.
