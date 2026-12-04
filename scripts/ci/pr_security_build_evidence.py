#!/usr/bin/env python3
"""Admit the exact same-run PR Security build; never admit a cached test verdict."""

from __future__ import annotations

import hashlib
import json
import os
from datetime import datetime
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile

STAMP = "artifacts/ci/dotnet-build-sha"
PRODUCER = ".NET build producer"
WORKFLOW = ".github/workflows/ci.yml"
MAX_TAR_BYTES = 4 * 1024**3
MAX_MEMBERS = 100_000
REQUIRED = {
    "src/Coglatas.Web/bin/Release/net11.0/Coglatas.Web.dll",
    "src/Coglatas.Web/bin/Release/net11.0/Coglatas.Web.deps.json",
    "src/Coglatas.Web/bin/Release/net11.0/Coglatas.Web.runtimeconfig.json",
    "src/Coglatas.Infrastructure/bin/Release/net11.0/Coglatas.Infrastructure.dll",
}
OPTIONAL_INPUTS = ("NuGet.config", "Directory.Build.props", "Directory.Build.targets",
                   "Directory.Packages.props")


class AdmissionError(ValueError):
    """A bounded rejection reason supplied by the admission contract."""


def require(condition, message):
    if not condition:
        raise AdmissionError(message)


def git(root, *args):
    return subprocess.check_output(["/usr/bin/git", "-C", str(root), *args])


def timestamp(value):
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    require(parsed.tzinfo is not None, "Missing timestamp offset.")
    return parsed


def digest(value):
    require(isinstance(value, str), "Missing digest.")
    value = value.removeprefix("sha256:")
    require(re.fullmatch(r"[0-9a-f]{64}", value), "Invalid digest.")
    return value


def verify_metadata(run, jobs, artifact, expected):
    """Use service metadata and the selected successful needs output together."""
    require(re.fullmatch(r"[0-9a-f]{40}", expected["source"]) and
            expected["source"] == expected["checkout"], "Wrong candidate checkout.")
    require(expected["platform"] == expected["consumer_platform"] == "Linux/X64" and
            expected["sdk"] == expected["pinned_sdk"] == expected["image_sdk"],
            "Wrong platform or SDK.")
    require(expected["event"] in ("pull_request", "merge_group") and
            re.fullmatch(r"[0-9a-f]{40}", expected["event_head"]),
            "Unsupported candidate event.")
    accepted = {expected["source"], expected["event_head"]}
    require(run["id"] == expected["run_id"] and run["event"] == expected["event"] and
            run["path"] == WORKFLOW and run["run_attempt"] == expected["attempt"] and
            run["repository"]["full_name"] == expected["repository"] and
            run["repository"]["id"] == expected["repository_id"] and
            run["head_sha"] in accepted, "Wrong workflow run.")
    require(0 < expected["producer_attempt"] <= expected["attempt"],
            "Invalid producing attempt.")
    rows = jobs["jobs"]
    require(jobs["total_count"] == len(rows) <= 100 and
            len({row["id"] for row in rows}) == len(rows), "Incomplete job listing.")
    matches = [row for row in rows if row["name"] == PRODUCER]
    require(len(matches) == 1, "Missing or ambiguous producer.")
    producer = matches[0]
    require(producer["run_id"] == expected["run_id"] and
            producer["run_attempt"] == expected["producer_attempt"] and
            producer["head_sha"] in accepted and producer["workflow_name"] == run["name"] and
            producer["status"] == "completed" and producer["conclusion"] == "success" and
            "ubuntu-24.04" in producer["labels"], "Producer did not qualify.")
    upload = [step for step in producer["steps"]
              if step["name"] == "Publish shared .NET build artifact"]
    require(len(upload) == 1 and upload[0]["status"] == "completed" and
            upload[0]["conclusion"] == "success", "Producer upload did not succeed.")
    origin = artifact["workflow_run"]
    require(artifact["id"] == expected["artifact_id"] and artifact["name"] == "dotnet-release-build" and
            artifact["expired"] is False and 0 < artifact["size_in_bytes"] <= MAX_TAR_BYTES and
            digest(artifact["digest"]) == digest(expected["zip_digest"]) and
            origin["id"] == expected["run_id"] and
            origin["repository_id"] == expected["repository_id"] and
            origin["head_repository_id"] == run["head_repository"]["id"] and
            origin["head_sha"] in accepted and origin["head_branch"] == run["head_branch"],
            "Artifact identity, origin or service digest differs.")
    require(timestamp(producer["started_at"]) <= timestamp(upload[0]["started_at"]) <=
            timestamp(artifact["created_at"]) <= timestamp(upload[0]["completed_at"]) <=
            timestamp(producer["completed_at"]), "Artifact is outside the accepted upload interval.")
    return producer["id"]


