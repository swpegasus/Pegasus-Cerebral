# Personality source contract and speech integration handoff

2026-10-13, America/Los_Angeles. Exact task: 01a12d70-2554-79f1-958d-fb1e59fda62e.

The package-local personality admission slice is adopted into source at service package version 1.0.1. Its final private Release build passed with zero warnings/errors, and the executable passed 133 assertions, including actual WorkflowStore/EventJournal SQLite acceptance and reopen on task-owned fixtures. This is source/component evidence; actual Worker personality injection, Source activation, live owner-persona use and natural speech remain unverified.

This supersedes the current-state claims in [the first private-candidate handoff](personality-engine-implementation-20261012.md), without replacing its historical 94-check proof. Root independently accepted and reserved the exact new service admission file and additive tests. Root delivered the required bounded peer reservations; the earlier messaging gate is resolved through Root. This task did not retry its automatic-review-rejected peer sends.

## Adopted source and sealed generation

Adopted files:
- examples/Cerebral.PersonalityPlugin/Service/PersonalityAdmission.cs, new.
- tests/Cerebral.PersonalityServicePlugin.Tests/AdmissionTests.cs, new.
- tests/Cerebral.PersonalityServicePlugin.Tests/AdmissionSeedTests.cs, new.
- Existing test Program.cs adds only two RunAsync calls before its result.
- Service project and service-plugin.json patch version 1.0.0 to 1.0.1.

The three existing service source bodies remain byte-identical. Shared Core, Contracts, Engine.Contracts, host and UI source were not edited by this task. The four frozen Core/Contracts/Engine/Engine.Contracts DLL guards passed. Private projects link the adopted source and use direct frozen DLL references; all output stays under .tmp/personality-01a12d70.

Exact sealed service:
- .tmp/personality-01a12d70/sealed/service-v2-20261013/Cerebral.PersonalityServicePlugin.dll
- DLL SHA256 a662478ad9feb43e1b3fd7cb89c5f8443a1e43fe98a13c288ea8b8d1c38de619.
- Manifest SHA256 5052a4d09a0b32340d283959d297f1d9aea374f412333a21335bbe67c175ad24.
- No SDK DLL or owner data is included in this two-file service seal.

Evidence: [verification-v2-20261013.json](../../.tmp/personality-01a12d70/sealed/verification-v2-20261013.json), SHA256 f9910ce8d0027b7f49d35a7f18afb960952506030d55bd134e45ef118e182b21. Final build job 9695b7a3d4de4795ad38f625f2ab76ce; final run job 5e4f786796a643dca05133e44b89c3ea. The tested service DLL matches the sealed service hash. [tests-v2-20261013.zip](../../.tmp/personality-01a12d70/sealed/tests-v2-20261013.zip), SHA256 6ed6076c8da2e0543ed692ab7198b72c9fa098fa80f1488c205aa487ad064bfa, preserves the private executable and exact runtime references for evidence, not shipping. Archive integrity passed; fixture parent was empty afterward.

The 133 assertions comprise 48 existing preset, 46 admission and 39 seed checks. Real compiled registry/provider/normalizer and file-backed JSON storage are used with synthetic identities. The new fixture uses the actual frozen SQLite journal/store transaction and reopen, proving inherited ProjectId/nonzero ConversationSequence binding and restoration after select/disable/disposal. This does not establish actual Worker, native UI, model, network, speech or deployment acceptance. The first SQLite run failed for a missing private SQLitePCLRaw runtime; only existing frozen managed/native runtime references were added, then the final pass was recorded. No new production dependency was introduced. Independent final source review found no remaining material defect.

## Two-stage admission and exact durable codec

Core identified that WorkerWorkflows constructs provisional WorkflowSubmission and WorkflowStore.Submit assigns final ProjectId and ConversationSequence inside the SQLite acceptance transaction, including idle history adoption. The earlier direct final-target capture is superseded by two stages:

