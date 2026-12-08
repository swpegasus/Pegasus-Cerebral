# Local Worker transport

Status: implemented Windows **same-user development host** and installed owner-pipe source route, protocol 1, with shared client routing and saved endpoint discovery. Same-user operation has real end-to-end integration evidence. Installed LocalService server/client admission, protected-binding discovery, desktop selection and service auto-start are wired in source and have native primitive tests. The management executable now exposes a read-only owner/path preview and a separate elevated apply action. Apply requires the exact previewed owner SID, a stopped service, an observed LocalService command containing `--installed-pipe`, and only then writes the protected machine binding. Configuration has a reviewed setup entry that is disabled for source-build layouts, uses Windows elevation only for that bounded apply action, rereads the protected binding, saves the installed-pipe preference and then starts/connects through the normal client. The current installer does not invoke that action, and no elevated or installed end-to-end run has been performed. Model upload over the pipe is also pending. This is the application command pipe, independent of Cortex's authenticated privileged application pipe.

Configuration's **Use local worker (pipe)** starts or reuses the development Worker, verifies its identity/data ownership and saves the connection. Both desktop programs observe the same declaration. Existing HTTP declarations remain HTTP. A pipe declaration has no HTTP fallback; unsupported model upload fails before opening the source file. Use normal local model-import commands for an accessible path until streaming upload is implemented.

`CerebralClient(LocalWorkerEndpoint)` routes the existing command and event API through the local pipe. `ConnectionPreferences.CreateClient()` selects transport; `ValidateHost()` checks product/protocol and the expected local data root. Saved declarations are bounded to 16 KiB and reject unknown, duplicate, wrongly cased and inconsistent transport fields. Invalid files produce an actionable disconnected state rather than an application-startup exception.

The public SDK's `CerebralClient.UploadModelAsync` is an HTTP byte-upload capability. With a local-pipe client it throws `NotSupportedException` before opening the source file, and it does not switch transports. `models.import` is a separate command for a path the Worker can access; it does not upload the caller's private file bytes. Callers should select the transport and operation explicitly and refresh the model list before retrying an HTTP upload whose receipt is unknown.

`LocalDevelopment.StartPipeAsync`, `DiscoverPipeAsync` and `StopPipeAsync` share a per-data-directory launch lock and discovery record. Pending launch intent is recorded before process creation. Discovery checks exact process ID, start time, executable, data path and Worker generation; an unresponsive or ambiguous live process does not authorize a second launch. Explicit Stop validates the same identity and requests normal service shutdown. A closed front end does not stop accepted work. Auto-start uses the saved setting; with auto-start off, discovery does not launch anything. Restart creates a fresh generation and updates the saved connection only against its expected revision.

`LocalWorkerEndpoint` identifies a pipe and the exact Worker generation. Start a local Worker with `--local-run --data <absolute mutable folder> --pipe-name <name> --pipe-instance <nonempty GUID in N format>`. Generate a new instance ID on each launch. This selects a generic service host with no HTTP listener. Without those flags, the transitional HTTP host remains available. Both hosts compose the same dispatcher, model runtime, workflow engine, scheduler and event hub. Accepted jobs remain service-owned when a window disconnects.

Use `Cerebral.Client.LocalWorkerClient` for `CommandAsync(CommandRequest, CancellationToken)` and `EventsAsync(CancellationToken)`. Each connection verifies product `Pegasus Cerebral`, protocol `1` and exact instance before sending a command. Windows `CurrentUserOnly` restricts both ends to the same user. The server refuses LocalSystem; this slice cannot be used to turn an installed system service into an owner endpoint without the separate owner-binding work. It does not grant Cortex Full Access. A request's saved `ProfileId` still narrows command access through the normal dispatcher. Omitting that profile uses the same-user owner route, not an external agent route.

Frames contain a four-byte little-endian byte length followed by UTF-8 JSON. Maximum frame size is 4 MiB; maximum JSON depth is 32. Empty, malformed, duplicated, unknown, missing or wrongly cased protocol fields are rejected. Commands retain their own argument validation. One command or event subscription is allowed per connection; no pipelining. Connection and hello verification have a combined ten-second client deadline. The server also bounds hello and request admission, and admits at most eight active clients.

An event subscription receives a `CommandResult` acknowledgement followed by `ServiceEvent` frames. Events are progress notifications, not the durable source of history. The existing bounded event hub may drop older notifications; consumers refresh persisted workflow state after reconnect or a sequence gap. No automatic command replay or TCP fallback occurs after failure.

Closing or cancelling a command connection cancels its dispatcher wait. Once dispatch may have begun, the client reports `LocalWorkerCommandUncertainException`: query the existing request ID or current state before deciding whether another operation is needed. Cancellation does not prove a mutation was undone. Explicit workflow cancellation remains a separate structured command. Server shutdown cancels active connection handlers.

