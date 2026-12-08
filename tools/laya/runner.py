"""Persistent offline, CPU-only stock Laya stdio adapter; no tools, authority, or network surface."""
from __future__ import annotations

import argparse
import base64
import configparser
import contextlib
import csv
import ctypes
import email
import hashlib
import importlib.metadata
import importlib.util
import json
import math
import os
import pathlib
import re
import stat
import sys
import time
import zipfile


class Rejected(ValueError):
    """Fixed admission failures before the separately pinned renderer is imported."""
    def __init__(self, code: str):
        super().__init__(code)
        self.measurements = {}


REJECTION_TYPES = (Rejected,)

PROTOCOL = "cerebral.laya.cpu/1"
MAXIMUM_LINE = 65536
INPUTS = ["model.safetensors", "rl_agent_config.json", "encoder/config.json",
          "tokenizer/tokenizer.json", "tokenizer/tokenizer_config.json"]
REVISION = "1a793eb568e6718f15941d08f85432581df534e3"
WEIGHTS = "4fa56de72383a9d3efa9cfa78955733c81b9fc8067a587ca4beb82c78107a24e"
PACKAGE_WHEEL = "6039e802fa5effb8dd492061cd7ad39a43087beadc4a4fa4a649614e77eb83d4"


def digest(path: pathlib.Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def canonical(value: object) -> bytes:
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False).encode("utf-8")


def check_path(path: pathlib.Path) -> None:
    # Path.resolve would hide a junction. Inspect the admitted spelling and every existing ancestor first.
    for part in [path.absolute(), *path.absolute().parents]:
        check_leaf(part)


def check_leaf(path: pathlib.Path) -> None:
    info = path.lstat()
    if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise Rejected("reparse-path-not-admitted")


def tree_files(root: pathlib.Path) -> list[pathlib.Path]:
    check_path(root)
    files = []
    for directory, children, leaves in os.walk(root, followlinks=False):
        for name in [*children, *leaves]:
            path = pathlib.Path(directory) / name
            check_leaf(path)  # The walk checks each ancestor once before visiting its children.
        files.extend(pathlib.Path(directory) / name for name in leaves)
    return files


def tree_identity(root: pathlib.Path) -> str:
    actual_paths = {path.relative_to(root).as_posix() for path in tree_files(root)}
    if actual_paths != set(INPUTS):
        raise Rejected("checkpoint-file-set-mismatch")
    files = []
    for name in INPUTS:
        path = root / name
        if not path.is_file() or path.is_symlink():
            raise Rejected("incomplete-local-checkpoint")
        files.append({"path": name, "sha256": digest(path), "bytes": path.stat().st_size})
    return hashlib.sha256(canonical(files)).hexdigest()


