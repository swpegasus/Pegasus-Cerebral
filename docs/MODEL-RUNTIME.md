# Prepared model runtime contract

The provider-neutral boundary is `Cerebral.Contracts.Models.IModelRuntimeAdapter`.
`ModelRuntime` provides the text adapter `llama.cpp.native.text` version `1.1.0`.
The Worker also composes `LlamaResourceModelAdapter` (`llama.cpp.native.resources`
version `1.1.0`) with the accepted profile/conversation scope and attachment store.
It expands admitted UTF-8 files as attributed reference data and sends admitted
images to a compatible native model/projector. Audio, generic resources and
structured input remain unsupported by this adapter. Neither alt text nor a file
path is silently substituted for image bytes. Text requests with a nonzero
`ReasoningTokens` reservation use the prepared reasoning implementation; the
zero-reservation route uses ordinary prepared text. Image-plus-reasoning remains
unsupported. Legacy generation is a separate route.

## Readiness and inference observations

### Saved direct native comparison and mixed-workload capacity (2026-10-23)

The matched cold comparison allocates five slots of 32,768 tokens in both arms, with 112 prepared input tokens per request and zero cached input. One versus five streams are active. This is a short-prompt comparison, not a filled-context stress test.

| Cold measurement | One active stream | Five active streams |
| --- | ---: | ---: |
| Batch output tokens/s | 117.026 | 407.237 |
| Median native decode tokens/s per stream | 119.932 | 83.610 |
| Median first provider content | 1,185.285 ms | 1,860.555 ms |
| Median request-to-terminal | 8,886.200 ms | 12,840.235 ms |
| Minimum sampled whole-card free memory | 2,457 MiB | 2,456 MiB |

Observed aggregate throughput is 3.480x. Both arms retain the same five-slot allocation, so the near-equal free memory does not measure the cost of increasing configured slots. Provider counters include reasoning and answer. First provider content is distinct from visible Main rendering; the adopted callback in this test was terminal-only. Model loading is outside the batch window, serial timing includes observation/idle gaps, and each phase has one bounded sample. Warm input cache counts differ and do not support a cache-matched warm ratio. [Matched native receipt](../build/Core/OwnerQuiescence/ConversationProgress-01a12d3b/InferenceQualification/Local5080/MatchedFive/c0d334f282e6415eb691978ece5d4bd4/matched-five-summary.root.json).

| Mixed-workload capacity | Context per slot | Batch output tokens/s | First-content range | Minimum sampled card free | Status |
| --- | ---: | ---: | ---: | ---: | --- |
| 2 slots | 32,768 | 88.506 | 757–993 ms | 4,712 MiB | Passed bounded case |
| 5 slots | 32,768 | 227.246 | 1,084–1,839 ms | 1,502 MiB | Passed bounded case |
| 10 slots | 16,384 | 309.122 | 1,336–3,691 ms | 1,579 MiB | Passed bounded case |
| 11 slots | 16,384 | 329.002 | 1,347–3,857 ms | 205 MiB | Correct outputs; fails configured 1,024 MiB reserve |

These cases combine text workflows with one fresh image, use about 4K prepared inputs, and change both context and workload mix. They establish tested capacity, not a matched scaling curve or a product ceiling. Eleven slots added about 6.43% observed aggregate output rate over ten while reducing sampled free memory below the reserve. There is no four-slot point or complete matched 1/2/3/4/5/10 ladder. GPU sampling can miss brief peaks; process-attributed VRAM, power/energy and physical cache-byte erasure are unmeasured. [Verified capacity summary](../build/Core/OwnerQuiescence/ConversationProgress-01a12d3b/InferenceQualification/5080-concurrency-metrics-20261023.root.json), [depth/cache and one-versus-two supplement](../build/Core/OwnerQuiescence/ConversationProgress-01a12d3b/InferenceQualification/5080-concurrency-metrics-20261023.complete.root.json).

### Saved application performance comparison (Root839, 2026-10-24 UTC)

These measurements use the same local five-slot, 32K Qwen3.5-9B allocation. Serial means one active chat at a time, rather than a separately configured one-slot model. Each arm contains five logical workloads with 4,941 prepared input tokens each.

| Measurement | Serial five chats | Five concurrent chats |
| --- | ---: | ---: |
| Batch completion | 31.64386 s | 13.9834496 s |
| Mean observed per-chat latency | 5.9153 s | 13.2133 s |
| Reported generated tokens | 2,610 | 2,600 |
| Reported generated tokens per application second | 82.4805 | 185.9341 aggregate |
| Prepared input tokens | 24,705 | 24,705 |
| Cached / newly processed input tokens | 0 / 24,705 | 9,874 / 14,831 |

The batch finishes 55.81% sooner (2.263x elapsed ratio). Generated-token counters retain provider-unspecified scope. These rates include application elapsed time and are not native decode throughput or visible-text rate. Unequal cache work prevents a cache-controlled compute-efficiency claim. Per-chat latency rises while total batch completion improves. Each serial prefill processes 4,941 tokens in 0.858–1.033 s; the concurrent prefill observations include cache hits and contention and are not directly comparable. TTFT, renderer timing, current one-slot versus five-slot VRAM overhead, and a matched throughput/power curve remain unmeasured in this case. [Saved actual result](../build/Engine/WorkerAdapterRegistryCandidate/NormalReadinessCandidate/Local5.Root837/local5.successor.result.json), [reconciled checkpoint](../build/Core/OwnerQuiescence/ConversationProgress-01a12d3b/completion-integration.root839.json).

Root839 passes ten fresh ordinary local SDK workflows on the current five-slot/32,768 configuration. All exact outputs pass; one frame contains five distinct generating native runs/leases/slots 0–4, and all ten native preparations retire confirmed. Observed five-workload serial/concurrent elapsed is 31.64386/13.9834496 s (2.263× ratio); mean observed chat latency is 5.9153/13.2133 s. Both have 24,705 prepared input tokens, but serial cached 0/processed 24,705 and concurrent cached 9,874/processed 14,831. Reported generated totals 2,610/2,600 have provider-unspecified scope. This is observed application throughput with unequal cache work, not cache-controlled compute scaling, GPU efficiency, maximum capacity or visible renderer timing. [Actual result](../build/Engine/WorkerAdapterRegistryCandidate/NormalReadinessCandidate/Local5.Root837/local5.successor.result.json).

