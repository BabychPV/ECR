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

-- src/Ecr.Infrastructure/Persistence/Sql/11-audit-tables.sql
--
-- Таблиці схеми `aud` — аудит (§12 `02a-db-schema.md`).
--
-- ⚠ ЧОМУ ЦЕ ОКРЕМИЙ СКРИПТ
-- Та сама причина, що у `08-system-tables.sql`: у таблиць `aud.*` **немає
-- доменних сутностей**, доступ до них іде через порт `IAuditWriter`
-- пакетним записом, а чого немає в моделі EF — того міграція не створить.
-- Без цього скрипта модуль 1.9 (аудит) неможливо ні реалізувати, ні
-- перевірити: `IAuditWriter` не має куди писати (`Q-049`).
--
-- ⚠ ПОРЯДОК: цей скрипт має йти ПЕРЕД `07-partition-tables.sql`, бо `07`
-- переносить `aud.CellChange`, `StructureChange`, `SecurityEvent` і
-- `PublicationEvent` на `ps_AuditByMonth`. Якщо таблиць ще немає, `07` їх
-- просто пропускає — і аудит лишається на `PRIMARY` з усіма наслідками
-- `Q-035`.
--
-- Витягнуто ДОСЛІВНО з `02a-db-schema.md` §12.
-- Ідемпотентний: усе під `IF OBJECT_ID(...) IS NULL`.

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF SCHEMA_ID(N'aud') IS NULL
    EXEC(N'CREATE SCHEMA aud AUTHORIZATION dbo;');
GO

IF OBJECT_ID(N'aud.CellChange', N'U') IS NULL
BEGIN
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
        IsOutOfWindow   bit            NOT NULL CONSTRAINT DF_CellChange_OutOfWindow DEFAULT(0),
        IsOverwrite     bit            NOT NULL CONSTRAINT DF_CellChange_Overwrite DEFAULT(0),
        Reason          nvarchar(1000) NULL,
        CONSTRAINT PK_CellChange PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt)
    ) ON ps_AuditByMonth(ChangedAt);
END
GO

-- ФВ-2.16 / D-239: правка, дозволена політикою Warn («дозволити з позначкою»)
-- поза вікном доступу до періоду. Окреме від IsLateEdit (Grace/Reopen, D-70).
-- Апгрейд наявних баз: ADD з DEFAULT(0) — наявні рядки лишаються 0; тригер
-- незмінності (THROW 50060) спрацьовує лише на UPDATE/DELETE, а не на DDL.
IF COL_LENGTH(N'aud.CellChange', N'IsOutOfWindow') IS NULL
    ALTER TABLE aud.CellChange
        ADD IsOutOfWindow bit NOT NULL CONSTRAINT DF_CellChange_OutOfWindow DEFAULT(0);
GO

-- D-447: свідомий перезапис рядка, зміненого кимось іншим після експорту книги (AN-114/D-338),
-- окремим прапорцем, а не лише `Origin = ImportOverwrite`: на поданому аркуші погоджувача
-- `Origin = ApproverEdit` (D-442/D-445), і одна колонка обидві позначки не вміщувала.
-- Апгрейд наявних баз — як IsOutOfWindow вище: ADD з DEFAULT(0), наявні рядки лишаються 0
-- (до D-447 звичайний перезапис читається з `Origin = ImportOverwrite`, перезапис погоджувача
-- не зберігся ніде). ⛔ Дзеркала — `arc.CellChange` і ціль SWITCH `arc.AuditCellChange`
-- (12-archive-tables.sql): та сама колонка ТИМ САМИМ порядком, інакше SWITCH падає (Msg 4943/4904).
IF COL_LENGTH(N'aud.CellChange', N'IsOverwrite') IS NULL
    ALTER TABLE aud.CellChange
        ADD IsOverwrite bit NOT NULL CONSTRAINT DF_CellChange_Overwrite DEFAULT(0);
GO

