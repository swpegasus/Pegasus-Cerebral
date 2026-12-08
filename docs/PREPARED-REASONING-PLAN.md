# Prepared reasoning route: implemented and native conformance verified

The live autonomous plugin goal remains open. Source Checkpoint Tally v7 was
cancelled after compiler repair drifted into repeated failed builds. Its measured
model was `source-qwen35-9b`, with a 49,152-token effective context and unclamped
3,072-token visible allocation in the inspected generation. Increasing response
share alone does not fix wrong source or ignored compiler diagnostics.

The immediate shared failure projection now preserves bounded compiler correction
lines before shortening provider JSON. See
`PLUGIN-STORAGE-ACCEPTANCE-2026-10-04.md` for evidence and limitations.

## Former gaps now repaired

- `WorkerWorkflowEffects.BuildGenerationRequest` now admits the frozen profile's
  reasoning reservation only through an adapter advertising prepared reasoning.
- `ModelGenerationRequest.ReasoningTokens` defaults to zero; prepared metadata
  reports the reasoning reservation and combined generation ceiling. Fit,
  compaction, recovery and planner admission include that reservation.
- Native text preparation routes an enabled reservation to the separate measured
  chat adapter. Image reasoning remains explicitly unsupported, before model load.
- The separate legacy reasoning method returns only text and is explicitly not
  an exact prepared-token route. Its stream parser stops at the finish frame,
  requests no usage frame, and cannot preserve typed terminal/usage evidence.

The legacy string route remains separate. The new route does not adopt its
unmeasured results. Conformance evidence below does not prove autonomous plugin
acceptance or that reasoning will repair the generated counter implementation.

## Implemented route

The ordinary path and shared exclusive slot allocator remain. An optional prepared
reasoning implementation uses the existing adapter interface and frozen admitted
profile settings; action arguments cannot select or enlarge reasoning. Request
defaults preserve ordinary consumers. Unsupported image/reasoning combinations
are rejected.

Freeze one complete template-aware chat request, including the exact schema,
messages, thinking settings and stops. Count it through the provider's
`/v1/chat/completions/input_tokens` endpoint and generate from the same frozen body
through `/v1/chat/completions`. Require exact terminal prompt-count agreement before
adopting an action. Do not simply remove the workflow rejection and call the legacy
string-returning method.

Request streaming usage and continue reading after the finish frame. The inspected
pinned provider emits an additional empty-choices usage frame after finish. Preserve
stable completion identity, actual combined output usage, terminal finish and
confirmed cancellation. Discard private reasoning fields immediately; buffer only
visible content and publish/adopt only after complete protocol and schema validation.
Never include raw provider bodies in errors or durable records.

The provider's hard `max_tokens` limit covers reasoning plus visible output. Its
inspected usage does not establish a real per-channel token split. Represent the
combined ceiling, reasoning reservation and desired visible allocation separately;
do not promise two independently hard caps or estimate usage from character counts.
Include the reservation in all fit, compaction and response-growth calculations.

Keep the existing delayed acknowledgement, cancellation barrier and quarantine
principles. Headers or an early idle slot observation do not prove a queued request
stopped. Do not release reserved capacity until idle/process-exit confirmation.
Missing, inconsistent or malformed terminal evidence must not dispatch a tool.

## Required evidence before using it for plugin acceptance

1. Contract/bridge fixtures: backward compatibility, invalid configuration,
   unsupported-adapter rejection, frozen admitted settings and capacity floors.
2. HTTP fixtures: matching full count/generate bodies, usage after finish,
   combined-token bounds, missing/duplicate usage and prompt-count mismatch.
3. Privacy fixtures: reasoning sentinel absent from callbacks, results, diagnostics
   and persisted workflow state; incomplete/malformed action dispatches nothing.
4. Slot fixtures: cancellation before dispatch, before/after acknowledgement,
   delayed idle, quarantine, one-use preparation and disposal during generation.
5. Real pinned-runtime conformance: exact count equality, schema-constrained visible
   output with reasoning on, real usage, length, cancellation and instance reuse.
6. Only then repeat the unchanged one-prompt plugin acceptance. Image reasoning is
   a separate conformance lane if advertised.

## Research provenance

The bounded subagent audit made no source/profile/runtime/service changes and ran
no inference. It inspected Cerebral locally and the exact pinned upstream commit;
it did not find a local provider source checkout or verify the running endpoint.
Source support is not runtime evidence.

## Verification on October 4, 2026

Release Worker/tests and desktop builds completed with zero warnings/errors
(`049eadbc48f141bbb7524d7afb4e2fd8`, `e38c046d11a44c8885ca325a0416702b`).
The focused adapter passed 57 deterministic HTTP/privacy/lifecycle checks
(`fac625d40f234230b76a148ab102e4f8`). Existing prepared-model fixtures passed;
bridge/harness/programming/context checks passed 53/157/158/10 deterministic
checks. These are fixture and policy evidence, not native inference.

The opt-in `--prepared-reasoning-live <GGUF> <llama-server>` lane owns an isolated
temporary state root and model process. Against the installed pinned runtime and
`qwen35-9b.gguf`, it passed eight real inference/lifecycle checks
(`c83f12d29fc64fa6850ff12ae90600fa`): schema-constrained visible output, exact
prepared/terminal input agreement (41 tokens), actual combined output usage
(356 tokens under a 576-token cap), one-use execution, a real Length limit,
confirmed cancellation, same-instance reuse, overflow rejection and unloading.
No private reasoning was printed or retained; no image reasoning was tested.

Source lead profile `7980ce1190f648a8b832b7516a67adbc` was saved through the existing
owner pipe at revision 41 with reasoning on and a 1,024-token reservation
(`cc5c74e7098d4a9599b935de98f019a6`). Its previous mode was off at revision 40.
The fresh unchanged-prompt v8 counter run built, verified and presented before
owner cancellation took effect. Owner installation succeeded, but its native
Increment control saved `1` while still displaying `0`. That control failure
keeps acceptance open. Do not infer full persistence/error/vision acceptance
from adapter conformance or compilation.

- [Pinned token-count handler](https://github.com/ggml-org/llama.cpp/blob/56b9eb280a67796379d8625729fb03d72c70789d/tools/server/server-context.cpp#L4993)
- [Pinned chat/template conversion](https://github.com/ggml-org/llama.cpp/blob/56b9eb280a67796379d8625729fb03d72c70789d/tools/server/server-common.cpp#L1200)
- [Pinned terminal streaming and usage](https://github.com/ggml-org/llama.cpp/blob/56b9eb280a67796379d8625729fb03d72c70789d/tools/server/server-task.cpp#L438)
