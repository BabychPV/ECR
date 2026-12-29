-- ⚠ SET-опції задаються ЯВНО і першими.
-- `sqlcmd` за замовчуванням має `QUOTED_IDENTIFIER OFF`, а `SqlClient` — `ON`.
-- Через це скрипт, який проходить у тестах (їх виконує SqlClient), падає в
-- розгортанні (його виконує DBA через sqlcmd, `09-commands.md` §3) на будь-якій
-- таблиці з фільтрованим індексом або індексованою в'юхою. Опція ще й
-- ЗАПАМ'ЯТОВУЄТЬСЯ в момент створення процедури — тому її треба поставити до
-- першого `CREATE`, а не «якось у сесії».
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- src/Ecr.Infrastructure/Persistence/Sql/12-archive-tables.sql
-- Таблиці схеми `arc` — дзеркало структури `doc` і `calc`.
--
-- ⚠ Створюються СКРИПТОМ, а не міграцією EF, і це не обхідний шлях: різниця
-- між архівом і джерелом ФІЗИЧНА — clustered columnstore і окрема файлова
-- група. Ні того, ні того модель EF не виражає, а покласти архів поруч із
-- джерелом означало б не мати архіву взагалі: сенс саме в іншому стисненні
-- й розміщенні (АРХ-3).
--
-- ⛔ Саме тому `SWITCH PARTITION` сюди не працює: він вимагає однакової
-- файлової групи та ідентичних індексів. Перенесення йде вставкою і
-- видаленням ПІСЛЯ звірки контрольних сум (АРХ-3a).
--
-- Той самий шлях, що для `aud.*` (11) і `sys_ecr.*` (08): таблиця поза
-- моделлю EF створюється скриптом і перевіряється тестом фізичної моделі.
--
-- ⛔ Скрипт СТВОРЮЄ, але не переводить: `IF OBJECT_ID(...) IS NULL` означає, що
-- на вже розгорнутій базі зміна типу тут не застосується сама. Для `D-148`
-- (масштаб 10 → 16) це свідомо лишено так: `ALTER COLUMN` на columnstore з
-- мільярдами рядків — операція обслуговування, а не побічний ефект
-- розгортання. Розбіжність не тиха: `arc.usp_ArchiveYear` звіряє
-- `SUM(ValueNumeric)` джерела й архіву і ЗУПИНЯЄТЬСЯ з «розбіжність
-- контрольних сум» (`03-archive-proc.sql`, тест `ArchiveJobTests`). Переведення
-- наявного архіву — окремий крок у вікні обслуговування.

IF SCHEMA_ID(N'arc') IS NULL EXEC(N'CREATE SCHEMA arc');
GO

IF OBJECT_ID(N'arc.TableInstance', N'U') IS NULL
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

