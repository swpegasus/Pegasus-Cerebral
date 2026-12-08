# Service-owned databases v1

This optional cooperative contract separates a service module's SQL and business logic from process-lifetime provider initialization and physical resource custody. It does not sandbox SQL or confer authority to open arbitrary paths. Legacy service packages and the public three-argument `ServicePluginRuntime` constructor retain their existing behavior.

Source freezes do not themselves provide runtime qualification; controlled results below apply only to their recorded test cohort. The integrated source freeze must identify the reviewed physical-custody successor on which it depends. In particular, file closure, provider-pool release and collectible module retirement are three distinct observations. A successful `Dispose` call alone proves none of the other two.

## Package opt-in

A participating package declares `cerebral.service.database-resources/1` in its existing `requiredHostFacets` and includes `database-resources.v1.json`. The sidecar is part of the package fingerprint, with this closed shape:

```json
{
  "schemaVersion": 1,
  "packageId": "example.service",
  "packageVersion": "1.0.0",
  "minimumHostImplementationVersion": "1.0.0",
  "providerProfileId": "cerebral.sqlite",
  "minimumProviderProfileVersion": "1.0.0",
  "maximumProviderProfileVersionExclusive": "2.0.0",
  "libraries": [
    { "id": "library", "directory": "library", "databaseFileName": "library.db", "resourceIdFormat": "guid-n" }
  ]
}
```

Every relevant database open by an opted-in module must go through its admitted library facade. This is a reviewed source/admission obligation, not enforcement against arbitrary native code. An opted-in package cannot fall back to a package-private provider, a raw connection string or a different native library when admission fails. Unsupported, missing or conflicting profile declarations refuse before module construction. At most sixteen nonoverlapping declared libraries are accepted; resource IDs are exact lowercase GUID `N` strings, not paths.

## Host profile and process lifetime

Profile `cerebral.sqlite/1.0.0` is a closed Windows x64 vendor cohort: Microsoft.Data.Sqlite 10.0.10 and SQLitePCLRaw 2.1.13, with five explicit byte pins in the implementation. The saved Root candidate observation is metadata provenance; native execution and upstream-source identity are not inferred from it. Other RID builds keep the legacy route until a separately admitted profile and equivalent physical authority exist.

One immutable host profile binds `Microsoft.Data.Sqlite`, `SQLitePCLRaw.batteries_v2`, `SQLitePCLRaw.core`, and `SQLitePCLRaw.provider.e_sqlite3`, plus one RID-specific `e_sqlite3` native input. Each managed row binds its admitted bytes, assembly identity and MVID; the native row binds its exact bytes and declared location. The profile has its own SHA256. A default-context assembly with the same simple name is insufficient evidence of that association.

Before loading the managed cohort or initializing a provider, bootstrap refuses an existing managed cohort or current mapped module with a reserved cohort/native name. Both accepted snapshots are bounded to 4096 entries; the BCL obtains each snapshot before its count guard, so these are not allocation bounds. The finite native mapping names are `e_sqlite3`, `e_sqlite3.dll`, `libe_sqlite3`, `libe_sqlite3.so`, `sqlite3.dll`, `winsqlite3.dll`, `sqlite.interop.dll`, `libsqlite3.so`, and `libsqlite3.so.0`, together with the four declared managed DLL names. Only the already-admitted immutable cached bootstrap may retain its own exact managed references and mapped native base/path; unknown additional cohort mappings refuse. No `TryLoad` probe, resolver reset, unload, replacement factory or machine policy is used.

This is a read-only observation of current named mappings within supported Source-owned startup, before SQL-capable components run. It cannot prove unloaded history, exclude an arbitrarily renamed native image, or police an external racing initializer. A supported fresh startup and source admission forbidding prior/untracked native initialization remain necessary. This cooperative contract is not a sandbox or universal native-history attestation.

