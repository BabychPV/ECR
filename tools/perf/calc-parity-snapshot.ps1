# A/A parity harness for the calculation speed-up (DESIGN-calc-speedup.md, P0): a NORMALISED snapshot of everything a
# recalculation leaves behind for the given documents on a COPY database. Two snapshots are compared line by line
# (calc-parity-compare.ps1); "0 differences" for old-vs-old (A/A) proves the snapshot is stable, then old-vs-new proves parity.
#
# What is captured (per document, current runs only — ids, timestamps and durations are not part of the snapshot):
#   RUN      calc.CalculationRun: Status, null-ness of RegistryAsOfUtc / InputsAsOfUtc / watermarks, ErrorMessage,
#            SourceStateJson, ModulesProfileJson canonicalised (arrays sorted, "ms" dropped — ConcurrentBag order).
#   RESULT   calc.CalculationResult of current runs (carried-over results included: they are rows of the current run).
#   ISSUE    calc.CalculationIssue of current runs (DetectedAt dropped).
#   STEP     calc.CalculationStep count + checksum of current runs; INPUT calc.CalculationInput count + checksum.
#   RPTCELLS rpt.v_DocumentCells (the cell source of every rpt.v_<table> view; B79 mark included) rows + checksum.
#   RPTCALC  rpt.v_CalculationResult / rpt.v_CalculationIssue for the documents (run ids / finish time dropped).
# Jobs enqueued and aud.CellChange delta are written by calc-parity-run.ps1 (they need a "before" marker).
#
# ⛔ Copies only (EcrLand*Reh*). Read-only: SELECTs only.
param(
    [Parameter(Mandatory)][string]$Out,
    [string]$Database = 'EcrLandB22Reh',
    [long[]]$Documents = @(93, 96, 98, 100),
    [long[]]$RptDocuments = @(96, 98, 100))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'calc-sql.ps1')
Assert-CopyDatabase $Database
$docs = ($Documents | ForEach-Object { [string]$_ }) -join ','
$rptDocs = ($RptDocuments | ForEach-Object { [string]$_ }) -join ','
$lines = New-Object System.Collections.Generic.List[string]

function Add-Rows([string]$prefix, [string]$query) {
    $rows = Invoke-CopyQuery -Database $Database -Query $query
    $buffer = New-Object System.Collections.Generic.List[string]
    foreach ($row in $rows) { $buffer.Add($prefix + '|' + (($row | ForEach-Object { Format-CopyValue $_ }) -join '|')) }
    $buffer.Sort([StringComparer]::Ordinal)
    $lines.AddRange($buffer)
}

function ConvertTo-CanonicalJson($node) {
    if ($null -eq $node) { return 'null' }
    if ($node -is [System.Management.Automation.PSCustomObject]) {
        $parts = foreach ($p in ($node.PSObject.Properties | Sort-Object Name)) {
            if ($p.Name -eq 'ms') { continue }
            '"' + $p.Name + '":' + (ConvertTo-CanonicalJson $p.Value)
        }
        return '{' + ($parts -join ',') + '}'
    }
    if ($node -is [System.Array] -or $node -is [System.Collections.IList]) {
        $items = @($node | ForEach-Object { ConvertTo-CanonicalJson $_ })
        [Array]::Sort($items, [StringComparer]::Ordinal)
        return '[' + ($items -join ',') + ']'
    }
    if ($node -is [string]) { return '"' + $node + '"' }
    if ($node -is [bool]) { return $node.ToString().ToLowerInvariant() }
    return (Format-CopyValue $node)
}

$current = "SELECT r.Id FROM calc.CalculationRun r WHERE r.Status = 'Current' AND r.DocumentId IN ($docs)"

$runs = Invoke-CopyQuery -Database $Database -Query @"
SELECT r.DocumentId, r.PeriodKey, r.Status,
       IIF(r.RegistryAsOfUtc IS NULL, 'null', 'set'), IIF(r.InputsAsOfUtc IS NULL, 'null', 'set'),
       IIF(r.CellChangeWatermark IS NULL, 'null', 'set'), IIF(r.InputsCellChangeWatermark IS NULL, 'null', 'set'),
       r.ErrorMessage, r.SourceStateJson, r.ModulesProfileJson
