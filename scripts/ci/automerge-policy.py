#!/usr/bin/env python3
"""Conditional native auto-merge gate and trusted branch updater."""
from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import time
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

REPOSITORY = "NYGsatoshi/Coglatas"
GATE = "automerge-all-ci"
GATE_PATH = ".github/workflows/automerge-all-ci.yml"
ACTIONS_APP = 15368
DEFAULT_EVENTS = {"opened", "reopened", "synchronize"}
REQUIRED = {
    "build-test", "frontend-test", "security-scan",
    "publication-readiness", "functional-fast", "performance-fast",
}
SHA = re.compile(r"[0-9a-f]{40}")
INTERVAL = 60
DEADLINE = 225 * 60


class ApiError(RuntimeError):
    def __init__(self, code):
        self.code = code
        super().__init__(f"GitHub API HTTP {code}")


class API:
    def __init__(self, token):
        if not token:
            raise RuntimeError("Missing GitHub API credential")
        self.token = token

    def get(self, path, **query):
        return self.request(path, query=query)

    def request(self, path, *, method="GET", query=None, body=None):
        if not path.startswith("/") or path.startswith("//"):
            raise RuntimeError("Invalid API path")
        url = "https://api.github.com" + path
        if query:
            url += "?" + urlencode(query)
        request = Request(
            url, method=method,
            data=None if body is None else json.dumps(body).encode(),
            headers={
                "Authorization": "Bearer " + self.token,
                "Accept": "application/vnd.github+json",
                "X-GitHub-Api-Version": "2022-11-28",
                "Content-Type": "application/json",
            },
        )
        try:
            with urlopen(request, timeout=30) as response:
                raw = response.read()
                return json.loads(raw) if raw else None
        except HTTPError as exc:
            raise ApiError(exc.code) from None

    def pages(self, path, key=None, **query):
        results, seen = [], set()
        for page in range(1, 51):
            data = self.get(path, per_page=100, page=page, **query)
            batch = data if key is None else data[key]
            if not isinstance(batch, list):
                raise RuntimeError("Invalid paginated response")
            for item in batch:
                identity = item.get("id")
                if identity is None or identity in seen:
                    raise RuntimeError("Unstable or malformed paginated response")
                seen.add(identity)
                results.append(item)
            if len(batch) < 100:
                if key is not None and data.get("total_count", len(results)) > len(results):
                    raise RuntimeError("Incomplete paginated response")
                return results
        raise RuntimeError("Pagination safety limit exceeded")


def endpoint(suffix):
    return "/repos/" + REPOSITORY + suffix


def auto_enabled(pr):
    if "auto_merge" not in pr:
        raise RuntimeError("Missing authoritative auto-merge state")
    value = pr["auto_merge"]
    if value is None:
        return False
    if not isinstance(value, dict) or not value.get("enabled_by"):
        raise RuntimeError("Malformed auto-merge state")
    return True


def sha(value):
    if not isinstance(value, str) or SHA.fullmatch(value) is None:
        raise RuntimeError("Invalid commit SHA")
    return value


def identity(pr):
    return (
        pr["number"], pr["base"]["repo"]["full_name"],
        pr["base"]["ref"], sha(pr["base"]["sha"]),
        pr["head"]["repo"]["full_name"] if pr["head"]["repo"] else None,
        pr["head"]["ref"], sha(pr["head"]["sha"]),
    )


def candidate(pr, all_prs):
    if pr["state"] != "open" or pr["draft"] or not auto_enabled(pr):
        return False
    _, base_repo, base_ref, _, head_repo, head_ref, _ = identity(pr)
    if base_repo != REPOSITORY or head_repo != REPOSITORY or head_ref in {"main", base_ref}:
        return False
    # Updating a shared branch also changes other PRs.
    matches = [
        other for other in all_prs
        if other["head"]["repo"] is not None
        and other["head"]["repo"]["full_name"] == head_repo
        and other["head"]["ref"] == head_ref
    ]
    return len(matches) == 1 and matches[0]["number"] == pr["number"]


