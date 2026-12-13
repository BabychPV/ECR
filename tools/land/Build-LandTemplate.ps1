<#
.SYNOPSIS
    Будує в ECR повний шаблон Land (усі 20 звітних аркушів Excel-шаблону RDS_xxx_Template_Land_2026_v1.0.4.0)
    і базу для UI-приймальної: довідники, одиниці, шапка Contract, методології AF з рулами/прив'язками,
    проєкт, ролі й користувачі, документи.

.DESCRIPTION
    Джерело структури — docs/delivery/reference-data/land-template/land-template.model.json (генерується
    розбором xlsm; див. README.md поруч). Скрипт ідемпотентний: кожен крок спершу читає стан за кодом
    і створює лише відсутнє; повторний запуск дає 0 змін. «З нуля» = нова порожня база (tools/setup-dev-db.ps1)
    + один запуск цього скрипта.

    Етапи (-Stage): Accounts, Units, Registries, Contract, Template, Project, Methodologies, Documents, All.
      Accounts      ролі й користувачі (паролі генеруються, пишуться у -AccountsFile, не в репозиторій)
      Units         одиниці, яких немає в каталозі (mg/l, kg/h, t/h, thous. m3)
      Registries    довідники з моделі (DropdownList/Configuration) — NAME + display EN/RU
      Contract      довідники вкладки «2. Contract» (tools/land/Import-ContractDictionaries.ps1)
      Template      шаблон LAND_UI: аркуші/таблиці/колонки/рядки/формули/правила; шапка (Apply-ContractHeader.ps1); публікація
      Project       політика періодів, проєкт, ролі-гранти, маршрут погодження, відкриття періодів
      Methodologies імпорт пакета AF, рули, прив'язки виходів, golden-тести, публікація другою особою
      Documents     документи з даними (синтетика + -GoldenDir)
      LandParity    (лише явно, в All не входить) правила категорії C11/C12 з af-land-category-rules.json, склад речовин
                    версії з суфіксів категорій констант, аргументи тест-кейсу PARITY_1 для правила категорії
                    ⚠ Порядок: LandParity виконується ПЕРЕД Methodologies (у одному запуску скрипт сам ставить його
                    першим). Methodologies створює прив'язки колонок результатів LP-08 (вимкнені теж), а перевірка
                    правила категорії звіряє @-аргументи з колонками ВСІХ прив'язок: після Methodologies усі
                    PUT category-rule дають 422 ECR-CALC-0422 categoryRuleUnknownArgument (D1, RC E).
                    Схема: імпорт C11/C12 -> -Stage LandParity -> -Stage Methodologies (повторно, створює прив'язки).
      CompositionMass (лише явно, в All не входить) у формулах ЧЕРНЕТОК C11_01/02/10, C12_01/03 токен @CompositionMass
                    замінюється фрагментом складу по речовині (DOCVALUE документа HSE400, довідники LAND_HSE400_STREAM/_SUBSTANCE,
                    CURRENT_SUBSTANCE()); потребує довідника LAND_HSE400_SUBSTANCE (Registries або
                    Import-LandHse400Substance.ps1). Чернетку з фрагментом сам переводить у NumericMode=Strict
                    (✎ D-426: у Legacy дозволені REG*/CURRENT_SUBSTANCE/SUBSTANCE_APPLICABLE; Strict лишається для CONVERT/Ln/ifs/SUBSTANCE і для методологій, чий склад задає Stage CompositionMass, окрім мостів над String OperatingTime - C11_01/02 лишаються Legacy); -KeepNumericMode вимикає
                    цей перехід і версії вище за Legacy
      SubstanceApplicability (лише явно, в All не входить) правило категорії ЧЕРНЕТОК із моделі
                    (substanceApplicability.methodologies) обгортається SUBSTANCE_APPLICABLE(...): речовина, якої немає
                    у списку кодів рядка старого C# (потік / InvNum / NAE), для рядка пропускається - кількість рядків
                    результату збігається зі старою системою. Потребує довідника LAND_SUBSTANCE_APPLICABILITY
                    (-Stage Registries) і версії вище за Legacy; повтор - 0 змін; LandParity обгортку не скидає
      MassFraction  (лише явно, в All не входить; -Stage CompositionMass виконує його теж) у формулах ЧЕРНЕТКИ C11_11_04
                    токен @Land_MassFraction замінюється фрагментом if(CURRENT_SUBSTANCE() = '415', @Land_MassFraction_0415,
                    ...) з моделі (argumentBridges.massFraction); версії рівня Legacy ставиться Strict. Довідник
                    LAND_NAE_GROUP (Land_Power, Category1) заводить етап Registries або Import-LandNaeGroup.ps1
      ParityBranch  (лише явно, в All не входить; запускати ПІСЛЯ Methodologies і CompositionMass) у ЧЕРНЕТЦІ ECW_C12_02
                    формули type2 компонентів 301/304/330/337 (ECW_EC_tons|gsec_<код>_type2) обгортаються
                    if(@Land_Measure_Component_<код> = NULL, <вираз>, NULL): за наявного значення компонента виходить лише
                    type1 (як у старому коді), інакше лише type2; код 415 і type1 не чіпаються; аргумент додається до
                    списку формули. Публікації не робить; повтор - 0 змін
      OptionalArguments (лише явно, в All не входить; запускати ПІСЛЯ Methodologies, CompositionMass, ParityBranch) у
                    ЧЕРНЕТКАХ методологій з моделі (argumentBridges.optionalArguments: C11_10, C11_11_03, C11_16, D-397) у
                    списку аргументів формул елемент аргументу, якого старий код не передає для частини таблиць, отримує
                    маркер `?` (`@Land_Measure_OperatingTime?`): ECR-CALC-0438 колонки не вимагає, відсутня комірка = null.
                    NULL-мости не будуються. Публікації не робить; повтор - 0 змін
      ArgumentSuffix (лише явно, в All не входить; запускати ПІСЛЯ Methodologies, CompositionMass, ParityBranch і ПЕРЕД
                    OptionalArguments) K1: у ЧЕРНЕТКАХ методологій з моделі (argumentBridges.argumentSuffixes: C11_01,
                    C11_02, C11_11_02) токен аргументу (`@Land_Measure_OperatingTime`) у виразі й списку аргументів формул
                    замінюється суфіксованим (`@Land_Measure_OperatingTime__ECW_C11_01`), кінцевий `?` і чужі елементи
                    списку зберігаються; у PARITY_1 додається суфіксований аргумент з тим самим значенням. Публікації
                    не робить; повтор - 0 змін
      RequiredInputs (лише явно, в All не входить) у ЧЕРНЕТКАХ методологій з LandRequiredInputs.Lib.ps1 реєструє
                    обов'язкові входи (колонки, без яких методологія не рахує; чотири колонки T3_00 для C05_01..05 - людина
                    10.11) з рівнем -RequiredInputSeverity (Warn типово, Block після репетиції). Чернетку V(n+1) створює лише
                    з -RequiredInputsCreateDrafts і лише коли є що реєструвати; чернетку з іншою назвою не чіпає.
                    Публікації не робить; повтор - 0 змін; без -RequiredInputsCreateDrafts - лише перелік.
                    З -GoldenTestDocumentId/-GoldenTestPeriodKey golden-тести чернетки V<n> (і вже наявної) -> цей
                    документ/період (інакше публікація: ECR-CALC-0422 «Golden test … has no period»)
      YearMonths    (лише явно, в All не входить; LAND-YEAR L4, Land 1.0.17.0) перебудова моделі під річний аркуш у пам'яті:
                    немісячні Calculated і місячно-залежні Formula -> _M01.._M12 (по виходу, групи MB_O_<код>), селектори
                    «(current period)» прибрано (псевдоніми місяця), річні підсумки - лише як у xlsm (land-year-totals.json).
                    Потребує -Layout YearWithMonthColumns; -YearMonthsPlanOut <файл поза репо> - план JSON.
                    ✎ B5 17.11: разом з Template/Methodologies ЗАСТОСОВУЄ план (LandYearMonthsApply.Lib.ps1): клон останньої
                    опублікованої PerMonthCopies (1.0.18.0) у наступну (1.0.19.0) або -YearMonthsTargetVersion; чернетка цілі -
                    продовження; опублікована ціль з іншою розкладкою - відмова; колонки +/- (SQL, м'яко) і порядок, формули,
                    групи виходів, розкладка, псевдоніми місяця (PUT лише за різниці), публікація; Methodologies - прив'язки
                    виходів до 12 місячних колонок (GET, PUT лише відсутніх). -DryRun - план по кроках без мережі.
    ⛔ Не запускати проти робочої бази замовника. Скрипт нічого не видаляє, окрім явного
    -PruneStaleTables (м'яке видалення таблиць чернетки, яких немає в моделі; без прапора - лише попередження).
    Формули колонок наявної чернетки-клону порівнюються з моделлю й оновлюються (D-YE-1). Прод-БД старої системи тут
    НЕ читається (набір із прода — окремий локальний скрипт, не в репозиторії).

.PARAMETER BaseUrl            Адреса API (за замовчуванням http://localhost:5094).
.PARAMETER ModelPath          land-template.model.json.
.PARAMETER AfPackage          Пакет методологій AF (JSON ecr-methodology-package).
.PARAMETER AccountsFile       Файл «користувач<TAB>пароль<TAB>роль» (створюється/доповнюється; поза репозиторієм).
                              Без параметра - `<корінь репозиторію>\.sync-local\land-accounts.local.txt` (каталог у .gitignore).
.PARAMETER BootstrapPassword  Пароль bootstrap, якщо його ще немає в -AccountsFile (SecureString).
.PARAMETER GoldenDir          Каталог golden-*.csv (локальні, поза репозиторієм); без нього тести беруться зі спеки (P1..P5).
.PARAMETER Stage              Етапи.
.PARAMETER PruneStaleTables   LP-28: м'яко видалити з чернетки таблиці, яких немає в моделі (DELETE sheets/{аркуш}/tables/{код};
                              сервер відмовляє, коли у версії є документи). Без прапора - лише попередження зі списком кодів.
                              ⚠ Не на першій чернетці після publish: Prune до migrate-version (tableRenames T9a_03/06/07 -> T9a_17a/21a/21b)
                              блокує перенос документів (dataLoss). Порядок - README, «Порядок етапів стенда» (RC32 F1/F2).
.PARAMETER KnownStaleTables   Коди "АРКУШ/ТАБЛИЦЯ" (або лише код таблиці), які не вважати застарілими.
.PARAMETER KeepNumericMode    -Stage CompositionMass: не переводити чернетки з фрагментом складу в NumericMode=Strict
                              (за замовчуванням переводить, окрім методологій із мостом над String OperatingTime; ✎ D-426: REG*/CURRENT_SUBSTANCE/SUBSTANCE_APPLICABLE у Legacy дозволені).
.PARAMETER OnlyMethodology    Етапи LandParity, CompositionMass, SubstanceApplicability: обробити лише ці коди методологій
                              (напр. ECW_C12_03). Порожньо - усі методології етапу (як раніше).
.PARAMETER DryRun             Лише читання й підрахунок.
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = $(if ($env:ECR_BASE_URL) { $env:ECR_BASE_URL } else { 'http://localhost:5094' }),
    [string]$ModelPath,
    [string]$AfPackage,
    # -Stage LegacyRules: пакет правил рядків ecr-methodology-rules (tools/Ecr.MethodologyImport export --sql ... --rules-out), лише поза репозиторієм.
    [string]$LegacyRules,
    # -Stage LegacyPublish: рядок підключення до ЛОКАЛЬНОЇ копії старої системи (лише читання) - джерело одного реального рядка для золотого знімка.
    [string]$LegacySqlConnection,
    [string]$AccountsFile,
    # Обліковий запис етапів збірки (вхід, Import-ContractDictionaries, Apply-ContractHeader); пароль - з -AccountsFile за
    # цим ключем. Етап Accounts і далі створює саме land-owner і land-reviewer.
    [string]$BuildUser = 'land-owner',
    # Етап Template: типово - свіжий клон останньої опублікованої версії (наявна чернетка не чіпається); -ReuseDraft -
    # явна згода продовжити в наявній чернетці (стара поведінка).
    [switch]$ReuseDraft,
    # P-1123-4: одиниці моделі на НАЯВНИХ Formula/Calculated колонках клону. Типово ВИМКНЕНО: зміна UnitId колонки зі значеннями -
    # guardedWithData у переносі документа (режим Safe відмовляє навіть з acceptGuardedOverwrite; репетиція 23.11: 8 значень
    # Density/FuelLowerHeating doc 96). Вмикати лише за рішенням про перенос (див. W15z-window-plan §6).
    [switch]$SyncFormulaUnits,
    [securestring]$BootstrapPassword,
    [string]$GoldenDir,
    [ValidateSet('LegacyRules', 'LegacyBindings', 'LegacyPublish', 'Accounts', 'Units', 'Registries', 'Contract', 'Template', 'Project', 'Documents', 'Methodologies', 'RowFilter', 'T7bStatus', 'SubstanceApplicability', 'ParityBranch', 'OptionalArguments', 'ArgumentSuffix', 'LookupCompare', 'NaeType', 'BranchGate', 'RequiredInputs', 'YearMonths', 'Data', 'MassFraction', 'LandParity', 'CompositionMass', 'All')]
    [string[]]$Stage = @('All'),
    [ValidateSet('Sql', 'Api')][string]$StructureMode = 'Sql',
    [string]$SqlConnection,
    [string]$TemplateCode = 'LAND_UI',
    [string]$ProjectCode = 'LANDUI2026',
    [int]$Year = 2026,
    [string]$ConfirmStand,
    [ValidateSet('LAND_PERMIT', 'PRM_AIR')][string]$PermitLookup,
    [string]$PermitNumber,
    [string]$PermitPickFile,
    [switch]$FillData,
    [switch]$PruneStaleTables,
    [switch]$KeepNumericMode,
    [string[]]$KnownStaleTables = @(),
    [string[]]$OnlyMethodology = @(),
    # -Stage BranchGate (AN-171/172): створити чернетку V(n+1) з опублікованої версії, якщо чернетки немає.
    [switch]$BranchGateCreateDrafts,
    # -Stage BranchGate: перевести еталонні тести чернетки на наявний документ/період (старий документ 1 видалено 10.11).
    [long]$GoldenTestDocumentId = 0,
    [int]$GoldenTestPeriodKey = 0,
    # -Stage LegacyPublish: мостові аргументи, яких немає в рядку старої системи, дістають значення 1 (знімок на синтетиці; без прапора такий аргумент не передається).
    [switch]$GoldenSyntheticBridgeArgs,
    # -Stage RequiredInputs: рівень вимоги (Warn - попередження, Block - відмова збереження людині) і дозвіл створити
    # чернетку V(n+1) з останньої опублікованої версії, коли чернетки V<n> немає.
    [ValidateSet('Warn', 'Block')][string]$RequiredInputSeverity = 'Warn',
    [switch]$RequiredInputsCreateDrafts,
    # Методології «на утриманні» (Get-LandRequiredInputHeld, напр. ECW_C11_01 до версії AN-165) етап пропускає; прапор знімає це.
    [switch]$RequiredInputsIncludeHeld,
    # Етап Template (D-474): розкладка версії, яку ставимо на чернетці ПЕРЕД публікацією. Координатор 11.11 (варіант E):
    # 1.0.16.0 лишається PerMonthCopies - результати Land місячні (формули з [Period], методології за місяцем), річний аркуш
    # без перемикача показав би січневі числа (docs/build/D474-year-layout-calculated-cells.md). YearWithMonthColumns - лише явно.
    [ValidateSet('YearWithMonthColumns', 'PerMonthCopies')][string]$Layout = 'PerMonthCopies',
    # -Stage YearMonths (LAND-YEAR L4): куди записати план (модель 1.0.17.0, прив'язки, псевдоніми, групи) - лише поза репозиторієм.
    [string]$YearMonthsPlanOut,
    # -Stage YearMonths + Template: у яку версію будувати річну LAND_UI. Порожньо - наступна після останньої опублікованої
    # (1.0.18.0 -> 1.0.19.0); чернетка цього номера - продовження; опублікована річна - повтор без змін.
    [string]$YearMonthsTargetVersion,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$repo = (Resolve-Path (Join-Path $here '..\..')).Path
# Файл акаунтів: дефолту на конкретний диск/стенд немає; без параметра - лише .sync-local у корені репозиторію.
if ([string]::IsNullOrWhiteSpace($AccountsFile)) { $AccountsFile = Join-Path $repo '.sync-local\land-accounts.local.txt' }
$modelFile = $ModelPath
if (-not $modelFile) { $modelFile = Join-Path $repo 'docs\delivery\reference-data\land-template\land-template.model.json' }
$afFile = $AfPackage
if (-not $afFile) { $afFile = Join-Path $repo 'docs\delivery\reference-data\land-template\af-land-package.json' }
. (Join-Path $here 'EcrApi.ps1')
. (Join-Path $here 'Land-CfRules.ps1')
. (Join-Path $here 'Land-RowCellDefaults.ps1')
. (Join-Path $here 'LandTemplateDiff.Lib.ps1')
. (Join-Path $here 'LandMonthBands.Lib.ps1')
. (Join-Path $here 'LandTemplateDraft.Lib.ps1')
. (Join-Path $here 'LandYearMonths.Lib.ps1')
. (Join-Path $here 'LandYearMonthsApply.Lib.ps1')
. (Join-Path $here 'LandLegacyRules.Lib.ps1')
. (Join-Path $here 'LandLegacyPublish.Lib.ps1')
. (Join-Path $here 'LandT7bStatus.Lib.ps1')
Set-StrictMode -Off

# Безпека стенда: лише локальні API і SQL (база з іменем EcrLand*); мутації лише з явним
# -ConfirmStand <адреса>/<база> (наприклад localhost:5094/EcrLandUi).
Assert-LocalBaseUrl $BaseUrl
# -SqlConnection без значення за замовчуванням: дефолт на конкретний стенд мовчки цілив би в живу базу.
# Не задано - база виводиться з -ConfirmStand (`<адреса>/<база>`), лише EcrLand*; інакше відмова.
$effectiveSqlConnection = $SqlConnection
if ([string]::IsNullOrWhiteSpace($effectiveSqlConnection)) {
    $derivedDb = $null
    if ($ConfirmStand -and $ConfirmStand.LastIndexOf('/') -gt 0) { $derivedDb = $ConfirmStand.Substring($ConfirmStand.LastIndexOf('/') + 1).Trim() }
    if ([string]::IsNullOrWhiteSpace($derivedDb) -or $derivedDb -notmatch '^(?i)EcrLand[A-Za-z0-9_]*$') {
        throw "Не задано -SqlConnection, і базу не виведено з -ConfirmStand: потрібен явний -SqlConnection або -ConfirmStand у формі <адреса>/<база> (наприклад localhost:5094/EcrLandUi; база лише EcrLand*). Скрипт не має стенда за замовчуванням. Відмова."
    }
    $effectiveSqlConnection = "Server=localhost;Database=$derivedDb;Integrated Security=true;TrustServerCertificate=true"
}
$standDatabase = Assert-LocalSqlConnection $effectiveSqlConnection
if (-not $DryRun) { Set-EcrStandConfirmation -Stand $ConfirmStand -Url $BaseUrl -Database $standDatabase }
# Дочірні скрипти (API) отримують лише адресу стенду: база їм невідома й не потрібна.
$childStand = if ($ConfirmStand -and $ConfirmStand.LastIndexOf('/') -gt 0) { $ConfirmStand.Substring(0, $ConfirmStand.LastIndexOf('/')) } else { $ConfirmStand }

# Тимчасові 503 (ECR-SYS-0503 databaseBusy) і 429 повторюємо: стенд ділить SQL Server з іншими сесіями.
${function:Invoke-EcrOnce} = ${function:Invoke-Ecr}
# 429: чекаємо рівно Retry-After (ціле число секунд, мін. 1); без заголовка - паузи 2/4/6/8/10 с. Бюджет очікування
# на один виклик - 180 с (вікно квоти перерахунку 60 с, DocumentRecalculateQuota).
function Get-RetryAfterSeconds($Response) {
    $raw = $null
    if ($Response -and $Response.Headers) {
        foreach ($k in @($Response.Headers.Keys)) { if ([string]$k -ieq 'Retry-After') { $raw = [string]$Response.Headers[$k] } }
    }
    $n = 0
    if ($raw -and [int]::TryParse($raw.Trim(), [ref]$n)) { return [Math]::Max(1, $n) }
    return 0
}
function Invoke-Ecr {
    param([Parameter(Mandatory)][string]$Method, [Parameter(Mandatory)][string]$Path, [Alias('Body')]$Payload = $null, [hashtable]$Headers = @{})
    $r = $null
    $waited = 0
    foreach ($try in 1..6) {
        $r = Invoke-EcrOnce -Method $Method -Path $Path -Body $Payload -Headers $Headers
        if ($r.Status -ne 503 -and $r.Status -ne 429) { return $r }
        $pause = 2 * $try
        if ($r.Status -eq 429) { $ra = Get-RetryAfterSeconds $r; if ($ra -gt 0) { $pause = $ra } }
        if ($waited + $pause -gt 180) { break }
        $waited += $pause
        Start-Sleep -Seconds $pause
    }
    return $r
}
# Пейсинг масового перерахунку: не частіше 1 виклику на 2.2 с (< 30/хв, межа користувача).
$script:RecalcLastCall = [DateTime]::MinValue
function Wait-RecalcPace {
    $gap = 2.2 - ([DateTime]::UtcNow - $script:RecalcLastCall).TotalSeconds
    if ($gap -gt 0) { Start-Sleep -Milliseconds ([int][Math]::Ceiling($gap * 1000)) }
    $script:RecalcLastCall = [DateTime]::UtcNow
}

function Want([string]$s) { return ($Stage -contains 'All') -or ($Stage -contains $s) }
function Log([string]$m) { Write-Host ('[{0}] {1}' -f (Get-Date -Format 'HH:mm:ss'), $m) }
function Api {
    param([string]$Method, [string]$Path, $Payload = $null, [hashtable]$Headers = @{}, [int[]]$Ok = @(200, 201, 202, 204))
    $r = Invoke-Ecr -Method $Method -Path $Path -Body $Payload -Headers $Headers
    if ($Ok -notcontains $r.Status) {
        $t = [string]$r.Text
        throw ("{0} {1} -> HTTP {2} {3} {4}" -f $Method, $Path, $r.Status, (Get-EcrErrorCode $r), $t.Substring(0, [Math]::Min(500, $t.Length)))
    }
    return $r
}
function L10n([string]$en, [string]$ru) { $h = @{ en = $en }; if ($ru) { $h.ru = $ru }; return $h }
function NewPassword([string]$prefix) {
    $b = New-Object byte[] 9
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
    return $prefix + '-' + ([Convert]::ToBase64String($b) -replace '[+/=]', 'q') + '-7Zx'
}

# ---------- акаунти ----------
$Acc = @{}
if (Test-Path $AccountsFile) {
    foreach ($ln in Get-Content $AccountsFile) { $p = $ln -split "`t"; if ($p.Count -ge 2) { $Acc[$p[0]] = $p[1] } }
}
function SaveAccount([string]$u, [string]$pw, [string]$role) {
    $Acc[$u] = $pw
    $dir = Split-Path -Parent $AccountsFile
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
    $lines = @()
    if (Test-Path $AccountsFile) { $lines = @(Get-Content $AccountsFile | Where-Object { ($_ -split "`t")[0] -ne $u }) }
    $lines += "$u`t$pw`t$role"
    Set-Content -Path $AccountsFile -Value $lines -Encoding ascii
}
function LoginAs([string]$u) {
    if (-not $Acc.ContainsKey($u)) { throw "Немає пароля акаунта $u у $AccountsFile (спершу -Stage Accounts)." }
    Connect-Ecr -BaseUrl $BaseUrl -User $u -Password (ConvertTo-SecureString $Acc[$u] -AsPlainText -Force)
}
# B98(1): на живому стенді -Stage Template (і будь-який етап, крім Accounts/YearMonths) входить під -BuildUser, але
# облікових записів не створює і -AccountsFile не пише - це робить лише етап Accounts (і лише для land-owner,
# land-reviewer, ...). Тож без рядка -BuildUser у -AccountsFile прогін упав би на першому LoginAs посеред етапу. Чиста
# функція (Pester: tools/tests/Land-BuildUser.Tests.ps1): $null - усе гаразд, інакше текст відмови; пароль не друкує.
function Get-BuildUserCredentialGap {
    param([string[]]$Stages, [string]$User, [hashtable]$Accounts, [string]$AccountsPath, [bool]$FileExists, [string[]]$CreatedUsers)
    $login = @($Stages | Where-Object { $_ -ne 'YearMonths' -and $_ -ne 'Accounts' })
    if ($login.Count -eq 0) { return $null }
    if ($Accounts.ContainsKey($User)) { return $null }
    $withAccounts = ($Stages -contains 'All') -or ($Stages -contains 'Accounts')
    if ($withAccounts -and ($CreatedUsers -contains $User)) { return $null }
    $why = if (-not $FileExists) { "файла -AccountsFile '$AccountsPath' немає" } else { "у -AccountsFile '$AccountsPath' немає рядка для '$User'" }
    $creator = if ($withAccounts) { "етап Accounts створює лише $($CreatedUsers -join ', '), а не '$User'" } else { 'етапи без -Stage Accounts облікових записів не створюють і -AccountsFile не пишуть' }
    return ("-BuildUser '$User': $why; $creator (етапи: $($Stages -join ', ')). На живому стенді вкажіть НАЯВНИЙ постійний " +
        "обліковий запис із правами на шаблони/довідники/методології: -BuildUser <ім'я> -AccountsFile <файл поза репозиторієм>, " +
        "рядок файла - «<ім'я><TAB><пароль>[<TAB><роль>]» (див. tools/land/README.md, «Обліковий запис збірки на живому стенді»). " +
        'Скрипт облікових записів для цього не створює і паролів не друкує.')
}
$Users = @(
    @{ u = 'land-owner'; role = 'LandOwner'; pre = 'Own' },
    @{ u = 'land-reviewer'; role = 'LandOwner'; pre = 'Rev' },
    @{ u = 'land-entry'; role = 'LandDataEntry'; pre = 'Ent' },
    @{ u = 'land-approver'; role = 'LandApprover'; pre = 'Apr' },
    @{ u = 'land-viewer'; role = 'Viewer'; pre = 'Vwr' },
    @{ u = 'land-restricted'; role = 'LandRestricted'; pre = 'Rst' }
)
$buildUserGap = Get-BuildUserCredentialGap -Stages $Stage -User $BuildUser -Accounts $Acc -AccountsPath $AccountsFile `
    -FileExists (Test-Path -LiteralPath $AccountsFile) -CreatedUsers @($Users | ForEach-Object { $_.u })
if ($buildUserGap) {
    if ($DryRun) { Log "DryRun: WARN - звичайний прогін відмовив би тут: $buildUserGap" } else { throw $buildUserGap }
}

# ---------- модель ----------
Log "Модель: $modelFile"
$Mdl = Get-Content -LiteralPath $modelFile -Raw -Encoding UTF8 | ConvertFrom-Json
Log ("Аркушів {0}, таблиць {1}, колонок {2}, довідників {3}" -f $Mdl.stats.reportSheets, $Mdl.stats.tables, $Mdl.stats.columns, $Mdl.stats.registries)
$cellFormulaCount = 0
foreach ($sh in @($Mdl.sheets)) { foreach ($tb in @($sh.tables)) { $cellFormulaCount += @($tb.cellFormulas | Where-Object { $_ }).Count } }
Log ("Формул комірок (Cell, PUT formulas/cell): {0}" -f $cellFormulaCount)
# LAND-YEAR L4 (рішення людини 12.11): перебудова моделі під рік - до будь-якого етапу, що її читає. Чиста логіка -
# LandYearMonths.Lib.ps1; тут лише гейти, журнал і план. Нічого не пише на сервер і в SQL.
function Stage-YearMonths {
    Log '== YearMonths (LAND-YEAR L4) =='
    if ($Layout -ne 'YearWithMonthColumns') { throw '-Stage YearMonths потребує -Layout YearWithMonthColumns: місячні колонки результатів мають сенс лише в річному аркуші.' }
    # ✎ 17.11 (B5): сервер має L0b (PUT …/month-input-aliases) і L1/L2 - гейт «лише план» знято: YearMonths разом із
    # Template/Methodologies застосовує план (клон 1.0.18 -> 1.0.19, колонки, псевдоніми, прив'язки). Прибирання колонок
    # і порядок - SQL-гілкою структури, тому з Template лише -StructureMode Sql.
    if ((($Stage -contains 'All') -or ($Stage -contains 'Template')) -and $StructureMode -ne 'Sql') { throw '-Stage YearMonths разом з Template потребує -StructureMode Sql (прибирання й порядок колонок клону - SQL-гілкою).' }
    $months = (Read-LandMonthBandSource (Join-Path $here 'land-month-bands.json')).months
    $totals = ([IO.File]::ReadAllText((Join-Path $here 'land-year-totals.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json).totals
    $ym = Convert-LandYearMonthsModel -Model $script:Mdl -MonthNames $months -Totals $totals
    if (@($ym.Errors).Count -gt 0) { throw ('YearMonths: ' + (@($ym.Errors) -join '; ')) }
    $r3 = Test-LandYearMonthsCodes -Model $ym.Model
    if (@($r3).Count -gt 0) { throw ('YearMonths, R-3: ' + (@($r3) -join '; ')) }
    $sum = { param($prop) [int](@($ym.Tables) | Measure-Object -Property $prop -Sum).Sum }
    Log ("  таблиць {0}; колонок +{1} / -{2} (селекторів {3}, змінних формул {4}, результатів {5}); підсумків xlsm додано {6}; змін {7}" -f `
            @($ym.Tables).Count, (& $sum 'Added'), (& $sum 'Removed'), (& $sum 'Selectors'), (& $sum 'Varying'), (& $sum 'Calculated'), (& $sum 'Totals'), $ym.Changes)
    Log ("  місячних колонок результатів (прив'язки): {0}; псевдонімів місяця (L0): {1}; груп виходів: {2}; позначка моделі {3} (версію на стенді обирає Template: -YearMonthsTargetVersion або наступна після опублікованої)" -f `
            @($ym.Bindings).Count, @($ym.Aliases).Count, @($ym.Groups).Count, $ym.Model.yearMonthsTargetVersion)
    if ($YearMonthsPlanOut) {
        $full = [IO.Path]::GetFullPath($YearMonthsPlanOut)
        $repoFull = [IO.Path]::GetFullPath($repo).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
        if ($full.StartsWith($repoFull, [StringComparison]::OrdinalIgnoreCase)) { throw "-YearMonthsPlanOut усередині репозиторію ($full): план пишеться лише поза ним." }
        $plan = [ordered]@{ targetVersion = $ym.Model.yearMonthsTargetVersion; tables = $ym.Tables; bindings = $ym.Bindings; aliases = $ym.Aliases; groups = $ym.Groups }
        [IO.File]::WriteAllText($full, ($plan | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding $false))
        Log "  план: $full"
    }
    $script:Mdl = $ym.Model
    $script:YearMonthsPlan = $ym
}
$script:YearMonthsPlan = $null
if ($Stage -contains 'YearMonths') { Stage-YearMonths }
if ($DryRun) {
    if ($script:YearMonthsPlan) { Write-LandYearMonthsPlanReport -Ym $script:YearMonthsPlan -TargetVersion $YearMonthsTargetVersion -Log { param($logLine) Log $logLine } }
    # D-423: перелік String-колонок моделі, що читаються текстовими мостами, - кандидати Decimal->String у клоні (сам клон
    # у DryRun не читається; точний перелік змін типу друкує Stage Template у звичайному прогоні).
    $txtSrc = @(Get-LandTextBridgeSources $Mdl)
    Log ("DryRun: String-колонок-джерел текстових мостів (кандидати Decimal->String у клоні): {0}" -f $txtSrc.Count)
    foreach ($k in $txtSrc) { Log "  кандидат Decimal->String: $k" }
    Log 'DryRun: WARN - гард ретайпу бачить лише формули колонок і комірок моделі; CalculationBinding/агрегати не перевіряються (їх відхиляє publish).'
    Log 'DryRun: лише розбір моделі; звернень до API немає.'; return
}

$S = @{ Registries = @{}; RegEntries = @{}; Units = @{}; TemplateId = $null; VersionId = $null; Tables = @{}; Cols = @{} }

# ==================== Accounts ====================
$RolePerms = @{
    LandDataEntry = @('Document.View', 'Document.Create', 'Document.Export', 'Document.Import', 'Document.Submit', 'Template.View', 'Registry.View', 'Calculation.View')
    LandApprover  = @('Document.View', 'Document.Export', 'Document.Reopen', 'Template.View', 'Registry.View', 'Calculation.View')
    LandRestricted = @('Document.View', 'Document.Create', 'Document.Export', 'Template.View', 'Registry.View')
}
# $Users (хто створюється етапом Accounts) - вище, у розділі «акаунти»: його читає й перевірка -BuildUser (B98).
function Stage-Accounts {
    Log '== Accounts =='
    if (-not $Acc.ContainsKey('bootstrap')) {
        if ($null -eq $BootstrapPassword) { throw 'Немає пароля bootstrap: -BootstrapPassword або рядок у -AccountsFile.' }
        $plain = ConvertTo-PlainText $BootstrapPassword
        Connect-Ecr -BaseUrl $BaseUrl -User 'bootstrap' -Password $BootstrapPassword
        $new = NewPassword 'Adm'
        $c = Invoke-Ecr -Method POST -Path '/api/v1/auth/change-password' -Body @{ currentPassword = $plain; newPassword = $new }
        if ($c.Status -in 200, 204) { SaveAccount 'bootstrap' $new 'BootstrapAdministrator' } else { SaveAccount 'bootstrap' $plain 'BootstrapAdministrator' }
    }
    LoginAs 'bootstrap'
    $perms = @((Api GET '/api/v1/permissions').Json | ForEach-Object { [string]$_.code })
    $roles = @{}
    foreach ($r in @((Api GET '/api/v1/roles').Json)) { $roles[[string]$r.code] = $r }
    $defs = @{ LandOwner = $perms }
    foreach ($k in $RolePerms.Keys) { $defs[$k] = @($RolePerms[$k] | Where-Object { $perms -contains $_ }) }
    foreach ($code in $defs.Keys) {
        if ($roles.ContainsKey($code)) { continue }
        $x = Api POST '/api/v1/roles' @{ code = $code; nameL10n = @{ en = $code }; permissionCodes = @($defs[$code]) }
        Log "  роль $code створено"
    }
    foreach ($usr in $Users) {
        $u = $usr.u
        $pw = NewPassword $usr.pre
        $r = Invoke-Ecr -Method POST -Path '/api/v1/users' -Body @{ userName = $u; provider = 'Local'; sid = $null; displayName = $u; initialPassword = $pw; roleCodes = @($usr.role) }
        if ($r.Status -in 200, 201) {
            Connect-Ecr -BaseUrl $BaseUrl -User $u -Password (ConvertTo-SecureString $pw -AsPlainText -Force)
            $final = NewPassword $usr.pre
            $c = Invoke-Ecr -Method POST -Path '/api/v1/auth/change-password' -Body @{ currentPassword = $pw; newPassword = $final }
            if ($c.Status -in 200, 204) { SaveAccount $u $final $usr.role } else { SaveAccount $u $pw $usr.role }
            Log "  користувач $u ($($usr.role)) створено"
            LoginAs 'bootstrap'
        }
        elseif ($r.Status -in 409, 422) { Log "  користувач $u вже є" }
        else { throw "POST users $u -> $($r.Status) $(Get-EcrErrorCode $r)" }
    }
}

# ==================== Units ====================
function Stage-Units {
    Log '== Units =='
    LoginAs $BuildUser
    $units = @((Api GET '/api/v1/units').Json)
    foreach ($u in $units) { $S.Units[[string]$u.code] = $u }
    foreach ($n in @($Mdl.units.new)) {
        if ($S.Units.ContainsKey($n.code)) { continue }
        $dim = $S.Units[[string]$n.dimensionOf]
        if ($null -eq $dim) { Log "  ! немає розмірності $($n.dimensionOf) для $($n.code)"; continue }
        $r = Invoke-Ecr -Method POST -Path '/api/v1/units' -Body @{ code = $n.code; symbolL10n = @{ en = $n.symbol }; nameL10n = @{ en = $n.nameEn }
                dimensionId = [int]$dim.dimensionId; factorToBase = [decimal]::Parse($n.factor, [Globalization.CultureInfo]::InvariantCulture); offsetToBase = 0 }
        if ($r.Status -in 200, 201) { Log "  одиницю $($n.code) створено" } else { Log "  ! одиниця $($n.code): HTTP $($r.Status) $(Get-EcrErrorCode $r)" }
    }
    $S.Units = @{}
    foreach ($u in @((Api GET '/api/v1/units').Json)) { $S.Units[[string]$u.code] = [int]$u.id }
}
function UnitId([string]$symbolKey) {
    if (-not $symbolKey) { return $null }
    $code = $Mdl.units.map.$symbolKey
    if (-not $code) { return $null }
    if ($S.Units.ContainsKey($code)) { return [int]$S.Units[$code] }
    return $null
}

# ==================== Registries ====================
function Ensure-Registry($reg) {
    $code = [string]$reg.code
    $list = @((Api GET '/api/v1/registries').Json)
    $def = $list | Where-Object { $_.code -eq $code } | Select-Object -First 1
    if ($null -eq $def) {
        $null = Api POST '/api/v1/registries' @{ code = $code; nameL10n = @{ en = [string]$reg.nameEn }; isTemporal = $false }
    }
    $d = (Api GET "/api/v1/registries/$code/definition").Json
    $has = @($d.fields) | Where-Object { $_.code -eq 'NAME' -or ($reg.fieldNames -and $reg.fieldNames -contains $_.code) }
    if (-not $has) {
        $fields = @()
        $keys = @()
        if ($reg.fieldSpecs) {
            # LP-10: довідник із типізованими полями й складеним ключем (LAND_HSE400_*): fieldSpecs + keys із моделі.
            $o = 1
            foreach ($f in @($reg.fieldSpecs)) {
                $fields += @{ id = $null; code = [string]$f.code; nameL10n = @{ values = @{ en = [string]$f.code } }; dataType = [string]$f.dataType; ordinal = $o++
                    isRequired = [bool]$f.isKey; isKey = [bool]$f.isKey; lookupRegistryDefId = $null; unitId = $null }
            }
            foreach ($k in @($reg.keys)) {
                $keys += @{ id = $null; code = [string]$k.code; nameL10n = @{ values = @{ en = [string]$k.code } }; fieldCodes = @($k.fields | ForEach-Object { [string]$_ })
                    isPrimary = [bool]$k.isPrimary; ignoreCase = [bool]$k.ignoreCase; isActive = $true }
            }
        }
        elseif ($reg.fieldNames) {
            $o = 1
            foreach ($f in @($reg.fieldNames)) {
                $fields += @{ id = $null; code = [string]$f; nameL10n = @{ values = @{ en = [string]$f } }; dataType = 'String'; ordinal = $o++
                    isRequired = ([string]$f -eq [string]$reg.keyField); isKey = ([string]$f -eq [string]$reg.keyField); lookupRegistryDefId = $null; unitId = $null }
            }
        }
        else {
            $fields = @(@{ id = $null; code = 'NAME'; nameL10n = @{ values = @{ en = 'Name'; ru = 'Название' } }; dataType = 'String'; ordinal = 1
                    isRequired = $true; isKey = $true; lookupRegistryDefId = $null; unitId = $null })
        }
        $null = Api PUT "/api/v1/registries/$code/definition" @{ codeMode = $d.codeMode; fields = $fields; keys = $keys; rules = @(); reason = 'Land template build' } @{ 'If-Match' = [string]$d.definitionVersion }
        $d = (Api GET "/api/v1/registries/$code/definition").Json
    }
    $today = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
    $have = @{}
    foreach ($e in @((Api GET "/api/v1/registries/$code/entries?asOf=$today").Json)) { $have[([string]$e.code).ToUpperInvariant()] = $e }
    $created = 0
    foreach ($e in @($reg.entries)) {
        if ($have.ContainsKey(([string]$e.code).ToUpperInvariant())) { continue }
        $disp = @{ en = [string]$e.en }
        if ($e.ru) { $disp.ru = [string]$e.ru }
        $vals = @{}
        if ($reg.fieldNames) {
            # LP-10: поля Decimal/Int (POWER_GROUP довідника LAND_NAE_GROUP) - числом з InvariantCulture, решта - рядком.
            $numeric = @{}
            if ($reg.fieldSpecs) { foreach ($fs in @($reg.fieldSpecs)) { if ([string]$fs.dataType -in 'Decimal', 'Int') { $numeric[[string]$fs.code] = $true } } }
            foreach ($p in $e.fields.PSObject.Properties) {
                if ($numeric.ContainsKey([string]$p.Name)) { $vals[$p.Name] = [decimal]::Parse([string]$p.Value, [Globalization.CultureInfo]::InvariantCulture) }
                else { $vals[$p.Name] = [string]$p.Value }
            }
        }
        else { $vals.NAME = [string]$e.name }
        $r = Invoke-Ecr -Method POST -Path "/api/v1/registries/$code/entries" -Body @{ id = $null; registryDefId = $d.id; code = [string]$e.code; display = @{ values = $disp }; parentEntryId = $null; values = $vals }
        if ($r.Status -in 200, 201) { $created++ } else { Log "  ! $code/$($e.code): HTTP $($r.Status) $(Get-EcrErrorCode $r)" }
    }
    $S.Registries[$code] = [int]$d.id
    return $created
}
function Stage-Registries {
    Log '== Registries =='
    LoginAs $BuildUser
    $n = 0
    foreach ($reg in @($Mdl.registries)) { $c = Ensure-Registry $reg; $n += $c; if ($c) { Log ("  {0}: +{1}" -f $reg.code, $c) } }
    Log "  нових записів: $n"
}
function Load-Registries {
    $list = @((Api GET '/api/v1/registries').Json)
    foreach ($r in $list) { $S.Registries[[string]$r.code] = [int]$r.id }
}
function RegEntryId([string]$regCode, [string]$name) {
    if (-not $S.RegEntries.ContainsKey($regCode)) {
        $today = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
        $h = @{}
        foreach ($e in @((Api GET "/api/v1/registries/$regCode/entries?asOf=$today").Json)) {
            $nm = [string]$e.display
            if (-not $nm) { $nm = [string]$e.code }
            $h[$nm] = [int]$e.id; $h['code:' + $e.code] = [int]$e.id
        }
        $S.RegEntries[$regCode] = $h
    }
    $h = $S.RegEntries[$regCode]
    if ($h.ContainsKey($name)) { return $h[$name] }
    foreach ($k in $h.Keys) { if ($k -like "$name*") { return $h[$k] } }
    $en = ($name -split ' - ', 2)[0]
    if ($en -ne $name -and $h.ContainsKey($en)) { return $h[$en] }
    throw "Немає запису '$name' у довіднику $regCode"
}

# ==================== Contract dictionaries ====================
function Stage-Contract {
    Log '== Contract (довідники вкладки 2. Contract) =='
    $pw = ConvertTo-SecureString $Acc[$BuildUser] -AsPlainText -Force
    & (Join-Path $here 'Import-ContractDictionaries.ps1') -BaseUrl $BaseUrl -User $BuildUser -Password $pw -ConfirmStand $childStand
}

# ==================== Template ====================
$DataTypeCode = @{ String = 0; Int = 1; Decimal = 2; Bool = 3; Date = 4; Lookup = 5; Formula = 6; Unit = 7; Calculated = 8 }
$LayoutCode = @{ MonthsInColumns = 0; MonthsInRows = 1; Static = 2; PerPeriodInstance = 3 }
$RowModeCode = @{ Fixed = 0; Dynamic = 1; Mixed = 2 }
$RowKindCode = @{ Group = 0; Item = 1; Balance = 2; Note = 3; Header = 4 }
$SeverityCode = @{ Info = 0; Warning = 1; Error = 2 }

function Json-L10n([string]$en, [string]$ru) {
    $h = [ordered]@{ en = $en }
    if ($ru) { $h['ru'] = $ru }
    return ($h | ConvertTo-Json -Compress)
}

function Sql-Query($cn, [string]$sql, [hashtable]$p = @{}) {
    $cmd = $cn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 300
    foreach ($k in $p.Keys) { [void]$cmd.Parameters.AddWithValue('@' + $k, $p[$k]) }
    $dt = New-Object System.Data.DataTable
    $da = New-Object System.Data.SqlClient.SqlDataAdapter($cmd)
    [void]$da.Fill($dt)
    return , $dt
}
function Sql-Exec($cn, [string]$sql, [hashtable]$p = @{}) {
    Assert-EcrMutationAllowed 'SQL-запис (Sql-Exec)'
    $cmd = $cn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 300
    foreach ($k in $p.Keys) { [void]$cmd.Parameters.AddWithValue('@' + $k, $p[$k]) }
    return $cmd.ExecuteNonQuery()
}
function Bulk-Insert($cn, [string]$table, $dt) {
    Assert-EcrMutationAllowed "SQL-запис (SqlBulkCopy у $table)"
    if ($dt.Rows.Count -eq 0) { return }
    $bc = New-Object System.Data.SqlClient.SqlBulkCopy($cn)
    $bc.DestinationTableName = $table
    $bc.BulkCopyTimeout = 600
    $bc.BatchSize = 2000
    foreach ($c in $dt.Columns) { [void]$bc.ColumnMappings.Add($c.ColumnName, $c.ColumnName) }
    $bc.WriteToServer($dt)
    $bc.Close()
}

# Швидка гілка заповнення чернетки: SQL-масово (SqlBulkCopy) у cfg.*. Причина: PUT .../columns/{code} через API завантажує
# усю версію й двічі DetectChanges на кожну колонку — O(n) на виклик, для 5 тис. колонок це години (див. gap G-API-1).
# Дані ті самі, що й через API; публікація, шапка, довідники й усе решта — через API.
function Fill-StructureSql([int]$vid) {
    Assert-EcrMutationAllowed 'масове SQL-заповнення структури'
    $null = Assert-LocalSqlConnection $effectiveSqlConnection
    Log '  структура: SQL-масово (SqlBulkCopy)'
    $cn = New-Object System.Data.SqlClient.SqlConnection($effectiveSqlConnection)
    $cn.Open()
    try {
        $now = (Get-Date).ToUniversalTime()
        $sheetIds = @{}
        foreach ($r in (Sql-Query $cn 'SELECT Id, Code FROM cfg.SheetDef WHERE TemplateVersionId=@v AND IsDeleted=0' @{ v = $vid }).Rows) { $sheetIds[[string]$r.Code] = [int]$r.Id }
        foreach ($sh in @($Mdl.sheets)) {
            if (-not $sheetIds.ContainsKey([string]$sh.code)) {
                $id = Sql-Query $cn 'INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal, SheetGroup, IsMandatory, IsVisible, IsDeleted) OUTPUT inserted.Id VALUES (@v,@c,@n,@o,NULL,@m,@vis,0)' @{
                    v = $vid; c = [string]$sh.code; n = (Json-L10n $sh.nameEn $null); o = [int]$sh.ordinal; m = [bool]$sh.mandatory; vis = [bool]$sh.visible }
                $sheetIds[[string]$sh.code] = [int]$id.Rows[0].Id
            }
        }
        $tableIds = @{}
        $haveMax = @{}
        foreach ($r in (Sql-Query $cn 'SELECT t.Id, s.Code AS S, t.Code AS T, t.MaxDynamicRows AS Mx FROM cfg.TableDef t JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v AND t.IsDeleted=0' @{ v = $vid }).Rows) {
            $tableIds["$($r.S)/$($r.T)"] = [int]$r.Id
            $mxv = $null; if ($r.Mx -isnot [DBNull]) { $mxv = [int]$r.Mx }
            $haveMax["$($r.S)/$($r.T)"] = @{ Id = [int]$r.Id; MaxRows = $mxv }
        }
        foreach ($sh in @($Mdl.sheets)) {
            $to = 0
            foreach ($tb in @($sh.tables)) {
                $to++
                $key = "$($sh.code)/$($tb.code)"
                $hs = [DBNull]::Value; $hsid = Style-IdOf $tb.headerStyleRole; if ($null -ne $hsid) { $hs = [int]$hsid }
                if (-not $tableIds.ContainsKey($key)) {
                    $mx = [DBNull]::Value; if ($tb.maxRows) { $mx = [int]$tb.maxRows }
                    $id = Sql-Query $cn 'INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode, MaxDynamicRows, HeaderStyleId, StorageMode, IsDeleted) OUTPUT inserted.Id VALUES (@s,@c,@n,@o,@l,@r,@mx,@hs,0,0)' @{
                        s = $sheetIds[[string]$sh.code]; c = [string]$tb.code; n = (Json-L10n $tb.nameEn $tb.nameRu); o = $to
                        l = [byte]$LayoutCode[[string]$tb.layout]; r = [byte]$RowModeCode[[string]$tb.rowMode]; mx = $mx; hs = $hs }
                    $tableIds[$key] = [int]$id.Rows[0].Id
                }
                elseif ($hs -isnot [DBNull]) {
                    # шапка таблиці: стиль ролі (TableDef.HeaderStyleId; API для нього немає - лише SQL-гілка стенда)
                    $null = Sql-Exec $cn 'UPDATE cfg.TableDef SET HeaderStyleId=@h WHERE Id=@t AND (HeaderStyleId IS NULL OR HeaderStyleId<>@h)' @{ h = [int]$hs; t = [int]$tableIds[$key] }
                }
            }
        }
        # D-UPG-1: стеля динамічних рядків НАЯВНИХ таблиць клону підтягується до моделі (лише збільшення; Get-LandMaxRowsPlan).
        # Без цього клон 1.0.7.0 лишав T3_00=498/T9_04=184/T9_07=100, і сервер відхиляв рядки понад стелю (ECR-ROW-0409).
        # По одній таблиці, за Id, з тією самою умовою MaxDynamicRows<@m у SQL (ідемпотентно: повтор - 0 змін).
        $wantMax = @()
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) { $wantMax += [pscustomobject]@{ Key = "$($sh.code)/$($tb.code)"; MaxRows = $tb.maxRows } }
        }
        $maxPlan = Get-LandMaxRowsPlan $wantMax $haveMax
        $maxRaised = 0
        foreach ($u in @($maxPlan.Raise)) {
            $maxRaised += [int](Sql-Exec $cn 'UPDATE cfg.TableDef SET MaxDynamicRows=@m WHERE Id=@t AND MaxDynamicRows IS NOT NULL AND MaxDynamicRows<@m' @{ m = [int]$u.To; t = [int]$u.Id })
        }
        Log ("  таблиць MaxDynamicRows піднято: {0}" -f $maxRaised)
        # --- колонки
        $have = @{}
        $haveInfo = @{}
        foreach ($r in (Sql-Query $cn 'SELECT c.Id, c.TableDefId, c.Code, c.DataType, c.Precision, c.Scale FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v' @{ v = $vid }).Rows) {
            $have["$($r.TableDefId)/$($r.Code)"] = $true
            $pr = $null; if ($r.Precision -isnot [DBNull]) { $pr = [int]$r.Precision }
            $sc = $null; if ($r.Scale -isnot [DBNull]) { $sc = [int]$r.Scale }
            $haveInfo["$($r.TableDefId)/$($r.Code)"] = @{ id = [int]$r.Id; type = [int]$r.DataType; precision = $pr; scale = $sc }
        }
        # LP-29: Precision/Scale НАЯВНИХ колонок чернетки-клону підтягуються до значень моделі, але лише РОЗШИРЕННЯМ
        # (Precision не менша, Scale не менша, цілих розрядів Precision-Scale не менше): значення в decimal(34,16) від цього не
        # залежать, а migrate-version саме так і класифікує Widened (без відмови guardedWithData). Звуження й «було без межі»
        # не чіпаються. Правило те саме, що VersionMigrationPlanner.IsWidening.
        $widen = 0
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tidW = $tableIds["$($sh.code)/$($tb.code)"]
                foreach ($c in @($tb.columns | Where-Object { $_.precision })) {
                    $hi = $haveInfo["$tidW/$($c.code)"]
                    if ($null -eq $hi) { continue }
                    $p1 = [int]$c.precision; $s1 = $null; if ($c.scale) { $s1 = [int]$c.scale }
                    if ($hi.precision -eq $p1 -and $hi.scale -eq $s1) { continue }
                    if ($null -eq $hi.precision) { continue }                              # було без межі - стало б звуження
                    if ($p1 -lt $hi.precision) { continue }
                    if ($null -ne $s1) {
                        if ($null -eq $hi.scale -or $s1 -lt $hi.scale) { continue }
                        if (($p1 - $s1) -lt ($hi.precision - $hi.scale)) { continue }     # цілих розрядів меншає
                    }
                    elseif ($null -ne $hi.scale) { continue }                              # Scale була, у моделі її немає
                    $newScale = [DBNull]::Value; if ($null -ne $s1) { $newScale = [byte]$s1 }
                    $null = Sql-Exec $cn 'UPDATE cfg.ColumnDef SET Precision=@p, Scale=@s WHERE Id=@i' @{ p = [byte]$p1; s = $newScale; i = $hi.id }
                    $widen++
                }
            }
        }
        if ($widen -gt 0) { Log "  колонок розширено за Precision/Scale (чернетка-клон): $widen" }
        # Колонка чернетки-клону, яку модель тепер веде як Formula/Calculated (7.0: місячні колонки з формулами комірок), а в
        # клоні вона ще Decimal: тип змінюється лише в чернетці (опубліковану версію захищає тригер), інакше PUT formulas/cell
        # дає ECR-TMPL-4227. Лише перехід у обчислюваний тип; решта розбіжностей типів не чіпається.
        $retype = 0
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tid0 = $tableIds["$($sh.code)/$($tb.code)"]
                foreach ($c in @($tb.columns | Where-Object { $_.dataType -eq 'Formula' -or $_.dataType -eq 'Calculated' })) {
                    $hi = $haveInfo["$tid0/$($c.code)"]
                    if ($null -eq $hi -or $hi.type -eq [int]$DataTypeCode[[string]$c.dataType]) { continue }
                    if ($hi.type -notin 2, 1) { continue }   # лише Decimal/Int -> Formula/Calculated
                    $null = Sql-Exec $cn 'UPDATE cfg.ColumnDef SET DataType=@t, IsReadOnly=1 WHERE Id=@i' @{ t = [byte]$DataTypeCode[[string]$c.dataType]; i = $hi.id }
                    $retype++
                }
            }
        }
        if ($retype -gt 0) { Log "  колонок переведено в обчислюваний тип (чернетка-клон): $retype" }
        # D-423: Decimal -> String у чернетці-клоні (місячні OperatingTimeReleaseOnColdVentYesNo_Mnn у T9_04/T9_07) і скидання
        # Precision/Scale текстових мостів. API цього не вміє (ECR-TMPL-0422 columnDataTypeImmutable навіть у чернетці), тож лише SQL.
        # UnitId=NULL лише для ретайпнутих M-колонок (текст без одиниці); формульні мости (Formula, unit h) цим UPDATE не чіпаються.
        # Гарди в самому UPDATE: версія Draft (Status=0), колонка ще Decimal (повтор = 0 змін), у doc.CellValue немає значень колонки.
        $txtRetyped = @(); $txtBridges = @(); $txtWarn = @()
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tidT = $tableIds["$($sh.code)/$($tb.code)"]
                $exT = @{}
                foreach ($c in @($tb.columns)) { $hiT = $haveInfo["$tidT/$($c.code)"]; if ($null -ne $hiT) { $exT[[string]$c.code] = $hiT } }
                $planT = Get-LandTextRetypePlan @($tb.columns) $exT @($tb.cellFormulas | Where-Object { $_ })
                foreach ($w in @($planT.Warn)) { $txtWarn += "$($sh.code)/$($tb.code)/$w" }
                foreach ($u in @($planT.Retype)) {
                    $n = [int](Sql-Exec $cn ('UPDATE c SET DataType=0, Precision=NULL, Scale=NULL, DisplayFormat=NULL, UnitId=NULL FROM cfg.ColumnDef c ' +
                            'JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId ' +
                            'WHERE c.Id=@i AND v.Id=@v AND v.Status=0 AND c.DataType=2 AND NOT EXISTS (SELECT 1 FROM doc.CellValue cv WHERE cv.ColumnDefId=c.Id)') @{ i = [int]$u.Id; v = $vid })
                    if ($n -gt 0) { $txtRetyped += "$($sh.code)/$($tb.code)/$($u.Code)" }
                    else { $txtWarn += "$($sh.code)/$($tb.code)/$($u.Code): UPDATE не застосовано (не чернетка або є значення комірок)" }
                }
                foreach ($u in @($planT.Bridges)) {
                    $n = [int](Sql-Exec $cn ('UPDATE c SET Precision=NULL, Scale=NULL FROM cfg.ColumnDef c ' +
                            'JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId ' +
                            'WHERE c.Id=@i AND v.Id=@v AND v.Status=0 AND c.DataType IN (6,8) AND (c.Precision IS NOT NULL OR c.Scale IS NOT NULL)') @{ i = [int]$u.Id; v = $vid })
                    if ($n -gt 0) { $txtBridges += "$($sh.code)/$($tb.code)/$($u.Code)" }
                }
            }
        }
        Log ("  колонок Decimal->String (чернетка-клон): {0}" -f $txtRetyped.Count)
        foreach ($k in $txtRetyped) { Log "    Decimal->String: $k" }
        Log ("  мостів з Precision/Scale скинуто в NULL: {0}" -f $txtBridges.Count)
        foreach ($k in $txtBridges) { Log "    міст precision=NULL: $k" }
        foreach ($k in $txtWarn) { Log "  WARN тип колонки: $k" }
        # AN-173: String -> Decimal у чернетці-клоні (масові частки 415/416/602/616/621 у T9a_16/17/19/24-28 і числові мости
        # Land_MassFraction_0<код> над ними, Get-LandDecimalRetypePlan), лише немісячні. Рядок стає таким, як свіжовставлена Decimal-колонка моделі: DataType/Precision/Scale/UnitId з моделі,
        # DisplayFormat=NULL (його нижче пише презентація колонок за Resolve-LandDisplayFormat, як і для нової колонки).
        # Гарди в самому UPDATE: версія Draft (Status=0), колонка ще String і не місячна (повтор = 0 змін), у doc.CellValue немає значень.
        $decRetyped = @(); $decBridges = @(); $decWarn = @()
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tidN = $tableIds["$($sh.code)/$($tb.code)"]
                $exN = @{}
                foreach ($c in @($tb.columns)) { $hiN = $haveInfo["$tidN/$($c.code)"]; if ($null -ne $hiN) { $exN[[string]$c.code] = $hiN } }
                $planN = Get-LandDecimalRetypePlan @($tb.columns) $exN
                $decFailed = @{}   # коди цієї таблиці, чий ретайп не застосовано
                foreach ($w in @($planN.Warn)) { $decWarn += "$($sh.code)/$($tb.code)/$w" }
                foreach ($u in @($planN.Retype)) {
                    $unitN = [DBNull]::Value; $uid = $null; if ($u.Unit) { $uid = UnitId $u.Unit }; if ($null -ne $uid) { $unitN = [int]$uid }
                    $n = [int](Sql-Exec $cn ('UPDATE c SET DataType=2, Precision=@p, Scale=@s, DisplayFormat=NULL, UnitId=@u FROM cfg.ColumnDef c ' +
                            'JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId ' +
                            'WHERE c.Id=@i AND v.Id=@v AND v.Status=0 AND c.DataType=0 AND c.IsMonthColumn=0 AND NOT EXISTS (SELECT 1 FROM doc.CellValue cv WHERE cv.ColumnDefId=c.Id)') @{ p = [byte]$u.Precision; s = [byte]$u.Scale; u = $unitN; i = [int]$u.Id; v = $vid })
                    if ($n -gt 0) { $decRetyped += "$($sh.code)/$($tb.code)/$($u.Code)" }
                    else { $decFailed[$u.Code] = $true; $decWarn += "$($sh.code)/$($tb.code)/$($u.Code): UPDATE String->Decimal не застосовано (не чернетка або є значення комірок)" }
                }
                # Q5: числові мости над ними (Land_MassFraction_0<код>) - Precision/Scale з моделі; міст над джерелом, що лишилось String, не чіпаємо.
                foreach ($u in @($planN.Bridges)) {
                    if (@($u.Sources | Where-Object { $decFailed.ContainsKey($_) }).Count -gt 0) { $decWarn += "$($sh.code)/$($tb.code)/$($u.Code): джерело лишилось String - міст не чіпаю"; continue }
                    $n = [int](Sql-Exec $cn ('UPDATE c SET Precision=@p, Scale=@s FROM cfg.ColumnDef c ' +
                            'JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId ' +
                            'WHERE c.Id=@i AND v.Id=@v AND v.Status=0 AND c.DataType IN (6,8) AND c.Precision IS NULL AND c.Scale IS NULL AND NOT EXISTS (SELECT 1 FROM doc.CellValue cv WHERE cv.ColumnDefId=c.Id)') @{ p = [byte]$u.Precision; s = [byte]$u.Scale; i = [int]$u.Id; v = $vid })
                    if ($n -gt 0) { $decBridges += "$($sh.code)/$($tb.code)/$($u.Code)" }
                    else { $decWarn += "$($sh.code)/$($tb.code)/$($u.Code): UPDATE Precision/Scale мосту не застосовано (не чернетка або є значення комірок)" }
                }
            }
        }
        Log ("  колонок String->Decimal (чернетка-клон): {0}" -f $decRetyped.Count)
        foreach ($k in $decRetyped) { Log "    String->Decimal: $k" }
        Log ("  числових мостів з Precision/Scale моделі: {0}" -f $decBridges.Count)
        foreach ($k in $decBridges) { Log "    міст precision моделі: $k" }
        foreach ($k in $decWarn) { Log "  WARN тип колонки: $k" }
        # D-474: наявні таблиці й колонки чернетки-клону підтягуються до моделі там, де модель тепер інша, а `$have` нижче їх
        # пропускає: (i) прив'язка місяця (лише додається, не знімається), (ii) LayoutKind, (iii) видимість МІСЯЧНИХ колонок,
        # (iv) DefaultValue. Лише чернетка (Status=0) і лише при розбіжності: повтор - 0 змін.
        $d474 = @{ month = 0; layout = 0; unhide = 0; default = 0; unit = 0; toFormula = 0; unbound = 0; toCalculated = 0; unformula = 0 }; $unitSet = @(); $toFormula = @(); $toCalculated = @()
        $draftGuard = 'JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId WHERE c.Id=@i AND v.Id=@v AND v.Status=0'
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tidD = $tableIds["$($sh.code)/$($tb.code)"]
                if ($null -eq $tidD) { continue }
                $d474.layout += [int](Sql-Exec $cn ('UPDATE t SET LayoutKind=@l FROM cfg.TableDef t JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId ' +
                        'WHERE t.Id=@t AND v.Id=@v AND v.Status=0 AND t.LayoutKind<>@l') @{ l = [byte]$LayoutCode[[string]$tb.layout]; t = [int]$tidD; v = $vid })
                foreach ($c in @($tb.columns)) {
                    $hiD = $haveInfo["$tidD/$($c.code)"]
                    if ($null -eq $hiD) { continue }
                    if ($c.month) {
                        $d474.month += [int](Sql-Exec $cn ("UPDATE c SET IsMonthColumn=1, MonthNumber=@m FROM cfg.ColumnDef c $draftGuard AND (c.IsMonthColumn=0 OR c.MonthNumber IS NULL OR c.MonthNumber<>@m)") @{ m = [byte][int]$c.month; i = $hiD.id; v = $vid })
                        if (-not $c.hidden) { $d474.unhide += [int](Sql-Exec $cn "UPDATE c SET IsHidden=0 FROM cfg.ColumnDef c $draftGuard AND c.IsHidden=1" @{ i = $hiD.id; v = $vid }) }
                    }
                    if ($c.default) {
                        $d474.default += [int](Sql-Exec $cn ("UPDATE c SET DefaultValue=@d FROM cfg.ColumnDef c $draftGuard AND (c.DefaultValue IS NULL OR c.DefaultValue<>@d)") @{ d = [string]$c.default; i = $hiD.id; v = $vid })
                    }
                    # P-1123-4: одиниця з моделі на наявній колонці клону - лише Formula/Calculated (значень, введених людиною, немає,
                    # тож одиниця нічого не перетлумачує; введену колонку так не чіпаємо). Модель без одиниці - не знімаємо.
                    $uD = UnitId $c.unit
                    if ($SyncFormulaUnits -and $null -ne $uD -and [string]$c.dataType -in 'Formula', 'Calculated') {
                        $nU = [int](Sql-Exec $cn ("UPDATE c SET UnitId=@u FROM cfg.ColumnDef c $draftGuard AND c.DataType IN (6,8) AND (c.UnitId IS NULL OR c.UnitId<>@u)") @{ u = [int]$uD; i = $hiD.id; v = $vid })
                        if ($nU -gt 0) { $d474.unit += $nU; $unitSet += "$($tb.code).$($c.code)=$($c.unit)" }
                    }
                    # P-1123-4 (вода): вихід методології (Calculated) у моделі став формулою таблиці - у чернетці-клоні колонка
                    # перетипізується Calculated -> Formula (лише чернетка, лише без значень у doc.CellValue), а прив'язки методологій
                    # до неї знімаються (інакше методологія й далі писала б результат поверх формули). Формулу ставить крок формул нижче.
                    if ([string]$c.dataType -eq 'Formula' -and $hiD.type -eq 8) {
                        $nF8 = [int](Sql-Exec $cn ("UPDATE c SET DataType=6, IsReadOnly=1 FROM cfg.ColumnDef c $draftGuard AND c.DataType=8 AND NOT EXISTS (SELECT 1 FROM doc.CellValue cv WHERE cv.ColumnDefId=c.Id)") @{ i = $hiD.id; v = $vid })
                        if ($nF8 -ne 1) { throw "Колонка $($tb.code).$($c.code): Calculated -> Formula не застосовано (не чернетка або є значення)." }
                        $d474.toFormula++; $toFormula += "$($tb.code).$($c.code)"
                        $d474.unbound += [int](Sql-Exec $cn ("DELETE b FROM cfg.CalculationBinding b JOIN cfg.ColumnDef c ON c.Id=b.ColumnDefId JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId WHERE c.Id=@i AND v.Id=@v AND v.Status=0") @{ i = $hiD.id; v = $vid })
                    }                    # ✎ P-1124-2 (вода, Land 1.0.21.0): зворотний крок — формула таблиці в чернетці-клоні знову стає виходом методології
                    # (модель: Calculated). Лише чернетка, лише без значень у doc.CellValue; формулу колонки знято (IsDeleted), прив'язки
                    # «вихід -> колонка» кладе етап Methodologies за calc моделі. Повтор: колонка вже Calculated — 0 змін.
                    if ([string]$c.dataType -eq 'Calculated' -and $hiD.type -eq 6) {
                        $nC = [int](Sql-Exec $cn ("UPDATE c SET DataType=8, IsReadOnly=1 FROM cfg.ColumnDef c $draftGuard AND c.DataType=6 AND NOT EXISTS (SELECT 1 FROM doc.CellValue cv WHERE cv.ColumnDefId=c.Id)") @{ i = $hiD.id; v = $vid })
                        if ($nC -ne 1) { throw "Колонка $($tb.code).$($c.code): Formula -> Calculated не застосовано (не чернетка або є значення)." }
                        $d474.toCalculated++; $toCalculated += "$($tb.code).$($c.code)"
                        $d474.unformula += [int](Sql-Exec $cn ("UPDATE f SET IsDeleted=1 FROM cfg.FormulaDef f JOIN cfg.ColumnDef c ON c.Id=f.ColumnDefId JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId WHERE c.Id=@i AND v.Id=@v AND v.Status=0 AND f.IsDeleted=0") @{ i = $hiD.id; v = $vid })
                    }
                }
            }
        }
        Log ("  D-474 (чернетка-клон): прив'язок місяця {0}, LayoutKind {1}, відкрито місячних колонок {2}, DefaultValue {3}" -f $d474.month, $d474.layout, $d474.unhide, $d474.default)
        Log ("  одиниці формульних колонок за моделлю (чернетка-клон): {0}{1}" -f $d474.unit, $(if ($SyncFormulaUnits) { '' } else { ' (вимкнено; -SyncFormulaUnits)' }))
        foreach ($k in @($unitSet | Select-Object -First 30)) { Log "    одиниця: $k" }
        Log ("  вихід методології -> формула таблиці (чернетка-клон): колонок {0}, знято прив'язок {1}" -f $d474.toFormula, $d474.unbound)
        foreach ($k in @($toFormula | Select-Object -First 30)) { Log "    формула: $k" }
        Log ("  формула таблиці -> вихід методології (чернетка-клон, P-1124-2): колонок {0}, знято формул {1}" -f $d474.toCalculated, $d474.unformula)
        foreach ($k in @($toCalculated | Select-Object -First 30)) { Log "    вихід методології: $k" }
        $dt = New-Object System.Data.DataTable
        foreach ($n in 'TableDefId:int', 'Code:string', 'HeaderL10n:string', 'Ordinal:int', 'DataType:byte', 'Precision:byte', 'Scale:byte', 'IsReadOnly:bool', 'IsRequired:bool',
            'IsHidden:bool', 'IsMonthColumn:bool', 'MonthNumber:byte', 'DefaultValue:string', 'LookupRegistryDefId:int', 'UnitId:int', 'IsBusinessKey:bool', 'IsScopeField:bool', 'IsIndexed:bool', 'IsDeleted:bool') {
            $p = $n -split ':'
            $t = switch ($p[1]) { 'int' { [int] } 'byte' { [byte] } 'bool' { [bool] } default { [string] } }
            [void]$dt.Columns.Add($p[0], $t)
        }
        $cnt = 0
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tid = $tableIds["$($sh.code)/$($tb.code)"]
                $ord = 0
                foreach ($c in @($tb.columns)) {
                    $ord++
                    if ($have.ContainsKey("$tid/$($c.code)")) { continue }
                    $type = [string]$c.dataType
                    $row = $dt.NewRow()
                    $row['TableDefId'] = $tid; $row['Code'] = [string]$c.code
                    $h = [string]$c.headerEn; if ($h.Length -gt 400) { $h = $h.Substring(0, 400) }
                    $row['HeaderL10n'] = (Json-L10n $h $c.headerRu); $row['Ordinal'] = $ord; $row['DataType'] = [byte]$DataTypeCode[$type]
                    if ($c.precision) { $row['Precision'] = [byte][int]$c.precision }
                    if ($c.scale) { $row['Scale'] = [byte][int]$c.scale }
                    $row['IsReadOnly'] = [bool]($c.readOnly -or $type -in 'Formula', 'Calculated'); $row['IsRequired'] = [bool]$c.required; $row['IsHidden'] = [bool]$c.hidden
                    $im = [bool]($c.month)
                    $row['IsMonthColumn'] = $im
                    if ($im) { $row['MonthNumber'] = [byte][int]$c.month }
                    if ($c.default) { $row['DefaultValue'] = [string]$c.default }
                    if ($type -eq 'Lookup') {
                        if (-not $S.Registries.ContainsKey([string]$c.registry)) { throw "Колонка $($tb.code)/$($c.code): немає довідника $($c.registry)" }
                        $row['LookupRegistryDefId'] = [int]$S.Registries[[string]$c.registry]
                    }
                    $u = UnitId $c.unit
                    if ($null -ne $u) { $row['UnitId'] = [int]$u }
                    $row['IsBusinessKey'] = $false; $row['IsScopeField'] = $false; $row['IsIndexed'] = $false; $row['IsDeleted'] = $false
                    $dt.Rows.Add($row); $cnt++
                }
            }
        }
        Bulk-Insert $cn 'cfg.ColumnDef' $dt
        Log "  колонок вставлено: $cnt"
        # id колонок
        $S.Cols = @{}
        $colId = @{}
        foreach ($r in (Sql-Query $cn 'SELECT c.Id, c.TableDefId, c.Code FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v' @{ v = $vid }).Rows) {
            $colId["$($r.TableDefId)/$($r.Code)"] = [int]$r.Id
        }
        # --- презентація колонок (L1): styleId ролі, widthPx, displayFormat - для нових і наявних колонок; ідемпотентно
        $dp = New-Object System.Data.DataTable
        [void]$dp.Columns.Add('Id', [int]); [void]$dp.Columns.Add('StyleId', [int]); [void]$dp.Columns.Add('DisplayFormat', [string]); [void]$dp.Columns.Add('WidthPx', [int])
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tid = $tableIds["$($sh.code)/$($tb.code)"]
                foreach ($c in @($tb.columns)) {
                    $sid = Style-IdOf $c.styleRole
                    $dfmt = Resolve-LandDisplayFormat $c; if ($null -eq $sid -and -not $dfmt -and -not $c.widthPx) { continue }
                    $cid = $colId["$tid/$($c.code)"]
                    if (-not $cid) { continue }
                    $row = $dp.NewRow(); $row['Id'] = [int]$cid
                    if ($null -ne $sid) { $row['StyleId'] = [int]$sid }
                    if ($dfmt) { $row['DisplayFormat'] = [string]$dfmt }
                    if ($c.widthPx) { $row['WidthPx'] = [int]$c.widthPx }
                    $dp.Rows.Add($row)
                }
            }
        }
        if ($dp.Rows.Count -gt 0) {
            # Порціями по 200 рядків: тригер cfg.TR_ColumnDef_Immutable порівнює inserted x deleted без індексів (O(n^2) на один
            # UPDATE): на клоні версії з тисячами колонок одна команда йшла понад 300 с і падала з Execution Timeout.
            $null = Sql-Exec $cn 'CREATE TABLE #CP (N int IDENTITY(1,1) PRIMARY KEY, Id int, StyleId int NULL, DisplayFormat nvarchar(50) NULL, WidthPx int NULL)'
            $bc = New-Object System.Data.SqlClient.SqlBulkCopy($cn); $bc.DestinationTableName = '#CP'
            foreach ($n in 'Id', 'StyleId', 'DisplayFormat', 'WidthPx') { [void]$bc.ColumnMappings.Add($n, $n) }
            $bc.WriteToServer($dp); $bc.Close()
            $np = 0
            for ($lo = 0; $lo -lt $dp.Rows.Count; $lo += 200) {
                $np += Sql-Exec $cn 'UPDATE c SET StyleId = ISNULL(p.StyleId, c.StyleId), DisplayFormat = ISNULL(p.DisplayFormat, c.DisplayFormat), WidthPx = ISNULL(p.WidthPx, c.WidthPx) FROM cfg.ColumnDef c JOIN #CP p ON p.Id = c.Id WHERE p.N > @lo AND p.N <= @hi AND ((p.StyleId IS NOT NULL AND ISNULL(c.StyleId, -1) <> p.StyleId) OR (p.DisplayFormat IS NOT NULL AND ISNULL(c.DisplayFormat, N'''') <> p.DisplayFormat) OR (p.WidthPx IS NOT NULL AND ISNULL(c.WidthPx, -1) <> p.WidthPx))' @{ lo = $lo; hi = ($lo + 200) }
            }
            $null = Sql-Exec $cn 'DROP TABLE #CP'
            Log "  презентація колонок (стиль/ширина/формат): оновлено $np із $($dp.Rows.Count)"
        }
        # --- рядки
        $haveRows = @{}
        foreach ($r in (Sql-Query $cn 'SELECT r.TableDefId, r.RowKey FROM cfg.RowDef r JOIN cfg.TableDef t ON t.Id=r.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v' @{ v = $vid }).Rows) {
            $haveRows["$($r.TableDefId)/$($r.RowKey)"] = $true
        }
        # B175: колонка CellDefaultsJson іде в масову вставку лише коли модель має хоч один cellDefaults - тоді білдер
        # працює й з базою до міграції B175RowDefCellDefaults, поки дефолтів рядків у моделі немає.
        $withCellDefaults = $false
        foreach ($sh in @($Mdl.sheets)) { foreach ($tb in @($sh.tables)) { foreach ($rw in @($tb.rows)) { if ($null -ne (Get-LandRowCellDefaults $rw)) { $withCellDefaults = $true } } } }
        $dr = New-Object System.Data.DataTable
        foreach ($n in 'TableDefId:int', 'RowKey:string', 'Ordinal:int', 'LabelL10n:string', 'RowKind:byte', 'IsReadOnly:bool', 'IsDeleted:bool') {
            $p = $n -split ':'
            $t = switch ($p[1]) { 'int' { [int] } 'byte' { [byte] } 'bool' { [bool] } default { [string] } }
            [void]$dr.Columns.Add($p[0], $t)
        }
        if ($withCellDefaults) { [void]$dr.Columns.Add('CellDefaultsJson', [string]) }
        $cdUpd = New-Object System.Data.DataTable
        [void]$cdUpd.Columns.Add('TableDefId', [int]); [void]$cdUpd.Columns.Add('RowKey', [string]); [void]$cdUpd.Columns.Add('Json', [string])
        $nr = 0
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tid = $tableIds["$($sh.code)/$($tb.code)"]
                $o = 0
                foreach ($rw in @($tb.rows)) {
                    $o++
                    $cdJson = ConvertTo-LandRowCellDefaultsJson $rw
                    if ($haveRows.ContainsKey("$tid/$($rw.key)")) {
                        # наявний рядок (повторний прогін / клон): дефолти з моделі доводяться окремим UPDATE нижче
                        if ($null -ne $cdJson) { [void]$cdUpd.Rows.Add($tid, [string]$rw.key, $cdJson) }
                        continue
                    }
                    $row = $dr.NewRow()
                    $row['TableDefId'] = $tid; $row['RowKey'] = [string]$rw.key; $row['Ordinal'] = $o
                    $lab = [string]$rw.en; if ($lab.Length -gt 400) { $lab = $lab.Substring(0, 400) }
                    $row['LabelL10n'] = (Json-L10n $lab $rw.ru); $row['RowKind'] = [byte]$RowKindCode[[string]$rw.kind]; $row['IsReadOnly'] = $false; $row['IsDeleted'] = $false
                    if ($withCellDefaults) { $row['CellDefaultsJson'] = $(if ($null -ne $cdJson) { $cdJson } else { [System.DBNull]::Value }) }
                    $dr.Rows.Add($row); $nr++
                }
            }
        }
        Bulk-Insert $cn 'cfg.RowDef' $dr
        Log "  рядків вставлено: $nr"
        if ($cdUpd.Rows.Count -gt 0) {
            Assert-EcrMutationAllowed 'SQL-запис (UPDATE cfg.RowDef.CellDefaultsJson)'
            $null = Sql-Exec $cn 'CREATE TABLE #CD (TableDefId int, RowKey nvarchar(100), Json nvarchar(max))'
            $bc = New-Object System.Data.SqlClient.SqlBulkCopy($cn); $bc.DestinationTableName = '#CD'
            foreach ($cdCol in 'TableDefId', 'RowKey', 'Json') { [void]$bc.ColumnMappings.Add($cdCol, $cdCol) }
            $bc.WriteToServer($cdUpd); $bc.Close()
            $ncd = Sql-Exec $cn 'UPDATE r SET CellDefaultsJson = d.Json FROM cfg.RowDef r JOIN #CD d ON d.TableDefId = r.TableDefId AND d.RowKey = r.RowKey WHERE ISNULL(r.CellDefaultsJson, N'''') <> d.Json; DROP TABLE #CD'
            Log "  дефолти комірок рядків (B175): оновлено $ncd із $($cdUpd.Rows.Count)"
        }
        # батьківські рядки
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tid = $tableIds["$($sh.code)/$($tb.code)"]
                $pairs = @(@($tb.rows) | Where-Object { $_.parent })
                if ($pairs.Count -eq 0) { continue }
                $map = @{}
                foreach ($r in (Sql-Query $cn 'SELECT Id, RowKey FROM cfg.RowDef WHERE TableDefId=@t' @{ t = $tid }).Rows) { $map[[string]$r.RowKey] = [int]$r.Id }
                $upd = New-Object System.Data.DataTable
                [void]$upd.Columns.Add('Id', [int]); [void]$upd.Columns.Add('ParentId', [int])
                foreach ($rw in $pairs) {
                    if ($map.ContainsKey([string]$rw.key) -and $map.ContainsKey([string]$rw.parent)) { [void]$upd.Rows.Add($map[[string]$rw.key], $map[[string]$rw.parent]) }
                }
                if ($upd.Rows.Count -gt 0) {
                    $null = Sql-Exec $cn 'CREATE TABLE #P (Id int, ParentId int)'
                    $bc = New-Object System.Data.SqlClient.SqlBulkCopy($cn); $bc.DestinationTableName = '#P'
                    [void]$bc.ColumnMappings.Add('Id', 'Id'); [void]$bc.ColumnMappings.Add('ParentId', 'ParentId')
                    $bc.WriteToServer($upd); $bc.Close()
                    $null = Sql-Exec $cn 'UPDATE r SET ParentRowDefId = p.ParentId FROM cfg.RowDef r JOIN #P p ON p.Id = r.Id; DROP TABLE #P'
                }
            }
        }
        # --- формули колонок
        # D-YE-1: наявні формули читаються з виразом і діалектом - вираз колонки клону порівнюється з моделлю й оновлюється
        # (раніше відсутні лише вставлялися, і старий вираз клону лишався: T5_08/T5_09 Winter `< 4 OR > 9`).
        $haveF = @{}
        foreach ($r in (Sql-Query $cn 'SELECT f.Id, f.TableDefId, f.ColumnDefId, f.Dialect, f.Expression FROM cfg.FormulaDef f JOIN cfg.TableDef t ON t.Id=f.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v AND f.IsDeleted=0 AND f.Scope=0 AND f.ColumnDefId IS NOT NULL ORDER BY f.Id' @{ v = $vid }).Rows) {
            $fk = "$($r.TableDefId)/$($r.ColumnDefId)"
            if (-not $haveF.ContainsKey($fk)) { $haveF[$fk] = @{ Id = [int]$r.Id; Dialect = [int]$r.Dialect; Expression = [string]$r.Expression } }
        }
        $df = New-Object System.Data.DataTable
        foreach ($n in 'TableDefId:int', 'Scope:byte', 'ColumnDefId:int', 'Dialect:byte', 'Expression:string', 'EvaluationOrder:int', 'IsCrossSheet:bool', 'IsSnapshot:bool', 'IsDeleted:bool') {
            $p = $n -split ':'
            $t = switch ($p[1]) { 'int' { [int] } 'byte' { [byte] } 'bool' { [bool] } default { [string] } }
            [void]$df.Columns.Add($p[0], $t)
        }
        $nf = 0
        $wantF = @(); $fCodes = @{}
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tid = $tableIds["$($sh.code)/$($tb.code)"]
                foreach ($c in @($tb.columns | Where-Object { $_.expression })) {
                    $cid = $colId["$tid/$($c.code)"]
                    $fk = "$tid/$cid"
                    $wantF += [pscustomobject]@{ Key = $fk; Expression = [string]$c.expression; Table = [int]$tid; Column = [int]$cid }
                    $fCodes[$fk] = "$($sh.code)/$($tb.code).$($c.code)"
                }
            }
        }
        $fPlan = Get-LandFormulaPlan $wantF $haveF
        foreach ($w in @($fPlan.Insert)) {
            $row = $df.NewRow()
            $row['TableDefId'] = $w.Table; $row['Scope'] = 0; $row['ColumnDefId'] = $w.Column; $row['Dialect'] = 0; $row['Expression'] = [string]$w.Expression
            $row['EvaluationOrder'] = 0; $row['IsCrossSheet'] = [bool]([string]$w.Expression -match '\]\.\[.*\]\.\[');  $row['IsSnapshot'] = $false; $row['IsDeleted'] = $false
            $df.Rows.Add($row); $nf++
        }
        Bulk-Insert $cn 'cfg.FormulaDef' $df
        Log "  формул колонок вставлено: $nf"
        # Оновлення виразу/діалекту наявних формул чернетки порціями по 200 (тригери cfg.TR_*_Immutable порівнюють
        # inserted x deleted без індексів: масове UPDATE одним запитом - O(n^2), урок land-build-clone-fixes).
        $nfu = 0
        $fUpd = @($fPlan.Update)
        if ($fUpd.Count -gt 0) {
            $du = New-Object System.Data.DataTable
            [void]$du.Columns.Add('Id', [int]); [void]$du.Columns.Add('Expression', [string]); [void]$du.Columns.Add('IsCrossSheet', [bool])
            foreach ($u in $fUpd) { [void]$du.Rows.Add([int]$u.Id, [string]$u.Expression, [bool]([string]$u.Expression -match '\]\.\[.*\]\.\[')) }
            $null = Sql-Exec $cn 'CREATE TABLE #FU (N int IDENTITY(1,1) PRIMARY KEY, Id int, Expression nvarchar(max), IsCrossSheet bit)'
            Assert-EcrMutationAllowed 'SQL-запис (SqlBulkCopy у #FU)'
            $bc = New-Object System.Data.SqlClient.SqlBulkCopy($cn); $bc.DestinationTableName = '#FU'
            foreach ($n in 'Id', 'Expression', 'IsCrossSheet') { [void]$bc.ColumnMappings.Add($n, $n) }
            $bc.WriteToServer($du); $bc.Close()
            for ($lo = 0; $lo -lt $du.Rows.Count; $lo += 200) {
                $nfu += Sql-Exec $cn 'UPDATE f SET Expression = p.Expression, Dialect = 0, IsCrossSheet = p.IsCrossSheet FROM cfg.FormulaDef f JOIN #FU p ON p.Id = f.Id WHERE p.N > @lo AND p.N <= @hi' @{ lo = $lo; hi = ($lo + 200) }
            }
            $null = Sql-Exec $cn 'DROP TABLE #FU'
            $names = @($fUpd | ForEach-Object { $fCodes[[string]$_.Key] } | Select-Object -First 30)
            Log ("  формул колонок оновлено (вираз/діалект відрізнявся від моделі): {0}; колонки: {1}{2}" -f $nfu, ($names -join ', '), $(if ($fUpd.Count -gt 30) { ' ...' } else { '' }))
        }
        else { Log '  формул колонок оновлено: 0' }
        # readOnly: колонка моделі Formula/Calculated (або readOnly) у клоні мусить бути лише для читання.
        $nro = 0
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tid = $tableIds["$($sh.code)/$($tb.code)"]
                foreach ($c in @($tb.columns | Where-Object { $_.readOnly -or [string]$_.dataType -in 'Formula', 'Calculated' })) {
                    $cid = $colId["$tid/$($c.code)"]
                    if (-not $cid) { continue }
                    $nro += Sql-Exec $cn 'UPDATE cfg.ColumnDef SET IsReadOnly=1 WHERE Id=@i AND IsReadOnly=0' @{ i = [int]$cid }
                }
            }
        }
        if ($nro -gt 0) { Log "  колонок позначено лише для читання (за моделлю): $nro" }
        # --- правила валідації
        $haveV = @{}
        foreach ($r in (Sql-Query $cn 'SELECT v.TableDefId, v.Code FROM cfg.ValidationRule v JOIN cfg.TableDef t ON t.Id=v.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v' @{ v = $vid }).Rows) {
            $haveV["$($r.TableDefId)/$($r.Code)"] = $true
        }
        $dv = New-Object System.Data.DataTable
        foreach ($n in 'TableDefId:int', 'Code:string', 'Severity:byte', 'Scope:byte', 'ColumnDefId:int', 'Expression:string', 'MessageL10n:string', 'IsActive:bool') {
            $p = $n -split ':'
            $t = switch ($p[1]) { 'int' { [int] } 'byte' { [byte] } 'bool' { [bool] } default { [string] } }
            [void]$dv.Columns.Add($p[0], $t)
        }
        $nv = 0
        foreach ($sh in @($Mdl.sheets)) {
            foreach ($tb in @($sh.tables)) {
                $tid = $tableIds["$($sh.code)/$($tb.code)"]
                foreach ($ru in @($tb.rules)) {
                    if ($haveV.ContainsKey("$tid/$($ru.code)")) { continue }
                    $row = $dv.NewRow()
                    $row['TableDefId'] = $tid; $row['Code'] = [string]$ru.code; $row['Severity'] = [byte]$SeverityCode[[string]$ru.severity]; $row['Scope'] = [byte][int]$ru.scope
                    $cid = $colId["$tid/$($ru.column)"]
                    if ($cid) { $row['ColumnDefId'] = $cid }
                    $row['Expression'] = [string]$ru.expression; $row['MessageL10n'] = (Json-L10n ([string]$ru.message) $null); $row['IsActive'] = $true
                    $dv.Rows.Add($row); $nv++
                }
            }
        }
        Bulk-Insert $cn 'cfg.ValidationRule' $dv
        Log "  правил валідації вставлено: $nv"
        foreach ($k in $tableIds.Keys) { $S.Tables[$k] = $tableIds[$k] }
    }
    finally { $cn.Close() }
}

# D1: формули РІВНЯ КОМІРКИ (PUT …/formulas/cell/{rowKey}/{columnDefId}). Модель несе їх у таблиці як cellFormulas
# ({row, column, expression}); для 7.0 Water consolidation це 18 рядків × 12 місяців = 216 перехресних формул
# виду SUM(a,b,c)/1000 (LP-31: null-безпечно, порожній операнд = 0 як в Excel) з аркуша 7. Water Report (багато-до-багатьох: коди 7009016/17/18 живлять кілька цілей).
# Працює в обох режимах -StructureMode (Sql і Api): ідентифікатори таблиць/колонок беруться зі структури версії.
# Ідемпотентно: PUT за адресою комірки змінює наявну формулу, а не заводить другу.
# LP-28: таблиці чернетки-клону, яких немає в моделі (T9a_03/06/07 після переходу на T9a_17a/21a/21b). Без прапора
# -PruneStaleTables - лише попередження зі списком кодів (нічого не видаляється). З прапором - DELETE
# /template-versions/{vid}/sheets/{аркуш}/tables/{код} (м'яке видалення в чернетці; сервер відмовляє, коли у версії є
# документи - тоді таблиця лишається й про це буде рядок у журналі). Опублікована версія не змінюється: сюди
# потрапляє лише чернетка. Таблиці з кодами моделі й -KnownStaleTables не чіпаються.
function Invoke-StaleTables([int]$vid) {
    $st = (Api GET "/api/v1/template-versions/$vid/structure").Json
    $stale = @(Get-LandStaleTables $st $Mdl $KnownStaleTables)
    if ($stale.Count -eq 0) { Log '  таблиць, яких немає в моделі: 0'; return 0 }
    Log ("  ПОПЕРЕДЖЕННЯ: таблиць у чернетці, яких немає в моделі: {0}: {1}" -f $stale.Count, (($stale | ForEach-Object { $_.Key }) -join ', '))
    if (-not $PruneStaleTables) { Log '  Нічого не видалено; для м''якого видалення запустіть з -PruneStaleTables (або додайте код у -KnownStaleTables).'; return 0 }
    $done = 0
    foreach ($s in $stale) {
        $r = Invoke-Ecr -Method DELETE -Path "/api/v1/template-versions/$vid/sheets/$($s.Sheet)/tables/$($s.Table)"
        if ($r.Status -in 200, 204) { $done++; Log "  таблицю $($s.Key) видалено (м'яко)"; continue }
        Log ("  таблицю {0} НЕ видалено: HTTP {1} {2}" -f $s.Key, $r.Status, (Get-EcrErrorCode $r))
    }
    Log "  застарілих таблиць видалено: $done із $($stale.Count)"
    return $done
}

# Формули комірок SQL-масово (Scope=2: RowDefId + ColumnDefId, діалект Template). Ідемпотентно: наявні (за ключем
# таблиця/рядок/колонка) із тим самим виразом не чіпаються, з іншим - оновлюються порціями по 200, відсутні - вставляються.
# Дзеркало API-воріт ECR-TMPL-4227 для Cell: колонка НЕ мусить бути обчислюваною (комірка з формулою не редагується на рівні
# комірки: EditRules CellIsComputed -> CalculatedCell); вимога лишилась лише для формул колонки.
# IsCrossSheet лишається 0, як у формул, створених через API (домен не виставляє його; відкладений rollup не потрібен).
function Put-CellFormulasSql([int]$vid, $planned) {
    Assert-EcrMutationAllowed 'масовий SQL-запис формул комірок'
    # ✎ YearMonths: рядок, виведений з -ConfirmStand (як у Fill-StructureSql), а не сирий -SqlConnection (порожній без нього).
    $null = Assert-LocalSqlConnection $effectiveSqlConnection
    $cn = New-Object System.Data.SqlClient.SqlConnection($effectiveSqlConnection)
    $cn.Open()
    try {
        $tid = @{}; $cols = @{}; $rows = @{}
        foreach ($r in (Sql-Query $cn 'SELECT t.Id, s.Code AS S, t.Code AS T FROM cfg.TableDef t JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v AND t.IsDeleted=0 AND s.IsDeleted=0' @{ v = $vid }).Rows) { $tid["$($r.S)/$($r.T)"] = [int]$r.Id }
        foreach ($r in (Sql-Query $cn 'SELECT c.Id, c.TableDefId, c.Code, c.DataType FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v AND c.IsDeleted=0' @{ v = $vid }).Rows) {
            $cols["$($r.TableDefId)/$($r.Code)"] = @{ Id = [int]$r.Id; Computed = ([int]$r.DataType -in @($DataTypeCode['Formula'], $DataTypeCode['Calculated'])) }
        }
        foreach ($r in (Sql-Query $cn 'SELECT r.Id, r.TableDefId, r.RowKey, r.IsReadOnly FROM cfg.RowDef r JOIN cfg.TableDef t ON t.Id=r.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v AND r.IsDeleted=0' @{ v = $vid }).Rows) {
            $rows["$($r.TableDefId)/$($r.RowKey)"] = @{ Id = [int]$r.Id; ReadOnly = [bool]$r.IsReadOnly }
        }
        $have = @{}
        foreach ($r in (Sql-Query $cn 'SELECT f.Id, f.TableDefId, f.RowDefId, f.ColumnDefId, f.Expression FROM cfg.FormulaDef f JOIN cfg.TableDef t ON t.Id=f.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v AND f.IsDeleted=0 AND f.Scope=2 ORDER BY f.Id' @{ v = $vid }).Rows) {
            $k = "$($r.TableDefId)/$($r.RowDefId)/$($r.ColumnDefId)"
            if (-not $have.ContainsKey($k)) { $have[$k] = @{ Id = [int]$r.Id; Expression = [string]$r.Expression } }
        }
        $df = New-Object System.Data.DataTable
        foreach ($n in 'TableDefId:int', 'Scope:byte', 'ColumnDefId:int', 'RowDefId:int', 'Dialect:byte', 'Expression:string', 'EvaluationOrder:int', 'IsCrossSheet:bool', 'IsSnapshot:bool', 'IsDeleted:bool') {
            $p = $n -split ':'
            $ty = switch ($p[1]) { 'int' { [int] } 'byte' { [byte] } 'bool' { [bool] } default { [string] } }
            [void]$df.Columns.Add($p[0], $ty)
        }
        $upd = @(); $same = 0; $seen = @{}
        foreach ($p in $planned) {
            $t = $tid["$($p.Sheet)/$($p.Table)"]
            if ($null -eq $t) { throw "Формула комірки $($p.Row)/$($p.Column): немає таблиці $($p.Sheet)/$($p.Table) у структурі версії $vid." }
            $c = $cols["$t/$($p.Column)"]
            if ($null -eq $c) { throw "Формула комірки $($p.Row)/$($p.Column): немає колонки в $($p.Sheet)/$($p.Table)." }
            $r = $rows["$t/$($p.Row)"]
            if ($null -eq $r) { throw "Формула комірки $($p.Row)/$($p.Column): немає рядка в $($p.Sheet)/$($p.Table)." }
            $k = "$t/$($r.Id)/$($c.Id)"
            if ($seen.ContainsKey($k)) { throw "Формула комірки $($p.Row)/$($p.Column) в $($p.Sheet)/$($p.Table) задана двічі." }
            $seen[$k] = $true
            if ($have.ContainsKey($k)) {
                if ($have[$k].Expression -ceq [string]$p.Expr) { $same++ } else { $upd += [pscustomobject]@{ Id = $have[$k].Id; Expression = [string]$p.Expr } }
                continue
            }
            $row = $df.NewRow()
            $row['TableDefId'] = $t; $row['Scope'] = [byte]2; $row['ColumnDefId'] = $c.Id; $row['RowDefId'] = $r.Id; $row['Dialect'] = [byte]0
            $row['Expression'] = [string]$p.Expr; $row['EvaluationOrder'] = 0; $row['IsCrossSheet'] = $false; $row['IsSnapshot'] = $false; $row['IsDeleted'] = $false
            $df.Rows.Add($row)
        }
        Bulk-Insert $cn 'cfg.FormulaDef' $df
        Log ("  формул комірок (SQL): вставлено {0}, без змін {1}, оновлено {2}" -f $df.Rows.Count, $same, $upd.Count)
        if ($upd.Count -gt 0) {
            $du = New-Object System.Data.DataTable
            [void]$du.Columns.Add('Id', [int]); [void]$du.Columns.Add('Expression', [string])
            foreach ($u in $upd) { [void]$du.Rows.Add([int]$u.Id, [string]$u.Expression) }
            $null = Sql-Exec $cn 'CREATE TABLE #CU (N int IDENTITY(1,1) PRIMARY KEY, Id int, Expression nvarchar(max))'
            Assert-EcrMutationAllowed 'SQL-запис (SqlBulkCopy у #CU)'
            $bc = New-Object System.Data.SqlClient.SqlBulkCopy($cn); $bc.DestinationTableName = '#CU'
            foreach ($n in 'Id', 'Expression') { [void]$bc.ColumnMappings.Add($n, $n) }
            $bc.WriteToServer($du); $bc.Close()
            for ($lo = 0; $lo -lt $du.Rows.Count; $lo += 200) {
                $null = Sql-Exec $cn 'UPDATE f SET Expression = p.Expression, Dialect = 0 FROM cfg.FormulaDef f JOIN #CU p ON p.Id = f.Id WHERE p.N > @lo AND p.N <= @hi' @{ lo = $lo; hi = ($lo + 200) }
            }
            $null = Sql-Exec $cn 'DROP TABLE #CU'
        }
        return ($df.Rows.Count + $same + $upd.Count)
    }
    finally { $cn.Close() }
}

function Put-CellFormulas([int]$vid) {
    $planned = @()
    foreach ($sh in @($Mdl.sheets)) {
        foreach ($tb in @($sh.tables)) {
            foreach ($cf in @($tb.cellFormulas)) {
                if ($null -eq $cf) { continue }
                $planned += [pscustomobject]@{ Sheet = [string]$sh.code; Table = [string]$tb.code; Row = [string]$cf.row; Column = [string]$cf.column; Expr = [string]$cf.expression }
            }
        }
    }
    if ($planned.Count -eq 0) { Log '  формул комірок у моделі немає'; return 0 }
    # WW-02: кілька тисяч формул комірок (Waste 6 346, Water 120, 7a/7b 203) через PUT = години (кожен виклик завантажує всю
    # версію, G-API-1), тому в Sql-режимі структури вони йдуть масово, як формули колонок; публікація їх так само перевіряє.
    if ($StructureMode -eq 'Sql') { return (Put-CellFormulasSql $vid $planned) }
    $st = (Api GET "/api/v1/template-versions/$vid/structure").Json
    $ids = @{}
    foreach ($s in @($st.sheets)) {
        foreach ($t in @($s.tables)) {
            $cols = @{}
            foreach ($c in @($t.columns)) { $cols[[string]$c.code] = [int]$c.id }
            $ids["$($s.code)/$($t.code)"] = @{ Id = [int]$t.id; Cols = $cols }
        }
    }
    $n = 0
    foreach ($p in $planned) {
        $tb = $ids["$($p.Sheet)/$($p.Table)"]
        if ($null -eq $tb) { throw "Формула комірки $($p.Row)/$($p.Column): немає таблиці $($p.Sheet)/$($p.Table) у структурі версії $vid." }
        if (-not $tb.Cols.ContainsKey($p.Column)) { throw "Формула комірки $($p.Row)/$($p.Column): немає колонки в $($p.Sheet)/$($p.Table)." }
        $cellUrl = "/api/v1/template-versions/$vid/tables/$($tb.Id)/formulas/cell/$([uri]::EscapeDataString($p.Row))/$($tb.Cols[$p.Column])"
        $null = Api PUT $cellUrl @{ dialect = 'Template'; expression = $p.Expr }
        $n++
    }
    Log "  формул комірок записано: $n"
    return $n
}

# L1 (CELL-STYLE-PLAN-2026-10-12): стилі за ролями Excel -> cfg.StyleDef через PUT .../styles/{code} (контракт SaveStyleDefCommand).
# Заводяться лише стилі, на які посилаються колонки (styleRole) і таблиці (headerStyleRole). Upsert за кодом: повтор = 0 змін.
# Старі моделі без ключа `styles` проходять без змін (стилів немає - styleId лишається null, як було).
function Ensure-Styles([int]$vid) {
    $S.StyleIds = @{}
    $used = @{}
    foreach ($sh in @($Mdl.sheets)) {
        foreach ($tb in @($sh.tables)) {
            if ($tb.headerStyleRole) { $used[[string]$tb.headerStyleRole] = $true }
            foreach ($c in @($tb.columns)) { if ($c.styleRole) { $used[[string]$c.styleRole] = $true } }
        }
    }
    $n = 0
    foreach ($st in @($Mdl.styles)) {
        if ($null -eq $st -or -not $used.ContainsKey([string]$st.code)) { continue }
        $body = @{
            fontName = $null; fontSize = $null; isBold = [bool]$st.isBold; isItalic = [bool]$st.isItalic
            foregroundArgb = $(if ($null -ne $st.foregroundArgb) { [int]$st.foregroundArgb } else { $null })
            backgroundArgb = $(if ($null -ne $st.backgroundArgb) { [int]$st.backgroundArgb } else { $null })
            borderJson = $null
            horizontalAlign = $(if ($null -ne $st.horizontalAlign) { [int]$st.horizontalAlign } else { $null })
            verticalAlign = $(if ($null -ne $st.verticalAlign) { [int]$st.verticalAlign } else { $null })
            wrapText = [bool]$st.wrapText; numberFormat = $null
        }
        $r = Api PUT "/api/v1/template-versions/$vid/styles/$($st.code)" $body
        $S.StyleIds[[string]$st.code] = [int]$r.Json.id
        $n++
    }
    Log "  стилів ролей Excel: $n"
}
function Style-IdOf($role) {
    if ($role -and $S.StyleIds -and $S.StyleIds.ContainsKey([string]$role)) { return [int]$S.StyleIds[[string]$role] }
    return $null
}

# L2 плану стилів: шапка таблиці через PATCH .../presentation ([{entityType:'TableDef', entityId, field:'HeaderStyleId', value}]).
# У режимі Sql HeaderStyleId уже записано напряму (Fill-StructureSql), тож PATCH потрібен лише для -StructureMode Api.
# Поле HeaderStyleId у білому списку презентаційного патча з'являється з lane cellstyle-l2-2; без нього сервер відповість
# 422 (presentationFieldUnknown) - це попередження, а не відмова побудови: решта шаблону вже опублікована.
function Set-TableHeaderStyles {
    if ($StructureMode -ne 'Api') { return }
    $changes = @()
    foreach ($sh in @($Mdl.sheets)) {
        foreach ($tb in @($sh.tables)) {
            $sid = Style-IdOf $tb.headerStyleRole
            $tid = $S.Tables["$($sh.code)/$($tb.code)"]
            if ($null -ne $sid -and $tid) { $changes += @{ entityType = 'TableDef'; entityId = [int]$tid; field = 'HeaderStyleId'; value = [string]$sid } }
        }
    }
    if ($changes.Count -eq 0) { return }
    if ($changes.Count -eq 1) { $changes += $changes[0] }   # одиночний елемент конвеєр ConvertTo-Json розгорнув би в об'єкт, а не масив
    $r = Invoke-Ecr -Method PATCH -Path "/api/v1/template-versions/$($S.VersionId)/presentation" -Body $changes
    if ($r.Status -ne 200) {
        Log ("  ПОПЕРЕДЖЕННЯ: стиль шапок таблиць не застосовано (HTTP {0}); потрібна lane cellstyle-l2-2. {1}" -f $r.Status, ([string]$r.Text).Substring(0, [Math]::Min(200, ([string]$r.Text).Length)))
    }
    else { Log "  стиль шапок таблиць: $($changes.Count) змін (PATCH presentation)" }
}

# B5 (17.11): версія для річної LAND_UI за планом YearMonths (LandYearMonthsApply.Lib.ps1). Розкладку версій читає з
# GET …/structure (поле layout) - лише для останньої опублікованої і для опублікованої з номером -YearMonthsTargetVersion.
# Повертає id чернетки (нова чи наявна) або $null, коли ціль уже опублікована річною (повтор - 0 змін).
function Select-LandYearMonthsDraft($vers) {
    $lay = @{}
    $pubs = @($vers | Where-Object { [string]$_.status -eq 'Published' } | Sort-Object { [int]$_.id } -Descending)
    $need = @($pubs | Select-Object -First 1)
    if ($YearMonthsTargetVersion) { $need += @($pubs | Where-Object { [string]$_.version -eq $YearMonthsTargetVersion }) }
    foreach ($v in $need) { if (-not $lay.ContainsKey([int]$v.id)) { $lay[[int]$v.id] = (Api GET "/api/v1/template-versions/$($v.id)/structure").Json.layout } }
    $yp = Get-LandYearMonthsVersionPlan -Versions $vers -Layouts $lay -TargetVersion $YearMonthsTargetVersion
    Log ("  YearMonths: ціль {0} ({1}); джерело {2} (id {3}); дія {4}" -f $yp.NewVersion, $yp.Why, $yp.SourceVersion, $yp.SourceId, $yp.Action)
    switch ($yp.Action) {
        'TargetPublished' {
            $S.VersionId = $yp.PublishedId
            Log "  версія $($yp.NewVersion) (id $($yp.PublishedId)) уже опублікована з YearWithMonthColumns - структуру не чіпаю (повтор, 0 змін)."
            return $null
        }
        'ResumeDraft' { Log "  продовження: наявна чернетка $($yp.DraftVersion) (id $($yp.DraftId)), нового клону немає"; return [int]$yp.DraftId }
        default {
            foreach ($sk in @($yp.SkippedDrafts)) { Log "  наявну чернетку $sk пропущено (не змінюється й не видаляється)" }
            $id = New-LandTemplateCloneDraft -Plan $yp
            Log "  клон опублікованої $($yp.SourceVersion) (id $($yp.SourceId), $($yp.SourceLayout)) -> чернетка $($yp.NewVersion) (id $id)"
            return [int]$id
        }
    }
}

# B5 (17.11): у чернетці-клоні місячної версії - те, чого Fill-StructureSql не робить: (1) м'яко прибрати колонки плану
# (table.yearMonths.removed: селектори, змінні формули, немісячні результати) разом з їхніми формулами (колонки й
# комірок) - інакше перевірка публікації yearLayoutPeriodFormula бачила б [Period]-формулу немісячної колонки; прив'язки
# методологій на прибраних колонках сервер не читає (!IsDeleted); (2) Ordinal живих колонок цих таблиць = порядок моделі:
# нові _Mnn вставляються з Ordinal = позиція в моделі й змішувались би з успадкованими (групи MB_O_* несуміжні).
# Гарди в SQL: версія - чернетка (Status=0), рядок ще не змінений (повтор - 0 змін). Порціями по 200 (тригери O(n^2)).
function Set-LandYearMonthsStructureSql([int]$vid) {
    Assert-EcrMutationAllowed 'YearMonths: SQL-прибирання й порядок колонок'
    $cn = New-Object System.Data.SqlClient.SqlConnection($effectiveSqlConnection)
    $cn.Open()
    try {
        $live = @(foreach ($r in (Sql-Query $cn ('SELECT c.Id, c.Code, c.Ordinal, t.Code AS T, s.Code AS S FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id=c.TableDefId ' +
                        'JOIN cfg.SheetDef s ON s.Id=t.SheetDefId WHERE s.TemplateVersionId=@v AND c.IsDeleted=0 AND t.IsDeleted=0 AND s.IsDeleted=0') @{ v = $vid }).Rows) {
                [pscustomobject]@{ Id = [int]$r.Id; Code = [string]$r.Code; Ordinal = [int]$r.Ordinal; Table = [string]$r.T; Sheet = [string]$r.S } })
        $gone = @(Get-LandYearMonthsRemovals -Model $Mdl -Live $live)
        $nCol = 0; $nF = 0
        if ($gone.Count -gt 0) {
            $null = Sql-Exec $cn 'CREATE TABLE #YR (N int IDENTITY(1,1) PRIMARY KEY, Id int)'
            $dt = New-Object System.Data.DataTable; [void]$dt.Columns.Add('Id', [int])
            foreach ($g in $gone) { [void]$dt.Rows.Add([int]$g.Id) }
            Assert-EcrMutationAllowed 'SQL-запис (SqlBulkCopy у #YR)'
            $bc = New-Object System.Data.SqlClient.SqlBulkCopy($cn); $bc.DestinationTableName = '#YR'; [void]$bc.ColumnMappings.Add('Id', 'Id'); $bc.WriteToServer($dt); $bc.Close()
            $guard = 'JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId'
            for ($lo = 0; $lo -lt $dt.Rows.Count; $lo += 200) {
                $nF += [int](Sql-Exec $cn ("UPDATE f SET IsDeleted=1 FROM cfg.FormulaDef f JOIN cfg.ColumnDef c ON c.Id=f.ColumnDefId $guard JOIN #YR y ON y.Id=c.Id " +
                        'WHERE y.N > @lo AND y.N <= @hi AND v.Id=@v AND v.Status=0 AND f.IsDeleted=0') @{ lo = $lo; hi = ($lo + 200); v = $vid })
                $nCol += [int](Sql-Exec $cn ("UPDATE c SET IsDeleted=1, DeletedAt=SYSUTCDATETIME() FROM cfg.ColumnDef c $guard JOIN #YR y ON y.Id=c.Id " +
                        'WHERE y.N > @lo AND y.N <= @hi AND v.Id=@v AND v.Status=0 AND c.IsDeleted=0') @{ lo = $lo; hi = ($lo + 200); v = $vid })
            }
            $null = Sql-Exec $cn 'DROP TABLE #YR'
        }
        Log ("  YearMonths: колонок прибрано (м'яко) {0} із {1} у плані, їхніх формул {2}" -f $nCol, $gone.Count, $nF)
        foreach ($g in @($gone | Select-Object -First 5)) { Log "    - $($g.Sheet)/$($g.Table).$($g.Code)" }
        if ($nCol -ne $gone.Count) { throw "YearMonths: прибрано $nCol колонок із $($gone.Count) - версія $vid не чернетка? Відмова." }
        $goneIds = @{}; foreach ($g in $gone) { $goneIds[[int]$g.Id] = $true }
        $live2 = @($live | Where-Object { -not $goneIds.ContainsKey([int]$_.Id) })
        $ord = @(Get-LandYearMonthsOrdinalPlan -Model $Mdl -Live $live2)
        $nO = 0
        if ($ord.Count -gt 0) {
            $null = Sql-Exec $cn 'CREATE TABLE #YO (N int IDENTITY(1,1) PRIMARY KEY, Id int, Ord int)'
            $dt = New-Object System.Data.DataTable; [void]$dt.Columns.Add('Id', [int]); [void]$dt.Columns.Add('Ord', [int])
            foreach ($o in $ord) { [void]$dt.Rows.Add([int]$o.Id, [int]$o.To) }
            Assert-EcrMutationAllowed 'SQL-запис (SqlBulkCopy у #YO)'
            $bc = New-Object System.Data.SqlClient.SqlBulkCopy($cn); $bc.DestinationTableName = '#YO'
            [void]$bc.ColumnMappings.Add('Id', 'Id'); [void]$bc.ColumnMappings.Add('Ord', 'Ord'); $bc.WriteToServer($dt); $bc.Close()
            for ($lo = 0; $lo -lt $dt.Rows.Count; $lo += 200) {
                $nO += [int](Sql-Exec $cn ('UPDATE c SET Ordinal=y.Ord FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id=c.TableDefId JOIN cfg.SheetDef s ON s.Id=t.SheetDefId ' +
                        'JOIN cfg.TemplateVersion v ON v.Id=s.TemplateVersionId JOIN #YO y ON y.Id=c.Id WHERE y.N > @lo AND y.N <= @hi AND v.Id=@v AND v.Status=0 AND c.Ordinal<>y.Ord') @{ lo = $lo; hi = ($lo + 200); v = $vid })
            }
            $null = Sql-Exec $cn 'DROP TABLE #YO'
        }
        Log ("  YearMonths: Ordinal колонок за моделлю змінено {0} (у плані {1})" -f $nO, $ord.Count)
        foreach ($o in @($ord | Select-Object -First 5)) { Log "    $($o.Key): $($o.From) -> $($o.To)" }
    }
    finally { $cn.Close() }
}

function Stage-Template {
    Log '== Template =='
    LoginAs $BuildUser
    Load-Registries
    $S.Units = @{}
    foreach ($u in @((Api GET '/api/v1/units').Json)) { $S.Units[[string]$u.code] = [int]$u.id }

    $t = (Api GET ('/api/v1/templates?limit=50&q=' + $TemplateCode)).Json
    $tpl = @($t.items) | Where-Object { $_.code -eq $TemplateCode } | Select-Object -First 1
    if ($null -eq $tpl) {
        $c = Api POST '/api/v1/templates' @{ code = $TemplateCode; nameL10n = @{ en = [string]$Mdl.templateNameEn } }
        $t = (Api GET ('/api/v1/templates?limit=50&q=' + $TemplateCode)).Json
        $tpl = @($t.items) | Where-Object { $_.code -eq $TemplateCode } | Select-Object -First 1
    }
    $S.TemplateId = [int]$tpl.id
    $vers = @((Api GET "/api/v1/templates/$($tpl.id)/versions?limit=100").Json.items)
    # Рішення координатора 10.11: свіжий клон останньої опублікованої; наявна чернетка не чіпається (-ReuseDraft - стара поведінка).
    $plan = Get-LandTemplateDraftPlan -Versions $vers -ReuseDraft:$ReuseDraft
    # B5 (17.11): з -Stage YearMonths версію обирає план YearMonths (клон місячної 1.0.18 -> 1.0.19, продовження чернетки
    # цілі, повтор на опублікованій річній - без змін); номер моделі yearMonthsTargetVersion (1.0.17.0) застарів і не діє.
    if ($script:YearMonthsPlan) {
        $ymv = Select-LandYearMonthsDraft $vers
        if ($null -eq $ymv) { return }
        $plan = [pscustomobject]@{ Action = 'YearMonths'; DraftId = $ymv }
    }
    switch ($plan.Action) {
        'YearMonths' { $vid = $plan.DraftId }
        'PublishedNoOp' {
            $S.VersionId = $plan.PublishedId
            Log "  шаблон $TemplateCode вже опублікований (версія $($plan.PublishedVersion), id $($plan.PublishedId)); -ReuseDraft без чернетки - структуру не чіпаю."
            return
        }
        'UseDraft' { $vid = $plan.DraftId; Log "  -ReuseDraft: наявна чернетка $($plan.DraftVersion) (id $vid)" }
        'Clone' {
            foreach ($sk in $plan.SkippedDrafts) { Log "  наявну чернетку $sk пропущено (не змінюється й не видаляється)" }
            $vid = New-LandTemplateCloneDraft -Plan $plan
            Log "  свіжий клон опублікованої $($plan.SourceVersion) (id $($plan.SourceId)) -> чернетка $($plan.NewVersion) (id $vid)"
        }
        default {
            $null = Api POST "/api/v1/templates/$($tpl.id)/versions" @{ versionNumber = [string]$Mdl.versionNumber; cloneFromVersionId = $null }
            $vers = @((Api GET "/api/v1/templates/$($tpl.id)/versions?limit=100").Json.items)
            $vid = [int]($vers | Where-Object { $_.status -eq 'Draft' } | Sort-Object id -Descending | Select-Object -First 1).id
            Log "  порожня чернетка $($Mdl.versionNumber) (id $vid)"
        }
    }
    $S.VersionId = $vid
    Ensure-Styles $vid

    $nCols = 0; $nRows = 0; $nRules = 0; $nF = 0
    $apiSheets = @($Mdl.sheets)
    if ($StructureMode -eq 'Sql') { Fill-StructureSql $vid; $apiSheets = @() }   # API-гілку нижче не виконуємо
    if ($script:YearMonthsPlan) { Set-LandYearMonthsStructureSql $vid }
    foreach ($sh in $apiSheets) {
        $null = Api PUT "/api/v1/template-versions/$vid/sheets/$($sh.code)" @{ nameL10n = (L10n $sh.nameEn $null); ordinal = [int]$sh.ordinal; sheetGroup = $null; isMandatory = [bool]$sh.mandatory; isVisible = [bool]$sh.visible }
        $to = 0
        foreach ($tb in @($sh.tables)) {
            $to++
            $maxRows = $null; if ($tb.maxRows) { $maxRows = [int]$tb.maxRows }
            $tr = (Api PUT "/api/v1/template-versions/$vid/sheets/$($sh.code)/tables/$($tb.code)" @{
                    nameL10n = (L10n $tb.nameEn $tb.nameRu); ordinal = $to; layoutKind = [string]$tb.layout; rowMode = [string]$tb.rowMode; maxDynamicRows = $maxRows }).Json
            $tid = if ($tr.id) { [int]$tr.id } else { [int]$tr.tableDefId }
            $key = "$($sh.code)/$($tb.code)"
            $S.Tables[$key] = $tid
            $S.Cols[$key] = @{}
            $ord = 0
            $formulas = @()
            foreach ($c in @($tb.columns)) {
                $ord++
                $type = [string]$c.dataType
                $lookup = $null
                if ($type -eq 'Lookup') {
                    if (-not $S.Registries.ContainsKey([string]$c.registry)) { throw "Колонка $key/$($c.code): немає довідника $($c.registry)" }
                    $lookup = [int]$S.Registries[[string]$c.registry]
                }
                $isMonth = [bool]($c.month)
                $body = @{
                    headerL10n = (L10n ([string]$c.headerEn).Substring(0, [Math]::Min(250, ([string]$c.headerEn).Length)) $c.headerRu)
                    ordinal = $ord; dataType = $type; isRequired = [bool]$c.required; isReadOnly = [bool]($c.readOnly -or $type -in 'Formula', 'Calculated')
                    isHidden = [bool]$c.hidden; precision = $(if ($c.precision) { [int]$c.precision } else { $null }); scale = $(if ($c.scale) { [int]$c.scale } else { $null })
                    defaultValue = $(if ($c.default) { [string]$c.default } else { $null }); displayFormat = (Resolve-LandDisplayFormat $c); styleId = (Style-IdOf $c.styleRole)
                    lookupRegistryDefId = $lookup; lookupFilter = $null; unitId = (UnitId $c.unit); widthPx = $(if ($c.widthPx) { [int]$c.widthPx } else { $null })
                    isMonthColumn = $isMonth; monthNumber = $(if ($isMonth) { [int]$c.month } else { $null })
                }
                if ($c.header_hint) { }
                $cr = Api PUT "/api/v1/template-versions/$vid/tables/$tid/columns/$($c.code)" $body
                $cid = if ($cr.Json.id) { [int]$cr.Json.id } else { [int]$cr.Json.columnDefId }
                $S.Cols[$key][[string]$c.code] = $cid
                $nCols++
                if ($c.expression) { $formulas += @{ id = $cid; expr = [string]$c.expression; code = [string]$c.code } }
            }
            foreach ($f in $formulas) {
                $null = Api PUT "/api/v1/template-versions/$vid/tables/$tid/formulas/column/$($f.id)" @{ dialect = 'Template'; expression = $f.expr }
                $nF++
            }
            $ro = 0
            foreach ($rw in @($tb.rows)) {
                $ro++
                $rowBody = @{
                    labelL10n = (L10n ([string]$rw.en) $rw.ru); ordinal = $ro; rowKind = [string]$rw.kind; parentRowKey = $(if ($rw.parent) { [string]$rw.parent } else { $null }); isReadOnly = $false }
                # B175: дефолти комірок рядка - лише коли модель їх має (відсутнє поле сервер читає як «не змінювати»).
                $rowCellDefaults = Get-LandRowCellDefaults $rw
                if ($null -ne $rowCellDefaults) { $rowBody['cellDefaults'] = $rowCellDefaults }
                $null = Api PUT "/api/v1/template-versions/$vid/tables/$tid/rows/$($rw.key)" $rowBody
                $nRows++
            }
            foreach ($ru in @($tb.rules)) {
                $cid = $S.Cols[$key][[string]$ru.column]
                $null = Api PUT "/api/v1/template-versions/$vid/tables/$tid/validation-rules/$($ru.code)" @{
                    severity = [string]$ru.severity; scope = [int]$ru.scope; expression = [string]$ru.expression; messageL10n = @{ en = [string]$ru.message }; columnDefId = $cid; isActive = $true }
                $nRules++
            }
        }
        Log ("  аркуш {0}: таблиць {1}" -f $sh.code, @($sh.tables).Count)
    }
    Log "  колонок $nCols, формул $nF, рядків $nRows, правил $nRules"
    $nCell = Put-CellFormulas $vid
    $nStale = Invoke-StaleTables $vid

    # умовне форматування: колонкові правила моделі + правила з областю (L6: scope row / tableCode, textEq/textNe) - одним PUT на версію.
    # Правила з областю потребують lane cellstyle-l6-3: сервер без неї міг би проігнорувати поля області й зробити правило колонковим
    # (фарбувало б усю колонку), тому після PUT читаємо набір назад і, якщо області не збереглися, відкочуємо до колонкових правил.
    $scopedRules = @(ConvertTo-LandCfRules $Mdl)
    if (@($Mdl.conditionalFormats).Count -gt 0 -or $scopedRules.Count -gt 0) {
        $g = Invoke-Ecr -Method GET -Path "/api/v1/template-versions/$vid/conditional-formats"
        $etag = [string]$g.Headers['ETag']
        $rules = @($Mdl.conditionalFormats | ForEach-Object { @{ columnCode = [string]$_.columnCode; operator = [string]$_.operator; value = [string]$_.value; valueTo = $null
                    backgroundHex = [string]$_.backgroundHex; foregroundHex = [string]$_.foregroundHex; isBold = [bool]$_.isBold } })
        $plain = @($rules)
        $h = @{}; if ($etag) { $h['If-Match'] = $etag }
        $cr = Invoke-Ecr -Method PUT -Path "/api/v1/template-versions/$vid/conditional-formats" -Body @{ rules = @($plain + $scopedRules) } -Headers $h
        Log ("  умовне форматування: правил {0} (з областю {1}): HTTP {2} {3}" -f ($plain.Count + $scopedRules.Count), $scopedRules.Count, $cr.Status, $(if ($cr.Status -ne 200) { ([string]$cr.Text).Substring(0, [Math]::Min(250, ([string]$cr.Text).Length)) } else { '' }))
        if ($cr.Status -eq 200 -and $scopedRules.Count -gt 0) {
            $back = Invoke-Ecr -Method GET -Path "/api/v1/template-versions/$vid/conditional-formats"
            $kept = @(@($back.Json) | Where-Object { $_.tableCode }).Count
            if ($kept -lt $scopedRules.Count) {
                Log "  ПОПЕРЕДЖЕННЯ: сервер зберіг $kept із $($scopedRules.Count) правил з областю (потрібна lane cellstyle-l6-3); відкочую до колонкових правил."
                $etag2 = [string]$back.Headers['ETag']
                $h2 = @{}; if ($etag2) { $h2['If-Match'] = $etag2 }
                $rb = Invoke-Ecr -Method PUT -Path "/api/v1/template-versions/$vid/conditional-formats" -Body @{ rules = $plain } -Headers $h2
                Log ("  відкат умовного форматування: HTTP {0}" -f $rb.Status)
            }
        }
    }
    # Місячні смуги (D-нове, 10.11): ті самі групи «January…December» + квартал/розділ, що й Add-LandMonthGroups.ps1 для
    # опублікованої 1.0.14.0 — спільний LandMonthBands.Lib.ps1, джерело land-month-bands.json. Повтор на чернетці — 0 змін.
    $bands = Invoke-LandMonthBands -VersionId $vid -Source (Read-LandMonthBandSource (Join-Path $here 'land-month-bands.json')) -Log { param($bandLine) Log $bandLine } `
        -OutputGroupsByTable (Get-LandYearMonthsOutputGroups $Mdl)
    Log ("  місячні смуги: таблиць з місяцями {0}, місячних груп {1}, батьківських {2}, колонок у групах {3}; PUT {4}, PATCH {5}" -f `
            $bands.TablesWithMonths, $bands.MonthGroups, $bands.ParentGroups, $bands.AssignedColumns, $bands.Puts, $bands.Patches)
    if ($bands.TablesSkippedErrors -gt 0) { throw ('Місячні смуги: ' + ($bands.Errors -join '; ')) }
    # Розкладка версії (D-474): на чернетці, ДО публікації - після неї сервер відмовляє (409 ECR-SCHM-0409). Клон успадковує
    # розкладку джерела (1.0.15.0 - PerMonthCopies), тому ставимо явно. Спершу сторож: річна розкладка має сенс лише тоді, коли
    # в моделі немає таблиць «копія на період» - інакше перемикач місяців зник би, а їхні місячні копії стали б недосяжні.
    $perPeriod = @(Get-LandPerPeriodTables $Mdl)
    if ($Layout -eq 'YearWithMonthColumns' -and $perPeriod.Count -gt 0) {
        throw ("Розкладка YearWithMonthColumns неможлива: у моделі є таблиці не MonthsInColumns/Static: " + ($perPeriod -join ', '))
    }
    $lay = Invoke-Ecr -Method PUT -Path "/api/v1/template-versions/$vid/layout" -Body @{ layout = $Layout }
    if ($lay.Status -in 404, 405) { throw "PUT /template-versions/$vid/layout: HTTP $($lay.Status) - сервер без D-474 (lane template-layout не розгорнуто); розкладку $Layout поставити неможливо." }
    Assert-EcrOk $lay "layout $vid"
    Log "  розкладка версії: $Layout (таблиць «копія на період» у моделі: 0)"
    # B5: псевдоніми місяця (L0b) - після місячних колонок, прибирання селекторів і розкладки (сервер перевіряє їх правилами
    # публікації: жива місячна ціль, ім'я не збігається з живим кодом, YearWithMonthColumns); до публікації (лише чернетка).
    if ($script:YearMonthsPlan) {
        $aliasItems = Get-LandMonthInputAliasItems -Model $Mdl -Aliases @($script:YearMonthsPlan.Aliases)
        $null = Invoke-LandMonthInputAliases -VersionId $vid -Items $aliasItems -Log { param($logLine) Log $logLine }
    }
    # шапка Contract (13 полів) — офіційним скриптом на цій чернетці, з публікацією
    $pw = ConvertTo-SecureString $Acc[$BuildUser] -AsPlainText -Force
    # -PermitLookup передається лише явно: без нього діє значення маніфесту (LAND_PERMIT), поведінка Land не змінюється.
    $permitArgs = if ($PermitLookup) { @{ PermitLookup = $PermitLookup } } else { @{} }
    & (Join-Path $here 'Apply-ContractHeader.ps1') -TemplateCode $TemplateCode -BaseUrl $BaseUrl -User $BuildUser -Password $pw -ConfirmStand $childStand -UseExistingDraft @permitArgs
    $vers = @((Api GET "/api/v1/templates/$($S.TemplateId)/versions?limit=100").Json.items)
    $pub = $vers | Where-Object { $_.status -eq 'Published' } | Sort-Object id -Descending | Select-Object -First 1
    if ($null -eq $pub) { throw 'Після Apply-ContractHeader немає опублікованої версії.' }
    $S.VersionId = [int]$pub.id
    Log "  опубліковано версію $($pub.version) (id $($pub.id))"
    Set-TableHeaderStyles
}

# ==================== Project ====================
function Items($j) {
    if ($null -eq $j) { return @() }
    if ($j -is [array]) { return $j }
    if ($j.PSObject.Properties['items']) { return @($j.items) }
    return @($j)
}
function Set-RoleGrants([string]$roleCode, [object[]]$wanted) {
    $roles = Items (Api GET '/api/v1/roles').Json
    $role = $roles | Where-Object { $_.code -eq $roleCode } | Select-Object -First 1
    if ($null -eq $role) { throw "Немає ролі $roleCode" }
    $g = Api GET "/api/v1/roles/$($role.id)/grants"
    $etag = [string]$g.Headers['ETag']
    $cur = @()
    $src = $g.Json
    $list = if ($src.PSObject.Properties['grants']) { @($src.grants) } else { Items $src }
    foreach ($x in $list) {
        if ($null -ne $x.resourceId) { $cur += @{ resourceKind = [string]$x.resourceKind; resourceId = [int]$x.resourceId; level = [string]$x.level; isDeny = [bool]$x.isDeny } }
    }
    $merged = @($cur)
    foreach ($w in $wanted) {
        $same = @($merged | Where-Object { $_.resourceKind -eq $w.resourceKind -and $_.resourceId -eq $w.resourceId -and $_.isDeny -eq $w.isDeny })
        if ($same.Count -gt 0) { $same[0].level = $w.level; continue }
        $merged += $w
    }
    $h = @{}
    if ($etag) { $h['If-Match'] = $etag }
    $null = Api PUT "/api/v1/roles/$($role.id)/grants" @{ grants = $merged } $h
}

function Stage-Project {
    Log '== Project =='
    LoginAs $BuildUser
    $pols = Items (Api GET '/api/v1/projects/period-policies').Json
    $pol = $pols | Where-Object { $_.code -eq 'LAND_OPEN' } | Select-Object -First 1
    if ($null -eq $pol) {
        $pol = (Api POST '/api/v1/projects/period-policies' @{ code = 'LAND_OPEN'; openOffsetDays = 0; graceOffsetDays = 800; hardCloseOffsetDays = 900; yearGraceOffsetDays = 900 }).Json
        Log '  політика LAND_OPEN створена'
    }
    $tpl = (Api GET ('/api/v1/templates?limit=50&q=' + $TemplateCode)).Json
    $t = @(Items $tpl) | Where-Object { $_.code -eq $TemplateCode } | Select-Object -First 1
    $pub = @(Items (Api GET "/api/v1/templates/$($t.id)/versions?limit=100").Json) | Where-Object { $_.status -eq 'Published' } | Sort-Object id -Descending | Select-Object -First 1
    if ($null -eq $pub) { throw 'Немає опублікованої версії шаблону (етап Template).' }
    $S.VersionId = [int]$pub.id
    $projs = Items (Api GET '/api/v1/projects').Json
    $p = $projs | Where-Object { $_.code -eq $ProjectCode } | Select-Object -First 1
    $projectCreated = $false
    if ($null -eq $p) {
        $projectCreated = $true
        $c = Api POST '/api/v1/projects' @{ code = $ProjectCode; nameL10n = @{ en = "Land UI acceptance $Year" }; timeZoneId = 'Asia/Atyrau'; periodKind = 'Monthly'; year = $Year
            templateVersionId = $S.VersionId; periodPolicyId = [int]$pol.id; customPeriodCount = $null }
        $projs = Items (Api GET '/api/v1/projects').Json
        $p = $projs | Where-Object { $_.code -eq $ProjectCode } | Select-Object -First 1
        Log "  проєкт $ProjectCode створено (id $($p.id))"
    }
    $S.ProjectId = [int]$p.id
    # гранти ролей (Security.ManageRoles — bootstrap)
    LoginAs 'bootstrap'
    $pid_ = $S.ProjectId
    Set-RoleGrants 'LandOwner' @(@{ resourceKind = 'Project'; resourceId = $pid_; level = 'Manage'; isDeny = $false })
    Set-RoleGrants 'LandDataEntry' @(@{ resourceKind = 'Project'; resourceId = $pid_; level = 'Submit'; isDeny = $false })
    Set-RoleGrants 'LandApprover' @(@{ resourceKind = 'Project'; resourceId = $pid_; level = 'Manage'; isDeny = $false })
    Set-RoleGrants 'Viewer' @(@{ resourceKind = 'Project'; resourceId = $pid_; level = 'Read'; isDeny = $false })
    Set-RoleGrants 'LandRestricted' @(@{ resourceKind = 'Project'; resourceId = $pid_; level = 'Write'; isDeny = $false })
    LoginAs $BuildUser
    # маршрут погодження = роль LandApprover
    $roles = Items (Api GET '/api/v1/roles').Json
    $ar = $roles | Where-Object { $_.code -eq 'LandApprover' } | Select-Object -First 1
    $rr = Invoke-Ecr -Method PUT -Path "/api/v1/projects/$pid_/approval-route" -Body @{ roleIds = @([int]$ar.id) }
    Log "  маршрут погодження: HTTP $($rr.Status)"
    if ($projectCreated) {
        # ✎ project-window (рішення 13.12): новий проєкт успадковує системне вікно (45 днів); «year grace» політики на нього
        # не діє. Широке вікно задає явна дія «вікно проєкту» - до активації, тим самим числом днів, що й політика LAND_OPEN;
        # під $BuildUser після грантів (потрібен грант Manage на проєкт). Наявний проєкт не чіпаємо.
        $null = Api PUT "/api/v1/projects/$pid_/window" @{ offsetDays = 900; reason = 'Land builder: wide project window' }
        Log '  вікно проєкту: 900 днів'
    }
    $ac = Invoke-Ecr -Method POST -Path "/api/v1/projects/$pid_/activate"
    Log "  активація: HTTP $($ac.Status) $(Get-EcrErrorCode $ac)"
    $cal = (Api GET "/api/v1/projects/$pid_/periods").Json
    Log ('  періоди: ' + ((@($cal.periods) | ForEach-Object { "$($_.periodKey)=$($_.state)" }) -join ' '))
    # закріпити поточним червень (дані наповнення за шестим місяцем)
    $pp = @($cal.periods) | Where-Object { [int]$_.periodKey -eq ($Year * 100 + 6) } | Select-Object -First 1
    if ($pp) { $null = Invoke-Ecr -Method PUT -Path "/api/v1/projects/$pid_/current-period" -Body @{ pinnedPeriodId = [int]$pp.id; reason = 'Land UI acceptance base' } }
    # сценарій «deny»: роль LandRestricted не бачить аркуш «7. Water Report»
    Load-Structure
    if ($S.SheetIds.ContainsKey('S07_WATER_REPORT')) {
        LoginAs 'bootstrap'
        Set-RoleGrants 'LandRestricted' @(@{ resourceKind = 'Sheet'; resourceId = [int]$S.SheetIds['S07_WATER_REPORT']; level = 'Read'; isDeny = $true })
        LoginAs $BuildUser
    }
}

# ==================== Structure / Documents ====================
function Load-Structure {
    $t = (Api GET ('/api/v1/templates?limit=50&q=' + $TemplateCode)).Json
    $tpl = @(Items $t) | Where-Object { $_.code -eq $TemplateCode } | Select-Object -First 1
    $pub = @(Items (Api GET "/api/v1/templates/$($tpl.id)/versions?limit=100").Json) | Where-Object { $_.status -eq 'Published' } | Sort-Object id -Descending | Select-Object -First 1
    $S.VersionId = [int]$pub.id
    $st = (Api GET "/api/v1/template-versions/$($S.VersionId)/structure").Json
    $S.SheetIds = @{}; $S.Tables = @{}; $S.Cols = @{}; $S.ShortTable = @{}
    foreach ($sh in @($st.sheets)) {
        $S.SheetIds[[string]$sh.code] = [int]$sh.id
        foreach ($tb in @($sh.tables)) {
            $key = "$($sh.code)/$($tb.code)"
            $S.Tables[$key] = [int]$tb.id
            $S.ShortTable[[string]$tb.code] = $key
            $S.Cols[$key] = @{}
            foreach ($c in @($tb.columns)) { $S.Cols[$key][[string]$c.code] = [int]$c.id }
        }
    }
}
function ColId([string]$shortTable, [string]$col) {
    $k = $S.ShortTable[$shortTable]
    if (-not $k) { throw "Немає таблиці $shortTable" }
    $id = $S.Cols[$k][$col]
    if (-not $id) { throw "Немає колонки $shortTable/$col" }
    return [int]$id
}

# ==================== Methodologies ====================
$AF_TABLE = @{ ECW_C05_01 = 'T3_00'; ECW_C05_02 = 'T3_00'; ECW_C05_03 = 'T3_00'; ECW_C05_04 = 'T3_00'; ECW_C05_05 = 'T3_00'; ECW_C06_01 = 'T4_01'
    ECW_C07_07 = 'T5_08'; ECW_C07_08 = 'T5_09'; ECW_C07_21 = 'T5_27' }
$PublishList = @('ECW_C05_01', 'ECW_C05_02', 'ECW_C05_03', 'ECW_C05_04', 'ECW_C05_05', 'ECW_C06_01', 'ECW_C07_07', 'ECW_C07_08', 'ECW_C07_21')

function Stage-Methodologies {
    Log '== Methodologies =='
    LoginAs $BuildUser
    Load-Structure
    Load-Registries
    $pr = Items (Api GET '/api/v1/projects').Json | Where-Object { $_.code -eq $ProjectCode } | Select-Object -First 1
    $S.ProjectId = [int]$pr.id
    $S.Units = @{}
    foreach ($u in @((Api GET '/api/v1/units').Json)) { $S.Units[[string]$u.code] = [int]$u.id }
    # 1. імпорт пакета AF (чернетки)
    $ms = Items (Api GET '/api/v1/methodologies').Json
    if (-not ($ms | Where-Object { $_.code -eq 'ECW_C05_01' })) {
        $pkg = Get-Content -LiteralPath $afFile -Raw -Encoding UTF8 | ConvertFrom-Json
        # P-1124-1: імпорт пакета AF заводить формульні чернетки, а формульний авторинг у продукті вимкнено -
        # стенд збирання має бути піднятий з ECR_Calculations__FormulaEngineAuthoring__Enabled=true.
        $probe = Invoke-Ecr -Method POST -Path '/api/v1/methodologies/import?dryRun=true&timeZone=Asia%2FAtyrau' -Body $pkg
        if ([string]$probe.Text -match 'formulaEngineRetired') {
            throw 'Стенд відхиляє формульний авторинг (err.ECR-CALC-0422.formulaEngineRetired): підніміть API з ECR_Calculations__FormulaEngineAuthoring__Enabled=true для збирання Land з AF.'
        }
        $dry = Api POST '/api/v1/methodologies/import?dryRun=true&timeZone=Asia%2FAtyrau' $pkg
        Log ("  dry-run імпорту: outcome={0}" -f $dry.Json.outcome)
        $imp = Api POST '/api/v1/methodologies/import?dryRun=false&timeZone=Asia%2FAtyrau' $pkg
        Log ("  імпорт: outcome={0}" -f $imp.Json.outcome)
        $ms = Items (Api GET '/api/v1/methodologies').Json
    }
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }
    $running = RegEntryId 'LAND_GENERIC_EQUIPSTATUS' 'Running'
    function Rule([string]$tbl, [hashtable]$conds) {
        $h = [ordered]@{}
        foreach ($k in $conds.Keys) { $h[[string](ColId $tbl $k)] = [string]$conds[$k] }
        $h[[string](ColId $tbl 'Land_Status')] = [string]$running
        return ($h | ConvertTo-Json -Compress)
    }
    $eqReg = 'LAND_STATIONARY_TYPE_OF_EQUIPMENT'; $fuReg = 'LAND_STATIONARY_TYPE_OF_FUEL'
    function E3([string]$eq, [string]$fu) { return Rule 'T3_00' @{ Land_TypeEquipment = (RegEntryId $eqReg $eq); Land_TypeFuel = (RegEntryId $fuReg $fu) } }
    function Pairs($a, $b) { $o = @(); foreach ($x in $a) { foreach ($y in $b) { $o += , @($x, $y) } }; return $o }
    $rules = @{}
    $rules['ECW_C05_01'] = @(Pairs @('Compressor', 'Pump', 'Generator') @('Diesel', 'Kerosene') | ForEach-Object { E3 $_[0] $_[1] })
    $rules['ECW_C05_02'] = @(Pairs @('Compressor', 'Generator') @('Gasoline') | ForEach-Object { E3 $_[0] $_[1] })
    $rules['ECW_C05_03'] = @(E3 'Gasoline blow torch' 'Gasoline')
    $rules['ECW_C05_04'] = @(Pairs @('Heater-Blower', 'Hot-water boiler', 'Asphalt heater') @('Diesel', 'Kerosene') | ForEach-Object { E3 $_[0] $_[1] })
    $rules['ECW_C05_05'] = @(Pairs @('Steam boiler', 'Hot-water boiler') @('Makat Gas', 'Fuel gas (HMB)', 'LPG (HMB)', 'Fuel gas (Export)', 'Fuel gas (Internal)') | ForEach-Object { E3 $_[0] $_[1] })
    $rules['ECW_C06_01'] = @('Diesel', 'Gasoline' | ForEach-Object { Rule 'T4_01' @{ Land_TypeFuel = (RegEntryId 'LAND_GENERIC_TYPE_OF_FUEL' $_) } })
    $rules['ECW_C07_07'] = @('Bilge water', 'Diesel', 'Gasoline', 'Jet fuel', 'Lubricant', 'Recovered oil', 'Solvent' | ForEach-Object { Rule 'T5_08' @{ Land_TypeStorMaterial = (RegEntryId 'LAND_OTHER_TANKFARM' $_) } })
    $desc = RegEntryId 'LAND_OTHER_PETROLSTATION_DESCRIPTION_OF_EQUIPMENT' 'Petrol station'
    $rules['ECW_C07_08'] = @(Pairs @('Ground level tank', 'Undergound tank') @('Diesel', 'Gasoline', 'Jet fuel', 'Lubricant') | ForEach-Object {
            Rule 'T5_09' @{ Land_DescriptionEquipment = $desc; Land_TypePetrStationRef = (RegEntryId 'LAND_OTHER_PETROLSTATION_TYPE' $_[0]); Land_TypePumpedLiquid = (RegEntryId 'LAND_OTHER_PETROLSTATION' $_[1]) } })
    $rules['ECW_C07_21'] = @('LPG', 'Diesel', 'Gasoline', 'Propane' | ForEach-Object { Rule 'T5_27' @{ Land_TypeBurnFuelRef = (RegEntryId 'LAND_OTHER_STATIONARY_TYPEOFSTREAMS' $_) } })

    function NameOf([string]$reg, [string]$pre) {
        $r = @($Mdl.registries) | Where-Object { $_.code -eq $reg } | Select-Object -First 1
        foreach ($e in @($r.entries)) { if ([string]$e.en -like "$pre*" -or [string]$e.name -like "$pre*") { return [string]$e.name } }
        throw "Немає значення '$pre' у довіднику $reg"
    }
    $fd = NameOf 'LAND_STATIONARY_TYPE_OF_FUEL' 'Diesel'; $fk = NameOf 'LAND_STATIONARY_TYPE_OF_FUEL' 'Kerosene'
    $mfd = NameOf 'LAND_GENERIC_TYPE_OF_FUEL' 'Diesel'; $mfg = NameOf 'LAND_GENERIC_TYPE_OF_FUEL' 'Gasoline'
    # ✎ 2026-10-14 (LAND-5094, діагноз Е): 'Jet fuel' і 'Solvent' -> Kerosene (ECW_C07_07.cs:104-114); 'Fuel oil' -> Fuel
    # (:140-144) лише коли такий запис є в довіднику (у LAND_OTHER_TANKFARM його немає - гілку не додаємо).
    $sm = @{}; foreach ($n in 'Diesel', 'Gasoline', 'Bilge water', 'Lubricant', 'Recovered oil', 'Jet fuel', 'Solvent') { $sm[$n] = NameOf 'LAND_OTHER_TANKFARM' $n }
    $smFuelTail = "''"
    try { $smFuel = NameOf 'LAND_OTHER_TANKFARM' 'Fuel oil'; $smFuelTail = "if(REGFIELD(@Land_TypeStorMaterial,'NAME') = '$smFuel', 'Fuel', '')" } catch { }
    $pl = @{}; foreach ($n in 'Diesel', 'Gasoline', 'Jet fuel', 'Lubricant') { $pl[$n] = NameOf 'LAND_OTHER_PETROLSTATION' $n }
    $CAT = @{
        ECW_C05_02 = '!ECW_Category'
        ECW_C05_04 = "if(REGFIELD(@Land_TypeFuel,'NAME') = '$fd', 'Diesel', if(REGFIELD(@Land_TypeFuel,'NAME') = '$fk', 'Kerosene', ''))"
        ECW_C06_01 = "if(REGFIELD(@Land_TypeFuel,'NAME') = '$mfd', 'Diesel', if(REGFIELD(@Land_TypeFuel,'NAME') = '$mfg', 'Gasoline', ''))"
        ECW_C07_07 = "if(REGFIELD(@Land_TypeStorMaterial,'NAME') = '$($sm.Diesel)', 'Diesel', if(REGFIELD(@Land_TypeStorMaterial,'NAME') = '$($sm.Gasoline)', 'Gasoline', if(REGFIELD(@Land_TypeStorMaterial,'NAME') = '$($sm['Bilge water'])' or REGFIELD(@Land_TypeStorMaterial,'NAME') = '$($sm.Lubricant)', 'Base', if(REGFIELD(@Land_TypeStorMaterial,'NAME') = '$($sm['Recovered oil'])', 'Recovered', if(REGFIELD(@Land_TypeStorMaterial,'NAME') = '$($sm['Jet fuel'])' or REGFIELD(@Land_TypeStorMaterial,'NAME') = '$($sm.Solvent)', 'Kerosene', $smFuelTail)))))"
        ECW_C07_08 = "if(REGFIELD(@Land_TypePumpedLiquid,'NAME') = '$($pl.Diesel)', 'Diesel', if(REGFIELD(@Land_TypePumpedLiquid,'NAME') = '$($pl.Gasoline)', 'Gasoline', if(REGFIELD(@Land_TypePumpedLiquid,'NAME') = '$($pl['Jet fuel'])', 'Kerosene', if(REGFIELD(@Land_TypePumpedLiquid,'NAME') = '$($pl.Lubricant)', 'MineralOil', ''))))"
        ECW_C07_21 = '!ECW_Category'
    }
    $docId = 0
    if ($S.ProjectId) { $docId = [int]((Items (Api GET "/api/v1/documents?projectId=$($S.ProjectId)&limit=5").Json | Select-Object -First 1).id) }
    # B5: документ потрібен лише golden-тестам НЕопублікованих методологій; на стенді з опублікованими (YearMonths лише
    # прив'язує місячні колонки) його відсутність не відмова.
    $needDoc = @($PublishList | Where-Object { $mid[$_] -and [string](Items (Api GET "/api/v1/methodologies/$($mid[$_])/versions").Json | Sort-Object id -Descending | Select-Object -First 1).status -ne 'Published' }).Count -gt 0
    if (-not $docId -and $needDoc) { throw 'Немає документа для golden-тестів (спершу -Stage Documents).' }
    function Arg([string]$c, $v) {
        if ($v -is [hashtable]) { return @{ argumentCode = $c; value = $null; valueString = $null; unitId = $null; entryId = [int]$v.entryId } }
        if ($v -is [string]) { return @{ argumentCode = $c; value = $null; valueString = $v; unitId = $null } }
        return @{ argumentCode = $c; value = [double]$v; valueString = $null; unitId = $null }
    }
    $ovh = 'Not passed overhaul - Не прошел капитальный ремонт'
    $Tests = @{
        ECW_C05_01 = @{ case = 'P1'; tol = '0.000001'; inp = @{ Land_Power = 500; Land_Rotation = '<1500'; Land_OverhauledEngines = $ovh; Land_RunningHoursMonthly = 100; Land_Measure_FuelSubstanceConsumptionOrPumpedVolume = 20 }
            exp = @{ ECW_EC_tons_NOx = 0.8; ECW_EC_tons_301 = 0.64; ECW_EC_tons_304 = 0.104; ECW_EC_tons_337 = 0.52; ECW_EC_gsec_NOx = 1.333333; ECW_EC_gsec_301 = 1.066667 } }
        ECW_C05_02 = @{ case = 'P2'; tol = '0.000000001'; inp = @{ CalculationMonth = 6; Land_RunningHoursMonthly = 50; Land_Measure_FuelSubstanceConsumptionOrPumpedVolume = 0 }
            exp = @{ ECW_EC_tons_NOx = 0.00000875; ECW_EC_tons_301 = 0.000007; ECW_EC_tons_304 = 0.0000011375; ECW_EC_gsec_NOx = 0.000048611; ECW_EC_tons_337 = 0.00046875 } }
        ECW_C05_03 = @{ case = 'P3'; tol = '0.00000001'; inp = @{ Land_RunningHoursMonthly = 10; Land_Measure_FuelSubstanceConsumptionOrPumpedVolume = 0.01 }
            exp = @{ ECW_EC_tons_NOx = 0.000006; ECW_EC_tons_301 = 0.0000048; ECW_EC_gsec_NOx = 0.00016667 } }
        ECW_C05_04 = @{ case = 'ST025'; tol = '0.000001'; inp = @{ Land_Measure_FuelSubstanceConsumptionOrPumpedVolume = 4.684; Land_RunningHoursMonthly = 52; Land_EF_KNO2 = 0.113767; Land_TypeFuel = @{ reg = 'LAND_STATIONARY_TYPE_OF_FUEL'; name = $fd } }
            exp = @{ ECW_EC_tons_301 = 0.0182247; ECW_EC_gsec_301 = 0.0973543; ECW_EC_tons_337 = 0.0640771 } }
        ECW_C05_05 = @{ case = 'P4'; tol = '0.000001'; inp = @{ Density = 0.75; FuelLowerHeating = 36; H2Smass = 2; MercaptanSulphurContent = 0.5; Land_EF_KNO2 = 0.1; Land_GasConsumption = 100000; Land_RunningHoursMonthly = 100 }
            exp = @{ ECW_EC_tons_301 = 0.288; ECW_EC_tons_337 = 0.9; ECW_EC_tons_330 = 3.57 } }
        ECW_C06_01 = @{ case = 'P5'; tol = '0.000001'; inp = @{ Land_Measure_FuelConsumptionTonn = 2.5; Land_Measure_FuelConsumptionKgh = 40; Land_Measure_TotQuantTransport = 1; Land_TypeFuel = @{ reg = 'LAND_GENERIC_TYPE_OF_FUEL'; name = $mfd } }
            exp = @{ ECW_EC_tons_301 = 0.025; ECW_EC_tons_330 = 0.05; ECW_EC_tons_337 = 0.25; ECW_EC_gsec_301 = 0.111111; ECW_EC_gsec_337 = 1.111111 } }
        ECW_C07_07 = @{ case = 'D5'; tol = '0.00000001'; inp = @{ DaysInCalcMonth = 24; DaysInCalcYear = 365; Land_ERG_ExpFactor = 0.8; Land_ERG_MaximumVolume = 5; Land_ERG_StorEmissions = 0.081; Land_Measure_OperTimeDays = 24; Land_Measure_QuantLiquid = 0; Winter = 0
                Land_TypeStorMaterial = @{ reg = 'LAND_OTHER_TANKFARM'; name = $sm.Diesel } }
            exp = @{ ECW_EC_tons_333 = 0.000000043247; ECW_EC_gsec_333 = 0.0000121956; ECW_EC_gsec_2754 = 0.00434336 } }
        ECW_C07_21 = @{ case = 'IGN'; tol = '0.0000001'; inp = @{ Con_Region = 'Mangistau - Мангистау'; Land_TypeBurnFuel = 'Diesel - Дизель'; Land_Measure_IgnitionsNumber = 10 }
            exp = @{ ECW_EC_tons_301 = 0.000139; ECW_EC_tons_337 = 0.02175; ECW_EC_tons_328 = 0.00261 } }
        ECW_C07_08 = @{ case = 'OT021'; tol = '0.000000001'; inp = @{ Land_Measure_QuantFuel = 897.045; Land_ERG_Vsl = 45; Land_ERG_DurationAVGdischarge = 3600; Winter = 0
                Land_TypePetrStation = 'Ground level tank - Наземный резервуар'; Land_TypePumpedLiquid = @{ reg = 'LAND_OTHER_PETROLSTATION'; name = $pl.Diesel } }
            exp = @{ ECW_EC_tons_333 = 0.0001566508652414; ECW_EC_gsec_333 = 0.00007875; ECW_EC_tons_2754 = 0.0557900867209655; ECW_EC_gsec_2754 = 0.02804625 } }
    }
    foreach ($name in $PublishList) {
        $m = $mid[$name]
        if (-not $m) { Log "  ! методології $name немає"; continue }
        $tbl = $AF_TABLE[$name]
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if ([string]$v.status -eq 'Published') {
            Log "  $name вже опублікована"
            # B5: після -Stage YearMonths вихід опублікованої методології прив'язується до 12 місячних колонок нової версії
            # (раніше гілка лише пропускала методологію - місячні колонки аркушів 3-5 лишались би без джерела).
            if ($script:YearMonthsPlan) {
                $tbP = @($Mdl.sheets | ForEach-Object { $_.tables } | Where-Object { $_.code -eq $tbl }) | Select-Object -First 1
                $fxP = Items (Api GET "/api/v1/methodologies/$m/versions/$([int]$v.id)/formulas").Json
                $want = @()
                foreach ($c in @($fxP | ForEach-Object { [string]$_.code } | Where-Object { $_ -match '^ECW_EC_' } | Sort-Object -Unique)) {
                    foreach ($colCode in (Get-LandResultColumnCodes -Table $tbP -Output $c)) {
                        $cid = $S.Cols[$S.ShortTable[$tbl]][$colCode]
                        if (-not $cid) { Log "  ! немає колонки $tbl/$colCode"; continue }
                        $want += [pscustomobject]@{ ColumnDefId = [int]$cid; OutputCode = $c; IsActive = $true; Label = "$name/$tbl/$colCode" }
                    }
                }
                $sb = Set-LandMethodologyBindings -MethodologyId $m -Wanted $want
                Log ("    прив'язки до місячних колонок: створено {0}, змінено {1}, без змін {2}, помилок {3}" -f $sb.Created, $sb.Updated, $sb.Same, $sb.Failed)
                foreach ($e in @($sb.Errors | Select-Object -First 10)) { Log "    ! $e" }
            }
            continue
        }
        $vid = [int]$v.id
        $fx = Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json
        $codes = @($fx | ForEach-Object { [string]$_.code } | Where-Object { $_ -match '^ECW_EC_' } | Sort-Object -Unique)
        $o = 1
        foreach ($c in $codes) {
            $u = if ($c -match '_tons_') { $S.Units['t'] } else { $S.Units['g_per_s'] }
            $null = Api PUT "/api/v1/methodologies/$m/versions/$vid/outputs/$c" @{ ordinal = $o++; unitId = $u }
        }
        foreach ($f in @($fx | Where-Object { $_.code -notmatch '^ECW_EC_' -and $_.code -match '^ECW_(Category|RepairStatus|Location)' })) {
            $r = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/formulas/$($f.code)" -Body @{ argumentsCsv = $f.argumentsCsv; expression = $f.expression; outputUnitId = $null; resultType = 'Text' }
            if ($r.Status -ne 200) { Log "  ! формула $($f.code): HTTP $($r.Status)" }
        }
        $k = 0
        foreach ($mj in @($rules[$name])) {
            $k++
            $r = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/rules/R_$($name -replace '^ECW_','')_$('{0:00}' -f $k)" -Body @{ isActive = $true; matchJson = $mj; priority = $k * 10 }
            if ($r.Status -ne 200) { Log "  ! рул ${name}: HTTP $($r.Status) $(Get-EcrErrorCode $r)" }
        }
        $bn = 0
        # LAND-YEAR L4: після -Stage YearMonths вихід $c прив'язується до 12 місячних колонок <вихід>_Mmm
        $tbM = @($Mdl.sheets | ForEach-Object { $_.tables } | Where-Object { $_.code -eq $tbl }) | Select-Object -First 1
        foreach ($c in $codes) {
            foreach ($colCode in (Get-LandResultColumnCodes -Table $tbM -Output $c)) {
                $cid = $S.Cols[$S.ShortTable[$tbl]][$colCode]
                if (-not $cid) { Log "  ! немає колонки $tbl/$colCode"; continue }
                $r = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/bindings/$cid/$c" -Body @{ isActive = $true; matchJson = '{}' }
                if ($r.Status -eq 200) { $bn++ } else { Log "  ! прив'язка ${name}/${colCode}/${c}: HTTP $($r.Status) $(Get-EcrErrorCode $r)" }
            }
        }
        if ($CAT.ContainsKey($name)) {
            $r = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/category-rule" -Body @{ expression = $CAT[$name] }
            if ($r.Status -ne 200) { Log "  ! category-rule ${name}: HTTP $($r.Status) $(Get-EcrErrorCode $r)" }
        }
        $te = $Tests[$name]
        $pubStatus = 'no test'
        if ($te) {
            $args_ = @()
            foreach ($a in $te.inp.Keys) {
                $val = $te.inp[$a]
                if ($val -is [hashtable] -and $val.reg) { $val = @{ entryId = (RegEntryId $val.reg $val.name) } }
                $args_ += (Arg $a $val)
            }
            $inputJson = @{ documentId = $docId; periodKey = @{ value = ($Year * 100 + 6) }; arguments = $args_ } | ConvertTo-Json -Depth 8 -Compress
            $expJson = $te.exp | ConvertTo-Json -Compress
            $tr = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/tests/GOLD_$($te.case)" -Body @{ inputJson = $inputJson; expectedJson = $expJson; tolerance = $te.tol }
            $pubStatus = "test HTTP $($tr.Status) $(Get-EcrErrorCode $tr)"
        }
        LoginAs 'land-reviewer'
        $p = Invoke-Ecr -Method POST -Path "/api/v1/methodologies/$m/versions/$vid/publish" -Body @{ changeReason = 'Land UI base: AF import (original) + golden set'; effectiveFrom = '2024-01-01' }
        $tx = [string]$p.Text
        $res = 'OK'
        if ($p.Status -ne 200 -and $p.Status -ne 204) { $res = $tx.Substring(0, [Math]::Min(1200, $tx.Length)) }
        Log ("  {0}: рулів {1}, прив'язок {2}/{3}, {4}, публікація HTTP {5} {6}" -f $name, $k, $bn, $codes.Count, $pubStatus, $p.Status, $res)
        LoginAs $BuildUser
        if ($p.Status -ne 200 -and $p.Status -ne 204) {
            # неопублікована методологія з активною прив'язкою валить усі перерахунки документа: вимикаємо прив'язки
            foreach ($c in $codes) {
                foreach ($colCode in (Get-LandResultColumnCodes -Table $tbM -Output $c)) {
                    $cid = $S.Cols[$S.ShortTable[$tbl]][$colCode]
                    if ($cid) { $null = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/bindings/$cid/$c" -Body @{ isActive = $false; matchJson = '{}' } }
                }
            }
            Log "    прив'язки $name вимкнено (методологія лишилась чернеткою)"
        }
    }
    Bind-ResultColumns $mid
    if ($script:YearMonthsPlan) { Bind-CarryOverMonthBindings ([int]$S.VersionId) }
}

# B5 (AU L8 17.11): прив'язки, які клон успадкував від місячної версії, але яких немає в моделі/списку збирача (методології,
# додані на live пізніше: ECW_C07_07_01, ECW_C07_16). Читання - SQL (лише SELECT), запис - API (ідемпотентно, лише різниця).
function Bind-CarryOverMonthBindings([int]$vid) {
    $null = Assert-LocalSqlConnection $effectiveSqlConnection
    $cn = New-Object System.Data.SqlClient.SqlConnection($effectiveSqlConnection)
    $cn.Open()
    try {
        $dt = Sql-Query $cn @"
SELECT b.MethodologyId, b.OutputCode, t.Code AS TableCode, c.Code AS BaseCode, m.Id AS MonthColumnId, m.Code AS MonthCode, m.MonthNumber
FROM cfg.CalculationBinding b
JOIN cfg.ColumnDef c ON c.Id = b.ColumnDefId
JOIN cfg.TableDef t ON t.Id = c.TableDefId
JOIN cfg.SheetDef sd ON sd.Id = t.SheetDefId
LEFT JOIN cfg.ColumnDef m ON m.TableDefId = t.Id AND m.IsDeleted = 0 AND m.IsMonthColumn = 1
    AND m.MonthNumber BETWEEN 1 AND 12 AND m.Code LIKE c.Code + '[_]M[01][0-9]'
WHERE sd.TemplateVersionId = @vid AND t.IsDeleted = 0 AND b.IsActive = 1 AND c.IsDeleted = 1
"@ @{ vid = $vid }
    } finally { $cn.Close() }
    $co = Get-LandCarryOverMonthBindings -BindingRows @($dt.Rows)
    $cr = 0; $up = 0; $sm = 0; $fl = 0
    foreach ($m in @($co.Wanted.Keys | Sort-Object)) {
        $sb = Set-LandMethodologyBindings -MethodologyId $m -Wanted $co.Wanted[$m]
        $cr += $sb.Created; $up += $sb.Updated; $sm += $sb.Same; $fl += $sb.Failed
        foreach ($e in @($sb.Errors | Select-Object -First 10)) { Log "    ! $e" }
    }
    Log ("  успадковані прив'язки -> місячні колонки (версія {0}, методологій {1}): створено {2}, змінено {3}, без змін {4}, помилок {5}; неповні місяці {6}; без місячних колонок {7}" -f $vid, $co.Wanted.Count, $cr, $up, $sm, $fl, @($co.Incomplete).Count, @($co.NoMonths).Count)
    foreach ($x in @($co.Incomplete | Select-Object -First 10)) { Log "    ! неповні місяці: $x" }
    foreach ($x in @($co.NoMonths | Select-Object -First 5)) { Log "    (без місячних колонок) $x" }
}

# LP-08: прив'язка виходів методологій C08/C09/C11/C12 (імпортує окремий процес: tools/Ecr.MethodologyImport + POST /methodologies/import)
# до колонок результатів ECW_EC_* таблиць аркушів 6, 9-11 (колонки створює Structure зі land-template.model.json, tb.calc).
# Методології, яких на сервері немає, пропускаються; виходу, якого немає у версії методології, ні. Прив'язка активна лише
# якщо остання версія опублікована: активна прив'язка до чернетки валить перерахунки документа (див. цикл вище).
function Bind-ResultColumns($mid) {
    $bound = 0; $off = 0; $noMeth = @{}; $noOut = 0; $noCol = 0; $same = 0
    $vinfo = @{}
    foreach ($sh in @($Mdl.sheets)) {
        if ($sh.calc) { continue }   # аркуші 3-5 ведуть цикл Stage-Methodologies вище
        foreach ($tb in @($sh.tables)) {
            if (-not $tb.calc) { continue }
            foreach ($name in @($tb.calc.methodologies)) {
                $m = $mid[[string]$name]
                if (-not $m) { $noMeth[[string]$name] = $true; continue }
                if (-not $vinfo.ContainsKey($name)) {
                    $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
                    $v = $vers | Sort-Object id -Descending | Select-Object -First 1
                    $codes = @{}
                    foreach ($f in @(Items (Api GET "/api/v1/methodologies/$m/versions/$([int]$v.id)/formulas").Json)) { $codes[[string]$f.code] = $true }
                    # ✎ P-1124-2: версія на ECR Script формул не має — виходи беруться з матеріалізованого складу (outputs) версії.
                    foreach ($f in @(Items (Api GET "/api/v1/methodologies/$m/versions/$([int]$v.id)/outputs").Json)) { $codes[[string]$f.code] = $true }
                    # B5: наявні прив'язки - одним GET; PUT лише відсутніх/змінених (8 тис. місячних прив'язок YearMonths, повтор - 0 PUT)
                    $have = @{}
                    foreach ($b in @(Items (Api GET "/api/v1/methodologies/$m/bindings").Json)) { $have["$([int]$b.columnDefId)|$([string]$b.outputCode)"] = $b }
                    $vinfo[$name] = @{ active = ([string]$v.status -eq 'Published'); codes = $codes; have = $have }
                }
                $vi = $vinfo[$name]
                foreach ($o in @($tb.calc.outputs)) {
                    if (-not $vi.codes.ContainsKey([string]$o)) { $noOut++; continue }   # вихід належить іншій методології таблиці
                    # LAND-YEAR L4: після -Stage YearMonths вихід прив'язується до 12 місячних колонок <вихід>_Mmm
                    foreach ($colCode in (Get-LandResultColumnCodes -Table $tb -Output ([string]$o))) {
                        $cid = $S.Cols[$S.ShortTable[[string]$tb.code]][$colCode]
                        if (-not $cid) { $noCol++; Log "  ! немає колонки $($tb.code)/$colCode"; continue }
                        $hb = $vi.have["$([int]$cid)|$o"]
                        if ($null -ne $hb -and [bool]$hb.isActive -eq [bool]$vi.active -and [string]$hb.matchJson -eq '{}') { $same++; continue }
                        $r = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/bindings/$cid/$o" -Body @{ isActive = [bool]$vi.active; matchJson = '{}' }
                        if ($r.Status -eq 200) { if ($vi.active) { $bound++ } else { $off++ } }
                        else { Log "  ! прив'язка $name/$($tb.code)/${colCode}/${o}: HTTP $($r.Status) $(Get-EcrErrorCode $r)" }
                    }
                }
            }
        }
    }
    Log ("  колонки результатів (LP-08): прив'язок записано {0} активних, {1} вимкнених (чернетки), без змін {5}; методологій на сервері немає: {2}; виходів без формули: {3}; без колонки: {4}" -f $bound, $off, $noMeth.Count, $noOut, $noCol, $same)
}

# ==================== LandParity (LP-07: правила категорії C11/C12, склад речовин, аргументи тест-кейсу) ====================
# Лише явно: -Stage LandParity (в 'All' не входить). Для чернеток методологій, що вже є на стенді (імпорт AF-пакета
# tools/Ecr.MethodologyImport) і мають правило у docs/.../af-land-category-rules.json:
#   1. PUT .../category-rule  (вираз із файлу);
#   2. склад речовин версії = суфікси `_(\d{3,4})$` категорій її констант (форма B) або, коли суфіксів немає (форма A),
#      об'єднання кодів land-substance-applicability.json; зіставляються із записами LAND_AIR_SUBSTANCE
#      (код запису E<код>; довідник заводить Import-LandAirSubstances.ps1);
#   3. тест-кейс PARITY_1: додаються аргументи, які читає правило (@Land_NAE, @Land_TypeFuelOrStream, @Land_Streams,
#      @Land_InvNumEqp ...); наявні аргументи, очікуване й допуск не змінюються. Кандидати NAE пробуються по черзі
#      до першого зеленого simulate.
function Stage-LandParity {
    Log '== LandParity =='
    . (Join-Path $here 'LandParityRuleArgs.Lib.ps1')
    . (Join-Path $here 'LandSubstanceApplicability.Lib.ps1')
    LoginAs $BuildUser
    $rulesFile = Join-Path $repo 'docs\delivery\reference-data\land-template\af-land-category-rules.json'
    $rules = @((Get-Content -LiteralPath $rulesFile -Raw -Encoding UTF8 | ConvertFrom-Json).rules)
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }

    $air = @{}
    $airReg = 'LAND_AIR_SUBSTANCE'
    $today = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
    $airResp = Invoke-Ecr -Method GET -Path "/api/v1/registries/$airReg/entries?asOf=$today"
    if ($airResp.Status -eq 200) {
        foreach ($e in @($airResp.Json)) { $air[[string]$e.code] = [int64]$e.id }
    }
    else { Log "  ! довідника $airReg немає (спершу Import-LandAirSubstances.ps1): склад речовин не задається" }

    $done = 0
    foreach ($r in $rules) {
        $name = [string]$r.methodology
        $expr = [string]$r.expression
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $name) { continue }
        $m = $mid[$name]
        if (-not $m) { continue }
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if ([string]$v.status -eq 'Published') { Log "  $name вже опублікована"; continue }
        $vid = [int]$v.id

        # 1. правило категорії
        $g = Invoke-Ecr -Method GET -Path "/api/v1/methodologies/$m/versions/$vid/category-rule"
        # ✎ 2026-10-13: обгортка застосовності (етап SubstanceApplicability) - те саме правило, не відхилення від файлу.
        if ($g.Status -eq 200 -and (Test-LandRuleMatchesBaseRule -Existing ([string]$g.Json.expression) -Base $expr)) {
            Log "  ${name}: правило категорії вже задане"
        }
        else {
            $p = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/category-rule" -Body @{ expression = $expr }
            if ($p.Status -ne 200) {
                Log "  ! ${name}: category-rule HTTP $($p.Status) $(Get-EcrErrorCode $p)"
                if (([string]$p.Text) -match 'categoryRuleUnknownArgument') {
                    # D1 (RC E): перевірка R16-4 звіряє @-аргументи з колонками ВСІХ прив'язок методології, і вимкнених теж.
                    Log "    ! прив'язки колонок результатів (LP-08) уже створено: -Stage Methodologies виконано після імпорту ${name}. Порядок: LandParity ДО повторного -Stage Methodologies (див. tools/land/README.md, «Порядок етапів»)."
                }
                continue
            }
            Log "  ${name}: правило категорії задано"
        }

        # 2. склад речовин з суфіксів категорій констант
        $consts = @((Api GET "/api/v1/methodologies/$m/versions/$vid/constants").Json)
        $cats = @($consts | ForEach-Object { [string]$_.category } | Where-Object { $_ } | Sort-Object -Unique)
        $suffixCodes = Get-LandSubstanceCodes -Categories $cats
        # ✎ 2026-10-13: склад речовин - суфікси категорій констант (форма B), а де їх немає (форма A: C11_10, C11_11_05,
        # константи за категорією без `_{код}`) або правило має `substancesFromApplicability` (ECW_C12_03) - об'єднання
        # кодів land-substance-applicability.json цієї методології. Методології із суфіксами - без змін.
        $fromApplicability = $r.PSObject.Properties['substancesFromApplicability']
        $saFile = Join-Path $repo 'docs\delivery\reference-data\land-template\land-substance-applicability.json'
        $saDoc = Get-Content -LiteralPath $saFile -Raw -Encoding UTF8 | ConvertFrom-Json
        $saEntry = $saDoc.methodologies.PSObject.Properties[$name]
        # ✎ 2026-10-14 (правило 2а): категорії змішані (суфікси речовин + потоки FG/LPG без суфікса, C11_01/C11_02) -
        # склад = суфікси ∪ словник, але лише коли для методології є обгортка SUBSTANCE_APPLICABLE (substanceApplicability
        # у моделі): без неї розширений склад дав би ECR_ONLY по чужих речовинах рядка.
        $saWrapper = ($null -ne $Mdl.substanceApplicability) -and ($null -ne $Mdl.substanceApplicability.methodologies.PSObject.Properties[$name])
        $mixed = $saWrapper -and (Test-LandMixedFuelStreamCategories -Categories $cats)
        $resolved = Resolve-LandMethodologySubstanceCodes -SuffixCodes $suffixCodes `
            -ApplicabilityCodes $(if ($null -ne $saEntry) { $saEntry.Value.codes } else { $null }) `
            -FromApplicability ($null -ne $fromApplicability -and [bool]$fromApplicability.Value) `
            -MixedFuelStreamCategories $mixed
        $codes = @($resolved.Codes)
        if ($resolved.Source -eq 'SuffixUnionApplicability') {
            Log "  ${name}: категорії змішані (суфікси речовин + потоки FG/LPG) - склад = суфікси ∪ словник застосовності ($($codes.Count) кодів, суфіксів $(@($suffixCodes).Count)); ОБОВ'ЯЗКОВО далі -Stage SubstanceApplicability у цій самій чернетці ДО публікації (інакше ECR_ONLY по чужих речовинах)"
        }
        if ($resolved.Source -eq 'ApplicabilityFallback') {
            Log "  ${name}: у категоріях констант немає суфікса речовини (форма A) - склад речовин зі словника застосовності ($($codes.Count) кодів)"
        }
        elseif ($resolved.Source -eq 'Applicability' -and $codes.Count -eq 0) {
            Log "  ! ${name}: у land-substance-applicability.json немає кодів - склад речовин не задається"
        }
        if ($codes.Count -gt 0 -and $air.Count -gt 0) {
            $ids = @(); $missing = @()
            foreach ($c in $codes) {
                if ($air.ContainsKey("E$c")) { $ids += $air["E$c"] } else { $missing += $c }
            }
            if ($missing.Count -gt 0) { Log "  ! ${name}: у довіднику $airReg немає кодів: $($missing -join ',')" }
            $cur = @((Api GET "/api/v1/methodologies/$m/versions/$vid/substances").Json.items | ForEach-Object { [int64]$_.substanceEntryId })
            $same = ($cur.Count -eq $ids.Count) -and (@($ids | Where-Object { $cur -notcontains $_ }).Count -eq 0)
            if ($ids.Count -gt 0 -and -not $same) {
                $null = Api PUT "/api/v1/methodologies/$m/versions/$vid/substances" @{ substanceEntryIds = @($ids) }
                Log "  ${name}: склад речовин = $($ids.Count) ($($codes -join ','))"
            }
        }

        # 3. аргументи тест-кейсу PARITY_1
        $tests = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/tests").Json)
        $t = $tests | Where-Object { [string]$_.code -eq 'PARITY_1' } | Select-Object -First 1
        if (-not $t) { Log "  ${name}: тест-кейсу PARITY_1 немає — аргументи не додано"; continue }
        $inp = [string]$t.inputJson | ConvertFrom-Json
        $cands = Get-LandNaeCandidates -Categories $cats
        if ($cands.Count -eq 0) { $cands = @('') }
        $green = $false
        foreach ($cand in $cands) {
            $needed = Get-LandRuleSampleArguments -Expression $expr -NaeCandidate $cand
            $merged = Merge-LandParityArguments -Existing @($inp.arguments) -Needed $needed
            if ($merged.Added.Count -eq 0 -and $green) { break }
            $newInput = [ordered]@{ documentId = $inp.documentId; periodKey = $inp.periodKey; arguments = @($merged.Arguments) }
            $body = @{ inputJson = ($newInput | ConvertTo-Json -Depth 8 -Compress); expectedJson = [string]$t.expectedJson; tolerance = [string]$t.tolerance }
            $pt = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/tests/PARITY_1" -Body $body
            if ($pt.Status -ne 200) { Log "  ! ${name}: PARITY_1 HTTP $($pt.Status) $(Get-EcrErrorCode $pt)"; break }
            $sim = Invoke-Ecr -Method POST -Path "/api/v1/methodologies/$m/simulate" -Body @{ methodologyVersionId = $vid; periodKey = ($Year * 100 + 6) }
            if ($sim.Status -eq 200 -and $sim.Json.isGreen) { $green = $true; break }
        }
        Log ("  {0}: PARITY_1 аргументи {1}; simulate {2}" -f $name, (($merged.Added) -join ','), $(if ($green) { 'зелений' } else { 'НЕ зелений (див. категорію/константи)' }))
        $done++
    }
    Log "  оброблено методологій: $done"
}

# ==================== MassFraction (LP-10: Land_MassFraction за речовиною проходу) ====================
# Лише явно: -Stage MassFraction (або разом із -Stage CompositionMass). Для методологій з моделі
# (argumentBridges.massFraction.methodologies: ECW_C11_11_04) в ЧЕРНЕТЦІ токен @Land_MassFraction у виразах формул
# замінюється фрагментом if(CURRENT_SUBSTANCE() = '415', @Land_MassFraction_0415, ...), а аргументи формули
# доповнюються Land_MassFraction_0<код> (колонки-мости на таблиці 9a_19 дає модель). Фрагмент вживає
# CURRENT_SUBSTANCE()/REGFIND/REGFIELD - ярус Extension (✎ D-426: у Legacy дозволені REG*/CURRENT_SUBSTANCE/SUBSTANCE_APPLICABLE; Strict лишається для CONVERT/Ln/ifs/SUBSTANCE і для методологій, чий склад задає Stage CompositionMass): чернетці з
# Legacy ставиться Strict (PUT .../modes; календар і трасування лишаються). Опубліковану версію не чіпаємо; нову
# версію чи публікацію етап не робить. Повторний запуск - 0 змін.
function Stage-MassFraction {
    Log '== MassFraction =='
    . (Join-Path $here 'LandHse400Composition.Lib.ps1')
    LoginAs $BuildUser
    $mf = $Mdl.argumentBridges.massFraction
    if ($null -eq $mf) { throw 'У моделі немає argumentBridges.massFraction: перегенеруйте модель (model-gen).' }
    $today = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
    $reg = Invoke-Ecr -Method GET -Path "/api/v1/registries/LAND_HSE400_SUBSTANCE/entries?asOf=$today"
    if ($reg.Status -ne 200 -or @($reg.Json).Count -eq 0) {
        Log '  ! довідника LAND_HSE400_SUBSTANCE немає або він порожній (спершу -Stage Registries чи Import-LandHse400Substance.ps1): нічого не змінено'
        return
    }
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }
    $changed = 0
    foreach ($p in $mf.methodologies.PSObject.Properties) {
        $name = $p.Name
        $m = $mid[$name]
        if (-not $m) { Log "  ${name}: методології на сервері немає - пропущено"; continue }
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if ([string]$v.status -eq 'Published') { Log "  ${name}: остання версія опублікована - не чіпаю"; continue }
        $vid = [int]$v.id
        $n = 0
        foreach ($f in @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json)) {
            $r = Convert-LandHse400CompositionMassFormula -Expression ([string]$f.expression) -ArgumentsCsv $f.argumentsCsv `
                -Fragment ([string]$p.Value.fragment) -StreamArguments @($p.Value.arguments) -ArgName ([string]$p.Value.token)
            if (-not $r.Changed) { continue }
            $body = @{ expression = $r.Expression; resultType = $f.resultType; outputUnitId = $f.outputUnitId; argumentsCsv = $r.ArgumentsCsv }
            if ($null -ne $f.scope) { $body.scope = $f.scope }
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/formulas/$($f.code)" -Body $body
            if ($put.Status -eq 200) { $n++ } else { Log "  ! ${name}/$($f.code): HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
        }
        if ($n -gt 0 -and [string]$v.numericMode -ne 'Strict') {
            $md = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/modes" -Body @{
                numericMode = 'Strict'; calendarMode = [string]$v.calendarMode; traceLevel = [string]$v.traceLevel }
            if ($md.Status -eq 200) { Log "  ${name}: версія $vid -> Strict" } else { Log "  ! ${name}: modes HTTP $($md.Status) $(Get-EcrErrorCode $md)" }
        }
        $changed += $n
        Log "  ${name}: формул із фрагментом Land_MassFraction - $n"
    }
    Log "  змінено формул: $changed"
}

# ==================== CompositionMass (LP-10: склад газу HSE400 по речовині) ====================
# Лише явно: -Stage CompositionMass. Для методологій з моделі (argumentBridges.hse400.compositionMass.methodologies)
# в ЧЕРНЕТКАХ (опубліковану версію не чіпаємо) токен @CompositionMass у виразах формул замінюється фрагментом, а
# аргументи формули доповнюються аргументом потоку. Повторний запуск - 0 змін. Нову версію чи публікацію етап
# не робить: це окреме рішення власника методології.
function Stage-CompositionMass {
    Log '== CompositionMass =='
    . (Join-Path $here 'LandHse400Composition.Lib.ps1')
    . (Join-Path $here 'LandArgumentSuffix.Lib.ps1')
    $stringBridge = @(Get-LandStringBridgeSuffixMethodologies -Model $Mdl)
    LoginAs $BuildUser
    $cm = $Mdl.argumentBridges.hse400.compositionMass
    if ($null -eq $cm) { throw 'У моделі немає argumentBridges.hse400.compositionMass: перегенеруйте модель (model-gen).' }
    $today = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
    $reg = Invoke-Ecr -Method GET -Path "/api/v1/registries/$($cm.substanceRegistry)/entries?asOf=$today"
    if ($reg.Status -ne 200 -or @($reg.Json).Count -eq 0) {
        Log "  ! довідника $($cm.substanceRegistry) немає або він порожній (спершу -Stage Registries чи Import-LandHse400Substance.ps1): нічого не змінено"
        return
    }
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }
    $changed = 0
    foreach ($p in $cm.methodologies.PSObject.Properties) {
        $name = $p.Name
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $name) { continue }
        $m = $mid[$name]
        if (-not $m) { Log "  ${name}: методології на сервері немає - пропущено"; continue }
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if ([string]$v.status -eq 'Published') { Log "  ${name}: остання версія опублікована - не чіпаю"; continue }
        $vid = [int]$v.id
        $n = 0
        $hasFragment = $false
        $fs = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json)
        foreach ($f in $fs) {
            if ([string]$f.expression -match 'CURRENT_SUBSTANCE\s*\(') { $hasFragment = $true }
            $r = Convert-LandHse400CompositionMassFormula -Expression ([string]$f.expression) -ArgumentsCsv $f.argumentsCsv `
                -Fragment ([string]$p.Value.fragment) -StreamArguments @($p.Value.arguments)
            if (-not $r.Changed) { continue }
            $body = @{ expression = $r.Expression; resultType = $f.resultType; outputUnitId = $f.outputUnitId; argumentsCsv = $r.ArgumentsCsv }
            if ($null -ne $f.scope) { $body.scope = $f.scope }
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/formulas/$($f.code)" -Body $body
            if ($put.Status -eq 200) { $n++; $hasFragment = $true } else { Log "  ! ${name}/$($f.code): HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
        }
        $changed += $n
        Log "  ${name}: формул із фрагментом складу - $n"

        # Фрагмент вживає CURRENT_SUBSTANCE() і REGFIND/REGFIELD - функції ярусу Extension (✎ D-426: у Legacy вони вже дозволені; Strict лишається для CONVERT/Ln/ifs/SUBSTANCE і для методологій, чий склад задає Stage CompositionMass; методології з мостом над String OperatingTime - C11_01/02 - режим лишають)
        # (історично RC31: ECR-CALC-0433 у Legacy для C11_01/02/10, C12_01). Тому чернетка з фрагментом переводиться в Strict
        # (PUT .../versions/{vid}/modes; календарний режим і журнал лишаються як є). Strict - явне рішення з нової дати
        # дії, не заднім числом: перша версія методології (як тут) переходу не має. ⚠ Strict міняє арифметику версії:
        # double(NCalc 1.3.8) -> decimal, ділення на нуль -> #DIV/0 замість +∞, округлення Round -> AwayFromZero.
        # -KeepNumericMode лишає режим як є (тоді публікація дасть 0433 для версій із фрагментом).
        if ($hasFragment -and (Test-LandCompositionMassKeepsNumericMode -Methodology $name -StringBridgeMethodologies $stringBridge)) {
            Log "  ${name}: суфіксний міст над String OperatingTime - режим $($v.numericMode) лишаю (Strict дав би Text x Number = #VALUE)"
        } elseif ($hasFragment -and -not $KeepNumericMode) {
            if ([string]$v.numericMode -eq 'Strict') {
                Log "  ${name}: версія $vid уже Strict"
            } else {
                $mb = @{ numericMode = 'Strict'; calendarMode = [string]$v.calendarMode; traceLevel = [string]$v.traceLevel }
                $mr = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/modes" -Body $mb
                if ($mr.Status -eq 200) { Log "  ${name}: версія $vid -> NumericMode=Strict (було $($v.numericMode))" }
                else { Log "  ! ${name}: режим Strict не задано: HTTP $($mr.Status) $(Get-EcrErrorCode $mr)" }
            }
        }
    }
    Log "  змінено формул: $changed"
}

