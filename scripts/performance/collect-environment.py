#!/usr/bin/env python3
from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import platform
import re
import subprocess
import sys
from pathlib import Path
from typing import Sequence

from environment_class import environment_class, live_runner_class_attributes

from common import (
    PerformanceContractError,
    load_json,
    repository_root,
    validate_fixture_evidence,
    write_json_atomic,
)


def run(command: Sequence[str], *, timeout: float = 60.0) -> str:
    try:
        result = subprocess.run(
            list(command),
            check=True,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            timeout=timeout,
        )
    except (OSError, subprocess.CalledProcessError, subprocess.TimeoutExpired) as exc:
        raise PerformanceContractError(f"fingerprint command failed: {' '.join(command)}: {exc}") from exc
    value = result.stdout.strip()
    if not value:
        raise PerformanceContractError(f"fingerprint command returned no output: {' '.join(command)}")
    return value


def compose_command(
    project: str,
    compose_file: Path,
    compose_override: Path | None,
    *args: str,
) -> list[str]:
    command = ["docker", "compose", "-p", project, "-f", str(compose_file)]
    if compose_override is not None:
        command.extend(["-f", str(compose_override)])
    command.extend(args)
    return command


def first_line(value: str) -> str:
    return value.splitlines()[0].strip()


def browser_versions(project: str, compose_file: Path, compose_override: Path | None) -> tuple[str, str, str]:
    # Image acquisition belongs to the harness preparation phase, outside these
    # bounded version probes. Missing images must fail rather than download here.
    command = compose_command(project, compose_file, compose_override,
                              "run", "--rm", "--no-deps", "--pull", "never", "performance-browser")
    node = run([*command, "node", "--version"])
    npm = run([*command, "npm", "--version"])
    browser = run([*command, "bash", "-lc",
                   'for f in /ms-playwright/chromium-*/chrome-linux*/chrome; do '
                   'if [ -x "$f" ]; then "$f" --version; exit 0; fi; done; exit 1'])
    return node, npm, browser


def microcode_revision():
    try:
        match = re.search(r"^microcode\s*:\s*(\S+)", Path("/proc/cpuinfo").read_text(), re.MULTILINE)
        return match[1] if match else None
    except OSError:
        return None


def production_runtime_identity(image: dict, dockerfile: str, packages: str) -> dict:
    """Bind installed runtime/config while retaining the separate full image ID."""
    instructions = [line.strip() for line in dockerfile.replace("\\\n", " ").splitlines()
                    if line.strip() and not line.lstrip().startswith("#")]
    starts = [index for index, line in enumerate(instructions)
              if re.fullmatch(r"FROM .+ AS runtime", line, re.IGNORECASE)]
    if len(starts) != 1:
        raise PerformanceContractError("production runtime stage is not uniquely defined")
    stage = instructions[starts[0]:]
    copies = [index for index, line in enumerate(stage) if line.upper().startswith(("COPY ", "ADD "))]
    if not copies:
        raise PerformanceContractError("production application layer boundary is not supported")
    last = copies[-1]
    application = stage[copies[0]:last + 1]
    permission_check = 'RUN test "$(id -u)" != 0 && test -r /app/appsettings.json && test ! -w /app/appsettings.json && test -r /app/Coglatas.Web.dll && test -r /app/wwwroot/index.html && test ! -w /app && test -w /app/storage/uploads && test -w /app/data/protection-keys'
    legacy_application = (["COPY --from=build /app/publish ."],
                          ["COPY artifacts/main-runtime/publish/ ./", "RUN rm -rf /app/wwwroot && mkdir -p /app/wwwroot",
                           "COPY artifacts/main-runtime/frontend/ /app/wwwroot/"])
    normalized_application = (["COPY --from=build --chown=0:app --chmod=u=rwX,g=rX,o= /app/publish ."],
                              ["COPY --chown=0:app --chmod=u=rwX,g=rX,o= artifacts/main-runtime/publish/ ./", "RUN rm -rf /app/wwwroot && mkdir -p /app/wwwroot",
                               "COPY --chown=0:app --chmod=u=rwX,g=rX,o= artifacts/main-runtime/frontend/ /app/wwwroot/"])
    normalized = application in normalized_application
    if not normalized and application not in legacy_application:
        raise PerformanceContractError("production application layer boundary is not supported")
    tail = stage[last + 1:]
    if normalized and (tail.count(permission_check) != 1
                       or "USER $APP_UID" not in tail
                       or tail.index(permission_check) <= tail.index("USER $APP_UID")):
        raise PerformanceContractError("production application permission check is missing or misplaced")
    if any(line.split()[0].upper() not in {"ENV", "EXPOSE", "ENTRYPOINT", "CMD", "USER", "LABEL", "STOPSIGNAL"}
           and not (normalized and line == permission_check) for line in tail):
        raise PerformanceContractError("filesystem instruction after application layer")
    layers = image.get("RootFS", {}).get("Layers")
    if (not isinstance(layers, list) or len(layers) < 2
            or any(not isinstance(layer, str) or not re.fullmatch(r"sha256:[0-9a-f]{64}", layer) for layer in layers)):
        raise PerformanceContractError("production runtime layers are incomplete")
    if not isinstance(image.get("Config"), dict) or not image.get("Os") or not image.get("Architecture"):
        raise PerformanceContractError("production runtime configuration is incomplete")
    if not re.fullmatch(r"FROM .+@sha256:[0-9a-f]{64} AS runtime", stage[0], re.IGNORECASE):
        raise PerformanceContractError("production runtime base is not digest pinned")
    if not packages.strip():
        raise PerformanceContractError("production installed package inventory is empty")
    config = {"config": image["Config"], "os": image["Os"], "architecture": image["Architecture"],
              "recipe": stage[:copies[0]] + stage[last + 1:]}
    if normalized:
        config["applicationPermissions"] = "root:app/u=rwX,g=rX,o="
    def digest(value):
        return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
    return {"schemaVersion": 1, "mode": "production", "packageHash": digest(sorted(packages.splitlines())), "configHash": digest(config)}


