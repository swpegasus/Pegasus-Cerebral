# Pegasus Cerebral desktop design

Status: implementation specification for rebuild M4, 2026-09-26. This is a concrete refinement of [REBUILD.md](REBUILD.md) and [REBUILD-CONTRACT.md](REBUILD-CONTRACT.md), not a claim that the redesigned interface already runs. Keep the native .NET 10/WPF applications and existing service ownership. No web shell or new UI framework is required.

M4 shell source now provides `ConnectedWindow.ComposeApplicationSurface`, named Chat/Files/Work/Tools selection, one compact app row, an actionable connection banner, a bounded conversation/composer grid, and explicitly opened plugin panels. Native composer, answer, sidebar and workspace-action controls retain their compatibility mounts; workspace actions appear through the navigation overflow. Required questions use the composer region, and narrow layouts move secondary input controls into an anchored options panel. Header/navigation/question layout fixtures exercise these source changes; their execution evidence must be reported separately. The new Work surface has separately passed actual shown-window/Worker-pipe acceptance at 1024x768 and actual 96 DPI, including two-field answers, durable completion, form collapse and hidden-context separation. Header/navigation fixtures also cover compact widths and simulated scaling; actual 150/200-percent monitor acceptance is still pending. Virtualized navigation, the full new transcript projection, attachment UI, precise token counters, and Configuration's grouped navigation remain separate work below.

The everyday experience is a conversation workspace: a compact navigation rail, readable conversation, dependable composer, and optional useful panels. Use the client's information hierarchy as a reference, while retaining Pegasus branding and the native plugin surface. Connection, model and permission administration belongs in **Pegasus Cerebral Configuration**. The lead agent is **Cerebral** in visible labels; internal compatibility identifiers can retain their existing values.

## 1. Source assessment and implementation seam

The current shell already supplies useful behavior. Reuse it instead of discarding it with a visual rewrite:

| Current source | Reuse | Change |
|---|---|---|
| `src/Cerebral.Desktop/Ui.cs`: `Ui`, `ConnectedWindow` | Client lifetime, reconnect, service events, operation handling, existing controls | Separate connection lifetime from fixed header/tabs/status composition; centralize theme resources |
| `src/Cerebral.Orchestrator/OrchestratorShell.cs`: `ConversationPage`, `UpdateConversationLayout` | Send/steer/stop handlers and existing control identities | Replace the stacked header/DockPanel layout with the bounded shell grid described below |
| `src/Cerebral.Orchestrator/OrchestratorNavigation.cs` | Project/conversation/pin commands, context menus, saved selection | Compact search/actions, virtualization and bounded loading; remove permanent explanatory labels |
| `src/Cerebral.Orchestrator/OrchestratorTurnActivity.cs` | Lazy activity details, stable entry IDs, scroll-position protection | Bind new event/run projections, preserve global chronology, render a single compact turn row |
| `src/Cerebral.Orchestrator/OrchestratorDesktopInteraction.cs` | Binding generations, draft revisions, uncertain-submission IDs | Move new workflow submission/answers to the durable workflow command route; do not turn private instructions into a composer draft |
| `src/Cerebral.Orchestrator/OrchestratorDesktopPlugins.cs` and `OrchestratorPluginWorkspace.cs` | Native panels, composer/text-entry mounts, input toggles, workspace callbacks | Mount within the new shell; preserve stable public behavior and remove numeric tab-index assumptions |
| `src/Cerebral.Desktop/SelectableMarkdown.cs`, `MarkdownView.cs`, `TextContextMenus.cs` | Native selection, links, code/diff presentation, spelling and text menus | Apply theme resources and content-width policy; do not replace with nonselectable text |
| `src/Cerebral.Desktop/WindowSizing.cs`, `WindowPreferenceStore.cs`, `DesktopApplicationInstance.cs` | Per-monitor layout, saved window state, one-instance activation | Persist named surfaces and explicit sidebar choices; clamp restored sizes to the current monitor |
| `src/Cerebral.Orchestrator/OrchestratorTray.cs` | Hide to tray, explicit Exit, reopen/focus | Keep lifetime behavior separate from layout changes |
| `src/Cerebral.Integrator/IntegratorWindow.cs` and its feature partials | Model/profile/provider/settings commands and validation | Replace nested tab towers with one grouped settings navigation and one detail page |

