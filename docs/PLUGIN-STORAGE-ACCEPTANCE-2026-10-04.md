# Persistent plugin acceptance — 2026-10-04

This phase broadens the completed Draft Statistics acceptance with a small plugin
that owns bounded persistent data. The first candidate, Draft Shelf, remains an
unresolved model-generated implementation; the new independent candidate is
Checkpoint Tally. The goal remains open until one fresh installed candidate passes
its actual controls, persistence, errors and restart. Compilation and package
verification are separate evidence. A simpler candidate's pass does not repair or
conceal the separate Draft Shelf failures.

The source desktop uses the saved Source named pipe and data root at
`C:\Users\me\AppData\Local\Pegasus\Cerebral\Source`; installed Cerebral and
Cortex were not replaced. Candidate targets are `Source\Projects\DraftShelf`,
ID `pegasus.draft-shelf`, and `Source\Projects\CheckpointTally`, ID
`pegasus.checkpoint-tally`. Codex has not written or edited their generated
implementations. Failed source attempts have been moved
to exact workspace `.tmp\DraftShelf-attemptN` folders, and their runs remain in
the durable ledger. These are failed evidence, not additional acceptance passes.

## Reusable SDK and harness corrections

- Optional `storage` contract lookup exposes the real `IDesktopPluginEnvironment`
  host shapes, alongside selected `desktop-base` and `draft` topics. Only needed
  interfaces are documented; optional interfaces are not mandatory contributions.
- Optional `DesktopPluginFiles` SDK helpers provide strict UTF-8 bounded reads and
  same-directory atomic writes, directory creation and best-effort temporary-file
  cleanup. Actual oversize and replacement failures preserve the last good file.
  The helper does not grant paths or perform installation.
- Metadata-only entry validation catches an unconstructible plugin before owner
  review. Entry classes must be concrete, public, closed and have a public
  parameterless constructor. The inspection never executes unreviewed code;
  declaring-type traversal is bounded and detects cycles.
- Known command projections retain up to four distinct compiler diagnostics and
  bounded plain admission errors. Confirmed file writes/edits return the new
  SHA-256, so a receipt identity is never substituted for a preimage hash.
- Exact edit rejections distinguish missing from ambiguous matches without
  weakening matching, revision checks or mutation admission. Parent-directory
  build rejection gives bounded real child-project paths before dispatch.
- Four consecutive copies of the same confirmed pre-dispatch diagnostic stop
  further dispatch; actual executed compiler failures retain their repair path.
- The conversation output grammar now embeds bounded exact inline schemas for
  selected tools. The discovery branch excludes those names; root-relative
  `$ref` contracts retain the ordinary discovery lane. Host validation remains
  authoritative. This is a generic formatting correction, not generated code.

## Live results to date

Attempts 1–8 are failures. Attempt 3 compiled, verified and installed but its
actual Save control failed on a missing private directory. Attempt 5 compiled
but did not actually call verification or presentation despite claiming them.
Attempt 8 produced a complete source action with a duplicated `expectedSha256`;
host rejection was correct. Later correction outputs grew past their response
allowance, and no partial write was executed.

Attempt 9 used one SDK-guided initial prompt, with no follow-up prompt or Codex
implementation edit. Run `fresh-draft-shelf-20261004-v9` completed 62 engine steps
in chat `c93919409ce74bd394702a0b9f321097`. It performed actual source writes,
compiler repair, successful Release build, verification
`ff226da0770446d184f359aeb09b6473`, and one accepted presentation
`0c219bae247144b191a733333105abd1` (an earlier malformed presentation was rejected).
Owner review `0dc7bd41b437467799f69a68751e89fb` refreshed and mounted the package.

Actual WPF Save and Reload invocations exposed behavioral defects: Save wrote
43 UTF-8 bytes for `Draft Shelf test — café.\r\nA second line.` but did not update
the display; an empty Save preserved that file rather than storing empty text.
Reload displayed the saved file. The inspected view factory also populated the
current draft rather than reloading saved data on reopen. **Attempt 9 fails
functional acceptance.** Successful button delivery is not a feature pass.

Attempt 10 completed from a fresh source target with a more explicit single
initial design prompt and no implementation edits by Codex. Run
`fresh-draft-shelf-20261004-v10`, chat
`c54dc6c2a5fb4ca593fd5b52d52cde2f`, completed 110 engine steps. Actual Release
build `9bda3e7921e44d8e8825ea5058819df2`, verification
`19dd28ae80d0470eae202ba51d5534bb`, presentation
`8c4eab1fef714467a19bb4ebbef85095`, and owner review
`52fafd8c49aa4f5c90988b2927173ccd` produced the mounted package. Earlier wrong
build configuration and malformed presentation calls were rejected and repaired.

Actual signed-in WPF button tests, filesystem inspection and restart proved:

