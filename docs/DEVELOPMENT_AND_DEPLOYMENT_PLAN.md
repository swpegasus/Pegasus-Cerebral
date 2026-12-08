# Deployment and development work

This is the current engineering work list. A requirement, draft or source change
here is not a claim that it is installed or qualified on a new computer.

## Current status (November 30, 2026)

- The fixed ordinary compiler fixtures passed 140 Main and 141 standalone Worker
  checks. Each compiled a guard, generic NSIS inner and native outer with an
  inert verifier; the fixture hosts exited naturally. No generated installer
  image was executed. See the [Main](../build/PrepackagedComponents-01a12d3c/native-main-qualification.json)
  and [Worker](../build/PrepackagedComponents-01a12d3c/native-worker-qualification.json)
  qualification records. These are compiler fixture results, not release or
  installation evidence.
- The obsolete NSIS discovery and compilation tail was removed from the publish
  path in `scripts/build.ps1`; its early `-Installer` refusal remains. The edited
  script passed PowerShell syntax parsing with zero errors. See the
  [source-change record](../build/PrepackagedComponents-01a12d3c/build-ps1-legacy-tail.source-freeze.json).
- [Controlled workflow verification](../build/ParallelWorkflows-01a12d3c/verification.json)
  is complete at its recorded build and fixture tier. The combined product and
  deployment goal remains open. Production installer admission, native loading,
  signing and trust, installation, and fresh-machine acceptance remain unverified.

## Deployment and storage

- Keep the Cerebral core extraction/copy step separate from prerequisite and
  optional-component installation. Do not reinstall models, tools or runtimes
  merely to replace core program files.
- On a clean machine, offer the established installation defaults before opening
  persistent desktop state. Distinguish absent registration from malformed,
  inaccessible or conflicting registration. Establish and read back the intended
  roots and resident Worker enrollment through the admitted setup route.
- Build core hosts independently of optional plugins. Discover prepackaged
  `.CerebralPlugin` and `.CerebralFeature` components from a sibling `Plugins`
  inbox, and open selected archives in Configuration for explicit review. Update
  individual components without rebuilding the core installer. Books uses this
  same optional route; missing or unselected packages preserve installed plugins
  and data. See [Prepackaged install components](PREPACKAGED_COMPONENTS.md).
- Bootstrap a new machine without assuming that the Pegasus CA, PowerShell 7 or
  the desktop runtime is already installed. Keep the initial native executable,
  its embedded verifier and its runtime extraction under validated custody before
  using adjacent payload code. Verify the exact signed inventory against fixed
  product signing identities, offer an explicit Windows trust choice, and use
  normal UAC. Installer-only bootstrap admission is distinct from ordinary
  Windows-trusted code and from Development mode.
- Treat the signed elevated native outer as part of the installer trust boundary.
  Parent PID, start time, token and retained image-file checks are separate
  consistency and custody checks; a pathname or a parent-supplied file handle does
  not independently attest the running image. A malicious elevated administrator
  is outside this boundary. Keep package signatures, fixed product identities,
  protected staging, held files and the private inner-launch gate mandatory.
- Establish the inner installer's admitted public kit root before its first
  payload or helper read. Keep that source distinct from the private executable
  stage and the selected installation directory. A pipe name, environment value
  or caller-provided source path is not authority. Keep the source inventory held
  through the original child process's terminal outcome, including cancellation.
- Give the admitted inner process its own copies of the verified source and stage
  handles before allowing source use. A parent process crash must not release
  the child's file custody. Keep those copies through process exit, including
  plugin unload, and reject incomplete handoffs before installation work starts.
- In desktop mode, Main owns an ordinary signed-in-user Worker. Standalone or
  headless Workers retain their explicit service deployment. Do not create a
  service to make desktop startup work.
- Complete installer-selected model imports in the ordinary owner's
  Configuration. Show the retained choices and missing sources, reuse explicit
  metadata/licensing review, and pin the reviewed package digest at the Worker's
  held-stream import boundary. Import completion does not load a model or start
  inference. Keep confirmed and uncertain outcomes distinct; do not replay an
  uncertain import or clear the protected installer marker from an ordinary UI.
