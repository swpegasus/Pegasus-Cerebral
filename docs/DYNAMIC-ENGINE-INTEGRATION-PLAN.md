# Dynamic engine and plugin integration plan

Current engine checkpoint, 2026-10-08: helper-owned workflow bindings now let First Mate select exact plugin harnesses without preloading their schemas/input. A real Source/GB10 mixed Conversation/Programming wave completed and reopened after the final Worker restart, including a retained successful Release compiler receipt. The unchanged A/B packages and shared SDK remain pinned. Auditor analysis/command-review work is explicitly deferred and disabled; the future direction is a separate plugin-supplied LLM agent coordinated through the same small boundary. Autonomous fresh-plugin creation remains a later acceptance goal. See [helper workflow binding](ENGINE-PLUGIN-CONTRACT.md#helper-owned-workflow-binding).

Status: **the replaceable engine seam, model-idle adapter, bounded child-context coordination and optional workflow-audit host boundary are implemented**. Updated 2026-10-08. Source engine A/epoch 5 completed a real GB10 root-plus-two-helper canary and is promoted known-good; the earlier B package remains unchanged. The subsequent diagnostics Source restart preserved that selection, native owner-pipe route and all three saved draft hashes. Stable context framing, explicit resident KV prefix reuse and optional rolling 24-hour numeric diagnostics are implemented; see [context framing and KV reuse](CONTEXT-FRAMING-KV-CACHE.md). A short real GB10 diagnostics response completed, but the older remote Worker reports no cache measurements, so no cache-hit performance claim is made. The optional public stock Laya CPU adapter and exact tokenizer/weight admission are implemented. Eleven native/provider and SQLite checks passed with seven actual predictions; the ordinary Source audit packet needed 807 native tokens and was rejected against the unchanged 512-token limit. Its separate utility sample matched only 3 of 8 labels, so the provider is disabled and cannot gate normal engine operation. Native audit availability and judgment quality remain distinct. Autonomous plugin trials remain paused pending the engine-phase handoff; their next acceptance should use deterministic build/verification evidence and optional advisory absence must remain visible. Broader strategy extraction stays incremental.

## Initial implementation choice: two engine slots

**Owner proposal adopted for the design on 2026-10-07: A/B engine locations, one active engine.** Keep the current known-good engine in one slot and build/test the next engine in the inactive slot. Activate only after preflight and a bounded check; retain the prior slot for fallback. Two code locations do not require two active engines, duplicate model weights or duplicated plugin data.

Protect the sole known-good fallback while the newly active candidate is under evaluation. Do not rebuild or replace that inactive fallback slot until the candidate passes its bounded acceptance checks and is promoted, or is rejected and rolled back. Persist active and fallback slot, artifact digest/generation and matching configuration revision in the activation record. Startup alone is not promotion; only one candidate update may consume the two-slot layout at a time.

Illustrative relative layout, resolved from current product roots:

```text
ProgramRoot/
  Host/
  Shared/
  Engines/A/
  Engines/B/
  Plugins/

DataRoot/
  Host/                 # durable receipts, active-slot record, owner bindings
  Engines/<engine-id>/  # private settings and checkpoint versions
  Plugins/<plugin-id>/  # feature-owned mutable data
  Models/
  Tools/

ProjectRoot/            # source and ordinary build workspace
```

These names describe ownership, not a new installer migration or hardcoded absolute path. Reuse the established configured roots and shared libraries. Build in the project workspace and publish the inactive slot through the admitted activation path; never overwrite a running engine's code.

Each engine may define its own logical agents, harnesses, worker-role bindings, model preferences and settings. Physical worker pairing, credentials and admitted capacity remain host-owned. Resolve the engine's requested bindings against that verified host catalog; an engine configuration cannot invent authority or reach an unpaired worker. Keep the engine's exact configuration revision with its code selection so rollback restores a matching engine/configuration pair.

Engine output travels through the same typed host output/plugin contracts. Features and views do not need to know the engine's internal planning format. The candidate must declare required host/feature/schema support and checkpoint compatibility before activation. A mismatch leaves the current engine active; no forced data conversion or silent fallback to a different model/worker.

Retain shared plugin data and the latest host journal through a switch. Treat engine-private continuation state as versioned and potentially incompatible; a failed candidate cannot justify restoring shared data to an older snapshot. For the first delivery, refuse incompatible old work rather than implementing general migration.

Automatic fallback applies to engine startup, activation or engine-health failure. An ordinary tool/compiler failure is work evidence for normal recovery, not a reason to oscillate engines. If the known-good engine cannot consume the latest valid checkpoint, keep the affected work paused and the Configurator available. Do not promise that code rollback can reverse external effects.

## Shared SDK and DLL baseline

**Owner preference:** lock the verified Cerebral shared SDK/DLL baseline once the basic framework boundary is established. Record exact contract versions and artifact digests. Engine slots and feature plugins compile against that baseline and must not install private replacements of host contract assemblies or overwrite shared DLLs during activation. Resolve shared contract type identity through the host, not competing copies in different load contexts.

An engine/plugin update may replace its own code and private dependencies. It cannot silently upgrade the host SDK. Future optional capability contracts can be added separately when needed without changing existing feature contracts. Review changes to the common baseline only for a demonstrated issue; no opportunistic broad SDK restructuring is part of the engine extraction.

Cortex remains independently updatable under its own ownership. Check its published protocol/capabilities at the integration boundary; a Cortex update is not permission to replace unrelated Cerebral libraries. A required shared-contract fix needs an explicit compatibility/version decision and focused affected-plugin verification.

## Minimal first delivery

**Owner scope clarification:** keep the engine simple and make routine engine/plugin development possible while Cerebral stays open. The first implementation is only the host/engine seam, an adapter around today's behavior, and pause -> quiesce -> replace -> resume or rollback. Reuse current feature, journal, queue, transport and configuration mechanisms.

Keep the Chat window, draft state and independently launchable Configurator alive while the selected engine is paused or being built. Build an inactive compatible engine/plugin generation and attach it after validation; replacing active execution may pause work but must not close the Cerebral application. The hosting mechanism must permit releasing engine-owned code/resources independently of the host executable. Select the smallest viable trusted-module or supervised-runner approach through a bounded prototype; do not assume collectible unload alone proves that release.

Do not build a universal workflow editor, arbitrary cross-engine state migration, a second scheduler, a new event bus or all future provider interfaces in this first delivery. A first alternate engine may start new work and explicitly refuse incompatible old checkpoints. Extend only for a demonstrated feature need. Host executable or shared SDK changes can still occasionally need a host restart; ordinary engine/plugin rebuilds should not.

The remainder of this document records boundaries and future acceptance requirements. It is not a requirement to implement every section before the first engine seam works.

## 1. Intended boundary

Cerebral is the stable host skeleton. A selected **engine plugin** supplies coordination strategy: context construction, compaction, agent/harness selection, workflow advancement, queue ordering, recovery decisions and advisory checkpoints. Feature plugins supply capabilities through published engine-neutral contracts. Another engine can choose a different strategy while reusing those feature plugins.

The host retains the mechanisms needed to enforce accepted identity and permissions, publish validated capabilities, record effects and receipts, admit physical resources, deliver content, preserve data and manage engine generations. These mechanisms cannot depend on the engine whose failure they must recover from. The standalone Configurator and owner diagnostics remain usable without starting a model or a healthy engine.

Keep a small versioned host SDK. Host updates should become uncommon once the contracts stabilize; security fixes, platform changes and new incompatible contract versions can still require a host update. A promise that the framework will never need updating would be misleading.

```mermaid
flowchart TD
    UI["Chat, Configurator and optional views"] --> H["Stable Cerebral host"]
    E["Selected engine plugin: strategy and coordination"] <--> H
    P["Feature plugins: commands, sources, models and views"] <--> H
    H <--> W["Local or paired workers"]
    H <--> S["Effect journal, content and configuration"]
```

## 2. Source inventory and remaining boundaries

This table retains the original inventory to explain the broader extraction.
The selected-engine SPI and Worker workflow decision adapter are now implemented
as documented in `ENGINE-PLUGIN-CONTRACT.md`; those two former gaps below are no
longer outstanding. Queue/resource, model, context and auditing extraction remain
separate future work. Source engine A is now known-good at epoch 5 after the real
GB10 coordinator/two-helper check; this does not validate every proposed adapter.

| Existing source | Reusable foundation | Boundary still missing |
| --- | --- | --- |
| [WorkflowContracts.cs](../src/Cerebral.Contracts/Workflows/WorkflowContracts.cs), [WorkflowRegistry.cs](../src/Cerebral.Engine/Workflows/WorkflowRegistry.cs) | Versioned definitions/commands, pure advancement, frozen descriptors, capabilities and replay classification | Selected-engine SPI implemented; further strategy responsibilities still use existing default behavior |
| [WorkflowRuntime.cs](../src/Cerebral.Engine/Workflows/WorkflowRuntime.cs) | Intent committed before external effects; prepared/dispatched/unknown distinction; read-only reconciliation | Separate strategy from host-owned effect enforcement without weakening guarantees |
| [WorkerWorkflows.cs](../src/Cerebral.Worker/WorkerWorkflows.cs) | Worker composition and command discovery, now connected to the selected engine controller | The host runtime remains host-owned; additional strategy decisions need optional engine adapters rather than a replacement of durable enforcement |
| [JobScheduler.cs](../src/Cerebral.Worker/JobScheduler.cs) | Existing agent/workflow queues, request identity, admission and cancellation | Legacy kinds are agent/background/compact; generic image jobs and resource leases are not implemented |
| [ContentParts.cs](../src/Cerebral.Contracts/ContentParts.cs), [ContextProviderContracts.cs](../src/Cerebral.Contracts/Context/ContextProviderContracts.cs) | Typed attachments/resources and bounded revisioned context contributions | A generic admitted resource resolver; model adapters do not universally accept ResourceContentPart |
| [RoutingContracts.cs](../src/Cerebral.Contracts/Routing/RoutingContracts.cs), [RequestRoutePipeline.cs](../src/Cerebral.Engine/Routing/RequestRoutePipeline.cs) | Ordered bounded hooks, attribution and immutable original input | Engine-neutral lifecycle and declared support across desktop/dictation/service entry points |
| [DesktopPluginContract.cs](../src/Cerebral.Desktop.Plugins/DesktopPluginContract.cs), [DesktopMountContract.cs](../src/Cerebral.Desktop.Plugins/DesktopMountContract.cs) | Optional presentation/settings/input interfaces and versioned mount discovery | Known slot names are not proof of support; lifecycle quiescence and safe third-party isolation need explicit treatment |
| [AUDITOR-INTEGRATION.md](AUDITOR-INTEGRATION.md) | Provider-neutral advisory boundary with revision/digest/deadline checks | Optional native provider implemented but disabled after failed context/utility qualification; further auditor-agent integration deferred |
| [ToolDispatcher.cs](../src/Cerebral.Tools/ToolDispatcher.cs), [ManagedProcess.cs](../src/Cerebral.Tools/ManagedProcess.cs) | Scoped cwd/script entry checks, registered executable/argv and descendant cleanup | Those checks do not impose an OS sandbox on executed code |

The broader inventory is source-inspection evidence. Actual engine-swap and
bounded send-path evidence is listed in the implemented contract document;
untrusted-code isolation, image generation and fresh-plugin acceptance are not
proved by this inventory.

## 3. Minimize connection families, preserve typed responsibilities

Use **one host service boundary with four small service families**, shared by engines, feature adapters and clients. These are proposed responsibilities; exact public names and fields are not committed.

| Family | Responsibilities | Explicit boundary |
| --- | --- | --- |
| Capability catalog | Discover bounded summaries; describe one exact capability/version/generation; expose readiness, requirements and unsupported states | A descriptor or discovery result does not grant permission |
| Operations | Admit and invoke typed commands; submit heavy work; inspect/reconcile/cancel; bind effects, receipts and resource leases | Input/output schemas stay specific to the capability; no unrestricted string-command dispatcher |
| Content | Resolve admitted revisioned references; bounded read, stream, excerpt, preview and cache | A locator is not a grant; no arbitrary path/URL access hidden in a resource reference |
| Events and projections | Cursor-based subscriptions, status, metrics and paged human/model projections | Observing an event cannot mutate work; display detail is not automatically model context |

Configuration, engine lifecycle and physical resource admission are host-owned uses of that boundary, not new per-plugin transports. Avoid a giant interface requiring every plugin to implement all capabilities.

Feature execution contracts remain separate from native desktop presentation contracts. A feature can contribute only a command, source, model provider, input hook, harness or view. A command-only plugin does not need a panel; a welcome view does not need an input mode; a settings window reuses the plugin's existing settings contribution. Plugin-private implementation types never cross process/package boundaries.

Reuse existing contracts and adapter entry points first. Do not create a second registry, journal, scheduler or content store merely to rename the current one. A compatibility adapter may be needed around an existing public contract; it must be bounded and removable, rather than one adapter per pair of plugins.

## 4. One operation lifecycle, several implementations

Give all meaningful work shared request/run/effect/parent identity, actor/project scope, exact capability identity, frozen configuration, deadlines, cancellation, bounded progress, outcome and evidence references. Model generation, build recipes, image generation and remote execution can have different typed payloads behind that lifecycle.

Fast bounded reads and input transformations can run inline. They still have identity and attributed outcomes; they do not need to consume a heavy-job queue slot. Work that owns a model, subprocess, long-running provider or substantial resource must use common admission and tracking.

Return a short observed status and receipt/reference. Success acknowledgement remains necessary to distinguish completed work from accepted, failed or unknown work. Full stdout, source, binary data and diagnostics remain available through bounded detail reads. The model receives only the useful preview and requests more when needed.

Add an explicit optional purpose/stage descriptor to future operation/event metadata so the UI can group real work without guessing from tool names. Keep that human label separate from observed state. A failed call retains its evidence; a run that later recovers may complete. A recovery decision can produce a brief activity event, without exposing private model reasoning.

Keep known-active provider work distinct from an unknown outcome. The current runtime accepts terminal or uncertain command results and retains its scheduler slot until a noncooperative command returns; simply returning early would allow resource oversubscription. A generic asynchronous job bridge therefore needs explicit active observations and retained lease ownership. The current model effect also reports that it has no durable inference-receipt lookup. A common envelope cannot create missing provider recovery: a remote or image adapter must advertise and implement retained lookup before lost-response reconciliation can be claimed.

Local pipe and paired network transport carry the same typed meanings. The local pipe still authenticates the caller and constrains ownership. Remote transport adds pairing and authorized content transfer; an engine cannot bypass them. Bulk content streams separately from bounded control messages.

## 5. Engine-neutral features and replaceable strategy

A small proposed engine SPI needs a descriptor, initialization against scoped host services, bounded strategy advancement, pause/checkpoint, checkpoint compatibility validation, resume and disposal. The engine returns typed proposed decisions against an expected host revision and activation epoch. The host validates and commits them.

The engine chooses which accepted work to advance, which harness/agent to use, which permitted provider to request, which context sources to select, and when to compact or seek advice. It does not mint authorization, hold raw service/database credentials, fabricate observations or directly claim resources outside host admission.

The stable host task/effect ledger must support independent child operations without permanently imposing the default engine's one-current-effect or one-active-workflow-per-conversation model. Existing WorkflowRun, AgentHarnessSnapshot and ContextWindow types remain supported feature/default-engine contracts; they must not become mandatory representations for every alternative engine. Compatibility adapters need explicit support declarations.

A feature plugin should declare required host capabilities and optional preferred engine capabilities. Missing required support is explicit; no silent semantic substitution. Existing workflow definitions, commands, context providers and harness adapters can remain usable through the default engine. An engine-specific optimization is optional and declared, not a hidden dependency on the default implementation.

Distinct agent contexts retain task, role, selected sources, tool subset and result contract. The coordinator consumes bounded attributed results rather than merged transcripts. Logical agents can share a resident model; concurrent inference slots and resident models are separate measured capacities. Project defaults and per-chat overrides bind a harness and permitted resources at admission. Cross-project collaboration still requires explicit access.

Auditors remain optional advisory providers. Their results must be current and evidence-bound before the engine considers them. Absence or failure must not manufacture approval, and audit advice cannot authorize an effect. The optional Laya provider is implemented but disabled; analysis should later use a separate plugin-supplied LLM auditor agent, with any preliminary classifier independently optional.

## 6. Editable policy without changing admitted work

Use schema-validated, versioned declarative definitions for workflow steps, result bindings, bounded retries, role/harness selection, provider placement, priority, fairness, timeouts and resource limits. Steps refer to registered typed capabilities and their schemas. Engine-specific strategy can remain code in that engine plugin.

Editable owner-facing files can use INI/TXT where appropriate. Existing wire serialization need not change merely to avoid a JSON filename. Secrets stay outside portable policy. Configuration is data; do not add an unrestricted expression evaluator or script language to make it dynamic.

The Configurator previews the resolved provider/hook order, unsupported requirements and resource implications. Validate the complete candidate, reject cycles/ambiguous bindings or unsupported versions, then publish atomically with an expected revision. Invalid changes retain the previous valid configuration and expose the reason.

An executing operation keeps its admitted revision. A queued item that is not yet bound may resolve the new revision; an already admitted queued item needs an explicit safe rebind transition. Urgent pause, cancellation and grant revocation remain live host controls. Reverting a configuration does not undo effects already performed.

Roots for program files, mutable data, projects, shared resources, tools and models resolve through current product bindings. Registry/environment locators identify the installation; plugins receive a verified path service rather than inventing absolute locations. Agent identity does not create a separate duplicate tools/model installation.

## 7. Large content without large resident context

Keep full documents, images, logs and plugin-private records with their owning providers. Pass typed reference, revision/digest, media type, size and completeness metadata. Resolve approved ranges or excerpts on demand; remote workers fetch the necessary bytes through the content adapter. Not every resource belongs in Cortex.

Catalog summaries are small and paged; fetch one SDK/schema topic when selected. The current exact authoring binding must survive a large inventory and compaction even when it falls outside a displayed page. Preserve source/build/package fingerprints, unresolved effects and outstanding acceptance criteria in compact continuation state.

The engine can choose its context strategy. The host provides admission and exact model measurement, and enforces bounds. Content selected for a prompt is deduplicated by provider/source/revision identity, not merely by identical text. Compaction preserves required instructions, user requirements, active failures, current artifacts and provenance. A summary is not full-text evidence.

Human chat history and model context are different projections of the same durable facts. Render a bounded range, append/update by stable IDs, page older history on demand and unload it when leaving that range. Events, receipts, content caches and conversations need distinct retention policies. Preserve pinned/project work, active decisions, unknown effects and referenced evidence; deleting an index or viewport item must not silently delete its backing record.

## 8. Shared agent/image resource coordination

The selected engine proposes queue order; the host arbitrates actual worker/device capacity. Define provider estimates and observed usage separately. Leases bind exact worker/device, provider/model generation, admitted task and owner. Memory pools must reflect actual hardware; shared CPU/GPU memory must not be counted twice.

For the 8 GB minimum, begin with one shared text model and an exclusive image GPU lease. Stop new GPU admission, reach a safe boundary, checkpoint, verify text resources released, run the image job, persist its result, release image resources and restore the prior text binding. CPU or paired-worker jobs can continue if their resources and dependencies permit. A timeout or expired lease does not prove device memory has been released.

Around 4 GiB of local Cerebral-plus-worker RAM is a soft target. Keep 8/12/16 GB tiers configurable, with actual measurements before claiming fit. Dictation remains CPU on the bundled runtime; minimum-tier Laya placement is intended CPU policy, not a live provider claim.

The detailed deferred candidate research and acceptance gates are in [IMAGE-GENERATION-PLAN.md](IMAGE-GENERATION-PLAN.md). No image model/runtime is installed by this proposal.

## 9. Safe engine replacement and rollback

1. Keep the active known-good engine slot untouched. Build the candidate in the inactive A/B slot, then admit/inspect its identity, host/feature requirements, configuration and checkpoint format. Code and mutable data remain separate.
2. Pause new engine dispatch. Accept new user input only under an explicit durable pending-input policy. Reach observable quiescence; classify tracked effects rather than assuming cancellation succeeded.
3. Checkpoint host coordinates separately from versioned engine-private strategy state. The host journal, user data and plugin-private stores remain authoritative.
4. Test the candidate against isolated fixtures or a read-only snapshot with an effect simulator. Shadow decisions do not execute duplicate real tools. A later authorized canary uses a dedicated workspace.
5. Validate compatibility and atomically switch the active slot together with its exact engine/configuration revision and a new activation epoch. Revoke old decision/dispatch leases. Apply the new engine only where its checkpoint compatibility is proved; do not mark the candidate known-good merely because its process started.
6. Monitor and, if needed, reactivate the known-good engine against the **latest** host journal.

Fence stale engine scheduling and context decisions. Do **not** discard a late provider receipt for an effect already dispatched by the old engine: retain that exact completion in the host journal, then let the current engine reconcile. Dispatched/Unknown effects never blindly replay during replacement or rollback.

Arbitrary engine-private state is not automatically portable. Unsupported checkpoints remain paused under their required engine; migration needs an explicit compatible adapter. Rollback restores engine selection/configuration, not an old filesystem or a pre-effect database snapshot.

An unload request is not proof of quiescence. Track generation-scoped callbacks, cancellation and native resources. A separate process provides crash containment but is not automatically an access sandbox. Treat in-process native engines/plugins as trusted code.

## 10. High-priority execution containment

The owner identified the approved-script/unrestricted-runtime boundary and explicitly deferred remediation at high priority. [DEFERRED-WORK.md](DEFERRED-WORK.md) records the work.

Current source checks a registered executable, bounded argv, allowed cwd and the PowerShell script entry path, then uses ordinary process launch. The process description explicitly disclaims an OS sandbox. A script can access paths not present in its launch arguments; build tasks and loaded plugin/engine code can also exercise the launch identity's rights. PAO recipe registration does not by itself change those rights. This source review is not a complete audit of the installed Cortex execution broker or a live escape test.

Plan one host execution-isolation adapter used by every engine. Compare AppContainer/LPAC compatibility, an isolated worker identity with audited access rules, and an optional disposable VM lane for incompatible tools. Verify actual launch identity; ordinary execution must never accidentally inherit a privileged broker identity. No silent fallback from requested isolation to owner/service permissions. Keep WSL optional and machine policy changes in a separately authorized implementation phase.

Windows AppContainer uses OS identities/capabilities/access checks for file, registry, process and network isolation. [Microsoft isolation documentation](https://learn.microsoft.com/en-us/windows/win32/secauthz/appcontainer-isolation), [launch and access model](https://learn.microsoft.com/en-us/windows/win32/secauthz/implementing-an-appcontainer). Compatibility with the required .NET/PowerShell/build stack must be tested before selecting it. Script scanning, execution policy, a working directory, reduced elevation or a cleanup job are insufficient proof of project containment.

Native WPF plugins currently execute trusted code in the host process. Supporting untrusted plugin code may require a separate provider process and data-driven presentation adapter; catching ordinary exceptions or using a collectible load context cannot establish that security boundary.

## 11. Implementation order and evidence gates

| Phase | Bounded change | Required evidence before expanding |
| --- | --- | --- |
| A: inventory and contract draft | Map existing feature dependencies; classify mechanism vs engine strategy; draft exact host/engine descriptors and compatibility rules | Existing plugin behavior represented without a whole-SDK requirement; independent review; no new grants |
| B: host/default-engine separation | Preserve current journal/dispatch enforcement; put present behavior behind a default engine adapter | Existing policy, cancellation, restart, compaction and unknown-effect tests pass; no ordinary-chat regression |
| C: replacement canary | Add an intentionally small second engine with a different strategy using the same existing feature plugin | Real pause/activation/rollback; failure before/after activation; late receipts; no duplicate effects; Configurator works with failed engine |
| D: policy and shared resource jobs | Declarative bounded workflow/harness policy; generic provider/resource bridge using existing scheduler services | Revision rebind, fairness, cancellation, CPU/remote overlap and honest release/restore behavior |
| E: optional providers | Image generation, Laya, notifications, word replacement and new source adapters in separate bounded lanes | Provider-specific live controls, resource, persistence and recovery evidence; no fixture labeled live |
| Release gate: containment | Select and test the deferred OS execution boundary | Harmless forbidden-path/registry/network/child/handle fixtures and supported builds under the claimed isolation |

OS containment research should run early alongside the contract draft; do not wait until release to discover that the chosen plugin process model cannot be constrained. Its machine-level implementation remains deferred.

Keep the immediate autonomous-plugin acceptance test separate from this refactor. Generic authoring fixes may still be exercised against the current default engine, but a compiled or presented plugin alone is not functional acceptance. Do not package an installer until the active goal's real controls, persistence, error handling, restart and capture gates pass.
