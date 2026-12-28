<#
.SYNOPSIS
    Готує базу розробника: схема, скрипти, seed і (за бажанням) дані.

.DESCRIPTION
    Скрипт закриває розрив, на який наштовхується кожен, хто вперше тисне F5:
    рядок підключення береться **зі змінної оточення** і в `appsettings.json`
    його немає навмисно (`D-11`, ФВ-6.11). Застосунок при цьому не «мовчки не
    працює», а зупиняється з поясненням — але бази від цього не з'являється.

    Порядок дослівно повторює `09-commands.md` §3 і той самий, яким ставиться
    прод: `01` → `02` → міграції → `11` → `07` → решта. Через `sqlcmd`, тобто
    тим самим клієнтом, що й DBA (`P-17`).

    ⚠ Скрипт ВИДАЛЯЄ базу з указаним іменем і створює її наново. Ім'я за
    замовчуванням — `EcrDev`, а не `Ecr`: сплутати базу розробника з робочою
    не має бути можливості через одну неуважність.

.PARAMETER Server
    Екземпляр SQL Server.

.PARAMETER Database
    Ім'я бази розробника.

.PARAMETER Documents
    Скільки синтетичних документів згенерувати (0 — не генерувати).
    Один документ — це ~90 таблиць × 12 періодів, тобто ~1.7 млн комірок.

.PARAMETER Upgrade
    Оновити НАЯВНУ базу, а не створити нову — те, що робить замовник при
    кожному оновленні (CLAUDE.md, «✎ 2026-09-29: перевірка ОНОВЛЕННЯ»).
    Без `DROP`/`CREATE`: база мусить існувати, інакше зупинка. Далі те саме,
    що й `deploy-ecr.ps1` без `-FirstDeployment`: ідемпотентний скрипт
    міграцій і `Sql/*.sql` у тому самому порядку (`$scripts` нижче), без
    `14-agent-jobs.sql`; потім один старт застосунку, щоб він виконав
    `09-seed.sql` поверх живих даних. Bootstrap не створюється (він уже є),
    синтетичні документи не генеруються (`-Documents` ігнорується).

.PARAMETER Login
    SQL-логін замість інтегрованої автентифікації (`sqlcmd -U`, `User Id=` у
    рядку підключення). Потрібен там, де Windows-автентифікації немає: SQL
    Server у Linux-контейнері CI (`.github/workflows/smoke.yml`). Не задано —
    поведінка рівно та сама, що й до появи параметра (`-E`,
    `Trusted_Connection=True`).

.PARAMETER Password
    Пароль до `Login`. Умовчання — змінна `ECR_SQL_PASSWORD`. До `sqlcmd` іде
    через `SQLCMDPASSWORD`, а НЕ аргументом `-P` (той самий патерн, що й у
    `verify-sql-scripts.ps1`).

.PARAMETER SmallFiles
    Поставити позначку `Ecr_SmallFiles` одразу після `CREATE DATABASE`, тобто
    ДО `01-filegroups.sql`: файлові групи по 64 МБ замість 14 ГБ на
    Developer/Enterprise. Для одноразових стендів (CI-раннер має ~14 ГБ
    вільного). Продуктивна поведінка без перемикача не змінюється.

.PARAMETER Force
    Дозволити ЗНИЩИТИ наявну базу `-Database`, яка не має позначки `Ecr_DevDb`
    (її ставить цей самий скрипт одразу після `CREATE DATABASE`). Без перемикача
    така база — відмова ДО `DROP`: `setup-dev-db.ps1 -Database <робоча база>` не
    повинен стирати нічого, що створив не він (L10-13). Створені раніше за позначку
    бази перестворюються з `-Force` один раз; далі позначка є. `smoke.ps1` і
    `e2e-stand.ps1` передають `-Force` самі: свою тимчасову базу вони вже перевірили
    за власною позначкою (`Ecr_Smoke_Temp`/`Ecr_E2E_Temp`) до виклику цього скрипту.

.PARAMETER Collation
    Collation of a NEW database (`-Upgrade` leaves the one it has). Default SQL_Latin1_General_CP1_CI_AS.

.PARAMETER StartupTimeoutSec
    Скільки чекати `/health/live` застосунку на старті із сідом (з `-Upgrade` - кінця процесу). Умовчання 60 с
    (як і раніше); холодному CI-раннеру дають більше параметром.

