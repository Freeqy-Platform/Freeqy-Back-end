#!/usr/bin/env bash
# Deploys one image tag of the Freeqy API to one stack on this server, with a health check and rollback.
#
# Usage: deploy.sh <staging|production> <image-tag>
#
# Works in $FREEQY_ROOT/<env> (default /opt/freeqy/<env>), which holds compose.yaml, deploy.env, app.env,
# db.env and scripts/ (see deploy/README.md). Run as a user in the docker group, from any folder.
#
# Steps:
#   1. validate the arguments and the stack folder
#   2. remember the running tag (.current-tag; it becomes .previous-tag after a successful deploy)
#   3. log in to ghcr.io when GHCR_USER and GHCR_TOKEN are set (public images need no login), pull the images
#   4. when the database server runs and the Freeqy database exists, back it up with scripts/backup-db.sh
#      (a failed backup stops the deploy)
#   5. IMAGE_TAG=<tag> docker compose -p freeqy-<env> --env-file deploy.env up -d
#      (migrations run on API startup: Database__MigrateOnStartup=true)
#   6. wait for http://127.0.0.1:$API_HOST_PORT/health/ready (HEALTH_TIMEOUT seconds, default 180)
#   7. healthy: write .current-tag/.previous-tag, prune old API images (tags recorded by any stack are kept)
#      and old DB images (images used by a container are kept)
#      unhealthy: print the API logs, roll back to the previous tag, check its health, record it as current
#      and exit 1
#
# A ROLLBACK DOES NOT UNDO MIGRATIONS. The old image usually still works with the new schema when migrations
# are additive; when it does not, restore the backup taken in step 4 (scripts/restore-db.sh, see docs/deployment.md).
#
# Environment:
#   GHCR_USER, GHCR_TOKEN  registry login (optional). The token is read from stdin, never put on a command line,
#                          and stored only in a temporary DOCKER_CONFIG that is deleted on exit.
#   FREEQY_ROOT            base folder (default /opt/freeqy)
#   HEALTH_TIMEOUT         seconds to wait for /health/ready (default 180)
#   PULL_POLICY            always (default) or missing (local testing with images that exist only on this machine)
#
# Exit codes: 0 deployed, 1 deploy failed (rolled back when possible), 2 bad usage or setup.
set -euo pipefail
# The workflow runs this over SSH: a dropped connection must not kill a deploy halfway (e.g. mid-rollback)
trap '' HUP

readonly ALLOWED_ENVS="staging production"

