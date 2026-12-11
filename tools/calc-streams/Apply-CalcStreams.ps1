<#
.SYNOPSIS
    Applies a calculation stream catalog (JSON) to an ECR database, idempotently by stream code (integ-calc-pi-2 AC-S).

.DESCRIPTION
    Runs tools/calc-streams/apply-streams.sql with the catalog as the @Catalog parameter: inserts new streams, turns an
    existing subject with the same code (e.g. the old FLERT_* subjects) into a stream without touching its SourceQuery,
    replaces slots / methodology rules / permit rules / view columns, keeps project links, regenerates rpt.cs_<Code>.
    A second run with the same catalog reports Unchanged. A stream whose data source, source entity or methodology is
    missing is Skipped with the reason; the rest still apply.

    Query overrides ("query" in the catalog) are deployment configuration, not database rows: the script prints them as a
    "Secrets" appsettings fragment (key PiSqlClient:<data source>:Sql:CalcSubject:<code>, the key the stream sync reads)
    and, with -SettingsOut, writes that fragment to a file for the administrator to merge into appsettings.Production.json.

    The real catalog (customer views, locations, permit flags) lives outside git; tools/calc-streams/example/streams.json
    is a fictional example of the format.

.EXAMPLE
    powershell -File tools\calc-streams\Apply-CalcStreams.ps1 -Catalog D:\ecr-config\streams.json -Server localhost -Database ECR
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Catalog,
    [string] $Server = 'localhost',
    [Parameter(Mandatory)] [string] $Database,
    [string] $SettingsOut,
    [switch] $WhatIfOnly
)

$ErrorActionPreference = 'Stop'
$catalogText = [IO.File]::ReadAllText((Resolve-Path $Catalog).Path)
$parsed = $catalogText | ConvertFrom-Json
if (-not $parsed.streams) { throw "Catalog $Catalog has no 'streams' array." }

# Query overrides -> appsettings fragment (Secrets section; ConfigurationSecretProvider + PiSqlClientDataSource.ScopedKey).
$secrets = [ordered]@{}
foreach ($s in $parsed.streams) {
    if ($s.query) { $secrets["PiSqlClient:$($s.dataSource):Sql:CalcSubject:$($s.code)"] = [string]$s.query }
}
if ($secrets.Count -gt 0) {
    $fragment = [ordered]@{ Secrets = $secrets } | ConvertTo-Json -Depth 4
    Write-Host "Query overrides ($($secrets.Count)) - merge into appsettings.Production.json:" -ForegroundColor Cyan
    foreach ($k in $secrets.Keys) { Write-Host "  Secrets:$k" }
    if ($SettingsOut) {
        [IO.File]::WriteAllText($SettingsOut, $fragment, [Text.UTF8Encoding]::new($false))
        Write-Host "  written: $SettingsOut"
    }
}

if ($WhatIfOnly) { Write-Host 'WhatIfOnly: database not touched.'; return }

$script = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'apply-streams.sql'))
$connection = New-Object System.Data.SqlClient.SqlConnection("Server=$Server;Database=$Database;Integrated Security=true;TrustServerCertificate=true")
$connection.Open()
try {
    $command = $connection.CreateCommand()
    $command.CommandText = $script
    $command.CommandTimeout = 300
    $p = $command.Parameters.Add('@Catalog', [System.Data.SqlDbType]::NVarChar, -1)
    $p.Value = $catalogText
    $reader = $command.ExecuteReader()
    $rows = @()
    while ($reader.Read()) {
        $rows += [pscustomobject]@{
            Code = $reader.GetString(0)
            Id = if ($reader.IsDBNull(1)) { $null } else { $reader.GetInt32(1) }
            Action = $reader.GetString(2)
            Message = if ($reader.IsDBNull(3)) { '' } else { $reader.GetString(3) }
        }
    }
    $reader.Close()
}
finally {
    $connection.Close()
}

$rows | Format-Table -AutoSize | Out-String -Width 240 | Write-Host
if ($rows | Where-Object Action -eq 'Skipped') {
    Write-Host 'Some streams were skipped - see Message (create the data source / entity / methodology, then re-run).' -ForegroundColor Yellow
    exit 2
}
