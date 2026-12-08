# Personality service 1.0.2: callable admission value SPI

2026-10-13, America/Los_Angeles. Owner task 01a12d70-2554-79f1-958d-fb1e59fda62e.

Service 1.0.2 adds personality.admission.capture and personality.admission.restore through the existing IServiceCommandExtension.ExecuteAsync(operation, JsonElement, CancellationToken). Worker can consume these JSON values through its existing exact loaded-package command route, without referencing optional Persona implementation types or copying the seed codec. The existing five preset commands, provider API 1 and seed codec 1 are preserved.

Final private Release build passed with zero warnings/errors. The compiled executable passed 231 checks: 133 existing configuration/admission/SQLite seed checks plus 98 command checks. This is source/local component and private SQLite evidence with synthetic identities; actual Worker/authenticated owner/UI/context adoption, Source/model/speech deployment remain pending.

The Root-routed Core proposal at .tmp/core-01a12d3a-d093-7f53-9f1d-6cb4d32aa18e/personality-host-spi-20261013/bridge.proposal.rev1.md supplied the field layout. This final contract retains schemaVersion 1, capture identity, restore acceptedTarget and top-level caller/parent/consumer. Two explicit additions for Core: seedSha256 is returned by capture and required at restore; restore input allows 16 KiB rather than 8 KiB to accommodate both the bounded seed and repeated target metadata. Core must consume these finalized fields.

## Authority and routing

The host derives caller, consumer/profile, lineage and accepted-target metadata from authenticated state. It extracts both seed and digest from the same immutable winning accepted snapshot. A concurrent/idempotent winner uses that winner's saved pair, never a losing fresh capture.

JSON caller=owner, role=lead, acceptedTarget or seedSha256 does not authenticate a caller or authorize a workflow. These operations add no ToolExtensions, capability grants, namespace, instructions, scheduler, service or model. Generic/profile dispatch must not become another personality-admission route.

Core owns eligibility, explicit omission/migration disposition, exact package/dependency generation, current grants/revocation, accepted provenance, durable effect dispatch and normalization. Accepted package mismatch or corrupt preserved values refuse; they do not become optional omission.

## Closed capture request

Operation personality.admission.capture. Exactly schemaVersion, identity, consumer, caller, parentRunId:

```json
{
  "schemaVersion": 1,
  "identity": {
    "requestId": "request-example",
    "conversationId": "conversation-example",
    "profileId": "profile-example",
    "definitionId": "pegasus.conversation:chat",
    "definitionVersion": "<actual registered version>"
  },
  "consumer": {
    "profileId": "profile-example",
    "role": "lead",
    "kind": "userFacingConversation"
  },
  "caller": { "kind": "user", "id": "owner" },
  "parentRunId": null
}
```

Capture identity has exactly the five shown fields, with no project/history fields. Consumer has exactly profileId/role/kind. A non-null caller object has exactly kind/id; caller and caller.id may be null to represent actual absent provenance, yielding excluded scope. parentRunId is null or a bounded actual identity.

The service reconstructs only skeletal internal codec input with empty user text, input and settings. No full WorkflowSubmission is deserialized or transferred. Fields for prompts, history, SettingsSnapshot, Instructions, profile/assessment bodies, paths, grants, package generations or models are rejected.

Caller kind uses exact lower-camel strings user, agent, tool, service, plugin, system. Consumer kind uses exact userFacingConversation, helper, compactor, auditor, programming. Unknown, numeric and differently cased enum values refuse. Known excluded metadata returns notApplicable without reading optional settings. Eligibility remains User/owner, top-level pegasus.conversation:chat, matching profile, role lead and UserFacingConversation; a role/display label alone is insufficient.

Identifier limits use .NET string length (UTF-16 code units): request/conversation 256, profile 128, definitionId 128, definitionVersion 64, caller ID/parent 256, consumer role 64. Nonempty identifiers forbid whitespace/control characters and malformed Unicode. The whole input must be an object <=8192 UTF-8 bytes. Missing, unknown, duplicate, null where forbidden and wrong-type fields refuse at every object level; schemaVersion is integer 1.

