# Cerebral modular coding guidance

This is the user's design direction for Cerebral and its component agents. Keep the application understandable and extensible through small contracts, replaceable components, native Windows interfaces and incremental verified work. This document guides development; it does not claim that every target boundary or hot replacement is already implemented, and it does not resume work held for review.

## Compact agent context

Build the smallest useful component. Cerebral's framework supplies windows, layout, identity, transport, lifecycle, durable execution and component discovery. A selected engine enables basic conversation and directs work through admitted effects. Plugins, extensions, harnesses, workflows and model providers add capabilities without making the framework domain-specific. Use existing versioned contracts, native local pipes and the current scheduler rather than another service or execution path. Keep mutable data outside replaceable code. Stage, validate, drain or pause affected work, swap and recover the known-good component without losing chats or artifacts. Preserve the accepted task and verified receipts across compaction; continue the next unfinished unit. Use Cortex for current tasks, to-dos, durable findings and bounded references, and project files for source, artifacts and detailed material. Read only the guidance needed now. Coordinate cross-domain contracts with their owners. Everyday UI uses Windows forms and controls; advanced JSON is optional. Report actual evidence, handle uncertainty without replay, and keep resource use bounded.

## Framework, engine and capabilities

| Layer | Responsibility | Behavior without the next layer |
|---|---|---|
| Framework | Basic windows, shared styles and mounts; product/instance identity; local pipe/client dispatch; component discovery/lifecycle; admitted durable effects and their state | The shell can open, inspect configuration and diagnostics, and select/repair components. It must remain usable when no engine or optional capability is available. |
| Selected engine | Basic conversation policy and work coordination; strategy, context and harness selection through explicit host adapters | With a compatible configured model/provider it enables basic chat. Missing model capability is diagnosed; an engine is not model weights. |
| Plugins and extensions | Domain tools, UI surfaces, skills, workflows, harness/profile contributions, themes, asset packs and optional integration | Enable only their declared contributions. Missing/disabled/failed optional packages must not take away the basic shell, recovery or unrelated capabilities. |
| Model/runtime providers | Declared text, image, speech, generation or other supported capability; bounded resource/slot execution | Route suitable work using verified capabilities and current availability. Unsupported capability is an actionable state, not a guessed fallback. |

“No functionality” at the shell layer means no embedded domain or AI work behavior; the small framework still needs the mechanics that load windows and safely manage components. The desired engine-led chat boundary is a development target. Today's host still owns workflow/effect/resource machinery and some conversation/model/context implementation. Preserve the accepted zero-optional-plugin and existing built-in conversation behavior while extracting those responsibilities incrementally; do not delete working host behavior just to make a diagram match.

### Clarified stable Worker and plugin target - 2026-10-13

A Worker is the model-facing tool on one computer. One Worker control host should support several replaceable model adapters/backends, resident model instances and inference slots through the same correlated streaming transport. It owns backend/model loading, capability reporting, model-specific preparation/counting, request streams, cancellation and resource cleanup. Conversation policy, task coordination, personality and domain workflows belong to Cerebral's selected engine and plugins, with generic lifecycle/durable execution mechanics in the framework. Today's Cerebral.Worker is a transitional combined host; separate these roles incrementally after the working baseline, preserving admitted work. Do not equate Cortex's native/2 multiplexing proof with Cerebral Worker transport support.

Adapters translate backend-specific roles, templates, tokenization, content kinds, generation options and stream outcomes. The common Worker contract must distinguish supported capabilities, model/adapter/instance identities and memory or slot availability; text context size alone does not establish image, audio, tool, schema, reasoning or cancellation support. A new ordinary model should normally be an asset or adapter addition rather than a new conversation engine or a Worker rewrite. Backend updates can be payload-only when their supported interface remains compatible.

Configuration provisions reviewed adapter/backend packages and model assets through one existing workflow for local and remote Workers. AI callers use that same admitted workflow to build, verify, stage, configure and use capabilities. Keep model family separate from CPU artifact target. The semantic contract is architecture-neutral; native binaries and dependencies target the destination OS/CPU/runtime. An x64 build can cross-target ARM64 with an appropriate toolchain; compiled output and actual remote hardware/runtime acceptance are separate evidence. Multiple backends may need owned native children, but do not create a separate Worker/listener/service per model or vendor.