The protocol and shared DTOs live in `Cerebral.Core/LocalWorkerProtocol.cs`; the client is in `Cerebral.Client/LocalWorkerClient.cs`, and the adapter in `Cerebral.Worker/LocalWorkerPipeServer.cs`. Transport framing never replaces command authorization or workflow idempotency.

Focused verification: `Cerebral.Worker.Tests --local-pipe-only` runs real Windows pipes against a deterministic command dispatcher. This proves framing, identity checks, events, bounded admission and disconnect cancellation, not installed service ACLs or real model inference. The actual Worker persistence check is a separate `--local-pipe-host-live` lane.

`Cerebral.Orchestrator --check-local-pipe-ui` starts an actual isolated Worker and verifies 21 client/discovery/lifecycle assertions, including two independent clients and event streams, continued service after client disposal, stale/foreign discovery rejection, normal exit and persistence after restart. It does not open the normal GUI or touch installed state. `Cerebral.Worker.Tests --workflow-desktop-live <absolute Orchestrator.dll> [absolute preview.png]` additionally drives an actual shown 1024x768 workflow window against a prepared review DLL: two field answers, one service submission, durable result, form collapse and hidden assignment/display separation. Its 19 shown-window checks use deterministic review content, not an LLM.

## Standalone Worker provisioning

The standalone Windows Worker installer has two explicit roles. **Remote managed Worker** registers an automatic delayed-start HTTP service, starts at port 2667, can select the next available port, and writes a bounded `.CerebralWorker` invitation containing the concrete LAN endpoint and a seven-day bootstrap credential. Setup binds one inbound TCP Windows Firewall rule to the exact installed Worker executable and finalized port, limits it to the Private profile and `LocalSubnet`, disables edge traversal, and fails installation if Windows does not retain that exact policy. **Local owner Worker** retains the protected same-machine pipe, opens no network listener, and removes a prior owned remote-Worker rule. A detected upgrade locks the installed role and data root so setup cannot silently convert an existing Worker or replace its controller assignment.

Pegasus Cerebral Configuration owns remote assignment. Importing the invitation first saves a pending local connection with a freshly generated replacement management key, claims the Worker with the bootstrap credential, verifies the new key, activates the connection, and then deletes the invitation when possible. A lost claim response is recoverable because the replacement key is persisted before the remote mutation. The Worker records the managing Cerebral installation ID, clears the provisioning identifier and expiry, and rejects a different controller. Repair and upgrade preserve a completed assignment. Generic settings writes cannot alter the assignment or management credential; Configuration uses the assigned owner route for bounded Worker resource and queue settings. Scoped peer grants remain a separate execution-only route.

The invitation is UTF-8 without a byte-order mark, human-inspectable INI text, strictly bounded to 16 KiB, and rejects unknown, duplicate, malformed, expired, wildcard, query-bearing, or fragment-bearing values. The main installer registers `.CerebralWorker` with the single-instance Configuration application, so double-click and the **Import provisioned Worker…** button enter the same durable activation queue. The service remains independent of either desktop window. Startup composes its dispatcher and schedulers but does not start a model process; models load only for admitted work and retain their configured idle-unload policy. Uninstall removes the firewall rule only after verifying that the fixed rule name is still grouped under Pegasus Cerebral and bound to that exact Worker executable, then removes the service while preserving service data and models.
## Installed owner binding and native route

The installed-pipe contract is present in `InstalledWorkerBinding`, `InstalledWorkerAdmission`
and the read-only `InstalledWorkerBindingStore`. `InstalledWorkerWindows` supplies native SCM,
pipe/process/token observations and exact owner/service ACL creation and validation. Worker
`--installed-pipe` reads the protected binding, verifies the running LocalService identity and hosts
only the owner pipe. `LocalWorkerClient.ForInstalledWorker` rereads and verifies the binding, SCM
service, connected server process and exact pipe ACL before completing the protocol hello, with no
HTTP fallback. The installed connection declaration contains no URL, access key, data path or pipe
name. Configuration and Pegasus Cerebral can select and auto-start this route when enrollment exists.
Live elevated enrollment and installed acceptance are still missing, so this source path is not yet
the deployed default.

Version 1 uses a strict JSON document of at most 16 KiB with exactly these fields:
`version`, `bindingId`, `ownerSid`, `serviceName`, `serviceAccountSid`, `workerExecutable`, and
`dataDirectory`. The installation ID is a canonical nonempty GUID in N format. The owner is an
explicit Windows account SID; the service is `PegasusCerebral` running as LocalService (`S-1-5-19`).
SYSTEM is not an implicit alternative. Program and data paths must be separate bounded local drive
paths. Unknown, duplicate, missing, null, malformed and unsupported fields fail closed.