- Use one shared root for Cerebral's core operational databases. Cortex remains
  independent. An alternate diagnostic root must create genuinely fresh database
  state and permit a return to the original databases without copying, merging,
  truncating or deleting them. Project-owned document databases remain with their
  projects.
- Keep database location separate from enrolled data identity, process locks,
  model weights and A/B engine packages/selection. Change databases only across a
  controlled stop/reopen boundary; never rebind a live SQLite connection.
- Be explicit about the reset boundary. Fresh core databases do not imply that
  file-backed plugin preferences, desktop drafts or installed files were reset.
  Diagnostic prompt defaults must not silently import legacy instruction files.

## Shared Development mode

- Default to verification enabled. Provide an explicit user setting and
  `--dev-mode` / `--no-dev-mode` launch controls, with a visible DEV title and
  warning strip plus concise help.
- Represent certificate verification bypass as **Bypassed**, not **Trusted**.
  Handle missing, expired, revoked and mismatched signing identities explicitly.
  Before effects, offer a reviewed Development-mode choice or disable/refuse the
  affected component according to the saved preference. Do not retry uncertain
  mutations as part of that choice.
- Owner identity, credentials, permissions, enrollment, schema/content hashes and
  path admission remain independent. Development mode must not silently grant
  Full control, enroll another account, trust a CA or modify system security.
- Reuse a shared verifier for product loading and interconnection admission.
  Cache only proof tied to the actual held file/process generation; invalidate
  it when that identity changes. Keep published defaults strict and exclude
  personal development preferences from distributions.

## Communication and tool availability

- Main handles human interaction. The Coordinator plans, delegates and combines
  results; Workers do searches and substantial execution. Lightweight file work
  can remain with the Coordinator where appropriate.
- Trace actual catalog exposure, permission capture, dispatch and result return.
  A prompt cannot supply a missing tool or bypass a denied permission.
- Reuse native Cerebral typed pipes for owned internal state. Make the existing
  MCP integration available internally where required and auto-bind only after
  identity/capability checks and the appropriate grant. External MCP availability
  and internal admission are distinct states.
- Preserve the agreed permission lifetime: existing admitted work keeps its
  accepted permission snapshot; new work uses the current policy.

## Inference measurement and Auto Configure

- Keep the Worker backend- and modality-neutral. Text/vision, image and audio
  adapters advertise their real capabilities; context tokens are not a universal
  scheduling unit for every model type.
- Schedule GPU residency as well as request slots. When models cannot coexist,
  drain admitted work before unloading an idle model, load the next queued
  workload, and reload a prior model on demand. Manual operations and automation
  use the same capacity, ownership and cancellation boundaries.
- Show actual provider/backend, CPU/GPU placement when reported, occupied versus
  available inference slots, context capacity and measured token rates. VRAM
  allocation or a low graphics-engine percentage alone is not placement proof.
- Build a bounded synthetic benchmark path for the existing model-operation
  system. Measure prefill, generation, concurrent requests and memory, with
  cancellation, owned cleanup and a visible time/work budget. Do not use private
  conversations or disturb active user work.
- Auto Configure should present measured candidate profiles favoring more agents,
  larger contexts or a balance. Consider both VRAM and system RAM, actual model
  metadata, KV-cache format, backend capabilities and observed fit/offload.
- Treat approximately 100k Coordinator context as a target, not a hard minimum.
  Main can compact more aggressively; Workers need different budgets according
  to work. Do not claim independent per-role context sizes if the backend only
  supports a shared/equal slot allocation.
- Never describe a configuration as fully GPU-resident or concurrently qualified
  without measurements from that profile. Keep A/B engine slots distinct from
  model inference slots.

## Deferred hosted providers and UI work

- Implement an optional native generative-UI plugin inspired by Google's A2UI
  work. Agents compose bounded declarative views from a trusted catalog. A local
  schema or scaffold must not claim upstream conformance before an adapter is
  qualified. Native actions retain chat/view lifetimes and host permission
  checks; generating UI never grants command execution or code installation.
- Reuse the existing OpenAI and Anthropic provider boundaries for future hosted
  chat/model support. Shared framework work is useful now; account setup,
  credentials and paid API traffic remain deferred.
- Refine the affected setup, storage and Development-mode UI during focused
  verification. Use native semantic inspection first; use PAO/AutoIt for bounded
  visual inspection when needed. Record visual checks separately from fixtures.
