<#
.SYNOPSIS
    Один виклик: від чистого сервера до працюючої служби EcrApi.

.DESCRIPTION
    Оркеструє наявні, уже перевірені інструменти (директива №12) — НЕ
    дублює їхню логіку:
      1. Передумови       — sqlcmd/.NET на місці, БД існує, дані узгоджені.
      2. Схема            — та сама послідовність, що verify-sql-scripts.ps1
                             (01…14 за іменем через sqlcmd), БЕЗ 09-seed.sql
                             (застосунок виконує його сам при першому старті,
                             `docs/build/02-contracts.md` §14) і без
                             14-agent-jobs.sql, якщо не задано -FirstDeployment.
      3. MSI              — build-msi.ps1 (якщо -MsiPath не задано), потім
                             msiexec /qn.
      4. Секрети служби   — рядок підключення (постійний секрет — служба
                             читає його щоразу при старті) у реєстрі служби
                             (HKLM\...\Services\EcrApi\Environment), НЕ у
                             файлі: секрети ніколи не потрапляють у
                             appsettings.json (D-11, docs/build/
                             04-environment.md §6) — і `%ProgramData%\ECR\
                             config\appsettings.Production.json` тут не
                             виняток, хоч і не файл публікації. Знайдено
                             реальним прогоном людини (Q-213): без рядка
                             підключення застосунок падає з "Рядок
                             підключення 'Ecr' не заданий" при будь-якій
                             спробі стартувати службу. Пароль
                             bootstrap-адміністратора (за потреби, перше
                             розгортання) — НЕ туди: він одноразовий (на
                             відміну від рядка підключення), тож пишеться в
                             окремий файл `%ProgramData%\ECR\config\
                             bootstrap.secret` з ACL лише на обліковий
                             запис служби — застосунок сам читає й видаляє
                             його одразу після першого старту (директива
                             №13, Q-215, `BootstrapSecretFile.cs`).
      5. Конфігурація     — appsettings.Production.json у %ProgramData%\ECR\
                             config: НЕсекретні значення (наприклад,
                             Logging:File:Directory), пише лише в ПОРОЖНІЙ
                             заповнювач, ніколи не перезаписує заповнений
                             (`Folders.wxs`: NeverOverwrite; той самий
                             принцип тут — на рівні оркестратора, а не MSI).
      6. Старт служби     — лише якщо -ServiceAccount задано; тоді
                             БЕЗУМОВНИЙ Restart-Service, навіть якщо MSI
                             (Q-212) уже підняв службу під час msiexec
                             кроком 3, до того, як цей скрипт устиг
                             записати секрети кроком 4 — свіжозаписане
                             оточення побачить лише новий запуск процесу,
                             не вже працюючий.
      7. Здоров'я         — GET /health/live, потім GET /health/ready до
                             `Healthy`/`Degraded` (не довше -ReadyTimeoutSeconds).
                             Перевірки, що не Healthy, друкуються. Unhealthy
                             лише через `sources` (зовнішнє джерело PI/SQL) —
                             попередження, не провал; будь-яка інша Unhealthy
                             після тайм-ауту — провал розгортання.

    ФВ-9.8 / D-206 (P2) додали до кроків:
      1. редакція й версія SQL Server (SERVERPROPERTY): друкується; нижче
         2016 SP1 — зупинка; Express — зупинка без -AllowExpress;
      3. WORKER_ENABLED=1|0 у msiexec (служба EcrWorker): з I2-2 ТИПОВО 1,
         крім SQL Server Express і -DisableWorker (Resolve-WorkerDeployment);
      4. рядок підключення — ще й у Services\EcrWorker\Environment;
      5. Database:EditionMode — визначене значення в Environment служб, якщо
         оператор не задав його явно (-EditionMode, файл майданчика, Environment);
         режим перерахунку Api (Jobs:Queue:Mode, Jobs:Recalculation:Executor) —
         у Environment EcrApi за ФАКТОМ служби: Database + Worker лише разом із
         EcrWorker, без неї — InProcess (Resolve-JobExecutionConfig);
      6. перезапуск EcrWorker і перевірка, що він не впав одразу.

    Крок схеми виконується під `-SqlLogin`/інтегрованими обліковими даними
    ВИКОНАВЦЯ скрипта (DBA), НІКОЛИ під `-ServiceAccount`: сервісний
    обліковий запис застосунку не має DDL-прав у PROD (`D-66`,
    `docs/build/10-installer.md` §1.3) — і структурно не може отримати їх
    через цей скрипт, бо `-ServiceAccount` тут узагалі не бере участі в
    жодному виклику sqlcmd.

.PARAMETER SqlInstance
    Екземпляр SQL Server цільової (не тимчасової!) бази.

.PARAMETER SqlLogin
    Логін SQL-автентифікації для кроку схеми — елевований DBA-принципал.
    Без нього — інтегрована (`-E`), тобто обліковий запис, під яким
    запущено сам скрипт.
    ⛔ R6-X4/X4-01: крім прав на базу, принципалу кроку схеми потрібне
    серверне VIEW SERVER STATE (sysadmin має його й так): без нього
    перевірка інших вузлів (-SkipOtherNodesCheck) не бачить чужих сеансів і
    крок 2 відмовляє, а не пропускає.

.PARAMETER SqlPassword
    Пароль до -SqlLogin. Ніколи не передається sqlcmd аргументом `-P`
    (видно в `Get-CimInstance Win32_Process`) — лише через змінну оточення
    дочірнього процесу `SQLCMDPASSWORD`, той самий прийом, що вже в
    `verify-sql-scripts.ps1`.

.PARAMETER TrustServerCertificate
    ⛔ L10-04, D-333 (HU-12 R3 = A): довіряти сертифікату SQL Server БЕЗ
    перевірки — `sqlcmd -C` на кожному виклику скрипта. ТИПОВО ВИМКНЕНО:
    sqlcmd (ODBC 18+) шифрує з'єднання й перевіряє сертифікат сервера, тож
    SQL Server має пред'явити сертифікат, якому довіряє ця машина, з іменем,
    що збігається з `-SqlInstance`. Перемикач — свідомий вибір для
    самопідписаного сертифіката (стенд): сервер не автентифікується, MITM на
    шляху до SQL бачить дані й пароль `-SqlLogin`. Рядок підключення служби
    (`-ConnectionString`) цей перемикач НЕ змінює — його `TrustServerCertificate`
    задає той, хто рядок склав (майстер — тим самим прапорцем).

.PARAMETER Database
    Ім'я ЦІЛЬОВОЇ бази — не тимчасової, яку скрипт міг би сам створити й
    видалити (на відміну від verify-sql-scripts.ps1). Без `-CreateDatabaseIfMissing`
    база має існувати заздалегідь, з потрібним collation
    (`docs/build/10-installer.md`); з прапорцем — скрипт створить її сам,
    тим самим collation (`Latin1_General_100_CI_AS_SC`, `02a-db-schema.md` §1.0).

.PARAMETER CreateDatabaseIfMissing
    Директива людини (2026-09-11): якщо `-Database` не існує на цільовому
    інстансі — створити її самому (`CREATE DATABASE ... COLLATE
    Latin1_General_100_CI_AS_SC`), а не вимагати, щоб адміністратор БД
    зробив це заздалегідь. Використовує ТІ САМІ облікові дані, під якими й
    так виконується крок схеми (`-SqlLogin`/інтегровані), — не нові права:
    той, хто запускає цей скрипт (чи майстер, що його хостить), має мати
    право `CREATE DATABASE` на інстансі. Не змінює `D-66`/`10-installer.md`
    §1.3: обліковий запис ЗАСТОСУНКУ (`-ServiceAccount`) і далі без
    DDL-прав, MSI і далі не торкається бази — це стосується лише
    ОРКЕСТРАТОРА, керованого людиною з доступом до БД. Без прапорця —
    попередня поведінка: відсутня база зупиняє скрипт з поясненням.
    ⛔ R5-U1/U1-04: діє лише разом із -FirstDeployment. При оновленні відсутня
    база — це хибне чи типове ім'я -Database, а не «ще не створена»: порожня
    база з переведеною на неї службою — простій. Без -FirstDeployment
    прапорець нічого не створює (попередження), відсутня база — відмова.

.PARAMETER ServiceAccount
    `DOMAIN\ecr-svc$` (gMSA, рекомендовано — без пароля) або `DOMAIN\user`.
    Передається в msiexec як SERVICE_ACCOUNT. Порожнє — служба
    реєструється з типом запуску Manual і свідомо НЕ стартує, зокрема після
    перезавантаження (`docs/build/10-installer.md` §1.4, L10-03).

