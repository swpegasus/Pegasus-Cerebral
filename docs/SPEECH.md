# Local speech providers

Status: the removable provider boundary, Windows CPU transcription, and the separate `pegasus.ai-dictation` desktop plugin are implemented. Known-WAV inference and native default-microphone capture/cancellation/reopen were exercised. The actual native plugin runtime also mounted/unmounted the package and inserted explicitly configured fixture transcripts into shown composer/answer controls at 1024×768. A separate complete-application acceptance then mounted the real package in a shown Pegasus Cerebral window, recorded a person through the default microphone for seven seconds, ran the local Parakeet model, and inserted the 86-character result into the actual composer without submitting it.

## Implemented provider contract

`Cerebral.Speech` has no NuGet runtime dependencies. Its v1 entry point is:

```csharp
ISpeechProvider.TranscribeAsync(
    SpeechAudioInput audio,
    SpeechModelBinding model,
    CancellationToken cancellationToken) -> Task<SpeechTranscript>
```

`SpeechAudioInput` names an existing absolute WAV path. `SpeechModelBinding` supplies an explicit model ID, revision, and absolute model path. `Descriptor` identifies the provider and whether it supplies partial results. `Inspect` checks platform and required file availability; it does not claim model compatibility or working audio hardware. The transcript contains text, recording duration, elapsed milliseconds, and provider/model identities. Recognized text goes directly to its input owner; this API does not create a Chat turn, call an LLM, or send a prompt.

`NemoCliSpeechProvider` implements the pinned NeMo-Speech.cpp **0.1.0 Windows x64 CPU** CLI. It accepts mono 16 kHz PCM16 RIFF/WAV recordings up to 120 seconds, with a 60-second default recognition deadline configurable between 100 ms and five minutes. Other formats, duplicate/malformed WAV chunks, excessive output, malformed JSON, or results naming a different input file are rejected. Empty recognized text is valid for silence. The caller keeps the recording until the operation settles, then removes its own temporary capture. File handles deny replacement while the child reads the recording and model.

The adapter owns one hidden native process per recording with separate argument values, explicit local model, explicit CPU backend, redirected bounded streams, and no shell. It does not invoke model discovery/download, microphone capture, HTTP serving, or a service. Overlapping calls to the same provider are rejected as busy. Cancellation and deadline failures terminate the exact owned process tree and wait for confirmed exit; an unconfirmed shutdown is a distinct error. Cancelled requests return no transcript. The process exits after each recording, releasing its model memory. This first implementation does not keep a warm model, stream partial text, or use the GPU.

The CLI's `confidence=1` output is not presented as a calibrated confidence score. Word timestamps and verbose diagnostics stay outside the returned transcript. Native failure diagnostics are bounded and may contain local paths; the desktop should surface a short actionable error and keep diagnostics behind details. Parakeet is an automatic speech-recognition model whose documented output is text with optional timestamps. It does not expose speaker enrollment, speaker identity, diarization, or a remembered-primary-speaker result through this runtime. Its documented noise robustness does not distinguish another person's intelligible speech from the owner's voice. A future “my voice only” option therefore needs a separate local speaker-verification/diarization component and explicit enrollment controls; normalization cannot provide that boundary.

## Package and attribution

The selected files come from [NVIDIA's versioned native release](https://github.com/NVIDIA/NeMo-Speech.cpp/releases/tag/v0.1.0) and [NVIDIA's official Parakeet TDT 0.6b v3 model](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3). The runtime uses Apache-2.0 with bundled third-party notices. The model uses CC BY 4.0. Preserve the runtime licenses/notices, original model link, publisher, revision, license link, model card, and attribution when packaging or moving these assets.

Development assets are separate from build output under `.runtime/speech/`:

| Asset | Location | Bytes |
|---|---|---:|
| Pinned source ZIP | `nemo-speech-0.1.0-windows-x86_64-cpu.zip` | 4,730,421 |
| Extracted runtime | `nemo-0.1.0-win-x64-cpu/` | 17,893,349 |
| Official model | `models/nvidia-parakeet-tdt-0.6b-v3/parakeet-tdt-0.6b-v3.q8_0.gguf` | 713,975,456 |
| Known sample | `fixtures/jfk.wav` | 352,078 |
| Package metadata | `speech-assets.json` | — |