The smallest safe shell seam is a protected composition method on `ConnectedWindow`, called after the derived window has constructed its controls, that mounts an application-owned `FrameworkElement`. It must not call a virtual builder from the base constructor. Keep the existing client, lifetime, service-status event and reconnect methods behind this seam. Initially retain the standard composition for Configuration while Cerebral switches; then move Configuration to the same seam. Do not create a second client/session scheduler in a view model.

Put Cerebral layout construction in `OrchestratorShell.cs`, a partial of the existing window, so behavior can be ported independently. Put shared brush, spacing and control resources in `Cerebral.Desktop/DesktopTheme.cs` (or one resource dictionary), with `Ui` consuming those resources. Extract a small `ConversationPresentation` adapter when the new journal binds to the desktop: it maps saved event/run/question state into display items without owning or mutating execution. The adapter must not mirror the entire history into a second mutable conversation store.

Named page selection replaces `Tabs.SelectedIndex = 0/2` in interface/plugin callbacks. Preserve existing `AutomationId` values where the same action remains. New IDs describe stable actions, never display text, list position, model name or transient state. New public plugin APIs are documented and versioned when implemented; this document does not make an unimplemented mount callable.

## 2. Cerebral shell

Use one top-level grid with a compact app row and the workspace below. Retain the ordinary Windows title bar, system menu, snap, move and resize behavior. Do not spend a second large row repeating the product title or describing how the service works.

```text
Windows title bar: Pegasus Cerebral
App row: [navigation]  Chat  Files  Work                    [panels] [settings]
┌ Left navigation ───┬ Conversation ──────────────────────┬ Optional panel ┐
│ Search             │ Title / project        [details …]│ Plugin tabs     │
│ + New chat   […]   │                                    │                 │
│                    │ User message                       │ Book / files /  │
│ Pins               │ ▸ Reading source · 4 calls         │ review / other  │
│ Projects           │ Cerebral response                  │ plugin content  │
│   Project          │                                    │                 │
│     Conversations  │                                    │                 │
│ Recent             ├ Active question / request review ──┤                 │
│                    │ Composer                           │                 │
│                    │ Send Stop Steer  input controls    │                 │
└────────────────────┴────────────────────────────────────┴─────────────────┘
```

App row is 40–44 device-independent pixels (DIPs). It contains navigation/panel toggles, named surfaces, and one Configuration action. A small connection indicator may sit beside settings; normal connected status does not need a full-width footer. Disconnection or a material error gets a compact actionable banner inside the workspace, never a second permanent toolbar. Connection details remain available in its menu.

The conversation header is one 40–48 DIP row with title, a small project chip when relevant, and an overflow menu. Title uses ellipsis and a full tooltip. Routine profile/model/helper counts are in **Conversation details**, not permanent status prose. An active waiting/error state is concise and actionable; detailed failure evidence remains in activity. Refresh, compact, retry connection, project association and knowledge settings are menu actions. Knowledge settings opens its actual Configuration page.

Keep Chat, Files and Work as compact named surfaces; put direct Tools under the app overflow or Work diagnostics. Files/Work do not require duplicate product banners. Use a selected conversation/project binding when moving between these surfaces. Opening a file from chat selects Files and the exact resource without losing the draft or conversation selection.

## 3. Left navigation

Default width 248 DIPs; user resize range 208–336. One search field at the top, then **New chat** and a compact **New**/overflow action. New project, add existing project, grouping folder and module actions live in that menu. Plugin workspace actions use the same placement rules, rather than each adding a new toolbar row.

The tree contains Pins, Projects and Recent conversations. User-created project grouping folders may nest. No model/agent status entries appear here. A project can have a display name different from its folder name; preview its intended path in details, without creating directories merely by creating a chat or project entry.

Rows are 30–34 DIPs, with a single-line label and optional small active/unread indicator. Selected background and focus outline remain distinguishable. Right-click offers appropriate Open, Rename, Pin/Unpin, Move, and supported archive/remove actions; the menu targets the clicked row. Destructive actions follow their actual existing policy. Double-click opens a resource rather than unexpectedly renaming it. F2 renames a selected renameable item.

Search is debounced and bounded. Preserve expansion, selection, draft and scroll position on refresh. Use virtualized data-bound items or bounded pages, not a recursively materialized complete history. When more items exist, offer a clear load/search path. Do not show an agent status footer, selected-row explanatory sentence, or full repository path permanently.