- Save refreshed the visible saved text immediately. Empty Save wrote zero bytes.
- Exactly 65,536 UTF-8 bytes were accepted. A 65,538-byte Save displayed the size
  error, preserved the previous file/hash and left no temporary file.
- A real `FileShare.None` lock made Save display an I/O error, preserve the
  previous file/hash and leave no temporary file. Reload recovered after unlock.
- Reopening the panel after an owned Source app restart displayed the persisted
  57-byte sample while the composer was empty. The Source data root and chat were
  unchanged. Original user/earlier test drafts were restored explicitly.
- An actual 1264x801 WPF window capture, `.tmp/draft-shelf-validated.png`, was
  attached through the composer. Run `draft-shelf-vision-review-20261004` used
  `llama.cpp.native.vision` 1.0.0 with `source-qwen35-9b`, 7,107 measured input
  tokens and 138 output tokens. It read the saved sample and both controls. This
  is real image-input/visual evidence; the model's unsupported phrase "fully
  functional" is not treated as functional evidence.

**Attempt 10 still fails one requested edge case.** Moving only `draft.txt` out
of an existing private directory and invoking Reload displayed "Could not find
file" instead of the requested empty state. Its final claim to handle missing
files gracefully was false. The original file was restored, its sample reloaded,
and the source was retained at `.tmp/DraftShelf-attempt10`. Inspection also found
a relative-path fallback when the optional environment interface is absent;
the actual Cerebral host implements that interface, so that fallback was not
exercised. No SDK read behavior was weakened to conceal the plugin defect.

Attempt 11 ran with one initial request that explicitly requires catches
for missing file and missing directory, and a clear initialization error when
the environment interface is absent. Run `fresh-draft-shelf-20261004-v11`, chat
`3248782fbb4b4ffcb3682e14caaeae42`. It failed after four consecutive collision
precondition rejections: the model supplied `expectedSha256` but omitted the
explicit replacement policy repeatedly. No fifth dispatch occurred. Its source
is retained at `.tmp/DraftShelf-attempt11`; it is not an acceptance pass.

The generic generation grammar now makes declared defaulted options explicit,
without supplying values or changing the published schema or host admission.
The updated harness passed 137 deterministic checks (PAO receipt
`073445c52a734bf7883933f6ae4572d4`); Worker and Desktop Release builds passed with
zero warnings/errors. A fresh run of the same initial request is now in progress:
`fresh-draft-shelf-20261004-v12`, chat `e99464c27955497aaf0462c0570e13fa`. Its file
write generations have emitted explicit `collision=replace`, but this alone is
not functional acceptance. Codex has not edited generated source. This SDK-guided
test is not a claim that arbitrary unrefined plugin requests succeed reliably.

Attempt 12 emitted the explicit collision choices but failed a repeated no-op
edit after a compiler-reported missing interface member. Its source is retained
at `.tmp/DraftShelf-attempt12`. The additive `DesktopPluginBase` now supplies
empty unused contributions and a guarded host lifecycle. Existing direct
interface implementations remain supported. Its published minimal sidebar
example compiles against the copied SDK; 50 focused scaffold checks passed
(PAO `baf1de2b6afa4f6cb62649317244ba17`).

Attempt 13 used this base. Run `fresh-draft-shelf-20261004-v13`, chat
`f590640deced40fab80de0b80bf9b2a9`, failed after trying to mutate the immutable
draft snapshot and repeating a nonexistent source-path lookup. Its compiler
diagnostics and source remain in the original project/run ledger. This is an
unresolved model implementation/repair failure, not a successful package.

The independent fresh Checkpoint Tally run uses only `desktop-base` and `storage`
and avoids composer binding. Run `fresh-checkpoint-tally-20261004`, chat
`435a8cb84a074634887760348848c7fc`, targets `Source/Projects/CheckpointTally`,
ID `pegasus.checkpoint-tally`. Its first run failed a duplicate `topic` action
before exact schema lookup. Source is retained at `.tmp/CheckpointTally-attempt1`.
The generation fallback was then restricted to already selected contracts;
unselected tools require describe first. Published tool admission stays unchanged.
The updated harness passed 138 deterministic checks (PAO
`2ae87cea728a45dd8a3a54d07f702d0c`), and Source builds passed with zero warnings/errors.

The same fresh initial request was repeated as `fresh-checkpoint-tally-20261004-v2`,
chat `fd17818eaceb450db4f0f8fa978f55ed`. This time the malformed-topic loop did not
occur, but **the package did not pass acceptance**. The model built only the
untouched inert scaffold (`643ce57ea190432287fd09b9a38033ff`), received the correct
failed verification (`ca57550b79d8493bbb196b86b39f11fb`), queued it anyway
(`ab0da4a9693b4656913eefe262699530`) and claimed verification passed. Inspection
confirmed no implemented counter, source write or contract-topic read. The owner
review was declined through `tally-v2-reject-inert-20261004`; no package was
installed or enabled. The declined review leaves the request pending in the
diagnostic response, so no durable canceled-request state is claimed.

