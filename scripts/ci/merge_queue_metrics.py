"""Deterministic, read-only analysis of captured merge-queue observations."""
from __future__ import annotations

import datetime as dt
import json
import math
import re
from collections import Counter, defaultdict
from typing import Any

from required_check_contract import exact_entries

UTC = dt.timezone.utc
FAILED = {"failure", "timed_out", "action_required", "startup_failure", "error"}


def _time(value: Any) -> dt.datetime | None:
    if not isinstance(value, str):
        return None
    try:
        parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
        if parsed.tzinfo is None:
            return None
        return parsed.astimezone(UTC)
    except (ValueError, OverflowError):
        return None


def _iso(value: dt.datetime | None) -> str | None:
    return value.isoformat().replace("+00:00", "Z") if value else None


def _seconds(start: dt.datetime | None, end: dt.datetime | None) -> float | None:
    if start is None or end is None or end < start:
        return None
    return round((end - start).total_seconds(), 6)


def _distribution(values: list[float | None]) -> dict[str, Any]:
    observed = sorted(value for value in values if value is not None)
    return {
        "count": len(observed),
        "excluded": len(values) - len(observed),
        "method": "nearest-rank",
        "p50": observed[math.ceil(len(observed) * 0.50) - 1] if observed else None,
        "p95": observed[math.ceil(len(observed) * 0.95) - 1] if observed else None,
    }


def _deduplicate(records: list[dict[str, Any]], label: str, warnings: list[str],
                 keys: tuple[str, ...] = ("id",)) -> tuple[list[dict[str, Any]], set[Any]]:
    found: dict[Any, dict[str, Any]] = {}
    conflicts = set()
    for record in records:
        identity = tuple(record.get(key) for key in keys)
        if any(value is None for value in identity):
            warnings.append(f"{label} record has a missing identity")
            conflicts.add(identity[0] if len(keys) == 1 else identity)
            continue
        previous = found.get(identity)
        if previous is not None and previous != record:
            conflicts.add(identity[0] if len(keys) == 1 else identity)
            warnings.append(f"Conflicting {label} records for {identity}")
            # Stable choice keeps replay independent of page order. Conflicts
            # remain disqualifying for required checks and visible in coverage.
            record = max((previous, record), key=lambda row: json.dumps(row, sort_keys=True))
        found[identity] = record
    return [found[key] for key in sorted(found, key=str)], conflicts


def _path(run: dict[str, Any]) -> str:
    return str(run.get("path") or "").split("@", 1)[0]


def _queue_branch(run: dict[str, Any]) -> str | None:
    match = re.fullmatch(r"gh-readonly-queue/(.+)/pr-\d+-[0-9a-fA-F]{40}", str(run.get("head_branch") or ""))
    return match.group(1) if match else None


def _job_name(snapshot: dict[str, Any], sha: str, workflow: str, job: str) -> str | None:
    mappings = snapshot.get("workflow_jobs", {})
    revision = mappings.get(sha, mappings)
    value = revision.get(workflow, {}).get(job)
    if isinstance(value, dict):
        return value.get("name", job)
    return value if isinstance(value, str) else None


def _attempt_started(run: dict[str, Any], jobs: list[dict[str, Any]]) -> dt.datetime | None:
    started = _time(run.get("run_started_at"))
    if started is not None:
        return started
    attempt = run.get("run_attempt", 1)
    times = [_time(job.get("started_at")) for job in jobs
             if job.get("run_id") == run.get("id") and job.get("run_attempt", 1) == attempt]
    observed = [value for value in times if value is not None]
    if observed:
        return min(observed)
    return _time(run.get("created_at")) if attempt == 1 else None


def _check_state(check: dict[str, Any], job: dict[str, Any], end: dt.datetime) -> str:
    completed = _time(check.get("completed_at"))
    job_completed = _time(job.get("completed_at"))
    if completed is not None and completed >= end:
        return "open"
    if job_completed is not None and job_completed >= end:
        return "open"
    if check.get("status") != "completed" or job.get("status") != "completed":
        return "open"
    started = _time(check.get("started_at"))
    job_started = _time(job.get("started_at"))
    if None in (completed, job_completed, started, job_started):
        return "unknown"
    if completed < started or job_completed < job_started:
        return "unknown"
    conclusion = check.get("conclusion")
    if conclusion != job.get("conclusion"):
        return "unknown"
    if conclusion == "success":
        return "green"
    if conclusion == "cancelled":
        return "cancelled"
    return "failed" if conclusion in FAILED or conclusion in {"skipped", "neutral", "stale"} else "unknown"


