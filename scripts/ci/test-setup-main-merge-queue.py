"""Exercise the bootstrap without changing GitHub settings."""
import importlib.util
import json
import unittest
from pathlib import Path
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("queue_setup", Path(__file__).with_name("setup-main-merge-queue.py"))
setup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(setup)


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


if __name__ == "__main__":
    unittest.main()
