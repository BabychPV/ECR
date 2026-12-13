# tools/land: завантаження вкладки «2. Contract» шаблону Land

Скрипти PowerShell (Windows PowerShell 5.1 і PowerShell 7) працюють через REST API ECR.
Нічого не видаляють. Не запускати проти робочої бази замовника без рішення людини.

## На якому шаблоні запускати

`Apply-ContractHeader.ps1 -TemplateCode Land` потребує шаблон **Land**. Шаблон з фіксованими
таблицями без рядків (наприклад, DataGen) публікацію не пройде: `ECR-TMPL-4228`. Скрипт тоді
зупиняється з поясненням і переліком доступних шаблонів (`GET /api/v1/templates`).
Шаблон Land створюється імпортом методології: `tools/Ecr.MethodologyImport`.

## Порядок

1. Довідники LAND_*: `Import-ContractDictionaries.ps1` (спершу `-DryRun`).
2. Шапка: `Apply-ContractHeader.ps1 -TemplateCode Land` (спершу `-DryRun`).
   `-MigrateDocumentId 3,4` переносить документи на нову версію (Safe) і тоді, коли шапка вже
   на потрібній версії (0 змін). Dry-run міграції виконується завжди, застосування лише при `canApply`.
   Повторний запуск ідемпотентний: документ, що вже на цільовій версії, дає «документ N: вже на версії X — 0 змін»
   (код 0); інші відмови лишаються помилкою.
   ⚠ Список id: з сесії PowerShell — `-MigrateDocumentId 3,10`; через `powershell -File` кома дає один
   рядок, тому пишіть у лапках `-MigrateDocumentId "3,10"` (приймаються також `"3;10"` і `"3 10"`).
   Без лапок старіші версії скрипта читали «3,10» як 310.
   Документи переносяться лише на останню опубліковану версію (старіший `-SourceVersionId` без змін —
   помилка). Фонова міграція: відповідь 202 обробляється автоматично (опитування `GET /jobs/{id}`,
   `-MigrateTimeoutMinutes`, за замовчуванням 60). Застосування міграції (LP-43) за замовчуванням іде у
   фоні: у тілі `async: true`, сервер відповідає 202 + `jobId`, скрипт опитує задачу до завершення
   (великий проєкт не впирається в таймаут HTTP). `-Synchronous` — явний синхронний режим (200 зі
   звітом); `-Async` застарів і нічого не змінює. Сухий прогін завжди синхронний.
   Якщо в шаблону вже є чернетка, скрипт зупиняється: вона може містити чужі незавершені правки.
   Перегляньте її, опублікуйте чи видаліть вручну або запустіть із `-UseExistingDraft`
   (несумісний з `-SourceVersionId`).

## Безпека стенда (RC21)

