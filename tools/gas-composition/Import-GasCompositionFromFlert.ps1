<#
.SYNOPSIS
  Разовий імпорт складу газу FLERT → ECR як крок вікна (D-NEW, людина 24.11): спершу сухий прогін, потім імпорт і звірка.

.DESCRIPTION
  -DryRun (типово): лише ЧИТАЄ. Джерело — показники запиту з файлу -SourceMetricsQueryFile (одним рядком: кількості
  потоків, кейсів, складів, ненульових компонентів, Σ мол.% і CHECKSUM_AGG(CHECKSUM(TypeId, Component, MolPct)) — так само, як
  рахує ECR нижче); ECR — чи вже є потоки (є — імпорт неможливий, вихід 2).
  ⛔ no-hardcode-sources AC-3 (людина 14.12): імена таблиць, процедури й бази джерела — факти майданчика, у репозиторії їх
  немає; текст запиту показників тримає оператор вікна поза git.
  -VerifyOnly: лише звірка вже імпортованого ECR із FLERT (кількості, Σ, контрольна сума); вихід 3 при розбіжності.
  -Apply: те саме, далі POST /api/v1/gas-composition/import від імені оператора (права GasComposition.Edit і
  Integration.Manage), очікування прогону itg.MaintenanceRun «flert-composition-sync» і звірка ECR з FLERT тими самими
  кількостями й контрольними сумами. Розбіжність — вихід 3.

  ⛔ У FLERT скрипт не пише нічого (лише SELECT). Імпорт робить застосунок. З'єднання — джерело ext.DataSource з кодом
  -DataSourceCode. Немає — -Apply заводить його сам через POST /api/v1/data-sources від імені оператора
  (журнал структурних змін пише застосунок): транспорт Sql, Windows-вхід служби ECR (Integrated Security, без SQL-логіна
  і без секрету), сервер -FlertEndpointServer (типово -FlertServer), каталог -FlertDatabase. Сухий прогін лише друкує, що
  заведе. Наявне джерело не змінюється: вимкнене чи не-Sql — відмова (вихід 4). Запит — Flert:Sync:CompositionQuery з
  appsettings (EXEC <схема>.<процедура>;), якщо його не перекрито ECR_Secrets__Sql__<код>__CompositionQuery.
  Повторний запуск безпечний: у непорожню базу імпорт відмовляє.

.EXAMPLE
  powershell -File tools/gas-composition/Import-GasCompositionFromFlert.ps1 -EcrServer localhost -EcrDatabase EcrLandUi -FlertServer <сервер> `
    -FlertDatabase <база> -DataSourceCode <код> -SourceMetricsQueryFile <файл.sql>
.EXAMPLE
  $cred = Get-Credential; powershell -File tools/gas-composition/Import-GasCompositionFromFlert.ps1 -EcrServer localhost -EcrDatabase EcrLandUi `
    -FlertServer <сервер> -FlertDatabase <база> -DataSourceCode <код> -SourceMetricsQueryFile <файл.sql> -Apply -BaseUrl https://ecr.local -Credential $cred
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $EcrServer,
    [Parameter(Mandatory)] [string] $EcrDatabase,
    [Parameter(Mandatory)] [string] $FlertServer,
    [Parameter(Mandatory)] [string] $FlertDatabase,
    [Parameter(Mandatory)] [string] $DataSourceCode,
    [Parameter(Mandatory)] [string] $SourceMetricsQueryFile,
    [string] $FlertEndpointServer,
    [switch] $Apply,
    [switch] $VerifyOnly,
    [string] $BaseUrl,
    [System.Management.Automation.PSCredential] $Credential,
    [int] $TimeoutMinutes = 15
)

$ErrorActionPreference = 'Stop'

