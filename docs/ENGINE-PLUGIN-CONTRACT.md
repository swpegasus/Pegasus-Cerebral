# Replaceable workflow decision engine, protocol 1

Implemented and verified on 2026-10-07. This is the first engine boundary: separately compiled strategy code can be initialized, evaluated, paused, replaced and rolled back while the Worker transport and desktop remain running. The existing workflow feature definitions, effect handlers, journal, grants and resource ownership remain host services.

The context planner, model implementation, agent cooperation and auditing strategy have **not** all moved into this plugin. Extract those incrementally through explicit adapters. Do not describe the first boundary as a complete replacement of every existing `AgentEngine` responsibility.

## Ownership and layout

Resolve paths from the running product roots. An engine slot contains immutable strategy code and its matching settings; it never contains chat history, plugin data, model weights or credentials.

```text
WorkerProgramRoot/
  Cerebral.Engine.Contracts.dll     # one host-owned shared SPI
  Engines/
    A/engine.ini
    A/engine-settings.ini
    A/Cerebral.Engine.Default.dll
    B/engine.ini
    B/engine-settings.ini
    B/<candidate>.dll

WorkerDataRoot/
  Engine/selection.ini              # atomic active/fallback selection and pins
  engine.db                        # existing latest workflow journal
  ...                              # existing feature data and configured roots
```

The Worker defaults to `AppContext.BaseDirectory/Engines`. The local development Worker accepts an explicit absolute `--engines` root for isolated acceptance tests. The shared SDK stays outside both slots. Existing model, tool, plugin, project and user-data locations are retained.

The normal Worker build seeds slot A only when `A/engine.ini` is absent. A build must never overwrite a populated active or known-good slot. This change does not implement installer/publish packaging; that remains separate work.

## Shared SPI

The authoritative types are in `src/Cerebral.Engine.Contracts/EngineContracts.cs`, assembly version `1.0.0.0`. An engine implements only:

```csharp
public interface IEnginePlugin : IAsyncDisposable
{
    EngineDescriptor Descriptor { get; }
    Task InitializeAsync(IEngineFeatureHost host, EngineConfiguration configuration,
        CancellationToken cancellationToken);
    Task CheckHealthAsync(CancellationToken cancellationToken);
    Task<EngineDecision> EvaluateAsync(EngineRequest request,
        CancellationToken cancellationToken);
}
```

The descriptor declares its identity, version, protocol version, state format and supported input/output pairs. Protocol 1 requires `stateless/1`. The host supports these adapters without changing the shared SPI:

| Input | Output |
| --- | --- |
| `cerebral.workflow.transition`, version 1 | `cerebral.workflow.step`, version 1 |
| Optional `cerebral.model.idle`, version 1 | `cerebral.model.idle-decision`, version 1 |
| Optional `cerebral.agents.plan`, version 1 | `cerebral.agents.assignment-plan`, version 1 |

The transition payload is an immutable serialized `WorkflowRun`; the step payload is the existing serialized `WorkflowStep`. See `Cerebral.Contracts.Workflows` and `WorkflowRuntime` for those exact public shapes. The SPI itself does not reference host implementation assemblies. A strategy can use the exact scoped pure feature evaluation to preserve existing feature behavior, as the separately compiled default engine does, or produce a supported step itself.

### Bounded child-context coordination

Added in source on 2026-10-08. The assignment input contains one to eight `{ profileId, profileRevision, instruction }` entries. The default strategy returns detached assignments or `{ assignments: [], rejectedReason: "..." }` for its configured `maximum-children` limit (1–8; default 8). Rejection is ordinary work evidence and does not fault the engine. No feature fallback fabricates a plan.

The host checks frozen/current lead grants, helper role/revision, lineage, project scope, queue admission and a total limit of 64 children. Effect-bound child IDs make lost admission responses retrievable. Reconciliation only inspects existing children; a partially admitted wave remains uncertain and does not recreate missing effects. Child snapshots have separate conversations and lose delegation/collaboration grants. They receive their role plus bounded assignment, without the parent transcript.

