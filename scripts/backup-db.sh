#!/usr/bin/env bash
# Full backup of the Freeqy database to a dated .bak file with sqlcmd, then prune old backups.
#
# Usage: scripts/backup-db.sh [--retention-days N]
#
# Environment (no password is ever hardcoded):
#   DB_HOST               SQL Server host (default localhost)
#   DB_PORT               port (default 1433)
#   DB_NAME               database (default Freeqy)
#   DB_USER               login (default sa)
#   DB_PASSWORD           password (falls back to MSSQL_SA_PASSWORD; required)
#   BACKUP_DIR            folder AS SEEN BY SQL SERVER (default /var/opt/mssql/backup)
#   BACKUP_LOCAL_DIR      same folder as seen by this script, used for pruning (optional;
#                         when unset or missing, old backups are not pruned)
#   BACKUP_RETENTION_DAYS delete backups older than this many days (default 7)
#   BACKUP_COMPRESSION    true/false (default true; set false on SQL Server Express)
#   BACKUP_DIR_OWNER      uid:gid to chown BACKUP_LOCAL_DIR to when running as root (optional)
#   SQLCMD                sqlcmd binary (default: sqlcmd on PATH, else /opt/mssql-tools18/bin/sqlcmd)
set -euo pipefail

retention="${BACKUP_RETENTION_DAYS:-7}"
while [ $# -gt 0 ]; do
  case "$1" in
    --retention-days) retention="${2:?--retention-days needs a value}"; shift 2 ;;
    -h|--help) sed -n '2,20p' "$0"; exit 0 ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

host="${DB_HOST:-localhost}"
port="${DB_PORT:-1433}"
db="${DB_NAME:-Freeqy}"
user="${DB_USER:-sa}"
password="${DB_PASSWORD:-${MSSQL_SA_PASSWORD:-}}"
backup_dir="${BACKUP_DIR:-/var/opt/mssql/backup}"
local_dir="${BACKUP_LOCAL_DIR:-}"
compression="${BACKUP_COMPRESSION:-true}"

[ -n "$password" ] || { echo "DB_PASSWORD (or MSSQL_SA_PASSWORD) is not set" >&2; exit 2; }
[[ "$db" =~ ^[A-Za-z0-9_-]+$ ]] || { echo "Invalid DB_NAME: $db" >&2; exit 2; }
[[ "$retention" =~ ^[0-9]+$ ]] && [ "$retention" -ge 1 ] || { echo "Retention must be a whole number >= 1" >&2; exit 2; }
[[ "$backup_dir" != *"'"* ]] || { echo "BACKUP_DIR must not contain quotes" >&2; exit 2; }

sqlcmd_bin="${SQLCMD:-}"
if [ -z "$sqlcmd_bin" ]; then
  if command -v sqlcmd >/dev/null 2>&1; then sqlcmd_bin=sqlcmd; else sqlcmd_bin=/opt/mssql-tools18/bin/sqlcmd; fi
fi

if [ -n "$local_dir" ] && [ -n "${BACKUP_DIR_OWNER:-}" ] && [ "$(id -u)" = 0 ]; then
  mkdir -p "$local_dir" && chown "$BACKUP_DIR_OWNER" "$local_dir"
fi

stamp="$(date -u +%Y%m%d_%H%M%S)"
file="${backup_dir%/}/${db}_${stamp}.bak"
options="INIT, CHECKSUM, STATS = 25"
[ "$compression" = "true" ] && options="COMPRESSION, $options"

# The password goes through SQLCMDPASSWORD, never on the command line (visible in ps).
export SQLCMDPASSWORD="$password"
run_sql() { "$sqlcmd_bin" -S "tcp:${host},${port}" -U "$user" -C -b -Q "$1"; }

echo "[$(date -u +%FT%TZ)] Backing up [$db] to $file"
run_sql "BACKUP DATABASE [$db] TO DISK = N'$file' WITH $options;"
run_sql "RESTORE VERIFYONLY FROM DISK = N'$file' WITH CHECKSUM;"
echo "[$(date -u +%FT%TZ)] Backup verified: $file"

# Prune only after a successful backup, so a failing job never deletes the last good copies.
if [ -n "$local_dir" ] && [ -d "$local_dir" ]; then
  find "$local_dir" -maxdepth 1 -type f -name "${db}_*.bak" -mmin +$((retention * 1440)) -print -delete \
    | sed 's/^/Deleted old backup: /'
else
  echo "BACKUP_LOCAL_DIR not set or not found: old backups were not pruned"
fi
