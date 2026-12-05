# syntax=docker/dockerfile:1.29@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183

FROM node:26@sha256:7cac8c49096be811e6fd4b965ace0998580f863837b09ad882cc236c461ac48a AS frontend-deps
WORKDIR /src/frontend
COPY frontend/package.json frontend/package-lock.json frontend/.npmrc ./
COPY scripts/ci/verify-npm-lockfile.mjs /usr/local/lib/coglatas/verify-npm-lockfile.mjs
COPY scripts/ci/verify-docker-frontend-deps.mjs /usr/local/lib/coglatas/verify-docker-frontend-deps.mjs
RUN --mount=type=cache,id=coglatas-docker-npm,target=/root/.npm,sharing=locked \
    npm install --global npm@11.17.0 \
      --ignore-scripts \
      --allow-git=none \
      --allow-remote=none \
      --no-audit \
      --no-fund
RUN node /usr/local/lib/coglatas/verify-npm-lockfile.mjs .
RUN --mount=type=cache,id=coglatas-docker-npm,target=/root/.npm,sharing=locked \
    npm ci \
      --ignore-scripts \
      --prefer-online \
      --strict-allow-scripts \
      --allow-git=none \
      --allow-remote=none \
      --no-audit \
      --no-fund
# Test exactly the dependencies from the production Dockerfile without exposing a license.
# The PR smoke is a separate target; full production still uses frontend-build.
FROM frontend-deps AS frontend-unlicensed-smoke
COPY frontend/ ./
RUN --network=none node /usr/local/lib/coglatas/verify-docker-frontend-deps.mjs
RUN CI=1 npm run build \
    && test -s dist/coglatas-web/index.html \
    && test -s dist/coglatas-web/angular-app.marker

FROM frontend-deps AS frontend-build
COPY frontend/ ./
RUN --mount=type=secret,id=syncfusion_license,required=true \
    --mount=type=cache,id=coglatas-docker-angular,target=/src/frontend/.angular/cache,sharing=locked \
    set -eu; \
    test -x node_modules/.bin/syncfusion-license || { echo "Syncfusion License CLI is not installed." >&2; exit 1; }; \
    SYNCFUSION_LICENSE="$(tr -d '\r\n' < /run/secrets/syncfusion_license)"; \
    test -n "$SYNCFUSION_LICENSE" || { echo "SYNCFUSION_LICENSE is not configured." >&2; exit 1; }; \
    export SYNCFUSION_LICENSE; \
    npm run build:licensed; \
    ! grep -R -F -q -- "$SYNCFUSION_LICENSE" dist || { echo "Syncfusion license material was found in frontend build output." >&2; exit 1; }; \
    unset SYNCFUSION_LICENSE

FROM mcr.microsoft.com/dotnet/sdk:11.0.100@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112 AS build
WORKDIR /src

COPY Coglatas.slnx ./
COPY src/Coglatas.Domain/Coglatas.Domain.csproj src/Coglatas.Domain/
COPY src/Coglatas.UI.Core/Coglatas.UI.Core.csproj src/Coglatas.UI.Core/
COPY src/Coglatas.Application/Coglatas.Application.csproj src/Coglatas.Application/
COPY src/Coglatas.Infrastructure/Coglatas.Infrastructure.csproj src/Coglatas.Infrastructure/
COPY src/Coglatas.Web/Coglatas.Web.csproj src/Coglatas.Web/
COPY src/Coglatas.Application/packages.lock.json src/Coglatas.Application/
COPY src/Coglatas.Infrastructure/packages.lock.json src/Coglatas.Infrastructure/
COPY src/Coglatas.Web/packages.lock.json src/Coglatas.Web/
RUN --mount=type=cache,id=coglatas-docker-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet restore src/Coglatas.Web/Coglatas.Web.csproj --locked-mode

