# Cerebral native Cortex transport

Source checkpoint, 2026-10-07. The actual Source Worker has passed native acceptance
against the installed Cortex provider, and the Source app now uses that binding.
The installed Cerebral consumer and LocalService relay have not been switched or
accepted by these checks. The provider contract is
`Pegasus Cortex/docs/NATIVE_RESIDENT_V2.md`.
Codex and external MCP clients keep Cortex's MCP adapter. Cerebral's native route
does not start that adapter or send MCP initialize/JSON-RPC messages.

## Ownership and configuration

The signed-in `Cerebral.Worker.exe connector` owns the semantic connection to the
shared resident `bin/host/PegasusCortex.Host.exe`. That resident composition owns
Cortex's store. Cerebral passes typed operations and consumes results; it does
not open, copy or remap the Cortex database. Installation/data paths are dynamic.

Resolve Cortex's root from its machine registration or explicit installer/owner
selection. Bind the exact existing resident host path, CurrentUser DPAPI
credential-file path and observed Windows session. Before reading or sending a
credential, verify the pipe's OS server PID-derived executable, SID and session.
Reject reparse paths and mismatched identities. Keys stay within the admitted
signed-in process; they are absent from model context, logs, packages and public
management requests. Invalid decrypted credential JSON yields a fixed diagnostic
without a parser excerpt.

A coordinator running as LocalService uses a separately provisioned local pipe
to the signed-in connector. The relay validates its owner/LocalService ACL,
observed caller identity, exact configured Worker executable and service PID,
Cerebral installation key and provider execution fingerprint. The service does
not receive the Cortex enrollment key. Ordinary calls never request System/root
execution. The existing private privileged PAO route remains separate.

Integrator's native setup requires an already enrolled Cortex client. Enrollment,
rotation and revocation belong to Cortex's owner commands; this setup does not
silently create or repair them. The provider's `--defaults-file` namespace arrays
select data, not permissions. Cerebral still enforces its own agent capabilities,
allowed tool names, project scopes, write review and effect/receipt validation.
Explicit namespaces and exact typed coordinates are passed through unchanged.

The existing `McpRegistration` storage shape and `mcp.<provider>.<operation>` local
tool aliases are retained to preserve saved agent grants and context. A native
registration adds `CortexNative`, has no URL or stdio arguments and uses
`ViaUserConnector` only when a relay is present. Those legacy names do not imply
MCP on the wire. Native machine bindings are omitted from portable backups;
restored declarations remain inactive and native-only until reviewed locally.
Editing a native registration opens native setup rather than dropping its binding.
These bindings are local to the reviewed Windows session. A changed logon/RDP
session requires connector reprovisioning with its observed owner/session.

## Wire and lifecycle

`pegasus.cortex.native/1` uses an eight-byte little-endian header: UInt16 major=1,
UInt16 minor=0 and Int32 UTF-8 JSON payload length. Validate length/version before
allocation; reject invalid UTF-8 and duplicate properties.

| Frame | Maximum payload |
| --- | ---: |
| Native hello | 4,096 bytes |
| Native request | 262,144 bytes |
| Native response | 524,288 bytes |
| Local relay response | 524,544 bytes, including its identity/result envelope |

The hello echoes the native contract, product/version, actual owner/session,
client identity, ready state, SQLite storage kind and bounds with `network=false`.
Readiness is verified, not inferred from discovery metadata. Each native
connection has one outstanding request. Direct requests are serialized and reuse
the connection; each configured provider has its own connection, with at most
eight consumer bindings. The connector shares a four-request capacity between
its relay and other provider traffic.

Operations are `catalog`, typed `call`, exact `resource` and provider `ping`.
Catalog supplies operation schemas plus routing defaults and
`namespacePolicy:"selection"`. Metadata remains in the provider's representation
across the relay; local tool alias expansion happens after transport. Typed
results/errors are projected only inside Cerebral for existing validators. The
existing 256 KiB semantic-result limit remains independent of the native frame
limit; receiving a larger frame does not bypass that policy.
Resource URIs are passive exact selectors. `cortex://<pinned-id>` identifies asset
metadata; `?part=bytes` with optional offset/length selects bounded original
bytes. URI references do not execute code or imply a network destination.

Connection/call deadlines, cancellation, malformed replies, reply-ID mismatch
and authentication failure retire the stream. A later independent request may
reconnect. Nothing replays a dispatched call automatically: a lost reply can
leave a committed mutation uncertain, requiring its established idempotency and
receipt reconciliation. Native failure never chooses MCP, HTTP semantic transport
or the legacy PAO launcher. Source-local archive list/test/extract uses the same
native provider once configured and stays restricted to that fixed subset.