The engine's Completed status here is not a successful task or package. This
reveals the next completion/presentation gate deficiency: real verification
failure must prevent a plugin build from being presented or reported complete.
The existing Programming development workflow requires an existing selected
project; fresh creation needs a supported transition into that enforced workflow,
or an equivalent modular proof gate. This phase remains open. Codex has not edited
generated implementations. Draft Shelf failures stay open as separate evidence.

## Verification and coordination boundaries

### Completion gate and retained-lookup follow-up

The v2 false-completion defect was repaired in the shared tool/harness path.
Successful desktop scaffolding introduces `plugin.verify` and `plugin.present`
milestones. The dispatcher and durable tool-result bridge preserve this optional
metadata; the harness requires later successful receipts and rejects a final
response after a later failed attempt. Repeated premature finals now exhaust the
bounded correction window. Generated presentation independently rechecks the
implemented package, constructible entry and source freshness before persisting a
review request. This does not weaken owner review or ordinary path/grant admission.

The same initial prompt continued as fresh v3, v4 and v5 runs. v3 stopped on an
incorrect model claim that inventory required a root. v4 repeated inventory and
absent-root lookups until explicitly canceled through the owner interface. v5's
new retained-lookup cache bounded that repetition to thirteen engine steps, but
did not produce a package. None of those runs created source. Exact successful
inventory/contract queries are now reused while retained; changed topics,
mutation or omission by compaction permit a new lookup.

v6 (`fresh-checkpoint-tally-20261004-v6`, chat
`967174c504a64a7ebb49a4c713382821`) created counter source and attempted real
compiler repairs, then failed at ninety-four steps with a model apply-template
HTTP 400. It never reached a successful build, verification or presentation.
Inspection found the dispatcher dropped milestone metadata and catalog selection
could leave consecutive unanswered assistant actions in prepared context. Both
generic defects were corrected. The HTTP 400 cause is not proven by that
observation alone. Task-owned v6 source was preserved unmodified at
`.tmp/CheckpointTally-attempt6` (move `f8be94d0c5a4428b8ed91c5f69c8b894`).

The updated Release desktop and Worker builds have zero warnings/errors.
Harness checks passed **152 deterministic policy checks**
(`dbf59ef20fa943eba07aac7dd590bd7c`). Scaffold/package checks passed **54 isolated
checks with real generated builds**, now routing scaffold through the actual
dispatcher (`82be21666c4c42dfbb25bfbd8fb90f0a`). Interface admission passed **41
SQLite/filesystem checks** with an inert package and no application launch
(`fa495b503dfe4ac9b2a80ad428ce1acc`); host bridge passed **48 deterministic/SQLite
checks** (`98e49bf9ba0e488190324c8063d48ba3`). These checks do not establish live
autonomous plugin creation or controls/persistence acceptance.

Fresh v7 used the same initial prompt, chat
`88c2b685c69e47cc8e2f0f181f04db94`, run
`fresh-checkpoint-tally-20261004-v7`. The real runtime has retained both
completion milestones with receipt cutoff two. The run was explicitly stopped
through `tally-v7-stop-repair-loop-20261004` and confirmed `Cancelled` at 161 engine
steps after source/compiler repair drifted into repeated failed build attempts.
Its source and chat remain available; it has no successful verification,
presentation, installation or runtime acceptance. No generated implementation was
edited by Codex.

Fresh v8 (`fresh-checkpoint-tally-20261004-v8`, chat
`f08e24e1010049f9a501d95ca2e45883`) used the unchanged initial prompt with the
new measured text reasoning adapter and an admitted 1,024-token reservation.
Live prepared metadata confirmed adapter `llama.cpp.prepared.reasoning.text`,
49,152 effective context, 3,072 visible allocation and a 4,096 combined generation
cap. It generated source and reduced initial compiler failures, then repeated
the same string-to-Brush error and unchanged source lookups. Before owner stop
took effect, it repaired that error, completed a zero-warning/error Release
build, called plugin.verify successfully, and called plugin.present exactly once
with the built manifest. Presentation request was `d70961fcd54a4fc18e0f7fb1b97527ee`.
Owner stop
`tally-v8-stop-repair-loop-20261004` (`bc6a121730c94834b12a9ece99bac1d6`) reached
durable `Cancelled` at 129 engine steps. The final receipts corrected the earlier
intermediate observation of no successful build. The owner interface installed
and captured the plugin (`4b6dc64f0eec46b5b043ddc091320c47`). Actual native Increment
invocation (`e2185495ddb340059064418aba9fe026`) left the visible count at zero,
confirmed by subsequent control inspection (`83ea281fbf624ac1a2300ac222ad5fde`).
The generated callbacks change backing fields without refreshing their view.
This is a real control failure, so persistent-plugin acceptance remains open.
Source and chat remain available; Codex did not edit the generated implementation.
Prepared-reasoning native conformance is separately
documented in `PREPARED-REASONING-PLAN.md` and is not a plugin acceptance pass.

