# Installed Cerebral programmatic control and capture acceptance

Cerebral's normal runtime belongs in the registered installation, currently
`C:\Program Files\Pegasus\Cerebral`. The repeatable Windows application payload
belongs in `deploy\win-x64`. Compiler intermediates and transactional staging
directories are never alternate application installations or normal launch targets.

`scripts/build.ps1 -Publish -DesktopOnly -Offline` prepares the Worker, Main and
Configuration payload in that fixed destination. It does not build standalone
Worker variants, run an installer, change a service, launch an application or
update Cortex. Offline restoration uses the existing NuGet cache and an empty
local feed; an unavailable dependency fails instead of downloading it. A failed
application publish leaves the previous fixed Windows payload in place.
Publication prepares the full payload first and uses same-volume directory
renames with a retained previous directory until replacement succeeds.

## Normal Main endpoint

The source candidate starts a same-user named-pipe endpoint during normal Main
startup, after the selected application roots and connection have been primed.
Its descriptor is at `<selected UserDataDirectory>\Desktop\control.json`.
It is not stored in the machine Worker's durable data directory. The descriptor
has an exact-file, delete-on-close lease and is withdrawn when the process or
listener stops. A foreign preexisting descriptor is preserved and startup fails
rather than overwriting it.

The endpoint protocol is **2**. Version 1 descriptors do not provide the required
native process-generation identity and are refused. A caller pins the current
payload's apphost or managed entry, then verifies the connected pipe's native PID,
process creation time, user SID, session and executable/argv before sending.
The descriptor itself is bounded, closed-schema and link checked. Use the product
client; raw descriptor readers must account for its open Windows file lease.

The existing `--desktop-control-call` entry point takes four separate arguments:
the absolute descriptor path, operation, request ID and arguments JSON. Arguments
must be passed as argv values, not an assembled shell command. The product client
and server validate endpoint generation and request/response correlation.

Start with `capabilities.inspect`, `instance.inspect` and `snapshot.inspect`.
Use their actual admitted commands, current readiness and selected workflow
information. Capability discovery does not grant permission or promise that a
later action will remain ready.

The current source candidate provides a **bounded Main subset**, including
conversation navigation, composer text, ordinary message admission, workflow and
activity inspection, plugin-surface inspection and WPF-content capture.
It does not yet provide Configuration domain actions, plugin control, workflow
answer/reconcile/resume or owner-decision coverage. Those are outstanding product
requirements; callers must not substitute private attachment launches or arbitrary
button invocation for missing semantic operations.

A mutating Main request carries the exact `semanticSelection` object from the
latest snapshot as `expected`. Its five fields are `conversationId`,
`projectId`, `selectionVersion`, `connectionVersion` and
`connectionIdentity`. Treat this as an opaque observed tuple. A changed
selection, connection or owner causes refusal before the next effect. Ordinary
submission still uses the current profile, exact workflow input review and the
existing accepted-input and uncertainty rules.

Request IDs are retained in bounded **endpoint-generation memory**, with a
completed retention target of 1,024 and up to four in-flight clients. In-flight
requests are not evicted by inspection traffic. Equal retained input returns the
same response; changed input under the same ID conflicts. This is not durable
exactly-once execution. After a disconnect, unknown effect, expired receipt or
process restart, inspect the original underlying durable operation before any
new submission. An accepted message is not a completed workflow.

Security/privacy decisions remain direct-human actions. Package installation,
update, uninstall and rollback retain their concrete action-time owner decision.
Discovery, same-user access, a valid pipe or a screenshot cannot supply that
decision.

## Shared normal transport and independent Configuration

Normal Main and normal independent Configuration use the same version 2 transport
in `Cerebral.Desktop`. Application-owned registries retain their own closed command
sets and selection/connection checks. The source/full and private attachment modes
retain their separate policies; the attachment-only Configuration receiver is not
used as a substitute for ordinary Configuration ownership.

The normal descriptor locations are:

| Application | Descriptor under the selected per-user UI root |
| --- | --- |
| Main | `<UserDataDirectory>\Desktop\control.json` |
| Configuration | `<UserDataDirectory>\Desktop\configuration-control.json` |

Both descriptors have exact-file delete-on-close leases. Readers request read
access and share existing write/delete access so Windows reciprocal sharing admits
the read while the publisher's own lease still denies other writers and deletion.
The shared client checks the intended product and current payload's exact native
process generation, SID, session, executable and canonical absolute managed entry.
Relative, UNC, device and alternate-stream argv spellings are refused. The server
authenticates the local caller's identification token after the bounded frame read
and before dispatch. Anonymous, network, wrong-owner and wrong-session callers
cannot dispatch an operation. A caller must supply identification SQOS; the product
client does this automatically.

Configuration's command-line entry point is
`--configuration-control-call <absolute-descriptor.json> <operation> <request-id> <arguments-json>`.
Each value is a separate argv argument. It uses the same client and response shape
as Main's call entry point.

The Configuration tranche admits exactly these operations:

- `instance.inspect`: the process/endpoint and selected UI root, with an opaque
  current connection/page expectation.
- `capabilities.inspect`: closed command coverage, argument names, receipt policy,
  current presentation readiness and explicit domain-action exclusions.
- `snapshot.inspect` and `page.inspect`: current presentation, connection readiness,
  page/registry revisions and safe cached settings-revision scalars.
- `pages.list`: every current mounted page, its stable ID and area, selected state,
  and action-coverage metadata. Search filtering does not change this registry.
- `page.open`: select one exact registered page using the current expectation.
- `window.activate`: request ordinary window presentation using that expectation.

