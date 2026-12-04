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

# Observation only. Linux uptime is a common monotonic elapsed-time source
# across all three lane subprocesses. Do not publish the absolute host uptime.
profile_tick_ms() {
  local uptime idle
  IFS=' ' read -r uptime idle < /proc/uptime || return 1
  [[ "$uptime" =~ ^([0-9]{1,12})\.([0-9]{2})$ ]] || return 1
  printf '%d\n' "$((10#${BASH_REMATCH[1]} * 1000 + 10#${BASH_REMATCH[2]} * 10))"
}

profile_origin_ms=""
if [[ "${GITHUB_ACTIONS:-}" == true && "${GITHUB_JOB:-}" == security-scan \
      && ( "${GITHUB_EVENT_NAME:-}" == pull_request || "${GITHUB_EVENT_NAME:-}" == merge_group ) \
      && "${GITHUB_SHA:-}" =~ ^[0-9a-f]{40}$ \
      && "${GITHUB_RUN_ID:-}" =~ ^[1-9][0-9]{0,19}$ \
      && "${GITHUB_RUN_ATTEMPT:-}" =~ ^[1-9][0-9]{0,8}$ ]]; then
  if ! profile_origin_ms="$(profile_tick_ms)"; then
    profile_origin_ms=""
    printf '%s\n' 'MQ06_SECURITY_PHASE_PROFILE_INCOMPLETE origin' || true
  fi
fi

run_runtime_lane() {
  local kind="$1"
  export COGLATAS_SECURITY_CI_PROJECT="coglatas-security-${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-0}-${kind}"
  COGLATAS_SECURITY_RUNTIME_STATE_DIR="$(mktemp -d "$runtime_root/${kind}.XXXXXXXX")"
  export COGLATAS_SECURITY_RUNTIME_STATE_DIR

  # The child remains a separate Bash process. Return its original exit code;
  # the existing lane errexit/cleanup/wait path still owns the actual verdict.
  run_stage() {
    local phase="$1" began finished status=0
    if [[ -z "$profile_origin_ms" ]]; then
      bash scripts/ci/run-security-runtime-smoke.sh "$phase"
      return "$?"
    fi
    began="$(profile_tick_ms)" || began=""
    if bash scripts/ci/run-security-runtime-smoke.sh "$phase"; then
      status=0
    else
      status=$?
    fi
    finished="$(profile_tick_ms)" || finished=""
    if [[ -n "$began" && -n "$finished" ]] \
        && (( began >= profile_origin_ms && finished >= began && finished - profile_origin_ms <= 5400000 )); then
      printf 'MQ06_SECURITY_PHASE_PROFILE v=1 sha=%s run=%s attempt=%s job=security-scan lane=%s stage=%s start_ms=%d end_ms=%d exit=%d\n' \
        "$GITHUB_SHA" "$GITHUB_RUN_ID" "$GITHUB_RUN_ATTEMPT" "$kind" "$phase" \
        "$((began - profile_origin_ms))" "$((finished - profile_origin_ms))" "$status" || true
    else
      printf 'MQ06_SECURITY_PHASE_PROFILE_INCOMPLETE lane=%s stage=%s\n' "$kind" "$phase" || true
    fi
    return "$status"
  }

  local failed=true
  cleanup() {
    COGLATAS_SECURITY_RUNTIME_FAILED="$failed" run_stage cleanup || true
  }
  trap cleanup EXIT

  run_stage prepare
  run_stage sec03

  case "$kind" in
    core)
      run_stage sec05
      run_stage aud02
      ;;
    schemathesis)
      run_stage sec04
      ;;
    zap)
      run_stage sec06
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