def installed_identity(root: pathlib.Path) -> tuple[dict, str]:
    """Admit package contents from SHA-pinned wheel RECORDs, never mutable installed RECORDs."""
    site_packages = root / "venv/Lib/site-packages"
    installed_files = tree_files(site_packages)
    installed_paths = set(installed_files)
    pinned = {}
    for line in (root / "requirements-lock.txt").read_text(encoding="utf-8").splitlines():
        if not line or line.startswith("#"):
            continue
        matched = re.fullmatch(r"([A-Za-z0-9_.-]+)==([A-Za-z0-9.+_-]+) --hash=sha256:([a-f0-9]{64})", line)
        if matched is None:
            raise Rejected("invalid-dependency-lock")
        name, version, sha256 = matched.groups()
        key = re.sub(r"[-_.]+", "-", name).lower()
        if key in pinned:
            raise Rejected("duplicate-dependency-pin")
        pinned[key] = (version, sha256)
    seen = set()
    expected = {}
    mutable_metadata = {}
    for wheel in sorted((root / "wheels").glob("*.whl")):
        check_path(wheel)
        with zipfile.ZipFile(wheel) as archive:
            names = archive.namelist()
            if len(names) != len(set(names)):
                raise Rejected("duplicate-wheel-entry")
            metadata_paths = [name for name in names if name.count("/") == 1 and name.endswith(".dist-info/METADATA")]
            if len(metadata_paths) != 1:
                raise Rejected("invalid-wheel-metadata")
            metadata = email.message_from_bytes(archive.read(metadata_paths[0]))
            name = re.sub(r"[-_.]+", "-", metadata["Name"]).lower()
            version = metadata["Version"]
            if name not in pinned or name in seen or pinned[name] != (version, digest(wheel)):
                raise Rejected("dependency-wheel-integrity-mismatch")
            seen.add(name)
            distribution = metadata_paths[0].split("/")[0]
            record_path = distribution + "/RECORD"
            rows = list(csv.reader(archive.read(record_path).decode("utf-8").splitlines()))
            if len(rows) != len({row[0] for row in rows if row}) or {row[0] for row in rows if row} != {
                    name for name in names if not name.endswith("/")}:
                raise Rejected("invalid-wheel-record")
            mutable_metadata[distribution + "/RECORD"] = None
            mutable_metadata[distribution + "/INSTALLER"] = b"pip\n"
            mutable_metadata[distribution + "/REQUESTED"] = b""
            for row in rows:
                if len(row) != 3:
                    raise Rejected("invalid-wheel-record")
                archive_path, hash_value, size = row
                if archive_path == record_path:
                    continue  # Pip rewrites this inventory; it is not imported or trusted for admission.
                relative = pathlib.PurePosixPath(archive_path)
                if relative.is_absolute() or any(part in {"..", ""} or ":" in part or "\\" in part for part in relative.parts):
                    raise Rejected("unsafe-wheel-path")
                if not hash_value.startswith("sha256=") or not size.isdecimal() or int(size) != archive.getinfo(archive_path).file_size:
                    raise Rejected("invalid-wheel-record")
                raw_hash = base64.urlsafe_b64decode(hash_value[7:] + "=" * (-len(hash_value[7:]) % 4))
                if len(raw_hash) != 32:
                    raise Rejected("invalid-wheel-record")
                parts = relative.parts
                if parts[0].endswith(".data"):
                    if len(parts) < 3 or parts[1] not in {"purelib", "platlib", "data"}:
                        raise Rejected("unsupported-wheel-installation-path")
                    target = (site_packages if parts[1] in {"purelib", "platlib"} else root / "venv").joinpath(*parts[2:])
                else:
                    target = site_packages.joinpath(*parts)
                key = target.relative_to(root / "venv").as_posix()
                if key in expected:
                    raise Rejected("conflicting-wheel-file")
                if target.is_relative_to(site_packages):
                    if target not in installed_paths:
                        raise Rejected("missing-installed-file")
                    check_leaf(target)
                else:
                    check_path(target)
                expected[key] = {"path": key, "sha256": raw_hash.hex(), "bytes": int(size)}
                if target.stat().st_size != int(size) or digest(target) != raw_hash.hex():
                    raise Rejected("installed-file-integrity-mismatch")
    if seen != set(pinned):
        raise Rejected("incomplete-installed-wheel-baseline")
    for path in installed_files:
        relative = path.relative_to(site_packages).as_posix()
        key = path.relative_to(root / "venv").as_posix()
        if key in expected:
            continue
        if relative in mutable_metadata:
            content = mutable_metadata[relative]
            if content is not None and path.read_bytes() != content:
                raise Rejected("installed-metadata-mismatch")
            continue
        if path.suffix == ".pyc" and path.parent.name == "__pycache__":
            source = path.parent.parent / (path.name.split(".cpython-")[0] + ".py")
            if source.relative_to(root / "venv").as_posix() not in expected:
                raise Rejected("unexpected-installed-bytecode")
            # Excluded generated caches are removed before import, so they cannot bypass verified source.
            path.unlink()
            continue
        raise Rejected("unexpected-installed-file")
    versions = {name: version for name, (version, _) in pinned.items()}
    return versions, hashlib.sha256(canonical([expected[key] for key in sorted(expected)])).hexdigest()


def memory() -> dict:
    if os.name != "nt":
        raise Rejected("unsupported-measurement-platform")
    class Counters(ctypes.Structure):
        _fields_ = [("cb", ctypes.c_ulong), ("PageFaultCount", ctypes.c_ulong)] + [
            (name, ctypes.c_size_t) for name in ["PeakWorkingSetSize", "WorkingSetSize", "QuotaPeakPagedPoolUsage",
             "QuotaPagedPoolUsage", "QuotaPeakNonPagedPoolUsage", "QuotaNonPagedPoolUsage", "PagefileUsage",
             "PeakPagefileUsage", "PrivateUsage"]]
    counters = Counters(); counters.cb = ctypes.sizeof(counters)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.GetCurrentProcess.restype = ctypes.c_void_p
    psapi = ctypes.WinDLL("psapi", use_last_error=True)
    psapi.GetProcessMemoryInfo.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_ulong]
    if not psapi.GetProcessMemoryInfo(kernel.GetCurrentProcess(), ctypes.byref(counters), counters.cb):
        raise Rejected("memory-measurement-failed")
    return {"residentMemoryBytes": counters.WorkingSetSize, "peakMemoryBytes": counters.PeakWorkingSetSize,
            "privateMemoryBytes": counters.PrivateUsage, "peakPrivateBytes": counters.PeakPagefileUsage}