The current normal registry has 24 page mounts: Settings, Appearance, Chats, Backup,
Machines, Models, Agents, Instructions, DesktopPlugins, ServiceExtensions, Skills,
ToolsAndMcp, Queue, Background, Cortex, UserConnector, PeerSharing, Folders,
Resources, Retention, Access, Engine, Dashboard and Diagnostics. Their wire IDs
begin with `ConfigurationTab`. Added/removed/replaced mounts change the registry
revision; ambiguous or missing identities fail closed.

Configuration mutations supply the latest returned `expected` object, unchanged.
Its fields are `ownerGeneration`, `connectionEpoch`, `connectionKey`, `connected`,
`pageId`, `pageRevision` and `registryRevision`. The private fence also pins the
actual client and connection objects. Replacing a client at the same endpoint,
an observed offline/online cycle, connection-epoch changes, page navigation away
and back, and registry changes invalidate old expectations.

Page navigation remains available while offline so Local recovery can be selected.
`accepted` means exact selection was delivered but loaded/visible presentation is
pending. `completed` confirms the actual page is loaded and visible; window
activation additionally checks the window's active state. Neither proves Worker
persistence or executes a domain mutation. Existing online page callbacks may
refresh their normal read views; the control layer does not select a new Worker,
start it, change credentials or provide an arbitrary Worker-command relay.

This is **complete mounted-page discovery/navigation and partial product control**.
There is no generic button invocation, raw settings export, plugin-panel mutation,
model/profile change, restore/apply, permission change, credential operation,
installation/service action or engine lifecycle action in this endpoint. Per-page
metadata names existing owner routes and sensitive/explicit-decision boundaries;
it does not authorize or implement those actions. Further action groups must reuse
their existing Worker/local-owner contracts and add typed, revisioned, redacted
schemas. Many built-in Worker commands are not yet covered by `sdk.describe`, so
their existence must not be advertised as complete dynamic schema coverage.

Focused source checks are Main's `--check-desktop-control` and Configuration's
`--check-normal-configuration-control`. The latter constructs an isolated
inspection-mode window and task-owned real pipe, tests all 24 page identities and
offline navigation, owner/page/registry fences, safe readbacks, anonymous caller
denial, receipt reuse/conflict, and deterministic in-flight receipt pressure. It
does not run ordinary startup or issue a Worker, service or model command. These
fixtures are not installed acceptance, native screenshots or provider evidence.

## Capture and response alignment workflow

This is the required acceptance procedure, not a claim that native/image-provider
acceptance has passed.

1. Bind one actual installed Main or Configuration window to its native PID,
   process creation time, signed-in session, executable and HWND. Read the current
   semantic selection, mounted surface and readiness. Do not select by title or
   application identifier alone.
2. Discover the real admitted AutoIt-backed capture operation and image-provider
   support. The installed PAO `ui_capture` contract takes exact `hwnd`, `pid`,
   canonical UTC `start`, absent PNG `dst` and a 1–30 second collection timeout.
   It returns path, real dimensions, byte length and SHA-256, not image bytes.
   Provider readiness, operation admission and model image capability are separate
   checks. Missing image capability is an explicit unavailable result.
3. Take a Cerebral-specific native capture through the admitted product operation.
   Obtain the independent UI test capture of that same window. Collect each
   method, time, physical window/client rectangle, DPI/scale, pixel dimensions,
   file hash or retained image identity and the semantic state observed around it.
   Do not reuse a capture after a target, layout or selection change.
4. Compare the same client area and visible state. Window borders, DPI, resizing,
   cropping, occlusion and render timing must be accounted for. Matching file
   hashes are not expected from different capture methods; compare landmarks,
   readable controls, selected conversation, active modal and enabled/editable
   states. Record disagreement or insufficient evidence explicitly.
5. If a compatible Cerebral image provider is admitted, retain the image
   attachment and its response for that exact capture, then compare the response
   against both observations. A plausible image description is not proof that
   an input succeeded.
6. Perform one authorized semantic action or one deliberate UI-test action.
   Await its actual receipt, refresh the semantic snapshot and capture the result.
   Verify the intended observable state and retained user input before another
   action. Stop on human input or physical Escape; never race the user.
7. On stale identity, disagreement, uncertain input delivery or a changed modal,
   stop that action sequence and inspect the original state/effect. Do not blindly
   replay clicks or submissions.

The existing Main `window.capture` operation is explicitly
`wpf-render-target-bitmap`, with `nativePixels=false`. It renders mounted WPF
content and may scale its longest dimension to 1,024 pixels. Its immutable
per-execution receipt includes actual PNG pixel dimensions, logical WPF
dimensions, request/capture IDs, time, SHA-256, process generation, session,
HWND and semantic selection. A retained retry returns the original file.
This render is useful as a third observation, but does not establish native screen
pixels or independent screenshot alignment.

## Installation and evidence boundary

The running older J acceptance copy is historical runtime evidence. Its successful
first-run model/profile setup does not constitute installed acceptance. No further
acceptance-folder runtime is required for delivery.

Do not run the existing `hot-swap.ps1` mutating path against the unresolved old
installed service. Its force-close and work-disposition/recovery gaps must be
resolved in the concrete update plan. An installed transition must preserve old
data, drafts and request IDs, reconcile current work/holds/models/native ownership,
and retain a reviewed recovery/rollback path. A J Worker credential is path scoped
and must not be copied to the installed Worker.

Source checks, deterministic fixtures, real test pipes, WPF renders, native AutoIt
captures, independent visual comparison, model responses and installed acceptance
are distinct evidence levels. Report each at the level actually exercised.
