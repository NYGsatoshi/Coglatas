"""Read-only landing-time evidence diagnostic for a sanitized queue capture.

This is an observation, not a merge authorization or a complete policy audit.
Use the existing collector's provenance evaluator without changing its metrics.
"""
from __future__ import annotations

import argparse
from collections import defaultdict
import json
import math
from pathlib import Path

from merge_queue_metrics import _deduplicate, _event_scope, _runner_usage, _time, analyze

REQUIRED = {
    "build-test", "frontend-test", "security-scan", "functional-fast",
    "publication-readiness", "performance-fast",
}



def candidate_execution(snapshot, report):
    """Account for observed group execution by exact candidate, not avoidable cost."""
    start = _time(report["window"]["from"])
    end = _time(report["window"]["to"])
    warnings, errors = [], []
    runs, run_conflicts = _deduplicate(snapshot.get("runs", []), "workflow attempt", warnings,
                                      ("id", "run_attempt"))
    jobs, job_conflicts = _deduplicate(snapshot.get("jobs", []), "job", warnings)
    run_map = {(row["id"], row["run_attempt"]): row for row in runs}
    group_ids = {row["id"] for row in runs if _event_scope(row, snapshot["branch"]) == "merge_group"}
    groups = {row["head_sha"]: row for row in report["groups"]}
    group_runs = defaultdict(list)
    for row in runs:
        if _event_scope(row, snapshot["branch"]) == "merge_group" and row.get("head_sha") in groups:
            group_runs[row["head_sha"]].append(row)
    group_jobs = defaultdict(list)
    unbound = []
    for job in jobs:
        if job.get("conclusion") == "skipped":
            continue
        began, finished = _time(job.get("started_at")), _time(job.get("completed_at"))
        if (began is not None and began >= end) or (finished is not None and finished <= start):
            continue
        key = (job.get("run_id"), job.get("run_attempt", 1))
        run = run_map.get(key)
        if run is None:
            if key[0] in group_ids:
                unbound.append(job["id"])
            continue
        if _event_scope(run, snapshot["branch"]) != "merge_group":
            continue
        sha = run.get("head_sha")
        if (sha not in groups or job.get("head_sha") != sha
                or key in run_conflicts or job["id"] in job_conflicts):
            unbound.append(job["id"])
            continue
        group_jobs[sha].append(job)

    landed = {episode["landed_sha"] for episode in report["episodes"]
              if episode["status"] == "landed" and episode.get("landed_at")
              and start <= _time(episode["landed_at"]) < end}
    rows = []
    for sha, group in sorted(groups.items()):
        usage, _ = _runner_usage(snapshot, group_runs[sha], group_jobs[sha], start, end, errors)
        rows.append({
            "head_sha": sha,
            "in_window": group["in_window"],
            "group_status": group["status"],
            "observed_exact_landing": sha in landed,
            "completed_execution_minutes": usage["total_minutes"],
            "cancelled_minutes": usage["cancelled_minutes"],
            "rerun_minutes": usage["rerun_minutes"],
            "counted_jobs": usage["counted_jobs"],
            "incomplete_jobs": usage["incomplete_jobs"],
            "incomplete_lower_bound_minutes": usage["incomplete_lower_bound_minutes"],
            "missing_start_jobs": usage["missing_start_jobs"],
            "inherited_job_aliases": usage["inherited_job_aliases"],
            "inherited_minutes_excluded": usage["inherited_minutes_excluded"],
            "unresolved_retry_job_ids": usage["unresolved_retry_job_ids"],
        })

    total = sum(row["completed_execution_minutes"] for row in rows)
    group_total = sum(row["minutes"] for row in report["runner_usage"]["by_event"]
                      if row["event"] == "merge_group")
    reconciled = math.isclose(total, group_total, rel_tol=0, abs_tol=max(1, len(rows)) * 0.000001)
    complete = bool(report["coverage"]["complete"] and not unbound and not errors and reconciled)
    buckets = {state: {"candidates": 0, "completed_execution_minutes": 0.0}
               for state in ("exact_landing_observed", "no_exact_landing_observed", "unresolved")}
    for row in rows:
        state = ("unresolved" if not complete else "exact_landing_observed"
                 if row["observed_exact_landing"] else "no_exact_landing_observed")
        row["attribution"] = state
        buckets[state]["candidates"] += 1
        buckets[state]["completed_execution_minutes"] += row["completed_execution_minutes"]
    for bucket in buckets.values():
        bucket["completed_execution_minutes"] = round(bucket["completed_execution_minutes"], 6)
    return {
        "binding_complete": complete,
        "reconciles_collector_group_total": reconciled,
        "collector_group_execution_minutes": round(group_total, 6),
        "bound_group_execution_minutes": round(total, 6),
        "unbound_job_ids": sorted(unbound),
        "diagnostics": sorted(set(warnings + errors)),
        "by_attribution": buckets,
        "candidates": rows,
        "scope": "Observed merge-group executions, exact run/attempt/candidate, verified inherited rows excluded, intervals clipped to the window",
        "limitation": "No exact landing in this window is not proof of obsolete, wasted or safely cancellable work.",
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
        "candidate_execution": candidate_execution(snapshot, report),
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
