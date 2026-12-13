<#
.SYNOPSIS
    integ-ms-builders-script-2 (P-1124-1, людина 13.12 варіант A; 24.11 «методології без втрат»): відтворюваний доказ, що
    тексти docs/delivery/reference-data/land-template/script-live (C08..C12, 34 методології поза пакетом AF) — це рівно live
    і що вони рахують те саме, що старий рушій формул, на кожному місяці M01..M12. Звіт -> parity-report.json (лише лічильники).
.DESCRIPTION
    На ЧЕРНЕТКОВІЙ копії live (відновлений бекап EcrLandUi), на методологію маніфесту:
      1. Тотожність: SHA-256 тексту = маніфест = ScriptHash чинної опублікованої версії копії (live.versionId маніфесту).
      2. Оракул: на час прогону Engine = 0 (Formulas) чинній версії (її формули, правила, константи лишились у таблицях після
         перенесення P-1124-2; якщо чинну створено вже на Script без формул — найпізнішій попередній з формулами), Engine = 1
         рештi версій тих самих методологій; у finally все повертається.
      3. Випадки: еталонні W15z (window\finalize-cases: ref-cases, syn-cases, ECW_C12_03-synthetic) + синтетика з покриттям
         кожного правила рядків і кожної умови (window\Build-MsSyntheticCases.ps1), перенесені на Id чинних версій за кодом.
      4. `Ecr.MethodologyScriptMigration parity-cases --texts` для кожного періоду 2026-01..2026-12 (M01..M12: календар місяця
         входить у формули через дні/години місяця).
    Код виходу 1: розбіжність тотожності, розбіжність значень, непокрите правило/умова або методологія без порівняних значень.
    ⛔ Пише в копію (Engine версій-оракулів, з поверненням): ECR, EcrLandUi, FLERT, EcrLegacyProd — відмова; потрібен
    -ConfirmScratchCopy.
.EXAMPLE
    RESTORE DATABASE EcrMsb2Oracle FROM DISK='<бекап EcrLandUi>' WITH MOVE ... TO 'C:\EcrData\msb2\...'   # копія, не live
    powershell -File tools\land\Test-LandLiveScriptParity.ps1 -Database EcrMsb2Oracle -ConfirmScratchCopy -Out C:\ecr-wt\msb2-par
#>
param(
    [string]$Server = 'localhost',
    [Parameter(Mandatory)][string]$Database,
    [Parameter(Mandatory)][string]$Out,
    [string]$ScriptDir,
    [string]$Report,
    [string]$Tool,
    [string[]]$Methodology = @(),
    [int]$Year = 2026,
    [datetime]$FormulaEraBefore = '2026-11-26',
    [string[]]$Months = @(1..12),
    [switch]$ConfirmScratchCopy
)
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent (Split-Path -Parent $here)
$Methodology = @($Methodology | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Months = @($Months | ForEach-Object { "$_" -split ',' } | Where-Object { $_ } | ForEach-Object { [int]$_ })
$scriptDirPath = if ($ScriptDir) { $ScriptDir } else { Join-Path $root 'docs\delivery\reference-data\land-template\script-live' }
$reportPath = if ($Report) { $Report } else { Join-Path $Out 'parity-report.json' }
if (@('ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd') -contains $Database) { throw "Відмова: $Database — не чернеткова копія." }
if (-not $ConfirmScratchCopy) { throw 'Скрипт змінює Engine версій-оракулів (з поверненням): підтвердіть копію -ConfirmScratchCopy.' }
$window = Join-Path $root 'tools\Ecr.MethodologyScriptMigration\window'
$cs = "Server=$Server;Database=$Database;Integrated Security=true;TrustServerCertificate=True"
$utf8 = New-Object Text.UTF8Encoding($false)
New-Item -ItemType Directory -Force $Out | Out-Null

function Invoke-Sql([string]$sql, [hashtable]$p = @{}) {
    $cn = New-Object System.Data.SqlClient.SqlConnection($cs); $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 300
        foreach ($pn in $p.Keys) { [void]$cmd.Parameters.AddWithValue($pn, $p[$pn]) }
        $rd = $cmd.ExecuteReader(); $rows = @()
        while ($rd.Read()) { $h = @{}; for ($i = 0; $i -lt $rd.FieldCount; $i++) { $h[$rd.GetName($i)] = $rd.GetValue($i) }; $rows += $h }
        $rd.Close(); return $rows
    } finally { $cn.Close() }
}
function Get-TextSha([string]$text) {
    # як ScriptCompiler.Hash сервера: CRLF/CR -> LF, UTF-8 без BOM
    $n = $text.Replace("`r`n", "`n").Replace("`r", "`n")
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return (-join ($sha.ComputeHash($utf8.GetBytes($n)) | ForEach-Object { $_.ToString('x2') })) } finally { $sha.Dispose() }
}

