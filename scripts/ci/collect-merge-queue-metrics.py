#!/usr/bin/env python3
"""Capture read-only GitHub queue evidence and replay deterministic metrics."""
from __future__ import annotations

import argparse
import base64
import datetime as dt
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import quote, urlencode

from required_check_contract import GitHubApi, _jobs, _needs_list, exact_entries, load_required_check_registry

ROOT = Path(__file__).resolve().parents[2]
UTC = dt.timezone.utc
RUN_FIELDS = (
    "id", "run_attempt", "check_suite_id", "workflow_id", "path", "name", "event",
    "head_sha", "head_branch", "created_at", "run_started_at", "updated_at",
    "status", "conclusion", "html_url",
)
JOB_FIELDS = (
    "id", "run_id", "run_attempt", "name", "head_sha", "status", "conclusion",
    "started_at", "completed_at", "labels", "html_url", "check_run_url",
)
CHECK_FIELDS = (
    "id", "name", "head_sha", "status", "conclusion", "started_at", "completed_at",
    "html_url", "details_url",
)
STEP_FIELDS = ("number", "name", "status", "conclusion", "started_at", "completed_at")
TIMELINE_EVENTS = {"added_to_merge_queue", "removed_from_merge_queue", "merged"}


def pick(value, fields):
    return {key: value[key] for key in fields if key in value}


def timestamp(value):
    if not isinstance(value, str):
        raise ValueError("Expected an explicit UTC timestamp")
    parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None or parsed.utcoffset() != dt.timedelta(0):
        raise ValueError("Timestamps must include UTC Z or +00:00")
    return parsed.astimezone(UTC)


def iso(value):
    return value.isoformat().replace("+00:00", "Z")


def canonical(value):
    return json.dumps(value, sort_keys=True, ensure_ascii=False, indent=2) + "\n"


def revision():
    digest = hashlib.sha256()
    for name in ("collect-merge-queue-metrics.py", "merge_queue_metrics.py", "required_check_contract.py"):
        digest.update(name.encode())
        digest.update(Path(__file__).with_name(name).read_bytes())
    return "sha256:" + digest.hexdigest()