Final saved settlement confirms 28 captured workflow-lifetime releases and one exact idle current-instance cache; 10 final per-run proof objects share the final owner read at accounting revision 331/runtime epoch 14. The executed source refreshes each earlier gate, but those earlier proof bodies were overwritten by final settlement. The owner facet remains non-atomic/no physical release proof. The five-way overlap has one output and four prefill rows; five simultaneous output decoders are not proved. This closes the original private harness blockage below without changing production contracts or retiring valid instance caches.

Root838 preserves an incomplete local serial-five/concurrent-five trial: only S1 was sent, completed with the exact oracle (5.9133892s observed submit-to-terminal; 5,602 ms workflow active), and retired its native preparation with stop / 4,941 input / 520 provider-unspecified generated tokens. The test then blocked because it grouped an instance-scoped cached registration by its creation run and demanded its retirement. No native preparation leak or matched efficiency result is established. The later generic sampler exception has no exact retained throw site. [Original incomplete result](../build/Engine/WorkerAdapterRegistryCandidate/NormalReadinessCandidate/Local5.Root837/local5.result.json).

Inference-v2 execution coordinates can describe creation provenance rather than ownership lifetime. A workflow settlement consumer must keep exact terminal+confirmed release for LocalPreparation and temporary readiness/probe/cleanup owners. It may classify an outstanding cached interface separately only by a fresh complete `models.accounting.snapshot` ownershipRoles facet: exact accounting entry/generation, same current model/instance/runtime epoch, `cached-native-registration` / `cached-registration-ready`, stable open Active registration and zero busy/callback/reservation/quarantine/cleanup counters. Unknown, missing, partial or stale facets remain blockers. The facet is non-atomic and explicitly supplies no physical-release proof; never use it to relabel a preparation as released. Existing accepted SDK/Worker already implement this observation; no contract or product change is required.

At Root837, fresh local observation confirms saved fixed context32,768 and parallelRequests5, plus the separate scheduler MaxConcurrentJobs5. One normal load is acknowledged and schema2 reports effective context32,768, five allocated/available slots and zero quarantine on the resulting instance, with binding/configuration unchanged. The earlier unloaded snapshot and the original malformed preliminary helper read are retained; no load was attempted in that failed read. [Root837 loaded readiness](../build/Core/OwnerQuiescence/ConversationNavigationRoot832/Root837.LocalModelReadiness2.result.json). This does not reserve positions or prove five current ordinary workflows, peak hardware capacity, cache bytes or renderer performance.

For matched application timing, keep the same model/profile/capacity policy and total workload in both arms, and use a common monotonic first-submission-to-all-terminal boundary. Workflow ActiveMilliseconds is handler/reservation accounting, not batch makespan. Aggregate reported generated tokens once per native run/effect/lease; provider-unspecified token scope must remain explicit. Optional cache counters may be null: report cache state unknown, while still reporting complete observed wall-clock completion rate. Cache-controlled model efficiency requires additional comparable cache evidence.

Root836 adds a real ordinary-workflow case on the currently adopted SDK/controller and GB10 Qwen3.5-9B adapter. A1/B1 are observed in one native frame generating on distinct slots 0/1, each with effective context 32,768 and response allowance 1,536. A1/B1 exact outputs and A2 own-history recall all pass; A2 supplies neither note or full oracle and reuses slot 0 under a different preparation lease. All three controller/outbound, remote/inbound and native preparation chains retire confirmed. The caller exits 0 with its observer task collected/published and no primary or secondary failure. [Actual context qualification](../build/Engine/WorkerAdapterRegistryCandidate/NormalReadinessCandidate/GB10WorkflowContext.Root831.9b4329a033a94f1eacd8947a022a9a67/Successor.Root832/Rebind.Root834/Root836.GB10Context.live-qualification.json).

Actual prepared inputs are 4,472 / 4,480 / 6,481 native-template tokens and reported generated counts are 806 / 820 / 38 (provider-unspecified scope). Workflow active times are 29.840 / 30.394 / 2.425 seconds. The short recall turn is not a matched single-inference baseline. This case establishes simultaneous active inference preparations and conversation isolation/reuse on the selected two-slot GB10 policy. It does not establish simultaneous output decoding, a product cap, KV byte/erasure or hit-rate, Send-to-visible-text or a matched current-interface efficiency ratio. At Root836, the later local read observed active resource admission with no selected model row; the earlier five-slot load was historical readiness for that observation. [Timing and controls](../build/Engine/WorkerAdapterRegistryCandidate/NormalReadinessCandidate/GB10WorkflowContext.Root831.9b4329a033a94f1eacd8947a022a9a67/Successor.Root832/Rebind.Root834/Root836.GB10Timing.result.json).

Caller integration used the existing public SDK and no production contract change. For a direct PowerShell .NET CommandAsync call without a profile, pass `[System.Management.Automation.Language.NullString]::Value`; `[string]$null` becomes an empty identifier and is correctly rejected. The original setup refusal, corrected public-health probe and A2 post-acknowledgement reporting failure are retained in the case evidence. Neither requires weakening identifier validation or replaying a completed workflow.

Root823 adds a current-owner actual-component overlap observation on model instance 2556acc596aa461bb5267bd5e08732dc, runtime epoch 5: one complete public frame contains both accepted Main component runs generating on separate leases/native slots 0 and 1; later same-row evidence confirms both exact leases retired. Programming's build passed and Browser's original build failed, so this is overlap/lifecycle proof with mixed component outcomes. Root825 separately repaired Browser's project references through Main and completed one passing build. All five repair preparations join the accepted run and retire confirmed; final managed samples show five slots available and none quarantined. [Component observation](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/LoaderAdoption/Root823.Components.observed-qualification.json) and [Main repair](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/LoaderAdoption/Root825.BrowserRepair.qualification.json) have separate evidence scopes.

These are ordinary v1 Main workflows. Five 32K slots are the saved tested allocation, not a transport or product-wide ceiling. The measurements do not establish sustained GPU overlap, full-window fitting, a matched speedup, per-slot KV bytes or cache erasure. Keep older instance IDs below as historical observations.

Root821 normally restarted the same LG2 code/SDK cohort after adopting Programming1.6.8. Root822 then completed one explicit Develop1.3.23 Main repair workflow on the unchanged five-slot32K configuration. Ten generation effects evaluated64,060 input tokens and generated1,100 tokens; actual individual inputs were4,499–7,886 with effective context32,768 and explicit response budget1,024. Workflow active time was23.441s. All ten LocalPreparation rows join the accepted run/conversation/profile and model instance023d9ae9bc674c319504bfdd95690919; each records released/confirmed with accounting-owner-confirmed-retirement and no uncertainty. All five managed slots were available, none quarantined.

