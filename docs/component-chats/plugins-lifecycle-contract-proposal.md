# Plugins lifecycle metadata proposal

Status: proposal for Core/coordinator agreement; inventory, eligibility and the broad native form are not implemented. Wave1 implements only reviewed Stage identity/schema/forwarding, its stage-only caller, and the separately authorized exact dot-segment ID rejection.

## Existing boundaries

Use the existing authenticated owner command route, service-packages owner gate and sdk.describe discovery. Shared SDKs remain frozen. The server rechecks revision, package metadata/dependencies, durable pins and observed/native restart conditions under the lifecycle gate. No inventory construction may create another ServicePluginRuntime, load a DLL, invoke constructors/Initialize, enumerate private contribution bodies, return settings/domain data, or change selection.

## Proposed inventory

Operation service-packages.inventory, version 1, OwnerOnly=true.

Request is a closed object: limit (1-100, default50), afterId (optional validated exact ID, maximum100 characters), maxUtf8Bytes (4096-65536, default32768; includes response envelope).

Response: version, rows, nextAfterId, partial, diagnostics, omittedDiagnosticCount. At most limit rows and16 diagnostics; public messages at most256 characters. IDs are ordinal stable package identities. Rows carry only ID/name (name maximum100), source presence, selected origin (native/built_in/none/unknown), observed/desired/staged version/generation, current lifecycleRevision (nonnegative or null), metadata validity and diagnostic codes. Generation values remain maximum160; version values are bounded by admitted metadata. Pins/action prerequisites belong in the selected action projection, not an N-times full workflow scan.

Union sources before paging: declared host-selected built-in bindings; runtime package identity/status metadata; bounded .lifecycle state filenames/bodies; nonhidden legacy package directories; .packages owner directories (including orphaned stores). ResolveRepository alone excludes inactive/staged-only selections.

Budget: at most1024 top-level source entries per request; at most512 visited referenced metadata files, no generation-recursive traversal. Overflow is partial with source_budget_exceeded and no continuation suggesting complete coverage. Every row/diagnostic counts toward bytes; nextAfterId is the last emitted valid ID when further admitted rows remain. Pages are live observations, not an immutable repository snapshot; reconnect/installation change restarts paging. Invalid filenames receive safe diagnostic coordinates, never actionable IDs.

Missing, linked, unsupported, unreadable, changing or inconsistent state/manifest metadata produces an affected diagnostic row plus partial=true. Keep healthy rows. Read only referenced desired/staged or legacy manifest admission metadata as necessary. No repair or private exception dump. Invalid row revision is null; safely resolved absent state uses existing synthetic0.

## Proposed selected action eligibility

Operation service-packages.action-eligibility, version1, OwnerOnly=true.

Request: closed {id}, exact validated ID maximum100. Response maximum8192 UTF8 bytes: version, id, lifecycleRevision, selectedOrigin, pins{state:known/unknown,count:integer/null}, actions, diagnostics. At most4 actions,4 reasons per action,16 diagnostics and256 characters per reason/message.

Each action: operation, operationVersion, label, eligibility (eligible/blocked/unknown), reasons with stable code and public message. Stage needs valid identity/revision, but final source/version/dependency/content admission remains deferred until the candidate is supplied. Activate needs valid staged candidate and graph plus zero pins. Deactivate is blocked for built-in default or pins. Normal Remove needs desired inactive, no loaded native binding and zero pins; loaded code reports worker_restart_required.

For selected built-in fallback, label existing service-packages.remove as Discard staged candidate. It requires a valid unselected staged candidate and all current guards; never offer Remove built-in. Source14 pins remain intact and yield pins_active; do not cancel them to enable an action. A failed selected native binding wins over fallback metadata.

Eligible is a current advisory projection, not a grant/reservation/receipt. Mutation remains authoritative under the lifecycle gate. If workflow store/binding projection is unavailable or invalid, pin-dependent actions are unknown/blocked, never count0 by assumption. Core/Engine must agree a bounded owner metadata pin projection; current ActiveRunCount hydrates runs/settingsSnapshot and must not be repeated per inventory row.

## Read consistency, cancellation and envelope limits

