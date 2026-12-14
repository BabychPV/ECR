<#
.SYNOPSIS
    ✎ integ-ms-builders-script (P-1124-1, огляд L MED-1): відтворюваний доказ паритету текстів збирача Land
    (docs/delivery/reference-data/land-template/script) на ЧЕРНЕТКОВІЙ копії бази з формульними версіями (відновлена копія
    live): звіт -> parity-report.json (лише лічильники й покриття).
.DESCRIPTION
    Два види доказу, на методологію маніфесту з publish = true:
    A. Текст V1 старого шляху збирача (усі, крім -LiveText): СТАРИЙ рушій формул версії-оракула ($OracleVersion, V1 live —
       той самий імпорт AF, що й у старого збирача) проти тексту маніфесту:
         1. на час прогону Engine = 0 (Formulas) версіям-оракулам і Engine = 1 рештi версій тих самих методологій;
            -CategoryOverlay: правило категорії оракула = правило версії From без гілки Drop (так старий збирач клав
            правило категорії поверх імпорту AF: a0f05374c Build-LandTemplate.ps1:1691-1701 — C07_07 Jet fuel/Solvent ->
            Kerosene, гілки 'Fuel' немає, бо в довіднику збирача немає «Fuel oil»); у finally все повертається;
         2. синтетичні рядки з покриттям кожного правила й умови (window\Build-MsSyntheticCases.ps1) + еталонні випадки W15z
            (window\finalize-cases: ref-cases, syn-cases, ECW_C07_07-synthetic), перенесені на Id версій-оракулів за кодом;
         3. `Ecr.MethodologyScriptMigration parity-cases --texts`.
    B. -LiveText (ECW_C07_07_01, ECW_C07_16 — тексти взято з live, лише Id записів -> entry()): чинний текст live копії
       проти тексту маніфесту — `optimize-parity --candidate` (усі реальні рядки копії × 12 місяців, випадки W15z і
       синтетика, 1000 згенерованих рядків; побітна рівність результатів і вибору рядків).
    Код виходу 1, якщо є розбіжність або непокрите правило/умова.
    ⛔ Пише в копію (Engine і правило категорії версій-оракулів, з поверненням): бази ECR, EcrLandUi, FLERT, EcrLegacyProd —
    відмова; потрібен -ConfirmScratchCopy.
.EXAMPLE
    RESTORE DATABASE EcrMsbOracle FROM DISK='<бекап EcrLandUi>' WITH MOVE ...   # копія, не live
    powershell -File tools\land\Test-LandScriptParity.ps1 -Database EcrMsbOracle -ConfirmScratchCopy -Out I:\ecr-wt\msb-par
#>
param(
    [string]$Server = 'localhost',
    [Parameter(Mandatory)][string]$Database,
    [Parameter(Mandatory)][string]$Out,
    [string]$ScriptDir,
    [string]$Report,
    [string]$OracleVersion = 'V1',
    [string[]]$LiveText = @('ECW_C07_07_01', 'ECW_C07_16'),
    [hashtable]$CategoryOverlay = @{ ECW_C07_07 = @{ From = 'V2'; Drop = 'Fuel' } },
    [int]$Fuzz = 1000,
    [switch]$ConfirmScratchCopy,
    # ✎ 16.12: ref-cases.json (реальні значення ECR) - лише локально, поза git.
    [string]$RealCasesDir = 'C:\EcrData\land-legacy\finalize-cases'
)
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent (Split-Path -Parent $here)
$scriptDirPath = if ($ScriptDir) { $ScriptDir } else { Join-Path $root 'docs\delivery\reference-data\land-template\script' }
$reportPath = if ($Report) { $Report } else { Join-Path $Out 'parity-report.json' }
if (@('ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd') -contains $Database) { throw "Відмова: $Database — не чернеткова копія." }
if (-not $ConfirmScratchCopy) { throw 'Скрипт змінює Engine і правило категорії версій-оракулів (з поверненням): підтвердіть копію -ConfirmScratchCopy.' }
. (Join-Path $here 'LandScriptPackage.Lib.ps1')
$window = Join-Path $root 'tools\Ecr.MethodologyScriptMigration\window'
$refCases = Join-Path $RealCasesDir 'ref-cases.json'
if (-not (Test-Path -LiteralPath $refCases)) { throw "Немає $refCases (випадки з реальними значеннями ECR - лише локально, поза git; -RealCasesDir)." }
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
function Get-VersionRow([string]$code, [string]$version) {
    $sql = 'SELECT TOP 1 v.Id, v.Version FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code = @c AND v.Level = 1 AND '
    $sql += if ($version) { 'v.Version = @v' } else { 'v.Status = 1 ORDER BY v.EffectiveFrom DESC, v.Id DESC' }
    $row = @(Invoke-Sql $sql @{ '@c' = $code; '@v' = [string]$version })
    if ($row.Count -ne 1) { throw "${code}: версії $(if ($version) { $version } else { 'чинної' }) рівня Configuration у $Database немає." }
    return @{ Id = [int]$row[0].Id; Version = [string]$row[0].Version }
}

