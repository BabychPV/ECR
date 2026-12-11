<#
.SYNOPSIS
    integ-calc-pi-2 AC-5: read-only parity GATE of calculation STREAM results (current runs) with the legacy CalcResult_*.

.DESCRIPTION
    For each month and each pair "legacy table <- stream codes" (5 FLERT_* and TOX by default):
      * rows   - the legacy rows of the month (by the pair's Date column) and the ECR rows (distinct SourceRowKey of the
                 CURRENT run of the streams for the period) are matched BY EVENT KEY (legacy Key expression = ECR RowKey,
                 case- and blank-insensitive); the counts must be equal and every key must be on both sides;
      * values - for every output column the two sides share, each matched row must agree within -Tolerance (relative,
                 default 0.001 = 0.1 %; |a-b| <= tol * max(|a|,|b|), both ~0 agree), and so must the column sum.
    One line per month x table x column: rows legacy/ECR, keys only on one side, rows over tolerance, max row difference,
    sums and their relative difference.

    SELECT only, on both databases (ApplicationIntent=ReadOnly). It never fakes a side: a pair without current ECR results
    is "cannot run", not zero.

    Exit codes (the gate): 0 - GREEN (every pair: equal row counts, same keys, all rows and sums within tolerance);
    1 - RED (any count/key/value/sum difference); 3 - CANNOT RUN (nothing red, but some pair has no current ECR results:
    sync + run the streams first); 4 - configuration error (legacy table or shared column missing).

    -Totals (fx-shadow-stream-binding; human decision 11.12): monthly totals/content instead of event keys - for a source
    whose event IDs can never match the legacy ones (PI database3 is a different AF database: other event-frame GUIDs).
    Per month x table x column: rows legacy/ECR (count, no key matching) and the column sums; GREEN when the counts are
    equal and every sum is within -Tolerance. Event-key parity stays the default (production AF).

.EXAMPLE
    powershell -File tools\calc-parity.ps1 -Database ECR_NEW -LegacyDatabase ECR -Months 2026-03,2026-04
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string[]] $Months,
    [string] $Server = 'localhost',
    [Parameter(Mandatory)] [string] $Database,
    [string] $LegacyDatabase = 'ECR',
    [double] $Tolerance = 0.001,
    [switch] $Totals,
    # legacy table -> Date column, Key (SQL over the legacy row = ECR RowKey of the stream), Streams (codes).
    # ECR RowKey = the stream key columns joined by ';' (CalcSubjectStreamDto.KeyColumns).
    [System.Collections.IDictionary] $Pairs = [ordered]@{
        'CalcResult_FlaringsIntermittent_FG' = @{ Date = 'DateTime'; Key = 'CONVERT(nvarchar(64), EFID)'; Streams = 'FLERT_INT_FG;FLERT_INT_FG_N2' }
        'CalcResult_FlaringsIntermittent_SG' = @{ Date = 'DateTime'; Key = 'CONVERT(nvarchar(64), EFID)'; Streams = 'FLERT_INT_SG' }
        'CalcResult_FlaringsContinuous_FG'   = @{ Date = 'DateTime'; Key = "CONCAT(CONVERT(nvarchar(64), EFID), N';', DataForJoin)"; Streams = 'FLERT_CONT_FG' }
        'CalcResult_FlaringsContinuous_SG'   = @{ Date = 'DateTime'; Key = "CONCAT(CONVERT(nvarchar(64), EFID), N';', DataForJoin)"; Streams = 'FLERT_CONT_SG' }
        'CalcResult_FlaringThermaloxidizer'  = @{ Date = 'Date'; Key = "CONCAT(CONVERT(nvarchar(64), EFID), N';', Train, N';', CONVERT(nvarchar(10), [Date], 23))"; Streams = 'TOX_HSE372' }
    }
)

$ErrorActionPreference = 'Stop'

function Invoke-Select([string] $db, [string] $sql, [hashtable] $parameters) {
    $c = New-Object System.Data.SqlClient.SqlConnection("Server=$Server;Database=$db;Integrated Security=true;TrustServerCertificate=true;ApplicationIntent=ReadOnly")
    $c.Open()
    try {
        $cmd = $c.CreateCommand()
        $cmd.CommandText = $sql
        $cmd.CommandTimeout = 600
        foreach ($k in $parameters.Keys) { [void]$cmd.Parameters.AddWithValue($k, $parameters[$k]) }
        $t = New-Object System.Data.DataTable
        $t.Load($cmd.ExecuteReader())
        return , $t
    }
    finally { $c.Close() }
}

