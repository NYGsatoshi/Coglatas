#!/usr/bin/env python3
"""Fail closed if required MVP-A accessibility browser coverage disappears."""

from __future__ import annotations

import re
import sys
from pathlib import Path

MANIFEST = Path(sys.argv[1]) if len(sys.argv) > 1 else Path("scripts/ci/mvp-a-required-a11y-tests.txt")
RUNNER = Path(sys.argv[2]) if len(sys.argv) > 2 else Path("tests/ui/run-angular-playwright.mjs")
REQUIRED_AREAS = (
    "Workspace",
    "Project / Task",
    "Files",
    "Message",
    "Audit",
    "Announcement",
)
MOBILE_PATTERN = re.compile(r"width\s*:\s*320|\bchromium-mobile\b")
TEST_START_PATTERN = re.compile(
    r"(?m)^(?P<indent>[ \t]*)test(?:\.(?:only|skip|fixme|fail))?\s*\("
)
JS_TOKEN_PATTERN = re.compile(
    r"(?P<space>\s+)|(?P<comment>//[^\n]*|/\*.*?\*/)"
    r"|(?P<string>'(?:\\.|[^'\\])*'|\"(?:\\.|[^\"\\])*\")"
    r"|(?P<template>`(?:\\.|[^`\\])*`)"
    r"|(?P<word>[A-Za-z_$][A-Za-z0-9_$]*)|(?P<token>\.\.\.|.)",
    re.DOTALL,
)


def extract_required_test_block(source: str, title_fragment: str) -> tuple[str | None, str | None]:
    """Return the concrete Playwright test containing a unique required title."""

    title_occurrences = [match.start() for match in re.finditer(re.escape(title_fragment), source)]
    if len(title_occurrences) != 1:
        return None, f"required title fragment must occur exactly once, found {len(title_occurrences)}"

    title_index = title_occurrences[0]
    test_starts = [match for match in TEST_START_PATTERN.finditer(source, 0, title_index)]
    if not test_starts:
        return None, "required title is not inside a concrete Playwright test() call"

    test_start = test_starts[-1]
    indent = test_start.group("indent")
    test_end_pattern = re.compile(rf"(?m)^{re.escape(indent)}\}}\);\s*$")
    test_end = test_end_pattern.search(source, title_index)
    if test_end is None:
        return None, "required Playwright test() call has no matching same-indent closing line"

    block = source[test_start.start() : test_end.end()]
    if title_fragment not in block:
        return None, "required title could not be bound to its Playwright test() body"
    return block, None


def javascript_tokens(source: str) -> list[str]:
    """Keep literal strings atomic and discard comments/template text for binding checks."""

    return [match.group() if match.lastgroup != "template" else "<template>"
            for match in JS_TOKEN_PATTERN.finditer(source)
            if match.lastgroup not in {"space", "comment"}]


