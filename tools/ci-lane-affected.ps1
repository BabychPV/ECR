<#
.SYNOPSIS
    Швидкий контур lane-гілки: тести лише тих тестових КЛАСІВ, що змінені в diff.
.DESCRIPTION
    Використовується завданням `lane-affected` у `.github/workflows/ci.yml` за ручним запуском
    `gh workflow run CI --ref <lane> -f fast=true` на не-інтеграційній `lane/**` (✎ 2026-12-13:
    push-прогону lane більше немає, на PR іде повний набір). Береться diff від merge-base з `origin/main` (✎ 2026-11-04),
    у `tests/<Проєкт>.Tests/**/*.cs` вибираються оголошені класи, і для кожного проєкту
    запускається `dotnet test --filter "FullyQualifiedName~КласА|FullyQualifiedName~КласБ"`.

    ✎ 2026-12-07 (план оптимізації тестів): до змінених тестових класів додаються класи, що ЗГАДУЮТЬ змінений код.
    Для кожного зміненого `src/**/*.cs` береться імʼя типу (імʼя файла до першої крапки), і в `tests/**/*.cs` шукаються
    файли, де воно є цілим словом; їхні класи йдуть у той самий прогін. Замір 27.11–07.12: перший пуш пачки був зелений
    лише в 66 зі 127 гілок, а падали здебільшого звичайні тести поведінки зміненого коду (45+ класів, не сторожі) — автор
    дізнавався про це з повного CI через 40–50 хв. Межі: імʼя, яке згадують понад `MaxFilesPerType` тестових файлів
    (спільний тип — добір став би повним набором), пропускається з рядком у журналі; разом не більше `MaxImpactClasses`
    класів — найперше ті, що згадують більше змінених типів.

    ⚠ Це евристика, а не повний набір: зміна, яку тести не згадують за іменем типу (SQL-скрипт, конфігурація, клієнт),
    сюди не потрапляє (її ловить Evidence: усі тести `Category!=Integration`, і повний набір на
    `lane/integ-*` / `dev/integration` / PR). Повний набір — за `verify-all.ps1`.

.PARAMETER Base
    З чим порівнювати (типово `origin/main`).
.PARAMETER Plan
    Лише надрукувати план і записати `has_work=true|false` у `$GITHUB_OUTPUT`.
.PARAMETER Run
    Виконати план (`dotnet test` по проєктах); код виходу ≠ 0, якщо впав хоч один.
.PARAMETER Files
    Замість git diff — явний перелік змінених файлів (для локальної перевірки).
.PARAMETER ClassFilter
    ✎ 2026-12-23 (ci-lane-test-filter): ЯВНИЙ перелік тестових класів через `|` (вхід `filter` ручного запуску `ci.yml`,
    передається змінною середовища `ECR_LANE_FILTER`, а не підстановкою в текст команди). Тоді diff не читається: плануються
    і запускаються лише ці класи, у підсумку — кількість тестів на клас, перший рядок — «NOT an acceptance run».
    Імʼя не знайдено в `tests/**` або жоден тест не запустився — червоне. Дозволені лише символи `[A-Za-z0-9_.|]`
    (репозиторій публічний: вхід не доходить до оболонки). Без параметра нічого не змінюється.
#>
[CmdletBinding()]
param(
    [string] $Base = 'origin/main',
    [switch] $Plan,
    [switch] $Run,
    [string[]] $Files,
    [int] $MaxFilesPerType = 25,
    [int] $MaxImpactClasses = 40,
    [string] $ClassFilter = $env:ECR_LANE_FILTER
)

# PROBE, never merge: the short run measures part 3 of the API tests.
if ($Plan) { 'has_work=true' | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8; return }
& pwsh -File (Join-Path $PSScriptRoot 'probe-api3.ps1')
exit $LASTEXITCODE


