# Source handoff — 2026-11-28

Owner task: `01a2261c-d264-7500-a4aa-e874f45cc60b`. Coordinator: `01a12d3c-3e5c-74c0-ac4e-90757108c5a8`.

Changed scope is only the new `examples/Cerebral.GenerativeUiPlugin` and `tests/Cerebral.GenerativeUiPlugin.Tests` folders. No shared SDK, host, installer or solution file changed. Source is frozen for coordinator integration.

Completed evidence:

- Real isolated compilation of the source-linked parser/lifetime console test project with .NET 10 Release: zero warnings and errors. PAO job `aa89c796044641f08ddb0cac458d0d6a`, natural exit zero, no timeout/truncation. Output is in the test folder's ignored `artifacts` directory.
- Real test executable run: **34 deterministic unit checks passed**, exit zero. These are parser/lifetime unit tests using synthetic documents; they are not desktop, service, model, provider, network, visual or end-to-end evidence.
- Source inspection confirmed the existing accepted-message decoration route in `Cerebral.Desktop/Plugins/DesktopPluginRuntime.cs` and the deferred/same-binding conversation notification behavior in `DesktopPluginHostAdapter.cs`. The scaffold handles that distinction and observes committed higher revisions. Source inspection does not prove runtime behavior.
- Official upstream A2UI v1.0 envelope/shared-types/protocol and Apache-2.0 license were inspected. README links the exact upstream file locations and states the local schema's lack of A2UI conformance.
- Own exact-task native Cortex start/task creation and private cache status → missing-only init → expected-generation-none refresh → bounded read succeeded. Cached previews were not promoted to exact-record proof.

Subsequent coordinator-authorized leaf verification completed against the exact five installed SDK files under `C:/Program Files/Pegasus/Cerebral/Applications/Desktop`. All five sizes/SHA-256 matched the coordinator's pins before and after testing. No installed files were changed. Direct DLL references were used; no shared project graph was built. No SDK DLLs were copied into either plugin output folder.

Both plugin leaf builds and the Native fixture build passed with zero warnings/errors: PAO jobs `f17074df4bf5422996d1104fa1502285` (desktop), `9fb6aa2208884907a9103f8ad8993a0a` (service), `ca9e32e7523140b487ea523577249fc8` (fixture). Each exited zero naturally. The Native executable passed **30 synthetic WPF/fake-host and direct-service unit checks**. It used actual WPF controls and loaded/unloaded window lifetime, simulated button events, and fake draft/service hosts; this is not a human click, visual inspection, Worker permission/integration, real model, network or end-to-end pass. The fixture closed its own window normally.

Covered: pure service composition returns the accepted-message fence and `rendered=false`; provider rejects unknown operations/duplicate/extra fields; cancellation/disposal; assistant/current-chat/truncation eligibility; invalid-payload diagnostic; no preselection; unloaded-view refusal; empty-draft rule; exact draft binding/revision; host rejection and uncertain results without automatic retry; higher committed revision surviving same-binding metadata; chat-switch disablement and event cleanup.

Final output pins (SHA-256):

| Output | Bytes | SHA-256 |
| --- | ---: | --- |
| Desktop plugin DLL | 31,232 | `162ea6c9f1d0287d15864ca12772fd5e4940c33146222a1e5ba18e33c38cf04c` |
| Desktop manifest | 414 | `f9bf61c670604a1a0cd2ca844bf25b6af0013ddeb1cb111b14e557c3d2e34d66` |
| Service plugin DLL | 29,184 | `b56e1b4557c936cc0963794d608888b5a7c30990819ff5c5a620d54548fe2e99` |
| Service manifest | 455 | `9e8c9f8d648c6ecb51de2f9c5304ffbe4287fbacbfe3f0df87f8ea7a09bdd0cc` |

Machine-readable full SDK/output pins and evidence tiers: `tests/Cerebral.GenerativeUiPlugin.Tests/artifacts/leaf/verification.json` (ignored task-owned output). Plugin binaries/manifests are under that folder's `bin/<project>/release`. The Native fixture is under `artifacts/native/bin/Native/release`; SDK copies there are fixture dependencies, not plugin payload.

Read-only integration review found that JSON escaping could expand a valid bounded document beyond the Worker's 32,768-character extension-output ceiling. The coordinator authorized only the provider guard and proportional existing fixture assertions. The service now serializes the complete envelope once and rejects an oversized result with bounded `result-too-large` evidence before returning success. It neither truncates documents nor changes the shared limiter. Affected service build `22887ea8544e4a619c1eeaf3737bd3ab` and fixture build `366ba59c3be2439dbee34b30e0310fd0` each passed with zero warnings/errors; the existing fixture executable now passes **37 checks**, superseding its earlier 30-check count. Added cases cover normal complete output, the review's valid eight-block literal-`<` expansion, bounded rejection, smaller escaped content, exact 32,768-character intact JSON/fence, and rejection one character above. These are direct-provider unit checks, not real dispatcher execution. Existing directories/evidence were reused. Prior service DLL SHA-256 was `281ea4dc04f3c204aa6fca82f1f1465ac484336d50b41c29fa15191a7c3c24f2`; the table holds the corrected current pin. Desktop DLL and both manifests are unchanged.

Still not executed: real Worker dispatcher/profile permission checks; missing/disabled package runtime checks; real model composition; host message-journal rendering integration; visual inspection; package install or live product changes. Next: coordinator reviews packaging/admission and schedules synthetic Worker/tool/accepted-message integration. The accepted-message route needs no shared integration hunk. Direct tool-result display is future work, not part of the claimed result. The overall Cerebral delivery goal remains open.
