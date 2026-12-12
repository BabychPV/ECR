<#
.SYNOPSIS
    Applies a calculation stream catalog (JSON) to an ECR database, idempotently by stream code (integ-calc-pi-2 AC-S).

.DESCRIPTION
    Runs tools/calc-streams/apply-streams.sql with the catalog as @Catalog and the mode as @Mode: inserts new streams,
    replaces slots / methodology rules / permit rules / view columns, stores the stream query ("query" -> SourceQuery of the
    stream, editable on the External calculations screen; a Secrets key Sql:CalcSubject:<code> stays only an override),
    links the stream to the catalog's projects ("projects"; absent key = links untouched), regenerates rpt.cs_<Code>.
    A second run with the same catalog reports Unchanged. A stream whose data source, source entity, methodology or project
    is missing is Skipped with the reason; the rest still apply.

    -Mode Shadow (default): an existing subject with the same code that is NOT a stream (an old per-run-query subject, like
    the live FLERT_* 11-15) is left untouched; the stream is written as a shadow subject <code>_PI and calculated from PI in
    parallel, for the parity check (tools/calc-parity.ps1, DESIGN section 8).
    -Mode Switch: a separate step, only after green parity. The stream is written under its own code (the old subject becomes
    the stream) and the shadow <code>_PI is deactivated.

    The real catalog (customer views, locations, permit flags) lives outside git; tools/calc-streams/example/streams.json
    is a fictional example of the format.

.EXAMPLE
    powershell -File tools\calc-streams\Apply-CalcStreams.ps1 -Catalog D:\ecr-config\streams.json -Server localhost -Database ECR
.EXAMPLE
    powershell -File tools\calc-streams\Apply-CalcStreams.ps1 -Catalog D:\ecr-config\streams.json -Database ECR -Mode Switch
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Catalog,
    [string] $Server = 'localhost',
    [Parameter(Mandatory)] [string] $Database,
    [ValidateSet('Shadow', 'Switch')] [string] $Mode = 'Shadow',
    [switch] $WhatIfOnly
)

$ErrorActionPreference = 'Stop'
$catalogText = [IO.File]::ReadAllText((Resolve-Path $Catalog).Path)
$parsed = $catalogText | ConvertFrom-Json
if (-not $parsed.streams) { throw "Catalog $Catalog has no 'streams' array." }

Write-Host "Mode: $Mode; streams in the catalog: $(@($parsed.streams).Count)" -ForegroundColor Cyan
foreach ($s in $parsed.streams) {
    $projects = if ($null -ne $s.projects) { (@($s.projects) | ForEach-Object { $_.code }) -join ',' } else { '(links untouched)' }
    $query = if ($s.query) { 'own query' } else { 'default view query' }
    Write-Host ("  {0}: {1}/{2}, {3}, projects: {4}" -f $s.code, $s.dataSource, $s.sourceEntity, $query, $projects)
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
    $m = $command.Parameters.Add('@Mode', [System.Data.SqlDbType]::NVarChar, 16)
    $m.Value = $Mode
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