The model is pinned to revision `541d1f99c6b0c3cd0b11a95167540bb8edefd82b`. `MODEL-CARD.md` and `ATTRIBUTION.txt` accompany the unchanged publisher GGUF. Runtime license material remains under `share/licenses/nemo-speech/`. These assets have not been added to the installed model registry, an installer, machine PATH, or a service. No CUDA installation, Python environment, or alternative speech runtime was required.

PAO rejected the official archive with `archive_name` because its entries use Windows backslashes. The development extraction inspected all entries, rejected absolute/device/traversal/link paths, bounded count/expanded size, and verified every destination stayed under the exact new runtime directory before using native ZIP extraction. This was a local package compatibility fallback, not a change to PAO archive admission.

## Verification

The standalone test project is `tests/Cerebral.Speech.Tests`. Its ordinary run uses deterministic child executables to exercise process handling; `--live` additionally invokes the real downloaded recognizer/model on the pinned official WAV. These evidence levels are distinct.

```powershell
dotnet build tests/Cerebral.Speech.Tests/Cerebral.Speech.Tests.csproj -c Release --disable-build-servers -p:TreatWarningsAsErrors=true
dotnet tests/Cerebral.Speech.Tests/bin/Release/net10.0/Cerebral.Speech.Tests.dll --live
```

The real known recording lasts 11 seconds. The adapter returned the complete expected JFK reference, with punctuation, in 1.18–1.22 seconds measured from child launch through result parsing on this host. That is one short CPU sample, not a general latency or accuracy benchmark. Initial direct CLI inspection also reported the CPU backend and exit code zero. Streaming recognition, noisy speech, other languages, speaker filtering, and interactive UI focus changes have not been live-tested by this test.

Focused fixture checks cover malformed/duplicate/mismatched result data, native failure, excessive output, invalid audio, no child window, overlapping-request rejection, cancellation and deadline termination, already-cancelled requests, and successful reuse after failure. The fixture can prove lifecycle behavior; its generated text is not speech inference evidence.

## Separate AI Dictation desktop plugin

`examples/Cerebral.AiDictationPlugin` supplies the removable `pegasus.ai-dictation` package. It leaves `pegasus.dictation` and its Windows recognizer intact. Its **🎙✦ AI Dictate** action appears on supported text-entry hooks after the package is mounted by the host. First press records; pressing Stop AI on the same input finishes and transcribes; pressing Cancel AI during transcription discards it. Selecting another input first cancels and settles the old operation. Listening/input-level, transcribing, success, and error statuses use the existing text-entry activity sink.

Send also invokes the desktop SDK's generic text-entry submission preparation hook. If AI Dictation is still listening, the plugin finishes that segment, awaits local transcription, inserts the result at the live cursor, and only then lets Cerebral freeze the text and attachments. No recognized text, cancellation, or transcription failure keeps the message unsent. The plugin remains the sole owner of capture and transcription; the Orchestrator only coordinates the versioned hook and reads the completed host-owned text box.

Its opt-in **Auto** control follows the host's plugin-accessible keyboard focus. Enabling it focuses the selected editor, starts capture, transcribes after the configured quiet interval, inserts at the editor's live selection, and begins the next bounded recording while that same editor remains focused. Typing, selecting, or moving the caret during capture is preserved because the final insertion reads the current selection. Clicking the background, a non-editable control, or another supported editor cancels the old capture before it can insert; focus on another supported editor starts a new capture for that exact target. Provider/configuration errors pause the loop instead of restarting the executable repeatedly. Older hosts without the optional focus capability retain the earlier one-recording automatic behavior.

The AI Dictation settings panel uses the host's plugin data directory and saves adjustments immediately. It accepts explicit runtime/model paths and also resolves missing or stale paths from the host's versioned product-path contract, including the shared portable `Tools` directory and model repository. The current NeMo-Speech.cpp package is CPU-only: Configuration shows CPU execution as selected and disabled instead of presenting a nonfunctional GPU choice. Model ID, revision, original source and license metadata remain plugin-owned. Configuration does not rewrite installed Worker/model settings or load an LLM. Runtime/model binaries remain outside the plugin build output. The built plugin requires its `Cerebral.Speech.dll` alongside its own DLL and manifest; the host supplies `Cerebral.Desktop.Plugins.dll`.