The only production read location is the 64-bit machine registry key
`HKLM\Software\Pegasus\Cerebral\LocalTransport`, value `BindingJson` (`REG_SZ`). The reader bounds
the value before allocating it and checks the actual key security descriptor before and after the read.
The key must be owned by SYSTEM or Administrators, have a present protected DACL, and grant no
mutation/unknown rights outside those two principals. LocalService and the enrolled owner can have
read rights; they cannot enroll or replace an owner. Conditional/object-specific ACEs are outside this
fixed contract. An absent key means enrollment is unavailable; existing but incomplete or unprotected
metadata is an error. User preferences and imported configuration cannot replace this authority source.

Enrollment is an explicit elevated setup action receiving the **intended owner SID**.
The writer must resolve that SID as an individual account and show the selected account for approval.
It must not infer ownership from its elevated token, the console user, directory names, an access-key
file, the Cortex application credential, or existing directory ACLs. Over-the-shoulder elevation may
belong to a different person. Enrollment writes one protected `BindingJson` value after validating
the installed service account, executable and data root; an ordinary upgrade retains the binding.
Changing an existing owner is a separate explicit setup action. `InstalledWorkerEnrollment` now
resolves the selected SID as an individual account, prepares or preserves the binding and writes only
the protected fixed registry value. It refuses implicit owner rotation and verifies the protected read
after committing. `manage inspect-owner-pipe --owner-sid SID --data PATH` resolves and displays the
intended owner, exact service and paths without changing state. `manage register-owner-pipe` requires
the same SID again as `--confirmed-owner-sid`, elevation and a stopped service. It configures the fixed
service as LocalService with the exact prepared command, observes that stopped configuration through
the native reader, and then commits the protected binding. It never starts the service. Configuration
now presents the preview, preserves the signed-in owner SID across elevation, rejects a source-build
layout, verifies the committed binding, saves the installed transport and starts/connects separately.
The installer still does not invoke this flow, and its current paths/version metadata do not prove who
the owner is.

All admission facts must come directly from Windows: SCM service identity, connected pipe server
PID, process identity and the actual pipe caller token. Synthetic facts or a claimed owner SID
from JSON are never authentication. The pure policy now requires Running before trusting SCM's PID;
StartPending does not establish a valid service process identity. Validate the matching account,
executable and data root. Only the enrolled authenticated interactive owner is admitted; anonymous,
network-logon, session-zero and other-user clients are rejected. A same-owner RDP session is
permitted. Per-profile command restrictions continue to narrow the authenticated owner.

`InstalledWorkerWindows.ReadService()` queries only the fixed Cerebral SCM entry with read rights.
`CreateServer` creates a protected, local-only overlapped pipe; the service owns it, and the owner
receives explicit client read/write rights without FILE_CREATE_PIPE_INSTANCE. `ConnectClientAsync`
uses the same client mask, identification SQOS and a cancellable ten-second deadline. A connected
stream is not yet authenticated. `ObserveServer` / `ObserveClient` gather the real PID, image,
session, creation time and object ACL while holding a process handle. No SCM account string is
represented as a process token. `ReadAuthenticatedCaller` synchronously inspects the pipe's actual
caller token after a bounded nonsecret hello and reverts impersonation before returning.

`--installed-native-only` passes 24 checks using actual temporary Windows pipes, current-account owner
resolution/binding and exact service-command preparation, and synthetic
LocalService ACL fixtures: peer process/account/session metadata, exact ACL, caller token, duplex I/O,
wrong-owner denial, first-instance exclusion and cancellation. `--installed-binding-only` passes 89
synthetic binding/policy assertions plus canonical serialization, for 90 total. The ordinary `--local-pipe-only` lane passes 53 real Windows-pipe
integration assertions. Configuration's hidden `--check-ui` lane constructs the installed connection
path without issuing service commands or showing a window. These remain distinct from actual
LocalService enrollment/bootstrap/transport acceptance. No service, registry, trust or installed file
was changed by those checks.

`--installed-registration-only` adds four command-boundary checks. Missing, duplicate and undocumented
options and a confirmation SID different from the previewed owner fail before protected-state reads or
any registry, service, ACL or filesystem mutation. These checks do not prove elevation, SCM changes,
registry enrollment, start/reconnect behavior or an installed application run.

The remaining installed phase must exercise Configuration's reviewed preview/elevated-apply/start/
connect flow against a staged or installed layout, adopt the same pair from the installer only when
installation work resumes, and then verify a real reconnect cycle. Keep the
same-user `CurrentUserOnly` route separate, reject missing enrollment, retain no-replay/uncertain-outcome
handling, and provide no implicit HTTP fallback. No Cortex Full Access, credential issuance, service
identity change or configuration restore is implied by owner enrollment.
