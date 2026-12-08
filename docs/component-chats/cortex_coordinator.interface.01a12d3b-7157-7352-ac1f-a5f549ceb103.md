# Cortex private pipe interface handoff

Task: `01a12d3b-7157-7352-ac1f-a5f549ceb103`. Owning source:
`C:\CodexProjects\Pegasus Cortex`. The Cerebral sidebar/workspace remains
`C:\CodexProjects\Pegasus Cerebral`; no duplicate product checkout was created.

The authorized source implementation is complete and locally verified. It adds
explicit native/2 multiplexing and opt-in MCP multiplexing through one private
resident dispatcher while preserving native/1 and legacy MCP ordering. Installed
activation and Cerebral consumer adoption are separate owner actions.

## Result

- Native/2 is selected by the existing hello contract. Normal requests carry
  `streamId`; FIFO execution is preserved within a stream. Independent streams
  overlap on ONE connection and responses route by connection-local IDs.
- Native/1 keeps existing request fields and sequential ordering. MCP explicitly
  opts in using initialize experimental capability `pegasus.cortex/multiplex`;
  `_meta` stream IDs can group dependent requests. Initialization stays serialized.
- The dispatcher serves connections round-robin, then their streams. Initial
  policy is4 active callbacks,32 pending requests/replies per connection,96
  admitted callbacks overall and8MiB admitted UTF-8 payload. The existing24
  native+MCP connection cap is unchanged. These are policy bounds, not hardware
  throughput measurements.
- A single writer emits complete frames. Duplicate pending IDs close before
  duplicate execution; MCP numeric/string IDs stay distinct. The relay validates
  response shape and expected ID before forwarding bytes.
- Targeted cancellation is connection-scoped. Before dispatch it reports
  NotDispatched; after dispatch it reports Unknown unless an actual result won.
  No replay, replacement idempotency key or PAO-receipt settlement is introduced.
- Request deadlines start at admission, independent of native idle reads
  (300seconds each). EOF drain is10seconds. A noncooperative callback keeps its
  worker, payload budget and dependencies until it truly settles; domain shutdown
  can remain waiting rather than dispose its store underneath it.
- The source Codex plugin starts the already managed semantics executable
  directly with `stdio`, removing the resident stable-launcher parent from this
  profile. It verifies the active strict catalog's exact MCP role path/version.
  General CLI commands retain the stable launcher. Source process accounting is
  one adapter per Codex connection plus the shared host; installed process-count
  reduction was not measured.

The product contract and minimal future private Cerebral consumer seam are in
`C:\CodexProjects\Pegasus Cortex\docs\NATIVE-MULTIPLEXING.md`. The seam is explicit
native/2 selection, stream grouping, bounded pending-ID routing, one frame writer
and reader, scoped cancellation and Unknown without replay. Frozen SDKs and the
current native/1 consumer were not changed.

