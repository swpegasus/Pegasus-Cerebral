# Spark task: restore Cerebral-to-Cortex MCP identity

> **Status: complete.** This file is a historical execution record, not the active backlog. Current priorities are in [`docs/DEFERRED-WORK.md`](docs/DEFERRED-WORK.md).

## Scope

Fix only the Pegasus Cerebral provider launch contract for the installed stable
Pegasus Cortex executable. Do not redesign Cortex, alter Cortex databases,
start the shared-library project, or broaden privileged execution.

## Verified starting state

- Pegasus Cortex `1.2026.09.18.03.07.A` is installed at
  `C:\Program Files\Pegasus\Cortex`.
- `PegasusCortex.exe` with no arguments selects the signed-in host/tray role.
- `PegasusCortex.exe stdio` returns MCP identity `pegasus-cortex`, version
  `1.2026.09.18.03.07.A`, protocol `2025-11-25`, and exits cleanly when stdin
  closes.
- Pegasus Cerebral `0.2.13` is installed, and its Windows service is Automatic
  and Running.
- The authenticated Cerebral user connector is reachable at
  `http://127.0.0.1:6124/`.
- The saved provider definition currently has executable
  `C:\Program Files\Pegasus\Cortex\PegasusCortex.exe` and `arguments: []`.
- Cerebral therefore starts the Cortex host instead of its STDIO MCP role and
  reports `provider-error` with a null MCP identity.

## Required correction

1. Inspect the Cerebral source that creates the installed Cortex registration,
   especially `src\Cerebral.Integrator\IntegratorCortex.cs`, the provider
   registration model, connector provisioning, and their focused tests.
2. Change the authoritative Cerebral setup path to register the stable Cortex
   executable with exactly one argument: `stdio`.
3. Update Cerebral documentation that currently says the connector launches
   Cortex with no arguments.
4. Add or update focused tests proving:
   - installed Cortex registration contains `arguments: ["stdio"]`;
   - connector provisioning preserves that exact argument;
   - an empty argument list is no longer produced by the Cortex setup path;
   - unrelated providers retain their own explicit argument arrays.
5. Run the smallest warning-strict affected build and focused Cortex/connector
   tests. Do not run an excessive matrix.
6. Build the next Cerebral candidate using its established build/version
   process. Preserve `C:\ProgramData\Pegasus\Cerebral`.
7. Use the product-supported connector stop/provision/start lifecycle to replace
   the saved provider definition; do not hand-edit it while the connector is
   running.
8. After an explicitly authorized elevated swap/install, verify:
   - `PegasusCerebral` is Automatic and Running;
   - connector health is reachable and authenticated;
   - Cortex inspection state is `ready`;
   - MCP identity is `pegasus-cortex` with the installed Cortex version;
   - all eight required Cortex semantic tools are present;
   - `cortex_status` reports ready storage and expected product identity.

## Boundaries

- Do not change the Cortex stable launcher merely to accommodate an empty
  Cerebral argument array; `stdio` is the explicit supported MCP mode.
- Do not use a root code as generic PowerShell or service execution. Root codes
  authorize only live PAO operations whose schemas explicitly accept `root`.
- Do not modify, copy, seed, migrate, or delete either product's databases.
- Do not begin the Cortex/Cerebral shared-library consolidation. That work
  starts later with a separate baseline and read-only duplicate inventory.
- Keep hashes internal to integrity diagnostics; identify products and upgrade
  relationships through signed version metadata and embedded manifests.

## Switch-back gate

Switch back from Spark after the source/test correction and live provider
readiness are complete, or earlier if a security, installer, privilege,
cross-product architecture, or data-migration decision is required. Use the
stronger model for the future shared-library baseline and ownership design.

## Current execution checkpoint

- Source correction is complete: Integrator now normalizes the installed Cortex
  provider to `arguments: ["stdio"]`; the contract constant and docs are
  updated.
- Version `0.2.14` is published to `deploy\win-x64`; Worker, Integrator, and
  Orchestrator each report `0.2.14`.
- Warning-strict Release build passed with zero warnings and zero errors.
- Focused `--cortex-core-only` tests passed, including the new explicit-stdio
  connector assertion.
- The user completed the supported elevated atomic swap. Installed product,
  registry, installation marker, hot-swap receipt, executable metadata, and
  state verification all report `0.2.14`; the `PegasusCerebral` service is
  Automatic and Running.
- The supported service settings and connector stop/provision/start lifecycle
  replaced the legacy empty Cortex argument list with exactly `stdio`. No
  Cortex or Cerebral database was copied, migrated, seeded, replaced, or
  deleted.
- Live Cerebral inspection now reports the connector reachable and Cortex
  `ready`: MCP identity `pegasus-cortex`, Cortex version
  `1.2026.09.18.03.07.A`, storage `sqlite-v2`, network and service both false,
  all eight required semantic tools present, and no tools missing.
- Spark scope is complete. The next shared-library baseline and ownership design
  belongs to the stronger model as a separate task phase.