.EXAMPLE
    powershell -File tools/setup-dev-db.ps1
    powershell -File tools/setup-dev-db.ps1 -Documents 0
    powershell -File tools/setup-dev-db.ps1 -Server localhost -Database EcrUpgrade -Upgrade
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost\SQLEXPRESS',
    [string] $Database = 'EcrDev',
    [int] $Documents = 1,

    # ⚠ Пароль bootstrap задається ПАРАМЕТРОМ, бо він діє лише на першому
    # старті (`D-115`): запис уже існує → змінна ігнорується. Скрипт, що
    # викликає цей, мусить знати той самий пароль, інакше не увійде.
    # Умовчання — вигадане, лише для тестових баз; іншого місця, де воно записане, немає:
    # хто піднімає базу без цього параметра, бере пароль із виводу скрипта (ECR_Bootstrap__Password).
    [string] $BootstrapPassword = 'Invented-Test-Default-0000!',

    # ⚠ Куди класти файли бази. Порожній рядок — типовий каталог інстансу
    # (поведінка до 2026-09-18). Умовчання нижче обирається за наявністю
    # диска: на машині розробки це `H:`, бо типовий каталог інстансу тут
    # лежить на носії, який стенди вибирають до нуля — кожна база важить
    # 14 ГБ (`01-filegroups.sql`, коментар про Developer Edition).
    #
    # ⛔ Це рішення РОЗГОРТАННЯ, а не схеми: у замовника каталог свій, і
    # жодного шляху в `Sql/*.sql` не зашито (`Q-029`).
    [string] $DataPath = $(if (Test-Path 'H:\') { 'H:\EcrData' } else { '' }),

    # ⚠ Скільки вільного місця вимагати на диску даних. `-1` — обчислити за
    # профілем файлових груп (див. `Get-RequiredFreeGb` нижче); `0` — не
    # перевіряти взагалі. Параметр існує не заради тесту самої перевірки, а
    # тому, що профіль задають ПІСЛЯ створення бази (позначка
    # `Ecr_SmallFiles`), і той, хто знає свій профіль, знає число краще.
    [double] $RequireFreeGb = -1,

    # ⚠ Оновлення наявної бази (див. `.PARAMETER Upgrade`). Без перемикача
    # поведінка рівно та сама, що й до його появи.
    [switch] $Upgrade,

    # Folder of an ALREADY PUBLISHED API (Ecr.Api.dll inside). Only with -Upgrade: the seed is run by that build, nothing is
    # compiled here and no `dotnet ef` runs - the database must have no pending migration (checked below). Used by
    # tools/live/Deploy-Live.ps1, so that nothing is built while the stand is down.
    [string] $PrebuiltApp = '',

    # AN-10 (D-265): довірений акаунт, якому видається роль `ecr_viewer`
    # («бачить усе», лише читання). Порожньо — роль лишається порожньою.
    # Це НЕ акаунт служби застосунку (див. 05-rpt-views.sql).
    [string] $ViewerAccount,

    # Див. `.PARAMETER Login`/`Password`/`SmallFiles`/`StartupTimeoutSec`. Без
    # них поведінка рівно та сама, що й до їх появи.
    [string] $Login,
    [string] $Password = $env:ECR_SQL_PASSWORD,
    [switch] $SmallFiles,
    [int] $StartupTimeoutSec = 60,

    # ⛔ Порт застосунку, який цей скрипт піднімає заради сіду. 0 (типово) — вільний
    # порт із приватного діапазону 5300–5999 обирається в момент запуску. Фіксований
    # порт (раніше зашитий в скрипті) приймав `/health/live` ЧУЖОГО `Ecr.Api` за свій і хибно
    # звітував «seed виконано» (інцидент 13.10). Зайнятий порт — відмова з PID власника.
    [ValidateRange(0, 65535)]
    [int] $AppPort = 0,

    # The collation is chosen, not taken from the server. The default is the one of databases created without COLLATE (stands,
    # and customers who created the base by hand); the product's reference is the other one (02a, 1.0). The smoke test and the
    # browser tests run on this database, so they see plans the tests on the reference collation do not.
    [ValidateSet('SQL_Latin1_General_CP1_CI_AS', 'Latin1_General_100_CI_AS_SC')]
    [string] $Collation = 'SQL_Latin1_General_CP1_CI_AS',

    # L10-13: див. `.PARAMETER Force`. Без нього наявна база без позначки `Ecr_DevDb` не видаляється.
    [switch] $Force
)

$ErrorActionPreference = 'Stop'

# ⛔ Q-217: PowerShell перетворює запис нативної команди в stderr на
# помилку, і $ErrorActionPreference = 'Stop' зупиняє скрипт на ньому
# незалежно від коду виходу (не про $PSNativeCommandUseErrorActionPreference
# — та за замовчуванням і так $false). Єдине надійне джерело істини —
# фактичний код виходу.
function Invoke-NativeStep {
    param(
        [Parameter(Mandatory)] [string] $Description,
        [Parameter(Mandatory)] [scriptblock] $Command
    )

    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Command
    }
    finally {
        $ErrorActionPreference = $previous
    }

    if ($LASTEXITCODE) {
        throw "$Description завершився з кодом $LASTEXITCODE"
    }
}

if ($null -eq (Get-Command sqlcmd -ErrorAction SilentlyContinue)) {
    Write-Error 'sqlcmd не знайдено. Саме ним виконується розгортання.'
}

$root = Split-Path -Parent $PSScriptRoot
$sql = Join-Path $root 'src/Ecr.Infrastructure/Persistence/Sql'
$artifacts = Join-Path $root 'artifacts'
$migration = Join-Path $artifacts 'migration.sql'

# ⚠ Автентифікація: інтегрована (як і раніше) або SQL-логін (`-Login`). Пароль
# іде оточенням `SQLCMDPASSWORD`: `-P` поклав би його в командний рядок, який
# на агенті читає будь-який процес.
if ($Login) {
    if (-not $Password) { throw '-Login задано, а пароля немає: передай -Password або змінну ECR_SQL_PASSWORD.' }
    $env:SQLCMDPASSWORD = $Password
    $sqlAuth = @('-U', $Login)
    $connection = "Server=$Server;Database=$Database;User Id=$Login;Password=$Password;TrustServerCertificate=True"
}
else {
    $sqlAuth = @('-E')
    $connection = "Server=$Server;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True"
}

# ⚠ Поза Windows (`pwsh` на Linux) `Start-Process -WindowStyle` не існує, а
# `Process.Kill()` без дерева лишає живим дочірній `Ecr.Api` під `dotnet run`.
$onWindows = $IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop'