For those ten preparations, provider prompt counters report13,718 cached and50,342 processed tokens, totaling64,060 (21.4% cached). These counters describe this one workflow; they do not measure KV bytes, cache erasure, a matched speedup, GPU kernel overlap or interface overhead. This fresh single-workflow guard trial does not repeat or replace Root818's two-Main overlap proof. [Root822 live qualification](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/LoaderAdoption/Root822.ProgrammingRetryB.qualification.json).

Root818 records an actual normal Main v1 two-workflow observation on the existing five-slot 32K allocation: one complete public snapshot contains both accepted runs generating on distinct leases/native slots0/1, and later same-row evidence confirms those exact leases retired. Actual prepared inputs were about4.2K–7.6K. One programming workflow completed; the other reached the unchanged-launch failure limit, independently passed its repaired executable checks, then was normally cancelled with original evidence retained. All five slots were available and none quarantined afterward. This adds host-observed simultaneous generation and exact lease lifecycle evidence, not sustained GPU overlap, full-window fitting, per-slot KV-byte accounting or cache erasure. See the [Root818 qualification](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/LoaderAdoption/Root818.TwoProgramming.qualification.json).

Use each public diagnostic for its declared scope. `metrics.inference.status` is a captured ownership/allocator/launch view; its default schema intentionally leaves `executionAdmissionOpen` and `modelAdmissionOpen` null with `combined-admission-policy-not-captured`. A null value is unavailable information and does not establish a hold, refusal or open admission. Do not add read-side model/provider callbacks or synthesize true to fill it.

For the separate current admission sample, read `metrics.slots.status` with an empty argument object. Validate the issuing installation, `cerebral.slot-metrics/1` envelope and its `cerebral.managed-model-slots/1` runtime. When an operation requires confirmed admission, require explicit true for the envelope's `executionAdmissionOpen` and runtime's `modelAdmissionOpen`, observed/nontruncated runtime coverage, and the exact model/instance and allocator facts needed by that operation. A missing, null, partial or unavailable required fact does not pass. Keep model-runtime generation/epoch separate from scheduler execution generation.

`metrics.execution.status` reports sampled scheduler ownership and accepted execution routes. None of these reads reserves a slot, forms an atomic readiness lease, measures a hardware maximum or replaces the actual worker's admission checks. The normal `models.load` command takes the saved model ID and uses its existing capacity policy; validate the resulting loaded allocation rather than assuming that an old observation fixes its context or slot count.

Agents use the separate `diagnostics.metrics {}` tool with the `diagnostics` capability and both accepted/current grants. It projects sampled aggregate capacity and only the accepted conversation's current/recent local rows, bounded to 16 entries per returned collection and 24 KiB overall. Remote rates and missing samples remain unavailable; rows are not reservations or an atomic admission proof. Its counts, rate freshness and the distinction between prepared budgets, provider-phase rates and host/workflow elapsed time are defined in [engine diagnostics](ENGINE-DIAGNOSTICS.md#metrics-available-to-agents).

## Optional configured provider package contract (source stage)

`Cerebral.Core.IServiceModelProviderModule` is an additive, optional service-plugin
facet. Its version-1 factory takes a `ServiceModelProviderActivation` with an exact
admitted package binding, provider ID, bounded secret-free profile, dedicated
host-owned HTTP handler, credential-reference resolver and optional private
fragment sink. It returns `IServiceConfiguredModelProviderRuntime`, a disposable
`IServiceCommandExtension` for the existing namespaced `describe`, `count`,
`generate` and `reconcile` protocol. It does **not** return
`IModelRuntimeAdapter`. Factory registration itself has no network or credential
effect. The host must clone the profile before calling the factory, recheck the
captured package generation on each call, and retain dependencies until active
calls drain after disposal requests cancellation.

This contract is present in source and passed an isolated Core SDK compilation;
the selected Worker and Main Core binaries have not been replaced. Worker
discovery and schema-3 capability admission have a separately qualified private,
inert successor; they are not installed-host activation. Configured-provider
routing, credential-reference injection, lifetime drain and a quality-aware Engine
bridge remain build work. A package compiled against
this new facet requires a Core SDK containing it; a host using an older Core SDK
must reject that package actionably rather than attempt a compatible fallback.
The hosted protocol distinguishes `providerReported`, `providerEstimate` and
`unavailable` count results. None is currently projected into the exact
`PreparedModelMetadata` contract or the exact-count context planner. An unknown
generation outcome retains its original call for reconciliation; it is not
resubmitted automatically.

## Capacity configuration command contract

The local public commands are `models.capacity.preview` and
`models.capacity.apply`, both version 1. Remote equivalents are
`workers.models.capacity.preview` and `workers.models.capacity.apply` with the
additional exact `workerId`. Use the selected Worker's declared operation and
response contract; the number of engine package slots is unrelated to inference
capacity. The source SDK shapes are in
[ModelCapacityContracts.cs](../src/Cerebral.Core/ModelCapacityContracts.cs).

A read-only preview of the saved choice uses this payload:

```json
{"version":1,"modelId":"selected-model-id","choice":null}
```

The field is `version`, not `schemaVersion`. Preview samples resources and
reads configuration and runtime ownership; it does not load a model, apply a
setting or change profile revisions. A proposed choice uses
`{contextMode:"fixed", parallelRequests:N, fixedContextTokens:C}` or
`{contextMode:"automatic", parallelRequests:N, automaticContextCeilingTokens:C}`.
The inactive context alternative must be absent or null. An automatic ceiling of
zero selects the model's native limit. Read `supportedBounds` for the selected
model; compatibility bounds and an incomplete candidate frontier do not establish
a hardware maximum or rule out a valid manual choice.

Keep these response facts separate:

- `saved` and `requested` are configurations. In automatic mode, saved
  `contextTokens` is the retained/fallback value, not a promised allocation.
- `planned` is an estimate. Missing placement or remaining-memory terms stay
  null, fit can remain unknown, and `guaranteedNextLoad` remains false.
- `effective` describes a coherently observed present instance, including
  configured versus measured per-slot context. Null means no coherent present
  projection, not proof that every owner or process is absent. Measured context
  alone does not qualify a workload.
- `affectedProfiles` contains hypothetical before/after budgets for this
  selection. An After revision is not a committed profile revision.
