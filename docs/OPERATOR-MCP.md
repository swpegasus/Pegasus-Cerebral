# Cerebral operator MCP adapter

The operator adapter is an optional stdio presentation of Cerebral's existing owner
and native desktop controls. It does not start a Worker, choose an HTTP fallback,
interpret a caller-supplied identity, or turn arbitrary strings into Worker commands.
The older saved-agent-profile MCP mode remains separate and unchanged.

## Entry point and authority

The Worker entry point integrates the component with:

```csharp
return await OperatorMcpHost.RunInstalledAsync(args,
    additionalOperations: OwnerTaskCommandLine.OperatorOperations);
```

The trusted process arguments begin with `mcp --operator`. Its owner connection
is captured through `OperatorMcpRegistry.ForInstalledOwner()`. This retains the
normal enrolled desktop-owner SDK, authenticated local pipe and native peer
checks; a separately enrolled headless deployment retains its existing service
SDK. A present desktop binding that is malformed, stopped or changed does not
fall through to another owner. Operator arguments accept neither `--url`,
`--profile` nor `--key-file`, and do not select the external-command endpoint.

This is operator authority at the program boundary, not an expansion of the user's
current task authorization. A target agent profile in a conversation request is
not the MCP caller's identity. Normal Cerebral agents keep their own grants.

## Tools and operations

The three tools are `cerebral_discover`, `cerebral_describe` and `cerebral_call`.
`cerebral_call` takes only an exact admitted `operation` and an `arguments` object.
Unknown operations, extra/duplicate fields and authority overrides are refused.
Arguments are bounded to 256 KiB. Owning service handlers perform their normal
typed, revision, resource and permission checks.

The source catalog covers model inspection/load/unload, engine epoch controls,
agent inspection/create/update/instructions, retained workflow/chat operations,
session inspection and current Main/Configuration semantic controls. Worker also
contributes the eleven version-1 `collaboration.workflow.*` declarations from its
existing owning module; see [TASK-WORKFLOW.md](TASK-WORKFLOW.md).
An older installed Worker may not implement those source calls. Readiness and
successful effects require the owning service's actual response.

Modules may contribute exact `OperatorMcpOperation` definitions at composition.
The adapter clones their field lists and optional `InputSchema`. A descriptor is
passive metadata, not execution authority. The parent host owns registration of
the new `models.operations` and artifact command implementations.

`settings.inspect` uses a fixed nonsecret projection. Raw `settings.get` and
`settings.save` are intentionally absent. Generic results omit credentials,
credential containers, private assignment/context fields and opaque plugin
settings. Dedicated instruction operations return their explicitly selected
document. Agent updates accept `id`, `expectedRevision` and a closed `changes`
object, preserve undisclosed fields internally, and use the service's atomic
revision-checked save. A redacted result must never be round-tripped as settings.

Operator call results include fixed `representation: "sanitized-presentation"`
and `exactBodyProof: false` markers. Sanitization can omit fields or rewrite any
string, including an ID. A nested full-record/load/review flag is an observation
from the owning service; it does not attest the emitted body or its hash.

Large model outputs remain immutable artifact references. MCP returns bounded
metadata; use the product artifact-transfer client for binary files. Results above
the response bound fail without truncating a success receipt.

## Main and Configuration

Optional desktop bindings are trusted launch configuration, not tool arguments.
For each target, supply all four options:

- `--main-exe`, `--main-sha256`, `--main-entry-sha256`, `--main-descriptor`;
- or the corresponding `--configuration-*` options.

Hashes are lowercase SHA-256 of the fixed apphost and its adjacent managed entry.
The adapter pins those files against writes/replacement while executing the
product's existing `--desktop-control-call` or `--configuration-control-call`
client. It passes separate argv values with shell execution disabled and no
console window. The actual product client validates server PID/start/SID/session,
payload identity and response correlation. Main's `expected` selection tuple
and Configuration's owner/connection/page expectations pass through unchanged.
The adapter never selects a descriptor, executable or target from model input.

Configuration currently has presentation/navigation controls, not complete domain
write coverage. Its exclusions remain explicit. Missing target bindings return
`unavailable`; they do not reroute to a different UI or behind its service path.

## Concurrency, cancellation and uncertainty

The stdio host negotiates supported MCP versions and implements newline-delimited
JSON-RPC with bounded frames, recursive duplicate-field rejection and serialized
stdout. The default is four concurrent mutation waits plus two dedicated bounded
inspection/cancel slots. `--max-concurrent` changes mutation concurrency within
1–16. Cancellation notifications remain readable while calls are active.

Cancelling an MCP request or closing stdin cancels the adapter's wait. It does not
prove that the service stopped an accepted operation. Lost responses, failed
management calls that may have dispatched, and unconfirmed desktop mutations
retain reconciliation requirements. The adapter never retries a mutation. Use
the original durable job/request identity before deciding on another submission.
Desktop semantic receipt retention remains endpoint-generation-local; see
`PROGRAMMATIC-CONTROL.md` for its exact guarantees and limitations.

## Verification level

Run `dotnet run --project tests/Cerebral.OperatorMcp.Tests --no-restore` after the
normal offline restore. The focused suite uses deterministic owner delegates and
real task-owned stdio/semantic-CLI fixture executables. It checks redaction,
closed admission, revision preservation, frame limits, Unicode argv, pinned
executable refusal, uncertainty and responsive control traffic.

These checks do not authenticate to an installed owner, control a real Main or
Configuration instance, exercise a network Worker, or run any model/GPU work.
The owner-workflow extension separately passed 70 deterministic Worker.Tests
checks and one real executable mixed-argument refusal. Its valid installed-owner
CLI/MCP invocation remains pending protected admission. See
[TASK-WORKFLOW.md](TASK-WORKFLOW.md) for the one-shot source entry and evidence.
