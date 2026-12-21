#!/usr/bin/env bash
# Entry point of the compose `backup` service: runs backup-db.sh every day at BACKUP_TIME (UTC, HH:MM).
# A failed run is logged and retried the next day; the container keeps running.
set -uo pipefail

time_of_day="${BACKUP_TIME:-02:00}"
[[ "$time_of_day" =~ ^([01][0-9]|2[0-3]):[0-5][0-9]$ ]] || { echo "BACKUP_TIME must be HH:MM (UTC)" >&2; exit 2; }

script_dir="$(cd "$(dirname "$0")" && pwd)"
echo "Backup service started: daily at $time_of_day UTC, retention ${BACKUP_RETENTION_DAYS:-7} days"

while true; do
  now=$(date -u +%s)
  next=$(date -u -d "today $time_of_day" +%s)
  [ "$next" -le "$now" ] && next=$((next + 86400))
  echo "Next backup at $(date -u -d "@$next" +%FT%TZ)"
  sleep $((next - now))
  if ! bash "$script_dir/backup-db.sh"; then
    echo "[$(date -u +%FT%TZ)] BACKUP FAILED (see output above)" >&2
  fi
done