- `scheduler` reports the independent job limit; capacity Apply does not
  silently change it.

Apply carries the exact reviewed `choice`, version, model ID and opaque
`expectedCurrent` token from its preview, plus the same optional
`requiredPerSlotContextTokens`. It compares current settings, model, profiles,
Worker generation and the proposed effects in the normal store transaction.
A loaded/owned weight or accepted assignment returns busy; changed state returns
stale. Apply changes next-load configuration and affected profiles only. It does
not drain, unload, reload, generate or change the scheduler. Only an applied
response with `mutationCommitted=true` establishes the commit. After transport
loss, retain the original request and read back state; do not automatically replay
the mutation.

SDK assemblies must remain in their qualified host closure. The older selected
HelperCore 441 closure does not contain `ModelCapacityPreviewRequest`, although
its existing `CerebralClient.CommandAsync` JsonElement route successfully issued
the version-1 preview. A missing optional convenience DTO is not a reason to swap
Core, Client or Desktop SDK binaries from Configuration into Main or a helper.
The separate Configuration closure is verified as files and loaded only by its
own process.

Model catalog operations have different effects: `models.inspect` refreshes and
persists detected metadata, and `models.list` can refresh fallback or missing
metadata. Neither is an unconditional read-only substitute for capacity preview
or a state-preservation preflight. Choose the declared operation deliberately and
record metadata changes when they occur.

Before accepting concurrent work, compare actual prepared effective context with
the profile's input, visible response, reasoning reservation and safety reserve.
A saved 32K profile and a five-slot estimate are not evidence that five 32K
assignments will fit on the next load. Keep planner observations, actual native
allocation and completed workload evidence separately attributable.

## Passive loaded-runtime support query (source stage)

The optional version-1 owner-management operations are
`models.runtime-support.read` and `workers.models.runtime-support.read`.
`Cerebral.Core.ModelRuntimeSupportQueryProtocol` defines the closed request/response
codecs and `Cerebral.Client.ModelRuntimeSupportClient` supplies the optional typed
wrapper. This is the existing ordinary OwnerOnly management route: supplying expected
identities or discovering an operation does not create stronger owner authority or
change loopback authentication, profile grants or transport selection.

A request requires version 1, the model ID and the expected actual Worker installation
ID. Optional `ExpectedBinding` must be the complete scoped binding and include a
nonnull actual loaded-instance ID; it cannot be an incomplete constraint or a promise
about the next load. For a local target:

```csharp
var supportClient = new ModelRuntimeSupportClient(ownerClient);
var request = new ModelRuntimeSupportQueryRequest(
    ModelRuntimeSupportQueryProtocol.Version, modelId, expectedWorkerInstallationId);
var observation = await supportClient.ReadAsync(request, cancellationToken);
```

For a remote target, pass the exact configured remote machine ID as the wrapper's
second constructor argument. Omit it for the local target; the string `local` is not
a remote machine ID. The wrapper first discovers the exact operation and version at
its connected endpoint. The coordinator independently discovers the actual remote
Worker operation inside its existing assigned-owner session, then revalidates the
captured health, assignment and saved route after the read. Older or incompatible
operations return unavailable without falling back to another transport or query.

An available response is a point-in-time observation of one exact loaded native
registration. The canonical reader suppresses support after scoped configuration or
identity drift, instance replacement, unload, quarantine or registration retirement.
It neither loads nor registers a model, fits a request, reserves a slot, invokes a
provider or acquires a lease. `unavailable` means no support observation was obtained;
it does not mean unloaded, unsupported, zero capacity or permission to retry work.
Null owner/time means there was no Worker observation. Unknown maxima remain null.
No response is a future-fit guarantee or inference admission.

The current binding scope `Cerebral.RemotePreparedModelBinding.canonical/1` covers
exactly model ID, path, chat template, stop sequences, maximum-context ceiling,
parallel requests, GPU layers and projector path. Selected/fitted context, automatic
sizing, full settings/reserves, executable/dependency bytes and residency are outside
that digest. The producer owns backend mechanics, declared ranges and provenance;
shared Core and Client accept structurally valid evolution without copying native
backend names or range literals. Existing request validation and actual preparation
remain authoritative. This query path requires `ExpandedPathSupported=false` and an
empty capability list, so its metadata grants no expanded execution.

The codec rejects unknown/duplicate fields, unknown schema/enum values, malformed
numbers and identities, incomplete scope/digest pairs and available responses that do not
match the complete expected binding.
Request, response and discovery budgets are 4 KiB, 1 MiB and 4 MiB, JSON depth is 16,
and the diagnostic deadline is ten seconds. These bound metadata and diagnostics;
they do not cap the model's context, token output, slots or transport capabilities.
There is no support cache, automatic replay or fallback. Core references the existing
standalone Contracts assembly directly; SDK consumers must carry a coherent Core,
Contracts and Client closure rather than substitute a DLL from another build.

The corrected normal project-reference Release build passed with zero errors and four
preexisting test-helper warnings. The focused actual test executable passed 41 deterministic
query checks, including codecs, version discovery, local dispatcher/profile rejection and
captured remote-owner responses with route/identity drift. Its temporary local stores are
fixture state. See the [build result](../build/Core/OwnerQuiescence/RuntimeSupportQueryQualification/Evidence/build.corrected.actual.json)
and [focused executable result](../build/Core/OwnerQuiescence/RuntimeSupportQueryQualification/Evidence/check.actual.json).
These checks do not prove live local/remote operation, a real model or hardware, nor
adoption by selected application binaries. A coherent final Main/Worker package closure
and actual local/GB10 reads remain later acceptance work.

## Native request-shape preflight (Worker-private source)

The registered native text handler implements the optional internal `IRegisteredNativeRequestShapeFacet`. Its `RequestShapeBinding` is the exact admitted facade support binding; a selected prepared-reasoning facet keeps its own adapter identity. The registry calls the same handler's pure validator on its detached request before reserving an owner. The registered workflow path calls it after its existing snapshot/context narrowing and before entering the callback fence. A registered native workflow without the optional facet uses that same native text guard; ordinary legacy registry registration keeps its existing path. The same allocation-light `ValidateTextShape` guard is used by actual native text projection, including leading-system ordering and text-only input.