The 2026-10-11 host correction, now active in the developmental Source, permits several assignments to use the same exact admitted helper profile and revision. The profile is reusable configuration; each assignment creates its own effect/index-bound child run and conversation, independent context, status and attributed result. Each copy counts toward the existing wave, engine and lifetime limits. An engine plan may not add copies beyond the requested case-sensitive profile/revision multiplicities. Exact revision and authority checks still apply to every copy. Private deterministic composition and conversation-policy checks pass. Matching Source host activation preserved all captured owner rows and exact shared SDK/SPI/DTO binaries. Live replicated-agent execution remains a separate acceptance gate; activation alone is not inference or complete hierarchy proof.

`WaitForWorkflowRuns` commits the child barrier to the existing SQLite journal. A waiting parent releases the existing scheduler slot. Only terminal outcomes release the barrier; an unknown effect remains nonterminal. The readiness query skips older blocked barriers. The resume signal contains attributed status, revision, a bounded result summary and a digest of the sealed outcome. Full results remain in their child journals. Parent cancellation persists cancellation to all its children and signals active child runners.

### Helper-owned workflow binding

The existing delegate action remains three fields per assignment: profileId, profileRevision and instruction. An owner-configured helper can additionally provide a strict object under AgentProfile.PluginSettings["cerebral.coordination"]: schemaVersion 1, exact definitionId, exact definitionVersion and object input, bounded to 8 KiB UTF-8. An absent setting retains the Conversation workflow. No shared SPI or desktop SDK change is required.

Discovery advertises only optional workflow identity/version/description alongside the helper's existing purpose. It omits invalid optional helpers without breaking ordinary chat; explicit selection gets an actionable admission rejection. The host preflights the whole wave for exact helper revision, registered definition, schema, package availability and effective child capabilities. Requirements for agents.delegate or agents.collaborate are rejected because child snapshots remove those grants.

Resolved workflow inputs are frozen beside assignments in the engine-committed plan. Child project identity is inherited through host metadata independently of the feature input schema. Conversation input gets the matching project scope; it cannot substitute another project. Feature-specific path validation and actual tool/profile restrictions remain in force; project identity does not impose an OS sandbox. Current bound input is static per configured helper, not a general per-assignment workflow editor.

Existing children remain retrievable after helper settings change. Reconciliation never creates missing work. The parent barrier prefers a string text or summary field, then retains the existing full-result fallback. It keeps bounded excerpts, truncation state and an integrity digest; full child results remain durable.

Acceptance on 2026-10-08: 60 binding checks plus 48 coordination/recovery checks use actual admission, SQLite, engine and scheduler with deterministic model/workflow fixtures. A separate 21-check lane uses an actual child Worker over its secured pipe without model inference. The real Source/GB10 chat engine-harness-coordination-gb10-20261008 created one Conversation child and one pegasus.programming:develop 1.3.7 child. Both completed; the Programming child read two source files and performed a real Release build with zero source edits. The exact successful build receipt was reopened after the final Source restart. This proves mixed workflow coordination and a build of an existing tiny project, not autonomous plugin creation or auditing. See .tmp/engine-helper-bindings-20261008/acceptance.txt for retained evidence.

### Optional workflow auditing

`IWorkflowAuditModule` contributes `IWorkflowAuditAdapter` through normal service-package admission. The host freezes the selected profile's narrow `cerebral.audit` policy (adapterId, required, timeoutMilliseconds), then reviews coordinator delegation and component completion checkpoints. An optional missing provider is visible; a required unavailable/gap assessment holds the checkpoint.

Owner direction on 2026-10-08: leave the auditor pipeline disabled/deferred during this engine phase. Future analysis and written assessment should use an ordinary independently configured LLM auditor agent supplied by a plugin. The engine schedules a bounded review and consumes attributed advice; it does not embed that model. A preliminary classifier may be optional if useful. Command/script review should bind exact executable/arguments or script bytes, become stale after edits, and complement deterministic permissions/validation rather than authorizing execution. No such agent or command-review pipeline was enabled in this phase.

