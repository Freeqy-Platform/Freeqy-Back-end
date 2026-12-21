#!/usr/bin/env bash
# Restore a .bak file made by backup-db.sh.
#
# Usage: scripts/restore-db.sh [--yes] [--database NAME] <backup file path AS SEEN BY SQL SERVER>
#
#   --database NAME  restore under another name (e.g. Freeqy_restore_test for a drill); the data and
#                    log files are then moved to DB_DATA_DIR/NAME_<logical name>.mdf/.ldf
#   --yes            do not ask for confirmation
#
# Environment: DB_HOST, DB_PORT, DB_NAME (default target), DB_USER, DB_PASSWORD (or MSSQL_SA_PASSWORD),
# DB_DATA_DIR (default /var/opt/mssql/data), SQLCMD. Same meaning as in backup-db.sh.
#
# Replacing an existing database disconnects every session on it (SINGLE_USER WITH ROLLBACK IMMEDIATE).
# Stop the API first.
set -euo pipefail

assume_yes=false
target=""
file=""
while [ $# -gt 0 ]; do
  case "$1" in
    --yes|-y) assume_yes=true; shift ;;
    --database) target="${2:?--database needs a value}"; shift 2 ;;
    -h|--help) sed -n '2,15p' "$0"; exit 0 ;;
    -*) echo "Unknown option: $1" >&2; exit 2 ;;
    *) file="$1"; shift ;;
  esac
done
[ -n "$file" ] || { echo "Usage: $0 [--yes] [--database NAME] <backup file>" >&2; exit 2; }

host="${DB_HOST:-localhost}"
port="${DB_PORT:-1433}"
source_db="${DB_NAME:-Freeqy}"
target="${target:-$source_db}"
user="${DB_USER:-sa}"
password="${DB_PASSWORD:-${MSSQL_SA_PASSWORD:-}}"
data_dir="${DB_DATA_DIR:-/var/opt/mssql/data}"

[ -n "$password" ] || { echo "DB_PASSWORD (or MSSQL_SA_PASSWORD) is not set" >&2; exit 2; }
[[ "$target" =~ ^[A-Za-z0-9_-]+$ ]] || { echo "Invalid database name: $target" >&2; exit 2; }
[[ "$file$data_dir" != *"'"* ]] || { echo "Paths must not contain quotes" >&2; exit 2; }

sqlcmd_bin="${SQLCMD:-}"
if [ -z "$sqlcmd_bin" ]; then
  if command -v sqlcmd >/dev/null 2>&1; then sqlcmd_bin=sqlcmd; else sqlcmd_bin=/opt/mssql-tools18/bin/sqlcmd; fi
fi
export SQLCMDPASSWORD="$password"
run_sql() { "$sqlcmd_bin" -S "tcp:${host},${port}" -U "$user" -C -b "$@"; }

# Check the file is readable and intact before touching anything.
run_sql -Q "RESTORE VERIFYONLY FROM DISK = N'$file';" >/dev/null

move=""
if [ "$target" != "$source_db" ]; then
  while IFS='|' read -r logical _physical type _rest; do
    logical="$(echo "$logical" | xargs)"; type="$(echo "$type" | xargs)"
    [ -n "$logical" ] || continue
    [[ "$logical" != *"'"* ]] || { echo "Unexpected logical file name: $logical" >&2; exit 1; }
    case "$type" in
      D) move="$move, MOVE N'$logical' TO N'${data_dir%/}/${target}_${logical}.mdf'" ;;
      L) move="$move, MOVE N'$logical' TO N'${data_dir%/}/${target}_${logical}.ldf'" ;;
      *) move="$move, MOVE N'$logical' TO N'${data_dir%/}/${target}_${logical}'" ;;
    esac
  done < <(run_sql -h -1 -W -s '|' -Q "SET NOCOUNT ON; RESTORE FILELISTONLY FROM DISK = N'$file';")
fi

echo "About to restore $file into database [$target] on $host,$port."
echo "If [$target] exists it will be REPLACED and all its current data lost."
if [ "$assume_yes" != true ]; then
  [ -t 0 ] || { echo "Not an interactive terminal: pass --yes to confirm" >&2; exit 1; }
  read -r -p "Type the database name ($target) to continue: " answer
  [ "$answer" = "$target" ] || { echo "Cancelled."; exit 1; }
fi

run_sql -Q "
IF DB_ID(N'$target') IS NOT NULL ALTER DATABASE [$target] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
BEGIN TRY
  RESTORE DATABASE [$target] FROM DISK = N'$file' WITH REPLACE, RECOVERY, STATS = 25$move;
END TRY
BEGIN CATCH
  IF DB_ID(N'$target') IS NOT NULL ALTER DATABASE [$target] SET MULTI_USER;
  THROW;
END CATCH;
ALTER DATABASE [$target] SET MULTI_USER;"

echo "Restored [$target] from $file"