The ordinary host must establish the profile before the first database startup admission or StateStore use. Unknown earlier provider initialization refuses this optional facility and requires a fresh process. No resolver reset, private factory unhook or cache clearing establishes admission. A profile change is a new process admission; it cannot replace an initialized factory in place.

The host initializes the admitted provider with one owned in-memory connection, no SQL and no filesystem database before StateStore or module construction; that original connection/disposal and its exact pool are joined. Provider calls suppress execution-context flow only while entering provider-owned work, never across an await or around a plugin callback. This prevents provider timers/tasks from capturing caller execution-context objects. No global pool or cache is cleared.

The shared provider and its native handle belong to the host process. StateStore continues to use that same admitted default-context provider for its host lifetime. Its actual database and the engine-journal leaf are separately registered with the physical authority in a host-only non-coowner group; package retirement never finalizes those registrations or clears their pools. A package closing must not clear StateStore's pools, another resource's pools, or all pools. A non-last coowner can retire while another legitimate owner remains active. Its `Closed` result applies only to that owner and makes no claim of database-wide exclusivity.

## Public boundary

`IServiceOwnedDatabaseHostV1` is additive: existing `IServicePluginHost` members are unchanged. Capability reports contract/implementation/profile versions and the admitted profile hash. `AcquireDatabaseLibrary` accepts only an exact declared ID.

`UseAsync` accepts one callback and returns its original host-owned completion task. That task includes callback settlement, bounded detached JSON and independent session cleanup. The callback receives a revocable session exposing resource IDs and BCL `DbConnection` facades. It never receives provider objects, raw filesystem paths, factories or ownership tokens.

Connection, command, transaction, parameter and reader facades accept only their own associated objects. Supported parameter and result values are bounded copies of null/`DBNull`, strings, byte arrays and the explicitly supported BCL primitive/date/GUID types. Arbitrary objects, enums and provider-specific values are refused. Returned buffers are copies. Provider field types are limited to that same BCL set. Reader schema, streaming/nested-reader and enumeration escape routes are refused; metadata-only resource IDs remain bounded.

Connection strings, data-source paths, database switching, provider factories, schema tables, foreign connections/transactions/parameters, component sites and provider event subscriptions are unavailable. Facade component-event references are detached during cleanup. SQL text remains the module's responsibility, with explicit text, count, timeout and result bounds. Source admission must exclude untracked cross-file SQL (`ATTACH`, file-writing `VACUUM INTO` or pragmas, dynamic extensions and equivalent resource escapes); V1 supplies no authority for those operations and does not pretend to enforce that obligation with a SQL text parser. SQL effects are not rolled back merely because a result, cancellation or cleanup fails.

## Original work and close

Ownership is reserved before a callback or provider method is invoked, including synchronous throw and null-task paths. Unawaited provider tasks remain tracked. Linked cancellation registrations are disposed only after the corresponding original task is terminal. Caller cancellation cannot cancel the host's cleanup or release custody early.

`CloseAsync` returns the cached original noncancelled close task, including after a failed close. Calling close from that owner's live callback is refused before changing state or joining an already-started close. `DisposeAsync` joins the same close and fails if close failed. Cleanup is not retried by a second close call.

The canonical RunContinuationsAsynchronously result/fault/cancellation task is settled under the owner gate before the operation is removed, successful references are cleared or its drain marker completes. Close cannot credit an empty active set while that canonical task remains pending.

Public parameter-collection operations require their associated command to be open. Successful detach clears values and nulls the raw provider-collection reference. Failed detach retains its roots/errors; it does not skip independent command disposal. Reader admission has a cumulative 4096-reservation limit per command, including synchronous readers and pending async creation, before provider entry. Closed readers can remain in that bounded table until command cleanup; failed starts also consume a reservation. The existing async task cap is unchanged, and neither bound is a global memory/sandbox claim.

An individual transaction facade joins its own tracked commit/rollback tasks only. It does not automatically coordinate concurrent commands using that transaction; callers must join those commands before transaction disposal. Session/library close still drains all of its tracked work. V1 makes no stronger cross-command concurrent transaction-disposal guarantee.