Both reads observe dispatcher cancellation and a fixed2-second work deadline. Manifest reads remain at most64KiB, lifecycle state reads at most16KiB, with admitted depth/structure limits. Cancellation/deadline returns cancelled or partial/unknown work_budget_exceeded as appropriate, never fabricated eligible/count0. A source/deadline failure does not make healthy admitted rows unusable.

Take a bounded immutable snapshot of runtime identity/status/built-in metadata and its observation fence under a short owner lock; release the lock before any filesystem I/O. Read files outside that lock with existing confinement/link/size validation. Recheck the runtime observation fence plus referenced state/manifest observations before returning; detected changes become metadata_changed with partial/unknown projection, without repair or DLL loading. Response carries installation identity and an opaque runtimeObservationId/fence; missing identity is unavailable, never a guessed local identity. Pages from a changed observation/connection restart, and the fence is not a persisted content/preimage guarantee.

Cap a serialized row at2048 UTF8 bytes and the base envelope at1024. Mandatory identity/revision/validity fields cannot be silently removed to fit; trim optional display/diagnostic text first and report omitted counts. Envelope, rows and diagnostics share the requested byte budget. Reserve enough for at least one bounded row; diagnostics never consume the whole page budget. If a required row cannot fit, return partial row_exceeds_response_budget and no continuation implying complete coverage; the caller must raise its byte budget or exact-inspect an already known valid ID. Empty complete versus empty partial remain distinct.

Diagnostics use bounded normalized relative source coordinates for display only, never actionable paths/IDs. Stable codes: invalid_id, linked_source, state_invalid, manifest_invalid, metadata_mismatch, generation_missing, source_unavailable, metadata_changed, source_budget_exceeded, work_budget_exceeded, row_exceeds_response_budget. Admission messages do not expose raw exceptions, private paths/settings or bodies.

Core owns the durable pin projection with Engine/Plugins agreeing package-binding semantics. Compute one aggregate over active-run metadata and its projected packageBindings, not one full-run hydration per package. Suggested fixed budget: maximum1024 active metadata rows, maximum8MiB projected binding JSON, and the same2-second deadline. Any missing/invalid binding, inaccessible store, concurrent/incomplete projection or budget overflow gives pins_unknown; never a confirmed zero. This projection returns only requested package counts plus observation/completeness, no private workflow/settings bodies. Mutation-time ActiveRunCount and its lifecycle gate remain unchanged until equivalent safety is separately proved.

## Revisions, compatibility and uncertainty

Keep current operation/status readers compatible through separate versioned projections. Lifecycle revision is current retained state, not lifetime-monotonic: Remove/discard deletes state after returning an incremented revision; later Inspect can synthesize0. Refresh after removal and do not retain that transient revision as durable. State=staged can coexist with restart-required; show explicit fields.

New reviewed Stage callers confirm exact live descriptor support for non-null expectedId before mutation. Omitted/null is legacy behavior. Identity guard does not pin whole-package reviewed bytes, settle a lost reply, or authorize replay. A stage-only caller consumes one attempt; present-state inspection after unknown remains current state only.

The central validator's exact '.'/'..' rejection is now in the authorized wave1 candidate and receives nondestructive rejection tests. It does not settle every Windows path alias: trailing-dot/device-name behavior is a separate compatibility/confinement review; no such policy change or exploit test is included.

## Smallest acceptance after agreement

Use task-private repositories with built-in, loaded, staged-only, inactive, failed and orphaned metadata; linked/invalid/oversized/changing states produce partial diagnostics without DLL construction. Prove pagination/byte/scan bounds, stable identity/current revisions, selected-owner pin availability and unknown behavior, correct staged-discard label, authoritative stale-revision/pin/restart refusal, no unrelated data changes, no blind uncertain replay. Native visual/live owner-pipe acceptance remains a later distinct lane.

Source anchors: ServicePackageLifecycle.cs Stage/Status/ActiveRunCount/Remove/ResolveRepository; ServicePluginRuntime.cs InspectPackage/ValidatePackageId; CommandDispatcher.cs owner gate/descriptors/diagnostics; IntegratorExtensions.cs existing loaded-only page. Current source, not this proposal, establishes implemented behavior.
