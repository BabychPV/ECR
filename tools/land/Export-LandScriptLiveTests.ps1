#requires -Version 7
<#
.SYNOPSIS
    Вивантажує золотий набір (calc.TestCase) і склад речовин 34 методологій script-live з бази ECR (лише SELECT) у
    script-live/tests.json - у переносній формі: документ і записи довідників за КОДАМИ, а не за Id цієї бази.

.DESCRIPTION
    ✎ integ-ms-builders-script-2 (рішення координатора 13.12, §4c (а)): свіжий стенд не публікував 34 методології C08..C12 -
    у пакеті не було тестів (goldenSetEmpty) і складу речовин (ambiguousSubstance). Тексти script-live = live побайтно
    (parity-verified.json); тести й склад беруться з ТІЄЇ САМОЇ версії: версія шукається за ScriptHash = live.scriptHash маніфесту
    (інакше - відмова: текст на базі вже інший).

    Переносна форма тесту: `documentId` -> `documentTemplate` (код шаблону документа), `arguments[].entryId` ->
    `arguments[].entry = { registry, code }`. Збирач (Build-LandTemplate, етап Methodologies) повертає Id свого стенда.
    Склад речовин - `{ registry, entry }` у порядку складу (пакет v2, поле content.substances).

    ⛔ Лише читання: з'єднання ApplicationIntent=ReadOnly, лише SELECT; база - локальна (localhost). Значень довідників у файл
    не потрапляє - лише коди записів (E333 = код речовини, вже є в текстах скриптів).

.EXAMPLE
    pwsh -File tools/land/Export-LandScriptLiveTests.ps1 -Database EcrLandUi
