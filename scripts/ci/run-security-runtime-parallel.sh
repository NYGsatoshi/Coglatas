#!/usr/bin/env bash
set -Eeuo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$repo_root"

: "${COGLATAS_SECURITY_CI_PASSWORD:?COGLATAS_SECURITY_CI_PASSWORD is required}"

# shellcheck source=scripts/ci/parallel-lane-lib.sh
source scripts/ci/parallel-lane-lib.sh

runtime_root="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/coglatas-security-runtime.XXXXXXXX")"
trap 'rm -rf -- "$runtime_root"' EXIT
CI_PARALLEL_LOG_DIR="${CI_PARALLEL_LOG_DIR:-$runtime_root}"

run_security_stage() {
  local stage="$1"
  local began="$SECONDS"
  local rc=0
  if bash scripts/ci/run-security-runtime-smoke.sh "$stage"; then
    :
  else
    rc=$?
  fi
  # Only trusted stage names, elapsed time and native result are published.
  # Failed stages retain their real exit code and trigger the existing cleanup.
  printf 'CI security stage: %s exit=%d elapsed_seconds=%d\n' \
    "$stage" "$rc" "$((SECONDS - began))"
  return "$rc"
}

run_runtime_lane() {
  local kind="$1"
  export COGLATAS_SECURITY_CI_PROJECT="coglatas-security-${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-0}-${kind}"
  COGLATAS_SECURITY_RUNTIME_STATE_DIR="$(mktemp -d "$runtime_root/${kind}.XXXXXXXX")"
  export COGLATAS_SECURITY_RUNTIME_STATE_DIR

  local failed=true
  cleanup() {
    COGLATAS_SECURITY_RUNTIME_FAILED="$failed" \
      bash scripts/ci/run-security-runtime-smoke.sh cleanup || true
  }
  trap cleanup EXIT

  run_security_stage prepare
  run_security_stage sec03

  case "$kind" in
    core)
      run_security_stage sec05
      run_security_stage aud02
      ;;
    schemathesis)
      run_security_stage sec04
      ;;
    zap)
      run_security_stage sec06
      ;;
    *)
      echo "Unknown security runtime lane '$kind'." >&2
      return 2
      ;;
  esac

  failed=false
  cleanup
  trap - EXIT
}

ci_parallel_start security-core run_runtime_lane core
ci_parallel_start security-schemathesis run_runtime_lane schemathesis
ci_parallel_start security-zap run_runtime_lane zap

ci_parallel_wait