# ==================== SubstanceApplicability (рішення людини 13.10: застосовність речовин на рядок) ====================
# Лише явно: -Stage SubstanceApplicability. Для методологій з моделі (substanceApplicability.methodologies) в ЧЕРНЕТКАХ
# наявне правило категорії обгортається SUBSTANCE_APPLICABLE(<довідник>, <методологія>, <вид>, <значення селектора>):
# речовина, якої немає в списку кодів рядка старого C#, для рядка пропускається (див. 02b). Правила, якого ще немає,
# етап не вигадує (спершу -Stage LandParity). Опубліковану версію не чіпаємо. Повтор - 0 змін.
function Stage-SubstanceApplicability {
    Log '== SubstanceApplicability =='
    . (Join-Path $here 'LandSubstanceApplicability.Lib.ps1')
    . (Join-Path $here 'LandParityRuleArgs.Lib.ps1')
    LoginAs $BuildUser
    $sa = $Mdl.substanceApplicability
    if ($null -eq $sa) { throw 'У моделі немає substanceApplicability: перегенеруйте модель (model-gen).' }
    $today = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
    $reg = Invoke-Ecr -Method GET -Path "/api/v1/registries/$($sa.registry)/entries?asOf=$today"
    if ($reg.Status -ne 200 -or @($reg.Json).Count -eq 0) {
        Log "  ! довідника $($sa.registry) немає або він порожній (спершу -Stage Registries): нічого не змінено"
        return
    }
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }
    $changed = 0
    foreach ($p in $sa.methodologies.PSObject.Properties) {
        $name = $p.Name
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $name) { continue }
        $m = $mid[$name]
        if (-not $m) { Log "  ${name}: методології на сервері немає - пропущено"; continue }
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if ([string]$v.status -eq 'Published') { Log "  ${name}: остання версія опублікована - не чіпаю"; continue }
        $vid = [int]$v.id
        if ([string]$v.level -eq 'Legacy') { Log "  ! ${name}: версія $vid рівня Legacy - SUBSTANCE_APPLICABLE не опублікується (ECR-CALC-0433)" }
        $g = Invoke-Ecr -Method GET -Path "/api/v1/methodologies/$m/versions/$vid/category-rule"
        $current = if ($g.Status -eq 200) { [string]$g.Json.expression } else { '' }
        if ([string]::IsNullOrWhiteSpace($current)) { Log "  ${name}: правила категорії ще немає - спершу -Stage LandParity"; continue }
        if (Test-LandSubstanceApplicabilityRule -Rule $current) { Log "  ${name}: обгортка вже є" }
        else {
            $wrapped = New-LandSubstanceApplicabilityRule -Inner $current -Registry ([string]$sa.registry) `
                -Methodology $name -Kind ([string]$p.Value.kind) -ValueExpression ([string]$p.Value.valueExpression)
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/category-rule" -Body @{ expression = $wrapped }
            if ($put.Status -eq 200) { $changed++; Log "  ${name}: правило категорії обгорнуто ($($p.Value.kind), записів $($p.Value.rows))" }
            else { Log "  ! ${name}: category-rule HTTP $($put.Status) $(Get-EcrErrorCode $put)"; continue }
        }

        # D-7: обгортка читає @-аргумент селектора (напр. @Land_TypeFuelOrStream), якого правило без обгортки може не
        # читати, - без нього в PARITY_1 simulate дає 422 ECR-CALC-0422 і публікація блокується. Повтор - 0 змін.
        $regModel = @($Mdl.registries) | Where-Object { $_.code -eq [string]$sa.registry } | Select-Object -First 1
        $needed = Get-LandSubstanceApplicabilitySampleArguments -Methodology $name -Kind ([string]$p.Value.kind) `
            -ValueExpression ([string]$p.Value.valueExpression) -Entries @($regModel.entries)
        if ($needed.Count -eq 0) { continue }
        $tests = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/tests").Json)
        $t = $tests | Where-Object { [string]$_.code -eq 'PARITY_1' } | Select-Object -First 1
        if (-not $t) { Log "  ${name}: тест-кейсу PARITY_1 немає - аргументи обгортки не додано"; continue }
        $inp = [string]$t.inputJson | ConvertFrom-Json
        $merged = Merge-LandParityArguments -Existing @($inp.arguments) -Needed $needed
        if ($merged.Added.Count -eq 0) { continue }
        $newInput = [ordered]@{ documentId = $inp.documentId; periodKey = $inp.periodKey; arguments = @($merged.Arguments) }
        $body = @{ inputJson = ($newInput | ConvertTo-Json -Depth 8 -Compress); expectedJson = [string]$t.expectedJson; tolerance = [string]$t.tolerance }
        $pt = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/tests/PARITY_1" -Body $body
        if ($pt.Status -eq 200) { $changed++; Log "  ${name}: PARITY_1 + аргументи обгортки: $($merged.Added -join ',')" }
        else { Log "  ! ${name}: PARITY_1 HTTP $($pt.Status) $(Get-EcrErrorCode $pt)" }
    }
    Log "  змінено правил: $changed"
}

