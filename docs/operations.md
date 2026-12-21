# Operations

How to configure, run, watch, back up and recover the Freeqy API. The commands below use the local `compose.yaml`; the same steps apply on the server.

## Deploy

Production and staging run on one VPS with docker compose behind Caddy, deployed by GitHub Actions: see [deployment.md](deployment.md) (server setup, secrets, approving production, rollback). On the server each stack lives in `/opt/freeqy/<env>` and its services are `api`, `db` and `backup`, so translate the commands below like this:

```bash
cd /opt/freeqy/production                      # or staging
export IMAGE_TAG="$(cat .current-tag)"
dc() { docker compose -p freeqy-production --env-file deploy.env "$@"; }
dc logs --tail 200 api                         # = docker compose logs freeqy-api
dc exec backup bash /scripts/backup-db.sh      # one-off backup (the backup service always runs there)
```

Secrets there come from GitHub Environment secrets, written by the deploy job to `app.env`/`db.env` (mode 600); change them in GitHub and redeploy, not on the server. The API's port is `127.0.0.1:5000` (production) and `127.0.0.1:5001` (staging). The API trusts forwarded headers only from Caddy's fixed address on the `freeqy-edge` network (`ForwardedHeaders__KnownProxies__0=172.30.0.2`).

## Environments and secrets

