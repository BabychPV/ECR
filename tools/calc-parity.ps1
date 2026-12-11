<#
.SYNOPSIS
    integ-calc-pi-2 AC-5: read-only parity of calculation STREAM results (current runs) with the legacy CalcResult_* tables.

.DESCRIPTION
    For each month and each pair "legacy table <- stream codes" it sums every output column the two sides share (e.g.
    EC_NO2_tonn ... EC_C2H6S_tonn) - ECR: calc.CalculationResult of the CURRENT run of the streams for the period (Kind 0,
    without substance split); legacy: SUM(<column>) of the table for the month of <date column> - and prints one line per
    month x table x column: legacy, ECR, absolute and relative difference.

    SELECT only, on both databases. Exit codes: 0 - all within -Tolerance; 1 - a difference above it; 3 - parity cannot run
    (the streams have no current results for a month: sync + run first). It never fakes a side: a month without ECR results
    is reported as "no ECR results", not as zero.

.EXAMPLE
    powershell -File tools\calc-parity.ps1 -Database ECR_NEW -LegacyDatabase ECR -Months 2026-03,2026-04
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string[]] $Months,
    [string] $Server = 'localhost',
    [Parameter(Mandatory)] [string] $Database,
    [string] $LegacyDatabase = 'ECR',
    [double] $Tolerance = 1e-6,
    # legacy table = "date column|stream code;stream code"
    [hashtable] $Pairs = [ordered]@{
        'CalcResult_FlaringsIntermittent_FG' = 'DateTime|FLERT_INT_FG;FLERT_INT_FG_N2'
        'CalcResult_FlaringsIntermittent_SG' = 'DateTime|FLERT_INT_SG'
        'CalcResult_FlaringsContinuous_FG'   = 'DateTime|FLERT_CONT_FG'
        'CalcResult_FlaringsContinuous_SG'   = 'DateTime|FLERT_CONT_SG'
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

$exit = 0
$report = @()
foreach ($month in $Months) {
    $start = [datetime]::ParseExact($month, 'yyyy-MM', [Globalization.CultureInfo]::InvariantCulture)
    $end = $start.AddMonths(1)
    $periodKey = $start.Year * 100 + $start.Month
    foreach ($table in $Pairs.Keys) {
        $dateColumn, $codes = $Pairs[$table].Split('|')
        $codeList = $codes.Split(';')

        # Columns of the legacy table (decimal/float) that are outputs of the streams' methodologies.
        $legacyColumns = (Invoke-Select $LegacyDatabase "SELECT c.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID(@t) AND t.name IN (N'decimal', N'numeric', N'float', N'real')" @{ '@t' = "dbo.$table" }).Rows | ForEach-Object { $_.name }

        $inCodes = ($codeList | ForEach-Object { "N'" + $_.Replace("'", "''") + "'" }) -join ','
        $ecr = Invoke-Select $Database @"
SELECT r.OutputCode, SUM(r.Value) AS Value, COUNT_BIG(*) AS N
  FROM calc.CalculationResult AS r
  JOIN calc.CalculationRun AS cr ON cr.Id = r.CalculationRunId AND cr.Status = N'Current'
  JOIN calc.CalcSubject AS s ON s.Id = cr.CalcSubjectId
 WHERE s.Code IN ($inCodes) AND cr.PeriodKey = @p AND r.PeriodKey = @p AND r.Kind = 0 AND r.SubstanceEntryId IS NULL
 GROUP BY r.OutputCode
"@ @{ '@p' = $periodKey }
        if ($ecr.Rows.Count -eq 0) {
            $report += [pscustomobject]@{ Month = $month; Table = $table; Column = '*'; Legacy = $null; Ecr = $null; Diff = $null; Rel = $null; Note = 'no ECR results (sync + run the streams first)' }
            if ($exit -eq 0) { $exit = 3 }
            continue
        }

        $ecrByCode = @{}
        foreach ($row in $ecr.Rows) { $ecrByCode[$row.OutputCode] = [decimal]$row.Value }
        $shared = $legacyColumns | Where-Object { $ecrByCode.ContainsKey($_) }
        if (-not $shared) { continue }
        $sums = ($shared | ForEach-Object { "SUM(CAST([$_] AS decimal(38,12))) AS [$_]" }) -join ', '
        $legacy = (Invoke-Select $LegacyDatabase "SELECT $sums FROM dbo.[$table] WHERE [$dateColumn] >= @s AND [$dateColumn] < @e" @{ '@s' = $start; '@e' = $end }).Rows[0]
        foreach ($col in $shared) {
            $l = if ($legacy[$col] -is [DBNull]) { [decimal]0 } else { [decimal]$legacy[$col] }
            $e = $ecrByCode[$col]
            $d = $e - $l
            $rel = if ($l -ne 0) { [double]([math]::Abs($d) / [math]::Abs($l)) } elseif ($e -ne 0) { 1.0 } else { 0.0 }
            if ($rel -gt $Tolerance) { $exit = 1 }
            $report += [pscustomobject]@{ Month = $month; Table = $table; Column = $col; Legacy = $l; Ecr = $e; Diff = $d; Rel = $rel; Note = '' }
        }
    }
}

$report | Format-Table -AutoSize | Out-String -Width 260 | Write-Host
switch ($exit) {
    0 { Write-Host "calc-parity: GREEN (tolerance $Tolerance)." -ForegroundColor Green }
    1 { Write-Host "calc-parity: RED - differences above $Tolerance." -ForegroundColor Red }
    3 { Write-Host 'calc-parity: CANNOT RUN for some months - no current stream results.' -ForegroundColor Yellow }
}
exit $exit