IF OBJECT_ID(N'arc.TableRow', N'U') IS NULL
CREATE TABLE arc.TableRow
(
    PeriodKey       int           NOT NULL,
    Id              bigint        NOT NULL,
    TableInstanceId bigint        NOT NULL,
    RowKey          nvarchar(100) NOT NULL,
    RowDefId        int           NULL,
    Ordinal         int           NOT NULL,
    IsDeleted       bit           NOT NULL,
    ModifiedAt      datetime2(3)  NOT NULL,
    INDEX CCI_arc_TableRow CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

IF OBJECT_ID(N'arc.CellValue', N'U') IS NULL
CREATE TABLE arc.CellValue
(
    PeriodKey            int            NOT NULL,
    TableRowId           bigint         NOT NULL,
    ColumnDefId          int            NOT NULL,
    TableDefId           int            NOT NULL,
    ValueString          nvarchar(1000) NULL,
    ValueNumeric         decimal(34,16) NULL,
    ValueDate            datetime2(3)   NULL,
    ValueBool            bit            NULL,
    ValueRegistryEntryId int            NULL,
    ValueUnitId          int            NULL,
    IsCalculated         bit            NOT NULL,
    IsEmpty              bit            NOT NULL,
    INDEX CCI_arc_CellValue CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

-- Feature (j): parts of month values split between permits (doc.CellPermitPart) — archived with their period, so the
-- per-permit attribution of an archived year is not lost (the month total itself lives in arc.CellValue).
IF OBJECT_ID(N'arc.CellPermitPart', N'U') IS NULL
CREATE TABLE arc.CellPermitPart
(
    PeriodKey       int            NOT NULL,
    Id              bigint         NOT NULL,
    DocumentId      bigint         NOT NULL,
    TableDefId      int            NOT NULL,
    SheetCopyId     bigint         NULL,
    RowKey          nvarchar(100)  NOT NULL,
    ColumnDefId     int            NOT NULL,
    PartNo          tinyint        NOT NULL,
    RegistryEntryId int            NOT NULL,
    DayFrom         date           NOT NULL,
    DayTo           date           NOT NULL,
    ValueNumeric    decimal(34,16) NULL,
    MethodologyId    int           NULL,   -- F200 (PP01): the result a part divides; NULL - a typed number or that of a formula
    OutputCode       nvarchar(64)  NULL,
    SubstanceEntryId int           NULL,
    INDEX CCI_arc_CellPermitPart CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO
IF COL_LENGTH(N'arc.CellPermitPart', N'MethodologyId') IS NULL
    ALTER TABLE arc.CellPermitPart ADD MethodologyId int NULL, OutputCode nvarchar(64) NULL, SubstanceEntryId int NULL;
GO
-- F200: as doc.IX_CellPermitPart_Result: a report by permit searches the parts of each result, in a columnstore every search would be a scan. Only the parts
-- of results stand in it, so it is empty until a year with such parts is archived.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'arc.CellPermitPart') AND name = N'IX_arc_CellPermitPart_Result')
    CREATE NONCLUSTERED INDEX IX_arc_CellPermitPart_Result ON arc.CellPermitPart (DocumentId, RowKey, PeriodKey)
        INCLUDE (TableDefId, SheetCopyId, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
        WHERE MethodologyId IS NOT NULL ON [DATA_ARCHIVE];
GO

-- Debt «ar»: user cell styles (doc.CellStyle) and manual formula overrides (doc.CellFormulaOverride) are partitioned
-- by PeriodKey like the cells. usp_ArchiveYear used to leave them in the hot schema (their partitions were never
-- freed), so an archived year kept rows in DATA_HOT that no archived cell owned. They now move with their period.
IF OBJECT_ID(N'arc.CellStyle', N'U') IS NULL
CREATE TABLE arc.CellStyle
(
    PeriodKey       int          NOT NULL,
    TableRowId      bigint       NOT NULL,
    ColumnDefId     int          NOT NULL,
    BackgroundHex   char(7)      NULL,
    ForegroundHex   char(7)      NULL,
    IsBold          bit          NOT NULL,
    UpdatedAt       datetime2(3) NOT NULL,
    UpdatedByUserId int          NOT NULL,
    INDEX CCI_arc_CellStyle CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

IF OBJECT_ID(N'arc.CellFormulaOverride', N'U') IS NULL
CREATE TABLE arc.CellFormulaOverride
(
    PeriodKey       int            NOT NULL,
    TableRowId      bigint         NOT NULL,
    ColumnDefId     int            NOT NULL,
    TableInstanceId bigint         NOT NULL,
    Reason          nvarchar(1000) NOT NULL,
    SetAt           datetime2(3)   NOT NULL,
    SetByUserId     int            NOT NULL,
    INDEX CCI_arc_CellFormulaOverride CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

-- ✎ D-603: дзеркало doc.CellFormulaOverride.SourceKind/BindingId (ручне значення замість формули чи замість PI). Лише
-- ALTER, без правки CREATE вище: порядок колонок однаковий на свіжій і на оновленій базі (сторож ArchiveMirrorTests).
-- Ключа на ext.CellSourceBinding в архіві немає, як і решти ключів arc.*.
IF COL_LENGTH(N'arc.CellFormulaOverride', N'SourceKind') IS NULL
    ALTER TABLE arc.CellFormulaOverride
        ADD SourceKind tinyint NOT NULL CONSTRAINT DF_arc_CellFormulaOverride_Source DEFAULT (0);
GO

IF COL_LENGTH(N'arc.CellFormulaOverride', N'BindingId') IS NULL
    ALTER TABLE arc.CellFormulaOverride ADD BindingId int NULL;
GO

IF OBJECT_ID(N'arc.CellChange', N'U') IS NULL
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
    IsOutOfWindow   bit            NOT NULL CONSTRAINT DF_arc_CellChange_OutOfWindow DEFAULT (0),
    IsOverwrite     bit            NOT NULL CONSTRAINT DF_arc_CellChange_Overwrite DEFAULT (0),
    Reason          nvarchar(1000) NULL,
    INDEX CCI_arc_CellChange CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

-- ФВ-2.16 / D-239: дзеркало aud.CellChange.IsOutOfWindow для наявних баз.
IF COL_LENGTH(N'arc.CellChange', N'IsOutOfWindow') IS NULL
    ALTER TABLE arc.CellChange
        ADD IsOutOfWindow bit NOT NULL CONSTRAINT DF_arc_CellChange_OutOfWindow DEFAULT (0);
GO

-- D-447: дзеркало aud.CellChange.IsOverwrite для наявних баз (сторож ArchiveMirrorTests).
IF COL_LENGTH(N'arc.CellChange', N'IsOverwrite') IS NULL
    ALTER TABLE arc.CellChange
        ADD IsOverwrite bit NOT NULL CONSTRAINT DF_arc_CellChange_Overwrite DEFAULT (0);
GO

-- ✎ D-461: дзеркало aud.CellChange.Reason для наявних баз (сторож ArchiveMirrorTests).
IF COL_LENGTH(N'arc.CellChange', N'Reason') IS NULL
    ALTER TABLE arc.CellChange
        ADD Reason nvarchar(1000) NULL;
GO

IF OBJECT_ID(N'arc.CalculationResult', N'U') IS NULL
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
    Value                decimal(34,16) NOT NULL,   -- дзеркало calc.CalculationResult (D-148)
    UnitId               int            NOT NULL,
    INDEX CCI_arc_CalculationResult CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

IF OBJECT_ID(N'arc.CalculationStep', N'U') IS NULL
CREATE TABLE arc.CalculationStep
(
    PeriodKey        int            NOT NULL,
    Id               bigint         NOT NULL,
    CalculationRunId bigint         NOT NULL,
    ResultId         bigint         NULL,
    StepOrder        int            NOT NULL,
    StepCode         nvarchar(64)   NOT NULL,
    Expression       nvarchar(2000) NULL,
    Value            decimal(34,16) NULL,       -- дзеркало calc.CalculationStep (D-148)
    TraceJson        nvarchar(max)  NULL,
    INDEX CCI_arc_CalculationStep CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

-- ⛔ Колонки, що з'явилися в `calc.*` ПІСЛЯ першого розгортання, додаються ЛИШЕ
-- тут, а не в `CREATE TABLE` вище: той на розгорнутій базі не виконується
-- (`IF OBJECT_ID … IS NULL`), і колонка в ньому дійшла б лише до свіжих баз.
-- Додавання колонки — не `ALTER COLUMN` із шапки: на columnstore це зміна
-- метаданих, а не переписування мільярдів рядків.
--
-- ⚠ Тип і NULL-придатність — рівно як у джерелі: сторож
-- `ArchiveMirrorTests` звіряє кожну колонку `calc.CalculationResult` і
-- `calc.CalculationStep` з її дзеркалом на розгорнутій базі.
--
-- HSE301 F6 (`D-175`): вид результату — вихід чи проміжне значення.
IF COL_LENGTH(N'arc.CalculationResult', N'Kind') IS NULL
    ALTER TABLE arc.CalculationResult
        ADD Kind tinyint NOT NULL CONSTRAINT DF_arc_CRes_Kind DEFAULT (0);
GO

-- `H-24d-1`: причина маскування в нуль. Колонку `calc.CalculationStep` додали
-- без дзеркала — знайдено сторожем `ArchiveMirrorTests` у кроці HSE301 F6.
IF COL_LENGTH(N'arc.CalculationStep', N'MaskedZero') IS NULL
    ALTER TABLE arc.CalculationStep
        ADD MaskedZero tinyint NOT NULL CONSTRAINT DF_arc_CStep_Masked DEFAULT (0);
GO

-- HSE301 F6: адреса кроку трейсу — документ, рядок, речовина (§7.1).
IF COL_LENGTH(N'arc.CalculationStep', N'DocumentId') IS NULL
    ALTER TABLE arc.CalculationStep ADD DocumentId bigint NULL;
GO

IF COL_LENGTH(N'arc.CalculationStep', N'SourceRowKey') IS NULL
    ALTER TABLE arc.CalculationStep ADD SourceRowKey nvarchar(100) NULL;
GO

IF COL_LENGTH(N'arc.CalculationStep', N'SubstanceEntryId') IS NULL
    ALTER TABLE arc.CalculationStep ADD SubstanceEntryId int NULL;
GO

-- D-401: екземпляр таблиці результату/кроку (`doc.TableInstance.Id`); NULL — запис до D-401.
-- ⚠ `calc.CalculationInput` дзеркала не має — додається лише для результату й кроку.
IF COL_LENGTH(N'arc.CalculationResult', N'TableInstanceId') IS NULL
    ALTER TABLE arc.CalculationResult ADD TableInstanceId bigint NULL;
GO

IF COL_LENGTH(N'arc.CalculationStep', N'TableInstanceId') IS NULL
    ALTER TABLE arc.CalculationStep ADD TableInstanceId bigint NULL;
GO

-- integ-calc-subject (L1): результат розрахунку без документа — `DocumentId` NULL і `CalcSubjectId` (дзеркало
-- calc.CalculationResult, CHECK «рівно один власник» лише в джерелі). Ослаблення NOT NULL → NULL — метадані.
IF COL_LENGTH(N'arc.CalculationResult', N'CalcSubjectId') IS NULL
    ALTER TABLE arc.CalculationResult ADD CalcSubjectId int NULL;
GO

IF EXISTS (SELECT 1 FROM sys.columns
            WHERE object_id = OBJECT_ID(N'arc.CalculationResult') AND name = N'DocumentId' AND is_nullable = 0)
    ALTER TABLE arc.CalculationResult ALTER COLUMN DocumentId bigint NULL;
GO

-- D-565 (PERF-03): стиснений трейс кроку — GZIP(UTF-16LE), формат `COMPRESS(N'…')`; читати
-- `COALESCE(TraceJson, CAST(DECOMPRESS(TraceJsonGz) AS nvarchar(max)))`.
IF COL_LENGTH(N'arc.CalculationStep', N'TraceJsonGz') IS NULL
    ALTER TABLE arc.CalculationStep ADD TraceJsonGz varbinary(max) NULL;
GO

-- D4 аудиту: позначка осиротілого рядка (`doc.TableRow.IsOrphaned`). Без неї
-- архівування+відновлення скидало прапорець у 0, і осиротілі рядки переставали
-- блокувати подання (ECR-SUB-4221). Копіюють `usp_ArchiveYear`/`usp_RestoreYear`.
IF COL_LENGTH(N'arc.TableRow', N'IsOrphaned') IS NULL
    ALTER TABLE arc.TableRow
        ADD IsOrphaned bit NOT NULL CONSTRAINT DF_arc_TableRow_Orph DEFAULT (0);
GO

-- RS (копії аркушів, міграція RS1_SheetCopies): дзеркало doc.TableInstance.SheetCopyId для наявних баз. Без нього
-- архівування+відновлення злило б екземпляр копії з оригіналом (UQ_TableInstance (PeriodKey, DocumentId, TableDefId,
-- SheetCopyId) — дубль на відновленні). Копіюють `usp_ArchiveYear`/`usp_RestoreYear`.
IF COL_LENGTH(N'arc.TableInstance', N'SheetCopyId') IS NULL
    ALTER TABLE arc.TableInstance ADD SheetCopyId bigint NULL;
GO

-- project-window етап 7, §10.4 / §15.2 (P4): ЗНІМОК ОБЧИСЛЕНИХ ЗНАЧЕНЬ заархівованого періоду. Обчислювані колонки звітів
-- беруться з `calc.CalculationResult` × `cfg.CalculationBinding` наживо, а `calc.*`/`cfg.*` не переносяться — тож зміна
-- прив'язки після архівації змінювала б архівні цифри. `arc.usp_ArchiveYear` (КРОК 1) копіює для кожного періоду діапазону:
-- прогони `Current` → `arc.CalcSnapshotRun`, їхні результати → наявну `arc.CalculationResult` (рішення §15.2), прив'язки
-- таблиць, що мають екземпляри в періоді, → `arc.CalcSnapshotBinding`; маркер `arc.CalcSnapshotPeriod` пише транзакція КРОКУ 2.
--
-- ⚠ Ключ усіх трьох — `PeriodKey`, а не рік: процедура архівує ДІАПАЗОН (рік, пів року DBA), і знімок, маркер, звірка й
--    повернення (`usp_RestoreYear`) працюють тими самими межами, що й дані. Прив'язки — на кожен місяць окремо (сотні рядків
--    × 12 — дрібниця поруч із результатами).
-- ⛔ Період БЕЗ маркера читається наживо (`arc.v_Calc*Eff` нижче): роки, заархівовані до цієї версії, знімка не мають і НЕ
--    дозаповнюються (рішення П6 — це була б зміна arc.*); їхні обчислювані колонки поводяться як сьогодні.
-- ⚠ Лише рядки ДОКУМЕНТІВ проєктів: прогони й результати суб'єктів розрахунку (`ProjectId`/`DocumentId` NULL) лишаються
--    живими й у поданнях нижче — їхні рядки потоків не переносяться (§10.4).
IF OBJECT_ID(N'arc.CalcSnapshotPeriod', N'U') IS NULL
CREATE TABLE arc.CalcSnapshotPeriod
(
    PeriodKey    int          NOT NULL,
    ArchiveRunId bigint       NOT NULL,
    TakenAt      datetime2(3) NOT NULL,
    CONSTRAINT PK_arc_CalcSnapshotPeriod PRIMARY KEY CLUSTERED (PeriodKey)
) ON [DATA_ARCHIVE];
GO

IF OBJECT_ID(N'arc.CalcSnapshotRun', N'U') IS NULL
CREATE TABLE arc.CalcSnapshotRun
(
    PeriodKey  int          NOT NULL,
    Id         bigint       NOT NULL,
    ProjectId  int          NOT NULL,
    DocumentId bigint       NULL,
    Status     nvarchar(64) NOT NULL,
    INDEX CCI_arc_CalcSnapshotRun CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

IF OBJECT_ID(N'arc.CalcSnapshotBinding', N'U') IS NULL
CREATE TABLE arc.CalcSnapshotBinding
(
    PeriodKey     int           NOT NULL,
    Id            int           NOT NULL,
    TableDefId    int           NOT NULL,
    ColumnDefId   int           NOT NULL,
    OutputCode    nvarchar(64)  NOT NULL,
    MethodologyId int           NOT NULL,
    IsActive      bit           NOT NULL,
    MatchJson     nvarchar(max) NOT NULL,
    INDEX CCI_arc_CalcSnapshotBinding CLUSTERED COLUMNSTORE
) ON [DATA_ARCHIVE];
GO

-- D-247 / НФ-8.4b: архів аудиту — SWITCH партицій aud.* у дзеркала arc.Audit*.
--
-- ⛔ Чому НЕ існуючий arc.CellChange: він clustered columnstore на [DATA_ARCHIVE],
-- а SWITCH вимагає ідентичної структури (rowstore PK, ті самі індекси, та сама
-- схема партиціонування й файлові групи). Тому цілі SWITCH — окремі таблиці
-- `arc.Audit*`: колонка в колонку, індекс в індекс, на ТІЙ САМІЙ ps_AuditByMonth(ChangedAt).
-- Партиція n джерела перемикається в партицію n цілі (метаданкова операція,
-- без копіювання рядків). Переміщення на дешевший диск — справа DBA (файлова група
-- [AUDIT] партицій, що старіють, див. docs/admin/operations-runbook.md, розділ 7.3).
--
-- ⚠ Колонки й індекси мають ЗБІГАТИСЯ з `11-audit-tables.sql`: SWITCH падає на
-- будь-якій розбіжності (Msg 4943/4904/4912/4913). Додаєш колонку чи індекс до
-- `aud.*` — додай сюди (сторож AuditArchiveSwitchTests).
IF OBJECT_ID(N'arc.AuditCellChange', N'U') IS NULL
BEGIN
    CREATE TABLE arc.AuditCellChange
    (
        Id              bigint         IDENTITY(1,1) NOT NULL,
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
        IsLateEdit      bit            NOT NULL CONSTRAINT DF_arcAudCellChange_Late DEFAULT(0),
        CorrelationId   nvarchar(64)   NULL,
        IsOutOfWindow   bit            NOT NULL CONSTRAINT DF_arcAudCellChange_OutOfWindow DEFAULT(0),
        IsOverwrite     bit            NOT NULL CONSTRAINT DF_arcAudCellChange_Overwrite DEFAULT(0),
        Reason          nvarchar(1000) NULL,
        CONSTRAINT PK_arcAuditCellChange PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
    ) ON ps_AuditByMonth(ChangedAt);
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CellChange_Cell'
               AND object_id = OBJECT_ID(N'arc.AuditCellChange'))
    CREATE INDEX IX_CellChange_Cell
        ON arc.AuditCellChange (DocumentId, TableRowId, ColumnDefId, ChangedAt DESC)
        ON ps_AuditByMonth(ChangedAt);
GO

-- D-447: дзеркало aud.CellChange.IsOverwrite для наявних баз. ⛔ Додається ПІСЛЯ IsOutOfWindow, як і
-- в джерелі (11-audit-tables.sql): SWITCH вимагає тих самих колонок тим самим порядком.
IF COL_LENGTH(N'arc.AuditCellChange', N'IsOverwrite') IS NULL
    ALTER TABLE arc.AuditCellChange
        ADD IsOverwrite bit NOT NULL CONSTRAINT DF_arcAudCellChange_Overwrite DEFAULT(0);
GO

-- ✎ D-461: дзеркало aud.CellChange.Reason для наявних баз. ⛔ ПІСЛЯ IsOverwrite, як і в джерелі
-- (11-audit-tables.sql): SWITCH вимагає тих самих колонок тим самим порядком.
IF COL_LENGTH(N'arc.AuditCellChange', N'Reason') IS NULL
    ALTER TABLE arc.AuditCellChange
        ADD Reason nvarchar(1000) NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CellChange_OutOfWindow'
               AND object_id = OBJECT_ID(N'arc.AuditCellChange'))
    CREATE INDEX IX_CellChange_OutOfWindow
        ON arc.AuditCellChange (DocumentId, PeriodKey, TableRowId, ColumnDefId)
        WHERE IsOutOfWindow = 1
        ON ps_AuditByMonth(ChangedAt);
GO

-- AN-112: дзеркало `IX_CellChange_LateEdit` з `11-audit-tables.sql` (без нього SWITCH
-- партиції `aud.CellChange` → `arc.AuditCellChange` падає). ONLINE — як там.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CellChange_LateEdit'
               AND object_id = OBJECT_ID(N'arc.AuditCellChange'))
BEGIN
    DECLARE @arcLateEditIndex nvarchar(max) =
        N'CREATE INDEX IX_CellChange_LateEdit '
        + N'ON arc.AuditCellChange (DocumentId, PeriodKey) INCLUDE (ColumnDefId) '
        + N'WHERE IsLateEdit = 1'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @arcLateEditIndex;
    EXEC sys.sp_executesql @arcLateEditIndex;
END
GO

-- CL-10b: дзеркало `IX_CellChange_DocPeriodChanged` з `11-audit-tables.sql` (без нього SWITCH партиції
-- `aud.CellChange` → `arc.AuditCellChange` падає). ONLINE — як там.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CellChange_DocPeriodChanged'
               AND object_id = OBJECT_ID(N'arc.AuditCellChange'))
BEGIN
    DECLARE @arcDocPeriodIndex nvarchar(max) =
        N'CREATE INDEX IX_CellChange_DocPeriodChanged '
        + N'ON arc.AuditCellChange (DocumentId, PeriodKey, ChangedAt) INCLUDE (Origin, ChangedByUserId)'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @arcDocPeriodIndex;
    EXEC sys.sp_executesql @arcDocPeriodIndex;
END
GO

IF OBJECT_ID(N'arc.AuditStructureChange', N'U') IS NULL
BEGIN
    CREATE TABLE arc.AuditStructureChange
    (
        Id                bigint         IDENTITY(1,1) NOT NULL,
        ChangedAt         datetime2(3)   NOT NULL,
        TemplateVersionId int            NOT NULL,
        EntityType        nvarchar(64)   NOT NULL,
        EntityId          int            NOT NULL,
        ChangeClass       tinyint        NOT NULL,
        Operation         nvarchar(32)   NOT NULL,
        OldJson           nvarchar(max)  NULL,
        NewJson           nvarchar(max)  NULL,
        ChangeReason      nvarchar(1000) NULL,
        ChangedByUserId   int            NOT NULL,
        CorrelationId     nvarchar(64)   NULL,
        CONSTRAINT PK_arcAuditStructureChange PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
    ) ON ps_AuditByMonth(ChangedAt);
END
GO

-- Q1-05: дзеркало `IX_StructureChange_Entity` з `11-audit-tables.sql` (без нього SWITCH партиції
-- `aud.StructureChange` -> `arc.AuditStructureChange` падає, Msg 4913). Те саме визначення, ONLINE - як там.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_StructureChange_Entity'
               AND object_id = OBJECT_ID(N'arc.AuditStructureChange'))
