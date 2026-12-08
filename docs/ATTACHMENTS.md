# File and image attachments

Status: implemented in the core Worker, client SDK and native composer. Originals live once in the service's SQLite store, outside replaceable program output. The visible transcript and model input share immutable references; hiding binary transport and private assignments from the UI does not discard accepted context.

## Ownership and supported input

Import belongs to the authenticated owner. Supplying `profileId` or `conversationId` in JSON does not authenticate a caller. The Worker reserves that conversation for its existing profile before committing an import. Agent reads are confined to the authenticated profile and exact conversation. Import does not create a task, write a project folder, execute an attachment, or grant a plugin access to other conversations.

The current admission path accepts strict UTF-8 text without NUL (up to 1 MiB), PNG and JPEG (up to 16 MiB), recognized archive/package containers, and bounded opaque files (up to 16 MiB). Recognized containers include ZIP, 7z, RAR, TAR, gzip/tgz, bzip2, xz, DOCX, XLSX, PPTX and JAR. Image framing and dimensions are checked; this is not a claim of complete codec decoding or malware scanning. Image dimensions are limited to 16,384 per side and 40 million pixels. The native model adapter has its own stricter aggregate image budget; see [Model runtime](MODEL-RUNTIME.md). PDF, audio and arbitrary format conversion remain opaque until an appropriate handler is installed; they are never silently decoded as model text.

Original display names contain no directories and are bounded to 255 UTF-8 bytes. Returned references contain `id`, `revision`, `mediaType`, `originalName`, `length` and bounded metadata. They contain no local storage path, download URL or original binary data. Default original storage is bounded to 1 GiB and 256 entries per conversation; quota exhaustion returns an explicit failure. Removing a composer selection does not delete an original that may already be referenced by saved work.

## Shared commands and client SDK

Use `sdk.discover` for compact operation IDs and `sdk.describe {id}` for one selected schema. Transfer operations are advertised only when that Worker has the attachment module. Owner-only mutations are omitted from agent discovery. Public record types are in `Cerebral.Contracts.Resources`; `Cerebral.Client.AttachmentTransferClient` drives the same commands as the GUI.

| Operation | Input | Outcome |
|---|---|---|
| `resources.attachments.import.begin` | Stable request ID, profile, conversation, display name, exact byte length | Receiving upload or the existing completed receipt |
| `resources.attachments.import.chunk` | Same scope/request, upload ID, contiguous offset, bytes | Exact acknowledged interval; at most 256 KiB |
| `resources.attachments.import.commit` | Same scope/request and upload ID | Committing or one immutable completed reference |
| `resources.attachments.import.status` | Same request, profile and conversation | Receiving, committing, complete or missing |
| `resources.attachments.import.abort` | Same scope/request and upload ID | Partial staging removed, or original completed reference retained |
| `resources.attachments.describe` | Profile, conversation, exact attachment ID and revision | Bounded original metadata |
| `resources.attachments.read` | Same exact coordinates, offset and count | Exact range, at most 256 KiB |
| `resources.attachments.text` | Same exact coordinates, optional maximum UTF-8 bytes | Complete decoded text or explicit overflow |
| `resources.attachments.archive.inspect` | Profile, conversation, exact archive ID and revision | Validated bounded member listing without host paths |
| `resources.attachments.archive.extract` | Same exact coordinates | Idempotent disposable derivative receipt |
| `resources.attachments.archive.status` | Same exact coordinates | Ready, missing, expired or attention state without rerunning 7-Zip |
| `resources.attachments.archive.text` | Same exact coordinates, exact member path and byte limit | Strict UTF-8 member text with source attribution |

Four concurrent imports reserve at most 64 MiB of staging. Ten idle minutes expires incomplete staging. Worker restart discards incomplete bytes; committed references and request receipts survive. Commit and status/begin/abort observations share the same gate so staging disappearance cannot hide a concurrent successful SQL commit. A missing status is not proof that an earlier uncertain external request was never applied.

The client captures one `CerebralClient`, immutable `AttachmentImportBeginRequest` and seekable original stream. `UploadAsync` queries status before touching the stream; an already committed request needs no source reopening. An incomplete retry requires the same original bytes. Keep a read handle with `FileShare.Read` until completion or explicit removal to exclude normal concurrent writes. Do not bind an unresolved request to another service generation, profile or conversation. Each command is sent once; errors throw and retain `Snapshot` with the original request, uncertainty and diagnostic. Call `RefreshAsync` for read-only reconciliation. A user-requested retry calls `UploadAsync` on that same object. Never automatically replay unknown mutations with a new request ID.