## 4. Transcript and activity

Keep the main reading column centered with an approximately 880 DIP maximum for prose and composer, growing to available width on smaller windows. Tables, code and diffs may use the wider available center area. Prose wraps; code has its own horizontal scroll when necessary. The transcript owns vertical scrolling. Avoid nested vertical scrollbars around ordinary text messages.

User prompts and Cerebral responses use separate rounded message surfaces. Speaker identity is compact and correct. Helper attribution uses the configured helper name, not Cerebral. Each actual prompt/response has Copy and other relevant actions in a footer plus local time at bottom right; the portable preference chooses 12-hour AM/PM (default) or 24-hour display. Activity rows have no message timestamp. A highlighted date separator appears only when the local calendar day changes. Preserve native select/copy/select-all and accessible link activation.

Render one collapsed activity line between the relevant user message and final response. During work it shows the latest meaningful phase and call count, for example **Reading project files · 4 calls**. Do not render every token update or raw structured model frame. Completed activity stays collapsed unless the user opened it. A new message starts a new turn line; it does not wipe the preceding turn's saved evidence.

Expansion lists calls, helper events and service updates at their actual chronological position. Iteration grouping is allowed only if it preserves chronology: interleaved helper events must not be moved into a misleading global agent group. Use short call labels with distinct operation/source identity when needed. A call expands into readable arguments and output; strings containing source code render as code, with XML/JSON escapes decoded only in the derived display. Keep original structured data retrievable. Diffs use added/removed styling and text markers; a failed command is not a diff.

| Current run condition | Turn headline | Child history |
|---|---|---|
| Running | Latest progress, neutral/accent working indicator | Actual individual outcomes remain visible |
| Waiting for answer | Needs your answer, with action opening the form | Do not label the task failed |
| Waiting on model/worker | Short waiting reason | No fabricated percentage or success |
| Cancelling | Stopping… until the service confirms outcome | Uncertain effects retain that state |
| Completed with required evidence | Completed, subdued green check | Earlier failed attempts remain red |
| Failed/incomplete | Actionable failure/incomplete label, red | Later unrelated success cannot clear the failure |
| Interrupted/uncertain | Interrupted or outcome unknown, amber and explicit text | Offer only supported reconciliation actions |

Parent color is derived from the current durable task outcome, not `Any(child failed)` and not simply the last child success. During work latest progress may change while an unresolved finding is retained. Red/green are accompanied by symbols and accessible status names. Double-clicking a row header may copy that row's recorded details; ordinary selection and context-menu Copy remain supported. No permanent Copy/Save buttons on each call.

Load detail pages only when expanded. Retention/pruning produces **Details expired** rather than an empty success. UI memory uses a bounded current page plus active turn state; closing a details row can release its hydrated payload. Metadata retention and model context selection remain service concerns. Hiding activity never removes tool evidence from model context.

## 5. Composer, questions and request review

The center uses explicit grid rows: header `Auto`, transcript `*`, composer region `Auto`. The composer region contains one surface that can switch between draft input, pending question set and request-review interaction. An overlay covers the composer inside that region; it is not an independent window positioned above the activity sidebar. Do not stack a growing question panel and a full composer until no transcript remains.

The text box grows from about 72 to 160 DIPs, then scrolls internally. At short heights reduce its minimum to 48 DIPs. Attachments appear as removable chips above the text area, with importing/ready/unsupported states, names and type icons. Image thumbnails are optional bounded derivatives; they are not substitutes for sending the attachment reference through the verified image route.

The compact action row puts **Send**, **Stop**, **Steer**, attachment/text-entry actions on the left, with input mode, **Read back my request**, response balance and **Enter sends** to the right. At narrower center widths it wraps to one controlled second row, then moves secondary controls into **Input options**. Send/Stop and the active input action never disappear. Show Steer only while it is meaningful, while retaining its command and keyboard access. Do not encode request review as a mutually exclusive input mode.

Response balance opens a small anchored panel with a slider, requested percentage, effective input/output capacity and **Reset to configured balance**. Example collapsed label: **Response 40%**. Explain a provider/context cap inline when it changes the effective allocation. `go@40`, `go@26` and plain `go` share the service-owned balance semantics; changing the UI must not create a separate interpretation. A running assignment keeps its accepted settings; changes apply at the next permitted step/assignment.

