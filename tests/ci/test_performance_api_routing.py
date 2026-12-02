from __future__ import annotations

import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
API_SCRIPT = ROOT / 'scripts/performance/api_k6.py'
ROUTES = ('route', 'harness-route', 'diagnostic-route')


class ApiRoutingCliTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(prefix='performance-api-routing-')
        self.addCleanup(directory.cleanup)
        self.repo = Path(directory.name)
        self.environment = os.environ | {
            'GIT_CONFIG_NOSYSTEM': '1',
            'GIT_CONFIG_GLOBAL': os.devnull,
            'PYTHONDONTWRITEBYTECODE': '1',
        }
        self.git('init', '-q')
        self.git('config', 'user.name', 'API Routing Test')
        self.git('config', 'user.email', 'api-routing@example.invalid')
        self.git('config', 'diff.renames', 'true')
        self.git('config', 'core.quotePath', 'true')
        self.write('README.md', 'Initial documentation.\n')
        self.base = self.commit()

    def git(self, *args):
        return subprocess.run(
            ['git', *args], cwd=self.repo, env=self.environment,
            check=True, capture_output=True, text=True,
        ).stdout.strip()

    def write(self, path, text):
        target = self.repo / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text, encoding='utf-8')
        return target

    def commit(self):
        self.git('add', '-A')
        self.git('commit', '-qm', 'Update routing fixture')
        return self.git('rev-parse', 'HEAD')

    def route(self, command, base):
        return subprocess.run(
            [sys.executable, '-B', str(API_SCRIPT), command, '--base', base],
            cwd=self.repo, env=self.environment, capture_output=True, text=True,
        )

    def assert_route(self, command, base, expected):
        result = self.route(command, base)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(expected, result.stdout.strip())

    def test_documentation_only_and_empty_diffs_are_inapplicable(self):
        for command in ROUTES:
            with self.subTest(command=command, change='empty'):
                self.assert_route(command, self.base, 'false')
        self.write('README.md', 'Updated documentation.\n')
        self.commit()
        for command in ROUTES:
            with self.subTest(command=command, change='documentation'):
                self.assert_route(command, self.base, 'false')

    def test_combined_candidate_includes_earlier_member_changes(self):
        self.write('scripts/performance/api_diagnostics.py', '# First member change.\n')
        self.commit()
        self.write('README.md', 'Second member changes only documentation.\n')
        self.commit()
        for command in ROUTES:
            with self.subTest(command=command):
                self.assert_route(command, self.base, 'true')

    def test_relevant_deletion_is_selected(self):
        target = self.write('scripts/performance/api_diagnostics.py', '# Relevant input.\n')
        base = self.commit()
        target.unlink()
        self.commit()
        for command in ROUTES:
            with self.subTest(command=command):
                self.assert_route(command, base, 'true')

    def test_rename_keeps_both_relevant_sides(self):
        for command, relevant, unrelated in (
            ('route', 'src/Example.cs', 'docs/Example.cs'),
            ('harness-route', 'scripts/performance/example.py', 'docs/example.py'),
            ('diagnostic-route', 'scripts/performance/api_diagnostics.py', 'docs/api_diagnostics.py'),
        ):
            for source, destination in ((relevant, unrelated), (unrelated, relevant)):
                with self.subTest(command=command, source=source, destination=destination):
                    target = self.write(source, f'Fixture for renaming {source}.\n')
                    base = self.commit()
                    moved = self.repo / destination
                    moved.parent.mkdir(parents=True, exist_ok=True)
                    target.rename(moved)
                    self.commit()
                    self.assert_route(command, base, 'true')

    def test_quoted_filenames_keep_their_relevant_prefix(self):
        for command, prefix in (
            ('route', 'src/Example'),
            ('harness-route', 'scripts/performance/example'),
            ('diagnostic-route', 'tests/ci/test_performance_api_diagnostics'),
        ):
            for suffix in ('\u00e9.txt', '\ncontinued.txt', '\tcontinued.txt'):
                with self.subTest(command=command, suffix=suffix):
                    target = self.write(prefix + suffix, 'Before.\n')
                    base = self.commit()
                    target.write_text('After.\n', encoding='utf-8')
                    self.commit()
                    self.assert_route(command, base, 'true')

    def test_newline_in_documentation_name_does_not_create_a_source_path(self):
        self.write('docs/notes\nsrc/Example.cs', 'Documentation fixture.\n')
        self.commit()
        for command in ROUTES:
            with self.subTest(command=command):
                self.assert_route(command, self.base, 'false')

    @unittest.skipUnless(os.name == 'posix', 'Raw undecodable filenames require POSIX.')
    def test_undecodable_filename_conservatively_selects_all_routes(self):
        self.write(os.fsdecode(b'docs/unknown-\xff.md'), 'Unknown filename encoding.\n')
        self.commit()
        for command in ROUTES:
            with self.subTest(command=command):
                self.assert_route(command, self.base, 'true')

    def test_unresolvable_base_never_reports_inapplicable(self):
        for command in ROUTES:
            with self.subTest(command=command):
                result = self.route(command, '0' * 40)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual('', result.stdout)


if __name__ == '__main__':
    unittest.main()
