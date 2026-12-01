#!/usr/bin/env python3
"""Bounded execution timing for the unchanged frontend lanes, not coverage proof."""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time
import uuid


FLAGS = (
    "FRONTEND_BUILD", "FRONTEND_UNIT", "FRONTEND_ARCHITECTURE",
    "FRONTEND_LICENSE_GUARD", "FRONTEND_STORYBOOK", "FRONTEND_PLAYWRIGHT",
)
LANE_FLAGS = (
    ("frontend-build", ("FRONTEND_BUILD",)),
    ("frontend-unit", ("FRONTEND_UNIT",)),
    ("frontend-static", ("FRONTEND_ARCHITECTURE", "FRONTEND_LICENSE_GUARD")),
    ("frontend-storybook", ("FRONTEND_STORYBOOK",)),
    ("frontend-playwright", ("FRONTEND_PLAYWRIGHT",)),
)
METADATA_KEYS = {"sourceSha", "runId", "runAttempt", "jobKey"}
RECEIPT_KEYS = METADATA_KEYS | {"schemaVersion", "selection", "selectedLanes", "lanes"}
ROW_KEYS = {"name", "startedAtUtc", "completedAtUtc", "durationMs", "exitCode"}
START_KEYS = {"name", "startedAtUtc", "startedMonotonicNs"}
END_KEYS = START_KEYS | {"completedAtUtc", "completedMonotonicNs", "exitCode"}
BYTE_LIMIT = 16384
MAX_DURATION_MS = 7 * 24 * 60 * 60 * 1000
OUTPUT = Path("artifacts/frontend-execution/lanes.json")


def require(condition: bool) -> None:
    if not condition:
        raise ValueError("Invalid frontend lane execution evidence")


def exact_keys(value: object, keys: set[str]) -> None:
    require(type(value) is dict and set(value) == keys)


def integer(value: object, maximum: int) -> bool:
    return type(value) is int and 0 <= value <= maximum


def selected_lanes(selection: dict) -> list[str]:
    exact_keys(selection, set(FLAGS))
    require(all(type(value) is bool for value in selection.values()))
    return [name for name, flags in LANE_FLAGS if any(selection[flag] for flag in flags)]


def expected_context() -> tuple[dict, dict]:
    source = os.environ.get("GITHUB_SHA", "")
    run = os.environ.get("GITHUB_RUN_ID", "")
    attempt = os.environ.get("GITHUB_RUN_ATTEMPT", "")
    job = os.environ.get("GITHUB_JOB", "")
    require(re.fullmatch(r"[0-9a-f]{40}", source) is not None)
    require(re.fullmatch(r"[1-9][0-9]{0,19}", run) is not None)
    require(re.fullmatch(r"[1-9][0-9]{0,8}", attempt) is not None)
    require(re.fullmatch(r"[A-Za-z_][A-Za-z0-9_-]{0,99}", job) is not None)
    head = subprocess.check_output(["/usr/bin/git", "rev-parse", "HEAD"], text=True,
                                   stderr=subprocess.DEVNULL).strip()
    require(source == head)
    selection = {}
    for flag in FLAGS:
        value = os.environ.get(flag)
        require(value in {"true", "false"})
        selection[flag] = value == "true"
    return {"sourceSha": source, "runId": run, "runAttempt": int(attempt), "jobKey": job}, selection


