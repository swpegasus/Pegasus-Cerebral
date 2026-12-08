# Personality implementation: first private candidate

2026-10-12, America/Los_Angeles. Exact task: 01a12d70-2554-79f1-958d-fb1e59fda62e.

The human activated bounded personality implementation, superseding the initial research deferral for this assignment. A package-local preset admission engine is implemented and verified in the task-private candidate. Shared source adoption, actual host admission and native UI integration remain pending owner reservations. Source remains Root-owned and held.

## Implemented candidate

[PersonalityAdmission.cs](../../.tmp/personality-01a12d70/candidate/PersonalityAdmission.cs) adds a small adapter around the existing optional preset service and ContextProvider SPI. It adds no shared SDK types, model, scheduler, service, production dependency or Cortex namespace.

The host supplies its accepted WorkflowSubmission and a package-local PersonalityConsumer classification from trusted profile/consumer provenance. Capture applies only to User/owner, top-level pegasus.conversation:chat, matching profile and lead/UserFacingConversation purpose. Helper, compactor, auditor, programming, service and child consumers are excluded before optional component/storage access. Display names and lead role alone are insufficient.

Capture reads body-free preset settings once, validates the canonical provider/source/revision/hash, and retains immutable source and accepted-target metadata. A disabled preset yields no invocation. Missing/disposed/corrupt optional storage yields a bounded Unavailable diagnostic without a fallback style; cancellation propagates.

CreateRequest authors one read-only exact source reference, Optional, priority zero, before current input and at most2048 serialized provider bytes. Current context/exclusion revisions may advance without reselecting the source. Cross-request/conversation/profile/project/definition-version/history-boundary/consumer reuse fails closed. Later save/select/disable affects future captures only. Existing immutable source resolution and host normalization retain exact source handles and exclude Optional personality from compaction coverage.

The engine handles only stable preset selection. Temporary delivery, external memory/reference binding and voice binding are separate and absent from this slice. No real-user preferences, persona bodies or Books canon were retrieved or changed.

## Files and reservations

Only this task's new handoff and private tree were written:
- .tmp/personality-01a12d70/candidate/PersonalityAdmission.cs
- .tmp/personality-01a12d70/candidate/AdmissionTests.cs
- Private copied Program.cs, candidate service/test projects and early private-output props
- .tmp/personality-01a12d70/verification.json and private build output

The candidate links the existing service's three source files read-only and copies its baseline test harness. Before/after hashes match all four original source/test files. Shared examples, Core, Worker, Conversation, Integrator, desktop UI and project instruction/queue files remain untouched. No shared-file reservation is claimed.

Native Coordinator/Core/Plugins reservation messages from the interrupted turn failed. A post-reboot Coordinator request was explicitly rejected by automatic approval review for lacking direct trusted user authorization for that exact send. No peer accepted a reservation, and no alternate communication route was used. Direct human approval of the bounded coordination is the remaining messaging gate.

## Verification and review

Final Release build passed with zero warnings/errors against the accepted Core/Contracts/Engine/Engine.Contracts DLLs, without project references rebuilding those products. Their final SHA256 values match the pre-build values. Candidate service version is1.0.1; it has not been packaged, installed or activated.

The compiled console harness passed94 assertions:48 existing preset checks and46 admission checks. These are unit/local component fixtures with real file-backed preset storage and the compiled WorkflowRegistry, provider and ContextProviderNormalizer, using synthetic callers/consumer classifications/effect identities. They are not live host/model, SQLite workflow-journal, UI, network, speech or deployment acceptance. Fixture directory is empty after cleanup.

Coverage includes CAS and immutable retained sources, enabled/disabled selection, restart/reconciliation, read-only source requests, helper/compactor/other-consumer exclusions, changed-target rejection, negative revisions, byte limits, cancellation, malformed accepted IDs, malformed JSON and valid-JSON schema corruption, disposal, and missing exact sources without substitution.

Independent source review caught the missing InvalidDataException degradation lane; code and a valid-JSON schema999 test were corrected. Final source review found no remaining actionable issue. An initial internal-SDK-helper compilation failure and a later fixture-literal compilation failure were corrected before the final pass; their receipts remain in verification.json.

Evidence: [verification.json](../../.tmp/personality-01a12d70/verification.json). Final build job622fc3d4f0c9471d8a0eaa12d315ca59; test jobac2f438e1d034fbdaf0e4b183fcf8159. Admission source SHA2561cf3bfbb4cab2f45f7bf112be32bd3217151f388efd35429e2d9a72ae0bb8d38. Candidate service DLL SHA256c6fb729a7a70e259ca022613144e3a7a0bb2af7f28db6993047d8a5afdf25cf9.

## Concrete next acceptance

Core must reserve/implement the smallest host hook that classifies the user-facing consumer, captures the optional selection and exact package/dependency generation in the accepted private execution snapshot, persists the request and dispatches it through the existing durable effect path. Registered providers alone do not enter WorkflowPackageBindings.Capture. Current generation/revocation/grant checks must still run; an accepted package change cannot be hidden as an optional omission. Do not recapture live defaults while resolving accepted work. Demonstrate actual owner chat consumption, explicit omission, helper/compactor isolation and accepted-source restart.

Plugins/Configurator must agree the exact native panel/editor reservation. Existing owner commands support selectable/saveable presets, but the legacy desktop editor writes a marked lead Instructions section. Migrate that owned section explicitly while preserving unrelated text and selections; do not activate both routes. No UI claim is made by this candidate.

Cortex Coordinator retains any future namespace/profile/resource bindings. Do not invent names or a cross-product storage API. Speech's inspected contract remains transcription-only; synthesis, prosody and export need a separate provider capability and acceptance. Books remains unchanged.

## Continuity

Cortex became available after reboot. Exact-task compact start used project.pegasus-cerebral then knowledge.shared,4096 bytes; a selected historical SPI task was searched and exact-read only as reference. This task was created in the project namespace at revision1; cortex_finish recorded the verified candidate checkpoint at revision2 with status Open for the remaining host/UI integration. Current source resolves historical facts. No knowledge.user profile bodies, namespace provisioning or registration repair occurred. This candidate is a checkpoint, not completion of live personality adoption.
