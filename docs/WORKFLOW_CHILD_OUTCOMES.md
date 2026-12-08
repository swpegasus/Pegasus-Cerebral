# Reading exact child outcomes

Worker join summaries remain compact. Their full-result handles identify a current terminal child snapshot by run ID, revision and SHA-256. The new read-only `cerebral.host:child-result@1` command lets an admitted parent inspect that snapshot without replaying the child or broadening history access.

The optional Conversation action is exposed only when the accepted host supports the command. Older saved states default to unavailable. Its shape is flat:

```json
{"action":"childResult","runId":"<emitted child ID>","revision":7,"outcomeSha256":"<emitted lowercase SHA-256>","offset":0,"limit":16384}
```

The host derives the parent from the actual workflow context. In one read transaction it checks the current parent, dispatched effect, saved submission, admitted parent/child relation and applicable current collaboration grant. A run ID or digest supplied by a model grants no authority.

A `page` response returns an explicit JSON fragment. Offsets and lengths use UTF-8 bytes; offsets inside a code point refuse. Page limits are 4–16,384 bytes and `nextOffset` is the exact next byte position, or null at EOF. The full sealed outcome uses the existing ordered `Id, Revision, Status, Result, Error` producer and its original Engine serialization/hash domain. The reader enforces a 1 MiB raw stored-snapshot bound, a 128 KiB result bound, an 8,192-character error bound and a 182,272-byte sealed-outcome bound.

This is a current-snapshot reader, not immutable history. If the requested revision or digest is stale, an authorized response may return only the same child's current terminal handle, with no page bytes. The caller must explicitly request that handle at offset zero. It is never silently adopted or spliced into an earlier page sequence. Missing, incomplete and nonterminal snapshots fail explicitly.

Conversation accepts only advertised handles or explicit stale restarts. It correlates each response with its saved request, parent and page bounds, and permits at most eight distinct child-page requests in that accepted turn. Existing context and execution budgets can impose a smaller usable window. The native reader supports bounded pages; the Conversation limit is not a promise that every maximum-size outcome fits in one model context.

A successful read does not make a Failed or Cancelled child successful, establish tool execution, accept a task, or authorize a retry. The existing blocking join and mandatory workflow evidence remain unchanged. The reader performs no model or provider calls.

## Research context

The user-identified reference is [GVS5H: Gorilla vs. 5 Humans](https://arxiv.org/abs/2608.26480v2), whose manager and fresh-context workers coordinate through a persistent ledger. Cerebral retains its typed task, assignment and review contracts; this reader addresses access to worker outcomes when compact summaries omit detail. It introduces no fixed worker count, model selection or benchmark-performance claim.

## Verification

The source completed independent review and affected compilation. On 2026-11-30, the final focused controlled integration session passed all 30 checks with exit code 0 and no timeout or output truncation. It exercised the production Conversation action, admitted owner handler and private SQLite store with scripted model adapters, including exact native same-child page evidence and negative controls. Evidence: PAO job `bda5c073a7c74c8cad741512cddfd59c`, request `4e1e11dafca448799c4c1cbcd45c29d0`.

Earlier schema, admission/setup, page-detector and manual execution-reservation accounting failures remain failed historical receipts; this pass does not reclassify them. This qualifies the controlled integration tier only. It does not prove live model or GPU behavior, provider execution, enrolled installed-pipe access, or deployment readiness. Those checks remain separate and pending.