def emit(value: dict) -> None:
    payload = canonical(value)
    if len(payload) + 1 > MAXIMUM_LINE:
        raise Rejected("response-byte-limit")
    sys.stdout.buffer.write(payload + b"\n"); sys.stdout.buffer.flush()


def setup(config_path: pathlib.Path):
    global REJECTION_TYPES, HEAD_MAXIMUM, MAXIMUM_INPUT, ORDER, PUBLIC_QUESTIONS
    global QUESTION_DEFINITION, QUESTION_SHA256, prepare, strict_json
    startup_started = time.perf_counter()
    if not sys.flags.isolated or not sys.flags.no_site:
        raise Rejected("isolated-no-site-runtime-required")
    check_path(config_path)
    settings = configparser.ConfigParser(interpolation=None)
    if settings.read(config_path, encoding="utf-8") != [str(config_path)] or set(settings.sections()) - {"host", "laya"}:
        raise Rejected("invalid-runner-configuration")
    accepted = {"root_directory", "dependency_lock_sha256", "expected_weights_sha256", "expected_original_inputs_sha256",
                "expected_effective_inputs_sha256", "checkpoint_revision", "package_version", "torch_threads", "interop_threads"}
    if "laya" not in settings or set(settings["laya"]) != accepted:
        raise Rejected("invalid-runner-configuration")
    cfg = settings["laya"]
    root_spelling = pathlib.Path(cfg["root_directory"])
    check_path(root_spelling)
    root = root_spelling.resolve()
    venv = root / "venv"
    check_path(pathlib.Path(sys.executable))
    check_path(venv / "pyvenv.cfg")
    venv_config = dict(line.split(" = ", 1) for line in (venv / "pyvenv.cfg").read_text(encoding="utf-8").splitlines() if line)
    if (pathlib.Path(sys.executable).resolve() != venv / "Scripts/python.exe" or
        pathlib.Path(venv_config.get("home", "")).resolve() != pathlib.Path(sys.base_prefix).resolve() or
        venv_config.get("include-system-site-packages") != "false" or
        venv_config.get("version") != ".".join(str(value) for value in sys.version_info[:3]) or
        cfg["checkpoint_revision"] != REVISION or cfg["package_version"] != "0.3.20"):
        raise Rejected("runtime-binding-mismatch")
    if cfg.getint("torch_threads") != 2 or cfg.getint("interop_threads") != 1 or cfg["expected_weights_sha256"] != WEIGHTS:
        raise Rejected("runtime-binding-mismatch")
    host = settings["host"] if "host" in settings else {}
    renderer = pathlib.Path(__file__).resolve().with_name("preflight.py")
    check_path(renderer)
    renderer_bytes = renderer.read_bytes()
    if ("renderer_path" not in host or "renderer_sha256" not in host or
        pathlib.Path(host["renderer_path"]).resolve() != renderer or
        re.fullmatch("[a-f0-9]{64}", host["renderer_sha256"]) is None or
        hashlib.sha256(renderer_bytes).hexdigest() != host["renderer_sha256"]):
        raise Rejected("renderer-integrity-mismatch")
    specification = importlib.util.spec_from_file_location("cerebral_laya_preflight", renderer)
    module = importlib.util.module_from_spec(specification)
    # Execute the verified bytes directly, never a generated renderer .pyc cache.
    exec(compile(renderer_bytes, str(renderer), "exec"), module.__dict__)
    REJECTION_TYPES = (Rejected, module.Rejected)
    HEAD_MAXIMUM, MAXIMUM_INPUT, ORDER = module.HEAD_MAXIMUM, module.MAXIMUM_INPUT, module.ORDER
    PUBLIC_QUESTIONS, QUESTION_DEFINITION, QUESTION_SHA256 = module.PUBLIC_QUESTIONS, module.QUESTION_DEFINITION, module.QUESTION_SHA256
    prepare, strict_json = module.prepare, module.strict_json
    original = tree_identity(root / "originals")
    effective = tree_identity(root / "overlay")
    lock_hash = digest(root / "requirements-lock.txt")
    if (original != cfg["expected_original_inputs_sha256"] or effective != cfg["expected_effective_inputs_sha256"] or
        lock_hash != cfg["dependency_lock_sha256"] or digest(root / "overlay/model.safetensors") != WEIGHTS):
        raise Rejected("asset-integrity-mismatch")
    if digest(root / "wheels/laya-0.3.20-py3-none-any.whl") != PACKAGE_WHEEL:
        raise Rejected("package-integrity-mismatch")
    installed, installed_manifest = installed_identity(root)
    for name, value in {"HF_HUB_OFFLINE": "1", "TRANSFORMERS_OFFLINE": "1", "USE_TF": "0", "USE_FLAX": "0",
                        "CUDA_VISIBLE_DEVICES": "", "TOKENIZERS_PARALLELISM": "false", "HF_HUB_DISABLE_TELEMETRY": "1"}.items():
        os.environ[name] = value
    os.environ.pop("LAYA_CPU_AMP", None)
    os.environ.pop("HF_TOKEN", None)
    # Offline flags govern the SDK; audit denial independently prevents Python socket egress/listeners.
    def deny_network(event: str, _arguments: tuple) -> None:
        if event in {"socket.connect", "socket.bind", "socket.getaddrinfo"}:
            raise Rejected("offline-network-attempt")
    sys.addaudithook(deny_network)
    # -S prevents pre-admission .pth execution; only this fully verified venv becomes importable.
    sys.prefix = sys.exec_prefix = str(venv)
    sys.dont_write_bytecode = True
    import site
    site.addsitedir(str(venv / "Lib/site-packages"))
    for name, version in installed.items():
        if importlib.metadata.version(name) != version:
            raise Rejected("dependency-version-mismatch")
    with contextlib.redirect_stdout(sys.stderr):
        import torch
        import laya
        from laya.common import build_sequence, render_options
        torch.set_num_threads(2); torch.set_num_interop_threads(1)
        if torch.version.cuda is not None or torch.cuda.is_available():
            raise Rejected("cpu-runtime-required")
        agent = laya.load(str(root / "overlay"), device="cpu", fast=False)
    tensors = [*agent.model.parameters(), *agent.model.buffers()]
    if agent.device.type != "cpu" or agent.amp_enabled or any(value.device.type != "cpu" for value in tensors):
        raise Rejected("cpu-placement-mismatch")
    if any(value.dtype.is_floating_point and value.dtype != torch.float32 for value in tensors):
        raise Rejected("cpu-dtype-mismatch")
    if tree_identity(root / "originals") != original or tree_identity(root / "overlay") != effective:
        raise Rejected("loader-mutated-admitted-inputs")
    ready = {"protocol": PROTOCOL, "kind": "ready", "packageVersion": "0.3.20", "checkpointRevision": REVISION,
             "weightsSha256": WEIGHTS, "packageWheelSha256": PACKAGE_WHEEL, "originalInputsSha256": original, "effectiveInputsSha256": effective,
             "dependencyLockSha256": lock_hash, "runnerSha256": digest(pathlib.Path(__file__)),
             "rendererSha256": digest(pathlib.Path(__file__).with_name("preflight.py")),
             "runtimeIdentity": hashlib.sha256(canonical({"pythonVersion": sys.version, "pythonSha256": digest(pathlib.Path(sys.executable)),
                                                        "installedVersions": installed, "installedFilesSha256": installed_manifest})).hexdigest(),
             "device": "cpu", "cudaVisible": False, "torchThreads": torch.get_num_threads(),
             "interopThreads": torch.get_num_interop_threads(), "temperature": agent.temperature_by_options["choice:3-5"],
             "fixedoptionOrder": ORDER, "maximumInputTokens": MAXIMUM_INPUT, "headMaximumTokens": HEAD_MAXIMUM,
             "questionDefinition": QUESTION_DEFINITION, "questionSha256": QUESTION_SHA256}
    ready["readinessIdentity"] = hashlib.sha256(canonical(ready)).hexdigest()
    ready.update(memory()); ready["loadMilliseconds"] = (time.perf_counter() - startup_started) * 1000
    return agent, render_options, build_sequence, ready