Every review binds run/conversation revisions, input/proposal digests, engine epoch, provider generation/fingerprint, monotonic deadline and cancellation. The final conditional SQLite commit rechecks fresh state and retains an attributed `workflow.audit` receipt. The selected engine's existing commit fence prevents old-epoch actions. Advice grants no authority and cannot replace deterministic build, path or package admission. A noncooperative provider retains the scheduler resource until it actually returns. See AUDITOR-INTEGRATION.md for the generic provider bridge and remaining live gates.

### Model inactivity adapter

The optional idle adapter receives only `{ "idleMinutes": N, "idleMilliseconds": M }`, where N is the resolved nonnegative owner policy and M is monotonic inactivity. Its detached output contains exactly one boolean field: `{ "unload": true }` or `{ "unload": false }`. The default engine permits release at the owner delay; another engine can retain resources longer. An engine without this optional adapter uses the explicit host inactivity policy. A paused or faulted engine retains live models; dead process cleanup still runs.

The host owns the resident process and final release. It checks the exact instance, activation epoch, activity revision, current saved delay and accepted local work again under the model lifecycle lock. A strategy cannot shorten the owner's delay or release an occupied/quarantined inference slot. The inactivity timer restarts after accepted jobs or workflows finish, including tool/helper/human waits that outlast the last generation. Workflow interest reads only frozen main-model and compactor settings, one active record at a time; it does not load tool history or stop at a desktop viewport limit. Invalid or unavailable settings retain resources rather than proving idleness. Wall-clock adjustments do not advance the timer. The scheduler checks every ten seconds, so release can occur later than the configured boundary.

The owner command `models.idle.set` takes exactly `id` and integer `idleMinutes` in the range -1 through 10080. Minus one inherits the Worker's default, zero disables automatic unloading, and positive values specify minutes. This setting can change while loaded: it preserves the resident process and starts a new grace period. Other runtime changes retain their existing unload requirement. `workers.models.idle.set` adds an exact paired `workerId` and forwards the same setting through the authenticated owner connection. These are owner controls, not agent permissions.

Each paired Worker applies its own policy to work it actually owns. This adapter does not yet propagate a coordinator's intervening tool/human wait as a remote residency lease. Keep automatic release disabled on GB10 when uninterrupted remote residency is desired; no remote model was unloaded or changed during this implementation. Worker shutdown retains its existing process cleanup behavior.

Every request and decision carries `OperationId`, `WorkId`, `ExpectedRevision`, `ActivationEpoch`, `ConfigurationFingerprint`, `Contract`, `Version` and a `JsonElement` payload. Return the exact issued binding fields, the declared output contract/version, and a detached payload. The host rejects stale, substituted, oversized or unsupported decisions before committing them. Payloads are bounded to 4 MiB UTF-8 each; this is an envelope limit, not a suggested model context size.

`IEngineFeatureHost.EvaluateFeatureAsync` evaluates only the pure feature bound to the exact currently issued request, at most four times for that request. It is not a tool executor or permission grant. Effects run after the host validates the selected command, schemas, caller grants and durable intent. A replaced engine cannot execute an old decision or repeat a completed effect through the SPI.

Ordinary feature failures use `EngineFeatureFailureException` at the SPI boundary and remain work failures. They do not trigger engine replacement. Do not suppress that exception and report success.

## Package format

Each slot requires one managed entry DLL, `engine.ini` and `engine-settings.ini`. Protocol 1 does not load private managed or native dependencies. Model providers and native runtimes remain feature-owned. The loader supplies the exact host `Cerebral.Engine.Contracts` identity; do not package a private SDK copy into the engine.

