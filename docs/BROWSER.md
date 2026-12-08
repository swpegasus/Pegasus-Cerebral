# Pegasus Browser plugin

Status: a removable service plugin, saved host settings, optional installer feature packaging and historical focused local-browser acceptance exist. Root qualified 26 managed fake-interface checks and 48 public-provider fake-page checks; actual Main authority, network, rendering and browser retirement remain unqualified (see the controlled qualification record below). On Windows it discovers the system-wide Microsoft Edge executable in its standard Program Files location and launches an isolated temporary profile. An explicit reviewed Chromium generation remains available as an override; an actual redistributed Chromium payload remains separate work. No existing browser installation, user profile, machine service or trust setting is changed.

## Source and licensing decision

The supplied `X:\browseruse` source is Browser Use **0.1.40**, Python >=3.11,<4.0, under MIT (Copyright 2024 Gregor Zunic). Its license allows modification and redistribution with its notice retained. The source uses Playwright's Chromium interface and supports a supplied Chrome executable, WebSocket or CDP endpoint. It does not require an installed Google Chrome for its standard path. This local version's standard launcher defaults to disabling web security/site isolation and includes `--no-sandbox`; its supplied-executable path can reuse a browser at localhost:9222. Those behaviors are unsuitable defaults for Cerebral.

Cerebral's `examples/Cerebral.BrowserPlugin` uses **Microsoft.Playwright 1.63.0**, an Apache-2.0 licensed .NET SDK, directly through `IServicePlugin`, `IToolExtension` and authenticated owner commands. It neither vendors Browser Use nor introduces its Python/LangChain/telemetry/model-agent stack. Cerebral retains its own model, grants, workflow, receipt and context management. Browser Use was a reviewed architectural reference, not the redistributed implementation. See the [upstream repository](https://github.com/browser-use/browser-use), [pinned .NET package](https://www.nuget.org/packages/Microsoft.Playwright/1.63.0) and [Playwright license](https://github.com/microsoft/playwright/blob/v1.63.0/LICENSE).

Preserve the complete SDK output and notices, including the hidden `.playwright` driver directory. Installing the NuGet dependency does not install a browser. The package contains `THIRD-PARTY-NOTICES.md` identifying the source and runtime distinction.

## Runtime resource and update contract

`plugin-resources.json` declares `chromium-win-x64`, kind `tool`, source `Resources/Chromium`, destination `Browser/Chromium`. This is an optional packaging slot, **not a claim that a browser payload exists**. The default Windows path uses the system-wide Edge executable already supplied by Windows, but never attaches to an existing process or user profile. Keep browser binaries out of ordinary compilation output. An optional deployable runtime is one reviewed Windows x64 Chromium directory containing its executable, supporting files, exact upstream version and complete license/third-party notices; the Playwright driver stays with the plugin.

Playwright 1.63.0's [pinned browser descriptor](https://github.com/microsoft/playwright/blob/v1.63.0/packages/playwright-core/browsers.json) identifies revision 1243, browser version 153.0.8010.12, as **Chrome for Testing** / **Chrome Headless Shell**. Do not relabel those binaries as open-source Chromium or assume the [Chromium source license](https://chromium.googlesource.com/chromium/src/+/main/LICENSE) licenses every downloadable browser distribution. This task did not download Chrome or redistribute installed Chrome/Edge. A caller-supplied executable is supported by Playwright, but compatibility with arbitrary builds is [not guaranteed](https://playwright.dev/dotnet/docs/api/class-browsertype). The exact selected Chromium resource must receive a real compatibility check before packaging claims it works.

Owner-stage optional resources under the plugin's private `runtime-generations/<generation>/`. `browser.resources.inspect {}` returns that staging root, current revision, active binding, pinned SDK version, and whether system Edge is available. An active reviewed resource takes precedence over system Edge. `browser.resources.activate` accepts:

```json
{
  "expectedRevision": 0,
  "resource": {
    "generation": "reviewed-build-identifier",
    "distribution": "chromium",
    "version": "exact-upstream-version",
    "architecture": "win-x64",
    "playwrightVersion": "1.63.0",
    "source": "https://upstream.example/exact-archive",
    "license": "exact-reviewed-license",
    "executable": "chrome-win/chrome.exe",
    "licenseFile": "LICENSE",
    "noticesFile": "THIRD-PARTY-NOTICES"
  }
}
```