`ModelRuntime.ReadLoadedNativeTextRequestShapeAsync` is an internal typed read. It freezes bounded text messages and clones the response schema before settings/store callbacks, invokes the actual bound facet, and rejoins the current loaded instance, registration, installation identity, scoped configuration and fence afterward. It creates no registration, callback, slot, lease or provider request. Invalid shapes retain typed validation exceptions; null means no current observation. A returned binding means structural admission with exact preparation still required. It does not establish template/model acceptance, counted tokens, memory fit, a free/runnable slot or KV ownership. Requested/fitted context remains separate from nullable measured context.

The request-shape slice itself adds no public SDK/base-interface or pipe/query operation and no serialization witness. The passive v1 query keeps an empty capability list and `ExpandedPathSupported=false`. Current v1 numeric envelopes remain compatibility policy. The separate explicit local generation v2 section below describes the later policy-aware preparation path; it does not widen the native context loader, remote/provider execution or passive capability advertisement.

The normal Release Worker.Tests build passed with zero errors and four unchanged warnings. The grouped executable passed 61 structural, 25 controlled-entry, 61 registry, 25 reasoning and 8 managed-cleanup checks. The ordering regression observes zero reservations during validation and an unchanged stable workflow fence revision; final zero counters alone are insufficient. These are deterministic/controlled executable and temporary-SQLite checks, with no real model, GPU, Main renderer or remote-provider acceptance. [Exact qualification](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/RequestShapeSuccessor/Qualification/Evidence/native-request-shape.normal-qualification.root.json). Coherent runtime adoption remains separate.

## Explicit local text generation v2

Canonical source now contains the separate `cerebral.host:generate` version-2 route and the explicit `ConversationAgentHarness.CreateLocalGenerationEdition()` consumer, definition version `1.0.5-local-generation.1`. `LocalGenerationConversationServicePlugin` exports that edition alongside the retained editions. The default export, old definitions, accepted requests, raw tool-payload generation and compaction retain their existing version-1 behavior. At this historical preparation checkpoint, runtime adoption and the first real-model v2 trial were still open; the later Root815/Root816 uptake and direct-owner trial are recorded below.

The additive public shapes are [`ModelExecutionPolicy` and `IModelExecutionPolicyFacet`](../src/Cerebral.Contracts/Models/ModelExecutionPolicyContracts.cs), [`WorkflowLocalGenerationChoice` and `WorkflowLocalGenerationConsumer`](../src/Cerebral.Contracts/Workflows/WorkflowContracts.cs), and the nullable matching descriptor/submission properties. Constructors and existing base interfaces remain compatible. The value types validate schema, identity and ordered positive intervals without copying native numeric ceilings into a generic consumer. A policy value describes one exact loaded binding and runtime generation; constructing or copying it does not grant execution. `ModelGenerationRequest.Validate(policy)` additionally requires the selected model identity, text-only input, no response percentage and reasoning off.

The typed Client caller now also carries an optional `WorkflowConversationSubmission.LocalGeneration`. `WorkflowConversationClient.FreezeSubmission` validates and copies it before its serialized action gate; submission omits null and forwards the exact four-field choice when present. Same-request retries must retain the exact choice, and accepted-run adoption compares the returned choice. `OwnerProjectId` remains independent. `WorkflowWorkspace` already freezes and forwards the whole record, so no Desktop signature or ordinary Main default changes. An explicit caller can use this seam; the ordinary Main composer still submits no choice. This is not a new UI selection control or a grant of execution. Worker admission remains authoritative. The normally compiled Client passed 13 isolated command-delegate compatibility/retry checks; source-linked and actual-DLL runs are separate executions of the same cases, not 26 independent behaviors. The combined Worker/Main/Configuration Release builds pass with zero warnings/errors, exact Main passes 15 offscreen deterministic timing checks, and Configuration passes 16 synthetic DTO projection checks. See the [coherent application and caller qualification](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/CoherentDesktop/normal-qualification.root806.json). This preparation-stage verification did not include real-model or selected-runtime adoption. The later Root815/Root816 record below adds package uptake and one direct-owner model trial; graphical Settings/plugins and physical-presentation acceptance remain separate.

Admission requires both a host-accepted choice (`local.native.text`, context tokens and visible output tokens) and the actual loaded definition's frozen generic consumer declaration. Settings snapshot edition 6 preserves that declaration and compares it again with the current definition and package. Null or absent declaration/choice grants no v2 path; legacy snapshot editions 2–5 reject the new field. A receipt-consumer declaration alone cannot enable generation. Unknown schemas, changed accepted inputs and unsupported routes refuse rather than silently migrating saved work.

The package/host composition boundary is now qualified in normal source. The loader freezes only the candidate contribution set before host effects exist; the final public registry still resolves the consumer's exact actual generate-v2 command. Candidate identity is captured once and copying retains the existing contribution ceiling. Conversation package1.0.5 preserves all six prior editions plus the explicit local edition; only that edition declares the new consumer, and ordinary Main still passes no choice. Actual isolated loader/strict-registry19, export24 and manifest1 checks pass along with the existing focused v2 regressions. The matching private three-file Conversation1.0.5 package was selected through the normal lifecycle and observed loaded with all seven editions after the Root815 normal restart. The same-generation public read reports revision8, zero active runs and no restart pending; this is package uptake, separate from real-model consumer acceptance. See [Root807 normal-loader qualification](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/LoaderAdoption/normal-loader-adoption.qualification.root807.json). The application uptake and one fresh real-model direct-owner local-v2 trial are now observed. Its first preflight stopped before submission because the helper incorrectly expected current admission in the captured inference view. Independently reviewed SDK-only successors use the dedicated admission endpoint with all other eligibility checks retained. Both normal builds passed0W/E; the subsequent actual preflight and exactly one question completed with the confirmed native receipt and slot release. The original failure remains preserved. This does not establish concurrent Main workflows, full-context capacity or graphical behavior. See [Root816](../build/Core/OwnerQuiescence/ConversationProgress-01a12d3b/completion-integration.root816.json). These source and package results do not enlarge slot/context loading, remote/provider support or the passive query's empty capabilities.

The first Worker producer supports local native text with reasoning off and the current native context loader. The actual producer and admission enforce backend software limits, operator/model restrictions and exact loaded identity. A model maximum of zero means unspecified; a positive declared maximum still bounds admission. The largest theoretical visible-token request under the current native software envelope is 1,048,447 (1,048,576 context minus at least one input token and 128 safety tokens). This is a software request bound, not a measured model, memory or hardware capability. The slot/context loading protocol, remote execution and hosted-provider paths are unchanged.

