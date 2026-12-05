#!/usr/bin/env python3
"""Exercise the actual required-workflow concurrency keys with event fixtures."""
from __future__ import annotations

import copy
import functools
import json
import re
import subprocess
import unittest
from pathlib import Path

from required_check_contract import exact_entries, load_required_check_registry

ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = tuple(sorted({item["workflow"] for item in exact_entries(load_required_check_registry())}))
OSV_WORKFLOW = ".github/workflows/osv-scanner.yml"
CANDIDATE_WORKFLOWS = (*WORKFLOWS, OSV_WORKFLOW)
PROPERTIES = {
    "github.event.pull_request.number",
    "github.event.merge_group.head_sha",
    "github.event_name",
    "github.ref",
}
INTERPOLATION = re.compile(r"\$\{\{\s*(.*?)\s*\}\}")
SHA_A, SHA_B, SHA_C = "a" * 40, "b" * 40, "c" * 40
QUEUE_REF = "refs/heads/gh-readonly-queue/main/pr-2330-" + SHA_A


@functools.lru_cache(maxsize=None)
def workflow(relative):
    parser = ROOT / "scripts/ci/workflow-trust-boundaries-lib.rb"
    result = subprocess.run(
        ["ruby", "-E", "UTF-8", "-r", str(parser), "-e",
         "puts JSON.generate(WorkflowYamlParser.parse_text(STDIN.read, 'workflow').to_data)"],
        input=(ROOT / relative).read_text(encoding="utf-8"),
        text=True, capture_output=True, check=True, timeout=30,
    )
    return json.loads(result.stdout)


def property_value(name, context):
    if name not in PROPERTIES:
        raise ValueError(f"Unsupported concurrency property: {name}")
    value = context
    for part in name.split("."):
        value = value.get(part, "") if isinstance(value, dict) else ""
    if not isinstance(value, (str, int, bool)) and value is not None:
        raise ValueError(f"Non-scalar concurrency property: {name}")
    return value


def expression(source, context):
    """Evaluate only property fallbacks and event-name comparisons used here."""
    source = source.strip()
    comparison = re.fullmatch(r"(github\.[a-zA-Z0-9_.]+)\s*(==|!=)\s*'([a-zA-Z0-9_-]+)'", source)
    if comparison:
        name, operator, expected = comparison.groups()
        if name != "github.event_name":
            raise ValueError("Only event-name string comparisons are supported")
        actual = property_value(name, context)
        if not isinstance(actual, str):
            raise ValueError("Event name must be a string")
        equal = actual.casefold() == expected.casefold()
        return equal if operator == "==" else not equal
    terms = [part.strip() for part in source.split("||")]
    # Validate every term, including fallbacks not selected by this fixture.
    values = [property_value(term, context) for term in terms]
    return next((value for value in values if value not in (None, False, 0, "")), "")


def group_key(config, context):
    template = config["concurrency"]["group"]
    if not isinstance(template, str):
        raise ValueError("Concurrency group must be a string")
    rendered = INTERPOLATION.sub(lambda match: str(expression(match.group(1), context)), template)
    if "${" in rendered:
        raise ValueError("Unsupported concurrency interpolation")
    # GitHub treats concurrency group names case-insensitively.
    return rendered.casefold()


def cancels_running(config, context):
    value = config["concurrency"].get("cancel-in-progress", "false")
    if value in (True, "true"):
        return True
    if value in (False, "false"):
        return False
    match = INTERPOLATION.fullmatch(value) if isinstance(value, str) else None
    if not match:
        raise ValueError("Unsupported cancellation predicate")
    result = expression(match.group(1), context)
    if type(result) is not bool:
        raise ValueError("Cancellation fixture requires a boolean predicate")
    return result


def event(kind, *, sha=SHA_A, number=2330, ref=None, attempt=1):
    payload = {}
    if kind == "pull_request":
        payload["pull_request"] = {"number": number, "head": {"sha": sha}}
        ref = ref or f"refs/pull/{number}/merge"
    elif kind == "merge_group":
        payload["merge_group"] = {"head_sha": sha}
        ref = ref or QUEUE_REF
    return {"github": {"event_name": kind, "event": payload, "ref": ref or "refs/heads/main",
                       "sha": sha, "run_attempt": attempt}}


