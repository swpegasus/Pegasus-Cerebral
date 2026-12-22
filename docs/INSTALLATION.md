# Pegasus Cerebral installation kit

## Install on Windows x64

1. Download the [single Windows ZIP](https://cerebral.shaynewinter.com/downloads/artifacts/Pegasus-Cerebral-0.2.23-r3-Windows-x64.zip) and extract it once. If you use the [GitHub release](https://github.com/swpegasus/Pegasus-Cerebral/releases/tag/v0.2.23-win-x64-20261221-r3) instead, put all 50 numbered parts in one folder, open only `.001` in [7-Zip](https://www.7-zip.org/download.html) and extract once. Keep the extracted `Kit` and `Plugins` folders together.
2. Sign in with the Windows account that will run Cerebral. Open **Kit → Cerebral-Setup.exe** and approve the Windows prompt with that account. The desktop setup includes the local Worker. Use **Cerebral-Worker-Setup.exe** only for a separate Worker machine.
3. Keep the recommended locations for a new installation. Setup checks the machine-wide .NET and Visual C++ components, then installs the required Cortex core if needed. Offline signature checks can take time. Leave Setup open while Windows completes them.
4. Open **Cerebral Configuration** to review the model and plug-ins. To try direct feedback, activate Personality, choose a base style beside the Main chat composer and turn on **A\*\***. It applies to that chat. Delegated tasks keep their own instructions.

Open **Kit → Prerequisites → Downloads.html** for the optional developer tools and their official download pages. The administrator service is optional. You can install it later in **Cortex → Settings & support → Administrator service**.

For an existing installation, keep the registered data and project locations. Close the running applications normally before updating. Setup protects new default folders when it creates them. If an existing folder allows other users to change the Worker's data, pause and review those permissions with the machine administrator. Setup leaves existing permissions in place.

## Project access

A new default `CerebralProjects` workspace lets signed-in Windows users and local Workers create projects and edit their contents. Keep secrets and trusted executables outside this folder. Cerebral still checks each agent's allowed paths and tools. Windows folder access alone gives no access to the Worker connection, database or Cortex.

Setup preserves existing shared permissions and keeps private custom workspaces private. Give a shared workspace its own path outside application data, profiles, models, tools and internal Shared storage. Use [revision 3](https://github.com/swpegasus/Pegasus-Cerebral/releases/tag/v0.2.23-win-x64-20261221-r3) for both new installations and upgrades. Extract it into an empty folder. Keep numbered parts from different revisions separate.

If setup stopped with `Unable to find type [ServiceProcess.ServiceController]`, run the revision 3 desktop installer. It loads the Windows service library before checking whether an older Cerebral service is stopped. This check leaves service registration and startup settings unchanged.

If desktop and legacy service registrations coexist, Setup requires them to identify the same owner, Worker, installation and data location. Keep the legacy service stopped during the desktop update. A user-writable parent under Program Files can also prevent enrollment. Review program folder permissions with the machine administrator before upgrading.

## Windows x64 verification

[Revision 2](https://github.com/swpegasus/Pegasus-Cerebral/releases/tag/v0.2.23-win-x64-20261221-r2) passed a clean desktop installation and an in-place upgrade in separate Windows x64 test sessions on build 26100. Both setup programs verified the kit. Installed Main, Configuration, Client and Worker files matched the release. The Worker recognized the registered Cortex installation, and the system path contained one PAO entry.

A standard Windows account edited a project file created by the installer account and created its own project. Windows denied the same account a write to the private Worker data folder. The upgrade preserved the test project, project permissions, data paths, connection file and desktop Worker identity. These tests used the default layout. Older custom layouts and their existing permissions still need a local check.

### Original December 21 kit

The [December 21 combined kit](https://github.com/swpegasus/Pegasus-Cerebral/releases/tag/v0.2.23-win-x64-20261221) pairs Cerebral 0.2.23 with Cortex 2.2026.12.21.02.15.A. Download all five parts. Allow extra time on an offline PC. Windows took about one hour to install the prerequisites in the clean test environment.

Both setup executables passed verification in an offline Windows x64 guest running build 26100. The desktop installation included the local Worker and Cortex. The test checked the registered paths and application files, the single PAO path entry, and installation, start, authenticated queue access and stop of the optional administrator service. Reinstalling Cerebral in the same guest preserved a test project and the owner's connection file. The test used the default desktop layout. A legacy directory migration, a standalone Worker installation or an ARM64 deployment needs separate verification.

## Development and release evidence

Current source uses an ordinary signed-in-user resident Worker for desktop operation. Headless and standalone service deployments remain supported separately. Source includes a Books-free installer branch and admission of installation-kit JSON manifest v2 in the data-only `installation-manifest.ps1` envelope with detached CMS `installation-manifest.p7s`. The release builder inspects both native entrypoints and their embedded resources before signing the inventory. These current-source notes do not announce a new downloadable installer or replace the evidence for a previously published release.

The 2026-10-22 private adoption notes below are historical engineering evidence, not current installed-state or clean-system/ARM64 acceptance.

Private same-user development uses explicit task-owned application, plugin and
UI-state roots. Its package staging, normal application restart and fresh
generation evidence must be reported separately from installed service,
registration and release evidence. Root checkpoint 751 carried source/package-qualified, unadopted Programming
1.6.4. Subsequent coordinator steering holds that frozen packet for a
Programming-owned 1.6.5 correction to the reported explicit model `--no-build`
stale-artifact credit defect. Root will retarget the existing private adoption
pipeline after qualification; no 1.6.5 acceptance is established here.
See the [Installation component's dated audit](component-chats/installation.md#private-update-and-deployment-audit-2026-10-22)
for the selected controller, qualification and pending checks. Historical build
folder names remain pinned dependencies and must not be cleaned or relocated
merely because a newer candidate exists.


Options below that explicitly name a service installation or service-update mode retain that restricted scope. They do not make a Windows service a prerequisite for ordinary desktop startup.

Silent service installs may add `/CACHEINSTALLSOURCE=1` to retain the current
installation kit beneath Cerebral's shared-data root. The cached installer is
then registered as the Windows Modify/Repair source. Use
`/CACHEINSTALLSOURCE=0` only when intentionally removing that maintenance
source during a later run.

`/CORTEXBEHAVIORPACKS=0` leaves both bundled Cortex knowledge modules
unselected during an unattended upgrade. This preserves an existing local or
user-edited knowledge head when Cortex correctly rejects an automatic module
replacement. `/CORTEXBEHAVIORPACKS=1` explicitly selects both modules.

`/BUNDLEDPLUGINS=all` selects every plugin shipped in the adjacent `Features`
folder for an unattended Add/Modify run. `/BUNDLEDPLUGINS=preserve` keeps the
installed selection, which is also the default when the option is omitted.

`/SKIPPYTHONINSTALL=1` skips installing the optional Python prerequisite for
one in-place update while retaining its saved component selection. It is
accepted only when the installed-state check reports Python as `not-installed`;
it does not skip any other prerequisite. Omit the option or use
`/SKIPPYTHONINSTALL=0` for normal behavior. An invalid value or use outside
that update case exits with code 87 before installation work begins.

`/PRESERVEWORKERMODELS=1` applies to silent updates of a registered Cerebral
service installation. Setup still verifies Worker health and version. It keeps
the saved Worker model choices and leaves model import, loading, and readiness
verification to a separate step. Omit the option or use
`/PRESERVEWORKERMODELS=0` for normal provisioning. Invalid values or use
outside a silent in-place service update exit with code 87.

`/SKIPCORTEXINSTALL=1` is an opt-in mode for an in-place service update when
the registered Cortex core is already current or newer. Setup still runs its
read-only Cortex contract, component, and separate-path check against the
registered data location. It rejects missing or incompatible Cortex before
replacing Cerebral files. The mode does not invoke the adjacent Cortex setup,
install trust or Codex integration, or import behavior packs. Saved Cortex
component and behavior-pack choices and their version markers stay intact for
separate maintenance. `/CORTEXBEHAVIORPACKS=1` conflicts with this mode. Omit
the option or use `/SKIPCORTEXINSTALL=0` for the existing behavior; invalid
values and unsupported installation modes exit with code 87 before installation
work begins. This source option has not been released or exercised by a live
installer.

The intended current-source v2 kit layout keeps the large and independently replaceable payloads beside the two installer entrypoints. The release builder checks this structure before publication.

```text
Pegasus-Cerebral-Installation-Kit/
  Cerebral-Setup.exe
  Cerebral-Worker-Setup.exe
  installation-manifest.ps1
  installation-manifest.p7s
  BehaviorPacks/cerebral-guides/*
  BehaviorPacks/windows-operational-knowledge/*
  Core/win-x64/*
  Core/win-x64/Resources/Branding/Cerebral/*
  Workers/*
  Models/*.CerebralLLM
  Prerequisites/Downloads.html
  Prerequisites/*
  Pegasus-Cortex-Setup/*
  Support/*
  README.txt
  kit.ini
Plugins/
  *.CerebralPlugin
  *.CerebralFeature
```

The public download includes the Microsoft .NET 10 SDK with the desktop runtime and the Microsoft Visual C++ x64 runtime. For optional development tools, open **Prerequisites → Downloads.html**. This page includes the guide and official download links. Setup skips optional downloads and preserves previous optional selections. See **Support → Cerebral-Distribution.txt** and the adjacent license files for redistribution notices.

Keep the **Plugins** inbox next to the kit folder. Setup records its location. Review and activate each component in Configuration. To use candid feedback, activate Personality, then choose a base style beside the Main composer and enable **A\*\***. The style belongs to that chat. Coordinator and helper requests omit it.

`Cerebral-Setup.exe` owns the selected Cerebral program files, registered roots, protected desktop resident-Worker enrollment, shortcuts, file associations and selected bundled desktop plugins. Current desktop setup records resident enrollment without starting a Windows Worker service; ordinary-owner Configuration performs runtime connection and model admission. The separate headless/standalone service deployment contract remains available. Product and standalone Windows Worker installer conflict checks remain in place. Pegasus Cortex remains a separate prerequisite: Setup checks its installed contract/version, offers the canonical adjacent Cortex installer when absent or outdated, then checks again before continuing. Cerebral does not open or receive the Cortex database path.

For current-source standalone **remote Worker** setup on Windows, review the displayed **Automatic invitation destination** before continuing. Its default is the elevated operator's `%LOCALAPPDATA%\Pegasus\Cerebral\Worker\Invitations`; it is not an output in the kit, bootstrap stage or program folder. Safe existing explicit or registered destinations are retained only after private-path admission. The invitation contains a short-lived credential: a new file is created privately with no overwrite, and an existing file is reused only when it matches the exact Worker invitation state. Partial or uncertain output is retained for inspection of that exact file and Worker state, without automatic retry or permission repair.

Linux retains explicit-output-only invitation finalization in its restricted local profile: choose an existing operator-owned private parent directory with mode `0700`; the invitation file must use mode `0600`. There is no Windows-style automatic Linux destination. Actual Linux runtime behavior remains **unverified**; installer-wire and elevated integration qualification also remain pending.

`BehaviorPacks` contains the two independently selectable Cortex knowledge modules used by Cerebral: the Cerebral agent guides and generalized Windows operational knowledge. Both are selected by default, and an upgrade restores each prior selection from `installation.ini`. Setup passes a selected module to `PegasusCortex.exe import-behavior-pack --pack-root <module> --namespace knowledge.shared` before it stops the Cerebral worker or replaces Cerebral files. Cortex owns validation, same-pack upgrade admission and the atomic database transaction. Exact current records are no-ops; conflicting, foreign or user-edited records fail closed. Deselecting a module leaves any existing records untouched.

Each module preserves Cortex's `pegasus.cortex.behavior-pack/2.0` folder and content paths exactly. Kit creation admits only the named modules, requires `includesTasks=false` and `includesMachineHistory=false`, restricts records to their stable `Knowledge.Cerebral.Guide*` or `Knowledge.Windows*` identities, and rejects undeclared files and reparse points. The internal `behavior-pack.json` name is part of Cortex's versioned module contract; the outer removable-kit catalog remains the human-readable `kit.ini` file.

The installer opens at 1024×768 when the monitor work area permits it and uses a normal resizable, minimizable and maximizable Windows frame. Welcome and Finish use the Cerebral brand artwork; the same text-free source and derivatives are installed under `Program\Resources\Branding\Cerebral` for plugin, theme and future installer reuse. Cancel and the title-bar close command remain available through the review pages and are disabled only while files are actually being applied.

The Components page separates core platform, Cerebral capabilities, Cortex knowledge, developer workstation tools, Codex integration and recovery. Row selection displays the package description, measured footprint and installed state without changing the checkbox; only the checkbox changes selection. Setup derives names, versions, descriptions and sizes from `kit.ini`, using measured package content where metadata omits a size. It probes both 64-bit and 32-bit installed state and labels each component as not installed, current, update available, installed newer or already installed with unknown version. Current, update and newer entries are selected and locked so setup cannot accidentally remove an existing component during the same upgrade. The .NET 10 desktop runtime/SDK is required because the Windows Cerebral applications use the machine-wide framework instead of carrying duplicate framework files in each application folder. The Microsoft Visual C++ x64 runtime is also required because the bundled local llama.cpp inference libraries import the MSVC runtime. The other developer tools remain optional. They are selected by default for the complete workstation profile, can be deselected, and an upgrade restores the prior optional choices before the user reviews them. Removing a bundled component removes only its program-owned native package. Plugin-owned data and imported packages are not deleted.

Codex integration remains optional. If either registration or managed guidance is selected and `codex.exe` is running, setup pauses before installation and offers Retry. Cancel from that prompt opens a second explicit choice: skip both Codex options and continue, or cancel setup without applying changes. Setup never terminates Codex.

For a clean Windows x64 desktop installation, extract the whole kit and start `Cerebral-Setup.exe`. Keep `Support`, `Prerequisites` and `Pegasus-Cortex-Setup` together. The wizard checks for the machine-wide .NET 10 SDK, the core, desktop and ASP.NET Core frameworks, and the runtime host before starting Cortex. It follows the x64 registration Windows uses for .NET, with the Windows Program Files folder as the default. A private SDK available only on PATH cannot supply these application runtimes.

Setup checks optional tools using Windows program folders, registered application locations and the machine PATH. It reads file information without running programs found on PATH. Setup runs the selected installers from the verified offline kit. Existing application tool permissions stay in effect. When working offline, allow time for Windows to verify each package signature.

The separate private offline developer profile contains the required .NET 10 SDK/desktop runtime and Visual C++ runtime plus optional PowerShell 7, Git for Windows, Node.js LTS, Python, 7-Zip, NSIS, a Visual Studio Build Tools native-workload layout, and WSL. WSL is a current Windows feature; setup enables `VirtualMachinePlatform` and `Microsoft-Windows-Subsystem-Linux`, installs the bundled WSL package, and reports when a restart is required. Linux distributions remain a user choice and are not silently enrolled. Visual Studio Build Tools remains subject to Microsoft's Visual Studio license terms. A deliberately pinned portable build environment is a plugin-owned tool payload, installed below the configured Tools root with its own version and license metadata; it is not a second copy of every system prerequisite in Cerebral core.

The Model packages page discovers adjacent `Models\*.CerebralLLM` packages and shows package sizes, selected total and free destination space. Its current new-installation selection guard still requires a model package; an upgrade can retain prior model choices. Current source saves those choices and the package-source location for **Configuration → Model library → Finish model setup**. The panel requires the registered local installation, its enrolled Worker and local model library, with Configuration running as the ordinary Windows owner. **Review and import…** presents package metadata, license, archive SHA-256 and destination repository for explicit confirmation, then registers the model **unloaded**. If the USB/source is missing, **Locate source folder…** selects its replacement location. Import confirmation is rechecked against the exact model IDs on that Worker. A lost or uncertain reply stays **Needs review** and is not automatically retried. **Set up Cerebral…** is the later, separate model-load and agent-creation step; source, portable, remote, service and privately attached setups retain their manual model controls. The starter v2 package contains Qwen3.5-9B Q5_K_M text weights and its matching vision projector. At load, the Worker measures the live model/runtime fit and may reduce context, GPU layers or offload work to system RAM on lower-memory machines.

When AI Dictation is selected, setup installs the CPU NeMo-Speech runtime under the configured portable-tools root and NVIDIA Parakeet under the configured models root. The runtime, model card, source, revision, license, and attribution travel with the feature payload. These paths are derived from the selected Cerebral roots rather than from the build machine.

Installed mode keeps three independent, persisted local roots: program files (default `C:\Program Files\Pegasus\Cerebral`), writable application and plugin data (default `C:\ProgramData\Pegasus\Cerebral`), and agent workspaces (default `C:\ProgramData\Pegasus\CerebralProjects`). Models, portable plugin tools, shared files, user profiles, connectors and plugin data derive from the writable-data root by default, while the agent workspace remains independent. Each root may be changed to another fully qualified local path; the installer rejects overlap with replaceable program files, Cortex-owned locations, broad drive roots and UNC paths. Portable mode uses the selected portable destination for its contained roots and recognizes `installation.ini`; it does not depend on registry locations from another machine.

`Program\Cerebral.Worker.exe manage installation-paths` reports resolved base, program, retained data, bundled-tools and current-user-data roots plus the portable-mode flag. It does not create directories or settings, and it does not establish the selected operational database folder. Use the database-selection diagnostics below for that separate decision.

## First-run registration and defaults

Ordinary installed Main and Configuration startup first inspect the machine registration and protected resident Worker enrollment. A clean absence can offer the complete Setup kit. Partial, unreadable, orphaned or mismatched registration requires review/repair; it is not treated as permission to select new defaults. The running program folder, registered paths and resident enrollment must agree with the reviewed Windows owner. This first-run window does not write registration or create a Worker/database itself.

The source worksheet uses these standard locations; existing registered choices remain authoritative until a supported reviewed change:

| Purpose | Setup worksheet default |
| --- | --- |
| Replaceable program code | `%ProgramFiles%\Pegasus\Cerebral` |
| Retained database/settings/logs base | `%ProgramData%\Pegasus\Cerebral` |
| Per-owner user state | Owner-specific folders beneath `%ProgramData%\Pegasus\Cerebral\Users` |
| Projects | `%ProgramData%\Pegasus\CerebralProjects` |
| Models | `%ProgramData%\Pegasus\Cerebral\Models` |
| Portable plugin tools | `%ProgramData%\Pegasus\Cerebral\Tools` |
| Shared files | `%ProgramData%\Pegasus\Cerebral\Shared` |

The reviewed kit includes its admitted installer, adjacent payload/support folders, `kit.ini`, the data-only manifest and detached signature. Version 2 requires both named executables in the same joined inventory; version 1 remains compatible only with the main installer. The first-run source verifies fixed public Pegasus root and publisher pins plus the signed inventory before any optional Windows trust installation. If the admitted kit is not yet trusted by Windows, it can offer a separate confirmation that defaults to **No** before installing the pinned public root/publisher certificates; Setup then uses normal UAC elevation. Invalid or unexpected signatures are rejected. Main, Configuration and the resident Worker remain ordinary-user applications. Development mode refuses automatic installation/trust bootstrap and is not the normal first-run route.

An update from the recognized `Applications` layout keeps the registered data location and moves the Worker executable binding to the product root under the same owner and enrollment ID. The prior program tree remains available until Setup confirms the replacement paths and enrollment. Cortex keeps its own registered data and credentials. A native Cortex credential tied to the prior Worker path requires an owner-approved connection for the new executable.

The original installer process is retained through its outcome and is not automatically replayed after uncertainty. After a successful installer outcome, source first-run code verifies the registration, enrollment and installed payload, then asks the user to close the original copy and open the installed application. It does not continue that original copy against newly registered data. Native outer/direct installer admission and new signed/native bootstrap qualification remain pending as described above.

## Core operational database folder diagnostics

In current source, **Configuration → Folders → Core operational databases → Refresh database paths** reports the selection metadata for the owning ordinary local desktop Worker. One selected folder holds both `cerebral.db` and `engine.db`. Refresh reports paths/revision only; database admission occurs after shutdown. This view does not switch remote, headless, service or privately attached Workers.

For a diagnostic change, use **Use a fresh database folder…**, **Use existing databases…** or **Use original database folder…**. A fresh target must be an empty dedicated local folder; its core operational records start with defaults, including conversations, agent profiles and engine history. An existing target must pass owner-bound read-only database admission. Close Main normally using tray Exit first. The guided handoff saves required Configuration drafts, stops its exact local Worker once, closes Configuration, performs the offline selection and reopens Configuration after success. A failed save, uncertain owner/stop or failed admission blocks the change; do not force-close or replay it.

This is a Cerebral core-database selection, not a whole-installation reset or migration. Original databases stay in place: nothing is copied, merged or deleted. **Use original database folder…** selects the retained installation-data folder again. Cortex keeps its independent database. Engine A/B selection and packages, model files, owner binding, locks/discovery, file-backed desktop preferences and plugin-owned data keep their existing locations. The offline owner diagnostic `manage database-location-status --data <retained-data-root>` separately acquires the required ownership/data/root leases and checks database admission; it is not an agent/model tool or a live database browser.

Use PowerShell 7.4 or later for release builds. Use the project-root paths for the current checkout and a fresh build folder. Keep signing keys in the Windows certificate store. The release signer verifies the two unsigned Windows llama.cpp executables against their reviewed SHA-256 hashes. When changing that runtime, verify its provenance and update both pins in `scripts/sign-windows-deploy.ps1`. The .NET crash reporter keeps its original vendor signature.

1. Prepare the desktop and Worker payloads with `scripts/build.ps1 -Publish`. For a release build, pass `-SignWindows -SigningScope Release` with the reviewed `-SigningModule`, public `-SigningTrustBundleRoot` and `-PublisherThumbprint`. For an isolated publish, run `scripts/sign-windows-deploy.ps1` separately on the desktop with `-Scope Release` and the two Windows Worker packages with `-Scope WorkerRelease`. That script uses `-TrustBundleRoot`. It checks the original engine and settings digests before signing and records the resulting signed assembly digest. Preserve third-party signatures. Release builds omit debug symbols and reject product images with local debug paths before signing the kit.
2. Run `scripts/New-CerebralNativeInstallers.ps1` with a fresh absolute `-Workspace` directly under `build`, the prepared `-DeployRoot`, the pinned NSIS 3.12 `-NsisCompiler`, Visual C++ `-MSBuild`, and the same signing inputs using `-TrustBundleRoot`. Keep the workspace through packaging. The last two JSON records identify Main and Worker and provide the separate verifier hashes. The legacy direct NSIS build remains disabled.
3. Run `scripts/build-installation-kit.ps1` with the same `-DeployRoot`, `-NativeWorkspace`, `-MainVerifierSha256`, `-WorkerVerifierSha256`, a complete `-PrerequisiteRoot`, an absolute `-DestinationRoot` and the release signing inputs using `-SigningTrustBundleRoot`. Pass `-CortexCompanionRoot` pointing to the original signed Cortex installer directory containing its installer contract and product. Its signed payload must contain the launcher, Setup and PAO at the product root. A core update alone cannot install the prerequisite on a clean PC.
4. In the resulting signed kit run each installer separately with `/VERIFY` as its only argument. The desktop checks its signed inventory, embedded installer and private startup. The standalone Worker also stages the native files in the protected temporary folder and compares them before returning. Both require exit 0. Neither registers a Worker. Run fresh and upgrade tests separately before release. Install the standalone Worker on a Windows instance without a desktop Worker.

For the public profile, prepare a separate cache using `scripts/prepare-prerequisite-cache.ps1 -RequiredOnly -DestinationRoot <fresh-folder>`. Run `scripts/prepare-runtime-notices.ps1` to collect the checked third-party notices. Pass `-RequiredOnly` and `-PrerequisiteRoot <fresh-folder>` to the installation kit builder. This profile requires the matching starter package and includes a link for each optional tool. Keep full workstation media private.

Open `Prerequisites/Downloads.html` from the extracted kit for download links, publisher references, and installation guides. The prerequisite cache builder generates this page from its pinned component catalog. For private full media, use `scripts/prepare-prerequisite-cache.ps1 -LinksOnly` to refresh that page in the cache without downloading prerequisites again.

The retained publication implementation validates required payloads, checks available space, and builds a sibling staging directory with bounded `robocopy` retries, unbuffered large-file transfer and per-operation file/byte receipts. When model packages or third-party prerequisites are unchanged, a same-volume refresh reuses their existing files through hard links and replaces only changed Cerebral, Cortex, Codex, plugin and catalog-owned payloads. It normally replaces the named kit with one directory rename. If Windows keeps the removable-drive root open, it uses a journaled contained swap: the previous admission marker and payload move into a confined rollback sibling, the new payload moves into place, and `kit.ini` is published last. An ordinary failure restores the previous admitted kit; unresolved cleanup paths are reported instead of silently discarded. The script never cleans the drive root.

`kit.ini` remains the human-readable component catalog, with identities and byte counts rather than content hashes. Current admission source accepts JSON manifest v2 with exactly two named entrypoints, in order: `main` → `Cerebral-Setup.exe` and `standalone-worker` → `Cerebral-Worker-Setup.exe`, each joined to one shared file inventory. A file inventory row alone does not authorize an executable entrypoint; v1 compatibility is main-only, even if it lists the standalone Worker executable. The JSON remains parsed data inside `installation-manifest.ps1`, with detached CMS `installation-manifest.p7s`; the envelope is not a script to execute. Fixed root/publisher identity and signature checks precede inventory admission. Qualification of the signed kit remains a separate release step. A legacy development `kit.json` remains only a previous-generation catalog for the retained replacement logic. Upstream third-party installers retain their own source, license and signature provenance.

Cerebral itself remains single-instance and notification-area resident. Closing the main window returns it to the tray; explicit Exit on the tray ends it. **Start Pegasus Cerebral with Windows** is an owner setting saved immediately in Configuration and is off unless the owner enables it. Manual launches show the branded loading surface while the desktop extensions and conversation workspace are composed. Tray startup is intentionally quiet.