`ContextPlanner.PrepareWithPolicyAsync` and `PreparePreservingResponseWithPolicyAsync` carry the exact selected policy through required-input preparation, measured-shrink reprepare and final preparation. Decorated adapters and genuinely owned prepared leases must retain that same policy. Desired output metadata must equal the requested visible allocation, including fit-refusal diagnostics; actual response budget, counted input, effective context and safety reserve remain separate. Complete required input is preserved. Backend preparation may reject the request or report a smaller allocation only where the selected caller permits clamping.

The Worker retains one selected readiness scope across probes and final preparation, rejoins the current binding before dispatch and transfers preparation ownership explicitly. A rejected overlapping probe cannot clear another active preparation guard. Prepared generation is one-use. Primary and cleanup failures remain available together; typed pre-return cleanup uncertainty closes the scope and blocks reuse. Existing durable dispatch is committed before handler selection/native inference; recovery of Dispatched or Unknown effects reconciles evidence without generating again. Conversation saves the exact final normal request envelope before accepting a reply and requires the version and pending arguments to match before adopting any model action. Its v2 recovery cannot turn the accepted visible-token choice into a percentage override.

Token admission and output delivery are independent. Existing native output capture (2,000,000 UTF-16 characters), workflow result data (128 KiB UTF-8, with separately bounded receipt error/provider fields), public preview/final text (32,768 characters), input content-part text (1,048,576 characters), persisted workflow run (1 MiB), serialized workflow event (2 MiB) and journal read-page (3 MiB) bounds still apply to their respective layers. Larger token admission does not establish delivery of a comparably large answer. The passive runtime-support query still reports `ExpandedPathSupported=false` and an empty capability list; it is not the execution selection mechanism.

The normal project-reference Release Worker.Tests build passed with zero errors and four unchanged test warnings. One grouped executable passed 24 local-policy, 51 Engine-policy, 34 Conversation-policy, 60 configured-readiness/snapshot/failure, 32 native-entry, 61 registry and 25 reasoning checks. It also passed 8 controlled managed-child cleanup, 1,632 legacy Conversation and 90 SQLite host-bridge checks; nested reporters are not added again. The original compiler failures, real normal-reply persistence failure and invalid fixture failures are preserved with their corrections. These are deterministic/SQLite/controlled-process results, with no real model, GPU, installed Worker, Main renderer, remote provider or selected-runtime adoption. See the [exact normal qualification](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/Evidence/local-generation-v2.normal-qualification.root.json).

## Using a preparation

```csharp
var request = new ModelGenerationRequest(
    modelId,
    [new ModelInputMessage("user", [new TextContentPart("Describe the next step.")])],
    ContextLimit: 4096,
    ResponseLimit: 1024,
    ResponseSharePercent: 20);

await using var prepared = await adapter.PrepareAsync(request, cancellationToken);
var measured = prepared.Metadata;
var outcome = await prepared.GenerateAsync(onText: null, cancellationToken);
```

A preparation owns one loaded instance and one named inference slot. Dispose it
when unused. It is single-use, and it snapshots input before asynchronous loading.
Changing input, model settings or the desired response budget requires another
preparation. Adapter token IDs remain private implementation data.

Configured inference-slot count and per-slot context are separate choices; their
product is aggregate requested context, not a measured allocation. The capacity
contract accepts 1–16 slots as compatibility bounds, not a hardware maximum.
Generic cache/buffer estimates, sampled free memory and saved settings do not
prove that a particular model load fits. Engine A/B package slots are independent
of inference slots. The October 22 accepted local comparison proves five short-input
native slots with matched cold workloads; it does not establish full-context or
maximum capacity or matched warm-cache speed. A separate accepted private ordinary-workflow case completed five independent conversations twice, preserved each context, reused each native slot and reported 3,702 cached input tokens per warm turn. That case used reasoning off and does not establish adoption into Main or the concurrent programming loop. See
[development status](DEVELOPMENT-STATUS.md) for the numbers and remaining checks.

`Metadata` reports the instance ID, adapter ID/version, model ID, exact input count,
effective context, requested/effective response budgets, safety reserve, unallocated
headroom, `ReasoningReserveTokens` and counting basis. Effective context is the
lower of the request limit and the runtime's reported context for the reserved
slot. The response budget is bounded by `ResponseLimit`; when provided, the
5–50 percent response share additionally caps it. An explicit share is further
reduced to the space remaining after exact input, the reasoning reservation and
the 128-token safety reserve:

`available response = EffectiveContext - InputTokens - ReasoningReserveTokens - SafetyReserveTokens`.

`ResponseBudget` is the visible-completion reservation; `CombinedGenerationBudget`
is its sum with `ReasoningReserveTokens`, the hard provider generation ceiling.
A reasoning reservation is not measured reasoning consumption.
`DesiredResponseBudget` and `IsBudgetClamped` make response clamping visible.
`AllowResponseClamping=true` also permits this adjustment for a fixed response
ceiling, without inventing a percentage preference. The rebuilt context host
enables it, then requires at least 256 tokens for structured actions or 64 for
plain text (capped by an explicitly smaller request). If that useful minimum
cannot fit, the context planner considers compaction instead of generating a
nearly empty response. With neither option, the allocation must fit in full. No output room is a
preparation failure. Input is never discarded to make an allocation fit. A
`go@20` command therefore belongs in the harness: set `ResponseSharePercent = 20`
and a permitted `ResponseLimit`, prepare, then use the reported allocation.
The Worker host can raise output above the agent's default for an explicit share,
within the admitted/current context and host maximum; a default is not a hard cap.

The text adapter combines consecutive leading system layers into one initial
message, preserving every layer in order. The installed Qwen template rejects
multiple system messages. A system message after conversation evidence is
rejected explicitly rather than silently moved. The adapter then calls
`/apply-template` once, followed by `/tokenize` with both
`add_special` and `parse_special` enabled. It submits that same numeric token
array to `/completion`. This matches native string prompt tokenization while
preventing count/generation drift. The implementation of numeric token prompts
does not retokenize those IDs. Sources: [tokenization implementation](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/server-common.cpp),
[native request handling](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/server-context.cpp).

## Image-required role readiness

A local role may require `image-input` after the selected model/projector/runtime passes a small host-owned visual probe. `models.verify-image {id}` exposes an explicit bounded owner/administration command; saving a new image-required assignment invokes the same verification. The probe uses the existing native image preparation, a 64-token response, a 90-second limit, and checks complete stop, exact evaluated-input count and the expected spatial answer. Internal timeouts and failed probes remain unavailable until unload/reload; caller cancellation does not poison the instance.