def runner_registers(runner_source: str, relative_path: str, suite_source: str) -> bool:
    """Bind one canonical literal export to its import and actual CLI argument spread.

    This deliberately recognizes the supported declaration/call shape rather than
    treating arbitrary JavaScript expressions or unrelated path tokens as coverage.
    """

    runner = javascript_tokens(runner_source)
    if runner.count("staticSuiteFiles") != 2:
        return False

    imported = False
    for start, token in enumerate(runner):
        if token != "import" or runner[start + 1 : start + 2] != ["{"]:
            continue
        try:
            end = runner.index("}", start + 2)
        except ValueError:
            continue
        bindings = runner[start + 2 : end]
        if ("staticSuiteFiles" in bindings and "as" not in bindings
                and runner[end + 1 : end + 2] == ["from"]
                and runner[end + 2 : end + 3] in (["'./frontend-execution-evidence.mjs'"],
                                               ['"./frontend-execution-evidence.mjs"'])):
            imported = True
    if not imported:
        return False

    consumed = False
    for quote in ("'test'", '"test"'):
        call = ["spawn", "(", "process", ".", "execPath", ",", "[", "playwrightCli", ",", quote, ",", "...", "staticSuiteFiles"]
        for start in range(len(runner) - len(call)):
            if runner[start : start + len(call)] == call and runner[start + len(call)] in {",", "]"}:
                consumed = True
    if not consumed:
        return False

    suite = javascript_tokens(suite_source)
    declaration = ["export", "const", "staticSuiteFiles", "=", "Object", ".", "freeze", "(", "["]
    starts = [start + len(declaration) for start in range(len(suite) - len(declaration))
              if suite[start : start + len(declaration)] == declaration]
    if len(starts) != 1:
        return False
    start = starts[0]
    try:
        end = suite.index("]", start)
    except ValueError:
        return False
    if suite[end : end + 3] != ["]", ")", ";"]:
        return False
    entries: list[str] = []
    index = start
    while index < end:
        entry = re.fullmatch(r"(['\"])(tests/ui/[A-Za-z0-9_./-]+\.spec\.ts)\1", suite[index])
        if entry is None:
            return False
        entries.append(entry.group(2))
        index += 1
        if index < end:
            if suite[index] != ",":
                return False
            index += 1
    return bool(entries) and len(entries) == len(set(entries)) and relative_path in entries


def main() -> int:
    errors: list[str] = []
    seen_areas: set[str] = set()
    required_count = 0

    if not MANIFEST.is_file():
        print(f"MVP-A accessibility manifest is missing: {MANIFEST}", file=sys.stderr)
        return 1
    if not RUNNER.is_file():
        print(f"Canonical Angular Playwright runner is missing: {RUNNER}", file=sys.stderr)
        return 1

    runner_source = RUNNER.read_text(encoding="utf-8")
    suite_path = RUNNER.with_name("frontend-execution-evidence.mjs")
    suite_source = suite_path.read_text(encoding="utf-8") if suite_path.is_file() and not suite_path.is_symlink() else ""
    for line_number, raw_line in enumerate(MANIFEST.read_text(encoding="utf-8").splitlines(), 1):
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue

        fields = [value.strip() for value in line.split("|")]
        if len(fields) != 3 or any(not value for value in fields):
            errors.append(
                f"{MANIFEST}:{line_number}: expected <area>|<spec path>|<required title fragment>"
            )
            continue

        area, relative_path, title_fragment = fields
        required_count += 1
        if area in seen_areas:
            errors.append(f"{MANIFEST}:{line_number}: duplicate area {area!r}")
        seen_areas.add(area)

        spec_path = Path(relative_path)
        if not spec_path.is_file():
            errors.append(f"{relative_path}: required spec for {area} is missing")
            continue

        source = spec_path.read_text(encoding="utf-8")
        test_block, extraction_error = extract_required_test_block(source, title_fragment)
        if extraction_error is not None or test_block is None:
            errors.append(
                f"{relative_path}: required {area} test is not structurally bound: {extraction_error}"
            )
        else:
            if "expectNoAccessibilityViolations" not in test_block:
                errors.append(
                    f"{relative_path}: required {area} test body no longer contains axe accessibility coverage"
                )
            if not MOBILE_PATTERN.search(test_block):
                errors.append(
                    f"{relative_path}: required {area} test body no longer contains a 320px/mobile execution path"
                )

        if not runner_registers(runner_source, relative_path, suite_source):
            errors.append(
                f"{RUNNER}: required {area} spec is not registered in the canonical Angular Playwright suite: {relative_path}"
            )

    if required_count == 0:
        errors.append(f"{MANIFEST}: manifest contains no required tests")

    for area in REQUIRED_AREAS:
        if area not in seen_areas:
            errors.append(f"{MANIFEST}: required MVP-A area is missing: {area}")

    if errors:
        print("MVP-A accessibility required-test policy failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    print(
        "MVP-A accessibility required-test policy passed: "
        f"{required_count} required test bodies cover {len(REQUIRED_AREAS)} MVP-A areas, "
        "contain local accessibility/mobile evidence, and are registered in the canonical Playwright suite."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
