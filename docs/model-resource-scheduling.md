# Model resource scheduling source contract

This is a source handoff, not installed or hardware acceptance.

## Shared execution and residency

Existing text/vision preparation stays on the registered model adapter and native
runtime. Typed nontext codecs use IModelOperationRuntime and
WorkerModelOperationAdmission. Supporting a modality requires a qualified handler
and its codec; a model declaration never makes an operation runnable. Text context
profiles do not add text capability to image, audio or other models.

WorkerModelOperationAdmission is the shared IModelOperationJobAdmission
implementation. Its owner-supplied resolver receives the complete frozen request
and current caller profile on both validation and preparation. That resolver must
check current grants, holds, immutable package/runtime/profile identities,
supported options, input custody and the active trusted handler. It returns a
QualifiedModelOperationHandler only after those checks. Missing handlers fail as
runtime_unqualified; catalog presence is insufficient.

A queued job is not an admitted runtime instance. After awaited reserve/drain,
the Worker resolves current authority again and requires the same exact handler,
configuration, descriptor, memory envelope and factory. It never substitutes a
new handler. Immediately before factory effect it captures accepted-instance
authorization. Later instance work continues under that capture; current holds,
cancellation, exact provider identity and mandatory live provider authorization
still apply. Mutable chat grants are not retroactively intersected at dispatch.

The Worker creates a fresh instance binding for each activation and records it in
the residency journal and runtime-owned custody before invoking the runtime
factory. A factory that throws retains its exact binding and memory even when no
runtime object was returned; explicit qualified factory recovery cannot create a
replacement. The total
PromisedBytes envelope includes resident and qualified peak work memory.
ActiveOperationAdditionalBytes is the portion not materialized by initial load;
it remains promised after the resident becomes visible in memory telemetry.
This prevents a later text load from spending memory reserved for the image job.

The runtime first tries observed free capacity and the existing promise ledger.
If that cannot fit, an operation acquires the residency turn. New ordinary model
loads, readiness acquisitions and unregistered native acquisitions wait outside
the native lifecycle gate. Already admitted registered preparations retain their
pins and may finish. The bounded drain only stops exact instances after Busy is
zero and unknown/quarantined ownership is absent. It preserves accepted jobs and
workflow records. Each actual stop retains its existing bounded confirmed cleanup;
a drain deadline never abandons an in-progress stop.

The operation retains the turn until exact physical unload and required cleanup
are confirmed. New text requests then continue through the existing checked
loader, which loads their model on demand. A confirmed terminal result alone does
not prove memory release. Unknown load/stop/results retain their original
reservation, runtime identity and journal. Late unload/disposal tasks remain
owned after bounded waits; reconciliation observes an original task while it is
in flight. A terminal fault, cancellation or unconfirmed result is never release
proof. Explicit later recovery can call the same captured qualified factory
callback again after its prior task is terminal. Runtime unload/disposal failures
require ConfirmOriginalRuntimeCleanupAsync with the original binding and runtime;
true must attest physical release and required cleanup. Generic lifecycle calls
are not blindly replayed. Prior task outcomes remain retained with bounded
phase/outcome provenance. Reconciliation cannot evict a currently admitted active
operation or replay inference.

A failed native drain transfers its exact turn, instance and accounting identity
to the runtime-owned recovery registry before unwinding. Recovery-only native
stop retains the original process/job handle until physical confirmation. Exact
registered callback retirement is awaited outside lifecycle; failed settlement
retains the gate and reachable recovery record. Only explicit confirmed release
reopens native admission. Pre-factory cancellation is typed as no-effect only
after effect-free promise/journal cleanup; ordinary/post-activation cancellation
remains uncertain.

ModelRuntimeOperationHost uses the existing StateStore and runtime ledger; it
does not select database locations. Compose it before any model scheduling. A
preexisting residency journal holds new admission after restart until exact
provider recovery is performed. A lost controller is not release proof.

## Trusted definition and qualification registry

