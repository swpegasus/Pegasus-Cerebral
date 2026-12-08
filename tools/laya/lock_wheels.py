"""Check each resolved wheel against its publisher and retain a complete hashed CPU lock/licenses."""
from __future__ import annotations

import concurrent.futures
import email
import hashlib
import json
import pathlib
import re
import sys
import urllib.request
import zipfile


def digest(path: pathlib.Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def inspect(path: pathlib.Path, root: pathlib.Path) -> dict:
    with zipfile.ZipFile(path) as archive:
        metadata_path = next(name for name in archive.namelist() if name.endswith(".dist-info/METADATA"))
        metadata = email.message_from_bytes(archive.read(metadata_path))
        name, version = metadata["Name"], metadata["Version"]
        if any(marker in name.lower() for marker in ("nvidia", "cuda", "triton")):
            raise RuntimeError("A GPU package cannot enter this CPU-only wheel lock.")
        if name.lower() == "torch":
            if version != "2.8.0+cpu" or not path.name.endswith("cp312-cp312-win_amd64.whl"):
                raise RuntimeError("Torch must be the selected Windows x64 CPU wheel.")
            source = "https://download.pytorch.org/whl/cpu/torch/"
            with urllib.request.urlopen(source, timeout=30) as response:
                document = response.read().decode("utf-8")
            escaped = re.escape(path.name.replace("+", "%2B"))
            match = re.search(escaped + r"#sha256=([a-f0-9]{64})", document, re.IGNORECASE)
            if match is None:
                raise RuntimeError("Official PyTorch index does not expose the selected wheel hash.")
            expected = match[1].lower()
        else:
            source = f"https://pypi.org/pypi/{name}/{version}/json"
            with urllib.request.urlopen(source, timeout=30) as response:
                release = json.load(response)
            published = next(item for item in release["urls"] if item["filename"] == path.name)
            expected = published["digests"]["sha256"]
        actual = digest(path)
        if actual != expected:
            raise RuntimeError("Resolved wheel differs from publisher hash: " + path.name)
        licenses = []
        for member in archive.namelist():
            lowered = member.lower()
            if ".dist-info/" not in lowered or member.endswith("/") or not any(
                    marker in lowered for marker in ("license", "notice", "copying")):
                continue
            # Archive paths stay relative; no metadata archive can write outside its license directory.
            suffix = pathlib.PurePosixPath(member)
            if suffix.is_absolute() or ".." in suffix.parts:
                raise RuntimeError("Unsafe wheel license path.")
            destination = root / "licenses" / (name + "-" + version) / suffix
            destination.parent.mkdir(parents=True, exist_ok=True)
            content = archive.read(member)
            destination.write_bytes(content)
            licenses.append({"path": str(destination.relative_to(root)), "sha256": hashlib.sha256(content).hexdigest()})
        if not licenses and name.lower() == "tokenizers" and version == "0.22.2":
            # This published wheel omits license text; retain its matching release's official license.
            license_source = "https://raw.githubusercontent.com/huggingface/tokenizers/v0.22.2/LICENSE"
            with urllib.request.urlopen(license_source, timeout=30) as response:
                content = response.read()
            destination = root / "licenses" / "tokenizers-0.22.2" / "LICENSE.txt"
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(content)
            licenses.append({"path": str(destination.relative_to(root)), "sha256": hashlib.sha256(content).hexdigest(),
                             "source": license_source})
        return {"name": name, "version": version, "filename": path.name, "sha256": actual,
                "expectedSha256": expected, "source": source, "bytes": path.stat().st_size,
                "licenseExpression": metadata.get("License-Expression"), "licenseDeclaration": metadata.get("License"),
                "licenseClassifiers": [value for value in metadata.get_all("Classifier", []) if value.startswith("License ::")],
                "licenseFiles": licenses, "requiresDist": metadata.get_all("Requires-Dist", [])}


def main() -> None:
    root = pathlib.Path(sys.argv[1]).resolve()
    paths = sorted((root / "wheels").glob("*.whl"))
    if not paths:
        raise RuntimeError("Resolve complete wheels before creating a lock.")
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        records = list(pool.map(lambda path: inspect(path, root), paths))
    records.sort(key=lambda item: item["name"].lower())
    lock = "# Windows x64 / CPython3.12 / stock Laya0.3.20 / CPU-only\n" + "\n".join(
        f"{item['name']}=={item['version']} --hash=sha256:{item['sha256']}" for item in records) + "\n"
    (root / "requirements-lock.txt").write_text(lock, encoding="utf-8", newline="\n")
    (root / "wheel-provenance.txt").write_text(json.dumps(records, indent=2), encoding="utf-8")
    print(f"Verified {len(records)} complete wheel pins, publisher SHA-256 values and license provenance.")


if __name__ == "__main__":
    main()
