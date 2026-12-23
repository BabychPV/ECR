# tools/land/LandPrivateData.Lib.ps1
# Справжні довідники замовника (підрядники, об'єкти, райони, номери дозволів, водні об'єкти) у git не лежать:
# репозиторій публічний. Їхнє місце - приватна тека поза git:
#   $env:ECR_PRIVATE_DATA або C:\EcrData\private
#     land-contract\                       area/contractor/region/location/onoffshore/activity/permit.csv + header-fields.json
#     land-template\registry-entries.json  { "<код довідника>": [записи] } для довідників моделі з "exampleData": true
# У репозиторії - вигаданий ПРИКЛАД тієї ж форми (маніфест header-fields.json і довідники моделі мають "exampleData": true).
#
# Правила прикладу:
#  1. Немає приватних списків - скрипт ЗУПИНЯЄТЬСЯ. Приклад - лише за явним -ExampleData (нова тестова база).
#  2. На початку запуску в базі є хоч ОДИН із довідників $LandPrivateRegistries - приклад відхиляється цілком, до першого
#     запису. Перемикача, що це знімає, немає (і другий запуск прикладу на тій самій базі теж відмова).
#  3. Коди прикладу мають префікс EX_: сплутане видно, і справжні списки завантажуються поруч, а не «вже є».

# ⚠ Шляхи - [IO.Path]::Combine і [IO.File]::Exists, а не Join-Path/Test-Path: на Linux (CI) диска C: немає, і Join-Path кидає помилку.
function Get-LandPrivateRoot {
    if ($env:ECR_PRIVATE_DATA) { return $env:ECR_PRIVATE_DATA }
    return 'C:\EcrData\private'
}

function Test-LandExampleDir {
    <# .SYNOPSIS $true, якщо маніфест теки має позначку "exampleData": true. #>
    param([Parameter(Mandatory)][string]$Dir)
    $m = Get-Content -LiteralPath (Join-Path $Dir 'header-fields.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $p = $m.PSObject.Properties['exampleData']
    return [bool]($p -and $p.Value)
}

function Resolve-LandContractDir {
    <#
    .SYNOPSIS
        Тека довідників Contract: явна або приватна; без них - тека поруч зі скриптами, якщо це НЕ приклад (набір видачі
        несе справжні списки). Приклад - лише з -Example; інакше помилка.
    #>
    param([string]$Explicit, [Parameter(Mandatory)][string]$ExampleDir, [switch]$Example)
    if ($Example -and -not $Explicit) { return $ExampleDir }
    $private = [IO.Path]::Combine((Get-LandPrivateRoot), 'land-contract')
    $dataFolder = if ($Explicit) { $Explicit }
    elseif ([IO.File]::Exists([IO.Path]::Combine($private, 'header-fields.json'))) { $private }
    else { $ExampleDir }
    $manifest = Join-Path $dataFolder 'header-fields.json'
    if (-not (Test-Path -LiteralPath $manifest) -or ((Test-LandExampleDir $dataFolder) -and -not $Example)) {
        throw "[LAND-NO-PRIVATE-DATA] Private lists not found: $private. Copy them there (or pass -DataDir). -ExampleData loads invented entries into a NEW test database only."
    }
    return $dataFolder
}

function Test-LandEntriesAllowed {
    <# .SYNOPSIS Чи можна писати записи в довідник: приклад - лише в той, якого до цього запуску в базі не було. #>
    param([Parameter(Mandatory)][bool]$ExampleData, [Parameter(Mandatory)][bool]$RegistryExisted)
    return (-not ($ExampleData -and $RegistryExisted))
}

$LandPrivateRegistries = @('LAND_AREA', 'LAND_CONTRACTOR', 'LAND_REGION', 'LAND_LOCATION', 'LAND_ONOFFSHORE', 'LAND_ACTIVITY', 'LAND_PERMIT',
    'LAND_PERMITNUMBERS', 'LAND_PERMIT_WATER', 'LAND_WATER_BODY')

function Assert-LandExampleTarget {
    <# .SYNOPSIS Приклад - лише для бази без жодного з довідників Land; інакше помилка до першого запису. #>
    param([Parameter(Mandatory)][AllowEmptyCollection()][AllowNull()][object[]]$RegistryCodes)
    $found = @($RegistryCodes | Where-Object { $LandPrivateRegistries -contains [string]$_ })
    if ($found.Count) {
        throw "[LAND-EXAMPLE-REFUSED] The database already has $($found -join ', '): -ExampleData is for a NEW test database only. Nothing was written."
    }
}

function Test-LandExampleRegistry {
    <# .SYNOPSIS $true, якщо довідник моделі має позначку "exampleData": true. #>
    param([Parameter(Mandatory)]$Registry)
    $p = $Registry.PSObject.Properties['exampleData']
    return [bool]($p -and $p.Value)
}

function Use-LandPrivateRegistryEntries {
    <#
    .SYNOPSIS
        Підставляє в модель шаблону приватні записи довідників з позначкою exampleData і знімає позначку.
        Немає приватних записів хоч для одного - помилка, якщо не -Example (приклад) і не -Unused (етапи, що довідників
        не пишуть). Повертає коди довідників, які лишилися прикладом.
    #>
    param([Parameter(Mandatory)]$Model, [switch]$Example, [switch]$Unused)
    $file = [IO.Path]::Combine((Get-LandPrivateRoot), 'land-template', 'registry-entries.json')
    $private = $null
    if (-not $Example -and [IO.File]::Exists($file)) {
        $private = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    $left = @()
    foreach ($r in @($Model.registries)) {
        if (-not (Test-LandExampleRegistry $r)) { continue }
        $own = if ($null -ne $private) { $private.PSObject.Properties[[string]$r.code] } else { $null }
        if ($own -and @($own.Value).Count) { $r.entries = @($own.Value); $r.exampleData = $false }
        else { $left += [string]$r.code }
    }
    if ($left.Count -and -not $Example -and -not $Unused) {
        throw "[LAND-NO-PRIVATE-DATA] No private entries for $($left -join ', ') in $file. -ExampleData loads invented entries into a NEW test database only."
    }
    return $left
}
