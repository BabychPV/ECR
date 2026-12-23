<#
.SYNOPSIS
    Наскрізний сценарій на ЖИВОМУ процесі: від чистої бази до відкритої книги.

.DESCRIPTION
    Скрипт існує через `A7-25`…`A7-30`. Цей шлях ламався в СЕМИ місцях і не
    падав у жодному: проєкт не можна було активувати, тому періоди не
    відкривалися; грант не міг створити ніхто, тому переліки були порожні;
    документ із API не мав таблиць; перевірка перед поданням нічого не
    перевіряла; експорт падав завжди. При 616 зелених тестах.

    ⛔ Кожен крок падає одразу, щойно отримав не той код або порожню
    відповідь. Найважливіші дві перевірки — не коди, а ЗМІСТ:
      * валідація мусить повернути `periodKey`, який просили, а не нуль
        (`A7-28`: сервер читав період не звідти, і перевірка йшла по
        неіснуючому періоду, відповідаючи «помилок немає»);
      * вивантажена книга мусить МІСТИТИ введене значення (`A7-29`: експорт
        падав на реальному документі, а порожня книга виглядала б як успіх).

.PARAMETER Server
    Екземпляр SQL Server.

.PARAMETER Database
    Тимчасова база; створюється і видаляється цим скриптом.

.PARAMETER Port
    Порт, на якому підняти застосунок.

.PARAMETER DataPath
    Каталог файлів бази; передається в `setup-dev-db.ps1`. Не задано — діє
    його умовчання (`H:\EcrData`, якщо є `H:`); `''` — типовий каталог
    інстансу. Потрібен, коли на `H:` бракує ~16 ГБ, а на іншому диску є.

.PARAMETER RequireFreeGb
    Скільки вільного місця вимагати на диску даних; передається в
    `setup-dev-db.ps1`. Не задано — обчислюється за профілем; `0` — без перевірки.

.PARAMETER ExistingDatabase
    Прогнати сценарій на НАЯВНІЙ базі (перевірка оновлення, CLAUDE.md
    «✎ 2026-09-29»): без розгортання, без позначки тимчасової бази і без її
    видалення наприкінці. Схему заздалегідь оновлює
    `setup-dev-db.ps1 -Upgrade` — окремим кроком, щоб його результат було
    видно окремо. Кроки, що мають сенс лише на свіжій базі (зміна разового
    пароля bootstrap), пропускаються з рядком «пропущено: наявна база»;
    роль і оператор створюються з унікальним суфіксом, поданий попереднім
    прогоном аркуш повертається в роботу (`Document.Reopen`), а записані
    значення унікальні — інакше «читання назад» і книга знаходили б старі.

.PARAMETER AdminPassword
    Лише з `-ExistingDatabase`: чинний пароль `bootstrap`. Умовчання —
    пароль, який сам цей сценарій ставить bootstrap на свіжій базі
    (крок «зміна разового пароля»), тобто база після звичайного прогону.

.PARAMETER WindowsAdmin
    Лише з `-ExistingDatabase`: вхід адміністратора НЕ через `bootstrap`, а Windows-обліковкою, під якою
    запущено скрипт (`POST /api/v1/login/windows`, Negotiate). Потрібен для копії live, де `bootstrap`
    вимкнено (з'явився доменний адміністратор), а пароль невідомий. Обліковка мусить бути в ECR
    користувачем із `Security.ManageUsers` і `Security.ManageRoles`. Сценарій штатним `POST /users`
    створює тимчасовий акаунт `test-smoke-<мітка>` із ВИПАДКОВИМ паролем (лише в цільовій базі, без
    прямого запису хешу), працює під ним, а наприкінці блокує його (`POST /users/{id}/lock`).

.PARAMETER Login
    SQL-логін замість інтегрованої автентифікації; передається й у
    `setup-dev-db.ps1`. Пароль — `-SqlPassword` або змінна `ECR_SQL_PASSWORD`,
    до `sqlcmd` іде через `SQLCMDPASSWORD`. Потрібен для SQL Server у
    Linux-контейнері CI (`.github/workflows/smoke.yml`). Не задано — `-E` і
    `Trusted_Connection=True`, як і раніше.

.PARAMETER SmallFiles
    Передається в `setup-dev-db.ps1`: позначка `Ecr_SmallFiles` до
    `01-filegroups.sql` (64 МБ замість 14 ГБ). Для CI-раннера.

.PARAMETER StartupTimeoutSec
    Скільки чекати старту застосунку (тут і в `setup-dev-db.ps1`). Умовчання
    60 с, як і раніше.

.EXAMPLE
    powershell -File tools/smoke.ps1
    pwsh -File tools/smoke.ps1 -Server 'localhost,1433' -Login sa -SmallFiles -RequireFreeGb 0
    powershell -File tools/smoke.ps1 -Server localhost -DataPath F:\EcrData
    powershell -File tools/smoke.ps1 -Server localhost -Database EcrUpgrade -ExistingDatabase
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost\SQLEXPRESS',
    [string] $Database = 'EcrSmoke',
    [int] $Port = 5099,

    # ⚠ Без умовчання навмисно: передається далі ЛИШЕ якщо задано явно, тож
    # запуск без параметра поводиться рівно як раніше (умовчання вирішує
    # `setup-dev-db.ps1`, а не дублюється тут і не розходиться з ним).
    [string] $DataPath,
    [double] $RequireFreeGb = -1,

    # ⚠ Див. `.PARAMETER ExistingDatabase`. Без перемикача поведінка рівно та
    # сама, що й до його появи.
    [switch] $ExistingDatabase,
    [string] $AdminPassword = 'Smoke-Real-2026!',
    [switch] $WindowsAdmin,

    # Див. `.PARAMETER Login`/`SmallFiles`/`StartupTimeoutSec`. Без них
    # поведінка рівно та сама, що й до їх появи.
    [string] $Login,
    [string] $SqlPassword = $env:ECR_SQL_PASSWORD,
    [switch] $SmallFiles,
    [int] $StartupTimeoutSec = 60
)

