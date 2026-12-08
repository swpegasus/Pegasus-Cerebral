# Custom agent harnesses

The implemented `IAgentHarness` seam is a pure policy adapter to the [durable workflow runner](WORKFLOWS.md). It has no scheduler, model client, tool dispatcher or separate persistence system. Worker supplies the model/tool handlers and admits package harness exports. Discover installed contributions rather than assuming source changes are deployed. Actual verification is recorded in [REBUILD.md](REBUILD.md). The [owned task workflow guide](TASK-WORKFLOW.md) describes the shared native/owner coordination and progress interface.

## Public contract

- `Cerebral.Contracts.Agents.IAgentHarness` exposes `AgentHarnessDescriptor Descriptor` and `WorkflowStep Advance(AgentHarnessSnapshot snapshot)`.
- A plugin optionally implements `IAgentHarnessModule`, exposing a read-only `Harnesses` list. Harness implementations and exports reference Contracts only; the host owns engine adaptation.
- The descriptor contains the package-owned `Id`, exact `Version`, description, workflow input schema and required capabilities. Use the same `package.id:local-name` rules and supported schema subset as ordinary workflows.
- `AgentHarnessSnapshot` detaches the accepted `WorkflowRun`, including its submission, continuation state, prior signal/effect, questions and result. JSON values, nested question collections and host-owned failure dictionaries are frozen copies. `Steps`/`RemainingSteps`, `EffectiveStepLimit`, `ActiveMilliseconds`/`RemainingActiveMilliseconds`, `FailureLimits` and `FailedEffects` expose the persisted workflow budgets. The effective step limit is the lower of the request and captured host policy, while the original request remains available. Active time includes the host's conservative reservations for uncertain/interrupted effects; it is not a tokenizer measurement. A harness cannot reset these budgets by returning different continuation state.
- `Cerebral.Engine.Workflows.AgentWorkflowDefinition` wraps one harness as `IWorkflowDefinition` in the host. The resulting definitions join the package's ordinary `IWorkflowModule.Workflows` collection before registry admission. The harness ID/version become the workflow definition ID/version, so the accepted run pins the implementation it will resume.

The adapter freezes the descriptor, rejects mismatched or non-runnable snapshots, validates accepted input and bounded continuation state, and detaches returned action data. Normal `WorkflowRegistry` admission still validates contribution identity/version/capabilities, and `WorkflowStore` remains the transaction owner. The adapter creates no effect and grants no authority.

## One step at a time

`Advance` returns existing `WorkflowStep(State, Next)` and the existing actions:

| Action | Meaning |
|---|---|
| `InvokeWorkflowCommand` | Request one registered, versioned command. The runner records intent and dispatch before calling its handler. |
| `AskWorkflowQuestions` | Persist separately identified questions and wait for committed answers. |
| `CompleteWorkflow` | Request successful or failed completion with its bounded result. A domain workflow still needs real evidence for any claimed external work. |

Evaluate only the supplied values. Never perform I/O, open a domain database, call a model/tool, mutate shared service state, start background work, or wait for user input inside `Advance`. It may be evaluated again before its transition commits. Native harness implementations are trusted code; the interface is not an execution sandbox and cannot forcibly interrupt noncooperative synchronous code.

Host command IDs `cerebral.host:generate`, `cerebral.host:tool`, `cerebral.host:compact` and `cerebral.host:receipt`, version 1, belong to the reserved `cerebral.host` package, version `1.1.0`. Worker registers these through `WorkerWorkflowEffects` and pins that package in accepted workflows. Discover the actual registered descriptors before using a host command. Do not create a private model/tool loop to compensate for an unavailable handler. Executable attempt limits use the host-owned `cerebral.host:launch` failure budget; recognized development commands retain their existing exemption, while `dotnet run` and application launches consume failed-attempt allowance.

`cerebral.host:generate` takes `messages` plus optional `responseLimit`, `responseSharePercent`, `responseSchema`, selected `toolNames` and a versioned `context`. The host orders frozen shared/role/profile guidance and leading harness policy first, then exact accepted user/hidden assignment text, then chronological harness history. The latest tool result or repair feedback therefore stays last; the original request is not replayed as a new final instruction every step. The host supplies the accepted/current permitted catalog, binds the admitted model and intersects current limits. The result contains `generation`, `prepared`, elapsed/first-token milliseconds and `outputOmitted`. `Length` preserves a successful inference receipt with partial text, but a harness must not parse it as a completed action. `Unknown` holds the workflow for inspection. Oversized text is explicitly omitted while finish/usage metadata remains. Current generation supports text and, through the host-scoped resource adapter, admitted UTF-8 files and native PNG/JPEG inputs with a compatible loaded model/projector. Accepted content is immutable and independent of its display projection. Unsupported media/runtime combinations are rejected explicitly. Private reasoning and native audio remain separate capabilities.