- Лише локальний стенд: `-BaseUrl` має вести на `localhost`, `127.0.0.1` або `[::1]`, а SQL (`-SqlConnection` у
  Build-LandTemplate) — на локальний сервер (`localhost`, `.`, `(local)`, `127.0.0.1`, `::1`, ім'я цієї машини, `(localdb)`)
  і на базу з іменем `EcrLand*`: локальний прод-інстанс старої системи не проходить. ⚠ `-SqlConnection` **не має
  значення за замовчуванням** (раніше цілив у живий `EcrLandUi`): задайте його явно або дайте `-ConfirmStand
  <адреса>/<база>` — база `EcrLand*` береться з нього (`localhost:5101/EcrLandAccP` → `EcrLandAccP`, сервер
  `localhost`); без жодного з двох (навіть із `-DryRun`) скрипт відмовляє. Іменований екземпляр — лише явним `-SqlConnection`. Те саме для `Compare-LandParity.ps1` і
  `Compare-LandParityFull.ps1`: `-SqlConnection` без дефолту, обов'язковий у SQL-режимі (без `-EcrResultsFile` / `-StateFile`).
  Рядок підключення розбирається `SqlConnectionStringBuilder` (при дублі ключів перемагає останнє, як у SqlClient).
  Чужа адреса (в т.ч. https) - відмова ще до входу.
- Мутації — лише з явним `-ConfirmStand`. Apply-ContractHeader/Import-ContractDictionaries: адреса API (`localhost:5094`,
  `http://localhost:5094` або `localhost`; має збігатися з `-BaseUrl`). Build-LandTemplate: адреса І база —
  `localhost:5094/EcrLandUi` (або `http://localhost:5094/EcrLandUi`): URL API базу не називає, тож без імені бази
  підтвердження відхиляється. Без нього скрипти не роблять жодного не-GET виклику і SQL-запису; `-DryRun` лише читає.
  Build-LandTemplate передає дочірнім скриптам лише адресну частину сам.

## Адреса і вхід

- `-BaseUrl` або `$env:ECR_BASE_URL` (за замовчуванням `http://localhost:5092`).
- Обліковий запис: `-User` (або `$env:ECR_USER`) і `-Password` (SecureString). Пароль вводьте
  приховано: `$pw = Read-Host 'Пароль ECR' -AsSecureString`, далі `-Password $pw`. Пароль у відкритому
  тексті в командному рядку (`-Password 'пароль'`, `$env:ECR_PASSWORD = 'пароль'`) осідає в історії
  PSReadLine (у PowerShell 5.1 вона зберігається у файлі), тож так не робіть. `$env:ECR_PASSWORD`
  скрипти читають лише для автоматизації (CI, де значення дає менеджер секретів): змінна середовища
  видна всім дочірнім процесам сеансу, і скрипти не обіцяють її приховувати.
- **https**: працює як є.
- **http**: дозволено лише для localhost, 127.0.0.1, ::1. Сесійний cookie має прапор Secure і по
  http його не надсилає Windows PowerShell 5.1 (інакше 401), тому скрипт копіює cookie без Secure
  тільки для loopback. Для інших адрес по http скрипт відмовляє до відправлення пароля:
  використовуйте https.

## -DryRun

`-DryRun` (або `-WhatIf`) виконує лише читання: показує, що було б змінено.

```powershell
$pw = Read-Host 'Пароль ECR' -AsSecureString   # прихований ввід, до історії не потрапляє
.\Import-ContractDictionaries.ps1 -BaseUrl http://localhost:5092 -User admin -Password $pw -DryRun
.\Import-ContractDictionaries.ps1 -BaseUrl http://localhost:5092 -User admin -Password $pw
.\Apply-ContractHeader.ps1 -TemplateCode Land -BaseUrl http://localhost:5092 -User admin -Password $pw -DryRun
.\Apply-ContractHeader.ps1 -TemplateCode Land -BaseUrl http://localhost:5092 -User admin -Password $pw -MigrateDocumentId 3,4
# з cmd / планувальника (powershell -File): список у лапках
powershell -NoProfile -File .\Apply-ContractHeader.ps1 -TemplateCode Land -MigrateDocumentId "3,10"
```

## Permit -> PRM_AIR (поле шапки Permit)

За замовчуванням поле шапки `Permit` вказує на `LAND_PERMIT` (маніфест `header-fields.json`, ключ `permitLookup.default`).
Перемикач `-PermitLookup LAND_PERMIT|PRM_AIR` є в `Apply-ContractHeader.ps1` і `Build-LandTemplate.ps1`; без нього
поведінка Land-інструментів не змінюється.

Вмикати `-PermitLookup PRM_AIR` лише після рішення про перемикання й ремапу: нова версія шаблону з іншим довідником у
полі `Permit`, що має значення, відхиляється міграцією документів (`guardedWithData`), тож спершу значення документів
переносяться з `LAND_PERMIT` на записи `PRM_AIR` (за номером дозволу), і лише потім публікується версія. З `PRM_AIR` скрипти
читають перелік довідників з `?includePermitHeaders=true` (шапки дозволів у звичайному переліку приховані), а записи
шапки дозволу - з `entries?documentId=` (лише активні й чинні у вікні проєкту). Довідник `LAND_PERMIT` скрипти не чіпають.

Номер дозволу для шапки тестових документів `Build-LandTemplate.ps1` не зберігається в git: його задають
`-PermitNumber KZ01TEST0001` (синтетичний приклад) або `-PermitPickFile <json поза git>` з ключем `Permit`
(`{"Permit":"KZ01TEST0001"}`, напр. `.sync-local\permits\header-pick.json`). Для `LAND_PERMIT` без номера береться перший
запис довідника (з повідомленням у журналі); для `-PermitLookup PRM_AIR` номер обов'язковий, інакше зрозуміла помилка.

## Повна побудова шаблону Land і бази UI-приймальної

`Build-LandTemplate.ps1` будує з `docs/delivery/reference-data/land-template/land-template.model.json` весь шаблон Excel
`RDS_xxx_Template_Land_2026_v1.0.4.0` (20 звітних аркушів, 83 таблиці, ~5 тис. колонок), довідники (`LAND_*`, у т.ч. «2. Contract»),
шапку Contract (13 полів, через `Import-ContractDictionaries.ps1` і `Apply-ContractHeader.ps1`), методології AF (рули, прив'язки,
golden-тести, публікація другою особою), проєкт, ролі й користувачів, документи. Ідемпотентний: повтор = 0 змін.

```powershell
.\Build-LandTemplate.ps1 -BaseUrl http://localhost:5094 -BootstrapPassword (Read-Host 'bootstrap' -AsSecureString) -Stage All
.\Verify-LandTemplate.ps1 -BaseUrl http://localhost:5094 -User land-owner -Password (Read-Host 'land-owner' -AsSecureString)
```

Формули рівня комірки (D1): у моделі таблиці 7.0 лежить `cellFormulas` (216 перехресних формул 7.0 ← 7. Water Report виду
`(a+b+c)/1000`); `Put-CellFormulas` записує їх `PUT /api/v1/template-versions/{id}/tables/{tableDefId}/formulas/cell/{rowKey}/{columnDefId}`
після побудови структури (потрібен сервер із цим маршрутом; колонка комірки в моделі має тип `Formula`). `-DryRun` друкує їх кількість.

Модель Excel -> JSON перегенеровується скриптом `model-gen\run-model-gen.ps1` (Python 3.12 + openpyxl). Деталі й правила
відображення — `docs/delivery/reference-data/land-template/README.md`.

## Паритет розрахунків: стара система <-> ECR (локально, прод лише для читання)

Інструмент порівнює результати, ЗБЕРЕЖЕНІ старою системою (CalcResult_Emissions_*), з розрахунком ECR на тих самих
вхідних (документи LAND-PROD-n стенда). Значення прода НІКОЛИ не потрапляють у репозиторій, хмару чи листи:
файли еталона й результату пишуться лише ПОЗА репозиторієм (скрипти відмовляють шляху всередині репо), у звітах
лише ідентифікатори, кількості, класи розбіжностей і відносні похибки.

1. Export-LandParityOracle.ps1 -OutFile <поза репо> [-Months 1,2,5,7] - лише SELECT ... WITH (NOLOCK) під READ
   UNCOMMITTED у локальній прод-БД (-Database ECR); повторює вибірку експортера зразка (один EFID на таблицю й
   місяць) і зберігає по рядку: підпис вхідних (для вирівнювання) і збережені результати за (EFID, місяць, NAE).
2. Перерахувати документи стенда (завантажувач або POST /api/v1/documents/{id}/recalculate).
3. Compare-LandParity.ps1 -JsonDir <каталог зразка> -OracleFile <...> -OutFile <поза репо> [-TolAbs 1e-9 -TolRel 1e-12]
   читає calc.CalculationResult поточного прогону з локальної EcrLand* (SQL, без API й без записів) і групує
   розбіжності за методологією / виходом / класом. Без -IncludeValues значення у вихідний файл не пишуться.
   -EcrResultsFile - офлайн-режим (тести, архівні прогони).

Допуск: сховище calc.CalculationResult.Value - `decimal(34,16)` (16 знаків після коми; перевірено за
EcrDbContextModelSnapshot.cs і `HavePrecision(34, 16)` в EcrDbContext). Поріг `-StorageAbs` = 5e-13 у
інструментах - історична константа (половина 12 знаків; формулювання «12 знаків» у попередній редакції README було
хибним для сховища ECR), а НЕ фізична точність сховища: допуск не звужувався, зміна порога - окреме рішення.
|d| <= 5e-13 - вважається округленням
(MATCH; MATCH_ROUNDING_LOSS, якщо відносна похибка при цьому > 1e-9); |d| <= -TolAbs (1e-9) - NEAR (відносна
похибка в таблиці); решта - MISMATCH_* (напрямок: ECR_ZERO, LEGACY_ZERO, відношення x1000 / 3.6 / 3600 ... ).
Причини відсутності результату розділено: MISSING_NOT_IN_ECR, MISSING_NOT_PUBLISHED (методологію не опубліковано),
MISSING_NO_BINDING (немає прив'язки до колонки результату), MISSING_BOUND_NO_RESULT (рядки відхилено правилом
категорії / не завантажено lookup), MISSING_ROW, MISSING_OUTPUT. Стара система не пише Land_No у результат:
рядки зі спільним NAE (і тим самим паливом) позначаються AMBIGUOUS_KEY і не порівнюються.
Сторожі: LandParityHarnessTests (Architecture).

### Повний паритет (усі документи, усі періоди, кілька EFID)

Для повного набору (документи `LAND-PROD-n.json` із кількома періодами, кілька EFID прода) — окремі скрипти, наявні
сигнатури вище не змінено. Усе локально, поза репозиторієм; у виході (summary / cells) значень немає.

1. `Export-LandParityOracleFull.ps1 -OutFile <поза репо>.tsv [-Year 2026] [-Months 3]` — усі збережені результати
   `CalcResult_Emissions_Air_Land*` року в TSV (efid, місяць, таблиця, NAE, компонент, фаза, tons, gsec, методологія,
   час, джерело). Лише `SELECT ... WITH (NOLOCK)`, локальний сервер, БД `ECR`. **Файл зі значеннями - не комітити.**
2. Перерахувати документи стенда (Current-прогони за всі періоди).
3. `Compare-LandParityFull.ps1 -JsonDir <каталог> -OracleTsv <...> -SqlConnection <EcrLand*> -OutPrefix <поза репо>`
   → `<OutPrefix>.summary.json` (класи загалом `classes`, по методологіях `byMethodology`, групи
   методологія/таблиця/клас з медіаною, p95, max відносної похибки) і `<OutPrefix>.cells.tsv` (не-MATCH клітинки:
   документ, період, таблиця, rowKey, кількість рядків, EFID, методологія, вихід, клас, відносна похибка).
   Офлайн (тести) замість SQL: `-StateFile` (JSON `methodologies` / `tables` / `results`).

Що відрізняє від harness зразка: (1) рядки вирівнюються **за позицією** `p<doc>-<seq>` (той самий JSON — вхід
завантажувача), а не за підписом входів; (2) мапа методологія → таблиця береться з `cfg.CalculationBinding`,
`-MethodologyTable '<regex>=<Т>[+<Т>]'` доповнює методології без прив'язки (C08 / C11 / C12), далі вбудована мапа
C05 / C06_01 / C07_*; для методології з кількома таблицями результат приписується тим, де рядок існує, а
невирішені випадки лічить `multiTableResults` у summary (ключ рядка результату таблиці не містить); (3) нові
класи `ROW_NOT_LOADED_CAPPED` (рядок прода є, у документі ECR його немає, а таблиця вже має `MaxDynamicRows`
рядків - ліміт шаблону) і `ROW_NOT_LOADED_NO_CELLS`; суфікс `_ZERO` - результат старої 0; допуски й решта
класів ті самі (MATCH ≤ 5e-13 abs; MATCH_ROUNDING_LOSS при rel > 1e-9; NEAR ≤ 1e-9).

Параметри: `-Months 3` (лише ці місяці; дефолт - усі), `-Documents LAND-PROD-5,...` / `-MinDocument` / `-MaxDocs`,
`-GroupBy '<Т>=<Кол>[+<Кол>]'` (ключ групи NAE замість авто-колонки фази; для C12_01; перша колонка - ще й фільтр
`Component_Phase` старої), `-AggregateBy NaePhase`, `-ValidateOnly` (лише розібрати й надрукувати параметри).

**`-AggregateBy NaePhase`** (для AMBIGUOUS_KEY): результат старої не має Land_No, тож клітинку старої за
(EFID, NAE, фаза) порівнюють із **сумою** значень ECR за рядками групи; одна клітинка на (група, методологія,
вихід). Класи з префіксом `AGG_`: `AGG_MATCH`, `AGG_MATCH_ROUNDING_LOSS`, `AGG_NEAR`, `AGG_MISMATCH*`,
`AGG_MISSING_*`, `AGG_ROW_NOT_LOADED_*`; сума, що не збіглась при частково не завантажених рядках групи, -
`INCOMPLETE_ROW_NOT_LOADED_*` (не дефект виразу). Допуск зберігання множиться на кількість доданків. Без
`-AggregateBy` ключі лишаються `AMBIGUOUS_KEY` (порахований так само, як у harness зразка).

Сторожі: LandParityFullHarnessTests (Architecture): експортер лише читає, вихід не в репо, розбір параметрів,
класи на синтетичній фікстурі без даних прода, у файлах виходу значень немає.

### C12_02 / C12_03: зіставлення імен виходів (репетиція вікна 13.10, B4)

Стара система зберігає результат ключем `(методологія, компонент = код)`, тобто `ECW_EC_tons_<код>`. ECR називає виходи
інакше, тож без нормалізації C12_02/C12_03 давали лише `MISSING_OUTPUT`/`ECR_ONLY`/`LEGACY_STATUS_SKIP`. Тепер
`Add-LandParityEcrResult` зводить імена (`ConvertTo-LandParityCanonicalOutput`):

| Вихід ECR | Умова | Ключ старої системи |
|---|---|---|
| `ECW_EC_tons\|gsec_XXX` | у результата є речовина (SUBSTANCE_CODE запису довідника, інакше код запису) | `ECW_EC_tons\|gsec_<код речовини>` (C12_03) |
| `ECW_EC_tons\|gsec_XXX` | речовини немає | лишається `XXX` -> `ECR_ONLY`; кількість - `outputsWithoutSubstance` у summary |
| `ECW_EC_tons\|gsec_<код>_type1\|_type2` | методологія зі списку TypeFold (за замовчуванням `^ECW_C12_02$` і `^ECW_C11_13$`, збігається з етапом ParityBranch) | `ECW_EC_tons\|gsec_<код>` |
| обидві гілки одного ключа | TypeFold | клас `BRANCH_BOTH_PRESENT` (значення не порівнюється: старий код пише одну гілку) |
| `ECW_EC_*_415_type1` | NullType1 (C12_02: код 415) | лишається повним іменем -> `ECR_ONLY` (type1 для 415 у старому коді немає; ParityBranch ставить йому `NULL`) |
| `ECW_EC_*_<код>*` з речовиною проходу, відмінною від `<код>` | будь-яка | пропускається, лічильник `foreignSubstanceIgnored` |

D-425, «лише Running»: вихід ECR, якого немає в легасі, у групі з рядком, що має колонку статусу не `Running`
(або порожню), - клас `ECR_NON_RUNNING` (`AGG_ECR_NON_RUNNING`) замість `ECR_ONLY`; лічильник - `ecrNonRunningCells`
у summary, після фільтра (`-Stage RowFilter`, `land-row-filter.json`) має бути 0. Групи таблиць без колонки статусу
не позначаються.

Таблиці за замовчуванням (коли немає прив'язки): `^ECW_C12_02$` -> `T10_03+T11_03`, `^ECW_C12_03$` -> `T10_01+T11_01`.
Фаза/групування C12_*: колонка `Land_TypeFuel` знаходиться сама; для `Land_TypeStream` (T11_03) задайте
`-GroupBy 'T11_03=Land_TypeStream'`. Інші методології з гілками - `-TypeFoldMethodology '<regex>[;<regex>]'`.

Звіт (без значень): у `summary.json` - `buckets` (по методології) і `bySubstance` (методологія x речовина), у
`<OutPrefix>.buckets.tsv` - ті самі рядки: `matched`, `withinThreshold` (збіг лише завдяки порогу `-RelThreshold`,
за замовчуванням `1e-9`; NEAR/MISMATCH* з відносною похибкою ≤ порога), `mismatch`, `ecrOnly`, `oracleOnly`
(MISSING_*, ROW_NOT_LOADED_*, METHODOLOGY_DIFF), `explainedSkip` (LEGACY_STATUS_SKIP: легасі пропускає не-Running
рядок; summary `formatVersion` 5 (було 4), стовпець після `oracleOnly`; `-GroupBy` з колонкою, якої немає в таблиці, дає
`summary.warnings` + Warning у лозі, а `-StrictGroupBy` - ненульовий код виходу), `other` (AMBIGUOUS_KEY, LEGACY_DUP_CONFLICT,
AGG_LEGACY_COPY_COUNT_DIFF, INCOMPLETE_*, BRANCH_BOTH_PRESENT), `zero` (комірки з нульовою старою), `relP95`, `relMax`. Сторож -
LandParityC12CompareTests (Architecture; синтетика, мутаційні докази: гілка не знімається, речовина не підставляється,
обидві гілки не виявляються).

#### LEGACY_ROW_SUM: підсумок легасі = сума всіх копій ключа (LAND-POST-K7 C12_01, `formatVersion` 5)

Легасі пише ОДИН запис на рядок-джерело (R_Land_SetResult, без дедуплікації), а `modified` - це `Identity.ModifiedTime`
рядка, не час запуску. Тому на ключ (efid, міс., таблиця, NAE, потік, речовина) копій рівно стільки, скільки Running-рядків
у групі, а підсумок легасі - СУМА всіх копій. Harness раніше брав `latest` (одну копію) або `LEGACY_DUP_CONFLICT`; ECR-сума
n рядків проти однієї копії давала `rel = 1 - 1/n` (11/12, 13/14) - це не дефект обчислень ECR. Тепер (`-AggregateBy
NaePhase`):

- група = усі рядки ключа (efid, NAE, фаза), навіть з одним `Land_No` (пара Hydraulic oil): `oldV = сума копій`;
- кількість копій != кількості Running-рядків групи - `AGG_LEGACY_COPY_COUNT_DIFF` (група `other`, значення не
  порівнюється; `LEGACY_DUP_CONFLICT` лишається для негрупованих ключів);
- LAND-POST-K8-RESIDUE (summary `formatVersion` 6): група БЕЗ Running-рядків (усі Removed/NULL, `expCopies = 0`) і без
  власної фази в еталоні (fallback фази підставив копії ІНШИХ фаз того ж efid+NAE) - `AGG_LEGACY_STATUS_SKIP`
  (`explainedSkip`), а не `AGG_LEGACY_COPY_COUNT_DIFF`. Running-група з іншою кількістю копій (напр. 3 копії на 2 рядки,
  фаза знайдена) лишається `AGG_LEGACY_COPY_COUNT_DIFF`;
- явний `-GroupBy`: якщо потрібної фази немає в еталоні, harness НЕ підставляє «усі рядки NAE» - група без легасі
  (лише `ECR_NON_RUNNING`, якщо є результат на не-Running рядку; інакше пропуск);
- `$seen` ставиться ДО будь-якого `continue` на ключі легасі: вихід ECR того ж ключа не стає «хвостом» DUP як `ECR_ONLY`;
- селектор гілки `ECW_C12_01`: `Land_Streams = 'Fuel gas'` -> `type2`, інакше `type1` (ECW_C12_01.cs:140-153).

**Область дії.** LEGACY_ROW_SUM - не лише C12_01: правило діє для ВСІХ методологій у режимі `-AggregateBy NaePhase`.
Група = ключ (efid, NAE, фаза) з `Rows.Count > 1` (умова групування - лише кількість рядків ключа), `oldV` = сума ВСІХ копій
легасі цього ключа. Наслідки для запуску з `-AggregateBy NaePhase` на будь-якій методології:

- порівняння групи йде сумою копій, а не `latest`: комірки, що раніше були `MATCH`/`MISMATCH` на `latest`, стають
  `AGG_MATCH`/`AGG_MISMATCH*` (старі підсумки не порівнювати напряму без -AggregateBy);
- нові класи `AGG_*` у `summary.json` і `cells.tsv` (префікс додається до класу групи, лічильник `aggregateGroups`);
- кількість копій легасі != кількості Running-рядків групи - `AGG_LEGACY_COPY_COUNT_DIFF` (група `other`);
- те саме, але Running-рядків у групі немає (`expCopies = 0`) і власної фази в еталоні немає - `AGG_LEGACY_STATUS_SKIP`
  (`explainedSkip`); якщо точна фаза в еталоні Є - лишається `AGG_LEGACY_COPY_COUNT_DIFF`;
- `LEGACY_DUP_CONFLICT` (без префікса) лишається лише для негрупованих ключів;
- негрупований рядок (одна копія, `Rows.Count = 1`) поводиться як і раніше.

## Довідник повітряних речовин (LP-07, форма B константи)

`Import-LandAirSubstances.ps1` завантажує LAND_AIR_SUBSTANCE з **локальної копії** прода (`AF_PermitConstant`,
лише `SELECT … WITH (NOLOCK)`; значень у git немає) у стенд через REST: записи `E<код>` з полем SUBSTANCE_CODE
(3-4 цифри, без провідного нуля); повтор - 0 змін. Параметри: `-SourceDatabase`/`-ConfirmSource` (локальна копія),
`-ConfirmStand`; `-AttachMethodologyId/-AttachVersionId/-AttachCodes` додає речовини до складу версії-чернетки
(`PUT /api/v1/methodologies/{id}/versions/{vid}/substances`). Спершу `-DryRun`.

Етап `Build-LandTemplate.ps1 -Stage LandParity` (лише явно, в `All` не входить) для імпортованих C11/C12-чернеток:
задає правило категорії з `af-land-category-rules.json`, склад речовин версії з суфіксів `_(\d{3,4})$` категорій її
констант (записи `E<код>` довідника LAND_AIR_SUBSTANCE) і додає в тест-кейс `PARITY_1` аргументи, які читає правило
(`@Land_NAE`, `@Land_TypeFuelOrStream`, `@Land_Streams`, `@Land_InvNumEqp`, `@Land_TypeStoredMaterial`); наявні
аргументи, очікуване й допуск не змінюються. Чиста логіка — `LandParityRuleArgs.Lib.ps1` (тест у Architecture).

### Методології на ECR Script (integ-ms-builders-script, P-1124-1)

✎ 13.12 (людина, варіант A): `-Stage Methodologies` заводить методології **одразу на ECR Script** — пакетом
`ecr-methodology-package` v2 (`POST /api/v1/methodologies/package/import`, план → `planHash` → запис), далі прив'язки й
публікація другою особою, як і раніше. Формульних дій (`methodologies/import`, `formulas`, `outputs`, `rules`,
`category-rule`, `constants`) і ключа `Calculations:FormulaEngineAuthoring:Enabled` збирач не потребує.

- Тексти — `docs/delivery/reference-data/land-template/script/*.ecrs` + маніфест `parity-verified.json` (SHA-256 кожного
  тексту, рівень, режими, `publish`). 9 методологій (C05_01..05, C06_01, C07_07, C07_08, C07_21) — вивід наявного
  конвертера для формульних версій старого шляху (AF-пакет + правила рядків, правило категорії, виходи й текстові формули
  етапу): `Ecr.MethodologyScriptMigration convert`, тобто рівно фаза вікна «формули → Script». ECW_C07_07_01 (T5_08, HCL) і
  ECW_C07_16 (T5_22) — чинні Script-тексти live (V4 / V3), Id записів 55/56 замінено на `entry(...)`.
- ⚠ Тексти 9 методологій — **V1 старого шляху збирача**, а не поточні live V3..V6 (оптимізовані тексти D-571, інші
  константи/гілки після правок у вікнах). Свіжий стенд рахує як V1 — свідомо; розбіжність зі стендом-копією live — не дефект.
- ⚠ C05_03 `EF_tons_*` — одиниця `t_per_h`, не `one`, як на live V3: на свіжому стенді колонка `Land_RunningHoursMonthly`
  має одиницю `h`, і `h × one ≠ t` дає `script.unitMismatch` ×4 — публікацію відхилено (перевірено на чернетковому стенді
  13.12). Live публікує `one` лише тому, що в його T3_00 базова колонка без відомої одиниці. Справжня одиниця EF (г/хв)
  у каталозі одиниць відсутня — відкрите питання; числа однакові (паритет і M01..M12 — 0 розбіжностей із `t_per_h`).
- Паритет: `tools/land/Test-LandScriptParity.ps1` на чернетковій копії live (відновлений бекап; скрипт відмовляє на
  ECR/EcrLandUi/FLERT/EcrLegacyProd): для 9 — старий рушій формул V1 проти тексту (`parity-cases`: еталони W15z + синтетика
  з покриттям кожного правила й умови; правило категорії C07_07 — як клав старий збирач), для C07_07_01/C07_16 — live-текст
  проти тексту (`optimize-parity --candidate`: реальні рядки × 12 місяців, еталони, 1000 згенерованих). Звіт (лише
  лічильники й покриття) — `script/parity-report.json`; 0 розбіжностей, мутація числа в тексті дає розбіжності. Текст із
  SHA, відмінним від маніфесту, збирач відхиляє (`LandScriptPackage.Lib.ps1`); сторожі CI — `BuilderScriptManifestTests`
  (Architecture), `Land-ScriptPackage.Tests.ps1`.
- Змінити методологію = нова Script-версія в редакторі; новий текст у цій теці — лише з новим звітом `Test-LandScriptParity.ps1`.
- `-AfPackage` прибрано (замість нього `-ScriptDir`). Етапи, що правлять ФОРМУЛЬНІ чернетки (`LandParity`, `CompositionMass`,
  `MassFraction`, `SubstanceApplicability`, `ParityBranch`, `OptionalArguments`, `ArgumentSuffix`, `LookupCompare`, `NaeType`,
  `BranchGate`, `LegacyRules`), лише явні (в `All` не входять) і на Script-версіях збирача роботи не мають; їх разом із
  формульним API прибирає картка `integ-ms-formulas-api-retire`. Розділи нижче про ці етапи - історія.

### Порядок етапів: LandParity ДО Methodologies

`-Stage Methodologies` створює прив'язки колонок результатів C08/C09/C11/C12 (LP-08; до чернеток - вимкнені), а серверна
перевірка правила категорії (R16-4) звіряє `@`-аргументи з колонками таблиць УСІХ прив'язок методології, вимкнених
теж. Тому після `Methodologies` кожен `PUT .../category-rule` дає `422 ECR-CALC-0422 categoryRuleUnknownArgument`
(колонки названі `TypeOfFuel`, `IDCodeNAEProject`, а правило читає `@Land_*`). Порядок для стенда:

1. імпорт C11/C12 (`tools/Ecr.MethodologyImport`);
2. `-Stage LandParity` - правила, склад речовин, аргументи PARITY_1;
3. `-Stage Methodologies` (повторно) - створює прив'язки.

У одному запуску (`-Stage LandParity,Methodologies`) скрипт сам виконує LandParity першим. Етап друкує підказку,
якщо побачив `categoryRuleUnknownArgument`: прив'язки вже створено, API їх не видаляє - беріть стенд, де LandParity
виконано до повторного Methodologies. Симуляція PARITY_1 шле `periodKey` числом (`{year}06`), як `SimulateMethodologyRequest`.
Попередження для наступних етапів: правило з `@Land_*`, не знайденими в колонках прив'язаної таблиці, так само не
пройде публікацію (`PublishMethodologyHandler`, той самий код) - узгодження імен аргументів і колонок потрібне до
активації C11/C12.

### Після publish прив'язки вимкнені, поки повторно не запущено `-Stage Methodologies`

Прив'язки колонок результатів методологій C08/C09/C11/C12 лишаються ВИМКНЕНИМИ після публікації версії методології
(`publish`), доки не запущено `-Stage Methodologies` ще раз. Порядок для стенда з уже імпортованими C11/C12:

1. `publish` версій методологій (імпорт C11/C12 лишає чернетки);
2. `-Stage Methodologies` (повторно) - активує прив'язки опублікованих версій;
3. `-Stage CompositionMass` - за потреби (мапа складу газу, LP-10).

Без кроку 2 колонки результатів порожні, хоча версії опубліковано (перевірено на клоні 1.0.9.0, звіт верифікації 13.10).

### Порядок етапів стенда після оновлення шаблону (RC32/RC33): повний цикл

Порядок етапів одного прогону (кожен - лише явно або в складі `All`, як зазначено вище):

1. `Template` БЕЗ `-PruneStaleTables` - нова чернетка шаблону з моделі;
2. `Registries`, далі імпорти довідників (`Import-LandAirSubstances.ps1`, `Import-LandHse400Substance.ps1`,
   `Import-LandHse400Composition.ps1`, довідник NAE-груп);
3. `LandParity,Methodologies` (LandParity ДО Methodologies - див. вище);
4. `SubstanceApplicability`, `CompositionMass`, `MassFraction` (останній також входить у `CompositionMass`);
5. `ParityBranch` - лише C12_02 (див. нижче).

#### Обліковий запис збірки на живому стенді (B98)

Усі етапи, крім `Accounts` і `YearMonths`, входять під `-BuildUser` (типово `land-owner`) з паролем із `-AccountsFile`.
Записи створює і файл пише ЛИШЕ етап `Accounts` (і лише `land-owner`, `land-reviewer`, ...), тож прогін `-Stage Template`
(чи будь-який набір без `Accounts`) на живому стенді потребує НАЯВНОГО постійного облікового запису з правами на
шаблони/довідники/методології: `-BuildUser <ім'я> -AccountsFile <файл поза репозиторієм>`, рядок файла -
`<ім'я><TAB><пароль>[<TAB><роль>]`. Без такого рядка скрипт відмовляє одразу, до розбору моделі й до мережі, з іменами
обох параметрів (у `-DryRun` - рядок `DryRun: WARN`); паролів не друкує і записів для цього не створює.
Перевірка - `Get-BuildUserCredentialGap` (Pester: `tools/tests/Land-BuildUser.Tests.ps1`).

⚠ **`-PruneStaleTables` - не на першій чернетці після публікації.** Прибирання застарілих таблиць ДО перенесення версії
документів блокує перенос (`dataLoss`). Правильний порядок (знахідка F1 RC32):

1. `Template` БЕЗ `-PruneStaleTables`;
2. `publish` версії;
3. `migrate-version` документів з `tableRenames` (T9a_03/06/07 -> T9a_17a/21a/21b);
4. `-PruneStaleTables` - лише на НАСТУПНІЙ чернетці, коли документи вже на новій версії.

⚠ **Не логінтеся тим самим акаунтом паралельно під час `Verify-LandTemplate.ps1`** (знахідка F2 RC32): новий вхід
обриває сесію, яку тримає Verify, і запити після цього дають 401. `Verify` запускайте без повторів (повтор обриває сесію
ще раз) і не відкривайте під цим акаунтом UI/інші скрипти, доки він іде.

#### ParityBranch: вибір type1/type2 у C12_02

Старий код `ECW_C12_02` для кожного компонента (301/304/330/337) рахує ЛИШЕ `type1`, якщо `Land_Measure_Component_<код>`
має значення, інакше лише `type2`; код 415 - завжди `type2`. В ECR обидві гілки - виходи (`ECW_EC_tons|gsec_<код>_type1/_type2`),
тож за наявного значення вийшли б обидві. `-Stage ParityBranch` (лише явно, в `All` не входить, лише чернетки, не публікує)
обгортає формули `type2` компонентів 301/304/330/337:
`if(@Land_Measure_Component_<код> = NULL, <вираз type2>, NULL)` і додає аргумент до списку формули. `type1` і код 415
не змінюються; повтор - 0 змін. Усі елементи `Land_Measure_Component_*` у списку аргументів цих формул `type2` позначаються
маркером необов'язковості `?` (D-397; чужі елементи цілі; уже обгорнута чернетка без `?` лише отримує маркер): міст GTU
(MAX по порожній множині) не зберігає комірку, коли рядка-джерела з компонентом немає, і без `?` аргумент не збирається
(`#ARG`) - `type2` не рахувався б, хоча старий код його рахує. З `?` відсутня комірка = null, `null = NULL` - TRUE.
Маркер у рушії діє на всю версію (union): `type1`-формули того ж компонента за порожнього компонента дадуть null (`#NULL`
у трасі) замість `#ARG` - числа однаково немає. Запускати ПІСЛЯ `Methodologies` (створює формули) і ПЕРЕД `publish`. Чиста логіка -
`LandParityBranch.Lib.ps1` (тест `LandParityBranchTests`). Вихід без числа не пишеться, у трасі лишається `#NULL` для
неактивної гілки. Рушій, контракт і міграція не змінюються.

Код 415 (той самий етап): у старому коді `Land_Measure_Component_415` не передається, тож для 415 завжди `type2`, а
`ECW_EC_(tons|gsec)_415_type1` ніколи не пишеться. В AF-пакеті цей `type1` існує з виразом, ідентичним `type2`, тому в ECR
вийшли б обидва з однаковим числом. Етап ставить у `ECW_EC_(tons|gsec)_415_type1` вираз `NULL` (вихід без числа не
пишеться; список аргументів, прив'язка виходу і `415_type2` не змінюються; повтор - 0 змін; у лозі окремий рядок
`type1 без числа`). Функції `Get-LandParityBranchNullType1Component`, `Convert-LandParityBranchNullFormula`.

#### OptionalArguments: необов'язкові аргументи C11_03 / C11_10 / C11_11_03 / C11_16 (D-397)

Клас O з D-8: старий код НЕ передає аргумент для частини таблиць методології (атрибута AF-таблиці немає, `requiredFields`
його не містить) - ключа немає, формула лишається нерозв'язаною, результат не пишеться. Без колонки з таким кодом
`ECR-CALC-0438` не пускає публікацію. **NULL-міст (Formula-колонка з виразом `NULL`) не будується:** за
`LAND-D8-Q1-NULL-BRIDGE` він дав би `#ARG`, а не null. Натомість `-Stage OptionalArguments` (лише явно, в `All` не входить,
лише чернетки, не публікує; запускати ОСТАННІМ - після `Methodologies`, `CompositionMass`, `ParityBranch`) ставить у
`;`-списку аргументів формул методологій з моделі (`argumentBridges.optionalArguments`) маркер `?` на елементі:
`@Land_Measure_OperatingTime?`. Маркер знімає вимогу колонки (0438) для всієї версії, а відсутня комірка в рантаймі стає
null (як порожня). Перелік (11 пар методологія/таблиця): C11_03 - `Land_Measure_RunningHours` (T9_05, T9_14; Q-D8-2, дефолт «паритет зі старим кодом»: rename OperatingTime -> RunningHours старий код робить лише на 9a_17/9_06/9_09/9_13, тож на T9_05/T9_14 аргумент = null без нової версії шаблону); C11_10 - `Land_Measure_OperatingTime` (T9_02, T9_11, T9a_24, T9a_26),
`Land_Measure_SubstanceConsumption` (T9_07 - після K1, T9a_27, T9a_28); C11_11_03 - `Land_Measure_MaterialResidence` (T9_06); C11_16 -
`Land_Measure_FlowRateSulfur` (T9a_23). Клас K (конфлікт джерел) НЕ входить. Попередження публікації `publish.warning.optionalArgumentNoColumn` називає позначений
аргумент, якого немає в жодній прив'язаній таблиці (описка). Чиста логіка - `LandOptionalArguments.Lib.ps1` (тест
`LandOptionalArgumentsTests`); перелік веде `af_attr_bridges.py` (`OPTIONAL_ARGUMENTS`), повтор - 0 змін.
⚠ Маркер per-версія: на таблицях, де колонка є (напр. T9_07, T9a_27 для OperatingTime), відсутня комірка стає null
замість `#ARG`; перевірка паритету на стенді після «відбою» - PARITY_1 і `Compare-LandParityFull`.

#### ArgumentSuffix: суфіксовані аргументи C11_01 / C11_02 / C11_11_02 (K1)

Клас K з D-8: на T9a_17, T9a_27 і T9_07 методології однієї таблиці беруть один аргумент з РІЗНИХ атрибутів AF (старий
код перейменовує ключ у власному словнику), а колонка з кодом аргументу не може бути двома джерелами. K1: методологія-
«меншість» читає власну колонку-міст `<аргумент>__<код методології>` (`Land_Measure_OperatingTime__ECW_C11_01`,
`..._ECW_C11_02`, `Land_Measure_SubstanceConsumption__ECW_C11_11_02`), решта - незмінне ім'я. Model-gen (`af_attr_bridges.py`,
`ARGUMENT_SUFFIXES`, розділ моделі `argumentBridges.argumentSuffixes`) додає 16 Formula-колонок (14 суфіксованих по одній у
кожній таблиці методології + звичайні `Land_Measure_OperatingTime` на T9a_17/T9a_27); нічого не видаляє й не змінює.
`-Stage ArgumentSuffix` (лише явно, в `All` не входить, лише чернетки, не публікує; запускати ПІСЛЯ `Methodologies`,
`CompositionMass`, `SubstanceApplicability`, `ParityBranch` і ПЕРЕД `OptionalArguments`) підміняє `@<аргумент>` у виразах і
елемент у списках аргументів (кінцевий `?` і чужі елементи зберігаються) і додає суфіксований аргумент у PARITY_1 з тим
самим значенням; повтор - 0 змін. Чиста логіка - `LandArgumentSuffix.Lib.ps1`; тести `LandArgumentSuffixStageTests`,
`LandArgumentSuffixModelTests`. ⚠ Нові колонки існують лише в НОВІЙ версії шаблону (клон -> `-Stage Template` -> migrate),
а 0438 перевіряє прив'язки методології на всіх версіях шаблону: перед видачею перевірте (read-only), чи є прив'язки на
старих версіях (рішення K-eng-lite залежить від цього).

