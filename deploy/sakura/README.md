# Sakura VPS deployment

`deploy/sakura/deploy.sh` is the canonical deployment entrypoint for the Sakura VPS.

## Persist the edge topology

The edge mode is deployment state and must live outside the Git worktree. Configure exactly one of these values in the owner-only deployment environment file (default `/srv/coglatas/deploy/.env`):

```dotenv
COGLATAS_EDGE_MODE=caddy
```

or:

```dotenv
COGLATAS_EDGE_MODE=trycloudflare
```

There is intentionally no implicit default. A deployment with no configured mode fails before Docker build/start operations so an unrelated pull cannot silently switch proxy topology.

The current host-side Cloudflare Quick Tunnel topology uses:

```dotenv
COGLATAS_EDGE_MODE=trycloudflare
```

That mode selects the tracked `docker-compose.trycloudflare.yml` overlay, keeps the origin on loopback, disables only forwarded-header count symmetry for the trusted tunnel path, and retains HTTPS-required, HSTS, Secure-cookie, trusted-network, and `ForwardLimit=1` protections.

Do not keep a second operator-side copy of `docker-compose.trycloudflare.yml` under `/srv/coglatas/deploy`; the deployment script intentionally uses the tracked overlay next to the base Compose file.

<!-- coderabbit-ai-generated:v1 -->

<!-- coderabbit-ai-generated-section:v1:acc704294bc574b2e526f22e8eda35d76dd84037932284f75b2d0d6c5c903fbd -->

## Configure public Caddy TLS

In `caddy` mode, the deployment script now uses the tracked Caddyfile by default.
Set the public DNS hostname in the deployment environment file:

```dotenv
COGLATAS_PUBLIC_HOST=portal.example.com
ALLOWED_HOSTS=localhost;portal.example.com
```

Use a bare hostname with DNS pointing to this host. Keep public TCP ports 80
and 443 reachable for certificate issuance and redirects, and leave
`HTTPS_PORT` at 443. Caddy redirects HTTP to HTTPS before proxying to the
private web container. Use the HTTPS URL for readiness checks through Caddy;
the loopback port 5000 also leads to the HTTP redirect listener.

An operator who intentionally uses a custom Caddyfile must set
`COGLATAS_CADDYFILE` to its absolute path and verify that public HTTP cannot
reach the app through it. The former default at `/srv/coglatas/deploy/Caddyfile`
is no longer selected automatically. Quick Tunnel mode does not require a
Caddy hostname.

## Deploy after a pull or merge

<!-- /coderabbit-ai-generated:v1 -->

Once `COGLATAS_EDGE_MODE` is persisted, normal deployments do not need a topology argument:

```bash
cd /srv/coglatas/app
git pull --ff-only
bash deploy/sakura/deploy.sh
```

A positional `caddy` or `trycloudflare` argument is an explicit one-run override and should be used only when intentionally changing or testing topology.

For non-mutating contract validation:

```bash
COGLATAS_DEPLOY_VALIDATE_ONLY=true bash deploy/sakura/deploy.sh
```

In TryCloudflare mode the deployment is not considered ready until both `/health/ready` and the asymmetric-forwarded-header CSRF/HSTS/Secure-cookie probe succeed.
