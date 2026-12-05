from __future__ import annotations

import copy
import importlib.util
import contextlib
import io
import subprocess
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

import test_performance_comparator as base

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'scripts/performance'))
spec = importlib.util.spec_from_file_location('collect_environment', ROOT / 'scripts/performance/collect-environment.py')
collector = importlib.util.module_from_spec(spec)
spec.loader.exec_module(collector)


class BrowserFingerprintProbeTests(unittest.TestCase):
    def test_all_browser_version_probes_refuse_downloads_and_retain_sixty_second_timeout(self):
        responses = [subprocess.CompletedProcess([], 0, value, "")
                     for value in ("v24.0.0\n", "11.0.0\n", "Chromium synthetic\n")]
        with patch.object(collector.subprocess, "run", side_effect=responses) as invoked:
            actual = collector.browser_versions("coglatas-performance-control", Path("base.yml"), Path("override.yml"))
        self.assertEqual(("v24.0.0", "11.0.0", "Chromium synthetic"), actual)
        self.assertEqual(3, invoked.call_count)
        for call in invoked.call_args_list:
            command = call.args[0]
            self.assertEqual(["docker", "compose", "-p", "coglatas-performance-control",
                              "-f", "base.yml", "-f", "override.yml", "run", "--rm", "--no-deps",
                              "--pull", "never", "performance-browser"], command[:14])
            self.assertEqual(60.0, call.kwargs["timeout"])
            self.assertTrue(call.kwargs["check"])
        self.assertEqual(["node", "--version"], invoked.call_args_list[0].args[0][-2:])
        self.assertEqual(["npm", "--version"], invoked.call_args_list[1].args[0][-2:])

    def test_absent_image_failed_probe_and_timeout_remain_fatal(self):
        for failure in (subprocess.CalledProcessError(1, ["docker"]),
                        subprocess.TimeoutExpired(["docker"], 60), FileNotFoundError("docker")):
            with self.subTest(failure=type(failure).__name__), patch.object(
                    collector.subprocess, "run", side_effect=failure) as invoked:
                with self.assertRaises(collector.PerformanceContractError):
                    collector.browser_versions("coglatas-performance-control", Path("base.yml"), None)
                self.assertEqual(1, invoked.call_count)
                self.assertIn("never", invoked.call_args.args[0])

    def test_probe_failure_returns_nonzero_without_fingerprint_evidence(self):
        arguments = ["collect-environment.py", "--compose-project", "coglatas-performance-control",
                     "--compose-file", "base.yml", "--profile", "small", "--fixture-evidence", "fixture.json",
                     "--output", "environment.json"]
        with patch.object(sys, "argv", arguments), patch.object(collector, "load_json", return_value={}), \
                patch.object(collector, "validate_fixture_evidence", return_value={}), \
                patch.object(collector, "run", return_value="synthetic"), \
                patch.object(collector, "browser_versions", side_effect=collector.PerformanceContractError("probe failed")), \
                patch.object(collector, "write_json_atomic") as write, contextlib.redirect_stderr(io.StringIO()) as error:
            self.assertEqual(2, collector.main())
        write.assert_not_called()
        self.assertIn("environment fingerprint failed", error.getvalue())


