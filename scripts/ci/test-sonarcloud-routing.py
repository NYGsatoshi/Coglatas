#!/usr/bin/env python3
"""Regression controls for the credentialed SonarCloud push/PR routing boundary."""

from __future__ import annotations

import ast
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = ROOT / ".github" / "workflows" / "sonarcloud-ci.yml"
REPOSITORY = "Coglatate/Coglatas"
REPOSITORY_ID = "1261244608"
OWNER_ID = "362703801"
MAINTAINER_ID = "285141121"
BRANCH = "fix/sonarcloud-ci-based-20261027"
SHA = "a" * 40


def routing_shell() -> str:
    """Read the *actual* inline routing shell rather than a duplicated fixture."""
    lines = WORKFLOW.read_text(encoding="utf-8").splitlines()
    anchor = "      - name: Resolve main or exact same-repository PR"
    index = lines.index(anchor)
    start = next(
        i for i in range(index + 1, len(lines)) if lines[i] == "        run: |"
    )
    script = []
    for line in lines[start + 1 :]:
        if line.startswith("          "):
            script.append(line[10:])
        elif not line.strip():
            script.append("")
        else:
            break
    if not script or not any("jq -c" in line for line in script):
        raise AssertionError("Could not find the canonical GH API/JQ routing block")
    return "\n".join(script) + "\n"


def pull(*, number: int = 1470, head_repo: str = REPOSITORY,
         base_repo: str = REPOSITORY, head_branch: str = BRANCH,
         head_sha: str = SHA, base_branch: str = "main",
         state: str = "open", head_repo_id: int = int(REPOSITORY_ID),
         base_repo_id: int = int(REPOSITORY_ID)) -> dict:
    return {
        "number": number,
        "state": state,
        "base": {"ref": base_branch, "repo": {"full_name": base_repo, "id": base_repo_id}},
        "head": {
            "ref": head_branch,
            "sha": head_sha,
            "repo": {"full_name": head_repo, "id": head_repo_id},
        },
    }



def python_unit_body(tree):
    imports = [alias.name for node in tree.body if isinstance(node, ast.Import) for alias in node.names]
    imports += [node.module or "" for node in tree.body if isinstance(node, ast.ImportFrom)]
    framework = any(name in {"unittest", "pytest"} or name.startswith("unittest.") for name in imports)
    methods = any(isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) and node.name.startswith("test_") for node in ast.walk(tree))
    return framework and methods


def python_import_stems(tree):
    modules = set()
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            modules.update(alias.name.split(".")[-1] for alias in node.names)
        elif isinstance(node, ast.ImportFrom):
            modules.add((node.module or "").split(".")[-1])
            modules.update(alias.name.split(".")[-1] for alias in node.names)
    return modules



class SonarCloudRoutingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.script = routing_shell()

    def invoke(self, prs: list[dict] | str, *, branch: str = BRANCH,
               sha: str = SHA, actor_id: str = MAINTAINER_ID,
               repository: str = REPOSITORY, repository_id: str = REPOSITORY_ID,
               owner_id: str = OWNER_ID,
               project_key: str = "test_project",
               organization_key: str = "test-org") -> tuple[subprocess.CompletedProcess[str], dict[str, str]]:
        with tempfile.TemporaryDirectory() as work:
            folder = Path(work)
            payload = folder / "prs.json"
            payload.write_text(
                prs if isinstance(prs, str) else json.dumps(prs),
                encoding="utf-8",
            )
            output = folder / "github-output"
            command = folder / "gh"
            command.write_text(
                '#!/usr/bin/env bash\nset -euo pipefail\n'
                'printf "%s\\n" "$@" | grep -Fxq -- "/repos/$TARGET_REPOSITORY/pulls"\n'
                'printf "%s\\n" "$@" | grep -Fxq -- "head=$GITHUB_REPOSITORY_OWNER:$TARGET_BRANCH"\n'
                'cat "$MOCK_PR_DATA"\n',
                encoding="utf-8",
            )
            command.chmod(0o755)
            env = os.environ | {
                "PATH": f"{folder}:{os.environ['PATH']}",
                "MOCK_PR_DATA": str(payload),
                "TARGET_REPOSITORY": repository,
                "GITHUB_REPOSITORY_OWNER": repository.split("/", 1)[0],
                "GITHUB_REPOSITORY_ID": repository_id,
                "GITHUB_REPOSITORY_OWNER_ID": owner_id,
                "TARGET_BRANCH": branch,
                "TARGET_SHA": sha,
                "GITHUB_ACTOR_ID": actor_id,
                "PROJECT_KEY": project_key,
                "ORGANIZATION_KEY": organization_key,
                "GITHUB_OUTPUT": str(output),
            }
            result = subprocess.run(
                ["bash", "-euo", "pipefail", "-c", self.script],
                text=True,
                capture_output=True,
                env=env,
                timeout=15,
                check=False,
            )
            values = {}
            if output.exists():
                for line in output.read_text(encoding="utf-8").splitlines():
                    key, value = line.split("=", 1)
                    values[key] = value
            return result, values

    def test_main_push_is_scanned_without_pr_lookup(self) -> None:
        result, values = self.invoke("not json", branch="main", actor_id="900000001")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(values, {"should_scan": "true", "analysis_kind": "main"})

    def test_designated_maintainer_pushed_matching_org_pr(self) -> None:
        result, values = self.invoke([pull()])
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(
            values,
            {
                "should_scan": "true",
                "analysis_kind": "pull_request",
                "pr_number": "1470",
                "pr_branch": BRANCH,
                "pr_base": "main",
            },
        )

    def test_no_pr_is_not_a_scan(self) -> None:
        result, values = self.invoke([])
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(values, {"should_scan": "false"})

    def test_fork_head_is_excluded(self) -> None:
        result, values = self.invoke([pull(head_repo="someone/fork")])
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(values, {"should_scan": "false"})

    def test_stale_revision_is_excluded(self) -> None:
        result, values = self.invoke([pull(head_sha="b" * 40)])
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(values, {"should_scan": "false"})

    def test_different_pr_branch_is_excluded(self) -> None:
        result, values = self.invoke([pull(head_branch="wrong-branch")])
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(values, {"should_scan": "false"})

    def test_wrong_base_branch_and_repo_are_excluded(self) -> None:
        for item in (
            pull(base_branch="develop"),
            pull(base_repo="someone/other"),
            pull(state="closed"),
        ):
            with self.subTest(item=item):
                result, values = self.invoke([item])
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(values, {"should_scan": "false"})

    def test_bot_pushed_pr_is_not_given_analysis_credentials(self) -> None:
        result, values = self.invoke([pull()], actor_id="900000001")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(values, {"should_scan": "false"})

    def test_wrong_repo_fails_closed(self) -> None:
        result, values = self.invoke([pull()], repository_id="900000002")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(values, {})

    def test_other_actor_branch_push_skips_before_pr_lookup(self) -> None:
        result, values = self.invoke("not json", actor_id="900000001")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(values, {"should_scan": "false"})

    def test_wrong_repo_or_owner_fails_closed_even_on_main(self) -> None:
        for identity in ({"repository_id": "1"}, {"owner_id": "1"}):
            with self.subTest(identity=identity):
                result, values = self.invoke("not json", branch="main", **identity)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(values, {})

    def test_matching_names_with_wrong_repository_ids_are_excluded(self) -> None:
        for key in ("base", "head"):
            for identity in (1, True, REPOSITORY_ID, None):
                with self.subTest(key=key, identity=identity):
                    item = pull()
                    item[key]["repo"]["id"] = identity
                    result, values = self.invoke([item])
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(values, {"should_scan": "false"})

    def test_removed_pr_head_repository_is_excluded(self) -> None:
        item = pull()
        item["head"]["repo"] = None
        result, values = self.invoke([item])
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(values, {"should_scan": "false"})

    def test_downstream_jobs_pin_repository_and_owner_ids(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        for job in ("windows-dotnet", "python-native-lanes", "python-coverage",
                    "javascript-coverage", "angular-native-lanes", "angular-coverage",
                    "dotnet-shard-coverage", "sonarcloud"):
            with self.subTest(job=job):
                block = workflow.split(f"\n  {job}:\n", 1)[1].split("\n    runs-on:", 1)[0]
                self.assertIn(
                    f"if: needs.target.outputs.should_scan == 'true' && github.repository_id == '{REPOSITORY_ID}'"
                    f" && github.repository_owner_id == '{OWNER_ID}'",
                    block,
                )

    def test_two_matching_prs_fail_closed(self) -> None:
        result, values = self.invoke([pull(), pull(number=1471)])
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(values, {})

    def test_invalid_api_response_fails_closed(self) -> None:
        result, values = self.invoke("not-json")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(values, {})

    def test_main_without_project_key_fails_closed(self) -> None:
        result, values = self.invoke([], branch="main", project_key="")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("SONAR_PROJECT_KEY", result.stdout)
        self.assertEqual(values, {})

    def test_pr_without_organization_key_fails_closed(self) -> None:
        result, values = self.invoke([pull()], organization_key="")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("SONAR_ORGANIZATION", result.stdout)
        self.assertEqual(values, {})

    def test_all_native_proof_jobs_pin_transferred_repository_identity(self) -> None:
        for filename in ("sonar-dotnet-shard-proof.yml", "sonar-python-shard-proof.yml",
                         "sonar-angular-shard-proof.yml", "sonar-openapi-reproduction.yml"):
            with self.subTest(workflow=filename):
                proof = (ROOT / ".github/workflows" / filename).read_text(encoding="utf-8")
                self.assertIn(f"github.repository_id == '{REPOSITORY_ID}'", proof)
                self.assertIn(f"github.repository_owner_id == '{OWNER_ID}'", proof)
                self.assertIn("github.event.pull_request.head.repo.full_name == github.repository", proof)
                self.assertIn("github.event.pull_request.head.repo.id == github.repository_id", proof)
                self.assertNotIn("github.repository ==", proof)
                self.assertNotIn("SONAR_TOKEN", proof)
                self.assertNotIn("secrets.", proof)

    def test_python_proof_routes_shared_xml_parser_and_staging_changes(self) -> None:
        proof = (ROOT / ".github/workflows/sonar-python-shard-proof.yml").read_text(encoding="utf-8")
        self.assertIn('      - "scripts/ci/ci_safe_xml.py"', proof)
        self.assertIn('      - "scripts/ci/*sonar-openapi-reproduction.py"', proof)
        self.assertIn("startsWith(github.head_ref, 'ci/sonar-coverage-sharding-main-sync-')", proof)
        self.assertIn("sys.path.insert(0, str(Path('scripts/ci').resolve()))", proof)
        verifier = (ROOT / "scripts/ci/verify-sonar-python-sharding.py").read_text(encoding="utf-8")
        self.assertIn("from ci_safe_xml import parse_xml_file", verifier)
        self.assertIn("root = parse_xml_file(path)", verifier)
        self.assertNotIn("ET.parse(path)", verifier)

    def test_coverage_exclusions_are_limited_to_ci_test_code(self) -> None:
        properties = (ROOT / ".sonarcloud.properties").read_text(encoding="utf-8")
        settings = dict(
            line.split("=", 1) for line in properties.splitlines()
            if line and not line.startswith("#") and "=" in line
        )
        self.assertEqual(
            settings.get("sonar.coverage.exclusions"),
            'scripts/ci/test-*.py,**/*.node-test.mjs,deploy/sakura/test_*.py,scripts/ci/qodana-packets/test_*.py,scripts/ci/test_audit_*.py,scripts/ci/test_av_mig_contract_boundary_*.py,scripts/ci/test_github_*.py,scripts/ci/test_nuget_*.py,scripts/ci/test_sec*.py,scripts/ci/test_specification_*.py,scripts/ci/test_verify_*.py,scripts/quality/test_*.py,tests/ci/test_*.py,scripts/security/test-schemathesis-input-attribution.py,tests/ci/test_restore_data_dependency_advisor.mjs,tests/ci/synthetic-trigger-catalog.postgres-test.mjs',
            "Do not exempt production code from the Quality Gate coverage metric.",
        )
        self.assertNotIn(
            "sonar.issue.ignore.multicriteria", settings,
            "Keep the reviewed Docker rule exception in SonarCloud project settings.",
        )

    def test_recovery_native_test_body_classification_preserves_operational_sources(self) -> None:
        import fnmatch
        settings = dict(line.split("=", 1) for line in (ROOT / ".sonarcloud.properties").read_text().splitlines()
                        if line and not line.startswith("#") and "=" in line)
        patterns = settings["sonar.coverage.exclusions"].split(",")
        body = "tests/ci/synthetic-trigger-catalog.postgres-test.mjs"
        self.assertIn(body, patterns)
        self.assertIn("from 'node:test'", (ROOT / body).read_text())
        workflow = WORKFLOW.read_text()
        self.assertIn("--test-coverage-exclude='**/" + body + "'", workflow)
        self.assertIn("--test-coverage-exclude='**/scripts/security/zap-attribution.test.cjs'", workflow)
        self.assertIn("            " + body + " \\", workflow)
        self.assertIn("            scripts/security/zap-attribution.test.cjs \\", workflow)
        for source in ["scripts/ci/synthetic-trigger-catalog.mjs", "scripts/ci/run-synthetic-logical-recovery.mjs",
                       "scripts/ci/synthetic-logical-recovery-receipt.mjs", "scripts/security/zap-attribution.cjs"]:
            self.assertFalse(any(fnmatch.fnmatchcase(source, pattern) for pattern in patterns), source)

    def test_schemathesis_coverage_exception_is_only_live_unit_test_body(self) -> None:
        relative = "scripts/security/test-schemathesis-input-attribution.py"
        path = ROOT / relative
        self.assertTrue(path.is_file())
        self.assertFalse(path.is_symlink())
        tree = ast.parse(path.read_text(encoding="utf-8"))
        classes = [node for node in tree.body if isinstance(node, ast.ClassDef)]
        self.assertTrue(classes)
        self.assertTrue(all(
            len(node.bases) == 1
            and isinstance(node.bases[0], ast.Attribute)
            and isinstance(node.bases[0].value, ast.Name)
            and node.bases[0].value.id == "unittest"
            and node.bases[0].attr == "TestCase"
            for node in classes
        ))
        self.assertFalse(any(
            isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))
            for node in tree.body
        ))
        tests = [method for node in classes for method in node.body
                 if isinstance(method, ast.FunctionDef)
                 and method.name.startswith("test_")]
        self.assertEqual(len(tests), 28)
        runner = (ROOT / "scripts/security/schemathesis-runner.sh").read_text(
            encoding="utf-8"
        )
        self.assertIn("/work/" + relative, runner)

    def test_scanner_imports_the_narrow_coverage_scope(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        self.assertIn(
            "sonar.sourceEncoding|sonar.exclusions|sonar.cpd.exclusions"
            "|sonar.coverage.exclusions)", workflow
        )


class SonarSourceScopeTests(unittest.TestCase):
    def ignored(self, paths: list[str], *, ignore_case: bool = False) -> set[str]:
        result = subprocess.run(
            ["git", "-c", f"core.ignorecase={str(ignore_case).lower()}",
             "-c", "core.excludesFile=", "check-ignore", "--no-index", "--stdin", "-z"],
            cwd=ROOT, input=b"\0".join(p.encode("utf-8") for p in paths) + b"\0",
            capture_output=True,
            check=False,
        )
        self.assertIn(result.returncode, (0, 1), result.stderr.decode("utf-8"))
        return {p.decode("utf-8") for p in result.stdout.split(b"\0") if p}

    def test_application_artifact_sources_remain_visible(self) -> None:
        result = subprocess.run(
            ["git", "ls-files", "--", "frontend/src/app/features/artifacts",
             "src/Coglatas.Application/Artifacts", "tests/Coglatas.Tests/Artifacts"],
            cwd=ROOT, text=True, capture_output=True, check=True,
        )
        paths = result.stdout.splitlines()
        self.assertGreaterEqual(len(paths), 20, "Source controls must not be vacuous.")
        for ignore_case in (False, True):
            with self.subTest(ignore_case=ignore_case):
                self.assertEqual(self.ignored(paths, ignore_case=ignore_case), set())

    def test_generated_and_sensitive_paths_remain_ignored(self) -> None:
        paths = ["artifacts/sonar-dotnet/verified.opencover.xml",
                 "nested-job/artifacts/private-evidence.json", ".env",
                 "frontend/src/app/features/artifacts/private.pfx",
                 "frontend/src/app/features/artifacts/.env", "nested/id_rsa"]
        for ignore_case in (False, True):
            with self.subTest(ignore_case=ignore_case):
                self.assertEqual(self.ignored(paths, ignore_case=ignore_case), set(paths))

    def test_regression_dependencies_and_measurement_precede_credentials(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        begin = workflow.index("      - name: Begin pinned SonarCloud analysis")
        for name in (
            "Measure existing CI regression controls without analysis credentials",
            "Install existing reporter dependencies without analysis credentials",
            "Measure existing Functional and roster Node controls before credentials",
            "Qualify existing private output CLI imports without coverage",
        ):
            start = workflow.index("      - name: " + name)
            end = workflow.find("\n      - name:", start + 1)
            block = workflow[start:end]
            self.assertLess(start, begin)
            self.assertNotIn("SONAR_TOKEN", block)
            self.assertNotIn("secrets.", block)
        self.assertIn("run: bash scripts/ci/npm-ci-retry.sh .", workflow[:begin])

    def test_subprocess_measurement_is_confined_before_credentials(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        start = workflow.index("      - name: Measure existing CI regression controls without analysis credentials")
        end = workflow.index("\n      - name:", start + 1)
        block = workflow[start:end]
        self.assertIn('collect --lane "$PROOF_LANE"', block)
        self.assertNotIn("GITHUB_ENV", block)
        self.assertNotIn("SONAR_TOKEN", block)
        canonical = (ROOT / "scripts/ci/sonar-python-controls.sh").read_text(encoding="utf-8")
        collector = (ROOT / "scripts/ci/verify-sonar-python-sharding.py").read_text(encoding="utf-8")
        self.assertNotIn("GITHUB_ENV", canonical)
        self.assertNotIn("GITHUB_ENV", collector)
        self.assertIn('env["SONAR_PYTHON_SOURCE_ROOT"] = str(root)', collector)
        self.assertIn('env.pop("COVERAGE_PROCESS_START", None)', collector)
        self.assertNotIn("export COVERAGE_PROCESS_START", canonical)
        self.assertNotIn("export PYTHONPATH", canonical)
        self.assertIn('COVERAGE_PROCESS_START="$COVERAGE_RCFILE"', canonical)
        self.assertIn('sonar-python-coverage-bootstrap:$PYTHONPATH', canonical)
        self.assertIn('python3 -B -m coverage run "$control"', canonical)
        self.assertLess(collector.index("subprocess.run(command(control, dispatch)"),
                        collector.index('native_coverage("combine", env=env)'))
        for control in (
            "test-sonar-python-process-coverage.py", "test-workspace-icon-disclosure-policy.py",
            "scripts/ci/test_sec_arch_evidence.py", "scripts/ci/test-postgres-log-privacy.py",
            "scripts/ci/test-functional-setup-failure-probe.py",
            "tests/ci/test_security_zap_attribution.py", "tests/ci/test_performance_db_ci.py",
        ):
            self.assertIn(control, canonical)

    def test_native_node_mapping_is_complete_before_credentials(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        start = workflow.index("      - name: Measure existing Functional and roster Node controls before credentials")
        end = workflow.index("\n      - name:", start + 1)
        block = workflow[start:end]
        self.assertIn("node --enable-source-maps --test --experimental-test-coverage", block)
        self.assertIn('thread-secondary-reporter-*/**', block)
        self.assertIn("--test-coverage-exclude='**/*.node-test.mjs'", block)
        self.assertIn('verify-sonar-node-coverage.node-test.mjs', block)
        self.assertNotIn('tests/ui/student-council-pilot-helpers.node-test.mjs', block)
        pilot = workflow.split('- name: Measure existing Pilot helpers in a separate native cohort', 1)[1].split('- name: Retain original Pilot helper native coverage', 1)[0]
        self.assertIn('tests/ui/student-council-pilot-helpers.node-test.mjs', pilot)
        self.assertEqual(pilot.count('--test-coverage-include='), 3)
        self.assertNotIn('--test-coverage-exclude=', pilot)
        self.assertIn('validateNodeCoverage(text)', pilot)
        self.assertIn('assert.equal(checked.sourceFiles, 3)', pilot)
        self.assertIn('validateNodeCoverage(baseline)', pilot)
        self.assertIn('Native source reports must be disjoint.', pilot)
        self.assertIn('relative(root, resolve(root, source))', pilot)
        self.assertIn('artifacts/sonar-pilot-helper/lcov.info', workflow)
        self.assertLess(workflow.index('- name: Retain original Pilot helper native coverage'), workflow.index('- name: Begin pinned SonarCloud analysis'))
        self.assertIn('tests/ci/test_restore_data_dependency_advisor.mjs', block)
        self.assertIn("--test-coverage-exclude='**/tests/ci/test_restore_data_dependency_advisor.mjs'", block)
        self.assertNotIn("--test-coverage-exclude='**/scripts/ci/restore-data-dependency-advisor.mjs'", block)
        self.assertIn('node scripts/ci/verify-sonar-node-coverage.mjs artifacts/sonar-node/lcov.info', block)
        self.assertNotIn('GITHUB_ENV', block)
        control = "tests/functional/private-playwright-output-import.node-test.mjs"
        self.assertNotIn(control, block)
        start = workflow.index("      - name: Qualify existing private output CLI imports without coverage")
        end = workflow.index("\n      - name:", start + 1)
        cli = workflow[start:end]
        self.assertLess(workflow.index("      - name: Install existing reporter dependencies without analysis credentials"), start)
        self.assertIn('test "$(/usr/bin/id -u)" -ne 0', cli)
        self.assertIn("unset NODE_V8_COVERAGE NODE_OPTIONS", cli)
        self.assertIn("node --test " + control, cli)
        self.assertNotIn("--experimental-test-coverage", cli)
        self.assertNotIn("--test-coverage", cli)
        self.assertNotIn("GITHUB_ENV", cli)
        self.assertNotIn("lcov", cli)

    def test_native_fixture_filters_remain_exact_and_external(self) -> None:
        import re
        workflow = WORKFLOW.read_text(encoding="utf-8")
        start = workflow.index("      - name: Measure existing Functional and roster Node controls before credentials")
        end = workflow.index("\n      - name:", start + 1)
        block = workflow[start:end]
        self.assertEqual(re.findall(r"--test-coverage-exclude=([^\n]+)", block), [
            "'**/*.node-test.mjs' \\",
            "'**/tests/ci/synthetic-trigger-catalog.postgres-test.mjs' \\",
            "'**/scripts/security/zap-attribution.test.cjs' \\",
            "'**/tests/ci/test_restore_data_dependency_advisor.mjs' \\",
            '"$coverage_temp_root/thread-secondary-reporter-*/**" \\',
            '"$coverage_temp_root/coglatas-thread-matrix-*/**" \\',
            '"$coverage_temp_root/group-keyboard-control-*/**" \\',
            '"$coverage_temp_root/search-drawer-control-*/**" \\',
        ])
        self.assertIn('coverage_temp_root="$(node -p \'require("node:os").tmpdir()\')"', block)
        self.assertNotIn("--test-coverage-include", block)
        self.assertNotIn("lcov.info |", block)
        self.assertNotIn("lcov.info >", block)

    def test_existing_string_order_controls_and_original_serializer_are_measured(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        start = workflow.index("      - name: Measure existing Functional and roster Node controls before credentials")
        end = workflow.index("\n      - name:", start + 1)
        block = workflow[start:end]
        for control in (
            "tests/ci/test_restore_data_dependency_advisor.mjs",
            "tests/diagnostics/thread-matrix.node-test.mjs",
            "tests/ui/group-keyboard-observation.node-test.mjs",
            "tests/ui/search-drawer-observation.node-test.mjs",
            "tests/ui/channel-dialog-serializer-coverage.node-test.mjs",
        ):
            self.assertIn("            " + control + " \\", block)
        config = (ROOT / "tests/ui/channel-dialog-serializer-coverage.config.mjs").read_text(encoding="utf-8")
        adapter = (ROOT / "tests/ui/channel-dialog-serializer-coverage.node-test.mjs").read_text(encoding="utf-8")
        source = (ROOT / "tests/ui/student-council-workspace-channels.spec.ts").read_text(encoding="utf-8")
        title = "channel-dialog diagnostic attachment accepts only fixed bounded structural data"
        self.assertIn("import base from '../../playwright.config.ts';", config)
        self.assertIn("...base,", config)
        self.assertIn("student-council-workspace-channels", config)
        self.assertIn(title + "$/", config)
        self.assertIn("projects: base.projects.filter", config)
        for project in ("chromium-desktop", "chromium-mobile"):
            self.assertIn(project, config)
            self.assertIn(project, adapter)
        self.assertIn("webServer: undefined", config)
        for override in ("timeout:", "expect:", "retries:", "use:"):
            self.assertNotIn(override, config)
        self.assertIn("channel-dialog-serializer-coverage.config.mjs", adapter)
        self.assertIn("'test', '--config'", adapter)
        self.assertEqual(source.count("test('" + title + "', () => {"), 1)

    def test_exact_advisor_unit_body_does_not_exempt_its_operational_cli(self) -> None:
        import fnmatch
        import re
        relative = "tests/ci/test_restore_data_dependency_advisor.mjs"
        source = (ROOT / relative).read_text(encoding="utf-8")
        self.assertIn("import test from 'node:test';", source)
        self.assertEqual(len(re.findall(r"(?m)^void test\(", source)), 23)
        self.assertNotRegex(source, r"(?m)^\s*export\b")
        self.assertNotIn("process.argv", source)
        operational = "scripts/ci/restore-data-dependency-advisor.mjs"
        self.assertIn("from '../../" + operational + "'", source)
        self.assertIn("'--synthetic-manifest', input", source)
        settings = dict(line.split("=", 1) for line in
                        (ROOT / ".sonarcloud.properties").read_text(encoding="utf-8").splitlines()
                        if line and not line.startswith("#") and "=" in line)
        coverage = settings["sonar.coverage.exclusions"].split(",")
        self.assertEqual([pattern for pattern in coverage if fnmatch.fnmatchcase(relative, pattern)], [relative])
        self.assertFalse(any(fnmatch.fnmatchcase(operational, pattern) for pattern in coverage))
        self.assertFalse(any(fnmatch.fnmatchcase(relative, pattern) for pattern in settings["sonar.exclusions"].split(",")))
        workflow = WORKFLOW.read_text(encoding="utf-8")
        self.assertIn("            tests/ci/test_restore_data_dependency_advisor.mjs \\", workflow)
        self.assertIn('node scripts/ci/verify-sonar-node-coverage.mjs artifacts/sonar-node/lcov.info', workflow)
        executable = "C:/Program Files/Git/cmd/git.exe" if os.name == "nt" else "/usr/bin/git"
        self.assertTrue(Path(executable).is_absolute() and (os.name != "nt" or Path(executable).drive))
        files = subprocess.check_output([executable, "ls-files", "-z"], cwd=ROOT).decode("utf-8").split("\0")
        for file in files:
            if file.endswith((".mjs", ".cjs", ".js", ".ts", ".mts", ".tsx")) and file != relative and not file.endswith(".node-test.mjs"):
                body = (ROOT / file).read_text(encoding="utf-8")
                self.assertNotIn("test_restore_data_dependency_advisor.mjs", body,
                                 "Operational source must not import or launch the excluded unit body: " + file)

    def test_node_test_bodies_do_not_exempt_operational_source(self) -> None:
        import fnmatch
        import re
        files = subprocess.check_output(["git", "ls-files", "-z"], cwd=ROOT).decode("utf-8").split("\0")
        tests = [file for file in files if fnmatch.fnmatchcase(file, "**/*.node-test.mjs")]
        self.assertGreaterEqual(len(tests), 40, "Test-only classification must be non-vacuous.")
        for file in tests:
            self.assertRegex(file, r"^(?:frontend/scripts|scripts/ci|tests)/")
            self.assertRegex((ROOT / file).read_text(encoding="utf-8"), r"(?:from\s*|import\s*)['\"]node:test['\"]")
        operational = ["scripts/ci/build-functional-grep.mjs", "scripts/ci/functional-tags.mjs",
                       "tests/functional/fixtures/functional-diagnostics.mjs",
                       "tests/functional/fixtures/messaging-observation.mjs",
                       "tests/functional/helpers/thread-probe-observation.mjs",
                       "tests/functional/mobile/outcome.mjs", "tests/functional/mobile/reporter.mjs",
                       "tests/ui/run-real-backend-readonly-roster.mjs"]
        for file in operational:
            self.assertTrue((ROOT / file).is_file())
            self.assertFalse(fnmatch.fnmatchcase(file, "**/*.node-test.mjs"))
        for file in files:
            if file.endswith((".mjs", ".cjs", ".js", ".ts", ".mts", ".tsx")) and file not in tests:
                body = (ROOT / file).read_text(encoding="utf-8")
                self.assertIsNone(re.search(r"(?:from\s*|import\s*(?:\(\s*)?)['\"][^'\"]*\.node-test\.mjs['\"]", body),
                                  "An operational module must not consume an excluded test body: " + file)

    def test_python_unit_patterns_preserve_operational_drivers_and_imports(self) -> None:
        import fnmatch
        settings = {
            key: value
            for line in (ROOT / ".sonarcloud.properties").read_text(encoding="utf-8").splitlines()
            if line and not line.startswith("#") and "=" in line
            for key, value in [line.split("=", 1)]
        }
        patterns = settings["sonar.coverage.exclusions"].split(",")
        executable = os.environ.get("COGLATAS_TEST_GIT_EXECUTABLE", "C:/Program Files/Git/cmd/git.exe" if os.name == "nt" else "/usr/bin/git")
        self.assertTrue(Path(executable).is_absolute() and (os.name != "nt" or Path(executable).drive))
        files = subprocess.check_output([executable, "ls-files", "-z"], cwd=ROOT).decode("utf-8").split("\0")
        trees = {}
        for file in files:
            if file.endswith(".py"):
                path = ROOT / file
                self.assertFalse(path.is_symlink())
                path.resolve().relative_to(ROOT)
                trees[file] = ast.parse(path.read_text(encoding="utf-8"))
        classified = {file for file in trees if "/test_" in file and any(fnmatch.fnmatchcase(file, pattern) for pattern in patterns)}
        self.assertGreaterEqual(len(classified), 50, "Unit classification must be non-vacuous.")
        for file in classified:
            self.assertTrue(python_unit_body(trees[file]), "Never classify an operational Python helper as a unit body: " + file)
        protected = ["scripts/ci/test_av_mig_production_cli.py", "scripts/ci/test_av_mig_runtime_cli.py",
                     "scripts/ci/test_av_mig_contract_boundary.py", "scripts/ci/thread_probe_diagnostics.py",
                     "scripts/ci/functional_diagnostics.py", "scripts/ci/release_supply_chain.py"]
        for file in protected:
            self.assertIn(file, trees)
            self.assertFalse(any(fnmatch.fnmatchcase(file, pattern) for pattern in patterns), "Keep runtime/source contracts measured: " + file)
        stems = {Path(file).stem for file in classified}
        for file, tree in trees.items():
            if not python_unit_body(tree) or file in protected:
                self.assertFalse(stems & python_import_stems(tree), "Operational Python must not import an exempt unit body: " + file)

    def test_sonar_output_patterns_do_not_shadow_application_artifacts(self) -> None:
        settings = {}
        for line in (ROOT / ".sonarcloud.properties").read_text(encoding="utf-8").splitlines():
            if line and not line.startswith("#") and "=" in line:
                key, value = line.split("=", 1)
                settings[key] = value
        for key in ("sonar.exclusions", "sonar.cpd.exclusions"):
            patterns = settings[key].split(",")
            self.assertIn("artifacts/**", patterns)
            self.assertNotIn("**/artifacts/**", patterns)
        self.assertNotIn("sonar.scm.exclusions.disabled", settings)


class SonarParallelCoverageTests(unittest.TestCase):
    REPORTS = {
        "Python": (
            "artifacts/sonar-python/coverage.xml",
            "artifacts/sonar-gcp/coverage.xml",
            "artifacts/sonar-python/receipt.json",
        ),
        "JavaScript": (
            "artifacts/sonar-node/lcov.info",
            "artifacts/sonar-pilot-helper/lcov.info",
            "artifacts/sonar-operational/c8/lcov.info",
        ),
        "Angular": (
            "artifacts/sonar-angular-inputs/shard-1/lcov.info",
            "artifacts/sonar-angular-inputs/shard-2/lcov.info",
            "artifacts/sonar-angular-inputs/receipt.json",
        ),
    }

    @staticmethod
    def job(workflow: str, name: str) -> str:
        import re
        match = re.search(r"(?ms)^  " + re.escape(name) + r":\n(.*?)(?=^  [a-z][\w-]*:\n|\Z)", workflow)
        if match is None:
            raise AssertionError("Missing job: " + name)
        return match.group(1)

    @staticmethod
    def shell(workflow: str, name: str) -> str:
        lines = workflow.splitlines()
        anchor = lines.index("      - name: " + name)
        start = lines.index("        run: |", anchor + 1)
        body = []
        for line in lines[start + 1:]:
            if line.startswith("          "):
                body.append(line[10:])
            elif not line.strip():
                body.append("")
            else:
                break
        if not body:
            raise AssertionError("Missing shell for " + name)
        return "\n".join(body)

    def test_parallel_producers_are_required_and_credential_free(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        scanner = self.job(workflow, "sonarcloud")
        self.assertIn("needs: [target, windows-dotnet, python-coverage, javascript-coverage, angular-coverage, dotnet-shard-coverage]", scanner)
        self.assertIn("environment: sonarcloud-analysis", scanner)
        self.assertNotIn("if: always()", scanner.split("    steps:", 1)[0])
        for name in ("windows-dotnet", "python-native-lanes", "javascript-coverage", "angular-native-lanes", "dotnet-shard-coverage"):
            producer = self.job(workflow, name)
            self.assertIn("    needs: target", producer)
            self.assertIn("    permissions:\n      contents: read", producer)
            self.assertNotIn("environment: sonarcloud-analysis", producer)
            self.assertNotIn("secrets.", producer)
            self.assertNotIn("SONAR_TOKEN", producer)
        python_join = self.job(workflow, "python-coverage")
        self.assertIn("needs: [target, python-native-lanes]", python_join)
        self.assertIn("contents: read", python_join)
        self.assertNotIn("secrets.", python_join)
        self.assertNotIn("SONAR_TOKEN", python_join)
        self.assertNotIn("environment: sonarcloud-analysis", python_join)
        self.assertIn("Require complete native Python coverage admission", python_join)
        self.assertIn("analysis_kind == 'pull_request' && 'single-pass' || 'full'", python_join)
        self.assertLess(python_join.index("Require complete native Python coverage admission"),
                        python_join.index("Bind Python coverage handoff to exact execution"))
        self.assertEqual(scanner.count("secrets.SONAR_TOKEN"), 2)
        for kind, reports in self.REPORTS.items():
            with self.subTest(kind=kind):
                producer_id = kind.lower() + "-coverage"
                producer = self.job(workflow, producer_id)
                name = "sonar-" + kind.lower() + "-handoff-${{ github.run_attempt }}"
                self.assertIn("name: " + name, producer)
                self.assertIn("name: " + name, scanner)
                self.assertIn("needs." + producer_id + ".outputs.digest", scanner)
                self.assertIn("steps.handoff.outputs.digest", producer)
                self.assertLess(
                    scanner.index("Verify " + kind + " coverage handoff before scanner credentials"),
                    scanner.index("Begin pinned SonarCloud analysis"),
                )
                for report in reports:
                    if kind == "Angular":
                        self.assertIn("path: artifacts/sonar-angular-inputs/", producer)
                        self.assertIn(report, producer)
                    else:
                        self.assertIn("            " + report, producer)
                    self.assertIn(report, scanner)
        node = self.job(workflow, "javascript-coverage")
        angular = self.job(workflow, "angular-coverage")
        self.assertNotIn("npm --prefix frontend run test:coverage", node)
        lanes = self.job(workflow, "angular-native-lanes")
        self.assertIn("lane: ${{ fromJSON(needs.target.outputs.analysis_kind == 'pull_request' && '[\"baseline\"]' || '[\"baseline\",\"shard-1\",\"shard-2\"]') }}", lanes)
        self.assertIn('collect --lane "$PROOF_LANE"', lanes)
        self.assertIn("needs: [target, angular-native-lanes]", angular)
        self.assertIn("contents: read", angular)
        self.assertNotIn("secrets.", angular)
        self.assertNotIn("SONAR_TOKEN", angular)
        self.assertNotIn("environment: sonarcloud-analysis", angular)
        self.assertIn("verify-sonar-angular-coverage.py compare", angular)
        self.assertLess(angular.index("Require complete native Angular coverage admission"),
                        angular.index("Stage only the selected original native Angular reports"))
        self.assertLess(angular.index("Stage only the selected original native Angular reports"),
                        angular.index("Bind Angular coverage handoff to exact execution"))
        self.assertIn('cmp -- "$source" "$target"', angular)
        single = angular.split("- name: Download original Angular baseline into its exact lane directory", 1)[1].split("- name:", 1)[0]
        full = angular.split("- name: Download original Angular baseline and shards from this attempt", 1)[1].split("- name:", 1)[0]
        self.assertIn("if: needs.target.outputs.analysis_kind == 'pull_request'", single)
        self.assertIn("if: needs.target.outputs.analysis_kind == 'main'", full)
        self.assertIn("pattern: sonar-angular-shard-proof-*-${{ github.run_attempt }}", single)
        self.assertIn("pattern: sonar-angular-shard-proof-*-${{ github.run_attempt }}", full)
        self.assertIn("path: artifacts/sonar-angular-shard-proof/sonar-angular-shard-proof-baseline-${{ github.run_attempt }}", single)
        self.assertIn("path: artifacts/sonar-angular-shard-proof\n", full)
        self.assertIn("merge-multiple: false", single)
        self.assertIn("merge-multiple: false", full)
        self.assertIn("analysis_kind == 'pull_request' && 'baseline-only' || 'full'", angular)
        self.assertIn("angular_reports=artifacts/sonar-angular-inputs/shard-1/lcov.info,artifacts/sonar-angular-inputs/shard-2/lcov.info", scanner)
        self.assertIn("angular_reports=artifacts/sonar-angular-inputs/baseline/lcov.info", scanner)
        self.assertIn("sonar.javascript.lcov.reportPaths=$angular_reports,", scanner)
        self.assertNotIn("sonar.javascript.lcov.reportPaths=frontend/coverage/frontend/lcov.info", scanner)
        self.assertNotIn("Measure existing operational contract controls", angular)
        self.assertIn("Measure existing operational contract controls", node)
        self.assertIn("Measure existing Pilot helpers", node)
        self.assertIn("Measure existing Functional and roster Node controls", node)
        self.assertIn("          path: artifacts\n", scanner.split(
            "- name: Download JavaScript scanner inputs from this attempt", 1
        )[1].split("- name: Verify JavaScript coverage handoff", 1)[0])
        self.assertIn("          path: artifacts/sonar-angular-inputs\n", scanner.split(
            "- name: Download Angular scanner inputs from this attempt", 1
        )[1].split("- name: Verify Angular coverage handoff", 1)[0])
        self.assertNotIn("npm --prefix frontend run test:coverage", scanner)
        self.assertNotIn("python3 -B -m coverage run", scanner)
        self.assertIn("Build inside the SonarScanner begin/end interval", scanner)
        self.assertIn("Generate .NET coverage without analysis credentials", scanner)

    def test_real_handoff_shell_rejects_stale_or_tampered_inputs(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        cases = [(kind, reports, "main") for kind, reports in self.REPORTS.items()]
        cases.append(("Angular", ("artifacts/sonar-angular-inputs/baseline/lcov.info",
                                  "artifacts/sonar-angular-inputs/receipt.json"), "pull_request"))
        for kind, reports, analysis_kind in cases:
            with self.subTest(kind=kind, analysis_kind=analysis_kind), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                subprocess.run(["git", "init", "-q"], cwd=root, check=True)
                subprocess.run(
                    ["git", "-c", "user.name=CI", "-c", "user.email=ci@example.invalid",
                     "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "fixture"],
                    cwd=root, check=True,
                )
                sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
                output = root / "github-output"
                env = os.environ | {
                    "GITHUB_SHA": sha,
                    "GITHUB_RUN_ID": "100",
                    "GITHUB_RUN_ATTEMPT": "1",
                    "GITHUB_WORKSPACE": str(root),
                    "GITHUB_OUTPUT": str(output),
                    "SONAR_ANALYSIS_KIND": analysis_kind,
                }
                for index, report in enumerate(reports):
                    path = root / report
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_bytes(("native fixture " + str(index)).encode())
                produce = self.shell(workflow, "Bind " + kind + " coverage handoff to exact execution")
                verify = self.shell(workflow, "Verify " + kind + " coverage handoff before scanner credentials")

                def invoke(script, values):
                    return subprocess.run(
                        ["bash", "-c", script], cwd=root, env=values,
                        text=True, capture_output=True, check=False, timeout=15,
                    )

                result = invoke(produce, env)
                self.assertEqual(result.returncode, 0, result.stderr)
                value = output.read_text().strip()
                self.assertRegex(value, r"^digest=[0-9a-f]{64}$")
                accepted = env | {"EXPECTED_DIGEST": value.split("=", 1)[1]}
                result = invoke(verify, accepted)
                self.assertEqual(result.returncode, 0, result.stderr)
                if kind == "Angular":
                    for invalid in ("unknown", "main" if analysis_kind == "pull_request" else "pull_request"):
                        self.assertNotEqual(invoke(verify, accepted | {"SONAR_ANALYSIS_KIND": invalid}).returncode, 0)
                    unexpected = root / "artifacts/sonar-angular-inputs/unexpected"
                    unexpected.write_bytes(b"unexpected")
                    self.assertNotEqual(invoke(verify, accepted).returncode, 0)
                    unexpected.unlink()
                for key, invalid in (
                    ("GITHUB_SHA", "0" * 40),
                    ("GITHUB_RUN_ID", "101"),
                    ("GITHUB_RUN_ATTEMPT", "2"),
                    ("GITHUB_WORKSPACE", str(root / "other")),
                    ("EXPECTED_DIGEST", ""),
                    ("EXPECTED_DIGEST", "0" * 64),
                ):
                    self.assertNotEqual(invoke(verify, accepted | {key: invalid}).returncode, 0, key)
                report = root / reports[0]
                original = report.read_bytes()
                for changed in (b"modified", b""):
                    report.write_bytes(changed)
                    self.assertNotEqual(invoke(verify, accepted).returncode, 0)
                report.unlink()
                self.assertNotEqual(invoke(verify, accepted).returncode, 0)
                other = root / "substitute"
                other.write_bytes(original)
                report.symlink_to(other)
                self.assertNotEqual(invoke(verify, accepted).returncode, 0)
                report.unlink()
                report.write_bytes(original)
                self.assertEqual(invoke(verify, accepted).returncode, 0)


    def test_native_inline_loader_resolves_safe_xml_in_isolated_python(self):
        workflows = (WORKFLOW, ROOT / ".github/workflows/sonar-dotnet-shard-proof.yml")
        for workflow in workflows:
            lines = workflow.read_text(encoding="utf-8").splitlines()
            preludes = []
            for index, line in enumerate(lines):
                if line != "          python3 - <<'PY'":
                    continue
                end = lines.index("          PY", index + 1)
                block = lines[index + 1:end]
                if not any("spec_from_file_location('native_binaries', " in item
                           for item in block):
                    continue
                loader = block.index("          spec.loader.exec_module(verifier)")
                preludes.append("\n".join(item[10:] for item in block[:loader + 1]))
            self.assertEqual(len(preludes), 2, workflow.name)
            for index, prelude in enumerate(preludes):
                with self.subTest(workflow=workflow.name, loader=index):
                    # stdin execution does not inherit the script directory.
                    # Exercise the real workflow prefix without running a build.
                    probe = (
                        "\nassert verifier.parse_xml(b'<proof/>').tag == 'proof'\n"
                        "assert Path(sys.modules[verifier.parse_xml_bytes.__module__].__file__)"
                        ".resolve() == Path('scripts/ci/ci_safe_xml.py').resolve()\n"
                    )
                    result = subprocess.run(
                        [sys.executable, "-I", "-B", "-"], cwd=ROOT,
                        input=prelude + probe, text=True, capture_output=True,
                        timeout=15, check=False)
                    self.assertEqual(result.returncode, 0, result.stderr)

    def test_sharding_uses_one_credential_free_proof_and_actual_scanner_baseline(self):
        proof = (ROOT / ".github/workflows/sonar-dotnet-shard-proof.yml").read_text()
        production = WORKFLOW.read_text()
        self.assertIn('branches: ["ci/sonar-coverage-*"]', proof)
        path_filter = proof.split("  pull_request:\n", 1)[1].split("\npermissions:", 1)[0]
        for path in (".config/dotnet-tools.json", "src/**", "tools/Coglatas.SecurityArchitecture/**", "tests/Coglatas.Tests/**"):
            with self.subTest(path=path):
                self.assertIn(f'      - "{path}"', path_filter.splitlines())
        self.assertIn("lane: [baseline, files-db, other-db, security-aq, remaining]", proof)
        self.assertIn("fail-fast: false", proof)
        self.assertIn("needs: collect", proof)
        self.assertIn("shard-compare", proof)
        self.assertIn('PROOF_XML_COUNT: "2"', proof)
        self.assertIn("verify-sonar-scanner-identity-trial.py collect", proof)
        self.assertIn('CustomAfterMicrosoftCommonTargets="$RUNNER_TEMP/sonar-openapi-fixture/probe.targets"', proof)
        self.assertIn("physical-compiler-inputs.txt", proof)
        self.assertLess(proof.index("Remove earlier compiler input observation"),
                        proof.index("Preserve physical caller source paths"))
        self.assertLess(proof.index("Retain actual physical test rebuild compiler input inventory"),
                        proof.index("Generate native baseline or shard coverage"))
        self.assertIn('shard-run --lane "$PROOF_LANE"', proof)
        for workflow in (proof, (ROOT / ".github/workflows/sec17-deep.yml").read_text(),
                         (ROOT / ".github/workflows/sec17-file-policy.yml").read_text()):
            self.assertIn("Require no migrated templates after test host exits", workflow)
            self.assertIn("starts_with(datname, 'coglatas_test_template_')", workflow)
            self.assertIn('if [[ "$remaining" != "0" ]]', workflow)
        self.assertLess(proof.index("Generate native baseline or shard coverage"),
                        proof.index("Require no migrated templates after test host exits"))
        self.assertLess(proof.index("Require no migrated templates after test host exits"),
                        proof.index("Verify executed tests and production coverage before publication"))
        for filename in ("sec17-deep.yml", "sec17-file-policy.yml"):
            workflow = (ROOT / ".github/workflows" / filename).read_text()
            path_filter = workflow.split("  pull_request:\n", 1)[1].split("  push:", 1)[0]
            for dependency in ("tests/Coglatas.Tests/PostgreSql/PostgreSqlMigrationTestDatabase.cs",
                               "global.json",
                               "tests/Coglatas.Tests/Coglatas.Tests.csproj",
                               "tests/Coglatas.Tests/packages.lock.json",
                               "src/Coglatas.Application/Auth/**",
                               "src/Coglatas.Web/Program.cs",
                               "src/Coglatas.Web/Controllers/AuthController.cs",
                               "src/Coglatas.Web/Configuration/HttpSecurityPolicy.cs",
                               "src/Coglatas.Web/Middleware/CsrfProtectionMiddleware.cs",
                               "src/Coglatas.Web/Security/DbSessionCookieAuthenticationEvents.cs"):
                with self.subTest(workflow=filename, dependency=dependency):
                    self.assertIn(f"      - '{dependency}'", path_filter.splitlines())
        self.assertIn("Verify executed tests and production coverage before publication", proof)
        self.assertIn("github.event.pull_request.head.repo.full_name == github.repository", proof)
        self.assertNotIn("secrets.", proof)
        self.assertNotIn("SONAR_TOKEN", proof)
        self.assertNotIn("sonarcloud-analysis", proof)
        self.assertNotIn("shard-run", production)
        self.assertNotIn("shard-compare", production)
        self.assertIn("workflow_call:", proof)
        self.assertIn("shard-stage", proof)
        self.assertIn("jobs.compare.outputs.digest", proof)
        self.assertIn("jobs.compare.outputs.compiler_digest", proof)
        compare = self.job(proof, "compare")
        self.assertIn("steps.compiler.outputs.digest", compare)
        self.assertIn("shard-stage-compiler", compare)
        self.assertIn("sonar-openapi-native-identity-", compare)
        self.assertIn("EXPECTED_DOTNET_SHARD_DIGEST: ${{ steps.handoff.outputs.digest }}", compare)
        self.assertLess(compare.index("Compare full native test inventory"), compare.index("shard-stage-compiler"))
        self.assertNotIn("dotnet build", compare)
        self.assertNotIn("  dotnet-identity-probe:", production)
        caller = self.job(production, "dotnet-shard-coverage")
        scanner = self.job(production, "sonarcloud")
        self.assertIn("uses: ./.github/workflows/sonar-dotnet-shard-proof.yml", caller)
        self.assertIn("source_sha: ${{ github.sha }}", caller)
        self.assertIn("needs.target.outputs.should_scan == 'true'", caller)
        self.assertNotIn("secrets", caller)
        self.assertIn("needs.dotnet-shard-coverage.outputs.digest", scanner)
        self.assertLess(scanner.index("shard-verify-compiler"), scanner.index("Begin pinned SonarCloud analysis"))
        self.assertLess(scanner.index("shard-verify-compiler"), scanner.index("Verify diagnostic bytes"))
        self.assertIn("needs.dotnet-shard-coverage.outputs.compiler_digest", scanner)
        self.assertLess(scanner.index("Verify executed tests and production coverage before publication"),
                        scanner.index("shard-admit"))
        self.assertLess(scanner.index("shard-admit"), scanner.index("Publish SonarCloud report"))
        for name in ("Apply migrations to the isolated coverage database",
                     "Generate .NET coverage without analysis credentials",
                     "Verify executed tests and production coverage before publication",
                     "Require actual scanner baseline and all shard binaries and points to agree"):
            self.assertIn("- name: " + name + "\n        if: env.SONAR_ANALYSIS_KIND == 'main'", scanner)
        self.assertIn("- name: Require rebuilt scanner identity and original independent full-baseline equivalence"
                      "\n        if: env.SONAR_ANALYSIS_KIND == 'pull_request'", scanner)
        self.assertLess(scanner.index("Restore original production mapping"), scanner.index("shard-admit-rebuilt"))
        self.assertLess(scanner.index("shard-admit-rebuilt"), scanner.index("Publish SonarCloud report"))
        self.assertNotIn("sonar.cs.opencover.reportsPaths=artifacts/sonar-dotnet-shard-inputs/baseline/", scanner)
        self.assertIn("sonar.cs.opencover.reportsPaths=artifacts/sonar-dotnet-shard-inputs/files-db/verified.opencover.xml,artifacts/sonar-dotnet-shard-inputs/other-db/verified.opencover.xml,artifacts/sonar-dotnet-shard-inputs/security-aq/verified.opencover.xml,artifacts/sonar-dotnet-shard-inputs/remaining/verified.opencover.xml", scanner)
        self.assertNotIn("sonar.cs.opencover.reportsPaths=artifacts/sonar-dotnet/verified.opencover.xml", scanner)


if __name__ == "__main__":
    unittest.main()