Close refuses new work, drains original callbacks and provider tasks, detaches returned JSON, independently disposes readers/commands/transactions/connections, and drops successful terminal callback/result/error/registration references. Physical ownership is released only through the reviewed shared ownership authority. Last-owner reservation prevents intervening acquisition while exact known pool keys are released and the same physical identity is exclusively checked. A failed or uncertain closure retains its resource and module context; it cannot authorize a fresh owner or an unload.

A neutral fixed SDK exception or cancellation result crosses this boundary. Provider or plugin exception objects, messages, paths, inner exceptions and `Data` do not. A failure describes refusal or uncertainty; it never proves an operation had no database effect and never authorizes automatic retry.

## Runtime retirement and acceptance

Normal retirement, observer retirement and failed initialization all require the same resource close/drain boundary before module unloading. The Program final drain is supplementary and cannot repair an earlier premature unload. Arbitrary untracked plugin background work remains outside this cooperative contract and must not be described as settled.

Acceptance must separately establish pre-construction refusal, legacy compatibility, coowner behavior, alias-safe physical custody, original task/cancellation ownership, stale and foreign facade refusal, cached close identity, reentrant refusal, failed-init/failed-close retention, exact-key pool handling, native exclusive closure and collectible module retirement. Managed fixtures do not establish native provider behavior. A Windows physical-custody implementation is not cross-platform qualification: unsupported platforms must explicitly refuse this optional facet until an equivalent admitted authority exists.

The focused fixture also has one fresh-child-only refusal mode:

    --service-owned-database-prior-native-only <absolute-normal-host-root>

It holds/validates the fixed profile, maps only that exact admitted native input, observes its mapping, and requires bootstrap refusal with the managed cohort still absent. It performs no provider construction, SQL or database open; the one mapping remains until that child exits naturally, with no Free/reset. An already-present managed cohort reports unavailable/exit 2, never pass. This is an owned controlled-native refusal check, not an arbitrary DLL runner, installed-host qualification or proof of unloaded history. Each execution requires its own admitted input cohort.


## Focused test appbase and generated profile

The positive resource control runs in the normal `Cerebral.Worker.Tests` executable and requires its canonical host-root argument to equal `AppContext.BaseDirectory`. This test-only precondition refuses a mismatched root before managed facade controls or owned-child creation. It does not restrict the production host API. An identical provider DLL at a different path does not satisfy the profile's exact loaded-location association.

The existing test project has a Windows x64-only `AfterTargets="Build"` target. It asks the referenced Worker project for its actual `GetTargetPath`, then copies the adjacent, already-generated `sqlite-provider.v1.json` to the test `TargetDir`. It fails if the required source profile is missing; it adds no profile writer, validator, provider load or dependency. Design-time and other RID builds retain their previous behavior. Normal project-reference builds must finish the Worker's existing profile-generation target first. Asset bytes and actual loaded associations remain subject to the production profile checks at execution; the copy alone supplies no admission proof.

Use two separately admitted fresh processes:

    dotnet <test-output>/Cerebral.Worker.Tests.dll --service-owned-database-prior-native-only <absolute-test-output>
    dotnet <test-output>/Cerebral.Worker.Tests.dll --service-owned-database-resources-only <absolute-owned-parent> <absolute-test-output>

The coordinator reported a controlled test-output cohort with its five fixed vendor assets independently hash-joined and a temporary copy of the Worker-generated profile: prior-native job `999b7c6dcd3c42999e7d0f9e918d9fa3` exited 0, and resource job `1281370e0d244bfc950df87e5d732fad` exited 0 with `ManagedFacadeChecks=48`. Separate observations reported non-last owner retirement, dead runtime/context weak references, exclusive database closure, failed-initialization release and intentional failed-close retention. Legacy metadata retirement was observed while legacy-provider qualification remained false. These results are controlled test-appbase evidence, not normal installed Worker/StateStore startup, Programming migration, cross-platform, provider/model, or full Main workflow qualification. Earlier wrong-root failures remain failures.