BEGIN
    DECLARE @arcStructureEntityIndex nvarchar(max) =
        N'CREATE INDEX IX_StructureChange_Entity '
        + N'ON arc.AuditStructureChange (EntityType, EntityId, ChangedAt)'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @arcStructureEntityIndex;
    EXEC sys.sp_executesql @arcStructureEntityIndex;
END
GO

-- B146 (D-536): дзеркало `IX_StructureChange_Recalc` з `11-audit-tables.sql` (SWITCH, Msg 4913). Те саме визначення, ONLINE - як там.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_StructureChange_Recalc'
               AND object_id = OBJECT_ID(N'arc.AuditStructureChange'))
BEGIN
    DECLARE @arcStructureRecalcIndex nvarchar(max) =
        N'CREATE INDEX IX_StructureChange_Recalc '
        + N'ON arc.AuditStructureChange (EntityType, Operation, CorrelationId, ChangedAt)'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @arcStructureRecalcIndex;
    EXEC sys.sp_executesql @arcStructureRecalcIndex;
END
GO

IF OBJECT_ID(N'arc.AuditSecurityEvent', N'U') IS NULL
BEGIN
    CREATE TABLE arc.AuditSecurityEvent
    (
        Id              bigint        IDENTITY(1,1) NOT NULL,
        ChangedAt       datetime2(3)  NOT NULL,
        EventType       nvarchar(64)  NOT NULL,
        TargetUserId    int           NULL,
        TargetRoleId    int           NULL,
        DetailsJson     nvarchar(max) NULL,
        ChangedByUserId int           NOT NULL,
        CorrelationId   nvarchar(64)  NULL,
        CONSTRAINT PK_arcAuditSecurityEvent PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
    ) ON ps_AuditByMonth(ChangedAt);
