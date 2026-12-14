# tools/land/LandScriptPackage.Lib.ps1
# integ-ms-builders-script (P-1124-1, людина 13.12 варіант A): збирачі публікують методології ОДРАЗУ на ECR Script - без
# формульних дій і без ключа Calculations:FormulaEngineAuthoring:Enabled. Тексти - вивід наявного конвертера
# (Ecr.MethodologyScriptMigration convert + Apply-LandScriptUnits) для формульних версій старого шляху збирача; паритет із
# формулами доведено інструментом `parity` (0 розбіжностей) - маніфест parity-verified.json тримає SHA-256 кожного тексту.
# Текст, що не збігається з маніфестом, - відмова (правлений руками або пошкоджений; новий текст - новий доказ паритету).
# Чисті функції (Pester: tools/tests/LandScriptPackage.Tests.ps1).

function Get-LandScriptSha {
    <# SHA-256 (hex, малі літери) тексту так, як його рахує сервер (ScriptCompiler.Hash): CRLF/CR -> LF, UTF-8 без BOM. #>
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Text)
    $normalized = $Text.Replace("`r`n", "`n").Replace("`r", "`n")
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $bytes = $sha.ComputeHash((New-Object System.Text.UTF8Encoding($false)).GetBytes($normalized)) } finally { $sha.Dispose() }
    return (-join ($bytes | ForEach-Object { $_.ToString('x2') }))
}

function Read-LandScriptManifest {
    <#
    Читає маніфест <Dir>\parity-verified.json і тексти поруч. Повертає елементи з полем Text у порядку маніфесту
    (бібліотеки першими). Текст із SHA, відмінним від маніфесту, або відсутній файл - виняток з іменем файла.
    #>
    param([Parameter(Mandatory)][string]$Dir)
    $file = Join-Path $Dir 'parity-verified.json'
    if (-not (Test-Path -LiteralPath $file)) { throw "Немає маніфесту паритету $file." }
    $manifest = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    $entries = @()
    foreach ($m in @($manifest.methodologies)) {
        $path = Join-Path $Dir ([string]$m.file)
        if (-not (Test-Path -LiteralPath $path)) { throw "Немає тексту $path (маніфест $file)." }
        $scriptBody = [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8)
        $sha = Get-LandScriptSha -Text $scriptBody
        if ($sha -ne ([string]$m.sha256).ToLowerInvariant()) {
            throw "Текст $path не збігається з маніфестом паритету (SHA $sha, у маніфесті $($m.sha256)): текст змінено без доказу паритету. Відмова."
        }
        $entries += [pscustomobject]@{
            Code = [string]$m.code; Kind = [string]$m.kind; Version = [string]$m.version; Level = [string]$m.level
            NumericMode = [string]$m.numericMode; CalendarMode = [string]$m.calendarMode; TraceLevel = [string]$m.traceLevel
            Publish = [bool]$m.publish; Text = $scriptBody; Sha = $sha
            LiveSha = $(if ($m.PSObject.Properties['live'] -and $m.live) { [string]$m.live.scriptHash } else { $null })
            UnitChanges = $(if ($m.PSObject.Properties['unitChanges']) { @($m.unitChanges) } else { @() })
        }
    }
    return , $entries
}

function Undo-LandScriptUnitChanges {
    <#
    ✎ §4c (в): текст script-live може відрізнятися від live ЛИШЕ оголошеними одиницями констант (маніфест `unitChanges`:
    const, from, to) - одиниця константи скрипта є лише розмірністю для перевірки, числа не змінюються. Повертає текст live:
    кожне `const <ім'я> : <to> =` -> `const <ім'я> : <from> =` рівно один раз; зміна { text, live } -
    літеральна заміна text -> live рівно раз (лише оголошене в маніфесті, з паритетом); інакше - виняток (зміна не та, що оголошена).
    #>
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Text, [object[]]$Changes = @())
    $result = $Text
    foreach ($c in @($Changes | Where-Object { $null -ne $_ })) {   # `if (...) { @() }` дає $null - це «без змін»
        if ($c.PSObject.Properties['live']) {
            # Оголошена зміна тексту (напр. `where row.key != "S3_9"`): `text` у репозиторії -> `live` рівно раз.
            $parts = $result -split [regex]::Escape([string]$c.text)
            if ($parts.Count -ne 2) { throw "Зміна тексту має бути в тексті рівно раз (знайдено $($parts.Count - 1)): $($c.text)" }
            $result = $parts[0] + [string]$c.live + $parts[1]
            continue
        }
        $to = 'const {0} : {1} =' -f $c.const, $c.to
        $parts = $result -split [regex]::Escape($to)
        if ($parts.Count -ne 2) { throw "Зміна одиниці $($c.const) -> $($c.to) має бути в тексті рівно раз (знайдено $($parts.Count - 1))." }
        $result = $parts[0] + ('const {0} : {1} =' -f $c.const, $c.from) + $parts[1]
    }
    return $result
}

