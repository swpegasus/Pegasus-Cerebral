# Personality private Worker and owner-pipe integration plan

Historical preparation plan, 2026-10-13. Its held-execution status below is superseded by the retained [312-assertion Worker/pipe result](../../build/Plugins/SettingsPresets/personality-worker-pipe-verification.json) and later [Root-accepted provider/Engine fixture](../../build/Plugins/SettingsPresets/personality-provider-assembly-optional-receipt-root-acceptance.json). See [current component status](personality_voice.md) for scope and remaining normal-application acceptance. This plan and its fixed fixture command do not authorize a replay.

Status: Coordinator authorized Plugins-owned local graph preparation on 2026-10-13 after accepting the compatible Worker successor. The harness is compiled and independently reviewed. Actual child process, window, pipe request, fixture database and Source/installed activity remain held for the Coordinator's final runnable source/build/graph review and sequencing after GB10. Root accepted the service1.2.1 packet at225 qualified checks and the separate native1.2.1 packet at250 qualified checks; neither count is combined with this proposed integration.

The approved service1.2.1 handoff has now been sent to Cerebral Plugins and Integration. This plan is a separate local review artifact.

## Concrete artifact and folder boundary

The machine-readable graph is build/Plugins/SettingsPresets/personality-private-worker-plan.json. It contains27 exact runtime pins: Worker DLL/PDB from reviewed CompactorSchemaWorker and the other25 files from the original GenericContextWorker closure, plus five exact service package files, native3796751b and the four frozen native SDK references. Only two declared inputs changed; the other35 declared references and original13e/c525 pair remain unchanged. The critical pins are:

| Artifact | SHA256 |
| --- | --- |
| Worker | b11b7c82b52552390240e05f4e343ee329549ec27ff8e4bc1eac80bf3690cd2d |
| Worker PDB | 2cc064baead03ec9b271b420288473e1214300040bfd01b47c9125af8c1e028a |
| Contracts | c7f3b337f939cdc9b61c656947beaa5e3cceb6d0c73df029d072265595a91fa3 |
| Core | 4f29f7057d1794470b1ccec9841d4484c2e6f5f3439ddeb4d0979b9d8425eb57 |
| Client | 87394e5b366281bd815f58aedfd7a7af8a4dc35666118aa2630142927b95a667 |
| Engine | ead588fed7bb7ba901abdc1c86012298fab98ff20266f17ca62c31a270db84cf |
| Conversation | 55a6526f60d914ed44299c34b434f113c55f977db90bca870be4f822e4b3e171 |
| Personality service1.2.1 | 135e7ae53911e1632fb0cc02599abf67b53f92e260fcc3d9b777a1fb19461005 |
| Native Personality1.2.1 | 3796751b9cc5045d1844354d2b362f22b86e4eb491c4ab50104c030a3d667c53 |
| Desktop.Plugins | f8d0ac9e6060a50184585ecdccec0a8f937242e77993f86f459c001dd9f66e82 |

The only working subtree is the fixed existing component location:

C:\CodexProjects\Pegasus Cerebral\build\Plugins\SettingsPresets\personality-fixtures\worker-working

It is currently absent. After review, create runtime, packages/pegasus.personality, engines-empty, data, native-data and project children there. Snapshot only the pinned files through read-sharing handles that exclude writers during copy, then verify every staged byte hash. Worker DLL/PDB come only from the exact reviewed CompactorSchemaWorker pair; all remaining runtime inputs retain their original paths and hashes. Do not launch from live mutable outputs or consume any further compactor successor. The service child must be packages/pegasus.personality: ServicePackageLifecycle.cs534–541 derives the legacy package ID from the folder basename, and ServicePluginRuntime.cs86–89 checks manifest equality. The already accepted1.1.1/1.2.0/1.2.1 packets and outputs remain at their original paths.

Mutable service data is data/PluginData/pegasus.personality/personality-context.json. Native legacy fixture data is native-data/personality-presets.json, using the existing accepted native fixture serializer. Owner lead instructions are private SQLite-backed records accessed only through actual instructions.get/save(role:lead). data/Instructions/CEREBRAL.md is a legacy compatibility coordinate; current save does not imply an Instructions directory or file. No populated user data, Cortex profile, real model files or Source files are copied.

Proposed runner ownership is Plugins, through an additive --worker-pipe branch in its existing PersonalityEditorChecks test project and a Program.WorkerPipe.cs test partial. Root released this precise test-only implementation and resolved the private profile/host-binding seed. Actual execution still needs final source/build/graph review. The bounded exchange used one owner test-runner compile, a909a1, with0warnings/errors. Product/package/SDK/Core/Engine builds and accepted output replacement remain excluded.

