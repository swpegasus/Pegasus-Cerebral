# Cerebral settings navigation

The Configurator is Cerebral's settings and local recovery window. It can open
independently of Chat. Everyday settings occupy a focused detail pane beside one
searchable navigation rail; internal stable-ID page routing remains available
without visible nested tab strips.

## Page hierarchy

| Category | Pages |
|---|---|
| General | General startup; Appearance; Chats; Backup & restore |
| Compute & agents | Machines; Models; Agent profiles; Roles & instructions |
| Plugins & tools | Desktop plugins; Service extensions; Skills; Tools & MCP |
| Activity | Active work; Idle checklists |
| Connections | Cortex; User connector; Peer sharing |
| Advanced | Folders & runtime; Resources & queues; History & cache; System access; Engine; Local recovery; Command console |

Advanced starts collapsed until selected. Search matches bounded static page
titles/descriptions/tooltips and exposes matching pages. It does not load live
JSON, table contents, private plugin settings or SDKs into the search index.
Direct programmatic navigation clears a stale search and selects the exact
stable page ID. Dynamic host pages join and leave the rail without visible tabs.

## User flow and controls

General contains user preferences. Model/inference selection lives in the model
and routing editors; execution-worker placement is distinct. Machine rows show
friendly names and expose Rename in their context menu.

Lists keep primary creation/import controls visible. Item-specific inspection,
editing and removal use native context menus; multiple selected plugin rows
expose a compact Manage selector with applicable existing actions. Labeled combo boxes represent finite choices; checkboxes represent switches; selected-row metadata occupies a compact details area. Right-clicking a selected row retains
the selected group, another row targets that item, and blank space cannot invoke
an old selection. Filtering removes hidden targets; refresh retains only visible
identities.

Desktop package operations reuse existing reviews, version/dependency checks,
publication leases and rollback. Enable preflight validates the entire selected
group before mutation. Remove applies only to disabled packages and retains saved
data; pending file cleanup remains explicit. Package export may include portable
settings, but is not a complete arbitrary plugin-data backup.

Ordinary editable settings retain expected-revision autosave. Credentials are
excluded from typing-pause autosave. Advanced explicit edits retain the existing
validation and concurrency rules.

The 2026-10-22 private UI candidate separates debounce cancellation from an
already dispatched save: a later edit or Done action waits for its acknowledgement
before using the next revision. A missing acknowledgement retains the draft,
shows an unconfirmed outcome and blocks blind resubmission. Reopen from a fresh
saved-settings read before editing again. Known validation refusals remain
repairable; true external revision conflicts remain explicit.

In that candidate, native connections offer service-accessible reference/copy
imports and default to reference. Explicit HTTP connections retain upload.
The import form captures its connection, explains source-path access, and never
switches transport after the user chooses a method.

Main's private layout candidate uses the existing opaque central layout contract
with application ID `Orchestrator`; Configurator retains `Integrator`. It stores
normal window geometry, maximized state and preferred pane dimensions. A narrow
viewport clamps presentation while retaining the chosen title/composer size for
later expansion. Hydration makes no write, unsupported saved layouts remain
retained, and an unconfirmed save is not automatically replayed. This implements
persistent resizable panes; full docking/floating remains deferred. See
`component-chats/configurator.md` and the exact private handoff for qualification
and the still-pending shown Main Settings, real capacity Apply and idle-reload
acceptance boundaries.

The later lifecycle successor distinguishes tray hide from explicit Exit. Hiding
retains the initialized window and saves without scheduling another Close;
reopening during an acknowledgement keeps the window visible. Exit allows a
bounded save settlement before the tray ends the application. Reconnect uses
the verified backend identity rather than client-object identity. Unsaved
layout stays with its original backend and blocks a different backend from
receiving it; an external revision conflict remains explicit.

For an attached Main deployment, the launch-route successor accepts the closed
optional suffix `--configuration-entry ENTRY --configuration-entry-sha256 SHA256`
after `--configuration-state STATE` and before the existing trailing control
flag. The entry is a supported managed Configuration application, explicitly
selected by deployment metadata and checked at use. Settings runs its normal
startup with the captured Worker tuple and Configuration state. That program's
existing singleton opens it when absent or activates the matching instance.
Missing, changed, unsupported or mis-scoped entries fail without discovery,
HTTP, installed-application or Worker-start fallback. Omitting the entry pair
retains the previously supported focus-existing route. This private contract
requires the corresponding typed launcher and Root's normal adoption; it does
not change the accepted Desktop library.

