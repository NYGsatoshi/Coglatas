# Root package-lock.json resolves @playwright/test 1.64.1. Keep the qualified 1.64.0 Linux image/browser build until the npm package and image are jointly requalified.
FROM mcr.microsoft.com/playwright:v1.64.0-noble

WORKDIR /work

ARG PLAYWRIGHT_UID=1000
ARG PLAYWRIGHT_GID=1000
ENV CI=true \
    HOME=/home/coglatas-playwright

# Docker initializes empty named volumes from these image directories.
RUN test "$PLAYWRIGHT_UID" -gt 0 \
    && install -d -o "$PLAYWRIGHT_UID" -g "$PLAYWRIGHT_GID" \
      "$HOME" "$HOME/.npm" /work /work/node_modules \
      /work/frontend/node_modules /work/frontend/.angular/cache
USER ${PLAYWRIGHT_UID}:${PLAYWRIGHT_GID}

CMD ["bash"]