#### LookupCompare: порівняння Lookup-аргументу з текстом довідника (LAND-5094, діагноз A)

`-Stage LookupCompare` (лише явно, в `All` не входить, лише чернетки, не публікує, повтор - 0 змін; реалізація - lane
`lane/integ-land-lookup-compare`, `LandLookupCompare.Lib.ps1`). Навіщо: колонка-Lookup і колонка-міст Formula над Lookup
(`Land_Measure_ReleaseColdVent`, T10_01/T11_01) віддають у формулу НОМЕР запису довідника (189/190), тож
`@X = 'No - Нет'` ніколи не істинне (C12_03: 1 248 клітинок MISMATCH_LEGACY_ZERO). Етап переписує порівняння на
`REGFIELD(@X, 'NAME') = 'No - Нет'` (також `'lit' = @X`, `<>`, `!=`, `in(@X, 'lit', ...)`), лише коли літерал - ім'я запису
довідника цього аргументу (перелік - з колонок Lookup/Formula-над-Lookup моделі, REGFIELD-мости не чіпаються); маркер `?`
зберігається; у PARITY_1 аргументу виставляється числове `value` (id запису). Параметри: `-OnlyMethodology <коди>`.

#### NaeType: вибір type1/type2/type3 за NAE у C11_10 (D-423)