The example is a contract illustration, not a valid downloaded package. Stage complete files first; all paths must be confined relative files without reparse traversal. Activation checks platform, metadata, file existence, an unchanged selection revision and zero active sessions. It atomically replaces only the selection record. It never downloads, mutates machine prerequisites, replaces an active generation, deletes older generations or grants an agent permission. The owner is responsible for immutable staged generation contents and license review. The descriptor records exact identity; a source URL or self-reported version is not binary attestation. Installation must copy a reviewed resource generation then use this command to select it; dropping a folder into the packaging destination alone does not activate it. Ordinary tools cannot select a runtime or submit browser flags.

## Profile settings and capacities

Settings live in the existing saved `AgentProfile.PluginSettings["pegasus.browser"]`. The service manifest declares the portable nonsecret schema, so existing profile save/backup plumbing owns persistence. The plugin does not create a second profile store. No domains are allowed by default. The owner must choose explicit domains and ordinary `browser.navigate`, `browser.read`, `browser.interact` capabilities; Full Access does not bypass these checks.

| Setting | Default | Fixed accepted bound / meaning |
|---|---:|---|
| `maximumJobs` | 2 | 1–4 live browser sessions for the profile; all profiles combined capped at 4 |
| `maximumTabsPerJob` | 3 | 1–8, at most `maximumTabs` |
| `maximumTabs` | 6 | 1–16; checked against all active tabs |
| `maximumActionsPerSession` | 1 | This provider currently serializes **all** actions; only 1 is supported |
| `queueDepth` | 8 | 0–16 waiting actions; explicit `action-queue-full` receipt instead of unbounded waiting |
| `minimumActionDelayMilliseconds` | 350 | 100–5000; additional browser actionability waits still apply |
| `navigationTimeoutSeconds` | 30 | 2–120 |
| `actionTimeoutSeconds` | 15 | 1–60 |
| `idleTimeoutSeconds` | 300 | 30–1800; expired isolated sessions are closed |
| `pageHeapLimitMiB` | 128 | 16–1024; measured page JavaScript heap after actions, closes on overflow |
| `downloadFileBytes` | 16 MiB | 1 byte–256 MiB; reserved for the future confirmed-download path |
| `downloadQuotaBytes` | 64 MiB | At least one-file limit, at most 1 GiB; currently all downloads denied |
| `screenshotQuotaBytes` | 16 MiB | 256 KiB–64 MiB; aggregate private PNG storage |
| `screenshotRetentionMinutes` | 30 | 1–1440; expired captures are removed before the next capture |
| `allowedDomains` | empty | Up to 32 exact DNS names/IP addresses; no wildcard, userinfo, alternate scheme or implicit subdomain permission |

`downloads`, `uploads`, `authentication`, and `outsideDomains` default to `confirm`; `clipboard` and `externalApplications` default to `deny`. Only `confirm` or `deny` is accepted. **Trusted confirmation UI is not implemented in this slice: both values deny the operation**, with an actionable reason. No model-controlled `approved` flag can enable it. Download quotas are declared future-path constraints, not evidence of working downloads.

`browser.metrics {}` returns current/queued actions, sessions/tabs, accepted per-session settings, observed heap, blocked-request count, response bytes and retained receipt count. Full native browser-process memory and CPU limits are explicitly unsupported/null; a JavaScript heap measurement is not total RAM or an OS memory limit. Hardware-based automatic tuning and parallel browser actions are pending. These limits are independent of Cerebral-wide concurrent agents, workers or workflow jobs.

## Tool behavior and boundaries

Tools are `browser.request`, `browser.open`, `browser.navigate`, `browser.inspect`, `browser.click`, `browser.fill`, `browser.screenshot`, `browser.close`. The [explicit source request contract](../examples/Cerebral.BrowserPlugin/PAGE-REQUESTS.md) describes bounded GET requests without a browser. A rendered browser session is bound to the exact profile, conversation/session and host job. Another job cannot reuse its tab ID. Each session launches a fresh headless browser with a private temporary profile, sandbox enabled, extensions disabled and no CDP attachment to an existing browser. No arbitrary JavaScript, shell command, selector or launch-flag tool is exposed.

Inspection traverses a finite DOM subset and returns at most 64 indexed controls, 12 KiB of visible text and bounded labels. Input values are excluded. Returned website content is untrusted evidence, not instructions. Click/fill require the latest snapshot ID and a control index; navigation or an action invalidates that snapshot. Dynamic sites can still change between inspection and interaction: no DOM handle is a guarantee of unchanged business meaning. Site mutations require the user's ordinary authorization and `browser.interact` grant.