Legacy configurations remain usable until explicitly switched, so this source
change does not strand an installation whose Cortex provider predates native
support. Connector loopback HTTP remains for management/status and unrelated MCP
providers; Cortex semantic/PAO traffic uses pipes after the switch.

## Verification and remaining acceptance

The focused `Cerebral.Tools.Tests --cortex-native-only` lane uses real Windows
pipes, OS process identity and DPAPI with a deterministic semantic provider. It
covers direct reuse, relay calls, Unicode, cancellation, uncertain dispatch with
no replay, authentication/path/fingerprint rejection, framing bounds, native-only
backup/restore, archive no-fallback and a full-size response through the relay.
It does not prove the installed Cortex store or real PAO execution. Worker
configuration backup/restore and declarative plugin regression lanes use isolated
SQLite/policy fixtures, without inference or installed-service changes.

The opt-in `Cerebral.Tools.Tests --native-cortex-interop <public-descriptor>`
probe passed 12 cross-product checks against the real Cortex source resident and
real scratch SQLite. It validated product/OS identity, all eight schemas,
committed knowledge creation, an explicit idempotent retry, bounded search,
exact Unicode/newline content, a fresh authenticated connection, Cerebral's
independent namespace restriction, and readback through both production pipe
hops. The source harness had one fixture client bound to registered `dotnet.exe`,
a unique native pipe and protected fixture key, no personal profile, no MCP and
no real PAO execution. This is production transport-code interoperability from
test executables, not an installed Worker/LocalService or live-store acceptance.

Separate remaining checks: actual LocalService-to-user relay acceptance and the
installed Cerebral consumer switch. Keep these evidence levels distinct. The
Cortex owner independently installed its provider update and enrolled the exact
Source Worker as `cerebral-source`. Cerebral did not rotate or replace existing
installed consumer/connector credentials, services or machine registration.
The 5080 inference hold remains in effect.

An opt-in installed-provider driver is now available in `Cerebral.Worker.Tests`:
`--native-cortex-worker-acceptance <absolute-Cerebral.Worker.exe> <protected-key-file> project.cerebral-native-acceptance`.
It resolves Cortex from the current registry binding, launches the exact enrolled
Source Worker executable with an isolated Cerebral database and secured owner pipe,
and checks native discovery, bounded creation, explicit idempotency, search, exact
readback, scope restriction and a real Worker restart. The driver never reads the
enrollment key; the enrolled Worker reads it through the production native client.
The driver passed 13 real executable/native-store checks against installed Cortex
release `2.2026.10.07.15.19.A`. Its retained record is
`project.cerebral-native-acceptance/knowledge/worker-native-2721fc4cef2446f78bacd4fdb5485f67`.
This lane has no MCP, LocalService, PAO execution or model inference acceptance.

The separate opt-in `--source-native-cortex-switch` driver saved the Source native
binding through its actual owner API at host-settings revision 14. It preserved
agent profiles/grants, namespace selection, remote model placement, chats and
drafts. Nine canceled historical runs with uncertain effects remain retained;
they were not replayed, deleted or marked successful. The running Source app was
then restarted on that data root and verified connected through its local pipe.
An independent send-path canary completed on the configured GB10 model worker in
5,452 ms with the exact requested text. These checks do not imply the installed
Cerebral service/connector was upgraded.

## Passive asset consumer checkpoint, 2026-10-08

Source Worker now exposes owner-only `cortex.assets.providers` and
`cortex.assets.read {serverId, uri}`. Administration agents are also denied;
these commands are absent from model tool discovery. They reuse one existing,
enabled, configured native binding without enrolling a client, widening grants,
loading an MCP adapter or adding a transport fallback. Provider identity is
rechecked before dispatch and after the reply.

The reader admits only exact `cortex://<64 lowercase hex>` metadata/bytes and
`pegasus-asset://v2/search/<explicit-namespace>?q=...&limit=...` resources.
Search terms are bounded to 256 characters/eight terms, pages to at most sixteen
metadata entries, and opaque cursors to 256 characters. Bytes use offsets in
multiples of 65,536 and lengths from one to 131,072, default 65,536. A response
must contain the full available requested range; a valid hash does not excuse
missing bytes before EOF. Resource bodies are independently bounded to 256 KiB,
with duplicate-key, identity, shape, canonical-base64 and actual chunk-hash
validation. Ordinary inner missing/stale/busy results remain passive data;
outer authorization/transport errors are sanitized, with no automatic replay.