Coordinator accepted Core handoff ddf7844dd6e6536d6b61ee32f593cdb5a53ac9159c2e55b3d132d97e8855db43 at source/compile/11 production-registry/schema/private-SQLite checks. The const:1 to enum:[1] correction is one source change relative to compactor predecessor d198; b11 additionally contains already accepted generic compactor changes relative to the older13e fixture Worker. Prior101 checks remain tied to d198/e10 and are not combined with these11. Neither establishes application startup, workflow submission or execution.

## Launch and transport

Use the signed local C:\Program Files\dotnet\dotnet.exe with the staged Worker DLL, UseShellExecute=false and CreateNoWindow=true:

```text
<fixtureRoot>\runtime\Cerebral.Worker.dll
--local-run
--model-admission-closed
--data <fixtureRoot>\data
--pipe-name pegasus.cerebral.personality.01a12d70.fixture
--pipe-instance 01a12d70255479f1958dfb1e59fda62e
--service-plugins <fixtureRoot>\packages
--engines <fixtureRoot>\engines-empty
```

The reviewed successor b11 PE/PDB binds the inspected Program source SHA256 da3ac1fdc78d3e5bc52ce095a0c1b8d9e61ad979ba574f18d06a499c94447ef9: explicit user pipe requires local-run and opens no HTTP listener; model admission is initialized closed. Keep it closed throughout. No installed enrollment, default-data fallback, listener changes or service registration is involved.

Use the exact Client87394e5b, Core4f29 and Contractsc7f3 with CerebralClient(new LocalWorkerEndpoint(...)). The client verifies same-user pipe security, product/protocol/instance handshake before dispatch. Owner commands pass profileId:null, letting the host author caller/origin/package/policy facts.

Native ExecuteServiceCommandAsync forwards directly to that actual client and preserves success/data/error, including the complete nested envelope2 and pendingPurposes. A manually constructed fixture host and stable DesktopConversationBinding supply the exact private data/conversation identity; this is frontend fixture evidence. It is not an actual Desktop catalog mount or owner-lifecycle acceptance.

Configured cooperative bounds are two starts of one owned child at a time,180seconds total including35seconds reserved for cleanup (work stops by145seconds),30seconds startup per start,10seconds per command,graceful shutdown within the same remaining deadline, and one software-WPF window for at most20seconds with programmatic actions. Startup-only health connection retries stop at the deadline; mutations are never blindly retried. Synchronous hashing, traversal and recursive deletion are not interrupted by these async tokens;180seconds is a cooperative/source-level budget, not an independently enforced hard wall-time claim. A hard bound would need separately reviewed outer owner enforcement. Report actual elapsed and cleanup outcomes. The first child shutdown is part of work and must finish before145seconds. Final cancellation/readback, disposal, graceful stop and process wait all share one remaining35-second cleanup deadline; do not start independent10-second command and30-second wait budgets.

The actual named-pipe frame maximum is4MiB. Measure serialized CommandResult bytes, including escaping. Check a retained eight-input envelope below that limit preserves every original/purpose. An over-frame refusal is a transport limitation, not a passing large-envelope result. No truncation, pending-item omission or weakened validation is allowed.

## Phase1: real producer, persistence and current-source seam

Start with empty private data, no agent/model/remote-worker/MCP/provider registrations, the real service package loader and its actual registered settings policy. The fresh task-owned packages repository contains only the exact pegasus.personality child and no .lifecycle override. The existing loader automatically loads that legacy generation; no activation or settings record needs manufacturing. Check owner service-packages.inspect({id:pegasus.personality}) for observed1.2.1/legacy/loaded and no restart requirement before any domain mutation. The successor b11 PE/PDB independently verifies Configuration.cs SHA256 bfd27a4bd0503175f3c5a3f53e43ff2a5221bcc6033d2a1886d0461c6cc4e4b8, matching the inspected current source. Its fixed Windows discovery includes more than dotnet. Read-only observations found dotnet, PowerShell, Git, Node,7-Zip andNSIS at their exact standard paths; Python314/BuildTools2026 candidates are absent, and the task-owned Parakeet child stays absent. The JSON carries six bytepins. Precompute only the exact existing fixed candidate set, require correct Id/Path/RequiresConfiguration=false/PrefixArguments=[], and verify exported id/path/argumentsOmitted:false. Unknown or changed bindings refuse; no arbitrary allowlist. Preserve these automatically discovered local executable registrations; it is not execution and must not be required empty or silently stripped. Remote worker/MCP/model/agent registrations remain absent.

