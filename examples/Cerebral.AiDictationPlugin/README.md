# AI Dictation working source

The 1.2.8 source successor repairs continuous dictation across Send. Qualification belongs under `build/ReleaseFeatureVerification-20261113/DictationSendRestart01`; local synthetic checks do not establish microphone or installed acceptance.

Send gracefully finishes the owned Main recording, drains the final phrase and checked insertion, and joins helper shutdown before Main freezes its message. Semantic composer views cannot bypass that handoff; unrelated external destinations remain untouched. Recovery audio and uncertain insertions still require deliberate recovery or Discard. Dictation never sends a message.

An explicit Start on the exact current Main prompt uses its protected draft and caret without requesting keyboard focus, including when Main's editor is collapsed after handoff. Other destinations retain their existing focus requirement. Acknowledgment does not activate a window, select a panel or steal focus.

On a compatible host, the prior continuous intent rearms only after the exact prepared request is accepted and Main acknowledges its new empty composer revision. Stop, focus/owner changes, intervening draft edits, failed/cancelled submission and pending recovery prevent rearming. An unconfirmed submission stays paused through later receipt reconciliation; check the request before using Start again. The callback neither focuses another editor nor replays audio. The original preparation overload finishes recording without automatic rearming.

The exported 1.2.8 package requires outer package schema 3 and exact host facet `cerebral.desktop.text-entry-submission-lifecycle/1`, backed by the new SDK and Desktop implementation. Earlier hosts reject that outer schema before installation. Existing package schemas 1/2 retain their contract; the inner native manifest remains API 1. Core version 0.2.22 alone does not establish this capability. No new runtime/model or framework-wide rebuild is required.

## Automatic words and manual recording

Status Start uses the real Main composer. With the acknowledged automatic preference enabled, the default mode recognizes completed phrases after the saved pause duration using the selected offline CPU model, including Parakeet. PCM capture continues while recognition, optional final-phrase grammar and insertion run in order on one consumer. The 1.5-second default pause is preserved; this change does not claim measured microphone latency. Dictation never submits, sends Enter or clicks Send.

`LiveWordsWhileSpeaking` is a separate, explicit local preference (default false). When enabled, genuine incremental recognition uses the optional installed Nemotron English model; partial hypotheses may correct earlier tentative words. No grammar request runs per partial. A missing streaming asset refuses only that selected mode before capture. Existing settings without the new preference use completed phrases, with no new asset or dependency required.

Opening the popout never starts recording. Its one-off Record → Stop → Play / edit → Insert flow captures before requiring AI and uses the selected offline model, including the existing Parakeet Q8. A transcription failure preserves one bounded plugin-owned temporary recording for explicit Play. Replacement, discard and disposal remove that owned clip. No system microphone/output preference is silently changed.

The floating preview displays actual completed phrases in pause mode and actual recognition events in native live-word mode. The same pure WPF changed-span helper used by Main fades new/corrected glyphs together; completed text is never staggered to suggest live decoding. User interaction/reduced animation/high contrast follow the helper's cancellation/degradation behavior. One-off offline results appear together after Stop.

Effective path resolution fills only empty exact-bundled choices from actual host ProductPaths. Explicit/custom choices and acknowledged settings are preserved; runtime resolution never saves them. Portable settings do not enable native live-word mode or import an asset choice; complete/local settings preserve its explicit preference.

## Completed-phrase bounds and recovery

The plugin-private segmenter uses the existing amplitude threshold (approximately 2% PCM peak), sample-counted quiet time and 200ms of preroll. This is an energy gate, not a new VAD model or a claim of measured noise robustness. Each sample belongs to one phrase. A completed phrase owns its trailing quiet; that tail is not reused as the next phrase's preroll. Deliberate repeated words are preserved without fuzzy text deduplication.

There is one active decode, at most two waiting completed phrases, at most 30 seconds / 960000 bytes of waiting PCM, and at most 30 seconds per phrase including preroll and its quiet tail. A full queue or a phrase that cannot reach a complete pause within its bound stops capture explicitly. It does not silently drop a phrase, force an unaligned word split, reorder speech or retry audio. The inherited full-run capture cap is two minutes; it drains captured phrases, retains the run audio and shows a persistent recovery notice. Review earlier inserted text / Play, then explicitly Discard the recording before a new Start. Automatic capture is not indefinite.

Stop ends capture, flushes the final active phrase once, drains the ordered queue and closes the resident helper. Cancellation, destination interruption or a recognition/insertion failure stops capture and abandons queued writes. The captured run WAV is finalized even when the PCM callback refuses or cancellation interrupts capture. Failed/interrupted run audio remains for explicit Play and Discard; it may contain phrases already inserted, and is never automatically re-transcribed. Pending audio blocks a new Start and submission until deliberate recovery/discard. Successfully applied run and temporary phrase WAVs are removed. Explicit Discard or plugin shutdown removes retained audio; cleanup failures are surfaced.