def execute(request: dict, agent, render_options, build_sequence, readiness: dict) -> dict:
    identifier = request.get("id")
    if not isinstance(identifier, str) or re.fullmatch(r"[A-Za-z0-9._-]{1,128}", identifier) is None:
        raise Rejected("invalid-request-id")
    if request.get("protocol") != PROTOCOL or request.get("kind") not in {"preflight", "predict"}:
        raise Rejected("invalid-request-kind")
    accepted = {"protocol", "kind", "id", "state", "hostContext"}
    if request["kind"] == "predict":
        accepted |= {"stateSha256", "hostContextSha256", "questionSha256", "encodedIdsSha256"}
    if set(request) != accepted:
        raise Rejected("invalid-request-fields")
    started = time.perf_counter()
    prepared = prepare(agent.tok, request["state"], request["hostContext"], render_options, build_sequence)
    response = {"protocol": PROTOCOL, "kind": "prepared", "id": identifier,
                "readinessIdentity": readiness["readinessIdentity"], **prepared}
    if request["kind"] == "preflight":
        return response
    if any(request.get(name) != prepared[name] for name in ("stateSha256", "hostContextSha256", "questionSha256", "encodedIdsSha256")):
        raise Rejected("prepared-binding-mismatch")
    with contextlib.redirect_stdout(sys.stderr):
        native = agent.predict(request["state"], PUBLIC_QUESTIONS, max_len=MAXIMUM_INPUT, head_max_len=HEAD_MAXIMUM)
    if native.get("usage") != {"input_tokens": prepared["inputTokens"], "output_tokens": 0}:
        raise Rejected("native-usage-parity-mismatch")
    answer = native["answers"]["criterion_status"]
    probabilities = answer.get("probabilities")
    if answer.get("type") != "choice" or answer.get("choice") not in ORDER or not isinstance(probabilities, dict) or list(probabilities) != ORDER:
        raise Rejected("native-choice-shape-mismatch")
    numeric = [*probabilities.values(), answer.get("confidence"), answer.get("answer_confidence"), answer.get("action", {}).get("act_probability")]
    if any(not isinstance(value, (int, float)) or not math.isfinite(value) or value < 0 or value > 1 for value in numeric):
        raise Rejected("native-choice-numeric-mismatch")
    if abs(sum(probabilities.values()) - 1) > 0.001:
        raise Rejected("native-probabilities-mismatch")
    response.update({"kind": "result", "nativeAnswer": {"choice": answer["choice"], "probabilities": [probabilities[key] for key in ORDER],
        "confidence": answer["confidence"], "answerConfidence": answer["answer_confidence"],
        "actionProbability": answer["action"]["act_probability"]}, "temperature": readiness["temperature"],
        "elapsedMilliseconds": (time.perf_counter() - started) * 1000, "outputTokens": 0, **memory()})
    return response