Plugins own their private data, schemas and migrations. The framework manages lifecycle and availability and consumes declared public projections; it does not decode or migrate private plugin stores. Personality is an optional plugin-owned context contribution containing selected style/preferences/persona instructions. The normal engine/context pipeline combines it with task/history/other admitted context. No personality policy, presets or seed interpretation belongs in the model-facing Worker.

Use native form-style controls and generic contribution/layout interfaces for adjustable, rearrangeable, docked, undocked and floating panels. Layout ownership belongs to the shell; domain content belongs to plugins. Existing WPF is the current implementation. Today's sidebar/configuration mounts do not establish a top-document tab or complete docking support. Help owns its actual interactive component/workflow diagram and authored contract references. Tutorials, real screenshots and the live assistant remain placeholders until verified; a missing common mount is a bounded framework gap, not a reason to hardcode Help or switch UI frameworks.

The intended normal update keeps the framework running, drains only affected work and swaps compatible components through stable contracts. Stage a new A/B engine, verify it with a repeatable programmatic acceptance suite, then activate on pass. On failure retain the exact previously accepted engine without rerunning its unchanged tests; preserve accepted in-flight bindings and uncertain effects. Native cleanup, unsupported hot recomposition or incompatible shared contracts can still require an affected-host restart in today's implementation; report that actual limitation instead of promising arbitrary unloading.

Scale safeguards to personal use on a private network. Reuse current local identity/permissions, package/version bindings, state revisions, bounded inputs, cancellation and data-preservation mechanisms. Tie additional checks to demonstrated failures; do not introduce enterprise trust services, enrollment, attestation, elaborate proof ledgers or approval ceremony for ordinary optional capabilities.

### Central settings, layout presets and current development outputs - 2026-10-13

The human wants one Cerebral settings database and a common plugin settings contract. Core owns generic namespaced storage, revisions, named presets and export/restore plumbing. Plugins own the meaning, schema, validation and migration of their settings documents even when those documents are stored centrally. Keep plugin domain databases, artifacts and content separate from configuration. Reuse the existing configuration backup/restore and agent-scoped plugin-settings support; extend only the missing global/plugin/layout facets. A complete named preset can include Cerebral preferences, all participating plugin settings and window layout. Preserve settings for missing plugins so available parts of a preset remain usable.

The common window shell owns saving and restoring panel placement, visibility, sizes, tab groups, docked/floating state and window positions, including last-layout startup and named custom layouts. Restore must accommodate the available monitors. Full docking/floating remains a host implementation gap; the settings contract must not claim that gap is already implemented. Package-specific fields and migrations do not belong in the generic layout manager.

For current development, reuse the project build system and the existing build folder with fixed component subdirectories where separation is needed; standard bin/obj/deploy remain script-managed. Coordinate shared output ownership. Reuse current paths rather than creating task/timestamp/revision copies or whole-graph archives. Keep only necessary current binaries, source inputs and meaningful verification. The human explicitly removed new code-rollback packaging as a development requirement: diagnose and fix forward from source. Preserve chats, settings, plugin data and existing evidence; remove old artifacts only after exact ownership and dependency inspection. Accepted baseline inputs can be referenced in place. This direct instruction supersedes earlier blanket private-output/rollback defaults.

## Small contracts and clear ownership

Keep public input/output contracts small, versioned and independent of implementation. Discover a capability, read its exact schema/version, submit admitted input, and consume its result or reference. Consumers need to know what goes in, what comes out, how to cancel and what failure means; they should not need the provider's internal algorithm.

Use the existing command/event, workflow, harness, model-adapter and desktop contribution boundaries. In-process consumers use the supported SDK; local out-of-process consumers use the authenticated pipe; remote workers use their explicit supported transport. Those routes carry the same scope and outcome rules. Do not add a separate listener, scheduler, broker or generic shell endpoint per plugin.