1. Establish exact health/data/instance and closed model accounting. Use normal personality.preferences.save to create an enabled custom selection that has no prepared source. This normal route permits that state; the transfer enable route requires an exact source.
2. Through actual instructions.get/save, place a small synthetic recognized legacy section in lead instructions while preserving other private text. Create the reviewed native local legacy fixture under native-data. There is no external writer to retire in this fixture.
3. Produce deferred input through actual configuration.restore.preview/apply/status: one schema14 portable backup with role:pending and values:{}, then one schema15 settingsTransferMode:complete-nonsecret backup with one role:pending complete document using the same original full enabled definition. Each settings facet includes only its intended pending entry; host/paths come only from this private Worker and agents/models/remote-worker/MCP connections remain empty.
4. Capture real generated retained IDs and authoritative purposes through settings.plugins.transfer.get. The imported GUID-N PendingId is only a validation identity; Core generates its own retained ID and deduplicates identical purpose/document pairs. If eight-input actual transport coverage is implemented, supply distinct reviewed originals with the same exact selected definition and track each expected document; repeated identical complete input cannot increase the count. Otherwise report the concrete portable+complete actual case separately from fixture-only eight-input coverage. Confirm enabled active full values are unchanged.
5. Confirm normal personality.preferences.get/source.prepare preserve complete-pending refusal. Show the exact native pane with the actual pipe bridge. Review of unavailable enabled current + recognized legacy must refuse without source append.
6. Run the explicit cleanup action: capture original full values and local/lead preimages; disable/readback first; prepare the current disabled definition at exact central/store pins; perform recognized owner instructions CAS/readback; restore/readback the original enabled full values. Every pending document/purpose must survive.
7. Refresh selected Review. Match the preserved original document, canonical admitted values and package-produced review pins. Apply only the portable selection, then exact readback confirms original enabled values and the unrelated complete document/purpose/provenance remain.
8. Explicitly review/admit the leftover complete through the service commands using the same original definition. Confirm normal getter works and pending is empty before the context phase. This is a second deliberate selected admission, not an automatic drain.
9. Exercise one stale CAS refusal and wrong pipe-instance refusal. Include one native-frontend acknowledgement-loss injection after a successful real Apply pipe command, then exact-state reconciliation without replay. Report that fault as frontend injection rather than actual pipe failure. Unload/dispose the fixture pane; await command cancellation and reject late visual updates.
10. Close window/host/client, stop and await the exact first Worker child. Preserve the private database for phase2.

The public producer is supported by ConfigurationBackups.Settings.cs203–242: pending entry origin derives from the backup mode, then actual PlanTransferPendingIncoming appends only pending/purpose state. It does not rely on an invented defer flag, absent policy, owner validation claim or projected response.

## Phase2: proposed capture and accepted-snapshot readback

Root accepted the following private fixture precondition, confined to the stopped owned database. Public agents.save requires an existing local model at CommandDispatcher.cs839; a fully public model-free lead cannot be created through that route. This plan proposes exactly one in-process AgentProfile seed with StateStore.Put while the private Worker is stopped:

- lead role and local execution/model placement;
- profile ID personality-fixture-lead, nonlegacy name Personality capture fixture, and syntactic unregistered ModelId personality-fixture-unregistered-model; FollowsDefaultModel=true, with no ModelRecord, fake Worker/GGUF/GPU record or remote registration;
- Host.DefaultModelId equal that exact fixture model ID and Host.DefaultModelWorkerId=local; both profile worker IDs local;
- no Cortex/project-knowledge connection, idle/compaction off, Full Access off, no tool grants; AllowedRoots contains only the distinct <fixtureRoot>\\project working directory, not the managed <data>\\Projects coordinate;
- MaxSteps2 and MaxSeconds10.

Read the existing stopped-database host directly through StateStore. Write the matching Host.DefaultModelId/DefaultModelWorkerId tuple first and then the fixture lead, or commit the pair atomically through StateStore.Locked. Never call Configuration.Get while the fixture lead exists with a blank host default; serialize the persisted baseline only after the complete pair.

This is constructed private profile/host metadata setup, not public agents.save proof or actual model/default selection. It occurs only after the first owned child is stopped and the database/service.lock is released. Matching host binding prevents the frozen Configuration.Get53–64 legacy normalization from changing the fixture default. No default-model switch/import/load/provider operation is used. Pending restore precedes the seed; there is no restore after an unregistered fixture profile is present.