Example `engine.ini` (replace digest placeholders with the exact final bytes' SHA-256):

```ini
[engine]
id=pegasus.default-engine
version=1.0.0
protocol=pegasus.cerebral.engine/1
assembly=Cerebral.Engine.Default.dll
assembly-sha256=<64 hexadecimal characters>
entry-type=Cerebral.Engine.Default.DefaultEnginePlugin
configuration-sha256=<64 hexadecimal characters>
```

Example `engine-settings.ini`:

```ini
[settings]
label=Default workflow strategy
```

INI is strict UTF-8, at most 32 KiB, one exact section, no duplicate keys, with `;` comments permitted. The manifest requires exactly the seven declared keys. Configuration permits up to 64 bounded ASCII letter/digit/hyphen keys. The DLL is at most 32 MiB. Manifest paths must be one local `.dll` filename, and the package path cannot traverse a symbolic link or reparse point. The host pins the manifest digest and matching settings digest in its selection record, then verifies DLL and configuration bytes against the manifest.

The entry type must be concrete, implement the shared SPI and have a public parameterless constructor. Its descriptor must match the manifest identity/version. Initialization and health checks must succeed before activation publishes anything. These digests establish byte consistency with the owner-selected package; they do not establish a publisher's identity or sandbox trusted code.

## Build and replace

Build only the engine project into a task-owned build directory. For example, build the default project using the registered `dotnet` tool with separate arguments:

```text
dotnet build <ProjectRoot>/src/Cerebral.Engine.Default/Cerebral.Engine.Default.csproj
  --configuration Release --artifacts-path <ProjectRoot>/<task-build-root>
  --disable-build-servers -nodeReuse:false -p:UseSharedCompilation=false
```

No Worker or desktop rebuild is needed for a strategy compiled against this same SPI. Inspect `engine.status` first; copy the final DLL and settings only to the slot whose `buildAllowed` is true, then generate `engine.ini` from those exact bytes. Do not copy the engine project's SDK output over the host's SDK. The slot status is an owner workflow rule, not an OS write lock; direct filesystem writes must honor it too.

Use **Configuration > System > Engine** for the normal owner controls. The underlying typed commands are reserved host operations:

| Operation | Exact arguments | Behavior |
| --- | --- | --- |
| `engine.status` | empty object | Read current epoch, selection, errors and slot availability. |
| `engine.pause` | `expectedEpoch` | Stop new admissions/decisions/dispatch at host boundaries. |
| `engine.activate` | `slot`, `expectedEpoch` | Initialize and activate an inactive candidate while paused and quiescent. |
| `engine.resume` | `expectedEpoch` | Resume a healthy selected engine. |
| `engine.rollback` | `expectedEpoch` | Restore the pinned fallback, keep latest host data, remain paused. |
| `engine.promote` | `expectedEpoch` | Explicitly confirm a candidate after at least one host-committed decision. |

Refresh before a retry after an epoch conflict. Extra/duplicate arguments are rejected. Commands are for the verified owner route; all agent/profile callers are refused, including profiles with general administration capabilities. A feature plugin cannot shadow the reserved engine command namespace.

Activation advances the epoch and remains paused. Resume, run a bounded functional check, then explicitly confirm the candidate. Startup/health alone does not count as acceptance. While a candidate is unconfirmed, both its active slot and the sole known-good fallback are protected; a second candidate cannot consume that fallback. Promotion makes the former slot available for the next build.

Pause is cooperative: an evaluation already in progress must settle/release before switching, and a prepared durable intent may finish preparation. An already-dispatched effect remains host-owned, can finish after switching, and must reconcile against its exact existing receipt. Rollback never restores an older database snapshot or reverses external effects.

## Failure and cleanup

Bad package hashes, identity, protocol, initialization or health reject the candidate and preserve the current selection. A malfunctioning active candidate pauses work; the scheduler makes one fallback attempt using its host-lifetime cancellation token after evaluation leases settle. The pinned fallback resumes only if the owner had not explicitly paused it. A cancelled load before publication leaves the attempt retryable. A genuine fallback failure leaves work paused with diagnostics instead of oscillating engines. On restart, an unconfirmed candidate restores the pinned known-good slot.

If no healthy engine is available, owner transport, health/settings diagnostics and Configuration remain available. A strategy failure does not justify fabricating successful work. Sibling uncommitted decisions from a faulted generation are refused.

Engine DLLs load from bytes into a collectible `AssemblyLoadContext`, so the loaded engine does not hold its code file open. `DisposeAsync` must release the host reference, finish/cancel owned tasks, stop threads, unsubscribe events and release all objects crossing into longer-lived services. Avoid registering engine-private types in process-wide serializer caches; a cache can keep that entire load context alive. Use shared data shapes or detached `JsonElement` values across the boundary.

Unloading is cooperative, not a hard termination mechanism. The host observes retired load contexts with weak references and refuses further replacements when 32 remain reachable. A cleanup exception pauses work with diagnostics. Protocol 1 assumes trusted cooperative managed engines; process crash isolation, untrusted code sandboxing, hard cancellation of noncooperative engines and engine-private checkpoint migration are not implemented. See Microsoft's [.NET unloadability guidance](https://learn.microsoft.com/en-us/dotnet/standard/assembly/unloadability).

## Acceptance evidence and remaining scope

Current verified evidence:

- 63 activation checks with separately compiled engines, real collectible loading/unloading and SQLite; feature/handler behavior is deterministic fixture behavior, with no model inference.
- 21 actual child-Worker integration checks through the secured local owner pipe and scheduler, using the existing review feature and SQLite. Covers profile rejection, pause/queue, alternate strategy, rollback, automatic fallback, missing-engine diagnostics and owner-only idle settings with strict fields.
- 25 model-idle checks using actual managed health-server child processes, SQLite, separately compiled default/alternate engines and virtual elapsed time. Covers full grace after long tool waits, frozen compactor bindings, active work beyond 200 viewport rows, occupied slots, live settings, stale decisions, malformed strategy output and rollback. These are process/runtime and deterministic-time tests; they perform no model inference or GPU benchmark.
- 41 remote owner-management checks with a fake transport and real SQLite, including the new fixed idle-setting route, loaded-model preservation, invalid-value rejection and agent authorization. No actual remote Worker was connected or updated in this lane.
- Existing store/runtime regression suites: 67 store and 35 runtime checks; output hooks, context planner and local-pipe host checks also passed.
- 88 deterministic native WPF Configuration checks, including lifecycle labels and disconnected behavior.
- The live Source app switched A to B and back to A without changing either chat or Worker PID during that switch. The selected chat and three persisted draft hashes remained unchanged; the existing desktop plugin SDK bytes remained unchanged. That Source B canary used the same default strategy code with different settings; a separately compiled alternate strategy was exercised in the child-Worker test.
- The actual Configuration Engine page was read from the live Source owner pipe, arranged and rendered without foregrounding a window, changing engine selection or persisting window preferences. The capture was visually inspected.
- An independent default-engine Release build succeeded with no warnings/errors while the Source chat and its existing child process IDs remained running. The active A manifest digest was unchanged; only the task-owned engine build output was produced.
- The updated default-engine B candidate was activated through the running Source owner pipe at epoch 4, then exercised through the real desktop send path on the configured GB10 model worker. Run `engine-native-canary-20261007` completed in 5,452 ms with `Native engine connection check complete.` Four host decisions committed, no engine error occurred, and B was explicitly promoted. The Source app remained open during activation and promotion; the prior Reed Note chat was selected again and all three persisted draft content hashes remained unchanged. This is one bounded real inference check, not a throughput, long-duration residency or autonomous plugin acceptance test.

The prior autonomous persistent-data plugin acceptance goal remains separate and unfinished. No installer, clean-machine deployment, new image provider, remote worker upgrade or inference benchmark is claimed by these checks. Subsequent work should move one strategy responsibility at a time into engine-owned adapters while retaining host-owned authorization, effects, durable data and transport contracts.

For an opt-in repeat on the default Source store, the test driver accepts
`--source-engine-canary <SourceDataRoot> <status|activate|promote|rollback> <expectedEpoch>`.
It checks the actual local owner identity, healthy quiescence and expected A/B
selection before mutation. It never starts a Worker, reads keys, changes models
or submits inference; functional work must be exercised separately before
explicit promotion. Do not use it as an unattended updater.

Protocol baseline hashes for this build:

| Shared contract | SHA-256 |
| --- | --- |
| `Cerebral.Engine.Contracts.dll` v1.0.0.0 | `05a684aa738c054e0ac991674236483320e85e1534317552d8945bf252a44143` |
| Existing `Cerebral.Desktop.Plugins.dll`, unchanged | `473aeff86e59abb21cdf1df1ad73a8a12ad4fdd77009e5053a01d61ca15fa206` |

These identify this development build's bytes; compatibility is checked using protocol and assembly identity, not a universal claim that every future rebuild has the same hash.