For a generated service project, read `Service/SERVICE-SDK.md` alongside `PLUGIN.md` before implementing service interfaces. The reference contains selected declarations from the copied `sdk/service/Cerebral.Core.dll` and binds its SHA-256, assembly identity and module identity to the host's selected SDK. An equal assembly version alone does not establish compatibility. Scaffold inspection reports a missing, stale or unavailable reference; an existing project is not silently rewritten to match a newer checkout. Reconcile the exact copied SDK through an explicit source-setup change before relying on a stale card. This selected reference is not the entire SDK or an additional permission grant.

The host owns effects, grants, durable execution state, current revisions, resource ownership and adoption. Engines select strategy. Domain plugins such as Programming and Books own their domain data and rules. Cortex owns its separate continuity/retrieval and asset stores. No component opens another product's database as a shortcut.

Shared Core, Contracts, Engine.Contracts and Desktop.Plugins are frozen at the accepted binary baseline. Routine feature work must not replace them. If a demonstrated defect needs a shared change, bring the exact caller/provider incompatibility and smallest versioned correction to the coordinator. A stable contract permits implementation fixes and later optional capabilities; it is not a promise that framework implementations can never need updating.

The current contact/ownership index is COMPONENT-COORDINATION.md and component-chats/component-chats.json. Core owns Orchestrator/Chat; Configurator owns Integrator/Configuration. Before editing a shared file, resolve its owner and a concrete reservation with the coordinator. These labels coordinate work; they do not replace the user's authority.

## Dynamic replacement and component state

Make ordinary policy, themes, role/profile framing, workflow editions and placement choices configurable through their declared owners. Keep the fixed host mechanism small. Do not hardcode every task sequence, model name, machine, project type or capability into core.

Build engines and plugins independently against the actual selected SDK identities. Keep engine code in interchangeable slots and component data in durable owned roots. A replacement should validate identity, version, dependencies and content, stage a candidate, reach a confirmed safe boundary, adopt it and check health. Keep the last accepted component available for recovery. Rejected candidates preserve the current selection and owner data.

Accepted work retains its frozen engine/profile/model/contract and source identities. New defaults apply to new work unless an explicit supported migration changes that boundary. A UI switch reports active, transitioning, paused or failed truthfully. Pause affected queues or offload eligible new work rather than losing it.

Prefer hot replacement without closing Cerebral where the current contract supports it. A loaded native library, incompatible state shape or unconfirmed effect may require a deferred transition or consumer restart. Report that actual limitation, keep the shell and drafts available, and do not claim that Dispose/Unload proves memory reclamation. This is a lifecycle requirement to improve, not permission to weaken evidence or force a failed swap.

Paths remain dynamic: immutable libraries/resources are relative to the executing payload; durable data, project roots and explicitly configured external resources use their resolved product bindings. Never redirect the running binary generation to another installation's code using registry data. No build-machine absolute path should become a shipped default. Portable mode must use its own explicit marker/binding rather than another machine's registration.

## Native Windows user flow

Use WPF and the existing common theme/resources for a consistent windowed interface. Ordinary configuration uses labeled fields, combo boxes, checkboxes, tables, context menus and focused details. Keep common actions obvious, specialized actions contextual, and complex internal controls under Advanced. Do not require the user to edit JSON, name an SDK type, manage connection keys, or understand internal transport just to perform normal work.

Plugins contribute to existing mounts and configuration surfaces. Keep layout responsive/resizable and readable across themes. Internal schemas or export files may use JSON or another supported format; those formats are not the primary user interface.

AI control uses semantic commands and exact instance/conversation/component identities, not desktop focus or mouse simulation when a direct route exists. Manual and AI callers pass through the same admission. Expose inspectable public action, result, duration and error summaries; do not expose or persist private reasoning.

## Iterative building and truthful completion

Work in bounded units with clear inputs, outputs, owned files and acceptance. Reuse deterministic inspect/build/test/verify/status workflows where possible; use the model for choices that need judgment. Apply only the relevant SDK facets. A small plugin does not need every mount, input mode, service, tool or status contribution.

Keep the accepted goal, constraints, saved artifact hashes/receipts and next unfinished unit durable. Context compaction must not turn a continuation into a fresh build or remove required task/role anchors. Retain exact source coordinates for reduced material and fetch missing evidence before a dependent decision. Token reduction and valid JSON are not proof of semantic fidelity.