# 1. Маніфест, тексти, тотожність з копією live
$manifest = Get-Content -LiteralPath (Join-Path $scriptDirPath 'parity-verified.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$items = @($manifest.methodologies | Where-Object { $Methodology.Count -eq 0 -or $Methodology -contains [string]$_.code })
if ($items.Count -eq 0) { throw 'Немає методологій для перевірки.' }
$texts = Join-Path $Out 'texts'
$perCode = [ordered]@{}
$target = @{}
foreach ($it in $items) {
    $code = [string]$it.code
    $body = [IO.File]::ReadAllText((Join-Path $scriptDirPath ([string]$it.file)), [Text.Encoding]::UTF8)
    $sha = Get-TextSha $body
    $row = @(Invoke-Sql 'SELECT v.Id, v.Version, v.Status, LOWER(CONVERT(varchar(64), v.ScriptHash, 2)) AS Hash FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code = @c AND v.Id = @id' @{ '@c' = $code; '@id' = [int]$it.live.versionId })
    if ($row.Count -ne 1) { throw "${code}: версії live.versionId=$($it.live.versionId) у $Database немає (копія не з того live?)." }
    $identity = ($sha -eq ([string]$it.sha256).ToLowerInvariant()) -and ($sha -eq [string]$row[0].Hash) -and ([int]$row[0].Status -eq 1)
    # Оракул: найпізніша версія рівня Configuration, народжена ФОРМУЛЬНОЮ (створена до перенесення P-1124-2, -FormulaEraBefore)
    # і з формулами. Версії, створені вже на Script (hse400-direct-ref 01.12, na-not-applicable 03.12, Block 04.12, b59c 08.12),
    # несуть успадковані рядки формул, але склад виходів матеріалізовано зі скрипта (IsPerSubstance = 0) - старий рушій на них
    # падає (stepError), тож оракулом бути не можуть.
    $or = @(Invoke-Sql 'SELECT TOP 1 v.Id, v.Version FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code = @c AND v.Level = 1 AND v.Id <= @id AND v.CreatedAt < @cut AND EXISTS (SELECT 1 FROM calc.MethodologyFormula f WHERE f.MethodologyVersionId = v.Id) ORDER BY v.EffectiveFrom DESC, v.Id DESC' @{ '@c' = $code; '@id' = [int]$it.live.versionId; '@cut' = $FormulaEraBefore })
    if ($or.Count -ne 1) { throw "${code}: немає версії з формулами для оракула." }
    $target[$code] = @{ Id = [int]$or[0].Id; Version = [string]$or[0].Version }
    $f = Join-Path (Join-Path $texts $code) "$($or[0].Version).ecrs"
    New-Item -ItemType Directory -Force (Split-Path $f) | Out-Null
    [IO.File]::WriteAllText($f, $body, $utf8)
    $perCode[$code] = [ordered]@{ code = $code; scriptSha256 = $sha; identityWithLive = $identity; liveVersionId = [int]$row[0].Id; liveVersion = [string]$row[0].Version
        oracleVersionId = [int]$or[0].Id; oracleVersion = [string]$or[0].Version; aspects = [ordered]@{}; rows = 0; values = 0; mismatches = 0; months = @(); rules = $null; conditions = $null; uncovered = @() }
}
$codes = @($perCode.Keys)
$inList = "('" + ($codes -join "','") + "')"
$ids = @($codes | ForEach-Object { $target[$_].Id })
$before = @(Invoke-Sql "SELECT v.Id, v.Engine FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code IN $inList")

if (-not $Tool) {
    $Tool = Join-Path $Out 'tool'
    & dotnet build (Join-Path $root 'tools\Ecr.MethodologyScriptMigration\Ecr.MethodologyScriptMigration.csproj') -c Release -o $Tool --nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'dotnet build Ecr.MethodologyScriptMigration не пройшов.' }
}
$dll = Join-Path $Tool 'Ecr.MethodologyScriptMigration.dll'

