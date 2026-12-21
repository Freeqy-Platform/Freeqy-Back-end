#!/usr/bin/env bash
# Starts (or updates) the shared Caddy edge proxy. Run on the server as the deploy user.
#
# Usage: edge-up.sh
#
# Works in $FREEQY_ROOT/edge (default /opt/freeqy/edge), which holds compose.yaml and Caddyfile from deploy/edge/
# and edge.env with API_DOMAIN, STAGING_API_DOMAIN and ACME_EMAIL (not secret).
# Safe to re-run: compose recreates Caddy only when its config changed; a changed Caddyfile is reloaded.
set -euo pipefail

die() { printf '[edge] ERROR: %s\n' "$*" >&2; exit 2; }
log() { printf '[edge %s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"; }

dir="${FREEQY_ROOT:-/opt/freeqy}/edge"
[ -d "$dir" ] || die "edge folder $dir not found"
cd "$dir"
for f in compose.yaml Caddyfile edge.env; do
  [ -f "$f" ] || die "$dir/$f is missing"
done

for key in API_DOMAIN STAGING_API_DOMAIN ACME_EMAIL; do
  value="$(grep -E "^[[:space:]]*$key=" edge.env | tail -n 1 | cut -d= -f2- | tr -d '\r')" || true
  [ -n "$value" ] || die "$key is not set in $dir/edge.env"
done

compose() { docker compose -p freeqy-edge --env-file edge.env "$@"; }

log "validating the Caddyfile"
compose run --rm --no-deps -T caddy caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null \
  || die "Caddyfile is invalid (see the output above)"

log "starting the edge stack"
compose pull --quiet
compose up -d --remove-orphans

# `up` does not restart Caddy when only the mounted Caddyfile changed: reload it (no downtime)
if compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null 2>&1; then
  log "Caddyfile reloaded"
else
  log "Caddy reload skipped (container just started)"
fi

log "edge stack is up"
compose ps
