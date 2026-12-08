# Personality purpose aware settings transfer adoption

Development candidate 1.2.0 uses the existing optional IScopedPluginSettingsTransfer interface to review and explicitly admit retained pending personality preferences. Normal schema2 owner routes retain their closed shapes. The accepted1.1.1/117 packet, logs and Release binaries remain separate; successor outputs use the fixed transfer pivot inside build/Plugins/SettingsPresets/artifacts.

## Owner commands

| Operation | Closed input | Result |
| --- | --- | --- |
| personality.preferences.transfer.get | {} | Existing PluginSettingsTransferState envelope2: schemaVersion, state, pendingPurposes. State carries current coordinate/revision/active/pending; every retained pending ID has its authoritative purpose. |
| personality.preferences.transfer.save | schemaVersion2, expectedRevision, values | Existing PluginSettingsTransferSaveResult: state (envelope2), changed. No selected pending ID; this is local full-current editing and preserves every pending document/purpose. |
| personality.preferences.pending.prepare | schemaVersion1, expectedRevision, pendingId, expectedPurpose, expectedStoreRevision, expectedStoreSha256 | schemaVersion1, pendingId, purpose, settingsRevision, pendingSha256, valuesSha256, values, preset, sources. Values are the admitted canonical schema2 draft; current active/pending state is unchanged. |
| personality.preferences.pending.apply | schemaVersion1, expectedRevision, pendingId, expectedPurpose, pendingSha256, valuesSha256, expectedSourceId, expectedSourceRevision, expectedSourceSha256 | Existing PluginSettingsTransferSaveResult. Only the selected pending item/purpose is consumed after successful actual service-policy admission. |

Full values retain enabled, selectedPresetId and current customPresets; each definition is {id,name,text}. They are ordinary style preferences, not private Cortex learning/index data or historical immutable versions. Get exposes the retained original documents and purpose mapping. The caller's expectedPurpose is a concurrency assertion checked against that mapping; it never supplies provenance or selects a different admission mode.

## Preparation and explicit apply

Prepare requires the observed central revision and private store revision/SHA. Personality first admits or migrates the exact retained original through its own pure policy. Complete calls AdmitComplete, portable calls Admit with portable=true, and local calls Admit with portable=false. Unsupported original schemas or malformed destination values refuse before source writes. Only the selected draft's source is prepared; active preferences and the pending queue are unchanged.

The package rechecks central revision, original pending digest and admitted values after preparation, then reads the exact prepared source back. A concurrent central change refuses acknowledgement and retains any unused immutable append. The reply binds the observed central revision, original ID/purpose/document digest, canonical admitted-values digest, and source identity/revision/SHA. It is not a migration-readiness certificate.

Apply re-reads the selected original and authoritative purpose under the same revision, re-derives policy admission, and checks both digests. Enabled values require the exact prepared source ID/revision/SHA. A disabled draft may carry all three expected source fields as JSON null; mixed-null triples refuse. If a disabled desired definition is absent, Prepare returns preset:null and preserves that valid preference without inventing a default or source. Defined disabled sources can still be prepared.

The submitted proposal uses the currently bound package version1.2.0 and canonical schema2 values for complete/local input. Portable uses the package's portable projection shape, never the full merged shape; the package verifies that re-admission preserves the reviewed draft. It forwards the selected PendingId and observed revision, with no owner-client validation flags, CompleteAdmitted claim or caller projection. Core derives purpose from retained state and re-runs the actual registered package policy. Original pending source-version/schema provenance is not rewritten before successful explicit admission.

Save without a pending ID is the additive local edit lane. It checks the transfer revision and validates full current values; enabled values must already match a prepared source. Disabled values require no source. This permits a native owner flow to disable an enabled current selection while complete pending remains, before its existing instructions CAS/readback. It neither admits nor drains deferred inputs.

## Capability and refusal

The service obtains the existing optional interface from its scoped host settings. A missing interface, a wrapper whose underlying host refuses v2, an unsupported envelope, malformed purpose map, stale revision, absent selected ID, rejected original, changed digest or unavailable required source refuses. There is no fallback to legacy Get/Save. Normal legacy refusal for complete pending remains intact.

Only a selected successful pending apply removes that pending item and its purpose. No-ID saves preserve all pending. Lost or unknown save acknowledgements require exact transfer readback; the UI must not replay, roll back source appends or mark the input applied from a prior timestamp. A retry using a consumed pending ID refuses.

## Native and generic ownership

Plugins owns the native review UI and explicit legacy instruction cleanup: exact disable acknowledgement/readback, recognized owned-region instructions CAS, exact readback, and identified writer disable/drain where required. Unknown or hand-edited regions remain preserved. The transfer API supplies no all-legacy-clean guarantee.

Core retains generic purpose-aware state, CAS, policy invocation, host lifetime and package binding. Existing coordinates are CompleteSettingsContracts.cs51–75, SettingsPreferenceContracts.cs42–46, ServicePluginRuntime.cs650–688 and SettingsPreferencesStore.cs396–421. No shared contract, Core domain decoder, engine readiness gate, trust service or activation is added.

## Verification

A focused Release build with --no-restore and ArtifactsPivots=transfer passed with zero warnings/errors. The fresh1.2.0 run passed201 checks:59 pure policy,58 ordinary package/contribution and84 pending-transfer checks, using actual package commands with deterministic scoped hosts/service-policy revalidation and real task-owned files. Current DLL SHA256 is73ed6c8038b07e4a8992e560f611c5c76436b5dc0026ff7541a31bf94d6393b2. Exact21 source/output pins and logs are in build/Plugins/SettingsPresets/personality-transfer-verification.json and the separate transfer packet. The201 does not add the earlier accepted117.

These fixtures do not prove actual Worker/package-loader, central SQLite/pipe, native lifecycle/editor, model, voice, network or installed/Source integration. The accepted1.1.1 Release outputs, logs and packet remain unchanged. Current development source belongs to1.2.0; the accepted1.1.1 source pins remain historical captured evidence. Private personality learning requirements and tentative Cortex observations remain separate from package presets; built-in preset source is unchanged.