def _required_check(item: dict[str, Any], sha: str, group_runs: list[dict[str, Any]],
                    jobs: list[dict[str, Any]], checks: dict[int, dict[str, Any]],
                    snapshot: dict[str, Any], end: dt.datetime,
                    conflicts: set[int], run_conflicts: set[Any], warnings: list[str]) -> dict[str, Any]:
    result = {
        "context": item["context"], "workflow": item["workflow"], "job": item["job"],
        "status": "unknown", "conclusion": None, "run_id": None, "run_attempt": None,
        "job_id": None, "check_id": None, "completed_at": None, "url": None,
        "job_completed_at": None, "evidence_available_at": None,
        "prerequisites": item.get("prerequisites", []), "errors": [],
    }
    matching = [run for run in group_runs if _path(run) == item["workflow"]
                and (_attempt_started(run, jobs) or end) < end
                and (_time(run.get("created_at")) or end) < end]
    if not matching:
        result["errors"].append("Missing registered merge-group workflow")
        return result
    run_ids = {run["id"] for run in matching}
    if len(run_ids) > 1:
        warnings.append(f"Group {sha} has competing runs for {item['workflow']}")
    latest = max(matching, key=lambda run: (run.get("created_at") or "", run["id"], run.get("run_attempt", 1)))
    result["run_id"] = latest["id"]
    if (latest["id"], latest.get("run_attempt", 1)) in run_conflicts:
        result["errors"].append("Conflicting captured workflow attempt")
        return result
    name = _job_name(snapshot, sha, item["workflow"], item["job"])
    if name is None:
        result["errors"].append("Workflow job mapping is unavailable")
        return result
    if latest.get("run_attempt", 1) > 1 and not any(
        job.get("run_id") == latest["id"] and job.get("run_attempt", 1) == latest["run_attempt"] for job in jobs
    ):
        result["status"] = "open" if latest.get("status") != "completed" else "unknown"
        result["errors"].append("The effective rerun has no captured jobs to establish its scope")
        return result
    candidates = [job for job in jobs if job.get("run_id") == latest["id"] and job.get("name") == name
                  and job.get("run_attempt", 1) <= latest.get("run_attempt", 1)]
    if not candidates:
        result["status"] = "open" if latest.get("status") != "completed" else "unknown"
        result["errors"].append("Missing registered workflow job")
        return result
    highest = max(job.get("run_attempt", 1) for job in candidates)
    candidates = [job for job in candidates if job.get("run_attempt", 1) == highest]
    if len(candidates) != 1:
        result["errors"].append("Ambiguous workflow job in the effective attempt")
        return result
    job = candidates[0]
    result.update(job_id=job["id"], run_attempt=highest)
    check = checks.get(job["id"])
    if check is None and isinstance(job.get("check_run_url"), str):
        try:
            check = checks.get(int(job["check_run_url"].rstrip("/").rsplit("/", 1)[-1]))
        except ValueError:
            # A malformed URL cannot establish the missing check identity.
            check = None
    if check is None:
        result["errors"].append("Missing check-run identity for the workflow job")
        return result
    result.update(check_id=check["id"], url=check.get("html_url") or check.get("details_url"))
    producer = item.get("producer", {})
    suite = check.get("check_suite")
    suite_id = suite.get("id") if isinstance(suite, dict) else None
    run_suite_id = latest.get("check_suite_id")
    valid_suite = (isinstance(suite_id, int) and not isinstance(suite_id, bool) and suite_id > 0
                   and isinstance(run_suite_id, int) and not isinstance(run_suite_id, bool) and run_suite_id > 0)
    app = check.get("app")
    app = app if isinstance(app, dict) else {}
    expected = (
        (check.get("name") == item["context"], "Check context differs from registry"),
        (job.get("head_sha") == sha and check.get("head_sha") == sha, "Candidate SHA mismatch"),
        (valid_suite and suite_id == run_suite_id, "Check-suite identity is missing, invalid or mismatched"),
        (app.get("id") == producer.get("integration_id"), "Producer app ID mismatch"),
        (app.get("slug") == producer.get("app_slug"), "Producer app slug mismatch"),
        (job["id"] not in conflicts and check["id"] not in conflicts, "Conflicting captured identity"),
    )
    result["errors"].extend(message for valid, message in expected if not valid)
    created = _time(latest.get("created_at"))
    completed = _time(check.get("completed_at"))
    if created is not None and completed is not None and completed < created:
        result["errors"].append("Check completion predates its workflow")
    if result["errors"]:
        return result
    result["status"] = _check_state(check, job, end)
    result["conclusion"] = check.get("conclusion") if result["status"] != "open" else None
    completed = _time(check.get("completed_at"))
    result["completed_at"] = _iso(completed) if completed and completed < end else None
    job_completed = _time(job.get("completed_at"))
    result["job_completed_at"] = _iso(job_completed) if job_completed and job_completed < end else None
    if completed and job_completed and max(completed, job_completed) < end:
        result["evidence_available_at"] = _iso(max(completed, job_completed))
    if result["status"] == "unknown":
        result["errors"].append("Missing or inconsistent execution timestamps/conclusions")
    return result


