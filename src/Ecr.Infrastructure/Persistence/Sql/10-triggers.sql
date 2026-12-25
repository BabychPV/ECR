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

-- src/Ecr.Infrastructure/Persistence/Sql/10-triggers.sql
--
-- Тригери незмінності опублікованої структури (ФВ-7.1).
--
-- ⚠ ЧОМУ ЦЕ ОКРЕМИЙ СКРИПТ
-- `HasTrigger()` у конфігурації EF **не створює тригера**. Він лише каже EF
-- Core не користуватися `OUTPUT`-клаузою на цій таблиці — інакше `SaveChanges`
-- падає в рантаймі (ТЗ §13.5 п.1). Сам тригер має створити хтось інший, і
-- досі це не робив ніхто: `migrationBuilder` тригерів не вміє, а серед
-- скриптів такого не було (`Q-045`).
--
-- Наслідок відсутності тихий і дорогий: структурна зміна колонки в
-- ОПУБЛІКОВАНІЙ версії проходить без жодної помилки, і посилання у виразах
-- та історичні дані мовчки починають означати інше.
--
-- Витягнуто з `02a-db-schema.md` §15 і розширено D5 (2026-09-30), див. нижче.
--
-- `CREATE OR ALTER` робить скрипт ідемпотентним за побудовою.
-- ПОРЯДОК ЗАПУСКУ: після міграцій EF (тригери потребують таблиць).
--
-- ⛔ D5 (аудит безпеки): ЗАМОРОЖЕНА версія — це `Status IN (1, 2)`, тобто
-- Published І Deprecated (`TemplateVersion.IsStructurallyFrozen`); виведена з
-- обігу версія так само незмінна, проєкти на ній працюють далі. Раніше тригери
-- бачили лише `Status = 1` і мовчали про решту:
--   * Deprecated — структурний UPDATE проходив;
--   * INSERT — у чужу опубліковану версію можна було докласти колонку, рядок
--     чи формулу повз публікаційні перевірки (C5 закрив це лише в застосунку);
--   * DELETE колонки й рядка — тригер стояв лише на UPDATE (формула мала й
--     DELETE);
--   * перенесення `TableDefId` — версія бралася за НОВОЮ таблицею, тож рядок,
--     винесений ІЗ замороженої таблиці в чернетку, виглядав правкою чернетки;
--     формула ж дивилася лише на СТАРУ таблицю, тож внесення чернеткової
--     формули В заморожену проходило. Тепер перевіряються обидві.
--
-- Дозволено, як і раніше: усе в Draft (вставка, правка, видалення, перенесення
-- між чернетками); презентаційні поля колонки/рядка (підпис, порядок, формат,
-- прихованість, стиль) у будь-якому стані — `PatchPresentationHandler`.
-- Легальні переходи стану (`Draft → Published → Deprecated`) міняють лише
-- `cfg.TemplateVersion` і дочірніх таблиць не зачіпають.
--
-- Помилки — `THROW` зі стабільним номером; текст несе ключ каталогу
-- `[ECR-TMPL-0409 structurallyFrozen]` (той самий, що дає застосунок):
--   50001 колонка: структурний UPDATE     50004 INSERT у заморожену версію
--   50002 рядок:   структурний UPDATE     50005 DELETE колонки/рядка
--   50003 формула: UPDATE/DELETE
-- The handlers refuse earlier (`EnsureDraftUnderLockAsync`). A path that would not gets the same answer 409:
-- `FrozenStructureRefusal` in the infrastructure knows these numbers, so a new number goes there too.
--
-- ⚠ Тригер працює над УСІМ набором `inserted`/`deleted`, а не над першим
-- рядком: один рядок замороженої версії в багаторядковій команді валить її
-- цілком. Рядок вважається новим, коли його Id немає в `deleted`, і видаленим,
-- коли немає в `inserted` (Id — IDENTITY, тож UPDATE його не міняє).