A conversation can contain later assignments. Preserve the accepted goal for its run while giving the latest current request precedence over historical creation instructions. A status question must not restart an older goal. Keep compact base/role framing stable ahead of task material where the provider supports cache reuse; changed presets invalidate their binding, and cached input still consumes context capacity.

A preparation is not a mutation; a generated candidate is not an accepted artifact; a successful build is not runtime acceptance. A completion claim must match the required checks for the exact current artifact. Source edits invalidate earlier checks that depended on the changed bytes. Do not repeat already-completed writes, builds or installs in response to a status question.

On failure, inspect the retained classified outcome, select a bounded correction, and continue if ownership and result are known. Detect repeated unresolved behavior rather than imposing a blanket limit on useful iteration. A post-dispatch unknown effect requires exact inspection/reconciliation; never blindly replay it. Preserve cancellation, bounded buffers/context/queues/logs, deterministic cleanup, memory/disk accounting and practical performance. Ask when a material user choice is actually missing.

## Cortex continuity and hybrid files

Every component agent uses the installed Cortex guidance and supported live schemas for tasks, to-dos, durable memory, references and recovery. Each chat binds its own exact CODEX_THREAD_ID; never borrow the original advisor's identity. Read applicable local recovery/binding files first. Start with an explicit ordered namespace list and a small bounded brief, search previews, then exact-read selected typed records. Cache full loaded revisions, not just a claim that something was read.

Cerebral work uses project.pegasus-cerebral; Cortex-owned work uses project.pegasus-cortex. General reusable knowledge goes to knowledge.shared. Relevant private owner preferences use knowledge.user only through its supported profile route and appropriate user-facing role. Audit references use project.pegasus-cortex-cerebral-audit. A namespace does not authorize an effect.

Keep each agent's objective, actual state, blockers and next action current. Use milestones/phase checkpoints and expected revisions/idempotent identities. Update or close tasks when their work reaches that boundary. Record only meaningful durable changes, corrections, preferences, evidence and decisions; repeated unchanged entries and every transient poll do not need storage. The coordinator reconciles the project queue; component owners keep their exact assignments current.

Use the hybrid system deliberately:
- Cortex semantic records hold compact continuity, tasks/to-dos, reference catalogs and provenance.
- Project files hold source, assets, detailed guides, build/test artifacts and task-owned evidence.
- Cortex's supported file-backed asset repository holds passive pinned resources and references outside semantic SQLite.
- Supported project/task files and generated bounded recovery material preserve the existing binding/offline contract. HOT is refreshed only through its valid exact-task mechanism.

Store exact resource/record IDs, versions, hashes and local references where appropriate rather than entire SDKs, transcripts or artwork in every prompt. Not every file belongs in Cortex. Keep personal data out of shared starter packs. Domain SQL/workflow receipts remain the authority for domain execution; a Cortex task summary does not replace an effect receipt.

Cerebral's product communication with Cortex uses its supported native pipe; Codex uses the installed MCP route. If an agent lacks Cortex tools, report the actual availability gap and keep a truthful task-local checkpoint through the permitted recovery path. Do not claim a central write, mint credentials, borrow another task ID, or repair persistent registration automatically.

## Agent capacity and review scope

The user clarified the limit as simultaneously active helpers: each ordinary agent and the Cortex coordinator may have one active sub-agent; the Cerebral coordinator may have up to three as necessary. A new helper or agent may replace or supplement idle/completed ones; reuse is useful but not mandatory. Apply the active-count rule to each parent, keep subtasks concrete and bounded, and use named peer owners for cross-domain contracts. Do not create additional active work merely to consume available slots.

The initial familiarization and contract-clarification checkpoint is historical. Applicable user/project instructions and the coordinator's current execution index determine later phase assignments. This guidance and advisor answers are reference material; they do not themselves authorize implementation, builds, model calls, activation or deferred features. Source, deterministic fixtures, compilation, runtime/provider/binary proof and native UI acceptance remain separate evidence levels.
