# tools/tests/Land-ScriptLive.Tests.ps1
# integ-ms-builders-script-2 (P-1124-1, людина 13.12 варіант A; 24.11 «без втрат»): тексти C08..C12 у
# docs/delivery/reference-data/land-template/script-live — рівно live (SHA = маніфест = live ScriptHash), кожна методологія
# моделі шаблону має джерело без формульного API (пакет AF або script-live), і звіт паритету покриває кожен текст маніфесту.
Describe 'Land script-live manifest' {
    BeforeAll {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        $ref = Join-Path $root 'docs/delivery/reference-data/land-template'
        $dir = Join-Path $ref 'script-live'
        $manifest = Get-Content -LiteralPath (Join-Path $dir 'parity-verified.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $report = Get-Content -LiteralPath (Join-Path $dir 'parity-report.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        function Get-Sha([string]$Text) {
            $n = $Text.Replace("`r`n", "`n").Replace("`r", "`n")
            $sha = [Security.Cryptography.SHA256]::Create()
            try { return (-join ($sha.ComputeHash((New-Object Text.UTF8Encoding($false)).GetBytes($n)) | ForEach-Object { $_.ToString('x2') })) } finally { $sha.Dispose() }
        }
    }

    It 'every text matches its manifest SHA and the live ScriptHash (declared constant units aside)' {
        . (Join-Path $root 'tools/land/LandScriptPackage.Lib.ps1')
        foreach ($m in @($manifest.methodologies)) {
            $text = [IO.File]::ReadAllText((Join-Path $dir ([string]$m.file)), [Text.Encoding]::UTF8)
            Get-Sha $text | Should -Be ([string]$m.sha256) -Because ([string]$m.file)
            # ✎ §4c (в): лише оголошені одиниці констант (unitChanges) можуть відрізняти текст від live; без них - рівно live.
            $changes = if ($m.PSObject.Properties['unitChanges']) { @($m.unitChanges) } else { @() }
            Get-Sha (Undo-LandScriptUnitChanges -Text $text -Changes $changes) | Should -Be ([string]$m.live.scriptHash) -Because "$($m.code): text must stay the live text"
        }
    }

    It 'tests.json covers every manifest methodology with golden tests; documents and records are portable codes' {
        . (Join-Path $root 'tools/land/LandScriptPackage.Lib.ps1')
        $tests = Read-LandScriptLiveTests -Dir $dir
        foreach ($m in @($manifest.methodologies)) {
            $t = $tests[[string]$m.code]
            $t | Should -Not -BeNullOrEmpty -Because "$($m.code) must be in tests.json"
            # ✎ 16.12: methodologies reading DOCVALUE (live HSE400 composition) keep their golden set only outside git (-RealTestsFile).
            $text = [IO.File]::ReadAllText((Join-Path $dir $m.file), [Text.Encoding]::UTF8)
            if ($text -match '\bDOCVALUE\s*\(') { @($t.Tests).Count | Should -Be 0 -Because "$($m.code): golden set on real data stays out of git" }
            # ECW_C12_02: its only live case carries live row values (Vddg etc.) - also outside git.
            elseif ([string]$m.code -ne 'ECW_C12_02') { @($t.Tests).Count | Should -BeGreaterThan 0 -Because "$($m.code): publishing needs a golden set" }
            foreach ($tc in @($t.Tests)) {
                $tc.input.PSObject.Properties['documentId'] | Should -BeNullOrEmpty -Because "$($m.code)/$($tc.code): no stand Id"
                @($tc.input.arguments | Where-Object { $_.PSObject.Properties['entryId'] }) | Should -BeNullOrEmpty -Because "$($m.code)/$($tc.code): no record Id"
                @($tc.expected.PSObject.Properties.Name | Where-Object { $_ -match '@\d+$' }) | Should -BeNullOrEmpty -Because "$($m.code)/$($tc.code): no substance Id in expected keys"
            }
        }
    }

    It 'every methodology of the template model has a source without the formula API' {
        $model = Get-Content -LiteralPath (Join-Path $ref 'land-template.model.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $wanted = @(foreach ($sh in @($model.sheets)) { foreach ($tb in @($sh.tables)) { if ($tb.PSObject.Properties['calc'] -and $tb.calc) { @($tb.calc.methodologies) } } }) | Sort-Object -Unique
        $af = @((Get-Content -LiteralPath (Join-Path $ref 'af-land-package.json') -Raw -Encoding UTF8 | ConvertFrom-Json).methodologies | ForEach-Object { [string]$_.name })
        $live = @($manifest.methodologies | ForEach-Object { [string]$_.code })
        @($wanted).Count | Should -BeGreaterThan 0
        @($wanted | Where-Object { $af -notcontains $_ -and $live -notcontains $_ }) | Should -BeNullOrEmpty
        @($live | Where-Object { $af -contains $_ }) | Should -BeNullOrEmpty -Because 'one source per methodology'
        @($live | Where-Object { $wanted -notcontains $_ }) | Should -BeNullOrEmpty -Because 'no text without a template table'
    }

    It 'the parity report proves every manifest text: identity, 12 months, values, rules covered, no number differences, stored live results reproduced' {
        $byCode = @{}
        foreach ($r in @($report.methodologies)) { $byCode[[string]$r.code] = $r }
        foreach ($m in @($manifest.methodologies)) {
            $r = $byCode[[string]$m.code]
            $r | Should -Not -BeNullOrEmpty -Because "$($m.code) must be in parity-report.json"
            [string]$r.scriptSha256 | Should -Be ([string]$m.sha256) -Because "$($m.code): report is for another text"
            [bool]$r.identityWithLive | Should -Be $true
            [int]$r.months | Should -Be 12
            [long]$r.values | Should -BeGreaterThan 0
            @($r.uncovered).Count | Should -Be 0
            [long]$r.numberDifferences | Should -Be 0 -Because "$($m.code): where both engines compute, numbers must be equal"
            [long]$r.unexplained | Should -Be 0 -Because "$($m.code): every mismatch must sit on a row where the old engine failed"
            [long]$r.storedVsScript | Should -Be 0 -Because "$($m.code): stored live results must be reproduced by the text"
            [string]$r.proof | Should -Not -BeNullOrEmpty
            if ([long]$r.mismatches -gt 0) {
                [long]$r.storedValues | Should -BeGreaterThan 0 -Because "$($m.code): old engine fails on some rows, stored live results are the reference"
                @($r.oldEngineCauses.PSObject.Properties).Count | Should -BeGreaterThan 0
            }
        }
    }
}