# ==================== OptionalArguments (D-397: маркер `?` необов'язкових аргументів, клас O з D-8) ====================
# Лише явно: -Stage OptionalArguments. Для методологій з моделі (argumentBridges.optionalArguments.methodologies:
# ECW_C11_10, ECW_C11_11_03, ECW_C11_16) в ЧЕРНЕТЦІ елементи `;`-списку аргументів формул, чиє ім'я є в переліку,
# отримують кінцевий `?` (LandOptionalArguments.Lib.ps1). Аргумент, якого старий код не передає для частини таблиць:
# колонки-моста немає й не буде (NULL-міст не будується), ECR-CALC-0438 її не вимагає, відсутня комірка = null.
# Опубліковану версію не чіпаємо; нову версію чи публікацію етап не робить. Повторний запуск - 0 змін.
# ==================== RowFilter (D-425: «лише Running» для Land) ====================
# Ставить на контейнер методології прапорець фільтра активності рядків (PUT /methodologies/{id}/row-activity-filter,
# право Calculation.Publish -> акаунт land-reviewer) за переліком land-row-filter.json: runningOnly - прапорець
# LAND_GENERIC_EQUIPSTATUS:Running; exempt - прапорець знімається (колонки статусу немає / бібліотека). Не нова версія:
# прапорець - властивість контейнера, повтор - 0 змін. Перелік звіряє сторож LandRowActivityFilterDeclaredTests.
# ⚠ Змінює числа опублікованих версій без нової версії: після етапу потрібен перерахунок документів.
function Stage-RowFilter {
    Log '== RowFilter =='
    $file = Join-Path $here 'land-row-filter.json'
    if (-not (Test-Path -LiteralPath $file)) { throw "Немає $file" }
    $cfg = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    $running = @($cfg.runningOnly | ForEach-Object { [string]$_ })
    $exempt = @($cfg.exempt.PSObject.Properties | ForEach-Object { [string]$_.Name })
    if ($running.Count -eq 0) { throw "У $file порожній runningOnly." }
    LoginAs 'land-reviewer'
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }
    $set = 0; $cleared = 0; $skipped = 0; $failed = 0
    $plan = New-Object System.Collections.ArrayList
    foreach ($c in $running) { [void]$plan.Add(@{ Code = $c; Value = [string]$cfg.filter }) }
    foreach ($c in $exempt) { [void]$plan.Add(@{ Code = $c; Value = $null }) }
    foreach ($item in $plan) {
        $code = [string]$item.Code; $value = $item.Value
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $code) { continue }
        $id = $mid[$code]
        if (-not $id) { Log "  ${code}: методології на сервері немає (або нема опублікованої версії) - пропущено"; $skipped++; continue }
        $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$id/row-activity-filter" -Body @{ filter = $value }
        if ($put.Status -eq 200) { if ($null -eq $value) { $cleared++ } else { $set++ } }
        else { Log "  ! ${code}: HTTP $($put.Status) $(Get-EcrErrorCode $put)"; $failed++ }
    }
    Log "  прапорець поставлено: $set; знято (exempt): $cleared; пропущено: $skipped; помилок: $failed"
}