-- ✎ D-461: причина ручного значення замість формули (`Origin = FormulaOverride`) — журнал і є записом «хто/чому».
-- NULL для всіх інших походжень і для давніх рядків. Апгрейд наявних баз — ADD nullable-колонки (лише метадані).
-- ⛔ Дзеркала — `arc.CellChange` і ціль SWITCH `arc.AuditCellChange` (12-archive-tables.sql): та сама колонка ТИМ
-- САМИМ порядком (після IsOverwrite), інакше SWITCH падає (Msg 4943/4904).
IF COL_LENGTH(N'aud.CellChange', N'Reason') IS NULL
    ALTER TABLE aud.CellChange
        ADD Reason nvarchar(1000) NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CellChange_Cell'
               AND object_id = OBJECT_ID(N'aud.CellChange'))
BEGIN
    CREATE INDEX IX_CellChange_Cell
        ON aud.CellChange (DocumentId, TableRowId, ColumnDefId, ChangedAt DESC)
        ON ps_AuditByMonth(ChangedAt);
END
GO

-- ФВ-2.16 / D-239: значок «правка поза вікном» у зрізі сітки
-- (`AuditReader.OutOfWindowCellsSql`). Фільтрований: такі правки рідкісні, тож
-- індекс майже порожній, а зріз не читає звичайних правок документа. Вирівняний
-- по ps_AuditByMonth, як і решта індексів таблиці (перевірка THROW 50031 у 07).
-- Ідемпотентний: наявні бази отримують його тим самим скриптом.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CellChange_OutOfWindow'
               AND object_id = OBJECT_ID(N'aud.CellChange'))
BEGIN
    CREATE INDEX IX_CellChange_OutOfWindow
        ON aud.CellChange (DocumentId, PeriodKey, TableRowId, ColumnDefId)
        WHERE IsOutOfWindow = 1
        ON ps_AuditByMonth(ChangedAt);
END
GO

-- P1-05 / AN-112 (DBA-PROPOSALS §3): позначка «пізня правка» у переліку документів,
-- на картці й фільтр `hasLateEdits` (`DocumentStore.LateEditDocumentIds`).
-- Предикат запиту: `IsLateEdit = 1` (фільтр індексу), `DocumentId IN (сторінка)`,
-- `PeriodKey = @p` (лише в тексті «за період», AN-109) і `ColumnDefId` у NOT EXISTS
-- (сховані колонки/таблиці/аркуші) — тож ключ (DocumentId, PeriodKey) + INCLUDE
-- (ColumnDefId) покриває запит без key lookup у кластерний індекс. Фільтрований:
-- пізні правки рідкісні (лише Grace/Reopen, D-70), індекс майже порожній.
-- Вирівняний по ps_AuditByMonth, як решта індексів таблиці (THROW 50031 у 07).
-- ONLINE — лише там, де він є (EngineEdition 3/5/8; на Standard/Express — помилка
-- 1712), той самий прийом, що в міграції B18HotPathIndexes. Ідемпотентний.
-- Фільтрований індекс потребує QUOTED_IDENTIFIER ON (`sqlcmd -I`; поставлено вгорі).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CellChange_LateEdit'
               AND object_id = OBJECT_ID(N'aud.CellChange'))
BEGIN
    DECLARE @lateEditIndex nvarchar(max) =
        N'CREATE INDEX IX_CellChange_LateEdit '
        + N'ON aud.CellChange (DocumentId, PeriodKey) INCLUDE (ColumnDefId) '
        + N'WHERE IsLateEdit = 1'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @lateEditIndex;
    EXEC sys.sp_executesql @lateEditIndex;
END
GO

-- CL-10b (замір на scratch-копії Land 05.11, 5,5 млн рядків): карта застарілості (`StaleResultsMapCache`,
-- `StaleMap:authors`) з'єднує `c.DocumentId = x.DocumentId AND c.PeriodKey = @p AND c.ChangedAt > r.StartedAt` - без
-- цього ключа кожен період читав 1,1-1,4 млн сторінок, підсумок історичного періоду після спливу кешу 3,8-5,8 с; з ним -
-- 0,48-0,52 с. INCLUDE (Origin, ChangedByUserId) - фільтр `Origin <> 'Recalculation'` і автори без key lookup.
-- ⛔ Вирівняний по ps_AuditByMonth і ДЗЕРКАЛЬНИЙ у `arc.AuditCellChange` (12-archive-tables.sql): без дзеркала SWITCH
-- архівації падає (Msg 4913). Побудова на 5,5 млн: ONLINE 72 с, офлайн 20 с (журнал +0,4-1 ГБ). Ідемпотентний.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CellChange_DocPeriodChanged'
               AND object_id = OBJECT_ID(N'aud.CellChange'))