def _groups(snapshot: dict[str, Any], runs: list[dict[str, Any]], jobs: list[dict[str, Any]],
            checks: list[dict[str, Any]], start: dt.datetime, end: dt.datetime,
            conflicts: set[int], run_conflicts: set[Any], warnings: list[str],
            data_errors: list[str]) -> list[dict[str, Any]]:
    branch = snapshot["branch"]
    by_sha: dict[str, list[dict[str, Any]]] = defaultdict(list)
    job_attempts = {(job.get("run_id"), job.get("run_attempt", 1)) for job in jobs}
    for run in runs:
        if run.get("event") != "merge_group":
            continue
        if _queue_branch(run) != branch:
            warnings.append(f"Merge-group run {run['id']} has an unverified target branch")
            continue
        created = _time(run.get("created_at"))
        attempt_started = _attempt_started(run, jobs)
        if created is None or attempt_started is None:
            data_errors.append(f"Merge-group run {run['id']} has missing creation/attempt time")
            continue
        if created >= end or attempt_started >= end:
            continue
        if not isinstance(run.get("head_sha"), str):
            data_errors.append(f"Merge-group run {run['id']} has a missing candidate SHA")
            continue
        if run.get("run_attempt", 1) > 1 and (run["id"], run["run_attempt"]) not in job_attempts:
            data_errors.append(f"Merge-group run {run['id']} attempt {run['run_attempt']} has no captured jobs to establish rerun scope")
        by_sha[run["head_sha"]].append(run)
    required = exact_entries(snapshot["registry"])
    check_map = {check["id"]: check for check in checks}
    groups = []
    for sha, group_runs in sorted(by_sha.items()):
        first = min(_time(run["created_at"]) for run in group_runs)
        requests = {}
        for run in sorted(group_runs, key=lambda row: (_time(row["created_at"]), row["id"], row.get("run_attempt", 1))):
            # A new run can request the same SHA after re-entry. Attempts of
            # that run retain its original request instead of adding a new one.
            requests.setdefault(run["id"], {
                "run_id": run["id"], "workflow": _path(run), "requested_at": _iso(_time(run["created_at"])),
            })
        resolved = [_required_check(item, sha, group_runs, jobs, check_map, snapshot, end, conflicts, run_conflicts, warnings)
                    for item in required]
        states = {check["status"] for check in resolved}
        status = next((state for state in ("failed", "cancelled", "unknown", "open") if state in states), "green")
        if not resolved:
            status = "unknown"
        green_at = max((_time(check["evidence_available_at"]) for check in resolved), default=None) if status == "green" else None
        contexts = {item["context"] for item in required}
        completion_times = {stamp for check in checks
                            if check.get("head_sha") == sha and check.get("name") in contexts
                            and (stamp := _time(check.get("completed_at"))) is not None
                            and first <= stamp < end}
        completion_times.update(stamp for job in jobs if job.get("head_sha") == sha
                                and (stamp := _time(job.get("completed_at"))) is not None
                                and first <= stamp < end)
        first_green_at, first_green_checks = None, []
        for completed in sorted(completion_times):
            at_completion = completed + dt.timedelta(microseconds=1)
            historical = [_required_check(item, sha, group_runs, jobs, check_map, snapshot,
                                          at_completion, conflicts, run_conflicts, warnings) for item in required]
            if historical and all(check["status"] == "green" for check in historical):
                first_green_at, first_green_checks = completed, historical
                break
        latest = max(first_green_checks or resolved, key=lambda check: check["evidence_available_at"] or "", default=None)
        groups.append({
            "head_sha": sha, "in_window": start <= first < end,
            "first_requested_at": _iso(first), "request_time_source": "first-workflow-creation-proxy",
            "request_instances": sorted(requests.values(), key=lambda row: (row["requested_at"], row["run_id"])),
            "status": status, "green_at": _iso(green_at),
            "first_green_at": _iso(first_green_at),
            "first_green_check_ids": [check["check_id"] for check in first_green_checks],
            "first_green_checks": [{key: check[key] for key in
                                    ("context", "workflow", "job", "run_id", "run_attempt", "job_id", "check_id")}
                                   for check in first_green_checks],
            "time_to_green_seconds": _seconds(first, first_green_at), "checks": resolved,
            "latest_required_context": latest["context"] if latest and latest["completed_at"] else None,
            "run_ids": sorted({run["id"] for run in group_runs}),
            "retry_attempts": len({(run["id"], run.get("run_attempt", 1)) for run in group_runs
                                   if run.get("run_attempt", 1) > 1 and start <= _attempt_started(run, jobs)}),
            "qualification_basis": "effective jobs as of window end; failed-job reruns retain unaffected jobs",
        })
    return groups


def _new_episode(number: int, sequence: int, pr: dict[str, Any], stamp: dt.datetime | None,
                 event_id: int) -> dict[str, Any]:
    return {
        "pr_number": number, "episode": sequence,
        "enqueue_at": _iso(stamp), "removed_at": None, "removal_actor": None,
        "landed_at": None, "landed_sha": None, "pr_head_sha": pr.get("head", {}).get("sha"),
        "pr_head_source": "PR API snapshot", "group_shas": [], "association_status": "unknown",
        "group_requests": [], "ambiguous": False,
        "status": "queued", "queue_wait_seconds": None, "time_to_land_seconds": None,
        "event_ids": [event_id],
    }