function Invoke-Sql([string] $Server, [string] $Database, [string] $Query) {
    $file = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($file, "SET NOCOUNT ON;`n" + $Query, (New-Object Text.UTF8Encoding $false))
        $out = & sqlcmd -S $Server -E -d $Database -b -I -W -h -1 -s '|' -f 65001 -i $file
        if ($LASTEXITCODE -ne 0) { throw "sqlcmd ($Server/$Database) повернув $LASTEXITCODE`n$($out -join "`n")" }
        # ⚠ Кома: інакше масив з одного рядка PowerShell розгортає в рядок, і [0] — перший СИМВОЛ.
        return ,@($out | Where-Object { $_ -and $_.Trim() })
    }
    finally { Remove-Item $file -ErrorAction SilentlyContinue }
}

# Джерело: показники з файлу оператора (поза git) — кількості, Σ і контрольна сума, тими самими правилами, що й ECR нижче.
if (-not (Test-Path -LiteralPath $SourceMetricsQueryFile)) { throw "Немає файлу запиту показників джерела: $SourceMetricsQueryFile" }
$flertQuery = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $SourceMetricsQueryFile).Path)

# ECR: ті самі показники з довідників складу газу за системною роллю (живі, увімкнені рядки).
$ecrQuery = @'
DECLARE @stream int = (SELECT Id FROM cfg.RegistryDef WHERE SystemRole = N'gas.stream');
DECLARE @case int = (SELECT Id FROM cfg.RegistryDef WHERE SystemRole = N'gas.case');
DECLARE @comp int = (SELECT Id FROM cfg.RegistryDef WHERE SystemRole = N'gas.composition');
WITH c AS (
  SELECT e.Id, MAX(CASE WHEN f.Code = N'LEGACY_TYPE_ID' THEN CAST(v.ValueNumeric AS int) END) AS TypeId,
               MAX(CASE WHEN f.Code = N'LEGACY_COMPOSITION_ID' THEN CAST(v.ValueNumeric AS int) END) AS CompId
    FROM dic.RegistryEntry e
    JOIN dic.RegistryValue v ON v.RegistryEntryId = e.Id
    JOIN cfg.RegistryFieldDef f ON f.Id = v.RegistryFieldDefId
   WHERE e.RegistryDefId = @case AND e.IsDeleted = 0
   GROUP BY e.Id
), r AS (
  SELECT c.TypeId, ce.Code AS Component, mv.ValueNumeric AS MolPct
    FROM dic.RegistryEntry re
    JOIN dic.RegistryValue cv ON cv.RegistryEntryId = re.Id
    JOIN cfg.RegistryFieldDef cf ON cf.Id = cv.RegistryFieldDefId AND cf.Code = N'CASE'
    JOIN c ON c.Id = cv.ValueRefEntryId
    JOIN dic.RegistryValue pv ON pv.RegistryEntryId = re.Id
    JOIN cfg.RegistryFieldDef pf ON pf.Id = pv.RegistryFieldDefId AND pf.Code = N'COMPONENT'
    JOIN dic.RegistryEntry ce ON ce.Id = pv.ValueRefEntryId
    JOIN dic.RegistryValue mv ON mv.RegistryEntryId = re.Id
    JOIN cfg.RegistryFieldDef mf ON mf.Id = mv.RegistryFieldDefId AND mf.Code = N'MOL_PCT'
   WHERE re.RegistryDefId = @comp AND re.IsDeleted = 0 AND re.IsActive = 1
)
SELECT (SELECT COUNT(*) FROM dic.RegistryEntry WHERE RegistryDefId = @stream AND IsDeleted = 0),
       (SELECT COUNT(*) FROM c), (SELECT COUNT(DISTINCT CompId) FROM c), (SELECT COUNT(*) FROM r),
       (SELECT CAST(SUM(CAST(MolPct AS decimal(38, 16))) AS nvarchar(60)) FROM r),
       (SELECT CHECKSUM_AGG(CHECKSUM(TypeId, Component, CAST(MolPct AS decimal(28, 16)))) FROM r);
'@

$names = 'потоки', 'кейси (версії)', 'склади', 'ненульові компоненти', 'Σ мол.% усіх компонентів', 'контрольна сума'

function Read-Metrics([string] $Server, [string] $Database, [string] $Query) {
    return ((Invoke-Sql $Server $Database $Query)[0] -split '\|') | ForEach-Object { $_.Trim() }
}

function Get-EcrStreams {
    $rows = Invoke-Sql $EcrServer $EcrDatabase @'
SELECT COUNT(*) FROM dic.RegistryEntry e JOIN cfg.RegistryDef d ON d.Id = e.RegistryDefId WHERE d.SystemRole = N'gas.stream' AND e.IsDeleted = 0;
'@
    return [int]$rows[0]
}

Write-Host "FLERT ($FlertServer/$FlertDatabase) — лише читання:"
$flert = Read-Metrics $FlertServer $FlertDatabase $flertQuery
for ($i = 0; $i -lt $names.Count; $i++) { Write-Host ("  {0,-28} {1}" -f $names[$i], $flert[$i]) }

function Compare-Metrics {
    $ecr = Read-Metrics $EcrServer $EcrDatabase $ecrQuery
    $bad = 0
    Write-Host ("  {0,-28} {1,-32} {2}" -f 'показник', 'FLERT', 'ECR')
    for ($i = 0; $i -lt $names.Count; $i++) {
        $same = $flert[$i] -eq $ecr[$i]
        if (-not $same) { $bad++ }
        Write-Host ("  {0,-28} {1,-32} {2} {3}" -f $names[$i], $flert[$i], $ecr[$i], $(if ($same) { 'OK' } else { 'РОЗБІЖНІСТЬ' }))
    }

    if ($bad -gt 0) { Write-Host "Розбіжностей: $bad — імпорт не прийнято."; exit 3 }
    Write-Host 'ECR збігається з FLERT за кількостями, Σ і контрольною сумою.'
    exit 0
}

if ($VerifyOnly) { Compare-Metrics }

$existing = Get-EcrStreams
Write-Host "ECR ($EcrServer/$EcrDatabase): потоків складу газу — $existing"
if ($existing -gt 0) {
    Write-Host 'ECR уже має склад газу: імпорт у непорожню базу заборонено (правки ECR не перетираються). Нічого не робимо.'
    exit 2
}

# Джерело FLERT у ECR: є — лише перевіряємо; немає — -Apply заведе його через API (журнал структурних змін).
if (-not $FlertEndpointServer) { $FlertEndpointServer = $FlertServer }
$sourceEndpoint = "Server=$FlertEndpointServer;Integrated Security=True;TrustServerCertificate=True;Application Intent=ReadOnly"
$sourceRow = Invoke-Sql $EcrServer $EcrDatabase "SELECT Id, Transport, IsActive, Endpoint, ISNULL(Catalog, N'-') FROM ext.DataSource WHERE Code = N'$($DataSourceCode -replace "'", "''")';"
$createSource = $sourceRow.Count -eq 0
if ($createSource) {
    Write-Host "Джерела «$DataSourceCode» в ECR немає. $(if ($Apply) { 'Заводжу' } else { '-Apply заведе' }) через POST /api/v1/data-sources:"
    Write-Host "  код $DataSourceCode, транспорт Sql, адреса «$sourceEndpoint», каталог $FlertDatabase,"
    Write-Host '  вхід — обліковий запис служби ECR (Windows), SQL-логін і секрет не потрібні; запис — у журнал структурних змін.'
    Write-Host '  ⚠ Обліковому запису служби ECR потрібне право EXECUTE на процедуру з Flert:Sync:CompositionQuery (runbook §4.3).'
}
else {
    $cols = $sourceRow[0] -split '\|'
    Write-Host "Джерело «$DataSourceCode» вже є (Id $($cols[0]), транспорт $($cols[1]), увімкнене $($cols[2]), каталог $($cols[4])) — не змінюю."
    if ($cols[1].Trim() -ne '2' -or $cols[2].Trim() -ne '1') {
        Write-Host "Джерело «$DataSourceCode» не є увімкненим SQL-джерелом: виправте його в «Інтеграція → Джерела» і повторіть. Нічого не робимо."
        exit 4
    }
}
Write-Host "Запит знімка: Flert:Sync:CompositionQuery з appsettings, якщо не перекрито ECR_Secrets__Sql__$($DataSourceCode)__CompositionQuery."

if (-not $Apply) {
    Write-Host 'Сухий прогін: нічого не записано. Для імпорту — той самий виклик із -Apply -BaseUrl … -Credential ….'
    exit 0
}

if (-not $BaseUrl -or -not $Credential) { throw '-Apply вимагає -BaseUrl і -Credential (оператор із правами GasComposition.Edit та Integration.Manage).' }

$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$login = @{ userName = $Credential.UserName; password = $Credential.GetNetworkCredential().Password } | ConvertTo-Json -Compress
Invoke-WebRequest -UseBasicParsing -Uri "$BaseUrl/api/v1/login/local" -Method POST -ContentType 'application/json; charset=utf-8' `
    -Body ([Text.Encoding]::UTF8.GetBytes($login)) -WebSession $session -TimeoutSec 120 | Out-Null

if ($createSource) {
    $body = @{
        code = $DataSourceCode; transport = 'Sql'; endpoint = $sourceEndpoint; catalog = $FlertDatabase; isActive = $true
        nameL10n = @{ en = 'FLERT (gas composition, read only)'; ru = 'FLERT (состав газа, только чтение)'; kz = 'FLERT (газ құрамы, тек оқу)' }
    } | ConvertTo-Json -Compress
    $created = Invoke-WebRequest -UseBasicParsing -Uri "$BaseUrl/api/v1/data-sources" -Method POST -ContentType 'application/json; charset=utf-8' `
        -Body ([Text.Encoding]::UTF8.GetBytes($body)) -WebSession $session -TimeoutSec 120
    Write-Host "Джерело заведено: HTTP $([int]$created.StatusCode)"
}

$lastRun = [long]((Invoke-Sql $EcrServer $EcrDatabase "SELECT ISNULL(MAX(Id), 0) FROM itg.MaintenanceRun WHERE JobCode = N'flert-composition-sync';")[0])
$accepted = Invoke-WebRequest -UseBasicParsing -Uri "$BaseUrl/api/v1/gas-composition/import" -Method POST -WebSession $session -TimeoutSec 120
Write-Host "Імпорт поставлено: $($accepted.Content)"

$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
do {
    Start-Sleep -Seconds 10
    $run = Invoke-Sql $EcrServer $EcrDatabase "SELECT TOP 1 Status, ISNULL(LEFT(DetailsJson, 400), N'') FROM itg.MaintenanceRun WHERE JobCode = N'flert-composition-sync' AND Id > $lastRun AND FinishedAt IS NOT NULL ORDER BY Id;"
} while ($run.Count -eq 0 -and (Get-Date) -lt $deadline)

if ($run.Count -eq 0) { throw "Імпорт не завершився за $TimeoutMinutes хв — перевірте Jobs у застосунку." }
Write-Host "Прогін: $($run[0])"

Compare-Metrics
