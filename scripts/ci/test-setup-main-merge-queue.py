"""Exercise the bootstrap without changing GitHub settings."""
import copy
import importlib.util
import json
import unittest
from pathlib import Path
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("queue_setup", Path(__file__).with_name("setup-main-merge-queue.py"))
setup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(setup)

trial_spec = importlib.util.spec_from_file_location("queue_trial", Path(__file__).with_name("plan-main-merge-queue-trial.py"))
trial = importlib.util.module_from_spec(trial_spec)
trial_spec.loader.exec_module(trial)


class InstallerTests(unittest.TestCase):
    def setUp(self):
        self.policy = json.loads((setup.ROOT / setup.POLICY).read_text())
        self.registry = json.loads((setup.ROOT / setup.REGISTRY).read_text())["checks"]
        self.checks = [{"context": c["context"], "integration_id": c["ruleset_integration_id"]}
                       for c in self.registry]
        self.rules = [{"type": "required_status_checks", "parameters": {"required_status_checks": self.checks}}]
        self.named = []
        self.created = []
        self.detail = {}
        self.classic = {}
        self.repo = {"id": 1261244608, "default_branch": "main"}
        self.queue = {**self.policy["rules"][0], "ruleset_id": 9}
        self.enterContext(patch.object(setup, "api", self.api))
        self.enterContext(patch.dict(setup.os.environ, {"GH_TOKEN": "fixture"}))
        self.landed = self.enterContext(patch.object(setup, "require_landed"))

    def api(self, path, payload=None):
        if payload is not None:
            self.assertEqual(path, "/rulesets")
            self.assertEqual(payload, self.policy)
            self.created.append(payload)
            self.named.append({"name": self.policy["name"], "id": 9, "source_type": "Repository", "source": setup.REPO})
            self.detail = self.policy.copy()
            self.rules.append(self.queue)
            return {"id": 9}
        return {
            "": self.repo,
            "/branches/main": {"commit": {"sha": "main-sha"}, "protection": {"required_status_checks": self.classic}},
            "/rules/branches/main?per_page=100&page=1": self.rules,
            "/rulesets?includes_parents=true&per_page=100&page=1": self.named,
            "/rulesets/9": self.detail,
        }[path]

    def test_plan_is_read_only_and_repeat_apply_is_idempotent(self):
        setup.install(False)
        self.assertFalse(self.created)
        self.landed.assert_not_called()
        setup.install(True)
        setup.install(True)
        self.assertEqual(len(self.created), 1)
        self.landed.assert_called_once()

    def test_classic_unbound_check_blocks_install(self):
        self.classic["contexts"] = ["new-external-check"]
        with self.assertRaisesRegex(ValueError, "required checks"):
            setup.install(True)
        self.assertFalse(self.created)

    def test_changed_producer_blocks_install(self):
        self.checks[0]["integration_id"] = 123
        with self.assertRaisesRegex(ValueError, "required checks"):
            setup.install(True)
        self.assertFalse(self.created)

    def test_existing_foreign_queue_is_preserved(self):
        self.rules.append(self.queue)
        with self.assertRaisesRegex(ValueError, "different merge queue"):
            setup.install(True)
        self.assertFalse(self.created)

    def test_disabled_ruleset_stays_disabled(self):
        setup.install(True)
        self.detail["enforcement"] = "disabled"
        with self.assertRaisesRegex(ValueError, "drifted"):
            setup.install(True)
        self.assertEqual(len(self.created), 1)

    def test_unmerged_sources_block_install(self):
        self.landed.side_effect = ValueError("differs from main")
        with self.assertRaisesRegex(ValueError, "differs from main"):
            setup.install(True)
        self.assertFalse(self.created)

    def test_missing_admin_token_blocks_install(self):
        with patch.dict(setup.os.environ, {"GH_TOKEN": ""}):
            with self.assertRaisesRegex(ValueError, "Administration:write"):
                setup.install(True)
        self.assertFalse(self.created)

    def test_wrong_repo_blocks_install(self):
        self.repo["id"] = 0
        with self.assertRaisesRegex(ValueError, "Unexpected repository"):
            setup.install(True)
        self.assertFalse(self.created)


