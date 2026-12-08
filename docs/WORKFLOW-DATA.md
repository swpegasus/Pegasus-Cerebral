# Bounded workflow data catalog

Status: implemented in the development Source. On 2026-10-11, an owner-selected three-stage edition completed with actual native Cortex/PAO directory and line-read receipts and a confined file-inspection result. Model-driven selection/recovery remains open. The new pre-admission rejection fix is privately built/tested and has not yet replaced the live Source. Shared SDK contracts and installed product binaries are unchanged. Exact evidence and limits are recorded in REBUILD.md.

The Worker contributes one fixed definition, `cerebral.workflow-data:execute` version `1.0`, from the host module `cerebral.workflow-data` version `1.0.0`. It interprets immutable project-scoped JSON editions through the existing `cerebral.host:tool` command. Registering an edition loads no new DLL, changes no grant and executes no command.

Agents read `workflow.catalog.guide` on demand. That tool returns the compact versioned grammar and an example. They list concise metadata, read only a selected exact edition, and run it with typed input. Successful command contents are kept in durable receipts rather than copied into every model decision.

## Edition format

```json
{
  "schema": "cerebral.workflow-data/1",
  "id": "inspect-source",
  "version": "1.0",
  "description": "Inspect one source file",
  "inputSchema": {
    "type": "object",
    "properties": { "path": { "type": "string" } },
    "required": ["path"],
    "additionalProperties": false
  },
  "outputSchema": { "type": "string" },
  "requiredCapabilities": ["filesystem.read"],
  "stages": [
    {
      "id": "inspect",
      "tool": "file.inspect",
      "arguments": { "path": { "$input": "/path" } }
    }
  ],
  "output": { "$stage": { "id": "inspect", "pointer": "/content" } }
}
```

Input is an object. Output may be an object, array or primitive accepted by its output schema. Schemas use the Engine's closed JSON Schema dialect. Tool argument validation remains with the selected existing provider after references resolve.

A stage has `id`, a literal `tool`, an object `arguments` template and an optional literal `workingDirectory`. Templates support JSON literals, objects, arrays and exactly two singleton reference forms:

- `{"$input":"/pointer"}` selects from typed run input.
- `{"$stage":{"id":"earlierStage","pointer":"/content"}}` selects from an earlier completed standard ToolData object. Its content is a string; the grammar does not parse it as JSON.

Pointers use RFC 6901: `~0` means tilde, `~1` means slash, and the empty pointer selects the entire value. Selected values are copied once, without interpreting embedded reference syntax. Forward/missing stage references, duplicate keys and malformed reserved reference forms fail validation.

There are no loops, conditions, arbitrary expressions, dynamic tool names or shell command strings. The first host allowlist admits the existing math, file, registered-process, Git, HTTP, scaffold and verify semantic tools. Native PAO stages use only a fixed literal user operation from: stat, ls, find, search, read_lines, sha, wr, replace, mkdir, cp, dotnet_build, dotnet_test, dotnet_restore, git_status, git_diff, run and job_stat. Privileged/root operations, do/recipes, recursive workflow calls, delegation, model/engine administration, installation, presentation and unknown extension semantics are excluded from this grammar.

Use only currently discovered and granted semantic tool names. PAO normally sits behind file/process/Git tools; the raw mcp.cortex.pao gateway is intentionally absent from the agent catalog. Supporting its fixed grammar does not advertise or grant that gateway. Examples describe authoring shapes, not installed editions. Registered process execution retains the existing executable/path rules. Those rules are not an operating-system sandbox for a program or script.

## Publication, selection and execution

| Agent tool | Result |
|---|---|
| workflow.catalog.guide | Compact authoring contract and example |
| workflow.catalog.register | created or unchanged, exact ID/version/hash |
| workflow.catalog.list | At most 40 concise metadata rows with a project-bound cursor |
| workflow.catalog.get | Complete selected edition by exact ID/version/hash |
| workflow.catalog.run | Compact terminal or uncertainty receipt for one exact run |
| workflow.catalog.status | Inspect a same-source run; request final output only when needed |

The model does not supply its project, profile, source assignment or effect identity. The host resolves those from the committed calling tool effect. Legacy and direct calls lack this durable identity and are rejected. Owner transport operations `workflows.catalog.register/list/get` use an owned sourceRequestId; the ordinary `jobs.workflow.submit` route can submit the fixed definition with its strict input and a derived execution conversation.

First list the project catalog, then get only the selected exact edition and copy its ID/version/hash and typed input schema. The hash identifies canonical workflow data; it is not the input-file hash or an empty-file digest. Tool prerequisite metadata advertises these lookup steps without adding grants or enforcing a sequence for callers that already have exact coordinates.

An edition's exact version is an opaque bounded identity. No ordinal ordering or SemVer guess selects a latest edition. Identical canonical content at the same project/ID/version is idempotent; changed content is rejected and requires a new version. The canonical SHA-256 accounts for stage order while ignoring object-property order, equivalent numeric spelling and capability-set order. Edition and per-project metadata writes commit atomically in the existing SQLite store.

