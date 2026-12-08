# Service workflows: implemented SDK



The implemented extension is `pegasus.cerebral.workflow/1`, in `Cerebral.Contracts`. It adds persistent workflows to the existing service-plugin API without changing `IServicePlugin`. The larger rebuild contract also includes planned interfaces. Current source implements native Work forms, the agent-harness bridge and package activation through their separate facets; see [HARNESS.md](HARNESS.md), [WORKFLOW-DESKTOP-ADAPTER.md](WORKFLOW-DESKTOP-ADAPTER.md) and [EXTENSIONS.md](EXTENSIONS.md). Availability, exact versions and limits must be checked against the selected host's registered catalog and accepted execution binding. Older checkpoint descriptions below remain historical evidence. Source, compilation and deterministic fixtures do not establish live model, remote execution, rendered UI or runtime-adoption acceptance.



## Register a module



A trusted native service plugin can implement both `IServicePlugin` and `IWorkflowModule`. Supply a stable dotted module ID, versioned workflow definitions and command handlers. Each contribution ID starts with `module-id:`, such as `example.review:review` and `example.review:measure`. The [review package](../examples/Cerebral.ReviewPlugin/README.md) is a buildable example with its exact manifest.



The loader shares the host's Core and Contracts assemblies, validates the whole candidate before publication, rejects duplicate/reserved contribution names, and freezes descriptors. A plugin cannot replace built-in tools or `sdk.*`, `jobs.workflow.*`, `mcp.*`, and `shared.*` host routes. Native DLLs are trusted process code; grants constrain host-mediated operations and are not a malicious-code sandbox. Disposal initiates collectible load-context unloading; replacing a DLL may require a process restart.



Cross the host boundary with shared Contracts types or `JsonElement`. Do not put plugin-private CLR types into long-lived host serializer caches: that can pin a collectible assembly after disposal. Build plugin-specific JSON with plugin-owned serialization options or parse bounded schema literals. Release subscriptions, tasks and host references during disposal; unloading is still best effort.



Installed package root: `Program/Plugins/Service`, shared by the grouped Worker and Desktop application runtimes, with one subfolder per package. Mutable plug-in state stays under the configured ProgramData roots. For isolated local development, launch Worker with `--local-run --data <absolute-test-data> --service-plugins <absolute-package-root> --url http://127.0.0.1:<port>`. The explicit package-root option is rejected outside local-run mode. Never point disposable tests at installed user data.



### Package dependencies and versions



Service manifests may declare up to 32 unique dependencies by stable package ID. Existing manifests without `dependencies` remain valid. Each dependency requires either `exactVersion`, or a range using `minimumVersion` (inclusive), `maximumVersionExclusive` (exclusive), or both. Combining exact and range fields, omitting a constraint, duplicate IDs, unknown manifest fields, and empty/reversed ranges fail admission. An optional dependency uses `optional: true`.



```json

"dependencies": [

  { "id": "example.reference", "minimumVersion": "1.2.0", "maximumVersionExclusive": "2.0.0" },

  { "id": "example.images", "exactVersion": "1.0.0-beta.2", "optional": true }

]

```



Package versions and constraints use bounded SemVer: three unsigned 32-bit numeric components, no leading zeroes, optional dot-separated prerelease/build identifiers, and at most 100 ASCII characters. Numeric prerelease identifiers compare numerically; releases sort after prereleases. Build metadata does not affect range precedence. Exact versions match the complete case-sensitive string, including build metadata. The existing `1.0.0` manifests need no conversion; older two- or four-component .NET-style versions must become three-component SemVer. A range intentionally includes any prerelease whose precedence falls inside it; there is no implicit prerelease exclusion or major-version inference.



The service inspects every manifest before executing plugin code, resolves the installed graph, and initializes dependencies before consumers in deterministic order. Missing/incompatible required dependencies, dependency initialization failures, and cycles block affected packages and required dependents while unrelated packages remain available. Compatible installed optional dependencies also participate in ordering and cycle detection. Missing, incompatible, or failed optional dependencies let a consumer load with explicit unavailable bindings; their features must remain disabled. The loader does not download or substitute packages.