def cpu_model() -> str:
    cpuinfo = Path("/proc/cpuinfo")
    if cpuinfo.exists():
        for line in cpuinfo.read_text(encoding="utf-8", errors="replace").splitlines():
            if line.lower().startswith("model name") and ":" in line:
                return line.split(":", 1)[1].strip()
    return platform.processor() or "unknown"


def memory_bytes() -> int:
    meminfo = Path("/proc/meminfo")
    if meminfo.exists():
        for line in meminfo.read_text(encoding="utf-8", errors="replace").splitlines():
            if line.startswith("MemTotal:"):
                return int(line.split()[1]) * 1024
    try:
        return int(os.sysconf("SC_PAGE_SIZE") * os.sysconf("SC_PHYS_PAGES"))
    except (ValueError, OSError, AttributeError):
        raise PerformanceContractError("cannot determine runner memory")


def git_sha() -> str:
    actual = run(["git", "rev-parse", "HEAD"])
    candidate = os.environ.get("COGLATAS_PERFORMANCE_TARGET_SHA") or os.environ.get("GITHUB_SHA") or actual
    if candidate != actual:
        raise PerformanceContractError("fingerprint source does not match checkout")
    return actual


def locked_playwright_version(root: Path) -> str:
    lock = load_json(root / "package-lock.json")
    packages = lock.get("packages")
    if not isinstance(packages, dict):
        raise PerformanceContractError("package-lock.json missing packages map")
    entry = packages.get("node_modules/@playwright/test")
    if not isinstance(entry, dict) or not isinstance(entry.get("version"), str):
        raise PerformanceContractError("package-lock.json missing locked @playwright/test version")
    return entry["version"]


def image_id(project: str, compose_file: Path, compose_override: Path | None, service: str) -> str:
    container_id = run(compose_command(project, compose_file, compose_override, "ps", "-q", service))
    if not container_id:
        raise PerformanceContractError(f"service {service} has no container id")
    return run(["docker", "inspect", "--format", "{{.Image}}", first_line(container_id)])


def configured_compose_image_id(
    project: str,
    compose_file: Path,
    compose_override: Path | None,
    service: str,
) -> str:
    rendered = run(
        compose_command(
            project,
            compose_file,
            compose_override,
            "--profile",
            "tooling",
            "config",
            "--format",
            "json",
        )
    )
    payload = json.loads(rendered)
    services = payload.get("services") if isinstance(payload, dict) else None
    service_config = services.get(service) if isinstance(services, dict) else None
    image_name = service_config.get("image") if isinstance(service_config, dict) else None
    if isinstance(image_name, str) and image_name:
        return run(["docker", "image", "inspect", "--format", "{{.Id}}", image_name])

    # Profile-scoped build-only services are not guaranteed to retain an image
    # name in every Docker Compose config rendering. The performance harness
    # explicitly builds this service before fingerprinting, so fall back to the
    # concrete image materialized by Compose rather than failing on metadata
    # representation drift.
    built_image = run(
        compose_command(
            project,
            compose_file,
            compose_override,
            "--profile",
            "tooling",
            "images",
            "-q",
            service,
        )
    )
    return run(
        [
            "docker",
            "image",
            "inspect",
            "--format",
            "{{.Id}}",
            first_line(built_image),
        ]
    )