Official Codex transport evidence:
[MCP documentation](https://learn.chatgpt.com/docs/extend/mcp?surface=cli) documents
STDIO and Streamable HTTP. No DLL/native-pipe injection or additional HTTP
listener was introduced. A transient pipe CLI skill would require an actual
admitted native CLI client; borrowing another product's credential is excluded.

## Verification

Both affected source/test builds finished with0 warnings and0 errors. All output
is under Cortex `.tmp\interface-01a12d3b`; locked dependencies were restored using
only the local package source, then builds reused that restore.

| Lane | Actual evidence |
| --- | --- |
| MCP protocol/dispatcher | **52/52 passed**, primarily deterministic unit/fixture checks; includes one real provider-neutral source executable initialize/list/EOF exit check. |
| Resident transport | **8/8 passed** using real temporary Windows named pipes, fixture registry/DPAPI credentials and scratch SQLite. PAO execution is fake in the shared-runtime fixture. |
| ONE native/2 pipe | Three callbacks observed simultaneously: actual scratch mutation with withheld reply plus two independent deterministic operations. Both independent replies finished before the first callback; each contains8,192 Unicode characters (24KiB raw UTF-8 text, plus JSON/framing). Complete frame parsing and exact IDs passed. This is protocol/runtime overlap, not model/provider capacity evidence. |
| Lost write result | Scratch SQLite revision1 committed before its reply was withheld. Running cancellation returned Unknown, queued same-stream cancellation invoked zero callbacks, mutation executed exactly once and retained revision1 was read back. |
| Dependency cleanup | Resident stayed active after transport shutdown while the noncooperative callback still used the store; after release its read succeeded and the resident finished. |
| Routing/drain | Unexpected, wrong-type and malformed relay replies forwarded zero bytes; held relay reply reached the finite deadline. Duplicate malformed-method IDs, fair scheduling, canceled queue removal, bounded uncorrelated replies, completion/cancellation races and live writer tracking passed. |
| Adapter selection | Fake strict-catalog fixture accepts only the exact existing MCP role path/version and rejects wrong path/version/missing binary. No installed or plugin runtime admission probe. |

Independent source review identified and the implementation repaired stale ready
memberships, unlimited error-reply tracking, cumulative multiplex drain aggregates,
malformed-ID duplicate bypass, early dependency disposal, linked-token cleanup
under a scheduler lock, out-of-band post-hello auth framing and premature
dispatch of an unprepared queue successor. The real executable
initially timed out on the cancellation cleanup path; after repair it and the
complete suite passed. Prior failure results were not counted as passes.

Two hung source fixture children from those failed checks were stopped only after
explicit human approval and exact executable/start verification. Both were under
the task-private source test output. PAO reported exited=true for PID25776
(`2026-10-13T05:50:29.8236515Z`, receipt `aafdd83f71f74d7aac4919eb9190eca2`) and
PID48760 (`2026-10-13T05:55:08.6294002Z`, receipt
`82f0a25ef78a4aa3af8e1eda2b2713a0`). Installed processes were not stopped.

## Ownership and boundaries

Changed source files: the two private MCP protocol utilities, MCP STDIO
server/processor and internal visibility declarations, resident server/relay,
source Codex plugin profile/skill, focused test runners/fixtures and the new
native multiplex contract document. The final source hash inventory is in
`C:\CodexProjects\Pegasus Cerebral\.tmp\cortex-interface-01a12d3b\verification.json`.
Every owning-source write used exact SHA-256 preimage checks and the host's
approved owning-scope escalation; unrelated files were preserved.

No installed package/configuration/cache, service, registration, listener,
credential/security policy, live provider, production database, publication or
Cerebral SDK/adoption change was performed. Runtime/plugin installation and
actual hardware/provider throughput remain unverified. The next owner action is
reviewing native/2 consumer adoption and package/root substitution under its
separate activation authority.

## Managed Codex registration candidate, 2026-10-13

The source-only migration and signed local candidate are complete. Candidate
`2.2026.10.13.15.10.A` uses the existing Cortex
`artifacts\release\unified` and `artifacts\release\installer` outputs.
Product manifest SHA256: `d30a942faae1059c2b06df9dafa6d782946043e87bb968eca509e9083f23a456`.
Installer SHA256: `bf6b1a77ed77d31809ae4421d7606546c261c1ff0b8d63acfd0f5fbe6bf7e5ab`.
The exact public checkpoint and activation sequence are in
`C:\CodexProjects\Pegasus Cortex\artifacts\validation\codex-registration-current.json`.

Setup migrates only the same installation's exact managed launcher `stdio`
route to the admitted semantics role. It preserves unrelated TOML, transport
options, BOM/CRLF/comments and disabled legacy plugin state; removal recognizes
legacy and direct table/dotted routes. Keep preserves the other feature's
recorded target, repairing the registration-only receipt failure. Focused setup
fixtures and a zero-warning/error build passed; independent source review found
no remaining material issue.

The package prerequisite correction aligns Persistence.Sqlite to the native
2.1.12 pin already used by Setup/AgentOps. Managed Microsoft.Data.Sqlite remains
10.0.10. All eight package entrypoints passed locked restore/audit. Seven bounded
real-executable disposable SQLite checks passed with native SQLite3.53.3; unknown
test arguments now exit2 before executing fixtures. An earlier dotnet-run
argument forwarding mistake ran the full21-test suite, including termination of
its own disposable crash child; this was disclosed. Installed processes were
not touched. Independent review checked11 source-lock summaries/42 nodes and
found only expected project-coordinate, native-pin and SDK linker changes.

Owner product/installer builders and signature/manifest verifiers passed.
Installer source fixtures (including seven real NSIS preprocessing cases) and
read-only deployment-plan/package admission/preservation checks passed. Packaged
host/semantics transport DLLs share MVID86a4450b-20cb-4487-957c-8be0f28b0297 and
SHA25688bdeb467d6e555c6e93e5ce0ef22cb8dea06775e018bd5a3bd9cd96a4eb9370;
both contain native multiplex and selected-role guards. Native PE image hashes
match the tested SQLite after accounting for signing fields. Release-work is
empty and the temporary restore config was removed; repository feeds unchanged.

Installed activation remains held during Root's GB10 window. Global registration
still uses the stable launcher with stdio and legacy plugin disabled. Installed
transport SHA25681350a8c remains unchanged in both roles, and host27232/service5552
retain their original start identities. No live reduction or installed native2
handshake is claimed. The earlier21-pair process observation is time-scoped;
Node/cmd helpers belong to other Codex integrations. Native2 multiplexes logical
streams per connection; per-context Codex STDIO adapters remain separate.

Root's read-only PAO follow-up found a distinct task-context boundary: pwsh
version3 and dotnet version2 definitions use Replace environments without a
CODEX_THREAD_ID key, live pwsh schema has no per-call env, and OperationRequest
has no caller-task context field. ProcessHost clears the environment and applies
the frozen entries. Exact caller-task propagation is unavailable through that
fixed route; do not fabricate task identity or register a static root ID as an
authority shortcut. A host-bound caller-context contract is a separate proposal.
The saved dotnet admission21a46f1e differs from current Microsoft-signed abce6623
bytes; typed failures remain unknown/no compiler output at receipt level. Source
shows a hash-admission gate, distinct from environment replacement; a common
execution-host mismatch is not proved. No tool definition, service or trust
repair was performed. Builds used the authorized exact-executable fallback.

Cortex semantic tools remain unavailable in this chat, so no remote continuity
write was attempted. This local checkpoint preserves the current bounded state.