function Get-Key([object] $v) { if ($v -is [DBNull] -or $null -eq $v) { '' } else { ([string]$v).Trim().ToUpperInvariant() } }

function Get-Rel([decimal] $a, [decimal] $b) {
    $m = [math]::Max([math]::Abs([double]$a), [math]::Abs([double]$b))
    if ($m -lt 1e-12) { return 0.0 }
    return [math]::Abs([double]($a - $b)) / $m
}

$red = $false; $cannot = $false; $config = $false
$report = @()
foreach ($month in $Months) {
    $start = [datetime]::ParseExact($month, 'yyyy-MM', [Globalization.CultureInfo]::InvariantCulture)
    $end = $start.AddMonths(1)
    $periodKey = $start.Year * 100 + $start.Month
    foreach ($table in $Pairs.Keys) {
        $pair = $Pairs[$table]

        $legacyColumns = @((Invoke-Select $LegacyDatabase "SELECT c.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID(@t) AND t.name IN (N'decimal', N'numeric', N'float', N'real')" @{ '@t' = "dbo.$table" }).Rows | ForEach-Object { $_.name })
        if ($legacyColumns.Count -eq 0) {
            $report += [pscustomobject]@{ Month = $month; Table = $table; Column = '*'; Note = "legacy table dbo.$table not found or has no numeric columns" }
            $config = $true
            continue
        }

        $inCodes = ($pair.Streams.Split(';') | ForEach-Object { "N'" + $_.Replace("'", "''") + "'" }) -join ','
        $ecr = Invoke-Select $Database @"
SELECT r.SourceRowKey, r.OutputCode, SUM(r.Value) AS Value
  FROM calc.CalculationResult AS r
  JOIN calc.CalculationRun AS cr ON cr.Id = r.CalculationRunId AND cr.Status = N'Current'
  JOIN calc.CalcSubject AS s ON s.Id = cr.CalcSubjectId
 WHERE s.Code IN ($inCodes) AND cr.PeriodKey = @p AND r.PeriodKey = @p AND r.Kind = 0 AND r.SubstanceEntryId IS NULL
 GROUP BY r.SourceRowKey, r.OutputCode
"@ @{ '@p' = $periodKey }
        if ($ecr.Rows.Count -eq 0) {
            $report += [pscustomobject]@{ Month = $month; Table = $table; Column = '*'; Note = 'cannot run: no current ECR results (sync + run the streams first)' }
            $cannot = $true
            continue
        }

        $ecrRows = @{}
        foreach ($row in $ecr.Rows) {
            $k = Get-Key $row.SourceRowKey
            if (-not $ecrRows.ContainsKey($k)) { $ecrRows[$k] = @{} }
            $ecrRows[$k][[string]$row.OutputCode] = [decimal]$row.Value
        }
        $codes = @{}
        foreach ($r in $ecrRows.Values) { foreach ($c in $r.Keys) { $codes[$c] = $true } }
        $shared = @($legacyColumns | Where-Object { $codes.ContainsKey($_) })
        if ($shared.Count -eq 0) {
            $report += [pscustomobject]@{ Month = $month; Table = $table; Column = '*'; Note = 'no output column shared with the legacy table' }
            $config = $true
            continue
        }

        $sums = ($shared | ForEach-Object { "SUM(CAST([$_] AS decimal(38,12))) AS [$_]" }) -join ', '
        if ($Totals) {
            $tot = (Invoke-Select $LegacyDatabase "SELECT COUNT(DISTINCT $($pair.Key)) AS [__rows], $sums FROM dbo.[$table] WHERE [$($pair.Date)] >= @s AND [$($pair.Date)] < @e" @{ '@s' = $start; '@e' = $end }).Rows[0]
            $countsOk = [int]$tot.__rows -eq $ecrRows.Count
            if (-not $countsOk) { $red = $true }
            foreach ($col in $shared) {
                $sumL = if ($tot[$col] -is [DBNull]) { [decimal]0 } else { [decimal]$tot[$col] }
                $sumE = [decimal]0
                foreach ($k in $ecrRows.Keys) { if ($ecrRows[$k].ContainsKey($col)) { $sumE += $ecrRows[$k][$col] } }
                $sumRel = Get-Rel $sumL $sumE
                if ($sumRel -gt $Tolerance) { $red = $true }
                $report += [pscustomobject]@{
                    Month = $month; Table = $table; Column = $col; RowsLegacy = [int]$tot.__rows; RowsEcr = $ecrRows.Count
                    SumLegacy = $sumL; SumEcr = $sumE; SumRel = [math]::Round($sumRel, 6)
                    Note = if (-not $countsOk) { 'totals: row counts differ' } elseif ($sumRel -gt $Tolerance) { 'totals: sums differ' } else { 'ok' }
                }
            }
            continue
        }

        $legacy = Invoke-Select $LegacyDatabase "SELECT $($pair.Key) AS [__key], $sums FROM dbo.[$table] WHERE [$($pair.Date)] >= @s AND [$($pair.Date)] < @e GROUP BY $($pair.Key)" @{ '@s' = $start; '@e' = $end }
        $legacyRows = @{}
        foreach ($row in $legacy.Rows) { $legacyRows[(Get-Key $row.__key)] = $row }

        $onlyLegacy = @($legacyRows.Keys | Where-Object { -not $ecrRows.ContainsKey($_) }).Count
        $onlyEcr = @($ecrRows.Keys | Where-Object { -not $legacyRows.ContainsKey($_) }).Count
        $countsOk = ($legacyRows.Count -eq $ecrRows.Count) -and $onlyLegacy -eq 0 -and $onlyEcr -eq 0
        if (-not $countsOk) { $red = $true }

        foreach ($col in $shared) {
            $over = 0; $maxRel = 0.0; $sumL = [decimal]0; $sumE = [decimal]0
            foreach ($k in $legacyRows.Keys) {
                $l = if ($legacyRows[$k][$col] -is [DBNull]) { [decimal]0 } else { [decimal]$legacyRows[$k][$col] }
                $sumL += $l
                if ($ecrRows.ContainsKey($k)) {
                    $e = if ($ecrRows[$k].ContainsKey($col)) { $ecrRows[$k][$col] } else { [decimal]0 }
                    $rel = Get-Rel $l $e
                    if ($rel -gt $Tolerance) { $over++ }
                    if ($rel -gt $maxRel) { $maxRel = $rel }
                }
            }
            foreach ($k in $ecrRows.Keys) { if ($ecrRows[$k].ContainsKey($col)) { $sumE += $ecrRows[$k][$col] } }
            $sumRel = Get-Rel $sumL $sumE
            if ($over -gt 0 -or $sumRel -gt $Tolerance) { $red = $true }
            $report += [pscustomobject]@{
                Month = $month; Table = $table; Column = $col; RowsLegacy = $legacyRows.Count; RowsEcr = $ecrRows.Count
                OnlyLegacy = $onlyLegacy; OnlyEcr = $onlyEcr; RowsOver = $over; MaxRowRel = [math]::Round($maxRel, 6)
                SumLegacy = $sumL; SumEcr = $sumE; SumRel = [math]::Round($sumRel, 6)
                Note = if (-not $countsOk) { 'row counts/keys differ' } elseif ($over -gt 0 -or $sumRel -gt $Tolerance) { 'values differ' } else { 'ok' }
            }
        }
    }
}

$report | Select-Object Month, Table, Column, Note, RowsLegacy, RowsEcr, OnlyLegacy, OnlyEcr, RowsOver, MaxRowRel, SumLegacy, SumEcr, SumRel |
    Format-Table -AutoSize | Out-String -Width 320 | Write-Host

$exit = if ($red) { 1 } elseif ($config) { 4 } elseif ($cannot) { 3 } else { 0 }
switch ($exit) {
    0 { Write-Host "calc-parity: GREEN (tolerance $Tolerance relative, $(if ($Totals) { 'monthly totals: equal row counts and sums' } else { 'per row and sum, equal keys' }))." -ForegroundColor Green }
    1 { Write-Host "calc-parity: RED - row counts/keys or values differ (tolerance $Tolerance)." -ForegroundColor Red }
    3 { Write-Host 'calc-parity: CANNOT RUN - no current stream results for some pairs (sync + run first); not a pass.' -ForegroundColor Yellow }
    4 { Write-Host 'calc-parity: CONFIGURATION ERROR - legacy table/columns missing (see Note).' -ForegroundColor Red }
}
exit $exit
