"""Offline, fail-closed planner for one reviewed Main queue setting.

No network requests, credentials, or ruleset writes. An administrator must
independently review the measurement/approval and perform any eventual update.
"""
from __future__ import annotations

import argparse
import copy
import datetime as dt
import json
from pathlib import Path
import sys

REPO = "Coglatate/Coglatas"
REPO_ID = 1261244608
QUEUE = 28357269
PROTECTION = 24643016
FIELDS = ("name", "target", "enforcement", "conditions", "rules", "bypass_actors")
CONTEXTS = {"build-test", "frontend-test", "security-scan", "publication-readiness",
            "functional-fast", "performance-fast"}
# Deliberately limited to the hypotheses and known settings in MQ-07.
VALUES = {"max_entries_to_build": {2, 4, 6},
          "max_entries_to_merge": {1, 3, 4, 5},
          "check_response_timeout_minutes": {60, 90, 180}}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def time(value):
    require(isinstance(value, str), "Missing timestamp")
    stamp = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    require(stamp.utcoffset() == dt.timedelta(0), "Timestamp must be UTC")
    return stamp


def payload(rule):
    require(all(key in rule for key in FIELDS), "Incomplete ruleset visibility")
    return copy.deepcopy({key: rule[key] for key in FIELDS})


def validate(snapshot):
    repo, branch = snapshot["repository"], snapshot["branch"]
    require(repo["id"] == REPO_ID and repo["full_name"] == REPO
            and repo["default_branch"] == "main" and repo["allow_squash_merge"] is True,
            "Unexpected repository or squash setting")
    classic = branch["protection"]["required_status_checks"]
    require(branch["name"] == "main" and branch["protected"] is True
            and branch["protection"]["enabled"] is False
            and classic["enforcement_level"] == "off"
            and classic["contexts"] == [] and classic["checks"] == [],
            "Classic protection is unknown or changed")
    queue, protection = snapshot["queue"], snapshot["protection"]
    active = [r for r in snapshot["rulesets"] if r["enforcement"] != "disabled"]
    require(len(active) == 2 and {r["id"] for r in active} == {QUEUE, PROTECTION},
            "Unexpected or inherited active ruleset inventory")
    for detail, identity in ((queue, QUEUE), (protection, PROTECTION)):
        require(detail["id"] == identity and detail["source_type"] == "Repository"
                and detail["source"] == REPO and detail["target"] == "branch"
                and detail["enforcement"] == "active" and detail["bypass_actors"] == []
                and isinstance(detail["updated_at"], str) and bool(detail["updated_at"]),
                "Wrong ruleset identity, ownership, scope, visibility or bypass")
        matches = [r for r in active if r["id"] == identity]
        require(len(matches) == 1 and all(matches[0][key] == detail[key] for key in
                ("name", "source", "source_type", "target", "enforcement", "updated_at")),
                "Ruleset listing and details differ")
    qp, pp = payload(queue), payload(protection)
    require(qp["name"] == "Coglatas main merge queue"
            and qp["conditions"] == {"ref_name": {"include": ["refs/heads/main"], "exclude": []}}
            and len(qp["rules"]) == 1 and qp["rules"][0]["type"] == "merge_queue",
            "Unexpected queue rule scope")
    params = qp["rules"][0]["parameters"]
    fixed = {"merge_method": "SQUASH", "grouping_strategy": "ALLGREEN",
             "min_entries_to_merge": 1, "min_entries_to_merge_wait_minutes": 1}
    require(set(params) == set(fixed) | set(VALUES)
            and all(params[k] == v for k, v in fixed.items())
            and all(type(params[k]) is int and params[k] in allowed for k, allowed in VALUES.items()),
            "Unknown or changed queue parameter contract")
    require(pp["name"] == "Coglatas Main Protection - Owner Only"
            and pp["conditions"] == {"ref_name": {"include": ["~DEFAULT_BRANCH"], "exclude": []}},
            "Unexpected protection scope")
    rules = {r["type"]: r for r in pp["rules"]}
    require(len(rules) == len(pp["rules"]) == 4
            and set(rules) == {"deletion", "non_fast_forward", "required_status_checks", "pull_request"},
            "Unexpected protection rule inventory")
    checks = rules["required_status_checks"]["parameters"]
    expected = {(context, 15368) for context in CONTEXTS}
    require(checks["strict_required_status_checks_policy"] is True
            and checks["do_not_enforce_on_create"] is False
            and len(checks["required_status_checks"]) == 6
            and {(c["context"], c["integration_id"]) for c in checks["required_status_checks"]} == expected,
            "Required check contract differs")
    reviews = rules["pull_request"]["parameters"]
    require(reviews["required_review_thread_resolution"] is True
            and "squash" in reviews["allowed_merge_methods"],
            "Review/thread or merge method protection differs")
    expected_rules = sorted(
        (json.dumps({"ruleset_id": identity, **rule}, sort_keys=True)
         for identity, detail in ((QUEUE, qp), (PROTECTION, pp)) for rule in detail["rules"]))
    actual_rules = []
    for rule in snapshot["effective"]:
        require(rule["ruleset_id"] in {QUEUE, PROTECTION},
                "Unknown effective rule source")
        row = {key: rule[key] for key in ("ruleset_id", "type")}
        if "parameters" in rule:
            row["parameters"] = rule["parameters"]
        actual_rules.append(json.dumps(row, sort_keys=True))
    require(sorted(actual_rules) == expected_rules, "Effective rules differ or are incomplete")
    return {"queue": qp, "queue_updated_at": queue["updated_at"],
            "protection": pp, "protection_updated_at": protection["updated_at"]}


