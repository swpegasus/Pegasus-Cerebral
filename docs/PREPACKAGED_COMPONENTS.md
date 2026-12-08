# Prepackaged install components

Cerebral's core build produces the host applications. Optional plugins are produced and delivered separately. A plugin does not become a core build dependency because its source project happens to be present.

A delivery can use this layout:

```text
Delivery/
  Cerebral/                         # immutable signed core kit
    Cerebral-Setup.exe
    Cerebral-Worker-Setup.exe
    Core/
    Support/
    Models/                         # existing model-package delivery
    kit.ini
    installation-manifest.ps1
    installation-manifest.p7s
  Plugins/                          # mutable, optional package inbox
    publisher.component-1.2.CerebralPlugin
    publisher.workflow-2.0.CerebralFeature
```

The installation-kit builder's existing `-DestinationRoot` is the `Cerebral` directory. Its sibling `Plugins` directory is a discovery location, outside the signed core inventory. Every file inside the core kit remains covered by its immutable inventory. An inbox path or a package suffix grants no trust, privilege or permission to load code.

An empty or missing optional inbox is valid. Adding or replacing an archive changes the offered component files without rebuilding the installer. Removing an archive, closing a review or leaving a component unselected does **not** uninstall the installed component or remove its data.

## Open or discover packages

The supported installer registers these component file types to ordinary Cerebral Configuration:

| Extension | Purpose |
| --- | --- |
| `.CerebralPlugin` | Existing desktop-plugin package, including its declared portable preset and resources. |
| `.CerebralFeature` | Existing v1 component carrier with a Worker part, a Desktop part, or both. |
| `.CerebralLLM` | Existing model-package review/import flow. It is separate from plugin installation. |

Opening a package uses the same-user primary-instance activation queue. Configuration reviews the actual selected archive before applying it. It does not execute an install script supplied by the archive. File associations in source take effect only when a supported installer registers them; source changes alone do not update an existing Windows installation.

Configuration's **Desktop plugins → Package folder…** action lists supported archive files in a chosen folder. The installed setup marker may prefill the sibling inbox. The marker is advisory; a missing or invalid hint leaves manual folder selection available.

Discovery is nonrecursive and bounded. It lists at most 64 candidate files from at most 1,024 immediate entries. A filename and byte length are candidate facts, not validated package identity. The selected package's admission supplies its actual ID, role versions, compatibility, payload and review information. A folder refresh does not extract large archives, load plugins or apply changes.

## Review and update

Desktop-only `.CerebralPlugin` imports reuse the existing prepared-package transaction:

- A new plugin is installed disabled. Enabling it is a separate choice.
- An update must be newer than the installed version and preserves the existing enablement choice and unrelated plugin data.
- Reviewed package bytes, destination and current owner are checked again at publication.
- Cancel is the default review action.

A `.CerebralFeature` is admitted as its existing carrier format. A v1 Feature containing declared resources or portable presets refuses before any Worker change; use the existing `.CerebralPlugin` resource/preset route for that Desktop part. Each inner role has its own actual version. The outer version is not assumed to equal both roles. A paired update is deliberately staged across the existing independent lifecycles:

1. Review the Worker part and its exact package fingerprint. Stage and select that immutable generation through the owner-only service-package lifecycle.
2. If the selected generation is not yet observed by the Worker, report **restart required** and leave the Desktop part unchanged. Active durable workflow pins can refuse selection.
3. Restart the Worker normally through its supported controls. The package importer does not force or automatically restart it.
4. Open the same archive again. After the exact desired Worker generation is observed, review and apply the Desktop part through the existing Desktop lifecycle.

This is not an atomic two-process update. The importer records its confirmed and uncertain stages. A partial or lost-reply outcome needs inspection; reopening does not automatically replay an uncertain mutation. Copying a package is not proof that its code is running.

The ordinary enrolled user Worker can select reviewed generations in its enrolled data directory, using the installed machine bundle as a read-only compatibility fallback. Removing or deactivating an overlay selection must not resurrect that fallback. An existing machine fallback with its own managed lifecycle requires a separately reviewed migration before overlay updates to that ID.

The privileged headless Worker does not gain permission to load code from an ordinary writable inbox. Protected service-part updates remain unavailable through this ordinary import route. Existing source, portable and recovery modes keep their established package-root admission.

## Produce components independently

Use the existing explicit package producer scripts against an already-built component payload:

- `scripts/package-desktop-plugins.ps1` produces `.CerebralPlugin` archives.
- `scripts/package-installer-features.ps1` produces `.CerebralFeature` archives from the declared Service/Desktop payload folders. Its optional `-PackageVersion` names the outer carrier independently of either inner role version.

Producer publication is create-only and does not prune older versions or unrelated archives. A different archive at an existing output name is a collision to resolve explicitly. The required native speech helper remains owned by the AI Dictation component's build/publish project; core host builds do not manufacture that component.

Books follows the same optional package path as other components. The default core build has no Books/NoBooks feature selection and does not enumerate named plugin projects. Historical NoBooks scripts, packages and verification records remain historical and are not the current build entry point.

## Verification boundary

The 2026-11-30 focused qualification passed:

- Desktop admission: 31 inbox filesystem/marker checks and 38 Feature archive/preparation checks.
- Worker overlay: 26 checks with task-owned repositories, private SQLite and controlled managed-plugin recomposition.
- Configuration activation: 26 controlled queue, operation-journal and two-step callback checks.
- Packaging: 21 prepackaged-folder checks, plus the existing installation-kit publisher and plugin-resource fixtures.
- Affected Desktop tests, Worker tests, Configuration and Main compiled. AI Dictation published independently; its manifests, notices, selected license files and all four speech-helper files matched their source/build cohorts.
- Native compiler-owner sources compiled and the changed PowerShell modules parsed. A later separate fixed Main guard → generic inner → outer compiler fixture passed 140 checks, including repeated operation-observation checks, using an inert verifier. Its generated images were never executed; the Worker pipeline remains unqualified. See `build/PrepackagedComponents-01a12d3c/native-main-qualification.json`.

The first overlay attempt failed because the fixture removed a DLL before observing collectible-context unload; the first Configuration attempt failed because its malformed JSON fixture hit the minimum-size guard first. Both remain recorded as failed attempts. Only the test lifetime/input assumptions changed before fresh focused passes; production removal and evidence bounds remain enforced.

All 39 implementation/test source files matched their frozen hashes after verification. The bounded job and source evidence is in `build/PrepackagedComponents-01a12d3c/qualification.json`. These checks do not establish a live installed update, Windows association registration, privileged service deployment, clean-machine installation, full plugin functionality, model execution or native-code trust. Release and deployment remain separate.