Root reported actual S9 qualification in [qualified-sdk-results.4de5fc55.json](../build/Flow3/ServiceOwnedDatabaseCpuS1/qualified-sdk-results.4de5fc55.json): the coherent build exited 0 with full output, 38 warnings and 0 errors; both separately launched cold controls exited 0 with full output. The resource result recorded `ManagedFacadeChecks=48` and separate successful non-last-owner, runtime/context weak-reference, native-exclusive-closure, failed-initialization-release and intentional failed-close-retention observations. The manual profile was absent before the build, and the normal target recreated the exact generated 929-byte profile; no manual output-profile workaround remains. Pre/post checks matched 55 source pins and 22 selected rows. This is controlled Windows x64 SDK/test-appbase evidence only, not normal Worker/StateStore startup, installed delivery, Programming R6 or migration, live-model work, cross-platform acceptance, or the full Main workflow. S8's production stage diagnostics have been removed entirely, restoring the complete pre-diagnostic provider source; test-only entry/pre-bootstrap managed snapshots and closed failure phases/categories remain. Future acceptance must still prove the selected actual cohort and both physical database closure and collectible module retirement independently.


## Optional JSON stream and outer result policy v1

The separate required facet `cerebral.service.database-json-stream/1` opts an actual package into additive `IServiceOwnedDatabaseJsonStreamHostV1`, `IServiceOwnedDatabaseJsonStreamLibraryV1` and `IServiceOwnedDatabaseJsonEmitterV1`. The library extends the base interface and shares its physical owner, cached close task and retirement machinery. Existing v1 members, per-use limits and provider profile version remain unchanged. Host interface presence reports SDK support; obtaining the capability or library requires that actual package's admitted declaration. The legacy Runtime constructor and undeclared owners cannot mint a stream capability by casting a compatible host/library.

Both this facet and the base database-resources facet are required. The ordinary fingerprinted `database-json-stream.v1.json` is strict UTF-8, at most 16 KiB, and has exactly these five case-sensitive, unique fields:

```json
{"schemaVersion":1,"packageId":"example.service","packageVersion":"1.0.0","minimumStreamImplementationVersion":"1.0.0","outerResultBudgetPolicyVersion":1}
```

Identity must match the manifest. The canonical three-part minimum must be supported by stream implementation 1.0.0; policy version is exactly 1. A stray file without the facet, facet without the base, missing file, duplicate/unknown/aliased fields, noninteger versions or unsupported policy refuses before module construction. The base companion is validated unchanged, and the stream companion participates in the same before/after package fingerprint association.

`UseJsonStreamAsync(producer, consume, token)` is one original use/session. It reserves ownership before invoking either delegate, retains actual tasks through synchronous-throw/null/unawaited paths, detaches each JSON chunk before delivery and permits at most one pending emission/consumer. A second pending emission refuses rather than creating a queue. The emitter's original canonical task includes the actual consumer and cancellation-registration cleanup; it becomes terminal before the slot can retire. Producer completion revokes the emitter, but issued unawaited delivery is still joined. Reentrant own-close remains refused before state changes or cached-task joins. Consumer reentrant emission is also refused.

A sink fault signals linked cancellation, prevents later delivery and is projected neutrally. It does not abandon an uncooperative producer: original producer/consumer/provider work and session cleanup must settle. Uncertain cleanup retains its owner/context. Successful settlement clears callback/task/result/cancellation references. No domain DTO list, callback exception, raw provider/path or arbitrary object crosses the emitter. Each chunk is at most 1 MiB encoded UTF-8, 32,768 nodes and depth 32 with duplicate-key refusal. There is no guessed aggregate graph/project/stream-size cap; accepted/delivered/UTF-8-byte counters are checked `long` values and overflow refuses without wrapping or truncating. Bounds describe accepted chunks and active buffering, not a hostile-caller allocator sandbox or bounded native provider allocation.