# ⚠ Масив аргументів, а не сплат: `setup-dev-db.ps1` викликається окремим
# процесом. Порожній рядок PowerShell 5.1 нативній команді не передає, тож
# `-DataPath ''` («типовий каталог інстансу») їде як `""`.
$setupExtra = @()
if ($PSBoundParameters.ContainsKey('DataPath')) {
    $setupExtra += @('-DataPath', $(if ($DataPath) { $DataPath } else { '""' }))
}
if ($PSBoundParameters.ContainsKey('RequireFreeGb')) {
    $setupExtra += @('-RequireFreeGb', [string] $RequireFreeGb)
}
if ($SmallFiles) { $setupExtra += '-SmallFiles' }
# L10-13: setup-dev-db.ps1 без -Force відмовляється перестворювати базу без позначки Ecr_DevDb. Свою тимчасову
# базу цей скрипт уже перевірив за позначкою Ecr_Smoke_Temp ДО виклику (чужа база — Fail раніше), тож -Force тут безпечний.
$setupExtra += '-Force'
if ($PSBoundParameters.ContainsKey('StartupTimeoutSec')) {
    $setupExtra += @('-StartupTimeoutSec', [string] $StartupTimeoutSec)
}

# ⚠ Автентифікація SQL: інтегрована (як і раніше) або SQL-логін. Пароль —
# лише оточенням: `SQLCMDPASSWORD` для `sqlcmd` тут, `ECR_SQL_PASSWORD` для
# дочірнього `setup-dev-db.ps1` (аргументи процесу видно всім на агенті).
if ($Login) {
    if (-not $SqlPassword) { throw '-Login задано, а пароля немає: передай -SqlPassword або змінну ECR_SQL_PASSWORD.' }
    $env:SQLCMDPASSWORD = $SqlPassword
    $env:ECR_SQL_PASSWORD = $SqlPassword
    $sqlAuth = @('-U', $Login)
    $setupExtra += @('-Login', $Login)
}
else {
    $sqlAuth = @('-E')
}

# ⚠ Поза Windows: дочірній скрипт — `pwsh` (Windows PowerShell там немає),
# `-ExecutionPolicy` лише у Windows, `Start-Process -WindowStyle` не існує
# (той самий вибір, що й у `verify-all.ps1`).
$onWindows = $IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop'
$psExe = if ($onWindows) { 'powershell' } else { 'pwsh' }
$psPrefix = if ($onWindows) { @('-ExecutionPolicy', 'Bypass') } else { @() }

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$base = "http://localhost:$Port"
$password = 'Smoke-Bootstrap-2026!'
$step = 0

# ⚠ На наявній базі роль `SmokeOperator` і користувач `smoke` уже можуть
# існувати (попередній прогін), а записане значення — уже лежати в комірці.
# Тому імена й значення унікальні на прогін: повторне створення дало б 409, а
# «читання назад» знайшло б СТАРЕ число навіть тоді, коли запис не пройшов.
$roleCode = 'SmokeOperator'
$opIssued = 'Smk-Operator-2026!'
$opWork = 'Smk-Work-2026!'
$adminSession = $null
$operatorUserId = $null
$operatorName = 'smoke'
$writtenNumber = [decimal] 4242.42
$writtenText = 'наскрізна перевірка'
if ($ExistingDatabase) {
    $stamp = (Get-Date).ToString('yyMMddHHmmss')
    $roleCode = "SmokeOperator$stamp"
    $operatorName = "smoke$stamp"
    if ($WindowsAdmin) { $operatorName = "test-smoke-$stamp" }
    $writtenNumber = [decimal] ('{0}.{1:D2}' -f (Get-Random -Minimum 1000 -Maximum 9999), (Get-Random -Minimum 1 -Maximum 99))
    $writtenText = "наскрізна перевірка $stamp"

    if ($PSBoundParameters.ContainsKey('DataPath') -or $PSBoundParameters.ContainsKey('RequireFreeGb')) {
        Write-Host '-DataPath/-RequireFreeGb ігноруються: з -ExistingDatabase розгортання немає.' -ForegroundColor Yellow
    }
}

function Skip {
    param([string] $Name)

    $script:step++
    Write-Host ("  {0,2}. {1} — пропущено: наявна база" -f $script:step, $Name) -ForegroundColor DarkGray
}

function Step {
    param([string] $Name)

    $script:step++
    Write-Host ("  {0,2}. {1}" -f $script:step, $Name)
}

function Fail {
    param([string] $Message)

    throw "smoke: крок $script:step — $Message"
}

# ⚠ Власна сесія з cookie: застосунок працює на cookie-автентифікації, і
# без спільного контейнера кожен виклик був би анонімним.
$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession

function Call {
    param(
        [string] $Method,
        [string] $Path,
        $Body,
        [int[]] $Expect = @(200, 201, 204),
        [hashtable] $Headers
    )

    $arguments = @{
        Uri             = "$base$Path"
        Method          = $Method
        WebSession      = $session
        UseBasicParsing = $true
        TimeoutSec      = 120
    }

    if ($null -ne $Headers) { $arguments.Headers = $Headers }

    if ($null -ne $Body) {
        $arguments.ContentType = 'application/json; charset=utf-8'
        $arguments.Body = [System.Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 8 -Compress))
    }

    try {
        $response = Invoke-WebRequest @arguments
    }
    catch {
        $code = $_.Exception.Response.StatusCode.value__
        # ⚠ Тіло відмови (код помилки ECR-…) — без нього 422 нічого не пояснює; тіло не містить секретів.
        $detail = ''
        try {
            $reader = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())
            $detail = $reader.ReadToEnd()
            if ($detail.Length -gt 400) { $detail = $detail.Substring(0, 400) }
        }
        catch { }
        Fail "$Method $Path повернув $code, очікувалося $($Expect -join '/')$(if ($detail) { ': ' + $detail })"
    }

    if ($response.StatusCode -notin $Expect) {
        Fail "$Method $Path повернув $($response.StatusCode), очікувалося $($Expect -join '/')"
    }

    if ($response.Content) { return $response.Content | ConvertFrom-Json }

    return $null
}