.PARAMETER AllowComputerAccountDbLogin
    C-3 (аудит 17.12): лише для віддаленого SQL Server БЕЗ -ServiceAccount — свідома
    згода, щоб MSI видав ролі БД обліковому запису КОМП'ЮТЕРА `ДОМЕН\ІМ'Я$`
    (служби під LocalSystem до віддаленого SQL ходять саме ним). Такий логін дає
    дані ECR КОЖНОМУ процесу цього комп'ютера, тому типово його немає: без
    -ServiceAccount і без цього перемикача дія MSI `EcrDbRoles` зупиняє установку
    з поясненням. Рекомендовано -ServiceAccount (gMSA). Передається як
    DB_ALLOW_HOST_LOGIN=1; у журналі MSI — рядок `ECR-DB-ROLES: WARNING:`.

.PARAMETER ServicePassword
    Лише для не-gMSA облікового запису.

.PARAMETER ConnectionString
    Рядок підключення до -Database. Пишеться у реєстр служби
    (`HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment`, REG_MULTI_SZ,
    змінна `ECR_ConnectionStrings__Ecr`) — САМЕ там і НІКОЛИ у
    appsettings.json-родину файлів (D-11). Без цього параметра служба
    зареєструється й навіть підніметься (Windows Installer/SCM про нього
    не знає), але сам застосунок одразу впаде з `InvalidOperationException`
    при першій спробі побудувати DI-контейнер (Q-213, знайдено реальним
    прогоном на LenovoNakuLaptop). Існуючі інші записи в Environment цієї
    служби не чіпаються — лише ECR_ConnectionStrings__Ecr додається чи
    замінюється.

    ⛔ Чесно, а не мовчки: Windows Installer не має механізму прочитати
    властивість MSI зі змінної оточення (на відміну від sqlcmd), а
    `installer/Ecr.Installer/*.wxs` цей PR НЕ чіпає (директива №12,
    ЗАБОРОНЕНО). Тому це значення НЕМИНУЧЕ потрапляє в командний рядок
    процесу `msiexec` і видно через `Get-CimInstance Win32_Process` —
    `MsiHiddenProperties` (уже в `Package.wxs`) ховає його лише з `/l*v`
    логу, не зі списку процесів. Єдиний спосіб уникнути цього цілком —
    gMSA (без пароля взагалі). Скрипт про це попереджає вголос, а не
    вдає безпеку, якої тут немає.

.PARAMETER BootstrapPassword
    Пароль для одноразового локального адміністратора `bootstrap`
    (`Ecr.Application.Security.BootstrapAdmin`). НЕ йде в реєстр служби —
    на відміну від `-ConnectionString`, цей секрет одноразовий: потрібен
    рівно одному виклику при першому старті, а не щоразу, коли служба
    піднімається. Тримати його в реєстрі назавжди означало б ще один
    секрет, який довелося б прибирати вручну. Замість цього пишеться у
    файл `%ProgramData%\ECR\config\bootstrap.secret` з ACL, обмеженим лише
    обліковим записом служби (`-ServiceAccount`, або `NT AUTHORITY\SYSTEM`
    для Local System) і `BUILTIN\Administrators` — застосунок сам читає
    цей файл і одразу видаляє його при першому старті (директива №13,
    Q-215, `BootstrapSecretFile.cs`, `StartupSequence.cs`), незалежно від
    того, чи вдалося пароль потім використати. Потрібен ЛИШЕ на першому
    розгортанні порожньої бази: застосунок сам створює користувача
    `bootstrap` з роллю `BootstrapAdministrator`, якщо жоден
    домен-адміністратор ще не існує, і сам деактивує його, щойно
    домен-користувач отримає право `Security.ManageUsers`.

    Без пароля, зазначеного тут ХОЧ РАЗ (уручну чи цим параметром),
    увійти в порожню базу нічим — Windows-автентифікація (`Negotiate`)
    працює лише для вже відомого домен-користувача з роллю в системі, а
    такого на порожній базі ще немає.

.PARAMETER DataProtectionThumbprint
    ⛔ S11 (аудит безпеки, 2026-09-29): ОБОВ'ЯЗКОВИЙ. Відбиток сертифіката з
    закритим ключем у `Cert:\LocalMachine\My`, яким застосунок шифрує ключі
    кільця DataProtection у `sec.DataProtectionKey`. Служба працює в
    середовищі Production, а там без сертифіката застосунок НЕ СТАРТУЄ: ключі
    у відкритому вигляді дали б кожному, хто читає базу чи її бекап, підробити
    cookie сеансу будь-якого користувача. Перевіряється на кроці 1 — ДО
    встановлення служби: сертифікат є в `Cert:\LocalMachine\My` і має закритий
    ключ (`HasPrivateKey`). Пишеться в реєстр служби змінною
    `ECR_Auth__DataProtection__CertificateThumbprint` тим самим каналом, що й
    рядок підключення (крок 4).

    ⚠ Вузлів за балансувальником кілька (D-32) — сертифікат ОДИН і той самий
    на всіх (експорт/імпорт PFX), інакше вузли не розшифрують ключі один
    одного. Обліковому запису служби (`-ServiceAccount`) потрібне право
    читання закритого ключа (certlm.msc → Усі завдання → Керування закритими
    ключами) — цього скрипт не надає. Згоди на незахищене кільце для
    одноразових стендів цей скрипт не ставить ніколи (сторож в
    Ecr.Architecture.Tests).

.PARAMETER PreviousDataProtectionCertificateThumbprints
    D-267: відбитки ПОПЕРЕДНІХ сертифікатів Data Protection через `;` — при
    заміні сертифіката. Пишеться змінною
    `ECR_Auth__DataProtection__PreviousCertificateThumbprints`; застосунок
    розшифровує ними старі ключі кільця (`UnprotectKeysWithAnyCertificate`).
    Сертифікат має бути в `Cert:\LocalMachine\My`, інакше застосунок лише
    пише Warning. Не задано — змінна не пишеться (поведінка без змін).
    ⚠ MSI-оновлення стирає Environment служби. ✎ R5-U1/U1-05: скрипт
    знімає його до msiexec і повертає; записане значення = цей параметр ∪
    те, що вже було в Environment ∪ відбиток DP попередньої установки, якщо
    -DataProtectionThumbprint його змінив (майстер такого поля не має).

.PARAMETER AllowedHosts
    PSS-28: імена вузла, які приймає служба в заголовку `Host` (`AllowedHosts` ASP.NET Core), — ЛИБО рівно `*`
    (будь-яке ім'я), ЛИБО перелік через `;` (`ecr.example.kz;ecr`): імена вузла БЕЗ схеми, шляху й ПОРТУ, допускається провідний `*.`
    (`*.example.kz`) і IPv6 у дужках (`[::1]`). ⛔ Порт заборонено: HostFiltering ASP.NET Core порівнює записи з
    іменем без порту, тож `ecr.example.kz:8443` не збігся б з жодним запитом, і всі, крім localhost, отримали б 400.
    Пишеться змінною
    `ECR_AllowedHosts` в Environment служби EcrApi. Закриває DNS rebinding на анонімні ендпоінти: чуже ім'я в `Host`
    дає `400`. ⛔ Хибне ім'я замикає користувачів (вхід за іншим іменем перестане працювати) — вказуйте всі імена, за
    якими вузол відкривають, а ім'я з балансувальника — теж. Не `*` — скрипт ДОДАЄ `localhost`, якщо його немає:
    перевірка кроку 7 (`/health/ready`, `Invoke-PinnedHttpsProbe`) іде з `Host: localhost`. Не задано — змінна не
    змінюється: MSI-оновлення стирає Environment, але знімок до `msiexec` (R5-U1/U1-05) повертає раніше записане
    значення. Без значення у Production служба пише при старті попередження `AllowedHosts = *`.

.PARAMETER HttpsThumbprint
    ⛔ D14-08/R-01: ТРАНСПОРТ — рівно один із трьох параметрів (`-HttpsThumbprint`,
    `-BehindHttpsProxy`, `-AllowHttp`); жодного з них — зупинка з поясненням, а не мовчазний HTTP.
    Відбиток сертифіката HTTPS у `Cert:\LocalMachine\My` (його видає PKI замовника, скрипт його не
    генерує). Перевіряється на кроці 1 — ДО встановлення: сертифікат є, має закритий ключ (`HasPrivateKey`),
    чинний за датами (спливає менш ніж за 30 днів — попередження). Пишеться в Environment служби EcrApi:
    `ASPNETCORE_URLS=https://+:<AppPort>` і `ECR_Transport__Https__CertificateThumbprint` — застосунок сам
    завантажує сертифікат зі сховища за відбитком (`HttpsTransport`, Program.cs) і віддає його Kestrel;
    `ECR_Auth__RequireHttps=true` (cookie сеансу Secure). HTTPS слухає на `-AppPort` — цей самий порт MSI
    відкриває в брандмауері (APP_PORT); для звичного 443 задай `-AppPort 443`. Обліковому запису служби
    (`-ServiceAccount`) потрібне право читання закритого ключа (certlm.msc → Усі завдання → Керування закритими
    ключами) — скрипт його не надає. Відбиток у журнал не друкується (лише суб'єкт і строк дії). Крок 7
    перевіряє, що Kestrel віддає САМЕ цей сертифікат. Параметр потрібен на КОЖНОМУ оновленні, як і решта
    параметрів Environment.

.PARAMETER HttpRedirectPort
    Лише з `-HttpsThumbprint`. Додатковий http-порт, що перенаправляє (308) на HTTPS-порт `-AppPort`:
    `ASPNETCORE_URLS=https://+:<AppPort>;http://+:<HttpRedirectPort>` і `ECR_Transport__Https__Port=<AppPort>`.
    ⚠ MSI відкриває в брандмауері лише APP_PORT — правило для цього порту адміністратор додає сам
    (`New-NetFirewallRule`, install-guide §HTTPS); скрипт про це попереджає. Без параметра — лише HTTPS-порт.

.PARAMETER BehindHttpsProxy
    TLS завершується ПЕРЕД застосунком (зворотний проксі / IIS ARR / балансувальник): Kestrel слухає http на
    `-AppPort`, `ECR_Auth__RequireHttps=true` лишається (cookie Secure — браузер говорить із проксі по HTTPS,
    тож вхід працює). ⚠ Застосунок не довіряє `X-Forwarded-*` (UseForwardedHeaders не вмикається): HSTS і
    перенаправлення http→https — на проксі; Windows-автентифікація (Negotiate) за проксі зазвичай не працює. Порт
    Kestrel варто закрити брандмауером для всіх, крім проксі.

.PARAMETER AllowHttp
    Лише для СТЕНДА: HTTP без HTTPS. `ECR_Auth__RequireHttps=false` — cookie сеансу НЕ Secure, пароль і сеанс
    ідуть відкритим текстом. Скрипт пише попередження в журнал розгортання, застосунок — попередження на
    старті й жовтий `transport` на `/health/ready` та `/admin/health`. На майданчику замовника не
    використовувати.

.PARAMETER AppPort
    Порт Kestrel і правило брандмауера (HTTPS-порт із `-HttpsThumbprint`, http-порт в інших режимах).
    За замовчуванням 5000.
    ⛔ R9-F5/F5-02: на оновленні передавайте ТОЙ САМИЙ порт, що зараз у службі (MSI його не пам'ятає).
    Без -AppPort, якщо EcrApi вже слухає інший порт, крок 1 відмовляє до будь-якої зміни.

.PARAMETER ConfigValues
    Шлях до JSON-файлу з НЕсекретними значеннями appsettings.Production.json
    цього майданчика (наприклад, Logging:File:Directory; ⚠ не
    Telemetry:OtlpEndpoint — для телеметрії є -TelemetryOtlpEndpoint) — НІКОЛИ рядок
    підключення чи інший секрет, для нього -ConnectionString (D-11).
    ⛔ S2-07: розділи ConnectionStrings і Secrets у файлі — відмова до будь-якої зміни
    (файл читають усі локальні користувачі).
    Записується ЛИШЕ якщо цільовий файл ще заповнювач (порожній об'єкт) —
    інакше крок 5 попереджає і нічого не чіпає.

.PARAMETER TelemetryOtlpEndpoint
    Адреса OTLP-колектора метрик (http:// або https://). Скрипт пише
    ECR_Telemetry__Enabled=true і ECR_Telemetry__OtlpEndpoint у Environment
    служб EcrApi і (якщо є) EcrWorker: без цього воркер перерахунку не
    експортує метрик (worker.settings.json у розгортанні без секції Telemetry).
    Не задано — телеметрію не чіпаємо.

.PARAMETER TelemetryOtlpProtocol
    Grpc (типово в застосунку) або HttpProtobuf; лише разом із -TelemetryOtlpEndpoint.

.PARAMETER MsiPath
    Готовий Ecr.msi. Якщо не задано — скрипт сам викликає
    build-msi.ps1 -Version (тоді -Version обов'язковий).

.PARAMETER Version
    Версія для build-msi.ps1, якщо -MsiPath не задано.

.PARAMETER SkipSchema
    DBA вже накотив схему окремо (крок 2 не змінює схеми; sqlcmd лише
    читає штамп релізу схеми).
    ⛔ R6-X4/X4-03: крок 2 зі схемою в кінці пише штамп ECR.SchemaRelease
    (розширена властивість бази) = версія пакета. З -SkipSchema штамп
    звіряється з пакетом ДО msiexec: інший реліз — відмова (спершу оновіть
    схему цим пакетом); штампа немає (база до R6-X4) — попередження.
    ⛔ R7-Y3/Y3-02: до першого скрипта крок 2 ставить штамп 'incomplete:<версія>';
    упав посередині — -SkipSchema відмовляє (повторіть запуск ЗІ схемою).

    ⛔ S2-04 (аудит 2026-10-09b, HU-13 Q3): без -SkipSchema крок 2 спершу
    вимагає свіжу копію бази (-BackupMaxAgeHours), а перед першим sqlcmd зі
    зміною схеми ЗУПИНЯЄ EcrWorker і EcrApi (Stop-Service з очікуванням):
    стара версія не пише в нову схему (DROP TYPE у 15-cell-tvp.sql,
    передперевірки EF-міграцій, ROLLBACK IMMEDIATE у 06-rcsi.sql). Служби
    знову піднімає крок 6.

.PARAMETER SkipBackupCheck
    Не перевіряти свіжу копію бази перед кроком 2 (автоматизація; копію
    зроблено засобом, що не пише в msdb цього інстансу, — наприклад, на
    вторинній репліці AG). Відповідальність за копію — на тому, хто
    запускає: відкат (runbook §9) без неї неможливий.

.PARAMETER SkipOtherNodesCheck
    ⛔ R5-U1/U1-02: без цього прапорця крок 2 (до зупинки служб і до першого
    sqlcmd зі зміною схеми) відмовляє, якщо до -Database під'єднано застосунок
    (SqlClient або Application Name ECR*) з ІНШОГО хоста: за D-32 (≥2 вузли)
    скрипт зупиняє служби лише на цій машині, і старий код решти вузлів писав
    би в нову схему. Прапорець — лише коли такі сеанси точно не ECR (інша
    програма на SqlClient); відповідальність за зупинку всіх вузлів — на тому,
    хто запускає. Нічого не дає з -SkipSchema (крок 2 тоді не виконується).
    ⛔ R6-X4/X4-01: принципал без VIEW SERVER STATE бачить у sys.dm_exec_sessions
    лише власний сеанс — тоді крок 2 теж відмовляє (fail-closed), а не
    друкує «сеансів немає».

.PARAMETER BackupMaxAgeHours
    Найстаріша прийнятна повна чи диференційна копія -Database за
    msdb.dbo.backupset, у годинах (типово 24). Перевіряється лише при
    оновленні схеми: не з -SkipSchema, не з -FirstDeployment (порожня база),
    не з -SkipBackupCheck. Дані, введені після копії, відкат втратить —
    найкраще зробити COPY_ONLY-копію безпосередньо перед запуском.

.PARAMETER FirstDeployment
    Перше розгортання на цій базі — тоді й лише тоді виконується
    14-agent-jobs.sql (завдання SQL Agent у msdb, `D-66`, одноразово).
    Без цього прапорця — оновлення, 14-agent-jobs.sql пропускається.
    Явний прапорець, а не автовизначення за станом бази: судження про
    "перше це чи ні" належить тому, хто розгортає, а не евристиці, яка
    вгадує за відсутністю таблиць.
    ⛔ R5-U1/U1-03: але хибний прапорець не проходить — база з хоч однією
    застосованою міграцією EF (__EFMigrationsHistory) зупиняє крок 2 до будь-якої
    зміни: -FirstDeployment обходить перевірку копії, а на живій базі це
    оновлення без копії. Повтор першого розгортання, що впало після кроку 2, —
    з -FirstDeployment -SkipSchema -BootstrapPassword (R9-F5/F5-01: без
    -FirstDeployment пароль bootstrap не записується і адміністратора не буде).

.PARAMETER ReadyTimeoutSeconds
    Скільки секунд кроку 7 чекати, поки /health/ready стане Healthy або
    Degraded (після того, як /health/live уже відповів). За замовчуванням 180.

.PARAMETER EnableWorker
    Службу EcrWorker — наглядач пулу воркерів перерахунку (ФВ-9.8, D-206;
    `installer/Ecr.Installer/Worker.wxs`) — з I2-2 скрипт ставить і так,
    ТИПОВО. Прапорець лишився для сумісності (майстер `Ecr-Setup` передає його,
    якщо служба вже є) і має значення лише на SQL Server Express: там без нього
    воркера не буде. Секрети — той самий рядок підключення, у
    `HKLM:\SYSTEM\CurrentControlSet\Services\EcrWorker\Environment`; обліковий
    запис — той самий -ServiceAccount. Разом із службою в Environment EcrApi
    пишеться Jobs:Queue:Mode = Database і Jobs:Recalculation:Executor = Worker.

.PARAMETER DisableWorker
    Не ставити службу EcrWorker: у msiexec іде WORKER_ENABLED=0 (наявну службу
    MSI прибере — крок 3 попереджає), а EcrApi отримує
    Jobs:Recalculation:Executor = InProcess — перерахунок у процесі Api, як до
    I2-2. Стан командного рядка = бажаний стан: MSI властивість не пам'ятає,
    тож для вимкненого воркера прапорець потрібен на КОЖНОМУ оновленні.

.PARAMETER EditionMode
    Явний `Database:EditionMode` (Auto | Standard | Enterprise) — пишеться в
    Environment служб як ECR_Database__EditionMode і перекриває все.
    Без параметра скрипт визначає редакцію SQL Server сам (крок 1) і пише
    визначене значення, ЛИШЕ якщо оператор не задав його раніше: ні в
    `%ProgramData%\ECR\config\appsettings.Production.json` (Database:EditionMode),
    ні в Environment служби EcrApi. Змінна оточення перекриває файл, тому
    запис поверх явного значення у файлі тихо його скасував би — цього скрипт
    не робить ніколи.

.PARAMETER AllowExpress
    Дозволити SQL Server Express — лише для dev/стенда. Без прапорця Express
    зупиняє розгортання на кроці 1: SQL Server Agent там немає (регламентні
    завдання 14-agent-jobs.sql не створюються), межа — 10 ГБ на базу.

.PARAMETER AgentJobOwner
    ⛔ OPS-5 (аудит 2026-12): логін-власник завдань SQL Agent з 14-agent-jobs.sql
    (лише з -FirstDeployment). Має існувати і НЕ бути sysadmin: крок завдання
    Agent виконує з правами власника, а процедуру кроку (arc.usp_EnsurePartitions)
    може змінити адміністратор бази — власник-sysadmin робив би з нього
    адміністратора інстансу. Мінімальні права — 11-install-guide.md §2.3 «Власник завдань SQL Agent».
    Не задано — завдання НЕ створюються (попередження; створити пізніше — там само),
    розгортання триває: власником ніколи не стає той, хто запускає скрипт.

.PARAMETER AllowSysadminAgentJobOwner
    Свідомий виняток DBA: дозволити власника завдань із роллю sysadmin
    (EcrAllowSysadminJobOwner=1). Без нього такий власник відхиляється.

.PARAMETER LegacyDatabase
    D-602: база старої системи (AF_Flarings*, AF_Air_HSE_Thermaloxidizer), де MSI створює роль лише
    читання ecr_legacy_reader і додає до неї -ServiceAccount. Не задано — типове MSI (ECR); такої бази на
    сервері немає — крок пропускається з рядком у ecr-install.log. Ролі (і ecr_service у -Database) MSI
    видає від імені того, хто запускає скрипт (Windows-автентифікація): йому потрібен db_owner в обох базах
    і ALTER ANY LOGIN, якщо логіну служби ще немає. З -SqlLogin ролі MSI не видає (попередження) — тоді
    скрипт DBA з інструкції встановлення, п. 2.3.

.EXAMPLE
    # Побачити повний план, нічого не роблячи в системі
    .\tools\deploy-ecr.ps1 -SqlInstance ECRUAT01 -Database ECR `
        -ServiceAccount 'DOMAIN\ecr-svc$' -Version 1.0.0 `
        -DataProtectionThumbprint '<відбиток з Cert:\LocalMachine\My>' `
        -HttpsThumbprint '<відбиток сертифіката HTTPS>' -AppPort 443 -WhatIf

.EXAMPLE
    # Перше розгортання на чистому сервері (порожня база — потрібен bootstrap)
    $cs = Read-Host -AsSecureString -Prompt 'Рядок підключення'
    $bp = Read-Host -AsSecureString -Prompt 'Пароль bootstrap-адміністратора'
    .\tools\deploy-ecr.ps1 -SqlInstance ECRUAT01 -Database ECR `
        -ServiceAccount 'DOMAIN\ecr-svc$' -Version 1.0.0 -ConnectionString $cs `
        -DataProtectionThumbprint '<відбиток з Cert:\LocalMachine\My>' `
        -HttpsThumbprint '<відбиток сертифіката HTTPS>' -AppPort 443 `
        -BootstrapPassword $bp -ConfigValues .\uat-config.json -FirstDeployment

.EXAMPLE
    # Стенд без сертифіката (явно і з попередженням): HTTP, cookie не Secure
    .\tools\deploy-ecr.ps1 -SqlInstance localhost -Database ECR -MsiPath .\Ecr.msi `
        -DataProtectionThumbprint '<відбиток>' -AllowHttp -AllowExpress

.NOTES
    Не переписує tools/build-msi.ps1, tools/sign-msi.ps1,
    tools/verify-msi.ps1, tools/verify-sql-scripts.ps1 — лише викликає їх
    (build-msi.ps1) або повторює перевірену послідовність (schema-крок).

    ⚠ Кожен .sql-файл — окрема sqlcmd-транзакція за замовчуванням (та сама
    поведінка, що вже в `verify-sql-scripts.ps1`/`09-commands.md` §3, не
    нова властивість цього оркестратора — файли з
    `src/Ecr.Infrastructure/Persistence/Sql/` цей PR не чіпає). Збій
    усередині файлу N лишає файли 1..N-1 застосованими повністю, N —
    можливо частково (залежно від внутрішніх операторів файлу), N+1..14 —
    не займаними взагалі. Оркестратор на цьому й зупиняється: наступний
    файл ніколи не запускається після невдалого.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)] [ValidatePattern('^[^"\r\n]+$')] [string] $SqlInstance,
    [string] $SqlLogin,
    [System.Security.SecureString] $SqlPassword,
    [switch] $TrustServerCertificate,
    [Parameter(Mandatory)] [ValidatePattern('^[^"\r\n]+$')] [string] $Database,
    [ValidatePattern('^[^"\r\n]+$')] [string] $ServiceAccount,
    [switch] $AllowComputerAccountDbLogin,
    [System.Security.SecureString] $ServicePassword,
    [System.Security.SecureString] $ConnectionString,
    [System.Security.SecureString] $BootstrapPassword,
    [string] $DataProtectionThumbprint,
    [string] $PreviousDataProtectionCertificateThumbprints,
    [string] $AllowedHosts,
    [string] $HttpsThumbprint,
    [ValidateRange(0, 65535)] [int] $HttpRedirectPort = 0,
    [switch] $BehindHttpsProxy,
    [switch] $AllowHttp,
    [int] $AppPort = 5000,
    [string] $ConfigValues,
    [string] $MsiPath,
    [ValidatePattern('^\d+\.\d+\.\d+$')] [string] $Version,
    [switch] $SkipSchema,
    [switch] $SkipBackupCheck,
    [switch] $SkipOtherNodesCheck,
    [ValidateRange(1, 720)] [int] $BackupMaxAgeHours = 24,
    [switch] $FirstDeployment,
    [switch] $CreateDatabaseIfMissing,
    [ValidateRange(10, 3600)] [int] $ReadyTimeoutSeconds = 180,
    [switch] $EnableWorker,
    [switch] $DisableWorker,
    [string] $TelemetryOtlpEndpoint,
    [ValidateSet('Grpc', 'HttpProtobuf')] [string] $TelemetryOtlpProtocol,
    [ValidateSet('Auto', 'Standard', 'Enterprise')] [string] $EditionMode,
    [switch] $AllowExpress,
    # OPS-5: власник завдань SQL Agent (14-agent-jobs.sql) — логін без sysadmin. Лапки, дужки й `;`
    # заборонені: значення йде змінною sqlcmd у рядковий літерал T-SQL.
    [ValidatePattern('^[^''"\[\];\r\n]{1,128}$')] [string] $AgentJobOwner,
    [switch] $AllowSysadminAgentJobOwner,
    # AN-10 (D-265): довірений акаунт для ролі БД `ecr_viewer` («бачить усе»,
    # лише читання; роль створює 05-rpt-views.sql). Порожньо — роль порожня.
    # НЕ акаунт служби EcrApi/EcrWorker.
    [string] $ViewerAccount,
    # D-602: база старої системи для ролі ecr_legacy_reader (MSI LEGACY_DB); лапки заборонені — йде в командний рядок msiexec.
    [ValidatePattern('^[^"\r\n]{1,128}$')] [string] $LegacyDatabase
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# ⛔ Q-217 (реальний прогін): PowerShell перетворює КОЖЕН запис нативної
# команди в stderr на запис у потоці помилок, і $ErrorActionPreference =
# 'Stop' зупиняє скрипт на цьому записі незалежно від коду виходу —
# "npm warn deprecated ..." зупинило build-msi.ps1 саме так. Не про
# $PSNativeCommandUseErrorActionPreference (за замовчуванням і так
# $false — попередня версія цього фікса міняла її на те саме значення).
# Єдине надійне джерело істини — фактичний код виходу.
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

$root      = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$buildMsi  = Join-Path $root 'tools\build-msi.ps1'
$configPath = Join-Path $env:ProgramData 'ECR\config\appsettings.Production.json'

# ⛔ Q-219: два джерела схеми. `tools/build-installer.ps1` кладе готові
# `sql\` і `migration.sql` ПОРУЧ із цим самим файлом — так улаштований
# самодостатній `Ecr-Setup-*.exe` (payload розпаковується в один каталог
# із deploy-ecr.ps1, `IncludeAllContentForSelfExtract`). Якщо їх нема —
# це прогін із дерева репозиторію (розробка/CI/`-MsiPath` напряму), і
# джерело — `src/Ecr.Infrastructure`, як і раніше; тоді потрібні
# `dotnet-ef` і .NET SDK на цій самій машині. Пакований варіант — єдиний,
# що годиться для дійсно чистого сервера (жодного SDK, жодного клону
# репозиторію) — саме це й було метою Q-219.
$packagedSqlDir     = Join-Path $PSScriptRoot 'sql'
$packagedMigration  = Join-Path $PSScriptRoot 'migration.sql'
$isPackagedSchema   = (Test-Path $packagedSqlDir) -and (Test-Path $packagedMigration)

$sqlDir    = if ($isPackagedSchema) { $packagedSqlDir } else { Join-Path $root 'src\Ecr.Infrastructure\Persistence\Sql' }
$migration = if ($isPackagedSchema) { $packagedMigration } else { Join-Path $artifacts 'migration.sql' }

function Write-Step {
    param([string] $Text)
    Write-Host ""
    Write-Host "== $Text ==" -ForegroundColor Cyan
}

function ConvertFrom-SecureStringPlain {
    param([System.Security.SecureString] $Secure)
    if (-not $Secure) { return $null }
    $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try { [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

# ⚠ Чиста функція, без реєстру, — єдиний спосіб перевірити (D-134) саме
# логіку злиття без прав адміністратора й без реального ключа служби:
# чужі записи Environment мають лишитись незайманими, змінюється лише
# запис з іменем $Name (замінюється, якщо вже був, інакше додається).
#
# ⛔ `return ,(...)` — КОМА ОБОВ'ЯЗКОВА. Без неї PowerShell розгортає
# масив з ОДНИМ елементом назад у скаляр на виході з функції (класична
# пастка): $result.Count і далі показує 1 (ETS-властивість скаляра теж
# дорівнює 1), але $result[0] тоді індексує СИМВОЛ рядка, а не елемент
# масиву — і Set-ItemProperty -Type MultiString отримає рядок замість
# REG_MULTI_SZ-масиву. Проявляється ЛИШЕ коли в реєстрі опиняється рівно
# один запис (типово — перше встановлення без інших змінних служби), тож
# без D-134 на порожньому масиві цей конкретний випадок легко не помітити.
function Merge-ServiceEnvironmentEntry {
    param(
        [string[]] $Existing,
        [Parameter(Mandatory)] [string] $Name,
        [Parameter(Mandatory)] [string] $Value
    )

    $prefix = "$Name="
    # Null and empty entries are dropped: SCM stops reading REG_MULTI_SZ at the first empty string,
    # so one empty entry hides every variable after it. On a fresh install $Existing arrives as $null
    # (`if (...) { @(...) } else { @() }` unrolls @() to $null), and piping $null keeps one $null.
    $untouched = @($Existing | Where-Object { $_ -and $_ -notlike "$prefix*" })
    return ,([string[]]($untouched + "$prefix$Value"))
}

# ⚠ Windows Installer/MSI не має механізму передати змінну оточення в
# процес служби (D-11 забороняє appsettings.json, а ServiceInstall у WiX
# не бере оточення взагалі) — реєстр служби це єдиний канал, яким сам
# Windows SCM користується для застосунків, що читають ASP.NET Core
# `AddEnvironmentVariables`. Саме злиття — в Merge-ServiceEnvironmentEntry
# вище; тут лише читання й запис реєстру.
function Set-ServiceEnvironmentVariable {
    param(
        [Parameter(Mandatory)] [string] $ServiceName,
        [Parameter(Mandatory)] [string] $Name,
        [Parameter(Mandatory)] [string] $Value
    )

    $keyPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    if (-not (Test-Path $keyPath)) {
        throw "Немає ${keyPath}: службу $ServiceName ще не встановлено (крок 3 мав відбутися першим)."
    }

    $prop = Get-ItemProperty -Path $keyPath -Name Environment -ErrorAction SilentlyContinue
    $existing = if ($prop) { @($prop.Environment) } else { @() }
    $updated = Merge-ServiceEnvironmentEntry -Existing $existing -Name $Name -Value $Value

    Set-ItemProperty -Path $keyPath -Name Environment -Value $updated -Type MultiString
}

# ⛔ L10-04 (аудит 2026-10-03), D-282: SQL-логін служби дозволено, але його
# пароль у рядку підключення лежить у Services\<служба>\Environment, а ключі
# служб за стандартним ACL читає BUILTIN\Users — пароль бачив би кожен
# локальний користувач. Тоді ключ служби отримує захищений ACL: лише SYSTEM
# (SCM читає Environment сам і передає процесу) і Administrators. Get-Service,
# services.msc і WMI ходять через SCM, а не через реєстр, тож не страждають.
function Test-ConnectionStringHasPassword {
    param([Parameter(Mandatory)] [string] $ConnectionString)
    $builder = [System.Data.Common.DbConnectionStringBuilder]::new()
    # ⚠ set_ConnectionString, не `.ConnectionString =`: builder — IDictionary, і
    # PowerShell присвоєння властивості перетворює на ключ "ConnectionString"
    # (знайшов CI, D5a).
    $builder.set_ConnectionString($ConnectionString)
    foreach ($key in 'Password', 'Pwd') {
        if ($builder.ContainsKey($key) -and "$($builder[$key])") { return $true }
    }
    return $false
}

# ⛔ S2-01 (аудит 2026-10-09b): чи несе Environment служби секрет — рядок
# підключення (ECR_ConnectionStrings__*) чи канал секретів (ECR_Secrets__*,
# ConfigurationSecretProvider; runbook §2). Чиста функція над REG_MULTI_SZ-записами
# `ІМ'Я=значення`; ім'я без урахування регістру (як змінні оточення Windows),
# порожнє значення — не секрет.
function Test-ServiceEnvironmentHasSecret {
    param([string[]] $Entries)
    foreach ($entry in @($Entries)) {
        if ("$entry" -match '^ECR_(Secrets|ConnectionStrings)__[^=]+=.') { return $true }
    }
    return $false
}

# ⛔ N5-02 (аудит 2026-10-09): власник теки зберігає право WRITE_DAC попри будь-який
# DACL. Якщо %ProgramData%\ECR (або config/logs) ЗАЗДАЛЕГІДЬ створив локальний
# користувач, MSI виставить захищений DACL, але власником лишиться він — і зможе
# повернути собі доступ до конфігу (bootstrap.secret, appsettings.Production.json)
# й журналу. Довіряємо лише SYSTEM і BUILTIN\Administrators; інакше ВІДМОВА
# до msiexec, а не мовчазне виправлення: вміст такої теки міг підготувати хтось
# інший, і адміністратор має його оглянути.
function Test-TrustedOwnerSid {
    param([string] $Sid)
    return ($Sid -eq 'S-1-5-18' -or $Sid -eq 'S-1-5-32-544')   # SYSTEM, BUILTIN\Administrators
}

function Assert-EcrFolderOwner {
    param([Parameter(Mandatory)] [string[]] $Path)
    foreach ($folder in $Path) {
        if (-not (Test-Path -LiteralPath $folder)) { continue }   # свіжа установка: теку створить msiexec (власник SYSTEM)
        $owner = (Get-Acl -LiteralPath $folder).GetOwner([System.Security.Principal.SecurityIdentifier])
        if (-not (Test-TrustedOwnerSid $owner.Value)) {
            $name = try { $owner.Translate([System.Security.Principal.NTAccount]).Value } catch { $owner.Value }
            throw ("Власник теки $folder — $name ($($owner.Value)), а не SYSTEM чи Administrators: власник зберігає " +
                "право змінювати права на теку попри захищений ACL з MSI (N5-02). Огляньте вміст теки (її міг підготувати " +
                "не адміністратор), віддайте її Administrators (takeown /F `"$folder`" /A /R /D Y) і запустіть скрипт знову.")
        }
    }
}

# ⛔ N5-04 (аудит 2026-10-09): ключ EcrWorker читає не лише SCM, а й САМ EcrApi —
# RecalculationWorkerProbe відкриває його через Registry.OpenSubKey (KEY_READ),
# щоб відрізнити Missing/Disabled/Installed. Під gMSA без ACE це давало б
# Unknown (стани Missing/Disabled приховано). Тому для EcrWorker передається
# -ReadAccount = -ServiceAccount: один ACE ReadKey. Новий секрет цим не
# відкривається: Environment EcrWorker містить той самий рядок підключення, що вже
# в Environment EcrApi, а обидві служби працюють під одним обліковим записом.
# Альтернативу (ServiceController.StartType через SCM) відкинуто: це зміна коду в
# src/ (+ пакет ServiceController) заради тієї самої видимості. Без
# -ServiceAccount служби під LocalSystem, який і так має повний доступ.
function Protect-ServiceRegistryKey {
    param(
        [Parameter(Mandatory)] [string] $ServiceName,
        [string] $ReadAccount
    )
    $keyPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    $acl = Get-Acl -Path $keyPath
    $acl.SetAccessRuleProtection($true, $false)
    $acl.Access | ForEach-Object { $acl.RemoveAccessRule($_) | Out-Null }
    foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {   # SYSTEM, BUILTIN\Administrators
        $acl.AddAccessRule([System.Security.AccessControl.RegistryAccessRule]::new(
            [System.Security.Principal.SecurityIdentifier]::new($sid), 'FullControl',
            'ContainerInherit', 'None', 'Allow'))
    }
    if ($ReadAccount) {
        $readSid = try { ([System.Security.Principal.NTAccount]::new($ReadAccount)).Translate([System.Security.Principal.SecurityIdentifier]) }
                   catch { throw "Не вдалося визначити SID облікового запису служби '$ReadAccount' для читання ключа ${ServiceName}: $($_.Exception.Message)" }
        $acl.AddAccessRule([System.Security.AccessControl.RegistryAccessRule]::new(
            $readSid, 'ReadKey', 'ContainerInherit', 'None', 'Allow'))
    }
    Set-Acl -Path $keyPath -AclObject $acl
}

# ⚠ Директива №13 (Q-215): bootstrap-пароль — ОДНОРАЗОВИЙ, на відміну від
# рядка підключення. У реєстрі служби він лишався б назавжди. Файл з ACL на
# -ServiceAccount; застосунок сам читає й видаляє його при старті
# (BootstrapSecretFile.cs, окрема зміна на боці .NET).
function Set-BootstrapSecretFile {
    param(
        [Parameter(Mandatory)] [string] $ConfigFolder,
        [Parameter(Mandatory)] [string] $Password,
        [Parameter(Mandatory)] [string] $Principal   # DOMAIN\ecr-svc$, DOMAIN\user, чи NT AUTHORITY\SYSTEM
    )

    $path = Join-Path $ConfigFolder 'bootstrap.secret'

    # ⛔ L10-02: спершу ПОРОЖНІЙ файл із захищеним ACL і власником
    # Administrators, і лише потім пароль. Раніше пароль писався у файл з
    # успадкованим ACL і обмежувався вже після — вікно, у яке файл читав
    # будь-хто з правом читання теки. Наявний файл (міг підкласти хтось
    # інший і лишити собі WRITE_DAC як власник) — видаляється, не
    # перезаписується. Застосунок приймає лише файл із власником
    # Administrators/SYSTEM (BootstrapSecretFile.UntrustedOwner).
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    New-Item -ItemType File -Path $path -Force | Out-Null

    $acl = Get-Acl -Path $path
    $acl.SetAccessRuleProtection($true, $false)   # прибрати успадкування — не звичайний файл конфігу
    $acl.Access | ForEach-Object { $acl.RemoveAccessRule($_) | Out-Null }
    $acl.SetOwner([System.Security.Principal.NTAccount]::new('BUILTIN\Administrators'))

    $account = New-Object System.Security.Principal.NTAccount($Principal)
    $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new(
        $account, 'Read,Delete', 'Allow'))
    $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new(
        'BUILTIN\Administrators', 'FullControl', 'Allow'))

    Set-Acl -Path $path -AclObject $acl

    Set-Content -LiteralPath $path -Value $Password -Encoding UTF8 -NoNewline
}

# ⚠ Окрема функція, а не вбудований код кроку 4: єдиний спосіб перевірити
# цю логіку по-справжньому (D-134), не проганяючи весь конвеєр до msiexec
# (реальний, а не заповнювач appsettings.Production.json — той самий факт
# майданчика, якого цей скрипт не вигадує).
#
# ⛔ L10-05: Windows PowerShell 5.1 (`powershell -File tools\deploy-ecr.ps1` — так
# запускають runbook і install-guide) НЕ парсить JSON із коментарями, а заповнювач,
# який кладе MSI, їх містить (`//`). Без цього `Test-ConfigIsPlaceholder` повертав
# $false, і `-ConfigValues` на першій установці не застосовувався ніколи. Коментарі
# вирізаються тут: цілорядкові `//` і блокові `/* */`.
function ConvertFrom-JsoncFile {
    param([Parameter(Mandatory)] [string] $Path)

    $raw = Get-Content $Path -Raw -Encoding UTF8
    $raw = [regex]::Replace($raw, '(?m)^\s*//.*$', '')
    $raw = [regex]::Replace($raw, '/\*.*?\*/', '', 'Singleline')
    return $raw | ConvertFrom-Json -ErrorAction Stop
}

# ⛔ S2-07 (аудит 2026-10-09b): -ConfigValues пишеться в %ProgramData%\ECR\config\appsettings.Production.json,
# який за ACL теки читає кожен локальний користувач (Users: читання), а правило «секрети ніколи у файлі»
# (D-11) ніде не примушувалось: скопійований appsettings.Development.json із ConnectionStrings чи Secrets
# тихо ставав читабельним для всіх. Чиста функція: розібраний JSON → текст відмови або $null. Відмова —
# верхній розділ ConnectionStrings чи Secrets (без урахування регістру, і як плоский ключ «Secrets:Назва»,
# який конфігурація читає так само). Інші значення не чіпає: сумнівні імена ключів (Password тощо) — не
# предмет цієї перевірки.
function Get-ConfigValuesProblem {
    param([AllowNull()] $Values)

    if ($null -eq $Values -or $Values -isnot [System.Management.Automation.PSCustomObject]) { return $null }
    $found = @($Values.PSObject.Properties | ForEach-Object { $_.Name } | Where-Object {
            $section = ([string] $_).Split(':')[0].Trim()
            $section -ieq 'ConnectionStrings' -or $section -ieq 'Secrets'
        } | Sort-Object -Unique)
    if (-not $found.Count) { return $null }
    return ("-ConfigValues містить секретний розділ: $($found -join ', '). Файл appsettings.Production.json читає кожен " +
        "локальний користувач (Users), тож секрети й рядок підключення туди не пишуться (D-11). Нічого не змінено. " +
        "Рядок підключення — -ConnectionString; решта секретів — лише в Environment служби (runbook §2). " +
        "Приберіть ці розділи з файлу й повторіть запуск.")
}

function Test-ConfigIsPlaceholder {
    param([string] $Path)

    if (-not (Test-Path $Path)) { return $true }

    try {
        $existing = ConvertFrom-JsoncFile -Path $Path
        return @($existing.PSObject.Properties).Count -eq 0
    }
    catch {
        # Не парситься як JSON — не наш заповнювач; не чіпаємо і не вгадуємо.
        return $false
    }
}

# ⚠ Чиста функція (D-134): рішення про редакцію SQL Server без мережі —
# перевіряється на готових значеннях SERVERPROPERTY, а не лише на живому
# інстансі (Standard/Express/2014 на машині розробника немає).
# Вхід — EngineEdition, ProductVersion, Edition (рядок). Вихід:
#   Name  — людська назва (Standard / Enterprise / Developer / Evaluation / Express),
#   Mode  — значення Database:EditionMode для запису, або $null (не записувати),
#   Stop  — причина зупинки розгортання, або $null,
#   Note  — пояснення вибору для друку.
#
# ⛔ Developer і Evaluation мають EngineEdition = 3, як Enterprise (04-environment.md
# §6), але відрізняються рядком Edition. Для них — Standard: це стенди, а
# ліцензія продуктиву, під яку їх наближають, невідома; Standard — базова
# редакція, бюджет має витримуватися на ній (D-103). Enterprise пишеться лише
# за справжнього «Enterprise Edition».
function Resolve-SqlEdition {
    param(
        [Parameter(Mandatory)] [int] $EngineEdition,
        [Parameter(Mandatory)] [string] $ProductVersion,
        [string] $Edition = '',
        [switch] $AllowExpress
    )

    $parts = $ProductVersion.Split('.')
    $major = 0
    $build = 0
    [void] [int]::TryParse($parts[0], [ref] $major)
    if ($parts.Count -gt 2) { [void] [int]::TryParse($parts[2], [ref] $build) }

    $name = switch ($EngineEdition) {
        2 { 'Standard' }
        3 {
            if ($Edition -match 'Developer') { 'Developer' }
            elseif ($Edition -match 'Evaluation') { 'Evaluation' }
            else { 'Enterprise' }
        }
        4 { 'Express' }
        default { "EngineEdition $EngineEdition" }
    }

    $result = [pscustomobject]@{ Name = $name; Major = $major; Mode = $null; Stop = $null; Note = '' }

    # ⛔ Підлога — 2016 SP1 (13.0.4001): до SP1 партиціонування, columnstore і
    # компресія лише в Enterprise, OPENJSON і CREATE OR ALTER — з 2016 SP1.
    if ($major -lt 13 -or ($major -eq 13 -and $build -lt 4001)) {
        $result.Stop = "SQL Server $ProductVersion ($name) нижче мінімальної версії 2016 SP1 (13.0.4001): " +
            "модель архівації (партиціонування, columnstore, компресія) і OPENJSON там недоступні."
        return $result
    }

    switch ($name) {
        'Standard'   { $result.Mode = 'Standard' }
        'Enterprise' { $result.Mode = 'Enterprise' }
        'Developer'  { $result.Mode = 'Standard'; $result.Note = 'Developer = Enterprise за можливостями, але це стенд: режим Standard (D-103).' }
        'Evaluation' { $result.Mode = 'Standard'; $result.Note = 'Evaluation = Enterprise на 180 днів: режим Standard, щоб не залежати від тимчасової ліцензії.' }
        'Express' {
            if ($AllowExpress) {
                $result.Mode = 'Standard'
                $result.Note = 'Express дозволено -AllowExpress (dev): завдань SQL Agent не буде, межа 10 ГБ на базу.'
            }
            else {
                $result.Stop = "SQL Server Express непридатний для розгортання: немає SQL Server Agent " +
                    "(регламентні завдання 14-agent-jobs.sql не створюються), межа 10 ГБ на базу. " +
                    "Для dev-стенда — явний дозвіл -AllowExpress."
            }
        }
        default {
            $result.Note = "Невідома редакція ($name) — Database:EditionMode не записується, застосунок визначить сам (Auto)."
        }
    }

    return $result
}

# ⚠ Чиста функція (D-134): чи писати ECR_Database__EditionMode і яке значення.
# Порядок пріоритету — явне завжди сильніше за визначене:
#   1. -EditionMode              → писати його;
#   2. значення у файлі майданчика → НЕ писати (змінна оточення перекрила б
#      файл, ProgramDataConfiguration.cs);
#   3. значення вже в Environment → НЕ писати (оператор чи попереднє розгортання);
#   4. визначена редакція         → писати її;
#   5. інакше                     → не писати (застосунок — Auto).
function Resolve-EditionModeWrite {
    param(
        [string] $Explicit,
        [string] $Detected,
        [string] $FileValue,
        [string] $EnvironmentValue
    )

    if ($Explicit) { return [pscustomobject]@{ Write = $true; Value = $Explicit; Reason = "явно, -EditionMode $Explicit" } }
    if ($FileValue) { return [pscustomobject]@{ Write = $false; Value = $FileValue; Reason = "задано у appsettings.Production.json ($FileValue) — не перезаписую" } }
    if ($EnvironmentValue) { return [pscustomobject]@{ Write = $false; Value = $EnvironmentValue; Reason = "уже в Environment служби ($EnvironmentValue) — не перезаписую" } }
    if ($Detected) { return [pscustomobject]@{ Write = $true; Value = $Detected; Reason = "визначено за редакцією SQL Server" } }
    return [pscustomobject]@{ Write = $false; Value = $null; Reason = 'редакцію не визначено — застосунок визначить сам (Auto)' }
}

# Database:EditionMode з файлу майданчика або $null. Файл, що не парситься, —
# теж $null: крок 5 уже попередив про нього, вгадувати не беремося.
function Get-ConfiguredEditionMode {
    param([string] $Path)

    if (-not (Test-Path $Path)) { return $null }
    try { $json = ConvertFrom-JsoncFile -Path $Path }
    catch { return $null }
    if (-not $json -or -not $json.PSObject.Properties['Database']) { return $null }
    $database = $json.Database
    if (-not $database -or -not $database.PSObject.Properties['EditionMode']) { return $null }
    $value = [string] $database.EditionMode
    if ([string]::IsNullOrWhiteSpace($value)) { return $null }
    return $value
}

# Значення змінної з Environment служби або $null (служби ще немає — теж $null).
function Get-ServiceEnvironmentValue {
    param(
        [Parameter(Mandatory)] [string] $ServiceName,
        [Parameter(Mandatory)] [string] $Name
    )

    $keyPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    $prop = Get-ItemProperty -Path $keyPath -Name Environment -ErrorAction SilentlyContinue
    if (-not $prop) { return $null }
    $entry = @($prop.Environment) | Where-Object { $_ -like "$Name=*" } | Select-Object -First 1
    if (-not $entry) { return $null }
    return $entry.Substring($Name.Length + 1)
}

# ⛔ R5-U1/U1-05 (аудит 2026-10-09): MajorUpgrade перевстановлює службу й СТИРАЄ її Environment, а
# скрипт пише лише те, що йому передали. ECR_Secrets__* (PI/SQL-джерела), ECR_Jobs__Workers__*,
# ECR_PiWebApi__AllowedHosts__*, попередні відбитки DP і телеметрія зникали, і крок 7 зараховував
# «sources Unhealthy» як успіх. Тому: знімок Environment обох служб ДО msiexec (лише в пам'яті процесу,
# на диск не пишеться), після msiexec — повернення ВСЬОГО, чого в новому Environment немає, і лише потім
# кроки 4–5: явні параметри скрипта й рішення (транспорт, режим Api) перекривають старе значення.
function Get-ServiceEnvironmentEntries {
    param([Parameter(Mandatory)] [string] $ServiceName)

    $prop = Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName" -Name Environment -ErrorAction SilentlyContinue
    if (-not $prop) { return , ([string[]] @()) }
    return , ([string[]] @(@($prop.Environment) | Where-Object { $_ }))
}

# ⛔ R9-F5/F5-02 (аудит 2026-10-10): порт першої адреси ASPNETCORE_URLS ('https://+:443;http://+:80' → 443)
# або $null, якщо адреси немає чи порт не розпізнано. Чиста функція.
function Get-UrlsPrimaryPort {
    param([AllowNull()] [AllowEmptyString()] [string] $Urls)

    if (-not $Urls) { return $null }
    $first = @($Urls -split ';' | Where-Object { $_.Trim() }) | Select-Object -First 1
    if (-not $first) { return $null }
    $port = 0
    if ($first.Trim() -match '^[A-Za-z][A-Za-z0-9+.-]*://[^/]*:(\d{1,5})(/.*)?$' -and
        [int]::TryParse($Matches[1], [ref] $port) -and $port -ge 1 -and $port -le 65535) {
        return $port
    }
    return $null
}

# ⛔ R9-F5/F5-02: MSI порт не пам'ятає (APP_PORT типово 5000), а крок 4 перезаписує ASPNETCORE_URLS з
# -AppPort. Оновлення без -AppPort (runbook §10.3, «ті самі параметри») переносило службу з 443 на 5000, і
# крок 7, що опитує вже новий порт, друкував «Готово» — а всі користувачі отримували відмову з'єднання.
# Чиста функція: Environment служби EcrApi (знімок) + новий порт + чи задано -AppPort явно → текст відмови
# або $null. Явний -AppPort — свідомий намір (зокрема й зміна порту); служби ще немає — нема що зберігати.
function Get-AppPortChangeProblem {
    param(
        [AllowNull()] [AllowEmptyCollection()] [string[]] $CurrentEnvironment,
        [Parameter(Mandatory)] [int] $AppPort,
        [bool] $AppPortBound
    )

    if ($AppPortBound) { return $null }
    $urls = $null
    foreach ($entry in @($CurrentEnvironment)) {
        if ($entry -and $entry.StartsWith('ASPNETCORE_URLS=', [System.StringComparison]::OrdinalIgnoreCase)) {
            $urls = $entry.Substring('ASPNETCORE_URLS='.Length)
            break
        }
    }
    if (-not $urls) { return $null }
    $current = Get-UrlsPrimaryPort -Urls $urls
    if ($null -ne $current -and $current -eq $AppPort) { return $null }
    $shown = if ($null -eq $current) { "адресу '$urls' (порт не розпізнано)" } else { "порт $current ('$urls')" }
    return ("Служба EcrApi зараз слухає $shown, а -AppPort не задано (типове $AppPort): оновлення змінило б " +
        "адресу для всіх користувачів, а крок 7 перевірив би вже новий порт і сказав би «Готово». Нічого не змінено. " +
        "Передайте -AppPort з поточним портом (або з новим — свідомо).")
}

# Чиста функція (PSS-28): значення -AllowedHosts → Value (нормалізоване) або Problem (текст відмови).
# `*` — рівно одне (без імен поряд); інакше перелік через `;`: імена вузла без схеми/шляху, з необов'язковим портом,
# провідний `*.` дозволений, IPv6 — у дужках. Не `*` — додається `localhost` (проби кроку 7 ідуть з `Host: localhost`).
function Resolve-AllowedHosts {
    param([AllowNull()] [string] $Value)

    if ([string]::IsNullOrWhiteSpace($Value)) {
        return [pscustomobject]@{ Value = $null; Problem = "-AllowedHosts порожній: вкажіть `*` або імена вузла через `;` (наприклад ecr.example.kz;ecr)." }
    }
    $trimmed = $Value.Trim()
    if ($trimmed -eq '*') { return [pscustomobject]@{ Value = '*'; Problem = $null } }

    $label = '[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?'
    $pattern = "^(?:(?:\*\.)?$label(?:\.$label)*|\[[0-9A-Fa-f:.]+\])$"
    $names = [System.Collections.Generic.List[string]]::new()
    foreach ($raw in ($trimmed -split ';')) {
        $name = $raw.Trim()
        if (-not $name) { continue }
        if ($name -eq '*') {
            return [pscustomobject]@{ Value = $null; Problem = "-AllowedHosts: `*` не поєднується з іменами — або рівно `*`, або перелік імен." }
        }
        if ($name -notmatch $pattern) {
            $hasPort = if ($name.StartsWith('[')) { $name.Contains(']:') } else { $name.Contains(':') -and -not $name.Contains('://') }
            $why = if ($hasPort) {
                "«$name» містить порт: HostFiltering ASP.NET Core порівнює імена БЕЗ порту, тому такий запис не збігається з жодним запитом і замкне всіх користувачів. Вкажіть ім'я без порту (наприклад ecr.example.kz)."
            } else {
                "«$name» не ім'я вузла (без схеми, шляху й порту; провідний `*.` допускається)."
            }
            return [pscustomobject]@{ Value = $null; Problem = "-AllowedHosts: $why" }
        }
        if (-not ($names | Where-Object { $_ -ieq $name })) { $names.Add($name) }
    }
    if (-not $names.Count) {
        return [pscustomobject]@{ Value = $null; Problem = "-AllowedHosts не містить жодного імені: вкажіть `*` або імена вузла через `;`." }
    }
    if (-not ($names | Where-Object { $_ -ieq 'localhost' })) { $names.Add('localhost') }
    return [pscustomobject]@{ Value = ($names -join ';'); Problem = $null }
}

# Чиста функція: записи знімка, імен яких немає в поточному Environment, — ім'я → значення
# (порядок знімка; перший запис з іменем виграє, як у Windows). Імена — без урахування регістру.
function Get-EnvironmentEntriesToRestore {
    param(
        [AllowNull()] [AllowEmptyCollection()] [string[]] $Snapshot,
        [AllowNull()] [AllowEmptyCollection()] [string[]] $Current
    )

    $present = @{}
    foreach ($entry in @($Current)) {
        if ($entry -and $entry.IndexOf('=') -gt 0) { $present[$entry.Substring(0, $entry.IndexOf('='))] = $true }
    }
    $restore = [ordered]@{}
    foreach ($entry in @($Snapshot)) {
        if (-not $entry -or $entry.IndexOf('=') -le 0) { continue }
        $name = $entry.Substring(0, $entry.IndexOf('='))
        if ($present.ContainsKey($name) -or $restore.Contains($name)) { continue }
        $restore[$name] = $entry.Substring($name.Length + 1)
    }
    return $restore
}

# Чиста функція (U1-05, D-267): попередні відбитки DP = явні ∪ ті, що вже були в Environment ∪ ПОТОЧНИЙ
# відбиток попередньої установки, якщо його змінено. Інакше заміна сертифіката через майстер (у ньому
# поля «попередні» немає) робила старі ключі кільця нечитабельними: сеанси й захищені ними секрети
# (пароль SMTP, секрети каналів) переставали розшифровуватися. Новий поточний відбиток — ніколи не в
# переліку. $null — писати нічого. Відсутній у сховищі «попередній» застосунок лише попереджає.
function Resolve-PreviousDataProtectionThumbprints {
    param(
        [string] $Explicit,
        [string] $SnapshotPrevious,
        [string] $SnapshotCurrent,
        [string] $NewCurrent
    )

    $new = ConvertTo-NormalizedThumbprint $NewCurrent
    $list = [System.Collections.Generic.List[string]]::new()
    foreach ($raw in @(([string] $Explicit) -split '[;,]') + @(([string] $SnapshotPrevious) -split '[;,]') + @([string] $SnapshotCurrent)) {
        $thumbprint = ConvertTo-NormalizedThumbprint $raw
        if ($thumbprint -and $thumbprint -ne $new -and -not $list.Contains($thumbprint)) { $list.Add($thumbprint) }
    }
    if (-not $list.Count) { return $null }
    return ($list -join ';')
}

# ⚠ Чиста функція (як Merge-ServiceEnvironmentEntry): прибрати запис $Name,
# чужі — незаймані. Та сама кома в `return ,(...)` і з тієї ж причини.
function Remove-ServiceEnvironmentEntry {
    param(
        [string[]] $Existing,
        [Parameter(Mandatory)] [string] $Name
    )

    return ,([string[]] @($Existing | Where-Object { $_ -notlike "$Name=*" }))
}

function Remove-ServiceEnvironmentVariable {
    param(
        [Parameter(Mandatory)] [string] $ServiceName,
        [Parameter(Mandatory)] [string] $Name
    )

    $keyPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    $prop = Get-ItemProperty -Path $keyPath -Name Environment -ErrorAction SilentlyContinue
    if (-not $prop) { return }
    $updated = Remove-ServiceEnvironmentEntry -Existing @($prop.Environment) -Name $Name
    if ($updated.Count -eq 0) { Remove-ItemProperty -Path $keyPath -Name Environment }
    else { Set-ItemProperty -Path $keyPath -Name Environment -Value $updated -Type MultiString }
}

# Значення вкладеного ключа з файлу майданчика (наприклад, Jobs → Queue → Mode)
# або $null: немає файлу, не парситься, немає ключа, порожнє значення.
function Get-ConfiguredValue {
    param(
        [string] $Path,
        [Parameter(Mandatory)] [string[]] $Keys
    )

    if (-not $Path -or -not (Test-Path $Path)) { return $null }
    try { $node = ConvertFrom-JsoncFile -Path $Path }
    catch { return $null }
    foreach ($key in $Keys) {
        if ($null -eq $node -or -not $node.PSObject.Properties[$key]) { return $null }
        $node = $node.$key
    }
    $value = [string] $node
    if ([string]::IsNullOrWhiteSpace($value)) { return $null }
    return $value
}

# ⛔ I2-2 (чиста функція): ставити службу EcrWorker чи ні. Типово — так
# (замір I2-2: ізоляція лейну default, межа пам'яті процесу, Api 162 МБ проти
# 367). Винятки:
#   -DisableWorker          → ні;
#   -EnableWorker           → так, навіть на Express (явний вибір для стенда);
#   SQL Server Express      → ні: dev-стенд (-AllowExpress), перерахунок у
#                             процесі Api, як до I2-2;
#   редакція невідома (-WhatIf, SERVERPROPERTY не виконувався) → так, з приміткою.
function Resolve-WorkerDeployment {
    param(
        [switch] $EnableWorker,
        [switch] $DisableWorker,
        [string] $EditionName
    )

    if ($EnableWorker -and $DisableWorker) {
        throw '-EnableWorker і -DisableWorker разом — оберіть одне.'
    }
    if ($DisableWorker) {
        return [pscustomobject]@{ Enabled = $false; Reason = 'вимкнено явно (-DisableWorker)' }
    }
    if ($EnableWorker) {
        return [pscustomobject]@{ Enabled = $true; Reason = 'явно (-EnableWorker)' }
    }
    if ($EditionName -eq 'Express') {
        return [pscustomobject]@{ Enabled = $false
            Reason = 'SQL Server Express — dev-стенд: перерахунок у процесі Api (увімкнути — -EnableWorker)' }
    }
    if (-not $EditionName) {
        return [pscustomobject]@{ Enabled = $true
            Reason = 'типово; редакцію SQL Server не визначено (-WhatIf) — на Express воркера не буде' }
    }
    return [pscustomobject]@{ Enabled = $true; Reason = 'типово (I2-2)' }
}

# ФВ-12.7 / НФ-8.6.2 (чиста функція): змінні середовища телеметрії для служб.
# Без -TelemetryOtlpEndpoint — порожній набір (нічого не чіпаємо). Адреса — лише
# абсолютна http(s): застосунок відхиляє іншу на старті (EcrConfigurationValidation),
# а тут краще зупинитись до запису в реєстр, ніж покласти службу.
function Resolve-TelemetryEnvironment {
    param(
        [string] $OtlpEndpoint,
        [string] $OtlpProtocol
    )

    $set = [ordered]@{}
    if ([string]::IsNullOrWhiteSpace($OtlpEndpoint)) {
        if ($OtlpProtocol) { throw '-TelemetryOtlpProtocol без -TelemetryOtlpEndpoint не має сенсу.' }
        return [pscustomobject]@{ Set = $set }
    }

    $uri = $null
    if (-not [Uri]::TryCreate($OtlpEndpoint.Trim(), [UriKind]::Absolute, [ref] $uri) -or $uri.Scheme -notin 'http', 'https') {
        throw "-TelemetryOtlpEndpoint має бути абсолютною адресою http(s)://..., отримано '$OtlpEndpoint'."
    }
    $set['ECR_Telemetry__Enabled'] = 'true'
    $set['ECR_Telemetry__OtlpEndpoint'] = $uri.AbsoluteUri
    if ($OtlpProtocol) { $set['ECR_Telemetry__OtlpProtocol'] = $OtlpProtocol }
    return [pscustomobject]@{ Set = $set }
}

# ⛔ I2-2 (чиста функція): режим перерахунку Api визначається ФАКТОМ виконавця,
# а не лише конфігом. Api з Executor = Worker лейн перерахунку НЕ бере
# (JobLaneMap.ApiLanes), тож Worker без служби = перерахунок без виконавця.
# Тому значення пишуться в Environment EcrApi (перекриває файл майданчика й
# appsettings.json) щоразу:
#   служба є  → Mode = Database, Executor = Worker (Worker без Database нічого
#               не дає: у режимі Quartz перерахунок однаково йде в Api);
#   служби нема → Executor = InProcess завжди; Mode = Quartz (варіант B заміру
#               I2-2), АЛЕ якщо файл майданчика задає Mode сам — запис Mode з
#               Environment прибирається, щоб рішення файлу діяло.
# Значення у файлі, що суперечать факту служби, не мовчки перекриваються — попередження.
function Resolve-JobExecutionConfig {
    param(
        [Parameter(Mandatory)] [bool] $WorkerEnabled,
        [string] $FileMode,
        [string] $FileExecutor
    )

    $modeName = 'ECR_Jobs__Queue__Mode'
    $executorName = 'ECR_Jobs__Recalculation__Executor'
    $set = [ordered]@{}
    $remove = @()
    $warnings = @()

    if ($WorkerEnabled) {
        $set[$modeName] = 'Database'
        $set[$executorName] = 'Worker'
        if ($FileMode -and $FileMode -ne 'Database') {
            $warnings += "appsettings.Production.json задає Jobs:Queue:Mode = $FileMode, але служба EcrWorker є: Environment EcrApi перекриває його на Database (вимкнути воркер — -DisableWorker)."
        }
        if ($FileExecutor -and $FileExecutor -ne 'Worker') {
            $warnings += "appsettings.Production.json задає Jobs:Recalculation:Executor = $FileExecutor, але служба EcrWorker є: Environment EcrApi перекриває його на Worker (вимкнути воркер — -DisableWorker)."
        }
    }
    else {
        $set[$executorName] = 'InProcess'
        if ($FileExecutor -and $FileExecutor -ne 'InProcess') {
            $warnings += "appsettings.Production.json задає Jobs:Recalculation:Executor = $FileExecutor, а служби EcrWorker немає: перерахунок лишився б без виконавця — Environment EcrApi перекриває його на InProcess."
        }
        if ($FileMode) { $remove += $modeName }
        else { $set[$modeName] = 'Quartz' }
    }

    return [pscustomobject]@{ Set = $set; Remove = [string[]] $remove; Warnings = [string[]] $warnings }
}

# ⛔ S2-04 (аудит 2026-10-09b, HU-13 Q3): відкат (runbook §9) спирається на копію
# бази, зроблену перед оновленням, — тож без неї схему не змінюємо. Чиста функція:
# $AgeMinutes — відповідь запиту до msdb.dbo.backupset (хвилини від останньої
# повної/диференційної копії або 'none'). $null — копія свіжа; інакше — причина
# відмови (з підказкою -SkipBackupCheck для автоматизації).
function Get-SchemaBackupProblem {
    param(
        [string] $AgeMinutes,
        [Parameter(Mandatory)] [int] $MaxAgeHours,
        [Parameter(Mandatory)] [string] $Database
    )

    $hint = ("Зробіть копію (BACKUP DATABASE [$Database] TO DISK = N'<шлях>' WITH COPY_ONLY, CHECKSUM; runbook §6.2) " +
        "і запустіть знову; якщо копію зроблено інакше (msdb іншого вузла, VSS-засіб без запису в msdb) — -SkipBackupCheck.")
    $raw = "$AgeMinutes".Trim()
    if (-not $raw -or $raw -eq 'none') {
        return "Копії бази $Database (повної чи диференційної) у msdb.dbo.backupset немає: відкат оновлення (runbook §9) був би неможливим. $hint"
    }
    $minutes = 0
    if (-not [int]::TryParse($raw, [ref] $minutes)) {
        return "Неочікувана відповідь на запит про копію бази ${Database}: '$raw'. $hint"
    }
    if ($minutes -gt $MaxAgeHours * 60) {
        return ("Остання копія бази $Database зроблена $([math]::Round($minutes / 60.0, 1)) год тому — старша за " +
            "-BackupMaxAgeHours ${MaxAgeHours}: відкат втратив би все введене після неї. $hint")
    }
    return $null
}

# ⛔ S2-04: схема змінюється лише без живого застосунку — стара версія не пише в
# нову схему (DROP TYPE у 15-cell-tvp.sql, передперевірки EF-міграцій між
# перевіркою й ALTER, ROLLBACK IMMEDIATE у 06-rcsi.sql). Спершу EcrWorker (бере
# задачі черги), потім EcrApi. Stop-Service -NoWait + WaitForStatus з межею, а не
# безмежне очікування Stop-Service: служба, що не зупинилась, — відмова ДО першого
# sqlcmd зі зміною. Повертає імена зупинених служб (крок 6 піднімає їх знову).
function Stop-EcrServicesForSchema {
    [CmdletBinding(SupportsShouldProcess)]
    param([ValidateRange(1, 2147483647)] [int] $TimeoutSeconds)

    # F192: зупинка EcrApi має право тривати Jobs:ShutdownTimeoutSeconds (задача, що не завершується за скасуванням).
    # Чекаємо на хвилину довше за неї. Environment служби перекриває файл майданчика; без обох — 120, як у appsettings.json.
    if (-not $PSBoundParameters.ContainsKey('TimeoutSeconds')) {
        $configured = Get-ServiceEnvironmentValue -ServiceName 'EcrApi' -Name 'ECR_Jobs__ShutdownTimeoutSeconds'
        if (-not $configured) { $configured = Get-ConfiguredValue -Path $configPath -Keys 'Jobs', 'ShutdownTimeoutSeconds' }
        $limit = 0
        if (-not [int]::TryParse("$configured", [ref] $limit) -or $limit -lt 1) { $limit = 120 }
        $TimeoutSeconds = [int] [math]::Min([long] $limit + 60, 2147483647)
    }

    $stopped = [System.Collections.Generic.List[string]]::new()
    foreach ($name in 'EcrWorker', 'EcrApi') {
        $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
        if (-not $svc -or "$($svc.Status)" -eq 'Stopped') { continue }
        if (-not $PSCmdlet.ShouldProcess($name, 'Stop-Service before schema change')) { continue }

        $info = Get-CimInstance -ClassName Win32_Service -Filter "Name='$name'" -ErrorAction SilentlyContinue
        $process = if ($info -and $info.ProcessId) { Get-Process -Id $info.ProcessId -ErrorAction SilentlyContinue }

        Stop-Service -Name $name -Force -NoWait
        try {
            $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds($TimeoutSeconds))
        }
        catch {
            throw ("Служба $name не зупинилась за $TimeoutSeconds с — схему НЕ змінено. Зупиніть її вручну " +
                "(Stop-Service $name) і запустіть скрипт знову. $($_.Exception.Message)")
        }

        # Служба буває Stopped на мить раніше, ніж закінчився її процес: доти він ще тримає базу. Не довше хвилини.
        for ($i = 0; $process -and $i -lt 120; $i++) {
            $still = Get-Process -Id $process.Id -ErrorAction SilentlyContinue
            if (-not $still -or $still.ProcessName -ne $process.ProcessName) { $process = $null; break }
            Start-Sleep -Milliseconds 500
        }
        if ($process) {
            throw ("Служба $name зупинилась, але її процес $($process.ProcessName) (PID $($process.Id)) ще працює — схему НЕ змінено. " +
                "Дочекайтеся його кінця (Get-Process -Id $($process.Id)) і запустіть скрипт знову.")
        }
        $stopped.Add($name)
    }
    return $stopped.ToArray()
}

# ⛔ R6-X4/X4-04: зупинена служба з типом запуску Automatic піднімається після перезавантаження
# (патчі ОС у вікні обслуговування) — СТАРА версія на вже новій схемі, якщо розгортання впало між
# кроками 2 і 6. Тому крок 2 після зупинки вимикає автозапуск (лише служб, що були Automatic:
# Manual/Disabled — свідомий вибір, не чіпаємо), а крок 6 повертає Automatic, якщо MSI (ServiceInstall
# Start="auto") ще не повернув його сам. Повертає імена вимкнених служб.
function Disable-EcrServicesAutoStart {
    [CmdletBinding(SupportsShouldProcess)]
    param()

    $disabled = [System.Collections.Generic.List[string]]::new()
    foreach ($name in 'EcrWorker', 'EcrApi') {
        $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
        if (-not $svc -or "$($svc.StartType)" -ne 'Automatic') { continue }
        if (-not $PSCmdlet.ShouldProcess($name, 'Set-Service -StartupType Disabled before schema change')) { continue }

        Set-Service -Name $name -StartupType Disabled
        $disabled.Add($name)
    }
    return $disabled.ToArray()
}

# ⛔ R6-X4/X4-04: пара до Disable-EcrServicesAutoStart — крок 6, ДО старту служб. Лише ті, що крок 2
# вимкнув, і лише якщо досі Disabled (MSI на кроці 3 зазвичай уже переписав тип запуску).
function Restore-EcrServicesAutoStart {
    [CmdletBinding(SupportsShouldProcess)]
    param([AllowNull()] [AllowEmptyCollection()] [string[]] $Names)

    $restored = [System.Collections.Generic.List[string]]::new()
    foreach ($name in @($Names | Where-Object { $_ })) {
        $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
        if (-not $svc -or "$($svc.StartType)" -ne 'Disabled') { continue }
        if (-not $PSCmdlet.ShouldProcess($name, 'Set-Service -StartupType Automatic')) { continue }

        Set-Service -Name $name -StartupType Automatic
        $restored.Add($name)
    }
    return $restored.ToArray()
}

# ⛔ R5-U1/U1-03 (аудит 2026-10-09): -FirstDeployment пропускає перевірку копії (S2-04/AN-117) і
# перевидаляє завдання Agent (14-agent-jobs.sql) — це режим ПОРОЖНЬОЇ бази. Автовизначення режиму
# свідомо немає (.PARAMETER FirstDeployment), але й хибний прапорець на живій базі не проходить:
# база з хоч однією застосованою міграцією EF — відмова до будь-якої зміни. Чиста функція: число
# рядків __EFMigrationsHistory (текст із sqlcmd) → текст відмови або $null. Нечислова відповідь —
# теж відмова (не знаємо — не обходимо копію).
function Get-FirstDeploymentProblem {
    param(
        [AllowNull()] [AllowEmptyString()] [string] $AppliedCount,
        [Parameter(Mandatory)] [string] $Database
    )

    $count = 0
    if (-not [int]::TryParse(([string] $AppliedCount).Trim(), [System.Globalization.NumberStyles]::None,
            [System.Globalization.CultureInfo]::InvariantCulture, [ref] $count)) {
        return "Не вдалося визначити, чи база $Database порожня (відповідь '$AppliedCount'). -FirstDeployment — лише для порожньої бази."
    }
    if ($count -eq 0) { return $null }
    return ("-FirstDeployment, але база $Database уже має $count застосованих міграцій — це ОНОВЛЕННЯ. Нічого не змінено. " +
        "Запустіть без -FirstDeployment (тоді перевіряється свіжа копія бази, S2-04), у майстрі — режим «Update». " +
        "Повтор першого розгортання, що впало ПІСЛЯ кроку 2 (схему вже накочено), — з -FirstDeployment -SkipSchema " +
        "-BootstrapPassword (у майстрі: «First deployment» + «Schema already applied by a previous attempt»). " +
        "Режим «Update» пароля bootstrap не передає — без нього в системі не буде жодного адміністратора (R9-F5/F5-01).")
}

# ⛔ R5-U1/U1-06 (аудит 2026-10-09): старіший пакет на новішій базі. Чиста функція: міграції бази
# (__EFMigrationsHistory) проти міграцій пакета (MigrationId у migration.sql) → текст відмови або $null.
# Хоч одна міграція бази, якої пакет не знає, — база новіша (або з іншої гілки): той самий критерій,
# що й SchemaValidator на старті Api, але ДО зміни схеми, а не після. Пакет без жодного MigrationId —
# зламаний migration.sql, теж відмова.
function Get-SchemaDowngradeProblem {
    param(
        [AllowNull()] [AllowEmptyCollection()] [string[]] $DatabaseMigrations,
        [AllowNull()] [AllowEmptyCollection()] [string[]] $PackageMigrations,
        [Parameter(Mandatory)] [string] $Database
    )

    $package = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($id in @($PackageMigrations)) { if ($id -and $id.Trim()) { [void] $package.Add($id.Trim()) } }
    if ($package.Count -eq 0) {
        return "У migration.sql пакета немає жодного MigrationId — пакет зламаний; схему $Database НЕ змінено."
    }

    $unknown = @(@($DatabaseMigrations) | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() } |
            Where-Object { -not $package.Contains($_) } | Sort-Object -Unique)
    if (-not $unknown.Count) { return $null }
    $shown = @($unknown | Select-Object -Last 3) -join ', '
    return ("База $Database новіша за цей пакет: $($unknown.Count) застосованих міграцій пакет не знає (останні: $shown). " +
        "Нічого не змінено. Старіший пакет на новішу базу не ставиться — відкат лише за runbook §9 " +
        "(відновити копію бази, msiexec /x поточної версії, потім попередній пакет).")
}

# ⛔ Y3-03 (аудит 2026-10-10): U1-06 дивиться лише на __EFMigrationsHistory, а реліз, що змінює тільки
# Sql/*.sql (TVP, процедури, тригери), має ті самі міграції EF, що й попередній. Старіший пакет тоді проходив
# U1-06, крок 2 повертав старі SQL-об'єкти (CREATE OR ALTER) і затирав штамп ECR.SchemaRelease меншою версією,
# а MSI відмовляв у пониженні (DowngradeError) уже після цього. Чиста функція: штамп бази (текст із sqlcmd) і
# версія пакета → текст відмови або $null. Відмова — лише коли ОБИДВА значення розбираються як [version] і
# штамп НОВІШИЙ за пакет ('incomplete:<версія>' рахується за свою версією: недокочений новіший реліз теж
# новіший); 'none'/порожньо/не-версія/'incomplete:unknown' — не відмова (база до X4-03, невідома версія).
# Той самий пакет (повтор після збою) і старіший штамп (звичайне оновлення) проходять.
function Get-SchemaStampDowngradeProblem {
    param(
        [AllowNull()] [AllowEmptyString()] [string] $Stamp,
        [AllowNull()] [AllowEmptyString()] [string] $Package,
        [Parameter(Mandatory)] [string] $Database
    )

    $stampText = ([string] $Stamp).Trim()
    if ($stampText.StartsWith('incomplete:', [System.StringComparison]::Ordinal)) { $stampText = $stampText.Substring('incomplete:'.Length).Trim() }
    $packageText = ([string] $Package).Trim()
    $stampVersion = $null
    $packageVersion = $null
    if (-not [version]::TryParse($stampText, [ref] $stampVersion)) { return $null }
    if (-not [version]::TryParse($packageText, [ref] $packageVersion)) { return $null }
    if ($stampVersion -le $packageVersion) { return $null }
    return ("Схему $Database накочено пакетом $stampText, новішим за цей ($packageText). Нічого не змінено. " +
        "Старіший пакет на новішу базу не ставиться (Sql/*.sql старого пакета повернули б старі TVP, процедури й тригери) — " +
        "відкат лише за runbook §9 (відновити копію бази, msiexec /x поточної версії, потім попередній пакет).")
}

# ⛔ R5-U1/U1-02 (аудит 2026-10-09): Stop-EcrServicesForSchema зупиняє служби лише
# ЦІЄЇ машини. За D-32 (≥2 вузли) EcrApi/EcrWorker інших вузлів працювали б далі
# старою версією на новій схемі (DROP TYPE TVP, ROLLBACK IMMEDIATE, задачі черги
# нового формату). Тому до зупинки й до першого sqlcmd зі зміною — запит до
# sys.dm_exec_sessions: сеанси застосунку (SqlClient / Application Name ECR*) з
# ІНШИХ хостів до -Database. Чиста функція: рядки запиту → текст відмови або $null.
# Повертає відмову ДО зупинки локальних служб — простою від відмови немає.
# ⛔ R6-X4/X4-01: без VIEW SERVER STATE sys.dm_exec_sessions показує лише ВЛАСНИЙ сеанс
# (фільтр видимості, не помилка дозволу) — нуль рядків означав би «не бачу», а не «нікого
# немає». Запит тоді повертає маркер $script:NoServerStateMarker, і це теж відмова (fail-closed).
$script:NoServerStateMarker = '#ECR-NO-VIEW-SERVER-STATE'
function Get-ForeignEcrSessionProblem {
    param(
        [AllowNull()] [AllowEmptyCollection()] [string[]] $Rows,
        [Parameter(Mandatory)] [string] $Database
    )

    $hosts = @(@($Rows) | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() } | Sort-Object -Unique)
    if ($hosts -contains '#ECR-NO-VIEW-SERVER-STATE') {
        return ("Не можу перевірити інші вузли: обліковому запису кроку схеми бракує VIEW SERVER STATE " +
            "(sys.dm_exec_sessions без нього показує лише власний сеанс). Схему $Database НЕ змінено й служби не зупинено. " +
            "DBA: GRANT VIEW SERVER STATE TO [<логін кроку схеми>]; або зупиніть EcrWorker і EcrApi на КОЖНОМУ вузлі " +
            "і вимкніть їм автозапуск (runbook §8), запустіть скрипт з -SkipOtherNodesCheck, а решту вузлів оновлюйте потім з -SkipSchema.")
    }
    if (-not $hosts.Count) { return $null }
    return ("До бази $Database під'єднано застосунок з інших вузлів: $($hosts -join ', '). Схему НЕ змінено й служби " +
        "не зупинено. Зупиніть EcrWorker і EcrApi на КОЖНОМУ вузлі (D-32, runbook §8), запустіть скрипт знову, а решту " +
        "вузлів оновлюйте потім з -SkipSchema. Якщо це не ECR (інша програма на SqlClient) — -SkipOtherNodesCheck.")
}

# ⛔ R6-X4/X4-03: версію схеми знають лише міграції EF, а половина схеми — поза EF (TVP у
# 15-cell-tvp.sql, процедури 03/04, в'юхи 05, тригери 10, aud.*/arc.*): реліз, що змінює лише
# Sql/*.sql, не додає рядка в __EFMigrationsHistory. Тому крок 2 (зі схемою) у кінці пише штамп
# релізу схеми — розширену властивість бази ECR.SchemaRelease = версія пакета, — а -SkipSchema
# звіряє його з пакетом ДО msiexec. Чиста функція: штамп (текст із sqlcmd) і версія пакета →
# текст відмови або $null. 'none'/порожньо — база до X4-03 (штампа ще немає): не відмова, бо
# інакше перший -SkipSchema після цього оновлення завжди падав би; попередження друкує виклик.
function Get-SchemaReleaseProblem {
    param(
        [AllowNull()] [AllowEmptyString()] [string] $Stamp,
        [AllowNull()] [AllowEmptyString()] [string] $Package,
        [Parameter(Mandatory)] [string] $Database
    )

    $stampText = ([string] $Stamp).Trim()
    if (-not $stampText -or $stampText -eq 'none') { return $null }
    $packageText = ([string] $Package).Trim()
    # ⛔ R7-Y3/Y3-02: крок 2 зі схемою ставить 'incomplete:<версія>' ДО першого скрипта і замінює його
    # версією лише після останнього. Такий штамп — крок 2 упав посередині: частину Sql/*.sql не накочено
    # (на першому релізі зі штампом без нього -SkipSchema бачив 'none' і пропускав). Відмова — на будь-якому пакеті.
    if ($stampText.StartsWith('incomplete:', [System.StringComparison]::Ordinal)) {
        $shownPackage = if ($packageText) { $packageText } else { '<версія пакета>' }
        return ("Оновлення схеми $Database почато і не завершено (штамп $stampText): крок 2 deploy-ecr.ps1 упав посередині, " +
            "частину Sql/*.sql не накочено. Ставиться пакет $shownPackage (-SkipSchema). Нічого не змінено. " +
            "Повторіть deploy-ecr.ps1 ЗІ схемою (без -SkipSchema, runbook §8) — скрипти ідемпотентні. " +
            "Якщо DBA докотив Sql/*.sql і migration.sql вручну — він же ставить штамп: " +
            "EXEC sys.sp_updateextendedproperty @name = N'ECR.SchemaRelease', @value = N'$shownPackage';")
    }
    if (-not $packageText) {
        return "Версію пакета не визначено (-MsiPath без ProductVersion?) — не можу звірити зі схемою $Database (штамп $stampText). Нічого не змінено."
    }
    if ($stampText -eq $packageText) { return $null }
    return ("Схему $Database накочено пакетом $stampText, а ставиться пакет $packageText (-SkipSchema). Нічого не змінено. " +
        "Спершу deploy-ecr.ps1 ЗІ схемою цим пакетом на одному вузлі (runbook §8), потім -SkipSchema на решті. " +
        "Якщо DBA накотив Sql/*.sql і migration.sql цього пакета вручну — він же ставить штамп: " +
        "EXEC sys.sp_updateextendedproperty @name = N'ECR.SchemaRelease', @value = N'$packageText';")
}

# ⛔ R6-X4/X4-03: версія пакета для штампа схеми — ProductVersion із самого MSI (той самий запит
# Property, що build-msi.ps1), бо збірки Api/Worker мають ту саму версію (-p:Version=$Version).
function Get-MsiProductVersion {
    param([Parameter(Mandatory)] [string] $Path)

    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.OpenDatabase($Path, 0)
    $view = $database.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = 'ProductVersion'")
    try {
        [void] $view.Execute()
        $record = $view.Fetch()
        if ($record) { return $record.StringData(1) }
        return $null
    }
    finally {
        [void] $view.Close()
        [void] [System.Runtime.InteropServices.Marshal]::ReleaseComObject($view)
        [void] [System.Runtime.InteropServices.Marshal]::ReleaseComObject($database)
        [void] [System.Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
    }
}

# ⛔ Чиста функція: чи потрібен .NET SDK цьому запуску. Його кличуть у двох місцях —
# `build-msi.ps1` (коли -MsiPath не задано) і `dotnet ef migrations script` (крок 2,
# коли схема не з пакета й немає -SkipSchema). Більше ніде: пакований запуск із
# готовим MSI обходиться без SDK (install-guide §2.1).
function Get-DotnetRequirement {
    param(
        [Parameter(Mandatory)] [bool] $HasMsiPath,
        [Parameter(Mandatory)] [bool] $SkipSchema,
        [Parameter(Mandatory)] [bool] $IsPackagedSchema
    )

    $reasons = @()
    if (-not $HasMsiPath) { $reasons += 'build-msi.ps1 (-MsiPath не задано)' }
    if (-not $SkipSchema -and -not $IsPackagedSchema) {
        $reasons += 'dotnet ef migrations script (схема не з пакета, без -SkipSchema)'
    }

    return [pscustomobject]@{ Required = ($reasons.Count -gt 0); Reasons = [string[]] $reasons }
}

# ⛔ S11: відбиток у тому вигляді, в якому його шукає застосунок
# (`AuthenticationSetup.FindCertificate`): без пробілів і нерозривних пробілів —
# з вікна сертифіката Windows його копіюють групами по два символи.
function ConvertTo-NormalizedThumbprint {
    param([string] $Thumbprint)
    if (-not $Thumbprint) { return '' }
    return (-join ($Thumbprint.ToCharArray() | Where-Object { [char]::IsLetterOrDigit($_) })).ToUpperInvariant()
}

# ⚠ Чиста функція (як Get-ReadinessVerdict): рішення кроку 1 про сертифікат
# Data Protection перевіряється на готовому об'єкті, без сховища сертифікатів.
# Вхід — нормалізований відбиток і знайдений сертифікат ($null — не знайдено).
# Вихід — текст причини відмови або $null, якщо все гаразд.
function Get-DataProtectionCertificateProblem {
    param(
        [string] $Thumbprint,
        $Certificate
    )

    if (-not $Thumbprint) {
        return ("-DataProtectionThumbprint не задано. Служба працює в Production, а там без сертифіката " +
            "застосунок не стартує (S11): ключі DataProtection у sec.DataProtectionKey у відкритому вигляді " +
            "дали б кожному, хто читає базу чи бекап, підробити сеанс будь-якого користувача. Постав сертифікат " +
            "із закритим ключем у Cert:\LocalMachine\My (ОДИН на всі вузли) і передай його відбиток.")
    }
    if (-not $Certificate) {
        return "Сертифіката з відбитком $Thumbprint немає в Cert:\LocalMachine\My. Імпортуй PFX (із закритим ключем) у сховище машини."
    }
    if (-not $Certificate.HasPrivateKey) {
        return ("Сертифікат $Thumbprint у Cert:\LocalMachine\My без закритого ключа (HasPrivateKey = False): " +
            "ним можна зашифрувати ключі кільця, але не розшифрувати — жоден сеанс не відкриється. Імпортуй PFX із закритим ключем.")
    }
    return $null
}

# ⛔ D14-08/R-01 (чиста функція): сертифікат HTTPS за відбитком. Провайдер
# ін'єктується (на живому скрипті — Cert:\LocalMachine\My, у тесті — фікстури),
# тож рішення перевіряється без сховища Windows. Вхід — нормалізований відбиток
# (ConvertTo-NormalizedThumbprint), провайдер `{ param($thumbprint) … }` (порожньо —
# не знайдено) і поточний час. Вихід — Code ('Ok' або код відмови), Problem (текст
# відмови або $null), Warning (текст або $null), Certificate. Відбиток у тексти НЕ
# потрапляє: журнал розгортання його зайвий раз не друкує.
function Get-HttpsCertificateProblem {
    param(
        [string] $Thumbprint,
        [Parameter(Mandatory)] [scriptblock] $Provider,
        [Parameter(Mandatory)] [datetime] $Now
    )

    function New-CertificateVerdict([string] $Code, $Problem, $Warning, $Certificate) {
        return [pscustomobject]@{ Code = $Code; Problem = $Problem; Warning = $Warning; Certificate = $Certificate }
    }

    if ($Thumbprint -notmatch '^[0-9A-Fa-f]{40}$') {
        return New-CertificateVerdict 'BadFormat' ("-HttpsThumbprint: очікується відбиток із 40 шістнадцяткових символів " +
            "(SHA-1, як у вікні сертифіката Windows або Get-ChildItem Cert:\LocalMachine\My).") $null $null
    }

    $certificate = & $Provider $Thumbprint
    if (-not $certificate) {
        return New-CertificateVerdict 'NotFound' ("Сертифіката HTTPS із заданим відбитком немає в Cert:\LocalMachine\My. " +
            "Імпортуй PFX (із закритим ключем) у сховище МАШИНИ (не поточного користувача).") $null $null
    }
    if (-not $certificate.HasPrivateKey) {
        return New-CertificateVerdict 'NoPrivateKey' ("Сертифікат HTTPS у Cert:\LocalMachine\My без закритого ключа (HasPrivateKey = False): " +
            "TLS ним не підняти. Імпортуй PFX із закритим ключем.") $null $null
    }
    if ($certificate.NotAfter -lt $Now) {
        return New-CertificateVerdict 'Expired' ("Сертифікат HTTPS прострочений (діяв до $($certificate.NotAfter.ToString('yyyy-MM-dd'))): " +
            "браузери відмовляться відкривати застосунок. Постав чинний сертифікат.") $null $null
    }
    if ($certificate.NotBefore -gt $Now) {
        return New-CertificateVerdict 'NotYetValid' ("Сертифікат HTTPS ще не чинний (діє з $($certificate.NotBefore.ToString('yyyy-MM-dd'))). " +
            "Перевір годинник сервера або постав чинний сертифікат.") $null $null
    }

    $warning = $null
    if (($certificate.NotAfter - $Now).TotalDays -lt 30) {
        $warning = "Сертифікат HTTPS спливає менш ніж за 30 днів ($($certificate.NotAfter.ToString('yyyy-MM-dd'))): заздалегідь плануй заміну й повтор deploy-ecr.ps1 з новим -HttpsThumbprint."
    }
    return New-CertificateVerdict 'Ok' $null $warning $certificate
}

# ⛔ D14-08/R-01 (чиста функція): що писати в Environment служби EcrApi для обраного
# транспорту. Обрано має бути РІВНО ОДИН режим — жодного HTTP «за замовчуванням»:
#   Https — `-HttpsThumbprint`: https://+:AppPort (+ http-порт перенаправлення), RequireHttps=true;
#   Proxy — `-BehindHttpsProxy`: http, RequireHttps=true (TLS завершує проксі, cookie Secure);
#   Http  — `-AllowHttp`: http, RequireHttps=false + попередження (лише стенд).
# Вхід — нормалізований відбиток ($null/'' — не задано). Вихід — Mode, Set (ім'я → значення),
# Remove (імена, що мають зникнути з Environment — лишки попереднього режиму), Warnings,
# ProbeScheme, Code/Problem (відмова: режиму не обрано, обрано кілька, некоректні порти).
# `ECR_Auth__RequireHttps` пишеться ЗАВЖДИ явно: стан командного рядка = бажаний стан, тож
# `false` від попереднього -AllowHttp не переживе перерозгортання з HTTPS.
function Resolve-TransportConfig {
    param(
        [string] $HttpsThumbprint,
        [switch] $BehindHttpsProxy,
        [switch] $AllowHttp,
        [Parameter(Mandatory)] [int] $AppPort,
        [int] $HttpRedirectPort = 0
    )

    function New-TransportVerdict([string] $Mode, $Set, [string[]] $Remove, [string[]] $Warnings, [string] $Scheme, [string] $Code, $Problem) {
        return [pscustomobject]@{ Mode = $Mode; Set = $Set; Remove = [string[]] $Remove; Warnings = [string[]] $Warnings
            ProbeScheme = $Scheme; Code = $Code; Problem = $Problem }
    }

    $chosen = 0
    if ($HttpsThumbprint) { $chosen++ }
    if ($BehindHttpsProxy) { $chosen++ }
    if ($AllowHttp) { $chosen++ }

    if ($chosen -eq 0) {
        return New-TransportVerdict '' ([ordered]@{}) @() @() '' 'NoTransport' ("Транспорт не обрано. Задай РІВНО ОДИН: " +
            "-HttpsThumbprint <відбиток сертифіката в Cert:\LocalMachine\My> (HTTPS, рекомендовано), " +
            "-BehindHttpsProxy (TLS завершується на проксі перед застосунком) або -AllowHttp (лише стенд: cookie сеансу " +
            "не Secure). Без цього вхід з інших машин не працюватиме: cookie Secure по HTTP не відсилається. " +
            "Параметр потрібен і на кожному оновленні. Деталі — docs/build/11-install-guide.md, розділ «HTTPS».")
    }
    if ($chosen -gt 1) {
        return New-TransportVerdict '' ([ordered]@{}) @() @() '' 'Ambiguous' ("-HttpsThumbprint, -BehindHttpsProxy і -AllowHttp взаємовиключні — обери одне.")
    }
    if ($AppPort -lt 1 -or $AppPort -gt 65535) {
        return New-TransportVerdict '' ([ordered]@{}) @() @() '' 'BadPort' "-AppPort $AppPort поза 1..65535."
    }
    if ($HttpRedirectPort -gt 0 -and -not $HttpsThumbprint) {
        return New-TransportVerdict '' ([ordered]@{}) @() @() '' 'RedirectWithoutHttps' "-HttpRedirectPort має сенс лише з -HttpsThumbprint: без HTTPS перенаправляти нікуди."
    }
    if ($HttpRedirectPort -gt 0 -and $HttpRedirectPort -eq $AppPort) {
        return New-TransportVerdict '' ([ordered]@{}) @() @() '' 'RedirectPortEqualsAppPort' "-HttpRedirectPort збігається з -AppPort ($AppPort): два протоколи на одному порту неможливі."
    }

    $urlsName = 'ASPNETCORE_URLS'
    $thumbName = 'ECR_Transport__Https__CertificateThumbprint'
    $portName = 'ECR_Transport__Https__Port'
    $requireName = 'ECR_Auth__RequireHttps'
    $set = [ordered]@{}
    $warnings = @()

    if ($HttpsThumbprint) {
        $urls = "https://+:$AppPort"
        if ($HttpRedirectPort -gt 0) {
            $urls += ";http://+:$HttpRedirectPort"
            $set[$portName] = [string] $AppPort
            $warnings += ("MSI відкриває в брандмауері лише порт ${AppPort}: для http-порту перенаправлення $HttpRedirectPort правило " +
                "додай сам (New-NetFirewallRule -DisplayName 'ECR redirect' -Direction Inbound -Protocol TCP -LocalPort $HttpRedirectPort -Action Allow).")
        }
        $set[$urlsName] = $urls
        $set[$thumbName] = $HttpsThumbprint
        $set[$requireName] = 'true'
        # ⚠ Не `$remove = if … { @() }`: порожній масив із if розгортається в $null.
        $remove = @()
        if ($HttpRedirectPort -le 0) { $remove = @($portName) }
        return New-TransportVerdict 'Https' $set $remove $warnings 'https' 'Ok' $null
    }

    $set[$urlsName] = "http://+:$AppPort"
    $remove = @($thumbName, $portName)

    if ($BehindHttpsProxy) {
        $set[$requireName] = 'true'
        $warnings += ("-BehindHttpsProxy: TLS має завершуватись на проксі; Kestrel слухає http на всіх інтерфейсах порту $AppPort — " +
            "закрий його брандмауером для всіх, крім проксі. Застосунок не довіряє X-Forwarded-*: HSTS і перенаправлення http→https — " +
            "на проксі. Без проксі вхід не працюватиме (cookie Secure). " +
            "S2-02: обмежувач входу бачить лише адресу проксі — одне вікно входу на всіх клієнтів; скрипт НЕ пише " +
            "ECR_Security__RateLimit__TrustForwardedFor і ECR_Security__RateLimit__KnownProxies (адресу проксі знає лише " +
            "той, хто його налаштував): виставте їх у Environment служби вручну, і повторіть після кожного оновлення MSI, " +
            "яке стирає Environment (runbook §2.1, https-certificate.md).")
        return New-TransportVerdict 'Proxy' $set $remove $warnings 'http' 'Ok' $null
    }

    $set[$requireName] = 'false'
    $warnings += ("-AllowHttp: служба працює по HTTP, cookie сеансу НЕ Secure (Auth:RequireHttps = false) — пароль і сеанс ідуть " +
        "відкритим текстом. Це режим СТЕНДА; на майданчику замовника постав сертифікат і використай -HttpsThumbprint. " +
        "Застосунок про це скаже на старті й жовтою перевіркою transport на /health/ready.")
    return New-TransportVerdict 'Http' $set $remove $warnings 'http' 'Ok' $null
}

# ⛔ D14-08/R-01: мережева половина кроку 7 для режиму Https. Invoke-WebRequest тут не годиться:
# сертифікат виписано на ім'я сервера, а зонд іде на localhost, — PowerShell 5.1 не вміє «пропустити
# перевірку» без глобального ServicePointManager (чіпати його в процесі майстра не можна), а
# scriptblock-колбек HttpClient виконується на потоці без runspace. Тому — SslStream зі
# синхронним колбеком і ПРИШПИЛЕННЯМ: приймається лише сертифікат із заданим відбитком, тобто зонд
# заодно доводить, що Kestrel віддає саме той сертифікат, який задав адміністратор. HTTP/1.0 — щоб
# відповідь не була chunked (тіло — усе після порожнього рядка). Повертає ту саму форму, що
# Invoke-ReadyProbe, плюс CertificateMatches ($null — рукостискання не відбулося).
function Invoke-PinnedHttpsProbe {
    param(
        [Parameter(Mandatory)] [int] $Port,
        [Parameter(Mandatory)] [string] $Path,
        [Parameter(Mandatory)] [string] $Thumbprint,
        [int] $TimeoutSeconds = 10
    )

    $result = [pscustomobject]@{ StatusCode = 0; Body = $null; CertificateMatches = $null }
    $tcp = New-Object System.Net.Sockets.TcpClient
    $ssl = $null
    try {
        $tcp.ReceiveTimeout = $TimeoutSeconds * 1000
        $tcp.SendTimeout = $TimeoutSeconds * 1000
        $tcp.Connect('127.0.0.1', $Port)

        $accept = [System.Net.Security.RemoteCertificateValidationCallback] { param($sender, $certificate, $chain, $errors) $true }
        $ssl = New-Object System.Net.Security.SslStream($tcp.GetStream(), $false, $accept)
        $ssl.AuthenticateAsClient('localhost', (New-Object System.Security.Cryptography.X509Certificates.X509CertificateCollection),
            [System.Security.Authentication.SslProtocols]::Tls12, $false)

        $served = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($ssl.RemoteCertificate)
        $result.CertificateMatches = ($served.Thumbprint -eq $Thumbprint.ToUpperInvariant())
        if (-not $result.CertificateMatches) { return $result }

        $request = [System.Text.Encoding]::ASCII.GetBytes("GET $Path HTTP/1.0`r`nHost: localhost`r`nConnection: close`r`n`r`n")
        $ssl.Write($request, 0, $request.Length)
        $ssl.Flush()

        $buffer = New-Object System.IO.MemoryStream
        $ssl.CopyTo($buffer)
        $text = [System.Text.Encoding]::UTF8.GetString($buffer.ToArray())
        $headerEnd = $text.IndexOf("`r`n`r`n")
        $lineEnd = $text.IndexOf("`r`n")
        if ($headerEnd -ge 0 -and $lineEnd -ge 0) {
            $result.StatusCode = [int] (($text.Substring(0, $lineEnd) -split ' ')[1])
            $result.Body = $text.Substring($headerEnd + 4)
        }
    }
    catch { $result.StatusCode = 0 }
    finally {
        if ($ssl) { $ssl.Dispose() }
        $tcp.Dispose()
    }
    return $result
}

# ⚠ ПЕРЕДУМОВИ — до будь-якої зміни системи (дешевша відмова тут, ніж на
# кроці 3 з наполовину встановленою службою).
Write-Step "Крок 1/7: передумови"

if (-not (Get-Command sqlcmd -ErrorAction SilentlyContinue)) {
    throw "sqlcmd не знайдено. Ним DBA виконує розгортання — без нього продовжувати нема сенсу."
}
# ⛔ .NET SDK потрібен лише там, де його реально кличуть (Get-DotnetRequirement):
# на чистому сервері з пакованою схемою і готовим MSI його немає й бути не мусить
# (install-guide §2.1, Q-219) — безумовна вимога тут зупиняла б саме цей сценарій.
$dotnetNeed = Get-DotnetRequirement -HasMsiPath ([bool] $MsiPath) -SkipSchema ([bool] $SkipSchema) `
    -IsPackagedSchema ([bool] $isPackagedSchema)
