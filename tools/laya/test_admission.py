"""Small deterministic admission fixtures; no model, GPU, or service is started."""
from __future__ import annotations

import base64
import csv
import hashlib
import importlib.util
import io
import pathlib
import shutil
import tempfile
import unittest
import zipfile

RUNNER_PATH = pathlib.Path(__file__).with_name("runner.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("owned_laya_runner", RUNNER_PATH)
RUNNER = importlib.util.module_from_spec(SPECIFICATION)
exec(compile(RUNNER_PATH.read_bytes(), str(RUNNER_PATH), "exec"), RUNNER.__dict__)


class AdmissionFixtures(unittest.TestCase):
    def setUp(self) -> None:
        self.staging = RUNNER_PATH.parents[2] / ".runtime/laya-stock"
        self.staging.mkdir(parents=True, exist_ok=True)
        self.root = pathlib.Path(tempfile.mkdtemp(prefix="admission-fixture-", dir=self.staging)).resolve()
        self.site = self.root / "venv/Lib/site-packages"
        self.site.mkdir(parents=True)
        self.wheels = self.root / "wheels"
        self.wheels.mkdir()
        self.distribution = "fixture-1.0.dist-info"
        self.contents = {"fixture/__init__.py": b"VALUE = 1\n",
                         self.distribution + "/METADATA": b"Metadata-Version: 2.1\nName: fixture\nVersion: 1.0\n"}
        self.build()

    def tearDown(self) -> None:
        if not self.root.is_relative_to(self.staging.resolve()) or not self.root.name.startswith("admission-fixture-"):
            raise RuntimeError("Fixture cleanup escaped the owned staging root.")
        shutil.rmtree(self.root)

    def build(self) -> None:
        output = io.StringIO(newline="")
        writer = csv.writer(output)
        for name, content in self.contents.items():
            sha = base64.urlsafe_b64encode(hashlib.sha256(content).digest()).decode("ascii").rstrip("=")
            writer.writerow([name, "sha256=" + sha, len(content)])
        writer.writerow([self.distribution + "/RECORD", "", ""])
        record = output.getvalue().encode("utf-8")
        wheel = self.wheels / "fixture-1.0-py3-none-any.whl"
        with zipfile.ZipFile(wheel, "w") as archive:
            for name, content in self.contents.items():
                archive.writestr(name, content)
                if ".." not in pathlib.PurePosixPath(name).parts:
                    target = self.site / name
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes(content)
            archive.writestr(self.distribution + "/RECORD", record)
        (self.site / self.distribution / "RECORD").write_bytes(record)
        (self.site / self.distribution / "INSTALLER").write_bytes(b"pip\n")
        (self.site / self.distribution / "REQUESTED").write_bytes(b"")
        (self.root / "requirements-lock.txt").write_text(
            "fixture==1.0 --hash=sha256:" + RUNNER.digest(wheel) + "\n", encoding="utf-8")

    def rejected(self, code: str) -> None:
        with self.assertRaisesRegex(RUNNER.Rejected, "^" + code + "$"):
            RUNNER.installed_identity(self.root)

    def test_exact_publisher_bound_files_pass(self) -> None:
        versions, identity = RUNNER.installed_identity(self.root)
        self.assertEqual({"fixture": "1.0"}, versions)
        self.assertEqual(64, len(identity))

    def test_changed_source_fails_even_with_forged_installed_record(self) -> None:
        (self.site / "fixture/__init__.py").write_bytes(b"VALUE = 2\n")
        (self.site / self.distribution / "RECORD").write_text("forged,sha256=arbitrary,10\n")
        self.rejected("installed-file-integrity-mismatch")

    def test_untracked_pth_is_not_admitted(self) -> None:
        (self.site / "surprise.pth").write_text("import surprise\n")
        self.rejected("unexpected-installed-file")

    def test_generated_metadata_must_match_pip(self) -> None:
        (self.site / self.distribution / "INSTALLER").write_bytes(b"changed\n")
        self.rejected("installed-metadata-mismatch")

    def test_generated_bytecode_removed_before_import(self) -> None:
        cached = self.site / "fixture/__pycache__/__init__.cpython-312.pyc"
        cached.parent.mkdir()
        cached.write_bytes(b"untrusted-generated-cache")
        RUNNER.installed_identity(self.root)
        self.assertFalse(cached.exists())

    def test_bytecode_without_verified_source_is_rejected(self) -> None:
        cached = self.site / "fixture/__pycache__/surprise.cpython-312.pyc"
        cached.parent.mkdir()
        cached.write_bytes(b"untracked")
        self.rejected("unexpected-installed-bytecode")

    def test_missing_installed_file_is_rejected(self) -> None:
        (self.site / "fixture/__init__.py").unlink()
        self.rejected("missing-installed-file")

    def test_changed_wheel_is_rejected(self) -> None:
        with zipfile.ZipFile(self.wheels / "fixture-1.0-py3-none-any.whl", "a") as archive:
            archive.writestr("surprise.py", b"VALUE = 9\n")
        self.rejected("dependency-wheel-integrity-mismatch")

    def test_unsafe_wheel_record_is_rejected(self) -> None:
        self.contents["../escape.py"] = b"VALUE = 9\n"
        self.build()
        self.rejected("unsafe-wheel-path")

    def test_checkpoint_extra_tokenizer_input_is_rejected(self) -> None:
        checkpoint = self.root / "checkpoint"
        for name in RUNNER.INPUTS:
            target = checkpoint / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(name.encode("utf-8"))
        self.assertEqual(64, len(RUNNER.tree_identity(checkpoint)))
        (checkpoint / "tokenizer/added_tokens.json").write_bytes(b"{}")
        with self.assertRaisesRegex(RUNNER.Rejected, "^checkpoint-file-set-mismatch$"):
            RUNNER.tree_identity(checkpoint)


if __name__ == "__main__":
    unittest.main()
