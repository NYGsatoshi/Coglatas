"""GitHub identities shared by the performance evidence collectors and verifiers."""

import re

REPOSITORY = "Coglatate/Coglatas"
REPOSITORY_ID = 1261244608
PERFORMANCE_OWNER_ID = 285141121


def is_trusted_repository(environment):
    return (environment.get("GITHUB_REPOSITORY_ID") == str(REPOSITORY_ID)
            and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9][A-Za-z0-9_.-]*",
                             environment.get("GITHUB_REPOSITORY", "")) is not None)