# B26 (P-0118-25, D-425): статус рядків T7b_00 у НАЯВНИХ документах проєкту. Колонка Land_Status нова, тож у старих
# документах порожня, і фільтр «лише Running» (ECW_C09_02_01 у runningOnly) виключив би й рядки речовин. Пише Running у
# statusPresets.rows лише там, де статусу ще немає (поставлене людиною не чіпає; S3_9 не пише ніколи). Повтор - 0 записів.
# Лише явно (-Stage T7bStatus), ПІСЛЯ Template (колонка в документах) і ДО RowFilter (інакше між етапами перерахунок
# тихо виключить рядки речовин); -DryRun - лише лічильники. Порядок вікна - runbook п. 8.9.1.
# ⚠ Документ, створений ПІСЛЯ прогону, отримує статус лише повторним прогоном цього етапу (шаблон пресетів рядків не має).
function Stage-T7bStatus {
    Log '== T7bStatus (B26: статус рядків T7b_00 для фільтра D-425) =='
    $t7b = $null; $t7bSheet = $null
    foreach ($sh in @($Mdl.sheets)) { foreach ($tb in @($sh.tables)) { if ([string]$tb.code -eq 'T7b_00') { $t7b = $tb; $t7bSheet = [string]$sh.code } } }
    if ($null -eq $t7b -or -not $t7b.PSObject.Properties['statusPresets']) { throw 'У моделі T7b_00 без statusPresets (перегенеруйте модель, B26).' }
    $presets = $t7b.statusPresets
    LoginAs $BuildUser
    $entryId = [string](RegEntryId ([string]$presets.registry) ('code:' + [string]$presets.entry))
    $pr = Items (Api GET '/api/v1/projects').Json | Where-Object { $_.code -eq $ProjectCode } | Select-Object -First 1
    if (-not $pr) { throw "Немає проєкту $ProjectCode." }
    $tot = [ordered]@{ Docs = 0; Instances = 0; Write = 0; Written = 0; Kept = 0; Missing = 0; EmptyRows = 0; EmptyWithValue = 0 }
    foreach ($d in @(Items (Api GET "/api/v1/documents?projectId=$([int]$pr.id)&limit=100").Json)) {
        $docId = [int]$d.id; $tot.Docs++
        foreach ($mo in 1..12) {
            $pk = $Year * 100 + $mo
            $tis = TableInstances $docId $pk
            $tkey = "$t7bSheet/T7b_00"
            if (-not $tis.ContainsKey($tkey)) { continue }
            $tot.Instances++
            $g = (Api GET "/api/v1/documents/$docId/tables/$($tis[$tkey])?periodKey=$pk").Json
            $plan = Get-LandStatusPresetPlan -Presets $presets -Rows @($g.rows) -EntryId $entryId
            foreach ($k in 'Write', 'Kept', 'Missing', 'EmptyRows', 'EmptyWithValue') { $tot[$k] += [int]$plan.$k }
            if ($plan.EmptyWithValue -gt 0) { Log "  ! документ $docId/$pk : у рядку без статусу (S3_9) хтось поставив статус - не чіпаю" }
            if ($DryRun -or $plan.Write -eq 0) { continue }
            $tot.Written += Patch-Rows $docId $pk $tis[$tkey] @($plan.Rows) "T7bStatus doc $docId/$pk"
        }
    }
    Log ("  документів {0}, екземплярів T7b_00 {1}; записати {2}, записано {3}; уже мали статус {4}; рядків немає {5}; рядків без статусу {6} (з поставленим людиною {7}){8}" -f
        $tot.Docs, $tot.Instances, $tot.Write, $tot.Written, $tot.Kept, $tot.Missing, $tot.EmptyRows, $tot.EmptyWithValue, $(if ($DryRun) { ' [DryRun: нічого не записано]' } else { '' }))
}

