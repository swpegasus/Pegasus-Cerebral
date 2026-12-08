# Native desktop plugin versioning and activation recovery

This document describes the activation-compensation source successor. It is not a declaration that the running Main, Configuration, or Worker has adopted that successor. Runtime adoption requires the exact qualified distribution and a separate owner-controlled acceptance.

## Authoring a higher version

Use the existing model-visible authoring contract:

1. Resolve the existing source root with plugin.projects and retain its exact build envelope.
2. Read Desktop/desktop-plugin.json. Use file.edit with path, the actual expectedSha256, one unique oldText, and newText to change its version, for example from 1.0.0 to 1.0.1. Edit the requested implementation separately.
3. Preserve the plugin ID, entry type, manifest schema version, and SDK API version unless their contracts independently require a change. AssemblyVersion and the C# project version do not replace the package manifest version.
4. Run the exact canonical build. The standard Desktop project copies the source manifest to Release output with CopyToOutputDirectory=Always; it does not increment or reset the source manifest version. Editing only the built copy is overwritten by the next build.
5. Run plugin.verify on the retained source root. Read the source/built manifest version explicitly: verification checks version agreement and freshness but its result does not expose a dedicated version field.
6. Queue the exact built manifest and verified package fingerprint with plugin.present for a new owner review. A completed earlier presentation is not a new approval.

There is no dedicated model-visible package-version argument on plugin.scaffold, plugin.verify, or plugin.present. Scaffold creates a new absent project at version 1.0.0. Revision-checked file editing is the supported version-edit path. Live normal-runtime acceptance has separately demonstrated a source-manifest edit to 1.0.1, a higher-version update, and counter checks of 0 → 2 → 4 → 0; that is not failed-update recovery evidence.

## Publication and native acceptance

The existing DesktopPluginCatalog.Update remains a strict higher-version metadata publication API. RefreshReviewed is the separately reviewed same-version development path. Neither API is a general downgrade selector, and a metadata publication result alone does not establish successful native activation.

The source successor adds DesktopPluginRuntime.UpdateReviewedAsync for Main and Configuration higher-version owner workflows. PreparedCerebralPluginPackage.UpdateReviewedAsync uses the same boundary for reviewed archive updates. These host APIs are not exposed as model install, approval, rollback, or arbitrary lifecycle tools.

Before changing a selection, the coordinator:

- binds the exact previous per-plugin selection, package fingerprint, enablement, runtime owner and loaded generation;
- retains previous package files with independent operating-system handles;
- reserves native admission capacity for both the candidate and one prior-version recreation;
- preserves the existing strict version, dependency, exclusivity, path and copied-fingerprint checks.

It publishes through the existing catalog/import route, retires the affected prior instance/dependents using the existing callback/editor cleanup barriers, activates the candidate once, and checks the exact affected loaded generations plus the caller's native mount validation. The candidate commits only after this owner's acceptance.

If native acceptance fails or is canceled after publication, the update still fails. A single compensation attempt first verifies the same owner and exact candidate selection, confirms native cleanup, selects only the operation's captured prior generation/enablement, and recreates the previously enabled runtime. DesktopPluginActivationException.Recovery reports selection restoration and runtime restoration separately. DesktopPluginActivationCanceledException preserves cancellation and carries the same recovery result.

A stale selection, later owner write, failed cleanup, denied restoration, lost owner, failed prior-version recreation, or timeout is not successful recovery. The coordinator does not overwrite another actor or repeat the candidate. Automatic refresh and targeted reopen cannot replay an interrupted/incomplete activation operation.

## Retention and recovery evidence

The bounded version-1 per-plugin .settings/<id>.activation-update.json record identifies the operation, prior/candidate relative generations and package fingerprints, and its acceptance/recovery state. It is a cleanup pin and diagnostic record, not a crash-recovery command. Inactive cleanup honors retained generations independently from ALC collection. An interrupted process does not automatically resume publication, cleanup, or native activation.

A successfully restored candidate failure retains its candidate package evidence until a later explicitly reviewed update replaces that bounded record. An incomplete operation retains both generations. Inspect the original failure and actual catalog/runtime state before another lifecycle action. A deliberate normal disable/remove/fresh-install route can reinstall preserved approved material while retaining plugin data; successful fresh installation clears the earlier activation record as part of the existing state-file transaction. Physical cleanup can remain pending while Windows files or native instances are still in use.

The record does not contain raw exception bodies, credentials, transcripts, or plugin data. Exceptions and caller receipts retain the original failure separately from the recovery outcome.

## Limits

Recovery covers the exact native package selection, its prior enablement choice, and the initiating owner's runtime. It does not restore in-memory plugin object identity, undo arbitrary plugin/native/network/external effects, rewind user data, or establish that another desktop process successfully activated the same package.

The existing reviewed archive transaction protects resources and portable presets against publication/admission failure. After native code publication, committed archive resources/presets and subsequent plugin data writes are retained; native activation compensation does not rewind them.

This boundary applies to higher-version Main presentations and the managed Configuration raw-manifest/archive update routes that adopt the source successor. Ordinary standalone catalog Update/import calls remain metadata transactions. Same-version RefreshReviewed, first installation, arbitrary direct catalog consumers, and other running older host binaries do not gain native compensation automatically.

Asynchronous native cleanup waits are bounded to 30 seconds per settlement. Synchronous native callbacks can block their host thread; the host cannot forcibly terminate arbitrary in-process plugin code. No replacement or compensation proceeds through an unconfirmed callback/editor/native cleanup barrier. ALC Unload is a request; retention and admission do not assume assembly collection. No engine, Worker, permission, credential, service or machine-state change is part of this correction.

Manual prior-package reinstall after removal is separate from automatic failed-update compensation. The normal manual lifecycle trial has exercised backup 1.0.0 reinstall/enable and native counter checks of 0 → 1 → 0; pending Windows cleanup and historical presentation wording do not establish automatic recovery.