def timestamp(value: object) -> datetime:
    require(type(value) is str and re.fullmatch(
        r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{6}Z", value) is not None)
    return datetime.fromisoformat(value.replace("Z", "+00:00"))


def validate_receipt(value: object, metadata: dict | None = None,
                     selection: dict | None = None) -> dict:
    """Return a checked snapshot; omitted expectations bind the current Git/env."""
    if metadata is None or selection is None:
        require(metadata is None and selection is None)
        metadata, selection = expected_context()
    exact_keys(value, RECEIPT_KEYS)
    require(type(value["schemaVersion"]) is int and value["schemaVersion"] == 1)
    require({key: value[key] for key in METADATA_KEYS} == metadata)
    require(type(value["runAttempt"]) is int)
    names = selected_lanes(value["selection"])
    require(value["selection"] == selection and value["selectedLanes"] == names)
    require(type(value["selectedLanes"]) is list and type(value["lanes"]) is list)
    require(len(value["lanes"]) == len(names))
    rows = []
    for name, row in zip(names, value["lanes"]):
        exact_keys(row, ROW_KEYS)
        require(row["name"] == name)
        require(timestamp(row["completedAtUtc"]) >= timestamp(row["startedAtUtc"]))
        require(integer(row["durationMs"], MAX_DURATION_MS) and integer(row["exitCode"], 255))
        rows.append({key: row[key] for key in sorted(ROW_KEYS)})
    return {"schemaVersion": 1, **metadata, "selection": dict(selection),
            "selectedLanes": names, "lanes": rows}


def open_directory(path: Path, create: bool = False) -> int:
    """Walk directory descriptors without following symlinks."""
    path = path.absolute()
    descriptor = os.open(path.anchor, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        for part in path.parts[1:]:
            if create:
                try:
                    os.mkdir(part, 0o700, dir_fd=descriptor)
                except FileExistsError:
                    # The no-follow directory open below validates existing entries.
                    pass
            child = os.open(part, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=descriptor)
            os.close(descriptor)
            descriptor = child
        return descriptor
    except BaseException:
        os.close(descriptor)
        raise


def unique_object(pairs: list[tuple]) -> dict:
    value = {}
    for key, item in pairs:
        require(key not in value)
        value[key] = item
    return value


def read_json(directory: int, name: str) -> object:
    descriptor = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory)
    with os.fdopen(descriptor, "rb") as stream:
        before = os.fstat(stream.fileno())
        require(stat.S_ISREG(before.st_mode) and before.st_size <= BYTE_LIMIT)
        data = stream.read(BYTE_LIMIT + 1)
        require(len(data) <= BYTE_LIMIT and os.fstat(stream.fileno()).st_size <= BYTE_LIMIT)
    return json.loads(data, object_pairs_hook=unique_object)


def write_json(directory: int, name: str, value: dict) -> None:
    """Publish atomically and exclusively, without replacing a stale receipt."""
    data = (json.dumps(value, sort_keys=True, separators=(",", ":")) + "\n").encode()
    require(len(data) <= BYTE_LIMIT)
    temporary = f".lane-{uuid.uuid4().hex}.tmp"
    descriptor = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW,
                         0o600, dir_fd=directory)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(data)
            stream.flush()
        os.link(temporary, name, src_dir_fd=directory, dst_dir_fd=directory, follow_symlinks=False)
    finally:
        os.unlink(temporary, dir_fd=directory)


def clock_sample() -> tuple[str, int]:
    return datetime.now(timezone.utc).isoformat(timespec="microseconds").replace("+00:00", "Z"), time.monotonic_ns()


def prepare(directory: int) -> None:
    metadata, selection = expected_context()
    destination = open_directory(OUTPUT.parent, create=True)
    try:
        # lexists semantics also reject a dangling symlink or directory.
        try:
            os.stat(OUTPUT.name, dir_fd=destination, follow_symlinks=False)
        except FileNotFoundError:
            pass
        else:
            raise ValueError("Existing frontend lane receipt")
    finally:
        os.close(destination)
    write_json(directory, "manifest.json", {"schemaVersion": 1, **metadata,
               "selection": selection, "selectedLanes": selected_lanes(selection)})


def read_manifest(directory: int) -> dict:
    value = read_json(directory, "manifest.json")
    exact_keys(value, RECEIPT_KEYS - {"lanes"})
    require(type(value["schemaVersion"]) is int and value["schemaVersion"] == 1)
    require(value["selectedLanes"] == selected_lanes(value["selection"]))
    return value


def begin(directory: int, name: str) -> None:
    utc, monotonic = clock_sample()
    require(name in read_manifest(directory)["selectedLanes"])
    write_json(directory, f"{name}.start.json", {"name": name,
               "startedAtUtc": utc, "startedMonotonicNs": monotonic})


def finish(directory: int, name: str, status: int) -> None:
    utc, monotonic = clock_sample()
    require(name in read_manifest(directory)["selectedLanes"] and integer(status, 255))
    start = read_json(directory, f"{name}.start.json")
    exact_keys(start, START_KEYS)
    require(start["name"] == name and integer(start["startedMonotonicNs"], monotonic))
    timestamp(start["startedAtUtc"])
    write_json(directory, f"{name}.end.json", {**start, "completedAtUtc": utc,
               "completedMonotonicNs": monotonic, "exitCode": status})


def publish(directory: int, statuses: list[str]) -> None:
    manifest = read_manifest(directory)
    names = manifest["selectedLanes"]
    require(len(statuses) == len(names))
    require(set(os.listdir(directory)) == {"manifest.json"} | {
        f"{name}.{phase}.json" for name in names for phase in ("start", "end")})
    rows = []
    for name, status in zip(names, statuses):
        require(re.fullmatch(r"[0-9]{1,3}", status) is not None)
        row = read_json(directory, f"{name}.end.json")
        exact_keys(row, END_KEYS)
        start = read_json(directory, f"{name}.start.json")
        exact_keys(start, START_KEYS)
        require(start == {key: row[key] for key in START_KEYS})
        require(row["name"] == name and integer(row["exitCode"], 255) and row["exitCode"] == int(status))
        require(integer(row["startedMonotonicNs"], 10**20)
                and integer(row["completedMonotonicNs"], 10**20))
        duration = row["completedMonotonicNs"] - row["startedMonotonicNs"]
        require(duration >= 0)
        rows.append({key: row[key] for key in ("name", "startedAtUtc", "completedAtUtc", "exitCode")}
                    | {"durationMs": duration // 1_000_000})
    receipt = validate_receipt({**manifest, "lanes": rows})
    destination = open_directory(OUTPUT.parent)
    try:
        write_json(destination, OUTPUT.name, receipt)
    finally:
        os.close(destination)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for command in ("prepare", "begin", "finish", "publish"):
        child = commands.add_parser(command)
        child.add_argument("directory", type=Path)
        if command in {"begin", "finish"}:
            child.add_argument("name", choices=[name for name, _ in LANE_FLAGS])
        if command == "finish":
            child.add_argument("status", type=int)
        if command == "publish":
            child.add_argument("statuses", nargs="*")
    validate = commands.add_parser("validate")
    validate.add_argument("path", type=Path)
    validate.add_argument("--json", action="store_true")
    args = parser.parse_args()
    try:
        path = args.path.parent if args.command == "validate" else args.directory
        descriptor = open_directory(path)
        try:
            if args.command == "validate":
                receipt = validate_receipt(read_json(descriptor, args.path.name))
                if args.json:
                    print(json.dumps(receipt, sort_keys=True, separators=(",", ":")))
            elif args.command == "prepare":
                prepare(descriptor)
            elif args.command == "begin":
                begin(descriptor, args.name)
            elif args.command == "finish":
                finish(descriptor, args.name, args.status)
            else:
                publish(descriptor, args.statuses)
        finally:
            os.close(descriptor)
    except (OSError, ValueError, TypeError, KeyError, RecursionError, subprocess.SubprocessError):
        print("Frontend lane execution evidence validation failed.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
