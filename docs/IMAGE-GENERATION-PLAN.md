# Local image generation plan

Status: **draft and deferred**. Research checked against official publisher/runtime sources on 2026-10-07. This is a candidate plan for architecture review alongside [the dynamic engine integration plan](DYNAMIC-ENGINE-INTEGRATION-PLAN.md), not a commitment to implement the shared framework. No image runtime was implemented or accepted. No model downloads, dependency installation, inference, lifecycle, installer, or deployment work was performed.

## Direction and resource tiers

Image generation should be the first optional heavy-work provider on published **engine-neutral host contracts**. Cerebral has a stable host skeleton, feature plugins, and a replaceable engine plugin controlling interaction, context, workflows, harnesses, and queues. A third-party engine should reuse the same image feature/provider plugin.

The stable host enforces authorization, worker/device identity, content access, resource ownership, bounded persistence, and truthful receipts. The selected engine supplies scheduling and workflow policy through those contracts. Image and agent jobs use common admission, priority, cancellation, dependencies, and resource arbitration; an image plugin cannot run a competing GPU queue. Basic chat, file access, and build work must remain usable without the image plugin.

Start Windows x64 evaluation with **SDXL-Lightning 4-step composed with SDXL 1.0 base** for the 8 GB candidate. Evaluate **FLUX.2 [klein] 4B distilled** as the preferred 16 GB candidate for generation and editing. Select defaults after complete-pipeline benchmarks and recovery tests.

| Owner tier | Intended normal text policy | Image policy to validate |
| --- | --- | --- |
| 8 GB VRAM: bare minimum | One GPU text model shared across agent contexts, one inference slot. Leia/Laya auditing on CPU; AI dictation stays on its CPU runtime. | Exclusive GPU lease; release text before loading images. Batch one. Test Lightning at 1024 px with component offload if needed; offer an explicitly named lower-resolution fallback if the target does not fit. |
| At least 12 GB: ideal target | Prefer GPU auditor execution when supported and measured headroom permits; CPU fallback under pressure. | Lightning baseline, possibly less offload. An approximately 13 GB publisher estimate does not establish Klein compatibility at this tier. |
| At least 16 GB: recommended | Prefer GPU auditor execution when runtime/headroom permit alongside text/context; CPU fallback under pressure. | Evaluate Klein 4B and Lightning. Begin with exclusive image leases and no concurrent image/auditor GPU inference. Later concurrency needs independent admission evidence. |

Around **4 GiB of Cerebral plus local-worker system RAM is a soft efficiency target**, not a hard cap or VRAM limit. Count owned model/plugin processes too; report idle, loading, context, and CPU-offload peaks separately. Useful allocations may exceed the target. Avoid duplicate resident pipelines and unnecessary idle memory.

The coordinating task reports current development Source mode with all five profiles routed to the paired GB10 worker. Those settings do not prove local 8/12/16 GB behavior. Each benchmark must bind an explicit selected worker/device and preserve prior settings. Auditor integration remains unconnected; the placements above are intended policy, not verified auditor execution.

## Candidates and corrections to the proposed sample

