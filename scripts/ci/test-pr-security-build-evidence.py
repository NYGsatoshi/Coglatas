#!/usr/bin/env python3
"""Synthetic admission and fail-closed controls; not Docker runtime qualification."""

import copy
import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest

import pr_security_build_evidence as admission
from required_check_contract import _jobs

ROOT = Path(__file__).resolve().parents[2]


def security_steps():
    workflow = _jobs((ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8"))
    return {step["name"]: step for step in workflow["security-scan"]["steps"]}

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


    def test_actual_admission_workflow_command_rejects_corrupt_archive(self):
        # Execute the repository's actual workflow command with an isolated
        # synthetic checkout; do not use network, credentials or a live image.
        step = security_steps()["Admit Security build and prepare prebuilt image context"]
        helper = self.root / "scripts/ci/pr_security_build_evidence.py"
        helper.parent.mkdir(parents=True)
        helper.write_bytes(Path(admission.__file__).read_bytes())
        self.transport.rename(self.base / "security-dotnet-build")
        self.transport = self.base / "security-dotnet-build"
        self.archive = self.transport / "dotnet-release-build.tar"
        self.context = self.base / "security-runtime-context"
        digest = self.write_archive()
        environment = os.environ | {
            "RUNNER_TEMP": str(self.base), "GITHUB_SHA": self.source,
            "PRODUCER_SOURCE": self.source, "PRODUCER_TAR_DIGEST": digest,
        }
        with self.archive.open("ab") as stream:
            stream.write(b"corrupt")
        rejected = subprocess.run(["bash", "-e", "-o", "pipefail", "-c", step["run"]],
                                  cwd=self.root, env=environment, capture_output=True,
                                  text=True, check=False)
        self.assertNotEqual(rejected.returncode, 0)
        self.assertFalse(self.context.exists())
        self.assertFalse((self.root / admission.STAMP).exists())
        self.assertNotIn("Security build admitted:", rejected.stdout)
        self.assertEqual(self.write_archive(), digest)
        accepted = subprocess.run(["bash", "-e", "-o", "pipefail", "-c", step["run"]],
                                  cwd=self.root, env=environment, capture_output=True,
                                  text=True, check=False)
        self.assertEqual(accepted.returncode, 0, accepted.stderr)
        self.assertTrue(all((self.context / path).is_file() for path in admission.REQUIRED))


class SecurityWorkflowFailureTests(unittest.TestCase):
    def test_actual_required_job_keeps_admission_and_runtime_fail_closed(self):
        jobs = _jobs((ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8"))
        job = jobs["security-scan"]
        self.assertEqual(job["name"], "security-scan")
        self.assertEqual(job["needs"], "dotnet-build")
        self.assertEqual(job["if"], "${{ always() }}")
        steps = job["steps"]
        named = {step["name"]: step for step in steps}
        sequence = [
            "Require successful build producer",
            "Bind exact same-run Security build producer",
            "Download exact same-run Security build",
            "Admit Security build and prepare prebuilt image context",
            "Build reusable security runtime image",
            "Run isolated security runtime lanes in parallel",
        ]
        indices = [steps.index(named[name]) for name in sequence]
        self.assertEqual(indices, sorted(indices))
        for name in sequence:
            with self.subTest(step=name):
                self.assertNotIn("continue-on-error", named[name])
                if name != sequence[0]:
                    self.assertEqual(named[name]["if"], "needs.dotnet-build.outputs.security_compose == 'true'")
        self.assertNotIn("continue-on-error", job)
        download = named[sequence[2]]["with"]
        self.assertEqual(download["artifact-ids"], "${{ needs.dotnet-build.outputs.security_build_id }}")
        self.assertEqual(download["digest-mismatch"], "error")
        for option in ("github-token", "repository", "run-id"):
            self.assertNotIn(option, download)
        # The legacy AV-MIG-only path must not run on a failed runtime admission.
        legacy = "needs.dotnet-build.outputs.avmig_contract == 'true' && needs.dotnet-build.outputs.security_compose != 'true'"
        for name in ("Download redistributed .NET build for security contract",
                     "Restore redistributed .NET build for security contract"):
            self.assertEqual(named[name]["if"], legacy)
            self.assertNotIn("continue-on-error", named[name])
        self.assertEqual(named["Scan PR diff or current ref history with Gitleaks"].get("if"), None)

    def test_security_consumer_uploads_preserve_attempt_one_and_separate_retries(self):
        steps = security_steps()
        expected = {
            "Upload OpenAPI 3.1 contract": (
                "openapi-3.1-contract",
                "needs.dotnet-build.outputs.avmig_contract == 'true'",
                "artifacts/openapi/coglatas-openapi.json",
                "error", False,
            ),
            "Upload SEC-06 sanitized ZAP evidence": (
                "sec06-zap-evidence",
                "always() && needs.dotnet-build.outputs.security_compose == 'true'",
                "artifacts/security/zap/\nartifacts/security/sec05-authorization-negative-matrix.json\nartifacts/security/schemathesis/\n",
                "error", False,
            ),
            "Upload security reports on failure": (
                "security-scan-reports",
                "failure()",
                "dotnet-vulnerable-packages.txt\ntrivy-filesystem-report.txt\ngitleaks-report.json\nartifacts/security/schemathesis/\nartifacts/security/zap/\n",
                "warn", True,
            ),
        }
        uploads = {name: step for name, step in steps.items()
                   if step.get("uses", "").startswith("actions/upload-artifact@")}
        self.assertEqual(set(uploads), set(expected))
        for name, (artifact, condition, paths, missing, continue_on_error) in expected.items():
            with self.subTest(step=name):
                step = uploads[name]
                self.assertEqual(step["if"], condition)
                if continue_on_error:
                    self.assertEqual(step["continue-on-error"], "true")
                else:
                    self.assertNotIn("continue-on-error", step)
                self.assertEqual(step["uses"], "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a")
                self.assertEqual(step["with"]["name"],
                                 "${{ github.run_attempt == '1' && '" + artifact
                                 + "' || format('" + artifact + "-attempt-{0}', github.run_attempt) }}")
                self.assertEqual(step["with"]["path"].splitlines(), paths.splitlines())
                self.assertEqual(step["with"]["if-no-files-found"], missing)
                self.assertEqual(step["with"]["retention-days"], "7")
                self.assertNotIn("overwrite", step["with"])

    def test_actual_parallel_workflow_command_propagates_each_lane_failure(self):
        step = security_steps()["Run isolated security runtime lanes in parallel"]
        for stage in ("none", "sec05", "sec04", "sec06"):
            with self.subTest(stage=stage), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                scripts = root / "scripts/ci"
                scripts.mkdir(parents=True)
                for name in ("run-security-runtime-parallel.sh", "parallel-lane-lib.sh"):
                    (scripts / name).write_bytes((ROOT / "scripts/ci" / name).read_bytes())
                # Only the leaf smoke process is simulated. The checked-in
                # parallel runner, wait logic, and actual YAML command execute.
                (scripts / "run-security-runtime-smoke.sh").write_text(
                    '#!/usr/bin/env bash\n'
                    'set -eu\n'
                    'printf "%s %s %s\\n" "${COGLATAS_SECURITY_CI_PROJECT##*-}" "$1" '
                    '"${COGLATAS_SECURITY_RUNTIME_FAILED:-unset}" >> "$TRACE"\n'
                    'if [[ "$1" == "$FAIL_STAGE" ]]; then exit 23; fi\n',
                    encoding="utf-8")
                trace = root / "trace"
                environment = os.environ | {
                    "RUNNER_TEMP": temporary, "CI_PARALLEL_LOG_DIR": str(root / "logs"),
                    "COGLATAS_SECURITY_CI_PASSWORD": "synthetic-fixture",
                    "GITHUB_RUN_ID": "42", "GITHUB_RUN_ATTEMPT": "1",
                    "TRACE": str(trace), "FAIL_STAGE": stage,
                }
                result = subprocess.run(["bash", "-e", "-o", "pipefail", "-c", step["run"]],
                                        cwd=root, env=environment, capture_output=True,
                                        text=True, check=False, timeout=30)
                self.assertEqual(result.returncode, 0 if stage == "none" else 1,
                                 result.stdout + result.stderr)
                records = set(trace.read_text(encoding="utf-8").splitlines())
                failed_lane = {"sec05": "core", "sec04": "schemathesis", "sec06": "zap"}.get(stage)
                for lane in ("core", "schemathesis", "zap"):
                    self.assertIn(f"{lane} prepare unset", records)
                    self.assertIn(f"{lane} sec03 unset", records)
                    self.assertIn(f"{lane} cleanup {'true' if lane == failed_lane else 'false'}", records)
                for lane, terminal in (("core", "sec05"), ("schemathesis", "sec04"), ("zap", "sec06")):
                    self.assertIn(f"{lane} {terminal} unset", records)
                self.assertEqual("All selected parallel CI lanes passed." in result.stdout, stage == "none")
                if stage != "none":
                    self.assertIn("One or more parallel CI lanes failed.", result.stdout)


if __name__ == "__main__":
    unittest.main()
