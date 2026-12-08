# Cerebral AI Dictation (paused source lane)

This provider is deliberately outside `Pegasus.Cerebral.slnx`, the deployment build, and the desktop plug-in catalog. It preserves the intended integration boundary without adding a runtime dependency while the current Cerebral core is being finished.

When resumed, this becomes a separate desktop text-entry plug-in. It must not depend on Windows Speech Recognition, SAPI, or the Windows DTS service.

## Intended flow

1. The plug-in contributes a distinct **AI Dictate** action anywhere Cerebral exposes `IDesktopTextEntry`.
2. A local recorder captures one bounded 16 kHz mono WAV for the selected text field. Recording status and microphone level remain beside that field.
3. A hidden local `nemo-speech` process transcribes the completed recording. No Worker agent, conversation job, or model queue is involved.
4. The plug-in inserts the transcript through the existing text-entry contract and removes its temporary WAV.
5. Cerebral's global **Review my request** option can then run the ordinary Prompt Review flow before submission.

## Swappable profiles

The default planned profile is `nvidia/parakeet-tdt-0.6b-v3`; `nvidia/parakeet-ctc-1.1b` is an alternate. A profile owns the model directory, runtime arguments, supported languages, source URL, license metadata, and an optional user vocabulary. Model packages stay outside the application package and follow Cerebral's existing model-package metadata rules.

The TDT runtime is a record-then-transcribe provider. The future plug-in must report that state honestly instead of presenting it as streaming recognition. Its button and icon must remain visibly different from the existing Windows **Dictate** provider so either provider can be enabled independently.

## Admission requirements before enabling the build

- Add the recorder/runtime dependency only to the AI dictation plug-in project.
- Keep every child process hidden and capture bounded output.
- Validate the configured runtime and model paths before recording.
- Support cancellation, one active recording per field, temporary-file cleanup, and clear unavailable-provider diagnostics.
- Verify insertion into the main composer and question-answer fields without starting a Worker job.
- Keep the current Windows Dictation plug-in usable or removable independently.
