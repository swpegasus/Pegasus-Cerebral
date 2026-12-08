# Personality current-source transfer preparation — 1.2.1

This package-only successor adds personality.preferences.transfer.prepare so the native owner can prepare the current definition while deferred complete settings remain present. It leaves personality.source.prepare and the four 1.2.0 transfer command shapes unchanged. Existing optional IScopedPluginSettingsTransfer is the only host seam; Core, Contracts, Engine, native UI and activation are unchanged by this package work.

## Closed command

Input is exactly:

```json
{
  "schemaVersion": 1,
  "expectedRevision": 42,
  "expectedStoreRevision": 3,
  "expectedStoreSha256": "<64 lowercase hexadecimal characters>"
}
```

The six-field reply is exactly:

```json
{
  "schemaVersion": 1,
  "settingsRevision": 42,
  "valuesSha256": "<canonical full-values SHA256>",
  "values": {
    "enabled": false,
    "selectedPresetId": "chosen-style",
    "customPresets": [
      { "id": "chosen-style", "name": "Chosen style", "text": "<current definition>" }
    ]
  },
  "preset": {
    "id": "chosen-style",
    "name": "Chosen style",
    "revision": 1,
    "sha256": "<definition SHA256>",
    "sourceId": "<exact source ID including revision and SHA256>",
    "readOnly": false,
    "text": "<current definition>",
    "utf8Bytes": 20
  },
  "sources": {
    "revision": 4,
    "sha256": "<source-store SHA256>",
    "retention": {
      "retainedCustomVersions": 1,
      "maximumRetainedCustomVersions": 32,
      "customPresetCount": 1,
      "maximumCustomPresets": 8,
      "automaticallyEvicts": false
    }
  }
}
```

Numbers and placeholder strings above illustrate the shape; the caller obtains actual revisions/hashes from transfer.get and sources.get. utf8Bytes is the actual byte count, not a caller-supplied constant. Existing preset and source-state reply shapes are reused.

The package requires a present current-schema2 active document, validates/canonicalizes its complete values, and checks expectedRevision before preparation. It requires exact source-store revision/SHA before lookup or append. It prepares only the selected current definition, then repeats the central read/revision assertion and canonical full-values hash comparison and verifies exact prepared source identity. It never saves active values, changes pending state/purposes, selects or admits a pending document, or manufactures a definition/default. Disabled current selection still requires a known definition; this lane deliberately remains strict.

A missing/throwing optional transfer interface, invalid envelope/purpose mapping, absent/future active state, missing selected definition, stale central revision or mismatched source-store revision/SHA refuses. There is no fallback to legacy Get/Save. A central race after an immutable source append retains the unused append and refuses acknowledgement. Unknown acknowledgements require fresh exact readback before any further action.

## Portable-empty owner sequence

A portable {} projection preserves destination-owned active values. Disabling current values for recognized legacy cleanup changes that destination. Therefore the native owner must preserve and restore the original full values before refreshing and applying the selected portable input.

1. transfer.get: capture original active full values as the exact comparison baseline, central revision, selected pending identity/purpose and retained original document. GetTransfer exposes state/documents/purposes; it does not return pendingSha256 or valuesSha256. Preserve any earlier package-produced pending.prepare review pins separately if available. Capture sources.get revision/SHA separately. The package fixture derives the original canonical hash directly through its codec/policy; it does not prove a native hashing implementation.
2. If recognized legacy cleanup requires disabled state, transfer.save with schema2, expectedRevision and the same full values with enabled:false. This is a no-ID local save. Verify exact disabled acknowledgement/readback and all pending items/purposes.
3. Perform the native owner's existing recognized-region instructions CAS/readback and identified writer retirement where required. Unknown or hand-edited regions remain preserved. This package API supplies no cleanup certificate.
4. Read current central/source state. Call the new transfer.prepare at those exact revisions/hashes, retaining the original captured full values separately. Validate returned disabled values/hash and exact prepared source.
5. transfer.save with no pending ID and the latest revision to restore the original full enabled values. Verify exact restored active values/hash and all pending items/purposes. Enabled save requires an already exact prepared source.
6. Refresh transfer.get and pending.prepare for the original selected ID/purpose at the latest revisions. Verify the retained original document and purpose are unchanged and compare returned admitted full values with the preserved original full values. Use pending.prepare's package-produced pendingSha256/valuesSha256 for apply; compare any earlier package-produced review pins where available. A conflict stops for fresh review.
7. pending.apply using that refreshed preparation revision, hashes and exact source ID/revision/SHA.
8. Verify the result/readback: original full active values remain, only selected pending/purpose is consumed, and unrelated pending inputs and their provenance remain. Do not replay an uncertain save or roll back retained sources.

The owner coordinates these calls and acknowledgements; they are not one cross-store transaction. A conflict or uncertain response leaves verified intermediate state for fresh review. This package fixture does not execute the native instructions CAS, writer retirement or actual host store.

## Verification and pins

A focused Release build, no restore, ArtifactsPivots=transfer-current, passed with zero warnings/errors. The fresh 1.2.1 run passed 225 checks:59 pure policy,58 ordinary package/contribution and108 transfer checks. It uses actual package commands, deterministic scoped legacy/transfer host and registered-policy simulation, and real owned files. Its evidence level is unit/fixture, not actual Core SQLite, Worker/package-loader, pipe/native, model, voice, network or Source activation.

The 24 additional checks cover portable {} original-value/hash restoration, current canonical reply, source-only append and unchanged central state, selected-only consumption, retained unrelated complete provenance, stale central/domain CAS, absent/future current active state, strict missing-definition refusal, post-read revision race retaining an unused append, and absent/throwing transfer capability without legacy fallback. Independent read-only source review found no material defect.

Package DLL SHA256:
135e7ae53911e1632fb0cc02599abf67b53f92e260fcc3d9b777a1fb19461005

Test DLL SHA256:
8bae315d323d539a891535f5a3e9fd372c9c373d6acc84a721a8ee594c3c5494

The fixed build/Plugins/SettingsPresets/personality-current-transfer-verification.json contains 21 exact source/output pins and qualified results. The companion handoff and build/test logs use personality-current-transfer-* names. Outputs are under the existing artifacts tree with fixed transfer-current pivot.

All 23 checked prior 1.1.1/1.2.0 outputs, logs, metadata and packets remain byte-for-byte unchanged. Captured prior source pins are historical; current development source belongs to1.2.1. The 225 is one fresh pass, not a sum with earlier117/201 runs.

## Ownership and remaining work

Plugins owns native selected review, legacy cleanup and UI adoption against this exact candidate. Core retains generic purpose-aware state, CAS, lifetime, binding and registered policy. No shared contract, generic domain decoder, readiness gate, trust service or model activation is added.

Private Cortex personality records are not included in this ordinary style package. Built-in preset source is unchanged. Optional personality learner/index import-export, voice sampling, speech streaming and PSE/adaptor linkage remain separate unimplemented work.
