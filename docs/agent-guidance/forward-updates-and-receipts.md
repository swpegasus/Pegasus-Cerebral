# Safe forward updates and receipts

State: source-only draft for review. This guide describes a method for authorized updates; it does not authorize publication, deployment, or data mutation.

## Make the effect scope finite

Use the protected-update procedure below for installed deployment, asynchronous or uncertain effects, and operations whose contract requires durable admission and recovery evidence. Ordinary reversible source edits can use normal local edits and focused tests without a protected manifest, per-effect journal, queue, or backup ceremony. Keep the verification proportional to the actual risk and contract.

For a protected update, freeze an exact manifest of changed files with relative paths, byte counts, digests, expected old state, and expected new state. Keep data stores and application files in separate scopes. Pin the update source, dependencies, and approval scope before touching an installed target. State budgets for replacements, configuration changes, ACL writes, service actions, retries, and rollback. A zero budget is a guard, not a default that an implementation may silently relax. Follow the current user's backup direction; do not create a full copy of installed code or personal data merely because an update is planned. Preserve existing personal stores and make any requested snapshot scope explicit.

For each target, write an intent record with `CreateNew`, check the current preimage, perform one admitted effect, then record the result and check the postimage. A synthetic two-file plan might say `maxReplacements: 2`, `maxServiceStarts: 0`, and `maxRetries: 0`. The implementation must reject a third file or a service start even if the first two replacements succeed. Use exact file identity and metadata checks when content hashes alone do not cover the contract.

## Treat a partial failure as a new state

If the process fails after some effects, preserve the original failure, intent, and per-item results. Do not blindly rerun the same setter: its old preimage may no longer exist, and a second pass may duplicate or reverse effects. Do not relabel a failed receipt as success because a later observation finds the desired bytes. Instead, inspect the current state read-only, identify the failing guard, and create a separately reviewed recovery or verification step. Keep the original failed record and the new observation distinct. Rollback is an effect with its own preconditions and authority, not an automatic consequence of a failed forward pass.

Idempotency means a repeated request has a defined, safe outcome. It can be implemented by a stable request ID, immutable input digest, collision refusal, and explicit terminal-state handling. It does not mean every setter is safe to call twice.

## Bind and interpret receipts

A queue request should bind its unique ID, exact script digest, separated arguments, working directory, and resource names. The queue should preserve collisions rather than overwrite an existing job. A terminal receipt should bind the same ID and include exit status plus digests of bounded stdout and stderr. Verify those digests before relying on projected output. Keep uncertain or incomplete jobs visible for disposition; do not infer completion from a wake signal, a file's presence, or a successful submit response.

A compact synthetic receipt projection might be:

```json
{"id":"example-001","state":"completed","exitCode":0,"stdoutSha256":"<verified digest>","stderrSha256":"<verified digest>"}
```

The placeholder is not a valid digest or an executable queue request. Real queue schemas and IDs must be discovered and validated from the current service.

## Review checklist and evidence levels

- Manifest, old and new pins, dependency closure, and effect budgets are exact and bounded.
- Intent is durable before effect; result and postimage are tied to that intent.
- A partial failure preserves its record and disables automatic retry unless a reviewed recovery contract permits it.
- Queue identity, resource lock, request digest, terminal receipt, and output digests join to one job.
- Logs and continuity contain finite status codes and hashes, never private file bodies or credentials.

Static source review proves the intended gates exist. Disposable fault fixtures can exercise collision, missing-result, and partial-effect branches. A real queue receipt proves one actual invocation and its process outcome. A separate live postcondition proves current installed state. A successful build or unit test is not deployment or startup evidence.