def sdk_versions(root):
    pinned = json.loads((root / "global.json").read_text(encoding="utf-8"))["sdk"]["version"]
    image = (root / "infra/docker/security-runtime-prebuilt.Dockerfile").read_text(encoding="utf-8")
    match = re.search(r"^FROM mcr\.microsoft\.com/dotnet/sdk:([^@\s]+)@sha256:[0-9a-f]{64}$",
                      image, re.MULTILINE)
    require(match is not None, "The prebuilt image must retain a pinned SDK.")
    return pinned, match[1]


def metadata(root, directory):
    pinned, image = sdk_versions(root)
    expected = {
        "source": os.environ["PRODUCER_SOURCE"],
        "checkout": git(root, "rev-parse", "HEAD").decode().strip(),
        "platform": os.environ["PRODUCER_PLATFORM"],
        "consumer_platform": os.environ["RUNNER_OS"] + "/" + os.environ["RUNNER_ARCH"],
        "sdk": os.environ["PRODUCER_SDK"], "pinned_sdk": pinned, "image_sdk": image,
        "event": os.environ["GITHUB_EVENT_NAME"], "event_head": os.environ["EVENT_HEAD"],
        "repository": os.environ["GITHUB_REPOSITORY"],
        "repository_id": int(os.environ["GITHUB_REPOSITORY_ID"]),
        "run_id": int(os.environ["GITHUB_RUN_ID"]), "attempt": int(os.environ["GITHUB_RUN_ATTEMPT"]),
        "producer_attempt": int(os.environ["PRODUCER_ATTEMPT"]),
        "artifact_id": int(os.environ["PRODUCER_ARTIFACT_ID"]),
        "zip_digest": os.environ["PRODUCER_ZIP_DIGEST"],
    }
    require(expected["source"] == os.environ["GITHUB_SHA"], "Workflow checkout differs.")
    documents = []
    for name in ("run", "jobs", "artifact"):
        path = directory / (name + ".json")
        require(path.stat().st_size <= 2 * 1024**2, "Oversized metadata.")
        documents.append(json.loads(path.read_text(encoding="utf-8")))
    producer_id = verify_metadata(*documents, expected)
    print(f"Security build selected: run {expected['run_id']}, producer job {producer_id}, "
          f"attempt {expected['producer_attempt']}, artifact {expected['artifact_id']}.")


def archive_digest(path):
    require(path.is_file() and not path.is_symlink() and
            0 < path.stat().st_size <= MAX_TAR_BYTES, "Missing or oversized build archive.")
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def project_outputs(root):
    tracked = git(root, "ls-files", "-z", "--", "src", "tests", "tools").decode().split("\0")
    roots = {str(Path(name).parent) for name in tracked if name.endswith(".csproj")}
    prefixes = {f"{project}/{kind}" for project in roots for kind in ("bin/Release", "obj")}
    require(not any(any(name == prefix or name.startswith(prefix + "/") for prefix in prefixes)
                    for name in tracked), "Tracked build outputs are not admissible.")
    return prefixes


