<#
.SYNOPSIS
    hse400-direct-ref P3 (AC-0, AC-12): parity of documents before / after the converter. SELECT only.
.DESCRIPTION
    Capture: results of the current runs, calculated cells, issues, formula errors, approval rows (status, approved at, reopened at) and
    period reopens, keyed by codes (sheet, table, column, row key, output), never by ids of a version - the same key before and after v25.
    Also (not compared as values): the current run of every document and period (id, finished at) and the state of every period.
    Compare: every period; a period with an approved sheet is named, and any change of the approval rows (a Reopen) is a difference itself.
    Compare also asks whether the recalculation happened: an OPEN period whose current run is the same before and after was not recalculated,
    and that is a failure of its own (exit 3), never "parity". Approved and closed periods are listed as not recomputed by design.
    Exit code of Compare: 0 parity and recalculated, 2 differences, 3 an open period was not recalculated (2 wins when both).
    -Documents: empty = every document of the Land template found on the stand (SELECT).
.EXAMPLE
    .\Parity-DirectRef.ps1 -Mode Capture -Database EcrLandB22Reh -OutDir C:\ecr-wt\dref-run\before
    .\Parity-DirectRef.ps1 -Mode Compare -Before C:\ecr-wt\dref-run\before -After C:\ecr-wt\dref-run\after -OutDir C:\ecr-wt\dref-run
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Capture', 'Compare')][string]$Mode,
    [string]$Server = 'localhost', [string]$Database, [switch]$AllowLive, [string[]]$Documents = @(), [string]$TemplateCode = 'LAND_UI',
    [Parameter(Mandatory)][string]$OutDir, [string]$Before, [string]$After
)
$ErrorActionPreference = 'Stop'
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
. (Join-Path $here 'Hse400DirectRef.Lib.ps1')
$names = 'results', 'cells', 'issues', 'formulaErrors', 'approval', 'reopens'
$extra = 'runs', 'periodStates'   # captured for the recalculation verdict, not compared as values (run ids change by design)