`cerebral.host:tool` takes a semantic `name`, object `arguments`, and optional `workingDirectory`. Its result contains tool name, bounded content, truncation status, provider evidence and any required follow-up indication. Dispatch intersects admitted/current capabilities, tools and roots and rejects changed routing/catalog bindings. Accepted full access remains subject to current availability and the dispatcher's tool/capability policy; later activation cannot promote an already accepted scoped run. The host supplies the effect identity; model arguments cannot replace it. Reconciliation uses the existing effect's exact provider evidence and never resubmits the mutation. A missing provider receipt or unsupported lookup stays uncertain.

On a subsequent call, inspect `Signal.Kind` and the saved phase in `State`. `Answers` carries the committed field-value object; `EffectResult` carries the serialized `WorkflowCommandResult`. Interpret the actual effect state and provider evidence. A successful model call alone does not prove a build, edit or application launch succeeded. Persist compact continuation/evidence references, not an ever-growing transcript in `State`.

Cancellation, version/grant checks, command timeout, step admission, unknown-effect reconciliation and restart all use the existing workflow path. A cancelled run never invokes the harness. Unknown dispatched effects remain held for reconciliation rather than being regenerated as a fresh command. UI visibility does not change the accepted assignment available in `Submission.AssignmentText`.

Host context preparation and the separate `cerebral.host:compact` effect are documented in [Context windows and continuation](CONTEXT.md). The current settings snapshot is version 2 and freezes the compactor binding without carrying its tools or root grants.

## Historical initial Programming consumer

This section records the initial package and policy checkpoint. Current package and definition versions come from the selected service's registered catalog and execution binding; a source candidate or a compiled fixture does not establish runtime adoption.

Package `pegasus.programming` version `1.4.0` at that checkpoint exported `pegasus.programming:develop`
definition version `1.3.0`. Its input names an absolute `rootPath`, relative
`projectFile`, optional selected semantic tools, required checks (default
`build`, `run`) and `configuration` (`Debug` or `Release`, default `Release`).
Solutions use build/test; run requires a `.csproj`. The first policy supports
.NET/C# and bounded file operations plus registered `dotnet` build/test/run.
Other languages and custom verification adapters are later work.

An optional relative `presentManifest` enables the desktop-plugin completion
tail. After all configured checks pass, the harness calls `plugin.verify` on
the exact accepted root and then calls `plugin.present` once with that exact
built `desktop-plugin.json`. A source mutation invalidates the build and plugin
verification receipts. Successful presentation means queued for signed-in
owner review; it is not installation, activation, rendering, or visual proof.

The model returns one schema-constrained tool, done or blocked action. Only
complete `Stop` generations can dispatch it. After source-reading evidence and
a done action, the plugin deterministically executes missing required checks in
build/test/run order. It reuses current matching configuration receipts. A run
uses `--no-build` only when a successful matching build has been recorded since
the latest mutation; a run-only assignment otherwise allows `dotnet run` to
build. No additional inference roundtrip is required to choose the next check.
A blocked action never forces execution of those checks.

Automatic and model-requested checks use the same validated `process.run`
arguments and `cerebral.host:tool` effect. Supported named options may appear
before or after the project path. An omitted project is filled from accepted
`projectFile`; a single positional `run` project is converted to `--project` only
when it matches that exact file. Foreign or multiple projects, trailing application
arguments, unknown options and a different working root remain rejected. The
harness canonicalizes argv without changing other fields. Host schema validation, current grants, accepted
bindings, cancellation, timeouts and failed-launch budgets remain in force.
Failed or unproved checks return actual receipts to the model for repair.
Three automatic verification cycles bound repeated completion attempts, while
two separate format/source-evidence corrections bound malformed actions and
unsupported claims. Unknown effects are never replayed by the harness.