`-Stage NaeType` (лише явно, в `All` не входить, лише чернетки, не публікує, повтор - 0 змін; `LandNaeType.Lib.ps1`).
Старий код рахує лише тип, обраний за NAE (`ECW_C11_10.cs:180-184`, `:305-311`, `:328`); в ECR усі типи - виходи. Етап
обгортає вираз кожного типу `if(in(@Land_NAE, '<NAE типу>', ...), <вираз>, NULL)` і додає `@Land_NAE` у список аргументів.
Перелічені NAE з хвостом - лише `0647..0652` з ` (001-002)`; відрізання будь-якого хвоста після `(` (як `:133-141`) НЕ
відтворено (словник виразу не має рядкових функцій) - звірка на стенді. Параметри: `-OnlyMethodology <коди>`.

D-435 (`ECW_C11_13`): той самий етап обгортає виходи за КОДОМ формули (`Get-LandNaeOutputGroups`: EC[k] перетин
catTons[type]; `gsec_<k>` без суфікса type; порожній перелік - вираз `NULL`: `tons_333_type1`, `tons_2754_type1`,
`tons_2735_type2`); нормалізація NAE - лише Trim + без пробілів, хвіст `(003)` не відрізається, в `in()` обидва написання.
Чернетка V2 і публікація - окремо (етап лише готує вираз; `-OnlyMethodology ECW_C11_13`).

#### BranchGate: одна гілка `_typeN` і склад речовин (AN-171/AN-172)

`-Stage BranchGate` (лише явно, в `All` не входить, лише чернетки, не публікує, повтор - 0 змін; `LandBranchGate.Lib.ps1`).
Легасі пише ОДНУ гілку на (рядок, речовину, tons|gsec); в ECR кожна гілка - вихід, тож без вибору гілки маємо подвійний
облік (doc 96, A17: `tons_type1` + `tons_type3`) або невдалі кроки (A40). Етап обгортає вираз гілки
`if(<умова>, <вираз>, NULL)`: за NAE (`C11_02`, `C11_11_02`, `C11_11_03` - окремо tons і gsec, `C11_16`), за потоком
(`C12_01`: type2 лише `Land_Streams = 'Fuel gas'`), за речовиною (`C11_11_04`: `in(CURRENT_SUBSTANCE(), …)`); порожня гілка -
вираз `NULL`. NAE в `in()` - як записано і з пробілом перед `(`; значення списку з пробілом (`6583 (002)`) легасі не збігається
ніколи - пропущено. Списки звірено тестом `LandBranchGateTests` з дослівним легасі і з харнесом паритету
(`Get-LandParitySelectedBranch`). Склад речовин методологій без нього (`C11_11_04` 7 кодів, `C11_12_03` 333, `C11_16`,
`C11_17`, `C11_18` 331) - з плоского `polCodeList` легасі.
`C11_01` (AN-165, селектор `streamContains`): легасі вибирає гілку через `string.Contains` (ECW_C11_01.cs:109-117, 183-208),
тому умова складається з функції діалекту `CONTAINS(текст, фрагмент)` (порядкове порівняння з урахуванням регістру;
NULL/порожній текст - FALSE): NAE містить 6646..6657 -> `type2`; інакше за `@Land_TypeFuelOrStream` - останній збіг ланцюжка
маркерів (gas|Gas -> FG, LPG, sludge, caustic, water, 401, 14, 452, Diesel) перемагає, тож умова гілки має вигляд
`(маркери гілки) and not (пізніші маркери інших гілок)`: FG/LPG -> `type1_1`, Diesel/452 -> `type1_2`, решта -> `type1_3`.
До аргументів формули додаються `@Land_NAE` і `@Land_TypeFuelOrStream`. Відмінності від легасі: ворота читають `@Land_NAE` як
є (легасі спершу прибирає пробіли - різниця лише для NAE з пробілом усередині чотирьох цифр); фолбека харнеса на
`Land_TypeFuel` немає (його немає і в легасі). Тест звіряє ворота з харнесом і обчислює згенеровані умови справжнім рушієм.
Порядок вікна: `-Stage BranchGate -BranchGateCreateDrafts -GoldenTestDocumentId <док> -GoldenTestPeriodKey <період>
-OnlyMethodology …` (чернетка V(n+1) з опублікованої версії, якщо чернетки немає; еталонні тести - на наявний документ:
документ 1 видалено 10.11, без цього публікація відмовляє «тест не має періоду»; C11_02 PARITY_1 - потік паливного газу,
інакше ключ `6640_sludge` поза категоріями) → публікація з датою дії «попередня + 1 день»; перевірка -
`Verify-LandTestDocument.ps1` (`several branches per substance`, `results without substance`; `#NULL` невибраної гілки -
колонка `NoValue`, не провал). ⚠ Кожна невибрана гілка лишає крок `#NULL` у трейсі (так само D-423/D-435).

Порядок етапів: `ArgumentSuffix` -> `LookupCompare` -> `NaeType` -> `BranchGate` -> `OptionalArguments` (OptionalArguments лишається
останнім: попередні етапи переписують вирази й списки, `?` ставиться на готовий список).

#### Часові межі DV на нечасових колонках (D-429)

`model-gen/gen_ecr_model.py` (`is_foreign_time_bound`) не створює правило `DV_<колонка>` (`SUM([col]) <= N`, N ∈ 28..31, 672, 696, 720, 744) і знімає `dv` колонки, якщо одиниця не `h` і не `d` (kg/h, Sm3, т, ppm, густина), колонка не прихована і в заголовку немає «days». Рішення людини 14.10: у xlsm межа годин накрила їх суцільним діапазоном. Втрачають правило 121 (13 груп: T9_04 ×24, T5_26 ×12, T6_11 FlowRateOfSulfur ×12, T10_04 FuelConsumption ×1, T9_06/T9a_16 SubstanceConsumption ×24, T9a_19 ×48); OperatingTime, дні і приховані службові `DV_C_*` лишаються. Модель перегенеровується лише `run-model-gen.ps1 -Work <власний каталог>`.

⚠ Правила НЕ відновлюються автоматично при міграції: у новій версії шаблону ці колонки лишаються без DV (правила, що вже є у версії-джерелі, міграція не додає назад). Порядок вікна 2: нова версія шаблону → `migrate-version` → R2 лише для документа 10 (`-DocMap {"LAND-PROD-6":10} -IncludeTables T9_04`; 868 рядків, що блокувались межею 744) → перерахунок 16 документів.

### Стелі динамічних рядків наявних таблиць клону (D-UPG-1)

`-StructureMode Sql` на клоні підтягує `MaxDynamicRows` НАЯВНИХ таблиць чернетки до `maxRows` моделі, але лише
розширенням (стеля нижча за модель піднімається; рівна, вища чи відсутня - не чіпається). Дія ідемпотентна, у лозі:
`таблиць MaxDynamicRows піднято: N` (повторний запуск - 0). `Verify-LandTemplate.ps1` порівнює стелі структури версії з
моделлю й видає рядки `SHEET/TABLE: стеля динамічних рядків було -> має бути` (код виходу 1). Без цього клон лишав
стелі зі старої версії, і завантаження відхиляло рядки `ECR-ROW-0409`. Чиста логіка - `LandTemplateDiff.Lib.ps1`
(`Get-LandMaxRowsPlan`, `Get-LandMaxRowsMismatches`; тест `LandMaxRowsUpdateTests`).

## Склад газу HSE400 для методологій C11/C12 (LP-10)

✎ hse400-direct-ref (30.11): міст більше не читає довідник складу - `DOCVALUE('HSE400', <потік>, '<показник>')` бере документ HSE400
свого проєкту (перехід наявного Land - `tools/hse400-direct-ref/`). Опис довідника нижче - стан до переходу; сам довідник зникає в P4.

Стара система бере склад із `dbo.CalcResult_AirGasCompositions_HSE400` (рядок = місяць, колонка = `{префікс потоку}_{показник}`),
а потік вибирає значення Land-поля типу палива/потоку через словник префіксів. У ECR це два довідники без міграції й
без нових функцій рушія: `LAND_HSE400_STREAM` (текст палива -> префікс) і `LAND_HSE400_COMPOSITION` (нормалізований:
`YEAR, MONTH, STREAM, INDICATOR` -> `VALUE`, складений первинний ключ). Аргумент методології (Density20, Vddg ...) - це
міст-колонка шаблону на `REGFIND`/`REGFIELD` (генерується `model-gen/hse400_bridges.py`).

`Import-LandHse400Composition.ps1` одноразово завантажує значення з **локальної копії** прода (лише `SELECT … WITH (NOLOCK)`;
значень у git немає, у вивід - лише кількості) у стенд через REST (`entries/batch`): показник = канонічний суфікс колонки
(`_20` -> `20`, `_0` -> `0`); HMB: `EMercaptan_mass` береться з `EMercaptanV2_mass`; HMB: `MercaptanSulphurContent` береться з `TotalSulphurContentWithoutH2S` (як `Q_Air_HSE400.cs:127/:217`; власної колонки в прод-таблиці немає, без цього `ECW_C11_08` для HMB дає `#ARG` у `tons_330`/`gsec_330`); запасна: порожній `C6_C10_mass` -> `C6_1_mass`.
`-DiscoverStreams` додає до словника потоків тексти Land-полів, що збігаються з правилом старої системи (підрядок, без
регістру, в обидва боки). Повтор - 0 змін; наявні записи не чіпаються. Параметри як у `Import-LandAirSubstances.ps1`
(`-SourceDatabase`/`-ConfirmSource`, `-ConfirmStand`); спершу `-DryRun`.

