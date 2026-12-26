<#
.SYNOPSIS
    Makes a restored database COPY harmless: nothing in it can send a message to a person or read a real source any more.

.DESCRIPTION
    A copy brings the settings of its original along: an application started on it sends mail and collects data like the
    original. Run this after every restore, before the first start of an application. It can be run again at any time.

    Switched off: mail settings, notification channels, collection schedules, data sources, alert flags of the accounts.
    Nothing is deleted; no document, no value and no right changes.

    -Check changes nothing: it ends quietly when everything is off, and refuses with the names and numbers when something is on.
    Not covered: a mail server in the configuration of the process (Smtp:Host). Start the application of a copy with
    ECR_Smtp__Host set to one space, as tools/perf/user-load.ps1 does.

    Refused: the protected databases, and any name that does not look like a copy (-CopyPattern, a regular expression).

.EXAMPLE
    pwsh -File tools/copy-harmless.ps1 -Database EcrScratch_example

.EXAMPLE
    pwsh -File tools/copy-harmless.ps1 -Database EcrScratch_example -Check
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost',
    [Parameter(Mandatory)] [string] $Database,
    [string] $CopyPattern = '^(EcrScratch|EcrReh|EcrE2E|EcrSmoke|EcrTest)',
    [string] $SqlLogin,   # SQL sign-in instead of the Windows account; its password comes only from ECR_SQL_PASSWORD
    [switch] $Check
)

$ErrorActionPreference = 'Stop'

# What reaches the outside world, and the switch that stops it.
$switches = [ordered]@{
    'sys_ecr.SmtpSettings'        = 'IsEnabled'
    'sys_ecr.NotificationChannel' = 'IsEnabled'
    'ext.CollectionSchedule'      = 'IsEnabled'
    'ext.DataSource'              = 'IsActive'
    'sec.[User]'                  = 'ReceivesAlerts'
}

function Assert-Copy([string] $database, [string] $pattern) {
    if (@('ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd', 'PIFD') -contains $database.Trim()) { throw "Refused: $database is a protected database, not a copy." }
    if ($database -notmatch $pattern) { throw "Refused: the name $database does not look like a copy ($pattern). If it is one, pass -CopyPattern." }
}

function Get-CountSql($switches) {
    (@($switches.Keys) | ForEach-Object { "SELECT N'$_' AS What, COUNT(*) AS Number FROM $_ WHERE $($switches[$_]) = 1" }) -join ' UNION ALL '
}

function Get-OffSql($switches) {
    $updates = (@($switches.Keys) | ForEach-Object { "UPDATE $_ SET $($switches[$_]) = 0 WHERE $($switches[$_]) = 1;" }) -join "`n"
    # The name is compared inside the database too: nothing is written anywhere else.
    "SET XACT_ABORT ON; IF DB_NAME() <> @database THROW 50000, 'another database', 1; BEGIN TRANSACTION;`n$updates`nCOMMIT;"
}

# Names what is still on; an answer that is not complete is a refusal too.
function Assert-Off($rows, [int] $expected, [string] $database) {
    if (@($rows).Count -ne $expected) { throw "Refused: the switches of $database could not be read completely." }
    $on = @($rows | Where-Object { [int]$_.Number -gt 0 })
    if ($on.Count -eq 0) { return }
    $names = ($on | ForEach-Object { "$($_.What) ($($_.Number))" }) -join ', '
    throw "Refused: $database can still reach real sources or people: $names. Switch them off with tools/copy-harmless.ps1 -Database $database and start again."
}

Assert-Copy $Database $CopyPattern
if ($SqlLogin -and -not $env:ECR_SQL_PASSWORD) { throw 'Refused: -SqlLogin needs the password in the environment variable ECR_SQL_PASSWORD.' }
$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$builder['Server'] = $Server; $builder['Database'] = $Database; $builder['TrustServerCertificate'] = $true; $builder['Application Name'] = 'copy-harmless'
if ($SqlLogin) { $builder['User ID'] = $SqlLogin; $builder['Password'] = $env:ECR_SQL_PASSWORD } else { $builder['Integrated Security'] = $true }

$connection = New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
try {
    $connection.Open()
    $read = {
        $command = $connection.CreateCommand(); $command.CommandText = Get-CountSql $switches
        $table = New-Object System.Data.DataTable; $table.Load($command.ExecuteReader())
        foreach ($row in $table.Rows) { [pscustomobject]@{ What = $row.What; Number = $row.Number } }
    }
    if (-not $Check) {
        foreach ($row in @(& $read)) { "$Database $($row.What): $($row.Number) switched off" }
        $command = $connection.CreateCommand(); $command.CommandText = Get-OffSql $switches
        [void]$command.Parameters.AddWithValue('@database', $Database); [void]$command.ExecuteNonQuery()
    }
    Assert-Off @(& $read) $switches.Count $Database
}
finally { $connection.Dispose() }