log() { printf '[deploy %s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"; }
step() { printf '\n[deploy %s] ==> %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"; }
die() { printf '[deploy] ERROR: %s\n' "$1" >&2; exit "${2:-2}"; }

usage() { echo "Usage: $(basename "$0") <staging|production> <image-tag>" >&2; exit 2; }

# --- 1. Arguments and setup -------------------------------------------------------------------------------
[ $# -eq 2 ] || usage
env_name="$1"
tag="$2"

case " $ALLOWED_ENVS " in
  *" $env_name "*) ;;
  *) die "unknown environment '$env_name' (allowed: $ALLOWED_ENVS)" ;;
esac
[[ "$tag" =~ ^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$ ]] \
  || die "invalid image tag (allowed: letters, digits, . _ -, at most 128, not starting with . or -)"

root="${FREEQY_ROOT:-/opt/freeqy}"
dir="$root/$env_name"
project="freeqy-$env_name"
health_timeout="${HEALTH_TIMEOUT:-180}"
pull_policy="${PULL_POLICY:-always}"
[[ "$health_timeout" =~ ^[0-9]+$ ]] || die "HEALTH_TIMEOUT must be a number of seconds"
[[ "$pull_policy" == always || "$pull_policy" == missing ]] || die "PULL_POLICY must be always or missing"

[ -d "$dir" ] || die "stack folder $dir not found"
cd "$dir"
for f in compose.yaml deploy.env app.env db.env scripts/backup-db.sh scripts/backup-loop.sh; do
  [ -f "$f" ] || die "$dir/$f is missing"
done

# Reads KEY from deploy.env without executing it (last assignment wins; CR, ' # comment' and quotes stripped).
deploy_env_value() {
  local value
  value="$(grep -E "^[[:space:]]*$1=" deploy.env | tail -n 1 | cut -d= -f2- | tr -d '\r')" || true
  value="${value%%[[:space:]]#*}"
  value="${value#\"}"; value="${value%\"}"
  printf '%s' "$value"
}

api_image="$(deploy_env_value API_IMAGE)"
api_port="$(deploy_env_value API_HOST_PORT)"
db_image="$(deploy_env_value DB_IMAGE)"
deploy_env="$(deploy_env_value DEPLOY_ENV)"
[ -n "$api_image" ] || die "API_IMAGE is not set in deploy.env"
[ -n "$db_image" ] || die "DB_IMAGE is not set in deploy.env"
[[ "$api_port" =~ ^[0-9]{2,5}$ ]] || die "API_HOST_PORT in deploy.env must be a port number"
[ "$deploy_env" = "$env_name" ] || die "DEPLOY_ENV in $dir/deploy.env is '$deploy_env', expected '$env_name'"

# One deploy at a time per stack (flock ships with util-linux on Ubuntu)
if command -v flock >/dev/null 2>&1; then
  exec 9>"$dir/.deploy.lock"
  flock -n 9 || die "another deploy to $env_name is running"
fi

export IMAGE_TAG="$tag"
compose() { docker compose -p "$project" --env-file deploy.env "$@"; }

# shellcheck disable=SC2329 # called by the EXIT trap
cleanup() {
  if [ -n "${tmp_docker_config:-}" ] && [ -d "$tmp_docker_config" ]; then rm -rf "$tmp_docker_config"; fi
}
trap cleanup EXIT

# --- 2. Current tag -----------------------------------------------------------------------------------------
step "Deploying $api_image:$tag to $env_name ($dir)"
current_tag=""
[ -f .current-tag ] && current_tag="$(tr -d '[:space:]' < .current-tag)"
if [ -z "$current_tag" ]; then
  # No record yet (first deploy, or started by hand): use the image of the running api container, but only
  # when it is healthy right now (a failed first deploy leaves a crash-looping container: not a rollback target)
  running_id="$(compose ps --status running -q api 2>/dev/null || true)"
  if [ -n "$running_id" ] && curl -fsS --max-time 5 "http://127.0.0.1:$api_port/health/ready" >/dev/null 2>&1; then
    running_image="$(docker inspect -f '{{.Config.Image}}' "$running_id" 2>/dev/null || true)"
    [ "${running_image%:*}" = "$api_image" ] && current_tag="${running_image##*:}"
  fi
fi
previous_tag="$current_tag"
if [ "$current_tag" = "$tag" ]; then
  # Redeploying the running tag: keep the older rollback target
  previous_tag=""
  [ -f .previous-tag ] && previous_tag="$(tr -d '[:space:]' < .previous-tag)"
fi
log "running tag: ${current_tag:-none}; rollback target: ${previous_tag:-none}"

# --- 3. Registry login and pull -----------------------------------------------------------------------------
if [ -n "${GHCR_USER:-}" ] && [ -n "${GHCR_TOKEN:-}" ]; then
  step "Logging in to ghcr.io as $GHCR_USER"
  # A throwaway config dir: the token never lands in ~/.docker/config.json
  tmp_docker_config="$(mktemp -d)"
  export DOCKER_CONFIG="$tmp_docker_config"
  printf '%s' "$GHCR_TOKEN" | docker login ghcr.io --username "$GHCR_USER" --password-stdin >/dev/null
  log "logged in"
else
  log "GHCR_USER/GHCR_TOKEN not set: pulling without login (public images)"
fi

step "Pulling images (policy: $pull_policy)"
compose pull --quiet --policy "$pull_policy" || die "pulling the images failed: nothing changed" 1

# --- 4. Backup ----------------------------------------------------------------------------------------------
# Runs a bash script read from stdin in the backup container (it has sqlcmd, the DB_* settings and the password)
in_backup() {
  if [ -n "$(compose ps --status running -q backup 2>/dev/null || true)" ]; then
    compose exec -T backup bash -s
  else
    compose run --rm --no-deps -T --entrypoint bash backup -s
  fi
}

db_running="$(compose ps --status running -q db 2>/dev/null || true)"
if [ -n "$db_running" ]; then
  # A first deploy that failed before its migrations leaves a server without the database: nothing to back up
  db_exists="$(in_backup <<'SH'
set -euo pipefail
export SQLCMDPASSWORD="${DB_PASSWORD:-${MSSQL_SA_PASSWORD:-}}"
sqlcmd=/opt/mssql-tools18/bin/sqlcmd
command -v sqlcmd >/dev/null 2>&1 && sqlcmd=sqlcmd
"$sqlcmd" -S "tcp:${DB_HOST:-db},${DB_PORT:-1433}" -U "${DB_USER:-sa}" -C -b -h -1 -W \
  -Q "SET NOCOUNT ON; SELECT CASE WHEN DB_ID(N'${DB_NAME:-Freeqy}') IS NULL THEN 'NULL' ELSE 'EXISTS' END"
SH
)" || die "could not query the database server before the backup: deploy stopped, nothing changed" 1
  db_exists="$(printf '%s' "$db_exists" | tr -d '[:space:]')"
  if [ "$db_exists" = "EXISTS" ]; then
    step "Backing up the database before switching images"
    in_backup <<<'bash /scripts/backup-db.sh' || die "backup failed: deploy stopped, nothing changed" 1
  elif [ "$db_exists" = "NULL" ]; then
    log "database server is running but the database does not exist yet: no backup taken"
  else
    die "unexpected answer when checking the database: deploy stopped, nothing changed" 1
  fi