if ($WindowsAdmin) {
    if (-not $ExistingDatabase) { Write-Error '-WindowsAdmin має сенс лише з -ExistingDatabase.'; exit 1 }

    # Випадкові паролі тимчасового акаунта: не лежать у скрипті й не повторюються між прогонами.
    function New-SmokePassword {
        $chars = (48..57) + (65..90) + (97..122) | ForEach-Object { [char] $_ }
        'Aa1-' + (-join (1..20 | ForEach-Object { $chars | Get-Random }))
    }
    $opIssued = New-SmokePassword
    $opWork = New-SmokePassword
}

Write-Host ''
Write-Host "Наскрізний сценарій на базі $Database" -ForegroundColor Cyan

# ── Розгортання ──────────────────────────────────────────────────────────
if ($ExistingDatabase) {
    # ⚠ Схему тут НЕ оновлюємо: це робить `setup-dev-db.ps1 -Upgrade` окремим
    # кроком, і його результат (міграції, скрипти, звіт сіду) мусить бути
    # видно окремо від результату сценарію. Лише складання: застосунок нижче
    # іде з `--no-build`, і без нього виконалася б попередня збірка.
    Step 'наявна база: без розгортання, лише складання дерева'
    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $exists = (& sqlcmd -S $Server @sqlAuth -C -b -h -1 -W -d master `
            -Q "SET NOCOUNT ON; SELECT CASE WHEN DB_ID('$Database') IS NULL THEN 0 ELSE 1 END;") `
            | Select-Object -Last 1
    }
    finally {
        $ErrorActionPreference = $previousEap
    }
    if ("$exists".Trim() -ne '1') { Fail "бази $Database на $Server немає, а -ExistingDatabase її не створює" }

    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & dotnet build (Join-Path $root 'Ecr.sln') -v q --nologo | Out-Null
    }
    finally {
        $ErrorActionPreference = $previousEap
    }
    if ($LASTEXITCODE -ne 0) { Fail 'складання не пройшло' }
}
else {
    Step 'чиста база і розгортання через sqlcmd'

    # ⛔ L10-13: маркер `Ecr_Smoke_Temp` нижче захищає лише фінальне прибирання, а
    # `setup-dev-db.ps1` безумовно ЗНИЩУЄ базу з цим іменем ще до маркера. Тому
    # `smoke.ps1 -Database EcrDev` стирав dev-базу на старті. Існуюча база без
    # нашого маркера — відмова ДО розгортання (стара тимчасова база, що має маркер,
    # перестворюється як і раніше).
    $previousEapGuard = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $foreign = (& sqlcmd -S $Server @sqlAuth -C -b -h -1 -W -d master `
            -Q "SET NOCOUNT ON; DECLARE @r int = 0; IF DB_ID(N'$Database') IS NOT NULL EXEC sp_executesql N'SELECT @r = CASE WHEN EXISTS (SELECT 1 FROM [$Database].sys.extended_properties WHERE class = 0 AND name = N''Ecr_Smoke_Temp'') THEN 0 ELSE 1 END', N'@r int OUTPUT', @r OUTPUT; SELECT @r;") `
            | Select-Object -Last 1
    }
    finally {
        $ErrorActionPreference = $previousEapGuard
    }
    if ($LASTEXITCODE -ne 0) { Fail "не вдалося перевірити, чи є база $Database на $Server" }
    if ("$foreign".Trim() -eq '1') {
        Fail "база $Database на $Server вже існує і не має позначки Ecr_Smoke_Temp (не наша тимчасова) - розгортання знищило б її. Задай інше -Database або прибери базу вручну."
    }

    # ⚠ `-Documents 1` не для обсягу, а заради СТРУКТУРИ ШАБЛОНУ: створити
    # аркуші, таблиці й колонки через API неможливо — структура приходить із
    # `tools/Ecr.Bootstrap.Excel`, який поки заглушка. Це відома межа сценарію, а
    # не спрощення: усе, що після структури, іде саме по HTTP.
    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        # ⚠ Вивід збирається, а не глушиться: при падінні його хвіст — єдина
        # причина, яку видно (в CI іншого доступу до стенда немає).
        $setupOutput = & $psExe @psPrefix -File (Join-Path $PSScriptRoot 'setup-dev-db.ps1') `
            -Server $Server -Database $Database -Documents 1 -BootstrapPassword $password @setupExtra 2>&1
    }
    finally {
        $ErrorActionPreference = $previousEap
    }
    if ($LASTEXITCODE -ne 0) {
        Write-Host (($setupOutput | Select-Object -Last 40) -join [Environment]::NewLine)
        Fail 'розгортання не пройшло'
    }

    # ⛔ Q-222 (аудит): без цієї позначки прибирання нижче видаляло б БУДЬ-ЯКУ
    # базу, названу в `-Database`, — включно з чиєюсь справжньою dev-базою
    # (`setup-dev-db.ps1` так само обслуговує персистентні бази розробників,
    # не лише одноразові). Той самий сторож, що вже в `e2e-stand.ps1`/
    # `br07-load-test.ps1`.
    $previousEapTag = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & sqlcmd -S $Server @sqlAuth -C -b -d $Database `
            -Q "EXEC sys.sp_addextendedproperty @name = N'Ecr_Smoke_Temp', @value = 1;" | Out-Null
    }
    finally {
        $ErrorActionPreference = $previousEapTag
    }
    if ($LASTEXITCODE -ne 0) { Fail 'не вдалося позначити тимчасову базу' }
}