The unmodified v8 source was subsequently moved to the task-owned
`.tmp/CheckpointTally-attempt8` archive (`300539f642a74a8180023507272dcd28`).
The installed candidate and its data remain available. Generic SDK guidance now
states that theme text names are resource keys, inherited base initialization
already supplies the environment, and callbacks must update their actual view
controls. It does not provide the counter implementation. The updated scaffold
lane passed 54 isolated checks with actual fixture compilation
(`45b16427267d44609b8c184e6b4959c3`); the Source Worker Release build passed with
zero warnings/errors (`e043fb7b04c845b0ba26e8f3116dfd35`). No v9 acceptance is claimed.

Native transcript diagnostics now count actual rendered cards and expose at
most 40 event IDs without message text. They are separate from the existing
latest-page `transcriptItems` field. The Desktop Release build passed with zero
warnings/errors (`57528bf4bfc247648b05612cbbf7a309`), followed by 158 deterministic
WPF/adapter checks (`e12d660b0e1642c5923472d4d11d8039`). The new fixture checks a
777-event cancelled run, bounded pinned reopen, exact-once original rendering,
and a 45-card corpus with a 40-ID diagnostic cap. It does not alter the existing
oldest-raw-event eviction beyond 800 cached events.

The actual Source desktop was restarted and the three known unsent drafts were
restored. Reopening and refreshing v8 then reported `nativeChatVisible=true`,
`transcriptItems=0` for the latest 200-event activity page, but
`displayedTranscriptItems=1` with original event
`bcd81d880fa44edda6e781119ae2b80f` (`90626684fc894cc48b61cc8d4b4ae0fa`). An actual
window capture also showed the original prompt above the activity section.
This corrects the earlier empty-transcript diagnosis; the counter's failed
Increment display and full persistent-plugin acceptance remain unresolved.

## October 5: plain-language request and SDK research

The user clarified that an end user should not need to name frameworks or SDK
types. Fresh v9, chat `5b5c89c9d36647e1b0ac896d292e62ed`, run
`fresh-checkpoint-tally-20261005-natural-v9`, therefore used a plain feature
request with no project path, public type names, or build command. Cerebral
inventoried source, scaffolded, repaired compiler errors and presented package
`checkpoint-tally` (review `7ac6069684584defbc56a2208553b293`). Actual owner
installation succeeded (`84a1c2c6146a4775a51fd3f8f01d7eb6`), but first-use
inspection showed a missing-data-file error. Increment did nothing
(`a786bad6d0b6433fbd7c5ca2796221ac`). The generated source treats missing files
as actual errors, leaves buttons ineffective, and retains the separate
unbound-control defect. Its run failed at 128 steps after four verification
rejections against a non-project directory. Source remains unmodified in
`.tmp/CheckpointTally-natural-attempt9` (`846a9d6302d64773a8fa9a1acfaef288`).

Generic SDK topic discovery now maps remembered values/settings to `storage`,
and base/storage guidance distinguishes inherited plugin Environment access
from operating-system APIs or direct-interface initialization. Verification
rejects a component/output root with an exact admitted ancestor project root
when proven; it never substitutes the caller's root or weakens verification.
The tool tests Release build passed with zero warnings/errors
(`562b1caf121b426eaf2203adc60eb555`); 56 isolated checks with actual fixture
compilation passed (`86594714acaa4ef58f9b17a619db1289`). Source Worker Release
also passed with zero warnings/errors (`499d8efc5f9a47aea9a57a2371ba1744`).

Fresh v10 uses the identical plain request, chat
`117815917545491bb466d8574c2f731c`, run
`fresh-checkpoint-tally-20261005-natural-v10`. Its retained tool results confirm
the new base guidance and a storage-contract read before implementation.
It was explicitly stopped and reached Cancelled at 173 steps and revision 694.
No successful build, verification or presentation occurred. Its unedited source
is retained at .tmp/CheckpointTally-natural-attempt10. The audit found ample
measured headroom and no completed length-limited generations; increasing the
reasoning reserve is an experiment, not a proven fix for that failure.
User/test drafts were restored after restarting the owned Source app.

The updated installed Cortex route independently passed a harmless registered
version command with compact receipt `a70e31a674de4cb285f32fd575a56440`, and
ordinary-user `job_log` retrieved its exact `10.0.401` stdout
(`b14198eecb2444a9802b4444a0db5ed5`). No Cerebral installer was built or installed.

