# Serial plugin-feature workflows, version 1

This is the service-definition contract for proposing one host-admitted feature
command as the next durable workflow step. It supports pure serial sequencing:
emit a preparation request, let the Engine execute the actual registered command,
then consume its original typed receipt. It is not a nested CLR call or a second
executor. The selected CPU lanes passed at the tiers below after three fixture
corrections. That is not a full-suite, native runtime or complete-product pass.

Read this with [EXTENSIONS.md](EXTENSIONS.md), the existing
[plugin-feature envelope](../src/Cerebral.Contracts/Plugins/PluginFeatureContracts.cs),
and [host task-operation handoff](host-task-operation-v1.md). The last document
describes a separate host-owned initial operation. This serial foundation does
not turn a service definition into a Main/Coordinator or a human owner action.

## Public definition contract

The authoritative SDK types are in
[PluginFeatureWorkflowContract.cs](../src/Cerebral.Core/PluginFeatureWorkflowContract.cs):

```csharp
public interface IPluginFeatureWorkflowDefinitionV1 : IWorkflowDefinition
{
    WorkflowStep AdvanceFeatureResult(
        WorkflowRun originalSnapshot,
        PluginFeatureReceiptV1 originalReceipt);
}
```

`PluginFeatureWorkflowV1.Request(proposal)` validates and serializes the existing
`PluginFeatureProposalV1` and returns a
`PrepareWorkflowCommand` with preparation kind `cerebral.plugin-feature`, version
1. The definition places that action in its ordinary `WorkflowStep`, alongside
its bounded continuation state. It does not invoke the provider in `Advance`.
On an attributed confirmed result, the loaded wrapper calls
`AdvanceFeatureResult`; that pure method returns the next ordinary step, which
may prepare another feature or settle the workflow.

The service manifest must declare both exact host facets:
`plugin-feature-invocation/1` and `plugin-feature-workflow/1`. It must also declare
the exact feature requirement used by the proposal. These are compatibility and
discovery declarations, not grants. Required provider availability is checked
before initialization; optional absence does not supply a fallback or a provider.

The current adapter supports `ProviderRuntime="service"` and a declaration with
`TargetKind="workflow-command"`. The target must be the provider's own registered
command ID/version, with input/output schema hashes matching that handler. A
generic tool target, host target or arbitrary action bag is not admitted through
this serial route. Public proposal arguments still undergo the actual native
command's schema validation; no relay or facade command substitutes for it.

## Actual loaded source and authority

[ServicePluginRuntime](../src/Cerebral.Worker/ServicePluginRuntime.cs) inspects the
declared facets before loading, fingerprints the relevant package, and wraps the
actual opted-in definition. Its private source binding retains the real package
ID/version, generation, fingerprint, instance/lifetime and frozen definition
descriptor. A registered name or a caller-supplied JSON field cannot create this
binding. The wrapper preserves prepared-rejection support only when the actual
definition supplied that interface.

[WorkerPluginFeaturePreparation](../src/Cerebral.Worker/WorkerPluginFeaturePreparation.cs)
requires a live evaluation witness for the actual frozen definition instance.
That witness binds the original run snapshot/revision and exactly one emitted
step. It must match the final selected transition, including a transition
returned through the managed Engine decision path. Disposal invalidates inherited
scope copies; a copied ambient context is not a reusable preparation token.

The first product source is specifically a real Main-owned **worker**, admitted
by the normal Coordinator delegate route. The host checks its owned context,
profile/project/definition, `cerebral.coordination` service caller, real parent,
actual child relationship, and the owning built-in Main and Coordinator. New
admission refuses retired contexts, terminal/cancelled parent work and changed
ownership. A custom plugin root is not inferred to be Main or Coordinator.

The proposal's expected conversation must match that owning Main, and its chat
generation must match the source worker run. Its requirement must equal a
declared requirement on the actual loaded consumer. The origin scope is derived
by the host from the installation, consumer package and Main; it is not accepted
as plugin-authored authority.