- Retain concrete remaining defects and Cortex tool gaps in bounded continuity
  or feedback records. Keep private conversations, credentials and local machine
  history out of public documentation and release payloads.

## Durable work plans and programming interface

The November 29 implementation allocation extends the deployment goal above.
These capabilities are in development; this list does not claim a completed
interface, installed update or verified runtime integration.

- Reuse Cortex's namespace/task/revision history for projects, plans, sections
  and nested subtasks. Stable task IDs survive insertion and reordering;
  displayed numbering and dependency eligibility are separate relationships.
  Preserve existing flat tasks without bulk migration or history rewriting.
- Link each progress item to its full task and exact revision. Summarize completed,
  active, pending, blocked and uncertain work since an explicit publication or
  checkpoint event, including that event's durable identity and timestamp.
- Let agents recover their current assignment and checkpoint. Claim eligible
  work atomically against current dependencies and accepted required children.
  Workers submit exact-attempt evidence for Coordinator acceptance before
  dependent work advances. Explicit independent assignments may continue while
  another result awaits review.
- Reuse existing agent presets and chat-owned instances. Named workers retain
  their context; one-off workers receive bounded fresh instructions and retire
  only after their owned effects are settled or explicitly left uncertain.
  Preserve accepted instance settings when a preset changes.
- Maintain an agent-domain roster with exact instance/task references, declared
  scope, assignment and last-reported state. A roster label or task claim does
  not grant tools, authenticate another chat or authorize execution.
- Separate persistent logical workers from occupied inference slots. Five is
  a starting pool size, not a hard ceiling. Use configured executor and backend
  capacity, preserve context and permission ceilings, and expose saturation
  truthfully. Do not silently change model, resource or concurrency settings.
- Attach bounded PAO evidence references and optional retained copies to the
  relevant namespace/task/attempt. Keep provenance, availability and relevance
  explicit; active or uncertain evidence must not silently disappear through
  ordinary retention. Never persist secrets or raw conversation transcripts.
- Expose the same typed workflow operations to agents, a headless programming
  interface and the UI. Show progress, review, questions, diffs and recovery
  without requiring routine human approval. Preserve the original full request
  through planning, delegation and summarization.
- Support owner-bound development force exit even if graceful shutdown hangs.
  Set a durable running/dirty marker before work, clear it only after confirmed
  clean shutdown, and reconcile state on the next load. Forced exit never marks
  work complete, invents outcomes or automatically replays uncertain effects.

## Controlled verification checkpoint - November 30, 2026

The nested workflow interface passed 66 checks through actual in-process
Main/Coordinator commands, Worker host, Cortex Core/MCP and private SQLite stores.
It covers exact claims, dependency refusal, review/change requests, independent
assignment, persistent and one-off contexts, recovery without replay, atomic next
selection and Programming journal evidence. Host/transport data, terminal
outcomes and Programming effects are controlled fixture inputs.

Focused backend workflow, atomic-next, durable baseline and required-work checks
passed. Safe PAO export passed five isolated contract/SQLite/captured-dispatch
groups. Managed scheduler/capacity checks passed 33 cases; Programming policy
fixtures passed without models or processes. The current eight-tool semantic
catalog passed at 16,380 bytes within its unchanged 16 KiB regression budget.

The progress session passed 26 typed checks and 42 native WPF panel assertions
in one private session (3167911bd19a494180fb93d58e509870). It covers labeled
checkpoints, actual host eight-item paging, complete chains, stale snapshots,
reasoned capture reconciliation preserving Unknown, and actual missing historical
metadata. Its rendered viewport was inspected.

The retained-evidence session passed 39 checks
(a00066afaf2d47b9b4ae10b3cddd86f4). It used one actual bounded private-owner
directory listing, real safe exports, owned Worker commands, Core/MCP and private
SQLite. It covers default/opted-in submission, separate mandatory runtime and
copy proofs, strict malformed-input refusal, ordinary release consent and the
immutable capture-1/release-2 distinction. Lost-copy-reply recovery made no new
export and preserved the original Unknown effect and uncertain acknowledgment.
The separate producer flow also passed exact replay/stale controls, immutable
copy/link checks, historical metadata diagnostics and the proof-to-append payload
availability race. Seeded historical records and transport faults remain
controlled fixture data.