function Invoke-Sql {
    param([string] $Db, [string] $Query, [string] $File)

    $arguments = @('-S', $Server) + $sqlAuth + @('-C', '-b', '-I', '-d', $Db)
    # ⛔ `-f i:65001`: Sql/*.sql — UTF-8 без BOM, інакше кирилиця в THROW стає «Ð…».
    if ($File) { $arguments += @('-f', 'i:65001', '-i', $File) } else { $arguments += @('-Q', $Query) }

    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        # ⛔ Вивід ЗБИРАЄТЬСЯ, а не глушиться в `Out-Null`. Доти відмова
        # виглядала як «sqlcmd повернув 1 на 01-filegroups.sql» — код без
        # причини. 2026-09-18 за цим рядком ховалося
        # `Msg 5149 ... operating system error 112 (There is not enough space
        # on the disk.)`, і три прогони стенда поспіль прочиталися як дефект
        # розгортання, хоча бракувало місця на диску даних SQL Server.
        #
        # ⚠ На успіху вивід так само не показується (його багато й він ні про
        # що), тож звичний прогін не змінюється — змінюється лише те, що видно
        # при падінні.
        $output = & sqlcmd @arguments 2>&1
    }
    finally {
        $ErrorActionPreference = $previousEap
    }
    if ($LASTEXITCODE -ne 0) {
        # ⚠ Останні рядки, а не весь вивід: `sqlcmd` друкує попередження про
        # зіставлення на кожен файл, і справжня помилка йде в кінці.
        $tail = ($output | Select-Object -Last 12) -join [Environment]::NewLine

        throw "sqlcmd повернув $LASTEXITCODE на $(if ($File) { $File } else { $Query })" `
            + [Environment]::NewLine + $tail
    }
}

function Invoke-Script {
    param([string] $Name)

    $path = Join-Path $sql $Name
    if (-not (Test-Path $path)) { throw "Немає ${path}." }

    Write-Host "  $Name"
    Invoke-Sql -Db $Database -File $path
}

# ⛔ Вільне місце перевіряється ПЕРШИМ — раніше за `dotnet ef`, раніше за
# `CREATE DATABASE`. Причина не в акуратності, а в тому, що брак місця тут
# **не схожий на брак місця**. 2026-09-18 стенди вибрали диск даних до
# 0.15 ГБ із 293, і та сама причина дала три різні «дефекти продукту»:
#
#   1. `sqlcmd` віддав `Msg 5149 … operating system error 112 (There is not
#      enough space on the disk.)`, а назовні поїхало «крок 1 — розгортання
#      не пройшло»;
#   2. заміри гейта спотворилися втричі (читання p95 642 мс проти 240);
#   3. `keyboardPath.spec.ts` тричі поспіль дав «кільце фокуса невидиме —
#      різниця 0.00 %», і це читалося як детермінована зв'язаність наборів,
#      хоча зонд усередині виміру показував, що кільце намальоване.
#
# На третій із них пішли години, і жоден із трьох не вказував на диск. Один
# рядок на старті коштує дешевше за будь-яку з тих гіпотез.
#
# ⚠ Міряється диск КЛІЄНТА. Для віддаленого інстансу це була б неправда, тож
# там перевірка мовчки пропускається — краще не перевірити, ніж збрехати.
function Get-RequiredFreeGb {
    # Повний профіль `01-filegroups.sql`: 4096 + 4096 + 4096 + 2048 МБ файлів
    # груп = 14 ГБ, плюс `.mdf`/`.ldf` і запас на приріст під час прогону.
    # Зменшений профіль (Express або позначка `Ecr_SmallFiles`) — 4 × 64 МБ.
    #
    # ⚠ Позначку `Ecr_SmallFiles` тут знати НЕМОЖЛИВО: вона ставиться на вже
    # створену базу. Тому за нею не вгадуємо — беремо повний профіль і
    # називаємо це в повідомленні, щоб число можна було перевірити.
    if ($SmallFiles) { return 1.0 }   # позначка `Ecr_SmallFiles` ставиться цим же скриптом

    $edition = (& sqlcmd -S $Server @sqlAuth -C -b -h -1 -W `
            -Q "SET NOCOUNT ON; SELECT CAST(SERVERPROPERTY('EngineEdition') AS int);" 2>&1 |
        Where-Object { $_ -match '^\s*\d+\s*$' } | Select-Object -First 1)

    if ($LASTEXITCODE -eq 0 -and "$edition".Trim() -eq '4') { return 1.0 }   # 4 = Express

    return 15.5
}

$serverHost = ($Server -split '\\')[0]
$isLocalServer = $serverHost -in @('localhost', '.', '(local)', '127.0.0.1', $env:COMPUTERNAME)

if ($isLocalServer) {
    # ⚠ `-Upgrade` без явного `-RequireFreeGb` не перевіряє місце: 14 ГБ —
    # це початковий розмір файлів груп, які `01-filegroups.sql` створює на
    # ПОРОЖНІЙ базі; на наявній файли вже є, і оновлення їх не виділяє.
    # Вимагати 15.5 ГБ тут означало б зупиняти оновлення стенда через місце,
    # якого воно не займе. Хто знає свій приріст — задає `-RequireFreeGb`.
    if ($RequireFreeGb -ge 0) { $needGb = [double] $RequireFreeGb }
    elseif ($Upgrade) { $needGb = 0 }
    else { $needGb = Get-RequiredFreeGb }

    if ($needGb -gt 0) {
        # Куди насправді ляжуть файли: наш `-DataPath`, інакше типовий каталог
        # інстансу — його знає лише сервер, тому питаємо сервер, а не вгадуємо.
        $target = $DataPath
        if (-not $target) {
            $target = (& sqlcmd -S $Server @sqlAuth -C -b -h -1 -W `
                    -Q "SET NOCOUNT ON; SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260));" 2>&1 |
                Where-Object { $_ -match ':' } | Select-Object -First 1)
        }

        $drive = $null
        if ($target) { $drive = (Split-Path -Qualifier "$target".Trim()).TrimEnd(':') }

        if ($drive) {
            $free = (Get-PSDrive -Name $drive -ErrorAction SilentlyContinue).Free
            if ($null -ne $free) {
                $freeGb = [math]::Round($free / 1GB, 1)
                Write-Host ("Диск даних {0}: вільно {1} ГБ, потрібно {2} ГБ" -f $drive, $freeGb, $needGb)

                if ($freeGb -lt $needGb) {
                    throw @"
Замало місця на диску даних SQL Server ${drive}: вільно $freeGb ГБ, потрібно $needGb ГБ.

Це НЕ дефект розгортання і не дефект продукту. Без цієї перевірки далі було б
'sqlcmd повернув 1 на 01-filegroups.sql' (насправді Msg 5149, operating system
error 112), а прогони на такому стенді ще й дали б спотворені заміри.

Що робити:
  * прибрати бази тестів (їх відтворює SqlServerFixture, нічого цінного немає):
    sqlcmd -S $Server -E -Q "SELECT name FROM sys.databases WHERE name LIKE 'EcrTest[_]%';"
  * прибрати стенди, що лишилися від обірваних прогонів (кожен ~14 ГБ);
  * або вказати інший диск: -DataPath <шлях>;
  * або, якщо профіль буде зменшений, зняти перевірку: -RequireFreeGb 0.
"@
                }
            }
        }
    }
}