def make_plan(snapshot, decision):
    before = validate(snapshot)
    field, old, new = decision["field"], decision["old"], decision["new"]
    require(field in VALUES and type(old) is int and type(new) is int
            and old in VALUES[field] and new in VALUES[field] and old != new,
            "Select exactly one supported numerical trial")
    require(before["queue"]["rules"][0]["parameters"][field] == old,
            "Expected prior value differs")
    require(time(decision["baseline_from"]) < time(decision["baseline_to"])
            <= time(decision["trial_from"]) < time(decision["trial_to"]),
            "Explicit ordered, non-overlapping comparison windows required")
    for field_name in ("baseline_ref", "approval_ref", "metric", "criterion", "rollback_role"):
        require(isinstance(decision[field_name], str) and bool(decision[field_name].strip()),
                f"Missing reviewed decision field: {field_name}")
    after = copy.deepcopy(before["queue"])
    after["rules"][0]["parameters"][field] = new
    return {"schema_version": 1, "repository": REPO, "ruleset_id": QUEUE,
            "decision": copy.deepcopy(decision), "before": before, "forward": after,
            "reverse": copy.deepcopy(before["queue"])}


def classify(snapshot, plan):
    state = validate(snapshot)
    require(plan["schema_version"] == 1 and plan["repository"] == REPO
            and plan["ruleset_id"] == QUEUE, "Wrong plan identity")
    before = plan["before"]
    # Recompute the only permitted difference rather than trusting payloads.
    field, old, new = (plan["decision"][key] for key in ("field", "old", "new"))
    require(field in VALUES and type(old) is int and type(new) is int
            and old in VALUES[field] and new in VALUES[field] and old != new,
            "Invalid trial decision")
    expected = copy.deepcopy(before["queue"])
    require(expected["rules"][0]["parameters"][field] == old, "Plan prior value differs")
    expected["rules"][0]["parameters"][field] = new
    require(plan["forward"] == expected and plan["reverse"] == before["queue"],
            "Plan payloads differ beyond the approved field")
    require(state["protection"] == before["protection"]
            and state["protection_updated_at"] == before["protection_updated_at"],
            "Protection changed; stop and investigate")
    if state["queue"] == before["queue"]:
        return "before" if state["queue_updated_at"] == before["queue_updated_at"] else "prior_values_changed_revision"
    if state["queue"] == plan["forward"]:
        return "after"
    raise ValueError("Queue has unexpected drift; stop and investigate")


def preflight(snapshot, plan, direction, reference=None):
    state = classify(snapshot, plan)
    if direction == "forward":
        require(state == "before", "Forward requires unchanged original revision")
        return plan["forward"]
    require(direction == "reverse" and state == "after" and reference is not None,
            "Reverse requires verified after-state reference")
    require(classify(reference, plan) == "after" and validate(snapshot) == validate(reference),
            "Reverse reference is stale or differs")
    return plan["reverse"]


def read(path):
    return json.loads(Path(path).read_text(encoding="utf-8"))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    plan = sub.add_parser("plan")
    plan.add_argument("--capture", required=True)
    plan.add_argument("--decision", required=True)
    check = sub.add_parser("check")
    check.add_argument("--capture", required=True)
    check.add_argument("--plan", required=True)
    pre = sub.add_parser("preflight")
    pre.add_argument("--capture", required=True)
    pre.add_argument("--plan", required=True)
    pre.add_argument("--direction", choices=("forward", "reverse"), required=True)
    pre.add_argument("--reference")
    args = parser.parse_args()
    try:
        capture = read(args.capture)
        if args.command == "plan":
            result = make_plan(capture, read(args.decision))
        elif args.command == "check":
            result = {"state": classify(capture, read(args.plan))}
        else:
            result = preflight(capture, read(args.plan), args.direction,
                               read(args.reference) if args.reference else None)
        print(json.dumps(result, sort_keys=True, indent=2))
    except (ValueError, KeyError, TypeError, OSError) as error:
        print(f"Queue trial planning stopped: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