if ($Mode -eq 'Compare') {
    if ([string]::IsNullOrWhiteSpace($Before) -or [string]::IsNullOrWhiteSpace($After)) { throw '-Before and -After are needed.' }
    if ([IO.Path]::GetFullPath($Before).TrimEnd('\', '/') -ieq [IO.Path]::GetFullPath($After).TrimEnd('\', '/')) { throw '-Before and -After are the same folder: comparing a capture with itself proves nothing.' }
    foreach ($d in $Before, $After) { if (-not (Test-Path -LiteralPath $d -PathType Container)) { throw "capture folder '$d' does not exist." } }
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    $read = { param($Dir) $h = @{}; foreach ($n in @($names) + @($extra)) { $p = Join-Path $Dir "$n.csv"; if (Test-Path -LiteralPath $p) { $h[$n] = @(Import-Csv -LiteralPath $p -Encoding UTF8) } }; return $h }
    $bAll = & $read $Before; $aAll = & $read $After
    Assert-DirectRefCaptureComplete -Capture $bAll -Side 'before' -Names (@($names) + @($extra))
    Assert-DirectRefCaptureComplete -Capture $aAll -Side 'after' -Names (@($names) + @($extra))
    $b = @{}; $a = @{}; foreach ($n in $names) { $b[$n] = $bAll[$n]; $a[$n] = $aAll[$n] }
    $diff = @(Compare-DirectRefCapture -Before $b -After $a)
    foreach ($n in $names) { Write-Host ("  {0,-14} before {1,7}  differences {2}" -f $n, @($b[$n]).Count, @($diff | Where-Object { $_.Dataset -eq $n }).Count) }
    $approved = @($b['approval'] | Where-Object { $_.V -like '2|*' } | ForEach-Object { ($_.K -split '\|')[0..1] -join '|' } | Sort-Object -Unique)
    foreach ($x in $approved) { Write-Host "  approved document|period $x : $(@($diff | Where-Object { $_.Key -like "$x|*" }).Count) differences (without Reopen)" }

    $v = Get-DirectRefRecalcVerdict -BeforeRuns $bAll['runs'] -AfterRuns $aAll['runs'] -BeforeApproval $bAll['approval'] -BeforeStates $bAll['periodStates']
    Write-Host ("  recalculation: {0} of {1} open period(s) have a new current run after the conversion" -f @($v.Recomputed).Count, $v.Open)
    if (@($v.ByDesign).Count -gt 0) { Write-Host "  not recomputed by design (approved or closed): $(@($v.ByDesign | Sort-Object) -join ', ')" }
    if ($diff.Count -gt 0) { $diff | Export-Csv -LiteralPath (Join-Path $OutDir 'parity-differences.csv') -NoTypeInformation -Encoding UTF8; Write-Host "DIFFERENCES: $($diff.Count)" }
    if (-not $v.Ok) { Write-Host "FAIL: NOT RECALCULATED - $(@($v.NotRecomputed).Count) open period(s) have the same current run before and after: $(@($v.NotRecomputed | Sort-Object) -join ', '). Wait for the queue, or recalculate them, then capture again; equal numbers here prove nothing." }
    if ($diff.Count -gt 0) { exit 2 }
    if (-not $v.Ok) { exit 3 }
    Write-Host "PARITY: 0 differences, $(@($v.Recomputed).Count) open period(s) recalculated"; exit 0
}

Assert-DirectRefDatabase $Database -AllowLive:$AllowLive
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$con = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$Database;Integrated Security=true;TrustServerCertificate=true;ApplicationIntent=ReadOnly"
$con.Open()
try {
    $ids = @(($Documents -join ',') -split '[,; ]+' | Where-Object { $_ })
    foreach ($i in $ids) { if ($i -notmatch '^\d+$') { throw "document id '$i'" } }
    if ($TemplateCode -notmatch '^[A-Za-z0-9_]+$') { throw "template code '$TemplateCode'" }
    if ($ids.Count -eq 0) {
        # every document of the template (its own template, or the template of the project when the document has none)
        $cmd = $con.CreateCommand(); $cmd.CommandTimeout = 120
        $cmd.CommandText = "SELECT d.Id FROM doc.Document d JOIN doc.Project p ON p.Id = d.ProjectId JOIN cfg.TemplateVersion v ON v.Id = p.TemplateVersionId JOIN cfg.Template x ON x.Id = COALESCE(d.TemplateId, v.TemplateId) WHERE x.Code = N'$TemplateCode' ORDER BY d.Id"
        $rd = $cmd.ExecuteReader(); $found = @(); while ($rd.Read()) { $found += [string]$rd.GetValue(0) }; $rd.Close()
        if ($found.Count -eq 0) { throw "no document of $TemplateCode on this stand: pass -Documents." }
        $ids = $found
    }
    Write-Host "  documents: $($ids -join ', ')"
    $in = $ids -join ','
    $value = "COALESCE(CONVERT(varchar(60), {0}.ValueNumeric), '') + '|' + COALESCE({0}.ValueString, N'') + '|' + COALESCE(CONVERT(varchar(30), {0}.ValueDate, 126), '') + '|' + COALESCE(CONVERT(varchar(20), {0}.ValueRegistryEntryId), '') + '|' + COALESCE(CONVERT(varchar(1), {0}.ValueBool), '') + '|' + COALESCE(CONVERT(varchar(12), {0}.ValueUnitId), '')" -f 'cv'
    $sql = @{
        results = "SELECT CONCAT(r.DocumentId, '|', r.PeriodKey, '|', m.Code, '|', r.OutputCode, '|', r.Kind, '|', r.SourceRowKey, '|', r.SubstanceEntryId, '|', s.Code, '|', t.Code, '|', ti.SheetCopyId, '|', ROW_NUMBER() OVER (PARTITION BY r.DocumentId, r.PeriodKey, m.Code, r.OutputCode, r.Kind, r.SourceRowKey, r.SubstanceEntryId, s.Code, t.Code, ti.SheetCopyId ORDER BY r.Value)) AS K,
            CONCAT(CONVERT(varchar(60), r.Value), '|', r.UnitId) AS V
            FROM calc.CalculationRun ru JOIN calc.CalculationResult r ON r.CalculationRunId = ru.Id JOIN calc.MethodologyVersion v ON v.Id = r.MethodologyVersionId JOIN calc.Methodology m ON m.Id = v.MethodologyId
            LEFT JOIN doc.TableInstance ti ON ti.Id = r.TableInstanceId AND ti.PeriodKey = r.PeriodKey LEFT JOIN cfg.TableDef t ON t.Id = ti.TableDefId LEFT JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
            WHERE ru.Status = N'Current' AND ru.DocumentId IN ($in)"
        cells = "SELECT CONCAT(ti.DocumentId, '|', ti.PeriodKey, '|', s.Code, '|', t.Code, '|', ti.SheetCopyId, '|', r.RowKey, '|', c.Code) AS K, $value AS V
            FROM doc.TableInstance ti JOIN cfg.TableDef t ON t.Id = ti.TableDefId JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
            JOIN doc.TableRow r ON r.TableInstanceId = ti.Id AND r.PeriodKey = ti.PeriodKey AND r.IsDeleted = 0
            JOIN doc.CellValue cv ON cv.TableRowId = r.Id AND cv.PeriodKey = r.PeriodKey AND cv.IsCalculated = 1 AND cv.IsEmpty = 0 JOIN cfg.ColumnDef c ON c.Id = cv.ColumnDefId
            WHERE ti.DocumentId IN ($in)"
        issues = "SELECT CONCAT(i.DocumentId, '|', i.PeriodKey, '|', m.Code, '|', i.Kind, '|', i.ErrorCode, '|', i.StepCode, '|', t.Code, '|', i.SheetCopyId, '|', i.RowKey, '|', ROW_NUMBER() OVER (PARTITION BY i.DocumentId, i.PeriodKey, m.Code, i.Kind, i.ErrorCode, i.StepCode, t.Code, i.SheetCopyId, i.RowKey ORDER BY i.AffectedCount)) AS K, CONVERT(varchar(12), i.AffectedCount) AS V
            FROM calc.CalculationIssue i LEFT JOIN calc.Methodology m ON m.Id = i.MethodologyId LEFT JOIN cfg.TableDef t ON t.Id = i.TableDefId WHERE i.DocumentId IN ($in)"
        formulaErrors = "SELECT CONCAT(e.DocumentId, '|', e.PeriodKey, '|', s.Code, '|', t.Code, '|', e.SheetCopyId, '|', e.RowKey, '|', c.Code, '|', ROW_NUMBER() OVER (PARTITION BY e.DocumentId, e.PeriodKey, s.Code, t.Code, e.SheetCopyId, e.RowKey, c.Code ORDER BY e.ErrorCode)) AS K, CONCAT(e.Kind, '|', e.ErrorCode) AS V FROM calc.FormulaError e LEFT JOIN cfg.TableDef t ON t.Id = e.TableDefId LEFT JOIN cfg.SheetDef s ON s.Id = t.SheetDefId LEFT JOIN cfg.ColumnDef c ON c.Id = e.ColumnDefId WHERE e.DocumentId IN ($in)"
        approval = "SELECT CONCAT(a.DocumentId, '|', a.PeriodKey, '|', s.Code, '|', a.SheetCopyId) AS K, CONCAT(a.Status, '|', CONVERT(varchar(30), a.ApprovedAt, 126), '|', CONVERT(varchar(30), a.SubmittedAt, 126), '|', CONVERT(varchar(30), a.ReopenedAt, 126)) AS V
            FROM wf.ApprovalState a JOIN cfg.SheetDef s ON s.Id = a.SheetDefId WHERE a.DocumentId IN ($in)"
        reopens = "SELECT CONCAT(p.DocumentId, '|', p.PeriodKey, '|', p.Id) AS K, '' AS V FROM doc.DocumentPeriodReopen p WHERE p.DocumentId IN ($in)"
        runs = "SELECT CONCAT(x.DocumentId, '|', x.PeriodKey) AS K, CONCAT(x.RunId, '|', CONVERT(varchar(30), x.Fin, 126)) AS V
            FROM (SELECT ru.DocumentId, r.PeriodKey, MAX(ru.Id) AS RunId, MAX(ru.FinishedAt) AS Fin FROM calc.CalculationRun ru JOIN calc.CalculationResult r ON r.CalculationRunId = ru.Id
                  WHERE ru.Status = N'Current' AND ru.DocumentId IN ($in) GROUP BY ru.DocumentId, r.PeriodKey) x"
        periodStates = "SELECT CONCAT(d.Id, '|', p.PeriodKey) AS K, CONVERT(varchar(4), p.State) AS V FROM doc.Document d JOIN doc.Period p ON p.ProjectId = d.ProjectId WHERE d.Id IN ($in)"
    }
    foreach ($n in @($names) + @($extra)) {
        $cmd = $con.CreateCommand(); $cmd.CommandText = $sql[$n]; $cmd.CommandTimeout = 1800
        $t = New-Object System.Data.DataTable; $t.Load($cmd.ExecuteReader())
        $p = Join-Path $OutDir "$n.csv"
        if ($t.Rows.Count -gt 0) { $t | Sort-Object K | Export-Csv -LiteralPath $p -NoTypeInformation -Encoding UTF8 } else { [IO.File]::WriteAllText($p, "`"K`",`"V`"`r`n") }
        Write-Host ("  {0,-14} {1}" -f $n, $t.Rows.Count)
    }
    $cmd = $con.CreateCommand()
    $cmd.CommandText = "SELECT CONCAT(v.Id, ' ', v.Version, ' status ', v.Status, ': formulas with the composition ', (SELECT COUNT(*) FROM cfg.FormulaDef f JOIN cfg.TableDef t ON t.Id = f.TableDefId JOIN cfg.SheetDef s ON s.Id = t.SheetDefId WHERE s.TemplateVersionId = v.Id AND f.IsDeleted = 0 AND f.Expression LIKE '%LAND[_]HSE400[_]COMPOSITION%'), ', DOCVALUE ', (SELECT COUNT(*) FROM cfg.FormulaDef f JOIN cfg.TableDef t ON t.Id = f.TableDefId JOIN cfg.SheetDef s ON s.Id = t.SheetDefId WHERE s.TemplateVersionId = v.Id AND f.IsDeleted = 0 AND f.Expression LIKE '%DOCVALUE(%')) FROM cfg.TemplateVersion v JOIN cfg.Template x ON x.Id = v.TemplateId AND x.Code = N'$TemplateCode' ORDER BY v.Id"
    $rd = $cmd.ExecuteReader(); while ($rd.Read()) { Write-Host "  $($rd.GetString(0))" }; $rd.Close()
}
finally { $con.Close() }