`ServicePluginRuntime.PackageBindings` exposes immutable package ID/version/load status and dependency ID, constraint, exact resolved version, availability and reason. `IServicePluginHost.Dependencies` supplies the same resolved dependency bindings to the plugin during initialization. These records contain only shared Core types and can be saved with workflow snapshots. They describe the admitted graph; package version changes are not silently accepted as an equivalent workflow environment. Package update/disable/install orchestration remains a separate lifecycle surface and must check dependent packages and active work before replacement.



Worker now captures the definition package and its available transitive dependencies in each accepted workflow's host-owned settings snapshot. Each parent's unavailable optional bindings are also retained. Before advancing, dispatching a prepared command or reconciling an uncertain effect, it checks the exact saved package versions and dependency bindings. A changed graph waits with an actionable reason, even when an upgraded dependency would satisfy the original version range. Unrelated package updates and changed diagnostic wording do not block the run. A command from a package outside the accepted graph is unavailable to that run. Identical submission retries retain the original snapshot; they never rebind accepted work to current versions. Restoring accepted versions permits explicit continuation. Existing work without a package binding requires a new accepted run.



The dependency graph establishes package compatibility, not a cross-package CLR reference graph. Bundle each private managed/native dependency in its own package and communicate through the shared host contracts. Only the shared Core/Contracts SDK and framework assemblies retain host identity; missing private managed assemblies must not bind accidentally to another host assembly. Resolved assembly paths cannot leave the package or traverse linked entries. Dispose runs in reverse load order so consumers release their resources before dependencies. Collectible unloading is cooperative and does not promise that an arbitrary plugin has released a file lock.



## Workflow and command contract



`IWorkflowDefinition.Descriptor` declares exact ID/version, description, input schema and required capabilities. `Advance(WorkflowRun)` is pure: inspect the saved state and signal; return a `WorkflowStep` containing replacement state and one action:



- `AskWorkflowQuestions`: 1â€“16 separately identified fields, with optional exact choice values and required flags.

- `InvokeWorkflowCommand`: exact registered command ID/version and structured arguments.

- `CompleteWorkflow`: result plus explicit success/error. An unsuccessful operation must not be reported as completed success.



Signals are `Start`, `Answers` (a flat field-ID-to-answer object), and `EffectResult` (serialized `WorkflowCommandResult`). Persist continuation in `WorkflowRun.State`; do not rely on a retained object, thread, window or plugin field. State, input, arguments and result JSON each have a 128 KiB bound; a saved run has a 1 MiB bound. Step limits are 1â€“256, default 64. Large source content needs a resource reference in later attachment integration rather than increasing these bounds.



`IWorkflowCommandHandler` declares exact input/output schemas, capability requirements, timeout and replay policy. `ExecuteAsync` receives a host-owned submission snapshot, stable effect ID and arguments. Return `Succeeded`, `Failed`, `Cancelled` or `Unknown`, useful bounded data, an error where applicable and the original provider receipt ID when there is one. The effect intent and dispatch state are committed before invocation. A normal return from a wrapper does not prove a downstream application succeeded.



`ReconcileAsync` inspects the already accepted effect; it must not submit it again. An idempotent declaration does not enable blind replay after a crash. Uncertain effects wait for explicit reconciliation, then the scheduler consumes the verified result. The example's text measurement can recompute its exact result because that command performs no external effect.



The schema validator implements an explicit subset: primitive `type`, object `properties`/`required`/boolean `additionalProperties`, `enum`, numeric minimum/maximum, string length, array items/count, descriptive title/description/default, and bounded `oneOf` (1–8 alternatives, exactly one match). Schema size/nesting/node count and evaluation work are bounded. Unsupported keywords or ambiguous duplicate properties fail registration/admission. This is not a general JSON Schema engine. Transport discovery schemas describe their own command boundary and may use broader standard JSON Schema notation.



## Commands and ownership



Use the existing Worker command transport with `operation` and an object `arguments`. `sdk.discover` returns concise IDs, versions and descriptions of registered workflows, effects and transport operations. `sdk.describe` takes an exact ID and supplies its full schema on demand. Discovery is filtered by caller grants; execution checks grants again. Do not invent operations from a planned contract.