# ✎ 2026-12-23 (ci-lane-test-filter): розбір і перевірка переліку класів. Вхід приходить з поля вводу публічного
# репозиторію, тому лише `[A-Za-z0-9_.|]`: жодних лапок, пробілів, `;`, `$`, зворотних лапок і нових рядків.
function Assert-LaneFilter([string] $Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return @() }
    $t = $Text.Trim()
    if ($t.Length -gt 600 -or $t -notmatch '^[A-Za-z0-9_.|]+$') {
        throw "filter: дозволені лише символи A-Za-z0-9_.| і не більше 600 знаків."
    }
    $names = @($t -split '\|' | Where-Object { $_ })
    if ($names.Count -eq 0 -or $names.Count -gt 40) { throw "filter: від 1 до 40 класів через |." }
    foreach ($n in $names) {
        if ($n -notmatch '^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$') { throw "filter: некоректне імʼя класу '$n'." }
    }
    return $names
}

# Фільтр `dotnet test` для одного класу: клас між крапками повного імені (`Ns.Клас.Метод`), а не підрядок чужого імені.
function Get-LaneClassFilter([string] $Name) {
    if ($Name.Contains('.')) { return "FullyQualifiedName~$Name." }
    return "FullyQualifiedName~.$Name."
}

# Кількість тестів на клас із файлів .trx: ім'я класу -> @{ Total; Failed }.
function Get-TrxClassCounts([string] $Dir) {
    $result = @{}
    foreach ($file in (Get-ChildItem -LiteralPath $Dir -Filter '*.trx' -File -ErrorAction SilentlyContinue)) {
        $x = [xml] (Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8)
        $classById = @{}
        foreach ($u in @($x.TestRun.TestDefinitions.UnitTest)) {
            if ($u -and $u.TestMethod) { $classById[[string] $u.id] = [string] $u.TestMethod.className }
        }
        foreach ($r in @($x.TestRun.Results.UnitTestResult)) {
            if (-not $r) { continue }
            $class = $classById[[string] $r.testId]
            if (-not $class) { continue }
            if (-not $result.ContainsKey($class)) { $result[$class] = @{ Total = 0; Failed = 0 } }
            $result[$class].Total++
            if ($r.outcome -eq 'Failed') { $result[$class].Failed++ }
        }
    }
    return $result
}

# Скільки тестів дав запитаний клас (імʼя без простору імен збігається з кінцем className).
function Get-RequestedClassTotal([hashtable] $Counts, [string] $Name) {
    $total = 0; $failed = 0
    foreach ($k in $Counts.Keys) {
        if ($k -eq $Name -or $k.EndsWith(".$Name", [System.StringComparison]::Ordinal) -or $k.EndsWith("+$Name", [System.StringComparison]::Ordinal)) {
            $total += $Counts[$k].Total; $failed += $Counts[$k].Failed
        }
    }
    return [pscustomobject] @{ Total = $total; Failed = $failed }
}

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $root

