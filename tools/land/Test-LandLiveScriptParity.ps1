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
$onlyCodes = @($Methodology | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$monthList = @($Months | ForEach-Object { "$_" -split ',' } | Where-Object { $_ } | ForEach-Object { [int]$_ })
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
. (Join-Path $here 'LandScriptPackage.Lib.ps1')
function Get-TextSha([string]$text) {
    # як ScriptCompiler.Hash сервера: CRLF/CR -> LF, UTF-8 без BOM
    $n = $text.Replace("`r`n", "`n").Replace("`r", "`n")
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return (-join ($sha.ComputeHash($utf8.GetBytes($n)) | ForEach-Object { $_.ToString('x2') })) } finally { $sha.Dispose() }
}

function Get-OldEngineCause($x) {
    # Причина, з якої СТАРИЙ рушій не дав значення рядка (вивід old-errors), - стабільна мітка для звіту.
    if ($x.PSObject.Properties['exception'] -and $x.exception) {
        $m = [regex]::Match([string]$x.exception, '(#\w+|empty key)\.?\s*$')
        return "category rule gives no key ($(if ($m.Success) { $m.Groups[1].Value } else { 'error' }))"
    }
    $steps = @($x.failedSteps | Where-Object { $_ })
    if ($x.stepError -and @($steps | Where-Object { [string]$_.expression -match 'REGFIND\(''[A-Z_]*HSE400_COMPOSITION''' -and [string]$_.trace -eq '#REF' }).Count -gt 0) {
        return 'HSE400 composition registry absent (#REF; retired by hse400-direct-ref, Script reads HSE400 directly)'
    }
    $miss = @($x.missingArguments | Where-Object { $_ })
    if ($miss.Count -gt 0) { return 'missing argument(s): ' + (($miss | Sort-Object) -join ',') }
    if ($x.stepError -and [string]$x.stepError.errorCode -eq '#REF' -and @($steps | Where-Object { [string]$_.trace -eq '#REF' -and [string]$_.expression -match 'CST\.' -and [string]$_.expression -notmatch 'REGFIND' }).Count -gt 0) {
        return 'unresolved CST.* constant for the row category key (#REF)'
    }
    if ($x.stepError) { return "step error $($x.stepError.errorCode) in $($x.stepError.stepCode -replace '_\d+(_type\d.*)?$', '_*')" }
    return 'no output'
}
# 1. Маніфест, тексти, тотожність з копією live
$manifest = Get-Content -LiteralPath (Join-Path $scriptDirPath 'parity-verified.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$items = @($manifest.methodologies | Where-Object { $onlyCodes.Count -eq 0 -or $onlyCodes -contains [string]$_.code })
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
    # ✎ §4c (в): текст може відрізнятися від live лише оголошеними одиницями констант (маніфест unitChanges); тотожність -
    # текст без них = ScriptHash live. Значення порівнюються з текстом репозиторію (як він є).
    $changes = if ($it.PSObject.Properties['unitChanges']) { @($it.unitChanges) } else { @() }
    $liveSha = Get-TextSha (Undo-LandScriptUnitChanges -Text $body -Changes $changes)
    $identity = ($sha -eq ([string]$it.sha256).ToLowerInvariant()) -and ($liveSha -eq [string]$row[0].Hash) -and ([int]$row[0].Status -eq 1)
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
        oracleVersionId = [int]$or[0].Id; oracleVersion = [string]$or[0].Version; aspects = [ordered]@{}; numberDifferences = 0; oldEngineErrorRows = 0; unexplained = 0; oldEngineCauses = [ordered]@{}; equivalentRules = @(); storedValues = 0; storedPeriods = 0; storedVsScript = 0; storedVsOld = 0; proof = $null; rows = 0; values = 0; mismatches = 0; months = @(); rules = $null; conditions = $null; uncovered = @() }
}
$codes = @($perCode.Keys)
$inList = "('" + ($codes -join "','") + "')"
$ids = @($codes | ForEach-Object { $target[$_].Id })
$before = @(Invoke-Sql "SELECT v.Id, v.Engine FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code IN $inList")