# 1. Тексти маніфесту (SHA перевіряє Read-LandScriptManifest) -> <Out>\texts\<код>\<версія оракула>.ecrs
$manifest = Read-LandScriptManifest -Dir $scriptDirPath
$items = @($manifest | Where-Object { $_.Publish })
$texts = Join-Path $Out 'texts'
$target = @{}
foreach ($it in $items) {
    $live = $LiveText -contains $it.Code
    $t = Get-VersionRow $it.Code $(if ($live) { '' } else { $OracleVersion })
    $t.Kind = if ($live) { 'live-text' } else { 'formula-oracle' }
    $f = Join-Path (Join-Path $texts $it.Code) "$($t.Version).ecrs"
    New-Item -ItemType Directory -Force (Split-Path $f) | Out-Null
    [IO.File]::WriteAllText($f, $it.Text, $utf8)
    $target[$it.Code] = $t
}
$codes = @($target.Keys | Sort-Object)
$formulaCodes = @($codes | Where-Object { $target[$_].Kind -eq 'formula-oracle' })
$ids = @($formulaCodes | ForEach-Object { $target[$_].Id })
$inList = "('" + ($formulaCodes -join "','") + "')"
$before = @(Invoke-Sql "SELECT v.Id, v.Engine FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code IN $inList")
$catBefore = @{}
$tool = Join-Path $Out 'tool'
& dotnet build (Join-Path $root 'tools\Ecr.MethodologyScriptMigration\Ecr.MethodologyScriptMigration.csproj') -c Release -o $tool --nologo -v q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'dotnet build Ecr.MethodologyScriptMigration не пройшов.' }
$dll = Join-Path $tool 'Ecr.MethodologyScriptMigration.dll'