def replaced_on_arrival(config, arriving, *, running=None, pending=None):
    """Model only documented default single-pending-slot replacement semantics."""
    if config["concurrency"].get("queue", "single") != "single":
        raise ValueError("Fixture does not model a changed pending-queue policy")
    key = group_key(config, arriving)
    replaced = []
    if pending is not None and group_key(config, pending) == key:
        replaced.append("pending")
    if running is not None and group_key(config, running) == key and cancels_running(config, arriving):
        replaced.append("running")
    return replaced


class RequiredWorkflowConcurrencyTests(unittest.TestCase):
    def test_registered_required_workflows_are_covered(self):
        self.assertEqual(set(WORKFLOWS), {
            ".github/workflows/ci.yml",
            ".github/workflows/publication-readiness.yml",
            ".github/workflows/performance-api.yml",
        })

    def test_distinct_candidates_sharing_one_queue_ref_are_independent(self):
        for path in CANDIDATE_WORKFLOWS:
            with self.subTest(workflow=path):
                config = workflow(path)
                first, second = event("merge_group"), event("merge_group", sha=SHA_B)
                self.assertNotEqual(group_key(config, first), group_key(config, second))
                self.assertEqual(replaced_on_arrival(config, second, running=first), [])

    def test_three_candidates_cannot_evict_another_pending_candidate(self):
        for path in CANDIDATE_WORKFLOWS:
            with self.subTest(workflow=path):
                self.assertEqual(replaced_on_arrival(
                    workflow(path), event("merge_group", sha=SHA_C),
                    running=event("merge_group"), pending=event("merge_group", sha=SHA_B),
                ), [])

    def test_ordinary_pr_updates_still_replace_superseded_work(self):
        for path in CANDIDATE_WORKFLOWS:
            with self.subTest(workflow=path):
                config = workflow(path)
                first, update = event("pull_request"), event("pull_request", sha=SHA_B)
                self.assertEqual(group_key(config, first), group_key(config, update))
                self.assertEqual(replaced_on_arrival(config, update, running=first, pending=first),
                                 ["pending", "running"])

    def test_different_prs_remain_independent(self):
        for path in CANDIDATE_WORKFLOWS:
            with self.subTest(workflow=path):
                first, other = event("pull_request"), event("pull_request", number=2331)
                self.assertNotEqual(group_key(workflow(path), first), group_key(workflow(path), other))
                self.assertEqual(replaced_on_arrival(workflow(path), other, running=first, pending=first), [])

    def test_same_sha_attempts_keep_the_existing_identity_and_cancellation_policy(self):
        for path in CANDIDATE_WORKFLOWS:
            with self.subTest(workflow=path):
                config = workflow(path)
                first, retry = event("merge_group"), event("merge_group", attempt=2)
                self.assertEqual(group_key(config, first), group_key(config, retry))
                expected = path != ".github/workflows/performance-api.yml"
                self.assertEqual(cancels_running(config, retry), expected)
                self.assertEqual(replaced_on_arrival(config, retry, running=first), ["running"] if expected else [])

    def test_workflow_namespaces_do_not_cancel_each_other(self):
        for context in (event("pull_request"), event("merge_group")):
            keys = [group_key(workflow(path), context) for path in CANDIDATE_WORKFLOWS]
            self.assertEqual(len(set(keys)), len(CANDIDATE_WORKFLOWS))

    def test_group_requests_do_not_share_pr_main_manual_or_schedule_keys(self):
        for path in CANDIDATE_WORKFLOWS:
            config = workflow(path)
            for kind in ("pull_request", "push", "workflow_dispatch", "schedule"):
                if kind not in config["on"]:
                    continue
                with self.subTest(workflow=path, event=kind):
                    group = event("merge_group")
                    self.assertNotEqual(group_key(config, group), group_key(config, event(kind)))
                    self.assertEqual(replaced_on_arrival(config, group, running=event(kind)), [])

    def test_main_and_manual_ref_policy_is_retained_and_explicit(self):
        for path in (".github/workflows/publication-readiness.yml", ".github/workflows/performance-api.yml", OSV_WORKFLOW):
            with self.subTest(workflow=path):
                config = workflow(path)
                self.assertIn("workflow_dispatch", config["on"])
                self.assertEqual(config["on"]["push"]["branches"], ["main"])
                pushed, manual = event("push"), event("workflow_dispatch", sha=SHA_B)
                self.assertEqual(group_key(config, pushed), group_key(config, manual))
                expected = path != ".github/workflows/performance-api.yml"
                self.assertEqual(cancels_running(config, manual), expected)
                self.assertEqual(replaced_on_arrival(config, manual, running=pushed, pending=pushed),
                                 ["pending", "running"] if expected else ["pending"])

    def test_osv_main_schedule_and_manual_ref_behavior_is_retained(self):
        config = workflow(OSV_WORKFLOW)
        self.assertIn("schedule", config["on"])
        pushed = event("push")
        for kind in ("schedule", "workflow_dispatch"):
            with self.subTest(event=kind):
                arrival = event(kind, sha=SHA_B)
                self.assertEqual(group_key(config, arrival), group_key(config, pushed))
                self.assertEqual(replaced_on_arrival(config, arrival, running=pushed, pending=pushed),
                                 ["pending", "running"])

    def test_observed_osv_candidate_ref_collision(self):
        config = workflow(OSV_WORKFLOW)
        ref = "refs/heads/gh-readonly-queue/main/pr-2590-82de578aa819a92136e99f50ee568dfc8a912663"
        first = event("merge_group", sha="88c2257223093f5083272e3468e2d847abcdef1e", ref=ref)
        second = event("merge_group", sha="6e0873a1ed52f04f73e495774fd52406d53a0b4f", ref=ref)
        self.assertNotEqual(group_key(config, first), group_key(config, second))
        self.assertEqual(replaced_on_arrival(config, second, running=first, pending=first), [])
        old = copy.deepcopy(config)
        old["concurrency"]["group"] = old["concurrency"]["group"].replace(
            "github.event.merge_group.head_sha || ", "")
        self.assertEqual(group_key(old, first), group_key(old, second))
        self.assertEqual(replaced_on_arrival(old, second, running=first, pending=first),
                         ["pending", "running"])

    def test_old_ref_only_keys_reproduce_the_two_different_failure_modes(self):
        for path in (".github/workflows/publication-readiness.yml", ".github/workflows/performance-api.yml", OSV_WORKFLOW):
            with self.subTest(workflow=path):
                config = copy.deepcopy(workflow(path))
                config["concurrency"]["group"] = config["concurrency"]["group"].replace(
                    "github.event.merge_group.head_sha || ", "")
                first, second, third = (event("merge_group", sha=sha) for sha in (SHA_A, SHA_B, SHA_C))
                expected = [] if path == ".github/workflows/performance-api.yml" else ["running"]
                self.assertEqual(replaced_on_arrival(config, second, running=first), expected)
                self.assertIn("pending", replaced_on_arrival(config, third, running=first, pending=second))

    def test_reusable_dependencies_have_no_competing_concurrency_group(self):
        caller = workflow(".github/workflows/ci.yml")
        calls = {job["uses"] for job in caller["jobs"].values() if job.get("uses", "").startswith("./.github/workflows/")}
        self.assertEqual(calls, {"./.github/workflows/functional-validation.yml", "./.github/workflows/resharper_pr.yml"})
        calls.add("./.github/workflows/main-validation.yml")
        main = workflow(".github/workflows/main-build-artifacts.yml")
        self.assertEqual(main["jobs"]["main-validation"]["uses"], "./.github/workflows/main-validation.yml")
        for relative in sorted(calls):
            with self.subTest(workflow=relative):
                config = workflow(relative[2:])
                self.assertEqual(set(config["on"]), {"workflow_call"})
                self.assertNotIn("concurrency", config)
                self.assertTrue(all("concurrency" not in job for job in config["jobs"].values()))

    def test_unknown_expression_syntax_is_rejected(self):
        for unsupported in ("github.sha", "github.ref && github.sha", "format('{0}', github.ref)",
                            "github.ref || unknown.property", "github.event_name > 'pull_request'",
                            "github.event.pull_request.number != '2330'"):
            with self.subTest(expression=unsupported), self.assertRaises(ValueError):
                expression(unsupported, event("pull_request"))
        config = copy.deepcopy(workflow(WORKFLOWS[0]))
        config["concurrency"]["cancel-in-progress"] = "${{ github.event.pull_request.number != '2330' }}"
        with self.assertRaises(ValueError):
            cancels_running(config, event("pull_request"))
        config["concurrency"]["queue"] = "max"
        with self.assertRaises(ValueError):
            replaced_on_arrival(config, event("merge_group"))


if __name__ == "__main__":
    unittest.main()