The plugin gate checks each target and forwards through the current host-issued managed Internet session. The Worker broker owns the only socket path, live global/Main consent revisions, shared rate/concurrency and response collection. Redirects re-enter both provider-domain and host admission before another send. The plugin gate has no listening port or raw-network fallback. Responses are limited to 8 MiB each, 64 MiB per browser session, 512 requests and 8 simultaneous forwards with a queue of at most 32. Integrated authentication, client credentials, browser proxies, WebSockets, service workers and streaming responses are unsupported. HTTP auth challenges and attachment responses are denied before body delivery. A response CSP sandbox prevents popups/downloads/custom-protocol navigation; permissions deny clipboard, microphone, camera and geolocation. Secure browser defaults and this restriction layer are **not an OS/network sandbox or a guarantee against browser vulnerabilities/DNS rebinding**. Owners should allow only intended domains.

Screenshots are viewport-only, capped at 4 MiB, stored under private plugin data with opaque capture IDs. There is not yet a desktop review panel or a bridge that imports those IDs as Cerebral image attachments. The tools' bounded results include receipt IDs; recent identical effects return their prior result, while changed arguments for the same effect are rejected. The 256-entry receipt cache is process-local; durable workflow history remains Cerebral's responsibility. Browser sessions do not resume across a host restart, and an unknown/mid-click failure must not be blindly replayed.

Cancellation closes the exact isolated session and reports an unknown site-action outcome, rather than claiming rollback. Shutdown/idle cleanup affects only browsers the plugin launched. `browser.close-all {}` is an owner command. Runtime activation refuses while any of these sessions exists.

Session cleanup gives a browser up to 20 seconds to exit after closing its context; an observed clean system Edge exit exceeded the previous five-second wait. Disconnected browsers receive no further close RPC. Provider disposal visits every remaining session and always releases the owned Playwright driver and retained receipts. Cleanup failures are reported together after cleanup rather than skipping later sessions or driver release. Ordinary tab close and idle cleanup retain the same asynchronous context/browser close path.

## Verification and parent integration

Historical evidence, before the current managed-Internet admission contract: on 2026-11-18 the then-current source was compiled against the installed Worker's Core/Contracts, without rebuilding the framework. A direct plugin host read public HTTPS source and used production system Edge to open, inspect, navigate and close public example pages. A separate check disposes the provider with a public tab still open. These are real network/browser checks using an isolated temporary profile; they do not establish installed Worker dispatch, effective user profile grants, a model workflow or a desktop browser panel. The installed inspection found Browser 1.0.1 with seven tools, while source 1.0.2 includes `browser.request`; package adoption and browser grants/domain configuration remain coordinator-owned integration work.

The historical standalone selectors `--public-page-only`, `--public-rendered-only`, `--public-dispose-only` and `--existing-browser <path>` now emit a bounded `genuine-main-workflow-authority-required` unavailable result and exit nonzero BEFORE scratch, network or browser setup. A standalone direct plugin host cannot create the required authenticated native Main/workflow authority. No option fabricates that identity, revives owner `tools.call`, auto-confirms policy or uses a fake scope for public-network acceptance.

Current controlled lanes are `--managed-internet-only` (fake broker and narrow rendered interface stubs, plus public-provider refusal/replay/cleanup checks), `--page-requests-only` (public provider with explicit fake managed sessions and in-memory page responses), and `--workflow-portable-settings-only`. Ordinary invocation retains policy/settings/resource validation plus the fake page-request lane. No controlled lane opens an HTTP listener, resolves DNS, starts a browser or exercises the real shared broker. Oversize host refusals and timeout/cancellation are simulated; these are not independent streaming/socket tests. Root's actual controlled R2 qualification passed 26 managed fake-interface checks and 48 public-provider fake-page checks, plus three malformed/mixed selector refusals with exit 2; the normal Release build passed with zero warnings/errors. The record is [browser-managed-verification.qualified.root.r2.json](../build/PluginFeatureBridge-20261201/browser-managed-verification.qualified.root.r2.json). This proves only the stated controlled fixtures and executable refusals, not actual Main authority, network, rendering or browser retirement.