if ($dotnetNeed.Required -and -not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw (".NET SDK не знайдено, а він потрібен для: $($dotnetNeed.Reasons -join '; '). " +
        "На чистому сервері передай готовий -MsiPath і запускай із пакета майстра (sql\ і migration.sql поруч зі скриптом) " +
        "або -SkipSchema, якщо схему вже накотив DBA.")
}
if (-not $MsiPath -and -not $Version) {
    throw "Треба або -MsiPath (готовий Ecr.msi), або -Version (сам зберу через build-msi.ps1)."
}
if ($MsiPath -and -not (Test-Path $MsiPath)) {
    throw "MsiPath вказує на неіснуючий файл: $MsiPath"
}
if ($ServicePassword -and -not $ServiceAccount) {
    throw "-ServicePassword без -ServiceAccount — нема кому призначати пароль."
}
if ($ServicePassword) {
    Write-Warning ("SERVICE_PASSWORD потрапить у командний рядок msiexec і буде видимий " +
        "у списку процесів (Get-CimInstance Win32_Process) — MsiHiddenProperties ховає його " +
        "лише з /l*v логу, не зі списку процесів; це обмеження Windows Installer, не цього " +
        "скрипта. Уникнути цілком можна лише gMSA (без пароля).")
}
if ($ConfigValues -and -not (Test-Path $ConfigValues)) {
    throw "ConfigValues вказує на неіснуючий файл: $ConfigValues"
}
# ⛔ S2-07: секретні розділи — відмова ДО будь-якої зміни (а не посеред розгортання, коли файл уже пишеться).
if ($ConfigValues) {
    $configValuesProblem = Get-ConfigValuesProblem -Values (Get-Content $ConfigValues -Raw | ConvertFrom-Json -ErrorAction Stop)
    if ($configValuesProblem) { throw $configValuesProblem }
}
# ⛔ R6-X4/X4-03: версія пакета — штамп релізу схеми (крок 2 пише його, -SkipSchema звіряє).
$schemaRelease = if ($Version) { $Version } elseif ($MsiPath) { Get-MsiProductVersion -Path (Resolve-Path -LiteralPath $MsiPath).Path } else { $null }
# ФВ-12.7: недійсну адресу телеметрії відхиляємо ДО msiexec, а не посеред розгортання.
$telemetryDecision = Resolve-TelemetryEnvironment -OtlpEndpoint $TelemetryOtlpEndpoint -OtlpProtocol $TelemetryOtlpProtocol
if ($EnableWorker -and $DisableWorker) {
    throw '-EnableWorker і -DisableWorker разом — оберіть одне.'
}
if (-not $ConnectionString) {
    Write-Warning ("-ConnectionString не задано — застосунок впаде з InvalidOperationException " +
        "(D-11) при першій спробі стартувати, поки ECR_ConnectionStrings__Ecr не буде додано " +
        "вручну в HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment.")
}