Completion requires current exit-zero receipts for the exact project and
accepted configuration. Edits invalidate checks; `editCount` counts confirmed
source writes, not attempted writes. The model's draft summary and generation
receipt ID remain in saved state; the final summary describes verified checks
and does not adopt invented application output. Full outcomes remain in their
durable effect receipts. Test checks additionally require positive execution
counts and zero failures in supported English VSTest `Passed!` console output.
Native `stdout` and PAO `data.out` are recognized. Unknown formats, zero tests,
timeouts and truncation flags leave the test requirement unmet.

The generation request separates required policy/progress anchors (`messages`)
from a versioned `ContextWindow`. Latest tool evidence and the current repair
diagnostic are Required; older projections are Reducible. Confirmed immutable
effect IDs provide stable source IDs and exact-read handles. Large content is
projected into explicitly labeled excerpts of at most 8 KiB of serialized text;
operational outcome, error and provider evidence remain separately retained.
`Complete=false` prevents an excerpt from pretending to be the entire result.
Full original receipts remain in the engine database, independent of UI visibility.
Excerpted test output does not establish a complete test pass.

The model can request `{"action":"receipt","effectId":"...","offset":0}` to
retrieve a stored effect through `cerebral.host:receipt`. The host fixes scope to
the current run; the harness fixes page size to 4096 bytes. Confirmed
Succeeded/Failed/Cancelled receipts omit `expectedRevision` because their content
is immutable; Unknown receipts require the first page's `runRevision` for later
pages so reconciliation cannot mix versions. Pages are reference
data, never new source-read/check credits or a replay of the original command.
They do not demote the latest actual failure. Repeating a page or requesting more
than eight pages without another tool outcome consumes the existing bounded
correction allowance. Original commands and outputs stay durable in the database.

A typed `NeedsCompaction` result requests `cerebral.host:compact` with the same
required policy and exact source window. Reaching a 48 KiB active projection also
requests compaction proactively as a memory bound, not a token estimate. The
host owns frozen enable/settings and compactor selection. Required-only overflow
reports the fixed floor instead of repeatedly summarizing immutable instructions.

The harness validates a returned checkpoint with the Contracts-only
`ContextValidation.ValidateCandidate`: context/exclusion revisions, effect ID and
the exact union of prior coverage plus current reducible sources must match.
It additionally requires a smaller measured request fitting the actual target
model capacity. Only covered live projections are removed on adoption. Check
receipts, edit/repair/verification counters, current task and model draft stay
unchanged. The next action is ordinary generation, with no model roundtrip to
decide whether to resume. Adoption does not advance the source revision, so an
unchanged window cannot compact twice. New confirmed evidence advances it.

Failed, partial, cancelled, uncertain or mismatched compaction never replaces the
previous checkpoint or operational evidence. Original effect receipts remain
durable; this policy does not replay uncertain effects. State remains within the
shared 128 KiB workflow bound and the context contract's 128-source combined live
and covered manifest. Compaction permits bounded continuation, not unlimited runs.
Larger immutable current actions require smaller explicit writes/reads or more
accepted context. The full templated request is always checked separately with
the runtime's tokenizer; character/byte lengths do not stand in for token counts.

## Registration sketch

```csharp
// In the plugin class, alongside its existing module interfaces:
public IReadOnlyList<IAgentHarness> Harnesses { get; } = [new MyPackageHarness()];
```

The plugin class implements `IAgentHarnessModule`; it does not need an Engine reference. The service loader wraps each export in `AgentWorkflowDefinition` and admits it under the exporting package's identity along with ordinary workflows. Duplicate IDs, wrong owners and incompatible versions fail normal registry validation before any contribution from that package is published. Keep package identity distinct from host commands and declare dependencies through the host's actual package contract. Installed older packages do not acquire exports merely because this source exists.

`tests/Cerebral.Engine.Tests/AgentHarnessTests.cs` exercises a custom policy issuing a deterministic model command and tool command, durable questions and continuation after reopening SQLite, descriptor/snapshot lifetime isolation, cancelled-run suppression and oversized-state rejection. These are deterministic fixture/local SQLite tests, not real inference, PAO, UI or end-to-end evidence. Run them through the Engine test entry point after it is wired by the integration owner.

## Additive staged repair source contract

Source package `pegasus.programming` 1.6.0 additionally exports
`pegasus.programming:staged-repair` version `1.0.0`. The parameterless legacy
`develop/1.3.20` descriptor and execution policy remain unchanged. This is a
source contribution; discovery and package admission must confirm an installed
edition before use. Main selection, caller qualification and runtime adoption
are separate work.