$toolDir = if ($Tool) { $Tool } else { Join-Path $Out 'tool' }
if (-not $Tool) {
    & dotnet build (Join-Path $root 'tools\Ecr.MethodologyScriptMigration\Ecr.MethodologyScriptMigration.csproj') -c Release -o $toolDir --nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'dotnet build Ecr.MethodologyScriptMigration не пройшов.' }
}
$dll = Join-Path $toolDir 'Ecr.MethodologyScriptMigration.dll'

$allMismatch = @()
$syn = Join-Path $Out 'syn-live.json'; $cov = Join-Path $Out 'coverage.json'
try {
    $null = Invoke-Sql ("UPDATE v SET Engine = CASE WHEN v.Id IN (" + ($ids -join ',') + ") THEN 0 ELSE 1 END FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code IN $inList; SELECT 1 AS ok")
    # 3. Синтетика з покриттям правил і умов (очікування рахує старий рушій)
    & (Join-Path $window 'Build-MsSyntheticCases.ps1') -Server $Server -Database $Database -Methodology $codes -Out $syn -CoverageOut $cov | Out-Host
    foreach ($v in @((Get-Content -LiteralPath $cov -Raw -Encoding UTF8 | ConvertFrom-Json).versions)) {
        $e = $perCode[[string]$v.methodologyCode]
        if ($e) { $e.rules = $v.rules; $e.conditions = $v.conditions; $e.uncovered = @($v.uncovered) }
        # Правило, чий набір умов збігається з покритим правилом (ті самі коди колонок і значення - різниться лише таблицею,
        # напр. «Status = 1» на T10_01 і T11_01, або кілька «{}»), рахується тим самим рядком: формули не залежать від того,
        # яке правило відібрало рядок. Такі - у equivalentRules, не в uncovered.
        if ($e -and @($e.uncovered).Count -gt 0) {
            $sig = @{}; $tbl = @{}
            foreach ($r in @(Invoke-Sql 'SELECT r.Code, r.MatchJson FROM calc.MethodologyRule r WHERE r.MethodologyVersionId = @v AND r.IsActive = 1' @{ '@v' = [int]$e.oracleVersionId })) {
                $parts = @(); $tables = @()
                foreach ($p in (([string]$r.MatchJson) | ConvertFrom-Json).PSObject.Properties) {
                    $col = @(Invoke-Sql 'SELECT c.Code, t.Code AS Tbl FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id = c.TableDefId WHERE c.Id = @c' @{ '@c' = [int]$p.Name })
                    if ($col.Count -eq 1) { $parts += "$($col[0].Code)=$($p.Value)"; $tables += [string]$col[0].Tbl } else { $parts += "$($p.Name)=$($p.Value)" }
                }
                $sig[[string]$r.Code] = (($parts | Sort-Object) -join ';'); $tbl[[string]$r.Code] = (($tables | Sort-Object -Unique) -join ',')
            }
            $uncoveredRules = @($e.uncovered | ForEach-Object { [string]$_ } | Where-Object { $_ -like 'rule *' } | ForEach-Object { $_.Substring(5) })
            $coveredRules = @($sig.Keys | Where-Object { $uncoveredRules -notcontains $_ })
            $still = @()
            foreach ($u in @($e.uncovered)) {
                $uc = if ([string]$u -like 'rule *') { ([string]$u).Substring(5) } else { $null }
                $twin = @(if ($uc -and $sig.ContainsKey($uc)) { $coveredRules | Where-Object { $sig[$_] -eq $sig[$uc] } | Select-Object -First 1 })
                if ($twin.Count -eq 1) { $e.equivalentRules += "$uc = $($twin[0]) ('$($sig[$uc])'; table $($tbl[$uc]) vs $($tbl[$twin[0]]))" } else { $still += $u }
            }
            $e.uncovered = @($still)
        }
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
        foreach ($mo in $monthList) {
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
            if (@($res.mismatches).Count -gt 0) {
                # Причина кожної розбіжності: текст помилки СТАРОГО рушія на тому ж рядку (old-errors); рядок без помилки старого
                # рушія - нез'ясована розбіжність (червоне).
                $bad = @($res.mismatches | ForEach-Object { [string]$_.methodologyCode } | Sort-Object -Unique)
                $errDoc = $doc | ConvertTo-Json -Depth 12 | ConvertFrom-Json
                $errDoc.versions = @($errDoc.versions | Where-Object { $bad -contains [string]$_.methodologyCode })
                $errIn = Join-Path $Out "olderr-in-$name-$pk.json"; $errOut = Join-Path $Out "olderr-$name-$pk.json"
                [IO.File]::WriteAllText($errIn, ($errDoc | ConvertTo-Json -Depth 12), $utf8)
                & dotnet $dll old-errors --connection $cs --in $errIn --out $errOut 2>&1 | Out-Null
                if (-not (Test-Path -LiteralPath $errOut)) { throw "old-errors не дав звіту для $name $pk." }
                $cause = @{}
                foreach ($x in @(Get-Content -LiteralPath $errOut -Raw -Encoding UTF8 | ConvertFrom-Json)) { $cause["$($x.methodologyCode)|$($x.key)"] = Get-OldEngineCause $x }
                $rowsSeen = @{}
                foreach ($mm in @($res.mismatches)) {
                    $e = $perCode[[string]$mm.methodologyCode]; $k = "$($mm.methodologyCode)|$($mm.rowKey)"
                    if (@('value.number', 'value.unit', 'value.missing') -contains [string]$mm.aspect) { $e.numberDifferences++ }
                    if (-not $cause.ContainsKey($k)) { $e.unexplained++; continue }
                    if (-not $rowsSeen.ContainsKey($k)) { $rowsSeen[$k] = 1; $e.oldEngineErrorRows++; $c = $cause[$k]; $e.oldEngineCauses[$c] = 1 + [int]$e.oldEngineCauses[$c] }
                }
            }
            $allMismatch += @($res.mismatches | ForEach-Object { $_ | Add-Member -NotePropertyName periodKey -NotePropertyValue $pk -PassThru -Force })
        }
    }
} finally {
    foreach ($r in $before) { $null = Invoke-Sql 'UPDATE calc.MethodologyVersion SET Engine = @e WHERE Id = @id; SELECT 1 AS ok' @{ '@e' = $r.Engine; '@id' = $r.Id } }
}