function Stage-OptionalArguments {
    Log '== OptionalArguments =='
    . (Join-Path $here 'LandOptionalArguments.Lib.ps1')
    LoginAs $BuildUser
    $plan = Get-LandOptionalArguments -Model $Mdl
    if ($plan.Count -eq 0) { throw 'У моделі немає argumentBridges.optionalArguments: перегенеруйте модель (model-gen).' }
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }
    $changed = 0
    foreach ($name in $plan.Keys) {
        $m = $mid[$name]
        if (-not $m) { Log "  ${name}: методології на сервері немає - пропущено"; continue }
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if ([string]$v.status -eq 'Published') { Log "  ${name}: остання версія опублікована - не чіпаю"; continue }
        $vid = [int]$v.id
        $n = 0
        $declared = @{}
        foreach ($f in @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json)) {
            $r = Convert-LandOptionalArgumentsCsv -ArgumentsCsv $f.argumentsCsv -Arguments @($plan[$name])
            foreach ($a in @($plan[$name])) { if ($r.Missing -notcontains $a) { $declared[$a] = $true } }
            if (-not $r.Changed) { continue }
            $body = @{ expression = $f.expression; resultType = $f.resultType; outputUnitId = $f.outputUnitId; argumentsCsv = $r.ArgumentsCsv }
            if ($null -ne $f.scope) { $body.scope = $f.scope }
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/formulas/$($f.code)" -Body $body
            if ($put.Status -eq 200) { $n++ } else { Log "  ! ${name}/$($f.code): HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
        }
        $changed += $n
        $absent = @($plan[$name] | Where-Object { -not $declared.ContainsKey($_) })
        if ($absent.Count -gt 0) { Log "  ! ${name}: аргументи з переліку не оголошено в жодній формулі версії $vid (перевірте модель/AF-пакет): $($absent -join ', ')" }
        Log "  ${name}: формул із маркером ? - $n"
    }
    Log "  змінено формул: $changed"
}