# ⛔ `-Upgrade` оновлює ЛИШЕ наявну базу — перевірка до `dotnet ef`, щоб
# описка в імені не коштувала хвилини генерації. Створювати базу тут не можна
# навмисно: «оновлення», що мовчки створило порожню базу, дало б зелений
# прогін без жодних живих даних — тобто перевірило б не те.
if ($Upgrade) {
    # ⛔ Вивід спершу ЗБИРАЄТЬСЯ, і лише потім фільтрується. `Select-Object
    # -First 1` прямо в конвеєрі з `sqlcmd` зупиняє конвеєр і обриває сам
    # процес — `$LASTEXITCODE` тоді -1 на цілком успішному запиті (так і
    # впало друге поспіль `-Upgrade` на EcrUpgrade, хоча перше пройшло).
    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $dbOutput = & sqlcmd -S $Server @sqlAuth -C -b -h -1 -W -d master `
            -Q "SET NOCOUNT ON; SELECT CASE WHEN DB_ID('$Database') IS NULL THEN 0 ELSE 1 END;" 2>&1
        $dbExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousEap
    }
    $dbExists = $dbOutput | Where-Object { "$_" -match '^\s*[01]\s*$' } | Select-Object -First 1

    if ($dbExitCode -ne 0) {
        throw "Не вдалося запитати $Server про базу $Database (sqlcmd повернув $dbExitCode): $($dbOutput -join ' ')"
    }
    if ("$dbExists".Trim() -ne '1') {
        throw "-Upgrade: бази $Database на $Server немає. Режим оновлює лише наявну базу; нову створює запуск без -Upgrade."
    }

    if ($PSBoundParameters.ContainsKey('Documents') -and $Documents -gt 0) {
        Write-Host "-Documents $Documents ігнорується: -Upgrade не генерує синтетичних документів." -ForegroundColor Yellow
    }

    Write-Host "Оновлюю наявну базу $Database (без DROP/CREATE)…"
}

New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
if ($PrebuiltApp) {
    if (-not $Upgrade) { throw '-PrebuiltApp works with -Upgrade only' }
    if (-not (Test-Path (Join-Path $PrebuiltApp 'Ecr.Api.dll'))) { throw "-PrebuiltApp: no Ecr.Api.dll in $PrebuiltApp" }
    # No script is made here, so none is applied: refuse when the database lacks a migration of this tree.
    $inTree = @(Get-ChildItem (Join-Path $root 'src/Ecr.Infrastructure/Persistence/Migrations') -Filter '2*.cs' |
        Where-Object { $_.Name -notmatch '\.Designer\.cs$' } | ForEach-Object { $_.BaseName })
    $inDb = @(& sqlcmd -S $Server @sqlAuth -C -b -h -1 -W -d $Database -Q 'SET NOCOUNT ON; SELECT MigrationId FROM __EFMigrationsHistory' |
        ForEach-Object { "$_".Trim() } | Where-Object { $_ })
    if ($LASTEXITCODE) { throw "-PrebuiltApp: cannot read __EFMigrationsHistory of $Database" }
    $pending = @($inTree | Where-Object { $inDb -notcontains $_ })
    if (-not $inTree.Count -or $pending.Count) { throw "-PrebuiltApp: apply the migrations first; pending: $($pending -join ', ')" }
}
else {
    Write-Host 'Генерую migration.sql…'
    Invoke-NativeStep "dotnet ef migrations script" {
        dotnet ef migrations script --idempotent `
            --project (Join-Path $root 'src/Ecr.Infrastructure') `
            --startup-project (Join-Path $root 'src/Ecr.Infrastructure') `
            --output $migration | Out-Null
    }
}

