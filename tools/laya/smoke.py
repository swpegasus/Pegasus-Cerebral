"""Real offline stdio/tokenizer/native-shape smoke; not auditing accuracy or production sizing."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import pathlib
import queue
import subprocess
import threading
import time

PROTOCOL = "cerebral.laya.cpu/1"


def main() -> None:
    parser = argparse.ArgumentParser(); parser.add_argument("--config", required=True)
    arguments = parser.parse_args()
    config = pathlib.Path(arguments.config).resolve()
    runner = pathlib.Path(__file__).with_name("runner.py").resolve()
    python = config.parent / "venv" / "Scripts" / "python.exe"
    messages = queue.Queue(maxsize=8)
    diagnostics = bytearray()
    process = subprocess.Popen([str(python), "-I", "-S", "-u", str(runner), "--config", str(config)],
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                               creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    def read_stdout() -> None:
        while True:
            line = process.stdout.readline(65537)
            if not line:
                messages.put(None); return
            messages.put(line)
    def read_stderr() -> None:
        while True:
            content = process.stderr.read(1024)
            if not content:
                return
            if len(diagnostics) < 4096:
                diagnostics.extend(content[:4096-len(diagnostics)])
    threading.Thread(target=read_stdout, daemon=True).start()
    stderr_thread = threading.Thread(target=read_stderr, daemon=True); stderr_thread.start()
    checks = 0
    def check(value: bool, description: str) -> None:
        nonlocal checks
        if not value:
            raise RuntimeError("Native stock smoke failed: " + description)
        checks += 1
    def response(timeout: int = 30) -> dict:
        line = messages.get(timeout=timeout)
        if line is None or len(line) > 65536:
            raise RuntimeError("Native stock runner closed or violated bounded framing.")
        return json.loads(line)
    sequence = 0
    def call(kind: str, state: str, bindings: dict | None = None, host_context: str | None = None) -> dict:
        nonlocal sequence
        sequence += 1
        if host_context is None:
            host_context = json.dumps({"criterionPacket": json.loads(state), "evidenceTier": "fixture"}, separators=(",", ":"))
        packet = {"protocol": PROTOCOL, "kind": kind, "id": "smoke-" + str(sequence), "state": state,
                  "hostContext": host_context}
        packet.update(bindings or {})
        process.stdin.write((json.dumps(packet, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8"))
        process.stdin.flush()
        return response()
    try:
        ready = response(40)
        check(ready["kind"] == "ready" and ready["device"] == "cpu" and ready["cudaVisible"] is False,
              "actual CPU-only readiness")
        check(ready["torchThreads"] == 2 and ready["interopThreads"] == 1, "actual fixed thread limits")
        check(ready["originalInputsSha256"] == ready["effectiveInputsSha256"], "immutable original/overlay identity")
        state = '{"criterion":"Two plus two equals four.","observations":["2 + 2 = 4"],"evidenceTier":"fixture"}'
        prepared = call("preflight", state)
        check(prepared["kind"] == "prepared" and prepared["inputTokens"] > prepared["contextTokens"] > 0 and
              len(prepared["markerPositions"]) == 3 and prepared["inputTokens"] <= 512,
              "actual full-template tokenizer count and three markers")
        check(prepared["stateSha256"] == hashlib.sha256(state.encode("utf-8")).hexdigest() and
              prepared["questionSha256"] == ready["questionSha256"] and
              prepared["readinessIdentity"] == ready["readinessIdentity"], "frozen state/question/runtime identities")
        host_context = json.dumps({"criterionPacket": json.loads(state), "evidenceTier": "fixture"}, separators=(",", ":"))
        check(prepared["hostContextTokens"] > prepared["contextTokens"] and prepared["hostContextTokens"] <= 512 and
              prepared["hostContextSha256"] == hashlib.sha256(host_context.encode("utf-8")).hexdigest(),
              "full host envelope has a separate actual count and exact digest")
        bindings = {key: prepared[key] for key in ("stateSha256", "hostContextSha256", "questionSha256", "encodedIdsSha256")}
        result = call("predict", state, bindings)
        check(result["kind"] == "result" and result["inputTokens"] == prepared["inputTokens"] and result["outputTokens"] == 0,
              "actual stock forward usage parity")
        check(result["nativeAnswer"]["choice"] in ready["fixedoptionOrder"] and len(result["nativeAnswer"]["probabilities"]) == 3,
              "actual native typed-answer shape, without assuming accuracy")
        check(all(result[key] == prepared[key] for key in bindings), "predict repeats exact preflight bindings")
        mask = call("preflight", '{"criterion":"[MASK]"}')
        check(mask["kind"] == "rejected" and mask["errorCode"] == "literal-mask-marker", "literal mask rejected before native substitution")
        mismatch = call("predict", state, {**bindings, "encodedIdsSha256": "0"*64})
        check(mismatch["kind"] == "rejected" and mismatch["errorCode"] == "prepared-binding-mismatch", "changed encoded binding rejected")
        host_mismatch = call("predict", state, {**bindings, "hostContextSha256": "0"*64})
        check(host_mismatch["kind"] == "rejected" and host_mismatch["errorCode"] == "prepared-binding-mismatch",
              "changed host envelope binding rejected without inference")
        host_overflow = call("preflight", state, host_context=json.dumps({"metadata": "x " * 900}, separators=(",", ":")))
        check(host_overflow["kind"] == "rejected" and host_overflow["errorCode"] == "host-context-token-limit" and
              host_overflow["hostContextTokens"] > 512 and host_overflow["inputTokens"] == prepared["inputTokens"],
              "oversized host envelope reports independent actual counts without clipping")
        long_state = json.dumps({"criterion": "x " * 900}, separators=(",", ":"))
        too_long = call("preflight", long_state, host_context='{}')
        check(too_long["kind"] == "rejected" and too_long["errorCode"] == "input-token-limit" and
              too_long["inputTokens"] > 512 and too_long["contextTokens"] > 0, "oversized input reports actual counts without clipping")
        lower, upper, exact = 0, 900, None
        while lower <= upper:
            middle = (lower + upper) // 2
            packet_state = json.dumps({"criterion": "x " * middle}, separators=(",", ":"))
            packet = call("preflight", packet_state)
            actual_count = packet["inputTokens"]
            if actual_count == 512:
                exact = packet; break
            if actual_count < 512:
                lower = middle + 1
            else:
                upper = middle - 1
        check(exact is not None and exact["kind"] == "prepared", "exact 512-token native boundary remains accepted")
        if exact is not None:
            over = call("preflight", json.dumps({"criterion": "x " * (middle+1)}, separators=(",", ":")))
            check(over["kind"] == "rejected" and over["inputTokens"] == 513, "513-token native boundary rejects instead of truncating")
        process.stdin.close(); process.wait(timeout=10); stderr_thread.join(timeout=2)
        check(process.returncode == 0, "EOF terminates the exact owned child cleanly")
        summary = {"checks": checks, "evidence": "real offline tokenizer/model/stdout protocol smoke; calibration unvalidated",
                   "ready": ready, "sampleResult": {key: value for key, value in result.items() if key != "id"},
                   "stderrBytesRetained": len(diagnostics), "exitCode": process.returncode}
        (config.parent / "smoke-evidence.txt").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print(json.dumps({"checks": checks, "choice": result["nativeAnswer"]["choice"],
                          "inputTokens": result["inputTokens"], "nativeMilliseconds": result["elapsedMilliseconds"],
                          "loadMilliseconds": ready["loadMilliseconds"], "peakPrivateBytes": result["peakPrivateBytes"],
                          "exitCode": process.returncode}))
    finally:
        if process.poll() is None:
            process.kill(); process.wait(timeout=10)


if __name__ == "__main__":
    main()