# ==================== ArgumentSuffix (K1: аргументи з суфіксом методології, клас K з D-8) ====================
# Лише явно: -Stage ArgumentSuffix. Для методологій з моделі (argumentBridges.argumentSuffixes.methodologies:
# ECW_C11_01, ECW_C11_02, ECW_C11_11_02) в ЧЕРНЕТЦІ токен аргументу у виразах і списках аргументів формул замінюється
# суфіксованим (LandArgumentSuffix.Lib.ps1): колонки-мости з такими кодами будує model-gen. PARITY_1 отримує
# суфіксований аргумент з тим самим значенням (без нього simulate дає #ARG). Правило категорії й константи не чіпаються
# (вони цих аргументів не читають). Опубліковану версію не чіпаємо; повтор - 0 змін.
function Stage-ArgumentSuffix {
    Log '== ArgumentSuffix =='
    . (Join-Path $here 'LandArgumentSuffix.Lib.ps1')
    LoginAs $BuildUser
    $plan = Get-LandArgumentSuffixes -Model $Mdl
    if ($plan.Count -eq 0) { throw 'У моделі немає argumentBridges.argumentSuffixes: перегенеруйте модель (model-gen).' }
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }
    $changed = 0
    foreach ($name in $plan.Keys) {
        $m = $mid[$name]
        if (-not $m) { Log "  ${name}: методології на сервері немає - пропущено"; continue }
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if ([string]$v.status -eq 'Published') { Log "  ${name}: остання версія опублікована - не чіпаю"; continue }
        $vid = [int]$v.id
        $n = 0
        $suffixes = @($plan[$name])
        foreach ($f in @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json)) {
            $r = Convert-LandArgumentSuffixFormula -Expression $f.expression -ArgumentsCsv $f.argumentsCsv -Suffixes $suffixes
            if (-not $r.Changed) { continue }
            $body = @{ expression = $r.Expression; resultType = $f.resultType; outputUnitId = $f.outputUnitId; argumentsCsv = $r.ArgumentsCsv }
            if ($null -ne $f.scope) { $body.scope = $f.scope }
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/formulas/$($f.code)" -Body $body
            if ($put.Status -eq 200) { $n++ } else { Log "  ! ${name}/$($f.code): HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
        }
        $changed += $n
        Log "  ${name}: формул із суфіксованим аргументом - $n"

        # PARITY_1: суфіксований аргумент зі значенням оригіналу (повтор - 0 змін).
        $tests = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/tests").Json)
        $t = $tests | Where-Object { [string]$_.code -eq 'PARITY_1' } | Select-Object -First 1
        if (-not $t) { Log "  ${name}: тест-кейсу PARITY_1 немає - суфіксовані аргументи не додано"; continue }
        $inp = [string]$t.inputJson | ConvertFrom-Json
        $merged = Add-LandArgumentSuffixTestArguments -Existing @($inp.arguments) -Suffixes $suffixes
        if ($merged.Missing.Count -gt 0) { Log "  ! ${name}: у PARITY_1 немає оригіналів аргументів: $($merged.Missing -join ', ')" }
        if ($merged.Added.Count -eq 0) { continue }
        $newInput = [ordered]@{ documentId = $inp.documentId; periodKey = $inp.periodKey; arguments = @($merged.Arguments) }
        $body = @{ inputJson = ($newInput | ConvertTo-Json -Depth 8 -Compress); expectedJson = [string]$t.expectedJson; tolerance = [string]$t.tolerance }
        $pt = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/tests/PARITY_1" -Body $body
        if ($pt.Status -eq 200) { $changed++; Log "  ${name}: PARITY_1 + суфіксовані аргументи: $($merged.Added -join ',')" }
        else { Log "  ! ${name}: PARITY_1 HTTP $($pt.Status) $(Get-EcrErrorCode $pt)" }
    }
    Log "  змінено: $changed"
}

# ==================== LookupCompare (LAND-5094 DIAG-A: порівняння Lookup-аргументу з текстом довідника) ====================
# Лише явно: -Stage LookupCompare. Колонка-Lookup і колонка-міст Formula над Lookup віддають у формулу НОМЕР запису
# довідника, тож `@Land_Measure_ReleaseColdVent = 'No - Нет'` ніколи не істинне (C12_03: 1 248 клітинок). У ЧЕРНЕТЦІ
# вираз переписується на `REGFIELD(@X, 'NAME') = 'No - Нет'` (LandLookupCompare.Lib.ps1; перелік аргументів - з моделі,
# літерал має бути ім'ям запису довідника цього аргументу). PARITY_1 отримує числове value (id запису) для аргументів,
# які читає REGFIELD. Опубліковану версію не чіпаємо; нову версію чи публікацію етап не робить; повтор - 0 змін;
# маркер `?` у списку аргументів не змінюється. -OnlyMethodology обмежує перелік методологій.
function Stage-LookupCompare {
    Log '== LookupCompare =='
    . (Join-Path $here 'LandLookupCompare.Lib.ps1')
    LoginAs $BuildUser
    Load-Registries
    $lcPlan = Get-LandLookupCompareArguments -Model $Mdl
    if ($lcPlan.Count -eq 0) { throw 'У моделі немає Lookup-колонок: перегенеруйте модель (model-gen).' }
    $resolve = { param($resReg, $resName) RegEntryId $resReg $resName }
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $changed = 0
    foreach ($lcMeth in $ms) {
        $lcCode = [string]$lcMeth.code
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $lcCode) { continue }
        $m = [int]$lcMeth.id
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if (-not $v) { continue }
        $vid = [int]$v.id
        $n = 0
        $replaced = New-Object System.Collections.Generic.HashSet[string]
        $formulas = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json)
        $hits = @($formulas | Where-Object { (Convert-LandLookupCompareExpression -Expression $_.expression -Plan $lcPlan).Changed })
        if ($hits.Count -eq 0) { continue }
        if ([string]$v.status -eq 'Published') { Log "  ${lcCode}: остання версія опублікована - не чіпаю (формул із порівнянням: $($hits.Count)); потрібна нова чернетка"; continue }
        foreach ($f in $hits) {
            $r = Convert-LandLookupCompareExpression -Expression $f.expression -Plan $lcPlan
            foreach ($c in $r.Replaced) { [void]$replaced.Add($c) }
            $body = @{ expression = $r.Expression; resultType = $f.resultType; outputUnitId = $f.outputUnitId; argumentsCsv = $f.argumentsCsv }
            if ($null -ne $f.scope) { $body.scope = $f.scope }
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/formulas/$($f.code)" -Body $body
            if ($put.Status -eq 200) { $n++ } else { Log "  ! ${lcCode}/$($f.code): HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
        }
        $changed += $n
        Log "  ${lcCode}: формул із REGFIELD(@X,'NAME') - $n"

        # PARITY_1: числове value (id запису) для аргументів, які тепер читає REGFIELD.
        $tests = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/tests").Json)
        $t = $tests | Where-Object { [string]$_.code -eq 'PARITY_1' } | Select-Object -First 1
        if (-not $t) { Log "  ${lcCode}: тест-кейсу PARITY_1 немає - value аргументів не виставлено"; continue }
        $inp = [string]$t.inputJson | ConvertFrom-Json
        $merged = Set-LandLookupCompareTestArguments -Existing @($inp.arguments) -Codes @($replaced) -Plan $lcPlan -Resolve $resolve
        if ($merged.Missing.Count -gt 0) { Log "  ! ${lcCode}: у PARITY_1 немає числового значення (id запису) для: $($merged.Missing -join ', ')" }
        if ($merged.Updated.Count -eq 0) { continue }
        $newInput = [ordered]@{ documentId = $inp.documentId; periodKey = $inp.periodKey; arguments = @($merged.Arguments) }
        $body = @{ inputJson = ($newInput | ConvertTo-Json -Depth 8 -Compress); expectedJson = [string]$t.expectedJson; tolerance = [string]$t.tolerance }
        $pt = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/tests/PARITY_1" -Body $body
        if ($pt.Status -eq 200) { $changed++; Log "  ${lcCode}: PARITY_1 value id запису: $($merged.Updated -join ',')" }
        else { Log "  ! ${lcCode}: PARITY_1 HTTP $($pt.Status) $(Get-EcrErrorCode $pt)" }
    }
    Log "  змінено: $changed"
}

# ==================== NaeType (D-423, C11_10: вибір type1/type2/type3 за NAE) ====================
# Лише явно: -Stage NaeType. У ЧЕРНЕТЦІ методологій з LandNaeType.Lib.ps1 (ECW_C11_10) вираз кожного типу обгортається
# `if(in(@Land_NAE, '<NAE типу>', ...), <вираз>, NULL)`: старий код рахує ЛИШЕ тип, обраний за NAE (ECW_C11_10.cs:180-184,
# :305-311), а в ECR усі три типи - виходи, тож у T9_02/T9_11 (лише NAE type1) type2/type3 давали ненульові константи.
# Аргумент `@Land_NAE` додається в список формули. Опубліковану версію не чіпаємо; нову версію чи публікацію етап не робить;
# повтор - 0 змін. Порядок: після ArgumentSuffix/LookupCompare, ПЕРЕД OptionalArguments.
# D-435 (C11_13): методологія з Get-LandNaeOutputGroups обгортається за КОДОМ виходу (EC перетин catTons; gsec без type;
# порожній перелік -> вираз NULL; обидва написання `(003)`), а не за регулярним виразом типу.
function Stage-NaeType {
    Log '== NaeType =='
    . (Join-Path $here 'LandNaeType.Lib.ps1')
    LoginAs $BuildUser
    $ntPlan = Get-LandNaeTypeGroups
    $ntOut = Get-LandNaeOutputGroups   # D-435 (C11_13): перелік NAE за кодом виходу (EC перетин type), NULL-вираз для порожнього
    $ntMeth = Items (Api GET '/api/v1/methodologies').Json
    $ntChanged = 0
    foreach ($ntItem in $ntMeth) {
        $ntCode = [string]$ntItem.code
        if (-not $ntPlan.Contains($ntCode) -and -not $ntOut.Contains($ntCode)) { continue }
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $ntCode) { continue }
        $ntId = [int]$ntItem.id
        $ntVers = Items (Api GET "/api/v1/methodologies/$ntId/versions").Json
        $ntLast = $ntVers | Sort-Object id -Descending | Select-Object -First 1
        if (-not $ntLast) { continue }
        if ([string]$ntLast.status -eq 'Published') { Log "  ${ntCode}: остання версія опублікована - не чіпаю"; continue }
        $ntVid = [int]$ntLast.id
        $ntN = 0
        foreach ($ntF in @(Items (Api GET "/api/v1/methodologies/$ntId/versions/$ntVid/formulas").Json)) {
            if ($ntOut.Contains($ntCode)) {
                if (-not $ntOut[$ntCode].Contains([string]$ntF.code)) { continue }
                $ntR = Convert-LandNaeOutputFormula -Expression ([string]$ntF.expression) -ArgumentsCsv $ntF.argumentsCsv -Naes @($ntOut[$ntCode][[string]$ntF.code])
            } else {
                $ntType = Get-LandNaeTypeOfFormula -FormulaCode ([string]$ntF.code)
                if ($null -eq $ntType -or -not $ntPlan[$ntCode].Contains($ntType)) { continue }
                $ntR = Convert-LandNaeTypeFormula -Expression ([string]$ntF.expression) -ArgumentsCsv $ntF.argumentsCsv -Naes @($ntPlan[$ntCode][$ntType])
            }
            if (-not $ntR.Changed) { continue }
            $ntBody = @{ expression = $ntR.Expression; resultType = $ntF.resultType; outputUnitId = $ntF.outputUnitId; argumentsCsv = $ntR.ArgumentsCsv }
            if ($null -ne $ntF.scope) { $ntBody.scope = $ntF.scope }
            $ntPut = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$ntId/versions/$ntVid/formulas/$($ntF.code)" -Body $ntBody
            if ($ntPut.Status -eq 200) { $ntN++ } else { Log "  ! ${ntCode}/$($ntF.code): HTTP $($ntPut.Status) $(Get-EcrErrorCode $ntPut)" }
        }
        $ntChanged += $ntN
        Log "  ${ntCode}: формул, обгорнутих за NAE - $ntN"
    }
    Log "  змінено формул: $ntChanged"
}

# ==================== BranchGate (AN-171/AN-172: одна гілка _typeN; склад речовин) ====================
# Лише явно: -Stage BranchGate. У ЧЕРНЕТЦІ методологій з LandBranchGate.Lib.ps1 (C11_01, C11_02, C11_11_02, C11_11_03,
# C11_11_04, C11_16, C12_01) вираз гілки обгортається `if(<умова гілки>, <вираз>, NULL)` за NAE / потоком / CURRENT_SUBSTANCE(): легасі
# пише одну гілку на (рядок, речовину, tons|gsec), а в ECR кожна гілка - вихід (подвійний облік або невдалі кроки, doc 96).
# Методологіям зі списку Get-LandBranchGateSubstances (C11_11_04, C11_12_03, C11_16, C11_17, C11_18) задається склад речовин
# з плоского polCodeList легасі (довідник LAND_AIR_SUBSTANCE, код E<код>). Опубліковану версію не чіпаємо; нову версію чи
# публікацію етап не робить; повтор - 0 змін. C11_01 (AN-165): легасі вибирає гілку через string.Contains по тексту NAE і
# потоку - умова складається з функції діалекту CONTAINS(текст, фрагмент) над @Land_NAE і @Land_TypeFuelOrStream.
function Stage-BranchGate {
    Log '== BranchGate =='
    . (Join-Path $here 'LandBranchGate.Lib.ps1')
    LoginAs $BuildUser
    $bgSubst = Get-LandBranchGateSubstances
    $bgNames = @(@(Get-LandBranchGateMethodologies) + @($bgSubst.Keys) | Sort-Object -Unique)
    $bgAir = @{}
    $bgToday = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
    $bgAirResp = Invoke-Ecr -Method GET -Path "/api/v1/registries/LAND_AIR_SUBSTANCE/entries?asOf=$bgToday"
    if ($bgAirResp.Status -eq 200) { foreach ($e in @($bgAirResp.Json)) { $bgAir[[string]$e.code] = [int64]$e.id } }
    else { Log "  ! довідника LAND_AIR_SUBSTANCE немає: склад речовин не задається" }
    $bgMid = @{}
    foreach ($m in @(Items (Api GET '/api/v1/methodologies').Json)) { $bgMid[[string]$m.code] = [int]$m.id }
    $bgChanged = 0
    foreach ($bgCode in $bgNames) {
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $bgCode) { continue }
        $bgId = $bgMid[$bgCode]
        if (-not $bgId) { Log "  ${bgCode}: методології на сервері немає - пропущено"; continue }
        $bgLast = @(Items (Api GET "/api/v1/methodologies/$bgId/versions").Json) | Sort-Object id -Descending | Select-Object -First 1
        if (-not $bgLast) { continue }
        if ([string]$bgLast.status -eq 'Published') {
            if (-not $BranchGateCreateDrafts) { Log "  ${bgCode}: остання версія опублікована - не чіпаю (спершу чернетка або -BranchGateCreateDrafts)"; continue }
            $bgNext = 'V' + ([int](([string]$bgLast.versionNumber).TrimStart('V', 'v')) + 1)
            $bgNew = Invoke-Ecr -Method POST -Path "/api/v1/methodologies/$bgId/versions" -Body @{ versionNumber = $bgNext; copyFromVersionId = [int]$bgLast.id; level = $bgLast.level }
            if ($bgNew.Status -ne 200) { Log "  ! ${bgCode}: чернетка $bgNext - HTTP $($bgNew.Status) $(Get-EcrErrorCode $bgNew)"; continue }
            Log "  ${bgCode}: чернетка $bgNext (id $($bgNew.Json.id)) з версії $($bgLast.id), дата дії при публікації - $(([datetime]$bgLast.effectiveFrom).AddDays(1).ToString('yyyy-MM-dd'))"
            $bgLast = $bgNew.Json
        }
        $bgVid = [int]$bgLast.id

        $bgChanged += Set-LandDraftGoldenTests -Code $bgCode -MethodologyId $bgId -VersionId $bgVid

        if ($bgSubst.Contains($bgCode) -and $bgAir.Count -gt 0) {
            $ids = @(); $missing = @()
            foreach ($c in $bgSubst[$bgCode]) { if ($bgAir.ContainsKey("E$c")) { $ids += $bgAir["E$c"] } else { $missing += $c } }
            if ($missing.Count -gt 0) { Log "  ! ${bgCode}: у довіднику LAND_AIR_SUBSTANCE немає кодів: $($missing -join ',') - склад не змінено" }
            else {
                $cur = @((Api GET "/api/v1/methodologies/$bgId/versions/$bgVid/substances").Json.items | ForEach-Object { [int64]$_.substanceEntryId })
                $same = ($cur.Count -eq $ids.Count) -and (@($ids | Where-Object { $cur -notcontains $_ }).Count -eq 0)
                if (-not $same) {
                    $null = Api PUT "/api/v1/methodologies/$bgId/versions/$bgVid/substances" @{ substanceEntryIds = @($ids) }
                    $bgChanged++
                    Log "  ${bgCode}: склад речовин = $($ids.Count) ($($bgSubst[$bgCode] -join ','))"
                }
            }
        }

        $selector = Get-LandBranchGateSelector -Methodology $bgCode
        if ($null -eq $selector) { continue }
        $n = 0
        foreach ($f in @(Items (Api GET "/api/v1/methodologies/$bgId/versions/$bgVid/formulas").Json)) {
            $gate = Get-LandBranchGateValues -Methodology $bgCode -FormulaCode ([string]$f.code)
            if ($null -eq $gate) { continue }
            $r = Convert-LandBranchGateFormula -Expression ([string]$f.expression) -ArgumentsCsv $f.argumentsCsv -Selector $selector -Values @($gate.Values) -Methodology $bgCode
            if (-not $r.Changed) { continue }
            $body = @{ expression = $r.Expression; resultType = $f.resultType; outputUnitId = $f.outputUnitId; argumentsCsv = $r.ArgumentsCsv }
            if ($null -ne $f.scope) { $body.scope = $f.scope }
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$bgId/versions/$bgVid/formulas/$($f.code)" -Body $body
            if ($put.Status -eq 200) { $n++ } else { Log "  ! ${bgCode}/$($f.code): HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
        }
        $bgChanged += $n
        Log "  ${bgCode}: формул з вибором гілки - $n"
    }
    Log "  змінено: $bgChanged"
}