The real failed effects also exposed diagnostic loss when a large provider JSON
payload was shortened for durable storage before projection. The shared bridge
now extracts the bounded failure correction before shortening, and the model
projection preserves its distinct lines even when remaining payload JSON is
incomplete. The focused updated checks passed **153 deterministic harness checks**
(`0e6b1ea3948944599e15afd505132f7d`) and **50 deterministic host bridge checks**
(`13d836b0169e4769825e80a84bbeb362`). The bridge's large failed-compiler fixture uses
a fake dispatcher; it is not a live provider/model or autonomous plugin pass.

Release builds completed with zero warnings/errors after stopping the owned
source Worker to release its loaded files. Conversation checks: **135
deterministic policy checks**, including schema specialization and reference
fallback. Scaffold checks: **47 isolated checks** with actual generated-project
builds and filesystem failures. The broader tool process exited zero; its PAO
stdout was bounded/truncated, and symlink creation was explicitly skipped.
The desktop diagnostic now marks text clipped at 2,048 characters as partial.
Its 40 checks exercised the same-user pipe and WPF with deterministic Worker
replies; those checks are not a live model or end-to-end pass. The large UTF-8
boundary test used a file-backed client of the same admitted Source control pipe
after PAO rejected the large CLI argument; that rejection is transport evidence,
not a plugin failure or a successful boundary check.

The existing Pegasus Cortex task performed a read-only failure-contract review.
It confirmed invalid help examples, missing explicit execution disposition,
overly verbose generic agent failure output, and missing installer diagnostics.
Post-write hashes already exist in Cortex. No Cortex code or live services were
changed by that review. Recommended corrections remain proposals; uncertain
effects must never be replayed merely because a receipt says failed.

The follow-up read-only Cortex trace found the registered per-argument maximum
is 16,384 UTF-8 bytes; the synthetic text alone exceeded it at 65,538 bytes, before
its JSON wrapper. Validation occurred before process launch, so the failed job
owns a receipt but no process log. The active local user-execution route also
advertises `job_log` without implementing it in `AgentOpsEngine.Job`, producing
another `invalid` response even for admitted requests. These findings came from
the Cortex task's source/live-route trace; no Cortex fix was installed here.
Original run receipt `b729d4f7fbaf43a5831d78bee1e962f4`; failed log receipt
`c0c7195c2a5d4cd3a31e7d824772cfe5`. The original large JSON value was argv index 5;
65,538 counts its synthetic draft text alone, not the entire serialized argument.

## October 5 compiler capture, long-chat recovery and natural v11

The read-only v10 audit found that an incorrect model edit changed net10.0-windows
to net8.0-windows while retaining the copied net10 SDK. Its warning flood then
filled the old 16,384-character stdout prefix and discarded final compiler errors.
Native ManagedProcess capture now retains a bounded prefix and rolling tail, drains
both streams, and preserves exit status. Process JSON reduction also retains both
ends. The focused real fixture-process/dispatcher check passed
(2014b6952c614e699bf65c888576ceb7), including exact Unicode/newlines on short output
and final stdout/stderr failure diagnostics after 100,000-character floods.
The scaffold guide now explains mounted-control identity and shows an Update
handler capturing its actual TextBlock. It also states that Dispose cleans up
resources rather than saving stale or failed state. Compaction guidance distinguishes
an applied edit from a repair verified by a successful build; host receipt outcomes
remain authoritative. This guidance does not prove model summary fidelity.

The native transcript cache now retains up to 40 actual transcript cards alongside
the existing 800-event raw cache, deduplicating by canonical event ID. A cold
reopen retrieves the current turn's exact original event with one forward limit-1
read at its atomic admission boundary and pinned snapshot. Conversation, turn,
sequence, actor, visibility and accepted content are validated; it never constructs
a user card from submission text or changes raw page cursors. Settled refreshes
reuse the original. Combined native WPF/adapter checks passed 333 assertions
(2d13028a81e84f9b8b1c0b100e135329); client adapter checks passed 84 deterministic
assertions (44f5f0107887499e9a55360e6d3b7c13). These delegate-based checks are not live
model evidence. Real Source restart/reopen separately retained the v10 original
event f2d31a5da5e24f9d8adcd3628e07eaa7 across its 1,041-event conversation
(bda6b7a734da4fabb0b6524db75c7523). Actual capture c2974dd4ff874397b25cb16ceeee446d
visually showed that request above its activity box.

Natural v11 used the identical plain-language initial request with reasoning
reserve 4,096. Chat 35c73dd8864043368d43e02eb2541139/run
fresh-checkpoint-tally-20261005-natural-v11 completed at 112 steps/revision 447.
It repaired an initial real build failure, built successfully
(bdc2ff5447e0456785c1c31ceb0ef293), verified
(b857966cabb9476aaeba2a1d02f11e00), and presented exactly once
(cb203cc2882043d2955b2b9875d7dc4d). Owner review installed and captured it
(212f7f0fde3244c588cb572c615d7525). Actual Increment invocation
8f9079da0b4a4577bf84180fb6b2d53d wrote 1 to the private file, but the mounted
panel remained Count: 0 (fd4c31bd734749bb9d7c386ca8f29e3d). Its factory creates a
detached view when refreshing; source inspection also found unsafe direct writes
and error-state replacement. It therefore fails functional acceptance. Its
generated implementation remains unedited and is archived at
.tmp/CheckpointTally-natural-attempt11 (d98b60fafe85448081e50a01542812af).

