<#
    Комірки моделі Land з формулою комірки (tables[].cellFormulas: row × column). Шаблон робить такі комірки
    обчислюваними, і PATCH /documents/{id}/cells відхиляє запис у них (403 err.ECR-ACCS-0403.deniedCells) — це
    правильна поведінка продукту, а не прав. Збирач тестових даних не має їх писати: набір береться з моделі,
    без кодів таблиць чи рядків у коді (fx-builder-denied-cells, 14.12).
#>

function Get-LandFormulaCellSet {
    <# Набір "рядок|колонка" комірок таблиці моделі, які мають формулу комірки. Порожній, якщо формул немає. #>
    param($Table)
    $formulaSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    if ($null -eq $Table -or -not $Table.PSObject.Properties['cellFormulas']) { return , $formulaSet }
    foreach ($cf in @($Table.cellFormulas)) {
        if ($null -eq $cf) { continue }
        $null = $formulaSet.Add(('{0}|{1}' -f [string]$cf.row, [string]$cf.column))
    }
    return , $formulaSet
}

function Remove-LandFormulaCells {
    <# Прибирає з комірок рядка ті, що мають формулу комірки ($Set з Get-LandFormulaCellSet). Повертає комірки потоком: викликач загортає в @(). #>
    param($Set, [string]$RowKey, $Cells)
    if ($null -eq $Set -or $Set.Count -eq 0) { return @($Cells) }
    $kept = @()
    foreach ($c in @($Cells)) {
        if ($null -eq $c) { continue }
        if ($Set.Contains(('{0}|{1}' -f $RowKey, [string]$c.columnCode))) { continue }
        $kept += , $c
    }
    return $kept
}