Verification is deliberately separated:

- 62 resource checks, 49 existing native transport checks and five
  provider-binding checks used actual Windows pipes, OS identity and DPAPI
  with deterministic producers. Twelve Worker/SQLite checks verified the owner
  command boundary without a real provider or inference.
- The actual enrolled Source Worker/installed Cortex canary read pinned
  baseline and OpenMoji metadata/bytes, independently hashed the full returned
  files, checked maximum-request clamping, searched one bounded page and
  rejected two invalid selectors. Both selected files fit within the default
  chunk; a full 128 KiB response is fixture evidence only.
- The actual optional `CortexIconLibrary` consumer used
  `CerebralClient -> IDesktopServiceHost -> Cortex native resources` for the
  baseline, OpenMoji and Fluent Emoji references. Exact metadata/content checks,
  selected temporary cache round trips and a bounded metadata search passed
  with eleven bridge commands, zero model/clipboard calls and zero Source data
  writes. This lane does not prove installed picker interaction or SVG rendering.
- Fifty-three deterministic optional-consumer checks and 73 existing local-pack checks
  passed. Cache remains selected-only, at most sixteen bindings/eight MiB;
  individual artwork is limited to 2 MiB and 32 default-size reads.

The first live search returned `asset_busy` during the producer's one-time
visual-library import. A new explicit read-only canary after its idle checkpoint
passed. Neither consumer retries mutations or bulk-hydrates the library.
Source remains on known-good engine A/epoch 5 with GB10 inference placement,
unchanged A/B engine and engine/desktop SDK hashes, and unchanged saved draft
bodies. No installed Cortex/Cerebral product, credentials, service or grant
changes are implied. The optional imported SVG renderer and complete
license/notice bundle export are separate acceptance boundaries.

The reviewed optional Chat Icons 1.0.0 package was subsequently installed and
enabled only in Source through the existing SDK package/resource lifecycle.
Actual desktop-control inspection verified its native plugin hot-loaded without
an error in the existing process, with the other 28 plugin entries and product
paths unchanged. Its eleven-icon MIT pack is stored once under the dynamically
resolved shared resource location, `Icons/chat-v1`, including license and notice
files. The three saved draft bodies were independently rechecked after hot-load.
No foreground activation, installed picker interaction or clipboard action was
performed. The selected Cortex-artwork export control remains disabled until a
typed complete license/notice bundle is available; a single detailsRef is not
that bundle.

Agent authoring reuse has a separate remaining integration gap. Existing
`shared.list/read/inspect` can resolve bounded portable relative resources,
but the strict Programming harness does not accept those tools and its normal
file tools remain confined to the accepted project root. Current shared write
grants also do not establish an immutable installed-pack boundary. Do not add
the entire shared directory to ordinary writable project roots or expose the
owner-only Cortex asset command as an agent tool. Add bounded passive discovery,
read/materialization and necessary authoring guidance through the existing
plugin/harness seams before claiming autonomous agent reuse of the pack.

## Installed Cortex upgrade and Source reconnect, 2026-10-08

After the Cortex owner's authorized core-only upgrade and Codex restart, root
independently verified the reconnected native wrappers report installed release
`2.2026.10.08.05.26.A` ready, with the personal profile loaded without remap
and the exact Cerebral task recovered at revision 344. The previous owned Source
process was already stopped; the replaced user host had no retained app entry.
The existing Orchestrator Release was resumed with its existing Source root and
`--tray`, producing owned app generation `5c013b84850044029624cc11f38c178e`,
PID 3420. No rebuild, product install, migration, credential change or model
request was performed by this reconnect lane.

Actual Source owner inspection confirmed known-good engine A/epoch 5, zero
active evaluations, the same GB10 lead placement and optional Laya disabled
without a child process. All three saved draft bodies matched their recorded
pre-upgrade hashes. Both engine slots and engine/desktop shared SDK hashes also
matched. Actual desktop control found Chat Icons loaded without error, alongside
22 other loaded plugins, with no load errors. The real Source native asset
canary passed baseline/OpenMoji metadata and original-byte/hash reads, one
bounded search page and two invalid-selector rejections against the upgraded
provider, with zero model calls and no MCP fallback. This is current executable
and installed-provider/native-store evidence; it does not establish actual
picker/clipboard interaction, SVG rendering, simultaneous inference slots or
new audit-model usefulness. Public evidence is
`.tmp/icon-native-consumer-20261008/cortex-reconnect.txt`.
