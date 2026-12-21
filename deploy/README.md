# deploy/

Server-side files for running Freeqy on one Linux VPS with Docker Compose. The full guide (server setup, DNS,
GitHub environments and secrets, first deploy, rollback and restore) is in [docs/deployment.md](../docs/deployment.md).

| File | Goes to | What it is |
|------|---------|------------|
| `edge/compose.yaml` | `/opt/freeqy/edge/` | Shared Caddy proxy (project `freeqy-edge`): ports 80/443 (+443/udp), automatic HTTPS, owns the `freeqy-edge` network (172.30.0.0/24, Caddy fixed at 172.30.0.2, the only proxy the APIs trust) |
| `edge/Caddyfile` | `/opt/freeqy/edge/` | `API_DOMAIN` -> production API, `STAGING_API_DOMAIN` -> staging API (noindex), 60 MB body limit, compression |
| `app/compose.yaml` | `/opt/freeqy/<env>/` | One stack (`freeqy-staging` or `freeqy-production`): api (read-only, no capabilities), SQL Server with FTS, nightly backup |
| `scripts/deploy.sh` | `/opt/freeqy/<env>/scripts/` | `deploy.sh <staging\|production> <tag>`: pull, backup, switch, health check, rollback |
| `scripts/edge-up.sh` | `/opt/freeqy/<env>/scripts/` (any copy) | Validates edge.env and the Caddyfile, starts/updates the edge stack |
| `scripts/setup-server.sh` | run once by the owner, as root | Installs Docker, creates the `deploy` user, firewall, `/opt/freeqy/*` |

The repo's `scripts/backup-db.sh`, `scripts/backup-loop.sh` and `scripts/restore-db.sh` are copied into
`/opt/freeqy/<env>/scripts/` too (the backup service and deploy.sh use them).

## Files on the server that are not in the repo

`/opt/freeqy/edge/edge.env` (not secret):

```
API_DOMAIN=api.example.com
STAGING_API_DOMAIN=staging-api.example.com
ACME_EMAIL=<your-email>
```

`/opt/freeqy/<env>/deploy.env` (not secret):

```
# staging or production; must match the folder name
DEPLOY_ENV=staging
API_IMAGE=ghcr.io/freeqy-platform/freeqy-api
# full image reference, written by the workflow (content-addressed tag)
DB_IMAGE=ghcr.io/freeqy-platform/freeqy-mssql-fts:fts-<hash>
# production 5000, staging 5001; bound to 127.0.0.1 only (health check)
API_HOST_PORT=5001
BACKUP_RETENTION_DAYS=7
# daily backup time, UTC
BACKUP_TIME=02:00
# Optional: MSSQL_PID=Express (default), MSSQL_MEMORY_LIMIT_MB=2048, DB_MEM_LIMIT=2560m,
#           BACKUP_COMPRESSION=false
```

`/opt/freeqy/<env>/app.env` (mode 600): the API's settings as .NET environment variables (`Jwt__Key=...`,
`ConnectionStrings__Database=Server=db;Database=Freeqy;User Id=sa;Password=...;TrustServerCertificate=True`,
`App__FrontendUrl`, `Cors__AllowedOrigins__0`, `Smtp__*`, `Cloudinary__*`, optional `Authentication__*`, `Seq__*`,
`OpenTelemetry__OtlpEndpoint`). Plain `KEY=value` lines, no quotes.

`/opt/freeqy/<env>/db.env` (mode 600): `MSSQL_SA_PASSWORD=...` (the same password as in the connection string).

Staging and production both run with `ASPNETCORE_ENVIRONMENT=Production` on purpose (set in `app/compose.yaml`,
not in deploy.env, which the workflow rewrites on every deploy), so the production checks run on staging first.

IPv6: create DNS A records only (no AAAA) unless you enable IPv6 in Docker. Through Docker's userland proxy,
IPv6 clients reach Caddy as the gateway address, so the API would see one IP for all of them (rate limits, logs).
The server setup leaves Docker's defaults alone on purpose.

deploy.sh keeps `.current-tag` and `.previous-tag` next to them. Set `FREEQY_ROOT` to use another base folder
(local testing).