Updated Tools scaffold checks passed 56 isolated assertions with real fixture
compilation (835dabeb8e28426db4df93d37930023f). Worker/test Release build passed
with zero warnings/errors (9b2db2cac9bb4f458a3c5c6a4032bbfb). Natural v12 uses the
same plain initial request, chat 298e8a11c5c6406489d32904c8ae2dd7, run
fresh-checkpoint-tally-20261005-natural-v12, accepted send
e8a65971018a4acbae9fecdfe0476470. It completed at 146 steps/revision 583,
built successfully (55f600dea6874cf3864440391abfb5d0), verified
(a791ad121cf04631ac584758a9d10182), and presented exactly once
(ea74a0ebe7d9481cb0978cde972c8cd1). Owner review installed the package
(aa91f36942f743e48005921b2b01b74b). Actual Increment invocation
4a9faa790ecf448aaa5d31ce69279d99 displayed 1 but reported a missing private
data directory; checkpoint-tally.dat was absent. The visible count changed
despite the failed save, violating the requested last-good-state behavior.
The generated source remains unedited. This is a functional acceptance failure.
The inspector reads the already mounted selected panel and does not create a
replacement view; the cause of the later reset to zero has not been established.

Separate actual image acceptance used capture f5a310059e364eccb45b46bd0f4163fe,
attachment 0cb0e034d73044b59f12b21a18c60ee8, chat
c4b738f9e836454192029f8efd73b821 and run tally-v12-vision-review-20261005.
It completed at four steps/revision 15. The local llama.cpp.native.vision
adapter measured 4,814 input tokens, reserved 3,072 response tokens without
clamping, and generated 264 tokens with finish=stop. The model identified
Checkpoint Tally, displayed count 1, all three buttons, and the visible save
error. This proves that image-input path, not the plugin's claimed persistence.
Lead text reasoning was temporarily off for the image request and was restored
to on with a 4,096-token reserve at revision 47 (ad4ca057a3b5485b9239e5976b807f2e).
The three preserved user/test drafts were restored unsent after the Source restart.

The agent-facing interface.status tool reads one exact requestId using the
host-bound conversation/profile and current local-lead grants. It returns status,
kind, retained result/error, and an optional immutable capture receipt; owner
claim tokens and unrelated process output are omitted. Pending/claimed await
presentation; completed confirms the reported presentation; failed retains the
actual presentation error. Successful retrieval is distinct from successful
presentation. Native workflow receipts need no legacy TaskSession row.

Worker/test Release build 326d87df7f094cff8a54917757d7ed00 and Orchestrator Release
build 024acc24b69147769ce5aded2d6d9600 passed with zero warnings/errors. The focused
interface suite passed 50 checks (76a928c17de641478c56508d2d409b8f), using real
SQLite/filesystem fixtures, without application launch or model inference.
Fixtures cover receipt states, capture coordinates, current grant revocation,
malformed IDs and rejection of other profiles/conversations. Separate actual
Source run v12-presentation-status-tool-20261005 completed at eight steps/revision
31. Its interface.status effect 86b47081000945a3a45c4ee5356fbe6f read the actual v12
owner receipt and capture. The model distinguished installation from unverified
persistence. This was a receipt-tool integration probe, not a repair/refinement
of the generated plugin implementation. Source was rebuilt/restarted and the
three preserved drafts restored unsent.

Next is a narrow model-facing control-test bridge bound to the exact owner-approved
installed package generation, reusing mounted-view diagnostics. Keep the broad
desktop-control CLI owner-only and avoid parsing package identity from prose.
Functional failures must enter the repair workflow. Delivered clicks and screenshots
do not establish persistence, restart, corrupt-data, failed-save or limit behavior.

No installer, GLR/Laya routing, remote offload or universal plugin reliability
pass is claimed by this phase.

The installed-plugin control bridge is now implemented and live verified for this
Source path. A completed presentation may include schema-1 InterfacePluginReceipt
(Id, Version, immutable Generation, ManifestPath, actual sidebar Mounts, and
ControlTestsAllowed). Only explicit owner review sets control testing permission;
legacy receipts grant none. Worker admission validates source/installed identity,
catalog active generation, closed bounded mount coordinates, and reparse safety.
Identical terminal receipt retries compare values before filesystem access.