Verification is private to `ModelRuntime.Instance`, bound to its adapter version, configured paths/template and pinned Windows file identities. Read handles deny ordinary replacement while the instance lives; fresh file-ID comparison detects path retargeting. No hashes or portable verified flags are used. Non-Windows hosts currently cannot establish this role-readiness identity proof; this limitation does not change the separate generic native image adapter. Idle unload clears proof and closes pins while preserving the saved role. Its next assignment automatically loads/verifies, and a busy readiness lease prevents idle/unforced unload between verification and task generation. Forced unload retains the existing uncertain/cancelled outcome rules.

Configuration/budget validation is separate from execution readiness. The Worker rechecks accepted bindings before verification can load a model, holds readiness through generation, and retains scoped attachment resolution. The compactor receives the same required-capability guard without gaining an image summarizer. Backup, import and package records carry component configuration only. Runtime proof is never accepted from `models.save` or restored data.

The strict combined Worker build and 45 readiness-specific deterministic protocol/file/SQLite checks passed (final 364713), including queued-role execution rejection before a missing projector can reach inference. A subsequent live local acceptance (364643) verified the installed model, saved an image-required role through the owner command, unloaded it and confirmed proof removal with the role retained, then ran normal Chat to trigger automatic reload and fresh proof. The image answer and attached-file marker were correct; a completed request survived SQLite reopen/retry, and a later turn reused the historical image and the same live proof. The owned model finally unloaded. These results do not claim desktop interaction or installed-state deployment.

## Native files and images

The host selects a scoped adapter once from the accepted submission. The same
adapter performs context planning and generation. Attachment references contain
ID, immutable revision and bounded metadata; the adapter verifies all of them
against the shared SQLite store before use. It preserves whole file text or
rejects an overflow. Its incremental expanded-text ceiling is 1,048,576
characters; storage bytes and character bounds are not token estimates.