def update(api, mutation_token):
    all_prs = api.pages(endpoint("/pulls"), state="open")
    targets = [pr for pr in all_prs if candidate(pr, all_prs)]
    if not targets:
        print("No eligible auto-merge PRs.")
        return
    writer = API(mutation_token)
    if writer.get("/user")["login"] != REPOSITORY.split("/")[0]:
        raise RuntimeError("Update credential must belong to the repository owner")
    failures = []
    for target in targets:
        number = target["number"]
        path = endpoint(f"/pulls/{number}")
        current = api.get(path)
        if not candidate(current, all_prs) or current["mergeable"] is not True:
            print(f"PR #{number}: not eligible, conflicting, or mergeability unknown.")
            continue
        before = identity(current)
        base, head = before[3], before[6]
        comparison = api.get(endpoint(f"/compare/{base}...{head}"), per_page=1)
        if not isinstance(comparison.get("behind_by"), int):
            raise RuntimeError("Missing branch comparison evidence")
        if comparison["behind_by"] == 0:
            print(f"PR #{number}: already up to date.")
            continue
        all_open = api.pages(endpoint("/pulls"), state="open")
        current = api.get(path)
        if not candidate(current, all_open) or current["mergeable"] is not True or identity(current) != before:
            print(f"PR #{number}: changed during evaluation; deferred.")
            continue
        try:
            writer.request(path + "/update-branch", method="PUT", body={"expected_head_sha": head})
            print(f"PR #{number}: GitHub accepted branch update.")
        except ApiError as exc:
            if exc.code == 422:
                print(f"PR #{number}: GitHub refused update; deferred.")
            else:
                failures.append(number)
                print(f"PR #{number}: update failed (HTTP {exc.code}).")
    if failures:
        raise RuntimeError(f"{len(failures)} branch updates failed")


def matches(pattern, value):
    """Supported GitHub branch/path glob subset; unknown syntax fails closed."""
    if not isinstance(pattern, str) or any(c in pattern for c in "[]?+\\"):
        raise RuntimeError("Unsupported workflow filter pattern")
    pieces = re.split(r"(\*\*/|\*\*|\*)", pattern)
    expression = "".join(
        {"**/": r"(?:.*/)?", "**": r".*", "*": r"[^/]*"}.get(p, re.escape(p))
        for p in pieces
    )
    return re.fullmatch(expression, value) is not None


def selected(patterns, value):
    if isinstance(patterns, str):
        patterns = [patterns]
    result = False
    for pattern in patterns:
        negated = pattern.startswith("!")
        if matches(pattern[1:] if negated else pattern, value):
            result = not negated
    return result


def branch_applies(config, ref):
    if config.get("branches") is not None:
        return selected(config["branches"], ref)
    if config.get("branches-ignore") is not None:
        return not selected(config["branches-ignore"], ref)
    return not ("tags" in config or "tags-ignore" in config)


def paths_apply(config, changed):
    if "paths" in config:
        return any(selected(config["paths"], path) for path in changed)
    if "paths-ignore" in config:
        return any(not selected(config["paths-ignore"], path) for path in changed)
    return True


def events(config):
    if isinstance(config, str):
        return {config: {}}
    if isinstance(config, list):
        return {event: {} for event in config}
    if not isinstance(config, dict):
        raise RuntimeError("Invalid workflow trigger")
    return {event: value or {} for event, value in config.items()}


def expected_workflows(workflows, base_ref, head_ref, changed, action, same_repo):
    result = set()
    for path, raw in workflows.items():
        if path == GATE_PATH:
            continue
        triggers = events(raw)
        if "pull_request" in triggers:
            config = triggers["pull_request"]
            types = set(config.get("types", DEFAULT_EVENTS))
            if (DEFAULT_EVENTS <= types or action in types) and branch_applies(
                config, base_ref
            ) and paths_apply(config, changed):
                result.add((path, "pull_request"))
        if same_repo and "push" in triggers:
            config = triggers["push"]
            # Push path filters depend on the push's before SHA, not PR diff.
            if not ({"paths", "paths-ignore"} & config.keys()) and branch_applies(config, head_ref):
                result.add((path, "push"))
    return result


def inventory():
    # Use the GitHub-hosted Ubuntu Ruby/Psych YAML parser; preserve the on key.
    ruby = r"""
    result = {}
    Dir.glob('.github/workflows/*.{yml,yaml}').sort.each do |path|
      data = YAML.safe_load(File.read(path), permitted_classes: [Date, Time], aliases: true)
      result[path] = data.fetch('on') { data.fetch(true) }
    end
    puts JSON.generate(result)
    """
    return json.loads(subprocess.check_output(
        ["ruby", "-rdate", "-ryaml", "-rjson", "-e", ruby], text=True
    ))


def changed_paths(base, head):
    raw = subprocess.check_output(
        ["git", "diff", "--no-renames", "--name-only", "-z", f"{sha(base)}...{sha(head)}"]
    )
    return [os.fsdecode(path) for path in raw.split(b"\0") if path]


def latest_runs(runs, pr):
    chosen = {}
    for run in runs:
        if run["head_sha"] != pr["head"]["sha"] or run["event"] not in {"pull_request", "push"}:
            continue
        if run["head_branch"] != pr["head"]["ref"]:
            continue
        if (run.get("head_repository") or {}).get("id") != pr["head"]["repo"]["id"]:
            continue
        if run["event"] == "pull_request":
            associated = run.get("pull_requests") or []
            if associated and not any(p["number"] == pr["number"] for p in associated):
                continue
            if not associated and pr["head"]["repo"]["full_name"] != REPOSITORY:
                continue
        path = run["path"].split("@", 1)[0]
        if path == GATE_PATH:
            continue
        key = (path, run["event"])
        old = chosen.get(key)
        if old is None or (run["run_number"], run["id"]) > (old["run_number"], old["id"]):
            chosen[key] = run
    return chosen