Binary chunks are transport only: JSON uses base64 at the byte boundary, not as model language or persistent conversation text. Whole-text JSON responses must fit a 3 MiB serialized result; overflow directs the caller to ranges rather than clipping the original. Logs and activity retain compact command outcomes, not chunk bodies.

Archive originals remain immutable in SQLite. The Worker materializes only a disposable derivative below its attachment-artifact root and calls Cortex through fixed `7z_list`, `7z_test` and `7z_extract` operations. Admission rejects roots, traversal, alternate data streams, control/device names, links, case-insensitive collisions and listing/extraction disagreement. One archive is limited to 512 entries, 128 MiB expanded, 32 MiB per member and depth 12. Model preparation selects at most 32 strict-UTF-8 members within the caller's byte budget while retaining the archive itself as a separate `FileContentPart`; it never pastes base64 or the complete archive into conversation text. Derivatives expire after seven days, share a 512 MiB physical-byte admission budget, and are replaced idempotently rather than accumulated as build versions. A failed physical deletion leaves the receipt expired and unreadable, retains its expanded byte count and a bounded cleanup error, and is retried on later access. A new extraction is refused when remaining physical files cannot be cleared to make room. The temporary source copy is created before the final admission check, so this is not an instantaneous disk-usage ceiling. Cleanup also retries abandoned staging/source material; those files count against the cache while present. Public receipts never disclose the service filesystem path.

## Native composer and plugins

The Attach picker and file drop use the client SDK. Up to 16 references can be selected, with ready, retry and remove controls in a bounded scrolling draft area. An upload failure stays visible on its own row. Selected files must be sent or removed before changing chats or service connections. Unconfirmed submissions keep their request ID and frozen selection.

`AttachmentDraftSelection.Freeze` copies the exact ready references and metadata before asynchronous input hooks. `DesktopPluginHostAdapter` accepts empty visible text only if the host has a matching frozen attachment selection for that submission. A plugin cannot make an arbitrary empty request valid, and empty steering remains invalid. `WorkflowConversationSubmission.AcceptedContent` carries typed `FileContentPart` or `ImageContentPart` separately from `UserText` and any private `AssignmentText`. Confirmation clears only the corresponding selection. Saved history displays readable filename, type and size without expanding binary content.

Pending UI selections currently last for the application lifetime. Committed originals remain durable after exit. Cross-generation reconciliation after a Worker restart and saved draft restoration are not yet implemented; the UI refuses to silently rebind an uncertain import. Generic attachment-handler registration remains a planned extension, not a callable API.

## Evidence and focused acceptance

The final transfer lane passed 48 dispatcher/SQLite/stream checks, including actual Windows pipe calls and the real client adapter, plus 21 deterministic transport-failure checks (PAO 364080). The strict Worker and both desktop builds passed without warnings. The shown shared native composer passed 16 selection/host/view checks at 1024×768; the corrected current preview was visually inspected with all controls visible (364150). This is isolated shared-control evidence, not a full application/file-picker interaction.

A separate real Qwen 3.5 9B Chat workflow read an attached unique-marker text file and image, answered a spatial question correctly, reopened its SQLite history and used the earlier image in a later turn. Exact completed-request retry did not run inference again; model unload was confirmed (363702). Native prompt counts and evaluated input agreed. This establishes native model/Chat integration, not an installed desktop or GPU-specific claim. Current compaction retains nontext reference metadata rather than producing a semantic image summary; do not claim that such a summary exists.

Focused entries: Worker.Tests `--attachment-transfers-only`, `--attachment-artifacts-only`, `--attachment-direct-boundary <Cortex-state>`, `--attachment-worker-live <local-pipe.json>`, `--attachment-installed-live <Cerebral-data>`, `--resource-model-only`, and explicit `--resource-workflow-live <weights> <llama-server> <projector>`; Orchestrator `--check-attachment-composer-ui --preview <absolute PNG path>`. The direct boundary check is expected to deny a standalone console/test process. Positive Cortex archive acceptance must run through an authenticated Cerebral Worker owner route. Run live inference only when the selected resources and task scope permit it. The native composer fixture constructs no ConnectedWindow and does not read or write installed window/connection preferences.