function New-LandScriptPackage {
    <#
    Пакет ecr-methodology-package версії 2 (POST /api/v1/methodologies/package/import) з елементів маніфесту.
    -Tests: код методології -> масив @{ code; input (об'єкт); expected (об'єкт); tolerance (decimal) } - тести золотого
    набору будуються на стенді (Id документа й записів довідників - локальні), тож у файлах їх немає.
    #>
    param([Parameter(Mandatory)][object[]]$Items, [hashtable]$Tests = @{}, [hashtable]$Substances = @{})
    $list = @()
    foreach ($i in $Items) {
        # Склад речовин (довідник, код запису) - пакет v2 `content.substances`: той самий код речовини буває в кількох довідниках.
        $subs = $null
        if ($Substances.ContainsKey($i.Code) -and @($Substances[$i.Code]).Count -gt 0) {
            $subs = @(foreach ($s in @($Substances[$i.Code])) { [ordered]@{ registry = [string]$s.registry; entry = [string]$s.entry } })
        }
        $cases = @()
        if ($Tests.ContainsKey($i.Code)) {
            foreach ($t in @($Tests[$i.Code])) { $cases += [ordered]@{ code = [string]$t.code; input = $t.input; expected = $t.expected; tolerance = [decimal]$t.tolerance } }
        }
        $list += [ordered]@{
            code = $i.Code; name = [ordered]@{ en = $i.Code }; kind = $i.Kind; group = $null; rowActivityFilter = $null; includedAsLibrary = $false
            content = [ordered]@{
                version = $i.Version; status = $(if ($i.Publish) { 'Published' } else { 'Draft' }); level = $i.Level; numericMode = $i.NumericMode; calendarMode = $i.CalendarMode
                traceLevel = $i.TraceLevel; scriptText = $i.Text; scriptHash = $i.Sha; imports = @(); tests = $cases; notTransferred = $null; substances = $subs
            }
        }
    }
    return [ordered]@{ format = 'ecr-methodology-package'; version = 2; exportedAt = $null; productVersion = $null; methodologies = $list }
}

function Read-LandScriptLiveTests {
    <#
    script-live/tests.json (tools/land/Export-LandScriptLiveTests.ps1: золотий набір і склад речовин live-версій, текст яких =
    маніфест) -> хеш «код методології -> @{ Substances; Tests }». Немає файла чи не той формат - виняток.
    ✎ 14.12 (рішення людини: реальних значень ECR/live у публічному git немає): у репозиторії лише синтетичні тести (SYN_/PARITY_) -
    tests.json і tests-synthetic.json (написані руками); реальні (LEG* тощо) - -Extra, локальний файл поза git; тести дописуються.
    #>
    param([Parameter(Mandatory)][string]$Dir, [string[]]$Extra = @())
    $file = Join-Path $Dir 'tests.json'
    if (-not (Test-Path -LiteralPath $file)) { throw "Немає $file (тести й склад речовин script-live; tools/land/Export-LandScriptLiveTests.ps1)." }
    $map = @{}
    $files = @($file) + @(Join-Path $Dir 'tests-synthetic.json' | Where-Object { Test-Path -LiteralPath $_ }) + @($Extra | Where-Object { $_ })
    foreach ($f in $files) {
        if (-not (Test-Path -LiteralPath $f)) { throw "Немає $f." }
        $j = Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json
        if ([string]$j.format -ne 'ecr-builder-script-live-tests') { throw "$f - не той формат ('$($j.format)')." }
        foreach ($m in @($j.methodologies)) {
            $mcode = [string]$m.code
            if ($map.ContainsKey($mcode)) { $map[$mcode].Tests = @($map[$mcode].Tests) + @($m.tests | Where-Object { $_ }) }
            else { $map[$mcode] = [pscustomobject]@{ Substances = @($m.substances | Where-Object { $_ }); Tests = @($m.tests | Where-Object { $_ }) } }
        }
    }
    return $map
}

