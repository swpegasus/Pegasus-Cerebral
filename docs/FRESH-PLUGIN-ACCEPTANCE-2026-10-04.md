# Fresh plugin acceptance — 2026-10-04

## Outcome and scope

Cerebral's source desktop (0.2.22) created a new useful desktop plugin from one initial prompt, repaired its own compiler errors, built Release, verified the resulting manifest, and presented it for installation. The authorized owner then accepted the installation through the desktop control pipe. Codex did not write or edit the generated implementation or send refinement prompts during the successful creation run.

The test plugin is **Draft Statistics**, ID `pegasus.draft-statistics`, at `C:\Users\me\AppData\Local\Pegasus\Cerebral\Source\Projects\DraftStatistics`. Its 47-line implementation uses `IDesktopPlugin`, one `DesktopPanel`, the host's read-only `GetDraft()`, and a dynamic text theme resource. Optional composer actions and message presentations are empty. It adds no service component, workflow, input mode, network dependency, or draft submission effect.

Earlier attempts exposed SDK and harness defects and are retained as failed evidence. The same initial request was reused with a fresh project after the generic fixes. Those earlier attempts are not acceptance passes; this proves one successful autonomous creation case, not universal reliability for arbitrary plugins.

## Durable runtime evidence

- Chat: `38aed2b50f5e4bc59ea1d8da97aea44b`.
- Creation run: `fresh-draft-statistics-20261004-v6`, **Completed**, 48 engine steps, 39,471 ms active runtime. Seventeen semantic tool calls included rejected malformed calls and compiler failures repaired by the model.
- Successful final Release build effect: `36709014bb784746a3c4d9f111483e9b`.
- Verification after the final source edit and successful build: `0d51fc5b51284870900e7e4bc696f478`.
- One valid presentation: `9026021a774f4431a34ff1d762fe643c`; owner review request `34f2074530dd414f9ecd556ba8779a16`, completed installation of version 1.0.0. An earlier malformed presentation was rejected before submission.
- Installed plugin loaded without an error; selected panel: `pegasus.draft-statistics.draft-stats`.

## Real UI checks

The desktop control pipe invoked the actual visible WPF Refresh button through its native automation pattern. These checks executed the generated plugin rather than calling a substitute count function:

| Draft | Characters | Words |
| --- | ---: | ---: |
| Empty | 0 | 0 |
| `alpha  beta\tgamma\r\ndelta` | 24 | 4 |
| Space, tab, CR/LF, space | 5 | 0 |
| `word ` repeated 1,000 times | 5,000 | 1,000 |

Refresh preserved the composer text and did not submit new agent work. Switching chats read the selected conversation's draft. The installed plugin and four committed chat messages were present after restarting the source desktop. Unsent drafts remain an in-memory cache; the original 48-character draft was explicitly restored after the diagnostic restarts.

The word implementation splits spaces, tabs, CR and LF. Unicode separators were not validated; character counts use .NET string length. This record does not claim Unicode grapheme counting or full Unicode whitespace support.

## Actual image review

A real WPF-rendered desktop capture was attached through the ordinary attachment pipeline and reviewed by `llama.cpp.native.vision` in run `draft-statistics-vision-review-20261004`. The run completed in 3,336 ms active runtime and correctly read `Chars: 24 | Words: 4` and the Refresh label. This is native model/image evidence, separate from the functional count checks. The model's prose about tab positions and draft character normalization is not used as functional proof.

Evidence images in the workspace: `.tmp/draft-statistics-validated.png` (reviewed capture) and `.tmp/draft-statistics-final.png` (final reopened desktop). An earlier PrintWindow image was blank and is not visual evidence.

## Generic fixes supporting the result

- Scaffold inventory decisions survive malformed requests; validation precedes consumption of the creation gate.
- SDK delivery exposes only selected topics. The base topic publishes real panel constructors and a minimal WPF example; the `draft` topic exposes a read-only draft snapshot and preview example. Optional interfaces are not a checklist.
- Scaffold and inventory projections provide normal paths, narrow source/guide pointers, and exact registered build arguments. Null optional build metadata degrades to an omitted build description.
- Identical rejected tool calls receive bounded corrections and stop before becoming an unbounded dispatch loop. Corrected arguments and actual execution failures retain their appropriate retry behavior.
- Duplicate JSON fields are rejected with the offending field identified; validation is not relaxed.
- Plugin review accepts the exact selected Chat owner as well as an exact selected Work owner, while preserving session identity checks.
- Bounded desktop diagnostics inspect/invoke the actual selected panel controls and use the core attachment import pipeline. Invocation confirms click delivery, not arbitrary asynchronous plugin completion.

## Final verification and failure boundary

- Desktop Release build: exit zero, zero warnings and errors.
- Conversation harness: **125 deterministic policy checks**, no live model execution.
- Programming harness: **157 deterministic policy checks**, no live model or tool execution.
- Plugin scaffold suite: **37 checks**, including isolated compilation of published SDK examples.
- Desktop workflow control: **39 checks** using the actual same-user pipe and WPF adapter with deterministic Worker replies; no model execution and no displayed window in that fixture lane.
- Real partial attachment test: a valid image followed by a missing path returned `failed` while retaining the first immutable attachment (`56ae3cc20e5b42d2b4e58af18eacf9f9`). Repeating request `partial-attach-20261004` with identical arguments returned the same receipt, with no second import. The task-owned unsent test selection was discarded by restarting the owned source desktop.

The final desktop remains connected to the saved **Source** named pipe and Source data root; installed product data and Cortex were not replaced. The original draft was restored, and the fresh test chat remains selected with its log and working sidebar visible. No installer, GLR/Laya provider acceptance, remote worker/offload acceptance, or broad stress-test pass is claimed by this phase.
