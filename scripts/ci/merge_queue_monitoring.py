"""Read-only landing-time evidence diagnostic for a sanitized queue capture.

This is an observation, not a merge authorization or a complete policy audit.
Use the existing collector's provenance evaluator without changing its metrics.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path

from merge_queue_metrics import _time, analyze

REQUIRED = {
    "build-test", "frontend-test", "security-scan", "functional-fast",
    "publication-readiness", "performance-fast",
}


def assess(snapshot):
    """Evaluate each observed landing using evidence strictly before its timestamp."""
    report = analyze(snapshot)
    start = _time(report["window"]["from"])
    end = _time(report["window"]["to"])
    cutoff_reports = {}
    results = []
    for episode in report["episodes"]:
        landed = _time(episode.get("landed_at"))
        if landed is None or not start <= landed < end:
            continue
        row = {
            "pr_number": episode["pr_number"],
            "episode": episode["episode"],
            "landed_at": episode["landed_at"],
            "landed_sha": episode["landed_sha"],
            "state": "investigation_required",
            "reason": "Landing has no exact candidate attribution",
            "checks": [],
        }
        results.append(row)
        if episode["status"] != "landed":
            continue
        if not report["coverage"]["complete"]:
            row["reason"] = "Captured observation is incomplete or conflicting"
            continue
        # The collector uses a half-open window. Equal completion/landing
        # timestamps cannot establish ordering at GitHub timestamp precision.
        cutoff = episode["landed_at"]
        if cutoff not in cutoff_reports:
            prefix = {**snapshot, "window": {**snapshot["window"], "to": cutoff}}
            if landed == start:
                row["reason"] = "Landing is at the observation start boundary"
                continue
            cutoff_reports[cutoff] = analyze(prefix)
        before = cutoff_reports[cutoff]
        if not before["coverage"]["complete"]:
            row["reason"] = "Pre-landing observation is incomplete or conflicting"
            continue
        groups = [g for g in before["groups"] if g["head_sha"] == episode["landed_sha"]]
        if len(groups) != 1:
            row["reason"] = "Exact candidate not observed before landing"
            continue
        checks = groups[0]["checks"]
        row["checks"] = checks
        if len(checks) != len(REQUIRED) or {c["context"] for c in checks} != REQUIRED:
            row["reason"] = "Required context inventory differs from the six-context contract"
            continue
        states = {c["status"] for c in checks}
        if states == {"green"}:
            row.update(state="observed_green_before_landing",
                       reason="Six registered checks observed successful strictly before landing")
        elif states & {"failed", "cancelled"}:
            row.update(state="observed_non_green_landing",
                       reason="A registered check has attributable failed or cancelled evidence before landing")
        else:
            row["reason"] = "Required evidence is missing, open, ambiguous or not strictly earlier than landing"
    states = {row["state"] for row in results}
    if "observed_non_green_landing" in states:
        status = "observed_non_green_landing"
    elif "investigation_required" in states or not report["coverage"]["complete"]:
        status = "investigation_required"
    elif results:
        status = "observed_green_before_landing"
    else:
        status = "no_landing_observed"
    return {
        "schema_version": 1,
        "repository": report["repository"],
        "branch": report["branch"],
        "window": report["window"],
        "coverage_complete": report["coverage"]["complete"],
        "status": status,
        "landings": results,
        "qualification": "Observation only; verify actual policy, event history and evidence independently. No merge authorization.",
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--capture", type=Path, required=True)
    args = parser.parse_args()
    try:
        report = assess(json.loads(args.capture.read_text(encoding="utf-8")))
    except (OSError, ValueError, KeyError, RuntimeError) as exc:
        parser.exit(1, f"Landing diagnostic failed: {exc}\n")
    print(json.dumps(report, sort_keys=True, indent=2))
    return {"investigation_required": 2, "observed_non_green_landing": 3}.get(report["status"], 0)


if __name__ == "__main__":
    raise SystemExit(main())