def _episodes(snapshot: dict[str, Any], groups: list[dict[str, Any]], start: dt.datetime,
              end: dt.datetime, warnings: list[str], data_errors: list[str]) -> list[dict[str, Any]]:
    memberships: dict[str, set[int]] = defaultdict(set)
    for association in snapshot.get("commit_pulls", []):
        memberships[association["head_sha"]].update(association.get("pr_numbers", []))
    prs = {pr["number"]: pr for pr in snapshot.get("pull_requests", [])}
    events, conflicts = _deduplicate(snapshot.get("timeline", []), "timeline", warnings, ("pr_number", "id"))
    if conflicts:
        data_errors.append("Queue timeline identities are missing or conflicting")
    ambiguous_prs = {identity[0] for identity in conflicts}
    by_pr: dict[int, list[dict[str, Any]]] = defaultdict(list)
    for event in events:
        if event.get("event") not in {"added_to_merge_queue", "removed_from_merge_queue", "merged"}:
            continue
        stamp = _time(event.get("created_at"))
        if stamp is None:
            data_errors.append(f"PR {event['pr_number']} queue event {event['id']} has a missing timestamp")
            ambiguous_prs.add(event["pr_number"])
        elif stamp < end:
            by_pr[event["pr_number"]].append(event)
    results = []
    priority = {"added_to_merge_queue": 0, "removed_from_merge_queue": 1, "merged": 2}
    for number, history in sorted(by_pr.items()):
        pr = prs.get(number, {})
        if pr.get("base", {}).get("ref") != snapshot["branch"]:
            warnings.append(f"PR {number} target branch is unverified or outside the selected branch")
            continue
        episodes: list[dict[str, Any]] = []
        active = None
        for event in sorted(history, key=lambda row: (row["created_at"], priority[row["event"]], row["id"])):
            kind = event["event"]
            stamp = _time(event["created_at"])
            if kind == "added_to_merge_queue":
                overlapping = active is not None
                if active is not None:
                    active["status"] = "unknown"
                    active["ambiguous"] = True
                    data_errors.append(f"PR {number} queue event {event['id']} enqueues without a preceding removal")
                active = _new_episode(number, len(episodes) + 1, pr, stamp, event["id"])
                active["ambiguous"] = overlapping
                episodes.append(active)
            elif kind == "removed_from_merge_queue" and active is not None:
                active.update(removed_at=_iso(stamp), removal_actor=event.get("actor", {}).get("login"), status="removed")
                active["event_ids"].append(event["id"])
                active = None
            elif kind == "merged":
                if not episodes:
                    unjoined = _new_episode(number, 1, pr, None, event["id"])
                    unjoined.update(landed_at=_iso(stamp), landed_sha=event.get("commit_id") or pr.get("merge_commit_sha"),
                                    status="merged_unattributed")
                    episodes.append(unjoined)
                    warnings.append(f"PR {number} has a merge without an observed enqueue")
                    continue
                previous = active or episodes[-1]
                removed = _time(previous["removed_at"])
                immediate_bot_removal = (
                    previous["removal_actor"] == "github-merge-queue[bot]" and removed is not None
                    and 0 <= (stamp - removed).total_seconds() <= 1
                )
                if active is None and not immediate_bot_removal:
                    warnings.append(f"PR {number} merged after an unassociated queue removal")
                    continue
                previous.update(landed_at=_iso(stamp), landed_sha=event.get("commit_id") or pr.get("merge_commit_sha"),
                                status="merged_unattributed")
                previous["event_ids"].append(event["id"])
                active = None
        for episode in episodes:
            enqueue = _time(episode["enqueue_at"])
            finish = _time(episode["landed_at"]) or _time(episode["removed_at"]) or end
            requests = [{"head_sha": group["head_sha"], **request}
                        for group in groups for request in group["request_instances"]
                        if number not in ambiguous_prs and not episode["ambiguous"]
                        and number in memberships[group["head_sha"]]
                        and enqueue is not None and enqueue <= _time(request["requested_at"]) <= finish]
            episode["group_requests"] = sorted(requests, key=lambda row: (row["requested_at"], row["head_sha"], row["run_id"]))
            episode["group_shas"] = sorted({request["head_sha"] for request in requests})
            if requests:
                first = min(_time(request["requested_at"]) for request in requests)
                episode["queue_wait_seconds"] = _seconds(enqueue, first)
                episode["association_status"] = "candidate-membership"
            landed = _time(episode["landed_at"])
            if landed is not None and episode["landed_sha"] in episode["group_shas"] and not episode["ambiguous"] and number not in ambiguous_prs:
                episode["status"] = "landed"
                episode["association_status"] = "timeline-and-exact-landed-commit"
                episode["time_to_land_seconds"] = _seconds(enqueue, landed)
            elif landed is not None:
                episode["association_status"] = "unknown"
            episode["in_window"] = (enqueue is not None and start <= enqueue < end) or (landed is not None and start <= landed < end)
            if episode["in_window"] or episode["status"] == "queued":
                results.append(episode)
    return sorted(results, key=lambda row: (row["pr_number"], row["episode"]))


def _event_scope(run: dict[str, Any], branch: str) -> str | None:
    event = run.get("event")
    if event == "push":
        return "push" if run.get("head_branch") == branch else None
    if event == "merge_group":
        return "merge_group" if _queue_branch(run) == branch else None
    if event == "pull_request":
        pulls = run.get("pull_requests", [])
        bases = {pull.get("base", {}).get("ref") for pull in pulls}
        if branch in bases:
            return "pull_request"
        return "pull_request_unknown_base" if not bases or None in bases else None
    return None


def _prerequisite_chains(snapshot: dict[str, Any], groups: list[dict[str, Any]],
                         jobs: list[dict[str, Any]], end: dt.datetime) -> list[dict[str, Any]]:
    chains = []
    for group in groups:
        if not group["in_window"] or group["latest_required_context"] is None:
            continue
        checks = group["first_green_checks"] or group["checks"]
        gate = next(check for check in checks if check["context"] == group["latest_required_context"])
        mappings = snapshot.get("workflow_jobs", {})
        mappings = mappings.get(group["head_sha"], mappings).get(gate["workflow"], {})
        cutoff = _time(group["first_green_at"])
        cutoff = cutoff + dt.timedelta(microseconds=1) if cutoff else end
        nodes, errors = {}, []
        pending = [(gate["job"], ())]
        while pending:
            job_id, ancestors = pending.pop()
            if job_id in ancestors:
                errors.append(f"Dependency cycle reaches {job_id}")
                continue
            if job_id in nodes:
                continue
            source = mappings.get(job_id)
            name = _job_name(snapshot, group["head_sha"], gate["workflow"], job_id)
            needs = source.get("needs") if isinstance(source, dict) else None
            if needs is not None and (not isinstance(needs, list) or any(not isinstance(value, str) for value in needs)):
                needs = None
                errors.append(f"Invalid dependency list for {job_id}")
            candidates = [job for job in jobs if job.get("run_id") == gate["run_id"]
                          and job.get("name") == name and job.get("head_sha") == group["head_sha"]
                          and job.get("run_attempt", 1) <= (gate["run_attempt"] or 1)
                          and (_time(job.get("started_at")) or cutoff) < cutoff]
            highest = max((job.get("run_attempt", 1) for job in candidates), default=None)
            candidates = [job for job in candidates if job.get("run_attempt", 1) == highest]
            observed = candidates[0] if len(candidates) == 1 else {}
            completed = _time(observed.get("completed_at"))
            available = completed is not None and completed < cutoff
            nodes[job_id] = {
                "job": job_id, "name": name, "needs": needs, "job_id": observed.get("id"),
                "run_id": gate["run_id"], "run_attempt": observed.get("run_attempt"),
                "started_at": observed.get("started_at"),
                "completed_at": _iso(completed) if available else None,
                "conclusion": observed.get("conclusion") if available else None,
                "url": observed.get("html_url"), "after_needs_completion_seconds": None,
                "observation": "observed" if observed else "unavailable or ambiguous runtime job name",
            }
            pending.extend((dependency, (*ancestors, job_id)) for dependency in sorted(needs or [], reverse=True))
        for node in nodes.values():
            dependencies = [nodes[dependency] for dependency in node["needs"] or []]
            if dependencies and all(dependency["conclusion"] == "success" and dependency["completed_at"] for dependency in dependencies):
                ready = max(_time(dependency["completed_at"]) for dependency in dependencies)
                node["after_needs_completion_seconds"] = _seconds(ready, _time(node["started_at"]))
        chains.append({
            "head_sha": group["head_sha"], "context": gate["context"], "workflow": gate["workflow"],
            "gate_job": gate["job"], "nodes": [nodes[key] for key in sorted(nodes)], "errors": sorted(set(errors)),
            "delay_basis": "job start after all observed successful direct prerequisites; includes orchestration and scheduler delay",
        })
    return chains


