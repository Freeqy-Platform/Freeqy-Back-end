<#
.SYNOPSIS
  Restore a .bak file made by backup-db.sh / backup-db.ps1 over a database (default DB_NAME).
  Replacing an existing database disconnects every session on it: stop the API first.
  Same environment variables as restore-db.sh. To restore under ANOTHER name (restore drill),
  use restore-db.sh (it moves the data files); this script restores over the same name only.
.EXAMPLE
  ./scripts/restore-db.ps1 -File /var/opt/mssql/backup/Freeqy_20261221_020000.bak
.EXAMPLE
  ./scripts/restore-db.ps1 -File /var/opt/mssql/backup/Freeqy_20261221_020000.bak -Yes
#>
param(
    [Parameter(Mandatory)] [string]$File,
    [switch]$Yes
)
$ErrorActionPreference = 'Stop'

$dbHost = if ($env:DB_HOST) { $env:DB_HOST } else { 'localhost' }
$port = if ($env:DB_PORT) { $env:DB_PORT } else { '1433' }
$db = if ($env:DB_NAME) { $env:DB_NAME } else { 'Freeqy' }
$user = if ($env:DB_USER) { $env:DB_USER } else { 'sa' }
$password = if ($env:DB_PASSWORD) { $env:DB_PASSWORD } else { $env:MSSQL_SA_PASSWORD }
$sqlcmd = if ($env:SQLCMD) { $env:SQLCMD } else { 'sqlcmd' }

if (-not $password) { throw 'DB_PASSWORD (or MSSQL_SA_PASSWORD) is not set' }
if ($db -notmatch '^[A-Za-z0-9_-]+$') { throw "Invalid DB_NAME: $db" }
if ($File.Contains("'")) { throw 'The file path must not contain quotes' }

$env:SQLCMDPASSWORD = $password
function Invoke-Sql([string]$query) {
    & $sqlcmd -S "tcp:$dbHost,$port" -U $user -C -b -Q $query
    if ($LASTEXITCODE -ne 0) { throw "sqlcmd failed ($LASTEXITCODE)" }
}

try {
    Invoke-Sql "RESTORE VERIFYONLY FROM DISK = N'$File';" | Out-Null

    Write-Host "About to restore $File into database [$db] on $dbHost,$port."
    Write-Host "If [$db] exists it will be REPLACED and all its current data lost."
    if (-not $Yes) {
        $answer = Read-Host "Type the database name ($db) to continue"
        if ($answer -ne $db) { Write-Host 'Cancelled.'; exit 1 }
    }

    Invoke-Sql @"
IF DB_ID(N'$db') IS NOT NULL ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
BEGIN TRY
  RESTORE DATABASE [$db] FROM DISK = N'$File' WITH REPLACE, RECOVERY, STATS = 25;
END TRY
BEGIN CATCH
  IF DB_ID(N'$db') IS NOT NULL ALTER DATABASE [$db] SET MULTI_USER;
  THROW;
END CATCH;
ALTER DATABASE [$db] SET MULTI_USER;
"@
    Write-Host "Restored [$db] from $File"
}
finally {
    Remove-Item Env:SQLCMDPASSWORD -ErrorAction SilentlyContinue
}