An image model must declare an explicit `VisionProjectorPath` for its matching
GGUF component. Model loading and capacity fitting use that component. Preparation
checks the loaded component binding and the actual runtime's multimodal
capability; a missing component/capability fails without a substitute model.
The owner command `models.component.download` downloads one explicit HTTP(S)
GGUF component into an existing model's repository directory, validates it and
atomically adopts it as that model's projector. It never substitutes a model or
changes active assignments. Configuration's Hugging Face browser lists publisher
`mmproj*` files separately from weights and can invoke this command when the
owner selects one. The current Qwen 3.5 9B repository uses the matching publisher
[`mmproj-BF16.gguf`](https://huggingface.co/unsloth/Qwen3.5-9B-GGUF/blob/main/mmproj-BF16.gguf).
Native image requests admit at most four images, 16 MiB total originals and
16 million total pixels. Storage's larger admission ceiling does not promise
that one inference request can consume every stored image.

The image preparation calls `/v1/chat/completions/input_tokens` on the actual
typed messages and image bytes, then `/apply-template` with the same input and
template settings. Generation submits the resulting native prompt object with
`prompt_string` and ordered `multimodal_data` through `/completion`.
Transient base64 exists only in this local runtime request; it is not a stored
conversation representation. Native evaluated tokens must equal the prepared
count. Mismatch remains `Unknown`. Slot reservation, budget clamping,
cancellation confirmation and terminal validation are shared with text generation.
[Installed-build native protocol](https://github.com/ggml-org/llama.cpp/blob/56b9eb280/tools/server/README.md)

Do not use a generation call with `n_predict=0` to estimate image input. The
installed build 10937 still sampled one token in the actual probe. Its dedicated
input-token endpoint counted without generation and matched subsequent evaluation.

Actual scoped-adapter acceptance on 2026-09-26 reopened an image from SQLite,
used installed Qwen 3.5 9B with its pinned matching Unsloth projector, and returned
`{"left":"red","right":"blue"}` for a generated two-color fixture. Prepared and
evaluated input were both 108 tokens, output was 10 tokens with `Stop`.
A second native image request confirmed cancellation; the owned model then
unloaded. The deterministic protocol/SQLite lane separately passed 16 assertions.
This proves adapter inference and lifecycle. The subsequent `--resource-workflow-live`
lane also passed through the actual Chat harness: image colors plus a unique
attached-file marker, completed-request retry after SQLite reopen, and a new turn
using the earlier image for a different visual question. Both generations used
the native vision adapter and matched measured/evaluated counts; the owned model
unloaded (363702). This still does not establish desktop attachment interaction
or generic image-aware compaction.
`WorkerContextEffects` currently retains non-text metadata during compaction;
it does not summarize image pixels.

## Outcomes and cancellation

- `Stop`: an actual native EOS or stop-word terminal receipt.
- `Length`: an actual output-limit receipt. Routes that retain partial text may
  support harness-controlled continuation; prepared reasoning clears non-adopted
  text. It is not a completed deliverable.
- `Cancelled`: cancellation was requested and the owned slot was confirmed idle,
  the owned process exited, or dispatch never happened.
- `Unknown`: incomplete/invalid transport, unknown stop reason, context
  truncation, or an unconfirmed stop. Never adopt this as success.

Generated/evaluated token counts come from the provider's terminal receipt and
remain null when unavailable. Supported ordinary text routes may retain partial
text, but a consumer must validate its required output format before committing an
action or workflow result. Prepared reasoning clears `Text` on every non-`Stop`
outcome or error, retaining usage and diagnostics. Provisional drafts never adopt
an action; its adopted callback waits for a validated successful `Stop` and
confirmed cleanup/idle. Native `[DONE]` alone is not a completion receipt.
The upstream terminal fields are defined in [server-task.cpp](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/server-task.cpp).

Cancellation is an intent, not an immediate capacity release. Native inference
must first acknowledge a valid progress/result frame naming its reserved slot.
For llama.cpp's partial-frame `id_slot = -1` sentinel, the adapter additionally
checks the single-prompt index, exact input count and an actively processing task
on its exclusively reserved slot while the stream remains open. A terminal frame
must still name the exact slot. If a quick response is already idle, partial text
is retained until that terminal receipt; idle alone never acknowledges admission.
HTTP headers alone do not acknowledge admission. After disconnecting, cleanup
uses a separate bounded cancellation token to confirm the slot is idle.
Before acknowledgement, an idle `/slots` response is insufficient: that endpoint
can overtake a queued completion. If acknowledgement or stop confirmation is
lost, the slot remains quarantined with an actionable diagnostic. No automatic
retry or termination of a shared model is performed. If every slot is quarantined,
new admission fails immediately. An owner can explicitly unload/reload once other
work has stopped. Cancellation's queued behavior is defined in
[server-queue.cpp](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/server-queue.cpp).

Both legacy generation routes share this named slot allocator. The legacy chat
endpoint acknowledges a validated chat-completion frame with a stable completion
ID, since its partial response format does not expose a slot ID. It retains its
existing private-reasoning separation and structured-result adoption rules. It
does not claim prepared-token equivalence.

## Verification boundary

`PreparedModelTests` uses deterministic HTTP fixtures to exercise exact payloads,
one-use behavior, output-limit receipts, unsupported inputs, size limits,
pre-admission races, delayed idle confirmation and quarantined capacity.
Those checks are not model inference. `PreparedModelLiveTests` is the separate
real-runtime lane and must be reported only when actually run successfully.
Provider behavior must be verified against the deployed llama-server build;
links to current upstream source do not establish installed-binary compatibility.

On 2026-09-26, the isolated live lane passed against the installed Qwen 3.5 9B
GGUF and installed llama-server: the first request counted and evaluated 43 input
tokens, generated 12 tokens of schema-constrained JSON, and returned `Stop`.
The same run checked a one-token `Length` result, confirmed cancellation, reuse
of the same instance and unload. The protocol fixture lane also passed. This is
text inference/lifecycle evidence; it does not establish a completed agent
workflow, native images, microphone input or desktop behavior.

## Verified schema limitations

The installed llama-server inspected on 2026-09-26 is build 10937, commit `56b9eb280`. Its grammar parser changes finite repetition maxima above 2,000 into unlimited maxima. Consequently, a long string schema such as `maxLength: 16000` does not enforce that upper bound in sampling on this build. This is a provider limitation, not permission to accept oversized output. Consumers must retain local output validation and truthful Length/Stop handling. Do not silently clamp or rewrite schemas. [Pinned parser and threshold](https://github.com/ggml-org/llama.cpp/blob/56b9eb280/src/llama-grammar.cpp#L611)

`--prepared-schema-live <model> <server>` independently checks a small range: the prompt requests 64 characters while the schema allows 1–8. The actual installed model passed this check (362119), with unchanged wire schema, effective `char{1,8}` grammar, non-lazy activation, one complete 27-token response and confirmed model unload. The test's temporary diagnostic transport only requests bounded generation settings. This establishes small-range enforcement; it does not establish enforcement above the runtime's threshold. Runtime version changes require rechecking this compatibility fact.
# Portable `.CerebralLLM` packages

Pegasus Cerebral exports models as ZIP-format `.CerebralLLM` containers. The GGUF weights and optional projector are stored without recompression because recompressing model data adds substantial time and temporary I/O with little size benefit. The small manifest is compressed and retains publisher, upstream model, revision, license, tags, and other portable provenance.

Installer releases may place any number of those unchanged packages in a `Models` folder beside `Cerebral-Setup.exe`. Setup discovers each `.CerebralLLM` file, stages one package at a time, and imports it through the same Worker command used by Configuration. The packages stay outside NSIS, so a model can be added or replaced without rebuilding the installer. For compatibility, setup also accepts the former directly adjacent starter package when the folder contains no current package.

The export review offers current model settings or safe defaults. Current mode keeps portable tuning such as context policy, parallel slots, GPU placement, idle unload timing, chat-template override, and stop sequences. Defaults mode resets those tuning fields to Cerebral's portable automatic-fit defaults while retaining model identity, detected architecture, capability evidence, and provenance. Both modes remove the local model ID and paths, loaded/error state, credentials, and query-bearing URLs. The former `.cerebral-model.zip` extension remains readable for compatibility.


### Historical Root826 idle observation and console-verification boundary

A fresh bounded public read at2026-10-24T03:29:28Z confirms the Root821 Main/Worker identities, active Programming1.6.8 at revision54 with zero runs, and runtime epoch6 with no loaded model; the saved policy retains ten-minute idle unloading. No load, inference, slot reconfiguration or capacity benchmark was invoked. The saved five32K-slot allocation is unchanged; the absence of loaded slot rows is not a new capacity limit or a load failure.

Root826 qualifies additive Develop1.3.24 structured application arguments with normal build0W/E and854 deterministic policy checks, plus the Browser runner build and three expected preflight refusals. These do not add real model/native overlap, cache or interface-efficiency measurements. Normal1.6.9 admission and an actual concurrent Main console-suite pair remain the next changed-condition verification. Earlier single-versus-five metrics and Root823 native overlap/retirement keep their original scopes. [Exact current read](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/LoaderAdoption/Root826.MainProgramming.metadata.original.json).

### Root827 model preparations and failed console acceptance

After normal Programming 1.6.9 adoption, one normal load produced model instance e807770ac3f24766a7f88338c00c2fec, runtime generation ba091b30faf04081862cb5087b55da3f, epoch 2. Saved allocation remains five slots at 32,768 tokens with ten-minute idle unload. Main's two explicit Develop 1.3.24 chats each made two real model generations, then failed on the first native Cortex file.read. Their four exact LocalPreparation rows have terminal Stop results and accounting-owner-confirmed retirement; the 04:08:23Z managed sample has five available and zero quarantined slots. Programming evaluated 7,790 input tokens and generated 96; Browser evaluated 8,038 and generated 91. These counters describe blocked workflows, not completed test throughput or interface efficiency.

The observer's 435 samples ended at 04:06:41Z, before Main accepted submissions at 04:06:55Z and 04:06:57Z. Root827 therefore adds no live overlap frame, sustained-concurrency result, KV-byte or erasure evidence. Preserve the observer's TaskCanceledException/sampler_unavailable result and original process receipt. A future changed-condition trial must arm the observer and submit within one orchestration call; an unchanged failed chat must not be replayed. The Cortex enrollment mismatch is independent of slot capacity, token budgets and the observer timing error. Earlier Root823 overlap and the matched single-versus-five measurements retain their original scopes. [Exact failed console qualification](../build/Core/OwnerQuiescence/PreparedEffectIntervention/RuntimeSupportIntegrationProposal/DurableGenerateV2Implementation/Root/Qualification/LoaderAdoption/Root827.Components.observed-qualification.json).
