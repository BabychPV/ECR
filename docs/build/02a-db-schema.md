# 02a — Схема БД. Повний DDL

> Частина контракту. Реалізується **дослівно**. Розбіжність між цим файлом і
> `docs/07-data-model.md` вирішується на користь **цього файлу** (див.
> [`01-TOR.md`](01-TOR.md) §4).
>
> **Наскрізні конвенції:**
> * усі мітки часу — `datetime2(3)` у **UTC** (`R-A3`);
> * автор дії — `…ByUserId int` → `sec.User(Id)`, **ніколи не SID** (`R-A2`);
> * коди — `nvarchar(64)`, шаблон `^[A-Za-z][A-Za-z0-9_]{0,63}$` (`R-B6`);
> * локалізовані назви — одна колонка `…L10n nvarchar(max)` з JSON;
> * емісії й обчислені величини — `decimal(34,16)` (`D-148`); **`float` заборонений**;
> * soft delete — `IsDeleted bit` + `DeletedAt` + `DeletedByUserId`.

## Зміст

| Якір | Схема |
|---|---|
| [`#filegroups`](#filegroups) | Файлові групи і партиціонування |
| [`#sys`](#sys) | `sys` — системні реєстри |
| [`#cfg`](#cfg) | `cfg` — метадані шаблону |
| [`#uom`](#uom) | `uom` — одиниці вимірювання |
| [`#dic`](#dic) | `dic` — дані реєстрів |
| [`#doc`](#doc) | `doc` — документи і дані |
| [`#calc`](#calc) | `calc` — розрахунки |
| [`#rpt`](#rpt) | `rpt` — звітність |
| [`#ext`](#ext) | `ext` — зовнішні джерела і legacy-мапінг |
| [`#wf`](#wf) | `wf` — робочий процес |
| [`#sec`](#sec) | `sec` — безпека |
| [`#aud`](#aud) | `aud` — аудит |
| [`#itg`](#itg) | `itg` — журнали інтеграції |
| [`#arc`](#arc) | `arc` — архів |
| [`#triggers`](#triggers) | Тригери незмінності |
| [`#archive-proc`](#archive-proc) | Процедура архівації |
| [`#seed`](#seed) | Обов'язковий seed |

---

<a id="filegroups"></a>
## 1. Файлові групи, партиціонування, схеми

> Виконується **окремими скриптами під SQL Agent**, не міграціями EF: у
> застосунку немає DDL-прав у прод (`D-66`).
>
> ⛔ Скрипт міграцій EF, що йде між цими скриптами, генерується **лише з
> `--idempotent`** (`deploy-ecr.ps1`, `build-installer.ps1`, `setup-dev-db.ps1`):
> `RK02RegistryComposition` додає колонку й `CHECK` на неї в одному пакеті, і без
> `--idempotent` (там EF не обгортає `CHECK` в `EXEC`) скрипт падає з `Msg 207`.

### 1.0 Зіставлення бази — вимога до `CREATE DATABASE`

Базу створюють DBA замовника **до** запуску будь-якого скрипта з цього пакета.
Зіставлення при цьому задається **явно**:

```sql
CREATE DATABASE [ECR] COLLATE Latin1_General_100_CI_AS_SC;
```

⚠ Це не питання сортування. Зіставлення визначає, чи `UQ_Template_Code`,
`UQ_Unit_Code`, `UQ_Role` і `UQ_RegistryDef` вважають `ABC` і `abc` **одним
кодом**. При `CI` — так, при `CS` — ні, і той самий seed на двох інстансах дає
різний результат: на одному запис вставиться, на другому впаде на порушенні
унікальності. Отримати це «за замовчуванням від інстансу» означає зробити
поведінку унікальності бізнес-кодів властивістю чужої машини (`Q-061`).

Чому саме `Latin1_General_100_CI_AS_SC`:

| Частина | Що дає |
|---|---|
| `Latin1_General_100` | нейтральне до мови даних; увесь текст усе одно `nvarchar` |
| `CI` | **обов'язкова** — її очікує решта системи |
| `AS` | наголоси розрізняються: `Ü` і `U` — різні коди |
| `SC` | коректна робота з сурогатними парами в `nvarchar` |

Мова інтерфейсу тут ні до чого: локалізовані рядки живуть у
`sys_ecr.UiString` і `cfg.LocalizedText` і сортуються застосунком, а не базою.

`SchemaValidator` при старті **попереджає**, якщо зіставлення виявилося `CS`.
Це попередження, а не зупинка, з тієї ж причини, що й RCSI: змінити зіставлення
бази застосунок не має права.

```sql
-- src/Ecr.Infrastructure/Persistence/Sql/01-filegroups.sql
-- Виконує SQL Agent під окремим principal (D-66): застосунок DDL-прав не має.
--
-- ⚠ Жодного шляху в цьому скрипті не зашито (Q-029).
--   • БАЗА береться з ПІДКЛЮЧЕННЯ, з яким запущено скрипт (`sqlcmd -d <база>`),
--     через DB_NAME() — тому назва бази задається там само, де й у рядку
--     підключення застосунку, і другого місця для неї не існує.
--   • КАТАЛОГ ДАНИХ визначається автоматично: типовий каталог інстансу
--     (SERVERPROPERTY('InstanceDefaultDataPath')). Це шлях у файловій системі
--     ХОСТА SQL Server, а не адреса підключення, тому рядком підключення він
--     не задається в принципі.
--   • Заповнювати @ArchivePath потрібно лише тоді, коли архівна файлова група
--     має лежати на іншому носії — саме в цьому сенс окремої групи.
--
-- Ідемпотентний: повторний запуск не падає і нічого не дублює.
--
--   sqlcmd -S <сервер> -d <база> -E -i 01-filegroups.sql

SET NOCOUNT ON;

-- Зіставлення перевіряється ПЕРШИМ і саме тут (02a §1.0, Q-061): це остання
-- мить, коли його ще можна виправити — база порожня, і її досить перестворити.
-- Після заповнення зміна зіставлення означає перенесення всіх даних.
--
-- Падаємо лише на CS: саме чутливість до регістру змінює ПОВЕДІНКУ, бо від неї
-- залежить, чи UQ_Template_Code вважає 'ABC' і 'abc' одним кодом. Відхилення в
-- мовній частині (Cyrillic_General_CI_AS замість еталонного) поведінку
-- унікальності не змінює — про нього достатньо повідомити.
DECLARE @Collation nvarchar(200) =
    CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(200));

IF @Collation LIKE N'%[_]CS[_]%'
    THROW 50032, N'Зіставлення бази чутливе до регістру (CS). Унікальність бізнес-кодів працюватиме інакше, ніж описано. Перестворіть базу: CREATE DATABASE ... COLLATE Latin1_General_100_CI_AS_SC (02a §1.0).', 1;

IF @Collation <> N'Latin1_General_100_CI_AS_SC'
    PRINT N'ПОПЕРЕДЖЕННЯ: зіставлення бази ' + @Collation
        + N' відрізняється від еталонного Latin1_General_100_CI_AS_SC (02a §1.0). '
        + N'Унікальність бізнес-кодів не змінюється (CI збережено), але порядок сортування — так.';

DECLARE @DataPath    nvarchar(260) = NULL;   -- NULL = типовий каталог інстансу
DECLARE @ArchivePath nvarchar(260) = NULL;   -- NULL = той самий, що й @DataPath

-- NULLIF: SERVERPROPERTY на нетиповій конфігурації може віддати порожній рядок,
-- і без цієї перевірки файли поїхали б у корінь диска.
SET @DataPath = NULLIF(LTRIM(RTRIM(COALESCE(
    @DataPath, CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260))))), N'');

IF @DataPath IS NULL
    THROW 50020, N'Не вдалося визначити каталог даних інстансу. Задайте @DataPath на початку скрипта.', 1;

IF RIGHT(@DataPath, 1) <> N'\' SET @DataPath = @DataPath + N'\';

SET @ArchivePath = NULLIF(LTRIM(RTRIM(COALESCE(@ArchivePath, @DataPath))), N'');
IF RIGHT(@ArchivePath, 1) <> N'\' SET @ArchivePath = @ArchivePath + N'\';

DECLARE @db sysname = DB_NAME();
DECLARE @sql nvarchar(max);

-- ⚠ Express (EngineEdition = 4) має межу 10 ГБ на базу, а продуктивні розміри
--    дають 14 ГБ — скрипт упав би на третьому файлі з незрозумілою помилкою.
--    На Express створюємо маленькі файли: вони ростуть за потреби, а
--    партиціонування, columnstore і компресія там доступні з 2016 SP1, тобто
--    перевіряти фізичну модель на ньому можна повноцінно.
DECLARE @isExpress bit = CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) = 4 THEN 1 ELSE 0 END;

-- ⛔ Одного лише видання НЕ ДОСИТЬ, і коштувало це цілого диска. Замовник
--    ухвалив ставити локально **Developer Edition** (`H-19`), і в неї
--    EngineEdition = 3 — та сама, що в Enterprise. Перевірка вище мовчала, і
--    КОЖНА тестова база народжувалася на 14 ГБ: 4096 + 4096 + 4096 + 2048.
--    Інстанс на цій машині ще й називається `SQLEXPRESS`, тобто ім'я казало
--    «Express», а видання — ні; сімнадцять тестових баз з'їли 152 ГБ і
--    зупинили роботу помилкою «operating system error 112».
--
-- ⚠ Видання — це про МЕЖУ (Express не витягне 14 ГБ), а розмір файлів має
--    вирішувати ПРИЗНАЧЕННЯ бази: тестовій на кілька сотень рядків продуктивні
--    розміри не потрібні на жодному виданні. Призначення скрипт вивести не
--    може — його треба сказати, і сказати ЯВНО.
--
--    Позначка ставиться на базі одразу після CREATE DATABASE:
--
--        EXEC sys.sp_addextendedproperty @name = N'Ecr_SmallFiles', @value = 1;
--
--    Її ставить `SqlServerFixture`; DBA в розгортанні не ставить нічого, і
--    продуктивна поведінка не змінюється ні на байт. Умовчання лишається
--    продуктивним навмисно: база, яка мовчки отримала 64 МБ замість 4 ГБ,
--    деградує під навантаженням непомітно, а це гірше за зайвий рядок у
--    чек-листі розгортання.
DECLARE @markedSmall bit = CASE WHEN EXISTS (
        SELECT 1 FROM sys.extended_properties
        WHERE class = 0 AND name = N'Ecr_SmallFiles')
    THEN 1 ELSE 0 END;

DECLARE @isSmall bit = CASE WHEN @isExpress = 1 OR @markedSmall = 1 THEN 1 ELSE 0 END;

-- 1. Файлові групи, яких ще немає.
--    Один пакет DDL замість циклу: коротше і без курсорів у скрипті,
--    який читає людина перед запуском на проді.
SELECT @sql = STRING_AGG(
        CAST(N'ALTER DATABASE ' + QUOTENAME(@db) + N' ADD FILEGROUP ' + QUOTENAME(g.Name) + N';'
             AS nvarchar(max)), NCHAR(10))
FROM (VALUES (N'DATA_HOT'), (N'DATA_ARCHIVE'), (N'AUDIT'), (N'INDEXES')) AS g(Name)
WHERE NOT EXISTS (SELECT 1 FROM sys.filegroups f WHERE f.name = g.Name);

IF @sql IS NOT NULL EXEC sp_executesql @sql;

-- 2. Файли. Розміри і приріст — за профілем навантаження: архів росте ривками
--    при архівації року, гарячі дані — рівномірно, індекси найповільніше.
--    Виконується ПІСЛЯ кроку 1: ADD FILE вимагає наявної файлової групи.
SET @sql = NULL;

SELECT @sql = STRING_AGG(
        CAST(N'ALTER DATABASE ' + QUOTENAME(@db) + N' ADD FILE (NAME = '
             + QUOTENAME(f.LogicalName, '''')
             -- ⚠ Ім'я БАЗИ у фізичному імені файла обов'язкове. Без нього
             -- дві бази ECR на одному інстансі неможливі: друга падає з
             -- «One or more files listed in the statement could not be found
             -- or could not be initialized», бо шлях уже зайнятий першою.
             -- Це не лише про тести: dev і test на спільному сервері — це
             -- звичайна ситуація (`Q-055`).
             + N', FILENAME = N''' + REPLACE(
                   CASE WHEN f.UseArchivePath = 1 THEN @ArchivePath ELSE @DataPath END
                   + @db + N'_' + f.LogicalName + N'.ndf', N'''', N'''''') + N''''
             + N', SIZE = ' + CAST(sz.SizeMb AS nvarchar(10)) + N'MB'
             + N', FILEGROWTH = ' + CAST(sz.GrowthMb AS nvarchar(10)) + N'MB)'
             + N' TO FILEGROUP ' + QUOTENAME(f.FileGroup) + N';'
             AS nvarchar(max)), NCHAR(10))
FROM (VALUES
        (N'Ecr_hot',     N'DATA_HOT',     4096, 1024, 0),
        (N'Ecr_archive', N'DATA_ARCHIVE', 4096, 4096, 1),
        (N'Ecr_audit',   N'AUDIT',        4096, 2048, 0),
        (N'Ecr_idx',     N'INDEXES',      2048, 1024, 0)
     ) AS f(LogicalName, FileGroup, SizeMb0, GrowthMb0, UseArchivePath)
CROSS APPLY (SELECT SizeMb   = CASE WHEN @isSmall = 1 THEN 64 ELSE f.SizeMb0   END,
                    GrowthMb = CASE WHEN @isSmall = 1 THEN 64 ELSE f.GrowthMb0 END) AS sz
WHERE NOT EXISTS (SELECT 1 FROM sys.database_files d WHERE d.name = f.LogicalName);

IF @sql IS NOT NULL EXEC sp_executesql @sql;

PRINT N'База ' + @db + N': файлові групи і файли готові'
    + CASE WHEN @isSmall = 1
           THEN N' (зменшені початкові розміри: '
              + CASE WHEN @isExpress = 1 THEN N'Express' ELSE N'позначка Ecr_SmallFiles' END
              + N').'
           ELSE N'.' END;
PRINT N'  каталог даних: ' + @DataPath;
PRINT N'  каталог архіву: ' + @ArchivePath;
GO
```

```sql
-- src/Ecr.Infrastructure/Persistence/Sql/06-rcsi.sql
-- Обов'язково: без RCSI пік «останнього дня періоду» упирається в блокування
-- (D-29). Рівень SNAPSHOT НЕ вмикаємо — він важчий і дає конфлікти оновлення.
--
-- База береться з ПІДКЛЮЧЕННЯ через DB_NAME() (Q-029), а не зашита іменем:
-- назва бази живе рівно в одному місці — у рядку підключення.
--
--   sqlcmd -S <сервер> -d <база> -E -i 06-rcsi.sql

SET NOCOUNT ON;

DECLARE @db sysname = DB_NAME();
DECLARE @sql nvarchar(max);

-- ⚠ WITH ROLLBACK IMMEDIATE обриває чужі сеанси. Виконувати у вікні
--    обслуговування, а не на працюючій системі.
IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE name = @db AND is_read_committed_snapshot_on = 1)
BEGIN
    SET @sql = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;';
    EXEC sp_executesql @sql;
END

IF EXISTS (SELECT 1 FROM sys.databases WHERE name = @db AND snapshot_isolation_state = 1)
BEGIN
    SET @sql = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET ALLOW_SNAPSHOT_ISOLATION OFF;';
    EXEC sp_executesql @sql;
END

PRINT N'RCSI увімкнено для бази ' + @db + N'; ALLOW_SNAPSHOT_ISOLATION вимкнено.';
GO

-- F139: CE_FEEDBACK_FOR_EXPRESSIONS (SQL Server 2025, on by default) makes the server compile the same report query again
-- and again: 4-5 compilations of 7-12 s within its first reads. Off - one compilation.
-- The change empties the plan cache of the database, so it is made only when the server knows the name and the value is
-- not off yet: a second deployment changes nothing. The values are compared as text because the view also holds values
-- that are not numbers. The statement goes through EXEC, because an older server does not know the name.
-- Back on: ALTER DATABASE SCOPED CONFIGURATION SET CE_FEEDBACK_FOR_EXPRESSIONS = ON;  (until the next deployment).
IF EXISTS (SELECT 1 FROM sys.database_scoped_configurations
            WHERE name = N'CE_FEEDBACK_FOR_EXPRESSIONS' AND CONVERT(nvarchar(60), value) NOT IN (N'0', N'OFF'))
BEGIN
    EXEC (N'ALTER DATABASE SCOPED CONFIGURATION SET CE_FEEDBACK_FOR_EXPRESSIONS = OFF;');
    PRINT N'CE_FEEDBACK_FOR_EXPRESSIONS: switched off.';
END
GO
```

```sql
-- src/Ecr.Infrastructure/Persistence/Sql/02-partitions.sql
--
-- ⚠ Ідемпотентний, як і решта скриптів теки (`Q-047`). Раніше він був єдиним,
-- хто падав на повторному запуску з `Msg 2714 There is already an object
-- named …`. Це не косметика: коли розгортання зривається на кроці після
-- `02`, оператор перезапускає послідовність — і впирається в помилку там, де
-- усе вже зроблено правильно.

-- PeriodKey = Year*100 + Sequence (R-A6). Одна партиція = один період.
-- Межі виписуються наперед; PartitionCheckJob стежить за запасом на 6 періодів.
IF NOT EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = N'pf_ByPeriodKey')
BEGIN
    CREATE PARTITION FUNCTION pf_ByPeriodKey (int)
    AS RANGE RIGHT FOR VALUES
    (
        202601, 202602, 202603, 202604, 202605, 202606,
        202607, 202608, 202609, 202610, 202611, 202612,
        202701, 202702, 202703, 202704, 202705, 202706,
        202707, 202708, 202709, 202710, 202711, 202712
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = N'ps_ByPeriodKey')
BEGIN
    EXEC(N'CREATE PARTITION SCHEME ps_ByPeriodKey
           AS PARTITION pf_ByPeriodKey ALL TO ([DATA_HOT]);');
END
GO

-- Аудит партиціонується ОКРЕМО, по ChangedAt: місяць зміни і звітний період —
-- різні осі (зміна за січень може статися в березні).
IF NOT EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = N'pf_AuditByMonth')
BEGIN
    CREATE PARTITION FUNCTION pf_AuditByMonth (datetime2(3))
    AS RANGE RIGHT FOR VALUES
    (
        '2026-01-01', '2026-02-01', '2026-03-01', '2026-04-01', '2026-05-01', '2026-06-01',
        '2026-07-01', '2026-08-01', '2026-09-01', '2026-10-01', '2026-11-01', '2026-12-01',
        '2027-01-01', '2027-02-01', '2027-03-01', '2027-04-01', '2027-05-01', '2027-06-01'
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = N'ps_AuditByMonth')
BEGIN
    EXEC(N'CREATE PARTITION SCHEME ps_AuditByMonth
           AS PARTITION pf_AuditByMonth ALL TO ([AUDIT]);');
END
GO
```

```sql
-- Схеми БД (створюються міграцією EF)
CREATE SCHEMA sys_ecr;  -- «sys» зайнято SQL Server; логічна назва в коді — sys
GO
CREATE SCHEMA cfg;  GO
CREATE SCHEMA uom;  GO
CREATE SCHEMA dic;  GO
CREATE SCHEMA doc;  GO
CREATE SCHEMA calc; GO
CREATE SCHEMA rpt;  GO
CREATE SCHEMA ext;  GO
CREATE SCHEMA wf;   GO
CREATE SCHEMA sec;  GO
CREATE SCHEMA aud;  GO
CREATE SCHEMA itg;  GO
CREATE SCHEMA arc;  GO
```

> ⚠ **`sys` зарезервована SQL Server.** Фізична назва схеми — **`sys_ecr`**;
> у документації і в коді вона згадується як «sys». Це єдине місце, де фізичне
> ім'я відрізняється від логічного.

---

<a id="sys"></a>
## 2. `sys_ecr` — системні реєстри

```sql
CREATE TABLE sys_ecr.Language
(
    Code        nvarchar(8)   NOT NULL,   -- 'en', 'ru', 'kz'
    NameNative  nvarchar(100) NOT NULL,
    Ordinal     int           NOT NULL,
    IsDefault   bit           NOT NULL CONSTRAINT DF_Language_Default DEFAULT(0),
    IsActive    bit           NOT NULL CONSTRAINT DF_Language_Active  DEFAULT(1),
    CONSTRAINT PK_Language PRIMARY KEY (Code)
);
GO

-- Рівно одна мова за замовчуванням
CREATE UNIQUE INDEX UX_Language_Default ON sys_ecr.Language (IsDefault) WHERE IsDefault = 1;
GO

CREATE TABLE sys_ecr.SystemSetting
(
    [Key]       nvarchar(100)  NOT NULL,
    Value       nvarchar(max)  NULL,
    Description nvarchar(400)  NULL,
    ModifiedAt  datetime2(3)   NOT NULL,
    ModifiedByUserId int       NULL,
    CONSTRAINT PK_SystemSetting PRIMARY KEY ([Key])
);
GO

-- Каталог рядків інтерфейсу (D-95, ФВ-14.9). Тут лежить chrome клієнта —
-- меню, кнопки, підписи полів, тексти помилок форм. Причина: ФВ-14.9 обіцяє
-- «додати мову = запис у реєстр, не збірка клієнта», а це виконувано лише
-- тоді, коли рядки самого UI теж приходять із сервера.
-- Клієнт тягне зріз за мовою один раз при старті і кешує за ETag.
CREATE TABLE sys_ecr.UiString
(
    [Key]        nvarchar(200) NOT NULL,   -- 'grid.paste.confirm', 'nav.templates'
    LanguageCode nvarchar(8)   NOT NULL,
    Value        nvarchar(1000) NOT NULL,
    -- 0 = Public: віддається АНОНІМНО (сторінка входу, помилки автентифікації,
    --     загальний chrome). 1 = Private: лише після входу.
    -- Причина розділення (D-114): анонімний каталог із підписами
    -- адміністративних областей і назвами прав розкрив би поверхню
    -- функціоналу тому, хто ще не увійшов (суперечило б ФВ-14.2).
    Scope        tinyint       NOT NULL CONSTRAINT DF_UiString_Scope DEFAULT(1),
    ModifiedAt   datetime2(3)  NOT NULL,
    ModifiedByUserId int       NULL,
    CONSTRAINT PK_UiString PRIMARY KEY ([Key], LanguageCode),
    CONSTRAINT FK_UiString_Lang FOREIGN KEY (LanguageCode)
        REFERENCES sys_ecr.Language (Code),
    CONSTRAINT CK_UiString_Scope CHECK (Scope IN (0, 1))
);
GO

CREATE INDEX IX_UiString_Lang_Scope ON sys_ecr.UiString (LanguageCode, Scope)
    INCLUDE ([Key], Value);
GO

-- Версія каталогу: змінюється будь-яким записом у UiString і слугує ETag.
-- Без неї клієнт або тягне каталог щоразу, або показує застарілі підписи.
CREATE TABLE sys_ecr.UiStringRevision
(
    Id         tinyint       NOT NULL CONSTRAINT CK_UiRev_Single CHECK (Id = 1),
    Revision   int           NOT NULL,
    ModifiedAt datetime2(3)  NOT NULL,
    CONSTRAINT PK_UiStringRevision PRIMARY KEY (Id)
);
GO
```

> **Відсутній ключ — не помилка.** Якщо для мови немає рядка, клієнт бере
> мову за замовчуванням, а не показує порожнечу; ключ, якого немає взагалі,
> показується як сам ключ. Інакше одна забута локалізація ламає екран.

---

<a id="cfg"></a>
## 3. `cfg` — метадані шаблону

```sql
CREATE TABLE cfg.Template
(
    Id        int           IDENTITY(1,1) NOT NULL,
    Code      nvarchar(64)  NOT NULL,
    NameL10n  nvarchar(max) NOT NULL,
    TagsJson  nvarchar(1000) NULL,        -- ["ECR","Land"] — замість ECR-специфічних колонок
    IsActive  bit           NOT NULL CONSTRAINT DF_Template_Active DEFAULT(1),
    CreatedAt datetime2(3)  NOT NULL,
    CreatedByUserId int     NOT NULL,
    CONSTRAINT PK_Template PRIMARY KEY (Id),
    CONSTRAINT UQ_Template_Code UNIQUE (Code)
);
GO

CREATE TABLE cfg.TemplateVersion
(
    Id                   int           IDENTITY(1,1) NOT NULL,
    TemplateId           int           NOT NULL,
    Version              nvarchar(20)  NOT NULL,     -- '1.0.4.0'
    Status               tinyint       NOT NULL,     -- TemplateVersionStatus
    ClonedFromVersionId  int           NULL,
    -- Інкрементує ЗАСТОСУНОК одним statement із OUTPUT (R-B7), не тригер.
    PresentationRevision int           NOT NULL CONSTRAINT DF_TV_PresRev DEFAULT(0),
    SourceWorkbookHash   varbinary(32) NULL,
    PublishedAt          datetime2(3)  NULL,
    PublishedByUserId    int           NULL,
    -- Відкат (ФВ-7.8): версія переводиться в Deprecated, але не видаляється.
    DeprecatedAt         datetime2(3)  NULL,
    DeprecatedByUserId   int           NULL,
    CreatedAt            datetime2(3)  NOT NULL,
    CreatedByUserId      int           NOT NULL,
    CONSTRAINT PK_TemplateVersion PRIMARY KEY (Id),
    CONSTRAINT UQ_TemplateVersion UNIQUE (TemplateId, Version),
    CONSTRAINT FK_TV_Template FOREIGN KEY (TemplateId) REFERENCES cfg.Template (Id),
    CONSTRAINT FK_TV_ClonedFrom FOREIGN KEY (ClonedFromVersionId) REFERENCES cfg.TemplateVersion (Id),
    CONSTRAINT CK_TV_Published CHECK (Status <> 1 OR (PublishedAt IS NOT NULL AND PublishedByUserId IS NOT NULL))
);
GO

CREATE TABLE cfg.SheetDef
(
    Id                int           IDENTITY(1,1) NOT NULL,
    TemplateVersionId int           NOT NULL,
    Code              nvarchar(64)  NOT NULL,
    NameL10n          nvarchar(max) NOT NULL,
    Ordinal           int           NOT NULL,
    SheetGroup        nvarchar(64)  NULL,
    IsMandatory       bit           NOT NULL CONSTRAINT DF_SheetDef_Mand DEFAULT(0),
    IsVisible         bit           NOT NULL CONSTRAINT DF_SheetDef_Vis  DEFAULT(1),
    IsDeleted         bit           NOT NULL CONSTRAINT DF_SheetDef_Del  DEFAULT(0),
    DeletedAt         datetime2(3)  NULL,
    DeletedByUserId   int           NULL,
    CONSTRAINT PK_SheetDef PRIMARY KEY (Id),
    CONSTRAINT UQ_SheetDef UNIQUE (TemplateVersionId, Code),
    CONSTRAINT FK_SheetDef_TV FOREIGN KEY (TemplateVersionId) REFERENCES cfg.TemplateVersion (Id)
);
GO

CREATE TABLE cfg.TableDef
(
    Id             int           IDENTITY(1,1) NOT NULL,
    SheetDefId     int           NOT NULL,
    Code           nvarchar(64)  NOT NULL,
    NameL10n       nvarchar(max) NOT NULL,
    Ordinal        int           NOT NULL,
    LayoutKind     tinyint       NOT NULL,   -- TableLayoutKind
    RowMode        tinyint       NOT NULL,   -- TableRowMode
    MaxDynamicRows int           NULL,
    HeaderStyleId  int           NULL,
    -- Фізична модель зберігання комірок цієї таблиці (D-21): перехід на гібрид
    -- вибірковий, а не глобальний.
    StorageMode    tinyint       NOT NULL CONSTRAINT DF_TableDef_Storage DEFAULT(0),
    IsDeleted      bit           NOT NULL CONSTRAINT DF_TableDef_Del DEFAULT(0),
    DeletedAt      datetime2(3)  NULL,
    DeletedByUserId int          NULL,
    CONSTRAINT PK_TableDef PRIMARY KEY (Id),
    CONSTRAINT UQ_TableDef UNIQUE (SheetDefId, Code),
    CONSTRAINT FK_TableDef_Sheet FOREIGN KEY (SheetDefId) REFERENCES cfg.SheetDef (Id),
    CONSTRAINT CK_TableDef_MaxRows CHECK (RowMode = 0 OR MaxDynamicRows IS NULL OR MaxDynamicRows > 0)
);
GO

CREATE TABLE cfg.ColumnDef
(
    Id                   int           IDENTITY(1,1) NOT NULL,
    TableDefId           int           NOT NULL,
    Code                 nvarchar(64)  NOT NULL,
    HeaderL10n           nvarchar(max) NOT NULL,
    Ordinal              int           NOT NULL,
    DataType             tinyint       NOT NULL,   -- CellDataType
    Precision            tinyint       NULL,
    Scale                tinyint       NULL,
    IsReadOnly           bit           NOT NULL CONSTRAINT DF_ColumnDef_RO   DEFAULT(0),
    IsRequired           bit           NOT NULL CONSTRAINT DF_ColumnDef_Req  DEFAULT(0),
    IsHidden             bit           NOT NULL CONSTRAINT DF_ColumnDef_Hid  DEFAULT(0),
    IsMonthColumn        bit           NOT NULL CONSTRAINT DF_ColumnDef_Mon  DEFAULT(0),
    MonthNumber          tinyint       NULL,
    DefaultValue         nvarchar(400) NULL,
    DisplayFormat        nvarchar(50)  NULL,
    LookupRegistryDefId  int           NULL,
    LookupFilter         nvarchar(500) NULL,
    CascadeFromColumnId  int           NULL,
    UnitId               int           NULL,       -- одиниця зберігання значень колонки (ФВ-16.1)
    IsBusinessKey        bit           NOT NULL CONSTRAINT DF_ColumnDef_BK  DEFAULT(0),
    IsScopeField         bit           NOT NULL CONSTRAINT DF_ColumnDef_Sc  DEFAULT(0),
    IsIndexed            bit           NOT NULL CONSTRAINT DF_ColumnDef_Ix  DEFAULT(0),
    StyleId              int           NULL,
    IsDeleted            bit           NOT NULL CONSTRAINT DF_ColumnDef_Del DEFAULT(0),
    DeletedAt            datetime2(3)  NULL,
    DeletedByUserId      int           NULL,
    CONSTRAINT PK_ColumnDef PRIMARY KEY (Id),
    CONSTRAINT UQ_ColumnDef UNIQUE (TableDefId, Code),
    -- Ключ під складений FK із doc.CellValue. EF Core його сам не виведе —
    -- створюємо явно (ТЗ §13.5 п.3).
    CONSTRAINT UQ_ColumnDef_ForFk UNIQUE (TableDefId, Id),
    CONSTRAINT FK_ColumnDef_Table FOREIGN KEY (TableDefId) REFERENCES cfg.TableDef (Id),
    CONSTRAINT FK_ColumnDef_Cascade FOREIGN KEY (CascadeFromColumnId) REFERENCES cfg.ColumnDef (Id),
    -- FK_ColumnDef_Unit (UnitId → uom.Unit) — ALTER TABLE після uom.Unit.
    CONSTRAINT CK_ColumnDef_Month CHECK (IsMonthColumn = 0 OR MonthNumber BETWEEN 1 AND 12),
    CONSTRAINT CK_ColumnDef_Lookup CHECK (DataType <> 5 OR LookupRegistryDefId IS NOT NULL)
);
GO

CREATE TABLE cfg.RowDef
(
    Id              int           IDENTITY(1,1) NOT NULL,
    TableDefId      int           NOT NULL,
    RowKey          nvarchar(100) NOT NULL,   -- стабільна ідентичність, НЕ Ordinal
    Ordinal         int           NOT NULL,   -- лише порядок відображення
    LabelL10n       nvarchar(max) NOT NULL,
    RowKind         tinyint       NOT NULL,   -- RowKind
    ParentRowDefId  int           NULL,
    IsReadOnly      bit           NOT NULL CONSTRAINT DF_RowDef_RO  DEFAULT(0),
    StyleId         int           NULL,
    IsDeleted       bit           NOT NULL CONSTRAINT DF_RowDef_Del DEFAULT(0),
    DeletedAt       datetime2(3)  NULL,
    DeletedByUserId int           NULL,
    CONSTRAINT PK_RowDef PRIMARY KEY (Id),
    CONSTRAINT UQ_RowDef UNIQUE (TableDefId, RowKey),
    CONSTRAINT FK_RowDef_Table FOREIGN KEY (TableDefId) REFERENCES cfg.TableDef (Id),
    CONSTRAINT FK_RowDef_Parent FOREIGN KEY (ParentRowDefId) REFERENCES cfg.RowDef (Id)
);
GO

CREATE TABLE cfg.StyleDef
(
    Id                int           IDENTITY(1,1) NOT NULL,
    TemplateVersionId int           NOT NULL,
    Code              nvarchar(64)  NOT NULL,
    FontName          nvarchar(64)  NULL,
    FontSize          decimal(4,1)  NULL,
    IsBold            bit           NOT NULL CONSTRAINT DF_Style_Bold DEFAULT(0),
    IsItalic          bit           NOT NULL CONSTRAINT DF_Style_Ital DEFAULT(0),
    ForegroundArgb    int           NULL,
    BackgroundArgb    int           NULL,
    BorderJson        nvarchar(500) NULL,
    HorizontalAlign   tinyint       NULL,
    VerticalAlign     tinyint       NULL,
    WrapText          bit           NOT NULL CONSTRAINT DF_Style_Wrap DEFAULT(0),
    NumberFormat      nvarchar(50)  NULL,
    CONSTRAINT PK_StyleDef PRIMARY KEY (Id),
    CONSTRAINT UQ_StyleDef UNIQUE (TemplateVersionId, Code),
    CONSTRAINT FK_StyleDef_TV FOREIGN KEY (TemplateVersionId) REFERENCES cfg.TemplateVersion (Id)
);
GO

CREATE TABLE cfg.FormulaDef
(
    Id            int            IDENTITY(1,1) NOT NULL,
    TableDefId    int            NOT NULL,
    Scope         tinyint        NOT NULL,   -- FormulaScope
    ColumnDefId   int            NULL,
    RowDefId      int            NULL,
    Dialect       tinyint        NOT NULL CONSTRAINT DF_Formula_Dialect DEFAULT(0),
    Expression    nvarchar(2000) NOT NULL,
    -- Топологічна сортовка; обчислюється при Publish, не в рантаймі (ФВ-9.4)
    EvaluationOrder int          NOT NULL CONSTRAINT DF_Formula_Order DEFAULT(0),
    IsCrossSheet  bit            NOT NULL CONSTRAINT DF_Formula_Cross DEFAULT(0),
    IsSnapshot    bit            NOT NULL CONSTRAINT DF_Formula_Snap  DEFAULT(0),
    IsDeleted     bit            NOT NULL CONSTRAINT DF_Formula_Del   DEFAULT(0),
    CONSTRAINT PK_FormulaDef PRIMARY KEY (Id),
    CONSTRAINT FK_Formula_Table  FOREIGN KEY (TableDefId)  REFERENCES cfg.TableDef (Id),
    CONSTRAINT FK_Formula_Column FOREIGN KEY (ColumnDefId) REFERENCES cfg.ColumnDef (Id),
    CONSTRAINT FK_Formula_Row    FOREIGN KEY (RowDefId)    REFERENCES cfg.RowDef (Id),
    CONSTRAINT CK_Formula_Scope CHECK
        ((Scope = 0 AND ColumnDefId IS NOT NULL) OR
         (Scope = 1 AND RowDefId    IS NOT NULL) OR
         (Scope = 2 AND ColumnDefId IS NOT NULL AND RowDefId IS NOT NULL))
);
GO

-- До якої таблиці належить формула, без її тексту: позначки застарілості
-- питають це для кожної формули, що читає довідник.
CREATE INDEX IX_FormulaDef_Table
    ON cfg.FormulaDef (TableDefId) INCLUDE (IsDeleted);
GO

-- Формула рядка: звіт питає для комірки, чи її рядок є підсумком (rpt.fn_TotalRows). Міграція FD01.
CREATE INDEX IX_FormulaDef_Row
    ON cfg.FormulaDef (RowDefId) INCLUDE (TableDefId, IsDeleted) WHERE RowDefId IS NOT NULL;
GO

-- Розкритий граф залежностей. Діапазонів у рантаймі не існує: вони
-- матеріалізуються у список RowKey на момент Publish (B03 §4).
CREATE TABLE cfg.FormulaDependency
(
    Id            bigint         IDENTITY(1,1) NOT NULL,
    SourceKind    tinyint        NOT NULL,   -- 0 Formula, 1 CalculationBinding
    FormulaDefId  int            NULL,
    BindingId     int            NULL,
    DependsOnKind tinyint        NOT NULL,   -- 0 Cell, 1 Header, 2 Registry, 3 CrossPeriod, 4 CrossProject
    TableDefId    int            NULL,
    RowKey        nvarchar(100)  NULL,       -- КОНКРЕТНИЙ рядок, не діапазон
    ColumnDefId   int            NULL,
    FilterJson    nvarchar(max)  NULL,       -- предикат для RowMode = Dynamic (B03 §4.3)
    PeriodOffset  smallint       NULL,       -- [Period:-1] → -1
    SortOrder     int            NOT NULL,
    CONSTRAINT PK_FormulaDependency PRIMARY KEY (Id),
    CONSTRAINT FK_FDep_Formula FOREIGN KEY (FormulaDefId) REFERENCES cfg.FormulaDef (Id),
    CONSTRAINT CK_FDep_Source CHECK
        ((SourceKind = 0 AND FormulaDefId IS NOT NULL) OR
         (SourceKind = 1 AND BindingId    IS NOT NULL))
);
GO

-- Зворотний індекс: «які формули залежать від цієї комірки» — основа
-- інкрементного перерахунку.
CREATE INDEX IX_FormulaDependency_Reverse
    ON cfg.FormulaDependency (TableDefId, RowKey, ColumnDefId)
    INCLUDE (FormulaDefId, BindingId) ON [INDEXES];
GO

-- Граф версії (ListFormulaDependenciesAsync, кожен прогін формул ≈ кожне
-- автозбереження) з'єднується за FormulaDefId; FK-конвенцію вимкнено, тож без
-- цього індексу кожен прогін сканував графи всіх опублікованих версій (F4-02).
-- Покривний: запит бере рядок цілком.
CREATE INDEX IX_FormulaDependency_Formula
    ON cfg.FormulaDependency (FormulaDefId, SortOrder)
    INCLUDE (SourceKind, BindingId, DependsOnKind, TableDefId, RowKey, ColumnDefId,
             FilterJson, PeriodOffset) ON [INDEXES];
GO

CREATE TABLE cfg.ValidationRule
(
    Id           int            IDENTITY(1,1) NOT NULL,
    TableDefId   int            NOT NULL,
    Code         nvarchar(64)   NOT NULL,
    Severity     tinyint        NOT NULL,   -- ValidationSeverity
    Scope        tinyint        NOT NULL,   -- 0 Cell, 1 Row, 2 Table, 3 Document
    ColumnDefId  int            NULL,
    Expression   nvarchar(2000) NOT NULL,
    MessageL10n  nvarchar(max)  NOT NULL,
    IsActive     bit            NOT NULL CONSTRAINT DF_VRule_Active DEFAULT(1),
    CONSTRAINT PK_ValidationRule PRIMARY KEY (Id),
    CONSTRAINT UQ_ValidationRule UNIQUE (TableDefId, Code),
    CONSTRAINT FK_VRule_Table  FOREIGN KEY (TableDefId)  REFERENCES cfg.TableDef (Id),
    CONSTRAINT FK_VRule_Column FOREIGN KEY (ColumnDefId) REFERENCES cfg.ColumnDef (Id)
);
GO

CREATE TABLE cfg.TableRelationDef
(
    Id              int           IDENTITY(1,1) NOT NULL,
    Code            nvarchar(64)  NOT NULL,
    SourceTableDefId int          NOT NULL,
    TargetTableDefId int          NOT NULL,
    RelationKind    tinyint       NOT NULL,   -- TableRelationKind
    MatchJson       nvarchar(max) NOT NULL,   -- як зіставляються рядки
    MapJson         nvarchar(max) NULL,       -- які колонки на які
    OnSourceChange  tinyint       NOT NULL CONSTRAINT DF_Rel_OnChange DEFAULT(0), -- 0 Recalc, 1 Warn, 2 Block
    IsActive        bit           NOT NULL CONSTRAINT DF_Rel_Active DEFAULT(1),
    CONSTRAINT PK_TableRelationDef PRIMARY KEY (Id),
    CONSTRAINT UQ_TableRelationDef UNIQUE (Code),
    CONSTRAINT FK_Rel_Source FOREIGN KEY (SourceTableDefId) REFERENCES cfg.TableDef (Id),
    CONSTRAINT FK_Rel_Target FOREIGN KEY (TargetTableDefId) REFERENCES cfg.TableDef (Id),
    CONSTRAINT CK_Rel_NotSelf CHECK (SourceTableDefId <> TargetTableDefId)
);
GO

-- Заміна кнопки Protect: який аркуш/таблиця в якому періоді доступні (ФВ-2.15)
CREATE TABLE cfg.PeriodAccessRuleDef
(
    Id                int          IDENTITY(1,1) NOT NULL,
    TemplateVersionId int          NOT NULL,
    SheetDefId        int          NULL,
    TableDefId        int          NULL,
    RoleId            int          NULL,       -- NULL = для всіх ролей
    -- Вид правила (ФВ-2.15). Шість, а не один: чинне рішення має шість
    -- механізмів захисту, і перенос лише одного лишав ФВ-5.20 без основи.
    RuleKind          tinyint      NOT NULL CONSTRAINT DF_PAR_Kind DEFAULT(2),
                                            -- 0 AlwaysReadOnly, 1 HeaderRows,
                                            -- 2 EditablePeriodOnly, 3 RelativeWindow,
                                            -- 4 SourceWindow, 5 Expression
    RowKind           tinyint      NULL,       -- вид рядків; NULL = усі
    FromSequence      tinyint      NULL,       -- 1..12 для Monthly; NULL = без обмеження
    ToSequence        tinyint      NULL,
    SourceColumnDefId int          NULL,       -- SourceWindow: звідки брати запис довідника
    RelativeOffset    smallint     NULL,       -- RelativeWindow: ±N періодів від поточного
    ConditionExpr     nvarchar(1000) NULL,     -- Expression: булевий вираз діалекту шаблонів
    OnOutOfWindow     tinyint      NOT NULL,   -- OutOfWindowBehavior
    CONSTRAINT PK_PeriodAccessRuleDef PRIMARY KEY (Id),
    CONSTRAINT FK_PAR_TV    FOREIGN KEY (TemplateVersionId) REFERENCES cfg.TemplateVersion (Id),
    CONSTRAINT FK_PAR_Sheet FOREIGN KEY (SheetDefId) REFERENCES cfg.SheetDef (Id),
    CONSTRAINT FK_PAR_Table FOREIGN KEY (TableDefId) REFERENCES cfg.TableDef (Id),
    CONSTRAINT FK_PAR_SourceColumn FOREIGN KEY (SourceColumnDefId) REFERENCES cfg.ColumnDef (Id),
    CONSTRAINT CK_PAR_Target CHECK (SheetDefId IS NOT NULL OR TableDefId IS NOT NULL),
    CONSTRAINT CK_PAR_Range  CHECK (FromSequence IS NULL OR ToSequence IS NULL OR FromSequence <= ToSequence),
    -- Обов'язковий параметр на кожен вид. Правило SourceWindow без
    -- колонки-джерела не блокує нічого і виглядає працездатним.
    CONSTRAINT CK_PAR_Kind CHECK (
        (RuleKind = 4 AND SourceColumnDefId IS NOT NULL) OR
        (RuleKind = 3 AND RelativeOffset    IS NOT NULL) OR
        (RuleKind = 5 AND ConditionExpr     IS NOT NULL) OR
         RuleKind IN (0, 1, 2))
);
GO

CREATE TABLE cfg.SheetGroupRule
(
    Id                int          IDENTITY(1,1) NOT NULL,
    TemplateVersionId int          NOT NULL,
    SheetGroup        nvarchar(64) NOT NULL,
    RuleKind          tinyint      NOT NULL,   -- 0 RequiresAll, 1 RequiresOne, 2 Excludes
    TargetGroup       nvarchar(64) NULL,
    CONSTRAINT PK_SheetGroupRule PRIMARY KEY (Id),
    CONSTRAINT FK_SGR_TV FOREIGN KEY (TemplateVersionId) REFERENCES cfg.TemplateVersion (Id)
);
GO

CREATE TABLE cfg.RegistryDef
(
    Id               int           IDENTITY(1,1) NOT NULL,
    Code             nvarchar(64)  NOT NULL,
    NameL10n         nvarchar(max) NOT NULL,
    IsTemporal       bit           NOT NULL CONSTRAINT DF_RegDef_Temp DEFAULT(0),
    SourceKind       tinyint       NOT NULL CONSTRAINT DF_RegDef_Src  DEFAULT(2), -- RegistrySourceKind
    -- Ревізія даних: без неї кеш списків або застаріває після синку, або
    -- потребує інвалідації між інстансами (П-6).
    DataRevision     int           NOT NULL CONSTRAINT DF_RegDef_Rev  DEFAULT(0),
    DefinitionVersion int          NOT NULL CONSTRAINT DF_RegDef_Ver  DEFAULT(1),
    IsActive         bit           NOT NULL CONSTRAINT DF_RegDef_Act  DEFAULT(1),
    -- RK02 (D-157): 0 Manual, 1 Auto — код запису «E» + 9 цифр
    -- dic.RegistryEntryCodeSeq. Задається лише при створенні довідника.
    CodeMode         tinyint       NOT NULL CONSTRAINT DF_RegDef_CodeMode DEFAULT(0),
    -- RK02 (D-163): момент останнього зростання DataRevision. Ставить
    -- UnitOfWork, а не обробники; NULL — даних не змінювали після міграції.
    -- Свіжість результату розрахунку порівнює його з початком прогону.
    DataChangedAt    datetime2(3)  NULL,
    CONSTRAINT PK_RegistryDef PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryDef UNIQUE (Code)
);
GO

CREATE TABLE cfg.RegistryFieldDef
(
    Id             int           IDENTITY(1,1) NOT NULL,
    RegistryDefId  int           NOT NULL,
    Code           nvarchar(64)  NOT NULL,
    NameL10n       nvarchar(max) NOT NULL,
    DataType       tinyint       NOT NULL,   -- CellDataType
    Ordinal        int           NOT NULL,
    IsRequired     bit           NOT NULL CONSTRAINT DF_RegField_Req DEFAULT(0),
    IsKey          bit           NOT NULL CONSTRAINT DF_RegField_Key DEFAULT(0),
    UnitId         int           NULL,       -- одиниця поля (ФВ-16.1)
    RefRegistryDefId int         NULL,       -- вкладений реєстр / M:N
    -- RK02 (D-155): композиція — ознака Lookup-поля; обидва задаються лише
    -- при створенні поля.
    RelationKind   tinyint       NOT NULL CONSTRAINT DF_RegField_Rel   DEFAULT(0), -- 0 Reference, 1 Composition
    OnParentDelete tinyint       NOT NULL CONSTRAINT DF_RegField_OnDel DEFAULT(0), -- 0 Restrict, 1 Cascade
    CONSTRAINT PK_RegistryFieldDef PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryFieldDef UNIQUE (RegistryDefId, Code),
    CONSTRAINT FK_RegField_Reg  FOREIGN KEY (RegistryDefId)    REFERENCES cfg.RegistryDef (Id),
    CONSTRAINT FK_RegField_Ref  FOREIGN KEY (RefRegistryDefId) REFERENCES cfg.RegistryDef (Id),
    -- FK_RegField_Unit (UnitId → uom.Unit) — ALTER TABLE після uom.Unit.
    CONSTRAINT CK_RegField_Rel CHECK (RelationKind BETWEEN 0 AND 1 AND OnParentDelete BETWEEN 0 AND 1),
    -- ⛔ Композиція лише на полі Lookup (DataType = 5): база тримає інваріант і
    -- для вставок повз домен — інакше «частиною батька» ставало б поле, в
    -- якому батька немає.
    CONSTRAINT CK_RegField_Composition CHECK (RelationKind = 0 OR DataType = 5)
);
GO

-- Правила цілісності довідника (ФВ-8.12, директива №06 H-10).
-- ⛔ Видів рівно ЧОТИРИ. П'ятим у reference/design/07 §340 стояв
-- ValidityWindow, і його тут немає навмисно: вікно чинності — це поля
-- ValidFrom/ValidTo самого запису (ФВ-8.5), а не правило. Два джерела істини
-- про чинність розійшлися б мовчки — рівно на межі вікна.
CREATE TABLE cfg.RegistryRuleDef
(
    Id             int           IDENTITY(1,1) NOT NULL,
    RegistryDefId  int           NOT NULL,
    Code           nvarchar(64)  NOT NULL,
    RuleKind       tinyint       NOT NULL,   -- RegistryRuleKind: 0 RequiredWhen … 3 CrossRegistry
    Expression     nvarchar(4000) NOT NULL,
    Severity       tinyint       NOT NULL,   -- ValidationSeverity
    MessageL10n    nvarchar(max) NOT NULL,
    ParametersJson nvarchar(max) NULL,       -- поле, група унікальності, цільовий довідник
    IsActive       bit           NOT NULL CONSTRAINT DF_RegRule_Act DEFAULT(1),
    CONSTRAINT PK_RegistryRuleDef PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryRuleDef UNIQUE (RegistryDefId, Code),
    CONSTRAINT FK_RegRule_Registry FOREIGN KEY (RegistryDefId) REFERENCES cfg.RegistryDef (Id),
    -- Перелік закритий на рівні бази: вид поза ним дає правило, якого рушій
    -- не знає — воно не спрацьовує ніколи і виглядає при цьому налаштованим.
    CONSTRAINT CK_RegRule_Kind CHECK (RuleKind BETWEEN 0 AND 3)
);
GO

-- Чернетка опису довідника (BE-24 крок 2, міграція BE24RegistryDefinitionDraft):
-- поля й правила, ще не застосовані до cfg.RegistryDef. Одна на довідник;
-- публікація (право Registry.Publish) застосовує її і видаляє рядок.
CREATE TABLE cfg.RegistryDefinitionDraft
(
    RegistryDefId         int            NOT NULL,
    BaseDefinitionVersion int            NOT NULL,
    ContentJson           nvarchar(max)  NOT NULL,
    Reason                nvarchar(1000) NOT NULL,
    UpdatedByUserId       int            NOT NULL,
    UpdatedAt             datetime2(3)   NOT NULL,
    RowVersion            rowversion     NOT NULL,
    CONSTRAINT PK_RegistryDefinitionDraft PRIMARY KEY (RegistryDefId),
    CONSTRAINT FK_RegDraft_Registry FOREIGN KEY (RegistryDefId) REFERENCES cfg.RegistryDef (Id)
);
GO

-- Складені ключі довідника (FEATURE-REGISTRY-TABLES §3.2, §4.1, міграція
-- RK01RegistryKeys): упорядкований набір 1–8 полів, комбінація значень яких
-- унікальна серед живих записів. Склад, IgnoreCase і IsPrimary після
-- створення не змінюються — інший ключ заводять новим, старий вимикають.
CREATE TABLE cfg.RegistryKeyDef
(
    Id              int           IDENTITY(1,1) NOT NULL,
    RegistryDefId   int           NOT NULL,
    Code            nvarchar(64)  NOT NULL,          -- EcrCode: PK, BY_LEGACY_ID
    NameL10n        nvarchar(max) NOT NULL,
    IsPrimary       bit           NOT NULL CONSTRAINT DF_RegKey_Pri  DEFAULT(0),
    IgnoreCase      bit           NOT NULL CONSTRAINT DF_RegKey_Case DEFAULT(1),
    IsActive        bit           NOT NULL CONSTRAINT DF_RegKey_Act  DEFAULT(1),
    CreatedAt       datetime2(3)  NOT NULL,
    CreatedByUserId int           NOT NULL,
    CONSTRAINT PK_RegistryKeyDef PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryKeyDef UNIQUE (RegistryDefId, Code),
    CONSTRAINT FK_RegKey_Def FOREIGN KEY (RegistryDefId) REFERENCES cfg.RegistryDef (Id)
);
GO

-- ⛔ Первинний ключ — рівно один АКТИВНИЙ на довідник: ним шукає REGFIND.
CREATE UNIQUE INDEX UX_RegistryKeyDef_Primary ON cfg.RegistryKeyDef (RegistryDefId)
    WHERE IsPrimary = 1 AND IsActive = 1;
GO

CREATE TABLE cfg.RegistryKeyField
(
    RegistryKeyDefId   int     NOT NULL,
    Ordinal            tinyint NOT NULL,              -- від 1; порядок = порядок аргументів REGFIND
    RegistryFieldDefId int     NOT NULL,
    CONSTRAINT PK_RegistryKeyField PRIMARY KEY (RegistryKeyDefId, Ordinal),
    CONSTRAINT UQ_RegistryKeyField_Field UNIQUE (RegistryKeyDefId, RegistryFieldDefId),
    CONSTRAINT FK_RegKeyField_Key   FOREIGN KEY (RegistryKeyDefId)   REFERENCES cfg.RegistryKeyDef (Id),
    CONSTRAINT FK_RegKeyField_Field FOREIGN KEY (RegistryFieldDefId) REFERENCES cfg.RegistryFieldDef (Id)
);
GO

-- Хто використовує довідник (FEATURE-REGISTRY-TABLES §3.2, міграція
-- RK04RegistryUseAndRunAsOf): формула шаблону, формула версії методології або
-- правило довідника читає довідник цілком чи одне його поле. Похідні дані —
-- публікація джерела переписує його ребра повністю. SourceId поліморфний, як
-- cfg.FormulaDependency.SourceKind, тому FK на джерело немає.
CREATE TABLE cfg.RegistryUse
(
    Id            bigint        IDENTITY(1,1) NOT NULL,
    SourceKind    tinyint       NOT NULL,   -- 0 TemplateFormula (FormulaDefId), 1 MethodologyVersion, 2 RegistryRule
    SourceId      int           NOT NULL,
    FormulaCode   nvarchar(64)  NULL,       -- код формули в межах версії методології (SourceKind = 1)
    RegistryDefId int           NOT NULL,
    FieldPath     nvarchar(400) NULL,       -- 'COMPONENT.MW'; NULL — довідник цілком (REGFIND/агрегат)
    CONSTRAINT PK_RegistryUse PRIMARY KEY (Id),
    -- Вид закритий: ребро невідомого виду не прочитав би жоден споживач
    -- («Де використано», завантажувач знімка), і довідник виглядав би невикористаним.
    CONSTRAINT CK_RegUse_Kind CHECK (SourceKind BETWEEN 0 AND 2),
    CONSTRAINT FK_RegUse_Def FOREIGN KEY (RegistryDefId) REFERENCES cfg.RegistryDef (Id)
);
GO

CREATE INDEX IX_RegistryUse_Registry ON cfg.RegistryUse (RegistryDefId)
    INCLUDE (SourceKind, SourceId, FormulaCode, FieldPath);
CREATE INDEX IX_RegistryUse_Source ON cfg.RegistryUse (SourceKind, SourceId);
GO

-- Профілі імпорту довідника (FEATURE-REGISTRY-TABLES §4.6, §8.6, міграція
-- RK05RegistryImportProfile; D-170): збережена RegistryImportSpec — аркуш,
-- орієнтація, рядки заголовка, цілі й відображення, — щоб наступна ревізія
-- HMB імпортувалась у два кліки. Вибір авторитетного стовпця-дубля (D-196,
-- "duplicateSources": {"CO": "Carbon_Monoxide"}) — частина SpecJson.
-- Код і довідник після створення не змінюються. RowVersion — If-Match для
-- зміни й видалення профілю (409 profileChanged, RT-18c).
CREATE TABLE cfg.RegistryImportProfile
(
    Id              int           IDENTITY(1,1) NOT NULL,
    RegistryDefId   int           NOT NULL,
    Code            nvarchar(64)  NOT NULL,
    NameL10n        nvarchar(max) NOT NULL,
    SpecJson        nvarchar(max) NOT NULL,   -- RegistryImportSpec, JSON-об'єкт
    UpdatedAt       datetime2(3)  NOT NULL,
    UpdatedByUserId int           NOT NULL,
    RowVersion      rowversion    NOT NULL,
    CONSTRAINT PK_RegistryImportProfile PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryImportProfile UNIQUE (RegistryDefId, Code),
    -- Синтаксис тримає й база: профіль, вставлений повз домен зі зламаним
    -- JSON, зламав би майстер імпорту тому, хто відкриє його наступним.
    CONSTRAINT CK_RegImpProfile_Json CHECK (ISJSON(SpecJson) = 1),
    CONSTRAINT FK_RegImpProfile_Def FOREIGN KEY (RegistryDefId) REFERENCES cfg.RegistryDef (Id)
);
GO

-- Ієрархічні довідники (NAE plan N1, міграція NAE1_HierarchicalRegistry). RegistryDef.IsHierarchical
-- вмикає дерево; рівні — cfg.RegistryLevelDef (1..6, порядок = глибина, пропустити можна лише
-- необов'язкові); запис несе dic.RegistryEntry.LevelId. Правила розміщення (порядок рівнів, цикли,
-- піддерево) перевіряє застосунок на свіжих даних під блокуванням рядка RegistryDef; база тримає
-- унікальність (RegistryDefId, Ordinal|Code) і FK. Ordinal >= 1 (а не 1..6): тимчасові «паркувальні»
-- ординали >6 дозволяють поміняти рівні місцями без порушення унікального індексу.
-- Індекси: IX_RegistryEntry_Parent (RegistryDefId, ParentEntryId) відфільтрований, покриваючий —
-- діти вузла, піддерево, перевірка FK_RegEntry_Parent (раніше без індексу); IX_RegistryEntry_Level —
-- «чи використовується рівень». Унікальність Code лишається в межах довідника (UQ_RegistryEntry).
CREATE TABLE cfg.RegistryLevelDef
(
    Id            int           IDENTITY(1,1) NOT NULL,
    RegistryDefId int           NOT NULL,
    Ordinal       int           NOT NULL,
    Code          nvarchar(64)  NOT NULL,
    NameL10n      nvarchar(max) NOT NULL,
    IsOptional    bit           NOT NULL CONSTRAINT DF_RegLevel_Opt DEFAULT (0),
    CONSTRAINT PK_RegistryLevelDef PRIMARY KEY (Id),
    CONSTRAINT CK_RegLevel_Ordinal CHECK (Ordinal >= 1),
    CONSTRAINT UQ_RegistryLevelDef_Ordinal UNIQUE (RegistryDefId, Ordinal),
    CONSTRAINT UQ_RegistryLevelDef_Code UNIQUE (RegistryDefId, Code),
    CONSTRAINT FK_RegLevel_Registry FOREIGN KEY (RegistryDefId) REFERENCES cfg.RegistryDef (Id)
);
ALTER TABLE cfg.RegistryDef ADD IsHierarchical bit NOT NULL CONSTRAINT DF_RegDef_Hier DEFAULT (0);
ALTER TABLE dic.RegistryEntry ADD LevelId int NULL
    CONSTRAINT FK_RegEntry_Level FOREIGN KEY REFERENCES cfg.RegistryLevelDef (Id);
CREATE INDEX IX_RegistryEntry_Parent ON dic.RegistryEntry (RegistryDefId, ParentEntryId)
    INCLUDE (Ordinal, Code, IsActive, IsDeleted, LevelId) WHERE ParentEntryId IS NOT NULL;
CREATE INDEX IX_RegistryEntry_Level ON dic.RegistryEntry (LevelId) WHERE LevelId IS NOT NULL;
GO

-- Дозволи (Permits, PM-02, міграція PRM01_Permits; FEATURE-REGISTRY-TABLES §3, §4.8).
-- Тип дозволу = реєстр шапки + упорядкований склад таблиць-реєстрів. Сам механізм
-- реєстрів (cfg.RegistryDef / RegistryFieldDef) НЕ змінюється: усе, чого полю
-- дозволу бракує, лежить у cfg.PermitFieldMeta. Каскад видалення в цій групі
-- один: колонки прив'язки зникають разом із прив'язкою; решта FK — NO ACTION.
CREATE TABLE cfg.PermitTypeDef
(
    Id                  int           IDENTITY(1,1) NOT NULL,
    Code                nvarchar(64)  NOT NULL,   -- ^[A-Za-z][A-Za-z0-9_]{0,63}$, не змінюється
    NameL10n            nvarchar(max) NOT NULL,
    Category            tinyint       NOT NULL,   -- 0 Air, 1 Water, 2 Waste, 3 Other
    HeaderRegistryDefId int           NOT NULL,   -- реєстр шапки дозволу
    Version             int           NOT NULL CONSTRAINT DF_PermitType_Ver DEFAULT(1),
    Status              tinyint       NOT NULL CONSTRAINT DF_PermitType_Status DEFAULT(0), -- 0 Draft, 1 Published; лише вгору
    PublishedAt         datetime2(3)  NULL,
    PublishedByUserId   int           NULL,
    RowVersion          rowversion    NOT NULL,   -- If-Match
    -- PM-03, міграція PRM02_PermitTypeDraft: чернетка визначення типу (таблиці, стовпці, списки, перевірки)
    -- одним JSON. Окремо від чернеток довідників: поле, якого ще немає, не має ключа для PermitFieldMeta.
    -- NULL — незавершених змін немає. Реєстри типу змінюються лише при публікації, однією транзакцією.
    DraftJson           nvarchar(max) NULL,
    UpdatedAt           datetime2(3)  NULL,       -- остання зміна чернетки чи публікація
    UpdatedByUserId     int           NULL,
    CONSTRAINT PK_PermitTypeDef PRIMARY KEY (Id),
    CONSTRAINT UQ_PermitTypeDef UNIQUE (Code),
    CONSTRAINT CK_PermitType_Category CHECK (Category BETWEEN 0 AND 3),
    CONSTRAINT CK_PermitType_Status CHECK (Status BETWEEN 0 AND 1),
    CONSTRAINT CK_PermitType_Published
        CHECK (Status <> 1 OR (PublishedAt IS NOT NULL AND PublishedByUserId IS NOT NULL)),
    CONSTRAINT FK_PermitType_HeaderReg FOREIGN KEY (HeaderRegistryDefId) REFERENCES cfg.RegistryDef (Id),
    CONSTRAINT FK_PermitType_PublishedBy FOREIGN KEY (PublishedByUserId) REFERENCES sec.[User] (Id),
    CONSTRAINT FK_PermitType_UpdatedBy FOREIGN KEY (UpdatedByUserId) REFERENCES sec.[User] (Id)
);
GO

-- Таблиця типу дозволу: реєстр, що її зберігає. Реєстр належить рівно одному
-- типу (UQ_PermitTypeTable_Registry).
CREATE TABLE cfg.PermitTypeTable
(
    Id              int           IDENTITY(1,1) NOT NULL,
    PermitTypeDefId int           NOT NULL,
    Code            nvarchar(64)  NOT NULL,
    NameL10n        nvarchar(max) NOT NULL,
    Ordinal         int           NOT NULL,
    RegistryDefId   int           NOT NULL,
    CONSTRAINT PK_PermitTypeTable PRIMARY KEY (Id),
    CONSTRAINT UQ_PermitTypeTable UNIQUE (PermitTypeDefId, Code),
    CONSTRAINT UQ_PermitTypeTable_Registry UNIQUE (RegistryDefId),
    CONSTRAINT FK_PermitTypeTable_Type FOREIGN KEY (PermitTypeDefId) REFERENCES cfg.PermitTypeDef (Id),
    CONSTRAINT FK_PermitTypeTable_Reg  FOREIGN KEY (RegistryDefId)   REFERENCES cfg.RegistryDef (Id)
);
GO

-- Надбудова дозволу над полем реєстру; ключ — саме поле. ListScope лише у
-- полів-переліків (NULL — поле без переліку): 0 SharedRegistry, 1 TypeOnly —
-- ListRegistryDefId; 2 SamePermitTable — ListSiblingTableCode.
CREATE TABLE cfg.PermitFieldMeta
(
    RegistryFieldDefId   int          NOT NULL,
    PermitTypeDefId      int          NOT NULL,
    GroupCode            nvarchar(64) NULL,
    Precision            tinyint      NULL,
    Scale                tinyint      NULL,
    ListScope            tinyint      NULL,
    ListRegistryDefId    int          NULL,
    ListSiblingTableCode nvarchar(64) NULL,
    CONSTRAINT PK_PermitFieldMeta PRIMARY KEY (RegistryFieldDefId),
    CONSTRAINT CK_PermitField_Scope CHECK (ListScope IS NULL OR ListScope BETWEEN 0 AND 2),
    CONSTRAINT CK_PermitField_List CHECK (
           (ListScope IS NULL AND ListRegistryDefId IS NULL AND ListSiblingTableCode IS NULL)
        OR (ListScope IS NOT NULL AND ListScope IN (0, 1) AND ListRegistryDefId IS NOT NULL AND ListSiblingTableCode IS NULL)
        OR (ListScope IS NOT NULL AND ListScope = 2 AND ListSiblingTableCode IS NOT NULL AND ListRegistryDefId IS NULL)),
    CONSTRAINT CK_PermitField_Num CHECK (
        (Precision IS NULL OR Precision BETWEEN 1 AND 38)
        AND (Scale IS NULL OR (Precision IS NOT NULL AND Scale <= Precision))),
    CONSTRAINT FK_PermitField_Field   FOREIGN KEY (RegistryFieldDefId) REFERENCES cfg.RegistryFieldDef (Id),
    CONSTRAINT FK_PermitField_Type    FOREIGN KEY (PermitTypeDefId)    REFERENCES cfg.PermitTypeDef (Id),
    CONSTRAINT FK_PermitField_ListReg FOREIGN KEY (ListRegistryDefId)  REFERENCES cfg.RegistryDef (Id)
);
CREATE INDEX IX_PermitFieldMeta_Type ON cfg.PermitFieldMeta (PermitTypeDefId);
GO

-- Прив'язка таблиці аркуша шаблону до таблиці типу дозволу. HeaderFieldDefId —
-- поле шапки версії шаблону (cfg.HeaderFieldDef), обов'язкове рівно для
-- SelectionRule = 1 (FromHeaderLookup).
CREATE TABLE cfg.PermitSheetBinding
(
    Id                int          IDENTITY(1,1) NOT NULL,
    Code              nvarchar(64) NOT NULL,
    TemplateVersionId int          NOT NULL,
    SheetTableDefId   int          NOT NULL,
    PermitTypeDefId   int          NOT NULL,
    PermitTypeTableId int          NOT NULL,
    Mode              tinyint      NOT NULL,      -- 0 Rows, 1 Formulas
    SelectionRule     tinyint      NOT NULL,      -- 0 ByFacilityPeriodEnd, 1 FromHeaderLookup
    HeaderFieldDefId  int          NULL,
    IsActive          bit          NOT NULL CONSTRAINT DF_PermitBinding_Act DEFAULT(1),
    RowVersion        rowversion   NOT NULL,      -- If-Match
    CONSTRAINT PK_PermitSheetBinding PRIMARY KEY (Id),
    CONSTRAINT UQ_PermitSheetBinding_Code UNIQUE (Code),
    CONSTRAINT UQ_PermitSheetBinding_Sheet UNIQUE (TemplateVersionId, SheetTableDefId),
    CONSTRAINT CK_PermitBinding_Mode CHECK (Mode BETWEEN 0 AND 1),
    CONSTRAINT CK_PermitBinding_Rule CHECK (SelectionRule BETWEEN 0 AND 1),
    CONSTRAINT CK_PermitBinding_Header CHECK (
        (SelectionRule = 1 AND HeaderFieldDefId IS NOT NULL)
        OR (SelectionRule <> 1 AND HeaderFieldDefId IS NULL)),
    CONSTRAINT FK_PermitBinding_TV     FOREIGN KEY (TemplateVersionId) REFERENCES cfg.TemplateVersion (Id),
    CONSTRAINT FK_PermitBinding_Sheet  FOREIGN KEY (SheetTableDefId)   REFERENCES cfg.TableDef (Id),
    CONSTRAINT FK_PermitBinding_Type   FOREIGN KEY (PermitTypeDefId)   REFERENCES cfg.PermitTypeDef (Id),
    CONSTRAINT FK_PermitBinding_Table  FOREIGN KEY (PermitTypeTableId) REFERENCES cfg.PermitTypeTable (Id),
    CONSTRAINT FK_PermitBinding_Header FOREIGN KEY (HeaderFieldDefId)  REFERENCES cfg.HeaderFieldDef (Id)
);
CREATE INDEX IX_PermitSheetBinding_Table ON cfg.PermitSheetBinding (PermitTypeTableId);
GO

-- Колонки прив'язки. Єдиний каскад групи: колонки не існують без прив'язки.
CREATE TABLE cfg.PermitSheetBindingColumn
(
    BindingId        int          NOT NULL,
    Role             tinyint      NOT NULL,      -- 0 RowKey, 1 Limit, 2 Info
    PermitFieldCode  nvarchar(64) NOT NULL,
    SheetColumnDefId int          NOT NULL,
    Ordinal          int          NOT NULL,
    CONSTRAINT PK_PermitSheetBindingColumn PRIMARY KEY (BindingId, PermitFieldCode),
    CONSTRAINT UQ_PermitBindCol_Column UNIQUE (BindingId, SheetColumnDefId),
    CONSTRAINT CK_PermitBindCol_Role CHECK (Role BETWEEN 0 AND 2),
    CONSTRAINT FK_PermitBindCol_Binding FOREIGN KEY (BindingId)
        REFERENCES cfg.PermitSheetBinding (Id) ON DELETE CASCADE,
    CONSTRAINT FK_PermitBindCol_Column  FOREIGN KEY (SheetColumnDefId) REFERENCES cfg.ColumnDef (Id)
);
GO

-- Групи типів дозволів (Permits, PRMG; міграція PRMG01_PermitGroups). Група - ціль Lookup через прихований
-- реєстр PRMG_<код> (RegistryDefId, без полів і записів); значення в комірці - id запису реєстру шапки PRM_<TYPE> типу
-- зі складу. Тип може бути в кількох групах. Використану групу видаляти не можна - лише деактивувати (IsActive = 0).
CREATE TABLE cfg.PermitGroup
(
    Id              int           IDENTITY(1,1) NOT NULL,
    Code            nvarchar(64)  NOT NULL,       -- не довше 59: PRMG_ + код вміщається в код довідника
    NameL10n        nvarchar(max) NOT NULL,
    DescriptionL10n nvarchar(max) NOT NULL,       -- JSON; '{}' - без опису
    RegistryDefId   int           NOT NULL,
    IsActive        bit           NOT NULL CONSTRAINT DF_PermitGroup_Act DEFAULT(1),
    Revision        int           NOT NULL CONSTRAINT DF_PermitGroup_Rev DEFAULT(0),  -- +1 при кожній зміні: рядок завжди змінюється, RowVersion оновлюється
    CreatedAt       datetime2(3)  NOT NULL,
    CreatedByUserId int           NOT NULL,
    UpdatedAt       datetime2(3)  NOT NULL,
    UpdatedByUserId int           NOT NULL,
    RowVersion      rowversion    NOT NULL,
    CONSTRAINT PK_PermitGroup PRIMARY KEY (Id),
    CONSTRAINT UQ_PermitGroup UNIQUE (Code),
    CONSTRAINT UQ_PermitGroup_Registry UNIQUE (RegistryDefId),
    CONSTRAINT FK_PermitGroup_Reg       FOREIGN KEY (RegistryDefId)   REFERENCES cfg.RegistryDef (Id),
    CONSTRAINT FK_PermitGroup_CreatedBy FOREIGN KEY (CreatedByUserId) REFERENCES sec.[User] (Id),
    CONSTRAINT FK_PermitGroup_UpdatedBy FOREIGN KEY (UpdatedByUserId) REFERENCES sec.[User] (Id)
);
GO

-- Склад групи. Усі FK - NO ACTION (правило ФВ-7.6): склад при видаленні групи прибирає сховище явно; опублікований тип не видаляється.
CREATE TABLE cfg.PermitGroupMember
(
    PermitGroupId   int NOT NULL,
    PermitTypeDefId int NOT NULL,
    Ordinal         int NOT NULL,
    CONSTRAINT PK_PermitGroupMember PRIMARY KEY (PermitGroupId, PermitTypeDefId),
    CONSTRAINT FK_PermitGroupMember_Group FOREIGN KEY (PermitGroupId) REFERENCES cfg.PermitGroup (Id),
    CONSTRAINT FK_PermitGroupMember_Type  FOREIGN KEY (PermitTypeDefId) REFERENCES cfg.PermitTypeDef (Id)
);
CREATE INDEX IX_PermitGroupMember_Type ON cfg.PermitGroupMember (PermitTypeDefId);
GO

-- Результат методології → колонка документа. Значення НЕ копіюється
-- у doc.CellValue: воно читається за посиланням (D-69, П-33).
CREATE TABLE cfg.CalculationBinding
(
    Id             int          IDENTITY(1,1) NOT NULL,
    TableDefId     int          NOT NULL,
    ColumnDefId    int          NOT NULL,
    MethodologyId  int          NOT NULL,
    OutputCode     nvarchar(64) NOT NULL,   -- який вихід методології
    MatchJson      nvarchar(max) NOT NULL,  -- як зіставити рядок документа з результатом
    IsActive       bit          NOT NULL CONSTRAINT DF_CalcBind_Act DEFAULT(1),
    CONSTRAINT PK_CalculationBinding PRIMARY KEY (Id),
    CONSTRAINT UQ_CalculationBinding UNIQUE (ColumnDefId, MethodologyId, OutputCode),
    CONSTRAINT FK_CalcBind_Table  FOREIGN KEY (TableDefId)  REFERENCES cfg.TableDef (Id),
    CONSTRAINT FK_CalcBind_Column FOREIGN KEY (ColumnDefId) REFERENCES cfg.ColumnDef (Id)
);
GO

-- R4: every read of the bindings of a few tables
CREATE INDEX IX_CalculationBinding_Table ON cfg.CalculationBinding (TableDefId)
    INCLUDE (IsActive, ColumnDefId, MethodologyId, OutputCode, MatchJson);
GO

-- R4: the bindings a sheet was approved with; one set per distinct content, never changed
CREATE TABLE cfg.ApprovedBindingSet
(
    Id          int        IDENTITY(1,1) NOT NULL,
    SheetDefId  int        NOT NULL,   -- no foreign key: a set outlives its documents
    ContentHash binary(32) NOT NULL,   -- SHA-256, ApprovedBindingSetSql
    CONSTRAINT PK_ApprovedBindingSet PRIMARY KEY (Id),
    CONSTRAINT UQ_ApprovedBindingSet UNIQUE (SheetDefId, ContentHash)
);
GO

CREATE TABLE cfg.ApprovedBindingSetItem
(
    SetId         int           NOT NULL,
    BindingId     int           NOT NULL,   -- values of the approval, no foreign key to the live binding
    TableDefId    int           NOT NULL,
    ColumnDefId   int           NOT NULL,
    MethodologyId int           NOT NULL,
    OutputCode    nvarchar(64)  NOT NULL,
    MatchJson     nvarchar(max) NOT NULL,
    CONSTRAINT PK_ApprovedBindingSetItem PRIMARY KEY (SetId, BindingId),
    CONSTRAINT FK_ApprovedBindingSetItem_Set FOREIGN KEY (SetId) REFERENCES cfg.ApprovedBindingSet (Id)
);
GO

-- the report views ask for one table at a time
CREATE INDEX IX_ApprovedBindingSetItem_Table ON cfg.ApprovedBindingSetItem (TableDefId, SetId)
    INCLUDE (ColumnDefId, MethodologyId, OutputCode, MatchJson);
GO
```

---

<a id="uom"></a>
## 4. `uom` — одиниці вимірювання

```sql
CREATE TABLE uom.Dimension
(
    Id                     tinyint       NOT NULL,
    Code                   nvarchar(64)  NOT NULL,
    NameL10n               nvarchar(max) NOT NULL,
    BaseUnitId             int           NULL,     -- FK додається після uom.Unit
    IsDerived              bit           NOT NULL CONSTRAINT DF_Dim_Derived DEFAULT(0),
    NumeratorDimensionId   tinyint       NULL,
    DenominatorDimensionId tinyint       NULL,
    CONSTRAINT PK_Dimension PRIMARY KEY (Id),
    CONSTRAINT UQ_Dimension_Code UNIQUE (Code),
    CONSTRAINT FK_Dim_Num FOREIGN KEY (NumeratorDimensionId)   REFERENCES uom.Dimension (Id),
    CONSTRAINT FK_Dim_Den FOREIGN KEY (DenominatorDimensionId) REFERENCES uom.Dimension (Id),
    CONSTRAINT CK_Dim_Derived CHECK
        (IsDerived = 0 OR (NumeratorDimensionId IS NOT NULL AND DenominatorDimensionId IS NOT NULL))
);
GO

CREATE TABLE uom.Unit
(
    Id                int            IDENTITY(1,1) NOT NULL,
    Code              nvarchar(64)   NOT NULL,
    SymbolL10n        nvarchar(max)  NOT NULL,
    NameL10n          nvarchar(max)  NOT NULL,
    DimensionId       tinyint        NOT NULL,
    IsBase            bit            NOT NULL CONSTRAINT DF_Unit_Base DEFAULT(0),
    FactorToBase      decimal(38,18) NOT NULL CONSTRAINT DF_Unit_Factor DEFAULT(1),
    OffsetToBase      decimal(38,18) NOT NULL CONSTRAINT DF_Unit_Offset DEFAULT(0),
    NumeratorUnitId   int            NULL,
    DenominatorUnitId int            NULL,
    DisplayFormat     nvarchar(50)   NULL,
    IsActive          bit            NOT NULL CONSTRAINT DF_Unit_Active DEFAULT(1),
    CONSTRAINT PK_Unit PRIMARY KEY (Id),
    CONSTRAINT UQ_Unit_Code UNIQUE (Code),
    CONSTRAINT FK_Unit_Dim FOREIGN KEY (DimensionId)       REFERENCES uom.Dimension (Id),
    CONSTRAINT FK_Unit_Num FOREIGN KEY (NumeratorUnitId)   REFERENCES uom.Unit (Id),
    CONSTRAINT FK_Unit_Den FOREIGN KEY (DenominatorUnitId) REFERENCES uom.Unit (Id),
    CONSTRAINT CK_Unit_Factor CHECK (FactorToBase <> 0),
    CONSTRAINT CK_Unit_Base   CHECK (IsBase = 0 OR (FactorToBase = 1 AND OffsetToBase = 0))
);
GO

ALTER TABLE uom.Dimension
    ADD CONSTRAINT FK_Dim_BaseUnit FOREIGN KEY (BaseUnitId) REFERENCES uom.Unit (Id);
GO

-- HSE301 U1 (аудит C6 п.1), міграція U1UnitForeignKeys. До неї одиниця колонки
-- шаблону й поля довідника ключа не мала: видалення одиниці лишало висячий UnitId,
-- і першим його бачив перерахунок. ON DELETE NO ACTION, як у решти FK на uom.Unit.
-- ⛔ Міграція перед ADD CONSTRAINT перевіряє висячі UnitId і зупиняється THROW 50301
-- з переліком (operations-runbook.md §8.2), а не 547; тихого обнулення немає.
-- Індекс під FK_ColumnDef_Unit — IX_ColumnDef_UnitId (B-18); під FK_RegField_Unit
-- його немає навмисно: таблиця мала, перевірка ключа сканує її за мілісекунди.
ALTER TABLE cfg.ColumnDef
    ADD CONSTRAINT FK_ColumnDef_Unit FOREIGN KEY (UnitId) REFERENCES uom.Unit (Id);
GO

ALTER TABLE cfg.RegistryFieldDef
    ADD CONSTRAINT FK_RegField_Unit FOREIGN KEY (UnitId) REFERENCES uom.Unit (Id);
GO

CREATE UNIQUE INDEX UX_Unit_BasePerDimension
    ON uom.Unit (DimensionId) WHERE IsBase = 1;
GO

-- Явні конверсії: винятки і точні коефіцієнти. Контекстні коефіцієнти
-- (щільність, теплотворність) сюди НЕ потрапляють — вони належать
-- calc.MethodologyConstant (ФВ-16.5). Обмеження нижче робить це неможливим.
CREATE TABLE uom.Conversion
(
    Id         int            IDENTITY(1,1) NOT NULL,
    FromUnitId int            NOT NULL,
    ToUnitId   int            NOT NULL,
    Factor     decimal(38,18) NOT NULL,
    [Offset]   decimal(38,18) NOT NULL CONSTRAINT DF_Conv_Offset DEFAULT(0),
    Kind       tinyint        NOT NULL,   -- 0 Exact, 1 LegacyPinned
    Note       nvarchar(400)  NULL,
    CONSTRAINT PK_Conversion PRIMARY KEY (Id),
    CONSTRAINT UQ_Conversion UNIQUE (FromUnitId, ToUnitId),
    CONSTRAINT FK_Conv_From FOREIGN KEY (FromUnitId) REFERENCES uom.Unit (Id),
    CONSTRAINT FK_Conv_To   FOREIGN KEY (ToUnitId)   REFERENCES uom.Unit (Id),
    CONSTRAINT CK_Conv_NotSelf CHECK (FromUnitId <> ToUnitId),
    CONSTRAINT CK_Conv_Note    CHECK (Kind <> 1 OR Note IS NOT NULL)
);
GO

-- Заборона конверсій між різними розмірностями на рівні БД, а не «домовленості».
-- Це і є механізм, що не дає щільності пролізти в таблицю конверсій.
CREATE FUNCTION uom.fnSameDimension (@from int, @to int)
RETURNS bit
WITH SCHEMABINDING
AS
BEGIN
    DECLARE @r bit = 0;
    SELECT @r = CASE WHEN f.DimensionId = t.DimensionId THEN 1 ELSE 0 END
    FROM uom.Unit f CROSS JOIN uom.Unit t
    WHERE f.Id = @from AND t.Id = @to;
    RETURN ISNULL(@r, 0);
END;
GO

ALTER TABLE uom.Conversion
    ADD CONSTRAINT CK_Conv_SameDimension
        CHECK (uom.fnSameDimension(FromUnitId, ToUnitId) = 1);
GO
```

---

<a id="dic"></a>
## 5. `dic` — дані реєстрів

```sql
CREATE TABLE dic.RegistryEntry
(
    Id              int           IDENTITY(1,1) NOT NULL,
    RegistryDefId   int           NOT NULL,
    Code            nvarchar(100) NOT NULL,
    DisplayL10n     nvarchar(max) NOT NULL,
    ParentEntryId   int           NULL,       -- ієрархія / каскад
    -- Темпоральність (ФВ-8.5) — НАПІВІНТЕРВАЛ [ValidFrom, ValidTo):
    -- ValidFrom — перший чинний день, ValidTo — перший НЕчинний.
    -- ⛔ Запис, чинний увесь 2024 рік, має ValidTo = '2025-01-01', а не
    -- '2024-12-31'. Причина в джерелі: там ця межа datetime, і закрите
    -- подання змушувало зберігати «останню мить» 2024-12-31 23:59:59, слідом
    -- за якою в 24 рядках корпусу з'явилося 12:59:59 — те саме на вигляд і на
    -- 11 годин коротше (директива ПК-1 №05 §7, крок I.10).
    -- ⛔ Сентинелів 9999-02-20 / 9999-12-31 тут не буває: «без обмеження» — NULL.
    ValidFrom       date          NULL,
    ValidTo         date          NULL,
    Ordinal         int           NOT NULL CONSTRAINT DF_RegEntry_Ord DEFAULT(0),
    IsActive        bit           NOT NULL CONSTRAINT DF_RegEntry_Act DEFAULT(1),
    -- Фізично не видаляється, якщо на нього посилаються дані (ФВ-8.6)
    IsDeleted       bit           NOT NULL CONSTRAINT DF_RegEntry_Del DEFAULT(0),
    DeletedAt       datetime2(3)  NULL,
    DeletedByUserId int           NULL,
    CreatedAt       datetime2(3)  NOT NULL,
    CreatedByUserId int           NOT NULL,
    -- RK03 (D-158): автор ОСТАННЬОЇ зміни рядка; ставить UnitOfWork з ICurrentUser.
    -- NULL — невідомий (задача без автора, рядок до RK03).
    ChangedByUserId int           NULL,
    -- RK03 (D-158): системна історія — dic.RegistryEntryHistory нижче.
    -- datetime2(3), а не типовий 7 (D-68); HIDDEN — `SELECT *` їх не бачить.
    -- DEFAULT від SYSUTCDATETIME(): рядки, що були до RK03, отримують момент міграції
    -- (не 0001-01-01), тож «станом на» раніше за неї — порожньо (FEATURE-REGISTRY-TABLES §3.5).
    -- ⚠ Мінус 1 с навмисно: datetime2(7) → datetime2(3) округлює вгору, і ADD PERIOD
    -- на таблиці з рядками падав Msg 13542 «start of period … in the future» (CI, Linux).
    -- На нові рядки DEFAULT не впливає — GENERATED ALWAYS ставить час сам.
    PeriodStart     datetime2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL
        CONSTRAINT DF_RegEntry_PS DEFAULT DATEADD(second, -1, SYSUTCDATETIME()),
    PeriodEnd       datetime2(3)  GENERATED ALWAYS AS ROW END   HIDDEN NOT NULL
        CONSTRAINT DF_RegEntry_PE DEFAULT CONVERT(datetime2(3), '9999-12-31 23:59:59.999'),
    PERIOD FOR SYSTEM_TIME (PeriodStart, PeriodEnd),
    CONSTRAINT PK_RegistryEntry PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryEntry UNIQUE (RegistryDefId, Code),
    CONSTRAINT FK_RegEntry_Def    FOREIGN KEY (RegistryDefId) REFERENCES cfg.RegistryDef (Id),
    CONSTRAINT FK_RegEntry_Parent FOREIGN KEY (ParentEntryId) REFERENCES dic.RegistryEntry (Id),
    -- Строге `<`: межа виключна, тому ValidFrom = ValidTo — вікно з нуля днів,
    -- тобто запис, якого ніколи не видно в списку.
    CONSTRAINT CK_RegEntry_Period CHECK (ValidFrom IS NULL OR ValidTo IS NULL OR ValidFrom < ValidTo)
);
GO

CREATE INDEX IX_RegistryEntry_Lookup
    ON dic.RegistryEntry (RegistryDefId, IsActive, IsDeleted)
    INCLUDE (Code, Ordinal, ValidFrom, ValidTo) ON [INDEXES];
GO

-- RK02 (D-157): коди записів довідників із CodeMode = 1 (Auto) — «E» + 9 цифр
-- («E000012345»), бо EcrCode приймає лише латиницю, а природний ключ буває
-- кириличним. Одна на всі довідники: код унікальний лише в межах довідника,
-- а послідовність на кожен довідник вимагала б DDL від застосунку (D-66).
CREATE SEQUENCE dic.RegistryEntryCodeSeq AS bigint START WITH 1 INCREMENT BY 1;
GO

CREATE TABLE dic.RegistryValue
(
    Id                  bigint         IDENTITY(1,1) NOT NULL,
    RegistryEntryId     int            NOT NULL,
    RegistryFieldDefId  int            NOT NULL,
    ValueString         nvarchar(1000) NULL,
    ValueNumeric        decimal(34,16) NULL,
    ValueDate           datetime2(3)   NULL,
    ValueBool           bit            NULL,
    ValueRefEntryId     int            NULL,
    ValueUnitId         int            NULL,
    ChangedByUserId     int            NULL,        -- RK03: як у dic.RegistryEntry
    PeriodStart         datetime2(3)   GENERATED ALWAYS AS ROW START HIDDEN NOT NULL
        CONSTRAINT DF_RegValue_PS DEFAULT DATEADD(second, -1, SYSUTCDATETIME()),  -- як DF_RegEntry_PS
    PeriodEnd           datetime2(3)   GENERATED ALWAYS AS ROW END   HIDDEN NOT NULL
        CONSTRAINT DF_RegValue_PE DEFAULT CONVERT(datetime2(3), '9999-12-31 23:59:59.999'),
    PERIOD FOR SYSTEM_TIME (PeriodStart, PeriodEnd),
    CONSTRAINT PK_RegistryValue PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryValue UNIQUE (RegistryEntryId, RegistryFieldDefId),
    CONSTRAINT FK_RegValue_Entry FOREIGN KEY (RegistryEntryId)    REFERENCES dic.RegistryEntry (Id),
    CONSTRAINT FK_RegValue_Field FOREIGN KEY (RegistryFieldDefId) REFERENCES cfg.RegistryFieldDef (Id),
    CONSTRAINT FK_RegValue_Ref   FOREIGN KEY (ValueRefEntryId)    REFERENCES dic.RegistryEntry (Id),
    CONSTRAINT FK_RegValue_Unit  FOREIGN KEY (ValueUnitId)        REFERENCES uom.Unit (Id)
);
GO

-- RK03RegistryTemporalHistory (D-158, FEATURE-REGISTRY-TABLES §3.2, §3.6): системна
-- історія. Відтворення прогону читає довідники FOR SYSTEM_TIME AS OF
-- CalculationRun.RegistryAsOfUtc; історію пише база на КОЖНОМУ шляху запису.
-- ⚠ Історичні таблиці міграція не створює явно — їх створює сам SQL Server на
-- SET SYSTEM_VERSIONING = ON, у файловій групі за замовчуванням ([PRIMARY]).
-- DBA може створити їх заздалегідь у своїй групі (Sql/*.sql) саме такої форми.
-- ⛔ Над таблицями з історією не працюють TRUNCATE, DROP і ALTER колонок без
-- SYSTEM_VERSIONING = OFF; DELETE працює (рядок іде в історію). Відкат RK03
-- історичні таблиці не видаляє, а перейменовує (…_RK03Down_<мітка>, D-25).
CREATE TABLE dic.RegistryEntryHistory
(
    Id              int           NOT NULL,
    RegistryDefId   int           NOT NULL,
    Code            nvarchar(100) NOT NULL,
    DisplayL10n     nvarchar(max) NOT NULL,
    ParentEntryId   int           NULL,
    ValidFrom       date          NULL,
    ValidTo         date          NULL,
    Ordinal         int           NOT NULL,
    IsActive        bit           NOT NULL,
    IsDeleted       bit           NOT NULL,
    DeletedAt       datetime2(3)  NULL,
    DeletedByUserId int           NULL,
    CreatedAt       datetime2(3)  NOT NULL,
    CreatedByUserId int           NOT NULL,
    ChangedByUserId int           NULL,
    PeriodStart     datetime2(3)  NOT NULL,
    PeriodEnd       datetime2(3)  NOT NULL
);
CREATE CLUSTERED INDEX ix_RegistryEntryHistory ON dic.RegistryEntryHistory (PeriodEnd, PeriodStart);
ALTER TABLE dic.RegistryEntry SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dic.RegistryEntryHistory));
GO

CREATE TABLE dic.RegistryValueHistory
(
    Id                  bigint         NOT NULL,
    RegistryEntryId     int            NOT NULL,
    RegistryFieldDefId  int            NOT NULL,
    ValueString         nvarchar(1000) NULL,
    ValueNumeric        decimal(34,16) NULL,
    ValueDate           datetime2(3)   NULL,
    ValueBool           bit            NULL,
    ValueRefEntryId     int            NULL,
    ValueUnitId         int            NULL,
    ChangedByUserId     int            NULL,
    PeriodStart         datetime2(3)   NOT NULL,
    PeriodEnd           datetime2(3)   NOT NULL
);
CREATE CLUSTERED INDEX ix_RegistryValueHistory ON dic.RegistryValueHistory (PeriodEnd, PeriodStart);
ALTER TABLE dic.RegistryValue SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dic.RegistryValueHistory));
GO

-- Зв'язки M:N між записами реєстрів (напр. дозвіл ↔ забруднюючі речовини)
CREATE TABLE dic.RegistryEntryLink
(
    Id            bigint       IDENTITY(1,1) NOT NULL,
    LeftEntryId   int          NOT NULL,
    RightEntryId  int          NOT NULL,
    LinkKind      nvarchar(64) NOT NULL,
    PayloadJson   nvarchar(max) NULL,        -- параметри зв'язку (ліміт, коефіцієнт)
    CONSTRAINT PK_RegistryEntryLink PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryEntryLink UNIQUE (LeftEntryId, RightEntryId, LinkKind),
    CONSTRAINT FK_RegLink_Left  FOREIGN KEY (LeftEntryId)  REFERENCES dic.RegistryEntry (Id),
    CONSTRAINT FK_RegLink_Right FOREIGN KEY (RightEntryId) REFERENCES dic.RegistryEntry (Id)
);
GO

-- Зовнішні ідентифікатори: GUID зберігається ПІСЛЯ зіставлення за бізнес-ключем,
-- не замість нього — GUID не переживає перенесення між AF-серверами (ER-I-05).
CREATE TABLE dic.RegistryExternalKey
(
    Id              bigint        IDENTITY(1,1) NOT NULL,
    RegistryEntryId int           NOT NULL,
    DataSourceId    int           NOT NULL,
    ExternalId      nvarchar(200) NOT NULL,
    ExternalPath    nvarchar(400) NULL,
    LastSyncedAt    datetime2(3)  NULL,
    CONSTRAINT PK_RegistryExternalKey PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryExternalKey UNIQUE (DataSourceId, ExternalId),
    CONSTRAINT FK_RegExtKey_Entry FOREIGN KEY (RegistryEntryId) REFERENCES dic.RegistryEntry (Id)
);
GO

-- Похідні рядки унікальності складених ключів (FEATURE-REGISTRY-TABLES §3.2,
-- §4.2, міграція RK01RegistryKeys). Відтворювані дані (D-71): будує їх лише
-- служба ключів зі значень dic.RegistryValue. EAV не дає унікального індексу
-- на значеннях, тому унікальність тримає SHA-256 канонічного рядка (D-151):
-- фіксована довжина обходить межу 900 байт ключа індексу.
CREATE TABLE dic.RegistryEntryKey
(
    Id               bigint        IDENTITY(1,1) NOT NULL,
    RegistryEntryId  int           NOT NULL,
    RegistryKeyDefId int           NOT NULL,
    KeyHash          binary(32)    NOT NULL,          -- SHA-256 канонічного рядка (§4.2)
    KeyText          nvarchar(900) NOT NULL,          -- «1D-2 · 370 Winter» — для повідомлень
    -- ⛔ NOT NULL навмисно: ISNULL(ValidFrom, '0001-01-01'). Два NULL в
    -- унікальному індексі SQL Server вважає рівними; сентинел дає
    -- нетемпоральному довіднику повну унікальність.
    ValidFromKey     date          NOT NULL,
    ValidTo          date          NULL,              -- виключна межа, як у dic.RegistryEntry
    IsLive           bit           NOT NULL,          -- NOT IsDeleted запису
    CONSTRAINT PK_RegistryEntryKey PRIMARY KEY (Id),
    CONSTRAINT UQ_RegistryEntryKey_Entry UNIQUE (RegistryKeyDefId, RegistryEntryId),
    CONSTRAINT FK_RegEntryKey_Entry FOREIGN KEY (RegistryEntryId)  REFERENCES dic.RegistryEntry (Id),
    CONSTRAINT FK_RegEntryKey_Key   FOREIGN KEY (RegistryKeyDefId) REFERENCES cfg.RegistryKeyDef (Id)
);
GO

-- Гарантія бази: другий живий рядок із тим самим (ключ, хеш, початок вікна)
-- не вставляється; видалений запис (IsLive = 0) ключ звільняє. Для
-- темпорального довідника гарантія часткова — перетин вікон перевіряє служба
-- ключів під діапазонним блокуванням (§4.4).
CREATE UNIQUE INDEX UX_RegistryEntryKey_Live
    ON dic.RegistryEntryKey (RegistryKeyDefId, KeyHash, ValidFromKey)
    WHERE IsLive = 1 ON [INDEXES];
GO

CREATE INDEX IX_RegistryEntryKey_Hash
    ON dic.RegistryEntryKey (RegistryKeyDefId, KeyHash)
    INCLUDE (RegistryEntryId, ValidFromKey, ValidTo, IsLive) ON [INDEXES];
GO
```

---

<a id="doc"></a>
## 6. `doc` — документи і дані

```sql
CREATE TABLE doc.PeriodPolicy
(
    Id                   int          IDENTITY(1,1) NOT NULL,
    Code                 nvarchar(64) NOT NULL,
    OpenOffsetDays       int          NOT NULL CONSTRAINT DF_PP_Open  DEFAULT(0),
    GraceOffsetDays      int          NOT NULL CONSTRAINT DF_PP_Grace DEFAULT(15),
    HardCloseOffsetDays  int          NOT NULL CONSTRAINT DF_PP_Hard  DEFAULT(45),
    YearGraceOffsetDays  int          NOT NULL CONSTRAINT DF_PP_Year  DEFAULT(45),
    CONSTRAINT PK_PeriodPolicy PRIMARY KEY (Id),
    CONSTRAINT UQ_PeriodPolicy UNIQUE (Code),
    CONSTRAINT CK_PP_Order CHECK (GraceOffsetDays <= HardCloseOffsetDays)
);
GO

CREATE TABLE doc.Project
(
    Id                  int           IDENTITY(1,1) NOT NULL,
    Code                nvarchar(64)  NOT NULL,
    NameL10n            nvarchar(max) NOT NULL,
    PeriodStart         date          NOT NULL,
    PeriodEnd           date          NOT NULL,
    [Year]              smallint      NULL,        -- лише підпис для UI, не ідентичність
    TagsJson            nvarchar(500) NULL,
    TemplateVersionId   int           NOT NULL,
    PeriodKind          tinyint       NOT NULL,    -- PeriodKind
    PeriodPolicyId      int           NOT NULL,
    YearGraceOffsetDays int           NOT NULL CONSTRAINT DF_Project_YearGrace DEFAULT(45),
    -- Пояс майданчика: у ньому рахуються межі періодів, offsets і IsLateEdit (D-68).
    -- Значення — ІДЕНТИФІКАТОР IANA (N'Asia/Atyrau'), не Windows-ідентифікатор і не
    -- зсув: зсув міняється переходом на літній час, а збережене число — ні (H-13).
    -- ⛔ DEFAULT прибраний (D2-74). Він підставляв N'Central Asia Standard Time' —
    -- Windows-ідентифікатор, і робив це мовчки для будь-якої вставки, яка колонку
    -- не назвала. Пояс обов'язковий і видимий: вставка без нього має падати.
    TimeZoneId          nvarchar(64)  NOT NULL,
    -- Поточний період — НАША конфігурація, а не значення з AF (D-77)
    CurrentPeriodMode   tinyint       NOT NULL CONSTRAINT DF_Project_CPMode DEFAULT(0),
    CurrentPeriodId     int           NULL,
    CurrentPeriodPinnedReason nvarchar(400) NULL,
    CurrentPeriodChangedAt    datetime2(3) NULL,
    CurrentPeriodChangedByUserId int   NULL,
    ExternalSettingsJson nvarchar(max) NULL,       -- разове значення при створенні, не залежність
    Status              tinyint       NOT NULL,    -- ProjectStatus
    IsArchiving         bit           NOT NULL CONSTRAINT DF_Project_Arch DEFAULT(0),
    ClosedAt            datetime2(3)  NULL,
    ClosedByUserId      int           NULL,
    CONSTRAINT PK_Project PRIMARY KEY (Id),
    CONSTRAINT UQ_Project_Code UNIQUE (Code),
    CONSTRAINT FK_Project_TV     FOREIGN KEY (TemplateVersionId) REFERENCES cfg.TemplateVersion (Id),
    CONSTRAINT FK_Project_Policy FOREIGN KEY (PeriodPolicyId)    REFERENCES doc.PeriodPolicy (Id),
    CONSTRAINT CK_Project_Period CHECK (PeriodStart <= PeriodEnd),
    -- Груба сітка проти повернення Windows-ідентифікаторів і зсувів (D2-75).
    -- Точне правило — в домені (SiteTimeZone); база ловить два класи значень,
    -- які в цю колонку справді потрапляли: N'Central Asia Standard Time' (пробіли)
    -- і N'+05:00' / N'UTC+13' (+ або :). Жоден ідентифікатор IANA їх не містить.
    CONSTRAINT CK_Project_TzIana CHECK (LEN(TimeZoneId) > 0 AND TimeZoneId NOT LIKE N'%[ +:]%'),
    CONSTRAINT CK_Project_Pinned CHECK (CurrentPeriodMode <> 1 OR
        (CurrentPeriodId IS NOT NULL AND CurrentPeriodPinnedReason IS NOT NULL))
);
GO

CREATE TABLE doc.Period
(
    Id                int          IDENTITY(1,1) NOT NULL,
    ProjectId         int          NOT NULL,
    PeriodKey         int          NOT NULL,   -- Year*100 + Sequence (R-A6)
    Sequence          tinyint      NOT NULL,
    PeriodStart       date         NOT NULL,
    PeriodEnd         date         NOT NULL,
    State             tinyint      NOT NULL,   -- PeriodState; рахує PeriodStateJob, не запит
    -- Денормалізація обчислених меж — щоб перевірка доступу не рахувала offsets щоразу
    ComputedOpenAt    datetime2(3) NOT NULL,
    ComputedGraceAt   datetime2(3) NOT NULL,
    ComputedCloseAt   datetime2(3) NOT NULL,
    ReopenedUntil     datetime2(3) NULL,
    ReopenReason      nvarchar(400) NULL,
    StateChangedAt    datetime2(3) NOT NULL,
    CONSTRAINT PK_Period PRIMARY KEY (Id),
    CONSTRAINT UQ_Period UNIQUE (ProjectId, PeriodKey),
    CONSTRAINT FK_Period_Project FOREIGN KEY (ProjectId) REFERENCES doc.Project (Id),
    CONSTRAINT CK_Period_Range CHECK (PeriodStart <= PeriodEnd),
    -- 1..12 (D-108). Верхня межа НЕ довільна: партиційна функція перелічує
    -- межі як YYYY01..YYYY12, і Sequence = 13 мовчки ліг би в грудневу
    -- партицію та поїхав в архів разом із груднем. Monthly = 1..12,
    -- Quarterly = 1..4, Yearly = 1, Custom = до 12 періодів на рік.
    CONSTRAINT CK_Period_Seq   CHECK (Sequence BETWEEN 1 AND 12)
);
GO

ALTER TABLE doc.Project
    ADD CONSTRAINT FK_Project_CurrentPeriod FOREIGN KEY (CurrentPeriodId) REFERENCES doc.Period (Id);
GO

CREATE TABLE doc.Document
(
    Id                bigint        IDENTITY(1,1) NOT NULL,
    ProjectId         int           NOT NULL,
    BusinessKey       nvarchar(200) NOT NULL,   -- складається з колонок IsBusinessKey
    NameL10n          nvarchar(max) NULL,
    -- ⛔ Status тут НЕМАЄ (D-93): стан живе у wf.ApprovalState на аркуш×період
    CreatedAt         datetime2(3)  NOT NULL,
    CreatedByUserId   int           NOT NULL,
    ModifiedAt        datetime2(3)  NOT NULL,
    ModifiedByUserId  int           NOT NULL,
    RowVersion        rowversion    NOT NULL,
    CONSTRAINT PK_Document PRIMARY KEY (Id),
    CONSTRAINT UQ_Document UNIQUE (ProjectId, BusinessKey),
    CONSTRAINT FK_Document_Project FOREIGN KEY (ProjectId) REFERENCES doc.Project (Id)
);
GO

CREATE TABLE doc.DocumentSheet
(
    Id           bigint  IDENTITY(1,1) NOT NULL,
    DocumentId   bigint  NOT NULL,
    SheetDefId   int     NOT NULL,
    IsIncluded   bit     NOT NULL CONSTRAINT DF_DocSheet_Inc DEFAULT(1),
    CONSTRAINT PK_DocumentSheet PRIMARY KEY (Id),
    CONSTRAINT UQ_DocumentSheet UNIQUE (DocumentId, SheetDefId),
    CONSTRAINT FK_DocSheet_Doc   FOREIGN KEY (DocumentId) REFERENCES doc.Document (Id),
    CONSTRAINT FK_DocSheet_Sheet FOREIGN KEY (SheetDefId) REFERENCES cfg.SheetDef (Id)
);
GO

-- Партиціонується тією самою схемою, що й TableRow/CellValue — інакше
-- партиційний TRUNCATE при архівації до неї не застосовний (B02 §3.1).
CREATE TABLE doc.TableInstance
(
    PeriodKey    int        NOT NULL,
    Id           bigint     NOT NULL,   -- SEQUENCE doc.TableInstanceSeq
    DocumentId   bigint     NOT NULL,
    TableDefId   int        NOT NULL,
    CreatedAt    datetime2(3) NOT NULL,
    ModifiedAt   datetime2(3) NOT NULL,
    RowVersion   rowversion NOT NULL,
    CONSTRAINT PK_TableInstance PRIMARY KEY CLUSTERED (PeriodKey, Id) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT UQ_TableInstance UNIQUE (PeriodKey, DocumentId, TableDefId) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT FK_TableInstance_Doc   FOREIGN KEY (DocumentId) REFERENCES doc.Document (Id),
    CONSTRAINT FK_TableInstance_Table FOREIGN KEY (TableDefId) REFERENCES cfg.TableDef (Id)
) ON ps_ByPeriodKey(PeriodKey);
GO

CREATE SEQUENCE doc.TableInstanceSeq AS bigint START WITH 1 INCREMENT BY 1 CACHE 1000;
GO

-- Id із SEQUENCE, а не IDENTITY: значення потрібні ДО вставки, щоб завантажити
-- TableRow і CellValue одним проходом SqlBulkCopy (B02 §2.3).
CREATE SEQUENCE doc.TableRowSeq AS bigint START WITH 1 INCREMENT BY 1 CACHE 1000;
GO

CREATE TABLE doc.TableRow
(
    PeriodKey       int           NOT NULL,
    Id              bigint        NOT NULL,
    TableInstanceId bigint        NOT NULL,
    RowKey          nvarchar(100) NOT NULL,
    RowDefId        int           NULL,      -- для RowMode = Fixed
    Ordinal         int           NOT NULL,
    IsDeleted       bit           NOT NULL CONSTRAINT DF_TableRow_Del DEFAULT(0),
    -- Рядок посилається на запис реєстру, який перестав бути чинним у цьому
    -- періоді (ФВ-8.13, D-98). НЕ обчислюється при читанні зрізу — це вбило б
    -- бюджет 400 мс; ставиться нічною перевіркою інваріантів (ФВ-7.7) і
    -- перерахунком при зміні вікна дії запису реєстру.
    -- Читання не блокує, Submit блокує.
    IsOrphaned      bit           NOT NULL CONSTRAINT DF_TableRow_Orph DEFAULT(0),
    OrphanedAt      datetime2(3)  NULL,
    -- «Дотик» при зміні комірок. Без нього RowVersion не піднімається, і
    -- оптимістичне блокування тихо не працює (B04 §2.4).
    ModifiedAt      datetime2(3)  NOT NULL,
    RowVersion      rowversion    NOT NULL,
    CONSTRAINT PK_TableRow PRIMARY KEY CLUSTERED (PeriodKey, Id) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT UQ_TableRow_Key UNIQUE (PeriodKey, TableInstanceId, RowKey) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT FK_TableRow_Instance FOREIGN KEY (PeriodKey, TableInstanceId)
        REFERENCES doc.TableInstance (PeriodKey, Id),
    CONSTRAINT FK_TableRow_RowDef FOREIGN KEY (RowDefId) REFERENCES cfg.RowDef (Id)
) ON ps_ByPeriodKey(PeriodKey);
GO

-- ⚠ ОСНОВНИЙ ОБСЯГ: ~108 млн рядків на рік.
-- Некластерних індексів немає жодного: усі альтернативні доступи йдуть через
-- doc.DocumentIndexValue. Ширший ключ у некластерному індексі коштував би
-- більше, ніж дає.
CREATE TABLE doc.CellValue
(
    PeriodKey            int            NOT NULL,
    TableRowId           bigint         NOT NULL,
    ColumnDefId          int            NOT NULL,
    TableDefId           int            NOT NULL,   -- денормалізовано під складений FK
    ValueString          nvarchar(1000) NULL,
    ValueNumeric         decimal(34,16) NULL,        -- D-148; precision 34 → 18 цілих розрядів, 17 Б на рядок
    ValueDate            datetime2(3)   NULL,
    ValueBool            bit            NULL,
    ValueRegistryEntryId int            NULL,
    ValueUnitId          int            NULL,       -- лише для DataType = Unit (R-A4)
    IsCalculated         bit            NOT NULL CONSTRAINT DF_CellValue_Calc  DEFAULT(0),
    IsEmpty              bit            NOT NULL CONSTRAINT DF_CellValue_Empty DEFAULT(0),
    CONSTRAINT PK_CellValue PRIMARY KEY CLUSTERED (PeriodKey, TableRowId, ColumnDefId)
        WITH (DATA_COMPRESSION = PAGE) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT FK_CellValue_Row FOREIGN KEY (PeriodKey, TableRowId)
        REFERENCES doc.TableRow (PeriodKey, Id),
    -- Комірка фізично не може потрапити в чужу колонку
    CONSTRAINT FK_CellValue_Column FOREIGN KEY (TableDefId, ColumnDefId)
        REFERENCES cfg.ColumnDef (TableDefId, Id),
    CONSTRAINT FK_CellValue_Entry FOREIGN KEY (ValueRegistryEntryId)
        REFERENCES dic.RegistryEntry (Id),
    CONSTRAINT FK_CellValue_Unit FOREIGN KEY (ValueUnitId) REFERENCES uom.Unit (Id),
    -- Порожня комірка не має значень; заповнена має рівно одне
    CONSTRAINT CK_CellValue_Empty CHECK
        (IsEmpty = 0 OR (ValueString IS NULL AND ValueNumeric IS NULL AND ValueDate IS NULL
                     AND ValueBool IS NULL AND ValueRegistryEntryId IS NULL AND ValueUnitId IS NULL))
) ON ps_ByPeriodKey(PeriodKey);
GO

-- Дублікат IsIndexed-полів для швидких фільтрів по документах
CREATE TABLE doc.DocumentIndexValue
(
    Id           bigint         IDENTITY(1,1) NOT NULL,
    DocumentId   bigint         NOT NULL,
    ColumnDefId  int            NOT NULL,
    ValueString  nvarchar(400)  NULL,
    ValueNumeric decimal(34,16) NULL,
    ValueDate    datetime2(3)   NULL,
    CONSTRAINT PK_DocumentIndexValue PRIMARY KEY (Id),
    CONSTRAINT UQ_DocumentIndexValue UNIQUE (DocumentId, ColumnDefId),
    CONSTRAINT FK_DocIx_Doc    FOREIGN KEY (DocumentId)  REFERENCES doc.Document (Id),
    CONSTRAINT FK_DocIx_Column FOREIGN KEY (ColumnDefId) REFERENCES cfg.ColumnDef (Id)
);
GO

CREATE INDEX IX_DocumentIndexValue_Search
    ON doc.DocumentIndexValue (ColumnDefId, ValueString) INCLUDE (DocumentId) ON [INDEXES];
GO
```

---

<a id="calc"></a>
## 7. `calc` — розрахунки

```sql
-- Kind — природа методології (директива ПК-1 №05, поправка 6). НЕ описове поле:
-- 69 % формул корпусу живуть у Bespoke-модулях (HSE400 341, Flert 407,
-- Thermaloxidizer 640), для яких правила прив'язки не існує в принципі.
-- Планувальник, який шукає правило всім однаково, тихо не порахує 1388 формул.
-- ⚠ Library (Common, 49 формул) — НЕ механізм спільного використання: перехресне
-- `!Name` дозволене будь-якій методології через calc.MethodologyImport.
CREATE TABLE calc.Methodology
(
    Id       int           IDENTITY(1,1) NOT NULL,
    Code     nvarchar(64)  NOT NULL,
    NameL10n nvarchar(max) NOT NULL,
    [Group]  nvarchar(64)  NULL,
    Kind     tinyint       NOT NULL CONSTRAINT DF_Meth_Kind DEFAULT(0),  -- MethodologyKind
    IsActive bit           NOT NULL CONSTRAINT DF_Meth_Active DEFAULT(1),
    CONSTRAINT PK_Methodology PRIMARY KEY (Id),
    CONSTRAINT UQ_Methodology UNIQUE (Code)
);
GO

-- Чиї формули видно виразам версії через `!Name` (директива ПК-1 №05, поправка 10).
-- ⛔ Методологія не замкнена: 149 посилань із HSE400 і 116 з Flert ведуть у
-- Common, а ECW_C09_02_01 — одна формула — потрібна п'яти методологіям.
-- ✎ 2026-11-10 (D8): ECW_C09_02_01 — не формула, а окрема методологія (DataDriven, Land,
-- таблиця T7b_00) з єдиною формулою ECW_EC_tons — розширення ECR без аналога в легасі-джерелі
-- (`docs/delivery/reference-data/land-template/land-result-outputs.json:699`,
-- `tools/land/land-row-filter.json:54`; у `docs/source/` її немає). «П'ять методологій, що на неї
-- посилаються» — лише за коментарем `Enums.cs:434`; рядків імпорту в репозиторії не знайдено.
-- ⚠ Імпорт називає МЕТОДОЛОГІЮ, а не версію: версія бібліотеки вибирається на
-- дату періоду тим самим правилом, що й будь-яка інша (ФВ-9.3).
-- ⚠ Поля порядку немає навмисно — воно виглядало б як пріоритет і мовчки
-- розв'язувало б неоднозначність; збіг імені у двох імпортах — помилка публікації.
CREATE TABLE calc.MethodologyImport
(
    Id                    int NOT NULL IDENTITY(1,1),
    MethodologyVersionId  int NOT NULL,
    ImportedMethodologyId int NOT NULL,
    CONSTRAINT PK_MethodologyImport PRIMARY KEY (Id),
    CONSTRAINT UQ_MethodologyImport UNIQUE (MethodologyVersionId, ImportedMethodologyId),
    CONSTRAINT FK_MI_Version  FOREIGN KEY (MethodologyVersionId)  REFERENCES calc.MethodologyVersion (Id),
    CONSTRAINT FK_MI_Imported FOREIGN KEY (ImportedMethodologyId) REFERENCES calc.Methodology (Id)
);
GO

-- Ребро графа МІЖ методологіями (B13 §4.3): From читає результат To.
-- ⛔ Будується і для посилань у бібліотеку. Без нього топологічний порядок
-- перерахунку неповний, і HSE400 читає торішній результат Common — число
-- правдоподібне, помилки в журналі немає.
CREATE TABLE calc.MethodologyDependency
(
    Id                int NOT NULL IDENTITY(1,1),
    FromMethodologyId int NOT NULL,
    ToMethodologyId   int NOT NULL,
    CONSTRAINT PK_MethodologyDependency PRIMARY KEY (Id),
    CONSTRAINT UQ_MethodologyDependency UNIQUE (FromMethodologyId, ToMethodologyId),
    CONSTRAINT FK_MD_From FOREIGN KEY (FromMethodologyId) REFERENCES calc.Methodology (Id),
    CONSTRAINT FK_MD_To   FOREIGN KEY (ToMethodologyId)   REFERENCES calc.Methodology (Id),
    -- Петля зупиняє топологічний порядок УСЬОГО перерахунку і виглядає як
    -- «цикл» без підказки, у чому річ.
    CONSTRAINT CK_MD_NoSelfLoop CHECK (FromMethodologyId <> ToMethodologyId)
);
GO

CREATE TABLE calc.MethodologyVersion
(
    Id                int            IDENTITY(1,1) NOT NULL,
    MethodologyId     int            NOT NULL,
    Version           nvarchar(20)   NOT NULL,
    Status            tinyint        NOT NULL,   -- TemplateVersionStatus
    [Level]           tinyint        NOT NULL,   -- CalculationLevel
    -- Арифметичний режим: Legacy рахує в double за NCalc 1.3.8 (ФВ-9.9);
    -- звірка з еталоном — у поданні колонки, не побітово (ФВ-9.16)
    NumericMode       tinyint        NOT NULL CONSTRAINT DF_MV_Numeric  DEFAULT(0),
    -- Джерело Period.Days/Hours/Seconds. Різниця конвенції змінює ВСІ числа (D-78)
    CalendarMode      tinyint        NOT NULL CONSTRAINT DF_MV_Calendar DEFAULT(0),
    TraceLevel        tinyint        NOT NULL CONSTRAINT DF_MV_Trace    DEFAULT(1),
    EffectiveFrom     date           NULL,
    ChangeReason      nvarchar(1000) NULL,
    ContentHash       varbinary(32)  NULL,
    CreatedAt         datetime2(3)   NOT NULL,
    CreatedByUserId   int            NOT NULL,
    PublishedAt       datetime2(3)   NULL,
    PublishedByUserId int            NULL,
    CONSTRAINT PK_MethodologyVersion PRIMARY KEY (Id),
    CONSTRAINT UQ_MethodologyVersion UNIQUE (MethodologyId, Version),
    CONSTRAINT FK_MV_Methodology FOREIGN KEY (MethodologyId) REFERENCES calc.Methodology (Id),
    -- ✎ 2026-10-23: CK_MV_FourEyes (автор ≠ публікатор, D-40) знято міграцією D440DropFourEyes —
    -- чотири очі скасовано (D-440); публікацію розподіляє лише право Calculation.Publish.
    CONSTRAINT CK_MV_Published CHECK (Status <> 1 OR
        (PublishedAt IS NOT NULL AND EffectiveFrom IS NOT NULL AND ChangeReason IS NOT NULL))
);
GO

CREATE TABLE calc.MethodologyFormula
(
    Id                    int            IDENTITY(1,1) NOT NULL,
    MethodologyVersionId  int            NOT NULL,
    Code                  nvarchar(64)   NOT NULL,
    Expression            nvarchar(2000) NOT NULL,
    OutputUnitId          int            NULL,
    -- Формула діалекту B повертає і ТЕКСТ: у корпусі це 'В пределе норматива',
    -- 'Сверхнорматив', 'Превышение!!!' (02b §8, поправка 2-біс). Без оголошеного
    -- типу такий результат пішов би в calc.CalculationResult.Value decimal(34,16).
    ResultType            tinyint        NOT NULL CONSTRAINT DF_MF_Result DEFAULT(0),  -- FormulaResultType
    -- Порядок НЕ зберігається: він топологічний і рахується при Publish (ФВ-9.4).
    -- Це поле — результат обчислення, а не введення користувача.
    EvaluationOrder       int            NOT NULL CONSTRAINT DF_MF_Order DEFAULT(0),
    -- HSE301M3 (D-176, V-7): область формули — 0 Substance (на кожну речовину,
    -- поведінка до колонки), 1 Row (раз на рядок, до циклу речовин).
    Scope                 tinyint        NOT NULL CONSTRAINT DF_MF_Scope DEFAULT(0),   -- MethodologyFormulaScope
    -- HSE301M3 (D-175, V-6): показувати значення як проміжний результат —
    -- рядок calc.CalculationResult з Kind = 1.
    IsVisible             bit            NOT NULL CONSTRAINT DF_MF_Visible DEFAULT(0),
    CONSTRAINT PK_MethodologyFormula PRIMARY KEY (Id),
    CONSTRAINT UQ_MethodologyFormula UNIQUE (MethodologyVersionId, Code),
    CONSTRAINT FK_MF_Version FOREIGN KEY (MethodologyVersionId) REFERENCES calc.MethodologyVersion (Id),
    CONSTRAINT FK_MF_Unit    FOREIGN KEY (OutputUnitId)         REFERENCES uom.Unit (Id),
    -- Одиниця на текстовому результаті не має симптому: перевірка розмірностей
    -- при публікації порівнює одиниці, а не значення (ФВ-16.6).
    CONSTRAINT CK_MF_TextHasNoUnit CHECK (ResultType = 0 OR OutputUnitId IS NULL)
);
GO

-- Контекстні коефіцієнти (щільність, теплотворність) — САМЕ ТУТ, а не в
-- uom.Conversion: вони залежать від речовини й умов і змінюються з часом (ФВ-16.5).
-- ⛔ Константа НЕ завжди число (директива ПК-1 №05, поправка 2-біс): з 6507
-- констант корпусу 108 нечислові, і ~90 із них ужиті у виразах як операнд
-- порівняння — if(@Land_Category = CST.k1_CategorySelection_, …). Тому Value і
-- UnitId стали NULL-придатними, а вид значення оголошує Kind.
CREATE TABLE calc.MethodologyConstant
(
    Id                   int            IDENTITY(1,1) NOT NULL,
    MethodologyVersionId int            NOT NULL,
    Code                 nvarchar(64)   NOT NULL,
    Category             nvarchar(64)   NULL,
    Kind                 tinyint        NOT NULL CONSTRAINT DF_MC_Kind DEFAULT(0),  -- ConstantKind
    Value                decimal(34,16) NULL,      -- лише Kind = Numeric і лише коли розібралося
    TextValue            nvarchar(400)  NULL,      -- текст, мітка або СИРИЙ рядок джерела
    UnitId               int            NULL,      -- лише Kind = Numeric: вимір — властивість числа
    -- Напівінтервал [ValidFrom, ValidTo): ValidTo — перший НЕчинний день
    -- (крок I.10). Коефіцієнт на 2024 рік — ValidTo = '2025-01-01'.
    ValidFrom            date           NULL,
    ValidTo              date           NULL,
    SubstanceEntryId     int            NULL,      -- прив'язка до речовини
    [Source]             nvarchar(400)  NULL,      -- звідки взято значення
    CONSTRAINT PK_MethodologyConstant PRIMARY KEY (Id),
    CONSTRAINT UQ_MethodologyConstant UNIQUE (MethodologyVersionId, Code, ISNULL(Category, N''), ISNULL(ValidFrom, '1900-01-01')),
    CONSTRAINT FK_MC_Version   FOREIGN KEY (MethodologyVersionId) REFERENCES calc.MethodologyVersion (Id),
    CONSTRAINT FK_MC_Unit      FOREIGN KEY (UnitId)               REFERENCES uom.Unit (Id),
    CONSTRAINT FK_MC_Substance FOREIGN KEY (SubstanceEntryId)     REFERENCES dic.RegistryEntry (Id),
    CONSTRAINT CK_MC_Period    CHECK (ValidFrom IS NULL OR ValidTo IS NULL OR ValidFrom < ValidTo),
    -- ⛔ Перелік станів навмисно НЕПОВНИЙ: Kind = 0 з порожнім Value дозволений,
    -- якщо є TextValue. Це рядок, який імпорт не зміг розібрати
    -- (n_ECW_C11_13_ = '-' у 16 формулах, Kp_ECW_C11_13_ = '-' у 4,
    -- k22_HSE30X_Int_FG_ = '' у 5), і він мусить дожити до публікації, щоб
    -- людина ухвалила рішення. Заборона тут означала б або тихий нуль у 25
    -- формулах, або обрив імпорту 6507 констант на трьох дефектних рядках.
    CONSTRAINT CK_MC_Kind CHECK (
        (Kind = 0 AND UnitId IS NOT NULL AND (Value IS NOT NULL OR TextValue IS NOT NULL))
     OR (Kind <> 0 AND Value IS NULL AND UnitId IS NULL AND TextValue IS NOT NULL))
);
GO

CREATE TABLE calc.MethodologySubstance
(
    Id                   int          IDENTITY(1,1) NOT NULL,
    MethodologyVersionId int          NOT NULL,
    SubstanceEntryId     int          NOT NULL,
    Ordinal              int          NOT NULL,
    CONSTRAINT PK_MethodologySubstance PRIMARY KEY (Id),
    CONSTRAINT UQ_MethodologySubstance UNIQUE (MethodologyVersionId, SubstanceEntryId),
    CONSTRAINT FK_MS_Version   FOREIGN KEY (MethodologyVersionId) REFERENCES calc.MethodologyVersion (Id),
    CONSTRAINT FK_MS_Substance FOREIGN KEY (SubstanceEntryId)     REFERENCES dic.RegistryEntry (Id)
);
GO

-- Прив'язка методології до таблиць ПРАВИЛАМИ, а не жорстким списком (ФВ-13.3)
CREATE TABLE calc.MethodologyRule
(
    Id                   int           IDENTITY(1,1) NOT NULL,
    MethodologyVersionId int           NOT NULL,
    Code                 nvarchar(64)  NOT NULL,
    MatchJson            nvarchar(max) NOT NULL,
    Priority             int           NOT NULL CONSTRAINT DF_MR_Prio DEFAULT(100),
    IsActive             bit           NOT NULL CONSTRAINT DF_MR_Act  DEFAULT(1),
    CONSTRAINT PK_MethodologyRule PRIMARY KEY (Id),
    CONSTRAINT UQ_MethodologyRule UNIQUE (MethodologyVersionId, Code),
    CONSTRAINT FK_MR_Version FOREIGN KEY (MethodologyVersionId) REFERENCES calc.MethodologyVersion (Id)
);
GO

CREATE TABLE calc.MethodologyOutput
(
    Id                   int          IDENTITY(1,1) NOT NULL,
    MethodologyVersionId int          NOT NULL,
    Code                 nvarchar(64) NOT NULL,   -- 'tons', 'gsec'
    UnitId               int          NOT NULL,
    Ordinal              int          NOT NULL,
    -- HSE301M3 (D-176, V-7): 1 — на кожну речовину (поведінка до колонки),
    -- 0 — раз на рядок без речовини (M_t, парникові гази HSE301.FLARE).
    IsPerSubstance       bit          NOT NULL CONSTRAINT DF_MO_PerSub DEFAULT(1),
    CONSTRAINT PK_MethodologyOutput PRIMARY KEY (Id),
    CONSTRAINT UQ_MethodologyOutput UNIQUE (MethodologyVersionId, Code),
    CONSTRAINT FK_MO_Version FOREIGN KEY (MethodologyVersionId) REFERENCES calc.MethodologyVersion (Id),
    CONSTRAINT FK_MO_Unit    FOREIGN KEY (UnitId)               REFERENCES uom.Unit (Id)
);
GO

-- ⛔ `calc.ScriptVersion` (рівень 2 драбини: скрипт як ДАНІ) видалено
-- `DROP TABLE` міграцією `Q206DropScriptVersion` (директива №11, `#44`,
-- пряме підтвердження людини 2026-09-10) — рівень 2 не входить у перший
-- реліз (`ФВ-9.3`, `D-105`, `D-113`), і сутність без жодного писаря
-- (нуль `new ScriptVersion(` поза тестами) лишалася мертвою вагою в схемі.
-- Якщо рівень 2 колись увійде в обсяг — таблиця заводиться новою міграцією
-- заново, а не відновленням цього блоку: контракт версій методології до
-- того моменту про неї не знає нічого.

CREATE TABLE calc.CalculationRun
(
    Id                bigint        IDENTITY(1,1) NOT NULL,
    ProjectId         int           NOT NULL,
    PeriodKey         int           NULL,        -- NULL = повний рік
    TriggeredByUserId int           NULL,        -- NULL = за розкладом
    StartedAt         datetime2(3)  NOT NULL,
    FinishedAt        datetime2(3)  NULL,
    Status            nvarchar(32)  NOT NULL,
    ModulesProfileJson nvarchar(max) NULL,       -- профіль по модулях (питання J-1); ✎ 2026-10-12 (D14): об'єкт {"modules":[…],"unmatched":[…]}, старі прогони — масив модулів
    ErrorMessage      nvarchar(2000) NULL,
    -- RK04 (D-158): системний момент знімка довідників — ставиться на старті
    -- прогону, усі довідники прогону читаються FOR SYSTEM_TIME AS OF нього.
    -- NULL — прогін до RK04: відтворюється на поточних даних із попередженням.
    RegistryAsOfUtc   datetime2(3)  NULL,
    -- Since when the month stands calculated in full: a full run - its StartedAt, a partial run - the value of the previous
    -- current run, NULL - unknown (runs from before the column).
    FullAsOfUtc       datetime2(3)  NULL,
    CONSTRAINT PK_CalculationRun PRIMARY KEY (Id),
    CONSTRAINT FK_CR_Project FOREIGN KEY (ProjectId) REFERENCES doc.Project (Id)
);
GO

-- Результати НЕ пишуться в doc.CellValue: нічний перерахунок інакше писав би
-- десятки мільйонів рядків у партиції документів і роздував аудит (П-33).
CREATE TABLE calc.CalculationResult
(
    PeriodKey            int            NOT NULL,
    Id                   bigint         NOT NULL,
    CalculationRunId     bigint         NOT NULL,
    MethodologyVersionId int            NOT NULL,
    DocumentId           bigint         NOT NULL,
    SourceRowKey         nvarchar(100)  NULL,
    SubstanceEntryId     int            NULL,
    OutputCode           nvarchar(64)   NOT NULL,
    Value                decimal(34,16) NOT NULL,   -- float заборонений (D-30); 16 знаків — D-148
    UnitId               int            NOT NULL,
    -- HSE301M3 (D-175, V-6): 0 Output — оголошений вихід; 1 Intermediate —
    -- значення видимої формули (OutputCode = код формули). rpt.* бере лише 0.
    Kind                 tinyint        NOT NULL CONSTRAINT DF_CRes_Kind DEFAULT(0),   -- CalculationResultKind
    CONSTRAINT PK_CalculationResult PRIMARY KEY CLUSTERED (PeriodKey, Id) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT FK_CRes_Run    FOREIGN KEY (CalculationRunId)     REFERENCES calc.CalculationRun (Id),
    CONSTRAINT FK_CRes_MV     FOREIGN KEY (MethodologyVersionId) REFERENCES calc.MethodologyVersion (Id),
    CONSTRAINT FK_CRes_Unit   FOREIGN KEY (UnitId)               REFERENCES uom.Unit (Id)
) ON ps_ByPeriodKey(PeriodKey);
GO

CREATE SEQUENCE calc.CalculationResultSeq AS bigint START WITH 1 INCREMENT BY 1 CACHE 1000;
GO

CREATE INDEX IX_CalculationResult_Lookup
    ON calc.CalculationResult (PeriodKey, DocumentId, MethodologyVersionId, OutputCode)
    INCLUDE (Value, UnitId, SubstanceEntryId, SourceRowKey) ON ps_ByPeriodKey(PeriodKey);
GO

-- Результати прогонів документа (ReadCurrentAsync, перенос, rpt.*, огляд за рік). Будує 07-partition-tables.sql,
-- а не міграція (поза моделлю EF). ✎ 2026-11-12 CRY01: Kind і TableInstanceId — у КЛЮЧІ (раніше Kind не було,
-- TableInstanceId — в INCLUDE, D-401): сторінка огляду за рік шукає до виходів однієї таблиці (синтетика:
-- 3 671 → 768 читань), а не читає всі числа документа. Перебудова наявного індексу — DROP_EXISTING, офлайн.
-- ✎ 2026-12-28: DocumentId — перший, PeriodKey — другий: звіт за документом без місяця не читає всю таблицю.
CREATE INDEX IX_CalculationResult_DocRun
    ON calc.CalculationResult (DocumentId, PeriodKey, CalculationRunId, Kind, TableInstanceId)
    INCLUDE (MethodologyVersionId, OutputCode, SourceRowKey, Value, UnitId, SubstanceEntryId)
    ON ps_ByPeriodKey(PeriodKey);
GO

-- HSE301 U1 (аудит C6 п.3), міграція U1UnitForeignKeys: індекс під FK_CRes_Unit.
-- Без нього і перевірка ключа при видаленні одиниці, і «де використовується»
-- (UnitStore) сканують усю таблицю. Вирівняний зі схемою партиціонування.
-- ⚠ Міграція будує його з WITH (ONLINE = ON) лише на EngineEdition 3/5/8
-- (Enterprise/Developer, Azure); на Standard і Express — офлайн, таблиця на
-- час побудови заблокована (operations-runbook.md §8.2, вікно обслуговування).
CREATE INDEX IX_CalculationResult_UnitId
    ON calc.CalculationResult (UnitId) ON ps_ByPeriodKey(PeriodKey);
GO

CREATE TABLE calc.CalculationInput
(
    PeriodKey        int            NOT NULL,
    Id               bigint         NOT NULL,
    CalculationRunId bigint         NOT NULL,
    DocumentId       bigint         NOT NULL,
    SourceRowKey     nvarchar(100)  NULL,
    ArgumentCode     nvarchar(64)   NOT NULL,
    Value            decimal(34,16) NULL,
    ValueString      nvarchar(400)  NULL,
    UnitId           int            NULL,
    CONSTRAINT PK_CalculationInput PRIMARY KEY CLUSTERED (PeriodKey, Id) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT FK_CIn_Run FOREIGN KEY (CalculationRunId) REFERENCES calc.CalculationRun (Id)
) ON ps_ByPeriodKey(PeriodKey);
GO

CREATE SEQUENCE calc.CalculationInputSeq AS bigint START WITH 1 INCREMENT BY 1 CACHE 1000;
GO

-- Обсяг керується РІВНЕМ ТРЕЙСУ, а не строком зберігання (ЗБР-3):
-- записане живе назавжди, непотрібне просто не пишеться.
CREATE TABLE calc.CalculationStep
(
    PeriodKey        int            NOT NULL,
    Id               bigint         NOT NULL,
    CalculationRunId bigint         NOT NULL,
    ResultId         bigint         NULL,
    StepOrder        int            NOT NULL,
    StepCode         nvarchar(64)   NOT NULL,
    Expression       nvarchar(2000) NULL,
    Value            decimal(34,16) NULL,
    TraceJson        nvarchar(max)  NULL,
    -- H-24d-1: чому значення стало нулем (MaskedZeroReason); окрема колонка, щоб
    -- такі кроки можна було перелічити фільтрованим IX_CStep_Masked.
    MaskedZero       tinyint        NOT NULL DEFAULT(0),
    -- HSE301M3: адреса кроку — трейс на комірку (FEATURE-HSE301-VIEW §7.1).
    -- Типи як у calc.CalculationResult, щоб крок і результат з'єднувалися без
    -- перетворень. NULL — крок до міграції або без адреси.
    DocumentId       bigint         NULL,
    SourceRowKey     nvarchar(100)  NULL,
    SubstanceEntryId int            NULL,
    CONSTRAINT PK_CalculationStep PRIMARY KEY CLUSTERED (PeriodKey, Id) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT FK_CStep_Run FOREIGN KEY (CalculationRunId) REFERENCES calc.CalculationRun (Id)
) ON ps_ByPeriodKey(PeriodKey);
GO

CREATE SEQUENCE calc.CalculationStepSeq AS bigint START WITH 1 INCREMENT BY 1 CACHE 1000;
GO

-- Іммутабельний зріз при поданні: входи + результати + версії + NumericMode.
-- САМЕ ЦЕ, а не трейс, є доказовою базою (ФВ-5.7, ЗБР-3).
CREATE TABLE calc.SubmissionSnapshot
(
    Id                   bigint        IDENTITY(1,1) NOT NULL,
    DocumentId           bigint        NOT NULL,
    SheetDefId           int           NOT NULL,
    PeriodKey            int           NOT NULL,
    TemplateVersionId    int           NOT NULL,
    MethodologyVersionsJson nvarchar(max) NOT NULL,
    NumericMode          tinyint       NOT NULL,
    CalendarMode         tinyint       NOT NULL,
    PayloadJson          nvarchar(max) NOT NULL,   -- входи і результати
    ContentHash          varbinary(32) NOT NULL,
    SubmittedAt          datetime2(3)  NOT NULL,
    SubmittedByUserId    int           NOT NULL,
    CONSTRAINT PK_SubmissionSnapshot PRIMARY KEY (Id),
    CONSTRAINT FK_SS_Doc FOREIGN KEY (DocumentId) REFERENCES doc.Document (Id)
);
GO
```

#### `calc.CalcSubjectSourceRow` — збережені рядки потоку розрахунку (integ-calc-pi-1; PERF-2 аудиту calc-perf)

⚠ Решта таблиць потоків (`calc.CalcSubject*`: суб'єкт, періоди, правила, стан синку, колонки вʼюхи) у цьому документі
ще не описана — джерело істини для них — модель EF (`CalcSubjectConfiguration.cs`) і міграції. Нижче — лише таблиця рядків,
змінена міграцією `CSP01CalcSubjectPerf`.

```sql
CREATE TABLE calc.CalcSubjectSourceRow
(
    CalcSubjectId int            NOT NULL,   -- FK_CalcSubjectSourceRow_Subject → calc.CalcSubject (Id)
    RowKey        nvarchar(400)  NOT NULL,   -- ключ рядка (подія або подія + слот)
    EventId       nvarchar(128)  NOT NULL,   -- ID події джерела (ID-звірка синку)
    SourceTime    datetime2(3)   NOT NULL,   -- час події (колонка діапазону), UTC
    PeriodKey     int            NOT NULL,   -- РРРРММ
    RowDate       datetime2(3)   NULL,       -- дата рядка (версія методології)
    ModifiedAt    datetime2(3)   NULL,       -- час зміни в джерелі (водяний знак)
    ValuesJson    nvarchar(max)  NOT NULL,
    ValuesHash    varchar(64)    NOT NULL,
    SyncedAt      datetime2(3)   NOT NULL,
    LocalDate     date           NULL,       -- місцевий день рядка (зіставлення дозволу)
    -- PERF-2: час «станом на» для STREAMVALUE і штампа входів; обчислювана, НЕ збережена (додавання — лише метадані).
    AsOfTime      AS COALESCE([RowDate], [SourceTime]),
    CONSTRAINT PK_CalcSubjectSourceRow PRIMARY KEY (CalcSubjectId, RowKey)
);
CREATE INDEX IX_CalcSubjectSourceRow_Period ON calc.CalcSubjectSourceRow (CalcSubjectId, PeriodKey);
CREATE INDEX IX_CalcSubjectSourceRow_Range  ON calc.CalcSubjectSourceRow (CalcSubjectId, SourceTime);
-- PERF-2: умова «AsOfTime < межа» шукається індексом, а штамп входів (хеш, час синку) береться з індексу без ValuesJson.
-- Міграція створює його ONLINE, де редакція дозволяє (EngineEdition 3, 5, 8).
CREATE INDEX IX_CalcSubjectSourceRow_AsOf   ON calc.CalcSubjectSourceRow (CalcSubjectId, AsOfTime)
    INCLUDE (SourceTime, RowDate, ValuesHash, SyncedAt);
```

Запис — синк потоку (`CalcSubjectSyncStore.CommitSyncAsync`, PERF-4: короткі транзакції пакетами по 1000 рядків, водяний
знак — останньою); видалення — лише з повної ID-звірки періоду проєкту (обрізаний чи невдалий перелік ID видалень не дає).
⚠ Індекс на обчислюваній колонці: сеанс, що пише в таблицю, має `QUOTED_IDENTIFIER ON`, `ANSI_NULLS ON` (SqlClient — типово).

---

<a id="rpt"></a>
## 8. `rpt` — звітність

> ✎ **2026-11-24, P-1124-3 (`D-609`, `D-53`; слово людини 24.11):** таблиці зрізів `rpt.ReportDef`, `rpt.ReportVersion`,
> `rpt.ReportSnapshot`, `rpt.ReportRow` і вʼюху `rpt.v_WaterReport_v1` прибрано міграцією `P1124RemoveReportSnapshots`:
> конструктора звітів і зрізів у застосунку більше немає. Схема `rpt` містить лише **вʼюхи** сирого шару для SSRS
> (`src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql`): комірки документів (`rpt.v_DocumentCells`, широкі
> `rpt.v_<Шаблон>_…`), дозволи, розшифровки Id і — з 24.11 — результати й проблеми розрахунку, методології, проєкти,
> періоди й документи (`rpt.v_CalculationResult`, `rpt.v_CalculationResultByPermit`, `rpt.v_CalculationIssue`, `rpt.v_MethodologyVersion`,
> `rpt.v_MethodologyOutput`, `rpt.v_Project`, `rpt.v_Period`, `rpt.v_Document`). Таблиць у схемі `rpt` немає.

---

<a id="ext"></a>
## 9. `ext` — зовнішні джерела і legacy-мапінг

> **Уся специфіка PI AF і Excel живе тільки тут.** Ядро про неї не знає —
> перевіряється архітектурним тестом (ФВ-11.9).

```sql
CREATE TABLE ext.DataSource
(
    Id                int           IDENTITY(1,1) NOT NULL,
    Code              nvarchar(64)  NOT NULL,
    NameL10n          nvarchar(max) NOT NULL,
    Transport         tinyint       NOT NULL,   -- ExternalTransport
    Endpoint          nvarchar(400) NOT NULL,
    SecondaryEndpoint nvarchar(400) NULL,
    -- ЛИШЕ ім'я секрету, ніколи значення (ФВ-6.11)
    SecretName        nvarchar(100) NOT NULL,
    Catalog           nvarchar(200) NULL,
    MaxParallel       int           NOT NULL CONSTRAINT DF_DS_Par DEFAULT(4),
    IsActive          bit           NOT NULL CONSTRAINT DF_DS_Act DEFAULT(1),
    RowVersion        rowversion    NOT NULL,   -- If-Match для PUT/DELETE з'єднання
    CONSTRAINT PK_DataSource PRIMARY KEY (Id),
    CONSTRAINT UQ_DataSource UNIQUE (Code)
);
GO

CREATE TABLE ext.SourceEntity
(
    Id            int           IDENTITY(1,1) NOT NULL,
    DataSourceId  int           NOT NULL,
    Code          nvarchar(200) NOT NULL,
    DisplayName   nvarchar(400) NULL,
    EntityPath    nvarchar(400) NULL,
    SourceKind    tinyint       NOT NULL CONSTRAINT DF_SE_Kind DEFAULT(0), -- RegistrySourceKind
    RegistryDefId int           NULL,
    IsActive      bit           NOT NULL CONSTRAINT DF_SE_Act DEFAULT(1),
    CONSTRAINT PK_SourceEntity PRIMARY KEY (Id),
    CONSTRAINT UQ_SourceEntity UNIQUE (DataSourceId, Code),
    CONSTRAINT FK_SE_DataSource FOREIGN KEY (DataSourceId)  REFERENCES ext.DataSource (Id),
    CONSTRAINT FK_SE_Registry   FOREIGN KEY (RegistryDefId) REFERENCES cfg.RegistryDef (Id)
);
GO

-- Одиниці на межі інтеграції: атрибути PI AF мають власний UOM, і це
-- найчастіше джерело мовчазних розбіжностей у числах (ФВ-16.9).
CREATE TABLE ext.EntityFieldMap
(
    Id             int           IDENTITY(1,1) NOT NULL,
    SourceEntityId int           NOT NULL,
    SourceField    nvarchar(200) NOT NULL,
    SourceUnitId   int           NULL,
    TargetKind     tinyint       NOT NULL,   -- 0 Column, 1 RegistryField
    TargetColumnDefId       int   NULL,
    TargetRegistryFieldDefId int  NULL,
    TargetUnitId   int           NULL,
    TransformCode  nvarchar(64)  NULL,
    -- ⛔ У ЯКИЙ рядок лягає значення (D-118). Комірка адресується трійкою
    -- «період, рядок, колонка», і без цього поля мапінг не має адресата:
    -- у таблиці на 500 рядків неможливо сказати, у котрий із них лягає тег.
    -- NULL означає рівно одне: мапінг НЕ матеріалізується, точки лишаються
    -- сирими в ext.RawDataPoint для звірки — і це легальний стан.
    TargetRowKey     nvarchar(100) NULL,
    IsActive       bit           NOT NULL CONSTRAINT DF_EFM_Act DEFAULT(1),
    -- HSE301 §4.1 (міграція HSE301M1): форма ряду між точками для згорток за
    -- часом — 1 ступінчастий («Step» атрибута AF), 0 лінійний (трапеція).
    -- Властивість сигналу, а не згортки; згортки точок (Sum…First) її не читають.
    IsStep         bit           NOT NULL DEFAULT(0),
    CONSTRAINT PK_EntityFieldMap PRIMARY KEY (Id),
    CONSTRAINT UQ_EntityFieldMap UNIQUE (SourceEntityId, SourceField),
    CONSTRAINT FK_EFM_Entity FOREIGN KEY (SourceEntityId)  REFERENCES ext.SourceEntity (Id),
    CONSTRAINT FK_EFM_Column FOREIGN KEY (TargetColumnDefId) REFERENCES cfg.ColumnDef (Id),
    CONSTRAINT FK_EFM_Field  FOREIGN KEY (TargetRegistryFieldDefId) REFERENCES cfg.RegistryFieldDef (Id),
    CONSTRAINT FK_EFM_SrcUnit FOREIGN KEY (SourceUnitId) REFERENCES uom.Unit (Id),
    CONSTRAINT FK_EFM_TgtUnit FOREIGN KEY (TargetUnitId) REFERENCES uom.Unit (Id),
    CONSTRAINT CK_EFM_Target CHECK
        ((TargetKind = 0 AND TargetColumnDefId IS NOT NULL) OR
         (TargetKind = 1 AND TargetRegistryFieldDefId IS NOT NULL))
,
    -- Перелік згортань закритий: довільний код дав би можливість вписати те,
    -- чого обробник не знає, і дізнатися про це під час збору.
    -- HSE301M1 (D-172): + TimeWeightedAvg (∫v dt / покритий час) і
    -- TimeIntegral (∫v dt в «одиниця × секунда»), у кінець переліку.
    CONSTRAINT CK_EFM_Transform CHECK (TransformCode IS NULL OR TransformCode IN
        (N'Sum', N'Avg', N'Min', N'Max', N'Last', N'First',
         N'TimeWeightedAvg', N'TimeIntegral')),
    -- ⛔ Рядок і агрегація нерозривні (D-118): система не знає, величина
    -- миттєва (концентрація → Last) чи накопичувальна (обсяг → Sum).
    CONSTRAINT CK_EFM_Materialization CHECK (TargetRowKey IS NULL OR TransformCode IS NOT NULL)
);
GO

-- D-463 «Звідки це значення»: мапінги, що цілять у комірку (колонка + рядок). Міграція D463RawDataReadIndexes.
CREATE INDEX IX_EntityFieldMap_TargetCell
    ON ext.EntityFieldMap (TargetColumnDefId, TargetRowKey)
    WHERE TargetColumnDefId IS NOT NULL;
GO

CREATE TABLE ext.CollectionSchedule
(
    Id             int          IDENTITY(1,1) NOT NULL,
    SourceEntityId int          NOT NULL,
    CronExpression nvarchar(100) NOT NULL,
    LookbackDays   int          NOT NULL CONSTRAINT DF_CS_Look DEFAULT(7),
    IsEnabled      bit          NOT NULL CONSTRAINT DF_CS_En   DEFAULT(1),
    LastRunAt      datetime2(3) NULL,
    Watermark      datetime2(3) NULL,   -- оптимізація, не стан: втрата не коштує даних
    -- Стан ПОСТАНОВКИ в планувальник (не збору): розклад із невалідним cron
    -- на старті пропускається, і без цих полів це видно лише в журналі.
    LastError      nvarchar(400) NULL,
    LastErrorAt    datetime2(3) NULL,
    RowVersion     rowversion   NOT NULL,   -- оптимістична конкуренція редагування
    CONSTRAINT PK_CollectionSchedule PRIMARY KEY (Id),
    CONSTRAINT UQ_CollectionSchedule UNIQUE (SourceEntityId),
    CONSTRAINT FK_CS_Entity FOREIGN KEY (SourceEntityId) REFERENCES ext.SourceEntity (Id)
);
GO

-- Сирі дані зберігаються В ОДИНИЦІ ДЖЕРЕЛА — інакше повторний перерахунок
-- з архіву дасть інший результат (ФВ-16.9).
CREATE TABLE ext.RawDataPoint
(
    Id             bigint         IDENTITY(1,1) NOT NULL,
    SourceEntityId int            NOT NULL,
    SourcePath     nvarchar(400)  NOT NULL,
    [Timestamp]    datetime2(3)   NOT NULL,
    ValueNumeric   decimal(34,16) NULL,
    ValueString    nvarchar(1000) NULL,
    UnitId         int            NULL,
    Quality        nvarchar(32)   NULL,
    RetrievedAt    datetime2(3)   NOT NULL,
    CollectionRunId bigint        NOT NULL,
    CONSTRAINT PK_RawDataPoint PRIMARY KEY (Id),
    -- Ідемпотентність збору за природним ключем (ФВ-11.3)
    CONSTRAINT UQ_RawDataPoint UNIQUE (SourceEntityId, SourcePath, [Timestamp]),
    CONSTRAINT FK_RDP_Entity FOREIGN KEY (SourceEntityId) REFERENCES ext.SourceEntity (Id),
    CONSTRAINT FK_RDP_Unit   FOREIGN KEY (UnitId)         REFERENCES uom.Unit (Id)
);
GO

-- HSE301 M2 (FEATURE-HSE301-VIEW §4.4, D-171): прив'язка «атрибут → колонка,
-- вікно = рядок». НЕ режим ext.EntityFieldMap: той має фіксованого адресата
-- рядка й UQ(SourceEntityId, SourceField), а тут один атрибут обслуговує
-- багато рядків, і вікно береться з самого рядка (колонки Start/End).
CREATE TABLE ext.RowWindowMap
(
    Id                  int           IDENTITY(1,1) NOT NULL,
    TableDefId          int           NOT NULL,
    TargetColumnDefId   int           NOT NULL,   -- Decimal-колонка (Volume_Sm3)
    StartColumnDefId    int           NOT NULL,   -- Date-колонка початку, час проєкту
    EndColumnDefId      int           NOT NULL,   -- Date-колонка кінця (виключно)
    SelectorColumnDefId int           NULL,       -- колонка, що обирає атрибут (PiSourceKey)
    Summary             tinyint       NOT NULL,   -- 0 Total | 1 Average | 2 Minimum | 3 Maximum | 4 Count
    IsStep              bit           NOT NULL CONSTRAINT DF_RWM_Step DEFAULT(0),
    -- Розрив між точками (с), довший за який відрізок — прогалина (§4.1);
    -- NULL — порога немає. Секунди, а не time: time не вміщає понад добу.
    MaxGapSeconds       int           NULL,
    TargetUnitId        int           NOT NULL,
    MinPercentGood      decimal(5,2)  NOT NULL CONSTRAINT DF_RWM_MinGood DEFAULT(95),  -- нижче — Partial
    RefetchWithinDays   int           NOT NULL CONSTRAINT DF_RWM_Refetch DEFAULT(7),   -- пізні дані PI
    IsActive            bit           NOT NULL CONSTRAINT DF_RWM_Act DEFAULT(1),
    RowVersion          rowversion    NOT NULL,
    CONSTRAINT PK_RowWindowMap PRIMARY KEY (Id),
    -- Одна прив'язка на колонку-ціль: дві писали б у ту саму комірку.
    CONSTRAINT UQ_RowWindowMap_Target UNIQUE (TableDefId, TargetColumnDefId),
    CONSTRAINT FK_RWM_Table FOREIGN KEY (TableDefId) REFERENCES cfg.TableDef (Id),
    -- ⛔ Складені ключі на UQ_ColumnDef_ForFk (як FK_CellValue_Column): колонка
    -- вікна чи селектор із чужої таблиці не пройде.
    CONSTRAINT FK_RWM_Target   FOREIGN KEY (TableDefId, TargetColumnDefId)   REFERENCES cfg.ColumnDef (TableDefId, Id),
    CONSTRAINT FK_RWM_Start    FOREIGN KEY (TableDefId, StartColumnDefId)    REFERENCES cfg.ColumnDef (TableDefId, Id),
    CONSTRAINT FK_RWM_End      FOREIGN KEY (TableDefId, EndColumnDefId)      REFERENCES cfg.ColumnDef (TableDefId, Id),
    CONSTRAINT FK_RWM_Selector FOREIGN KEY (TableDefId, SelectorColumnDefId) REFERENCES cfg.ColumnDef (TableDefId, Id),
    CONSTRAINT FK_RWM_Unit     FOREIGN KEY (TargetUnitId) REFERENCES uom.Unit (Id),
    CONSTRAINT CK_RWM_Summary CHECK (Summary BETWEEN 0 AND 4),
    CONSTRAINT CK_RWM_Window  CHECK (StartColumnDefId <> EndColumnDefId),
    CONSTRAINT CK_RWM_Policy  CHECK (MinPercentGood BETWEEN 0 AND 100
                                     AND RefetchWithinDays BETWEEN 0 AND 366
                                     AND (MaxGapSeconds IS NULL OR MaxGapSeconds > 0))
);
GO

-- Значення селектора → атрибут. SelectorValue = NULL — джерело для всіх рядків.
CREATE TABLE ext.RowWindowSource
(
    Id             int           IDENTITY(1,1) NOT NULL,
    RowWindowMapId int           NOT NULL,
    SelectorValue  nvarchar(100) NULL,
    SourceEntityId int           NOT NULL,
    SourceField    nvarchar(200) NOT NULL,
    SourceUnitId   int           NOT NULL,
    CONSTRAINT PK_RowWindowSource PRIMARY KEY (Id),
    -- ⛔ Без фільтра IS NOT NULL навмисно: унікальний індекс вважає NULL рівними,
    -- тож джерело «для всіх рядків» у прив'язки теж рівно одне.
    CONSTRAINT UQ_RowWindowSource UNIQUE (RowWindowMapId, SelectorValue),
    CONSTRAINT FK_RWS_Map    FOREIGN KEY (RowWindowMapId) REFERENCES ext.RowWindowMap (Id),
    CONSTRAINT FK_RWS_Entity FOREIGN KEY (SourceEntityId) REFERENCES ext.SourceEntity (Id),
    CONSTRAINT FK_RWS_Unit   FOREIGN KEY (SourceUnitId)   REFERENCES uom.Unit (Id)
);
GO

-- Провенанс кожного підтягування (§4.4, §8.3); лише додається — нове
-- підтягування тієї самої комірки знімає IsCurrent з попереднього.
-- ⛔ FK на doc.TableInstance НЕМАЄ: arc.usp_ArchiveYear звільняє doc.* через
-- TRUNCATE … WITH (PARTITIONS), а TRUNCATE таблиці, на яку посилається ключ,
-- SQL Server відхиляє.
CREATE TABLE ext.RowWindowValue
(
    PeriodKey        int            NOT NULL,
    Id               bigint         IDENTITY(1,1) NOT NULL,
    TableInstanceId  bigint         NOT NULL,
    RowKey           nvarchar(100)  NOT NULL,
    ColumnDefId      int            NOT NULL,
    RowWindowMapId   int            NOT NULL,
    SourceEntityId   int            NOT NULL,
    SourceField      nvarchar(200)  NOT NULL,
    FromUtc          datetime2(3)   NOT NULL,
    ToUtc            datetime2(3)   NOT NULL,
    Summary          tinyint        NOT NULL,
    ComputedBy       tinyint        NOT NULL,   -- 0 Local | 1 Server
    ValueSource      decimal(34,16) NULL,       -- в одиниці джерела
    SourceUnitSymbol nvarchar(64)   NULL,
    ValueTarget      decimal(34,16) NULL,       -- в одиниці колонки
    TargetUnitId     int            NOT NULL,
    ConversionFactor decimal(34,16) NULL,       -- множник межі (§4.2)
    PointCount       int            NOT NULL,
    PercentGood      decimal(5,2)   NULL,
    Status           nvarchar(32)   NOT NULL,
    ErrorCode        varchar(32)    NULL,
    RetrievedAt      datetime2(3)   NOT NULL,
    IsCurrent        bit            NOT NULL CONSTRAINT DF_RWV_Current DEFAULT(1),
    CONSTRAINT PK_RowWindowValue PRIMARY KEY CLUSTERED (PeriodKey, Id) ON ps_ByPeriodKey(PeriodKey),
    CONSTRAINT FK_RWV_Map    FOREIGN KEY (RowWindowMapId) REFERENCES ext.RowWindowMap (Id),
    CONSTRAINT FK_RWV_Entity FOREIGN KEY (SourceEntityId) REFERENCES ext.SourceEntity (Id),
    CONSTRAINT FK_RWV_Column FOREIGN KEY (ColumnDefId)    REFERENCES cfg.ColumnDef (Id),
    CONSTRAINT FK_RWV_Unit   FOREIGN KEY (TargetUnitId)   REFERENCES uom.Unit (Id),
    CONSTRAINT CK_RWV_Status CHECK (Status IN (N'Fetched', N'Partial', N'NoData', N'KeptManual',
                                               N'SourceError', N'InvalidWindow', N'NotApplicable')),
    CONSTRAINT CK_RWV_Kinds   CHECK (Summary BETWEEN 0 AND 4 AND ComputedBy BETWEEN 0 AND 1),
    CONSTRAINT CK_RWV_Numbers CHECK (PointCount >= 0 AND (PercentGood IS NULL OR PercentGood BETWEEN 0 AND 100))
) ON ps_ByPeriodKey(PeriodKey);
GO

-- Чинне значення комірки — рівно одне. UNIQUE і з PeriodKey першим: унікальний
-- індекс партиційованої таблиці мусить містити ключ партиції (§4.4 мав тут
-- неунікальний IX без PeriodKey — посилено при реалізації M2).
CREATE UNIQUE INDEX UX_RowWindowValue_Current
    ON ext.RowWindowValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId)
    WHERE IsCurrent = 1 ON ps_ByPeriodKey(PeriodKey);
GO

-- HSE301 M5 (FEATURE-HSE301-VIEW §4.7.3, D-186): мапінг «шаблон подій джерела →
-- динамічна таблиця документа». Подія сама стає рядком — тому НЕ режим
-- ext.EntityFieldMap (фіксований адресат рядка). Ціль — лише таблиця з
-- RowMode = Dynamic, $start/$end обов'язкові: тримає домен (SourceEventMap).
CREATE TABLE ext.SourceEventMap
(
    Id              int           IDENTITY(1,1) NOT NULL,
    SourceEntityId  int           NOT NULL,   -- сутність = шаблон подій (Code — з каталогу)
    DocumentId      bigint        NOT NULL,   -- документ ділянки, куди лягають події
    TableDefId      int           NOT NULL,   -- лише динамічна таблиця
    FilterAttribute nvarchar(200) NULL,       -- звуження: події лише цієї ділянки чи факела
    FilterScope     tinyint       NULL,       -- 0 Event | 1 PrimaryElement
    FilterValue     nvarchar(400) NULL,
    VolumeMode      tinyint       NOT NULL,   -- 0 None | 1 EventAttribute | 2 RowWindow (§4.7.5)
    IsActive        bit           NOT NULL CONSTRAINT DF_SEM_Act DEFAULT(1),
    RowVersion      rowversion    NOT NULL,
    CONSTRAINT PK_SourceEventMap PRIMARY KEY (Id),
    -- Два мапінги того самого шаблону в ту саму таблицю писали б кожну подію двічі.
    CONSTRAINT UQ_SourceEventMap UNIQUE (SourceEntityId, DocumentId, TableDefId),
    CONSTRAINT FK_SEM_Entity   FOREIGN KEY (SourceEntityId) REFERENCES ext.SourceEntity (Id),
    CONSTRAINT FK_SEM_Document FOREIGN KEY (DocumentId)     REFERENCES doc.Document (Id),
    CONSTRAINT FK_SEM_Table    FOREIGN KEY (TableDefId)     REFERENCES cfg.TableDef (Id),
    CONSTRAINT CK_SEM_VolumeMode CHECK (VolumeMode BETWEEN 0 AND 2),
    -- Звуження — три значення разом або жодного.
    CONSTRAINT CK_SEM_Filter CHECK ((FilterAttribute IS NULL AND FilterScope IS NULL AND FilterValue IS NULL)
                                 OR (FilterAttribute IS NOT NULL AND FilterScope BETWEEN 0 AND 1 AND FilterValue IS NOT NULL))
);
GO

-- «Атрибут → колонка». Зарезервовані атрибути: $start, $end, $name.
CREATE TABLE ext.SourceEventFieldMap
(
    Id                int           IDENTITY(1,1) NOT NULL,
    SourceEventMapId  int           NOT NULL,
    TargetColumnDefId int           NOT NULL,
    SourceAttribute   nvarchar(200) NOT NULL,   -- ім'я з каталогу шаблону
    AttributeScope    tinyint       NOT NULL,   -- 0 Event | 1 PrimaryElement
    ValueKind         tinyint       NOT NULL,   -- 0 Direct | 1 LookupByCode | 2 LookupByName | 3 ValueMap
    SourceUnitId      int           NULL,
    TargetUnitId      int           NULL,
    CONSTRAINT PK_SourceEventFieldMap PRIMARY KEY (Id),
    -- Одне поле на колонку: два атрибути в ту саму комірку — значення залежить від порядку обходу.
    CONSTRAINT UQ_SEFM_Target UNIQUE (SourceEventMapId, TargetColumnDefId),
    CONSTRAINT FK_SEFM_Map        FOREIGN KEY (SourceEventMapId)  REFERENCES ext.SourceEventMap (Id),
    CONSTRAINT FK_SEFM_Column     FOREIGN KEY (TargetColumnDefId) REFERENCES cfg.ColumnDef (Id),
    CONSTRAINT FK_SEFM_SourceUnit FOREIGN KEY (SourceUnitId)      REFERENCES uom.Unit (Id),
    CONSTRAINT FK_SEFM_TargetUnit FOREIGN KEY (TargetUnitId)      REFERENCES uom.Unit (Id),
    CONSTRAINT CK_SEFM_Kinds CHECK (AttributeScope BETWEEN 0 AND 1 AND ValueKind BETWEEN 0 AND 3)
);
GO

-- Явна відповідність «значення джерела → запис довідника» (ValueKind = 3, §4.7.6).
-- ⚠ RegistryEntryId — int, як dic.RegistryEntry.Id (у домені long, у базі int через
-- HasConversion<int>, див. RegistryEntryConfiguration).
CREATE TABLE ext.SourceEventValueMap
(
    Id                    int           IDENTITY(1,1) NOT NULL,
    SourceEventFieldMapId int           NOT NULL,
    SourceValue           nvarchar(400) NOT NULL,
    RegistryEntryId       int           NOT NULL,
    CONSTRAINT PK_SourceEventValueMap PRIMARY KEY (Id),
    -- Зіставлення бази _CI_: «зима» і «ЗИМА» — одне значення.
    CONSTRAINT UQ_SEVM_Value UNIQUE (SourceEventFieldMapId, SourceValue),
    CONSTRAINT FK_SEVM_Field FOREIGN KEY (SourceEventFieldMapId) REFERENCES ext.SourceEventFieldMap (Id),
    CONSTRAINT FK_SEVM_Entry FOREIGN KEY (RegistryEntryId)       REFERENCES dic.RegistryEntry (Id)
);
GO

-- Подія джерела ↔ рядок: провенанс і стан синхронізації (§4.7.4).
-- ⛔ FK на doc.TableInstance НЕМАЄ — та сама причина, що в ext.RowWindowValue
-- (arc.usp_ArchiveYear звільняє doc.* через TRUNCATE … WITH (PARTITIONS)).
CREATE TABLE ext.SourceEventLink
(
    Id                bigint        IDENTITY(1,1) NOT NULL,
    SourceEventMapId  int           NOT NULL,
    SourceEventId     nvarchar(200) NOT NULL,   -- ID події в джерелі — ключ синхронізації
    PeriodKey         int           NULL,
    TableInstanceId   bigint        NULL,
    RowKey            nvarchar(100) NULL,       -- EF-<ID> або EF-<32 hex SHA-256>
    EventName         nvarchar(400) NULL,
    StartUtc          datetime2(3)  NOT NULL,
    EndUtc            datetime2(3)  NULL,       -- NULL — подія ще триває
    SourceModifiedUtc datetime2(3)  NULL,
    PrimaryElement    nvarchar(200) NULL,       -- M6: первинний елемент (Location/Equipment), Trim + UPPER; NULL — старий зв'язок, заповнює синк
    Status            nvarchar(32)  NOT NULL,
    KeptManualJson    nvarchar(max) NULL,       -- коди колонок, лишених за людиною (D-118)
    UnmappedJson      nvarchar(max) NULL,       -- [{column, value}] без відповідника
    FirstSeenAt       datetime2(3)  NOT NULL,
    LastSeenAt        datetime2(3)  NOT NULL,
    LastSyncAt        datetime2(3)  NOT NULL,
    RowVersion        rowversion    NOT NULL,
    CONSTRAINT PK_SourceEventLink PRIMARY KEY (Id),
    -- Повтор синхронізації не дублює ні зв'язку, ні рядка.
    CONSTRAINT UQ_SEL_Event UNIQUE (SourceEventMapId, SourceEventId),
    CONSTRAINT FK_SEL_Map FOREIGN KEY (SourceEventMapId) REFERENCES ext.SourceEventMap (Id),
    CONSTRAINT CK_SEL_Status CHECK (Status IN (N'Synced', N'Open', N'Missing', N'PeriodClosed', N'PeriodChanged',
                                               N'PeriodNotOpen', N'Unmapped', N'RowLimit')),
    -- Рядок — три значення разом або жодного.
    CONSTRAINT CK_SEL_Row CHECK ((PeriodKey IS NULL AND TableInstanceId IS NULL AND RowKey IS NULL)
                              OR (PeriodKey IS NOT NULL AND TableInstanceId IS NOT NULL AND RowKey IS NOT NULL)),
    -- Те саме правило, що SourceEventLink.IsTransitionAllowed: стани «рядок є»
    -- без рядка і стани «рядка ще немає» з рядком не бувають.
    CONSTRAINT CK_SEL_StatusRow CHECK ((Status NOT IN (N'Synced', N'Unmapped', N'Missing', N'PeriodChanged') OR TableInstanceId IS NOT NULL)
                                   AND (Status NOT IN (N'Open', N'PeriodNotOpen', N'RowLimit') OR TableInstanceId IS NULL))
);
GO

-- Реєстр подій (§10.4): «з якої події цей рядок».
CREATE INDEX IX_SEL_Row ON ext.SourceEventLink (TableInstanceId, RowKey);
GO

-- M6 (міграція HSE301M6SourceEventKey): повний природний ключ події — мапінг (= шаблон) + початок + первинний
-- елемент. Фільтрований: старі зв'язки (PrimaryElement NULL) не входять і не переписуються.
CREATE UNIQUE INDEX UX_SEL_NaturalKey ON ext.SourceEventLink (SourceEventMapId, StartUtc, PrimaryElement)
    WHERE PrimaryElement IS NOT NULL;
GO

-- D-465 (міграція D465SourceEventAttributeValues): «Дані з PI → Події» — сторінка зв'язків ОДНОГО мапінгу за вікном
-- початку, новіші першими (keyset StartUtc, Id). UX_SEL_NaturalKey фільтрований (старі зв'язки без елемента не входять),
-- тож без цього індексу — скан усіх зв'язків мапінгу за рік. Фільтри списку — у INCLUDE (без Key Lookup).
CREATE INDEX IX_SEL_MapStart ON ext.SourceEventLink (SourceEventMapId, StartUtc, Id)
    INCLUDE ([Status], PrimaryElement, EventName);
GO

-- D-465: значення атрибутів події PI за ОСТАННІМ прочитанням синку — те, що перегляд показує поруч із коміркою рядка
-- події. Пише лише SourceEventSyncJob одним MERGE (OPENJSON) на сторінку з 500 зв'язків і ЛИШЕ змінене (ValueHash —
-- SHA-256 канонічного вигляду; незмінене не переписується, ChangedAt — момент, коли значення вперше побачили), тож
-- щопрогінне перечитування року не дає записів. Атрибут, якого джерело для зв'язку сторінки більше не повертає,
-- знімається. ⚠ Без FK на ext.SourceEventLink (усі ключі моделі Restrict, а зв'язок видаляє синк): значення
-- знімаються тим самим кроком — у тій самій ADO-транзакції видалення рядка повною звіркою і тим самим прогоном для
-- зв'язку, знятого без рядка (передача братньому шаблону). Не партиційована й не посилається на doc.*, тож архівація
-- (TRUNCATE … WITH (PARTITIONS)) її не зачіпає.
CREATE TABLE ext.SourceEventAttributeValue
(
    LinkId            bigint          NOT NULL,   -- ext.SourceEventLink.Id
    Scope             tinyint         NOT NULL,   -- SourceEventAttributeScope: 0 Event, 1 PrimaryElement
    Attribute         nvarchar(200)   NOT NULL,
    ValueNumeric      decimal(34,16)  NULL,       -- одиниця джерела; поза діапазоном — лише текстом
    ValueText         nvarchar(4000)  NULL,
    IsTruncated       bit             NOT NULL,   -- текст довший за 4000: збережено початок, порівняння не робиться
    SourceUnit        nvarchar(64)    NULL,
    ValueHash         binary(32)      NOT NULL,
    SourceModifiedUtc datetime2(3)    NULL,       -- Modified події в PI на момент прочитання
    ChangedAt         datetime2(3)    NOT NULL,
    RunId             varchar(32)     NOT NULL,
    CONSTRAINT PK_SourceEventAttributeValue PRIMARY KEY (LinkId, Scope, Attribute),
    CONSTRAINT CK_SEAV_Scope CHECK (Scope BETWEEN 0 AND 1)
);
GO

-- ✎ 2026-11-24: ext.ConsistencyRule прибрано міграцією P1124DropConsistencyRule — правила нічної перевірки
-- узгодженості є кодом (ConsistencyCheckJob.KnownRules); таблиця не мала жодного читача чи записувача, на live 0 рядків.

-- Legacy-мапінг: усе, що знає про Excel і AF
CREATE TABLE ext.LegacySheetMapping
(
    Id         int           IDENTITY(1,1) NOT NULL,
    SheetDefId int           NOT NULL,
    LegacyName nvarchar(200) NOT NULL,   -- '7. Water Report'
    CONSTRAINT PK_LegacySheetMapping PRIMARY KEY (Id),
    CONSTRAINT UQ_LegacySheetMapping UNIQUE (SheetDefId),
    CONSTRAINT FK_LSM_Sheet FOREIGN KEY (SheetDefId) REFERENCES cfg.SheetDef (Id)
);
GO

CREATE TABLE ext.LegacyTableMapping
(
    Id                  int           IDENTITY(1,1) NOT NULL,
    TableDefId          int           NOT NULL,
    EventFrameTemplate  nvarchar(200) NULL,
    ElementTemplate     nvarchar(200) NULL,
    ElementName         nvarchar(200) NULL,
    TemplateRow         int           NULL,
    RowOffsetBase       int           NULL,
    CONSTRAINT PK_LegacyTableMapping PRIMARY KEY (Id),
    CONSTRAINT UQ_LegacyTableMapping UNIQUE (TableDefId),
    CONSTRAINT FK_LTM_Table FOREIGN KEY (TableDefId) REFERENCES cfg.TableDef (Id)
);
GO

CREATE TABLE ext.LegacyRowMapping
(
    Id               int           IDENTITY(1,1) NOT NULL,
    RowDefId         int           NOT NULL,
    AfAttributeName  nvarchar(100) NULL,   -- 'Attribute_0010'
    ExcelRow         int           NULL,
    CONSTRAINT PK_LegacyRowMapping PRIMARY KEY (Id),
    CONSTRAINT UQ_LegacyRowMapping UNIQUE (RowDefId),
    CONSTRAINT FK_LRM_Row FOREIGN KEY (RowDefId) REFERENCES cfg.RowDef (Id)
);
GO

CREATE TABLE ext.LegacyColumnMapping
(
    Id                int           IDENTITY(1,1) NOT NULL,
    ColumnDefId       int           NOT NULL,
    -- Позиція поля в ;-рядку. Порядок індивідуальний для кожної з ~90 таблиць —
    -- потрібен для валідації міграції (ІНТ-11).
    LegacyFieldIndex  int           NULL,
    LegacyExcelColumn nvarchar(10)  NULL,
    AfAttributeName   nvarchar(100) NULL,
    CONSTRAINT PK_LegacyColumnMapping PRIMARY KEY (Id),
    CONSTRAINT UQ_LegacyColumnMapping UNIQUE (ColumnDefId),
    CONSTRAINT FK_LCM_Column FOREIGN KEY (ColumnDefId) REFERENCES cfg.ColumnDef (Id)
);
GO
```

### `ext.WaitingCellValue` — значення джерела, що чекають повернення погодженого місяця

Міграція `WV01WaitingCellValue`. Один рядок на комірку й вид джерела; зникає, коли значення записано або воно вже не чекає.
Без зовнішніх ключів на `doc.*` (архівація). Нових прав БД не потрібно.

```sql
CREATE TABLE ext.WaitingCellValue
(
    PeriodKey       int           NOT NULL,   -- період екземпляра-власника комірки
    TableInstanceId bigint        NOT NULL,
    RowKey          nvarchar(100) NOT NULL,
    ColumnDefId     int           NOT NULL,
    Origin          tinyint       NOT NULL,   -- 1 збір, 2 подія, 3 вікно рядка, 4 дозвіл
    DocumentId      bigint        NOT NULL,
    TableDefId      int           NOT NULL,
    Value           nvarchar(max) NULL,       -- як текст; NULL = джерело очищує комірку
    Reason          tinyint       NOT NULL,   -- 1 погоджений місяць, 2 конфлікт, 3 місяць закрито, 4 потрібне підтвердження, 5 відхилено
    BlockersJson    nvarchar(max) NOT NULL,   -- аркуші, копії й місяці, що блокують
    SourceEntityId  int           NULL,
    MapId           int           NULL,
    Since           datetime2(3)  NOT NULL,   -- з якого часу чекає саме це значення
    LastSeenAt      datetime2(3)  NOT NULL,
    LeftAt          datetime2(3)  NULL,       -- людина вирішила лишити погоджене; стосується Value, інше число стирає
    LeftByUserId    int           NULL,
    LeftApproved    nvarchar(max) NULL,       -- що стояло в комірці тоді; інше погоджене число робить рішення недійсним
    RowVersion      rowversion    NOT NULL,   -- росте на кожне «ще чекає»: старіший прохід рядка не прибере
    BlockersHash    binary(32)    NOT NULL,   -- SHA-256 від BlockersJson: перелік документів рахує за ним, тексту не читає
    CONSTRAINT PK_WaitingCellValue PRIMARY KEY (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin),
    CONSTRAINT CK_WCV_Kinds CHECK (Origin BETWEEN 1 AND 4 AND Reason BETWEEN 1 AND 5),
    CONSTRAINT CK_WCV_Blockers CHECK (ISJSON(BlockersJson) = 1),
    CONSTRAINT CK_WCV_Hash CHECK (BlockersHash = CAST(HASHBYTES('SHA2_256', BlockersJson) AS binary(32))),
    CONSTRAINT CK_WCV_Left CHECK ((LeftAt IS NULL AND LeftByUserId IS NULL) OR (LeftAt IS NOT NULL AND LeftByUserId IS NOT NULL))
);
CREATE INDEX IX_WaitingCellValue_Document ON ext.WaitingCellValue (DocumentId, TableDefId, PeriodKey);
CREATE INDEX IX_WaitingCellValue_Source ON ext.WaitingCellValue (SourceEntityId, MapId);
CREATE INDEX IX_WaitingCellValue_Undecided ON ext.WaitingCellValue (DocumentId, BlockersHash) INCLUDE (TableDefId, LastSeenAt, LeftAt)
    WHERE LeftAt IS NULL;
-- Місяці, які називає набір блокувань (ключ — SHA-256 його тексту; рядок не змінюється). Пише той самий запис, що й значення;
-- набори, яких не називає жодне значення, прибирає нічна перевірка. CopyKey 0 — оригінал аркуша.
CREATE TABLE ext.WaitingBlockerMonth
(
    BlockersHash    binary(32)    NOT NULL,
    SheetDefId      int           NOT NULL,
    CopyKey         bigint        NOT NULL,
    PeriodKey       int           NOT NULL,
    CONSTRAINT PK_WaitingBlockerMonth PRIMARY KEY (BlockersHash, SheetDefId, CopyKey, PeriodKey)
);
-- Та сама міграція: стани документа одним діапазоном.
CREATE INDEX IX_ApprovalState_Document ON wf.ApprovalState (DocumentId, PeriodKey) INCLUDE (SheetDefId, SheetCopyId, Status, ReopenedAt);
```

---

<a id="wf"></a>
## 10. `wf` — робочий процес

```sql
CREATE TABLE wf.ApprovalRoute
(
    Id                int           IDENTITY(1,1) NOT NULL,
    Code              nvarchar(64)  NOT NULL,
    NameL10n          nvarchar(max) NOT NULL,
    -- Друга половина області дії маршруту (ФВ-5.17, A2ApprovalRouteProject):
    -- маршрут неіснуючого проєкту ніколи не спрацював би, і знайшли б це
    -- лише тоді, коли документ не затверджується.
    ProjectId         int           NULL,
    TemplateVersionId int           NULL,
    IsActive          bit           NOT NULL CONSTRAINT DF_AR_Act DEFAULT(1),
    CONSTRAINT PK_ApprovalRoute PRIMARY KEY (Id),
    CONSTRAINT UQ_ApprovalRoute UNIQUE (Code),
    CONSTRAINT FK_AR_Project FOREIGN KEY (ProjectId) REFERENCES doc.Project (Id)
);
GO

-- Резолюція маршруту — запит виду «ProjectId = @p OR ProjectId IS NULL»,
-- виконується на кожне подання й затвердження.
CREATE INDEX IX_ApprovalRoute_Scope ON wf.ApprovalRoute (ProjectId, TemplateVersionId);
GO

CREATE TABLE wf.ApprovalStep
(
    Id              int          IDENTITY(1,1) NOT NULL,
    ApprovalRouteId int          NOT NULL,
    Ordinal         int          NOT NULL,
    RoleId          int          NOT NULL,
    IsOptional      bit          NOT NULL CONSTRAINT DF_AS_Opt DEFAULT(0),
    CONSTRAINT PK_ApprovalStep PRIMARY KEY (Id),
    CONSTRAINT UQ_ApprovalStep UNIQUE (ApprovalRouteId, Ordinal),
    CONSTRAINT FK_AS_Route FOREIGN KEY (ApprovalRouteId) REFERENCES wf.ApprovalRoute (Id)
);
GO

-- Гранулярність — АРКУШ × ПЕРІОД (D-38), не документ цілком
CREATE TABLE wf.ApprovalState
(
    Id                bigint        IDENTITY(1,1) NOT NULL,
    DocumentId        bigint        NOT NULL,
    SheetDefId        int           NOT NULL,
    PeriodKey         int           NOT NULL,
    Status            tinyint       NOT NULL,   -- DocumentStatus
    CurrentStepId     int           NULL,
    SubmittedAt       datetime2(3)  NULL,
    SubmittedByUserId int           NULL,
    ApprovedAt        datetime2(3)  NULL,
    ApprovedByUserId  int           NULL,
    RejectedReason    nvarchar(1000) NULL,
    ReopenedAt        datetime2(3)  NULL,
    ReopenedByUserId  int           NULL,
    ReopenReason      nvarchar(1000) NULL,
    RowVersion        rowversion    NOT NULL,
    ApprovedBindingSetId int        NULL,       -- R4: result bindings of the approval; NULL - the present ones apply
    ApprovedRowMark   bigint        NULL,       -- R4: rows with a larger id are later than the approval
    CONSTRAINT PK_ApprovalState PRIMARY KEY (Id),
    CONSTRAINT UQ_ApprovalState UNIQUE (DocumentId, SheetDefId, PeriodKey),
    CONSTRAINT FK_ApprState_Doc   FOREIGN KEY (DocumentId) REFERENCES doc.Document (Id),
    CONSTRAINT FK_ApprState_Sheet FOREIGN KEY (SheetDefId) REFERENCES cfg.SheetDef (Id),
    CONSTRAINT FK_ApprState_BindingSet FOREIGN KEY (ApprovedBindingSetId) REFERENCES cfg.ApprovedBindingSet (Id),
    -- R4: only an approved sheet holds content
    CONSTRAINT CK_ApprState_Content CHECK (Status = 2 OR (ApprovedBindingSetId IS NULL AND ApprovedRowMark IS NULL)),
    -- Reopen вимагає причини (D-67)
    CONSTRAINT CK_ApprState_Reopen CHECK (ReopenedAt IS NULL OR ReopenReason IS NOT NULL)
);
GO

-- R4: rows hidden in an approved month (added to the year after the approval); written by the script for old approvals only
CREATE TABLE wf.ApprovedHiddenRow
(
    ApprovalStateId bigint NOT NULL,
    TableRowId      bigint NOT NULL,   -- doc.TableRow, no foreign key: the archive moves rows away
    CONSTRAINT PK_ApprovedHiddenRow PRIMARY KEY (ApprovalStateId, TableRowId),
    CONSTRAINT FK_ApprHiddenRow_State FOREIGN KEY (ApprovalStateId) REFERENCES wf.ApprovalState (Id)
);
GO

-- Common columns a template version added after the approval: written by the move of the document to the new version, removed by the
-- return of the month. The month neither shows nor counts them, and its approval does not protect them. Migration LC01.
CREATE TABLE wf.ApprovedLateColumn
(
    ApprovalStateId bigint NOT NULL,
    ColumnDefId     int    NOT NULL,   -- cfg.ColumnDef, no foreign key: a discarded version deletes columns
    CONSTRAINT PK_ApprovedLateColumn PRIMARY KEY (ApprovalStateId, ColumnDefId),
    CONSTRAINT FK_ApprLateColumn_State FOREIGN KEY (ApprovalStateId) REFERENCES wf.ApprovalState (Id)
);
GO

-- Журнал переходів стану (BE-11): лише вставка, тим самим комітом, що й зміна
-- wf.ApprovalState. ⚠ Починається ПОРОЖНІМ — переходи до міграції
-- BE11ApprovalEvent не відновлювалися.
CREATE TABLE wf.ApprovalEvent
(
    Id          bigint         IDENTITY(1,1) NOT NULL,
    DocumentId  bigint         NOT NULL,
    SheetDefId  int            NOT NULL,
    PeriodKey   int            NOT NULL,
    FromStatus  tinyint        NOT NULL,   -- DocumentStatus ДО дії
    ToStatus    tinyint        NOT NULL,   -- DocumentStatus після дії
    Action      tinyint        NOT NULL,   -- ApprovalAction: 1 Submit, 2 Approve, 3 ApproveStep, 4 Reject, 5 Reopen
    ByUserId    int            NULL,       -- NULL — системний перехід; зовнішнього ключа немає
    At          datetime2(3)   NOT NULL,
    Reason      nvarchar(1000) NULL,
    StepOrdinal int            NULL,       -- лише на діях затвердження за маршрутом
    CONSTRAINT PK_ApprovalEvent PRIMARY KEY (Id),
    CONSTRAINT FK_ApprEvent_Doc   FOREIGN KEY (DocumentId) REFERENCES doc.Document (Id),
    CONSTRAINT FK_ApprEvent_Sheet FOREIGN KEY (SheetDefId) REFERENCES cfg.SheetDef (Id)
);
CREATE INDEX IX_ApprovalEvent_Document ON wf.ApprovalEvent (DocumentId, PeriodKey, At DESC);
GO

CREATE TABLE wf.ValidationResult
(
    Id           bigint        IDENTITY(1,1) NOT NULL,
    DocumentId   bigint        NOT NULL,
    PeriodKey    int           NOT NULL,
    RunAt        datetime2(3)  NOT NULL,
    ErrorCount   int           NOT NULL,
    WarningCount int           NOT NULL,
    InfoCount    int           NOT NULL,
    MessagesJson nvarchar(max) NOT NULL,
    CONSTRAINT PK_ValidationResult PRIMARY KEY (Id),
    CONSTRAINT FK_VRes_Doc FOREIGN KEY (DocumentId) REFERENCES doc.Document (Id)
);
GO
```

---

<a id="sec"></a>
## 11. `sec` — безпека

```sql
CREATE TABLE sec.PasswordPolicy
(
    Id                  int          IDENTITY(1,1) NOT NULL,
    Code                nvarchar(64) NOT NULL,
    MinLength           int          NOT NULL CONSTRAINT DF_PwdP_Len DEFAULT(12),
    RequireUpper        bit          NOT NULL CONSTRAINT DF_PwdP_Up  DEFAULT(1),
    RequireDigit        bit          NOT NULL CONSTRAINT DF_PwdP_Dig DEFAULT(1),
    RequireSpecial      bit          NOT NULL CONSTRAINT DF_PwdP_Spc DEFAULT(0),
    MaxFailedAttempts   int          NOT NULL CONSTRAINT DF_PwdP_Att DEFAULT(5),
    LockoutMinutes      int          NOT NULL CONSTRAINT DF_PwdP_Lck DEFAULT(15),
    ExpirationDays      int          NULL,
    CONSTRAINT PK_PasswordPolicy PRIMARY KEY (Id),
    CONSTRAINT UQ_PasswordPolicy UNIQUE (Code)
);
GO

CREATE TABLE sec.[User]
(
    Id             int           IDENTITY(1,1) NOT NULL,
    UserName       nvarchar(200) NOT NULL,
    DisplayName    nvarchar(200) NOT NULL,
    Email          nvarchar(320) NULL,
    Provider       tinyint       NOT NULL,   -- AuthProvider
    -- Заповнений лише для Windows; у локальних SID немає — і саме тому
    -- автором дії в аудиті є UserId, а не SID (R-A2).
    WindowsSid     nvarchar(200) NULL,
    PasswordHash   nvarchar(400) NULL,
    PasswordPolicyId int         NULL,
    -- Перевіряється на КОЖЕН запит: відкликання прав діє негайно
    SecurityStamp  nvarchar(64)  NOT NULL,
    FailedAttempts int           NOT NULL CONSTRAINT DF_User_Failed DEFAULT(0),
    LockedUntil    datetime2(3)  NULL,
    -- Останній УСПІШНИЙ вхід, UTC (BE-12); ставиться лише входом, не запитом.
    LastSignInAt   datetime2(3)  NULL,
    -- Пароль виданий разово і має бути змінений при першому вході (D-97).
    -- Доки прапорець стоїть, дозволені лише зміна пароля і вихід.
    MustChangePassword bit       NOT NULL CONSTRAINT DF_User_MustChg DEFAULT(0),
    -- Технічний обліковий запис первинного налаштування. Вимикається
    -- автоматично, щойно з'явився хоч один активний доменний адміністратор.
    IsBootstrapAdmin bit         NOT NULL CONSTRAINT DF_User_Bootstrap DEFAULT(0),
    -- Отримує алерти про збої (D-125). Лише для записів із заповненим Email:
    -- увімкнений адресат, якому нічого не надсилається, виглядає налаштованим.
    ReceivesAlerts bit           NOT NULL CONSTRAINT DF_User_Alerts DEFAULT(0),
    IsActive       bit           NOT NULL CONSTRAINT DF_User_Active DEFAULT(1),
    CreatedAt      datetime2(3)  NOT NULL,
    CreatedByUserId int          NULL,
    CONSTRAINT PK_User PRIMARY KEY (Id),
    CONSTRAINT UQ_User_Name UNIQUE (UserName),
    CONSTRAINT FK_User_Policy FOREIGN KEY (PasswordPolicyId) REFERENCES sec.PasswordPolicy (Id),
    CONSTRAINT CK_User_Provider CHECK
        ((Provider = 0 AND WindowsSid IS NOT NULL AND PasswordHash IS NULL) OR
         (Provider = 1 AND PasswordHash IS NOT NULL AND WindowsSid IS NULL))
);
GO

CREATE UNIQUE INDEX UX_User_Sid ON sec.[User] (WindowsSid) WHERE WindowsSid IS NOT NULL;
GO

-- Bootstrap-адміністратор може бути лише один і лише локальний (D-97).
CREATE UNIQUE INDEX UX_User_Bootstrap ON sec.[User] (IsBootstrapAdmin)
    WHERE IsBootstrapAdmin = 1;
GO

-- Сеанс симуляції «очима користувача» (D-96). Симуляція — ЛИШЕ ЧИТАННЯ:
-- будь-яка спроба запису під нею відхиляється EditDenyReason.SimulationReadOnly.
-- Запис у цю таблицю обов'язковий: інакше «подивитися очима» стає способом
-- безслідно переглянути чужі дані.
CREATE TABLE aud.SimulationSession
(
    Id             bigint       IDENTITY(1,1) NOT NULL,
    ActorUserId    int          NOT NULL,   -- хто симулює
    SubjectUserId  int          NOT NULL,   -- чиїми очима
    Reason         nvarchar(1000) NOT NULL,
    StartedAt      datetime2(3) NOT NULL,
    EndedAt        datetime2(3) NULL,
    CONSTRAINT PK_SimSession PRIMARY KEY (Id),
    CONSTRAINT FK_SimSession_Actor   FOREIGN KEY (ActorUserId)   REFERENCES sec.[User] (Id),
    CONSTRAINT FK_SimSession_Subject FOREIGN KEY (SubjectUserId) REFERENCES sec.[User] (Id),
    CONSTRAINT CK_SimSession_NotSelf CHECK (ActorUserId <> SubjectUserId)
);
GO

CREATE INDEX IX_SimSession_Actor ON aud.SimulationSession (ActorUserId, StartedAt DESC);
GO

CREATE TABLE sec.Permission
(
    Code        nvarchar(64)  NOT NULL,
    [Group]     nvarchar(64)  NOT NULL,
    NameL10n    nvarchar(max) NOT NULL,
    -- Небезпечні права видаються окремо і не входять до складених ролей (ФВ-6.12)
    IsDangerous bit           NOT NULL CONSTRAINT DF_Perm_Dang DEFAULT(0),
    CONSTRAINT PK_Permission PRIMARY KEY (Code)
);
GO

CREATE TABLE sec.Role
(
    Id          int           IDENTITY(1,1) NOT NULL,
    Code        nvarchar(64)  NOT NULL,
    NameL10n    nvarchar(max) NOT NULL,
    IsBuiltIn   bit           NOT NULL CONSTRAINT DF_Role_Built DEFAULT(0),
    IsActive    bit           NOT NULL CONSTRAINT DF_Role_Act   DEFAULT(1),
    CONSTRAINT PK_Role PRIMARY KEY (Id),
    CONSTRAINT UQ_Role UNIQUE (Code)
);
GO

CREATE TABLE sec.RolePermission
(
    RoleId         int          NOT NULL,
    PermissionCode nvarchar(64) NOT NULL,
    CONSTRAINT PK_RolePermission PRIMARY KEY (RoleId, PermissionCode),
    CONSTRAINT FK_RolePerm_Role FOREIGN KEY (RoleId)         REFERENCES sec.Role (Id),
    CONSTRAINT FK_RolePerm_Perm FOREIGN KEY (PermissionCode) REFERENCES sec.Permission (Code)
);
GO

-- ⚠ Виправлено 2026-09-04 (Q-042). Попередня редакція мала UserId NOT NULL і
-- жодного поля під SID, через що ФВ-6.15 — «основний спосіб призначення для
-- доменних користувачів — НА AD-ГРУПУ (PrincipalSid), не на особу» — була
-- нездійсненною за побудовою. Сама вимога називає поле поіменно, тож бракувало
-- його саме СХЕМІ, а не сутності.
CREATE TABLE sec.RoleAssignment
(
    Id           int           IDENTITY(1,1) NOT NULL,
    UserId       int           NULL,       -- локальний користувач
    PrincipalSid nvarchar(200) NULL,       -- AD-група (ФВ-6.15)
    RoleId       int           NOT NULL,
    ScopeJson    nvarchar(max) NULL,       -- звуження за полями IsScopeField
    -- ⚠ ЄДИНЕ місце схеми, де межі ВКЛЮЧНІ з обох боків (D2-123). Тут дата не
    -- походить із міграції: її набирає адміністратор із наказу про підміну, у
    -- якому написано «до 31 травня». Напівінтервал відібрав би права на день
    -- раніше, ніж написано в наказі.
    ValidFrom    date          NULL,
    ValidTo      date          NULL,
    CONSTRAINT PK_RoleAssignment PRIMARY KEY (Id),
    -- Рівно один адресат: або особа, або група. Обидва разом зробили б
    -- призначення двозначним, жоден — «нічиїм».
    CONSTRAINT CK_RoleAssign_Principal CHECK
        ((UserId IS NOT NULL AND PrincipalSid IS NULL) OR
         (UserId IS NULL     AND PrincipalSid IS NOT NULL)),
    CONSTRAINT FK_RoleAssign_User FOREIGN KEY (UserId) REFERENCES sec.[User] (Id),
    CONSTRAINT FK_RoleAssign_Role FOREIGN KEY (RoleId) REFERENCES sec.Role (Id)
);
GO

-- Унікальність — двома фільтрованими індексами, а не одним UNIQUE: у складеному
-- ключі (UserId, RoleId) з NULL-адресатом дублікати не ловляться взагалі.
CREATE UNIQUE INDEX UQ_RoleAssignment_User ON sec.RoleAssignment (UserId, RoleId)
    WHERE UserId IS NOT NULL;
GO

CREATE UNIQUE INDEX UQ_RoleAssignment_Sid ON sec.RoleAssignment (PrincipalSid, RoleId)
    WHERE PrincipalSid IS NOT NULL;
GO

-- Успадкування Project → Sheet → Table → Column; IsDeny виграє ЗАВЖДИ (ФВ-6.6)
CREATE TABLE sec.ResourceGrant
(
    Id           int     IDENTITY(1,1) NOT NULL,
    RoleId       int     NOT NULL,
    ResourceKind tinyint NOT NULL,   -- ResourceKind
    ResourceId   int     NOT NULL,
    [Level]      tinyint NOT NULL,   -- GrantLevel
    IsDeny       bit     NOT NULL CONSTRAINT DF_Grant_Deny DEFAULT(0),
    CONSTRAINT PK_ResourceGrant PRIMARY KEY (Id),
    CONSTRAINT UQ_ResourceGrant UNIQUE (RoleId, ResourceKind, ResourceId),
    CONSTRAINT FK_Grant_Role FOREIGN KEY (RoleId) REFERENCES sec.Role (Id)
);
GO

CREATE TABLE sec.LoginAttempt
(
    Id         bigint        IDENTITY(1,1) NOT NULL,
    UserName   nvarchar(200) NOT NULL,
    Provider   tinyint       NOT NULL,
    IsSuccess  bit           NOT NULL,
    IpAddress  nvarchar(64)  NULL,
    AttemptedAt datetime2(3) NOT NULL,
    FailReason nvarchar(200) NULL,
    CONSTRAINT PK_LoginAttempt PRIMARY KEY (Id)
);
GO

CREATE INDEX IX_LoginAttempt_User ON sec.LoginAttempt (UserName, AttemptedAt DESC) ON [INDEXES];

-- ✎ 2026-12-02 (PT2-1, D-586): відкликані сеанси входу. Рядок живе до абсолютної межі сеансу (12 год від входу);
-- прострочені прибирає сам запис відкликання. Зовнішнього ключа на sec.[User] немає навмисно.
CREATE TABLE sec.RevokedSession
(
    SessionId uniqueidentifier NOT NULL,   -- заявка ecr:sid cookie сеансу
    UserId    int              NOT NULL,
    RevokedAt datetime2(3)     NOT NULL,
    ExpiresAt datetime2(3)     NOT NULL,
    Reason    nvarchar(32)     NOT NULL,   -- idle-client | idle-server
    CONSTRAINT PK_RevokedSession PRIMARY KEY (SessionId)
);
CREATE INDEX IX_RevokedSession_ExpiresAt ON sec.RevokedSession (ExpiresAt);
GO

-- Налаштування інтерфейсу користувача (BE-20, міграція BE20UserPreference):
-- ключ → JSON. Ключ — з білого списку обробника, значення до 8 КБ, до 200 ключів.
CREATE TABLE sec.UserPreference
(
    UserId    int           NOT NULL,
    [Key]     varchar(100)  NOT NULL,
    ValueJson nvarchar(max) NOT NULL,
    UpdatedAt datetime2(3)  NOT NULL,
    CONSTRAINT PK_UserPreference PRIMARY KEY (UserId, [Key]),
    CONSTRAINT FK_UserPreference_User FOREIGN KEY (UserId) REFERENCES sec.[User] (Id)
);
GO

CREATE TABLE sec.DataProtectionKey
(
    Id           int            IDENTITY(1,1) NOT NULL,
    FriendlyName nvarchar(max)  NULL,
    Xml          nvarchar(max)  NULL,
    CONSTRAINT PK_DataProtectionKey PRIMARY KEY (Id)
);
GO
```

> **Кільце ключів DataProtection (`MI-01`, `D-32`).** Форму таблиці диктує
> `Microsoft.AspNetCore.DataProtection.EntityFrameworkCore`: читає її власний
> провайдер пакета, і межі довжин тут були б нашою вигадкою. Наше рішення одне
> — схема `sec`, а не конвенційна `dbo`, і воно не про охайність.
>
> Без цієї таблиці ключі лежать у профілі облікового запису процесу: cookie,
> видана одним інстансом, для другого — шум (`D-32` не виконується), а під
> сервісною обліковкою без завантаженого профілю ключі ефемерні — кожен
> рестарт служби розлогінює всіх навіть на одному інстансі.
>
> ⚠ **Права.** У `Xml` лежить ключ, яким підписана сесія. Коли налаштовано
> сертифікат (`Auth:DataProtection:CertificateThumbprint`, той самий, що для
> HTTPS у `D14-08`), значення зашифроване ним. У режимі HTTP без сертифіката
> воно лежить **відкрито**, і єдиний захист — права: `SELECT`/`INSERT`/`UPDATE`
> лише обліковому запису служби, `DENY SELECT` решті. Застосунок у цьому режимі
> не мовчить: `/health/db` показує обмеження
> `health.db.limitation.dataProtectionKeys`.

---

<a id="aud"></a>
## 12. `aud` — аудит

> **Append-only.** Обліковий запис застосунку має тут лише `INSERT` і `SELECT`;
> `UPDATE`/`DELETE` відкликані явно — це реалізує «незмінний журнал» на рівні
> БД, а не «домовленості не робити `UPDATE`» (B01 §6.4).

```sql
CREATE TABLE aud.CellChange
(
    Id              bigint         IDENTITY(1,1) NOT NULL,
    ChangedAt       datetime2(3)   NOT NULL,   -- партиційний ключ (місяць зміни ≠ звітний період)
    PeriodKey       int            NOT NULL,
    DocumentId      bigint         NOT NULL,
    TableRowId      bigint         NOT NULL,
    RowKey          nvarchar(100)  NOT NULL,
    ColumnDefId     int            NOT NULL,
    OldValue        nvarchar(1000) NULL,
    NewValue        nvarchar(1000) NULL,
    ChangedByUserId int            NOT NULL,   -- НЕ SID (R-A2)
    Origin          nvarchar(32)   NOT NULL,   -- UserEdit | Import | Recalculation | Migration
    IsLateEdit      bit            NOT NULL CONSTRAINT DF_CellChange_Late DEFAULT(0),
    CorrelationId   nvarchar(64)   NULL,
    CONSTRAINT PK_CellChange PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
) ON ps_AuditByMonth(ChangedAt);
GO

CREATE INDEX IX_CellChange_Cell
    ON aud.CellChange (DocumentId, TableRowId, ColumnDefId, ChangedAt DESC)
    ON ps_AuditByMonth(ChangedAt);
GO

CREATE TABLE aud.StructureChange
(
    Id                bigint         IDENTITY(1,1) NOT NULL,
    ChangedAt         datetime2(3)   NOT NULL,
    TemplateVersionId int            NOT NULL,
    EntityType        nvarchar(64)   NOT NULL,
    EntityId          int            NOT NULL,
    ChangeClass       tinyint        NOT NULL,   -- ChangeClass
    Operation         nvarchar(32)   NOT NULL,
    OldJson           nvarchar(max)  NULL,
    NewJson           nvarchar(max)  NULL,
    ChangeReason      nvarchar(1000) NULL,
    ChangedByUserId   int            NOT NULL,
    CorrelationId     nvarchar(64)   NULL,
    CONSTRAINT PK_StructureChange PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
) ON ps_AuditByMonth(ChangedAt);
GO

CREATE TABLE aud.SecurityEvent
(
    Id              bigint        IDENTITY(1,1) NOT NULL,
    ChangedAt       datetime2(3)  NOT NULL,
    EventType       nvarchar(64)  NOT NULL,
    TargetUserId    int           NULL,
    TargetRoleId    int           NULL,
    DetailsJson     nvarchar(max) NULL,
    ChangedByUserId int           NOT NULL,
    CorrelationId   nvarchar(64)  NULL,
    CONSTRAINT PK_SecurityEvent PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
) ON ps_AuditByMonth(ChangedAt);
GO

CREATE TABLE aud.PublicationEvent
(
    Id              bigint         IDENTITY(1,1) NOT NULL,
    ChangedAt       datetime2(3)   NOT NULL,
    EntityType      nvarchar(64)   NOT NULL,   -- TemplateVersion | MethodologyVersion
    EntityId        int            NOT NULL,
    -- Diff РЕЗУЛЬТАТІВ на золотому наборі, не diff коду (ФВ-9.6)
    ResultDiffJson  nvarchar(max)  NULL,
    ChangeReason    nvarchar(1000) NOT NULL,
    ChangedByUserId int            NOT NULL,
    CONSTRAINT PK_PublicationEvent PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
) ON ps_AuditByMonth(ChangedAt);
GO

CREATE TABLE aud.ConsistencyIssue
(
    Id           bigint        IDENTITY(1,1) NOT NULL,
    DetectedAt   datetime2(3)  NOT NULL,
    Severity     tinyint       NOT NULL,
    RuleCode     nvarchar(64)  NOT NULL,
    EntityType   nvarchar(64)  NULL,
    EntityId     bigint        NULL,
    Message      nvarchar(2000) NOT NULL,
    DetailsJson  nvarchar(max) NULL,
    ResolvedAt   datetime2(3)  NULL,
    ResolvedByUserId int       NULL,
    CONSTRAINT PK_ConsistencyIssue PRIMARY KEY (Id)
);
GO
```

---

<a id="itg"></a>
## 13. `itg` — журнали інтеграції

```sql
CREATE TABLE itg.CollectionRun
(
    Id              bigint        IDENTITY(1,1) NOT NULL,
    SourceEntityId  int           NOT NULL,
    RangeFrom       datetime2(3)  NOT NULL,
    RangeTo         datetime2(3)  NOT NULL,
    StartedAt       datetime2(3)  NOT NULL,
    FinishedAt      datetime2(3)  NULL,
    PointsRetrieved int           NOT NULL CONSTRAINT DF_CRun_Points DEFAULT(0),
    Status          nvarchar(32)  NOT NULL,
    IsCatchUp       bit           NOT NULL CONSTRAINT DF_CRun_Catch DEFAULT(0),
    ErrorMessage    nvarchar(2000) NULL,
    TriggeredByUserId int         NULL,        -- NULL = за розкладом
    CONSTRAINT PK_CollectionRun PRIMARY KEY (Id),
    CONSTRAINT FK_CRun_Entity FOREIGN KEY (SourceEntityId) REFERENCES ext.SourceEntity (Id)
);
GO

-- Журнал покриття: ознака здоров'я — саме він, а не тиша (ІНТ-3.3)
CREATE TABLE itg.CollectionCoverage
(
    Id             bigint       IDENTITY(1,1) NOT NULL,
    SourceEntityId int          NOT NULL,
    CoveredFrom    datetime2(3) NOT NULL,
    CoveredTo      datetime2(3) NOT NULL,
    -- NULL — рядок-подія (пропуск, конфлікт, синк довідника), не прив'язаний до прогону (Q-186).
    CollectionRunId bigint      NULL,
    CONSTRAINT PK_CollectionCoverage PRIMARY KEY (Id),
    CONSTRAINT FK_CCov_Entity FOREIGN KEY (SourceEntityId)  REFERENCES ext.SourceEntity (Id),
    CONSTRAINT FK_CCov_Run    FOREIGN KEY (CollectionRunId) REFERENCES itg.CollectionRun (Id),
    -- Період, якого стосується статус; NULL — звичайне покриття інтервалу
    -- або подія синку довідника (довідник не живе за періодами).
    PeriodKey       int            NULL,
    -- ⛔ Чому інтервал НЕ перенесено в комірки (D-118) або що знайшов синк
    -- довідника (FEATURE-REGISTRY-SYNC S5). Допустимі значення — рівно
    -- CollectionCoverage.KnownStatuses (IntegrationLogs.cs, джерело правди).
    -- NULL — нічого незвичайного.
    -- Мовчазний пропуск тут найдорожчий: збір відпрацював, звіт склався, а
    -- числа за пізній інтервал у ньому немає.
    Status          nvarchar(64)   NULL,
    Details         nvarchar(1000) NULL
);
GO

-- Острови покриття джерела (P5, CollectionStore.ReadCoverageIslandsAsync):
-- лише успішні інтервали (Status IS NULL) однієї сутності в порядку CoveredTo.
-- Міграція Analiz1JobsCoverageIndexes.
CREATE INDEX IX_CollectionCoverage_SourceEntity_CoveredTo
    ON itg.CollectionCoverage (SourceEntityId, CoveredTo)
    INCLUDE (CoveredFrom)
    WHERE [Status] IS NULL;
GO

-- D-463 «Звідки це значення»: події матеріалізації однієї сутності за період (неповне покриття,
-- немає даних, стеля точок) — seek замість скану журналу на кожне відкриття інспектора.
-- Міграція D463RawDataReadIndexes.
CREATE INDEX IX_CollectionCoverage_PeriodEvents
    ON itg.CollectionCoverage (SourceEntityId, PeriodKey, Id)
    INCLUDE (Status, Details, CoveredFrom)
    WHERE [Status] IS NOT NULL AND [PeriodKey] IS NOT NULL;
GO

CREATE TABLE itg.ArchiveRun
(
    Id              bigint        IDENTITY(1,1) NOT NULL,
    ProjectId       int           NOT NULL,
    Direction       nvarchar(16)  NOT NULL,   -- ToArchive | FromArchive
    FromPeriodKey   int           NOT NULL,
    ToPeriodKey     int           NOT NULL,
    LastDonePeriodKey int         NULL,       -- для відновлення після збою (АРХ-3a)
    StartedAt       datetime2(3)  NOT NULL,
    FinishedAt      datetime2(3)  NULL,
    RowsMoved       bigint        NOT NULL CONSTRAINT DF_ARun_Rows DEFAULT(0),
    ChecksumSourceJson nvarchar(max) NULL,    -- три суми: COUNT, CHECKSUM_AGG, SUM
    ChecksumTargetJson nvarchar(max) NULL,
    Status          nvarchar(32)  NOT NULL,
    ErrorMessage    nvarchar(2000) NULL,
    TriggeredByUserId int         NULL,
    CONSTRAINT PK_ArchiveRun PRIMARY KEY (Id),
    CONSTRAINT FK_ARun_Project FOREIGN KEY (ProjectId) REFERENCES doc.Project (Id)
);
GO

CREATE TABLE itg.MaintenanceRun
(
    Id           bigint       IDENTITY(1,1) NOT NULL,
    JobCode      nvarchar(64) NOT NULL,
    StartedAt    datetime2(3) NOT NULL,
    FinishedAt   datetime2(3) NULL,
    Status       nvarchar(32) NOT NULL,
    DetailsJson  nvarchar(max) NULL,
    CONSTRAINT PK_MaintenanceRun PRIMARY KEY (Id)
);
GO

CREATE TABLE itg.JobProgress
(
    JobId      nvarchar(100) NOT NULL,
    JobCode    nvarchar(64)  NOT NULL,
    Percent    int           NOT NULL CONSTRAINT DF_JobP_Pct DEFAULT(0),
    Message    nvarchar(400) NULL,
    State      nvarchar(32)  NOT NULL,
    StartedAt  datetime2(3)  NOT NULL,
    UpdatedAt  datetime2(3)  NOT NULL,
    [Error]    nvarchar(2000) NULL,
    ErrorDetails  nvarchar(max) NULL,  -- H13 (JD01): the whole reason when Error left entries of a list out; at most 100,000 characters;
                                       -- read only for the details of one job, never by a list or a poll of a state
    Attempt       int           NULL,  -- BE-08: спроба від 1; NULL — ще не стартувала
    CorrelationId nvarchar(64)  NULL,  -- BE-08: той самий, що в лозі запиту й задачі
    CreatedAt     datetime2(3)  NULL,  -- BE-08: перша постановка; старт і перезапуск не чіпають; NULL — розклад
    ErrorCode     varchar(32)   NULL,  -- BE-08: код каталогу помилок провалу (ErrorCodes)
    DocumentId    bigint        NULL,  -- BE-08: документ задачі, з payload при постановці
    -- Процес-власник «{машина}/{GUID процесу}»: пишеться при постановці, старті
    -- й ручному перезапуску. На старті процесу активні рядки ПОПЕРЕДНІХ процесів
    -- цієї ж машини закриваються Failed незалежно від биття; рядки інших машин
    -- — лише за віком HeartbeatAt. NULL — рядок старший за колонку.
    -- Міграція Analiz1JobsCoverageIndexes.
    InstanceId    nvarchar(64)  NULL,
    -- Черга в базі (MI-02, D-208; міграція MI02JobQueue). Усе NULL, без backfill:
    -- Lane NULL — дзеркало Quartz, черга його не бере. Моменти — SYSUTCDATETIME().
    Lane              varchar(32)      NULL,  -- JobLanes: 'interactive', 'default', 'excel', 'recalc'
    Payload           nvarchar(max)    NULL,  -- JSON аргументів задачі
    AvailableAt       datetime2(3)     NULL,  -- коли можна брати; обов'язковий за Lane
    LeaseUntil        datetime2(3)     NULL,  -- кінець оренди Running
    ClaimToken        uniqueidentifier NULL,  -- токен оренди (fencing), новий на кожен claim
    TargetKey         nvarchar(200)    NULL,  -- «{ТипМаркера}~{ціль}»; NULL — без коалесценції
    CancelRequestedAt datetime2(3)     NULL,  -- запит скасування Running
    ReclaimCount      int              NULL,  -- переклейми після втраченої оренди, окремо від Attempt
    -- ✎ JQ-FIFO: порядок вставки (DEFAULT NEXT VALUE FOR itg.JobProgressEnqueueSeq) — розв'язує нічию
    -- AvailableAt у claim замість випадкового GUID у JobId. Міграція JQFifoEnqueueSeq; NULL — рядок до неї.
    EnqueueSeq        bigint           NULL,
    CONSTRAINT PK_JobProgress PRIMARY KEY (JobId),
    CONSTRAINT CK_JobProgress_QueueShape CHECK (Lane IS NULL OR AvailableAt IS NOT NULL)
);
GO

-- ⚠ Фільтровані індекси: кожна сесія, що пише в таблицю, — QUOTED_IDENTIFIER ON
-- і ANSI_NULLS ON (sqlcmd — лише з -I), інакше INSERT/UPDATE падає з 1934.
-- На ціль — щонайбільше одна Queued і одна Running («1 Running + 1 Queued позаду»);
-- 2601/2627 при переході в Running claim читає як «нічого не взяв» (D-208).
CREATE UNIQUE INDEX UX_JobProgress_Target_Queued
    ON itg.JobProgress (TargetKey) WHERE State = 'Queued' AND TargetKey IS NOT NULL;
CREATE UNIQUE INDEX UX_JobProgress_Target_Running
    ON itg.JobProgress (TargetKey) WHERE State = 'Running' AND TargetKey IS NOT NULL;
-- Claim: WHERE Lane IN (…) AND State … AND AvailableAt <= now ORDER BY AvailableAt, EnqueueSeq, JobId.
CREATE INDEX IX_JobProgress_Claim
    ON itg.JobProgress (Lane, State, AvailableAt, EnqueueSeq)
    INCLUDE (TargetKey, LeaseUntil, Attempt, ReclaimCount)
    WHERE Lane IS NOT NULL AND State IN ('Queued', 'Running');
GO

-- «Мої задачі» (JobProgressStore.ListRecentAsync; шапка опитує кожні 3–30 с):
-- WHERE CreatedByUserId = @u [AND State / JobCode] ORDER BY UpdatedAt DESC, TOP.
-- IX_JobProgress_Stale (State, HeartbeatAt) автора не веде і порядку не дає.
-- Міграція Analiz1JobsCoverageIndexes.
CREATE INDEX IX_JobProgress_CreatedBy_UpdatedAt
    ON itg.JobProgress (CreatedByUserId, UpdatedAt DESC)
    INCLUDE (State, JobCode);
GO

-- ✎ D-577 (огляд M7): чип «Стан розрахунку» — останній провал перерахунку документа після актуального прогону
-- (DocumentCalcStatusStore.LastFailureAsync: DocumentId + State = 'Failed' + UpdatedAt > …, найновіший).
-- Міграція D577CalcStatusFailureIndex (ONLINE, де він є).
CREATE INDEX IX_JobProgress_Document_State_UpdatedAt
    ON itg.JobProgress (DocumentId, State, UpdatedAt)
    INCLUDE (JobCode)
    WHERE DocumentId IS NOT NULL;
GO

-- Історія завершених запусків фонових задач — джерело статистики продуктивності (екран «Jobs», вкладка «Statistics»,
-- GET /api/v1/jobs/statistics). Журнал itg.JobProgress тримає ОДИН рядок на JobId (планова задача Quartz перезаписує
-- його щозапуску) і чистить завершене за 30 діб (успішну рутину — за добу), тому місячної статистики з нього не скласти.
-- Рядок додається в мить, коли запуск, що ВИКОНУВАВСЯ (State = 'Running'), закривається як Succeeded / Failed /
-- Cancelled: JobProgressStore.FinishAsync (дзеркало Quartz, той самий SaveChanges) і DbJobQueue (Complete / Fail /
-- AcknowledgeCancel, та сама транзакція володіння). Закриті без виконання (скасовані в черзі, покинуті) сюди не йдуть.
-- Лише додавання й чистка: рядки не оновлюються. Зберігання — Retention.TechnicalLogDays (типово 400 діб),
-- AbandonedWorkSweeper.PurgeTechnicalLogsAsync. Зовнішніх ключів немає навмисно: історія переживає видалення
-- документа чи користувача, назви підставляються під час читання.
-- Міграція JST01JobRunHistory (зі стартовим наповненням із журналу).
CREATE TABLE itg.JobRunHistory
(
    Id              bigint IDENTITY(1,1) NOT NULL,
    JobId           nvarchar(100) NOT NULL,
    JobCode         nvarchar(64)  NOT NULL,
    [State]         nvarchar(32)  NOT NULL,   -- Succeeded | Failed | Cancelled
    StartedAt       datetime2(3)  NOT NULL,
    FinishedAt      datetime2(3)  NOT NULL,
    CreatedAt       datetime2(3)  NULL,       -- перша постановка в чергу; NULL — планова задача (очікування не рахується)
    Attempt         int           NULL,
    CreatedByUserId int           NULL,
    DocumentId      bigint        NULL,
    TargetKey       nvarchar(200) NULL,
    CONSTRAINT PK_JobRunHistory PRIMARY KEY NONCLUSTERED (Id)
);
GO
-- Читання й чистка — завжди діапазоном часу завершення.
CREATE CLUSTERED INDEX CIX_JobRunHistory_FinishedAt ON itg.JobRunHistory (FinishedAt, Id);
GO

-- ✎ D-582: відкладені постановки Quartz, що чекають старту (автоперерахунок після правки ~20 с, ланки джерел ~10 с).
-- Рядок — до триґера, тіло оновлює кожне злиття, знімається на старті задачі чи скасуванні; на старті процесу рядки,
-- чий процес-власник зник (дзеркало JobProgress закрите як Failed без спроби), ставляться знову.
-- Міграція D582PendingDelayedJob.
CREATE TABLE itg.PendingDelayedJob
(
    JobId           nvarchar(100) NOT NULL,
    JobCode         nvarchar(128) NOT NULL,
    Payload         nvarchar(max) NOT NULL,
    DueAt           datetime2(3)  NOT NULL,
    CreatedByUserId int           NULL,
    Revision        bigint        NOT NULL,
    CreatedAt       datetime2(3)  NOT NULL,
    CONSTRAINT PK_PendingDelayedJob PRIMARY KEY (JobId)
);
GO

-- ✎ integ-recalc-coalesce (рішення людини 17.12): довговічна позначка «документ × період треба перерахувати».
-- Пише прогін, що взяв лок документа (свої періоди), і задача, що лок не взяла («змінено під час прогону»): кожен запис
-- піднімає Revision. Прогін на завершенні знімає лише рядки зі СВОЄЮ ревізією; піднята під час прогону лишається
-- наступному. Рядок, старший за 2 хв за вільного лока (процес зник), ставить знову DocumentRecalcMarkSweeper.
-- Міграція RC01DocumentRecalcMark.
CREATE TABLE itg.DocumentRecalcMark
(
    DocumentId bigint       NOT NULL,
    PeriodKey  int          NOT NULL,
    Revision   bigint       NOT NULL,
    MarkedAt   datetime2(3) NOT NULL,
    CONSTRAINT PK_DocumentRecalcMark PRIMARY KEY (DocumentId, PeriodKey)
);
GO
```

```sql
-- integ-recalc-self-heal: намір перерахунку, записаний у транзакції самої зміни; диспетчер (Api) ставить задачі
-- після коміту й повторює невдалу постановку. Рядки пише й бере лише застосунок.
CREATE TABLE itg.RecalcOutbox
(
    Id           bigint        IDENTITY(1,1) NOT NULL,
    Kind         varchar(40)   NOT NULL,   -- обробник: MigrationRecalc, OpenedPeriod, MethodologyPublished, SourceApproval, SourceState, DocumentPeriods
    DedupKey     nvarchar(200) NOT NULL,   -- той самий вид і ключ = та сама робота
    PayloadJson  nvarchar(max) NOT NULL,
    CreatedAt    datetime2(3)  NOT NULL,
    AvailableAt  datetime2(3)  NOT NULL,   -- раніше не брати (пауза після невдачі)
    ClaimedUntil datetime2(3)  NULL,       -- диспетчер тримає рядок до цього моменту
    Attempts     int           NOT NULL,
    LastError    nvarchar(400) NULL,       -- остання помилка або причина закриття без перерахунку
    DispatchedAt datetime2(3)  NULL,       -- NULL = ще чекає
    CONSTRAINT PK_RecalcOutbox PRIMARY KEY (Id)
);
CREATE INDEX IX_RecalcOutbox_Pending ON itg.RecalcOutbox (AvailableAt, Id)
    INCLUDE (ClaimedUntil, DispatchedAt) WHERE DispatchedAt IS NULL;
CREATE UNIQUE INDEX UX_RecalcOutbox_Dedup ON itg.RecalcOutbox (Kind, DedupKey)
    WHERE DispatchedAt IS NULL AND ClaimedUntil IS NULL;
CREATE INDEX IX_RecalcOutbox_Dispatched ON itg.RecalcOutbox (DispatchedAt) WHERE DispatchedAt IS NOT NULL;
```

---

<a id="arc"></a>
### Таблиці, додані етапами 4–5

> ⚠ Розділ існує тому, що ці три таблиці з'явилися **після** першої редакції
> схеми, і документ про них не знав. `calc.TestCase` — найдорожчий випадок:
> `ФВ-13.7` прямо на неї посилалася, а DDL її не мав, тож порт віддавав
> порожній набір і публікація методології відхилялася **завжди** (`P-08`).

```sql
-- Золотий набір методології: вхід, очікуваний вихід, допуск.
--
-- ⛔ Тести — це ДАНІ (ФВ-13.7), а не код: інженер-технолог заводить їх разом
-- із методологією і не чекає релізу. На них тримається заборона публікації
-- без зеленого тесту (ФВ-9.12) — найнебезпечнішої операції системи:
-- опублікована методологія переписує числа за минулі періоди.
CREATE TABLE calc.TestCase
(
    Id                   int            IDENTITY(1,1) NOT NULL,
    MethodologyVersionId int            NOT NULL,
    Code                 nvarchar(64)   NOT NULL,
    InputJson            nvarchar(max)  NOT NULL,
    ExpectedJson         nvarchar(max)  NOT NULL,
    -- Допуск потрібен саме тому, що числа рахуються в decimal з округленням
    -- на кожному кроці: побітова рівність дала б червоний тест від зміни
    -- порядку доданків, яка нічого не змінює по суті.
    -- ⚠ Тут стояло decimal(18,10), а в CalculationsConfiguration.cs — (28,10):
    -- розбіжність жила з самого початку й видно її не було. Переведено разом
    -- із рештою calc.* на (34,16) (D-148), тепер документ і код збігаються.
    Tolerance            decimal(34,16) NOT NULL,
    CONSTRAINT PK_TestCase PRIMARY KEY (Id),
    CONSTRAINT UQ_TestCase UNIQUE (MethodologyVersionId, Code),
    CONSTRAINT CK_TC_Tolerance CHECK (Tolerance >= 0),
    CONSTRAINT FK_TC_Version FOREIGN KEY (MethodologyVersionId)
        REFERENCES calc.MethodologyVersion (Id)
);

-- Черга сповіщень.
--
-- ⚠ Сповіщення — НЕ транзакційна частина операції: якщо пошта недоступна,
-- подання все одно відбулося. Тому подія кладеться в чергу тим самим комітом,
-- що й зміна, а відправляє її окрема задача (D-124). Спроба відправити
-- всередині use-case зробила б доставку листа умовою збереження даних.
CREATE TABLE itg.NotificationOutbox
(
    Id          bigint         IDENTITY(1,1) NOT NULL,
    EventCode   nvarchar(64)   NOT NULL,   -- maintenance.failures
    Subject     nvarchar(400)  NOT NULL,
    Body        nvarchar(max)  NOT NULL,
    Recipients  nvarchar(2000) NULL,       -- NULL — визначить політика (D-125)
    CreatedAt   datetime2(3)   NOT NULL,
    SentAt      datetime2(3)   NULL,
    State       nvarchar(16)   NOT NULL,   -- Pending | Sent | Failed
    Attempts    int            NOT NULL CONSTRAINT DF_Outbox_Attempts DEFAULT(0),
    Error       nvarchar(1000) NULL,       -- без стеків (ФВ-6.11)
    CONSTRAINT PK_NotificationOutbox PRIMARY KEY (Id)
);

-- Сповіщення, що налаштовуються в застосунку (BE-32, міграція
-- BE32NotificationTables). ⚠ Канал і правило лежать у sys_ecr, але, на відміну
-- від решти цієї схеми (§2, 08-system-tables.sql), мають доменні сутності й
-- створюються МІГРАЦІЄЮ EF. Усі три таблиці починаються порожніми.
CREATE TABLE sys_ecr.NotificationChannel
(
    Id               int            IDENTITY(1,1) NOT NULL,
    Kind             tinyint        NOT NULL,   -- NotificationChannelKind: 1 Smtp, 2 TeamsWebhook
    Name             nvarchar(100)  NOT NULL,
    IsEnabled        bit            NOT NULL DEFAULT(1),
    SettingsJson     nvarchar(max)  NOT NULL,   -- НЕсекретне: recipients[], title. ⚠ 2026-09-20: полів транспорту (host/port/useTls/from) тут більше немає — сервер SMTP бере процес із Smtp:*; у рядках, записаних раніше, вони лишилися й просто не читаються
    SecretProtected  varbinary(max) NULL,       -- пароль SMTP | URL вебхука; блоб DataProtection. API його НЕ повертає
    RowVersion       rowversion     NOT NULL,
    ModifiedAt       datetime2(3)   NOT NULL,
    ModifiedByUserId int            NULL,       -- зовнішнього ключа немає
    CONSTRAINT PK_NotificationChannel PRIMARY KEY (Id),
    CONSTRAINT CK_NotificationChannel_Kind CHECK (Kind IN (1, 2))
);
CREATE UNIQUE INDEX UQ_NotificationChannel_Name ON sys_ecr.NotificationChannel (Name);

-- Клітинка матриці «подія × канал».
CREATE TABLE sys_ecr.NotificationRule
(
    Id          int     IDENTITY(1,1) NOT NULL,
    EventKind   tinyint NOT NULL,   -- NotificationEventKind: 1 JobFailed, 2 ConsistencyIssuesFound,
                                    -- 3 PartitionsRunningOut, 4 CollectionFailed, 5 ExportFailed
    ChannelId   int     NOT NULL,
    MinSeverity tinyint NOT NULL,   -- NotificationSeverity: 0 Info, 1 Warning, 2 Error
    IsEnabled   bit     NOT NULL DEFAULT(1),
    CONSTRAINT PK_NotificationRule PRIMARY KEY (Id),
    CONSTRAINT FK_NotificationRule_Channel FOREIGN KEY (ChannelId) REFERENCES sys_ecr.NotificationChannel (Id)
);
CREATE UNIQUE INDEX UQ_NotificationRule_EventChannel ON sys_ecr.NotificationRule (EventKind, ChannelId);
CREATE INDEX IX_NotificationRule_Channel ON sys_ecr.NotificationRule (ChannelId);

-- Журнал доставок: лише вставка (у сутності немає методів зміни; тригера немає —
-- як і в wf.ApprovalEvent). ⚠ Зовнішнього ключа на канал немає навмисно: журнал
-- мусить пережити видалення каналу.
CREATE TABLE itg.NotificationDelivery
(
    Id        bigint        IDENTITY(1,1) NOT NULL,
    At        datetime2(3)  NOT NULL,
    ChannelId int           NOT NULL,
    EventKind tinyint       NOT NULL,
    EventKey  nvarchar(200) NOT NULL,   -- ключ дедуплікації (BE-34)
    Status    tinyint       NOT NULL,   -- NotificationDeliveryStatus: 1 Sent, 2 Failed, 3 Suppressed
    Error     nvarchar(400) NULL,       -- без стека й без секрету
    CONSTRAINT PK_NotificationDelivery PRIMARY KEY (Id),
    CONSTRAINT CK_NotificationDelivery_Status CHECK (Status IN (1, 2, 3))
);
CREATE INDEX IX_NotificationDelivery_Dedup ON itg.NotificationDelivery (ChannelId, EventKey, At DESC);

-- Розподілений кеш ASP.NET Core.
--
-- ⛔ Таблиця НЕ наша за формою: її вигляд задає SqlServerCache, і міняти в ній
-- нічого не можна. Вона тут лише тому, що інакше «звідки в базі dbo.Cache»
-- лишалося б питанням без відповіді. Redis у контурі немає (D-11).
CREATE TABLE dbo.Cache
(
    Id                        nvarchar(449)  NOT NULL,
    Value                     varbinary(max) NOT NULL,
    ExpiresAtTime             datetimeoffset NOT NULL,
    SlidingExpirationInSeconds bigint        NULL,
    AbsoluteExpiration        datetimeoffset NULL,
    CONSTRAINT PK_Cache PRIMARY KEY (Id)
);
```

## 14. `arc` — архів

> Дзеркало структури; відмінності **лише фізичні**: clustered columnstore,
> окрема файлова група, без `rowversion` і тригерів. Запис — тільки процедурою
> архівації під окремим principal.
>
> ⛔ `SWITCH PARTITION` тут **не працює і це навмисно**: він вимагає однакової
> файлової групи та ідентичних індексів, а різниця у стисненні й розміщенні і
> є сенсом архіву (АРХ-3).

```sql
CREATE TABLE arc.TableInstance
(
    PeriodKey  int          NOT NULL,
    Id         bigint       NOT NULL,
    DocumentId bigint       NOT NULL,
    TableDefId int          NOT NULL,
    CreatedAt  datetime2(3) NOT NULL,
    ModifiedAt datetime2(3) NOT NULL,
    INDEX CCI_arc_TableInstance CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

CREATE TABLE arc.TableRow
(
    PeriodKey       int           NOT NULL,
    Id              bigint        NOT NULL,
    TableInstanceId bigint        NOT NULL,
    RowKey          nvarchar(100) NOT NULL,
    RowDefId        int           NULL,
    Ordinal         int           NOT NULL,
    IsDeleted       bit           NOT NULL,
    -- D4 аудиту: копія doc.TableRow.IsOrphaned. У розгортанні додається
    -- ідемпотентним ALTER у 12-archive-tables.sql; роки, заархівовані до
    -- цього, мають тут 0 (див. operations-runbook.md, п. 7).
    IsOrphaned      bit           NOT NULL CONSTRAINT DF_arc_TableRow_Orph DEFAULT(0),
    ModifiedAt      datetime2(3)  NOT NULL,
    INDEX CCI_arc_TableRow CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

CREATE TABLE arc.CellValue
(
    PeriodKey            int            NOT NULL,
    TableRowId           bigint         NOT NULL,
    ColumnDefId          int            NOT NULL,
    TableDefId           int            NOT NULL,
    ValueString          nvarchar(1000) NULL,
    ValueNumeric         decimal(34,16) NULL,        -- дзеркало doc.CellValue (D-148)
    ValueDate            datetime2(3)   NULL,
    ValueBool            bit            NULL,
    ValueRegistryEntryId int            NULL,
    ValueUnitId          int            NULL,
    IsCalculated         bit            NOT NULL,
    IsEmpty              bit            NOT NULL,
    INDEX CCI_arc_CellValue CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

CREATE TABLE arc.CellChange
(
    Id              bigint         NOT NULL,
    ChangedAt       datetime2(3)   NOT NULL,
    PeriodKey       int            NOT NULL,
    DocumentId      bigint         NOT NULL,
    TableRowId      bigint         NOT NULL,
    RowKey          nvarchar(100)  NOT NULL,
    ColumnDefId     int            NOT NULL,
    OldValue        nvarchar(1000) NULL,
    NewValue        nvarchar(1000) NULL,
    ChangedByUserId int            NOT NULL,
    Origin          nvarchar(32)   NOT NULL,
    IsLateEdit      bit            NOT NULL,
    CorrelationId   nvarchar(64)   NULL,
    INDEX CCI_arc_CellChange CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

CREATE TABLE arc.CalculationResult
(
    PeriodKey            int            NOT NULL,
    Id                   bigint         NOT NULL,
    CalculationRunId     bigint         NOT NULL,
    MethodologyVersionId int            NOT NULL,
    DocumentId           bigint         NOT NULL,
    SourceRowKey         nvarchar(100)  NULL,
    SubstanceEntryId     int            NULL,
    OutputCode           nvarchar(64)   NOT NULL,
    Value                decimal(34,16) NOT NULL,
    UnitId               int            NOT NULL,
    Kind                 tinyint        NOT NULL CONSTRAINT DF_arc_CRes_Kind DEFAULT (0),  -- HSE301M3
    INDEX CCI_arc_CalculationResult CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO
-- ✎ F-11 (17.12): знімок результатів актуальних прогонів документів заархівованого періоду (P4). Після запису маркера
-- arc.CalcSnapshotPeriod гарячі копії в calc.CalculationResult видаляє arc.usp_PurgeArchivedCalcResults — у транзакції
-- кроку 2 usp_ArchiveYear і лише рядки з тотожним двійником тут (ключ PeriodKey, Id + усі колонки); usp_RestoreYear
-- повертає їх з тими самими Id перед прибиранням знімка. Читачі року з маркером — arc.v_CalcResultEff.

CREATE TABLE arc.CalculationStep
(
    PeriodKey        int            NOT NULL,
    Id               bigint         NOT NULL,
    CalculationRunId bigint         NOT NULL,
    ResultId         bigint         NULL,
    StepOrder        int            NOT NULL,
    StepCode         nvarchar(64)   NOT NULL,
    Expression       nvarchar(2000) NULL,
    Value            decimal(34,16) NULL,
    TraceJson        nvarchar(max)  NULL,
    MaskedZero       tinyint        NOT NULL CONSTRAINT DF_arc_CStep_Masked DEFAULT (0),
    DocumentId       bigint         NULL,                                              -- HSE301M3
    SourceRowKey     nvarchar(100)  NULL,                                              -- HSE301M3
    SubstanceEntryId int            NULL,                                              -- HSE301M3
    INDEX CCI_arc_CalculationStep CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

-- ⚠ Колонки, що з'явилися в calc.* після першого розгортання (Kind, MaskedZero,
-- адреса кроку), у 12-archive-tables.sql додаються не в CREATE TABLE, а окремими
-- `IF COL_LENGTH(...) IS NULL ALTER TABLE … ADD` — CREATE на розгорнутій базі не
-- виконується. Дзеркало стереже ArchiveMirrorTests (кожна колонка
-- calc.CalculationResult / calc.CalculationStep має двійника того самого типу).
-- ⚠ arc.usp_ArchiveYear (03-archive-proc.sql) переносить лише doc.*; calc.* у
-- архів поки не копіює жодна процедура.
```

---

<a id="triggers"></a>
## 15. Тригери незмінності

> **`AFTER`-тригер із `THROW`, а не `INSTEAD OF`** (П-4): `INSTEAD OF` ламає
> `OUTPUT`-клаузу, якою EF Core користується при `SaveChanges`.
> Перелічуються **структурні** поля, а не презентаційні: список презентаційних
> росте, і про нього забувають.
>
> ⚠ Кожна таблиця з тригером **зобов'язана** мати
> `.ToTable(t => t.HasTrigger("..."))` у конфігурації EF — інакше `SaveChanges`
> падає в рантаймі (ТЗ §13.5 п.1).

> ✎ **2026-09-30, D5.** Текст нижче — початковий контракт (лише `Status = 1` і
> лише `UPDATE`). **Чинний текст — `Sql/10-triggers.sql`**: заморожена версія —
> `Status IN (1, 2)` (Published і Deprecated); тригери `TR_ColumnDef_Immutable`,
> `TR_RowDef_Immutable`, `TR_FormulaDef_Immutable` стоять на
> `INSERT, UPDATE, DELETE`; версія перевіряється за СТАРОЮ і НОВОЮ таблицею
> (перенесення `TableDefId`). Номери `THROW`: `50001` колонка (UPDATE), `50002`
> рядок (UPDATE), `50003` формула (UPDATE/DELETE), `50004` INSERT у заморожену
> версію, `50005` DELETE колонки/рядка; текст несе ключ
> `[ECR-TMPL-0409 structurallyFrozen]`. Дозволено: усе в Draft; презентаційні
> поля колонки/рядка в будь-якому стані. Тести — `FrozenVersionTriggerTests`.
>
> ✎ **2026-12-24.** Додано `TR_TableDef_Immutable` (`50006`: `SheetDefId`, `Code`, `IsDeleted`), `TR_SheetDef_Immutable`
> (`50007`: `TemplateVersionId`, `Code`, `IsDeleted`), `TR_FormulaDependency_Immutable` (`50008`: ребра формул шаблону; виняток —
> стартовий дозапис опису читань `DOCVALUE`); `TR_ColumnDef_Immutable` відхиляє і зміну місяця колонки (`IsMonthColumn`,
> `MonthNumber`) та її прибирання (`IsDeleted`), `TR_RowDef_Immutable` — прибирання рядка (`IsDeleted`). Відмова, що
> дійшла до API, — 409 `ECR-TMPL-0409`. Тести — `FrozenVersionTablesAndSheetsTriggerTests`.

```sql
CREATE OR ALTER TRIGGER cfg.TR_ColumnDef_Immutable
ON cfg.ColumnDef
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (
        SELECT 1
        FROM inserted i
        JOIN deleted  d ON d.Id = i.Id
        JOIN cfg.TableDef t ON t.Id = i.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status = 1   -- Published
          AND (ISNULL(i.Code,N'')       <> ISNULL(d.Code,N'')
            OR i.DataType               <> d.DataType
            -- ⚠ CAST у int ОБОВ'ЯЗКОВИЙ: Precision і Scale — tinyint, а
            -- ISNULL(tinyint, -1) намагається втиснути -1 у tinyint і падає з
            -- Msg 220 «Arithmetic overflow». Без цього тригер валив БУДЬ-ЯКИЙ
            -- UPDATE опублікованої колонки, зокрема презентаційний, і сама
            -- перевірка незмінності не виконувалася жодного разу (Q-046).
            OR ISNULL(CAST(i.Precision AS int),-1) <> ISNULL(CAST(d.Precision AS int),-1)
            OR ISNULL(CAST(i.Scale AS int),-1)     <> ISNULL(CAST(d.Scale AS int),-1)
            OR i.IsRequired             <> d.IsRequired
            OR ISNULL(i.LookupRegistryDefId,-1) <> ISNULL(d.LookupRegistryDefId,-1)
            OR ISNULL(i.UnitId,-1)      <> ISNULL(d.UnitId,-1)
            OR i.IsBusinessKey          <> d.IsBusinessKey
            OR i.TableDefId             <> d.TableDefId)
    )
    BEGIN
        THROW 50001, N'Структурна зміна колонки в опублікованій версії заборонена. Використайте CloneFrom (ФВ-7.1).', 1;
    END
END;
GO

CREATE OR ALTER TRIGGER cfg.TR_RowDef_Immutable
ON cfg.RowDef
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (
        SELECT 1
        FROM inserted i
        JOIN deleted  d ON d.Id = i.Id
        JOIN cfg.TableDef t ON t.Id = i.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status = 1
          AND (ISNULL(i.RowKey,N'') <> ISNULL(d.RowKey,N'')
            OR i.RowKind            <> d.RowKind
            OR i.TableDefId         <> d.TableDefId
            OR ISNULL(i.ParentRowDefId,-1) <> ISNULL(d.ParentRowDefId,-1))
    )
    BEGIN
        THROW 50002, N'Структурна зміна рядка в опублікованій версії заборонена (ФВ-7.1).', 1;
    END
END;
GO

CREATE OR ALTER TRIGGER cfg.TR_FormulaDef_Immutable
ON cfg.FormulaDef
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (
        SELECT 1
        FROM deleted d
        JOIN cfg.TableDef t ON t.Id = d.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status = 1
    )
    BEGIN
        THROW 50003, N'Зміна або видалення формули в опублікованій версії заборонені (ФВ-7.1).', 1;
    END
END;
GO
```

---

<a id="archive-proc"></a>
> ✎ **2026-09-30, ФВ-5.21.** Журнали аудиту незмінні на рівні БД:
> `aud.TR_{CellChange,StructureChange,SecurityEvent,PublicationEvent}_Immutable`
> (AFTER UPDATE, DELETE → `THROW 50060`) і `aud.TR_SimulationSession_Immutable`
> (дозволено лише закриття EndedAt з NULL; DELETE заборонено) — в кінці
> `Sql/11-audit-tables.sql` (аудит-таблиці створюються після `10-triggers.sql`).
> `aud.ConsistencyIssue` не входить (має `ResolvedAt`). Це тригери, а не
> `DENY`: обліковий запис служби створює DBA, у репозиторії немає `CREATE
> USER`/`GRANT`. DBA **може додатково** накласти
> `DENY UPDATE, DELETE ON SCHEMA::aud TO [<служба>]` (тоді `aud.SimulationSession`
> треба виключити: `GRANT UPDATE ON aud.SimulationSession (EndedAt)`) — тригери
> працюють і без цього, навіть для db_owner. `TRUNCATE`/SWITCH партицій —
> DDL DBA, тригерами не блокується.

## 16. Процедура архівації

```sql
-- src/Ecr.Infrastructure/Persistence/Sql/03-archive-proc.sql
-- Виконується SQL Agent під окремим principal: у застосунку немає ані DDL-прав,
-- ані права запису в arc.* (D-66, B01 §6.4).
CREATE OR ALTER PROCEDURE arc.usp_ArchiveYear
    @ProjectId     int,
    @FromPeriodKey int,
    @ToPeriodKey   int,
    @BatchSize     int = 500000
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Масштаб сум — як у джерела (D-148). З 10 знаками обидві суми округлилися б
    -- однаково, збіг лишився б, і знаки 11–16 перестали б доводити будь-що.
    DECLARE @RunId bigint, @k int, @srcCount bigint, @srcChk bigint, @srcSum decimal(38,16);
    DECLARE @dstCount bigint, @dstChk bigint, @dstSum decimal(38,16);

    INSERT INTO itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
    VALUES (@ProjectId, N'ToArchive', @FromPeriodKey, @ToPeriodKey, SYSUTCDATETIME(), N'Running');
    SET @RunId = SCOPE_IDENTITY();

    UPDATE doc.Project SET IsArchiving = 1 WHERE Id = @ProjectId;

    -- Відновлення після збою: продовжуємо з партиції, на якій зупинилися (АРХ-3a)
    SELECT @k = ISNULL(MAX(LastDonePeriodKey) + 1, @FromPeriodKey)
    FROM itg.ArchiveRun
    WHERE ProjectId = @ProjectId AND Direction = N'ToArchive' AND Status = N'Failed';

    IF @k IS NULL OR @k < @FromPeriodKey SET @k = @FromPeriodKey;

    WHILE @k <= @ToPeriodKey
    BEGIN
        -- 1. Три контрольні суми на джерелі
        SELECT @srcCount = COUNT_BIG(*),
               @srcChk   = CHECKSUM_AGG(BINARY_CHECKSUM(*)),
               @srcSum   = ISNULL(SUM(ValueNumeric), 0)
        FROM doc.CellValue WHERE PeriodKey = @k;

        -- 2. Копіювання. TABLOCK → мінімальне логування і прямий запис
        --    у columnstore rowgroups.
        INSERT INTO arc.CellValue WITH (TABLOCK)
            (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric,
             ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
        SELECT PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric,
               ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty
        FROM doc.CellValue WHERE PeriodKey = @k;

        INSERT INTO arc.TableRow WITH (TABLOCK)
            (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
        SELECT PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt
        FROM doc.TableRow WHERE PeriodKey = @k;

        INSERT INTO arc.TableInstance WITH (TABLOCK)
            (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
        SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt
        FROM doc.TableInstance WHERE PeriodKey = @k;

        -- 3. Ті самі суми на приймачі
        SELECT @dstCount = COUNT_BIG(*),
               @dstChk   = CHECKSUM_AGG(BINARY_CHECKSUM(*)),
               @dstSum   = ISNULL(SUM(ValueNumeric), 0)
        FROM arc.CellValue WHERE PeriodKey = @k;

        -- 4. Розбіжність → СТОП. ДАНІ З ДЖЕРЕЛА НЕ ВИДАЛЯЮТЬСЯ —
        --    це головне правило процедури.
        IF (@srcCount <> @dstCount OR @srcSum <> @dstSum)
        BEGIN
            INSERT INTO aud.ConsistencyIssue (DetectedAt, Severity, RuleCode, EntityType, EntityId, Message)
            VALUES (SYSUTCDATETIME(), 2, N'ARCHIVE_CHECKSUM', N'Period', @k,
                    N'Розбіжність контрольних сум при архівації; дані джерела збережено.');

            UPDATE itg.ArchiveRun
               SET Status = N'Failed', FinishedAt = SYSUTCDATETIME(), LastDonePeriodKey = @k - 1,
                   ErrorMessage = N'Checksum mismatch'
             WHERE Id = @RunId;

            UPDATE doc.Project SET IsArchiving = 0 WHERE Id = @ProjectId;
            THROW 50010, N'Розбіжність контрольних сум при архівації.', 1;
        END

        -- 5. Збіг → звільнення партиції. TRUNCATE … WITH (PARTITIONS) звільняє
        --    майже миттєво і мінімально логується; DELETE на 108 млн роздув би журнал.
        DECLARE @part int = $PARTITION.pf_ByPeriodKey(@k);
        DECLARE @sql nvarchar(400);
        SET @sql = N'TRUNCATE TABLE doc.CellValue    WITH (PARTITIONS (' + CAST(@part AS nvarchar(10)) + N'));';
        EXEC sp_executesql @sql;
        SET @sql = N'TRUNCATE TABLE doc.TableRow     WITH (PARTITIONS (' + CAST(@part AS nvarchar(10)) + N'));';
        EXEC sp_executesql @sql;
        SET @sql = N'TRUNCATE TABLE doc.TableInstance WITH (PARTITIONS (' + CAST(@part AS nvarchar(10)) + N'));';
        EXEC sp_executesql @sql;

        UPDATE itg.ArchiveRun
           SET RowsMoved = RowsMoved + @srcCount, LastDonePeriodKey = @k
         WHERE Id = @RunId;

        SET @k = @k + 1;
    END

    UPDATE itg.ArchiveRun SET Status = N'Completed', FinishedAt = SYSUTCDATETIME() WHERE Id = @RunId;
    UPDATE doc.Project SET IsArchiving = 0, Status = 4 WHERE Id = @ProjectId;
END;
GO
```

```sql
-- src/Ecr.Infrastructure/Persistence/Sql/04-partition-maintenance.sql
-- Працює НА ВИПЕРЕДЖЕННЯ: SPLIT порожньої останньої партиції — операція
-- метаданих; SPLIT непорожньої переміщує дані з блокуванням.
CREATE OR ALTER PROCEDURE arc.usp_EnsurePartitions
    @MonthsAhead int = 6
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @d date = DATEADD(MONTH, 1, GETUTCDATE());
    DECLARE @i int = 0, @key int, @sql nvarchar(400);

    WHILE @i < @MonthsAhead
    BEGIN
        SET @key = YEAR(@d) * 100 + MONTH(@d);

        IF NOT EXISTS (SELECT 1 FROM sys.partition_range_values rv
                       JOIN sys.partition_functions pf ON pf.function_id = rv.function_id
                       WHERE pf.name = N'pf_ByPeriodKey' AND CAST(rv.value AS int) = @key)
        BEGIN
            ALTER PARTITION SCHEME ps_ByPeriodKey NEXT USED [DATA_HOT];
            SET @sql = N'ALTER PARTITION FUNCTION pf_ByPeriodKey() SPLIT RANGE (' + CAST(@key AS nvarchar(10)) + N');';
            EXEC sp_executesql @sql;
        END

        SET @d = DATEADD(MONTH, 1, @d);
        SET @i = @i + 1;
    END

    INSERT INTO itg.MaintenanceRun (JobCode, StartedAt, FinishedAt, Status)
    VALUES (N'EnsurePartitions', SYSUTCDATETIME(), SYSUTCDATETIME(), N'Completed');
END;
GO
```

---

<a id="seed"></a>
## 17. Seed

> Ідемпотентний: повторний запуск не створює дублікатів. Без нього застосунок
> не стартує.

```sql
-- Мови
MERGE sys_ecr.Language AS t
USING (VALUES (N'en', N'English', 1, 1), (N'ru', N'Русский', 2, 0), (N'kz', N'Қазақша', 3, 0))
      AS s (Code, NameNative, Ordinal, IsDefault)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, NameNative, Ordinal, IsDefault, IsActive)
     VALUES (s.Code, s.NameNative, s.Ordinal, s.IsDefault, 1);
GO

-- ── Прибирання прав, яких більше немає ───────────────────────────────────
-- ⚠ Єдиний виняток із «не чіпає наявних рядків»: MERGE нижче лише додає, тож
-- право, прибране з каталогу, у вже розгорнутій базі жило б далі — разом із
-- роздачами ролям. `Template.Migrate` знято рішенням (директива №15, рішення
-- 4: документ назавжди на своїй версії шаблону); право нічого не відкривало.
-- Спершу роздачі (`FK_RolePerm_Perm` без каскаду), потім саме право.
DELETE FROM sec.RolePermission WHERE PermissionCode = N'Template.Migrate';
DELETE FROM sec.Permission     WHERE Code           = N'Template.Migrate';
-- Рішення людини 2026-09-21 (сторож UncheckedPermissionTests): `Calculation.EditScript`
-- — скриптів у системі немає; `Report.MarkSubmitted` — зріз стає поданим лише як
-- наслідок подання аркуша, ручна позначка дала б позначити поданим неподане.
DELETE FROM sec.RolePermission WHERE PermissionCode IN (N'Calculation.EditScript', N'Report.MarkSubmitted');
DELETE FROM sec.Permission     WHERE Code           IN (N'Calculation.EditScript', N'Report.MarkSubmitted');
GO

-- Функціональні права
MERGE sec.Permission AS t
USING (VALUES
  (N'Template.View',            N'Template',    0), (N'Template.Edit',        N'Template',    0),
  (N'Template.Publish',         N'Template',    0),
  (N'Registry.View',            N'Registry',    0), (N'Registry.EditData',    N'Registry',    0),
  (N'Registry.EditDefinition',  N'Registry',    0), (N'Registry.Publish',     N'Registry',    0),
  (N'Document.View',            N'Document',    0), (N'Document.Create',      N'Document',    0),
  (N'Document.Delete',          N'Document',    0), (N'Document.Import',      N'Document',    0),
  (N'Document.Export',          N'Document',    0), (N'Document.Reopen',      N'Document',    0),
  (N'Project.Manage',           N'Project',     0),
  (N'Period.Configure',         N'Period',      0), (N'Period.Reopen',        N'Period',      1),
  (N'Calculation.View',         N'Calculation', 0), (N'Calculation.EditFormula',  N'Calculation', 0),
  (N'Calculation.EditConstant', N'Calculation', 0), (N'Calculation.EditRule',     N'Calculation', 0),
  (N'Calculation.Publish',      N'Calculation', 1),
  (N'Calculation.Recalculate',  N'Calculation', 0), (N'Calculation.ManageRequiredInputs', N'Calculation', 0),
  (N'Report.ViewRegulatory',    N'Report',      0), (N'Report.BuildSnapshot', N'Report',      0),
  (N'Report.Export',            N'Report',      0),
  -- ⚠ Обидва НЕБЕЗПЕЧНІ (1) заради фільтра `IsDangerous = 0` у MERGE роздач:
  -- шаблон `Report.%` вбудованого `Approver` їх не бере. `Report.EditDefinition`
  -- — авторство державної форми (`ФВ-10.4`); `Report.ViewCampaign` (`BE-22`,
  -- рішення `Q15-07`) — огляд кампанії по ВСІХ проєктах без межі грантів.
  (N'Report.EditDefinition',    N'Report',      1), (N'Report.ViewCampaign',  N'Report',      1),
  (N'Integration.View',         N'Integration', 0), (N'Integration.Manage',   N'Integration', 1),
  (N'Integration.EditSchedule', N'Integration', 0),
  (N'Uom.EditCatalog',          N'Uom',         0),
  (N'Security.ManageUsers',     N'Security',    1), (N'Security.ManageRoles', N'Security',    1),
  (N'Security.ViewAudit',       N'Security',    0), (N'Security.Simulate',    N'Security',    1),
  (N'System.ViewHealth',        N'System',      0), (N'System.RunJob',        N'System',      1),
  (N'System.ManageLocalization', N'System',     0),
  (N'System.ManageNotifications', N'System',    1),  -- BE-32: небезпечне, як Integration.Manage
  (N'Document.ChangeKey',       N'Document',    1)   -- ФВ-3.9: зміна бізнес-ключа, небезпечне
) AS s (Code, [Group], IsDangerous)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, [Group], NameL10n, IsDangerous)
     VALUES (s.Code, s.[Group], N'{"en":"' + s.Code + N'"}', s.IsDangerous);
GO

-- Розмірності
MERGE uom.Dimension AS t
USING (VALUES
  (1, N'Mass', 0, NULL, NULL),          (2, N'Volume', 0, NULL, NULL),
  (3, N'Energy', 0, NULL, NULL),        (4, N'Time', 0, NULL, NULL),
  (5, N'Temperature', 0, NULL, NULL),   (6, N'Amount', 0, NULL, NULL),
  (7, N'Dimensionless', 0, NULL, NULL),
  (8,  N'MassFlow',      1, 1, 4),      -- Mass / Time
  (9,  N'MassPerMass',   1, 1, 1),      -- Mass / Mass
  (10, N'MassPerEnergy', 1, 1, 3),      -- Mass / Energy
  (11, N'MassPerVolume', 1, 1, 2)       -- Mass / Volume
) AS s (Id, Code, IsDerived, Num, Den)
ON t.Id = s.Id
WHEN NOT MATCHED THEN INSERT (Id, Code, NameL10n, IsDerived, NumeratorDimensionId, DenominatorDimensionId)
     VALUES (s.Id, s.Code, N'{"en":"' + s.Code + N'"}', s.IsDerived, s.Num, s.Den);
GO

-- Базові одиниці. FactorToBase наявних одиниць МІНЯТИ ЗАБОРОНЕНО:
-- на них спираються фікстури і тести конверсій.
MERGE uom.Unit AS t
USING (VALUES
  (N'kg',   1, 1, 1.0,        0.0),     (N'm3',   2, 1, 1.0,      0.0),
  (N'J',    3, 1, 1.0,        0.0),     (N's',    4, 1, 1.0,      0.0),
  (N'K',    5, 1, 1.0,        0.0),     (N'mol',  6, 1, 1.0,      0.0),
  (N'one',  7, 1, 1.0,        0.0),
  (N't',    1, 0, 1000.0,     0.0),     (N'g',    1, 0, 0.001,    0.0),
  (N'mg',   1, 0, 0.000001,   0.0),
  (N'l',    2, 0, 0.001,      0.0),
  (N'GJ',   3, 0, 1000000000.0, 0.0),   (N'MWh',  3, 0, 3600000000.0, 0.0),
  (N'min',  4, 0, 60.0,       0.0),     (N'h',    4, 0, 3600.0,   0.0),
  (N'day',  4, 0, 86400.0,    0.0),     (N'year', 4, 0, 31536000.0, 0.0),
  (N'degC', 5, 0, 1.0,        273.15)
) AS s (Code, DimensionId, IsBase, Factor, [Offset])
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, SymbolL10n, NameL10n, DimensionId, IsBase, FactorToBase, OffsetToBase)
     VALUES (s.Code, N'{"en":"' + s.Code + N'"}', N'{"en":"' + s.Code + N'"}',
             s.DimensionId, s.IsBase, s.Factor, s.[Offset]);
GO

-- Похідні одиниці: складаються ПОСИЛАННЯМИ на чисельник і знаменник,
-- а не розбираються з рядка (ФВ-16.2)
MERGE uom.Unit AS t
USING (VALUES
  (N'g_per_s',    8,  N'g',  N's',    0.001),
  (N't_per_year', 8,  N't',  N'year', 0.0000317097919837646),   -- 1000 / 31536000
  (N'kg_per_t',   9,  N'kg', N't',    0.001),
  (N'g_per_GJ',   10, N'g',  N'GJ',   0.000000000001),
  (N'mg_per_m3',  11, N'mg', N'm3',   0.000001),
  (N'kg_per_m3',  11, N'kg', N'm3',   1.0)
) AS s (Code, DimensionId, NumCode, DenCode, Factor)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT
     (Code, SymbolL10n, NameL10n, DimensionId, IsBase, FactorToBase, OffsetToBase,
      NumeratorUnitId, DenominatorUnitId)
     VALUES (s.Code, N'{"en":"' + s.Code + N'"}', N'{"en":"' + s.Code + N'"}',
             s.DimensionId, 0, s.Factor, 0,
             (SELECT Id FROM uom.Unit WHERE Code = s.NumCode),
             (SELECT Id FROM uom.Unit WHERE Code = s.DenCode));
GO

UPDATE d SET BaseUnitId = u.Id
FROM uom.Dimension d
JOIN uom.Unit u ON u.DimensionId = d.Id AND u.IsBase = 1
WHERE d.BaseUnitId IS NULL;
GO

-- Політика паролів і вбудовані ролі
MERGE sec.PasswordPolicy AS t USING (VALUES (N'Default')) AS s (Code) ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code) VALUES (s.Code);
GO

MERGE sec.Role AS t
USING (VALUES (N'SystemAdministrator'), (N'TemplateAdministrator'), (N'PeriodAdministrator'),
              (N'DataEntry'), (N'Approver'), (N'Viewer'), (N'Auditor')) AS s (Code)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, NameL10n, IsBuiltIn)
     VALUES (s.Code, N'{"en":"' + s.Code + N'"}', 1);
GO

-- ── Права вбудованих ролей ───────────────────────────────────────────────
-- ⛔ НЕБЕЗПЕЧНІ права (IsDangerous = 1) сюди не потрапляють НІКОЛИ: фільтр
-- нижче стоїть у самому MERGE, а не в переліку пар. Різниця принципова —
-- перелік редагують руками і рано чи пізно допишуть у нього ще один рядок,
-- а фільтр не забудеш (ФВ-6.12, D-40). Такі права адміністратор додає
-- окремою свідомою дією, і в аудиті видно, хто це зробив.
--
-- ⚠ Без цього блоку жоден користувач не має ЖОДНОГО функціонального права —
-- включно з тим, кого щойно зробили SystemAdministrator. Ролі без прав
-- виглядають як робоча конфігурація і мовчки не працюють.
MERGE sec.RolePermission AS t
USING (
    SELECT r.Id AS RoleId, p.Code AS PermissionCode
    FROM (VALUES
        -- Системний адміністратор: усе, крім небезпечного.
        (N'SystemAdministrator', N'%'),

        -- Адміністратор шаблонів: структура і те, що потрібно її перевірити.
        (N'TemplateAdministrator', N'Template.%'),
        (N'TemplateAdministrator', N'Registry.View'),
        (N'TemplateAdministrator', N'Calculation.View'),
        (N'TemplateAdministrator', N'Document.View'),
        (N'TemplateAdministrator', N'System.ViewHealth'),

        -- Адміністратор періодів: календар і проєкт, без структури.
        (N'PeriodAdministrator', N'Period.%'),
        (N'PeriodAdministrator', N'Project.Manage'),
        (N'PeriodAdministrator', N'Document.View'),
        (N'PeriodAdministrator', N'System.ViewHealth'),

        -- Введення даних.
        (N'DataEntry', N'Document.View'),
        (N'DataEntry', N'Document.Create'),
        (N'DataEntry', N'Document.Import'),
        (N'DataEntry', N'Document.Export'),
        (N'DataEntry', N'Registry.View'),
        (N'DataEntry', N'Calculation.View'),
        (N'DataEntry', N'Report.Export'),

        -- Погоджувач: усе, що вміє DataEntry, плюс відповідальність за подане.
        (N'Approver', N'Document.View'),
        (N'Approver', N'Document.Export'),
        (N'Approver', N'Document.Reopen'),
        (N'Approver', N'Registry.View'),
        (N'Approver', N'Calculation.View'),
        (N'Approver', N'Report.%'),

        -- Перегляд.
        (N'Viewer', N'Document.View'),
        (N'Viewer', N'Registry.View'),
        (N'Viewer', N'Calculation.View'),
        (N'Viewer', N'Report.ViewRegulatory'),
        (N'Viewer', N'Report.Export'),

        -- Аудитор: бачить усе і не змінює нічого.
        (N'Auditor', N'Document.View'),
        (N'Auditor', N'Registry.View'),
        (N'Auditor', N'Calculation.View'),
        (N'Auditor', N'Template.View'),
        (N'Auditor', N'Integration.View'),
        (N'Auditor', N'Report.ViewRegulatory'),
        (N'Auditor', N'Security.ViewAudit'),
        (N'Auditor', N'System.ViewHealth')
    ) AS m (RoleCode, Pattern)
    JOIN sec.Role       AS r ON r.Code = m.RoleCode
    JOIN sec.Permission AS p ON p.Code LIKE m.Pattern
    WHERE p.IsDangerous = 0
) AS s
ON t.RoleId = s.RoleId AND t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (RoleId, PermissionCode) VALUES (s.RoleId, s.PermissionCode);
GO

-- Політика періодів ECR
MERGE doc.PeriodPolicy AS t USING (VALUES (N'ECR-Standard', 0, 15, 45, 45))
      AS s (Code, O, G, H, Y) ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, OpenOffsetDays, GraceOffsetDays, HardCloseOffsetDays, YearGraceOffsetDays)
     VALUES (s.Code, s.O, s.G, s.H, s.Y);
GO

-- ── Каталог рядків інтерфейсу ────────────────────────────────────────────
-- ОБОВ'ЯЗКОВО: UiStringRevision має CHECK (Id = 1), тобто рівно один рядок.
-- Без нього запит версії поверне порожньо і ETag не сформується.
MERGE sys_ecr.UiStringRevision AS t USING (VALUES (1, 1)) AS s (Id, Rev)
      ON t.Id = s.Id
WHEN NOT MATCHED THEN INSERT (Id, Revision, ModifiedAt)
     VALUES (s.Id, s.Rev, SYSUTCDATETIME());
GO

-- Мінімальний ПУБЛІЧНИЙ набір (Scope = 0) мовою за замовчуванням.
-- Без нього перший запуск покаже сирі ключі на сторінці входу — першому,
-- що бачить будь-хто. Решта ключів додається разом із областями UI.
--
-- ⛔ Це ІЛЮСТРАЦІЯ форми, а не джерело. Єдине джерело —
-- `src/Ecr.Infrastructure/Persistence/Sql/09-seed.sql`; ключі звідти звіряє
-- `SeedIllustrationTests` у `Ecr.Architecture.Tests`.
--
-- ✎ 2026-09-19: тут стояли ключі з префіксом `auth.` — сімох із них у сіді
-- НЕ ІСНУЄ і ніколи не існувало (`auth.title`, `auth.windows`, `auth.local`,
-- `auth.userName`, `auth.password`, `auth.submit`, `auth.mustChange`).
-- Сторінка входу просить `login.*` (`LoginPage.tsx`). Той, хто пішов би за
-- цим прикладом, засіяв би ключі, яких ніхто не читає, і на екрані лишилося б
-- `⟦login.title⟧` — тобто рівно та поломка, від якої коментар вище застерігає.
MERGE sys_ecr.UiString AS t
USING (VALUES
    (N'login.title',           N'en', N'Environmental Compliance Reporting', 0),
    (N'login.windows',         N'en', N'Sign in with Windows',              0),
    (N'login.or',              N'en', N'or',                                0),
    (N'login.user',            N'en', N'User name',                         0),
    (N'login.password',        N'en', N'Password',                          0),
    (N'login.submit',          N'en', N'Sign in',                           0),
    (N'common.save',           N'en', N'Save',                              0),
    (N'common.cancel',         N'en', N'Cancel',                            0),
    (N'common.retry',          N'en', N'Retry',                             0),
    (N'common.loading',        N'en', N'Loading…',                          0),
    (N'err.ECR-AUTH-0401',     N'en', N'Sign in to continue.',              0),
    (N'err.ECR-AUTH-0403',     N'en', N'You do not have permission for this action.', 0),
    (N'err.ECR-AUTH-0423',     N'en', N'The account is locked.',            0),
    (N'err.ECR-PWD-0428',      N'en', N'Password change is required.',      0)
) AS s ([Key], Lang, Val, Scope)
   ON t.[Key] = s.[Key] AND t.LanguageCode = s.Lang
WHEN NOT MATCHED THEN INSERT ([Key], LanguageCode, Value, Scope, ModifiedAt)
     VALUES (s.[Key], s.Lang, s.Val, s.Scope, SYSUTCDATETIME());
GO
```

> **Чому seed саме такий.** Тут лише те, без чого **перший екран непридатний**:
> форма входу і чотири помилки, які на ній можливі. Решта каталогу
> наповнюється разом із областями UI — інакше seed перетворився б на другу
> копію всіх підписів системи і розходився б із нею.
>
> `RU` і `KZ` у seed **немає** навмисно: `ФВ-14.9` гарантує підміну мовою за
> замовчуванням, і цей механізм має бути перевірений із першого дня, а не
> вперше спрацювати через рік.

> **Небезпечні права не потрапляють у вбудовані ролі автоматично.**
> `Calculation.Publish`, `Security.*`,
> `Integration.Manage`, `System.RunJob` видаються **ролям** окремо; склад ролей
> визначає адміністратор замовника, іменних осіб у вимогах немає
> (ФВ-6.12, D-40). Seed створює ролі порожніми за небезпечними правами
> навмисно — це не пропуск.
