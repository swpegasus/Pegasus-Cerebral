"""Acquire the reviewed public stock package/checkpoint into one task-owned staging root."""
from __future__ import annotations

import concurrent.futures
import hashlib
import json
import pathlib
import shutil
import stat
import sys
import urllib.request

PACKAGE_VERSION = "0.3.20"
SOURCE_REVISION = "23a17522aa4942da6cce53a995a275760320b691"
CHECKPOINT_REVISION = "1a793eb568e6718f15941d08f85432581df534e3"
EXPECTED_WHEEL = "6039e802fa5effb8dd492061cd7ad39a43087beadc4a4fa4a649614e77eb83d4"
EXPECTED_WEIGHTS = "4fa56de72383a9d3efa9cfa78955733c81b9fc8067a587ca4beb82c78107a24e"
EXPECTED_WEIGHT_BYTES = 842609220
INPUTS = ["model.safetensors", "rl_agent_config.json", "encoder/config.json",
          "tokenizer/tokenizer.json", "tokenizer/tokenizer_config.json"]


def digest(path: pathlib.Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def download(url: str, target: pathlib.Path, expected: str | None = None,
             expected_bytes: int | None = None) -> dict:
    target.parent.mkdir(parents=True, exist_ok=True)
    if not target.exists():
        temporary = target.with_suffix(target.suffix + ".part")
        request = urllib.request.Request(url, headers={"User-Agent": "Pegasus-Cerebral-stock-admission/1"})
        with urllib.request.urlopen(request, timeout=60) as response, temporary.open("wb") as stream:
            shutil.copyfileobj(response, stream, length=8 * 1024 * 1024)
        temporary.replace(target)
    actual = digest(target)
    if expected is not None and actual != expected:
        raise RuntimeError("Acquired input does not match its pinned SHA-256: " + target.name)
    if expected_bytes is not None and target.stat().st_size != expected_bytes:
        raise RuntimeError("Acquired input does not match its pinned byte count: " + target.name)
    print("verified " + target.name + " " + str(target.stat().st_size) + " bytes", flush=True)
    return {"path": str(target), "url": url, "sha256": actual, "bytes": target.stat().st_size,
            "expectedSha256": expected, "expectedBytes": expected_bytes}


def main() -> None:
    root = pathlib.Path(sys.argv[1]).resolve()
    if root.name != "laya-stock" or root.parent.name != ".runtime":
        raise RuntimeError("Use the declared task-owned .runtime/laya-stock staging root.")
    with urllib.request.urlopen("https://pypi.org/pypi/laya/0.3.20/json", timeout=30) as response:
        package = json.load(response)
    wheel = next(item for item in package["urls"] if item["filename"] == "laya-0.3.20-py3-none-any.whl")
    if wheel["digests"]["sha256"] != EXPECTED_WHEEL:
        raise RuntimeError("PyPI package metadata no longer matches the reviewed wheel.")
    jobs = [(wheel["url"], root / "wheels" / wheel["filename"], EXPECTED_WHEEL, wheel["size"])]
    for name in INPUTS:
        jobs.append((f"https://huggingface.co/convaiinnovations/laya-typed-decisions/resolve/{CHECKPOINT_REVISION}/{name}",
                     root / "originals" / name, EXPECTED_WEIGHTS if name == "model.safetensors" else None,
                     EXPECTED_WEIGHT_BYTES if name == "model.safetensors" else None))
    jobs.extend((f"https://raw.githubusercontent.com/NandhaKishorM/laya/{SOURCE_REVISION}/{name}",
                 root / "provenance" / name, None, None)
                for name in ["LICENSE", "laya/common.py", "laya/agent.py", "pyproject.toml"])
    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
        records = list(pool.map(lambda arguments: download(*arguments), jobs))
    manifest = {"packageVersion": PACKAGE_VERSION, "sourceRevision": SOURCE_REVISION,
                "checkpointRevision": CHECKPOINT_REVISION, "acquired": records}
    (root / "acquisition.txt").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    overlay = root / "overlay"
    for name in INPUTS:
        source = root / "originals" / name
        destination = overlay / name
        destination.parent.mkdir(parents=True, exist_ok=True)
        if destination.exists() and digest(destination) != digest(source):
            # A previously admitted runtime overlay is never silently replaced or normalized.
            raise RuntimeError("An existing effective overlay differs; inspect it before acquisition: " + name)
        if not destination.exists():
            shutil.copyfile(source, destination)
        source.chmod(stat.S_IREAD)
    print("Acquisition verified; effective overlay copied without modifying original inputs.", flush=True)


if __name__ == "__main__":
    main()
