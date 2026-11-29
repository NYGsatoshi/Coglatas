#!/usr/bin/env python3
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("policy", Path(__file__).with_name("automerge-policy.py"))
policy = importlib.util.module_from_spec(spec)
spec.loader.exec_module(policy)


def pr(number=1, enabled=True, draft=False, head_repo=policy.REPOSITORY, head_ref="feature"):
    return {
        "number": number, "state": "open", "draft": draft,
        "auto_merge": {"enabled_by": {"login": "owner"}} if enabled else None,
        "base": {"ref": "main", "sha": "a" * 40, "repo": {"full_name": policy.REPOSITORY}},
        "head": {"ref": head_ref, "sha": "b" * 40, "repo": {"id": 123, "full_name": head_repo}},
        "mergeable": True,
    }


def checks():
    return [
        {"id": i, "name": name, "app": {"id": policy.ACTIONS_APP},
         "status": "completed", "conclusion": "success"}
        for i, name in enumerate(sorted(policy.REQUIRED), 1)
    ]


def run(conclusion="success", status="completed"):
    return {
        "id": 10, "run_number": 1, "run_attempt": 1,
        "path": ".github/workflows/ci.yml", "event": "pull_request",
        "head_sha": "b" * 40, "head_branch": "feature", "head_repository": {"id": 123},
        "pull_requests": [{"number": 1}], "conclusion": conclusion, "status": status,
    }


class PolicyTests(unittest.TestCase):
    def test_opt_in_only(self):
        for item, allowed in [(pr(), True), (pr(enabled=False), False),
                              (pr(draft=True), False), (pr(head_repo="other/fork"), False),
                              (pr(head_ref="main"), False)]:
            self.assertEqual(allowed, policy.candidate(item, [item]))

    def test_missing_opt_in_is_error(self):
        item = pr()
        del item["auto_merge"]
        with self.assertRaises(RuntimeError):
            policy.auto_enabled(item)

    def test_shared_branch_rejected(self):
        self.assertFalse(policy.candidate(pr(), [pr(), pr(number=2, enabled=False)]))

    def test_branch_path_filters(self):
        workflows = {
            "a": {"pull_request": {"branches": ["main"], "paths": ["**/*.py", "!docs/**"]}},
            "b": {"pull_request": {"paths-ignore": ["docs/**"]}},
            "c": {"push": {"branches": ["**"]}},
            "d": {"workflow_dispatch": None},
            "e": {"pull_request": {"types": ["auto_merge_enabled"]}},
        }
        self.assertEqual({("a", "pull_request"), ("b", "pull_request"), ("c", "push"),
                          ("e", "pull_request")},
                         policy.expected_workflows(workflows, "main", "feature/sub", ["foo.py"],
                                                   "auto_merge_enabled", True))
        self.assertEqual(set(), policy.expected_workflows(workflows, "main", "feature",
                                                         ["docs/foo.py"], "opened", False))

    def test_missing_workflow_and_required_check_block(self):
        key = (".github/workflows/ci.yml", "pull_request")
        self.assertTrue(policy.evaluate({key}, {}, checks(), []))
        self.assertTrue(policy.evaluate({key}, {key: run()}, [], []))
        self.assertFalse(policy.evaluate({key}, {key: run()}, checks(), []))

    def test_pending_failure_cancellation_and_neutral_block(self):
        key = (".github/workflows/ci.yml", "pull_request")
        for result in ("failure", "cancelled", "timed_out", "neutral", "action_required", None):
            self.assertTrue(policy.evaluate({key}, {key: run(result)}, checks(), []))
        self.assertTrue(policy.evaluate({key}, {key: run(None, "in_progress")}, checks(), []))

    def test_required_skip_is_not_success(self):
        evidence = checks()
        evidence[0]["conclusion"] = "skipped"
        self.assertTrue(policy.evaluate(set(), {}, evidence, []))

    def test_intentional_route_skip_and_own_gate(self):
        evidence = checks() + [
            {"name": "optional-job", "app": {"id": policy.ACTIONS_APP},
             "status": "completed", "conclusion": "skipped"},
            {"name": policy.GATE, "app": {"id": policy.ACTIONS_APP},
             "status": "in_progress", "conclusion": None},
        ]
        self.assertFalse(policy.evaluate(set(), {}, evidence, []))
        evidence[-1]["app"] = {"id": 999}
        self.assertTrue(policy.evaluate(set(), {}, evidence, []))

    def test_external_failure_blocks(self):
        self.assertTrue(policy.evaluate(set(), {}, checks(), [{"state": "failure", "context": "external"}]))

    def test_run_identity_and_latest(self):
        first = run("failure")
        newer = run()
        newer["id"], newer["run_number"] = 11, 2
        unrelated = run()
        unrelated["id"], unrelated["run_number"] = 12, 3
        unrelated["pull_requests"] = [{"number": 2}]
        self.assertEqual([newer], list(policy.latest_runs([first, newer, unrelated], pr()).values()))

    def test_stale_sha_cannot_supply_expected_workflow(self):
        stale = run()
        stale["head_sha"] = "c" * 40
        self.assertEqual({}, policy.latest_runs([stale], pr()))

    def test_gate_handles_all_state_changes(self):
        config = policy.events(policy.inventory()[policy.GATE_PATH])
        self.assertEqual({"pull_request"}, set(config))
        self.assertEqual(
            {"opened", "reopened", "synchronize", "ready_for_review", "converted_to_draft",
             "edited", "auto_merge_enabled", "auto_merge_disabled"},
            set(config["pull_request"]["types"]),
        )
        self.assertEqual({"types"}, set(config["pull_request"]))


if __name__ == "__main__":
    unittest.main()
