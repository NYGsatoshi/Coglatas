#!/usr/bin/env python3
"""Dispatch only the reviewed packet/stage supported by its verifier."""
import os
from pathlib import Path
import verify

# This module may run from a trusted base-revision copy, so the reviewed selection
# data is read from the checked-out workspace rather than from this file's directory.
CONFIG_DIR = Path(os.environ["GITHUB_WORKSPACE"]).resolve() / "scripts/ci/qodana-packets"
selection = verify.read_selection(CONFIG_DIR, os.environ["PACKET_BRANCH"])
if selection["packet"] in {"P11", "P13", "P14"}:
    import r2_verify
    r2_verify.main()
else:
    verify.main()