END
GO

-- I02: the mirror of IX_SecurityEvent_Document (11-audit-tables.sql), for the SWITCH.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_SecurityEvent_Document'
               AND object_id = OBJECT_ID(N'arc.AuditSecurityEvent'))
BEGIN
    DECLARE @securityEventIndex nvarchar(max) =
        N'CREATE INDEX IX_SecurityEvent_Document ON arc.AuditSecurityEvent (EventType, ChangedAt) '
        + N'WHERE EventType IN (N''DocumentDeleted'', N''DocumentKeyChanged'', N''DocumentVersionMigrated'')'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @securityEventIndex;
    EXEC sys.sp_executesql @securityEventIndex;
END
GO

IF OBJECT_ID(N'arc.AuditPublicationEvent', N'U') IS NULL
BEGIN
    CREATE TABLE arc.AuditPublicationEvent
    (
        Id              bigint         IDENTITY(1,1) NOT NULL,
        ChangedAt       datetime2(3)   NOT NULL,
        EntityType      nvarchar(64)   NOT NULL,
        EntityId        int            NOT NULL,
        ResultDiffJson  nvarchar(max)  NULL,
        ChangeReason    nvarchar(1000) NOT NULL,
        ChangedByUserId int            NOT NULL,
        CONSTRAINT PK_arcAuditPublicationEvent PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
    ) ON ps_AuditByMonth(ChangedAt);