else
  log "database not running (first deploy?): no backup taken"
fi

# --- 5/6. Start and check -----------------------------------------------------------------------------------
wait_healthy() {
  local url="http://127.0.0.1:$api_port/health/ready" start=$SECONDS
  log "waiting up to ${health_timeout}s for $url"
  while [ $((SECONDS - start)) -lt "$health_timeout" ]; do
    if curl -fsS --max-time 5 "$url" >/dev/null 2>&1; then
      log "healthy after $((SECONDS - start))s"
      return 0
    fi
    sleep 5
  done
  return 1
}

step "Starting $env_name with tag $tag"
up_ok=true
compose up -d --remove-orphans || up_ok=false

if $up_ok && wait_healthy; then
  # --- 7. Success -------------------------------------------------------------------------------------------
  printf '%s\n' "$tag" > .current-tag
  if [ -n "$previous_tag" ]; then printf '%s\n' "$previous_tag" > .previous-tag; else rm -f .previous-tag; fi

  step "Pruning old API images"
  # Keep every tag recorded by any stack on this server (staging and production share the image repository)
  keep=" $tag $previous_tag "
  for f in "$root"/*/.current-tag "$root"/*/.previous-tag; do
    [ -f "$f" ] && keep="$keep$(tr -d '[:space:]' < "$f") "
  done
  docker image ls "$api_image" --format '{{.Tag}}' | while read -r t; do
    [ -n "$t" ] && [ "$t" != "<none>" ] || continue
    case "$keep" in *" $t "*) continue ;; esac
    if docker image rm "$api_image:$t" >/dev/null 2>&1; then log "removed $api_image:$t"; fi
  done
  # Old database images (content-addressed tags): docker refuses to remove one that any container still uses,
  # so the running db image (and the other stack's) always stays
  if [[ "$db_image" != *@* ]]; then
    db_repo="${db_image%:*}"
    docker image ls "$db_repo" --format '{{.Tag}}' | while read -r t; do
      [ -n "$t" ] && [ "$t" != "<none>" ] && [ "$db_repo:$t" != "$db_image" ] || continue
      if docker image rm "$db_repo:$t" >/dev/null 2>&1; then log "removed $db_repo:$t"; fi
    done
  fi
  docker image prune -f >/dev/null || true

  step "Deployed $api_image:$tag to $env_name"
  exit 0
fi

# --- 7. Failure and rollback --------------------------------------------------------------------------------
log "DEPLOY FAILED: $tag did not become healthy"
log "last API log lines:"
compose logs --no-color --tail 80 api || true

if [ -z "$previous_tag" ]; then
  die "no previous tag to roll back to; the stack is left as it is" 1
fi

step "Rolling back $env_name to $previous_tag"
log "note: migrations applied by $tag are NOT undone; restore the pre-deploy backup if $previous_tag fails on the new schema"
export IMAGE_TAG="$previous_tag"
if compose up -d --remove-orphans && wait_healthy; then
  # Record what is running now. Never keep the failed tag as a rollback target.
  printf '%s\n' "$previous_tag" > .current-tag
  old_previous=""
  [ -f .previous-tag ] && old_previous="$(tr -d '[:space:]' < .previous-tag)"
  if [ "$old_previous" = "$previous_tag" ] || [ "$old_previous" = "$tag" ]; then rm -f .previous-tag; fi
  die "rolled back to $previous_tag, which is healthy; $tag was NOT deployed" 1
fi
log "last API log lines after the rollback:"
compose logs --no-color --tail 80 api || true
die "ROLLBACK FAILED: $previous_tag is not healthy either; $env_name needs manual attention" 1