$allMismatch = @()
$syn = Join-Path $Out 'syn-live.json'; $cov = Join-Path $Out 'coverage.json'
try {
    $null = Invoke-Sql ("UPDATE v SET Engine = CASE WHEN v.Id IN (" + ($ids -join ',') + ") THEN 0 ELSE 1 END FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code IN $inList; SELECT 1 AS ok")
    # 3. Синтетика з покриттям правил і умов (очікування рахує старий рушій)
    & (Join-Path $window 'Build-MsSyntheticCases.ps1') -Server $Server -Database $Database -Methodology $codes -Out $syn -CoverageOut $cov | Out-Host
    foreach ($v in @((Get-Content -LiteralPath $cov -Raw -Encoding UTF8 | ConvertFrom-Json).versions)) {
        $e = $perCode[[string]$v.methodologyCode]
        if ($e) { $e.rules = $v.rules; $e.conditions = $v.conditions; $e.uncovered = @($v.uncovered) }
    }
    # 4. parity-cases: набір випадків × місяць
    $bundles = @((Join-Path $window 'finalize-cases\ref-cases.json'), (Join-Path $window 'finalize-cases\syn-cases.json'), (Join-Path $window 'finalize-cases\ECW_C12_03-synthetic.json'), (Join-Path $window 'finalize-cases\ECW_C09_02_01-legacy.json'), $syn)
    foreach ($b in $bundles) {
        $doc = Get-Content -LiteralPath $b -Raw -Encoding UTF8 | ConvertFrom-Json
        $vers = @(foreach ($g in @($doc.versions | Where-Object { $codes -contains [string]$_.methodologyCode } | Group-Object { [string]$_.methodologyCode })) {
                $t = $target[$g.Name]
                $seen = @{}; $cases = @(foreach ($c in @($g.Group | ForEach-Object { @($_.cases) })) { if (-not $seen.ContainsKey([string]$c.key)) { $seen[[string]$c.key] = 1; $c } })
                [pscustomobject]@{ versionId = $t.Id; methodologyCode = $g.Name; version = $t.Version; cases = $cases }
            })
        if ($vers.Count -eq 0) { continue }
        $doc.versions = $vers
        $name = [IO.Path]::GetFileNameWithoutExtension($b)
        foreach ($mo in $Months) {
            $pk = $Year * 100 + $mo
            $doc.periodKey = $pk
            $in = Join-Path $Out "cases-$name-$pk.json"; $rep = Join-Path $Out "report-$name-$pk.json"
            [IO.File]::WriteAllText($in, ($doc | ConvertTo-Json -Depth 12), $utf8)
            & dotnet $dll parity-cases --connection $cs --in $in --out $rep --texts $texts 2>&1 | Select-Object -Last 1 | ForEach-Object { "  $name ${pk}: $_" } | Out-Host
            if (-not (Test-Path -LiteralPath $rep)) { throw "parity-cases не дав звіту для $name $pk." }
            $res = Get-Content -LiteralPath $rep -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($x in @($res.versions)) {
                if (@('version not found', 'already Script') -contains [string]$x.reason) { throw "$($x.methodologyCode) у $name ${pk}: $($x.reason)" }
                $e = $perCode[[string]$x.methodologyCode]
                $e.rows += [int]$x.rows; $e.values += [int]$x.valuesCompared; $e.mismatches += [int]$x.mismatchCount
                if ([int]$x.valuesCompared -gt 0 -and $e.months -notcontains $pk) { $e.months += $pk }
            }
            foreach ($mm in @($res.mismatches)) { $a = $perCode[[string]$mm.methodologyCode].aspects; $a[[string]$mm.aspect] = 1 + [int]$a[[string]$mm.aspect] }
            $allMismatch += @($res.mismatches | ForEach-Object { $_ | Add-Member -NotePropertyName periodKey -NotePropertyValue $pk -PassThru -Force })
        }
    }
} finally {
    foreach ($r in $before) { $null = Invoke-Sql 'UPDATE calc.MethodologyVersion SET Engine = @e WHERE Id = @id; SELECT 1 AS ok' @{ '@e' = $r.Engine; '@id' = $r.Id } }
}