CREATE OR ALTER TRIGGER cfg.TR_ColumnDef_Immutable
ON cfg.ColumnDef
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- ✎ W15z (замір на копії живої бази 23.11): UPDATE 300 колонок ОДНІЄЮ командою йшов 173 с (без тригера — 0,3 с):
    -- перевірки нижче з'єднують inserted × deleted, а псевдотаблиці не мають індексів і читаються з версійного сховища,
    -- тож вартість росла квадратично. Через це клон версії писав перев'язки по рядку, а збирач Land — порціями по 200.
    -- (1) Швидкий вихід: усі перевірки вимагають замороженої версії (Status IN (1, 2)) таблиці рядка, старої чи нової;
    --     немає такої серед таблиць inserted ∪ deleted — немає чого перевіряти (чернетки: клон, збирач). Один прохід.
    IF NOT EXISTS (
        SELECT 1
        FROM (SELECT TableDefId FROM inserted UNION SELECT TableDefId FROM deleted) x
        JOIN cfg.TableDef t ON t.Id = x.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
    )
        RETURN;

    -- (2) Інакше — ті самі перевірки над копіями з кластерним індексом за Id (лінійно-логарифмічно, а не квадратично).
    SELECT * INTO #TRCD_i FROM inserted;
    SELECT * INTO #TRCD_d FROM deleted;
    CREATE UNIQUE CLUSTERED INDEX UX_TRCD_i ON #TRCD_i (Id);
    CREATE UNIQUE CLUSTERED INDEX UX_TRCD_d ON #TRCD_d (Id);
    -- INSERT: нова колонка в замороженій версії.
    IF EXISTS (
        SELECT 1
        FROM #TRCD_i i
        JOIN cfg.TableDef t ON t.Id = i.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)   -- Published, Deprecated
          AND NOT EXISTS (SELECT 1 FROM #TRCD_d d WHERE d.Id = i.Id)
    )
    BEGIN
        THROW 50004, N'Додати колонку в опубліковану або виведену з обігу версію заборонено [ECR-TMPL-0409 structurallyFrozen]. Використайте CloneFrom (ФВ-7.1).', 1;
    END

    -- DELETE: колонку замороженої версії видаляти не можна (лише м'яке
    -- видалення в Draft; застосунок жорстко не видаляє нічого).
    IF EXISTS (
        SELECT 1
        FROM #TRCD_d d
        JOIN cfg.TableDef t ON t.Id = d.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
          AND NOT EXISTS (SELECT 1 FROM #TRCD_i i WHERE i.Id = d.Id)
    )
    BEGIN
        THROW 50005, N'Видалити колонку опублікованої або виведеної з обігу версії заборонено [ECR-TMPL-0409 structurallyFrozen]. Використайте CloneFrom (ФВ-7.1).', 1;
    END

    -- UPDATE: структурні поля; таблиця береться і СТАРА, і НОВА (перенесення).
    IF EXISTS (
        SELECT 1
        FROM #TRCD_i i
        JOIN #TRCD_d d ON d.Id = i.Id
        JOIN cfg.TableDef t ON t.Id IN (d.TableDefId, i.TableDefId)
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)   -- Published, Deprecated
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
            -- The month a column's number belongs to. CAST for the same reason as above (MonthNumber is tinyint).
            OR i.IsMonthColumn          <> d.IsMonthColumn
            OR ISNULL(CAST(i.MonthNumber AS int),-1) <> ISNULL(CAST(d.MonthNumber AS int),-1)
            OR i.IsDeleted              <> d.IsDeleted
            OR i.TableDefId             <> d.TableDefId)
    )
    BEGIN
        THROW 50001, N'Структурна зміна колонки в опублікованій або виведеній з обігу версії заборонена [ECR-TMPL-0409 structurallyFrozen]. Використайте CloneFrom (ФВ-7.1).', 1;
    END
END;
GO