COPY . .
RUN rm -rf src/Coglatas.Web/wwwroot/*
COPY --from=frontend-build /src/frontend/dist/coglatas-web/ src/Coglatas.Web/wwwroot/
# BuildKit cache mounts are mutable and can be pruned independently from cached
# restore layers. Force a restore in the same cache mount as publish so missing
# NuGet packages are repaired before --no-restore is used.
RUN --mount=type=cache,id=coglatas-docker-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet restore src/Coglatas.Web/Coglatas.Web.csproj --locked-mode --force && \
    dotnet publish src/Coglatas.Web/Coglatas.Web.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0.0@sha256:529e320c926237e4e65460db697c580d8f83c0c573bb340e6846a7e8d46cb8bf AS runtime
WORKDIR /app
ARG PR_FUNCTIONAL_APT_FALLBACK=0
# The pinned .NET 11 runtime uses Ubuntu 26.04 (resolute), whose libapt ABI is 7.0.
# Keep a fail-closed APT security floor; do not silently skip the library upgrade.
# Pebble is an unused inherited supervisor: our ENTRYPOINT runs dotnet directly.
# Its bundled Go stdlib is vulnerable; do not ship the unused binary.
RUN set -eu; \
    . /etc/os-release; \
    test "$ID" = ubuntu; \
    test "$VERSION_CODENAME" = resolute; \
    # The signed Ubuntu suites must be fully reachable before dependency resolution.
    test -f /etc/apt/sources.list.d/ubuntu.sources; \
    sed -i \
      -e "s|http://archive.ubuntu.com/ubuntu/|https://archive.ubuntu.com/ubuntu/|g" \
      -e "s|http://security.ubuntu.com/ubuntu/|https://security.ubuntu.com/ubuntu/|g" \
      /etc/apt/sources.list.d/ubuntu.sources; \
    grep -Fq "https://archive.ubuntu.com/ubuntu/" /etc/apt/sources.list.d/ubuntu.sources; \
    grep -Fq "https://security.ubuntu.com/ubuntu/" /etc/apt/sources.list.d/ubuntu.sources; \
    if [ "$PR_FUNCTIONAL_APT_FALLBACK" = 1 ]; then \
      sources=/etc/apt/sources.list.d/ubuntu.sources; \
      cp "$sources" /tmp/ubuntu-canonical.sources; \
      for host in archive security; do \
        list="/etc/apt/ubuntu-${host}.mirrors"; \
        printf 'https://mirrors.mit.edu/ubuntu/\tpriority:1 type:deb\nhttps://%s.ubuntu.com/ubuntu/\tpriority:2\nhttps://mirrors.mit.edu/ubuntu/\tpriority:3\n' "$host" > "$list"; \
        sed -i "s|https://${host}\\.ubuntu\\.com/ubuntu/|mirror+file:${list}|g" "$sources"; \
      done; \
      printf 'Acquire::https::Timeout "15";\n' > /etc/apt/apt.conf.d/99pr-functional-timeout; \
    fi; \
    apt-get -o Acquire::Retries=3 --error-on=any update \
    && apt-get -o Acquire::Retries=3 install -y --no-install-recommends --only-upgrade \
        apt libapt-pkg7.0 \
    && dpkg --compare-versions "$(dpkg-query -W -f='${Version}' apt)" ge 3.2.1ubuntu0.1 \
    && dpkg --compare-versions "$(dpkg-query -W -f='${Version}' libapt-pkg7.0)" ge 3.2.1ubuntu0.1 \
    && apt-get -o Acquire::Retries=3 install -y --no-install-recommends \
        curl \
        openssl \
        libssl3t64 \
    && if [ "$PR_FUNCTIONAL_APT_FALLBACK" = 1 ]; then \
         mv /tmp/ubuntu-canonical.sources /etc/apt/sources.list.d/ubuntu.sources \
         && rm -f /etc/apt/ubuntu-archive.mirrors /etc/apt/ubuntu-security.mirrors /etc/apt/apt.conf.d/99pr-functional-timeout; \
       fi \
    && rm -rf /var/lib/apt/lists/* \
    && rm -f /usr/bin/pebble \
    && test ! -e /usr/bin/pebble \
    && install -d -m 0700 -o "$APP_UID" /app/storage/uploads /app/data/protection-keys
# Normalize publish metadata from restrictive host umasks without granting app write access.
COPY --from=build --chown=0:app --chmod=u=rwX,g=rX,o= /app/publish .
USER $APP_UID
RUN test "$(id -u)" != 0 && test -r /app/appsettings.json && test ! -w /app/appsettings.json && test -r /app/Coglatas.Web.dll && test -r /app/wwwroot/index.html && test ! -w /app && test -w /app/storage/uploads && test -w /app/data/protection-keys
ENV PORT=8080
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet Coglatas.Web.dll --urls http://0.0.0.0:${PORT:-8080}"]