## Chat and project permission scope

The current source and held desktop packages include an editable permission table
in Chat Properties. Each tool or capability has separate Allow and Deny choices;
leaving both unchecked uses the profile default. The table shows the current
effective state and explains unavailable entries and profile ceilings. Changes
use explicit Apply, Cancel and Reload controls. A changed owner, unconfirmed save
or unsupported Worker disables editing rather than creating an assumed policy.
The saved profile grants, including Full access state, remain visible separately.

Configuration's profile permission editor changes the parent agent draft;
Apply to draft is followed by Save in that agent editor to persist the profile.
Its contextual help uses an owned, wrapped, read-only window so that opening help
does not hide permission rows at the editor's minimum size. This narrow help
correction is qualified in the S18 held Configuration candidate; it is not an
installed acceptance claim.

The independent chat path editor still controls supported filesystem operations.
Accepted runs retain their admission snapshot and remain subject to current
revocations. Path rules do not create an operating-system sandbox for arbitrary
scripts or native plugins. A distinct project permission override is not
established by the chat and profile editors. Normal installed UI and service
acceptance remain separate from source, fixture and renderer qualification.

## Ownership and extensibility

The host owns navigation, layout, connection identity and common theme resources.
The Worker owns shared settings and accepted work. Plugins own their configuration
panels, themes, presets and specialized content. Appearance opens the existing
`pegasus.appearance` plugin's settings surface; portable preset import/export
stays with that plugin.

The optional desktop SDK settings-navigation host lets a loaded plugin request
its own declared Configuration panel by panel ID. Main supplies the plugin
identity and package generation, then verifies the managed Configuration
receiver, owner and visible ready panel before reporting completion. Route
availability is not proof that the panel opened; an unconfirmed result needs
inspection before another action. See `EXTENSIONS.md` and `plugin.contract`
topic `settings-navigation` for the developer contract. Source and isolated
fixture checks for this route do not establish a normal shown-window result.

Existing stable IDs are retained when pages move, including `Dashboard` for
Local recovery, `Engine`, `Cortex`, `UserConnector` and `PeerSharing`.
The extension routes remain `DesktopPlugins`, `ServiceExtensions`, `Skills`
and `ToolsAndMcp`.

The user accepted the searchable hierarchy with recognizable icons as the
direction for the main window too: focused content, contextual actions and
plugin-owned areas. This slice does not add public ribbon/dock contribution
contracts or claim a completed main-window redesign.

## Connection and recovery

Cerebral's resolved product binding supplies local paths and authenticated
connection discovery. The normal header does not ask for a service origin,
access key or Start local services preference. Connection diagnostics and recovery
belong under Advanced → Local recovery. Chat UI availability is not a prerequisite.

Live shared-setting edits go through the same Worker ownership rules. Offline
diagnostics may inspect the selected binding and local logs; they do not create a
second settings/database writer or silently switch an invalid saved declaration
to a different data store. Automatic launch does not install/register a service.

See `EXTENSIONS.md` for exact connection mechanics, and
`.tmp/settings-redesign-20261011/report.md` plus
`.tmp/settings-local-binding-20261011/report.md` for separate runtime evidence.

## Component categories and tool locations

Desktop plugins own WPF surfaces; native service extensions own Worker tools,
commands and workflows; skills are scoped instruction content. Standard MCP
provider declarations and registered executable IDs live under Tools & MCP.
Native Cortex uses the explicit pipe binding under Connections → Cortex even
though its compatible registration remains in the shared provider collection.
No existing packages, providers or permissions were migrated by this layout.

An approved executable registration resolves its exact binary path, including
configured tools-folder resources or registered installed tools. It does not
require each command to repeat that path. The assigned profile still governs
its working directory and scoped file operations. PAO is registered as pao in
the current Source owner settings and verified through Cerebral's normal process
provider. This removes the MCP adapter from that CLI route; PAO retains its
resident execution-host dependency. The accepted test used the profile's existing
Source Projects root and did not widen grants.
