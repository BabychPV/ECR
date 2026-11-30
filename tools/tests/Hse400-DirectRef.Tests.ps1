# tools/tests/Hse400-DirectRef.Tests.ps1
# hse400-direct-ref P3 (AC-2, AC-6, AC-7, AC-12, AC-13, AC-19): the converter of REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', ...))
# to DOCVALUE('HSE400', table, row). Pester 3/5 compatible (no Should). No network: Invoke-Ecr is an in-memory server.

Describe 'hse400-direct-ref: conversion of one text' {
    BeforeAll {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $root 'tools/hse400-direct-ref/Hse400DirectRef.Lib.ps1')
        function New-TestSources {
            $rows = @('Density20', 'H2S_mass', 'Vddg')
            return @([pscustomobject]@{ code = 'HSE400'; tables = @(
                        [pscustomobject]@{ code = 'FG_HMB'; rows = $rows }, [pscustomobject]@{ code = 'FG_Internal'; rows = $rows }) })
        }
        $script:Catalog = New-DirectRefCatalog -Sources (New-TestSources) -SourceTemplate 'HSE400' `
            -Prefixes @('FG_HMB', 'FG_Internal') -Indicators @('H2S_mass')
        function Convert-F([string]$Text, $Month = 3) { Convert-DirectRefText -Text $Text -Dialect Formula -ColumnMonth $Month -Catalog $script:Catalog }
        function Convert-S([string]$Text) { Convert-DirectRefText -Text $Text -Dialect Script -Catalog $script:Catalog }
        function Assert-Refused($Result, [string]$Code) {
            if (@($Result.Refusals).Count -eq 0) { throw "nothing refused, expected $Code; text: $($Result.Text)" }
            if (@($Result.Refusals | ForEach-Object { $_.Code }) -notcontains $Code) { throw "expected $Code, got: $(@($Result.Refusals | ForEach-Object { $_.Code + ': ' + $_.Detail }) -join '; ')" }
            if ($null -ne $Result.Text) { throw 'a refused text must not be returned' }
        }
        function Assert-Text($Result, [string]$Expected) {
            if (@($Result.Refusals).Count -gt 0) { throw "refused: $(@($Result.Refusals | ForEach-Object { $_.Code + ': ' + $_.Detail }) -join '; ')" }
            if ($Result.Text -cne $Expected) { throw "got:      $($Result.Text)`nexpected: $Expected" }
        }
        $script:F = "REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, 3, REGFIELD(REGFIND('LAND_HSE400_STREAM', [TypeOfFuel]), 'PREFIX'), 'Density20'), 'VALUE')"
        $script:S = 'REGFIELD(REGFIND("LAND_HSE400_COMPOSITION", period.Year, period.Month, REGFIELD(REGFIND("LAND_HSE400_STREAM", row.X), "PREFIX"), REGFIELD(REGFIND("LAND_HSE400_SUBSTANCE", CURRENT_SUBSTANCE()), "INDICATOR")), "VALUE")'
    }

    It 'a formula of a month column: year and month go, table and row stay as written' {
        $r = Convert-F $F
        Assert-Text $r "DOCVALUE('HSE400', REGFIELD(REGFIND('LAND_HSE400_STREAM', [TypeOfFuel]), 'PREFIX'), 'Density20')"
        if ($r.Calls -ne 1) { throw "calls $($r.Calls)" }
        if ($r.Text -match 'Year|Month|Sequence') { throw 'the human rule: no year, no month in the text' }
    }

    It 'a nested call (T3_00 guard) converts in place, the rest of the text is untouched byte for byte' {
        $guard = "REGFIELD([Land_TypeFuel], 'NAME') = NULL ? NULL : ((REGFIELD([Land_TypeFuel], 'NAME') = 'It''s, (odd' OR [A] = 1) ? NULL : "
        $call = "REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, 3, REGFIELD(REGFIND('LAND_HSE400_STREAM', REGFIELD([Land_TypeFuel], 'NAME')), 'PREFIX'), 'Vddg'), 'VALUE')"
        Assert-Text (Convert-F ($guard + $call + ')')) ($guard + "DOCVALUE('HSE400', REGFIELD(REGFIND('LAND_HSE400_STREAM', REGFIELD([Land_TypeFuel], 'NAME')), 'PREFIX'), 'Vddg'))")
    }

    It 'two calls in one text; spaces, line breaks and letter case of function names do not matter' {
        $odd = "regfield( RegFind('LAND_HSE400_COMPOSITION',[Period].Year ,3,`r`n 'FG_HMB','Vddg') , 'VALUE' )"
        $r = Convert-F ("$F + $odd")
        Assert-Text $r "DOCVALUE('HSE400', REGFIELD(REGFIND('LAND_HSE400_STREAM', [TypeOfFuel]), 'PREFIX'), 'Density20') + DOCVALUE('HSE400', 'FG_HMB', 'Vddg')"
        if ($r.Calls -ne 2) { throw "calls $($r.Calls)" }
    }

    It 'a script: period.Year / period.Month go, quotes stay double' {
        Assert-Text (Convert-S "output A : t = row.D * ($S / k);") 'output A : t = row.D * (DOCVALUE("HSE400", REGFIELD(REGFIND("LAND_HSE400_STREAM", row.X), "PREFIX"), REGFIELD(REGFIND("LAND_HSE400_SUBSTANCE", CURRENT_SUBSTANCE()), "INDICATOR")) / k);'
    }

    It 'a script of ECW_C12_01: the stream choice under the Fuel gas guard is a known shape' {
        $c = $S.Replace('REGFIELD(REGFIND("LAND_HSE400_STREAM", row.X), "PREFIX")', 'row.Land_Streams == "Fuel gas" ? "FG_Internal" : row.Land_Streams')
        $r = Convert-S ('output A : t = row.Land_Streams in ("Fuel gas") ? (Present[x] ? k : null) * ' + $c + ' : null;')
        Assert-Text $r 'output A : t = row.Land_Streams in ("Fuel gas") ? (Present[x] ? k : null) * DOCVALUE("HSE400", row.Land_Streams == "Fuel gas" ? "FG_Internal" : row.Land_Streams, REGFIELD(REGFIND("LAND_HSE400_SUBSTANCE", CURRENT_SUBSTANCE()), "INDICATOR")) : null;'
        Assert-Refused (Convert-S "output A : t = $c;") 'unknownShape'
        Assert-Refused (Convert-S ('output A : t = row.Land_Streams in ("Fuel gas") ? 1 : ' + $c + ';')) 'unknownShape'
    }

    It 'a text without the composition is returned unchanged with 0 calls (second run changes nothing)' {
        $once = (Convert-F $F).Text
        $r = Convert-F $once
        Assert-Text $r $once
        if ($r.Calls -ne 0) { throw "calls $($r.Calls)" }
    }

    It 'a quote or a bracket in a script comment does not break the reading' {
        Assert-Text (Convert-S "// don't (stop
/* it's ) */ output A : t = $S;") "// don't (stop
/* it's ) */ output A : t = DOCVALUE(`"HSE400`", REGFIELD(REGFIND(`"LAND_HSE400_STREAM`", row.X), `"PREFIX`"), REGFIELD(REGFIND(`"LAND_HSE400_SUBSTANCE`", CURRENT_SUBSTANCE()), `"INDICATOR`"));"
    }
    It 'the word in a comment is not a call but is still a leftover' {
        Assert-Refused (Convert-S "// LAND_HSE400_COMPOSITION`noutput A : t = 1;") 'leftover'
    }

    It 'STOP: month literal other than the MonthNumber of the column' { Assert-Refused (Convert-F $F 4) 'monthMismatch' }
    It 'STOP: the column is not a month column' { Assert-Refused (Convert-F $F $null) 'monthMismatch' }
    It 'STOP: a month that is not a literal in a formula' { Assert-Refused (Convert-F $F.Replace(', 3,', ', [Period].Sequence,')) 'unknownShape' }
    It 'STOP: a month that is not the period month in a script' { Assert-Refused (Convert-S $S.Replace('period.Month', '3')) 'unknownShape' }
    It 'STOP: a literal year in a formula' { Assert-Refused (Convert-F $F.Replace('[Period].Year', '2026')) 'yearNotPeriod' }
    It 'STOP: a shifted year in a formula' { Assert-Refused (Convert-F $F.Replace('[Period].Year', '[Period].Year - 1')) 'yearNotPeriod' }
    It 'STOP: a literal year in a script' { Assert-Refused (Convert-S $S.Replace('period.Year', '2026')) 'yearNotPeriod' }
    It 'STOP: another field than VALUE' { Assert-Refused (Convert-F $F.Replace("'VALUE'", "'MONTH'")) 'unknownShape' }
    It 'STOP: REGFIND without REGFIELD' { Assert-Refused (Convert-F "REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, 3, 'FG_HMB', 'Vddg') = NULL") 'unknownShape' }
    It 'STOP: another number of key arguments' { Assert-Refused (Convert-F "REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, 3, 'FG_HMB'), 'VALUE')") 'unknownShape' }
    It 'STOP: a table argument of an unknown shape' { Assert-Refused (Convert-F $F.Replace("REGFIELD(REGFIND('LAND_HSE400_STREAM', [TypeOfFuel]), 'PREFIX')", '[Stream]')) 'unknownShape' }
    It 'STOP: a row argument of an unknown shape' { Assert-Refused (Convert-F $F.Replace("'Density20'", '[Ind]')) 'unknownShape' }
    It 'STOP: a row literal the source does not have' { Assert-Refused (Convert-F $F.Replace("'Density20'", "'Density99'")) 'codeNotUnique' }
    It 'STOP: a table literal the source does not have' { Assert-Refused (Convert-F "REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, 3, '1-D1', 'Vddg'), 'VALUE')") 'codeNotUnique' }
    It 'STOP: an unclosed call or string' {
        Assert-Refused (Convert-F $F.Substring(0, $F.Length - 1)) 'unknownShape'
        Assert-Refused (Convert-F ($F + " + 'x")) 'unknownShape'
    }

    It 'catalog STOP: a stream prefix that is no table, a table twice, an indicator nowhere or twice; a gap of one table is only listed' {
        $one = { param($Sources, $Prefixes, $Indicators) @((New-DirectRefCatalog -Sources $Sources -SourceTemplate 'HSE400' -Prefixes $Prefixes -Indicators $Indicators).Refusals | ForEach-Object { $_.Code }) -join ',' }
        $ok = New-TestSources
        if ((& $one $ok @('FG_HMB') @('H2S_mass')) -ne '') { throw 'a good catalog is refused' }
        if ((& $one $ok @('FG_HMB', '1-D1') @()) -ne 'codeNotUnique') { throw 'unknown prefix accepted' }
        if ((& $one $ok @('FG_HMB') @('Nope_mass')) -ne 'codeNotUnique') { throw 'unknown indicator accepted' }
        $two = New-TestSources; $two[0].tables = @($two[0].tables) + @([pscustomobject]@{ code = 'fg_hmb'; rows = @('Vddg') })
        if ((& $one $two @('FG_HMB') @()) -ne 'codeNotUnique') { throw 'a table twice accepted' }
        $dup = New-TestSources; $dup[0].tables[0].rows = @('Vddg', 'vddg', 'H2S_mass')
        if ((& $one $dup @('FG_HMB') @()) -ne 'codeNotUnique') { throw 'a row twice accepted' }
        if ((& $one @() @('FG_HMB') @()) -ne 'wrongStart') { throw 'no source template accepted' }
        $gap = New-TestSources; $gap[0].tables[0].rows = @('Density20', 'Vddg')
        $c = New-DirectRefCatalog -Sources $gap -SourceTemplate 'HSE400' -Prefixes @('FG_HMB', 'FG_Internal') -Indicators @('H2S_mass')
        if (@($c.Refusals).Count -ne 0) { throw 'a gap of one table must not stop (it is #N/A today as well)' }
        if (($c.Gaps -join ';') -ne 'FG_HMB.H2S_mass') { throw "gaps: $($c.Gaps -join ';')" }
    }
}

Describe 'hse400-direct-ref: Preview / Apply / Rollback over the product API' {
    BeforeAll {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $root 'tools/hse400-direct-ref/Hse400DirectRef.Lib.ps1')
        $script:S = 'REGFIELD(REGFIND("LAND_HSE400_COMPOSITION", period.Year, period.Month, REGFIELD(REGFIND("LAND_HSE400_STREAM", row.X), "PREFIX"), REGFIELD(REGFIND("LAND_HSE400_SUBSTANCE", CURRENT_SUBSTANCE()), "INDICATOR")), "VALUE")'
        function New-F([int]$Month) { "REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, $Month, REGFIELD(REGFIND('LAND_HSE400_STREAM', [Stream]), 'PREFIX'), 'Vddg'), 'VALUE')" }
        function New-Col([int]$Id, [string]$Code, $Month, [string]$Expr) {
            [pscustomobject]@{ id = $Id; code = $Code; isMonthColumn = ($null -ne $Month); monthNumber = $Month; formulaExpression = $Expr; formulaDialect = 'Template' }
        }
        function Copy-Deep($o) { ConvertTo-Json -InputObject $o -Depth 20 -Compress | ConvertFrom-Json }
        function New-Json($Value) { if ($null -eq $Value) { return $null }; return (ConvertTo-Json -InputObject $Value -Depth 20 -Compress | ConvertFrom-Json) }

        # In-memory product API: one Land template (published v 1.0.21.0, id 24), HSE400 with one document in project 1,
        # document 96 on 24, one methodology M (V6 in use since 2024-01-06) and the kept binding.
        function Get-Mid($v) { if ($v.PSObject.Properties['mid']) { return [int]$v.mid }; return 7 }
        function New-Server([switch]$Two) {
            $periods = @(1..12 | ForEach-Object { [pscustomobject]@{ id = $_; periodKey = 202600 + $_; year = 2026; sequence = $_; periodEnd = ('2026-{0:00}-28' -f $_) } })
            $cols = @((New-Col 101 'Stream' $null ''), (New-Col 102 'Vddg_M01' 1 (New-F 1)), (New-Col 103 'Vddg_M02' 2 (New-F 2)), (New-Col 104 'Sum' $null '[Vddg_M01] + [Vddg_M02]'))
            $srv = @{
                Writes = New-Object System.Collections.ArrayList
                Versions = @([pscustomobject]@{ id = 23; version = '1.0.20.0'; status = 'Published' }, [pscustomobject]@{ id = 24; version = '1.0.21.0'; status = 'Published' })
                Structures = @{ 23 = @{ sheets = @(@{ code = 'S1'; tables = @(@{ id = 9; code = 'T9'; columns = @((New-Col 90 'Vddg_M01' 1 (New-F 1))); rows = @(); cellFormulas = @() }) }) }
                    24 = @{ sheets = @(@{ code = 'S1'; tables = @(@{ id = 10; code = 'T9'; columns = $cols; rows = @(); cellFormulas = @() }) }) } }
                Docs = @([pscustomobject]@{ id = 96; projectId = 1; templateCode = 'LAND_UI'; templateVersion = '1.0.21.0' }, [pscustomobject]@{ id = 98; projectId = 1; templateCode = 'HSE400'; templateVersion = '1.0.2.0' })
                Kind = 'Monthly'; Periods = $periods
                MVersions = @([pscustomobject]@{ id = 94; versionNumber = 'V6'; status = 'Published'; engine = 'Script'; level = 'Configuration'; effectiveFrom = '2024-01-06' })
                Scripts = @{ 84 = "// Methodology N, version V3`n// Effective from 2024-01-03`noutput B : t = $($script:S);"; 94 = "// Methodology M, version V6`n// Effective from 2024-01-06`noutput A : t = $($script:S);" }
                MFormulas = @([pscustomobject]@{ code = 'A'; expression = "REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, [Period].Sequence, 'FG_HMB', 'Vddg'), 'VALUE')" })
                Bindings = @([pscustomobject]@{ code = 'HSE400_LAND_COMPOSITION'; readFromDocument = $true; recalculateDependents = $true })
                DryRun = @{ canApply = $true; lostValues = 0; guardedValues = 0; lockedSheetsAffected = 0; lockedSheetsCarried = 2; refusals = @() }
                Prefixes = @('FG_HMB'); Indicators = @('H2S_mass'); Next = 25; Diagnostics = @(); DropPut = $false; NoMigrate = $false; FailPublishMid = 0; FailTemplatePublish = $false; Two = [bool]$Two
            }
            if ($Two) { $srv.MVersions += [pscustomobject]@{ id = 84; versionNumber = 'V3'; status = 'Published'; engine = 'Script'; level = 'Configuration'; effectiveFrom = '2024-01-03'; mid = 8 } }
            return $srv
        }
        function Reply($Status, $Json) { [pscustomobject]@{ Status = $Status; Json = (New-Json $Json); Text = [string](ConvertTo-Json -InputObject $Json -Depth 20 -Compress); Headers = @{} } }
        function Invoke-Ecr {
            param([string]$Method, [string]$Path, $Body = $null, [hashtable]$Headers = @{})
            $s = $script:Srv
            $dry = ($Path -like '*/migrate-version' -and $Method -eq 'POST' -and $Body.dryRun) -or $Path -like '*/script/validate'
            if ($Method -ne 'GET' -and -not $dry) { [void]$s.Writes.Add("$Method $Path") }
            switch -Regex ("$Method $Path") {
                '^GET /api/v1/templates\?' { return Reply 200 @{ items = @(@{ id = 1; code = 'LAND_UI' }, @{ id = 5; code = 'HSE400' }); nextCursor = $null } }
                '^GET /api/v1/templates/1/versions' { return Reply 200 @{ items = @($s.Versions); nextCursor = $null } }
                '^GET /api/v1/template-versions/(\d+)/structure' { return Reply 200 $s.Structures[[int]$Matches[1]] }
                '^POST /api/v1/template-versions/(\d+)/clone' {
                    $id = $s.Next; $s.Next++; $c = Copy-Deep $s.Structures[[int]$Matches[1]]
                    foreach ($t in $c.sheets[0].tables) { $t.id += 1000; foreach ($k in $t.columns) { $k.id += 1000 } }
                    $s.Structures[$id] = $c; $s.Versions += [pscustomobject]@{ id = $id; version = $Body.newVersion; status = 'Draft' }
                    return Reply 201 @{ versionId = $id }
                }
                '^PUT /api/v1/template-versions/(\d+)/tables/(\d+)/formulas/column/(\d+)' {
                    if ($s.DropPut) { return Reply 200 @{} }
                    foreach ($t in $s.Structures[[int]$Matches[1]].sheets[0].tables) { foreach ($k in $t.columns) { if ($k.id -eq [int]$Matches[3]) { $k.formulaExpression = $Body.expression } } }
                    return Reply 200 @{ id = 1 }
                }
                '^POST /api/v1/template-versions/(\d+)/publish' { if ($s.FailTemplatePublish) { return Reply 500 @{} }; foreach ($v in $s.Versions) { if ($v.id -eq [int]$Matches[1]) { $v.status = 'Published' } }; return Reply 204 $null }
                '^GET /api/v1/documents\?' { return Reply 200 @{ items = @($s.Docs); nextCursor = $null } }
                '^GET /api/v1/projects/(\d+)/periods' { return Reply 200 @{ projectId = 1; periodKind = $s.Kind; periods = @($s.Periods) } }
                '^POST /api/v1/documents/96/migrate-version' {
                    if ($Body.dryRun) { return Reply 200 $s.DryRun }
                    $to = $s.Versions | Where-Object { $_.id -eq $Body.targetVersionId }; foreach ($d in $s.Docs) { if ($d.id -eq 96 -and -not $s.NoMigrate) { $d.templateVersion = $to.version } }
                    return Reply 200 @{ applied = $true }
                }
                '^GET /api/v1/expressions/metadata' { return Reply 200 @{ sources = @(@{ code = 'HSE400'; tables = @(@{ code = 'FG_HMB'; rows = @('Vddg', 'H2S_mass') }) }) } }
                '^GET /api/v1/registries/LAND_HSE400_STREAM/rows' { return Reply 200 @{ items = @($s.Prefixes | ForEach-Object { @{ code = $_; values = @{ PREFIX = @{ value = $_ } } } }); nextCursor = $null } }
                '^GET /api/v1/registries/LAND_HSE400_SUBSTANCE/rows' { return Reply 200 @{ items = @($s.Indicators | ForEach-Object { @{ code = $_; values = @{ INDICATOR = @{ value = $_ } } } }); nextCursor = $null } }
                '^GET /api/v1/registries/LAND_HSE400_COMPOSITION/rows' { return Reply 200 @{ items = @(); nextCursor = $null } }
                '^GET /api/v1/document-source-bindings' { return Reply 200 @($s.Bindings) }
                '^GET /api/v1/methodologies$' { if ($s.Two) { return Reply 200 @(@{ id = 7; code = 'M' }, @{ id = 8; code = 'N' }) }; return Reply 200 @(@{ id = 7; code = 'M' }) }
                '^GET /api/v1/methodologies/(7|8)/versions$' { $mid = [int]$Matches[1]; return Reply 200 @($s.MVersions | Where-Object { (Get-Mid $_) -eq $mid }) }
                '^GET /api/v1/methodologies/(7|8)/versions/(\d+)/formulas' { return Reply 200 @($s.MFormulas) }
                '^GET /api/v1/methodologies/(7|8)/versions/(\d+)/script' { return Reply 200 @{ text = $s.Scripts[[int]$Matches[2]]; hash = 'h' + $Matches[2]; diagnostics = @() } }
                '^POST /api/v1/methodologies/(7|8)/versions$' {
                    $mid = [int]$Matches[1]; $id = 100 + $s.Next; $s.Next++; $s.Scripts[$id] = $s.Scripts[[int]$Body.copyFromVersionId]
                    $s.MVersions += [pscustomobject]@{ id = $id; versionNumber = $Body.versionNumber; status = 'Draft'; engine = 'Script'; level = 'Configuration'; effectiveFrom = $null; mid = $mid }
                    return Reply 200 @{ id = $id }
                }
                '^PUT /api/v1/methodologies/(7|8)/versions/(\d+)/script' { $s.Scripts[[int]$Matches[2]] = $Body.text; return Reply 200 @{ text = $Body.text; hash = 'x'; diagnostics = @($s.Diagnostics) } }
                '^POST /api/v1/methodologies/(7|8)/versions/(\d+)/publish' { if ($s.FailPublishMid -eq [int]$Matches[1]) { return Reply 500 @{} }; foreach ($v in $s.MVersions) { if ($v.id -eq [int]$Matches[2]) { $v.status = 'Published'; $v.effectiveFrom = $Body.effectiveFrom } }; return Reply 200 @{ changes = @() } }
            }
            throw "fake server: no route $Method $Path"
        }
        $script:Stand = 'localhost:5195/ecrlandx'
        $script:P = @{ TemplateCode = 'LAND_UI'; SourceTemplate = 'HSE400'; ExpectFromVersion = '1.0.21.0'; ExpectFormulas = 2; ExpectMethodologies = 1 }
        function Get-Codes($Plan) { @($Plan.Refusals | ForEach-Object { $_.Code } | Sort-Object -Unique) -join ',' }
        function Assert-Stop([string]$Code) {
            $plan = New-DirectRefPlan @P
            if ((Get-Codes $plan) -notmatch "(^|,)$Code(,|$)") { throw "expected $Code, got '$(Get-Codes $plan)'" }
            $msg = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan $plan -NewVersion '1.0.22.0' } catch { $msg = $_.Exception.Message }
            if ($null -eq $msg) { throw 'Apply went on after a refusal' }
            if ($script:Srv.Writes.Count -ne 0) { throw "a refused Apply wrote: $($script:Srv.Writes -join '; ')" }
        }
    }

    It 'Preview lists every before/after and writes nothing' {
        $script:Srv = New-Server
        $plan = New-DirectRefPlan @P
        if ((Get-Codes $plan) -ne '') { throw "refused: $(@($plan.Refusals | ForEach-Object { $_.Code + ' ' + $_.Detail }) -join '; ')" }
        if (@($plan.Formulas).Count -ne 2 -or @($plan.Scripts).Count -ne 1) { throw "formulas $(@($plan.Formulas).Count) scripts $(@($plan.Scripts).Count)" }
        foreach ($f in $plan.Formulas) { if ($f.Old -notmatch 'REGFIND' -or $f.New -notmatch '^DOCVALUE') { throw "row $($f.Column): $($f.New)" } }
        if (@($plan.DeadFormulas).Count -ne 1) { throw 'the formula rows a Script version still carries must be listed' }
        if ($Srv.Writes.Count -ne 0) { throw "Preview wrote: $($Srv.Writes -join '; ')" }
    }

    It 'Preview lists what the older versions would need and does not touch them (AC-11)' {
        $script:Srv = New-Server
        $old = @(Get-DirectRefOldVersions -TemplateCode 'LAND_UI' -CurrentVersionId 24)
        if ($old.Count -ne 1 -or $old[0].Version -ne '1.0.20.0' -or $old[0].Formulas -ne 1) { throw (ConvertTo-Json $old -Compress) }
        if ($Srv.Writes.Count -ne 0) { throw 'AC-11 is read-only' }
    }

    It 'Apply: clone, convert, publish, new methodology version, migrate; the second Apply changes nothing' {
        $script:Srv = New-Server
        $state = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0'
        $v25 = $Srv.Versions | Where-Object { $_.version -eq '1.0.22.0' }
        if ($v25.status -ne 'Published') { throw 'the new template version is not published' }
        $texts = @($Srv.Structures[$v25.id].sheets[0].tables[0].columns | ForEach-Object { $_.formulaExpression })
        if (($texts -join '|') -match 'COMPOSITION' -or @($texts | Where-Object { $_ -like 'DOCVALUE*' }).Count -ne 2) { throw ($texts -join '|') }
        if ($texts[3] -ne '[Vddg_M01] + [Vddg_M02]') { throw 'a formula without the composition was changed' }
        if (@($Srv.Structures[24].sheets[0].tables[0].columns | Where-Object { $_.formulaExpression -match 'COMPOSITION' }).Count -ne 2) { throw 'v24 must stay as it was (rollback)' }
        $m = $Srv.MVersions | Where-Object { $_.versionNumber -eq 'V7' }
        if ($m.status -ne 'Published' -or $m.effectiveFrom -ne '2024-01-07') { throw "V7: $($m.status) $($m.effectiveFrom)" }
        if ($Srv.Scripts[$m.id] -match 'COMPOSITION' -or $Srv.Scripts[$m.id] -notmatch 'version V7' -or $Srv.Scripts[$m.id] -notmatch 'Effective from 2024-01-07') { throw $Srv.Scripts[$m.id] }
        if ($Srv.Scripts[94] -notmatch 'COMPOSITION') { throw 'the old methodology version must stay (rollback)' }
        if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.22.0') { throw 'the document is not on the new version' }
        if ($Srv.Writes -match '(?i)approv|reopen|binding|registr|DELETE|deprecate') { throw "unexpected write: $($Srv.Writes -join '; ')" }
        if ($state.FromVersionId -ne 24 -or $state.ToVersionId -ne $v25.id -or $state.Methodologies[0].FromVersionId -ne 94) { throw (ConvertTo-Json $state -Depth 5 -Compress) }

        $Srv.Writes.Clear()
        $again = New-DirectRefPlan @P
        if ((Get-Codes $again) -ne '') { throw "second run refused: $(Get-Codes $again)" }
        $null = Invoke-DirectRefApply -Stand $script:Stand -Plan $again -NewVersion '1.0.23.0'
        if ($Srv.Writes.Count -ne 0) { throw "second Apply wrote: $($Srv.Writes -join '; ')" }
    }

    It 'STOP: yearly period of a Land project (AC-19), and a period whose Sequence is not its month' {
        $script:Srv = New-Server; $Srv.Kind = 'Yearly'; Assert-Stop 'yearlyPeriod'
        $script:Srv = New-Server; $Srv.Periods[3].sequence = 7; Assert-Stop 'yearlyPeriod'
        $script:Srv = New-Server; $Srv.Periods[3].periodEnd = '2026-07-31'; Assert-Stop 'yearlyPeriod'
    }
    It 'STOP: HSE400 is not in the project of the Land document' {
        $script:Srv = New-Server; ($Srv.Docs | Where-Object { $_.id -eq 98 }).projectId = 7; Assert-Stop 'wrongStart'
    }
    It 'STOP: the published Land version is not the expected one' {
        $script:Srv = New-Server; $Srv.Versions[1].version = '1.0.21.5'; ($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion = '1.0.21.5'; Assert-Stop 'wrongStart'
    }
    It 'STOP: a Land document on another version than the one converted' {
        $script:Srv = New-Server; ($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion = '1.0.20.0'; Assert-Stop 'wrongStart'
    }
    It 'STOP: the binding row (the rollback path of AC-7) is gone' { $script:Srv = New-Server; $Srv.Bindings = @(); Assert-Stop 'wrongStart' }
    It 'STOP: a month literal of another column' { $script:Srv = New-Server; $Srv.Structures[24].sheets[0].tables[0].columns[1].monthNumber = 5; Assert-Stop 'monthMismatch' }
    It 'STOP: a row or cell formula with the composition' {
        $script:Srv = New-Server; $Srv.Structures[24].sheets[0].tables[0].cellFormulas = @(@{ rowKey = 'R1'; columnDefId = 102; expression = (New-F 1) }); Assert-Stop 'unknownShape'
        $script:Srv = New-Server; $Srv.Structures[24].sheets[0].tables[0].rows = @(@{ rowKey = 'R1'; formulaExpression = (New-F 1) }); Assert-Stop 'unknownShape'
    }
    It 'STOP: other counts than expected' {
        $script:Srv = New-Server; $P.ExpectFormulas = 3; try { Assert-Stop 'countMismatch' } finally { $P.ExpectFormulas = 2 }
        $script:Srv = New-Server; $P.ExpectMethodologies = 2; try { Assert-Stop 'countMismatch' } finally { $P.ExpectMethodologies = 1 }
    }
    It 'STOP: a draft of the methodology, a formula-engine version in use, a later version with the composition, two versions in one year' {
        $script:Srv = New-Server; $Srv.MVersions += [pscustomobject]@{ id = 95; versionNumber = 'V7'; status = 'Draft'; engine = 'Script'; level = 'Configuration'; effectiveFrom = $null }; Assert-Stop 'wrongStart'
        $script:Srv = New-Server; $Srv.MVersions[0].engine = 'Formulas'; Assert-Stop 'unknownShape'
        $script:Srv = New-Server; $Srv.MVersions += [pscustomobject]@{ id = 95; versionNumber = 'V7'; status = 'Published'; engine = 'Script'; level = 'Configuration'; effectiveFrom = '2027-01-01' }; $Srv.Scripts[95] = $Srv.Scripts[94]; Assert-Stop 'wrongStart'
        $script:Srv = New-Server; $Srv.MVersions += [pscustomobject]@{ id = 95; versionNumber = 'V7'; status = 'Published'; engine = 'Script'; level = 'Configuration'; effectiveFrom = '2026-06-01' }; $Srv.Scripts[95] = $Srv.Scripts[94]; Assert-Stop 'wrongStart'
    }
    It 'STOP: a draft with the new number already exists' {
        $script:Srv = New-Server; $Srv.Versions += [pscustomobject]@{ id = 30; version = '1.0.22.0'; status = 'Draft' }
        $msg = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0' } catch { $msg = $_.Exception.Message }
        if ($msg -notmatch '1\.0\.22\.0' -or $Srv.Writes.Count -ne 0) { throw "msg '$msg' writes $($Srv.Writes.Count)" }
    }
    It 'STOP before publish: the draft did not take the formulas, or the script has diagnostics' {
        $script:Srv = New-Server; $Srv.DropPut = $true
        $msg = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0' } catch { $msg = $_.Exception.Message }
        if ($msg -notmatch 'leftover' -or ($Srv.Writes -match 'publish|migrate')) { throw "msg '$msg': $($Srv.Writes -join '; ')" }
        $script:Srv = New-Server; $Srv.Diagnostics = @(@{ code = 'x'; line = 1; message = 'bad' })
        $msg = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0' } catch { $msg = $_.Exception.Message }
        if ($msg -notmatch 'diagnostic' -or ($Srv.Writes -match 'publish|migrate')) { throw "msg '$msg': $($Srv.Writes -join '; ')" }
    }
    It 'STOP: the migration dry run would lose, guard or touch a locked sheet - nothing is migrated, nothing is reopened' {
        foreach ($k in 'lostValues', 'guardedValues', 'lockedSheetsAffected') {
            $script:Srv = New-Server; $Srv.DryRun[$k] = 1
            $msg = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0' } catch { $msg = $_.Exception.Message }
            if ($msg -notmatch 'dry run' -or ($Srv.Writes -match 'migrate|reopen')) { throw "${k}: '$msg': $($Srv.Writes -join '; ')" }
        }
    }
    It 'a run stopped by the migration dry run is continued by the next Apply, and the rollback state keeps what was published' {
        $script:Srv = New-Server; $Srv.DryRun.lostValues = 1; $script:Saved = $null
        try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0' -OnState { param($s) $script:Saved = New-Json $s } } catch { }
        if ($null -eq $Saved -or $Saved.ToVersion -ne '1.0.22.0' -or @($Saved.Methodologies).Count -ne 1) { throw "state after the stop: $(ConvertTo-Json $Saved -Depth 5 -Compress)" }
        $Srv.DryRun.lostValues = 0; $Srv.Writes.Clear()
        $state = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.23.0' -PriorState $Saved
        if (@($Srv.Writes).Count -ne 1 -or $Srv.Writes[0] -notmatch 'migrate-version') { throw ($Srv.Writes -join '; ') }
        if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.22.0') { throw 'document not moved' }
        if ($state.FromVersionId -ne 24 -or $state.ToVersion -ne '1.0.22.0' -or @($state.Methodologies).Count -ne 1) { throw (ConvertTo-Json $state -Depth 5 -Compress) }
    }
    It 'STOP: leftovers after Apply are named (a methodology published with the old text meanwhile)' {
        $script:Srv = New-Server
        $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0'
        $left = @(Get-DirectRefLeftovers -TemplateCode 'LAND_UI' -SourceTemplate 'HSE400' -VersionId ($Srv.Versions | Where-Object { $_.version -eq '1.0.22.0' }).id)
        if ($left.Count -ne 0) { throw "leftovers: $($left -join '; ')" }
        $Srv.MVersions += [pscustomobject]@{ id = 99; versionNumber = 'V8'; status = 'Published'; engine = 'Script'; level = 'Configuration'; effectiveFrom = '2024-02-01' }; $Srv.Scripts[99] = $Srv.Scripts[94]
        if (@(Get-DirectRefLeftovers -TemplateCode 'LAND_UI' -SourceTemplate 'HSE400' -VersionId 25).Count -ne 1) { throw 'the leftover script is not seen' }
    }

    It 'Rollback: the document back on v24, the old script as a new version; preview writes nothing' {
        $script:Srv = New-Server
        $state = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0'
        $Srv.Writes.Clear()
        $null = Invoke-DirectRefRollback -Stand $script:Stand -State (New-Json $state) -PreviewOnly
        if ($Srv.Writes.Count -ne 0) { throw 'rollback preview wrote' }
        $null = Invoke-DirectRefRollback -Stand $script:Stand -State (New-Json $state)
        if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.21.0') { throw 'document not back' }
        $v8 = $Srv.MVersions | Where-Object { $_.versionNumber -eq 'V8' }
        if ($v8.status -ne 'Published' -or $v8.effectiveFrom -ne '2024-01-08' -or $Srv.Scripts[$v8.id] -notmatch 'COMPOSITION') { throw 'old script is not in force' }
    }
    It 'Apply after Rollback: the published v25 is taken again, its state is a way back to v24 - without and with the state of the first Apply' {
        foreach ($withPrior in $false, $true) {
            $script:Srv = New-Server
            $first = New-Json (Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0')
            $null = Invoke-DirectRefRollback -Stand $script:Stand -State $first
            $prior = $null; if ($withPrior) { $prior = $first }
            $again = New-Json (Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.23.0' -PriorState $prior)
            if (@($Srv.Versions | Where-Object { $_.version -eq '1.0.23.0' }).Count -ne 0) { throw 'a second template version was made' }
            if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.22.0') { throw 'document not on v25' }
            if ([int]$again.FromVersionId -ne 24 -or [int]$again.ToVersionId -ne 25 -or @($again.Methodologies).Count -ne 1) { throw "state: $($again | ConvertTo-Json -Compress -Depth 4)" }
            $null = Invoke-DirectRefRollback -Stand $script:Stand -State $again
            if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.21.0') { throw 'document not back' }
        }
    }
    It 'STOP: documents behind the converted version on two versions have no single way back - nothing is written' {
        $script:Srv = New-Server
        $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0'
        $plan = New-DirectRefPlan @P
        $plan.Behind = @([pscustomobject]@{ id = 96; projectId = 1; templateVersion = '1.0.21.0' }, [pscustomobject]@{ id = 97; projectId = 2; templateVersion = '1.0.20.0' })
        $Srv.Writes.Clear()
        $msg = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan $plan -NewVersion '1.0.23.0' } catch { $msg = $_.Exception.Message }
        if ($null -eq $msg -or $msg -notmatch 'way back' -or $Srv.Writes.Count -ne 0) { throw "went on: '$msg'" }
    }
    It 'Rollback STOP: v24 is not published any more, or the binding row is gone' {
        foreach ($break in { ($Srv.Versions | Where-Object { $_.id -eq 24 }).status = 'Deprecated' }, { $Srv.Bindings = @() }) {
            $script:Srv = New-Server
            $state = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0'
            . $break; $Srv.Writes.Clear()
            $msg = $null; try { $null = Invoke-DirectRefRollback -Stand $script:Stand -State (New-Json $state) } catch { $msg = $_.Exception.Message }
            if ($null -eq $msg -or $Srv.Writes.Count -ne 0) { throw "rollback went on: '$msg'" }
        }
    }

    It 'Rollback: the state of another stand, or one without a stamp, is refused before any call; Apply refuses a prior state of another stand' {
        $script:Srv = New-Server
        $state = New-Json (Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0')
        $Srv.Writes.Clear()
        $m = $null; try { $null = Invoke-DirectRefRollback -Stand 'localhost:5195/ecrlandother' -State $state } catch { $m = $_.Exception.Message }
        if ($m -notmatch 'belongs to stand' -or $Srv.Writes.Count -ne 0) { throw "other stand: '$m' writes $($Srv.Writes.Count)" }
        $state.Stand = ''
        $m = $null; try { $null = Invoke-DirectRefRollback -Stand $script:Stand -State $state } catch { $m = $_.Exception.Message }
        if ($m -notmatch 'no stand stamp' -or $Srv.Writes.Count -ne 0) { throw "no stamp: '$m' writes $($Srv.Writes.Count)" }
        $state.Stand = 'localhost:5195/ecrlandother'
        $m = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.23.0' -PriorState $state } catch { $m = $_.Exception.Message }
        if ($m -notmatch 'belongs to stand' -or $Srv.Writes.Count -ne 0) { throw "prior state: '$m' writes $($Srv.Writes.Count)" }
    }
    It 'Rollback: a document on a version that is neither the converted one nor the old one stops it - nothing is written' {
        $script:Srv = New-Server
        $state = New-Json (Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0')
        ($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion = '1.0.20.0'; $Srv.Writes.Clear()
        $m = $null; try { $null = Invoke-DirectRefRollback -Stand $script:Stand -State $state } catch { $m = $_.Exception.Message }
        if ($m -notmatch 'neither on the converted version' -or $Srv.Writes.Count -ne 0) { throw "went on: '$m' writes $($Srv.Writes -join '; ')" }
    }
    It 'Rollback: the old text would start after the first period day - refused, also in the preview, nothing is written' {
        $script:Srv = New-Server
        $state = New-Json (Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0')
        ($Srv.MVersions | Where-Object { $_.versionNumber -eq 'V7' }).effectiveFrom = '2026-03-05'; $Srv.Writes.Clear()
        foreach ($preview in $true, $false) {
            $m = $null; try { $null = Invoke-DirectRefRollback -Stand $script:Stand -State $state -PreviewOnly:$preview } catch { $m = $_.Exception.Message }
            if ($m -notmatch 'first period day' -or $Srv.Writes.Count -ne 0) { throw "preview ${preview}: '$m' writes $($Srv.Writes -join '; ')" }
        }
    }
    It 'an interrupted Rollback is resumed: the methodology already on the old text is skipped, the rest and the documents are done' {
        $script:Srv = New-Server -Two; $P.ExpectMethodologies = 2
        try {
            $state = New-Json (Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0')
            $Srv.FailPublishMid = 8
            $m = $null; try { $null = Invoke-DirectRefRollback -Stand $script:Stand -State $state } catch { $m = $_.Exception.Message }
            if ($null -eq $m) { throw 'the stop was not made' }
            if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.22.0') { throw 'documents moved before the publish' }
            $Srv.MVersions = @($Srv.MVersions | Where-Object { -not ((Get-Mid $_) -eq 8 -and $_.status -eq 'Draft') }); $Srv.FailPublishMid = 0; $Srv.Writes.Clear()
            $null = Invoke-DirectRefRollback -Stand $script:Stand -State $state
            if (@($Srv.Writes | Where-Object { $_ -match 'methodologies/7/' }).Count -ne 0) { throw "M was written again: $($Srv.Writes -join '; ')" }
            if (@($Srv.Writes | Where-Object { $_ -match 'methodologies/8/.*publish' }).Count -ne 1) { throw "N was not published: $($Srv.Writes -join '; ')" }
            if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.21.0') { throw 'document not back' }
            $n = @($Srv.MVersions | Where-Object { (Get-Mid $_) -eq 8 -and $_.status -eq 'Published' } | Sort-Object { [string]$_.effectiveFrom })[-1]
            if ($Srv.Scripts[[int]$n.id] -notmatch 'COMPOSITION') { throw 'N: the old text is not in force' }
        }
        finally { $P.ExpectMethodologies = 1 }
    }
    It 'Apply resumed after 1 of 2 methodologies was published: the converted one is no mismatch, the leftover draft is named with the instruction, the state keeps both - with and without the state file' {
        foreach ($withPrior in $true, $false) {
            $script:Srv = New-Server -Two; $P.ExpectMethodologies = 2
            try {
                $script:Saved = $null; $Srv.FailPublishMid = 8
                $m = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0' -OnState { param($s) $script:Saved = New-Json $s } } catch { $m = $_.Exception.Message }
                if ($null -eq $m) { throw 'the stop was not made' }
                $plan = New-DirectRefPlan @P
                if ((Get-Codes $plan) -match 'countMismatch') { throw "the converted methodology is a mismatch: $(@($plan.Refusals | ForEach-Object { $_.Detail }) -join '; ')" }
                if (@($plan.Refusals | Where-Object { $_.Detail -match 'delete each draft' -and $_.Detail -match 'V4' }).Count -ne 1) { throw "no instruction for the draft: $(@($plan.Refusals | ForEach-Object { $_.Detail }) -join '; ')" }
                $Srv.MVersions = @($Srv.MVersions | Where-Object { -not ((Get-Mid $_) -eq 8 -and $_.status -eq 'Draft') }); $Srv.FailPublishMid = 0; $Srv.Writes.Clear()
                $plan = New-DirectRefPlan @P
                if ((Get-Codes $plan) -ne '' -or @($plan.Scripts).Count -ne 1 -or @($plan.ConvertedMethodologies).Count -ne 1) { throw "plan: '$(Get-Codes $plan)' scripts $(@($plan.Scripts).Count) converted $(@($plan.ConvertedMethodologies).Count)" }
                $prior = $null; if ($withPrior) { $prior = $script:Saved }
                $state = New-Json (Invoke-DirectRefApply -Stand $script:Stand -Plan $plan -NewVersion '1.0.23.0' -PriorState $prior)
                if (@($Srv.Writes | Where-Object { $_ -match 'methodologies/7/.*publish' }).Count -ne 0) { throw "M was published again: $($Srv.Writes -join '; ')" }
                if (@($state.Methodologies).Count -ne 2 -or [int]$state.FromVersionId -ne 24 -or $state.ToVersion -ne '1.0.23.0') { throw "state (prior $withPrior): $(ConvertTo-Json $state -Depth 5 -Compress)" }
                $mm = @($state.Methodologies | Where-Object { $_.Code -eq 'M' })
                if ($mm.Count -ne 1 -or [int]$mm[0].FromVersionId -ne 94) { throw "M has no way back: $(ConvertTo-Json $state -Depth 5 -Compress)" }
                if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.23.0') { throw 'document not moved' }
                $null = Invoke-DirectRefRollback -Stand $script:Stand -State $state
                if (($Srv.Docs | Where-Object { $_.id -eq 96 }).templateVersion -ne '1.0.21.0') { throw 'rollback of the resumed state: document not back' }
            }
            finally { $P.ExpectMethodologies = 1 }
        }
    }
    It 'Apply ends with a check that every Land document is on the target version' {
        $script:Srv = New-Server; $Srv.NoMigrate = $true
        $m = $null; try { $null = Invoke-DirectRefApply -Stand $script:Stand -Plan (New-DirectRefPlan @P) -NewVersion '1.0.22.0' } catch { $m = $_.Exception.Message }
        if ($m -notmatch 'not on version 1\.0\.22\.0') { throw "went on: '$m'" }
    }
}

Describe 'hse400-direct-ref: parity compare and safety of the wrapper' {
    BeforeAll {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $root 'tools/hse400-direct-ref/Hse400DirectRef.Lib.ps1')
        function New-Cap { @{ results = @([pscustomobject]@{ K = '96|202609|M|A|r1|'; V = '1.5' }, [pscustomobject]@{ K = '96|202601|M|A|r1|'; V = '2' }); approval = @([pscustomobject]@{ K = '96|202609|S1|'; V = '2|2026-10-01||' }) } }
    }
    It 'equal captures give 0 differences; a changed, missing or extra value is named with its dataset and key' {
        if (@(Compare-DirectRefCapture -Before (New-Cap) -After (New-Cap)).Count -ne 0) { throw 'equal captures differ' }
        $a = New-Cap; $a.results[0].V = '1.6'; $a.results = @($a.results[0])
        $d = @(Compare-DirectRefCapture -Before (New-Cap) -After $a)
        if ($d.Count -ne 2 -or @($d | Where-Object { $_.Kind -eq 'changed' -and $_.Key -like '96|202609*' }).Count -ne 1 -or @($d | Where-Object { $_.Kind -eq 'missing' }).Count -ne 1) { throw (ConvertTo-Json $d -Compress) }
        if (@(Compare-DirectRefCapture -Before $a -After (New-Cap) | Where-Object { $_.Kind -eq 'extra' }).Count -ne 1) { throw 'extra' }
    }
    It 'a Reopen between the captures is a difference (AC-12: approved periods without Reopen)' {
        $a = New-Cap; $a.approval[0].V = '0|2026-10-01||2026-11-30'
        $d = @(Compare-DirectRefCapture -Before (New-Cap) -After $a)
        if ($d.Count -ne 1 -or $d[0].Dataset -ne 'approval') { throw (ConvertTo-Json $d -Compress) }
    }
    It 'a dataset missing or empty on both sides is an error, not parity' {
        $e = New-Cap; $e.results = @()
        $msg = $null; try { $null = Compare-DirectRefCapture -Before $e -After $e } catch { $msg = $_.Exception.Message }
        if ($msg -notmatch 'results') { throw "empty against empty accepted: $msg" }
    }
    It 'databases: the old systems never, live only with -AllowLive' {
        foreach ($db in 'ECR', 'FLERT', 'EcrLegacyProd', 'master', "EcrLandX'; --") { $m = $null; try { Assert-DirectRefDatabase $db -AllowLive } catch { $m = $_.Exception.Message }; if ($null -eq $m) { throw "$db accepted" } }
        $m = $null; try { Assert-DirectRefDatabase 'EcrLandUi' } catch { $m = $_.Exception.Message }; if ($null -eq $m) { throw 'live accepted without -AllowLive' }
        Assert-DirectRefDatabase 'EcrLandUi' -AllowLive; Assert-DirectRefDatabase 'EcrLandB22Reh'
    }
    It 'the wrapper refuses before any call: a foreign address, a write without the stand named, no expected version, no state for a rollback' {
        $cli = Join-Path $root 'tools/hse400-direct-ref/Convert-Hse400Refs.ps1'
        $tmp = Join-Path ([IO.Path]::GetTempPath()) ('dref-' + [guid]::NewGuid().ToString('N'))
        $try = { param($Block) try { & $Block; return '' } catch { return $_.Exception.Message } }
        if ((& $try { & $cli -BaseUrl 'http://example.test:1' -OutDir $tmp -ExpectFromVersion '1.0.21.0' }) -notmatch 'example') { throw 'foreign address' }
        if ((& $try { & $cli -Mode Apply -BaseUrl 'http://localhost:1' -Database 'EcrLandX' -OutDir $tmp -ExpectFromVersion '1.0.21.0' }) -notmatch 'ConfirmStand') { throw 'write without -ConfirmStand' }
        if ((& $try { & $cli -Mode Apply -BaseUrl 'http://localhost:1' -Database 'ECR' -ConfirmStand 'localhost:1/ECR' -OutDir $tmp -ExpectFromVersion '1.0.21.0' }) -notmatch 'EcrLand') { throw 'ECR accepted' }
        if ((& $try { & $cli -BaseUrl 'http://localhost:1' -OutDir $tmp }) -notmatch 'ExpectFromVersion') { throw 'no expected version' }
        if ((& $try { & $cli -Mode RollbackPreview -BaseUrl 'http://localhost:1' -OutDir $tmp -StateFile 'no-such-file' }) -notmatch 'StateFile') { throw 'rollback without state' }
        if (Test-Path -LiteralPath $tmp) { throw 'a refused run created files' }
    }
    It 'year layout (LandYearMonths): a DOCVALUE bridge is a month formula - 12 columns with one and the same text' {
        . (Join-Path $root 'tools/land/LandYearMonths.Lib.ps1')
        $table = [pscustomobject]@{ columns = @(
                [pscustomobject]@{ code = 'Fuel'; dataType = 'String'; month = $null; expression = $null },
                [pscustomobject]@{ code = 'Dens'; dataType = 'Formula'; month = $null; expression = "DOCVALUE('HSE400', [Fuel], 'Density20')" },
                [pscustomobject]@{ code = 'Twice'; dataType = 'Formula'; month = $null; expression = '[Dens] * 2' },
                [pscustomobject]@{ code = 'Const'; dataType = 'Formula'; month = $null; expression = '[Period].Year + 1' }) }
        $cls = Get-LandYearMonthsTableClasses $table
        if ($cls['Dens'] -ne 'Varying' -or $cls['Twice'] -ne 'Varying' -or $cls.Contains('Const')) { throw (@($cls.Keys | ForEach-Object { "$_=$($cls[$_])" }) -join ';') }
        foreach ($mo in 1, 12) { if ((Convert-LandYearMonthFormula -Expression "DOCVALUE('HSE400', [Fuel], 'Density20')" -Month $mo -Varying @('Dens')) -cne "DOCVALUE('HSE400', [Fuel], 'Density20')") { throw "month $mo" } }
    }
    It 'recalculation verdict: an open period with the same run before and after is a failure; approved and closed ones are not recomputed by design' {
        $runs0 = @([pscustomobject]@{ K = '96|202601'; V = '10|2026-11-30T10:00:00' }, [pscustomobject]@{ K = '96|202602'; V = '11|2026-11-30T10:01:00' }, [pscustomobject]@{ K = '96|202603'; V = '12|2026-11-30T10:02:00' }, [pscustomobject]@{ K = '96|202604'; V = '13|2026-11-30T10:03:00' })
        $appr = @([pscustomobject]@{ K = '96|202601|S1|'; V = '2|2026-10-01||' })
        $states = @([pscustomobject]@{ K = '96|202601'; V = '2' }, [pscustomobject]@{ K = '96|202602'; V = '1' }, [pscustomobject]@{ K = '96|202603'; V = '1' }, [pscustomobject]@{ K = '96|202604'; V = '3' })
        $same = $runs0
        $v = Get-DirectRefRecalcVerdict -BeforeRuns $runs0 -AfterRuns $same -BeforeApproval $appr -BeforeStates $states
        if ($v.Ok -or @($v.NotRecomputed).Count -ne 2 -or @($v.ByDesign).Count -ne 2 -or $v.Open -ne 2) { throw (ConvertTo-Json $v -Compress) }
        $new = @([pscustomobject]@{ K = '96|202601'; V = '10|2026-11-30T10:00:00' }, [pscustomobject]@{ K = '96|202602'; V = '21|2026-12-01T10:01:00' }, [pscustomobject]@{ K = '96|202603'; V = '12|2026-12-01T10:02:00' }, [pscustomobject]@{ K = '96|202604'; V = '13|2026-11-30T10:03:00' })
        $v = Get-DirectRefRecalcVerdict -BeforeRuns $runs0 -AfterRuns $new -BeforeApproval $appr -BeforeStates $states
        if (-not $v.Ok -or @($v.Recomputed).Count -ne 2) { throw "recalculated: $(ConvertTo-Json $v -Compress)" }
        $gone = @([pscustomobject]@{ K = '96|202602'; V = '21|2026-12-01T10:01:00' })
        if ((Get-DirectRefRecalcVerdict -BeforeRuns $runs0 -AfterRuns $gone -BeforeApproval $appr -BeforeStates $states).Ok) { throw 'an open period without a run after is not recalculated' }
        $m = $null; try { $null = Get-DirectRefRecalcVerdict -BeforeRuns @() -AfterRuns $new } catch { $m = $_.Exception.Message }
        if ($null -eq $m) { throw 'no runs before accepted' }
    }
    It 'a dataset missing on BOTH sides is an error (the pairwise compare never sees it)' {
        $c = @{ results = @(1); approval = @(1) }
        $m = $null; try { Assert-DirectRefCaptureComplete -Capture $c -Side 'before' -Names @('results', 'cells', 'approval') } catch { $m = $_.Exception.Message }
        if ($m -notmatch 'cells') { throw "accepted: $m" }
        Assert-DirectRefCaptureComplete -Capture $c -Side 'before' -Names @('results', 'approval')
    }
    It 'Parity Compare as a program: same folder refused; recalculated = exit 0 PARITY; not recalculated = exit 3 with an explicit verdict, never PARITY; a capture without runs refused' {
        $script = Join-Path $root 'tools/hse400-direct-ref/Parity-DirectRef.ps1'
        $tmp = Join-Path ([IO.Path]::GetTempPath()) ('dref-par-' + [guid]::NewGuid().ToString('N'))
        try {
            $write = { param($Dir, $RunV, $Runs = $true) New-Item -ItemType Directory -Force -Path $Dir | Out-Null
                foreach ($n in 'results', 'cells') { @([pscustomobject]@{ K = 'k1'; V = '1' }) | Export-Csv -LiteralPath (Join-Path $Dir "$n.csv") -NoTypeInformation -Encoding UTF8 }
                foreach ($n in 'issues', 'formulaErrors', 'reopens') { [IO.File]::WriteAllText((Join-Path $Dir "$n.csv"), "`"K`",`"V`"`r`n") }
                @([pscustomobject]@{ K = '96|202602|S1|'; V = '0|||' }) | Export-Csv -LiteralPath (Join-Path $Dir 'approval.csv') -NoTypeInformation -Encoding UTF8
                if ($Runs) {
                    @([pscustomobject]@{ K = '96|202602'; V = $RunV }) | Export-Csv -LiteralPath (Join-Path $Dir 'runs.csv') -NoTypeInformation -Encoding UTF8
                    @([pscustomobject]@{ K = '96|202602'; V = '1' }) | Export-Csv -LiteralPath (Join-Path $Dir 'periodStates.csv') -NoTypeInformation -Encoding UTF8
                } }
            & $write (Join-Path $tmp 'b') '10|2026-11-30T10:00:00'
            & $write (Join-Path $tmp 'a-new') '20|2026-12-01T10:00:00'
            & $write (Join-Path $tmp 'a-same') '10|2026-11-30T10:00:00'
            & $write (Join-Path $tmp 'a-noruns') '20|x' $false
            $run = { param($After) $o = & (Get-Process -Id $PID).Path -NoProfile -ExecutionPolicy Bypass -File $script -Mode Compare -Before (Join-Path $tmp 'b') -After (Join-Path $tmp $After) -OutDir (Join-Path $tmp 'out') 2>&1 | Out-String; [pscustomobject]@{ Code = $LASTEXITCODE; Out = $o } }
            $r = & $run 'b'
            if ($r.Code -eq 0 -or $r.Out -notmatch 'same folder' -or $r.Out -cmatch 'PARITY:') { throw "same folder: $($r.Code) $($r.Out)" }
            $r = & $run 'a-new'
            if ($r.Code -ne 0 -or $r.Out -cnotmatch 'PARITY: 0 differences, 1 open period') { throw "recalculated: $($r.Code) $($r.Out)" }
            $r = & $run 'a-same'
            if ($r.Code -ne 3 -or $r.Out -notmatch 'FAIL: NOT RECALCULATED' -or $r.Out -cmatch 'PARITY:') { throw "not recalculated: $($r.Code) $($r.Out)" }
            $r = & $run 'a-noruns'
            if ($r.Code -eq 0 -or $r.Out -notmatch 'runs') { throw "no runs: $($r.Code) $($r.Out)" }
        }
        finally { if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force } }
    }
    It 'Parity Capture: no -Documents means every document of the template found by SELECT, not a fixed list' {
        $t = [IO.File]::ReadAllText((Join-Path $root 'tools/hse400-direct-ref/Parity-DirectRef.ps1'))
        if ($t -notmatch '\[string\[\]\]\$Documents = @\(\)' -or $t -notmatch "x\.Code = N'\`$TemplateCode'" -or $t -match "@\('96'") { throw 'the default of -Documents is not the discovery by template' }
    }
    It 'the live port needs -AllowLive and the live database name whatever -Database says (the API does not name its database)' {
        $try = { param($Block) try { & $Block; return '' } catch { return $_.Exception.Message } }
        if ((& $try { Assert-DirectRefStandPort 'http://localhost:5094' 'EcrLandB22Reh' }) -notmatch 'live') { throw 'live port with a copy name and no -AllowLive' }
        if ((& $try { Assert-DirectRefStandPort 'http://localhost:5094' 'EcrLandB22Reh' -AllowLive }) -notmatch 'EcrLandUi') { throw 'live port with -AllowLive and a copy name' }
        if ((& $try { Assert-DirectRefStandPort 'http://localhost:5094' 'EcrLandUi' -AllowLive }) -ne '') { throw 'live port with -AllowLive and EcrLandUi refused' }
        if ((& $try { Assert-DirectRefStandPort 'http://localhost:5195' 'EcrLandB22Reh' }) -ne '') { throw 'a rehearsal port refused' }
        $cli = Join-Path $root 'tools/hse400-direct-ref/Convert-Hse400Refs.ps1'
        $tmp = Join-Path ([IO.Path]::GetTempPath()) ('dref-' + [guid]::NewGuid().ToString('N'))
        $m = & $try { & $cli -Mode Apply -BaseUrl 'http://localhost:5094' -Database 'EcrLandX' -ConfirmStand 'localhost:5094/EcrLandX' -OutDir $tmp -ExpectFromVersion '1.0.21.0' }
        if ($m -notmatch 'live stand' -or (Test-Path -LiteralPath $tmp)) { throw "the wrapper went on: '$m'" }
    }
    It 'the wrapper: a rollback needs -Database (the stamp of the state file is checked against it)' {
        $cli = Join-Path $root 'tools/hse400-direct-ref/Convert-Hse400Refs.ps1'
        $state = Join-Path ([IO.Path]::GetTempPath()) ('dref-state-' + [guid]::NewGuid().ToString('N') + '.json')
        $tmp = Join-Path ([IO.Path]::GetTempPath()) ('dref-' + [guid]::NewGuid().ToString('N'))
        try {
            [IO.File]::WriteAllText($state, '{}')
            $m = $null; try { & $cli -Mode RollbackPreview -BaseUrl 'http://localhost:1' -OutDir $tmp -StateFile $state } catch { $m = $_.Exception.Message }
            if ($m -notmatch 'Database' -or (Test-Path -LiteralPath $tmp)) { throw "went on: '$m'" }
        }
        finally { Remove-Item -LiteralPath $state -Force -ErrorAction SilentlyContinue }
    }
    It 'the tool has no raw SQL write and no password text' {
        foreach ($f in Get-ChildItem (Join-Path $root 'tools/hse400-direct-ref') -Filter *.ps1) {
            $t = [IO.File]::ReadAllText($f.FullName)
            if ($t -match '(?i)\b(INSERT\s+(INTO\s+)?\[?(cfg|calc|doc|dic|wf|sys_ecr)\b|UPDATE\s+\[?(cfg|calc|doc|dic|wf)\.|DELETE\s+(FROM\s+)?\[?(cfg|calc|doc|dic|wf)\.|MERGE\s+(cfg|calc|doc|dic))') { throw "$($f.Name): raw SQL write" }
            if ($t -match '(?i)\[string\]\s*\$\w*password') { throw "$($f.Name): password as plain text parameter" }
        }
    }
}