# ⛔ S11: сертифікат Data Protection — ДО схеми й MSI. Служба без нього в
# Production не стартує, і дізнатися про це на кроці 6 означало б уже
# встановлену, але мертву службу. Лише читання сховища — тому й під -WhatIf.
$DataProtectionThumbprint = ConvertTo-NormalizedThumbprint $DataProtectionThumbprint
$dataProtectionCertificate = $null
if ($DataProtectionThumbprint) {
    $certPath = "Cert:\LocalMachine\My\$DataProtectionThumbprint"
    if (Test-Path $certPath) { $dataProtectionCertificate = Get-Item $certPath }
}
$certificateProblem = Get-DataProtectionCertificateProblem -Thumbprint $DataProtectionThumbprint `
    -Certificate $dataProtectionCertificate
if ($certificateProblem) { throw $certificateProblem }
Write-Host ("Сертифікат Data Protection: $DataProtectionThumbprint ($($dataProtectionCertificate.Subject)), " +
    "закритий ключ є. Обліковому запису служби потрібне право читання закритого ключа.") -ForegroundColor Green

# ⛔ D14-08/R-01: транспорт — ТАКОЖ до схеми й MSI. Без вибору (HTTPS, проксі чи явний
# -AllowHttp) зупинка: мовчки поставлений HTTP дав би службу, у яку не можна увійти з
# жодної іншої машини (cookie Secure по HTTP не відсилається). Сертифікат HTTPS —
# наявність, закритий ключ, строк; лише читання сховища, тому й під -WhatIf.
$HttpsThumbprint = ConvertTo-NormalizedThumbprint $HttpsThumbprint
$transport = Resolve-TransportConfig -HttpsThumbprint $HttpsThumbprint -BehindHttpsProxy:$BehindHttpsProxy `
    -AllowHttp:$AllowHttp -AppPort $AppPort -HttpRedirectPort $HttpRedirectPort