| Candidate | Verified publisher contract | Recommendation |
| --- | --- | --- |
| SDXL-Lightning | Repository distinguishes all-in-one ComfyUI, Diffusers UNet-only, and LoRA files. Publisher Diffusers recipe loads the Lightning UNet into SDXL base. Four-step uses FP16, Euler with trailing timesteps, four inference steps, guidance 0; checkpoint and step count must match. | First 8 GB candidate. Prefer the explicit UNet composition before LoRA variants; measure the full pipeline. [Official card](https://huggingface.co/ByteDance/SDXL-Lightning) |
| FLUX.2 [klein] 4B distilled | Card example uses BF16, Flux2KleinPipeline, 1024×1024, four steps, guidance 1.0, and model CPU offload. Generation and reference editing are supported. | Preferred 16 GB candidate; compare complete-cycle time and quality with Lightning. [Official card](https://huggingface.co/black-forest-labs/FLUX.2-klein-4B) |
| SDXL-Turbo | Separate complete pipeline; publisher recommends 512×512, one to four steps, guidance 0, and no negative-prompt effect. | Optional quick draft preset after licensing review. Its settings and license are distinct from Lightning. [Official card](https://huggingface.co/stabilityai/sdxl-turbo) |
| FLUX.1 [schnell] | 12B transformer, Apache 2.0; example uses four steps, guidance 0, sequence length 256, and CPU offload. | Optional larger-tier comparison, possibly quantized/offloaded; no guaranteed all-resident 16 GB fit. [Official card](https://huggingface.co/black-forest-labs/FLUX.1-schnell) |
| FLUX.1 [dev] | 12B transformer; example uses BF16, CPU offload, guidance 3.5, 50 steps, sequence length 512. | Optional quality research lane. FP8/GGUF Q8 needs separate provenance, runtime, quality, and license acceptance; exclude from the general commercial default under standard terms. [Official card](https://huggingface.co/black-forest-labs/FLUX.1-dev) |

The pasted `from_pretrained("ByteDance/SDXL-Lightning")` snippet is not a sufficient verified assembly recipe. Use the publisher's SDXL base plus Lightning UNet composition and matching scheduler; pin tokenizer, encoder, VAE, and configuration assets. **1024×1024 in under five seconds on an arbitrary 8 GB card is unverified.** Text release, cold load, offload transfers, inference, decoding, persistence, and text restoration all affect visible time.

Klein's complete Diffusers assembly includes a Qwen3 encoder/tokenizer, flow-matching scheduler, image transformer, and Flux2 autoencoder. The 4B label is not the complete pipeline footprint. [Publisher model index](https://huggingface.co/black-forest-labs/FLUX.2-klein-4B/blob/main/model_index.json) Its card estimates approximately 13 GB VRAM; the current official inference README says approximately 8 GB. Neither provides a reproducible full Windows configuration here. Treat these as configuration-dependent publisher estimates and resolve the discrepancy through measurement. [Official inference repository](https://github.com/black-forest-labs/flux2) Neither establishes a local fit or sub-second guarantee.

For Dev, 12 billion transformer parameters at one byte each imply roughly 11.2 GiB before quantization metadata, encoders, VAE, activations, display use, and workspace. This is an arithmetic estimate, not measured VRAM. A quoted 11–13 GB FP8/Q8 result cannot substitute for complete-pipeline evidence.

## Runtime, optimization, and licensing

Use a private local image process controlled by a typed adapter. First prototype: pinned stable PyTorch/Diffusers stack on Windows x64 and a supported NVIDIA CUDA GPU. Validate the exact Python/wheel/CUDA/driver/device combination; capacity alone does not prove compatibility. [Official PyTorch Windows guidance](https://docs.pytorch.org/get-started/locally/) AMD, Intel, CPU image generation, and paired-worker platforms are separate admission lanes until verified.

Start Lightning in FP16 and Klein in BF16 where supported; verify dtype support and finite decoded outputs. Storage format, quantization, and arithmetic kernel are separate choices. FP8 or INT8 is not a general switch guaranteeing speed or quality.

Diffusers enables SDPA by default on PyTorch 2 or later. [Official attention/precision guidance](https://huggingface.co/docs/diffusers/main/en/optimization/fp16) **Do not combine attention slicing with SDPA or xFormers**: Diffusers warns of serious slowdowns. Make xFormers optional with a tested Windows wheel combination. Attention slicing is only a measured fallback without efficient attention. [Pipeline API](https://huggingface.co/docs/diffusers/main/en/api/pipelines/overview)

Compare coherent resident placement and model CPU offload first. Sequential offload is a slower compatibility option. Do not move an offloaded pipeline wholesale to CUDA. VAE tiling reduces decode peaks but can change local tone; VAE slicing mainly helps multiple-image batches. Applicability must be checked per pipeline. [Official memory guide](https://huggingface.co/docs/diffusers/main/en/optimization/memory)

The proposed `madebyollin/sdxl-vae-fp16-fix` is a third-party derivative labeled MIT by its publisher. It addresses FP16 NaNs with slight output differences. Treat it as an optional benchmark variant; retain revision/notices/upstream provenance and verify compatibility and finite output. [VAE publisher card](https://huggingface.co/madebyollin/sdxl-vae-fp16-fix)

Add quantization after the baseline. Diffusers supports multiple component-specific backends. [Quantization overview](https://huggingface.co/docs/diffusers/main/en/quantization/overview) GGUF loading targets model classes before pipeline composition; weights are dynamically dequantized to the selected compute dtype. It does not prove that every component is Q8 or that peaks equal file size. Leave its remote optimized-kernel trust/download route disabled by default. [GGUF guide](https://huggingface.co/docs/diffusers/main/en/quantization/gguf) Bitsandbytes publishes Windows x64 CUDA builds, but exact hardware/wheels and image quality still require acceptance. [Platform matrix](https://huggingface.co/docs/bitsandbytes/main/en/installation)

| License lane | Commercial use and redistribution implications |
| --- | --- |
| SDXL base plus Lightning | CreativeML Open RAIL++-M grants allow commercial use subject to restrictions. Redistribution needs license/notices, modification notices where applicable, and enforceable downstream use restrictions. It is not an unrestricted Apache/MIT model bundle. [Lightning license](https://huggingface.co/ByteDance/SDXL-Lightning/blob/main/LICENSE.md), [base license](https://huggingface.co/stabilityai/stable-diffusion-xl-base-1.0/blob/main/LICENSE.md) |
| Klein 4B and Schnell | Apache 2.0 permits commercial use/redistribution with its license/notice and modification conditions. Audit additional encoder/tokenizer/VAE assets. Do not silently substitute Klein 9B or Base variants. [Apache terms](https://www.apache.org/licenses/LICENSE-2.0), [publisher license table](https://github.com/black-forest-labs/flux2) |
| Dev and quantized derivatives | Standard license restricts model operations/derivatives to defined non-commercial uses. Commercial output permission does not grant commercial runtime rights. Distribution/attribution, filtering or review, and applicable disclosure obligations remain. Commercial model operation needs an appropriate publisher license; quantization does not remove restrictions. [Publisher license](https://github.com/black-forest-labs/flux/blob/main/model_licenses/LICENSE-FLUX1-dev) |
| Turbo | Repository carries non-commercial community metadata and links commercial licensing. Stability currently includes Turbo in its Community program below its revenue threshold, with enterprise terms separately. Capture the exact applicable agreement during admission; SDXL base terms cannot be assumed. [Stability licensing](https://stability.ai/license) |

Keep baseline dependencies to private Python, PyTorch, Diffusers, Transformers, Accelerate when offload is used, Safetensors, Hugging Face Hub for explicit acquisition, Pillow, and required transitive dependencies. Diffusers is Apache 2.0; PyTorch carries its BSD-style license and third-party notices. [Diffusers license](https://github.com/huggingface/diffusers/blob/main/LICENSE), [PyTorch license](https://github.com/pytorch/pytorch/blob/main/LICENSE) Generate inventory/notices from pinned artifacts; model licenses remain separate.

Baseline needs no ComfyUI, browser UI, persistent service, machine PATH change, xFormers, compilation, remote kernels, or hosted provider. Acquisition is an explicit owner step with revision/hash/license/size manifest, safe tensor loading, and bounded destinations. Runtime uses local admitted assets and offline settings. Prompts/images stay private. Paired execution requires verified identity, grants, capabilities, artifact transfer, and receipts; hosted providers require separate owner configuration and authorization.

## Current interfaces and missing extension points

These are bounded source observations, not new runtime acceptance:

| Source | Reusable behavior and current limit |
| --- | --- |
| [JobScheduler.cs](../src/Cerebral.Worker/JobScheduler.cs) | Durable submissions, request-ID conflict checks, running-slot accounting, owner/peer fairness, cancellation, and workflow dispatch. Legacy kinds are agent/background/compact. Priority is currently code-defined; image jobs are not admitted here. |
| [WorkflowContracts.cs](../src/Cerebral.Contracts/Workflows/WorkflowContracts.cs) | Versioned definitions/capabilities, bounded state, frozen settings, effects/receipts, unknown outcomes, replay policy. Reuse for image effects without redesigning all workflows. |
| [ResourcePause.cs](../src/Cerebral.Worker/ResourcePause.cs), [ModelRuntime.ResourcePause.cs](../src/Cerebral.Worker/ModelRuntime.ResourcePause.cs) | Owner pause closes admission, drains owners, records residents, unloads, restores, and fails closed. GPU detection follows text profile/compactor bindings; generic CPU/GPU capability/resource admission is missing. |
| [ModelRuntimeContracts.cs](../src/Cerebral.Contracts/Models/ModelRuntimeContracts.cs), [WorkerModelAdapters.cs](../src/Cerebral.Worker/WorkerModelAdapters.cs) | Versioned exact adapter/worker identity and one-use prepared capacity. Current results/token budgets describe text. Image results need their own typed provider outcome. |
| [ServicePlugins.cs](../src/Cerebral.Core/ServicePlugins.cs) | Isolated packages, manifests, bounded tools/commands, dependencies, private data, events. Host has no generic provider-job/resource-lease bridge. |
| [Contracts.cs](../src/Cerebral.Core/Contracts.cs) | Device/owned-process metrics, queue metrics, pause states, and unavailable reasons. Extend these rather than inventing competing gauges. |

Do not couple image plugins to these particular implementation classes. Publish neutral contracts and adapt the current implementation; another admitted engine must use the same host services. A temporary image lease is not the owner pause command: share lifecycle primitives while retaining durable owner pause intent. No generic image lease, automatic swap, or image runtime is claimed as present.

## Minimal dynamic contract and configuration

Prefer three connection surfaces: **capability/provider registry**, **job execution and resource lease**, and **content/artifact references**. Feature UI and selected engine both consume the same surfaces. Resource arbitration is host-enforced inside job admission; model internals stay opaque.

| Proposed versioned part | Minimum contract |
| --- | --- |
| Capability discovery | Operation/capability ID/version; admitted plugin/adapter identity; bounded input/output schema; worker/backend/platform support; asset hash/revision/license; availability reason. Include estimated cost/time/VRAM/RAM with confidence, measurement source, and timestamp; estimates never establish admission alone. |
| Job envelope | Stable job/request ID; owner/project/conversation; parent/dependencies; capability/version; input references and small bounded scalar settings; pipeline/harness/policy revisions; priority class/deadline/cancellation identity; exact worker binding. |
| Resource requirement/lease | CPU eligibility, allowed devices/workers, exclusive/shared mode, measured/estimated peaks, CPU threads, storage/output/concurrency bounds, drain timeout, explicit fallback. One-use lease binds job/device/worker installation/adapter generation/policy revision; release and reconciliation must be confirmed. |
| Outcome/receipt | Completed/failed/cancelled/unknown; cancellation confirmation; output references/hashes/dimensions/media type, model/settings revisions/seed, timings/peaks, retryability and failure reason. |
| Content service | Authorized scoped references, size/type/digest/generation metadata, bounded ranged/stream reads, temporary writes and atomic commit. Keep image/audio/model bytes and large prompts/history out of queue snapshots and event payloads; never base64 them into durable job JSON. |
| Lifecycle | Prepare/acquire/run/cancel/release/reconcile, dependency/status events, bounded opaque adapter state. A cancellation request is not a confirmed stopped effect. |

This supports image, future speech/audio/auditing and heavy tools without core knowledge of repository names, samplers, templates, or task topology. The engine can construct workflows; it cannot bypass host identity, grants, path/content admission, resource bounds, or receipt semantics.

Use editable versioned **declarative** pipeline, harness, queue, and resource-policy assets. Prefer external INI for scalar policies and TXT for prompts/templates; nested schemas may need structured manifests. Resolve paths through configured roots and admitted asset IDs. Default presets are data.

Owner reload parses/validates a full revision, presents revision-bound impact, and atomically publishes or rejects it. Keep the last valid version and rollback. Running/prepared work keeps immutable revisions. New work uses the active revision; applying it to already queued work requires explicit revalidation/rebinding recorded in that job. Never rewrite running state or input history. Compatibility/security rules remain framework code. Reject unknown fields, unbounded values, arbitrary scripts, generic command strings, code loading from configuration, and grant escalation.

During a replaceable-engine pause/checkpoint/test/swap/rollback, host leases and artifact receipts remain authoritative. Drain or checkpoint through supported safe boundaries, freeze new admission, and preserve pending image outcomes and references. Candidate-engine testing uses isolated bounded work, not ownership of live jobs. Unknown effects cannot be replayed by the new engine; unsupported checkpoint/recovery means reject the swap and retain/restore the prior engine. Detailed engine handoff belongs in the broader integration plan.

## Shared queue and safe model transition

1. Admit the image effect into shared durable scheduling. Validate references, output roots, pixels/steps/batch/queue bounds, capabilities/licenses/assets, and revisions before GPU acquisition. Adapter preparation is bounded and does not create an independent runnable queue.
2. Selected engine policy handles agent/image/auditor/CPU/paired work together. Retain owner priority, peer grants/reserved slots, request-ID semantics, cancellation/dependencies. Use explicit priority classes, FIFO within class, and bounded aging. A parent waiting for its image child must release capacity needed by that child.
3. Reserve the exact GPU; close incompatible local admission. Let existing inference finish at a bounded safe boundary. CPU-eligible and already admitted paired work may proceed within CPU/RAM/global slots. Current native-workflow rerouting limits remain until image transfer/receipts are verified.
4. Capture resident model/instance identities, configuration revisions, device ownership, and queue references. Unload only owned residents after prepared leases release. Confirm process/runtime termination and measured headroom before loading images. Allocator cache clearing is not proof that the text model released memory.
5. Load one admitted pipeline, generate/decode under the lease. Initial editable proposal: one active image, batch one, at most four pending owner image requests, bounded deadlines, no second pipeline preload. Confirm values through benchmarks.
6. Validate output and atomically commit authorized artifacts/receipts. Release image resources and confirm cleanup. A bounded warm lease may serve adjacent images; reconsider foreground priority between images.
7. Restore prior eligible text residents and confirm readiness before reopening. Persistent profile/model selections are not rewritten for a temporary swap. Respect owner changes made during the lease; reconcile their new revision instead of overwriting with old settings. Preserve queue inputs/provenance.
8. Reconcile completion/cancel/OOM/crash/worker loss/restart before retry. Failed restoration keeps incompatible GPU admission closed and exposes a recovery action. Never automatically resume an explicitly owner-paused system.

For OOM, release/reconcile before restoring text. Retry at most once only with an owner-selected admitted lower-resource fallback, showing changed settings. Do not silently lower quality, repeatedly crash, enable remote providers, kill unrelated GPU processes, or replay an unknown effect. A stuck adapter can be stopped only by exact owned process/generation.

## UI, outputs, benchmarks, and acceptance

Show common queue position/priority; waiting/draining/loading/generating/decoding/saving/releasing/restoring phases; worker/device/preset revision; cancellation requested versus confirmed; failure/recovery reason. ETA stays unavailable until measured samples support it. Extend current gauges with image processes, device total/free/used, CPU-offload RAM, timestamps, and unavailable reasons; separate device-wide and owned memory.

First output is raster PNG/JPEG with dimensions/provenance. A checkerboard painted into RGB is not transparency. Alpha/cutout needs a separately declared and tested mask capability with its own resources/license. Raster art is not editable SVG/vector geometry; use vector/code tooling or a separately admitted tracing provider with visible limits. Exact text, diagrams, logos, and character consistency need quality evaluation.

No benchmark results have been collected. Run later under implementation authorization; record pinned model/component hashes, runtime/driver/device, dtype/quantization/attention/offload, dimensions/seed, prompt length, worker binding, and config revisions.

| Lane | Bounded initial matrix |
| --- | --- |
| 8 GB NVIDIA Windows x64 | Lightning FP16/SDPA; resident versus model offload; batch one, 1024×1024 and named 768 fallback; base VAE plus optional fixed-VAE comparison. |
| 12 GB Windows x64 | Same Lightning settings; offload/headroom and text restore. Auditor GPU placement only after actual integration. |
| 16 GB Windows x64 | Klein BF16, batch one, 1024×1024, four steps/guidance 1; resident versus coherent offload; same-size/prompt Lightning comparison. |
| Optional | Schnell/eligible Dev quantization; separate license/provenance/full-pipeline lane. |
| Scheduling/recovery | Agent/image ordering; parent waiting for image; queue saturation; cancel in every phase; owner pause/reload; paired loss; controlled OOM/load/restore failure; adapter/engine crash or swap. |

Use a fixed small pack for illustration, materials/light, spatial composition/multiple subjects, short readable text, character consistency, and declared reference editing/alpha. Save outputs for owner review. Evaluate adherence, artifacts, text, aesthetics, edit fidelity, and mask edges. Seeds do not guarantee identical results across devices/kernels.

After one successful cold run, collect five warm prompt-pack runs; obtain at least 20 timed samples before publishing a percentile or speed claim. Separately measure queue wait, text release, cold load, warm inference/decode, commit, cleanup, restore, and total request-to-ready time. Measure GPU allocated/reserved plus device free memory, aggregate owned RAM/commit, system availability, disk use, transfer cost, and idle return.

Acceptance: measured full pipeline fits with explicit display/runtime reserve; useful outputs/receipts; no overlapping exclusive leases; bounded queue/time/output; correct priorities and permitted CPU/paired progress; truthful cancellation/unknown effects; no lost/duplicate jobs; confirmed text/config restore or visible safe fault; owner pause preserved; idle memory returns within measured tolerance; offline privacy; admitted licenses/notices. Report the soft RAM target separately. Mocked/configured/GB10 execution is not local hardware evidence.

## Implementation sequence, after architecture review

1. Publish the minimal host provider-job/content/resource boundary and selected-engine policy contract; adapt current paths. Validate schema rejection, revisions/rollback, fairness/dependencies, and lease reconciliation with focused deterministic tests labeled as such.
2. Integrate exact text lifecycle and exclusive leases; preserve owner pause and durable queue; verify real process transitions and failures before image-quality work.
3. Add optional image feature/provider plugin with private runtime, offline model admission, Lightning baseline, UI, and artifact receipts. Plugin absence must not prevent basic core work.
4. Collect 8/12/16 GB hardware and recovery evidence; choose measured presets. Promote Klein/quantization only after complete acceptance.
5. Add editing/alpha/speech/audio/auditing/paired adapters through the same contracts. Installer/release work starts only when the owner begins that phase; source development does not depend on it.