The solution includes the speech library, AI dictation package, and both focused test projects. `Directory.Build.targets` builds and copies `pegasus.ai-dictation` alongside Windows Dictation for native Cerebral and Configuration outputs, and includes it in the existing publish copy hook. Only managed DLL/JSON package files are included; the speech executable and model weights remain separate. A missing manifest or speech-provider DLL fails the build copy step. The existing generic bundled-plugin discovery supplies the normal removable enable/disable flow; no AI-dictation-specific host route is added.

`WinMmWaveCapture` uses the Windows default microphone and four fixed native PCM buffers without a new audio dependency. It reports sample peak amplitude, not hardware gain. Capture runs off the UI thread and resets, unprepares, and closes its exact device handle before recognition begins. Temporary WAV files are removed after success, error, or cancellation. A native driver that does not confirm release produces an explicit error rather than freeing a buffer it may still own.

`tests/Cerebral.AiDictationPlugin.Tests` exercises exact-target success, removed answers, changed conversation generation, cancellation during recognition, switching targets, plugin disposal, temporary cleanup, plugin-owned settings, repeated focus-owned automatic capture, live-caret insertion after concurrent editing, and focus-loss cancellation with deterministic capture/provider fixtures on the WPF dispatcher. Its opt-in `--capture-smoke` additionally uses actual native audio capture:

```powershell
dotnet build tests/Cerebral.AiDictationPlugin.Tests/Cerebral.AiDictationPlugin.Tests.csproj -c Release --disable-build-servers -p:TreatWarningsAsErrors=true
dotnet tests/Cerebral.AiDictationPlugin.Tests/bin/Release/net10.0-windows/Cerebral.AiDictationPlugin.Tests.dll --capture-smoke
```

The native check found three input devices, captured 1.928 seconds from the default device with 21 level updates, cancelled a second capture, and successfully reopened for another 0.308 seconds. All owned audio was deleted. This proves device capture/release, not recognition accuracy from that microphone or shown-window insertion. No captured microphone content was transcribed or printed.

`--mount` uses the actual `DesktopPluginCatalog`, `DesktopPluginRuntime`, scoped host, and compiled package to check Configuration/Orchestrator contributions, empty explicit asset defaults, error reporting, disable, and stale-action rejection. `--shown` additionally shows an owned 1024×768 native WPF window, configures a fixture-only executable/model in its isolated data folder, then drives the mounted action with real routed button events and actual WinMM recording. It verifies separate composer/answer insertion, removed-answer cancellation, unmount during recording, no Chat submission, and audio cleanup. The fixture executable returns identified deterministic text; it is never selected by product code or used as a runtime fallback.

The shown run passed 24 mount/control checks at DPI scale 1, in addition to 16 lifecycle/settings checks. One WPF render of the actual shown test content is retained at `.runtime/acceptance/ai-dictation-current.png`; it excludes unrelated windows and is not an OS-wide screenshot. Native plugin DLL mappings may remain until their process exits, so the acceptance runs in an owned child process and removes its exact fixture folder after exit. This tests cooperative UI unmount without claiming immediate in-process DLL replacement.

## Complete-application acceptance and retained boundary

The complete-application lane uses an isolated plugin catalog and plugin-data root, displays a visible recording countdown, and runs in an owned child process so its native package can be removed after exit. It does not load or modify the user's plugin catalog, connect to the Worker, submit a Chat message, or print the recognized text. The result reports only its character count and target. This is actual person-spoken microphone/model/UI evidence for one English utterance on this host; it is not an accuracy benchmark, installed-package acceptance, or evidence for other microphones, languages or providers.

The plugin keeps the following runtime boundaries:

1. Capture in the signed-in desktop session, with one active target and a capture/session generation. Store only a bounded temporary recording, not an agent message.
2. Keep microphone levels and partial recognition in the activity UI. Commit final text once, through the exact original `IDesktopTextEntry.InsertAsync` after checking its lifetime and generation again.
3. Cancel capture/recognition on conversation change, input removal, stop, plugin unload, or target replacement. Never redirect a late result into whichever textbox happens to have focus.
4. Use the existing read-back setting only when the user submits a composer request. Recognized answer text remains an answer to that form.
5. Expose provider/model availability and configuration through the removable AI dictation plugin. Keep Windows dictation as its own identifiable provider/action. Do not silently switch providers after an error.

Native C ABI/streaming and a warm helper may be added behind the same feature boundary later. Version them explicitly because the upstream native API is an early release. Installed-package use and broader accuracy/device testing remain separate from the successful source-built complete-window acceptance.