## Native process and audio boundaries

`NativeSpeechProvider` is the production factory. Its fixed private `Cerebral.AiDictation.NativeHost.exe` lives in the plugin's `NativeSpeech` subfolder. Ordinary project builds include/copy that helper's executable, assembly, dependency metadata and runtime configuration. It has no listener, service, desktop-control capability or generic command interface. It loads only the selected installed NeMo-Speech CPU SDK through its stable0.1 C ABI.

One owned helper retains the model between automatic phrases. Stop flushes the current stream, then destroys the recognizer and releases the model lease before closing the process. Error/cancellation ends only that owned child's input and drains abandoned output until its natural exit; no kill, name/PID discovery or automatic inference retry occurs. An expired native-call deadline is uncertain and disables a new run until actual exit is confirmed. Native DLLs belong to the process lifetime because the recorded feasibility test exposed a VCOMP/OpenMP crash after dynamic unload. Native libraries never load in Main.

Private framed JSON carries bounded mono16k PCM16 chunks and recognition results. Frames are capped at262144 bytes, audio chunks at6400 bytes, each recording at120 seconds, and result text/bursts at32768 characters. A64-item audio queue stops explicitly if decoding falls behind; it never silently drops or reorders audio. Requests/results carry version and monotonically increasing identifiers. Unknown operations, state conflicts, oversized/truncated input, missing readiness and incompatible SDK identity fail closed. Parent deadlines bound UI waiting; an unresponsive native call remains tracked in its exact helper process without termination or replay.

Capture sends processed chunks immediately. Optional normalization measures the initial calibration interval without holding streaming audio; its additional gain applies only to future chunks. Batch one-off calibration preserves its existing whole-calibration behavior. Silence segmentation and decoder endpointing use the saved silence-wait duration. Keeping an offline Parakeet model warm removes repeated process/model creation, but does not make Parakeet support streaming.

## Main and destination ownership

Main updates require `IDesktopDefaultTextEntryHost.SupportsDraftPresentation`, the exact default entry and current conversation binding. The existing draft compare-and-swap also checks the expected caret/selection and supplies the new selection. Only Completed plus exact predicted text, revision+1 and collapsed caret rebases the owned phrase span. Original selected text is preserved. No-op finals do not create a revision, fade or caret move.

User edits, observed selection/focus changes, binding/lifetime loss and unconfirmed writes stop composition and retain pending words. Already visible tentative words may not be automatically inserted again; their retained review is inspection-only until discarded after checking Main. Earlier confirmed phrases remain. Generic/Windows entries lack atomic draft/range CAS, so only final phrases use their existing checked insertion/readback route. Their genuine partials may appear in the private floating preview, never as fabricated external edits.

External destination access remains a separate acknowledged opt-in for supported same-user, non-elevated plain Edit controls. Focus observations retain one eligible identity without reading text or scanning windows. Start captures that exact destination. A running operation never follows later focus into another app. Existing uncertainty/no-replay and cancellation boundaries remain in force.

## Optional model admission

The proposed English streaming asset is NVIDIA `nemotron-speech-streaming-en-0.6b.q8_0.gguf`, revision `ebe59e5a817142986528bbbee5dba8db7b38ed50`,699872960 bytes, SHA256 `d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d`, under the NVIDIA Open Model License. Its explicit human approval question is pending; nothing downloads it automatically. The native helper verifies its exact bytes/hash through a read lease held throughout use.

Use the existing plugin resource installer with a distinct destination `AI-Dictation/Nemotron-English`, never the parent `AI-Dictation`: that installer replaces each declared destination directory. Keep the existing manual Parakeet and explicit custom settings. The bounded proposal/evidence lives under `build/ReleaseFeatureVerification-20261113/DictationLiveWorking01`.

## Evidence levels

Recorded native probe02 used existing SDK0.1.0/Parakeet, a public four-second JFK fixture and two restricted CPU threads. Two decodes completed in roughly974ms/771ms on one recognizer; offline-only streaming refusal and orderly process exit were observed. This is one native feasibility test, not actual new-model streaming, microphone latency, sustained reliability or quality evidence.

The successor focused suite uses deterministic PCM/capture/providers and unshown WPF to check capture during delayed recognition, grammar and insertion, exact phrase boundaries/order, preroll, backlog/long-speech bounds, Stop/cancellation, destination conflicts, uncertain-write no-replay, separate native admission and one-off controls. Fake passes must be reported as deterministic/unit evidence. The prior real recorded IPC result is consumed and is not rerun for this successor. New model performance, audio devices, native windows, external typing and deployment require their own actual evidence.