if (-not $Upgrade) {
# ⛔ L10-13: нижче база з цим іменем безумовно ЗНИЩУЄТЬСЯ (DROP DATABASE). Без позначки
# `Ecr_DevDb` (її ставить цей самий скрипт після CREATE) і без -Force — відмова ДО DROP.
# Вивід спершу ЗБИРАЄТЬСЯ, а не `Select -First 1` у конвеєрі (див. гілку -Upgrade вище).
if (-not $Force) {
    $guardEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $guardOutput = & sqlcmd -S $Server @sqlAuth -C -b -h -1 -W -d master `
            -Q "SET NOCOUNT ON; DECLARE @r int = 0; IF DB_ID(N'$Database') IS NOT NULL EXEC sp_executesql N'SELECT @r = CASE WHEN EXISTS (SELECT 1 FROM [$Database].sys.extended_properties WHERE class = 0 AND name = N''Ecr_DevDb'') THEN 0 ELSE 1 END', N'@r int OUTPUT', @r OUTPUT; SELECT @r;" 2>&1
        $guardExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $guardEap
    }
    if ($guardExitCode -ne 0) {
        throw "Не вдалося перевірити, чи є база $Database на $Server (sqlcmd повернув $guardExitCode): $($guardOutput -join ' ')"
    }
    $foreignDatabase = $guardOutput | Where-Object { "$_" -match '^\s*[01]\s*$' } | Select-Object -First 1
    if ("$foreignDatabase".Trim() -eq '1') {
        throw "База $Database на $Server вже існує і не має позначки Ecr_DevDb (її створив не цей скрипт) - розгортання знищило б її. Задай інше -Database, прибери базу вручну або повтори з -Force, якщо це справді одноразова база."
    }
}

Write-Host "Створюю базу $Database…"
Invoke-Sql -Db 'master' -Query @"
IF DB_ID('$Database') IS NOT NULL
BEGIN
    ALTER DATABASE [$Database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [$Database];
END;
CREATE DATABASE [$Database]$(if ($DataPath) { @"

ON PRIMARY (NAME = N'$Database', FILENAME = N'$DataPath\$Database.mdf')
LOG ON      (NAME = N'${Database}_log', FILENAME = N'$DataPath\${Database}_log.ldf')
"@ })
COLLATE $Collation;
"@

# ⛔ L10-13: позначка «цю базу створив setup-dev-db.ps1» — ДО решти кроків. Без неї
# наступний запуск без -Force відмовиться перестворювати власну ж базу.
Invoke-Sql -Db $Database -Query "EXEC sys.sp_addextendedproperty @name = N'Ecr_DevDb', @value = 1;"

# ⚠ Каталог файлів бази. Типовий каталог інстансу — це диск, який обирали не
# під ECR: 2026-09-18 стенди вибрали його до 0.15 ГБ із 293, бо кожна база тут
# важить 14 ГБ (Developer Edition звітує як Enterprise — див. коментар у
# `01-filegroups.sql`). Наслідок був не лише «розгортання не пройшло»:
# вичерпаний диск СПОТВОРИВ заміри гейта втричі.
#
# ⚠ Властивість ставиться ДО `01-filegroups.sql`, бо саме він створює файли.
if ($SmallFiles) {
    Invoke-Sql -Db $Database -Query "EXEC sys.sp_addextendedproperty @name = N'Ecr_SmallFiles', @value = 1;"
}

if ($DataPath) {
    if (-not (Test-Path $DataPath)) { New-Item -ItemType Directory -Force -Path $DataPath | Out-Null }

    Invoke-Sql -Db $Database -Query @"
EXEC sys.sp_addextendedproperty @name = N'Ecr_DataPath', @value = N'$DataPath';
"@
}
}
# ⚠ Кінець гілки «нова база». `-Upgrade` не чіпає ні самої бази, ні позначки
# `Ecr_DataPath`: файли груп уже лежать там, куди їх поклало перше
# розгортання, а повторний `sp_addextendedproperty` упав би на дублікаті.

# ⛔ Перелік і порядок — з `09-commands.md` §3. `07` переносить таблиці на
# схеми партиціонування і тому йде ПІСЛЯ міграцій; `11` — ПЕРЕД `07`,
# інакше `aud.*` лишиться на PRIMARY; `06` — після того, як таблиці на
# місці, бо він бере базу в ексклюзивне користування.
$scripts = @(
'01-filegroups.sql'
'02-partitions.sql'
'<migration>'
'11-audit-tables.sql'
'07-partition-tables.sql'
'08-system-tables.sql'
'12-archive-tables.sql'
'13-cache-table.sql'
'03-archive-proc.sql'
'04-partition-maintenance.sql'
'05-rpt-views.sql'
'17-rpt-datasets.sql'
'18-document-issue-counts.sql'
'15-cell-tvp.sql'
'10-triggers.sql'
'06-rcsi.sql'
)

# ⛔ Сторож проти того, що вже сталося одного разу: `06-rcsi.sql` існував,
# був у документованому порядку — і не виконувався ЖОДНИМ розгортанням,
# бо перелік тут писався руками. База при цьому піднімалася без RCSI, і
# єдиним слідом був рядок `RCSI False` у логу старту.
#
# ⚠ Сід (`seed/`, колишній `09-seed.sql`) виконує сам застосунок (це DML,
# `02-contracts.md` §14); він у підкаталозі, і `-Filter '*.sql'` його не бачить.
    # ⚠ Винятки в переліку названі: `16-resource-governor.sql` (PSS-03) — необов'язковий скрипт рівня інстансу, лише для DBA; `14-agent-jobs.sql` чіпає `msdb`, а не
# базу застосунку: він створює завдання обслуговування під окремим
# principal (`D-66`) і виконується DBA один раз, а не при кожній перевірці
# розгортання.
$onDisk = Get-ChildItem -Path $sql -Filter '*.sql' | Select-Object -ExpandProperty Name
$missed = $onDisk | Where-Object {
    $_ -notin $scripts -and $_ -notin '14-agent-jobs.sql', '16-resource-governor.sql'
}

if ($missed) {
throw "Скрипти є в дереві, але не виконуються: $($missed -join ', ')"
}

foreach ($name in $scripts) {
    if ($name -eq '<migration>') {
        if ($PrebuiltApp) { continue }
        Write-Host '  migration.sql'
        Invoke-Sql -Db $Database -File $migration
    }
    else {
        Invoke-Script $name
    }
}

# AN-10: членство в `ecr_viewer` (роль створює 05-rpt-views.sql). Ідемпотентно.
if ($ViewerAccount) {
    if ($ViewerAccount -match '(?i)EcrApi|EcrWorker|^NT SERVICE\\') { throw "ViewerAccount '$ViewerAccount' - службовий акаунт (EcrApi/EcrWorker/NT SERVICE): ecr_viewer лише для довірених читачів." }
    $acct = $ViewerAccount.Replace("'", "''")
    $viewerSql = @"
SET NOCOUNT ON;
DECLARE @a sysname = N'$acct';
DECLARE @s nvarchar(max);
IF DATABASE_PRINCIPAL_ID(N'ecr_viewer') IS NULL THROW 50000, N'Role ecr_viewer is missing: 05-rpt-views.sql was not applied.', 1;
IF DATABASE_PRINCIPAL_ID(@a) IS NULL
BEGIN
    IF SUSER_ID(@a) IS NULL THROW 50000, N'ViewerAccount has no server login; create the login first.', 1;
    SET @s = N'CREATE USER ' + QUOTENAME(@a) + N' FOR LOGIN ' + QUOTENAME(@a);
    EXEC(@s);
END;
IF IS_ROLEMEMBER(N'ecr_viewer', @a) = 0
BEGIN
    SET @s = N'ALTER ROLE ecr_viewer ADD MEMBER ' + QUOTENAME(@a);
    EXEC(@s);
END;
"@
    Invoke-Sql -Db $Database -Query $viewerSql
    Write-Host "  ecr_viewer: акаунт $ViewerAccount — член ролі"
}

# ⚠ Seed виконує САМ застосунок при старті (`02-contracts.md` §14: seed — це
# DML, і він належить застосунку). Тому дані генеруються вже після першого
# запуску — генератор спирається на довідник політик періодів із seed.
#
# ⚠ `-Upgrade` стартує застосунок так само, заради того самого seed — поверх
# ЖИВИХ даних (MERGE прав і ролей, «Змінені тексти», одноразові виправлення).
# Саме цей шлях свіжа база не перевіряє ніколи.
if ($Documents -gt 0 -or $Upgrade) {
    # ⛔ Порт застосунку: вільний, обраний у момент запуску, або явний -AppPort,
    # але лише вільний. Чужий слухач — відмова з PID, а не «його /health — наш».
    function Get-PortListeners {
        param([int] $Port)
        if (Get-Command Get-NetTCPConnection -ErrorAction SilentlyContinue) {
            return @(Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue |
                    Select-Object -ExpandProperty OwningProcess -Unique)
        }
        return @()
    }

    function Test-PortFree {
        param([int] $Port)
        if (@(Get-PortListeners -Port $Port).Count -gt 0) { return $false }
        # Прямий біндинг ловить і слухачів, яких Get-NetTCPConnection не показує (Linux, інші сесії).
        foreach ($address in @([System.Net.IPAddress]::Any, [System.Net.IPAddress]::Loopback)) {
            $probe = $null
            try {
                $probe = New-Object System.Net.Sockets.TcpListener($address, $Port)
                $probe.Start()
            }
            catch { return $false }
            finally { if ($probe) { $probe.Stop() } }
        }
        return $true
    }

    function Get-DescendantPids {
        param([int] $RootPid)
        $pairs = @()
        if (Get-Command Get-CimInstance -ErrorAction SilentlyContinue) {
            $pairs = @(Get-CimInstance Win32_Process | ForEach-Object { , @([int] $_.ProcessId, [int] $_.ParentProcessId) })
        }
        else {
            $pairs = @(& ps -eo 'pid=,ppid=' | ForEach-Object {
                    $p = $_.Trim() -split '\s+'
                    , @([int] $p[0], [int] $p[1])
                })
        }
        $found = New-Object System.Collections.Generic.HashSet[int]
        [void] $found.Add($RootPid)
        $grew = $true
        while ($grew) {
            $grew = $false
            foreach ($pair in $pairs) {
                if ($found.Contains($pair[1]) -and $found.Add($pair[0])) { $grew = $true }
            }
        }
        return @($found)
    }

    if ($AppPort -gt 0) {
        if (-not (Test-PortFree -Port $AppPort)) {
            $owners = @(Get-PortListeners -Port $AppPort)
            $who = if ($owners.Count -gt 0) {
                ($owners | ForEach-Object {
                        $pr = Get-Process -Id $_ -ErrorAction SilentlyContinue
                        "PID $_ ($(if ($pr) { $pr.ProcessName } else { '?' }))"
                    }) -join ', '
            }
            else { 'власник невідомий' }
            throw "Порт застосунку $AppPort зайнятий ($who). Чужий процес не приймається за свій: вкажіть інший -AppPort або не задавайте його."
        }
        $appPortChosen = $AppPort
    }
    else {
        $appPortChosen = 0
        $startAt = Get-Random -Minimum 5300 -Maximum 5900
        foreach ($offset in 0..599) {
            $candidate = 5300 + (($startAt - 5300 + $offset) % 700)
            if (Test-PortFree -Port $candidate) { $appPortChosen = $candidate; break }
        }
        if ($appPortChosen -eq 0) { throw 'Немає вільного порту 5300–5999 для застосунку; задайте -AppPort.' }
    }
    $appBase = "http://localhost:$appPortChosen"
    Write-Host "  порт застосунку: $appPortChosen"

    # ⛔ Складання ЯВНО і один раз. Нижче обидва `dotnet run` ідуть із
    # `--no-build` — і без цього кроку вони виконують ПОПЕРЕДНЮ збірку, а не
    # дерево. Скрипт, чия мета «чисте середовище з поточного дерева», мовчки
    # піднімав середовище з коду, якого в дереві вже немає.
    #
    # ⚠ Коштувало це двох марних прогонів стенда 2026-09-07: правку в
    # `Ecr.DataGen` було внесено, помилка лишалася та сама, і причина не була
    # видна нізвідки — вивід показував стан минулої збірки і виглядав як стан
    # дерева. Той самий клас пастки, що й інкрементне складання, яке ховає
    # попередження.
    if (-not $PrebuiltApp) {
        Write-Host 'Складаю (щоб --no-build нижче взяв поточне дерево)…'
        Invoke-NativeStep "dotnet build" {
            dotnet build (Join-Path $root 'Ecr.sln') -v q --nologo | Out-Null
        }
    }

    if ($Upgrade) { Write-Host 'Старт застосунку: seed поверх наявних даних…' }
    else { Write-Host 'Перший старт: seed і bootstrap-адміністратор…' }

    $env:ECR_ConnectionStrings__Ecr = $connection
    $env:ECR_Bootstrap__Password = $BootstrapPassword
    $env:ASPNETCORE_URLS = $appBase

    # ⛔ S11: без launch-профілю це Production, а там без сертифіката Data
    # Protection застосунок не стартує. Стенд розробника — явна згода на
    # незахищене кільце (тоді старт пише Critical, а db — Degraded).
    $env:ECR_Auth__DataProtection__AllowUnprotectedKeys = 'true'

    # fx-recalc-queue-mode-fail-closed: outside Development Jobs:Queue:Mode must be set (no default in appsettings.json);
    # the seed start keeps the in-process Quartz queue unless the caller set one.
    if (-not $env:ECR_Jobs__Queue__Mode) { $env:ECR_Jobs__Queue__Mode = 'Quartz' }

    # An update starts the application for the seed alone: it ends by itself with code 0, takes no background job and queues none.
    # The real start afterwards does; before, every update left one job behind as failed.
    # ⛔ Set for this child only: the caller's session may start the real application next.
    $seedOnlyBefore = $env:ECR_Startup__SeedOnly
    $env:ECR_Startup__SeedOnly = if ($Upgrade) { 'true' } else { $null }

    # ⚠ Шлях береться В ЛАПКИ: у ньому є пробіл («ECR Web»), а Start-Process
    # ділить -ArgumentList по пробілах і без лапок передає два аргументи.
    # ⛔ `--no-launch-profile` обов'язковий: інакше `dotnet run` бере
    # `Properties/launchSettings.json` розробника і слухає ЙОГО порти, а не
    # той, що чекає цей скрипт. Скрипт підготовки не має залежати від того,
    # що кожен налаштував собі локально.
    # ⚠ Вивід іде у файл: інакше падіння старту виглядає як «не піднявся» без
    # жодної причини — а причина там же, у першому рядку логу.
    $log = Join-Path $artifacts 'setup-dev-db.api.log'
    $startArgs = @{
        PassThru               = $true
        RedirectStandardOutput = $log
        RedirectStandardError  = "$log.err"
    }
    if ($PrebuiltApp) {
        # A self-contained publish (the MSI payload) has an exe and no shared framework to run the dll with.
        $exe = Join-Path $PrebuiltApp 'Ecr.Api.exe'
        $runtimeConfig = Join-Path $PrebuiltApp 'Ecr.Api.runtimeconfig.json'
        $startArgs.WorkingDirectory = $PrebuiltApp
        if ((Test-Path $runtimeConfig) -and (Get-Content $runtimeConfig -Raw) -match '"includedFrameworks"') { $startArgs.FilePath = $exe }
        else {
            $startArgs.FilePath = 'dotnet'
            $startArgs.ArgumentList = '"' + (Join-Path $PrebuiltApp 'Ecr.Api.dll') + '"'
        }
    }
    else {
        $project = '"' + (Join-Path $root 'src/Ecr.Api') + '"'
        $startArgs.FilePath = 'dotnet'
        $startArgs.ArgumentList = "run --project $project --no-build --no-launch-profile"
    }
    if ($onWindows) { $startArgs.WindowStyle = 'Hidden' }
    try { $api = Start-Process @startArgs } finally { $env:ECR_Startup__SeedOnly = $seedOnlyBefore }
    # Without the handle taken now, ExitCode of a process that has ended is empty.
    $null = $api.Handle

    try {
        $ready = $false
        foreach ($i in 1..($StartupTimeoutSec * 2)) {
            Start-Sleep -Milliseconds 500

            if ($api.HasExited) {
                if ($Upgrade -and $api.ExitCode -eq 0) { $ready = $true; break }
                throw "Застосунок завершився з кодом $($api.ExitCode). Лог: $log ; помилки: $log.err (останні рядки: $((Get-Content -LiteralPath "$log.err" -Tail 5 -ErrorAction SilentlyContinue) -join ' | '))"
            }

            if ($Upgrade) { continue }

            try {
                $code = (Invoke-WebRequest -Uri "$appBase/health/live" `
                            -UseBasicParsing -TimeoutSec 2).StatusCode
                if ($code -eq 200) { $ready = $true; break }
            }
            catch { }
        }

        if (-not $ready -and $Upgrade) { throw "Старт для seed не завершився за $StartupTimeoutSec с. Лог: $log" }
        if (-not $ready) { throw "Застосунок не піднявся за $StartupTimeoutSec с. Лог: $log" }

        # ⛔ Відповідь має дати САМЕ наш дочірній процес (дерево `dotnet run` →
        # `Ecr.Api`), а не чужий слухач на тому ж порту: інакше «seed виконано» —
        # неправда, а наслідок — порожні довідники й падіння DataGen далі.
        $owners = @(Get-PortListeners -Port $appPortChosen)
        if ($Upgrade) { } # nothing of ours listens: the code 0 of our own process is the answer
        elseif ($owners.Count -gt 0) {
            $mine = @(Get-DescendantPids -RootPid $api.Id)
            $foreign = @($owners | Where-Object { $mine -notcontains $_ })
            if ($foreign.Count -gt 0) {
                throw "Порт $appPortChosen слухає чужий процес (PID $($foreign -join ', ')), а не наш застосунок (PID $($api.Id)); seed не підтверджено. Лог: $log"
            }
        }
        else {
            Write-Warning "Власника порту $appPortChosen не визначено (немає Get-NetTCPConnection); перевірку PID пропущено."
        }
        if ($Upgrade) { Write-Host '  seed виконано поверх наявних даних' }
        else { Write-Host '  seed виконано, bootstrap створено' }
    }
    finally {
        if (-not $api.HasExited) {
            # ⚠ Дерево процесів (.NET Core): інакше `Ecr.Api` під `dotnet run`
            # переживає скрипт і тримає порт застосунку. Windows PowerShell 5.1 на
            # .NET Framework перевантаження з деревом не має.
            if ($PSVersionTable.PSEdition -eq 'Desktop') { $api.Kill() } else { $api.Kill($true) }
            $api.WaitForExit()
        }
    }

    if ($Upgrade) {
        # ⚠ Звіт секцій сіду (`PRINT` → `Seed: …` у журналі старту,
        # `SeedRunner.LogSeedPrint`): одноразові виправлення даних кажуть,
        # скільки рядків змінили. На повторному оновленні там мають бути нулі.
        $seedLines = @(Get-Content -Path $log -Encoding UTF8 -ErrorAction SilentlyContinue |
            Where-Object { $_ -match 'Seed: ' })
        foreach ($line in $seedLines) { Write-Host "  $($line.Trim())" }
        if ($seedLines.Count -eq 0) { Write-Host "  (рядків «Seed: …» у журналі старту немає; лог: $log)" }
        # Steps that do not stop the start (methodology arguments, marks, AIR) only warn; the next start repeats them. Print them (not the exit notice itself).
        foreach ($m in @(Select-String -Path $log -Pattern '^(warn|fail|crit):' -Context 0, 1 -ErrorAction SilentlyContinue)) {
            $text = ($m.Line.Trim() + ' ' + (@($m.Context.PostContext) -join ' ').Trim())
            if ($text -notmatch 'seed only \(Startup:SeedOnly\)') { Write-Host "  $text" }
        }
    }
    else {
        # ⚠ Рік проєкту стенда — від годинника, у поясі проєкту DataGen (`Asia/Aqtau`, UTC+5 без переходів на
        # літній час; зсув числом, бо Windows PowerShell 5.1 не знає ідентифікаторів IANA). Тут стояло `2026`:
        # із січня 2027 у проєкті минулого року не лишилося б відкритого періоду, а `e2e-stand.ps1` і `smoke.ps1`
        # беруть саме перший відкритий.
        $standYear = [DateTime]::UtcNow.AddHours(5).Year
        Write-Host "Генерую $Documents документ(ів), рік $standYear…"
        Invoke-NativeStep "Ecr.DataGen" {
            dotnet run --project (Join-Path $root 'tools/Ecr.DataGen') --no-build -- `
                --documents $Documents --fill 90 --year $standYear --connection $connection | Out-Null
        }
    }
}

Write-Host ''
Write-Host "База $Database готова." -ForegroundColor Green
Write-Host ''
Write-Host 'Змінні оточення для запуску:'
# ⚠ Пароль SQL-логіна на екран не виводиться.
Write-Host "  ECR_ConnectionStrings__Ecr = $(if ($Login) { $connection.Replace("Password=$Password;", 'Password=***;') } else { $connection })"
Write-Host "  ECR_Bootstrap__Password    = $BootstrapPassword"
Write-Host ''
# ⚠ На оновленій базі bootstrap уже є зі СВОЇМ паролем (`D-115`: змінна діє
# лише на першому старті), тож обіцяти вхід цим паролем було б неправдою.
if ($Upgrade) { Write-Host 'Вхід: наявні облікові записи з їхніми паролями (bootstrap не перестворюється).' }
else { Write-Host "Вхід: bootstrap / $BootstrapPassword (пароль треба змінити при першому вході)." }