1. CaptureAsync reads the optional body-free settings once for trusted owner/user-facing consumer provenance and returns a source seed before acceptance.
2. The host persists that exact seed in its immutable private snapshot and captures the exact optional service package graph.
3. After acceptance, BindAccepted receives the authoritative accepted submission plus the seed extracted by the host from that exact accepted snapshot. It validates and compares canonical seed equality before binding final project/history.
4. Retry/recovery uses RestoreAccepted on the persisted seed, without querying current selection.
5. BoundPersonalityAdmission.CreateRequest authors the existing ContextProviderRequest for that immutable source and final target. Host dispatch/normalization/current grants/package-generation validation remain authoritative.

The codec cannot authenticate caller JSON. AcceptedPersistedSeed must come from the authenticated durable submission, not a caller-supplied payload. Canonical equality prevents a fresh selection for the same RequestId from replacing an older accepted seed. Do not call CaptureAsync to reconstruct missing accepted state.

Seed contract: pegasus.personality.admission-seed, version 1. ToSnapshot writes a strict object with exactly these fields:

```json
{
  "contract": "pegasus.personality.admission-seed",
  "version": 1,
  "identity": {
    "requestId": "<known request ID>",
    "conversationId": "<known conversation ID>",
    "profileId": "<known profile ID>",
    "definitionId": "pegasus.conversation:chat",
    "definitionVersion": "<accepted definition version>",
    "consumerRole": "lead",
    "consumerKind": "userFacingConversation"
  },
  "selection": {
    "providerId": "pegasus.personality:context.resolve",
    "providerVersion": 1,
    "referenceKind": "personality.behavior",
    "contributionId": "pegasus.personality:style",
    "sourceId": "personality/v1/<preset ID>/<source revision>/<lowercase SHA256>",
    "sourceRevision": 1,
    "sourceSha256": "<lowercase SHA256>",
    "settingsRevision": 0,
    "settingsSha256": "<lowercase SHA256>",
    "requirement": "optional",
    "priority": 0,
    "beforeCurrentInput": true,
    "maximumUtf8Bytes": 2048
  }
}
```

Placeholders are explanatory, not a valid fixture. The whole seed is at most 4096 UTF-8 bytes both on input and canonical reserialization; no source/persona body, projected ProjectId or projected history sequence appears. Duplicate, unknown, null, wrong-type/version, mismatched identity, noncanonical source/revision/hash and policy fields fail closed. Known request/conversation/profile/definition-version and trusted consumer prevent seed crossing before acceptance. Final project/history prevent target drift after binding. The host owns the containing private snapshot schema and explicit omission/migration readiness states; this package does not add shared SDK types or a host snapshot namespace.

Capture statuses: NotApplicable for excluded scope, Disabled for valid disabled selection, Ready for a bounded exact seed, Unavailable with fixed component-unavailable or selection-unavailable reason. Optional preacceptance storage failure supplies no substitute source. Cancellation propagates. Malformed preserved accepted seeds fail, rather than degrade to a new default.

CreateRequest uses existing typed ContextProviderRequest: provider/version above; one read-only reference with contribution/kind/sourceId/expected source revision above; Optional, priority 0, BeforeCurrentInput true; MaximumUtf8Bytes 2048 and host-supplied nonnegative context/exclusion revisions. Canonical package serializer uses camel-case fields and enum strings. Current context/exclusion revisions may advance without changing selection. Optional personality is outside compactor coverage, never a system message and never a shared/profile instructions mutation.

Core still owns:
- Trusted profile/lead/UserFacingConversation classification plus User/owner, top-level chat and matching profile. Role/display name alone is insufficient. Helpers, compactor, auditor, programming, service and child consumers remain excluded.
- Migration readiness and explicit accepted omission state. Do not admit the new provider while a legacy lead-Instructions writer is still active.
- Exact optional package/dependency generation capture in accepted state. Registered provider presence alone is not WorkflowPackageBindings admission. Preserve current grants/revocation/generation checks; accepted package mismatch must fail rather than silently omit.
- Authenticated accepted snapshot extraction, idempotent submission behavior, durable provider effects, source restart/recovery and truthful UI status.

## Native UI coordination

Plugins owns the reserved panel/editor/legacy marker migration. Configurator's read-only finding was that generic IntegratorInstructions and AgentEditor need no changes.