Preserve the Phase1 host's configured paths. Configuration.cs192 can replace a managed <data>\\Projects root and increment profile revision; the distinct fixture project root avoids that rewrite. During phase2 prohibit configuration restore, agent save, agent-scoped preference writes, agent-instruction save, default switching and host path changes.

Before restart record exact serialized persisted profile UTF8 bytes and Revision, the host DefaultModelId/DefaultModelWorkerId tuple and the private installation identity. After startup and after capture assert each remains unchanged. Compare the persisted record, not the accepted snapshot copy, whose FollowsModelBudgets field is intentionally projected. Also require no matching ModelRecord/provider/connection registration, model accounting still closed with no active model work, and the engine paused. If any condition is unavailable or changed, skip phase2 and report the actual boundary; never label a skipped phase as passed or repair live fixture metadata to hide the change.

Restart the exact staged Worker against the same private database with model admission still closed. Submit an owner standalone request using the frozen ConversationWorkflowContract ID/version, the fixture lead and the owned project directory. Supply request/conversation/profile/input only; caller, installation, package generation, accepted snapshot and grants are host-authored.

Read the returned/get workflow and verify edition5, actual private installation/package/generation, exact opaque Ready selection/digest/request template, and current settings/source pins. Local missing-model discovery returns Model:null before generic contribution capture; capture does not require a model lease.

The selected graph deliberately has an empty engine folder. EngineController then has no healthy selected engine and JobScheduler.cs668 skips execution while paused. Assert that state through engine.status. Actual jobs.workflow.submit can still capture and commit the accepted snapshot; history effects cannot run in this graph. Read the accepted snapshot only, request cancellation for the exact run and record the actual cancellation/status response plus effect absence. Store.Cancel immediately makes a queued never-started run Cancelled even while paused. A Dispatched effect instead yields Cancelling and an Unknown effect yields Waiting; either would be an unexpected boundary to preserve and report, not a terminal pass. A second disabled request may prove Omitted while the first snapshot remains unchanged.

After execution, this phase could prove actual host capture and accepted-snapshot readback on the constructed fixture profile. It cannot prove history restoration with the empty engine graph. It does not prove local context-provider body resolution, Conversation consumer adoption or model-facing personality insertion. Current Conversation source still reads the legacy personality view rather than generic contextContributions; a consumer successor would need its own reviewed pin. No silent substitution is allowed.

## Cleanup and reporting

Within one shared remaining35-second cleanup deadline, close/dispose the native pane, fixture host/client and Dispatcher, await in-flight completions, request cancellation for exact fixture workflow IDs and record their actual states. A queued never-started run should become Cancelled immediately; assert exact readback and no effects. Cancelling or Waiting indicates a different effect state and is not terminal completion. No effect execution is released by this plan. Send service.stop-local once with the remaining cleanup cancellation token and await the recorded owned Process handle with that same deadline. Do not add independent command and shutdown timeouts. Any forced cleanup is limited to that proved child tree. Never stop or touch existing Worker34428, Source, installed runtime or unrelated processes.

Confirm the owned child/descendants/pipe endpoint are gone and service.lock is released. Recheck accepted originals and staged pins. On success remove only the exact verified non-reparse worker-working subtree. On failure preserve bounded fixture/log evidence and report any incomplete cleanup; never delete a computed unchecked path.

Synthetic settings.get may return the fixture-generated key into private runner memory; do not log, persist in reports or forward any credential fields. Reporting uses only reviewed public binding metadata/hashes. Read-only empty-model/accounting queries do not authorize model loading or execution.

Results belong in the existing SettingsPresets folder as personality-worker-pipe-verification.json and personality-worker-pipe-tests.log. Report actual pipe/SQLite/package loader, constructed software-WPF frontend, fixture-only profile seed, and actual contribution capture/readback separately. Do not add historical225/250 checks. Do not claim physical input, actual Desktop catalog disable/drain, populated-user sanitization, external-writer retirement, model/provider/GPU/network, installed/Source or deployment verification.

Plugins owns the authorized test-only implementation/local compile. Root's next decision is review of the concrete runnable code, exact compiled graph and invariant/cleanup checks. The seed/default-normalization decision is resolved by the explicit matching private host/profile fixture metadata above. History restoration still needs a separately reviewed healthy engine graph. Core identified an exact13e production History output schema const:1 registry incompatibility before Submit. Coordinator accepted the equivalent enum:[1] successor b11 and its separate11 focused production-module registry/schema/private-SQLite checks, and released only the explicit two-file Worker/PDB exchange for local harness preparation. Other35 declared inputs and original13e/c525 remain unchanged. All actual fixture execution remains held for final Coordinator review and sequencing after GB10.