The domain owns chunk shape and aggregation. It must retain its actual query/transaction boundaries: an ordered reader is not split into independent sessions, and later independent reads are not promoted to a whole-graph snapshot. Commit-before-postread remains commit-before-postread. A read/delivery/serialization/frame failure after commit does not prove no effect and never permits replay. Existing offset-based `GetChars`/`GetBytes` can support lossless bounded fragments; splitting surrogate pairs must not replace or discard code units. A provider may still materialize the whole legacy cell internally. Stream callers preserve synchronous commands/reader advances and reused commands/parameters; the unchanged session's cumulative 4,096 async-slot limit is not raised or evaded.

For ONLY admitted stream owners, outer command/tool results use a distinct budget policy. Base `UseAsync` and chunk caps remain unchanged. Compact JSON is copied with at most the existing 4,194,304-byte payload ceiling and the derived 2,097,152 value/container-node ceiling, with depth 32. Command success preflight reuses actual `LocalWorkerProtocol.WriteAsync(Stream.Null, CommandResult.Ok(data), ...)` and joins its original task. The complete encoded envelope, actual encoder, strict validation and protocol's final depth/payload check are authoritative; a data-only bound is necessary but not sufficient. Indented raw JSON size is not a substitute for compact wire size. The four-byte frame prefix is outside the payload ceiling; the protocol is unchanged.

Tool results first reuse `ToolDispatcher.ApplyExtensionOutputPolicyV1`, the exact existing extension output policy: 32,768 UTF-16 code units, original success/effective-outcome calculation, `Truncated` combination and preservation of Generation, CompleteAssignment, Evidence and RequiredSuccessfulTools. Normal dispatch uses the same helper; its later application can remain. This narrow public helper normalizes a neutral result and supplies no grant or dispatch authority. Content truncation does not prove metadata or final-envelope fit. Stream-owner SinkArguments use the separate compact outer budget; the existing owned-boundary RequiredSuccessfulTools checks (128 entries/240 characters) remain explicit SDK restrictions, not claims about historical global policy. The final caller's complete protocol frame remains authoritative.

The existing focused fixture now AUTHORS controls for exact chunk limits, duplicate fields, backpressure, unawaited delivery, cancellation, null/synchronous callbacks, sink faults, stale emitters, v1 refusal, exact full-frame fit/overflow, declaration refusals, a 50,363-node >1MiB command within the old frame, old tool-policy/metadata parity, one synchronous reader with 5,000 rows and lossless >1MiB UTF-16 fragments, close identity/reentrancy and collectible-module weak references. These new source controls are UNPARSED/UNBUILT/UNRUN at their freeze. The earlier S9 48-check result qualifies only its historical v1 cohort, not this extension. Programming migration, actual domain consistency/public-wire verification, ordinary lifecycle/physical closure and full Main workflow acceptance remain separate obligations.


## Optional complete inventory and selected resources v1

`cerebral.service.database-inventory/1` is a separate opt-in contract, not an increased v1 discovery limit. It requires BOTH database-resources/1 and database-json-stream/1. Its closed fingerprinted `database-inventory.v1.json` is at most16KiB strict UTF-8 with exactly five fields:

```json
{"schemaVersion":1,"packageId":"example.service","packageVersion":"1.0.0","minimumInventoryImplementationVersion":"1.0.0","layoutPolicyVersion":1}
```

Package identity, canonical supported three-part minimum, integer schema/layout policy and unique exact field names are checked before construction. Its actual validated stream/file/parent custody is reused from the held companion mechanism through the same fingerprint/admission boundaries. Initially absent companions are rechecked through strict policy, not File.Exists. Both companion scopes release independently; uncertain actual inputs are quarantined. A compatible interface/capability flag is not authority: actual package opt-in is required, and legacy Runtime construction cannot mint it.

