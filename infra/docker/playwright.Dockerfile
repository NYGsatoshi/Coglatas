# Root package-lock.json resolves @playwright/test 1.64.1. Keep the qualified 1.64.0 Linux image/browser build until the npm package and image are jointly requalified.
FROM mcr.microsoft.com/playwright:v1.64.0-noble

WORKDIR /work

ENV CI=true

# Match the caller's non-root identity for bind-mounted source. Initialize
# only the owned volume roots; Docker's new-volume copy-up retains ownership.
ARG PLAYWRIGHT_UID=1000
ARG PLAYWRIGHT_GID=1000
ENV HOME=/home/coglatas-playwright
RUN test "$PLAYWRIGHT_UID" -gt 0 && test "$PLAYWRIGHT_GID" -gt 0 \
    && for directory in /work/node_modules /work/frontend/node_modules /work/frontend/.angular/cache /home/coglatas-playwright/.npm; do \
         install -d -m 0750 -o "$PLAYWRIGHT_UID" -g "$PLAYWRIGHT_GID" "$directory" \
         && install -m 0600 -o "$PLAYWRIGHT_UID" -g "$PLAYWRIGHT_GID" /dev/null "$directory/.coglatas-volume-owner" || exit 1; \
       done \
    && chown "$PLAYWRIGHT_UID:$PLAYWRIGHT_GID" /home/coglatas-playwright

USER ${PLAYWRIGHT_UID}:${PLAYWRIGHT_GID}

CMD ["bash"]