END
GO

-- Архівований аудит так само незмінний: UPDATE/DELETE відхиляються (THROW 50060,
-- як у aud.*). SWITCH (туди й назад) — DDL, тригерів не запускає.
CREATE OR ALTER TRIGGER arc.TR_AuditCellChange_Immutable
ON arc.AuditCellChange
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Архів arc.AuditCellChange незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

CREATE OR ALTER TRIGGER arc.TR_AuditStructureChange_Immutable
ON arc.AuditStructureChange
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Архів arc.AuditStructureChange незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

CREATE OR ALTER TRIGGER arc.TR_AuditSecurityEvent_Immutable
ON arc.AuditSecurityEvent
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Архів arc.AuditSecurityEvent незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

CREATE OR ALTER TRIGGER arc.TR_AuditPublicationEvent_Immutable
ON arc.AuditPublicationEvent
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Архів arc.AuditPublicationEvent незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

-- B70 (слово людини: «заархівовані дані не мають змінюватися»; «від адміна SQL ніщо не захищає»): ВІДБИТОК рядка
-- архіву табличних даних. Застосунок архів не пише (B69); ця в'юха дає ВИЯВЛЕННЯ прямої правки в SQL.
--
-- ⚠ Один вираз на обидва боки: `arc.usp_ArchiveYear` (03) записує з неї еталон у `itg.ArchiveRun` у момент
--    архівації, а `ConsistencyCheckJob` (ARCHIVE_CHECKSUM, сутність `arc.Period`) рахує з неї поточний стан і
--    звіряє. Два окремі вирази розійшлися б від першої ж правки одного з них — і кожен архів став би «зміненим».
--
-- ⚠ Хеш — перші 8 байт SHA2_256 серіалізації рядка; агрегат — СУМА (decimal(38,0)) по періоду, а не XOR
--    (`CHECKSUM_AGG`): у XOR два однакові рядки взаємознищуються, а `BINARY_CHECKSUM` має відомі колізії на
--    рядкових значеннях. Сума 64-бітних хешів не залежить від порядку (columnstore не має порядку) і змінюється від
--    будь-якої правки значення, вставки чи видалення рядка з імовірністю колізії ~2^-64. Ключ рядка входить у
--    серіалізацію: обмін значеннями між двома комірками теж видно.
--
-- ⚠ Серіалізація однозначна: рядки — з префіксом довжини в байтах (роздільник усередині тексту не зсуває полів),
--    NULL — окремий маркер `~`, а не порожній рядок, дати — стиль 126, числа — CONVERT повного масштабу.
--
-- ⛔ Лише читання: в'юха не пише в arc.* (сторож B69), а служба читає її через db_datareader — нового GRANT не треба.
CREATE OR ALTER VIEW arc.ArchiveRowHash
AS
SELECT CAST(1 AS tinyint) AS Kind,
       c.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           c.TableRowId, N'|', c.ColumnDefId, N'|', c.TableDefId, N'|',
           CASE WHEN c.ValueString IS NULL THEN N'~'
                ELSE CONCAT(DATALENGTH(c.ValueString), N':', c.ValueString) END, N'|',
           ISNULL(CONVERT(nvarchar(60), c.ValueNumeric), N'~'), N'|',
           ISNULL(CONVERT(nvarchar(30), c.ValueDate, 126), N'~'), N'|',
           ISNULL(CONVERT(nvarchar(1), c.ValueBool), N'~'), N'|',
           ISNULL(CONVERT(nvarchar(12), c.ValueRegistryEntryId), N'~'), N'|',
           ISNULL(CONVERT(nvarchar(12), c.ValueUnitId), N'~'), N'|',
           c.IsCalculated, N'|', c.IsEmpty)), 1, 8) AS bigint) AS RowHash
  FROM arc.CellValue AS c
UNION ALL
SELECT CAST(2 AS tinyint),
       r.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           r.Id, N'|', r.TableInstanceId, N'|',
           DATALENGTH(r.RowKey), N':', r.RowKey, N'|',
           ISNULL(CONVERT(nvarchar(12), r.RowDefId), N'~'), N'|',
           r.Ordinal, N'|', r.IsDeleted, N'|', r.IsOrphaned, N'|',
           CONVERT(nvarchar(30), r.ModifiedAt, 126))), 1, 8) AS bigint)
  FROM arc.TableRow AS r