ModelOperationRuntimeRegistry is a host-only in-process seam. RegisterTrustedDefinition
takes a fixed compiled Worker definition and returns an opaque handle owned by that
registry. AdmitQualification requires that exact handle, matching owner generation,
installed package/manifest/runtime/profile pins, a bounded exact options-digest
allowlist, memory envelope, topology/evidence digests and RealRuntime evidence.
A mandatory host verifier must validate the original measured evidence and current
pins; the enum or value alone is not proof. There is no JSON qualification,
factory name, executable path or catalog-to-code activation route.

ResolveAuthorized validates current request grants/holds/input scope through the
host callback, then selects exactly one current admitted qualification. It returns
the same cached handler and factory delegates across resource waits. Missing,
fixture, stale, mismatched, unsupported, retired and ambiguous states are explicit.
ObserveCatalog applies the same definition/qualification selection without loading
anything. Qualification is availability evidence, never current fit or load success.

This first registry supports compiled Worker definitions whose dependencies live
for the Worker lifetime. Retirement closes new resolution and retains the captured
compiled definition for accepted instances. It does not introduce unloadable
service-plugin activation; that would need the existing package-generation lease
boundary before it could use this seam.

TrellisOperationHandlerRegistration creates a fixed deferred constructor for the
compiled TrellisOciModelRuntime and OciModelContainer. Registration and catalog
observation never construct OCI or access runtime files. Windows reports the
Linux-only definition unsupported and remains usable. After shared admission,
the host-owned activation projection must match the captured qualification and
its admitted image/executable/model/path pins; model-job JSON supplies none of
those choices. The optional command-service observeCatalog callback connects this
registry to existing list/describe routes. Root still owns Program composition;
real target qualification remains unexecuted.

## Measurements and recommendations

ModelResourceProfile reuses ModelRuntimeSupportBinding. Configuration, adapter,
backend, model, instance, KV format and topology pins must match selected
measurements. SharedEqual requires equal context entries and never promises
independent role windows. These entries are inference capacity, separate from
A/B engine component installation slots.

ModelResourceProfiles.Qualify requires real-runtime evidence, actual overlapping
request intervals, complete terminal and allocator-release confirmation, measured
RAM/device headroom and a caller-selected minimum exercised token workload.
Allocated context is reported separately from tokens actually exercised. Unknown
device telemetry cannot be called a CPU-only topology; DevicePresent=false
requires an explicit host observation. Unified memory is one pool.

ModelResourceProfiles.Recommend ranks only qualified observations for admitted
profiles by MoreAgents, LargerContexts or Balanced. The default 100000-token
Coordinator target is reported as met or unmet, not imposed as a minimum.
Recommendations describe the measured synthetic workload at exact pins. Every
actual load still runs normal current resource admission.

ModelSyntheticBenchmark.RunAsync accepts an already admitted session. The host
must supply ordinary permission/resource admission and an idle-user-work check.
The runner uses a fixed public synthetic corpus and explicit time/input/output
budgets, prepares exact adapter requests, synchronizes generation starts, observes
all original tasks, disposes preparations and asks the host to confirm allocator
release. Disposal does not prove release. Provider prefill/generation telemetry
remains null when unreported; aggregate output rate uses measured wall time.
The text runner cannot declare text support for a nontext adapter.

## Current qualification and integration boundary

The dedicated Cerebral.ModelResources.Tests executable source-links the actual
policy, benchmark, residency turn/drain and Worker admission code. Its fake
adapters, memory observations, journal and native drain callback establish unit
policy/orchestration behavior only. They do not establish GPU fit, actual
placement, provider timing, installed behavior or end-to-end operation execution.

The ModelRuntime native hooks, ModelRuntimeOperationHost, typed
ModelOperationCommandService/CommandDispatcher routes and ModelOperationJobPump
require the coordinated full Worker compilation. The command service uses the
existing model-operation client wire names; owner-only recovery/import/status
and captured caller profile scopes are explicit. The pump reuses the durable
queue and the root-supplied ordinary admission gate. Program composition,
qualified handler activation, benchmark UI and measured profile persistence must
be connected and separately verified before claiming an operator-usable feature. No model loads, hardware benchmarks, hosted-provider
requests or installed transitions were performed for this source handoff.