BEGIN
    DECLARE @docPeriodIndex nvarchar(max) =
        N'CREATE INDEX IX_CellChange_DocPeriodChanged '
        + N'ON aud.CellChange (DocumentId, PeriodKey, ChangedAt) INCLUDE (Origin, ChangedByUserId)'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @docPeriodIndex;
    EXEC sys.sp_executesql @docPeriodIndex;
END
GO

IF OBJECT_ID(N'aud.StructureChange', N'U') IS NULL
BEGIN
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
END
GO

-- Q1-05: історія сутності конфігурації (`AuditReader.ReadStructureChangesAsync`:
-- `EntityType IN (...) AND EntityId = @id ORDER BY ChangedAt DESC, Id DESC`) і перемикання наборів довідників
-- (`ReadRegistrySetSwitchesAsync`: `EntityType = N'cfg.RegistryDef' AND EntityId = 0`) читають журнал БЕЗ вікна
-- часу (структурних змін одиниці на день), а кластерний ключ (ChangedAt, Id) за сутністю не шукає - кожен запит
-- ішов зворотним скном усіх партицій. Ключ (EntityType, EntityId, ChangedAt) дає seek по сутності й порядок
-- `ChangedAt DESC, Id DESC` зворотним проходом індексу (Id - неявний останній ключовий стовпець).
--
-- ⛔ Вирівняний по ps_AuditByMonth, як і решта індексів таблиці (перевірка THROW 50031 у 07), і ДЗЕРКАЛЬНИЙ
-- у `arc.AuditStructureChange` (12-archive-tables.sql): `arc.usp_ArchiveAudit` перемикає партиції SWITCH, а той
-- падає на будь-якій розбіжності індексів джерела й цілі (Msg 4913). Додаєш/міняєш тут - міняй там
-- (сторож AuditStructureChangeEntityIndexTests).
-- ONLINE - лише там, де він є (EngineEdition 3/5/8; на Standard/Express - помилка 1712), як у IX_CellChange_LateEdit.
-- Ідемпотентний: наявні бази отримують його тим самим скриптом; таблиця мала, побудова - секунди.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_StructureChange_Entity'
               AND object_id = OBJECT_ID(N'aud.StructureChange'))
BEGIN
    DECLARE @structureEntityIndex nvarchar(max) =
        N'CREATE INDEX IX_StructureChange_Entity '
        + N'ON aud.StructureChange (EntityType, EntityId, ChangedAt)'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @structureEntityIndex;
    EXEC sys.sp_executesql @structureEntityIndex;
END
GO

-- B146 (D-536): позначка «перераховано після подання» - rpt.fn_RecalculatedAfterSubmission (вʼюхи rpt) і картка документа
-- (DocumentStore) шукають запис журналу за (EntityType, Operation, CorrelationId) і ChangedAt > SubmittedAt. Без цього індексу
-- оптимізатор сканує весь гарячий журнал (кластерний ключ ChangedAt, Id; IX_StructureChange_Entity не має Operation і
-- CorrelationId - пошук по аркушу з key lookup на кожен запис), і ціна позначки росте з журналом за 24 місяці, а не зі станами
-- аркушів. З ним - seek на стан. Вирівняний по ps_AuditByMonth і ДЗЕРКАЛЬНИЙ у arc.AuditStructureChange (12-archive-tables.sql,
-- SWITCH - Msg 4913), як IX_StructureChange_Entity вище; сторож AuditStructureChangeEntityIndexTests. ONLINE - лише де він є.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_StructureChange_Recalc'
               AND object_id = OBJECT_ID(N'aud.StructureChange'))
BEGIN
    DECLARE @structureRecalcIndex nvarchar(max) =
        N'CREATE INDEX IX_StructureChange_Recalc '
        + N'ON aud.StructureChange (EntityType, Operation, CorrelationId, ChangedAt)'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @structureRecalcIndex;
    EXEC sys.sp_executesql @structureRecalcIndex;
END
GO

IF OBJECT_ID(N'aud.SecurityEvent', N'U') IS NULL
BEGIN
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
END
GO