class TrialPlannerTests(unittest.TestCase):
    def setUp(self):
        self.policy = json.loads((setup.ROOT / setup.POLICY).read_text())
        self.policy["rules"][0]["parameters"].update(max_entries_to_build=6, max_entries_to_merge=3)
        self.queue = self.policy | {"id": trial.QUEUE, "source_type": "Repository",
                                   "source": trial.REPO, "updated_at": "revision-one"}
        checks = [{"context": c, "integration_id": 15368} for c in sorted(trial.CONTEXTS)]
        self.protection = {
            "id": trial.PROTECTION, "name": "Coglatas Main Protection - Owner Only",
            "target": "branch", "enforcement": "active", "source_type": "Repository",
            "source": trial.REPO, "updated_at": "protection-one", "bypass_actors": [],
            "conditions": {"ref_name": {"include": ["~DEFAULT_BRANCH"], "exclude": []}},
            "rules": [{"type": "deletion"}, {"type": "non_fast_forward"},
                      {"type": "required_status_checks", "parameters": {
                          "required_status_checks": checks, "strict_required_status_checks_policy": True,
                          "do_not_enforce_on_create": False}},
                      {"type": "pull_request", "parameters": {
                          "required_review_thread_resolution": True,
                          "allowed_merge_methods": ["merge", "squash"],
                          "required_approving_review_count": 0}}],
        }
        self.capture = {"repository": {"id": trial.REPO_ID, "full_name": trial.REPO,
                        "default_branch": "main", "allow_squash_merge": True},
                        "branch": {"name": "main", "protected": True, "protection": {
                            "enabled": False, "required_status_checks": {
                                "enforcement_level": "off", "contexts": [], "checks": []}}},
                        "queue": self.queue, "protection": self.protection}
        self.refresh(self.capture)
        self.decision = {"field": "max_entries_to_build", "old": 6, "new": 4,
                         "baseline_from": "2026-12-01T00:00:00Z", "baseline_to": "2026-12-02T00:00:00Z",
                         "trial_from": "2026-12-03T00:00:00Z", "trial_to": "2026-12-04T00:00:00Z",
                         "baseline_ref": "synthetic-baseline", "approval_ref": "synthetic-decision",
                         "metric": "backlogged throughput", "criterion": "synthetic criterion",
                         "rollback_role": "administrator"}

    def refresh(self, capture):
        details = [capture["queue"], capture["protection"]]
        capture["rulesets"] = [{key: detail[key] for key in
            ("id", "name", "target", "source_type", "source", "enforcement", "updated_at")}
            for detail in details]
        capture["effective"] = [{"ruleset_id": detail["id"], **copy.deepcopy(rule)}
                                for detail in details for rule in detail["rules"]]

    def changed(self, values, revision):
        capture = copy.deepcopy(self.capture)
        capture["queue"]["rules"][0]["parameters"].update(values)
        capture["queue"]["updated_at"] = revision
        self.refresh(capture)
        return capture

    def test_deterministic_plan_changes_one_field_and_preserves_original(self):
        original = copy.deepcopy(self.capture)
        plan = trial.make_plan(self.capture, self.decision)
        self.assertEqual(plan, trial.make_plan(self.capture, self.decision))
        self.assertEqual(self.capture, original)
        self.assertEqual(plan["reverse"], trial.payload(self.queue))
        self.assertEqual(plan["forward"]["rules"][0]["parameters"]["max_entries_to_build"], 4)
        self.assertEqual(trial.preflight(self.capture, plan, "forward"), plan["forward"])

    def test_same_id_readback_and_reversal(self):
        plan = trial.make_plan(self.capture, self.decision)
        after = self.changed({"max_entries_to_build": 4}, "revision-two")
        self.assertEqual(trial.classify(after, plan), "after")
        self.assertEqual(trial.preflight(after, plan, "reverse", after), plan["reverse"])
        rolled_back = self.changed({}, "revision-three")
        self.assertEqual(trial.classify(rolled_back, plan), "prior_values_changed_revision")
        with self.assertRaises(ValueError):
            trial.preflight(rolled_back, plan, "forward")

    def test_interrupted_write_must_be_classified_before_any_retry(self):
        plan = trial.make_plan(self.capture, self.decision)
        self.assertEqual(trial.classify(self.capture, plan), "before")
        after = self.changed({"max_entries_to_build": 4}, "revision-two")
        with self.assertRaises(ValueError):
            trial.preflight(after, plan, "forward")
        with self.assertRaises(ValueError):
            trial.preflight(after, plan, "reverse")
        with self.assertRaises(ValueError):
            trial.preflight(self.changed({"max_entries_to_build": 4}, "revision-three"),
                            plan, "reverse", after)
        with self.assertRaises(ValueError):
            trial.classify(self.changed({"max_entries_to_merge": 5}, "revision-two"), plan)

    def test_wrong_repo_ruleset_target_or_visibility_rejects(self):
        for section, key, value in (
            ("repository", "id", 1), ("queue", "id", 1), ("queue", "source", "other/repo"),
            ("queue", "target", "tag"), ("queue", "enforcement", "disabled"),
            ("queue", "conditions", {"ref_name": {"include": ["refs/heads/other"], "exclude": []}}),
            ("queue", "bypass_actors", [{"actor_id": 1}]), ("protection", "bypass_actors", None),
        ):
            with self.subTest(section=section, key=key):
                capture = copy.deepcopy(self.capture)
                capture[section][key] = value
                with self.assertRaises(ValueError):
                    trial.make_plan(capture, self.decision)
        capture = copy.deepcopy(self.capture)
        del capture["queue"]["bypass_actors"]
        with self.assertRaises((ValueError, KeyError)):
            trial.make_plan(capture, self.decision)

    def test_incomplete_or_additional_effective_rules_reject(self):
        for rows in (self.capture["effective"][:-1], self.capture["effective"] * 2):
            with self.subTest(count=len(rows)), self.assertRaises(ValueError):
                trial.make_plan(self.capture | {"effective": rows}, self.decision)

    def test_protection_drift_and_wrong_producer_reject(self):
        plan = trial.make_plan(self.capture, self.decision)
        changed = copy.deepcopy(self.capture)
        changed["protection"]["rules"][3]["parameters"]["required_approving_review_count"] = 1
        self.refresh(changed)
        with self.assertRaises(ValueError):
            trial.classify(changed, plan)
        changed = copy.deepcopy(self.capture)
        changed["protection"]["rules"][2]["parameters"]["required_status_checks"][0]["integration_id"] = 99
        self.refresh(changed)
        with self.assertRaises(ValueError):
            trial.make_plan(changed, self.decision)

    def test_incomplete_decision_and_unapproved_field_reject(self):
        for change in ({"new": 6}, {"new": 99}, {"old": 2}, {"field": "grouping_strategy"},
                       {"approval_ref": ""}, {"trial_from": "2026-12-01T01:00:00Z"}):
            with self.subTest(change=change), self.assertRaises(ValueError):
                trial.make_plan(self.capture, self.decision | change)

    def test_tampered_forward_or_reverse_plan_rejects(self):
        for key in ("forward", "reverse"):
            plan = trial.make_plan(self.capture, self.decision)
            plan[key]["rules"][0]["parameters"]["max_entries_to_merge"] = 5
            with self.subTest(key=key), self.assertRaises(ValueError):
                trial.classify(self.capture, plan)



if __name__ == "__main__":
    unittest.main()
