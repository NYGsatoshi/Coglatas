#!/usr/bin/env python3
"""Synthetic admission and fail-closed controls; not Docker runtime qualification."""

import copy
import hashlib
import io
import json
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest

import pr_security_build_evidence as admission

SOURCE = "a" * 40
HEAD = "b" * 40
DIGEST = "c" * 64
TIME_START = "2026-01-01T00:00:00Z"
TIME_UPLOAD = "2026-01-01T00:01:00Z"
TIME_END = "2026-01-01T00:02:00Z"


def fixture():
    expected = dict(source=SOURCE, checkout=SOURCE, platform="Linux/X64",
                    consumer_platform="Linux/X64", sdk="11.0.100",
                    pinned_sdk="11.0.100", image_sdk="11.0.100",
                    event="pull_request", event_head=HEAD, repository="owner/repo",
                    repository_id=1, run_id=2, attempt=2, producer_attempt=1,
                    artifact_id=3, zip_digest=DIGEST)
    run = dict(id=2, event="pull_request", path=admission.WORKFLOW, run_attempt=2,
               name="PR CI", repository=dict(full_name="owner/repo", id=1),
               head_repository=dict(id=1), head_sha=HEAD, head_branch="candidate")
    producer = dict(id=4, name=admission.PRODUCER, run_id=2, run_attempt=1,
                    head_sha=HEAD, workflow_name="PR CI", status="completed",
                    conclusion="success", labels=["ubuntu-24.04"], started_at=TIME_START,
                    completed_at=TIME_END, steps=[dict(
                        name="Publish shared .NET build artifact", status="completed",
                        conclusion="success", started_at=TIME_UPLOAD, completed_at=TIME_UPLOAD)])
    jobs = dict(total_count=1, jobs=[producer])
    artifact = dict(id=3, name="dotnet-release-build", expired=False, size_in_bytes=4096,
                    digest="sha256:" + DIGEST, created_at=TIME_UPLOAD, workflow_run=dict(
                        id=2, repository_id=1, head_repository_id=1, head_sha=HEAD,
                        head_branch="candidate"))
    return run, jobs, artifact, expected


class MetadataTests(unittest.TestCase):
    def test_valid_producing_attempt_even_after_consumer_retry(self):
        self.assertEqual(4, admission.verify_metadata(*fixture()))

    def test_valid_merge_group(self):
        run, jobs, artifact, expected = fixture()
        run["event"] = expected["event"] = "merge_group"
        expected["event_head"] = SOURCE
        run["head_sha"] = jobs["jobs"][0]["head_sha"] = artifact["workflow_run"]["head_sha"] = SOURCE
        self.assertEqual(4, admission.verify_metadata(run, jobs, artifact, expected))

    def test_wrong_candidate_sdk_platform_workflow_attempt_digest_and_producer_fail(self):
        changes = (
            (3, ("source",), HEAD), (3, ("pinned_sdk",), "10.0.100"),
            (3, ("image_sdk",), "10.0.100"), (3, ("platform",), "Linux/ARM64"),
            (0, ("path",), ".github/workflows/other.yml"),
            (0, ("run_attempt",), 3), (0, ("head_sha",), "d" * 40),
            (1, ("jobs", 0, "run_attempt"), 2), (1, ("jobs", 0, "conclusion"), "failure"),
            (1, ("jobs", 0, "name"), "Other job"), (1, ("total_count",), 2),
            (1, ("jobs", 0, "steps", 0, "conclusion"), "failure"),
            (2, ("id",), 99), (2, ("digest",), "sha256:" + "d" * 64),
            (2, ("expired",), True), (2, ("workflow_run", "id"), 99),
            (2, ("created_at",), TIME_END), (3, ("producer_attempt",), 3),
        )
        for index, keys, value in changes:
            with self.subTest(index=index, keys=keys):
                data = copy.deepcopy(fixture())
                target = data[index]
                for key in keys[:-1]:
                    target = target[key]
                target[keys[-1]] = value
                with self.assertRaises(ValueError):
                    admission.verify_metadata(*data)

    def test_missing_and_duplicate_producer(self):
        run, jobs, artifact, expected = fixture()
        for rows in ([], jobs["jobs"] * 2):
            with self.subTest(count=len(rows)):
                with self.assertRaises(ValueError):
                    admission.verify_metadata(run, dict(total_count=len(rows), jobs=rows),
                                              artifact, expected)


class ArchiveTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.root = self.base / "repository"
        self.root.mkdir()
        self.transport = self.base / "transport"
        self.transport.mkdir()
        self.context = self.base / "context"
        self.archive = self.transport / "dotnet-release-build.tar"
        for project in ("Coglatas.Web", "Coglatas.Infrastructure"):
            directory = self.root / "src" / project
            directory.mkdir(parents=True)
            (directory / (project + ".csproj")).write_text("<Project/>", encoding="utf-8")
            (directory / "packages.lock.json").write_text("{}", encoding="utf-8")
        (self.root / ".config").mkdir()
        (self.root / ".config/dotnet-tools.json").write_text("{}", encoding="utf-8")
        (self.root / "global.json").write_text(json.dumps({"sdk": {"version": "11.0.100"}}))
        (self.root / "Coglatas.slnx").write_text("<Solution/>")
        for args in (("init", "-q"), ("add", "."), ("-c", "user.name=Fixture", "-c",
                     "user.email=fixture@example.invalid", "commit", "-qm", "fixture")):
            subprocess.run(["/usr/bin/git", "-C", str(self.root), *args], check=True)
        self.source = admission.git(self.root, "rev-parse", "HEAD").decode().strip()
        (self.transport / "source-sha").write_text(self.source + "\n", encoding="utf-8")

    def write_archive(self, extra=None, missing=None, source=None):
        files = {name: b"synthetic assembly or metadata" for name in admission.REQUIRED}
        files[admission.STAMP] = ((source or self.source) + "\n").encode()
        files["src/Coglatas.Web/obj/project.assets.json"] = b"{}"
        if missing:
            del files[missing]
        with tarfile.open(self.archive, "w") as archive:
            for name, value in files.items():
                member = tarfile.TarInfo(name)
                member.size = len(value)
                archive.addfile(member, io.BytesIO(value))
            if extra:
                archive.addfile(extra, io.BytesIO(b"") if extra.isfile() else None)
        return hashlib.sha256(self.archive.read_bytes()).hexdigest()

    def restore(self, digest):
        admission.restore(self.root, self.transport, self.context, self.source, digest)

    def test_valid_build_uses_exact_outputs_and_tracked_source_not_obj_or_untracked_files(self):
        digest = self.write_archive()
        (self.root / "src/Coglatas.Web/untracked.txt").write_text("not part of candidate")
        self.restore(digest)
        for name in admission.REQUIRED:
            self.assertEqual((self.root / name).read_bytes(), (self.context / name).read_bytes())
        self.assertFalse((self.context / "src/Coglatas.Web/obj").exists())
        self.assertFalse((self.context / "src/Coglatas.Web/untracked.txt").exists())
        self.assertTrue((self.context / "src/Coglatas.Web/packages.lock.json").is_file())

    def test_missing_archive_rejected(self):
        with self.assertRaises(ValueError):
            self.restore(DIGEST)
        self.assertFalse(self.context.exists())

    def test_corrupted_archive_rejected_before_extraction(self):
        digest = self.write_archive()
        with self.archive.open("ab") as stream:
            stream.write(b"changed")
        with self.assertRaises(ValueError):
            self.restore(digest)
        self.assertFalse((self.root / admission.STAMP).exists())

    def test_wrong_candidate_and_missing_release_outputs_rejected(self):
        for options in ({"source": HEAD}, {"missing": sorted(admission.REQUIRED)[0]}):
            with self.subTest(options=options):
                with self.assertRaises(ValueError):
                    self.restore(self.write_archive(**options))
                self.assertFalse(self.context.exists())

    def test_unexpected_duplicate_and_nonregular_members_rejected(self):
        link = tarfile.TarInfo("src/Coglatas.Web/bin/Release/unexpected-link")
        link.type = tarfile.SYMTYPE
        link.linkname = "not-admitted"
        for member in (tarfile.TarInfo("README.md"), tarfile.TarInfo(admission.STAMP), link):
            with self.subTest(member=member.name):
                with self.assertRaises(ValueError):
                    self.restore(self.write_archive(extra=member))
                self.assertFalse(self.context.exists())

    def test_existing_output_rejected(self):
        digest = self.write_archive()
        (self.root / "src/Coglatas.Web/obj").mkdir()
        with self.assertRaises(ValueError):
            self.restore(digest)
        self.assertFalse(self.context.exists())


if __name__ == "__main__":
    unittest.main()