# ── ✎ 2026-12-23 (ci-lane-test-filter): ручний запуск з явним переліком класів. Diff не читається.
$requested = @(Assert-LaneFilter $ClassFilter)
if ($requested.Count -gt 0) {
    Write-Host "lane-affected: NOT an acceptance run - filter: $($requested -join ', ')"
    $summary = $env:GITHUB_STEP_SUMMARY
    $lookup = [ordered] @{}
    $missing = @()
    foreach ($name in $requested) {
        $short = ($name -split '\.')[-1]
        $hits = @(& git grep -l -E -e "class\s+$short\b" -- 'tests/*.cs' 2>$null | Where-Object { $_ -and $_ -notmatch '/(obj|bin)/' })
        $projects = @($hits | ForEach-Object { if (($_ -replace '\\', '/') -match '^tests/([^/]+\.Tests)/') { $Matches[1] } } | Sort-Object -Unique |
            Where-Object { Test-Path -LiteralPath (Join-Path $root "tests/$_/$_.csproj") })
        if ($projects.Count -eq 0) { $missing += $name; continue }
        foreach ($p in $projects) {
            if (-not $lookup.Contains($p)) { $lookup[$p] = [System.Collections.Generic.List[string]]::new() }
            $lookup[$p].Add($name)
        }
        Write-Host ("lane-affected: {0} -> {1}" -f $name, ($projects -join ', '))
    }
    if ($missing.Count -gt 0) {
        Write-Host "::error::lane-affected: клас не знайдено в tests/**: $($missing -join ', ') - нуль знайдених тестів = червоне."
        if ($summary) { "NOT an acceptance run`n`nClass not found: $($missing -join ', ')" | Out-File -FilePath $summary -Append -Encoding utf8 }
        exit 1
    }
    if ($Plan) {
        if ($env:GITHUB_OUTPUT) { 'has_work=true' | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8 }
        return
    }
    if (-not $Run) { return }

    $trxDir = Join-Path ([System.IO.Path]::GetTempPath()) ("ecr-lane-filter-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $trxDir | Out-Null
    $failedProjects = @()
    foreach ($p in $lookup.Keys) {
        $filter = (@($lookup[$p] | Sort-Object -Unique | ForEach-Object { Get-LaneClassFilter $_ })) -join '|'
        Write-Host "::group::dotnet test $p (--filter $filter)"
        & dotnet test (Join-Path $root "tests/$p/$p.csproj") -c Release --nologo --logger 'console;verbosity=normal' `
            --logger "trx;LogFileName=$p.trx" --results-directory $trxDir --filter $filter
        if ($LASTEXITCODE -ne 0) { $failedProjects += "$p (код $LASTEXITCODE)" }
        Write-Host '::endgroup::'
    }
    $counts = Get-TrxClassCounts $trxDir
    $lines = @('NOT an acceptance run', '', '| class | tests | failed |', '|---|---|---|')
    $zero = @()
    foreach ($name in $requested) {
        $c = Get-RequestedClassTotal $counts (($name -split '\.')[-1])
        $lines += "| $name | $($c.Total) | $($c.Failed) |"
        if ($c.Total -eq 0) { $zero += $name }
    }
    $lines | ForEach-Object { Write-Host $_ }
    if ($summary) { $lines | Out-File -FilePath $summary -Append -Encoding utf8 }
    if ($zero.Count -gt 0) {
        Write-Host "::error::lane-affected: жоден тест не запустився для: $($zero -join ', ') - нуль тестів = червоне."
        exit 1
    }
    if ($failedProjects.Count -gt 0) {
        Write-Host "::error::lane-affected: впали проєкти: $($failedProjects -join '; ')"
        exit 1
    }
    exit 0
}

if ($Files) { $Files = @($Files | ForEach-Object { $_ -split ',' } | Where-Object { $_ }) }
if (-not $Files) {
    $mb = (& git merge-base $Base HEAD).Trim()
    if (-not $mb) { throw "Немає merge-base з $Base — fetch-depth: 0?" }
    $Files = @(& git diff --name-only --diff-filter=AMR $mb HEAD)
}

$classRx = [regex] '(?m)^\s*(?:(?:public|internal|private|protected)\s+)?(?:(?:sealed|static|abstract|partial|unsafe)\s+)*class\s+([A-Za-z_][A-Za-z0-9_]*)'
$byProject = [ordered] @{}

foreach ($f in $Files) {
    $norm = $f -replace '\\', '/'
    if (-not ($norm -match '^tests/([^/]+\.Tests)/.+\.cs$')) { continue }
    $project = $Matches[1]
    if ($norm -match '/(obj|bin)/') { continue }
    $path = Join-Path $root $norm
    if (-not (Test-Path -LiteralPath $path)) { continue }
    if (-not (Test-Path -LiteralPath (Join-Path $root "tests/$project/$project.csproj"))) { continue }

    $text = Get-Content -LiteralPath $path -Raw -Encoding UTF8
    foreach ($m in $classRx.Matches($text)) {
        if (-not $byProject.Contains($project)) { $byProject[$project] = [System.Collections.Generic.HashSet[string]]::new() }
        [void] $byProject[$project].Add($m.Groups[1].Value)
    }
}

# ── Добір за зміненим кодом: тестові файли, що згадують імʼя зміненого типу.
$changedTypes = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($f in $Files) {
    $norm = $f -replace '\\', '/'
    if ($norm -notmatch '^src/.+\.cs$' -or $norm -match '/(obj|bin|Migrations)/') { continue }
    $name = ([System.IO.Path]::GetFileName($norm) -split '\.')[0]
    if ($name.Length -ge 6 -and $name -match '^[A-Za-z_][A-Za-z0-9_]*$') { [void] $changedTypes.Add($name) }
}

$impactHits = @{}
foreach ($type in ($changedTypes | Sort-Object)) {
    $found = @(& git grep -l -w -F -e $type -- 'tests/*.cs' 2>$null | Where-Object { $_ -and $_ -notmatch '/(obj|bin)/' })
    if ($found.Count -eq 0) { continue }
    if ($found.Count -gt $MaxFilesPerType) {
        # Спільний тип: лишаються тестові файли, названі за ним самим (PatchCellsHandler -> *PatchCells*), не більше межі.
        $stem = $type -replace '(Handler|Service|Store|Controller|Validator|Repository|Reader|Writer|Provider|Factory|Job|Endpoints?)$', ''
        $named = @()
        if ($stem.Length -ge 6) {
            $named = @($found | Where-Object { [System.IO.Path]::GetFileName($_) -like "*$stem*" } | Select-Object -First $MaxFilesPerType)
        }
        if ($named.Count -eq 0) {
            Write-Host "lane-affected: тип $type згадують $($found.Count) тестових файлів (> $MaxFilesPerType) — спільний тип, добір за ним пропущено."
            continue
        }
        Write-Host "lane-affected: тип $type згадують $($found.Count) тестових файлів — узято $($named.Count), названих за ним."
        $found = $named
    }
    foreach ($file in $found) { $impactHits[$file] = 1 + [int] $impactHits[$file] }
}

$impactCount = 0
foreach ($file in ($impactHits.Keys | Sort-Object { - $impactHits[$_] }, { $_ })) {
    if ($impactCount -ge $MaxImpactClasses) {
        Write-Host "lane-affected: добір за зміненим кодом обрізано на $MaxImpactClasses класах (решту покаже повний набір)."
        break
    }
    $norm = $file -replace '\\', '/'
    if (-not ($norm -match '^tests/([^/]+\.Tests)/.+\.cs$')) { continue }
    $project = $Matches[1]
    $path = Join-Path $root $norm
    if (-not (Test-Path -LiteralPath $path)) { continue }
    if (-not (Test-Path -LiteralPath (Join-Path $root "tests/$project/$project.csproj"))) { continue }

    $text = Get-Content -LiteralPath $path -Raw -Encoding UTF8
    foreach ($m in $classRx.Matches($text)) {
        if (-not $byProject.Contains($project)) { $byProject[$project] = [System.Collections.Generic.HashSet[string]]::new() }
        if ($byProject[$project].Add($m.Groups[1].Value)) { $impactCount++ }
    }
}
if ($changedTypes.Count -gt 0) {
    Write-Host "lane-affected: змінених типів у src — $($changedTypes.Count); класів, доданих за згадкою, — $impactCount."
}

$entries = foreach ($p in $byProject.Keys) {
    $classes = @($byProject[$p] | Sort-Object)
    [pscustomobject] @{
        Project = $p
        Classes = $classes
        Filter  = ($classes | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
    }
}
$entries = @($entries)

if ($entries.Count -eq 0) {
    Write-Host 'lane-affected: у diff немає змінених тестових класів — нічого запускати (Evidence покриває Category!=Integration).'
}
else {
    foreach ($e in $entries) {
        Write-Host ("lane-affected: {0} — {1} клас(ів): {2}" -f $e.Project, $e.Classes.Count, ($e.Classes -join ', '))
    }
}

if ($Plan) {
    if ($env:GITHUB_OUTPUT) {
        "has_work=$(if ($entries.Count -gt 0) { 'true' } else { 'false' })" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    }
    return
}

if (-not $Run) { return }

$failed = @()
foreach ($e in $entries) {
    Write-Host "::group::dotnet test $($e.Project)"
    & dotnet test (Join-Path $root "tests/$($e.Project)/$($e.Project).csproj") -c Release --nologo `
        --logger 'console;verbosity=normal' --filter $e.Filter
    $code = $LASTEXITCODE
    Write-Host '::endgroup::'
    # 8 = «жоден тест не відповідає фільтру» у `dotnet test` не завжди; нульовий збіг класу
    # (клас без тестів — фікстура, база) — не помилка, але помилка збірки/тесту — так.
    if ($code -ne 0) { $failed += "$($e.Project) (код $code)" }
}

if ($failed.Count -gt 0) {
    Write-Host "::error::lane-affected: впали проєкти: $($failed -join '; ')"
    exit 1
}
exit 0