Accepted execution freezes the complete edition in the host-owned settings snapshot. It inherits the source assignment's accepted profile, tools, roots, Full Access ceiling, Cortex scope and routing fingerprint. Only the host-selected package graph and exact workflow data are added. Current revocations and exact descriptor checks still apply immediately before each effect. Later profile increases do not broaden accepted authority or budgets. Time is bounded by the source's remaining allowance, its accepted profile and a 300-second ceiling; failure limits retain the source's consumed allowance.

Execution uses a separate stable conversation so it cannot replace the active Chat turn. A deterministic child ID derives from the committed source/effect identity. The existing persisted claim prevents duplicate effects if the scheduler and the enclosing tool compete for the same run. The enclosing tool calls Runtime once, then inspects a scheduler-owned result. Reconciliation only inspects the exact retained run and input; it never executes or resubmits an uncertain run.

The host rechecks source cancellation after tool discovery and before each new data-stage dispatch, including a child owned by another scheduler. Cancellation therefore prevents a successor stage; it does not prove that an already executing provider command stopped. An interrupted outer wait returns Unknown with the exact data-run receipt. Standard owner inspection/cancellation and reconciliation remain available.

The ordinary enclosing tool wait defaults to 30 seconds. `workflow.catalog.run` accepts an explicit `timeoutSeconds` from 1 to 300 for a longer sequence, still within the source's accepted remaining budget. Timing out does not establish child cancellation or failure; the exact retained run must be inspected. Publication persistence errors keep the catalog provider/effect identity with no execution-job ID. Publication recovery reads the exact immutable edition and never writes it again.

## Failure and resource bounds

Known selection, schema and scope validation failures in the new-run read-only admission block return a bounded Rejected receipt with the exact outer effect, no child job ID, and lookup/repair guidance. They persist as a failed tool result for normal model diagnosis. The rejection boundary ends before durable SubmitCore admission and runtime execution. Interrupted persistence, execution or acknowledgement still remain Unknown and cannot be made retry-safe by observing an absent child later. Already accepted runs retain their frozen recovery path.

A stage advances only after a correlated, complete successful ToolData result. Failed, cancelled, malformed, mismatched, truncated, generation/follow-up or additional required-tool results cannot satisfy a stage. Unknown effects retain the Engine's existing hold/no-replay behavior. Final output must satisfy the frozen output schema. The compact run/status receipt reports completed stage count and one failed command when the exact retained tool effect failed. Recovered or unknown effects are not invented as failures; full command evidence stays available through exact receipts.

Bounds are explicit: edition 32 KiB; 1-16 stages; 128 editions per project; metadata page 1-40; input, resolved arguments, aggregate retained state and output remain within the existing 128 KiB durable limit. An overlarge aggregate result fails rather than silently truncating into success. Detailed effect receipts remain available through the ordinary workflow receipt API.

The definition itself has no model command or handler. Normal configured completion auditing still applies; an owner-enabled adapter or registered executable can have its own resource use. The inherited model profile remains conservatively classified by current pause/model-interest code. This slice does not establish a new hardware memory profile or change GPU availability.

## Remaining integration

Immutable PAO recipe edition/hash/recovery pinning needs an exposed provider contract before recipes can be admitted. Branching, cross-project publication and distributable workflow packages are later extensions. Actual provider execution is now proved for an owner-selected Source edition. Independent model selection, repair after rejection, recipe pinning and acceptance of the new rejection fix in live Source remain distinct from SQLite/JSON and deterministic-handler fixtures.

## Verification checkpoint

The private combined Release build and --workflow-data-only suite completed successfully on 2026-10-10: 77 catalog and 52 interpreter checks plus the host admission, budget, cancellation, competing-claim and exact-recovery suite. Storage and engine execution use actual isolated SQLite; model/provider effects are deterministic fixtures. The host final count was outside the retained output cap and is not claimed.

Native continuity and reference-routing regressions passed. A separate delegated-history defect was corrected without changing the owner-goal query: child, Service and Agent contexts no longer require a parentless User goal. Final focused coordination, conversation bridge and idle-compaction regressions passed. Exact jobs, bounds and evidence levels are recorded in REBUILD.md. That 2026-10-10 checkpoint did not establish deployed Source, live PAO, model-authored workflow or filled-context hardware acceptance.

On 2026-10-11, native-file-proof/1.0 completed three stages in the development Source without intermediate model decisions: file.list and file.read used actual native Cortex/PAO receipts; file.inspect supplied the independently matched fixture hash. Unicode text, exact receipt identities, unchanged duplicate publication and conflicting same-version rejection were verified. A separate outside-root attempt retained the first completed stage and stopped before file inspection. A fresh natural-language model request guessed nonexistent edition coordinates and became Waiting under the old generic Unknown handling; it is preserved without replay and is not a successful reuse test. The private fix passed Release with zero warnings/errors and --workflow-data-only (exit0), including ten observed dispatcher/effect assertions for known rejection, persisted failure and grant-preserving lookup hints. Existing post-dispatch uncertainty tests remain in that same passing suite. The host test total was beyond the retained output limit and is not claimed. Live fix activation and fresh model recovery are still required.