# Звіт: лише лічильники й покриття (без даних документів)
$list = @($codes | ForEach-Object { $perCode[$_] })
foreach ($e in $list) { $e.months = @($e.months | Sort-Object).Count }
$bad = @($list | Where-Object { -not $_.identityWithLive -or $_.mismatches -gt 0 -or @($_.uncovered).Count -gt 0 -or $_.values -eq 0 -or $_.months -ne $Months.Count })
$tot = [ordered]@{ methodologies = $list.Count; identityWithLive = @($list | Where-Object { $_.identityWithLive }).Count
    rows = [long](($list | ForEach-Object { $_.rows } | Measure-Object -Sum).Sum); values = [long](($list | ForEach-Object { $_.values } | Measure-Object -Sum).Sum); mismatches = [long](($list | ForEach-Object { $_.mismatches } | Measure-Object -Sum).Sum)
    uncovered = @($list | Where-Object { @($_.uncovered).Count -gt 0 }).Count; failing = @($bad | ForEach-Object { $_.code }) }
$reportBody = [pscustomobject][ordered]@{ format = 'ecr-builder-script-parity'; formatVersion = 1; database = 'scratch copy of live EcrLandUi (restored backup)'
    oracle = "old formula engine of the formula-born oracle version (created before $($FormulaEraBefore.ToString('yyyy-MM-dd')), Engine=0 during the run) vs manifest text (= live Script text); periods $($Year)01..$($Year)12; aspects: value.number/unit/missing = number differences, stepError/value.extra = old engine failed or gave nothing"
    totals = [pscustomobject]$tot; methodologies = @($list | ForEach-Object { [pscustomobject]$_ }) }
[IO.File]::WriteAllText($reportPath, (ConvertTo-Json -InputObject $reportBody -Depth 8) + "`n", $utf8)
foreach ($e in $list) { '{0,-15} {1,-4} id {2,-5} rows {3,6} values {4,8} mism {5,5} months {6,2} uncov {7}' -f $e.code, $e.liveVersion, $e.identityWithLive, $e.rows, $e.values, $e.mismatches, $e.months, @($e.uncovered).Count }
"TOTAL identity $($tot.identityWithLive)/$($tot.methodologies) rows $($tot.rows) values $($tot.values) mismatches $($tot.mismatches) uncovered $($tot.uncovered) failing $($bad.Count) -> $reportPath"
[IO.File]::WriteAllText((Join-Path $Out 'mismatches.json'), (ConvertTo-Json -InputObject @($allMismatch | Select-Object -First 2000) -Depth 6), $utf8)
foreach ($m in @($allMismatch | Select-Object -First 20)) { "  ! $($m.methodologyCode) $($m.periodKey) $($m.rowKey) $($m.aspect) old=$($m.old) new=$($m.new)" }
if ($bad.Count -gt 0) { exit 1 }
exit 0
