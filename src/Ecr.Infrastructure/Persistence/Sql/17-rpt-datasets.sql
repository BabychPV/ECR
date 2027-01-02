-- =============================================================================
-- 17-rpt-datasets.sql — звітні набори: вʼюхи rpt.ds_<Код> з мапінгом таблиць шаблону
-- =============================================================================
-- План: docs/design/report-datasets/PLAN.md. Набір — стабільний контракт для зовнішнього звіту (SSRS), зібраний із
-- таблиць шаблону, структура яких змінюється між версіями: стара таблиця до місяця X, нова — з місяця X.
--
-- Набір — ВʼЮХА, рядків не зберігає: UNION ALL гілок, по одній на джерело. Гілка читає СТАБІЛЬНУ вʼюху таблиці
-- (rpt.v_<Шаблон>_<Аркуш>_<Таблиця> або її «місяць — рядок» …_m, обидві з 05-rpt-views.sql) у своїй межі періодів і
-- віддає колонки набору з явним типом. Архів, статуси, копії аркушів і маршрутизація місяців — уже в стабільних вʼюхах;
-- цей шар нічого не пише ні в doc.*, ні в arc.*.
--
-- Порядок: ПІСЛЯ 05-rpt-views.sql (стабільні вʼюхи й схема rpt) і після міграцій EF (таблиці cfg.ReportDataset*).
-- Скрипт ідемпотентний (CREATE OR ALTER).
--
-- ⚠ SET-опції — явно й першими (як у 05-rpt-views.sql): sqlcmd має QUOTED_IDENTIFIER OFF, а опція запамʼятовується в
-- момент створення процедури. Тут вона потрібна двічі: таблиці наборів мають фільтровані індекси, а списки збираються
-- через FOR XML … .value() (нижня межа — SQL Server 2016, агрегату рядків там немає).
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
--
-- Права: DDL робить процедура від імені власника (EXECUTE AS OWNER, D-66: застосунок DDL не виконує). Службі потрібен
-- лише EXECUTE на процедури нижче (перелік ServiceAccountGrants). SSRS читає rpt.ds_* роллю rpt_reader — вона вже
-- має SELECT на схему rpt.
--
-- Номери помилок цього файла: 50431 (невідомий набір чи редакція), 50432 (опис набору не збирається у вʼюху),
-- 50433 (опублікована редакція незмінна), 50434 (хибний параметр), 50438 (the revision was changed after it was read).
-- =============================================================================

-- -----------------------------------------------------------------------------
-- Імʼя стабільної вʼюхи джерела за кодами.
-- -----------------------------------------------------------------------------
-- ⚠ Повторює правило імен генератора стабільних вʼюх (05-rpt-views.sql, rpt.usp_GenerateStableViews і
-- rpt.usp_GenerateMonthView): недозволені символи → «_»; довше 128 → перші 115 + «_» + 12 знаків SHA2_256. Сам генератор
-- не чіпаємо (його текст входить у відбиток і в еталон вʼюх _vN), тому правило тут — копія; розбіжність ловить тест
-- ReportDatasetSourceViewNameTests, що звіряє функцію з іменами РЕАЛЬНО згенерованих вʼюх.
CREATE OR ALTER FUNCTION rpt.fn_DatasetSourceView (
    @TemplateCode nvarchar(100),
    @SheetCode nvarchar(100),
    @TableCode nvarchar(100),
    @Shape tinyint)
