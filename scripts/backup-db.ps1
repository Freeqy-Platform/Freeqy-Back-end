<#
.SYNOPSIS
  Full backup of the Freeqy database to a dated .bak file with sqlcmd, then prune old backups.
  Same environment variables as backup-db.sh: DB_HOST, DB_PORT, DB_NAME, DB_USER,
  DB_PASSWORD (or MSSQL_SA_PASSWORD), BACKUP_DIR (path as seen by SQL Server),
  BACKUP_LOCAL_DIR (same folder as seen from here, for pruning), BACKUP_RETENTION_DAYS,
  BACKUP_COMPRESSION, SQLCMD. No password is hardcoded.
.EXAMPLE
  $env:DB_PASSWORD = '...'; ./scripts/backup-db.ps1 -RetentionDays 7
#>
param(
    [int]$RetentionDays = $(if ($env:BACKUP_RETENTION_DAYS) { [int]$env:BACKUP_RETENTION_DAYS } else { 7 })
)
$ErrorActionPreference = 'Stop'

$dbHost = if ($env:DB_HOST) { $env:DB_HOST } else { 'localhost' }
$port = if ($env:DB_PORT) { $env:DB_PORT } else { '1433' }
$db = if ($env:DB_NAME) { $env:DB_NAME } else { 'Freeqy' }
$user = if ($env:DB_USER) { $env:DB_USER } else { 'sa' }
$password = if ($env:DB_PASSWORD) { $env:DB_PASSWORD } else { $env:MSSQL_SA_PASSWORD }
$backupDir = if ($env:BACKUP_DIR) { $env:BACKUP_DIR } else { '/var/opt/mssql/backup' }
$sqlcmd = if ($env:SQLCMD) { $env:SQLCMD } else { 'sqlcmd' }

if (-not $password) { throw 'DB_PASSWORD (or MSSQL_SA_PASSWORD) is not set' }
if ($db -notmatch '^[A-Za-z0-9_-]+$') { throw "Invalid DB_NAME: $db" }
if ($RetentionDays -lt 1) { throw 'RetentionDays must be >= 1' }
if ($backupDir.Contains("'")) { throw 'BACKUP_DIR must not contain quotes' }

$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd_HHmmss')
$sep = if ($backupDir -match '^[A-Za-z]:\\') { '\' } else { '/' }
$file = $backupDir.TrimEnd('/', '\') + $sep + "${db}_$stamp.bak"
$options = 'INIT, CHECKSUM, STATS = 25'
if ($env:BACKUP_COMPRESSION -ne 'false') { $options = "COMPRESSION, $options" }

$env:SQLCMDPASSWORD = $password
function Invoke-Sql([string]$query) {
    & $sqlcmd -S "tcp:$dbHost,$port" -U $user -C -b -Q $query
    if ($LASTEXITCODE -ne 0) { throw "sqlcmd failed ($LASTEXITCODE)" }
}

try {
    Write-Host "Backing up [$db] to $file"
    Invoke-Sql "BACKUP DATABASE [$db] TO DISK = N'$file' WITH $options;"
    Invoke-Sql "RESTORE VERIFYONLY FROM DISK = N'$file' WITH CHECKSUM;"
    Write-Host "Backup verified: $file"
}
finally {
    Remove-Item Env:SQLCMDPASSWORD -ErrorAction SilentlyContinue
}

if ($env:BACKUP_LOCAL_DIR -and (Test-Path $env:BACKUP_LOCAL_DIR)) {
    $cutoff = (Get-Date).AddDays(-$RetentionDays)
    Get-ChildItem -Path $env:BACKUP_LOCAL_DIR -Filter "${db}_*.bak" -File |
        Where-Object LastWriteTime -lt $cutoff |
        ForEach-Object { Remove-Item $_.FullName; Write-Host "Deleted old backup: $($_.Name)" }
}
else {
    Write-Host 'BACKUP_LOCAL_DIR not set or not found: old backups were not pruned'
}
