# syntax=docker/dockerfile:1.29@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183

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

# Match the full production image permission contract, even for owner-only artifacts.
COPY --chown=0:app --chmod=u=rwX,g=rX,o= artifacts/main-runtime/publish/ ./
RUN rm -rf /app/wwwroot && mkdir -p /app/wwwroot
COPY --chown=0:app --chmod=u=rwX,g=rX,o= artifacts/main-runtime/frontend/ /app/wwwroot/

USER $APP_UID
RUN test "$(id -u)" != 0 && test -r /app/appsettings.json && test ! -w /app/appsettings.json && test -r /app/Coglatas.Web.dll && test -r /app/wwwroot/index.html && test ! -w /app && test -w /app/storage/uploads && test -w /app/data/protection-keys
ENV PORT=8080
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet Coglatas.Web.dll --urls http://0.0.0.0:${PORT:-8080}"]