The inventory library implements IAsyncDisposable; DisposeAsync joins the SAME cached original noncancelled Close task. Enumeration is a registered original operation, with one active visitor, retained actual delegates/tasks and host-owned directory/enumerator leases. There is no caller cursor, page count, expected item count or forged receipt that signals completion. A sweep scans file metadata, processes database candidates, and retains its ordinal successor candidate across4096-entry scheduling windows. After descending, bounded ancestor rescans select the next subtree without retaining an unbounded iterator stack. All rescan entries and sweeps are counted. There is NO total node/project/depth quota added by inventory; inherited physical-path/namespace support still applies. Ordinary non-DB metadata is not opened. Links, unsupported DB layout, inaccessible/ambiguous input, cancellation or failed actual enumerator/lease disposal withhold healthy completion. Source claims accepted bounded work/state, not preemption of a blocking native filesystem call or an atomic current-global snapshot.

Only host EOF plus every successful visitor original and enumerator disposal permits afterComplete. The private host pass is live only for that callback scope. One create attempt is consumed BEFORE namespace/provider effects; callback termination revokes new pass uses while already-issued unawaited creation/provider/disposal originals are joined before enumeration's canonical task can finish. Counter overflow refuses. A caller-created interface implementation or receipt is never accepted as a host pass. Cancellation/failed delivery after a write is not evidence of no effect and never permits retry/adoption/repair.

Exact existing selection accepts only a declared lowercase GUID target. It bypasses global Discover, proves the actual declared root/GUID parent/file/native identity and existing provider/quarantine association, and exposes only a parameterless selected session OpenConnection returning the SAME closed BCL facade. It never opens a missing DB or claims other resources are healthy. Each target use gets its own actual physical owner through the SAME shared authority and promptly closes/drains/retires/finalizes it. It does not add every project to the long-lived v1 resource table. With a legitimate active peer, non-last release preserves that peer and the exact accumulated pool-key union; only eventual last-owner finalization performs actual pool cleanup/exclusive proof. Arbitrary different real pool keys are not claimed constant-space.

New declared roots/GUID directories are created only through the qualified held-directory missing-child/CreateOnce mechanism, returning the same actual creation handle lease. No Directory.CreateDirectory/reopen proof or unrelated missing-file reservation substitutes for directory custody. The first DB creation uses exclusive CREATE_NEW and the same creator identity before provider entry; later connections in that selected scope use the same created identity, without repeated CreateNew or fallback adoption. Empty/absent-library enumeration remains possible without fabricating a resource. All normal per-session/provider quotas remain: listing many projects uses separate selected uses, not2050 connections in one128-connection session.

Domain values cross only bounded detached JSON consumers. List waits for every validated summary and the actual complete final frame. Create may fold all validated summaries for its equivalent domain deduplication without imposing the full List reply's size. The host proves traversal/callback completion, not business SQL correctness; domain validation and original ordering/commit/reader semantics remain the module's responsibility. Selected/visitor/completion callbacks get explicit live owner-bound CLOSE-ONLY reentrancy guards, including admitted lost-ambient delivery; those guards never restore a SQL ambient token. Parent completion is canonical before unregister/drain, including close/fault/cancellation paths; uncertain actual cleanup remains retained.

The existing focused fixture AUTHORS one healthy owned DB plus4097 ordinary ignored files, unchanged v1 refusal/new complete pass/exact selection, missing targets, private-pass expiry/one-attempt collision, callback fault/cancel, unawaited create+original close, actual registered module weak-reference retirement, and repeated selected A scopes with a real active B using the same approved typed host-graph observation seam. New controls are UNPARSED/UNBUILT/UNRUN at freeze. Existing105-control and directory149/packaging9 results are historical captured-cohort evidence; they do not qualify this inventory source or Programming migration, installed delivery, model work, or full Main workflow. Source/profile changes require Root's coherent packaging pin successors; no prior script/checker qualification is silently promoted.
