# Інструкція: встановлення, оновлення, перевстановлення ECR

> Практичний посібник для того, хто РОЗГОРТАЄ систему на сервері —
> адміністратора, не обов'язково розробника. Архітектурні рішення й
> внутрішня механіка MSI/WiX — у `docs/build/10-installer.md`; тут лише
> "що ввести/натиснути і в якому порядку".
>
> **Два шляхи, той самий результат:** самодостатній `Ecr-Setup-<версія>.exe`
> (розділ 2.1, рекомендовано — п'ять екранів, РІВНО один файл на сервері)
> або `deploy-ecr.ps1` напряму (розділ 2.2 — для автоматизації/CI). Розділи
> 3–9 однакові для обох.
>
> Усі команди — PowerShell, виконувати на **Windows Server 2012 R2+**
> (x64) з правами адміністратора.

## Зміст

- [0. Що потрібно заздалегідь](#0-передумови)
- [1. Збірка інсталятора (на машині розробки)](#1-збірка)
  - [1.1 Підпис і перевірка `Ecr.msi` перед установкою](#1-1-перевірка-msi)
- [2. Перше встановлення на чистому сервері](#2-перше-встановлення)
  - [2.1 Рекомендований шлях — самодостатній `Ecr-Setup-<версія>.exe`](#2-1-майстер)
  - [2.2 Альтернатива — `deploy-ecr.ps1` напряму (автоматизація/CI)](#2-2-скрипт)
  - [2.3 Якщо служба має працювати під окремим обліковим записом](#2-3-обліковий-запис)
  - [2.4 Побачити план, нічого не роблячи в системі](#2-4-whatif)
  - [2.5 Редакція SQL Server: Standard чи Enterprise](#2-5-редакція)
  - [2.6 Воркер перерахунку (служба `EcrWorker`)](#2-6-воркер)
  - [2.7 HTTPS: сертифікат, зворотний проксі, стенд](#2-7-https)
  - [2.9 FLERT: склад газу, лише читання](#2-9-flert)
  - [2.10 Налаштування SQL Server: рекомендації DBA (MAXDOP, Resource Governor)](#2-10-sql-інстанс)
- [3. Перший вхід у систему](#3-перший-вхід)
- [4. Оновлення на нову версію](#4-оновлення)
- [5. Перевстановлення / відновлення](#5-перевстановлення)
- [6. Видалення](#6-видалення)
- [7. Де шукати, коли щось не так](#7-діагностика)
- [8. Типові помилки та їх причини](#8-типові-помилки)
- [9. Ручні операції з реєстром служби (без deploy-ecr.ps1)](#9-ручні-операції)

---

## 0. Передумови {#0-передумови}

**На сервері, де встановлюємо:**
- Windows Server 2012 R2 або новіший, x64.
- SQL Server ~~(Express достатньо)~~ — **потрібна редакція з SQL Server
  Agent** (Standard і вище; Developer — для стенда). Базу майстер/`deploy-ecr.ps1`
  **створює сам**, якщо її ще немає (`-CreateDatabaseIfMissing`, директива людини —
  `docs/build/10-installer.md` §1.3) — потрібне лише право `CREATE
  DATABASE` на інстансі для облікового запису, яким запущено крок 3/6
  майстра (чи `-SqlLogin`/інтегровані облікові дані `deploy-ecr.ps1`
  напряму). База НІКОЛИ не видаляється — лише створюється за відсутності.
  ✎ R5-U1/U1-04: створюється лише при **першому** розгортанні (`-FirstDeployment`,
  у майстрі — «First deployment»). Оновлення базу не створює: відсутня база
  означає хибне ім'я, і майстер (крок бази) та скрипт зупиняються.

  > ⛔ **✎ 2026-09-18 (директива №14 §9, `R-07`). «Express достатньо» —
  > неправда, і відмова від неї тиха.** На Express продукт установиться,
  > запуститься і рік-два працюватиме, а потім почне мовчки псувати дані.
  > Ланцюг перевірено в коді:
  >
  > 1. `src/Ecr.Infrastructure/Persistence/Sql/02-partitions.sql` рахує межі
  >    `pf_ByPeriodKey` під час розгортання: від `202601` до січня року
  >    розгортання + 2 (не раніше `202801`);
  > 2. рухає межі вперед лише `arc.usp_EnsurePartitions`
  >    (`04-partition-maintenance.sql`), і єдиний її викликач у всьому
  >    репозиторії — завдання SQL Server Agent `ECR: Partitions ahead`
  >    (`14-agent-jobs.sql`; перевірено `git grep usp_EnsurePartitions`
  >    по `src/`, `tools/`, `installer/` — третього викликача немає);
  > 3. SQL Server Express **не має Agent взагалі**, тож із січня року
  >    розгортання + 2 усі періоди лягають в останню партицію — без помилки, без запису в журнал.
  >
  > ⛔ Сторож, який мав би це зупинити, не спрацює:
  > `14-agent-jobs.sql:29-30` перевіряє `IF DB_ID('msdb') IS NULL`, а `msdb`
  > є в **усіх** редакціях, включно з Express. Скрипт пройде, завдання
  > «створяться» рядками в `msdb.dbo.sysjobs` — і не виконаються ніколи.
  > Виправлення сторожа — рядок плану `W0.3` директиви №14; доки його немає,
  > Express відсіюється тільки цим абзацом.
  >
  > ✎ **2026-09-29 (ФВ-9.8, `D-206`, P2): сторож є, двічі.** `deploy-ecr.ps1`
  > на кроці 1 визначає редакцію (`SERVERPROPERTY('EngineEdition')`) і на
  > Express **зупиняється** з поясненням; продовжити можна лише явним
  > `-AllowExpress` (dev-стенд). `14-agent-jobs.sql` перевіряє
  > `EngineEdition = 4` замість `DB_ID('msdb')` і на Express пропускає
  > створення завдань із повідомленням, а не створює мертві. Обслуговування
  > партицій на такому стенді — руками (`EXEC arc.usp_EnsurePartitions`).
- **Мінімальна версія — SQL Server 2016 SP1** (`13.0.4001`), редакція
  **Standard або Enterprise**. Нижче — `deploy-ecr.ps1` зупиняється на
  кроці 1; рівень сумісності бази нижче 130 зупиняє старт застосунку
  (`ECR-SYS-5031`, `SchemaValidator`). Яку редакцію знайдено і який
  `Database:EditionMode` із цього вийшов, скрипт друкує — розділ 2.5.
- ✎ 2026-10-09 (`D-333`, L10-04): **сертифікат SQL Server, якому довіряє сервер
  застосунку.** З'єднання з SQL завжди шифроване (`Encrypt=Mandatory`), і типово
  сертифікат сервера **перевіряється** (`TrustServerCertificate=False`, `sqlcmd` без
  `-C`): ланцюг до кореня з `LocalMachine\Root`, ім'я (CN/SAN) — те, що вказано як
  екземпляр SQL Server у майстрі чи `-SqlInstance`. Самопідписаний сертифікат, який
  SQL Server генерує сам, перевірку **не проходить** — для нього (лише стенд) є
  свідомий прапорець «Trust the SQL Server certificate (unsafe)» у майстрі та
  `-TrustServerCertificate` у `deploy-ecr.ps1` (розділ 2.2, «Сертифікат SQL Server»).
- Порт для Kestrel (типово `5000`) вільний.
- **Більше нічого.** `Ecr-Setup-<версія>.exe` (розділ 1, 2.1) — self-contained
  single-file: жодного .NET SDK чи Runtime, жодного Node, жодного
  `dotnet-ef`, жодного клону репозиторію на сервері не потрібно (`Q-219`).

**На машині, де ЗБИРАЄМО інсталятор** (може бути та сама машина, може
бути інша — окремої "збірної" машини не вимагається):
- .NET SDK (версія — за `global.json` репозиторію).
- WiX CLI: `dotnet tool install --global wix --version 5.0.2`
  (саме 5.0.2, не 6+ — `docs/build/10-installer.md` §1.1, платна
  Maintenance Fee з квітня 2025).
- Node.js + npm (для збірки `src/Ecr.Web`).
- `dotnet-ef`: `dotnet tool install --global dotnet-ef --version <версія
  Microsoft.EntityFrameworkCore.Design з Directory.Packages.props>`
  (генерує `migration.sql` заздалегідь — саме тому сервер потім його не
  потребує).
- Клон цього репозиторію.

⚠ **Дві РІЗНІ машини можуть знадобитись**, якщо на сервері немає й не
буде нічого з переліку вище — сервер отримує РІВНО один готовий `.exe`,
більше нічого.

**Версії (генеруються з репозиторію):**

<!-- generated:prereqs -->
Версії згенеровано `tools/gen-install-docs.ps1` з репозиторію (`global.json`, `Directory.Build.props`, `Directory.Packages.props`, `tools/deploy-ecr.ps1`, `tools/build-msi.ps1`, `installer/Ecr.Installer/Package.wxs`, `.github/workflows/ci.yml`). Руками не правити.

| Що | Де потрібне | Версія |
|---|---|---|
| .NET Runtime | сервер, куди ставиться MSI | не потрібен: публікація self-contained, рантайм усередині пакета |
| Windows | сервер, куди ставиться MSI | Windows 8.1 / Server 2012 R2 і новіша, x64 (NT 6.3) |
| SQL Server | сервер БД | не нижче 2016 SP1 (`13.0.4001`), редакція зі SQL Server Agent (Standard і вище) |
| .NET SDK | лише машина збірки | `10.0.100` (`rollForward`: `latestFeature`), цільова платформа `net10.0` |
| WiX CLI | лише машина збірки | `5.0.2` |
| dotnet-ef | лише машина збірки (генерує `migration.sql`) | `10.0.16` |
| Node.js | лише розробка й збірка клієнта; на сервері з MSI НЕ потрібен | `22` |
<!-- /generated:prereqs -->

---

## 1. Збірка інсталятора {#1-збірка}

**Рекомендовано — один файл на все.** З кореня репозиторію:

```powershell
.\tools\build-installer.ps1 -Version 1.0.0
```

Один виклик: збирає `Ecr.msi` (build-msi.ps1 — перебудова `Ecr.Api`,
веб-клієнт, пакування), генерує `migration.sql` (`dotnet ef migrations
script`, ТУТ, не на сервері), і публікує `Ecr-Setup-<версія>.exe` —
self-contained, single-file, з усім необхідним (Ecr.msi, deploy-ecr.ps1,
migration.sql, сирі SQL-скрипти) вбудованим У СЕРЕДИНУ самого файлу
(.NET `IncludeAllContentForSelfExtract` розпаковує це в тимчасову теку
щоразу при запуску — код майстра цього навіть не помічає, бо й так читає
`AppContext.BaseDirectory`). Готовий файл — `artifacts\installer\
Ecr-Setup-1.0.0.exe` (орієнтовно 150–250 МБ: self-contained рантайм +
`Ecr.msi` з веб-клієнтом усередині).

⛔ **Скопіювати на сервер: РІВНО цей один файл.** Жодної теки, жодного
другого файлу поруч. Так було не завжди (`Q-219`) — раніше треба було
тримати `EcrSetup.exe` + `deploy-ecr.ps1` + `Ecr.msi` разом, а
`deploy-ecr.ps1` без `-SkipSchema` додатково вимагав `src/Ecr.
Infrastructure` і `dotnet-ef`/.NET SDK на самому сервері (розрив,
знайдений при прямому питанні "які файли мають бути поруч").

**Розкладений варіант** (менший файл, потрібен лише коли `Ecr-Setup-*.exe`
з якоїсь причини не годиться — наприклад, обмеження на розмір
файлу, що передається) — той самий набір кроків окремо:

```powershell
.\tools\rebuild-and-package-msi.ps1 -Version 1.0.0
dotnet publish tools\Ecr.Setup\Ecr.Setup.csproj -c Release -o artifacts\setup
copy tools\deploy-ecr.ps1 artifacts\setup\
```

Тоді на сервер їдуть `EcrSetup.exe` + `deploy-ecr.ps1` (з `artifacts\
setup\`) + `Ecr.msi` (з `artifacts\msi\en-US\`) — усі три в ОДНУ теку
(`EcrSetup.exe` шукає `.msi`/`deploy-ecr.ps1` **поруч із собою**,
`InstallStep.ResolveScriptPath`/`AccountAndNetworkStep.TryDetectMsi`).
**Але:** без `-SkipSchema` `deploy-ecr.ps1` у цьому варіанті все одно
шукає `src/Ecr.Infrastructure` (`dotnet-ef`) відносно СЕБЕ — тобто або
ставити з `-SkipSchema` (DBA вже накотив схему окремо), або тримати на
сервері й клон репозиторію з SDK. Саме цього розкладений варіант і не
вирішує — для нього і зроблено `build-installer.ps1` вище.

**Набір для першого тестування** (A1-08, ✎ 2026-10-05) — zip без .exe майстра, той
самий пакований розклад, що й payload `build-installer.ps1`: `Ecr.msi` + `.sha256`,
`deploy-ecr.ps1`, ідемпотентний `migration.sql`, `migration-back.sql`, `sql\*.sql`, `verify-msi.ps1`,
`QUICKSTART-FIRST-TEST.md` і документи. Збирається з розпакованого артефакту CI `ecr-msi`:

```powershell
.\tools\make-delivery-bundle.ps1 -MsiDir .\ecr-msi -Version 1.0.0   # migration.sql генерує сам (dotnet-ef)
```

Результат — `artifacts\delivery\ECR-first-test-<версія>.zip` і `.zip.sha256`. Скрипт
зупиняється з кодом `[BUNDLE-Exx]`, якщо хеш MSI не збігається з `.sha256`,
`migration.sql` не ідемпотентний чи не містить останньої міграції дерева, або бракує
SQL-скрипта чи документа. На сервері — розділ 2.2, запуск `.\deploy-ecr.ps1` з кореня
розпакованого набору (`sql\` і `migration.sql` поруч — SDK не потрібен).

**Повернення на попередню версію.** Обидва скрипти збірки кладуть у пакет `migration-back.sql`: він прибирає з бази
рівно ті міграції, яких попередня видана версія не має (коли й як його виконувати -
[operations-runbook.md](../admin/operations-runbook.md), п. 9.1). `build-installer.ps1` лишає його ще й поруч з `.exe`:
покладіть цей файл до копії бази. Останню міграцію попередньої версії названо в одному місці,
`tools/previous-release-migration.txt`. Версію видано - запишіть туди її останню міграцію, перш ніж збирати наступну.
Забули - пакет не збереться (`[BUNDLE-E11]`): кожну міграцію після названої має називати найновіша нотатка `docs/release-notes/batch-<n>.md`. Одразу після видачі нічого
не червоніє; червоніє перша гілка з новою міграцією або з нотаткою наступної пачки.

Прапорці `-SkipPublish`/`-SkipWeb`, якщо потрібні лише частково —
дивись `build-msi.ps1`/`rebuild-and-package-msi.ps1` напряму;
`build-installer.ps1` пакує "усе в одному" й таких прапорців не приймає.

### 1.1 Підпис і перевірка `Ecr.msi` перед установкою {#1-1-перевірка-msi}

Рішення MSI-SIGNING-OPTIONS, варіанти A+B (QUESTIONS-BUSINESS §3.3): поки власного сертифіката для
підпису коду немає, діють **разом** варіант A (самопідписаний code-signing
сертифікат) і B (SHA-256 у release notes). Сертифікат HTTPS із SAN для підпису
коду не годиться — в ньому немає призначення «Code Signing». Перехід на
сертифікат корпоративного ЦС (варіант C) змінює лише крок підпису.

**Видавець (машина збірки).** `build-msi.ps1` кладе поруч із пакетом
`Ecr.msi.sha256` (формат `sha256sum`). Підпис — окремим кроком, після нього
скрипт переписує `.sha256`, бо підпис змінює файл:

```powershell
# одноразово: сертифікат варіанта A (закритий ключ лишається у видавця)
$c = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=ECR Release Signing' `
       -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 3072 `
       -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(3)
Export-Certificate -Cert $c -FilePath .\ecr-release-signing.cer   # лише відкрита частина — на сервери

.\tools\sign-msi.ps1 -MsiPath artifacts\msi\en-US\Ecr.msi -Thumbprint $c.Thumbprint
# варіант C: .\tools\sign-msi.ps1 -MsiPath … -SubjectName '<підписант ЦС>'
```

У release notes ідуть **SHA-256 підписаного файла** (рядок із `.sha256`) і
відбиток сертифіката. Їх передають **окремим каналом** від самого пакета
(лист, тікет): хеш, що їде в тій самій теці, від підміни не захищає.

**Адміністратор (сервер), один раз:** поставити `ecr-release-signing.cer`
у довірені — тоді Windows покаже видавця замість «невідомий видавець»:

```powershell
Import-Certificate -FilePath .\ecr-release-signing.cer -CertStoreLocation Cert:\LocalMachine\Root
Import-Certificate -FilePath .\ecr-release-signing.cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher
```

(або GPO для всіх серверів; `certutil -addstore Root/TrustedPublisher` — те саме).

**Адміністратор, перед КОЖНОЮ установкою чи оновленням:**

```powershell
.\verify-msi.ps1 -MsiPath .\Ecr.msi -IntegrityOnly `
    -ExpectedSha256 <хеш із release notes> -TrustedThumbprint <відбиток із release notes>
```

Скрипт (`tools/verify-msi.ps1`, нічого не встановлює) друкує два рядки і
повертає ненульовий код, якщо хоч один `FAIL`:

| Рядок | `PASS` | `FAIL` |
|---|---|---|
| `[I1]` SHA-256 | хеш файла = еталон | хеш інший; еталону немає (без `-ExpectedSha256`/`-Sha256File` і без `Ecr.msi.sha256` поруч) |
| `[I2]` підпис | підпис дійсний, сертифікат довірений, відбиток збігається | вміст змінено після підпису (`HashMismatch`); підпис іншим сертифікатом; з `-TrustedThumbprint`/`-RequireSignature` — непідписаний або недовірений (`.cer` не встановлено) |

Без `-TrustedThumbprint`/`-RequireSignature` непідписаний або недовірений
пакет дає `[I2] WARN` (код 0) — це режим «лише хеш» (варіант B), поки підпису
немає. `HashMismatch` — `FAIL` завжди. Без скрипта те саме вручну:
`(Get-FileHash .\Ecr.msi -Algorithm SHA256).Hash` і
`Get-AuthenticodeSignature .\Ecr.msi | Format-List Status, SignerCertificate`
(очікуємо `Valid` і той самий відбиток).

**Якщо `FAIL`:** ⛔ не встановлювати і не «пробувати ще раз» з цим файлом.

1. `[I1] FAIL`, `[I2] FAIL` (`HashMismatch`) — файл пошкоджено або підмінено.
   Завантажити пакет заново з джерела видачі, перевірити знову. Повторюється —
   повідомити видавця й службу ІБ, файл зберегти для розбору.
2. `[I1] FAIL`, а підпис `PASS` — звірити, що хеш узято з release notes
   **саме цієї** версії; підписаний файл переписує `.sha256`, тож хеш до
   підпису не збігатиметься. Неясно — до видавця.
3. `[I2] FAIL` «не довірений» — на сервері немає `.cer` (кроки вище) або
   сертифікат прострочено (без позначки часу підпис стає недійсним разом із
   ним). «Підписант не той» — пакет підписано не нашим сертифікатом:
   як у п. 1.

Автоматична перевірка: джоба CI `msi (windows)` після збірки проганяє
`tools/test-verify-msi.ps1` на справжньому `Ecr.msi` — непідписаний,
підписаний тимчасовим сертифікатом, пошкоджений (падають і хеш, і підпис),
підмінений із переписаним хешем (ловить підпис).

---

## 2. Перше встановлення на чистому сервері {#2-перше-встановлення}

### 2.1 Рекомендований шлях — майстер `EcrSetup.exe` {#2-1-майстер}

Запустити скопійований на сервер `Ecr-Setup-<версія>.exe` (той самий
майстер, лише self-contained і перейменований `build-installer.ps1`;
розкладений варіант розділу 1 — просто `EcrSetup.exe`) **від імені
адміністратора** (маніфест вимагає це сам — Windows перепитає, якщо
забув). Екрани по черзі, одне питання за раз:

1. **Deployment Mode** — «First deployment» чи «Update an existing
   installation».
2. **Service Account and Network** — обліковий запис служби (Local System /
   gMSA / обліковий запис і пароль), порт, файл `Ecr.msi` (майстер сам
   пропонує `.msi`, що лежить поруч, якщо такий є).
3. **Data Protection Certificate** — сертифікат із `LocalMachine\My`, яким
   захищаються ключі сеансів у базі (розділ 4, S11).
4. **Transport (HTTPS)** — ✎ 2026-09-30 (`D14-08`): HTTPS із сертифікатом
   (типово; список сертифікатів із закритим ключем), «за зворотним проксі» або
   «HTTP — лише стенд». Без явного вибору далі не пустить; докладно — розділ 2.7.
   HTTPS слухає на порту з кроку 2 (для `https://сервер/` — 443).
   Поле **«Дозволені імена хоста»** (PSS-28): наперед заповнене DNS-іменами сертифіката (SAN) і `localhost`;
   `*` дозволено лише явно. Тихе розгортання: `deploy-ecr.ps1 -AllowedHosts '<ім'я1;ім'я2;...>'`.
5. **Database** — SQL Server, назва бази, автентифікація
   (Windows або SQL-логін). ✎ 2026-10-09 (`D-333`): прапорець **«Trust the SQL Server
   certificate (unsafe)»** — типово вимкнений, і тоді сертифікат SQL перевіряється
   (`TrustServerCertificate=False` у рядку служби, `sqlcmd` без `-C`). Увімкнути —
   лише для самопідписаного сертифіката на стенді; майстер показує попередження тут
   і червоний рядок «SQL Server certificate» на екрані Review.
   ✎ 2026-10-09 (AN-117, S2-04): у режимі «Update» (без «Schema already applied separately»)
   на «Next» майстер тим самим запитом, що й `deploy-ecr.ps1`, читає `msdb.dbo.backupset`:
   повна чи диференційна копія не старша за 24 год — далі; інакше зупиняє з підказкою
   `BACKUP DATABASE … WITH COPY_ONLY, CHECKSUM`. Копію, зроблену поза SQL Server (VSS-засіб,
   інший вузол AG), визнає лише явна позначка **«A backup was made outside SQL Server / I accept
   the risk»** — тоді й лише тоді майстер передає `-SkipBackupCheck`, а на екрані Review рядок
   «Database backup» червоний.
6. **Administrator Password** — лише в режимі «First deployment»;
   у режимі «Update» цей екран пропускається сам.
7. **Review** — підсумок усього вище, **без жодного значення пароля**
   (лише «provided»/«not provided») — останній екран перед реальними
   діями, кнопка тут підписана «Install».

Далі — жива панель виконання: чеклист із семи кроків того самого
`deploy-ecr.ps1` (розділ 2.2 нижче — майстер його й викликає, нічого не
дублює; назви кроків у чеклисті — англійською, бо це власний текст
майстра, а не вивід скрипта), і розгортка «Show detailed log» для
повного виводу мовою самого `deploy-ecr.ps1` (українською), якщо щось
пішло не так. У кінці — «Finish» або «Try Again» із поверненням на
екран огляду.

⚠ **Мова:** інтерфейс майстра (написи, кнопки, повідомлення про
помилки) — англійською. «Detailed log» показує сирий вивід
`deploy-ecr.ps1` як є, і той лишається українською — переклад
внутрішніх повідомлень скрипта в цю зміну не входив.

⚠ **Секрети (пароль SQL-логіну, пароль облікового запису служби, пароль
адміністратора) ідуть у `deploy-ecr.ps1` напряму як об'єкти `.NET
SecureString`** — майстер хостить PowerShell **у своєму процесі**
(`Microsoft.PowerShell.SDK`), а не запускає `pwsh.exe` окремо, тож
пастка з розділу 2.2/8 нижче (`SecureString` не переживає межу процесів)
тут узагалі не виникає.

Розділи 3–9 нижче однакові незалежно від того, яким шляхом
поставили — 2.1 чи 2.2.

### 2.2 Альтернатива — `deploy-ecr.ps1` напряму (автоматизація/CI) {#2-2-скрипт}

Той самий результат без GUI — для CI/CD, автоматизованого розгортання
чи якщо `EcrSetup.exe` з якоїсь причини недоступний. На сервері, з
правами адміністратора, у теці, куди скопійовано `Ecr.msi` і звідки
видно репозиторій (або принаймні `tools\deploy-ecr.ps1`):

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force

$cs = Read-Host -AsSecureString -Prompt 'Рядок підключення до SQL Server'
$bp = Read-Host -AsSecureString -Prompt 'Пароль bootstrap-адміністратора (задай сам і запиши)'

.\tools\deploy-ecr.ps1 `
    -SqlInstance 'ІМ''Я_СЕРВЕРА\SQLEXPRESS' `
    -Database 'ECR' `
    -MsiPath '.\Ecr.msi' `
    -ConnectionString $cs `
    -DataProtectionThumbprint '<відбиток сертифіката з Cert:\LocalMachine\My>' `
    -HttpsThumbprint '<відбиток сертифіката HTTPS з Cert:\LocalMachine\My>' -AppPort 443 `
    -BootstrapPassword $bp `
    -FirstDeployment `
    -CreateDatabaseIfMissing `
    -AgentJobOwner 'DOMAIN\ecr-maint'
```

✎ OPS-5 (аудит 2026-12): `-AgentJobOwner` — логін-власник завдань SQL Agent (`14-agent-jobs.sql`), **не**
sysadmin; права й причина — [2.3 «Власник завдань SQL Agent»](#2-3-власник-agent). Без параметра завдання **не
створюються** (жовте попередження), решта розгортання йде далі. Майстер `EcrSetup.exe` у режимі «First deployment»
має на кроці «Database» обов'язкове поле «Job owner login» і передає його як `-AgentJobOwner` (обходу sysadmin у
майстрі немає).

✎ R11-F5/F5-06: `-CreateDatabaseIfMissing` — щоб на чистому сервері (бази `ECR` ще немає, розділ 0)
скрипт створив її сам. Без нього `-FirstDeployment` зупиняється на кроці 1 повідомленням
`database missing` і нічого не змінює. Прапорець діє лише разом з `-FirstDeployment`; майстер
`EcrSetup.exe` передає його сам у режимі «First deployment».

⛔ **З 2026-09-30 (`D14-08`) обов'язковий ще й вибір транспорту** —
`-HttpsThumbprint` (як вище), `-BehindHttpsProxy` або `-AllowHttp` (лише стенд), рівно
один. Без нього `deploy-ecr.ps1` зупиняється на кроці 1: cookie сеансу `Secure`, і на
HTTP вхід з інших машин не працює. Докладно — розділ 2.7.

⛔ **З 2026-09-29 (S11) `-DataProtectionThumbprint` обов'язковий.** Без
сертифіката з закритим ключем у `Cert:\LocalMachine\My` служба в Production
не стартує, і `deploy-ecr.ps1` зупиняється на кроці 1, ще до встановлення.
Сертифікат **один на всі вузли**; обліковому запису служби потрібне право
читання його закритого ключа. Докладно — `docs/admin/operations-runbook.md`
п. 2.1 і п. 6.4 (ротація відкритих ключів після першого ввімкнення).

⛔ **Сертифікат SQL Server** (✎ 2026-10-09, `D-333`, L10-04). Без перемикача
`-TrustServerCertificate` скрипт викликає `sqlcmd` **без `-C`**: SQL Server має
пред'явити сертифікат, якому довіряє ця машина, з іменем, що збігається з
`-SqlInstance`. `-TrustServerCertificate` — свідомий вибір для самопідписаного
сертифіката (стенд): сервер не автентифікується, скрипт друкує попередження.
Перемикач стосується лише викликів `sqlcmd` самого скрипта; рядок служби
`-ConnectionString` складаєте ви — у ньому `Encrypt=Mandatory;TrustServerCertificate=False`
(або `True` за тим самим свідомим вибором).

⛔ **Викликати САМЕ так** (`.\deploy-ecr.ps1 ...`), а НЕ
`pwsh -File .\deploy-ecr.ps1 ...` і не через новий процес: `-ConnectionString`/
`-BootstrapPassword`/`-ServicePassword` — `SecureString`, а `SecureString`
не переживає перехід у ІНШИЙ процес (значення просто зіпсується і впаде
з помилкою конвертації типу). У ТІЙ САМІЙ сесії PowerShell, без `-File`
— обов'язково.

**Що робить цей один виклик** (детально — `docs/build/10-installer.md`
§10): перевіряє передумови → накочує схему БД → встановлює MSI → пише
секрети в реєстр служби → пише нЕсекретну конфігурацію → (лише якщо
задано `-ServiceAccount`, розділ 2.3) стартує службу й чекає, поки
`/health/live` відповість.

⚠ **Без `-ServiceAccount` (як у прикладі вище) служба реєструється, але
СВІДОМО не стартує сама** (`docs/build/10-installer.md` §1.4) — і
скрипт ЗАКОНОМІРНО завершиться помилкою на останньому кроці
(«Служба не відповіла за відведений час»): він чесно чекає на
`/health/live` до кінця, а стартувати службу без облікового запису
свідомо не буде. Це не збій установки — усі попередні 6 кроків уже
відпрацювали. Далі вручну — ✎ 2026-10-10 (R9-F5/F5-04) **обидві** служби: воркер ставиться типово
(I2-2), і `EcrApi` записано `Executor=Worker`, тож без `EcrWorker` кожен перерахунок стоїть у черзі (скрипт
про це теж попереджає жовтим):

```powershell
Start-Service EcrApi
if (Get-Service EcrWorker -ErrorAction SilentlyContinue) { Start-Service EcrWorker }
# Адреса — як у виклику: з -HttpsThumbprint -AppPort 443 — https://<ім'я з сертифіката HTTPS>/health/live;
# з -AllowHttp чи -BehindHttpsProxy — http://localhost:<AppPort>/health/live (типово 5000).
Invoke-WebRequest 'https://<ім''я з сертифіката HTTPS>/health/live' -UseBasicParsing
```

⚠ Без `-ServiceAccount` **обидві** служби мають тип запуску `Manual` (L10-03, `docs/build/10-installer.md`
§1.4): після **кожного перезавантаження** сервера (патчі ОС) і кожного оновлення вони лишаються зупиненими,
доки хтось не виконає цей блок знову. Для контуру, що має переживати перезавантаження без людини, — розділ 2.3
(`-ServiceAccount`: тип запуску `Automatic`, скрипт стартує служби сам).

Якщо потрібно, щоб `deploy-ecr.ps1` сам довів справу до працюючої
служби за один виклик, без ручного `Start-Service` — дивись 2.3.

#### Порядок SQL-скриптів (для DBA, який накочує вручну) {#2-2-порядок-sql}

<!-- generated:sql-order -->
Порядок розгортання SQL-скриптів згенеровано `tools/gen-install-docs.ps1` з `$scripts` у `tools/deploy-ecr.ps1` і `tools/setup-dev-db.ps1` (вони мусять збігатися). Руками не правити. Кожен файл виконується окремою транзакцією `sqlcmd`; DBA, що накочує вручну, дотримується цього порядку:

1. `01-filegroups.sql`
2. `02-partitions.sql`
3. `migration.sql` — міграції EF (ідемпотентний скрипт `dotnet ef migrations script --idempotent`)
4. `11-audit-tables.sql`
5. `07-partition-tables.sql`
6. `08-system-tables.sql`
7. `12-archive-tables.sql`
8. `13-cache-table.sql`
9. `03-archive-proc.sql`
10. `04-partition-maintenance.sql`
11. `05-rpt-views.sql`
12. `17-rpt-datasets.sql`
13. `18-document-issue-counts.sql`
14. `15-cell-tvp.sql`
15. `10-triggers.sql`
16. `06-rcsi.sql`
17. `14-agent-jobs.sql` — лише з `-FirstDeployment` (одноразово, завдання SQL Agent у `msdb`)

Сід (`Sql/seed/**`) у цей перелік не входить: його виконує сам застосунок при першому старті.
<!-- /generated:sql-order -->

### 2.3 Якщо служба має працювати під окремим обліковим записом {#2-3-обліковий-запис}

Через майстер (2.1) — поле «Обліковий запис служби» на екрані 2. Через
`deploy-ecr.ps1` напряму (2.2) — додати до виклику вище:

```powershell
-ServiceAccount 'DOMAIN\ecr-svc$'          # gMSA -- рекомендовано, без пароля
```

або, якщо звичайний (не gMSA) обліковий запис:

```powershell
$svcPass = Read-Host -AsSecureString -Prompt 'Пароль облікового запису служби'
... -ServiceAccount 'DOMAIN\ecr-svc' -ServicePassword $svcPass
```

Без `-ServiceAccount` служби реєструються під `LocalSystem` з типом запуску `Manual` і **не стартують
самі** — ні після встановлення, ні після перезавантаження (✎ 2026-10-10, R9-F5/F5-04; L10-03). Це
годиться лише для стенда, де після кожного перезавантаження й оновлення хтось вручну стартує `EcrApi`
**і** `EcrWorker` (блок «Далі вручну» в 2.2), і лише якщо `LocalSystem` має доступ до SQL Server
(Windows-автентифікація комп'ютера). Робочий контур — з `-ServiceAccount`.

#### DBA: виконати скрипт прав облікового запису служби (перед першим стартом служби) {#2-3-права-служби}

✎ 2026-12-14 (`D-602`, частково замінює `D-66` для MSI): **MSI видає ці права сам** — на кожній установці, оновленні
й відновленні, ідемпотентно: роль `ecr_service` у базі ECR (рівно права нижче), логін служби (`CREATE LOGIN … FROM
WINDOWS`, якщо його немає), користувач і членство в ролі; плюс роль `ecr_legacy_reader` у базі старої системи (п. 2.9).
Члени обох ролей — **усі облікові записи служб MSI**: `SERVICE_ACCOUNT` і фактичні облікові записи служб `EcrApi`/`EcrWorker`
(для локального SQL Server — ще й їх віртуальні `NT SERVICE\EcrApi`/`NT SERVICE\EcrWorker`). Наявний користувач служби з прямими
правами (напр. ручні `GRANT SELECT` 14.12) лишається тим самим користувачем і просто стає членом ролі.

⛔ ✎ 2026-12-17 (аудит C-3): **віддалений SQL Server і служби під LocalSystem/NetworkService/`NT SERVICE\*`** — до SQL
вони йдуть як обліковий запис комп'ютера `ДОМЕН\ІМ'Я$`, а логін на нього дав би доступ до даних ECR **кожному** процесу
цього сервера (іншим службам, запланованим задачам). Тому MSI типово такого логіна **не** створює: без `-ServiceAccount`
установка зупиняється рядком `ECR-DB-ROLES: FAILED - SQL Server is remote …`. Рекомендовано `-ServiceAccount` — gMSA
(`DOMAIN\ecr-svc$`) або окремий доменний обліковий запис. Лише якщо це свідомо прийнято — `deploy-ecr.ps1
-AllowComputerAccountDbLogin` (MSI: `DB_ALLOW_HOST_LOGIN=1`): тоді роль отримає `ДОМЕН\ІМ'Я$`, а журнал MSI — рядок
`ECR-DB-ROLES: WARNING:`.
Скрипт MSI — `installer/Ecr.Installer/DbRoles/ecr-db-roles.sql`, згенерований з того самого переліку, що й блок нижче.
Іде **від імені того, хто встановлює** (Windows-автентифікація; `deploy-ecr.ps1` передає `DB_SERVER`/`DB_NAME`): йому
потрібен `db_owner` у базі ECR (і в базі старої системи) та `ALTER ANY LOGIN`, якщо логіну служби ще немає. Бракує
права — установка зупиняється з назвою права в `ecr-install.log` (рядки `ECR-DB-ROLES:`) і відкочується. Усі зміни
прогону (логін, ролі, права, членства в обох базах) — однією транзакцією: збій посередині нічого не лишає напівзастосованим.
Права користувача служби понад роль (членство в `db_owner` тощо, прямі `GRANT`, `sysadmin`) скрипт не чіпає — лише рядок
`ECR-DB-ROLES: WARNING:` у журналі; приберіть їх вручну, якщо вони не потрібні. Скрипт нижче
лишається для DBA, коли той, хто встановлює, прав на SQL Server не має (або `deploy-ecr.ps1 -SqlLogin`).

Ручний шлях: логін служби (`-ServiceAccount`, напр. `DOMAIN\ecr-svc$`) має бути на SQL Server (`CREATE LOGIN … FROM
WINDOWS` — DBA), а в базі ECR — користувачем рівно з правами нижче. `db_owner` не потрібен; достатність перевіряє тест `ServiceAccountLeastPrivilegeTests` (старт, сід,
рядки, комірки, подання, нічні задачі). Скрипт посилається на об'єкти, які створює крок 2 (схема) `deploy-ecr.ps1`:
на чистій базі — виконати одразу після кроку 2 і до старту служб; якщо служба вже стартувала й упала на правах
(«The EXECUTE permission was denied…»), — після скрипту стартувати `EcrApi` і `EcrWorker` повторно. Повторне
виконання безпечне. `[<DB>]` — база ECR, `[<SERVICE_ACCOUNT>]` — логін служби. Під `LocalSystem` (стенд) —
`NT AUTHORITY\SYSTEM` для локального SQL; логін комп'ютера `DOMAIN\<ім'я>$` для віддаленого — лише свідомо (див. ⛔ вище).

⛔ Блок **генерується** з переліку `ServiceAccountGrants` (`powershell -File tools\gen-install-docs.ps1`) — руками не
правити; той самий скрипт — у `docs/admin/operations-runbook.md` (абзац «Права облікового запису служби»).

<!-- generated:grants -->
```sql
USE [<DB>];
IF DATABASE_PRINCIPAL_ID(N'<SERVICE_ACCOUNT>') IS NULL
    CREATE USER [<SERVICE_ACCOUNT>] FOR LOGIN [<SERVICE_ACCOUNT>];
ALTER ROLE db_datareader ADD MEMBER [<SERVICE_ACCOUNT>];
ALTER ROLE db_datawriter ADD MEMBER [<SERVICE_ACCOUNT>];
GRANT UPDATE ON OBJECT::doc.TableInstanceSeq TO [<SERVICE_ACCOUNT>];
GRANT UPDATE ON OBJECT::doc.TableRowSeq TO [<SERVICE_ACCOUNT>];
GRANT UPDATE ON OBJECT::calc.CalculationResultSeq TO [<SERVICE_ACCOUNT>];
GRANT UPDATE ON OBJECT::dic.RegistryEntryCodeSeq TO [<SERVICE_ACCOUNT>];
GRANT UPDATE ON OBJECT::itg.JobProgressEnqueueSeq TO [<SERVICE_ACCOUNT>];
GRANT UPDATE ON OBJECT::gas.StreamIdSeq TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON TYPE::doc.CellValueTvp TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON TYPE::aud.CellChangeTvp TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::arc.usp_ArchiveYear TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::arc.usp_EnsureAuditPartitions TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::arc.usp_ArchiveAudit TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::arc.usp_RestoreYear TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::arc.usp_PurgeArchivedCalcResults TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateTemplateViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateStableViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateDatasetViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_DescribeDatasetSource TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_PreviewDataset TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_DatasetViewState TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_DatasetOutOfRangeRows TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateRegistryViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateHeaderViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_DescribeDatasetJoin TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_CheckDatasetJoin TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_ArchiveDataset TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::doc.usp_DocumentIssueCounts TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateCalcSubjectViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::doc.fn_VersionOf TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::doc.fn_TemplateVersionOf TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::calc.fn_StreamOwner TO [<SERVICE_ACCOUNT>];
GRANT SELECT ON OBJECT::rpt.fn_PermitWindows TO [<SERVICE_ACCOUNT>];
DENY INSERT, UPDATE, DELETE ON SCHEMA::arc TO [<SERVICE_ACCOUNT>];
```
<!-- /generated:grants -->

⚠ **Кілька екземплярів на одному хості.** Дві служби ECR **однієї ролі**
(дві Api чи перекритий рецикл пулу; два воркери) на **ту саму** базу на одній
машині не ставити: старт другого процесу закриває як покинуті всі
`Running`/`Queued` задачі першого тієї ж ролі, навіть живого. Api й воркер на
одному хості — безпечно: роль входить в `itg.JobProgress.InstanceId`
(`{машина}/{api|wrk}/{GUID}`, P3; ім'я довше 27 символів — перші 18, `~` і
8 hex SHA-256 повного імені), і вони задачі одне одного не закривають. На
різні бази — безпечно. Деталі — `docs/admin/operations-runbook.md`, п. 1.1.

#### DBA: власник завдань SQL Agent (OPS-5) {#2-3-власник-agent}

⛔ **Власник завдань — окремий логін без `sysadmin`.** Крок завдання Agent виконує з правами ВЛАСНИКА, а крок
`ECR: Partitions ahead [<база>]` викликає `arc.usp_EnsurePartitions`, яку може переписати будь-хто з `ALTER` на схемі
`arc` (`db_owner`, `db_ddladmin` бази ECR). Власник-sysadmin (раніше — той, хто запускав `14-agent-jobs.sql`)
робив із адміністратора БАЗИ адміністратора ІНСТАНСУ: правка процедури виконувалась би щомісяця з правами sysadmin.

- Майстер (крок «Database», поле «Job owner login», обов'язкове на першому розгортанні) або
  `deploy-ecr.ps1 -FirstDeployment -AgentJobOwner '<логін>'` передає логін скрипту (змінна sqlcmd
  `EcrAgentJobOwner`). Скрипт до будь-якої зміни в `msdb` відхиляє логін, якого немає на інстансі, і логін із роллю
  `sysadmin` (або той, чиє членство не визначити). Свідомий виняток DBA — `-AllowSysadminAgentJobOwner`
  (`EcrAllowSysadminJobOwner=1`); тоді скрипт друкує попередження.
- Без `-AgentJobOwner` скрипт завдань не виконується зовсім — створити завдання пізніше вручну (під DBA, з SQLCMD
  змінною оточення — так ім'я з пробілом не ламає розбір аргументів):

```powershell
$env:EcrAgentJobOwner = 'DOMAIN\ecr-maint'; $env:EcrAllowSysadminJobOwner = '0'
sqlcmd -S <сервер> -d <база> -E -b -I -f i:65001 -i src\Ecr.Infrastructure\Persistence\Sql\14-agent-jobs.sql
Remove-Item Env:\EcrAgentJobOwner, Env:\EcrAllowSysadminJobOwner
```

Мінімальні права власника (логін створює DBA; `[<DB>]` — база ECR, `[<JOB_OWNER>]` — логін власника):

```sql
USE [<DB>];
IF DATABASE_PRINCIPAL_ID(N'<JOB_OWNER>') IS NULL
    CREATE USER [<JOB_OWNER>] FOR LOGIN [<JOB_OWNER>];
GRANT EXECUTE ON OBJECT::arc.usp_EnsurePartitions TO [<JOB_OWNER>]; -- крок «Partitions ahead»
GRANT ALTER ANY DATASPACE TO [<JOB_OWNER>];  -- SPLIT pf_ByPeriodKey (динамічний SQL — ланцюг власності не діє)
GRANT VIEW DEFINITION TO [<JOB_OWNER>];      -- каталог: межі, індекси, FK (без нього рядки каталогу сховані)
GRANT SELECT ON SCHEMA::doc TO [<JOB_OWNER>]; -- підрахунок рядків, що переїдуть при SPLIT (@MaxRowsToMove)
GRANT SELECT ON SCHEMA::calc TO [<JOB_OWNER>];
```

⚠ Перелік виведено з коду `04-partition-maintenance.sql` і `14-agent-jobs.sql` (запис `itg.MaintenanceRun` і виклик
`arc.usp_EnsureAuditPartitions` — у ланцюгу власності процедури); на живому SQL Server Agent **не перевірено** (у
середовищі розробки Agent немає) — після встановлення DBA запускає обидва завдання вручну (`sp_start_job`) і
переконується, що в історії немає «permission denied», а в `itg.MaintenanceRun` з'явився рядок `EnsurePartitions`.
Наявні завдання з власником-sysadmin — `EXEC msdb.dbo.sp_update_job @job_name = N'<ім'я>', @owner_login_name =
N'<JOB_OWNER>';` для обох.

### 2.4 Побачити план, нічого не роблячи в системі {#2-4-whatif}

Лише для `deploy-ecr.ps1` напряму (2.2) — майстер (2.1) такого режиму
поки не має (окремий пункт на майбутнє, не забутий кут: людина, що веде
майстер, і так бачить кожен крок на екрані 5 перед «Встановити»).

Додати `-WhatIf` до будь-якого виклику вище — жоден `sqlcmd`, `msiexec`
чи запис у реєстр не виконається, лише друк того, що ВІДБУЛОСЬ Б.

### 2.5 Редакція SQL Server: Standard чи Enterprise {#2-5-редакція}

Система підлаштовується під редакцію, і визначається це під час установки
(`D-206`). `deploy-ecr.ps1` на кроці 1 друкує, що знайшов, наприклад:

```
  SQL Server: Enterprise, версія 15.0.xxxx.x (ProductMajorVersion 15, EngineEdition 3, «Enterprise Edition: Core-based Licensing (64-bit)»).
...
Database:EditionMode = Enterprise (визначено за редакцією SQL Server).
```

| Знайдено | `Database:EditionMode` |
|---|---|
| Standard | `Standard` |
| Enterprise Edition | `Enterprise` |
| Developer, Evaluation | `Standard` — зовні це Enterprise (`EngineEdition = 3`), але стенд; бюджет має витримуватись на Standard (`D-103`) |
| Express | зупинка; з `-AllowExpress` (лише dev) — `Standard` |
| нижче 2016 SP1 | зупинка |

Значення пишеться в `Environment` служби (`ECR_Database__EditionMode`)
**лише якщо ти не задав його сам**. Явне сильніше за визначене:
`-EditionMode Standard|Enterprise|Auto` у виклику; або
`"Database": { "EditionMode": "Standard" }` у
`%ProgramData%\ECR\config\appsettings.Production.json` (тоді скрипт у
`Environment` нічого не пише — змінна перекрила б файл); або вже наявний
`ECR_Database__EditionMode` у `Environment` (лишається як є — щоб
перевизначити, прибери його й повтори розгортання). Для продуктиву на
Developer/Evaluation-подібному стенді, де ліцензія цілі — Enterprise,
задай це явно: `-EditionMode Enterprise`.

### 2.6 Воркер перерахунку (служба `EcrWorker`) {#2-6-воркер}

Друга служба — наглядач пулу процесів перерахунку (ФВ-9.8, `D-206`).
✎ 2026-09-30 (I2-2): **типово ввімкнена** — виклик 2.2 ставить її сам, прапорця
не треба. Разом зі службою скрипт перемикає `EcrApi` на перерахунок у пулі
(`ECR_Jobs__Queue__Mode=Database`, `ECR_Jobs__Recalculation__Executor=Worker`
у `Services\EcrApi\Environment`); без служби — `Executor=InProcess`, як раніше.
Режим визначає факт служби, а не намір: якщо після `msiexec` служби немає,
скрипт зупиняється, не записавши `Worker`.

Служба ставиться під тим самим обліковим записом (`-ServiceAccount`), що
й `EcrApi`, отримує той самий рядок підключення в
`HKLM:\SYSTEM\CurrentControlSet\Services\EcrWorker\Environment`, і скрипт
перевіряє, що вона працює.

✎ 2026-11-21 (PERF-12, `D-563`): **у Production воркер обов'язковий.** Режим «черга в базі + `EcrWorker`» — єдиний
рекомендований для продуктиву; `Quartz` усередині `EcrApi` лишається для розробки й малих інсталяцій. Якщо Production
працює на `Quartz` (`-DisableWorker`, SQL Server Express, втрачений `Environment` після оновлення), `EcrApi` пише
попередження в журнал старту, а перевірка `worker` на `/health/ready` жовтіє. Вибір режиму — runbook п. 10.4.

✎ 2026-12-21 (fx-recalc-queue-mode-fail-closed, P1): **`Jobs:Queue:Mode` обов'язковий поза Development.** У
`appsettings.json` типового значення більше немає: без ключа (`ECR_Jobs__Queue__Mode` у `Services\EcrApi\Environment`
або `Jobs:Queue:Mode` у `%ProgramData%\ECR\config\appsettings.Production.json`) `EcrApi` не стартує й пише рядок
`Jobs:Queue:Mode = «»: required outside Development …`; недійсне значення (описка, число) теж зупиняє старт, а не
дає `Quartz` мовчки. `deploy-ecr.ps1` пише ключ сам на кожній установці й оновленні (`Database` зі службою
`EcrWorker`, `Quartz` без неї, або лишає значення файлу майданчика). Явний `Quartz` у Production — дозволений
(мала інсталяція), з попередженням, як і раніше. Примітки до оновлення — `docs/release-notes/queue-mode-fail-closed.md`.

**Без воркера** — додати до виклику 2.2 (і до КОЖНОГО наступного оновлення,
розділ 4 — MSI не пам'ятає цей вибір):

```powershell
-DisableWorker
```

На SQL Server Express (`-AllowExpress`, лише dev-стенд) воркера типово
немає — перерахунок у процесі Api; увімкнути там — `-EnableWorker`.

Через `msiexec` напряму служба ставиться теж типово (`WORKER_ENABLED=0` —
вимкнути), але режим Api MSI не пише: `EcrApi` лишається `InProcess`, служба
простоює, доки режим не задано вручну (розділ 9, ті самі дві змінні; те саме
після КОЖНОГО оновлення MSI — воно стирає `Environment`, розділ 4) —
`docs/build/10-installer.md` §1.6, §7. ✎ 2026-12-21: без `ECR_Jobs__Queue__Mode` (або ключа у файлі майданчика)
`EcrApi` після такого `msiexec` не стартує — задай `Database` (зі службою) чи `Quartz` разом із рядком підключення.

**Перевірка.** `/health/ready` → перевірка `worker`: `Healthy` — пул бере
задачі або Api рахує сам; `Degraded` — Api налаштовано на `Worker`, а служби
`EcrWorker` немає, вона вимкнена, або задачі перерахунку чекають понад 5 хв
і жодна не виконується.

**Налаштування пулу.** Типові значення — у `worker.settings.json` поруч з
`Ecr.Worker.exe` (перезаписується оновленням, не правити). Для майданчика —
змінні служби, вони перекривають файл, але ✎ 2026-09-30 **не переживають
оновлення MSI** (`Environment` служби стирається, розділ 4) — після кожного
оновлення виставте їх знову. Приклад —
цільовий профіль: сервер застосунку 24 ядра / 32 ГБ ОЗП, SQL Server на
окремому сервері (це й є типові значення збірки; явно задавати їх треба
лише тоді, коли профіль сервера інший).
F429: решта типових значень перерахунку (`Jobs:Recalculation`, `Recalculation`, `Calculations`, `Collection`)
вбудована у воркер і збігається з Api; після оновлення нічого не переносити. Щоб змінити таке значення
для перерахунку, задайте змінну служби `EcrWorker`, а не `EcrApi`.
**Обидві служби мусять мати однакові значення** ключів, від яких залежать числа: `Collection:MonthColumnRouting`,
`Calculations:MaxInputCellsPerBinding`, `Calculations:MaxRowEvaluationSteps`,
`Jobs:Recalculation:LaterMonthsWithoutReadChanges`, `Jobs:Recalculation:CellChangeSkewSeconds` (спільний файл
`%ProgramData%\ECR\config\appsettings.Production.json` читають обидві; змінну `ECR_…` задавайте обом).

Ключі воркера:

| Ключ (змінна служби) | Значення | Чому |
|---|---|---|
| `ECR_Jobs__Workers__Count` | `10` | 10 дочірніх процесів перерахунку; решта ядер — застосунку й ОС |
| `ECR_Jobs__Workers__MemoryLimitMb` | `2048` | межа Job Object на один процес; перевищення — OOM у цьому процесі, а не на сервері |
| `ECR_Jobs__Workers__JobMemoryLimitMb` | `22528` | межа на весь пул (22 ГБ): лишає ~4 ГБ застосунку й ~3 ГБ ОС |
| `ECR_Jobs__Workers__MaxDuration` | `00:30:00` | найдовша задача до примусового зняття; ✎ 2026-11-20 (`D-561`): перерахунок документа за рік іде кроками по одному місяцю, і межа діє на **крок** (місяць), а не на весь рік |
| `ECR_Jobs__Recalculation__FanOutMaxConcurrency` | `4` | ✎ 2026-11-20 (`D-561`, PSS-02): скільки документів річного перерахунку проєкту рахуються одночасно — на весь пул разом. Ручний перерахунок, автоперерахунок і залежні в цю межу не входять і обганяють річний розклад. Кожен документ — до `Calculations:MaxParallelism` (4) важких запитів до SQL, тож 4 × 4 ≈ 16 сеансів замість ≈ 40 без межі. Системні залежні, поки йде річний розклад, — у тій самій межі. Значення читає служба `EcrWorker` (у неї й задавати); те саме значення в `EcrApi` у режимі воркера не діє. ✎ 2026-11-21 (L1b): межа, не менша за `ECR_Jobs__Workers__Count`, — попередження старту `EcrWorker` (у дочірнього процесу одне місце, резерву для ручних немає: діти можуть зайняти весь пул) |

Записати (той самий прийом злиття, що в розділі 9 — чужі записи не
чіпати), потім перезапустити службу:

```powershell
$key = 'HKLM:\SYSTEM\CurrentControlSet\Services\EcrWorker'
$env0 = @((Get-ItemProperty $key -Name Environment -ErrorAction SilentlyContinue).Environment) | Where-Object { $_ -and $_ -notlike 'ECR_Jobs__Workers__Count=*' }
Set-ItemProperty $key -Name Environment -Type MultiString -Value ([string[]]($env0 + 'ECR_Jobs__Workers__Count=6'))
Restart-Service EcrWorker
```

**Масові хвилі перерахунку (1000 документів разом) — необов'язкові ключі** (✎ 2026-12-18, CALC-ENGINE-PERF, крок 3).
Без них поведінка та сама, що й раніше: стеля важких перерахунків `Jobs:Recalculation:MaxConcurrent` = **5**.

| Ключ (змінна служби `EcrWorker`; при `InProcess` — `EcrApi`) | Типово | Що робить |
|---|---|---|
| `ECR_Jobs__Recalculation__MaxConcurrent` | — (5) | Явна стеля; завжди перемагає режим нижче. |
| `ECR_Jobs__Recalculation__MaxConcurrentPerSqlCores` | — (вимкнено) | Дільник `N`: коли явну стелю не задано, стеля = max(2, ядра SQL Server ÷ `N`) на старті (`sys.dm_os_sys_info.cpu_count`; потрібне право `VIEW SERVER PERFORMANCE STATE` для облікового запису служби — без нього лишається 5). Рекомендовано `4`: 20 ядер → 5, 64 ядра → 16. |
| `ECR_Jobs__Recalculation__MaxConcurrentFromCoresCap` | — (16) | Верхня межа стелі, виведеної від ядер (не менше 2). |
| `ECR_Jobs__Recalculation__InteractiveReserved` (служба `EcrApi`) | — (0) | ✎ крок 4: скільки місць стелі тримати для інтерактиву — натискання «Перерахувати» й автоперерахунку після правки комірок. Масова робота (PI, відкриття періоду, нічний і річний розклад, каскад) бере не більше «стеля − N», а автоперерахунок після правки обганяє масову чергу. 0 — як було (`D-561`/`D-564c`: останнє місце — лише натисканню, автоперерахунок у загальному порядку). Рекомендовано 1–2 при стелі ≥ 4. Поки що діє в режимі `Jobs:Queue:Mode = Quartz`; черга в базі (`EcrWorker`) — окремим кроком. |

Узгодження з рештою (лише рекомендації, нічого не змінюється само):
- `ECR_Jobs__Workers__Count` (режим `Worker`) — **не менше стелі**: у дочірнього процесу одне місце, тож при меншій кількості
  процесів стеля просто не досягається. При стелі > 10 зважте пам'ять: `Workers__Count × Workers__MemoryLimitMb` ≤ `JobMemoryLimitMb`.
- Resource Governor (`Sql/16-resource-governor.sql`, якщо ввімкнено): `GROUP_MAX_REQUESTS` групи `ecr_background` —
  **не менше стелі × `Calculations:MaxParallelism`** (стеля 16 × 4 = 64), інакше запити гілок стоятимуть у черзі групи.
- На SQL Server: MAXDOP 4 і cost threshold for parallelism 50 (розділ про SQL); під навантаженням дивіться очікування
  `THREADPOOL` і `RESOURCE_SEMAPHORE` — їх поява означає, що стелю треба зменшити.

**Збирач сміття дочірніх процесів воркера — необов'язково** (✎ 2026-12-19, CALC-ENGINE-PERF, крок 9). Типово
дочірні процеси `EcrWorker` працюють із Workstation GC, як і раніше: збірка нічого не змінює. На великих річних
прогонах пауза GC може займати помітну частку часу (аудит: до 26 % у сценарії E). Тоді Server GC можна ввімкнути
змінними середовища служби `EcrWorker` (діти успадковують середовище супервізора) — без перезбирання:

| Змінна служби `EcrWorker` | Значення | Що дає |
|---|---|---|
| `DOTNET_gcServer` | `1` | Server GC: паралельна збірка, коротші паузи; пам'ять процесу більша (купа на ядро). |
| `DOTNET_GCDynamicAdaptationMode` | `1` | DATAS (.NET 8+): Server GC, що сам підлаштовує кількість куп під навантаження — пам'ять ближча до Workstation. Рекомендовано разом із `DOTNET_gcServer=1`. |
| `DOTNET_GCHeapHardLimit` | напр. `0x60000000` | Необов'язково: стеля керованої купи на процес (тут 1.5 ГБ), нижча за `Jobs:Workers:MemoryLimitMb`, щоб GC стискав купу раніше, ніж Job Object зніме процес. |

Перед увімкненням на виробництві: заміряйте на стенді `dotnet-counters monitor -p <pid> System.Runtime`
(`gc-heap-size`, `time-in-gc`, `working-set`) для одного дочірнього процесу під річним перерахунком, і перевірте, що
`Jobs:Workers:Count × робочий набір` ≤ `Jobs:Workers:JobMemoryLimitMb`. Вимкнути — прибрати змінні й перезапустити
службу. Запис змінних — тим самим прийомом злиття, що й вище.

**Профіль «малий SQL Server»** (✎ 2026-11-20, `D-561`): якщо SQL Server спільний або має менше ~16 ядер і 32 ГБ,
а під час річного перерахунку сторінки документів відкриваються повільно (очікування `RESOURCE_SEMAPHORE` на
сервері), зменшіть навантаження пулу: `ECR_Jobs__Workers__Count=4`, `ECR_Calculations__MaxParallelism=2`,
`ECR_Jobs__Recalculation__FanOutMaxConcurrency=2` (той самий прийом запису, що вище). Річний перерахунок іде довше,
але інтерактивна робота не чекає пам'яті SQL. Цільовий профіль (окремий SQL Server 20 ядер / 32 ГБ) — типові значення.

**Нічний перерахунок** (✎ 2026-11-21, PSS-15, `D-562`): **увімкнений одразу після встановлення**, щоночі о 00:30 (місцевий
час сервера `EcrApi`) — до вікна прибирання замінених прогонів 01:00–05:00. Рахує відкриті місяці **поточного року** (а до кінця
пільгового строку проєкту — типово 45 днів після 31.12 — і попереднього) і лише документи, у яких після останнього перерахунку щось змінилось (правки, імпорт, збір PI, довідники, публікації
методологій і шаблонів, відкриття періодів, повернення затверджених аркушів, документи-джерела); затверджені аркуші не
переписує. Документні задачі йдуть у ту саму чергу перерахунку, що й річний розклад, — під стелею
`ECR_Jobs__Recalculation__FanOutMaxConcurrency`, ручний перерахунок їх обганяє. Вимкнути — змінна служби `EcrApi`
`ECR_Jobs__NightlyRecalculation__Enabled=false`; щоночі рахувати все без пропуску незмінних —
`ECR_Jobs__NightlyRecalculation__SkipUnchanged=false` (той самий прийом запису, що в розділі 9; після кожного оновлення MSI —
знову, розділ 4). Підсумок ночі — на сторінці задач і в журналі обслуговування (`operations-runbook.md` п. 4).

Вимкнути, увімкнути назад, відкотити — `docs/admin/operations-runbook.md` §10.

### 2.7 HTTPS: сертифікат, зворотний проксі, стенд {#2-7-https}

✎ 2026-09-30 (`D14-08`, `R-01`). **Транспорт обирається явно.** Cookie сеансу має
ознаку `Secure` (`Auth:RequireHttps = true` — типово, і цю політику інсталятор
не послаблює). Браузер не відсилає `Secure`-cookie по `http://`, тому на HTTP
вхід **з будь-якої іншої машини, ніж сервер**, «вдається», а кожен наступний запит
дає `401`. З самого сервера все працює (`http://localhost` браузер вважає
безпечним контекстом) — тому «у мене працює» тут не доказ. Через це
`deploy-ecr.ps1` (і майстер) вимагає **рівно один** із трьох транспортів; жодного —
зупинка на кроці 1, ще до схеми й MSI:

| Транспорт | Параметр `deploy-ecr.ps1` | Що пишеться в `Environment` служби `EcrApi` | Коли |
|---|---|---|---|
| **HTTPS із сертифікатом** | `-HttpsThumbprint '<відбиток>'` (+ необов'язково `-HttpRedirectPort 80`) | `ASPNETCORE_URLS=https://+:<AppPort>`, `ECR_Transport__Https__CertificateThumbprint`, `ECR_Auth__RequireHttps=true` | майданчик замовника (рекомендовано) |
| **За зворотним проксі** | `-BehindHttpsProxy` | `ASPNETCORE_URLS=http://+:<AppPort>`, `ECR_Auth__RequireHttps=true` | TLS завершує проксі / балансувальник перед застосунком |
| **HTTP, лише стенд** | `-AllowHttp` | `ASPNETCORE_URLS=http://+:<AppPort>`, `ECR_Auth__RequireHttps=false` | одноразовий стенд без сертифіката |

⚠ Параметр транспорту потрібен на **кожному** оновленні, як і решта параметрів
`Environment`: оновлення MSI стирає змінні служби (розділ 4). Змінити транспорт —
повторити `deploy-ecr.ps1` з іншим параметром: скрипт завжди записує
`ECR_Auth__RequireHttps` явно, тож `false` від колишнього `-AllowHttp` не
переживе перерозгортання з HTTPS.

#### Режим «HTTPS із сертифікатом» (рекомендовано)

Сертифікат **дає замовник** (його PKI; інсталятор його не генерує). Вимоги:

1. У сховищі **машини** `Cert:\LocalMachine\My` (не поточного користувача), **із
   закритим ключем**. Скрипт перевіряє це на кроці 1: сертифікат є, ключ є, строк
   чинний (спливає менш ніж за 30 днів — попередження). Відбиток у журнал
   розгортання не друкується — лише суб'єкт і строк дії.
2. **Ім'я в сертифікаті (SAN) збігається з адресою, за якою відкривають
   застосунок** (`https://ecr.customer.local/`, а не IP чи коротке ім'я). Розбіжність —
   попередження браузера на кожному робочому місці, а не помилка служби.
3. Розширене використання ключа — **Server Authentication** (або без
   обмеження). Kestrel відмовляється брати сертифікат, у якого EKU цього не містить, і
   служба не стартує з відповідним текстом у журналі.
4. Ланцюг: проміжні центри — у сховищі проміжних ЦС сервера, корінь — у довірених
   на робочих місцях.
5. **Обліковому запису служби (`-ServiceAccount`) — право читання закритого
   ключа:** `certlm.msc` → сертифікат → «Усі завдання» → «Керування закритими
   ключами…» → «Читання». Скрипт цього не надає. Без права порт відкривається, але
   TLS-рукостискання не відбувається: крок 7 не дочекається відповіді, браузер
   обриває з'єднання, а в журналі подій (джерело `ECR`) і файловому журналі
   лежить помилка захисту каналу.

Це може бути той самий сертифікат, що й для Data Protection
(`-DataProtectionThumbprint`), а може й інший: обидва відбитки — окремі параметри.

```powershell
.\tools\deploy-ecr.ps1 `
    -SqlInstance 'ІМ''Я_СЕРВЕРА\SQLEXPRESS' -Database 'ECR' -MsiPath '.\Ecr.msi' `
    -ConnectionString $cs `
    -DataProtectionThumbprint '<відбиток сертифіката Data Protection>' `
    -HttpsThumbprint '<відбиток сертифіката HTTPS>' `
    -AppPort 443
```

- **Порт.** HTTPS слухає на `-AppPort` — тому ж порту, який MSI відкриває в
  брандмауері (`APP_PORT`). Для звичної адреси `https://сервер/` задайте
  `-AppPort 443`; типове `5000` дасть `https://сервер:5000/`.
- **Перенаправлення `http` → `https`** — необов'язково, `-HttpRedirectPort 80`:
  другий, http-порт, що відповідає `308` на HTTPS-порт (`ASPNETCORE_URLS=https://+:443;http://+:80`,
  `ECR_Transport__Https__Port=443`). ⚠ MSI відкриває в брандмауері лише `-AppPort`: правило
  для http-порту додайте самі —
  `New-NetFirewallRule -DisplayName 'ECR redirect' -Direction Inbound -Protocol TCP -LocalPort 80 -Action Allow`
  (скрипт попереджає про це). Без параметра http-порту немає взагалі.
- **HSTS.** На запитах, що прийшли по HTTPS, застосунок віддає
  `Strict-Transport-Security: max-age=31536000` (рік, без `includeSubDomains`).
  ⚠ Після першого входу по HTTPS браузер відмовиться відкривати **це ім'я** по
  `http://` до кінця строку — повернення назад на HTTP для того самого імені
  можливе лише з боку клієнта.
- **Як застосунок бере сертифікат.** Kestrel у стандартній конфігурації не вміє
  відбиток (лише файл PFX із паролем або `Subject`, а `Subject` — підрядок імені,
  тобто неоднозначний, коли в сховищі старий і оновлений сертифікати одного імені).
  Тому `Ecr.Api` сам знаходить сертифікат за відбитком у `LocalMachine\My`
  (`Transport:Https:CertificateThumbprint`, `HttpsTransport`) і віддає його Kestrel
  для кожної `https://`-адреси з `ASPNETCORE_URLS`. Заданий відбиток без сертифіката
  чи сертифікат без закритого ключа — **відмова старту** з причиною (не тихий
  відкат до HTTP).
- **Перевірка.** Крок 7 `deploy-ecr.ps1` іде по TLS із пришпиленням відбитка й
  доводить, що Kestrel віддає САМЕ заданий сертифікат. Вручну:

  ```powershell
  # ✎ D-585: подробиці перевірок видно лише із самого сервера або після входу (/admin/health)
  (Invoke-WebRequest https://ecr.customer.local/health/ready -UseBasicParsing).Content   # 200; перевірка "transport"
  ```

- **Строк дії.** Перевірка `transport` на `/health/ready` і `/admin/health` жовтіє,
  коли до кінця строку менше 30 днів (і коли він минув); попередження лягає й у журнал
  старту. **Заміна:** поставити новий сертифікат у `LocalMachine\My`, дати службі право
  на ключ, повторити `deploy-ecr.ps1` із новим `-HttpsThumbprint` (це той самий виклик,
  що й оновлення) — служба перезапуститься сама.
- **Кілька вузлів за балансувальником.** Або кожен вузол має власний HTTPS-сертифікат
  (для імені, за яким клієнти звертаються до балансувальника), або TLS завершує
  балансувальник — тоді режим «за проксі». Сертифікат **Data Protection** — один
  на всі вузли в будь-якому разі (розділ 4).

#### Режим «за зворотним проксі» (`-BehindHttpsProxy`)

Проксі (IIS ARR, nginx, апаратний балансувальник) слухає 443 із сертифікатом і
пересилає на `http://<сервер>:<AppPort>`. `Auth:RequireHttps` лишається `true`:
cookie `Secure` працює, бо браузер говорить із проксі по HTTPS. Що треба знати:

- Застосунок **не довіряє `X-Forwarded-*`** (`UseForwardedHeaders` не вмикається).
  Наслідок: він бачить запит як HTTP, тож **HSTS не віддає** — ставте його на
  проксі; перенаправлення `http` → `https` — теж на проксі.
- Обмежувач входу рахує IP клієнта як адресу проксі: без прапорця нижче всі користувачі
  ділять одне вікно 60 входів/хв (локальний вхід; вхід Windows має окреме вікно
  `ECR_Security__RateLimit__WindowsLoginPermitPerMinute`, типово 600/хв, PERF-07). Щоб він брав `X-Forwarded-For`, задайте
  `ECR_Security__RateLimit__TrustForwardedFor=true` і `ECR_Security__RateLimit__KnownProxies=<IP проксі>`
  (через кому, якщо їх кілька). Ланцюг читається **справа наліво**: IIS ARR і nginx
  (`$proxy_add_x_forwarded_for`) **дописують** адресу клієнта праворуч до того, що прислав
  сам клієнт, тож клієнтом вважається найправіший запис, що не є адресою з `KnownProxies`;
  ліві записи (їх може підробити будь-хто) не враховуються. Із `KnownProxies` заголовок
  читається лише від проксі; без нього — від будь-кого, тож тоді прямого доступу до порту
  Kestrel бути не може (старт пише попередження). Подробиці — `operations-runbook.md` §2.1 і §2.1b.
  Вмикайте прапорець лише коли проксі справді дописує `X-Forwarded-For` і ви задали `KnownProxies`; типово він
  вимкнений. Якщо користувачі виходять з однієї справжньої адреси (NAT без проксі, RDS/Citrix), прапорець нічого не
  дає — для них достатньо 600/хв на вхід Windows, а для локального входу підніміть
  `ECR_Security__RateLimit__LoginPermitPerMinute` до очікуваної кількості одночасних входів.
- **Закрийте порт Kestrel брандмауером для всіх, крім проксі:** служба слухає http на
  всіх інтерфейсах (скрипт про це попереджає), а вхід у нього напряму все одно не
  працюватиме (cookie `Secure`), але порт відкритий.
- Проксі має передавати оригінальний `Host`, а його публічне ім'я мусить бути в «Дозволених іменах хоста»
  (`-AllowedHosts`, див. розділ 2.1). Заголовок `X-Forwarded-Host` перевірка CSRF «той самий хост» враховує лише коли
  з'єднання прийшло з адреси з `ECR_Security__RateLimit__KnownProxies`: проксі, що переписує `Host`, **треба** туди внести.
- Проксі має мати таймаути й ліміт тіла запиту, не
  менші за потрібні для імпорту Excel (файли до кількох десятків МБ).
- «Повернути з архіву» окремого таймауту проксі не потребує: довге повернення (позначки введених людьми значень, близько
  хвилини на 120 000 значень, вимір на тестовій базі) іде фоновою задачею, а хід видно на вкладці проєкту. Задача, що впала чи
  яку зупинили, лишає проєкт в архіві без змін; причину й наступний крок показує та сама вкладка.
- Вхід Windows (Negotiate) за проксі зазвичай не працює (потрібне з'єднання
  клієнта з Kestrel «наскрізь»); форма логін/пароль працює.

#### Режим «HTTP, лише стенд» (`-AllowHttp`)

`ECR_Auth__RequireHttps=false`: cookie сеансу **не** `Secure`, пароль і сеанс ідуть
відкритим текстом. Це **не** режим для майданчика замовника. Видимість:
`deploy-ecr.ps1` пише попередження в журнал розгортання; застосунок на старті пише
попередження, а перевірка `transport` на `/health/ready` і `/admin/health` —
`Degraded` (200, не 503) із текстом «HTTP — cookie сеансу не Secure». Стенди
розробки (`smoke.ps1`, `e2e-stand.ps1`, `setup-dev-db.ps1`) `deploy-ecr.ps1` не
використовують: вони самі задають `ECR_Auth__RequireHttps=false` (у Production-режимі
`transport` там теж жовтий — це очікувано, вони читають лише `/health/live`); тести й
Development жовтим не світяться (перевірка жовтіє лише в Production).
Перейти на HTTPS пізніше — повторити `deploy-ecr.ps1` із `-HttpsThumbprint`.

#### Типові пастки HTTPS

| Симптом | Причина | Що робити |
|---|---|---|
| Вхід «вдався», далі `401` на кожен запит; з сервера працює | адреса `http://`, а `Auth:RequireHttps = true`: `Secure`-cookie по HTTP не відсилається (`localhost` — виняток браузера) | HTTPS (`-HttpsThumbprint`) або проксі; на стенді — `-AllowHttp` |
| `deploy-ecr.ps1`: «Транспорт не обрано» | немає жодного з `-HttpsThumbprint` / `-BehindHttpsProxy` / `-AllowHttp` | обрати один; те саме на кожному оновленні |
| `deploy-ecr.ps1`: «Сертифіката HTTPS із заданим відбитком немає…» | сертифікат у сховищі користувача, а не машини, або хибний відбиток | імпортувати PFX у `LocalMachine\My`; `Get-ChildItem Cert:\LocalMachine\My` |
| `deploy-ecr.ps1`: «…без закритого ключа» | імпортовано лише `.cer` | імпортувати PFX із закритим ключем |
| Служба не стартує: «Transport:Https:CertificateThumbprint: …» | сертифікат зник зі сховища після розгортання або відбиток змінено | поставити сертифікат, повторити `deploy-ecr.ps1` |
| Крок 7: «Kestrel віддає ІНШИЙ сертифікат» | у `Environment` служби інший відбиток, ніж заданий | повторити `deploy-ecr.ps1`; перевірити `ECR_Transport__Https__CertificateThumbprint` |
| Крок 7: служба не відповіла, у журналі помилка захисту каналу | службі немає права читати закритий ключ | право «Читання» на ключ (пункт 5 вище), `Restart-Service EcrApi` |
| Браузер: «ім'я не збігається із сертифікатом» | відкрили за IP чи коротким ім'ям, а не за SAN | відкривати за іменем із сертифіката |
| Після оновлення MSI служба знову слухає не той порт / без HTTPS | `Environment` служби стерто оновленням (розділ 4) | повторити `deploy-ecr.ps1` з тим самим параметром транспорту |
| `/health/ready`: `transport` Degraded | `-AllowHttp` у Production, або сертифікат спливає / прострочений | HTTPS із сертифіката замовника, або заміна сертифіката (вище) |

### 2.8 Типізоване дерево НАЕ через PI SQL Client: колонка `TemplateName` {#2-8-nae-templatename}

Імпорт дерева НАЕ з AF ставить елемент на рівень (Region / Area / Site / група обладнання / джерело) за **іменем шаблону
елемента AF** (`Air_Region`, `Air_OnShoreOffShore`, `Air_Area`, `Air_Unit`, `Equipment`). PI Web API віддає шаблон сам. Для
джерела типу **PI SQL Client** запит `ElementListQuery` (ключ `PiSqlClient:<код джерела>:ElementListQuery` або спільний
`PiSqlClient:ElementListQuery`, див. `operations-runbook.md`) **має повертати додаткову колонку `TemplateName`** — ім'я
шаблону елемента AF (текст). Без неї імпорт мовчки лишається на розміщенні за шляхом (як до типів вузлів), без помилки.
Готового прикладу запиту в репозиторії немає (тексти RTQP — у PI-адміністратора), тому ім'я таблиці/стовпця шаблону
в SQL-схемі AF бере адміністратор джерела; вимога лише одна: колонка зветься `TemplateName` і містить саме ім'я шаблону.
Докладніше — `docs/build/NAE-NODE-TYPES.md`.

### 2.9 FLERT: склад газу, лише читання {#2-9-flert}

Склад газу для розрахунків факелів (SG) веде FLERT; ECR щодня копіює його в довідники `STREAM` / `STREAM_CASE` /
`GAS_COMPOSITION` лише для читання (`D-476`). Доступ — окремий SQL-логін до бази FLERT **лише з правом виконати процедуру
читання**; linked server і синоніми не потрібні (`D-268`). DBA сервера FLERT виконує (ім'я логіну — ваше; той самий
логін і пароль потім вносяться в джерело ECR):

```sql
USE [FLERT];
CREATE USER [ecr_flert_reader] FOR LOGIN [ecr_flert_reader];
GRANT EXECUTE ON OBJECT::[<схема>].[<процедура складу>] TO [ecr_flert_reader];
```

`SELECT` на таблиці не потрібен: процедура і таблиці належать `dbo` (ланцюжок власності). ECR у FLERT не пише: запит
іде в транзакції, яку застосунок завжди відкочує. Далі — разовий імпорт кроком
`tools/gas-composition/Import-GasCompositionFromFlert.ps1` (сухий прогін, потім `-Apply`; обов'язкові `-FlertDatabase`, `-DataSourceCode`, `-SourceMetricsQueryFile`): джерело `FLERT` (транспорт `Sql`)
він заводить сам, якщо його немає; код джерела — `Flert:Sync:DataSourceCode`, текст запиту — `Flert:Sync:CompositionQuery`
(напр. `EXEC <схема>.<процедура>;`) у файлі майданчика `%ProgramData%\ECR\config\appsettings.Production.json`;
змінна `ECR_Secrets__Sql__<код>__CompositionQuery` запит перекриває. ✎ 12.2026 (no-hardcode-sources): умовчань у коді й у
`appsettings.json` поставки немає — без цих ключів імпорт лише попереджає (`reason=notConfigured`) і джерело не читає. Щоденного
синку немає; статуси прогону — `operations-runbook.md` п. 4.3.

**Розрахунки факелів (суб'єкти `FLERT_*`, `flert-provision`).** Суб'єкти розрахунку факелів читають події факелів старої
системи через те саме джерело `FLERT` — таблиці `AF_Flarings*` бази старої системи (типово `ECR`; інша —
`Ecr.MethodologyScriptMigration flert-provision … --legacy-db <база>`). Логіну джерела потрібен `SELECT` саме на ці три
таблиці і, для термоокислювача (суб'єкти `FLERT_TOX_*`), на `AF_Air_HSE_Thermaloxidizer` (лише читання, нічого іншого).

✎ 2026-12-14 (`D-602`): роль `ecr_legacy_reader` з рівно цими чотирма `SELECT` **створює MSI** на кожній установці й
оновленні (властивість `LEGACY_DB`, типово `ECR`; `deploy-ecr.ps1 -LegacyDatabase`) і додає до неї обліковий запис
служби — для джерела з Windows-входом служби нічого руками не потрібно. Бази на сервері немає — крок пропускається з
рядком у `ecr-install.log`. Окремий SQL-логін джерела (`ecr_flert_reader`) DBA додає до тієї самої ролі:

```sql
USE [ECR];   -- база старої системи з AF_Flarings*
IF DATABASE_PRINCIPAL_ID(N'ecr_legacy_reader') IS NULL CREATE ROLE [ecr_legacy_reader];
GRANT SELECT ON OBJECT::[dbo].[AF_FlaringsIntermittent_SG] TO [ecr_legacy_reader];
GRANT SELECT ON OBJECT::[dbo].[AF_FlaringsIntermittent_FG] TO [ecr_legacy_reader];
GRANT SELECT ON OBJECT::[dbo].[AF_FlaringsContinuous] TO [ecr_legacy_reader];
GRANT SELECT ON OBJECT::[dbo].[AF_Air_HSE_Thermaloxidizer] TO [ecr_legacy_reader];
CREATE USER [ecr_flert_reader] FOR LOGIN [ecr_flert_reader];
ALTER ROLE [ecr_legacy_reader] ADD MEMBER [ecr_flert_reader];
```

Без цього прогін суб'єкта закінчується `Failed` із помилкою доступу джерела, а попередні результати періоду лишаються чинними.

### 2.10 Налаштування SQL Server: рекомендації DBA (MAXDOP, Resource Governor) {#2-10-sql-інстанс}

Усе в цьому розділі, крім `CE_FEEDBACK_FOR_EXPRESSIONS`, — **рекомендації для DBA**, а не вимоги: розгортання (`deploy-ecr.ps1`, майстер) нічого з цього **не
виконує**, обліковий запис служби не має прав на налаштування інстансу (`D-66`). Рішення про застосування приймає DBA замовника
з огляду на те, що ще працює на цьому інстансі.

**Як відрізнити навантаження ECR (робиться автоматично).** Кожне з'єднання застосунку тепер має `Application Name`:
`Ecr.Api` (служба Api) і `Ecr.Worker.Child` (процеси воркера перерахунку). Бачити їх можна так:

```sql
SELECT s.program_name, COUNT(*) AS sessions, SUM(s.cpu_time) AS cpu_ms, SUM(s.logical_reads) AS reads
FROM sys.dm_exec_sessions AS s WHERE s.is_user_process = 1 GROUP BY s.program_name ORDER BY sessions DESC;
```

Якщо адміністратор сам задав `Application Name` у рядку підключення (`ECR_ConnectionStrings__Ecr`), застосунок його **не
перезаписує** — тоді ім'я мають збігатися з шаблоном класифікатора (`Ecr.Worker%`) або шаблон треба змінити в скрипті.

**Рекомендовані параметри інстансу** (стенд працює на дефолтах — `cost threshold for parallelism` 5, MAXDOP 6, — і саме з
ними один запит перерахунку отримував memory grant ≈ 129 МБ при DOP 6):

| Параметр | Рекомендація | Навіщо |
|---|---|---|
| `cost threshold for parallelism` | **50** (дефолт 5 занадто низький для змішаного навантаження) | дрібні запити Api не стають паралельними |
| `max degree of parallelism` | **не більше 4** і не більше ядер одного NUMA-вузла | менший memory grant на запит, менше `CXPACKET`-очікувань |
| `max server memory (MB)` | задати явно, залишивши ОС і сусідам ≥ 10–15 % RAM | інакше SQL Server забирає все |
| `min memory per query (KB)` | лишити за замовчуванням (1024) | немає підстав міняти |

```sql
EXEC sp_configure 'show advanced options', 1; RECONFIGURE;
EXEC sp_configure 'cost threshold for parallelism', 50; RECONFIGURE;
EXEC sp_configure 'max degree of parallelism', 4;       RECONFIGURE;
```

Значення впливають на **весь інстанс**, тож погоджуються з власниками інших баз. Відкат — повернути попередні значення
(`sp_configure` показує поточні).

**Налаштування бази, яке розгортання ставить саме: `CE_FEEDBACK_FOR_EXPRESSIONS = OFF`**
(✎ 2026-12-28, F139; стосується лише бази ECR, не інстансу). SQL Server 2025 типово тримає його увімкненим і через це
кілька разів поспіль компілює той самий запит звіту: на великій базі - 4-5 компіляцій по 7-12 с на перших читаннях. З
`OFF` компіляція одна. Вимикає його `06-rcsi.sql` під час кожного розгортання, але лише якщо сервер знає це налаштування і
воно ще не вимкнене: зміна очищує кеш планів бази. На старіших версіях SQL Server скрипт нічого не робить. Потрібне право
`ALTER ANY DATABASE SCOPED CONFIGURATION` у базі; `db_owner`, від якого йде розгортання, його має. Службі це право не потрібне.
Подивитися стан:

```sql
SELECT name, value FROM sys.database_scoped_configurations WHERE name = N'CE_FEEDBACK_FOR_EXPRESSIONS';
```

Увімкнути назад (діє до наступного розгортання, яке знову вимкне):
`ALTER DATABASE SCOPED CONFIGURATION SET CE_FEEDBACK_FOR_EXPRESSIONS = ON;`

**Необов'язково: Resource Governor** — `src/Ecr.Infrastructure/Persistence/Sql/16-resource-governor.sql` (у пакеті — `sql\`).
Скрипт **не входить** до порядку з 2.2 і не виконується автоматично. Він створює групу `ecr_background` (MAX_DOP 2, до 10 %
пам'яті пулу на запит, не більше 8 одночасних запитів) і класифікатор за `Application Name`: сеанси `Ecr.Worker*` потрапляють
у групу, `Ecr.Api` та інші — у `default`; тож річний перерахунок не відбирає memory grant у відкриття документів. Виконує
DBA з правами `sysadmin`: `sqlcmd -S <сервер> -d master -E -b -f i:65001 -i 16-resource-governor.sql`. Скрипт ідемпотентний,
не чіпає чужий класифікатор (зупиняється з поясненням), відкат — `@Rollback = 1` у скрипті.

**Що має вирішити DBA:**

1. Яка редакція/версія SQL Server у продукті. Resource Governor є в Enterprise; для Standard — лише SQL Server 2025 (17.x)
   [не перевірено на цільовій збірці: підтвердити до застосування]. На іншій редакції скрипт зупиняється, ізоляція — лише
   через параметри вище.
2. Чи приймає замовник Resource Governor взагалі (інстанс-рівневе налаштування; один класифікатор на інстанс).
3. Значення `cost threshold for parallelism`, MAXDOP, `max server memory` для цього інстансу.

---

## 3. Перший вхід у систему {#3-перший-вхід}

Тут вважаємо, що служба вже `Running` (розділ 2 — сама, якщо задавали
`-ServiceAccount`, або вручну через `Start-Service EcrApi`, якщо ні) і
`/health/live` відповідає. Автентифікація — **не лише** через
Windows-обліковий запис: є звичайна форма логін/пароль, і саме нею
треба скористатись першого разу.

1. Відкрити адресу застосунку — `https://<ім'я з сертифіката>[:<AppPort>]/` (розділ 2.7;
   з `-AppPort 443` порт не пишеться). ✎ 2026-09-30: раніше тут стояло
   `http://<сервер>:5000/` — воно працює лише на стенді з `-AllowHttp`. Це вже РЕАЛЬНИЙ
   інтерфейс застосунку, не документація API.
2. Форма входу → **не** кнопка "Windows" — звичайний логін/пароль:
   - логін: `bootstrap`
   - пароль: той, що ввели в `-BootstrapPassword` на кроці 2.1
3. Застосунок одразу вимагає змінити пароль — це очікувано.
4. Обліковий запис `bootstrap` має право `Security.ManageUsers`. Через
   нього — видати права РЕАЛЬНОМУ (домен- чи локальному) користувачу,
   під яким люди будуть заходити щодня.
5. Щойно якийсь інший користувач отримає право `Security.ManageUsers`,
   `bootstrap` автоматично деактивується сам — видаляти вручну не треба.

⛔ **Прибирати пароль bootstrap вручну не треба** (`Q-215`): він ніколи
не потрапляє в реєстр служби — застосунок сам читає його з одноразового
файлу (`%ProgramData%\ECR\config\bootstrap.secret`) при першому старті
й одразу видаляє файл, незалежно від результату. Якщо файл усе ж
лишився на диску після успішного першого входу — це означає, що
видалення не вдалося (перевір Event Log, джерело `ECR`, на попередження
"не вдалося видалити одноразовий файл"), і тоді прибрати його вручну
дійсно потрібно — але це відхилення від норми, не штатний крок.

---

## 4. Оновлення на нову версію {#4-оновлення}

✎ 2026-12-24 (`docs/release-notes/month-rows.md`): **річні таблиці з місяцями в рядках.** Перший старт нової версії порівнює
копії місяців такої таблиці, щонайбільше `Jobs:RowMonths:CompareSeconds` секунд на таблицю (типово 15; приблизно 0,5 с на
документ із 80 000 комірок в усіх місяцях). Не вистачило часу - таблиця лишається як була, а нічна перевірка називає її разом
із цим ключем. Для бази з сотнями документів збільште його на одне оновлення: `ECR_Jobs__RowMonths__CompareSeconds` в
`Environment` служб `EcrApi` і `EcrWorker` до старту. Застосунок відповідає лише після порівняння, а `deploy-ecr.ps1` чекає
на `/health/live` близько хвилини: за більшого значення крок 7 може завершитися помилкою, хоча старт триває. Тоді дочекайтеся
відповіді `/health/live`, служби не перезапускайте.

✎ 2026-12-21 (PR #1452, CI `msi-service-start`): `deploy-ecr.ps1` більше не пише **порожній** запис у
`Services\EcrApi|EcrWorker\Environment` (на свіжій установці він ставав першим, і SCM не передавав службі
жодної змінної — `EcrApi` падав з «рядок підключення не заданий»). На оновленні наявні порожні записи
`Environment` прибираються при першому записі скриптом; решта записів не змінюється.

⚠ ✎ 2026-11-02 (`DB-1`): **служба під логіном без `db_owner` — три нові права до старту нової версії.** Без
першого падає кожен запис рядка й комірки, без двох інших не генеруються вʼюхи SSRS (`reportviews` = Degraded).
Виконати після кроку 2 (схема) `deploy-ecr.ps1` і до старту служб; повний перелік — п. 2.3, нотатка —
`docs/release-notes/db-service-account-grants.md`:

```sql
USE [<DB>];
GRANT EXECUTE ON OBJECT::doc.fn_VersionOf TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::doc.fn_TemplateVersionOf TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateTemplateViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateStableViews TO [<SERVICE_ACCOUNT>];
```

⛔ **Перед оновленням на цю версію (S11, 2026-09-29) — один раз, до запуску
оновлення.** Відтепер служба в Production не стартує, доки ключі кільця
Data Protection не захищені сертифікатом. Тому заздалегідь:

1. Імпортувати **один** сертифікат **із закритим ключем** (PFX) у
   `Cert:\LocalMachine\My` на **кожному** вузлі — той самий на всіх, інакше
   вузли не прочитають ключі один одного.
2. Дати обліковому запису служби право **читати закритий ключ** цього
   сертифіката (`certlm.msc` → сертифікат → «Усі завдання» → «Керування
   закритими ключами…» → «Читання»).
3. Передати відбиток: `deploy-ecr.ps1 -DataProtectionThumbprint '<відбиток>'`
   (приклад нижче) або крок «Сертифікат Data Protection» у майстрі
   `EcrSetup.exe`.

Що буде, якщо забути: `deploy-ecr.ps1` без відбитка (чи з відбитком
сертифіката, якого немає або який без закритого ключа) зупиняється на
кроці 1 «передумови» — **до** схеми й MSI, тож працююча служба не
зупиняється й не змінюється. Ризик лише один — **ручне оновлення MSI** без
`deploy-ecr.ps1` і без відбитка в реєстрі служби: нова версія встановиться,
але служба не стартне («Production: ключі кільця DataProtection … не
захищені»). Лікування — ті самі три кроки, потім `Start-Service EcrApi`.

⚠ Згоду `Auth:DataProtection:AllowUnprotectedKeys` на майданчику **не
вмикати** як обхід: з нею служба стартує, але ключі сеансів лишаються
відкритими в базі й бекапах (саме те, що S11 закриває), старт пише
`Critical`, а перевірка `db` постійно стоїть у `Degraded`. Вона лише для
одноразових стендів розробки.

Після першого старту з сертифікатом — одноразова ротація старих відкритих
ключів: `docs/admin/operations-runbook.md` п. 6.4.

Зібрати новий `.msi` з БІЛЬШИМ номером версії (крок 1), скопіювати на
сервер, і:

```powershell
# ✎ R8-Z7-02: обліковий запис, під яким служба працює ЗАРАЗ (MSI його не пам'ятає):
(Get-CimInstance Win32_Service -Filter "Name='EcrApi'").StartName

.\tools\deploy-ecr.ps1 `
    -SqlInstance 'ІМ''Я_СЕРВЕРА' -Database 'ECR' `
    -MsiPath '.\Ecr.msi' -ConnectionString $cs `
    -ServiceAccount 'DOMAIN\ecr-svc$' `
    -DataProtectionThumbprint '<відбиток сертифіката з Cert:\LocalMachine\My>' `
    -HttpsThumbprint '<відбиток сертифіката HTTPS>' -AppPort 443
```

⛔ ✎ 2026-10-10 (R8-Z7-02): `-ServiceAccount` — **той самий, що показав `StartName`**, на КОЖНОМУ
оновленні (звичайний, не gMSA, обліковий запис — ще й `-ServicePassword`, розділ 2.3). Пропускайте його
лише якщо `StartName` = `LocalSystem` (служба й так під ним, розділ 2.1). Інакше `MajorUpgrade`
перереєструє `EcrApi`/`EcrWorker` під `LocalSystem` з типом запуску `Manual`, крок 6 їх не стартує,
крок 7 не дочекається `/health/live` — простій. Повтор скрипта з `-ServiceAccount` **тим самим**
`.msi` обліковий запис не поверне: для вже встановленого продукту це режим обслуговування (runbook
§10.2). Лікування — `msiexec /i Ecr.msi /qn /l*v reinstall.log REINSTALL=ALL REINSTALLMODE=vomus
SERVICE_ACCOUNT=<той самий> WORKER_ENABLED=<1 або 0>` (звичайний обліковий запис — ще й
`SERVICE_PASSWORD`), потім знову цей виклик `deploy-ecr.ps1`, але з `-SkipSchema` (`Environment` і
старт). Якщо там SQL Server Express — додайте `-AllowExpress` (без нього крок 1 зупиниться).

(без `-BootstrapPassword` і без `-FirstDeployment` — це не перше
розгортання; `-ConnectionString`, `-DataProtectionThumbprint` і параметр
транспорту (`-HttpsThumbprint` / `-BehindHttpsProxy` / `-AllowHttp`, розділ 2.7)
усе одно потрібні: ⛔ ✎ 2026-09-30 **`Environment` служб оновлення MSI стирає**
(`MajorUpgrade` перевстановлює службу; перевірено CI-джобом `msi-install`,
крок D3), і крок 4/7 повертає їх щоразу. Тому оновлення — це завжди цей
виклик, а не голий `msiexec`: без нього Api лишається без рядка підключення й
на типовому Quartz/`InProcess`, а `EcrWorker` стоїть без роботи. Змінні,
яких скрипт не пише (`ECR_Jobs__Workers__*`, розділ 2.6), виставте знову.
Те саме після відкату на попередню MSI.)

⚠ **Воркер (розділ 2.6).** ✎ I2-2: оновлення без прапорців ставить (чи лишає)
службу `EcrWorker` і перемикає `EcrApi` на `Executor=Worker` — зокрема на
сервері, де воркера досі не було. Щоб лишитись без воркера, `-DisableWorker`
потрібен на КОЖНОМУ оновленні: MSI не пам'ятає `WORKER_ENABLED` (скрипт
попереджає перед `msiexec`, якщо так прибирається наявна служба).

`MajorUpgrade` сам знімає стару версію й ставить нову
(`docs/build/10-installer.md` §1.5). ✎ 2026-10-09 (S2-04, HU-13 Q3): **простій є** —
від зміни схеми (крок 2/7) до старту нової версії (крок 6/7) ✎ 2026-10-10 (R8-Z7-01):
тривалість залежить від бази й **не заміряна**: перше оновлення з RC16 чи старішої
версії будує офлайн (на будь-якій редакції, Enterprise теж) індекс `IX_CalculationResult_DocRun` на
всій `calc.CalculationResult`; вікно — за пробним прогоном на копії (runbook §8.2, «Індекси
`calc.CalculationResult` з `07-partition-tables.sql`»). Перед
першим скриптом схеми `deploy-ecr.ps1` зупиняє `EcrWorker` і `EcrApi`. ✎ 2026-11-14 (B118, R-1): оновлення з
версії до #898 так само офлайн будує два індекси архіву `IX_arc_CellValue_Row` і `IX_arc_TableRow_Instance`
(`12-archive-tables.sql`; columnstore-таблиці `arc.*` не дозволяють `ONLINE` на жодній редакції): на порожньому
архіві — секунди, на наповненому — пропорційно до обсягу `arc.CellValue`, вікно — за пробним прогоном (runbook
§8.2, «Індекси `arc.*` з `12-archive-tables.sql`»). ✎ 2026-12-28 (пачка 23): оновлення з будь-якої
попередньої версії один раз перебудовує `IX_CalculationResult_DocRun` (документ став першим у ключі) - офлайн на будь-якій редакції;
служби на цей час уже зупинено. ✎ 2026-12-13 (fx-calc-issues-purge AC-5): оновлення на версію з
міграцією `20261209161815_CalcSubjectStandalone` будує фільтрований індекс `IX_CalculationResult_Subject` на всій
`calc.CalculationResult`: на Enterprise/Developer — `ONLINE`, **на Standard/Express — офлайн** (читання й запис результатів
чекають; тривалість ≈ одне читання таблиці) — закладайте у вікно за пробним прогоном. Після вікна, у тихий час, — необов'язковий
крок довіри CHECK власника (runbook §8.12). ✎ 2026-12-23 (R4): оновлення на версію з міграцією
`R4_ApprovedMonthContent` — **один раз, доки служби ще зупинені**, — крок «прив'язки раніше затверджених аркушів»
(runbook §8.13): без нього зміна прив'язки змінить і затверджені місяці, а картка `approvedcontent` на `/health/ready`
жовта. А ще раніше `deploy-ecr.ps1`
вимагає свіжу копію бази (`msdb.dbo.backupset`, не старша за `-BackupMaxAgeHours`,
типово 24 год; `-SkipBackupCheck` — для автоматизації). Деталі —
`docs/admin/operations-runbook.md` §8 «Копія і зупинка служб». Конфігурація в `%ProgramData%\ECR\config\`
і ~~логи в~~ тека `%ProgramData%\ECR\logs\` **переживають** оновлення
(`NeverOverwrite` — той самий файл, що адміністратор, можливо, вже
відредагував, оновлення його не чіпає).

> ✎ **2026-09-18:** переживає саме **тека**, а не логи — писати в неї нема
> кому, файлового логера в застосунку немає (§7, `R-02`). Формулювання
> лишається перекресленим, бо рівно з нього й починається хибний висновок
> «логи десь є».

Якщо MSI будували БЕЗ `-MsiPath` (тобто `deploy-ecr.ps1` сам викликав
`build-msi.ps1`) — достатньо `-Version` замість `-MsiPath`.

⚠ **Без `-ServiceAccount` (розділ 2.3) служби на час оновлення зупиняються
БЕЗУМОВНО (крок 2), а скрипт запускає їх знову лише за умови заданого
`-ServiceAccount`.** Якщо служба працює під окремим обліковим записом — див. ⛔ R8-Z7-02
вище: без `-ServiceAccount` вона опиниться під `LocalSystem`. Якщо перше встановлення робили без нього (сервіс
підняли вручну, розділ 2.1) і оновлення робиться так само без нього —
після оновлення служби лишаться `Stopped`, і це не збій:
`Start-Service EcrApi` **і** `Start-Service EcrWorker` (якщо воркер є; ✎ 2026-10-10, R9-F5/F5-04) після
кожного такого оновлення й перезавантаження — очікувана дія, не діагностика.

---

## 5. Перевстановлення / відновлення {#5-перевстановлення}

⛔ ✎ 2026-10-10 (R8-Z7-05): **будь-який `msiexec` поза `deploy-ecr.ps1`** може лишити службу без
`Environment` (рядок підключення, відбиток DP, режим Api) — runbook §8; для оновлення MSI це перевірено
CI-джобом `msi-install` (D3), для ремонту — не перевірялось, тож розраховуйте на гірше. Знімок
`Environment`, який робить `deploy-ecr.ps1`, бачить лише те, що лежить у службах **на момент його
запуску**. Тому перед будь-яким кроком нижче збережіть `Environment` обох служб (там секрети — файл
тримайте як пароль і видаліть після відновлення):

```powershell
(Get-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi).Environment    > env-EcrApi.txt
(Get-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\EcrWorker).Environment > env-EcrWorker.txt
(Get-CimInstance Win32_Service -Filter "Name='EcrApi'").StartName                 # обліковий запис служби
```

**Файл пошкоджено чи службу знесли вручну, версія та сама:** не голий `msiexec /f`, а перевстановлення
з тим самим обліковим записом (MSI не пам'ятає `SERVICE_ACCOUNT` і `WORKER_ENABLED`; без них служба
стане `LocalSystem`/`Manual`, розділ 4), а **одразу після нього** — `deploy-ecr.ps1` з тими самими
параметрами, що при оновленні (розділ 4), плюс `-SkipSchema`:

```powershell
msiexec /i Ecr.msi /qn /l*v repair.log REINSTALL=ALL REINSTALLMODE=vecmus SERVICE_ACCOUNT=<StartName вище> WORKER_ENABLED=<1 або 0>
.\tools\deploy-ecr.ps1 -SkipSchema <ті самі параметри, що в розділі 4>
```

Якщо `StartName` = `LocalSystem`, `SERVICE_ACCOUNT` не передавайте (і `-ServiceAccount` теж); звичайний
(не gMSA) обліковий запис — ще й `SERVICE_PASSWORD` / `-ServicePassword`. Змінні, яких скрипт не пише
(`ECR_Secrets__*`, `ECR_PiWebApi__AllowedHosts__*`, `ECR_Jobs__Workers__*`, телеметрія,
`ECR_Auth__DataProtection__PreviousCertificateThumbprints`), звірте зі збереженим файлом і, якщо
зникли, поверніть (розділ 9). Службу, яку вже знесли вручну, зберегти не вийде — її змінні беріть з
документації майданчика.

**Хочеться почати з чистого аркуша на цій самій базі** (рідко потрібно
— спершу перевстановлення вище). Спершу те саме збереження `Environment` і `StartName`, потім:

```powershell
msiexec /x Ecr.msi /qn
# ... потім секція 2 заново, БЕЗ -FirstDeployment (схема вже накочена,
# 14-agent-jobs.sql удруге не потрібен), з -ServiceAccount = збережений StartName
```

Після `/x` служб немає, тож `deploy-ecr.ps1` нічого з попереднього `Environment` не відновить: змінні,
яких він не пише (перелік вище), поверніть зі збереженого файлу (розділ 9). Без
`ECR_Auth__DataProtection__PreviousCertificateThumbprints` ключі кільця, захищені попереднім
сертифікатом, не розшифруються.

⛔ Видалення MSI **не чіпає** базу даних і **не чіпає** `%ProgramData%\ECR\`
(логи й конфіг лишаються на диску — прибирає адміністратор вручну, якщо
вважає за потрібне).

---

## 6. Видалення {#6-видалення}

```powershell
msiexec /x Ecr.msi /qn /l*v uninstall.log
# або за ProductCode, якщо самого .msi під рукою немає:
msiexec /x {ProductCode} /qn
```

Служба зупиняється й прибирається, файли з `Program Files\ECR\` —
теж. База даних, `%ProgramData%\ECR\logs\` і
`%ProgramData%\ECR\config\` — **лишаються**, видаляти окремо, якщо
потрібно.

---

## 7. Де шукати, коли щось не так {#7-діагностика}

| Що | Де |
|---|---|
| Лог самої установки MSI | `ecr-install.log` (поруч, куди вказано `/l*v`) |
| Лог застосунку (файловий, Serilog) — **✎ 2026-09-20: існує, див. «Файловий журнал» нижче** | `%ProgramData%\ECR\logs\ecr-yyyyMMdd.log`; фактичну теку показує `/admin/health` → «Log directory» |
| Системний Event Log | джерело **`ECR`** (те, яке реєструє MSI), канал `Application`, рівень `Warning` і вище — **✎ 2026-09-28 (U15): на встановленнях до цього виправлення — `Ecr.Api`, див. нижче** |

> ⛔ **✎ 2026-09-18 (директива №14 §9, `R-02`/`R-03`). Обидва рядки вище
> брехали, і саме тому були найдорожчими в таблиці: адміністратор, у якого
> щось не так, іде за ними першими — у порожню теку.** Перевірено в коді:
>
> - **файлового логера немає взагалі.** `src/Ecr.Api/Ecr.Api.csproj:20-25` —
>   чотири `PackageReference`, жодного `Serilog.*` серед них;
>   `src/Ecr.Api/Program.cs` не містить ані `builder.Logging`, ані
>   `AddFile`, ані будь-якої згадки Serilog (`git grep -iE "Serilog|AddFile" -- src/Ecr.Api`
>   — нуль збігів). Теку `%ProgramData%\ECR\logs` інсталятор створює
>   (`10-installer.md:286`), і в неї ніхто ніколи нічого не пише;
> - **джерело Event Log не те, яке зареєстровано.** MSI реєструє джерело
>   `ECR` (`installer/Ecr.Installer/Service.wxs:74`:
>   `<util:EventSource Log="Application" Name="ECR" …>`), а застосунок пише
>   під назвою застосунку — `Program.cs:22` викликає
>   `builder.Host.UseWindowsService()`, і провайдер Event Log, який той
>   додає, бере `SourceName` за замовчуванням, тобто `Ecr.Api`. Ніде в `src/`
>   немає ані `AddEventLog`, ані `EventLogSettings`, ані `SourceName` —
>   отже перевизначення джерела теж немає.
>
> ⚠ Практичний наслідок, поки `D14-09` не зроблено: під Windows-службою
> консолі не існує, файлу немає, тож **стек винятку з `CorrelationId` не
> зберігається ніде**. У журналі `Application` осідає лише те, що пройшло
> дефолтний фільтр провайдера (`Warning` і вище), і шукати це треба за
> джерелом `Ecr.Api`, а не `ECR`. Повний текст помилки з кореляцією
> відтворюється тільки запуском `Ecr.Api.exe` з консолі.
>
> ⚠ `tools/deploy-ecr.ps1:661` теж посилає адміністратора у `%ProgramData%\ECR\logs`
> — це той самий дефект, і виправляється він **разом** зі скриптом (`D14-09`),
> не цією правкою документа.
>
> ✎ **2026-09-20 (рішення №10 директиви №15). Перший пункт і «практичний
> наслідок» вище ЗАСТАРІЛИ: файловий журнал є.** Запис не видалено — він
> пояснює, чому на встановленнях до цієї версії тека порожня. ~~Про джерело
> Event Log (`Ecr.Api`, не `ECR`) усе сказане лишається чинним: цю половину
> `D14-09` ще не зроблено.~~ Посилання `deploy-ecr.ps1` на теку логів відтепер
> правдиве.
>
> ✎ **2026-09-28 (аудит U15). Другий пункт вище теж ЗАСТАРІВ: застосунок пише
> під джерелом `ECR`** — тим самим, яке реєструє MSI (`EventLogSource.Name`,
> виклик `AddEcrEventLogSource` у `Program.cs`). Шукати в журналі
> `Application` — за `ECR`. На встановленнях до цієї версії записи лежать під
> `Ecr.Api` (якщо обліковому запису служби взагалі вдалося створити таке
> джерело). Ім'я джерела в MSI, `deploy-ecr.ps1`, runbook і цьому документі
> звіряє `EventLogSourceTests`.
| Чи стартувала служба | `Get-Service EcrApi` |
| Чи відповідає застосунок | `http://localhost:<APP_PORT>/health/live` (з HTTPS — `https://<ім'я з сертифіката>/health/live`; по `https://localhost` браузер і `Invoke-WebRequest` скаржаться на ім'я — це не збій) |
| Транспорт і строк сертифіката HTTPS | `/health/ready` → перевірка `transport` (Degraded — `-AllowHttp` у Production або сертифікат спливає) |
| Детальний стан БД/партицій | `http://localhost:<APP_PORT>/health/db` |
| Рядок підключення (постійний секрет) | `Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi' -Name Environment` |
| Одноразовий файл bootstrap-пароля (має зникнути після першого входу — `Q-215`) | `Test-Path (Join-Path $env:ProgramData 'ECR\config\bootstrap.secret')` |

### Файловий журнал {#7-файловий-журнал}

- **Де:** `%ProgramData%\ECR\logs\ecr-yyyyMMdd.log` (теку створює MSI; обліковий
  запис служби має на неї повні права — `Folders.wxs`). Фактичну теку, в яку
  процес справді пише, показує `/admin/health` → «Log directory»; рядка немає —
  файл не пишеться.
- **Ротація:** новий файл щодоби; файл понад 100 МБ перекочується в
  `ecr-yyyyMMdd_001.log`. Зберігаються **30 останніх файлів**, старіші
  видаляються самі.
- **Що в рядку:** час, рівень, `[CorrelationId]`, `[uid:<числовий UserId>]`,
  `[ім'я машини]`, категорія, повідомлення, стек винятку. `CorrelationId` — той
  самий, що у відповіді з помилкою (`X-Correlation-Id`), тож шукати:
  `Select-String -Path "$env:ProgramData\ECR\logs\ecr-*.log" -Pattern "<correlationId>"`.
  Логінів, SID, паролів, тіл запитів і рядка підключення в журналі немає.
- **Рівні** — секція `Logging:LogLevel` (одна на консоль, Event Log і файл).
- **Як змінити** — у `%ProgramData%\ECR\config\appsettings.Production.json` або
  змінними оточення служби (`ECR_Logging__File__Directory`):

  ```json
  { "Logging": { "File": { "Directory": "D:\\Logs\\ECR", "RetainedFiles": 30, "FileSizeLimitMb": 100 } } }
  ```

  Змінні оточення в шляху розгортаються; відносний шлях рахується від теки
  `Ecr.Api.exe`; порожній рядок вимикає файл. Обліковому запису служби потрібне
  право запису в нову теку.
- **Якщо в теку не вдається писати** — служба стартує й працює БЕЗ файлу, а в
  Event Log (джерело `ECR`) лягає попередження «Файловий журнал вимкнено…» із
  причиною.

Найшвидша перевірка "чи взагалі щось не так із самим застосунком, а не
з інсталятором": зупинити службу й запустити `.exe` напряму, побачити
консоль наживо:

```powershell
Stop-Service EcrApi
& "C:\Program Files\ECR\Api\Ecr.Api.exe"
# Ctrl+C, потім Start-Service EcrApi, коли розібрались
```

---

## 8. Типові помилки та їх причини {#8-типові-помилки}

Список — з РЕАЛЬНИХ прогонів, не з документації Microsoft.

| Симптом | Причина | Що робити |
|---|---|---|
| `Error 1920` при встановленні | Служба намагається стартувати одразу, але немає доступу до SQL (типово — під `LocalSystem`) | Задати `-ServiceAccount` з правами на БД, або дати `LocalSystem`/`NT AUTHORITY\SYSTEM` доступ у SQL Server |
| `Error 1923` | Заданий `-ServiceAccount` БЕЗ пароля (і це не gMSA) | Додати `-ServicePassword`, або використати gMSA (без пароля) |
| `0x80070534` / `ERROR_NONE_MAPPED` про обліковий запис | Ім'я облікового запису не резолвиться в SID (типово — локальний профіль з міткою Microsoft-акаунта) | Використати домен-обліковий запис або `LocalSystem` замість особистого логіну |
| `Error 1053` (служба не відповіла вчасно) — вже ПІСЛЯ успішної установки | Сам процес `Ecr.Api.exe` падає/висне при старті — інсталятор тут ні до чого | Розділ 7: запустити `.exe` напряму, побачити справжню помилку |
| Вхід «вдається», далі `401` на кожен запит (з сервера працює) | HTTP при `Auth:RequireHttps = true`: `Secure`-cookie по HTTP не відсилається | Розділ 2.7: HTTPS із сертифіката замовника (`-HttpsThumbprint`), проксі або — лише стенд — `-AllowHttp` |
| `deploy-ecr.ps1`: «Транспорт не обрано» | не задано жодного з `-HttpsThumbprint` / `-BehindHttpsProxy` / `-AllowHttp` | Розділ 2.7; параметр потрібен на кожному оновленні |
| `deploy-ecr.ps1`: «.NET SDK не знайдено, а він потрібен для: …» | запуск без `-MsiPath` (кличеться `build-msi.ps1`) або схема не з пакета й без `-SkipSchema` (кличеться `dotnet ef`) | На чистому сервері — `-MsiPath` і запуск із пакета майстра (`sql\` і `migration.sql` поруч зі скриптом) або `-SkipSchema`; SDK для цього шляху не потрібен |
| `EcrApi` не стартує, у журналі (`%ProgramData%\ECR\logs`) Critical `Jobs:Queue:Mode = «»: required outside Development …` | ✎ 2026-12-21: режиму черги немає ні в `Environment` служби, ні у файлі майданчика (ручний `msiexec` стер `Environment`, власний запуск без `deploy-ecr.ps1`); типового значення в `appsettings.json` більше немає | Перезапустити `deploy-ecr.ps1` (пише ключ сам) або розділ 9 нижче: `ECR_Jobs__Queue__Mode=Database` (зі службою `EcrWorker`) чи `Quartz` (без неї) |
| `InvalidOperationException`: рядок підключення не заданий | `-ConnectionString` не передавали, або він не потрапив у реєстр служби | Розділ 9 нижче — задати вручну, або перезапустити `deploy-ecr.ps1` з `-ConnectionString` |
| Форма входу малює `⟦...⟧` замість тексту | Каталог UI-рядків не завантажився (мережа/API), а не помилка перекладу | Перевірити `/api/v1/ui-strings` (чи що є фактичним шляхом), дивитись мережеву вкладку браузера |
| `npm : cannot be loaded because running scripts is disabled` | Execution Policy | `Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force`, або викликати `npm.cmd` замість `npm` |
| Кракозябри в помилках `.ps1`-скриптів | Стара PowerShell 5.1 читає кириличний `.ps1` без UTF-8 BOM у системній кодовій сторінці | Скрипти цього дерева вже мають BOM; якщо власний скрипт — зберегти як UTF-8 **з BOM** |
| `Cannot convert ... to SecureString` при виклику з `-ConnectionString $cs` | Викликали через `pwsh -File script.ps1 -Param $secureVar` — це НОВИЙ процес, `SecureString` не переживає межу процесів | Викликати `.\deploy-ecr.ps1 ...` напряму в тій самій сесії, без `-File` |
| `The property 'Statement' cannot be found` під час `npm ci`/`npm run build` | Власний `npm.ps1` несумісний зі `Set-StrictMode -Version Latest` | Викликати `npm.cmd` замість голого `npm` |
| `sqlcmd`/служба: «The certificate chain was issued by an authority that is not trusted» (або `SSL Provider … certificate`) | ✎ 2026-10-09 (`D-333`): сертифікат SQL Server перевіряється, а він самопідписаний чи ім'я не збігається з екземпляром | Поставити на SQL Server сертифікат, якому довіряє сервер застосунку, з іменем екземпляра; лише на стенді — прапорець майстра «Trust the SQL Server certificate (unsafe)» / `-TrustServerCertificate` і `TrustServerCertificate=True` у рядку |
| `sqlcmd`: не може підключитись до `localhost` | SQL Server Express встановлюється як ІМЕНОВАНИЙ екземпляр | `<ІмяКомп'ютера>\SQLEXPRESS`, не голий `localhost` |
| `CS2012`: файл `.pdb` зайнятий | Одночасна/перервана збірка лишила процес `VBCSCompiler.exe` з відкритим файлом | `dotnet build-server shutdown`, за потреби `Stop-Process` на залишених `VBCSCompiler`/`dotnet` |
| `npm error EPERM ... unlink ... esbuild.exe` | Запущений `npm run dev` тримає файл у `node_modules` | Зупинити dev-сервер (`Stop-Process` на `node`/`esbuild`) перед `npm ci` |

---

## 9. Ручні операції з реєстром служби (без deploy-ecr.ps1) {#9-ручні-операції}

⚠ **Це розділ про рядок підключення (`ECR_ConnectionStrings__Ecr`) —
постійний секрет, потрібний службі щоразу при старті.** Bootstrap-пароль
(`Q-215`) сюди більше **не** належить: він живе одноразовим файлом
(`%ProgramData%\ECR\config\bootstrap.secret`), не реєстром, і застосунок
прибирає його сам — див. розділ 3 вище. Якщо потрібно задати bootstrap-
пароль вручну, без `deploy-ecr.ps1 -BootstrapPassword` і без майстра:

```powershell
# ✎ R11-F5/F5-05: у PowerShell `%ProgramData%` НЕ розкривається (це синтаксис cmd) —
# шлях береться з $env:ProgramData.
$secret = Join-Path $env:ProgramData 'ECR\config\bootstrap.secret'
Set-Content -LiteralPath $secret -Value '<пароль тут>' -Encoding UTF8 -NoNewline
# ACL звужити на обліковий запис служби (Read, Delete) вручну —
# icacls, чи Set-Acl тим самим прийомом, що Set-BootstrapSecretFile
# у tools/deploy-ecr.ps1 — інакше файл лишається читабельним ширше,
# ніж треба.
Restart-Service EcrApi
```

⚠ Застосунок використовує файл лише з власником `BUILTIN\Administrators` або `SYSTEM`
(`BootstrapSecretFile.UntrustedOwner`): файл з іншим власником він **не читає, а видаляє**, і
адміністратора bootstrap не буде створено. `Set-BootstrapSecretFile` у `tools/deploy-ecr.ps1` ставить
власника явно (`SetOwner('BUILTIN\Administrators')`) на порожньому файлі з захищеним ACL і лише потім
пише пароль; вручну після `Set-Content` перевірте `(Get-Acl $secret).Owner` і за потреби
виправте його тим самим `Set-Acl`. Найнадійніше — не вручну, а `deploy-ecr.ps1 -BootstrapPassword`.

✎ 2026-12-21 (fx-recalc-queue-mode-fail-closed): окрім рядка підключення, службі `EcrApi` потрібен режим черги
`ECR_Jobs__Queue__Mode` (`Database` зі службою `EcrWorker`, інакше `Quartz`) — без нього вона не стартує. Задається
тим самим фрагментом нижче (`$name = 'ECR_Jobs__Queue__Mode'`, `$value = 'Database'`), якщо його немає у
`%ProgramData%\ECR\config\appsettings.Production.json`.

Рядок підключення живе у
`HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi\Environment`
(REG_MULTI_SZ) — той самий канал, яким сам Windows SCM передає оточення
процесу служби. `deploy-ecr.ps1` робить це автоматично; нижче — те саме
вручну, якщо оркестратор недоступний або треба точковий фікс.

**Задати/замінити один запис, не займаючи інші:**

```powershell
$name  = 'ECR_ConnectionStrings__Ecr'
# D-333: сертифікат SQL перевіряється; TrustServerCertificate=True — лише стенд із самопідписаним
$value = 'Server=<ІМ''Я>\SQLEXPRESS;Database=ECR;Trusted_Connection=True;Encrypt=Mandatory;TrustServerCertificate=False'

$key = 'HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi'
$existing = (Get-ItemProperty -Path $key -Name Environment -ErrorAction SilentlyContinue).Environment
$updated = @($existing | Where-Object { $_ -notlike "$name=*" }) + "$name=$value"
Set-ItemProperty -Path $key -Name Environment -Value $updated -Type MultiString

Restart-Service EcrApi
```

**Прибрати один запис** (загальна форма — рядок підключення міняється
рідко, але буває):

```powershell
$name = 'ECR_ConnectionStrings__Ecr'
$key  = 'HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi'
$existing = (Get-ItemProperty -Path $key -Name Environment -ErrorAction SilentlyContinue).Environment
$updated = @($existing | Where-Object { $_ -notlike "$name=*" })
Set-ItemProperty -Path $key -Name Environment -Value $updated -Type MultiString

Restart-Service EcrApi
```

⛔ **Секрети НІКОЛИ не пишуться** в
`%ProgramData%\ECR\config\appsettings.Production.json` чи будь-який
інший файл `appsettings*.json` (D-11, `docs/build/04-environment.md`
§6) — лише в реєстр служби, як вище. Цей JSON-файл — ЛИШЕ для
несекретних налаштувань майданчика (наприклад, `Telemetry:OtlpEndpoint`).

Експорт метрик по OTLP за замовчуванням **вимкнено**. Увімкнути — у тому ж
файлі `"Telemetry": { "Enabled": true, "OtlpEndpoint": "http://<колектор>:4317" }`
і `Restart-Service EcrApi`; без адреси служба не стартує. Подробиці й перевірка —
`docs/admin/operations-runbook.md` §3.4.