# ==================== RequiredInputs (обов'язкові входи методологій Land; людина 10.11, координатор 11.11) ====================
# Лише явно: -Stage RequiredInputs. Реєструє в ЧЕРНЕТЦІ методологій з LandRequiredInputs.Lib.ps1 обов'язкові колонки
# (PUT .../required-inputs/{columnDefId}) з рівнем -RequiredInputSeverity (типово Warn; Block - після репетиції).
# Порівняння з уже зареєстрованим - за ШЛЯХОМ таблиця/колонка, а не за id: вимога зберігає id колонки тієї версії шаблону,
# з якою її заводили, а сервер перекладає його за шляхом. Тому після публікації нової версії шаблону повтор - 0 змін.
# Чернетку з назвою не V<n> (чужа робота, напр. «test») не чіпаємо. Нової чернетки без -RequiredInputsCreateDrafts не
# створюємо (тоді етап лише друкує, що лишилось); коли змін немає - не створюємо взагалі. Публікації етап не робить.
# Golden-тести ЧЕРНЕТКИ -> наявний документ/період (-GoldenTestDocumentId/-GoldenTestPeriodKey). Публікація відмовляє
# (ECR-CALC-0422 «Golden test … has no period»), коли тест успадкував вхід без документа/періоду (тести V1 зі спеки P1..P5).
# Без обох параметрів - нічого не робить. Повертає кількість змінених тестів; повтор - 0. Спільне для BranchGate і
# RequiredInputs (W15r 12.11: 22 чернетки RI зупинились на першій публікації). Потребує LandBranchGate.Lib.ps1.
function Set-LandDraftGoldenTests([string]$Code, [int]$MethodologyId, [int]$VersionId) {
    if ($GoldenTestDocumentId -le 0 -or $GoldenTestPeriodKey -le 0) { return 0 }
    $gtOv = Get-LandBranchGateTestOverrides
    $ov = if ($gtOv.ContainsKey($Code)) { $gtOv[$Code] } else { @{} }
    $n = 0
    foreach ($t in @(Items (Api GET "/api/v1/methodologies/$MethodologyId/versions/$VersionId/tests").Json)) {
        $ti = Convert-LandBranchGateTestInput -InputJson ([string]$t.inputJson) -DocumentId $GoldenTestDocumentId -PeriodKey $GoldenTestPeriodKey -Overrides $ov
        if (-not $ti.Changed) { continue }
        $tp = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$MethodologyId/versions/$VersionId/tests/$($t.code)" -Body @{ inputJson = $ti.InputJson; expectedJson = [string]$t.expectedJson; tolerance = [string]$t.tolerance }
        if ($tp.Status -eq 200) { $n++; Log "  ${Code}: тест $($t.code) -> документ $GoldenTestDocumentId, період $GoldenTestPeriodKey" }
        else { Log "  ! ${Code}: тест $($t.code) HTTP $($tp.Status) $(Get-EcrErrorCode $tp)" }
    }
    return $n
}

function Stage-RequiredInputs {
    Log "== RequiredInputs ($RequiredInputSeverity) =="
    . (Join-Path $here 'LandRequiredInputs.Lib.ps1')
    . (Join-Path $here 'LandBranchGate.Lib.ps1')
    LoginAs $BuildUser
    Load-Structure
    # id колонки -> "ТАБЛИЦЯ/КОЛОНКА": остання опублікована версія шаблону; старіші версії - лише коли трапився чужий id.
    $riPath = @{}
    foreach ($k in $S.Cols.Keys) { $short = ($k -split '/')[-1]; foreach ($c in $S.Cols[$k].Keys) { $riPath[[int]$S.Cols[$k][$c]] = "$short/$c" } }
    $riOlderLoaded = $false
    function RiLoadOlder {
        $t = @(Items (Api GET ('/api/v1/templates?limit=50&q=' + $TemplateCode)).Json) | Where-Object { $_.code -eq $TemplateCode } | Select-Object -First 1
        foreach ($v in @(Items (Api GET "/api/v1/templates/$($t.id)/versions?limit=100").Json)) {
            if ([int]$v.id -eq $S.VersionId) { continue }
            $st = Invoke-Ecr -Method GET -Path "/api/v1/template-versions/$($v.id)/structure"
            if ($st.Status -ne 200) { continue }
            foreach ($sh in @($st.Json.sheets)) { foreach ($tb in @($sh.tables)) { foreach ($c in @($tb.columns)) {
                        if (-not $riPath.ContainsKey([int]$c.id)) { $riPath[[int]$c.id] = "$($tb.code)/$($c.code)" } } } }
        }
    }
    $riMid = @{}
    foreach ($m in @(Items (Api GET '/api/v1/methodologies').Json)) { $riMid[[string]$m.code] = [int]$m.id }
    $riChanged = 0; $riPending = 0
    $riHeld = Get-LandRequiredInputHeld
    foreach ($riCode in @(Get-LandRequiredInputMethodologies)) {
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $riCode) { continue }
        if (-not $RequiredInputsIncludeHeld -and $riHeld.Contains($riCode)) { Log "  ${riCode}: на утриманні - пропущено ($($riHeld[$riCode]))"; continue }
        $riId = $riMid[$riCode]
        if (-not $riId) { Log "  ${riCode}: методології на сервері немає - пропущено"; continue }
        $wanted = @(); $bad = @()
        foreach ($w in @(Get-LandRequiredInputs -Methodology $riCode)) {
            $k = $S.ShortTable[$w.Table]
            $cid = if ($k) { $S.Cols[$k][$w.Column] } else { $null }
            if (-not $cid) { $bad += $w.Path; continue }
            $wanted += [pscustomobject]@{ Path = $w.Path; ColumnDefId = [int]$cid; Kind = $w.Kind }
        }
        if ($bad.Count -gt 0) { Log "  ! ${riCode}: у версії шаблону $($S.VersionId) немає колонок: $($bad -join ', ') - методологію пропущено"; continue }
        $target = Get-LandRequiredInputTarget -Versions @(Items (Api GET "/api/v1/methodologies/$riId/versions").Json)
        foreach ($fd in @($target.Foreign)) { Log "  ${riCode}: чернетка «$($fd.versionNumber)» (id $($fd.id)) чужа - не чіпаю" }
        $source = if ($target.Draft) { $target.Draft } else { $target.Base }
        if (-not $source) { Log "  ! ${riCode}: немає ні чернетки V<n>, ні опублікованої версії - пропущено"; continue }
        $current = @()
        foreach ($r in @(Items (Api GET "/api/v1/methodologies/$riId/versions/$($source.id)/required-inputs").Json)) {
            $cid = [int]$r.columnDefId
            if (-not $riPath.ContainsKey($cid) -and -not $riOlderLoaded) { RiLoadOlder; $riOlderLoaded = $true }
            $current += [pscustomobject]@{ Path = $riPath[$cid]; Severity = [string]$r.severity }
        }
        $todo = @(Get-LandRequiredInputDiff -Wanted $wanted -Current $current -Severity $RequiredInputSeverity)
        if ($todo.Count -eq 0) {
            Log "  ${riCode}: вимог $($wanted.Count), змін немає (версія $($source.versionNumber), $($source.status))"
            # Наявна чернетка V<n> (напр. створена попереднім прогоном) - golden-тести все одно на документ/період.
            if ($target.Draft) { $riChanged += Set-LandDraftGoldenTests -Code $riCode -MethodologyId $riId -VersionId ([int]$target.Draft.id) }
            continue
        }
        $draft = $target.Draft
        if (-not $draft) {
            if (-not $RequiredInputsCreateDrafts) {
                $riPending += $todo.Count
                Log "  ${riCode}: до реєстрації $($todo.Count) з $($wanted.Count): $(@($todo | ForEach-Object { $_.Path }) -join ', '); чернетки V<n> немає - не чіпаю (-RequiredInputsCreateDrafts)"
                continue
            }
            $new = Invoke-Ecr -Method POST -Path "/api/v1/methodologies/$riId/versions" -Body @{ versionNumber = $target.Next; copyFromVersionId = [int]$target.Base.id; level = $target.Base.level }
            if ($new.Status -ne 200) { $riPending += $todo.Count; Log "  ! ${riCode}: чернетка $($target.Next) - HTTP $($new.Status) $(Get-EcrErrorCode $new)"; continue }
            $draft = $new.Json
            Log "  ${riCode}: чернетка $($target.Next) (id $($draft.id)) з версії $($target.Base.id), дата дії при публікації - $(([datetime]$target.Base.effectiveFrom).AddDays(1).ToString('yyyy-MM-dd'))"
        }
        $n = 0
        foreach ($w in $todo) {
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$riId/versions/$($draft.id)/required-inputs/$($w.ColumnDefId)" -Body @{ severity = $RequiredInputSeverity; hintL10n = $null }
            if ($put.Status -ge 200 -and $put.Status -lt 300) { $n++ } else { Log "  ! ${riCode}: $($w.Path) HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
        }
        $riChanged += $n
        Log "  ${riCode}: зареєстровано $n з $($todo.Count) (чернетка id $($draft.id), $RequiredInputSeverity)"
        $riChanged += Set-LandDraftGoldenTests -Code $riCode -MethodologyId $riId -VersionId ([int]$draft.id)
    }
    Log "  змінено: $riChanged; лишилось: $riPending"
}

# ==================== ParityBranch (C12_02: вибір type1/type2 за наявністю компонента) ====================
# Лише явно: -Stage ParityBranch. У ЧЕРНЕТЦІ методології з LandParityBranch.Lib.ps1 формули type2 компонентів
# обгортаються `if(@Land_Measure_Component_<код> = NULL, <вираз>, NULL)`: старий код C12_02 рахує для компонента лише
# type1, якщо значення є, інакше лише type2 (415 - завжди type2), а в ECR обидві гілки - виходи. Опубліковану версію не
# чіпаємо; нову версію чи публікацію етап не робить. Повторний запуск - 0 змін.
# D-397: елементи `Land_Measure_Component_*` у списку аргументів цих формул отримують `?` (міст GTU не зберігає комірку
# за порожньої множини -> інакше #ARG); уже обгорнуту чернетку без `?` етап лише позначає, обгортку не повторює.
function Stage-ParityBranch {
    Log '== ParityBranch =='
    . (Join-Path $here 'LandParityBranch.Lib.ps1')
    LoginAs $BuildUser
    $ms = Items (Api GET '/api/v1/methodologies').Json
    $mid = @{}
    foreach ($m in $ms) { $mid[[string]$m.code] = [int]$m.id }
    $changed = 0
    $plan = Get-LandParityBranchMethodologies
    $nullPlan = Get-LandParityBranchNullType1Methodologies
    foreach ($name in $plan.Keys) {
        $m = $mid[$name]
        if (-not $m) { Log "  ${name}: методології на сервері немає - пропущено"; continue }
        $vers = Items (Api GET "/api/v1/methodologies/$m/versions").Json
        $v = $vers | Sort-Object id -Descending | Select-Object -First 1
        if ([string]$v.status -eq 'Published') { Log "  ${name}: остання версія опублікована - не чіпаю"; continue }
        $vid = [int]$v.id
        $n = 0
        $nn = 0
        $nullCodes = if ($nullPlan.Contains($name)) { @($nullPlan[$name]) } else { @() }
        foreach ($f in @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json)) {
            # Код 415: type1 у старому коді не існує - вираз `NULL` (вихід без числа не пишеться); type2 не чіпаємо.
            if ($nullCodes.Count -gt 0) {
                $nullComponent = Get-LandParityBranchNullType1Component -FormulaCode ([string]$f.code) -Components $nullCodes
                if ($null -ne $nullComponent) {
                    $rn = Convert-LandParityBranchNullFormula -Expression ([string]$f.expression)
                    if ($rn.Changed) {
                        $nbody = @{ expression = $rn.Expression; resultType = $f.resultType; outputUnitId = $f.outputUnitId; argumentsCsv = $f.argumentsCsv }
                        if ($null -ne $f.scope) { $nbody.scope = $f.scope }
                        $nput = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/formulas/$($f.code)" -Body $nbody
                        if ($nput.Status -eq 200) { $nn++ } else { Log "  ! ${name}/$($f.code): HTTP $($nput.Status) $(Get-EcrErrorCode $nput)" }
                    }
                    continue
                }
            }
            $component = Get-LandParityBranchComponent -FormulaCode ([string]$f.code) -Components @($plan[$name])
            if ($null -eq $component) { continue }
            $r = Convert-LandParityBranchFormula -Expression ([string]$f.expression) -ArgumentsCsv $f.argumentsCsv -Component $component
            if (-not $r.Changed) { continue }
            $body = @{ expression = $r.Expression; resultType = $f.resultType; outputUnitId = $f.outputUnitId; argumentsCsv = $r.ArgumentsCsv }
            if ($null -ne $f.scope) { $body.scope = $f.scope }
            $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/formulas/$($f.code)" -Body $body
            if ($put.Status -eq 200) { $n++ } else { Log "  ! ${name}/$($f.code): HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
        }
        $changed += $n + $nn
        Log "  ${name}: type1 без числа (код 415, вираз NULL) - $nn"
        Log "  ${name}: формул type2 обгорнуто - $n"
    }
    Log "  змінено формул: $changed"
}
function Stage-Documents {
    Log '== Documents =='
    LoginAs $BuildUser
    Load-Structure
    $pr = Items (Api GET '/api/v1/projects').Json | Where-Object { $_.code -eq $ProjectCode } | Select-Object -First 1
    $S.ProjectId = [int]$pr.id
    $docs = Items (Api GET "/api/v1/documents?projectId=$($S.ProjectId)&limit=100").Json
    $byName = @{}
    foreach ($d in $docs) { $n = $d.nameL10n; $nm = if ($null -ne $n -and $n.PSObject.Properties['values']) { [string]$n.values.en } elseif ($null -ne $n) { [string]$n.en } else { [string]$d.businessKey }; $byName[$nm] = [int]$d.id }
    $sheetIds = @($S.SheetIds.Values | ForEach-Object { [int]$_ })
    $created = @{}
    foreach ($dn in 'LAND-GOLDEN', 'LAND-FULL') {
        if ($byName.ContainsKey($dn)) { continue }
        $d = Api POST '/api/v1/documents' @{ name = @{ en = $dn }; projectId = $S.ProjectId; sheetDefIds = $sheetIds; templateVersionId = $S.VersionId }
        $id = if ($d.Json.documentId) { $d.Json.documentId } else { $d.Json.id }
        $byName[$dn] = [int]$id; $created[$dn] = $true
        Log "  документ $dn створено (id $id)"
    }
}

# ==================== LegacyRules (правила рядків зі старої системи -> MethodologyRule) ====================
# Лише явно: -Stage LegacyRules -LegacyRules <rules.json> (ПІСЛЯ Methodologies; у All не входить). Для кожної методології пакета правил
# (tools/Ecr.MethodologyImport export --sql ... --rules-out): таблиця старої системи -> таблиця шаблону, параметр -> колонка,
# значення -> Id запису довідника, предикат -> PUT .../versions/{vid}/rules/{code}. Чернетка: правила записуються (правило
# версії, якого немає в плані, вимикається - видалення правил API не має); опублікована версія не змінюється, її правила лише
# порівнюються з планом (як множина предикатів). Правило, яке не вдалося перетворити, не пишеться, а звітується з причиною.
# Land_Status = Running додається так само, як у ручних правилах етапу Methodologies: лише для методологій land-row-filter.json
# (runningOnly) і лише в таблицях зі стовпцем Land_Status. Повтор - 0 змін.
function Stage-LegacyRules {
    Log '== LegacyRules =='
    if ([string]::IsNullOrWhiteSpace($LegacyRules) -or -not (Test-Path -LiteralPath $LegacyRules)) { throw 'Задайте -LegacyRules <файл ecr-methodology-rules>, створений Ecr.MethodologyImport --rules-out (поза репозиторієм).' }
    $pkg = Get-Content -LiteralPath $LegacyRules -Raw -Encoding UTF8 | ConvertFrom-Json
    if ([string]$pkg.format -ne 'ecr-methodology-rules' -or [int]$pkg.version -ne 1) { throw "Очікується ecr-methodology-rules v1, у файлі: $($pkg.format) v$($pkg.version)." }
    LoginAs $BuildUser
    Load-Structure
    Load-Registries
    $tables = @{}
    foreach ($sh in @($Mdl.sheets)) { foreach ($tb in @($sh.tables)) { if (-not $tables.ContainsKey([string]$tb.code)) { $tables[[string]$tb.code] = $tb } } }
    $regs = @{}
    foreach ($r in @($Mdl.registries)) { $regs[[string]$r.code] = $r }
    $aliasesByTable = @{}
    if ($Mdl.prodColumnMapping -and $Mdl.prodColumnMapping.tables) {
        foreach ($sh in @($Mdl.sheets)) { foreach ($tb in @($sh.tables)) {
                $e = $Mdl.prodColumnMapping.tables.PSObject.Properties["$($sh.code)|$($tb.code)"]
                if ($e -and -not $aliasesByTable.ContainsKey([string]$tb.code)) { $aliasesByTable[[string]$tb.code] = @($e.Value.aliases) } } }
    }
    $rf = Get-Content -LiteralPath (Join-Path $here 'land-row-filter.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $runningOnly = @{}; foreach ($c in @($rf.runningOnly)) { $runningOnly[[string]$c] = $true }
    $running = RegEntryId 'LAND_GENERIC_EQUIPSTATUS' 'Running'
    $mid = @{}
    foreach ($m in @(Items (Api GET '/api/v1/methodologies?limit=500').Json)) { $mid[[string]$m.code] = [int]$m.id }
    $legacyTables = @(@($pkg.methodologies) | ForEach-Object { @($_.versions) } | ForEach-Object { @($_.rules) } | ForEach-Object { [string]$_.table } | Sort-Object -Unique)
    $tmap = Get-LandLegacyTableMap -Model $Mdl -LegacyTables $legacyTables
    $unmappedTables = @($tmap.Keys | Where-Object { -not $tmap[$_] })
    Log ("  таблиць старої системи в правилах: {0}, зіставлено з таблицями шаблону: {1}, без відповідника: {2}" -f $legacyTables.Count, ($legacyTables.Count - $unmappedTables.Count), $unmappedTables.Count)
    foreach ($t in $unmappedTables) { Log "    ! немає таблиці шаблону для $t" }
    $colId = { param($tc, $cc) try { return (ColId $tc $cc) } catch { return $null } }
    $entryId = { param($rq, $ecc) try { return (RegEntryId $rq ('code:' + $ecc)) } catch { return $null } }
    $tot = @{ written = 0; same = 0; deactivated = 0; unresolved = 0; merged = 0; published = 0; pubSame = 0; pubDiff = 0; noMeth = 0 }
    $reasonCount = @{}
    foreach ($pm in @($pkg.methodologies)) {
        $lgCode = [string]$pm.name
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $lgCode) { continue }
        $m = $mid[$lgCode]
        if (-not $m) { Log "  ${code}: методології на сервері немає"; $tot.noMeth++; continue }
        $vers = @(Items (Api GET "/api/v1/methodologies/$m/versions").Json | Sort-Object { [int]$_.id } -Descending)
        foreach ($pv in @($pm.versions)) {
            $ver = @($vers | Where-Object { [string]$_.versionNumber -eq [string]$pv.version }) | Select-Object -First 1
            if (-not $ver) { $ver = $vers | Select-Object -First 1 }
            if (-not $ver) { Log "  ${code}: версій немає"; continue }
            $vid = [int]$ver.id
            $statusId = if ($runningOnly.ContainsKey($lgCode)) { $running } else { $null }
            $conv = @(foreach ($r in @($pv.rules)) {
                    [pscustomobject]@{ Rule = $r; Result = (Convert-LandLegacyRule -Rule $r -TableMap $tmap -Tables $tables -Registries $regs -ColumnId $colId -EntryId $entryId -StatusEntryId $statusId -AliasesByTable $aliasesByTable) } })
            $plan = Get-LandLegacyRulePlan -Converted $conv
            foreach ($u in @($plan.Unresolved)) { $tot.unresolved++; foreach ($rs in @($u.Reasons)) { $reasonCount[$rs] = 1 + [int]$reasonCount[$rs] } }
            $tot.merged += $plan.Merged
            $existing = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/rules").Json)
            if ([string]$ver.status -eq 'Published') {
                $tot.published++
                $want = @($plan.Rules | ForEach-Object { ConvertTo-LandLegacyPredicateKey $_.MatchJson } | Sort-Object)
                $have = @($existing | Where-Object { [bool]$_.isActive } | ForEach-Object { ConvertTo-LandLegacyPredicateKey ([string]$_.matchJson) } | Sort-Object)
                $diff = @(Compare-Object -ReferenceObject $want -DifferenceObject $have)
                if ($want.Count -eq $have.Count -and $diff.Count -eq 0) { $tot.pubSame++; Log ("  {0} (опублікована): правила збігаються з планом зі старої системи ({1})" -f $lgCode, $want.Count) }
                else { $tot.pubDiff++; Log ("  ! {0} (опублікована): правил у плані {1}, у версії {2}, відмінних предикатів {3}" -f $lgCode, $want.Count, $have.Count, $diff.Count) }
                continue
            }
            $haveByCode = @{}; foreach ($e in $existing) { $haveByCode[[string]$e.code] = $e }
            $w = 0; $sm = 0
            # Зсув пріоритетів уже записаних правил (з'явились нові) не повинен дати тимчасовий рівний пріоритет (422 при
            # збереженні): `{}` спершу відсувається на найбільший пріоритет (він мусить бути останнім), решта змін іде через
            # унікальні тимчасові значення; далі кожне правило отримує свій остаточний пріоритет.
            $shift = @($plan.Rules | Where-Object { $c0 = $haveByCode[$_.Code]; $c0 -and [bool]$c0.isActive -and [int]$c0.priority -ne $_.Priority })
            if ($shift.Count -gt 0 -and -not $DryRun) {
                $t = 0
                foreach ($e in $existing) {
                    if ([bool]$e.isActive -and [string]$e.matchJson -replace '\s', '' -eq '{}') {
                        $t++
                        $null = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/rules/$($e.code)" -Body @{ isActive = $true; matchJson = '{}'; priority = 990000 + 10 * $t }
                        $haveByCode[[string]$e.code] = [pscustomobject]@{ matchJson = '{}'; priority = 990000 + 10 * $t; isActive = $true }
                    }
                }
                $t = 0
                foreach ($pr in $shift) {
                    if ($pr.MatchJson -eq '{}') { continue }
                    $cur = $haveByCode[$pr.Code]
                    $t++
                    $null = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/rules/$($pr.Code)" -Body @{ isActive = $true; matchJson = [string]$cur.matchJson; priority = 800000 + 10 * $t }
                    $haveByCode[$pr.Code] = [pscustomobject]@{ matchJson = [string]$cur.matchJson; priority = 800000 + 10 * $t; isActive = $true }
                }
            }
            foreach ($pr in @($plan.Rules)) {
                $cur = $haveByCode[$pr.Code]
                if ($cur -and [string]$cur.matchJson -eq $pr.MatchJson -and [int]$cur.priority -eq $pr.Priority -and [bool]$cur.isActive) { $sm++; continue }
                if ($DryRun) { $w++; continue }
                $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/rules/$($pr.Code)" -Body @{ isActive = $true; matchJson = $pr.MatchJson; priority = $pr.Priority }
                if ($put.Status -eq 200) { $w++ } else { Log "  ! ${code}: правило $($pr.Code) HTTP $($put.Status) $(Get-EcrErrorCode $put)" }
            }
            $planCodes = @{}; foreach ($pr in @($plan.Rules)) { $planCodes[$pr.Code] = $true }
            $off = 0
            foreach ($e in $existing) {
                if ($planCodes.ContainsKey([string]$e.code) -or -not [bool]$e.isActive) { continue }
                if (-not $DryRun) { $null = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/rules/$($e.code)" -Body @{ isActive = $false; matchJson = [string]$e.matchJson; priority = [int]$e.priority } }
                $off++
            }
            $tot.written += $w; $tot.same += $sm; $tot.deactivated += $off
            Log ("  {0}: у плані {1} (записано {2}, без змін {3}), вимкнено зайвих {4}, не перетворено {5}, злито {{}}-правил {6}" -f $lgCode, @($plan.Rules).Count, $w, $sm, $off, @($plan.Unresolved).Count, $plan.Merged)
        }
    }
    foreach ($lgReason in ($reasonCount.Keys | Sort-Object)) { Log ("    не перетворено: {0} x{1}" -f $lgReason, $reasonCount[$lgReason]) }
    Log ("  ПІДСУМОК: записано {0}, без змін {1}, вимкнено {2}; не перетворено {3}; злито {{}}-правил {4}; опублікованих версій {5} (збіг {6}, відмінність {7}); методологій на сервері немає {8}" -f $tot.written, $tot.same, $tot.deactivated, $tot.unresolved, $tot.merged, $tot.published, $tot.pubSame, $tot.pubDiff, $tot.noMeth)
}

# ==================== LegacyBindings (виходи й прив'язки методологій C06..C12 до колонок результатів) ====================
# Лише явно: -Stage LegacyBindings (ПІСЛЯ Methodologies; у All не входить). Етап Methodologies оголошує виходи (PUT .../outputs/{код}) лише
# для 9 методологій зі списку публікації; прив'язка ж колонки до виходу, якого версія не оголошує, відмовляє
# (ECR-CALC-0422 bindingUnknownOutput). Для решти методологій моделі (tb.calc.methodologies: C07_07_01, C07_16, C08, C09, C11, C12) етап:
#   1. у ЧЕРНЕТЦІ останньої версії оголошує вихід на кожну формулу ECW_EC_* (одиниця за іменем: *_tons_* -> t, *_gsec_* -> g/s;
#      рівно як етап Methodologies); версію, що вже опублікована, не змінює (її виходи фіксовані);
#   2. викликає Bind-ResultColumns: прив'язки колонок результатів (вимкнені, доки версія чернетка; активні - у опублікованої).
# Повтор - 0 змін.
function Stage-LegacyBindings {
    Log '== LegacyBindings =='
    LoginAs $BuildUser
    Load-Structure
    $S.Units = @{}
    foreach ($u in @((Api GET '/api/v1/units').Json)) { $S.Units[[string]$u.code] = [int]$u.id }
    $mid = @{}
    foreach ($m in @(Items (Api GET '/api/v1/methodologies?limit=500').Json)) { $mid[[string]$m.code] = [int]$m.id }
    $names = @{}
    foreach ($sh in @($Mdl.sheets)) { foreach ($tb in @($sh.tables)) { if ($tb.calc) { foreach ($n in @($tb.calc.methodologies)) { $names[[string]$n] = $true } } } }
    $declared = 0; $same = 0; $pub = 0; $miss = 0
    foreach ($mname in ($names.Keys | Sort-Object)) {
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $mname) { continue }
        $m = $mid[$mname]
        if (-not $m) { Log "  ${name}: методології на сервері немає"; $miss++; continue }
        $v = @(Items (Api GET "/api/v1/methodologies/$m/versions").Json | Sort-Object { [int]$_.id } -Descending) | Select-Object -First 1
        if ([string]$v.status -eq 'Published') { $pub++; continue }
        $vid = [int]$v.id
        $codes = @(@(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json) | ForEach-Object { [string]$_.code } | Where-Object { $_ -match '^ECW_EC_' } | Sort-Object -Unique)
        $have = @{}
        foreach ($o in @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/outputs").Json)) { $have[[string]$o.code] = $true }
        $ord = 0; $n = 0
        foreach ($c in $codes) {
            $ord++
            if ($have.ContainsKey($c)) { $same++; continue }
            $u = if ($c -match '_tons_') { $S.Units['t'] } else { $S.Units['g_per_s'] }
            if ($DryRun) { $n++; continue }
            $r = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/outputs/$c" -Body @{ ordinal = $ord; unitId = $u }
            if ($r.Status -eq 200) { $n++ } else { Log "  ! ${name}: вихід $c HTTP $($r.Status) $(Get-EcrErrorCode $r)" }
        }
        $declared += $n
        if ($n -gt 0) { Log "  ${name}: оголошено виходів $n з $($codes.Count)" }
    }
    Log "  виходів оголошено $declared, без змін $same; версій уже опублікованих $pub; методологій на сервері немає $miss"
    if (-not $DryRun) { Bind-ResultColumns $mid }
    # Аркуші 3-5 (sheet.calc) Bind-ResultColumns пропускає: їхні методології зі списку публікації прив'язує Methodologies, решта
    # (C07_07_01, C07_16) - тут, до місячних колонок так само, як Methodologies (IsActive - за станом версії).
    $sb3 = 0; $sbFail = 0
    foreach ($sh in @($Mdl.sheets)) {
        if (-not $sh.calc) { continue }
        foreach ($tb in @($sh.tables)) {
            if (-not $tb.calc) { continue }
            foreach ($mname in @($tb.calc.methodologies)) {
                if ($PublishList -contains [string]$mname -or ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains [string]$mname)) { continue }
                $m = $mid[[string]$mname]
                if (-not $m) { continue }
                $v = @(Items (Api GET "/api/v1/methodologies/$m/versions").Json | Sort-Object { [int]$_.id } -Descending) | Select-Object -First 1
                $codesB = @(@(Items (Api GET "/api/v1/methodologies/$m/versions/$([int]$v.id)/formulas").Json) | ForEach-Object { [string]$_.code } | Where-Object { $_ -match '^ECW_EC_' } | Sort-Object -Unique)
                $wantB = @()
                foreach ($c in $codesB) {
                    foreach ($colCode in (Get-LandResultColumnCodes -Table $tb -Output $c)) {
                        $cid = $S.Cols[$S.ShortTable[[string]$tb.code]][$colCode]
                        if (-not $cid) { Log "  ! немає колонки $($tb.code)/$colCode"; continue }
                        $wantB += [pscustomobject]@{ ColumnDefId = [int]$cid; OutputCode = $c; IsActive = ([string]$v.status -eq 'Published'); Label = "$mname/$($tb.code)/$colCode" }
                    }
                }
                if ($DryRun) { continue }
                $r3 = Set-LandMethodologyBindings -MethodologyId $m -Wanted $wantB
                $sb3 += ($r3.Created + $r3.Updated); $sbFail += $r3.Failed
                Log ("  {0}/{1}: прив'язки до місячних колонок: створено {2}, змінено {3}, без змін {4}, помилок {5}" -f $mname, $tb.code, $r3.Created, $r3.Updated, $r3.Same, $r3.Failed)
                foreach ($e in @($r3.Errors | Select-Object -First 5)) { Log "    ! $e" }
            }
        }
    }
}

