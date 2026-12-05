#!/usr/bin/env bash
set -Eeuo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."
fixture="$(mktemp -d)"
trap 'rm -rf -- "$fixture"' EXIT

export COGLATAS_SECURITY_CI_PASSWORD=synthetic-test-password
export COGLATAS_SECURITY_RUNTIME_IMAGE=synthetic-runtime
export MOCK_DOCKER_LOG="$fixture/docker.log"
mkdir "$fixture/bin" "$fixture/runner temp"
export PATH="$fixture/bin:$PATH"
cat > "$fixture/bin/docker" <<'DOCKER'
#!/usr/bin/env bash
set -eu
if [[ "$1" == compose && "$*" == *' config --quiet' ]]; then
  [[ -d "$COGLATAS_SECURITY_RUNTIME_STATE_DIR" ]]
  printf '%s\t%s\n' "$COGLATAS_SECURITY_CI_PROJECT" "$COGLATAS_SECURITY_RUNTIME_STATE_DIR" >> "$MOCK_DOCKER_LOG"
  exit "${MOCK_PREPARE_STATUS:-0}"
fi
case "$*" in
  *' config --format json')
    printf '%s\n' '{"services":{"app":{"image":"synthetic-runtime","environment":{"COGLATAS_SECURITY_CI_FIXTURE_ENABLED":true,"ASPNETCORE_ENVIRONMENT":"Test"}},"migrate":{"image":"synthetic-runtime"}}}' ;;
  'network inspect '*) exit 1 ;;
  'run '*) printf '%s\n' '{"status":"OK"}' ;;
esac
DOCKER
chmod +x "$fixture/bin/docker"

runtime=(bash scripts/ci/run-security-runtime-smoke.sh)
export COGLATAS_SECURITY_CI_PROJECT=synthetic-runtime
export COGLATAS_SECURITY_RUNTIME_STATE_DIR="$fixture/unsafe"
mkdir -m 755 "$COGLATAS_SECURITY_RUNTIME_STATE_DIR"
if "${runtime[@]}" cleanup; then
  echo 'Cleanup accepted a nonprivate state directory.' >&2
  exit 1
fi

COGLATAS_SECURITY_RUNTIME_STATE_DIR="$(mktemp -d "$fixture/staged.XXXXXXXX")"
state="$COGLATAS_SECURITY_RUNTIME_STATE_DIR/runtime-state"
printf '%s\n' 'legacy-state-fixture' > "$COGLATAS_SECURITY_RUNTIME_STATE_DIR/runtime-state.env"
if "${runtime[@]}" all; then
  echo 'Preparation accepted a nonempty state directory.' >&2
  exit 1
fi
[[ ! -e "$MOCK_DOCKER_LOG" ]]
[[ -f "$COGLATAS_SECURITY_RUNTIME_STATE_DIR/runtime-state.env" ]]
rm -- "$COGLATAS_SECURITY_RUNTIME_STATE_DIR/runtime-state.env"

"${runtime[@]}" prepare
[[ "$(cat "$state")" == ready ]]
scanner=coglatas-security-scanner.Ab0123
mkdir "$COGLATAS_SECURITY_RUNTIME_STATE_DIR/$scanner"
printf 'warm-up\n\n../%s\n' "$scanner" > "$state"
if "${runtime[@]}" sec06; then
  echo 'A scanner stage accepted a state path outside its directory.' >&2
  exit 1
fi
"${runtime[@]}" cleanup
[[ -f "$state" && -d "$COGLATAS_SECURITY_RUNTIME_STATE_DIR/$scanner" ]]

printf 'warm-up\n\n%s\n' "$scanner" > "$state"
"${runtime[@]}" cleanup
[[ ! -e "$COGLATAS_SECURITY_RUNTIME_STATE_DIR" ]]

: > "$MOCK_DOCKER_LOG"
export RUNNER_TEMP="$fixture/runner temp" CI_PARALLEL_LOG_DIR=
if MOCK_PREPARE_STATUS=19 bash scripts/ci/run-security-runtime-parallel.sh > "$fixture/parallel.log"; then
  echo 'The parallel launcher hid a preparation failure.' >&2
  exit 1
fi
grep -Fq 'security-core (exit 19)' "$fixture/parallel.log"
grep -Fq 'security-schemathesis (exit 19)' "$fixture/parallel.log"
grep -Fq 'security-zap (exit 19)' "$fixture/parallel.log"
[[ "$(grep -Fc 'Security runtime cleanup completed.' "$fixture/parallel.log")" -eq 3 ]]
[[ "$(cut -f2 "$MOCK_DOCKER_LOG" | sort -u | wc -l)" -eq 3 ]]
while IFS=$'\t' read -r project state_dir; do
  [[ "$state_dir" == "$RUNNER_TEMP"/coglatas-security-runtime.*/"${project##*-}".* ]]
  [[ ! -e "$state_dir" ]]
done < "$MOCK_DOCKER_LOG"

python3 -B scripts/security/test-runtime-phase-profile.py

printf 'Security runtime state publication, rejection, and cleanup verified.\n'