RETURNS sysname
AS
BEGIN
    DECLARE @raw nvarchar(400) = CONCAT(N'v_', @TemplateCode, N'_', @SheetCode, N'_', @TableCode);
    DECLARE @pos int = PATINDEX(N'%[^A-Za-z0-9_]%', @raw COLLATE Latin1_General_BIN2);
    WHILE @pos > 0
    BEGIN
        SET @raw = STUFF(@raw, @pos, 1, N'_');
        SET @pos = PATINDEX(N'%[^A-Za-z0-9_]%', @raw COLLATE Latin1_General_BIN2);
    END
    IF LEN(@raw) > 128
        SET @raw = LEFT(@raw, 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', @raw), 2), 12);
    -- 4: the second view of "a month is a row", with every month column (rpt.usp_GenerateMonthView, @Full = 1); not a shape of a source.
    IF @Shape IN (1, 4)
    BEGIN
        DECLARE @suffix nvarchar(3) = CASE WHEN @Shape = 4 THEN N'_mm' ELSE N'_m' END;
        SET @raw = CASE WHEN LEN(@raw + @suffix) > 128
                        THEN LEFT(@raw + @suffix, 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', @raw + @suffix), 2), 12)
                        ELSE @raw + @suffix END;
    END
    -- Форма 2 — «факт за дозволом»: rpt.<вʼюха>_p (rpt.usp_GeneratePermitFactView), те саме правило довжини.
    IF @Shape = 2
        SET @raw = CASE WHEN LEN(@raw) + 2 > 128
                        THEN LEFT(@raw + N'_p', 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', @raw + N'_p'), 2), 12)
                        ELSE @raw + N'_p' END;
    RETURN CAST(@raw AS sysname);
END;
GO

-- -----------------------------------------------------------------------------
-- Імена допоміжних вʼюх (реєстри, типи дозволів, шапка документа) і вʼюха приєднання за його описом.
-- -----------------------------------------------------------------------------
-- rpt.fn_SafeViewName: недозволені символи → «_»; довше 128 → перші 115 + «_» + 12 знаків SHA2_256.
CREATE OR ALTER FUNCTION rpt.fn_SafeViewName (@Raw nvarchar(400))
RETURNS sysname
AS
BEGIN
    DECLARE @pos int = PATINDEX(N'%[^A-Za-z0-9_]%', @Raw COLLATE Latin1_General_BIN2);
    WHILE @pos > 0
    BEGIN
        SET @Raw = STUFF(@Raw, @pos, 1, N'_');
        SET @pos = PATINDEX(N'%[^A-Za-z0-9_]%', @Raw COLLATE Latin1_General_BIN2);
    END
    IF LEN(@Raw) > 128
        SET @Raw = LEFT(@Raw, 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', @Raw), 2), 12);
    RETURN CAST(@Raw AS sysname);
END;
GO

-- integ-calc-pi-3: вʼюха потоку розрахунку для джерела «зовнішній розрахунок» (форма 3): rpt.cs_<Код потоку>. Вʼюху
-- будує генератор потоків (rpt.usp_GenerateCalcSubjectViews, integ-calc-pi-2) строго за calc.CalcSubjectViewColumn +
-- службові _PeriodKey, _PeriodStatus, _PermitId і ProjectId (NULL); тут — лише імʼя, тим самим правилом fn_SafeViewName.
-- NULL — коду немає.
CREATE OR ALTER FUNCTION rpt.fn_DatasetCalcSubjectView (@Code nvarchar(100))
RETURNS sysname
AS
BEGIN
    RETURN CASE WHEN NULLIF(@Code, N'') IS NULL THEN NULL ELSE rpt.fn_SafeViewName(N'cs_' + @Code) END;
END;
GO

-- Вʼюха, яку читає приєднання джерела набору (PLAN.md, розд. 14). @Kind — cfg.ReportDatasetSource.JoinsJson[].kind:
--   0 шапка дозволу  rpt.pt_<ТипДозволу>            (@Code — код типу дозволу)
--   1 таблиця дозволу rpt.pt_<ТипДозволу>_<Таблиця> (@Code — код типу, @Table — код таблиці типу)
--   2 реєстр          rpt.reg_<Реєстр>              (@Code — код реєстру)
--   255 шапка документа rpt.hdr_<Шаблон>            (@Code — код шаблону; вбудоване приєднання «header»)
-- NULL — вид невідомий або коду немає. ⚠ Одне правило імен із генераторами цих вʼюх нижче (usp_GenerateRegistryViews,
-- usp_GenerateHeaderViews): вони теж кличуть fn_SafeViewName з тими самими префіксами.
CREATE OR ALTER FUNCTION rpt.fn_DatasetJoinView (@Kind tinyint, @Code nvarchar(100), @Table nvarchar(100))
RETURNS sysname
AS
BEGIN
    RETURN CASE WHEN NULLIF(@Code, N'') IS NULL THEN NULL
                WHEN @Kind = 0 THEN rpt.fn_SafeViewName(N'pt_' + @Code)
                WHEN @Kind = 1 AND NULLIF(@Table, N'') IS NOT NULL THEN rpt.fn_SafeViewName(CONCAT(N'pt_', @Code, N'_', @Table))
                WHEN @Kind = 2 THEN rpt.fn_SafeViewName(N'reg_' + @Code)
                WHEN @Kind = 255 THEN rpt.fn_SafeViewName(N'hdr_' + @Code) END;
END;
GO

-- F448: the registry a source of the gas composition starts from, by the role of its level (DatasetGasLevel: 0 flow, 1 variant, 2 component). Its view,
-- rpt.reg_<Registry>, takes the rows from the tables of the composition. NULL - the composition is not set up, or the level is not one of these.
CREATE OR ALTER FUNCTION rpt.fn_GasLevelRegistry (@Base nvarchar(max))
RETURNS nvarchar(100)
AS
BEGIN
    RETURN (SELECT MIN(d.Code) FROM cfg.RegistryDef AS d
             WHERE ISJSON(@Base) = 1
               AND d.SystemRole = CASE JSON_VALUE(@Base, N'$.gasLevel') WHEN N'0' THEN N'gas.stream' WHEN N'1' THEN N'gas.case' WHEN N'2' THEN N'gas.composition' END);
END;
GO

-- F399: whether another PUBLISHED permit type or table gives the name of the view of this type or, when a table is given, of that table alone. Codes that differ
-- only in signs a view name cannot have share one name, and the view may then be the other's. A draft has no view, so it takes no name.
CREATE OR ALTER FUNCTION rpt.fn_PermitViewShared (@Type nvarchar(100), @Table nvarchar(100))
RETURNS bit
AS
BEGIN
    DECLARE @own sysname = CASE WHEN @Table IS NULL THEN rpt.fn_DatasetJoinView(0, @Type, NULL) ELSE rpt.fn_DatasetJoinView(1, @Type, @Table) END;
    RETURN CASE WHEN EXISTS (
        SELECT 1
          FROM (SELECT t.Code AS T, N'' AS Tab, rpt.fn_DatasetJoinView(0, t.Code, NULL) AS V FROM cfg.PermitTypeDef AS t WHERE t.Status = 1
                UNION ALL
                SELECT t.Code, x.Code, rpt.fn_DatasetJoinView(1, t.Code, x.Code)
                  FROM cfg.PermitTypeTable AS x JOIN cfg.PermitTypeDef AS t ON t.Id = x.PermitTypeDefId WHERE t.Status = 1) AS n
         WHERE n.V = @own AND (n.T <> @Type OR n.Tab <> COALESCE(@Table, N''))) THEN 1 ELSE 0 END;
END;
GO

-- F421: the registries a revision takes columns from (or whose join @CheckAlias is counted), with the names of their views. Asks nothing about the views
-- themselves, so it does not wait for a session that is making one.
CREATE OR ALTER FUNCTION rpt.fn_DatasetJoinedRegistries (@RevisionId int, @CheckAlias nvarchar(64))
RETURNS TABLE
AS
RETURN
    SELECT MIN(r.Code) AS Code, x.V AS ViewName
      FROM cfg.ReportDatasetSource AS s
     CROSS APPLY (SELECT o.alias, o.kind, o.registry
                    FROM OPENJSON(CASE WHEN ISJSON(s.JoinsJson) = 1 THEN s.JoinsJson END)
                         WITH (alias nvarchar(64) N'$.alias', kind nvarchar(20) N'$.kind', registry nvarchar(100) N'$.target.registry') AS o
                  UNION ALL   -- F399: the registry a source starts from
                  SELECT NULL, N'2', CASE WHEN s.Shape = 7 THEN rpt.fn_GasLevelRegistry(s.BaseJson) ELSE JSON_VALUE(s.BaseJson, N'$.registry') END
                   WHERE s.Shape IN (6, 7) AND ISJSON(s.BaseJson) = 1) AS a
      JOIN cfg.RegistryDef AS r ON r.Code = a.registry
     CROSS APPLY (SELECT rpt.fn_DatasetJoinView(2, r.Code, NULL) AS V) AS x
     WHERE s.RevisionId = @RevisionId AND a.kind = N'2'
       AND (a.alias IS NULL OR a.alias = @CheckAlias
            OR EXISTS (SELECT 1 FROM cfg.ReportDatasetMap AS m WHERE m.SourceId = s.Id AND m.Kind IN (0, 3) AND JSON_VALUE(m.ArgsJson, N'$.join') = a.alias))
     GROUP BY x.V;
GO

-- F421: those of them that have no view yet. It is created when the revision is published; a draft is described and read without leaving one
-- (rpt.usp_BuildDatasetSelectAhead).
CREATE OR ALTER FUNCTION rpt.fn_DatasetRegistriesWithoutView (@RevisionId int, @CheckAlias nvarchar(64))
RETURNS TABLE
AS
RETURN
    SELECT j.Code, j.ViewName FROM rpt.fn_DatasetJoinedRegistries(@RevisionId, @CheckAlias) AS j WHERE OBJECT_ID(N'rpt.' + QUOTENAME(j.ViewName), N'V') IS NULL;
GO

-- -----------------------------------------------------------------------------
-- rpt-shared-value-once: the wide form over a YEAR sheet gives one row a year.
-- -----------------------------------------------------------------------------
-- A year sheet (cfg.TemplateVersion.Layout = 1, a table with its months in columns or in rows) has an instance of its table in every month, and the wide stable view
-- repeats its rows, with all their columns, in each of them: a SUM over the data set counted every value twelve times. The "month is a row"
-- views have had their rule for this since P-1130 AC-20 (rpt.usp_GenerateMonthView); the functions below give the wide form its own, in the
-- data set only: the stable views stay as they are (D-53), and a monthly template keeps its text.

-- Tables of the source that belong to year sheets, by version; a draft version has no rows and no view, so it changes nothing yet.
-- F326: under every code the table has or had (rpt.fn_TablesOfName), for the stable view gives the rows of all of them. ProjectId 0 - for every
-- project, else only for this one: a reader that knows its project asks for both.
CREATE OR ALTER FUNCTION rpt.fn_DatasetYearTables (@TemplateCode nvarchar(100), @SheetCode nvarchar(100), @TableCode nvarchar(100))
RETURNS TABLE
AS
RETURN
    SELECT o.ProjectId, o.TableDefId, o.TemplateVersion
      FROM rpt.fn_TablesOfName(@TemplateCode, @SheetCode, @TableCode) AS o
     WHERE o.YearReadAs = 0;
GO

-- Where a row of the wide view stands in its year. IsYear - it is a row of a year sheet and not of a copy of it (a copy has rows and numbers
-- of its own in every month). IsFirst - of the first month that HAS the table, not simply January: a document whose January was never opened
-- loses nothing.
-- The owner of a value is that of the application (MonthColumnRouter.OwnerOf, read by MonthRoutedCellStore): a month column belongs to its
-- month, any other to the first period of the year, and only in a project that goes by months. An owner that is empty or has no table yet gives
-- nothing, whatever another month holds: as on the page and in the stable views (area-f-owner-month-once).
CREATE OR ALTER FUNCTION rpt.fn_DatasetYearRow (
    @TemplateCode nvarchar(100), @SheetCode nvarchar(100), @TableCode nvarchar(100), @TemplateVersion nvarchar(20),
    @DocumentId bigint, @PeriodKey int, @CopyOrdinal smallint)
RETURNS TABLE
AS
RETURN
    SELECT y.IsYear, CASE WHEN y.IsYear = 0 OR i.FirstKey >= @PeriodKey THEN 1 ELSE 0 END AS IsFirst
      FROM (SELECT CASE WHEN @CopyOrdinal = 1 AND @PeriodKey % 100 BETWEEN 1 AND 12
                             AND EXISTS (SELECT 1 FROM doc.Document AS d JOIN doc.Project AS pr ON pr.Id = d.ProjectId
                                           JOIN rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS t ON t.ProjectId IN (0, d.ProjectId)
                                          WHERE d.Id = @DocumentId AND pr.PeriodKind = 0 AND t.TemplateVersion = @TemplateVersion) THEN 1 ELSE 0 END AS IsYear) AS y
     CROSS APPLY (SELECT COALESCE(MIN(x.PeriodKey), @PeriodKey) AS FirstKey
                    FROM (SELECT ti.PeriodKey FROM doc.TableInstance AS ti
                           WHERE ti.DocumentId = @DocumentId AND ti.SheetCopyId IS NULL
                             AND ti.PeriodKey BETWEEN @PeriodKey / 100 * 100 + 1 AND @PeriodKey / 100 * 100 + 12
                             AND ti.TableDefId IN (SELECT t.TableDefId FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS t
                                                     JOIN doc.Document AS d ON d.Id = @DocumentId AND t.ProjectId IN (0, d.ProjectId))
                          UNION
                          SELECT ta.PeriodKey FROM arc.TableInstance AS ta
                           WHERE ta.DocumentId = @DocumentId AND ta.SheetCopyId IS NULL
                             AND ta.PeriodKey BETWEEN @PeriodKey / 100 * 100 + 1 AND @PeriodKey / 100 * 100 + 12
                             AND ta.TableDefId IN (SELECT t.TableDefId FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS t
                                                     JOIN doc.Document AS d ON d.Id = @DocumentId AND t.ProjectId IN (0, d.ProjectId))) AS x) AS i;
GO

-- What a source with year rows is asked for: a line for every project and year (Lo..Hi - the months, KeyPeriod - the first period of the year,
-- the _PeriodKey of its rows), and one for every month that has rows which stay as they are (IsYear = 0: a copy of a sheet, a monthly
-- version). It is small and stands BEFORE the wide view: a filter of a report by project, period or year is applied here, so the months of
-- the other years are never read, although the rows of a year are put together from twelve of them.
-- The months of the second part are found once for all projects (m), not anew for every period of every project.
CREATE OR ALTER FUNCTION rpt.fn_DatasetYearList (@TemplateCode nvarchar(100), @SheetCode nvarchar(100), @TableCode nvarchar(100))
RETURNS TABLE
AS
RETURN
    SELECT pr.Id AS ProjectId, y.KeyPeriod, y.KeyPeriod / 100 * 100 + 1 AS Lo, y.KeyPeriod / 100 * 100 + 12 AS Hi, 1 AS IsYear
      FROM doc.Project AS pr
      JOIN (SELECT pe.ProjectId, MIN(pe.PeriodKey) AS KeyPeriod FROM doc.Period AS pe GROUP BY pe.ProjectId, pe.PeriodKey / 100) AS y
        ON y.ProjectId = pr.Id
     WHERE pr.PeriodKind = 0
    UNION ALL
    SELECT pe.ProjectId, pe.PeriodKey, pe.PeriodKey, pe.PeriodKey, 0
      FROM doc.Period AS pe
      JOIN doc.Project AS pr ON pr.Id = pe.ProjectId
      LEFT JOIN (SELECT DISTINCT d.ProjectId, i.PeriodKey
                   FROM (SELECT ti.PeriodKey, ti.DocumentId, ti.TableDefId, ti.SheetCopyId FROM doc.TableInstance AS ti
                         UNION ALL
                         SELECT ta.PeriodKey, ta.DocumentId, ta.TableDefId, ta.SheetCopyId FROM arc.TableInstance AS ta) AS i
                   JOIN doc.Document AS d ON d.Id = i.DocumentId
                   JOIN rpt.fn_TablesOfName(@TemplateCode, @SheetCode, @TableCode) AS o ON o.TableDefId = i.TableDefId AND o.ProjectId IN (0, d.ProjectId)
                  WHERE i.SheetCopyId IS NOT NULL
                     OR o.TableDefId NOT IN (SELECT y.TableDefId FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS y)) AS m
        ON m.ProjectId = pe.ProjectId AND m.PeriodKey = pe.PeriodKey
     WHERE pr.PeriodKind <> 0 OR m.ProjectId IS NOT NULL;
GO

-- Months of a year sheet that have a value of their own (a cell in a column of that month or a result of its
-- calculation, in any row): what a total of the year is made of.
CREATE OR ALTER FUNCTION rpt.fn_DatasetYearValueMonths (
    @TemplateCode nvarchar(100), @SheetCode nvarchar(100), @TableCode nvarchar(100), @ProjectId int, @Lo int, @Hi int)
RETURNS TABLE
AS
RETURN
    SELECT ti.DocumentId, ti.PeriodKey
      FROM doc.TableInstance AS ti
      JOIN doc.Document AS d ON d.Id = ti.DocumentId AND d.ProjectId = @ProjectId
      JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
      JOIN doc.CellValue AS cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.IsEmpty = 0
      JOIN cfg.ColumnDef AS cd ON cd.Id = cv.ColumnDefId AND cd.IsMonthColumn = 1 AND cd.IsDeleted = 0 AND cd.MonthNumber = ti.PeriodKey % 100
     WHERE ti.PeriodKey BETWEEN @Lo AND @Hi AND ti.SheetCopyId IS NULL
       AND ti.TableDefId IN (SELECT t.TableDefId FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS t WHERE t.ProjectId IN (0, @ProjectId))
    UNION
    SELECT ti.DocumentId, ti.PeriodKey
      FROM arc.TableInstance AS ti
      JOIN doc.Document AS d ON d.Id = ti.DocumentId AND d.ProjectId = @ProjectId
      JOIN arc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
      JOIN arc.CellValue AS cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.IsEmpty = 0
      JOIN cfg.ColumnDef AS cd ON cd.Id = cv.ColumnDefId AND cd.IsMonthColumn = 1 AND cd.IsDeleted = 0 AND cd.MonthNumber = ti.PeriodKey % 100
     WHERE ti.PeriodKey BETWEEN @Lo AND @Hi AND ti.SheetCopyId IS NULL
       AND ti.TableDefId IN (SELECT t.TableDefId FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS t WHERE t.ProjectId IN (0, @ProjectId))
    UNION
    SELECT ti.DocumentId, ti.PeriodKey
      FROM doc.TableInstance AS ti
      JOIN doc.Document AS d ON d.Id = ti.DocumentId AND d.ProjectId = @ProjectId
      JOIN calc.CalculationResult AS cr ON cr.PeriodKey = ti.PeriodKey AND cr.TableInstanceId = ti.Id
      JOIN calc.CalculationRun AS run ON run.Id = cr.CalculationRunId AND run.[Status] = N'Current'
     WHERE ti.PeriodKey BETWEEN @Lo AND @Hi AND ti.SheetCopyId IS NULL
       AND ti.TableDefId IN (SELECT t.TableDefId FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS t WHERE t.ProjectId IN (0, @ProjectId))
    UNION
    SELECT ti.DocumentId, ti.PeriodKey
      FROM arc.TableInstance AS ti
      JOIN doc.Document AS d ON d.Id = ti.DocumentId AND d.ProjectId = @ProjectId
      JOIN arc.v_CalcResultEff AS cr ON cr.PeriodKey = ti.PeriodKey AND cr.TableInstanceId = ti.Id
      JOIN arc.v_CalcRunEff AS run ON run.Id = cr.CalculationRunId AND run.[Status] = N'Current'
     WHERE ti.PeriodKey BETWEEN @Lo AND @Hi AND ti.SheetCopyId IS NULL
       AND ti.TableDefId IN (SELECT t.TableDefId FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS t WHERE t.ProjectId IN (0, @ProjectId));
GO

-- Which view "a month is a row" is for a source: the usual one, so that a data set gives the rows it always gave, or the one with every month
-- column (rpt.usp_GenerateMonthView, @Full = 1) - if the source takes a column that only this one has.
CREATE OR ALTER FUNCTION rpt.fn_DatasetMonthView (@SourceId int)
RETURNS sysname
AS
BEGIN
    DECLARE @usual sysname, @full sysname, @filter nvarchar(max), @joins nvarchar(max);
    SELECT @usual = rpt.fn_DatasetSourceView(s.TemplateCode, s.SheetCode, s.TableCode, 1),
           @full = rpt.fn_DatasetSourceView(s.TemplateCode, s.SheetCode, s.TableCode, 4),
           @filter = CASE WHEN ISJSON(s.RowFilterJson) = 1 THEN s.RowFilterJson END, @joins = CASE WHEN ISJSON(s.JoinsJson) = 1 THEN s.JoinsJson END
      FROM cfg.ReportDatasetSource AS s WHERE s.Id = @SourceId;
    DECLARE @fullId int = OBJECT_ID(N'rpt.' + QUOTENAME(@full), N'V'), @usualId int = OBJECT_ID(N'rpt.' + QUOTENAME(@usual), N'V');
    IF @fullId IS NULL
        RETURN @usual;
    IF EXISTS (SELECT 1
                 FROM (SELECT JSON_VALUE(m.ArgsJson, N'$.column') AS Name FROM cfg.ReportDatasetMap AS m
                        WHERE m.SourceId = @SourceId AND m.Kind = 0 AND JSON_VALUE(m.ArgsJson, N'$.join') IS NULL
                       UNION ALL
                       SELECT j.[value] FROM cfg.ReportDatasetMap AS m
                        CROSS APPLY OPENJSON(CASE WHEN m.Kind = 3 AND JSON_VALUE(m.ArgsJson, N'$.join') IS NULL THEN m.ArgsJson END, N'$.columns') AS j
                        WHERE m.SourceId = @SourceId
                       UNION ALL
                       SELECT f.col FROM OPENJSON(@filter) WITH (col nvarchar(128) N'$.column') AS f
                       UNION ALL
                       SELECT k.source FROM OPENJSON(@joins) AS j
                        CROSS APPLY OPENJSON(CASE WHEN j.[type] = 5 THEN j.[value] END, N'$.keys') WITH (source nvarchar(128) N'$.source', src nvarchar(64) N'$.from') AS k
                        WHERE k.src IS NULL) AS u
                 JOIN sys.columns AS n ON n.object_id = @fullId AND n.name = u.Name COLLATE DATABASE_DEFAULT
                WHERE NOT EXISTS (SELECT 1 FROM sys.columns AS o WHERE o.object_id = @usualId AND o.name = n.name))
        RETURN @full;
    RETURN @usual;
END;
GO

-- F60: a table of a year sheet with one row a year (rpt.fn_YearTables, ReadAs = 3) has only the row of the first month, and that row leaves out a
-- number of a column added after its approval. The data set still gives the number, with the status of the first month that has it, as the long view
-- does (rpt.fn_LateYearValues); its cells are read by the row, and only for documents that have such a value. NULL: no such column among those used, so the view is read as it is. @Alias, @Used - as in rpt.usp_DatasetYearSource.
CREATE OR ALTER FUNCTION rpt.fn_DatasetLateSource (
    @TemplateCode nvarchar(100), @SheetCode nvarchar(100), @TableCode nvarchar(100), @ObjectId int, @Alias sysname, @Used nvarchar(max))
RETURNS nvarchar(max)
AS
BEGIN
    DECLARE @late TABLE (Name sysname COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, TypeText nvarchar(60) NOT NULL, Ids nvarchar(max) NOT NULL, Raw1 nvarchar(200) NOT NULL);
    DECLARE @def TABLE (Id int NOT NULL, Code nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, DataType tinyint NOT NULL, PRIMARY KEY (Id, Code));
    -- F326: the tables under every code of the table, their columns under every name the view gives them.
    INSERT INTO @def (Id, Code, DataType)
    SELECT DISTINCT cd.Id, c.Name, cd.DataType
      FROM (SELECT DISTINCT o.TableDefId FROM rpt.fn_TablesOfName(@TemplateCode, @SheetCode, @TableCode) AS o
             WHERE o.YearReadAs = 3) AS y
     CROSS APPLY rpt.fn_ColumnsAddedLater(y.TableDefId) AS n
      JOIN cfg.ColumnDef AS cd ON cd.Id = n.ColumnDefId
      JOIN rpt.fn_ColumnsOfName(@TemplateCode, @SheetCode, @TableCode) AS c ON c.ColumnDefId = cd.Id;
    IF NOT EXISTS (SELECT 1 FROM @def)
        RETURN NULL;

    INSERT INTO @late (Name, TypeText, Ids, Raw1)
    SELECT c.name, CASE WHEN ty.name IN (N'decimal', N'numeric') THEN CONCAT(ty.name, N'(', c.[precision], N', ', c.scale, N')')
                        WHEN ty.name = N'nvarchar' THEN CONCAT(ty.name, N'(', CASE WHEN c.max_length = -1 THEN N'max' ELSE CAST(c.max_length / 2 AS nvarchar(5)) END, N')')
                        WHEN ty.name = N'datetime2' THEN CONCAT(ty.name, N'(', c.scale, N')')
                        ELSE ty.name END,
           STUFF((SELECT CONCAT(N', ', i.Id) FROM @def AS i WHERE i.Code = k.Code ORDER BY i.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N''),
           CASE WHEN c.name COLLATE DATABASE_DEFAULT <> k.Code AND k.DataType IN (6, 8) THEN N'CASE WHEN c.ValueNumeric IS NULL THEN c.ValueString END'
                WHEN ty.name = N'nvarchar' AND k.DataType <> 0 THEN N'COALESCE(c.ValueString, CAST(c.ValueNumeric AS nvarchar(60)))'
                WHEN k.DataType = 0 THEN N'c.ValueString' WHEN k.DataType = 3 THEN N'CAST(c.ValueBool AS tinyint)' WHEN k.DataType = 4 THEN N'c.ValueDate'
                WHEN k.DataType = 5 THEN N'c.ValueRegistryEntryId' WHEN k.DataType = 7 THEN N'c.ValueUnitId' ELSE N'c.ValueNumeric' END
      FROM sys.columns AS c
      JOIN sys.types AS ty ON ty.user_type_id = c.system_type_id
     CROSS APPLY (SELECT TOP (1) d.Code, d.DataType FROM @def AS d
                   WHERE c.name COLLATE DATABASE_DEFAULT IN (d.Code, CASE WHEN d.DataType = 5 THEN d.Code + N'_Id' WHEN d.DataType IN (6, 8) THEN d.Code + N'_Text' END)
                   ORDER BY LEN(d.Code) DESC, d.Id DESC) AS k
     WHERE c.object_id = @ObjectId
       AND (CHARINDEX(@Alias + N'.' + QUOTENAME(c.name), @Used) > 0
            OR EXISTS (SELECT 1 FROM rpt.fn_Languages() AS g WHERE CHARINDEX(@Alias + N'.' + QUOTENAME(c.name + N'_Name_' + g.Language), @Used) > 0));   -- F170: its name is asked for
    IF NOT EXISTS (SELECT 1 FROM @late)
        RETURN NULL;

    DECLARE @ids nvarchar(max) = STUFF((SELECT CONCAT(N', ', x.Id) FROM (SELECT DISTINCT i.Id FROM @def AS i JOIN @late AS l ON l.Name IN (i.Code, i.Code + N'_Id', i.Code + N'_Text')) AS x
                                         ORDER BY x.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');
    DECLARE @rank nvarchar(200) = N' WHEN 0 THEN 0 WHEN 3 THEN 1 WHEN 1 THEN 2 WHEN 2 THEN 3 ELSE 0 END';
    RETURN CONCAT(CAST(N'(SELECT ' AS nvarchar(max)),
        STUFF((SELECT N', ' + CASE WHEN c.name = N'_Status'
                                   THEN CONCAT(N'CAST(CASE WHEN y.[_has] = 1 AND ly.StatusRank < CASE w.[_Status]', @rank, N' THEN CASE ly.StatusRank WHEN 0 THEN 0 WHEN 1 THEN 3 ELSE 1 END ELSE w.[_Status] END AS tinyint) AS [_Status]')
                                   WHEN l.Name IS NOT NULL
                                   THEN CONCAT(N'COALESCE(w.', QUOTENAME(c.name), N', CAST(y.', QUOTENAME(c.name), N' AS ', l.TypeText, N')) AS ', QUOTENAME(c.name))
                                   WHEN nl.Sql IS NOT NULL
                                   THEN CONCAT(N'COALESCE(w.', QUOTENAME(c.name), N', ', nl.Sql, N') AS ', QUOTENAME(c.name))
                                   ELSE N'w.' + QUOTENAME(c.name) END
                 FROM sys.columns AS c LEFT JOIN @late AS l ON l.Name = c.name COLLATE DATABASE_DEFAULT
                OUTER APPLY (SELECT TOP (1) rpt.fn_LinkNameSql(d.DataType, N'y.' + QUOTENAME(b.Name), g.Language, g.DefaultLanguage) AS Sql
                               FROM @late AS b JOIN @def AS d ON d.Code = b.Name AND d.DataType IN (5, 7) CROSS JOIN rpt.fn_Languages() AS g
                              WHERE c.name COLLATE DATABASE_DEFAULT = b.Name + N'_Name_' + g.Language ORDER BY d.Id DESC) AS nl
                WHERE c.object_id = @ObjectId AND (c.name LIKE N'[_]%' OR CHARINDEX(@Alias + N'.' + QUOTENAME(c.name), @Used) > 0)
                ORDER BY c.column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N''), N'
   FROM rpt.', QUOTENAME(OBJECT_NAME(@ObjectId)), N' AS w
   LEFT JOIN (SELECT v.DocumentId, v.PeriodKey, MIN(CASE st.Status', @rank, N') AS StatusRank',
        (SELECT CONCAT(N', MAX(CASE WHEN v.ColumnDefId IN (', l.Ids, N') THEN 1 END) AS ', QUOTENAME(l.Name))
           FROM @late AS l ORDER BY l.Name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'
                FROM rpt.fn_LateYearValues() AS v
                JOIN cfg.TableDef AS td ON td.Id = v.TableDefId
                LEFT JOIN wf.ApprovalState AS st ON st.DocumentId = v.DocumentId AND st.SheetDefId = td.SheetDefId AND st.PeriodKey = v.ShownIn AND st.SheetCopyId IS NULL
               WHERE v.ColumnDefId IN (', @ids, N')
               GROUP BY v.DocumentId, v.PeriodKey) AS ly ON ly.DocumentId = w.[_DocumentId] AND ly.PeriodKey = w.[_PeriodKey] AND w.[_SheetCopyOrdinal] = 1
  OUTER APPLY (SELECT MAX(1) AS [_has]',
        (SELECT CONCAT(N', MAX(CASE WHEN c.ColumnDefId IN (', l.Ids, N') THEN ', l.Raw1, N' END) AS ', QUOTENAME(l.Name))
           FROM @late AS l ORDER BY l.Name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'
                 FROM (SELECT cv.ColumnDefId, cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId
                         FROM doc.CellValue AS cv
                        WHERE w.[_IsArchived] = 0 AND cv.PeriodKey = ly.PeriodKey AND cv.TableRowId = w.[_RowId] AND cv.ColumnDefId IN (', @ids, N') AND cv.IsEmpty = 0
                       UNION ALL
                       SELECT cv.ColumnDefId, cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId
                         FROM arc.CellValue AS cv
                        WHERE w.[_IsArchived] = 1 AND cv.PeriodKey = ly.PeriodKey AND cv.TableRowId = w.[_RowId] AND cv.ColumnDefId IN (', @ids, N') AND cv.IsEmpty = 0) AS c
                WHERE ', STUFF((SELECT CONCAT(N' OR (ly.', QUOTENAME(l.Name), N' = 1 AND c.ColumnDefId IN (', l.Ids, N'))')
                                  FROM @late AS l ORDER BY l.Name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N''), N') AS y)');
END;
GO

-- Text of the wide view with one row a year for its year sheets (in brackets, to stand after FROM or JOIN):
--   * a month column (cfg.ColumnDef.MonthNumber) - from the row of its own month. The first row alone is not enough: the stable view gives a
--     month's value in the rows of the other months only when all versions of the table have months in columns. Any other column - from the
--     first row, the month that keeps the shared values (rpt.fn_DatasetYearRow);
--   * _Status - the lowest of the months that have a value among the columns taken (draft, rejected, submitted, approved): approved only
--     when all of them are. A shared value counts for the first month; a computed one (a total of the year) - for every month of the table
--     with a value, in the rows a formula writes. No value at all - the status of the first month; _ValueStatus is NULL then (for a joined table: it gave nothing);
--   * _RecalculatedAfterSubmission - of any month with a value; _ValuePeriodKey - the last month with a value (a permit "in force at the
--     end of the period" is asked for its last day);
--   * rows of monthly versions and of copies of a sheet stay as they are;
--   * _PeriodKey - the first period of the year, also when the table was opened later; see rpt.fn_DatasetYearList for the filters.
-- @Used - text that names the columns taken as <alias>.[Column]; only those are in the result. Bounds of the source go inside. When they cut a year
-- in two, its row has the values of the months inside them and what was entered for the whole year, but no total of the year; a year that lies
-- inside them whole keeps its total.
CREATE OR ALTER PROCEDURE rpt.usp_DatasetYearSource
    @TemplateCode nvarchar(100), @SheetCode nvarchar(100), @TableCode nvarchar(100), @ObjectId int, @Alias sysname, @Used nvarchar(max),
    @From int, @To int, @Sql nvarchar(max) OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    -- Pack / Unpack: how a value is carried through the grouping and turned back. A bit has no MAX. In a WIDE table (a year sheet with a
    -- column for every month of every output) the values of a row do not fit into the 8,060 bytes a grouping allows (error 8618), so there all
    -- of them are carried as text: MAX gets the value of ONE row, never compares it with another, and both ways are exact.
    DECLARE @col TABLE (Id int NOT NULL PRIMARY KEY, Name sysname NOT NULL, TypeName sysname NOT NULL, TypeText nvarchar(60) NOT NULL,
                        Bytes int NOT NULL, Mo tinyint NOT NULL, IsTotal bit NOT NULL,
                        IsLate bit NOT NULL DEFAULT (0), Pack nvarchar(200) NULL, Unpack nvarchar(200) NULL, Cond nvarchar(max) NULL, HasValue nvarchar(400) NULL, Blk int NULL, At int NULL);
    -- Columns of the table by code, once for all: the month - of the newest version. HasFormula - in any version computed, or written by a formula
    -- in EVERY row; a formula of one cell or of a row makes a total in its own row only (@totalCells, @totalRows below).
    -- F326: the tables under every code of the table (@year), their columns under every name the view gives them (@name); IsOwn - its own code, which says
    -- the month first.
    DECLARE @year TABLE (TableDefId int NOT NULL PRIMARY KEY, TemplateVersion nvarchar(20) NOT NULL);
    INSERT INTO @year (TableDefId, TemplateVersion)
    SELECT DISTINCT t.TableDefId, t.TemplateVersion FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS t;
    DECLARE @name TABLE (ColumnDefId int NOT NULL, Name nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, TableDefId int NOT NULL, IsOwn bit NOT NULL, PRIMARY KEY (ColumnDefId, Name));
    INSERT INTO @name (ColumnDefId, Name, TableDefId, IsOwn)
    SELECT DISTINCT c.ColumnDefId, c.Name, c.TableDefId, c.IsOwn
      FROM rpt.fn_ColumnsOfName(@TemplateCode, @SheetCode, @TableCode) AS c WHERE c.TableDefId IN (SELECT y.TableDefId FROM @year AS y);
    DECLARE @def TABLE (Code nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, Mo tinyint NULL, HasFormula bit NOT NULL);
    INSERT INTO @def (Code, Mo, HasFormula)
    SELECT k.Code, MAX(CASE WHEN k.N = 1 THEN k.Mo END), MAX(k.HasFormula)
      FROM (SELECT nm.Name AS Code, CASE WHEN cd.IsMonthColumn = 1 AND cd.MonthNumber BETWEEN 1 AND 12 THEN cd.MonthNumber END AS Mo,
                   CASE WHEN cd.DataType IN (6, 8) OR f.ColumnDefId IS NOT NULL THEN 1 ELSE 0 END AS HasFormula,
                   ROW_NUMBER() OVER (PARTITION BY nm.Name ORDER BY nm.IsOwn DESC, cd.TableDefId DESC, cd.Id DESC) AS N
              FROM @name AS nm
              JOIN cfg.ColumnDef AS cd ON cd.Id = nm.ColumnDefId
              LEFT JOIN (SELECT DISTINCT fd.ColumnDefId FROM cfg.FormulaDef AS fd WHERE fd.IsDeleted = 0 AND fd.RowDefId IS NULL) AS f ON f.ColumnDefId = cd.Id
             ) AS k
     GROUP BY k.Code;
    INSERT INTO @col (Id, Name, TypeName, TypeText, Bytes, Mo, IsTotal)
    SELECT c.column_id, c.name, TYPE_NAME(c.system_type_id),
           TYPE_NAME(c.system_type_id) + CASE WHEN TYPE_NAME(c.system_type_id) IN (N'decimal', N'numeric') THEN CONCAT(N'(', c.[precision], N', ', c.scale, N')')
                                              WHEN TYPE_NAME(c.system_type_id) IN (N'datetime2', N'time', N'datetimeoffset') THEN CONCAT(N'(', c.scale, N')')
                                              ELSE N'' END,
           CASE WHEN TYPE_NAME(c.system_type_id) LIKE N'%char' OR TYPE_NAME(c.system_type_id) LIKE N'%binary' THEN 0 ELSE c.max_length END,
           COALESCE(d.Mo, 0), CASE WHEN COALESCE(d.Mo, 0) = 0 AND d.HasFormula = 1 THEN 1 ELSE 0 END
      FROM sys.columns AS c
     OUTER APPLY (SELECT TOP (1) x.Mo, x.HasFormula FROM @def AS x
                   WHERE x.Code IN (c.name COLLATE DATABASE_DEFAULT,
                                    CASE WHEN c.name LIKE N'%[_]Id' THEN LEFT(c.name, LEN(c.name) - 3) COLLATE DATABASE_DEFAULT END,
                                    CASE WHEN c.name LIKE N'%[_]Text' THEN LEFT(c.name, LEN(c.name) - 5) COLLATE DATABASE_DEFAULT END)
                   ORDER BY LEN(x.Code) DESC) AS d
     WHERE c.object_id = @ObjectId AND c.name NOT LIKE N'[_]%'
       AND CHARINDEX(@Alias + N'.' + QUOTENAME(c.name), @Used) > 0;
    -- F60: a column that an earlier version does not have may be empty in the first month, when that month was approved without it. All months of
    -- the wide view show the same number of the year, so it is taken from any month that shows it.
    UPDATE n SET IsLate = 1
      FROM @col AS n
      JOIN (SELECT DISTINCT nm.Name AS Code FROM @year AS y CROSS APPLY rpt.fn_ColumnsAddedLater(y.TableDefId) AS a JOIN @name AS nm ON nm.ColumnDefId = a.ColumnDefId) AS k
        ON n.Name COLLATE DATABASE_DEFAULT IN (k.Code, k.Code + N'_Id', k.Code + N'_Text')
     WHERE n.Mo = 0;
    DECLARE @wide bit = CASE WHEN (SELECT SUM(Bytes) FROM @col) > 6000 THEN 1 ELSE 0 END;
    -- @cut: bounds inside a year (area-f-owner-month-once). The row stays one for the year; the months outside the bounds give it nothing.
    DECLARE @cut nvarchar(100) = CASE WHEN @From % 100 <> 1 OR @To % 100 <> 12 THEN CONCAT(N' BETWEEN ', COALESCE(@From, 0), N' AND ', COALESCE(@To, 999912)) END;
    -- @cutYear: the row belongs to a year the bounds cut in two (E13); the years between the first and the last whole one lie inside the bounds.
    DECLARE @wholeFrom int = CASE WHEN @From % 100 <> 1 THEN @From / 100 + 1 ELSE COALESCE(@From / 100, 0) END,
            @wholeTo int = CASE WHEN @To % 100 <> 12 THEN @To / 100 - 1 ELSE COALESCE(@To / 100, 9999) END;
    DECLARE @cutYear nvarchar(100) = N'p.IsYear = 1' + CASE WHEN @wholeFrom <= @wholeTo
        THEN CONCAT(N' AND w.[_PeriodKey] / 100 NOT BETWEEN ', @wholeFrom, N' AND ', @wholeTo) ELSE N'' END;
    UPDATE @col
       SET Pack = CASE WHEN Bytes = 0 THEN N'{0}'
                       WHEN @wide = 1 AND TypeName LIKE N'%date%' THEN N'CONVERT(varchar(60), {0}, 126)'
                       WHEN @wide = 1 AND TypeName IN (N'float', N'real') THEN N'CONVERT(varchar(60), {0}, 3)'
                       WHEN @wide = 1 THEN N'CAST({0} AS varchar(60))'
                       WHEN TypeName = N'bit' THEN N'CAST({0} AS tinyint)' ELSE N'{0}' END,
           Unpack = CASE WHEN Bytes = 0 THEN N'{0}'
                         WHEN @wide = 1 AND TypeName LIKE N'%date%' THEN N'CONVERT(' + TypeText + N', {0}, 126)'
                         WHEN @wide = 1 OR TypeName = N'bit' THEN N'CAST({0} AS ' + TypeText + N')' ELSE N'{0}' END,
           HasValue = N'w.' + QUOTENAME(Name) + N' IS NOT NULL',
           Cond = CASE WHEN Mo = 0 THEN N'p.IsFirst = 1'
                       ELSE N'(p.IsYear = 0 OR w.[_PeriodKey] % 100 = ' + CAST(Mo AS nvarchar(3)) + COALESCE(N' AND w.[_PeriodKey]' + @cut, N'') + N')' END;

    -- A formula of a row without a column writes every column of its row that takes a number (FormulaOutputs.TotalsOfRows): a total in that row
    -- only. In the rows beside it the same column holds an entered value, which counts for its own month.
    DECLARE @totalRows nvarchar(max) = STUFF((SELECT N' OR (a.[_TemplateVersion] = N''' + REPLACE(y.TemplateVersion, N'''', N'''''')
                                                   + N''' AND a.[_RowKey] IN (' + STUFF(k.List, 1, 2, N'') + N'))'
                                                FROM @year AS y
                                               CROSS APPLY (SELECT (SELECT N', N''' + REPLACE(rd.RowKey, N'''', N'''''') + N''''
                                                                      FROM cfg.RowDef AS rd
                                                                     WHERE rd.IsDeleted = 0
                                                                       AND rd.Id IN (SELECT fd.RowDefId FROM cfg.FormulaDef AS fd
                                                                                      WHERE fd.TableDefId = y.TableDefId AND fd.IsDeleted = 0
                                                                                        AND fd.ColumnDefId IS NULL AND fd.Scope = 1)
                                                                     ORDER BY rd.RowKey FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)') AS List) AS k
                                               WHERE k.List IS NOT NULL
                                               ORDER BY y.TemplateVersion FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'');
    -- The same for a formula of one cell: its column in its row.
    DECLARE @cell TABLE (Id int NOT NULL PRIMARY KEY, Rows nvarchar(max) NOT NULL);
    INSERT INTO @cell (Id, Rows)
    SELECT c.Id, c.Rows
      FROM (SELECT n.Id, STUFF((SELECT N' OR (a.[_TemplateVersion] = N''' + REPLACE(y.TemplateVersion, N'''', N'''''') + N''' AND a.[_RowKey] IN (' + STUFF(k.List, 1, 2, N'') + N'))'
                                  FROM @year AS y
                                 CROSS APPLY (SELECT (SELECT N', N''' + REPLACE(rd.RowKey, N'''', N'''''') + N''''
                                                        FROM cfg.RowDef AS rd
                                                       WHERE rd.IsDeleted = 0
                                                         AND rd.Id IN (SELECT fd.RowDefId FROM cfg.FormulaDef AS fd
                                                                         JOIN @name AS nm ON nm.ColumnDefId = fd.ColumnDefId
                                                                        WHERE fd.TableDefId = y.TableDefId AND fd.IsDeleted = 0 AND nm.Name = n.Name COLLATE DATABASE_DEFAULT)
                                                       ORDER BY rd.RowKey FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)') AS List) AS k
                                 WHERE k.List IS NOT NULL
                                 ORDER BY y.TemplateVersion FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'') AS Rows
              FROM @col AS n WHERE n.Mo = 0 AND n.IsTotal = 0) AS c
     WHERE c.Rows IS NOT NULL;
    -- Columns of numbers a formula of a row writes into.
    DECLARE @rowTotal TABLE (Id int NOT NULL PRIMARY KEY);
    IF @totalRows IS NOT NULL
        INSERT INTO @rowTotal (Id)
        SELECT n.Id FROM @col AS n
         WHERE n.Mo = 0 AND n.IsTotal = 0
           AND n.Name COLLATE DATABASE_DEFAULT IN (
               SELECT nm.Name FROM @name AS nm JOIN cfg.ColumnDef AS cd ON cd.Id = nm.ColumnDefId AND cd.DataType IN (1, 2));
    -- A total of the year adds up all its months: in a year the bounds cut it is not the number of the months asked for, so there is none.
    IF @cut IS NOT NULL
        UPDATE n
           SET Cond = CASE WHEN n.IsTotal = 1 THEN N'p.IsFirst = 1 AND NOT (' + @cutYear + N')'
                           ELSE N'p.IsFirst = 1 AND NOT (' + @cutYear + N' AND ('
                                + REPLACE(REPLACE(CONCAT(CASE WHEN t.Id IS NOT NULL THEN @totalRows END, CASE WHEN t.Id IS NOT NULL AND c.Id IS NOT NULL THEN N' OR ' END, c.Rows),
                                                  N'a.[_TemplateVersion]', N'w.[_TemplateVersion]'), N'a.[_RowKey]', N'w.[_RowKey]') + N'))' END
          FROM @col AS n LEFT JOIN @rowTotal AS t ON t.Id = n.Id LEFT JOIN @cell AS c ON c.Id = n.Id
         WHERE n.Mo = 0 AND (n.IsTotal = 1 OR t.Id IS NOT NULL OR c.Id IS NOT NULL);

    UPDATE @col SET Cond = REPLACE(Cond, N'p.IsFirst = 1', N'(p.IsFirst = 1 OR p.IsYear = 1)') WHERE IsLate = 1;

    -- rpt-wide-view-row-size: as text a number takes up to 30 bytes, and the wide view gives the columns side by side on their way INTO the
    -- grouping: a row may be refused all the same. So the numbers are read as blocks from the view beside, where there is one (rpt.fn_BlockViewName) and taken out after the grouping. @group - a block
    -- under one condition.
    DECLARE @from1 sysname = OBJECT_NAME(@ObjectId), @beside sysname = rpt.fn_BlockViewName(OBJECT_NAME(@ObjectId));
    DECLARE @group TABLE (No int NOT NULL PRIMARY KEY, Blk int NOT NULL, Cond nvarchar(max) NOT NULL);
    -- @tok: the end of the names of its blocks. It changes when the places change their meaning, so what is made here fails then instead of
    -- taking the number of another column.
    DECLARE @tok nvarchar(30) = (SELECT TOP (1) SUBSTRING(bc.name, 4, 30) FROM sys.columns AS bc
                                  WHERE bc.object_id = OBJECT_ID(N'rpt.' + QUOTENAME(@beside)) AND bc.name LIKE N'[_]b0[_]%');
    IF @wide = 1 AND @tok IS NOT NULL
    BEGIN
        SET @from1 = @beside;
        UPDATE c SET Blk = p.Slot / 50, At = p.Slot % 50, HasValue = CONCAT(N'SUBSTRING(w.[_b', p.Slot / 50, @tok, N'], ', p.Slot % 50 * 20 + 1, N', 20) <> 0x00')
          FROM @col AS c
          JOIN (SELECT cd.Code COLLATE DATABASE_DEFAULT AS Code, MIN(vs.Slot) AS Slot
                  FROM rpt.ViewSlot AS vs JOIN cfg.ColumnDef AS cd ON cd.Id = vs.ColumnDefId WHERE vs.ViewName = @beside AND vs.Scope = 0 GROUP BY cd.Code) AS p
            ON p.Code = c.Name COLLATE DATABASE_DEFAULT
         WHERE c.TypeName IN (N'decimal', N'numeric');
        INSERT INTO @group (No, Blk, Cond)
        SELECT ROW_NUMBER() OVER (ORDER BY g.Blk, g.Cond), g.Blk, g.Cond FROM (SELECT DISTINCT Blk, Cond FROM @col WHERE Blk IS NOT NULL) AS g;
    END

    -- Has the row of a month a value of that month; has a row a shared value; below: is there a total of the year.
    DECLARE @hasMonth nvarchar(max) = (SELECT N' WHEN ' + CAST(g.Mo AS nvarchar(3)) + N' THEN CASE WHEN '
                                            + STUFF((SELECT N' OR ' + n.HasValue FROM @col AS n WHERE n.Mo = g.Mo
                                                      ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'') + N' THEN 1 ELSE 0 END'
                                         FROM (SELECT DISTINCT Mo FROM @col WHERE Mo > 0) AS g ORDER BY g.Mo
                                          FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
    -- Asked of the finished row: a condition over the columns of the wide view is repeated in its plan, and there are hundreds.
    DECLARE @hasTotal nvarchar(max) = STUFF((SELECT N' OR a.' + QUOTENAME(n.Name) + N' IS NOT NULL' FROM @col AS n WHERE n.IsTotal = 1
                                              ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'');
    DECLARE @inTotalRow nvarchar(max) = STUFF((SELECT N' OR a.' + QUOTENAME(n.Name) + N' IS NOT NULL' FROM @col AS n JOIN @rowTotal AS t ON t.Id = n.Id
                                                ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'');
    IF @inTotalRow IS NOT NULL
        SET @hasTotal = COALESCE(@hasTotal + N' OR ', N'') + N'((' + @totalRows + N') AND (' + @inTotalRow + N'))';
    DECLARE @totalCells nvarchar(max) = STUFF((SELECT N' OR (a.' + QUOTENAME(n.Name) + N' IS NOT NULL AND (' + c.Rows + N'))' FROM @col AS n JOIN @cell AS c ON c.Id = n.Id
                                                ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'');
    IF @totalCells IS NOT NULL
        SET @hasTotal = COALESCE(@hasTotal + N' OR ', N'') + @totalCells;
    DECLARE @hasShared nvarchar(max) = STUFF((SELECT N' OR ' + n.HasValue FROM @col AS n WHERE n.Mo = 0
                                               ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'');
    -- Service columns: the keys of the row stand in the grouping (so a filter of the report reaches the tables), the others - of the first row.
    DECLARE @keys TABLE (Name sysname NOT NULL PRIMARY KEY);
    INSERT INTO @keys VALUES (N'_ProjectId'), (N'_ProjectCode'), (N'_DocumentId'), (N'_DocumentKey'), (N'_RowKey'), (N'_SheetCopyOrdinal');
    DECLARE @svc nvarchar(max) = (SELECT N', ' + CASE WHEN c.name = N'_PeriodKey' THEN N'l.KeyPeriod AS [_PeriodKey]'
                                                      WHEN c.name = N'_ProjectId' THEN N'l.ProjectId AS [_ProjectId]'
                                                      WHEN c.name = N'_DocumentId' THEN N'o.Id AS [_DocumentId]'
                                                      WHEN c.name COLLATE DATABASE_DEFAULT IN (SELECT k.Name COLLATE DATABASE_DEFAULT FROM @keys AS k)
                                                      THEN N'w.' + QUOTENAME(c.name)
                                                      ELSE N'CAST(MAX(CASE WHEN p.IsFirst = 1 THEN '
                                                           + CASE TYPE_NAME(c.system_type_id) WHEN N'bit' THEN N'CAST(w.' + QUOTENAME(c.name) + N' AS tinyint)'
                                                                                              ELSE N'w.' + QUOTENAME(c.name) END
                                                           + N' END) AS ' + TYPE_NAME(c.system_type_id)
                                                           + CASE WHEN TYPE_NAME(c.system_type_id) = N'nvarchar'
                                                                  THEN CONCAT(N'(', CASE WHEN c.max_length = -1 THEN N'max' ELSE CAST(c.max_length / 2 AS nvarchar(5)) END, N')')
                                                                  ELSE N'' END + N') AS ' + QUOTENAME(c.name) END
                                    FROM sys.columns AS c
                                   WHERE c.object_id = @ObjectId AND c.name LIKE N'[_]%' AND c.name NOT IN (N'_Status', N'_RecalculatedAfterSubmission')
                                   ORDER BY c.column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
    -- Statuses from the lowest: draft, rejected, submitted, approved.
    DECLARE @rank nvarchar(200) = N'CASE w.[_Status] WHEN 0 THEN 0 WHEN 3 THEN 1 WHEN 1 THEN 2 ELSE 3 END';
    DECLARE @take nvarchar(max) = (SELECT N',
        ' + REPLACE(n.Unpack, N'{0}', N'MAX(CASE WHEN ' + n.Cond + N' THEN ' + REPLACE(n.Pack, N'{0}', N'w.' + QUOTENAME(n.Name)) + N' END)')
                                          + N' AS ' + QUOTENAME(n.Name)
                                     FROM @col AS n WHERE n.Blk IS NULL ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
    -- F60: for every such column whether the first month shows it (_f) and the status of the first month that does (_l, behind the key of that month): the
    -- row takes that status when the first month leaves the number out, so it is never "approved" because of a month approved without it, and the
    -- months after that one change nothing, as in the long view (rpt.fn_LateYearValues, ShownIn).
    DECLARE @lateTake nvarchar(max) = (SELECT CONCAT(N',
        MAX(CASE WHEN p.IsFirst = 1 AND ', n.HasValue, N' THEN 1 END) AS [_f', n.Id, N'], MIN(CASE WHEN p.IsYear = 1 AND ', n.HasValue, N' THEN w.[_PeriodKey] * 10 + ', @rank, N' END) AS [_l', n.Id, N']')
                                         FROM @col AS n WHERE n.IsLate = 1 ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
    DECLARE @lateRank nvarchar(max) = (SELECT CONCAT(N', (CASE WHEN a.[_f', n.Id, N'] IS NULL THEN a.[_l', n.Id, N'] % 10 END)')
                                         FROM @col AS n WHERE n.IsLate = 1 ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
    DECLARE @blocks nvarchar(max) = (SELECT CONCAT(N',
        MAX(CASE WHEN ', g.Cond, N' THEN w.[_b', g.Blk, @tok, N'] END) AS [_y', g.No, N']')
                                       FROM @group AS g ORDER BY g.No FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
    DECLARE @numbers nvarchar(max) = (SELECT CONCAT(N',
        CAST(NULLIF(SUBSTRING(z.[_y', g.No, N'], ', n.At * 20 + 1, N', 20), 0x00) AS ', n.TypeText, N') AS ', QUOTENAME(n.Name))
                                        FROM @col AS n JOIN @group AS g ON g.Blk = n.Blk AND g.Cond = n.Cond
                                       ORDER BY n.Id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
    DECLARE @counts nvarchar(200) = N'CASE WHEN h.HasMonth = 1 OR (h.HasShared = 1 AND p.IsFirst = 1) THEN ';

    DECLARE @codes nvarchar(1000) = CONCAT(N'N''', REPLACE(@TemplateCode, N'''', N''''''), N''', N''', REPLACE(@SheetCode, N'''', N''''''), N''', N''',
                                           REPLACE(@TableCode, N'''', N''''''), N'''');
    -- o: the document stands before the wide view, like the project and the year. A filter on it does not pass the grouping by itself: a
    -- report for one document calculated all of them.
    SET @Sql = CONCAT(N'(SELECT a.*, CAST(v.S AS tinyint) AS [_ValueStatus], CAST(COALESCE(v.S, a.[_FirstStatus]) AS tinyint) AS [_Status],
        a.[_ValueRecalculated] AS [_RecalculatedAfterSubmission]
   FROM rpt.fn_DatasetYearList(', @codes, N') AS l
   JOIN doc.Document AS o ON o.ProjectId = l.ProjectId
  CROSS APPLY (', N'SELECT z.*' + @numbers + N' FROM (', N'SELECT ', STUFF(@svc, 1, 2, N''), N',
        MIN(', @counts, @rank, N' END) AS [_ValueRank],
        ', CASE WHEN @hasTotal IS NULL THEN N'NULL' ELSE N'MIN(CASE WHEN m.PeriodKey IS NOT NULL THEN ' + @rank + N' END)' END, N' AS [_TotalRank],
        MAX(CASE WHEN p.IsFirst = 1 THEN w.[_Status] END) AS [_FirstStatus],
        CAST(COALESCE(MAX(', @counts, N'w.[_RecalculatedAfterSubmission] END), MAX(CASE WHEN p.IsFirst = 1 THEN w.[_RecalculatedAfterSubmission] END))
             AS tinyint) AS [_ValueRecalculated],
        COALESCE(MAX(', @counts, N'w.[_PeriodKey] END), MIN(w.[_PeriodKey])) AS [_ValuePeriodKey]', @take, @blocks, @lateTake, N'
   FROM rpt.', QUOTENAME(@from1), N' AS w
  CROSS APPLY rpt.fn_DatasetYearRow(', @codes, N', w.[_TemplateVersion], w.[_DocumentId], w.[_PeriodKey], w.[_SheetCopyOrdinal]) AS p
  CROSS APPLY (SELECT ', COALESCE(N'CASE ' + CASE WHEN @cut IS NULL THEN N'' ELSE N'WHEN NOT w.[_PeriodKey]' + @cut + N' THEN 0 ELSE CASE ' END + N'w.[_PeriodKey] % 100' + @hasMonth + N' ELSE 0 END' + CASE WHEN @cut IS NULL THEN N'' ELSE N' END' END, N'0'), N' AS HasMonth, ',
        COALESCE(N'CASE WHEN ' + @hasShared + N' THEN 1 ELSE 0 END', N'0'), N' AS HasShared) AS h',
        CASE WHEN @hasTotal IS NULL THEN N''
             ELSE CONCAT(N'
   LEFT JOIN rpt.fn_DatasetYearValueMonths(', @codes, N', l.ProjectId, l.Lo, l.Hi) AS m
     ON l.IsYear = 1 AND m.DocumentId = w.[_DocumentId] AND m.PeriodKey = w.[_PeriodKey]') END, N'
  WHERE w.[_DocumentId] = o.Id AND w.[_ProjectId] = l.ProjectId AND w.[_PeriodKey] BETWEEN l.Lo AND l.Hi AND p.IsYear = l.IsYear
  GROUP BY w.[_ProjectId], w.[_ProjectCode], w.[_DocumentId], w.[_DocumentKey], w.[_RowKey], w.[_SheetCopyOrdinal]', CASE WHEN @numbers IS NOT NULL THEN N') AS z' END, N') AS a
  CROSS APPLY (SELECT ',
                    COALESCE(N'CASE WHEN ' + @hasTotal + N' THEN 1 ELSE 0 END', N'0'), N' AS Total) AS t
  CROSS APPLY (SELECT MIN(r.R) AS R FROM (VALUES (a.[_ValueRank]), (CASE WHEN t.Total = 1 THEN a.[_TotalRank] END)', @lateRank, N') AS r (R)) AS q
  CROSS APPLY (SELECT CASE q.R WHEN 0 THEN 0 WHEN 1 THEN 3 WHEN 2 THEN 1 WHEN 3 THEN 2 END AS S) AS v',
        CASE WHEN @From IS NULL AND @To IS NULL THEN N''
             ELSE CONCAT(N'
  WHERE l.Hi >= ', COALESCE(@From, 0), N' AND l.Lo <= ', COALESCE(@To, 999912)) END, N')');
END;
GO

-- Колонки вʼюхи для редактора й перевірки опису: Name, Ordinal, TypeName, Kind (тип колонки набору, до якого значення
-- приводиться без втрат), IsService (імʼя з «_»), IsCompanion. Супутник — колонка поруч із колонкою <Код>: у стабільних
-- вʼюхах таблиць <Код>_Id / <Код>_Text; @Extended = 1 (вʼюхи реєстрів і шапки) — ще <Код>_Code і <Код>_UnitId.
CREATE OR ALTER FUNCTION rpt.fn_DatasetViewColumns (@ObjectId int, @Extended bit)
RETURNS TABLE
AS
RETURN
    SELECT c.name AS Name, c.column_id AS Ordinal,
           CAST(TYPE_NAME(c.system_type_id) AS nvarchar(128)) AS TypeName,
           CAST(CASE WHEN TYPE_NAME(c.system_type_id) = N'bit' THEN 3
                     WHEN TYPE_NAME(c.system_type_id) IN (N'date', N'datetime', N'datetime2', N'smalldatetime', N'datetimeoffset') THEN 2
                     WHEN TYPE_NAME(c.system_type_id) IN (N'bigint', N'int', N'smallint', N'tinyint')
                          THEN CASE WHEN c.name LIKE N'%[_]Id' THEN 4 ELSE 1 END
                     -- Ширше за число набору decimal(34,16) (понад 18 цілих знаків; так числа вʼюхи потоку rpt.cs_* — decimal(38,12)):
                     -- «широке число» decimal(38,12), щоб набір над потоком не втрачав значень на приведенні (integ-calc-pi-3).
                     WHEN TYPE_NAME(c.system_type_id) IN (N'decimal', N'numeric') AND c.[precision] - c.scale > 18 THEN 5
                     WHEN TYPE_NAME(c.system_type_id) IN (N'decimal', N'numeric', N'float', N'real', N'money', N'smallmoney') THEN 1
                     ELSE 0 END AS tinyint) AS Kind,
           CAST(CASE WHEN c.name LIKE N'[_]%' THEN 1 ELSE 0 END AS bit) AS IsService,
           CAST(CASE WHEN c.name NOT LIKE N'[_]%'
                          AND ((c.name LIKE N'%[_]Id' AND EXISTS (SELECT 1 FROM sys.columns AS b WHERE b.object_id = c.object_id
                                                                    AND b.name = LEFT(c.name, LEN(c.name) - 3)))
                            OR (c.name LIKE N'%[_]Text' AND EXISTS (SELECT 1 FROM sys.columns AS b WHERE b.object_id = c.object_id
                                                                      AND b.name = LEFT(c.name, LEN(c.name) - 5)))
                            OR (@Extended = 1 AND c.name LIKE N'%[_]Code'
                                AND EXISTS (SELECT 1 FROM sys.columns AS b WHERE b.object_id = c.object_id AND b.name = LEFT(c.name, LEN(c.name) - 5)))
                            OR (@Extended = 1 AND c.name LIKE N'%[_]UnitId'
                                AND EXISTS (SELECT 1 FROM sys.columns AS b WHERE b.object_id = c.object_id AND b.name = LEFT(c.name, LEN(c.name) - 7)))
                            -- F170: the name of a link or a unit in one language.
                            OR (c.name LIKE N'%[_]Name[_]%'
                                AND EXISTS (SELECT 1 FROM sys.columns AS b CROSS JOIN rpt.fn_Languages() AS g
                                             WHERE b.object_id = c.object_id AND c.name COLLATE DATABASE_DEFAULT = b.name COLLATE DATABASE_DEFAULT + N'_Name_' + g.Language)))
                     THEN 1 ELSE 0 END AS bit) AS IsCompanion
      FROM sys.columns AS c
     WHERE c.object_id = @ObjectId;
GO

-- -----------------------------------------------------------------------------
-- Незмінність опублікованої редакції.
-- -----------------------------------------------------------------------------
-- Опублікована редакція — підстава зовнішнього контракту: її опис не редагується, нова зміна = нова редакція.
-- Дозволено рівно одне: Published (1) → Superseded (2) без зміни решти полів. Застосунок тримає те саме правило в
-- сутності; тригер — друга лінія (ручний UPDATE, чужий інструмент).
CREATE OR ALTER TRIGGER cfg.TR_ReportDatasetRevision_Immutable
ON cfg.ReportDatasetRevision
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF EXISTS (SELECT 1 FROM deleted AS d WHERE d.Status <> 0 AND NOT EXISTS (SELECT 1 FROM inserted AS i WHERE i.Id = d.Id))
        THROW 50433, N'Видалити опубліковану редакцію звітного набору заборонено [ECR-RDS-0409 revisionFrozen].', 1;

    IF EXISTS (
        SELECT 1
          FROM deleted AS d
          JOIN inserted AS i ON i.Id = d.Id
         WHERE (d.Status = 0 AND i.Status = 2)
            OR (d.Status <> 0
                AND NOT (d.Status = 1 AND i.Status = 2
                         AND i.DatasetId = d.DatasetId AND i.Revision = d.Revision
                         AND i.PublishedAt = d.PublishedAt AND i.PublishedByUserId = d.PublishedByUserId
                         AND i.PublishReason = d.PublishReason)))
        THROW 50433, N'Опублікована редакція звітного набору незмінна: дозволено лише позначити її заміненою [ECR-RDS-0409 revisionFrozen].', 1;
END;
GO

CREATE OR ALTER TRIGGER cfg.TR_ReportDatasetColumn_Immutable
ON cfg.ReportDatasetColumn
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1
                 FROM (SELECT RevisionId FROM inserted UNION SELECT RevisionId FROM deleted) AS x
                 JOIN cfg.ReportDatasetRevision AS r ON r.Id = x.RevisionId
                WHERE r.Status <> 0)
        THROW 50433, N'Колонки опублікованої редакції звітного набору незмінні [ECR-RDS-0409 revisionFrozen].', 1;
END;
GO

CREATE OR ALTER TRIGGER cfg.TR_ReportDatasetSource_Immutable
ON cfg.ReportDatasetSource
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1
                 FROM (SELECT RevisionId FROM inserted UNION SELECT RevisionId FROM deleted) AS x
                 JOIN cfg.ReportDatasetRevision AS r ON r.Id = x.RevisionId
                WHERE r.Status <> 0)
        THROW 50433, N'Джерела опублікованої редакції звітного набору незмінні [ECR-RDS-0409 revisionFrozen].', 1;
END;
GO

CREATE OR ALTER TRIGGER cfg.TR_ReportDatasetMap_Immutable
ON cfg.ReportDatasetMap
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1
                 FROM (SELECT RevisionId FROM inserted UNION SELECT RevisionId FROM deleted) AS x
                 JOIN cfg.ReportDatasetRevision AS r ON r.Id = x.RevisionId
                WHERE r.Status <> 0)
        THROW 50433, N'Мапінг опублікованої редакції звітного набору незмінний [ECR-RDS-0409 revisionFrozen].', 1;
END;
GO

-- -----------------------------------------------------------------------------
-- Тіло вʼюхи набору за редакцією (внутрішня; кличуть генератор і перегляд).
-- -----------------------------------------------------------------------------
-- Чиста функція опису редакції та колонок стабільних вʼюх у базі: однаковий вхід — однаковий текст.
--
-- Форма гілки:  SELECT <службові як у стабільній вʼюсі>, <номер гілки, шаблон, таблиця>, <колонки набору з типом>
--               FROM rpt.<стабільна вʼюха> AS s WHERE <межа періодів літералами> [AND версії] [AND відбір рядків]
--
-- Продуктивність (PLAN.md, розд. 5):
--   * межа гілки — ЛІТЕРАЛАМИ по _PeriodKey: запит звіту за періодом поза межею не читає гілку зовсім;
--   * для «місяць — рядок» умова за _Month сама до таблиць не доходить, тому поруч — діапазон _PeriodKey року;
--   * службові колонки без обгорток: фільтри звіту за _ProjectId / _ProjectCode / _PeriodKey / _Status / _IsArchived
--     проштовхуються крізь UNION ALL; _SourceOrdinal — константа гілки (звіт може взяти одну гілку);
--   * TRY_CAST лише там, де тип джерела справді інший за тип колонки набору; жодних DISTINCT і сортувань;
--   * приєднання (нижче) — LEFT JOIN лише тих, з яких гілка справді бере колонку.
--
-- Приєднання джерела (PLAN.md, розд. 14) — cfg.ReportDatasetSource.JoinsJson:
--   [{"alias":"permit","kind":0,"target":{"permitType":"AIR","table":null,"registry":null},
--     "keys":[{"source":"Permit_Id","target":"_EntryId","from":null}]}]
--   kind 3 («інша таблиця документа»): target {"sheet","table"} — стабільна вʼюха таблиці ТОГО САМОГО шаблону; до ключів
--   саме додається «той самий документ і період» (_DocumentId, _PeriodKey), тож ключі — лише в межах документа (_RowKey
--   чи пари колонок).
--   kind і target → вʼюха rpt.fn_DatasetJoinView; keys — «колонка рядка джерела = колонка вʼюхи приєднання»; "from":"header"
--   — ключ береться не з рядка, а з шапки документа (дозвіл у шапці); "asOf":"periodEnd" — замість записаного значення
--   береться дозвіл, чинний на кінець місяця/періоду за історією doc.PermitSegment (як у rpt.v_DocumentCellsByPermit). Вбудоване приєднання «header» — шапка документа
--   rpt.hdr_<Шаблон> за _DocumentId — є в кожному джерелі без опису. Відповідність бере колонку приєднання полем
--   "join" у ArgsJson: {"column":"Number","join":"permit"}; без "join" — колонка самого джерела.
--   Ключі мають бути одного роду (ціле з цілим, текст із текстом, інакше — той самий тип): неявного приведення, що
--   впало б у звіті на «кривому» значенні, генератор не пише. Кратність «не більше одного запису» перевіряє
--   rpt.usp_CheckDatasetJoin; параметри @Check* — для неї: текст запиту-лічильника для одного приєднання одного джерела.
--
-- ⛔ Текст збирається з даних користувача (коди, константи): імена — лише через QUOTENAME і лише ті, що Є серед колонок
-- вʼюхи-джерела (sys.columns); значення — літералами з подвоєнням лапок; у коментарі користувацького тексту немає (D-535).
--
-- Типи колонок набору (cfg.ReportDatasetColumn.Kind): 0 текст nvarchar(4000), 1 число decimal(34,16), 2 дата
-- datetime2(3), 3 так/ні bit, 4 ключ bigint, 5 широке число decimal(38,12) (тип чисел вʼюхи потоку rpt.cs_*). TRY_CAST, а не CAST: вʼюха не має падати в звіті на одному «кривому»
-- значенні — сумісність типів перевіряє публікація редакції, а не читач.
--
-- @Error NOT NULL — тіло не зібрано (@Body = NULL): джерела чи колонки немає в базі. NULL замість даних мовчки не
-- підставляється — викликач лишає попередню вʼюху.
CREATE OR ALTER PROCEDURE rpt.usp_BuildDatasetSelect
    @RevisionId int,
    @Body nvarchar(max) OUTPUT,
    @Error nvarchar(2000) OUTPUT,
    @CheckOrdinal int = NULL,
    @CheckAlias nvarchar(64) = NULL,
    @CheckSql nvarchar(max) = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT @Body = NULL, @Error = NULL, @CheckSql = NULL;
    DECLARE @blank nvarchar(10) = N'[' + NCHAR(9) + N'-' + NCHAR(13) + NCHAR(32) + NCHAR(160) + N']';

    -- SqlType — тип службової колонки в стабільних вʼюхах (05-rpt-views.sql): гілка «зовнішній розрахунок» (форма 3), де
    -- документа, рядка й версії шаблону немає, віддає NULL саме цього типу, щоб UNION ALL з гілками таблиць не міняв типів.
    DECLARE @svc TABLE (Ord int NOT NULL PRIMARY KEY, Name sysname NOT NULL, SqlType nvarchar(40) NOT NULL);
    INSERT INTO @svc (Ord, Name, SqlType) VALUES
        (1, N'_ProjectId', N'int'), (2, N'_ProjectCode', N'nvarchar(64)'), (3, N'_DocumentId', N'bigint'),
        (4, N'_DocumentKey', N'nvarchar(200)'), (5, N'_PeriodKey', N'int'), (6, N'_Month', N'tinyint'), (7, N'_Status', N'tinyint'),
        (8, N'_RowId', N'bigint'), (9, N'_RowKey', N'nvarchar(100)'), (10, N'_RowOrdinal', N'int'), (11, N'_TemplateVersion', N'nvarchar(20)'),
        (12, N'_SheetCopyOrdinal', N'smallint'), (13, N'_SheetDisplayName', N'nvarchar(4000)'), (14, N'_IsArchived', N'bit'),
        (15, N'_WorkflowMode', N'tinyint'), (16, N'_RecalculatedAfterSubmission', N'tinyint');

    DECLARE @kind TABLE (Kind tinyint NOT NULL PRIMARY KEY, Sql nvarchar(40) NOT NULL, TypeName sysname NOT NULL,
                         MaxLength smallint NOT NULL, [Precision] tinyint NOT NULL, Scale tinyint NOT NULL);
    INSERT INTO @kind VALUES
        (0, N'nvarchar(4000)', N'nvarchar', 8000, 0, 0),
        (1, N'decimal(34, 16)', N'decimal', 17, 34, 16),
        (2, N'datetime2(3)', N'datetime2', 7, 23, 3),
        (3, N'bit', N'bit', 1, 1, 0),
        (4, N'bigint', N'bigint', 8, 19, 0),
        (5, N'decimal(38, 12)', N'decimal', 17, 38, 12);

    IF NOT EXISTS (SELECT 1 FROM cfg.ReportDatasetColumn WHERE RevisionId = @RevisionId)
    BEGIN
        SET @Error = N'the revision has no columns';
        RETURN;
    END
    IF NOT EXISTS (SELECT 1 FROM cfg.ReportDatasetSource WHERE RevisionId = @RevisionId)
    BEGIN
        SET @Error = N'the revision has no sources';
        RETURN;
    END

    DECLARE @sid int, @ord int, @tpl nvarchar(100), @sheet nvarchar(100), @tbl nvarchar(100), @shape tinyint, @calc nvarchar(100),
            @from int, @to int, @versions nvarchar(400), @filter nvarchar(max), @joins nvarchar(max), @joinSql nvarchar(max), @baseJoin nvarchar(max),
            @view sysname, @oid int, @missing nvarchar(400), @svcList nvarchar(max), @colList nvarchar(max),
            @where nvarchar(max), @part nvarchar(max), @branch nvarchar(max), @sql nvarchar(max) = N'',
            @base nvarchar(max), @permitType nvarchar(100), @permitTable nvarchar(100), @owner nvarchar(10), @baseFrom nvarchar(300), @inForce nvarchar(max), @statusDay nvarchar(60),
            @statusLastDay nvarchar(60);

    -- ✎ sync-months-outside-project (AC-D): _OutdatedReason - the LAST column of a dataset that has at least one calculation stream among
    -- its sources (rpt.cs_<Code>._OutdatedReason; NULL in the branches of template tables). Datasets without a stream keep their text.
    DECLARE @hasStream bit = CASE WHEN EXISTS (SELECT 1 FROM cfg.ReportDatasetSource WHERE RevisionId = @RevisionId AND Shape = 3) THEN 1 ELSE 0 END;
    -- F399: _PermitStatus, a word as _PeriodStatus of a stream: Draft, Active, Expired - the words of the list of permits (PermitLifecycle.StatusOf) - and
    -- NotStarted, which the list shows as Active; names: rpt.v_StateName, kind Permit. The end is the earlier of the end kept and the actual one (the field of the
    -- header with the role permit.actualEnd, asked for by its role each time: another field may get the role without the data set being made again). Only a dataset that starts from a permit has it (NULL in its other branches). _Status is the number of a sheet: NULL here.
    DECLARE @hasPermit bit = CASE WHEN EXISTS (SELECT 1 FROM cfg.ReportDatasetSource WHERE RevisionId = @RevisionId AND Shape IN (4, 5)) THEN 1 ELSE 0 END;

    DECLARE cur_src CURSOR LOCAL FAST_FORWARD FOR
        SELECT Id, Ordinal, TemplateCode, SheetCode, TableCode, Shape, FromYearMonth, ToYearMonth, TemplateVersionsJson, RowFilterJson,
               JoinsJson, CalcSubjectCode, BaseJson
          FROM cfg.ReportDatasetSource WHERE RevisionId = @RevisionId ORDER BY Ordinal;
    OPEN cur_src;
    FETCH NEXT FROM cur_src INTO @sid, @ord, @tpl, @sheet, @tbl, @shape, @from, @to, @versions, @filter, @joins, @calc, @base;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        -- F399: a source that starts from a permit (shape 4) reads the view of its permit type, rpt.pt_<Type>: one row is one permit, deleted ones are
        -- not in it. Shape 5 - a table of the type, rpt.pt_<Type>_<Table>: a row is asked about together with its permit (alias own), whose draft or end
        -- is that of the row too. Shape 6 - a registry, rpt.reg_<Registry>; @permitType then holds its code. ⚠ These numbers are not for
        -- rpt.fn_DatasetSourceView, whose own 4 is another view. Shape 7 - a level of the gas composition - is the registry with its role, read as shape 6.
        IF @shape = 7
            SELECT @shape = 6, @base = JSON_MODIFY(CASE WHEN ISJSON(@base) = 1 THEN @base ELSE N'{}' END, N'$.registry', rpt.fn_GasLevelRegistry(@base));
        SELECT @permitType = NULL, @permitTable = NULL, @inForce = N'', @owner = CASE WHEN @shape = 5 THEN N'own' ELSE N's' END;
        IF @shape >= 4
        BEGIN
            IF @shape IN (4, 5, 6) AND ISJSON(@base) = 1
                SELECT @permitType = NULLIF(CASE WHEN @shape = 6 THEN JSON_VALUE(@base, N'$.registry') ELSE JSON_VALUE(@base, N'$.permitType') END, N''),
                       @permitTable = CASE WHEN @shape = 5 THEN NULLIF(JSON_VALUE(@base, N'$.table'), N'') END;
            IF @permitType IS NULL OR (@shape = 5 AND @permitTable IS NULL)
            BEGIN
                SET @Error = CONCAT(N'source ', @ord, CASE @shape WHEN 4 THEN N': the permit type is not set' WHEN 5 THEN N': the permit type or its table is not set'
                                                                  WHEN 6 THEN CASE WHEN JSON_VALUE(@base, N'$.gasLevel') IS NULL THEN N': the registry is not set' ELSE N': the gas composition is not set up' END ELSE N': this version cannot read a source of this kind' END);
                BREAK;
            END
            -- The answers are numbers: drafts and notInForce 0 leave out, 1 show; inForce 0 today, 1 a date, 2 a range. None of them is guessed.
            DECLARE @drafts nvarchar(10) = JSON_VALUE(@base, N'$.drafts'), @notInForce nvarchar(10) = JSON_VALUE(@base, N'$.notInForce'),
                    @day nvarchar(10) = JSON_VALUE(@base, N'$.inForce'),
                    @dayFrom date = TRY_CONVERT(date, JSON_VALUE(@base, N'$.inForceFrom'), 23),
                    @dayTo date = TRY_CONVERT(date, JSON_VALUE(@base, N'$.inForceTo'), 23);
            IF COALESCE(@drafts, N'') NOT IN (N'0', N'1') OR COALESCE(@notInForce, N'') NOT IN (N'0', N'1')
               OR (@notInForce = N'0' AND (COALESCE(@day, N'') NOT IN (N'0', N'1', N'2') OR (@day IN (N'1', N'2') AND @dayFrom IS NULL)
                                           OR (@day = N'2' AND (@dayTo IS NULL OR @dayTo < @dayFrom))))
            BEGIN
                SET @Error = CONCAT(N'source ', @ord, N': it is not said what to do with drafts, or with rows not in force and on which day');
                BREAK;
            END
            IF @from IS NOT NULL OR @to IS NOT NULL OR COALESCE(JSON_VALUE(@base, N'$.time'), N'0') <> N'0'
            BEGIN
                SET @Error = CONCAT(N'source ', @ord, CASE WHEN @shape = 6 THEN N': an entry of a registry' ELSE N': a permit' END, N' has no month, so it has no bounds of months and no row for every month');
                BREAK;
            END
            -- The day of the row: the one the author asks about, the first of a range (a permit that ends within it is in force on a day of it), otherwise today.
            SET @statusDay = CASE WHEN @day IN (N'1', N'2') AND @dayFrom IS NOT NULL THEN CONCAT(N'CAST(''', CONVERT(char(8), @dayFrom, 112), N''' AS date)')
                                  ELSE N'CAST(SYSDATETIME() AS date)' END;
            -- The last day asked about: a permit that begins within a range has begun.
            SET @statusLastDay = CASE WHEN @day = N'2' AND @dayTo > @dayFrom THEN CONCAT(N'CAST(''', CONVERT(char(8), @dayTo, 112), N''' AS date)') ELSE @statusDay END;
            IF @drafts = N'0'
                SET @inForce += N' AND s.[_IsActive] = 1' + CASE WHEN @shape = 5 THEN N' AND own.[_IsActive] = 1' ELSE N'' END;
            -- In force: from ValidFrom, that day included, to ValidTo, the first day it is NOT in force (as RegistryResolver compares); an empty end is open.
            IF @notInForce = N'0'
            BEGIN
                DECLARE @firstDay nvarchar(60) = CASE WHEN @day = N'0' THEN N'CAST(SYSDATETIME() AS date)'
                                                      ELSE CONCAT(N'CAST(''', CONVERT(char(8), @dayFrom, 112), N''' AS date)') END;
                DECLARE @lastDay nvarchar(60) = CASE WHEN @day = N'2' THEN CONCAT(N'CAST(''', CONVERT(char(8), @dayTo, 112), N''' AS date)') ELSE @firstDay END;
                SET @inForce += CONCAT(N' AND (s.[_ValidFrom] IS NULL OR s.[_ValidFrom] <= ', @lastDay, N') AND (s.[_ValidTo] IS NULL OR s.[_ValidTo] > ', @firstDay, N')');
                IF @shape = 5
                    SET @inForce += CONCAT(N' AND (own.[_ValidFrom] IS NULL OR own.[_ValidFrom] <= ', @lastDay, N') AND (own.[_ValidTo] IS NULL OR own.[_ValidTo] > ', @firstDay, N')');
            END
        END
        SET @view = CASE WHEN @shape IN (4, 5, 6) THEN rpt.fn_DatasetJoinView(@shape - 4, @permitType, @permitTable) WHEN @shape = 3 THEN rpt.fn_DatasetCalcSubjectView(@calc) WHEN @shape = 1 THEN rpt.fn_DatasetMonthView(@sid)
                         ELSE rpt.fn_DatasetSourceView(@tpl, @sheet, @tbl, @shape) END;
        SET @oid = OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V');
        IF @oid IS NULL
        BEGIN
            SET @Error = LEFT(CASE WHEN @shape IN (4, 5, 6)
                                   THEN CONCAT(N'source ', @ord, N': view rpt.', @view, CASE WHEN @shape = 6 THEN N' does not exist (registry ' ELSE N' does not exist (permit type ' END,
                                               @permitType, N', table ' + @permitTable, N')')
                                   WHEN @shape = 3
                                   THEN CONCAT(N'source ', @ord, N': view rpt.', COALESCE(@view, N'cs_'), N' does not exist (calculation stream ',
                                               COALESCE(@calc, N'(not set)'), N')')
                                   ELSE CONCAT(N'source ', @ord, N': view rpt.', @view, N' does not exist (template ', @tpl, N', sheet ', @sheet,
                                               N', table ', @tbl, CASE @shape WHEN 1 THEN N', month rows' WHEN 2 THEN N', permit fact' ELSE N'' END, N')')
                              END, 2000);
            BREAK;
        END

        -- The view may be of another type (rpt.fn_PermitViewShared): its rows are not taken.
        IF @shape = 5
            SET @baseFrom = rpt.fn_DatasetJoinView(0, @permitType, NULL);
        IF @shape = 5 AND OBJECT_ID(N'rpt.' + QUOTENAME(@baseFrom), N'V') IS NULL
        BEGIN
            SET @Error = LEFT(CONCAT(N'source ', @ord, N': view rpt.', @baseFrom, N' does not exist (permit type ', @permitType, N')'), 2000);
            BREAK;
        END
        IF @shape = 6 AND EXISTS (SELECT 1 FROM cfg.RegistryDef AS o WHERE o.Code <> @permitType AND rpt.fn_DatasetJoinView(2, o.Code, NULL) = @view)
        BEGIN
            SET @Error = LEFT(CONCAT(N'source ', @ord, N': view rpt.', @view, N' is shared by registry ', @permitType, N' and another one; change one of the codes'), 2000);
            BREAK;
        END
        IF @shape IN (4, 5) AND (rpt.fn_PermitViewShared(@permitType, NULL) = 1 OR (@shape = 5 AND rpt.fn_PermitViewShared(@permitType, @permitTable) = 1))
        BEGIN
            SET @Error = LEFT(CONCAT(N'source ', @ord, N': view rpt.', @view, N' is shared by permit type ', @permitType,
                                     N' and another permit type or table of one; change one of the codes'), 2000);
            BREAK;
        END

        -- Службові: як у джерелі. Широка вʼюха не має _Month — у наборі він NULL того самого типу.
        -- «Зовнішній розрахунок» (форма 3, rpt.cs_<Код>): з вʼюхи потоку обовʼязковий лише _PeriodKey; _Status — з
        -- _PeriodStatus: текст потоку (N'Approved' / N'Open', PR-2b) → код стану аркуша як у гілках таблиць (DocumentStatus:
        -- Approved = 2, відкритий = Draft 0; інше — NULL), ціле — як є; _ProjectId / _ProjectCode — з ProjectId / ProjectCode
        -- (потік спільний для проєктів, зазвичай NULL); решта — NULL типу стабільних вʼюх: документа, рядка шаблону, копії
        -- аркуша й версії шаблону в потоку немає.
        SELECT TOP (1) @missing = s.Name
          FROM (SELECT Ord, Name FROM @svc WHERE @shape < 4
                UNION ALL
                SELECT p.Ord, p.Name FROM (VALUES (1, N'_IsActive'), (2, N'_ValidFrom'), (3, N'_ValidTo'), (4, N'_EntryId'), (5, N'_PermitId')) AS p (Ord, Name)
                 WHERE @shape IN (4, 5, 6) AND (p.Ord < 5 OR @shape = 5)) AS s
         WHERE NOT (s.Name = N'_Month' AND @shape = 0)
           AND (@shape <> 3 OR s.Name = N'_PeriodKey')
           AND NOT EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = @oid AND c.name = s.Name)
         ORDER BY s.Ord;
        IF @@ROWCOUNT > 0
        BEGIN
            SET @Error = LEFT(CONCAT(N'source ', @ord, N': view rpt.', @view, N' has no service column ', @missing), 2000);
            BREAK;
        END
        IF @shape IN (4, 5, 6)   -- no project, no document, no month; the row is an entry of a registry, so that is the id of the row: without a key a page of rows is not a fixed one
            SET @svcList = STUFF((SELECT CASE WHEN s.Name = N'_RowId' THEN N', CAST(s.[_EntryId] AS bigint) AS [_RowId]'
                                              ELSE N', CAST(NULL AS ' + s.SqlType + N') AS ' + QUOTENAME(s.Name) END
                                    FROM @svc AS s
                                   ORDER BY s.Ord
                                     FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');
        ELSE IF @shape = 3
            SET @svcList = STUFF((SELECT N', ' + CASE s.Name
                                                     WHEN N'_PeriodKey' THEN N'CAST(s.[_PeriodKey] AS int) AS [_PeriodKey]'
                                                     WHEN N'_Status' THEN CASE WHEN EXISTS (SELECT 1 FROM sys.columns AS c
                                                                                             WHERE c.object_id = @oid AND c.name = N'_PeriodStatus'
                                                                                               AND TYPE_NAME(c.system_type_id) IN (N'tinyint', N'smallint', N'int', N'bigint'))
                                                                               THEN N'TRY_CAST(s.[_PeriodStatus] AS tinyint) AS [_Status]'
                                                                               WHEN EXISTS (SELECT 1 FROM sys.columns AS c
                                                                                             WHERE c.object_id = @oid AND c.name = N'_PeriodStatus')
                                                                               THEN N'CAST(CASE CAST(s.[_PeriodStatus] AS nvarchar(40)) WHEN N''Approved'' THEN 2 '
                                                                                  + N'WHEN N''Open'' THEN 0 END AS tinyint) AS [_Status]'
                                                                               ELSE N'CAST(NULL AS tinyint) AS [_Status]' END
                                                     WHEN N'_ProjectCode' THEN CASE WHEN EXISTS (SELECT 1 FROM sys.columns AS c
                                                                                                  WHERE c.object_id = @oid AND c.name = N'ProjectCode')
                                                                                    THEN N'TRY_CAST(s.[ProjectCode] AS nvarchar(64)) AS [_ProjectCode]'
                                                                                    ELSE N'CAST(NULL AS nvarchar(64)) AS [_ProjectCode]' END
                                                     WHEN N'_ProjectId' THEN CASE WHEN EXISTS (SELECT 1 FROM sys.columns AS c
                                                                                                WHERE c.object_id = @oid AND c.name = N'ProjectId')
                                                                                  THEN N'TRY_CAST(s.[ProjectId] AS int) AS [_ProjectId]'
                                                                                  ELSE N'CAST(NULL AS int) AS [_ProjectId]' END
                                                     ELSE N'CAST(NULL AS ' + s.SqlType + N') AS ' + QUOTENAME(s.Name) END
                                    FROM @svc AS s
                                   ORDER BY s.Ord
                                     FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');
        ELSE
            SET @svcList = STUFF((SELECT N', ' + CASE WHEN s.Name = N'_Month' AND @shape = 0 THEN N'CAST(NULL AS tinyint) AS [_Month]'
                                                      ELSE N's.' + QUOTENAME(s.Name) END
                                    FROM @svc AS s
                                   ORDER BY s.Ord
                                     FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');

        -- Приєднання джерела: N = 0 — вбудована шапка документа, далі — описані, за порядком в описі.
        DECLARE @join TABLE (N int NOT NULL PRIMARY KEY, Alias nvarchar(64) NULL, ViewName sysname NULL, Oid int NULL,
                             Prefix sysname NOT NULL, Keys nvarchar(max) NULL, Used bit NOT NULL, OnSql nvarchar(max) NULL,
                             SameDoc bit NOT NULL DEFAULT 0, SheetCode nvarchar(100) NULL, TableCode nvarchar(100) NULL);
        DECLARE @key TABLE (N int NOT NULL, K int NOT NULL, SrcRaw nvarchar(128) NULL, TgtRaw nvarchar(128) NULL, Src sysname NULL,
                            Tgt sysname NULL, SrcPrefix sysname NOT NULL, Ok bit NOT NULL, AsOf bit NOT NULL DEFAULT 0,
                            PRIMARY KEY (N, K));
        DELETE FROM @join;
        DELETE FROM @key;
        -- Шапки документа в потоку розрахунку немає (форма 3): вбудованого приєднання «header» він не має.
        INSERT INTO @join (N, Alias, ViewName, Oid, Prefix, Keys, Used)
        SELECT 0, N'header', x.V, OBJECT_ID(N'rpt.' + QUOTENAME(x.V), N'V'), N'h', NULL, 0
          FROM (SELECT rpt.fn_DatasetJoinView(255, @tpl, NULL) AS V) AS x
         WHERE @shape < 3;
        IF @joins IS NOT NULL AND ISJSON(@joins) = 1
            INSERT INTO @join (N, Alias, ViewName, Oid, Prefix, Keys, Used, SameDoc, SheetCode, TableCode)
            SELECT CAST(j.[key] AS int) + 1, NULLIF(a.alias, N''), x.V, OBJECT_ID(N'rpt.' + QUOTENAME(x.V), N'V'),
                   CONCAT(N'j', CAST(j.[key] AS int) + 1), a.keys, 0, CASE WHEN a.kind = N'3' THEN 1 ELSE 0 END, a.sheet, a.tbl
              FROM OPENJSON(@joins) AS j
             OUTER APPLY OPENJSON(CASE WHEN j.[type] = 5 THEN j.[value] END)
                         WITH (alias nvarchar(64) N'$.alias', kind nvarchar(20) N'$.kind', permitType nvarchar(100) N'$.target.permitType',
                               tbl nvarchar(100) N'$.target.table', registry nvarchar(100) N'$.target.registry',
                               sheet nvarchar(100) N'$.target.sheet',
                               keys nvarchar(max) N'$.keys' AS JSON) AS a
             CROSS APPLY (SELECT CASE WHEN a.kind = N'3'
                                      THEN CASE WHEN @shape < 3 AND NULLIF(a.sheet, N'') IS NOT NULL AND NULLIF(a.tbl, N'') IS NOT NULL
                                                THEN rpt.fn_DatasetSourceView(@tpl, a.sheet, a.tbl, 0) END
                                      -- F421: only the three kinds a join can have, and no code with a space at its end: it would name another view.
                                      -- A source with a base has its own guard below, which names the join.
                                      WHEN @shape >= 4 OR a.kind IN (N'0', N'1', N'2')
                                           AND NOT EXISTS (SELECT 1 FROM (VALUES (CASE a.kind WHEN N'2' THEN a.registry ELSE a.permitType END),
                                                                                 (CASE a.kind WHEN N'1' THEN a.tbl END)) AS c (Code)
                                                            WHERE c.Code COLLATE Latin1_General_BIN2 LIKE @blank + N'%' OR c.Code COLLATE Latin1_General_BIN2 LIKE N'%' + @blank)
                                      THEN rpt.fn_DatasetJoinView(TRY_CAST(a.kind AS tinyint),
                                                                  CASE a.kind WHEN N'2' THEN a.registry ELSE a.permitType END, a.tbl)
                                 END AS V) AS x;
        IF EXISTS (SELECT 1 FROM @join WHERE Alias IS NULL OR ViewName IS NULL)
           OR EXISTS (SELECT 1 FROM @join GROUP BY Alias HAVING COUNT(*) > 1)
        BEGIN
            SET @Error = CONCAT(N'source ', @ord, N': a join has no alias or no target, or two joins share an alias');
            BREAK;
        END

        -- F399: a join of a source with a base is read only from the view of the code it names: the kind is one of three, the code stands in the program
        -- sign for sign (a code with a space would name another view), and no other published code gives the same name.
        IF @shape >= 4 AND ISJSON(@joins) = 1
        BEGIN
            SET @missing = NULL;
            SELECT TOP (1) @missing = a.alias
              FROM OPENJSON(@joins) WITH (alias nvarchar(64) N'$.alias', kind nvarchar(20) N'$.kind', permitType nvarchar(100) N'$.target.permitType',
                                          tbl nvarchar(100) N'$.target.table', registry nvarchar(100) N'$.target.registry') AS a
             WHERE NOT (   (a.kind = N'0' AND EXISTS (SELECT 1 FROM cfg.PermitTypeDef AS t
                                                       WHERE t.Code = a.permitType AND DATALENGTH(t.Code) = DATALENGTH(a.permitType))
                            AND rpt.fn_PermitViewShared(a.permitType, NULL) = 0)
                        OR (a.kind = N'1' AND EXISTS (SELECT 1 FROM cfg.PermitTypeDef AS t JOIN cfg.PermitTypeTable AS x ON x.PermitTypeDefId = t.Id
                                                       WHERE t.Code = a.permitType AND DATALENGTH(t.Code) = DATALENGTH(a.permitType)
                                                         AND x.Code = a.tbl AND DATALENGTH(x.Code) = DATALENGTH(a.tbl))
                            AND rpt.fn_PermitViewShared(a.permitType, a.tbl) = 0)
                        OR (a.kind = N'2' AND EXISTS (SELECT 1 FROM cfg.RegistryDef AS r
                                                       WHERE r.Code = a.registry AND DATALENGTH(r.Code) = DATALENGTH(a.registry))))
                OR a.kind IS NULL;
            IF @missing IS NOT NULL
            BEGIN
                SET @Error = LEFT(CONCAT(N'source ', @ord, N', join ', @missing, N': there is no such permit type, table or registry, or another published code ',
                                         N'gives the same name of a view'), 2000);
                BREAK;
            END
        END

        -- У текст потрапляє лише приєднання, з якого гілка бере колонку (або яке перевіряється), і шапка — ще й тоді, коли
        -- з неї береться ключ такого приєднання.
        UPDATE j SET Used = 1
          FROM @join AS j
         WHERE EXISTS (SELECT 1 FROM cfg.ReportDatasetMap AS m
                        WHERE m.SourceId = @sid AND m.Kind IN (0, 3) AND JSON_VALUE(m.ArgsJson, N'$.join') = j.Alias);
        IF @ord = @CheckOrdinal
            UPDATE @join SET Used = 1 WHERE N > 0 AND Alias = @CheckAlias;
        UPDATE h SET Used = 1
          FROM @join AS h
         WHERE h.N = 0
           AND EXISTS (SELECT 1 FROM @join AS u
                        CROSS APPLY OPENJSON(u.Keys) AS k
                        CROSS APPLY OPENJSON(CASE WHEN k.[type] = 5 THEN k.[value] END) WITH (src nvarchar(64) N'$.from') AS a
                        WHERE u.Used = 1 AND a.src = N'header');

        SET @missing = NULL;
        SELECT TOP (1) @missing = CONCAT(N'join ', j.Alias, N': view rpt.', j.ViewName, N' does not exist')
          FROM @join AS j WHERE j.Used = 1 AND j.Oid IS NULL ORDER BY j.N;
        IF @missing IS NOT NULL
        BEGIN
            SET @Error = LEFT(CONCAT(N'source ', @ord, N', ', @missing), 2000);
            BREAK;
        END

        INSERT INTO @key (N, K, SrcRaw, TgtRaw, Src, Tgt, SrcPrefix, Ok, AsOf)
        SELECT j.N, CAST(k.[key] AS int), a.source, a.target, sc.name, tc.name, CASE WHEN a.src = N'header' THEN N'h' ELSE N's' END,
               CASE WHEN sc.column_id IS NOT NULL AND tc.column_id IS NOT NULL AND sf.Family = tf.Family THEN 1 ELSE 0 END,
               CASE WHEN a.asOf = N'periodEnd' THEN 1 ELSE 0 END
          FROM @join AS j
         CROSS APPLY OPENJSON(j.Keys) AS k
         OUTER APPLY OPENJSON(CASE WHEN k.[type] = 5 THEN k.[value] END)
                     WITH (source nvarchar(128) N'$.source', target nvarchar(128) N'$.target', src nvarchar(64) N'$.from',
                           asOf nvarchar(20) N'$.asOf') AS a
          LEFT JOIN sys.columns AS tc ON tc.object_id = j.Oid AND tc.name = a.target
          LEFT JOIN sys.columns AS sc ON sc.name = a.source
                                     AND sc.object_id = CASE WHEN a.src IS NULL THEN @oid
                                                             WHEN a.src = N'header' THEN (SELECT h.Oid FROM @join AS h WHERE h.N = 0) END
         CROSS APPLY (SELECT CASE WHEN TYPE_NAME(sc.system_type_id) IN (N'bigint', N'int', N'smallint', N'tinyint') THEN N'int'
                                  WHEN TYPE_NAME(sc.system_type_id) IN (N'nvarchar', N'nchar', N'varchar', N'char') THEN N'text'
                                  ELSE TYPE_NAME(sc.system_type_id) END AS Family) AS sf
         CROSS APPLY (SELECT CASE WHEN TYPE_NAME(tc.system_type_id) IN (N'bigint', N'int', N'smallint', N'tinyint') THEN N'int'
                                  WHEN TYPE_NAME(tc.system_type_id) IN (N'nvarchar', N'nchar', N'varchar', N'char') THEN N'text'
                                  ELSE TYPE_NAME(tc.system_type_id) END AS Family) AS tf
         WHERE j.Used = 1 AND j.N > 0 AND ISJSON(j.Keys) = 1;

        SET @missing = NULL;
        SELECT TOP (1) @missing = CONCAT(N'join ', j.Alias, N': ',
                                         CASE WHEN k.N IS NULL THEN N'it has no keys'
                                              ELSE CONCAT(N'key ', COALESCE(k.SrcRaw, N'(not set)'), N' = ', COALESCE(k.TgtRaw, N'(not set)'),
                                                          N' cannot be applied: a column is missing or the types differ') END)
          FROM @join AS j
          LEFT JOIN @key AS k ON k.N = j.N
         WHERE j.Used = 1 AND j.N > 0 AND (k.N IS NULL OR k.Ok = 0)
         ORDER BY j.N, k.K;
        IF @missing IS NOT NULL
        BEGIN
            SET @Error = LEFT(CONCAT(N'source ', @ord, N', ', @missing), 2000);
            BREAK;
        END

        -- Потік розрахунку (форма 3) дає дозвіл рядка сам (_PermitId): історії дозволу документа в нього немає.
        IF @shape IN (4, 5, 6) AND (EXISTS (SELECT 1 FROM @key AS k WHERE k.AsOf = 1)
                           OR (ISJSON(@versions) = 1 AND EXISTS (SELECT 1 FROM OPENJSON(@versions))))
        BEGIN
            SET @Error = CONCAT(N'source ', @ord, CASE WHEN @shape = 6 THEN N': an entry of a registry' ELSE N': a permit' END, N' has no document: "permit valid at period end" and template versions do not apply');
            BREAK;
        END
        IF @shape = 3 AND EXISTS (SELECT 1 FROM @key AS k WHERE k.AsOf = 1)
        BEGIN
            SET @Error = CONCAT(N'source ', @ord, N': a calculation stream has no document permit history; "permit valid at period end" does not apply');
            BREAK;
        END
        IF @shape = 3 AND @versions IS NOT NULL AND ISJSON(@versions) = 1 AND EXISTS (SELECT 1 FROM OPENJSON(@versions))
        BEGIN
            SET @Error = CONCAT(N'source ', @ord, N': a calculation stream has no template versions');
            BREAK;
        END

        -- rpt-shared-value-once: the wide form over a year sheet gives one row a year (rpt.usp_DatasetYearSource below).
        DECLARE @oneRowAYear bit = CASE WHEN @shape = 0 AND EXISTS (SELECT 1 FROM rpt.fn_DatasetYearTables(@tpl, @sheet, @tbl)) THEN 1 ELSE 0 END;
        -- Bounds inside a year: the row of the year has only the months inside them (rpt.usp_DatasetYearSource). The editor refuses such bounds
        -- (rds.check.yearRowBounds); a data set that got them while the template was monthly goes on and counts each value once.
        -- Ключ «дозвіл, чинний на кінець періоду» ("asOf":"periodEnd", PLAN.md 14.4) — правило rpt.v_DocumentCellsByPermit:
        -- найпізніша зміна історії дозволу doc.PermitSegment з ValidFrom <= останнього дня місяця (вʼюха «місяць — рядок»:
        -- місяць рядка; інакше — кінець періоду документа doc.Period.PeriodEnd), а без історії — значення ключа як записано.
        -- Код колонки дозволу — назва ключа без суфікса _Id; історія рядка шукається за документом, аркушем, таблицею,
        -- RowKey і копією аркуша, історія шапки — за документом і полем. Лише читає doc.PermitSegment; архіву не чіпає.
        -- F309: both rules stand in 05-rpt-views.sql, beside those of the standard views: rpt.fn_PermitChangeByCode (a move that renamed the column or its
        -- table) and rpt.fn_MonthOfRowByCode (a year sheet with its months in rows; other templates do not ask for it).
        -- ISNULL, not COALESCE: that one looks for the permit and the day twice.
        DECLARE @place nvarchar(1000) = CONCAT(N'N''', REPLACE(@tpl, N'''', N''''''), N''', s.[_TemplateVersion], N''', REPLACE(@sheet, N'''', N''''''), N''', N''',
                                               REPLACE(@tbl, N'''', N''''''), N'''');
        DECLARE @rowMonths bit = CASE WHEN EXISTS (SELECT 1 FROM rpt.fn_TablesOfName(@tpl, @sheet, @tbl) AS o
                                                     JOIN cfg.RowDef AS rd ON rd.TableDefId = o.TableDefId AND rd.MonthNumber IS NOT NULL
                                                    WHERE o.YearLayoutKind = 3) THEN 1 ELSE 0 END;
        DECLARE @asOfDate nvarchar(max) = CONCAT(
            CASE WHEN @shape IN (1, 2) THEN N'CASE WHEN s.[_Month] BETWEEN 1 AND 12 THEN EOMONTH(DATEFROMPARTS(s.[_PeriodKey] / 100, s.[_Month], 1)) ELSE ' ELSE N'' END,
            CASE WHEN @rowMonths = 1 THEN N'ISNULL((SELECT rm.PeriodEnd FROM rpt.fn_MonthOfRowByCode(s.[_ProjectId], ' + @place
                                          + N', s.[_RowKey], s.[_SheetCopyOrdinal], s.[_PeriodKey]) AS rm), ' ELSE N'' END,
            REPLACE(N'ISNULL((SELECT TOP (1) gp.PeriodEnd FROM doc.Period AS gp WHERE gp.ProjectId = s.[_ProjectId] AND gp.PeriodKey = s.[_PeriodKey]), '
                    + N'CASE WHEN s.[_PeriodKey] % 100 BETWEEN 1 AND 12 THEN EOMONTH(DATEFROMPARTS(s.[_PeriodKey] / 100, s.[_PeriodKey] % 100, 1)) END)',
                    -- A year row (rpt-shared-value-once): the last month that has a value in it.
                    N's.[_PeriodKey]', CASE WHEN @oneRowAYear = 1 THEN N's.[_ValuePeriodKey]' ELSE N's.[_PeriodKey]' END),
            CASE WHEN @rowMonths = 1 THEN N')' ELSE N'' END,
            CASE WHEN @shape IN (1, 2) THEN N' END' ELSE N'' END);
        DECLARE @keyExpr TABLE (N int NOT NULL, K int NOT NULL, Expr nvarchar(max) NOT NULL, PRIMARY KEY (N, K));
        DELETE FROM @keyExpr;
        INSERT INTO @keyExpr (N, K, Expr)
        SELECT k.N, k.K,
               CASE WHEN k.AsOf = 0 THEN k.SrcPrefix + N'.' + QUOTENAME(k.Src)
                    WHEN k.SrcPrefix = N'h'
                    THEN CONCAT(N'ISNULL((SELECT TOP (1) g.RegistryEntryId FROM doc.PermitSegment AS g',
                                N' JOIN cfg.HeaderFieldDef AS gf ON gf.Id = g.HeaderFieldDefId AND gf.Code = N''', REPLACE(c.Code, N'''', N''''''), N'''',
                                N' WHERE g.DocumentId = s.[_DocumentId] AND g.ValidFrom <= ', @asOfDate,
                                N' ORDER BY g.ValidFrom DESC), h.', QUOTENAME(k.Src), N')')
                    ELSE CONCAT(N'ISNULL((SELECT g.RegistryEntryId FROM rpt.fn_PermitChangeByCode(s.[_ProjectId], s.[_DocumentId], ', @place,
                                N', N''', REPLACE(c.Code, N'''', N''''''), N''', s.[_RowKey], s.[_SheetCopyOrdinal], ', @asOfDate,
                                N') AS g), COALESCE(s.', QUOTENAME(k.Src),
                                -- «Місяць — рядок»: немісячна колонка дозволу є лише в рядку _Month = 0, тож у місячному рядку
                                -- базовий дозвіл (до першої зміни історії) береться з того самого рядка широкої вʼюхи — вона
                                -- приєднана ОДИН раз як bw (@baseJoin нижче), а не шукається на кожен рядок.
                                CASE WHEN @shape = 1 THEN N', bw.' + QUOTENAME(k.Src) ELSE N', NULL' END,
                                N'))') END
          FROM @key AS k
         CROSS APPLY (SELECT CASE WHEN k.Src LIKE N'%[_]Id' THEN LEFT(k.Src, LEN(k.Src) - 3) ELSE k.Src END AS Code) AS c
         WHERE k.Ok = 1;

        UPDATE j
           SET OnSql = CASE WHEN j.N = 0 THEN N'h.[_DocumentId] = s.[_DocumentId]'
                            ELSE CASE WHEN j.SameDoc = 1
                                      THEN j.Prefix + N'.[_DocumentId] = s.[_DocumentId] AND ' + j.Prefix + N'.[_PeriodKey] = s.[_PeriodKey] AND '
                                      ELSE N'' END
                                 + STUFF((SELECT N' AND ' + j.Prefix + N'.' + QUOTENAME(k.Tgt) + N' = ' + e.Expr
                                            FROM @key AS k
                                            JOIN @keyExpr AS e ON e.N = k.N AND e.K = k.K
                                           WHERE k.N = j.N
                                           ORDER BY k.K
                                             FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 5, N'') END
          FROM @join AS j
         WHERE j.Used = 1;
        -- Базовий рядок широкої вʼюхи для ключа «на кінець місяця» у джерелі «місяць — рядок»: вʼюха _m множить рядок широкої
        -- на місяці й _RowId не змінює, тож це зʼєднання наборів один-до-одного за рядком, а не пошук на кожен рядок.
        SET @baseJoin = CASE WHEN @shape = 1 AND EXISTS (SELECT 1 FROM @key AS k WHERE k.Ok = 1 AND k.AsOf = 1 AND k.SrcPrefix = N's')
                             THEN CONCAT(N' LEFT JOIN rpt.', QUOTENAME(rpt.fn_DatasetSourceView(@tpl, @sheet, @tbl, 0)),
                                         N' AS bw ON bw.[_RowId] = s.[_RowId]')
                             -- The permit of the row; a deleted one is not in its view, so its rows go with it.
                             WHEN @shape = 5 THEN CONCAT(N' JOIN rpt.', QUOTENAME(@baseFrom), N' AS own ON own.[_EntryId] = s.[_PermitId]')
                             ELSE N'' END;
        SET @joinSql = @baseJoin
                     + COALESCE((SELECT N' LEFT JOIN rpt.' + QUOTENAME(j.ViewName) + N' AS ' + j.Prefix + N' ON ' + j.OnSql
                                   FROM @join AS j
                                  WHERE j.Used = 1
                                  ORDER BY j.N
                                    FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'');

        -- Колонки набору: кожна — вираз за видом мапінгу; без рядка мапінгу — NULL типу колонки.
        DECLARE @expr TABLE (Ordinal int NOT NULL PRIMARY KEY, Code sysname NOT NULL, Expr nvarchar(max) NULL, Problem nvarchar(400) NULL);
        DELETE FROM @expr;
        INSERT INTO @expr (Ordinal, Code, Expr, Problem)
        SELECT c.Ordinal, c.Code,
               CASE COALESCE(m.Kind, 2)
                    WHEN 0 THEN CASE WHEN sc.column_id IS NULL THEN NULL
                                     WHEN TYPE_NAME(sc.system_type_id) = k.TypeName AND sc.max_length = k.MaxLength
                                          AND sc.[precision] = k.[Precision] AND sc.scale = k.Scale
                                     THEN o.Prefix + N'.' + QUOTENAME(sc.name)
                                     ELSE N'TRY_CAST(' + o.Prefix + N'.' + QUOTENAME(sc.name) + N' AS ' + k.Sql + N')' END
                    WHEN 1 THEN CASE WHEN JSON_VALUE(m.ArgsJson, N'$.value') IS NULL THEN NULL
                                     ELSE N'TRY_CAST(N''' + REPLACE(JSON_VALUE(m.ArgsJson, N'$.value'), N'''', N'''''') + N''' AS ' + k.Sql + N')' END
                    WHEN 2 THEN N'CAST(NULL AS ' + k.Sql + N')'
                    -- Перша непорожня: усі названі колонки мають існувати. Кожна зводиться до типу колонки набору ОКРЕМО —
                    -- COALESCE різнотипних колонок сам обрав би «старший» тип і впав би на тексті поруч із числом. NULL у
                    -- кінці — щоб COALESCE мав два аргументи й тоді, коли колонка одна.
                    WHEN 3 THEN CASE WHEN (SELECT COUNT(*) FROM OPENJSON(m.ArgsJson, N'$.columns')) > 0
                                      AND (SELECT COUNT(*) FROM OPENJSON(m.ArgsJson, N'$.columns'))
                                        = (SELECT COUNT(*) FROM OPENJSON(m.ArgsJson, N'$.columns') AS j
                                             JOIN sys.columns AS fc ON fc.object_id = o.Oid AND fc.name = j.[value])
                                     THEN N'COALESCE('
                                          + (SELECT N'TRY_CAST(' + o.Prefix + N'.' + QUOTENAME(fc.name) + N' AS ' + k.Sql + N'), '
                                               FROM OPENJSON(m.ArgsJson, N'$.columns') AS j
                                               JOIN sys.columns AS fc ON fc.object_id = o.Oid AND fc.name = j.[value]
                                              ORDER BY CAST(j.[key] AS int)
                                                FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)')
                                          + N'NULL)' END
                    -- Потік розрахунку (форма 3): лише рік, місяць і період — решти службових значень у нього немає.
                    WHEN 4 THEN CASE WHEN @shape >= 4 THEN NULL   -- F399: a permit and an entry have none of them
                                     WHEN @shape = 3 AND COALESCE(JSON_VALUE(m.ArgsJson, N'$.service'), N'') NOT IN (N'year', N'month', N'periodKey')
                                     THEN NULL ELSE
                                N'TRY_CAST(' + CASE JSON_VALUE(m.ArgsJson, N'$.service')
                                                    WHEN N'year' THEN N's.[_PeriodKey] / 100'
                                                    WHEN N'month' THEN CASE WHEN @shape IN (1, 2) THEN N'CASE WHEN s.[_Month] BETWEEN 1 AND 12 THEN s.[_Month] ELSE 0 END'   -- рядок немісячних колонок (_Month = 0) — власне відро 0, а не місяць періоду: інакше він дублює місячний рядок
                                                                                   WHEN @shape = 3 THEN N's.[_PeriodKey] % 100'
                                                                                   -- The month the period begins in: 2 is February, but also the second quarter.
                                                                                   ELSE N'COALESCE((SELECT TOP (1) MONTH(mp.PeriodStart) FROM doc.Period AS mp WHERE mp.ProjectId = s.[_ProjectId] AND mp.PeriodKey = s.[_PeriodKey]), s.[_PeriodKey] % 100)' END
                                                    WHEN N'periodKey' THEN N's.[_PeriodKey]'
                                                    WHEN N'projectCode' THEN N's.[_ProjectCode]'
                                                    WHEN N'templateVersion' THEN N's.[_TemplateVersion]'
                                                    WHEN N'sheetDisplayName' THEN N's.[_SheetDisplayName]'
                                                    WHEN N'rowKey' THEN N's.[_RowKey]' END + N' AS ' + k.Sql + N')' END
               END,
               CASE COALESCE(m.Kind, 2)
                    WHEN 0 THEN CONCAT(N'source column ', COALESCE(JSON_VALUE(m.ArgsJson, N'$.column'), N'(not set)'),
                                       N' of join ' + JSON_VALUE(m.ArgsJson, N'$.join'))
                    WHEN 1 THEN N'constant value is not set'
                    WHEN 3 THEN CONCAT(N'one of the first-non-empty columns', N' of join ' + JSON_VALUE(m.ArgsJson, N'$.join'))
                    WHEN 4 THEN CONCAT(N'service value ', COALESCE(JSON_VALUE(m.ArgsJson, N'$.service'), N'(not set)'))
                    ELSE N'map kind' END
          FROM cfg.ReportDatasetColumn AS c
          JOIN @kind AS k ON k.Kind = c.Kind
          LEFT JOIN cfg.ReportDatasetMap AS m ON m.ColumnId = c.Id AND m.SourceId = @sid
          LEFT JOIN @join AS jn ON jn.Used = 1 AND jn.Alias = JSON_VALUE(m.ArgsJson, N'$.join')
         CROSS APPLY (SELECT CASE WHEN JSON_VALUE(m.ArgsJson, N'$.join') IS NULL THEN @oid ELSE jn.Oid END AS Oid,
                             CASE WHEN JSON_VALUE(m.ArgsJson, N'$.join') IS NULL THEN CAST(N's' AS sysname) ELSE jn.Prefix END AS Prefix) AS o
          LEFT JOIN sys.columns AS sc ON m.Kind = 0 AND sc.object_id = o.Oid AND sc.name = JSON_VALUE(m.ArgsJson, N'$.column')
         WHERE c.RevisionId = @RevisionId;

        SELECT TOP (1) @missing = CONCAT(N'column ', e.Code, N': ', e.Problem) FROM @expr AS e WHERE e.Expr IS NULL ORDER BY e.Ordinal;
        IF @@ROWCOUNT > 0
        BEGIN
            SET @Error = LEFT(CONCAT(N'source ', @ord, N' (rpt.', @view, N'), ', @missing, N' is missing'), 2000);
            BREAK;
        END
        SET @colList = STUFF((SELECT N', ' + e.Expr + N' AS ' + QUOTENAME(e.Code)
                                FROM @expr AS e
                               ORDER BY e.Ordinal
                                 FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');

        -- Межа періодів. _PeriodKey = рік × 100 + місяць. Потік розрахунку (форма 3) — як широка вʼюха: місяць рядка = _PeriodKey.
        SET @where = @inForce;
        IF @oneRowAYear = 1
        BEGIN
            -- The row of a year stands under the first month of the year: bounds "April to December" must not drop it with all its months. Which months
            -- count, and that a month of a monthly version or of a copy lies inside the bounds, is decided inside the source (rpt.usp_DatasetYearSource).
            IF @from IS NOT NULL SET @where += CONCAT(N' AND s.[_PeriodKey] >= ', @from / 100 * 100 + 1);
            IF @to IS NOT NULL SET @where += CONCAT(N' AND s.[_PeriodKey] <= ', @to / 100 * 100 + 12);
        END
        ELSE IF @shape IN (0, 3, 4, 5, 6)
        BEGIN
            IF @from IS NOT NULL SET @where += CONCAT(N' AND s.[_PeriodKey] >= ', @from);
            IF @to IS NOT NULL SET @where += CONCAT(N' AND s.[_PeriodKey] <= ', @to);
        END
        ELSE
        BEGIN
            -- Місяць рядка: _Month 1–12 — рік періоду й цей місяць; рядок немісячних колонок (_Month = 0) — сам період.
            IF @from IS NOT NULL SET @where += CONCAT(N' AND s.[_PeriodKey] >= ', @from / 100 * 100 + 1);
            IF @to IS NOT NULL SET @where += CONCAT(N' AND s.[_PeriodKey] <= ', @to / 100 * 100 + 12);
            IF @from IS NOT NULL OR @to IS NOT NULL
                SET @where += CONCAT(N' AND CASE WHEN s.[_Month] BETWEEN 1 AND 12 THEN s.[_PeriodKey] / 100 * 100 + s.[_Month] ELSE s.[_PeriodKey] END BETWEEN ',
                                     COALESCE(@from, 0), N' AND ', COALESCE(@to, 999912));
        END

        IF @versions IS NOT NULL AND ISJSON(@versions) = 1 AND EXISTS (SELECT 1 FROM OPENJSON(@versions))
        BEGIN
            SET @part = STUFF((SELECT N', N''' + REPLACE(j.[value], N'''', N'''''') + N''''
                                 FROM OPENJSON(@versions) AS j
                                ORDER BY CAST(j.[key] AS int)
                                  FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');
            SET @where += N' AND s.[_TemplateVersion] IN (' + @part + N')';
        END

        -- Відбір рядків: [{"column":"Kind","op":"eq|in|notEmpty","values":["A"]}].
        IF @filter IS NOT NULL AND ISJSON(@filter) = 1
        BEGIN
            SET @missing = NULL;
            SELECT TOP (1) @missing = COALESCE(f.col, N'(not set)')
              FROM OPENJSON(@filter) WITH (col nvarchar(128) N'$.column', op nvarchar(16) N'$.op') AS f
             WHERE NOT EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = @oid AND c.name = f.col)
                OR f.op IS NULL OR f.op NOT IN (N'eq', N'in', N'notEmpty');
            IF @missing IS NOT NULL
            BEGIN
                SET @Error = LEFT(CONCAT(N'source ', @ord, N' (rpt.', @view, N'): row filter on ', @missing, N' cannot be applied'), 2000);
                BREAK;
            END
            SET @part = (SELECT CASE WHEN f.op = N'notEmpty' THEN N' AND s.' + QUOTENAME(c.name) + N' IS NOT NULL'
                                     ELSE N' AND s.' + QUOTENAME(c.name) + N' IN (' + COALESCE(vl.List, N'NULL') + N')' END
                           FROM OPENJSON(@filter) WITH (col nvarchar(128) N'$.column', op nvarchar(16) N'$.op',
                                                        vals nvarchar(max) N'$.values' AS JSON) AS f
                           JOIN sys.columns AS c ON c.object_id = @oid AND c.name = f.col
                          OUTER APPLY (SELECT STUFF((SELECT N', N''' + REPLACE(v.[value], N'''', N'''''') + N''''
                                                       FROM OPENJSON(f.vals) AS v
                                                      ORDER BY CAST(v.[key] AS int)
                                                        FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS List) AS vl
                            FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
            SET @where += COALESCE(@part, N'');
        END

        -- _PermitSource (PLAN.md, 14.8): звідки джерело бере дозвіл — 'header' (ключ приєднання дозволу з шапки
        -- документа) чи 'row' (з рядка); NULL — приєднання дозволу в джерела немає. Константа гілки, як _SourceOrdinal.
        DECLARE @permitSource nvarchar(10);
        SET @permitSource = NULL;
        IF @joins IS NOT NULL AND ISJSON(@joins) = 1
            SELECT TOP (1) @permitSource = CASE WHEN EXISTS (
                       SELECT 1 FROM OPENJSON(j.[value], N'$.keys') AS k
                        WHERE k.[type] = 5 AND JSON_VALUE(k.[value], N'$.from') = N'header') THEN N'header' ELSE N'row' END
              FROM OPENJSON(@joins) AS j
             WHERE j.[type] = 5 AND JSON_VALUE(j.[value], N'$.kind') IN (N'0', N'1')
             ORDER BY CAST(j.[key] AS int);

        -- What the branch reads: the stable view, or its text with one row a year. A joined table of the same document is a year sheet too,
        -- and its first row would lack the other months in the same way.
        DECLARE @srcText nvarchar(max) = N'rpt.' + QUOTENAME(@view);
        IF @oneRowAYear = 1
        BEGIN
            DECLARE @used nvarchar(max) = CONCAT(@colList, N' ', @joinSql, N' ', @where), @yearSql nvarchar(max);
            EXEC rpt.usp_DatasetYearSource @tpl, @sheet, @tbl, @oid, N's', @used, @from, @to, @yearSql OUTPUT;
            SET @srcText = @yearSql;

            -- The status of the row: the lowest of the months that gave it a value, those of the joined tables of the document among them.
            DECLARE @statuses nvarchar(max) = N'(s.[_ValueStatus])';
            DECLARE @jn int, @jSheet nvarchar(100), @jTable nvarchar(100), @jView sysname, @jOid int, @jPrefix sysname;
            SET @jn = 0;
            WHILE 1 = 1
            BEGIN
                SELECT TOP (1) @jn = j.N, @jView = j.ViewName, @jOid = j.Oid, @jPrefix = j.Prefix,
                       @jSheet = j.SheetCode, @jTable = j.TableCode
                  FROM @join AS j WHERE j.Used = 1 AND j.SameDoc = 1 AND j.N > @jn ORDER BY j.N;
                IF @@ROWCOUNT = 0
                    BREAK;
                IF EXISTS (SELECT 1 FROM rpt.fn_DatasetYearTables(@tpl, @jSheet, @jTable))
                BEGIN
                    EXEC rpt.usp_DatasetYearSource @tpl, @jSheet, @jTable, @jOid, @jPrefix, @used, @from, @to, @yearSql OUTPUT;
                    SET @joinSql = REPLACE(@joinSql, CONCAT(N'rpt.', QUOTENAME(@jView), N' AS ', @jPrefix, N' ON '), CONCAT(@yearSql, N' AS ', @jPrefix, N' ON '));
                    SET @statuses += N', (' + @jPrefix + N'.[_ValueStatus])';
                END
                ELSE
                    SET @statuses += N', (' + @jPrefix + N'.[_Status])';
            END
            IF @jn > 0
                SET @svcList = REPLACE(@svcList, N's.[_Status]', CONCAT(N'CAST(COALESCE((SELECT CASE MIN(CASE WHEN x.S IS NULL THEN NULL WHEN x.S = 0 THEN 0 WHEN x.S = 3 THEN 1 WHEN x.S = 1 THEN 2 ELSE 3 END)
             WHEN 0 THEN 0 WHEN 1 THEN 3 WHEN 2 THEN 1 WHEN 3 THEN 2 END FROM (VALUES ', @statuses, N') AS x (S)), s.[_Status]) AS tinyint) AS [_Status]'));
        END

        -- F60: a table with one row a year as such, this one or a joined one (rpt.fn_DatasetLateSource).
        DECLARE @lateUsed nvarchar(max) = CONCAT(@colList, N' ', @joinSql, N' ', @where), @lateN int = 0, @lateView sysname, @lateAs sysname, @lateSql nvarchar(max);
        IF @oneRowAYear = 0 AND @shape = 0
            SET @srcText = COALESCE(rpt.fn_DatasetLateSource(@tpl, @sheet, @tbl, @oid, N's', @lateUsed), @srcText);
        WHILE 1 = 1
        BEGIN
            SELECT TOP (1) @lateN = j.N, @lateView = j.ViewName, @lateAs = j.Prefix,
                   @lateSql = rpt.fn_DatasetLateSource(@tpl, j.SheetCode, j.TableCode, j.Oid, j.Prefix, @lateUsed)
              FROM @join AS j WHERE j.Used = 1 AND j.SameDoc = 1 AND j.N > @lateN ORDER BY j.N;
            IF @@ROWCOUNT = 0
                BREAK;
            IF @lateSql IS NOT NULL
                SET @joinSql = REPLACE(@joinSql, CONCAT(N'rpt.', QUOTENAME(@lateView), N' AS ', @lateAs, N' ON '), CONCAT(@lateSql, N' AS ', @lateAs, N' ON '));
        END

        SET @branch = CONCAT(
N'SELECT ', @svcList, N',
       CAST(', @ord, N' AS int) AS [_SourceOrdinal], CAST(N''', REPLACE(@tpl, N'''', N''''''), N''' AS nvarchar(100)) AS [_SourceTemplate], CAST(N''',
            -- Потік розрахунку: шаблону немає (_SourceTemplate порожній), _SourceTable — код потоку.
            REPLACE(CASE @shape WHEN 3 THEN @calc WHEN 4 THEN @permitType WHEN 5 THEN CONCAT(@permitType, N'/', @permitTable) WHEN 6 THEN @permitType ELSE @tbl END, N'''', N''''''), N''' AS nvarchar(100)) AS [_SourceTable],
       CAST(', COALESCE(N'N''' + @permitSource + N'''', N'NULL'), N' AS nvarchar(10)) AS [_PermitSource],
       ', @colList,
            -- The field of the actual end is found by its registry: a permit of a type without such a field reads none of its values for it.
            CASE WHEN @hasPermit = 0 THEN N''
                 WHEN @shape IN (4, 5) THEN CONCAT(N',
       CAST(CASE WHEN ', @owner, N'.[_IsActive] = 1
                 THEN CASE WHEN ', @owner, N'.[_ValidTo] <= ', @statusDay, N'
                             OR (SELECT MAX(av.ValueDate) FROM dic.RegistryValue AS av
                                  WHERE av.RegistryEntryId = ', @owner, N'.[_EntryId]
                                    AND av.RegistryFieldDefId = (SELECT af.Id FROM cfg.RegistryFieldDef AS af WHERE af.RegistryDefId = ',
                                  (SELECT TOP (1) pt.HeaderRegistryDefId FROM cfg.PermitTypeDef AS pt WHERE pt.Code = @permitType ORDER BY pt.Id), N' AND af.SystemRole = N''permit.actualEnd'')) <= ', @statusDay, N' THEN N''Expired''
                           WHEN ', @owner, N'.[_ValidFrom] > ', @statusLastDay, N' THEN N''NotStarted'' ELSE N''Active'' END
                 ELSE N''Draft'' END AS nvarchar(10)) AS [_PermitStatus]')
                 ELSE N',
       CAST(NULL AS nvarchar(10)) AS [_PermitStatus]' END,
            -- A stream view generated before the column existed: NULL until rpt.usp_GenerateCalcSubjectViews runs.
            CASE WHEN @hasStream = 0 THEN N''
                 WHEN @shape = 3 AND EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = @oid AND c.name = N'_OutdatedReason')
                 THEN N',
       TRY_CAST(s.[_OutdatedReason] AS nvarchar(32)) AS [_OutdatedReason]'
                 ELSE N',
       CAST(NULL AS nvarchar(32)) AS [_OutdatedReason]' END, N'
  FROM ', @srcText, N' AS s', REPLACE(@joinSql, N' LEFT JOIN rpt.', N'
  LEFT JOIN rpt.'), CASE WHEN @where = N'' THEN N'' ELSE N'
 WHERE ' + STUFF(@where, 1, 5, N'') END);

        -- Запит кратності одного приєднання (rpt.usp_CheckDatasetJoin): та сама гілка — та сама межа й відбір рядків.
        IF @ord = @CheckOrdinal
            SELECT @CheckSql = CONCAT(
N'SELECT COUNT_BIG(*) AS SourceRows,
       COALESCE(SUM(CASE WHEN x.C = 0 THEN CAST(1 AS bigint) ELSE 0 END), 0) AS Unmatched,
       COALESCE(SUM(CASE WHEN x.C > 1 THEN CAST(1 AS bigint) ELSE 0 END), 0) AS Duplicated
  FROM ', @srcText, N' AS s', @baseJoin,
                (SELECT N'
  LEFT JOIN rpt.' + QUOTENAME(h.ViewName) + N' AS h ON ' + h.OnSql FROM @join AS h WHERE h.N = 0 AND h.Used = 1), N'
 OUTER APPLY (SELECT COUNT(*) AS C FROM rpt.', QUOTENAME(j.ViewName), N' AS ', j.Prefix, N' WHERE ', j.OnSql, N') AS x',
                CASE WHEN @where = N'' THEN N'' ELSE N'
 WHERE ' + STUFF(@where, 1, 5, N'') END, N';')
              FROM @join AS j
             WHERE j.N > 0 AND j.Alias = @CheckAlias;

        SET @sql += CASE WHEN @sql = N'' THEN N'' ELSE N'
UNION ALL
' END + @branch;

        FETCH NEXT FROM cur_src INTO @sid, @ord, @tpl, @sheet, @tbl, @shape, @from, @to, @versions, @filter, @joins, @calc, @base;
    END
    CLOSE cur_src;
    DEALLOCATE cur_src;

    IF @Error IS NULL
        SET @Body = @sql;
END;
GO

-- F421: why the view of a registry cannot be made for a look, in words. A lock that was not given within the time is no fault of the registry.
CREATE OR ALTER FUNCTION rpt.fn_RegistryViewHindrance (@Number int, @Message nvarchar(4000))
RETURNS nvarchar(4000)
AS
BEGIN
    RETURN N'its view cannot be made: '
         + CASE WHEN @Number IN (1222, 1205) THEN N'someone else is building it at this moment, try again in a few seconds' ELSE @Message END;
END;
GO

-- -----------------------------------------------------------------------------
-- F421: the text of a revision that is read before it is published (preview, count of a join).
-- -----------------------------------------------------------------------------
-- A registry it joins may have no view yet, and a look must not leave one: the view is made in a transaction that is rolled back before a row is read,
-- and its SELECT stands in the text in place of its name. @RowVersion - the version whose joins were allowed to this reader: another one is refused. It
-- is compared after the build, so a change saved between two statements of the build is seen as well.
-- ⚠ Two looks at one registry without a view wait for each other while its text is built, no longer than 5 s for a lock; then @Error says to try again.
CREATE OR ALTER PROCEDURE rpt.usp_BuildDatasetSelectAhead
    @RevisionId int,
    @RowVersion binary(8),
    @Body nvarchar(max) = NULL OUTPUT,
    @Error nvarchar(2000) = NULL OUTPUT,
    @CheckOrdinal int = NULL,
    @CheckAlias nvarchar(64) = NULL,
    @CheckSql nvarchar(max) = NULL OUTPUT
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;
    SET LOCK_TIMEOUT 5000;   -- of this procedure only; the names of a view that is being made are locked too
    DECLARE @ahead TABLE (N int IDENTITY(1, 1) PRIMARY KEY, Code nvarchar(100) NOT NULL, ViewName sysname NOT NULL, Sql nvarchar(max) NULL);
    DECLARE @n int = 1, @last int = 0, @code nvarchar(100), @view sysname, @sql nvarchar(max), @began bit = 0;
    BEGIN TRY
        INSERT INTO @ahead (Code, ViewName)
        SELECT m.Code, m.ViewName FROM rpt.fn_DatasetJoinedRegistries(@RevisionId, @CheckAlias) AS m ORDER BY m.Code;
        SET @last = @@ROWCOUNT;
        WHILE @n <= @last
        BEGIN
            SELECT @code = a.Code, @view = a.ViewName FROM @ahead AS a WHERE a.N = @n;
            -- One view at a time: this question waits for a session that is making the view, and the reader is told which registry it is.
            IF OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V') IS NULL
            BEGIN
                IF @began = 0
                    BEGIN TRANSACTION;
                SET @began = 1;
                EXEC rpt.usp_GenerateRegistryViews @LockTimeoutMs = 5000, @RegistryCode = @code, @Quiet = 1, @Throw = 1;
                SET @sql = OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V'));
                -- The SELECT begins on the line after the mark of the generator and ends with a semicolon.
                SET @sql = STUFF(@sql, 1, CHARINDEX(NCHAR(10), @sql, CHARINDEX(N'-- ECR registry view', @sql)), N'');
                UPDATE @ahead SET Sql = LEFT(@sql, LEN(@sql) - CHARINDEX(N';', REVERSE(@sql))) WHERE N = @n;
            END
            SET @n += 1;
        END
        SET @code = NULL;
        EXEC rpt.usp_BuildDatasetSelect @RevisionId = @RevisionId, @Body = @Body OUTPUT, @Error = @Error OUTPUT,
             @CheckOrdinal = @CheckOrdinal, @CheckAlias = @CheckAlias, @CheckSql = @CheckSql OUTPUT;
        IF @began = 1
            ROLLBACK TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @began = 1 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        IF @code IS NULL AND ERROR_NUMBER() NOT IN (1222, 1205)
            THROW;
        SET @Error = LEFT(CONCAT(N'registry ' + @code + N': ', rpt.fn_RegistryViewHindrance(ERROR_NUMBER(), ERROR_MESSAGE())), 2000);
    END CATCH
    SELECT @Body = REPLACE(@Body, N' rpt.' + QUOTENAME(a.ViewName) + N' AS ', N' (' + a.Sql + N') AS '),
           @CheckSql = REPLACE(@CheckSql, N' rpt.' + QUOTENAME(a.ViewName) + N' AS ', N' (' + a.Sql + N') AS ')
      FROM @ahead AS a WHERE a.Sql IS NOT NULL;

    IF @RowVersion IS NOT NULL AND NOT EXISTS (SELECT 1 FROM cfg.ReportDatasetRevision AS r WHERE r.Id = @RevisionId AND r.RowVersion = @RowVersion)
        THROW 50438, N'The revision of the report dataset was changed after it was read [ECR-RDS-0409 draftChanged].', 1;
END;
GO
-- -----------------------------------------------------------------------------
-- Вʼюха джерела «факт за дозволом» (PLAN.md 14.4): rpt.<стабільна вʼюха таблиці>_p.
-- -----------------------------------------------------------------------------
-- Рядок = (числова комірка таблиці, дозвіл, якому зараховано її значення) з rpt.v_DocumentCellsByPermit: місяць, поділений
-- між дозволами, дає рядок на частину; SUM(Value) у межах комірки = значення комірки. Службові колонки — ті самі, що у
-- вʼюхи «місяць — рядок» (_Month = номер місяця колонки, 0 — колонка без місяця); проєкт, документ, період, рядок, стан і
-- архівність — із самого факту (фільтри звіту проштовхуються в нього), номер рядка, версія шаблону, назва копії аркуша й
-- режим погодження — зі стабільної вʼюхи таблиці: рядок із тим самим RowKey того самого документа, копії аркуша й року
-- (спершу той самий період і рядок — за Q-17 місячні комірки можуть лежати в рядку іншого періоду). Колонки факту:
-- ColumnCode, Permit_Id, PermitCode, PermitSource ('row' | 'header'), IsPart, PartNo, DayFrom, DayTo, Value, IsCalculated.
-- Лише читає; архівні рядки приходять із архівної гілки rpt.v_DocumentCellsByPermit, сама процедура arc.* не чіпає.
-- Стабільної вʼюхи таблиці немає або імʼя зайняте чужим обʼєктом — нічого не створює (@Action = Skipped).
CREATE OR ALTER PROCEDURE rpt.usp_GeneratePermitFactView
    @TemplateCode nvarchar(100),
    @SheetCode nvarchar(100),
    @TableCode nvarchar(100),
    @Action nvarchar(16) OUTPUT
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @marker nvarchar(60) = N'-- ECR report dataset permit fact';
    DECLARE @wide sysname = rpt.fn_DatasetSourceView(@TemplateCode, @SheetCode, @TableCode, 0);
    DECLARE @view sysname = rpt.fn_DatasetSourceView(@TemplateCode, @SheetCode, @TableCode, 2);
    DECLARE @wid int = OBJECT_ID(N'rpt.' + QUOTENAME(@wide), N'V');
    DECLARE @vid int = OBJECT_ID(N'rpt.' + QUOTENAME(@view));
    DECLARE @existing nvarchar(max) = OBJECT_DEFINITION(@vid), @sql nvarchar(max);
    SET @Action = N'Skipped';
    IF @wid IS NULL OR (@vid IS NOT NULL AND CHARINDEX(@marker, COALESCE(@existing, N'')) = 0)
        RETURN;
    -- Стабільна вʼюха без службових колонок, з яких беруться номер рядка й копія аркуша, джерелом факту бути не може.
    IF (SELECT COUNT(*) FROM sys.columns AS c WHERE c.object_id = @wid
         AND c.name IN (N'_DocumentId', N'_PeriodKey', N'_RowId', N'_RowKey', N'_RowOrdinal', N'_TemplateVersion', N'_SheetCopyOrdinal',
                        N'_SheetDisplayName', N'_WorkflowMode', N'_RecalculatedAfterSubmission')) < 10
        RETURN;
    -- F161: the columns of the fixed row, those the table view has, behind the others.
    DECLARE @rowOwn nvarchar(max), @rowAll nvarchar(max);
    SELECT @rowOwn = COALESCE((SELECT N', x.' + QUOTENAME(c.name) FROM sys.columns AS c
                                WHERE c.object_id = @wid AND (c.name IN (N'_RowParentKey', N'_RowMonth', N'_RowKind') OR c.name LIKE N'[_]RowName[_]%' OR c.name LIKE N'[_]SheetName[_]%')
                                ORDER BY c.column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N''),
           @rowAll = COALESCE((SELECT N',
       COALESCE(w.' + QUOTENAME(c.name) + N', o.' + QUOTENAME(c.name) + N') AS ' + QUOTENAME(c.name) FROM sys.columns AS c
                                WHERE c.object_id = @wid AND (c.name IN (N'_RowParentKey', N'_RowMonth', N'_RowKind') OR c.name LIKE N'[_]RowName[_]%' OR c.name LIKE N'[_]SheetName[_]%')
                                ORDER BY c.column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'');

    -- F326: the table view has the rows of the table under its other codes too (rpt.fn_TablesOfName), but the numbers come under the code of their version.
    -- They are written out, not asked for: with one code the text stays as it was, and a filter by the code goes on reaching the cells.
    DECLARE @place nvarchar(max) = CONCAT(N'f.SheetCode = N''', REPLACE(@SheetCode, N'''', N''''''), N''' AND f.TableCode = N''', REPLACE(@TableCode, N'''', N''''''), N'''');
    DECLARE @others nvarchar(max) = (SELECT CONCAT(N' OR (f.SheetCode = N''', REPLACE(k.SheetCode, N'''', N''''''), N''' AND f.TableCode = N''', REPLACE(k.TableCode, N'''', N''''''), N'''',
                                                   CASE WHEN k.ProjectId <> 0 THEN CONCAT(N' AND f.ProjectId = ', k.ProjectId) END, N')')
                                       FROM (SELECT DISTINCT o.ProjectId, o.SheetCode, o.TableCode FROM rpt.fn_TablesOfName(@TemplateCode, @SheetCode, @TableCode) AS o WHERE o.IsNamed = 0) AS k
                                      ORDER BY k.SheetCode, k.TableCode, k.ProjectId FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
    IF @others IS NOT NULL
        SET @place = CONCAT(N'((', @place, N')', @others, N')');

    SET @sql = CONCAT(N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@view), N'
AS
', @marker, N': template ', REPLACE(REPLACE(@TemplateCode, NCHAR(13), N' '), NCHAR(10), N' '), N', sheet ',
        REPLACE(REPLACE(@SheetCode, NCHAR(13), N' '), NCHAR(10), N' '), N', table ', REPLACE(REPLACE(@TableCode, NCHAR(13), N' '), NCHAR(10), N' '), N'. Do not edit by hand.
SELECT f.ProjectId AS [_ProjectId], f.ProjectCode AS [_ProjectCode], f.DocumentId AS [_DocumentId], f.DocumentKey AS [_DocumentKey],
       f.PeriodKey AS [_PeriodKey], CAST(COALESCE(f.MonthNumber, 0) AS tinyint) AS [_Month], f.Status AS [_Status],
       f.RowId AS [_RowId], f.RowKey AS [_RowKey], COALESCE(w.[_RowOrdinal], o.[_RowOrdinal]) AS [_RowOrdinal],
       COALESCE(w.[_TemplateVersion], o.[_TemplateVersion]) AS [_TemplateVersion],
       f.ColumnCode, f.PermitId AS [Permit_Id], f.PermitCode, f.PermitSource, f.IsPart, f.PartNo, f.DayFrom, f.DayTo,
       f.ValueNumeric AS [Value], f.IsCalculated,
       f.SheetCopyOrdinal AS [_SheetCopyOrdinal], COALESCE(w.[_SheetDisplayName], o.[_SheetDisplayName]) AS [_SheetDisplayName],
       f.IsArchived AS [_IsArchived], COALESCE(w.[_WorkflowMode], o.[_WorkflowMode]) AS [_WorkflowMode],
       COALESCE(w.[_RecalculatedAfterSubmission], o.[_RecalculatedAfterSubmission]) AS [_RecalculatedAfterSubmission]', @rowAll, N'
  FROM rpt.v_DocumentCellsByPermit AS f
  -- Row service columns: one set join by row id; the per-row lookup below runs only for a cell whose own row is not in the table view.
  LEFT JOIN rpt.', QUOTENAME(@wide), N' AS w ON w.[_RowId] = f.RowId
 OUTER APPLY (SELECT TOP (1) x.[_RowId], x.[_RowOrdinal], x.[_TemplateVersion], x.[_SheetDisplayName], x.[_WorkflowMode],
                     x.[_RecalculatedAfterSubmission]', @rowOwn, N'
                FROM rpt.', QUOTENAME(@wide), N' AS x
               WHERE w.[_RowId] IS NULL
                 AND x.[_DocumentId] = f.DocumentId AND x.[_RowKey] = f.RowKey AND x.[_SheetCopyOrdinal] = f.SheetCopyOrdinal
                 AND x.[_PeriodKey] / 100 = f.PeriodKey / 100
               ORDER BY x.[_PeriodKey] DESC) AS o
 WHERE (w.[_RowId] IS NOT NULL OR o.[_RowId] IS NOT NULL)
   AND ', @place, N';');

    IF @existing IS NOT NULL
       AND SUBSTRING(@existing, CHARINDEX(@marker, @existing), LEN(@existing)) COLLATE Latin1_General_BIN2
           = SUBSTRING(@sql, CHARINDEX(@marker, @sql), LEN(@sql)) COLLATE Latin1_General_BIN2
    BEGIN
        SET @Action = N'Unchanged';
        RETURN;
    END
    SET @Action = CASE WHEN @existing IS NULL THEN N'Created' ELSE N'Altered' END;
    EXEC sys.sp_executesql @sql;
END;
GO


-- -----------------------------------------------------------------------------
-- Генератор вʼюх rpt.ds_<Код> за діючими (опублікованими) редакціями.
-- -----------------------------------------------------------------------------
-- @DatasetId = NULL — усі діючі набори. Результат — рядок на набір: ViewName, Action, Warning.
--   Created / Altered / Unchanged — як у генераторів стабільних вʼюх (однаковий текст не переписується);
--   Kept     — опис не збирається (джерела чи колонки немає) або DDL упав: вʼюха лишається ПОПЕРЕДНЬОЮ, причина у Warning;
--   Blocked  — імʼя rpt.ds_<Код> зайняте обʼєктом, якого генератор не створював;
--   Busy     — читачі тримали вʼюху довше @DdlLockTimeoutMs (1222) або дедлок (1205): повторити пізніше.
-- Процедура НЕ кидає помилку через один набір: решта наборів генерується, стан бачить картка reportdatasets.
-- Замок sp_getapplock на набір: дві одночасні генерації того самого набору не перетинаються.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateDatasetViews
    @DatasetId int = NULL,
    @DdlLockTimeoutMs int = NULL,
    @LockTimeoutMs int = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;   -- помилка DDL одного набору не має рвати решту: її ловить CATCH і пише рядок Kept

    DECLARE @ddlWait int = COALESCE(@DdlLockTimeoutMs, 5000), @lockWait int = COALESCE(@LockTimeoutMs, 30000);
    IF @ddlWait < 1 OR @lockWait < 0
        THROW 50434, N'rpt.usp_GenerateDatasetViews: @DdlLockTimeoutMs має бути додатним, @LockTimeoutMs — невідʼємним.', 1;
    DECLARE @ddlWrap nvarchar(200) = N'SET LOCK_TIMEOUT ' + CAST(@ddlWait AS nvarchar(10)) + N'; EXEC sys.sp_executesql @d;';

    DECLARE @result TABLE (ViewName sysname NOT NULL, Action nvarchar(16) NOT NULL, Warning nvarchar(2000) NULL);
    DECLARE @marker nvarchar(60) = N'-- ECR report dataset';
    DECLARE @id int, @code nvarchar(100), @rev int, @revNo int, @view sysname, @body nvarchar(max), @err nvarchar(2000),
            @sql nvarchar(max), @existing nvarchar(max), @objType char(2), @pos int, @lockRes nvarchar(255), @lockRc int;

    -- Джерела форми «факт за дозволом» читають rpt.<вʼюха>_p: вона має бути (і бути свіжою) до складання набору.
    DECLARE @pfTpl nvarchar(100), @pfSheet nvarchar(100), @pfTbl nvarchar(100), @pfAction nvarchar(16);
    DECLARE cur_pf CURSOR LOCAL STATIC FOR
        SELECT DISTINCT s.TemplateCode, s.SheetCode, s.TableCode
          FROM cfg.ReportDataset AS d
          JOIN cfg.ReportDatasetRevision AS r ON r.DatasetId = d.Id AND r.Status = 1
          JOIN cfg.ReportDatasetSource AS s ON s.RevisionId = r.Id AND s.Shape = 2
         WHERE d.IsActive = 1 AND (@DatasetId IS NULL OR d.Id = @DatasetId);
    OPEN cur_pf;
    FETCH NEXT FROM cur_pf INTO @pfTpl, @pfSheet, @pfTbl;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        BEGIN TRY
            EXEC rpt.usp_GeneratePermitFactView @TemplateCode = @pfTpl, @SheetCode = @pfSheet, @TableCode = @pfTbl, @Action = @pfAction OUTPUT;
        END TRY
        BEGIN CATCH
            -- Не створилась — набір нижче дістане звичайне «view does not exist» і лишиться на попередній редакції.
            IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        END CATCH
        FETCH NEXT FROM cur_pf INTO @pfTpl, @pfSheet, @pfTbl;
    END
    CLOSE cur_pf;
    DEALLOCATE cur_pf;

    -- F421: a registry a published revision joins gets its view here, not at a look or a check of the draft.
    DECLARE @regCode nvarchar(100);
    DECLARE cur_reg CURSOR LOCAL STATIC FOR
        SELECT DISTINCT m.Code
          FROM cfg.ReportDataset AS d
          JOIN cfg.ReportDatasetRevision AS r ON r.DatasetId = d.Id AND r.Status = 1
         CROSS APPLY rpt.fn_DatasetRegistriesWithoutView(r.Id, NULL) AS m
         WHERE d.IsActive = 1 AND (@DatasetId IS NULL OR d.Id = @DatasetId);
    OPEN cur_reg;
    FETCH NEXT FROM cur_reg INTO @regCode;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        -- Not made - the dataset below says that the view does not exist, and the next run tries again.
        EXEC rpt.usp_GenerateRegistryViews @DdlLockTimeoutMs = @ddlWait, @LockTimeoutMs = @lockWait, @RegistryCode = @regCode, @Quiet = 1;
        FETCH NEXT FROM cur_reg INTO @regCode;
    END
    CLOSE cur_reg;
    DEALLOCATE cur_reg;

    DECLARE cur_ds CURSOR LOCAL STATIC FOR
        SELECT d.Id, d.Code, r.Id, r.Revision
          FROM cfg.ReportDataset AS d
          JOIN cfg.ReportDatasetRevision AS r ON r.DatasetId = d.Id AND r.Status = 1
         WHERE d.IsActive = 1 AND (@DatasetId IS NULL OR d.Id = @DatasetId)
         ORDER BY d.Code;
    OPEN cur_ds;
    FETCH NEXT FROM cur_ds INTO @id, @code, @rev, @revNo;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @view = CAST(N'ds_' + @code AS sysname);
        SET @lockRes = CONCAT(N'ecr.rpt.dataset.', @id);

        BEGIN TRY
            BEGIN TRANSACTION;
            EXEC @lockRc = sys.sp_getapplock @Resource = @lockRes, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @lockWait;
            IF @lockRc < 0
            BEGIN
                ROLLBACK TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Busy', N'the dataset is being regenerated by another session');
                GOTO next_ds;
            END

            SELECT @objType = o.[type], @existing = OBJECT_DEFINITION(o.object_id)
              FROM sys.objects AS o WHERE o.schema_id = SCHEMA_ID(N'rpt') AND o.name = @view;
            IF @@ROWCOUNT = 0
                SELECT @objType = NULL, @existing = NULL;
            SET @pos = CHARINDEX(@marker, COALESCE(@existing, N''));
            IF @objType IS NOT NULL AND (@objType <> 'V' OR @pos = 0)
            BEGIN
                ROLLBACK TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Blocked', N'the name is taken by an object the generator did not create');
                GOTO next_ds;
            END

            EXEC rpt.usp_BuildDatasetSelect @RevisionId = @rev, @Body = @body OUTPUT, @Error = @err OUTPUT;
            IF @err IS NOT NULL
            BEGIN
                ROLLBACK TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Kept', @err);
                GOTO next_ds;
            END

            SET @sql = CONCAT(N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@view), N'
AS
', @marker, N' ', @code, N', revision ', @revNo, N'. Не редагувати руками: змінюється публікацією редакції набору.
', @body, N';');

            IF @existing IS NOT NULL
               AND SUBSTRING(@existing, @pos, LEN(@existing)) COLLATE Latin1_General_BIN2
                   = SUBSTRING(@sql, CHARINDEX(@marker, @sql), LEN(@sql)) COLLATE Latin1_General_BIN2
            BEGIN
                COMMIT TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Unchanged', NULL);
                GOTO next_ds;
            END

            EXEC sys.sp_executesql @ddlWrap, N'@d nvarchar(max)', @d = @sql;
            COMMIT TRANSACTION;
            -- F442: the text holds the number of the revision, so it is written again (rpt.usp_DatasetViewState reads the number), but a view
            -- whose text differs only in that line gives the same columns and rows: unchanged for whoever reads it.
            INSERT INTO @result VALUES (@view, CASE WHEN @existing IS NULL THEN N'Created'
                 WHEN SUBSTRING(@existing, CHARINDEX(NCHAR(10), @existing, @pos), LEN(@existing)) COLLATE Latin1_General_BIN2
                    = SUBSTRING(@sql, CHARINDEX(NCHAR(10), @sql, CHARINDEX(@marker, @sql)), LEN(@sql)) COLLATE Latin1_General_BIN2 THEN N'Unchanged'
                 ELSE N'Altered' END, NULL);
        END TRY
        BEGIN CATCH
            IF XACT_STATE() <> 0
                ROLLBACK TRANSACTION;
            INSERT INTO @result VALUES (@view, CASE WHEN ERROR_NUMBER() IN (1222, 1205) THEN N'Busy' ELSE N'Kept' END,
                                        LEFT(CONCAT(N'error ', ERROR_NUMBER(), N': ', ERROR_MESSAGE()), 2000));
        END CATCH

next_ds:
        FETCH NEXT FROM cur_ds INTO @id, @code, @rev, @revNo;
    END
    CLOSE cur_ds;
    DEALLOCATE cur_ds;

    SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
END;
GO

-- -----------------------------------------------------------------------------
-- Колонки джерела для редактора й перевірки опису.
-- -----------------------------------------------------------------------------
-- Два набори рядків: (1) ViewName, ViewExists; (2) колонки стабільної вʼюхи: Name, Ordinal, TypeName, Kind (тип колонки
-- набору, до якого значення приводиться без втрат), IsService (імʼя з «_»), IsCompanion (<Код>_Id / <Код>_Text поруч із
-- колонкою <Код> — довідник чи одиниця). Лише метадані: даних процедура не читає.
CREATE OR ALTER PROCEDURE rpt.usp_DescribeDatasetSource
    @TemplateCode nvarchar(100),
    @SheetCode nvarchar(100),
    @TableCode nvarchar(100),
    @Shape tinyint = 0,
    @CalcSubjectCode nvarchar(100) = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    IF @Shape NOT IN (0, 1, 2, 3)
        THROW 50434, N'rpt.usp_DescribeDatasetSource: @Shape — 0 (широка), 1 (місяць — рядок), 2 (факт за дозволом) або 3 (зовнішній розрахунок).', 1;
    -- «Зовнішній розрахунок» (integ-calc-pi-3): вʼюха потоку rpt.cs_<Код>; таблиці шаблону й кандидатів ключа дозволу
    -- немає (дозвіл рядка — _PermitId самого потоку), тож третього набору рядків немає.
    IF @Shape = 3
    BEGIN
        DECLARE @csView sysname = rpt.fn_DatasetCalcSubjectView(@CalcSubjectCode);
        IF @csView IS NULL
            THROW 50434, N'rpt.usp_DescribeDatasetSource: для форми 3 потрібен @CalcSubjectCode.', 1;
        DECLARE @csOid int = OBJECT_ID(N'rpt.' + QUOTENAME(@csView), N'V');
        SELECT @csView AS ViewName, CAST(CASE WHEN @csOid IS NULL THEN 0 ELSE 1 END AS bit) AS ViewExists;
        SELECT c.Name, c.Ordinal, c.TypeName, c.Kind, c.IsService, c.IsCompanion
          FROM rpt.fn_DatasetViewColumns(@csOid, 0) AS c
         ORDER BY c.Ordinal;
        RETURN;
    END
    -- «Факт за дозволом»: вʼюху rpt.<вʼюха>_p будує сам генератор наборів, на вимогу — щойно джерело обрали в редакторі.
    IF @Shape = 2
    BEGIN
        DECLARE @pfAction nvarchar(16);
        EXEC rpt.usp_GeneratePermitFactView @TemplateCode = @TemplateCode, @SheetCode = @SheetCode, @TableCode = @TableCode, @Action = @pfAction OUTPUT;
    END

    DECLARE @view sysname = rpt.fn_DatasetSourceView(@TemplateCode, @SheetCode, @TableCode, @Shape);
    -- The form offers every month column; a source that takes none of the new ones goes on reading the usual view (rpt.fn_DatasetMonthView).
    IF @Shape = 1 AND OBJECT_ID(N'rpt.' + QUOTENAME(rpt.fn_DatasetSourceView(@TemplateCode, @SheetCode, @TableCode, 4)), N'V') IS NOT NULL
        SET @view = rpt.fn_DatasetSourceView(@TemplateCode, @SheetCode, @TableCode, 4);
    DECLARE @oid int = OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V');

    DECLARE @families TABLE (ColumnDefId int NOT NULL PRIMARY KEY, Code nvarchar(128) NOT NULL, Family nvarchar(128) NULL, OtherName nvarchar(128) NULL, Newest bit NOT NULL);
    INSERT INTO @families (ColumnDefId, Code, Family, OtherName, Newest)
    SELECT f.ColumnDefId, f.Code, f.Family, f.OtherName, CASE WHEN y.N = 1 THEN 1 ELSE 0 END
      FROM (SELECT t.TableDefId, ROW_NUMBER() OVER (ORDER BY t.TableDefId DESC) AS N
              FROM (SELECT DISTINCT x.TableDefId FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode) AS x) AS t) AS y
     CROSS APPLY rpt.fn_MonthFamilies(y.TableDefId) AS f;

    -- OneRowAYear: the wide form over a year sheet (rpt-shared-value-once) - bounds and filters by month do not suit it.
    SELECT @view AS ViewName, CAST(CASE WHEN @oid IS NULL THEN 0 ELSE 1 END AS bit) AS ViewExists,
           CAST(CASE WHEN @Shape = 0 AND EXISTS (SELECT 1 FROM rpt.fn_DatasetYearTables(@TemplateCode, @SheetCode, @TableCode))
                     THEN 1 ELSE 0 END AS bit) AS OneRowAYear,
           -- Whether "Rows by month" splits the months of this table (rpt.fn_MonthFamilies): only then it is advised.
           CAST(CASE WHEN EXISTS (SELECT 1 FROM @families) AND NOT EXISTS (SELECT 1 FROM @families WHERE Family IS NULL)
                     THEN 1 ELSE 0 END AS bit) AS MonthRowsSplit,
           -- What the form says of the newest version: month columns no rule finds a name for, and second names of the links.
           STUFF((SELECT N', ' + f.Code FROM @families AS f WHERE f.Newest = 1 AND f.Family IS NULL ORDER BY f.ColumnDefId
                     FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS MonthColumnsLeft,
           STUFF((SELECT DISTINCT N', ' + f.Family + N' = ' + f.OtherName FROM @families AS f WHERE f.Newest = 1 AND f.OtherName IS NOT NULL
                     FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS MonthNamesOther;

    SELECT c.Name, c.Ordinal, c.TypeName, c.Kind, c.IsService, c.IsCompanion
      FROM rpt.fn_DatasetViewColumns(@oid, 0) AS c
     ORDER BY c.Ordinal;

    -- Третій набір — кандидати ключа дозволу (PLAN.md 14.8), тим самим правилом, що rpt.v_DocumentCellsByPermit:
    -- колонка-довідник рядка на опублікований тип дозволу чи групу дозволів; якщо таких у таблиці немає — поле шапки
    -- шаблону з таким самим довідником. Source: 'row' | 'header'; Code — код колонки чи поля (ключ приєднання —
    -- <Code>_Id). Лише метадані діючих і опублікованих версій шаблону; редактор підставляє перший рядок.
    DECLARE @permitKey TABLE (Source nvarchar(6) NOT NULL, Code nvarchar(100) NOT NULL, Ord int NOT NULL);
    INSERT INTO @permitKey (Source, Code, Ord)
    SELECT N'row', cd.Code, MIN(cd.Ordinal)
      FROM rpt.fn_TablesOfName(@TemplateCode, @SheetCode, @TableCode) AS o   -- F326: under every code of the table
      JOIN cfg.ColumnDef AS cd ON cd.TableDefId = o.TableDefId AND cd.IsDeleted = 0 AND cd.DataType = 5
     WHERE (cd.LookupRegistryDefId IN (SELECT p.HeaderRegistryDefId FROM cfg.PermitTypeDef AS p WHERE p.Status = 1)
            OR cd.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
     GROUP BY cd.Code;
    IF NOT EXISTS (SELECT 1 FROM @permitKey)
        INSERT INTO @permitKey (Source, Code, Ord)
        SELECT N'header', hf.Code, MIN(hf.Ordinal)
          FROM cfg.Template AS t
          JOIN cfg.TemplateVersion AS tv ON tv.TemplateId = t.Id AND tv.Status IN (1, 2)
          JOIN cfg.HeaderFieldDef AS hf ON hf.TemplateVersionId = tv.Id AND hf.IsDeleted = 0
         WHERE t.Code = @TemplateCode
           AND (hf.LookupRegistryDefId IN (SELECT p.HeaderRegistryDefId FROM cfg.PermitTypeDef AS p WHERE p.Status = 1)
                OR hf.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
         GROUP BY hf.Code;

    SELECT k.Source, k.Code FROM @permitKey AS k ORDER BY k.Ord, k.Code;
END;
GO

-- -----------------------------------------------------------------------------
-- Колонки вʼюхи приєднання — для редактора й перевірки опису.
-- -----------------------------------------------------------------------------
-- @Kind, @Code, @Table — як у rpt.fn_DatasetJoinView (255 — шапка документа шаблону @Code). Ті самі два набори рядків,
-- що в rpt.usp_DescribeDatasetSource. Лише метадані: даних процедура не читає.
CREATE OR ALTER PROCEDURE rpt.usp_DescribeDatasetJoin
    @Kind tinyint,
    @Code nvarchar(100),
    @Table nvarchar(100) = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET LOCK_TIMEOUT 5000;   -- as in rpt.usp_BuildDatasetSelectAhead
    DECLARE @view sysname = rpt.fn_DatasetJoinView(@Kind, @Code, @Table);
    IF @view IS NULL
        THROW 50434, N'rpt.usp_DescribeDatasetJoin: невідомий вид приєднання або не задано код.', 1;
    DECLARE @oid int, @why nvarchar(2048);
    BEGIN TRY
        SET @oid = OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V');
    END TRY
    BEGIN CATCH
        IF ERROR_NUMBER() NOT IN (1222, 1205)
            THROW;
        SET @why = LEFT(CONCAT(@Code, N': ', rpt.fn_RegistryViewHindrance(ERROR_NUMBER(), ERROR_MESSAGE())), 2048);
        THROW 50432, @why, 1;
    END CATCH

    -- F421: a registry gets its view when a dataset that joins it is published. Until then its columns are taken from a view that is rolled back.
    IF @oid IS NULL AND @Kind = 2 AND EXISTS (SELECT 1 FROM cfg.RegistryDef AS r WHERE r.Code = @Code)
    BEGIN
        DECLARE @col TABLE (Name sysname NOT NULL, Ordinal int NOT NULL, TypeName nvarchar(128) NULL, Kind tinyint NOT NULL, IsService bit NOT NULL,
                            IsCompanion bit NOT NULL);
        BEGIN TRY
            BEGIN TRANSACTION;
            EXEC rpt.usp_GenerateRegistryViews @LockTimeoutMs = 5000, @RegistryCode = @Code, @Quiet = 1, @Throw = 1;
            INSERT INTO @col (Name, Ordinal, TypeName, Kind, IsService, IsCompanion)
            SELECT c.Name, c.Ordinal, c.TypeName, c.Kind, c.IsService, c.IsCompanion
              FROM rpt.fn_DatasetViewColumns(OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V'), 1) AS c;
            ROLLBACK TRANSACTION;
        END TRY
        BEGIN CATCH
            IF XACT_STATE() <> 0
                ROLLBACK TRANSACTION;
            -- The publication could not make the view either; the registry itself is there, so it is not told as missing.
            SET @why = LEFT(CONCAT(N'registry ', @Code, N': ', rpt.fn_RegistryViewHindrance(ERROR_NUMBER(), ERROR_MESSAGE())), 2048);
            THROW 50432, @why, 1;
        END CATCH

        SELECT @view AS ViewName, CAST(CASE WHEN EXISTS (SELECT 1 FROM @col) THEN 1 ELSE 0 END AS bit) AS ViewExists, CAST(0 AS bit) AS NameShared;
        SELECT c.Name, c.Ordinal, c.TypeName, c.Kind, c.IsService, c.IsCompanion FROM @col AS c ORDER BY c.Ordinal;
        RETURN;
    END

    SELECT @view AS ViewName, CAST(CASE WHEN @oid IS NULL THEN 0 ELSE 1 END AS bit) AS ViewExists,
           CASE WHEN @Kind IN (0, 1) THEN rpt.fn_PermitViewShared(@Code, @Table) ELSE CAST(0 AS bit) END AS NameShared;

    SELECT c.Name, c.Ordinal, c.TypeName, c.Kind, c.IsService, c.IsCompanion
      FROM rpt.fn_DatasetViewColumns(@oid, 1) AS c
     ORDER BY c.Ordinal;
END;
GO

-- -----------------------------------------------------------------------------
-- Кратність приєднання: чи дає воно не більше одного запису на рядок джерела.
-- -----------------------------------------------------------------------------
-- Результат — один рядок: SourceRows (рядків джерела в його межі), Unmatched (рядків без пари — зокрема з порожнім
-- ключем), Duplicated (рядків, яким відповідає кілька записів: у наборі вони розмножаться, суми подвояться).
-- ⚠ Читає дані джерела (лише лічить): кнопкою в редакторі, не при кожній перевірці опису.
CREATE OR ALTER PROCEDURE rpt.usp_CheckDatasetJoin
    @RevisionId int,
    @SourceOrdinal int,
    @Alias nvarchar(64),
    @RowVersion binary(8) = NULL   -- the version the caller has read and allowed; another one is refused (50438)
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM cfg.ReportDatasetRevision WHERE Id = @RevisionId)
        THROW 50431, N'rpt.usp_CheckDatasetJoin: редакції звітного набору не знайдено.', 1;

    DECLARE @body nvarchar(max), @err nvarchar(2000), @check nvarchar(max), @msg nvarchar(2048);
    EXEC rpt.usp_BuildDatasetSelectAhead @RevisionId = @RevisionId, @RowVersion = @RowVersion, @Body = @body OUTPUT, @Error = @err OUTPUT,
         @CheckOrdinal = @SourceOrdinal, @CheckAlias = @Alias, @CheckSql = @check OUTPUT;
    IF @err IS NOT NULL OR @check IS NULL
    BEGIN
        SET @msg = LEFT(CONCAT(N'rpt.usp_CheckDatasetJoin: ', COALESCE(@err, N'the source or the join is not in the revision')), 2048);
        THROW 50432, @msg, 1;
    END

    EXEC sys.sp_executesql @check;
END;
GO

-- -----------------------------------------------------------------------------
-- Перегляд даних редакції (чернетки теж) без створення вʼюхи.
-- -----------------------------------------------------------------------------
-- ⛔ Рішення людини 03.12: перегляд читає стабільні вʼюхи напряму, повз права на окремі документи, тому
--   * у застосунку його кличе лише власник окремого права ReportDataset.PreviewData, з записом у журнал безпеки;
--   * @ProjectId ОБОВʼЯЗКОВИЙ: «усі проєкти одразу» перегляд не віддає.
-- @Top — 1…1000. Порядок: гілка, період, рядок; дозволи (форма 4) — за Id запису.
CREATE OR ALTER PROCEDURE rpt.usp_PreviewDataset
    @RevisionId int,
    @ProjectId int,
    @PeriodFrom int = NULL,
    @PeriodTo int = NULL,
    @SourceOrdinal int = NULL,
    @Top int = 200,
    @RowVersion binary(8) = NULL   -- the version the caller has read and allowed; another one is refused (50438)
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    IF @ProjectId IS NULL
        THROW 50434, N'rpt.usp_PreviewDataset: @ProjectId обовʼязковий.', 1;
    IF @Top IS NULL OR @Top NOT BETWEEN 1 AND 1000
        THROW 50434, N'rpt.usp_PreviewDataset: @Top — від 1 до 1000.', 1;
    IF NOT EXISTS (SELECT 1 FROM cfg.ReportDatasetRevision WHERE Id = @RevisionId)
        THROW 50431, N'rpt.usp_PreviewDataset: редакції звітного набору не знайдено.', 1;

    DECLARE @body nvarchar(max), @err nvarchar(2000), @msg nvarchar(2048), @sql nvarchar(max);
    EXEC rpt.usp_BuildDatasetSelectAhead @RevisionId = @RevisionId, @RowVersion = @RowVersion, @Body = @body OUTPUT, @Error = @err OUTPUT;
    IF @err IS NOT NULL
    BEGIN
        SET @msg = LEFT(CONCAT(N'rpt.usp_PreviewDataset: ', @err), 2048);
        THROW 50432, @msg, 1;
    END

    -- The last three leave no two rows equal: the same question gives the same rows in the same order.
    DECLARE @order nvarchar(300) = N' ORDER BY q.[_SourceOrdinal], q.[_PeriodKey], q.[_DocumentId], q.[_RowOrdinal], q.[_Month], q.[_RowId], q.[_SheetCopyOrdinal], q.[_RowKey]', @page nvarchar(300) = N'', @where nvarchar(max) = N'
 WHERE (q.[_ProjectId] = @p OR (q.[_ProjectId] IS NULL AND q.[_SourceTemplate] = N''''))   -- потік розрахунку (форма 3): під старими правилами й довідковий — спільний для проєктів (NULL); ✎ project-window 4d: під новими — лише рядки проєкту-власника місяця
   AND (@pf IS NULL OR q.[_PeriodKey] >= @pf) AND (@pt IS NULL OR q.[_PeriodKey] <= @pt)
   AND (@so IS NULL OR q.[_SourceOrdinal] = @so)';

    -- F399: rows that start from a permit have no month; the chosen months do not hide them.
    DECLARE @noMonth nvarchar(max) = STUFF((SELECT CONCAT(N', ', s.Ordinal) FROM cfg.ReportDatasetSource AS s WHERE s.RevisionId = @RevisionId AND s.Shape IN (4, 5, 6, 7)
                                             ORDER BY s.Ordinal FOR XML PATH('')), 1, 2, N'');
    IF @noMonth IS NOT NULL
        SELECT @where = REPLACE(@where, N'AND (@pf IS NULL OR q.[_PeriodKey] >= @pf) AND (@pt IS NULL OR q.[_PeriodKey] <= @pt)',
                             CONCAT(N'AND (q.[_SourceOrdinal] IN (', @noMonth, N') OR ((@pf IS NULL OR q.[_PeriodKey] >= @pf) AND (@pt IS NULL OR q.[_PeriodKey] <= @pt)))'));

    -- rpt-wide-view-row-size: the sort keeps whole rows, at most 8,060 bytes of them (error 8618). Of a wider data set only the keys are sorted;
    -- its rows are read by them and come in no order, ReportDatasetViewGenerator sorts them. F152: packed into blocks for the sort,
    -- 696 numbers took the server five times as long to plan as to plan both reads. A narrower data set is read once and comes sorted.
    IF (SELECT COUNT(*) FROM cfg.ReportDatasetColumn WHERE RevisionId = @RevisionId) * 17 + 600 > 8060
    BEGIN
        DECLARE @keys nvarchar(300) = N'q.[_SourceOrdinal], q.[_PeriodKey], q.[_DocumentId], q.[_RowOrdinal], q.[_Month], q.[_RowId], q.[_RowKey], q.[_SheetCopyOrdinal]';
        SET @sql = CONCAT(N'SELECT TOP (@top) ', @keys, N' INTO #page FROM (
', @body, N'
) AS q', @where, @order, N'
OPTION (RECOMPILE);
');
        SET @page = CONCAT(N'
   AND EXISTS (SELECT k.* FROM #page AS k INTERSECT SELECT ', @keys, N')');
        SET @order = N'';
    END

    SET @sql = CONCAT(@sql, N'SELECT TOP (@top) q.* FROM (
', @body, N'
) AS q', @where, @page, @order, N'
OPTION (RECOMPILE);');
    EXEC sys.sp_executesql @sql, N'@top int, @p int, @pf int, @pt int, @so int',
         @top = @Top, @p = @ProjectId, @pf = @PeriodFrom, @pt = @PeriodTo, @so = @SourceOrdinal;
END;
GO

-- -----------------------------------------------------------------------------
-- Довідкова вʼюха: колонки діючих наборів із підписами мовами.
-- -----------------------------------------------------------------------------
-- Звіт бере звідси підписи колонок, а не вшиває їх у RDL. Назви — JSON {"en":…,"ru":…,"kz":…} розкладено в три колонки;
-- мови, якої в назві немає, — NULL (запасну мову обирає звіт).
-- Правило 30.11 «кожна вʼюха rpt має поле проєкту»: набір спільний для проєктів, тож поля є і порожні (як у довідників).
CREATE OR ALTER VIEW rpt.v_DatasetColumn
AS
SELECT d.Code AS DatasetCode,
       CAST(N'ds_' + d.Code AS nvarchar(128)) AS ViewName,
       r.Revision AS Revision,
       c.Code AS ColumnCode,
       c.Ordinal AS Ordinal,
       c.Kind AS Kind,
       CAST(CASE c.Kind WHEN 0 THEN N'text' WHEN 1 THEN N'number' WHEN 2 THEN N'date' WHEN 3 THEN N'bool' ELSE N'key' END AS nvarchar(10)) AS KindName,
       CAST(JSON_VALUE(CASE WHEN ISJSON(c.NameL10n) = 1 THEN c.NameL10n END, N'$.en') AS nvarchar(400)) AS NameEn,
       CAST(JSON_VALUE(CASE WHEN ISJSON(c.NameL10n) = 1 THEN c.NameL10n END, N'$.ru') AS nvarchar(400)) AS NameRu,
       CAST(JSON_VALUE(CASE WHEN ISJSON(c.NameL10n) = 1 THEN c.NameL10n END, N'$.kz') AS nvarchar(400)) AS NameKz,
       CAST(NULL AS int) AS ProjectId,
       CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM cfg.ReportDataset AS d
  JOIN cfg.ReportDatasetRevision AS r ON r.DatasetId = d.Id AND r.Status = 1
  JOIN cfg.ReportDatasetColumn AS c ON c.RevisionId = r.Id
 WHERE d.IsActive = 1;
GO

-- -----------------------------------------------------------------------------
-- F336: templates whose stable views are behind: a rebuild is pending (RebuildingSince), or the last one did not finish (FailedAt). No row - they are
-- current. The answer comes from the queue (itg.JobProgress), so it is the same for publication, move and the run at the start, after a restart, and in
-- another process. One range of the primary key: the id of these jobs begins with their type, other jobs are not read.
--   A - pending: waits or runs. A process that was killed doesn't count: the queue's own rule - its lease ran out; without a lease (queue in memory)
--       no sign of life for 5 minutes (IJobProgressStore.StaleAfter);
--   D - done; P - the views that reports read are done, only those of single versions are left (jobs.reportViews.older), however that ends;
--   L - failed, cancelled or lost before that.
-- After P a template that could not be made still has its marks of Kind 'T' in rpt.ViewFingerprint; the others are current.
-- -----------------------------------------------------------------------------
CREATE OR ALTER FUNCTION rpt.fn_ReportViewRebuilds ()
RETURNS TABLE
AS
RETURN
    SELECT s.TemplateId, s.TemplateCode, s.RebuildingSince,
           CASE WHEN s.RebuildingSince IS NOT NULL THEN NULL WHEN s.IsLost = 1 THEN s.LostAt WHEN s.IsPartly = 1 THEN s.PartAt END AS FailedAt
      FROM (
        SELECT a.TemplateId, a.TemplateCode, a.RebuildingSince, a.LostAt, a.PartAt,
               CASE WHEN a.LostAt IS NOT NULL AND (a.DoneAt IS NULL OR a.LostAt > a.DoneAt) THEN 1 ELSE 0 END AS IsLost,
               CASE WHEN a.PartAt = a.DoneAt
                     AND EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS f
                                   JOIN cfg.TableDef AS td ON td.Id = f.Id
                                   JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                                   JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                                  WHERE f.Kind = 'T' AND tv.TemplateId = a.TemplateId) THEN 1 ELSE 0 END AS IsPartly
          FROM (
            SELECT t.Id AS TemplateId, t.Code AS TemplateCode,
                   MIN(CASE WHEN r.Kind = 'A' THEN r.StartedAt END) AS RebuildingSince,
                   MAX(CASE WHEN r.Kind = 'L' THEN r.EndedAt END) AS LostAt,
                   MAX(CASE WHEN r.Kind = 'P' THEN r.EndedAt END) AS PartAt,
                   MAX(CASE WHEN r.Kind IN ('D', 'P') THEN r.EndedAt END) AS DoneAt
              FROM (
                SELECT COALESCE(j.TargetKey, CASE WHEN LEN(j.JobId) > 34 AND SUBSTRING(j.JobId, LEN(j.JobId) - 32, 1) = N'~'
                                                  THEN LEFT(j.JobId, LEN(j.JobId) - 33) END) AS Target,
                       j.StartedAt, j.UpdatedAt AS EndedAt,
                       CASE WHEN j.[State] = N'Succeeded' THEN 'D'
                            WHEN j.[State] <> N'Queued' AND j.[Message] LIKE N'%jobs.reportViews.older%' THEN 'P'
                            WHEN j.[State] = N'Queued' AND j.Lane IS NOT NULL THEN 'A'
                            WHEN j.[State] = N'Running' AND j.Lane IS NOT NULL AND j.LeaseUntil >= SYSUTCDATETIME() THEN 'A'
                            WHEN j.[State] IN (N'Queued', N'Running') AND j.Lane IS NULL AND j.HeartbeatAt >= DATEADD(minute, -5, SYSUTCDATETIME()) THEN 'A'
                            ELSE 'L' END AS Kind
                  FROM itg.JobProgress AS j
                 WHERE j.JobId LIKE N'IReportViewsJob%') AS r
              JOIN cfg.Template AS t ON r.Target = N'IReportViewsJob~all' OR r.Target = CONCAT(N'IReportViewsJob~template', t.Id)
             GROUP BY t.Id, t.Code) AS a) AS s
     WHERE s.RebuildingSince IS NOT NULL OR s.IsLost = 1 OR s.IsPartly = 1;
GO

-- -----------------------------------------------------------------------------
-- Стан вʼюх наборів — для картки `reportdatasets` на /health/ready. Рядок на діючий набір з опублікованою редакцією:
--   Current — вʼюха збудована з опублікованої редакції;
--   Missing — вʼюхи немає (публікація її не створила: опис не зібрався або читачі тримали блокування);
--   Stale   — вʼюха є, але від ІНШОЇ редакції (нова не зібралась — звіт читає попередню), або її джерело змінилося після
--             неї: вʼюхи джерела немає чи блоки чисел мають інше імʼя (звіт дає помилку, доки набір не зібрано знову);
--   Foreign — імʼя rpt.ds_<Код> зайняте обʼєктом, якого генератор не створював;
--   Rebuilding    - otherwise Current, but the views of one of its templates are being built again (rpt.fn_ReportViewRebuilds);
--   RebuildFailed - otherwise Current, but the last such rebuild did not finish, so new documents may be missing.
-- Лише читає. EXECUTE AS OWNER: текст вʼюхи (позначка з номером редакції) службі без VIEW DEFINITION не видно.
-- -----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE rpt.usp_DatasetViewState
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @marker nvarchar(60) = N'-- ECR report dataset';

    SELECT x.ViewName, x.PublishedRevision, x.ViewRevision,
           CAST(CASE WHEN x.ObjType IS NULL THEN N'Missing'
                     WHEN x.ObjType <> 'V' OR x.Pos = 0 THEN N'Foreign'
                     WHEN x.ViewRevision = x.PublishedRevision AND x.Broken = 0
                         THEN CASE WHEN b.Pending = 1 THEN N'Rebuilding' WHEN b.Pending = 0 THEN N'RebuildFailed' ELSE N'Current' END
                     ELSE N'Stale' END AS nvarchar(16)) AS [State]
      FROM (
        SELECT r.Id AS RevisionId, CAST(N'ds_' + d.Code AS sysname) AS ViewName, r.Revision AS PublishedRevision, o.[type] AS ObjType, p.Pos,
               -- Позначка: «-- ECR report dataset <Код>, revision <N>.» — 11 знаків «, revision ».
               TRY_CAST(CASE WHEN p.Pos > 0 AND q.RevPos > 0 AND q.DotPos > q.RevPos
                             THEN SUBSTRING(def.Body, q.RevPos + 11, q.DotPos - q.RevPos - 11) END AS int) AS ViewRevision,
               CASE WHEN EXISTS (SELECT 1 FROM sys.sql_expression_dependencies AS dep
                                   LEFT JOIN sys.objects AS so ON so.schema_id = SCHEMA_ID(N'rpt') AND so.name = dep.referenced_entity_name
                                   LEFT JOIN sys.columns AS bc ON bc.object_id = so.object_id AND bc.name LIKE N'[_]b0[_]%'
                                  WHERE dep.referencing_id = o.object_id AND dep.referenced_schema_name = N'rpt' AND dep.referenced_database_name IS NULL
                                    AND (so.object_id IS NULL OR CHARINDEX(SUBSTRING(bc.name, 4, 30) + N']', def.Body) = 0)) THEN 1 ELSE 0 END AS Broken
          FROM cfg.ReportDataset AS d
          JOIN cfg.ReportDatasetRevision AS r ON r.DatasetId = d.Id AND r.Status = 1
          LEFT JOIN sys.objects AS o ON o.schema_id = SCHEMA_ID(N'rpt') AND o.name = N'ds_' + d.Code
         OUTER APPLY (SELECT OBJECT_DEFINITION(o.object_id) AS Body) AS def
         OUTER APPLY (SELECT CHARINDEX(@marker, COALESCE(def.Body, N'')) AS Pos) AS p
         OUTER APPLY (SELECT CHARINDEX(N', revision ', COALESCE(def.Body, N''), p.Pos) AS RevPos) AS q0
         OUTER APPLY (SELECT q0.RevPos AS RevPos, CHARINDEX(N'.', COALESCE(def.Body, N''), q0.RevPos + 11) AS DotPos) AS q
         WHERE d.IsActive = 1) AS x
      LEFT JOIN (SELECT s.RevisionId, MAX(CASE WHEN v.RebuildingSince IS NOT NULL THEN 1 ELSE 0 END) AS Pending
                   FROM rpt.fn_ReportViewRebuilds() AS v
                   JOIN cfg.ReportDatasetSource AS s ON s.TemplateCode = v.TemplateCode
                  GROUP BY s.RevisionId) AS b ON b.RevisionId = x.RevisionId
     ORDER BY x.ViewName;
END;
GO

-- -----------------------------------------------------------------------------
-- Архівація набору: прибрати вʼюху rpt.ds_<Код> і вивести набір з ужитку (картка rds-dataset-delete-archive, AC-1…AC-3).
-- -----------------------------------------------------------------------------
-- Ревізії, колонки, джерела й журнал лишаються; cfg.ReportDataset.IsActive = 0 — генератор такий набір не збирає, перелік
-- ховає його за фільтром «архівні», код не віддається новому набору (унікальний індекс коду).
-- Охорона (AC-2): якщо вʼюху читає ІНШИЙ обʼєкт бази (sys.sql_expression_dependencies — вʼюха, процедура, функція звіту),
-- нічого не змінюється, а відповідь — перелік залежних (Action = Blocked, рядок на залежного). Імʼя, зайняте обʼєктом, якого
-- генератор не створював, теж не чіпаємо (Blocked). Вʼюха й прапорець міняються в ОДНІЙ транзакції під замком набору
-- (той самий, що в генератора), тож фонова генерація не вдасться між «вʼюху прибрано» і «набір не діє».
-- Результат: Action (Archived | Blocked | Busy), Dependant (лише для Blocked). EXECUTE AS OWNER: DDL застосунок не виконує
-- (D-66), а перелік залежностей без VIEW DEFINITION службі не видно.
CREATE OR ALTER PROCEDURE rpt.usp_ArchiveDataset
    @DatasetId int,
    @LockTimeoutMs int = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;

    DECLARE @marker nvarchar(60) = N'-- ECR report dataset';
    DECLARE @wait int = COALESCE(@LockTimeoutMs, 30000), @lockRc int, @res nvarchar(255) = CONCAT(N'ecr.rpt.dataset.', @DatasetId);
    DECLARE @code nvarchar(100), @view sysname, @oid int, @type char(2), @def nvarchar(max);
    DECLARE @result TABLE (Action nvarchar(16) NOT NULL, Dependant nvarchar(400) NULL);

    IF @wait < 0
        THROW 50434, N'rpt.usp_ArchiveDataset: @LockTimeoutMs має бути невідʼємним.', 1;

    SELECT @code = d.Code FROM cfg.ReportDataset AS d WHERE d.Id = @DatasetId;
    IF @code IS NULL
        THROW 50431, N'Звітного набору немає [ECR-RDS-0404].', 1;

    BEGIN TRY
        BEGIN TRANSACTION;
        EXEC @lockRc = sys.sp_getapplock @Resource = @res, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @wait;
        IF @lockRc < 0
        BEGIN
            ROLLBACK TRANSACTION;
            SELECT CAST(N'Busy' AS nvarchar(16)) AS Action, CAST(NULL AS nvarchar(400)) AS Dependant;
            RETURN;
        END

        SET @view = CAST(N'ds_' + @code AS sysname);
        SELECT @oid = o.object_id, @type = o.[type]
          FROM sys.objects AS o WHERE o.schema_id = SCHEMA_ID(N'rpt') AND o.name = @view;
        IF @@ROWCOUNT > 0
        BEGIN
            SET @def = OBJECT_DEFINITION(@oid);
            IF @type <> 'V' OR CHARINDEX(@marker, COALESCE(@def, N'')) = 0
                INSERT INTO @result VALUES (N'Blocked', LEFT(CONCAT(N'rpt.', @view, N' (not created by the generator)'), 400));
            ELSE
                INSERT INTO @result (Action, Dependant)
                SELECT DISTINCT N'Blocked', LEFT(CONCAT(SCHEMA_NAME(o.schema_id) COLLATE DATABASE_DEFAULT, N'.', o.name COLLATE DATABASE_DEFAULT, N' (', o.type_desc COLLATE DATABASE_DEFAULT, N')'), 400)
                  FROM sys.sql_expression_dependencies AS dep
                  JOIN sys.objects AS o ON o.object_id = dep.referencing_id
                 WHERE dep.referenced_id = @oid AND dep.referencing_id <> @oid;

            IF EXISTS (SELECT 1 FROM @result)
            BEGIN
                ROLLBACK TRANSACTION;
                SELECT Action, Dependant FROM @result ORDER BY Dependant;
                RETURN;
            END

            DECLARE @drop nvarchar(400) = CONCAT(N'SET LOCK_TIMEOUT 5000; DROP VIEW rpt.', QUOTENAME(@view), N';');
            EXEC sys.sp_executesql @drop;
        END

        UPDATE cfg.ReportDataset SET IsActive = 0 WHERE Id = @DatasetId;
        COMMIT TRANSACTION;
        SELECT CAST(N'Archived' AS nvarchar(16)) AS Action, CAST(NULL AS nvarchar(400)) AS Dependant;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        IF ERROR_NUMBER() IN (1222, 1205)
        BEGIN
            SELECT CAST(N'Busy' AS nvarchar(16)) AS Action, CAST(NULL AS nvarchar(400)) AS Dependant;
            RETURN;
        END;

        THROW;
    END CATCH
END;
GO

-- -----------------------------------------------------------------------------
-- Рядки з даними поза межею джерел діючої редакції (PLAN.md, 6.2: «хтось вніс дані у стару таблицю після межі»).
-- -----------------------------------------------------------------------------
-- Результат: SourceOrdinal, ViewName, PeriodKey, Rows — скільки рядків стабільної вʼюхи джерела за місяць не читає ЖОДНА
-- гілка набору над цією вʼюхою. Рядок на (вʼюху, місяць), не більше 500 місяців на вʼюху; SourceOrdinal — перша гілка
-- над цією вʼюхою.
--   * Вʼюха, яку хоч одна гілка читає без межі, покрита цілком — її не перевіряємо.
--   * «З даними»: хоч одна колонка джерела, яку набір мапить (вид «колонка» чи «перша непорожня»), не порожня. Таблиці
--     зі сталими рядками мають рядки в кожному документі — без цієї умови вони давали б попередження щомісяця.
--     Гілки без жодної такої колонки рахують усі рядки.
--   * Перелік версій шаблону й відбір рядків гілки не враховуються: це свідоме звуження автора, а не межа в часі.
--   * Місяць рядка — як у генераторі: для «місяць — рядок» рік періоду й _Month.
-- ⚠ ЧИТАЄ ДАНІ (повний прохід вʼюхи поза межею): нічна перевірка й на вимогу, не при публікації. Віддає лише кількості.
-- EXECUTE AS OWNER: службі не потрібен SELECT на стабільних вʼюхах поза тим, що вона вже має.
CREATE OR ALTER PROCEDURE rpt.usp_DatasetOutOfRangeRows
    @DatasetId int
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @result TABLE (SourceOrdinal int NOT NULL, ViewName sysname NOT NULL, PeriodKey int NOT NULL, [Rows] bigint NOT NULL);
    DECLARE @rev int = (SELECT TOP (1) r.Id FROM cfg.ReportDatasetRevision AS r WHERE r.DatasetId = @DatasetId AND r.Status = 1 ORDER BY r.Id DESC);

    DECLARE @ord int, @tpl nvarchar(100), @sheet nvarchar(100), @tbl nvarchar(100), @shape tinyint, @calc nvarchar(100),
            @view sysname, @oid int, @period nvarchar(400), @inside nvarchar(max), @data nvarchar(max), @sql nvarchar(max);

    -- CalcSubjectCode — у групі: джерела «зовнішній розрахунок» (форма 3) різних потоків мають однакові порожні коди таблиці.
    DECLARE cur_oor CURSOR LOCAL FAST_FORWARD FOR
        SELECT MIN(s.Ordinal), s.TemplateCode, s.SheetCode, s.TableCode, s.Shape, s.CalcSubjectCode
          FROM cfg.ReportDatasetSource AS s
         WHERE s.RevisionId = @rev
         GROUP BY s.TemplateCode, s.SheetCode, s.TableCode, s.Shape, s.CalcSubjectCode
        HAVING MIN(CASE WHEN s.FromYearMonth IS NULL AND s.ToYearMonth IS NULL THEN 0 ELSE 1 END) = 1
         ORDER BY MIN(s.Ordinal);
    OPEN cur_oor;
    FETCH NEXT FROM cur_oor INTO @ord, @tpl, @sheet, @tbl, @shape, @calc;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @view = CASE WHEN @shape = 3 THEN rpt.fn_DatasetCalcSubjectView(@calc) WHEN @shape = 1
                         -- One of its sources reads the view with every month column: that one has all the others too.
                         THEN (SELECT TOP (1) v.Name FROM cfg.ReportDatasetSource AS s CROSS APPLY (SELECT rpt.fn_DatasetMonthView(s.Id) AS Name) AS v
                                WHERE s.RevisionId = @rev AND s.TemplateCode = @tpl AND s.SheetCode = @sheet AND s.TableCode = @tbl AND s.Shape = 1
                                ORDER BY CASE WHEN v.Name = rpt.fn_DatasetSourceView(@tpl, @sheet, @tbl, 4) THEN 0 ELSE 1 END)
                         ELSE rpt.fn_DatasetSourceView(@tpl, @sheet, @tbl, @shape) END;
        SET @oid = OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V');
        -- Вʼюхи немає або вона без службових колонок періоду — це показує стан вʼюх набору, а не ця перевірка.
        IF @oid IS NOT NULL
           AND EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = @oid AND c.name = N'_PeriodKey')
           AND (@shape IN (0, 3) OR EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = @oid AND c.name = N'_Month'))
        BEGIN
            SET @period = CASE WHEN @shape IN (0, 3) THEN N's.[_PeriodKey]'
                               ELSE N'CASE WHEN s.[_Month] BETWEEN 1 AND 12 THEN s.[_PeriodKey] / 100 * 100 + s.[_Month] ELSE s.[_PeriodKey] END' END;

            SET @inside = STUFF((SELECT CONCAT(N' OR p.PeriodKey BETWEEN ', COALESCE(s.FromYearMonth, 0), N' AND ', COALESCE(s.ToYearMonth, 999912))
                                   FROM cfg.ReportDatasetSource AS s
                                  WHERE s.RevisionId = @rev AND s.TemplateCode = @tpl AND s.SheetCode = @sheet AND s.TableCode = @tbl AND s.Shape = @shape
                                    AND (s.CalcSubjectCode = @calc OR (s.CalcSubjectCode IS NULL AND @calc IS NULL))
                                  ORDER BY s.Ordinal
                                    FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'');

            SET @data = STUFF((SELECT N' OR s.' + QUOTENAME(u.name) + N' IS NOT NULL'
                                 FROM (SELECT DISTINCT c.name
                                         FROM cfg.ReportDatasetSource AS s
                                         JOIN cfg.ReportDatasetMap AS m ON m.SourceId = s.Id
                                        CROSS APPLY (SELECT JSON_VALUE(m.ArgsJson, N'$.column') AS col WHERE m.Kind = 0
                                                     UNION ALL
                                                     SELECT j.[value] FROM OPENJSON(CASE WHEN m.Kind = 3 THEN m.ArgsJson END, N'$.columns') AS j) AS x
                                         JOIN sys.columns AS c ON c.object_id = @oid AND c.name = x.col
                                        WHERE s.RevisionId = @rev AND s.TemplateCode = @tpl AND s.SheetCode = @sheet AND s.TableCode = @tbl
                                          AND s.Shape = @shape AND (s.CalcSubjectCode = @calc OR (s.CalcSubjectCode IS NULL AND @calc IS NULL))
                                          AND c.name NOT LIKE N'[_]%') AS u
                                ORDER BY u.name
                                  FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 4, N'');

            SET @sql = CONCAT(N'SELECT TOP (500) ', @ord, N', @v, p.PeriodKey, COUNT_BIG(*)
  FROM rpt.', QUOTENAME(@view), N' AS s
 CROSS APPLY (SELECT ', @period, N' AS PeriodKey) AS p
 WHERE NOT (', @inside, N')', CASE WHEN @data IS NULL THEN N'' ELSE N'
   AND (' + @data + N')' END, N'
 GROUP BY p.PeriodKey
 ORDER BY p.PeriodKey
OPTION (RECOMPILE);');
            INSERT INTO @result (SourceOrdinal, ViewName, PeriodKey, [Rows])
            EXEC sys.sp_executesql @sql, N'@v sysname', @v = @view;
        END

        FETCH NEXT FROM cur_oor INTO @ord, @tpl, @sheet, @tbl, @shape, @calc;
    END
    CLOSE cur_oor;
    DEALLOCATE cur_oor;

    SELECT r.SourceOrdinal, r.ViewName, r.PeriodKey, r.[Rows] FROM @result AS r ORDER BY r.SourceOrdinal, r.PeriodKey;
END;
GO
-- =============================================================================
-- Широкі вʼюхи реєстрів і типів дозволів (PLAN.md, 14.3): рядок на запис, колонка на поле.
-- =============================================================================
-- Основа приєднань у наборах і самостійне джерело для SSRS: значення реєстрів лежать як «поле — значення»
-- (dic.RegistryValue), і без цих вʼюх кожен звіт розгортав би їх сам (як рукописні rpt.v_Permit*, що знають лише повітря).
--   rpt.pt_<Тип>            — шапка дозволу опублікованого типу з УСІМА полями (реєстр cfg.PermitTypeDef.HeaderRegistryDefId);
--   rpt.pt_<Тип>_<Таблиця>  — таблиця типу дозволу (cfg.PermitTypeTable); _PermitId — дозвіл рядка (поле PERMIT);
--   rpt.reg_<Код>           — звичайний реєстр: лише на вимогу (@RegistryDefId) і далі — доки вʼюха існує.
-- Службові колонки: _EntryId (Id запису — той самий, що <Код>_Id у стабільних вʼюхах таблиць і ValueRegistryEntryId
-- комірок), _EntryCode, _ValidFrom, _ValidTo (ПЕРШИЙ нечинний день), _IsActive, _PermitId (лише таблиці дозволу, інакше
-- NULL), _ProjectId / _ProjectCode (реєстри спільні для проєктів — завжди NULL; правило 30.11 «кожна вʼюха rpt має поле
-- проєкту»). Лише живі записи (IsDeleted = 0); чернетки й нечинні відсіює звіт за _IsActive і датами.
-- Колонка поля — за його типом (cfg.RegistryFieldDef.DataType): текст nvarchar(1000), число decimal(34,16), дата
-- datetime2(3), так/ні bit, довідник — Id запису (int) + супутник <Код>_Code (код запису, на який посилається),
-- одиниця — число + <Код>_UnitId. Супутника немає, якщо поле з таким кодом уже є.
-- Контракт (D-53): колонки лише додаються — колонка поля, якого в реєстрі вже немає, лишається у вʼюсі з NULL свого типу.
-- ⚠ Зміна ТИПУ поля змінює тип колонки: звуження типу поля реєстру — справа редактора реєстрів, а не цього генератора.
-- ⛔ Імена — лише QUOTENAME; у коментарі вʼюхи користувацького тексту немає (D-535): позначка несе лише Id реєстру.
-- Результат — рядок на вʼюху: ViewName, Action (Created / Altered / Unchanged / Kept / Blocked / Busy), Warning.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateRegistryViews
    @RegistryDefId int = NULL,
    @DdlLockTimeoutMs int = NULL,
    @LockTimeoutMs int = NULL,
    @RegistryCode nvarchar(100) = NULL,
    @Quiet bit = 0,  -- called from another procedure of this file: no rows of the result
    @Throw bit = 0   -- F421: called in a transaction of the caller, for a look: what hinders is thrown and the caller rolls back (a ROLLBACK here ends his too, 266)
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;   -- помилка DDL однієї вʼюхи не має рвати решту: її ловить CATCH і пише рядок Kept

    -- Реєстр за кодом (приєднання набору знає лише код). Невідомий код — порожній результат, а не «всі вʼюхи».
    IF @RegistryCode IS NOT NULL
    BEGIN
        SET @RegistryDefId = (SELECT TOP (1) d.Id FROM cfg.RegistryDef AS d WHERE d.Code = @RegistryCode ORDER BY d.Id);
        IF @RegistryDefId IS NULL
        BEGIN
            IF @Quiet = 0
                SELECT CAST(NULL AS sysname) AS ViewName, CAST(NULL AS nvarchar(16)) AS Action, CAST(NULL AS nvarchar(2000)) AS Warning
                 WHERE 1 = 0;
            RETURN;
        END
    END

    DECLARE @ddlWait int = COALESCE(@DdlLockTimeoutMs, 5000), @lockWait int = COALESCE(@LockTimeoutMs, 30000);
    IF @ddlWait < 1 OR @lockWait < 0
        THROW 50434, N'rpt.usp_GenerateRegistryViews: @DdlLockTimeoutMs має бути додатним, @LockTimeoutMs — невідʼємним.', 1;
    DECLARE @ddlWrap nvarchar(200) = N'SET LOCK_TIMEOUT ' + CAST(@ddlWait AS nvarchar(10)) + N'; EXEC sys.sp_executesql @d;';

    DECLARE @result TABLE (ViewName sysname NOT NULL, Action nvarchar(16) NOT NULL, Warning nvarchar(2000) NULL);
    DECLARE @marker nvarchar(60) = N'-- ECR registry view';

    DECLARE @svc TABLE (Name sysname NOT NULL PRIMARY KEY);
    INSERT INTO @svc (Name) VALUES (N'_EntryId'), (N'_EntryCode'), (N'_ValidFrom'), (N'_ValidTo'), (N'_IsActive'), (N'_PermitId'),
                                   (N'_ProjectId'), (N'_ProjectCode');

    -- Що будуємо. Kind: 0 реєстр, 1 шапка дозволу, 2 таблиця дозволу.
    DECLARE @target TABLE (Seq int IDENTITY(1, 1) PRIMARY KEY, RegistryDefId int NOT NULL, ViewName sysname NOT NULL, Kind tinyint NOT NULL);
    INSERT INTO @target (RegistryDefId, ViewName, Kind)
    SELECT pt.HeaderRegistryDefId, rpt.fn_SafeViewName(N'pt_' + pt.Code), 1
      FROM cfg.PermitTypeDef AS pt
     WHERE pt.Status = 1
     ORDER BY pt.Code;
    INSERT INTO @target (RegistryDefId, ViewName, Kind)
    SELECT ptt.RegistryDefId, rpt.fn_SafeViewName(CONCAT(N'pt_', pt.Code, N'_', ptt.Code)), 2
      FROM cfg.PermitTypeTable AS ptt
      JOIN cfg.PermitTypeDef AS pt ON pt.Id = ptt.PermitTypeDefId
     WHERE pt.Status = 1
     ORDER BY pt.Code, ptt.Code;
    -- Звичайний реєстр: названий явно або той, чия вʼюха reg_ вже є (щоб ішла слідом за змінами полів).
    INSERT INTO @target (RegistryDefId, ViewName, Kind)
    SELECT d.Id, x.ViewName, 0
      FROM cfg.RegistryDef AS d
     CROSS APPLY (SELECT rpt.fn_SafeViewName(N'reg_' + d.Code) AS ViewName) AS x
     WHERE (d.Id = @RegistryDefId AND NOT EXISTS (SELECT 1 FROM @target AS t WHERE t.RegistryDefId = d.Id))
        OR (OBJECT_ID(N'rpt.' + QUOTENAME(x.ViewName), N'V') IS NOT NULL
            AND CHARINDEX(@marker, COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(x.ViewName), N'V')), N'')) > 0)
     ORDER BY d.Code;
    IF @RegistryDefId IS NOT NULL
        DELETE FROM @target WHERE RegistryDefId <> @RegistryDefId;

    DECLARE @col TABLE (Ord int IDENTITY(1, 1) PRIMARY KEY, Name sysname NOT NULL, InnerSql nvarchar(max) NULL, OuterSql nvarchar(max) NOT NULL,
                        JoinSql nvarchar(max) NULL);
    -- F170: the names, in every language, after all other columns: one the view has keeps its place, new ones follow. OldId - its place now.
    DECLARE @name TABLE (Name nvarchar(200) NOT NULL PRIMARY KEY, Ord int NOT NULL, LangOrd int NOT NULL, Sql nvarchar(max) NOT NULL, OldId int NULL);
    DECLARE @names nvarchar(max), @part nvarchar(max);
    DECLARE @seq int, @reg int, @view sysname, @kind tinyint, @oid int, @body nvarchar(max), @sql nvarchar(max), @existing nvarchar(max),
            @objType char(2), @pos int, @lockRes nvarchar(255), @lockRc int, @warn nvarchar(2000),
            @inner nvarchar(max), @outer nvarchar(max), @joins nvarchar(max), @own nvarchar(100);

    DECLARE cur_reg CURSOR LOCAL STATIC FOR SELECT Seq, RegistryDefId, ViewName, Kind FROM @target ORDER BY Seq;
    OPEN cur_reg;
    FETCH NEXT FROM cur_reg INTO @seq, @reg, @view, @kind;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        IF EXISTS (SELECT 1 FROM @target AS t WHERE t.ViewName = @view AND t.Seq < @seq)
        BEGIN
            IF @Throw = 1
                THROW 50432, N'the name collides with another generated registry view', 1;
            INSERT INTO @result VALUES (@view, N'Blocked', N'the name collides with another generated registry view');
            GOTO next_reg;
        END
        SET @lockRes = CONCAT(N'ecr.rpt.regview.', @view);

        BEGIN TRY
            BEGIN TRANSACTION;
            EXEC @lockRc = sys.sp_getapplock @Resource = @lockRes, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @lockWait;
            IF @lockRc < 0
            BEGIN
                IF @Throw = 1
                    THROW 50432, N'someone else is building it at this moment, try again in a few seconds', 1;
                ROLLBACK TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Busy', N'the view is being regenerated by another session');
                GOTO next_reg;
            END

            SELECT @oid = o.object_id, @objType = o.[type], @existing = OBJECT_DEFINITION(o.object_id)
              FROM sys.objects AS o WHERE o.schema_id = SCHEMA_ID(N'rpt') AND o.name = @view;
            IF @@ROWCOUNT = 0
                SELECT @oid = NULL, @objType = NULL, @existing = NULL;
            SET @pos = CHARINDEX(@marker, COALESCE(@existing, N''));
            IF @objType IS NOT NULL AND (@objType <> 'V' OR @pos = 0)
            BEGIN
                IF @Throw = 1
                    THROW 50432, N'the name is taken by an object the generator did not create', 1;
                ROLLBACK TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Blocked', N'the name is taken by an object the generator did not create');
                GOTO next_reg;
            END

            DELETE FROM @col;
            DELETE FROM @name;
            SET @warn = NULL;
            -- E05: the gas composition is kept in its own tables; a view of schema gas gives them in the shape of the registry, a column for every field.
            SET @own = (SELECT CASE d.SystemRole WHEN N'gas.stream' THEN N'gas.v_StreamEntry' WHEN N'gas.case' THEN N'gas.v_CaseEntry'
                                                 WHEN N'gas.composition' THEN N'gas.v_CompositionEntry' END FROM cfg.RegistryDef AS d WHERE d.Id = @reg);

            INSERT INTO @name (Name, Ord, LangOrd, Sql, OldId)
            SELECT n.Name, n.Ord, l.Ordinal, rpt.fn_LinkNameSql(5, n.Value, l.Language, l.DefaultLanguage), o.column_id
              FROM rpt.fn_Languages() AS l
             CROSS APPLY (SELECT N'_Name_' + l.Language AS Name, 0 AS Ord, N'e.Id' AS Value
                          UNION ALL
                          SELECT f.Code + N'_Name_' + l.Language, f.Id, N'a.' + QUOTENAME(f.Code) FROM cfg.RegistryFieldDef AS f
                           WHERE f.RegistryDefId = @reg AND f.DataType = 5 AND NOT EXISTS (SELECT 1 FROM @svc AS s WHERE s.Name = f.Code)) AS n
              LEFT JOIN sys.columns AS o ON o.object_id = @oid AND o.name COLLATE DATABASE_DEFAULT = n.Name
             WHERE l.Language NOT LIKE N'%[^A-Za-z0-9_-]%' AND LEN(n.Name) <= 128 AND (l.IsActive = 1 OR o.column_id IS NOT NULL)
               AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS f WHERE f.RegistryDefId = @reg AND f.Code = n.Name);

            -- Поля реєстру. Поле з іменем службової колонки у вʼюху не йде (попередження).
            SELECT @warn = LEFT(CONCAT(N'fields skipped (service column names): ',
                                       STUFF((SELECT N', ' + f.Code
                                                FROM cfg.RegistryFieldDef AS f
                                               WHERE f.RegistryDefId = @reg AND EXISTS (SELECT 1 FROM @svc AS s WHERE s.Name = f.Code)
                                               ORDER BY f.Ordinal, f.Id
                                                 FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'')), 2000)
             WHERE EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS f
                            WHERE f.RegistryDefId = @reg AND EXISTS (SELECT 1 FROM @svc AS s WHERE s.Name = f.Code));

            INSERT INTO @col (Name, InnerSql, OuterSql, JoinSql)
            SELECT x.Name, x.InnerSql, x.OuterSql, x.JoinSql
              FROM cfg.RegistryFieldDef AS f
             CROSS APPLY (SELECT CONCAT(N'MAX(CASE WHEN v.RegistryFieldDefId = ', f.Id, N' THEN ') AS Head) AS h
             CROSS APPLY (
                    -- сама колонка поля
                    SELECT 0 AS Part, CAST(f.Code AS sysname) AS Name,
                           CASE f.DataType
                                WHEN 1 THEN h.Head + N'v.ValueNumeric END)'
                                WHEN 2 THEN h.Head + N'v.ValueNumeric END)'
                                WHEN 7 THEN h.Head + N'v.ValueNumeric END)'
                                WHEN 3 THEN N'CAST(' + h.Head + N'CAST(v.ValueBool AS tinyint) END) AS bit)'
                                WHEN 4 THEN h.Head + N'v.ValueDate END)'
                                WHEN 5 THEN h.Head + N'v.ValueRefEntryId END)'
                                ELSE h.Head + N'v.ValueString END)' END + N' AS ' + QUOTENAME(f.Code) AS InnerSql,
                           N'a.' + QUOTENAME(f.Code) AS OuterSql, CAST(NULL AS nvarchar(max)) AS JoinSql
                    UNION ALL
                    -- довідник: код запису, на який посилається поле
                    SELECT 1, CAST(f.Code + N'_Code' AS sysname), NULL,
                           CONCAT(N'r', f.Id, N'.Code AS ', QUOTENAME(f.Code + N'_Code')),
                           CONCAT(N' LEFT JOIN dic.RegistryEntry AS r', f.Id, N' ON r', f.Id, N'.Id = a.', QUOTENAME(f.Code))
                     WHERE f.DataType = 5 AND LEN(f.Code) <= 59
                       AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS o WHERE o.RegistryDefId = @reg AND o.Code = f.Code + N'_Code')
                    UNION ALL
                    -- одиниця: Id одиниці значення
                    SELECT 1, CAST(f.Code + N'_UnitId' AS sysname),
                           h.Head + N'v.ValueUnitId END) AS ' + QUOTENAME(f.Code + N'_UnitId'),
                           N'a.' + QUOTENAME(f.Code + N'_UnitId'), NULL
                     WHERE f.DataType = 7 AND LEN(f.Code) <= 57
                       AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS o WHERE o.RegistryDefId = @reg AND o.Code = f.Code + N'_UnitId')
                  ) AS x
             WHERE f.RegistryDefId = @reg
               AND NOT EXISTS (SELECT 1 FROM @svc AS s WHERE s.Name = f.Code)
             ORDER BY f.Ordinal, f.Id, x.Part;

            -- A field of the composition is a column of its view; one the product doesn't know keeps the value of the entry.
            IF @own IS NOT NULL
                UPDATE c SET InnerSql = CASE WHEN f.Id IS NOT NULL AND EXISTS (SELECT 1 FROM sys.columns AS o WHERE o.object_id = OBJECT_ID(@own) AND o.name COLLATE DATABASE_DEFAULT = f.Code)
                                             THEN N'e.' + QUOTENAME(f.Code) + N' AS ' + QUOTENAME(f.Code)
                                             ELSE CONCAT(N'(SELECT ', LEFT(c.InnerSql, LEN(c.InnerSql) - LEN(QUOTENAME(c.Name)) - 4),
                                                         N' FROM dic.RegistryValue AS v WHERE v.RegistryEntryId = e.Id) AS ', QUOTENAME(c.Name)) END
                  FROM @col AS c
                  LEFT JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = @reg AND f.Code = c.Name
                 WHERE c.InnerSql IS NOT NULL;

            -- A column of a field keeps its name (the code or the unit beside a field may have the name of one of ours).
            DELETE n FROM @name AS n WHERE EXISTS (SELECT 1 FROM @col AS c WHERE c.Name = n.Name);

            -- Колонки, що були у вʼюсі, а поля вже немає: лишаються з NULL свого типу (контракт лише розширюється).
            IF @oid IS NOT NULL
                INSERT INTO @col (Name, InnerSql, OuterSql, JoinSql)
                SELECT c.name, NULL,
                       N'CAST(NULL AS ' + CASE WHEN ty.name = N'nvarchar'
                                               THEN N'nvarchar(' + CASE WHEN c.max_length = -1 THEN N'max' ELSE CAST(c.max_length / 2 AS nvarchar(10)) END + N')'
                                               WHEN ty.name IN (N'decimal', N'numeric') THEN CONCAT(ty.name, N'(', c.[precision], N', ', c.scale, N')')
                                               WHEN ty.name = N'datetime2' THEN CONCAT(N'datetime2(', c.scale, N')')
                                               ELSE ty.name END + N') AS ' + QUOTENAME(c.name),
                       NULL
                  FROM sys.columns AS c
                  JOIN sys.types AS ty ON ty.user_type_id = c.system_type_id
                 WHERE c.object_id = @oid
                   AND NOT EXISTS (SELECT 1 FROM @svc AS s WHERE s.Name = c.name)
                   AND NOT EXISTS (SELECT 1 FROM @col AS n WHERE n.Name = c.name)
                   AND NOT EXISTS (SELECT 1 FROM @name AS n WHERE n.Name = c.name COLLATE DATABASE_DEFAULT)
                 ORDER BY c.column_id;

            -- A view holds 1024 columns: the names get the room the other columns leave, the rest is told of.
            SET @part = NULL;
            WITH n AS (SELECT Name, ROW_NUMBER() OVER (ORDER BY COALESCE(OldId, 100000), Ord, LangOrd, Name) AS No FROM @name)
            SELECT @part = rpt.fn_NamesLeftOut((SELECT n.Name AS n FROM n WHERE n.No > 1024 - 8 - (SELECT COUNT(*) FROM @col) ORDER BY n.No FOR JSON PATH));
            IF @part IS NOT NULL
                SET @warn = LEFT(CONCAT(@warn + N'; ', @part), 2000);
            SET @names = COALESCE((SELECT N',
       ' + x.Sql + N' AS ' + QUOTENAME(x.Name)
                                     FROM (SELECT n.Sql, n.Name, ROW_NUMBER() OVER (ORDER BY COALESCE(n.OldId, 100000), n.Ord, n.LangOrd, n.Name) AS No FROM @name AS n) AS x
                                    WHERE x.No <= 1024 - 8 - (SELECT COUNT(*) FROM @col) ORDER BY x.No
                                      FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'');

            SET @inner = STUFF((SELECT N', ' + c.InnerSql FROM @col AS c WHERE c.InnerSql IS NOT NULL ORDER BY c.Ord
                                  FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');
            SET @outer = COALESCE((SELECT N', ' + c.OuterSql FROM @col AS c ORDER BY c.Ord
                                      FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'');
            SET @joins = COALESCE((SELECT c.JoinSql FROM @col AS c WHERE c.JoinSql IS NOT NULL ORDER BY c.Ord
                                      FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'');

            SET @body = CONCAT(
N'SELECT e.Id AS [_EntryId], e.Code AS [_EntryCode], e.ValidFrom AS [_ValidFrom], e.ValidTo AS [_ValidTo], e.IsActive AS [_IsActive],
       ', COALESCE((SELECT TOP (1) N'a.' + QUOTENAME(f.Code) FROM cfg.RegistryFieldDef AS f
                           WHERE @kind = 2 AND f.RegistryDefId = @reg AND f.RelationKind = 1 AND f.DataType = 5   -- the parent permit
                           ORDER BY f.Id), N'CAST(NULL AS int)'), N' AS [_PermitId]', @outer, N',
       CAST(NULL AS int) AS [_ProjectId], CAST(NULL AS nvarchar(64)) AS [_ProjectCode]', @names, N'
  FROM ', COALESCE(@own, N'dic.RegistryEntry'), N' AS e', CASE WHEN @inner IS NULL THEN N'' ELSE N'
 OUTER APPLY (SELECT ' + @inner + CASE WHEN @own IS NULL THEN N'
                FROM dic.RegistryValue AS v
               WHERE v.RegistryEntryId = e.Id' ELSE N'' END + N') AS a' END, @joins,
CASE WHEN @own IS NULL THEN CONCAT(N'
 WHERE e.RegistryDefId = ', @reg, N' AND e.IsDeleted = 0') ELSE N'' END);

            SET @sql = CONCAT(N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@view), N'
AS
', @marker, N', registry ', @reg, N'. Не редагувати руками: будує rpt.usp_GenerateRegistryViews.
', @body, N';');

            IF @existing IS NOT NULL
               AND SUBSTRING(@existing, @pos, LEN(@existing)) COLLATE Latin1_General_BIN2
                   = SUBSTRING(@sql, CHARINDEX(@marker, @sql), LEN(@sql)) COLLATE Latin1_General_BIN2
            BEGIN
                COMMIT TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Unchanged', @warn);
                GOTO next_reg;
            END

            EXEC sys.sp_executesql @ddlWrap, N'@d nvarchar(max)', @d = @sql;
            COMMIT TRANSACTION;
            INSERT INTO @result VALUES (@view, CASE WHEN @existing IS NULL THEN N'Created' ELSE N'Altered' END, @warn);
        END TRY
        BEGIN CATCH
            IF @Throw = 1
                THROW;
            IF XACT_STATE() <> 0
                ROLLBACK TRANSACTION;
            INSERT INTO @result VALUES (@view, CASE WHEN ERROR_NUMBER() IN (1222, 1205) THEN N'Busy' ELSE N'Kept' END,
                                        LEFT(CONCAT(N'error ', ERROR_NUMBER(), N': ', ERROR_MESSAGE()), 2000));
        END CATCH

next_reg:
        FETCH NEXT FROM cur_reg INTO @seq, @reg, @view, @kind;
    END
    CLOSE cur_reg;
    DEALLOCATE cur_reg;

    IF @Quiet = 0
        SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
END;
GO
-- =============================================================================
-- Вʼюхи шапки документа (PLAN.md, 14.8): rpt.hdr_<Шаблон> — рядок на документ, колонка на поле шапки.
-- =============================================================================
-- Значення шапки лежать у doc.DocumentHeaderValue «поле — значення» на ДОКУМЕНТ (не на період), а у звітному шарі шапки
-- не було зовсім. Вʼюха — по одній на шаблон, через усі його опубліковані й застарілі версії (Status 1, 2), як стабільна
-- вʼюха таблиці: колонка — КОД поля (поле з тим самим кодом у різних версіях — одна колонка), колонки не зникають, бо
-- опублікована версія незмінна. Чернетки версій не враховуються.
-- Службові: _ProjectId, _ProjectCode, _DocumentId, _DocumentKey (ті самі, що у стабільних вʼюхах таблиць — ключ
-- приєднання шапки до рядка: _DocumentId).
-- Колонка поля — за типом (cfg.HeaderFieldDef.DataType): текст nvarchar(1000), число decimal(34,16), дата datetime2(3),
-- так/ні bit, довідник — Id запису (int) + супутники <Код>_Id (той самий Id, як у стабільних вʼюхах) і <Код>_Code (код
-- запису), одиниця — число + <Код>_UnitId. Супутника немає, якщо поле з таким кодом уже є.
-- Код із різними родинами типу у версіях (текст в одній, число в іншій) стає nvarchar(1000): усі значення текстом,
-- процедура повертає попередження (те саме правило, що у стабільних вʼюх таблиць).
-- Рядки — документи шаблону: doc.Document.TemplateId; коли він порожній («основний шаблон проєкту», B74) — документ, що
-- має аркуші цього шаблону або значення його полів шапки. Версію проєкту вʼюха не читає (сторож B74: поле зникає в P6).
-- Порожнє значення (IsEmpty = 1) — NULL. Архівної гілки немає: шапка належить документу й в arc.* не переноситься.
-- ⛔ Імена — лише QUOTENAME; позначка в коментарі несе лише Id шаблону (D-535).
-- Результат — рядок на вʼюху: ViewName, Action (Created / Altered / Unchanged / Kept / Blocked / Busy), Warning.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateHeaderViews
    @TemplateId int = NULL,
    @DdlLockTimeoutMs int = NULL,
    @LockTimeoutMs int = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT OFF;   -- помилка DDL однієї вʼюхи не має рвати решту: її ловить CATCH і пише рядок Kept

    DECLARE @ddlWait int = COALESCE(@DdlLockTimeoutMs, 5000), @lockWait int = COALESCE(@LockTimeoutMs, 30000);
    IF @ddlWait < 1 OR @lockWait < 0
        THROW 50434, N'rpt.usp_GenerateHeaderViews: @DdlLockTimeoutMs має бути додатним, @LockTimeoutMs — невідʼємним.', 1;
    DECLARE @ddlWrap nvarchar(200) = N'SET LOCK_TIMEOUT ' + CAST(@ddlWait AS nvarchar(10)) + N'; EXEC sys.sp_executesql @d;';

    DECLARE @result TABLE (ViewName sysname NOT NULL, Action nvarchar(16) NOT NULL, Warning nvarchar(2000) NULL);
    DECLARE @marker nvarchar(60) = N'-- ECR header view';

    DECLARE @svc TABLE (Name sysname NOT NULL PRIMARY KEY);
    INSERT INTO @svc (Name) VALUES (N'_ProjectId'), (N'_ProjectCode'), (N'_DocumentId'), (N'_DocumentKey');

    DECLARE @target TABLE (Seq int IDENTITY(1, 1) PRIMARY KEY, TemplateId int NOT NULL, ViewName sysname NOT NULL);
    INSERT INTO @target (TemplateId, ViewName)
    SELECT t.Id, rpt.fn_SafeViewName(N'hdr_' + t.Code)
      FROM cfg.Template AS t
     WHERE (@TemplateId IS NULL OR t.Id = @TemplateId)
       AND EXISTS (SELECT 1 FROM cfg.TemplateVersion AS tv WHERE tv.TemplateId = t.Id AND tv.Status IN (1, 2))
     ORDER BY t.Code;

    -- Поля шаблону за кодом. Fam: 0 текст, 1 число, 3 так/ні, 4 дата, 5 довідник, 7 одиниця, 255 — різні родини у версіях.
    DECLARE @code TABLE (Code nvarchar(64) NOT NULL PRIMARY KEY, FirstId int NOT NULL, Fam tinyint NOT NULL, Ids nvarchar(max) NOT NULL);
    DECLARE @col TABLE (Ord int IDENTITY(1, 1) PRIMARY KEY, Name sysname NOT NULL, InnerSql nvarchar(max) NULL, OuterSql nvarchar(max) NOT NULL,
                        JoinSql nvarchar(max) NULL);
    -- F170: the names, in every language, after all other columns: one the view has keeps its place, new ones follow. OldId - its place now.
    DECLARE @name TABLE (Name nvarchar(200) NOT NULL PRIMARY KEY, Ord int NOT NULL, LangOrd int NOT NULL, Sql nvarchar(max) NOT NULL, OldId int NULL);
    DECLARE @names nvarchar(max);
    DECLARE @seq int, @tpl int, @view sysname, @body nvarchar(max), @sql nvarchar(max), @existing nvarchar(max),
            @objType char(2), @pos int, @lockRes nvarchar(255), @lockRc int, @warn nvarchar(2000), @part nvarchar(max),
            @inner nvarchar(max), @outer nvarchar(max), @joins nvarchar(max);

    DECLARE cur_hdr CURSOR LOCAL STATIC FOR SELECT Seq, TemplateId, ViewName FROM @target ORDER BY Seq;
    OPEN cur_hdr;
    FETCH NEXT FROM cur_hdr INTO @seq, @tpl, @view;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        IF EXISTS (SELECT 1 FROM @target AS t WHERE t.ViewName = @view AND t.Seq < @seq)
        BEGIN
            INSERT INTO @result VALUES (@view, N'Blocked', N'the name collides with another generated header view');
            GOTO next_hdr;
        END
        SET @lockRes = CONCAT(N'ecr.rpt.hdrview.', @tpl);

        BEGIN TRY
            BEGIN TRANSACTION;
            EXEC @lockRc = sys.sp_getapplock @Resource = @lockRes, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @lockWait;
            IF @lockRc < 0
            BEGIN
                ROLLBACK TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Busy', N'the view is being regenerated by another session');
                GOTO next_hdr;
            END

            SELECT @objType = o.[type], @existing = OBJECT_DEFINITION(o.object_id)
              FROM sys.objects AS o WHERE o.schema_id = SCHEMA_ID(N'rpt') AND o.name = @view;
            IF @@ROWCOUNT = 0
                SELECT @objType = NULL, @existing = NULL;
            SET @pos = CHARINDEX(@marker, COALESCE(@existing, N''));
            IF @objType IS NOT NULL AND (@objType <> 'V' OR @pos = 0)
            BEGIN
                ROLLBACK TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Blocked', N'the name is taken by an object the generator did not create');
                GOTO next_hdr;
            END

            DELETE FROM @code;
            DELETE FROM @col;
            DELETE FROM @name;
            SET @warn = NULL;

            INSERT INTO @code (Code, FirstId, Fam, Ids)
            SELECT g.Code, MIN(g.Id), CASE WHEN MIN(g.Fam) <> MAX(g.Fam) THEN 255 ELSE MIN(g.Fam) END,
                   STUFF((SELECT CONCAT(N', ', hf2.Id)
                            FROM cfg.HeaderFieldDef AS hf2
                            JOIN cfg.TemplateVersion AS tv2 ON tv2.Id = hf2.TemplateVersionId
                           WHERE tv2.TemplateId = @tpl AND tv2.Status IN (1, 2) AND hf2.IsDeleted = 0 AND hf2.Code = g.Code
                           ORDER BY hf2.Id
                             FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'')
              FROM (SELECT hf.Code, hf.Id, CAST(CASE WHEN hf.DataType IN (1, 2) THEN 1 ELSE hf.DataType END AS tinyint) AS Fam
                      FROM cfg.HeaderFieldDef AS hf
                      JOIN cfg.TemplateVersion AS tv ON tv.Id = hf.TemplateVersionId
                     WHERE tv.TemplateId = @tpl AND tv.Status IN (1, 2) AND hf.IsDeleted = 0) AS g
             GROUP BY g.Code;

            SET @part = STUFF((SELECT N', ' + c.Code FROM @code AS c WHERE EXISTS (SELECT 1 FROM @svc AS s WHERE s.Name = c.Code)
                                ORDER BY c.FirstId FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');
            IF @part IS NOT NULL
                SET @warn = LEFT(CONCAT(N'fields skipped (service column names): ', @part), 2000);
            SET @part = STUFF((SELECT N', ' + c.Code FROM @code AS c WHERE c.Fam = 255 ORDER BY c.FirstId
                                  FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');
            IF @part IS NOT NULL
                SET @warn = LEFT(CONCAT(COALESCE(@warn + N'; ', N''), N'type differs between versions, column is text: ', @part), 2000);
            DELETE c FROM @code AS c WHERE EXISTS (SELECT 1 FROM @svc AS s WHERE s.Name = c.Code);

            INSERT INTO @col (Name, InnerSql, OuterSql, JoinSql)
            SELECT x.Name, x.InnerSql, x.OuterSql, x.JoinSql
              FROM @code AS f
             CROSS APPLY (SELECT N'MAX(CASE WHEN hv.HeaderFieldDefId IN (' + f.Ids + N') THEN ' AS Head) AS h
             CROSS APPLY (
                    SELECT 0 AS Part, CAST(f.Code AS sysname) AS Name,
                           CASE f.Fam
                                WHEN 1 THEN h.Head + N'hv.ValueNumeric END)'
                                WHEN 7 THEN h.Head + N'hv.ValueNumeric END)'
                                WHEN 3 THEN N'CAST(' + h.Head + N'CAST(hv.ValueBool AS tinyint) END) AS bit)'
                                WHEN 4 THEN h.Head + N'hv.ValueDate END)'
                                WHEN 5 THEN h.Head + N'hv.ValueRegistryEntryId END)'
                                WHEN 255 THEN h.Head + N'COALESCE(hv.ValueString, CONVERT(nvarchar(100), hv.ValueNumeric), '
                                              + N'CONVERT(nvarchar(30), hv.ValueDate, 126), CONVERT(nvarchar(10), hv.ValueBool), '
                                              + N'CONVERT(nvarchar(20), hv.ValueRegistryEntryId)) END)'
                                ELSE h.Head + N'hv.ValueString END)' END + N' AS ' + QUOTENAME(f.Code) AS InnerSql,
                           N'a.' + QUOTENAME(f.Code) AS OuterSql, CAST(NULL AS nvarchar(max)) AS JoinSql
                    UNION ALL
                    SELECT 1, CAST(f.Code + N'_Id' AS sysname), NULL, N'a.' + QUOTENAME(f.Code) + N' AS ' + QUOTENAME(f.Code + N'_Id'), NULL
                     WHERE f.Fam = 5 AND LEN(f.Code) <= 61 AND NOT EXISTS (SELECT 1 FROM @code AS o WHERE o.Code = f.Code + N'_Id')
                    UNION ALL
                    SELECT 2, CAST(f.Code + N'_Code' AS sysname), NULL,
                           CONCAT(N'r', f.FirstId, N'.Code AS ', QUOTENAME(f.Code + N'_Code')),
                           CONCAT(N' LEFT JOIN dic.RegistryEntry AS r', f.FirstId, N' ON r', f.FirstId, N'.Id = a.', QUOTENAME(f.Code))
                     WHERE f.Fam = 5 AND LEN(f.Code) <= 59 AND NOT EXISTS (SELECT 1 FROM @code AS o WHERE o.Code = f.Code + N'_Code')
                    UNION ALL
                    SELECT 1, CAST(f.Code + N'_UnitId' AS sysname),
                           h.Head + N'hv.ValueUnitId END) AS ' + QUOTENAME(f.Code + N'_UnitId'),
                           N'a.' + QUOTENAME(f.Code + N'_UnitId'), NULL
                     WHERE f.Fam = 7 AND LEN(f.Code) <= 57 AND NOT EXISTS (SELECT 1 FROM @code AS o WHERE o.Code = f.Code + N'_UnitId')
                  ) AS x
             ORDER BY f.FirstId, x.Part;

            INSERT INTO @name (Name, Ord, LangOrd, Sql, OldId)
            SELECT f.Code + N'_Name_' + l.Language, f.FirstId, l.Ordinal, rpt.fn_LinkNameSql(5, N'a.' + QUOTENAME(f.Code), l.Language, l.DefaultLanguage), o.column_id
              FROM @code AS f CROSS JOIN rpt.fn_Languages() AS l
              LEFT JOIN sys.columns AS o ON o.object_id = OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V') AND o.name COLLATE DATABASE_DEFAULT = f.Code + N'_Name_' + l.Language
             WHERE f.Fam = 5 AND l.Language NOT LIKE N'%[^A-Za-z0-9_-]%' AND LEN(f.Code + N'_Name_' + l.Language) <= 128 AND (l.IsActive = 1 OR o.column_id IS NOT NULL)
               AND NOT EXISTS (SELECT 1 FROM @code AS c WHERE c.Code = f.Code + N'_Name_' + l.Language)
               AND NOT EXISTS (SELECT 1 FROM @col AS c WHERE c.Name = f.Code + N'_Name_' + l.Language);

            -- A view holds 1024 columns: the names get the room the other columns leave, the rest is told of.
            SET @part = NULL;
            WITH n AS (SELECT Name, ROW_NUMBER() OVER (ORDER BY COALESCE(OldId, 100000), Ord, LangOrd, Name) AS No FROM @name)
            SELECT @part = rpt.fn_NamesLeftOut((SELECT n.Name AS n FROM n WHERE n.No > 1024 - 4 - (SELECT COUNT(*) FROM @col) ORDER BY n.No FOR JSON PATH));
            IF @part IS NOT NULL
                SET @warn = LEFT(CONCAT(@warn + N'; ', @part), 2000);
            SET @names = COALESCE((SELECT N',
       ' + x.Sql + N' AS ' + QUOTENAME(x.Name)
                                     FROM (SELECT n.Sql, n.Name, ROW_NUMBER() OVER (ORDER BY COALESCE(n.OldId, 100000), n.Ord, n.LangOrd, n.Name) AS No FROM @name AS n) AS x
                                    WHERE x.No <= 1024 - 4 - (SELECT COUNT(*) FROM @col) ORDER BY x.No
                                      FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'');

            SET @inner = STUFF((SELECT N', ' + c.InnerSql FROM @col AS c WHERE c.InnerSql IS NOT NULL ORDER BY c.Ord
                                  FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'');
            SET @outer = COALESCE((SELECT N', ' + c.OuterSql FROM @col AS c ORDER BY c.Ord
                                      FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'');
            SET @joins = COALESCE((SELECT c.JoinSql FROM @col AS c WHERE c.JoinSql IS NOT NULL ORDER BY c.Ord
                                      FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), N'');

            SET @body = CONCAT(
N'SELECT p.Id AS [_ProjectId], p.Code AS [_ProjectCode], d.Id AS [_DocumentId], d.BusinessKey AS [_DocumentKey]', @outer, @names, N'
  FROM doc.Document AS d
  JOIN doc.Project AS p ON p.Id = d.ProjectId', CASE WHEN @inner IS NULL THEN N'' ELSE N'
 OUTER APPLY (SELECT ' + @inner + N'
                FROM doc.DocumentHeaderValue AS hv
               WHERE hv.DocumentId = d.Id AND hv.IsEmpty = 0) AS a' END, @joins, N'
 WHERE d.TemplateId = ', @tpl, N'
    OR (d.TemplateId IS NULL
        AND (EXISTS (SELECT 1 FROM doc.DocumentSheet AS ds
                       JOIN cfg.SheetDef AS sd ON sd.Id = ds.SheetDefId
                       JOIN cfg.TemplateVersion AS sv ON sv.Id = sd.TemplateVersionId
                      WHERE ds.DocumentId = d.Id AND sv.TemplateId = ', @tpl, N')
             OR EXISTS (SELECT 1 FROM doc.DocumentHeaderValue AS xv
                          JOIN cfg.HeaderFieldDef AS xf ON xf.Id = xv.HeaderFieldDefId
                          JOIN cfg.TemplateVersion AS xt ON xt.Id = xf.TemplateVersionId
                         WHERE xv.DocumentId = d.Id AND xt.TemplateId = ', @tpl, N')))');

            SET @sql = CONCAT(N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@view), N'
AS
', @marker, N', template ', @tpl, N'. Не редагувати руками: будує rpt.usp_GenerateHeaderViews.
', @body, N';');

            IF @existing IS NOT NULL
               AND SUBSTRING(@existing, @pos, LEN(@existing)) COLLATE Latin1_General_BIN2
                   = SUBSTRING(@sql, CHARINDEX(@marker, @sql), LEN(@sql)) COLLATE Latin1_General_BIN2
            BEGIN
                COMMIT TRANSACTION;
                INSERT INTO @result VALUES (@view, N'Unchanged', @warn);
                GOTO next_hdr;
            END

            EXEC sys.sp_executesql @ddlWrap, N'@d nvarchar(max)', @d = @sql;
            COMMIT TRANSACTION;
            INSERT INTO @result VALUES (@view, CASE WHEN @existing IS NULL THEN N'Created' ELSE N'Altered' END, @warn);
        END TRY
        BEGIN CATCH
            IF XACT_STATE() <> 0
                ROLLBACK TRANSACTION;
            INSERT INTO @result VALUES (@view, CASE WHEN ERROR_NUMBER() IN (1222, 1205) THEN N'Busy' ELSE N'Kept' END,
                                        LEFT(CONCAT(N'error ', ERROR_NUMBER(), N': ', ERROR_MESSAGE()), 2000));
        END CATCH

next_hdr:
        FETCH NEXT FROM cur_hdr INTO @seq, @tpl, @view;
    END
    CLOSE cur_hdr;
    DEALLOCATE cur_hdr;

    SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
END;
GO

-- ══ CALC-PI PR-2b: рядки потоків розрахунку для SSRS (integ-calc-pi-2, DESIGN calc-universal-pi §4–5; AC-3, AC-4) ══
-- Людина 11.12 (ПОСТІЙНЕ): у SSRS віддаємо РЯДКИ — вхід із PI + виходи методології + дозвіл (_PermitId, вікно, прапорець);
-- шару агрегації немає, агрегує SSRS.
--   rpt.v_CalcSubjectRow — рядок потоку (calc.CalcSubjectSourceRow) + зіставлений дозвіл + поточний прогін його періоду;
--   rpt.usp_GenerateCalcSubjectViews — rpt.cs_<Code> СТРОГО за calc.CalcSubjectViewColumn (+ службові колонки).
-- ⛔ Жодного імені потоку, форми чи прапорця в тексті (сторож CalcSubjectStreamNoLiteralsTests): відповідність рядка й
-- дозволу — лише правила потоку calc.CalcSubjectPermitRule (значення колонки PermitFormColumn → Op/Value → поле-прапорець
-- шапки типу PermitTypeCode → rpt.fn_PermitWindows). Новий потік, нове правило чи новий прапорець — лише дані.
-- Правило: перше за Ordinal, що збіглося; операції — як RuleMatcher застосунку (текст без регістру; Equals — з обрізанням
-- пробілів; StartsWith — після обрізання зліва; Contains; IsEmpty — NULL чи пробіли; Any). Без збігу, без правил, без
-- типу дозволу чи поза вікнами — «Unknown permit» (_PermitId NULL, PermitUnknown = 1), рядок НЕ губиться.
-- Дата зіставлення — місцевий день рядка LocalDate (дата рядка або день події в поясі проєкту — пише синк: пояс IANA
-- SQL не перетворить); рядок без LocalDate (записаний до колонки) — CAST(COALESCE(RowDate, SourceTime) AS date) (DESIGN §4).
-- ⚠ SQL Server 2016: шлях JSON_VALUE лише літералом — значення колонки рядка читаються через OPENJSON без схеми (ключ
-- без регістру, як у застосунку).
-- Права: SELECT — роль db_datareader служби й rpt_reader SSRS (схема rpt); EXECUTE на процедуру — ServiceAccountGrants.
-- Номер помилки: 50435 (хибний параметр).
-- Перше правило без вікна: якщо перше за Ordinal правило, що збіглося, дає прапорець, а вікна дозволу з ним на дату рядка
-- немає, — «Unknown permit» з ЦИМ прапорцем (PermitFlagField заповнено, PermitId NULL); наступні правила НЕ пробуються
-- (як RuleMatcher застосунку: правило обирає прапорець, а не дозвіл).
-- Продуктивність: вікна дозволів рахуються ОДИН раз на пару (тип, прапорець) правил (rpt.v_CalcSubjectPermitWindow) і
-- зʼєднуються з рядками за діапазоном дат (ROW_NUMBER — один дозвіл на рядок); JSON рядка розбирається один раз.

-- rpt.fn_CalcSubjectPermitRule(@CalcSubjectId, @FormValue) — перше за Ordinal правило дозволу потоку, що збіглося.
CREATE OR ALTER FUNCTION rpt.fn_CalcSubjectPermitRule(@CalcSubjectId int, @FormValue nvarchar(4000))
RETURNS TABLE
AS
RETURN
SELECT TOP (1) x.Ordinal, x.PermitFlagField
  FROM calc.CalcSubjectPermitRule AS x
 WHERE x.CalcSubjectId = @CalcSubjectId
   AND (    x.Op = 5   -- Any
        OR (x.Op = 4 AND LTRIM(RTRIM(COALESCE(@FormValue, N''))) = N'')   -- IsEmpty
        OR (x.Op = 1 AND @FormValue IS NOT NULL
            AND UPPER(LTRIM(RTRIM(@FormValue))) = UPPER(LTRIM(RTRIM(x.Value))))   -- Equals
        OR (x.Op = 2 AND @FormValue IS NOT NULL AND x.Value IS NOT NULL
            AND LEFT(UPPER(LTRIM(@FormValue)), DATALENGTH(x.Value) / 2) = UPPER(x.Value))   -- StartsWith
        OR (x.Op = 3 AND @FormValue IS NOT NULL AND x.Value IS NOT NULL
            AND CHARINDEX(UPPER(x.Value), UPPER(@FormValue)) > 0))   -- Contains
 ORDER BY x.Ordinal;
GO

-- rpt.v_CalcSubjectPermitWindow — вікна дії дозволів (без дір «Unknown») для кожної пари (тип дозволу потоку, прапорець
-- правила) з конфігурації потоків: rpt.fn_PermitWindows — по разу на пару, а не на рядок.
CREATE OR ALTER VIEW rpt.v_CalcSubjectPermitWindow
AS
SELECT f.PermitTypeCode, f.PermitFlagField, w.PermitId, w.PermitNumber, w.ValidFrom, w.ValidTo, w.PermitLabel,
       CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM (SELECT DISTINCT s.PermitTypeCode, x.PermitFlagField
          FROM calc.CalcSubject AS s
          JOIN calc.CalcSubjectPermitRule AS x ON x.CalcSubjectId = s.Id
         WHERE s.PermitTypeCode IS NOT NULL AND s.SourceEntityId IS NOT NULL) AS f
 CROSS APPLY rpt.fn_PermitWindows(f.PermitTypeCode, f.PermitFlagField) AS w
 WHERE w.IsUnknown = 0;
GO

CREATE OR ALTER VIEW rpt.v_CalcSubjectRow
AS
SELECT z.CalcSubjectId, z.SubjectCode, z.RowKey, z.EventId, z.SourceTime, z.RowDate, z.PeriodKey, z.PeriodStatus, z.ValuesJson,
       z.PermitTypeCode, z.PermitFormValue, z.PermitRuleOrdinal, z.PermitFlagField, z.PermitId, z.PermitNumber,
       z.PermitValidFrom, z.PermitValidTo, COALESCE(z.PermitLabel, N'Unknown permit') AS PermitLabel,
       CAST(CASE WHEN z.PermitId IS NULL THEN 1 ELSE 0 END AS bit) AS PermitUnknown,
       z.CalculationRunId, z.ProjectId, z.ProjectCode
  FROM (SELECT b.*, w.PermitId, w.PermitNumber, w.ValidFrom AS PermitValidFrom, w.ValidTo AS PermitValidTo, w.PermitLabel,
               -- ✎ PERF-6 (аудит calc-perf): PeriodKey у PARTITION BY — фільтр звіту за періодом (WHERE PeriodKey = …) проходить
               -- крізь ROW_NUMBER до calc.CalcSubjectSourceRow, а не після нумерації всіх рядків потоку. Розбиття те саме: ключ
               -- (CalcSubjectId, RowKey) — первинний, у рядка рівно один PeriodKey.
               ROW_NUMBER() OVER (PARTITION BY b.CalcSubjectId, b.PeriodKey, b.RowKey ORDER BY w.ValidFrom DESC) AS n
          FROM (SELECT r.CalcSubjectId, s.Code AS SubjectCode, r.RowKey, r.EventId, r.SourceTime, r.RowDate, r.PeriodKey,
                       CASE p.Status WHEN 1 THEN N'Approved' ELSE N'Open' END AS PeriodStatus, r.ValuesJson, s.PermitTypeCode,
                       fv.FormValue AS PermitFormValue, pr.Ordinal AS PermitRuleOrdinal, pr.PermitFlagField,
                       run.Id AS CalculationRunId, COALESCE(r.LocalDate, CAST(COALESCE(r.RowDate, r.SourceTime) AS date)) AS MatchDate,   -- місцевий день (огляд #1112 №4)
                       sc.ProjectId AS ProjectId, sc.ProjectCode AS ProjectCode
                  FROM calc.CalcSubjectSourceRow AS r
                  JOIN calc.CalcSubject AS s ON s.Id = r.CalcSubjectId
                 -- ✎ project-window (етап 4d, §7.5): проєкт-власник місяця рядка; рядок «без проєкту» під новими правилами
                 -- потоків у звіт не йде (05-rpt-views.sql, rpt.fn_CalcSubjectMonthScope). Довідковий потік — завжди.
                 CROSS APPLY rpt.fn_CalcSubjectMonthScope(r.CalcSubjectId, r.PeriodKey) AS sc
                  LEFT JOIN calc.CalcSubjectPeriod AS p ON p.CalcSubjectId = r.CalcSubjectId AND p.PeriodKey = r.PeriodKey
                 OUTER APPLY (SELECT TOP (1) x.Id
                                FROM calc.CalculationRun AS x
                               WHERE x.CalcSubjectId = r.CalcSubjectId AND x.PeriodKey = r.PeriodKey AND x.Status = N'Current'
                               ORDER BY x.Id DESC) AS run
                 OUTER APPLY (SELECT TOP (1) CAST(j.[value] AS nvarchar(4000)) COLLATE DATABASE_DEFAULT AS FormValue   -- ключ OPENJSON — BIN2
                                FROM OPENJSON(r.ValuesJson) AS j
                               WHERE s.PermitFormColumn IS NOT NULL
                                 AND UPPER(j.[key] COLLATE DATABASE_DEFAULT) = UPPER(s.PermitFormColumn)) AS fv
                 OUTER APPLY (SELECT x.Ordinal, x.PermitFlagField
                                FROM rpt.fn_CalcSubjectPermitRule(r.CalcSubjectId, fv.FormValue) AS x
                               WHERE s.PermitTypeCode IS NOT NULL) AS pr
                 WHERE s.SourceEntityId IS NOT NULL
                   AND sc.IsReported = 1
                   -- A shadow stream (it only compares its numbers with another one) has no rows in the reports.
                   AND s.ShadowOfId IS NULL) AS b
          LEFT JOIN rpt.v_CalcSubjectPermitWindow AS w
            ON w.PermitTypeCode = b.PermitTypeCode AND w.PermitFlagField = b.PermitFlagField
           AND w.ValidFrom <= b.MatchDate AND w.ValidTo > b.MatchDate) AS z
 WHERE z.n = 1;
GO

-- rpt.usp_GenerateCalcSubjectViews(@CalcSubjectId) — вʼюха rpt.cs_<Code> кожного потоку (NULL — усіх; тоді й прибирає
-- rpt.cs_*, для яких потоку з таким кодом більше немає). Колонки — рівно видимі рядки calc.CalcSubjectViewColumn за
-- Ordinal, ПІСЛЯ службових: _RowKey, _PeriodKey, _PeriodStatus, _PermitId, ProjectId, ProjectCode.
-- ✎ project-window (етап 4d, §7.5): ProjectId/ProjectCode — проєкт-власник місяця рядка під новими правилами потоків
-- (rpt.fn_CalcSubjectMonthScope; під старими й у довідкового потоку — NULL, як доти); рядок «без проєкту» під новими
-- правилами у вʼюху не йде. Наявні rpt.cs_* перегенеровуються наприкінці цього скрипта.
-- ✎ sync-months-outside-project (AC-D): _OutdatedReason - the LAST column, after the configured ones: why the calculated numbers of
-- the row's month are out of date (rpt.fn_CalcSubjectMonthState: OutsideProjects, LastRunFailed, ChangeNotCalculated); NULL - they are not, or there are
-- none. The input columns are always the current source rows, so without it a new input would stand next to an old output unmarked.
--   Kind 1 Input   — значення колонки рядка (ключ ValuesJson без регістру); Kind 2 Output — вихід методології (OutputCode,
--   без речовини) поточного прогону періоду рядка; Kind 3 Permit — поле зіставлення з rpt.v_CalcSubjectRow (PermitNumber,
--   PermitValidFrom, PermitValidTo, PermitLabel, PermitFlagField, PermitUnknown, PermitFormValue); Kind 4 Service —
--   RowKey, EventId, SourceTime, RowDate, PeriodKey, SubjectCode.
--   Тип: Text → nvarchar(4000), Number → decimal(38, 12) (TRY_CONVERT: нечислове — NULL), Date → datetime2(3).
-- Колонка з невідомим джерелом чи іменем службової — пропускається з попередженням (рядок Action = N'Warning'), вʼюха
-- будується з решти: перегенерація при збереженні конфігурації не падає через одну колонку.
-- Результат: (CalcSubjectId, ViewName, Action ∈ Created|Dropped|Warning|Failed, Message).
CREATE OR ALTER PROCEDURE rpt.usp_GenerateCalcSubjectViews
    @CalcSubjectId int = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @CalcSubjectId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM calc.CalcSubject WHERE Id = @CalcSubjectId)
        THROW 50435, N'rpt.usp_GenerateCalcSubjectViews: потоку @CalcSubjectId немає.', 1;

    DECLARE @result TABLE (CalcSubjectId int NULL, ViewName sysname NOT NULL, Action nvarchar(16) NOT NULL, Message nvarchar(2000) NULL);
    DECLARE @subjects TABLE (Id int NOT NULL PRIMARY KEY, ViewName sysname NOT NULL);

    INSERT INTO @subjects (Id, ViewName)
    SELECT s.Id, rpt.fn_SafeViewName(N'cs_' + s.Code)   -- те саме правило, що PR-3 (#1113) для пошуку
      FROM calc.CalcSubject AS s
     WHERE s.SourceEntityId IS NOT NULL AND (@CalcSubjectId IS NULL OR s.Id = @CalcSubjectId)
       -- A shadow stream has no view rpt.cs_; @stale takes away the one it had.
       AND s.ShadowOfId IS NULL;

    -- Застарілі вʼюхи — ЛИШЕ згенеровані цією процедурою (позначка Ecr_CalcSubjectId на вʼюсі; чужих rpt.cs_* не чіпаємо):
    -- потік змінив код (ім'я інше), перестав бути потоком (запит на кожен прогін) чи зник (лише повний прогін).
    DECLARE @stale TABLE (ViewName sysname NOT NULL, CalcSubjectId int NOT NULL);
    INSERT INTO @stale (ViewName, CalcSubjectId)
    SELECT v.name, CAST(ep.value AS int)
      FROM sys.views AS v
      JOIN sys.extended_properties AS ep ON ep.class = 1 AND ep.major_id = v.[object_id] AND ep.minor_id = 0
                                          AND ep.name = N'Ecr_CalcSubjectId'
     WHERE v.[schema_id] = SCHEMA_ID(N'rpt')
       AND (@CalcSubjectId IS NULL OR CAST(ep.value AS int) = @CalcSubjectId)
       AND NOT EXISTS (SELECT 1 FROM @subjects AS s WHERE s.Id = CAST(ep.value AS int) AND s.ViewName = v.name);

    DECLARE @gone sysname, @goneId int, @dropOne nvarchar(400);
    DECLARE cur_s CURSOR LOCAL FAST_FORWARD FOR SELECT ViewName, CalcSubjectId FROM @stale;
    OPEN cur_s;
    FETCH NEXT FROM cur_s INTO @gone, @goneId;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @dropOne = N'DROP VIEW rpt.' + QUOTENAME(@gone) + N';';
        BEGIN TRY
            EXEC sys.sp_executesql @dropOne;
            INSERT INTO @result VALUES (@goneId, @gone, N'Dropped', NULL);
        END TRY
        BEGIN CATCH
            INSERT INTO @result VALUES (@goneId, @gone, N'Failed', LEFT(CONCAT(N'error ', ERROR_NUMBER(), N': ', ERROR_MESSAGE()), 2000));
        END CATCH
        FETCH NEXT FROM cur_s INTO @gone, @goneId;
    END
    CLOSE cur_s;
    DEALLOCATE cur_s;

    DECLARE @id int, @view sysname, @cols nvarchar(max), @inputs nvarchar(max), @outputs nvarchar(max), @sql nvarchar(max);
    DECLARE cur CURSOR LOCAL FAST_FORWARD FOR SELECT Id, ViewName FROM @subjects ORDER BY Id;
    OPEN cur;
    FETCH NEXT FROM cur INTO @id, @view;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        DECLARE @c TABLE (Ordinal smallint NOT NULL, Kind tinyint NOT NULL, SourceName nvarchar(256) NOT NULL,
                          ColumnName nvarchar(256) NOT NULL, DataType nvarchar(32) NOT NULL, Ok bit NOT NULL, Why nvarchar(400) NULL);
        DELETE FROM @c;
        INSERT INTO @c
        SELECT c.Ordinal, c.Kind, c.SourceName, c.ColumnName, c.DataType,
               CASE WHEN dup.n > 1 OR LEN(c.ColumnName) > 128 OR c.ColumnName IN (N'_RowKey', N'_PeriodKey', N'_PeriodStatus', N'_PermitId', N'ProjectId', N'ProjectCode', N'_OutdatedReason')
                         OR (c.Kind = 3 AND c.SourceName NOT IN (N'PermitNumber', N'PermitValidFrom', N'PermitValidTo', N'PermitLabel',
                                                                 N'PermitFlagField', N'PermitUnknown', N'PermitFormValue'))
                         OR (c.Kind = 4 AND c.SourceName NOT IN (N'RowKey', N'EventId', N'SourceTime', N'RowDate', N'PeriodKey', N'SubjectCode'))
                         OR c.Kind NOT IN (1, 2, 3, 4)
                    THEN 0 ELSE 1 END,
               CASE WHEN dup.n > 1 THEN N'duplicate column name'
                    WHEN LEN(c.ColumnName) > 128 THEN N'column name longer than 128 characters'
                    WHEN c.ColumnName IN (N'_RowKey', N'_PeriodKey', N'_PeriodStatus', N'_PermitId', N'ProjectId', N'ProjectCode', N'_OutdatedReason')
                         THEN N'name of a service column'
                    WHEN c.Kind NOT IN (1, 2, 3, 4) THEN N'unknown kind'
                    ELSE N'unknown source ' + c.SourceName END
          FROM calc.CalcSubjectViewColumn AS c
         CROSS APPLY (SELECT COUNT(*) AS n FROM calc.CalcSubjectViewColumn AS d
                       WHERE d.CalcSubjectId = c.CalcSubjectId AND d.IsVisible = 1 AND UPPER(d.ColumnName) = UPPER(c.ColumnName)) AS dup
         WHERE c.CalcSubjectId = @id AND c.IsVisible = 1;

        INSERT INTO @result (CalcSubjectId, ViewName, Action, Message)
        SELECT @id, @view, N'Warning', LEFT(CONCAT(N'column ', ColumnName, N' skipped: ', Why), 2000) FROM @c WHERE Ok = 0;

        -- Значення вʼюхи: i<n> — сирий текст входу (OPENJSON), o<n> — вихід; типізація — у списку колонок.
        SET @cols = N''; SET @inputs = N''; SET @outputs = N'';
        SELECT @cols = @cols + N',
       ' + CASE c.DataType
                WHEN N'Number' THEN N'TRY_CONVERT(decimal(38, 12), ' + v.Expr + N')'
                WHEN N'Date' THEN CASE WHEN c.Kind = 1
                                       THEN N'TRY_CONVERT(datetime2(3), CASE WHEN ISJSON(' + v.Expr + N') = 1 THEN JSON_VALUE(' + v.Expr + N', N''$."$date"'') ELSE ' + v.Expr + N' END, 126)'
                                       ELSE N'TRY_CONVERT(datetime2(3), ' + v.Expr + N')' END
                ELSE N'TRY_CONVERT(nvarchar(4000), ' + v.Expr + N')'
            END + N' AS ' + QUOTENAME(c.ColumnName),
               @inputs = @inputs + CASE WHEN c.Kind = 1
                                        THEN N', MAX(CASE WHEN UPPER(j.[key] COLLATE DATABASE_DEFAULT) = UPPER(N''' + REPLACE(c.SourceName, N'''', N'''''') + N''') THEN j.[value] END) AS '
                                             + QUOTENAME(N'i' + CAST(c.Ordinal AS nvarchar(10)))
                                        ELSE N'' END,
               @outputs = @outputs + CASE WHEN c.Kind = 2
                                          THEN N', MAX(CASE WHEN cr.OutputCode = N''' + REPLACE(c.SourceName, N'''', N'''''') + N''' THEN cr.Value END) AS '
                                               + QUOTENAME(N'o' + CAST(c.Ordinal AS nvarchar(10)))
                                          ELSE N'' END
          FROM @c AS c
         CROSS APPLY (SELECT CASE c.Kind
                                 WHEN 1 THEN N'r.' + QUOTENAME(N'i' + CAST(c.Ordinal AS nvarchar(10)))
                                 WHEN 2 THEN N'o.' + QUOTENAME(N'o' + CAST(c.Ordinal AS nvarchar(10)))
                                 ELSE N'r.' + QUOTENAME(c.SourceName) END AS Expr) AS v
         WHERE c.Ok = 1
         ORDER BY c.Ordinal;

        -- Колонка форми — у тому ж розборі JSON, що й входи (один OPENJSON на рядок); правило — rpt.fn_CalcSubjectPermitRule,
        -- вікна — rpt.v_CalcSubjectPermitWindow за діапазоном дат (як rpt.v_CalcSubjectRow).
        -- ✎ PERF-6 (аудит calc-perf): PeriodKey у PARTITION BY (фільтр звіту за періодом проходить крізь ROW_NUMBER; розбиття
        -- те саме — RowKey унікальний у потоці, і в нього один PeriodKey) і cr.PeriodKey = r.PeriodKey у виходах: таблиця
        -- calc.CalculationResult партиційована за PeriodKey, а IX_CalculationResult_Subject починається з PeriodKey — без нього
        -- кожен рядок шукав свої виходи в усіх партиціях. Результат той самий: прогін і його результати мають PeriodKey
        -- періоду, а run — прогін саме періоду рядка (q.PeriodKey = x.PeriodKey).
        DECLARE @form nvarchar(256) = (SELECT PermitFormColumn FROM calc.CalcSubject WHERE Id = @id);
        SET @inputs = @inputs + N', ' + CASE WHEN @form IS NULL THEN N'CAST(NULL AS nvarchar(4000))'
                                             ELSE N'CAST(MAX(CASE WHEN UPPER(j.[key] COLLATE DATABASE_DEFAULT) = UPPER(N''' + REPLACE(@form, N'''', N'''''')
                                                  + N''') THEN j.[value] END) AS nvarchar(4000)) COLLATE DATABASE_DEFAULT' END + N' AS [_f]';

        SET @sql = N'CREATE OR ALTER VIEW rpt.' + QUOTENAME(@view) + N'
AS
SELECT r.RowKey AS [_RowKey], r.PeriodKey AS [_PeriodKey], r.PeriodStatus AS [_PeriodStatus], r.PermitId AS [_PermitId],
       r.ProjectId, r.ProjectCode' + @cols + N',
       r.OutdatedReason AS [_OutdatedReason]
  FROM (SELECT b.*, w.PermitId, w.PermitNumber, w.ValidFrom AS PermitValidFrom, w.ValidTo AS PermitValidTo,
               COALESCE(w.PermitLabel, N''Unknown permit'') AS PermitLabel,
               CAST(CASE WHEN w.PermitId IS NULL THEN 1 ELSE 0 END AS bit) AS PermitUnknown,
               ROW_NUMBER() OVER (PARTITION BY b.PeriodKey, b.RowKey ORDER BY w.ValidFrom DESC) AS [_n]
          FROM (SELECT x.CalcSubjectId, s.Code AS SubjectCode, x.RowKey, x.EventId, x.SourceTime, x.RowDate, x.PeriodKey,
                       CASE p.Status WHEN 1 THEN N''Approved'' ELSE N''Open'' END AS PeriodStatus, s.PermitTypeCode,
                       i.[_f] AS PermitFormValue, pr.PermitFlagField, ms.CurrentRunId AS CalculationRunId, ms.OutdatedReason,
                       COALESCE(x.LocalDate, CAST(COALESCE(x.RowDate, x.SourceTime) AS date)) AS [_d],
                       sc.ProjectId, sc.ProjectCode, i.*
                  -- From the months of the stream to their rows: the run, its state, the project and the approval are asked once a month.
                  FROM (SELECT DISTINCT d.PeriodKey FROM calc.CalcSubjectSourceRow AS d WHERE d.CalcSubjectId = ' + CAST(@id AS nvarchar(12)) + N') AS mk
                  LEFT JOIN rpt.fn_CalcSubjectMonthState() AS ms ON ms.CalcSubjectId = ' + CAST(@id AS nvarchar(12)) + N' AND ms.PeriodKey = mk.PeriodKey
                 CROSS APPLY rpt.fn_CalcSubjectMonthScope(' + CAST(@id AS nvarchar(12)) + N', mk.PeriodKey) AS sc
                  LEFT JOIN calc.CalcSubjectPeriod AS p ON p.CalcSubjectId = ' + CAST(@id AS nvarchar(12)) + N' AND p.PeriodKey = mk.PeriodKey
                  JOIN calc.CalcSubjectSourceRow AS x ON x.CalcSubjectId = ' + CAST(@id AS nvarchar(12)) + N' AND x.PeriodKey = mk.PeriodKey
                  JOIN calc.CalcSubject AS s ON s.Id = x.CalcSubjectId
                 OUTER APPLY (SELECT ' + STUFF(@inputs, 1, 2, N'') + N' FROM OPENJSON(x.ValuesJson) AS j) AS i
                 OUTER APPLY (SELECT f.PermitFlagField FROM rpt.fn_CalcSubjectPermitRule(x.CalcSubjectId, i.[_f]) AS f
                               WHERE s.PermitTypeCode IS NOT NULL) AS pr
                 WHERE x.CalcSubjectId = ' + CAST(@id AS nvarchar(12)) + N' AND sc.IsReported = 1) AS b
          LEFT JOIN rpt.v_CalcSubjectPermitWindow AS w
            ON w.PermitTypeCode = b.PermitTypeCode AND w.PermitFlagField = b.PermitFlagField
           AND w.ValidFrom <= b.[_d] AND w.ValidTo > b.[_d]) AS r'
            + CASE WHEN @outputs <> N'' THEN N'
 -- One pass over the results of the months, not one for every source row (no index holds the row key).
  LEFT JOIN (SELECT cr.PeriodKey, cr.CalculationRunId, cr.SourceRowKey' + @outputs + N'
               FROM calc.CalculationResult AS cr
              WHERE cr.CalcSubjectId = ' + CAST(@id AS nvarchar(12)) + N' AND cr.Kind = 0 AND cr.SubstanceEntryId IS NULL
              GROUP BY cr.PeriodKey, cr.CalculationRunId, cr.SourceRowKey) AS o
    ON o.PeriodKey = r.PeriodKey AND o.CalculationRunId = r.CalculationRunId AND o.SourceRowKey = r.RowKey' ELSE N'' END + N'
 WHERE r.[_n] = 1;';

        -- Ім'я зайняте вʼюхою, яку згенеровано НЕ для цього потоку (чужа чи іншого потоку) — не перезаписуємо.
        DECLARE @owner int = NULL, @exists bit = CASE WHEN OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V') IS NULL THEN 0 ELSE 1 END;
        SELECT @owner = CAST(ep.value AS int)
          FROM sys.extended_properties AS ep
         WHERE ep.class = 1 AND ep.major_id = OBJECT_ID(N'rpt.' + QUOTENAME(@view)) AND ep.minor_id = 0 AND ep.name = N'Ecr_CalcSubjectId';
        IF @exists = 1 AND (@owner IS NULL OR @owner <> @id)
        BEGIN
            INSERT INTO @result VALUES (@id, @view, N'Failed', N'view name is taken by a view not generated for this stream');
        END
        ELSE
        BEGIN TRY
            DECLARE @ddl nvarchar(max) = N'SET LOCK_TIMEOUT 5000; EXEC sys.sp_executesql @d;';
            EXEC sys.sp_executesql @ddl, N'@d nvarchar(max)', @d = @sql;
            -- Позначка «згенеровано для потоку» — за нею прибираються застарілі вʼюхи (перейменування, зниклий потік).
            IF @owner IS NULL
            BEGIN
                DECLARE @tag sql_variant = CAST(@id AS sql_variant);
                EXEC sys.sp_addextendedproperty @name = N'Ecr_CalcSubjectId', @value = @tag,
                     @level0type = N'SCHEMA', @level0name = N'rpt', @level1type = N'VIEW', @level1name = @view;
            END
            INSERT INTO @result VALUES (@id, @view, N'Created', NULL);
        END TRY
        BEGIN CATCH
            IF XACT_STATE() <> 0
                ROLLBACK TRANSACTION;
            INSERT INTO @result VALUES (@id, @view, N'Failed', LEFT(CONCAT(N'error ', ERROR_NUMBER(), N': ', ERROR_MESSAGE()), 2000));
        END CATCH

        FETCH NEXT FROM cur INTO @id, @view;
    END
    CLOSE cur;
    DEALLOCATE cur;

    SELECT CalcSubjectId, ViewName, Action, Message FROM @result ORDER BY ViewName, Action;
END;
GO

-- ✎ project-window (етап 4d, §7.5): тіло rpt.cs_<Code> змінилось (проєкт-власник місяця, рядки «без проєкту» під новими
-- правилами потоків не показуються) — наявні вʼюхи потоків перегенеровуються при оновленні, а не чекають наступного
-- збереження конфігурації потоку. Лише коли згенеровані вʼюхи вже є (свіжа база — нічого); ідемпотентно; збій однієї
-- вʼюхи — рядок Failed у результаті, скрипт не падає (повтор — збереження потоку чи EXEC rpt.usp_GenerateCalcSubjectViews).
IF EXISTS (SELECT 1
             FROM sys.views AS v
             JOIN sys.extended_properties AS ep ON ep.class = 1 AND ep.major_id = v.[object_id] AND ep.minor_id = 0
                                                 AND ep.name = N'Ecr_CalcSubjectId'
            WHERE v.[schema_id] = SCHEMA_ID(N'rpt'))
    EXEC rpt.usp_GenerateCalcSubjectViews;
GO