# 5. Збережені результати live (calc.CalculationResult копії = live; лише читання): кожне збережене число кожної версії методології
# перераховується ТЕКСТОМ РЕПОЗИТОРІЮ (p11242-evidence history --current --texts: версія, чинна на кінець періоду, = live) -
# stored-vs-script має бути 0. Для методологій, де старий рушій не вміє частини рядків, це і є еталон «без втрат».
$textsLive = Join-Path $Out 'texts-live'
foreach ($it in $items) {
    $f = Join-Path (Join-Path $textsLive ([string]$it.code)) "$($perCode[[string]$it.code].liveVersion).ecrs"
    New-Item -ItemType Directory -Force (Split-Path $f) | Out-Null
    [IO.File]::WriteAllText($f, [IO.File]::ReadAllText((Join-Path $scriptDirPath ([string]$it.file)), [Text.Encoding]::UTF8), $utf8)
}
foreach ($c in $codes) {
    $e = $perCode[$c]; $periods = @{}
    foreach ($sv in @(Invoke-Sql 'SELECT DISTINCT r.MethodologyVersionId AS Vid FROM calc.CalculationResult r JOIN calc.MethodologyVersion v ON v.Id = r.MethodologyVersionId JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code = @c AND v.Level = 1' @{ '@c' = $c })) {
        $hd = Join-Path $Out "stored-$c-$($sv.Vid)"
        & dotnet $dll p11242-evidence history --connection $cs --out $hd --version ([int]$sv.Vid) --current --texts $textsLive 2>&1 | Out-Null
        $sumFile = Join-Path $hd 'history-parity-summary.csv'
        if (-not (Test-Path -LiteralPath $sumFile)) { throw "${c}: history не дав звіту для версії $($sv.Vid)." }
        foreach ($row in @(Import-Csv -LiteralPath $sumFile)) {
            $e.storedValues += [int]$row.storedValues; $e.storedVsScript += [int]$row.storedVsScriptMismatches; $e.storedVsOld += [int]$row.storedVsOldMismatches
            if ([int]$row.storedValues -gt 0) { $periods[[string]$row.period] = 1 }
        }
    }
    $e.storedPeriods = $periods.Count
}
# Звіт: лише лічильники й покриття (без даних документів)
$list = @($codes | ForEach-Object { $perCode[$_] })
foreach ($e in $list) { $e.months = @($e.months | Sort-Object).Count }
# Доведено: тотожність з live; значення порівняно за всі місяці; правила й умови покрито; різниць чисел 0; кожна розбіжність - на
# рядку, де СТАРИЙ рушій дав помилку (причина в oldEngineCauses), і тоді є збережені числа live, які текст відтворює (0 розбіжностей).
foreach ($e in $list) {
    $e.proof = if ($e.mismatches -eq 0) { 'old-engine' } elseif ($e.unexplained -eq 0 -and $e.numberDifferences -eq 0 -and $e.storedValues -gt 0) { 'old-engine (rows it can evaluate) + stored live results' } else { $null }
}
$bad = @($list | Where-Object { -not $_.identityWithLive -or -not $_.proof -or $_.storedVsScript -gt 0 -or @($_.uncovered).Count -gt 0 -or $_.values -eq 0 -or $_.months -ne $monthList.Count })
$tot = [ordered]@{ methodologies = $list.Count; identityWithLive = @($list | Where-Object { $_.identityWithLive }).Count
    rows = [long](($list | ForEach-Object { $_.rows } | Measure-Object -Sum).Sum); values = [long](($list | ForEach-Object { $_.values } | Measure-Object -Sum).Sum); mismatches = [long](($list | ForEach-Object { $_.mismatches } | Measure-Object -Sum).Sum)
    uncovered = @($list | Where-Object { @($_.uncovered).Count -gt 0 }).Count; numberDifferences = [long](($list | ForEach-Object { $_.numberDifferences } | Measure-Object -Sum).Sum); unexplained = [long](($list | ForEach-Object { $_.unexplained } | Measure-Object -Sum).Sum); storedValues = [long](($list | ForEach-Object { $_.storedValues } | Measure-Object -Sum).Sum); storedVsScript = [long](($list | ForEach-Object { $_.storedVsScript } | Measure-Object -Sum).Sum); failing = @($bad | ForEach-Object { $_.code }) }
