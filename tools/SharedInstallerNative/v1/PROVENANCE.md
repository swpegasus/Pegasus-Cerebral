# Cerebral native bootstrap source adaptation

This is a source snapshot of the in-progress Pegasus Cortex native bootstrap,
adapted locally for Cerebral. It is **not a qualified production native bundle**.
The upstream implementation, this adaptation, the two-profile caller and their
protected-load/parent-crash behavior have not been qualified by this snapshot.
The complete upstream `LICENSE` is retained byte for byte. The adjacent closed
source manifest records each upstream coordinate/hash and each local byte/hash;
its entries are provenance data, not a compiler or publication grant.

Upstream coordinates are relative to the Pegasus Cortex source checkout:
`tools/windows-installer/native/` (13 native/project/definition files),
`tools/windows-installer/` (the two named generators),
`tools/windows-installer/shared/` (four internal build-ownership sources), and
`LICENSE`.
There is no cross-checkout runtime or build reference. No upstream file is
modified. This snapshot does not imply a separately published neutral package.

Local changes are deliberately bounded:

- `ChildLaunch.cpp` derives `SystemDrive` from the Windows directory so the
  verifier can resolve ProgramData in the otherwise restricted environment.
- `ProtectedStage.cpp` owns the known-folder allocation with RAII before either
  the API failure check or allocating a `std::wstring` can throw.
- The guard requires generated role 2 at compile time and exports only `Admit`.
  Cortex-only trust-action and current-outer-path code is removed, including its
  role-1 process-name assumptions. The generic readiness/custody wire is retained.
- Native project gates require a fixed Main/Worker review profile; Main's outer
  is x64, Worker's outer Win32, and both guards remain Win32 Unicode/static CRT.
  Review fixtures use `EnableIncompleteBootstrap=true`. The release build
  requires the generated header digest, verifies both embedded profiles, and
  checks the signed output against the selected publisher.
- The two generators accept Cerebral only and add `RenderOnly`. That mode returns
  generation text; the fixed input owner performs create-only writes and retains
  the actual resulting files. The existing resource schema/framing is unchanged.
- The internal build-ownership sources are a separate W derivative of the
  existing neutral implementation. Explicit usings/nullable context support the
  reviewed standalone compilation. W removes automatic stop/termination on
  cancellation, soft deadline and post-creation failure, removes kill-on-close,
  retains the same raw child/job/pipe/input objects when uncertain, and attempts
  independent closes with the original failure first. No C source is changed.

## Fixed profile plumbing and its limits

`scripts/Cerebral.NativeBootstrapProfiles.psm1` describes exactly these pairings:

| Profile | Managed project / RID | Guard | Native outer |
|---|---|---|---|
| Main | Cerebral.SetupBootstrap / win-x64 | private Main Win32 Unicode build | x64 Cerebral-Setup.exe |
| Worker | Cerebral.WorkerSetupBootstrap / win-x86 | separate Worker Win32 Unicode build | Win32 Cerebral-Worker-Setup.exe |

Both use wire role 2 (`cerebral`). Each guard header pins the exact finalized
verifier bytes for its own profile. They cannot share one guard binary/header.
Resource 101 is managed-verifier.exe, 102 inner-installer.exe, and 103 the existing
closed bootstrap identity JSON. No new protocol or alternate identity parser is
introduced.

The adjacent `scripts/Cerebral.NativeBootstrapInputs.cs` reuses the existing
`tools/SharedInstallerPublication/v1/Pegasus.DirectoryIdentity.cs` in the SAME
reviewed compilation. The module does not compile a helper automatically.
`OpenPair(workspace, mainVerifier, workerVerifier)` requires existing fixed
`main/{guard,outer}` and `worker/{guard,outer}` directories. It retains the actual
verifier streams plus all existing ancestors with stable namespace leases.
Generated file writes use a writer-to-reader native-identity handoff; final
streams deny write/delete. Header/resource creation and output capture are
one-attempt operations. `WithProfileInputs(profile, Action<ProfileInputs>)` is a
bounded synchronous borrow and rejects nesting/reentrant disposal. A callback
failure releases its borrow flag, not the owned cohort.

Public owner methods `CreateGuardHeader`, `RetainGuardOutput`, `RetainInnerOutput`,
`CreateResources` and `RetainOuterOutput` name fixed coordinates only. Capturing
inert or real files proves custody of those bytes, **not** their PE architecture,
source, compiler provenance, signature or execution safety. Neither the public
profile records nor generated text is an authority capsule. The compiler owner
must hold this SAME instance until exact process/job/drains are terminal,
including failure/Unknown; input borrowing alone does not prove that.