The actual source definition and target must remain inside the accepted package
graph. Saved/current capabilities, inherited execution ceilings, path authority,
provider lifetime, registered schema and failed-attempt budgets are rechecked.
Declaring a feature does not expand package bindings, tool permissions or the
scope of an invocation. The normal Main/Coordinator tool ceilings are unchanged.

## Whole-step identity, acceptance and replay

The neutral request and identity rules are defined by
[WorkflowCommandPreparationContract](../src/Cerebral.Contracts/Workflows/WorkflowCommandPreparation.cs)
and [IWorkflowCommandPreparationHost](../src/Cerebral.Engine/Workflows/IWorkflowCommandPreparationHost.cs).

1. The Runtime freezes the complete original `WorkflowStep`: continuation state,
   preparation kind/version and request. It derives a source-decision digest
   binding the run ID, original base revision, definition ID/version and that
   frozen step. This identity is not a grant.
2. The actual loaded-source witness validates the proposal and permits an
   authorized original-intent lookup before resolving a new provider. The lookup
   uses the existing host intent index. A retained intent must match the original
   run, source base revision and whole-step digest; changed state or a later
   transition cannot borrow the old invocation by reusing its intent key.
3. Provider/current-source review runs outside the journal transaction. It
   resolves the actual registered command and retains consumer/provider lifetime
   leases with an immutable private admission stamp. Inside the transaction,
   matching is bounded and pure: no plugin callback, IPC, filesystem work,
   lifecycle lock or asynchronous provider query.
4. The existing Engine transaction commits the continuation state, real Prepared
   target effect, ToolCall, original host entry/index and pending marker together.
   The Engine converts only the proposed action to the admitted
   `InvokeWorkflowCommand`; it does not replace the definition's continuation
   state or dispatch a separate facade. A stale concurrent decision reloads or
   refuses instead of creating a second command.

The entry/receipt retain optional `SourceBaseRevision` and
`SourceDecisionSha256`. The full admission digest also binds the resolved
request/provenance. Preserve original proposal and receipt identities after a
lost reply; a new intent or today's provider is not a recovery strategy. Missing
or corrupt inspection evidence cannot establish non-acceptance or release an
uncertain invocation's capacity speculatively.

At the Runtime preparation boundary, unavailable admission, an invalid frozen
proposal or source witness, schema/package/capability mismatch and insufficient
headroom produce an actionable **Hold** before target acceptance. This does not
change the ordinary failure policy for exceptions thrown by definition code
itself. The host does not silently skip the operation, fabricate a result or run
an alternate provider. The ordinary Hold record is distinct from a committed
feature effect. A still-Prepared accepted command can later receive a positive
rejected-before-dispatch result through its exact refusal path.

## Execution and original typed continuation

[WorkflowRuntime](../src/Cerebral.Engine/Workflows/WorkflowRuntime.cs) drives the
existing executor and journal; [WorkflowStore.CommandPreparation](../src/Cerebral.Engine/Persistence/WorkflowStore.CommandPreparation.cs)
owns the atomic marker/index/settlement changes. The actual provider callback
must match the saved effect and held provider instance at dispatch. The local
provider-start witness is not proof of remote execution, cleanup or domain
success.

The command's stored `WorkflowCommandResult`, effect state and ordinary
`EffectResult` signal remain authoritative. The definition wrapper verifies their
exact state, error, provider receipt and data agree, then projects only that
original observation through the retained feature output schema. It passes the
resulting `PluginFeatureReceiptV1` to `AdvanceFeatureResult`. It does not rewrite
the native result JSON into an SDK envelope, substitute a current provider result
or treat transport admission as completion.

Normal Engine validation against the native command descriptor remains
authoritative: provider-reported success with absent or invalid native output
becomes Unknown and does not reach `AdvanceFeatureResult` as a confirmed success.
The tested `result-unusable` case instead has native-valid output of 33,000
characters, permitted by the native schema's 40,000-character bound but beyond
the SDK's 32 KiB usable-output limit; its native outcome remains Succeeded.

