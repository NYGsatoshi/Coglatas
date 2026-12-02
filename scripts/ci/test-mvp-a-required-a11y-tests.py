#!/usr/bin/env python3
"""Exercise the real accessibility guard and its shared-suite source binding."""

from __future__ import annotations

import contextlib
import importlib.util
import io
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
VERIFIER = ROOT / "scripts/ci/verify-mvp-a-required-a11y-tests.py"
SPEC = importlib.util.spec_from_file_location("mvp_a_required_a11y", VERIFIER)
assert SPEC is not None and SPEC.loader is not None
verifier = importlib.util.module_from_spec(SPEC)
with patch.object(sys, "argv", [str(VERIFIER)]):
    SPEC.loader.exec_module(verifier)

RUNNER = (ROOT / "tests/ui/run-angular-playwright.mjs").read_text(encoding="utf-8")
SUITE = (ROOT / "tests/ui/frontend-execution-evidence.mjs").read_text(encoding="utf-8")
IMPORT = next(line for line in RUNNER.splitlines() if line.startswith("import ") and "staticSuiteFiles" in line)
MANIFEST = (ROOT / "scripts/ci/mvp-a-required-a11y-tests.txt").read_text(encoding="utf-8")
REQUIRED = [tuple(field.strip() for field in line.split("|")) for line in MANIFEST.splitlines()
            if line.strip() and not line.startswith("#")]


class SharedSuiteAccessibilityTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.runner = self.root / "tests/ui/run-angular-playwright.mjs"
        self.runner.parent.mkdir(parents=True)
        self.suite = self.runner.with_name("frontend-execution-evidence.mjs")
        self.manifest = self.root / "manifest.txt"
        self.manifest.write_text(MANIFEST, encoding="utf-8")
        self.runner.write_text(RUNNER, encoding="utf-8")
        self.suite.write_text(SUITE, encoding="utf-8")
        for _, relative_path, title in REQUIRED:
            (self.root / relative_path).write_text(
                f"test('{title}', async ({{ page }}) => {{\n"
                "  await page.setViewportSize({ width: 320, height: 800 });\n"
                "  await expectNoAccessibilityViolations(page);\n"
                "});\n", encoding="utf-8")

    def evaluate(self) -> tuple[int, str]:
        output = io.StringIO()
        previous = Path.cwd()
        try:
            os.chdir(self.root)
            with patch.object(verifier, "MANIFEST", self.manifest), patch.object(verifier, "RUNNER", self.runner), \
                    contextlib.redirect_stdout(output), contextlib.redirect_stderr(output):
                return verifier.main(), output.getvalue()
        finally:
            os.chdir(previous)

    def test_current_repository_and_bound_shared_fixture_pass(self) -> None:
        actual = subprocess.run([sys.executable, "-B", str(VERIFIER)], cwd=ROOT, text=True, capture_output=True, check=False)
        self.assertEqual(0, actual.returncode, actual.stderr)
        self.assertEqual(0, self.evaluate()[0])

    def test_missing_commented_aliased_or_unrelated_import_is_not_registration(self) -> None:
        for replacement in ["", "// " + IMPORT, "/*\n" + IMPORT + "\n*/", "const ignored = `\n" + IMPORT + "\n`;",
                            IMPORT.replace("staticSuiteFiles", "staticSuiteFiles as ignoredSuite"),
                            IMPORT.replace("./frontend-execution-evidence.mjs", "./unrelated.mjs")]:
            with self.subTest(replacement=replacement):
                self.runner.write_text(RUNNER.replace(IMPORT, replacement), encoding="utf-8")
                self.assertEqual(1, self.evaluate()[0])

    def test_import_must_be_consumed_by_actual_playwright_spawn_without_filtering_or_shadowing(self) -> None:
        for changed in [RUNNER.replace("...staticSuiteFiles, ", ""),
                        RUNNER.replace("...staticSuiteFiles, ", "...staticSuiteFiles.filter(() => false), "),
                        RUNNER.replace("const child = spawn(process.execPath, [playwrightCli, 'test',", "const ignored = [playwrightCli, 'test',"),
                        RUNNER + "\nconst staticSuiteFiles = [];\n"]:
            with self.subTest(changed=changed[-100:]):
                self.runner.write_text(changed, encoding="utf-8")
                self.assertEqual(1, self.evaluate()[0])

    def test_missing_commented_or_nonliteral_shared_entry_fails(self) -> None:
        entry = "  'tests/ui/angular-smoke.spec.ts',"
        for replacement in ["", "//" + entry, "/*" + entry + "*/", "  ...otherFiles,", "  computedPath,"]:
            with self.subTest(replacement=replacement):
                self.suite.write_text(SUITE.replace(entry, replacement), encoding="utf-8")
                self.assertEqual(1, self.evaluate()[0])

    def test_shared_export_is_required_and_unrelated_tokens_cannot_replace_it(self) -> None:
        for changed in [SUITE.replace("export const staticSuiteFiles", "const unrelatedFiles"),
                        SUITE.replace("export const staticSuiteFiles = Object.freeze([", "/* export const staticSuiteFiles = Object.freeze([")
                        .replace("]);", "]); */", 1)]:
            with self.subTest(changed=changed[:100]):
                self.suite.write_text(changed, encoding="utf-8")
                self.assertEqual(1, self.evaluate()[0])
        self.suite.unlink()
        self.assertEqual(1, self.evaluate()[0])

    def test_missing_spec_and_comment_only_required_test_still_fail(self) -> None:
        target = self.root / REQUIRED[0][1]
        source = target.read_text(encoding="utf-8")
        target.unlink()
        self.assertEqual(1, self.evaluate()[0])
        target.write_text("\n".join("// " + line for line in source.splitlines()), encoding="utf-8")
        self.assertEqual(1, self.evaluate()[0])

    def test_a11y_and_mobile_evidence_must_remain_inside_the_unique_required_test_body(self) -> None:
        target = self.root / REQUIRED[0][1]
        source = target.read_text(encoding="utf-8")
        for statement in ["  await expectNoAccessibilityViolations(page);\n",
                          "  await page.setViewportSize({ width: 320, height: 800 });\n"]:
            with self.subTest(statement=statement):
                target.write_text(source.replace(statement, "") + statement, encoding="utf-8")
                self.assertEqual(1, self.evaluate()[0])
        target.write_text(source + "// " + REQUIRED[0][2] + "\n", encoding="utf-8")
        self.assertEqual(1, self.evaluate()[0])


if __name__ == "__main__":
    unittest.main()