def _retry_execution_rows(runs, jobs, branch):
    """Separate inherited job listings from physical execution for cost only.

    GitHub can expose completed earlier jobs with new IDs and run_attempt on a
    partial retry. Preserve the original rows for check provenance. Deduplicate
    only by strict earlier-attempt identity and execution evidence, never by
    name, head or duration alone. Unknown bindings are not known execution.
    """
    run_map = {(run["id"], run.get("run_attempt", 1)): run for run in runs}
    originals = defaultdict(list)
    aliases, unresolved = {}, set()
    used = set()

    def complete_alias_evidence(job):
        """Matching omissions cannot attest an inherited execution."""
        def nonempty(value):
            return isinstance(value, str) and bool(value.strip())

        labels = job.get("labels")
        steps = job.get("steps")
        if (not nonempty(job.get("name"))
                or not nonempty(job.get("conclusion"))
                or not nonempty(job.get("head_sha"))
                or not re.fullmatch(r"[0-9a-f]{40}", job["head_sha"])
                or not isinstance(labels, list) or not labels
                or not all(nonempty(label) for label in labels)
                or not isinstance(steps, list) or not steps):
            return False
        numbers = set()
        for step in steps:
            if not isinstance(step, dict):
                return False
            number = step.get("number")
            began, finished = _time(step.get("started_at")), _time(step.get("completed_at"))
            if (type(number) is not int or number <= 0 or number in numbers
                    or not nonempty(step.get("name")) or step.get("status") != "completed"
                    or not nonempty(step.get("conclusion"))
                    or began is None or finished is None or finished < began):
                return False
            numbers.add(number)
        return True

    def fingerprint(job):
        # ID, URL, check URL and run_attempt may be changed by the API; the
        # remaining captured execution fields must be identical.
        return json.dumps({
            key: job.get(key) for key in (
                "run_id", "name", "head_sha", "status", "conclusion",
                "started_at", "completed_at", "labels", "steps",
            )
        }, sort_keys=True)

    for job in sorted(jobs, key=lambda row: (row.get("run_attempt", 1), row["id"])):
        attempt = job.get("run_attempt", 1)
        run = run_map.get((job.get("run_id"), attempt))
        if job.get("conclusion") == "skipped":
            continue
        began, finished = _time(job.get("started_at")), _time(job.get("completed_at"))
        started = _time(run.get("run_started_at")) if run else None
        scope = _event_scope(run, branch) if run else None
        bound = (run is not None and scope is not None
                 and job.get("head_sha") == run.get("head_sha"))
        if attempt > 1:
            if not bound or started is None:
                unresolved.add(job["id"])
                continue
            if began is not None and began < started:
                if (job.get("status") != "completed" or finished is None
                        or finished < began or finished >= started
                        or not complete_alias_evidence(job)):
                    unresolved.add(job["id"])
                    continue
                matches = [prior for prior in originals[fingerprint(job)]
                           if prior["attempt"] < attempt and prior["scope"] == scope]
                if len(matches) != 1:
                    unresolved.add(job["id"])
                    continue
                original_id = matches[0]["id"]
                key = (job.get("run_id"), attempt, original_id)
                if key in used:
                    unresolved.add(job["id"])
                    continue
                used.add(key)
                aliases[job["id"]] = original_id
                continue
        if (bound and began is not None and finished is not None
                and finished >= began and job.get("status") == "completed"
                and (started is None or began >= started)
                and complete_alias_evidence(job)):
            originals[fingerprint(job)].append({
                "id": job["id"], "attempt": attempt, "scope": scope,
            })
    return aliases, unresolved