$connection = if ($Login) {
    "Server=$Server;Database=$Database;User Id=$Login;Password=$SqlPassword;TrustServerCertificate=True"
}
else {
    "Server=$Server;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True"
}
# ⚠ Свіжий worktree не має `artifacts/` (каталог не в git): без нього ні лог застосунку, ні вивантаження книги не пишуться.
New-Item -ItemType Directory -Force (Join-Path $root 'artifacts') | Out-Null
$log = Join-Path $root 'artifacts/smoke.api.log'

$env:ECR_ConnectionStrings__Ecr = $connection
$env:ECR_Bootstrap__Password = $password
$env:ASPNETCORE_URLS = $base

# ⛔ Сценарій іде по HTTP, а cookie автентифікації типово позначена `Secure` і
# по HTTP не надсилається — вхід проходив би, а наступний виклик отримував 401.
# Це НЕ послаблення проду: змінна діє лише на цей тимчасовий процес.
$env:ECR_Auth__RequireHttps = 'false'

# ⛔ S11: процес іде без launch-профілю, тобто в Production, а там без
# сертифіката Data Protection застосунок не стартує. Одноразовий стенд — явна
# згода на незахищене кільце (тоді старт пише Critical, а db — Degraded).
$env:ECR_Auth__DataProtection__AllowUnprotectedKeys = 'true'

# ⛔ Порт має бути ВІЛЬНИЙ. Інакше `/health/live` відповість чужий застосунок, і весь сценарій (вхід, роль, акаунт,
# запис) піде в ЧУЖУ базу, а власний процес тихо не підніметься (інцидент 16.12: два прогони на порту іншого агента).
$busy = $null
try {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port)
    $listener.Start()
    $listener.Stop()
}
catch { $busy = $_.Exception.Message }
if ($busy) { Fail "порт $Port зайнятий (чужий процес): сценарій ішов би в чужий застосунок. Задай інший -Port." }

# ⚠ `-WindowsAdmin`: на localhost Negotiate іде через NTLM (Kerberos до `localhost` неможливий), а за умовчанням
# NTLM заборонено (PT-4, `Auth:Negotiate:AllowNtlm`): вхід давав би 401. Дозвіл діє лише на цей тимчасовий процес.
if ($WindowsAdmin) { $env:ECR_Auth__Negotiate__AllowNtlm = 'true' }

# fx-recalc-queue-mode-fail-closed: outside Development (no launch profile = Production) Jobs:Queue:Mode must be set,
# the shipped appsettings.json has no default. A one-off stand keeps the in-process Quartz queue unless the caller set one.
if (-not $env:ECR_Jobs__Queue__Mode) { $env:ECR_Jobs__Queue__Mode = 'Quartz' }