def evaluate(expected, runs, checks, statuses):
    """Return blockers; missing or non-green evidence must not pass."""
    blockers = []
    for key in sorted(expected - runs.keys()):
        blockers.append(f"missing workflow: {key[0]} ({key[1]})")
    for key, run in sorted(runs.items()):
        if run["status"] != "completed" or run["conclusion"] not in {"success", "skipped"}:
            blockers.append(f"workflow not successful: {key[0]} ({key[1]})")
    successful_required = set()
    for check in checks:
        app = (check.get("app") or {}).get("id")
        name = check["name"]
        if app == ACTIONS_APP and name == GATE:
            continue
        done = check["status"] == "completed"
        conclusion = check["conclusion"]
        if done and conclusion == "success" and app == ACTIONS_APP:
            successful_required.add(name)
        if not done or (conclusion != "success" and not (
            app == ACTIONS_APP and conclusion == "skipped" and name not in REQUIRED
        )):
            blockers.append(f"check not successful: {name}")
    for name in sorted(REQUIRED - successful_required):
        blockers.append(f"missing successful required check: {name}")
    for status in statuses:
        if status["state"] != "success":
            blockers.append(f"commit status not successful: {status['context']}")
    return blockers


def gate(api):
    with open(os.environ["GITHUB_EVENT_PATH"], encoding="utf-8") as stream:
        event = json.load(stream)
    number = event["pull_request"]["number"]
    head = sha(event["pull_request"]["head"]["sha"])
    base = sha(event["pull_request"]["base"]["sha"])
    merge = sha(os.environ["GITHUB_SHA"])
    path = endpoint(f"/pulls/{number}")
    expected = None
    previous = None
    deadline = time.monotonic() + DEADLINE
    while time.monotonic() < deadline:
        pr = api.get(path)
        if pr["state"] != "open" or pr["head"]["sha"] != head:
            raise RuntimeError("PR head changed; require a new evaluation")
        if not auto_enabled(pr):
            print("Native auto-merge disabled; explicit successful manual-PR gate.")
            return
        if pr["base"]["sha"] != base:
            raise RuntimeError("PR base changed; require a new evaluation")
        if pr["draft"] or pr["mergeable"] is not True or pr["merge_commit_sha"] != merge:
            print("Waiting for exact mergeable PR revision.", flush=True)
            previous = None
            time.sleep(INTERVAL)
            continue
        if pr["head"]["repo"] is None:
            raise RuntimeError("PR head repository unavailable")
        if expected is None:
            expected = expected_workflows(
                inventory(), pr["base"]["ref"], pr["head"]["ref"],
                changed_paths(base, head), event["action"],
                pr["head"]["repo"]["full_name"] == REPOSITORY,
            )
        runs = latest_runs(api.pages(endpoint("/actions/runs"), "workflow_runs", head_sha=head), pr)
        checks, statuses = [], []
        for commit in sorted({head, merge}):
            checks.extend(api.pages(endpoint(f"/commits/{commit}/check-runs"), "check_runs", filter="latest"))
            statuses.extend(api.pages(endpoint(f"/commits/{commit}/status"), "statuses"))
        blockers = evaluate(expected, runs, checks, statuses)
        fingerprint = (
            sorted((key, run["id"], run["run_attempt"]) for key, run in runs.items()),
            sorted(check["id"] for check in checks),
            sorted(status["id"] for status in statuses),
        )
        if not blockers and fingerprint == previous:
            final = api.get(path)
            if identity(final) != identity(pr) or final["state"] != "open":
                raise RuntimeError("PR changed during final verification")
            if not auto_enabled(final):
                print("Auto-merge disabled; explicit manual-PR success.")
                return
            if final["draft"] or final["mergeable"] is not True or final["merge_commit_sha"] != merge:
                raise RuntimeError("Final revision is not eligible")
            print("All applicable observed CI and mandatory revision producers are green.")
            return
        previous = fingerprint if not blockers else None
        print(f"Waiting: {len(blockers)} blocking/missing checks; {len(runs)} workflow runs.", flush=True)
        time.sleep(INTERVAL)
    raise RuntimeError("Auto-merge CI gate timed out; re-run after CI is repaired")


def main():
    if os.environ.get("GITHUB_REPOSITORY") != REPOSITORY:
        raise RuntimeError("Unexpected repository")
    api = API(os.environ.get("GH_TOKEN", ""))
    if sys.argv[1:] == ["gate"]:
        gate(api)
    elif sys.argv[1:] == ["update"]:
        if os.environ.get("GITHUB_REF") != "refs/heads/main":
            raise RuntimeError("Updates require trusted main")
        update(api, os.environ.get("AUTOMERGE_UPDATE_TOKEN", ""))
    else:
        raise RuntimeError("Expected gate or update")


if __name__ == "__main__":
    main()