def _runner_usage(snapshot: dict[str, Any], runs: list[dict[str, Any]], jobs: list[dict[str, Any]],
                  start: dt.datetime, end: dt.datetime, data_errors: list[str]) -> tuple[dict[str, Any], dict[str, Any]]:
    run_map = {(run["id"], run.get("run_attempt", 1)): run for run in runs}
    run_fallback = {run["id"]: run for run in sorted(runs, key=lambda row: row.get("run_attempt", 1))}
    by_event = defaultdict(lambda: {"seconds": 0.0, "jobs": 0})
    by_runner = defaultdict(lambda: {"seconds": 0.0, "jobs": 0})
    usage = {"total_minutes": 0.0, "cancelled_minutes": 0.0, "rerun_minutes": 0.0,
             "incomplete_jobs": 0, "incomplete_lower_bound_minutes": 0.0,
             "missing_start_jobs": 0, "boundary_jobs": 0, "excluded_jobs": 0,
             "skipped_jobs": 0, "unknown_base_minutes": 0.0, "counted_jobs": 0}
    step_rows, delays, routes = [], [], Counter()
    aliases, unresolved = _retry_execution_rows(runs, jobs, snapshot["branch"])
    usage["inherited_job_aliases"] = []
    usage["inherited_minutes_excluded"] = 0.0
    usage["unresolved_retry_job_ids"] = []
    collected_at = _time(snapshot.get("collected_at"))
    for job in jobs:
        run = run_map.get((job.get("run_id"), job.get("run_attempt", 1)), run_fallback.get(job.get("run_id"), {}))
        event = _event_scope(run, snapshot["branch"])
        if event is None:
            usage["excluded_jobs"] += 1
            continue
        if job.get("conclusion") == "skipped":
            usage["skipped_jobs"] += 1
            continue
        began, finished = _time(job.get("started_at")), _time(job.get("completed_at"))
        if (began is not None and began >= end) or (finished is not None and finished <= start):
            continue
        if job["id"] in unresolved:
            usage["unresolved_retry_job_ids"].append(job["id"])
            data_errors.append(f"Job {job['id']} has unresolved retry execution provenance")
            continue
        if job["id"] in aliases:
            usage["inherited_job_aliases"].append({
                "job_id": job["id"], "original_job_id": aliases[job["id"]],
            })
            elapsed = _seconds(max(began, start), min(finished, end))
            usage["inherited_minutes_excluded"] += (elapsed or 0) / 60
            continue
        if began is None:
            usage["missing_start_jobs"] += 1
            if job.get("status") == "completed":
                data_errors.append(f"Completed job {job['id']} has a missing or invalid start time")
            continue
        if finished is None:
            usage["incomplete_jobs"] += 1
            if job.get("status") == "completed":
                data_errors.append(f"Completed job {job['id']} has a missing or invalid completion time")
            if job.get("status") == "in_progress" and collected_at is not None and collected_at >= end:
                lower = _seconds(max(began, start), end)
                usage["incomplete_lower_bound_minutes"] += (lower or 0) / 60
            continue
        elapsed = _seconds(max(began, start), min(finished, end))
        if elapsed is None:
            data_errors.append(f"Job {job['id']} has an invalid execution interval")
            continue
        minutes = elapsed / 60
        if began < start or finished > end:
            usage["boundary_jobs"] += 1
        if event == "pull_request_unknown_base":
            usage["unknown_base_minutes"] += minutes
        else:
            usage["total_minutes"] += minutes
            usage["counted_jobs"] += 1
            if job.get("conclusion") == "cancelled":
                usage["cancelled_minutes"] += minutes
            if job.get("run_attempt", 1) > 1:
                usage["rerun_minutes"] += minutes
        by_event[event]["seconds"] += elapsed
        by_event[event]["jobs"] += 1
        labels = job.get("labels") or []
        runner = ", ".join(sorted(str(label) for label in labels)) or "unknown"
        by_runner[(event, runner)]["seconds"] += elapsed
        by_runner[(event, runner)]["jobs"] += 1
        delay = _seconds(_attempt_started(run, jobs), began)
        if delay is not None:
            delays.append({"job_id": job["id"], "run_id": job.get("run_id"), "name": job.get("name"),
                           "seconds": delay, "url": job.get("html_url")})
        if event == "merge_group":
            routes[job.get("name") or "unknown"] += 1
        for step in job.get("steps", []):
            step_start, step_end = _time(step.get("started_at")), _time(step.get("completed_at"))
            if step_start is None or step_end is None or step_end <= start or step_start >= end:
                continue
            duration = _seconds(max(step_start, start), min(step_end, end))
            if duration is not None and step.get("conclusion") != "skipped":
                step_rows.append({"job_id": job["id"], "run_id": job.get("run_id"), "job": job.get("name"),
                                  "number": step.get("number"), "name": step.get("name"), "seconds": duration,
                                  "url": job.get("html_url")})
    for key, value in usage.items():
        if isinstance(value, float):
            usage[key] = round(value, 6)
    usage["by_event"] = [{"event": event, "minutes": round(values["seconds"] / 60, 6), "jobs": values["jobs"]}
                         for event, values in sorted(by_event.items())]
    usage["by_runner"] = [{"event": event, "runner_class": runner, "minutes": round(values["seconds"] / 60, 6), "jobs": values["jobs"]}
                          for (event, runner), values in sorted(by_runner.items())]
    usage["inherited_job_aliases"].sort(key=lambda row: row["job_id"])
    usage["unresolved_retry_job_ids"].sort()
    usage["accounting"] = "unique observed executions, excluding verified earlier-attempt job aliases, clipped to [from,to); execution minutes"
    bottlenecks = {
        "slowest_steps": sorted(step_rows, key=lambda row: (-row["seconds"], row["job_id"], row["number"] or 0))[:20],
        "run_to_job_start": sorted(delays, key=lambda row: (-row["seconds"], row["job_id"]))[:20],
        "start_delay_basis": "run start to job start includes dependency and scheduler delay",
        "observed_group_jobs": [{"name": name, "started_completed_jobs": count} for name, count in sorted(routes.items())],
        "route_mix": "unavailable; observed job execution is listed without inferring route outputs",
        "cache_state": "unavailable; cache hit/miss logs were not collected",
    }
    return usage, bottlenecks


