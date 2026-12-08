# Cerebral Personality and Voice component

## Current checkpoint: 2026-11-21

Task `01a12d70-2554-79f1-958d-fb1e59fda62e`, workspace `C:\CodexProjects\Pegasus Cerebral`.
The plugin-local per-chat service 1.2.3 source is frozen for Root review and Packaging's coherent
qualification, not built or runtime-accepted by this lane. The 14-file envelope is
`build/IntegrationClosureReview-01a12d3b/PersonalityCurrentBuild-20261121-01/service-chat-123/source-review.json`,
SHA-256 `796800429d9193c68a9a2bf2496e571e8656ab006649f7312938ff5022ba0552`.
Native owner 47fb owns Main controls and the one linked public template source. No shared
Core/SDK/Engine production edit, installed-data change, model execution or private profile read/import
was performed here. The service README documents exact DTOs, chat CAS, None/mode, old/new seed readers,
bounded source history and private import. Private content is never a public default. Older evidence
below remains historical. New builds/tests/installed-model acceptance are pending, not passes.

### AI Dictation / Speaking: accepted direction, design only

Extend existing `pegasus.ai-dictation`, preserving identity/settings. The future visible name is
**AI Dictation / Speaking**. One plugin owns capture, TTS, playback and audio arbitration; no second
voice plugin or routing between two plugins through Main. Speaking is additive, not auto-enabled.
Reviewed source: `AiDictationSession.cs`, `AiDictationPlugin.Controls.cs`, `.OneOff.cs`, `.Submission.cs`,
`.Lifetime.cs`, `DictationPlayback.cs`, `WinMmWaveCapture.cs`, `Cerebral.Speech/SpeechProvider.cs` and the
Desktop plugin contract. No audio, model, dependency, download or Books implementation is released here.

The two human requirements are distinct:

1. During Cerebral AI speech, dictation must not capture or accept input. Suspend it until actual
   playback end/stop; no open-mic barge-in.
2. During human dictation, pause or lower other playback, then restore only state this operation
   changed. Use per-app/session coordination, not silent system master-volume or microphone policies.

A package-local mode controller must gate every start path: shortcut, text-entry, automatic rearm,
microphone test, retained-clip Play and future typed consumers. Current controls stop clip playback
before microphone Start, but text-entry/automatic paths do not share a complete speaking gate.
The session already owns destination/binding checks, ordered phrase draining, cancellation and
retained uncertain audio. Playback observes MediaEnded/MediaFailed, cancellation and cleanup.
Reuse those boundaries; never clear pending human phrases silently just to enter speaking mode.

Before the first spoken sample, stop capture and settle its owned phrase work. Hold speaking mode
through synthesis, queued output, device playback and a measured echo-tail interval. Generation tags
must reject late audio/transcript callbacks and changed destinations. Paused speech retains the
reservation; explicit mic Start may stop it and await actual shutdown first. On terminal playback,
rearm only previously armed dictation with unchanged eligible target and no uncertain/pending work.
An unconfirmed helper/device shutdown blocks conflicting starts and remains visibly diagnosed.