-- I02: the events that are asked for by their kind: keys a project gave away (DocumentStore.ReleasedKeysAsync) and moves of documents to
-- another version (EntriesUnderCodesOfToday, EmptiedWindowCells). Filtered: a sign-in writes nothing here. ⛔ Aligned and MIRRORED in
-- arc.AuditSecurityEvent (12-archive-tables.sql), or the SWITCH of the archive fails (Msg 4913). The kinds are literals in the queries too.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_SecurityEvent_Document'
               AND object_id = OBJECT_ID(N'aud.SecurityEvent'))
BEGIN
    DECLARE @securityEventIndex nvarchar(max) =
        N'CREATE INDEX IX_SecurityEvent_Document ON aud.SecurityEvent (EventType, ChangedAt) '
        + N'WHERE EventType IN (N''DocumentDeleted'', N''DocumentKeyChanged'', N''DocumentVersionMigrated'')'
        + CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
               THEN N' WITH (ONLINE = ON)' ELSE N'' END
        + N' ON ps_AuditByMonth(ChangedAt);';
    PRINT @securityEventIndex;
    EXEC sys.sp_executesql @securityEventIndex;
END
GO

IF OBJECT_ID(N'aud.PublicationEvent', N'U') IS NULL
BEGIN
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
END
GO

-- Додавання/видалення РЯДКА таблиці документа (журнал аркуша, вкладка History). Значень комірок тут
-- немає (вони в aud.CellChange під фільтром видимості); лише адреса рядка. Пишеться в ТІЙ САМІЙ транзакції,
-- що й зміна рядка (RowChangeAudit): POST row, DELETE row, нові рядки PATCH і книги Excel; відкат не лишає
-- запису. Action 3 (Restored) зарезервовано: шляху відновлення рядка документа в продукті ще немає.
-- Історія — вперед від розгортання, без заповнення минулого. Дзеркала arc.* немає (архівація відкладена: журнал
-- аркуша читає вікно в 396 діб, а `arc.usp_ArchiveAudit` її не торкається, доки в 04-partition-maintenance.sql
-- немає пари aud.RowChange -> arc.AuditRowChange).
IF OBJECT_ID(N'aud.RowChange', N'U') IS NULL
BEGIN
    CREATE TABLE aud.RowChange
    (
        Id              bigint         IDENTITY(1,1) NOT NULL,
        ChangedAt       datetime2(3)   NOT NULL,   -- партиційний ключ
        DocumentId      bigint         NOT NULL,
        PeriodKey       int            NOT NULL,
        TableInstanceId bigint         NOT NULL,
        TableDefId      int            NOT NULL,   -- межі читання (видима таблиця) без join на партиційні doc.*
        TableRowId      bigint         NOT NULL,
        RowKey          nvarchar(100)  NOT NULL,
        Action          tinyint        NOT NULL,   -- 1 Added | 2 Deleted | 3 Restored (зарезервовано)
        ChangedByUserId int            NOT NULL,   -- НЕ SID (R-A2)
        Origin          nvarchar(32)   NOT NULL,   -- UserEdit | Import | ApproverEdit | ...
        CorrelationId   nvarchar(64)   NULL,
        CONSTRAINT PK_RowChange PRIMARY KEY CLUSTERED (ChangedAt, Id) ON ps_AuditByMonth(ChangedAt),
        CONSTRAINT CK_RowChange_Action CHECK (Action IN (1, 2, 3))
    ) ON ps_AuditByMonth(ChangedAt);
END
GO

-- Журнал аркуша: «документ + період, найновіші першими» (keyset за (ChangedAt, Id)). Вирівняний по
-- ps_AuditByMonth, як решта індексів (перевірка THROW 50031 у 07).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_RowChange_Document'
               AND object_id = OBJECT_ID(N'aud.RowChange'))
BEGIN
    CREATE INDEX IX_RowChange_Document
        ON aud.RowChange (DocumentId, PeriodKey, ChangedAt DESC, Id DESC)
        INCLUDE (TableDefId, ChangedByUserId, Origin)
        ON ps_AuditByMonth(ChangedAt);
END
GO

IF OBJECT_ID(N'aud.ConsistencyIssue', N'U') IS NULL
BEGIN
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
        PeriodKey    int           NULL,
        CONSTRAINT PK_ConsistencyIssue PRIMARY KEY (Id)
    );
END
GO

