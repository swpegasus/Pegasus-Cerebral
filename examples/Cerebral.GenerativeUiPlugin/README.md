# Interactive Responses (optional scaffold)

An AI can compose a small native interactive response as untrusted declarative data. This source-only example contributes a desktop message decoration and a separate stateless Worker composition tool. It adds no runtime packages, Google account, API traffic, installer wiring, automatic enablement or host/SDK changes. The desktop manifest defaults to disabled. Normal chat remains available when either plugin is missing or disabled; the accepted message remains ordinary fenced text.

## Accepted-message route

With the independently admitted/enabled service plugin, the existing Worker `IServicePlugin` / `IToolExtension` seam exposes `generative_ui.compose`, capability `generative-ui.compose`. Existing profile/tool authorization still owns admission; this example grants nothing. Its single `document` argument is a JSON string. The tool validates the same parser used by the renderer and returns `assistantMessage`, `validated=true`, `rendered=false`. The agent may return `assistantMessage` verbatim as the entire accepted assistant message. There is no automatic tool-result promotion or synthetic assistant message.

With the independently admitted/enabled desktop plugin, `DesktopMountMessageDecoration` at `message.decorations` recognizes that accepted assistant message. It appends native WPF text, choices and the fixed action button to the original message. It does not replace or rewrite persisted text, copy text or model context. Prose before/after the fence, truncated messages, other roles, other conversations and malformed documents cannot activate a view.

Example complete accepted assistant message (LF line endings):

````text
```cerebral-ui
{"schema":"pegasus.cerebral.generative-ui/1","viewId":"plan","revision":1,"title":"Choose a plan","components":[{"id":"pace","kind":"choice","text":"Pace","options":["Slow","Fast"]},{"id":"apply","kind":"stage-response","text":"Continue"}]}
```
````

To update, return another complete document with the same `viewId` and a larger `revision` in a new accepted assistant message in the same chat. Old actions fail their revision check. Equal revision replay requires the same message ID and exact body. Views have no persistence beyond the current desktop conversation binding; changing generation/session or disposing the plugin invalidates actions. Unloaded views cannot act. A cap of eight distinct view IDs per binding fails closed rather than evicting revision history. Reusing a new ID after capacity requires a new conversation binding.

## Catalog and action boundary

Every document has exactly `schema`, `viewId`, `revision`, `title`, `components`. Identifiers are 1–64 ASCII letters/digits/underscore/hyphen. Revisions are integers 1–1,000,000,000. Titles are 1–120 characters. Input is at most 32,768 UTF-8 bytes, JSON depth eight, with 1–48 flat components. Unknown, duplicate or missing fields are rejected. Labels reject control/format characters except line feed/tab; labels still remain visibly AI-composed untrusted text.

Each component has exactly `id`, `kind`, `text`; `choice` also requires `options`. Supported kinds:

| Kind | Native control | Bound |
| --- | --- | --- |
| `text` | Wrapping plain TextBlock | 2,048 characters |
| `choice` | Label and ComboBox | 120-character label; 2–16 unique options of 120 characters, 64 options total |
| `stage-response` | Fixed “Use selections in draft” button | At most one, requires at least one choice; model text does not rename the effect |

Nothing interprets model-provided XAML, HTML, JavaScript, scripts, URLs, remote schemas, dynamic types, bindings, templates or tool names. No file/network/process access or arbitrary native event/function dispatch exists in the catalog.

The fixed action requires a native user click, loaded current view, exact conversation generation/session and current view revision, a selection in every choice, and an empty current draft. It sends only a host-formatted JSON selection response through the existing `ReplaceDraftAsync` with exact binding and expected draft revision. Host permission/ownership checks remain authoritative. It never submits, steers, runs tools or grants permission. An uncertain/refused result tells the human to inspect the draft and does not automatically retry. User changes to a nonempty draft are preserved.

## Upstream research and licensing (checked 2026-11-28)

[Google's November 11 A2UI 1.0 announcement](https://developers.googleblog.com/a2ui-10-build-delightful-fast-reliable-agentic-experiences/) describes agents composing data rendered with application-native catalogs. This is the relevant architectural direction. [Stitch's official codelab](https://codelabs.developers.google.com/design-to-code-with-antigravity-stitch?hl=en) instead uses an authenticated design/MCP service and generated web designs; that service is not used here.

The actual [A2UI v1.0 envelope schema](https://github.com/a2ui-project/a2ui/blob/main/specification/v1_0/json/agent_to_renderer.json), [shared types](https://github.com/a2ui-project/a2ui/blob/main/specification/v1_0/json/common_types.json) and [protocol](https://github.com/a2ui-project/a2ui/blob/main/specification/v1_0/docs/a2ui_protocol.md) were inspected. They define version `1.0`, catalog-based components, create/update/data/delete operations and typed RPC envelopes. **This example uses a separate Cerebral schema and is not an A2UI implementation or compatibility claim.** An adapter needs pinned schemas, explicit capability negotiation, catalog mapping, ordered lifecycle tests, bounded data binding and separate review of RPC/user activation. Do not load upstream URLs dynamically to validate/render a view.

[Official upstream LICENSE](https://github.com/a2ui-project/a2ui/blob/main/LICENSE) is Apache-2.0. This example independently implements the local catalog; no upstream code, schemas, renderer, assets or license text were vendored or modified. If an adapter later copies upstream material, preserve its license, applicable notices and modification attribution in that separate change. Upstream main is mutable; pin a reviewed revision before adopting it.

## Verification and remaining integration

The standalone source-linked console checks under `tests/Cerebral.GenerativeUiPlugin.Tests` verify parser boundaries, conflict/replay handling, stale revisions and conversation isolation with deterministic data. They do not exercise WPF, the Worker dispatcher, permissions or a real model. Both plugin projects support `CerebralSdkDirectory` for reviewed DLL references, avoiding shared-project rebuilds during coordinated verification; ordinary project references remain available for a future integrated build.

The reviewed SDK leaf builds now pass for both plugins. A separate `Native/Native.csproj` fixture passed 37 checks using actual WPF controls/window lifetime with fake hosts and direct service calls, including complete serialized-output size boundaries; the 34 source-linked parser/lifetime checks remain a separate unit-test tier. The composer rejects a complete serialized result exceeding the existing Worker's 32,768-character ceiling before success, including expansion from JSON escaping. See `VERIFICATION.md` for exact pins, evidence and limitations. No SDK copies are included in the plugin output folders.

Root owns admission/packaging and coordinated integration. No shared routing hunk is needed for the accepted-message route. Direct tool-result rendering is intentionally not implemented: a future version would require a host-owned envelope carrying exact chat/message/package generation and view lifetime, with the same permission checks. Required before product delivery: verify real accepted-message/journal integration and actual host draft permission/revision refusal, run Worker dispatcher permission/disabled/missing-plugin tests, and review plugin package admission. No install, trust, grant, real model, visual inspection, live service or end-to-end claim is made by the scaffold.
