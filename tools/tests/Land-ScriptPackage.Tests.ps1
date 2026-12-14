<#
    Pester (3/5 сумісний синтаксис без `Should`): tools/land/LandScriptPackage.Lib.ps1 (integ-ms-builders-script, P-1124-1).
    SHA тексту = ScriptCompiler.Hash сервера (CRLF -> LF, UTF-8 без BOM); маніфест паритету відмовляє правленому тексту;
    пакет v2 несе текст, хеш і тести; збирачі (Land, HSE400) беруть тексти лише з маніфесту і не мають формульного рушія.
#>

Describe 'LandScriptPackage.Lib' {
    BeforeAll {
        $script:repo = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $script:repo 'tools/land/LandScriptPackage.Lib.ps1')
    }

    It 'SHA не залежить від CRLF і збігається з SHA-256 UTF-8 тексту з LF' {
        . (Join-Path (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path 'tools/land/LandScriptPackage.Lib.ps1')
        $a = Get-LandScriptSha -Text "rows from T;`r`noutput X = 1;`r`n"
        $b = Get-LandScriptSha -Text "rows from T;`noutput X = 1;`n"
        if ($a -ne $b) { throw 'CRLF змінює SHA' }
        # SHA-256("abc") - відомий вектор
        if ((Get-LandScriptSha -Text 'abc') -ne 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad') { throw 'не SHA-256 UTF-8' }
    }

    It 'маніфест: текст із правильним SHA читається, правлений - відмова з іменем файла' {
        . (Join-Path (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path 'tools/land/LandScriptPackage.Lib.ps1')
        $dir = Join-Path ([IO.Path]::GetTempPath()) ('lsp-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        try {
            $text = "// M`nrows from T;`n"
            [IO.File]::WriteAllText((Join-Path $dir 'M.ecrs'), $text, (New-Object Text.UTF8Encoding($false)))
            $manifest = @{ methodologies = @(@{ code = 'M'; kind = 'DataDriven'; version = 'V1'; level = 'Configuration'; numericMode = 'Legacy'
                        calendarMode = 'Actual'; traceLevel = 'ErrorsOnly'; publish = $true; file = 'M.ecrs'; sha256 = (Get-LandScriptSha -Text $text) }) }
            [IO.File]::WriteAllText((Join-Path $dir 'parity-verified.json'), ($manifest | ConvertTo-Json -Depth 5))
            $items = Read-LandScriptManifest -Dir $dir
            if ($items.Count -ne 1 -or $items[0].Code -ne 'M' -or $items[0].Text -ne $text -or -not $items[0].Publish) { throw 'елемент маніфесту' }

            [IO.File]::WriteAllText((Join-Path $dir 'M.ecrs'), $text.Replace('T;', 'T2;'), (New-Object Text.UTF8Encoding($false)))
            $err = $null
            try { $null = Read-LandScriptManifest -Dir $dir } catch { $err = [string]$_ }
            if (-not $err -or $err -notmatch 'M\.ecrs' -or $err -notmatch 'паритету') { throw "правлений текст не відхилено: $err" }
        }
        finally { Remove-Item -Recurse -Force $dir }
    }

    It 'пакет v2: формат, хеш, тести; бібліотека без тестів' {
        . (Join-Path (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path 'tools/land/LandScriptPackage.Lib.ps1')
        $items = @(
            [pscustomobject]@{ Code = 'Lib'; Kind = 'Library'; Version = 'V1'; Level = 'Configuration'; NumericMode = 'Legacy'; CalendarMode = 'Actual'; TraceLevel = 'ErrorsOnly'; Publish = $false; Text = 'var A = 1;'; Sha = (Get-LandScriptSha -Text 'var A = 1;') },
            [pscustomobject]@{ Code = 'M'; Kind = 'DataDriven'; Version = 'V1'; Level = 'Configuration'; NumericMode = 'Legacy'; CalendarMode = 'Actual'; TraceLevel = 'ErrorsOnly'; Publish = $true; Text = 'rows from T;'; Sha = (Get-LandScriptSha -Text 'rows from T;') })
        $pkg = New-LandScriptPackage -Items $items -Tests @{ M = @(@{ code = 'GOLD_P1'; input = @{ documentId = 5 }; expected = @{ X = 1 }; tolerance = '0.001' }) }
        if ($pkg.format -ne 'ecr-methodology-package' -or $pkg.version -ne 2) { throw 'формат' }
        $m = @($pkg.methodologies)
        if ($m.Count -ne 2 -or $m[0].code -ne 'Lib' -or $m[0].kind -ne 'Library' -or @($m[0].content.tests).Count -ne 0) { throw 'бібліотека' }
        if ($m[1].content.scriptHash -ne $items[1].Sha -or $m[1].content.scriptText -ne 'rows from T;' -or $m[1].content.status -ne 'Published') { throw 'текст/хеш/стан' }
        $t = @($m[1].content.tests)
        if ($t.Count -ne 1 -or $t[0].code -ne 'GOLD_P1' -or $t[0].tolerance -ne [decimal]'0.001' -or $t[0].input.documentId -ne 5) { throw 'тест' }
        $json = $pkg | ConvertTo-Json -Depth 12 -Compress
        if ($json -notmatch '"input":\{"documentId":5\}') { throw "тест має бути JSON-об'єктом, а не рядком: $json" }
    }

    It 'склад речовин у пакеті; переносний тест -> тест стенда; зняття оголошених одиниць' {
        . (Join-Path (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path 'tools/land/LandScriptPackage.Lib.ps1')
        $items = @([pscustomobject]@{ Code = 'M'; Kind = 'DataDriven'; Version = 'V1'; Level = 'Configuration'; NumericMode = 'Legacy'; CalendarMode = 'Actual'; TraceLevel = 'ErrorsOnly'; Publish = $true; Text = 'rows from T;'; Sha = (Get-LandScriptSha -Text 'rows from T;') })
        $pkg = New-LandScriptPackage -Items $items -Tests @{} -Substances @{ M = @(@{ registry = 'LAND_AIR_SUBSTANCE'; entry = 'E301' }) }
        $sub = @(@($pkg.methodologies)[0].content.substances)
        if ($sub.Count -ne 1 -or $sub[0].registry -ne 'LAND_AIR_SUBSTANCE' -or $sub[0].entry -ne 'E301') { throw 'склад речовин' }
        if ($null -ne (New-LandScriptPackage -Items $items -Tests @{}).methodologies[0].content.substances) { throw 'без складу - null' }

        $t = '{"code":"P1","input":{"documentTemplate":"LAND_UI","periodKey":{"value":202604},"arguments":[{"name":"F","entry":{"registry":"R","code":"C1"}},{"name":"V","value":2},{"name":"N","valueString":"No","valueEntry":{"registry":"R","code":"C1"}}]},"expected":{"X":1,"Y@R:C1":2},"tolerance":0.001}' | ConvertFrom-Json
        $c = ConvertTo-LandStandTestCase -Test $t -TemplateCode 'LAND_UI' -DocumentId 7 -Year 2027 -ResolveEntry { param($r, $k) if ($r -eq 'R' -and $k -eq 'C1') { 42 } else { throw 'запис' } }
        if ($c.input.documentId -ne 7 -or $c.input.periodKey.value -ne 202704 -or $c.input.arguments[0].entryId -ne 42 -or $c.input.arguments[0].Contains('entry') -or $c.input.arguments[1].value -ne 2 -or $c.expected['Y@42'] -ne 2 -or $c.expected['X'] -ne 1) { throw 'перенесення тесту' }
        if ($c.input.arguments[2].value -ne 42 -or $c.input.arguments[2].Contains('valueEntry') -or $c.input.arguments[2].valueString -ne 'No') { throw 'valueEntry -> value (Id запису стенда)' }
        $threw = $false; try { ConvertTo-LandStandTestCase -Test $t -TemplateCode 'OTHER' -DocumentId 7 -Year 2027 -ResolveEntry { 1 } | Out-Null } catch { $threw = $true }
        if (-not $threw) { throw 'чужий шаблон має бути відмовою' }

        $ch = @([pscustomobject]@{ const = 'C'; from = 'one'; to = 'mg_per_s' })
        if ((Undo-LandScriptUnitChanges -Text 'const C : mg_per_s = 0.013;' -Changes $ch) -ne 'const C : one = 0.013;') { throw 'зняття одиниці' }
        if ((Undo-LandScriptUnitChanges -Text 'x' -Changes $null) -ne 'x') { throw 'без змін' }
        $tx = @([pscustomobject]@{ text = "rows from T`n    where row.key != `"S3_9`"`n"; live = "rows from T`n" })
        if ((Undo-LandScriptUnitChanges -Text "rows from T`n    where row.key != `"S3_9`"`n;" -Changes $tx) -ne "rows from T`n;") { throw 'зміна тексту' }
        $threw = $false; try { Undo-LandScriptUnitChanges -Text 'const C : one = 1;' -Changes $ch | Out-Null } catch { $threw = $true }
        if (-not $threw) { throw 'неоголошена зміна має бути відмовою' }
    }

    It '14.12: реальні тести - окремим файлом поза git, синтетичні - tests.json + tests-synthetic.json' {
        . (Join-Path (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path 'tools/land/LandScriptPackage.Lib.ps1')
        $d = Join-Path ([IO.Path]::GetTempPath()) ('ecr-live-' + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $d | Out-Null
        try {
            $fmt = 'ecr-builder-script-live-tests'
            @{ format = $fmt; methodologies = @(@{ code = 'M'; substances = @(@{ registry = 'R'; entry = 'E1' }); tests = @(@{ code = 'PARITY_1' }) }) } | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $d 'tests.json') -Encoding UTF8
            @{ format = $fmt; methodologies = @(@{ code = 'N'; substances = @(); tests = @(@{ code = 'SYN_V1' }) }) } | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $d 'tests-synthetic.json') -Encoding UTF8
            $real = Join-Path $d 'real.json'
            @{ format = $fmt; methodologies = @(@{ code = 'M'; substances = @(); tests = @(@{ code = 'LEG01' }) }) } | ConvertTo-Json -Depth 8 | Set-Content $real -Encoding UTF8
            $a = Read-LandScriptLiveTests -Dir $d
            if (@($a['M'].Tests).Count -ne 1 -or @($a['N'].Tests).Count -ne 1) { throw 'без реальних: 1 + 1 синтетичний' }
            $b = Read-LandScriptLiveTests -Dir $d -Extra @($real)
            if (@($b['M'].Tests | ForEach-Object { $_.code }) -join ',' -ne 'PARITY_1,LEG01' -or @($b['M'].Substances).Count -ne 1) { throw 'реальні дописуються до тестів, склад - з tests.json' }
            $threw = $false; try { Read-LandScriptLiveTests -Dir $d -Extra @((Join-Path $d 'none.json')) | Out-Null } catch { $threw = $true }
            if (-not $threw) { throw 'відсутній -Extra - відмова' }
        }
        finally { Remove-Item -Recurse -Force $d }
        if (-not (Test-LandSyntheticTestCode 'SYN_V1') -or -not (Test-LandSyntheticTestCode 'PARITY_3') -or (Test-LandSyntheticTestCode 'LEG13_202606_N3') -or (Test-LandSyntheticTestCode 'syn_v1')) { throw 'синтетичні коди' }
        if (Test-LandSyntheticTestCode -Code 'PARITY_1' -ScriptText 'output X : one = DOCVALUE("HSE400", "P", "I");') { throw 'DOCVALUE - очікування на реальних даних' }
        if (-not (Test-LandSyntheticTestCode -Code 'PARITY_1' -ScriptText 'output X : one = row.A * 2;')) { throw 'без DOCVALUE - синтетичний' }
        $liveRow = '{"code":"PARITY_1","input":{"arguments":[{"argumentCode":"Vddg","value":12.3456789012}]}}' | ConvertFrom-Json
        $handRow = '{"code":"PARITY_1","input":{"arguments":[{"argumentCode":"Vddg","value":13.5},{"argumentCode":"S","value":null}]}}' | ConvertFrom-Json
        if (Test-LandSyntheticTestCode -Code 'PARITY_1' -Test $liveRow) { throw 'значення рядка live (> 6 знаків) - не синтетичне' }
        if (-not (Test-LandSyntheticTestCode -Code 'PARITY_1' -Test $handRow)) { throw 'написане руками число - синтетичне' }
    }

    It 'маніфести репозиторію читаються (SHA усіх текстів збігаються)' {
        . (Join-Path (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path 'tools/land/LandScriptPackage.Lib.ps1')
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        $land = Read-LandScriptManifest -Dir (Join-Path $root 'docs/delivery/reference-data/land-template/script')
        $hse = Read-LandScriptManifest -Dir (Join-Path $root 'tools/hse400/script')
        if (@($land | Where-Object { $_.Publish }).Count -ne 11) { throw "Land: опублікованих текстів $(@($land | Where-Object { $_.Publish }).Count), очікувалось 11" }
        if (@($land)[0].Kind -ne 'Library') { throw 'Land: бібліотека Common має йти першою' }
        if (@($hse).Count -ne 1 -or @($hse)[0].Level -ne 'Module') { throw 'HSE400: один текст рівня Module' }
    }
}
