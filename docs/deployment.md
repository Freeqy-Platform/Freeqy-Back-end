# Deployment

How Freeqy's API is built, shipped and run on one Linux VPS. **Status: nothing has been deployed yet.** The workflows and server files are ready; the owner still has to create the server, the DNS records, the GitHub environments and every secret (see the [owner checklist](#owner-checklist)). Day-to-day operations (logs, backups, restore, incidents) are in [operations.md](operations.md); the server-side files are described in [deploy/README.md](../deploy/README.md).

## Architecture

```
 GitHub                                            VPS (Ubuntu LTS, Docker)
 ------                                            -------------------------------------------------------------
 push to main                                       /opt/freeqy/edge        project freeqy-edge
   -> CI (build + tests)                              caddy :80 :443 (172.30.0.2) -- TLS, HTTP->HTTPS, WebSockets
   -> Deploy workflow                                   |  network freeqy-edge (172.30.0.0/24)
        publish  -> ghcr.io/freeqy-platform/            |-- api.<domain>          -> freeqy-production-api:8080
                    freeqy-api:<sha>, :main             |-- staging-api.<domain>  -> freeqy-staging-api:8080
                    freeqy-mssql-fts:fts-<hash>         |
        deploy-staging  --ssh-->                    /opt/freeqy/staging     project freeqy-staging
        (approval)                                    api (127.0.0.1:5001) -- db (SQL Server + FTS) -- backup (daily)
        deploy-production --ssh-->                  /opt/freeqy/production  project freeqy-production
                                                      api (127.0.0.1:5000) -- db (SQL Server + FTS) -- backup (daily)
```

- The server never builds: it pulls the images from GHCR.
- Staging and production are separate compose stacks with their own database, volumes, secrets and domain, behind one shared Caddy.
- db and backup are on each stack's internal network only (no published ports). The API port is published on `127.0.0.1` only, for the deploy health check.
- Caddy has the fixed address `172.30.0.2` on the `freeqy-edge` network, and the APIs trust `X-Forwarded-*` only from it (`ForwardedHeaders__KnownProxies__0`).
- Both stacks run with `ASPNETCORE_ENVIRONMENT=Production`, so the startup secrets check and HSTS run on staging too.

## Workflows

| File | What it does |
| --- | --- |
| `.github/workflows/ci.yml` | Build and tests on every push to `main`/`dev` and every PR. |
| `.github/workflows/deploy.yml` | Runs after CI succeeds on a push to `main`, or by hand (from `main` only). Jobs: `prepare` (what to deploy) -> `publish` (build and push both images) -> `deploy-staging` -> `deploy-production` (waits for approval). |
| `.github/workflows/deploy-env.yml` | Reusable deploy of one environment, called by `deploy.yml`. |

Image tags: the API image is tagged with the full 40-character commit sha (the deploy tag, the only accepted form) and `main`. The SQL Server image is tagged by content: `freeqy-mssql-fts:fts-<first 12 hex chars of a sha256 over docker/mssql-fts/>`. `publish` builds it only when that tag doesn't exist in GHCR yet, so the database image changes only when `docker/mssql-fts` changes; the full reference goes into `deploy.env` as `DB_IMAGE`.

What a deploy job does:

1. Checks every required secret and variable; on a problem it lists only the names (never values) and stops. Values must be one line without spaces, quotes, backticks or `$` (they go into compose env files), `MSSQL_SA_PASSWORD` must not contain `;`, `FRONTEND_URL` must be an `https://` origin without path or trailing slash, and `SSH_HOST` must be a DNS name or IPv4 address (IPv6 literals are refused).
2. Writes `app.env`, `db.env`, `deploy.env` and `edge.env` on the runner (mode 600, under `$RUNNER_TEMP`) and the SSH key and pinned `known_hosts`.
3. Copies `deploy/app/compose.yaml`, `deploy/scripts/*`, `scripts/backup-db.sh`, `scripts/backup-loop.sh`, `scripts/restore-db.sh` and the env files to `/opt/freeqy/<env>/`, and `deploy/edge/*` + `edge.env` to `/opt/freeqy/edge/` (env files `chmod 600` on the server).
4. Starts or updates Caddy (`edge-up.sh`).
5. Runs `deploy.sh <env> <tag>` on the server. The job's short-lived `GITHUB_TOKEN` is passed through SSH stdin (never on a command line) so the server can pull private images.
6. Checks `https://<domain>/health/ready` from the internet (retries for 3 minutes, for the first certificate).
7. Deletes the key and env files from the runner, even on failure.