UNION ALL
SELECT CAST(3 AS tinyint),
       t.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           t.Id, N'|', t.DocumentId, N'|', t.TableDefId, N'|',
           CONVERT(nvarchar(30), t.CreatedAt, 126), N'|',
           CONVERT(nvarchar(30), t.ModifiedAt, 126), N'|',
           ISNULL(CONVERT(nvarchar(20), t.SheetCopyId), N'~'))), 1, 8) AS bigint)
  FROM arc.TableInstance AS t
-- B87 (борг B70): частини місяця між дозволами, стилі комірок і ручні перевизначення формул теж переїжджають в архів
-- (`usp_ArchiveYear`) і так само не мають змінюватися. ⛔ Вирази Kind 1–3 вище НЕ ЗМІНЮВАТИ: на живих базах уже лежать
-- еталони, пораховані ними, і будь-яка правка серіалізації зробила б «зміненим» кожен заархівований рік. Нові види лише
-- ДОПИСУЮТЬСЯ; еталон без них (архів до B87) звіряється лише за Kind 1–3 (`ArchiveTamperCheck`).
UNION ALL
SELECT CAST(4 AS tinyint),
       pp.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           pp.Id, N'|', pp.DocumentId, N'|', pp.TableDefId, N'|',
           ISNULL(CONVERT(nvarchar(20), pp.SheetCopyId), N'~'), N'|',
           DATALENGTH(pp.RowKey), N':', pp.RowKey, N'|',
           pp.ColumnDefId, N'|', pp.PartNo, N'|', pp.RegistryEntryId, N'|',
           CONVERT(nvarchar(10), pp.DayFrom, 23), N'|',
           CONVERT(nvarchar(10), pp.DayTo, 23), N'|',
           ISNULL(CONVERT(nvarchar(60), pp.ValueNumeric), N'~'))), 1, 8) AS bigint)
  FROM arc.CellPermitPart AS pp
UNION ALL
SELECT CAST(5 AS tinyint),
       s.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           s.TableRowId, N'|', s.ColumnDefId, N'|',
           CASE WHEN s.BackgroundHex IS NULL THEN N'~'
                ELSE CONCAT(DATALENGTH(s.BackgroundHex), N':', s.BackgroundHex) END, N'|',
           CASE WHEN s.ForegroundHex IS NULL THEN N'~'
                ELSE CONCAT(DATALENGTH(s.ForegroundHex), N':', s.ForegroundHex) END, N'|',
           s.IsBold, N'|',
           CONVERT(nvarchar(30), s.UpdatedAt, 126), N'|',
           s.UpdatedByUserId)), 1, 8) AS bigint)
  FROM arc.CellStyle AS s
UNION ALL
SELECT CAST(6 AS tinyint),
       o.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           o.TableRowId, N'|', o.ColumnDefId, N'|', o.TableInstanceId, N'|',
           DATALENGTH(o.Reason), N':', o.Reason, N'|',
           CONVERT(nvarchar(30), o.SetAt, 126), N'|',
           o.SetByUserId)), 1, 8) AS bigint)
  FROM arc.CellFormulaOverride AS o
-- P4 (project-window §10.4): знімок обчислених значень — результати (7), прогони (8), прив'язки (9) і маркер періоду (10).
-- ⛔ Як і для B87: вирази 1–6 вище НЕ ЗМІНЮВАТИ, нові види лише ДОПИСУЮТЬСЯ; еталон без них (архів до P4) звіряється лише за
--    тими видами, які має (`ArchiveTamperCheck`, `PeriodPrint.SameData`).
UNION ALL
SELECT CAST(7 AS tinyint),
       cr.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           cr.Id, N'|', cr.CalculationRunId, N'|', cr.MethodologyVersionId, N'|',
           ISNULL(CONVERT(nvarchar(20), cr.DocumentId), N'~'), N'|',
           ISNULL(CONVERT(nvarchar(12), cr.CalcSubjectId), N'~'), N'|',
           ISNULL(CONVERT(nvarchar(20), cr.TableInstanceId), N'~'), N'|',
           CASE WHEN cr.SourceRowKey IS NULL THEN N'~'
                ELSE CONCAT(DATALENGTH(cr.SourceRowKey), N':', cr.SourceRowKey) END, N'|',
           ISNULL(CONVERT(nvarchar(12), cr.SubstanceEntryId), N'~'), N'|',
           DATALENGTH(cr.OutputCode), N':', cr.OutputCode, N'|',
           CONVERT(nvarchar(60), cr.Value), N'|', cr.UnitId, N'|', cr.Kind)), 1, 8) AS bigint)
  FROM arc.CalculationResult AS cr
UNION ALL
SELECT CAST(8 AS tinyint),
       sr.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           sr.Id, N'|', sr.ProjectId, N'|',
           ISNULL(CONVERT(nvarchar(20), sr.DocumentId), N'~'), N'|',
           DATALENGTH(sr.Status), N':', sr.Status)), 1, 8) AS bigint)
  FROM arc.CalcSnapshotRun AS sr
UNION ALL
SELECT CAST(9 AS tinyint),
       sb.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           sb.Id, N'|', sb.TableDefId, N'|', sb.ColumnDefId, N'|',
           DATALENGTH(sb.OutputCode), N':', sb.OutputCode, N'|',
           sb.MethodologyId, N'|', sb.IsActive, N'|',
           DATALENGTH(sb.MatchJson), N':', sb.MatchJson)), 1, 8) AS bigint)
  FROM arc.CalcSnapshotBinding AS sb
UNION ALL
SELECT CAST(10 AS tinyint),
       sp.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           sp.PeriodKey, N'|', sp.ArchiveRunId, N'|',
           CONVERT(nvarchar(30), sp.TakenAt, 126))), 1, 8) AS bigint)
  FROM arc.CalcSnapshotPeriod AS sp
-- ✎ D-603: вид джерела ручного значення (формула / PI) і прив'язка — ОКРЕМИЙ вид 11 над тими самими рядками
-- arc.CellFormulaOverride. ⛔ Не в Kind 6: його еталони вже лежать на живих базах, і нові поля в серіалізації зробили б
-- «зміненим» кожен рік із ручними значеннями. Еталон без виду 11 (архів до D-603) звіряється без нього.
UNION ALL
SELECT CAST(11 AS tinyint),
       o.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           o.TableRowId, N'|', o.ColumnDefId, N'|', o.SourceKind, N'|',
           ISNULL(CONVERT(nvarchar(12), o.BindingId), N'~'))), 1, 8) AS bigint)
  FROM arc.CellFormulaOverride AS o
