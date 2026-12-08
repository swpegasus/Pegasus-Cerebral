# Pipes, MCP and tool discovery

Use this entry when selecting a tool route, adding a local connection, or diagnosing an unavailable capability. Current task authority and applicable project instructions govern actions; discovery and retained guidance do not expand permission.

1. **Choose the owner.** Use a product's typed semantic API for its state. Cortex continuity tools retrieve and record knowledge; PAO performs supported local operations. A successful call on one surface does not establish the other. Ordinary reads and source edits need proportional checks, not privileged-update ceremony.
2. **Discover the actual contract.** Inspect the exposed tool list and selected operation schema: required/allowed fields, version, bounds, side effects and cancellation. Cache useful metadata; rediscover after a material connection, version or identity change. Do not infer a method from an old example or invent a generic relay.
3. **Validate the connection.** For an authenticated local pipe, verify the expected OS peer, session, executable and protocol using the owning implementation. Cortex native hello is its own contract. MCP lifecycle varies by revision; follow the runtime's supported revision instead of prescribing one initialization/session sequence to every server.
4. **Send the smallest complete request.** Use explicit project/namespaces, paths and separately typed arguments. Namespace selection is not an identity grant. Preserve the original request identity for an accepted mutation; do not put credentials, raw hello frames, transcripts or unrelated settings in context or logs.
5. **Interpret the typed result.** Distinguish unavailable, rejected, accepted, working, completed and uncertain. Check the operation-specific result or postcondition. Transport success, process exit and business success are different evidence. Keep mechanical revisions and receipts internal unless a conflict, recovery or handoff needs them.
6. **Return useful information.** Report the outcome, material evidence tier, issue and next action. Retrieve a selected resource range or exact record instead of transferring a whole library. Test new protocol behavior with synthetic state and an explicit profile provider; do not redirect a shared live store for a test.

If a tool is absent from this chat, report missing exposure; do not conclude that data is lost. A stopped user execution host differs from an unavailable privileged service; the tray is not an ordinary PAO execution dependency. A peer/version mismatch prevents readiness and does not authorize killing another process. An uncertain accepted effect requires the original receipt/status, not a new request.

Example: inspect a descriptor, validate the peer and supported operations, make one bounded read, then check its result. A descriptor alone establishes discovery. A fake provider establishes fixture behavior. A real pipe call with verified identity establishes that integration only; deployed user-flow acceptance remains separate.

Related entry points: Cortex continuity; Windows files and elevation; Forward updates and receipts.

References: Pegasus Cerebral `docs/cortex-agent-operations.md`; Pegasus Cortex `CortexV2McpContract.cs`, `CortexResidentServer.cs` and `CortexResidentRuntime.cs`. The [official MCP revision notes](https://blog.modelcontextprotocol.io/posts/2026-07-28/) explain why lifecycle assumptions must be version-specific; they do not establish the installed Cortex revision.