class Collector:
    """Use GET requests only and retain partial coverage when an endpoint fails."""

    def __init__(self, api, repository, branch, start, end, scan_from, registry):
        self.api = api
        self.repository = repository
        self.prefix = f"repos/{repository}"
        self.branch = branch
        self.start = start
        self.end = end
        self.scan_from = scan_from
        self.registry = registry
        self.errors = []
        self.warnings = []
        self.stopped = False
        self.pull_requests = {}
        self.commit_pulls = {}
        self.excluded_runs = {}

    def error(self, endpoint, reason, status=None):
        self.errors.append({"endpoint": endpoint, "reason": reason, "status": status})

    def get(self, path):
        if self.stopped:
            return None
        try:
            payload = self.api.get(path)
            if payload is None:
                self.error(path, "Empty API response")
            return payload
        except (RuntimeError, ValueError, OSError) as exc:
            cause = exc.__cause__ or exc
            status = cause.code if isinstance(cause, HTTPError) else None
            self.error(path, type(cause).__name__, status)
            # Preserve already collected evidence without repeatedly hitting a limit.
            if status in {403, 429}:
                self.stopped = True
            return None

    def pages(self, path, key=None, first=None, stop_updated_before=None):
        records = {}
        declared = None
        for page in range(1, 1001):
            separator = "&" if "?" in path else "?"
            endpoint = f"{path}{separator}per_page=100&page={page}"
            payload = first if page == 1 and first is not None else self.get(endpoint)
            if payload is None:
                break
            batch = payload.get(key) if key and isinstance(payload, dict) else payload
            total = payload.get("total_count") if isinstance(payload, dict) else None
            if not isinstance(batch, list) or any(not isinstance(item, dict) for item in batch):
                self.error(endpoint, "Malformed pagination page")
                break
            if key and (type(total) is not int or total < 0):
                self.error(endpoint, "Missing or invalid total_count")
                break
            if declared is not None and total != declared:
                self.error(endpoint, "total_count changed while collecting")
            declared = total
            previous_size = len(records)
            for item in batch:
                identity = item.get("id")
                if identity is None:
                    identity = canonical(item)
                if identity in records and records[identity] != item:
                    self.error(endpoint, "Conflicting repeated record")
                    item = max((records[identity], item), key=canonical)
                records[identity] = item
            if stop_updated_before and batch:
                last_updated = batch[-1].get("updated_at")
                try:
                    if timestamp(last_updated) < stop_updated_before:
                        break
                except (ValueError, OverflowError):
                    self.error(endpoint, "PR page has no valid updated_at timestamp")
            if declared is not None and len(records) >= declared:
                if len(records) > declared:
                    self.error(endpoint, "Unique records exceed total_count")
                break
            if not batch or (declared is None and len(batch) < 100):
                if declared is not None and len(records) < declared:
                    self.error(endpoint, "Pagination ended before total_count")
                break
            if len(records) == previous_size:
                self.error(endpoint, "Pagination made no progress")
                break
        else:
            self.error(path, "Pagination exceeded 1000 pages")
        return list(records.values())

    def runs_between(self, start, end):
        query = urlencode({"created": f"{iso(start)}..{iso(end)}"})
        path = f"{self.prefix}/actions/runs?{query}"
        first = self.get(path + "&per_page=100&page=1")
        if not isinstance(first, dict):
            if first is not None:
                self.error(path, "Malformed workflow-run response")
            return []
        total = first.get("total_count")
        if type(total) is not int or total < 0:
            self.error(path, "Missing or invalid total_count")
            return []
        if not isinstance(first.get("workflow_runs"), list):
            self.error(path, "Malformed workflow-run response")
            return []
        if total >= 1000:
            seconds = int((end - start).total_seconds())
            if seconds <= 1:
                self.error(path, "GitHub's 1000-run search cap reached within one second")
                return first.get("workflow_runs", [])
            midpoint = start + dt.timedelta(seconds=seconds // 2)
            return self.runs_between(start, midpoint) + self.runs_between(midpoint, end)
        return self.pages(path, "workflow_runs", first=first)

    def remember_pr(self, value):
        number = value.get("number")
        if type(number) is not int:
            return
        old = self.pull_requests.get(number, {})
        self.pull_requests[number] = {**old, **value}
        for key in ("base", "head"):
            self.pull_requests[number][key] = {**old.get(key, {}), **value.get(key, {})}

    def associated_prs(self, sha):
        if sha not in self.commit_pulls:
            values = self.pages(f"{self.prefix}/commits/{quote(sha, safe='')}/pulls")
            for value in values:
                self.remember_pr(value)
            self.commit_pulls[sha] = sorted({p["number"] for p in values if type(p.get("number")) is int})
        return self.commit_pulls[sha]

    def include_run(self, run):
        event = run.get("event")
        if event == "merge_group":
            group_ref = str(run.get("head_branch", ""))
            target, separator, entry = group_ref.rpartition("/")
            return bool(separator and target == f"gh-readonly-queue/{self.branch}"
                        and re.fullmatch(r"pr-\d+-[0-9a-f]+", entry))
        if event == "push":
            return run.get("head_branch") == self.branch
        if event == "pull_request":
            numbers = []
            for pr in run.get("pull_requests", []):
                if not isinstance(pr, dict) or type(pr.get("number")) is not int:
                    self.error(f"actions/runs/{run['id']}", "Invalid PR reference")
                    continue
                self.remember_pr(pr)
                numbers.append(pr["number"])
            if not numbers:
                numbers = self.associated_prs(run["head_sha"])
            if not numbers:
                self.warnings.append(f"PR run {run['id']} has no verifiable target-branch association")
            run["pull_requests"] = [self.pull_requests[number] for number in numbers]
            return any(self.pull_requests[n].get("base", {}).get("ref") == self.branch for n in numbers)
        return False

    def capture(self):
        collected_at = iso(dt.datetime.now(UTC))
        collector_revision = revision()
        runs = {}
        raw_runs = {}
        for run in self.runs_between(self.scan_from, self.end):
            if not isinstance(run, dict) or type(run.get("id")) is not int:
                self.error("actions/runs", "Run is missing an integer ID")
                continue
            prior = raw_runs.get(run["id"])
            if prior and prior != run:
                self.error("actions/runs", "Conflicting repeated run")
                run = max((prior, run), key=lambda value: (value.get("updated_at", ""), canonical(value)))
            raw_runs[run["id"]] = run
        for run in raw_runs.values():
            try:
                created = timestamp(run.get("created_at"))
            except (ValueError, OverflowError):
                self.error(f"actions/runs/{run['id']}", "Run has no valid creation timestamp")
                continue
            attempt = run.get("run_attempt", 1)
            if type(attempt) is not int or attempt < 1 or not isinstance(run.get("head_sha"), str) or not run["head_sha"]:
                self.error(f"actions/runs/{run['id']}", "Run has invalid attempt or candidate identity")
                continue
            if not self.scan_from <= created < self.end:
                continue
            if self.include_run(run):
                runs[run["id"]] = run
            else:
                event = run.get("event", "unknown")
                self.excluded_runs[event] = self.excluded_runs.get(event, 0) + 1

        jobs, attempts = [], []
        for run in sorted(runs.values(), key=lambda value: value["id"]):
            for attempt in range(1, int(run.get("run_attempt", 1)) + 1):
                if self.stopped:
                    break
                attempt_run = run
                if attempt != run.get("run_attempt", 1):
                    attempt_run = self.get(f"{self.prefix}/actions/runs/{run['id']}/attempts/{attempt}")
                if not isinstance(attempt_run, dict):
                    continue
                selected_run = pick(attempt_run, RUN_FIELDS)
                selected_run["pull_requests"] = [
                    {"number": pr["number"], "base": pick(pr.get("base", {}), ("ref", "sha")),
                     "head": pick(pr.get("head", {}), ("sha",))}
                    for pr in run.get("pull_requests", [])
                ]
                attempts.append(selected_run)
                path = f"{self.prefix}/actions/runs/{run['id']}/attempts/{attempt}/jobs"
                for job in self.pages(path, "jobs"):
                    selected = pick(job, JOB_FIELDS)
                    # The endpoint supplies attempt provenance for older API responses.
                    selected.setdefault("run_attempt", attempt)
                    selected.setdefault("run_id", run["id"])
                    selected["steps"] = [pick(step, STEP_FIELDS) for step in job.get("steps", [])]
                    jobs.append(selected)

        check_runs, workflow_jobs = [], {}
        group_shas = sorted({run["head_sha"] for run in runs.values() if run["event"] == "merge_group"})
        for sha in group_shas:
            self.associated_prs(sha)
            path = f"{self.prefix}/commits/{sha}/check-runs?filter=all"
            for check in self.pages(path, "check_runs"):
                selected = pick(check, CHECK_FIELDS)
                selected["app"] = pick(check.get("app", {}), ("id", "slug"))
                selected["check_suite"] = pick(check.get("check_suite", {}), ("id",))
                check_runs.append(selected)
            workflow_jobs[sha] = {}
            for workflow in sorted({item["workflow"] for item in exact_entries(self.registry)}):
                path = f"{self.prefix}/contents/{quote(workflow, safe='/')}?ref={sha}"
                payload = self.get(path)
                if not isinstance(payload, dict) or payload.get("encoding") != "base64":
                    if payload is not None:
                        self.error(path, "Workflow source is unavailable")
                    continue
                try:
                    source = base64.b64decode(payload["content"]).decode("utf-8")
                    workflow_jobs[sha][workflow] = {
                        job_id: {"name": fields.get("name", job_id), "needs": _needs_list(fields)}
                        for job_id, fields in _jobs(source).items()
                    }
                except (ValueError, KeyError, UnicodeError, OSError, subprocess.SubprocessError) as exc:
                    self.error(path, f"Workflow parsing failed ({type(exc).__name__})")

        # Recently updated PRs cover queue episodes whose runs were deleted or predate the window.
        query = urlencode({"state": "all", "base": self.branch, "sort": "updated", "direction": "desc"})
        for pr in self.pages(f"{self.prefix}/pulls?{query}", stop_updated_before=self.scan_from):
            try:
                updated = timestamp(pr.get("updated_at"))
            except (ValueError, OverflowError):
                self.error(f"pulls/{pr.get('number', 'unknown')}", "PR has no valid updated_at timestamp")
                continue
            if updated >= self.scan_from:
                self.remember_pr(pr)

        timeline, prs = [], []
        for number in sorted(self.pull_requests):
            pr = self.pull_requests[number]
            if pr.get("base", {}).get("ref") != self.branch:
                continue
            # Workflow run PR references omit merged_at and other authoritative PR fields.
            if "merged_at" not in pr:
                detail = self.get(f"{self.prefix}/pulls/{number}")
                if isinstance(detail, dict):
                    pr = detail
            selected = pick(pr, ("number", "merge_commit_sha", "merged_at", "state", "html_url"))
            selected["head"] = pick(pr.get("head", {}), ("sha",))
            selected["base"] = pick(pr.get("base", {}), ("ref", "sha"))
            prs.append(selected)
            for event in self.pages(f"{self.prefix}/issues/{number}/timeline"):
                if event.get("event") in TIMELINE_EVENTS:
                    selected = pick(event, ("id", "event", "created_at", "commit_id", "url"))
                    selected["actor"] = pick(event.get("actor", {}), ("login",))
                    selected["pr_number"] = number
                    timeline.append(selected)

        rules = self.pages(f"{self.prefix}/rules/branches/{quote(self.branch, safe='')}")
        return {
            "schema_version": 1,
            "repository": self.repository,
            "branch": self.branch,
            "window": {"from": iso(self.start), "to": iso(self.end)},
            "collector_revision": collector_revision,
            "collected_at": collected_at,
            "registry": self.registry,
            "runs": attempts,
            "jobs": jobs,
            "check_runs": check_runs,
            "pull_requests": prs,
            "timeline": timeline,
            "commit_pulls": [{"head_sha": sha, "pr_numbers": numbers} for sha, numbers in sorted(self.commit_pulls.items())],
            "workflow_jobs": workflow_jobs,
            "queue_policy": {
                "observed_at": iso(dt.datetime.now(UTC)),
                "rules": [pick(rule, ("type", "parameters", "ruleset_id")) for rule in rules if rule.get("type") == "merge_queue"],
            },
            "coverage": {
                "complete": not self.errors,
                "errors": self.errors,
                "warnings": sorted(set(self.warnings)),
                "scan_from": iso(self.scan_from),
                "excluded_runs_by_event": self.excluded_runs,
                "boundary_note": "Capture covers runs originally created in [scan_from, window.to). Earlier-created runs and their later reruns may be absent. Job execution is clipped to the reporting window. Sampled rules describe collection time.",
            },
        }


def write_outputs(outputs):
    prepared = []
    try:
        for target, content in outputs:
            target.parent.mkdir(parents=True, exist_ok=True)
            with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=target.parent, delete=False) as stream:
                stream.write(content)
                prepared.append((Path(stream.name), target))
        for temporary, target in prepared:
            temporary.replace(target)
    finally:
        for temporary, _ in prepared:
            temporary.unlink(missing_ok=True)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repository", help="owner/name, required for a live capture")
    parser.add_argument("--branch", help="target branch, default main")
    parser.add_argument("--from", dest="start", help="inclusive UTC timestamp")
    parser.add_argument("--to", dest="end", help="exclusive UTC timestamp")
    parser.add_argument("--scan-from", help="earliest original run creation to inspect, default 24h before --from")
    parser.add_argument("--replay", type=Path, help="sanitized capture to replay offline")
    parser.add_argument("--snapshot-out", type=Path, help="save sanitized collection inputs")
    parser.add_argument("--json-out", required=True, type=Path)
    parser.add_argument("--markdown-out", required=True, type=Path)
    args = parser.parse_args(argv)
    try:
        destinations = [p.resolve() for p in (args.json_out, args.markdown_out, args.snapshot_out) if p]
        if len(set(destinations)) != len(destinations) or (args.replay and args.replay.resolve() in destinations):
            raise ValueError("Input and output paths must be distinct")
        if args.replay:
            if any((args.repository, args.branch, args.start, args.end, args.scan_from)):
                raise ValueError("Replay uses the capture's repository, branch and window")
            snapshot = json.loads(args.replay.read_text(encoding="utf-8"))
        else:
            if not args.repository or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9][A-Za-z0-9_.-]*", args.repository):
                raise ValueError("--repository must be owner/name")
            start, end = timestamp(args.start), timestamp(args.end)
            scan_from = timestamp(args.scan_from) if args.scan_from else start - dt.timedelta(hours=24)
            if not scan_from <= start < end:
                raise ValueError("Require scan_from <= from < to")
            if end > dt.datetime.now(UTC):
                raise ValueError("The reporting window must end at or before collection time")
            branch = args.branch or "main"
            if not branch or any(ord(char) < 32 for char in branch):
                raise ValueError("Invalid target branch")
            api = GitHubApi(os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN"))
            snapshot = Collector(api, args.repository, branch, start, end, scan_from, load_required_check_registry()).capture()
        if args.snapshot_out:
            write_outputs([(args.snapshot_out, canonical(snapshot))])
        from merge_queue_metrics import analyze, render_markdown
        report = analyze(snapshot)
        report["analysis_revision"] = revision()
        outputs = [(args.json_out, canonical(report)), (args.markdown_out, render_markdown(report))]
        write_outputs(outputs)
        print(f"Wrote {args.json_out} and {args.markdown_out}")
        return 0 if report["coverage"].get("complete") else 2
    except (OSError, ValueError, KeyError, RuntimeError) as exc:
        print(f"Queue metrics failed: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