The original migration targets were PersonalityEditor.Load 13-17 and Save 20-45 (lead Instructions read, owned marker Apply 27, instructions.save CAS 32-37, local selection 40/partial refusal 43); PersonalityInstructionLayer markers 7-8, Apply 11-21 and FindOwnedRange 26-37; PersonalityPlugin panel 31-53/load 73-102/save 108-135. Those are inspected pre-migration coordinates, not verified final diff line numbers.

Current Plugins report: final UI 1.0.1 seal .tmp/plugins-personality-ui-01a12d3b-20261012/sealed/handoff.final.json SHA 88397ff1ba3f83681cada5aafc9b27170e897cd6cdfc2b52181b09fb63e1238a; production UI DLL 66b658df15e2edc4dc75beaed77410683686fbbde18914171be60687570c90cb. It reports 55 focused editor/migration/file-backed-service/synthetic lead CAS/native WPF/package checks and 14 Client-loopback/native runtime scope-hook checks. These are peer-owned reports, not this lane's live Worker acceptance. The peer used service DLL 5b742a513a53bc1b506c10e80e7f48cb514adfd00144b5d15870cdcb9b0a4c10, so its results do not transfer to the new service seal. Root must sequence the final exact service dependency and retire the legacy writer generation.

UI uses existing personality.settings/list/get/save/select. Preserve legacy local settings read-only until explicit owner import. Remove only the exact recognized lead marker through CAS, preserve outside instructions and unrelated selections, re-read an acknowledged save before enable, and require Reload for unknown/lost acknowledgement or partial completion. Core owns host migration readiness.

Service answers for UI: default disabled; built-in IDs cerebral and succinct are immutable; custom IDs are lowercase letter followed by lowercase letters/digits/hyphen/dot, at most 64 chars; custom text <=120 words and 1024 UTF8 bytes; max 8 custom IDs and 32 retained custom versions; file cap 96 KiB; no automatic eviction; complete serialized resolution cap 2048 bytes. Save/select carry expectedRevision and expectedSha256. Existing source versions survive selection changes and disable.

## Engine, adapters and Cortex owner profile

The user's requested compartmentalization is the intended architecture: a small reusable synthesis service plugin supplies versioned profile/evidence/delivery data; Cerebral, Books and other consumer plugins depend on it and own their contextual interpretation. Speech has its own recognition/output providers. Neither the reusable engine nor a consumer requires another model scheduler or operating-system service.

Current frozen plugin dependency policy supports an exact version or minimum-inclusive/maximum-exclusive range; the focused executable checks the range policy. Use a tested compatible interval or exact pin, rather than an unrestricted minimum across breaking majors. Service package 1.0.1, provider API 1 and seed codec 1 are distinct versions. This implemented Cerebral preset adapter is not proof that a generic PSE service or Books consumer is shipped.

Keep stable traits/evidence separate from temporary delivery policy, bounded memory/reference binding and voice/prosody binding. Context sentiment may inform a temporary delivery suggestion; it must not silently rewrite durable traits.

At the user's explicit request, selected knowledge.user canonical collaboration/persona record preference.shayne-collaboration-and-persona-model.20260828 revision2 was searched then exact-read. Its body stays private; none is copied into source, shared starter presets, this handoff or the helper. The generic cerebral built-in remains redistributable. Runtime use of the owner's profile still needs a bounded owner-approved projection or exact private reference through the admitted native consumer and current Cortex grants/profile generation. A 5766-character source record cannot be inserted wholesale into a 1024-byte preset. No new Cortex namespace, grant, profile provisioning or runtime profile consumption is claimed.

## PSE and VADER reference status

Exact PSE contact: 01a04447-8250-7061-9c40-67dd3c2541af, separate product C:\\CodexProjects\\Pegasus PSE. The recent exact-chat read showed acknowledgement/source inspection but no completed component packet delivered here.