An already-confirmed native success with incomplete, truncated or output unusable
for the SDK schema/projection is `result-unusable` while retaining
`OriginalOutcome="succeeded"`. Null output has the SDK's explicit wrapper
semantics. No typed-data usability failure authorizes replay or changes the
original command outcome. Known failed, cancelled and rejected outcomes retain
their original attribution.

An Unknown effect retains its pending marker and original identity, holds the
workflow for recovery and does not call `AdvanceFeatureResult` as if it had a
confirmed result. Reconciliation requires the original held consumer/provider
instances and exact effect/arguments; cancellation does not authorize retargeting
or repeating the primary command.

Invocation cancellation is scoped to the matching prepared request/effect.
Before dispatch, an exact Prepared-state refusal proves rejected-before-dispatch
and queues its ordinary result continuation. After dispatch or Unknown, the
request flag and cancellation signal do not prove no effect or successful
cleanup. A request against an already known terminal outcome does not overwrite
it. Ordinary explicit whole-workflow cancellation remains a separate control;
this invocation API does not grant tree/global cancellation.

## Budgets, persistence and compatibility

Preparation charges one existing workflow step and reserves a step for the
ordinary result continuation; it does not replenish the run. The accepted command
maximum is capped by actual remaining time minus 60 seconds of continuation.
Dispatch rechecks remaining headroom and cannot exceed the retained cap. The
normal registered timeout, cancellation, measured elapsed accounting and
conservative Unknown reservation remain active, along with failed-attempt
budgets. Consumer/provider leases and bounded capacity are retained while the
original operation or cleanup is uncertain.

| Bound or representation | Contract |
| --- | --- |
| Preparation request | Object; at most 64 KiB UTF-8, depth 16, 4,096 nodes; duplicate properties, undefined values and invalid Unicode refuse. |
| Existing SDK proposal | At most 64 KiB wire; arguments and usable output each at most 32 KiB; schemas at most 16 KiB. The narrower SDK rules apply inside the preparation envelope. |
| Continuation state/run | Existing `WorkflowContract.MaximumStateBytes`, run/outcome headroom and effective step bounds; no new unbounded context or result store. |
| Original provenance | Product metadata at most 4 KiB with output schema removed; the retained schema has its separate SDK bound; complete provenance at most 20 KiB. |
| Pending execution cap | Positive milliseconds, at most 3,600,000; actual dispatch also obeys its smaller registered/remaining-budget cap. |
| Persistence | SQLite journal format 12 is selected by successful serial-command acceptance, using existing run, effect-result and host-intent storage. No second executor/ledger is created. |

`PendingPreparedCommand` and the new source-decision identity fields are
null-omitted for ordinary runs/entries/receipts. Ordinary submissions do not gain
a marker or an invocation from those optional fields. The public action uses the
`prepared-command` discriminator; it remains an untrusted proposal until the
registered host validates and commits it. This addition does not alter ordinary
Waiting-child host-command semantics or their saved barriers.

## Current evidence and remaining work

The [coherent source freeze, revision 2](../build/PluginFeatureBridge-20261201/serial-feature.source-freeze.r2.json)
records the earlier test-assembly cohort; source custody alone is not a pass. The
[Engine verification report](../build/PluginFeatureBridge-20261201/serial-feature.engine-verification.r1.json)
records the corrected Engine build and its selected SQLite results. The final
[serial CPU verification report](../build/PluginFeatureBridge-20261201/serial-feature.cpu-verification.r1.json)
binds every selected lane to its actual assembly: earlier selectors used the
revision-2 assembly, while the three corrected fixtures and serial rerun used
revision 3. All 128 affected source posthashes and 30 current artifact posthashes
matched; only the test DLL changed from the prior binary cohort and the other 29
were unchanged. Earlier failures remain failed and retained. There is no aggregate
unique-check count, native transport, complete-product or deployment claim. The
historical initial CPU report does not qualify this new graph.

