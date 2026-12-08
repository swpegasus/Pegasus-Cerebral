# syntax=docker/dockerfile:1.7
# No guessed compatible base or unpinned nightly. The installer supplies an
# ARM64 CUDA>=13 devel/PyTorch image digest after probing the actual GB10.
ARG BASE_IMAGE
FROM --platform=linux/arm64 ${BASE_IMAGE}
ARG BASE_IMAGE
ARG TARGETARCH
WORKDIR /build
COPY sources.lock.json install_runtime.py contracts.py /build/
# Intentionally absent from source: real installer-generated profile, complete
# --require-hashes wheel lock and offline wheelhouse for this exact base.
COPY build-inputs/ /build/build-inputs/
RUN --mount=type=cache,target=/root/.cache/pip \
    python3 /build/install_runtime.py --base-image "${BASE_IMAGE}" --target-arch "${TARGETARCH}"
COPY runner.py contracts.py /opt/trellis/runtime/
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 \
    HF_HUB_OFFLINE=1 TRANSFORMERS_OFFLINE=1 HF_DATASETS_OFFLINE=1 \
    HF_HUB_DISABLE_TELEMETRY=1 TORCH_FORCE_WEIGHTS_ONLY_LOAD=1 \
    HF_HOME=/models/hf-cache TORCH_HOME=/models/torch-cache \
    TORCH_EXTENSIONS_DIR=/cache/torch-extensions TRITON_CACHE_DIR=/cache/triton \
    ATTN_BACKEND=flash_attn SPARSE_ATTN_BACKEND=flash_attn SPARSE_CONV_BACKEND=flex_gemm
WORKDIR /opt/trellis/runtime
USER 65532:65532
ENTRYPOINT ["python3", "-I", "-B", "/opt/trellis/runtime/runner.py"]
CMD ["--stdio"]