-- N1-05 (AN-80): період знахідки по рядку документа (`doc.CellValue`, `doc.TableRow`). `doc.TableRow`
-- партиційована за PeriodKey, і читач журналу (`ConsistencyIssueReader.ResolveLocationsAsync`) шукає рядок
-- за `(PeriodKey, Id)` - одна партиція замість усіх. NULL - знахідка без періоду або записана до N1-05:
-- для неї читач має запасний шлях (пошук за самим Id).
--
-- ⚠ Тут, а не в міграції EF: `aud.ConsistencyIssue` поза моделлю EF і створюється цим скриптом, який у
-- `setup-dev-db.ps1` іде ПІСЛЯ міграції - на свіжій базі міграція не мала б що змінювати. Апгрейд наявних
-- баз: ADD nullable без DEFAULT - метадані, наявні рядки лишаються NULL (журнал знахідок не переписується:
-- облікова гілка застосунку має на `aud.*` лише INSERT і SELECT).
IF COL_LENGTH(N'aud.ConsistencyIssue', N'PeriodKey') IS NULL
    ALTER TABLE aud.ConsistencyIssue ADD PeriodKey int NULL;
GO

-- ⚠ Додано 2026-09-04 (Q-071). Таблиця була в §12 схеми з самого початку, але
-- у цей скрипт не потрапила: `Q-049` перелічив `aud.*` на око і пропустив
-- одну з шести. Наслідок мовчазний і рівно того класу, проти якого скрипт
-- писався — сеанс симуляції нема куди записати, а без запису «подивитися
-- очима» стає способом безслідно переглянути чужі дані (D-96).
--
-- НЕ партиціонується, на відміну від решти `aud.*`: сеансів симуляції одиниці
-- на місяць, і `ps_AuditByMonth` тут дав би порожні партиції без користі.
IF OBJECT_ID(N'aud.SimulationSession', N'U') IS NULL
BEGIN
    CREATE TABLE aud.SimulationSession
    (
        Id             bigint       IDENTITY(1,1) NOT NULL,
        ActorUserId    int          NOT NULL,   -- хто симулює
        SubjectUserId  int          NOT NULL,   -- чиїми очима
        Reason         nvarchar(1000) NOT NULL,
        StartedAt      datetime2(3) NOT NULL,
        EndedAt        datetime2(3) NULL,
        CONSTRAINT PK_SimSession PRIMARY KEY (Id),
        -- FK на sec.[User] тут доречні, на відміну від решти aud.*: сеансів
        -- одиниці, а посилання на неіснуючого користувача зробило б журнал
        -- симуляцій непридатним саме тоді, коли він потрібен.
        CONSTRAINT FK_SimSession_Actor   FOREIGN KEY (ActorUserId)   REFERENCES sec.[User] (Id),
        CONSTRAINT FK_SimSession_Subject FOREIGN KEY (SubjectUserId) REFERENCES sec.[User] (Id),
        CONSTRAINT CK_SimSession_NotSelf CHECK (ActorUserId <> SubjectUserId)
    );
END
GO

-- ⛔ ФВ-5.21 / REQ-CLOSURE №4: журнали незмінні НА РІВНІ БД, а не лише тим, що
-- порт `IAuditWriter` уміє тільки писати. AFTER-тригери відхиляють будь-який
-- UPDATE і DELETE (`THROW 50060`) — навіть від db_owner і повз застосунок
-- (щоб їх обійти, треба свідомо DISABLE TRIGGER).
--
-- ЧОМУ ТРИГЕРИ, А НЕ `DENY … ON SCHEMA::aud`: у репозиторії немає жодного
-- `CREATE USER`/`GRANT` — обліковий запис служби створює DBA, тож DENY нема до
-- кого прив'язати, а DENY, накладений вручну, не перевіряється тестом і
-- мовчки зникає на новій базі. Тригер їде разом зі схемою. DBA може додатково
-- накласти `DENY UPDATE, DELETE ON SCHEMA::aud TO <служба>` (02a-db-schema §15).
--
-- ЛЕГАЛЬНІ ШЛЯХИ, яким це не заважає: INSERT (AuditWriter, сід — лише вставка);
-- `aud.ConsistencyIssue` НЕ входить (має `ResolvedAt` — журнал знахідок із
-- життєвим циклом); `aud.SimulationSession` дозволяє єдине оновлення —
-- `EndedAt` з NULL (`SimulationService.EndAsync`), DELETE заборонений.
-- Архівація (`arc.usp_ArchiveYear`) `aud.*` не чіпає (НФ-8.4b); TRUNCATE/SWITCH/
-- SPLIT партицій тригери не запускають — це DDL DBA, а не DML застосунку.
CREATE OR ALTER TRIGGER aud.TR_CellChange_Immutable
ON aud.CellChange
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Журнал aud.CellChange незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