-- F200: the result a part divides, a kind of its own over the same rows of arc.CellPermitPart. Not in kind 4: its references lie in live databases, and the
-- older version, after a way back, would find a change nobody made. A reference without kind 12 is compared without it.
UNION ALL
SELECT CAST(12 AS tinyint),
       pn.PeriodKey,
       CAST(SUBSTRING(HASHBYTES('SHA2_256', CONCAT(
           pn.Id, N'|', pn.MethodologyId, N'|',
           DATALENGTH(pn.OutputCode), N':', pn.OutputCode, N'|',
           ISNULL(CONVERT(nvarchar(12), pn.SubstanceEntryId), N'~'))), 1, 8) AS bigint)
  FROM arc.CellPermitPart AS pn
 WHERE pn.MethodologyId IS NOT NULL;
GO

-- R-1 (audit 2026-11, D-498): the SSRS views (05-rpt-views.sql) read archived years from arc.* with the same per-row
-- shape as the hot branch. arc.CellValue / arc.TableRow are clustered columnstores: without a B-tree every query of a
-- stable view paid a scan of the archive, even for a live year (measured on the Land-shaped test: reads x2 without a
-- predicate, x25 for one document and period). These two indexes give the archive branch a seek by (period, row) and
-- (period, instance). Not ONLINE: SQL Server refuses an online build on a table with a columnstore index, so on a
-- database whose arc.* is already large the first deploy builds them offline (maintenance window, runbook section 8).
-- They slow the bulk copy of usp_ArchiveYear
-- (step 1) a little; measure on the customer's volume together with the reports.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'arc.CellValue') AND name = N'IX_arc_CellValue_Row')
    CREATE NONCLUSTERED INDEX IX_arc_CellValue_Row ON arc.CellValue (PeriodKey, TableRowId, ColumnDefId) ON [DATA_ARCHIVE];
GO

-- E09: the key of the row and Id with it. The permit of a number may stand in the same row of another month (rpt.v_DocumentNumbersByPermit): it is looked for
-- in the instances of the document in that year (the second index), and in each of them by the key of the row. Without them the view worked out the permits
-- of the whole archive for every report. An index of an older version has the instance alone and is built again once.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'arc.TableRow') AND name = N'IX_arc_TableRow_Instance')
    CREATE NONCLUSTERED INDEX IX_arc_TableRow_Instance ON arc.TableRow (PeriodKey, TableInstanceId, RowKey) INCLUDE (Id, IsDeleted) ON [DATA_ARCHIVE];
ELSE IF INDEXKEY_PROPERTY(OBJECT_ID(N'arc.TableRow'), INDEXPROPERTY(OBJECT_ID(N'arc.TableRow'), N'IX_arc_TableRow_Instance', 'IndexID'), 3, 'ColumnId')
        IS NULL
    CREATE NONCLUSTERED INDEX IX_arc_TableRow_Instance ON arc.TableRow (PeriodKey, TableInstanceId, RowKey) INCLUDE (Id, IsDeleted)
        WITH (DROP_EXISTING = ON) ON [DATA_ARCHIVE];
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'arc.TableInstance') AND name = N'IX_arc_TableInstance_Document')
    CREATE NONCLUSTERED INDEX IX_arc_TableInstance_Document ON arc.TableInstance (DocumentId, TableDefId, PeriodKey) INCLUDE (Id, SheetCopyId) ON [DATA_ARCHIVE];
GO

-- P4 (project-window §10.4): «ЧИННІ ДЖЕРЕЛА» обчислених значень для архівних гілок подань (P5) і зрізу API (P6). Період із
-- маркером `arc.CalcSnapshotPeriod` — знімок, зроблений `arc.usp_ArchiveYear`; без маркера — живі `calc.*`/`cfg.*`, як
-- сьогодні (роки, заархівовані до P4, без дозаповнення — П6). Імена й типи колонок — як у джерел, тож заміна джерела в
-- запиті не змінює форми результату; `IsSnapshot` каже, звідки рядок.
-- ⚠ Прогони й результати суб'єктів розрахунку (`ProjectId`/`DocumentId` NULL) знімок не бере — вони живі завжди.
-- ⛔ Лише читання (B69); служба читає через db_datareader — нового GRANT не треба.
CREATE OR ALTER VIEW arc.v_CalcRunEff
AS
SELECT sr.PeriodKey, sr.Id, sr.ProjectId, sr.DocumentId, sr.Status, CAST(1 AS bit) AS IsSnapshot
  FROM arc.CalcSnapshotRun AS sr
 WHERE EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = sr.PeriodKey)
UNION ALL
SELECT r.PeriodKey, r.Id, r.ProjectId, r.DocumentId, r.Status, CAST(0 AS bit)
  FROM calc.CalculationRun AS r
 WHERE r.ProjectId IS NULL
    OR NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = r.PeriodKey);
GO

CREATE OR ALTER VIEW arc.v_CalcResultEff
AS
SELECT cr.PeriodKey, cr.Id, cr.CalculationRunId, cr.MethodologyVersionId, cr.DocumentId, cr.CalcSubjectId,
       cr.TableInstanceId, cr.SourceRowKey, cr.SubstanceEntryId, cr.OutputCode, cr.Value, cr.UnitId, cr.Kind,
       CAST(1 AS bit) AS IsSnapshot
  FROM arc.CalculationResult AS cr
 WHERE EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = cr.PeriodKey)
UNION ALL
SELECT cr.PeriodKey, cr.Id, cr.CalculationRunId, cr.MethodologyVersionId, cr.DocumentId, cr.CalcSubjectId,
       cr.TableInstanceId, cr.SourceRowKey, cr.SubstanceEntryId, cr.OutputCode, cr.Value, cr.UnitId, cr.Kind,
       CAST(0 AS bit)
  FROM calc.CalculationResult AS cr
 WHERE cr.DocumentId IS NULL
    OR NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = cr.PeriodKey);
GO

-- ⚠ Живі прив'язки не мають періоду — тут вони розгорнуті на кожен ключ `doc.Period` без маркера (періоди не переносяться,
--    тож архівний місяць там є завжди). Споживач пише `b.PeriodKey = ti.PeriodKey` однаково для обох гілок.
CREATE OR ALTER VIEW arc.v_CalcBindingEff
AS
SELECT sb.PeriodKey, sb.Id, sb.TableDefId, sb.ColumnDefId, sb.OutputCode, sb.MethodologyId, sb.IsActive, sb.MatchJson,
       CAST(1 AS bit) AS IsSnapshot
  FROM arc.CalcSnapshotBinding AS sb
 WHERE EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = sb.PeriodKey)