#>
[CmdletBinding()]
param(
    [string]$Server = 'localhost',
    [Parameter(Mandatory)][string]$Database,
    [string]$Dir = (Join-Path $PSScriptRoot '..\..\docs\delivery\reference-data\land-template\script-live'),
    [string]$OutFile,
    # ✎ 14.12 (рішення людини: репозиторій публічний): тести з реальними значеннями (код не SYN_*/PARITY_*, напр. LEG*) - лише сюди,
    # поза git; у tests.json - лише синтетичні. Є реальні, а файла не задано чи він у git - відмова, нічого не записано.
    [string]$RealOutFile
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'LandScriptPackage.Lib.ps1')
if ($Server -notin @('localhost', '.', '(local)') -and -not $Server.StartsWith('localhost\')) { throw "Лише локальний сервер (отримано '$Server')." }
if ($Database -notmatch '^[A-Za-z0-9_]+$') { throw "Недопустиме ім'я бази '$Database'." }
$outPath = if ($OutFile) { $OutFile } else { Join-Path $Dir 'tests.json' }

$items = Read-LandScriptManifest -Dir $Dir
$conn = New-Object System.Data.SqlClient.SqlConnection("Data Source=$Server;Initial Catalog=$Database;Integrated Security=True;ApplicationIntent=ReadOnly;TrustServerCertificate=True;Application Name=Export-LandScriptLiveTests")
function Select-Rows([string]$sql, [hashtable]$p = @{}) {
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 120
    foreach ($k in $p.Keys) { [void]$cmd.Parameters.AddWithValue($k, $p[$k]) }
    $rd = $cmd.ExecuteReader(); $rows = @()
    try { while ($rd.Read()) { $r = [ordered]@{}; for ($i = 0; $i -lt $rd.FieldCount; $i++) { $r[$rd.GetName($i)] = if ($rd.IsDBNull($i)) { $null } else { $rd.GetValue($i) } }; $rows += [pscustomobject]$r } }
    finally { $rd.Dispose() }
    return , $rows
}

$out = [ordered]@{
    format  = 'ecr-builder-script-live-tests'
    note    = 'integ-ms-builders-script-2 13.12: golden tests and substance composition of the live versions whose ScriptHash = parity-verified.json live.scriptHash (read-only SELECT, tools/land/Export-LandScriptLiveTests.ps1). Portable: documentTemplate = template code, arguments[].entry = registry + entry code, expected keys output@<registry>:<entry code>; the builder maps them to its stand.'
    methodologies = @()
}
$realOut = [ordered]@{ format = 'ecr-builder-script-live-tests'; note = 'REAL live/ECR values - local only, never commit'; methodologies = @() }
$conn.Open()
try {
    $docs = @{}; foreach ($d in (Select-Rows 'SELECT d.Id, t.Code FROM doc.Document d JOIN cfg.Template t ON t.Id = d.TemplateId')) { $docs[[long]$d.Id] = [string]$d.Code }
    foreach ($it in $items) {
        # Версія live, з якої взято текст: live.scriptHash маніфесту (текст репозиторію може мати оголошені unitChanges).
        $liveSha = if ($it.LiveSha) { $it.LiveSha } else { $it.Sha }
        $ver = Select-Rows @'
SELECT TOP (1) v.Id FROM calc.MethodologyVersion v JOIN calc.Methodology m ON m.Id = v.MethodologyId
WHERE m.Code = @code AND v.ScriptHash = CONVERT(varbinary(32), @sha, 2) ORDER BY v.Id DESC
'@ @{ '@code' = $it.Code; '@sha' = $liveSha }
        if ($ver.Count -eq 0) { throw "$($it.Code): на $Database немає версії з ScriptHash = live.scriptHash маніфесту ($liveSha) - тексти розійшлися, тести не вивантажую." }
        $vid = [int]$ver[0].Id
        # Select-Rows повертає масив одним об'єктом (`return , $rows`): спершу присвоєння, потім конвеєр.
        $subRows = Select-Rows @'
SELECT r.Code AS Registry, e.Code AS Entry FROM calc.MethodologySubstance s JOIN dic.RegistryEntry e ON e.Id = s.SubstanceEntryId
JOIN cfg.RegistryDef r ON r.Id = e.RegistryDefId WHERE s.MethodologyVersionId = @v ORDER BY s.Ordinal, s.Id
'@ @{ '@v' = $vid }
        $subs = @($subRows | ForEach-Object { [ordered]@{ registry = $_.Registry; entry = $_.Entry } })
        $tests = @()
        foreach ($t in (Select-Rows 'SELECT Code, InputJson, ExpectedJson, Tolerance FROM calc.TestCase WHERE MethodologyVersionId = @v ORDER BY Code' @{ '@v' = $vid })) {
            $input = $t.InputJson | ConvertFrom-Json -AsHashtable
            if ($input.ContainsKey('documentId')) {
                $id = $input['documentId']
                if ($null -ne $id) {
                    if (-not $docs.ContainsKey([long]$id)) { throw "$($it.Code)/$($t.Code): документа $id немає." }
                    $input['documentTemplate'] = $docs[[long]$id]
                }
                $input.Remove('documentId')
            }
            foreach ($a in @($input['arguments'])) {
                if ($null -eq $a -or -not $a.ContainsKey('entryId')) { continue }
                if ($null -ne $a['entryId']) {
                    $e = Select-Rows 'SELECT r.Code AS Registry, e.Code AS Entry FROM dic.RegistryEntry e JOIN cfg.RegistryDef r ON r.Id = e.RegistryDefId WHERE e.Id = @id' @{ '@id' = [long]$a['entryId'] }
                    if ($e.Count -eq 0) { throw "$($it.Code)/$($t.Code): запису $($a['entryId']) немає." }
                    $a['entry'] = [ordered]@{ registry = $e[0].Registry; code = $e[0].Entry }
                }
                $a.Remove('entryId')
            }
            # ✎ 14.12: розрахункова колонка, що дає Id запису (C12_03 Land_Measure_ReleaseColdVent: value 190, valueString
            # 'No - Нет'), - число без entryId. Id запису на іншому стенді інший, тож якщо NAME запису value = valueString,
            # value стає переносним valueEntry { registry, code }.
            foreach ($a in @($input['arguments'])) {
                if ($null -eq $a -or $a.ContainsKey('entry') -or $null -eq $a['value'] -or $null -eq $a['valueString']) { continue }
                $n = [double]$a['value']; if ($n -ne [math]::Floor($n) -or $n -le 0) { continue }
                $e = Select-Rows "SELECT r.Code AS Registry, e.Code AS Entry FROM dic.RegistryEntry e JOIN cfg.RegistryDef r ON r.Id = e.RegistryDefId JOIN dic.RegistryValue v ON v.RegistryEntryId = e.Id JOIN cfg.RegistryFieldDef f ON f.Id = v.RegistryFieldDefId AND f.Code = 'NAME' WHERE e.Id = @id AND v.ValueString = @s" @{ '@id' = [long]$n; '@s' = [string]$a['valueString'] }
                if ($e.Count -eq 0) { continue }
                $a['valueEntry'] = [ordered]@{ registry = $e[0].Registry; code = $e[0].Entry }
                $a.Remove('value')
            }
            # Ключ очікування `вихід@<Id запису речовини>` (GoldenSet.SubstanceSeparator) -> `вихід@<довідник>:<код запису>`.
            $expected = [ordered]@{}
            $exp = $t.ExpectedJson | ConvertFrom-Json -AsHashtable
            foreach ($k in @($exp.Keys | Sort-Object)) {
                $m = [regex]::Match([string]$k, '^(?<out>[^@]+)@(?<id>\d+)$')
                if (-not $m.Success) { $expected[$k] = $exp[$k]; continue }
                $e = Select-Rows 'SELECT r.Code AS Registry, e.Code AS Entry FROM dic.RegistryEntry e JOIN cfg.RegistryDef r ON r.Id = e.RegistryDefId WHERE e.Id = @id' @{ '@id' = [long]$m.Groups['id'].Value }
                if ($e.Count -eq 0) { throw "$($it.Code)/$($t.Code): речовини $($m.Groups['id'].Value) немає." }
                $expected[('{0}@{1}:{2}' -f $m.Groups['out'].Value, $e[0].Registry, $e[0].Entry)] = $exp[$k]
            }
            $tests += [ordered]@{ code = $t.Code; input = $input; expected = $expected; tolerance = [decimal]$t.Tolerance }
        }
        $syn = @($tests | Where-Object { Test-LandSyntheticTestCode -Code ([string]$_.code) -ScriptText $it.Text -Test ([pscustomobject]$_) })
        $real = @($tests | Where-Object { -not (Test-LandSyntheticTestCode -Code ([string]$_.code) -ScriptText $it.Text -Test ([pscustomobject]$_)) })
        $out.methodologies += [ordered]@{ code = $it.Code; substances = $subs; tests = $syn }
        if ($real.Count) { $realOut.methodologies += [ordered]@{ code = $it.Code; substances = @(); tests = $real } }
        Write-Host ("{0}: тестів {1} (+ реальних {2} поза git), речовин {3}" -f $it.Code, $syn.Count, $real.Count, $subs.Count)
    }
}
finally { $conn.Dispose() }

if ($realOut.methodologies.Count) {
    if (-not $RealOutFile) { throw "Є тести з реальними значеннями ($(@($realOut.methodologies | ForEach-Object { $_.code }) -join ', ')): задай -RealOutFile поза git." }
    $realFull = [IO.Path]::GetFullPath($RealOutFile)
    $repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')).TrimEnd('\') + '\'
    if ($realFull.StartsWith($repoRoot, [StringComparison]::OrdinalIgnoreCase)) { throw "-RealOutFile $realFull лежить у репозиторії - реальні значення в git не пишуться." }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $realFull) | Out-Null
    [IO.File]::WriteAllText($realFull, ($realOut | ConvertTo-Json -Depth 32).Replace("`r`n", "`n") + "`n", (New-Object Text.UTF8Encoding($false)))
    Write-Host "Реальні тести (поза git): $realFull"
}
$json = $out | ConvertTo-Json -Depth 32
[IO.File]::WriteAllText($outPath, $json.Replace("`r`n", "`n") + "`n", (New-Object Text.UTF8Encoding($false)))
Write-Host "Записано $outPath"