class RuntimeCompatibilityTests(unittest.TestCase):
    def setUp(self):
        self.image = {'RootFS': {'Layers': ['sha256:' + character * 64 for character in 'abc']},
                      'Config': {'Env': ['PORT=8080'], 'Entrypoint': ['dotnet', 'Coglatas.Web.dll']},
                      'Os': 'linux', 'Architecture': 'amd64'}
        self.dockerfile = (ROOT / 'Dockerfile').read_text(encoding='utf-8')
        self.packages = 'libssl3t64\t3.0.1\nlibc6\t2.39'

    def fingerprint(self):
        value = base.fingerprint()
        value['applicationRuntime'] = collector.production_runtime_identity(self.image, self.dockerfile, self.packages)
        return value

    def test_source_layer_changes_preserve_runtime_compatibility_and_full_source_identity(self):
        before = self.fingerprint()
        self.image['RootFS']['Layers'][-1] = 'sha256:' + 'd' * 64
        after = self.fingerprint()
        after['containerImages']['app'] = 'sha256:new-source-image'
        after['commitSha'] = base.BASE
        self.assertNotEqual(before['containerImages']['app'], after['containerImages']['app'])
        self.assertEqual(base.compare.environment_compatibility_key(before), base.compare.environment_compatibility_key(after))

    def test_runtime_layer_config_recipe_resource_and_fixture_changes_are_incompatible(self):
        before = self.fingerprint()
        for mutation in ('package', 'config', 'recipe', 'vcpu', 'fixture', 'database'):
            after = copy.deepcopy(before)
            if mutation == 'package':
                after['applicationRuntime'] = collector.production_runtime_identity(self.image, self.dockerfile, self.packages + '\nextra\t1.0')
            elif mutation == 'config':
                image = copy.deepcopy(self.image)
                image['Config']['Env'] = ['PORT=9090']
                after['applicationRuntime'] = collector.production_runtime_identity(image, self.dockerfile, self.packages)
            elif mutation == 'recipe':
                after['applicationRuntime'] = collector.production_runtime_identity(self.image, self.dockerfile.replace('libssl3t64', 'libssl3t64-extra'), self.packages)
            elif mutation == 'vcpu':
                after['runner']['cpuCount'] = 2
            elif mutation == 'fixture':
                after['fixture']['version'] = 2
            else:
                after['postgresql']['version'] = 'PostgreSQL 19'
            self.assertNotEqual(base.compare.environment_compatibility_key(before), base.compare.environment_compatibility_key(after), mutation)

    def test_legacy_fingerprints_stay_strict_and_do_not_compare_to_new_runtime_identity(self):
        before = base.fingerprint()
        after = copy.deepcopy(before)
        after['containerImages']['app'] = 'different-app'
        self.assertNotEqual(base.compare.environment_compatibility_key(before), base.compare.environment_compatibility_key(after))
        self.assertNotEqual(base.compare.environment_compatibility_key(before), base.compare.environment_compatibility_key(self.fingerprint()))

    def test_missing_image_malformed_runtime_and_unknown_filesystem_boundary_fail(self):
        for runtime in ({}, {'schemaVersion': 1, 'mode': 'production', 'packageHash': 'x', 'configHash': 'y'}):
            value = self.fingerprint()
            value['applicationRuntime'] = runtime
            with self.assertRaises(base.compare.ComparatorError):
                base.compare.environment_compatibility_key(value)
        value = self.fingerprint()
        del value['containerImages']['app']
        with self.assertRaises(base.compare.ComparatorError):
            base.compare.environment_compatibility_key(value)
        for dockerfile in (self.dockerfile + '\nRUN touch /runtime-change\n', self.dockerfile.replace('COPY --from=build --chown=0:app --chmod=u=rwX,g=rX,o= /app/publish .', 'COPY elsewhere .')):
            with self.assertRaises(collector.PerformanceContractError):
                collector.production_runtime_identity(self.image, dockerfile, self.packages)

    def test_main_prebuilt_and_full_production_recipes_have_the_same_runtime_boundary(self):
        prebuilt = (ROOT / 'infra/docker/runtime-prebuilt.Dockerfile').read_text(encoding='utf-8')
        self.assertEqual(collector.production_runtime_identity(self.image, self.dockerfile, self.packages),
                         collector.production_runtime_identity(self.image, prebuilt, self.packages))
        for relative_path in ('Dockerfile', 'infra/docker/runtime-prebuilt.Dockerfile'):
            with self.subTest(recipe=relative_path):
                dockerfile = (ROOT / relative_path).read_text(encoding='utf-8')
                instructions = [line.strip() for line in dockerfile.replace('\\\n', ' ').splitlines()
                                if line.strip() and not line.lstrip().startswith('#')]
                starts = [index for index, line in enumerate(instructions) if line.endswith(' AS runtime')]
                self.assertEqual(1, len(starts))
                stage = instructions[starts[0]:]
                copies = [index for index, line in enumerate(stage) if line.startswith('COPY ')]
                self.assertTrue(copies)
                self.assertEqual(['USER $APP_UID'], [line for line in stage if line.startswith('USER ')])
                self.assertGreater(stage.index('USER $APP_UID'), copies[-1])
                self.assertTrue(any(
                    'install -d -m 0700 -o "$APP_UID" /app/storage/uploads /app/data/protection-keys' in line
                    for line in stage[:copies[0]]))
                self.assertFalse(any('chown -R' in line for line in stage))
                self.assertTrue(all('--chown=0:app --chmod=u=rwX,g=rX,o=' in stage[index] for index in copies))
                permission_check = 'RUN test "$(id -u)" != 0 && test -r /app/appsettings.json && test ! -w /app/appsettings.json && test -r /app/Coglatas.Web.dll && test -r /app/wwwroot/index.html && test ! -w /app && test -w /app/storage/uploads && test -w /app/data/protection-keys'
                self.assertGreater(stage.index(permission_check), stage.index('USER $APP_UID'))
                with self.assertRaises(collector.PerformanceContractError):
                    collector.production_runtime_identity(self.image, dockerfile.replace(permission_check, ''), self.packages)


    def test_both_runtime_recipes_fail_closed_on_partial_ubuntu_package_indexes(self):
        # APT may otherwise return success after a transient pocket fetch failure,
        # leaving curl's transitive dependencies absent from the incomplete index.
        for relative_path in ('Dockerfile', 'infra/docker/runtime-prebuilt.Dockerfile'):
            with self.subTest(recipe=relative_path):
                recipe = (ROOT / relative_path).read_text(encoding='utf-8')
                runtime = recipe.split(' AS runtime', 1)[1].split('COPY ', 1)[0]
                self.assertIn('test -f /etc/apt/sources.list.d/ubuntu.sources', runtime)
                self.assertIn('http://archive.ubuntu.com/ubuntu/|https://archive.ubuntu.com/ubuntu/', runtime)
                self.assertIn('http://security.ubuntu.com/ubuntu/|https://security.ubuntu.com/ubuntu/', runtime)
                self.assertIn('grep -Fq "https://archive.ubuntu.com/ubuntu/"', runtime)
                self.assertIn('grep -Fq "https://security.ubuntu.com/ubuntu/"', runtime)
                self.assertIn('apt-get -o Acquire::Retries=3 --error-on=any update', runtime)
                self.assertIn('apt-get -o Acquire::Retries=3 install -y --no-install-recommends --only-upgrade', runtime)
                self.assertIn('apt libapt-pkg7.0', runtime)
                self.assertIn('dpkg --compare-versions', runtime)
                self.assertIn('apt-get -o Acquire::Retries=3 install -y --no-install-recommends', runtime)
                self.assertNotIn('Acquire::Retries=0', runtime)
                self.assertNotIn('allow-unauthenticated', runtime)
                self.assertNotIn('allow-insecure-repositories', runtime)

    def test_pr_runtime_mirror_fallback_is_scoped_and_preserves_source_policy(self):
        packaging = (ROOT / 'scripts/ci/package-pr-functional-runtime.sh').read_text()
        self.assertIn('--build-arg PR_FUNCTIONAL_APT_FALLBACK=1', packaging)
        for path in ('Dockerfile', 'infra/docker/runtime-prebuilt.Dockerfile'):
            with self.subTest(recipe=path):
                runtime = (ROOT / path).read_text().split(' AS runtime', 1)[1].split('COPY ', 1)[0]
                self.assertIn('ARG PR_FUNCTIONAL_APT_FALLBACK=0', runtime)
                self.assertIn('if [ "$PR_FUNCTIONAL_APT_FALLBACK" = 1 ]', runtime)
                self.assertIn('for host in archive security', runtime)
                self.assertIn(r'https://mirrors.mit.edu/ubuntu/\tpriority:1 type:deb\nhttps://%s.ubuntu.com/ubuntu/\tpriority:2\nhttps://mirrors.mit.edu/ubuntu/\tpriority:3', runtime)
                self.assertIn('mirror+file:${list}', runtime)
                self.assertIn('mv /tmp/ubuntu-canonical.sources /etc/apt/sources.list.d/ubuntu.sources', runtime)

    def test_baseline_preparation_remains_main_only_while_duration_assurance_is_suspended(self):
        capture = (ROOT / '.github/workflows/performance-db-baseline-capture.yml').read_text()
        gate = (ROOT / '.github/workflows/performance-db.yml').read_text()
        self.assertIn('test "$GITHUB_REF" = refs/heads/main', capture)
        self.assertIn('scripts/performance/db-ci.py resolve-build', capture)
        self.assertIn('ref: ${{ steps.declaration.outputs.source_sha }}', capture)
        self.assertIn('db_campaign.py prepare', capture)
        self.assertIn('db_campaign.py capture --source measured-source', capture)
        self.assertIn('db_campaign.py select', capture)
        self.assertIn('This collection does not grant duration acceptance.', capture)
        self.assertNotIn('continue-on-error', capture)
        # A captured candidate does not imply product duration acceptance.
        # The ordinary gate keeps the live structural comparator but intentionally
        # does not perform numerical duration comparison during suspension (#1128).
        self.assertIn('python3 scripts/performance/db-compare.py', gate)
        self.assertIn('assurance_policy.py receipt --suite db', gate)
        self.assertNotIn('args+=(--duration', gate)

    def test_same_head_unapproved_and_high_variance_baselines_remain_rejected(self):
        current = self.fingerprint()
        baseline = base.approved_baseline([100, 101, 102, 103, 104])
        baseline['environmentCompatibilityKey'] = base.compare.environment_compatibility_key(current)
        for mutation, decision in (('head', 'invalid'), ('approval', 'invalid'), ('variance', 'unstable')):
            document = copy.deepcopy(baseline)
            if mutation == 'head':
                document['baselineSha'] = base.HEAD
            elif mutation == 'approval':
                document['approved'] = False
            else:
                document['samples'] = [1, 10, 100, 1000, 10000]
            result = base.compare.compare_documents(base.measurement([100, 101, 102, 103, 104]), document, current,
                                                    base.scenarios(), base.budgets(), base.environment(), base.policy())
            self.assertEqual(decision, result['decision'], mutation)


if __name__ == '__main__':
    unittest.main()
