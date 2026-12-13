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

    It 'маніфести репозиторію читаються (SHA усіх текстів збігаються)' {
        . (Join-Path (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path 'tools/land/LandScriptPackage.Lib.ps1')
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        $land = Read-LandScriptManifest -Dir (Join-Path $root 'docs/delivery/reference-data/land-template/script')
        if (@($land | Where-Object { $_.Publish }).Count -ne 9) { throw "Land: опублікованих текстів $(@($land | Where-Object { $_.Publish }).Count), очікувалось 9" }
        if (@($land)[0].Kind -ne 'Library') { throw 'Land: бібліотека Common має йти першою' }
    }

    It 'етапи правки формульних чернеток відмовляють до будь-якої дії' {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'tools/land/Build-LandTemplate.ps1'), [ref]$null, [ref]$null)
        $assign = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$FormulaDraftStages' }, $true) | Select-Object -First 1
        if ($null -eq $assign) { throw 'немає $FormulaDraftStages' }
        foreach ($s in 'LandParity', 'CompositionMass', 'OptionalArguments', 'BranchGate', 'LegacyRules') { if ($assign.Right.Extent.Text -notmatch "'$s'") { throw "етап $s не відхиляється" } }
        $main = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.ScriptBlockExpressionAst] -and $n.Extent.Text -match "Want 'Accounts'" }, $true) | Select-Object -First 1
        if ($assign.Extent.StartOffset -gt $main.Extent.StartOffset) { throw 'відмова має стояти ДО запуску етапів' }
    }
}