if ($transport.Problem) { throw $transport.Problem }

# PSS-28: -AllowedHosts перевіряється ТАКОЖ до схеми й MSI; не задано — нічого не змінюємо.
$allowedHostsValue = $null
if ($PSBoundParameters.ContainsKey('AllowedHosts')) {
    $allowedHostsDecision = Resolve-AllowedHosts -Value $AllowedHosts
    if ($allowedHostsDecision.Problem) { throw $allowedHostsDecision.Problem }
    $allowedHostsValue = $allowedHostsDecision.Value
}

if ($transport.Mode -eq 'Https') {
    $httpsCheck = Get-HttpsCertificateProblem -Thumbprint $HttpsThumbprint -Now (Get-Date) -Provider {
        param($thumbprint)
        $path = "Cert:\LocalMachine\My\$thumbprint"
        if (Test-Path $path) { Get-Item $path }
    }
    if ($httpsCheck.Problem) { throw $httpsCheck.Problem }
    if ($httpsCheck.Warning) { Write-Warning $httpsCheck.Warning }
    Write-Host ("Сертифікат HTTPS: $($httpsCheck.Certificate.Subject), діє до " +
        "$($httpsCheck.Certificate.NotAfter.ToString('yyyy-MM-dd')), закритий ключ є. " +
        "Обліковому запису служби потрібне право читання закритого ключа.") -ForegroundColor Green
}
Write-Host "Транспорт: $($transport.Mode) (ASPNETCORE_URLS = $($transport.Set['ASPNETCORE_URLS']))."
foreach ($warning in $transport.Warnings) { Write-Warning $warning }
# ⛔ R9-F5/F5-02: порт — ТАКОЖ до схеми й MSI; лише читання реєстру, тому й під -WhatIf.
$portProblem = Get-AppPortChangeProblem -CurrentEnvironment (Get-ServiceEnvironmentEntries -ServiceName 'EcrApi') `
    -AppPort $AppPort -AppPortBound $PSBoundParameters.ContainsKey('AppPort')
if ($portProblem) { throw $portProblem }

$sqlAuth = if ($SqlLogin) { @('-U', $SqlLogin) } else { @('-E') }

# ⛔ L10-04, D-333: `-C` (довіра до сертифіката SQL без перевірки) — лише за явним
# -TrustServerCertificate. Без нього сертифікат сервера перевіряється.
$sqlTrust = if ($TrustServerCertificate) { @('-C') } else { @() }
if ($TrustServerCertificate) {
    Write-Warning ("-TrustServerCertificate: сертифікат SQL Server НЕ перевіряється (sqlcmd -C). " +
        "Сервер не автентифікований — лише для самопідписаного сертифіката на стенді (D-333).")
}

# ⚠ Чиста функція (як Merge-ServiceEnvironmentEntry): без мережі, щоб рішення
# кроку 7 перевірялося на готових відповідях (D-134), а не лише на живому стенді.
# Вхід — код відповіді /health/ready і тіло (HealthReportDto: status, checks[]).
# Вихід — Outcome: 'Ready' (Healthy/Degraded), 'Warning' (Unhealthy ЛИШЕ через
# `sources`), 'Wait' (ще не готово — або відповіді немає, або Unhealthy інша);
# Status — загальний статус; Details — рядки про перевірки, що не Healthy.
#
# ⚠ `sources` — не провал розгортання: це зовнішній PI/SQL, недоступний з
# причин поза цим сервером, і ручне введення без нього працює (аудит, п. 7).
function Get-ReadinessVerdict {
    param(
        [int] $StatusCode,
        [string] $Body
    )

    $details = @()
    if ($StatusCode -eq 0 -or [string]::IsNullOrWhiteSpace($Body)) {
        return [pscustomobject]@{ Outcome = 'Wait'; Status = 'немає відповіді'; Details = $details }
    }

    try { $report = $Body | ConvertFrom-Json -ErrorAction Stop }
    catch { return [pscustomobject]@{ Outcome = 'Wait'; Status = "HTTP $StatusCode, тіло не JSON"; Details = $details } }

    # ⚠ Set-StrictMode Latest: звернення до відсутньої властивості — виняток.
    $status = if ($report.PSObject.Properties['status']) { [string] $report.status } else { '' }
    $checks = @()
    if ($report.PSObject.Properties['checks'] -and $report.checks) { $checks = @($report.checks) }

    foreach ($check in $checks) {
        if ([string] $check.status -ne 'Healthy') {
            $details += "$($check.name): $($check.status) — $($check.description)"
        }
    }

    $outcome = switch ($status) {
        'Healthy'  { 'Ready' }
        'Degraded' { 'Ready' }
        'Unhealthy' {
            $failing = @($checks | Where-Object { [string] $_.status -eq 'Unhealthy' } | ForEach-Object { [string] $_.name })
            if ($failing.Count -gt 0 -and @($failing | Where-Object { $_ -ne 'sources' }).Count -eq 0) { 'Warning' } else { 'Wait' }
        }
        default { 'Wait' }
    }

    return [pscustomobject]@{ Outcome = $outcome; Status = $status; Details = $details }
}

# Мережева половина кроку 7: код і тіло /health/ready, зокрема при 503 —
# Invoke-WebRequest на 503 кидає виняток, а звіт перевірок лежить саме в тілі.
function Invoke-ReadyProbe {
    param([Parameter(Mandatory)] [string] $Url)

    try {
        $resp = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 10
        return [pscustomobject]@{ StatusCode = [int] $resp.StatusCode; Body = [string] $resp.Content }
    }
    catch {
        $code = 0
        $body = $null
        $webResponse = $null
        if ($_.Exception.PSObject.Properties['Response']) { $webResponse = $_.Exception.Response }
        if ($webResponse) {
            $code = [int] $webResponse.StatusCode
            # ⚠ Windows PowerShell 5.1: ErrorDetails.Message на 503 порожній
            # (перевірено живим HttpListener), тіло є лише в потоці відповіді —
            # і читати його треба явно як UTF-8, бо описи перевірок кириличні.
            if ($webResponse -is [System.Net.HttpWebResponse]) {
                try {
                    $stream = $webResponse.GetResponseStream()
                    if ($stream.CanSeek) { $stream.Position = 0 }
                    $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
                    try { $body = $reader.ReadToEnd() } finally { $reader.Dispose() }
                }
                catch { $body = $null }
            }
            if ([string]::IsNullOrWhiteSpace($body) -and $_.ErrorDetails -and $_.ErrorDetails.Message) {
                $body = $_.ErrorDetails.Message                     # PowerShell 7
            }
        }
        return [pscustomobject]@{ StatusCode = $code; Body = $body }
    }
}

function Invoke-DeploySql {
    param(
        [Parameter(Mandatory)] [string] $TargetDb,
        [string] $Query,
        [string] $File,
        # Змінні sqlcmd (ім'я → значення) — лише для скриптів, які їх читають (14-agent-jobs.sql, OPS-5).
        # ⚠ Змінними ОТОЧЕННЯ, а не `-v`: sqlcmd 16 розбирає `-v ім'я=значення з пробілом` як невідомий
        # аргумент (перевірено: `NT SERVICE\…`), а змінну оточення бере як змінну скрипта без розбору.
        [hashtable] $Variables
    )

    $arguments = @('-S', $SqlInstance) + $sqlAuth + $sqlTrust + @('-b', '-I', '-d', $TargetDb)
    # ⛔ Sql/*.sql — UTF-8 без BOM: без `-f i:65001` sqlcmd читає їх у кодовій сторінці ANSI, і кирилиця
    # в THROW тригерів/процедур стає «Ð…» (живий Land, 05.11). `i:` — лише вхід; вивід не змінюється.
    $arguments += if ($File) { @('-f', 'i:65001', '-i', $File) } else { @('-Q', $Query) }
    $what = if ($File) { Split-Path -Leaf $File } else { $Query }

    if ($PSCmdlet.ShouldProcess("$SqlInstance / $TargetDb", "sqlcmd -i $what")) {
        $previousEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $names = @(if ($Variables) { $Variables.Keys })
        try {
            foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, [string] $Variables[$n], 'Process') }
            & sqlcmd @arguments
        }
        finally {
            foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, $null, 'Process') }
            $ErrorActionPreference = $previousEap
        }
        if ($LASTEXITCODE -ne 0) {
            throw "sqlcmd повернув $LASTEXITCODE на ${what}: файли до цього застосовані, ${what} і все після — ні."
        }
    }
}

