<#
.SYNOPSIS
    Read-only check of the data integrity invariants of calculated data (integ-data-integrity-invariants).

.DESCRIPTION
    Runs every rule of src/Ecr.Infrastructure/Persistence/Sql/integrity/data-integrity-invariants.sql - the SAME file the
    nightly ConsistencyCheckJob runs - and prints, per rule, the number of violations and the first examples.
    Only SELECT statements are executed: the script refuses a rule whose text contains a write or DDL keyword.
    Use after an upgrade, a live window, or whenever numbers are in doubt. Exit code 1 when any rule found a violation.

.PARAMETER Server
    SQL Server instance.

.PARAMETER Database
    Database to check.

.PARAMETER ProjectId
    Only this project (document rules); subject rules are skipped.

.PARAMETER CalcSubjectId
    Only this calculation subject (subject rules); document rules are skipped.

.PARAMETER GraceMinutes
    Input changes newer than this are still being recalculated and are not reported (default 30).

.PARAMETER Limit
    Examples per rule (default 20).

.EXAMPLE
    powershell -File tools\check-data-integrity.ps1 -Server localhost -Database EcrLandUi
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost',
    [Parameter(Mandatory = $true)] [string] $Database,
    [Nullable[int]] $ProjectId = $null,
    [Nullable[int]] $CalcSubjectId = $null,
    [int] $GraceMinutes = 30,
    [int] $Limit = 20,
    [int] $TimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'
$sqlPath = Join-Path $PSScriptRoot '..\src\Ecr.Infrastructure\Persistence\Sql\integrity\data-integrity-invariants.sql'
$text = [System.IO.File]::ReadAllText((Resolve-Path $sqlPath), [System.Text.Encoding]::UTF8)

# Sections: "-- @rule CODE" up to the next marker.
$parts = [regex]::Split($text, '(?m)^-- @rule ([A-Z_]+)\s*$')
$rules = @()
for ($i = 1; $i -lt $parts.Count; $i += 2) {
    $rules += [pscustomobject]@{ Code = $parts[$i]; Sql = $parts[$i + 1] }
}
if ($rules.Count -eq 0) { throw "No '-- @rule' sections in $sqlPath" }

$forbidden = '(?i)\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|DENY|REVOKE)\b'
$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$builder['Data Source'] = $Server
$builder['Initial Catalog'] = $Database
$builder['Integrated Security'] = $true
$builder['ApplicationIntent'] = 'ReadOnly'
$builder['Application Name'] = 'ecr-check-data-integrity'

$connection = New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
$connection.Open()
$violations = 0
try {
    foreach ($rule in $rules) {
        $body = ($rule.Sql -split "`n" | Where-Object { $_ -notmatch '^\s*--' }) -join "`n"
        if ($body -match $forbidden) { throw "Rule $($rule.Code) is not read-only ('$($Matches[1])'); refusing to run it." }

        $command = $connection.CreateCommand()
        $command.CommandTimeout = $TimeoutSeconds
        $command.CommandText = $rule.Sql
        [void]$command.Parameters.Add('@ProjectId', [System.Data.SqlDbType]::Int)
        $command.Parameters['@ProjectId'].Value = if ($null -eq $ProjectId) { [DBNull]::Value } else { $ProjectId }
        [void]$command.Parameters.Add('@CalcSubjectId', [System.Data.SqlDbType]::Int)
        $command.Parameters['@CalcSubjectId'].Value = if ($null -eq $CalcSubjectId) { [DBNull]::Value } else { $CalcSubjectId }
        [void]$command.Parameters.Add('@GraceBefore', [System.Data.SqlDbType]::DateTime2)
        $command.Parameters['@GraceBefore'].Value = [DateTime]::UtcNow.AddMinutes(-$GraceMinutes)
        [void]$command.Parameters.Add('@Limit', [System.Data.SqlDbType]::Int)
        $command.Parameters['@Limit'].Value = $Limit

        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $table = New-Object System.Data.DataTable
        $reader = $command.ExecuteReader()
        try { $table.Load($reader) } finally { $reader.Dispose() }
        $watch.Stop()

        $count = $table.Rows.Count
        $more = if ($count -gt $Limit) { '+' } else { '' }
        $violations += $count
        Write-Host ('{0,-32} {1,5}{2}  ({3} ms)' -f $rule.Code, [Math]::Min($count, $Limit), $more, $watch.ElapsedMilliseconds)
        $table.Rows | Select-Object -First $Limit | ForEach-Object {
            Write-Host ('    entity {0} period {1} document {2} run {3} x{4}: {5}' -f $_.EntityId, $_.PeriodKey, $_.DocumentId, $_.RunId, $_.Cnt, $_.Info)
        }
    }
}
finally {
    $connection.Dispose()
}

if ($violations -gt 0) {
    Write-Host "Violations found: $violations finding(s)." -ForegroundColor Red
    exit 1
}
Write-Host 'All invariants hold.' -ForegroundColor Green