The staged input is closed and bounded to 16 KiB. It requires `rootPath`,
`projectFile`, `configuration`, `requiredInputs`, `build`, `baseline`, `check`,
and `requireSourceChange`. Optional `verifyAfterEdit` is a boolean, defaulting to
false when omitted. No Main-specific carrier fields are admitted.

- `requiredInputs`: one to eight distinct relative source/project paths, each
  with its initial `sha256` and `mutable` flag. The accepted project must be
  immutable. Whole-file stage reads require at most 1,000 lines, at most 4 KiB
  of decoded UTF-8 source and a complete active source projection.
- `build`: separate `arguments` beginning with `build` and the exact project,
  the explicit accepted configuration, and `timeoutSeconds` (1..120).
  Supported additional switches are bounded verbosity, `--nologo`,
  `--disable-build-servers`, `--no-restore`, and `-m:1`. Arbitrary MSBuild
  properties, targets and commands are rejected.
- `baseline.build` and optional `baseline.check`: expected `exitCode`,
  optionally paired exact `stdout`/`stderr` strings, or a failed-build
  `compilerDiagnostic` containing C# `code`, literal `identifier`, declared
  relative source `path` and `line`. Ordinary exit-zero baselines are valid.
  Nonzero expectations require exact streams or the explicit diagnostic.
  A baseline check requires a passing baseline build.
- `check`: one exact relative `assemblyPath` below `bin/<configuration>`,
  `timeoutSeconds` (1..120), and exact successful `stdout`/`stderr`.
  Version 1 checks the configured DLL through registered `dotnet`; it does not
  infer artifact identity from the project or add an arbitrary execution plan.
  Expected streams are limited to 4 KiB each and retain their exact newlines.
- `requireSourceChange`: when true, a complete changed-byte mutation receipt
  is required. When false, no-change work still needs fresh final verification.
- `verifyAfterEdit`: when true, exactly one declared input must be mutable. Each
  complete changed-byte mutation receipt immediately begins the existing fresh
  input/build/check sequence, without an intervening model action or `done`.
  Multi-file repairs retain their explicit `done` batch boundary. Omitted and
  explicit false values preserve the prior serialized contract hash; opting in
  changes that hash. The descriptor input schema changes to admit the option.

The pure harness uses the existing host effects and persists its entire
continuation in `WorkflowStep.State`. It reads all declared inputs, executes
the expected baseline, rechecks declared hashes, allows bounded model repair,
reads current inputs, builds, rechecks hashes, checks the configured DLL,
rechecks hashes again, and finalizes. A current build/check failure returns its
real result for repair within the existing three-cycle and host budgets.
After an actual failed final build/check, that same proved source generation and
manifest cannot be retried. Repeated `done` requests use the existing bounded
model-correction allowance without dispatching verification commands or spending
another verification cycle. Reads, identical edits and owner steering do not
unlock a retry, even if the invalidation epoch changes. A new complete
changed-byte mutation receipt permits a fresh attempt within the same budgets.
Matched expected baseline failures do not activate this final-verification guard.
Unsupported, partial, mismatched or unexpected baseline evidence stops before
repair. Stage-owned validation reads do not remove the model's repeated-read
advisory or turn historical read markers into present source bodies.

Current evidence is invalidated before attempted mutation. Only the existing
mutation-proof reader can advance proved source generation; skipped, identical
or unproved mutations cannot earn change credit. An unproved attempted mutation
stops with invalidated checks. Declared hash drift stops verification. Current
build/check proof binds manifest hash, invalidation epoch, exact command and
effect; the final check also names its successful current build effect.
Historical baseline references keep their original source generation and never
substitute for a final build.

Expected compiler baseline failures remain failed effects. A baseline check
passes its configured expected exit to the host; an explicitly expected nonzero
exit can therefore be accepted without becoming a launch failure. Final checks
retain their default-zero outcome semantics. Cancellation and Unknown retain
the existing engine hold and
reconciliation path; the harness never replays mutations or resets host budgets.
Compaction preserves stage references without recreating absent source bodies.
Later owner direction keeps the frozen input contract and cannot manufacture
source progress or reuse final passes.

The resulting evidence covers declared file hashes and exact child-process
outcomes observed sequentially. It is not an atomic snapshot of all MSBuild
inputs, output artifacts, dependencies or environment, and does not prove
visual, application, installation or deployment behavior.