plugin.controls accepts presentationId, operation inspect/invoke, exact mountId,
and buttonName only for invoke. Host EffectId is the persistent control receipt ID.
Both accepted and current local-lead grants, conversation ownership and owner
opt-in are checked. The signed-in desktop claims a new live request once, verifies
the catalog and actually loaded immutable package immediately around invocation,
and returns bounded before/after text/buttons. The broad desktop-control CLI and
claim/complete commands remain owner-only, including for administration agents.
Pending expiry/cancellation prevents delivery; interrupted claimed effects remain
Unknown and never replay. A late exact observation can resolve the retained effect.
The optional IToolRecoveryExtension seam inspects that same effect without dispatch.

Release Orchestrator d38ced9cbb9645f4a561dff9ae468145, Worker
9bad72d169f6473a9474511bebb7556b, and repaired Worker tests
785ec156e8614f07930c75a377e0686e compiled with zero warnings/errors.
Interface fixtures passed 95 checks (75d94cc3c1a84e70b4cf28b51e8ba5d0); control
fixtures passed 62 (68c4185dbed44c5f91607569f84483f8). These use real SQLite and
filesystem metadata, without native plugin load/click. Two symlink fixtures were
explicitly skipped because ordinary-user creation failed. Initial failures were
test fixture grant/expected-exception omissions, corrected without relaxing policy.

Actual Source chat 298e8a11c5c6406489d32904c8ae2dd7 retained the integration tests.
Cerebral queued presentation 666108c06aa345488ed71fa1cc728f08; explicit owner review
installed generation 1.0.0-7fde079b099b44828d280c95baa1f072 and granted testing.
Actual run v12-mounted-controls-integration-20261005 produced exactly two durable
controls: inspect e14f7a21e17843ebb4ae90c82ccf73c7 and one Increment invocation
d35e6ae5a1ee4193a038c4aedf3ce26a. The model received the actual change 0 to 1 and
the visible missing-private-directory save error. Direct file stat still found
checkpoint-tally.dat absent (cd4db46c36f543c4b54397575bbd8b13). This verifies the
control feedback path while preserving the generated plugin's functional failure.

A second owner review 28183fa539154875859687ecb31fd4d8 installed generation
1.0.0-9680770665b74b1baab9bfc58d9992dc. Actual model run
v12-control-stale-generation-integration-20261005 attempted the old receipt once.
Control d72b9ad2b18445f0a400ebb045f7b850 was rejected before observation/click, and
the current mounted panel remained zero with no error. Exact read-only SQLite
inspection confirmed one rejected effect, not a model-prose-only conclusion.

Source app 64fa87956c0740f8b293048ccc382c18 runs as PID 34044, started
2026-10-05T21:42:25.0443241Z. The first read-only startup probe timed out during
loading; later identity/connection checks succeeded. Three original drafts were
restored unsent. No generated plugin implementation, installer, installed service,
Cortex security state, GLR routing, or remote worker was changed.

The goal remains open: actual control failures must enter an automatic post-owner
approval continuation/repair path, followed by a fresh one-ordinary-prompt creation
acceptance. Persistence across restart, corrupt data, failed save and count limit
still need actual verification; current delivered-click receipts do not establish
them. The closed ProgrammingAgentHarness tool selection has not yet been extended
to include interface.status/plugin.controls; live tests used the main conversation
harness. This is a verified feedback bridge, not a full autonomous plugin pass.


## 2026-10-05 native activity follow and post-review continuation checkpoint

The native activity box was recreated on every render. Its new zero scroll offset
was compared with the prior nonzero offset and mistaken for user review, so active
commands stayed at the top. Pixel scrolling now restores the explicit follow or
review choice after layout. Real wheel/key/click/text selection supersedes a queued
restore; clicking outside resumes activity follow without moving composer focus.
Rapid renders preserve pending review offsets. The outer transcript preserves its
position through temporary extent clamping and retains an end-scroll request until
a hidden/unarranged chat obtains a real viewport. Text-free owner diagnostics expose
both outer and activity offsets; they are not added to the model's context.

Release Orchestrator build 398949beb8e6431eab927d6df8ccd11f succeeded with zero
warnings/errors. Check 920010fa5ef444ed9a14bdac5fb41d24 passed 446 native chat,
11 connection and 6 navigation checks (463 deterministic WPF/adapter checks,
no inference or network). Fixtures exercise real WPF controls/layout with simulated
input and service delegates; they are not physical interaction or provider evidence.

In the running Source app, actual model run fresh-milestone-counter-natural-v2-20261005
in chat c691b398fd0043979f643df65a759be4 appended hundreds of activity entries.
The activity offset progressed from 1705/1705 to 5707/5707, 10579/10579 and
12841/12841 pixels while followingLatest remained true. Actual captures showed
the newest command/service rows at the bottom during generation. The outer
transcript also remained at its end. Retained capture: .tmp/activity-follow-live.png.
This is live local UI/layout/model activity evidence; manual-review input coverage
is provided by the focused WPF fixtures above.