Read-only selected public source references: packages/contracts/src/profile.ts 18-38 separates trait evidence status, coverage, breadth, consistency, maturity/support families and maturity caps; DeliveryPolicy 115-127 separates depth/order/language/support/recommendation basis and user override. capsules.ts 42-105 distinguishes private resume/archive lineage from minimized shareable profile and requires exact version pins. engine/src/synthesis.ts 32-65 supplies input/delivery defaults and validation. These are reusable patterns; no PSE build, calibration, assessment validity or integration was tested, and no real assessment profile was opened.

[VADER's primary project](https://github.com/cjhutto/vaderSentiment#about-the-scoring) describes sentiment polarity/intensity scoring. It can serve as an optional temporary tone signal; text sentiment is not a verified stable personality trait or a definitive emotional state. No VADER dependency or implementation is added.

## Speech reference and next bounded acceptance

Cerebral currently has transcription-only ISpeechProvider and a NemoCliSpeechProvider that reports SupportsPartialResults=false. It submits bounded mono 16 kHz PCM16 WAV to Parakeet CPU recognition, owns/cancels its child, and returns dictation text. AiDictationSession binds capture to conversation/settings/cursor insertion; current dictation populates the composer rather than automatically submitting. WinMmWaveCapture uses amplitude threshold/trailing silence, not learned voice-activity detection.

Primary upstream references checked:
- [NVIDIA NeMo-Speech.cpp v0.1.0 CLI](https://github.com/NVIDIA/NeMo-Speech.cpp/blob/v0.1.0/docs/cli.md): Parakeet TDT is offline-only and rejects streaming/live modes. Utterance segmentation can still enable a conversational loop around completed recordings. Upstream also offers TTS/components depending on build; installed capabilities and Cerebral output adapter remain unverified.
- [Parakeet TDT 0.6b v3 model card](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3): recognition model/license reference, not local CPU latency evidence.
- [Silero VAD](https://github.com/snakers4/silero-vad): MIT speech detection/stateful segmentation at 8/16 kHz; a focused alternative to amplitude-only turn detection.
- [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx): Apache2 runtime with C#/Windows support and recognition, VAD and synthesis components. Converted Parakeet TDT remains nonstreaming; individual models have their own licenses. Useful integration reference, not a chosen production dependency.
- [Kokoro](https://github.com/hexgrad/kokoro) and [Kokoro 82M model card](https://huggingface.co/hexgrad/Kokoro-82M): small Apache2 TTS option for sentence-sized output. Python/Misaki/eSpeak fallback and their licenses/packaging must be checked for the selected route; eSpeakNG has a GPL license. No model installed or executed.

Proposed session contract, not implemented: exact session/turn/conversation/profile plus accepted personality seed/revision; separate ASR model/provider and TTS voice/provider capability; device/endpoint/interruption policy; monotonic generation with linked cancellation. Only current captured owner utterance enters the existing WorkflowSubmission route. Play only the selected accepted public assistant response, with bounded queues/sentence segmentation; never tool/private/reference text. Stable persona, temporary tone and provider prosody remain separate.

First acceptance should use a visible listening/thinking/speaking/stopped loop: end-of-turn detection -> Parakeet CPU -> existing admitted chat/model -> bounded TTS chunks/playback -> rearm. Pause microphone admission during playback and discard its tail before rearming. Interrupt stops owned playback, invalidates queued audio and handles workflow steering/cancellation under existing policy. Full simultaneous listen/speak requires real acoustic echo cancellation and barge-in testing; VAD alone cannot prevent self-transcription.

Remaining evidence: actual CPU recognition and first-audio latency, long-pause/false endpoint handling, microphone/speaker/device change, echo/stale-turn cancellation, selected provider/model license and packaging review, personality/profile switching, and actual owner chat/provider/restart isolation. No CPU/model benchmark, audio hardware or speech-output run occurred in this lane.

## Current checkpoint

Source adoption and bounded executable verification are complete for this slice. Core/Root retain host and runtime acceptance; Plugins retains UI adoption; Cortex owns private profile access; formal PSE packet and speech provider/session implementation remain separate work. Cortex recorded this exact-task checkpoint at revision 3 with status Open. Keep the durable task Open for those interfaces. Record current source/codec/evidence, not private profile bodies or whole transcripts.