| Operation | Input and behavior |

|---|---|

| `jobs.workflow.submit` | Stable `requestId`, `conversationId`, `profileId`, exact `definitionId`/`definitionVersion`, `userText`, optional `assignmentText`, `input`, optional `stepLimit`. Returns accepted saved run. |

| `jobs.workflow.get` | `id`; query this after reconnect before submitting again. |
| `conversations.recent` | Owner-only compact ordinary Chat summaries, `limit` (1-200), optional `beforeRow` and `snapshotRow`. One row per conversation, without full context hydration. |
| `conversations.get` | Owner-only exact `id` lookup returning the ordinary Chat summary and latest run. See [CONVERSATION.md](CONVERSATION.md). |

| `jobs.workflow.active-summaries` | Owner-only unfinished workflow summaries: optional `limit` (1–200, default 40) and `afterRow` (default 0). Returns `runs` and `nextAfterRow`. SQL projects small display fields without hydrating private assignments, model contexts or effects. Statuses remain live between pages. |
| `queue.active-summaries` | Owner-only unfinished previous-generation job summaries, same bounds/cursor convention. Returns `jobs` and `nextAfterRow`; titles use visible input or saved conversation title, never private backend prompts. `updatedAt` is null because old jobs have no corresponding field. |
| `jobs.workflow.active` | Owner-only active page, optional `limit` (1â€“200) and `afterRow` (default 0). Returns `runs` and `nextAfterRow`, bounded to 4 MiB; active states can change between pages. |

| `jobs.workflow.receipt` | `runId`, `effectId`, optional UTF-8 `offset`, `limit` (4-16384, default 4096), and `expectedRevision`. Returns an exact same-run result fragment with actual outcome and next-page offset; unknown results require a revision on later pages. |
| `jobs.workflow.events` | `id`, optional `afterSequence`, `snapshotSequence`, `limit` (1â€“200). Returns bounded forward events, stable snapshot and continuation. |

| `jobs.workflow.events.previous` | `id`, optional `beforeSequence`, `snapshotSequence`, `limit` (1â€“200). Starts with the latest events, returns them chronologically and supplies `nextBeforeSequence` to read older history. Reuse the same snapshot. Both count and bytes bound each page; earlier history is not materialized first. |

| `jobs.workflow.answer` | Owner-only `requestId`, `runId`, `questionSetId`, `expectedQuestionRevision`, `answers`. Partial answers retain remaining required fields. |

| `jobs.workflow.cancel` | `id`; persists stop intent before signalling the live handler. |

| `jobs.workflow.resume` | `id`, `expectedRevision`; queues resumable held work, never starts a second execution loop. |

| `jobs.workflow.reconcile` | `id`; inspects an uncertain effect within the scheduler's shared capacity and per-run exclusion. |



The host supplies caller identity and captures selected profile settings without connection credentials. Agents can submit/read/control their own runs; even an agent with administration cannot impersonate the owner answering a question. Saved and current capabilities must both permit execution. Restoring a missing module/grant requires explicit resume. A local profile is required for this initial route. Existing legacy conversations cannot be rebound silently to the new engine.



Exact request retries use their original host snapshot and caller identity before checking new queue capacity. Changed reuse conflicts. Exact answer retries return their saved answer receipt even after the run advances; query the run for current state. An answer receipt is not permission to run its continuation a second time. Question revisions reject stale/foreign answers. The service stream publishes small wake-up notifications; the database is authoritative.



## Persistence, display and cancellation



The new `engine.db` is created in the selected service data directory, separate from legacy `cerebral.db` during the staged port. New workflows are not mirrored into legacy jobs. Their state, effects, answers and events commit together. Existing schema-1 event stores upgrade additively to schema 2; incompatible identities/versions are rejected. The eventual port will retire duplicate legacy ownership, not replicate the stores.



Visible user text and hidden internal assignment are separate events. The assignment has required model inclusion and hidden human visibility. Hiding an event from the transcript never removes it from model context. The host generation bridge now passes both exact accepted texts alongside frozen guidance and the harness's bounded working evidence. The rebuilt Programming route now uses the [budgeted context assembler and compaction effects](CONTEXT.md); generic retrieval providers and the rebuilt desktop context controls remain pending. Preserving events alone is not a claim of model execution.



