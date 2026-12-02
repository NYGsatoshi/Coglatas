#!/usr/bin/env bash
# Shared fail-closed process orchestration for CI lanes.
set -Eeuo pipefail

declare -a CI_PARALLEL_NAMES=()
declare -a CI_PARALLEL_PIDS=()
declare -a CI_PARALLEL_LOGS=()
declare -a CI_PARALLEL_TIMINGS=()
CI_PARALLEL_EVIDENCE_DIR=""
CI_PARALLEL_EVIDENCE_HELPER=""

# Only the frontend entry point opts in. Security callers retain their
# command-owned cleanup traps and do not acquire an evidence writer.
ci_parallel_enable_evidence() {
  [[ -z "$CI_PARALLEL_EVIDENCE_DIR" && ${#CI_PARALLEL_PIDS[@]} == 0 ]] || return 1
  CI_PARALLEL_EVIDENCE_HELPER="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/frontend_lane_evidence.py"
  CI_PARALLEL_EVIDENCE_DIR="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/coglatas-frontend-lanes.XXXXXXXX")"
  if ! python3 -B "$CI_PARALLEL_EVIDENCE_HELPER" prepare "$CI_PARALLEL_EVIDENCE_DIR"; then
    ci_parallel_cleanup_evidence
    return 1
  fi
}

ci_parallel_cleanup_evidence() {
  if [[ -n "$CI_PARALLEL_EVIDENCE_DIR" ]]; then
    rm -rf -- "$CI_PARALLEL_EVIDENCE_DIR"
  fi
}

ci_parallel_finish_evidence() {
  local status="$1" name="$2"
  trap - EXIT
  if python3 -B "$CI_PARALLEL_EVIDENCE_HELPER" finish "$CI_PARALLEL_EVIDENCE_DIR" "$name" "$status"; then
    :
  elif (( status == 0 )); then
    status=1
  fi
  # A failed writer never turns the original child failure into success.
  exit "$status"
}

ci_parallel_run_timed() {
  local lane_name="$1"
  shift
  python3 -B "$CI_PARALLEL_EVIDENCE_HELPER" begin "$CI_PARALLEL_EVIDENCE_DIR" "$lane_name"
  trap 'ci_parallel_finish_evidence "$?" "$lane_name"' EXIT

  # The command owns its own traps. Its wait includes EXIT cleanup, and the
  # timing supervisor writes completion immediately rather than at log flush.
  (
    trap - EXIT HUP INT TERM
    set -Eeuo pipefail
    "$@"
  ) &
  local command_pid="$!" interrupted=0 status
  trap 'interrupted=129; kill -HUP "$command_pid" 2>/dev/null || true' HUP
  trap 'interrupted=130; kill -INT "$command_pid" 2>/dev/null || true' INT
  trap 'interrupted=143; kill -TERM "$command_pid" 2>/dev/null || true' TERM
  while true; do
    if wait "$command_pid"; then status=0; else status=$?; fi
    # A trapped signal interrupts wait before the command's cleanup finishes.
    if ! kill -0 "$command_pid" 2>/dev/null; then break; fi
  done
  if (( interrupted != 0 )); then status="$interrupted"; fi
  exit "$status"
}

ci_parallel_start() {
  local name="$1"
  shift

  # Names become filenames and summary rows; reject arbitrary path/Markdown.
  if [[ ! "$name" =~ ^[a-zA-Z][a-zA-Z0-9_-]{0,63}$ ]] || (($# == 0)); then
    echo "::error::Invalid parallel lane name or empty command." >&2
    return 2
  fi
  local existing
  for existing in "${CI_PARALLEL_NAMES[@]}"; do
    if [[ "$existing" == "$name" ]]; then
      echo "::error::Duplicate parallel lane name." >&2
      return 2
    fi
  done

  if [[ -n "$CI_PARALLEL_EVIDENCE_DIR" ]]; then
    case "$name" in
      frontend-build|frontend-unit|frontend-static|frontend-storybook|frontend-playwright) ;;
      *) echo "::error::Unknown frontend evidence lane." >&2; return 1 ;;
    esac
    local previous
    for previous in "${CI_PARALLEL_NAMES[@]}"; do
      if [[ "$name" == "$previous" ]]; then
        echo "::error::Duplicate frontend evidence lane." >&2
        return 1
      fi
    done
  fi

  local root="${CI_PARALLEL_LOG_DIR:-${RUNNER_TEMP:-/tmp}/coglatas-parallel}"
  mkdir -p "$root"
  local log="$root/${name}.log"
  local elapsed_file="$root/${name}.seconds"
  rm -f -- "$log" "$elapsed_file"

  (
    set -Eeuo pipefail
    # Worker functions such as security runtimes install their own EXIT
    # cleanup trap. Keep the timer in an outer process so it survives.
    SECONDS=0
    set +e
    (
      # Do not invoke the worker in an "if" or "||" conditional: Bash
      # would suppress errexit *inside* the called shell function.
      set -Eeuo pipefail
      if [[ -n "$CI_PARALLEL_EVIDENCE_DIR" ]]; then
        ci_parallel_run_timed "$name" "$@"
      else
        "$@"
      fi
    )
    rc=$?
    printf '%s\n' "$SECONDS" > "$elapsed_file" || true
    exit "$rc"
  ) >"$log" 2>&1 &

  CI_PARALLEL_NAMES+=("$name")
  CI_PARALLEL_PIDS+=("$!")
  CI_PARALLEL_LOGS+=("$log")
  CI_PARALLEL_TIMINGS+=("$elapsed_file")
}

ci_parallel_wait() {
  local failed=0
  local -a statuses=()
  local i rc

  if ((${#CI_PARALLEL_PIDS[@]} == 0)); then
    echo "No parallel CI lanes were selected."
    if [[ -n "$CI_PARALLEL_EVIDENCE_DIR" ]]; then
      if ! python3 -B "$CI_PARALLEL_EVIDENCE_HELPER" publish "$CI_PARALLEL_EVIDENCE_DIR"; then
        ci_parallel_cleanup_evidence
        return 1
      fi
      ci_parallel_cleanup_evidence
    fi
    return 0
  fi

  for i in "${!CI_PARALLEL_PIDS[@]}"; do
    if wait "${CI_PARALLEL_PIDS[$i]}"; then
      rc=0
    else
      rc=$?
      failed=1
    fi
    statuses+=("$rc")
  done

  # Advisory status/duration only. Do not copy commands, args, logs or env.
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    printf '### CI parallel lane timing (advisory)\n\n| Lane | Result | Seconds |\n| --- | --- | ---: |\n' >> "$GITHUB_STEP_SUMMARY" || true
  fi

  if [[ -n "$CI_PARALLEL_EVIDENCE_DIR" ]]; then
    if ! python3 -B "$CI_PARALLEL_EVIDENCE_HELPER" publish "$CI_PARALLEL_EVIDENCE_DIR" "${statuses[@]}"; then
      failed=1
    fi
    ci_parallel_cleanup_evidence
  fi

  for i in "${!CI_PARALLEL_NAMES[@]}"; do
    local elapsed="unavailable"
    local raw=""
    if [[ -f "${CI_PARALLEL_TIMINGS[$i]}" ]]; then
      IFS= read -r raw < "${CI_PARALLEL_TIMINGS[$i]}" || true
      if [[ "$raw" =~ ^[0-9]{1,8}$ ]]; then
        elapsed="$raw"
      fi
    fi
    local outcome="PASS"
    if ((statuses[i] != 0)); then
      outcome="FAIL (exit ${statuses[i]})"
    fi
    echo "CI parallel lane: ${CI_PARALLEL_NAMES[$i]} result=${outcome} elapsed_seconds=${elapsed}"
    if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
      printf '| %s | %s | %s |\n' "${CI_PARALLEL_NAMES[$i]}" "$outcome" "$elapsed" >> "$GITHUB_STEP_SUMMARY" || true
    fi

    echo "::group::${CI_PARALLEL_NAMES[$i]} (exit ${statuses[$i]})"
    cat "${CI_PARALLEL_LOGS[$i]}" || true
    echo "::endgroup::"
  done

  if ((failed != 0)); then
    echo "::error::One or more parallel CI lanes failed."
    return 1
  fi

  echo "All selected parallel CI lanes passed."
}