UNION ALL
SELECT p.PeriodKey, b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MethodologyId, b.IsActive, b.MatchJson,
       CAST(0 AS bit)
  FROM cfg.CalculationBinding AS b
 CROSS JOIN (SELECT DISTINCT dp.PeriodKey FROM doc.Period AS dp) AS p
 WHERE NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = p.PeriodKey);
GO

-- R4: the bindings of results for the generated report views: the present ones (SetId = 0) and those held by the approvals of
-- sheets (SetId = cfg.ApprovedBindingSet.Id, always active). A reader takes ONE SetId per sheet month: that of the approval, or 0.
CREATE OR ALTER VIEW cfg.v_ResultBinding
AS
SELECT b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MethodologyId, b.IsActive, b.MatchJson, 0 AS SetId
  FROM cfg.CalculationBinding AS b
UNION ALL
SELECT f.BindingId, f.TableDefId, f.ColumnDefId, f.OutputCode, f.MethodologyId, CAST(1 AS bit), f.MatchJson, f.SetId
  FROM cfg.ApprovedBindingSetItem AS f;
GO

-- fx-year-result-held-binding: THE rule what an approved month shows in a column of the whole year. The number lives in the first month and
-- is shown in every month, so while a month of the year is approved, the earliest of these approvals decides the column alone: the binding
-- it holds, or nothing (BindingId NULL, listed only for a column that is bound now). The present bindings do not count for such a column,
-- not even where the approved cell is blank. The screens, the exports, the issues, the calculation, the next approval and the reports read
-- this view. A sheet copy has results of its own and is not here, nor is an approval that does not know its bindings.
-- fx-common-column-added-mid-year: an approval that is older than the column (wf.ApprovedLateColumn) decides nothing about it. The earliest
-- one that knows the column does; while there is none, the present bindings apply, as in an open year.
CREATE OR ALTER VIEW cfg.v_YearResultBinding
AS
WITH h AS (
SELECT a.Id, a.DocumentId, a.PeriodKey / 100 AS Yr, a.SheetDefId, a.ApprovedBindingSetId,
       ROW_NUMBER() OVER (PARTITION BY a.DocumentId, a.SheetDefId, a.PeriodKey / 100 ORDER BY a.ApprovedAt, a.PeriodKey) AS Nr
  FROM wf.ApprovalState AS a
 WHERE a.Status = 2 AND a.SheetCopyId IS NULL AND a.ApprovedBindingSetId IS NOT NULL)
SELECT h.DocumentId, h.Yr, h.SheetDefId, t.Id AS TableDefId, c.Id AS ColumnDefId,
       f.BindingId, f.MethodologyId, f.OutputCode, f.MatchJson
  FROM h
  JOIN cfg.SheetDef AS s ON s.Id = h.SheetDefId
  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.WorkflowMode = 0 AND v.Layout = 1
  JOIN cfg.TableDef AS t ON t.SheetDefId = h.SheetDefId AND t.LayoutKind IN (0, 3)
  JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id AND c.IsMonthColumn = 0 AND c.DataType = 8 AND c.IsDeleted = 0
  LEFT JOIN cfg.ApprovedBindingSetItem AS f ON f.SetId = h.ApprovedBindingSetId AND f.ColumnDefId = c.Id
 WHERE h.Nr = 1
   AND (f.BindingId IS NOT NULL OR EXISTS (SELECT 1 FROM cfg.CalculationBinding AS b WHERE b.ColumnDefId = c.Id AND b.IsActive = 1))
   AND NOT EXISTS (SELECT 1 FROM wf.ApprovedLateColumn AS l WHERE l.ApprovalStateId = h.Id AND l.ColumnDefId = c.Id)
UNION ALL
SELECT h.DocumentId, h.Yr, h.SheetDefId, t.Id, c.Id, x.BindingId, x.MethodologyId, x.OutputCode, x.MatchJson
  FROM h
  JOIN wf.ApprovedLateColumn AS l ON l.ApprovalStateId = h.Id
  JOIN cfg.SheetDef AS s ON s.Id = h.SheetDefId
  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.WorkflowMode = 0 AND v.Layout = 1
  JOIN cfg.ColumnDef AS c ON c.Id = l.ColumnDefId AND c.IsMonthColumn = 0 AND c.DataType = 8 AND c.IsDeleted = 0
  JOIN cfg.TableDef AS t ON t.Id = c.TableDefId AND t.SheetDefId = h.SheetDefId AND t.LayoutKind IN (0, 3)
 OUTER APPLY (SELECT TOP (1) n.ApprovedBindingSetId AS SetId
                FROM wf.ApprovalState AS n
               WHERE n.DocumentId = h.DocumentId AND n.SheetDefId = h.SheetDefId AND n.PeriodKey > h.Yr * 100 AND n.PeriodKey < h.Yr * 100 + 100
                 AND n.Status = 2 AND n.SheetCopyId IS NULL AND n.ApprovedBindingSetId IS NOT NULL
                 AND NOT EXISTS (SELECT 1 FROM wf.ApprovedLateColumn AS e WHERE e.ApprovalStateId = n.Id AND e.ColumnDefId = c.Id)
               ORDER BY n.ApprovedAt, n.PeriodKey) AS o
 OUTER APPLY (SELECT f.BindingId, f.MethodologyId, f.OutputCode, f.MatchJson
                FROM cfg.ApprovedBindingSetItem AS f
               WHERE f.SetId = o.SetId AND f.ColumnDefId = c.Id
              UNION ALL
              SELECT b.Id, b.MethodologyId, b.OutputCode, b.MatchJson
                FROM cfg.CalculationBinding AS b
               WHERE o.SetId IS NULL AND b.ColumnDefId = c.Id AND b.IsActive = 1) AS x
 WHERE h.Nr = 1
   AND (x.BindingId IS NOT NULL OR EXISTS (SELECT 1 FROM cfg.CalculationBinding AS b WHERE b.ColumnDefId = c.Id AND b.IsActive = 1));
GO

-- The same over the bindings in effect per month. An approved set belongs to no month: PeriodKey = 0.
CREATE OR ALTER VIEW arc.v_ResultBindingEff
AS
SELECT b.PeriodKey, b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MethodologyId, b.IsActive, b.MatchJson, 0 AS SetId
  FROM arc.v_CalcBindingEff AS b
UNION ALL
SELECT 0, f.BindingId, f.TableDefId, f.ColumnDefId, f.OutputCode, f.MethodologyId, CAST(1 AS bit), f.MatchJson, f.SetId
  FROM cfg.ApprovedBindingSetItem AS f;
GO
