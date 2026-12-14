<#
    Pester (3/5 сумісний синтаксис без `Should`): tools/land/Land-FormulaCells.ps1 — fx-builder-denied-cells (14.12).
    Збирач Land (Fill-FullDocument) писав місячні значення в комірки з формулою комірки (рядок підсумку T7a/T7b),
    і стенд відповідав 403 err.ECR-ACCS-0403.deniedCells на 17 таблицях. Мережі й ECR не потрібно.
    Мутації: Remove-LandFormulaCells повертає комірки без змін — червоніють 1-й і 3-й It; виклик прибрано з
    Fill-FullDocument — червоніє 4-й It.
#>

Describe 'Land-FormulaCells: збирач не пише комірки з формулою комірки' {
    It 'прибирає лише комірки рядка, що мають формулу; решта лишається' {
        $repo = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $repo 'tools/land/Land-FormulaCells.ps1')
        $tb = '{"code":"TX","cellFormulas":[{"row":"R9","column":"January","expression":"1"},{"row":"R9","column":"February","expression":"2"}]}' | ConvertFrom-Json
        $set = Get-LandFormulaCellSet $tb
        $cells = @(@{ columnCode = 'January'; value = 1 }, @{ columnCode = 'March'; value = 3 }, @{ columnCode = 'No'; value = 9 })
        $kept = @(Remove-LandFormulaCells $set 'R9' $cells)
        if ((@($kept | ForEach-Object { $_.columnCode }) -join ',') -ne 'March,No') { throw "R9 kept: $(@($kept | ForEach-Object { $_.columnCode }) -join ',')" }
        $other = @(Remove-LandFormulaCells $set 'R1' $cells)
        if ($other.Count -ne 3) { throw "R1 kept $($other.Count) of 3" }
    }

    It 'таблиця без cellFormulas -> порожній набір, комірки без змін' {
        $repo = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $repo 'tools/land/Land-FormulaCells.ps1')
        $set = Get-LandFormulaCellSet ('{"code":"TY"}' | ConvertFrom-Json)
        if ($set.Count -ne 0) { throw "set: $($set.Count)" }
        $kept = @(Remove-LandFormulaCells $set 'R1' @(@{ columnCode = 'A'; value = 1 }))
        if ($kept.Count -ne 1) { throw "kept: $($kept.Count)" }
    }

    It 'модель Land: жодна комірка з формулою не потрапляє в план запису (таблиці з формулами комірок, місячні колонки)' {
        $repo = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $repo 'tools/land/Land-FormulaCells.ps1')
        $model = Get-Content -LiteralPath (Join-Path $repo 'docs/delivery/reference-data/land-template/land-template.model.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $tables = 0; $removed = 0
        foreach ($sh in @($model.sheets)) {
            if ($sh.calc) { continue }
            foreach ($tb in @($sh.tables)) {
                $set = Get-LandFormulaCellSet $tb
                if ($set.Count -eq 0) { continue }
                $tables++
                # план збирача для фіксованого рядка: місячні Decimal-колонки, що не readOnly/hidden
                $cols = @($tb.columns | Where-Object { -not $_.hidden -and -not $_.readOnly -and [string]$_.dataType -eq 'Decimal' -and $_.month })
                foreach ($rowKey in @($tb.cellFormulas | ForEach-Object { [string]$_.row } | Select-Object -Unique)) {
                    $cells = @($cols | ForEach-Object { @{ columnCode = [string]$_.code; value = 1 } })
                    $kept = @(Remove-LandFormulaCells $set $rowKey $cells)
                    foreach ($c in $kept) {
                        if ($set.Contains("$rowKey|$($c.columnCode)")) { throw "$($sh.code)/$($tb.code) ${rowKey}/$($c.columnCode): formula cell left in the write plan" }
                    }
                    $removed += $cells.Count - $kept.Count
                }
            }
        }
        if ($tables -lt 1) { throw 'model has no tables with cell formulas' }
        if ($removed -lt 1) { throw "no formula cell was removed from the plan ($tables tables)" }
    }

    It 'Build-LandTemplate.ps1: Fill-FullDocument фільтрує комірки з формулою перед PATCH' {
        $repo = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        $path = Join-Path $repo 'tools/land/Build-LandTemplate.ps1'
        $tokens = $null; $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
        $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Fill-FullDocument' }, $true)
        if ($null -eq $fn) { throw 'Fill-FullDocument not found' }
        $calls = @($fn.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true) | ForEach-Object { $_.GetCommandName() })
        if ($calls -notcontains 'Get-LandFormulaCellSet') { throw 'Fill-FullDocument does not build the formula-cell set' }
        if (@($calls | Where-Object { $_ -eq 'Remove-LandFormulaCells' }).Count -lt 2) { throw 'Fill-FullDocument does not filter both Fixed and Dynamic rows' }
    }
}
