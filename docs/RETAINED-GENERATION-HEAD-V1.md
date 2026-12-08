# Passive retained-generation head, version 1

This document fixes the supplied-byte format consumed by the internal Worker passive decoder. Parsing or comparing a head does not admit a generation. The installed entry gate continues to refuse every pending notice and version-two owner-user carrier. Only a future host bridge may establish protected origin, current selection, native file and database custody, supported restore ordering, and all mutation-path fences.

The caller supplies one complete UTF-8 JSON object of 2 through 16,777,216 bytes. The decoder checks that byte limit before copying or parsing, uses maximum JSON depth eight, rejects duplicate names at every depth, and requires exact case-sensitive field sets. It accepts no unknown fields, aliases, omitted required fields, numeric strings, fractional or exponent integers, or truncation. An integer is a nonnegative canonical decimal JSON integer literal; `revision` and `epoch` are positive signed 64-bit values. Hashes are exactly 64 lowercase hexadecimal characters. The complete raw-byte SHA-256 must equal the supplied carrier's `headDocumentSha256`; the head cannot contain that self-digest.

The top-level fields are exactly:

| Field | Type and meaning |
| --- | --- |
| `schemaVersion` | Integer `1`. |
| `revision` | Positive signed 64-bit integer; shape only. |
| `predecessorHeadDocumentSha256` | Explicit null or lowercase SHA-256; opaque lineage hint. |
| `bindingId`, `ownerSid`, `workerExecutable`, `dataDirectory`, `transitionId`, `headPath` | Strings exactly matching the validated supplied carrier. Its identity and canonical paths use the existing Core validators. The supplied pending notice must validate and match the carrier. |
| `epoch`, `dataIdentitySha256`, `requiredHeadSha256`, `databaseSelectionSha256` | Exact carrier values. `databaseSelectionSha256: "missing"` means no selection record, not no database. `requiredHeadSha256` is a separate opaque namespace anchor, never derived by hashing this head. |
| `markerFormat`, `resourceFormat` | Integer `1`. |
| `retainedGraphManifestSha256` | Lowercase SHA-256 commitment. The decoder does not locate or validate graph or package bytes. |
| `snapshotSha256` | Lowercase SHA-256 equal to the carrier and the Engine-computed snapshot. |
| `runs` | Array of at most 4,096 exact `{runId, conversationId, acceptedSubmissionSha256}` objects. |
| `resources` | One combined array of at most 4,096 addressed legacy and epoch-slot resource anchors. Each is exactly `{address, bodySha256, addressSha256}`. |
| `baselines` | Array of at most 4,096 unique address-SHA strings, each naming exactly one selected `resources` entry. |

Each `address` is exactly `{representation, binding, conversationId, kind, resourceId}`. `representation` and `kind` are numeric Engine enum values. `binding` is explicit null for a legacy address or exactly `{dataIdentitySha256, epoch, requiredHeadSha256}` for an epoch-slot address. The Worker uses `WorkflowAdmissionSnapshot.CreateWithSlots` to validate addresses, duplicates, hash projections, historical baseline edges, and the combined resource limit, and to calculate `snapshotSha256`. It does not duplicate the Engine's saved-column, resource-address, or snapshot codecs. Run and resource identifiers have the Engine's 256-character bound.

The returned passive value owns immutable copied identifiers and hashes, not the JSON document or raw bytes. A separate optional comparison calls `WorkflowStore.ValidateAdmissionSnapshotReadOnly` once using the caller's already-open ordinary read-only SQLite connection and its same deferred transaction. That method owns its single Engine read budget. The Worker neither opens or disposes that connection nor commits, rolls back, initializes, repairs, or reads current stamps. Read-only SQLite does not prove zero sidecar I/O.

The head selects retained run and resource evidence. It does not freeze current mutable stamps or current slot values that would require republishing on ordinary work. Positive revision, nullable predecessor, epoch, caller-supplied carrier, notice, bytes, and transaction do not prove protected origin, first or latest publication, disk identity, rollback resistance, or installed selection. Refusal never downgrades to legacy. True missing and valid version-one first-run routes remain governed by the existing entry gate.