The existing hosted JobScheduler owns both routes, one shared concurrency limit and one queue capacity. Questions and other held work release execution slots. A dispatched handler keeps its slot until it actually returns, including after timeout/cancellation; an in-process cancellation token cannot forcibly stop arbitrary plugin code. User cancellation records the request and prevents later steps. Host shutdown preserves queued work or resumable/uncertain state without falsely claiming a user cancelled it. Restart requeues undispatched intents and holds dispatched effects for reconciliation.



The MCP stdio adapter interrupts its owned transport on cancellation so a silent Windows pipe cannot hold that slot indefinitely. An interrupted connection cannot be reused. This confirms transport cleanup, not cancellation of an independently owned Cortex job: a dispatched tool keeps its known request ID and an unknown outcome until reconciled. A pre-dispatch cancellation is distinct.



The opt-in `--programming-workflow-live` and `--programming-compaction-live` acceptance host must be launched directly in the hidden signed-in user session. Its internal file/build calls exercise installed PAO. Do not wrap the acceptance host in a PAO `run`: that outer mutation occupies the same single-owner queue needed by its inner build. This is a test-launch requirement, not a product authorization bypass or permission to replay an uncertain operation. The fixture has a 260-second execution deadline followed by bounded provider cleanup. The compaction variant requires measured checkpoints followed by real normal generation; finishing without a checkpoint is not a compaction pass.



Active budgets belong to the host submission and store, not model-authored state. The effective step limit is the lower of the requested and profile limits. Before an external effect, the store durably reserves the remaining allowed execution time; confirmed returns replace the reservation with measured elapsed time. Unknown/interrupted effects retain conservative reservations. Confirmed failed launches consume the persisted attempt count once. Restart, ordinary resume and receipt reconciliation cannot reset those counters. Synchronous native plugin code is cooperative and is not a sandbox; the host retains its scheduler slot until it returns.



## Focused verification entrypoints

### Canonical Programming regressions

The normal Worker test runner exposes `--programming-regression-only` for the Programming policy, staged-policy and Library suites. The normal default runner also includes the staged suite; the existing harness and Library entrypoints include the new completion/current-build and storage-failure/progress cases. These are deterministic workflow fixtures and disposable local SQLite/filesystem checks, not model or application acceptance.

`tests/Cerebral.ProgrammingPlugin.Tests` is the normal Windows panel test project and is registered in the solution. It links the canonical panel and shared workflow identity, obtains product fixtures through normal project references, and runs target-scope, compiled-identity and fake-host preparation/cancellation/lifetime/error checks. Controlled verification may instead supply exact `ProgrammingDesktopSdkPath`, `ProgrammingServiceArtifactPath` and `ProgrammingPanelArtifactPath` properties to avoid rebuilding protected dependencies. Its preparation callbacks do not dispatch a real workflow; rendered dialogs and post-dispatch Unknown/ACK/draft-clearing acceptance remain separate.

### Incremental artifact work and correction windows

The conversation source now frames large assignments as saved units rather than one large final
response. Each unit should have requirements, dependencies, an exact artifact reference/revision,
the receipt for its actual effect, and a next unfinished unit. Keep the original assignment and these
references through compaction; retrieve only evidence needed for the current unit. Context capacity
changes the size of a unit and the frequency of checkpoints, not the requested final scope. Existing
Books chapter workflows, Programming work items, bounded generation sinks, file revision checks,
and durable effect receipts provide parts of this behavior. This framing does not itself introduce
a generic artifact-unit API or prove that a real model can complete an arbitrary large assignment.

Review saved units in a separate bounded context against their requirements. The result can be a
short accept/revise/next decision carrying exact evidence references. A reviewer does not repeat the
writer's mutation, turn a proposed check into an executed check, or require the whole artifact in one
context. Combining several review jobs is deferred.