| Result | Actual evidence tier |
| --- | --- |
| Corrected Engine build: exit 0, zero warnings/errors | Compilation of the corrected Engine test cohort. Earlier failures remain failed/retained. |
| Serial SQLite18; initial-operation31; Waiting host-command37 | Actual Engine registry/runtime/private SQLite with synthetic handlers/admission adapters. No Worker/provider/model/UI/installed proof. |
| Serial Worker PASS60 | Actual loaded packages, registered provider commands, managed Engine and private SQLite with controlled providers. No live provider/model/native-pipe claim. |
| Controlled initial PASS70 on the refactored shared/native-fixture source | Actual Worker/Conversation/Engine/private SQLite; controlled Cortex and scripted explicit human reply. This is not a native transport pass. |
| Corrected selected Worker/loader regressions | Portable-settings pass, scalar26, source-host15 and serial60 rerun passed after the three stale-fixture corrections. Earlier failing receipts remain historical failures; this is not the full Worker suite. |
| Corrected Worker build | Exit 0, 12 warnings, zero errors; complete output. Other lane build qualifications remain separate. |

The later [Runtime reconciliation correction report](../build/PluginFeatureBridge-20261201/runtime-reconciliation.verification.r1.json)
supplements the historical revision-2/revision-3 serial CPU cohort above. Both
`WorkflowRuntime.ReconcileAsync` and `WorkflowRuntime.ReconcileConfirmedAsync`
now omit the new receipt-lookup elapsed time from original-effect completion,
preserving the original Unknown execution charge and any retained overrun. The
Store's explicit trusted original-duration API and normal known-outcome measured
refund remain available; this correction does not separately bill all recovery
CPU or implement a new continuation ledger. Its focused CPU/private-SQLite and
controlled-provider checks passed: budget22, Store126 and Runtime35 (including
the trusted Store 37 ms case), serial18, initial31, Waiting37, newly built Worker60
and controlled initial70. The Engine build passed with one nullable test warning,
zero errors and 3.36 seconds elapsed. The Worker build exited zero, but its stdout
was truncated, so no total warning count or duration is claimed for that build.
All 129 affected source and 34 artifact posthashes matched. These are selected
checks, without a full-suite, native transport, live-model, Goal/Planning,
installed-system or deployment qualification.

The later [native initial-operation report](../build/PluginFeatureBridge-20261201/initial-operation.native-verification.r1.json)
records PASS26 on frozen revision-4 binaries: actual source apphosts, production
ToolDispatcher, authenticated local pipe and private Cortex SQLite, limited to
LIST. Two semantic task Execute attempts completed through genuine Main/owned
Coordinator/leaf linkage; this is not a wire-message count. Cancellation refused
the exact still-Prepared third leaf without an additional task dispatch. The
consumer exited zero in 2.564 seconds; normal provider stop/drain exited zero
with no active connections or forced termination. OwnerCaller supplies fixture
commitment: this does not prove real Desktop/plugin ingress, human selection,
rendering, model use, installed operation, native create/read or full
Goal/Planning behavior. It does not qualify the newer continuation design.

The focused Worker entry is
[ServiceFeaturePreparationChecks](../tests/Cerebral.Worker.Tests/ServiceFeaturePreparationChecks.cs),
selected by `--service-feature-preparation-only <absolute-owned-scratch-parent>`.
The neutral fixture is
[WorkflowPreparedFeatureCommandTests](../tests/Cerebral.Engine.Tests/WorkflowPreparedFeatureCommandTests.cs),
selected by `--prepared-feature-command-only`. Test-only and controlled results
are not installed capability advertisements.

This version is **pure serial definition sequencing**. Already Running nested
CLR awaits, general nested/reentrant feature calls, Yield/Resume-style
continuations, broader service-tool/host targets, third-party initial editions,
retained-preparation handover and durable original-proposal recovery remain
unsupported/open. Full Goal→Planning composition and actual Planning domain
plugins are not supplied by this foundation. Native coverage is limited to the
separate LIST fixture above; these checks provide no real model, shown UI,
installed-system or deployment qualification. Fresh native service entry,
canonical proposal recovery and prepared handover remain unqualified by that run.