## Closed capture reply

Exactly schemaVersion, status, reason, seed, seedSha256. Ready shape:

```json
{
  "schemaVersion": 1,
  "status": "ready",
  "reason": null,
  "seed": "<the existing admission-seed v1 object>",
  "seedSha256": "<lowercase 64-character canonical seed digest>"
}
```

Quoted placeholders are explanatory; a real ready seed is an object from PersonalityAdmission.ToSnapshot. See [seed v1 contract](personality-contract-and-speech-20261013.md#two-stage-admission-and-exact-durable-codec).

Known statuses: ready, disabled, notApplicable, unavailable. Only ready supplies non-null seed/digest. Disabled has null reason. notApplicable has scope-excluded reason. In this loaded-instance command, unavailable uses fixed selection-unavailable without underlying text/paths; absent optional package is a host disposition before calling the command. Capture reads existing body-free settings once. Cancellation propagates.

Seed remains <=4096 UTF-8 bytes in raw and canonical encoding; no persona/style source body, project or history boundary is included. Whole output <=8192 bytes. The digest is lowercase SHA256 over strict UTF-8 bytes of the canonical existing ToSnapshot JSON, not raw incoming/pretty-printed JSON. Persist the exact returned seed/digest together.

## Closed restore request

Operation personality.admission.restore. Exactly schemaVersion, acceptedTarget, consumer, caller, parentRunId, seed, seedSha256, contextRevision, exclusionRevision:

```json
{
  "schemaVersion": 1,
  "acceptedTarget": {
    "requestId": "request-example",
    "conversationId": "conversation-example",
    "profileId": "profile-example",
    "definitionId": "pegasus.conversation:chat",
    "definitionVersion": "<actual accepted version>",
    "projectId": null,
    "conversationSequence": 0
  },
  "consumer": {
    "profileId": "profile-example",
    "role": "lead",
    "kind": "userFacingConversation"
  },
  "caller": { "kind": "user", "id": "owner" },
  "parentRunId": null,
  "seed": "<object extracted from the winning accepted snapshot>",
  "seedSha256": "<digest extracted from that same snapshot>",
  "contextRevision": 0,
  "exclusionRevision": 0
}
```

acceptedTarget has exactly the seven shown fields. Final project/history come from the returned authoritative accepted submission after SQLite project/history/idle adoption. projectId is null or a 128-character bounded identifier. Sequence and revisions are nonnegative Int64; zero is valid. Known identity/consumer/caller/lineage validation remains closed and bounded.

The whole restore input <=16384 UTF-8 bytes. Its seed keeps the independent 4096-byte raw/canonical bound. The larger envelope permits the saved seed and repeated target metadata without admitting any additional data categories.

Restore checks initialized/non-disposed service lifecycle without opening its store, restores the existing codec, validates canonical digest equality, binds the authoritative final target and creates the existing typed ContextProviderRequest. It never calls capture, settings, load, defaults or source selection. Reordered equivalent incoming JSON restores by canonical seed encoding; a newer valid capture paired with the earlier persisted digest refuses. The digest pins content and does not prove provenance: a forged seed plus its recomputed digest still must be rejected by host authentication/package/snapshot gates.

## Closed restore reply, refusal and cancellation

Exactly {schemaVersion:1, request:<existing ContextProviderRequest object>}; whole output <=8192 UTF-8 bytes. Request is provider pegasus.personality:context.resolve/version 1, one read-only exact personality.behavior reference with pegasus.personality:style contribution, exact source ID/revision, Optional, priority 0, BeforeCurrentInput true, MaximumUtf8Bytes 2048, and actual context/exclusion revisions. It contains no source text. Consume the existing SDK DTO and normalizer rather than a copied request implementation.

Malformed values, foreign known identity/consumer/lineage, corrupt/missing seed/digest, canonical digest mismatch and unavailable restore lifecycle throw InvalidDataException with the fixed message:
"The personality admission command payload is invalid, mismatched or unavailable."
No inner exception or JSON/parser/source/path excerpt is returned. Accepted-state refusal must not be mapped to disabled/unavailable/current default. OperationCanceledException propagates before dispatch, after capture and before restore output; it never becomes optional-unavailable.

Capture dispatch runs outside the service monitor; its asynchronous settings call can safely enter the existing synchronous owner command. Existing owner CRUD synchronization, CAS, bounds and immutable retention stay unchanged.

## Exact generation and verification

Source:
- New examples/Cerebral.PersonalityPlugin/Service/PersonalityAdmissionCommands.cs.
- PersonalityServicePlugin.cs adds two advertised operations, early value dispatch and store-free lifecycle check.
- New tests/Cerebral.PersonalityServicePlugin.Tests/AdmissionCommandTests.cs plus one additive harness call and compact new-check logging.
- Source package project/manifest version 1.0.2.
- PersonalityContract, PersonalityStore, PersonalityAdmission and existing admission/seed tests stay byte-identical to 1.0.1. SDK/host/UI source stays untouched by this lane.

Exact service seal: .tmp/personality-01a12d70/sealed/service-v3-1.0.2-20261013.
- DLL SHA256 3a786433e22c89fd51ddb7cfa7864f99b515aa6635f0a06a8058982cb4bd4807.
- Manifest SHA256 cfed090b0d48064b560cbee680abb4b0de437bc769edef688e698f35559e18bb.
- Only service DLL/manifest; SDKs and owner data excluded.

[Verification](../../.tmp/personality-01a12d70/sealed/verification-v3-1.0.2-20261013.json), SHA256 b86bc1c33b413a624101d62f39af52406eaf6a78fb9c318304da33003660aaae. Final build 4b6eab0868394044a1abb38650be29da; run b8712623dc6b4c3aaf6b9bd383ee0a99. Complete nontruncated stdout records 98 command/231 total assertions, exit 0. Four frozen reference guards passed before/after. Test archive integrity passed; private fixture parent empty. [Test archive](../../.tmp/personality-01a12d70/sealed/tests-v3-1.0.2-20261013.zip) SHA256 1bedb4a23efc659ae852c1c1a25fd46cdf41129b5469ba02ed5fb1599bd66dd2 preserves exact test dependencies for evidence, not deployment.

Coverage: actual advertised JSON dispatch; explicit disabled/ready/unavailable/excluded outcomes; body-free DTOs; typed request round-trip; old accepted seed/digest after selection/disable; newer capture with old digest refusal; closed shape/types/versions/nested duplicates; raw byte bounds; malformed Unicode; helper/compactor/auditor/programming/service/child/profile isolation before corrupt settings access; pre-cancellation; restore under corrupt/exclusive-lock/absent settings; uninitialized/disposed states. Existing actual private SQLite accepted project/history and reopen coverage also reran. Synthetic JSON claims do not establish authenticated host acceptance.

First build failed for a local variable-shadowing error and was corrected. An earlier executable exited0 but logs truncated at 16 KiB; compact new-check output and the corrected Unicode fixture produced the final complete 231 proof. Independent source review found no material defect, without executing tests.

## Compatibility and remaining adoption

Sealed 1.0.1 a662 DLL, its 133 verification and final-v2 handoff hashes were checked unchanged. They retain historical proof; no results are transferred between generations. Existing five CRUD/settings/schema/limit/CAS paths are unchanged and 48 original checks reran against this 1.0.2 binary.

Plugins' corrected native UI 70b246 with exact 1.0.1/a662 passed 18 focused peer-owned checks. Its selected handoff states desktop manifest dependencies empty and no optional service DLL reference; Root owns exact remote package admission. That old UI pair remains separate. No 1.0.2 native UI pair or full matrix was executed here.

Core must persist seed+digest in the authenticated winning private snapshot, restore final metadata after acceptance, preserve explicit older legacy snapshots and migration readiness, freeze exact optional package generation and route the returned DTO through existing durable effect/normalizer. Engine Conversation hooks remain separately owned. Plugins/Root reconcile exact UI/service admission and retired legacy writer generation. No Source, GPU, speech/audio, model, network, installed-service or private Cortex profile actions occurred.

This source successor is complete; the durable component task remains Open for the current host/UI/private Cortex/speech interfaces.