function Test-LandSyntheticTestCode {
    <#
    ✎ 14.12: у git - лише синтетичні тести; код SYN_*/PARITY_* - синтетичний, решта (LEG* = реальні значення live/ECR) - поза git.
    ✎ 16.12: тест методології, що читає інший документ (DOCVALUE - склад HSE400 live), синтетичним не є: очікування пораховано
    на реальних даних, навіть якщо входи синтетичні (-ScriptText - текст методології). Аргумент-число з > 6 знаками після коми
    (-Test; напр. Vddg PARITY_1 C12_02) - значення рядка live, не написане руками: теж поза git.
    #>
    param([Parameter(Mandatory)][string]$Code, [string]$ScriptText = '', $Test = $null)
    if ($Code -cnotmatch '^(SYN_|PARITY_)' -or $ScriptText -match '\bDOCVALUE\s*\(') { return $false }
    if ($null -ne $Test -and $null -ne $Test.input) {
        foreach ($a in @($Test.input.arguments | Where-Object { $_ })) {
            $v = $a.value
            if ($v -is [double] -or $v -is [decimal] -or $v -is [float]) {
                $txt = ([decimal]$v).ToString([Globalization.CultureInfo]::InvariantCulture)
                if ($txt.Contains('.') -and $txt.Split('.')[1].Length -gt 6) { return $false }
            }
        }
    }
    return $true
}

function ConvertTo-LandStandTestCase {
    <#
    Переносний тест tests.json -> тест цього стенда: documentTemplate -> documentId документа шаблону збирача, periodKey -> рік
    стенда (місяць той самий), arguments[].entry { registry, code } -> entryId через -ResolveEntry (registry, code), arguments[].valueEntry -> value (Id запису
    числом, як його дає розрахункова колонка); ключ очікування
    `вихід@<довідник>:<код>` -> `вихід@<Id запису>` тим самим -ResolveEntry.
    Документ іншого шаблону або відсутній - виняток (тест без документа на стенді нічого б не перевірив).
    #>
    param([Parameter(Mandatory)]$Test, [Parameter(Mandatory)][string]$TemplateCode, [int]$DocumentId, [Parameter(Mandatory)][int]$Year,
        [Parameter(Mandatory)][scriptblock]$ResolveEntry)
    $out = [ordered]@{}
    foreach ($p in $Test.input.PSObject.Properties) {
        if ($p.Name -eq 'documentTemplate') {
            if ([string]$p.Value -ne $TemplateCode) { throw "Тест $($Test.code): документ шаблону '$($p.Value)', а збирач будує '$TemplateCode'." }
            if (-not $DocumentId) { throw "Тест $($Test.code): немає документа шаблону $TemplateCode (спершу -Stage Documents)." }
            $out['documentId'] = $DocumentId
        }
        elseif ($p.Name -eq 'periodKey' -and $null -ne $p.Value) {
            $out['periodKey'] = [ordered]@{ value = ($Year * 100 + ([int]$p.Value.value % 100)) }
        }
        elseif ($p.Name -eq 'arguments') {
            $list = @()
            foreach ($a in @($p.Value)) {
                $h = [ordered]@{}
                foreach ($q in $a.PSObject.Properties) {
                    if ($q.Name -eq 'entry') { if ($null -ne $q.Value) { $h['entryId'] = & $ResolveEntry ([string]$q.Value.registry) ([string]$q.Value.code) } }
                    elseif ($q.Name -eq 'valueEntry') { $h['value'] = & $ResolveEntry ([string]$q.Value.registry) ([string]$q.Value.code) }
                    else { $h[$q.Name] = $q.Value }
                }
                $list += $h
            }
            $out['arguments'] = $list
        }
        else { $out[$p.Name] = $p.Value }
    }
    # Ключ очікування `вихід@<довідник>:<код запису>` -> `вихід@<Id запису стенда>` (GoldenSet.SubstanceSeparator).
    $expected = [ordered]@{}
    foreach ($p in $Test.expected.PSObject.Properties) {
        $m = [regex]::Match($p.Name, '^(?<out>[^@]+)@(?<reg>[^:@]+):(?<code>.+)$')
        $key = if ($m.Success) { '{0}@{1}' -f $m.Groups['out'].Value, (& $ResolveEntry $m.Groups['reg'].Value $m.Groups['code'].Value) } else { $p.Name }
        $expected[$key] = $p.Value
    }
    return @{ code = [string]$Test.code; input = $out; expected = $expected; tolerance = [decimal]$Test.tolerance }
}