def inspect_members(archive, prefixes, source):
    members, names, total = [], set(), 0
    for member in archive:
        name = member.name
        require(len(members) < MAX_MEMBERS and name and "\\" not in name and
                all(part not in ("", ".", "..") for part in name.split("/")),
                "Invalid or excessive archive members.")
        require(name not in names and (member.isdir() or member.isfile()) and
                not member.issparse(), "Duplicate or unsupported archive member.")
        require(name == STAMP or any(name == prefix or name.startswith(prefix + "/")
                                    for prefix in prefixes), "Unexpected archive path.")
        if name == STAMP:
            require(member.isfile() and member.size == 41, "Invalid candidate stamp.")
            stamp = archive.extractfile(member)
            require(stamp is not None and stamp.read() == (source + "\n").encode(),
                    "Wrong archive candidate.")
        total += member.size
        require(total <= MAX_TAR_BYTES, "Excessive extracted build size.")
        names.add(name)
        members.append(member)
    regular = {member.name for member in members if member.isfile()}
    require(STAMP in regular and REQUIRED <= regular, "Required Release outputs are missing.")
    return members


def prepare_context(root, context, prefixes):
    require(not context.exists() and not context.is_symlink(), "Image context already exists.")
    context.mkdir(mode=0o700)
    paths = ["src", ".config", "global.json", "Coglatas.slnx"]
    tracked = set(git(root, "ls-files", "-z").decode().split("\0"))
    paths.extend(path for path in OPTIONAL_INPUTS if path in tracked)
    # Use only tracked source; do not copy host caches, environment files or obj.
    source_tar = context.parent / (context.name + "-source.tar")
    with source_tar.open("xb") as stream:
        subprocess.run(["/usr/bin/git", "-C", str(root), "archive", "HEAD", "--", *paths],
                       stdout=stream, check=True)
    with tarfile.open(source_tar, "r:") as archive:
        archive.extractall(context, filter="data")
    source_tar.unlink()
    for prefix in sorted(prefixes):
        if prefix.startswith("src/") and prefix.endswith("/bin/Release"):
            origin = root / prefix
            if origin.is_dir():
                shutil.copytree(origin, context / prefix, symlinks=False)
    require(all((context / name).is_file() for name in REQUIRED), "Image outputs are incomplete.")


def restore(root, directory, context, source, tar_digest):
    require(re.fullmatch(r"[0-9a-f]{40}", source) and
            git(root, "rev-parse", "HEAD").decode().strip() == source,
            "Wrong restore checkout.")
    archive_path = directory / "dotnet-release-build.tar"
    require(set(path.name for path in directory.iterdir()) == {"dotnet-release-build.tar", "source-sha"},
            "Missing or unexpected transport files.")
    stamp = directory / "source-sha"
    require(not stamp.is_symlink() and stamp.is_file() and stamp.stat().st_size == 41 and
            stamp.read_bytes() == (source + "\n").encode(), "Wrong transport candidate.")
    require(archive_digest(archive_path) == digest(tar_digest), "Build archive digest differs.")
    prefixes = project_outputs(root)
    with tarfile.open(archive_path, "r:") as archive:
        members = inspect_members(archive, prefixes, source)
        for prefix in prefixes | {STAMP}:
            path = root / prefix
            require(not path.exists() and not path.is_symlink(), "Build output already exists.")
            require(not any(parent.is_symlink() for parent in path.parents if parent != root.parent),
                    "Build output has a symlink ancestor.")
        archive.extractall(root, members=members, filter="data")
    prepare_context(root, context, prefixes)
    print("Security build admitted: verified archive and isolated prebuilt Release context.")


def main():
    root = Path.cwd()
    if len(sys.argv) == 3 and sys.argv[1] == "metadata":
        metadata(root, Path(sys.argv[2]))
    elif len(sys.argv) == 4 and sys.argv[1] == "restore":
        source = os.environ["PRODUCER_SOURCE"]
        require(source == os.environ["GITHUB_SHA"], "Wrong workflow candidate.")
        restore(root, Path(sys.argv[2]), Path(sys.argv[3]), source, os.environ["PRODUCER_TAR_DIGEST"])
    else:
        raise ValueError("Expected metadata or restore mode.")


if __name__ == "__main__":
    try:
        main()
    except AdmissionError as error:
        print(f"Security build admission failed: {error}", file=sys.stderr)
        sys.exit(1)
    except (OSError, ValueError, KeyError, TypeError, tarfile.TarError, subprocess.SubprocessError):
        # Do not print untrusted archive names or service response contents.
        print("Security build admission failed; no image or test verdict may be reused.", file=sys.stderr)
        sys.exit(1)
