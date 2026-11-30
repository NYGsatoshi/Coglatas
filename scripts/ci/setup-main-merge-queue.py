"""Plan or install the reviewed queue policy for Coglatate/Coglatas main."""
import argparse
import json
import os
import subprocess
import sys
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, build_opener

from required_check_contract import _RejectGitHubRedirects, expanded_checks

ROOT = Path(__file__).resolve().parents[2]
REPO = "Coglatate/Coglatas"
POLICY = "governance/rulesets/main-merge-queue.json"
REGISTRY = "governance/required-checks.json"


def api(path, payload=None):
    headers = {"Accept": "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28"}
    if token := os.environ.get("GH_TOKEN"):
        headers["Authorization"] = f"Bearer {token}"
    body = None if payload is None else json.dumps(payload).encode()
    if body is not None:
        headers["Content-Type"] = "application/json"
    req = Request(f"https://api.github.com/repos/{REPO}{path}", data=body, headers=headers)
    with build_opener(_RejectGitHubRedirects()).open(req, timeout=30) as result:
        return json.load(result)


def pages(path):
    separator = "&" if "?" in path else "?"
    page = 1
    while True:
        batch = api(f"{path}{separator}per_page=100&page={page}")
        yield from batch
        if len(batch) < 100:
            return
        page += 1


def check_producers(effective, classic, registry):
    expected = {(c["context"], c["ruleset_integration_id"]) for c in registry}
    actual = {
        (entry["context"], entry.get("integration_id"))
        for rule in effective if rule["type"] == "required_status_checks"
        for entry in rule["parameters"]["required_status_checks"]
    }
    # Classic branch protection may report both legacy context names and App-bound checks.
    pinned = {(entry["context"], entry.get("app_id")) for entry in classic.get("checks", [])}
    unbound = set(classic.get("contexts", [])) - {name for name, _ in pinned}
    actual.update(pinned)
    actual.update((name, None) for name in unbound)
    if not expected or actual != expected:
        raise ValueError(f"Live required checks differ from queue producers: {sorted(map(str, actual ^ expected))}")
    for rule in effective:
        if rule["type"] == "pull_request" and "squash" not in rule["parameters"].get(
            "allowed_merge_methods", ["squash"]
        ):
            raise ValueError("An active pull request rule excludes squash merges")
        if rule["type"] in {"workflows", "required_deployments", "code_scanning", "code_quality"}:
            raise ValueError(f"Review queue support for the additional rule: {rule['type']}")


def require_landed(ref, paths):
    for path in sorted(paths):
        blob = subprocess.check_output(["git", "hash-object", "--", path], cwd=ROOT, text=True).strip()
        if api(f"/contents/{path}?ref={ref}")["sha"] != blob:
            raise ValueError(f"The reviewed file differs from main: {path}")


def install(apply):
    desired = json.loads((ROOT / POLICY).read_text())
    registry = expanded_checks(json.loads((ROOT / REGISTRY).read_text()), {"all-pr"})
    repo = api("")
    if (repo["id"], repo["default_branch"]) != (1261244608, "main") or repo.get("allow_squash_merge") is False:
        raise ValueError("Unexpected repository, default branch, or squash setting")

    main = api("/branches/main")
    rules = list(pages("/rules/branches/main"))
    check_producers(rules, main["protection"].get("required_status_checks", {}), registry)
    queues = [r for r in rules if r["type"] == "merge_queue"]
    named = [r for r in pages("/rulesets?includes_parents=true") if r["name"] == desired["name"]]
    if named:
        if len(named) != 1 or named[0]["source_type"] != "Repository" or named[0]["source"] != REPO:
            raise ValueError("The queue ruleset name is ambiguous or inherited")
        current = api(f"/rulesets/{named[0]['id']}")
        # GitHub omits bypass_actors for read-only callers. Only an administrator
        # can attest to the complete configuration during an apply.
        keys = set(desired)
        if not apply and "bypass_actors" not in current:
            keys.remove("bypass_actors")
        if any(current.get(key) != desired[key] for key in keys):
            raise ValueError("The existing named ruleset has drifted; inspect it before changing settings")
        if [r["ruleset_id"] for r in queues] != [named[0]["id"]]:
            raise ValueError("The effective merge queue differs from the reviewed ruleset")
        print(f"Queue already active: {named[0]['id']}")
        return
    if queues:
        raise ValueError("A different merge queue already applies to main")
    print(f"Plan: create {desired['name']} for refs/heads/main; {len(registry)} required check producers match")
    if not apply:
        return
    if not os.environ.get("GH_TOKEN"):
        raise ValueError("Set GH_TOKEN to a repository-scoped Administration:write credential for --apply")
    # Even a manual invocation cannot activate this policy from an unmerged PR.
    require_landed(main["commit"]["sha"], {
        POLICY, REGISTRY, "scripts/ci/setup-main-merge-queue.py", *(c["workflow"] for c in registry)
    })
    created = api("/rulesets", desired)
    effective = list(pages("/rules/branches/main"))
    if not any(r["type"] == "merge_queue" and r["ruleset_id"] == created["id"]
               and r["parameters"] == desired["rules"][0]["parameters"] for r in effective):
        raise ValueError(f"Ruleset {created['id']} created; effective settings pending. Rerun to verify.")
    print(f"Active on main: https://github.com/{REPO}/rules/{created['id']}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apply", action="store_true", help="create the queue after its CI has landed")
    try:
        install(parser.parse_args().apply)
    except (HTTPError, URLError, TimeoutError, ValueError, KeyError, RuntimeError) as error:
        sys.exit(str(error))