FROM calc.CalculationRun r WHERE r.Id IN ($current)
"@
$runLines = New-Object System.Collections.Generic.List[string]
foreach ($row in $runs) {
    $profile = if ($row[9] -is [DBNull]) { '<null>' } else { ConvertTo-CanonicalJson ($row[9] | ConvertFrom-Json) }
    $head = ($row[0..8] | ForEach-Object { Format-CopyValue $_ }) -join '|'
    $runLines.Add("RUN|$head|$profile")
}
$runLines.Sort([StringComparer]::Ordinal)
$lines.AddRange($runLines)
$lines.Add("RUNCOUNT|" + $runs.Count)

Add-Rows 'RESULT' @"
SELECT x.DocumentId, x.PeriodKey, x.MethodologyVersionId, x.TableInstanceId, x.SourceRowKey, x.OutputCode,
       x.SubstanceEntryId, x.Value, x.UnitId, x.Kind
FROM calc.CalculationResult x WHERE x.CalculationRunId IN ($current)
"@

Add-Rows 'ISSUE' @"
SELECT i.DocumentId, i.PeriodKey, i.TableDefId, i.SheetCopyId, i.RowKey, i.RowNumber, i.Kind, i.MethodologyId,
       i.AffectedCount, i.ErrorCode, i.StepCode
FROM calc.CalculationIssue i WHERE i.CalculationRunId IN ($current)
"@

Add-Rows 'STEP' @"
SELECT r.DocumentId, r.PeriodKey, COUNT(s.Id),
       ISNULL(CHECKSUM_AGG(BINARY_CHECKSUM(s.StepOrder, s.StepCode, s.Expression, s.Value, s.TraceJson, s.MaskedZero,
                                          s.SourceRowKey, s.SubstanceEntryId, s.TableInstanceId)), 0)
FROM calc.CalculationRun r LEFT JOIN calc.CalculationStep s ON s.CalculationRunId = r.Id
WHERE r.Id IN ($current) GROUP BY r.DocumentId, r.PeriodKey
"@

Add-Rows 'INPUT' @"
SELECT r.DocumentId, r.PeriodKey, COUNT(s.Id),
       ISNULL(CHECKSUM_AGG(BINARY_CHECKSUM(s.SourceRowKey, s.ArgumentCode, s.Value, s.ValueString, s.UnitId, s.TableInstanceId)), 0)
FROM calc.CalculationRun r LEFT JOIN calc.CalculationInput s ON s.CalculationRunId = r.Id
WHERE r.Id IN ($current) GROUP BY r.DocumentId, r.PeriodKey
"@

Add-Rows 'RPTCALC-R' @"
SELECT v.DocumentId, v.PeriodKey, v.MethodologyId, v.MethodologyVersionId, v.OutputCode, v.SourceRowKey,
       v.SubstanceEntryId, v.Value, v.UnitId, v.Kind
FROM rpt.v_CalculationResult v WHERE v.DocumentId IN ($docs)
"@

# rpt.v_DocumentCells — the cell source of the generated rpt.v_<table> views (input + calculated cells, sheet status and
# the B79 mark _RecalculatedAfterSubmission); per document × period: rows + checksum. rpt.v_CalculationIssue likewise.
Add-Rows 'RPTCELLS' @"
SELECT v.DocumentId, v.PeriodKey, COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*))
FROM rpt.v_DocumentCells v WHERE v.DocumentId IN ($rptDocs) GROUP BY v.DocumentId, v.PeriodKey
"@
Add-Rows 'RPTMARK' @"
SELECT v.DocumentId, v.PeriodKey, v.SheetCode, v.SheetCopyOrdinal, v.Status, v._RecalculatedAfterSubmission, COUNT(*)
FROM rpt.v_DocumentCells v WHERE v.DocumentId IN ($rptDocs)
GROUP BY v.DocumentId, v.PeriodKey, v.SheetCode, v.SheetCopyOrdinal, v.Status, v._RecalculatedAfterSubmission
"@
Add-Rows 'RPTCALC-I' @"
SELECT v.DocumentId, v.PeriodKey, v.TableCode, v.SheetCopyId, v.RowKey, v.RowNumber, v.Kind, v.MethodologyId,
       v.ErrorCode, v.StepCode, v.AffectedCount
FROM rpt.v_CalculationIssue v WHERE v.DocumentId IN ($docs)
"@
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
[IO.File]::WriteAllLines($Out, $lines, (New-Object Text.UTF8Encoding $false))
"snapshot: $($lines.Count) lines -> $Out"