`ASPNETCORE_ENVIRONMENT` is `Development` (Swagger on, relaxed checks) or `Production` (anything public). Every secret comes from environment variables (a `.env` on the server, or the host's secret store). Never put a secret in `appsettings.json`, in the repo, or in a docker image. ASP.NET Core maps `Section:Key` to the env var `Section__Key`.

| Setting | Env var | Required in Production | Notes |
| --- | --- | --- | --- |
| `ConnectionStrings:Database` | `ConnectionStrings__Database` | yes | compose builds it from `MSSQL_SA_PASSWORD`; use a dedicated login (not `sa`) on a real server |
| `Jwt:Key` | `Jwt__Key` (compose: `JWT_KEY`) | yes | 32+ random characters (`openssl rand -base64 48`) |
| `App:FrontendUrl` | `App__FrontendUrl` (compose: `FRONTEND_URL`) | yes | used in email links |
| `Cors:AllowedOrigins` | `Cors__AllowedOrigins__0`, `__1`, ... | yes | frontend origins |
| `Smtp:*` | `Smtp__Host`, `Smtp__Port`, `Smtp__UserName`, `Smtp__Password`, `Smtp__FromAddress` | yes | transactional emails |
| `Cloudinary:*` | `Cloudinary__CloudName`, `Cloudinary__ApiKey`, `Cloudinary__ApiSecret` | yes | photos, banners, files |
| `Authentication:Google:*`, `Authentication:GitHub:*` | `Authentication__Google__ClientId`, `..._ClientSecret`, same for GitHub | no | OAuth sign-in is off when empty |
| `Database:SeedAdmin:*` | `Database__SeedAdmin__Email`, `Database__SeedAdmin__Password` | no | creates the first admin |
| `Seq:ServerUrl`, `Seq:ApiKey` | `Seq__ServerUrl`, `Seq__ApiKey` | no | logs to Seq when set |
| `OpenTelemetry:OtlpEndpoint` | `OpenTelemetry__OtlpEndpoint` | no | traces and metrics when set |
| `ForwardedHeaders:*` | `ForwardedHeaders__TrustAll`, `ForwardedHeaders__KnownProxies__0`, `ForwardedHeaders__KnownNetworks__0` | depends on proxy | see below |

In Production the API refuses to start when a required value is missing, with a message naming it. Fix the variable and restart; don't relax the check.

Local development: `dotnet user-secrets` (see `CLAUDE.md`) or `cp .env.example .env` for compose. `.env` is git-ignored.

## Running with compose

```bash
cp .env.example .env                                   # then replace every placeholder
docker compose up --build -d                           # API (http://localhost:5000) + SQL Server
docker compose --profile observability up -d seq       # optional Seq, UI on http://localhost:5341
docker compose --profile backup up -d backup           # optional nightly backups
```

Without a profile only `freeqy-api` and `db` start. The database and Seq ports are bound to `127.0.0.1` only. Migrations run on startup (`Database__MigrateOnStartup=true`).

## Reverse proxy, HTTPS, HSTS

The API listens on plain HTTP (port 8080 in the container) and is meant to sit behind a reverse proxy (nginx, Caddy, Traefik, a cloud load balancer) that terminates TLS.

- The proxy must send `X-Forwarded-For` and `X-Forwarded-Proto`. The API only trusts them from known proxies, so the real client IP is used for rate limits and logs, and `https` for redirects and HSTS.
- Trust the proxy with `ForwardedHeaders__KnownProxies__0=<proxy IP>` or `ForwardedHeaders__KnownNetworks__0=<CIDR>` (more with `__1`, `__2`). `ForwardedHeaders__TrustAll=true` trusts any sender: only use it when the API port is unreachable except through the proxy (for example a private docker network with no published port). The default `compose.yaml` publishes `5000:8080` on all interfaces: behind a proxy on the same host, change it to `127.0.0.1:5000:8080`, or anyone can reach the API directly, spoof `X-Forwarded-For` and get around the per-IP rate limits.
- In Production the API sends HSTS (one year, `includeSubDomains`). Only enable this once HTTPS works for every subdomain.
- WebSockets must pass through for SignalR (`/hubs/chat`, `/hubs/notifications`): forward `Upgrade` and `Connection` headers and raise the proxy's read timeout (for example 1 hour).
- Don't publish port 5000 to the internet on a real server; let only the proxy reach it.

## Health checks

| Endpoint | Meaning | Use for |
| --- | --- | --- |
| `GET /health` | liveness: the process answers | restart policy / container liveness |
| `GET /health/ready` | readiness: the database is reachable | load balancer, deploy gates, uptime monitor |

Both are anonymous and not rate limited. The runtime image has no `curl`, so compose doesn't define an API healthcheck; probe from the proxy or the host instead (`curl -fsS http://localhost:5000/health/ready`).

## Logs, traces, metrics

- Serilog writes structured logs to the console (`docker compose logs -f freeqy-api`). Levels: `Serilog:MinimumLevel` in config (`Serilog__MinimumLevel__Default=Debug` to raise temporarily).
- Seq: set `Seq__ServerUrl` (with compose: `http://seq:5341`) and optionally `Seq__ApiKey`. Start Seq with the `observability` profile. `SEQ_ADMIN_PASSWORD` is read only on Seq's first start (the `seq-data` volume keeps it after that); Seq won't start without it. Change it later in the Seq UI.
- Correlation id: every request gets an id (taken from an incoming `X-Correlation-Id` header, or created). It's in every log line and returned in the `X-Correlation-Id` response header. Ask users or the frontend to report it with errors and search for it in Seq.
- OpenTelemetry: set `OpenTelemetry__OtlpEndpoint` (an OpenTelemetry Collector, Grafana Alloy, or a vendor's OTLP endpoint) to export traces and metrics for ASP.NET Core, HttpClient, EF Core and the .NET runtime. Off when empty.

## Rate limits

From `RateLimiting` in `src/Freeqy.Api/appsettings.json` (override with env vars, e.g. `RateLimiting__Messages__PermitLimit=60`). A rejected request gets 429 with `Retry-After` and ProblemDetails.

| Policy | Limit | Partition |
| --- | --- | --- |
| Global | 120 / minute | per user (per IP when anonymous) |
| Authentication | 10 / minute | per IP |
| Reports | 10 / hour | per user |
| Messages | 30 / minute | per user |
| DirectConversations (new DMs) | 20 / hour | per user |
| Uploads | 30 / hour | per user |
| Invitations (invitations, join requests, endorsements) | 30 / hour | per user |
| PublicSearch (anonymous) | 60 / minute | per IP |

Behind a proxy, rate limits are only per real client if forwarded headers are configured (see above); otherwise every request appears to come from the proxy.

## Backups

**Backups contain secrets.** Besides every user's data, ASP.NET Core Data Protection keys (used for email confirmation and password reset tokens and OAuth cookies) are stored unencrypted in the `DataProtectionKeys` table. Anyone with a backup can forge those tokens: store, copy and delete backups like secrets (encrypted, access-restricted).

Full backups with `BACKUP DATABASE ... WITH CHECKSUM` (compressed) to a dated file `Freeqy_YYYYMMDD_HHMMSS.bak`, verified with `RESTORE VERIFYONLY`. Files older than `BACKUP_RETENTION_DAYS` (default 7) are deleted only after a successful backup.

Scripts (`scripts/`), all configured through env vars (`DB_HOST`, `DB_PORT`, `DB_NAME`, `DB_USER`, `DB_PASSWORD` or `MSSQL_SA_PASSWORD`, `BACKUP_DIR`, `BACKUP_LOCAL_DIR`, `BACKUP_RETENTION_DAYS`); the password is passed to sqlcmd through `SQLCMDPASSWORD`, never on the command line:

- `backup-db.sh [--retention-days N]` / `backup-db.ps1 [-RetentionDays N]`
- `restore-db.sh [--yes] [--database NAME] <file>` / `restore-db.ps1 -File <file> [-Yes]` (the PowerShell one restores over the same name only)
- `backup-loop.sh`: the scheduler used by the compose `backup` service

`BACKUP_DIR` and the restore file path are paths **as seen by SQL Server**, because the server itself writes and reads the file. In compose that's `/var/opt/mssql/backup`, the `sql-backups` volume shared by `db` and `backup`.

### Schedule (compose)

```bash
docker compose --profile backup up -d backup     # runs every day at BACKUP_TIME (UTC, default 02:00)
docker compose logs backup                       # check results; a failure prints "BACKUP FAILED"
```

### One-off backup

```bash
docker compose --profile backup run --rm --entrypoint bash backup /scripts/backup-db.sh
docker compose exec db ls -l /var/opt/mssql/backup
```

### Copy backups off the server

Backups on the same disk as the database don't survive losing that disk. Off-server storage is not automated yet: copy them out regularly:

```bash
docker compose cp db:/var/opt/mssql/backup/Freeqy_20261221_020000.bak ./Freeqy_20261221_020000.bak
```

Then upload to separate storage (encrypted, access-restricted: a backup contains every user's data).

### Restore

1. Stop the API so nothing writes during the restore: `docker compose stop freeqy-api`.
2. Pick the file: `docker compose exec db ls -l /var/opt/mssql/backup` (to restore a file from elsewhere, `docker compose cp ./file.bak db:/var/opt/mssql/backup/`).
3. Restore (asks you to type the database name unless `--yes`; replaces the database and disconnects every session):
   ```bash
   docker compose --profile backup run --rm --entrypoint bash backup \
     /scripts/restore-db.sh /var/opt/mssql/backup/Freeqy_20261221_020000.bak
   ```
4. Start the API: `docker compose start freeqy-api`, then check `/health/ready` and sign in.

### Restore drill (monthly)

A backup you never restored is a guess. Once a month:

1. Restore the latest backup under another name, next to the live database:
   ```bash
   docker compose --profile backup run --rm --entrypoint bash backup \
     /scripts/restore-db.sh --yes --database Freeqy_restore_test /var/opt/mssql/backup/<latest>.bak
   ```
2. Check it: `docker compose exec db /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -Q "SELECT COUNT(*) FROM Freeqy_restore_test.dbo.AspNetUsers"` (prompts for the password) and compare with production.
3. Drop it: `... -Q "DROP DATABASE Freeqy_restore_test"`.
4. Note the date, file, duration and row counts. If anything failed, fix the backup before doing anything else.

## Background jobs

- Account deletion: a user requests deletion (password, or an emailed code for OAuth-only accounts); the account is deleted after a 14-day grace period. Signing in and cancelling undoes it. An hourly background job anonymizes accounts whose grace period has ended (photos removed from storage, personal data wiped, content kept as "Deleted user"). Users who still own projects or teams must hand them over or delete them first.
- Notification cleanup, meeting reminders and task reminders run on their own intervals (`Notifications`, `Meetings`, `Tasks` sections in config).

Jobs run inside the API process: run one API instance until jobs get a distributed lock.

## Legal documents (before launch)

Registration requires accepting the current Terms of Service and Privacy Policy, so an admin must publish both before users can sign up:

1. Sign in as an admin (seeded with `Database__SeedAdmin__*`).
2. Publish the Terms and the Privacy Policy with `POST /api/v1/admin/legal` (see Swagger for the body), each with a version, title, and markdown content or a URL.
3. Check `GET /api/v1/legal/terms` and `GET /api/v1/legal/privacy` (anonymous).

Publishing a new version makes `GET users/me` return `mustAcceptTerms` for every user until they accept it again.

## Incident checklist

### A secret leaked (committed, logged, shared)

1. Rotate it at the source first: new SMTP password, new Cloudinary key, new OAuth client secret, new database password (`ALTER LOGIN ... WITH PASSWORD`).
2. Update the env var / secret store and restart the API (`docker compose up -d`).
3. `Jwt:Key` leaked: set a new key and restart. Every access token becomes invalid at once (users sign in again); refresh tokens are kept in the database, so also revoke them if the attacker may have used the key (delete rows from the refresh token table).
4. If it was committed: rotating is the fix. Rewriting git history doesn't help once it was pushed.
5. Check logs (Seq) for use of the old secret since the leak, and note what was exposed.

### Data loss or corruption

1. Stop the API (`docker compose stop freeqy-api`) to stop further damage.
2. Find the last good backup (before the incident; check `docker compose logs backup`).
3. Optional, to keep evidence: back up the current, broken state first (`backup-db.sh` writes a new file without touching older ones).
4. Restore (see "Restore"), start the API, check `/health/ready`, sign in, check the affected data.
5. Tell affected users what was lost between the backup and the incident.

### API down

1. `curl -fsS http://localhost:5000/health` (process) and `/health/ready` (database).
2. `docker compose ps` and `docker compose logs --tail 200 freeqy-api db`.
3. A missing secret in Production stops startup with a message naming the setting.
4. Database full or unhealthy: check the disk (`docker system df`, backups pruning), then the `db` logs.