def main() -> int:
    parser = argparse.ArgumentParser(description="Collect machine-readable PERF-02 environment fingerprint.")
    parser.add_argument("--compose-project", required=True)
    parser.add_argument("--compose-file", type=Path, required=True)
    parser.add_argument("--compose-override", type=Path)
    parser.add_argument("--profile", choices=("small", "medium", "large"), required=True)
    parser.add_argument("--fixture-evidence", type=Path, required=True)
    parser.add_argument("--manifest", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()

    try:
        if not args.compose_project.startswith("coglatas-performance-"):
            raise PerformanceContractError("Compose project must use the dedicated coglatas-performance- prefix")
        evidence = validate_fixture_evidence(load_json(args.fixture_evidence), args.profile, args.manifest)
        root = repository_root()

        postgres_version = run(compose_command(
            args.compose_project,
            args.compose_file,
            args.compose_override,
            "exec", "-T", "postgres",
            "psql", "-U", "coglatas_performance", "-d", "coglatas_performance",
            "-Atc", "SHOW server_version",
        ))
        dotnet_runtime = run(compose_command(
            args.compose_project, args.compose_file, args.compose_override, "exec", "-T", "app", "dotnet", "--info"
        ))
        dotnet_sdk = run(compose_command(
            args.compose_project, args.compose_file, args.compose_override, "run", "--rm", "--no-deps", "migrate", "dotnet", "--info"
        ))
        node_version, npm_version, browser_version = browser_versions(
            args.compose_project, args.compose_file, args.compose_override)

        app_image = image_id(args.compose_project, args.compose_file, args.compose_override, "app")
        postgres_image = image_id(args.compose_project, args.compose_file, args.compose_override, "postgres")
        browser_image = configured_compose_image_id(
            args.compose_project,
            args.compose_file,
            args.compose_override,
            "performance-browser",
        )

        output = {
            "schemaVersion": 1,
            "phase": "environment-fingerprint",
            "capturedAtUtc": dt.datetime.now(dt.timezone.utc).isoformat(),
            "commitSha": git_sha(),
            "runner": {
                "os": platform.platform(),
                "runnerOs": os.environ.get("RUNNER_OS") or platform.system(),
                "runnerImage": os.environ.get("ImageOS") or os.environ.get("RUNNER_IMAGE") or "local",
                "cpuCount": os.cpu_count(),
                "cpuModel": cpu_model(),
                "memoryBytes": memory_bytes(),
                "microcode": microcode_revision(),
                **live_runner_class_attributes(),
            },
            "dotnet": {
                "sdkInfo": dotnet_sdk,
                "runtimeInfo": dotnet_runtime,
            },
            "node": {
                "version": first_line(node_version),
                "npmVersion": first_line(npm_version),
            },
            "postgresql": {
                "version": first_line(postgres_version),
            },
            "browser": {
                "playwrightVersion": locked_playwright_version(root),
                "version": first_line(browser_version),
            },
            "containerImages": {
                "app": first_line(app_image),
                "postgres": first_line(postgres_image),
                "performanceBrowser": first_line(browser_image),
            },
            "fixture": {
                "profile": args.profile,
                "seed": evidence["seed"],
                "hash": evidence["fixtureHash"],
                "version": evidence["fixtureVersion"],
            },
        }
        if os.environ.get("COGLATAS_PERFORMANCE_RUNTIME_MODE", "production") == "production":
            inspected = json.loads(run(["docker", "image", "inspect", first_line(app_image)]))
            if not isinstance(inspected, list) or len(inspected) != 1 or inspected[0].get("Id") != first_line(app_image):
                raise PerformanceContractError("production image inspection identity mismatch")
            packages = run(compose_command(args.compose_project, args.compose_file, args.compose_override,
                                           "exec", "-T", "app", "dpkg-query", "-W"))
            recipe = "infra/docker/runtime-prebuilt.Dockerfile" if os.environ.get("COGLATAS_REUSE_PREBUILT_APP_IMAGE") in ("true", "1") else "Dockerfile"
            output["applicationRuntime"] = production_runtime_identity(
                inspected[0], (root / recipe).read_text(encoding="utf-8"), packages)
        required_strings = [
            output["commitSha"],
            output["runner"]["os"],
            output["runner"]["cpuModel"],
            output["dotnet"]["sdkInfo"],
            output["dotnet"]["runtimeInfo"],
            output["node"]["version"],
            output["node"]["npmVersion"],
            output["postgresql"]["version"],
            output["browser"]["playwrightVersion"],
            output["browser"]["version"],
            output["containerImages"]["app"],
            output["containerImages"]["postgres"],
            output["containerImages"]["performanceBrowser"],
            output["fixture"]["hash"],
        ]
        if output["runner"]["cpuCount"] is None or output["runner"]["cpuCount"] <= 0 or output["runner"]["memoryBytes"] <= 0:
            raise PerformanceContractError("runner CPU/memory fingerprint is incomplete")
        if any(not isinstance(value, str) or not value.strip() for value in required_strings):
            raise PerformanceContractError("environment fingerprint contains a missing required field")

        output["environmentClass"] = environment_class(output, root)
        write_json_atomic(args.output, output)
        print(json.dumps({
            "phase": output["phase"],
            "commitSha": output["commitSha"],
            "fixtureHash": output["fixture"]["hash"],
        }, sort_keys=True))
        return 0
    except (PerformanceContractError, KeyError, OSError, ValueError) as exc:
        print(f"PERF-02 environment fingerprint failed: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