$reportBody = [pscustomobject][ordered]@{ format = 'ecr-builder-script-parity'; formatVersion = 2; database = 'scratch copy of live EcrLandUi (restored backup)'
    oracle = "old formula engine of the formula-born oracle version (created before $($FormulaEraBefore.ToString('yyyy-MM-dd')), Engine=0 during the run) vs manifest text (= live Script text); periods $($Year)01..$($Year)12; aspects: value.number/unit/missing = number differences, stepError/value.extra/missingArguments = old engine failed or gave nothing on that row (cause: oldEngineCauses); stored = live calc.CalculationResult recomputed by the manifest text"
    totals = [pscustomobject]$tot; methodologies = @($list | ForEach-Object { [pscustomobject]$_ }) }
[IO.File]::WriteAllText($reportPath, (ConvertTo-Json -InputObject $reportBody -Depth 8) + "`n", $utf8)
foreach ($e in $list) { '{0,-15} {1,-4} id {2,-5} rows {3,6} values {4,8} mism {5,5} num {6} unexpl {7} months {8,2} uncov {9} stored {10}/{11} {12}' -f $e.code, $e.liveVersion, $e.identityWithLive, $e.rows, $e.values, $e.mismatches, $e.numberDifferences, $e.unexplained, $e.months, @($e.uncovered).Count, $e.storedVsScript, $e.storedValues, $e.proof }
"TOTAL identity $($tot.identityWithLive)/$($tot.methodologies) rows $($tot.rows) values $($tot.values) mismatches $($tot.mismatches) uncovered $($tot.uncovered) failing $($bad.Count) -> $reportPath"
[IO.File]::WriteAllText((Join-Path $Out 'mismatches.json'), (ConvertTo-Json -InputObject @($allMismatch | Select-Object -First 2000) -Depth 6), $utf8)
foreach ($m in @($allMismatch | Select-Object -First 20)) { "  ! $($m.methodologyCode) $($m.periodKey) $($m.rowKey) $($m.aspect) old=$($m.old) new=$($m.new)" }
if ($bad.Count -gt 0) { exit 1 }
exit 0