CREATE OR ALTER TRIGGER cfg.TR_RowDef_Immutable
ON cfg.RowDef
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- ✎ W15z (замір на копії живої бази 23.11): UPDATE 300 колонок ОДНІЄЮ командою йшов 173 с (без тригера — 0,3 с):
    -- перевірки нижче з'єднують inserted × deleted, а псевдотаблиці не мають індексів і читаються з версійного сховища,
    -- тож вартість росла квадратично. Через це клон версії писав перев'язки по рядку, а збирач Land — порціями по 200.
    -- (1) Швидкий вихід: усі перевірки вимагають замороженої версії (Status IN (1, 2)) таблиці рядка, старої чи нової;
    --     немає такої серед таблиць inserted ∪ deleted — немає чого перевіряти (чернетки: клон, збирач). Один прохід.
    IF NOT EXISTS (
        SELECT 1
        FROM (SELECT TableDefId FROM inserted UNION SELECT TableDefId FROM deleted) x
        JOIN cfg.TableDef t ON t.Id = x.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
    )
        RETURN;

    -- (2) Інакше — ті самі перевірки над копіями з кластерним індексом за Id (лінійно-логарифмічно, а не квадратично).
    SELECT * INTO #TRRD_i FROM inserted;
    SELECT * INTO #TRRD_d FROM deleted;
    CREATE UNIQUE CLUSTERED INDEX UX_TRRD_i ON #TRRD_i (Id);
    CREATE UNIQUE CLUSTERED INDEX UX_TRRD_d ON #TRRD_d (Id);
    -- INSERT: новий рядок у замороженій версії.
    IF EXISTS (
        SELECT 1
        FROM #TRRD_i i
        JOIN cfg.TableDef t ON t.Id = i.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
          AND NOT EXISTS (SELECT 1 FROM #TRRD_d d WHERE d.Id = i.Id)
    )
    BEGIN
        THROW 50004, N'Додати рядок в опубліковану або виведену з обігу версію заборонено [ECR-TMPL-0409 structurallyFrozen] (ФВ-7.1).', 1;
    END

    -- DELETE: рядок замороженої версії видаляти не можна.
    IF EXISTS (
        SELECT 1
        FROM #TRRD_d d
        JOIN cfg.TableDef t ON t.Id = d.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
          AND NOT EXISTS (SELECT 1 FROM #TRRD_i i WHERE i.Id = d.Id)
    )
    BEGIN
        THROW 50005, N'Видалити рядок опублікованої або виведеної з обігу версії заборонено [ECR-TMPL-0409 structurallyFrozen] (ФВ-7.1).', 1;
    END

    -- UPDATE: структурні поля; таблиця береться і СТАРА, і НОВА (перенесення).
    IF EXISTS (
        SELECT 1
        FROM #TRRD_i i
        JOIN #TRRD_d d ON d.Id = i.Id
        JOIN cfg.TableDef t ON t.Id IN (d.TableDefId, i.TableDefId)
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
          AND (ISNULL(i.RowKey,N'') <> ISNULL(d.RowKey,N'')
            OR i.RowKind            <> d.RowKind
            OR i.TableDefId         <> d.TableDefId
            OR i.IsDeleted          <> d.IsDeleted
            -- The month decides what an approval protects: it is recorded once (RowMonthFill), never changed.
            OR (d.MonthNumber IS NOT NULL AND ISNULL(i.MonthNumber, 0) <> d.MonthNumber)
            OR ISNULL(i.ParentRowDefId,-1) <> ISNULL(d.ParentRowDefId,-1))
    )
    BEGIN
        THROW 50002, N'Структурна зміна рядка в опублікованій або виведеній з обігу версії заборонена [ECR-TMPL-0409 structurallyFrozen] (ФВ-7.1).', 1;
    END
END;
GO

CREATE OR ALTER TRIGGER cfg.TR_FormulaDef_Immutable
ON cfg.FormulaDef
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- ✎ W15z (замір на копії живої бази 23.11): UPDATE 300 колонок ОДНІЄЮ командою йшов 173 с (без тригера — 0,3 с):
    -- перевірки нижче з'єднують inserted × deleted, а псевдотаблиці не мають індексів і читаються з версійного сховища,
    -- тож вартість росла квадратично. Через це клон версії писав перев'язки по рядку, а збирач Land — порціями по 200.
    -- (1) Швидкий вихід: усі перевірки вимагають замороженої версії (Status IN (1, 2)) таблиці рядка, старої чи нової;
    --     немає такої серед таблиць inserted ∪ deleted — немає чого перевіряти (чернетки: клон, збирач). Один прохід.
    IF NOT EXISTS (
        SELECT 1
        FROM (SELECT TableDefId FROM inserted UNION SELECT TableDefId FROM deleted) x
        JOIN cfg.TableDef t ON t.Id = x.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
    )
        RETURN;

    -- (2) Інакше — ті самі перевірки над копіями з кластерним індексом за Id (лінійно-логарифмічно, а не квадратично).
    SELECT * INTO #TRFD_i FROM inserted;
    SELECT * INTO #TRFD_d FROM deleted;
    CREATE UNIQUE CLUSTERED INDEX UX_TRFD_i ON #TRFD_i (Id);
    CREATE UNIQUE CLUSTERED INDEX UX_TRFD_d ON #TRFD_d (Id);
    -- INSERT: нова формула в замороженій версії (повз публікаційні перевірки
    -- й граф залежностей — `cfg.FormulaDependency` про неї не знав би).
    IF EXISTS (
        SELECT 1
        FROM #TRFD_i i
        JOIN cfg.TableDef t ON t.Id = i.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
          AND NOT EXISTS (SELECT 1 FROM #TRFD_d d WHERE d.Id = i.Id)
    )
    BEGIN
        THROW 50004, N'Додати формулу в опубліковану або виведену з обігу версію заборонено [ECR-TMPL-0409 structurallyFrozen] (ФВ-7.1).', 1;
    END

    -- DELETE: формулу замороженої версії видаляти не можна (лише м'яке видалення в Draft).
    IF EXISTS (
        SELECT 1
        FROM #TRFD_d d
        JOIN cfg.TableDef t ON t.Id = d.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
          AND NOT EXISTS (SELECT 1 FROM #TRFD_i i WHERE i.Id = d.Id)
    )
    BEGIN
        THROW 50003, N'Зміна або видалення формули в опублікованій або виведеній з обігу версії заборонені [ECR-TMPL-0409 structurallyFrozen] (ФВ-7.1).', 1;
    END

    -- UPDATE: будь-яке СТРУКТУРНЕ поле формули замороженої версії. Таблиця береться і СТАРА (`deleted` — правка й
    -- перенесення ІЗ замороженої), і НОВА (`inserted` — перенесення чернеткової формули У заморожену).
    -- ✎ D-461: `AllowManualOverride` («Дозволити ручне значення») — налаштування, а не структура: UPDATE, що міняє
    -- лише його, проходить і в Published/Deprecated (рішення людини 30.10, без нової версії). Тому перелік полів
    -- явний — усе, крім цього прапорця. Вираз порівнюється БІНАРНО: зміна лише регістру — теж зміна.
    IF EXISTS (
        SELECT 1
        FROM #TRFD_i i
        JOIN #TRFD_d d ON d.Id = i.Id
        JOIN cfg.TableDef t ON t.Id IN (d.TableDefId, i.TableDefId)
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
        WHERE v.Status IN (1, 2)
          AND (i.TableDefId               <> d.TableDefId
            OR i.Scope                    <> d.Scope
            OR ISNULL(i.ColumnDefId, -1)  <> ISNULL(d.ColumnDefId, -1)
            OR ISNULL(i.RowDefId, -1)     <> ISNULL(d.RowDefId, -1)
            OR i.Dialect                  <> d.Dialect
            OR i.Expression COLLATE Latin1_General_BIN2 <> d.Expression COLLATE Latin1_General_BIN2
            OR i.EvaluationOrder          <> d.EvaluationOrder
            OR i.IsCrossSheet             <> d.IsCrossSheet
            OR i.IsSnapshot               <> d.IsSnapshot
            OR i.IsDeleted                <> d.IsDeleted)
    )
    BEGIN
        THROW 50003, N'Зміна або видалення формули в опублікованій або виведеній з обігу версії заборонені [ECR-TMPL-0409 structurallyFrozen] (ФВ-7.1).', 1;
    END
END;
GO

-- ФВ-2.6/2.7: правила умовного форматування належать структурі версії —
-- у Published/Deprecated (Status 1, 2) незмінні, як формули (50003/50004).
CREATE OR ALTER TRIGGER cfg.TR_ConditionalFormatRule_Immutable
ON cfg.ConditionalFormatRule
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF EXISTS (
        SELECT 1
        FROM inserted i
        JOIN cfg.TemplateVersion v ON v.Id = i.TemplateVersionId
        WHERE v.Status IN (1, 2)
          AND NOT EXISTS (SELECT 1 FROM deleted d WHERE d.Id = i.Id)
    )
    BEGIN
        THROW 50004, N'Додати правило умовного форматування в опубліковану або виведену з обігу версію заборонено [ECR-TMPL-0409 structurallyFrozen] (ФВ-2.7).', 1;
    END

    IF EXISTS (
        SELECT 1
        FROM deleted d
        JOIN cfg.TemplateVersion v ON v.Id = d.TemplateVersionId
        WHERE v.Status IN (1, 2)
    )
    BEGIN
        THROW 50003, N'Зміна або видалення правила умовного форматування в опублікованій або виведеній з обігу версії заборонені [ECR-TMPL-0409 structurallyFrozen] (ФВ-2.7).', 1;
    END
END;
GO

-- fx-published-template-structure-trigger: the tables and sheets of a frozen version and what its formulas read. Documents of the version
-- are calculated by them, and several readers keep them per version, so a change by hand silently gave other numbers.
--   50006 table: SheetDefId, Code, IsDeleted     50007 sheet: TemplateVersionId, Code, IsDeleted
--   50008 a dependency of a formula (cfg.FormulaDependency)
-- Free in every state: names, order, style, visibility, MaxDynamicRows.
--
-- Each trigger first writes down which parents of the statement belong to a frozen version, by key from the rows of the statement. Joined
-- with the structure directly, `inserted` was scanned once per formula (or version) of the whole database: 11 million pages for 2000 edges
-- of a draft, inside the publication's transaction. FORCE ORDER and LOOP JOIN keep it so whatever the statistics say.

CREATE OR ALTER TRIGGER cfg.TR_TableDef_Immutable
ON cfg.TableDef
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;

    -- Nothing to check when no row belongs (or belonged) to a frozen version.
    SELECT x.SheetDefId
      INTO #TRTD_frozen
      FROM (SELECT SheetDefId FROM inserted UNION SELECT SheetDefId FROM deleted) x
      JOIN cfg.SheetDef s ON s.Id = x.SheetDefId
      JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
     WHERE v.Status IN (1, 2)
    OPTION (FORCE ORDER, LOOP JOIN);

    IF NOT EXISTS (SELECT 1 FROM #TRTD_frozen)
        RETURN;

    SELECT * INTO #TRTD_i FROM inserted;
    SELECT * INTO #TRTD_d FROM deleted;
    CREATE UNIQUE CLUSTERED INDEX UX_TRTD_i ON #TRTD_i (Id);
    CREATE UNIQUE CLUSTERED INDEX UX_TRTD_d ON #TRTD_d (Id);

    -- The parent counts both as it was and as it becomes: a move out of a frozen version and into one.
    IF EXISTS (
        SELECT 1
        FROM #TRTD_i i
        JOIN #TRTD_d d ON d.Id = i.Id
        JOIN #TRTD_frozen z ON z.SheetDefId IN (d.SheetDefId, i.SheetDefId)
        WHERE (i.SheetDefId <> d.SheetDefId OR i.Code <> d.Code OR i.IsDeleted <> d.IsDeleted)
    )
    BEGIN
        THROW 50006, N'A table of a published or withdrawn template version cannot be moved, renamed (Code) or removed [ECR-TMPL-0409 structurallyFrozen]. Create a draft from this version (CloneFrom), change the draft and publish it.', 1;
    END
END;
GO

CREATE OR ALTER TRIGGER cfg.TR_SheetDef_Immutable
ON cfg.SheetDef
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;

    -- Nothing to check when no row belongs (or belonged) to a frozen version.
    SELECT x.TemplateVersionId
      INTO #TRSD_frozen
      FROM (SELECT TemplateVersionId FROM inserted UNION SELECT TemplateVersionId FROM deleted) x
      JOIN cfg.TemplateVersion v ON v.Id = x.TemplateVersionId
     WHERE v.Status IN (1, 2)
    OPTION (FORCE ORDER, LOOP JOIN);

    IF NOT EXISTS (SELECT 1 FROM #TRSD_frozen)
        RETURN;

    SELECT * INTO #TRSD_i FROM inserted;
    SELECT * INTO #TRSD_d FROM deleted;
    CREATE UNIQUE CLUSTERED INDEX UX_TRSD_i ON #TRSD_i (Id);
    CREATE UNIQUE CLUSTERED INDEX UX_TRSD_d ON #TRSD_d (Id);

    -- The parent counts both as it was and as it becomes: a move out of a frozen version and into one.
    IF EXISTS (
        SELECT 1
        FROM #TRSD_i i
        JOIN #TRSD_d d ON d.Id = i.Id
        JOIN #TRSD_frozen z ON z.TemplateVersionId IN (d.TemplateVersionId, i.TemplateVersionId)
        WHERE (i.TemplateVersionId <> d.TemplateVersionId OR i.Code <> d.Code OR i.IsDeleted <> d.IsDeleted)
    )
    BEGIN
        THROW 50007, N'A sheet of a published or withdrawn template version cannot be moved, renamed (Code) or removed [ECR-TMPL-0409 structurallyFrozen]. Create a draft from this version (CloneFrom), change the draft and publish it.', 1;
    END
END;
GO

-- Only the edges of template formulas (SourceKind = 0): the edges of methodologies follow the state of their own version.
-- The publication writes them while the version is still a draft. The start-up repair (SourceReadEdgesBackfill) goes on: it describes a
-- DOCVALUE edge that has no description yet, and adds further described edges to a source template which the formula reads already.
CREATE OR ALTER TRIGGER cfg.TR_FormulaDependency_Immutable
ON cfg.FormulaDependency
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    SELECT x.FormulaDefId
      INTO #TRFX_frozen
      FROM (SELECT FormulaDefId FROM inserted UNION SELECT FormulaDefId FROM deleted) x
      JOIN cfg.FormulaDef f ON f.Id = x.FormulaDefId
      JOIN cfg.TableDef t ON t.Id = f.TableDefId
      JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
      JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
     WHERE v.Status IN (1, 2)
    OPTION (FORCE ORDER, LOOP JOIN);

    IF NOT EXISTS (SELECT 1 FROM #TRFX_frozen)
        RETURN;

    SELECT * INTO #TRFX_i FROM inserted;
    SELECT * INTO #TRFX_d FROM deleted;
    CREATE UNIQUE CLUSTERED INDEX UX_TRFX_i ON #TRFX_i (Id);
    CREATE UNIQUE CLUSTERED INDEX UX_TRFX_d ON #TRFX_d (Id);

    IF EXISTS (
        SELECT 1
        FROM (
            -- Removed.
            SELECT d.FormulaDefId FROM #TRFX_d d WHERE NOT EXISTS (SELECT 1 FROM #TRFX_i i WHERE i.Id = d.Id)
            UNION ALL
            -- Added, except by the repair.
            SELECT i.FormulaDefId FROM #TRFX_i i
             WHERE NOT EXISTS (SELECT 1 FROM #TRFX_d d WHERE d.Id = i.Id)
               AND NOT (i.DependsOnKind = 6 AND i.SourceTableKind IS NOT NULL
                        AND EXISTS (SELECT 1 FROM cfg.FormulaDependency e
                                     WHERE e.FormulaDefId = i.FormulaDefId AND e.DependsOnKind = 6 AND e.SourceTemplateId = i.SourceTemplateId
                                       AND NOT EXISTS (SELECT 1 FROM #TRFX_i n WHERE n.Id = e.Id)))
            UNION ALL
            -- Changed (the formula as it was and as it becomes); a missing description may be filled in once.
            SELECT f.FormulaDefId
              FROM #TRFX_i i
              JOIN #TRFX_d d ON d.Id = i.Id
             CROSS APPLY (VALUES (i.FormulaDefId), (d.FormulaDefId)) AS f (FormulaDefId)
             WHERE EXISTS (SELECT i.SourceKind, i.FormulaDefId, i.BindingId, i.MethodologyVersionId, i.DependsOnKind, i.SourceTemplateId,
                                  i.TableDefId, i.RowKey, i.ColumnDefId, i.FilterJson, i.PeriodOffset, i.SortOrder
                           EXCEPT
                           SELECT d.SourceKind, d.FormulaDefId, d.BindingId, d.MethodologyVersionId, d.DependsOnKind, d.SourceTemplateId,
                                  d.TableDefId, d.RowKey, d.ColumnDefId, d.FilterJson, d.PeriodOffset, d.SortOrder)
                OR (d.SourceTableKind IS NOT NULL
                    AND EXISTS (SELECT i.SourceTableKind, i.SourceTableDefId, i.SourceRegistryDefId, i.SourceRegistryField
                                EXCEPT
                                SELECT d.SourceTableKind, d.SourceTableDefId, d.SourceRegistryDefId, d.SourceRegistryField))
        ) x
        JOIN #TRFX_frozen z ON z.FormulaDefId = x.FormulaDefId
    )
    BEGIN
        THROW 50008, N'What a formula of a published or withdrawn template version reads (cfg.FormulaDependency) cannot be changed [ECR-TMPL-0409 structurallyFrozen]. Create a draft from this version (CloneFrom), change the draft and publish it.', 1;
    END
END;
GO