Each question set has a clear heading, short reason only when useful, separately labeled fields and a single **Continue** action. Fields can offer selectable alternatives and free text. Multiple questions retain separate IDs and answers. Required fields show inline validation without modal message boxes. Persisted form identity/revision controls submission; duplicate clicks reuse the same request ID. A failed submit keeps the answer draft and shows the actual error. A successful acknowledgement replaces the form with the accepted answer summary in the transcript and resumes backend work directly.

Pending questions outrank optional request review in the composer region. If both exist, keep the lower-priority draft/review saved and show a small switch control; do not cover one modal with another. The user can minimize a question to review the chat and restore it using **Answer required**, but Send cannot accidentally submit that answer as a new chat message. Leaving the conversation preserves its field drafts. A missing custom renderer uses the standard field renderer.

Request review preserves the exact original draft separately from the proposed interpretation. Offer **Send interpretation**, **Send original**, **Put in composer**, and a refinement field. Sending uses the normal backend command, not a synthetic paste-and-click. Cancel returns to the intact draft. Dictation targets the actual focused/bound composer, answer or refinement field, with visible listening/error state and a stop action. Late audio results cannot write into a different conversation or disposed answer field.

Token counter and usage (planned desktop surface): show input tokens, effective context, reserved output and remaining headroom beside the response balance. Label draft measurements as estimates until the runtime prepares the exact request. After generation, show provider-reported output usage and its outcome; unavailable counts stay unavailable. Explain any reduction from requested to effective response allowance without moving or deleting input. The UI reads the same preparation/outcome measurements stored by the service and does not retokenize a different display projection.

Optional Metrics extensions can contribute usage views by conversation, project, agent and model, with input/output totals, elapsed/first-token time and completion/cancellation/failure counts. The host records small measurements once, without duplicating prompts, transcripts or raw tool output for analytics. Keep aggregation and retention bounded and configurable; core token counters do not depend on a charts plugin. Counter views, aggregation and retention controls remain planned until wired and verified.

## 6. Right plugin panels and native mounts

The right side is a plugin workspace, collapsed by default and opened explicitly; a wide monitor must not force it open after the user hid it. Its preferred width is 340 DIPs, resizable from 280 to 520 while preserving usable center width. Tab labels identify plugin functions, for example Books, Preview or Browser. Overflow tabs remain reachable through a menu. An Activity panel is optional because the authoritative activity view is inline.

Books can expand its book/chapter/scene/character/lexicon hierarchy here. Selecting an item uses the module's commands and its own detail view. Offer a wider in-app detail surface for manuscript editing instead of squeezing a document editor into a narrow tree. Panel opening and tree selection never execute manuscript generation or commit canon.

Preserve the existing composer action, text-entry action, input-mode/quick-toggle, sidebar panel, message presentation, Configuration panel and workspace callback interfaces through their API-v1 compatibility adapter. The versioned descriptor registry reserves `composer.actions`, `composer.accessories`, `answer.actions`, `workspace.actions`, `workspace.tree`, `sidebar.tabs`, `menus`, `message.renderers`, `message.decorations`, `activity.renderers`, `forms.renderers`, and `configuration.pages`. Orchestrator now consumes actions/accessories, answer actions, workspace actions, additive workspace-tree branches, sidebar tabs, message replacements and decorations; Configuration consumes pages. The `menus` slot currently exposes flat tray actions, not an application menu bar or ribbon. Capability discovery still reports activity renderers and forms renderers unsupported, and applicable descriptors targeting unsupported slots are rejected. A workspace-tree contribution is a bounded collapsible branch beside the permanent core tree and cannot replace the Files browser.

Views are created fresh and unparented, hosted on the WPF dispatcher, and detached/disposed with their binding generation. Disabled plugins leave canonical content and pending workflow state intact. Conflicting replacement renderers require an explicit selection or conflict error. Plugins receive theme resources and available bounds, not private control references. No plugin can obtain owner service authority merely through rendering or a generic host callback.

## Word-style application shell direction

Owner direction, 2026-10-11: the main application should use an expandable Word-style ribbon and application menu bar alongside resizable plugin panels. This is a design target, not an implemented ribbon contribution contract.