# ==================== LegacyPublish (золотий знімок з реального рядка + публікація чернеток зі старої системи) ====================
# Лише явно: -Stage LegacyPublish -LegacyRules <rules.json> -LegacySqlConnection <копія старої системи, лише читання>
# -GoldenTestDocumentId <doc> -GoldenTestPeriodKey <yyyymm> [-OnlyMethodology ...] (ПІСЛЯ LegacyRules і LegacyBindings; у All не входить).
# Для кожної ЧЕРНЕТКИ методології пакета правил, що має оголошені виходи:
#   1. береться ОДИН реальний рядок таблиці старої системи (SELECT TOP 1 ... WITH (NOLOCK), ReadOnly): таблиця й умови - з правил
#      методології, Land_Status = Running, усі аргументи формул, які є колонками таблиці, не NULL; значення не логуються й не пишуться
#      нікуди, крім тесту на локальному стенді;
#   2. тест SNAP_1 з аргументами цього рядка й очікуваним виходом-заглушкою; публікація (акаунт-рецензент) відмовляє з переліком
#      розбіжностей «очікували ... отримали ...» - з нього береться фактичне число кожного виходу, і тест переписується на нього;
#   3. друга публікація; на успіх прив'язки колонок результатів вмикаються (як у Methodologies).
# ⚠ Це ЗНІМОК рушія на реальному вході, а НЕ незалежний еталон: значення стару систему не питають. Незалежна звірка - паритет
# і порівняння з CalcResult_* (Compare-LandParityFull). Знімок лише доводить, що версія рахує на реальному рядку й не падає.
# Кожен відмовний результат (немає рядка, помилка тесту, відмова публікації) називається в підсумку з кодом помилки.
function Stage-LegacyPublish {
    Log '== LegacyPublish =='
    if ([string]::IsNullOrWhiteSpace($LegacyRules) -or -not (Test-Path -LiteralPath $LegacyRules)) { throw 'Задайте -LegacyRules <rules.json>.' }
    if ([string]::IsNullOrWhiteSpace($LegacySqlConnection)) { throw 'Задайте -LegacySqlConnection (копія старої системи, локальна, лише читання).' }
    if ($GoldenTestDocumentId -le 0 -or $GoldenTestPeriodKey -le 0) { throw 'Задайте -GoldenTestDocumentId і -GoldenTestPeriodKey.' }
    $lsb = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($LegacySqlConnection)
    if (@('localhost', '.', '(local)', '127.0.0.1', '::1', [Environment]::MachineName) -notcontains ([string]$lsb['Data Source']).Replace('tcp:', '')) { throw 'Копія старої системи має бути локальною.' }
    if ([string]$lsb['Initial Catalog'] -match '^EcrLand') { throw 'LegacySqlConnection вказує на стенд ECR, а не на копію старої системи.' }
    $lsb.ApplicationIntent = [System.Data.SqlClient.ApplicationIntent]::ReadOnly
    $pkg = Get-Content -LiteralPath $LegacyRules -Raw -Encoding UTF8 | ConvertFrom-Json
    LoginAs $BuildUser
    Load-Structure
    Load-Registries
    $regs = @{}
    foreach ($r in @($Mdl.registries)) { $regs[[string]$r.code] = $r }
    $tables = @{}
    foreach ($sh in @($Mdl.sheets)) { foreach ($tb in @($sh.tables)) { if (-not $tables.ContainsKey([string]$tb.code)) { $tables[[string]$tb.code] = $tb } } }
    $legacyTables = @(@($pkg.methodologies) | ForEach-Object { @($_.versions) } | ForEach-Object { @($_.rules) } | ForEach-Object { [string]$_.table } | Sort-Object -Unique)
    $tmap = Get-LandLegacyTableMap -Model $Mdl -LegacyTables $legacyTables
    $cn = New-Object System.Data.SqlClient.SqlConnection($lsb.ConnectionString)
    $cn.Open()
    $colsOf = @{}
    function Get-LegacyColumns([string]$t) {
        if (-not $colsOf.ContainsKey($t)) {
            $cmd = $cn.CreateCommand(); $cmd.CommandText = 'SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@t)'
            [void]$cmd.Parameters.AddWithValue('@t', "dbo.$t")
            $rd = $cmd.ExecuteReader(); $h = @{}
            while ($rd.Read()) { $h[[string]$rd.GetString(0)] = $true }
            $rd.Close(); $colsOf[$t] = $h
        }
        return $colsOf[$t]
    }
    $mid = @{}
    foreach ($m in @(Items (Api GET '/api/v1/methodologies?limit=500').Json)) { $mid[[string]$m.code] = [int]$m.id }
    $res = [ordered]@{}
    $bump = { $res[[string]$args[0]] = 1 + [int]$res[[string]$args[0]] }
    $owner = $BuildUser
    foreach ($pm in @($pkg.methodologies)) {
        $lgCode = [string]$pm.name
        if ($OnlyMethodology.Count -gt 0 -and $OnlyMethodology -notcontains $lgCode) { continue }
        $m = $mid[$lgCode]
        if (-not $m) { continue }
        $ver = @(Items (Api GET "/api/v1/methodologies/$m/versions").Json | Sort-Object { [int]$_.id } -Descending) | Select-Object -First 1
        if ([string]$ver.status -eq 'Published') { & $bump 'вже опублікована'; continue }
        $vid = [int]$ver.id
        LoginAs $owner
        $outs = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/outputs").Json | ForEach-Object { [string]$_.code })
        if ($outs.Count -eq 0) { Log "  ${lgCode}: немає оголошених виходів"; & $bump 'немає виходів'; continue }
        $fx = @(Items (Api GET "/api/v1/methodologies/$m/versions/$vid/formulas").Json)
        $extArgs = @($fx | ForEach-Object { @($_.arguments) } | Where-Object { [string]$_.kind -eq 'Argument' } | ForEach-Object { [string]$_.name } | Sort-Object -Unique)
        # Аргументи правила категорії (@Land_NAE, @Land_TypeFuelOrStream ...) теж потрібні входу тесту: без них категорія не обчислюється.
        $crj = Invoke-Ecr -Method GET -Path "/api/v1/methodologies/$m/versions/$vid/category-rule"
        if ($crj.Status -eq 200 -and $crj.Json.expression) {
            $extArgs = @(@($extArgs) + @([regex]::Matches([string]$crj.Json.expression, '@([A-Za-z_][A-Za-z0-9_]*)') | ForEach-Object { $_.Groups[1].Value }) | Sort-Object -Unique)
        }
        $rulesOf = @(@($pm.versions) | ForEach-Object { @($_.rules) } | Where-Object { $_.isAvailable })
        $picked = $null
        # Таблиці з найменшою кількістю відсутніх аргументів - першими (вхід тесту має бути якомога повнішим).
        $tablesOrdered = @($rulesOf | ForEach-Object { [string]$_.table } | Sort-Object -Unique | ForEach-Object {
                $have0 = Get-LegacyColumns $_
                [pscustomobject]@{ T = $_; Missing = @(Get-LandGoldenMissingArguments -Arguments $extArgs -Row $have0 -Columns @($tables[[string]$tmap[$_]].columns)).Count }
            } | Sort-Object Missing, T | ForEach-Object { $_.T })
        foreach ($lt in $tablesOrdered) {
            $have = Get-LegacyColumns $lt
            if ($have.Count -eq 0) { continue }
            $tcode = $tmap[$lt]
            foreach ($rule in @($rulesOf | Where-Object { [string]$_.table -eq $lt })) {
                foreach ($mode in @('complete', 'strict', 'loose')) {
                    $strict = ($mode -ne 'loose')
                    $where = @('Time IS NOT NULL'); $cmd = $cn.CreateCommand(); $i = 0
                    foreach ($c in @($rule.conditions)) {
                        if (-not $have.ContainsKey([string]$c.parameter)) { $where = $null; break }
                        $where += "[$($c.parameter)] = @p$i"; [void]$cmd.Parameters.AddWithValue("@p$i", [string]$c.value); $i++
                    }
                    if ($null -eq $where) { continue }
                    # complete: таблиця має колонки (або псевдоніми) для УСІХ аргументів методології; інакше вхід тесту неповний і вихід порожній.
                    if ($mode -eq 'complete' -and @(Get-LandGoldenMissingArguments -Arguments $extArgs -Row $have -Columns @($tables[$tcode].columns)).Count -gt 0) { continue }
                    if ($have.ContainsKey('Land_Status')) { $where += "Land_Status LIKE 'Running%'" }
                    if ($strict) { foreach ($a in $extArgs) { if ($have.ContainsKey($a)) { $where += "[$a] IS NOT NULL" } } }
                    $cmd.CommandText = "SELECT TOP 1 * FROM dbo.[$lt] WITH (NOLOCK) WHERE " + ($where -join ' AND ') + ' ORDER BY Time DESC'
                    $cmd.CommandTimeout = 120
                    $rd = $cmd.ExecuteReader()
                    if ($rd.Read()) {
                        $row = @{}
                        for ($ci = 0; $ci -lt $rd.FieldCount; $ci++) { if (-not $rd.IsDBNull($ci)) { $row[$rd.GetName($ci)] = $rd.GetValue($ci) } }
                        $picked = [pscustomobject]@{ Table = $lt; TableCode = $tcode; Row = $row; Strict = $strict; Mode = $mode }
                    }
                    $rd.Close()
                    if ($picked) { break }
                }
                if ($picked) { break }
            }
            if ($picked) { break }
        }
        if (-not $picked) { Log "  ${lgCode}: у старій системі немає рядка за правилами"; & $bump 'немає рядка'; continue }
        $tb = $tables[$picked.TableCode]
        if ($picked.Mode -ne 'complete') {
            $absent = @(Get-LandGoldenMissingArguments -Arguments $extArgs -Row $picked.Row -Columns @($tb.columns))
            Log "  ${lgCode}: рядок взято з неповним набором аргументів (режим $($picked.Mode)); немає в рядку: $($absent -join ', ')"
        }
        $argList = @()
        foreach ($a in $extArgs) {
            $srcCol = Get-LandGoldenRowColumn -Argument $a -Row $picked.Row -Columns @($tb.columns)
            if ($null -eq $srcCol) {
                # Мостовий аргумент (склад HSE400 за видом палива тощо) у таблиці старої системи колонки не має: лише за явним
                # -GoldenSyntheticBridgeArgs - число 1 (знімок рушія, не еталон; журнал називає такі аргументи).
                if ($GoldenSyntheticBridgeArgs) { $argList += @{ argumentCode = $a; value = [double]1; valueString = $null; unitId = $null } }
                continue
            }
            $v = $picked.Row[$srcCol]
            $colDef = $null
            if ($tb) { $colDef = @($tb.columns | Where-Object { [string]$_.code -eq $srcCol }) | Select-Object -First 1 }
            $lookupReg = Get-LandGoldenLookupRegistry -Column $colDef -Columns @($tb.columns)
            if ($lookupReg -and $regs.ContainsKey($lookupReg)) {
                $ec = Find-LandLegacyEntryCode -Registry $regs[$lookupReg] -Value ([string]$v)
                if ($ec -and $ec -ne '#ambiguous') { $argList += @{ argumentCode = $a; value = $null; valueString = $null; unitId = $null; entryId = [int](RegEntryId $lookupReg ('code:' + $ec)) }; continue }
            }
            if ($v -is [string]) { $argList += @{ argumentCode = $a; value = $null; valueString = [string]$v; unitId = $null } }
            elseif ($v -is [bool]) { $argList += @{ argumentCode = $a; value = $null; valueString = [string]$v; unitId = $null } }
            elseif ($v -is [datetime]) { $argList += @{ argumentCode = $a; value = $null; valueString = $v.ToString('s'); unitId = $null } }
            else { $argList += @{ argumentCode = $a; value = [double]$v; valueString = $null; unitId = $null } }
        }
        $inputJson = @{ documentId = [long]$GoldenTestDocumentId; periodKey = @{ value = [int]$GoldenTestPeriodKey }; arguments = $argList } | ConvertTo-Json -Depth 8 -Compress
        $sentinel = [ordered]@{}; foreach ($o in $outs) { $sentinel[$o] = -987654321 }
        $put = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/tests/SNAP_1" -Body @{ inputJson = $inputJson; expectedJson = ($sentinel | ConvertTo-Json -Compress); tolerance = '0.000000001' }
        if ($put.Status -ne 200) { Log "  ! ${lgCode}: тест HTTP $($put.Status) $(Get-EcrErrorCode $put)"; & $bump ("тест: " + (Get-EcrErrorCode $put)); continue }
        LoginAs 'land-reviewer'
        $p1 = Invoke-Ecr -Method POST -Path "/api/v1/methodologies/$m/versions/$vid/publish" -Body @{ changeReason = 'Legacy rehearsal: snapshot golden'; effectiveFrom = '2024-01-01' }
        if ($p1.Status -eq 200 -or $p1.Status -eq 204) { Log "  ${lgCode}: опубліковано з першої спроби (?)"; & $bump 'опубліковано'; continue }
        $txt = [string]$p1.Text
        $actuals = @(Get-LandGoldenActuals -Json $p1.Json -Text $txt)
        $actual = New-LandSnapshotExpected -Actuals $actuals -Outputs $outs
        if ($actual.Count -eq 0) {
            $ec = Get-EcrErrorCode $p1
            Log ("  ! ${lgCode}: публікація (1) HTTP {0} {1}: {2}" -f $p1.Status, $ec, $txt.Substring(0, [Math]::Min(700, $txt.Length)))
            & $bump ("публікація: " + $ec); continue
        }
        LoginAs $owner
        $exp = $actual
        $put2 = Invoke-Ecr -Method PUT -Path "/api/v1/methodologies/$m/versions/$vid/tests/SNAP_1" -Body @{ inputJson = $inputJson; expectedJson = ($exp | ConvertTo-Json -Compress); tolerance = '0.000000001' }
        if ($put2.Status -ne 200) { Log "  ! ${lgCode}: тест (2) HTTP $($put2.Status) $(Get-EcrErrorCode $put2)"; & $bump ("тест2: " + (Get-EcrErrorCode $put2)); continue }
        LoginAs 'land-reviewer'
        $p2 = Invoke-Ecr -Method POST -Path "/api/v1/methodologies/$m/versions/$vid/publish" -Body @{ changeReason = 'Legacy rehearsal: snapshot golden'; effectiveFrom = '2024-01-01' }
        if ($p2.Status -eq 200 -or $p2.Status -eq 204) { Log "  ${lgCode}: опубліковано (знімок виходів: $($exp.Count) з $($outs.Count))"; & $bump 'опубліковано'; continue }
        $t2 = [string]$p2.Text
        Log ("  ! ${lgCode}: публікація (2) HTTP {0} {1}: {2}" -f $p2.Status, (Get-EcrErrorCode $p2), $t2.Substring(0, [Math]::Min(700, $t2.Length)))
        & $bump ("публікація2: " + (Get-EcrErrorCode $p2))
    }
    $cn.Close()
    foreach ($lgReason in $res.Keys) { Log ("    {0}: {1}" -f $lgReason, $res[$lgReason]) }
    LoginAs $owner
    # активація прив'язок опублікованих версій
    Stage-LegacyBindings
}

function Stage-Data {
    Log '== Data (наповнення документів, стани, перерахунок) =='
    LoginAs $BuildUser
    Load-Structure
    Load-Registries
    $pr = Items (Api GET '/api/v1/projects').Json | Where-Object { $_.code -eq $ProjectCode } | Select-Object -First 1
    $S.ProjectId = [int]$pr.id
    $byName = @{}
    foreach ($d in (Items (Api GET "/api/v1/documents?projectId=$($S.ProjectId)&limit=100").Json)) {
        $n = $d.nameL10n; $nm = if ($null -ne $n -and $n.PSObject.Properties['values']) { [string]$n.values.en } else { [string]$d.businessKey }
        $byName[$nm] = [int]$d.id
    }
    foreach ($dn in 'LAND-GOLDEN', 'LAND-FULL') { Set-DocumentHeader $byName[$dn] }
    # повернути на доопрацювання аркуші, що були подані/затверджені попереднім прогоном (повторний запуск)
    LoginAs 'land-approver'
    foreach ($sc in 'S09B_SULFUR', 'S10A_OFF_UTILITY_AI', 'S11B_OFF_PROCESS_EPC2') {
        $null = Invoke-Ecr -Method POST -Path "/api/v1/documents/$($byName['LAND-FULL'])/reopen" -Body @{ periodKey = ($Year * 100 + 6); sheetDefId = [int]$S.SheetIds[$sc]; reason = 'Land UI base: refill' }
    }
    LoginAs $BuildUser
    Fill-GoldenDocument $byName['LAND-GOLDEN']
    Fill-FullDocument $byName['LAND-FULL']
    # перерахунок золотого документа по місяцях з даними
    # період-мажорний порядок (спершу всі документи періоду) + пейсинг: межа 6/хв на пару користувач+документ не досягається
    foreach ($p in 202603, 202604, 202605, 202606) {
        foreach ($dn in 'LAND-GOLDEN') {
            Wait-RecalcPace
            $r = Invoke-Ecr -Method POST -Path "/api/v1/documents/$($byName[$dn])/recalculate" -Body @{ periodKey = $p }
            Log ("  перерахунок ${dn} ${p}: HTTP $($r.Status)")
        }
    }
    # стани: аркуші LAND-FULL — Approved / Rejected / Submitted
    $full = $byName['LAND-FULL']
    $wf = @(@('S09B_SULFUR', 'approve'), @('S10A_OFF_UTILITY_AI', 'reject'), @('S11B_OFF_PROCESS_EPC2', 'submit'))
    foreach ($w in $wf) {
        $sid = [int]$S.SheetIds[$w[0]]
        LoginAs 'land-entry'
        $r = Invoke-Ecr -Method POST -Path "/api/v1/documents/$full/submit" -Body @{ periodKey = ($Year * 100 + 6); sheetDefId = $sid; acknowledgeWarnings = $true }
        Log ("  submit {0}: HTTP {1} {2}" -f $w[0], $r.Status, $(if ($r.Status -ge 400) { ([string]$r.Text).Substring(0, [Math]::Min(200, ([string]$r.Text).Length)) } else { '' }))
        if ($r.Status -lt 300 -and $w[1] -ne 'submit') {
            LoginAs 'land-approver'
            $body = @{ periodKey = ($Year * 100 + 6); sheetDefId = $sid; approved = ($w[1] -eq 'approve'); reason = $(if ($w[1] -eq 'reject') { 'Check values (acceptance scenario)' } else { $null }) }
            $a = Invoke-Ecr -Method POST -Path "/api/v1/documents/$full/approve" -Body $body
            Log ("  {0} {1}: HTTP {2}" -f $w[1], $w[0], $a.Status)
        }
    }
    LoginAs $BuildUser
}

# ---------- наповнення документів ----------
function Set-DocumentHeader([int]$docId) {
    $h = (Api GET "/api/v1/documents/$docId/header").Json
    $today = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
    $pick = @{ Area = @('LAND_AREA', 'Island'); Contractor = @('LAND_CONTRACTOR', 'AGS'); Region = @('LAND_REGION', 'Mangistau'); Location = @('LAND_LOCATION', 'LQB')
        OnOffshore = @('LAND_ONOFFSHORE', 'Onshore'); TypeOfActivity = @('LAND_ACTIVITY', 'Operation'); Permit = @('LAND_PERMIT', '') }
    # ⛔ Реальні номери дозволів у git не лежать: номер - параметр -PermitNumber (приклад: KZ01TEST0001) або ключ Permit
    # у зовнішньому JSON -PermitPickFile ({"Permit":"<номер>"}, файл поза git, напр. .sync-local\permits\header-pick.json).
    $permNo = $PermitNumber
    if (-not $permNo -and $PermitPickFile) {
        if (-not (Test-Path -LiteralPath $PermitPickFile)) { throw "Файл вибору шапки $PermitPickFile не знайдено." }
        $permNo = [string](Get-Content -LiteralPath $PermitPickFile -Raw -Encoding UTF8 | ConvertFrom-Json).Permit
    }
    # Permit -> PRM_AIR лише за явним -PermitLookup; записи шапки дозволу читаються у вікні документа (documentId).
    if ($PermitLookup -eq 'PRM_AIR') {
        if (-not $permNo) {
            throw 'Для -PermitLookup PRM_AIR потрібен номер дозволу: -PermitNumber <номер> (приклад KZ01TEST0001) або -PermitPickFile <json поза git>.'
        }
        $pick.Permit = @('PRM_AIR', $permNo)
    }
    elseif ($permNo) { $pick.Permit = @('LAND_PERMIT', $permNo) }
    else { Log 'Permit: номер не задано (-PermitNumber / -PermitPickFile) - береться перший запис довідника.' }
    $fields = @()
    foreach ($k in $pick.Keys) {
        $entriesQuery = if ($pick[$k][0] -like 'PRM_*') { "documentId=$docId" } else { "asOf=$today" }
        $es = @((Api GET "/api/v1/registries/$($pick[$k][0])/entries?$entriesQuery").Json)
        $e = $es | Where-Object { ([string]$_.display).Trim() -like "$($pick[$k][1])*" } | Select-Object -First 1
        if ($null -eq $e) { $e = $es | Select-Object -First 1 }
        if ($e) { $fields += @{ code = $k; value = [int]$e.id; isEmpty = $false } }
    }
    $fields += @{ code = 'FilledBy'; value = 'Land UI test'; isEmpty = $false }
    $fields += @{ code = 'ContractHolder'; value = 'Test holder'; isEmpty = $false }
    $fields += @{ code = 'ContractNumber'; value = '321'; isEmpty = $false }
    $fields += @{ code = 'ProcessedOn'; value = 'Version 2026.001 - 4.6.2026'; isEmpty = $false }
    $r = Invoke-Ecr -Method PATCH -Path "/api/v1/documents/$docId/header" -Body @{ fields = $fields; baseVersion = [string]$h.version }
    Log ("  шапка документа ${docId}: HTTP $($r.Status)")
}

function Cell([string]$col, $val) { return @{ columnCode = $col; isEmpty = $false; value = $val } }
function Month2([int]$m) { return ('{0:00}' -f $m) }
function TableInstances([int]$docId, [int]$period) {
    $r = (Api GET "/api/v1/documents/$docId/tables?periodKey=$period").Json
    $h = @{}
    foreach ($t in @($r)) { $k = "$($t.sheetCode)/$($t.tableCode)"; $h[$k] = [int]$t.tableInstanceId }
    return $h
}
function Patch-Rows([int]$docId, [int]$period, [int]$ti, $rows, [string]$what) {
    if (@($rows).Count -eq 0) { return 0 }
    # наявні рядки (повторний запуск): baseVersion = rowVersion, нові — null
    $g = (Api GET "/api/v1/documents/$docId/tables/${ti}?periodKey=$period").Json
    $rv = @{}
    foreach ($r in @($g.rows)) { $rv[[string]$r.rowKey] = [string]$r.rowVersion }
    $prepared = @()
    foreach ($row in @($rows)) {
        $seen = @{}
        $cells = @()
        foreach ($c in @($row.cells)) { $seen[[string]$c.columnCode] = $c }   # кожна комірка — один раз
        foreach ($k in $seen.Keys) { $cells += $seen[$k] }
        $bv = $null; if ($rv.ContainsKey([string]$row.rowKey)) { $bv = $rv[[string]$row.rowKey] }
        $prepared += , @{ rowKey = [string]$row.rowKey; baseVersion = $bv; cells = $cells }
    }
    $done = 0; $failed = 0; $lastErr = ''
    for ($i = 0; $i -lt $prepared.Count; $i += 40) {
        $chunk = @($prepared)[$i..([Math]::Min($i + 39, $prepared.Count - 1))]
        $r = Invoke-Ecr -Method PATCH -Path "/api/v1/documents/$docId/cells" -Body @{ origin = 'UserEdit'; periodKey = $period; tableInstanceId = $ti; rows = $chunk }
        if ($r.Status -eq 200) { $done += $chunk.Count; continue }
        foreach ($one in $chunk) {   # пачка відхилена: рятуємо валідні рядки по одному
            $r1 = Invoke-Ecr -Method PATCH -Path "/api/v1/documents/$docId/cells" -Body @{ origin = 'UserEdit'; periodKey = $period; tableInstanceId = $ti; rows = @($one) }
            if ($r1.Status -eq 200) { $done++ } else { $failed++; $lastErr = "HTTP $($r1.Status) $(Get-EcrErrorCode $r1)" }
        }
    }
    if ($failed -gt 0) { Log ("  ! {0}: відхилено рядків {1} ({2})" -f $what, $failed, $lastErr) }
    return $done
}
function Entry([string]$reg, [string]$name) {
    if ([string]::IsNullOrWhiteSpace($name) -or $name -eq 'NULL') { return $null }
    try { return [string](RegEntryId $reg $name) } catch { return $null }
}

# Золотий документ: приклади P1..P5 зі спеки + (якщо є -GoldenDir) рядки golden-*.csv (числа з вигрузки старої системи, без ПІБ).
function Fill-GoldenDocument([int]$docId) {
    Log "  наповнення LAND-GOLDEN (id $docId)"
    $running = Entry 'LAND_GENERIC_EQUIPSTATUS' 'Running'
    $ovh = @{ 'Not passed overhaul' = 'Not passed overhaul'; 'Passed overhaul' = 'Passed overhaul' }
    $mkStat = {
        param($rk, $mm, $eq, $fu, $power, $rot, $ovhName, $hours, $fuel, $gas, $kno2)
        $script:rowNo = 1 + [int]$script:rowNo
        $c = @((Cell 'Land_No' $script:rowNo), (Cell 'Land_Status' $running))
        $e = Entry 'LAND_STATIONARY_TYPE_OF_EQUIPMENT' $eq; if ($e) { $c += Cell 'Land_TypeEquipment' $e }
        $f = Entry 'LAND_STATIONARY_TYPE_OF_FUEL' $fu; if ($f) { $c += Cell 'Land_TypeFuel' $f }
        if ($null -ne $power) { $c += Cell 'Land_Power' $power }
        $ro = Entry 'LAND_STATIONARY_ROTATION_SPEED' $rot; if ($ro) { $c += Cell 'Land_RotationRef' $ro }
        $ov = Entry 'LAND_STATIONARY_OVERHAUL' $ovhName; if ($ov) { $c += Cell 'Land_OverhauledEnginesRef' $ov }
        if ($null -ne $hours) { $maxH = @(744, 672, 744, 720, 744, 720, 744, 744, 720, 744, 720, 744)[$mm - 1]; $c += Cell ('Land_RunningHoursMonthly_M' + (Month2 $mm)) ([Math]::Min([double]$hours, $maxH)) }
        if ($null -ne $fuel) { $c += Cell ('Land_Measure_FuelSubstanceConsumptionOrPumpedVolume_M' + (Month2 $mm)) $fuel }
        if ($null -ne $gas) { $c += Cell ('Land_GasConsumption_M' + (Month2 $mm)) $gas }
        if ($null -ne $kno2) { $c += Cell 'Land_EF_KNO2' $kno2 }
        return @{ rowKey = $rk; baseVersion = $null; cells = $c }
    }
    $y = $Year * 100
    $stat = @{}   # period -> rows
    function AddS($p, $row) { if (-not $stat.ContainsKey($p)) { $stat[$p] = @() }; $stat[$p] += , $row }
    AddS ($y + 6) (& $mkStat 'P1_GEN_DSL' 6 'Generator' 'Diesel' 500 '<1500' 'Not passed overhaul' 100 20 $null $null)
    AddS ($y + 6) (& $mkStat 'P2_CMP_GAS' 6 'Compressor' 'Gasoline' 30 '<1500' 'Not passed overhaul' 50 0.2 $null $null)
    AddS ($y + 6) (& $mkStat 'P3_TORCH' 6 'Gasoline blow torch' 'Gasoline' $null $null $null 10 0.01 $null $null)
    AddS ($y + 6) (& $mkStat 'P4_BOILER_HWB_DSL' 6 'Hot-water boiler' 'Diesel' $null $null $null 52 4.684 $null 0.113767)
    AddS ($y + 6) (& $mkStat 'P4_BOILER_GAS' 6 'Steam boiler' 'Makat Gas' $null $null $null 100 $null 100000 0.1)
    AddS ($y + 6) (& $mkStat 'P6_REMOVED' 6 'Compressor' 'Diesel' 100 '<1500' 'Passed overhaul' 0 0 $null $null)
    $mob = @{}; $oth = @{}
    function AddM($p, $row) { if (-not $mob.ContainsKey($p)) { $mob[$p] = @() }; $mob[$p] += , $row }
    function AddO($tbl, $p, $row) { $k = "$tbl|$p"; if (-not $oth.ContainsKey($k)) { $oth[$k] = @() }; $oth[$k] += , $row }
    $mm6 = Month2 6
    AddM ($y + 6) @{ rowKey = 'P5_MOB_DSL'; baseVersion = $null; cells = @((Cell 'Land_No' 1), (Cell 'Land_Status' $running), (Cell 'Land_TypeFuel' (Entry 'LAND_GENERIC_TYPE_OF_FUEL' 'Diesel')),
            (Cell "Land_Measure_TotQuantTransport_M$mm6" 1), (Cell "Land_Measure_FuelConsumptionKgh_M$mm6" 40), (Cell "Land_Measure_FuelConsumptionTonn_M$mm6" 2.5)) }
    AddM ($y + 6) @{ rowKey = 'P5_MOB_GAS'; baseVersion = $null; cells = @((Cell 'Land_No' 2), (Cell 'Land_Status' $running), (Cell 'Land_TypeFuel' (Entry 'LAND_GENERIC_TYPE_OF_FUEL' 'Gasoline')),
            (Cell "Land_Measure_TotQuantTransport_M$mm6" 2), (Cell "Land_Measure_FuelConsumptionKgh_M$mm6" 30), (Cell "Land_Measure_FuelConsumptionTonn_M$mm6" 2)) }
    AddO 'S05_OTHER_EQUIPMENT/T5_08' ($y + 5) @{ rowKey = 'D5_TANK_DSL'; baseVersion = $null; cells = @((Cell 'Land_No' 1), (Cell 'Land_Status' $running),
            (Cell 'Land_TypeStorMaterial' (Entry 'LAND_OTHER_TANKFARM' 'Diesel')), (Cell 'Land_ERG_ExpFactor' 0.8), (Cell 'Land_ERG_MaximumVolume' 5), (Cell 'Land_ERG_StorEmissions' 0.081),
            (Cell 'Land_Measure_QuantLiquid_M05' 0), (Cell 'Land_Measure_OperTimeDays_M05' 24)) }
    AddO 'S05_OTHER_EQUIPMENT/T5_09' ($y + 3) @{ rowKey = 'OT021_PETROL'; baseVersion = $null; cells = @((Cell 'Land_No' 1), (Cell 'Land_Status' $running),
            (Cell 'Land_DescriptionEquipment' (Entry 'LAND_OTHER_PETROLSTATION_DESCRIPTION_OF_EQUIPMENT' 'Petrol station')),
            (Cell 'Land_TypePetrStationRef' (Entry 'LAND_OTHER_PETROLSTATION_TYPE' 'Ground level tank')), (Cell 'Land_TypePumpedLiquid' (Entry 'LAND_OTHER_PETROLSTATION' 'Diesel')),
            (Cell 'Land_Measure_QuantFuel_M03' 897.045), (Cell 'Land_ERG_Vsl' 45), (Cell 'Land_ERG_DurationAVGdischarge' 3600)) }
    AddO 'S05_OTHER_EQUIPMENT/T5_27' ($y + 6) @{ rowKey = 'IGN_DSL'; baseVersion = $null; cells = @((Cell 'Land_No' 1), (Cell 'Land_Status' $running),
            (Cell 'Land_TypeBurnFuelRef' (Entry 'LAND_OTHER_STATIONARY_TYPEOFSTREAMS' 'Diesel')), (Cell 'Con_Region' 'Mangistau - Мангистау'), (Cell 'Land_Measure_IgnitionsNumber_M06' 10)) }

    # golden CSV (необов'язково)
    if ($GoldenDir -and (Test-Path (Join-Path $GoldenDir 'golden-stationary.csv'))) {
        $num = { param($numText) if ([string]::IsNullOrWhiteSpace($numText) -or $numText -eq 'NULL') { return $null }; return [double]::Parse(($numText -replace ',', '.'), [Globalization.CultureInfo]::InvariantCulture) }
        foreach ($r in (Import-Csv (Join-Path $GoldenDir 'golden-stationary.csv') -Delimiter ';' -Encoding UTF8)) {
            $mo = [int]$r.Month
            $ovName = [string]$r.Land_OverhauledEngines
            AddS ($y + $mo) (& $mkStat ('G_' + $r.case_id) $mo $r.Land_TypeEquipment $r.Land_TypeFuel (& $num $r.Land_Power) $r.Land_Rotation $ovName (& $num $r.Land_RunningHoursMonthly) (& $num $r.Fuel_Land_Measure_FuelSubstanceConsumptionOrPumpedVolume) (& $num $r.Land_GasConsumption) (& $num $r.Land_EF_KNO2))
        }
    }
    foreach ($p in @($stat.Keys | Sort-Object)) {
        $ti = TableInstances $docId $p
        $n = Patch-Rows $docId $p $ti['S03_STATIONARY_EQUIPMENT/T3_00'] $stat[$p] "STAT $p"
        Log "    $p T3_00: $n рядків"
    }
    foreach ($p in @($mob.Keys | Sort-Object)) {
        $ti = TableInstances $docId $p
        $n = Patch-Rows $docId $p $ti['S04_MOBILE_EQUIPMENT/T4_01'] $mob[$p] "MOB $p"
        Log "    $p T4_01: $n рядків"
    }
    foreach ($k in @($oth.Keys | Sort-Object)) {
        $tb, $p = $k -split '\|'
        $ti = TableInstances $docId ([int]$p)
        $n = Patch-Rows $docId ([int]$p) $ti[$tb] $oth[$k] "OTH $k"
        Log "    $p ${tb}: $n рядків"
    }
}

# Повний документ: прості дані в усіх таблицях без методологій (щоб кожен аркуш UI мав значення).
function Fill-FullDocument([int]$docId) {
    Log "  наповнення LAND-FULL (id $docId)"
    $first = @{}
    foreach ($r in @($Mdl.registries)) { $first[[string]$r.code] = $r }
    $period = $Year * 100 + 6
    $ti = TableInstances $docId $period
    $total = 0
    foreach ($sh in @($Mdl.sheets)) {
        if ($sh.calc) { continue }
        foreach ($tb in @($sh.tables)) {
            $key = "$($sh.code)/$($tb.code)"
            if (-not $ti.ContainsKey($key)) { continue }
            $cols = @($tb.columns | Where-Object { -not $_.hidden -and -not $_.readOnly -and $_.dataType -in 'Decimal', 'Int', 'String', 'Lookup' -and $_.excel -and -not $_.service } | Select-Object -First 60)
            $mk = {
                param($rowIdx)
                $cells = @()
                foreach ($c in $cols) {
                    $v = $null
                    switch ([string]$c.dataType) {
                        'Decimal' { $mo = if ($c.month) { [int]$c.month } else { 0 }; if ($mo -ge 1 -and $mo -le 10) { $v = [double](($rowIdx * 2) + ($mo % 5) + 1) } elseif ($mo -eq 0) { $v = [double]($rowIdx + 1) } }
                        'Int' { if ([string]$c.code -eq 'No') { $v = $rowIdx + 1 } else { $v = 1 } }
                        'String' { if (-not $c.month) { $v = "Sample $($c.excel)-$rowIdx" } }
                        'Lookup' {
                            $rg = $first[[string]$c.registry]
                            if ($rg -and @($rg.entries).Count -gt 0) { $v = Entry ([string]$c.registry) ([string]@($rg.entries)[0].en) }
                        }
                    }
                    if ($null -ne $v) { $cells += Cell ([string]$c.code) $v }
                }
                return $cells
            }
            $rows = @()
            if ([string]$tb.rowMode -eq 'Dynamic') {
                foreach ($i in 0, 1) { $rows += , @{ rowKey = ('S{0:00}' -f ($i + 1)); baseVersion = $null; cells = (& $mk $i) } }
            }
            else {
                $g = (Api GET "/api/v1/documents/$docId/tables/$($ti[$key])?periodKey=$period").Json
                $i = 0
                foreach ($rw in @($g.rows)) {
                    if ([string]$rw.rowKind -ne 'Item') { continue }
                    $i++
                    $cells = @()
                    foreach ($c in $cols) {
                        if ([string]$c.dataType -eq 'Decimal' -and $c.month -and [int]$c.month -le 10) { $cells += Cell ([string]$c.code) ([double]((($i % 7) + 1) + ($c.month % 3))) }
                    }
                    $tv = $tb.rowValues.PSObject.Properties[[string]$rw.rowKey]
                    $ro = @($tb.columns | Where-Object { $_.readOnly -or $_.hidden } | ForEach-Object { [string]$_.code })
                    if ($null -ne $tv) { foreach ($pv in ($tv.Value.PSObject.Properties | Where-Object { $ro -notcontains $_.Name })) { $cells += Cell ([string]$pv.Name) ([Math]::Round([double]::Parse([string]$pv.Value, [Globalization.CultureInfo]::InvariantCulture), 10)) } }
                    if ($cells.Count -gt 0) { $rows += , @{ rowKey = [string]$rw.rowKey; baseVersion = [string]$rw.rowVersion; cells = $cells } }
                    if ($i -ge 40) { break }
                }
            }
            $n = Patch-Rows $docId $period $ti[$key] $rows $key
            $total += $n
        }
    }
    Log "    рядків у LAND-FULL: $total"
}

& {
    if (Want 'Accounts') { Stage-Accounts }
    if (Want 'Units') { Stage-Units }
    if (Want 'Registries') { Stage-Registries }
    if (Want 'Contract') { Stage-Contract }
    if (Want 'Template') { Stage-Template }
    if (Want 'Project') { Stage-Project }
    if (Want 'Documents') { Stage-Documents }
    # D1: LandParity ПЕРЕД Methodologies (див. нижче).
    if ($Stage -contains 'LandParity') { Stage-LandParity }
    if (Want 'Methodologies') { Stage-Methodologies }
    # Правила рядків зі старої системи - лише явно (-Stage LegacyRules -LegacyRules <файл>); ПІСЛЯ Methodologies.
    if ($Stage -contains 'LegacyRules') { Stage-LegacyRules }
    # Виходи й прив'язки методологій C07_07_01..C12 - лише явно (-Stage LegacyBindings); ПІСЛЯ Methodologies.
    if ($Stage -contains 'LegacyBindings') { Stage-LegacyBindings }
    # Золотий знімок з реального рядка + публікація чернеток - лише явно (-Stage LegacyPublish); ПІСЛЯ LegacyRules і LegacyBindings.
    if ($Stage -contains 'LegacyPublish') { Stage-LegacyPublish }
    # D-425: ПІСЛЯ Methodologies (методології мають існувати й бути опублікованими); не створює версій.
    if (Want 'RowFilter') { Stage-RowFilter }
    # B26: лише явно; ПІСЛЯ Template і RowFilter (колонка статусу в документах, прапорець методології).
    if ($Stage -contains 'T7bStatus') { Stage-T7bStatus }
    if (Want 'Data') { Stage-Data }
    # LP-07: LandParity лише явно (-Stage LandParity); у 'All' не входить, бо потребує імпортованих C11/C12 і LAND_AIR_SUBSTANCE.
    # ⚠ D1 (RC E): LandParity виконується ПЕРЕД Methodologies. Methodologies створює прив'язки колонок результатів (LP-08,
    # у т.ч. вимкнені), а перевірка правила категорії (R16-4) звіряє @-аргументи з колонками ВСІХ прив'язок методології:
    # після них PUT category-rule дає 422 ECR-CALC-0422 categoryRuleUnknownArgument.
    # LP-10: лише явно (-Stage CompositionMass); у 'All' не входить, бо потребує імпортованих C11/C12.
    if ($Stage -contains 'CompositionMass') { Stage-CompositionMass }
# 2026-10-13: лише явно (-Stage SubstanceApplicability); у 'All' не входить, бо потребує правил LandParity й довідника.
if ($Stage -contains 'SubstanceApplicability') { Stage-SubstanceApplicability }
    # LP-10: Land_MassFraction - той самий клас підстановки; лише явно (-Stage MassFraction або разом із CompositionMass).
    if ($Stage -contains 'MassFraction' -or $Stage -contains 'CompositionMass') { Stage-MassFraction }
    # C12_02: вибір type1/type2 - лише явно (-Stage ParityBranch); у 'All' не входить; ПІСЛЯ Methodologies (створює формули).
    if ($Stage -contains 'ParityBranch') { Stage-ParityBranch }
    # K1: аргументи з суфіксом методології - лише явно (-Stage ArgumentSuffix); ПЕРЕД OptionalArguments (той лишається
    # останнім), після CompositionMass/SubstanceApplicability/ParityBranch (токени цих етапів з K1 не перетинаються).
    if ($Stage -contains 'ArgumentSuffix') { Stage-ArgumentSuffix }
    # LAND-5094 DIAG-A: порівняння Lookup-аргументу з текстом довідника - лише явно (-Stage LookupCompare); після ArgumentSuffix
    # (токени аргументів уже суфіксовані), ПЕРЕД OptionalArguments (маркер `?` ставиться на готовий список).
    if ($Stage -contains 'LookupCompare') { Stage-LookupCompare }
    # D-423: вибір type1/type2/type3 за NAE (C11_10) - лише явно (-Stage NaeType); ПЕРЕД OptionalArguments.
    if ($Stage -contains 'NaeType') { Stage-NaeType }
    # AN-171/AN-172: одна гілка _typeN за NAE/потоком/речовиною + склад речовин - лише явно (-Stage BranchGate); ПЕРЕД
    # OptionalArguments.
    if ($Stage -contains 'BranchGate') { Stage-BranchGate }
    # Обов'язкові входи методологій - лише явно (-Stage RequiredInputs); формул не чіпає, тож порядок щодо сусідів довільний.
    if ($Stage -contains 'RequiredInputs') { Stage-RequiredInputs }
    # D-397: маркер `?` необов'язкових аргументів - лише явно (-Stage OptionalArguments); ОСТАННІМ: попередні етапи
    # переписують списки аргументів і зберігають чужі елементи як є, тож маркер ставиться на готовий список.
    if ($Stage -contains 'OptionalArguments') { Stage-OptionalArguments }
}
Log 'Готово.'