def main() -> int:
    parser = argparse.ArgumentParser(); parser.add_argument("--config", required=True)
    arguments = parser.parse_args()
    try:
        agent, renderer, sequence, ready = setup(pathlib.Path(arguments.config).resolve())
        emit(ready)
    except Exception as error:
        emit({"protocol": PROTOCOL, "kind": "unavailable", "errorCode": str(error) if isinstance(error, REJECTION_TYPES) else "native-load-failed"})
        print("Stock CPU runner startup failed: " + type(error).__name__, file=sys.stderr)
        return 2
    while True:
        line = sys.stdin.buffer.readline(MAXIMUM_LINE + 1)
        if not line:
            return 0
        if len(line) > MAXIMUM_LINE or not line.endswith(b"\n"):
            emit({"protocol": PROTOCOL, "kind": "rejected", "errorCode": "request-byte-limit"})
            return 2  # Framing is lost; do not reinterpret the remainder as another request.
        identifier = None
        try:
            request = strict_json(line.decode("utf-8", errors="strict"))
            if not isinstance(request, dict):
                raise Rejected("request-must-be-object")
            if isinstance(request.get("id"), str) and re.fullmatch(r"[A-Za-z0-9._-]{1,128}", request["id"]):
                identifier = request["id"]
            emit(execute(request, agent, renderer, sequence, ready))
        except Exception as error:
            emit({"protocol": PROTOCOL, "kind": "rejected", "id": identifier,
                  "errorCode": str(error) if isinstance(error, REJECTION_TYPES) else "native-prediction-failed",
                  **(error.measurements if isinstance(error, REJECTION_TYPES) else {})})
            if not isinstance(error, REJECTION_TYPES):
                print("Stock CPU request failed: " + type(error).__name__, file=sys.stderr)


if __name__ == "__main__":
    raise SystemExit(main())