CREATE OR ALTER TRIGGER aud.TR_StructureChange_Immutable
ON aud.StructureChange
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Журнал aud.StructureChange незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

CREATE OR ALTER TRIGGER aud.TR_SecurityEvent_Immutable
ON aud.SecurityEvent
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Журнал aud.SecurityEvent незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

CREATE OR ALTER TRIGGER aud.TR_RowChange_Immutable
ON aud.RowChange
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Журнал aud.RowChange незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

CREATE OR ALTER TRIGGER aud.TR_PublicationEvent_Immutable
ON aud.PublicationEvent
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N'Журнал aud.PublicationEvent незмінний: UPDATE і DELETE заборонені (ФВ-5.21).', 1;
END;
GO

-- Сеанс симуляції: єдина легальна правка — закриття (`EndedAt` NULL → значення).
CREATE OR ALTER TRIGGER aud.TR_SimulationSession_Immutable
ON aud.SimulationSession
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF EXISTS (
        SELECT 1 FROM deleted d
        WHERE NOT EXISTS (SELECT 1 FROM inserted i WHERE i.Id = d.Id)
    )
    BEGIN
        THROW 50060, N'Журнал aud.SimulationSession незмінний: DELETE заборонений (ФВ-5.21, D-25).', 1;
    END

    IF EXISTS (
        SELECT 1
        FROM inserted i
        JOIN deleted d ON d.Id = i.Id
        WHERE d.EndedAt IS NOT NULL
           OR i.ActorUserId   <> d.ActorUserId
           OR i.SubjectUserId <> d.SubjectUserId
           OR i.Reason        <> d.Reason
           OR i.StartedAt     <> d.StartedAt
    )
    BEGIN
        THROW 50060, N'Журнал aud.SimulationSession незмінний: дозволено лише закриття (EndedAt з NULL) (ФВ-5.21).', 1;
    END
END;
GO

-- ⛔ PSS-24: слід входів. Незмінний слід — `aud.SecurityEvent` (LoginSucceeded / LoginFailed / AccountLocked; тригер
-- `TR_SecurityEvent_Immutable` вище, живе не менше 120 місяців). Оперативна таблиця `sec.LoginAttempt` (схема `sec`, не `aud`,
-- створена міграцією EF, тому жодних `aud.*`-тригерів на неї не було) чиститься за налаштовуваним строком (за замовчуванням
-- 400 днів; `Retention.TechnicalLogDays` у sys_ecr.SystemSetting, `LoginAttemptRetention`), тож DELETE їй потрібен,
-- а UPDATE — ніколи: жоден код застосунку рядків спроб не переписує. Тригер забороняє UPDATE (THROW 50060 — той самий код,
-- що в `aud.*`), щоб скомпрометований обліковий запис служби не міг «виправити» ім'я чи адресу у вже записаній спробі.
-- DELETE свідомо дозволений: його робить прибирання за строком, а доказ під загрозою — копія в `aud.SecurityEvent`, яку
-- видалити не можна. Апгрейд наявних баз: `CREATE OR ALTER` — ідемпотентний, наявні рядки не чіпаються (DDL не запускає
-- тригер). Динамічний SQL — бо `CREATE TRIGGER` має бути першим оператором пакета, а за відсутності таблиці (скрипт ішов
-- би раніше міграції EF) пропуск мовчки лишив би дірку, яку ловить `LoginAttemptRetentionTests` (тригер створений і ввімкнений).
IF OBJECT_ID(N'sec.LoginAttempt', N'U') IS NOT NULL
BEGIN
    EXEC(N'
CREATE OR ALTER TRIGGER sec.TR_LoginAttempt_NoUpdate
ON sec.LoginAttempt
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50060, N''Спроби входу sec.LoginAttempt не переписуються: UPDATE заборонений (PSS-24); їх лише прибирають за строком.'', 1;
END;');
END
GO