def analyze(snapshot: dict[str, Any]) -> dict[str, Any]:
    """Analyze a sanitized capture without network access or wall-clock input."""
    if snapshot.get("schema_version") != 1:
        raise ValueError("Unsupported merge-queue capture schema")
    start = _time(snapshot.get("window", {}).get("from"))
    end = _time(snapshot.get("window", {}).get("to"))
    if start is None or end is None or start >= end:
        raise ValueError("Capture requires an ordered UTC [from,to) window")
    warnings: list[str] = list(snapshot.get("coverage", {}).get("warnings", []))
    data_errors: list[str] = []
    runs, run_conflicts = _deduplicate(snapshot.get("runs", []), "workflow attempt", warnings, ("id", "run_attempt"))
    jobs, job_conflicts = _deduplicate(snapshot.get("jobs", []), "job", warnings)
    checks, check_conflicts = _deduplicate(snapshot.get("check_runs", []), "check", warnings)
    if run_conflicts:
        warnings.append("Conflicting workflow attempts make the observation incomplete")
    groups = _groups(snapshot, runs, jobs, checks, start, end, job_conflicts | check_conflicts, run_conflicts, warnings, data_errors)
    episodes = _episodes(snapshot, groups, start, end, warnings, data_errors)
    usage, bottlenecks = _runner_usage(snapshot, runs, jobs, start, end, data_errors)
    cohort = [group for group in groups if group["in_window"]]
    observed_episodes = [episode for episode in episodes if episode["in_window"]]
    landed = [episode for episode in episodes if episode["status"] == "landed"
              and start <= _time(episode["landed_at"]) < end]
    landed_prs = len({episode["pr_number"] for episode in landed})
    hours = (end - start).total_seconds() / 3600
    green = [group for group in cohort if group["status"] == "green"]
    joined_shas = {sha for episode in episodes for sha in episode["group_shas"]}
    statuses = Counter(group["status"] for group in cohort)
    metrics = {
        "group_count": len(cohort), "green_groups": len(green), "group_statuses": dict(sorted(statuses.items())),
        "ever_green_groups": sum(group["first_green_at"] is not None for group in cohort),
        "unjoined_groups": sum(group["head_sha"] not in joined_shas for group in cohort),
        "groups_before_window": len(groups) - len(cohort), "landed_prs": landed_prs,
        "throughput_per_hour": round(landed_prs / hours, 6), "observed_hours": round(hours, 6),
        "backlogged_hours": None, "backlogged_throughput_per_hour": None,
        "new_candidate_shas": len(cohort), "retry_attempts": sum(group["retry_attempts"] for group in groups),
        "reenqueue_episodes": sum(episode["episode"] > 1 for episode in observed_episodes),
        "removed_episodes": sum(episode["status"] == "removed" for episode in observed_episodes),
        "open_episodes": sum(episode["status"] == "queued" for episode in observed_episodes),
        "unattributed_merges": sum(episode["status"] == "merged_unattributed" for episode in observed_episodes),
        "unknown_group_associations": sum(not episode["group_shas"] for episode in observed_episodes),
        "time_to_green_seconds": _distribution([group["time_to_green_seconds"] for group in cohort]),
        "queue_wait_seconds": _distribution([episode["queue_wait_seconds"] for episode in observed_episodes]),
        "time_to_land_seconds": _distribution([episode["time_to_land_seconds"] for episode in observed_episodes]),
        "runner_minutes_per_landed_pr": round(usage["total_minutes"] / landed_prs, 6) if landed_prs else None,
    }
    coverage = dict(snapshot.get("coverage", {}))
    coverage["api_complete"] = coverage.get("complete") is True
    coverage["data_errors"] = sorted(set(data_errors))
    coverage["complete"] = coverage["api_complete"] and not (run_conflicts or job_conflicts or check_conflicts or data_errors)
    coverage["metric_scope"] = "captured run-creation cohort; earlier-created runs/reruns may be outside collection"
    coverage["sample_status"] = "provisional"
    bottlenecks["latest_required_checks"] = [
        {"head_sha": group["head_sha"], "context": group["latest_required_context"],
         "seconds": group["time_to_green_seconds"], "status": group["status"]} for group in cohort]
    bottlenecks["prerequisite_chains"] = _prerequisite_chains(snapshot, groups, jobs, end)
    return {
        "schema_version": 1, "repository": snapshot["repository"], "branch": snapshot["branch"],
        "window": {"from": _iso(start), "to": _iso(end)}, "collected_at": snapshot.get("collected_at"),
        "collector_revision": snapshot.get("collector_revision"), "coverage": coverage,
        "queue_policy": snapshot.get("queue_policy"), "metrics": metrics, "runner_usage": usage,
        "groups": groups, "episodes": episodes, "bottlenecks": bottlenecks, "warnings": sorted(set(warnings)),
    }


def _cell(value: Any) -> str:
    if value is None:
        return "Unavailable"
    return str(value).replace("\n", " ").replace("|", "\\|")