General model action failures use a retained, bounded correction ledger in the new conversation
source. The same unresolved failure receives two correction attempts. A different failure or changed
measured generation capacity can receive another attempt, with a backstop of eight corrections
before a complete action. Revisiting an earlier failure does not erase its counter. JSON byte offsets
and changing input-token counts alone do not establish progress. A complete action resets this
general window only after semantic admission; rejected proposals and compaction preserve it.
The separate admission, replay, duplicate-read, package, and completion guards
retain their existing limits. Old in-flight windows without a ledger preserve spent corrections.
Workflow step and execution-time budgets still apply and are not replenished by compaction.

The deterministic conversation lane exercises six saved units across two compaction checkpoints,
changed-capacity recovery, repeated-format failures, alternating failure identities, the overall
backstop, and invalid or legacy retained state. Those fixtures use synthetic provider results and
receipts. Live model acceptance and service-plugin publication are separate checks; a Source host
rebuild alone must not silently replace a version-bound conversation package in retained work.

### Conversation policy package selection

The Worker composes exactly one conversation policy. An admitted native `pegasus.conversation`
package supplies the chat module and retains its version and immutable generation. When that native
selection is absent, the host supplies its built-in policy. A selected native package that fails to
load remains unavailable; substituting built-in code would misrepresent its retained identity.
The service API and chat definition version are independent of the package version.

Staging the first native replacement leaves the selected built-in policy and fresh admissions intact,
including after restart. The staged-only state records no filesystem selection for built-in code.
Activation waits for nonterminal durable pins to drain, then changes desired state; the executing
Worker continues reporting its observed policy until normal restart. Staged candidate removal also
requires pins to drain and preserves the built-in policy. Native lifecycle cannot deactivate or remove
the built-in policy itself. Host-only Source updates must preserve the embedded conversation binary
while retained work still pins it.

The focused `--conversation-module-selection-only` and `--conversation-builtin-lifecycle-only`
lanes check selection and admission with deterministic fixtures. The separate opt-in
`--conversation-package-load-live <private-Worker-DLL> <candidate-service-plugin.json> <new-evidence-path>`
lane starts four isolated real Worker processes and uses native named pipes to exercise built-in
staging, staged-only restart, native activation and generation restoration. It loads no inference
model and does not access owner data or Cortex. Model-quality acceptance remains separate.



Build/run `tests/Cerebral.Engine.Tests` for event, routing, SQLite and deterministic handler checks. Build `tests/Cerebral.Worker.Tests` and run `--workflow-worker-only` for dispatcher, admission, grants, scheduler and persistence checks, or `--workflow-live-only` for a real hidden Worker process, loopback HTTP, DLL-loaded review package, crash/restart, retries and clean stop. `--workflow-effects-only`, `--tool-effect-identity-only` and `--programming-harness-only` are deterministic bridge/receipt/policy lanes. The separate opt-in `--programming-workflow-live` exercises the installed model, installed user-mode Cortex PAO and native execution against an isolated broken .NET project. It retains failed-run evidence for diagnosis and cleans its exact successful fixture. Never run this hardware/provider lane implicitly with unit checks. These use temporary owned data. Deterministic text measurement does not prove GPU inference, image processing, speech, desktop layout or real Programming completion. Current pass/failure evidence belongs in [REBUILD.md](REBUILD.md).

The Books module exposes `pegasus.books:chapter.write` 1.2.0 on these same workflow/effect contracts. It resolves each exact SQL context binding through the shared context-provider effect immediately before draft, review or repair inference, then passes the host-normalized `ContextWindow` to generation without copying that context into the visible work package. It supports bounded transactional passage repairs followed by a fresh whole-chapter review, plus generic native plugin submission to Work. Its SQL/context/output contract and pending author and export seams are documented in [BOOKS-WORKFLOW.md](BOOKS-WORKFLOW.md). Run `--books-context-provider-only` for the focused provider-order, stale-binding and host-window checks, or `--books-workflow-only` for the full deterministic Books suite. `--books-workflow-live` is the separate opt-in local-model writing and review lane: it reports the actual outcome and passes only after complete review. A failed disposable fixture can be continued with `--books-workflow-live-continue <exact-retained-test-root>`; this reuses its planned chapter and audits instead of regenerating another book.