First reuse existing actions through one host-private command adapter. Menu, ribbon, composer and keyboard placements should reference the same command instance and share its invocation/busy state. Preserve the existing `menus` tray-action meaning. If plugin-defined application-menu/ribbon metadata and presentation state require new public types, add one small optional versioned command/placement contribution family; keep API-v1 plugin members and legacy adapters unchanged. Preserve exact-instance admission, cancellation/draining, theme/accessibility and plugin-owned view/settings lifetime.

Implement and verify the host shell first, then one harmless command shared across placements, then additional dock regions and settings integration. Existing popup plugin configuration remains the current behavior; inline rail placement is a future host choice, not a forced change to plugin save semantics. No new SDK or ribbon implementation was added by the 2026-10-11 Settings checkpoint.

## 7. Resize, DPI and overlays

Dimensions here are WPF DIPs, never physical pixels. Layout decisions use current content bounds after Windows DPI conversion. Keep `WindowSizing` and the per-monitor-aware manifest. Do not globally scale the visual tree, change system DPI, or assume 1920 physical pixels means 1920 DIPs.

| Available workspace width | Default composition |
|---|---|
| At least 1180 DIPs | Left rail plus center; optional right panel may dock if center retains at least 560 DIPs |
| 900–1179 DIPs | Left rail plus center; opening the right panel temporarily hides the left rail if both cannot fit |
| Below 900 DIPs | Center is primary; either side is a dismissible overlay inside the workspace, one at a time |

At 1024×768 with ordinary scaling, Chat must show a useful transcript, compact header, composer and Send/Stop without whole-window horizontal scrolling. At 200% on a larger display, make the same calculation in actual available DIPs. Extremely small effective work areas use the compact single-column composition and scroll the active form; do not claim both full sidebars can fit. Preserve the user's explicit sidebar choices across resizing, with temporary presentation changes rather than rewriting preferences.

Form/review content has a bounded scroll area, while its primary action remains visible in a fixed footer. In very short windows switch the composer region into a focused form view with a visible **Back to conversation** action, rather than letting controls extend below the window. Anchored option panels stay within window bounds; Escape dismisses them and returns focus. Escape never silently cancels a running task or discards an unsubmitted answer.

## 8. Visual system and accessibility

Use restrained native styling: Segoe UI Variable when available, Segoe UI fallback; body 14–15 DIPs, secondary 12–13, conversation title 16–18. Use 4/8/12/16/24 spacing steps, 6–10 DIP corner radii, thin neutral dividers, and a blue-white Pegasus palette. Text surfaces should carry more visual weight than chrome. Avoid full red borders around entire expanded branches and heavy shadows around every call.

Provide System, Light and Dark appearance through shared dynamic resources, with System following Windows. Portable color presets remain owned by the Appearance plugin; the shipped blue-white presets and exact colors are defined by UiThemePreset rather than duplicated here. High-contrast mode uses system colors and visible focus indicators. Check actual contrast including disabled, selected and hovered controls; palette values alone are not visual acceptance. Shared window/header icons use the unobstructed wing-and-network mark; the neutral watermark remains an alpha mask tinted by the active preset.

All actionable icons have an accessible name and tooltip; short labels remain for primary actions. Tab order follows navigation, conversation actions, transcript links, active form/composer, composer actions, then optional panel. Ctrl+L focuses search, Ctrl+N starts a chat, F6 cycles major regions, and Escape returns from temporary overlays. Existing Windows text shortcuts remain intact. Enter/Ctrl+Enter behavior follows the saved toggle and is visible in the composer tooltip/options. Keyboard-accessible menus expose the same actions as mouse menus.

Persist valid layout/preferences on change: selected named page, sidebar widths/open choice, appearance, Enter behavior, request-review toggle and per-conversation draft/input choice as appropriate. Report a failed preference save once with an actionable message; do not silently claim persistence. Service-owned settings use their revision/validation command, not local JSON mirrors. Never persist credentials in theme/layout settings.

## 9. Configuration composition

The current Configurator uses one searchable left settings rail with **General**, **Compute & agents**, **Plugins & tools**, **Activity**, **Connections**, and collapsed **Advanced**. One selected detail page occupies the remaining width; internal stable-ID page routing is retained without visible nested tab strips. Item-specific actions use native context menus and meaningful multi-selection actions. See `CONFIGURATION-UX.md` for the current focused editors and ownership boundaries.

