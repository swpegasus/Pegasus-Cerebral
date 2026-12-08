# Runtime agent directory v1

The directory is passive discovery of **current owned contexts in one Main chat and its current project**. It is separate from `availableHelpers` (the delegate helper catalog), retired one-off history, and the human's permanent Codex development-team roster in `component-chats/component-chats.json`. Codex thread IDs are not product ContextId/ProfileId/ConversationId/RunId values. No development roster ships through this directory.

## Entry points and authority

| Entry | Version and arguments |
| --- | --- |
| Native workflow command | `cerebral.host:agent-directory@1`; an `AgentDirectoryRequest` |
| Conversation action | `{"action":"agentDirectory","request":{...}}`, advertised only after accepted history reports `agentDirectoryAvailable:true` |
| Owner read | `collaboration.workflow.directory@1`; `{mainConversationId,request}` |
| Human-owner publication | `collaboration.workflow.directory.publish@1`; the full publication object below |

The authenticated owner route rejects an agent ProfileId as authority. Native reads derive Main/project from the actual saved, dispatched command, current source run and owned Coordinator/worker lineage. They recheck the accepted/current execution policy. An ordinary owned worker needs neither `agents.delegate` nor a Cortex grant to read. Discovery does not permit delegation, messaging, file access, execution, or capacity reservation. There is no native/model publication action.

The first history admission defaults to unavailable for older saved states. Every actual native read still checks its saved effect ID/version/arguments/source tuple and current scope. Missing or changed ownership refuses; it never falls back to global profiles, another Main, current private instructions, transcripts, provider-private SourceId, grants, or inferred working directories. Lookup performs no provider discovery or folder I/O.

## Read requests and results

A list request is `{query?,limit?,afterAgentId?,ownershipRevision?,snapshotToken?}`. All optional values must be omitted when absent, not supplied as null. Default limit is 8, maximum 16. Detail is exactly `{agentId}`, mutually exclusive with list fields. **agentId is the saved ContextId**, not a profile ID or a run ID.

For example, these are the production action and bounded search shapes exercised by the fixture:

```json
{"action":"agentDirectory","request":{"limit":2}}
```

```json
{"query":"compiler fixture-project","limit":2}
```

The owner wraps the same request with its actual `mainConversationId`. Typed callers use `AgentDirectoryRequest`; its converter emits the same closed list/detail wire.

`AgentDirectoryRead` returns these camel-case fields:

- `schemaVersion:1`, `mainConversationId`, nullable `projectId`, `ownershipRevision`, `snapshotToken`, `observedAtUtc`.
- `disposition`: `page`, `detail`, or `stale`; `limit`, `items`, nullable `detail`, nullable `nextAfterAgentId`, `hasMore`, `scopeComplete`, `historyIncluded:false`, and fixed `semantics`.
- Each list entry: `agentId,name,role,purpose,purposeTruncated,briefSource,status,lifetime,retired,publicMetadataDeclared,locationDeclared`.
- Detail: `entry`, nullable accepted `profile` (`profileId,revision,name,purpose,purposeTruncated`), `conversationId`, nullable `runId,runRevision,fullTask,attemptId`, and `publicMetadata`. A present `fullTask` is an exact task coordinate; no task body is loaded.

Roles are `coordinator` or `worker`; lifetimes are `persistent` or `oneOff`. Status is an observation of the existing instance/pending/recovery state, not a runnable/idle/slot guarantee. It is sampled on each page, not an atomic all-run snapshot. Purpose comes only from an accepted run's profile brief. Unadmitted or unavailable briefs have `briefSource:"unavailable"`, empty entry purpose and null profile; there is no private/current-profile fallback.

A current retired persistent context retains `retired:true`. Settled retired one-offs moved to existing history are not current directory members; exact lookup of an absent/nonmember ID refuses instead of searching history. Missing publication gives `publicMetadataDeclared:false` and empty public extras. A deliberately published empty replacement has `publicMetadataDeclared:true` with empty extras.

### Search and paging

Search is case-insensitive substring matching: every space-separated term must match at least one public searchable field. Fields are context ID, display name, role, bounded accepted purpose, actual project ID, declared keywords/project terms and reference labels. It does not search location values, instructions or bodies.