Step 'старт застосунку'
$startArgs = @{
    PassThru               = $true
    FilePath               = 'dotnet'
    ArgumentList           = "run --project `"$(Join-Path $root 'src/Ecr.Api')`" --no-build --no-launch-profile"
    RedirectStandardOutput = $log
    RedirectStandardError  = "$log.err"
}
if ($onWindows) { $startArgs.WindowStyle = 'Hidden' }
$api = Start-Process @startArgs

try {
    $ready = $false
    foreach ($i in 1..($StartupTimeoutSec * 2)) {
        Start-Sleep -Milliseconds 500
        if ($api.HasExited) { Fail "застосунок завершився з кодом $($api.ExitCode); лог: $log" }

        try {
            if ((Invoke-WebRequest -Uri "$base/health/live" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200) {
                $ready = $true
                break
            }
        }
        catch { }
    }

    if (-not $ready) { Fail "застосунок не піднявся; лог: $log" }

    # ── Первинне налаштування ────────────────────────────────────────────
    if ($WindowsAdmin) {
        Step 'вхід адміністратора Windows-обліковкою (bootstrap на копії live вимкнено)'
        try {
            Invoke-WebRequest -Uri "$base/api/v1/login/windows" -Method POST -UseDefaultCredentials `
                -WebSession $session -UseBasicParsing -TimeoutSec 120 | Out-Null
        }
        catch { Fail "POST /api/v1/login/windows повернув $($_.Exception.Response.StatusCode.value__): обліковка $env:USERNAME не є користувачем ECR з Security.ManageUsers/ManageRoles?" }
        Call GET '/api/v1/me' | Out-Null
        $adminSession = $session
        foreach ($skipped in 'зміна разового пароля', 'вхід новим паролем одразу після зміни') { Skip $skipped }
    }
    elseif ($ExistingDatabase) {
        # ⚠ Разовий пароль bootstrap змінено ще першим прогоном: вхід — чинним
        # паролем, і саме він доводить, що оновлення не зламало облікові записи.
        Step 'вхід bootstrap чинним паролем'
        # ⚠ Не $login: PowerShell не розрізняє регістр, і це був би параметр [string] $Login —
        # відповідь ставала рядком, а mustChangePassword — $null (зміна пароля мовчки пропускалась).
        $loginResult = Call POST '/api/v1/login/local' @{ userName = 'bootstrap'; password = $AdminPassword }
        Call GET '/api/v1/me' | Out-Null

        # ⚠ База після `setup-dev-db.ps1` без прогону smoke має bootstrap із разовим
        # паролем (`mustChangePassword`): усе, крім зміни пароля, дає 428. Тоді
        # змінюємо його, як у свіжому режимі.
        if ($loginResult.mustChangePassword) {
            Step 'зміна разового пароля'
            Call POST '/api/v1/auth/change-password' `
                @{ currentPassword = $AdminPassword; newPassword = 'Smoke-Real-2026!' } | Out-Null
            Step 'вхід новим паролем одразу після зміни'
            $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
            Call POST '/api/v1/login/local' @{ userName = 'bootstrap'; password = 'Smoke-Real-2026!' } | Out-Null
            Call GET '/api/v1/me' | Out-Null
        }
        else {
            Skip 'зміна разового пароля'
            Skip 'вхід новим паролем одразу після зміни'
        }
    }
    else {
        Step 'вхід bootstrap разовим паролем'
        Call POST '/api/v1/login/local' @{ userName = 'bootstrap'; password = $password } | Out-Null

        Step 'зміна разового пароля'
        Call POST '/api/v1/auth/change-password' `
            @{ currentPassword = $password; newPassword = 'Smoke-Real-2026!' } | Out-Null

        # ⛔ Вхід ОДРАЗУ після зміни: `A7-21` — кеш штампа тримав старе значення,
        # і застосунок виходив із сеансу, який щойно створив.
        Step 'вхід новим паролем одразу після зміни'
        $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
        Call POST '/api/v1/login/local' @{ userName = 'bootstrap'; password = 'Smoke-Real-2026!' } | Out-Null
        Call GET '/api/v1/me' | Out-Null
    }

    Step 'роль із небезпечними правами'
    # ✎ P-1124-3: права `Report.*` прибрано разом із кроком «зріз звітності».
    $permissionCodes = @(
        'Template.View', 'Template.Edit', 'Template.Publish',
        'Document.View', 'Document.Create', 'Document.Export',
        'Project.Manage', 'Period.Configure',
        'Calculation.View', 'Calculation.Publish', 'Calculation.Recalculate',
        'Security.ManageUsers', 'Security.ManageRoles', 'System.ViewHealth')

    # ⚠ Наявна база: аркуш, поданий попереднім прогоном, треба повернути в
    # роботу, а відкликати подання може лише його автор (`RecallSheetHandler`),
    # тобто не новий оператор. Тому — `Reopen`, окреме право зі своїм слідом.
    # ⚠ `Document.ViewAll`: проєкт копії live — у режимі власника, де оператор без нього не бачить чужих документів
    # (`P-1129-ACCESS`), і крок «документ за відкритий період» падав «документів немає».
    if ($ExistingDatabase) { $permissionCodes += @('Document.Reopen', 'Document.ViewAll') }

    Call POST '/api/v1/roles' @{
        code            = $roleCode
        nameL10n        = @{ en = 'Smoke operator' }
        permissionCodes = $permissionCodes
    } | Out-Null

    $roles = Call GET '/api/v1/roles'
    $roleId = ($roles | Where-Object { $_.code -eq $roleCode }).id
    if (-not $roleId) { Fail 'роль не створилася' }

    Step 'іменований користувач'
    $created = Call POST '/api/v1/users' @{
        userName        = $operatorName
        provider        = 'Local'
        sid             = $null
        displayName     = 'Smoke operator'
        initialPassword = $opIssued
        roleCodes       = @($roleCode)
    }
    $operatorUserId = $created.userId

    # ⚠ Далі все робить ОПЕРАТОР. Bootstrap має рівно два права (`D-121`): він
    # передає систему людям і більше нічого не вміє — спроба створити ним
    # проєкт дає 403, і це правильно.
    Step 'вхід оператором і зміна разового пароля'
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    Call POST '/api/v1/login/local' @{ userName = $operatorName; password = $opIssued } | Out-Null
    Call POST '/api/v1/auth/change-password' `
        @{ currentPassword = $opIssued; newPassword = $opWork } | Out-Null

    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    Call POST '/api/v1/login/local' @{ userName = $operatorName; password = $opWork } | Out-Null

    # ⛔ Без гранта перелік порожній для всіх, включно з власником усіх прав
    # (`A7-22`). Оператор має `Security.ManageRoles` і видає грант своїй ролі.
    Step 'ресурсний грант на проєкт'
    # ⛔ `If-Match` обов'язковий (без нього — 422): версія набору — `ETag`
    # відповіді GET, як це робить екран грантів.
    # ⚠ `Select-Object -First 1`: у PowerShell 7 заголовок — `string[]`, у 5.1 — рядок.
    $grantsVersion = (Invoke-WebRequest -Uri "$base/api/v1/roles/$roleId/grants" -WebSession $session -UseBasicParsing -TimeoutSec 120).Headers['ETag'] |
        Select-Object -First 1
    if (-not $grantsVersion) { Fail "GET /api/v1/roles/$roleId/grants не віддав ETag" }
    Call PUT "/api/v1/roles/$roleId/grants" @{
        grants = @(@{ resourceKind = 'Project'; resourceId = 1; level = 'Manage'; isDeny = $false })
    } -Headers @{ 'If-Match' = $grantsVersion } | Out-Null

    # ⚠ Грант прокручує штамп безпеки носіям ролі (`A7-23`) — сеанс треба
    # перевидати, як це зробить браузер, отримавши 401.
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    Call POST '/api/v1/login/local' @{ userName = $operatorName; password = $opWork } | Out-Null

    Step 'проєкт видно у переліку'
    $projects = Call GET '/api/v1/projects'
    if ($projects.items.Count -eq 0) { Fail 'перелік проєктів порожній: грант не діє' }

    $projectId = $projects.items[0].id

    Step 'календар періодів'
    $calendar = Call GET "/api/v1/projects/$projectId/periods"
    if ($calendar.periods.Count -eq 0) { Fail 'календар порожній' }

    # ⚠ Відкритий період шукається СЕРЕД ПОВЕРНУТИХ, а не задається числом:
    # інакше сценарій ламався б щороку в січні.
    $open = $calendar.periods | Where-Object { $_.state -eq 'Open' } | Select-Object -First 1
    if (-not $open) { Fail 'жодного відкритого періоду: стани не вирівняні (A7-24, A7-25)' }

    $periodKey = $open.periodKey

    Step "документ за відкритий період $periodKey"
    $documents = Call GET "/api/v1/documents?periodKey=$periodKey"
    if ($documents.items.Count -eq 0) { Fail 'документів немає' }

    $documentId = $documents.items[0].id

    # ⛔ Без екземплярів таблиць документ порожній назавжди (`A7-30`).
    Step 'таблиці документа'
    $tables = Call GET "/api/v1/documents/$documentId/tables?periodKey=$periodKey"
    if ($tables.Count -eq 0) { Fail 'у документа немає жодної таблиці' }

    $instance = $tables[10].tableInstanceId
    $docItem = $documents.items[0]
    $numCol = 'C2'
    $textCol = 'C1'
    $sheetTable = $tables[10]
    $submitSheetDefId = $tables[0].sheetDefId

    # ⚠ Наявна база (копія live): шаблони не мають колонок `C1`/`C2`, а `tables[10]` бувають порожніми чи лише
    # для читання. Тож приймач запису ШУКАЄМО за даними, без жодних кодів/ідентифікаторів: перший документ періоду
    # й таблиця, де є рядок, придатна для запису числова (Int/Decimal) і текстова (String) колонки без формули
    # й без заборони на комірку першого рядка.
    if ($ExistingDatabase) {
        Step 'пошук таблиці для запису (рядок, числова й текстова колонки без формули)'
        $found = $null
        $probes = 0
        :search foreach ($doc in @($documents.items)) {
            $docTables = @(Call GET "/api/v1/documents/$($doc.id)/tables?periodKey=$periodKey")
            foreach ($t in $docTables) {
                if ($probes -ge 80) { break search }
                $probes++
                # ⚠ Проба терпить відмову (немає доступу до таблиці, повільний великий зріз): це пошук, а не перевірка.
                $candidate = $null
                try {
                    $candidate = (Invoke-WebRequest -Uri "$base/api/v1/documents/$($doc.id)/tables/$($t.tableInstanceId)?periodKey=$periodKey" `
                        -WebSession $session -UseBasicParsing -TimeoutSec 90).Content | ConvertFrom-Json
                }
                catch { continue }
                if (@($candidate.rows).Count -eq 0) { continue }
                $denied = @()
                if ($candidate.cellPermissions) { $denied = @($candidate.cellPermissions.PSObject.Properties.Name) }
                $firstKey = $candidate.rows[0].rowKey
                $writable = @($candidate.columns | Where-Object {
                    -not $_.isReadOnly -and -not $_.expression -and -not $_.lookupRegistryDefId -and -not $_.calculatedBy `
                        -and ($denied -notcontains "${firstKey}:$($_.code)") })
                # Decimal — раніше за Int: ціле не бере дробового значення, яке пишемо.
                $num = $writable | Where-Object { $_.dataType -in @('Decimal', '2') } | Select-Object -First 1
                if (-not $num) { $num = $writable | Where-Object { $_.dataType -in @('Int', '1') } | Select-Object -First 1 }
                $txt = $writable | Where-Object { $_.dataType -in @('String', '0') } | Select-Object -First 1
                if ($num -and $txt) {
                    $found = @{ doc = $doc; table = $t; num = $num.code; numInt = ($num.dataType -in @('Int', '1')); txt = $txt.code; tables = $docTables }
                    break search
                }
            }
        }
        if (-not $found) { Fail "серед $probes таблиць документів періоду $periodKey немає жодної з рядком і придатними числовою та текстовою колонками" }

        $docItem = $found.doc
        $documentId = $docItem.id
        $tables = $found.tables
        $sheetTable = $found.table
        $instance = $found.table.tableInstanceId
        $numCol = $found.num
        if ($found.numInt) { $writtenNumber = [decimal] [math]::Truncate($writtenNumber) }
        $textCol = $found.txt
        $submitSheetDefId = $found.table.sheetDefId
        Write-Host "      документ $documentId, таблиця $($found.table.tableInstanceId): числова $numCol, текстова $textCol"
    }

    # ⚠ Наявна база: аркуш міг бути поданий попереднім прогоном, і тоді запис
    # і подання нижче дали б відмову стану, а не перевірку оновлення. Стан —
    # з `sheetStates` документа за КОДОМ аркуша, як це робить екран документа.
    if ($ExistingDatabase) {
        Step 'повернення поданих аркушів у роботу (Document.Reopen)'
        $states = $docItem.sheetStates
        $reopened = 0
        foreach ($sheet in @($sheetTable, $tables[0]) | Sort-Object sheetDefId -Unique) {
            $state = $null
            if ($states) { $state = $states.($sheet.sheetCode) }
            if ($state -in @('Submitted', 'Approved')) {
                Call POST "/api/v1/documents/$documentId/reopen" @{
                    sheetDefId = $sheet.sheetDefId
                    periodKey  = $periodKey
                    reason     = "smoke -ExistingDatabase $stamp"
                } | Out-Null
                $reopened++
            }
        }
        Write-Host "      повернуто аркушів: $reopened"
    }

    Step 'зріз таблиці'
    $slice = Call GET "/api/v1/documents/$documentId/tables/$instance`?periodKey=$periodKey"
    if ($slice.rows.Count -eq 0) { Fail 'у зрізі немає рядків' }

    $row = $slice.rows[0]

    Step 'запис комірок через HTTP'
    # `expected` - the value this script has just read. In a table with months in columns a cell of another month or of the whole year lies
    # in another month's row, and since #1473 the server refuses it without the value read (409 ECR-CELL-0409, reloadPage).
    Call PATCH "/api/v1/documents/$documentId/cells" @{
        tableInstanceId = $instance
        periodKey       = $periodKey
        origin          = 'UserEdit'
        rows            = @(@{
            rowKey      = $row.rowKey
            baseVersion = $row.rowVersion
            cells       = @(
                @{ columnCode = $numCol; value = $writtenNumber; expected = @{ value = $row.cells.$numCol } },
                @{ columnCode = $textCol; value = $writtenText; expected = @{ value = $row.cells.$textCol } })
        })
    } | Out-Null

    # ⛔ Читання назад: число мусить лишитися ЧИСЛОМ (`A7-01`), а лягти саме в
    # ту таблицю, куди писали (`A7-27`).
    #
    # ⚠ На дроті воно тепер РЯДКОМ (`D-30`): JSON-число на клієнті проходить
    # через `JSON.parse` і втрачає знаки за межею IEEE-754. Тому звіряється
    # ЗНАЧЕННЯ, а не текст — «4242.4200000000» несе масштаб колонки
    # `decimal(28,10)` і рівне тому, що записали.
    Step 'читання назад'
    $after = Call GET "/api/v1/documents/$documentId/tables/$instance`?periodKey=$periodKey"
    $written = ($after.rows | Where-Object { $_.rowKey -eq $row.rowKey }).cells.$numCol

    if ([decimal] $written -ne $writtenNumber) { Fail "прочитано '$written' замість $writtenNumber" }

    # ⛔ Перерахунок і ЧЕКАННЯ КІНЦЕВОГО СТАНУ, а не самого лише `202`. Задача
    # ставилася в чергу з payload, що губив `ProjectId`, і `SaveChangesAsync`
    # на створенні `CalculationRun` падав до `try`: `catch`, який мав
    # позначити `Failed`, не спрацьовував, і задача лишалася `Running`
    # назавжди без жодного видимого сліду (директива №09 §1.3, `S-25`; `W3`).
    Step 'перерахунок і очікування кінцевого стану'
    $recalc = Call POST "/api/v1/documents/$documentId/recalculate" @{ periodKey = $periodKey } -Expect @(202)

    $recalcState = $null
    foreach ($i in 1..120) {
        Start-Sleep -Milliseconds 500
        $recalcStatus = Call GET "/api/v1/jobs/$($recalc.jobId)"
        $recalcState = $recalcStatus.state
        if ($recalcState -in @('Succeeded', 'Failed')) { break }
    }

    if ($recalcState -ne 'Succeeded') { Fail "перерахунок завершився станом '$recalcState': $($recalcStatus.error)" }

    # ⛔ Валідація мусить повернути ТОЙ САМИЙ період. `A7-28`: сервер читав його
    # не звідти, отримував нуль і відповідав «помилок немає», нічого не
    # перевіривши.
    Step 'валідація за той самий період'
    $validation = Call POST "/api/v1/documents/$documentId/validate" @{ periodKey = $periodKey }
    if ($validation.periodKey -ne $periodKey) {
        Fail "валідація повернула період $($validation.periodKey) замість $periodKey"
    }

    Step 'подання аркуша'
    # ✎ perf-live-doc96 (smoke CI 48158453085, той самий серверний код, що й зелений 48144885490): сервер сам ставить
    # автоперерахунки місяців того самого документа (`…-auto`, черга FIFO документа); поки хоч один живий, подання
    # справедливо відмовляє `ECR-SUB-4221` (власний перерахунок не завершено). Крок 17 чекає лише СВОЮ задачу — тож тут
    # чекаємо, як людина на чип «Recalculating…», доки `calc-status` не покаже жодної задачі документа (≤ 60 с).
    $calcActive = $null
    foreach ($i in 1..120) {
        $calcStatus = Call GET "/api/v1/documents/$documentId/calc-status?periodKey=$periodKey"
        $calcActive = @($calcStatus.activeJobs).Count
        if ($calcActive -eq 0) { break }
        Start-Sleep -Milliseconds 500
    }

    if ($calcActive -ne 0) { Fail "за 60 с лишилось $calcActive живих задач перерахунку документа — подання відмовило б ECR-SUB-4221" }

    # ⚠ Наявна база: шаблон документа може працювати БЕЗ подання й погодження (`workflowDisabled`, ECR-SUB-4221):
    # значення йдуть у звітність одразу, тож подання там не існує — це не дефект. Так відмовляє лише цей ключ.
    $submitBody = @{ sheetDefId = $submitSheetDefId; periodKey = $periodKey }
    $submitSkipped = $false
    if ($ExistingDatabase) {
        try {
            Invoke-WebRequest -Uri "$base/api/v1/documents/$documentId/submit" -Method POST -WebSession $session -UseBasicParsing `
                -TimeoutSec 120 -ContentType 'application/json; charset=utf-8' `
                -Body ([System.Text.Encoding]::UTF8.GetBytes(($submitBody | ConvertTo-Json -Compress))) | Out-Null
        }
        catch {
            $submitCode = $_.Exception.Response.StatusCode.value__
            $submitText = ''
            try { $submitText = (New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())).ReadToEnd() } catch { }
            if ($submitCode -eq 422 -and $submitText -match 'ECR-SUB-4221\.workflowDisabled') {
                $submitSkipped = $true
                Write-Host '      шаблон без подання й погодження (workflowDisabled): подання пропущено' -ForegroundColor DarkGray
            }
            else { Fail "POST /api/v1/documents/$documentId/submit повернув ${submitCode}: $submitText" }
        }
    }
    else {
        Call POST "/api/v1/documents/$documentId/submit" $submitBody | Out-Null
    }

    Step 'експорт у чергу'
    $job = Call POST "/api/v1/documents/$documentId/export" @{
        includeFormulas = $true
        includeStyles   = $true
        language        = 'en'
        periodKey       = $periodKey
    } -Expect @(202)

    $state = $null
    foreach ($i in 1..120) {
        Start-Sleep -Milliseconds 500
        $status = Call GET "/api/v1/jobs/$($job.jobId)"
        $state = $status.state
        if ($state -in @('Succeeded', 'Failed')) { break }
    }

    if ($state -ne 'Succeeded') { Fail "експорт завершився станом '$state': $($status.error)" }

    Step 'вивантаження книги'
    $book = Join-Path $root 'artifacts/smoke-book.xlsx'
    Invoke-WebRequest -Uri "$base/api/v1/documents/$documentId/export/$($status.message)" `
        -WebSession $session -UseBasicParsing -OutFile $book | Out-Null

    # ⛔ Книгу ВІДКРИВАЄМО. Порожня книга виглядає як успіх — саме так `A7-29`
    # дожив до реального обсягу, а до нього експорт віддавав аркуш без жодної
    # комірки.
    # ⛔ Книгу РОЗБИРАЄМО. Порожня книга виглядає як успіх — саме так `A7-29`
    # дожив до реального обсягу: експорт віддавав аркуш без жодної комірки, а
    # задача звітувала «Succeeded».
    #
    # ⚠ Через zip, а не ClosedXML: цей скрипт виконує Windows PowerShell 5.1 на
    # .NET Framework, і збірку під .NET 10 він не завантажить. Формат `.xlsx`
    # і є zip — розбирати його тут чесніше, ніж тягнути другий рантайм.
    Step 'книга розбирається і містить введене значення'
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $archive = [System.IO.Compression.ZipFile]::OpenRead($book)
    try {
        function Read-Entry {
            param([string] $Name)

            $entry = $archive.Entries | Where-Object { $_.FullName -eq $Name }
            if (-not $entry) { return '' }

            $stream = $entry.Open()
            try {
                $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
                try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
            }
            finally { $stream.Dispose() }
        }

        $sheets = @($archive.Entries | Where-Object { $_.FullName -like 'xl/worksheets/*.xml' })
        if ($sheets.Count -eq 0) { Fail 'у книзі немає жодного аркуша' }

        # ⚠ Елементи з префіксом простору імен (`<x:c `), а не `<c `: ClosedXML
        # пише саме так, і наївний пошук дав би нуль на цілком коректній книзі.
        $cells = 0
        foreach ($sheet in $sheets) {
            $cells += ([regex]::Matches((Read-Entry $sheet.FullName), '<x:c ')).Count
        }

        if ($cells -lt 2) { Fail "у книзі $cells комірок" }

        $strings = Read-Entry 'xl/sharedStrings.xml'
        if ($strings -notmatch [regex]::Escape($writtenText)) {
            Fail 'у книзі немає введеного значення'
        }

        Write-Host "      комірок у книзі: $cells"
    }
    finally {
        $archive.Dispose()
    }

    # ✎ P-1124-3 (D-NEW): кроки «побудова зрізу звіту» і «книга зрізу» прибрано разом зі зрізами звітності
    # (звітність — SSRS над сирим шаром rpt.*).

    Write-Host ''
    Write-Host 'Наскрізний сценарій пройдено.' -ForegroundColor Green
}
finally {
    # Тимчасовий акаунт `-WindowsAdmin` вимикається штатним блокуванням (best-effort, поки API ще живе).
    if ($WindowsAdmin -and $operatorUserId -and $adminSession -and $api -and -not $api.HasExited) {
        try {
            Invoke-WebRequest -Uri "$base/api/v1/users/$operatorUserId/lock" -Method POST -WebSession $adminSession `
                -UseBasicParsing -TimeoutSec 60 -ContentType 'application/json; charset=utf-8' `
                -Body ([System.Text.Encoding]::UTF8.GetBytes('{"reason":"smoke temp account finished"}')) | Out-Null
            Write-Host "      тимчасовий акаунт $operatorName заблоковано"
        }
        catch { Write-Warning "акаунт $operatorName НЕ заблоковано (id $operatorUserId): заблокуй вручну" }
    }

    if ($api -and -not $api.HasExited) {
        # ⚠ Дерево процесів (.NET Core): інакше `Ecr.Api` під `dotnet run`
        # переживає сценарій. У Windows PowerShell 5.1 такого перевантаження немає.
        if ($PSVersionTable.PSEdition -eq 'Desktop') { $api.Kill() } else { $api.Kill($true) }
        $api.WaitForExit()
    }

    # ⛔ Q-222 (аудит): видаляється ЛИШЕ база з власною позначкою
    # (Ecr_Smoke_Temp, вище) — без цієї умови скрипт знищував би будь-що,
    # назване в `-Database`. Два простих запити замість одного складеного:
    # питання «чи існує» — до `master`, «чи моя» — до самої бази.
    $previousEapExists = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $exists = (& sqlcmd -S $Server @sqlAuth -C -b -h -1 -W -d master `
            -Q "SET NOCOUNT ON; SELECT CASE WHEN DB_ID('$Database') IS NULL THEN 0 ELSE 1 END;") `
            | Select-Object -Last 1
    }
    finally {
        $ErrorActionPreference = $previousEapExists
    }

    # ⛔ `-ExistingDatabase`: база чужа за визначенням — навіть якщо на ній
    # лишилася позначка `Ecr_Smoke_Temp` від прогону, що її колись створив.
    if ($exists -eq '1' -and -not $ExistingDatabase) {
        $previousEapMine = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $mine = (& sqlcmd -S $Server @sqlAuth -C -b -h -1 -W -d $Database `
                -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_Smoke_Temp';") `
                | Select-Object -Last 1
        }
        finally {
            $ErrorActionPreference = $previousEapMine
        }

        if ($mine -eq '1') {
            $previousEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                & sqlcmd -S $Server @sqlAuth -C -b -Q "ALTER DATABASE [$Database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$Database];" | Out-Null
            }
            finally {
                $ErrorActionPreference = $previousEap
            }
        }
    }
}