⛔ **HSE400 3c (11.11): довідник `LAND_HSE400_COMPOSITION` застарів.** Склад газу вводиться в документ HSE400
(`tools/hse400/Build-Hse400Template.ps1`), а Land читає його звідти за бітом зв'язки `ReadFromDocument = 1`
(`cfg.DocumentSourceBinding`, `HSE400_LAND_COMPOSITION`; ✎ P-0118-31/33: ключ `Calculations:Hse400CompositionFromDocument`
виведено й не читається). Скрипт без `-AllowDeprecatedRegistry` відмовляє одразу, нічого не читаючи; прапорець — лише
для стенда, де біт зв'язки = 0 або зв'язки немає. Довідник лишається для читання (на ньому працюють наявні результати
й стенди з вимкненим читанням із документа).

✎ P4 (прямі посилання): біта зв'язки й самої зв'язки більше немає (міграція P4DropDocumentSourceBinding), склад читає DOCVALUE, а довідник знімається штатним видаленням, тож цей скрипт після P4 не потрібний; тексти про cfg.DocumentSourceBinding вище — історія до P4.

Немає запису за (рік, місяць, потік, показник) -> `REGFIND` дає `#N/A` -> аргумент не обчислено -> рядок без результатів
(стара система: `continue`, мовчки). Це одне правило, а не помилка даних: склад є лише за місяці, які мала стара система.
Не мостяться (див. `argumentBridges.unresolved` моделі): `CompositionMass` - не міст, а підстановка у формулу (нижче); таблиці без атрибута
типу палива/потоку в AF-класі (9a_17a, 9a_19, 9a_21..23). Для 9a, 10_03 і 11_03 колонка-джерело потоку береться з
атрибута AF, який читає старий код (`af_attr_bridges.stream_sources`; мости атрибутів AF - розділ README шаблону
«Мости за атрибутами AF-таблиць»). Сторожі: LandHse400CompositionScriptTests, LandHse400BridgesModelTests (Architecture),
LandHse400CompositionRegistryTests (Infrastructure, реальний SQL).

### C05_05 / T3_00: наявні ручні колонки як мости (P1-2, без нового D-nn)

`ECW_C05_05.cs:73-130` завжди бере `Density`, `FuelLowerHeating`, `MercaptanSulphurContent`, `H2Smass` зі складу HSE400
(рік, місяць, префікс потоку з `Land_TypeFuel`; немає запису - `continue`). На T3_00 ці колонки вже були ручним `Decimal`
(0 клітинок), тому `hse400_bridges.apply()` (працює лише зі списком `unresolved`) моста не створював і всі кроки C05_05
мали `#ARG`. `hse400_bridges.apply_existing_inputs()` (`EXISTING_INPUT_BRIDGES`) перетипує **ті самі** колонки на місці в
`Formula` (`readOnly`, `34/16`) з виразом `composition_expression(REGFIELD([Land_TypeFuel], 'NAME'), <показник>)`;
нових колонок немає, аргументи методології зв'язуються за кодом. У клоні шаблону перетип робить `-Stage Template`
(рядок «колонок переведено в обчислюваний тип», `Decimal/Int -> Formula/Calculated`); значень 0, тож `guardedWithData`
не спрацьовує. Сторож: LandHse400BridgesModelTests (`Чотири_аргументи_C05_05_на_T3_00_…`). ✎ B89 (людина 13.11): рідке
паливо (DIESEL/GASOLINE/KEROSENEJETFUEL - поза `LAND_HSE400_STREAM`) - порожньо без `#N/A`, газ без складу - `#N/A`;
StationaryFuelHse400BridgesTests. ✎ B98(3): порожньо - ЛИШЕ ці три записи (коди -> назви генератором, у виразі
`<назва> = '…' OR …`: діалект шаблонів коду запису не читає), без `IFERROR`; газ, чий запис потоку видалено, і
перейменоване паливо - `#N/A` (видно), а не тиха порожнеча.

### CompositionMass: склад по речовині

