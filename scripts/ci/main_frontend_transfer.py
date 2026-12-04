"""Select a same-run Main frontend producer artifact without changing test gates."""
from __future__ import annotations

import hashlib
import os
import re
import sys
from pathlib import Path


def select(environment):
    repository = environment.get("GITHUB_REPOSITORY", "")
    run_id = environment.get("GITHUB_RUN_ID", "")
    attempt = environment.get("GITHUB_RUN_ATTEMPT", "")
    sha = environment.get("GITHUB_SHA", "")
    if (not repository or environment.get("GITHUB_REPOSITORY_ID") != "1261244608"
            or environment.get("GITHUB_EVENT_NAME") != "push"
            or environment.get("GITHUB_REF") != "refs/heads/main"
            or environment.get("GITHUB_WORKFLOW_REF") !=
            f"{repository}/.github/workflows/main-build-artifacts.yml@refs/heads/main"
            or not re.fullmatch(r"[0-9a-f]{40}", sha)
            or not re.fullmatch(r"[1-9][0-9]*", run_id)
            or not re.fullmatch(r"[1-9][0-9]*", attempt)):
        raise ValueError("Main frontend transfer requires the authoritative Main push execution")
    # The 1-day producer can expire or belong to a different producing
    # attempt on a failed-job rerun. Preserve the existing 7-day combined
    # artifact path for all reruns. Do not silently fall back on corruption.
    if attempt != "1":
        return {"mode": "combined"}
    artifact_id = environment.get("FRONTEND_PRODUCER_ARTIFACT_ID", "")
    digest = environment.get("FRONTEND_PRODUCER_ARCHIVE_SHA256", "")
    if (environment.get("FRONTEND_PRODUCER_SOURCE_SHA") != sha
            or environment.get("FRONTEND_PRODUCER_RUN_ID") != run_id
            or environment.get("FRONTEND_PRODUCER_ATTEMPT") != attempt
            or not re.fullmatch(r"[1-9][0-9]*", artifact_id)
            or not re.fullmatch(r"[0-9a-f]{64}", digest)):
        raise ValueError("Missing or mismatched same-run frontend producer identity")
    return {"mode": "producer", "artifact_id": artifact_id, "archive_sha256": digest}


def verify(archive, expected_digest):
    if not re.fullmatch(r"[0-9a-f]{64}", expected_digest):
        raise ValueError("Missing or malformed frontend archive digest")
    if not archive.is_file() or archive.is_symlink():
        raise ValueError("Frontend producer archive is missing or not a regular file")
    digest = hashlib.sha256()
    with archive.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    if digest.hexdigest() != expected_digest:
        raise ValueError("Frontend producer archive digest mismatch")


def main(argv):
    try:
        if argv == ["select"]:
            values = select(os.environ)
            with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as stream:
                for name, value in values.items():
                    stream.write(f"{name}={value}\n")
            print(f"Selected Main frontend transfer mode: {values['mode']}")
        elif len(argv) == 2 and argv[0] == "verify":
            verify(Path(argv[1]), os.environ.get("FRONTEND_ARCHIVE_SHA256", ""))
            print("Verified frontend producer archive digest")
        else:
            raise ValueError("Expected select or verify ARCHIVE")
    except (OSError, ValueError, KeyError) as error:
        print(f"Main frontend transfer rejected: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