What `deploy/scripts/deploy.sh` does on the server: validates the arguments, logs in to GHCR with a throwaway docker config, pulls the images, **backs up the database** (a failed backup stops the deploy before anything changes), switches the stack to the new tag, waits up to 180 s for `/health/ready`, and on failure prints the API logs and **rolls back** to the previous tag. On success it records `.current-tag`/`.previous-tag` and prunes old API images (keeping every tag either stack still uses).

**Migrations caveat:** migrations run when the API starts (`Database__MigrateOnStartup=true`). A rollback switches the image back but does **not** undo migrations. Additive migrations are fine; if the old image fails on the new schema, restore the backup taken just before the deploy (see [Restore](#restore-after-a-bad-deploy)). Keep migrations backward compatible (add columns/tables first, remove them in a later release).

## One-time server setup

1. **VPS:** Ubuntu 22.04 or 24.04 LTS, x86-64 (the images are `linux/amd64`). Each SQL Server needs at least 2 GB of RAM (`MSSQL_MEMORY_LIMIT_MB`, default 2048) and there are two (staging and production), plus the APIs, Caddy and the OS: **8 GB RAM minimum**, 2+ vCPUs (4 better), 40+ GB SSD. SQL Server runs as Express by default (free, 10 GB per database); set `MSSQL_PID` if you have a licence. Turn on the provider's snapshots/backups if offered.
2. **DNS:** create `A` records (IPv4) for `api.<domain>` and `staging-api.<domain>` pointing to the server. **No `AAAA` records** unless IPv6 is enabled in Docker: otherwise Docker proxies IPv6 clients through one address and they all share one rate-limit bucket. The records must resolve before the first deploy, or Caddy can't get certificates.
3. **Deploy key** (on your machine, not the server): `ssh-keygen -t ed25519 -C freeqy-deploy -f freeqy-deploy -N ""`. The public key goes to the server, the private key into GitHub secrets. Use a key only for this.
4. **Bootstrap** (as root on the server, e.g. via the provider console or your own SSH key): copy `deploy/scripts/setup-server.sh` over and run
   `bash setup-server.sh "$(cat freeqy-deploy.pub)"` (paste the public key). It installs Docker from Docker's repository, creates the `deploy` user (key-only, in the docker group), enables `ufw` for 22/80/443 and creates `/opt/freeqy/{edge,staging,production}`. It is safe to re-run.
5. **Firewall:** besides `ufw`, allow only 22, 80, 443 (and 443/udp for HTTP/3) in the provider's cloud firewall. Consider restricting 22 to your IP, but then GitHub-hosted runners can't reach it (their IPs vary): keep 22 open with key-only auth, or use a self-hosted runner.
6. **Host key for `SSH_KNOWN_HOSTS`:** on your machine run `ssh-keyscan -t ed25519 <server-ip>` (add `-p <port>` for a non-standard port). Verify the fingerprint **out of band**: on the server console run `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` and compare it with `ssh-keyscan -t ed25519 <server-ip> | ssh-keygen -lf -`. Only then store the `ssh-keyscan` line as the secret.

Recommended hardening (not done by the script): `PasswordAuthentication no` and `PermitRootLogin prohibit-password` in `/etc/ssh/sshd_config`, `unattended-upgrades`. Note that the `deploy` user is in the docker group, which is root-equivalent on the host.

## GitHub setup

### Environments

Settings -> Environments, create `staging` and `production`:

- `production`: **Required reviewers** = the owner (this is the approval gate). Optionally a wait timer.
- Both: **Deployment branches and tags** = Selected branches -> `main`, so other branches can't use the secrets.

### Secrets (per environment)

Set every secret in **both** environments, with different values for staging and production (separate databases, keys and ideally separate SMTP/Cloudinary credentials or folders). Values must be a single line without spaces, quotes, backticks or `$`.

| Secret | Required | What it is / how to make it |
| --- | --- | --- |
| `SSH_HOST` | yes | Server IPv4 address or DNS name (no IPv6 literal, no port: use `SSH_PORT`). |
| `SSH_USER` | yes | `deploy` (created by setup-server.sh). |
| `SSH_PORT` | no | SSH port, default 22. |
| `SSH_PRIVATE_KEY` | yes | Contents of `freeqy-deploy` (the private key, multi-line). |
| `SSH_KNOWN_HOSTS` | yes | The verified `ssh-keyscan` line(s) for the server. |
| `JWT_KEY` | yes | `openssl rand -base64 48` (64 characters). Different per environment. |
| `MSSQL_SA_PASSWORD` | yes | Strong SA password, 8+ characters with 3 of upper/lower/digit/symbol, **no `;`**, e.g. `openssl rand -base64 32 \| tr -d '/+=' \| cut -c1-28` then append `!1a`. Changing it later needs `ALTER LOGIN` in the database first. |
| `FRONTEND_URL` | yes | Frontend origin, `https://` with no path and no trailing slash, e.g. `https://app.example.com` (email links and the CORS origin). |
| `SMTP_HOST`, `SMTP_PORT` | yes | Your SMTP provider (e.g. port 587). |
| `SMTP_USERNAME`, `SMTP_PASSWORD` | yes | SMTP credentials (an API key / app password, not a personal password). |
| `SMTP_FROM_ADDRESS` | yes | Sender, e.g. `no-reply@example.com` (verify the domain with the provider: SPF/DKIM). |
| `CLOUDINARY_CLOUD_NAME`, `CLOUDINARY_API_KEY`, `CLOUDINARY_API_SECRET` | yes | Cloudinary dashboard -> API keys. |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET` | no (both or neither) | Google sign-in. Redirect URI `https://<api domain>/signin-google`. |
| `GH_OAUTH_CLIENT_ID`, `GH_OAUTH_CLIENT_SECRET` | no (both or neither) | GitHub sign-in (OAuth App). Callback `https://<api domain>/signin-github`. Named `GH_...` because GitHub forbids secret names starting with `GITHUB_`. |
| `SEED_ADMIN_EMAIL`, `SEED_ADMIN_PASSWORD` | no (both or neither) | Creates the first admin on startup (needed to publish the Terms and Privacy Policy, see operations.md). |
| `SEQ_SERVER_URL`, `SEQ_API_KEY` | no | Seq log server. |
| `OTLP_ENDPOINT` | no | OpenTelemetry collector for traces and metrics. |

How they map to the API's settings (`app.env` on the server): `ConnectionStrings__Database=Server=db;Database=Freeqy;User Id=sa;Password=<MSSQL_SA_PASSWORD>;TrustServerCertificate=True`, `Jwt__Key`, `App__FrontendUrl` and `Cors__AllowedOrigins__0` (= `FRONTEND_URL`), `Smtp__Host/Port/UserName/Password/FromAddress`, `Cloudinary__CloudName/ApiKey/ApiSecret`, `Authentication__Google__*`, `Authentication__GitHub__*`, `Database__SeedAdmin__*`, `Seq__ServerUrl/ApiKey`, `OpenTelemetry__OtlpEndpoint`. Optional ones are written only when set.

### Variables

Repository variables (Settings -> Secrets and variables -> Actions -> Variables), not secret:

| Variable | Example | What it is |
| --- | --- | --- |
| `API_DOMAIN` | `api.example.com` | Production API domain (no scheme). |
| `STAGING_API_DOMAIN` | `staging-api.example.com` | Staging API domain. |
| `ACME_EMAIL` | `<your-email>` | Let's Encrypt account email (expiry notices). |

Optional tuning, as repository or environment variables: `MSSQL_PID` (default `Express`), `MSSQL_MEMORY_LIMIT_MB` (default 2048), `BACKUP_RETENTION_DAYS` (default 7), `BACKUP_TIME` (UTC, default `02:00`), `BACKUP_COMPRESSION` (`true`/`false`, default false; Express can't compress), `DB_MEM_LIMIT` (container memory cap for SQL Server, compose size such as `3g`; the compose default applies when unset). The workflow rewrites `deploy.env` on every deploy, so set these here, not on the server.

### GHCR packages

- The `publish` job pushes with the workflow's `GITHUB_TOKEN` (`packages: write`). The first push creates `freeqy-api` and `freeqy-mssql-fts` under the organization and links them to this repository, which gets access automatically.
- Packages are private by default (keep them private). The server pulls with the deploy job's `GITHUB_TOKEN` (`packages: read`), so no long-lived registry token is stored anywhere.
- If a package already exists (e.g. pushed by hand) or pulls fail with `denied`: package page -> Package settings -> **Manage Actions access** -> add this repository (Read, or Write for publishing).
- The organization may restrict who can create packages (Organization settings -> Packages); allow it for this repository if the first publish fails.

## First deploy

1. Finish the server setup and the GitHub setup above, and check that both DNS names resolve to the server.
2. Merge the deploy PR into `main`. The `workflow_run` trigger only works once `deploy.yml` is on the default branch.
3. CI runs, then **Deploy** publishes the images and deploys staging. Watch the run: the first deploy creates the database (migrations on startup, no backup yet because there is no database) and Caddy requests both certificates.
4. Check `https://staging-api.<domain>/health/ready`, sign in, try an upload and an email.
5. The `deploy-production` job waits for approval (see below). Approve it, then check `https://api.<domain>/health/ready`.
6. Publish the Terms and Privacy Policy on each environment (operations.md, "Legal documents").

## Approving production

After staging succeeds, the run shows **Review deployments** (also sent by email/notification to the reviewers). Open the run -> Review deployments -> tick `production` -> Approve and deploy. Reject to skip production for that commit; a later merge deploys a newer tag. Production always gets the same image tag that staging just passed.

## Manual redeploy and rollback

Actions -> Deploy -> **Run workflow**:

- `environment`: `staging` or `production`.
- Branch: always `main` (other branches are refused).
- `tag`: empty = build the current `main` commit and deploy it. A previous full 40-character commit sha = redeploy that existing API image without building (rollback). The SQL Server image tag is computed from `docker/mssql-fts` on the current `main`.

Find previous tags in the earlier Deploy runs' summaries, in `git log` (the tag is the full commit sha), or on the server: `cat /opt/freeqy/production/.current-tag /opt/freeqy/production/.previous-tag`. A manual production run deploys production directly (no staging step) and still waits for approval. The server files (`compose.yaml`, scripts) come from the current `main`.

A rollback to an older image does not undo migrations: see the caveat above.

## Restore after a bad deploy

Every deploy takes a backup before switching images (`Freeqy_YYYYMMDD_HHMMSS.bak` in the stack's `sql-backups` volume), and the backup service takes one every day. On the server, as `deploy` (`<env>` = `production` or `staging`):

```bash
cd /opt/freeqy/<env>
export IMAGE_TAG="$(cat .current-tag)"                 # compose needs it to read compose.yaml
dc() { docker compose -p freeqy-<env> --env-file deploy.env "$@"; }
dc exec db ls -l /var/opt/mssql/backup                 # pick the file taken just before the deploy
dc stop api
dc exec backup bash /scripts/restore-db.sh /var/opt/mssql/backup/Freeqy_YYYYMMDD_HHMMSS.bak
```

Then redeploy the image that matches that backup (Run workflow with its tag), and check `/health/ready`. Details, restore drills and copying backups off the server: [operations.md](operations.md#backups).

## Owner checklist

Nothing below exists yet; the owner provides all of it:

- [ ] A VPS (Ubuntu LTS, 8 GB RAM minimum) and root access to run `setup-server.sh` once.
- [ ] A domain and `A` records for `api.<domain>` and `staging-api.<domain>`.
- [ ] A deploy SSH key pair and the server's verified host key.
- [ ] An SMTP provider (domain verified for the sender address).
- [ ] A Cloudinary account (API key and secret).
- [ ] Optional: Google and GitHub OAuth apps (callback URLs on each API domain), Seq, an OTLP collector.
- [ ] GitHub: environments `staging` and `production` (required reviewer on production, branch `main` only), every secret in both environments, the three repository variables, and GHCR package access if needed.
- [ ] Off-server storage for backups (not automated yet; see operations.md).
- [ ] Approve the first production deploy.