def render_markdown(report: dict[str, Any]) -> str:
    """Render the same report deterministically for a reviewer."""
    metric, usage, coverage = report["metrics"], report["runner_usage"], report["coverage"]
    lines = [
        "# Merge queue measurement", "",
        f"Repository `{report['repository']}`, branch `{report['branch']}`.", "",
        f"UTC window `[{report['window']['from']}, {report['window']['to']})`.", "",
        f"Collector revision `{report.get('collector_revision')}`. Capture time `{report.get('collected_at')}`.", "",
        f"Analysis revision `{report.get('analysis_revision', report.get('collector_revision'))}`.", "",
        "## Coverage", "",
        f"Requested API collection is {'complete' if coverage['api_complete'] else 'incomplete'}. Observation coverage is {'complete' if coverage['complete'] else 'incomplete'}. The sample is provisional.",
        coverage.get("metric_scope", ""), coverage.get("boundary_note", ""), "",
        f"Scan begins at `{coverage.get('scan_from', 'unknown')}`. Earlier groups retained for joins {metric['groups_before_window']}.", "",
        "## Measurements", "",
        "| Measure | Value |", "| --- | --- |",
        f"| Candidate groups created in window | {metric['group_count']} |",
        f"| Groups with all required successes | {metric['green_groups']} |",
        f"| Groups observed green at least once | {metric['ever_green_groups']} |",
        f"| Groups without an associated queue episode | {metric['unjoined_groups']} |",
        f"| Attributable landed PRs | {metric['landed_prs']} |",
        f"| Landed PRs per observed hour | {metric['throughput_per_hour']} |",
        f"| Unique candidate SHAs / additional attempts | {metric['new_candidate_shas']} / {metric['retry_attempts']} |",
        f"| Known runner execution minutes | {usage['total_minutes']} |",
        f"| Runner execution minutes per landed PR | {_cell(metric['runner_minutes_per_landed_pr'])} |",
        f"| Cancelled / rerun execution minutes | {usage['cancelled_minutes']} / {usage['rerun_minutes']} |",
        f"| Inherited retry rows / duplicate minutes excluded | {len(usage['inherited_job_aliases'])} / {usage['inherited_minutes_excluded']} |",
        f"| Unresolved retry execution rows | {len(usage['unresolved_retry_job_ids'])} |",
        f"| Incomplete / missing-start jobs | {usage['incomplete_jobs']} / {usage['missing_start_jobs']} |",
        f"| Incomplete-job lower-bound minutes, additional to known total | {usage['incomplete_lower_bound_minutes']} |",
        f"| Unknown PR-base minutes, excluded from known total | {usage['unknown_base_minutes']} |",
        f"| Boundary-clipped jobs | {usage['boundary_jobs']} |", "",
        "| Duration in seconds | Samples | Excluded | p50 | p95 |", "| --- | --- | --- | --- | --- |",
    ]
    for key in ("time_to_green_seconds", "queue_wait_seconds", "time_to_land_seconds"):
        row = metric[key]
        lines.append(f"| {key} | {row['count']} | {row['excluded']} | {_cell(row['p50'])} | {_cell(row['p95'])} |")
    lines.extend([
        "", "Percentiles use nearest rank. Time to green ends at the first instant all registered checks are successful, using first workflow creation as the checks-request proxy.",
        "Group state reflects effective evidence at the window end, including later reruns.",
        "Throughput divides distinct attributable landings by the full window hours. Queue-depth/backlogged throughput is unavailable.",
        "Execution minutes sum observed completed execution intervals after clipping to the window; verified earlier-attempt aliases are not additional execution. Unresolved retry rows are excluded and make coverage incomplete. These values describe observed execution time, not billing.",
        "", "## Runner phases", "", "| Event | Jobs | Execution minutes |", "| --- | --- | --- |",
    ])
    for row in usage["by_event"]:
        lines.append(f"| {_cell(row['event'])} | {row['jobs']} | {row['minutes']} |")
    lines.extend(["", "| Event | Runner labels | Jobs | Execution minutes |", "| --- | --- | --- | --- |"])
    for row in usage["by_runner"]:
        lines.append(f"| {_cell(row['event'])} | {_cell(row['runner_class'])} | {row['jobs']} | {row['minutes']} |")
    policy = report.get("queue_policy")
    if isinstance(policy, dict):
        lines.extend(["", "## Sampled queue settings", "",
                      f"Policy observation time `{policy.get('observed_at', 'unknown')}`. Historical settings during the window require their own evidence.", "",
                      "| Ruleset | Setting | Sampled value |", "| --- | --- | --- |"])
        for rule in policy.get("rules", []):
            if rule.get("type") == "merge_queue":
                for name, value in sorted(rule.get("parameters", {}).items()):
                    lines.append(f"| {_cell(rule.get('ruleset_id'))} | {_cell(name)} | {_cell(value)} |")
    lines.extend(["", "## Candidate groups", "", "| SHA | State | Seconds to green | Latest required check |", "| --- | --- | --- | --- |"])
    for group in report["groups"]:
        lines.append(f"| `{group['head_sha']}` | {group['status']} | {_cell(group['time_to_green_seconds'])} | {_cell(group['latest_required_context'])} |")
    lines.extend(["", "## Queue episodes", "", "| PR / episode | State | Candidate SHAs | Landed SHA | Queue wait seconds | Time to land seconds |", "| --- | --- | --- | --- | --- | --- |"])
    for episode in report["episodes"]:
        lines.append(f"| #{episode['pr_number']} / {episode['episode']} | {episode['status']} | {_cell(', '.join(episode['group_shas']) or None)} | {_cell(episode['landed_sha'])} | {_cell(episode['queue_wait_seconds'])} | {_cell(episode['time_to_land_seconds'])} |")
    lines.extend(["", "## Profiling leads", "", report["bottlenecks"]["start_delay_basis"] + ".",
                  "Route mix and cache state remain unavailable. The JSON report lists observed group jobs and declared gate prerequisites.", "",
                  "| Job / step | Window execution seconds | Evidence |", "| --- | --- | --- |"])
    for row in report["bottlenecks"]["slowest_steps"][:10]:
        lines.append(f"| {_cell(row['job'])} / {_cell(row['name'])} | {row['seconds']} | {_cell(row['url'])} |")
    lines.extend(["", "## Latest required-check prerequisites", "",
                  "Delay after prerequisites includes orchestration and scheduling. Missing or dynamic runtime names remain unavailable.", "",
                  "| Candidate | Gate | Workflow job | Observed conclusion | Seconds after prerequisites | Evidence |",
                  "| --- | --- | --- | --- | --- | --- |"])
    for chain in report["bottlenecks"]["prerequisite_chains"]:
        for node in chain["nodes"]:
            lines.append(f"| `{chain['head_sha']}` | {_cell(chain['context'])} | {_cell(node['job'])} | {_cell(node['conclusion'])} | {_cell(node['after_needs_completion_seconds'])} | {_cell(node['url'])} |")
    lines.extend(["", "The largest observed steps are profiling leads. Compare matched routes, runner classes and cache conditions before selecting a change.", "",
                  "## Collection diagnostics", ""])
    diagnostics = report["warnings"] + coverage.get("data_errors", []) + [str(error) for error in coverage.get("errors", [])]
    lines.extend(f"- {_cell(message)}" for message in diagnostics)
    if not diagnostics:
        lines.append("No collection diagnostics were reported for the requested API scope.")
    return "\n".join(lines) + "\n"