Dashboard shows service status, current resources and setup needs as concise fields/cards. Start/Stop and reconnect remain explicit management actions here. Advanced diagnostics/JSON is an expandable detail, not the default overview. Model pages separate library/import metadata, runtime/context/residency settings and observed capability evidence. Agent pages show role/instructions, model binding and inherited/custom values clearly. Provider pages expose installed Cortex state and supported connection testing, with no secret pasted into chat.

Configuration links carry a named destination so **Knowledge settings**, **Model settings**, and plugin settings open the corresponding page and bring the existing window forward. Closing Configuration closes that window; Cerebral uses its tray; accepted work stays in the Worker. Do not add a second tray or tie service lifetime to a window.

Within **Extensions & skills**, core provides **Installed**, while an optional **Library plugin** contributes the **Library** subtab through the Configuration mount. Installed shows the observed package version, enabled state, compatibility and actionable problems; its Details groups required host/API versions, dependency IDs/version ranges, provided contributions and data location. Offline local-package admission remains available without Library. An install/update preview lists the proposed package, affected dependent plugins and unresolved version conflicts before activation. A conflict does not silently disable another plugin or substitute a different dependency.

The Library plugin owns browse/search, repository/source management, index interpretation and download UI. Its optional predefined source list is plugin configuration with individual enable switches, not a catalog compiled into Cerebral. Separate repository provider plugins implement a documented, versioned SDK for index parsing, normalized package metadata and selected downloads. Repository addresses, refresh/connection state and source attribution stay visible in the plugin's settings; browsing stays concise. Neither core nor its UI assumes an external repository protocol or index standard; that standard remains undecided. Library sends selected packages to core's common validation, dependency resolution, staging and activation commands. Show unavailable/offline sources explicitly while leaving installed plugins and offline local-package admission usable. Removing Library removes its contributed page, not the core package lifecycle. Library and its provider SDK are planned extension work; this design does not claim that web repository features already run.

## 10. Implementation order and evidence

1. Land the shared theme/composition seam and Cerebral shell grid while retaining current action handlers and public mount identities. Replace numeric surface selection. Inspect a real WPF window at normal and compact bounds.
2. Bind the new durable conversation/workflow/event/question projection through one desktop adapter. Exercise reconnect and unanswered forms against the real rebuilt Worker. Do not leave the new engine reachable only from a command console.
3. Port navigation, activity and composer into the shell, preserving generation/revision checks and bounded detail loading. Check keyboard selection/copy, cancellation, repaired-failure presentation and chronological service events.
4. Move Configuration to grouped navigation and named deep links; reuse the existing typed configuration commands. Verify save-on-change and clear invalid-input feedback.
5. Mount the Books and speech/file/image consumers, including multiple question fields, long panel content, plugin enable/disable, and unavailable-provider states. A mounted button is not proof that speech or image inference works.
6. Complete the M7 plugin acceptance below. Keep any discovered UI or SDK gaps in the same implementation lane rather than shipping a Codex-only substitute.

Focused layout/behavior checks can reuse `OrchestratorHeaderChecks`, `OrchestratorNavigationChecks`, `OrchestratorQuestionChecks`, `OrchestratorActivityChecks`, `OrchestratorFileInteractionChecks`, `DesktopDiagnostics` and `WindowSizingChecks`, updating them to the real new structure. Test invariants and actions rather than mirroring every pixel. Include long titles, empty state, long code/diff, several answer fields, active dictation indicator, missing plugin, model-loading state, disconnected service and uncertain submission. Use a real shown HWND and capture for visual evidence; construction/measure-only checks remain deterministic layout evidence.

Final plugin acceptance is intentionally stricter than framework development: **Cerebral itself must generate the final plugin source, build it, activate it and exercise its actual UI through the documented SDK/workflow.** Codex can implement the engine, SDK, host controls and focused test fixtures, diagnose failures, and repair framework defects. A plugin authored or built by Codex does not satisfy this final acceptance. Retain the service's submission, generation/build/activation/run receipts as the evidence of who performed each step, with bounded logs available by reference.

Cerebral then captures that plugin's actual displayed interface through an approved capture tool and submits the image attachment to a model/runtime with verified native image support. The visual review must identify concrete observations or issues from that capture; a text-only description, generated mockup, OCR-only pass, fixture response or unexecuted model call is not a substitute. Native semantic UI diagnostics complement this check but do not replace the requested image-to-LLM validation. Repair, rebuild and recheck through Cerebral when the review exposes a material issue. Do not claim M4/M7 complete from compilation or this document alone.