$perCode = @{}
foreach ($c in $codes) {
    $perCode[$c] = [ordered]@{ code = $c; scriptSha256 = [string](@($items | Where-Object { $_.Code -eq $c })[0].Sha); proof = $target[$c].Kind
        versionId = $target[$c].Id; version = $target[$c].Version; rows = 0; values = 0; mismatches = 0
        rules = $null; conditions = $null; uncovered = @(); categoryOverlay = $null }
}
$allMismatch = @()
$syn = Join-Path $Out 'syn-builder.json'; $cov = Join-Path $Out 'coverage.json'
try {
    $null = Invoke-Sql ("UPDATE v SET Engine = CASE WHEN v.Id IN (" + ($ids -join ',') + ") THEN 0 ELSE 1 END FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId WHERE m.Code IN $inList; SELECT 1 AS ok")
    foreach ($c in @($CategoryOverlay.Keys | Where-Object { $formulaCodes -contains $_ })) {
        $o = $CategoryOverlay[$c]
        $src = Get-VersionRow $c ([string]$o.From)
        $expr = [string](@(Invoke-Sql 'SELECT Expression FROM calc.CategoryRule WHERE MethodologyVersionId = @v' @{ '@v' = $src.Id })[0].Expression)
        $pattern = "if\(REGFIELD\(@\w+,'NAME'\) = '[^']*', '" + [regex]::Escape([string]$o.Drop) + "', ''\)"
        $new = [regex]::Replace($expr, $pattern, "''")
        if ($new -eq $expr -or $new -match ("'" + [regex]::Escape([string]$o.Drop) + "'")) { throw "${c}: гілки '$($o.Drop)' у правилі категорії $($o.From) не знайдено." }
        $vid = $target[$c].Id
        $catBefore[$vid] = [string](@(Invoke-Sql 'SELECT Expression FROM calc.CategoryRule WHERE MethodologyVersionId = @v' @{ '@v' = $vid })[0].Expression)
        $null = Invoke-Sql 'UPDATE calc.CategoryRule SET Expression = @e WHERE MethodologyVersionId = @v; SELECT 1 AS ok' @{ '@e' = $new; '@v' = $vid }
        $perCode[$c].categoryOverlay = "category rule of $($o.From) without the '$($o.Drop)' branch (old builder overlay)"
    }
    # A.2 Синтетика з покриттям правил і умов (очікування - старий рушій на parity-cases)
    & (Join-Path $window 'Build-MsSyntheticCases.ps1') -Server $Server -Database $Database -Methodology $formulaCodes -Out $syn -CoverageOut $cov | Out-Host
    foreach ($v in @((Get-Content -LiteralPath $cov -Raw -Encoding UTF8 | ConvertFrom-Json).versions)) {
        $e = $perCode[[string]$v.methodologyCode]
        if ($e) { $e.rules = $v.rules; $e.conditions = $v.conditions; $e.uncovered = @($v.uncovered) }
    }
    # A.3 parity-cases на кожен набір випадків (версії одного коду зводяться в одну - оракул один)
    $bundles = @($refCases, (Join-Path $window 'finalize-cases\syn-cases.json'), (Join-Path $window 'finalize-cases\ECW_C07_07-synthetic.json'), $syn)
    foreach ($b in $bundles) {
        $doc = Get-Content -LiteralPath $b -Raw -Encoding UTF8 | ConvertFrom-Json
        $vers = @(foreach ($g in @($doc.versions | Where-Object { $formulaCodes -contains [string]$_.methodologyCode } | Group-Object { [string]$_.methodologyCode })) {
                $t = $target[$g.Name]
                $seen = @{}; $cases = @(foreach ($cs_ in @($g.Group | ForEach-Object { @($_.cases) })) { if (-not $seen.ContainsKey([string]$cs_.key)) { $seen[[string]$cs_.key] = 1; $cs_ } })
                [pscustomobject]@{ versionId = $t.Id; methodologyCode = $g.Name; version = $t.Version; cases = $cases }
            })
        if ($vers.Count -eq 0) { continue }
        $doc.versions = $vers
        $name = [IO.Path]::GetFileNameWithoutExtension($b)
        $in = Join-Path $Out "cases-$name.json"; $rep = Join-Path $Out "report-$name.json"
        [IO.File]::WriteAllText($in, ($doc | ConvertTo-Json -Depth 12), $utf8)
        & dotnet $dll parity-cases --connection $cs --in $in --out $rep --texts $texts 2>&1 | Select-Object -Last 1 | ForEach-Object { "  ${name}: $_" } | Out-Host
        if (-not (Test-Path -LiteralPath $rep)) { throw "parity-cases не дав звіту для $name." }
        $res = Get-Content -LiteralPath $rep -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($x in @($res.versions)) {
            if (@('version not found', 'already Script') -contains [string]$x.reason) { throw "$($x.methodologyCode) у ${name}: $($x.reason)" }
            $e = $perCode[[string]$x.methodologyCode]
            $e.rows += [int]$x.rows; $e.values += [int]$x.valuesCompared; $e.mismatches += [int]$x.mismatchCount
        }
        $allMismatch += @($res.mismatches)
    }
} finally {
    foreach ($r in $before) { $null = Invoke-Sql 'UPDATE calc.MethodologyVersion SET Engine = @e WHERE Id = @id; SELECT 1 AS ok' @{ '@e' = $r.Engine; '@id' = $r.Id } }
    foreach ($vid in @($catBefore.Keys)) { $null = Invoke-Sql 'UPDATE calc.CategoryRule SET Expression = @e WHERE MethodologyVersionId = @v; SELECT 1 AS ok' @{ '@e' = $catBefore[$vid]; '@v' = $vid } }
}