The owner CLI/operator extension passed 70 focused unit checks using deterministic
parser, schema, catalog, cancellation and presentation callbacks. The real Worker
executable also refused a malformed mixed-mode invocation with expected exit 2.
This qualifies argument admission, not a valid installed-owner command or pipe.
The source entry and existing operator MCP reuse the same owning workflow
declarations and SDK capture; all results explicitly identify sanitized
presentation rather than exact-body proof. Installed positive acceptance remains
pending the protected admission boundary.

These passes qualify their controlled interfaces and the stated WPF renderer/
visual checks. They do not establish enrolled pipes, model execution, hardware,
installed UI, deployment or production behavior. Earlier failed checks remain
failure evidence; no uncertain operation was reset or replayed.

The full feature and original deployment goal remain open. Installed paired
behavior, actual model/hardware qualification and original deployment work
remain separate unfinished boundaries. No source retention lease, PAO
acknowledgment, service activation or external-effect attestation is implied.

The no-Books source build is now qualified separately for Worker, Main and
Configuration. All three built with `CerebralIncludeBooks=false` into isolated
per-project bin/obj directories, using only the existing package cache and a
verified empty local restore source. They reported 9, 10 and 0 warnings and no
errors. The generated tree contained no Books-named entries; the two retained
full-build Books DLL hashes were unchanged. The bounded record is
[qualification.json](../build/NoBooksQualification-01a12d3c/qualification.json).
This is compilation and generated-layout evidence. No installation kit, plugin
resource archive, installed runtime or clean-machine deployment was qualified.

The protected Cortex build preparation also has a new bounded metadata
observation: 102 current PowerShell candidate assemblies, 5,115 reference and
forwarder edges, and terminal `System.Private.Uri` definitions for `Uri` and
`UriKind`. Of 96 historical unqualified requests, 91 match candidate identities
exactly; five version 9-to-10 requests share one exact Encodings.Web origin.
The finite candidate profile and origin-scoped permissions passed independent
source review and focused pure host-plan tests. This does not qualify a fresh
private build generation, Default-object custody, native/WinRT loading, product
lease transfer or deployment; the production gates remain held.

The current protected build work set has passed an actual read-only capture
and a separate recheck in the same retained recovery owner. This establishes
current object, identity, ACL, byte and closed-set observations for that plan.
Permanent cleanup of its 931 generated files and 183 directories remains
pending explicit human approval; no cleanup or new private build occurred.