`scripts/Cerebral.NativeBootstrapCompilerOwner.cs` is an explicit **review-only**
fixed facade over the internal ownership code. `OpenReview(inputs, projectRoot)`
holds the actual closed source cohort and a compiled expected source-manifest
hash. It mechanically retains the fixed named MSBuild, VC and SDK tool objects
under the current OS ProgramFilesX86 coordinates (VS 18 BuildTools, MSVC
14.51.36231, SDK 10.0.26100.0 and observed VC v180 targets). This is not publisher
verification, an ACL trust policy or proof of the full toolchain dependency graph.

The only start/capture methods are `StartMainGuard`, `StartWorkerGuard`,
`StartMainOuter`, `StartWorkerOuter` and their matching `Capture...` methods.
No caller executable, arbitrary argv, verifier delegate or completion flag is
accepted. Four fixed command plans use `/noAutoResponse`, `/m:1`, `/nr:false`,
an explicit tool/version profile, no shared compilation, no Directory.Build
discovery, empty forced C++ imports and a new private UserRootDir. Environment
values are reconstructed rather than merged; inherited CL/_CL_/LINK switches,
.NET hooks, credentials, search paths and MSBuild property overrides are absent.
These choices do not close all SDK/VC imports, task DLLs, headers, libraries,
machine defaults, existing helper services or other implicit toolchain inputs.

The session is strongly rooted before capture/staging/dispatch. It seals the
actual Inputs instance against disposal; a synchronous Inputs borrow cannot enter
the facade before its context gate. The context gate is not held across blocking
`Observe(softDeadline, cancellationToken)`. Deadline/cancellation returns a
retained Unknown observation without stopping drains or the child. Reobserve uses
the SAME owner; stage start and actual output capture are one-attempt operations.
During the session, only the actual successful-terminal process callback can
capture an output into Inputs. Each stage carries its own private context object;
recovery/capture must match that exact object, not merely the shared parent or an
operation ID. An observation's state/ID/arrays never authorize capture or release.
Release checks actual root, descendant job and both settled drains, including
nonzero/capture-failed outcomes. Existing/partial output and intermediate files
are never overwritten, deleted or replayed by the owner.

**Keep the caller host alive until settlement.** Returning Unknown and throwing
out of `pwsh -File` is not a valid caller. Host crash/termination is unqualified:
the non-killing job may outlive the host while parent-owned input handles vanish.
No host-crash protection or production trust is claimed. Inner adoption remains
byte custody; a later NSIS facade must independently bind its actual direct
process or PAO service-job outcome rather than infer it from a CLI exit/EOF.

No production compiler routing, NSIS, signer, verifier/guard execution or
publication runner is included. Qualification still needs the admitted complete
compiler/linker input graph, actual lifetime tests, native/resource inspection of
emitted images, finalized-byte signing joins, protected pre-load/MIC and
original-child parent-crash custody checks, then a deliberately authorized
fresh-system test.
The existing unreachable NSIS runner's deletion/timeout behavior must be resolved
before any future unhold; this adaptation does not make that runner reachable.

All three public publication refusals remain in build.ps1,
build-installation-kit.ps1 and Cerebral.InstallationManifest.psm1. No direct NSIS
output may be substituted for the missing qualified native outer pipeline.

The focused standalone fixture is
`pwsh -NoProfile -File tests/Packaging.Tests/NativeBootstrapProfiles.Tests.ps1`
in a fresh ordinary PowerShell 7 Windows host. It compiles the two managed helper
sources only and exercises inert input/header/resource custody. It does not
compile or execute native images, run NSIS, sign, install or change trust.

The separately selected compiler-owner fixture is
`pwsh -NoProfile -File tests/Packaging.Tests/NativeBootstrapCompilerOwner.Tests.ps1 -Workspace <absent LocalAppData/CerebralNativeOwner-GuidN>`.
It is authored for ONE actual ordinary Main-guard MSBuild with inert verifier
bytes. It preserves all output, tests canceled observation followed by the same
actual child to terminal, and performs read-only PE metadata inspection. It never
executes the generated guard. A missed/unavailable behavior is not a pass; this
source document is not evidence the new fixture was run.