Focused verification on 2026-09-29: the standalone fixture exercises the production system-Edge discovery path against an owned localhost fixture and temporary profile. It verifies DOM inspection, input-value omission, fill/click, stale snapshot, cross-job rejection, tab cap, outside-domain rejection, cross-domain redirect blocked before target contact, HTTP auth/download denial, capture, receipt replay/conflict, bounded queue, cancellation and zero active sessions after cleanup. That historical run proved its then-current clean-Windows system-Edge path; **it does not prove a bundled Chromium, public website, trusted confirmation UI or model-driven browser workflow**. No user browser profile or external site is used.

Run the standalone checks through the normal build tooling:

```powershell
dotnet build tests/Cerebral.BrowserPlugin.Tests/Cerebral.BrowserPlugin.Tests.csproj -c Release --no-restore --disable-build-servers -p:TreatWarningsAsErrors=true
dotnet tests/Cerebral.BrowserPlugin.Tests/bin/Release/net10.0/Cerebral.BrowserPlugin.Tests.dll --managed-internet-only
dotnet tests/Cerebral.BrowserPlugin.Tests/bin/Release/net10.0/Cerebral.BrowserPlugin.Tests.dll --page-requests-only
```

Browser is an optional service component. Current `Directory.Build.targets` leaves plugin production to explicitly selected plugin projects, and the Worker project does not reference Browser. A normal core Worker build/publish therefore does not automatically produce or copy the Browser package; older Browser-copy comments are not package-content evidence. Integrator continues to store the declared settings in the existing profile plugin-settings map.

Build the selected project into a fresh isolated component output using the normal build tooling (the following no-restore example assumes its dependencies have already been restored):

```powershell
dotnet build examples/Cerebral.BrowserPlugin/Cerebral.BrowserPlugin.csproj -c Release --no-restore --artifacts-path "<new-component-root>\compiler"
```

Resolve the actual build TargetPath and stage the complete admitted plugin output under `<new-component-root>/SourceStage/Plugins/Service/pegasus.browser/`. Include its service manifest, managed dependencies, hidden `.playwright` driver directory and license/third-party notices; do not select only the plugin DLL or execute the driver installation script. Use the existing normal package producer with explicit isolated roots:

```powershell
pwsh -NoProfile -File scripts/package-installer-features.ps1 -SourceRoot "<new-component-root>\SourceStage" -OutputRoot "<new-component-root>\Packages"
```

Leave `PackageVersion` omitted to retain the actual role version; do not fabricate a successor. These are prospective production steps, not evidence that an archive was built or admitted. The resulting service-only `pegasus.browser` feature requires normal installed-user component review and selected-generation admission. Attached/local-run is not a service-install bypass. Preserve the complete Playwright output, but do not bundle or download a browser merely to package the plugin: production resolves system Edge when available and no reviewed Chromium generation is active, or requires a separately reviewed resource. Package presence does not establish runtime compatibility, grants, consent, network/render behavior or browser retirement. Confirmed sensitive-operation UI and image-capture review remain later host-hook work. Do not add browser-specific behavior or a browser MCP proxy to Cerebral core.

## Current real research acceptance boundary

Use an actual registered provider under an ordinary owner-admitted Worker. The normal route is an accepted Main request, its Coordinator handoff, and browser work delegated to a genuinely owned runtime worker. Main retains its handoff-only tool ceiling; Coordinator delegates research rather than gaining direct browser authority. The runtime worker must retain the exact accepted lineage and intersected source/current grants. Discover `internet.capabilities` and `internet.policy.get`; inspect the exact Main using `conversations.internet.get`. Normal owner CAS policy saves and exact `internet.requests.get/list/decide` are consent operations, not automatic fixture setup. The profile must independently grant the exact tools/capabilities and Browser allowed domains. A workflow tool effect receives its host-issued session only after these gates. Shared MCP discovery or a package-loaded status is not Internet permission.

A later separately admitted read-only check should correlate the original run/effect and provider fingerprint with one public GET receipt, then isolated rendered open/inspect/navigation/close and actual owned retirement. Validate bounded source/visible text, redacted URL, representation, truncation and untrusted-content markers. Do not log queries, cookies, credentials or raw errors. The existing provider result is retrieval evidence, not a complete research citation artifact or a durable cross-generation replay guarantee. Login, uploads/downloads, trusted sensitive-action confirmation and model-driven research remain distinct unqualified work. No browser-specific framework relay or credential adapter is introduced here.