A separate bounded System32 PE metadata observation reached its 16,384-row
budget. It recorded 61 physical module candidates: 56 parsed and five refused
by the current parser. The saved observation is incomplete and remains intact.
A focused parser correction now validates local export addresses against the
section's declared virtual range and image bounds. Tables, names and forwarder
strings still require file-backed bytes. This handles exported data in a
zero-filled section tail, as specified by the
[Microsoft PE format](https://learn.microsoft.com/en-us/windows/win32/debug/pe-format).
The affected build passed with zero warnings and errors; synthetic boundary
and malformed-input tests passed. A separate retained-file read verified the
saved hashes and parsed all five previously refused System32 DLLs. This is
actual file and PE metadata evidence. API-set mappings, private native
dependencies, Windows loading, ABI, WinRT and product admission remain
unqualified.

A further fixed check matched all 121 named KERNEL32 imports in the historical
SQLite metadata, including 12 NTDLL forwarders, to unique nonzero terminal
export rows in two current hash-matched files. It preserved the historical
request set and performed actual retained-file reads without loading either
DLL. Its affected build and focused metadata check passed. These matches do
not establish Windows loader selection, signatures, calling convention or ABI.

An independent no-Books packaging check found and repaired two real gaps:
bundled AI Dictation output omitted its required four-file `NativeSpeech`
helper, and the script packager emitted an older outer schema without the
lifecycle facet required by the assembly. Build and publish now copy the fixed
helper cohort; one shared PE metadata predicate derives schema-3 requirements.
The kit reader and resource installer use the same bounded manifest guard,
including decoded duplicate checks and rejection before resource writes.

The PowerShell 7 packaging fixture and 42 deterministic Desktop package checks
passed. The affected build reported three nullability warnings and no errors.
Actual build/publish copy targets passed, and an incomplete-helper input was
refused before a destination was created. The actual AI-only archive passed
`CerebralPluginPackage.Prepare`: 104 entries, two declared resources, and helper
hashes matching its built inputs and both bundled outputs. The local evidence
is [qualification.json](../build/NoBooksPluginQualification-01a12d3c/qualification.json).
No helper/model execution, signing, installation or deployment is established.
Inbox PowerShell 5.1 parsed the guard and fixture without syntax errors, but its
Restricted execution policy blocked the runtime check before the script body.
That compatibility check remains unverified; no policy bypass was performed.

An in-progress Cerebral native source adaptation now preserves the reviewed
Cortex-origin license/provenance and fixes the two-profile producer join:
Main uses its win-x64 verifier and private guard, while standalone Worker uses
its win-x86 verifier and a separate guard. Both guards are Win32 Unicode.
The fixed input owner retains actual files and namespace handles across staged
generation; rejected generated bytes cannot become accepted later-stage inputs.
The controlled profile/file-custody fixture passed 44 checks, and the affected
publisher fixture passed. Four isolated MSVC review builds passed with inert
verifier/inner resources; the x64 outer emitted one inherited signedness warning.
Readback confirmed x64 Main/Win32 Worker images, Admit-only guard exports, and
all six embedded resource hashes matching their inert inputs. The evidence is
[qualification.json](../build/NativeBootstrapQualification-01a12d3c/qualification.json).
These are source, fixture, compilation and PE-data results. No generated image
was executed. Full guarded-pipeline integration, native/toolchain admission,
protected guard loading/MIC, parent-crash custody, signing and fresh-system
installation remain unfinished. All three production publication holds remain.

The review-only compiler owner subsequently passed one actual Main guard
MSBuild qualification with inert verifier data. Canceled observation retained
the original operation, inputs, job and drains; the same operation later reached
Completed/0 and captured an I386 guard only through its successful-terminal
callback. The fixture reported 79 checks, including repeated same-operation
observations. Both registries were empty before the exact test host naturally
exited and was released. Ten source size/hash pins matched after the run.
Two earlier compiler failures remain failed: a measured Full Framework folder
probe identified the missing `SystemDrive` in the isolated environment, and the
fixed map now derives that value from the actual canonical Windows drive.
See [observation.systemdrive.json](../build/NativeCompilerOwnerDiagnosis-01a12d3c-20261130/observation.systemdrive.json).

A separate one-line correction applies the existing capture fence to public
inner-output adoption before any latch or file capture. The existing inert-file
fixture passed 47 checks, including refusal under an attached mechanical seal
and the original positive capture after its release. This is file-custody
evidence, not NSIS execution or compiler provenance. No owned inner stage has
been added; NSIS admission, full input/tool closure and all production holds
remain separate unfinished boundaries. See
[inner-capture-fence.json](../build/NativeCompilerOwnerDiagnosis-01a12d3c-20261130/inner-capture-fence.json).

A fixed NSIS 3.12 negative qualification also passed. One actual archived
`Bin\makensis.exe` instance reached the deliberate `!error`, exited 1 as
expected, and settled its original job and both untruncated drains. Canceled
observation retained the same operation and refused disposal and replay. The
complete archive/file cohort was joined by actual object identity and hashes;
no installer was produced or admitted. The exact host then closed naturally.
The task-only staged tools were moved to recoverable storage after verified
owner release. This does not qualify a successful inner installer, production
toolchain or deployment. The normal existing `Bin` compiler and license also
matched the archive hashes in a separate read-only discovery; they have not
been executed or admitted for the guarded pipeline. See
[nsis-fixed-error.qualification.json](../build/NativeCompilerOwnerDiagnosis-01a12d3c-20261130/nsis-fixed-error.qualification.json).

## Verification order

Use one affected build and a focused real-interface workflow when needed.
Add targeted checks for material transaction races, identity boundaries and
unclean-exit recovery; avoid repeated smoke passes and broad test matrices.
Keep fixture, interface, visual, hardware, fresh-machine and deployment evidence
distinct. A skipped or unavailable check is not a pass.