# Запит із результатом (рядки виводу sqlcmd без заголовків, стовпці через '|').
# Під ShouldProcess, як і Invoke-DeploySql: -WhatIf — жодного sqlcmd. $null,
# якщо не виконувався.
function Invoke-DeployQuery {
    param(
        [Parameter(Mandatory)] [string] $TargetDb,
        [Parameter(Mandatory)] [string] $Query
    )

    $arguments = @('-S', $SqlInstance) + $sqlAuth + $sqlTrust + @('-b', '-I', '-h', '-1', '-W', '-s', '|', '-d', $TargetDb, '-Q', $Query)
    if (-not $PSCmdlet.ShouldProcess("$SqlInstance / $TargetDb", "sqlcmd -Q $Query")) { return $null }

    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & sqlcmd @arguments
    }
    finally {
        $ErrorActionPreference = $previousEap
    }
    if ($LASTEXITCODE -ne 0) {
        throw "sqlcmd повернув $LASTEXITCODE на запиті: $Query`n$($output -join "`n")"
    }
    return , @($output | Where-Object { $_ -and $_.Trim() })
}

# F205: the first plans after an update are made on the statistics the update found. Where the automatic update of statistics is
# off, the settings tables (schema cfg) may still carry those of a nearly empty table, and the report views read them wrongly:
# 119,877 pages for one project, 8,925 after a refresh (documents' own statistics fresh; SQL Server 2019). So step 2 ends with
# UPDATE STATISTICS of every settings table that has rows. All of them, not only those the scripts changed: the report views join
# nearly all, the wide ones are written by the program at its next start, and a repeated run cannot know what the fallen one changed.
# A table waits at most 5 s for a lock and has its own CATCH; no new table is begun after 60 s; the smallest come first.
# The list of the tables has one too: a session that changes a settings table and has not committed blocks the whole list, and then
# no table is refreshed ('failed|cfg.*|error').
# The tables of documents are not touched: they are large, their statistics belong to the maintenance of the database.
# Answer, one row per table: 'done|name', 'failed|name|error' or 'left|name'. No double quotes: the text goes through sqlcmd -Q.
function Get-SettingsStatisticsQuery {
    return @'
SET NOCOUNT ON;
SET LOCK_TIMEOUT 5000;
DECLARE @until datetime2 = DATEADD(second, 60, SYSUTCDATETIME()), @table sysname, @sql nvarchar(400);
DECLARE @tables TABLE (name sysname PRIMARY KEY, held bigint NOT NULL, state varchar(6) NOT NULL DEFAULT ('left'), error int NULL);
BEGIN TRY
    INSERT INTO @tables (name, held)
    SELECT t.name, SUM(p.rows)
      FROM sys.tables AS t
      JOIN sys.partitions AS p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
     WHERE t.schema_id = SCHEMA_ID(N'cfg')
     GROUP BY t.name
    HAVING SUM(p.rows) > 0;
END TRY
BEGIN CATCH
    SELECT CONCAT('failed|cfg.*|', ERROR_NUMBER(), ' ', ERROR_MESSAGE());
    RETURN;
END CATCH;
WHILE SYSUTCDATETIME() < @until
BEGIN
    SET @table = NULL;
    SELECT TOP (1) @table = name FROM @tables WHERE state = 'left' ORDER BY held, name;
    IF @table IS NULL BREAK;
    BEGIN TRY
        SET @sql = N'UPDATE STATISTICS cfg.' + QUOTENAME(@table) + N';';
        EXEC sys.sp_executesql @sql;
        UPDATE @tables SET state = 'done' WHERE name = @table;
    END TRY
    BEGIN CATCH
        UPDATE @tables SET state = 'failed', error = ERROR_NUMBER() WHERE name = @table;
    END CATCH;
END;
SELECT CONCAT(state, '|cfg.', name, '|' + CAST(error AS varchar(11))) FROM @tables ORDER BY held, name;
'@
}

# Never throws: old statistics make the first reads slow, a stopped update leaves the site without a program.
function Update-SettingsStatistics {
    $byHand = "Після оновлення виконайте UPDATE STATISTICS для таблиць схеми cfg (operations-runbook.md, §8), інакше перші звіти можуть читатися повільно."
    $query = Get-SettingsStatisticsQuery
    try {
        $rows = Invoke-DeployQuery -TargetDb $Database -Query $query
        if ($null -eq $rows) { return }   # -WhatIf
        $done = @($rows | Where-Object { $_ -like 'done|*' })
        $rest = @($rows | Where-Object { $_ -like 'failed|*' -or $_ -like 'left|*' })
        Write-Host "  Статистику таблиць налаштувань (схема cfg) оновлено: $($done.Count)." -ForegroundColor Green
        if ($rest.Count) {
            Write-Warning "Статистику НЕ оновлено для $($rest.Count) таблиць (failed - помилка або таблиця зайнята, left - вийшли 60 с): $($rest -join '; '). $byHand"
        }
    }
    catch {
        Write-Warning "Статистику таблиць налаштувань НЕ оновлено: $($_.Exception.Message.Replace($query, 'UPDATE STATISTICS cfg.*')) Розгортання триває. $byHand"
    }
}

$detectedEdition = $null
$stoppedForSchema = @()   # S2-04: служби, зупинені кроком 2 (крок 6 піднімає їх знову)
$disabledForSchema = @()  # R6-X4/X4-04: служби, яким крок 2 вимкнув автозапуск (крок 6 повертає)

try {
    # ⛔ Q-232: пароль виставляється ПЕРЕД першим-ліпшим викликом sqlcmd,
    # не після. Перевірка з'єднання нижче так само потребує автентифікації,
    # коли задано -SqlLogin, — раніше пароль з'являвся аж на кроці схеми, і
    # ця сама перевірка при SQL-автентифікації впала б без нього.
    if ($SqlPassword) { $env:SQLCMDPASSWORD = ConvertFrom-SecureStringPlain $SqlPassword }

    # Перевірка з'єднання — читає, нічого не змінює, але й вона під ShouldProcess:
    # контракт -WhatIf каже прямо «жодного sqlcmd», без винятків для читання.
    Invoke-DeploySql -TargetDb 'master' -Query 'SELECT 1;'

    # ── Редакція і версія SQL Server (D-206: система підлаштовується під
    # Standard або Enterprise, визначається під час інсталяції). До будь-якої
    # зміни: непридатний сервер зупиняє розгортання тут, а не на 01-filegroups.
    $editionRows = Invoke-DeployQuery -TargetDb 'master' -Query (
        "SET NOCOUNT ON; SELECT CAST(SERVERPROPERTY('EngineEdition') AS int), " +
        "CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)), " +
        "CAST(SERVERPROPERTY('ProductMajorVersion') AS nvarchar(16)), " +
        "CAST(SERVERPROPERTY('Edition') AS nvarchar(128));")
    if ($null -eq $editionRows) {
        Write-Host "  Редакцію SQL Server буде визначено запитом SERVERPROPERTY (-WhatIf: не виконується)." -ForegroundColor DarkGray
    }
    else {
        $fields = ([string] $editionRows[0]).Split('|')
        if ($fields.Count -lt 4) { throw "Неочікувана відповідь на запит редакції: $($editionRows -join ' / ')" }
        $detectedEdition = Resolve-SqlEdition -EngineEdition ([int] $fields[0].Trim()) `
            -ProductVersion $fields[1].Trim() -Edition $fields[3].Trim() -AllowExpress:$AllowExpress

        Write-Host ("  SQL Server: $($detectedEdition.Name), версія $($fields[1].Trim()) " +
            "(ProductMajorVersion $($fields[2].Trim()), EngineEdition $($fields[0].Trim()), «$($fields[3].Trim())»).")
        if ($detectedEdition.Note) { Write-Host "  $($detectedEdition.Note)" -ForegroundColor Yellow }
        if ($detectedEdition.Stop) { throw $detectedEdition.Stop }
    }

    # ⛔ R5-U1/U1-04 (аудит 2026-10-09): створювати базу — лише при ПЕРШОМУ розгортанні. Мотив Q-232
    # («не вимагати окремого кроку DBA») стосується саме його; при оновленні відсутня база означає хибне
    # чи типове ім'я -Database, і створена порожня база з переведеною на неї службою — простій із
    # «Готово» в кінці. Без -FirstDeployment -CreateDatabaseIfMissing нічого не створює.
    if ($CreateDatabaseIfMissing -and -not $FirstDeployment) {
        Write-Host ("  -CreateDatabaseIfMissing без -FirstDeployment не діє: оновлення ніколи не створює базу " +
            "(відсутня база = хибне ім'я -Database).") -ForegroundColor Yellow
    }
    if ($CreateDatabaseIfMissing -and $FirstDeployment) {
        # ⛔ Q-232 (директива людини, 2026-09-11): раніше відсутня база
        # ЗАВЖДИ зупиняла скрипт — адміністратор БД мав створити її
        # заздалегідь (`docs/build/11-install-guide.md` §0). Людина, що
        # запускає інсталятор, прямо дозволила автоматичне створення для
        # випадку, коли вона сама має право CREATE DATABASE. `sp_executesql`
        # — CREATE DATABASE не можна умовно виконати в тому самому пакеті,
        # що й IF (обмеження SQL Server), тому він — окремий динамічний
        # пакет усередині IF. Collation фіксовано тут же (02a §1.0) — не
        # лишається на волю дефолту інстансу; 01-filegroups.sql далі лише
        # ПЕРЕВІРЯЄ його, не задає.
        Invoke-DeploySql -TargetDb 'master' -Query @"
IF DB_ID('$Database') IS NULL
BEGIN
    DECLARE @sql nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(N'$Database') + N' COLLATE Latin1_General_100_CI_AS_SC;';
    EXEC sp_executesql @sql;
END
"@
    }
    else {
        # Текст — ASCII: sqlcmd друкує його як є, а SqlPreflight майстра шукає 'database missing'.
        Invoke-DeploySql -TargetDb 'master' -Query ("IF DB_ID('$Database') IS NULL RAISERROR('database missing: " +
            "$($Database.Replace("'", "''").Replace('%', '%%')) does not exist on this instance. An update never creates it - check -Database " +
            "(first deployment: -FirstDeployment -CreateDatabaseIfMissing).', 16, 1);")
    }

    # ⛔ N5-02: теки з попередньої установки/підкладені заздалегідь — лише читання, до msiexec.
    # ⛔ R7-Y3/Y3-01: і ДО кроку 2 — відмова тут нічого не змінила; після кроку 2 вона лишала нову
    # схему під старими бінарниками й службами в Disabled (простій до повтору).
    $programDataEcr = Join-Path $env:ProgramData 'ECR'
    Assert-EcrFolderOwner -Path $programDataEcr, (Join-Path $programDataEcr 'config'), (Join-Path $programDataEcr 'logs')

    # ---------------------------------------------------------------------
    if ($SkipSchema) {
        Write-Step "Крок 2/7: схема — ПРОПУЩЕНО (-SkipSchema)"

        # ⛔ R6-X4/X4-03: схему не змінюємо, але й не ставимо пакет на схему іншого релізу —
        # лише читання, відмова ДО msiexec.
        $stampRows = Invoke-DeployQuery -TargetDb $Database -Query (
            "SET NOCOUNT ON; SELECT ISNULL((SELECT CAST(value AS nvarchar(64)) FROM sys.extended_properties " +
            "WHERE class = 0 AND name = N'ECR.SchemaRelease'), N'none');")
        if ($null -eq $stampRows) {
            Write-Host "  Штамп релізу схеми буде звірено з пакетом запитом до sys.extended_properties (-WhatIf: не виконується)." -ForegroundColor DarkGray
        }
        else {
            $stamp = [string] (@($stampRows) | Select-Object -First 1)
            $releaseProblem = Get-SchemaReleaseProblem -Stamp $stamp -Package $schemaRelease -Database $Database
            if ($releaseProblem) { throw $releaseProblem }
            if (-not $stamp -or $stamp.Trim() -eq 'none') {
                Write-Host ("  ⚠ У $Database ще немає штампа релізу схеми (ECR.SchemaRelease): її накочено до R6-X4 або вручну — " +
                    "відповідність схеми пакету $schemaRelease не звірено.") -ForegroundColor Yellow
            }
            else {
                Write-Host "  Схему $Database накочено цим самим пакетом ($schemaRelease)." -ForegroundColor Green
            }
        }
    }
    else {
        Write-Step "Крок 2/7: схема ($Database на $SqlInstance)"

        # ⛔ S2-04 (HU-13 Q3): свіжа копія — ДО зупинки служб (немає копії — немає й простою).
        if ($FirstDeployment) {
            # ⛔ R5-U1/U1-03: -FirstDeployment обходить перевірку копії (і перевидаляє завдання Agent) — лише
            # на базі без жодної застосованої міграції. Майстер типово стояв на «First deployment», тож
            # оновлення живої бази цим режимом ішло без копії.
            $appliedRows = Invoke-DeployQuery -TargetDb $Database -Query (
                "SET NOCOUNT ON; IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL SELECT 0 " +
                "ELSE SELECT COUNT(*) FROM dbo.__EFMigrationsHistory;")
            if ($null -eq $appliedRows) {
                Write-Host "  Що база порожня (-FirstDeployment), буде перевірено запитом до __EFMigrationsHistory (-WhatIf: не виконується)." -ForegroundColor DarkGray
            }
            else {
                $firstProblem = Get-FirstDeploymentProblem -AppliedCount ([string] (@($appliedRows) | Select-Object -First 1)) -Database $Database
                if ($firstProblem) { throw $firstProblem }
            }
            Write-Host "  Копію бази не перевіряю: -FirstDeployment (порожня база)." -ForegroundColor DarkGray
        }
        elseif ($SkipBackupCheck) {
            Write-Host ("  ⚠ Копію бази не перевіряю (-SkipBackupCheck): відкат (runbook §9) можливий лише з копії, " +
                "зробленої перед оновленням, — за неї відповідає той, хто запускає.") -ForegroundColor Yellow
        }
        else {
            $backupRows = Invoke-DeployQuery -TargetDb 'master' -Query (
                "SET NOCOUNT ON; SELECT ISNULL(CAST(DATEDIFF(MINUTE, MAX(backup_finish_date), GETDATE()) AS nvarchar(20)), N'none') " +
                "FROM msdb.dbo.backupset WHERE database_name = N'$($Database.Replace("'", "''"))' AND type IN ('D', 'I');")
            if ($null -eq $backupRows) {
                Write-Host "  Свіжість копії бази буде перевірено запитом до msdb.dbo.backupset (-WhatIf: не виконується)." -ForegroundColor DarkGray
            }
            else {
                $backupProblem = Get-SchemaBackupProblem -AgeMinutes ([string] (@($backupRows) | Select-Object -First 1)) `
                    -MaxAgeHours $BackupMaxAgeHours -Database $Database
                if ($backupProblem) { throw $backupProblem }
                Write-Host "  Копія бази ${Database}: не старша за $BackupMaxAgeHours год (msdb.dbo.backupset)." -ForegroundColor Green
            }
        }

        if ($isPackagedSchema) {
            Write-Host "  migration.sql уже в пакеті — dotnet ef не викликається (немає SDK на чистому сервері)." -ForegroundColor DarkGray
        }
        elseif ($PSCmdlet.ShouldProcess($migration, 'dotnet ef migrations script --idempotent')) {
            New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
            Invoke-NativeStep "dotnet ef migrations script" {
                dotnet ef migrations script --idempotent `
                    --project (Join-Path $root 'src\Ecr.Infrastructure') `
                    --startup-project (Join-Path $root 'src\Ecr.Infrastructure') `
                    --output $migration
            }
        }

        # ⛔ R5-U1/U1-06: база новіша за пакет — відмова до зупинки служб і до першого sqlcmd -i.
        # Інакше 03/04/05/10/15-*.sql старішої версії (CREATE OR ALTER) повертали старі процедури й
        # тригери на новішу базу, і лише потім MSI відмовляв у пониженні версії (DowngradeError).
        if (-not (Test-Path $migration)) {
            Write-Host "  Чи база не новіша за пакет, буде перевірено за migration.sql (-WhatIf: файла ще немає)." -ForegroundColor DarkGray
        }
        else {
            $packageMigrations = @([regex]::Matches((Get-Content -LiteralPath $migration -Raw),
                    "\[MigrationId\]\s*=\s*N'(\d{14}_[^']+)'") | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
            $databaseMigrations = Invoke-DeployQuery -TargetDb $Database -Query (
                "SET NOCOUNT ON; IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NOT NULL " +
                "SELECT MigrationId FROM dbo.__EFMigrationsHistory;")
            if ($null -eq $databaseMigrations) {
                Write-Host "  Чи база не новіша за пакет, буде перевірено запитом до __EFMigrationsHistory (-WhatIf: не виконується)." -ForegroundColor DarkGray
            }
            else {
                $downgradeProblem = Get-SchemaDowngradeProblem -DatabaseMigrations $databaseMigrations `
                    -PackageMigrations $packageMigrations -Database $Database
                if ($downgradeProblem) { throw $downgradeProblem }
            }
        }

        # ⛔ Y3-03: і за штампом релізу схеми (X4-03), а не лише за міграціями EF — до зупинки служб і до
        # першого sqlcmd зі зміною. Реліз лише з Sql/*.sql міграцій не додає, тож U1-06 його не бачить.
        $stampGateRows = Invoke-DeployQuery -TargetDb $Database -Query (
            "SET NOCOUNT ON; SELECT ISNULL((SELECT CAST(value AS nvarchar(64)) FROM sys.extended_properties " +
            "WHERE class = 0 AND name = N'ECR.SchemaRelease'), N'none');")
        if ($null -eq $stampGateRows) {
            Write-Host "  Чи штамп релізу схеми не новіший за пакет, буде перевірено запитом до sys.extended_properties (-WhatIf: не виконується)." -ForegroundColor DarkGray
        }
        else {
            $stampDowngradeProblem = Get-SchemaStampDowngradeProblem -Stamp ([string] (@($stampGateRows) | Select-Object -First 1)) `
                -Package $schemaRelease -Database $Database
            if ($stampDowngradeProblem) { throw $stampDowngradeProblem }
        }

        # ⛔ Та сама послідовність, що verify-sql-scripts.ps1 (docs/build/
        # 09-commands.md §3): 11 ПЕРЕД 07 (інакше aud.* лишиться на PRIMARY),
        # 06 — останнім (бере базу в ексклюзивне користування).
        # ⚠ 09-seed.sql тут НЕМАЄ НІКОЛИ — DML, застосунок виконує сам при
        # першому старті. 14-agent-jobs.sql — лише при -FirstDeployment.
        $scripts = [System.Collections.Generic.List[string]]::new()
        $scripts.AddRange([string[]](
            '01-filegroups.sql', '02-partitions.sql', '<migration>',
            '11-audit-tables.sql', '07-partition-tables.sql', '08-system-tables.sql',
            '12-archive-tables.sql', '13-cache-table.sql', '03-archive-proc.sql',
            '04-partition-maintenance.sql', '05-rpt-views.sql', '17-rpt-datasets.sql',
            '18-document-issue-counts.sql', '15-cell-tvp.sql',
            '10-triggers.sql', '06-rcsi.sql'
        ))
        if ($FirstDeployment) { $scripts.Add('14-agent-jobs.sql') }
        # ⛔ OPS-5: завдання Agent — лише з явним власником без sysadmin (-AgentJobOwner). Без нього скрипт не
        # виконується зовсім: раніше власником ставав той, хто розгортає (sysadmin). На Express завдань і так
        # немає (14-agent-jobs.sql пропускає їх сам), тож там пропуск нічого не змінює.
        if ($FirstDeployment -and -not $AgentJobOwner) {
            [void] $scripts.Remove('14-agent-jobs.sql')
            Write-Host ("  ⚠ Завдання SQL Agent (14-agent-jobs.sql) НЕ створюються: не задано -AgentJobOwner (OPS-5). " +
                "Межі партицій тоді не рухаються самі — створіть завдання з логіном без sysadmin " +
                "(docs/build/11-install-guide.md §2.3 «Власник завдань SQL Agent»).") -ForegroundColor Yellow
        }

        # ⛔ R5-U1/U1-02: інші вузли (D-32) — до зупинки локальних служб, лише читання.
        if ($SkipOtherNodesCheck) {
            Write-Host ("  ⚠ Сеанси інших вузлів не перевіряю (-SkipOtherNodesCheck): EcrWorker і EcrApi на КОЖНОМУ " +
                "вузлі мають бути зупинені — за це відповідає той, хто запускає.") -ForegroundColor Yellow
        }
        else {
            # ⛔ R6-X4/X4-01: спершу — чи бачить обліковий запис чужі сеанси взагалі (на SQL < 2022 назви
            # VIEW SERVER PERFORMANCE STATE немає: HAS_PERMS_BY_NAME дає NULL → ISNULL зводить до «ні»).
            $foreignRows = Invoke-DeployQuery -TargetDb 'master' -Query (
                "SET NOCOUNT ON; IF ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE'), 0) = 0 " +
                "AND ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER PERFORMANCE STATE'), 0) = 0 " +
                "SELECT N'$($script:NoServerStateMarker)' ELSE " +
                "SELECT DISTINCT ISNULL(s.host_name, N'?') FROM sys.dm_exec_sessions AS s " +
                "WHERE s.database_id = DB_ID(N'$($Database.Replace("'", "''"))') AND s.is_user_process = 1 " +
                "AND s.session_id <> @@SPID AND ISNULL(s.host_name, N'') <> HOST_NAME() " +
                "AND (s.program_name LIKE N'%SqlClient Data Provider%' OR s.program_name LIKE N'ECR%');")
            if ($null -eq $foreignRows) {
                Write-Host "  Сеанси застосунку з інших вузлів буде перевірено запитом до sys.dm_exec_sessions (-WhatIf: не виконується)." -ForegroundColor DarkGray
            }
            else {
                $foreignProblem = Get-ForeignEcrSessionProblem -Rows $foreignRows -Database $Database
                if ($foreignProblem) { throw $foreignProblem }
                Write-Host "  Сеансів застосунку з інших вузлів до $Database немає." -ForegroundColor Green
            }
        }

        # ⛔ S2-04: служби зупинено ДО першого sqlcmd зі зміною схеми; піднімає їх крок 6.
        $stoppedForSchema = @(Stop-EcrServicesForSchema)
        if ($stoppedForSchema.Count) {
            Write-Host ("  Зупинено перед зміною схеми: $($stoppedForSchema -join ', ') — крок 6 запустить знову; " +
                "якщо розгортання впаде раніше, служби лишаться зупиненими.") -ForegroundColor Yellow
        }
        # ⛔ R6-X4/X4-04: і не дати перезавантаженню у вікні підняти стару версію на новій схемі.
        $disabledForSchema = @(Disable-EcrServicesAutoStart)
        if ($disabledForSchema.Count) {
            Write-Host ("  Автозапуск вимкнено (Disabled): $($disabledForSchema -join ', ') — MSI і крок 6 повернуть Automatic; " +
                "якщо крок 2 впаде, повторіть ТОЙ САМИЙ запуск (зі схемою); " +
                "-SkipSchema — лише після завершеного кроку 2.") -ForegroundColor Yellow
        }

        # ⛔ R7-Y3/Y3-02: штамп «крок 2 почато» — ДО першого скрипта. Упалий посередині крок 2 інакше лишав
        # старий штамп (або жодного — перший реліз зі штампом), і -SkipSchema та старт Api/EcrWorker пускали
        # новий код на недокочену схему (немає aud.ConsistencyIssue.PeriodKey з 11-audit-tables.sql тощо).
        # 'incomplete:…' відхиляють і Get-SchemaReleaseProblem, і SchemaValidator; замінює його запис нижче.
        $pendingLiteral = ('incomplete:' + $(if ($schemaRelease) { $schemaRelease } else { 'unknown' })).Replace("'", "''")
        Invoke-DeploySql -TargetDb $Database -Query (
            "IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'ECR.SchemaRelease') " +
            "EXEC sys.sp_updateextendedproperty @name = N'ECR.SchemaRelease', @value = N'$pendingLiteral' " +
            "ELSE EXEC sys.sp_addextendedproperty @name = N'ECR.SchemaRelease', @value = N'$pendingLiteral';")

        foreach ($name in $scripts) {
            if ($name -eq '<migration>') {
                Invoke-DeploySql -TargetDb $Database -File $migration
            }
            else {
                $path = Join-Path $sqlDir $name
                if (-not (Test-Path $path)) { throw "Немає ${path}: перелік розійшовся з деревом." }
                if ($name -eq '14-agent-jobs.sql') {
                    # OPS-5: скрипт сам відхиляє невідомий логін і sysadmin без явного дозволу.
                    Invoke-DeploySql -TargetDb $Database -File $path -Variables @{
                        EcrAgentJobOwner         = $AgentJobOwner
                        EcrAllowSysadminJobOwner = $(if ($AllowSysadminAgentJobOwner) { '1' } else { '0' })
                    }
                }
                else {
                    Invoke-DeploySql -TargetDb $Database -File $path
                }
            }
        }

        # F205: after the last script, before the stamp; it cannot stop the update.
        Update-SettingsStatistics

        # ⛔ R6-X4/X4-03: штамп релізу схеми — ПІСЛЯ останнього скрипта (06-rcsi.sql / 14-agent-jobs.sql):
        # упалий посередині крок 2 лишає 'incomplete:…' (R7-Y3/Y3-02), і -SkipSchema та старт тоді відмовлять.
        if ($schemaRelease) {
            $releaseLiteral = $schemaRelease.Replace("'", "''")
            Invoke-DeploySql -TargetDb $Database -Query (
                "IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'ECR.SchemaRelease') " +
                "EXEC sys.sp_updateextendedproperty @name = N'ECR.SchemaRelease', @value = N'$releaseLiteral' " +
                "ELSE EXEC sys.sp_addextendedproperty @name = N'ECR.SchemaRelease', @value = N'$releaseLiteral';")
            Write-Host "  Штамп релізу схеми: ECR.SchemaRelease = $schemaRelease." -ForegroundColor Green
        }
        else {
            # Крок 2 завершено, але версії немає: 'incomplete:unknown' прибираємо (штампа немає — як до R6-X4).
            Invoke-DeploySql -TargetDb $Database -Query (
                "IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'ECR.SchemaRelease') " +
                "EXEC sys.sp_dropextendedproperty @name = N'ECR.SchemaRelease';")
            Write-Host "  ⚠ Версію пакета не визначено — штамп релізу схеми (ECR.SchemaRelease) не записано." -ForegroundColor Yellow
        }
    }

    # AN-10: членство в `ecr_viewer` — і з -SkipSchema (роль уже накотив DBA).
    if ($ViewerAccount) {
        if ($ViewerAccount -match '(?i)EcrApi|EcrWorker|^NT SERVICE\\') { throw "ViewerAccount '$ViewerAccount' - службовий акаунт (EcrApi/EcrWorker/NT SERVICE): ecr_viewer лише для довірених читачів." }
        $acct = $ViewerAccount.Replace("'", "''")
        Invoke-DeploySql -TargetDb $Database -Query @"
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
        Write-Host "  ecr_viewer: акаунт $ViewerAccount — член ролі"
    }
}
finally {
    if ($env:SQLCMDPASSWORD) { Remove-Item Env:\SQLCMDPASSWORD -ErrorAction SilentlyContinue }
}

# ── Воркер перерахунку (I2-2): рішення ДО msiexec — від нього залежать і
# WORKER_ENABLED, і режим Api на кроці 5.
$workerDecision = Resolve-WorkerDeployment -EnableWorker:$EnableWorker -DisableWorker:$DisableWorker `
    -EditionName $(if ($detectedEdition) { $detectedEdition.Name } else { $null })
$workerEnabled = [bool] $workerDecision.Enabled
Write-Host ("Воркер перерахунку (EcrWorker): $(if ($workerEnabled) { 'так' } else { 'ні' }) — $($workerDecision.Reason).")

# ---------------------------------------------------------------------
Write-Step "Крок 3/7: MSI"

# Власника тек ECR перевірено ще до кроку 2 (N5-02, R7-Y3/Y3-01).

if (-not $MsiPath) {
    if ($PSCmdlet.ShouldProcess('build-msi.ps1', "build-msi.ps1 -Version $Version")) {
        & $buildMsi -Version $Version
        $msiDir = Join-Path $root 'artifacts\msi'
        $built = Get-ChildItem $msiDir -Filter '*.msi' -Recurse | Sort-Object LastWriteTime | Select-Object -Last 1
        if (-not $built) { throw 'build-msi.ps1 не залишив жодного .msi у artifacts\msi.' }
        $MsiPath = $built.FullName
    }
    else {
        $MsiPath = '<буде зібрано build-msi.ps1>'
    }
}

# ⛔ R5-U1/U1-01: START_SERVICES НЕ передається НІКОЛИ — MSI служб не стартує,
# бо їх Environment (рядок підключення, відбиток DP) з'являється лише на кроці 4;
# старт усередині msiexec = Error 1920 = відкат установки. Старт — крок 6.
$msiArgs       = @('/i', "`"$MsiPath`"", '/qn', '/l*v', 'ecr-install.log')
$msiArgsShown  = $msiArgs.Clone()
if ($ServiceAccount) {
    $msiArgs      += "SERVICE_ACCOUNT=$ServiceAccount"
    $msiArgsShown += "SERVICE_ACCOUNT=$ServiceAccount"
}
$msiArgs      += "APP_PORT=$AppPort"
$msiArgsShown += "APP_PORT=$AppPort"

# ⚠ WORKER_ENABLED передається ЗАВЖДИ, і 0 теж: MSI не пам'ятає властивість між
# установками (Worker.wxs), тож стан командного рядка = бажаний стан. Вимкнений
# воркер при наявній службі — MSI її прибирає; кажемо вголос.
$workerFlag = if ($workerEnabled) { '1' } else { '0' }
$msiArgs      += "WORKER_ENABLED=$workerFlag"
$msiArgsShown += "WORKER_ENABLED=$workerFlag"
if (-not $workerEnabled -and (Get-Service -Name EcrWorker -ErrorAction SilentlyContinue)) {
    Write-Warning ("Служба EcrWorker зараз встановлена, а воркер вимкнено ($($workerDecision.Reason)): MSI її ПРИБЕРЕ, " +
        "а EcrApi перейде на Jobs:Recalculation:Executor = InProcess (крок 5).")
}
# D-602: ролі БД видає MSI (DbRoles.wxs) від імені того, хто встановлює, — лише за Windows-автентифікації.
if ($SqlLogin) {
    Write-Warning ("-SqlLogin: MSI ролей БД не видає (його дія йде під Windows-входом того, хто встановлює). " +
        "Права служби — скрипт DBA з інструкції встановлення, п. 2.3.")
}
else {
    $dbRoleArgs = @("DB_SERVER=`"$SqlInstance`"", "DB_NAME=`"$Database`"")
    if ($PSBoundParameters.ContainsKey('LegacyDatabase')) { $dbRoleArgs += "LEGACY_DB=`"$LegacyDatabase`"" }
    if ($TrustServerCertificate) { $dbRoleArgs += 'DB_TRUST_SERVER_CERTIFICATE=1' }
    if ($AllowComputerAccountDbLogin) {
        # C-3: свідома згода на логін комп'ютера (ДОМЕН\ІМ'Я$) — лише за віддаленого SQL і служб без -ServiceAccount.
        Write-Warning ("-AllowComputerAccountDbLogin: ролі БД отримає обліковий запис комп'ютера — доступ до даних ECR " +
            "матиме кожен процес цього сервера. Рекомендовано -ServiceAccount (gMSA).")
        $dbRoleArgs += 'DB_ALLOW_HOST_LOGIN=1'
    }
    $msiArgs      += $dbRoleArgs
    $msiArgsShown += $dbRoleArgs
}
if ($ServicePassword) {
    $msiArgs      += "SERVICE_PASSWORD=$(ConvertFrom-SecureStringPlain $ServicePassword)"
    $msiArgsShown += 'SERVICE_PASSWORD=***'   # ніколи не в плані/логу, лише в реальному виклику
}

# ⛔ R5-U1/U1-05: знімок Environment ДО msiexec (MajorUpgrade його стирає) — лише в пам'яті.
$envSnapshot = [ordered]@{}
foreach ($service in 'EcrApi', 'EcrWorker') { $envSnapshot[$service] = Get-ServiceEnvironmentEntries -ServiceName $service }
$snapshotEntry = { param($service, $name)
    $hit = @($envSnapshot[$service] | Where-Object { $_ -like "$name=*" } | Select-Object -First 1)
    if ($hit.Count) { $hit[0].Substring($name.Length + 1) } else { $null } }
$previousDataProtection = Resolve-PreviousDataProtectionThumbprints -Explicit $PreviousDataProtectionCertificateThumbprints `
    -SnapshotPrevious (& $snapshotEntry 'EcrApi' 'ECR_Auth__DataProtection__PreviousCertificateThumbprints') `
    -SnapshotCurrent (& $snapshotEntry 'EcrApi' 'ECR_Auth__DataProtection__CertificateThumbprint') `
    -NewCurrent $DataProtectionThumbprint

if ($PSCmdlet.ShouldProcess($MsiPath, "msiexec $($msiArgsShown -join ' ')")) {
    $proc = Start-Process msiexec -ArgumentList $msiArgs -Wait -PassThru
    if ($proc.ExitCode -notin 0, 3010) { throw "msiexec повернув $($proc.ExitCode) — див. ecr-install.log" }

    # ⛔ R5-U1/U1-05: повернути все, чого MSI не лишив, — ДО кроків 4–5 (явні параметри перекривають).
    # Служби, якої після MSI немає (WORKER_ENABLED=0), не чіпаємо. Значення не друкуються — лише імена.
    foreach ($service in $envSnapshot.Keys) {
        if (-not (Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\$service")) { continue }
        $restore = Get-EnvironmentEntriesToRestore -Snapshot $envSnapshot[$service] `
            -Current (Get-ServiceEnvironmentEntries -ServiceName $service)
        foreach ($name in @($restore.Keys)) {
            Set-ServiceEnvironmentVariable -ServiceName $service -Name $name -Value $restore[$name]
        }
        if ($restore.Count) {
            Write-Host ("Environment $service відновлено після MSI ($($restore.Count)): $(@($restore.Keys) -join ', ') — " +
                "явні параметри кроків 4–5 їх перекривають.") -ForegroundColor Green
        }
    }

    # ⛔ I2-2: режим Api (крок 5) пишеться за ФАКТОМ служби, а не за наміром.
    # Служби немає після WORKER_ENABLED=1 — зупинка тут, до запису Executor = Worker.
    if ($workerEnabled -and -not (Get-Service -Name EcrWorker -ErrorAction SilentlyContinue)) {
        throw ("Служби EcrWorker немає після msiexec з WORKER_ENABLED=1 — див. ecr-install.log. " +
            "Режим перерахунку EcrApi не змінено. Без воркера — повтори з -DisableWorker.")
    }
}

# ---------------------------------------------------------------------
Write-Step "Крок 4/7: секрети служби (реєстр EcrApi\Environment)"

if (-not $ConnectionString) {
    if (Get-ServiceEnvironmentValue -ServiceName 'EcrApi' -Name 'ECR_ConnectionStrings__Ecr') {
        Write-Host "ECR_ConnectionStrings__Ecr не змінено (-ConnectionString не задано): лишається значення попередньої установки (U1-05)." -ForegroundColor Yellow
    }
    else {
        Write-Host ("ECR_ConnectionStrings__Ecr не записано (-ConnectionString не задано) — " +
            "служба впаде при старті, поки значення не буде додано вручну.") -ForegroundColor Yellow
    }
}
else {
    if ($PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment',
            'записати ECR_ConnectionStrings__Ecr')) {
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_ConnectionStrings__Ecr' `
            -Value (ConvertFrom-SecureStringPlain $ConnectionString)
        Write-Host "Рядок підключення записано." -ForegroundColor Green
    }

    # Воркер ходить у ту саму базу тим самим рядком (Worker.wxs: той самий
    # обліковий запис) — той самий канал, окремий ключ служби.
    if ($workerEnabled -and $PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrWorker\Environment',
            'записати ECR_ConnectionStrings__Ecr')) {
        Set-ServiceEnvironmentVariable -ServiceName 'EcrWorker' -Name 'ECR_ConnectionStrings__Ecr' `
            -Value (ConvertFrom-SecureStringPlain $ConnectionString)
        Write-Host "Рядок підключення записано й для EcrWorker." -ForegroundColor Green
    }

    if (Test-ConnectionStringHasPassword (ConvertFrom-SecureStringPlain $ConnectionString)) {
        Write-Host ("⚠ Рядок підключення містить пароль SQL-логіна (D-282): служба працює під цим логіном. " +
            "Логін DBA дає застосунку DDL-права (D-66) — рекомендовано Windows/gMSA.") -ForegroundColor Yellow
        # Ключ служби закривається НЕ тут, а після всіх записів Environment (кінець кроку 5, S2-01).
    }
}

# ⛔ Q-221: без цього Kestrel слухає лише вбудований дефолт ASP.NET Core —
# http://localhost:$AppPort — тобто ЛИШЕ loopback. Інсталятор відкриває
# правило брандмауера на $AppPort (Package.wxs, APP_PORT), а
# 11-install-guide.md §3 каже відкрити http://<сервер>:$AppPort/ З ІНШОЇ
# машини — без цього запису порт відкритий, а слухати його нікому. Той
# самий канал, що ECR_ConnectionStrings__Ecr (реєстр служби), і той самий
# принцип: ASPNETCORE_URLS — не секрет, ASP.NET Core читає його як
# стандартну змінну оточення без жодного коду в Program.cs.
#
# ⛔ D14-08/R-01: адреси, режим HTTPS і Auth:RequireHttps пише Resolve-TransportConfig
# (рішення прийнято на кроці 1). Відбиток сертифіката HTTPS — не секрет, але й не
# друкується: лише імена змінних.
foreach ($name in $transport.Set.Keys) {
    if ($PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment', "записати $name")) {
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name $name -Value $transport.Set[$name]
    }
}
foreach ($name in $transport.Remove) {
    if ($PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment', "прибрати $name")) {
        Remove-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name $name
    }
}
Write-Host ("Транспорт записано ($($transport.Mode)): ASPNETCORE_URLS = $($transport.Set['ASPNETCORE_URLS']), " +
    "ECR_Auth__RequireHttps = $($transport.Set['ECR_Auth__RequireHttps']) — служба слухає всі інтерфейси, не лише localhost.") -ForegroundColor Green

# ⛔ S11: відбиток сертифіката Data Protection — тим самим каналом (реєстр
# служби), що й ASPNETCORE_URLS. Не секрет (відбиток — це хеш публічного
# сертифіката), але без нього служба в Production не стартує.
if ($PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment',
        'записати ECR_Auth__DataProtection__CertificateThumbprint')) {
    Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_Auth__DataProtection__CertificateThumbprint' `
        -Value $DataProtectionThumbprint
    Write-Host "ECR_Auth__DataProtection__CertificateThumbprint записано ($DataProtectionThumbprint)." -ForegroundColor Green
}

# D-267: попередні сертифікати DP (заміна сертифіката) — відбитки, не секрет.
# ⛔ R5-U1/U1-05: явні ∪ уже записані ∪ змінений поточний відбиток попередньої установки
# (Resolve-PreviousDataProtectionThumbprints, перед кроком 3).
if ($previousDataProtection -and
    $PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment',
        'записати ECR_Auth__DataProtection__PreviousCertificateThumbprints')) {
    Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_Auth__DataProtection__PreviousCertificateThumbprints' `
        -Value $previousDataProtection
    Write-Host "ECR_Auth__DataProtection__PreviousCertificateThumbprints записано ($previousDataProtection)." -ForegroundColor Green
}

# PSS-28: перелік дозволених Host. Не секрет. Явний параметр перекриває значення, повернуте зі знімка після MSI.
if ($allowedHostsValue -and
    $PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment', 'записати ECR_AllowedHosts')) {
    Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_AllowedHosts' -Value $allowedHostsValue
    Write-Host "ECR_AllowedHosts записано ($allowedHostsValue)." -ForegroundColor Green
}

if ($BootstrapPassword) {
    # ⚠ Local System — окремий випадок: обліковий запис комп'ютера немає
    # сенсу писати як ACL-принципал так само, як доменний, бо служба під
    # ним працює як NT AUTHORITY\SYSTEM.
    $principal = if ($ServiceAccount) { $ServiceAccount } else { 'NT AUTHORITY\SYSTEM' }

    if ($PSCmdlet.ShouldProcess((Join-Path (Split-Path $configPath -Parent) 'bootstrap.secret'),
            'записати одноразовий файл bootstrap-пароля')) {
        Set-BootstrapSecretFile -ConfigFolder (Split-Path $configPath -Parent) `
            -Password (ConvertFrom-SecureStringPlain $BootstrapPassword) -Principal $principal
        Write-Host "Одноразовий файл пароля записано — застосунок прибере його сам після першого старту." -ForegroundColor Green
    }
}
else {
    Write-Host ("-BootstrapPassword не задано — якщо база порожня і жоден " +
        "домен-адміністратор ще не існує, увійти в застосунок після першого розгортання " +
        "нічим (bootstrap-користувача не буде створено). Повтор першого розгортання, що впало після " +
        "кроку 2, — з -FirstDeployment -SkipSchema -BootstrapPassword (R9-F5/F5-01).") -ForegroundColor Yellow
}

# ---------------------------------------------------------------------
Write-Step "Крок 5/7: конфігурація ($configPath)"

$isPlaceholder = Test-ConfigIsPlaceholder -Path $configPath

if (-not $isPlaceholder) {
    Write-Warning "$configPath уже має власні значення — НЕ перезаписую. Заповни $ConfigValues в нього вручну, якщо треба щось додати."
}
elseif (-not $ConfigValues) {
    Write-Host "Заповнювач лишається порожнім: -ConfigValues не задано. Заповнити треба вручну перед першим реальним використанням." -ForegroundColor Yellow
}
else {
    $values = Get-Content $ConfigValues -Raw | ConvertFrom-Json -ErrorAction Stop   # падає гучно, якщо не JSON
    if ($PSCmdlet.ShouldProcess($configPath, "записати значення з $ConfigValues")) {
        $values | ConvertTo-Json -Depth 20 | Set-Content -Path $configPath -Encoding UTF8
        Write-Host "Записано." -ForegroundColor Green
    }
}

# ── Режим редакції (Database:EditionMode). ПІСЛЯ запису файлу вище: значення
# з -ConfigValues теж явне, і його має бути видно рішенню нижче.
# ⚠ -WhatIf: файл не записано — рішення показує стан ДО розгортання.
$editionDecision = Resolve-EditionModeWrite -Explicit $EditionMode `
    -Detected $(if ($detectedEdition) { $detectedEdition.Mode } else { $null }) `
    -FileValue (Get-ConfiguredEditionMode -Path $configPath) `
    -EnvironmentValue (Get-ServiceEnvironmentValue -ServiceName 'EcrApi' -Name 'ECR_Database__EditionMode')

if (-not $editionDecision.Write) {
    Write-Host "Database:EditionMode: $($editionDecision.Reason)." -ForegroundColor DarkGray
}
else {
    $editionServices = @('EcrApi') + $(if ($workerEnabled) { @('EcrWorker') } else { @() })
    foreach ($serviceName in $editionServices) {
        if ($PSCmdlet.ShouldProcess("HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName\Environment",
                "записати ECR_Database__EditionMode=$($editionDecision.Value)")) {
            Set-ServiceEnvironmentVariable -ServiceName $serviceName -Name 'ECR_Database__EditionMode' `
                -Value $editionDecision.Value
        }
    }
    Write-Host "Database:EditionMode = $($editionDecision.Value) ($($editionDecision.Reason))." -ForegroundColor Green
}

# ── Режим перерахунку EcrApi (I2-2) — за фактом служби EcrWorker (крок 3 уже
# перевірив, що вона є, коли $workerEnabled). ПІСЛЯ запису файлу — з тієї ж
# причини, що й EditionMode: значення з -ConfigValues теж явне.
$jobDecision = Resolve-JobExecutionConfig -WorkerEnabled $workerEnabled `
    -FileMode (Get-ConfiguredValue -Path $configPath -Keys 'Jobs', 'Queue', 'Mode') `
    -FileExecutor (Get-ConfiguredValue -Path $configPath -Keys 'Jobs', 'Recalculation', 'Executor')

foreach ($warning in $jobDecision.Warnings) { Write-Warning $warning }
foreach ($name in $jobDecision.Set.Keys) {
    if ($PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment',
            "записати $name=$($jobDecision.Set[$name])")) {
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name $name -Value $jobDecision.Set[$name]
    }
}
foreach ($name in $jobDecision.Remove) {
    if ($PSCmdlet.ShouldProcess('HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment', "прибрати $name")) {
        Remove-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name $name
    }
}
foreach ($name in $telemetryDecision.Set.Keys) {
    $telemetryServices = @('EcrApi') + $(if ($workerEnabled) { @('EcrWorker') } else { @() })
    foreach ($serviceName in $telemetryServices) {
        if ($PSCmdlet.ShouldProcess("HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName\Environment",
                "записати $name=$($telemetryDecision.Set[$name])")) {
            Set-ServiceEnvironmentVariable -ServiceName $serviceName -Name $name -Value $telemetryDecision.Set[$name]
        }
    }
}
Write-Host ("Перерахунок: " + $(if ($workerEnabled) { 'служба EcrWorker (Jobs:Queue:Mode = Database, Executor = Worker).' }
        else { 'у процесі EcrApi (Executor = InProcess).' })) -ForegroundColor Green

# ── ⛔ S2-01 (аудит 2026-10-09b): ключ служби закривається від BUILTIN\Users
# ЗАВЖДИ, коли її Environment несе секрет, — а не лише коли в рядку підключення
# є пароль SQL (L10-04/D-282). Під Windows/gMSA пароля в рядку немає, але
# runbook §2 велить класти туди ж ECR_Secrets__* (PI, SMTP, джерела), а ключі
# служб за стандартним ACL читає кожен локальний користувач. Після ВСІХ записів
# Environment (кроки 4–5), до старту: -ConnectionString крок 4 пише в Environment
# кожної служби нижче, решту секретів адміністратор міг покласти раніше.
foreach ($service in @('EcrApi') + @(if ($workerEnabled) { 'EcrWorker' })) {
    $envProp = Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Environment -ErrorAction SilentlyContinue
    $envEntries = if ($envProp) { @($envProp.Environment) } else { @() }
    if (-not ($ConnectionString -or (Test-ServiceEnvironmentHasSecret -Entries $envEntries))) {
        Write-Host ("Ключ служби ${service}: секретів (ECR_ConnectionStrings__*, ECR_Secrets__*) в Environment немає — ACL не змінюю. " +
            "Після ручного запису секрету повторіть deploy-ecr.ps1 (runbook §2).") -ForegroundColor DarkGray
        continue
    }
    if ($PSCmdlet.ShouldProcess("HKLM:\SYSTEM\CurrentControlSet\Services\$service",
            'закрити ключ служби від BUILTIN\Users (секрети в Environment)')) {
        # N5-04: API під -ServiceAccount читає ключ EcrWorker (RecalculationWorkerProbe) — лише його.
        $readAccount = if ($service -eq 'EcrWorker') { $ServiceAccount } else { $null }
        Protect-ServiceRegistryKey -ServiceName $service -ReadAccount $readAccount
        Write-Host ("Ключ служби ${service}: читання лише SYSTEM і Administrators" +
            $(if ($readAccount) { " (і $readAccount — перевірка стану служби з Api)." } else { '.' })) -ForegroundColor Green
    }
}

# ---------------------------------------------------------------------
Write-Step "Крок 6/7: старт служби"

# ⛔ R6-X4/X4-04: автозапуск, вимкнений кроком 2, — назад ДО старту (якщо MSI не повернув його сам).
$restoredAutoStart = @(Restore-EcrServicesAutoStart -Names $disabledForSchema)
if ($restoredAutoStart.Count) {
    Write-Host "Тип запуску повернуто на Automatic: $($restoredAutoStart -join ', ')." -ForegroundColor Green
}

if (-not $ServiceAccount) {
    Write-Host "SERVICE_ACCOUNT не задано — служба зареєстрована з типом запуску Manual і не стартує (навмисно, docs/build/10-installer.md §1.4, L10-03)." -ForegroundColor Yellow
    if ($stoppedForSchema.Count) {
        Write-Host ("  ⚠ Крок 2 зупинив $($stoppedForSchema -join ', ') перед зміною схеми — без -ServiceAccount скрипт " +
            "їх не запускає: Start-Service вручну.") -ForegroundColor Yellow
    }
    if ($workerEnabled) {
        Write-Host ("  ⚠ EcrWorker теж не стартує, а EcrApi вже налаштовано на Executor = Worker: запускай ОБИДВІ служби, " +
            "інакше перерахунок стоятиме в черзі (перевірка worker на /health/ready — Degraded).") -ForegroundColor Yellow
    }
}
else {
    # ⛔ R5-U1/U1-01: MSI служб НЕ стартує (START_SERVICES крок 3 не передає):
    # стартована всередині msiexec служба без Environment (рядок підключення,
    # відбиток DP — їх крок 4 пише ПІСЛЯ msiexec) падала до звіту SCM →
    # Error 1920 → відкат усієї установки. Старт — тут, після кроків 4–5.
    # Restart-Service, а не «старт, якщо не Running»: на випадок, коли служба
    # все ж працює (ручний REINSTALL зі START_SERVICES=1 перед цим скриптом),
    # щойно записане оточення побачить лише СВІЖИЙ процес.
    $svc = Get-Service -Name EcrApi -ErrorAction SilentlyContinue
    if ($svc -and $PSCmdlet.ShouldProcess('EcrApi', 'Restart-Service')) {
        Restart-Service -Name EcrApi -Force
    }
    elseif (-not $svc -and $PSCmdlet.ShouldProcess('EcrApi', 'Start-Service')) {
        Start-Service -Name EcrApi
    }

    # Воркер — з тієї ж причини безумовний перезапуск (MSI його не стартує, U1-01;
    # Restart-Service зупиненої служби просто стартує її).
    if ($workerEnabled -and $PSCmdlet.ShouldProcess('EcrWorker', 'Restart-Service')) {
        $worker = Get-Service -Name EcrWorker -ErrorAction SilentlyContinue
        if (-not $worker) { throw 'Служби EcrWorker немає після msiexec з WORKER_ENABLED=1 — див. ecr-install.log.' }
        Restart-Service -Name EcrWorker -Force

        # Наглядач не має HTTP — «здоров'я» тут лише те, що процес не впав
        # одразу: недійсна конфігурація Jobs:Workers:* дає код 3 за секунди.
        Start-Sleep -Seconds 5
        $worker.Refresh()
        if ($worker.Status -ne 'Running') {
            throw ("EcrWorker не працює (стан $($worker.Status)) через 5 с після старту. " +
                "Причина — журнал подій Application (Get-WinEvent) або ручний запуск " +
                "`"Ecr.Worker.exe --supervisor`" з теки застосунку; вимкнути воркер — docs/admin/operations-runbook.md §10.")
        }
        Write-Host "EcrWorker працює." -ForegroundColor Green
    }
}

# ---------------------------------------------------------------------
Write-Step "Крок 7/7: перевірка здоров'я"

# ⛔ D14-08/R-01: у режимі Https зонд іде по TLS із пришпиленням сертифіката
# (Invoke-PinnedHttpsProbe): відповідь доводить і що служба жива, і що Kestrel віддає
# САМЕ сертифікат, заданий -HttpsThumbprint.
$probeHttps = ($transport.Mode -eq 'Https')
$healthUrl = "$($transport.ProbeScheme)://localhost:$AppPort/health/live"
if ($PSCmdlet.ShouldProcess($healthUrl, 'GET /health/live')) {
    $ok = $false
    for ($i = 0; $i -lt 20 -and -not $ok; $i++) {
        try {
            if ($probeHttps) {
                $probe = Invoke-PinnedHttpsProbe -Port $AppPort -Path '/health/live' -Thumbprint $HttpsThumbprint -TimeoutSeconds 3
                if ($probe.CertificateMatches -eq $false) {
                    throw ("Kestrel віддає ІНШИЙ сертифікат, ніж заданий -HttpsThumbprint: служба працює, але не з тим сертифікатом. " +
                        "Перевір ECR_Transport__Https__CertificateThumbprint в Environment служби EcrApi і журнал старту.")
                }
                $ok = $probe.StatusCode -eq 200
                if (-not $ok) { Start-Sleep -Seconds 3 }
            }
            else {
                $resp = Invoke-WebRequest -Uri $healthUrl -UseBasicParsing -TimeoutSec 3
                $ok = $resp.StatusCode -eq 200
            }
        }
        catch {
            if ($_.Exception.Message -like 'Kestrel віддає ІНШИЙ*') { throw }
            Start-Sleep -Seconds 3
        }
    }
    if (-not $ok) { throw "Служба не відповіла на $healthUrl за відведений час. Перевір Event Log (джерело ECR) і %ProgramData%\ECR\logs." }
    Write-Host "Служба відповідає на $healthUrl." -ForegroundColor Green
}

# ⛔ U21: `live` доводить лише, що процес відповідає. Стенд без RCSI, без
# файлових груп чи з мертвим планувальником проходив би далі як «Готово» —
# саме тому після `live` чекаємо `ready` і друкуємо перевірки, що не Healthy.
$readyUrl = "$($transport.ProbeScheme)://localhost:$AppPort/health/ready"
if ($PSCmdlet.ShouldProcess($readyUrl, 'GET /health/ready')) {
    $deadline = (Get-Date).AddSeconds($ReadyTimeoutSeconds)
    do {
        $response = if ($probeHttps) {
            Invoke-PinnedHttpsProbe -Port $AppPort -Path '/health/ready' -Thumbprint $HttpsThumbprint
        }
        else { Invoke-ReadyProbe -Url $readyUrl }
        $verdict  = Get-ReadinessVerdict -StatusCode $response.StatusCode -Body $response.Body
        if ($verdict.Outcome -ne 'Wait') { break }
        Start-Sleep -Seconds 3
    } while ((Get-Date) -lt $deadline)

    foreach ($line in $verdict.Details) { Write-Host "  $line" -ForegroundColor Yellow }

    switch ($verdict.Outcome) {
        'Ready'   { Write-Host "Служба готова (${readyUrl}: $($verdict.Status))." -ForegroundColor Green }
        'Warning' {
            Write-Warning ("Служба готова до роботи, але $readyUrl — $($verdict.Status) лише через зовнішні " +
                "джерела даних (sources): ручне введення працює, збір — ні. Стан джерел — /admin/sources.")
        }
        default {
            throw ("Служба не стала готовою за $ReadyTimeoutSeconds с (${readyUrl}: $($verdict.Status)). " +
                "Перевірки вище; подробиці БД — /health/db після входу, причини — Event Log (джерело ECR) " +
                "і %ProgramData%\ECR\logs. Типові збої — docs/admin/operations-runbook.md §5.")
        }
    }
}

Write-Host ""
Write-Host "Готово." -ForegroundColor Green