`{код}` у `{код}_mass` - числовий код забруднювальної речовини (`SUBSTANCE_CODE` довідника `LAND_AIR_SUBSTANCE`,
`AF_PermitConstant.Substance_Code`), а колонки прода названі ХІМІЧНО (`H2S_mass`, `C1_C5_mass`, `EMercaptan_mass`), тож
стара система зіставляє жорсткою таблицею `PollutionCodeService.GetMassName` (15 кодів; решта -> `Unknown_mass` -> колонки
немає). У ECR це довідник `LAND_HSE400_SUBSTANCE` (ключ `SUBSTANCE_CODE`, поле `INDICATOR`; значень прода немає - це
відповідність «код -> ім'я колонки», береться з моделі). ⚠ REGFIND по `LAND_AIR_SUBSTANCE` за номером речовини не працює:
код запису там `E333` (EcrCode вимагає літери), а SUBSTANCE_CODE = `333`, первинного ключа в описі немає.

У шаблоні колонки-моста бути не може (діалект без `CURRENT_SUBSTANCE()`), тому в формулі ЧЕРНЕТКИ версії методології
(`ECW_C11_01/02/10`, `ECW_C12_01/03`) токен `@CompositionMass` замінюється фрагментом з
`argumentBridges.hse400.compositionMass.methodologies.<ім'я>.fragment`: `Build-LandTemplate.ps1 -Stage CompositionMass`
(лише явно; опубліковані версії не чіпає; повтор - 0 змін). Фрагмент вживає `CURRENT_SUBSTANCE()` і `REGFIND`/`REGFIELD`
(ярус Extension): у версії `NumericMode = Legacy` раніше була ECR-CALC-0433 (✎ D-426: у Legacy дозволені REG*/CURRENT_SUBSTANCE/SUBSTANCE_APPLICABLE; Strict лишається для CONVERT/Ln/ifs/SUBSTANCE і для методологій, чий склад задає Stage CompositionMass), тому етап **переводить чернетку з
фрагментом у `Strict`**, окрім методологій із суфіксним мостом над String OperatingTime (C11_01/C11_02 лишаються Legacy: у Strict текст x число = #VALUE) (`PUT /methodologies/{id}/versions/{vid}/modes`, календарний режим і журнал не чіпає;
`-KeepNumericMode` вимикає). ⚠ `Strict` змінює арифметику версії: `decimal` замість `double` NCalc 1.3.8, ділення на нуль -
`#DIV/0` замість `+∞`, `Round` - AwayFromZero; у формулах C11_01/02/10, C12_01/03 дільники - лише константи `CST.k*`
(змінних знаменників немає), `Pow`/`Sqrt` - лише в C11_02 (константні аргументи), а `if(@X = 0, 0, …)` не залежить від
режиму. Аргумент потоку фрагмента (`@Land_TypeFuelOrStream` у C11_10) має бути колонкою на КОЖНІЙ таблиці методології:
де старий код читає `Land_TypeFuel` (T9_02, T9_07, T9_11, T9a_24..26, T9a_28), модель дає міст до тієї самої колонки
джерела потоку (`hse400_bridges.STREAM_ARGUMENT_ALIASES`). ✎ D-426/D-427 (2026-10-14): `REG*`/`CURRENT_SUBSTANCE()`/`SUBSTANCE_APPLICABLE` тепер ДОЗВОЛЕНІ й у `Legacy`
(код: `DialectCatalog.IsAllowedIn`; `Ln`/`ifs`/`CONVERT`/`SUBSTANCE` - далі лише Strict), у `Legacy`-версії, що читає
довідники, Lookup-аргументи йдуть з `EntryRef`, а NaN/±∞ маскується в 0 на КОЖНІЙ формулі (причина - `MaskedZeroReason`
у трейсі). Тобто паритет з легасі (ділення на 0 -> 0) для C11_10/C11_11_04/C12_01/C12_03 досягається НОВОЮ Legacy-версією
з тими самими формулами (`EffectiveFrom` за вікном стенда; опубліковані Strict-версії незмінні) - це крок вікна стенда,
не код. Інверсію умовчання етапу CompositionMass (`-KeepNumericMode`) робить окрема правка `Build-LandTemplate.ps1`.
Довідник `LAND_HSE400_SUBSTANCE` на стендах, побудованих до цієї зміни, заводить
`Import-LandHse400Substance.ps1` (`-DryRun`, `-ConfirmStand`; прод не читає). Сторожі: LandHse400SubstanceMapTests
(Architecture), CompositionMassBySubstanceTests (Expressions), LandHse400SubstanceRegistryTests (Infrastructure, реальний SQL).


### Застосовність речовини на рядок (LAND_SUBSTANCE_APPLICABILITY)

Склад речовин версії один на ВЕРСІЮ, а старий C# перебирає список кодів ПО РЯДКУ: `pollutionCodeByFuelType[prefix]`
(C11_01/02/10, C12_03; префікс - `PrefixProvider` за текстом палива/потоку), `polCodeList[typeOfStream]` (C12_01),
`pollutionCodeByInvNum[InvNum з Т/А кирилицею -> латиниця]` (C12_04_01), `fuelShort` diesel|oil (C12_04_02) і списки
`NAE -> коди` (C11_11_03, C11_11_05, C11_19; C11_11_02 - NAE -> група `groupNAE` -> коди `EC`, ✎ 2026-10-15, D-433). «Чужа» речовина рядка там просто не рахується, а в ECR давала б зайвий рядок
результату (значення з фолбека `Common`) або `#REF`. Довідник `LAND_SUBSTANCE_APPLICABILITY` переносить цю таблицю в
дані БЕЗ міграції: ключ `(METHODOLOGY, SELECTOR_KIND, SELECTOR_VALUE, SUBSTANCE_CODE)`, регістр значущий;
`SELECTOR_KIND` = `NAE` | `InvNum` | `TypeFuel` | `Stream`; запис `(методологія, '*', '*', '*')` - маркер «методологія має
застосовність» (без нього функція не фільтрує).

- Дані: `land-substance-applicability.json` складає `model-gen/extract_substance_applicability.py` зі словників C#
  (`--source-root <каталог docs/source основного клону>`; `--check` порівнює з файлом, код 1 при розбіжності; прод не
  читається), довідник у моделі - `model-gen/substance_applicability.py` (домен текстів потоку: `LEGACY_TEXTS`, довідники
  шаблону типу палива/потоків і літерали `in(@arg, ...)` правил категорії; InvNum - усі Т/А-варіанти кирилиця/латиниця;
  NAE - канонічне написання й `NNNN (NNN)`). Опис - `substanceApplicability` моделі (`methodologies.<ім'я>.kind`,
  `valueExpression`).
- Рушій: `SUBSTANCE_APPLICABLE(registry, scope, kind, value)` (`docs/build/02b-expressions.md`, «Застосовність речовини до
  рядка»). Правило категорії, що її містить, у циклі речовин обчислюється для кожної речовини; порожній ключ = речовину для
  рядка пропущено (виходів і помилок немає, крок трейсу `SubstanceNotApplicable`).
- Стенд: `Build-LandTemplate.ps1 -Stage Registries` (довідник) і далі `-Stage SubstanceApplicability` (лише явно; обгортає
  правило категорії ЧЕРНЕТКИ: `if(SUBSTANCE_APPLICABLE('LAND_SUBSTANCE_APPLICABILITY','<методологія>','<вид>',<значення>),
  <правило>,'')`; опубліковану версію не чіпає; повтор - 0 змін; `-Stage LandParity` обгортку не скидає). Версія має бути
  вище за Legacy (ECR-CALC-0433; ✎ D-426: у Legacy дозволені REG*/CURRENT_SUBSTANCE/SUBSTANCE_APPLICABLE - перевіряй за актуальним кодом). Сторожі: LandSubstanceApplicabilityTests (Architecture), SubstanceApplicableFunctionTests
  (Expressions), SubstanceApplicabilityModuleTests (Calculations), SubstanceApplicabilitySqlTests (Api, реальний SQL).
- ⚠ Модель перегенеровується ПІСЛЯ lane, що теж міняють `land-template.model.json` (`run-model-gen.ps1` на вершині).
- ⚠ **Release note (прод): імпорт даних з іншим написанням потоку ламає SA мовчки.** Ключ довідника порівнюється
  ординально (`ignoreCase=false`), а старий C# - `ToLower().Contains`. Якщо в прод-даних є написання потоку/палива, якого
  немає в довіднику методології (приклад: `Makat gas - Макатский газ` з малою `g` у ECW_C11_10, 1130 клітинок TypeOfFuel),
  `SUBSTANCE_APPLICABLE` дає FALSE і рядок лишається БЕЗ кроків і викидів - без помилки. Регістр у довіднику НЕ
  нормалізуємо (61+ пар `Makat Gas`/`Makat gas` зіллються й порушать унікальність); новий текст додається в
  `model-gen/substance_applicability.py` (`EXTRA_SELECTOR_TEXTS`, лише де це підтверджує правило методології й дані) з
  перегенерацією моделі. Перевірка (лише читання БД, `SELECT` під NOLOCK):
  `Verify-LandSubstanceApplicability.ps1 -Server localhost -Database EcrLandUi [-Methodology ECW_C11_10]` - друкує
  GAP/INFO з таблицею, колонкою, методологією, написанням, кількістю рядків і кодами, яких бракує (значень викидів немає).
  GAP - лише таблиця з АКТИВНОЮ прив'язкою методології (cfg.CalculationBinding.IsActive=1) і колонка-аргумент методології
  (argument з довідника; для C11_10 ще Land_TypeFuel; для Lookup - поле NAME запису довідника): код виходу 1.
  INFO (таблиця без прив'язки цієї методології або інша колонка) - довідково, код виходу не змінює. -IncludeUnbound -
  стара поведінка (читає ще TypeOfFuel/TypeOfStreams/Streams, будь-яка прогалина = GAP). Підсумок: GAP=n INFO=m.
  Робіть перед імпортом нових прод-даних і після кожної зміни довідника.
- ⚠ **Verify на прод-вибірці (2026-10-15).** Перший запуск проти БД (EcrLandUi, EcrLandAccP): без прив'язки до методологій давав 30 хибних GAP
  (Fuel gas / Export / Makat у колонках TypeOfFuel/TypeOfStreams/Streams інших таблиць). З прив'язкою: GAP=0, INFO=5 (C12_03: Makat у
  Land_TypeFuelOrStream таблиць T9_*, не прив'язаних до C12_03; C12_03 читає Land_TypeFuel T10_01/T11_01 - покриті).
  Додавати текст у EXTRA_SELECTOR_TEXTS лише за GAP.

## Похідні аргументи зі словників C#: групи NAE і Land_MassFraction (LP-10)

Залишок 0438 після мостів за атрибутами AF мав три аргументи, які старий код виводить зі словників у C#. Рушій не
змінено: вистачає REGFIND/REGFIELD/CURRENT_SUBSTANCE() і `if`.

- **`Land_Power`** (`ECW_C11_03`, лише таблиця 9a_17) і **`Category1`** (`ECW_C11_11_02`, 9_01/9_07/9_08/9a_16/9a_17a/9a_19) -
  довідник `LAND_NAE_GROUP` (ключ `NAE_NORMALIZED`, поля `POWER_GROUP` Decimal і `CATEGORY1`). Записи ГЕНЕРУЮТЬСЯ з C#
  (`model-gen/extract_nae_groups.py <docs/source> af-land-nae-groups.json`, далі `run-model-gen.ps1`); прод не читається.
  Міст: `REGFIELD(REGFIND('LAND_NAE_GROUP', [<колонка NAE>]), 'POWER_GROUP' | 'CATEGORY1')`; немає запису -> `#N/A` ->
  рядок без результату (стара: «Error Power value» / «Error category1 - NAE», `continue`). ✎ B88 (людина 13.11): Category1 -
  `REGFIELD(IFERROR(REGFIND(...), NULL), 'CATEGORY1')`, NAE поза групами - порожньо без помилки. Нормалізація NAE: у `C11_11_02`
  пробіли знімаються, у `C11_03` - ні; діалект шаблонів не має заміни тексту, тому для Category1 є обидва написання
  (`0788(001)` і `0788 (001)`), а краї й послідовності пробілів знімає сам REGFIND. Довідник на наявних стендах заводить
  `Import-LandNaeGroup.ps1` (`-DryRun`, `-ConfirmStand`; повтор - 0 змін), на свіжих - `-Stage Registries`.
- **`Land_MassFraction`** (`ECW_C11_11_04`, 9a_19) - аргумент береться з атрибута `Land_MassFraction_0<код>` за поточною
  речовиною проходу. Речовин type1 п'ять (415, 416, 602, 616, 621), тому: п'ять мостів `Land_MassFraction_0<код>` на
  колонки із заголовком «<код>: ...» і фрагмент `if(CURRENT_SUBSTANCE() = '415', @Land_MassFraction_0415, ...)` замість
  `@Land_MassFraction` у формулі ЧЕРНЕТКИ: `Build-LandTemplate.ps1 -Stage MassFraction` (разом із `-Stage CompositionMass`;
  чернетці з Legacy ставиться Strict; опубліковане не чіпає; повтор - 0 змін).

Сторожі: LandNaeGroupBridgesModelTests (Architecture), NaeGroupBridgesTests (Expressions, справжній рушій).

### Масові частки - Decimal: ретайп String -> Decimal у чернетці-клоні (AN-173, шаблон 1.0.16.0)

Колонки масових часток речовин type1 (`SaturatedHydrocarbonsC1C5` 415, `SaturatedHydrocarbonsC6C10` 416, `Benzene` 602,
`Xylene` 616, `Toluene` 621) у T9a_16, T9a_17, T9a_19, T9a_24-T9a_28 (40 колонок, рішення людини Q4) у моделі тепер
Decimal(34,16), а не String: у Strict текст x число = `#VALUE`, і `ECW_C11_11_04` type1 не рахувалась. Мости
`Land_MassFraction_0<код>` T9a_19 - числові Formula 34/16 (рішення Q5). Правило генератора - `nae_group_bridges.py`
(`retype_mass_fraction_sources`, `MASSFRACTION_SOURCE_TABLES`): колонка із заголовком «<код>: ...» (рівно одна на код у
таблиці) ретайпиться ДО створення мостів, тож міст бере тип Decimal (28/12 -> 34/16 фінальним проходом масштабу).

Клон опублікованої версії (1.0.15.0) несе ці колонки як String, а API тип не змінює (`ECR-TMPL-0422`
columnDataTypeImmutable навіть у чернетці). Тому `Fill-StructureSql` (Stage Template) після D-423 ретайпить їх SQL-ом за
планом `Get-LandDecimalRetypePlan` (`LandTemplateDiff.Lib.ps1`): лише модель Decimal (з precision/scale) над String клону,
лише НЕмісячні колонки (місячна - WARN). Рядок стає таким, як у свіжовставленої Decimal-колонки: `DataType=2`,
`Precision`/`Scale` і `UnitId` з моделі, `DisplayFormat=NULL` (далі його пише презентація колонок за
`Resolve-LandDisplayFormat`, `0.000000`). Гарди в самому UPDATE: версія Draft (`Status=0`), колонка ще String
(`DataType=0`) і не місячна - повтор дає 0 змін; у `doc.CellValue` немає значень колонки. Не застосований UPDATE - рядок
`WARN тип колонки: ... String->Decimal не застосовано`; інші розбіжності типів Build не чіпає (їх показує Verify).
Мости клону (Formula/Calculated без Precision/Scale), чиї ВСІ посилання `[Code]` - Decimal-колонки моделі, які в клоні
Decimal або щойно ретайпнуті, отримують Precision/Scale моделі (LP-29 «було без межі» їх сам не розширює); гарди: Draft,
`DataType IN (6,8)`, `Precision IS NULL AND Scale IS NULL`, немає значень у `doc.CellValue`. Міст над джерелом, чий ретайп
не застосовано, не чіпається (WARN).
Публікація чернетки - пізніше (`Apply-ContractHeader` у Stage Template), тобто ретайп завжди до неї.

⚠ Документи старих версій зі ЗНАЧЕННЯМИ в цих колонках migrate-version не переводить як Safe: String -> Decimal для колонки
зі значеннями - `guardedWithData`. Такий документ мігрується лише після очищення цих комірок (або значення переносяться
окремо); порожні колонки мігрують без відмови.

Сторожі: LandDecimalRetypeTests (Architecture: модель, план, Build з підробленим SQL, тексти гардів).

### Розкладка версії - рік із місяцями в колонках (D-474, шаблон 1.0.16.0)

`Stage-Template` ставить розкладку версії на чернетці ДО публікації: `PUT /api/v1/template-versions/{id}/layout`
`{ layout }`, параметр `-Layout`. Клон успадковує розкладку джерела, тому PUT іде завжди; після публікації сервер
відмовляє (`409 ECR-SCHM-0409`).

⚠ Типово `PerMonthCopies` (координатор 11.11, варіант E): 1.0.16.0 виходить із перемикачем місяців, як 1.0.15.0.
Причина: результати Land місячні - не-місячні колонки-формули вибирають місяць через `[Period].Sequence`, методології
беруть `[Period].Year/.Sequence`; річний аркуш без перемикача показав би січневі числа. `YearWithMonthColumns` - лише
явним `-Layout` і лише після рішення людини щодо обчислених комірок (`docs/build/D474-year-layout-calculated-cells.md`
у lane `integ-year-layout-fixes`).

- Передумова - сервер із D-474 (lane `integ-template-layout`): на старішому PUT дає 404/405, і збірка зупиняється з
  назвою причини, версія не публікується.
- Сторож `Get-LandPerPeriodTables` (`LandTemplateDiff.Lib.ps1`): річна розкладка відхиляється, якщо в моделі є таблиця не
  `MonthsInColumns` і не `Static`. Зараз таких немає: 81 таблиця `MonthsInColumns`, 2 `Static` (T8_00, T8_01).
- Приймання після migrate-version документа на версію з `YearWithMonthColumns`: на сторінці документа немає перемикача місяців; місячні
  значення видно в колонках січень-грудень одного аркуша.

Сторожі: LandYearLayoutTests (Architecture: модель, сторож таблиць, порядок «розкладка до публікації»).

### Обов'язкові входи методологій (`-Stage RequiredInputs`, шаблон 1.0.16.0)

Рішення людини 10.11 (Land_TypeEquipment, Land_RotationRef, Land_DescriptionEquipment, Land_TypeFuel для C05_01..05) і
координатора 11.11 (вивести обов'язкові входи для ВСІХ методологій Land). Перелік - `LandRequiredInputs.Lib.ps1`:
методологія -> таблиця -> колонки, з видом `Input` (аргумент розрахунку), `RuleKey` (ключ правила вибору методології;
перевіряє сервер до зіставлення правил - lane `integ-required-rulekeys`) і `Human` (названо людиною).

`-Stage RequiredInputs` (лише явно, в `All` не входить; запускати ПІСЛЯ публікації шаблону - ідентифікатори колонок
беруться з поточної версії):

- реєструє `PUT /api/v1/methodologies/{id}/versions/{vid}/required-inputs/{columnDefId}` з рівнем
  `-RequiredInputSeverity` (`Warn` типово; `Block` - після репетиції на scratch, рішення координатора RI3);
- пише лише в ЧЕРНЕТКУ з назвою `V<n>`. Немає такої - без `-RequiredInputsCreateDrafts` лише друкує, що лишилось; з
  прапором створює `V(n+1)` від останньої опублікованої (вимоги копіюються). Чужі чернетки (напр. «test») не чіпає;
- порівнює за шляхом `ТАБЛИЦЯ/КОЛОНКА`, а не за ідентифікатором: вимога, зареєстрована на колонку попередньої версії
  шаблону, після оновлення шаблону реєструється заново на нову колонку; повтор - 0 змін;
- не публікує: publish версій методологій - крок вікна (право рецензента, `effectiveFrom`);
- з `-GoldenTestDocumentId <док> -GoldenTestPeriodKey <період>` переводить golden-тести чернетки `V<n>` на наявний
  документ/період (та сама функція `Set-LandDraftGoldenTests`, що й у BranchGate) - і на вже створеній чернетці, коли
  змін вимог немає. Без цього публікація чернеток з тестами V1 зі спеки відмовляє: `ECR-CALC-0422` «Golden test
  GOLD_P1 has no period» (W15r 12.11). Повтор - 0 змін.

Відомі прогалини (чесно): місячні входи `*_M01..M12` вимогою не є (gate перевіряє рядок, а не місяць); входи з інших
рядків/таблиць (ГТУ C12_02, склад газу HSE400) - не є; методологія без правила вибору не вимагає нічого, поки рядок її
не обрав. Масові частки T9a_19 для C11_11_04 і колонки набору BranchGate узгоджуються з «Аналізом».

Сторожі: LandRequiredInputsTests (Architecture: кожна колонка є в моделі, чотири колонки людини, чужа чернетка, номер
нової чернетки, повтор/зміна рівня, етап не публікує).


## Формат відображення Decimal-колонок (LP-21)

Рішення людини 12.10: «Decimal 16 зберігаємо до 16 знаків, показуємо за `DisplayFormat` колонки». Модель
(`land-template.model.json`) несе `displayFormat` лише там, де xlsm має числовий формат домінантного стилю даних
колонки (ширше за 80 % рядків; порожні колонки й «General» формату не мають): 595 із 2304 Decimal-колонок.
Решта (1709: 1255 без заповнених рядків, з них 49 доданих ECR-колонок-аргументів без стовпця Excel; 454 із
рядками, але «General» або без домінантного стилю) отримує формат із правила `Resolve-LandDisplayFormat` (`LandTemplateDiff.Lib.ps1`), без зміни моделі:

| Колонка | `DisplayFormat` |
|---|---|
| має `displayFormat` у моделі (Excel) | він сам, без змін |
| Decimal без формату Excel, Scale ≥ 1 | `0.` + `0` × min(Scale, 6); для Scale 16 це `0.000000` |
| Decimal без формату Excel, Scale = 0 | `0` |
| не Decimal, Scale не задано | не виводиться |

`0.000000` - найчастіший формат самого Excel-шаблону (458 із 595; у 14 таблицях, де є і колонки з форматом, і без
нього, він домінує у 13). Виводити формат за «сусідніми» колонками таблиці не стали: 1286 без форматів стоять у
таблицях, де жодна Decimal-колонка форматів не має, а сусід-викид (`0.0`, `0.00`) переніс би чужий формат.
Build (`Stage Template`, презентація колонок) записує результат правила в `cfg.ColumnDef.DisplayFormat`
(ідемпотентно, `ISNULL`/порівняння), Verify-LandTemplate звіряє його з версією («презентація колонок»).
Тест: `LandDisplayFormatRuleTests` (Ecr.Architecture.Tests).

## Перенос значень застарілих таблиць 9a (D-1): `Move-LandStaleTableValues.ps1`

Після публікації нової версії шаблону БЕЗ `-PruneStaleTables` і `migrate-version` (режим Safe, без мапи колонок)
таблиці `T9a_03 / T9a_06 / T9a_07` лишаються в документах разом зі значеннями. Скрипт переносить ці значення в
`T9a_17a / T9a_21a / T9a_21b` окремим кроком ПІСЛЯ міграції (мапа таблиць — `rename-maps/land-9a-missing-tables.json`).

```powershell
$pw = Read-Host 'Пароль ECR' -AsSecureString
# 1. План (за замовчуванням лише читає; значення не друкуються, лише лічильники й коди):
.\Move-LandStaleTableValues.ps1 -ApiBase http://localhost:5094 -User admin -Password $pw -DocumentId 2 -PeriodKey 202606
# усі документи проєкту, усі 12 місяців року:
.\Move-LandStaleTableValues.ps1 -ApiBase http://localhost:5094 -User admin -Password $pw -ProjectId 1 -Year 2026
# 2. Запис (після Reopen аркушів людиною/координатором):
.\Move-LandStaleTableValues.ps1 -ApiBase http://localhost:5094 -User admin -Password $pw -DocumentId 2 -PeriodKey 202606 -Execute -ConfirmStand localhost:5094
```

- **Відповідність.** Таблиця - за мапою (на тому самому аркуші); рядок - за `rowKey` (він зберігається, як у
  `migrate-version`); колонка - за кодом колонки (запис мапи може мати `columns[{fromColumnCode,toColumnCode}]`).
- **Що рахується окремо й НЕ пишеться:** колонки немає в новій таблиці (код колонки друкується), колонка нової
  таблиці лише для читання (обчислювана), рядка немає в таблиці без динамічних рядків, таблиці-приймача немає.
- **Конфлікт** (у цільовій комірці вже інше значення) - пропуск і лічильник; перезапис лише з `-OverwriteConflicts`.
- **Ідемпотентність:** значення, що вже збігається, - «однакове»; повторний запуск після успіху пише 0 рядків.
- **Джерело** не змінюється; стирання перенесених/однакових значень у старій таблиці - лише з `-ClearSource`.
- **Reopen.** Аркуш у стані Submitted/Approved для запису треба відкрити (`POST /documents/{id}/reopen`). Скрипт
  Reopen НЕ виконує (це рішення людини/координатора). Якщо є що писати, а аркуш не відкритий, `-Execute` зупиняється
  ДО будь-якого запису: «потрібен Reopen аркуша X/період Y». У плані такі аркуші позначено рядками з «!».
- **Безпека:** лише локальний стенд (як решта скриптів: `Assert-LocalBaseUrl`); запис - лише з `-Execute` і
  `-ConfirmStand`; пейсинг не частіше 1 виклику на 2.2 с (`-PaceSeconds`), `Retry-After` поважається; значення
  комірок у вивід не потрапляють. PATCH іде від імені користувача входу з `origin = UserEdit`, тож права на
  комірки й вікно доступу діють як для людини (відхилені рядки рахуються в «відхилено», код виходу 1).
- Тест: `LandStaleValuesTests` (Ecr.Architecture.Tests; функції бібліотеки `LandStaleValues.Lib.ps1` виконує справжній
  PowerShell з підробленим Api).

## Вікно паритету: точкові інструменти (2026-10-13)

Раніше це були скрипти поза репозиторієм із шляхами, портом і базою репетицій. Тепер вони тут, без значень прода,
без секретів; тест — `LandWindowToolsTests` (Ecr.Architecture.Tests).

Спільні правила: `-BaseUrl` і `-ConfirmStand` **обов'язкові без дефолтів**; за замовчуванням (і з `-DryRun`) інструмент
нічого не пише; запис — лише `-Execute` разом з явним `-SqlConnection` (локальний сервер, база `EcrLand*`; потрібен для
назви бази в підтвердженні) і `-ConfirmStand <адреса>/<база>`; лише локальний API; облікові дані — `-User`/`-Password`
або `ECR_USER`/`ECR_PASSWORD`; `EcrApi.ps1` підключається через каталог скрипта.

| Інструмент | Що робить |
|---|---|
| `Load-LandInputCells.ps1 -Kind TypeFuel\|Gtu -SourcePath <каталог JSON> -DocMap '{"<ім'я>":<id>}'` | `Land_TypeFuel` і `ReleaseOnColdVentYesNo_M<мм>` (T10_01/03/04, T11_01) або GTU-входи (T10_03/T11_03) із JSON повного набору в документи. Документ береться з `-DocMap` (ім'я → id), не за назвою на стенді. JSON з прод-даними лишається поза git (`-SourcePath` — локальний шлях). |
| `Invoke-LandRecalc.ps1 -DocMap … -PeriodKey 202601,202602` | послідовний перерахунок документів із очікуванням задач; 429 чекає `Retry-After`. |
| `New-LandMethodologyDraft.ps1 -Methodology ECW_C12_03 -VersionNumber V2` | чернетка як клон останньої опублікованої (етапи Build працюють лише по чернетках); повтор — 0 змін. |

`Load-LandInputCells.ps1` перед записом робить **передперегляд** (потрібен `-User`): для кожного документа/періоду/таблиці
читає колонки й рядки та друкує `NO_DOC`, `NO_TABLE`, `ROW_MISSING`, лічильник комірок, пропущених через відсутню колонку
(`skipped-missing-column cells`), `lookupMiss` і **перелік відсутніх колонок** `таблиця/колонка` (без значень) — його
звіряють з мостами моделі. Код виходу 1 за будь-якого з них; `-Execute` у цьому разі зупиняється до першого PATCH.
Відсутні колонки пропускає лише явний `-AllowMissingColumns` (пишуться комірки наявних колонок, решта лишається в звіті).
Перелік GTU-колонок береться **по-таблично з моделі** (`T10_03`: Month + GTU1..GTU4 = 21; `T11_03`: Month + GTU1..GTU5 = 26),
а не зашитим списком. GTU-колонка файла, якої в моделі таблиці немає (GTU5 на T10_03), лічиться окремо як
`WARN source-without-target-column` (таблиця/колонка=кількість, без значень), не вантажиться й код виходу не змінює.
Колонка, яка є в моделі, але відсутня на стенді, як і раніше дає код 1. Ім'я документа з `GET /api/v1/documents/{id}`
(`nameL10n.values.en`) звіряється з ключем `-DocMap`: розбіжність — `NAME_MISMATCH`, код 1 (обхід — `-AllowNameMismatch`).
Так само в `Invoke-LandRecalc.ps1`. `Build-LandTemplate.ps1`: `-AccountsFile` без дефолту; без параметра береться
`<корінь репозиторію>\.sync-local\land-accounts.local.txt`.
Без `-User` друкується лише план за файлами (мережі немає), перевірки стенда не виконуються.

### Склад речовин для форми A

Форма B: категорії констант `{ключ}_{код речовини}` - склад версії виводиться з суфіксів `_(\d{3,4})$`. Форма A: старий
код шукає константу за категорією-ключем **без коду** (`ECW_C11_10`: 23 категорії `0220…0970`; `ECW_C11_11_05`: NAE), а
коди речовин ітерує зі своїх словників; суфіксів немає - склад з категорій порожній, `CURRENT_SUBSTANCE()` у формулах
дає `#REF`, результатів 0. `-Stage LandParity` тепер: (1) правило з `substancesFromApplicability: true` - завжди
об'єднання кодів `land-substance-applicability.json` (C12_03); (2) інакше, є суфікси - вони, без змін; (3) інакше -
об'єднання кодів словника застосовності цієї методології (`Resolve-LandMethodologySubstanceCodes`,
`LandSubstanceApplicability.Lib.ps1`). У журналі етапу - рядок «форма A … зі словника застосовності». Константи per-речовина
не потрібні: `ConstantResolver` пробує `{ключ}_{код}`, далі `{ключ}`. Методології без суфіксів і зі словником: C11_10
(15 кодів), C11_11_05 (330, 333). C11_01 - змішана (газ/LPG без коду, решта `_{код}`): береться суфіксна гілка; перевірте
склад на стенді (`calc.MethodologySubstance`) і, якщо коди газу відсутні, додайте правилу `substancesFromApplicability`.

NAE з хвостом у дужках на T9_04 (`0647 (001-002)` … `0652 (001-002)`): діалект не має рядкових функцій, тому правило
C11_10 перелічує обидва написання (з пробілом і без) у гілці групи `0647`, як C11_07/C11_11_02.

Порядок для чернетки форми A (методологія вже імпортована, константи є):

```powershell
# 1. правило категорії + склад речовин зі словника + аргументи PARITY_1
.\Build-LandTemplate.ps1 -Stage LandParity -OnlyMethodology ECW_C11_10 -BaseUrl … -ConfirmStand <адреса>/<база> -SqlConnection …
# 2. перевірити склад: GET /api/v1/methodologies/{id}/versions/{vid}/substances  (очікується 15 записів для C11_10)
# 3. PUT …/substances  (робить сам етап LandParity; вручну - лише коли довідника LAND_AIR_SUBSTANCE ще не було)
# 4. publish версії (роль-рецензент, effectiveFrom - рішення людини)
# 5. recalc документів: Invoke-LandRecalc.ps1 -DocMap … -PeriodKey …
```

Скорочено: «Stage LandParity → PUT substances → publish → recalc».
### ECW_C12_03 стає звичайним етапом Build

Правило категорії ECW_C12_03 тепер у `af-land-category-rules.json`
(`if(in(@IDCodeNAEProject,'0026','0030','0036','0038','0040','0042'),'0026','')`: на T10_01/T11_01 немає `Land_NAE`,
джерело його мосту — `IDCodeNAEProject`). Позначка `substancesFromApplicability` робить складом речовин версії
об'єднання кодів `land-substance-applicability.json` (15 кодів), а не суфікси констант. Порядок для чернетки:

```powershell
.\New-LandMethodologyDraft.ps1 -Methodology ECW_C12_03 -VersionNumber V2 -BaseUrl … -ConfirmStand … -Execute …   # чернетка
.\Build-LandTemplate.ps1 -Stage LandParity,SubstanceApplicability,CompositionMass -OnlyMethodology ECW_C12_03 `
    -BaseUrl … -ConfirmStand <адреса>/<база> -SqlConnection …                                                     # правило, 15 речовин, обгортка, фрагмент складу, Strict
```

`-OnlyMethodology` (етапи LandParity, CompositionMass, SubstanceApplicability) обмежує обробку заданими кодами;
без нього етапи, як і раніше, обходять усі методології. Вручну лишається аргумент `Land_TypeFuel` (запис довідника з
`entryId`) у PARITY_1: обгортка `REGFIELD(@Land_TypeFuel,'NAME')` читає Lookup, а підібрати запис довідника без
стенда етап не може. Публікація (роль-рецензент, `effectiveFrom`) — окреме рішення людини, інструменти її не виконують.

## Ключ рядка документа Land: `p<doc>-<TableCode>-<seq>` (LAND-5094, діагноз Б)

Старий ключ `p<doc>-<seq:0000>` повторювався в кожній таблиці документа, а `calc.CalculationResult` має лише
`DocumentId` + `SourceRowKey` (без таблиці), тому harness не міг сказати, якій таблиці належить результат, і писав
його всім таблицям-кандидатам («останній виграє»). Тепер ключ має код таблиці: `p10-T3_00-0001`.

- Генерація й розбір обох форматів: `LandRowKey.Lib.ps1` (`New-LandRowKey`, `ConvertFrom-LandRowKey`).
- Loader вхідних комірок: `Load-LandInputCells.ps1 -RowKeyFormat Table` (за замовчуванням `Legacy`; формат
  має збігатися з ключами рядків на стенді, інакше `ROW_MISSING`).
- Harness `Compare-LandParityFull.ps1` читає обидва формати. Ключ з кодом таблиці - результат ЛИШЕ цієї таблиці.
  Старий ключ при кількох таблицях-кандидатах із різними значеннями -> клас `AMBIGUOUS_ECR_KEY` (група `other`,
  значення не порівнюється і не друкується). Формат ключів документа визначається з рядків стенда.
  `summary.json` (formatVersion 3, без змін): нові поля `ambiguousEcrKeys {keys, byMethodology[]}` і
  `rowKeyFormats {table, legacy, unknown}`.
- **TableInstanceId у harness (K1-діагностика п.B).** SQL-вибірка результатів бере `calc.CalculationResult.TableInstanceId`
  -> `cfg.TableDef.Code`; ключ порівняння - `(table, rowKey)`, а не голий `rowKey`. Легасі-ключ `p<doc>-<seq>`
  без коду таблиці колізував між T9_02/T9_04/T9_07 (`BRANCH_BOTH_PRESENT`, `AMBIGUOUS_ECR_KEY`); тепер результат з
  `TableInstanceId` належить рівно своїй таблиці. Для `TableInstanceId IS NULL` - стара поведінка
  (`Resolve-LandParityResultTables`). У summary: `resultsWithTableInstance` / `resultsWithoutTableInstance`
  (разом з `rowKeyFormats`). Офлайн-стан: поле результату `table`.
- **MISSING_BINDING_INACTIVE (P3).** Методологія Published, прив'язки до таблиць є, але УСІ `IsActive=0` - окремий
  клас від `MISSING_NO_BINDING` (справжня відсутність прив'язки); група `oracleOnly`; у summary
  `missingBindingInactiveCells`. `Verify-LandTemplate.ps1` ловить причину: Published остання версія методології
  моделі без активної прив'язки -> розбіжність (`-InactiveBindingsAsWarning` - лише попередження).
- **C12_01 при порівнянні:** `-TypeFoldMethodology '^ECW_C12_01$' -GroupBy 'T11_02=Land_TypeFuel'` (і T11a..d) `-AggregateBy NaePhase`.
  `AGG_ECR_NON_RUNNING` більше не ставиться за самою наявністю не-Running члена групи: лише коли на не-Running
  рядку Є результат ECR (раніше 980 клітинок були артефактом).
- Міграція тестових документів: перезавантажити рядки новим ключем і зробити один recalc (вікно K1); доки
  стенд має старі ключі, harness працює в режимі Legacy і чесно позначає колізії.

## Loader рядків: `Load-LandRows.ps1` (LAND-5094)

Завантажує рядки ПОВНОГО набору (`LAND-PROD-<n>.json`, поза репозиторієм) у документи локального стенда; замінює
позарепозиторний `Load-Full.ps1`. Значень прода в git немає, вихід - лише лічильники й коди.

```powershell
# Передперегляд лише з файлів і моделі (без -User стенд не читається):
.\Load-LandRows.ps1 -SourcePath <каталог JSON> -DocMap '{"LAND-PROD-7":12}' -BaseUrl http://localhost:5094 -ConfirmStand localhost:5094
# Передперегляд зі читанням стенда (NO_DOC / NO_TABLE / колонки / довідники) і запис:
.\Load-LandRows.ps1 ... -User land-owner -Password $pw -SqlConnection 'Server=localhost;Database=EcrLandUi;Integrated Security=true' `
    -ConfirmStand localhost:5094/EcrLandUi -Execute
```

- Прапорці: `-BaseUrl`, `-ConfirmStand` обов'язкові без дефолтів; без `-Execute` (або з `-DryRun`) нічого не пишеться;
  запис вимагає `-User` і явного `-SqlConnection`; `-PeriodKey`, `-BatchRows`, `-Out`, `-ModelPath`,
  `-RowKeyFormat Table|Legacy` (дефолт `Table`).
- rowKey: `p<doc>-<TableCode>-<seq:0000>` - унікальний між таблицями документа (див. розділ про ключ рядка вище).
  Ключ будується з порядкового `seq`, а не з `Land_NAE`, тож вхідна нормалізація `Land_NAE` (зняття всіх пробільних символів, NFC)
  не може дати колізію ключів: два різні сирі NAE, що нормалізуються однаково, отримують різні rowKey (тест у `LandNaeInputNormalizeTests`).
  `Test-LandNaeInType` (лічильник `type3InMixed`, D-423) використовує той самий клас пробільних символів, що й вхідна нормалізація.
- Кап: за замовчуванням НЕМАЄ (`-MaxRowsPerTable 0`). Старий кап (498 із 788 у T3_00, 184 із 368 у T9_04) був числом
  рядків Excel-шаблону (`excel.rowCount`), а не `MaxDynamicRows` (1000 / 500); явний `-MaxRowsPerTable N` лічиться як `capped`.
- Мапінг колонок: спершу `prodColumnMapping` моделі (аліаси, місячні колонки з нерегулярними кодами: T9_04
  `SubstanceConsumptionKg/KgH`, T11c/d `No_*` -> `FB_*No`), далі вбудовані аліаси
  (`Land_Measure_ReleaseColdVent`->`ReleaseOnColdVentYesNo`, `Land_Measure_NumberOperations`->`NumberOfOperationsN`,
  `Land_NAE`->`IDCodeNAEProject|IDCodeMPEProject` (T6_12), `Land_Agent_*`/`Land_TrappingEfficienty`->довгі `K1…/B1…/DustTrappingEfficiency`,
  `Land_TypeFuel`->`TypeOfFuel|FuelType`), далі те саме ім'я, `_M<mm>`, `…Ref`. Формульні (readOnly) колонки ціллю не бувають.
- Лічильники: `unmapped` (колонка джерела без цілі), `sourceWithoutColumn` (вхідна колонка шаблону без джерела: нічого
  не вигадується), `missingColumns` (аліас моделі веде на колонку, якої немає в таблиці), `lookupMiss`, `capped`.
- Код виходу 1: `NO_DOC`, `NO_TABLE` (невідома таблиця прода / таблиці немає в документі), `MISSING_COLUMN`, `NAME_MISMATCH`,
  відхилені рядки; запис зупиняється до першого PATCH, якщо передперегляд має знахідки.
- Не завантажуються вода/відходи (`AF_Water_Land_07/07a`, `AF_Waste_Land_08`): ключі за елементами шаблону;
  лічаться як `SKIPPED_WATER_WASTE`. Заголовок документа й створення документа теж не портовано (id беруться з `-DocMap`).
- Перезавантаження після зміни ключа/мапінгу (LAND-PROD-6, T6_12) - у K1-вікні, одним recalc.
- Стан NAME_MISMATCH (ім'я документа на стенді інше, ніж ключ -DocMap) блокує документ і дає exit 1; обхід лише явним `-AllowNameMismatch`.
- Невідомі таблиці прода дають NO_TABLE (exit 1) і блокують -Execute. Явно й не за замовчуванням: `-SkipUnknownTables` (пропуск із WARN і лічильником SKIPPED_UNKNOWN) та `-IncludeTables 'T9_04,T9_07'` (лише ці коди таблиць; решта NOT_INCLUDED).

## Release note: прод-імпорт T5_27 і `Con_Region` (ECW_C07_21, діагноз 15.10)

- **Що.** `Con_Region` на T5_27 - колонка РУЧНОГО вводу; у прод-JSON (`AF_Air_Land_Other_Equipment_5_27`) її немає, а
  рушій не застосовує `ColumnDef.DefaultValue` і не має моста «шапка Region -> аргумент». Без комірки аргумент
  `Con_Region` порожній, `ECW_Category` дає `#ARG`, правило категорії C07_21 (`!ECW_Category`) падає з
  `ECR-CALC-0422` (categoryRuleFailed) і рядок відхиляється: на НЕНУЛЬОВИХ `Land_Measure_IgnitionsNumber` ECR мовчки
  не видасть результату (на нульових різниці немає - 0 = 0, тому паритет C07_21 був «зелений»).
- **Виправлення.** `Load-LandInputCells.ps1 -Kind ConRegion` пише в кожен рядок T5_27 документа текст `Con_Region` =
  поле `NAME` запису довідника, на який посилається поле шапки `Region` ("<EN> - <RU>", як `k1_CategorySelection_`).
  Порожня шапка / запис без `NAME` - комірок немає (дефолт регіону НЕ підставляється), документ лічиться у WARN.
  Потрібні `-User/-Password`: шапка читається зі стенда. Запис, як і для інших видів, лише з `-Execute`,
  `-SqlConnection` і `-ConfirmStand`; аркуш `S05_OTHER_EQUIPMENT` має бути відкритий (Reopen людиною/координатором).
  Рядки T5_27 мусять уже існувати (їх створює `Load-LandRows.ps1`); `ROW_MISSING` зупиняє запис.
- **Після перезавантаження T5_27** - recalc документів (`Invoke-LandRecalc.ps1`) і порівняння C07_21.
- **Як виявити проблему на прод-імпорті.** (а) Порівняння: у `Compare-LandParity.ps1` рядки C07_21 з
  `MISSING_BOUND_NO_RESULT_ZERO` (результат старої 0) і `MISSING_BOUND_NO_RESULT` (ненульовий - вже втрата);
  (б) SQL, лише читання: комірок `Con_Region` у таблиці немає (`doc.CellValue` по колонці `Con_Region` T5_27 = 0 рядків)
  або в `calc.ModulesProfile`/журналі розрахунку є відмови `ECR-CALC-0422` для `ECW_C07_21`.
- **NEAR-допуск (рішення координатора 15.10).** Абсолютний `|Δ| <= 1e-9` (NEAR) прийнято як P3 «прийнято»; 126
  результатів із відносною похибкою вище порога (114 рядків, малі значення) не блокують приймання; окрема
  діагностична lane - лише за потреби.

## Селектор гілки у паритеті (C11_01 / C11_02 / C11_11_02 / C11_11_03 / C12_01 / C11_13)

Легасі рахує ОДНУ гілку виходу на (рядок, вихід) за NAE і потоком; ECR віддає всі. Раніше harness складав гілки в один ключ
(«last wins») і давав `BRANCH_BOTH_PRESENT`. Тепер (`LandParity.Lib.ps1`, `Get-LandParitySelectedBranch`; продукт не змінено):

- значення зберігаються по гілках (`EcrVar`); порівнюється лише гілка, яку обрав би легасі; решта гілок - клас
  `ECR_ONLY_NOT_SELECTED` (група OTHER, не ECR_ONLY і не BRANCH_BOTH); у summary `branchSelectedCells` / `notSelectedCells`;
- методологія з селектором знімає гілку без `-TypeFoldMethodology`; вимкнути - `-NoBranchSelector` (тоді fold лише за
  `-TypeFoldMethodology`, кілька гілок = `BRANCH_BOTH_PRESENT`);
- проміжні `SumXiDiv*` (C11_11_02) - `ECR_ONLY_INTERMEDIATE` (як `_NOx`).

Правила вибору (джерело - docs/source, ECW_C11_OPF_Plant_Operational):

| Методологія | Правило | Джерело |
|---|---|---|
| C11_01 | NAE (без пробілів) містить 6646..6657 -> `type2`; інакше потік FG/LPG -> `type1_1`; Diesel/452 -> `type1_2`; решта -> `type1_3`. Потік: `Land_TypeFuelOrStream` (інакше `Land_TypeFuel`) | ECW_C11_01.cs:105-119, 176-208 |
| C11_02 | лише за NAE, точний збіг зі списком: type1 (6640..6645, 6582(002), 6585/6586/6587/6592 з хвостами), type2 (6783(001), 6786(001), 6787(001), 6789(001)); NAE поза списком - легасі результату не дає | ECW_C11_02.cs:143-146, 357-361 |
| C11_11_02 | NAE 0883 або група 6975 (6975, 6976, 6981..6986) -> `type2`; інакше `type1`; NAE поза groupNAE - результату немає | ECW_C11_11_02.cs:109-133, 221-239 |
| C11_11_03 | окремі групи: tons `type1/type2/type3`, gsec `type1/type2` (0804, 6801..6803 у gsec - це `type2`). Гілки tons і gsec НЕ змішувати: `type3` існує лише в tons | ECW_C11_11_03.cs:81-112 |
| C12_01 | `Land_Streams` = `Fuel gas` -> `type2`, інакше `type1` (легасі пише type2 лише для FuelGas) | ECW_C12_01.cs:140-153 |
| C11_13 | лише за NAE (без пробілів, точний збіг): type1 (6567, 6568, 6574, 6575, 0500(003)..0503(003), 0520(003)..0523(003)), type2 (6669, 6671, 6673, 6670, 6672, 6674); NAE поза списками - результату немає. ECR рахує обидві гілки для кожного NAE, легасі - одну (`tons_<код>` без гілки) | ECW_C11_13.cs:66-96, 116-122 |

C11_13 одночасно в `TypeFold` за замовчуванням (`^ECW_C11_13$`) і в селекторі: `ConvertTo-LandParityCanonicalOutput` знімає гілку
(fold) за ОДНІЄЮ умовою «у TypeFold або в BranchSelector», тож порядок не важливий. З активним селектором (за замовчуванням)
гілку обирає `Get-LandParitySelectedBranch` (type1 - порівнюється, type2 - `ECR_ONLY_NOT_SELECTED`); `TypeFold`-запис
лишається страхуванням, коли селектор вимкнено (`-NoBranchSelector`): тоді обидві гілки на ключі - `BRANCH_BOTH_PRESENT`.
Запис у `TypeFold` потрібен і сторожу ParityBranch (`Налаштування_гілок_harness_збігаються_з_етапом_ParityBranch`), тож не прибраний.

Застереження: гілка вибирається по КОЖНОМУ члену групи окремо (за його Row; `AggregateBy NaePhase` сумує вибрані значення\nчленів, члени однієї групи можуть мати різну гілку - для C11_01 через `Land_TypeFuelOrStream`). Для C11_01 фолбек на\n`Land_TypeFuel`, коли `Land_TypeFuelOrStream` порожній, - евристика harness, не правило легасі. Для C11_11_02 category1 легасі бере з
`naeNumberObj` - тут використано той самий NAE рядка. Модельні розбіжності (немає tons у C11_01/C11_02, tons C11_11_03 без
`type2`) селектор не ховає: вони лишаються `MISSING_OUTPUT`.