The earlier ordinary-prompt run fresh-milestone-counter-natural-v1-20261005 reused
Checkpoint Tally, built, verified and presented it without editing its implementation.
Owner review 470f85ad16da4bac96dafeb0c96d3bfa installed generation
1.0.0-7102c561ebd447b88859569ac19b218e and admitted automatic control-test run
plugin-tests-470f85ad16da4bac96dafeb0c96d3bfa. Actual Increment controls changed the
visible count to 1 then 2 despite a missing-private-directory save error. This is a
verified generated-plugin persistence failure, not a functional acceptance pass.

That automatic test stopped at an interrupted second compaction. Retained source
coordinates were consistent with fixed-boundary checkpoint admission conflict;
the exact original thrown exception was not recorded, so that cause remains an
inference. The engine now admits same-boundary refinement only for the same run,
a strictly newer context revision, equal exclusion revision and the exact prior
checkpoint revision covered in its sources. It retains immutable prior effect
receipts. A confirmed result whose checkpoint fails admission becomes a durable
bounded Failed result, preserving the authoritative checkpoint and avoiding replay.
Focused test ebc2170d0f014c1d84b6cf78e21ff22f passed 63 real SQLite store and
32 deterministic-handler/SQLite runtime assertions. Full foundation check
eeccca8de64b43d49e36f9633654b57c exited zero; its output was truncated, so no omitted
printed counts are claimed. Worker build 82b64ee4982b4ee3b1caa489e72d1350 succeeded.

Exact interrupted effect 461bbda6314a46f8a6de6cbdc84d5a56 was reconciled once via
plugin-tests-exact-compact-reconcile-20261005. The adapter could not recover its
interrupted generation; it marked the effect Failed without replay. The original
plugin test is now Failed, visible in its chat. A fresh ordinary-prompt acceptance
under the repaired generic engine is running and has written new Milestone Counter
source; actual compiler repair and persistence verification remain pending.

Source app aid 2fd4ba57773542b0956233c721cdec8e runs as PID 42612, started
2026-10-05T23:10:29.3295660Z, build receipt 33dab47013c24f76a154c547e482df47.
The three original unsent drafts were restored. Source chats/data were preserved.
No Codex edits to generated plugin implementation, installer rebuild, installed
service replacement, Cortex security change, GLR routing or remote-worker change
occurred. The broader autonomous persistence acceptance goal remains open.


## 2026-10-05 activity command display and GB10 offload checkpoint

- Native activity formatting and resize/follow checks compiled in Release with no warnings/errors (build receipt a684128e3f454e8585552411f2b5b389). The focused WPF/adapter lane passed 561 deterministic checks (receipt 32a7daf648654b9f9d5738cc38bd1c5a); these use real WPF controls with fixture events and are not remote inference evidence.
- In the live Source conversation c691b398fd0043979f643df65a759be4, owner activity.detail opened result da01970523494a6298c3bf8d1640c9d4. Visual inspection showed the actual registered dotnet build arguments, working directory, timeout, failed state and decoded compiler output. Capture: C:\Users\me\AppData\Local\Temp\Pegasus-Cerebral\DesktopControl\desktop-554b07bdda474732929ae86cee8a8485.png.
- The quiet composer.drafts.restore owner operation restored the three preserved unsent drafts in one call, without visibly cycling through conversations. Its first call timed out during startup; the later bounded retry completed and reported restored=3. Draft restoration does not establish durable draft autosave across exit.
- Source application generation 53659bae003942b1ac7e2be1ed5f472a started PID39668 at 2026-10-05T23:42:14.3098418Z. A local llama process subsequently started. The user reiterated offload because the5080 is in use.
- The existing owner resources.local.pause command closed local GPU admission and unloaded source-qwen35-9b. Status reached paused with no waiting local work (receipt cdea4a07c6904959822fcd7c8fe7438d); exact llama PID45932 was then confirmed exited (receipt 34a7f3ca93494a0fbdee10907716f048). Later owner status still reported paused/unloaded.
- SMA is handling the authorized GB10 Qwen3.5 9B/runtime update. It reports the active GB10 Ethernet link is negotiated at10Mb/s and the bounded verified model download remains in progress. No new remote Qwen generation/default claim is made.
- Live read-only local registration inspection found installed Cerebral has only a scoped GB10 peer token, while Source has no worker registration. Source and installed coordinator InstallationIds differ. Owner model administration and local-tools/remote-inference routing require proper remote assignment, not a copied or spoofed coordinator identity.
- Coordinator model-management/default-placement, explicit owner/peer client routes, native prepared remote generation/compaction, and sticky local GPU pause are being implemented and remain unbuilt/unverified at this checkpoint.
- The fresh ordinary-prompt Milestone Counter v2 acceptance remains Failed: the real model created and edited its source but did not finish compiler repair, then exhausted the retained-read guard. No new plugin presentation or complete autonomous acceptance pass is claimed. Generated plugin implementation was not edited by Codex.
