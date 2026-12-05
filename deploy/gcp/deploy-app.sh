#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

APP_DIR="${APP_DIR:-/opt/coglatas}"
REPO_URL="${REPO_URL:-https://github.com/Coglatate/Coglatas.git}"
BRANCH="${BRANCH:-main}"
COMPOSE="${COMPOSE:-docker compose}"

run_compose() {
  if docker info >/dev/null 2>&1; then
    ${COMPOSE} "$@"
  else
    sudo ${COMPOSE} "$@"
  fi
}

wait_for_postgres() {
  echo "Waiting for PostgreSQL health..."
  for attempt in $(seq 1 60); do
    if run_compose exec -T postgres sh -lc 'pg_isready -U "${DB_USER}" -d "${DB_NAME}"' >/dev/null 2>&1; then
      return 0
    fi
    sleep 2
  done

  echo "PostgreSQL did not become ready in time."
  run_compose logs --tail=100 postgres || true
  return 1
}

random_secret() {
  openssl rand -base64 36 | tr -d '\n'
}

echo "Deploying ${REPO_URL} (${BRANCH}) to ${APP_DIR}"
sudo mkdir -p "${APP_DIR}"
sudo chown "${USER}:${USER}" "${APP_DIR}"

if [ ! -d "${APP_DIR}/.git" ]; then
  git clone --branch "${BRANCH}" "${REPO_URL}" "${APP_DIR}"
else
  git -C "${APP_DIR}" fetch origin "${BRANCH}"
  git -C "${APP_DIR}" checkout "${BRANCH}"
  git -C "${APP_DIR}" pull --ff-only origin "${BRANCH}"
fi

cd "${APP_DIR}"

if [ ! -f .env ]; then
  echo "Creating .env with generated development secrets..."
  POSTGRES_PASSWORD_VALUE="$(random_secret)"
  LOCAL_ADMIN_PASSWORD_VALUE="$(random_secret)"
  cat > .env <<EOF_ENV
DB_HOST=db
DB_NAME=coglatas
DB_USER=coglatas
DB_PASSWORD=${POSTGRES_PASSWORD_VALUE}
COGLATAS_PORT=127.0.0.1:8080
FILE_STORAGE_MAX_FILE_SIZE_BYTES=52428800
ASPNETCORE_ENVIRONMENT=Development
TENANCY_APP_MODE=OnPremSingleTenant
TENANCY_DEFAULT_TENANT_SLUG=default
TENANCY_RESOLUTION_STRATEGY=ConfigDefault
TENANCY_ALLOW_SWITCHING=false
SECURITY_COOKIE_SECURE_POLICY=SameAsRequest
SECURITY_REQUIRE_HTTPS=false
SECURITY_ENABLE_HSTS=false
PLATFORM_ADMIN_SETUP_MODE=true
LOCAL_ADMIN_SEED_ON_STARTUP=true
LOCAL_ADMIN_EMAIL=admin@example.com
LOCAL_ADMIN_PASSWORD=${LOCAL_ADMIN_PASSWORD_VALUE}
LOCAL_ADMIN_DISPLAY_NAME=Local Admin
SYNCFUSION_LICENSE=
EOF_ENV
  chmod 600 .env
  echo "Generated LOCAL_ADMIN_EMAIL=admin@example.com"
  unset POSTGRES_PASSWORD_VALUE LOCAL_ADMIN_PASSWORD_VALUE
  echo "Generated LOCAL_ADMIN_PASSWORD was written to ${APP_DIR}/.env (mode 0600) and is intentionally not printed."
  echo "Read it on the VM over an authenticated session (for example, sudo grep '^LOCAL_ADMIN_PASSWORD=' ${APP_DIR}/.env) and avoid capturing it in logs."
  echo "Set SYNCFUSION_LICENSE in ${APP_DIR}/.env before building the application."
else
  echo ".env already exists; leaving secrets unchanged."
fi

set -a
. "${APP_DIR}/.env"
set +a
test -n "${SYNCFUSION_LICENSE:-}" || {
  echo "SYNCFUSION_LICENSE is not configured." >&2
  exit 1
}

run_compose config --format json | python3 "${SCRIPT_DIR}/verify-loopback.py"
run_compose build app
run_compose up -d postgres
wait_for_postgres
run_compose run --rm migrate
run_compose up -d app
run_compose ps
run_compose logs --tail=100 app

echo ""
echo "Development deployment complete; use an encrypted SSH tunnel to the VM loopback port."
echo "Local health:"
curl -fsS http://localhost:8080/health/ready || true