Rows are ordered by ordinal ContextId. First page omits all three continuation fields. When `hasMore` is true, send the returned `nextAfterAgentId` as `afterAgentId`, plus the same query and the returned `ownershipRevision` and `snapshotToken`. All three continuation fields must travel together. For example, using an actual first-page result:

```csharp
var continuation = new AgentDirectoryRequest(
    Query: originalQuery, Limit: page.Limit,
    AfterAgentId: page.NextAfterAgentId,
    OwnershipRevision: page.OwnershipRevision,
    SnapshotToken: page.SnapshotToken); // Only when page.HasMore.
```

Membership, public metadata, revision, and token derive from one consistent owner read. The token binds Main/project/revision/query and the ordered public/accepted-brief projection; it excludes transient run revision/status, so a caller's own read does not invalidate its next page. Publication/membership changes invalidate the chain. A stale result has no items/detail/cursor and `scopeComplete:false`: discard accumulated rows and explicitly restart, never splice or silently retry. An invalid cursor refuses.

`scopeComplete` means all matches for this selected query have been delivered, not global or historical completeness. Detail has empty `items`; list has null `detail`.

## Public metadata and folder locations

Publication is a full replacement:

`{requestId,mainConversationId,contextId,projectId,expectedOwnershipRevision,metadata:{keywords:[],projectTerms:[],references:[]}}`

All fields and all three arrays are required; `projectId` must be explicitly the actual value or null. Null/omitted arrays are invalid. Reference variants are closed:

| kind | Fields |
| --- | --- |
| `project` | `kind,label,projectId` |
| `root` | `kind,label,projectId,rootId`, optional `location` |
| `context` | `kind,label,contextId` |

Project/root references must name the actual current project; context references must name current members of the same Main. A root ID is an owner declaration, not a filesystem/native identity. Optional location must be omitted, not null:

```json
{"kind":"folderPath","hostLabel":"owner-declared-fixture-host","pathStyle":"windows-drive-absolute","value":"C:\\Public\\DirectoryFixture"}
```

This source-fixture example is a declaration, not an observed existing folder. The list returns only `locationDeclared`; exact detail returns the value and fixed semantics identifying locations as **human-owner-published, unverified reference data**. Host labels do not verify remote ownership. No path normalization, environment expansion, existence check, native-ID lookup, resolution or access is performed.

Supported styles are `windows-drive-absolute` and `posix-absolute`. Windows requires a drive letter, one colon and backslash separator grammar; later colons/ADS, mixed separators, UNC/device/extended prefixes, invalid characters, dot/empty segments and trailing segment dots/spaces refuse. POSIX requires one leading slash, no backslashes, double-leading slash, dot or empty segments. URI and relative forms are unsupported. Strict Unicode applies. An unpublished location stays unavailable; it is never inferred from Navigation.Path, working directories or allowed roots.

### Bounds

| Value | Limit |
| --- | --- |
| Current owned members | 64; no history expansion |
| Read request / publication input / complete read response | 4,096 / 8,192 / 16,384 UTF-8 bytes |
| List page / search | 1..16 rows, default 8; query 1..128 characters, at most 8 space-separated terms |
| Keywords / project terms | At most 16 each; each nonempty term <=64 characters; case-insensitive duplicates refuse |
| References | At most 8 total/member; duplicate reference identities refuse |
| IDs / names and reference labels | Directory IDs <=128 ASCII letters/digits/dot/hyphen/underscore; names/labels <=128 characters; actual host identity restrictions still apply |
| Entry purpose / detail accepted purpose | <=256 / <=1,024 characters; descriptive clipping is marked `purposeTruncated` |
| Location | Host label <=64 characters; value <=1,024 characters **and** 1,024 UTF-8 bytes |
| Saved public metadata | Canonical JSON <=4,096 UTF-8 bytes/member; explicit aggregate <=262,144 bytes over current members |
| Conversation reads / publication receipt window | At most 8 requested reads per run; 16 recent publication receipts |

Closed schemas and raw parsers reject unknown/case-aliased/duplicate fields, wrong types, coerced or nonliteral integers, invalid Unicode and out-of-range values. Coordinates/locations are never clipped. An oversized response refuses with guidance to request a smaller page.

## Publication identity, CAS and replay

Use the shared helper; do not hand-build a digest or submit canonical bytes:

```csharp
var encoded = AgentDirectoryContract.PublicationIdentity(
    mainConversationId, contextId, projectId, expectedOwnershipRevision, metadata);
var request = new AgentDirectoryPublication(encoded.RequestId,
    mainConversationId, contextId, projectId, expectedOwnershipRevision, metadata);
```

These variables must come from the actual owning scope and current directory read. The helper derives `directory.publish.v1.<64 lowercase SHA256 hex>` (85 characters) using a fixed UTF-8 JSON writer: domain/schema `cerebral.agent-directory.publish/1`, Main/context/project (including null), ORIGINAL expected revision, and complete validated metadata. Fixed property order, preserved array order and exact strings define identity. The server independently recomputes it before receipt lookup/CAS; changed payload under the same ID refuses, including after pruning. Expected revision is a nonnegative literal Int64 below MaxValue.

The existing StateStore transaction revalidates actual current owner/project/member and references, returns an exact recent replay's **original receipt before fresh CAS**, or checks current ownership revision and commits. Owner and membership records receive the identical canonical metadata string; root revision and receipt append commit together. Explicit empty arrays clear public extras but store a nonnull canonical value, distinct from legacy/never-published null. Malformed present metadata refuses even on direct owner reads.

Receipt fields are `requestId,mainConversationId,contextId,projectId,expectedOwnershipRevision,committedOwnershipRevision,publishedAtUtc`. The rolling recent window retains 16, pruning oldest deterministically; it does not impose a lifetime publication limit.

A pruned exact original request still has its old revision and refuses `directory_publication_expired_or_stale` without another write. Missing receipt proves neither commit nor noncommit. Inspect current detail/revision; never automatically rewrite the old action with a fresh revision/key. A deliberate new owner publication uses the current revision and therefore a new content-bound ID. Receipt identity is not a permanent ID-only historical lookup or a filesystem/effect acknowledgment.

Owner-task CLI/stdio presentation retains its existing sanitizer and `exactBodyProof:false` boundary; sanitized stdout is not loaded exact-body proof. See [OPERATOR-MCP.md](OPERATOR-MCP.md).

## Source and verification handoff

Primary implementation: `src/Cerebral.Contracts/Collaboration/AgentDirectoryContracts.cs`, Worker `MainContextBindings.Directory.cs`, `OwnedTaskWorkflow.AgentDirectory.cs`, `WorkerAgentDirectoryEffects.cs`, and Conversation `ConversationAgentDirectory.cs`, with narrow registered history/action/owner-route plumbing. The isolated existing fixture is `CoordinationHarnessBindingTests.RunAgentDirectoryOnlyAsync`; selector: `--agent-directory-only`. Other default/child/owner test modes remain separate.

Root reported these corrected-cohort results on 2026-12-01:

| Check | Actual receipt and result |
| --- | --- |
| Corrected Worker build | Job `a409b027c9154f34a3c7a3f9343b2ef0`, RID `2f9839f874a64e4f81325344ec80f488`; exit 0, new directory RunId nullable warning removed |
| Directory scenario | Job `e827a131de8a48d68ed26753c116e177`, RID `1a6f39f9fdf24828802e5fdbbd510b2e`; **PASS39**, exit 0, no timeout/truncation |
| Main reply regression | Job `11d7b9acfa46441cadc5ea710fb89d95`, RID `39ea323f17684272bc856f0952545351`; **PASS11**, actual owned/scripted/private-SQLite tier |

Directory evidence covers actual owned Main→Coordinator→five workers, production Conversation/native handler and journal CallId/result, private SQLite, paging/search/detail/public metadata, replay/expiry, raw-input/path/bounds/privacy controls and preserved worker authority, with **scripted models**. It is not installed-owner pipe, live provider/model, GPU/hardware, published-folder access or deployment proof.

Corrected handler SHA256: `d1334be206c66486ea2e9e19bb58f6f5193d5eba8238c015552674d522c38bfb`. The earlier PASS39 job `41c3c79625c34dacb3176bebffe2f9d4` / RID `94de2c136fc0404a9f865287e2095750` belongs to the pre-guard source cohort. The original `build/AgentDirectory-01a2261c-d95d/source-freeze-v1.json` remains historical: Root's composed records cover the later handler correction and separate Programming selector. Root owns combined postflight/report and further runtime allocation.