Other-media coordination retains exact session identity, original/applied state and operation token.
Restore matching still-owned changes only; user edits or replacement sessions invalidate restoration.
Windows supports session volume and event-context identification; media pause is a request, not proof.
Per-app support and cleanup need Windows qualification. See
[session volume](https://learn.microsoft.com/en-us/windows/win32/coreaudio/session-volume-controls),
[event context](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-isimpleaudiovolume-setmastervolume)
and [media controls](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssession).

### Dia assessment and concrete gaps

[Dia](https://github.com/nari-labs/dia) is a 1.6B English dialogue TTS reference with audio conditioning
and two speaker tags. Upstream recommends roughly 5–20-second material and reports GPU tests around
4.4 GB VRAM at reduced precision on RTX 4090. These are author claims, not local measurements or
evidence of practical CPU TTS alongside Parakeet.

[Dia2](https://github.com/nari-labs/dia2) offers 1B/2B English models and up to two minutes per generation.
Stable voices require conditioning/training. Streaming intent is documented, but its streaming server
is upcoming. The reviewed [public engine](https://github.com/nari-labs/dia2/blob/main/dia2/engine.py)
normalizes a supplied script, runs generation, then decodes and returns a waveform. That API exposes
no incremental text feed, emitted PCM callback or cooperative cancellation parameter. Progress logs
and returned timestamps do not prove live audio streaming or bounded interruption. CPU fallback and
Windows dependency markers coexist with a CUDA-oriented package; Windows compatibility, CPU speed,
peak VRAM and first-audio latency remain unverified. The Notion demo was inaccessible. All references
are passive material, not setup commands or approved dependencies.

The first contained implementation can add a package-private synthesis adapter and isolated owned
helper with explicit model binding, bounded queues, job IDs, cancellation and actual playback end.
Keep ASR's recording-to-text `ISpeechProvider` intact. Measure cold/warm first PCM, speech gaps, peak
resources, cancellation-to-silence, helper exit and failure recovery on Windows. Text stays visible as
it arrives; highlight speech using actual audio timing, never fabricated simultaneous delivery.

Two source contract gaps need Root/user review before any outside-plugin edit:

- Desktop exposes committed lead messages, not ordered visible-response deltas. Completed-answer
  speech can use the existing event. Speaking during generation needs a small optional host stream
  carrying exact chat/request/message/generation, sequence, text revision/finality and cancellation/
  correction semantics. Do not scrape UI or speak reasoning/tool output.
- Dependency manifests support exact/minimum/exclusive-maximum versions, but the inspected Desktop
  host has no typed peer speaking-capability discovery/invocation contract. Define plugin-owned
  narration DTOs, then identify the smallest optional lifecycle-bound host seam if existing transport
  cannot carry them. No new shared registry/framework is implemented or assumed.

### Reusable consumers: Books remains parked

Reserve typed inspect/profile/save/preview/generate/status/play/pause/resume/cancel with bounded
schemas and explicit job/consumer identity. Future Books bindings are book-scoped narrator/cast
profiles, stable speaker IDs per line and pinned voice/model/conditioning references, independent of
Main's per-chat personality. Map provider two-speaker slots behind stable cast IDs; do not claim an
arbitrary cast in one Dia request. Long material needs bounded ordered segments and explicit resumable
jobs. Root will notify Books; no Books implementation, new source wave or revival occurs here.

The supplied ZIP already contains Gary's eight descriptive 0–100 targets in START_HERE section 4.
Use them for deferred controls/evaluation, never prompt numbers, TTS sampling settings, measured
capability scores or a basic-selector prerequisite. Learning stays off for distribution; private
profiles/voice samples require explicit owner actions and never become public starter data.

## Historical checkpoint: 2026-10-25

Current owner checkpoint: 2026-10-25, read-only retained-SDK4 compatibility review and optional adoption proposal. Exact Codex task: `01a12d70-2554-79f1-958d-fb1e59fda62e`. Workspace: `C:\CodexProjects\Pegasus Cerebral`. This existing entry is `docs/component-chats/personality_voice.md`; there is no separate `docs/personality_voice.md`.

The human's bounded implementation assignment superseded the initial research reserve. The implemented slice provides central style preferences, immutable sources and an existing generic context contribution. The **pegasus.personality service/native 1.2.2 pair** is source-implemented and qualified at the component/fixture tiers below. The earlier 1.2.1 private Worker/provider packets retain their exact historical scope. A general Personality Synthesis Engine, personal learning index and speaking interface remain unfinished. The [initial review](personality-voice-initial-review.md) and dated packets retain historical evidence.

| Module slice | Current evidence and status |
| --- | --- |
| Service settings, immutable sources and generic context adapter | Implemented in 1.2.2; build passed with zero warnings/errors; 50 in-process SDK assertions across separate Main/Worker contexts with deterministic settings. This is not normal Worker adoption. |
| Native editor and selected-import flow | Implemented in 1.2.2; Plugins' 256-assertion actual-service/deterministic-settings/software-WPF fixture includes six capacity checks. This is not actual mapped Configuration or normal application acceptance. |
| Private Worker/provider integration | Historical 312-assertion Worker/pipe capture packet and separate 13-mode/194-label provider/Engine packet remain qualified at their original pins. They do not become 1.2.2 normal-runtime results. |
| Normal adoption and actual context delivery | Personality remains optional and unadopted in this lane. Retained SDK4 hashes match Chat and Configuration; current metadata review is separate from runtime qualification. The existing provider-receipt and later ordinary consumer/model-delivery checks remain unexecuted here. |
| General synthesis, learning and voice | Intentionally deferred, unimplemented dependencies; no working learner, Cortex-index transfer or speaking interface is claimed. |

Root858 reports that the normal Main/Worker foundation is accepted, with Worker generation 79676. The earlier closure/reopen windows and old owner pins are historical, not current execution coordinates. Root alone owns the Desktop leaf update while retaining SDK4. These are Coordinator-attributed runtime facts, not a new process or application observation by this lane. The original Dictation 1.1.3 crash remains historical evidence. Personality's optional pair may join a later compatible batch; it is not a prerequisite for the UI/dictation update and adds no new approval gate.

## Current scope and ownership

Personality owns service source, settings policy, eligibility, codecs, immutable sources and focused service tests. Plugins owns the native editor, desktop manifest and shared package assembly/testing. Core owns generic acceptance/lifecycle; Engine owns Conversation consumption. Current assignment permits read-only package/source/metadata review, this owned brief and one compact SDK4 proposal only. No SDK/product source or binary changes, builds, fixture replay, runtime/model/API/UI execution, catalog/settings/profile writes, service restart or activation are part of this checkpoint.

Root's earlier focused compatibility release produced the qualified 1.2.2 pair. That release and its completed checks are historical evidence, not a request to rebuild or replay them. Shared SDK/Worker changes remain outside this lane. Existing generic hooks cover the preset adapter; personality eligibility, styles, private data and codecs remain entirely plugin-owned, with no new shared API needed.

Exact coordination contacts: Cerebral Coordinator `01a12d3c-3e5c-74c0-ac4e-90757108c5a8` and Cerebral Plugins and Integration `01a12d3b-47fb-77c2-873d-d2a3671757c8`. Root corrected the shared contact status to `private-implementation-qualified-normal-adoption-pending`; exact IDs, title and brief remain unchanged. No duplicate contact-status patch is supplied. The historical chat title does not defer current source work.

## Implemented

- One optional `IServiceWorkflowContextModule` / `IWorkflowContextContribution`, one exact-source provider, owner commands and pure settings admission/projection. No model tools, inference provider or additional scheduler/service. The earlier Core/Worker source audit found no persona/personality policy; generic hosting stays separate from package policy.
- Central schema-2 preferences at `pegasus.personality/global/null`: enabled, selectedPresetId and current customPresets. Absence defaults to disabled. **Cerebral** and **Succinct** are immutable built-ins. Cerebral's generic authored text is not proof of automatic learning from the owner.
- Eight current custom definitions, eight retained custom source identities, 32 retained revisions total; no automatic eviction. Names allow 80 UTF-16 code units / 320 UTF-8 bytes. Style text allows 120 words / 1,024 UTF-8 bytes. Private source file: 96 KiB; serialized provider output: 2,048 bytes. Editable preferences and accepted-work history are distinct.
- Explicit preparation records the selected definition. Capture reads prepared sources without writing/repairing. Accepted work retains exact source ID/revision/hash despite later selection, disabling or definition changes. Missing/unprepared/corrupt sources refuse or become explicitly unavailable; no substitute is selected.
- Automatic scope: owner-facing top-level lead Conversation on the local orchestration host. Helpers, compactors, child and service-origin work are excluded. WorkerId describes orchestration; ModelWorkerId independently selects inference. Local orchestration with remote inference remains eligible, but remote persona delivery was not verified here.
- One Optional user-role style reference, priority zero, before current input. Generic normalization and Engine context composition precede model preparation. No private style interpretation belongs in Core or model transport.
- Settings changes can affect newly admitted work. Observing a changed service binary generation currently requires an affected-host restart. Accepted bindings remain frozen.

Both desktop and service dependency contracts support exact pins and minimum-inclusive / maximum-exclusive ranges. This pair declares no dependency on a separate synthesis/learner package. Future consumer adapters can declare a tested interval or exact pin once the provider exists; the current preset adapter does not establish that general synthesis service or a Books consumer is shipped.

## Native controls and unfinished flows

The native panel implements Enable, preset selection, name/text editing and size feedback, New preset, Save and Reload/discard. Built-ins are read-only and can be copied into custom drafts. The independent retained-import pane supplies Reload imports, Review/prepare, Apply selected import and recognized legacy-section removal. Complete pending imports deliberately block ordinary getters/saves until explicit review; that pane is the recovery route.

Owner/revision/source checks, single-use mutation baselines, instruction SHA CAS/readback, cancellation and unload guards are implemented. Lost acknowledgements require Reload/reconciliation. Cleanup preserves unrelated instructions, current values, local legacy data and other retained imports. It does not prove retirement of an external legacy writer.

Plugins fixed the exposed capacity dead end in native1.2.2: New is disabled with guidance at eight saved custom definitions, and a forced click preserves the draft without owner writes. Existing definitions remain editable/saveable. Missing flows are deletion, retained-history export/migration, direct file import/export and learned-index management; editing an existing definition is the supported capacity path. Keep retained accepted sources intact; no deletion or limit bypass is authorized by that usability gap. No learning/voice controls are exposed. Generic settings backup/restore is ordinary configuration transfer, not a Cortex personality-index transfer.

The current editor and retained-import pane have real backing commands; they are not placeholders. Learning, synthesis/Books adapters, voice sampling and TTS are absent/deferred capabilities, not enabled controls or simulated successes. Retired command bridges and the original default test entry remain explicitly historical; they must not be revived as an alternate admission route.

The2026-10-22 correction removes nonexistent history-export advice from the32-revision error. It preserves refusal/data and states that prepared styles remain usable while another revision needs a supported history migration. It is included in service1.2.2, together with package-version metadata and exact normal-SDK pins; settings/provider/seed schemas and personality policy are unchanged.

## Normal-SDK qualification, 1.2.2

Root released cohort `c4a0f320429d58522b0e9ca10bc035466b572c0a02538c8a46fea6160338ae83` at `build/Engine/WorkerAdapterRegistryCandidate/WorkerIntegration/OwnershipRoleObservation/WorkerAdoption.Root.Runs/23a99a03bb634c999f667587d3f9efcd/cohort.released.root.json`. All26 Main/helper files and the two relevant Worker Core/Contracts files matched before and after the probe. Main Core is `441acbbeb0ea32ca07955d82632a88c2fc3332167d3e0822851de811b06c1098`; Worker Core is the distinct `e0872c123c7f9732f753d40a8585b9d29ce284ee6486fd0eaa91a59565b4e675`. Both use Contracts `25ecb90dd4de31e013f2043fba3e4fae636f457e57ce5f47e416f1e0df92358a`. Equal assembly version0.2.22 did not establish compatibility by itself.

Service and focused probe builds passed with zero warnings/errors. The first probe execution passed **25 assertions per SDK context /50 total**, loading the same service1.2.2 DLL independently against Main and Worker. It checked exact paths/hashes, interface maps, default failure-budget dispatch, provider metadata, pure settings admission/projection, transfer get, disabled/helper capture and cancellation. Host settings are deterministic fakes; initialization creates only two task-owned lock sidecars. No source document, central SQLite, Worker/application process, owner pipe, Engine composition or model call is involved. Context unload is not evidence of memory reclamation.

[Verification](../../build/Plugins/SettingsPresets/personality-normal-sdk-verification.json) SHA-256: `8b643e31a8fbc889a852a5ee79b7904e9f3a79e8329bbbc0892bc459f707d540`. Service DLL SHA-256: `c95595eb36159d13eea0105c29c23eb16830e9988c606a08240b3f803d16f455`. The report and fixed normal-sdk output preserve the exact loaded paths. Old225/250/312 suites were not rebuilt or replayed by this service qualification. An initial restore invocation failed before compilation because its build arguments were combined into one value; corrected restore/build passed, and that first log is retained.

Independent static metadata review matched both service/probe PE and portable-PDB identities and all16 current compiler source documents (service12, probe4). Project and manifest hashes are separate input pins, not PDB source documents. Plugins' [native1.2.2 handoff](../../build/Plugins/SettingsPresets/personality-native-completion-handoff.json), SHA-256 `3be59d27d2ebb76764b16172ce3b38ef2b824d8895541ae0574fbdc09948ce4e`, records native DLL `5c5fd33b4e7ef797c7fae6799b13041156cb68563746f69e9ebc3d61d391f24d`, zero-warning/error builds and **256 assertions**:250 repeated fixture checks plus six capacity checks after the native change. Tier: actual in-process service, deterministic scoped settings/synthetic instructions CAS and shown software-WPF. Preview visual inspection is Plugins-attributed. No normal Worker/application lifecycle or model-facing delivery is inferred; this is separate from the50 isolated SDK assertions and historical312 Worker packet.

### Historical October 22 role bindings

At the earlier qualification, Main, helper and Worker used Client `1ad417aaa47e0cf8b8005d7f36d6316bc140a9f3cd905f84cbf7983cfd97e5f6` (252,928 bytes). Worker Core was the distinct `e087...` binary, while Main Core was `441ac...`; Contracts were `25ec...` in both. The earlier note assigning Client `d3d...` to Worker was corrected by Root and is withdrawn. These are historical qualification inputs, not instructions to substitute old binaries into the current host.

That historical Configuration closure alone used Client `d3d28849b9fb0cc109a95a68852f28c74e0952dab97ca304e187202093fa7e05`, Core `e087...`, Desktop `e906...` and Desktop.Plugins `18ada1a40c3e8766d7502b14a3bcefe7d4a709b43e925fdc873fe62f00e7ac38`. Main's qualified native SDK was `f8d0ac9e6060a50184585ecdccec0a8f937242e77993f86f459c001dd9f66e82`. Current retained SDK4 is recorded below; actual Configuration pane behavior remains part of normal Persona adoption.

The additive [receipt-consumer declarations](../EXTENSIONS.md#receipt-aware-workflow-declarations) preserve positional constructors and base interfaces. Personality 1.2.2 implements initial style contributions, not a workflow/harness or committed tool-receipt projection. It reads named existing fact members and hashes its own private seed rather than serializing or comparing the whole `WorkflowContextFacts` record. The added nullable fact/descriptor properties therefore indicate no required Personality source change or rebuild. Receipt support must come from the actual loaded consumer's host-authored declaration; it is not a new applicability condition for ordinary style context. The source project's exact old Core/Contracts hash guards remain future-build input pins, not a request to rebuild this unchanged package. Root reports canonical 23 checks plus five fixture lanes passed; those are Coordinator-attributed qualification, not selected-runtime adoption or a Persona rerun.

### Retained SDK4 review, October 25

Both `build/Core/OwnerQuiescence/LG2-20261023/bin/Cerebral.Orchestrator/release` and `Cerebral.Integrator/release` contain the exact same four reviewed SDK files:

| File | SHA-256 | Bytes |
| --- | --- | ---: |
| Cerebral.Core.dll | `04be652af279cd1edcd66fdbde3acd813dba1fc1e64abae224fda0b6e245a6fe` | 799,744 |
| Cerebral.Contracts.dll | `9b9691fc00152e7bd559908b2a7f6f135bd8f6f3919c77676edfec170e5034a1` | 446,976 |
| Cerebral.Client.dll | `f7b12f65d4c4d6697642885af19837340d5da9e375187024456a61e5414af8da` | 259,584 |
| Cerebral.Desktop.Plugins.dll | `7f8d27ab7134e74ab2fac421c7c2710edd4279b1f72f90e2091df965f09877a9` | 130,560 |

Read-only service metadata review compared the 55 referenced Core/Contracts types and their old public surface against these exact files: 656 declared methods/constructors, 35 fields/literals and 15 interfaces had no removed/changed checked signature or new declared abstract interface member. The unchanged service also resolved 76 types, 664 method/constructor signatures and 627 parameter types in a metadata-only context against SDK4. This is static metadata evidence, not executable binding, initialization or normal adoption. Same assembly versions are only supplemental identity information. No source/API defect requiring a Personality rebuild was found in the checked surface. Prior 50/256 and private results retain their original SDK/evidence tiers.

Independent native metadata review found that the unchanged candidate imports only Desktop.Plugins: nine shared types and 13 direct member references. The 92 reviewed public/protected methods and constructors, including inherited plugin contracts, retain signatures, visibility, calling conventions, parameter defaults and custom modifiers. No new required or default interface member was found. All seven candidate PDB example-source documents match their current files, with matching PE/PDB identities. This supports one existing-package normal load/health check and actual Configuration mount at Root's optional boundary; it is not a new runtime or visual result.

The [compact current-SDK proposal](../../build/Plugins/SettingsPresets/normal-paired-adoption/personality-sdk4-qualification-proposal.json) preserves the existing pair and handoffs. Root may qualify unchanged binaries through its existing optional normal package/load/health boundary; old fixed-cohort probes must not be replayed or relabelled as SDK4 results. No new proof framework, broad matrix, SDK guard weakening or Persona dependency for the UI/dictation update is proposed.

Exact local handoff for Root's direct read: `C:\CodexProjects\Pegasus Cerebral\build\Plugins\SettingsPresets\normal-paired-adoption\personality-sdk4-qualification-proposal.json`, SHA-256 `026a3e18d019097b6e74cb45f458c165b444bc14f37431448f35ee3f06a515a2`, 11,401 bytes. The proposal remains unchanged. Its `currentBrief` pin `d71df80e2053e65c2f0c6301a59ff4ed7ee139dfc65920e96b2ef058435ada53` / 24,733 bytes records the brief before this coordinate-only note and is now historical documentation; SDK/package pins and evidence are unchanged. Root reports retrieving the completed review through a read-only chat snapshot and will read this local handoff directly. No outgoing coordination message or Cortex synchronization was performed for this SDK4 report.

### Sealed handoff and advancing documentation

The [paired handoff](../../build/Plugins/SettingsPresets/personality-normal-sdk-handoff.json), SHA-256 `c7b3f28c17ac03b0ef4fd16f1d3ad6120c01638ffffc3d51f21bbe048093d294`, remains unchanged. All 36 advertised pins and all six native changed-source pins matched immediately before this documentation refresh. Its component-entry pin `5c3579aaa3910ac78896a23bc93c0c1817fb97aef6d60a72cb1af3535617d4d6` and service-README pin `e69c2baaed561c19608c1468f36de2ffacd9a9ac4ad80e23cd830d9d5fd178cc` now identify creation-time documentation. These two pins are superseded by current documentation; the other 34 inputs and all qualified payloads remain unchanged. Do not reseal the handoff or transfer test results to different bytes.

## Retained evidence

Packets below are separate historical evidence, not counts to add together or transfer to1.2.2. Report hashes were refreshed read-only on2026-10-22; these historical fixtures were not replayed by the service compatibility probe.

| Packet | Evidence and limits |
| --- | --- |
| [Service 1.2.1](../../build/Plugins/SettingsPresets/personality-current-transfer-verification.json) | **225 assertions**: 59 pure policy, 58 ordinary package, 108 transfer. Actual package code, deterministic scoped hosts, real owned files; unit/fixture tier. SHA-256 `422eff93ef06fdcd6b53a552706f747d1116a14f891810563cecdb79ca48d68c`. |
| [Native 1.2.1](../../build/Plugins/SettingsPresets/personality-editor-transfer-verification.json) | **250 assertions**: 211 actual-service/deterministic-host/synthetic instruction-CAS, 35 shown software-WPF programmatic checks with fake transport, four private-package assertions covering manifest admission and one settings-free round trip. No human physical input or installed-app acceptance. SHA-256 `773fd6e191f3c51d3026bbae94d533716a37152e7f628f26223a77db0bfd6a53`. |
| [Private Worker/pipe](../../build/Plugins/SettingsPresets/personality-worker-pipe-verification.json) | **312 assertions** with actual private Worker/package loading, owner pipe, SQLite capture/restart/readback/cancellation; constructed model-free fixture. No actual provider-body/model-facing insertion. SHA-256 `764f208b58cda71a94eb71abef84449677ca825473ccf1086373c20a5f917a23`. |
| [Provider/Engine assembly](../../build/Plugins/SettingsPresets/personality-provider-assembly-verification.json), [Root acceptance](../../build/Plugins/SettingsPresets/personality-provider-assembly-optional-receipt-root-acceptance.json) | **13 modes / 194 assertion labels**: four production provider/normalizer/consumer/composition paths with constructed host/settings/base and recording metadata, seven expected failures, two retained unresolved Waiting/Unknown effects. Zero Generate/Compact/inference. Root accepted the postguard; unresolved and earlier failed evidence stays preserved. Report SHA-256 `93486ba9fc928145c5ea087c6d25318a92261a29cde6ca9a6b2b852ab47d5687`. |

Private acceptance does not establish normal/default Worker activation, real-model delivery, remote execution, voice, Source or deployment. The generic Conversation consumer is a separately qualified opt-in; do not activate it by changing the default manifest or saved definitions.

## Unaccepted integration and deferred dependencies

Root's already assigned normal integration includes exact paired package adoption and later settings/import/Conversation acceptance. These remain pending evidence levels, not prerequisites for completing this documentation task. No normal activation is released to this lane. The service project verifies the Main441ac/Contracts25ec pins above when CerebralSdkDirectory is supplied; the previous4f29/c7f3 pins remain historical1.2.1 inputs. Preserve the exact guards and accepted in-flight bindings. The focused check proves only the exercised public imports/runtime seams, not every host behavior or real model-facing delivery.

The existing acceptance plan uses public discovery and one fresh generic Conversation with `stepLimit: 2`, then reads the exact returned run ID and retained provider receipt. It can prove actual accepted capture/restore, guarded provider dispatch and normalization without inference, but it has not been executed. It deliberately stops before consumer merge/Engine composition. A missing/omitted Persona or another Ready contribution is incomplete Persona proof, not permission to increase the budget to three or race cancellation. The earlier private 13-mode result does not replace this normal-route evidence.

The following are not implemented by this package:

- General synthesis-engine service, Books character/narrator/author adapters and audio-profile/export consumers. [Dated PSE observations](personality-contract-and-speech-20261013.md) are public-source reference patterns, not a completed integration packet or current compatibility proof. Existing PSE chat: `01a04447-8250-7061-9c40-67dd3c2541af`, separate product/workspace; do not duplicate or redirect it.
- Optional personality learning, evidence/index training, suggested profile changes, Cortex personal-space storage and index import/export. User intent: opt-in learning for each person, learning off for distribution, and a reviewed generalized style without private individualized preferences. Current authored presets do not implement that pipeline. Use supported Cortex APIs and owner-approved bounded projections; never ship personal records as starter data or read another product's database.
- Per-chat interaction-based tone/pacing adaptation, optional VADER features and voice delivery hints. Stable identity, temporary delivery and provider voice binding remain separate. Sentiment is not a durable personality fact; no averaging/adaptation algorithm is implemented.
- TTS, simultaneous text/audio presentation, partial recognition, interruption/barge-in, echo handling, voice sampling and audiobook output. Separate Cerebral.Speech currently exposes bounded recording-to-text; Parakeet CPU advertises no partial results. Plugins owns AI Dictation's separate acceptance; it is not a verified speaking loop. No provider install/download, microphone trial or service setup is released here.

## Continuity

Cortex/PAO tools remain absent in this owner runtime on 2026-10-25, and Root reports its registered Cortex transport is unavailable too. The earlier revision-49/Open correction was historically confirmed and Coordinator-attributed; it is not evidence of a current sync. No central task update or Coordinator sync is claimed for this SDK4 follow-up. Task `01a12d70-2554-79f1-958d-fb1e59fda62e` belongs to `project.pegasus-cerebral`; remaining interfaces and normal Persona delivery stay pending. No personal profile bodies were retrieved. When the installed route returns, use explicit project.pegasus-cerebral, knowledge.shared and decision-relevant knowledge.user, search before selected typed reads, and reconcile through the live schema.

Earlier audit-only closeout:31 local links resolved;20 of21 service packet entries matched before the1.2.2 metadata/SDK rebind. Inversing only the diagnostic wording reproduced the accepted Store hash, proving no other Store code changed. That earlier no-build checkpoint is superseded by the focused compatibility result above. Independent review checked the isolated load-context design and corrected evidence descriptions before the first probe run.

Owner closeout: the unchanged 1.2.2 pair has a bounded current-SDK metadata review and optional qualification/adoption proposal. Root owns any later runtime boundary; normal Persona loading and context delivery are not established here. Shared indices remain Root-owned; the [queue-row patch](../../build/Plugins/SettingsPresets/personality-shared-index-correction.patch) is historical only. No additional prerequisite for Root's UI/dictation work or central Cortex sync is claimed. Do not replay completed fixtures or the two retained Unknown effects. Learning, general synthesis and voice remain separate unimplemented product work.