# B. Тексти з live: чинний текст копії проти тексту маніфесту (рушій Script, побітно)
$caseArgs = @()
foreach ($b in @($refCases, (Join-Path $window 'finalize-cases\syn-cases.json'))) { $caseArgs += @('--cases', $b) }
foreach ($c in @($codes | Where-Object { $target[$_].Kind -eq 'live-text' })) {
    $rep = Join-Path $Out "report-live-$c.json"
    & dotnet $dll optimize-parity --connection $cs --methodology $c --candidate $texts @caseArgs --fuzz $Fuzz --out $rep 2>&1 | Select-Object -Last 1 | ForEach-Object { "  ${c}: $_" } | Out-Host
    if (-not (Test-Path -LiteralPath $rep)) { throw "optimize-parity не дав звіту для $c." }
    $v = @((Get-Content -LiteralPath $rep -Raw -Encoding UTF8 | ConvertFrom-Json).versions | Where-Object { [string]$_.code -eq $c })
    if ($v.Count -ne 1) { throw "${c}: у звіті optimize-parity немає версії (текст-кандидат не знайдено?)." }
    $e = $perCode[$c]; $v = $v[0]
    $e.rows = [int]$v.realRows + [int]$v.caseRows + [int]$v.fuzzRows; $e.values = [int]$v.valuesCompared; $e.mismatches = [int]$v.mismatches
    $e.rules = "$($v.coverage.matchAtomsHit)/$($v.coverage.matchAtoms) match atoms hit"; $e.conditions = "$($v.coverage.outputsWithValue)/$($v.coverage.outputs) outputs with value; months $($v.months), real rows $($v.realRows)"
    if ([int]$v.coverage.matchAtomsHit -lt [int]$v.coverage.matchAtoms) { $e.uncovered = @('match atoms') }
    if ([string]$v.status -ne 'equal') { $e.mismatches = [Math]::Max(1, $e.mismatches) }
}

# Звіт: лише лічильники й покриття (без даних документів)
$list = @($codes | ForEach-Object { $perCode[$_] })
$sum = { param($field) $s = 0; foreach ($e in $list) { $s += [int]$e[$field] }; $s }
$tot = [ordered]@{ methodologies = $list.Count; rows = (& $sum 'rows'); values = (& $sum 'values'); mismatches = (& $sum 'mismatches')
    uncovered = @($list | Where-Object { @($_.uncovered).Count -gt 0 }).Count }
$reportBody = [pscustomobject][ordered]@{ format = 'ecr-builder-script-parity'; formatVersion = 1; database = 'scratch copy of live (restored backup)'
    oracle = "formula-oracle: old formula engine of version $OracleVersion (Engine=0 during the run) vs manifest text; live-text: current live Script text vs manifest text (optimize-parity --candidate)"
    totals = [pscustomobject]$tot; methodologies = @($list | ForEach-Object { [pscustomobject]$_ }) }
[IO.File]::WriteAllText($reportPath, (ConvertTo-Json -InputObject $reportBody -Depth 8) + "`n", $utf8)
foreach ($e in $list) { '{0,-14} {1,-14} {2,-3} rows {3,5} values {4,6} mismatches {5} uncovered {6}' -f $e.code, $e.proof, $e.version, $e.rows, $e.values, $e.mismatches, @($e.uncovered).Count }
"TOTAL rows $($tot.rows) values $($tot.values) mismatches $($tot.mismatches) uncovered $($tot.uncovered) -> $reportPath"
foreach ($m in @($allMismatch | Select-Object -First 20)) { "  ! $($m.methodologyCode) $($m.rowKey) $($m.aspect) old=$($m.old) new=$($m.new)" }
if ($tot.mismatches -gt 0 -or $tot.uncovered -gt 0) { exit 1 }
exit 0
